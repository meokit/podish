//! Allocation and occupancy state for one backing-memory segment.

pub struct PageSegment {
    bitmap: Vec<u64>,
    owners: Vec<u8>,
    host_live: Vec<u32>,
    pages: usize,
    host_span: usize,
    hint: usize,
}

impl PageSegment {
    fn new(pages: usize, host_span: usize) -> Self {
        Self {
            bitmap: vec![0; pages.div_ceil(64)],
            owners: vec![0; pages],
            host_live: vec![0; pages.div_ceil(host_span)],
            pages,
            host_span,
            hint: 0,
        }
    }

    fn allocate(&mut self, owner: u8) -> Option<usize> {
        if owner == 0 {
            return None;
        }
        for offset in 0..self.bitmap.len() {
            let word = (self.hint + offset) % self.bitmap.len();
            let available = !self.bitmap[word];
            if available == 0 {
                continue;
            }
            let page = word * 64 + available.trailing_zeros() as usize;
            if page >= self.pages {
                continue;
            }
            self.bitmap[word] |= 1u64 << (page % 64);
            self.owners[page] = owner;
            self.host_live[page / self.host_span] += 1;
            self.hint = if self.bitmap[word] == u64::MAX {
                (word + 1) % self.bitmap.len()
            } else {
                word
            };
            return Some(page);
        }
        None
    }

    fn release(&mut self, page: usize, owner: u8) -> Option<bool> {
        if page >= self.pages || self.bitmap[page / 64] & (1u64 << (page % 64)) == 0 {
            return None;
        }
        if self.owners[page] != owner {
            return None;
        }
        self.owners[page] = 0;
        self.bitmap[page / 64] &= !(1u64 << (page % 64));
        self.hint = page / 64;
        let count = &mut self.host_live[page / self.host_span];
        *count -= 1;
        Some(*count == 0)
    }
}

#[no_mangle]
pub extern "C" fn fk_page_segment_new(pages: usize, host_span: usize) -> *mut PageSegment {
    if pages == 0 || host_span == 0 {
        return std::ptr::null_mut();
    }
    Box::into_raw(Box::new(PageSegment::new(pages, host_span)))
}

/// # Safety
/// The pointer must be a live segment returned by `fk_page_segment_new` and
/// must not be used again after this call.
#[no_mangle]
pub unsafe extern "C" fn fk_page_segment_drop(segment: *mut PageSegment) {
    if !segment.is_null() {
        drop(unsafe { Box::from_raw(segment) });
    }
}

/// # Safety
/// The pointer must be a live segment, accessed exclusively for this call.
#[no_mangle]
pub unsafe extern "C" fn fk_page_segment_allocate(segment: *mut PageSegment, owner: u8) -> i32 {
    unsafe { segment.as_mut() }
        .and_then(|s| s.allocate(owner))
        .map_or(-1, |p| p as i32)
}

