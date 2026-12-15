//! Task and thread-group lifetime epochs. The scheduler registers every live
//! process group and task here, then closes them on task or group exit.
//! Signal ingress captures the current epoch and revalidates it when the
//! scheduler applies the queued work, so a recycled TID or TGID never receives
//! an older task's signal. Closing is terminal: a closed epoch can never be
//! reopened, and registration always allocates a fresh epoch.
use std::collections::HashMap;
use std::sync::{Mutex, MutexGuard};

struct TaskSlot {
    tgid: i32,
    epoch: u64,
}

struct GroupSlot {
    epoch: u64,
}

#[derive(Default)]
struct State {
    next_epoch: u64,
    groups: HashMap<i32, GroupSlot>,
    tasks: HashMap<i32, TaskSlot>,
}

#[derive(Default)]
pub struct ExitCoordinator(Mutex<State>);

impl ExitCoordinator {
    fn lock(&self) -> MutexGuard<'_, State> {
        self.0.lock().unwrap()
    }
}

fn allocate(state: &mut State) -> Option<u64> {
    let next = state.next_epoch.checked_add(1)?;
    state.next_epoch = next;
    Some(next)
}

#[no_mangle]
pub extern "C" fn fk_exit_new() -> *mut ExitCoordinator {
    Box::into_raw(Box::new(ExitCoordinator::default()))
}

#[no_mangle]
unsafe extern "C" fn fk_exit_free(ptr: *mut ExitCoordinator) {
    if !ptr.is_null() {
        drop(unsafe { Box::from_raw(ptr) });
    }
}

// Registering a thread group starts a new epoch and discards any stale member
// tasks left from the previous occupant of this TGID.
#[no_mangle]
pub extern "C" fn fk_exit_group_register(coord: &ExitCoordinator, tgid: i32) -> u64 {
    if tgid <= 0 {
        return 0;
    }
    let mut state = coord.lock();
    let Some(epoch) = allocate(&mut state) else {
        return 0;
    };
    state.tasks.retain(|_, task| task.tgid != tgid);
    state.groups.insert(tgid, GroupSlot { epoch });
    epoch
}

// An unregistered process in a unit test can still own a live task group.
#[no_mangle]
pub extern "C" fn fk_exit_group_ensure(coord: &ExitCoordinator, tgid: i32) -> u64 {
    if tgid <= 0 {
        return 0;
    }
    let mut state = coord.lock();
    if let Some(group) = state.groups.get(&tgid) {
        return group.epoch;
    }
    let Some(epoch) = allocate(&mut state) else {
        return 0;
    };
    state.groups.insert(tgid, GroupSlot { epoch });
    epoch
}

#[no_mangle]
pub extern "C" fn fk_exit_group_epoch(coord: &ExitCoordinator, tgid: i32) -> u64 {
    let state = coord.lock();
    state.groups.get(&tgid).map_or(0, |group| group.epoch)
}

#[no_mangle]
pub extern "C" fn fk_exit_group_valid(coord: &ExitCoordinator, tgid: i32, epoch: u64) -> i32 {
    if epoch == 0 {
        return 0;
    }
    let state = coord.lock();
    i32::from(
        state
            .groups
            .get(&tgid)
            .is_some_and(|group| group.epoch == epoch),
    )
}

// A task epoch requires the owning group epoch to still be live. A recycled
// TID receives a fresh task epoch even inside the same process.
#[no_mangle]
pub extern "C" fn fk_exit_task_register(
    coord: &ExitCoordinator,
    tid: i32,
    tgid: i32,
    group_epoch: u64,
) -> u64 {
    if tid <= 0 || tgid <= 0 || group_epoch == 0 {
        return 0;
    }
    let mut state = coord.lock();
    if !state
        .groups
        .get(&tgid)
        .is_some_and(|group| group.epoch == group_epoch)
    {
        return 0;
    }
    // A live TID slot is not overwritten across groups. Managed re-registration
    // of the same task instance is idempotent and does not call this entry.
    if state.tasks.contains_key(&tid) {
        return 0;
    }
    let Some(epoch) = allocate(&mut state) else {
        return 0;
    };
    state.tasks.insert(tid, TaskSlot { tgid, epoch });
    epoch
}

#[no_mangle]
pub extern "C" fn fk_exit_task_epoch(coord: &ExitCoordinator, tid: i32) -> u64 {
    let state = coord.lock();
    state.tasks.get(&tid).map_or(0, |task| task.epoch)
}

#[no_mangle]
pub extern "C" fn fk_exit_task_valid(coord: &ExitCoordinator, tid: i32, epoch: u64) -> i32 {
    if epoch == 0 {
        return 0;
    }
    let state = coord.lock();
    match state.tasks.get(&tid) {
        Some(task) if task.epoch == epoch => i32::from(state.groups.contains_key(&task.tgid)),
        _ => 0,
    }
}

#[no_mangle]
pub extern "C" fn fk_exit_task_close(coord: &ExitCoordinator, tid: i32, epoch: u64) -> i32 {
    if epoch == 0 {
        return 0;
    }
    let mut state = coord.lock();
    if state
        .tasks
        .get(&tid)
        .is_some_and(|task| task.epoch == epoch)
    {
        state.tasks.remove(&tid);
        return 1;
    }
    0
}

