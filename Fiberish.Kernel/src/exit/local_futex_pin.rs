use super::{
    fk_exit_group_close, fk_exit_group_register, fk_exit_task_close, fk_exit_task_register,
    fk_exit_task_register_owned, fk_exit_task_valid, ExitCoordinator, LocalFutexPin,
};
use crate::scheduler::{fk_ready_pop, fk_ready_push, ReadyQueue};
use crate::task::{
    fk_process_write, fk_task_async_cancel, fk_task_async_park, fk_task_async_phase,
    fk_task_async_retire, fk_task_async_wake, fk_task_claim_ready, fk_task_new, fk_task_ready_slot,
    fk_task_set_status, fk_task_status, Process, Task, PHASE_CLAIMED, PHASE_NONE, PHASE_PARKED,
    PHASE_READY,
};
use std::sync::mpsc::{self, Receiver};
use std::sync::Arc;
use std::thread;
use std::time::Duration;

const TGID: i32 = 6000;
const TID: i32 = 6001;
const OTHER_TID: i32 = 6002;
const WATCHDOG: Duration = Duration::from_secs(5);

fn recv<T>(rx: &Receiver<T>) -> T {
    rx.recv_timeout(WATCHDOG)
        .expect("bounded channel timed out")
}

fn race<A: Send, B: Send>(
    first: impl FnOnce() -> A + Send,
    second: impl FnOnce() -> B + Send,
) -> (A, B) {
    thread::scope(|scope| {
        let (ready_tx, ready_rx) = mpsc::sync_channel::<()>(2);
        let (first_go_tx, first_go_rx) = mpsc::sync_channel::<()>(1);
        let (second_go_tx, second_go_rx) = mpsc::sync_channel::<()>(1);
        let first_ready = ready_tx.clone();
        let first_worker = scope.spawn(move || {
            first_ready.try_send(()).expect("bounded channel capacity");
            recv(&first_go_rx);
            first()
        });
        let second_ready = ready_tx.clone();
        let second_worker = scope.spawn(move || {
            second_ready.try_send(()).expect("bounded channel capacity");
            recv(&second_go_rx);
            second()
        });
        recv(&ready_rx);
        recv(&ready_rx);
        first_go_tx.try_send(()).expect("bounded channel capacity");
        second_go_tx.try_send(()).expect("bounded channel capacity");
        let first_out = first_worker.join().expect("first race worker");
        let second_out = second_worker.join().expect("second race worker");
        (first_out, second_out)
    })
}

fn park_waiting(task: &Task) -> i64 {
    assert_eq!(fk_task_claim_ready(task), 1);
    assert!(task.status.park());
    let operation = fk_task_async_park(task);
    assert!(operation > 0);
    assert_eq!(fk_task_async_phase(task, operation), PHASE_PARKED);
    operation
}

struct OwnedTask {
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
        // SAFETY: raw is the factory's single strong reference, kept live for
        // registration and then adopted once as the owned Arc.
        let epoch = unsafe { fk_exit_task_register_owned(coord, tid, tgid, group_epoch, raw) };
        assert_ne!(epoch, 0);
        // SAFETY: the factory returned exactly one strong reference.
        let task = unsafe { Arc::from_raw(raw) };
        Self { task, tid, epoch }
    }

    fn registered_waiting(
        coord: &ExitCoordinator,
        tgid: i32,
        tid: i32,
        group_epoch: u64,
    ) -> (Self, i64) {
        let owned = Self::register(coord, tgid, tid, group_epoch);
        let operation = park_waiting(&owned.task);
        (owned, operation)
    }

    fn identity(&self) -> u64 {
        Arc::as_ptr(&self.task) as usize as u64
    }

    fn pin(&self, coord: &ExitCoordinator, operation: i64) -> Option<LocalFutexPin> {
        coord.pin_local_futex(self.tid, self.epoch, self.identity(), operation)
    }

    fn expect_pin(&self, coord: &ExitCoordinator, operation: i64) -> LocalFutexPin {
        self.pin(coord, operation)
            .expect("exact waiting parked task pins")
    }

    fn assert_state(&self, status: i32, operation: i64, phase: i32) {
        assert_eq!(fk_task_status(&self.task), status);
        assert_eq!(fk_task_async_phase(&self.task, operation), phase);
    }

    fn assert_rejected(&self, coord: &ExitCoordinator, operation: i64) {
        let status = fk_task_status(&self.task);
        let phase = fk_task_async_phase(&self.task, operation);
        assert!(self.pin(coord, operation).is_none());
        self.assert_state(status, operation, phase);
    }

    fn assert_claim_fails(&self, pin: &LocalFutexPin, status: i32, operation: i64, phase: i32) {
        assert!(!pin.try_claim());
        self.assert_state(status, operation, phase);
    }

    fn claim(&self, coord: &ExitCoordinator, operation: i64) {
        assert!(self.expect_pin(coord, operation).try_claim());
        self.assert_state(1, operation, PHASE_CLAIMED);
    }
}

