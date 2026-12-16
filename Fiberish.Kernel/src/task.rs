//! The runtime owns one SafeHandle per process/task. A task holds an Arc to
//! its process so late completions cannot observe a recycled process ID.
mod async_op;
use crate::lane_status::LaneStatus;
#[cfg(all(test, not(target_arch = "wasm32")))]
pub(crate) use async_op::{PHASE_CLAIMED, PHASE_NONE, PHASE_READY};
pub(crate) use async_op::{PHASE_PARKED, PHASE_PUBLISHED};
use std::sync::{
    atomic::{AtomicI32, AtomicU8, Ordering},
    Arc, Mutex, RwLock,
};

#[repr(C)]
#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub struct Ids {
    pub(crate) real: i32,
    pub(crate) effective: i32,
    saved: i32,
    pub(crate) fs: i32,
}

#[repr(C)]
#[derive(Default, Clone, Copy)]
pub struct Credentials {
    pub(crate) uid: Ids,
    pub(crate) gid: Ids,
    pub(crate) umask: i32,
}

#[derive(Default)]
struct ProcessState {
    limits: [Limit; 16],
    credentials: Credentials,
    tgid: i32,
    ppid: i32,
    pgid: i32,
    sid: i32,
    state: i32,
}

#[derive(Default)]
pub struct Process(Arc<RwLock<ProcessState>>);
impl Process {
    #[cfg(not(target_arch = "wasm32"))]
    pub(crate) fn credentials(&self) -> Credentials {
        self.0.read().unwrap().credentials
    }
}

#[derive(Default)]
struct Wait {
    sequence: i64,
    active: i64,
    reason: i32,
}

// Match LaneStatus::WAITING.
#[cfg(not(target_arch = "wasm32"))]
const TASK_STATUS_WAITING: i32 = 2;

const BINDING_FREE: u8 = 0;
const BINDING_BOUND: u8 = 1;
// Terminal for this allocation: an owned TaskSlot drop revokes the lifetime
// binding so a later registration or dispatch can never resurrect it.
const BINDING_REVOKED: u8 = 2;

pub struct Task {
    process: Process,
    tid: i32,
    pid: i32,
    pub(crate) status: LaneStatus,
    // A wake can reuse an existing token even while status is Waiting.
    // The queue retains this cell independently of the task handle.
    pub(crate) ready_slot: Arc<AtomicI32>,
    wait: Mutex<Wait>,
    async_op: Mutex<async_op::AsyncOperationState>,
    // One logical registration or scheduler binding lifetime marker for this
    // task allocation. FREE until bound, BOUND while an owned slot or
    // controlled dispatch holds it, REVOKED permanently when an owned slot
    // closes. Never reset to FREE once revoked.
    binding: AtomicU8,
}

// Non-null references at the ABI are borrowed only for the SafeHandle call.
// Only the owning handle invokes the matching drop, exactly once.
#[no_mangle]
pub extern "C" fn fk_process_new() -> *mut Process {
    Box::into_raw(Box::new(Process::default()))
}
#[no_mangle]
pub unsafe extern "C" fn fk_process_drop(ptr: *mut Process) {
    drop(Box::from_raw(ptr));
}
impl Task {
    pub(crate) fn new(process: &Process, tid: i32) -> Self {
        Self {
            process: Process(process.0.clone()),
            tid,
            pid: process.0.read().unwrap().tgid,
            status: LaneStatus::default(),
            ready_slot: Arc::new(AtomicI32::new(-1)),
            wait: Mutex::default(),
            async_op: Mutex::default(),
            binding: AtomicU8::new(BINDING_FREE),
        }
    }

    pub(crate) fn claim_dispatch_binding(&self) -> bool {
        self.binding
            .compare_exchange(
                BINDING_FREE,
                BINDING_BOUND,
                Ordering::AcqRel,
                Ordering::Acquire,
            )
            .is_ok()
    }

    // Only a failed bind, before assignment state is installed, releases the
    // marker. A revoked or already bound allocation is never released.
    pub(crate) fn rollback_dispatch_binding(&self) {
        let rolled = self.binding.compare_exchange(
            BINDING_BOUND,
            BINDING_FREE,
            Ordering::Release,
            Ordering::Relaxed,
        );
        debug_assert!(rolled.is_ok());
    }

