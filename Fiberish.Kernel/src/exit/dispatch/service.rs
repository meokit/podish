//! Controlled Rust host-service requests over the existing session mutex.
//!
//! The queue owns only opaque scalar payloads and exact task/operation links.
//! Results stay in each task's async operation slot; dispatch entries keep one
//! link so readiness, retirement and close linearize with completion under the
//! same coordinator lock.

use super::{DispatchState, Disposition, Entry, Phase, RunOutcome};
use crate::exit::{ExitCoordinator, TaskKey};
use crate::host_service::{Admission, ReservedTicket, ServiceQueue};
use crate::resident::execution::RunTicket;
use crate::task::{
    fk_task_async_cancel, fk_task_async_claim, fk_task_async_park, fk_task_async_phase,
    fk_task_async_publish, fk_task_async_take, fk_task_async_wake, Task, PHASE_PARKED,
    PHASE_PUBLISHED,
};
use std::collections::BTreeMap;

const INVALID: i32 = -22;
const BUSY: i32 = -16;

/// Opaque, globally unique host-service ticket. Its fields stay private so
/// callers can only present handles returned by their own session.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct ServiceTicket(i64);

#[derive(Clone, Copy)]
struct ServiceRequest {
    key: TaskKey,
    operation: i64,
    payload: u64,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) struct ServiceLink {
    ticket: ServiceTicket,
    operation: i64,
}

struct WaitingService {
    ticket: ReservedTicket,
    request: ServiceRequest,
}

// Bounded admission state shared by all controlled tasks under the session
// mutex. Waiters live in ticket order, so promotion always selects the oldest
// surviving enrollment. Waiting entries are not in the host-visible queue and
// reserve no host resources.
#[derive(Default)]
pub(super) struct ServiceState {
    queue: ServiceQueue<ServiceRequest>,
    waits: BTreeMap<i64, WaitingService>,
}

impl ServiceState {
    fn submit(&mut self, request: ServiceRequest) -> Result<ServiceTicket, i32> {
        self.queue.submit(request).map(ServiceTicket)
    }

    fn submit_or_wait(&mut self, request: ServiceRequest) -> Result<ServiceTicket, i32> {
        Ok(match self.queue.submit_or_reserve(request)? {
            Admission::Queued(raw) => ServiceTicket(raw),
            Admission::Reserved(ticket) => {
                let raw = ticket.id();
                let previous = self.waits.insert(raw, WaitingService { ticket, request });
                debug_assert!(previous.is_none(), "ticket allocated twice");
                ServiceTicket(raw)
            }
        })
    }

    fn promote_wait(&mut self) {
        let Some((_, wait)) = self.waits.pop_first() else {
            return;
        };
        if let Err((ticket, request)) = self.queue.enqueue_reserved(wait.ticket, wait.request) {
            let raw = ticket.id();
            let previous = self.waits.insert(raw, WaitingService { ticket, request });
            debug_assert!(previous.is_none(), "promotion lost its wait");
        }
    }

    fn start(&mut self) -> Option<(i64, ServiceRequest)> {
        self.queue.start(usize::MAX)
    }

    fn complete(&mut self, raw_ticket: i64) -> Option<ServiceRequest> {
        let request = self.queue.complete(raw_ticket)?;
        self.promote_wait();
        Some(request)
    }

    // Cancel one entry's owned ticket. A waiting ticket never held credit and
    // a queued cancellation frees one slot, which promotes the oldest wait.
    fn cleanup(&mut self, ticket: ServiceTicket) {
        if self.waits.remove(&ticket.0).is_some() {
            return;
        }
        if self.queue.cancel(ticket.0).is_some() {
            self.promote_wait();
        }
    }
}

/// Resolve a callback retirement against any service link it still owns.
pub(super) fn resolve_outcome(entry: &Entry, outcome: RunOutcome) -> RunOutcome {
    match outcome {
        RunOutcome::Finished(Disposition::Park | Disposition::Requeue) => {
            let Some(link) = entry.service else {
                return outcome;
            };
            match fk_task_async_phase(&entry.task, link.operation) {
                PHASE_PARKED => RunOutcome::Finished(Disposition::Park),
                PHASE_PUBLISHED => RunOutcome::Finished(Disposition::Requeue),
                _ => RunOutcome::Failed,
            }
        }
        other => other,
    }
}

