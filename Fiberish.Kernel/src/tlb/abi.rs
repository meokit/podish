//! Flat C ABI over [`TlbLog`].
//!
//! # Contract
//!
//! - [`fk_tlb_api_v1`] returns one static immutable [`FkTlbApiV1`] table only
//!   for the exact native `sizeof(FkTlbApiV1)`; otherwise it returns null. The
//!   table holds only C types and function pointers, never Rust-internal layout.
//! - Handles are the opaque, aligned pointers returned by `create`. A live
//!   handle may be shared by concurrent calls. `destroy` requires that exact
//!   live handle once, with no callbacks running or following; `destroy(nullptr)`
//!   is a no-op. Null and misaligned pointers are rejected without
//!   dereferencing, but arbitrary dangling non-null handle addresses are not
//!   detected and violate this contract.
//! - Required pointers (handle, `from`, `out`) must be non-null and aligned for
//!   their Rust C type; page pointers must be aligned for `u32`. Page pointers
//!   may be null only when `count`/`capacity` is zero. Non-empty page inputs and
//!   outputs, including output backing, must be valid initialized arrays. All
//!   referenced storage must remain live for the whole call.
//! - Inputs are shared read-only for the duration of a call: `publish_pages`
//!   token arrays and `from` cursors. Callers must keep them valid and
//!   unmodified, and must not overlap them with the opaque handle storage.
//!   Outputs (`out` structs and `pages` backing) must be initialized, exclusively
//!   writable for the entire call, and disjoint from inputs, each other, and
//!   handle storage.
//! - Null/misaligned required pointers, impossible lengths whose byte size
//!   exceeds `isize::MAX`, wrapping pointer ranges, and forbidden overlaps are
//!   rejected with `0` (ignored for a null/misaligned `destroy` handle) before
//!   dereferencing the handle or inputs, writing outputs, or mutating the log.
//!   Publication exhaustion returns `0` without mutating the log; callers must
//!   still supply valid shared inputs because valid calls may read inputs before
//!   a publication is rejected. `cursor` and `read_since` never advance caller
//!   cursors; callers adopt `through` after applying local flushes.

use std::ffi::c_void;
use std::mem::{align_of, offset_of, size_of};
use std::ptr;
use std::slice;

use super::{TlbChange, TlbCursor, TlbLog, TLB_CAPACITY};

const CHANGE_UNCHANGED: u32 = 0;
const CHANGE_PAGES: u32 = 1;
const CHANGE_FLUSH_ALL: u32 = 2;

/// Caller-owned reader cursor. Mirrors C++ `FkTlbCursorV1`.
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct FkTlbCursorV1 {
    /// Identity of the log that produced this cursor.
    pub identity: u64,
    /// Publication sequence included by this cursor.
    pub sequence: u64,
}

impl FkTlbCursorV1 {
    fn from_rust(cursor: TlbCursor) -> Self {
        Self {
            identity: cursor.identity,
            sequence: cursor.sequence,
        }
    }

    fn into_rust(self) -> TlbCursor {
        TlbCursor {
            identity: self.identity,
            sequence: self.sequence,
        }
    }
}

/// Result of `read_since`. Mirrors C++ `FkTlbReadV1`.
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct FkTlbReadV1 {
    /// Coherent current cursor through which all local flushes are applied.
    pub through: FkTlbCursorV1,
    /// `CHANGE_UNCHANGED`, `CHANGE_PAGES`, or `CHANGE_FLUSH_ALL`.
    pub change: u32,
    /// Number of page tokens written; nonzero only for `CHANGE_PAGES`.
    pub count: u32,
}