    // Called once by an owned TaskSlot before releasing its Arc reference.
    // Native revocation takes the task async mutex first, matching the
    // coordinator -> async order used by local futex admission and claims.
    // Ready lease selection stays lock-free.
    pub(crate) fn revoke_dispatch_binding(&self) {
        #[cfg(not(target_arch = "wasm32"))]
        let _serialized = self.async_op.lock().unwrap();
        self.binding.store(BINDING_REVOKED, Ordering::Release);
    }

    // Final lock-free eligibility read: Acquire observation of a live binding.
    pub(crate) fn dispatch_binding_live(&self) -> bool {
        self.binding.load(Ordering::Acquire) == BINDING_BOUND
    }
}

#[cfg(not(target_arch = "wasm32"))]
impl Task {
    fn local_futex_eligible_locked(
        &self,
        state: &async_op::AsyncOperationState,
        operation: i64,
    ) -> bool {
        self.dispatch_binding_live()
            && self.ready_slot.load(Ordering::Acquire) < 0
            && self.status.0.load(Ordering::Acquire) == TASK_STATUS_WAITING
            && state.parked_for_claim(operation)
    }

    // Coordinator-validated admission of the exact parked operation.
    pub(crate) fn local_futex_admissible(&self, operation: i64) -> bool {
        let state = self.async_op.lock().unwrap();
        self.local_futex_eligible_locked(&state, operation)
    }

    // Revalidate under the task async mutex, then claim Waiting -> Running and
    // record Claimed only after that single CAS succeeds, leaving no failure
    // post-CAS.
    pub(crate) fn try_claim_local_futex(&self, operation: i64) -> bool {
        let mut state = self.async_op.lock().unwrap();
        if !self.local_futex_eligible_locked(&state, operation) {
            return false;
        }
        if !self.status.claim_waiting() {
            return false;
        }
        state.mark_claimed(operation);
        true
    }
}

// Each handle owns one Arc strong reference to the Task; the raw pointer
// points at the Task payload, so the ABI pointer and layout are unchanged.
#[no_mangle]
pub extern "C" fn fk_task_new(process: &Process, tid: i32) -> *mut Task {
    Arc::into_raw(Arc::new(Task::new(process, tid))).cast_mut()
}
/// # Safety
/// `ptr` must be a live pointer returned by `fk_task_new` (or an equivalent
/// `Arc::into_raw`) that owns one strong reference not yet released. After
/// this call the pointer is invalid for the caller; other Arc owners keep the
/// Task allocation live.
#[no_mangle]
pub unsafe extern "C" fn fk_task_drop(ptr: *mut Task) {
    // SAFETY: contract above; from_raw reclaims exactly the one strong
    // reference created by fk_task_new without requiring exclusive ownership.
    drop(unsafe { Arc::from_raw(ptr) });
}

#[no_mangle]
pub extern "C" fn fk_task_ready_slot(task: &Task) -> i32 {
    task.ready_slot.load(Ordering::Acquire)
}
// The queue owner serializes wake and dispatch. A detached token may
// have been replaced while the scheduler prepared another member of a
// cohort. Never claim a task already scheduled for a later turn.
#[no_mangle]
pub extern "C" fn fk_task_make_ready(task: &Task) -> i32 {
    i32::from(task.status.make_ready())
}

#[no_mangle]
pub extern "C" fn fk_task_claim_ready(task: &Task) -> i32 {
    i32::from(fk_task_ready_slot(task) < 0 && task.status.claim_ready())
}

#[no_mangle]
pub extern "C" fn fk_task_status(task: &Task) -> i32 {
    task.status.0.load(Ordering::Acquire)
}
#[no_mangle]
pub extern "C" fn fk_task_set_status(task: &Task, status: i32) {
    task.status.0.store(status, Ordering::Release)
}

