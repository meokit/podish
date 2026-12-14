//! Host-mapped window metadata. OS mappings and handles remain host-owned.
use std::collections::{BTreeMap, HashMap};
#[derive(Default)]
struct Window {
    refs: i32,
    locks: i32,
    retired: bool,
    length: i64,
    writable: bool,
    base: usize,
}
pub struct Windows {
    next_window: i64,
    next_lease: i64,
    active: BTreeMap<i64, i64>,
    windows: HashMap<i64, Window>,
    leases: HashMap<i64, (i64, i64)>,
    pages: HashMap<i64, i32>,
    locks: HashMap<i64, LockedPage>,
}
#[repr(C)]
#[derive(Clone, Copy)]
pub struct Pair {
    first: i64,
    second: i64,
}
#[no_mangle]
pub extern "C" fn fk_windows_new() -> *mut Windows {
    Box::into_raw(Box::new(Windows {
        next_window: 1,
        next_lease: 1,
        active: BTreeMap::new(),
        windows: HashMap::new(),
        leases: HashMap::new(),
        pages: HashMap::new(),
        locks: HashMap::new(),
    }))
}
/// # Safety
/// State must be live and unused after this call.
#[no_mangle]
pub unsafe extern "C" fn fk_windows_drop(w: *mut Windows) {
    if !w.is_null() {
        drop(unsafe { Box::from_raw(w) });
    }
}
/// # Safety
/// State must be live and exclusively accessed under the host window gate.
#[no_mangle]
pub unsafe extern "C" fn fk_windows_create(
    w: *mut Windows,
    length: i64,
    writable: i32,
    base: usize,
) -> i64 {
    let w = unsafe { &mut *w };
    let id = w.next_window;
    w.next_window = w.next_window.wrapping_add(1);
    w.windows.insert(
        id,
        Window {
            length,
            writable: writable != 0,
            base,
            ..Window::default()
        },
    );
    id
}
/// # Safety
/// State must be live and exclusively accessed under the host window gate.
#[no_mangle]
pub unsafe extern "C" fn fk_windows_remove(w: *mut Windows, id: i64) {
    unsafe { &mut *w }.windows.remove(&id);
}
/// # Safety
/// State must be live and exclusively accessed under the host window gate.
#[no_mangle]
pub unsafe extern "C" fn fk_windows_field(
    w: *mut Windows,
    id: i64,
    field: i32,
    set: i32,
    value: i64,
) -> i64 {
    let Some(window) = unsafe { &mut *w }.windows.get_mut(&id) else {
        return 0;
    };
    match field {
        0 => {
            if set != 0 {
                window.refs = value as i32;
            }
            window.refs as i64
        }
        1 => {
            if set != 0 {
                window.retired = value != 0;
            }
            i64::from(window.retired)
        }
        2 => {
            if set != 0 {
                window.locks = value as i32;
            }
            window.locks as i64
        }
        _ => 0,
    }
}
/// # Safety
/// State must be live and exclusively accessed under the host window gate.
#[no_mangle]
pub unsafe extern "C" fn fk_windows_eligible(
    w: *const Windows,
    id: i64,
    writable: i32,
    coverage: i64,
) -> i32 {
    unsafe { &*w }.windows.get(&id).map_or(0, |v| {
        i32::from(!v.retired && v.length >= coverage && (writable == 0 || v.writable))
    })
}
/// # Safety
/// State must be live and exclusively accessed under the host window gate.
#[no_mangle]
pub unsafe extern "C" fn fk_windows_active(w: *mut Windows, start: i64, id: i64, op: i32) -> i64 {
    let w = unsafe { &mut *w };
    match op {
        0 => w.active.get(&start).copied().unwrap_or(0),
        1 => {
            w.active.insert(start, id);
            id
        }
        2 => w.active.remove(&start).unwrap_or(0),
        3 => {
            w.active.clear();
            0
        }
        _ => 0,
    }
}
/// # Safety
/// State must remain live throughout the call.
#[no_mangle]
pub unsafe extern "C" fn fk_windows_active_count(w: *const Windows) -> usize {
    unsafe { &*w }.active.len()
}
/// Snapshot active start/ID pairs or trim candidates. 0 means all, 1 means
/// unreferenced/unlocked only, 2 means all for aggressive trim.
/// # Safety
/// State and output must be live; output holds capacity pairs.
#[no_mangle]
pub unsafe extern "C" fn fk_windows_active_snapshot(
    w: *const Windows,
    trim: i32,
    output: *mut Pair,
    capacity: usize,
) -> usize {
    let w = unsafe { &*w };
    let selected = |id: &i64| {
        trim != 1
            || w.windows
                .get(id)
                .is_none_or(|v| v.retired || v.refs == 0 && v.locks == 0)
    };
    let count = w.active.values().filter(|id| selected(id)).count();
    if capacity >= count {
        for (i, (&start, &id)) in w.active.iter().filter(|(_, id)| selected(id)).enumerate() {
            unsafe {
                *output.add(i) = Pair {
                    first: start,
                    second: id,
                }
            };
        }
    }
    count
}
/// Reserve a batch before publishing host-backed leases.
/// # Safety
/// State must be live and exclusively accessed under the host window gate.
#[no_mangle]
pub unsafe extern "C" fn fk_windows_reserve_leases(w: *mut Windows, count: usize) -> i32 {
    let w = unsafe { &mut *w };
    i32::from(w.leases.try_reserve(count).is_ok() && w.pages.try_reserve(count).is_ok())
}
/// # Safety
/// State must be live and exclusively accessed under the host window gate.
#[no_mangle]
pub unsafe extern "C" fn fk_windows_lease_add(w: *mut Windows, page: i64, window: i64) -> i64 {
    let w = unsafe { &mut *w };
    let Some(entry) = w.windows.get_mut(&window) else {
        return 0;
    };
    if entry.retired {
        return 0;
    }
    entry.refs += 1;
    let token = w.next_lease;
    w.next_lease = w.next_lease.wrapping_add(1);
    w.leases.insert(token, (page, window));
    *w.pages.entry(page).or_default() += 1;
    token
}
/// # Safety
/// State and outputs must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_windows_lease_remove(
    w: *mut Windows,
    token: i64,
    page: *mut i64,
    window: *mut i64,
) -> i32 {
    let w = unsafe { &mut *w };
    let Some((p, id)) = w.leases.remove(&token) else {
        return 0;
    };
    if let Some(refs) = w.pages.get_mut(&p) {
        *refs -= 1;
        if *refs <= 0 {
            w.pages.remove(&p);
        }
    }
    unsafe {
        *page = p;
        *window = id;
    }
    1
}
/// # Safety
/// State and output must be live; output holds capacity pairs.
#[no_mangle]
pub unsafe extern "C" fn fk_windows_lease_snapshot(
    w: *const Windows,
    output: *mut Pair,
    capacity: usize,
) -> usize {
    let w = unsafe { &*w };
    if capacity >= w.leases.len() {
        for (i, &(page, window)) in w.leases.values().enumerate() {
            unsafe {
                *output.add(i) = Pair {
                    first: page,
                    second: window,
                }
            };
        }
    }
    w.leases.len()
}
/// # Safety
/// State must remain live throughout the call.
#[no_mangle]
pub unsafe extern "C" fn fk_windows_page_count(w: *const Windows) -> usize {
    unsafe { &*w }.pages.len()
}
/// Returns 1 if the window can be destroyed after retirement, 0 otherwise.
/// # Safety
/// State must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_windows_retire(w: *mut Windows, id: i64) -> i32 {
    let Some(v) = unsafe { &mut *w }.windows.get_mut(&id) else {
        return 0;
    };
    v.retired = true;
    i32::from(v.refs == 0)
}
/// # Safety
/// State must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_windows_release(w: *mut Windows, id: i64) -> i32 {
    let Some(v) = unsafe { &mut *w }.windows.get_mut(&id) else {
        return 0;
    };
    if v.refs > 0 {
        v.refs -= 1;
    }
    i32::from(v.refs == 0 && v.retired)
}

