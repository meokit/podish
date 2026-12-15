//! Controlled Binder call wait integration for one Rust dispatch session.
//!
//! A binder wait shares the dispatch entry's single service/async-operation
//! link with scalar and page requests, so all three remain mutually exclusive.
//! Enrollment publishes a provisional link under the coordinator mutex, then
//! releases that mutex before calling `BinderDevice::arm_call_wait`. The
//! returned `CallWait` guard is committed only after exact revalidation; an
//! error, immediate readability or stale run undoes only this exact link and
//! cancels its async operation.
//!
//! The private `Wake` implementation holds only a weak coordinator reference,
//! task key, operation id and the caller-owned clock. Binder drops its lock
//! before waking it, so a wake never overlaps the device mutex. Guard
//! cancellation (`CallWait::drop`) may take the device mutex while the
//! coordinator mutex is held: coordinator -> Binder is the only bounded order
//! used for internal cancellation. Binder never acquires the coordinator mutex
//! while holding its own mutex, and dropping the private waker never calls
//! back. No callbacks run under the coordinator lock.

mod priority;

use super::{
    cleanup_service, publish_and_wake, running_entry, submit_link, ServiceLinkTicket, INVALID,
};
use crate::binder::{
    BinderDevice, BinderError, BinderResult, CallWait, DeviceId, ProcessIdentity, ThreadHandle,
};
use crate::exit::dispatch::{DispatchState, Entry, Phase};
use crate::exit::{ExitCoordinator, TaskKey};
use crate::resident::execution::RunTicket;
use crate::task::{fk_task_async_phase, fk_task_async_take, PHASE_PARKED};
use std::sync::atomic::{AtomicI64, Ordering};
use std::sync::{Arc, Weak};
use std::task::{Wake, Waker};

struct CallWake {
    coordinator: Weak<ExitCoordinator>,
    key: TaskKey,
    operation: i64,
    clock: Arc<AtomicI64>,
}

impl Wake for CallWake {
    fn wake(self: Arc<Self>) {
        self.wake_by_ref();
    }

    fn wake_by_ref(self: &Arc<Self>) {
        let Some(coordinator) = self.coordinator.upgrade() else {
            return;
        };
        let now = self.clock.load(Ordering::Acquire);
        let mut state = coordinator.lock();
        let publish = {
            let Some(dispatch) = state.dispatch.as_deref() else {
                return;
            };
            let Some(entry) = dispatch.entries.get(&self.key) else {
                return;
            };
            link_matches(entry, self.operation)
                && fk_task_async_phase(&entry.task, self.operation) == PHASE_PARKED
        };
        if publish {
            publish_and_wake(&mut state, self.key, self.operation, 0, now);
        }
    }
}

fn link_matches(entry: &Entry, operation: i64) -> bool {
    matches!(
        entry.service,
        Some(link)
            if link.operation == operation
                && matches!(link.ticket, ServiceLinkTicket::Binder(_))
    )
}

impl ExitCoordinator {
    /// Arm one one-shot Binder call wait for this exact running ticket.
    ///
    /// Returns `Ok(true)` when the member was already readable without arming
    /// or consuming an event, `Ok(false)` when the one-shot wait was installed
    /// (and may already have fired), or a negative errno for invalid identity,
    /// stale membership/connection, or an existing task operation.
    pub(crate) fn wait_call(
        self: &Arc<Self>,
        device: &Arc<BinderDevice>,
        clock: &Arc<AtomicI64>,
        run: RunTicket,
        thread: ThreadHandle,
    ) -> Result<bool, i32> {
        let key = TaskKey {
            tid: run.tid(),
            epoch: run.epoch(),
        };
        let owner = binder_connection_owner(device, run, thread)?;
        let operation = self.reserve_binder_wait(run, thread, owner)?;
        let waker = Waker::from(Arc::new(CallWake {
            coordinator: Arc::downgrade(self),
            key,
            operation,
            clock: Arc::clone(clock),
        }));
        let outcome = device.arm_call_wait(thread, waker);
        self.finish_binder_wait(key, run, operation, outcome)
    }

    /// Publish the provisional Binder link and task async operation for one
    /// exact live current running ticket. Used by `wait_call` before releasing
    /// the coordinator lock to arm the device wait.
    fn reserve_binder_wait(
        &self,
        run: RunTicket,
        thread: ThreadHandle,
        owner: ProcessIdentity,
    ) -> Result<i64, i32> {
        let key = TaskKey {
            tid: run.tid(),
            epoch: run.epoch(),
        };
        let mut state = self.lock();
        validate_binder_identity(&state, key, owner)?;
        let dispatch = state.dispatch.as_deref_mut().ok_or(INVALID)?;
        let (entry, _) = running_entry(dispatch, key, run).ok_or(INVALID)?;
        submit_link(entry, Ok, |_: i64| ServiceLinkTicket::Binder(thread))
    }

