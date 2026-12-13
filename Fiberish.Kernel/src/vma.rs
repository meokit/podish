//! Address-ordered VMA index. The VM owner serializes edits (including
//! multi-step splits) with guest execution. Handles and index slots share
//! ranges, including during partial trims, without retaining any CLR pointer.
use std::collections::VecDeque;
use std::sync::{
    atomic::{AtomicU64, Ordering},
    Arc, RwLock,
};

// These slot IDs are part of the native/managed ABI.
const OFFSET: usize = 2;
const PGOFF: usize = 3;
const ZERO_START: usize = 10;
const ZERO_END: usize = 11;
const METADATA_COUNT: usize = 12;
const UNMAP_HEAD: u32 = 0;
const UNMAP_TAIL: u32 = 1;
const UNMAP_MIDDLE: u32 = 2;

#[derive(Default)]
pub struct Range {
    start: AtomicU64,
    end: AtomicU64,
    // CLR backing references remain owned by the adapter.
    metadata: [AtomicU64; METADATA_COUNT],
}
impl Range {
    fn start(&self) -> u64 {
        self.start.load(Ordering::Acquire)
    }
    fn end(&self) -> u64 {
        self.end.load(Ordering::Acquire)
    }
}

#[no_mangle]
pub extern "C" fn fk_area_new() -> *const Range {
    Arc::into_raw(Arc::new(Range::default()))
}
#[no_mangle]
pub unsafe extern "C" fn fk_area_drop(ptr: *const Range) {
    drop(Arc::from_raw(ptr));
}
#[no_mangle]
pub extern "C" fn fk_area_start(area: &Range) -> u64 {
    area.start()
}
#[no_mangle]
pub extern "C" fn fk_area_end(area: &Range) -> u64 {
    area.end()
}
#[no_mangle]
pub extern "C" fn fk_area_set_start(area: &Range, value: u64) {
    area.start.store(value, Ordering::Release)
}
#[no_mangle]
pub extern "C" fn fk_area_set_end(area: &Range, value: u64) {
    area.end.store(value, Ordering::Release)
}

#[no_mangle]
pub extern "C" fn fk_area_get(area: &Range, field: u32) -> u64 {
    area.metadata
        .get(field as usize)
        .map_or(0, |v| v.load(Ordering::Acquire))
}
#[no_mangle]
pub extern "C" fn fk_area_set(area: &Range, field: u32, value: u64) {
    if let Some(slot) = area.metadata.get(field as usize) {
        slot.store(value, Ordering::Release);
    }
}
#[no_mangle]
pub extern "C" fn fk_area_trim_zero(area: &Range) {
    let (start, end) = (area.start(), area.end());
    let (zero_start, zero_end) = (
        fk_area_get(area, ZERO_START as u32),
        fk_area_get(area, ZERO_END as u32),
    );
    let (zero_start, zero_end) = if zero_start < zero_end && start < end {
        (zero_start.max(start), zero_end.min(end))
    } else {
        (0, 0)
    };
    let (zero_start, zero_end) = if zero_start < zero_end {
        (zero_start, zero_end)
    } else {
        (0, 0)
    };
    fk_area_set(area, ZERO_START as u32, zero_start);
    fk_area_set(area, ZERO_END as u32, zero_end);
}

// Copy from the original range before either end is trimmed.
#[no_mangle]
pub extern "C" fn fk_area_copy_subrange(
    area: &Range,
    sibling: &Range,
    start: u64,
    end: u64,
    file_backed: i32,
    page_size: u64,
) -> i32 {
    if std::ptr::eq(area, sibling)
        || start < area.start()
        || end > area.end()
        || start >= end
        || page_size == 0
    {
        return -1;
    }
    let diff = start - area.start();
    let Some(page) = fk_area_get(area, PGOFF as u32).checked_add(diff / page_size) else {
        return -2;
    };
    if page > u32::MAX as u64 {
        return -2;
    }
    for i in 0..METADATA_COUNT {
        fk_area_set(sibling, i as u32, fk_area_get(area, i as u32));
    }
    fk_area_set_start(sibling, start);
    fk_area_set_end(sibling, end);
    let offset = if file_backed != 0 {
        fk_area_get(area, OFFSET as u32).wrapping_add(diff)
    } else {
        0
    };
    fk_area_set(sibling, OFFSET as u32, offset);
    fk_area_set(sibling, PGOFF as u32, page);
    fk_area_trim_zero(sibling);
    0
}