// See NativeProcess.Field. Process and thread identities have separate
// lifetimes: PID is captured at thread creation, getpid reads current TGID.
#[no_mangle]
pub extern "C" fn fk_process_read(process: &Process, field: i32) -> i32 {
    let p = process.0.read().unwrap();
    match field {
        0 => p.tgid,
        1 => p.ppid,
        2 => p.pgid,
        3 => p.sid,
        4 => p.state,
        5 => p.credentials.uid.real,
        6 => p.credentials.uid.effective,
        7 => p.credentials.uid.saved,
        8 => p.credentials.uid.fs,
        9 => p.credentials.gid.real,
        10 => p.credentials.gid.effective,
        11 => p.credentials.gid.saved,
        12 => p.credentials.gid.fs,
        13 => p.credentials.umask,
        _ => 0,
    }
}
#[no_mangle]
pub extern "C" fn fk_process_write(process: &Process, field: i32, value: i32) -> i32 {
    let mut p = process.0.write().unwrap();
    let slot = match field {
        0 => &mut p.tgid,
        1 => &mut p.ppid,
        2 => &mut p.pgid,
        3 => &mut p.sid,
        4 => &mut p.state,
        5 => &mut p.credentials.uid.real,
        6 => &mut p.credentials.uid.effective,
        7 => &mut p.credentials.uid.saved,
        8 => &mut p.credentials.uid.fs,
        9 => &mut p.credentials.gid.real,
        10 => &mut p.credentials.gid.effective,
        11 => &mut p.credentials.gid.saved,
        12 => &mut p.credentials.gid.fs,
        13 => &mut p.credentials.umask,
        _ => return 0,
    };
    std::mem::replace(slot, value)
}
#[no_mangle]
pub extern "C" fn fk_task_identity(task: &Task, field: i32) -> i32 {
    match field {
        14 => task.tid,
        15 => task.pid,
        _ => fk_process_read(&task.process, field),
    }
}
#[no_mangle]
pub extern "C" fn fk_credentials_read(process: &Process, out: &mut Credentials) {
    *out = process.0.read().unwrap().credentials;
}
#[no_mangle]
pub extern "C" fn fk_credentials_commit(
    process: &Process,
    value: &Credentials,
    old: &mut Credentials,
) {
    *old = std::mem::replace(&mut process.0.write().unwrap().credentials, *value);
}

impl Ids {
    pub(crate) fn contains(&self, id: i32) -> bool {
        id == self.real || id == self.effective || id == self.saved
    }
    // The host validates Android delegation and applies capability transitions.
    // Plan on a copy, so an error cannot publish an incomplete credential.
    fn change(mut self, kind: i32, privileged: bool, [r, e, s]: [i32; 3]) -> Result<Self, i32> {
        const INVALID: i32 = -22;
        const DENIED: i32 = -1;
        match kind {
            0 => {
                if r < 0 {
                    return Err(INVALID);
                }
                if privileged {
                    self.real = r;
                    self.saved = r;
                } else if r != self.real && r != self.saved {
                    return Err(DENIED);
                }
                self.effective = r;
                self.fs = r;
            }
            1 => {
                if r < -1 || e < -1 {
                    return Err(INVALID);
                }
                if !privileged && ((r != -1 && !self.contains(r)) || (e != -1 && !self.contains(e)))
                {
                    return Err(DENIED);
                }
                let old = self.real;
                if r != -1 {
                    self.real = r;
                }
                if e != -1 {
                    self.effective = e;
                    self.fs = e;
                }
                if (r != -1 && r != old) || (e != -1 && e != old) {
                    self.saved = self.effective;
                }
            }
            2 => {
                for (index, id) in [r, e, s].into_iter().enumerate() {
                    if id == -1 {
                        continue;
                    }
                    if id < 0 {
                        return Err(INVALID);
                    }
                    if !privileged && !self.contains(id) {
                        return Err(DENIED);
                    }
                    match index {
                        0 => self.real = id,
                        1 => {
                            self.effective = id;
                            self.fs = id;
                        }
                        _ => self.saved = id,
                    }
                }
            }
            3 => {
                if r < 0 || !(privileged || self.contains(r) || r == self.fs) {
                    return Err(DENIED);
                }
                self.fs = r;
            }
            _ => return Err(INVALID),
        }
        Ok(self)
    }
}
#[no_mangle]
pub extern "C" fn fk_ids_change(
    ids: &mut Ids,
    kind: i32,
    privileged: i32,
    r: i32,
    e: i32,
    s: i32,
) -> i32 {
    match ids.change(kind, privileged != 0, [r, e, s]) {
        Ok(next) => {
            *ids = next;
            0
        }
        Err(errno) => errno,
    }
}