trait RejectsPin {
    fn rejects(&self, tid: i32, epoch: u64, task: u64, operation: i64);
}

impl RejectsPin for ExitCoordinator {
    fn rejects(&self, tid: i32, epoch: u64, task: u64, operation: i64) {
        assert!(self.pin_local_futex(tid, epoch, task, operation).is_none());
    }
}

fn waiting_session(tid: i32) -> (ExitCoordinator, OwnedTask, i64) {
    let coord = ExitCoordinator::default();
    let group = fk_exit_group_register(&coord, TGID);
    let (owned, operation) = OwnedTask::registered_waiting(&coord, TGID, tid, group);
    (coord, owned, operation)
}

#[test]
fn exact_owned_pin_claims_once_and_ignores_late_wake() {
    let (coord, owned, operation) = waiting_session(TID);
    let before = Arc::strong_count(&owned.task);
    let pin = owned.expect_pin(&coord, operation);
    let second = owned.expect_pin(&coord, operation);
    assert_eq!(pin.operation, operation);
    assert!(Arc::ptr_eq(&pin.task, &owned.task));
    assert_eq!(Arc::strong_count(&owned.task), before + 2);

    assert!(pin.try_claim());
    assert!(!pin.try_claim());
    assert!(!second.try_claim());
    owned.assert_state(1, operation, PHASE_CLAIMED);
    assert!(owned.task.dispatch_binding_live());
    assert_eq!(fk_task_async_wake(&owned.task, operation), 0);
    assert_eq!(fk_task_async_cancel(&owned.task, operation), 1);
    owned.assert_state(1, operation, PHASE_NONE);
    assert_eq!(fk_task_async_wake(&owned.task, operation), 0);

    drop(second);
    assert_eq!(Arc::strong_count(&owned.task), before + 1);
    drop(pin);
    assert_eq!(Arc::strong_count(&owned.task), before);
}

