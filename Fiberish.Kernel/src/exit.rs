//! Task and thread-group lifetime epochs. The scheduler registers every live
//! process group and task here, then closes them on task or group exit.
//! Signal ingress captures the current epoch and revalidates it when the
//! scheduler applies the queued work, so a recycled TID or TGID never receives
//! an older task's signal. Closing is terminal: a closed epoch can never be
//! reopened, and registration always allocates a fresh epoch.
use crate::task::{
    fk_task_claim_ready, fk_task_identity, fk_task_ready_slot, fk_task_status, Task,
};
use std::collections::hash_map::Entry;
use std::collections::{HashMap, HashSet};
use std::sync::{Arc, Mutex, MutexGuard};

#[cfg(all(test, not(target_arch = "wasm32")))]
mod claim_ready;
pub(crate) mod controlled;
pub(crate) mod dispatch;
#[cfg(all(test, not(target_arch = "wasm32")))]
mod ffi_ownership;
#[cfg(test)]
mod lease_pin;
#[cfg(all(test, not(target_arch = "wasm32")))]
mod local_futex_pin;

// Match LaneStatus::READY.
const TASK_STATUS_READY: i32 = 0;

// Shared eligibility reads: exact queued slot, READY status, then the final
// Acquire binding observation. Owner keeps queue and status stable during
// selection; an earlier revocation rejects, a later close leaves selection in
// flight.
fn ready_lease_eligible(task: &Task, ready_slot: i32) -> bool {
    fk_task_ready_slot(task) == ready_slot
        && fk_task_status(task) == TASK_STATUS_READY
        && task.dispatch_binding_live()
}

#[derive(Clone, Copy, Debug, Eq, Hash, PartialEq)]
pub(crate) struct TaskKey {
    pub(crate) tid: i32,
    pub(crate) epoch: u64,
}

struct TaskSlot {
    tgid: i32,
    epoch: u64,
    // Present when the production owned entry registered this task; holds one
    // strong reference for the slot lifetime. Controlled entries leave it None.
    task: Option<Arc<Task>>,
}

impl Drop for TaskSlot {
    fn drop(&mut self) {
        // Only owned slots revoke; Rust drops the Arc immediately afterwards.
        if let Some(task) = &self.task {
            task.revoke_dispatch_binding();
        }
    }
}

/// A lock-free lease eligibility proof for one exact queued owned task.
/// Holds its own Task Arc and the original queued ready slot. It exposes no
/// bare Task and no mutable state.
pub(crate) struct ReadyLeasePin {
    task: Arc<Task>,
    ready_slot: i32,
}

impl ReadyLeasePin {
    /// Lock-free selection check for this pinned queued task.
    pub(crate) fn eligible(&self) -> bool {
        ready_lease_eligible(&self.task, self.ready_slot)
    }
}

/// Validated Native local futex resume proof: exact retained Task allocation
/// and parked operation id, owning its Arc and exposing no bare Task.
#[cfg(not(target_arch = "wasm32"))]
pub(crate) struct LocalFutexPin {
    task: Arc<Task>,
    operation: i64,
}

#[cfg(not(target_arch = "wasm32"))]
impl LocalFutexPin {
    pub(crate) fn try_claim(&self) -> bool {
        self.task.try_claim_local_futex(self.operation)
    }
}

struct GroupSlot {
    epoch: u64,
    members: HashSet<i32>,
}

#[derive(Default)]
struct State {
    next_epoch: u64,
    groups: HashMap<i32, GroupSlot>,
    tasks: HashMap<i32, TaskSlot>,
    dispatch: Option<Box<dispatch::DispatchState>>,
}

impl State {
    fn task_key(&self, tid: i32) -> Option<TaskKey> {
        self.tasks.get(&tid).map(|task| TaskKey {
            tid,
            epoch: task.epoch,
        })
    }

