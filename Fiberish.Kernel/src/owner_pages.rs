//! Resident owner page directory. Values are managed payload-slot IDs.
use std::collections::HashMap;
use std::sync::{
    atomic::{AtomicI32, Ordering},
    Mutex,
};
#[derive(Default)]
struct Slots {
    by_page: HashMap<u32, usize>,
    free: Vec<usize>,
}

impl Slots {
    fn insert(&mut self, page: u32) -> usize {
        let slot = self.free.pop().unwrap_or(self.by_page.len());
        self.by_page.insert(page, slot);
        slot
    }

    fn remove(&mut self, page: u32) -> Option<usize> {
        let slot = self.by_page.remove(&page)?;
        self.free.push(slot);
        Some(slot)
    }
}

pub struct OwnerPages {
    map: Mutex<Slots>,
    published: AtomicI32,
}
#[no_mangle]
pub extern "C" fn fk_owner_pages_new() -> *mut OwnerPages {
    Box::into_raw(Box::new(OwnerPages {
        map: Mutex::default(),
        published: AtomicI32::new(0),
    }))
}
/// # Safety
/// The directory must be live and not used after this call.
#[no_mangle]
pub unsafe extern "C" fn fk_owner_pages_drop(pages: *mut OwnerPages) {
    if !pages.is_null() {
        drop(unsafe { Box::from_raw(pages) });
    }
}
/// # Safety
/// The directory must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_owner_pages_reserve(pages: *mut OwnerPages, total: usize) {
    let mut map = unsafe { &*pages }.map.lock().unwrap();
    let current = map.by_page.len();
    if total > current {
        map.by_page.reserve(total - current);
        let free = map.free.len();
        map.free.reserve(total.saturating_sub(free));
    }
}
/// # Safety
/// The directory must be live and the caller must hold its payload gate.
#[no_mangle]
pub unsafe extern "C" fn fk_owner_pages_put(pages: *const OwnerPages, page: u32) -> isize {
    let mut map = unsafe { &*pages }.map.lock().unwrap();
    if map.by_page.contains_key(&page) {
        return -1;
    }
    map.insert(page) as isize
}

