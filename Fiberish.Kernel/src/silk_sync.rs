//! Per-inode SilkFS writeback. No Rust lock is held during host I/O.
//! Queued writeback opens its metadata session only at publication.
use std::collections::BTreeMap;
use std::sync::Mutex;

#[derive(Default)]
pub struct SilkSync(Mutex<State>);

#[derive(Default)]
struct State {
    // A page can be dirtied again while the worker owns an older byte
    // snapshot. Never let completion consume that newer mark.
    pages: BTreeMap<i64, u64>,
    generation: u64,
    metadata_dirty: bool,
    // A successful page write only transfers bytes to the backing store.
    // They must still cross the durability barrier before SQLite publication.
    pending_barrier: bool,
}

const FILE: i32 = 1;
const EXTERNAL: i32 = 2;
const FULL: i32 = 4;
const FORCE: i32 = 8;
const MAPPING_DIRTY: i32 = 16;
const RETRY_DIRTY: i32 = 32;
const RANGE: i32 = 64;
const RANGE_DIRTY: i32 = 128;

const DONE: i32 = 0;
const PAGES: i32 = 1;
const WINDOWS: i32 = 2;
const PAYLOAD: i32 = 3;
const METADATA: i32 = 4;
const EIO: i32 = -5;

impl State {
    fn next(&mut self, facts: i32, previous: i32, result: i32) -> i32 {
        if result < 0 {
            if previous == METADATA {
                self.metadata_dirty = true;
            }
            return result;
        }
        let dirty = !self.pages.is_empty() || facts & MAPPING_DIRTY != 0;
        // A partial flush owes only the requested pages. Global dirty
        // state still prevents publishing an inode-wide size or timestamp.
        let selected = if facts & RANGE != 0 {
            facts & RANGE_DIRTY != 0
        } else {
            facts & FULL != 0 && dirty
        };
        // A queued write or barrier may have raced a mapped store. Only
        // retry on success and while the caller has a retry available.
        if selected && facts & RETRY_DIRTY != 0 && matches!(previous, PAGES | PAYLOAD) {
            self.pending_barrier = true;
            return PAGES;
        }
        match previous {
            DONE => {
                if facts & FILE != 0 {
                    if selected {
                        return PAGES;
                    }
                    if facts & FORCE != 0 || self.pending_barrier || self.metadata_dirty {
                        self.pending_barrier = true;
                        return WINDOWS;
                    }
                }
            }
            PAGES => {
                if selected {
                    return EIO;
                }
                self.pending_barrier = true;
                return WINDOWS;
            }
            // Re-evaluate the backing kind after page writes (inline promotion).
            WINDOWS if facts & EXTERNAL != 0 => return PAYLOAD,
            WINDOWS | PAYLOAD => {
                // A range sync may leave other dirty pages. Do not publish
                // inode-wide size/timestamps ahead of those bytes.
                if dirty {
                    return if selected { EIO } else { DONE };
                }
                self.pending_barrier = false;
            }
            METADATA => return DONE,
            _ => return EIO,
        }
        // Claim before calling SQLite. Subsequent mutations remain dirty even
        // if the in-flight upsert succeeds.
        if std::mem::take(&mut self.metadata_dirty) {
            METADATA
        } else {
            DONE
        }
    }
}

#[no_mangle]
pub extern "C" fn fk_silk_sync_new() -> *mut SilkSync {
    Box::into_raw(Box::default())
}

/// # Safety
/// The caller must own the handle and have released all other users.
#[no_mangle]
pub unsafe extern "C" fn fk_silk_sync_drop(sync: *mut SilkSync) {
    if !sync.is_null() {
        unsafe { drop(Box::from_raw(sync)) };
    }
}

#[no_mangle]
pub extern "C" fn fk_silk_sync_dirty(sync: &SilkSync) {
    sync.0.lock().unwrap().metadata_dirty = true;
}