    fn live_slot(&self, key: TaskKey) -> Option<&TaskSlot> {
        let task = self.tasks.get(&key.tid)?;
        if task.epoch != key.epoch
            || !self
                .groups
                .get(&task.tgid)
                .is_some_and(|group| group.members.contains(&key.tid))
        {
            return None;
        }
        Some(task)
    }

    fn is_live(&self, key: TaskKey) -> bool {
        self.live_slot(key).is_some()
    }

    fn remove_task(&mut self, tid: i32) -> Option<TaskKey> {
        let task = self.tasks.remove(&tid)?;
        if let Some(group) = self.groups.get_mut(&task.tgid) {
            group.members.remove(&tid);
        }
        let key = TaskKey {
            tid,
            epoch: task.epoch,
        };
        // Withdraw PI waits and transfer owned PI locks before the dispatch
        // priority node is removed.
        dispatch::service::pi::settle_task_pi(self, key);
        if let Some(dispatch) = self.dispatch.as_deref_mut() {
            dispatch.remove_task(key);
        }
        Some(key)
    }

    fn remove_task_if_epoch(&mut self, key: TaskKey) -> bool {
        if self
            .tasks
            .get(&key.tid)
            .is_none_or(|task| task.epoch != key.epoch)
        {
            return false;
        }
        self.remove_task(key.tid).is_some()
    }

    // Remove only live membership for a task whose PI waits/ownership, entry
    // and priority node were already settled by terminal cleanup.
    fn remove_settled_task_if_epoch(&mut self, key: TaskKey) -> bool {
        let Some(task) = self.tasks.get(&key.tid) else {
            return false;
        };
        if task.epoch != key.epoch {
            return false;
        }
        let tgid = task.tgid;
        self.tasks.remove(&key.tid);
        if let Some(group) = self.groups.get_mut(&tgid) {
            group.members.remove(&key.tid);
        }
        true
    }

    fn remove_group(&mut self, tgid: i32, expected_epoch: Option<u64>) -> Option<usize> {
        let Entry::Occupied(entry) = self.groups.entry(tgid) else {
            return None;
        };
        if expected_epoch.is_some_and(|epoch| entry.get().epoch != epoch) {
            return None;
        }
        let group = entry.remove();
        // Exclude dying group peers from PI handoff: when any PI waiter is
        // active, withdraw every member's pending wait and outgoing donations
        // before any member releases an owned lock.
        if self
            .dispatch
            .as_ref()
            .is_some_and(|dispatch| dispatch.has_pi_waiters())
        {
            for tid in &group.members {
                if let Some(key) = self.task_key(*tid) {
                    dispatch::service::pi::withdraw_dying_task(self, key);
                }
            }
        }
        let mut removed = 0;
        for tid in group.members {
            if self.remove_task(tid).is_some() {
                removed += 1;
            }
        }
        Some(removed)
    }
}

#[derive(Default)]
pub struct ExitCoordinator(Mutex<State>);

