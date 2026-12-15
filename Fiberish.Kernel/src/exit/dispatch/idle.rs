//! Controlled per-lane idle handoff built on the resident lane doorbell.
//!
//! Registrations are owned by the live `DispatchState` under the coordinator
//! mutex. `arm` checks readiness and execution ownership atomically with the
//! doorbell capture, so a publisher either sees the registration (and
//! notifies it after publication) or the lane sees the published work when it
//! arms and retries selection. Dropping `IdleWait` cancels exactly its own
//! token; teardown offlines every registered bell and wakes held waits.

use super::DispatchState;
use crate::exit::ExitCoordinator;
use crate::resident::{LaneDoorbell, LaneToken, RecheckBusy, WaitOutcome};
use std::sync::{Arc, Weak};
use std::time::Duration;

const LANES: u32 = 64;
const LANE_COUNT: usize = LANES as usize;

struct LaneBell {
    bell: Arc<LaneDoorbell>,
    token: LaneToken,
}

pub(super) struct IdleRegistry {
    registered: u64,
    slots: [Option<LaneBell>; LANE_COUNT],
}

impl Default for IdleRegistry {
    fn default() -> Self {
        Self {
            registered: 0,
            slots: std::array::from_fn(|_| None),
        }
    }
}

impl IdleRegistry {
    pub(super) fn is_registered(&self, lane: u32) -> bool {
        lane < LANES && self.registered & (1u64 << lane) != 0
    }

    pub(super) fn registered_mask(&self) -> u64 {
        self.registered
    }

    pub(super) fn arm(&mut self, lane: u32) -> Option<(Arc<LaneDoorbell>, LaneToken)> {
        if lane >= LANES {
            return None;
        }
        let index = lane as usize;
        let bell = match self.slots[index].as_ref() {
            Some(slot) => Arc::clone(&slot.bell),
            None => Arc::new(LaneDoorbell::new().ok()?),
        };
        if bell.epoch().is_none() {
            bell.online().ok()?;
        }
        let token = bell.capture()?;
        match &mut self.slots[index] {
            Some(slot) => slot.token = token,
            slot => {
                *slot = Some(LaneBell {
                    bell: Arc::clone(&bell),
                    token,
                });
            }
        }
        self.registered |= 1u64 << lane;
        Some((bell, token))
    }

    pub(super) fn disarm(&mut self, lane: u32, token: LaneToken) {
        if !self.is_registered(lane) {
            return;
        }
        let Some(slot) = self.slots[lane as usize].as_ref() else {
            return;
        };
        if slot.token != token {
            return;
        }
        let bell = Arc::clone(&slot.bell);
        self.registered &= !(1u64 << lane);
        let _ = bell.offline(token.epoch());
    }

    pub(super) fn notify_allowed(&self, allowed: u64) {
        let mut mask = self.registered & allowed;
        while mask != 0 {
            let lane = mask.trailing_zeros() as usize;
            mask &= mask - 1;
            if let Some(slot) = self.slots[lane].as_ref() {
                let _ = slot.bell.notify(slot.token.epoch());
            }
        }
    }

    pub(super) fn offline_all(&mut self) {
        self.registered = 0;
        for slot in &mut self.slots {
            if let Some(entry) = slot.take() {
                if let Some(epoch) = entry.bell.epoch() {
                    let _ = entry.bell.offline(epoch);
                }
            }
        }
    }
}

/// Registration for one idle lane. The handle keeps the session alive only
/// while its owner does; it retains no strong reference to the coordinator.
pub struct IdleWait {
    coordinator: Weak<ExitCoordinator>,
    lane: u32,
    token: LaneToken,
    bell: Arc<LaneDoorbell>,
}

impl IdleWait {
    /// Wait for a retry notification, offline state or timeout.
    pub fn wait(&self, timeout: Duration) -> WaitOutcome {
        self.bell.wait(self.token, timeout)
    }

    /// Nonblocking Browser event-loop recheck of this exact registration.
    pub fn recheck(&self) -> Result<Option<WaitOutcome>, RecheckBusy> {
        self.bell.recheck(self.token)
    }
}

impl Drop for IdleWait {
    fn drop(&mut self) {
        let Some(coordinator) = self.coordinator.upgrade() else {
            return;
        };
        let mut state = coordinator.lock();
        if let Some(dispatch) = state.dispatch.as_deref_mut() {
            dispatch.idle.disarm(self.lane, self.token);
        }
    }
}

