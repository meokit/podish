//! Controlled per-MM admission gate for one Rust dispatch session.
//!
//! A `MemoryPause` freezes admission for one exact retained `MemoryLifetime`
//! inside the controlled `DispatchGroup`/`DispatchSession` API. Gate state
//! lives in `DispatchState` under the existing `ExitCoordinator` mutex and is
//! keyed by exact `Arc<MemoryLifetime>` identity, not by TGID or TID. Pausing
//! records sticky `InterruptReason::Invalidate` on the exact executing tickets
//! of that MM (including closing records) without allocating a public receipt
//! sequence. It does not wait for workers, mutate memory, synchronize TLBs or
//! claim that old translations are gone. Dropping a pause releases admission
//! early, which cannot retract interrupts already recorded on those tickets.
//!
//! Multiple disjoint pauses may be held at once. Releasing one pause restores
//! notifications only for live ready work of its exact MM, without mutating
//! the ready queue or touching unrelated MMs.

use super::{resolve_ready, DispatchState, Phase};
use crate::exit::{ExitCoordinator, TaskKey};
use crate::mm_lifetime::MemoryLifetime;
use crate::resident::execution::{allocate_local_generation, RunTicket};
use std::collections::HashMap;
use std::sync::Arc;

pub(super) struct MemoryPauses {
    next_generation: u64,
    // Keyed by the retained `Arc<MemoryLifetime>` pointer identity. The handle
    // owns its Arc until after removal from this map, so the pointer key never
    // escapes and is never dereferenced here.
    paused: HashMap<usize, u64>,
}

impl Default for MemoryPauses {
    fn default() -> Self {
        Self {
            next_generation: 1,
            paused: HashMap::new(),
        }
    }
}

impl MemoryPauses {
    fn key(mm: &Arc<MemoryLifetime>) -> usize {
        Arc::as_ptr(mm) as usize
    }

    pub(super) fn is_paused(&self, mm: &Arc<MemoryLifetime>) -> bool {
        if self.paused.is_empty() {
            return false;
        }
        self.paused.contains_key(&Self::key(mm))
    }

    fn allocate_generation(&mut self) -> Option<u64> {
        allocate_local_generation(&mut self.next_generation)
    }

    fn is_registered(&self, key: usize, generation: u64) -> bool {
        self.paused.get(&key) == Some(&generation)
    }

    fn insert(&mut self, key: usize, generation: u64) {
        self.paused.insert(key, generation);
    }

    fn release(&mut self, key: usize, generation: u64) -> bool {
        if !self.is_registered(key, generation) {
            return false;
        }
        self.paused.remove(&key);
        true
    }
}

pub(crate) fn pause(
    coordinator: &Arc<ExitCoordinator>,
    tgid: i32,
    epoch: u64,
    mm: &Arc<MemoryLifetime>,
) -> Option<MemoryPause> {
    let mut state = coordinator.lock();
    if !state
        .groups
        .get(&tgid)
        .is_some_and(|group| group.epoch == epoch)
    {
        return None;
    }
    let generation = if let Some(dispatch) = state.dispatch.as_deref_mut() {
        if dispatch.pauses.is_paused(mm) {
            return None;
        }
        dispatch.pauses.allocate_generation()?
    } else {
        let mut fresh = Box::new(DispatchState::default());
        let generation = fresh.pauses.allocate_generation()?;
        state.dispatch = Some(fresh);
        generation
    };
    let dispatch = state.dispatch.as_deref_mut()?;
    let mm_key = MemoryPauses::key(mm);
    let mut tickets = Vec::new();
    let target_mask = {
        let entries = &dispatch.entries;
        let runbook = &mut dispatch.runbook;
        runbook.invalidate_matching(
            |tid, epoch| {
                entries
                    .get(&TaskKey { tid, epoch })
                    .is_some_and(|entry| Arc::ptr_eq(&entry.mm, mm))
            },
            |ticket| tickets.push(ticket),
        )
    };
    dispatch.pauses.insert(mm_key, generation);
    Some(MemoryPause {
        coordinator: Arc::clone(coordinator),
        mm: Arc::clone(mm),
        generation,
        target_mask,
        tickets: tickets.into_boxed_slice(),
    })
}

