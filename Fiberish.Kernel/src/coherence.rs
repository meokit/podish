//! Per-address-space invalidations, deferred remaps and write protection.
use std::collections::HashSet;
use std::sync::{
    atomic::{AtomicI64, Ordering},
    Mutex,
};
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Range {
    start: u64,
    length: u64,
}
#[derive(Default)]
struct State {
    resets: Vec<(i64, Range)>,
    remaps: Vec<Range>,
    write_protected: HashSet<u64>,
}
pub struct Coherence {
    sequence: AtomicI64,
    wp_sequence: std::sync::atomic::AtomicU64,
    state: Mutex<State>,
}
fn merge(mut ranges: Vec<Range>) -> Vec<Range> {
    let count = merge_in_place(&mut ranges);
    ranges.truncate(count);
    ranges
}
fn merge_in_place(ranges: &mut [Range]) -> usize {
    ranges.sort_unstable_by_key(|r| r.start);
    let mut count = 0;
    for i in 0..ranges.len() {
        let range = ranges[i];
        if count > 0 {
            let last = &mut ranges[count - 1];
            let end = last.start.saturating_add(last.length);
            if range.start <= end {
                last.length = end.max(range.start.saturating_add(range.length)) - last.start;
                continue;
            }
        }
        ranges[count] = range;
        count += 1;
    }
    count
}
#[no_mangle]
pub unsafe extern "C" fn fk_vm_merge_ranges(data: *mut Range, len: usize) -> usize {
    if len == 0 {
        return 0;
    }
    merge_in_place(std::slice::from_raw_parts_mut(data, len))
}
#[no_mangle]
pub extern "C" fn fk_coherence_new() -> *mut Coherence {
    Box::into_raw(Box::new(Coherence {
        sequence: AtomicI64::new(0),
        wp_sequence: std::sync::atomic::AtomicU64::new(0),
        state: Mutex::new(State::default()),
    }))
}
/// # Safety
/// The state must be live and no calls may use it after this call.
#[no_mangle]
pub unsafe extern "C" fn fk_coherence_drop(c: *mut Coherence) {
    if !c.is_null() {
        drop(unsafe { Box::from_raw(c) });
    }
}
/// # Safety
/// The state must remain live throughout the call.
#[no_mangle]
pub unsafe extern "C" fn fk_coherence_sequence(c: *const Coherence) -> i64 {
    unsafe { &*c }.sequence.load(Ordering::SeqCst)
}
/// # Safety
/// The state must remain live throughout the call.
#[no_mangle]
pub unsafe extern "C" fn fk_coherence_bump(c: *const Coherence) -> i64 {
    unsafe { &*c }
        .sequence
        .fetch_add(1, Ordering::SeqCst)
        .wrapping_add(1)
}
/// # Safety
/// The state must remain live throughout the call.
#[no_mangle]
pub unsafe extern "C" fn fk_coherence_record(
    c: *const Coherence,
    sequence: i64,
    start: u64,
    length: u64,
) {
    if length == 0 {
        return;
    }
    let mut state = unsafe { &*c }.state.lock().unwrap();
    state.resets.push((sequence, Range { start, length }));
    if state.resets.len() > 4096 {
        let ranges = merge(state.resets.iter().map(|(_, r)| *r).collect());
        state.resets = ranges.into_iter().map(|r| (sequence, r)).collect();
    }
}
/// # Safety
/// The state and output must be live; output has capacity Range entries.
#[no_mangle]
pub unsafe extern "C" fn fk_coherence_collect(
    c: *const Coherence,
    seen: i64,
    out: *mut Range,
    capacity: usize,
    current: *mut i64,
) -> usize {
    let c = unsafe { &*c };
    let seq = c.sequence.load(Ordering::SeqCst);
    unsafe {
        *current = seq;
    }
    if seen >= seq {
        return 0;
    }
    let state = c.state.lock().unwrap();
    let ranges = merge(
        state
            .resets
            .iter()
            .filter(|(s, _)| *s > seen)
            .map(|(_, r)| *r)
            .collect(),
    );
    if capacity >= ranges.len() && !ranges.is_empty() {
        unsafe { std::ptr::copy_nonoverlapping(ranges.as_ptr(), out, ranges.len()) };
    }
    ranges.len()
}
/// # Safety
/// The state must remain live throughout the call.
#[no_mangle]
pub unsafe extern "C" fn fk_coherence_prune(c: *const Coherence, min: i64) {
    let mut state = unsafe { &*c }.state.lock().unwrap();
    let count = state.resets.iter().take_while(|(s, _)| *s <= min).count();
    state.resets.drain(..count);
}
/// # Safety
/// The state must remain live throughout the call.
#[no_mangle]
pub unsafe extern "C" fn fk_coherence_wp(c: *const Coherence, page: u64, op: i32) -> i32 {
    let c = unsafe { &*c };
    let mut state = c.state.lock().unwrap();
    let page = page & !4095;
    let changed = match op {
        0 => return i32::from(state.write_protected.contains(&page)),
        1 => state.write_protected.insert(page),
        2 => state.write_protected.remove(&page),
        _ => false,
    };
    if changed {
        c.wp_sequence.fetch_add(1, Ordering::SeqCst);
    }
    i32::from(changed)
}
/// # Safety
/// The state must remain live throughout the call.
#[no_mangle]
pub unsafe extern "C" fn fk_coherence_wp_clear(c: *const Coherence, start: u64, end: u64) -> i32 {
    let c = unsafe { &*c };
    let mut state = c.state.lock().unwrap();
    let old = state.write_protected.len();
    state.write_protected.retain(|p| *p < start || *p >= end);
    let changed = old != state.write_protected.len();
    if changed {
        c.wp_sequence.fetch_add(1, Ordering::SeqCst);
    }
    i32::from(changed)
}
/// # Safety
/// The state must remain live throughout the call.
#[no_mangle]
pub unsafe extern "C" fn fk_coherence_wp_sequence(c: *const Coherence) -> u64 {
    unsafe { &*c }.wp_sequence.load(Ordering::SeqCst)
}
/// # Safety
/// The state and output must be live; output has capacity u64 entries.
#[no_mangle]
pub unsafe extern "C" fn fk_coherence_wp_snapshot(
    c: *const Coherence,
    out: *mut u64,
    capacity: usize,
) -> usize {
    let state = unsafe { &*c }.state.lock().unwrap();
    if capacity >= state.write_protected.len() {
        for (i, page) in state.write_protected.iter().enumerate() {
            unsafe { *out.add(i) = *page };
        }
    }
    state.write_protected.len()
}
/// # Safety
/// The state must remain live throughout the call.
#[no_mangle]
pub unsafe extern "C" fn fk_coherence_remap_add(c: *const Coherence, start: u64, length: u64) {
    if length == 0 {
        return;
    }
    let mut state = unsafe { &*c }.state.lock().unwrap();
    state.remaps.push(Range { start, length });
    state.remaps = merge(std::mem::take(&mut state.remaps));
}
/// # Safety
/// The state and output must be live.
#[no_mangle]
pub unsafe extern "C" fn fk_coherence_remap_take(
    c: *const Coherence,
    page: u64,
    out: *mut Range,
) -> i32 {
    let mut state = unsafe { &*c }.state.lock().unwrap();
    if let Some(i) = state
        .remaps
        .iter()
        .position(|r| page >= r.start && page < r.start.saturating_add(r.length))
    {
        unsafe { *out = state.remaps.remove(i) };
        1
    } else {
        0
    }
}
/// # Safety
/// The state and output must be live; output has capacity Range entries.
#[no_mangle]
pub unsafe extern "C" fn fk_coherence_remap_snapshot(
    c: *const Coherence,
    out: *mut Range,
    capacity: usize,
) -> usize {
    let state = unsafe { &*c }.state.lock().unwrap();
    if capacity >= state.remaps.len() && !state.remaps.is_empty() {
        unsafe { std::ptr::copy_nonoverlapping(state.remaps.as_ptr(), out, state.remaps.len()) };
    }
    state.remaps.len()
}
/// # Safety
/// The state must remain live throughout the call.
#[no_mangle]
pub unsafe extern "C" fn fk_coherence_remap_clear(c: *const Coherence) {
    unsafe { &*c }.state.lock().unwrap().remaps.clear();
}