#[test]
fn pin_rejects_wrong_identity_operation_task_and_unowned_slots() {
    let coord = ExitCoordinator::default();
    let group = fk_exit_group_register(&coord, TGID);
    let (owned, operation) = OwnedTask::registered_waiting(&coord, TGID, TID, group);
    let identity = owned.identity();
    let before = Arc::strong_count(&owned.task);

    for bad in [0, -1, operation + 1, operation + (1i64 << 32), i64::MAX] {
        coord.rejects(TID, owned.epoch, identity, bad);
    }
    for (tid, epoch, task, op) in [
        (0, owned.epoch, identity, operation),
        (TID + 1, owned.epoch, identity, operation),
        (TID, 0, identity, operation),
        (TID, owned.epoch + 1, identity, operation),
        (TID, owned.epoch, 0, operation),
        (TID, owned.epoch, 1, operation),
        (TID, owned.epoch, identity.wrapping_add(1), operation),
        (TID, owned.epoch, identity.wrapping_sub(1), operation),
        (TID, owned.epoch, identity ^ (1u64 << 63), operation),
        (TID, owned.epoch, u64::MAX, operation),
    ] {
        coord.rejects(tid, epoch, task, op);
    }
    assert_eq!(Arc::strong_count(&owned.task), before);

    let process = Process::default();
    assert_eq!(fk_process_write(&process, 0, TGID), 0);
    // SAFETY: the factory returns exactly one strong reference.
    let other = unsafe { Arc::from_raw(fk_task_new(&process, TID)) };
    let other_op = park_waiting(&other);
    let other_identity = Arc::as_ptr(&other) as usize as u64;
    coord.rejects(TID, owned.epoch, other_identity, operation);

    let foreign_coord = ExitCoordinator::default();
    let foreign_group = fk_exit_group_register(&foreign_coord, TGID);
    let (foreign, foreign_op) =
        OwnedTask::registered_waiting(&foreign_coord, TGID, TID, foreign_group);
    foreign_coord.rejects(TID, foreign.epoch, identity, foreign_op);
    coord.rejects(TID, owned.epoch, foreign.identity(), operation);
    foreign.claim(&foreign_coord, foreign_op);

    let controlled = ExitCoordinator::default();
    let controlled_group = fk_exit_group_register(&controlled, TGID);
    let unowned_epoch = fk_exit_task_register(&controlled, TID, TGID, controlled_group);
    assert_ne!(unowned_epoch, 0);
    controlled.rejects(TID, unowned_epoch, other_identity, other_op);

    owned.assert_rejected(&coord, operation + (1i64 << 32));
}

#[test]
fn queued_token_and_waiting_status_are_required_at_pin_and_claim() {
    let (coord, owned, operation) = waiting_session(TID);
    let mut queue = ReadyQueue::default();
    let slot = fk_ready_push(&mut queue, &owned.task);
    assert!(slot >= 0);
    assert_eq!(fk_task_ready_slot(&owned.task), slot);
    assert!(owned.pin(&coord, operation).is_none());
    assert_eq!(fk_ready_pop(&mut queue), slot);
    assert_eq!(fk_task_ready_slot(&owned.task), -1);

    let pin = owned.expect_pin(&coord, operation);
    let slot = fk_ready_push(&mut queue, &owned.task);
    assert!(slot >= 0);
    assert_eq!(fk_task_ready_slot(&owned.task), slot);
    owned.assert_claim_fails(&pin, 2, operation, PHASE_PARKED);
    assert_eq!(fk_ready_pop(&mut queue), slot);
    assert_eq!(fk_task_ready_slot(&owned.task), -1);
    assert!(pin.try_claim());
    owned.assert_state(1, operation, PHASE_CLAIMED);

    let coord = ExitCoordinator::default();
    let group = fk_exit_group_register(&coord, TGID);
    let owned = OwnedTask::register(&coord, TGID, TID, group);
    let operation = fk_task_async_park(&owned.task);
    assert!(owned.pin(&coord, operation).is_none());
    fk_task_set_status(&owned.task, 1);
    assert!(owned.pin(&coord, operation).is_none());
    fk_task_set_status(&owned.task, 2);
    let pin = owned.expect_pin(&coord, operation);
    fk_task_set_status(&owned.task, 0);
    owned.assert_claim_fails(&pin, 0, operation, PHASE_PARKED);
    fk_task_set_status(&owned.task, 2);
    assert!(pin.try_claim());
    owned.assert_state(1, operation, PHASE_CLAIMED);

    for status in [3, 4] {
        let (coord, owned, operation) = waiting_session(TID);
        fk_task_set_status(&owned.task, status);
        owned.assert_rejected(&coord, operation);
        fk_task_set_status(&owned.task, 2);
        let pin = owned.expect_pin(&coord, operation);
        fk_task_set_status(&owned.task, status);
        owned.assert_claim_fails(&pin, status, operation, PHASE_PARKED);
        fk_task_set_status(&owned.task, 2);
        assert!(pin.try_claim());
        owned.assert_state(1, operation, PHASE_CLAIMED);
    }
}