/// Static function table. Mirrors C++ `FkTlbApiV1`.
#[repr(C)]
#[derive(Clone, Copy)]
pub struct FkTlbApiV1 {
    /// ABI version, always `1`.
    pub version: u32,
    /// `sizeof(FkTlbApiV1)` in bytes.
    pub size: u32,
    /// Allocates a live handle, or null if the identity space is exhausted.
    pub create: unsafe extern "C" fn() -> *mut c_void,
    /// Destroys a live handle; null is a no-op.
    pub destroy: unsafe extern "C" fn(*mut c_void),
    /// Writes the current baseline cursor.
    pub cursor: unsafe extern "C" fn(*const c_void, *mut FkTlbCursorV1) -> i32,
    /// Publishes `count` page tokens, or one full flush when `count > 1024`.
    pub publish_pages: unsafe extern "C" fn(*const c_void, *const u32, usize) -> i32,
    /// Publishes one full flush.
    pub publish_all: unsafe extern "C" fn(*const c_void) -> i32,
    /// Reads changes after `from` without advancing any caller cursor.
    pub read_since: unsafe extern "C" fn(
        *const c_void,
        *const FkTlbCursorV1,
        *mut u32,
        usize,
        *mut FkTlbReadV1,
    ) -> i32,
}

const _: () = {
    assert!(size_of::<FkTlbCursorV1>() == 16);
    assert!(offset_of!(FkTlbCursorV1, identity) == 0);
    assert!(offset_of!(FkTlbCursorV1, sequence) == 8);

    assert!(size_of::<FkTlbReadV1>() == 24);
    assert!(offset_of!(FkTlbReadV1, through) == 0);
    assert!(offset_of!(FkTlbReadV1, change) == 16);
    assert!(offset_of!(FkTlbReadV1, count) == 20);

    let ptr = size_of::<*const c_void>();
    assert!(size_of::<FkTlbApiV1>() == 8 + 6 * ptr);
    assert!(align_of::<FkTlbApiV1>() == align_of::<*const c_void>());
    assert!(offset_of!(FkTlbApiV1, version) == 0);
    assert!(offset_of!(FkTlbApiV1, size) == 4);
    assert!(offset_of!(FkTlbApiV1, create) == 8);
    assert!(offset_of!(FkTlbApiV1, destroy) == 8 + ptr);
    assert!(offset_of!(FkTlbApiV1, cursor) == 8 + 2 * ptr);
    assert!(offset_of!(FkTlbApiV1, publish_pages) == 8 + 3 * ptr);
    assert!(offset_of!(FkTlbApiV1, publish_all) == 8 + 4 * ptr);
    assert!(offset_of!(FkTlbApiV1, read_since) == 8 + 5 * ptr);

    // `read_since` casts `TlbChange::Pages(n)` to `u32`; n <= output len.
    assert!(TLB_CAPACITY <= u32::MAX as usize);
};

#[derive(Clone, Copy)]
struct Region {
    start: usize,
    end: usize,
}

fn region(ptr: *const c_void, len: usize) -> Option<Region> {
    let start = ptr as usize;
    Some(Region {
        start,
        end: start.checked_add(len)?,
    })
}

// Validates a non-null aligned pointer for `len` elements, with byte lengths
// within `isize::MAX` and a non-wrapping address range.
fn typed_region<T>(ptr: *const T, len: usize) -> Option<Region> {
    if ptr.is_null() || !ptr.is_aligned() {
        return None;
    }
    let bytes = len.checked_mul(size_of::<T>())?;
    if bytes > isize::MAX as usize {
        return None;
    }
    region(ptr.cast::<c_void>(), bytes)
}

fn pages_region(pages: *const u32, len: usize) -> Option<Region> {
    if pages.is_null() {
        return (len == 0).then_some(Region { start: 0, end: 0 });
    }
    typed_region(pages, len)
}

fn handle_region(handle: *const c_void) -> Option<Region> {
    typed_region(handle.cast::<TlbLog>(), 1)
}

fn valid_handle(handle: *const c_void) -> bool {
    handle_region(handle).is_some()
}

fn overlaps(a: Region, b: Region) -> bool {
    a.start != a.end && b.start != b.end && a.start < b.end && b.start < a.end
}

fn status(ok: bool) -> i32 {
    if ok {
        1
    } else {
        0
    }
}

