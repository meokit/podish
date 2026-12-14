//! Sparse/dense guest page to managed binding-slot directory.
use std::collections::HashMap;
const PAGE: u64 = 4096;
const BLOCK: u64 = PAGE * 64;

struct Dense {
    slots: [usize; 64],
    occupied: u64,
}
impl Default for Dense {
    fn default() -> Self {
        Self {
            slots: [0; 64],
            occupied: 0,
        }
    }
}
pub struct PageIndex {
    bindings: Vec<Binding>,
    free: Vec<usize>,
    sparse: HashMap<u64, usize>,
    sparse_capacity: usize,
    dense: HashMap<u64, Dense>,
    dense_count: usize,
    candidate: u64,
    hits: usize,
    clone_reservation: bool,
}
impl PageIndex {
    fn new() -> Self {
        Self {
            bindings: Vec::new(),
            free: Vec::new(),
            sparse: HashMap::new(),
            sparse_capacity: 0,
            dense: HashMap::new(),
            dense_count: 0,
            candidate: 0,
            hits: 0,
            clone_reservation: false,
        }
    }
    fn block(page: u64) -> u64 {
        page & !(BLOCK - 1)
    }
    fn aligned(page: u64) -> bool {
        page & (PAGE - 1) == 0
    }
    fn slot(page: u64) -> usize {
        ((page % BLOCK) / PAGE) as usize
    }
    fn promote(&mut self, base: u64) {
        if self.dense.contains_key(&base) {
            return;
        }
        let mut block = Dense::default();
        for i in 0..64 {
            if let Some(value) = self.sparse.remove(&(base + i as u64 * PAGE)) {
                block.slots[i] = value;
                block.occupied |= 1 << i;
                self.dense_count += 1;
            }
        }
        self.dense.insert(base, block);
        self.hits = 0;
        if !self.clone_reservation
            && self.sparse.capacity() >= 1024
            && self.sparse.len() <= self.sparse.capacity() / 4
        {
            self.sparse.shrink_to((self.sparse.len() * 2).max(64));
            self.sparse_capacity = self.sparse.capacity();
        }
    }
    fn prepare(&mut self, page: u64) {
        let base = Self::block(page);
        if Self::aligned(page) {
            if self.dense.contains_key(&base) {
                return;
            }
            if self.candidate == base && self.hits >= 48 {
                self.promote(base);
                return;
            }
        }
        self.sparse.reserve(1);
        self.sparse_capacity = self.sparse_capacity.max(self.sparse.capacity());
    }
    fn get(&self, page: u64) -> Option<usize> {
        if Self::aligned(page) {
            if let Some(b) = self.dense.get(&Self::block(page)) {
                let slot = Self::slot(page);
                return (b.occupied & (1 << slot) != 0).then_some(b.slots[slot]);
            }
        }
        self.sparse.get(&page).copied()
    }
    fn add(&mut self, page: u64, value: usize, promote: bool) -> bool {
        let base = Self::block(page);
        if Self::aligned(page) {
            if let Some(b) = self.dense.get_mut(&base) {
                let slot = Self::slot(page);
                let bit = 1 << slot;
                if b.occupied & bit != 0 {
                    return false;
                }
                b.slots[slot] = value;
                b.occupied |= bit;
                self.dense_count += 1;
                return true;
            }
        }
        if self.sparse.contains_key(&page) {
            return false;
        }
        self.sparse.insert(page, value);
        self.sparse_capacity = self.sparse_capacity.max(self.sparse.capacity());
        if Self::aligned(page) {
            if self.candidate != base {
                self.candidate = base;
                self.hits = 1;
            } else {
                self.hits = (self.hits + 1).min(64);
            }
            if promote && self.hits >= 48 {
                self.promote(base);
            }
        }
        true
    }
    fn demote(&mut self, base: u64) {
        if let Some(b) = self.dense.remove(&base) {
            self.sparse.reserve(b.occupied.count_ones() as usize);
            self.sparse_capacity = self.sparse_capacity.max(self.sparse.capacity());
            for i in 0..64 {
                if b.occupied & (1 << i) != 0 {
                    self.sparse.insert(base + i as u64 * PAGE, b.slots[i]);
                    self.dense_count -= 1;
                }
            }
        }
    }
    fn remove(&mut self, page: u64, demote: bool) -> Option<usize> {
        let base = Self::block(page);
        if Self::aligned(page) {
            if let Some(b) = self.dense.get_mut(&base) {
                let slot = Self::slot(page);
                let bit = 1 << slot;
                if b.occupied & bit == 0 {
                    return None;
                }
                let value = b.slots[slot];
                b.occupied &= !bit;
                self.dense_count -= 1;
                if b.occupied == 0 {
                    self.dense.remove(&base);
                } else if demote && b.occupied.count_ones() <= 16 {
                    self.demote(base);
                }
                return Some(value);
            }
        }
        let result = self.sparse.remove(&page);
        if result.is_some() && Self::aligned(page) && self.candidate == base && self.hits > 0 {
            self.hits -= 1;
        }
        result
    }
    fn entries(&self) -> Vec<(u64, usize)> {
        let mut result = Vec::with_capacity(self.sparse.len() + self.dense_count);
        result.extend(self.sparse.iter().map(|(&a, &v)| (a, v)));
        for (&base, b) in &self.dense {
            for i in 0..64 {
                if b.occupied & (1 << i) != 0 {
                    result.push((base + i as u64 * PAGE, b.slots[i]));
                }
            }
        }
        result
    }
}

