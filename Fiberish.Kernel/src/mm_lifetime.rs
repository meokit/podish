//! Guest-execution epochs and deferred backing-page retirement shared by Native
//! and Browser.
//!
//! A guest execution slice owns a scoped reader guard. The guard only records a
//! monotonically increasing identifier; it never locks a CPU, holds a lock over
//! execution or waits for another worker. Retired backing is released only
//! after every guard that could still hold a translation has left and the
//! address space's published invalidation sequence has been acknowledged.
use std::collections::{BTreeMap, BTreeSet, VecDeque};
use std::sync::{Arc, Mutex};

#[derive(Default, Clone, Copy)]
struct SpaceInvalidation {
    acknowledged: u64,
}

struct Retirement {
    token: u64,
    /// Guards with identifiers below this epoch may still hold an old
    /// translation or translated block that references the retired page.
    safe_epoch: u64,
    space: u64,
    required_sequence: u64,
}

#[derive(Default)]
struct LifetimeState {
    next_guard: u64,
    active_guards: BTreeMap<u64, ()>,
    pending: VecDeque<Retirement>,
    pending_tokens: BTreeSet<u64>,
    spaces: BTreeMap<u64, SpaceInvalidation>,
    forgotten_spaces: BTreeSet<u64>,
    retired: u64,
    released: u64,
    active_peak: u64,
    closing: bool,
    #[cfg(test)]
    full_pending_scans: u64,
}

impl LifetimeState {
    fn guard_safe(&self, safe_epoch: u64) -> bool {
        // Guard IDs are allocated monotonically. A guard is older than the
        // retirement exactly when its ID is below safe_epoch.
        self.active_guards.range(..safe_epoch).next().is_none()
    }

    fn acknowledged(&self, space: u64) -> u64 {
        self.spaces
            .get(&space)
            .map_or(0, |state| state.acknowledged)
    }

    fn ready(&self, entry: &Retirement) -> bool {
        self.guard_safe(entry.safe_epoch)
            && (entry.space == 0
                || entry.required_sequence == 0
                || self.acknowledged(entry.space) >= entry.required_sequence)
    }

    fn cleanup_forgotten_spaces(&mut self) {
        if self.forgotten_spaces.is_empty() {
            return;
        }
        let Self {
            pending,
            spaces,
            forgotten_spaces,
            ..
        } = self;
        forgotten_spaces.retain(|space| {
            let still_required = pending
                .iter()
                .any(|entry| entry.space == *space && entry.required_sequence != 0);
            if still_required {
                true
            } else {
                spaces.remove(space);
                false
            }
        });
    }
}

pub struct MemoryLifetime {
    state: Mutex<LifetimeState>,
}

impl Default for MemoryLifetime {
    fn default() -> Self {
        Self {
            state: Mutex::new(LifetimeState {
                next_guard: 1,
                ..LifetimeState::default()
            }),
        }
    }
}

impl MemoryLifetime {
    fn retire_status(&self, token: u64, space: u64, required_sequence: u64) -> i32 {
        if token == 0 {
            return 0;
        }
        let mut state = self.state.lock().unwrap();
        if state.closing || !state.pending_tokens.insert(token) {
            return 0;
        }
        let entry = Retirement {
            token,
            safe_epoch: state.next_guard,
            space,
            required_sequence,
        };
        let ready_at_insert = state.ready(&entry);
        state.pending.push_back(entry);
        state.retired += 1;
        if ready_at_insert {
            2
        } else {
            1
        }
    }

    fn enter_guard(&self) -> u64 {
        let mut state = self.state.lock().unwrap();
        if state.closing {
            return 0;
        }
        let guard = state.next_guard;
        let Some(next) = guard.checked_add(1) else {
            return 0;
        };
        if guard == 0 || state.active_guards.insert(guard, ()).is_some() {
            return 0;
        }
        state.next_guard = next;
        state.active_peak = state.active_peak.max(state.active_guards.len() as u64);
        guard
    }

    fn leave_guard(&self, guard: u64) -> bool {
        if guard == 0 {
            return false;
        }
        let mut state = self.state.lock().unwrap();
        state.active_guards.remove(&guard).is_some()
    }

    pub(crate) fn try_enter(&self) -> Option<ExecutionGuard<'_>> {
        let guard = self.enter_guard();
        if guard == 0 {
            None
        } else {
            Some(ExecutionGuard {
                lifetime: self,
                guard,
            })
        }
    }
}

pub(crate) struct ExecutionGuard<'a> {
    lifetime: &'a MemoryLifetime,
    guard: u64,
}

impl Drop for ExecutionGuard<'_> {
    fn drop(&mut self) {
        let released = self.lifetime.leave_guard(self.guard);
        debug_assert!(released);
    }
}

#[no_mangle]
pub extern "C" fn fk_mm_lifetime_new() -> *mut MemoryLifetime {
    Arc::into_raw(Arc::new(MemoryLifetime::default())).cast_mut()
}

/// # Safety
/// `lifetime` must be null or a live pointer returned by `fk_mm_lifetime_new`
/// (or an equivalent `Arc::into_raw`) that owns one strong reference not yet
/// released. After this call the pointer is invalid for the caller; other Arc
/// owners keep the lifetime live.
#[no_mangle]
pub unsafe extern "C" fn fk_mm_lifetime_drop(lifetime: *mut MemoryLifetime) {
    if !lifetime.is_null() {
        // SAFETY: contract above; from_raw reclaims exactly the handle's one
        // strong reference. Other Arc owners remain valid.
        drop(unsafe { Arc::from_raw(lifetime) });
    }
}