pub struct InvalidationBatch(HashSet<(u32, u64)>);
#[repr(C)]
#[derive(Clone, Copy)]
pub struct Invalidation {
    target: u32,
    _padding: u32,
    page: u64,
}
#[no_mangle]
pub extern "C" fn fk_coherence_batch_new() -> *mut InvalidationBatch {
    Box::into_raw(Box::new(InvalidationBatch(HashSet::new())))
}
/// # Safety
/// The batch must be live and not used after this call.
#[no_mangle]
pub unsafe extern "C" fn fk_coherence_batch_drop(batch: *mut InvalidationBatch) {
    if !batch.is_null() {
        drop(unsafe { Box::from_raw(batch) });
    }
}
/// # Safety
/// The batch must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_coherence_batch_clear(batch: *mut InvalidationBatch) {
    unsafe { &mut *batch }.0.clear();
}
/// # Safety
/// The batch must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_coherence_batch_add(
    batch: *mut InvalidationBatch,
    writer: usize,
    identity: usize,
    target: u32,
    page: u64,
) {
    if writer != identity {
        unsafe { &mut *batch }.0.insert((target, page));
    }
}
/// A host-page work set uses the same deduplication and ordered drain as
/// translation invalidations, without an engine filter.
#[no_mangle]
pub extern "C" fn fk_coherence_host_page(batch: &mut InvalidationBatch, page: usize) {
    if page != 0 {
        batch.0.insert((0, page as u64));
    }
}
/// # Safety
/// The batch and output must be live; output has capacity entries.
#[no_mangle]
pub unsafe extern "C" fn fk_coherence_batch_snapshot(
    batch: *const InvalidationBatch,
    output: *mut Invalidation,
    capacity: usize,
) -> usize {
    let entries = &unsafe { &*batch }.0;
    if capacity >= entries.len() && !entries.is_empty() {
        let mut sorted: Vec<_> = entries.iter().copied().collect();
        sorted.sort_unstable();
        for (i, (target, page)) in sorted.into_iter().enumerate() {
            unsafe {
                *output.add(i) = Invalidation {
                    target,
                    _padding: 0,
                    page,
                }
            };
        }
    }
    entries.len()
}