/// Returns -1 for an invalid or unallocated page, otherwise 1 if its host
/// page became empty or 0 if other guest pages still occupy it.
/// # Safety
/// The pointer must be a live segment, accessed exclusively for this call.
#[no_mangle]
pub unsafe extern "C" fn fk_page_segment_release(
    segment: *mut PageSegment,
    page: usize,
    owner: u8,
) -> i32 {
    unsafe { segment.as_mut() }
        .and_then(|s| s.release(page, owner))
        .map_or(-1, i32::from)
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct BackingExtent {
    start: usize,
    length: i32,
}
#[derive(Default)]
struct BackingRunState {
    logical: Vec<BackingExtent>,
    sorted: Vec<BackingExtent>,
    finished: bool,
    sweep: bool,
    released: bool,
}
pub struct BackingRun(std::sync::Mutex<BackingRunState>);
#[no_mangle]
pub extern "C" fn fk_backing_run_new() -> *mut BackingRun {
    Box::into_raw(Box::new(BackingRun(std::sync::Mutex::new(
        BackingRunState::default(),
    ))))
}
/// # Safety
/// Run must be live and not used after this call.
#[no_mangle]
pub unsafe extern "C" fn fk_backing_run_drop(run: *mut BackingRun) {
    if !run.is_null() {
        drop(unsafe { Box::from_raw(run) });
    }
}
/// Adds a page if its generation, backing, ownership and address agree.
/// # Safety
/// Run must remain live throughout the call.
#[no_mangle]
pub unsafe extern "C" fn fk_backing_run_add(
    run: *const BackingRun,
    pointer: usize,
    live: i32,
    anonymous: i32,
    pooled: i32,
    maps: i32,
    owners: i32,
    matching: i32,
    same_segment: i32,
) -> i32 {
    if pointer == 0
        || live == 0
        || anonymous == 0
        || pooled == 0
        || maps != 1
        || owners != 1
        || matching == 0
        || pointer.checked_add(4096).is_none()
    {
        return 0;
    }
    let mut state = unsafe { &*run }.0.lock().unwrap();
    if state.finished {
        return 0;
    }
    if let Some(last) = state.logical.last_mut() {
        if same_segment != 0 && last.start.checked_add(last.length as usize) == Some(pointer) {
            let Some(length) = last.length.checked_add(4096) else {
                return 0;
            };
            last.length = length;
            return 1;
        }
    }
    state.logical.push(BackingExtent {
        start: pointer,
        length: 4096,
    });
    1
}
/// # Safety
/// Run must remain live throughout the call.
#[no_mangle]
pub unsafe extern "C" fn fk_backing_run_finish(run: *const BackingRun) -> i32 {
    let mut state = unsafe { &*run }.0.lock().unwrap();
    if state.finished || state.logical.is_empty() {
        return 0;
    }
    let mut sorted = state.logical.clone();
    sorted.sort_unstable_by_key(|e| e.start);
    if sorted
        .windows(2)
        .any(|pair| pair[0].start + pair[0].length as usize > pair[1].start)
    {
        return 0;
    }
    state.sorted = sorted;
    state.finished = true;
    1
}
/// # Safety
/// Run and output must be live; output has capacity extents.
#[no_mangle]
pub unsafe extern "C" fn fk_backing_run_snapshot(
    run: *const BackingRun,
    sorted: i32,
    output: *mut BackingExtent,
    capacity: usize,
) -> usize {
    let state = unsafe { &*run }.0.lock().unwrap();
    let extents = if sorted != 0 {
        &state.sorted
    } else {
        &state.logical
    };
    if capacity >= extents.len() && !extents.is_empty() {
        unsafe { std::ptr::copy_nonoverlapping(extents.as_ptr(), output, extents.len()) };
    }
    extents.len()
}
/// # Safety
/// Run must remain live throughout the call.
#[no_mangle]
pub unsafe extern "C" fn fk_backing_run_contains(run: *const BackingRun, pointer: usize) -> i32 {
    let state = unsafe { &*run }.0.lock().unwrap();
    let index = state
        .sorted
        .partition_point(|extent| extent.start <= pointer);
    i32::from(
        index != 0
            && pointer < state.sorted[index - 1].start + state.sorted[index - 1].length as usize,
    )
}
/// # Safety
/// Run must remain live throughout the call.
#[no_mangle]
pub unsafe extern "C" fn fk_backing_run_sweep(run: *const BackingRun) {
    unsafe { &*run }.0.lock().unwrap().sweep = true;
}
/// # Safety
/// Run must remain live throughout the call.
#[no_mangle]
pub unsafe extern "C" fn fk_backing_run_released(run: *const BackingRun) -> i32 {
    i32::from(unsafe { &*run }.0.lock().unwrap().released)
}
/// Returns 1 if released without sweep, 2 if sweep is needed, or 0 if already released.
/// # Safety
/// Run must remain live throughout the call.
#[no_mangle]
pub unsafe extern "C" fn fk_backing_run_release(run: *const BackingRun) -> i32 {
    let mut state = unsafe { &*run }.0.lock().unwrap();
    if state.released {
        return 0;
    }
    state.released = true;
    if state.sweep {
        2
    } else {
        1
    }
}

#[cfg(test)]
mod tests {
    use super::PageSegment;
    #[test]
    fn allocation_reuse_and_host_page_reclaim() {
        let mut s = PageSegment::new(130, 4);
        let pages: Vec<_> = (0..130).map(|_| s.allocate(1).unwrap()).collect();
        assert_eq!(s.allocate(1), None);
        assert_eq!(s.release(pages[1], 2), None);
        assert_eq!(s.release(pages[1], 1), Some(false));
        assert_eq!(s.release(pages[1], 1), None);
        assert_eq!(s.allocate(1), Some(pages[1]));
        for page in &pages[0..3] {
            assert_eq!(s.release(*page, 1), Some(false));
        }
        assert_eq!(s.release(pages[3], 1), Some(true));
        assert_eq!(s.release(130, 1), None);
    }
}

/// Segment selection order mirrors the pool's swap-remove policy. Calls are
/// serialized by the pool gate, including registration and segment teardown.
pub struct PageDirectory {
    non_full: Vec<u64>,
    positions: std::collections::HashMap<u64, usize>,
    allocated: [[i64; 5]; 2],
    freed: [[i64; 5]; 2],
    anonymous: i64,
}

#[no_mangle]
pub extern "C" fn fk_page_directory_new() -> *mut PageDirectory {
    Box::into_raw(Box::new(PageDirectory {
        non_full: Vec::new(),
        positions: std::collections::HashMap::new(),
        allocated: [[0; 5]; 2],
        freed: [[0; 5]; 2],
        anonymous: 0,
    }))
}

/// # Safety
/// The pointer must be a live directory and not used after this call.
#[no_mangle]
pub unsafe extern "C" fn fk_page_directory_drop(directory: *mut PageDirectory) {
    if !directory.is_null() {
        drop(unsafe { Box::from_raw(directory) });
    }
}

/// # Safety
/// The directory must be valid and exclusively accessed for this call.
#[no_mangle]
pub unsafe extern "C" fn fk_page_directory_add(directory: *mut PageDirectory, id: u64) {
    let d = unsafe { &mut *directory };
    if d.positions.contains_key(&id) {
        return;
    }
    d.positions.insert(id, d.non_full.len());
    d.non_full.push(id);
}

/// # Safety
/// The directory must be valid and exclusively accessed for this call.
#[no_mangle]
pub unsafe extern "C" fn fk_page_directory_remove(directory: *mut PageDirectory, id: u64) {
    let d = unsafe { &mut *directory };
    if let Some(index) = d.positions.remove(&id) {
        d.non_full.swap_remove(index);
        if let Some(swapped) = d.non_full.get(index) {
            d.positions.insert(*swapped, index);
        }
    }
}

/// # Safety
/// The directory must be valid and exclusively accessed for this call.
#[no_mangle]
pub unsafe extern "C" fn fk_page_directory_last(directory: *const PageDirectory) -> u64 {
    unsafe { &*directory }.non_full.last().copied().unwrap_or(0)
}

/// # Safety
/// The directory must be valid and exclusively accessed for this call.
#[no_mangle]
pub unsafe extern "C" fn fk_page_directory_count(directory: *const PageDirectory) -> usize {
    unsafe { &*directory }.non_full.len()
}

#[cfg(test)]
mod directory_tests {
    use super::*;
    #[test]
    fn selection_and_swap_remove() {
        unsafe {
            let d = fk_page_directory_new();
            assert_eq!(fk_page_directory_account(d, 1, 2, 1, 0), 0);
            assert_eq!(fk_page_directory_anonymous(d), 1);
            assert_eq!(fk_page_directory_stat(d, 0, 1, 0), 1);
            assert_eq!(fk_page_directory_stat(d, 1, 2, 0), 1);
            assert_eq!(fk_page_directory_account(d, 1, 2, 1, 1), 0);
            assert_eq!(fk_page_directory_anonymous(d), 0);
            assert_eq!(fk_page_directory_stat(d, 0, 1, 1), 1);
            assert_eq!(fk_page_directory_account(d, 5, 0, 0, 0), -1);
            fk_page_directory_add(d, 1);
            fk_page_directory_add(d, 2);
            fk_page_directory_add(d, 3);
            fk_page_directory_add(d, 3);
            assert_eq!(fk_page_directory_count(d), 3);
            fk_page_directory_remove(d, 1);
            assert_eq!(fk_page_directory_last(d), 2);
            fk_page_directory_remove(d, 3);
            assert_eq!(fk_page_directory_last(d), 2);
            fk_page_directory_remove(d, 2);
            assert_eq!(fk_page_directory_last(d), 0);
            fk_page_directory_drop(d);
        }
    }
}

/// # Safety
/// The directory must be valid and exclusively accessed for this call.
#[no_mangle]
pub unsafe extern "C" fn fk_page_directory_account(
    directory: *mut PageDirectory,
    class: usize,
    source: usize,
    anonymous: i32,
    release: i32,
) -> i32 {
    let d = unsafe { &mut *directory };
    if class >= 5 || source >= 4 {
        return -1;
    }
    let counts = if release == 0 {
        &mut d.allocated
    } else {
        &mut d.freed
    };
    counts[0][class] += 1;
    counts[1][source] += 1;
    if anonymous != 0 {
        d.anonymous += if release == 0 { 1 } else { -1 };
    }
    0
}

/// # Safety
/// The directory must be valid and exclusively accessed for this call.
#[no_mangle]
pub unsafe extern "C" fn fk_page_directory_stat(
    directory: *const PageDirectory,
    kind: usize,
    index: usize,
    released: i32,
) -> i64 {
    let d = unsafe { &*directory };
    if released == 0 {
        d.allocated[kind][index]
    } else {
        d.freed[kind][index]
    }
}

/// # Safety
/// The directory must be valid and exclusively accessed for this call.
#[no_mangle]
pub unsafe extern "C" fn fk_page_directory_anonymous(directory: *const PageDirectory) -> i64 {
    unsafe { &*directory }.anonymous
}

/// # Safety
/// The directory must be valid and exclusively accessed for this call.
#[no_mangle]
pub unsafe extern "C" fn fk_page_directory_clear(directory: *mut PageDirectory) {
    let d = unsafe { &mut *directory };
    d.non_full.clear();
    d.positions.clear();
}

/// Reference state is shared with lock-free mapping updates. Ownership and pin
/// mutations are serialized by the managed slot gate; mapping updates are not.
#[derive(Default)]
struct PageCoherence {
    writers: i32,
    single: usize,
    single_refs: i32,
    many: Option<std::collections::HashMap<usize, i32>>,
    applied: Option<(i32, usize)>,
}
impl PageCoherence {
    fn exec_count(&self) -> usize {
        self.many
            .as_ref()
            .map_or(usize::from(self.single_refs > 0), |m| m.len())
    }
    fn desired(&self) -> (i32, usize) {
        if self.writers == 0 {
            (1, 0)
        } else {
            match self.exec_count() {
                0 => (2, 0),
                1 => (4, self.single),
                _ => (3, 0),
            }
        }
    }
    fn add_exec(&mut self, id: usize) {
        if let Some(many) = self.many.as_mut() {
            *many.entry(id).or_default() += 1;
            return;
        }
        if self.single_refs == 0 {
            self.single = id;
            self.single_refs = 1;
        } else if self.single == id {
            self.single_refs += 1;
        } else {
            let mut many = std::collections::HashMap::new();
            many.insert(self.single, self.single_refs);
            many.insert(id, 1);
            self.single = 0;
            self.single_refs = 0;
            self.many = Some(many);
        }
    }
    fn remove_exec(&mut self, id: usize) {
        if let Some(many) = self.many.as_mut() {
            if let Some(count) = many.get_mut(&id) {
                *count -= 1;
                if *count <= 0 {
                    many.remove(&id);
                }
            }
            if many.len() == 1 {
                let (&remaining, &count) = many.iter().next().unwrap();
                self.single = remaining;
                self.single_refs = count;
                self.many = None;
            } else if many.is_empty() {
                self.single = 0;
                self.single_refs = 0;
                self.many = None;
            }
        } else if self.single_refs > 0 && self.single == id {
            self.single_refs -= 1;
            if self.single_refs == 0 {
                self.single = 0;
            }
        }
    }
}
pub struct PageReferences {
    counts: [std::sync::atomic::AtomicI32; 3],
    flags: std::sync::atomic::AtomicU8,
    owner: std::sync::Mutex<Option<(u64, u32, u32)>>,
    coherence: std::sync::Mutex<PageCoherence>,
    coherence_writers: std::sync::atomic::AtomicI32,
    coherence_execs: std::sync::atomic::AtomicI32,
}

#[no_mangle]
pub extern "C" fn fk_page_refs_new() -> *mut PageReferences {
    Box::into_raw(Box::new(PageReferences {
        counts: std::array::from_fn(|_| std::sync::atomic::AtomicI32::new(0)),
        flags: std::sync::atomic::AtomicU8::new(0),
        owner: std::sync::Mutex::new(None),
        coherence: std::sync::Mutex::new(PageCoherence::default()),
        coherence_writers: std::sync::atomic::AtomicI32::new(0),
        coherence_execs: std::sync::atomic::AtomicI32::new(0),
    }))
}
/// # Safety
/// State must be live. The host page gate serializes role changes.
#[no_mangle]
pub unsafe extern "C" fn fk_page_coherence_update(
    state: *const PageReferences,
    identity: usize,
    old: i32,
    new: i32,
) -> i32 {
    let state = unsafe { &*state };
    let (old_write, new_write) = (old & 2 != 0, new & 2 != 0);
    let (old_exec, new_exec) = (old & 4 != 0, new & 4 != 0);
    if old_write == new_write && old_exec == new_exec {
        return 0;
    }
    let mut summary = state.coherence.lock().unwrap();
    if old_write != new_write {
        if new_write {
            summary.writers += 1;
        } else if summary.writers > 0 {
            summary.writers -= 1;
        }
    }
    if old_exec != new_exec {
        if new_exec {
            summary.add_exec(identity);
        } else {
            summary.remove_exec(identity);
        }
    }
    summary.applied = None;
    state
        .coherence_writers
        .store(summary.writers, std::sync::atomic::Ordering::Release);
    state.coherence_execs.store(
        summary.exec_count() as i32,
        std::sync::atomic::Ordering::Release,
    );
    1
}
/// # Safety
/// State must remain live for the call.
#[no_mangle]
pub unsafe extern "C" fn fk_page_coherence_count(state: *const PageReferences, kind: i32) -> i32 {
    let s = unsafe { &*state };
    if kind == 0 {
        s.coherence_writers
            .load(std::sync::atomic::Ordering::Acquire)
    } else {
        s.coherence_execs.load(std::sync::atomic::Ordering::Acquire)
    }
}
/// # Safety
/// State and outputs must remain live for the call.
#[no_mangle]
pub unsafe extern "C" fn fk_page_coherence_exec(
    state: *const PageReferences,
    count: *mut i32,
    identity: *mut usize,
) {
    let summary = unsafe { &*state }.coherence.lock().unwrap();
    unsafe {
        *count = summary.exec_count() as i32;
        *identity = summary.single;
    }
}
/// Returns 0 for no writers, 1 for unchanged policy, 2 when host writer pages
/// must be scanned. Policy is committed only after the matching scan finishes.
/// # Safety
/// State and outputs must remain live for the call.
#[no_mangle]
pub unsafe extern "C" fn fk_page_coherence_plan(
    state: *const PageReferences,
    kind: *mut i32,
    identity: *mut usize,
) -> i32 {
    let mut summary = unsafe { &*state }.coherence.lock().unwrap();
    let desired = summary.desired();
    unsafe {
        *kind = desired.0;
        *identity = desired.1;
    }
    if desired.0 == 1 {
        summary.applied = Some(desired);
        0
    } else if summary.applied == Some(desired) {
        1
    } else {
        2
    }
}
/// # Safety
/// State must remain live for the call.
#[no_mangle]
pub unsafe extern "C" fn fk_page_coherence_commit(
    state: *const PageReferences,
    kind: i32,
    identity: usize,
) -> i32 {
    let mut summary = unsafe { &*state }.coherence.lock().unwrap();
    if summary.desired() != (kind, identity) {
        return 0;
    }
    summary.applied = Some((kind, identity));
    1
}
/// Bind a resident owner. Returns 1 for first binding, 2 for another
/// matching resident, and -1 for a different owner.
/// # Safety
/// State must be live; caller holds the host page gate.
#[no_mangle]
pub unsafe extern "C" fn fk_page_owner_bind(
    state: *const PageReferences,
    id: u64,
    index: u32,
    kind: u32,
) -> i32 {
    let state = unsafe { &*state };
    let mut owner = state.owner.lock().unwrap();
    let key = (id, index, kind);
    let result = match *owner {
        None => {
            *owner = Some(key);
            1
        }
        Some(current) if current == key => 2,
        _ => return -1,
    };
    state.counts[2].fetch_add(1, std::sync::atomic::Ordering::SeqCst);
    result
}
/// Returns 1 for a matching owner, 0 for no owner, and -1 for mismatch.
/// # Safety
/// State must be live; caller holds the host page gate.
#[no_mangle]
pub unsafe extern "C" fn fk_page_owner_matches(
    state: *const PageReferences,
    id: u64,
    index: u32,
    kind: u32,
) -> i32 {
    match *unsafe { &*state }.owner.lock().unwrap() {
        None => 0,
        Some(key) if key == (id, index, kind) => 1,
        _ => -1,
    }
}
/// Unbind matching owner; 1 means the last owner was removed, 2 means another
/// resident remains, 0 means no owner, -1 means the owner changed.
/// # Safety
/// State must be live; caller holds the host page gate.
#[no_mangle]
pub unsafe extern "C" fn fk_page_owner_unbind(
    state: *const PageReferences,
    id: u64,
    index: u32,
    kind: u32,
) -> i32 {
    let state = unsafe { &*state };
    let mut owner = state.owner.lock().unwrap();
    match *owner {
        None => return 0,
        Some(key) if key != (id, index, kind) => return -1,
        _ => {}
    }
    let count = &state.counts[2];
    if count.load(std::sync::atomic::Ordering::SeqCst) > 0 {
        count.fetch_sub(1, std::sync::atomic::Ordering::SeqCst);
    }
    if count.load(std::sync::atomic::Ordering::SeqCst) == 0 {
        *owner = None;
        1
    } else {
        2
    }
}
/// Returns -1 for a mismatched old owner, 0 when a COW copy is needed,
/// 1 when unchanged, and 2 when the new root should be published.
/// # Safety
/// State must be live; caller holds the host page gate.
#[no_mangle]
pub unsafe extern "C" fn fk_page_owner_transfer(
    state: *const PageReferences,
    old_id: u64,
    old_index: u32,
    old_kind: u32,
    new_id: u64,
    new_index: u32,
    new_kind: u32,
) -> i32 {
    let state = unsafe { &*state };
    let mut owner = state.owner.lock().unwrap();
    let new = (new_id, new_index, new_kind);
    match *owner {
        None => {
            *owner = Some(new);
            state.counts[2].store(1, std::sync::atomic::Ordering::SeqCst);
            2
        }
        Some(current) if current != (old_id, old_index, old_kind) => -1,
        Some(current) if current == new => 1,
        Some(_) if state.counts[2].load(std::sync::atomic::Ordering::SeqCst) <= 1 => {
            *owner = Some(new);
            2
        }
        Some(_) => 0,
    }
}
/// # Safety
/// The state must remain live and bit must be one of 1, 2 or 4.
#[no_mangle]
pub unsafe extern "C" fn fk_page_refs_flag(state: *const PageReferences, bit: u8) -> i32 {
    i32::from(
        unsafe { &*state }
            .flags
            .load(std::sync::atomic::Ordering::SeqCst)
            & bit
            != 0,
    )
}
/// # Safety
/// The state must remain live and bit must be one of 1, 2 or 4.
#[no_mangle]
pub unsafe extern "C" fn fk_page_refs_set_flag(state: *const PageReferences, bit: u8, value: i32) {
    let flags = &unsafe { &*state }.flags;
    if value != 0 {
        flags.fetch_or(bit, std::sync::atomic::Ordering::SeqCst);
    } else {
        flags.fetch_and(!bit, std::sync::atomic::Ordering::SeqCst);
    }
}
/// # Safety
/// The state must be live and no calls may use it after this call.
#[no_mangle]
pub unsafe extern "C" fn fk_page_refs_drop(state: *mut PageReferences) {
    if !state.is_null() {
        drop(unsafe { Box::from_raw(state) });
    }
}
/// # Safety
/// The state must remain live during the call and kind must be less than 3.
#[no_mangle]
pub unsafe extern "C" fn fk_page_refs_get(state: *const PageReferences, kind: usize) -> i32 {
    unsafe { &*state }.counts[kind].load(std::sync::atomic::Ordering::SeqCst)
}
/// # Safety
/// The state must remain live during the call and kind must be less than 3.
#[no_mangle]
pub unsafe extern "C" fn fk_page_refs_set(state: *const PageReferences, kind: usize, value: i32) {
    unsafe { &*state }.counts[kind].store(value, std::sync::atomic::Ordering::SeqCst);
}
/// # Safety
/// The state must remain live during the call and kind must be less than 3.
#[no_mangle]
pub unsafe extern "C" fn fk_page_refs_add(
    state: *const PageReferences,
    kind: usize,
    delta: i32,
) -> i32 {
    unsafe { &*state }.counts[kind].fetch_add(delta, std::sync::atomic::Ordering::SeqCst) + delta
}
/// # Safety
/// The state must remain live during the call. Caller holds the slot gate.
#[no_mangle]
pub unsafe extern "C" fn fk_page_refs_unpin(state: *const PageReferences, has_owner: i32) -> i32 {
    let s = unsafe { &*state };
    if s.counts[1].load(std::sync::atomic::Ordering::SeqCst) > 0 {
        s.counts[1].fetch_sub(1, std::sync::atomic::Ordering::SeqCst);
    }
    i32::from(
        has_owner == 0
            && s.counts
                .iter()
                .all(|v| v.load(std::sync::atomic::Ordering::SeqCst) == 0),
    )
}
/// # Safety
/// The state must remain live during the call. Caller holds the slot gate.
#[no_mangle]
pub unsafe extern "C" fn fk_page_refs_removable(
    state: *const PageReferences,
    has_owner: i32,
) -> i32 {
    let s = unsafe { &*state };
    i32::from(
        has_owner == 0
            && s.counts
                .iter()
                .all(|v| v.load(std::sync::atomic::Ordering::SeqCst) <= 0),
    )
}
/// # Safety
/// The state must remain live during the call. Caller holds the slot gate.
#[no_mangle]
pub unsafe extern "C" fn fk_page_refs_unbind(state: *const PageReferences) -> i32 {
    let s = unsafe { &*state };
    if s.counts[2].load(std::sync::atomic::Ordering::SeqCst) > 0 {
        s.counts[2].fetch_sub(1, std::sync::atomic::Ordering::SeqCst);
    }
    s.counts[2].load(std::sync::atomic::Ordering::SeqCst)
}

#[cfg(test)]
mod reference_tests {
    use super::*;
    #[test]
    fn mapping_reference_updates_are_atomic() {
        let state = PageReferences {
            counts: std::array::from_fn(|_| std::sync::atomic::AtomicI32::new(0)),
            flags: std::sync::atomic::AtomicU8::new(0),
            owner: std::sync::Mutex::new(None),
            coherence: std::sync::Mutex::new(PageCoherence::default()),
            coherence_writers: std::sync::atomic::AtomicI32::new(0),
            coherence_execs: std::sync::atomic::AtomicI32::new(0),
        };
        std::thread::scope(|scope| {
            for _ in 0..8 {
                scope.spawn(|| {
                    for _ in 0..1000 {
                        unsafe {
                            fk_page_refs_add(&state, 0, 1);
                        }
                    }
                });
            }
        });
        assert_eq!(unsafe { fk_page_refs_get(&state, 0) }, 8000);
    }

    #[test]
    fn coherence_tracks_exec_aliases_and_rejects_stale_scan() {
        unsafe {
            let p = fk_page_refs_new();
            let (mut kind, mut id) = (0, 0);
            assert_eq!(fk_page_coherence_plan(p, &mut kind, &mut id), 0);
            assert_eq!(kind, 1);
            assert_eq!(fk_page_coherence_update(p, 10, 0, 2), 1);
            assert_eq!(fk_page_coherence_plan(p, &mut kind, &mut id), 2);
            assert_eq!((kind, id), (2, 0));
            assert_eq!(fk_page_coherence_commit(p, kind, id), 1);
            assert_eq!(fk_page_coherence_plan(p, &mut kind, &mut id), 1);
            assert_eq!(fk_page_coherence_update(p, 10, 0, 4), 1);
            assert_eq!(fk_page_coherence_update(p, 10, 0, 4), 1);
            assert_eq!(fk_page_coherence_plan(p, &mut kind, &mut id), 2);
            assert_eq!((kind, id), (4, 10));
            assert_eq!(fk_page_coherence_update(p, 20, 0, 4), 1);
            assert_eq!(fk_page_coherence_commit(p, kind, id), 0);
            assert_eq!(fk_page_coherence_plan(p, &mut kind, &mut id), 2);
            assert_eq!(kind, 3);
            assert_eq!(fk_page_coherence_update(p, 20, 4, 0), 1);
            assert_eq!(fk_page_coherence_update(p, 10, 4, 0), 1);
            assert_eq!(fk_page_coherence_plan(p, &mut kind, &mut id), 2);
            assert_eq!((kind, id), (4, 10));
            assert_eq!(fk_page_coherence_update(p, 10, 4, 0), 1);
            assert_eq!(fk_page_coherence_count(p, 1), 0);
            fk_page_refs_drop(p);
        }
    }

    #[test]
    fn owner_roots_reject_conflicts_and_require_cow_for_shared_residents() {
        unsafe {
            let page = fk_page_refs_new();
            assert_eq!(fk_page_owner_bind(page, 10, 4, 1), 1);
            assert_eq!(fk_page_owner_bind(page, 10, 4, 1), 2);
            assert_eq!(fk_page_owner_bind(page, 11, 4, 1), -1);
            assert_eq!(fk_page_owner_matches(page, 10, 4, 1), 1);
            assert_eq!(fk_page_owner_transfer(page, 10, 4, 1, 11, 4, 1), 0);
            assert_eq!(fk_page_owner_unbind(page, 11, 4, 1), -1);
            assert_eq!(fk_page_owner_unbind(page, 10, 4, 1), 2);
            assert_eq!(fk_page_owner_transfer(page, 10, 4, 1, 11, 4, 1), 2);
            assert_eq!(fk_page_owner_matches(page, 10, 4, 1), -1);
            assert_eq!(fk_page_owner_unbind(page, 11, 4, 1), 1);
            assert_eq!(fk_page_owner_matches(page, 11, 4, 1), 0);
            fk_page_refs_drop(page);
        }
    }

    #[test]
    fn references_control_unpin_unbind_and_removal() {
        unsafe {
            let r = fk_page_refs_new();
            fk_page_refs_set_flag(r, 1, 1);
            fk_page_refs_set_flag(r, 2, 1);
            fk_page_refs_set_flag(r, 1, 0);
            assert_eq!(fk_page_refs_flag(r, 1), 0);
            assert_eq!(fk_page_refs_flag(r, 2), 1);
            assert_eq!(fk_page_refs_removable(r, 0), 1);
            assert_eq!(fk_page_refs_add(r, 2, 2), 2);
            assert_eq!(fk_page_refs_add(r, 0, 1), 1);
            assert_eq!(fk_page_refs_add(r, 1, 1), 1);
            assert_eq!(fk_page_refs_unpin(r, 1), 0);
            assert_eq!(fk_page_refs_unbind(r), 1);
            assert_eq!(fk_page_refs_unbind(r), 0);
            assert_eq!(fk_page_refs_removable(r, 0), 0);
            assert_eq!(fk_page_refs_add(r, 0, -1), 0);
            assert_eq!(fk_page_refs_removable(r, 1), 0);
            assert_eq!(fk_page_refs_unpin(r, 0), 1);
            fk_page_refs_drop(r);
        }
    }
}

/// # Safety
/// The state must remain live during the call. Caller holds the slot gate.
#[no_mangle]
pub unsafe extern "C" fn fk_page_refs_transferable(state: *const PageReferences) -> i32 {
    i32::from(unsafe { &*state }.counts[2].load(std::sync::atomic::Ordering::SeqCst) <= 1)
}

pub struct AliasIndex(std::collections::HashMap<(u64, u64), i32>);
#[no_mangle]
pub extern "C" fn fk_alias_index_new() -> *mut AliasIndex {
    Box::into_raw(Box::new(AliasIndex(std::collections::HashMap::new())))
}
/// # Safety
/// The index must be live and not used after this call.
#[no_mangle]
pub unsafe extern "C" fn fk_alias_index_drop(index: *mut AliasIndex) {
    if !index.is_null() {
        drop(unsafe { Box::from_raw(index) });
    }
}
/// # Safety
/// The index must be live and exclusively accessed for this call.
#[no_mangle]
pub unsafe extern "C" fn fk_alias_index_put(
    index: *mut AliasIndex,
    mm: u64,
    vma: u64,
    value: i32,
    replace: i32,
) -> i32 {
    use std::collections::hash_map::Entry;
    match unsafe { &mut *index }.0.entry((mm, vma)) {
        Entry::Occupied(mut e) => {
            if replace == 0 {
                return 0;
            }
            e.insert(value);
        }
        Entry::Vacant(e) => {
            e.insert(value);
        }
    }
    1
}
/// # Safety
/// The index and output must be live; access to the index must be serialized.
#[no_mangle]
pub unsafe extern "C" fn fk_alias_index_get(
    index: *const AliasIndex,
    mm: u64,
    vma: u64,
    output: *mut i32,
) -> i32 {
    if let Some(value) = unsafe { &*index }.0.get(&(mm, vma)) {
        unsafe {
            *output = *value;
        }
        1
    } else {
        0
    }
}
/// # Safety
/// The index and output must be live and the index exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_alias_index_remove(
    index: *mut AliasIndex,
    mm: u64,
    vma: u64,
    output: *mut i32,
) -> i32 {
    if let Some(value) = unsafe { &mut *index }.0.remove(&(mm, vma)) {
        unsafe {
            *output = value;
        }
        1
    } else {
        0
    }
}

