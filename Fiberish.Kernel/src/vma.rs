//! Address-ordered VMA index. The VM owner serializes edits (including
//! multi-step splits) with guest execution. Handles and index slots share
//! ranges, including during partial trims, without retaining any CLR pointer.
mod backing;
mod edit;
mod fault;
mod growth;
mod layout;
mod mapping;
mod pager;
mod pin;
mod remap;
mod resident;
mod source;
mod syscall;
use std::collections::VecDeque;
use std::sync::{
    atomic::{AtomicU64, Ordering},
    Arc, Mutex, RwLock, Weak,
};

// These slot IDs are part of the native/managed ABI.
const PAGE: u64 = 4096;
const READ: u64 = 1;
const WRITE: u64 = 2;
const EXEC: u64 = 4;
const SHARED: u64 = 1;
const PRIVATE: u64 = 2;
const LOCKED: u64 = 0x2000;
const PERMS: usize = 0;
const FLAGS: usize = 1;
const DONT_FORK: usize = 4;
const WIPE_ON_FORK: usize = 6;
const LOCK_ON_FAULT: usize = 7;
const GROW_LIMIT: usize = 8;
const OFFSET: usize = 2;
const PGOFF: usize = 3;
const ZERO_START: usize = 10;
const ZERO_END: usize = 11;
const METADATA_COUNT: usize = 12;

impl Range {
    fn mapped_area(&self) -> crate::mapped_io::Area {
        crate::mapped_io::Area {
            start: self.start(),
            end: self.end(),
            pgoff: self.field(PGOFF),
            offset: self.field(OFFSET),
            flags: self.field(FLAGS) as u32,
            perms: self.field(PERMS) as u32,
        }
    }
}