pub struct EngineRegistry(std::collections::HashMap<u64, u64>);
#[no_mangle]
pub extern "C" fn fk_engine_registry_new() -> *mut EngineRegistry {
    Box::into_raw(Box::new(EngineRegistry(std::collections::HashMap::new())))
}
/// # Safety
/// The registry must be live and not used after this call.
#[no_mangle]
pub unsafe extern "C" fn fk_engine_registry_drop(registry: *mut EngineRegistry) {
    if !registry.is_null() {
        drop(unsafe { Box::from_raw(registry) });
    }
}
/// # Safety
/// The registry must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_engine_registry_register(
    registry: *mut EngineRegistry,
    engine: u64,
    mm: u64,
) -> i32 {
    let entries = &mut unsafe { &mut *registry }.0;
    if entries.get(&engine) == Some(&mm) {
        return 0;
    }
    entries.insert(engine, mm);
    1
}
/// # Safety
/// The registry must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_engine_registry_unregister(registry: *mut EngineRegistry, engine: u64) {
    unsafe { &mut *registry }.0.remove(&engine);
}

/// Return whether an executable or shared-writable mapping needs W^X work.
#[no_mangle]
pub extern "C" fn fk_coherence_needs_wx(flags: u32, perms: u32) -> i32 {
    i32::from(perms & 4 != 0 || flags & 1 != 0 && perms & 2 != 0)
}
/// Return whether an mprotect edit changes the executable or shared-writer role.
#[no_mangle]
pub extern "C" fn fk_coherence_roles_changed(flags: u32, old: u32, new: u32) -> i32 {
    let exec_changed = (old & 4 != 0) != (new & 4 != 0);
    let shared_write_changed = flags & 1 != 0 && (old & 2 != 0) != (new & 2 != 0);
    i32::from(exec_changed || shared_write_changed)
}