pub(crate) fn arm(coordinator: &Arc<ExitCoordinator>, lane: u32, now: i64) -> Option<IdleWait> {
    if lane >= LANES {
        return None;
    }
    let mut state = coordinator.lock();
    if let Some(dispatch) = state.dispatch.as_deref() {
        if dispatch.idle.is_registered(lane) || dispatch.runbook.lane_busy(lane) {
            return None;
        }
        let ready = dispatch.queue.pick(lane, now, |ticket| {
            super::resolve_ready(dispatch, ticket).map(|(_, spec)| spec)
        });
        if ready.is_some() {
            return None;
        }
    }
    let created = state.dispatch.is_none();
    if created {
        state.dispatch = Some(Box::new(DispatchState::default()));
    }
    let armed = state
        .dispatch
        .as_deref_mut()
        .and_then(|dispatch| dispatch.idle.arm(lane));
    let Some((bell, token)) = armed else {
        if created {
            state.dispatch = None;
        }
        return None;
    };
    Some(IdleWait {
        coordinator: Arc::downgrade(coordinator),
        lane,
        token,
        bell,
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::exit::controlled::DispatchSession;
    use crate::exit::dispatch::Disposition;
    use crate::scheduler::ReadySpec;
    use std::sync::mpsc;
    use std::time::Duration;

    fn spec(allowed: u64, order: i64) -> ReadySpec {
        ReadySpec {
            allowed,
            rank: 10,
            since: 0,
            order,
        }
    }

    fn assert_send_sync<T: Send + Sync>() {}

    #[test]
    fn handle_is_send_sync_and_arm_rejects_invalid_busy_armed_and_ready_lanes() {
        assert_send_sync::<IdleWait>();
        let session = DispatchSession::default();
        assert!(session.arm_idle(64, 0).is_none());
        assert!(session.arm_idle(u32::MAX, 0).is_none());

        let group = session.create_group(100).unwrap();
        let task = group.admit(101, 1, spec(1, 0)).unwrap();
        // Eligible ready work rejects arming without consuming the task.
        assert!(session.arm_idle(0, 0).is_none());
        let mut ran = 0;
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 0,
                |ticket| {
                    assert_eq!(ticket.tid(), 101);
                    ran += 1;
                    Disposition::Exit
                }
            ),
            1
        );
        assert_eq!(ran, 1);

        let idle = session.arm_idle(0, 0).expect("idle lane");
        assert!(session.arm_idle(0, 0).is_none(), "already armed lane");
        drop(idle);
        drop(task);
    }

    #[test]
    fn armed_lane_rejects_run_ready_and_notify_before_wait_is_visible() {
        let session = DispatchSession::default();
        let group = session.create_group(110).unwrap();
        let idle = session.arm_idle(0, 0).unwrap();
        let _task = group.admit(111, 1, spec(1, 0)).unwrap();
        assert_eq!(idle.recheck(), Ok(Some(WaitOutcome::Notified)));
        assert_eq!(idle.wait(Duration::ZERO), WaitOutcome::Notified);
        assert_eq!(
            session.run_ready(0, 5, || 0, |_| panic!("armed lane ran ready work")),
            0
        );
        drop(idle);
        let mut ran = 0;
        assert_eq!(
            session.run_ready(
                0,
                5,
                || 0,
                |ticket| {
                    assert_eq!(ticket.tid(), 111);
                    ran += 1;
                    Disposition::Exit
                }
            ),
            1
        );
        assert_eq!(ran, 1);
    }

    #[test]
    fn bind_ready_notifies_only_registered_allowed_lanes() {
        let session = DispatchSession::default();
        let group = session.create_group(120).unwrap();
        let idle0 = session.arm_idle(0, 0).unwrap();
        let idle1 = session.arm_idle(1, 0).unwrap();
        let idle2 = session.arm_idle(2, 0).unwrap();
        let _task = group.admit(121, 2, spec(1, 0)).unwrap();
        assert_eq!(idle0.wait(Duration::ZERO), WaitOutcome::Notified);
        assert_eq!(idle1.recheck(), Ok(None));
        assert_eq!(idle1.wait(Duration::ZERO), WaitOutcome::TimedOut);
        assert_eq!(idle2.recheck(), Ok(None));
        assert_eq!(idle2.wait(Duration::ZERO), WaitOutcome::TimedOut);
    }

    #[test]
    fn requeue_notifies_only_registered_allowed_lanes() {
        let session = Arc::new(DispatchSession::default());
        let group = session.create_group(130).unwrap();
        let _task = group.admit(131, 3, spec(3, 0)).unwrap();
        let worker = Arc::clone(&session);
        let mut lane1_idle = None;
        let mut lane2_idle = None;
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 0,
                |ticket| {
                    assert_eq!(ticket.tid(), 131);
                    lane1_idle = worker.arm_idle(1, 0);
                    lane2_idle = worker.arm_idle(2, 0);
                    Disposition::Requeue
                }
            ),
            1
        );
        let lane1_idle = lane1_idle.expect("allowed lane idle");
        let lane2_idle = lane2_idle.expect("unallowed lane idle");
        assert_eq!(lane1_idle.wait(Duration::ZERO), WaitOutcome::Notified);
        assert_eq!(lane2_idle.recheck(), Ok(None));
        assert_eq!(lane2_idle.wait(Duration::ZERO), WaitOutcome::TimedOut);
        drop(lane1_idle);
        drop(lane2_idle);
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 0,
                |ticket| {
                    assert_eq!(ticket.tid(), 131);
                    Disposition::Exit
                }
            ),
            1
        );
    }

    #[test]
    fn wake_parked_notifies_only_registered_allowed_lanes() {
        let session = DispatchSession::default();
        let group = session.create_group(140).unwrap();
        let task = group.admit(141, 4, spec(3, 0)).unwrap();
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 0,
                |ticket| {
                    assert_eq!(ticket.tid(), 141);
                    Disposition::Park
                }
            ),
            1
        );
        let idle0 = session.arm_idle(0, 0).unwrap();
        let idle1 = session.arm_idle(1, 0).unwrap();
        let idle2 = session.arm_idle(2, 0).unwrap();
        assert!(task.wake(1));
        assert_eq!(idle0.wait(Duration::ZERO), WaitOutcome::Notified);
        assert_eq!(idle1.wait(Duration::ZERO), WaitOutcome::Notified);
        assert_eq!(idle2.recheck(), Ok(None));
        assert_eq!(idle2.wait(Duration::ZERO), WaitOutcome::TimedOut);
    }

    #[test]
    fn failed_wake_and_failed_admission_do_not_notify() {
        let session = DispatchSession::default();
        let group = session.create_group(150).unwrap();
        let task = group.admit(151, 5, spec(1, 0)).unwrap();
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 0,
                |ticket| {
                    assert_eq!(ticket.tid(), 151);
                    Disposition::Park
                }
            ),
            1
        );
        let idle = session.arm_idle(0, 0).unwrap();
        assert!(task.close());
        assert!(!task.wake(1));
        assert_eq!(idle.wait(Duration::ZERO), WaitOutcome::TimedOut);
        drop(idle);

        let idle = session.arm_idle(0, 0).unwrap();
        assert!(group.admit(152, 0, spec(1, 0)).is_none());
        assert!(group.admit(153, 6, spec(0, 0)).is_none());
        assert_eq!(idle.wait(Duration::ZERO), WaitOutcome::TimedOut);
    }

    #[test]
    fn lane_holding_execution_right_rejects_arm_while_other_lane_arms() {
        let session = DispatchSession::default();
        let group = session.create_group(160).unwrap();
        let _task = group.admit(161, 7, spec(1, 0)).unwrap();
        let mut rejected_busy = false;
        let mut other_idle = None;
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 0,
                |ticket| {
                    assert_eq!(ticket.tid(), 161);
                    rejected_busy = session.arm_idle(0, 0).is_none();
                    other_idle = session.arm_idle(1, 0);
                    Disposition::Exit
                }
            ),
            1
        );
        assert!(rejected_busy);
        let other = other_idle.expect("idle lane");
        assert_eq!(other.wait(Duration::ZERO), WaitOutcome::TimedOut);
    }

    #[test]
    fn drop_cancels_registration_permits_reuse_and_does_not_leave_a_stale_wake() {
        let session = DispatchSession::default();
        let group = session.create_group(170).unwrap();
        let idle = session.arm_idle(0, 0).unwrap();
        drop(idle);
        let reused = session.arm_idle(0, 0).expect("reuse after drop");
        assert_eq!(reused.recheck(), Ok(None));
        drop(reused);

        let _task = group.admit(171, 8, spec(1, 0)).unwrap();
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 0,
                |ticket| {
                    assert_eq!(ticket.tid(), 171);
                    Disposition::Park
                }
            ),
            1
        );
        let fresh = session.arm_idle(0, 0).expect("fresh registration");
        assert_eq!(fresh.wait(Duration::ZERO), WaitOutcome::TimedOut);
    }

    #[test]
    fn teardown_offlines_held_idle_wait_and_wakes_a_parked_waiter() {
        let session = DispatchSession::default();
        let group = session.create_group(180).unwrap();
        let idle = session.arm_idle(0, 0).unwrap();
        drop(session);
        drop(group);
        assert_eq!(idle.wait(Duration::ZERO), WaitOutcome::Offline);
        assert_eq!(idle.recheck(), Ok(Some(WaitOutcome::Offline)));
        drop(idle);

        let session = DispatchSession::default();
        let group = session.create_group(181).unwrap();
        let idle = session.arm_idle(1, 0).unwrap();
        let (started_tx, started_rx) = mpsc::channel();
        let outcome = std::thread::scope(|scope| {
            let handle = scope.spawn(move || {
                started_tx.send(()).unwrap();
                idle.wait(Duration::from_secs(5))
            });
            started_rx.recv().unwrap();
            drop(session);
            drop(group);
            handle.join().unwrap()
        });
        assert_eq!(outcome, WaitOutcome::Offline);
    }
}