    /// Finish an arm outcome for one provisional Binder link. Only the exact
    /// operation still linked for this key can be committed or canceled; a
    /// concurrent settlement may already have removed it, in which case any
    /// returned guard is dropped outside the coordinator lock and a new
    /// operation on the same task is never touched.
    fn finish_binder_wait(
        &self,
        key: TaskKey,
        run: RunTicket,
        operation: i64,
        outcome: BinderResult<Option<CallWait>>,
    ) -> Result<bool, i32> {
        let (arm_error, mut guard) = match outcome {
            Ok(Some(guard)) => (None, Some(guard)),
            Ok(None) => (None, None),
            Err(error) => (Some(error), None),
        };
        let result = {
            let mut state = self.lock();
            let live = state.is_live(key);
            let current = state
                .dispatch
                .as_deref()
                .is_some_and(|dispatch| dispatch.runbook.is_current(run));
            let target = state.dispatch.as_deref_mut().and_then(|dispatch| {
                let DispatchState {
                    entries, service, ..
                } = dispatch;
                entries.get_mut(&key).map(|entry| (entry, service))
            });
            match (arm_error, target) {
                (Some(error), Some((entry, service))) => {
                    if link_matches(entry, operation) {
                        cleanup_service(service, entry);
                    }
                    Err(error.errno())
                }
                (Some(error), None) => Err(error.errno()),
                (None, Some((entry, service))) if link_matches(entry, operation) => {
                    if !(live && current && matches!(entry.phase, Phase::Running)) {
                        cleanup_service(service, entry);
                        Err(INVALID)
                    } else if let Some(guard) = guard.take() {
                        debug_assert!(entry.binder_wait.is_none());
                        entry.binder_wait = Some(guard);
                        Ok(false)
                    } else {
                        cleanup_service(service, entry);
                        Ok(true)
                    }
                }
                (None, _) => Err(INVALID),
            }
        };
        drop(guard);
        result
    }

    /// Consume this device's published Binder retry hint exactly once for the
    /// exact live running ticket. Wrong operation types or another device
    /// leave the link untouched.
    pub(crate) fn take_call_wake(&self, device: DeviceId, run: RunTicket) -> Option<ThreadHandle> {
        let key = TaskKey {
            tid: run.tid(),
            epoch: run.epoch(),
        };
        let (handle, guard) = {
            let mut state = self.lock();
            if !state.is_live(key) {
                return None;
            }
            let dispatch = state.dispatch.as_deref_mut()?;
            let (entry, _) = running_entry(dispatch, key, run)?;
            let link = entry.service?;
            let ServiceLinkTicket::Binder(handle) = link.ticket else {
                return None;
            };
            if handle.connection().device() != device || entry.binder_wait.is_none() {
                return None;
            }
            let mut stored = 0;
            if fk_task_async_take(&entry.task, link.operation, &mut stored) != 1 {
                return None;
            }
            debug_assert_eq!(stored, 0);
            entry.service = None;
            (handle, entry.binder_wait.take())
        };
        drop(guard);
        Some(handle)
    }
}

/// Resolve a live connection and exact thread epoch for one controlled
/// operation. Foreign devices and closed connections report `-1` before
/// run/task/group checks, matching `wait_call`.
fn binder_connection_owner(
    device: &BinderDevice,
    run: RunTicket,
    thread: ThreadHandle,
) -> Result<ProcessIdentity, i32> {
    let info = device
        .connection_info(thread.connection())
        .map_err(BinderError::errno)?;
    if thread.tid() != run.tid() || thread.epoch() != run.epoch() {
        return Err(INVALID);
    }
    Ok(info.owner)
}

/// Validate one task key is live and still belongs to the connection owner's
/// exact process group epoch.
fn validate_binder_identity(
    state: &crate::exit::State,
    key: TaskKey,
    owner: ProcessIdentity,
) -> Result<(), i32> {
    if !state.is_live(key) {
        return Err(INVALID);
    }
    let task_tgid = state
        .tasks
        .get(&key.tid)
        .map(|slot| slot.tgid)
        .ok_or(INVALID)?;
    let group_epoch = state
        .groups
        .get(&task_tgid)
        .map(|group| group.epoch)
        .ok_or(INVALID)?;
    if owner.tgid() != task_tgid || owner.epoch() != group_epoch {
        return Err(INVALID);
    }
    Ok(())
}