#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct LockedPage {
    window: i64,
    pointer: usize,
    refs: i32,
}
/// Probe an existing page: 0 absent, 1 retained, 2 stale and removed. On 2,
/// host must unlock the returned pointer after this call.
/// # Safety
/// State and output must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_windows_lock_probe(
    w: *mut Windows,
    page: i64,
    active: i64,
    output: *mut LockedPage,
) -> i32 {
    let w = unsafe { &mut *w };
    let Some(existing) = w.locks.get(&page).copied() else {
        return 0;
    };
    if existing.window == active
        && w.windows
            .get(&active)
            .is_some_and(|v| !v.retired && v.base != 0)
    {
        w.locks.get_mut(&page).unwrap().refs += 1;
        return 1;
    }
    w.locks.remove(&page);
    if let Some(v) = w.windows.get_mut(&existing.window) {
        if v.locks > 0 {
            v.locks -= 1;
        }
    }
    unsafe { *output = existing };
    2
}
/// # Safety
/// State must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_windows_lock_run(w: *const Windows, start: i64, max: i32) -> i32 {
    let w = unsafe { &*w };
    let mut count = 0;
    while count < max && !w.locks.contains_key(&start.wrapping_add(i64::from(count))) {
        count += 1;
    }
    count
}
/// Commit a successfully host-locked run. Caller has checked no page overlaps.
/// # Safety
/// State must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_windows_lock_commit(
    w: *mut Windows,
    start: i64,
    count: i32,
    window: i64,
    ptr: usize,
) -> i32 {
    let w = unsafe { &mut *w };
    if count <= 0
        || !w.windows.contains_key(&window)
        || (0..count).any(|i| w.locks.contains_key(&start.wrapping_add(i64::from(i))))
    {
        return 0;
    }
    for i in 0..count {
        w.locks.insert(
            start.wrapping_add(i64::from(i)),
            LockedPage {
                window,
                pointer: ptr.wrapping_add(i as usize * 4096),
                refs: 1,
            },
        );
    }
    w.windows.get_mut(&window).unwrap().locks += count;
    1
}
/// Release one reference; 2 requests a host unlock of output, 1 means retained.
/// # Safety
/// State and output must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_windows_lock_release(
    w: *mut Windows,
    page: i64,
    output: *mut LockedPage,
) -> i32 {
    let w = unsafe { &mut *w };
    let Some(entry) = w.locks.get_mut(&page) else {
        return 0;
    };
    if entry.refs > 1 {
        entry.refs -= 1;
        return 1;
    }
    let entry = w.locks.remove(&page).unwrap();
    if let Some(v) = w.windows.get_mut(&entry.window) {
        if v.locks > 0 {
            v.locks -= 1;
        }
    }
    unsafe { *output = entry };
    2
}
/// Return locked page indices for a window; host force-removes/unlocks each.
/// # Safety
/// State and output must be live; output holds capacity indices.
#[no_mangle]
pub unsafe extern "C" fn fk_windows_lock_snapshot(
    w: *const Windows,
    window: i64,
    output: *mut i64,
    capacity: usize,
) -> usize {
    let w = unsafe { &*w };
    let count = w.locks.values().filter(|v| v.window == window).count();
    if capacity >= count {
        for (i, (&page, _)) in w
            .locks
            .iter()
            .filter(|(_, v)| v.window == window)
            .enumerate()
        {
            unsafe { *output.add(i) = page };
        }
    }
    count
}
/// Remove all references to one page and return its host pointer.
/// # Safety
/// State and output must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_windows_lock_force(
    w: *mut Windows,
    page: i64,
    output: *mut LockedPage,
) -> i32 {
    let w = unsafe { &mut *w };
    let Some(entry) = w.locks.remove(&page) else {
        return 0;
    };
    if let Some(v) = w.windows.get_mut(&entry.window) {
        if v.locks > 0 {
            v.locks -= 1;
        }
    }
    unsafe { *output = entry };
    1
}
/// # Safety
/// State must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_windows_lock_clear(w: *mut Windows) {
    let w = unsafe { &mut *w };
    w.locks.clear();
    for window in w.windows.values_mut() {
        window.locks = 0;
    }
}