#[test]
fn retired_cancelled_and_reparked_operations_reject_pins_and_claims() {
    let coord = ExitCoordinator::default();
    let group = fk_exit_group_register(&coord, TGID);
    let (retired, operation) = OwnedTask::registered_waiting(&coord, TGID, TID, group);
    let pin = retired.expect_pin(&coord, operation);
    assert_eq!(fk_task_async_retire(&retired.task), operation);
    retired.assert_state(2, operation, PHASE_PARKED);
    assert!(retired.task.dispatch_binding_live());
    retired.assert_rejected(&coord, operation);
    retired.assert_claim_fails(&pin, 2, operation, PHASE_PARKED);
    assert_eq!(fk_task_async_park(&retired.task), 0);

    let (cancelled, operation) = OwnedTask::registered_waiting(&coord, TGID, OTHER_TID, group);
    let pin = cancelled.expect_pin(&coord, operation);
    assert_eq!(fk_task_async_cancel(&cancelled.task, operation), 1);
    cancelled.assert_state(2, operation, PHASE_NONE);
    cancelled.assert_rejected(&coord, operation);
    cancelled.assert_claim_fails(&pin, 2, operation, PHASE_NONE);

    let (coord, owned, old_operation) = waiting_session(TID);
    let old_pin = owned.expect_pin(&coord, old_operation);
    assert_eq!(fk_task_async_cancel(&owned.task, old_operation), 1);
    owned.assert_claim_fails(&old_pin, 2, old_operation, PHASE_NONE);
    let new_operation = fk_task_async_park(&owned.task);
    assert_ne!(new_operation, old_operation);
    owned.assert_rejected(&coord, old_operation);
    owned.assert_claim_fails(&old_pin, 2, new_operation, PHASE_PARKED);
    let new_pin = owned.expect_pin(&coord, new_operation);
    assert!(new_pin.try_claim());
    owned.assert_state(1, new_operation, PHASE_CLAIMED);

    assert_eq!(fk_task_async_cancel(&owned.task, new_operation), 1);
    assert!(owned.task.status.park());
    let next_operation = fk_task_async_park(&owned.task);
    owned.assert_claim_fails(&new_pin, 2, next_operation, PHASE_PARKED);
    owned.assert_rejected(&coord, new_operation);
    owned.claim(&coord, next_operation);
}