/// Enter a scoped guest execution reader. Returns a nonzero guard token, or
/// zero if the identifier space is exhausted.
/// # Safety
/// The pointer must be live for the duration of the call.
#[no_mangle]
pub unsafe extern "C" fn fk_mm_lifetime_enter(lifetime: *const MemoryLifetime) -> u64 {
    unsafe { &*lifetime }.enter_guard()
}

/// Returns 1 for a live guard, 0 for an unknown or already released token.
/// # Safety
/// The pointer must be live for the duration of the call.
#[no_mangle]
pub unsafe extern "C" fn fk_mm_lifetime_leave(lifetime: *const MemoryLifetime, guard: u64) -> i32 {
    i32::from(unsafe { &*lifetime }.leave_guard(guard))
}

/// Queue one backing resource for release. The caller owns the opaque token
/// and must release exactly the resources returned by `try_take`. A nonzero
/// (space, required_sequence) requirement still gates reuse when no reader is
/// active; only an already acknowledged sequence is immediately eligible.
/// # Safety
/// The pointer must be live for the duration of the call.
#[no_mangle]
pub unsafe extern "C" fn fk_mm_lifetime_retire(
    lifetime: *const MemoryLifetime,
    token: u64,
    space: u64,
    required_sequence: u64,
) -> i32 {
    let status = unsafe { &*lifetime }.retire_status(token, space, required_sequence);
    i32::from(status != 0)
}

/// Queue one backing resource for release and report whether it is immediately
/// eligible. Returns 0 when rejected (zero token, duplicate token, or a closed
/// lifetime), 1 when queued but blocked at insert by an active guard or an
/// unmet acknowledgement, and 2 when queued and immediately eligible at insert.
/// Status 2 is only a hint to call `fk_mm_lifetime_try_take`: the entry is
/// always enqueued with the same accounting and `try_take` revalidates the
/// guard epoch and the latest publication before releasing anything.
/// # Safety
/// The pointer must be live for the duration of the call.
#[no_mangle]
pub unsafe extern "C" fn fk_mm_lifetime_retire_status(
    lifetime: *const MemoryLifetime,
    token: u64,
    space: u64,
    required_sequence: u64,
) -> i32 {
    unsafe { &*lifetime }.retire_status(token, space, required_sequence)
}

/// Try to release a backing resource without allocating a deferred entry.
/// Returns 1 only when no guard is active and the required invalidation has
/// already been acknowledged. The caller releases its backing outside Rust.
/// # Safety
/// The pointer must be live for the duration of the call.
#[no_mangle]
pub unsafe extern "C" fn fk_mm_lifetime_try_immediate(
    lifetime: *const MemoryLifetime,
    space: u64,
    required_sequence: u64,
) -> i32 {
    let mut state = unsafe { &*lifetime }.state.lock().unwrap();
    if state.closing || !state.active_guards.is_empty() {
        return 0;
    }
    if space != 0 && required_sequence != 0 && state.acknowledged(space) < required_sequence {
        return 0;
    }
    state.retired += 1;
    state.released += 1;
    1
}

/// Drop the per-address-space acknowledgement record after the process exits.
/// If a retirement still needs that acknowledgement, retain it until the last
/// such pending token is drained.
/// # Safety
/// The pointer must be live for the duration of the call.
#[no_mangle]
pub unsafe extern "C" fn fk_mm_lifetime_forget_space(lifetime: *const MemoryLifetime, space: u64) {
    if space == 0 {
        return;
    }
    let mut state = unsafe { &*lifetime }.state.lock().unwrap();
    let still_required = state
        .pending
        .iter()
        .any(|entry| entry.space == space && entry.required_sequence != 0);
    if still_required {
        state.forgotten_spaces.insert(space);
    } else {
        state.spaces.remove(&space);
        state.forgotten_spaces.remove(&space);
    }
}

/// Stop accepting new reader guards once all current guards have left.
/// Returns 1 when the lifetime is closed; 0 when active guards remain.
/// # Safety
/// The pointer must be live for the duration of the call.
#[no_mangle]
pub unsafe extern "C" fn fk_mm_lifetime_close(lifetime: *const MemoryLifetime) -> i32 {
    let mut state = unsafe { &*lifetime }.state.lock().unwrap();
    if !state.active_guards.is_empty() {
        return 0;
    }
    state.closing = true;
    1
}

/// Record a newly published translation invalidation for an address space.
/// Pending backing retirements in that address space conservatively require
/// the latest published sequence before they may be released.
/// # Safety
/// The pointer must be live for the duration of the call.
#[no_mangle]
pub unsafe extern "C" fn fk_mm_lifetime_publish(
    lifetime: *const MemoryLifetime,
    space: u64,
    sequence: u64,
) {
    if space == 0 || sequence == 0 {
        return;
    }
    let mut state = unsafe { &*lifetime }.state.lock().unwrap();
    for entry in state.pending.iter_mut() {
        if entry.space == space && entry.required_sequence < sequence {
            entry.required_sequence = sequence;
        }
    }
}

