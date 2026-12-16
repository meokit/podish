//! Controlled Rust deadline waits over the shared task async operation and
//! session `DeadlineQueue`. A deadline wait shares the dispatch entry's single
//! service link slot with scalar, page, Binder and PI waits. The queue owns
//! only the pending task key; the globally unique task async operation id is
//! the ticket and the wheel is the only timer store.
//!
//! The scheduler watermark starts at zero and only `advance_deadlines` moves
//! it monotonically. The separate clock consumer registration uses a weak
//! `DeadlineWait` guard over one owned `LaneDoorbell`; notifications are retry
//! hints only, and teardown offlines the doorbell so waiters observe `Offline`.

use super::super::DispatchState;
use super::private_futex::TIMED_OUT;
use super::{publish_and_wake, running_entry, submit_link, ServiceLinkTicket, BUSY, INVALID};
use crate::exit::{ExitCoordinator, TaskKey};
use crate::resident::execution::RunTicket;
use crate::resident::{LaneDoorbell, LaneToken, RecheckBusy, WaitOutcome};
use crate::task::fk_task_async_take;
use crate::timer::DeadlineQueue;
use std::sync::{Arc, Weak};
use std::time::Duration;

const RESULT_EXPIRED: i64 = 0;
const RESULT_CANCELLED: i64 = 1;

/// Opaque, globally unique deadline wait ticket. Its id is the task's global
/// async operation, so stale and foreign handles never alias a live wait.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct DeadlineTicket(i64);

/// Published outcome of one deadline wait, delivered exactly once.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum DeadlineResult {
    Expired,
    Cancelled,
}

/// Pending waits and one clock-consumer registration owned by `ServiceState`.
#[derive(Default)]
pub(crate) struct DeadlineState {
    queue: DeadlineQueue<TaskKey>,
    bell: Option<Arc<LaneDoorbell>>,
    registration: Option<LaneToken>,
}

impl Drop for DeadlineState {
    fn drop(&mut self) {
        self.registration = None;
        if let Some(bell) = self.bell.as_ref() {
            if let Some(epoch) = bell.epoch() {
                let _ = bell.offline(epoch);
            }
        }
    }
}

impl DeadlineState {
    fn mutate<R>(&mut self, apply: impl FnOnce(&mut DeadlineQueue<TaskKey>) -> R) -> R {
        let Some(token) = self.registration else {
            return apply(&mut self.queue);
        };
        let before = self.queue.next_deadline();
        let result = apply(&mut self.queue);
        let after = self.queue.next_deadline();
        if after != before {
            if let Some(bell) = self.bell.as_ref() {
                let _ = bell.notify(token.epoch());
            }
        }
        result
    }

    pub(super) fn now(&self) -> i64 {
        self.queue.now()
    }

    pub(super) fn next_deadline(&mut self) -> Option<i64> {
        self.queue.next_deadline()
    }

    pub(super) fn insert(&mut self, operation: i64, deadline: i64, key: TaskKey) -> bool {
        self.mutate(|queue| queue.insert(operation, deadline, key))
    }

    pub(super) fn remove_pending(&mut self, operation: i64) -> Option<TaskKey> {
        self.mutate(|queue| queue.remove(operation))
    }

    /// Remove the timers of a batch of already-woken futex waiters in one
    /// deadline mutation so a clock consumer sees at most one minimum check.
    pub(super) fn remove_timers(&mut self, woken: &[(i64, TaskKey)]) {
        if woken.is_empty() {
            return;
        }
        self.mutate(|queue| {
            for (operation, _) in woken {
                let _ = queue.remove(*operation);
            }
        });
    }

    pub(super) fn advance(&mut self, now: i64) -> Vec<(i64, TaskKey)> {
        if now <= self.queue.now() {
            return Vec::new();
        }
        self.mutate(|queue| queue.advance(now))
    }