/// Compute the safe contiguous guest-page run within one file/window.
#[no_mangle]
pub extern "C" fn fk_windows_run_count(
    page_start: i64,
    offset: i64,
    maximum: i32,
    file_size: i64,
    granularity: i64,
    direct_tail: i32,
) -> i32 {
    if maximum <= 0 {
        return 0;
    }
    let remaining = file_size.wrapping_sub(page_start);
    if remaining <= 0 {
        return 0;
    }
    let by_file = if direct_tail != 0 {
        remaining.wrapping_add(4095) / 4096
    } else {
        remaining / 4096
    };
    let window_remaining = granularity.wrapping_sub(offset);
    if by_file <= 0 || window_remaining < 4096 {
        return 0;
    }
    i64::from(maximum).min(by_file).min(window_remaining / 4096) as i32
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn lease_runs_respect_window_and_tail_geometry() {
        assert_eq!(fk_windows_run_count(0, 0, 8, 4097, 16384, 0), 1);
        assert_eq!(fk_windows_run_count(0, 0, 8, 4097, 16384, 1), 2);
        assert_eq!(fk_windows_run_count(0, 12288, 8, 20000, 16384, 1), 1);
        assert_eq!(fk_windows_run_count(8192, 0, 8, 8192, 16384, 1), 0);
    }

    #[test]
    fn lock_refs_overlap_stale_window_and_rollback() {
        unsafe {
            let state = fk_windows_new();
            let a = fk_windows_create(state, 16384, 1, 0x1000);
            let b = fk_windows_create(state, 16384, 1, 0x5000);
            assert_eq!(fk_windows_lock_run(state, 2, 2), 2);
            assert_eq!(fk_windows_lock_commit(state, 2, 2, a, 0x1000), 1);
            assert_eq!(fk_windows_lock_run(state, 2, 2), 0);
            let mut entry = LockedPage::default();
            assert_eq!(fk_windows_lock_probe(state, 2, a, &mut entry), 1);
            assert_eq!(fk_windows_lock_release(state, 2, &mut entry), 1);
            assert_eq!(fk_windows_lock_probe(state, 2, b, &mut entry), 2);
            assert_eq!((entry.window, entry.pointer), (a, 0x1000));
            assert_eq!(fk_windows_field(state, a, 2, 0, 0), 1);
            assert_eq!(fk_windows_lock_release(state, 3, &mut entry), 2);
            assert_eq!(fk_windows_field(state, a, 2, 0, 0), 0);
            fk_windows_drop(state);
        }
    }

    #[test]
    fn leases_hold_retired_windows_and_trim_respects_locks() {
        unsafe {
            let state = fk_windows_new();
            let a = fk_windows_create(state, 16384, 0, 0x1000);
            let b = fk_windows_create(state, 16384, 1, 0x5000);
            fk_windows_active(state, 0, a, 1);
            fk_windows_active(state, 16384, b, 1);
            assert_eq!(fk_windows_eligible(state, a, 1, 4096), 0);
            assert_eq!(fk_windows_eligible(state, b, 1, 4096), 1);
            let first = fk_windows_lease_add(state, 0, a);
            let second = fk_windows_lease_add(state, 0, a);
            assert_eq!(fk_windows_page_count(state), 1);
            fk_windows_field(state, b, 2, 1, 1);
            assert_eq!(
                fk_windows_active_snapshot(state, 1, std::ptr::null_mut(), 0),
                0
            );
            assert_eq!(
                fk_windows_active_snapshot(state, 2, std::ptr::null_mut(), 0),
                2
            );
            assert_eq!(fk_windows_retire(state, a), 0);
            let (mut page, mut window) = (0, 0);
            assert_eq!(
                fk_windows_lease_remove(state, first, &mut page, &mut window),
                1
            );
            assert_eq!(fk_windows_release(state, window), 0);
            assert_eq!(fk_windows_page_count(state), 1);
            assert_eq!(
                fk_windows_lease_remove(state, second, &mut page, &mut window),
                1
            );
            assert_eq!(fk_windows_release(state, window), 1);
            assert_eq!(fk_windows_page_count(state), 0);
            assert_eq!(
                fk_windows_lease_remove(state, second, &mut page, &mut window),
                0
            );
            fk_windows_remove(state, a);
            fk_windows_drop(state);
        }
    }
}