/// Advance the acknowledged invalidation sequence for an address space.
/// Sequence acknowledgements are monotonic.
/// # Safety
/// The pointer must be live for the duration of the call.
#[no_mangle]
pub unsafe extern "C" fn fk_mm_lifetime_ack(
    lifetime: *const MemoryLifetime,
    space: u64,
    sequence: u64,
) {
    if space == 0 {
        return;
    }
    let mut state = unsafe { &*lifetime }.state.lock().unwrap();
    let entry = state.spaces.entry(space).or_default();
    if sequence > entry.acknowledged {
        entry.acknowledged = sequence;
    }
}

/// Remove and return tokens whose reader guards have left and whose required
/// invalidation was acknowledged. Never blocks. If the output is null or too
/// small, returns the number of ready tokens without removing any.
/// # Safety
/// The pointer must be live and `output` must have room for `capacity` u64
/// values when nonzero.
#[no_mangle]
pub unsafe extern "C" fn fk_mm_lifetime_try_take(
    lifetime: *const MemoryLifetime,
    output: *mut u64,
    capacity: usize,
) -> usize {
    let mut state = unsafe { &*lifetime }.state.lock().unwrap();
    if let Some(front) = state.pending.front() {
        // Retirement safe epochs are monotonic in FIFO order. If the oldest
        // entry is still blocked by an active guard, every later entry is
        // blocked by that same guard: return without scanning the queue.
        if !state.guard_safe(front.safe_epoch) {
            return 0;
        }
    }
    #[cfg(test)]
    {
        state.full_pending_scans += 1;
    }
    let ready = state
        .pending
        .iter()
        .filter(|entry| state.ready(entry))
        .count();
    if output.is_null() || ready > capacity {
        return ready;
    }
    if ready == 0 {
        return 0;
    }
    let mut taken = Vec::with_capacity(ready);
    let mut kept = VecDeque::with_capacity(state.pending.len() - ready);
    while let Some(entry) = state.pending.pop_front() {
        if state.ready(&entry) {
            state.pending_tokens.remove(&entry.token);
            taken.push(entry.token);
        } else {
            kept.push_back(entry);
        }
    }
    state.pending = kept;
    state.released += taken.len() as u64;
    state.cleanup_forgotten_spaces();
    drop(state);
    for (index, token) in taken.iter().enumerate() {
        unsafe { *output.add(index) = *token };
    }
    taken.len()
}

#[no_mangle]
pub extern "C" fn fk_mm_lifetime_ready(lifetime: &MemoryLifetime) -> usize {
    let state = lifetime.state.lock().unwrap();
    if state
        .pending
        .front()
        .is_some_and(|front| !state.guard_safe(front.safe_epoch))
    {
        return 0;
    }
    #[cfg(test)]
    let state = {
        let mut state = state;
        state.full_pending_scans += 1;
        state
    };
    state
        .pending
        .iter()
        .filter(|entry| state.ready(entry))
        .count()
}

#[no_mangle]
pub extern "C" fn fk_mm_lifetime_spaces(lifetime: &MemoryLifetime) -> usize {
    lifetime.state.lock().unwrap().spaces.len()
}

#[no_mangle]
pub extern "C" fn fk_mm_lifetime_pending(lifetime: &MemoryLifetime) -> usize {
    lifetime.state.lock().unwrap().pending.len()
}

#[no_mangle]
pub extern "C" fn fk_mm_lifetime_active(lifetime: &MemoryLifetime) -> u64 {
    lifetime.state.lock().unwrap().active_guards.len() as u64
}

#[no_mangle]
pub extern "C" fn fk_mm_lifetime_retired(lifetime: &MemoryLifetime) -> u64 {
    lifetime.state.lock().unwrap().retired
}

#[no_mangle]
pub extern "C" fn fk_mm_lifetime_released(lifetime: &MemoryLifetime) -> u64 {
    lifetime.state.lock().unwrap().released
}

#[cfg(test)]
mod tests {
    use super::*;

    fn new() -> *mut MemoryLifetime {
        fk_mm_lifetime_new()
    }

    unsafe fn take(lifetime: *const MemoryLifetime) -> Vec<u64> {
        let count = fk_mm_lifetime_try_take(lifetime, std::ptr::null_mut(), 0);
        if count == 0 {
            return Vec::new();
        }
        let mut output = vec![0u64; count];
        let written = fk_mm_lifetime_try_take(lifetime, output.as_mut_ptr(), output.len());
        assert_eq!(written, count);
        output
    }

    #[test]
    fn oldest_guard_blocks_retirement_but_new_guard_does_not() {
        unsafe {
            let lifetime = new();
            let first = fk_mm_lifetime_enter(lifetime);
            assert_ne!(first, 0);
            assert_eq!(fk_mm_lifetime_retire(lifetime, 11, 0, 0), 1);
            assert_eq!(fk_mm_lifetime_retire(lifetime, 0, 0, 0), 0);
            assert_eq!(fk_mm_lifetime_retire(lifetime, 11, 0, 0), 0);
            assert!(take(lifetime).is_empty());

            let second = fk_mm_lifetime_enter(lifetime);
            assert!(second > first);
            assert_eq!(fk_mm_lifetime_leave(lifetime, second), 1);
            assert_eq!(fk_mm_lifetime_leave(lifetime, second), 0);
            assert!(take(lifetime).is_empty());
            assert_eq!(fk_mm_lifetime_leave(lifetime, first), 1);
            assert_eq!(take(lifetime), vec![11]);
            assert_eq!(fk_mm_lifetime_released(&*lifetime), 1);
            assert!(take(lifetime).is_empty());
            fk_mm_lifetime_drop(lifetime);
        }
    }