impl ExitCoordinator {
    fn lock(&self) -> MutexGuard<'_, State> {
        self.0.lock().unwrap()
    }

    /// Pin one live owned, queued READY task for route selection. `task` is
    /// the opaque numeric identity of the exact retained Task allocation
    /// (never dereferenced), and `ready_slot` is the original queued token
    /// index. The coordinator lock validates the live TaskSlot, owned Arc
    /// identity, queued slot and READY status before cloning the retained Arc.
    pub(crate) fn pin_ready_lease(
        &self,
        tid: i32,
        epoch: u64,
        task: u64,
        ready_slot: i32,
    ) -> Option<ReadyLeasePin> {
        if epoch == 0 || ready_slot < 0 || task == 0 {
            return None;
        }
        let state = self.lock();
        let slot = state.live_slot(TaskKey { tid, epoch })?;
        let owned = slot.task.as_ref()?;
        if Arc::as_ptr(owned) as usize as u64 != task || !ready_lease_eligible(owned, ready_slot) {
            return None;
        }
        Some(ReadyLeasePin {
            task: Arc::clone(owned),
            ready_slot,
        })
    }

    /// Coordinator -> task async lock order. `task` is an opaque numeric
    /// allocation identity, never dereferenced; validate the live owned slot,
    /// exact `Arc::as_ptr` identity, live binding, unqueued Waiting status and
    /// exact positive unretired Parked operation before cloning the Arc.
    #[cfg(not(target_arch = "wasm32"))]
    pub(crate) fn pin_local_futex(
        &self,
        tid: i32,
        epoch: u64,
        task: u64,
        operation: i64,
    ) -> Option<LocalFutexPin> {
        if tid <= 0 || epoch == 0 || task == 0 || operation <= 0 {
            return None;
        }
        let state = self.lock();
        let slot = state.live_slot(TaskKey { tid, epoch })?;
        let owned = slot.task.as_ref()?;
        if Arc::as_ptr(owned) as usize as u64 != task || !owned.local_futex_admissible(operation) {
            return None;
        }
        Some(LocalFutexPin {
            task: Arc::clone(owned),
            operation,
        })
    }
}

fn allocate(state: &mut State) -> Option<u64> {
    let next = state.next_epoch.checked_add(1)?;
    state.next_epoch = next;
    Some(next)
}

// Validate a task registration and return the next epoch without committing
// it. Callers claim any task marker first and then commit the returned epoch.
fn prepare_task_registration(state: &State, tid: i32, tgid: i32, group_epoch: u64) -> Option<u64> {
    if tid <= 0 || tgid <= 0 || group_epoch == 0 {
        return None;
    }
    let group = state.groups.get(&tgid)?;
    if group.epoch != group_epoch {
        return None;
    }
    // A live TID slot is not overwritten across groups. Managed re-registration
    // of the same task instance is idempotent and does not call this entry.
    if state.tasks.contains_key(&tid) {
        return None;
    }
    state.next_epoch.checked_add(1)
}

fn commit_task_registration(
    state: &mut State,
    tid: i32,
    tgid: i32,
    epoch: u64,
    task: Option<Arc<Task>>,
) {
    state.next_epoch = epoch;
    state.tasks.insert(tid, TaskSlot { tgid, epoch, task });
    state
        .groups
        .get_mut(&tgid)
        .expect("validated live group")
        .members
        .insert(tid);
}

// Shared by the managed ensure entry and controlled Rust groups. The caller
// rejects an existing group before calling this when creation must be unique.
fn ensure_group_locked(state: &mut State, tgid: i32) -> Option<u64> {
    if tgid <= 0 {
        return None;
    }
    if let Some(group) = state.groups.get(&tgid) {
        return Some(group.epoch);
    }
    let epoch = allocate(state)?;
    state.groups.insert(
        tgid,
        GroupSlot {
            epoch,
            members: HashSet::new(),
        },
    );
    Some(epoch)
}

#[no_mangle]
pub extern "C" fn fk_exit_new() -> *mut ExitCoordinator {
    Arc::into_raw(Arc::new(ExitCoordinator::default())).cast_mut()
}

