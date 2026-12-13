//! Address-ordered VMA index. The VM owner serializes edits (including
//! multi-step splits) with guest execution. Handles and index slots share
//! ranges, including during partial trims, without retaining any CLR pointer.
use std::collections::VecDeque;
use std::sync::{
    atomic::{AtomicU64, Ordering},
    Arc, RwLock,
};

#[derive(Default)]
pub struct Range {
    start: AtomicU64,
    end: AtomicU64,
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