/// Validate a controlled Binder operation's exact live current running ticket
/// and return its task key. Uses `running_entry` once for runbook/entry/phase.
fn validate_binder_run(
    state: &mut crate::exit::State,
    run: RunTicket,
    owner: ProcessIdentity,
) -> Result<TaskKey, i32> {
    let key = TaskKey {
        tid: run.tid(),
        epoch: run.epoch(),
    };
    validate_binder_identity(state, key, owner)?;
    let dispatch = state.dispatch.as_deref_mut().ok_or(INVALID)?;
    running_entry(dispatch, key, run).ok_or(INVALID)?;
    Ok(key)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::binder::{ConnectionHandle, ProcessIdentity, ThreadIdentity};
    use crate::exit::{fk_exit_group_register, fk_exit_task_register};
    use crate::mm_lifetime::MemoryLifetime;
    use crate::resident::{Disposition, ReadySpec};
    use crate::task::{fk_process_write, Process, Task, PHASE_PUBLISHED};
    use std::sync::atomic::Ordering;

    fn spec() -> ReadySpec {
        ReadySpec {
            allowed: 1,
            rank: 10,
            since: 0,
            order: 0,
        }
    }

    fn link_operation(coordinator: &ExitCoordinator, key: TaskKey) -> Option<i64> {
        let state = coordinator.lock();
        let dispatch = state.dispatch.as_deref()?;
        dispatch
            .entries
            .get(&key)?
            .service
            .map(|link| link.operation)
    }

    fn entry_since(coordinator: &ExitCoordinator, key: TaskKey) -> Option<i64> {
        let state = coordinator.lock();
        let dispatch = state.dispatch.as_deref()?;
        Some(dispatch.entries.get(&key)?.spec.since)
    }

    fn call_waker(
        coordinator: &Arc<ExitCoordinator>,
        clock: &Arc<AtomicI64>,
        key: TaskKey,
        operation: i64,
    ) -> Waker {
        Waker::from(Arc::new(CallWake {
            coordinator: Arc::downgrade(coordinator),
            key,
            operation,
            clock: Arc::clone(clock),
        }))
    }

    struct Fixture {
        coordinator: Arc<ExitCoordinator>,
        device: Arc<BinderDevice>,
        clock: Arc<AtomicI64>,
        tgid: i32,
        tid: i32,
        group: u64,
        owner: ProcessIdentity,
        key: TaskKey,
        task: Arc<Task>,
        connection: ConnectionHandle,
        identity: ThreadIdentity,
        thread: ThreadHandle,
    }

    impl Fixture {
        fn new(tgid: i32, tid: i32) -> Self {
            let coordinator = Arc::new(ExitCoordinator::default());
            let device = Arc::new(BinderDevice::new(0x3f).unwrap());
            let clock = Arc::new(AtomicI64::new(0));
            let group = fk_exit_group_register(&coordinator, tgid);
            assert_ne!(group, 0);
            let task_epoch = fk_exit_task_register(&coordinator, tid, tgid, group);
            assert_ne!(task_epoch, 0);
            let key = TaskKey {
                tid,
                epoch: task_epoch,
            };
            let process = Process::default();
            assert_eq!(fk_process_write(&process, 0, tgid), 0);
            let task = Arc::new(Task::new(&process, tid));
            assert!(coordinator.bind_ready(
                key,
                Arc::clone(&task),
                1,
                Arc::new(MemoryLifetime::default()),
                spec()
            ));
            let owner = ProcessIdentity::new(tgid, group).unwrap();
            let connection = device.open_connection(owner).unwrap();
            let identity = ThreadIdentity::new(tid, task_epoch, owner).unwrap();
            let thread = device.bind_thread(connection, identity).unwrap();
            Self {
                coordinator,
                device,
                clock,
                tgid,
                tid,
                group,
                owner,
                key,
                task,
                connection,
                identity,
                thread,
            }
        }

        fn waker(&self, operation: i64) -> Waker {
            call_waker(&self.coordinator, &self.clock, self.key, operation)
        }

        fn stale_wake(&self, key: TaskKey, operation: i64) {
            call_waker(&self.coordinator, &self.clock, key, operation).wake();
        }

        fn replacement(&self) -> (TaskKey, Arc<Task>, ThreadHandle) {
            let epoch = fk_exit_task_register(&self.coordinator, self.tid, self.tgid, self.group);
            assert_ne!(epoch, 0);
            let key = TaskKey {
                tid: self.tid,
                epoch,
            };
            let process = Process::default();
            assert_eq!(fk_process_write(&process, 0, self.tgid), 0);
            let task = Arc::new(Task::new(&process, self.tid));
            assert!(self.coordinator.bind_ready(
                key,
                Arc::clone(&task),
                1,
                Arc::new(MemoryLifetime::default()),
                spec()
            ));
            let identity = ThreadIdentity::new(self.tid, epoch, self.owner).unwrap();
            let thread = self.device.bind_thread(self.connection, identity).unwrap();
            (key, task, thread)
        }
    }

    #[test]
    fn stale_detached_wake_after_rearm_and_cancel_is_ignored() {
        let f = Fixture::new(800, 801);
        let mut second_thread = f.thread;
        let mut second_operation = 0;
        assert!(f.coordinator.run_one(0, 0, |run, _| {
            assert_eq!(
                f.coordinator.wait_call(&f.device, &f.clock, run, f.thread),
                Ok(false)
            );
            let first_operation = link_operation(&f.coordinator, f.key).expect("first link");
            assert_eq!(fk_task_async_phase(&f.task, first_operation), PHASE_PARKED);

            f.device.retire_thread(f.thread).unwrap();
            assert_eq!(
                fk_task_async_phase(&f.task, first_operation),
                PHASE_PUBLISHED
            );
            assert_eq!(
                f.coordinator.take_call_wake(f.device.id(), run),
                Some(f.thread)
            );

            second_thread = f.device.bind_thread(f.connection, f.identity).unwrap();
            assert_ne!(
                second_thread.membership_generation(),
                f.thread.membership_generation()
            );
            assert_eq!(
                f.coordinator
                    .wait_call(&f.device, &f.clock, run, second_thread),
                Ok(false)
            );
            second_operation = link_operation(&f.coordinator, f.key).expect("second link");
            assert_ne!(second_operation, first_operation);

            f.stale_wake(f.key, first_operation);
            assert_eq!(
                link_operation(&f.coordinator, f.key),
                Some(second_operation)
            );
            assert_eq!(fk_task_async_phase(&f.task, second_operation), PHASE_PARKED);
            assert_eq!(f.coordinator.take_call_wake(f.device.id(), run), None);

            // Unresolved wait forces Park even when the callback asks Requeue.
            Disposition::Requeue
        }));

        f.clock.store(42, Ordering::Release);
        f.device.retire_thread(second_thread).unwrap();
        assert_eq!(entry_since(&f.coordinator, f.key), Some(42));
        let mut taken = None;
        assert!(f.coordinator.run_one(0, 42, |run, _| {
            taken = f.coordinator.take_call_wake(f.device.id(), run);
            Disposition::Exit
        }));
        assert_eq!(taken, Some(second_thread));

        // A cancelled wait's late wake cannot touch a fresh task that reuses
        // the TID and arms its own Binder wait.
        let (fresh_key, fresh_task, fresh_thread) = f.replacement();
        let mut fresh_operation = 0;
        assert!(f.coordinator.run_one(0, 42, |run, _| {
            assert_eq!(
                f.coordinator
                    .wait_call(&f.device, &f.clock, run, fresh_thread),
                Ok(false)
            );
            fresh_operation = link_operation(&f.coordinator, fresh_key).expect("fresh link");
            assert_ne!(fresh_operation, second_operation);
            f.stale_wake(f.key, second_operation);
            assert_eq!(
                link_operation(&f.coordinator, fresh_key),
                Some(fresh_operation)
            );
            assert_eq!(
                fk_task_async_phase(&fresh_task, fresh_operation),
                PHASE_PARKED
            );
            Disposition::Park
        }));
    }

    #[test]
    fn provisional_link_without_guard_does_not_strand_requeue() {
        let f = Fixture::new(900, 901);
        let mut stale_guard = None;
        let mut old_operation = 0;
        let mut first_run = None;
        assert!(f.coordinator.run_one(0, 0, |run, _| {
            first_run = Some(run);
            old_operation = f
                .coordinator
                .reserve_binder_wait(run, f.thread, f.owner)
                .expect("provisional reserve");
            assert_eq!(link_operation(&f.coordinator, f.key), Some(old_operation));
            assert_eq!(fk_task_async_phase(&f.task, old_operation), PHASE_PARKED);
            stale_guard = Some(
                f.device
                    .arm_call_wait(f.thread, f.waker(old_operation))
                    .unwrap()
                    .expect("armed wait"),
            );
            Disposition::Requeue
        }));
        let first_run = first_run.expect("first run ticket");

        let mut new_operation = 0;
        assert!(
            f.coordinator.run_one(0, 1, |run, _| {
                // Settlement canceled the provisional link and preserved
                // Requeue, so this run starts a fresh operation in a clear slot.
                assert_eq!(link_operation(&f.coordinator, f.key), None);
                f.coordinator
                    .submit_service(run, 0x55)
                    .expect("service slot clear");
                new_operation = link_operation(&f.coordinator, f.key).expect("new link");
                assert_eq!(fk_task_async_phase(&f.task, new_operation), PHASE_PARKED);

                // A stale guard commit from the old provisional operation fails
                // without touching the new operation; its guard drops after the
                // coordinator lock and cancels the old Binder registration.
                assert_eq!(
                    f.coordinator.finish_binder_wait(
                        f.key,
                        first_run,
                        old_operation,
                        Ok(Some(stale_guard.take().expect("old guard"))),
                    ),
                    Err(-22)
                );
                assert_eq!(link_operation(&f.coordinator, f.key), Some(new_operation));
                assert_eq!(fk_task_async_phase(&f.task, new_operation), PHASE_PARKED);
                let probe = f
                    .device
                    .arm_call_wait(f.thread, f.waker(new_operation))
                    .unwrap()
                    .expect("old wait canceled");
                drop(probe);

                // A late wake for the old operation cannot disturb the new slot.
                f.stale_wake(f.key, old_operation);
                assert_eq!(link_operation(&f.coordinator, f.key), Some(new_operation));
                assert_eq!(fk_task_async_phase(&f.task, new_operation), PHASE_PARKED);
                assert_eq!(f.coordinator.take_call_wake(f.device.id(), run), None);
                Disposition::Exit
            }),
            "provisional link must not strand a Requeue"
        );
        assert!(new_operation > 0);
    }

    #[test]
    fn published_wake_before_guard_commit_survives_current_run() {
        let f = Fixture::new(950, 951);
        let mut operation = 0;
        let mut taken = None;
        let mut again = None;
        assert!(f.coordinator.run_one(0, 0, |run, _| {
            operation = f
                .coordinator
                .reserve_binder_wait(run, f.thread, f.owner)
                .expect("reserve");
            let guard = f
                .device
                .arm_call_wait(f.thread, f.waker(operation))
                .unwrap()
                .expect("armed wait");
            f.device.retire_thread(f.thread).unwrap();
            assert_eq!(fk_task_async_phase(&f.task, operation), PHASE_PUBLISHED);
            assert_eq!(f.coordinator.take_call_wake(f.device.id(), run), None);
            assert_eq!(
                f.coordinator
                    .finish_binder_wait(f.key, run, operation, Ok(Some(guard))),
                Ok(false)
            );
            assert_eq!(fk_task_async_phase(&f.task, operation), PHASE_PUBLISHED);
            taken = f.coordinator.take_call_wake(f.device.id(), run);
            again = f.coordinator.take_call_wake(f.device.id(), run);
            Disposition::Exit
        }));
        assert_eq!(taken, Some(f.thread));
        assert_eq!(again, None);
        assert!(operation > 0);
    }

    #[test]
    fn published_provisional_before_settlement_keeps_park_and_clears_slot() {
        let f = Fixture::new(1000, 1001);
        let mut operation = 0;
        assert!(f.coordinator.run_one(0, 0, |run, _| {
            operation = f
                .coordinator
                .reserve_binder_wait(run, f.thread, f.owner)
                .expect("reserve");
            let guard = f
                .device
                .arm_call_wait(f.thread, f.waker(operation))
                .unwrap()
                .expect("armed wait");
            f.device.retire_thread(f.thread).unwrap();
            assert_eq!(fk_task_async_phase(&f.task, operation), PHASE_PUBLISHED);
            drop(guard);
            Disposition::Park
        }));
        assert!(!f.coordinator.run_one(0, 1, |_, _| panic!("requeued early")));
        assert!(f.coordinator.wake_parked(f.key, 7));
        let mut new_operation = 0;
        assert!(f.coordinator.run_one(0, 7, |run, _| {
            assert_eq!(link_operation(&f.coordinator, f.key), None);
            f.coordinator
                .submit_service(run, 0x77)
                .expect("service slot clear");
            new_operation = link_operation(&f.coordinator, f.key).expect("new link");
            Disposition::Exit
        }));
        assert!(operation > 0);
        assert!(new_operation > 0);
    }
}