#[no_mangle]
pub extern "C" fn fk_wait_begin(t: &Task) -> i64 {
    let mut w = t.wait.lock().unwrap();
    w.sequence = w.sequence.wrapping_add(1);
    if w.sequence == 0 {
        w.sequence = 1;
    }
    w.active = w.sequence;
    w.reason = 0;
    w.active
}
#[no_mangle]
pub extern "C" fn fk_wait_active(t: &Task) -> i64 {
    t.wait.lock().unwrap().active
}
#[no_mangle]
pub extern "C" fn fk_wait_reason(t: &Task) -> i32 {
    t.wait.lock().unwrap().reason
}
#[no_mangle]
pub extern "C" fn fk_wait_set(t: &Task, id: i64, reason: i32, replace: i32) -> i32 {
    let mut w = t.wait.lock().unwrap();
    if id == 0 || w.active != id || (replace == 0 && w.reason != 0) {
        return 0;
    }
    w.reason = reason;
    1
}
#[no_mangle]
pub extern "C" fn fk_wait_complete(t: &Task, id: i64) -> i32 {
    let mut w = t.wait.lock().unwrap();
    if w.active != id {
        return 0;
    }
    w.active = 0;
    std::mem::take(&mut w.reason)
}
// Async syscall park/wake/consume/cancel handshake. Each call holds the
// per-task lock only for the state transition and returns before any host
// ValueTask, continuation, scheduler or registration code runs.
#[no_mangle]
pub extern "C" fn fk_task_async_park(task: &Task) -> i64 {
    task.async_op.lock().unwrap().park()
}
#[no_mangle]
pub extern "C" fn fk_task_async_wake(task: &Task, id: i64) -> i32 {
    i32::from(task.async_op.lock().unwrap().wake(id))
}
#[no_mangle]
pub extern "C" fn fk_task_async_claim(task: &Task, id: i64) -> i32 {
    i32::from(task.async_op.lock().unwrap().claim(id))
}
#[no_mangle]
pub extern "C" fn fk_task_async_publish(task: &Task, id: i64, result: i64) -> i32 {
    i32::from(task.async_op.lock().unwrap().publish(id, result))
}
#[no_mangle]
pub extern "C" fn fk_task_async_take(task: &Task, id: i64, out_result: &mut i64) -> i32 {
    i32::from(task.async_op.lock().unwrap().take(id, out_result))
}
#[no_mangle]
pub extern "C" fn fk_task_async_cancel(task: &Task, id: i64) -> i32 {
    i32::from(task.async_op.lock().unwrap().cancel(id))
}
#[no_mangle]
pub extern "C" fn fk_task_async_retire(task: &Task) -> i64 {
    task.async_op.lock().unwrap().retire()
}
#[no_mangle]
pub extern "C" fn fk_task_async_phase(task: &Task, id: i64) -> i32 {
    task.async_op.lock().unwrap().phase(id)
}
#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct Limit {
    soft: u64,
    hard: u64,
}

#[no_mangle]
pub extern "C" fn fk_limits_write(process: &Process, resource: i32, limit: &Limit) -> i32 {
    if limit.soft > limit.hard {
        return 0;
    }
    if let Some(slot) = process.0.write().unwrap().limits.get_mut(resource as usize) {
        *slot = *limit;
        return 1;
    }
    0
}
#[no_mangle]
pub extern "C" fn fk_limits_read(process: &Process, resource: i32, out: &mut Limit) -> i32 {
    let state = process.0.read().unwrap();
    if let Some(slot) = state.limits.get(resource as usize) {
        *out = *slot;
        return 1;
    }
    *out = Limit::default();
    0
}
#[no_mangle]
pub extern "C" fn fk_limits_replace(process: &Process, limits: &[Limit; 16]) {
    process.0.write().unwrap().limits = *limits;
}
#[no_mangle]
pub extern "C" fn fk_limits_copy(dst: &Process, src: &Process) {
    let snapshot = src.0.read().unwrap().limits;
    fk_limits_replace(dst, &snapshot);
}