/// Drop one entry's service link. A waiting or queued ticket is retired
/// immediately; an active host ticket stays charged until `complete_service`
/// retires it, while the task operation and any unread result are canceled.
pub(super) fn cleanup_service(service: &mut ServiceState, entry: &mut Entry) {
    let Some(link) = entry.service.take() else {
        return;
    };
    service.cleanup(link.ticket);
    let _ = fk_task_async_cancel(&entry.task, link.operation);
}

fn publish_result(task: &Task, operation: i64, result: i64) -> bool {
    fk_task_async_wake(task, operation) == 1
        && fk_task_async_claim(task, operation) == 1
        && fk_task_async_publish(task, operation, result) == 1
}

impl ExitCoordinator {
    fn submit_service_mode(
        &self,
        run: RunTicket,
        payload: u64,
        wait_on_full: bool,
    ) -> Result<ServiceTicket, i32> {
        let key = TaskKey {
            tid: run.tid(),
            epoch: run.epoch(),
        };
        let mut state = self.lock();
        if !state.is_live(key) {
            return Err(INVALID);
        }
        let Some(dispatch) = state.dispatch.as_deref_mut() else {
            return Err(INVALID);
        };
        let DispatchState {
            entries,
            service,
            runbook,
            ..
        } = dispatch;
        if !runbook.is_current(run) {
            return Err(INVALID);
        }
        let Some(entry) = entries.get_mut(&key) else {
            return Err(INVALID);
        };
        if !matches!(entry.phase, Phase::Running) {
            return Err(INVALID);
        }
        if entry.service.is_some() {
            return Err(BUSY);
        }
        let operation = fk_task_async_park(&entry.task);
        if operation <= 0 {
            return Err(BUSY);
        }
        let request = ServiceRequest {
            key,
            operation,
            payload,
        };
        let admitted = if wait_on_full {
            service.submit_or_wait(request)
        } else {
            service.submit(request)
        };
        match admitted {
            Ok(ticket) => {
                entry.service = Some(ServiceLink { ticket, operation });
                Ok(ticket)
            }
            Err(error) => {
                let _ = fk_task_async_cancel(&entry.task, operation);
                Err(error)
            }
        }
    }

    pub(crate) fn submit_service(
        &self,
        run: RunTicket,
        payload: u64,
    ) -> Result<ServiceTicket, i32> {
        self.submit_service_mode(run, payload, false)
    }

    pub(crate) fn submit_service_or_wait(
        &self,
        run: RunTicket,
        payload: u64,
    ) -> Result<ServiceTicket, i32> {
        self.submit_service_mode(run, payload, true)
    }

    pub(crate) fn start_service(&self) -> Option<(ServiceTicket, u64)> {
        let mut state = self.lock();
        let dispatch = state.dispatch.as_deref_mut()?;
        // ServiceQueue bounds active calls to the same total capacity.
        let (raw, request) = dispatch.service.start()?;
        Some((ServiceTicket(raw), request.payload))
    }

    pub(crate) fn take_service_result(&self, run: RunTicket) -> Option<(ServiceTicket, i64)> {
        let key = TaskKey {
            tid: run.tid(),
            epoch: run.epoch(),
        };
        let mut state = self.lock();
        if !state.is_live(key) {
            return None;
        }
        let dispatch = state.dispatch.as_deref_mut()?;
        let DispatchState {
            entries, runbook, ..
        } = dispatch;
        if !runbook.is_current(run) {
            return None;
        }
        let entry = entries.get_mut(&key)?;
        if !matches!(entry.phase, Phase::Running) {
            return None;
        }
        let link = entry.service?;
        let mut result = 0;
        if fk_task_async_take(&entry.task, link.operation, &mut result) != 1 {
            return None;
        }
        entry.service = None;
        Some((link.ticket, result))
    }