/// Decide the host action for a writer alias under an already selected policy.
/// 0 removes write protection, 1 applies it, and -1 rejects an invalid policy.
#[no_mangle]
pub extern "C" fn fk_coherence_writer_action(
    policy: i32,
    exec_identity: usize,
    writer_identity: usize,
) -> i32 {
    match policy {
        1 | 2 => 0,
        3 => 1,
        4 => i32::from(exec_identity != writer_identity),
        _ => -1,
    }
}
/// Return 1 to remove a stale protection, 2 to apply protection, 0 to defer
/// until the page is mapped.
#[no_mangle]
pub extern "C" fn fk_coherence_sync_wp(has_vma: i32, writable: i32, mapped: i32) -> i32 {
    if has_vma == 0 || writable == 0 {
        1
    } else if mapped != 0 {
        2
    } else {
        0
    }
}

/// Per-engine invalidation admission state; the host applies reset effects.
pub struct EngineAdmission(std::sync::atomic::AtomicI64);
#[no_mangle]
pub extern "C" fn fk_engine_admission_new() -> *mut EngineAdmission {
    Box::into_raw(Box::new(EngineAdmission(
        std::sync::atomic::AtomicI64::new(0),
    )))
}
/// # Safety
/// State must be live and not used after this call.
#[no_mangle]
pub unsafe extern "C" fn fk_engine_admission_drop(state: *mut EngineAdmission) {
    if !state.is_null() {
        drop(unsafe { Box::from_raw(state) });
    }
}
/// # Safety
/// State must remain live for the call.
#[no_mangle]
pub unsafe extern "C" fn fk_engine_admission_seen(state: *const EngineAdmission) -> i64 {
    unsafe { &*state }.0.load(Ordering::SeqCst)
}
/// # Safety
/// State must remain live for the call.
#[no_mangle]
pub unsafe extern "C" fn fk_engine_admission_set(state: *const EngineAdmission, seen: i64) {
    unsafe { &*state }.0.store(seen, Ordering::SeqCst);
}
/// # Safety
/// State must remain live for the call.
#[no_mangle]
pub unsafe extern "C" fn fk_engine_admission_needs(
    state: *const EngineAdmission,
    current: i64,
) -> i32 {
    i32::from(unsafe { &*state }.0.load(Ordering::SeqCst) < current)
}