unsafe extern "C" fn api_create() -> *mut c_void {
    match TlbLog::new() {
        Some(log) => Box::into_raw(Box::new(log)).cast::<c_void>(),
        None => ptr::null_mut(),
    }
}

unsafe extern "C" fn destroy(handle: *mut c_void) {
    if !valid_handle(handle) {
        return;
    }
    // SAFETY: the contract requires the exact live handle from `create` once,
    // with no callbacks still running.
    drop(unsafe { Box::from_raw(handle.cast::<TlbLog>()) });
}

unsafe extern "C" fn cursor(handle: *const c_void, out: *mut FkTlbCursorV1) -> i32 {
    let Some(handle_region) = handle_region(handle) else {
        return 0;
    };
    let Some(out_region) = typed_region(out, 1) else {
        return 0;
    };
    if overlaps(out_region, handle_region) {
        return 0;
    }
    // SAFETY: the handle is live per the contract and disjoint from `out`.
    let log = unsafe { &*handle.cast::<TlbLog>() };
    let value = FkTlbCursorV1::from_rust(log.cursor());
    // SAFETY: `out` is non-null, aligned, valid for writes, and disjoint.
    unsafe { out.write(value) };
    1
}

unsafe extern "C" fn publish_pages(handle: *const c_void, pages: *const u32, count: usize) -> i32 {
    let Some(handle_region) = handle_region(handle) else {
        return 0;
    };
    let Some(pages_region) = pages_region(pages, count) else {
        return 0;
    };
    if overlaps(pages_region, handle_region) {
        return 0;
    }
    // SAFETY: the handle is live per the contract and disjoint from `pages`.
    let log = unsafe { &*handle.cast::<TlbLog>() };
    let published = if count == 0 {
        log.publish_pages(&[])
    } else if count > TLB_CAPACITY {
        log.publish_all()
    } else {
        // SAFETY: `pages` is non-null, aligned, initialized for `count` tokens,
        // disjoint from the handle, and `count <= TLB_CAPACITY`.
        let tokens = unsafe { slice::from_raw_parts(pages, count) };
        log.publish_pages(tokens)
    };
    status(published.is_some())
}

unsafe extern "C" fn publish_all(handle: *const c_void) -> i32 {
    if !valid_handle(handle) {
        return 0;
    }
    // SAFETY: the handle is live per the contract.
    let log = unsafe { &*handle.cast::<TlbLog>() };
    status(log.publish_all().is_some())
}

unsafe extern "C" fn read_since(
    handle: *const c_void,
    from: *const FkTlbCursorV1,
    pages: *mut u32,
    capacity: usize,
    out: *mut FkTlbReadV1,
) -> i32 {
    let Some(handle_region) = handle_region(handle) else {
        return 0;
    };
    let Some(from_region) = typed_region(from, 1) else {
        return 0;
    };
    let Some(out_region) = typed_region(out, 1) else {
        return 0;
    };
    let Some(pages_region) = pages_region(pages, capacity) else {
        return 0;
    };
    if overlaps(from_region, handle_region)
        || overlaps(out_region, handle_region)
        || overlaps(pages_region, handle_region)
        || overlaps(out_region, from_region)
        || overlaps(out_region, pages_region)
        || overlaps(pages_region, from_region)
    {
        return 0;
    }

    // SAFETY: the handle is live per the contract and disjoint from outputs.
    let log = unsafe { &*handle.cast::<TlbLog>() };
    // SAFETY: `from` is non-null, aligned, initialized, and disjoint.
    let cursor = unsafe { from.read() }.into_rust();
    let output: &mut [u32] = if capacity == 0 {
        &mut []
    } else {
        // SAFETY: `pages` is aligned, initialized, exclusively writable for
        // `capacity` tokens, and disjoint from handle/input/out; the slice is
        // capped at `TLB_CAPACITY`.
        unsafe { slice::from_raw_parts_mut(pages, capacity.min(TLB_CAPACITY)) }
    };
    let read = log.read_since(cursor, output);
    let (change, count) = match read.change {
        TlbChange::Unchanged => (CHANGE_UNCHANGED, 0),
        // The compile-time bound above guarantees `n <= TLB_CAPACITY <= u32::MAX`.
        TlbChange::Pages(n) => (CHANGE_PAGES, n as u32),
        TlbChange::FlushAll => (CHANGE_FLUSH_ALL, 0),
    };
    let result = FkTlbReadV1 {
        through: FkTlbCursorV1::from_rust(read.through),
        change,
        count,
    };
    // SAFETY: `out` is non-null, aligned, valid for writes, and disjoint.
    unsafe { out.write(result) };
    1
}