// Group exit is terminal for the group and removes every live task in it.
// Returns -1 for a stale or already closed group, otherwise the number of
// task slots removed.
#[no_mangle]
pub extern "C" fn fk_exit_group_close(coord: &ExitCoordinator, tgid: i32, epoch: u64) -> i32 {
    if epoch == 0 {
        return -1;
    }
    let mut state = coord.lock();
    if !state
        .groups
        .get(&tgid)
        .is_some_and(|group| group.epoch == epoch)
    {
        return -1;
    }
    state.groups.remove(&tgid);
    let before = state.tasks.len();
    state.tasks.retain(|_, task| task.tgid != tgid);
    i32::try_from(before - state.tasks.len()).unwrap_or(-1)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn task_exit_does_not_invalidate_live_group() {
        let coord = ExitCoordinator::default();
        let group = fk_exit_group_register(&coord, 100);
        assert_ne!(group, 0);
        let leader = fk_exit_task_register(&coord, 100, 100, group);
        let worker = fk_exit_task_register(&coord, 101, 100, group);
        assert_ne!(leader, 0);
        assert_ne!(worker, 0);

        assert_eq!(fk_exit_task_close(&coord, 100, leader), 1);
        assert_eq!(fk_exit_task_close(&coord, 100, leader), 0);
        assert_eq!(fk_exit_task_valid(&coord, 100, leader), 0);
        assert_eq!(fk_exit_task_valid(&coord, 101, worker), 1);
        assert_eq!(fk_exit_group_valid(&coord, 100, group), 1);
    }

    #[test]
    fn group_exit_is_terminal_and_rejects_stale_epochs() {
        let coord = ExitCoordinator::default();
        let group = fk_exit_group_register(&coord, 200);
        let leader = fk_exit_task_register(&coord, 200, 200, group);
        let worker = fk_exit_task_register(&coord, 201, 200, group);

        assert_eq!(fk_exit_group_close(&coord, 200, group), 2);
        assert_eq!(fk_exit_group_close(&coord, 200, group), -1);
        assert_eq!(fk_exit_group_valid(&coord, 200, group), 0);
        assert_eq!(fk_exit_task_valid(&coord, 200, leader), 0);
        assert_eq!(fk_exit_task_valid(&coord, 201, worker), 0);

        let next = fk_exit_group_register(&coord, 200);
        assert_ne!(next, group);
        let replacement = fk_exit_task_register(&coord, 200, 200, next);
        assert_ne!(replacement, leader);
        assert_eq!(fk_exit_task_valid(&coord, 200, leader), 0);
        assert_eq!(fk_exit_task_valid(&coord, 200, replacement), 1);
    }

    #[test]
    fn recycled_tid_never_matches_old_ingress_epoch() {
        let coord = ExitCoordinator::default();
        let group = fk_exit_group_register(&coord, 300);
        let first = fk_exit_task_register(&coord, 301, 300, group);
        let captured = fk_exit_task_epoch(&coord, 301);
        assert_eq!(captured, first);

        assert_eq!(fk_exit_task_close(&coord, 301, first), 1);
        let second = fk_exit_task_register(&coord, 301, 300, group);
        assert_ne!(second, first);
        assert_eq!(fk_exit_task_valid(&coord, 301, captured), 0);
        assert_eq!(fk_exit_task_valid(&coord, 301, second), 1);
    }

    #[test]
    fn task_registration_requires_live_group_epoch() {
        let coord = ExitCoordinator::default();
        assert_eq!(fk_exit_task_register(&coord, 401, 400, 7), 0);
        let group = fk_exit_group_register(&coord, 400);
        assert_eq!(fk_exit_task_register(&coord, 401, 400, group + 1), 0);
        assert_ne!(fk_exit_group_ensure(&coord, 400), 0);
        assert_eq!(fk_exit_group_ensure(&coord, 400), group);
    }

    #[test]
    fn duplicate_live_tid_registration_is_rejected_without_mutating_existing_slot() {
        let coord = ExitCoordinator::default();
        let first_group = fk_exit_group_register(&coord, 600);
        let first = fk_exit_task_register(&coord, 601, 600, first_group);
        let second_group = fk_exit_group_register(&coord, 700);
        assert_ne!(first, 0);
        assert_ne!(second_group, 0);

        assert_eq!(fk_exit_task_register(&coord, 601, 700, second_group), 0);
        assert_eq!(fk_exit_task_epoch(&coord, 601), first);
        assert_eq!(fk_exit_task_valid(&coord, 601, first), 1);

        assert_eq!(fk_exit_group_close(&coord, 600, first_group), 1);
        let replacement = fk_exit_task_register(&coord, 601, 700, second_group);
        assert_ne!(replacement, 0);
        assert_ne!(replacement, first);
        assert_eq!(fk_exit_task_valid(&coord, 601, first), 0);
        assert_eq!(fk_exit_task_valid(&coord, 601, replacement), 1);
    }

    #[test]
    fn exhausted_ids_fail_closed_without_mutating_live_state() {
        let coord = ExitCoordinator::default();
        let group = fk_exit_group_register(&coord, 500);
        let task = fk_exit_task_register(&coord, 501, 500, group);
        assert_ne!(task, 0);
        coord.0.lock().unwrap().next_epoch = u64::MAX;

        assert_eq!(fk_exit_group_register(&coord, 502), 0);
        assert_eq!(fk_exit_group_epoch(&coord, 502), 0);
        assert_eq!(fk_exit_group_ensure(&coord, 503), 0);
        assert_eq!(fk_exit_task_register(&coord, 501, 500, group), 0);
        assert_eq!(fk_exit_task_valid(&coord, 501, task), 1);
        assert_eq!(fk_exit_group_valid(&coord, 500, group), 1);
        assert_ne!(fk_exit_group_ensure(&coord, 500), 0);
    }
}