    #[test]
    fn invalidation_acknowledgment_gates_retirement_after_guard_exit() {
        unsafe {
            let lifetime = new();
            let guard = fk_mm_lifetime_enter(lifetime);
            assert_eq!(fk_mm_lifetime_retire(lifetime, 21, 7, 3), 1);
            // A later publication in the same address space raises the
            // requirement for an already queued retirement.
            fk_mm_lifetime_publish(lifetime, 7, 5);
            assert_eq!(fk_mm_lifetime_leave(lifetime, guard), 1);
            assert!(take(lifetime).is_empty());

            fk_mm_lifetime_ack(lifetime, 7, 4);
            assert!(take(lifetime).is_empty());
            // Stale lower acknowledgements never lower the requirement.
            fk_mm_lifetime_ack(lifetime, 7, 1);
            assert!(take(lifetime).is_empty());
            fk_mm_lifetime_ack(lifetime, 7, 5);
            assert_eq!(take(lifetime), vec![21]);
            assert_eq!(fk_mm_lifetime_pending(&*lifetime), 0);
            assert_eq!(fk_mm_lifetime_ready(&*lifetime), 0);
            assert_eq!(fk_mm_lifetime_retired(&*lifetime), 1);
            fk_mm_lifetime_drop(lifetime);
        }
    }

    #[test]
    fn take_reports_capacity_without_mutating_ready_entries() {
        unsafe {
            let lifetime = new();
            let guard = fk_mm_lifetime_enter(lifetime);
            assert_eq!(fk_mm_lifetime_retire(lifetime, 31, 0, 0), 1);
            assert_eq!(fk_mm_lifetime_retire(lifetime, 32, 0, 0), 1);
            assert_eq!(fk_mm_lifetime_leave(lifetime, guard), 1);
            let mut output = [0u64; 1];
            assert_eq!(fk_mm_lifetime_try_take(lifetime, output.as_mut_ptr(), 1), 2);
            assert_eq!(fk_mm_lifetime_pending(&*lifetime), 2);
            let mut both = [0u64; 2];
            assert_eq!(fk_mm_lifetime_try_take(lifetime, both.as_mut_ptr(), 2), 2);
            both.sort_unstable();
            assert_eq!(both, [31, 32]);
            assert_eq!(fk_mm_lifetime_pending(&*lifetime), 0);
            fk_mm_lifetime_drop(lifetime);
        }
    }

    #[test]
    fn forget_space_reclaims_ack_map_after_pending_tokens_drain() {
        unsafe {
            let lifetime = new();
            fk_mm_lifetime_ack(lifetime, 9, 1);
            assert_eq!((&*lifetime).state.lock().unwrap().spaces.len(), 1);
            fk_mm_lifetime_forget_space(lifetime, 9);
            assert_eq!((&*lifetime).state.lock().unwrap().spaces.len(), 0);

            let guard = fk_mm_lifetime_enter(lifetime);
            assert_eq!(fk_mm_lifetime_retire(lifetime, 11, 9, 5), 1);
            fk_mm_lifetime_ack(lifetime, 9, 2);
            assert_eq!((&*lifetime).state.lock().unwrap().spaces.len(), 1);
            fk_mm_lifetime_forget_space(lifetime, 9);
            assert_eq!((&*lifetime).state.lock().unwrap().spaces.len(), 1);
            assert_eq!(fk_mm_lifetime_leave(lifetime, guard), 1);
            assert!(take(lifetime).is_empty());
            assert_eq!((&*lifetime).state.lock().unwrap().spaces.len(), 1);
            fk_mm_lifetime_ack(lifetime, 9, 5);
            assert_eq!(take(lifetime), vec![11]);
            assert_eq!((&*lifetime).state.lock().unwrap().spaces.len(), 0);
            fk_mm_lifetime_drop(lifetime);
        }
    }

