use super::{
    fk_exit_group_close, fk_exit_group_register, fk_exit_task_claim_ready, fk_exit_task_close,
    fk_exit_task_register, fk_exit_task_register_owned, fk_exit_task_valid, ExitCoordinator,
};
use crate::scheduler::{fk_ready_pop, fk_ready_push, ReadyQueue};
use crate::task::{
    fk_process_write, fk_task_drop, fk_task_new, fk_task_ready_slot, fk_task_set_status,
    fk_task_status, Process, Task,
};
use std::sync::mpsc::{self, Receiver, RecvTimeoutError, SyncSender};
use std::sync::Arc;
use std::thread;
use std::time::Duration;

const TGID: i32 = 40;
const TID: i32 = 41;
const OTHER_TID: i32 = 42;
const WATCHDOG: Duration = Duration::from_secs(5);

fn recv<T>(rx: &Receiver<T>) -> T {
    match rx.recv_timeout(WATCHDOG) {
        Ok(value) => value,
        Err(RecvTimeoutError::Disconnected) => panic!("bounded channel disconnected"),
        Err(RecvTimeoutError::Timeout) => panic!("bounded channel timed out"),
    }
}

fn send<T>(tx: &SyncSender<T>, value: T) {
    tx.try_send(value).expect("bounded channel capacity");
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
            send(&first_ready, ());
            recv(&first_go_rx);
            first()
        });
        let second_ready = ready_tx.clone();
        let second_worker = scope.spawn(move || {
            send(&second_ready, ());
            recv(&second_go_rx);
            second()
        });
        drop(ready_tx);
        recv(&ready_rx);
        recv(&ready_rx);
        send(&first_go_tx, ());
        send(&second_go_tx, ());
        drop((first_go_tx, second_go_tx));
        let first_out = first_worker.join().expect("first race worker");
        let second_out = second_worker.join().expect("second race worker");
        (first_out, second_out)
    })
}

struct OwnedTask {
    raw: *mut Task,
    task: Arc<Task>,
    epoch: u64,
}

impl OwnedTask {
    fn register(coord: &ExitCoordinator, tid: i32, group_epoch: u64) -> Self {
        let process = Process::default();
        assert_eq!(fk_process_write(&process, 0, TGID), 0);
        let raw = fk_task_new(&process, tid);
        assert!(!raw.is_null());
        // SAFETY: `raw` is the original `fk_task_new` pointer owning one strong
        // reference kept live in this test; tid and tgid match the request.
        let epoch = unsafe { fk_exit_task_register_owned(coord, tid, TGID, group_epoch, raw) };
        assert_ne!(epoch, 0);
        // SAFETY: take one additional owned Arc over the same allocation while
        // the original raw strong reference stays live until `Drop`.
        unsafe { Arc::increment_strong_count(raw) };
        let task = unsafe { Arc::from_raw(raw) };
        Self { raw, task, epoch }
    }
}

impl Drop for OwnedTask {
    fn drop(&mut self) {
        // SAFETY: `raw` still owns its original factory strong reference and is
        // released exactly once; the test Arc is dropped separately.
        unsafe { fk_task_drop(self.raw) };
    }
}

fn assert_rejected(coord: &ExitCoordinator, epoch: u64, task: &Task, status: i32, slot: i32) {
    assert_eq!(fk_exit_task_claim_ready(coord, epoch, task), 0);
    assert_eq!(fk_task_status(task), status);
    assert_eq!(fk_task_ready_slot(task), slot);
}