/// Inline index for the common one-to-four reverse-map aliases. The managed
/// bucket embeds this value, so the native index needs no heap allocation.
#[repr(C)]
#[derive(Default)]
pub struct SmallAliasIndex {
    mm: [u64; 4],
    vma: [u64; 4],
    count: u32,
}
/// # Safety
/// Index must be live and exclusively accessed under the owner gate.
#[no_mangle]
pub unsafe extern "C" fn fk_alias_small_clear(index: *mut SmallAliasIndex) {
    *unsafe { &mut *index } = SmallAliasIndex::default();
}
/// # Safety
/// Index must be live and exclusively accessed under the owner gate.
#[no_mangle]
pub unsafe extern "C" fn fk_alias_small_add(index: *mut SmallAliasIndex, mm: u64, vma: u64) -> i32 {
    let index = unsafe { &mut *index };
    let slot = index.count as usize;
    if slot >= 4 {
        return 0;
    }
    index.mm[slot] = mm;
    index.vma[slot] = vma;
    index.count += 1;
    1
}
/// # Safety
/// Index must be live and protected against mutation.
#[no_mangle]
pub unsafe extern "C" fn fk_alias_small_find(
    index: *const SmallAliasIndex,
    mm: u64,
    vma: u64,
) -> i32 {
    let index = unsafe { &*index };
    (0..index.count as usize)
        .find(|&i| index.mm[i] == mm && index.vma[i] == vma)
        .map_or(-1, |i| i as i32)
}
/// Host-page slot generations and free-list selection. Calls are serialized
/// by the host page gate; managed memory holds the slot payloads.
#[derive(Default)]
pub struct HostSlotDirectory {
    generations: Vec<u32>,
    live: Vec<bool>,
    free: Vec<usize>,
    next: usize,
}
#[no_mangle]
pub extern "C" fn fk_host_slots_new() -> *mut HostSlotDirectory {
    Box::into_raw(Box::new(HostSlotDirectory::default()))
}
/// # Safety
/// Directory must be live and unused after this call.
#[no_mangle]
pub unsafe extern "C" fn fk_host_slots_drop(dir: *mut HostSlotDirectory) {
    if !dir.is_null() {
        drop(unsafe { Box::from_raw(dir) });
    }
}
/// # Safety
/// Directory must be live and exclusively accessed under its host gate.
#[no_mangle]
pub unsafe extern "C" fn fk_host_slots_peek(dir: *const HostSlotDirectory) -> usize {
    let dir = unsafe { &*dir };
    dir.free.last().copied().unwrap_or(dir.next)
}
/// # Safety
/// Directory and generation must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_host_slots_rent(
    dir: *mut HostSlotDirectory,
    generation: *mut u32,
) -> usize {
    let dir = unsafe { &mut *dir };
    let slot = if let Some(slot) = dir.free.pop() {
        slot
    } else {
        let slot = dir.next;
        dir.next += 1;
        if slot == dir.generations.len() {
            dir.generations.push(0);
            dir.live.push(false);
        }
        slot
    };
    let next = dir.generations[slot].wrapping_add(1).max(1);
    dir.generations[slot] = next;
    dir.live[slot] = true;
    unsafe { *generation = next };
    slot
}
/// # Safety
/// Directory must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_host_slots_release(
    dir: *mut HostSlotDirectory,
    slot: usize,
    generation: u32,
) -> i32 {
    let dir = unsafe { &mut *dir };
    if slot >= dir.next || !dir.live[slot] || dir.generations[slot] != generation {
        return 0;
    }
    dir.live[slot] = false;
    dir.free.push(slot);
    1
}
/// # Safety
/// Directory must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_host_slots_free_count(dir: *const HostSlotDirectory) -> usize {
    unsafe { &*dir }.free.len()
}
/// Clear allocation state but keep generations, so stale handles cannot revive.
/// # Safety
/// Directory must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_host_slots_reset(dir: *mut HostSlotDirectory) {
    let dir = unsafe { &mut *dir };
    dir.live.fill(false);
    dir.free.clear();
    dir.next = 0;
}
#[cfg(test)]
mod backing_run_tests {
    use super::*;
    #[test]
    fn merges_same_segment_checks_overlap_and_tracks_release() {
        unsafe {
            let run = fk_backing_run_new();
            assert_eq!(fk_backing_run_add(run, 4096, 1, 1, 1, 1, 1, 1, 0), 1);
            assert_eq!(fk_backing_run_add(run, 8192, 1, 1, 1, 1, 1, 1, 1), 1);
            assert_eq!(fk_backing_run_add(run, 16384, 1, 1, 1, 1, 1, 1, 0), 1);
            assert_eq!(fk_backing_run_finish(run), 1);
            let mut out = [BackingExtent {
                start: 0,
                length: 0,
            }; 2];
            assert_eq!(fk_backing_run_snapshot(run, 0, out.as_mut_ptr(), 2), 2);
            assert_eq!(
                out[0],
                BackingExtent {
                    start: 4096,
                    length: 8192
                }
            );
            assert_eq!(fk_backing_run_contains(run, 12287), 1);
            assert_eq!(fk_backing_run_contains(run, 12288), 0);
            fk_backing_run_sweep(run);
            assert_eq!(fk_backing_run_release(run), 2);
            assert_eq!(fk_backing_run_release(run), 0);
            fk_backing_run_drop(run);
            let bad = fk_backing_run_new();
            assert_eq!(fk_backing_run_add(bad, 4096, 1, 1, 1, 2, 1, 1, 0), 0);
            assert_eq!(fk_backing_run_add(bad, 4096, 1, 1, 1, 1, 1, 1, 0), 1);
            assert_eq!(fk_backing_run_add(bad, 4096, 1, 1, 1, 1, 1, 1, 0), 1);
            assert_eq!(fk_backing_run_finish(bad), 0);
            fk_backing_run_drop(bad);
        }
    }
}

