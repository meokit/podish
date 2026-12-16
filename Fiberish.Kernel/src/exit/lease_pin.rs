use super::{
    fk_exit_group_close, fk_exit_group_register, fk_exit_task_close, fk_exit_task_register,
    fk_exit_task_register_owned, fk_exit_task_valid, ExitCoordinator, ReadyLeasePin,
};
use crate::scheduler::{fk_ready_pop, fk_ready_push, ReadyQueue};
use crate::task::{
    fk_process_write, fk_task_drop, fk_task_new, fk_task_ready_slot, fk_task_set_status,
    fk_task_status, Process, Task,
};
use std::sync::Arc;

struct OwnedTask {
    raw: *mut Task,
    task: Arc<Task>,
    tid: i32,
    epoch: u64,
}

impl OwnedTask {
    fn register(coord: &ExitCoordinator, tgid: i32, tid: i32, group_epoch: u64) -> Self {
        let process = Process::default();
        assert_eq!(fk_process_write(&process, 0, tgid), 0);
        let raw = fk_task_new(&process, tid);
        assert!(!raw.is_null());
        // SAFETY: `raw` is the exact original `fk_task_new` pointer owning one
        // strong reference kept live for this call; tid/tgid match the request.
        let epoch = unsafe { fk_exit_task_register_owned(coord, tid, tgid, group_epoch, raw) };
        assert_ne!(epoch, 0);
        // SAFETY: retain one owned Arc over the same allocation while the
        // factory's original raw strong reference stays live until `Drop`.
        unsafe { Arc::increment_strong_count(raw) };
        let task = unsafe { Arc::from_raw(raw) };
        Self {
            raw,
            task,
            tid,
            epoch,
        }
    }

    fn identity(&self) -> u64 {
        Arc::as_ptr(&self.task) as usize as u64
    }

    fn pin(&self, coord: &ExitCoordinator, slot: i32) -> Option<ReadyLeasePin> {
        coord.pin_ready_lease(self.tid, self.epoch, self.identity(), slot)
    }

    fn reregister(&self, coord: &ExitCoordinator, tgid: i32, group_epoch: u64) -> u64 {
        // SAFETY: `raw` is the exact original factory pointer whose strong
        // reference is still live; identities match this live task.
        unsafe { fk_exit_task_register_owned(coord, self.tid, tgid, group_epoch, self.raw) }
    }
}

impl Drop for OwnedTask {
    fn drop(&mut self) {
        // SAFETY: `raw` still owns the factory's single strong reference and is
        // released exactly once; the test Arc is dropped separately.
        unsafe { fk_task_drop(self.raw) };
    }
}

fn queued(
    coord: &ExitCoordinator,
    tgid: i32,
    tid: i32,
    group_epoch: u64,
) -> (OwnedTask, ReadyQueue, i32) {
    let owned = OwnedTask::register(coord, tgid, tid, group_epoch);
    let mut queue = ReadyQueue::default();
    let slot = fk_ready_push(&mut queue, &owned.task);
    assert!(slot >= 0);
    assert_eq!(fk_task_ready_slot(&owned.task), slot);
    (owned, queue, slot)
}

#[test]
fn pin_accepts_exact_queued_owned_task_and_holds_its_arc() {
    const TGID: i32 = 5000;
    const TID: i32 = 5001;
    let coord = ExitCoordinator::default();
    let group = fk_exit_group_register(&coord, TGID);
    assert_ne!(group, 0);
    let (owned, _queue, slot) = queued(&coord, TGID, TID, group);

    let before = Arc::strong_count(&owned.task);
    let pin = owned
        .pin(&coord, slot)
        .expect("live queued READY owned task pins");
    assert!(pin.eligible());
    assert!(Arc::ptr_eq(&pin.task, &owned.task));
    assert_eq!(pin.ready_slot, slot);
    assert_eq!(Arc::strong_count(&owned.task), before + 1);
    // Selection must not set Running early or disturb the queue token.
    assert_eq!(fk_task_status(&owned.task), 0);
    assert_eq!(fk_task_ready_slot(&owned.task), slot);
    assert!(owned.task.dispatch_binding_live());

    drop(pin);
    assert_eq!(Arc::strong_count(&owned.task), before);
}