#[test]
fn queued_task_claims_only_after_dequeue() {
    let coord = ExitCoordinator::default();
    let group = fk_exit_group_register(&coord, TGID);
    let owned = OwnedTask::register(&coord, TID, group);
    let mut queue = ReadyQueue::default();

    let slot = fk_ready_push(&mut queue, &owned.task);
    assert!(slot >= 0);
    assert_eq!(fk_task_status(&owned.task), 0);
    assert_rejected(&coord, owned.epoch, &owned.task, 0, slot);

    assert_eq!(fk_ready_pop(&mut queue), slot);
    assert_eq!(fk_task_ready_slot(&owned.task), -1);
    assert_eq!(
        fk_exit_task_claim_ready(&coord, owned.epoch, &owned.task),
        1
    );
    assert_eq!(fk_task_status(&owned.task), 1);

    // Duplicate claim after READY -> RUNNING is rejected without change.
    assert_rejected(&coord, owned.epoch, &owned.task, 1, -1);
}

#[test]
fn rejects_zero_stale_missing_and_unowned_slots() {
    let coord = ExitCoordinator::default();
    let group = fk_exit_group_register(&coord, TGID);
    let owned = OwnedTask::register(&coord, TID, group);
    let unowned_epoch = fk_exit_task_register(&coord, OTHER_TID, TGID, group);
    assert_ne!(unowned_epoch, 0);
    let unowned = Arc::new(Task::new(&Process::default(), OTHER_TID));

    assert_rejected(&coord, 0, &owned.task, 0, -1);
    assert_rejected(&coord, owned.epoch + 1, &owned.task, 0, -1);
    assert_rejected(&coord, group, &owned.task, 0, -1);
    assert_rejected(&coord, unowned_epoch, &unowned, 0, -1);
    assert_rejected(&coord, unowned_epoch, &owned.task, 0, -1);

    assert_eq!(
        fk_exit_task_claim_ready(&coord, owned.epoch, &owned.task),
        1
    );
    assert_eq!(fk_task_status(&owned.task), 1);
    assert_eq!(fk_task_status(&unowned), 0);
}

#[test]
fn exact_task_allocation_and_mirrored_sessions_are_isolated() {
    let first = ExitCoordinator::default();
    let second = ExitCoordinator::default();
    let first_group = fk_exit_group_register(&first, TGID);
    let second_group = fk_exit_group_register(&second, TGID);
    assert_eq!(first_group, second_group);
    let first_task = OwnedTask::register(&first, TID, first_group);
    let second_task = OwnedTask::register(&second, TID, second_group);
    // Fresh coordinators allocate identical epoch sequences for identical
    // identities, leaving only the owned allocation to distinguish the slots.
    assert_eq!(first_task.epoch, second_task.epoch);

    let intruder = Arc::new(Task::new(&Process::default(), TID));
    assert_eq!(fk_task_status(&intruder), 0);
    assert_rejected(&first, first_task.epoch, &intruder, 0, -1);
    assert_rejected(&first, second_task.epoch, &second_task.task, 0, -1);
    assert_rejected(&second, second_task.epoch, &first_task.task, 0, -1);

    assert_eq!(
        fk_exit_task_claim_ready(&first, first_task.epoch, &first_task.task),
        1
    );
    assert_eq!(fk_task_status(&first_task.task), 1);
    assert_eq!(fk_task_status(&second_task.task), 0);
    assert_eq!(
        fk_exit_task_claim_ready(&second, second_task.epoch, &second_task.task),
        1
    );
    assert_eq!(fk_task_status(&second_task.task), 1);
}

#[test]
fn close_and_group_close_reject_claims_without_changing_state() {
    let coord = ExitCoordinator::default();
    let group = fk_exit_group_register(&coord, TGID);
    let closed = OwnedTask::register(&coord, TID, group);
    assert_eq!(fk_exit_task_close(&coord, TID, closed.epoch), 1);
    assert_rejected(&coord, closed.epoch, &closed.task, 0, -1);

    let grouped = OwnedTask::register(&coord, OTHER_TID, group);
    assert_eq!(fk_exit_group_close(&coord, TGID, group), 1);
    assert_rejected(&coord, grouped.epoch, &grouped.task, 0, -1);
    assert_rejected(&coord, closed.epoch, &closed.task, 0, -1);
}

