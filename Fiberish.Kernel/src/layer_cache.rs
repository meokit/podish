//! Per-provider OCI blob windows. Transport stays outside the mutex, and a
//! ticket can only publish into the exact window it originally requested.
use std::collections::{BTreeMap, VecDeque};
use std::sync::Mutex;

const ALIGNMENT: i64 = 128 * 1024;
const WINDOWS: usize = 64;
const TICKETS: usize = 64;
const AGAIN: i32 = -11;
const INVALID: i32 = -22;
const OVERFLOW: i32 = -75;

#[derive(PartialEq)]
struct Key {
    start: i64,
    length: i32,
    digest: Box<[u16]>,
}

impl Key {
    fn matches(&self, digest: &[u16], start: i64, length: i32) -> bool {
        self.start == start && self.length == length && self.digest.as_ref() == digest
    }
}

struct Ticket {
    // Terminal tickets retain only the count until the last subscriber leaves.
    pending: Option<Key>,
    subscribers: u32,
}

#[derive(Default)]
struct State {
    windows: VecDeque<(Key, Box<[u8]>)>,
    tickets: BTreeMap<i64, Ticket>,
    last: i64,
}

impl State {
    fn store(&mut self, key: Key, data: &[u8]) {
        if let Some(i) = self.windows.iter().position(|(k, _)| *k == key) {
            self.windows.remove(i);
        } else if self.windows.len() == WINDOWS {
            self.windows.pop_back();
        }
        self.windows.push_front((key, data.into()));
    }

    fn join(&mut self, digest: &[u16], start: i64, length: i32) -> i64 {
        for (&id, ticket) in &mut self.tickets {
            if ticket
                .pending
                .as_ref()
                .is_some_and(|k| k.matches(digest, start, length))
            {
                let Some(n) = ticket.subscribers.checked_add(1) else {
                    return OVERFLOW.into();
                };
                ticket.subscribers = n;
                return id;
            }
        }
        if self.tickets.len() == TICKETS {
            return AGAIN.into();
        }
        // Never recycle a cancelled ticket while its HTTP reply could arrive.
        let Some(id) = self.last.checked_add(1) else {
            return OVERFLOW.into();
        };
        self.last = id;
        self.tickets.insert(
            id,
            Ticket {
                pending: Some(Key {
                    start,
                    length,
                    digest: digest.into(),
                }),
                subscribers: 1,
            },
        );
        id
    }

    fn finish(&mut self, id: i64, data: Option<&[u8]>) -> i32 {
        let Some(ticket) = self.tickets.get_mut(&id) else {
            return 0;
        };
        let Some(key) = &ticket.pending else { return 0 };
        if data.is_some_and(|bytes| bytes.len() > key.length as usize) {
            return 0;
        }
        let key = ticket.pending.take().unwrap();
        if let Some(bytes) = data {
            self.store(key, bytes);
        }
        1
    }
}

#[derive(Default)]
pub struct LayerCache(Mutex<State>);

#[no_mangle]
pub extern "C" fn fk_layer_cache_new() -> *mut LayerCache {
    Box::into_raw(Box::default())
}

/// # Safety
/// The owning SafeHandle has released all borrowed references.
#[no_mangle]
pub unsafe extern "C" fn fk_layer_cache_free(cache: *mut LayerCache) {
    unsafe { drop(Box::from_raw(cache)) }
}

#[no_mangle]
pub extern "C" fn fk_layer_cache_plan(
    _cache: &LayerCache,
    data_offset: i64,
    offset: i64,
    count: i32,
    start: &mut i64,
    length: &mut i32,
    skip: &mut i32,
) -> i32 {
    (*start, *length, *skip) = (0, 0, 0);
    if data_offset < 0 || offset < 0 || count < 0 {
        return INVALID;
    }
    let Some(absolute) = data_offset.checked_add(offset) else {
        return OVERFLOW;
    };
    let prefix = absolute % ALIGNMENT;
    let aligned = absolute - prefix;
    let needed = (prefix + i64::from(count)).max(1);
    let rounded = (needed + ALIGNMENT - 1) / ALIGNMENT * ALIGNMENT;
    if rounded > i32::MAX.into() || aligned.checked_add(rounded - 1).is_none() {
        return OVERFLOW;
    }
    (*start, *length, *skip) = (aligned, rounded as i32, prefix as i32);
    0
}