#[no_mangle]
pub extern "C" fn fk_page_index_new() -> *mut PageIndex {
    Box::into_raw(Box::new(PageIndex::new()))
}
/// # Safety
/// Index must be live and unused after this call.
#[no_mangle]
pub unsafe extern "C" fn fk_page_index_drop(index: *mut PageIndex) {
    if !index.is_null() {
        drop(unsafe { Box::from_raw(index) });
    }
}
/// # Safety
/// Index must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_page_index_prepare(index: *mut PageIndex, page: u64) {
    let dir = unsafe { &mut *index };
    if dir.free.is_empty() {
        dir.bindings.reserve(1);
    }
    dir.prepare(page);
}
/// # Safety
/// Index and output must be live; writers must be excluded.
#[no_mangle]
pub unsafe extern "C" fn fk_page_index_get(
    index: *const PageIndex,
    page: u64,
    output: *mut usize,
) -> i32 {
    if let Some(value) = unsafe { &*index }.get(page) {
        unsafe { *output = value };
        1
    } else {
        unsafe { *output = 0 };
        0
    }
}
/// # Safety
/// Index and output must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_page_index_remove(
    index: *mut PageIndex,
    page: u64,
    demote: i32,
    output: *mut usize,
) -> i32 {
    if let Some(value) = unsafe { &mut *index }.detach(page, demote != 0) {
        unsafe { *output = value };
        1
    } else {
        unsafe { *output = 0 };
        0
    }
}
/// # Safety
/// Index must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_page_index_boundary(index: *mut PageIndex, page: u64) {
    let index = unsafe { &mut *index };
    let base = PageIndex::block(page);
    if index
        .dense
        .get(&base)
        .is_some_and(|b| b.occupied.count_ones() <= 16)
    {
        index.demote(base);
    }
}
/// # Safety
/// Both indices must be live and distinct, with exclusive access to target.
#[no_mangle]
pub unsafe extern "C" fn fk_page_index_clone_reserve(
    target: *mut PageIndex,
    source: *const PageIndex,
) {
    let target = unsafe { &mut *target };
    let source = unsafe { &*source };
    target
        .bindings
        .reserve(source.sparse.len() + source.dense_count);
    target.sparse.reserve(source.sparse.len());
    target.sparse_capacity = target.sparse.capacity();
    target.clone_reservation = true;
    target.dense.reserve(source.dense.len());
    for &base in source.dense.keys() {
        target.dense.insert(base, Dense::default());
    }
}
/// # Safety
/// Index must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_page_index_clone_done(index: *mut PageIndex) {
    let index = unsafe { &mut *index };
    index.clone_reservation = false;
    index.dense.retain(|_, b| b.occupied != 0);
}
/// # Safety
/// Index must be live; writers must be excluded.
#[no_mangle]
pub unsafe extern "C" fn fk_page_index_stat(index: *const PageIndex, field: u32) -> usize {
    let index = unsafe { &*index };
    match field {
        0 => index.sparse.len() + index.dense_count,
        1 => index.sparse.len(),
        2 => index.sparse_capacity,
        3 => index.dense_count,
        4 => index.dense.len(),
        5 => index.dense.capacity(),
        _ => 0,
    }
}
/// # Safety
/// Index and output must be live; output must hold at least capacity entries.
#[no_mangle]
pub unsafe extern "C" fn fk_page_index_snapshot(
    index: *const PageIndex,
    output: *mut u64,
    capacity: usize,
) -> usize {
    let entries = unsafe { &*index }.entries();
    if capacity < entries.len() {
        return entries.len();
    }
    for (i, (page, _)) in entries.iter().enumerate() {
        unsafe { *output.add(i) = *page };
    }
    entries.len()
}