    #[test]
    fn large_held_guard_batch_keeps_front_blocked_and_dedup_bounded() {
        unsafe {
            let lifetime = new();
            let guard = fk_mm_lifetime_enter(lifetime);
            const COUNT: u64 = 4096;
            for token in 1..=COUNT {
                assert_eq!(fk_mm_lifetime_retire(lifetime, token, 7, 3), 1);
                assert_eq!(
                    fk_mm_lifetime_try_take(lifetime, std::ptr::null_mut(), 0),
                    0
                );
            }
            assert_eq!(fk_mm_lifetime_pending(&*lifetime), COUNT as usize);
            assert_eq!(fk_mm_lifetime_ready(&*lifetime), 0);
            assert_eq!(
                fk_mm_lifetime_try_take(lifetime, std::ptr::null_mut(), 0),
                0
            );
            // While the oldest guard is held, duplicate checks and drain probes
            // must not scan the pending queue.
            assert_eq!((&*lifetime).state.lock().unwrap().full_pending_scans, 0);
            // Duplicate detection remains exact without scanning the queue.
            assert_eq!(fk_mm_lifetime_retire(lifetime, COUNT / 2, 7, 3), 0);
            assert_eq!((&*lifetime).state.lock().unwrap().full_pending_scans, 0);
            assert_eq!(fk_mm_lifetime_pending(&*lifetime), COUNT as usize);

            // Even after the guard leaves, the unacknowledged space blocks the
            // whole FIFO batch and capacity probing must not consume entries.
            assert_eq!(fk_mm_lifetime_leave(lifetime, guard), 1);
            assert_eq!(fk_mm_lifetime_ready(&*lifetime), 0);
            assert_eq!(
                fk_mm_lifetime_try_take(lifetime, std::ptr::null_mut(), 0),
                0
            );

            fk_mm_lifetime_ack(lifetime, 7, 3);
            let mut small = [0u64; 16];
            assert_eq!(
                fk_mm_lifetime_try_take(lifetime, small.as_mut_ptr(), small.len()),
                COUNT as usize
            );
            assert_eq!(fk_mm_lifetime_pending(&*lifetime), COUNT as usize);
            let mut output = vec![0u64; COUNT as usize];
            assert_eq!(
                fk_mm_lifetime_try_take(lifetime, output.as_mut_ptr(), output.len()),
                COUNT as usize
            );
            assert_eq!(output, (1..=COUNT).collect::<Vec<_>>());
            assert_eq!(fk_mm_lifetime_pending(&*lifetime), 0);
            // Tokens are reusable once drained; nothing remains in duplicate set.
            assert_eq!(fk_mm_lifetime_retire(lifetime, 1, 0, 0), 1);
            assert_eq!(take(lifetime), vec![1]);
            fk_mm_lifetime_drop(lifetime);
        }
    }

    #[test]
    fn close_rejects_new_guards_only_after_active_guards_leave() {
        unsafe {
            let lifetime = new();
            let guard = fk_mm_lifetime_enter(lifetime);
            assert_ne!(guard, 0);
            assert_eq!(fk_mm_lifetime_close(lifetime), 0);
            assert_eq!(fk_mm_lifetime_leave(lifetime, guard), 1);
            assert_eq!(fk_mm_lifetime_close(lifetime), 1);
            assert_eq!(fk_mm_lifetime_enter(lifetime), 0);
            assert_eq!(fk_mm_lifetime_try_immediate(lifetime, 0, 0), 0);
            assert_eq!(fk_mm_lifetime_retire(lifetime, 7, 0, 0), 0);
            fk_mm_lifetime_drop(lifetime);
        }
    }

    #[test]
    fn no_guard_retirement_still_waits_for_unacknowledged_sequence() {
        unsafe {
            let lifetime = new();
            assert_eq!(fk_mm_lifetime_try_immediate(lifetime, 4, 9), 0);
            assert_eq!(fk_mm_lifetime_retire(lifetime, 41, 4, 9), 1);
            assert!(take(lifetime).is_empty());
            assert_eq!(fk_mm_lifetime_pending(&*lifetime), 1);

            // A non-guard legacy retirement with no invalidation requirement
            // remains immediately eligible.
            assert_eq!(fk_mm_lifetime_retire(lifetime, 42, 0, 0), 1);
            assert_eq!(take(lifetime), vec![42]);

            fk_mm_lifetime_ack(lifetime, 4, 8);
            assert!(take(lifetime).is_empty());
            fk_mm_lifetime_ack(lifetime, 4, 9);
            assert_eq!(take(lifetime), vec![41]);
            assert_eq!(fk_mm_lifetime_pending(&*lifetime), 0);
            fk_mm_lifetime_drop(lifetime);
        }
    }

    #[test]
    fn immediate_release_requires_no_guard_and_acknowledged_sequence() {
        unsafe {
            let lifetime = new();
            let guard = fk_mm_lifetime_enter(lifetime);
            assert_eq!(fk_mm_lifetime_try_immediate(lifetime, 0, 0), 0);
            assert_eq!(fk_mm_lifetime_retire(lifetime, 15, 3, 5), 1);
            assert!(take(lifetime).is_empty());
            assert_eq!(fk_mm_lifetime_leave(lifetime, guard), 1);
            assert_eq!(fk_mm_lifetime_try_immediate(lifetime, 3, 5), 0);
            assert!(take(lifetime).is_empty());
            assert_eq!(fk_mm_lifetime_ack(lifetime, 3, 5), ());
            assert_eq!(take(lifetime), vec![15]);
            assert_eq!(fk_mm_lifetime_try_immediate(lifetime, 3, 5), 1);
            assert_eq!(fk_mm_lifetime_try_immediate(lifetime, 3, 6), 0);
            assert_eq!(fk_mm_lifetime_released(&*lifetime), 2);
            fk_mm_lifetime_drop(lifetime);
        }
    }

