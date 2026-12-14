//! Inode mapping page index and asynchronous read generation.
use std::collections::BTreeMap;
use std::sync::atomic::{AtomicI64, Ordering};
use std::sync::Mutex;

#[derive(Default)]
struct CachePages {
    entries: BTreeMap<u32, usize>,
    free: Vec<usize>,
    next: usize,
}

pub struct PageCache {
    pages: Mutex<CachePages>,
    read_version: AtomicI64,
}
#[no_mangle]
pub extern "C" fn fk_cache_new() -> *mut PageCache {
    Box::into_raw(Box::new(PageCache {
        pages: Mutex::new(CachePages::default()),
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
pub unsafe extern "C" fn fk_cache_count(cache: *mut PageCache) -> usize {
    cache
        .as_ref()
        .map_or(0, |c| c.pages.lock().unwrap().entries.len())
}
#[no_mangle]
pub unsafe extern "C" fn fk_cache_candidate(cache: *mut PageCache) -> usize {
    cache.as_ref().map_or(0, |c| {
        let pages = c.pages.lock().unwrap();
        pages.free.last().copied().unwrap_or(pages.next)
    })
}
#[no_mangle]
pub unsafe extern "C" fn fk_cache_insert(cache: *mut PageCache, page: u32, slot: usize) -> i32 {
    let Some(cache) = cache.as_ref() else {
        return 0;
    };
    let mut pages = cache.pages.lock().unwrap();
    if pages.entries.contains_key(&page) || pages.free.last().copied().unwrap_or(pages.next) != slot
    {
        return 0;
    }
    if pages.free.last().copied() == Some(slot) {
        pages.free.pop();
    } else {
        pages.next += 1;
    }
    pages.entries.insert(page, slot);
    1
}
#[no_mangle]
pub unsafe extern "C" fn fk_cache_find(cache: *mut PageCache, page: u32, slot: *mut usize) -> i32 {
    let (Some(cache), Some(slot)) = (cache.as_ref(), slot.as_mut()) else {
        return 0;
    };
    match cache.pages.lock().unwrap().entries.get(&page) {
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
    let mut pages = cache.pages.lock().unwrap();
    match pages.entries.remove(&page) {
        Some(value) => {
            pages.free.push(value);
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
        .entries
        .range(start..=end)
        .next()
        .map_or(u64::from(end) - u64::from(start) + 1, |(&page, _)| {
            u64::from(page - start)
        })
}
/// Wide scans use slot order; narrow scans use ascending page order.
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
    let mut values: Vec<_> = pages
        .entries
        .range(start..)
        .take_while(|(key, _)| u64::from(**key) < end)
        .map(|(_, &slot)| slot)
        .collect();
    if end.wrapping_sub(u64::from(start)) > pages.entries.len() as u64 {
        values.sort_unstable();
    }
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

/// Single-page writeback controller. No lock survives a host effect.
pub struct WritebackPlan {
    state: u8,
    length: i32,
    durable: bool,
    mapped: bool,
}
#[no_mangle]
pub extern "C" fn fk_writeback_new(length: i32, durable: i32) -> *mut WritebackPlan {
    Box::into_raw(Box::new(WritebackPlan {
        state: 0,
        length,
        durable: durable != 0,
        mapped: false,
    }))
}
#[no_mangle]
pub unsafe extern "C" fn fk_writeback_drop(plan: *mut WritebackPlan) {
    if !plan.is_null() {
        drop(Box::from_raw(plan));
    }
}
/// Effects: 1 query dirty; 2 peek page; 3 inspect record; 4 mapped write;
/// 5 buffered write; 6 durable flush; 7 complete. 0 finishes; negative is errno.
#[no_mangle]
pub unsafe extern "C" fn fk_writeback_next(plan: *mut WritebackPlan, reply: i32) -> i32 {
    let Some(p) = plan.as_mut() else {
        return -22;
    };
    if p.state >= 4 && p.state <= 6 && reply < 0 {
        p.state = 8;
        return reply;
    }
    match p.state {
        0 => {
            if p.length < 0 {
                p.state = 8;
                -22
            } else {
                p.state = 1;
                1
            }
        }
        1 => {
            if reply == 0 {
                p.state = 8;
                0
            } else {
                p.state = 2;
                2
            }
        }
        2 => {
            if reply == 0 || p.length == 0 {
                p.state = 7;
                7
            } else {
                p.state = 3;
                3
            }
        }
        3 => {
            p.mapped = reply != 0;
            if p.mapped {
                p.state = 4;
                4
            } else {
                p.state = 5;
                5
            }
        }
        4 => {
            p.state = 7;
            7
        }
        5 => {
            if p.durable {
                p.state = 6;
                6
            } else {
                p.state = 7;
                7
            }
        }
        6 => {
            p.state = 7;
            7
        }
        7 => {
            p.state = 8;
            0
        }
        _ => 0,
    }
}

#[repr(C)]
pub struct HolePlan {
    pub length: i64,
    pub head_page: u32,
    pub head_offset: i32,
    pub head_length: i32,
    pub tail_page: u32,
    pub tail_length: i32,
    pub start_page: u32,
    pub end_page: u32,
}
/// 0 is no-op, 1 is work, negative is errno.
#[no_mangle]
pub unsafe extern "C" fn fk_cache_hole(
    offset: i64,
    length: i64,
    size: i64,
    output: *mut HolePlan,
) -> i32 {
    let Some(output) = output.as_mut() else {
        return -22;
    };
    if offset < 0 || length <= 0 {
        return -22;
    }
    if offset >= size {
        return 0;
    }
    let length = length.min(size - offset);
    let end = offset + length;
    let mut start_page = (offset / 4096) as u32;
    let mut end_page = (end.wrapping_add(4095) / 4096) as u32;
    let head_offset = (offset % 4096) as i32;
    let head_page = start_page;
    let head_length = if head_offset != 0 {
        (4096 - i64::from(head_offset)).min(length) as i32
    } else {
        0
    };
    if head_offset != 0 {
        start_page = start_page.wrapping_add(1);
    }
    let tail_bytes = (end % 4096) as i32;
    let has_tail = tail_bytes != 0 && end_page > start_page;
    let tail_page = if has_tail {
        end_page.wrapping_sub(1)
    } else {
        0
    };
    if has_tail {
        end_page = end_page.wrapping_sub(1);
    }
    *output = HolePlan {
        length,
        head_page,
        head_offset,
        head_length,
        tail_page,
        tail_length: if has_tail { tail_bytes } else { 0 },
        start_page,
        end_page,
    };
    1
}

/// Batch writeback: obtain dirty snapshot, write each page, then durable flush.
pub struct WritebackBatch {
    state: u8,
    sync: bool,
    durable: bool,
    pages: Vec<u32>,
    cursor: usize,
}
#[no_mangle]
pub extern "C" fn fk_writeback_batch_new(sync: i32, durable: i32) -> *mut WritebackBatch {
    Box::into_raw(Box::new(WritebackBatch {
        state: 0,
        sync: sync != 0,
        durable: durable != 0,
        pages: Vec::new(),
        cursor: 0,
    }))
}
#[no_mangle]
pub unsafe extern "C" fn fk_writeback_batch_drop(p: *mut WritebackBatch) {
    if !p.is_null() {
        drop(Box::from_raw(p));
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_writeback_batch_pages(
    p: *mut WritebackBatch,
    pages: *const u32,
    count: usize,
) {
    if let Some(p) = p.as_mut() {
        p.pages = if count == 0 {
            Vec::new()
        } else if pages.is_null() {
            return;
        } else {
            std::slice::from_raw_parts(pages, count).to_vec()
        };
    }
}
/// Effects: 1 snapshot dirty pages, 2 sync output page, 3 flush. Negative is errno.
#[no_mangle]
pub unsafe extern "C" fn fk_writeback_batch_next(
    p: *mut WritebackBatch,
    reply: i32,
    page: *mut u32,
) -> i32 {
    let (Some(p), Some(page)) = (p.as_mut(), page.as_mut()) else {
        return -22;
    };
    if (p.state == 2 || p.state == 3) && reply < 0 {
        p.state = 4;
        return reply;
    }
    if p.state == 0 {
        if !p.sync {
            p.state = 4;
            return 0;
        }
        p.state = 1;
        return 1;
    }
    if p.state == 3 || p.state == 4 {
        p.state = 4;
        return 0;
    }
    if p.cursor < p.pages.len() {
        *page = p.pages[p.cursor];
        p.cursor += 1;
        p.state = 2;
        return 2;
    }
    if p.durable {
        p.state = 3;
        3
    } else {
        p.state = 4;
        0
    }
}

/// Size transition and shrink reconciliation effects in driver-safe order.
#[no_mangle]
pub unsafe extern "C" fn fk_cache_size_change(
    previous: i64,
    requested: i64,
    normalized: *mut i64,
) -> i32 {
    let Some(normalized) = normalized.as_mut() else {
        return 0;
    };
    *normalized = requested.max(0);
    (*normalized < previous) as i32
}
#[no_mangle]
pub extern "C" fn fk_cache_shrink_step(step: i32) -> i32 {
    if (0..6).contains(&step) {
        step + 1
    } else {
        0
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    // Match the sequential managed layout on both native and wasm32 targets.
    const _: () = {
        assert!(std::mem::size_of::<IoChunk>() == 12);
        assert!(std::mem::size_of::<HolePlan>() == 40);
        assert!(std::mem::offset_of!(HolePlan, head_page) == 8);
        assert!(std::mem::offset_of!(HolePlan, end_page) == 32);
    };

    #[test]
    fn sparse_range_does_not_narrow_the_exclusive_end_to_pointer_width() {
        unsafe {
            let c = fk_cache_new();
            assert_eq!(fk_cache_insert(c, 0, 0), 1);
            assert_eq!(fk_cache_insert(c, u32::MAX, 1), 1);
            let end = 1_u64 << 32;
            let mut slots = [usize::MAX; 2];
            assert_eq!(fk_cache_range(c, 0, end, slots.as_mut_ptr(), 2), 2);
            assert_eq!(slots, [0, 1]);
            assert_eq!(fk_cache_range(c, u32::MAX, end, slots.as_mut_ptr(), 1), 1);
            assert_eq!(slots[0], 1);
            assert_eq!(fk_cache_leading(c, 1, u32::MAX), end - 2);
            fk_cache_drop(c);
        }
    }

    #[test]
    fn shrink_order_and_size_normalization() {
        unsafe {
            let mut value = 0;
            assert_eq!(fk_cache_size_change(100, -1, &mut value), 1);
            assert_eq!(value, 0);
            assert_eq!(fk_cache_size_change(100, 100, &mut value), 0);
            assert_eq!(
                (0..7)
                    .map(|step| fk_cache_shrink_step(step))
                    .collect::<Vec<_>>(),
                vec![1, 2, 3, 4, 5, 6, 0]
            );
        }
    }
    #[test]
    fn batch_writeback_orders_pages_and_stops_on_error() {
        unsafe {
            let p = fk_writeback_batch_new(1, 1);
            let mut page = 0;
            assert_eq!(fk_writeback_batch_next(p, 0, &mut page), 1);
            let pages = [7, 9];
            fk_writeback_batch_pages(p, pages.as_ptr(), 2);
            assert_eq!(fk_writeback_batch_next(p, 0, &mut page), 2);
            assert_eq!(page, 7);
            assert_eq!(fk_writeback_batch_next(p, 0, &mut page), 2);
            assert_eq!(page, 9);
            assert_eq!(fk_writeback_batch_next(p, -5, &mut page), -5);
            fk_writeback_batch_drop(p);
            let p = fk_writeback_batch_new(1, 1);
            assert_eq!(fk_writeback_batch_next(p, 0, &mut page), 1);
            assert_eq!(fk_writeback_batch_next(p, 0, &mut page), 3);
            assert_eq!(fk_writeback_batch_next(p, 0, &mut page), 0);
            fk_writeback_batch_drop(p);
        }
    }
    #[test]
    fn writeback_effects_and_hole_boundaries() {
        unsafe {
            let plan = fk_writeback_new(5, 1);
            assert_eq!(fk_writeback_next(plan, 0), 1);
            assert_eq!(fk_writeback_next(plan, 1), 2);
            assert_eq!(fk_writeback_next(plan, 1), 3);
            assert_eq!(fk_writeback_next(plan, 0), 5);
            assert_eq!(fk_writeback_next(plan, 0), 6);
            assert_eq!(fk_writeback_next(plan, 0), 7);
            assert_eq!(fk_writeback_next(plan, 0), 0);
            fk_writeback_drop(plan);
            let plan = fk_writeback_new(5, 1);
            assert_eq!(fk_writeback_next(plan, 0), 1);
            assert_eq!(fk_writeback_next(plan, 1), 2);
            assert_eq!(fk_writeback_next(plan, 1), 3);
            assert_eq!(fk_writeback_next(plan, 1), 4);
            assert_eq!(fk_writeback_next(plan, -5), -5);
            fk_writeback_drop(plan);
            let mut hole = HolePlan {
                length: 0,
                head_page: 0,
                head_offset: 0,
                head_length: 0,
                tail_page: 0,
                tail_length: 0,
                start_page: 0,
                end_page: 0,
            };
            assert_eq!(fk_cache_hole(100, 9000, 10000, &mut hole), 1);
            assert_eq!(
                (hole.head_page, hole.head_offset, hole.head_length),
                (0, 100, 3996)
            );
            assert_eq!(
                (
                    hole.start_page,
                    hole.end_page,
                    hole.tail_page,
                    hole.tail_length
                ),
                (1, 2, 2, 908)
            );
            assert_eq!(fk_cache_hole(0, 1, 0, &mut hole), 0);
            assert_eq!(fk_cache_hole(-1, 1, 100, &mut hole), -22);
            let base = 1_i64 << 32;
            assert_eq!(fk_cache_hole(base + 5, 20, base + 12, &mut hole), 1);
            assert_eq!((hole.head_page, hole.head_offset), (1 << 20, 5));
            assert_eq!((hole.head_length, hole.tail_length), (7, 0));
            assert_eq!(hole.start_page, hole.end_page);
        }
    }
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
            assert_eq!(fk_cache_insert(c, 4, 0), 1);
            assert_eq!(fk_cache_insert(c, 4, 1), 0);
            assert_eq!(fk_cache_insert(c, 7, 1), 1);
            assert_eq!(fk_cache_find(c, 4, &mut slot), 1);
            assert_eq!(slot, 0);
            assert_eq!(fk_cache_leading(c, 1, 9), 3);
            let mut slots = [0; 2];
            assert_eq!(fk_cache_range(c, 0, 8, slots.as_mut_ptr(), 2), 2);
            assert_eq!(slots, [0, 1]);
            assert_eq!(fk_cache_remove(c, 4, &mut slot), 1);
            assert_eq!(fk_cache_remove(c, 4, &mut slot), 0);
            assert_eq!(fk_cache_version(c, 0), 0);
            assert_eq!(fk_cache_version(c, 1), 1);
            assert_eq!(fk_cache_version(c, 0), 1);
            fk_cache_drop(c);
        }
    }

    #[test]
    fn recycled_slots_and_range_order() {
        unsafe {
            let c = fk_cache_new();
            assert_eq!(fk_cache_candidate(c), 0);
            assert_eq!(fk_cache_insert(c, 4, 0), 1);
            assert_eq!(fk_cache_insert(c, 7, 1), 1);
            let mut slot = 0;
            assert_eq!(fk_cache_remove(c, 4, &mut slot), 1);
            assert_eq!(fk_cache_candidate(c), 0);
            assert_eq!(fk_cache_insert(c, 7, 0), 0);
            assert_eq!(fk_cache_candidate(c), 0);
            assert_eq!(fk_cache_insert(c, 8, 0), 1);
            assert_eq!(fk_cache_count(c), 2);
            let mut slots = [0; 2];
            assert_eq!(fk_cache_range(c, 0, 20, slots.as_mut_ptr(), 2), 2);
            assert_eq!(slots, [0, 1]);
            assert_eq!(fk_cache_range(c, 7, 9, slots.as_mut_ptr(), 2), 2);
            assert_eq!(slots, [1, 0]);
            fk_cache_drop(c);
        }
    }
}