#[no_mangle]
pub extern "C" fn fk_silk_sync_mark(sync: &SilkSync, first: i64, last: i64) {
    if first >= 0 && first <= last {
        let mut state = sync.0.lock().unwrap();
        state.generation = state.generation.wrapping_add(1).max(1);
        let generation = state.generation;
        state
            .pages
            .extend((first..=last).map(|page| (page, generation)));
        state.pending_barrier = true;
    }
}

#[no_mangle]
pub extern "C" fn fk_silk_sync_version(sync: &SilkSync, page: i64) -> u64 {
    sync.0
        .lock()
        .unwrap()
        .pages
        .get(&page)
        .copied()
        .unwrap_or(0)
}

#[no_mangle]
pub extern "C" fn fk_silk_sync_complete(sync: &SilkSync, page: i64, version: u64) -> i32 {
    let mut state = sync.0.lock().unwrap();
    // Some VM operations mark only the resident page. They have version
    // zero until SilkFS receives an explicit dirty notification.
    if state.pages.get(&page).copied().unwrap_or(0) != version {
        return 0;
    }
    state.pages.remove(&page);
    1
}

#[no_mangle]
pub extern "C" fn fk_silk_sync_remove(sync: &SilkSync, page: i64) {
    sync.0.lock().unwrap().pages.remove(&page);
}

#[no_mangle]
pub extern "C" fn fk_silk_sync_truncate(sync: &SilkSync, first: i64) {
    sync.0.lock().unwrap().pages.split_off(&first);
}

#[no_mangle]
pub extern "C" fn fk_silk_sync_has_from(sync: &SilkSync, first: i64) -> i32 {
    i32::from(sync.0.lock().unwrap().pages.range(first..).next().is_some())
}

#[no_mangle]
pub extern "C" fn fk_silk_sync_next(
    sync: &SilkSync,
    mut facts: i32,
    previous: i32,
    result: i32,
    first: i64,
    last: i64,
) -> i32 {
    let mut state = sync.0.lock().unwrap();
    if facts & RANGE != 0 && first <= last && state.pages.range(first..=last).next().is_some() {
        facts |= RANGE_DIRTY;
    }
    state.next(facts, previous, result)
}

#[cfg(test)]
mod tests {
    use super::*;
    const CLOSE: i32 = FILE | EXTERNAL | FULL;

    #[test]
    fn sparse_dirty_ranges_and_truncate() {
        let sync = SilkSync::default();
        let max = i64::from(u32::MAX);
        fk_silk_sync_mark(&sync, 1, 2);
        fk_silk_sync_mark(&sync, max - 1, max);
        fk_silk_sync_truncate(&sync, max);
        assert_eq!(fk_silk_sync_has_from(&sync, max), 0);
        assert_eq!(fk_silk_sync_has_from(&sync, max - 1), 1);
        fk_silk_sync_remove(&sync, max - 1);
        assert_eq!(fk_silk_sync_has_from(&sync, 3), 0);
        assert_eq!(fk_silk_sync_has_from(&sync, 2), 1);
        fk_silk_sync_truncate(&sync, 0);
        assert_eq!(fk_silk_sync_has_from(&sync, 0), 0);
    }

    #[test]
    fn range_keeps_unrelated_pages_and_rejects_late_completion_after_reuse() {
        let sync = SilkSync::default();
        let flags = FILE | EXTERNAL | RANGE | FORCE | RETRY_DIRTY;
        let next = |previous| fk_silk_sync_next(&sync, flags, previous, 0, 3, 3);
        fk_silk_sync_mark(&sync, 2, 4);
        fk_silk_sync_dirty(&sync);
        assert_eq!(next(DONE), PAGES);
        let old = fk_silk_sync_version(&sync, 3);
        fk_silk_sync_remove(&sync, 3);
        fk_silk_sync_mark(&sync, 3, 3);
        let new = fk_silk_sync_version(&sync, 3);
        assert_ne!(old, new);
        assert_eq!(fk_silk_sync_complete(&sync, 3, old), 0);
        assert_eq!(next(PAGES), PAGES);
        assert_eq!(fk_silk_sync_complete(&sync, 3, new), 1);
        assert_eq!(next(PAGES), WINDOWS);
        assert_eq!(next(WINDOWS), PAYLOAD);
        assert_eq!(next(PAYLOAD), DONE);
        assert_eq!(next(DONE), WINDOWS);
        assert_eq!(fk_silk_sync_version(&sync, 2), old);
        assert_eq!(fk_silk_sync_version(&sync, 4), old);
        fk_silk_sync_remove(&sync, 2);
        fk_silk_sync_remove(&sync, 4);
        assert_eq!(next(PAYLOAD), METADATA);
    }