    fn arm(&mut self) -> Option<(Arc<LaneDoorbell>, LaneToken, Option<i64>)> {
        if self.registration.is_some() {
            return None;
        }
        let bell = match self.bell.as_ref() {
            Some(bell) => Arc::clone(bell),
            None => {
                let bell = Arc::new(LaneDoorbell::new().ok()?);
                self.bell = Some(Arc::clone(&bell));
                bell
            }
        };
        if bell.epoch().is_none() {
            bell.online().ok()?;
        }
        let token = bell.capture()?;
        let deadline = self.queue.next_deadline();
        self.registration = Some(token);
        Some((bell, token, deadline))
    }

    fn disarm(&mut self, token: LaneToken) {
        if self.registration != Some(token) {
            return;
        }
        self.registration = None;
        if let Some(bell) = self.bell.as_ref() {
            let _ = bell.offline(token.epoch());
        }
    }
}

/// Weak RAII registration for the single clock consumer. The handle keeps the
/// session alive only while its owner does; dropping it cancels exactly its
/// own token and teardown offlines the registration.
pub struct DeadlineWait {
    coordinator: Weak<ExitCoordinator>,
    bell: Arc<LaneDoorbell>,
    token: LaneToken,
    deadline: Option<i64>,
}

impl DeadlineWait {
    /// Absolute minimum deadline captured atomically at arm, or `None` when
    /// the queue was empty.
    pub fn deadline(&self) -> Option<i64> {
        self.deadline
    }

    /// Nonblocking Browser event-loop recheck of this exact registration.
    pub fn recheck(&self) -> Result<Option<WaitOutcome>, RecheckBusy> {
        self.bell.recheck(self.token)
    }

    /// Wait for a retry hint, offline state or timeout.
    pub fn wait(&self, timeout: Duration) -> WaitOutcome {
        self.bell.wait(self.token, timeout)
    }
}

impl Drop for DeadlineWait {
    fn drop(&mut self) {
        let Some(coordinator) = self.coordinator.upgrade() else {
            return;
        };
        let mut state = coordinator.lock();
        if let Some(dispatch) = state.dispatch.as_deref_mut() {
            dispatch.service.deadlines.disarm(self.token);
        }
    }
}

pub(crate) fn arm_wait(coordinator: &Arc<ExitCoordinator>) -> Option<DeadlineWait> {
    let mut state = coordinator.lock();
    let created = state.dispatch.is_none();
    if created {
        state.dispatch = Some(Box::new(DispatchState::default()));
    }
    let armed = state
        .dispatch
        .as_deref_mut()
        .and_then(|dispatch| dispatch.service.deadlines.arm());
    let Some((bell, token, deadline)) = armed else {
        if created {
            state.dispatch = None;
        }
        return None;
    };
    Some(DeadlineWait {
        coordinator: Arc::downgrade(coordinator),
        bell,
        token,
        deadline,
    })
}

impl ExitCoordinator {
    /// Arm one deadline wait for this exact live running ticket.
    pub(crate) fn arm_deadline(
        &self,
        run: RunTicket,
        deadline: i64,
    ) -> Result<DeadlineTicket, i32> {
        let key = TaskKey {
            tid: run.tid(),
            epoch: run.epoch(),
        };
        let mut state = self.lock();
        if !state.is_live(key) {
            return Err(INVALID);
        }
        let (immediate, ticket, watermark) = {
            let dispatch = state.dispatch.as_deref_mut().ok_or(INVALID)?;
            let (entry, service) = running_entry(dispatch, key, run).ok_or(INVALID)?;
            let watermark = service.deadlines.now();
            let immediate = deadline <= watermark;
            let ticket = submit_link(
                entry,
                |operation| {
                    let ticket = DeadlineTicket(operation);
                    if !immediate && !service.deadlines.insert(operation, deadline, key) {
                        return Err(BUSY);
                    }
                    Ok(ticket)
                },
                ServiceLinkTicket::Deadline,
            )?;
            (immediate, ticket, watermark)
        };
        if immediate {
            publish_and_wake(&mut state, key, ticket.0, RESULT_EXPIRED, watermark);
        }
        Ok(ticket)
    }