#[cfg(test)]
mod host_slot_tests {
    use super::*;
    #[test]
    fn generation_rejects_stale_release_across_reuse_and_reset() {
        unsafe {
            let d = fk_host_slots_new();
            let mut first = 0;
            assert_eq!(fk_host_slots_peek(d), 0);
            assert_eq!(fk_host_slots_rent(d, &mut first), 0);
            assert_eq!(fk_host_slots_release(d, 0, first), 1);
            let mut second = 0;
            assert_eq!(fk_host_slots_rent(d, &mut second), 0);
            assert_ne!(first, second);
            assert_eq!(fk_host_slots_release(d, 0, first), 0);
            fk_host_slots_reset(d);
            let mut third = 0;
            assert_eq!(fk_host_slots_rent(d, &mut third), 0);
            assert_ne!(second, third);
            assert_eq!(fk_host_slots_release(d, 0, second), 0);
            assert_eq!(fk_host_slots_release(d, 0, third), 1);
            fk_host_slots_drop(d);
        }
    }
}

#[cfg(test)]
mod alias_tests {
    use super::*;
    #[test]
    fn inline_small_alias_index_finds_rebuilt_slots() {
        let mut index = SmallAliasIndex::default();
        unsafe {
            assert_eq!(fk_alias_small_find(&index, 1, 2), -1);
            assert_eq!(fk_alias_small_add(&mut index, 1, 2), 1);
            assert_eq!(fk_alias_small_add(&mut index, 1, 3), 1);
            assert_eq!(fk_alias_small_find(&index, 1, 3), 1);
            fk_alias_small_clear(&mut index);
            assert_eq!(fk_alias_small_add(&mut index, 1, 3), 1);
            assert_eq!(fk_alias_small_find(&index, 1, 3), 0);
            assert_eq!(fk_alias_small_find(&index, 1, 2), -1);
        }
    }

    #[test]
    fn alias_insert_rebind_and_remove() {
        unsafe {
            let index = fk_alias_index_new();
            let mut value = -1;
            assert_eq!(fk_alias_index_put(index, 1, 2, 4, 0), 1);
            assert_eq!(fk_alias_index_put(index, 1, 2, 5, 0), 0);
            assert_eq!(fk_alias_index_get(index, 1, 2, &mut value), 1);
            assert_eq!(value, 4);
            assert_eq!(fk_alias_index_put(index, 1, 2, 5, 1), 1);
            assert_eq!(fk_alias_index_remove(index, 1, 2, &mut value), 1);
            assert_eq!(value, 5);
            assert_eq!(fk_alias_index_get(index, 1, 2, &mut value), 0);
            fk_alias_index_drop(index);
        }
    }
}