    pub(crate) fn complete_service(&self, ticket: ServiceTicket, result: i64, now: i64) -> bool {
        let mut state = self.lock();
        let request = {
            let Some(dispatch) = state.dispatch.as_deref_mut() else {
                return false;
            };
            let Some(request) = dispatch.service.complete(ticket.0) else {
                return false;
            };
            request
        };
        if !state.is_live(request.key) {
            return true;
        }
        let link = ServiceLink {
            ticket,
            operation: request.operation,
        };
        let fail = {
            let Some(dispatch) = state.dispatch.as_deref_mut() else {
                return true;
            };
            let Some(entry) = dispatch.entries.get_mut(&request.key) else {
                return true;
            };
            if entry.service != Some(link) {
                return true;
            }
            let phase = entry.phase;
            if matches!(phase, Phase::Closing) {
                return true;
            }
            // Completion before the callback returns publishes in place; no
            // extra ready entry or idle notification is emitted here.
            let published = publish_result(&entry.task, request.operation, result);
            let mut fail = !published;
            if published && matches!(phase, Phase::Parked) {
                fail |= !dispatch.wake_parked_entry(request.key, now);
            }
            fail
        };
        if fail {
            // Fail closed on ready-queue exhaustion or a broken operation
            // link: remove the task rather than leave a waiter that cannot be
            // woken or a ready claim without a queue ticket.
            state.remove_task_if_epoch(request.key);
        }
        true
    }
}

#[cfg(test)]
mod credit;

#[cfg(test)]
mod tests {
    use crate::exit::controlled::DispatchSession;
    use crate::resident::{Disposition, ReadySpec, WaitOutcome};
    use std::cell::Cell;
    use std::panic::AssertUnwindSafe;
    use std::sync::{mpsc, Arc};
    use std::thread;
    use std::time::Duration;

    const WAIT: Duration = Duration::from_secs(5);

    fn spec(allowed: u64, order: i64) -> ReadySpec {
        ReadySpec {
            allowed,
            rank: 10,
            since: 0,
            order,
        }
    }