#[derive(Default)]
pub struct Range {
    start: AtomicU64,
    end: AtomicU64,
    // CLR backing references remain owned by the adapter.
    metadata: [AtomicU64; METADATA_COUNT],
    labels: Mutex<Labels>,
    registrations: Mutex<Registrations>,
}
// Keep strings lossless across the CLR boundary, including empty and unset
// labels. Splits and forks share immutable storage until one fragment changes.
type Labels = [Option<Arc<[u16]>>; 2];
unsafe fn label_slice<'a>(data: *const u16, len: i32) -> Option<&'a [u16]> {
    match len {
        n if n < 0 => None,
        0 => Some(&[]),
        _ => Some(std::slice::from_raw_parts(data, len as usize)),
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_area_label(
    area: &Range,
    which: usize,
    output: *mut u16,
    capacity: i32,
) -> i32 {
    let labels = area.labels.lock().unwrap();
    let Some(Some(label)) = labels.get(which) else {
        return -1;
    };
    if !output.is_null() && capacity >= label.len() as i32 {
        std::ptr::copy_nonoverlapping(label.as_ptr(), output, label.len());
    }
    label.len() as i32
}
#[no_mangle]
pub unsafe extern "C" fn fk_area_set_label(area: &Range, which: usize, data: *const u16, len: i32) {
    let mut labels = area.labels.lock().unwrap();
    let Some(slot) = labels.get_mut(which) else {
        return;
    };
    let value = label_slice(data, len);
    if slot.as_deref() != value {
        *slot = value.map(Arc::from);
        drop(labels);
        area.changed();
    }
}
// Most ranges belong to one index. Allocate the overflow vector only if a
// range is simultaneously registered with multiple address spaces.
#[derive(Default)]
struct Registrations {
    first: Option<Registration>,
    others: Vec<Registration>,
}
struct Registration {
    generation: Weak<AtomicU64>,
    slots: usize,
}
impl Registrations {
    fn register(&mut self, generation: &Arc<AtomicU64>) {
        let weak = Arc::downgrade(generation);
        if let Some(entry) = self
            .first
            .iter_mut()
            .chain(self.others.iter_mut())
            .find(|entry| Weak::ptr_eq(&entry.generation, &weak))
        {
            entry.slots += 1;
            return;
        }
        let entry = Registration {
            generation: weak,
            slots: 1,
        };
        if self.first.is_none() {
            self.first = Some(entry);
        } else {
            self.others.push(entry);
        }
    }
    fn unregister(&mut self, generation: &Arc<AtomicU64>) {
        let weak = Arc::downgrade(generation);
        if self
            .first
            .as_ref()
            .is_some_and(|entry| Weak::ptr_eq(&entry.generation, &weak))
        {
            let entry = self.first.as_mut().unwrap();
            entry.slots -= 1;
            if entry.slots == 0 {
                self.first = self.others.pop();
            }
            return;
        }
        let pos = self
            .others
            .iter()
            .position(|entry| Weak::ptr_eq(&entry.generation, &weak))
            .expect("missing VMA index registration");
        self.others[pos].slots -= 1;
        if self.others[pos].slots == 0 {
            self.others.swap_remove(pos);
        }
    }
}
impl Range {
    fn field(&self, field: usize) -> u64 {
        self.metadata[field].load(Ordering::Acquire)
    }
    fn changed(&self) {
        self.changed_except(None);
    }
    fn changed_except(&self, skip: Option<&Arc<AtomicU64>>) {
        let registrations = self.registrations.lock().unwrap();
        for entry in registrations
            .first
            .iter()
            .chain(registrations.others.iter())
        {
            if let Some(generation) = entry.generation.upgrade() {
                if skip.is_none_or(|other| !Arc::ptr_eq(other, &generation)) {
                    generation.fetch_add(1, Ordering::Release);
                }
            }
        }
    }
    fn register(&self, generation: &Arc<AtomicU64>) {
        self.registrations.lock().unwrap().register(generation);
    }
    fn unregister(&self, generation: &Arc<AtomicU64>) {
        self.registrations.lock().unwrap().unregister(generation);
    }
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
    if area.start.swap(value, Ordering::AcqRel) != value {
        area.changed();
    }
}
#[no_mangle]
pub extern "C" fn fk_area_set_end(area: &Range, value: u64) {
    if area.end.swap(value, Ordering::AcqRel) != value {
        area.changed();
    }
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
        if slot.swap(value, Ordering::AcqRel) != value {
            area.changed();
        }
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

// Preflight one edit before the adapter changes references or attachments.
// kind 0 removes the overlap; kind 1 retains it as a separate metadata slice.
// The return value is the number of additional VMAs, or a negative error.
fn plan_edit(
    area: &Range,
    start: u64,
    end: u64,
    file_backed: i32,
    page_size: u64,
    kind: u32,
) -> i32 {
    let (old_start, old_end) = (area.start(), area.end());
    if page_size == 0 || old_start >= old_end || start >= end || kind > 1 {
        return -1;
    }
    let left = start.max(old_start);
    let right = end.min(old_end);
    if left >= right {
        return -1;
    }
    let has_left = old_start < left;
    let has_right = right < old_end;
    let extra = if kind == 0 {
        i32::from(has_left && has_right)
    } else {
        i32::from(has_left) + i32::from(has_right)
    };
    // A full removal also walks the old backing range before detaching.
    // Its exclusive page index must fit even if no fragment survives.
    let base = fk_area_get(area, PGOFF as u32);
    let pages = (old_end - old_start).div_ceil(page_size);
    if base
        .checked_add(pages)
        .is_none_or(|end_page| end_page > u32::MAX as u64)
    {
        return -2;
    }
    let advanced = if has_right {
        right
    } else if kind == 1 && has_left {
        left
    } else {
        old_start
    };
    if file_backed != 0 && advanced > old_start {
        let diff = advanced - old_start;
        if diff > i64::MAX as u64
            || (fk_area_get(area, OFFSET as u32) as i64)
                .checked_add(diff as i64)
                .is_none()
        {
            return -2;
        }
    }
    extra
}

#[derive(Default)]
pub struct Index {
    heap: Mutex<layout::Heap>,
    last_lookup: std::sync::atomic::AtomicUsize,
    refs: [backing::Count; 2],
    pins: Mutex<pin::Pins>,
    future: AtomicU64,
    pending: Mutex<pager::Pending>,
    entries: RwLock<VecDeque<Arc<Range>>>,
    generation: Arc<AtomicU64>,
}
impl Drop for Index {
    fn drop(&mut self) {
        for area in self.entries.get_mut().unwrap().drain(..) {
            area.unregister(&self.generation);
        }
    }
}
#[no_mangle]
pub extern "C" fn fk_vm_generation(index: &Index) -> u64 {
    index.generation.load(Ordering::Acquire)
}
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
    let mut entries = index.entries.write().unwrap();
    if replace != 0 {
        if !Arc::ptr_eq(&entries[slot], &range) {
            range.register(&index.generation);
            let old = std::mem::replace(&mut entries[slot], range);
            old.unregister(&index.generation);
        }
    } else {
        range.register(&index.generation);
        entries.insert(slot, range);
    }
    index.generation.fetch_add(1, Ordering::Release);
}
#[no_mangle]
pub extern "C" fn fk_vm_remove(index: &Index, slot: usize, count: usize) {
    if count == 0 {
        return;
    }
    let mut entries = index.entries.write().unwrap();
    for area in entries.drain(slot..slot + count) {
        area.unregister(&index.generation);
    }
    index.generation.fetch_add(1, Ordering::Release);
}
#[no_mangle]
pub extern "C" fn fk_vm_lower_bound(index: &Index, address: u64) -> i32 {
    index
        .entries
        .read()
        .unwrap()
        .partition_point(|area| area.start() < address) as i32
}
#[no_mangle]
pub extern "C" fn fk_vm_first_after(index: &Index, address: u64) -> i32 {
    index
        .entries
        .read()
        .unwrap()
        .partition_point(|area| area.end() <= address) as i32
}
#[no_mangle]
pub extern "C" fn fk_vm_find(index: &Index, address: u64) -> i32 {
    let entries = index.entries.read().unwrap();
    // This is a hint, never an attachment. Verify against the current index
    // while the read guard is live, even when an edit reused the same slot.
    let cached = index.last_lookup.load(Ordering::Relaxed);
    if entries
        .get(cached)
        .is_some_and(|a| a.start() <= address && address < a.end())
    {
        return cached as i32;
    }
    let i = entries.partition_point(|area| area.end() <= address);
    if i < entries.len() && entries[i].start() <= address {
        index.last_lookup.store(i, Ordering::Relaxed);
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
    window(index, start, end, first, last, false)
}

#[no_mangle]
pub extern "C" fn fk_vm_contiguous_window(
    index: &Index,
    start: u64,
    end: u64,
    first: &mut i32,
    last: &mut i32,
) -> i32 {
    window(index, start, end, first, last, true)
}

fn window(
    index: &Index,
    start: u64,
    end: u64,
    first: &mut i32,
    last: &mut i32,
    contiguous: bool,
) -> i32 {
    *first = 0;
    *last = 0;
    if start >= end {
        return 0;
    }
    let entries = index.entries.read().unwrap();
    let i = entries.partition_point(|area| area.end() <= start);
    if i == entries.len() || entries[i].start() >= end {
        return 0;
    }
    *first = i as i32;
    *last = entries.partition_point(|area| area.start() < end) as i32;
    if contiguous {
        let mut cursor = start;
        for area in entries.range(i..*last as usize) {
            if area.start() > cursor {
                return 0;
            }
            cursor = cursor.max(area.end());
        }
        return i32::from(cursor >= end);
    }
    1
}
fn gap(entries: &VecDeque<Arc<Range>>, mut top: u64, min: u64, size: u64, mask: u64) -> u64 {
    fn fit(top: u64, base: u64, size: u64, mask: u64) -> Option<u64> {
        if top <= base {
            return None;
        }
        let candidate = top.checked_sub(size)? & mask;
        (candidate >= base).then_some(candidate)
    }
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
    fn generation_tracks_index_and_attached_range_changes() {
        let index = Index::default();
        let area = Arc::new(Range::default());
        fk_area_set_start(&area, 4096);
        assert_eq!(fk_vm_generation(&index), 0);
        unsafe { fk_vm_put(&index, 0, Arc::as_ptr(&area), 0) };
        let inserted = fk_vm_generation(&index);
        assert!(inserted > 0);
        fk_area_set_start(&area, 8192);
        let edited = fk_vm_generation(&index);
        assert!(edited > inserted);
        fk_area_set_start(&area, 8192);
        assert_eq!(fk_vm_generation(&index), edited);
        fk_area_set(&area, PGOFF as u32, 1);
        assert!(fk_vm_generation(&index) > edited);
        fk_vm_remove(&index, 0, 1);
        let removed = fk_vm_generation(&index);
        fk_area_set_end(&area, 16384);
        assert_eq!(fk_vm_generation(&index), removed);
    }

    #[test]
    fn duplicate_replacement_and_multiple_indices_keep_registrations_balanced() {
        let first = Index::default();
        let second = Index::default();
        let area = Arc::new(Range::default());
        let replacement = Arc::new(Range::default());
        unsafe {
            fk_vm_put(&first, 0, Arc::as_ptr(&area), 0);
            fk_vm_put(&first, 1, Arc::as_ptr(&area), 0);
            fk_vm_put(&second, 0, Arc::as_ptr(&area), 0);
            fk_vm_put(&first, 0, Arc::as_ptr(&area), 1);
            fk_vm_put(&first, 1, Arc::as_ptr(&replacement), 1);
        }
        let (a, b) = (fk_vm_generation(&first), fk_vm_generation(&second));
        fk_area_set_start(&area, 1);
        assert_eq!(fk_vm_generation(&first), a + 1);
        assert_eq!(fk_vm_generation(&second), b + 1);
        fk_vm_remove(&first, 0, 1);
        let (a, b) = (fk_vm_generation(&first), fk_vm_generation(&second));
        fk_area_set_start(&area, 2);
        assert_eq!(fk_vm_generation(&first), a);
        assert_eq!(fk_vm_generation(&second), b + 1);
        drop(second);
        // The range can be attached again after the other index is dropped.
        unsafe {
            fk_vm_put(&first, 0, Arc::as_ptr(&area), 1);
        }
        let a = fk_vm_generation(&first);
        fk_area_set_start(&area, 3);
        assert_eq!(fk_vm_generation(&first), a + 1);
        let a = fk_vm_generation(&first);
        fk_area_set_start(&replacement, 4);
        assert_eq!(fk_vm_generation(&first), a);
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
        assert_eq!(
            fk_vm_contiguous_window(&index, base + 4096, base + 16384, &mut first, &mut last),
            0
        );
        assert_eq!((first, last), (1, 2));
        assert_eq!(
            gap(
                &index.entries.read().unwrap(),
                base + 20480,
                base,
                4096,
                mask
            ),
            base + 12288
        );
        fk_vm_remove(&index, 0, 2);
        assert_eq!(fk_vm_find(&index, base + 16384), 0);
        assert_eq!(
            gap(
                &index.entries.read().unwrap(),
                base + 20480,
                base,
                u64::MAX,
                mask
            ),
            0
        );
    }
}