#[test]
fn pin_rejects_stale_epoch_slot_wrong_identity_and_unowned_slots() {
    const TGID: i32 = 5100;
    const TID: i32 = 5101;
    let coord = ExitCoordinator::default();
    let group = fk_exit_group_register(&coord, TGID);
    assert_ne!(group, 0);
    let (owned, _queue, slot) = queued(&coord, TGID, TID, group);
    let identity = owned.identity();

    assert!(owned.pin(&coord, slot).is_some());
    assert!(coord
        .pin_ready_lease(TID, owned.epoch + 1, identity, slot)
        .is_none());
    assert!(coord.pin_ready_lease(TID, 0, identity, slot).is_none());
    assert!(coord
        .pin_ready_lease(TID + 1, owned.epoch, identity, slot)
        .is_none());
    assert!(coord
        .pin_ready_lease(TID, owned.epoch, identity, slot + 1)
        .is_none());
    assert!(coord
        .pin_ready_lease(TID, owned.epoch, identity, -1)
        .is_none());

    let forged_high_bit = identity ^ (1u64 << 63);
    assert_ne!(forged_high_bit, identity);
    for bad in [
        0,
        1,
        identity.wrapping_add(1),
        identity.wrapping_sub(1),
        forged_high_bit,
        u64::MAX,
    ] {
        assert!(
            coord.pin_ready_lease(TID, owned.epoch, bad, slot).is_none(),
            "wrong numeric identity {bad:#x} must not pin"
        );
    }

    // A distinct Task allocation with the same TID/process is not the owned Arc.
    let process = Process::default();
    assert_eq!(fk_process_write(&process, 0, TGID), 0);
    let other_raw = fk_task_new(&process, TID);
    assert!(!other_raw.is_null());
    let other_identity = other_raw as usize as u64;
    assert_ne!(other_identity, identity);
    assert!(coord
        .pin_ready_lease(TID, owned.epoch, other_identity, slot)
        .is_none());
    // SAFETY: releases the single factory strong reference exactly once.
    unsafe { fk_task_drop(other_raw) };

    // Controlled unowned slots leave TaskSlot::task None and cannot pin even
    // a real queued task with the same TID and ready slot index.
    let controlled = ExitCoordinator::default();
    let controlled_group = fk_exit_group_register(&controlled, TGID);
    assert_ne!(controlled_group, 0);
    let unowned_epoch = fk_exit_task_register(&controlled, TID, TGID, controlled_group);
    assert_ne!(unowned_epoch, 0);
    let process = Process::default();
    assert_eq!(fk_process_write(&process, 0, TGID), 0);
    // SAFETY: factory returns exactly one Arc strong reference.
    let unowned_task = unsafe { Arc::from_raw(fk_task_new(&process, TID)) };
    let mut queue = ReadyQueue::default();
    let unowned_slot = fk_ready_push(&mut queue, &unowned_task);
    assert!(unowned_slot >= 0);
    let unowned_identity = Arc::as_ptr(&unowned_task) as usize as u64;
    assert!(controlled
        .pin_ready_lease(TID, unowned_epoch, unowned_identity, unowned_slot)
        .is_none());
}

#[test]
fn closing_unowned_controlled_slots_does_not_revoke_owned_task() {
    const TGID: i32 = 5200;
    const TID: i32 = 5201;
    let coord = ExitCoordinator::default();
    let group = fk_exit_group_register(&coord, TGID);
    let (owned, _queue, slot) = queued(&coord, TGID, TID, group);
    let pin = owned.pin(&coord, slot).expect("pin live owned task");
    assert!(pin.eligible());

    let controlled = ExitCoordinator::default();
    let controlled_group = fk_exit_group_register(&controlled, TGID);
    let unowned_epoch = fk_exit_task_register(&controlled, TID, TGID, controlled_group);
    assert_eq!(fk_exit_task_close(&controlled, TID, unowned_epoch), 1);
    assert!(pin.eligible());
    assert!(owned.task.dispatch_binding_live());

    let unowned_epoch = fk_exit_task_register(&controlled, TID, TGID, controlled_group);
    let renewed_group = fk_exit_group_register(&controlled, TGID);
    assert_ne!(renewed_group, controlled_group);
    assert_eq!(fk_exit_task_valid(&controlled, TID, unowned_epoch), 0);
    assert!(pin.eligible());
    assert!(owned.task.dispatch_binding_live());
}