    #[test]
    fn inline_consumption_before_retirement_keeps_regular_disposition() {
        let session = DispatchSession::default();
        let group = session.create_group(100).unwrap();
        let task = group.admit(101, 1, spec(0b11, 0)).unwrap();
        let mut captured = None;
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 0,
                |run| {
                    let ticket = session.submit_service(run, 0x1234).unwrap();
                    captured = Some(ticket);
                    assert_eq!(session.submit_service(run, 0), Err(-16));
                    let idle = session.arm_idle(1, 0).expect("lane 1 idle");
                    let (started, payload) = session.start_service().expect("queued service");
                    assert_eq!((started, payload), (ticket, 0x1234));
                    assert!(session.complete_service(started, 0x55, 10));
                    assert_eq!(idle.recheck(), Ok(None));
                    assert_eq!(session.submit_service(run, 1), Err(-16));
                    assert_eq!(session.take_service_result(run), Some((ticket, 0x55)));
                    assert_eq!(session.take_service_result(run), None);
                    drop(idle);
                    Disposition::Park
                }
            ),
            1
        );
        let ticket = captured.unwrap();
        assert!(!session.complete_service(ticket, 0, 0));
        assert_eq!(
            session.run_ready(0, 1, || 20, |_| panic!("inline consumption requeued")),
            0
        );
        assert!(task.wake(21));
        assert_eq!(session.run_ready(0, 1, || 21, |_| Disposition::Exit), 1);
    }

    #[test]
    fn completion_before_retirement_requeues_once_without_early_notification() {
        let session = Arc::new(DispatchSession::default());
        let group = session.create_group(110).unwrap();
        let _task = group.admit(111, 1, spec(0b11, 0)).unwrap();
        let (held_tx, held_rx) = mpsc::sync_channel(1);
        let (release_tx, release_rx) = mpsc::sync_channel::<()>(1);
        let ticket = thread::scope(|scope| {
            let release_tx = release_tx;
            let worker_session = Arc::clone(&session);
            let handle = scope.spawn(move || {
                worker_session.run_ready(
                    0,
                    1,
                    || 0,
                    |run| {
                        let ticket = worker_session.submit_service(run, 7).unwrap();
                        held_tx
                            .try_send((run, ticket))
                            .expect("send held run/ticket");
                        match release_rx.recv_timeout(WAIT) {
                            Ok(()) => {}
                            Err(mpsc::RecvTimeoutError::Disconnected) => return Disposition::Exit,
                            Err(mpsc::RecvTimeoutError::Timeout) => {
                                panic!("held callback timed out waiting for release")
                            }
                        }
                        Disposition::Park
                    },
                )
            });
            let (_run, ticket) = held_rx
                .recv_timeout(WAIT)
                .expect("held worker did not start");
            let (started, payload) = session.start_service().unwrap();
            assert_eq!((started, payload), (ticket, 7));
            let idle = session.arm_idle(1, 0).expect("lane 1 idle");
            assert!(session.complete_service(started, 42, 5));
            assert_eq!(idle.recheck(), Ok(None), "notification before retirement");
            release_tx.try_send(()).expect("release held callback");
            assert_eq!(handle.join().unwrap(), 1);
            assert_eq!(idle.recheck(), Ok(Some(WaitOutcome::Notified)));
            drop(idle);
            ticket
        });
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 6,
                |run| {
                    assert_eq!(session.take_service_result(run), Some((ticket, 42)));
                    assert_eq!(session.take_service_result(run), None);
                    Disposition::Park
                }
            ),
            1
        );
        assert_eq!(
            session.run_ready(0, 1, || 7, |_| panic!("published result requeued twice")),
            0
        );
    }

    #[test]
    fn completion_after_park_wakes_once_through_affinity_and_idle_handoff() {
        let session = DispatchSession::default();
        let group = session.create_group(120).unwrap();
        let task = group.admit(121, 1, spec(0b10, 0)).unwrap();
        let mut captured = None;
        assert_eq!(
            session.run_ready(
                1,
                1,
                || 0,
                |run| {
                    captured = Some(session.submit_service(run, 99).unwrap());
                    Disposition::Park
                }
            ),
            1
        );
        let ticket = captured.unwrap();
        assert!(
            !task.wake(1),
            "external wake must reject while service pending"
        );
        let idle_allowed = session.arm_idle(1, 0).unwrap();
        let idle_other = session.arm_idle(0, 0).unwrap();
        let (started, payload) = session.start_service().unwrap();
        assert_eq!((started, payload), (ticket, 99));
        assert!(session.complete_service(started, 0x77, 50));
        assert_eq!(idle_allowed.recheck(), Ok(Some(WaitOutcome::Notified)));
        assert_eq!(idle_other.recheck(), Ok(None));
        assert!(!session.complete_service(ticket, 0, 50));
        drop(idle_allowed);
        drop(idle_other);
        assert_eq!(
            session.run_ready(0, 1, || 51, |_| panic!("affinity ignored")),
            0
        );
        assert_eq!(
            session.run_ready(
                1,
                1,
                || 51,
                |run| {
                    assert_eq!(session.take_service_result(run), Some((ticket, 0x77)));
                    assert_eq!(session.take_service_result(run), None);
                    Disposition::Exit
                }
            ),
            1
        );
        assert_eq!(
            session.run_ready(1, 1, || 52, |_| panic!("completion woke twice")),
            0
        );
    }

    #[test]
    fn parked_completion_while_paused_waits_for_pause_release() {
        let session = DispatchSession::default();
        let group_a = session.create_group(200).unwrap();
        let group_b = session.create_group(201).unwrap();
        let _requester = group_a.admit(201, 1, spec(0b101, 0)).unwrap();
        let mut captured = None;
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 0,
                |run| {
                    captured = Some(session.submit_service(run, 0xCAFE).unwrap());
                    Disposition::Park
                }
            ),
            1
        );
        let ticket = captured.unwrap();
        let pause = group_a.pause_memory().expect("pause requester MM");
        assert!(pause.is_drained());
        let idle_allowed = session.arm_idle(2, 0).expect("lane 2 idle");
        let idle_other = session.arm_idle(1, 0).expect("lane 1 idle");
        let (started, payload) = session.start_service().unwrap();
        assert_eq!((started, payload), (ticket, 0xCAFE));
        assert!(session.complete_service(started, 0x55, 10));
        assert_eq!(
            idle_allowed.recheck(),
            Ok(None),
            "paused completion notified"
        );
        assert_eq!(idle_other.recheck(), Ok(None));
        assert_eq!(
            session.run_ready(2, 1, || 11, |_| panic!("paused MM selected")),
            0
        );
        let _b = group_b.admit(202, 2, spec(0b001, 0)).unwrap();
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 12,
                |run| {
                    assert_eq!(run.tid(), 202);
                    Disposition::Exit
                }
            ),
            1
        );
        assert_eq!(idle_allowed.recheck(), Ok(None));
        assert_eq!(
            session.run_ready(2, 1, || 13, |_| panic!("paused MM selected")),
            0
        );
        drop(pause);
        assert_eq!(idle_allowed.recheck(), Ok(Some(WaitOutcome::Notified)));
        assert_eq!(idle_other.recheck(), Ok(None));
        drop(idle_allowed);
        drop(idle_other);
        assert_eq!(
            session.run_ready(
                2,
                1,
                || 14,
                |run| {
                    assert_eq!(run.tid(), 201);
                    assert_eq!(session.take_service_result(run), Some((ticket, 0x55)));
                    assert_eq!(session.take_service_result(run), None);
                    Disposition::Exit
                }
            ),
            1
        );
        assert_eq!(session.run_ready(2, 1, || 15, |_| panic!("stale")), 0);
    }

    #[test]
    fn early_reply_retired_into_paused_mm_stays_quiet_until_release() {
        let session = DispatchSession::default();
        let group = session.create_group(210).unwrap();
        let _task = group.admit(211, 1, spec(0b1100, 0)).unwrap();
        let mut captured = None;
        let mut idle_slot = None;
        let mut pause_slot = None;
        assert_eq!(
            session.run_ready(
                3,
                1,
                || 0,
                |run| {
                    let ticket = session.submit_service(run, 0x77).unwrap();
                    captured = Some(ticket);
                    let (started, payload) = session.start_service().unwrap();
                    assert_eq!((started, payload), (ticket, 0x77));
                    assert!(session.complete_service(started, 0x88, 1));
                    idle_slot = Some(session.arm_idle(2, 0).expect("lane 2 idle"));
                    pause_slot = Some(group.pause_memory().expect("pause while running"));
                    Disposition::Park
                }
            ),
            1
        );
        let ticket = captured.unwrap();
        let idle = idle_slot.unwrap();
        let pause = pause_slot.unwrap();
        assert!(pause.is_drained());
        assert_eq!(idle.recheck(), Ok(None), "premature notification in pause");
        assert_eq!(
            session.run_ready(2, 1, || 2, |_| panic!("paused MM selected")),
            0
        );
        drop(pause);
        assert_eq!(idle.recheck(), Ok(Some(WaitOutcome::Notified)));
        drop(idle);
        assert_eq!(
            session.run_ready(
                2,
                1,
                || 3,
                |run| {
                    assert_eq!(session.take_service_result(run), Some((ticket, 0x88)));
                    assert_eq!(session.take_service_result(run), None);
                    Disposition::Exit
                }
            ),
            1
        );
    }

    #[test]
    fn queue_full_rolls_back_provisional_operation_and_retries() {
        let session = DispatchSession::default();
        let group = session.create_group(130).unwrap();
        let mut handles = Vec::new();
        for index in 0..17 {
            let tid = 131 + index;
            handles.push(
                group
                    .admit(tid, index as u64 + 1, spec(1, index as i64))
                    .unwrap(),
            );
        }
        let mut tickets = Vec::new();
        assert_eq!(
            session.run_ready(
                0,
                16,
                || 0,
                |run| {
                    tickets.push(
                        session
                            .submit_service(run, u64::from(run.tid() as u32))
                            .unwrap(),
                    );
                    Disposition::Park
                }
            ),
            16
        );
        let (active, payload) = session.start_service().expect("start oldest");
        assert_eq!((active, payload), (tickets[0], 131));
        let mut retry = None;
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 0,
                |run| {
                    assert_eq!(run.tid(), 147);
                    assert_eq!(session.submit_service(run, 0xBAD), Err(-11));
                    assert!(session.complete_service(active, 7, 10));
                    retry = Some(
                        session
                            .submit_service(run, 0xFEED)
                            .expect("retry after rollback"),
                    );
                    Disposition::Park
                }
            ),
            1
        );
        assert_ne!(retry, Some(active));
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 11,
                |run| {
                    assert_eq!(run.tid(), 131);
                    assert_eq!(session.take_service_result(run), Some((active, 7)));
                    Disposition::Exit
                }
            ),
            1
        );
    }

    #[test]
    fn stale_foreign_queued_and_closing_handles_are_rejected() {
        let session = DispatchSession::default();
        let group = session.create_group(140).unwrap();
        let _task = group.admit(141, 1, spec(1, 0)).unwrap();
        let mut old_run = None;
        let mut old_service = None;
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 0,
                |run| {
                    old_run = Some(run);
                    old_service = Some(session.submit_service(run, 0xAA).unwrap());
                    assert_eq!(session.submit_service(run, 0), Err(-16));
                    Disposition::Park
                }
            ),
            1
        );
        let old_run = old_run.unwrap();
        let old_service = old_service.unwrap();
        assert_eq!(session.submit_service(old_run, 1), Err(-22));
        assert_eq!(session.take_service_result(old_run), None);
        assert!(!session.complete_service(old_service, 5, 0));

        let other = DispatchSession::default();
        let other_group = other.create_group(150).unwrap();
        let _other_task = other_group.admit(151, 1, spec(1, 0)).unwrap();
        let mut foreign_run = None;
        assert_eq!(
            other.run_ready(
                0,
                1,
                || 0,
                |run| {
                    foreign_run = Some(run);
                    Disposition::Park
                }
            ),
            1
        );
        let foreign_run = foreign_run.unwrap();
        assert_eq!(session.submit_service(foreign_run, 0), Err(-22));
        assert_eq!(session.take_service_result(foreign_run), None);
        assert!(!other.complete_service(old_service, 0, 0));

        let (started, payload) = session.start_service().unwrap();
        assert_eq!((started, payload), (old_service, 0xAA));
        assert!(session.complete_service(started, 0x44, 0));
        assert!(!session.complete_service(started, 0x45, 0));
        let mut new_run = None;
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 1,
                |run| {
                    new_run = Some(run);
                    assert_eq!(session.take_service_result(run), Some((old_service, 0x44)));
                    Disposition::Park
                }
            ),
            1
        );
        let new_run = new_run.unwrap();
        assert_eq!(session.submit_service(new_run, 0), Err(-22));
        assert_eq!(session.take_service_result(new_run), None);

        let closing_group = session.create_group(160).unwrap();
        let closing_task = closing_group.admit(161, 3, spec(1, 0)).unwrap();
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 2,
                |run| {
                    assert!(closing_task.close());
                    assert_eq!(session.submit_service(run, 3), Err(-22));
                    assert_eq!(session.take_service_result(run), None);
                    Disposition::Requeue
                }
            ),
            1
        );
        assert!(!closing_task.close());
    }

    #[test]
    fn close_while_running_detaches_active_and_late_completion_ignores_replacement() {
        let session = Arc::new(DispatchSession::default());
        let group = session.create_group(170).unwrap();
        let old_task = group.admit(171, 1, spec(1, 0)).unwrap();
        let (held_tx, held_rx) = mpsc::sync_channel(1);
        let (release_tx, release_rx) = mpsc::sync_channel::<()>(1);
        thread::scope(|scope| {
            let release_tx = release_tx;
            let worker_session = Arc::clone(&session);
            let handle = scope.spawn(move || {
                worker_session.run_ready(
                    0,
                    1,
                    || 0,
                    |run| {
                        let ticket = worker_session.submit_service(run, 0xAB).unwrap();
                        held_tx
                            .try_send((run, ticket))
                            .expect("send held run/ticket");
                        match release_rx.recv_timeout(WAIT) {
                            Ok(()) => {}
                            Err(mpsc::RecvTimeoutError::Disconnected) => return Disposition::Exit,
                            Err(mpsc::RecvTimeoutError::Timeout) => {
                                panic!("held callback timed out waiting for release")
                            }
                        }
                        assert_eq!(worker_session.submit_service(run, 1), Err(-22));
                        assert_eq!(worker_session.take_service_result(run), None);
                        Disposition::Requeue
                    },
                )
            });
            let (old_run, ticket) = held_rx
                .recv_timeout(WAIT)
                .expect("held worker did not start");
            let (started, payload) = session.start_service().unwrap();
            assert_eq!((started, payload), (ticket, 0xAB));
            assert!(old_task.close(), "close before callback returns");
            let replacement = group.admit(171, 2, spec(1, 0)).unwrap();
            assert!(session.complete_service(started, 0xDEAD, 10));
            assert!(!session.complete_service(started, 0xDEAD, 10));
            assert_eq!(session.submit_service(old_run, 2), Err(-22));
            assert_eq!(session.take_service_result(old_run), None);
            release_tx.try_send(()).expect("release held callback");
            assert_eq!(handle.join().unwrap(), 1);
            assert!(!old_task.close());
            assert_eq!(
                session.run_ready(
                    0,
                    1,
                    || 11,
                    |run| {
                        assert_eq!(run.tid(), 171);
                        assert_eq!(session.take_service_result(run), None);
                        let fresh = session.submit_service(run, 0xEE).expect("replacement");
                        let (started, payload) = session.start_service().unwrap();
                        assert_eq!((started, payload), (fresh, 0xEE));
                        assert!(session.complete_service(started, 5, 12));
                        assert_eq!(session.take_service_result(run), Some((fresh, 5)));
                        Disposition::Exit
                    }
                ),
                1
            );
            assert!(!replacement.close());
        });
    }

    #[test]
    fn close_parked_and_unwind_cancel_queued_and_detach_active() {
        let session = DispatchSession::default();

        let parked_group = session.create_group(180).unwrap();
        let parked_task = parked_group.admit(181, 1, spec(1, 0)).unwrap();
        let mut queued = None;
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 0,
                |run| {
                    queued = Some(session.submit_service(run, 0x10).unwrap());
                    Disposition::Park
                }
            ),
            1
        );
        let queued = queued.unwrap();
        assert!(parked_task.close());
        assert!(!session.complete_service(queued, 1, 0));
        assert!(session.start_service().is_none());

        let active_group = session.create_group(185).unwrap();
        let active_task = active_group.admit(186, 1, spec(1, 0)).unwrap();
        let mut active = None;
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 1,
                |run| {
                    let ticket = session.submit_service(run, 0x20).unwrap();
                    assert_eq!(session.start_service(), Some((ticket, 0x20)));
                    active = Some(ticket);
                    Disposition::Park
                }
            ),
            1
        );
        let active = active.unwrap();
        assert!(active_task.close());
        assert!(session.complete_service(active, 2, 2));
        assert!(!session.complete_service(active, 2, 2));

        let unwind_group = session.create_group(190).unwrap();
        let queued_task = unwind_group.admit(191, 1, spec(1, 0)).unwrap();
        let queued_unwind = Cell::new(None);
        let panic = std::panic::catch_unwind(AssertUnwindSafe(|| {
            session.run_ready(
                0,
                1,
                || 3,
                |run| {
                    queued_unwind.set(Some(session.submit_service(run, 0x11).unwrap()));
                    panic!("controlled queued unwind");
                },
            )
        }));
        assert!(panic.is_err());
        let queued_unwind = queued_unwind.get().unwrap();
        assert!(!session.complete_service(queued_unwind, 0, 3));
        assert!(session.start_service().is_none());
        assert!(!queued_task.close());

        let active_task = unwind_group.admit(192, 2, spec(1, 0)).unwrap();
        let active_unwind = Cell::new(None);
        let panic = std::panic::catch_unwind(AssertUnwindSafe(|| {
            session.run_ready(
                0,
                1,
                || 4,
                |run| {
                    let ticket = session.submit_service(run, 0x22).unwrap();
                    assert_eq!(session.start_service(), Some((ticket, 0x22)));
                    active_unwind.set(Some(ticket));
                    panic!("controlled active unwind");
                },
            )
        }));
        assert!(panic.is_err());
        let active_unwind = active_unwind.get().unwrap();
        assert!(session.complete_service(active_unwind, 0x33, 4));
        assert!(!session.complete_service(active_unwind, 0x33, 4));
        assert!(session.start_service().is_none());
        assert!(!active_task.close());
    }
}