/// Admission pause for one exact controlled memory lifetime.
///
/// Non-`Clone`, `Send + Sync`, and owning the coordinator keeps the gate state
/// alive until this handle is dropped. While held, ready work of the paused MM
/// stays queued but is ineligible for selection, idle arming and idle
/// notifications even after every captured ticket retired. Dropping it
/// cancels admission exclusion and restores notifications for live ready work
/// of that MM; it cannot retract sticky `InterruptReason::Invalidate` requests
/// already recorded on executing tickets.
pub struct MemoryPause {
    coordinator: Arc<ExitCoordinator>,
    mm: Arc<MemoryLifetime>,
    generation: u64,
    target_mask: u64,
    tickets: Box<[RunTicket]>,
}

impl MemoryPause {
    /// Checked monotonically increasing nonzero generation for this session.
    pub fn generation(&self) -> u64 {
        self.generation
    }

    /// Initial set of lanes whose exact executing tickets were frozen.
    pub fn target_mask(&self) -> u64 {
        self.target_mask
    }

    /// Exact captured tickets that are still current, by their original lane.
    /// Missing expected session state fails closed instead of reporting drained.
    pub fn remaining_mask(&self) -> u64 {
        let state = self.coordinator.lock();
        let Some(dispatch) = state.dispatch.as_deref() else {
            return u64::MAX;
        };
        if !dispatch
            .pauses
            .is_registered(MemoryPauses::key(&self.mm), self.generation)
        {
            return u64::MAX;
        }
        let mut remaining = 0u64;
        for &ticket in self.tickets.iter() {
            if dispatch.runbook.is_current(ticket) {
                remaining |= 1u64 << ticket.lane();
            }
        }
        remaining
    }

    /// Whether every captured ticket has retired.
    pub fn is_drained(&self) -> bool {
        self.remaining_mask() == 0
    }
}