/// # Safety
/// `ptr` must be null or a live pointer returned by `fk_exit_new` (or an
/// equivalent `Arc::into_raw`) that owns one strong reference not yet released.
/// After this call the pointer is invalid for the caller; other Arc owners keep
/// the coordinator live.
#[no_mangle]
unsafe extern "C" fn fk_exit_free(ptr: *mut ExitCoordinator) {
    if !ptr.is_null() {
        // SAFETY: contract above; from_raw reclaims exactly the handle's one
        // strong reference. Retained coordinator Arcs remain valid.
        drop(unsafe { Arc::from_raw(ptr) });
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
    state.remove_group(tgid, None);
    state.groups.insert(
        tgid,
        GroupSlot {
            epoch,
            members: HashSet::new(),
        },
    );
    epoch
}

// An unregistered process in a unit test can still own a live task group.
#[no_mangle]
pub extern "C" fn fk_exit_group_ensure(coord: &ExitCoordinator, tgid: i32) -> u64 {
    let mut state = coord.lock();
    ensure_group_locked(&mut state, tgid).unwrap_or(0)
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
    let mut state = coord.lock();
    let Some(epoch) = prepare_task_registration(&state, tid, tgid, group_epoch) else {
        return 0;
    };
    commit_task_registration(&mut state, tid, tgid, epoch, None);
    epoch
}

/// Register one task lifetime and retain the caller's task allocation for the
/// slot lifetime.
///
/// # Safety
/// `task` may be null, which is rejected with `0`. Any non-null pointer must
/// be the original pointer obtained from `fk_task_new` or `Arc::into_raw` for
/// a live `Task`, with one raw strong reference kept live for the entire call;
/// `Arc::as_ptr` is not allowed. On success the coordinator retains one
/// additional strong reference to that exact Arc allocation until the slot is
/// closed, its group closes or terminal removal drops it. The claim marker is
/// permanent for the allocation lifetime after successful registration, not
/// released on process teardown or by this entry.
#[no_mangle]
pub unsafe extern "C" fn fk_exit_task_register_owned(
    coord: &ExitCoordinator,
    tid: i32,
    tgid: i32,
    group_epoch: u64,
    task: *const Task,
) -> u64 {
    if task.is_null() || tid <= 0 || tgid <= 0 || group_epoch == 0 {
        return 0;
    }
    // SAFETY: the caller pins the allocation and its strong reference for the
    // duration of this call; identity reads acquire no coordinator lock.
    let task_ref = unsafe { &*task };
    if fk_task_identity(task_ref, 14) != tid
        || fk_task_identity(task_ref, 0) != tgid
        || fk_task_identity(task_ref, 15) != tgid
    {
        return 0;
    }
    let mut state = coord.lock();
    // Calculate the next epoch before claiming so exhaustion leaves the task
    // marker untouched and the live coordinator able to retry.
    let Some(epoch) = prepare_task_registration(&state, tid, tgid, group_epoch) else {
        return 0;
    };
    // The dispatch binding marker is the single permanent lifetime
    // registration claim, shared with controlled bind_ready across sessions
    // and after close.
    if !task_ref.claim_dispatch_binding() {
        return 0;
    }
    // SAFETY: `task` is the original pointer from `Arc::into_raw`/`fk_task_new`
    // and its raw strong reference is live for the call; each of these calls
    // consumes or creates exactly one reference count.
    let owned = unsafe {
        Arc::increment_strong_count(task);
        Arc::from_raw(task)
    };
    commit_task_registration(&mut state, tid, tgid, epoch, Some(owned));
    epoch
}

// Claim one dequeued ready task owned by this coordinator slot. The coordinator
// lock stays held across the dequeue check and READY -> RUNNING transition so a
// concurrent close cannot observe the task as both ready and claimed.
#[no_mangle]
pub extern "C" fn fk_exit_task_claim_ready(
    coord: &ExitCoordinator,
    epoch: u64,
    task: &Task,
) -> i32 {
    if epoch == 0 {
        return 0;
    }
    let tid = fk_task_identity(task, 14);
    let state = coord.lock();
    let Some(slot) = state.live_slot(TaskKey { tid, epoch }) else {
        return 0;
    };
    if !slot
        .task
        .as_deref()
        .is_some_and(|owned| std::ptr::eq(owned, task))
    {
        return 0;
    }
    fk_task_claim_ready(task)
}

#[no_mangle]
pub extern "C" fn fk_exit_task_epoch(coord: &ExitCoordinator, tid: i32) -> u64 {
    let state = coord.lock();
    state.task_key(tid).map_or(0, |key| key.epoch)
}

#[no_mangle]
pub extern "C" fn fk_exit_task_valid(coord: &ExitCoordinator, tid: i32, epoch: u64) -> i32 {
    if epoch == 0 {
        return 0;
    }
    let state = coord.lock();
    i32::from(state.is_live(TaskKey { tid, epoch }))
}

#[no_mangle]
pub extern "C" fn fk_exit_task_close(coord: &ExitCoordinator, tid: i32, epoch: u64) -> i32 {
    if epoch == 0 {
        return 0;
    }
    let mut state = coord.lock();
    if !state.is_live(TaskKey { tid, epoch }) {
        return 0;
    }
    i32::from(state.remove_task(tid).is_some())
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
    let removed = state.remove_group(tgid, Some(epoch));
    removed.map_or(-1, |removed| i32::try_from(removed).unwrap_or(-1))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::task::{fk_process_write, Process};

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
    fn group_register_renews_epoch_and_removes_previous_members() {
        let coord = ExitCoordinator::default();
        let old_group = fk_exit_group_register(&coord, 800);
        let leader = fk_exit_task_register(&coord, 800, 800, old_group);
        let worker = fk_exit_task_register(&coord, 801, 800, old_group);
        let bystander_group = fk_exit_group_register(&coord, 900);
        let bystander = fk_exit_task_register(&coord, 900, 900, bystander_group);
        assert_ne!(leader, 0);
        assert_ne!(worker, 0);
        assert_ne!(bystander, 0);

        let new_group = fk_exit_group_register(&coord, 800);
        assert_ne!(new_group, 0);
        assert_ne!(new_group, old_group);
        assert_eq!(fk_exit_group_valid(&coord, 800, new_group), 1);
        assert_eq!(fk_exit_group_valid(&coord, 800, old_group), 0);
        assert_eq!(fk_exit_task_valid(&coord, 800, leader), 0);
        assert_eq!(fk_exit_task_valid(&coord, 801, worker), 0);
        assert_eq!(fk_exit_task_close(&coord, 800, leader), 0);
        assert_eq!(fk_exit_group_close(&coord, 800, old_group), -1);
        assert_eq!(fk_exit_task_valid(&coord, 900, bystander), 1);

        let new_leader = fk_exit_task_register(&coord, 800, 800, new_group);
        assert_ne!(new_leader, 0);
        assert_ne!(new_leader, leader);
        let state = coord.lock();
        assert_eq!(
            state.task_key(800),
            Some(TaskKey {
                tid: 800,
                epoch: new_leader
            })
        );
        assert!(state.is_live(TaskKey {
            tid: 800,
            epoch: new_leader
        }));
        assert_eq!(state.groups.get(&800).unwrap().members.len(), 1);
        assert!(state.groups.get(&800).unwrap().members.contains(&800));
        assert_eq!(state.groups.get(&900).unwrap().members.len(), 1);
        assert!(state.groups.get(&900).unwrap().members.contains(&900));
        drop(state);

        assert_eq!(fk_exit_group_close(&coord, 800, new_group), 1);
        assert_eq!(fk_exit_task_valid(&coord, 800, new_leader), 0);
        assert_eq!(fk_exit_task_valid(&coord, 900, bystander), 1);
        assert_eq!(fk_exit_group_close(&coord, 800, old_group), -1);
    }

    #[test]
    fn group_close_tracks_exact_membership_across_many_groups() {
        let coord = ExitCoordinator::default();
        let mut groups = Vec::new();
        for index in 0..64 {
            let tgid = 1000 + index * 10;
            let group = fk_exit_group_register(&coord, tgid);
            let first = fk_exit_task_register(&coord, tgid, tgid, group);
            let second = fk_exit_task_register(&coord, tgid + 1, tgid, group);
            assert_ne!(group, 0);
            assert_ne!(first, 0);
            assert_ne!(second, 0);
            groups.push((tgid, group, first, second));
        }

        let (closed_tgid, closed_group, closed_first, closed_second) = groups[17];
        assert_eq!(fk_exit_group_close(&coord, closed_tgid, closed_group), 2);
        assert_eq!(fk_exit_group_valid(&coord, closed_tgid, closed_group), 0);
        assert_eq!(fk_exit_task_valid(&coord, closed_tgid, closed_first), 0);
        assert_eq!(
            fk_exit_task_valid(&coord, closed_tgid + 1, closed_second),
            0
        );

        for (tgid, group, first, second) in groups {
            if tgid == closed_tgid {
                continue;
            }
            assert_eq!(fk_exit_group_valid(&coord, tgid, group), 1);
            assert_eq!(fk_exit_task_valid(&coord, tgid, first), 1);
            assert_eq!(fk_exit_task_valid(&coord, tgid + 1, second), 1);
            assert_eq!(fk_exit_group_close(&coord, tgid, group), 2);
        }
    }

    #[test]
    fn exhausted_ids_preserve_previous_group_and_members() {
        let coord = ExitCoordinator::default();
        let group = fk_exit_group_register(&coord, 1100);
        let task = fk_exit_task_register(&coord, 1101, 1100, group);
        assert_ne!(task, 0);
        coord.0.lock().unwrap().next_epoch = u64::MAX;

        assert_eq!(fk_exit_group_register(&coord, 1100), 0);
        assert_eq!(fk_exit_group_valid(&coord, 1100, group), 1);
        assert_eq!(fk_exit_task_valid(&coord, 1101, task), 1);
        assert_eq!(fk_exit_task_register(&coord, 1102, 1100, group), 0);
        assert_eq!(fk_exit_group_register(&coord, 1200), 0);
        assert_eq!(fk_exit_group_ensure(&coord, 1100), group);
        assert_eq!(fk_exit_group_ensure(&coord, 1200), 0);

        let state = coord.lock();
        assert_eq!(state.groups.get(&1100).unwrap().epoch, group);
        assert_eq!(state.groups.get(&1100).unwrap().members.len(), 1);
        assert!(state.groups.get(&1100).unwrap().members.contains(&1101));
        assert!(!state.tasks.contains_key(&1102));
        assert!(!state.groups.contains_key(&1200));
        drop(state);

        assert_eq!(fk_exit_group_close(&coord, 1100, group), 1);
    }

    #[test]
    fn concurrent_task_registration_admits_only_one_owner_for_tid() {
        let coord = ExitCoordinator::default();
        let group = fk_exit_group_register(&coord, 1300);
        let barrier = std::sync::Barrier::new(4);
        let coord_ref = &coord;
        let barrier_ref = &barrier;
        let epochs: Vec<u64> = std::thread::scope(|scope| {
            let handles: Vec<_> = (0..4)
                .map(|_| {
                    scope.spawn(move || {
                        barrier_ref.wait();
                        fk_exit_task_register(coord_ref, 1301, 1300, group)
                    })
                })
                .collect();
            handles
                .into_iter()
                .map(|handle| handle.join().unwrap())
                .collect()
        });
        let winners: Vec<u64> = epochs.into_iter().filter(|epoch| *epoch != 0).collect();
        assert_eq!(winners.len(), 1);
        let epoch = winners[0];
        assert_eq!(fk_exit_task_epoch(&coord, 1301), epoch);
        assert_eq!(fk_exit_task_valid(&coord, 1301, epoch), 1);

        let state = coord.lock();
        assert_eq!(state.task_key(1301), Some(TaskKey { tid: 1301, epoch }));
        assert!(state.is_live(TaskKey { tid: 1301, epoch }));
        assert_eq!(state.groups.get(&1300).unwrap().members.len(), 1);
        assert!(state.groups.get(&1300).unwrap().members.contains(&1301));
    }

    #[test]
    fn concurrent_close_removes_exactly_the_tasks_registered_before_it() {
        let coord = ExitCoordinator::default();
        let tgid = 2000;
        let group = fk_exit_group_register(&coord, tgid);
        let thread_count = 4;
        let barrier = std::sync::Barrier::new(thread_count + 1);
        let coord_ref = &coord;
        let barrier_ref = &barrier;
        let (registered, removed) = std::thread::scope(|scope| {
            let handles: Vec<_> = (0..thread_count)
                .map(|index| {
                    let tid = tgid + 1 + index as i32;
                    scope.spawn(move || {
                        barrier_ref.wait();
                        (tid, fk_exit_task_register(coord_ref, tid, tgid, group))
                    })
                })
                .collect();
            let close = scope.spawn(move || {
                barrier_ref.wait();
                fk_exit_group_close(coord_ref, tgid, group)
            });
            let mut registered: usize = 0;
            for handle in handles {
                let (_, epoch) = handle.join().unwrap();
                if epoch != 0 {
                    registered += 1;
                }
            }
            (registered, close.join().unwrap())
        });
        assert_eq!(removed, i32::try_from(registered).unwrap());
        assert_eq!(fk_exit_group_valid(&coord, tgid, group), 0);
        let state = coord.lock();
        assert!(!state.groups.contains_key(&tgid));
        for index in 0..thread_count {
            let tid = tgid + 1 + index as i32;
            assert!(!state.tasks.contains_key(&tid));
            assert_eq!(state.task_key(tid), None);
        }
    }

    #[test]
    fn owned_registration_exhaustion_does_not_retain_claim_or_ref_for_retry() {
        let coord = ExitCoordinator::default();
        let group = fk_exit_group_register(&coord, 1200);
        assert_ne!(group, 0);
        let process = Process::default();
        assert_eq!(fk_process_write(&process, 0, 1200), 0);
        let task = Arc::new(Task::new(&process, 1201));
        // SAFETY: `raw` is the original `Arc::into_raw` pointer and owns one
        // strong reference kept live until released exactly once below.
        let raw = Arc::into_raw(Arc::clone(&task));
        assert_eq!(Arc::strong_count(&task), 2);

        let resume = {
            let mut state = coord.lock();
            let resume = state.next_epoch;
            state.next_epoch = u64::MAX;
            resume
        };
        // SAFETY: `raw` comes from `Arc::into_raw` and its raw strong
        // reference stays live across the call; null/identity checks hold.
        assert_eq!(
            unsafe { fk_exit_task_register_owned(&coord, 1201, 1200, group, raw) },
            0
        );
        assert_eq!(Arc::strong_count(&task), 2);
        {
            let state = coord.lock();
            assert!(!state.tasks.contains_key(&1201));
            assert!(state.groups.get(&1200).unwrap().members.is_empty());
        }

        coord.0.lock().unwrap().next_epoch = resume;
        // SAFETY: `raw` still owns its raw strong reference for this retry.
        let epoch = unsafe { fk_exit_task_register_owned(&coord, 1201, 1200, group, raw) };
        assert_eq!(epoch, resume + 1);
        assert_eq!(Arc::strong_count(&task), 3);
        {
            let state = coord.lock();
            let slot = state.tasks.get(&1201).expect("owned task slot");
            assert_eq!(slot.epoch, epoch);
            assert!(slot
                .task
                .as_ref()
                .is_some_and(|owned| Arc::ptr_eq(owned, &task)));
            assert!(state.groups.get(&1200).unwrap().members.contains(&1201));
        }

        assert_eq!(fk_exit_task_close(&coord, 1201, epoch), 1);
        assert_eq!(Arc::strong_count(&task), 2);
        // SAFETY: releases the single raw strong reference from `Arc::into_raw`
        // exactly once after the last use of `raw`.
        drop(unsafe { Arc::from_raw(raw) });
        assert_eq!(Arc::strong_count(&task), 1);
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
