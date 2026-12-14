//! Validation and reconstruction planning for checkpoint address spaces.
use std::collections::HashSet;
pub struct RestorePlan {
    mappings: Vec<(u64, u64, usize)>,
}
pub struct PageOffsets {
    length: u64,
    private: HashSet<u64>,
    executable: HashSet<u64>,
}
#[no_mangle]
pub extern "C" fn fk_restore_mm_new() -> *mut RestorePlan {
    Box::into_raw(Box::new(RestorePlan {
        mappings: Vec::new(),
    }))
}
/// # Safety
/// Plan must be live and not used after this call.
#[no_mangle]
pub unsafe extern "C" fn fk_restore_mm_drop(plan: *mut RestorePlan) {
    if !plan.is_null() {
        drop(unsafe { Box::from_raw(plan) });
    }
}
/// # Safety
/// Plan must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_restore_mm_add(
    plan: *mut RestorePlan,
    start: u64,
    length: u64,
    index: usize,
) {
    unsafe { &mut *plan }.mappings.push((start, length, index));
}
/// Returns 0 on invalid alignment, overflow, overlap, or guest limit.
/// # Safety
/// Plan and output must be live; output has at least capacity entries.
#[no_mangle]
pub unsafe extern "C" fn fk_restore_mm_order(
    plan: *mut RestorePlan,
    limit: u64,
    output: *mut usize,
    capacity: usize,
) -> i32 {
    let plan = unsafe { &mut *plan };
    if capacity < plan.mappings.len() {
        return 0;
    }
    plan.mappings.sort_by_key(|m| m.0);
    let mut end = 0;
    for (i, &(start, length, index)) in plan.mappings.iter().enumerate() {
        if length == 0 || start & 4095 != 0 || length & 4095 != 0 || start < end {
            return 0;
        }
        let Some(next) = start.checked_add(length) else {
            return 0;
        };
        if next > limit {
            return 0;
        }
        end = next;
        unsafe { *output.add(i) = index };
    }
    1
}
#[no_mangle]
pub extern "C" fn fk_restore_pages_new(length: u64) -> *mut PageOffsets {
    Box::into_raw(Box::new(PageOffsets {
        length,
        private: HashSet::new(),
        executable: HashSet::new(),
    }))
}
/// # Safety
/// Pages must be live and not used after this call.
#[no_mangle]
pub unsafe extern "C" fn fk_restore_pages_drop(pages: *mut PageOffsets) {
    if !pages.is_null() {
        drop(unsafe { Box::from_raw(pages) });
    }
}
/// # Safety
/// Pages must be live and exclusively accessed. Private pages precede executable pages.
#[no_mangle]
pub unsafe extern "C" fn fk_restore_pages_add(
    pages: *mut PageOffsets,
    offset: u64,
    executable: i32,
) -> i32 {
    let pages = unsafe { &mut *pages };
    if offset & 4095 != 0 || offset >= pages.length {
        return 0;
    }
    if executable != 0 {
        i32::from(!pages.private.contains(&offset) && pages.executable.insert(offset))
    } else {
        i32::from(!pages.executable.contains(&offset) && pages.private.insert(offset))
    }
}
/// # Safety
/// Pages must remain live; mutation must be excluded during the call.
#[no_mangle]
pub unsafe extern "C" fn fk_restore_pages_contains(pages: *const PageOffsets, offset: u64) -> i32 {
    i32::from(unsafe { &*pages }.private.contains(&offset))
}
/// Select zero page, standalone copy, first backing installation, or backing reuse.
#[no_mangle]
pub extern "C" fn fk_restore_page_action(zero: i32, backing_id: i32, existing: i32) -> i32 {
    if zero != 0 {
        0
    } else if backing_id <= 0 {
        1
    } else if existing == 0 {
        2
    } else {
        3
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn rejects_overflow_and_out_of_bounds_ranges() {
        unsafe {
            let p = fk_restore_mm_new();
            fk_restore_mm_add(p, !4095u64, 4096, 0);
            let mut order = [0usize; 1];
            assert_eq!(fk_restore_mm_order(p, u64::MAX, order.as_mut_ptr(), 1), 0);
            fk_restore_mm_drop(p);
            let p = fk_restore_mm_new();
            fk_restore_mm_add(p, 8192, 8192, 0);
            assert_eq!(fk_restore_mm_order(p, 12288, order.as_mut_ptr(), 1), 0);
            fk_restore_mm_drop(p);
        }
    }

    #[test]
    fn ordering_validation_and_page_identity() {
        unsafe {
            let p = fk_restore_mm_new();
            fk_restore_mm_add(p, 8192, 4096, 0);
            fk_restore_mm_add(p, 0, 4096, 1);
            let mut order = [0usize; 2];
            assert_eq!(fk_restore_mm_order(p, 16384, order.as_mut_ptr(), 2), 1);
            assert_eq!(order, [1, 0]);
            fk_restore_mm_add(p, 0, 4096, 2);
            let mut three = [0usize; 3];
            assert_eq!(fk_restore_mm_order(p, 16384, three.as_mut_ptr(), 3), 0);
            fk_restore_mm_drop(p);
            let pages = fk_restore_pages_new(8192);
            assert_eq!(fk_restore_pages_add(pages, 0, 0), 1);
            assert_eq!(fk_restore_pages_add(pages, 0, 1), 0);
            assert_eq!(fk_restore_pages_add(pages, 4096, 1), 1);
            assert_eq!(fk_restore_pages_add(pages, 4096, 1), 0);
            assert_eq!(fk_restore_pages_add(pages, 8192, 0), 0);
            fk_restore_pages_drop(pages);
        }
        assert_eq!(fk_restore_page_action(1, 0, 0), 0);
        assert_eq!(fk_restore_page_action(0, 0, 0), 1);
        assert_eq!(fk_restore_page_action(0, 4, 0), 2);
        assert_eq!(fk_restore_page_action(0, 4, 1), 3);
    }
}