    #[test]
    fn concurrent_guards_and_retirements_remain_exactly_once() {
        let lifetime = fk_mm_lifetime_new() as usize;
        std::thread::scope(|scope| {
            for worker in 0..4u64 {
                scope.spawn(move || {
                    let lifetime = lifetime as *const MemoryLifetime;
                    for iteration in 0..500u64 {
                        let guard = unsafe { fk_mm_lifetime_enter(lifetime) };
                        assert_ne!(guard, 0);
                        let token = 1 + worker * 10_000 + iteration;
                        assert_eq!(unsafe { fk_mm_lifetime_retire(lifetime, token, 3, 1) }, 1);
                        let needed =
                            unsafe { fk_mm_lifetime_try_take(lifetime, std::ptr::null_mut(), 0) };
                        if needed > 0 {
                            let mut output = vec![0u64; needed];
                            let _ = unsafe {
                                fk_mm_lifetime_try_take(lifetime, output.as_mut_ptr(), output.len())
                            };
                        }
                        assert_eq!(unsafe { fk_mm_lifetime_leave(lifetime, guard) }, 1);
                    }
                });
            }
            for _ in 0..4 {
                scope.spawn(move || {
                    let lifetime = lifetime as *const MemoryLifetime;
                    for _ in 0..2000 {
                        unsafe { fk_mm_lifetime_ack(lifetime, 3, 1) };
                    }
                });
            }
        });
        unsafe {
            let lifetime = lifetime as *mut MemoryLifetime;
            assert_eq!(fk_mm_lifetime_active(&*lifetime), 0);
            let remaining = fk_mm_lifetime_pending(&*lifetime);
            if remaining > 0 {
                let mut output = vec![0u64; remaining];
                assert_eq!(
                    fk_mm_lifetime_try_take(lifetime, output.as_mut_ptr(), remaining),
                    remaining
                );
            }
            assert_eq!(fk_mm_lifetime_pending(&*lifetime), 0);
            assert_eq!(fk_mm_lifetime_retired(&*lifetime), 4 * 500);
            assert_eq!(fk_mm_lifetime_released(&*lifetime), 4 * 500);
            fk_mm_lifetime_drop(lifetime);
        }
    }

    #[test]
    fn safe_guard_scopes_balance_on_same_and_disjoint_mms() {
        unsafe {
            let mm = MemoryLifetime::default();
            let other = MemoryLifetime::default();
            let hold_other = other.try_enter().unwrap();
            assert_eq!(fk_mm_lifetime_active(&mm), 0);
            assert_eq!(fk_mm_lifetime_active(&other), 1);

            let first = mm.try_enter().unwrap();
            assert_eq!(fk_mm_lifetime_retire(&mm, 1, 0, 0), 1);
            assert_eq!(fk_mm_lifetime_retire(&other, 9, 0, 0), 1);

            let second = mm.try_enter().unwrap();
            assert_eq!(fk_mm_lifetime_active(&mm), 2);
            drop(second);
            assert_eq!(fk_mm_lifetime_active(&mm), 1);
            assert_eq!(fk_mm_lifetime_ready(&mm), 0);
            assert!(take(&mm).is_empty());

            drop(first);
            assert_eq!(fk_mm_lifetime_active(&mm), 0);
            assert_eq!(fk_mm_lifetime_ready(&mm), 1);
            assert_eq!(take(&mm), vec![1]);

            assert_eq!(fk_mm_lifetime_ready(&other), 0);
            assert!(take(&other).is_empty());
            drop(hold_other);
            assert_eq!(fk_mm_lifetime_ready(&other), 1);
            assert_eq!(take(&other), vec![9]);
            assert_eq!(fk_mm_lifetime_active(&mm), 0);
            assert_eq!(fk_mm_lifetime_active(&other), 0);
        }
    }

    #[test]
    fn safe_guard_release_still_requires_invalidation_ack() {
        unsafe {
            let mm = MemoryLifetime::default();
            let guard = mm.try_enter().unwrap();
            assert_eq!(fk_mm_lifetime_retire(&mm, 21, 7, 3), 1);
            assert_eq!(fk_mm_lifetime_active(&mm), 1);
            drop(guard);
            assert_eq!(fk_mm_lifetime_active(&mm), 0);
            assert_eq!(fk_mm_lifetime_pending(&mm), 1);
            assert_eq!(fk_mm_lifetime_ready(&mm), 0);
            assert_eq!(fk_mm_lifetime_released(&mm), 0);
            assert!(take(&mm).is_empty());

            fk_mm_lifetime_ack(&mm, 7, 2);
            assert_eq!(fk_mm_lifetime_ready(&mm), 0);
            assert!(take(&mm).is_empty());
            fk_mm_lifetime_ack(&mm, 7, 3);
            assert_eq!(fk_mm_lifetime_ready(&mm), 1);
            assert_eq!(fk_mm_lifetime_pending(&mm), 1);
            assert_eq!(take(&mm), vec![21]);
            assert_eq!(fk_mm_lifetime_pending(&mm), 0);
            assert_eq!(fk_mm_lifetime_released(&mm), 1);
        }
    }