impl Drop for MemoryPause {
    fn drop(&mut self) {
        let mut state = self.coordinator.lock();
        let Some(dispatch) = state.dispatch.as_deref_mut() else {
            return;
        };
        let key = MemoryPauses::key(&self.mm);
        if !dispatch.pauses.release(key, self.generation) {
            return;
        }
        let registered = dispatch.idle.registered_mask();
        if registered == 0 {
            return;
        }
        let mut notify = 0u64;
        for entry in dispatch.entries.values() {
            let Phase::Ready(ticket) = entry.phase else {
                continue;
            };
            if !Arc::ptr_eq(&entry.mm, &self.mm) {
                continue;
            }
            if let Some((_, spec)) = resolve_ready(dispatch, ticket) {
                notify |= spec.allowed & registered;
                if notify == registered {
                    break;
                }
            }
        }
        if notify != 0 {
            dispatch.idle.notify_allowed(notify);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::exit::controlled::DispatchSession;
    use crate::exit::{fk_exit_group_register, ExitCoordinator};
    use crate::mm_lifetime::MemoryLifetime;
    use crate::resident::{Disposition, InterruptReason, ReadySpec, WaitOutcome};
    use std::panic::{catch_unwind, AssertUnwindSafe};
    use std::sync::mpsc;
    use std::time::Duration;

    const WAIT: Duration = Duration::from_secs(5);

    fn assert_send_sync<T: Send + Sync>() {}

    fn spec(allowed: u64, order: i64) -> ReadySpec {
        ReadySpec {
            allowed,
            rank: 10,
            since: 0,
            order,
        }
    }

    #[test]
    fn empty_group_pause_is_drained_and_release_is_a_noop() {
        assert_send_sync::<MemoryPause>();
        let session = DispatchSession::default();
        let group = session.create_group(100).unwrap();
        let pause = group.pause_memory().expect("empty group pausable");
        assert_eq!(pause.generation(), 1);
        assert_eq!(pause.target_mask(), 0);
        assert_eq!(pause.remaining_mask(), 0);
        assert!(pause.is_drained());
        drop(pause);
        let again = group.pause_memory().expect("released gate");
        assert_eq!(again.generation(), 2);
        assert!(again.is_drained());
    }

    #[test]
    fn pause_captures_closing_ticket_preserves_bits_and_blocks_until_release() {
        let session = DispatchSession::default();
        let group = session.create_group(110).unwrap();
        let task = group.admit(111, 1, spec(1, 0)).unwrap();
        let mut pause = None;
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 0,
                |ticket| {
                    let first = session
                        .request_interrupt(ticket, InterruptReason::Preempt)
                        .unwrap();
                    assert_eq!(first.sequence(), 1);
                    assert!(task.close());
                    let held = group.pause_memory().expect("pause");
                    assert_eq!(held.target_mask(), 1);
                    assert_eq!(held.remaining_mask(), 1);
                    assert!(!held.is_drained());
                    let set = session.interrupts(ticket).unwrap();
                    assert!(set.contains(InterruptReason::Preempt));
                    assert!(set.contains(InterruptReason::Exit));
                    assert!(set.contains(InterruptReason::Invalidate));
                    // Sticky invalidation did not consume a receipt sequence.
                    let next = session
                        .request_interrupt(ticket, InterruptReason::Invalidate)
                        .unwrap();
                    assert_eq!(next.sequence(), 2);
                    pause = Some(held);
                    Disposition::Requeue
                }
            ),
            1
        );
        let pause = pause.unwrap();
        assert_eq!(pause.target_mask(), 1);
        assert_eq!(pause.remaining_mask(), 0);
        assert!(pause.is_drained());
        let next = group.admit(112, 2, spec(1, 0)).unwrap();
        assert_eq!(
            session.run_ready(0, 1, || 0, |_| panic!("drained pause admitted")),
            0
        );
        drop(pause);
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 0,
                |ticket| {
                    assert_eq!(ticket.tid(), 112);
                    Disposition::Exit
                }
            ),
            1
        );
        assert!(!next.close());
    }

    #[test]
    fn pause_only_interrupts_exact_mm_while_peer_executes() {
        let session = Arc::new(DispatchSession::default());
        let group_a = session.create_group(120).unwrap();
        let group_b = session.create_group(121).unwrap();
        let _task_a = group_a.admit(122, 1, spec(1, 0)).unwrap();
        let _task_b = group_b.admit(123, 2, spec(0b10, 0)).unwrap();
        let (entered_tx, entered_rx) = mpsc::channel();
        let (release_tx, release_rx) = mpsc::channel::<()>();
        let mut pause = None;
        std::thread::scope(|scope| {
            let worker_session = Arc::clone(&session);
            let worker = scope.spawn(move || {
                worker_session.run_ready(
                    1,
                    1,
                    || 0,
                    |ticket| {
                        entered_tx.send(ticket).unwrap();
                        release_rx.recv_timeout(WAIT).unwrap();
                        Disposition::Park
                    },
                )
            });
            let ticket_b = entered_rx.recv_timeout(WAIT).expect("peer started");
            assert_eq!(
                session.run_ready(
                    0,
                    1,
                    || 0,
                    |ticket_a| {
                        let held = group_a.pause_memory().expect("pause A");
                        assert_eq!(held.generation(), 1);
                        assert_eq!(held.target_mask(), 1);
                        assert_eq!(held.remaining_mask(), 1);
                        assert!(!held.is_drained());
                        let set_a = session.interrupts(ticket_a).unwrap();
                        assert!(set_a.contains(InterruptReason::Invalidate));
                        assert!(session.interrupts(ticket_b).unwrap().is_empty());
                        pause = Some(held);
                        Disposition::Park
                    }
                ),
                1
            );
            let held = pause.as_ref().expect("pause captured");
            assert_eq!(held.remaining_mask(), 0);
            assert!(held.is_drained());
            assert!(session.interrupts(ticket_b).unwrap().is_empty());
            release_tx.send(()).unwrap();
            assert_eq!(worker.join().unwrap(), 1);
        });
        assert!(pause.as_ref().is_some_and(MemoryPause::is_drained));
    }

    #[test]
    fn lane_reuse_does_not_delay_drain_and_active_peer_has_no_invalidate() {
        let session = DispatchSession::default();
        let group_a = session.create_group(130).unwrap();
        let group_b = session.create_group(131).unwrap();
        let _task_a = group_a.admit(132, 1, spec(1, 0)).unwrap();
        let _task_b = group_b.admit(133, 2, spec(1, 0)).unwrap();
        let mut pause = None;
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 0,
                |_| {
                    pause = Some(group_a.pause_memory().expect("pause A"));
                    Disposition::Park
                }
            ),
            1
        );
        let pause = pause.unwrap();
        assert_eq!(pause.target_mask(), 1);
        assert!(pause.is_drained());
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 0,
                |ticket_b| {
                    // Old ticket on lane 0 retired; the new peer ticket on the
                    // same lane is not a capture target.
                    assert_eq!(ticket_b.tid(), 133);
                    assert_eq!(pause.remaining_mask(), 0);
                    assert!(pause.is_drained());
                    assert!(session.interrupts(ticket_b).unwrap().is_empty());
                    Disposition::Park
                }
            ),
            1
        );
        assert!(pause.is_drained());
    }

    #[test]
    fn bind_wake_and_requeue_suppress_paused_idle_notifications_until_release() {
        // Bind publication while paused.
        let session = DispatchSession::default();
        let group = session.create_group(140).unwrap();
        let pause = group.pause_memory().expect("pause empty");
        let idle0 = session
            .arm_idle(0, 0)
            .expect("paused ready work ineligible");
        let idle1 = session.arm_idle(1, 0).expect("lane 1 idle");
        let _task = group.admit(141, 1, spec(1, 0)).unwrap();
        assert_eq!(idle0.recheck(), Ok(None));
        assert_eq!(idle1.recheck(), Ok(None));
        assert_eq!(
            session.run_ready(0, 1, || 0, |_| panic!("paused MM selected")),
            0
        );
        drop(pause);
        assert_eq!(idle0.recheck(), Ok(Some(WaitOutcome::Notified)));
        assert_eq!(idle1.recheck(), Ok(None));
        drop(idle0);
        drop(idle1);
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 0,
                |ticket| {
                    assert_eq!(ticket.tid(), 141);
                    Disposition::Exit
                }
            ),
            1
        );

        // Wake publication while paused.
        let session = DispatchSession::default();
        let group = session.create_group(150).unwrap();
        let task = group.admit(151, 1, spec(1, 0)).unwrap();
        assert_eq!(session.run_ready(0, 1, || 0, |_| Disposition::Park), 1);
        let idle0 = session.arm_idle(0, 0).expect("parked lane idle");
        let pause = group.pause_memory().expect("pause");
        assert!(task.wake(1));
        assert_eq!(idle0.recheck(), Ok(None));
        assert_eq!(
            session.run_ready(0, 1, || 0, |_| panic!("paused MM selected")),
            0
        );
        drop(pause);
        assert_eq!(idle0.recheck(), Ok(Some(WaitOutcome::Notified)));
        drop(idle0);
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 0,
                |ticket| {
                    assert_eq!(ticket.tid(), 151);
                    Disposition::Exit
                }
            ),
            1
        );

        // Requeue publication while paused.
        let session = DispatchSession::default();
        let group = session.create_group(160).unwrap();
        let _task = group.admit(161, 1, spec(0b11, 0)).unwrap();
        let mut idle1 = None;
        let mut pause = None;
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 0,
                |ticket| {
                    assert_eq!(ticket.tid(), 161);
                    idle1 = Some(session.arm_idle(1, 0).expect("idle lane 1"));
                    pause = Some(group.pause_memory().expect("pause"));
                    Disposition::Requeue
                }
            ),
            1
        );
        let idle1 = idle1.unwrap();
        let pause = pause.unwrap();
        assert_eq!(pause.target_mask(), 1);
        assert_eq!(idle1.recheck(), Ok(None));
        assert_eq!(
            session.run_ready(1, 1, || 0, |_| panic!("paused MM selected")),
            0
        );
        assert!(pause.is_drained());
        drop(pause);
        assert_eq!(idle1.recheck(), Ok(Some(WaitOutcome::Notified)));
        drop(idle1);
        assert_eq!(
            session.run_ready(
                1,
                1,
                || 0,
                |ticket| {
                    assert_eq!(ticket.tid(), 161);
                    Disposition::Exit
                }
            ),
            1
        );
    }

    #[test]
    fn duplicate_and_stale_pauses_fail_without_consuming_generation() {
        let session = DispatchSession::default();
        let group = session.create_group(170).unwrap();
        let first = group.pause_memory().expect("first pause");
        assert_eq!(first.generation(), 1);
        assert!(group.pause_memory().is_none(), "second pause of same MM");
        drop(first);
        assert!(group.close());
        assert!(group.pause_memory().is_none(), "closed group is stale");
        let replacement = session.create_group(171).unwrap();
        let second = replacement.pause_memory().expect("replacement pause");
        assert_eq!(second.generation(), 2);
    }

    #[test]
    fn selected_group_close_reuse_isolates_old_pause_release() {
        let session = DispatchSession::default();
        let old_group = session.create_group(180).unwrap();
        let old_task = old_group.admit(181, 1, spec(1, 0)).unwrap();
        assert_eq!(session.run_ready(0, 1, || 0, |_| Disposition::Park), 1);
        let old_pause = old_group.pause_memory().expect("old pause");
        assert!(old_group.close());
        assert!(!old_task.wake(1));
        assert!(!old_task.close());

        let new_group = session.create_group(180).unwrap();
        let new_task = new_group.admit(181, 2, spec(1, 0)).unwrap();
        let new_pause = new_group.pause_memory().expect("new pause");
        assert_ne!(old_pause.generation(), new_pause.generation());
        assert_eq!(new_pause.target_mask(), 0);
        assert!(new_group.pause_memory().is_none());

        drop(old_pause);
        assert_eq!(
            session.run_ready(0, 1, || 0, |_| panic!("replacement MM unblocked")),
            0
        );
        assert!(new_pause.is_drained());
        drop(new_pause);
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 0,
                |ticket| {
                    assert_eq!(ticket.tid(), 181);
                    assert_eq!(ticket.engine(), 2);
                    Disposition::Exit
                }
            ),
            1
        );
        assert!(!new_task.close());
    }

    #[test]
    fn simultaneous_disjoint_pauses_release_independently() {
        let session = DispatchSession::default();
        let group_a = session.create_group(190).unwrap();
        let group_b = session.create_group(191).unwrap();
        let _task_a = group_a.admit(192, 1, spec(1, 0)).unwrap();
        let _task_b = group_b.admit(193, 2, spec(1, 0)).unwrap();
        let pause_a = group_a.pause_memory().expect("pause A");
        let pause_b = group_b.pause_memory().expect("pause B");
        assert_ne!(pause_a.generation(), pause_b.generation());
        assert_eq!(
            session.run_ready(0, 1, || 0, |_| panic!("paused MMs selected")),
            0
        );
        drop(pause_a);
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 0,
                |ticket| {
                    assert_eq!(ticket.tid(), 192);
                    Disposition::Exit
                }
            ),
            1
        );
        assert_eq!(
            session.run_ready(0, 1, || 0, |_| panic!("paused B selected")),
            0
        );
        drop(pause_b);
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 0,
                |ticket| {
                    assert_eq!(ticket.tid(), 193);
                    Disposition::Exit
                }
            ),
            1
        );
    }

    #[test]
    fn pause_targets_and_restores_high_lane_63_exact_ticket() {
        let session = DispatchSession::default();
        let group = session.create_group(220).unwrap();
        let _task = group.admit(221, 1, spec(1u64 << 63, 0)).unwrap();
        let mut pause = None;
        assert_eq!(
            session.run_ready(
                63,
                1,
                || 0,
                |ticket| {
                    assert_eq!(ticket.lane(), 63);
                    let held = group.pause_memory().expect("high-lane pause");
                    assert_eq!(held.target_mask(), 1u64 << 63);
                    assert_eq!(held.remaining_mask(), 1u64 << 63);
                    assert!(session
                        .interrupts(ticket)
                        .unwrap()
                        .contains(InterruptReason::Invalidate));
                    pause = Some(held);
                    Disposition::Park
                }
            ),
            1
        );
        let pause = pause.unwrap();
        assert_eq!(pause.target_mask(), 1u64 << 63);
        assert_eq!(pause.remaining_mask(), 0);
        assert!(pause.is_drained());
        let _next = group.admit(222, 2, spec(1u64 << 63, 0)).unwrap();
        assert_eq!(
            session.run_ready(63, 1, || 0, |_| panic!("paused lane 63 selected")),
            0
        );
        let idle63 = session
            .arm_idle(63, 0)
            .expect("paused work ineligible on lane 63");
        assert_eq!(idle63.recheck(), Ok(None));
        drop(pause);
        assert_eq!(idle63.recheck(), Ok(Some(WaitOutcome::Notified)));
        drop(idle63);
        assert_eq!(
            session.run_ready(
                63,
                1,
                || 0,
                |ticket| {
                    assert_eq!(ticket.lane(), 63);
                    assert_eq!(ticket.tid(), 222);
                    Disposition::Exit
                }
            ),
            1
        );
    }

    #[test]
    fn several_paused_groups_release_one_without_waking_unrelated_idle_lane() {
        let session = DispatchSession::default();
        let group_a = session.create_group(230).unwrap();
        let group_b = session.create_group(231).unwrap();
        let group_c = session.create_group(232).unwrap();
        let _task_a = group_a.admit(233, 1, spec(1, 0)).unwrap();
        let _task_b = group_b.admit(234, 2, spec(0b10, 0)).unwrap();
        let _task_c = group_c.admit(235, 3, spec(0b11, 0)).unwrap();
        let pause_a = group_a.pause_memory().expect("pause A");
        let pause_b = group_b.pause_memory().expect("pause B");
        let pause_c = group_c.pause_memory().expect("pause C");
        assert_eq!(pause_a.generation(), 1);
        assert_eq!(pause_b.generation(), 2);
        assert_eq!(pause_c.generation(), 3);
        let idle0 = session.arm_idle(0, 0).expect("paused work ineligible");
        let idle1 = session.arm_idle(1, 0).expect("paused work ineligible");
        assert_eq!(idle0.recheck(), Ok(None));
        assert_eq!(idle1.recheck(), Ok(None));
        assert_eq!(
            session.run_ready(0, 1, || 0, |_| panic!("paused A/C selected")),
            0
        );
        assert_eq!(
            session.run_ready(1, 1, || 0, |_| panic!("paused B/C selected")),
            0
        );
        drop(pause_a);
        assert_eq!(idle0.recheck(), Ok(Some(WaitOutcome::Notified)));
        assert_eq!(idle1.recheck(), Ok(None));
        drop(idle0);
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 0,
                |ticket| {
                    assert_eq!(ticket.tid(), 233);
                    Disposition::Exit
                }
            ),
            1
        );
        let idle0 = session
            .arm_idle(0, 0)
            .expect("B/C still ineligible on lane 0");
        assert_eq!(idle0.recheck(), Ok(None));
        assert_eq!(idle1.recheck(), Ok(None));
        drop(pause_b);
        assert_eq!(
            idle0.recheck(),
            Ok(None),
            "B release must not wake unrelated lane 0"
        );
        assert_eq!(idle1.recheck(), Ok(Some(WaitOutcome::Notified)));
        drop(idle1);
        assert_eq!(
            session.run_ready(
                1,
                1,
                || 0,
                |ticket| {
                    assert_eq!(ticket.tid(), 234);
                    Disposition::Exit
                }
            ),
            1
        );
        assert_eq!(idle0.recheck(), Ok(None));
        drop(pause_c);
        assert_eq!(idle0.recheck(), Ok(Some(WaitOutcome::Notified)));
        drop(idle0);
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 0,
                |ticket| {
                    assert_eq!(ticket.tid(), 235);
                    Disposition::Exit
                }
            ),
            1
        );
    }

    #[test]
    fn panic_unwinds_release_gate_and_retire_running_ticket() {
        let session = Arc::new(DispatchSession::default());
        let group = session.create_group(200).unwrap();
        let _task = group.admit(201, 1, spec(1, 0)).unwrap();
        let panic = catch_unwind(AssertUnwindSafe(|| {
            let _pause = group.pause_memory().expect("pause");
            panic!("unwind while paused");
        }));
        assert!(panic.is_err());
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 0,
                |ticket| {
                    assert_eq!(ticket.tid(), 201);
                    Disposition::Park
                }
            ),
            1
        );

        let other = session.create_group(210).unwrap();
        let _running = other.admit(211, 2, spec(1, 0)).unwrap();
        let mut pause = None;
        let panic = catch_unwind(AssertUnwindSafe(|| {
            session.run_ready(
                0,
                1,
                || 0,
                |_| {
                    pause = Some(other.pause_memory().expect("pause"));
                    panic!("callback unwind");
                },
            );
        }));
        assert!(panic.is_err());
        let pause = pause.expect("pause captured before unwind");
        assert_eq!(pause.target_mask(), 1);
        assert!(pause.is_drained());
        let next = other.admit(212, 3, spec(1, 0)).unwrap();
        assert_eq!(
            session.run_ready(0, 1, || 0, |_| panic!("paused MM ran")),
            0
        );
        drop(pause);
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 0,
                |ticket| {
                    assert_eq!(ticket.tid(), 212);
                    Disposition::Exit
                }
            ),
            1
        );
        assert!(!next.close());
    }

    #[test]
    fn pause_generation_exhaustion_fails_closed_without_side_effects() {
        let coord = Arc::new(ExitCoordinator::default());
        let mm = Arc::new(MemoryLifetime::default());
        assert!(pause(&coord, 300, 1, &mm).is_none());
        assert!(coord.lock().dispatch.is_none());

        let epoch = fk_exit_group_register(&coord, 301);
        assert_ne!(epoch, 0);
        {
            let mut state = coord.lock();
            state.dispatch = Some(Box::default());
            let dispatch = state.dispatch.as_deref_mut().expect("dispatch");
            dispatch.pauses.next_generation = u64::MAX;
        }
        assert!(pause(&coord, 301, epoch, &mm).is_none());
        {
            let state = coord.lock();
            let dispatch = state.dispatch.as_deref().expect("dispatch kept");
            assert!(dispatch.pauses.paused.is_empty());
            assert_eq!(dispatch.pauses.next_generation, u64::MAX);
        }
        {
            let mut state = coord.lock();
            let dispatch = state.dispatch.as_deref_mut().expect("dispatch");
            dispatch.pauses.next_generation = 0;
        }
        assert!(pause(&coord, 301, epoch, &mm).is_none());
        {
            let state = coord.lock();
            let dispatch = state.dispatch.as_deref().expect("dispatch kept");
            assert!(dispatch.pauses.paused.is_empty());
            assert_eq!(dispatch.pauses.next_generation, 0);
        }
    }
}