// The owner serializes this transition with index edits and guest execution.
// 0 removes the head, 1 removes the tail, 2 removes the middle and fills
// `sibling`. A failed page-index calculation leaves both ranges untouched.
#[no_mangle]
pub extern "C" fn fk_area_unmap_part(
    area: &Range,
    sibling: &Range,
    remove_start: u64,
    remove_end: u64,
    file_backed: i32,
    page_size: u64,
    operation: u32,
) -> i32 {
    let (start, end) = (area.start(), area.end());
    let valid = match operation {
        UNMAP_HEAD => remove_start <= start && start < remove_end && remove_end < end,
        UNMAP_TAIL => start < remove_start && remove_start < end && remove_end >= end,
        UNMAP_MIDDLE => {
            start < remove_start
                && remove_start < remove_end
                && remove_end < end
                && !std::ptr::eq(area, sibling)
        }
        _ => false,
    };
    if !valid || page_size == 0 {
        return -1;
    }
    let mut metadata = [0; METADATA_COUNT];
    for (i, value) in metadata.iter_mut().enumerate() {
        *value = fk_area_get(area, i as u32);
    }
    if operation != UNMAP_TAIL {
        let diff = remove_end - start;
        let Some(page) = metadata[PGOFF].checked_add(diff / page_size) else {
            return -2;
        };
        if page > u32::MAX as u64 {
            return -2;
        }
        let offset = if file_backed != 0 {
            metadata[OFFSET].wrapping_add(diff)
        } else if operation == UNMAP_MIDDLE {
            0
        } else {
            metadata[OFFSET]
        };
        if operation == UNMAP_MIDDLE {
            for (i, value) in metadata.iter().enumerate() {
                fk_area_set(sibling, i as u32, *value);
            }
            fk_area_set_start(sibling, remove_end);
            fk_area_set_end(sibling, end);
            fk_area_set(sibling, OFFSET as u32, offset);
            fk_area_set(sibling, PGOFF as u32, page);
            fk_area_trim_zero(sibling);
        } else {
            fk_area_set_start(area, remove_end);
            fk_area_set(area, OFFSET as u32, offset);
            fk_area_set(area, PGOFF as u32, page);
        }
    }
    if operation != UNMAP_HEAD {
        fk_area_set_end(area, remove_start);
    }
    fk_area_trim_zero(area);
    0
}