/// Per-MM engine membership and observed invalidation sequences. Managed
/// engine roots are kept by an ephemeron keyed by their VM object.
#[derive(Default)]
pub struct EngineSet(std::collections::BTreeMap<u64, (i64, bool)>);
#[no_mangle]
pub extern "C" fn fk_engine_set_new() -> *mut EngineSet {
    Box::into_raw(Box::new(EngineSet::default()))
}
/// # Safety
/// Set must be live and not used after this call.
#[no_mangle]
pub unsafe extern "C" fn fk_engine_set_drop(set: *mut EngineSet) {
    if !set.is_null() {
        drop(unsafe { Box::from_raw(set) });
    }
}
/// # Safety
/// Set must be live and exclusively accessed under registry gate.
#[no_mangle]
pub unsafe extern "C" fn fk_engine_set_add(set: *mut EngineSet, id: u64, seen: i64) -> i32 {
    use std::collections::btree_map::Entry;
    match unsafe { &mut *set }.0.entry(id) {
        Entry::Occupied(_) => 0,
        Entry::Vacant(e) => {
            e.insert((seen, true));
            1
        }
    }
}
/// # Safety
/// Set must be live and exclusively accessed under registry gate.
#[no_mangle]
pub unsafe extern "C" fn fk_engine_set_remove(set: *mut EngineSet, id: u64) -> i32 {
    i32::from(unsafe { &mut *set }.0.remove(&id).is_some())
}
/// # Safety
/// Set must be live and exclusively accessed under registry gate.
#[no_mangle]
pub unsafe extern "C" fn fk_engine_set_refresh(
    set: *mut EngineSet,
    id: u64,
    seen: i64,
    alive: i32,
) {
    if let Some(entry) = unsafe { &mut *set }.0.get_mut(&id) {
        *entry = (seen, alive != 0);
    }
}
/// # Safety
/// Set must be live and exclusively accessed under registry gate.
#[no_mangle]
pub unsafe extern "C" fn fk_engine_set_min(set: *const EngineSet) -> i64 {
    unsafe { &*set }
        .0
        .values()
        .filter(|(_, active)| *active)
        .map(|(seen, _)| *seen)
        .min()
        .unwrap_or(i64::MAX)
}
/// # Safety
/// Set and output must be live; output has at least capacity IDs.
#[no_mangle]
pub unsafe extern "C" fn fk_engine_set_snapshot(
    set: *const EngineSet,
    output: *mut u64,
    capacity: usize,
) -> usize {
    let set = unsafe { &*set };
    if capacity >= set.0.len() {
        for (i, id) in set.0.keys().enumerate() {
            unsafe { *output.add(i) = *id };
        }
    }
    set.0.len()
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn engine_set_min_ignores_disposed_and_preserves_membership() {
        unsafe {
            let set = fk_engine_set_new();
            assert_eq!(fk_engine_set_add(set, 2, 8), 1);
            assert_eq!(fk_engine_set_add(set, 1, 3), 1);
            assert_eq!(fk_engine_set_add(set, 1, 9), 0);
            assert_eq!(fk_engine_set_min(set), 3);
            fk_engine_set_refresh(set, 1, 3, 0);
            assert_eq!(fk_engine_set_min(set), 8);
            let mut ids = [0u64; 2];
            assert_eq!(fk_engine_set_snapshot(set, ids.as_mut_ptr(), 2), 2);
            assert_eq!(ids, [1, 2]);
            assert_eq!(fk_engine_set_remove(set, 2), 1);
            assert_eq!(fk_engine_set_min(set), i64::MAX);
            fk_engine_set_drop(set);
        }
    }

    #[test]
    fn engine_admission_uses_seen_sequence() {
        unsafe {
            let state = fk_engine_admission_new();
            assert_eq!(fk_engine_admission_needs(state, 1), 1);
            fk_engine_admission_set(state, 1);
            assert_eq!(fk_engine_admission_needs(state, 1), 0);
            assert_eq!(fk_engine_admission_needs(state, 2), 1);
            assert_eq!(fk_engine_admission_seen(state), 1);
            fk_engine_admission_drop(state);
        }
    }

    #[test]
    fn writer_actions_and_wp_admission() {
        assert_eq!(fk_coherence_writer_action(4, 9, 9), 0);
        assert_eq!(fk_coherence_writer_action(4, 9, 10), 1);
        assert_eq!(fk_coherence_writer_action(3, 0, 0), 1);
        assert_eq!(fk_coherence_writer_action(0, 0, 0), -1);
        assert_eq!(fk_coherence_sync_wp(0, 0, 0), 1);
        assert_eq!(fk_coherence_sync_wp(1, 1, 0), 0);
        assert_eq!(fk_coherence_sync_wp(1, 1, 1), 2);
    }

    #[test]
    fn mapping_roles_detect_only_coherence_changes() {
        assert_eq!(fk_coherence_needs_wx(1, 2), 1);
        assert_eq!(fk_coherence_needs_wx(2, 2), 0);
        assert_eq!(fk_coherence_needs_wx(2, 4), 1);
        assert_eq!(fk_coherence_roles_changed(2, 1, 3), 0);
        assert_eq!(fk_coherence_roles_changed(1, 1, 3), 1);
        assert_eq!(fk_coherence_roles_changed(2, 1, 5), 1);
    }

    #[test]
    fn registry_tracks_rebind_and_removal() {
        unsafe {
            let registry = fk_engine_registry_new();
            assert_eq!(fk_engine_registry_register(registry, 1, 2), 1);
            assert_eq!(fk_engine_registry_register(registry, 1, 2), 0);
            assert_eq!(fk_engine_registry_register(registry, 1, 3), 1);
            fk_engine_registry_unregister(registry, 1);
            assert_eq!(fk_engine_registry_register(registry, 1, 3), 1);
            fk_engine_registry_drop(registry);
        }
    }

    #[test]
    fn batch_excludes_writer_and_deduplicates_targets() {
        unsafe {
            let batch = fk_coherence_batch_new();
            fk_coherence_batch_add(batch, 1, 1, 0, 4096);
            fk_coherence_batch_add(batch, 1, 2, 1, 8192);
            fk_coherence_batch_add(batch, 1, 2, 1, 8192);
            fk_coherence_batch_add(batch, 1, 3, 2, 4096);
            let mut entries = [Invalidation {
                target: 0,
                _padding: 0,
                page: 0,
            }; 2];
            assert_eq!(
                fk_coherence_batch_snapshot(batch, entries.as_mut_ptr(), 2),
                2
            );
            assert_eq!((entries[0].target, entries[0].page), (1, 8192));
            assert_eq!((entries[1].target, entries[1].page), (2, 4096));
            fk_coherence_batch_clear(batch);
            assert_eq!(
                fk_coherence_batch_snapshot(batch, std::ptr::null_mut(), 0),
                0
            );
            fk_coherence_batch_drop(batch);
        }
    }

    #[test]
    fn invalidations_merge_prune_and_remaps_take() {
        unsafe {
            let c = fk_coherence_new();
            let s = fk_coherence_bump(c);
            fk_coherence_record(c, s, 4096, 4096);
            fk_coherence_record(c, s, 8192, 4096);
            let mut ranges = [Range {
                start: 0,
                length: 0,
            }; 2];
            let mut current = 0;
            assert_eq!(
                fk_coherence_collect(c, 0, ranges.as_mut_ptr(), 2, &mut current),
                1
            );
            assert_eq!(current, s);
            assert_eq!(
                ranges[0],
                Range {
                    start: 4096,
                    length: 8192
                }
            );
            fk_coherence_prune(c, s);
            assert_eq!(
                fk_coherence_collect(c, 0, ranges.as_mut_ptr(), 2, &mut current),
                0
            );
            fk_coherence_remap_add(c, 0, 4096);
            fk_coherence_remap_add(c, 4096, 4096);
            assert_eq!(fk_coherence_remap_take(c, 4096, ranges.as_mut_ptr()), 1);
            assert_eq!(
                ranges[0],
                Range {
                    start: 0,
                    length: 8192
                }
            );
            assert_eq!(fk_coherence_remap_snapshot(c, std::ptr::null_mut(), 0), 0);
            assert_eq!(fk_coherence_wp_sequence(c), 0);
            assert_eq!(fk_coherence_wp(c, 4097, 1), 1);
            assert_eq!(fk_coherence_wp(c, 4096, 1), 0);
            assert_eq!(fk_coherence_wp_clear(c, 0, 4096), 0);
            assert_eq!(fk_coherence_wp_sequence(c), 1);
            assert_eq!(fk_coherence_wp_clear(c, 4096, 8192), 1);
            assert_eq!(fk_coherence_wp_sequence(c), 2);
            fk_coherence_drop(c);
        }
    }
    #[test]
    fn compaction_keeps_old_sequence_visible() {
        unsafe {
            let c = fk_coherence_new();
            for _ in 0..4097 {
                let seq = fk_coherence_bump(c);
                fk_coherence_record(c, seq, 0, 4096);
            }
            let mut current = 0;
            assert_eq!(
                fk_coherence_collect(c, 0, std::ptr::null_mut(), 0, &mut current),
                1
            );
            assert_eq!(current, 4097);
            fk_coherence_drop(c);
        }
    }
}
