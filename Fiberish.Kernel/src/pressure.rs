//! Native memory pressure and host page lock policy.
use std::collections::BTreeMap;
use std::sync::Mutex;

#[no_mangle]
pub extern "C" fn fk_pressure_allocation(target: i64, class: i32) -> i32 {
    (target > 0 && class != 3) as i32
}
#[no_mangle]
pub extern "C" fn fk_pressure_fault(target: i64, pages: i32) -> i32 {
    ((pages > 0) as i32) | (((target > 0) as i32) << 1)
}
#[no_mangle]
pub extern "C" fn fk_pressure_target(pages: i64, high: i64, low: i64) -> i64 {
    let bytes = pages.wrapping_mul(4096);
    if bytes <= high {
        return 0;
    }
    bytes.wrapping_sub(low).max(0)
}
#[no_mangle]
pub extern "C" fn fk_pressure_candidate(class: i32, dirty: i32) -> i32 {
    (class != 1 && dirty == 0) as i32
}
#[no_mangle]
pub extern "C" fn fk_pressure_cached_bytes(pages: i64, allocated: i64) -> i64 {
    pages.wrapping_mul(4096).wrapping_add(allocated)
}

/// Produce least-recently-used candidate indices; managed code performs evictions.
#[no_mangle]
pub unsafe extern "C" fn fk_pressure_order(
    timestamps: *const i64,
    count: usize,
    output: *mut usize,
) {
    if timestamps.is_null() || output.is_null() {
        return;
    }
    let times = std::slice::from_raw_parts(timestamps, count);
    let mut indices: Vec<usize> = (0..count).collect();
    indices.sort_unstable_by_key(|&index| times[index]);
    std::ptr::copy_nonoverlapping(indices.as_ptr(), output, count);
}