/// Plan under both payload gates, commit only after the host owner transfer
/// succeeded. A conflict never displaces a resident or consumes a payload slot.
/// # Safety
/// Both directories must remain live. Their payload gates must remain held
/// from the successful probe to commit, including for moves within one owner.
#[no_mangle]
pub unsafe extern "C" fn fk_owner_pages_move(
    source: *const OwnerPages,
    from: u32,
    dest: *const OwnerPages,
    to: u32,
    commit: i32,
) -> isize {
    let mut src = unsafe { &*source }.map.lock().unwrap();
    let Some(&slot) = src.by_page.get(&from) else {
        return -1;
    };
    if source == dest {
        if from == to {
            return slot as isize;
        }
        if src.by_page.contains_key(&to) {
            return -1;
        }
        if commit != 0 {
            src.by_page.remove(&from);
            src.by_page.insert(to, slot);
        }
        return slot as isize;
    }
    let mut dst = unsafe { &*dest }.map.lock().unwrap();
    if dst.by_page.contains_key(&to) {
        return -1;
    }
    if commit == 0 {
        return slot as isize;
    }
    let target = dst.insert(to);
    src.remove(from);
    target as isize
}
/// # Safety
/// The directory and output must be live; writers must be excluded.
#[no_mangle]
pub unsafe extern "C" fn fk_owner_pages_get(
    pages: *const OwnerPages,
    page: u32,
    output: *mut usize,
) -> i32 {
    if let Some(&slot) = unsafe { &*pages }.map.lock().unwrap().by_page.get(&page) {
        unsafe { *output = slot };
        1
    } else {
        unsafe { *output = 0 };
        0
    }
}
/// # Safety
/// The directory and output must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_owner_pages_remove(
    pages: *mut OwnerPages,
    page: u32,
    output: *mut usize,
) -> i32 {
    if let Some(slot) = unsafe { &*pages }.map.lock().unwrap().remove(page) {
        unsafe { *output = slot };
        1
    } else {
        unsafe { *output = 0 };
        0
    }
}
/// # Safety
/// The directory must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_owner_pages_clear(pages: *mut OwnerPages) {
    let mut slots = unsafe { &*pages }.map.lock().unwrap();
    slots.by_page.clear();
    slots.free.clear();
}
/// # Safety
/// The directory must be live; writers must be excluded.
#[no_mangle]
pub unsafe extern "C" fn fk_owner_pages_count(pages: *const OwnerPages) -> usize {
    unsafe { &*pages }.map.lock().unwrap().by_page.len()
}
/// # Safety
/// The directory and output must be live; output must hold capacity u32s.
#[no_mangle]
pub unsafe extern "C" fn fk_owner_pages_snapshot(
    pages: *const OwnerPages,
    start: u32,
    end: u64,
    output: *mut u32,
    capacity: usize,
) -> usize {
    let slots = unsafe { &*pages }.map.lock().unwrap();
    let map = &slots.by_page;
    let mut count = 0;
    let end = end.min(u32::MAX as u64 + 1);
    if end.saturating_sub(start as u64) <= map.len() as u64 {
        for page in start as u64..end {
            if map.contains_key(&(page as u32)) {
                if count < capacity {
                    unsafe { *output.add(count) = page as u32 };
                }
                count += 1;
            }
        }
    } else {
        for &page in map.keys() {
            if page >= start && (page as u64) < end {
                if count < capacity {
                    unsafe { *output.add(count) = page };
                }
                count += 1;
            }
        }
    }
    count
}
/// # Safety
/// The directory must be live; writers must be excluded.
#[no_mangle]
pub unsafe extern "C" fn fk_owner_pages_leading_absent(
    pages: *const OwnerPages,
    start: u32,
    end: u32,
) -> u64 {
    if end < start {
        return 0;
    }
    let slots = unsafe { &*pages }.map.lock().unwrap();
    let map = &slots.by_page;
    let length = end as u64 - start as u64 + 1;
    if length <= map.len() as u64 {
        for page in start as u64..=end as u64 {
            if map.contains_key(&(page as u32)) {
                return page - start as u64;
            }
        }
        return length;
    }
    let first = map
        .keys()
        .copied()
        .filter(|&p| p >= start && p <= end)
        .min();
    first.map_or(length, |p| p as u64 - start as u64)
}
/// # Safety
/// The directory must be live; writers must be excluded.
#[no_mangle]
pub unsafe extern "C" fn fk_owner_pages_count_range(
    pages: *const OwnerPages,
    start: u32,
    end: u32,
) -> usize {
    if start >= end {
        return 0;
    }
    unsafe { &*pages }
        .map
        .lock()
        .unwrap()
        .by_page
        .keys()
        .filter(|&&p| p >= start && p < end)
        .count()
}
/// # Safety
/// The directory must be live; its owner gate must be held while this
/// eligibility result is used to remove the page.
#[no_mangle]
pub unsafe extern "C" fn fk_owner_pages_can_evict(
    pages: *const OwnerPages,
    page: u32,
    dirty: i32,
    mappings: i32,
    pins: i32,
    residents: i32,
) -> i32 {
    i32::from(
        unsafe { &*pages }
            .map
            .lock()
            .unwrap()
            .by_page
            .contains_key(&page)
            && dirty == 0
            && mappings <= 0
            && pins <= 0
            && residents <= 1,
    )
}
/// # Safety
/// The directory must remain live during the call.
#[no_mangle]
pub unsafe extern "C" fn fk_owner_pages_published(pages: *const OwnerPages) -> i32 {
    unsafe { &*pages }.published.load(Ordering::SeqCst)
}
/// # Safety
/// The directory must remain live during the call.
#[no_mangle]
pub unsafe extern "C" fn fk_owner_pages_publish_delta(pages: *const OwnerPages, delta: i32) -> i32 {
    unsafe { &*pages }
        .published
        .fetch_add(delta, Ordering::SeqCst)
        + delta
}
/// Immutable resident read lease. All methods run under the managed gate;
/// host pin/unpin and condition-variable waits remain managed effects.
#[derive(Default)]
pub struct ReadLease {
    readers: u32,
    retired: bool,
    retirement_pin: bool,
}
#[no_mangle]
pub extern "C" fn fk_owner_read_lease_new() -> *mut ReadLease {
    Box::into_raw(Box::new(ReadLease::default()))
}
/// # Safety
/// The lease must be live and no longer used after this call.
#[no_mangle]
pub unsafe extern "C" fn fk_owner_read_lease_drop(lease: *mut ReadLease) {
    if !lease.is_null() {
        drop(unsafe { Box::from_raw(lease) });
    }
}
/// # Safety
/// The lease must be live and exclusively accessed under its owner gate.
#[no_mangle]
pub unsafe extern "C" fn fk_owner_read_lease_borrow(lease: *mut ReadLease, allowed: i32) -> i32 {
    let lease = unsafe { &mut *lease };
    if lease.retired || allowed == 0 {
        return 0;
    }
    lease.readers += 1;
    1
}
/// Returns bit 0 when the final retired reader must wake waiters and bit 1
/// when its retirement pin must be released.
/// # Safety
/// The lease must be live and exclusively accessed under its owner gate.
#[no_mangle]
pub unsafe extern "C" fn fk_owner_read_lease_return(lease: *mut ReadLease) -> i32 {
    let lease = unsafe { &mut *lease };
    if lease.readers == 0 {
        return -1;
    }
    lease.readers -= 1;
    if lease.readers != 0 || !lease.retired {
        return 0;
    }
    let result = 1 | if lease.retirement_pin { 2 } else { 0 };
    lease.retirement_pin = false;
    result
}
/// # Safety
/// The lease must be live and exclusively accessed under its owner gate.
#[no_mangle]
pub unsafe extern "C" fn fk_owner_read_lease_try_evict(lease: *mut ReadLease) -> i32 {
    let lease = unsafe { &mut *lease };
    if lease.readers != 0 {
        return 0;
    }
    lease.retired = true;
    1
}
/// Returns -1 if already retired, 1 if a backing pin is needed, otherwise 0.
/// # Safety
/// The lease must be live and exclusively accessed under its owner gate.
#[no_mangle]
pub unsafe extern "C" fn fk_owner_read_lease_retire_plan(lease: *const ReadLease) -> i32 {
    let lease = unsafe { &*lease };
    if lease.retired {
        -1
    } else {
        i32::from(lease.readers != 0)
    }
}
/// # Safety
/// The lease must be live and exclusively accessed under its owner gate.
#[no_mangle]
pub unsafe extern "C" fn fk_owner_read_lease_retire(lease: *mut ReadLease, pinned: i32) -> u32 {
    let lease = unsafe { &mut *lease };
    lease.retired = true;
    if pinned != 0 {
        lease.retirement_pin = true;
    }
    lease.readers
}
/// # Safety
/// The lease must be live and exclusively accessed under its owner gate.
#[no_mangle]
pub unsafe extern "C" fn fk_owner_read_lease_readers(lease: *const ReadLease) -> u32 {
    unsafe { &*lease }.readers
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn read_retirement_preserves_pin_until_last_borrower() {
        unsafe {
            let lease = fk_owner_read_lease_new();
            assert_eq!(fk_owner_read_lease_borrow(lease, 1), 1);
            assert_eq!(fk_owner_read_lease_borrow(lease, 1), 1);
            assert_eq!(fk_owner_read_lease_try_evict(lease), 0);
            assert_eq!(fk_owner_read_lease_retire_plan(lease), 1);
            assert_eq!(fk_owner_read_lease_retire(lease, 1), 2);
            assert_eq!(fk_owner_read_lease_borrow(lease, 1), 0);
            assert_eq!(fk_owner_read_lease_return(lease), 0);
            fk_owner_read_lease_retire(lease, 0);
            assert_eq!(fk_owner_read_lease_return(lease), 3);
            assert_eq!(fk_owner_read_lease_return(lease), -1);
            fk_owner_read_lease_drop(lease);
        }
    }

    #[test]
    fn published_resident_count_is_atomic() {
        let pages = OwnerPages {
            map: Mutex::default(),
            published: AtomicI32::new(0),
        };
        std::thread::scope(|scope| {
            for _ in 0..4 {
                scope.spawn(|| {
                    for _ in 0..1000 {
                        unsafe {
                            fk_owner_pages_publish_delta(&pages, 1);
                        }
                    }
                });
            }
        });
        assert_eq!(unsafe { fk_owner_pages_published(&pages) }, 4000);
        assert_eq!(unsafe { fk_owner_pages_publish_delta(&pages, -4000) }, 0);
    }

    #[test]
    fn page_slots_range_and_absent_boundaries() {
        unsafe {
            let p = fk_owner_pages_new();
            assert_eq!(fk_owner_pages_put(p, 1), 0);
            assert_eq!(fk_owner_pages_put(p, 1), -1);
            assert_eq!(fk_owner_pages_put(p, u32::MAX), 1);
            assert_eq!(
                fk_owner_pages_leading_absent(p, 2, u32::MAX),
                u32::MAX as u64 - 2
            );
            assert_eq!(fk_owner_pages_count_range(p, 0, 2), 1);
            let mut indices = [0u32; 2];
            assert_eq!(
                fk_owner_pages_snapshot(p, 2, u32::MAX as u64 + 1, indices.as_mut_ptr(), 2),
                1
            );
            assert_eq!(indices[0], u32::MAX);
            assert_eq!(fk_owner_pages_leading_absent(p, 1, 1), 0);
            assert_eq!(fk_owner_pages_leading_absent(p, 2, 2), 1);
            assert_eq!(fk_owner_pages_can_evict(p, 1, 0, 0, 0, 1), 1);
            assert_eq!(fk_owner_pages_can_evict(p, 1, 1, 0, 0, 1), 0);
            assert_eq!(fk_owner_pages_can_evict(p, 1, 0, 1, 0, 1), 0);
            assert_eq!(fk_owner_pages_can_evict(p, 1, 0, 0, 1, 1), 0);
            assert_eq!(fk_owner_pages_can_evict(p, 1, 0, 0, 0, 2), 0);
            let mut slot = 0;
            assert_eq!(fk_owner_pages_remove(p, 1, &mut slot), 1);
            assert_eq!(slot, 0);
            assert_eq!(fk_owner_pages_put(p, 3), 0);
            let dest = fk_owner_pages_new();
            assert_eq!(fk_owner_pages_put(dest, 8), 0);
            assert_eq!(fk_owner_pages_move(p, 3, dest, 8, 1), -1);
            assert_eq!(fk_owner_pages_move(p, 3, dest, 9, 0), 0);
            assert_eq!(fk_owner_pages_count(p), 2);
            assert_eq!(fk_owner_pages_move(p, 3, dest, 9, 1), 1);
            assert_eq!(fk_owner_pages_count(p), 1);
            assert_eq!(fk_owner_pages_move(dest, 9, dest, 10, 1), 1);
            assert_eq!(fk_owner_pages_move(dest, 10, dest, 8, 1), -1);
            assert_eq!(fk_owner_pages_put(p, 4), 0);
            fk_owner_pages_drop(dest);
            fk_owner_pages_drop(p);
        }
    }
}
