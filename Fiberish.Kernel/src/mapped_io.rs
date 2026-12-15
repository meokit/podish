//! Shared file-page admission and msync policy. Native VMAs supply these
//! fields from the range index. Browser supplies a snapshot under the MM gate.
const PAGE: u64 = 4096;
const PAGE_MASK: u64 = !(PAGE - 1);
const EINVAL: i32 = -22;
const ENOMEM: i32 = -12;
const SHARED: u32 = 1;
const LOCKED: u32 = 0x2000;
const WRITE: u32 = 2;
const MS_INVALIDATE: u32 = 2;
const MS_SYNC: u32 = 4;

#[repr(C)]
#[derive(Default, Clone, Copy)]
pub struct Area {
    pub start: u64,
    pub end: u64,
    pub pgoff: u64,
    pub offset: u64,
    pub flags: u32,
    pub perms: u32,
}

impl Area {
    fn index(&self, page: u64) -> Option<u32> {
        let delta = page.checked_sub(self.start)?;
        if page >= self.end || !delta.is_multiple_of(PAGE) {
            return None;
        }
        self.pgoff.checked_add(delta / PAGE)?.try_into().ok()
    }
}

#[repr(C)]
#[derive(Default)]
pub struct FileRead {
    pub offset: i64,
    pub page_index: u32,
    pub length: i32,
}

// Only a driver that can publish its canonical writable page can opt into
// shared writes. Copy-up and worker-local execution have stricter rules.
#[no_mangle]
pub extern "C" fn fk_mapped_read(
    area: &Area,
    addr: u64,
    size: u64,
    access: u32,
    shared_write: i32,
    out: &mut FileRead,
) -> i32 {
    let required = if access & 2 != 0 {
        4
    } else if access & 1 != 0 {
        WRITE
    } else {
        1
    };
    if area.perms & required == 0
        || (shared_write == 0 && area.flags & SHARED != 0 && area.perms & WRITE != 0)
    {
        return 0;
    }
    let page = addr & PAGE_MASK;
    let Some(page_index) = area.index(page) else {
        return 0;
    };
    let Some(offset) = area
        .offset
        .checked_add(page - area.start)
        .filter(|&n| n <= i64::MAX as u64)
    else {
        return 0;
    };
    let length = (area.end - page).min(size.saturating_sub(offset)).min(PAGE);
    if length == 0 {
        return 0;
    }
    *out = FileRead {
        offset: offset as i64,
        page_index,
        length: length as i32,
    };
    1
}

#[repr(C)]
#[derive(Default)]
pub struct Writeback {
    pub start: u64,
    pub end: u64,
    pub first: u32,
    pub last: u32,
}
#[no_mangle]
pub extern "C" fn fk_mapped_writeback(
    area: &Area,
    start: u64,
    end: u64,
    out: &mut Writeback,
) -> i32 {
    let start = start.max(area.start);
    let end = end.min(area.end);
    if area.flags & SHARED == 0 || start >= end {
        return 0;
    }
    let start = start & PAGE_MASK;
    let last = (end - 1) & PAGE_MASK;
    let (Some(first), Some(final_index), Some(end)) =
        (area.index(start), area.index(last), last.checked_add(PAGE))
    else {
        return -75;
    };
    *out = Writeback {
        start,
        end,
        first,
        last: final_index,
    };
    1
}

// Check every locked fragment before allowing any I/O. A hole is reported
// after the valid fragments have been written. MS_ASYNC needs no barrier.
pub(crate) fn sync_plan(
    areas: impl Iterator<Item = (u64, u64, u32)>,
    start: u64,
    end: u64,
    flags: u32,
    flush: &mut i32,
) -> i32 {
    *flush = 0;
    let mut cursor = start;
    let mut hole = false;
    for (lo, hi, attrs) in areas {
        if hi <= start || lo >= end {
            continue;
        }
        if flags & MS_INVALIDATE != 0 && attrs & LOCKED != 0 {
            return -16;
        }
        hole |= lo > cursor;
        cursor = cursor.max(hi);
    }
    *flush = (flags & MS_SYNC != 0) as i32;
    if hole || cursor < end {
        ENOMEM
    } else {
        0
    }
}

/// # Safety
/// The caller supplies a sorted, pinned snapshot of count areas.
#[no_mangle]
pub unsafe extern "C" fn fk_mapped_sync_plan(
    areas: *const Area,
    count: usize,
    start: u64,
    end: u64,
    flags: u32,
    flush: &mut i32,
) -> i32 {
    let areas = if count == 0 {
        &[]
    } else {
        std::slice::from_raw_parts(areas, count)
    };
    sync_plan(
        areas.iter().map(|a| (a.start, a.end, a.flags)),
        start,
        end,
        flags,
        flush,
    )
}