    #[test]
    fn retry_each_stage_and_preserve_new_metadata_mutations() {
        let sync = SilkSync::default();
        let next = |previous, rc| fk_silk_sync_next(&sync, CLOSE, previous, rc, 0, i64::MAX);
        fk_silk_sync_mark(&sync, 2, 2);
        fk_silk_sync_dirty(&sync);
        assert_eq!(next(DONE, 0), PAGES);
        assert_eq!(next(PAGES, -28), -28);
        assert_eq!(next(DONE, 0), PAGES);
        assert_eq!(next(PAGES, 0), EIO);
        fk_silk_sync_remove(&sync, 2);
        assert_eq!(next(DONE, 0), WINDOWS);
        assert_eq!(next(WINDOWS, EIO), EIO);
        assert_eq!(next(DONE, 0), WINDOWS);
        assert_eq!(next(WINDOWS, 0), PAYLOAD);
        assert_eq!(next(PAYLOAD, EIO), EIO);
        let reach_metadata = || {
            assert_eq!(next(DONE, 0), WINDOWS);
            assert_eq!(next(WINDOWS, 0), PAYLOAD);
            assert_eq!(next(PAYLOAD, 0), METADATA);
        };
        reach_metadata();
        assert_eq!(next(METADATA, EIO), EIO);
        reach_metadata();
        fk_silk_sync_dirty(&sync);
        assert_eq!(next(METADATA, 0), DONE);
        reach_metadata();
        assert_eq!(next(METADATA, 0), DONE);
        assert_eq!(next(DONE, 0), DONE);
    }

    #[test]
    fn queued_redirty_requires_new_pages_and_barrier_before_publication() {
        let mut state = State {
            metadata_dirty: true,
            ..State::default()
        };
        let changed = CLOSE | RETRY_DIRTY | MAPPING_DIRTY;
        assert_eq!(state.next(changed, DONE, 0), PAGES);
        assert_eq!(state.next(changed, PAGES, -28), -28);
        assert_eq!(state.next(changed, PAGES, 0), PAGES);
        assert_eq!(state.next(CLOSE | MAPPING_DIRTY, PAGES, 0), EIO);
        assert_eq!(state.next(CLOSE, PAGES, 0), WINDOWS);
        assert_eq!(state.next(CLOSE, WINDOWS, 0), PAYLOAD);
        assert_eq!(state.next(changed, PAYLOAD, 0), PAGES);
        assert_eq!(state.next(CLOSE, PAGES, 0), WINDOWS);
        assert_eq!(state.next(CLOSE, WINDOWS, 0), PAYLOAD);
        assert_eq!(state.next(CLOSE, PAYLOAD, 0), METADATA);
    }

    #[test]
    fn partial_sync_defers_metadata_and_inline_can_promote() {
        let mut state = State {
            metadata_dirty: true,
            ..State::default()
        };
        let range = FILE | FORCE | MAPPING_DIRTY;
        assert_eq!(state.next(range, DONE, 0), WINDOWS);
        assert_eq!(state.next(range, WINDOWS, 0), DONE);
        assert_eq!(state.next(range | FULL, DONE, 0), PAGES);
        assert_eq!(state.next(CLOSE, PAGES, 0), WINDOWS);
        assert_eq!(state.next(CLOSE, WINDOWS, 0), PAYLOAD);
        assert_eq!(state.next(CLOSE, PAYLOAD, 0), METADATA);
        assert_eq!(state.next(CLOSE, METADATA, 0), DONE);
        assert_eq!(state.next(FILE | FORCE, DONE, 0), WINDOWS);
        assert_eq!(state.next(FILE | FORCE, WINDOWS, 0), DONE);
    }
}