// Called only after the owner/worker policy and seccomp checks on the host.
#[no_mangle]
pub extern "C" fn fk_identity_aarch64(task: &Task, nr: u32) -> i32 {
    if nr == 178 {
        return task.tid;
    }
    let p = task.process.0.read().unwrap();
    match nr {
        172 => p.tgid,
        173 => p.ppid,
        174 => p.credentials.uid.real,
        175 => p.credentials.uid.effective,
        176 => p.credentials.gid.real,
        177 => p.credentials.gid.effective,
        _ => -38,
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn credentials_are_transactional() {
        let mut ids = Ids {
            real: 7,
            effective: 8,
            saved: 9,
            fs: 10,
        };
        let old = ids;
        assert_eq!(fk_ids_change(&mut ids, 2, 0, 8, 11, -1), -1);
        assert_eq!(ids, old);
        assert_eq!(fk_ids_change(&mut ids, 1, 0, 8, 7, -1), 0);
        assert_eq!(
            ids,
            Ids {
                real: 8,
                effective: 7,
                saved: 7,
                fs: 7
            }
        );
    }
    #[test]
    fn owner_claim_requires_dequeue_and_cannot_revive_retired_tasks() {
        use crate::scheduler::{fk_ready_pop, fk_ready_push, ReadyQueue};
        let task = unsafe { Arc::from_raw(fk_task_new(&Process::default(), 9)) };
        let mut queue = ReadyQueue::default();
        assert_eq!(fk_ready_push(&mut queue, &task), 0);
        assert_eq!(fk_task_claim_ready(&task), 0);
        assert_eq!(fk_ready_pop(&mut queue), 0);
        std::thread::scope(|scope| {
            let claims: Vec<_> = (0..8)
                .map(|_| scope.spawn(|| fk_task_claim_ready(&task)))
                .collect();
            assert_eq!(
                claims.into_iter().map(|c| c.join().unwrap()).sum::<i32>(),
                1
            );
        });
        assert!(task.status.park());
        assert_eq!(fk_task_claim_ready(&task), 0);
        assert_eq!(fk_task_make_ready(&task), 1);
        assert_eq!(fk_task_claim_ready(&task), 1);
        assert_eq!(fk_task_make_ready(&task), 1);
        for status in [3, 4] {
            fk_task_set_status(&task, status);
            assert_eq!(fk_task_make_ready(&task), 0);
            assert_eq!(fk_task_claim_ready(&task), 0);
            assert_eq!(fk_task_status(&task), status);
        }
    }

    #[test]
    fn late_wake_cannot_win_next_wait() {
        let process = Process::default();
        fk_process_write(&process, 0, 11);
        let task = unsafe { Arc::from_raw(fk_task_new(&process, 12)) };
        drop(process);
        assert_eq!(fk_task_identity(&task, 0), 11);
        let id = fk_wait_begin(&task);
        std::thread::scope(|scope| {
            let task = &task;
            let handles: Vec<_> = (1..=8)
                .map(|r| scope.spawn(move || fk_wait_set(task, id, r, 0)))
                .collect();
            assert_eq!(
                handles.into_iter().map(|h| h.join().unwrap()).sum::<i32>(),
                1
            );
        });
        assert_ne!(fk_wait_complete(&task, id), 0);
        let next = fk_wait_begin(&task);
        assert_eq!(fk_wait_set(&task, id, 2, 0), 0);
        assert_eq!(fk_wait_set(&task, next, 3, 0), 1);
    }

    #[test]
    fn task_constructor_matches_ffi_and_shares_existing_process_arc() {
        use crate::scheduler::{fk_ready_pop, fk_ready_push, ReadyQueue};
        use std::sync::atomic::Ordering;

        let process = Process::default();
        assert_eq!(fk_process_write(&process, 0, 55), 0);
        let direct = Arc::new(Task::new(&process, 12));
        let ffi = unsafe { Arc::from_raw(fk_task_new(&process, 12)) };

        assert!(Arc::ptr_eq(&process.0, &direct.process.0));
        assert!(Arc::ptr_eq(&process.0, &ffi.process.0));
        assert_eq!(fk_task_identity(&direct, 14), 12);
        assert_eq!(fk_task_identity(&direct, 15), 55);
        assert_eq!(fk_task_identity(&ffi, 14), 12);
        assert_eq!(fk_task_identity(&ffi, 15), 55);
        assert!(!Arc::ptr_eq(&direct.status.0, &ffi.status.0));
        assert!(!Arc::ptr_eq(&direct.ready_slot, &ffi.ready_slot));

        let status = direct.status.clone();
        let ready_slot = direct.ready_slot.clone();
        let mut queue = ReadyQueue::default();
        assert_eq!(fk_ready_push(&mut queue, &direct), 0);
        assert_eq!(ready_slot.load(Ordering::Acquire), 0);
        assert_eq!(fk_ready_pop(&mut queue), 0);
        assert_eq!(ready_slot.load(Ordering::Acquire), -1);
        assert_eq!(fk_task_claim_ready(&direct), 1);
        assert!(status.is_running());
        assert_eq!(fk_task_status(&direct), 1);

        fk_process_write(&process, 0, 77);
        drop(process);
        assert_eq!(fk_task_identity(&direct, 0), 77);
        assert_eq!(fk_task_identity(&ffi, 0), 77);
        assert_eq!(fk_task_identity(&direct, 15), 55);
        assert_eq!(fk_task_identity(&ffi, 15), 55);
    }

    #[test]
    fn old_retained_task_does_not_alias_reused_tid() {
        let process = Process::default();
        fk_process_write(&process, 0, 100);
        let old = Arc::new(Task::new(&process, 7));
        let old_wait = fk_wait_begin(&old);
        assert_eq!(fk_wait_set(&old, old_wait, 3, 0), 1);
        let old_async = fk_task_async_park(&old);
        assert_ne!(old_async, 0);
        assert_eq!(fk_task_claim_ready(&old), 1);

        let replacement = Arc::new(Task::new(&process, 7));
        assert!(Arc::ptr_eq(&old.process.0, &replacement.process.0));
        assert!(!Arc::ptr_eq(&old.status.0, &replacement.status.0));
        assert!(!Arc::ptr_eq(&old.ready_slot, &replacement.ready_slot));
        assert_eq!(fk_task_identity(&old, 14), 7);
        assert_eq!(fk_task_identity(&replacement, 14), 7);
        assert_eq!(fk_task_identity(&old, 15), 100);
        assert_eq!(fk_task_identity(&replacement, 15), 100);
        assert_eq!(fk_wait_active(&replacement), 0);
        assert_eq!(fk_wait_reason(&old), 3);
        assert!(old.status.is_running());
        assert_eq!(fk_task_status(&replacement), 0);
        assert_eq!(fk_task_claim_ready(&replacement), 1);

        let replacement_wait = fk_wait_begin(&replacement);
        assert_eq!(fk_wait_set(&replacement, replacement_wait, 4, 0), 1);
        assert_eq!(fk_wait_reason(&old), 3);
        let replacement_async = fk_task_async_park(&replacement);
        assert_ne!(replacement_async, 0);
        assert_ne!(replacement_async, old_async);
        assert_eq!(fk_task_async_wake(&replacement, old_async), 0);
        assert_ne!(fk_task_async_phase(&old, old_async), 0);

        fk_process_write(&process, 0, 101);
        assert_eq!(fk_task_identity(&old, 0), 101);
        assert_eq!(fk_task_identity(&replacement, 0), 101);
        assert_eq!(fk_wait_complete(&old, old_wait), 3);
        assert_eq!(fk_wait_complete(&replacement, replacement_wait), 4);

        drop(replacement);
        assert_eq!(fk_wait_active(&old), 0);
        let mut result = i64::MIN;
        assert_eq!(fk_task_async_wake(&old, old_async), 1);
        assert_eq!(fk_task_async_claim(&old, old_async), 1);
        assert_eq!(fk_task_async_publish(&old, old_async, 44), 1);
        assert_eq!(fk_task_async_take(&old, old_async, &mut result), 1);
        assert_eq!(result, 44);
    }

    #[test]
    fn dropping_task_handle_keeps_shared_membership_and_waiting_state() {
        use crate::scheduler::{fk_ready_pop, fk_ready_push, ReadyQueue};
        use std::sync::atomic::Ordering;

        let process = Process::default();
        let task = Arc::new(Task::new(&process, 21));
        let watcher = Arc::clone(&task);
        let wait_id = fk_task_async_park(&task);
        assert_ne!(wait_id, 0);
        let mut queue = ReadyQueue::default();
        assert_eq!(fk_ready_push(&mut queue, &task), 0);
        let membership = task.ready_slot.clone();
        let status = task.status.clone();
        assert_eq!(membership.load(Ordering::Acquire), 0);

        drop(task);
        assert_eq!(membership.load(Ordering::Acquire), 0);
        assert_eq!(fk_ready_pop(&mut queue), 0);
        assert_eq!(membership.load(Ordering::Acquire), -1);

        assert_ne!(fk_task_async_phase(&watcher, wait_id), 0);
        assert_eq!(fk_task_async_wake(&watcher, wait_id), 1);
        assert_eq!(fk_task_async_claim(&watcher, wait_id), 1);
        assert_eq!(fk_task_async_publish(&watcher, wait_id, 9), 1);
        let mut result = 0;
        assert_eq!(fk_task_async_take(&watcher, wait_id, &mut result), 1);
        assert_eq!(result, 9);
        assert!(!status.is_running());
        assert_eq!(fk_task_status(&watcher), 0);
    }
}