/// `kind`: 0 madvise, 1 msync, 2 mlock, 3 munlock. Returns 1 for an empty range.
#[no_mangle]
pub unsafe extern "C" fn fk_mm_range(
    kind: i32,
    addr: u64,
    len: u64,
    flags: u32,
    task_size: u64,
    start: *mut u64,
    end: *mut u64,
) -> i32 {
    if start.is_null() || end.is_null() {
        return EINVAL;
    }
    if kind == 0 && (flags == 100 || flags == 101) {
        return EINVAL;
    }
    if kind == 1 && (addr & 4095 != 0 || flags & !7 != 0 || flags & 5 == 5) {
        return EINVAL;
    }
    if kind == 2 && flags & !1 != 0 {
        return EINVAL;
    }
    if len == 0 {
        return 1;
    }
    if kind == 0 && addr & 4095 != 0 {
        return EINVAL;
    }
    if kind < 2 {
        if addr >= task_size || len > task_size {
            return ENOMEM;
        }
        let Some(aligned) = len.checked_add(4095).map(|n| n & PAGE_MASK) else {
            return ENOMEM;
        };
        if aligned > task_size - addr {
            return ENOMEM;
        }
        if kind == 0 && !matches!(flags, 0..=4 | 8..=21) {
            return EINVAL;
        }
        *start = addr;
        *end = addr + aligned;
    } else {
        if addr >= task_size || len > task_size - addr {
            return ENOMEM;
        }
        let aligned_start = addr & PAGE_MASK;
        let aligned_end = addr.wrapping_add(len).wrapping_add(4095) & PAGE_MASK;
        if aligned_end <= aligned_start || aligned_end > task_size {
            return ENOMEM;
        }
        *start = aligned_start;
        *end = aligned_end;
    }
    0
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn sync_checks_locked_fragments_before_flushing_and_reports_holes_after() {
        let areas = [(0, PAGE, SHARED), (2 * PAGE, 4 * PAGE, SHARED | LOCKED)];
        let mut flush = 0;
        let mut plan = |flags| {
            let rc = sync_plan(areas.into_iter(), 0, 3 * PAGE, flags, &mut flush);
            (rc, flush)
        };
        assert_eq!(plan(MS_SYNC), (ENOMEM, 1));
        assert_eq!(plan(MS_SYNC | MS_INVALIDATE), (-16, 0));
        assert_eq!(plan(1), (ENOMEM, 0));
        assert_eq!(plan(0), (ENOMEM, 0));
        assert_eq!(sync_plan(areas.into_iter(), 0, PAGE, 1, &mut flush), 0);
        assert_eq!(flush, 0);
    }

    #[test]
    fn subpage_writeback_and_reads_agree_at_nonzero_offsets_and_eof() {
        let mut area = Area {
            start: PAGE,
            end: 4 * PAGE,
            pgoff: 11,
            offset: 11 * PAGE,
            flags: SHARED,
            perms: WRITE | 1,
        };
        let mut read = FileRead::default();
        let mut window = Writeback::default();
        let addr = 2 * PAGE + 3;
        let eof = 12 * PAGE + 7;
        assert_eq!(fk_mapped_read(&area, addr, eof, 1, 0, &mut read), 0);
        assert_eq!(fk_mapped_read(&area, addr, eof, 1, 1, &mut read), 1);
        assert_eq!((read.offset, read.length), (12 * PAGE as i64, 7));
        assert_eq!(fk_mapped_writeback(&area, addr, addr + 1, &mut window), 1);
        assert_eq!((window.first, window.last), (read.page_index, 12));
        assert_eq!((window.start, window.end), (2 * PAGE, 3 * PAGE));
        assert_eq!(fk_mapped_read(&area, addr, eof, 2, 1, &mut read), 0);
        assert_eq!(fk_mapped_read(&area, 3 * PAGE, eof, 0, 1, &mut read), 0);
        area.pgoff = u32::MAX as u64;
        assert_eq!(fk_mapped_read(&area, addr, eof, 0, 1, &mut read), 0);
        assert_eq!(fk_mapped_writeback(&area, addr, addr + 1, &mut window), -75);
        area.flags = 2;
        assert_eq!(fk_mapped_writeback(&area, addr, addr + 1, &mut window), 0);
    }
}