#[test]
fn teardown_variants_revoke_pins_and_release_exact_refs() {
    let coord = ExitCoordinator::default();
    let group = fk_exit_group_register(&coord, TGID);
    let (closed_first, operation) = OwnedTask::registered_waiting(&coord, TGID, TID, group);
    assert_eq!(fk_exit_task_close(&coord, TID, closed_first.epoch), 1);
    assert!(!closed_first.task.dispatch_binding_live());
    coord.rejects(TID, closed_first.epoch, closed_first.identity(), operation);
    closed_first.assert_state(2, operation, PHASE_PARKED);
    assert_eq!(fk_exit_task_close(&coord, TID, closed_first.epoch), 0);

    let (old, old_operation) = OwnedTask::registered_waiting(&coord, TGID, OTHER_TID, group);
    let before = Arc::strong_count(&old.task);
    let old_pin = old.expect_pin(&coord, old_operation);
    assert_eq!(Arc::strong_count(&old.task), before + 1);
    assert_eq!(fk_exit_task_close(&coord, OTHER_TID, old.epoch), 1);
    assert_eq!(Arc::strong_count(&old.task), before);
    assert!(!old.task.dispatch_binding_live());
    old.assert_claim_fails(&old_pin, 2, old_operation, PHASE_PARKED);

    let replacement = OwnedTask::register(&coord, TGID, OTHER_TID, group);
    assert_ne!(replacement.epoch, old.epoch);
    assert_ne!(replacement.identity(), old.identity());
    let new_operation = park_waiting(&replacement.task);
    assert_eq!(fk_exit_task_valid(&coord, OTHER_TID, old.epoch), 0);
    for (epoch, task, op) in [
        (old.epoch, old.identity(), old_operation),
        (old.epoch, replacement.identity(), new_operation),
        (replacement.epoch, old.identity(), new_operation),
        (replacement.epoch, replacement.identity(), old_operation),
    ] {
        coord.rejects(OTHER_TID, epoch, task, op);
    }
    replacement.claim(&coord, new_operation);
    old.assert_state(2, old_operation, PHASE_PARKED);

    const TGID_B: i32 = 6010;
    const TID_B: i32 = 6011;
    let group_b = fk_exit_group_register(&coord, TGID_B);
    let (grouped, operation) = OwnedTask::registered_waiting(&coord, TGID_B, TID_B, group_b);
    let pin = grouped.expect_pin(&coord, operation);
    assert_eq!(fk_exit_group_close(&coord, TGID_B, group_b), 1);
    assert!(!grouped.task.dispatch_binding_live());
    grouped.assert_claim_fails(&pin, 2, operation, PHASE_PARKED);
    grouped.assert_rejected(&coord, operation);

    let coord = Arc::new(ExitCoordinator::default());
    let group = fk_exit_group_register(&coord, TGID);
    let (owned, old_operation) = OwnedTask::registered_waiting(&coord, TGID, TID, group);
    let before = Arc::strong_count(&owned.task);
    assert_eq!(before, 2);
    let weak = Arc::downgrade(&owned.task);
    let identity = owned.identity();
    let old_pin = owned.expect_pin(&coord, old_operation);
    assert_eq!(Arc::strong_count(&owned.task), before + 1);
    drop(coord);
    assert_eq!(Arc::strong_count(&owned.task), before);
    assert!(!owned.task.dispatch_binding_live());
    owned.assert_claim_fails(&old_pin, 2, old_operation, PHASE_PARKED);

    let next = ExitCoordinator::default();
    let next_group = fk_exit_group_register(&next, TGID);
    let (replacement, new_operation) = OwnedTask::registered_waiting(&next, TGID, TID, next_group);
    assert_ne!(replacement.identity(), identity);
    next.rejects(TID, replacement.epoch, identity, new_operation);
    replacement.assert_rejected(&next, old_operation);
    replacement.claim(&next, new_operation);
    owned.assert_claim_fails(&old_pin, 2, old_operation, PHASE_PARKED);

    drop(old_pin);
    assert_eq!(weak.strong_count(), 1);
    drop(owned);
    assert!(weak.upgrade().is_none());
}

#[test]
fn scoped_close_and_claim_are_linearized() {
    for _ in 0..16 {
        let (coord, owned, operation) = waiting_session(TID);
        let pin = owned.expect_pin(&coord, operation);
        let (claimed, closed) = race(
            || pin.try_claim(),
            || fk_exit_task_close(&coord, owned.tid, owned.epoch),
        );
        assert_eq!(closed, 1);
        assert_eq!(fk_exit_task_valid(&coord, owned.tid, owned.epoch), 0);
        assert!(!owned.task.dispatch_binding_live());
        if claimed {
            owned.assert_state(1, operation, PHASE_CLAIMED);
        } else {
            owned.assert_state(2, operation, PHASE_PARKED);
        }
        assert!(!pin.try_claim());
    }
}

#[test]
fn scoped_wake_and_claim_are_linearized() {
    for _ in 0..16 {
        let (coord, owned, operation) = waiting_session(TID);
        let pin = owned.expect_pin(&coord, operation);
        let (claimed, woke) = race(
            || pin.try_claim(),
            || fk_task_async_wake(&owned.task, operation),
        );
        assert_eq!(
            i32::from(claimed) + woke,
            1,
            "exactly one wake/claim winner"
        );
        if claimed {
            owned.assert_state(1, operation, PHASE_CLAIMED);
        } else {
            owned.assert_state(2, operation, PHASE_READY);
        }
        assert!(!pin.try_claim());
        assert_eq!(fk_task_async_cancel(&owned.task, operation), 1);
        owned.assert_state(if claimed { 1 } else { 2 }, operation, PHASE_NONE);
    }
}