#[test]
fn pin_eligibility_tracks_status_and_dequeue() {
    const TGID: i32 = 5300;
    const TID: i32 = 5301;
    let coord = ExitCoordinator::default();
    let group = fk_exit_group_register(&coord, TGID);
    let (owned, mut queue, slot) = queued(&coord, TGID, TID, group);
    let pin = owned.pin(&coord, slot).expect("pin live queued task");
    assert!(pin.eligible());

    for status in [1, 2, 3, 4] {
        fk_task_set_status(&owned.task, status);
        assert!(!pin.eligible());
        assert!(owned.pin(&coord, slot).is_none());
        assert_eq!(fk_task_status(&owned.task), status);
        fk_task_set_status(&owned.task, 0);
        assert!(pin.eligible());
    }

    assert_eq!(fk_ready_pop(&mut queue), slot);
    assert_eq!(fk_task_ready_slot(&owned.task), -1);
    assert_eq!(fk_task_status(&owned.task), 0);
    assert!(!pin.eligible());
    assert!(owned.pin(&coord, slot).is_none());
    assert!(owned.pin(&coord, -1).is_none());
}

#[test]
fn task_close_revokes_pin_independent_of_status_and_never_reopens() {
    const TGID: i32 = 5400;
    const TID: i32 = 5401;
    for status in [0, 1, 2, 3, 4] {
        let coord = ExitCoordinator::default();
        let group = fk_exit_group_register(&coord, TGID);
        let (owned, _queue, slot) = queued(&coord, TGID, TID, group);
        let pin = owned.pin(&coord, slot).expect("pin live queued task");
        assert!(pin.eligible());

        fk_task_set_status(&owned.task, status);
        assert_eq!(fk_exit_task_close(&coord, TID, owned.epoch), 1);
        // Close must revoke without mutating status or the owner's queue token.
        assert_eq!(fk_task_status(&owned.task), status);
        assert_eq!(fk_task_ready_slot(&owned.task), slot);
        assert!(!owned.task.dispatch_binding_live());
        assert!(!pin.eligible());
        assert!(owned.pin(&coord, slot).is_none());

        fk_task_set_status(&owned.task, 0);
        assert!(!pin.eligible());
        // The revoked allocation can never be reopened in the live group.
        assert_eq!(owned.reregister(&coord, TGID, group), 0);
    }
}

#[test]
fn coordinator_drop_revokes_pin_independent_of_status_and_keeps_exact_arc() {
    const TGID: i32 = 5500;
    const TID: i32 = 5501;
    for status in [0, 1, 2, 3, 4] {
        let coord = Arc::new(ExitCoordinator::default());
        let group = fk_exit_group_register(&coord, TGID);
        let (owned, _queue, slot) = queued(&coord, TGID, TID, group);
        let pin = owned.pin(&coord, slot).expect("pin live queued task");
        assert!(pin.eligible());
        let identity = owned.identity();
        let weak = Arc::downgrade(&owned.task);
        fk_task_set_status(&owned.task, status);

        drop(coord);
        assert!(!owned.task.dispatch_binding_live());
        assert!(Arc::ptr_eq(&pin.task, &owned.task));
        assert_eq!(Arc::as_ptr(&pin.task) as usize as u64, identity);
        assert!(!pin.eligible());
        fk_task_set_status(&owned.task, 0);
        assert!(!pin.eligible());

        let next = ExitCoordinator::default();
        let next_group = fk_exit_group_register(&next, TGID);
        assert_eq!(owned.reregister(&next, TGID, next_group), 0);

        drop(owned);
        assert_eq!(weak.strong_count(), 1);
        assert_eq!(Arc::strong_count(&pin.task), 1);
        assert_eq!(Arc::as_ptr(&pin.task) as usize as u64, identity);
        assert!(!pin.eligible());
        drop(pin);
        assert!(weak.upgrade().is_none());
    }
}