    #[test]
    fn safe_guard_panic_unwind_balances_registration() {
        unsafe {
            let mm = MemoryLifetime::default();
            let panic = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                let _guard = mm.try_enter().unwrap();
                assert_eq!(fk_mm_lifetime_active(&mm), 1);
                assert_eq!(fk_mm_lifetime_retire(&mm, 5, 0, 0), 1);
                panic!("simulated worker unwind");
            }));
            assert!(panic.is_err());
            assert_eq!(fk_mm_lifetime_active(&mm), 0);
            assert_eq!(take(&mm), vec![5]);
            assert!(mm.try_enter().is_some());
            assert_eq!(fk_mm_lifetime_active(&mm), 0);
        }
    }

    #[test]
    fn close_waits_for_inflight_guard_and_rejects_later_admission() {
        unsafe {
            let mm = MemoryLifetime::default();
            let guard = mm.try_enter().unwrap();
            assert_eq!(fk_mm_lifetime_close(&mm), 0);
            // The failed close leaves admission open for the current ABI.
            let extra = mm.try_enter().unwrap();
            assert_eq!(fk_mm_lifetime_active(&mm), 2);
            assert_eq!(fk_mm_lifetime_retire(&mm, 3, 0, 0), 1);
            drop(extra);
            assert_eq!(fk_mm_lifetime_close(&mm), 0);
            drop(guard);
            assert_eq!(fk_mm_lifetime_active(&mm), 0);
            assert_eq!(fk_mm_lifetime_close(&mm), 1);
            assert!(mm.try_enter().is_none());
            assert_eq!(fk_mm_lifetime_retire(&mm, 4, 0, 0), 0);
            assert_eq!(fk_mm_lifetime_try_immediate(&mm, 0, 0), 0);
            // Closing neither consumes nor drops already deferred tokens.
            assert_eq!(fk_mm_lifetime_pending(&mm), 1);
            assert_eq!(fk_mm_lifetime_ready(&mm), 1);
            assert_eq!(take(&mm), vec![3]);
        }
    }

    #[test]
    fn retire_status_rejections_do_not_mutate_and_legacy_result_stays_binary() {
        unsafe {
            let mm = MemoryLifetime::default();
            assert_eq!(fk_mm_lifetime_retire_status(&mm, 0, 0, 0), 0);
            assert_eq!(fk_mm_lifetime_retire(&mm, 0, 0, 0), 0);
            assert_eq!(fk_mm_lifetime_pending(&mm), 0);
            assert_eq!(fk_mm_lifetime_retired(&mm), 0);

            let guard = mm.try_enter().unwrap();
            assert_eq!(fk_mm_lifetime_retire_status(&mm, 12, 0, 0), 1);
            assert_eq!(fk_mm_lifetime_retire_status(&mm, 12, 0, 0), 0);
            assert_eq!(fk_mm_lifetime_retire(&mm, 12, 0, 0), 0);
            assert_eq!(fk_mm_lifetime_retired(&mm), 1);
            assert_eq!(fk_mm_lifetime_pending(&mm), 1);
            assert_eq!(fk_mm_lifetime_released(&mm), 0);
            drop(guard);
            assert_eq!(take(&mm), vec![12]);
            assert_eq!(fk_mm_lifetime_released(&mm), 1);

            // Legacy retirement still returns only 0/1 for the same states.
            assert_eq!(fk_mm_lifetime_retire(&mm, 13, 0, 0), 1);
            assert_eq!(take(&mm), vec![13]);
            assert_eq!(fk_mm_lifetime_retired(&mm), 2);
            assert_eq!(fk_mm_lifetime_released(&mm), 2);
            assert_eq!(fk_mm_lifetime_close(&mm), 1);
            assert_eq!(fk_mm_lifetime_retire_status(&mm, 14, 0, 0), 0);
            assert_eq!(fk_mm_lifetime_retire(&mm, 15, 0, 0), 0);
            assert_eq!(fk_mm_lifetime_pending(&mm), 0);
            assert_eq!(fk_mm_lifetime_retired(&mm), 2);
            assert_eq!(fk_mm_lifetime_released(&mm), 2);
        }
    }

    #[test]
    fn retire_status_guard_epochs_use_safe_and_ffi_guards() {
        unsafe {
            let mm = MemoryLifetime::default();
            let safe_guard = mm.try_enter().unwrap();
            assert_eq!(fk_mm_lifetime_retire_status(&mm, 10, 0, 0), 1);
            let ffi_guard = fk_mm_lifetime_enter(&mm);
            assert_ne!(ffi_guard, 0);
            assert_eq!(fk_mm_lifetime_retire_status(&mm, 11, 0, 0), 1);
            drop(safe_guard);
            // The younger FFI guard does not block the older retirement, but
            // the retirement queued after it still waits for that epoch.
            assert_eq!(take(&mm), vec![10]);
            assert_eq!(fk_mm_lifetime_pending(&mm), 1);
            assert!(take(&mm).is_empty());
            assert_eq!(fk_mm_lifetime_leave(&mm, ffi_guard), 1);
            assert_eq!(take(&mm), vec![11]);

            let ffi_only = fk_mm_lifetime_enter(&mm);
            assert_ne!(ffi_only, 0);
            assert_eq!(fk_mm_lifetime_retire_status(&mm, 12, 0, 0), 1);
            assert!(take(&mm).is_empty());
            assert_eq!(fk_mm_lifetime_leave(&mm, ffi_only), 1);
            assert_eq!(take(&mm), vec![12]);

            assert_eq!(fk_mm_lifetime_retire_status(&mm, 13, 0, 0), 2);
            let younger = mm.try_enter().unwrap();
            assert_eq!(fk_mm_lifetime_ready(&mm), 1);
            assert_eq!(take(&mm), vec![13]);
            drop(younger);
        }
    }

    #[test]
    fn retire_status_revalidates_acknowledgements_and_later_publications() {
        unsafe {
            let mm = MemoryLifetime::default();
            // Acknowledge before the guard leaves.
            let guard = mm.try_enter().unwrap();
            assert_eq!(fk_mm_lifetime_retire_status(&mm, 30, 5, 9), 1);
            fk_mm_lifetime_ack(&mm, 5, 9);
            assert_eq!(fk_mm_lifetime_ready(&mm), 0);
            assert!(take(&mm).is_empty());
            drop(guard);
            assert_eq!(fk_mm_lifetime_ready(&mm), 1);
            assert_eq!(take(&mm), vec![30]);

            // Release the guard before the acknowledgement arrives.
            let guard = fk_mm_lifetime_enter(&mm);
            assert_ne!(guard, 0);
            assert_eq!(fk_mm_lifetime_retire_status(&mm, 31, 5, 12), 1);
            assert_eq!(fk_mm_lifetime_leave(&mm, guard), 1);
            assert_eq!(fk_mm_lifetime_ready(&mm), 0);
            assert!(take(&mm).is_empty());
            fk_mm_lifetime_ack(&mm, 5, 11);
            assert!(take(&mm).is_empty());
            fk_mm_lifetime_ack(&mm, 5, 12);
            assert_eq!(take(&mm), vec![31]);

            // Status 2 is a hint only: the entry is queued and a later
            // publication raises the requirement before try_take.
            fk_mm_lifetime_ack(&mm, 7, 2);
            assert_eq!(fk_mm_lifetime_retire_status(&mm, 40, 7, 2), 2);
            assert_eq!(fk_mm_lifetime_pending(&mm), 1);
            assert_eq!(fk_mm_lifetime_retired(&mm), 3);
            assert_eq!(fk_mm_lifetime_released(&mm), 2);
            assert_eq!(fk_mm_lifetime_ready(&mm), 1);
            fk_mm_lifetime_publish(&mm, 7, 6);
            assert_eq!(fk_mm_lifetime_ready(&mm), 0);
            assert!(take(&mm).is_empty());
            assert_eq!(fk_mm_lifetime_pending(&mm), 1);
            assert_eq!(fk_mm_lifetime_released(&mm), 2);
            fk_mm_lifetime_ack(&mm, 7, 5);
            assert!(take(&mm).is_empty());
            fk_mm_lifetime_ack(&mm, 7, 6);
            assert_eq!(take(&mm), vec![40]);
            assert_eq!(fk_mm_lifetime_pending(&mm), 0);
            assert_eq!(fk_mm_lifetime_released(&mm), 3);
        }
    }

    #[test]
    fn retire_status_is_per_lifetime_and_tlb_log_does_not_acknowledge() {
        unsafe {
            let first = MemoryLifetime::default();
            let second = MemoryLifetime::default();
            fk_mm_lifetime_ack(&first, 9, 5);
            assert_eq!(fk_mm_lifetime_retire_status(&first, 77, 9, 5), 2);
            assert_eq!(fk_mm_lifetime_retire_status(&second, 77, 9, 5), 1);
            assert_eq!(take(&first), vec![77]);
            assert!(take(&second).is_empty());
            assert_eq!(fk_mm_lifetime_pending(&second), 1);
            assert_eq!(fk_mm_lifetime_ready(&second), 0);
            assert_eq!(fk_mm_lifetime_released(&first), 1);
            assert_eq!(fk_mm_lifetime_released(&second), 0);
            fk_mm_lifetime_ack(&second, 9, 5);
            assert_eq!(take(&second), vec![77]);

            let mm = MemoryLifetime::default();
            let log = crate::tlb::TlbLog::new().unwrap();
            let before = log.cursor();
            assert_eq!(before.sequence(), 0);
            assert_eq!(fk_mm_lifetime_retire_status(&mm, 91, 4, 1), 1);
            assert!(take(&mm).is_empty());
            assert_eq!(fk_mm_lifetime_ready(&mm), 0);
            let published = log.publish_pages(&[0x2a]).unwrap();
            assert_eq!(published.sequence(), 1);
            let mut pages = [0u32; 4];
            let read = log.read_since(before, &mut pages);
            assert_eq!(read.change, crate::tlb::TlbChange::Pages(1));
            assert_eq!(read.through.sequence(), published.sequence());
            assert_eq!(pages[0], 0x2a);
            assert!(take(&mm).is_empty());
            assert_eq!(fk_mm_lifetime_ready(&mm), 0);
            let unchanged = log.read_since(read.through, &mut pages);
            assert_eq!(unchanged.change, crate::tlb::TlbChange::Unchanged);
            assert!(take(&mm).is_empty());
            fk_mm_lifetime_ack(&mm, 4, read.through.sequence());
            assert_eq!(take(&mm), vec![91]);
        }
    }

    #[test]
    fn deferred_token_is_not_consumed_on_guard_drop_or_admission() {
        unsafe {
            let mm = MemoryLifetime::default();
            let guard = mm.try_enter().unwrap();
            assert_eq!(fk_mm_lifetime_retire(&mm, 33, 0, 0), 1);
            drop(guard);
            assert_eq!(fk_mm_lifetime_pending(&mm), 1);
            assert_eq!(fk_mm_lifetime_ready(&mm), 1);
            assert_eq!(fk_mm_lifetime_released(&mm), 0);
            let guard = mm.try_enter().unwrap();
            assert_eq!(fk_mm_lifetime_pending(&mm), 1);
            assert_eq!(fk_mm_lifetime_ready(&mm), 1);
            drop(guard);
            assert_eq!(fk_mm_lifetime_pending(&mm), 1);
            assert_eq!(fk_mm_lifetime_released(&mm), 0);
            assert_eq!(take(&mm), vec![33]);
        }
    }
}