type Index = RwLock<VecDeque<Arc<Range>>>;
#[no_mangle]
pub extern "C" fn fk_vm_new() -> *mut Index {
    Box::into_raw(Box::default())
}
#[no_mangle]
pub unsafe extern "C" fn fk_vm_drop(ptr: *mut Index) {
    drop(Box::from_raw(ptr));
}
#[no_mangle]
pub unsafe extern "C" fn fk_vm_put(index: &Index, slot: usize, ptr: *const Range, replace: i32) {
    // The incoming SafeHandle keeps the original Arc alive through this call.
    Arc::increment_strong_count(ptr);
    let range = Arc::from_raw(ptr);
    let mut entries = index.write().unwrap();
    if replace != 0 {
        entries[slot] = range;
    } else {
        entries.insert(slot, range);
    }
}
#[no_mangle]
pub extern "C" fn fk_vm_remove(index: &Index, slot: usize, count: usize) {
    index.write().unwrap().drain(slot..slot + count);
}
#[no_mangle]
pub extern "C" fn fk_vm_lower_bound(index: &Index, address: u64) -> i32 {
    index
        .read()
        .unwrap()
        .partition_point(|area| area.start() < address) as i32
}
#[no_mangle]
pub extern "C" fn fk_vm_first_after(index: &Index, address: u64) -> i32 {
    index
        .read()
        .unwrap()
        .partition_point(|area| area.end() <= address) as i32
}
#[no_mangle]
pub extern "C" fn fk_vm_find(index: &Index, address: u64) -> i32 {
    let entries = index.read().unwrap();
    let i = entries.partition_point(|area| area.end() <= address);
    if i < entries.len() && entries[i].start() <= address {
        i as i32
    } else {
        -1
    }
}
#[no_mangle]
pub extern "C" fn fk_vm_window(
    index: &Index,
    start: u64,
    end: u64,
    first: &mut i32,
    last: &mut i32,
) -> i32 {
    *first = 0;
    *last = 0;
    if start >= end {
        return 0;
    }
    let entries = index.read().unwrap();
    let i = entries.partition_point(|area| area.end() <= start);
    if i == entries.len() || entries[i].start() >= end {
        return 0;
    }
    *first = i as i32;
    *last = entries.partition_point(|area| area.start() < end) as i32;
    1
}
#[no_mangle]
pub extern "C" fn fk_vm_gap(index: &Index, mut top: u64, min: u64, size: u64, mask: u64) -> u64 {
    fn fit(top: u64, base: u64, size: u64, mask: u64) -> Option<u64> {
        if top <= base {
            return None;
        }
        let candidate = top.checked_sub(size)? & mask;
        (candidate >= base).then_some(candidate)
    }
    let entries = index.read().unwrap();
    let limit = entries.partition_point(|area| area.start() < top);
    for area in entries.range(..limit).rev() {
        if area.start() >= top {
            continue;
        }
        if area.end() <= min {
            break;
        }
        if let Some(candidate) = fit(top, area.end(), size, mask) {
            return candidate;
        }
        top = area.start().max(min);
    }
    fit(top, min, size, mask).unwrap_or(0)
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn subrange_copy_offsets_and_page_limit() {
        let source = Range::default();
        let sibling = Range::default();
        fk_area_set_start(&source, 4096);
        fk_area_set_end(&source, 4 * 4096);
        assert_eq!(
            fk_area_copy_subrange(&source, &sibling, 4096, 5 * 4096, 1, 4096),
            -1
        );
        assert_eq!(sibling.end(), 0);
        fk_area_set(&source, OFFSET as u32, 8192);
        fk_area_set(&source, PGOFF as u32, u32::MAX as u64 - 1);
        fk_area_set(&source, ZERO_START as u32, 4096);
        fk_area_set(&source, ZERO_END as u32, 4 * 4096);
        assert_eq!(
            fk_area_copy_subrange(&source, &sibling, 2 * 4096, 3 * 4096, 1, 4096),
            0
        );
        assert_eq!(fk_area_get(&sibling, OFFSET as u32), 3 * 4096);
        assert_eq!(fk_area_get(&sibling, PGOFF as u32), u32::MAX as u64);
        assert_eq!(
            (
                fk_area_get(&sibling, ZERO_START as u32),
                fk_area_get(&sibling, ZERO_END as u32)
            ),
            (2 * 4096, 3 * 4096)
        );
        assert_eq!(
            fk_area_copy_subrange(&source, &sibling, 3 * 4096, 4 * 4096, 0, 4096),
            -2
        );
        assert_eq!((sibling.start(), sibling.end()), (2 * 4096, 3 * 4096));
        fk_area_set(&source, PGOFF as u32, 0);
        assert_eq!(
            fk_area_copy_subrange(&source, &sibling, 3 * 4096, 4 * 4096, 0, 4096),
            0
        );
        assert_eq!(
            (
                fk_area_get(&sibling, OFFSET as u32),
                fk_area_get(&sibling, PGOFF as u32)
            ),
            (0, 2)
        );
    }
    #[test]
    fn unmap_split_and_trims_preserve_metadata() {
        let area = Range::default();
        let sibling = Range::default();
        fk_area_set_start(&area, 4096);
        fk_area_set_end(&area, 8 * 4096);
        for (field, value) in [
            (0, 7),
            (1, 2),
            (2, 8192),
            (3, 9),
            (4, 1),
            (8, 99),
            (10, 5000),
            (11, 7 * 4096),
        ] {
            fk_area_set(&area, field, value);
        }
        assert_eq!(
            fk_area_unmap_part(&area, &sibling, 3 * 4096, 4 * 4096, 1, 4096, 2),
            0
        );
        assert_eq!((area.start(), area.end()), (4096, 3 * 4096));
        assert_eq!((sibling.start(), sibling.end()), (4 * 4096, 8 * 4096));
        assert_eq!(
            (fk_area_get(&sibling, 2), fk_area_get(&sibling, 3)),
            (5 * 4096, 12)
        );
        assert_eq!(
            (
                fk_area_get(&sibling, 0),
                fk_area_get(&sibling, 4),
                fk_area_get(&sibling, 8)
            ),
            (7, 1, 99)
        );
        assert_eq!(
            (fk_area_get(&area, 10), fk_area_get(&area, 11)),
            (5000, 3 * 4096)
        );
        assert_eq!(
            (fk_area_get(&sibling, 10), fk_area_get(&sibling, 11)),
            (4 * 4096, 7 * 4096)
        );
        assert_eq!(
            fk_area_unmap_part(&sibling, &sibling, 4 * 4096, 5 * 4096, 1, 4096, 0),
            0
        );
        assert_eq!(
            (
                sibling.start(),
                fk_area_get(&sibling, 2),
                fk_area_get(&sibling, 3)
            ),
            (5 * 4096, 6 * 4096, 13)
        );
        assert_eq!(
            fk_area_unmap_part(&sibling, &sibling, 6 * 4096, 9 * 4096, 1, 4096, 1),
            0
        );
        assert_eq!(
            (sibling.end(), fk_area_get(&sibling, 11)),
            (6 * 4096, 6 * 4096)
        );
    }

    #[test]
    fn unmap_anonymous_and_page_index_overflow() {
        let area = Range::default();
        let sibling = Range::default();
        fk_area_set_start(&area, 0);
        fk_area_set_end(&area, 4 * 4096);
        fk_area_set(&area, 2, 777);
        fk_area_set(&area, 3, u32::MAX as u64);
        assert_eq!(
            fk_area_unmap_part(&area, &sibling, 4096, 2 * 4096, 0, 4096, 2),
            -2
        );
        assert_eq!((area.start(), area.end(), sibling.end()), (0, 4 * 4096, 0));
        fk_area_set(&area, 3, 0);
        assert_eq!(
            fk_area_unmap_part(&area, &sibling, 4096, 2 * 4096, 0, 4096, 2),
            0
        );
        assert_eq!(fk_area_get(&sibling, 2), 0);
        assert_eq!(fk_area_get(&area, 2), 777);
        assert_eq!(
            fk_area_unmap_part(&sibling, &sibling, 2 * 4096, 3 * 4096, 0, 4096, 0),
            0
        );
        assert_eq!(fk_area_get(&sibling, 2), 0);
    }
    #[test]
    fn metadata_and_synthetic_zero_trimming() {
        let area = Range::default();
        for field in 0..12 {
            fk_area_set(&area, field, u64::MAX - u64::from(field));
            assert_eq!(fk_area_get(&area, field), u64::MAX - u64::from(field));
        }
        fk_area_set(&area, 12, 1);
        assert_eq!(fk_area_get(&area, 12), 0);
        fk_area_set_start(&area, 100);
        fk_area_set_end(&area, 200);
        for (from, to, expected) in [
            (50, 150, (100, 150)),
            (150, 250, (150, 200)),
            (50, 250, (100, 200)),
            (201, 300, (0, 0)),
            (120, 120, (0, 0)),
        ] {
            fk_area_set(&area, 10, from);
            fk_area_set(&area, 11, to);
            fk_area_trim_zero(&area);
            assert_eq!((fk_area_get(&area, 10), fk_area_get(&area, 11)), expected);
        }
        fk_area_set_start(&area, 200);
        fk_area_set(&area, 10, 100);
        fk_area_set(&area, 11, 200);
        fk_area_trim_zero(&area);
        assert_eq!((fk_area_get(&area, 10), fk_area_get(&area, 11)), (0, 0));
    }
    #[test]
    fn trims_and_detached_handles() {
        let index = Index::default();
        let base = 1u64 << 46;
        let mask = !4095;
        for i in 0..3 {
            let area = Arc::new(Range::default());
            let start = base + i * 8192;
            fk_area_set_start(&area, start);
            fk_area_set_end(&area, start + 4096);
            unsafe {
                fk_vm_put(&index, i as usize, Arc::as_ptr(&area), 0);
            }
            if i == 1 {
                fk_area_set_start(&area, start + 1);
            }
        }
        assert_eq!(fk_vm_find(&index, base + 8192), -1);
        assert_eq!(fk_vm_find(&index, base + 8193), 1);
        let (mut first, mut last) = (0, 0);
        assert_eq!(
            fk_vm_window(&index, base + 4096, base + 16384, &mut first, &mut last),
            1
        );
        assert_eq!((first, last), (1, 2));
        assert_eq!(
            fk_vm_gap(&index, base + 20480, base, 4096, mask),
            base + 12288
        );
        fk_vm_remove(&index, 0, 2);
        assert_eq!(fk_vm_find(&index, base + 16384), 0);
        assert_eq!(fk_vm_gap(&index, base + 20480, base, u64::MAX, mask), 0);
    }
}