// Keys use ordinal UTF-16 comparison, matching the original .NET string keys.
unsafe fn window_digest<'a>(
    digest: *const u16,
    size: i32,
    start: i64,
    length: i32,
) -> Option<&'a [u16]> {
    if digest.is_null()
        || size <= 0
        || size as usize > isize::MAX as usize / 2
        || start < 0
        || length <= 0
        || start.checked_add(i64::from(length) - 1).is_none()
    {
        return None;
    }
    Some(unsafe { std::slice::from_raw_parts(digest, size as usize) })
}

unsafe fn payload<'a>(source: *const u8, count: i32) -> Option<&'a [u8]> {
    if count == 0 {
        Some(&[])
    } else if count < 0 || source.is_null() {
        None
    } else {
        Some(unsafe { std::slice::from_raw_parts(source, count as usize) })
    }
}

/// # Safety
/// The digest string and writable span are pinned for this call.
#[no_mangle]
pub unsafe extern "C" fn fk_layer_cache_read(
    cache: &LayerCache,
    digest: *const u16,
    size: i32,
    start: i64,
    length: i32,
    skip: i32,
    destination: *mut u8,
    capacity: i32,
) -> i32 {
    let Some(digest) = (unsafe { window_digest(digest, size, start, length) }) else {
        return INVALID;
    };
    if skip < 0 || capacity < 0 || (capacity > 0 && destination.is_null()) {
        return INVALID;
    }
    let mut state = cache.0.lock().unwrap();
    let windows = &mut state.windows;
    let Some(i) = windows
        .iter()
        .position(|(k, _)| k.matches(digest, start, length))
    else {
        return AGAIN;
    };
    if i > 0 {
        let hit = windows.remove(i).unwrap();
        windows.push_front(hit);
    }
    let bytes = windows[0].1.get(skip as usize..).unwrap_or_default();
    let copied = bytes.len().min(capacity as usize);
    if copied > 0 {
        unsafe { std::ptr::copy_nonoverlapping(bytes.as_ptr(), destination, copied) };
    }
    copied as i32
}

/// # Safety
/// The digest string and source span are pinned for this call.
#[no_mangle]
pub unsafe extern "C" fn fk_layer_cache_store(
    cache: &LayerCache,
    digest: *const u16,
    size: i32,
    start: i64,
    length: i32,
    source: *const u8,
    count: i32,
) {
    let Some(digest) = (unsafe { window_digest(digest, size, start, length) }) else {
        return;
    };
    let Some(bytes) = (unsafe { payload(source, count) }) else {
        return;
    };
    if count <= length {
        cache.0.lock().unwrap().store(
            Key {
                start,
                length,
                digest: digest.into(),
            },
            bytes,
        );
    }
}

/// # Safety
/// The digest string is pinned for this call.
#[no_mangle]
pub unsafe extern "C" fn fk_layer_cache_join(
    cache: &LayerCache,
    digest: *const u16,
    size: i32,
    start: i64,
    length: i32,
) -> i64 {
    let Some(digest) = (unsafe { window_digest(digest, size, start, length) }) else {
        return INVALID.into();
    };
    cache.0.lock().unwrap().join(digest, start, length)
}

#[no_mangle]
pub extern "C" fn fk_layer_cache_leave(cache: &LayerCache, id: i64) -> i32 {
    let mut state = cache.0.lock().unwrap();
    let Some(ticket) = state.tickets.get_mut(&id) else {
        return 0;
    };
    ticket.subscribers -= 1;
    if ticket.subscribers != 0 {
        return 0;
    }
    state.tickets.remove(&id);
    1
}

/// # Safety
/// The source span is pinned for this call.
#[no_mangle]
pub unsafe extern "C" fn fk_layer_cache_complete(
    cache: &LayerCache,
    id: i64,
    source: *const u8,
    count: i32,
) -> i32 {
    let Some(bytes) = (unsafe { payload(source, count) }) else {
        return 0;
    };
    cache.0.lock().unwrap().finish(id, Some(bytes))
}