#[test]
fn recycled_tid_replacement_rejects_old_epochs_and_tasks() {
    let coord = ExitCoordinator::default();
    let group = fk_exit_group_register(&coord, TGID);
    let old = OwnedTask::register(&coord, TID, group);
    assert_eq!(fk_exit_task_close(&coord, TID, old.epoch), 1);
    let replacement = OwnedTask::register(&coord, TID, group);
    assert_ne!(replacement.epoch, old.epoch);

    assert_rejected(&coord, replacement.epoch, &old.task, 0, -1);
    assert_rejected(&coord, old.epoch, &replacement.task, 0, -1);
    assert_rejected(&coord, old.epoch, &old.task, 0, -1);

    assert_eq!(
        fk_exit_task_claim_ready(&coord, replacement.epoch, &replacement.task),
        1
    );
    assert_eq!(fk_task_status(&replacement.task), 1);
    assert_eq!(fk_task_status(&old.task), 0);
}

#[test]
fn waiting_and_terminal_states_are_rejected_unchanged() {
    let coord = ExitCoordinator::default();
    let group = fk_exit_group_register(&coord, TGID);
    let owned = OwnedTask::register(&coord, TID, group);

    for state in [2, 3, 4] {
        fk_task_set_status(&owned.task, state);
        assert_rejected(&coord, owned.epoch, &owned.task, state, -1);
    }
}

#[test]
fn concurrent_claims_succeed_exactly_once() {
    let coord = ExitCoordinator::default();
    let group = fk_exit_group_register(&coord, TGID);
    let owned = OwnedTask::register(&coord, TID, group);
    let epoch = owned.epoch;
    let coord_ref = &coord;
    let task_ref = owned.task.as_ref();

    let (first, second) = race(
        || fk_exit_task_claim_ready(coord_ref, epoch, task_ref),
        || fk_exit_task_claim_ready(coord_ref, epoch, task_ref),
    );

    assert_eq!(first + second, 1);
    assert_eq!(fk_task_status(task_ref), 1);
    assert_eq!(fk_task_ready_slot(task_ref), -1);
}

#[test]
fn concurrent_claim_versus_close_is_linearized() {
    let coord = ExitCoordinator::default();
    let group = fk_exit_group_register(&coord, TGID);
    let owned = OwnedTask::register(&coord, TID, group);
    let epoch = owned.epoch;
    let coord_ref = &coord;
    let task_ref = owned.task.as_ref();

    let (claim_result, close_result) = race(
        || fk_exit_task_claim_ready(coord_ref, epoch, task_ref),
        || fk_exit_task_close(coord_ref, TID, epoch),
    );

    // Close of the live slot always succeeds once; the claim either preceded
    // it (Running, claim 1) or found the removed slot (Ready, claim 0).
    assert_eq!(close_result, 1);
    assert!(claim_result == 0 || claim_result == 1);
    assert_eq!(fk_task_status(task_ref), claim_result);
    assert_eq!(fk_exit_task_valid(coord_ref, TID, epoch), 0);
}

#[test]
fn deterministic_close_and_claim_orderings_keep_terminal_state() {
    let coord = ExitCoordinator::default();
    let group = fk_exit_group_register(&coord, TGID);

    let closed_first = OwnedTask::register(&coord, TID, group);
    assert_eq!(fk_exit_task_close(&coord, TID, closed_first.epoch), 1);
    assert_eq!(fk_exit_task_valid(&coord, TID, closed_first.epoch), 0);
    assert_rejected(&coord, closed_first.epoch, &closed_first.task, 0, -1);

    let claimed_first = OwnedTask::register(&coord, OTHER_TID, group);
    assert_eq!(
        fk_exit_task_claim_ready(&coord, claimed_first.epoch, &claimed_first.task),
        1
    );
    assert_eq!(
        fk_exit_task_close(&coord, OTHER_TID, claimed_first.epoch),
        1
    );
    assert_eq!(
        fk_exit_task_valid(&coord, OTHER_TID, claimed_first.epoch),
        0
    );
    assert_eq!(fk_task_status(&claimed_first.task), 1);
}
