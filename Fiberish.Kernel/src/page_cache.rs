//! Inode mapping page index and asynchronous read generation.
use std::collections::BTreeMap;
use std::sync::atomic::{AtomicI64, Ordering};
use std::sync::Mutex;

pub struct PageCache {
    pages: Mutex<BTreeMap<u32, usize>>,
    read_version: AtomicI64,
}
#[no_mangle]
pub extern "C" fn fk_cache_new() -> *mut PageCache {
    Box::into_raw(Box::new(PageCache {
        pages: Mutex::new(BTreeMap::new()),
        read_version: AtomicI64::new(0),
    }))
}
#[no_mangle]
pub unsafe extern "C" fn fk_cache_drop(cache: *mut PageCache) {
    if !cache.is_null() {
        drop(Box::from_raw(cache));
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_cache_version(cache: *mut PageCache, invalidate: i32) -> i64 {
    let Some(cache) = cache.as_ref() else {
        return 0;
    };
    if invalidate != 0 {
        cache
            .read_version
            .fetch_add(1, Ordering::SeqCst)
            .wrapping_add(1)
    } else {
        cache.read_version.load(Ordering::SeqCst)
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_cache_insert(cache: *mut PageCache, page: u32, slot: usize) -> i32 {
    let Some(cache) = cache.as_ref() else {
        return 0;
    };
    use std::collections::btree_map::Entry;
    match cache.pages.lock().unwrap().entry(page) {
        Entry::Vacant(e) => {
            e.insert(slot);
            1
        }
        Entry::Occupied(_) => 0,
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_cache_find(cache: *mut PageCache, page: u32, slot: *mut usize) -> i32 {
    let (Some(cache), Some(slot)) = (cache.as_ref(), slot.as_mut()) else {
        return 0;
    };
    match cache.pages.lock().unwrap().get(&page) {
        Some(value) => {
            *slot = *value;
            1
        }
        None => 0,
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_cache_remove(
    cache: *mut PageCache,
    page: u32,
    slot: *mut usize,
) -> i32 {
    let (Some(cache), Some(slot)) = (cache.as_ref(), slot.as_mut()) else {
        return 0;
    };
    match cache.pages.lock().unwrap().remove(&page) {
        Some(value) => {
            *slot = value;
            1
        }
        None => 0,
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_cache_leading(cache: *mut PageCache, start: u32, end: u32) -> u64 {
    let Some(cache) = cache.as_ref() else {
        return 0;
    };
    if end < start {
        return 0;
    }
    let pages = cache.pages.lock().unwrap();
    pages
        .range(start..=end)
        .next()
        .map_or(u64::from(end) - u64::from(start) + 1, |(&page, _)| {
            u64::from(page - start)
        })
}
/// Write matching slot IDs in ascending page order if capacity is sufficient.
#[no_mangle]
pub unsafe extern "C" fn fk_cache_range(
    cache: *mut PageCache,
    start: u32,
    end: u64,
    output: *mut usize,
    capacity: usize,
) -> usize {
    let Some(cache) = cache.as_ref() else {
        return 0;
    };
    let pages = cache.pages.lock().unwrap();
    let values: Vec<_> = pages
        .range(start..)
        .take_while(|(key, _)| u64::from(**key) < end)
        .map(|(_, &slot)| slot)
        .collect();
    if !output.is_null() && capacity >= values.len() {
        std::ptr::copy_nonoverlapping(values.as_ptr(), output, values.len());
    }
    values.len()
}

/// Writeback actions: error, skip, complete without I/O, or write a resident page.
#[no_mangle]
pub extern "C" fn fk_cache_sync_action(length: i32, dirty: i32, resident: i32) -> i32 {
    if length < 0 {
        -22
    } else if dirty == 0 {
        0
    } else if resident == 0 || length == 0 {
        1
    } else {
        2
    }
}
#[no_mangle]
pub extern "C" fn fk_cache_reclaim(dirty: i32) -> i32 {
    (dirty == 0) as i32
}
/// Shrinking an unaligned nonempty file retires its host-mapped tail page.
#[no_mangle]
pub unsafe extern "C" fn fk_cache_shrink_tail(size: i64, page: *mut u32) -> i32 {
    if size <= 0 || size % 4096 == 0 || page.is_null() {
        return 0;
    }
    *page = (size / 4096) as u32;
    1
}
#[no_mangle]
pub extern "C" fn fk_cache_durable(mode: i32) -> i32 {
    (mode == 1) as i32
}

#[repr(C)]
pub struct IoChunk {
    pub index: u32,
    pub offset: i32,
    pub length: i32,
}
/// Plan one read or write chunk; return zero at EOF.
#[no_mangle]
pub unsafe extern "C" fn fk_cache_chunk(
    cursor: i64,
    remaining: i32,
    file_size: i64,
    read: i32,
    chunk: *mut IoChunk,
) -> i32 {
    let Some(chunk) = chunk.as_mut() else {
        return 0;
    };
    let offset = (cursor & 4095) as i32;
    let mut length = remaining.min(4096 - offset);
    if read != 0 {
        let file_remaining = file_size.wrapping_sub(cursor);
        if file_remaining <= 0 {
            return 0;
        }
        length = i64::from(length).min(file_remaining) as i32;
    }
    if length <= 0 {
        return 0;
    }
    *chunk = IoChunk {
        index: (cursor / 4096) as u32,
        offset,
        length,
    };
    1
}
#[no_mangle]
pub extern "C" fn fk_cache_prefill(page: u32, file_size: i64, full_write: i32) -> i32 {
    if full_write != 0 {
        return 0;
    }
    file_size
        .wrapping_sub(i64::from(page) * 4096)
        .clamp(0, 4096) as i32
}

#[no_mangle]
pub extern "C" fn fk_cache_host_mapped(found: i32, backing: i32) -> i32 {
    (found != 0 && backing == 1) as i32
}
#[no_mangle]
pub extern "C" fn fk_cache_write_prefill(
    offset: i32,
    length: i32,
    page: u32,
    file_size: i64,
) -> i32 {
    if (offset == 0 && length == 4096) || i64::from(page) * 4096 >= file_size {
        return 0;
    }
    fk_cache_prefill(page, file_size, 0)
}
#[no_mangle]
pub extern "C" fn fk_cache_partial(completed: i32, error: i32) -> i32 {
    if completed > 0 {
        completed
    } else {
        error
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn chunk_and_prefill_policy() {
        unsafe {
            let mut chunk = IoChunk {
                index: 0,
                offset: 0,
                length: 0,
            };
            assert_eq!(fk_cache_chunk(4094, 5, 4097, 1, &mut chunk), 1);
            assert_eq!((chunk.index, chunk.offset, chunk.length), (0, 4094, 2));
            assert_eq!(fk_cache_chunk(4097, 5, 4097, 1, &mut chunk), 0);
            assert_eq!(fk_cache_chunk(4097, 5, 0, 0, &mut chunk), 1);
            assert_eq!((chunk.index, chunk.offset, chunk.length), (1, 1, 5));
            assert_eq!(fk_cache_prefill(1, 4097, 0), 1);
            assert_eq!(fk_cache_prefill(1, 4097, 1), 0);
        }
    }
    #[test]
    fn sync_and_truncation_policy() {
        assert_eq!(fk_cache_sync_action(-1, 0, 0), -22);
        assert_eq!(fk_cache_sync_action(1, 0, 0), 0);
        assert_eq!(fk_cache_sync_action(0, 1, 1), 1);
        assert_eq!(fk_cache_sync_action(1, 1, 1), 2);
        assert_eq!(fk_cache_reclaim(1), 0);
        let mut page = 0;
        unsafe {
            assert_eq!(fk_cache_shrink_tail(4097, &mut page), 1);
            assert_eq!(page, 1);
            assert_eq!(fk_cache_shrink_tail(4096, &mut page), 0);
        }
    }
    #[test]
    fn insertion_lifetime_range_and_generation() {
        unsafe {
            let c = fk_cache_new();
            let mut slot = 0;
            assert_eq!(fk_cache_insert(c, 4, 8), 1);
            assert_eq!(fk_cache_insert(c, 4, 9), 0);
            assert_eq!(fk_cache_insert(c, 7, 1), 1);
            assert_eq!(fk_cache_find(c, 4, &mut slot), 1);
            assert_eq!(slot, 8);
            assert_eq!(fk_cache_leading(c, 1, 9), 3);
            let mut slots = [0; 2];
            assert_eq!(fk_cache_range(c, 0, 8, slots.as_mut_ptr(), 2), 2);
            assert_eq!(slots, [8, 1]);
            assert_eq!(fk_cache_remove(c, 4, &mut slot), 1);
            assert_eq!(fk_cache_remove(c, 4, &mut slot), 0);
            assert_eq!(fk_cache_version(c, 0), 0);
            assert_eq!(fk_cache_version(c, 1), 1);
            assert_eq!(fk_cache_version(c, 0), 1);
            fk_cache_drop(c);
        }
    }
}