#[no_mangle]
pub extern "C" fn fk_layer_cache_fail(cache: &LayerCache, id: i64) -> i32 {
    cache.0.lock().unwrap().finish(id, None)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::ptr::{null, null_mut};

    const DIGEST: [u16; 2] = [65, 66];

    fn join(cache: &LayerCache, start: i64) -> i64 {
        unsafe { fk_layer_cache_join(cache, DIGEST.as_ptr(), 2, start, 4) }
    }

    fn read(cache: &LayerCache, start: i64, skip: i32, out: &mut [u8]) -> i32 {
        unsafe {
            fk_layer_cache_read(
                cache,
                DIGEST.as_ptr(),
                2,
                start,
                4,
                skip,
                out.as_mut_ptr(),
                out.len() as i32,
            )
        }
    }

    fn store(cache: &LayerCache, start: i64, bytes: &[u8]) {
        unsafe {
            fk_layer_cache_store(
                cache,
                DIGEST.as_ptr(),
                2,
                start,
                4,
                bytes.as_ptr(),
                bytes.len() as i32,
            );
        }
    }

    fn complete(cache: &LayerCache, ticket: i64, bytes: &[u8]) -> i32 {
        unsafe { fk_layer_cache_complete(cache, ticket, bytes.as_ptr(), bytes.len() as i32) }
    }

    #[test]
    fn plans_absolute_crossing_and_checks_overflow_before_narrowing() {
        let cache = LayerCache::default();
        let plan = |base, offset, count| {
            let (mut start, mut len, mut skip) = (-1, -1, -1);
            let code =
                fk_layer_cache_plan(&cache, base, offset, count, &mut start, &mut len, &mut skip);
            (code, start, len, skip)
        };
        let w = ALIGNMENT as i32;
        assert_eq!(plan(0, 0, 0), (0, 0, w, 0));
        assert_eq!(plan(ALIGNMENT - 1, 1, w), (0, ALIGNMENT, w, 0));
        assert_eq!(
            plan(ALIGNMENT, ALIGNMENT - 1, 2),
            (0, ALIGNMENT, 2 * w, w - 1)
        );
        assert_eq!(plan(-1, 1, 1).0, INVALID);
        assert_eq!(plan(0, -1, 1).0, INVALID);
        assert_eq!(plan(0, 0, -1).0, INVALID);
        assert_eq!(plan(i64::MAX, 1, 1), (OVERFLOW, 0, 0, 0));
        assert_eq!(plan(i64::MAX, 0, 2).0, OVERFLOW);
        assert_eq!(plan(0, 0, i32::MAX).0, OVERFLOW);
    }

    #[test]
    fn exact_window_identity_and_owned_short_or_empty_payload() {
        let cache = LayerCache::default();
        let mut out = [0; 3];
        let mut source = [1, 2, 3];
        assert_eq!(read(&cache, 4, 0, &mut out), AGAIN);
        store(&cache, 4, &source);
        source.fill(0);
        store(&cache, 4, &[0; 5]);
        assert_eq!(read(&cache, 4, 1, &mut out), 2);
        assert_eq!(out, [2, 3, 0]);
        assert_eq!(read(&cache, 4, 0, &mut out[..1]), 1);
        assert_eq!(out[0], 1);
        assert_eq!(read(&cache, 4, 4, &mut out), 0);
        assert_eq!(read(&cache, 4, -1, &mut out), INVALID);
        unsafe {
            assert_eq!(
                fk_layer_cache_read(&cache, DIGEST.as_ptr(), 2, 4, 8, 0, null_mut(), 0),
                AGAIN
            );
            assert_eq!(
                fk_layer_cache_read(&cache, [65, 98].as_ptr(), 2, 4, 4, 0, null_mut(), 0),
                AGAIN
            );
            fk_layer_cache_store(&cache, DIGEST.as_ptr(), 2, 4, 4, null(), 0);
            assert_eq!(
                fk_layer_cache_read(&cache, DIGEST.as_ptr(), 2, 4, 4, 0, null_mut(), 0),
                0
            );
        }
        assert_eq!(read(&cache, 4, 0, &mut out), 0);
    }

    #[test]
    fn eviction_respects_reads_and_replacement() {
        let cache = LayerCache::default();
        for i in 0..64 {
            store(&cache, i, &[i as u8]);
        }
        let mut out = [0];
        assert_eq!(read(&cache, 0, 0, &mut out), 1);
        store(&cache, 1, &[99]);
        store(&cache, 64, &[64]);
        assert_eq!(read(&cache, 2, 0, &mut out), AGAIN);
        assert_eq!(read(&cache, 0, 0, &mut out), 1);
        assert_eq!(read(&cache, 1, 0, &mut out), 1);
        assert_eq!(out, [99]);
        assert_eq!(read(&cache, 3, 0, &mut out), 1);
    }

    #[test]
    fn concurrent_join_partial_leave_and_single_completion() {
        let cache = LayerCache::default();
        let id = join(&cache, 0);
        assert!(id > 0);
        std::thread::scope(|s| {
            for _ in 0..8 {
                let cache = &cache;
                s.spawn(move || assert_eq!(join(cache, 0), id));
            }
        });
        for _ in 0..8 {
            assert_eq!(fk_layer_cache_leave(&cache, id), 0);
        }
        assert_eq!(complete(&cache, id, &[0; 5]), 0);
        assert_eq!(complete(&cache, id, &[42]), 1);
        assert_eq!(complete(&cache, id, &[43]), 0);
        assert_eq!(fk_layer_cache_fail(&cache, id), 0);
        let next = join(&cache, 0);
        assert!(next > id);
        assert_eq!(fk_layer_cache_leave(&cache, id), 1);
        assert_eq!(fk_layer_cache_leave(&cache, id), 0);
        assert_eq!(fk_layer_cache_leave(&cache, next), 1);
        let mut out = [0];
        assert_eq!(read(&cache, 0, 0, &mut out), 1);
        assert_eq!(out, [42]);
    }

    #[test]
    fn late_reply_cannot_overwrite_retry_after_cancellation_or_failure() {
        let cache = LayerCache::default();
        let cancelled = join(&cache, 0);
        assert_eq!(fk_layer_cache_leave(&cache, cancelled), 1);
        let failed = join(&cache, 0);
        assert!(failed > cancelled);
        assert_eq!(fk_layer_cache_fail(&cache, failed), 1);
        assert_eq!(fk_layer_cache_fail(&cache, failed), 0);
        assert_eq!(read(&cache, 0, 0, &mut [0]), AGAIN);
        let retry = join(&cache, 0);
        assert!(retry > failed);
        assert_eq!(
            unsafe { fk_layer_cache_complete(&cache, retry, null(), 0) },
            1
        );
        assert_eq!(complete(&cache, cancelled, &[1]), 0);
        assert_eq!(complete(&cache, failed, &[1]), 0);
        assert_eq!(read(&cache, 0, 0, &mut [0]), 0);
        assert_eq!(fk_layer_cache_leave(&cache, failed), 1);
        assert_eq!(fk_layer_cache_leave(&cache, retry), 1);
        cache.0.lock().unwrap().last = i64::MAX;
        assert_eq!(join(&cache, 0), i64::from(OVERFLOW));
    }

    #[test]
    fn saturated_queue_still_joins_pending_and_waits_for_final_leave() {
        let cache = LayerCache::default();
        let first = join(&cache, 0);
        for i in 1..64 {
            assert!(join(&cache, i) > first);
        }
        assert_eq!(join(&cache, 64), i64::from(AGAIN));
        assert_eq!(join(&cache, 0), first);
        assert_eq!(fk_layer_cache_fail(&cache, first), 1);
        assert_eq!(fk_layer_cache_leave(&cache, first), 0);
        assert_eq!(join(&cache, 0), i64::from(AGAIN));
        assert_eq!(fk_layer_cache_leave(&cache, first), 1);
        assert!(join(&cache, 64) > first);
    }
}