#[repr(C)]
pub struct PageArea {
    start: u64,
    end: u64,
}
/// # Safety
/// Index must be live and writers excluded.
#[no_mangle]
pub unsafe extern "C" fn fk_page_index_count_range(
    index: *const PageIndex,
    start: u64,
    end: u64,
) -> usize {
    if start >= end {
        return 0;
    }
    let index = unsafe { &*index };
    let mut count = index
        .sparse
        .keys()
        .filter(|&&page| page >= start && page < end)
        .count();
    for (&base, block) in &index.dense {
        let mut bits = block.occupied;
        while bits != 0 {
            let slot = bits.trailing_zeros() as u64;
            let page = base + slot * PAGE;
            count += usize::from(page >= start && page < end);
            bits &= bits - 1;
        }
    }
    count
}
/// # Safety
/// Index, areas and output must remain live; output must contain count slots,
/// areas must be sorted and disjoint, and writers must be excluded.
#[no_mangle]
pub unsafe extern "C" fn fk_page_index_count_areas(
    index: *const PageIndex,
    areas: *const PageArea,
    output: *mut i32,
    count: usize,
) {
    if count == 0 {
        return;
    }
    let index = unsafe { &*index };
    let areas = unsafe { std::slice::from_raw_parts(areas, count) };
    let output = unsafe { std::slice::from_raw_parts_mut(output, count) };
    output.fill(0);
    let mut add = |page: u64| {
        let i = areas.partition_point(|area| area.end <= page);
        if i < count && areas[i].start <= page {
            output[i] += 1;
        }
    };
    for &page in index.sparse.keys() {
        add(page);
    }
    for (&base, block) in &index.dense {
        let mut bits = block.occupied;
        while bits != 0 {
            add(base + bits.trailing_zeros() as u64 * PAGE);
            bits &= bits - 1;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn mixed_sparse_dense_operations_match_reference_map() {
        let mut index = PageIndex::new();
        let mut expected = HashMap::new();
        let mut random = 23u64;
        for _ in 0..10000 {
            random = random.wrapping_mul(6364136223846793005).wrapping_add(1);
            let page = ((random >> 24) % 160) * PAGE + if random & 8 == 0 { 1 } else { 0 };
            if random & 1 == 0 {
                let value = (random >> 32) as usize;
                let vacant = !expected.contains_key(&page);
                if vacant {
                    expected.insert(page, value);
                }
                assert_eq!(index.add(page, value, true), vacant);
            } else {
                assert_eq!(index.remove(page, true), expected.remove(&page));
            }
            assert_eq!(index.get(page), expected.get(&page).copied());
        }
        let actual: HashMap<_, _> = index.entries().into_iter().collect();
        assert_eq!(actual, expected);
    }

    #[test]
    fn dense_promote_remove_demote_and_clone() {
        let mut index = PageIndex::new();
        for i in 0..64 {
            assert!(index.add(i * PAGE, i as usize, true));
        }
        assert_eq!(index.dense_count, 64);
        assert_eq!(index.sparse.len(), 0);
        let mut child = PageIndex::new();
        unsafe {
            fk_page_index_clone_reserve(&mut child, &index);
        }
        for (page, slot) in index.entries() {
            assert!(child.add(page, slot, true));
        }
        unsafe {
            fk_page_index_clone_done(&mut child);
        }
        for i in 0..48 {
            assert_eq!(index.remove(i * PAGE, true), Some(i as usize));
        }
        assert!(index.dense.is_empty());
        assert_eq!(index.sparse.len(), 16);
        assert_eq!(child.dense_count, 64);
    }
}
#[repr(C)]
#[derive(Default, Clone, Copy, PartialEq, Eq)]
pub struct Binding {
    ptr: usize,
    slot: i32,
    generation: u32,
    index: u32,
    owner: i32,
}

impl PageIndex {
    fn next_slot(&self) -> usize {
        self.free.last().copied().unwrap_or(self.bindings.len())
    }
    fn bind(&mut self, page: u64, binding: Binding, promote: bool) -> bool {
        let slot = self.next_slot();
        if !self.add(page, slot, promote) {
            return false;
        }
        if self.free.pop().is_some() {
            self.bindings[slot] = binding;
        } else {
            self.bindings.push(binding);
        }
        true
    }
    fn detach(&mut self, page: u64, demote: bool) -> Option<usize> {
        let slot = self.remove(page, demote)?;
        self.bindings[slot] = Binding::default();
        self.free.push(slot);
        Some(slot)
    }
}

// The root array contains only managed payloads. The address space owner
// serializes inspection and publication with the corresponding MMU effects.
#[no_mangle]
pub extern "C" fn fk_page_index_slot(index: &PageIndex) -> usize {
    index.next_slot()
}

#[no_mangle]
pub extern "C" fn fk_page_index_bind(
    index: &mut PageIndex,
    page: u64,
    binding: &Binding,
    promote: i32,
) -> i32 {
    i32::from(index.bind(page, *binding, promote != 0))
}

#[no_mangle]
pub extern "C" fn fk_page_index_install(
    index: &PageIndex,
    page: u64,
    binding: &Binding,
    live: usize,
    same_runtime: i32,
    allow_replace: i32,
) -> i32 {
    if binding.ptr == 0 || binding.ptr != live {
        return 0;
    }
    let Some(slot) = index.get(page) else {
        return 1;
    };
    let existing = &index.bindings[slot];
    if same_runtime != 0
        && existing.ptr == binding.ptr
        && existing.slot == binding.slot
        && existing.generation == binding.generation
    {
        return 2;
    }
    if allow_replace != 0 {
        3
    } else {
        0
    }
}

#[no_mangle]
pub extern "C" fn fk_page_index_retire(
    preserve: i32,
    owner: i32,
    maps: i32,
    pins: i32,
    residents: i32,
) -> i32 {
    i32::from(preserve == 0 && owner == 1 && maps <= 0 && pins <= 0 && residents <= 1)
}

#[no_mangle]
pub extern "C" fn fk_page_rebuild(ptr: usize, private: usize, shared: usize) -> i32 {
    if ptr == 0 {
        0
    } else if ptr == private {
        1
    } else if ptr == shared {
        2
    } else {
        0
    }
}

// A narrow range probes the directory in place. Sparse unmaps collect only
// matching pages before mutating the index, preserving boundary demotion.
#[repr(C)]
#[derive(Default)]
pub struct Scan {
    start: u64,
    end: u64,
}
#[no_mangle]
pub extern "C" fn fk_page_index_scan(
    index: &PageIndex,
    start: u64,
    value: u64,
    release: i32,
    scan: &mut Scan,
) -> i32 {
    let count = index.sparse.len() + index.dense_count;
    if value == 0 || count == 0 {
        return 0;
    }
    let (start, end) = if release != 0 {
        (
            start & !(PAGE - 1),
            start.saturating_add(value).saturating_add(PAGE - 1) & !(PAGE - 1),
        )
    } else {
        (start, value)
    };
    if end <= start {
        return 0;
    }
    *scan = Scan { start, end };
    if (end - start) / PAGE < count as u64 + u64::from(release != 0) {
        1
    } else {
        2
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_page_index_collect(
    index: &PageIndex,
    scan: &Scan,
    output: *mut u64,
    capacity: usize,
) -> usize {
    let mut n = 0;
    let mut visit = |page: u64| {
        if page >= scan.start && page < scan.end {
            if n < capacity {
                unsafe {
                    output.add(n).write(page);
                }
            }
            n += 1;
        }
    };
    for &page in index.sparse.keys() {
        visit(page);
    }
    for (&base, block) in &index.dense {
        let mut bits = block.occupied;
        while bits != 0 {
            visit(base + u64::from(bits.trailing_zeros()) * PAGE);
            bits &= bits - 1;
        }
    }
    n
}

#[cfg(test)]
mod binding_tests {
    use super::*;
    #[test]
    fn reused_physical_addresses_require_generation_and_runtime() {
        let mut index = PageIndex::new();
        let mut b = Binding {
            ptr: 123,
            slot: 8,
            generation: 2,
            ..Default::default()
        };
        assert!(index.bind(PAGE, b, true));
        assert_eq!(fk_page_index_install(&index, PAGE, &b, 123, 1, 0), 2);
        assert_eq!(fk_page_index_install(&index, PAGE, &b, 123, 0, 0), 0);
        b.generation += 1;
        assert_eq!(fk_page_index_install(&index, PAGE, &b, 123, 1, 0), 0);
        assert_eq!(fk_page_index_install(&index, PAGE, &b, 123, 1, 1), 3);
        assert_eq!(fk_page_index_install(&index, PAGE, &b, 0, 1, 1), 0);
        assert_eq!(index.detach(PAGE, true), Some(0));
        assert!(index.bind(PAGE * 2, b, true));
        assert_eq!(index.get(PAGE * 2), Some(0));
        assert_eq!(fk_page_index_retire(0, 1, 0, 1, 1), 0);
        assert_eq!(fk_page_index_retire(0, 1, 0, 0, 1), 1);
    }
}