    /// Consume this task's exact published deadline result once while `run` is
    /// its live exact current execution. Wrong typed or stale takes are inert.
    pub(crate) fn take_deadline(&self, run: RunTicket) -> Option<(DeadlineTicket, DeadlineResult)> {
        let key = TaskKey {
            tid: run.tid(),
            epoch: run.epoch(),
        };
        let mut state = self.lock();
        if !state.is_live(key) {
            return None;
        }
        let dispatch = state.dispatch.as_deref_mut()?;
        let (entry, _) = running_entry(dispatch, key, run)?;
        let link = entry.service?;
        let ServiceLinkTicket::Deadline(ticket) = link.ticket else {
            return None;
        };
        if ticket.0 != link.operation {
            return None;
        }
        let mut stored = 0i64;
        if fk_task_async_take(&entry.task, link.operation, &mut stored) != 1 {
            return None;
        }
        let result = match stored {
            RESULT_EXPIRED => DeadlineResult::Expired,
            RESULT_CANCELLED => DeadlineResult::Cancelled,
            _ => unreachable!("published deadline result"),
        };
        entry.service = None;
        Some((ticket, result))
    }

    /// Cancel one exact pending deadline wait.
    pub(crate) fn cancel_deadline(&self, ticket: DeadlineTicket, now: i64) -> bool {
        let mut state = self.lock();
        let key = {
            let Some(dispatch) = state.dispatch.as_deref_mut() else {
                return false;
            };
            let Some(key) = dispatch.service.deadlines.remove_pending(ticket.0) else {
                return false;
            };
            key
        };
        publish_and_wake(&mut state, key, ticket.0, RESULT_CANCELLED, now);
        true
    }

    /// Advance the scheduler watermark monotonically and publish expired waits.
    pub(crate) fn advance_deadlines(&self, now: i64) -> usize {
        let mut state = self.lock();
        if state.dispatch.is_none() {
            if now <= 0 {
                return 0;
            }
            state.dispatch = Some(Box::new(DispatchState::default()));
        }
        let expired = {
            let Some(dispatch) = state.dispatch.as_deref_mut() else {
                return 0;
            };
            dispatch.service.deadlines.advance(now)
        };
        let count = expired.len();
        for (operation, key) in expired {
            let result = {
                let dispatch = state
                    .dispatch
                    .as_deref_mut()
                    .expect("expired deadline dispatch");
                let link = dispatch
                    .entries
                    .get_mut(&key)
                    .and_then(|entry| entry.service)
                    .expect("expired deadline service link");
                assert_eq!(link.operation, operation, "expired deadline operation");
                match link.ticket {
                    ServiceLinkTicket::Deadline(ticket) => {
                        assert_eq!(ticket.0, operation, "expired deadline ticket");
                        RESULT_EXPIRED
                    }
                    ServiceLinkTicket::Futex(ticket) => {
                        assert_eq!(ticket.operation, operation, "expired futex operation");
                        assert_eq!(
                            dispatch.service.futexes.remove(ticket.key, operation),
                            Some(key)
                        );
                        i64::from(TIMED_OUT)
                    }
                    _ => unreachable!("expired deadline link kind"),
                }
            };
            publish_and_wake(&mut state, key, operation, result, now);
        }
        count
    }

    /// Absolute minimum pending deadline.
    pub(crate) fn next_deadline(&self) -> Option<i64> {
        let mut state = self.lock();
        let dispatch = state.dispatch.as_deref_mut()?;
        dispatch.service.deadlines.next_deadline()
    }
}

#[cfg(test)]
mod tests {
    use super::super::ServiceState;
    use crate::exit::TaskKey;
    use crate::resident::WaitOutcome;

    #[test]
    fn abandonment_offlines_clock_consumer_and_clears_queue() {
        let mut service = ServiceState::default();
        let (bell, token, deadline) = service.deadlines.arm().expect("clock consumer");
        assert_eq!(deadline, None);
        let key = TaskKey { tid: 7, epoch: 1 };
        assert!(service.deadlines.insert(11, 50, key));
        assert!(service.deadlines.insert(12, 100, key));
        assert_eq!(service.deadlines.next_deadline(), Some(50));
        assert_eq!(bell.recheck(token), Ok(Some(WaitOutcome::Notified)));

        service.abandon_deadlines();

        assert_eq!(bell.recheck(token), Ok(Some(WaitOutcome::Offline)));
        assert_eq!(service.deadlines.next_deadline(), None);
    }
}