#[test]
fn group_close_and_tid_reuse_revoke_old_pins_without_reopening() {
    const TGID: i32 = 5600;
    const TID_A: i32 = 5601;
    const TID_B: i32 = 5602;
    let coord = ExitCoordinator::default();
    let group = fk_exit_group_register(&coord, TGID);
    assert_ne!(group, 0);
    let task_a = OwnedTask::register(&coord, TGID, TID_A, group);
    let task_b = OwnedTask::register(&coord, TGID, TID_B, group);
    let mut queue = ReadyQueue::default();
    let slot_a = fk_ready_push(&mut queue, &task_a.task);
    let slot_b = fk_ready_push(&mut queue, &task_b.task);
    assert!(slot_a >= 0 && slot_b >= 0);
    let pin_a = task_a.pin(&coord, slot_a).expect("pin first member");
    let pin_b = task_b.pin(&coord, slot_b).expect("pin second member");
    assert!(pin_a.eligible() && pin_b.eligible());

    assert_eq!(fk_exit_group_close(&coord, TGID, group), 2);
    assert_eq!(fk_task_ready_slot(&task_a.task), slot_a);
    assert_eq!(fk_task_status(&task_a.task), 0);
    assert!(!pin_a.eligible());
    assert!(!pin_b.eligible());
    assert!(!task_a.task.dispatch_binding_live());
    assert!(!task_b.task.dispatch_binding_live());
    assert!(task_a.pin(&coord, slot_a).is_none());
    assert!(task_b.pin(&coord, slot_b).is_none());

    let next_group = fk_exit_group_register(&coord, TGID);
    assert_ne!(next_group, 0);
    assert_ne!(next_group, group);
    assert_eq!(task_a.reregister(&coord, TGID, next_group), 0);
    assert_eq!(task_b.reregister(&coord, TGID, next_group), 0);

    let replacement = OwnedTask::register(&coord, TGID, TID_A, next_group);
    assert_ne!(replacement.epoch, task_a.epoch);
    assert_ne!(replacement.identity(), task_a.identity());
    let mut replacement_queue = ReadyQueue::default();
    let new_slot = fk_ready_push(&mut replacement_queue, &replacement.task);
    assert!(new_slot >= 0);
    let new_pin = replacement.pin(&coord, new_slot).expect("reused TID pins");
    assert!(new_pin.eligible());
    assert!(!pin_a.eligible());
    assert!(coord
        .pin_ready_lease(TID_A, task_a.epoch, replacement.identity(), new_slot)
        .is_none());
    assert!(coord
        .pin_ready_lease(TID_A, replacement.epoch, task_a.identity(), new_slot)
        .is_none());
    assert!(coord
        .pin_ready_lease(TID_A, replacement.epoch, replacement.identity(), new_slot)
        .is_some());

    // Re-registering the live group removes current members and revokes them.
    let renewed = fk_exit_group_register(&coord, TGID);
    assert_ne!(renewed, next_group);
    assert!(!new_pin.eligible());
    assert!(!replacement.task.dispatch_binding_live());
    assert_eq!(replacement.reregister(&coord, TGID, renewed), 0);
}

#[test]
fn close_before_pin_rejects_and_revocation_is_final() {
    const TGID: i32 = 5700;
    const TID: i32 = 5701;
    let coord = ExitCoordinator::default();
    let group = fk_exit_group_register(&coord, TGID);
    let task = OwnedTask::register(&coord, TGID, TID, group);
    let mut queue = ReadyQueue::default();
    let slot = fk_ready_push(&mut queue, &task.task);
    assert!(slot >= 0);
    let identity = task.identity();
    assert_eq!(fk_exit_task_close(&coord, TID, task.epoch), 1);
    assert!(coord
        .pin_ready_lease(TID, task.epoch, identity, slot)
        .is_none());
    assert!(!task.task.dispatch_binding_live());
    // A failed pin must not resurrect the revoked allocation.
    assert_eq!(task.reregister(&coord, TGID, group), 0);
}
