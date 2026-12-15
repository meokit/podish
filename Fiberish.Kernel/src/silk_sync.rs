//! Per-inode SilkFS writeback. No Rust lock is held during host I/O.
//! Queued writeback opens its metadata session only at publication.
use std::collections::BTreeSet;
use std::sync::Mutex;

#[derive(Default)]
pub struct SilkSync(Mutex<State>);

#[derive(Default)]
struct State {
    pages: BTreeSet<i64>,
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
        // A queued write or barrier may have raced a mapped store. Only
        // retry on success and while the caller has a retry available.
        if dirty && facts & RETRY_DIRTY != 0 && matches!(previous, PAGES | PAYLOAD) {
            self.pending_barrier = true;
            return PAGES;
        }
        match previous {
            DONE => {
                if facts & FILE != 0 {
                    if facts & FULL != 0 && dirty {
                        return PAGES;
                    }
                    if facts & FORCE != 0 || self.pending_barrier || self.metadata_dirty {
                        self.pending_barrier = true;
                        return WINDOWS;
                    }
                }
            }
            PAGES => {
                if dirty {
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
                    return if facts & FULL != 0 { EIO } else { DONE };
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
        state.pages.extend(first..=last);
        state.pending_barrier = true;
    }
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
    facts: i32,
    previous: i32,
    result: i32,
) -> i32 {
    sync.0.lock().unwrap().next(facts, previous, result)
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
    fn retry_each_stage_and_preserve_new_metadata_mutations() {
        let sync = SilkSync::default();
        let next = |previous, rc| fk_silk_sync_next(&sync, CLOSE, previous, rc);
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