static API: FkTlbApiV1 = FkTlbApiV1 {
    version: 1,
    size: size_of::<FkTlbApiV1>() as u32,
    create: api_create,
    destroy,
    cursor,
    publish_pages,
    publish_all,
    read_since,
};

/// Returns the static v1 table only when `size` is exactly
/// `sizeof(FkTlbApiV1)`; otherwise returns null.
#[no_mangle]
pub extern "C" fn fk_tlb_api_v1(size: usize) -> *const FkTlbApiV1 {
    if size == size_of::<FkTlbApiV1>() {
        &API
    } else {
        ptr::null()
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::tlb::{TlbLog, TLB_CAPACITY};
    use std::sync::atomic::Ordering;

    const SENTINEL: u32 = 0xDEAD_BEEF;
    const RAW: u64 = 0xDEAD_BEEF_DEAD_BEEF;

    fn api() -> &'static FkTlbApiV1 {
        let ptr = fk_tlb_api_v1(size_of::<FkTlbApiV1>());
        assert!(!ptr.is_null());
        // SAFETY: the accessor returns a pointer to the static table.
        unsafe { &*ptr }
    }

    struct Log {
        api: &'static FkTlbApiV1,
        handle: *mut c_void,
    }

    impl Log {
        fn new() -> Self {
            let api = api();
            // SAFETY: table callback contract; no handle arguments.
            let handle = unsafe { (api.create)() };
            assert!(!handle.is_null());
            assert!(valid_handle(handle));
            Self { api, handle }
        }

        fn cursor(&self) -> FkTlbCursorV1 {
            let mut mem = [0u64; 2];
            let out = mem.as_mut_ptr().cast::<FkTlbCursorV1>();
            // SAFETY: `out` is aligned and large enough for `FkTlbCursorV1`.
            let rc = unsafe { (self.api.cursor)(self.handle, out) };
            assert_eq!(rc, 1);
            // SAFETY: initialized on success.
            unsafe { out.read() }
        }

        fn publish(&self, pages: &[u32]) -> i32 {
            // SAFETY: `pages` is a valid initialized slice; empty is allowed.
            unsafe { (self.api.publish_pages)(self.handle, pages.as_ptr(), pages.len()) }
        }

        fn publish_all(&self) -> i32 {
            // SAFETY: live handle.
            unsafe { (self.api.publish_all)(self.handle) }
        }

        fn read(&self, from: &FkTlbCursorV1, pages: &mut [u32]) -> FkTlbReadV1 {
            let mut mem = [RAW; 3];
            let out = mem.as_mut_ptr().cast::<FkTlbReadV1>();
            let pages_ptr = if pages.is_empty() {
                ptr::null_mut()
            } else {
                pages.as_mut_ptr()
            };
            // SAFETY: all buffers are aligned, initialized, and disjoint.
            let rc =
                unsafe { (self.api.read_since)(self.handle, from, pages_ptr, pages.len(), out) };
            assert_eq!(rc, 1);
            // SAFETY: initialized on success.
            unsafe { out.read() }
        }
    }

    impl Drop for Log {
        fn drop(&mut self) {
            assert!(valid_handle(self.handle));
            // SAFETY: the handle is live and destroyed once here.
            unsafe { (self.api.destroy)(self.handle) };
        }
    }

    fn odd_ptr<T>(storage: &mut [u64; 4]) -> *mut T {
        assert_eq!(align_of::<u64>(), 8);
        storage
            .as_mut_ptr()
            .cast::<u8>()
            .wrapping_add(1)
            .cast::<T>()
    }

    fn assert_flush(read: FkTlbReadV1, pages: &[u32], through: FkTlbCursorV1) {
        assert_eq!(
            (read.change, read.count, read.through),
            (CHANGE_FLUSH_ALL, 0, through)
        );
        assert!(pages.iter().all(|&token| token == SENTINEL));
    }

    #[test]
    fn exact_table_size_and_layout() {
        let expected = size_of::<FkTlbApiV1>();
        assert_eq!(expected, 8 + 6 * size_of::<*const c_void>());
        assert_eq!(size_of::<FkTlbCursorV1>(), 16);
        assert_eq!(size_of::<FkTlbReadV1>(), 24);
        for size in [0, 1, expected - 1, expected + 1, expected / 2, usize::MAX] {
            assert!(fk_tlb_api_v1(size).is_null(), "size {size}");
        }
        let api = api();
        assert_eq!(fk_tlb_api_v1(expected), api as *const FkTlbApiV1);
        assert_eq!(api.version, 1);
        assert_eq!(api.size, expected as u32);
        for entry in [
            api.create as usize,
            api.destroy as usize,
            api.cursor as usize,
            api.publish_pages as usize,
            api.publish_all as usize,
            api.read_since as usize,
        ] {
            assert_ne!(entry, 0);
        }
        // SAFETY: destroying null is a no-op.
        unsafe { (api.destroy)(ptr::null_mut()) };
    }

    #[test]
    fn roundtrip_and_manual_cursor_advance() {
        let log = Log::new();
        let baseline = log.cursor();
        assert_eq!(baseline.sequence, 0);
        assert_ne!(baseline.identity, 0);

        // Null pages with zero count is an empty no-op.
        // SAFETY: null pages is allowed for count zero.
        assert_eq!(
            unsafe { (log.api.publish_pages)(log.handle, ptr::null(), 0) },
            1
        );
        let mut untouched = [SENTINEL; 2];
        let unchanged = log.read(&baseline, &mut untouched);
        assert_eq!(
            (unchanged.change, unchanged.count, unchanged.through),
            (CHANGE_UNCHANGED, 0, baseline)
        );
        assert_eq!(untouched, [SENTINEL; 2]);

        let tokens = [5u32, 6, 5];
        assert_eq!(log.publish(&tokens), 1);
        let mut pages = [SENTINEL; 4];
        let read = log.read(&baseline, &mut pages);
        assert_eq!(read.change, CHANGE_PAGES);
        assert_eq!(read.count, 3);
        assert_eq!(
            read.through,
            FkTlbCursorV1 {
                identity: baseline.identity,
                sequence: 3
            }
        );
        assert_eq!(&pages[..3], &tokens);
        assert_eq!(pages[3], SENTINEL);

        // The old cursor is not advanced; adopting `through` stops the repeat.
        let mut repeat = [SENTINEL; 3];
        assert_eq!(log.read(&baseline, &mut repeat).change, CHANGE_PAGES);
        assert_eq!(repeat, tokens);
        let mut adopted = [SENTINEL; 3];
        let idle = log.read(&read.through, &mut adopted);
        assert_eq!((idle.change, idle.count), (CHANGE_UNCHANGED, 0));
        assert_eq!(adopted, [SENTINEL; 3]);

        assert_eq!(log.publish_all(), 1);
        let mut flushed = [SENTINEL; 3];
        let flush = log.read(&read.through, &mut flushed);
        assert_eq!((flush.change, flush.count), (CHANGE_FLUSH_ALL, 0));
        assert_eq!(flush.through.sequence, 4);
        assert_eq!(flushed, [SENTINEL; 3]);
    }

    #[test]
    fn oversized_publish_flushes_and_capacity_boundary_pages() {
        let log = Log::new();
        let baseline = log.cursor();
        let exact = vec![7u32; TLB_CAPACITY];
        assert_eq!(log.publish(&exact), 1);
        let mut pages = vec![SENTINEL; TLB_CAPACITY];
        let read = log.read(&baseline, &mut pages);
        assert_eq!(read.change, CHANGE_PAGES);
        assert_eq!(read.count, TLB_CAPACITY as u32);
        assert_eq!(pages, exact);

        let after_exact = log.cursor();
        assert_eq!(after_exact.sequence, TLB_CAPACITY as u64);
        let extra = [9u32];
        assert_eq!(log.publish(&extra), 1);
        let current = log.cursor();
        let mut lagged = vec![SENTINEL; TLB_CAPACITY];
        let read = log.read(&baseline, &mut lagged);
        assert_flush(read, &lagged, current);

        let oversized = vec![7u32; TLB_CAPACITY + 1];
        assert_eq!(log.publish(&oversized), 1);
        let after_flush = log.cursor();
        assert_eq!(after_flush.sequence, current.sequence + 1);
        let mut flushed = [SENTINEL; 4];
        let read = log.read(&current, &mut flushed);
        assert_flush(read, &flushed, after_flush);
    }

    #[test]
    fn foreign_future_and_short_cursors_flush_all_untouched() {
        let log = Log::new();
        let other = Log::new();
        let baseline = log.cursor();
        assert_eq!(log.publish(&[1u32, 2, 3]), 1);
        let current = log.cursor();

        let future = FkTlbCursorV1 {
            identity: baseline.identity,
            sequence: baseline.sequence + 9,
        };
        let foreign = other.cursor();
        for (from, capacity) in [(baseline, 2usize), (foreign, 3), (future, 3)] {
            let mut pages = vec![SENTINEL; capacity];
            let read = log.read(&from, &mut pages);
            assert_flush(read, &pages, current);
        }

        assert_eq!(log.publish_all(), 1);
        let flushed = log.cursor();
        let mut pages = [SENTINEL; 3];
        let read = log.read(&baseline, &mut pages);
        assert_flush(read, &pages, flushed);
    }

    #[test]
    fn null_pages_only_allowed_for_zero_length() {
        let log = Log::new();
        let baseline = log.cursor();
        let mut mem = [RAW; 3];
        let out = mem.as_mut_ptr().cast::<FkTlbReadV1>();
        // SAFETY: null pages with zero capacity is allowed.
        let rc = unsafe { (log.api.read_since)(log.handle, &baseline, ptr::null_mut(), 0, out) };
        assert_eq!(rc, 1);
        // SAFETY: initialized on success.
        let read = unsafe { out.read() };
        assert_eq!(
            (read.change, read.count, read.through),
            (CHANGE_UNCHANGED, 0, baseline)
        );

        let token = [1u32];
        assert_eq!(log.publish(&token[..0]), 1);
        // SAFETY: null pages with zero count is allowed.
        assert_eq!(
            unsafe { (log.api.publish_pages)(log.handle, ptr::null(), 0) },
            1
        );
        assert_eq!(log.cursor(), baseline);

        let mut read_mem = [RAW; 3];
        let read_out = read_mem.as_mut_ptr().cast::<FkTlbReadV1>();
        // SAFETY: invalid calls are rejected before writes.
        assert_eq!(
            unsafe { (log.api.publish_pages)(log.handle, ptr::null(), 1) },
            0
        );
        assert_eq!(
            unsafe { (log.api.read_since)(log.handle, &baseline, ptr::null_mut(), 1, read_out) },
            0
        );
        assert_eq!(read_mem, [RAW; 3]);
        assert_eq!(log.cursor(), baseline);
    }

    #[test]
    fn invalid_pointers_lengths_and_overlaps_reject_untouched() {
        let log = Log::new();
        let baseline = log.cursor();
        assert_eq!(log.publish(&[7u32, 8]), 1);
        let state = log.cursor();
        let bus = [7u32, 8];

        // Misaligned handle derived from the live handle; never dereferenced.
        let misaligned_handle = log.handle.cast::<u8>().wrapping_add(1).cast::<c_void>();
        assert!(!valid_handle(misaligned_handle));

        let mut odd_cursor = [0u64; 4];
        let misaligned_cursor = odd_ptr::<FkTlbCursorV1>(&mut odd_cursor);
        let mut odd_read = [RAW; 4];
        let misaligned_read = odd_ptr::<FkTlbReadV1>(&mut odd_read);
        let mut odd_pages = [0u64; 4];
        let misaligned_pages = odd_ptr::<u32>(&mut odd_pages);
        let impossible = isize::MAX as usize / size_of::<u32>() + 1;

        let mut cursor_mem = [RAW; 2];
        let cursor_out = cursor_mem.as_mut_ptr().cast::<FkTlbCursorV1>();
        let mut read_mem = [RAW; 4];
        let read_out = read_mem.as_mut_ptr().cast::<FkTlbReadV1>();
        let mut pages = [SENTINEL; 4];
        let pages_ptr = pages.as_mut_ptr();
        let mut sample = [7u32, 8];
        let sample_ptr = sample.as_mut_ptr();
        let base_from = &baseline as *const FkTlbCursorV1;

        let null_handle: *const c_void = ptr::null();
        let cursor_cases: [(*const c_void, *mut FkTlbCursorV1); 5] = [
            (null_handle, cursor_out),
            (misaligned_handle, cursor_out),
            (log.handle, ptr::null_mut()),
            (log.handle, misaligned_cursor),
            (log.handle, log.handle.cast::<FkTlbCursorV1>()),
        ];
        for (handle, out) in cursor_cases {
            // SAFETY: invalid pointer combinations must be rejected.
            assert_eq!(unsafe { (log.api.cursor)(handle, out) }, 0);
        }
        assert_eq!(cursor_mem, [RAW; 2]);
        assert_eq!(odd_cursor, [0u64; 4]);
        assert_eq!(log.cursor(), state);

        let handle_as_pages = log.handle.cast::<u32>();
        let publish_cases: [(*const c_void, *const u32, usize); 8] = [
            (null_handle, bus.as_ptr(), 1),
            (misaligned_handle, bus.as_ptr(), 1),
            (log.handle, ptr::null(), 1),
            (log.handle, misaligned_pages, 1),
            (log.handle, misaligned_pages, 0),
            (log.handle, bus.as_ptr(), impossible),
            (log.handle, bus.as_ptr(), usize::MAX),
            (log.handle, handle_as_pages, 1),
        ];
        for (handle, pages_ptr, count) in publish_cases {
            // SAFETY: invalid pointer/length combinations must be rejected.
            assert_eq!(
                unsafe { (log.api.publish_pages)(handle, pages_ptr, count) },
                0
            );
        }
        for handle in [null_handle, misaligned_handle] {
            // SAFETY: invalid handles must be rejected.
            assert_eq!(unsafe { (log.api.publish_all)(handle) }, 0);
        }
        assert_eq!(log.cursor(), state);

        let baseline_copy = baseline;
        let mut alias_cursor = baseline_copy;
        let alias_base = &mut alias_cursor as *mut FkTlbCursorV1;
        let alias_from = alias_base.cast_const();
        let alias_pages = alias_base.cast::<u32>();
        let mut overlap = [0u64; 4];
        // SAFETY: writes a full cursor into initialized aligned storage.
        unsafe { overlap.as_mut_ptr().cast::<FkTlbCursorV1>().write(baseline) };
        let overlap_before = overlap;
        let overlap_from = overlap.as_ptr().cast::<FkTlbCursorV1>();
        let overlap_out = overlap.as_mut_ptr().cast::<FkTlbReadV1>();
        let read_mem_pages = read_mem.as_mut_ptr().cast::<u32>();
        let handle_as_read = log.handle.cast::<FkTlbReadV1>();
        let handle_as_cursor = log.handle.cast::<FkTlbCursorV1>();

        type ReadCase = (
            *const c_void,
            *const FkTlbCursorV1,
            *mut u32,
            usize,
            *mut FkTlbReadV1,
        );
        let read_cases: [ReadCase; 17] = [
            (null_handle, base_from, pages_ptr, 4, read_out),
            (misaligned_handle, base_from, pages_ptr, 4, read_out),
            (log.handle, ptr::null(), pages_ptr, 4, read_out),
            (log.handle, misaligned_cursor, pages_ptr, 4, read_out),
            (log.handle, base_from, pages_ptr, 4, ptr::null_mut()),
            (log.handle, base_from, pages_ptr, 4, misaligned_read),
            (log.handle, base_from, ptr::null_mut(), 1, read_out),
            (log.handle, base_from, misaligned_pages, 1, read_out),
            (log.handle, base_from, misaligned_pages, 0, read_out),
            (log.handle, base_from, sample_ptr, impossible, read_out),
            (log.handle, base_from, sample_ptr, usize::MAX, read_out),
            // Output pages overlap output read struct.
            (log.handle, base_from, read_mem_pages, 4, read_out),
            // Output pages overlap input cursor.
            (log.handle, alias_from, alias_pages, 4, read_out),
            // Output struct overlaps input cursor.
            (log.handle, overlap_from, pages_ptr, 4, overlap_out),
            // Outputs overlap handle.
            (log.handle, base_from, pages_ptr, 4, handle_as_read),
            (log.handle, base_from, handle_as_pages, 1, read_out),
            // Input cursor overlaps handle.
            (log.handle, handle_as_cursor, pages_ptr, 4, read_out),
        ];
        for (handle, from, pages_ptr, capacity, out) in read_cases {
            // SAFETY: invalid pointer/length/overlap combinations must be rejected.
            assert_eq!(
                unsafe { (log.api.read_since)(handle, from, pages_ptr, capacity, out) },
                0
            );
        }
        assert_eq!(cursor_mem, [RAW; 2]);
        assert_eq!(read_mem, [RAW; 4]);
        assert_eq!(pages, [SENTINEL; 4]);
        assert_eq!(odd_cursor, [0u64; 4]);
        assert_eq!(odd_read, [RAW; 4]);
        assert_eq!(odd_pages, [0u64; 4]);
        assert_eq!(alias_cursor, baseline_copy);
        assert_eq!(overlap, overlap_before);
        assert_eq!(sample, [7u32, 8]);
        assert_eq!(log.cursor(), state);
    }

    #[test]
    fn publication_exhaustion_is_checked_without_mutation() {
        let log = Log::new();
        // SAFETY: handle is the live `Box<TlbLog>` returned by `create`.
        let inner = unsafe { &*log.handle.cast::<TlbLog>() };
        {
            let mut state = inner.lock_state();
            state.entries[0] = 0x1234;
            state.sequence = u64::MAX - 1;
            state.last_flush_all = 0;
            inner.committed.store(state.sequence, Ordering::Release);
        }

        let entries_before = inner.lock_state().entries;
        let one = [0x5678u32];
        assert_eq!(log.publish(&one), 1);
        assert_eq!(log.cursor().sequence, u64::MAX);
        let entries_at_max = inner.lock_state().entries;
        assert_ne!(entries_at_max, entries_before);

        let oversized = vec![9u32; TLB_CAPACITY + 1];
        assert_eq!(log.publish(&one), 0);
        assert_eq!(log.publish(&oversized), 0);
        assert_eq!(log.publish_all(), 0);
        let state = inner.lock_state();
        assert_eq!((state.sequence, state.last_flush_all), (u64::MAX, 0));
        assert_eq!(state.entries, entries_at_max);
        assert_eq!(inner.committed.load(Ordering::Acquire), u64::MAX);
        drop(state);
        assert_eq!(log.cursor().sequence, u64::MAX);

        // Empty publish remains a successful no-op at exhaustion.
        // SAFETY: null pages with count zero is allowed.
        assert_eq!(
            unsafe { (log.api.publish_pages)(log.handle, ptr::null(), 0) },
            1
        );
        assert_eq!(inner.lock_state().entries, entries_at_max);
    }
}