#[derive(Default)]
struct CacheAccounting {
    entries: BTreeMap<u64, (i64, i32)>,
    total: i64,
    shmem: i64,
    writeback: i64,
    deadline: i64,
    high: i64,
    low: i64,
    interval: i64,
}
pub struct PressureAccounting {
    state: Mutex<CacheAccounting>,
}
#[no_mangle]
pub extern "C" fn fk_pressure_new() -> *mut PressureAccounting {
    Box::into_raw(Box::new(PressureAccounting {
        state: Mutex::new(CacheAccounting {
            high: 256 * 1024 * 1024,
            low: 192 * 1024 * 1024,
            interval: 50_000_000,
            ..CacheAccounting::default()
        }),
    }))
}
#[no_mangle]
pub unsafe extern "C" fn fk_pressure_drop(state: *mut PressureAccounting) {
    if !state.is_null() {
        drop(Box::from_raw(state));
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_pressure_config(
    state: *mut PressureAccounting,
    field: i32,
    set: i32,
    value: i64,
) -> i64 {
    let Some(state) = state.as_ref() else {
        return 0;
    };
    let mut s = state.state.lock().unwrap();
    let target = match field {
        0 => &mut s.high,
        1 => &mut s.low,
        2 => &mut s.interval,
        _ => return 0,
    };
    if set != 0 {
        *target = value;
    }
    *target
}

#[no_mangle]
pub unsafe extern "C" fn fk_pressure_track(
    state: *mut PressureAccounting,
    id: u64,
    class: i32,
    pages: i64,
) {
    if let Some(state) = state.as_ref() {
        let mut s = state.state.lock().unwrap();
        s.entries.insert(id, (pages, class));
        s.total = s.total.wrapping_add(pages);
        if class == 1 {
            s.shmem = s.shmem.wrapping_add(pages);
        }
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_pressure_untrack(state: *mut PressureAccounting, id: u64, forget: i32) {
    if let Some(state) = state.as_ref() {
        let mut s = state.state.lock().unwrap();
        if let Some((pages, class)) = s.entries.get(&id).copied() {
            s.total = s.total.wrapping_sub(pages);
            if class == 1 {
                s.shmem = s.shmem.wrapping_sub(pages);
            }
            if forget != 0 {
                s.entries.remove(&id);
            }
        }
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_pressure_delta(state: *mut PressureAccounting, id: u64, delta: i32) {
    if let Some(state) = state.as_ref() {
        let mut s = state.state.lock().unwrap();
        if let Some(entry) = s.entries.get_mut(&id) {
            entry.0 = entry.0.wrapping_add(i64::from(delta));
            let class = entry.1;
            s.total = s.total.wrapping_add(i64::from(delta));
            if class == 1 {
                s.shmem = s.shmem.wrapping_add(i64::from(delta));
            }
        }
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_pressure_counts(
    state: *mut PressureAccounting,
    total: *mut i64,
    shmem: *mut i64,
    writeback: *mut i64,
) {
    if let (Some(state), Some(total), Some(shmem), Some(writeback)) = (
        state.as_ref(),
        total.as_mut(),
        shmem.as_mut(),
        writeback.as_mut(),
    ) {
        let s = state.state.lock().unwrap();
        *total = s.total;
        *shmem = s.shmem;
        *writeback = s.writeback;
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_pressure_writeback(
    state: *mut PressureAccounting,
    pages: i32,
    begin: i32,
) {
    if pages <= 0 {
        return;
    }
    if let Some(state) = state.as_ref() {
        let mut s = state.state.lock().unwrap();
        if begin != 0 {
            s.writeback = s.writeback.wrapping_add(i64::from(pages));
        } else {
            s.writeback = s.writeback.wrapping_sub(i64::from(pages)).max(0);
        }
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_pressure_claim(
    state: *mut PressureAccounting,
    now: i64,
    interval: i64,
) -> i32 {
    let Some(state) = state.as_ref() else {
        return 0;
    };
    let mut s = state.state.lock().unwrap();
    if now < s.deadline {
        return 0;
    }
    s.deadline = now.wrapping_add(interval);
    1
}
#[no_mangle]
pub unsafe extern "C" fn fk_pressure_reset(state: *mut PressureAccounting) {
    if let Some(state) = state.as_ref() {
        let mut s = state.state.lock().unwrap();
        s.total = 0;
        s.shmem = 0;
        s.writeback = 0;
        s.deadline = 0;
    }
}

#[derive(Default)]
struct Reservation {
    reserved: bool,
    disposed: bool,
}
pub struct RuntimeReservation {
    reservation: Mutex<Reservation>,
    sequences: [std::sync::atomic::AtomicI64; 2],
}
#[no_mangle]
pub extern "C" fn fk_reservation_new() -> *mut RuntimeReservation {
    Box::into_raw(Box::new(RuntimeReservation {
        reservation: Mutex::new(Reservation::default()),
        sequences: std::array::from_fn(|_| std::sync::atomic::AtomicI64::new(0)),
    }))
}
#[no_mangle]
pub unsafe extern "C" fn fk_reservation_drop(state: *mut RuntimeReservation) {
    if !state.is_null() {
        drop(Box::from_raw(state));
    }
}
/// Action 0 reserves, 1 releases, 2 begins teardown, 3 reports whether teardown could commit.
/// Teardown returns -1 when held, 0 if already disposed.
#[no_mangle]
pub unsafe extern "C" fn fk_reservation_action(state: *mut RuntimeReservation, action: i32) -> i32 {
    let Some(state) = state.as_ref() else {
        return 0;
    };
    let mut s = state.reservation.lock().unwrap();
    match action {
        0 => {
            if s.disposed || s.reserved {
                0
            } else {
                s.reserved = true;
                1
            }
        }
        1 => {
            s.reserved = false;
            1
        }
        2 => {
            if s.disposed {
                0
            } else if s.reserved {
                -1
            } else {
                s.disposed = true;
                1
            }
        }
        3 => i32::from(!s.disposed && !s.reserved),
        _ => 0,
    }
}

#[no_mangle]
pub unsafe extern "C" fn fk_locks_range(
    ptr: isize,
    len: i64,
    page_size: isize,
    start: *mut isize,
    end: *mut isize,
) -> i32 {
    if ptr == 0 || len <= 0 || page_size <= 0 || start.is_null() || end.is_null() {
        return 0;
    }
    let mask = page_size.wrapping_sub(1);
    *start = ptr & !mask;
    *end = (ptr as i64).wrapping_add(len).wrapping_add(mask as i64) as isize & !mask;
    1
}

pub struct LockTracker {
    state: Mutex<LockState>,
}
struct LockState {
    disposed: bool,
    refs: BTreeMap<isize, i32>,
}
#[no_mangle]
pub extern "C" fn fk_locks_new() -> *mut LockTracker {
    Box::into_raw(Box::new(LockTracker {
        state: Mutex::new(LockState {
            disposed: false,
            refs: BTreeMap::new(),
        }),
    }))
}
#[no_mangle]
pub unsafe extern "C" fn fk_locks_drop(t: *mut LockTracker) {
    if !t.is_null() {
        drop(Box::from_raw(t));
    }
}
/// Existing entries are acquired immediately; new pages require an OS lock then commit.
#[no_mangle]
pub unsafe extern "C" fn fk_locks_acquire(t: *mut LockTracker, addr: isize) -> i32 {
    let Some(t) = t.as_ref() else {
        return 0;
    };
    let mut s = t.state.lock().unwrap();
    if s.disposed {
        return 0;
    }
    if let Some(count) = s.refs.get_mut(&addr) {
        if *count > 0 {
            *count = count.wrapping_add(1);
            return 1;
        }
    }
    2
}
#[no_mangle]
pub unsafe extern "C" fn fk_locks_commit(t: *mut LockTracker, addr: isize) {
    if let Some(t) = t.as_ref() {
        t.state.lock().unwrap().refs.insert(addr, 1);
    }
}
/// Returns 1 when the host must unlock the page.
#[no_mangle]
pub unsafe extern "C" fn fk_locks_release(t: *mut LockTracker, addr: isize) -> i32 {
    let Some(t) = t.as_ref() else {
        return 0;
    };
    let mut s = t.state.lock().unwrap();
    match s.refs.get_mut(&addr) {
        Some(count) if *count <= 1 => {
            s.refs.remove(&addr);
            1
        }
        Some(count) => {
            *count -= 1;
            0
        }
        None => 0,
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_locks_dispose(
    t: *mut LockTracker,
    out: *mut isize,
    cap: usize,
) -> usize {
    let Some(t) = t.as_ref() else {
        return 0;
    };
    let mut s = t.state.lock().unwrap();
    let len = s.refs.len();
    if !out.is_null() && cap >= len {
        for (i, &addr) in s.refs.keys().enumerate() {
            *out.add(i) = addr;
        }
        s.refs.clear();
        s.disposed = true;
    } else if len == 0 {
        s.disposed = true;
    }
    len
}

/// # Safety
/// State must remain live and kind must be 0 (ASLR) or 1 (shared backing).
#[no_mangle]
pub unsafe extern "C" fn fk_runtime_next_sequence(
    state: *const RuntimeReservation,
    kind: u32,
) -> i64 {
    let state = unsafe { &*state };
    state.sequences[kind as usize]
        .fetch_add(1, std::sync::atomic::Ordering::SeqCst)
        .wrapping_add(1)
}

/// A reclaim plan owns generic filtering, LRU ordering and target progress;
/// managed callers retain cache roots and perform the actual eviction.
pub struct ReclaimPlan {
    target: i64,
    freed: i64,
    cursor: usize,
    candidates: Vec<(i64, u32, u32)>,
}
#[no_mangle]
pub extern "C" fn fk_reclaim_plan_new(target: i64) -> *mut ReclaimPlan {
    Box::into_raw(Box::new(ReclaimPlan {
        target,
        freed: 0,
        cursor: 0,
        candidates: Vec::new(),
    }))
}
/// # Safety
/// Plan must be live and unused after this call.
#[no_mangle]
pub unsafe extern "C" fn fk_reclaim_plan_drop(plan: *mut ReclaimPlan) {
    if !plan.is_null() {
        drop(unsafe { Box::from_raw(plan) });
    }
}
/// # Safety
/// Plan must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_reclaim_plan_add(
    plan: *mut ReclaimPlan,
    cache: u32,
    page: u32,
    class: i32,
    dirty: i32,
    time: i64,
) {
    if class != 1 && dirty == 0 {
        unsafe { &mut *plan }.candidates.push((time, cache, page));
    }
}
/// # Safety
/// Plan must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_reclaim_plan_sort(plan: *mut ReclaimPlan) {
    unsafe { &mut *plan }
        .candidates
        .sort_unstable_by_key(|c| c.0);
}
/// # Safety
/// Plan and outputs must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_reclaim_plan_next(
    plan: *mut ReclaimPlan,
    cache: *mut u32,
    page: *mut u32,
) -> i32 {
    let plan = unsafe { &mut *plan };
    unsafe {
        *cache = 0;
        *page = 0;
    }
    if plan.target <= 0 || plan.freed >= plan.target || plan.cursor >= plan.candidates.len() {
        return 0;
    }
    let (_, c, p) = plan.candidates[plan.cursor];
    plan.cursor += 1;
    unsafe {
        *cache = c;
        *page = p;
    }
    1
}
/// # Safety
/// Plan must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_reclaim_plan_succeeded(plan: *mut ReclaimPlan) {
    let plan = unsafe { &mut *plan };
    plan.freed = plan.freed.saturating_add(4096);
}
/// # Safety
/// Plan must remain live for this call.
#[no_mangle]
pub unsafe extern "C" fn fk_reclaim_plan_freed(plan: *const ReclaimPlan) -> i64 {
    unsafe { &*plan }.freed
}

/// Runtime anonymous-memory quota. The host supplies current cache/accounting
/// totals; reclaim and backing allocation remain separate driver effects.
pub struct MemoryQuota {
    bytes: std::sync::atomic::AtomicI64,
    ready: std::sync::Mutex<Ready>,
}
impl MemoryQuota {
    fn permits(&self, tracked: i64, size: i64) -> bool {
        let limit = self.bytes.load(std::sync::atomic::Ordering::SeqCst);
        limit <= 0 || tracked.checked_add(size).is_some_and(|next| next <= limit)
    }
}
#[no_mangle]
pub extern "C" fn fk_quota_new() -> *mut MemoryQuota {
    Box::into_raw(Box::new(MemoryQuota {
        bytes: std::sync::atomic::AtomicI64::new(2 * 1024 * 1024 * 1024),
        ready: Default::default(),
    }))
}
/// Published first-write reservations are reclaimable before the page cache.
/// The pool gate covers the corresponding managed handle and the allocation
/// charge. The caller drops that gate before executing a discard or reclaim.
#[derive(Default)]
struct Ready {
    last: u64,
    ids: std::collections::BTreeSet<u64>,
}
#[no_mangle]
pub extern "C" fn fk_quota_track(quota: &MemoryQuota) -> u64 {
    let mut ready = quota.ready.lock().unwrap();
    let Some(id) = ready.last.checked_add(1) else {
        return 0;
    };
    ready.last = id;
    ready.ids.insert(id);
    id
}
#[no_mangle]
pub extern "C" fn fk_quota_untrack(quota: &MemoryQuota, id: u64) -> i32 {
    i32::from(quota.ready.lock().unwrap().ids.remove(&id))
}
#[repr(C)]
#[derive(Default)]
pub struct QuotaCursor {
    victim: u64,
    through: u64,
    phase: u32,
}
/// Return 0 to allocate, 1 to discard a reservation, 2 to request reclaim
/// once, or -1 to fail. A bounded pass excludes newly published reservations.
#[no_mangle]
pub extern "C" fn fk_quota_step(
    quota: &MemoryQuota,
    tracked: i64,
    size: i64,
    cursor: &mut QuotaCursor,
) -> i32 {
    if quota.permits(tracked, size) {
        return 0;
    }
    if cursor.phase >= 2 {
        return -1;
    }
    let ready = quota.ready.lock().unwrap();
    if cursor.phase == 0 {
        cursor.through = ready.last;
        cursor.phase = 1;
    }
    if cursor.victim < cursor.through {
        if let Some(&id) = ready.ids.range(cursor.victim + 1..=cursor.through).next() {
            cursor.victim = id;
            return 1;
        }
    }
    cursor.phase = 2;
    2
}

/// # Safety
/// Quota must be live and unused after this call.
#[no_mangle]
pub unsafe extern "C" fn fk_quota_drop(quota: *mut MemoryQuota) {
    if !quota.is_null() {
        drop(unsafe { Box::from_raw(quota) });
    }
}
/// # Safety
/// Quota must remain live for this call.
#[no_mangle]
pub unsafe extern "C" fn fk_quota_get(quota: *const MemoryQuota) -> i64 {
    unsafe { &*quota }
        .bytes
        .load(std::sync::atomic::Ordering::SeqCst)
}
/// # Safety
/// Quota must remain live for this call.
#[no_mangle]
pub unsafe extern "C" fn fk_quota_set(quota: *const MemoryQuota, value: i64) {
    unsafe { &*quota }
        .bytes
        .store(value, std::sync::atomic::Ordering::SeqCst);
}
/// # Safety
/// Quota must remain live for this call.
#[no_mangle]
pub unsafe extern "C" fn fk_quota_capacity(
    quota: *const MemoryQuota,
    tracked: i64,
    page_size: i64,
) -> i32 {
    i32::from(unsafe { &*quota }.permits(tracked, page_size))
}
#[cfg(test)]
mod reclaim_plan_tests {
    use super::*;
    #[test]
    fn quota_capacity_tracks_live_limit() {
        unsafe {
            let quota = fk_quota_new();
            fk_quota_set(quota, 8192);
            assert_eq!(fk_quota_capacity(quota, 4096, 4096), 1);
            assert_eq!(fk_quota_capacity(quota, 8192, 4096), 0);
            let q = &*quota;
            let first = fk_quota_track(q);
            let mut cursor = QuotaCursor::default();
            assert_eq!(fk_quota_step(q, 8192, 4096, &mut cursor), 1);
            assert_eq!(cursor.victim, first);
            assert_eq!(fk_quota_untrack(q, first), 1);
            fk_quota_track(q);
            assert_eq!(fk_quota_step(q, 8192, 4096, &mut cursor), 2);
            assert_eq!(fk_quota_step(q, 8192, 4096, &mut cursor), -1);
            assert_eq!(fk_quota_step(q, 4096, 4096, &mut cursor), 0);
            assert_eq!(fk_quota_capacity(quota, i64::MAX, 4096), 0);
            fk_quota_set(quota, 0);
            assert_eq!(fk_quota_capacity(quota, 8192, 4096), 1);
            fk_quota_drop(quota);
        }
    }

    #[test]
    fn filters_sorts_and_stops_only_after_success() {
        unsafe {
            let plan = fk_reclaim_plan_new(4096);
            fk_reclaim_plan_add(plan, 0, 1, 1, 0, 1);
            fk_reclaim_plan_add(plan, 0, 2, 0, 1, 2);
            fk_reclaim_plan_add(plan, 1, 3, 0, 0, 9);
            fk_reclaim_plan_add(plan, 2, 4, 0, 0, 3);
            fk_reclaim_plan_sort(plan);
            let (mut cache, mut page) = (0, 0);
            assert_eq!(fk_reclaim_plan_next(plan, &mut cache, &mut page), 1);
            assert_eq!((cache, page), (2, 4));
            assert_eq!(fk_reclaim_plan_next(plan, &mut cache, &mut page), 1);
            assert_eq!((cache, page), (1, 3));
            fk_reclaim_plan_succeeded(plan);
            assert_eq!(fk_reclaim_plan_next(plan, &mut cache, &mut page), 0);
            assert_eq!(fk_reclaim_plan_freed(plan), 4096);
            fk_reclaim_plan_drop(plan);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn order_and_drain() {
        unsafe {
            let times = [30, 10, 20];
            let mut order = [0; 3];
            fk_pressure_order(times.as_ptr(), times.len(), order.as_mut_ptr());
            assert_eq!(order, [1, 2, 0]);
            let locks = fk_locks_new();
            fk_locks_commit(locks, 0x2000);
            fk_locks_commit(locks, 0x1000);
            assert_eq!(fk_locks_dispose(locks, std::ptr::null_mut(), 0), 2);
            let mut pages = [0; 2];
            assert_eq!(fk_locks_dispose(locks, pages.as_mut_ptr(), 2), 2);
            assert_eq!(pages, [0x1000, 0x2000]);
            assert_eq!(fk_locks_acquire(locks, 0x1000), 0);
            fk_locks_drop(locks);
        }
    }
    #[test]
    fn accounting_reservation_and_deadline() {
        unsafe {
            let state = fk_pressure_new();
            fk_pressure_track(state, 1, 0, 2);
            fk_pressure_track(state, 2, 1, 3);
            fk_pressure_delta(state, 2, 2);
            let (mut total, mut shmem, mut writeback) = (0, 0, 0);
            fk_pressure_counts(state, &mut total, &mut shmem, &mut writeback);
            assert_eq!((total, shmem, writeback), (7, 5, 0));
            fk_pressure_writeback(state, 3, 1);
            fk_pressure_writeback(state, 4, 0);
            fk_pressure_untrack(state, 2, 1);
            fk_pressure_counts(state, &mut total, &mut shmem, &mut writeback);
            assert_eq!((total, shmem, writeback), (2, 0, 0));
            assert_eq!(fk_pressure_claim(state, 100, 10), 1);
            assert_eq!(fk_pressure_claim(state, 109, 10), 0);
            assert_eq!(fk_pressure_claim(state, 110, 10), 1);
            fk_pressure_drop(state);
            let reservation = fk_reservation_new();
            assert_eq!(fk_reservation_action(reservation, 3), 1);
            assert_eq!(fk_reservation_action(reservation, 0), 1);
            assert_eq!(fk_reservation_action(reservation, 3), 0);
            assert_eq!(fk_reservation_action(reservation, 2), -1);
            assert_eq!(fk_reservation_action(reservation, 1), 1);
            assert_eq!(fk_reservation_action(reservation, 3), 1);
            assert_eq!(fk_reservation_action(reservation, 2), 1);
            assert_eq!(fk_reservation_action(reservation, 0), 0);
            assert_eq!(fk_reservation_action(reservation, 3), 0);
            fk_reservation_drop(reservation);
        }
    }
    #[test]
    fn policy_and_lock_ownership() {
        unsafe {
            assert_eq!(fk_pressure_allocation(4096, 3), 0);
            assert_eq!(fk_pressure_allocation(4096, 2), 1);
            assert_eq!(fk_pressure_target(10, 9 * 4096, 7 * 4096), 3 * 4096);
            let t = fk_locks_new();
            assert_eq!(fk_locks_acquire(t, 0x1000), 2);
            fk_locks_commit(t, 0x1000);
            assert_eq!(fk_locks_acquire(t, 0x1000), 1);
            assert_eq!(fk_locks_release(t, 0x1000), 0);
            assert_eq!(fk_locks_release(t, 0x1000), 1);
            assert_eq!(fk_locks_release(t, 0x1000), 0);
            fk_locks_dispose(t, std::ptr::null_mut(), 0);
            assert_eq!(fk_locks_acquire(t, 0x1000), 0);
            fk_locks_drop(t);
        }
    }
}
