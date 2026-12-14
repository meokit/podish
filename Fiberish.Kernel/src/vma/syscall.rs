//! Syscall windows over the installed index. No file, host or MMU callbacks
//! run under the index lock.
use super::*;
const UNMAP: i32 = 0;
const PROTECT: i32 = 1;
const MINCORE: i32 = 2;
const GROWS_DOWN: u32 = 0x01000000;
const MAP_GROWSDOWN: u64 = 0x100;

#[repr(C)]
#[derive(Default)]
pub struct Window {
    pub(super) start: u64,
    end: u64,
    pub(super) first: i32,
    pub(super) after: i32,
    value: u32,
}

#[no_mangle]
pub extern "C" fn fk_vm_syscall_window(
    index: &Index,
    kind: i32,
    addr: u64,
    len: u64,
    arg: u64,
    limit: u64,
    out: &mut Window,
) -> i32 {
    if kind == PROTECT && len == 0 {
        return 1;
    }
    if !addr.is_multiple_of(PAGE) || (kind == UNMAP && len == 0) {
        return -22;
    }
    if kind == PROTECT && (arg & !(u64::from(GROWS_DOWN) | 7)) != 0 {
        return -22;
    }
    if kind == MINCORE {
        if len == 0 {
            return 1;
        }
        if arg == 0 {
            return -14;
        }
    }
    let invalid = if kind == UNMAP { -22 } else { -12 };
    let Some(size) = len.div_ceil(PAGE).checked_mul(PAGE) else {
        return invalid;
    };
    let Some(end) = addr.checked_add(size).filter(|&n| n <= limit) else {
        return invalid;
    };
    let mut plan = Window {
        start: addr,
        end,
        ..Default::default()
    };
    if kind != UNMAP {
        let found = window(
            index,
            addr,
            end,
            &mut plan.first,
            &mut plan.after,
            kind == MINCORE,
        ) != 0;
        if kind == MINCORE {
            if !found {
                return -12;
            }
            let Ok(pages) = u32::try_from(size / PAGE) else {
                return -12;
            };
            plan.value = pages;
        } else {
            plan.value = arg as u32 & 7;
            if arg as u32 & GROWS_DOWN != 0 {
                if !found {
                    return -12;
                }
                let entries = index.entries.read().unwrap();
                let Some(first) = entries.get(plan.first as usize) else {
                    return -12;
                };
                if first.field(FLAGS) & MAP_GROWSDOWN == 0 {
                    return -22;
                }
                plan.start = first.start();
            }
        }
    }
    *out = plan;
    0
}

#[no_mangle]
pub extern "C" fn fk_area_protect_check(
    area: &Range,
    prot: u32,
    writable_shared: i32,
    file_flags: i32,
    sealed: i32,
) -> i32 {
    if u64::from(prot) & WRITE == 0 || area.field(FLAGS) & SHARED == 0 {
        return 0;
    }
    if writable_shared == 0 {
        return -95;
    }
    if file_flags != -1 && (file_flags & 2 == 0 || sealed != 0) {
        return -13;
    }
    0
}

// A query of mapped-file host residency can involve a system call. Request it
// only for a cold file slot. Anonymous zero PTEs do not count unless locked.
#[no_mangle]
pub extern "C" fn fk_area_mincore(
    area: &Range,
    file: i32,
    pte: i32,
    private: i32,
    backing: i32,
) -> i32 {
    if private != 0 || (pte != 0 && (file != 0 || area.field(FLAGS) & LOCKED != 0)) {
        return 1;
    }
    if file == 0 {
        return 0;
    }
    if backing != 0 {
        1
    } else {
        2
    }
}

#[no_mangle]
pub extern "C" fn fk_vm_map_exclusive(index: &Index, start: u64, size: u64) -> i32 {
    let Some(end) = start.checked_add(size) else {
        return -12;
    };
    if window(index, start, end, &mut 0, &mut 0, false) != 0 {
        -17
    } else {
        0
    }
}

#[no_mangle]
pub extern "C" fn fk_vm_map_populate(flags: i32, future: i32, on_fault: i32) -> i32 {
    if flags & LOCKED as i32 != 0 {
        if future != 0 && on_fault != 0 {
            1
        } else {
            2
        }
    } else if flags & 0x8000 != 0 {
        3
    } else {
        0
    }
}

/// The entire window is validated before the first driver effect. Punch
/// offsets must fit the signed file ABI, including the exclusive end.
#[no_mangle]
pub extern "C" fn fk_area_advice(
    area: &Range,
    advice: u32,
    start: u64,
    end: u64,
    backing: u32,
    offset: &mut i64,
    length: &mut i64,
) -> i32 {
    *offset = 0;
    *length = 0;
    let flags = area.field(FLAGS);
    let rc = crate::mm_syscall::fk_mm_advise_vma(
        advice,
        i32::from(area.field(PERMS) & WRITE != 0),
        i32::from(flags & SHARED != 0),
        i32::from(flags & PRIVATE != 0),
        (backing & 1) as i32,
        (backing & 2) as i32,
        (backing & 4) as i32,
    );
    if rc != 0 || advice != 9 {
        return rc;
    }
    let lo = start.max(area.start());
    let hi = end.min(area.end());
    if lo >= hi || backing & 8 == 0 {
        return -22;
    }
    let Some(last) = area
        .field(OFFSET)
        .checked_add(hi - area.start())
        .filter(|n| *n <= i64::MAX as u64)
    else {
        return -75;
    };
    *length = (hi - lo) as i64;
    *offset = last as i64 - *length;
    0
}

/// A hole reports ENOMEM after flushing the mapped fragments. A locked
/// invalidate rejects the entire syscall before submitting any writeback.
#[no_mangle]
pub extern "C" fn fk_vm_sync_plan(
    index: &Index,
    start: u64,
    end: u64,
    flags: u32,
    flush: &mut i32,
) -> i32 {
    *flush = 0;
    let entries = index.entries.read().unwrap();
    let first = entries.partition_point(|v| v.end() <= start);
    let mut cursor = start;
    let mut hole = false;
    for area in entries.range(first..).take_while(|v| v.start() < end) {
        if flags & 2 != 0 && area.field(FLAGS) & LOCKED != 0 {
            return -16;
        }
        hole |= area.start() > cursor;
        cursor = cursor.max(area.end());
    }
    *flush = 1;
    if hole || cursor < end {
        -12
    } else {
        0
    }
}

/// Re-run after any asynchronous file read since the mapping or limit can change.
/// A positive result asks the adapter to prepare file-backed pages first.
#[no_mangle]
pub extern "C" fn fk_vm_lock_check(
    index: &Index,
    start: u64,
    end: u64,
    all: i32,
    flags: u32,
    limit: u64,
) -> i32 {
    let current = all == 0 || flags & 1 != 0;
    let on_fault = flags & if all != 0 { 4 } else { 1 } != 0;
    if all != 0 {
        let rc = crate::mm_syscall::fk_mm_mlockall_flags(flags);
        if rc != 0 {
            return rc;
        }
    } else if window(index, start, end, &mut 0, &mut 0, true) == 0 {
        return -12;
    }
    if limit == 0 {
        return -1;
    }
    if current && limit != u64::MAX {
        let used = if all != 0 {
            pin::fk_vm_bytes(index, 0, u64::MAX, 0) as u64
        } else {
            pin::fk_vm_bytes(index, 0, u64::MAX, 1) as u64
                + pin::fk_vm_bytes(index, start, end, 2) as u64
        };
        if used > limit {
            return -12;
        }
    }
    i32::from(current && !on_fault)
}

#[no_mangle]
pub extern "C" fn fk_area_lock_read(
    area: &Range,
    start: u64,
    end: u64,
    file: i32,
    out: &mut Window,
) -> i32 {
    if file == 0 {
        return 0;
    }
    out.start = start.max(area.start());
    out.end = end.min(area.end());
    i32::from(out.start < out.end)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn advice_offsets_and_lock_invalidation_precede_effects() {
        let index = Index::default();
        let area = Arc::new(Range::default());
        fk_area_set_start(&area, PAGE);
        fk_area_set_end(&area, 4 * PAGE);
        fk_area_set(&area, FLAGS as u32, SHARED | LOCKED);
        fk_area_set(&area, PERMS as u32, WRITE);
        fk_area_set(&area, OFFSET as u32, 9 * PAGE);
        unsafe { fk_vm_put(&index, 0, Arc::as_ptr(&area), 0) };
        let (mut offset, mut len) = (0, 0);
        assert_eq!(
            fk_area_advice(&area, 9, 2 * PAGE, 5 * PAGE, 11, &mut offset, &mut len),
            0
        );
        assert_eq!((offset, len), (40960, 8192));
        assert_eq!(
            fk_area_advice(&area, 9, PAGE, 5 * PAGE, 15, &mut offset, &mut len),
            -1
        );
        fk_area_set(&area, OFFSET as u32, i64::MAX as u64);
        assert_eq!(
            fk_area_advice(&area, 9, PAGE, 5 * PAGE, 11, &mut offset, &mut len),
            -75
        );
        let mut flush = 0;
        assert_eq!(fk_vm_sync_plan(&index, 0, 3 * PAGE, 0, &mut flush), -12);
        assert_eq!(flush, 1);
        assert_eq!(fk_vm_sync_plan(&index, 0, 3 * PAGE, 2, &mut flush), -16);
        assert_eq!(flush, 0);
        assert_eq!(fk_vm_lock_check(&index, PAGE, 3 * PAGE, 0, 0, 3 * PAGE), 1);
        assert_eq!(fk_vm_lock_check(&index, PAGE, 3 * PAGE, 0, 1, 3 * PAGE), 0);
        assert_eq!(fk_vm_lock_check(&index, 0, 3 * PAGE, 0, 0, 0), -12);
        assert_eq!(fk_vm_lock_check(&index, 0, 0, 1, 2, 1), 0);
        assert_eq!(fk_vm_lock_check(&index, 0, 0, 1, 1, 1), -12);
    }

    #[test]
    fn syscall_windows_pin_errno_order_and_growsdown() {
        let index = Index::default();
        let mut w = Window::default();
        let plan = |kind, addr, len, arg, out: &mut Window| {
            fk_vm_syscall_window(&index, kind, addr, len, arg, 8 * PAGE, out)
        };
        assert_eq!(plan(UNMAP, PAGE, 0, 0, &mut w), -22);
        assert_eq!(plan(PROTECT, 1, 0, 8, &mut w), 1);
        assert_eq!(plan(PROTECT, PAGE, u64::MAX, 1, &mut w), -12);
        assert_eq!(plan(MINCORE, PAGE, 1, 0, &mut w), -14);
        assert_eq!(plan(MINCORE, PAGE, 1, 1, &mut w), -12);
        let area = Arc::new(Range::default());
        fk_area_set_start(&area, PAGE);
        fk_area_set_end(&area, 4 * PAGE);
        fk_area_set(&area, FLAGS as u32, MAP_GROWSDOWN | SHARED);
        unsafe { fk_vm_put(&index, 0, Arc::as_ptr(&area), 0) };
        assert_eq!(
            plan(PROTECT, 2 * PAGE, 1, u64::from(GROWS_DOWN) | 3, &mut w),
            0
        );
        assert_eq!((w.start, w.end, w.value), (PAGE, PAGE * 3, 3));
        assert_eq!(fk_vm_map_exclusive(&index, 0, PAGE), 0);
        assert_eq!(fk_vm_map_exclusive(&index, 0, 2 * PAGE), -17);
        assert_eq!(fk_area_protect_check(&area, 2, 0, 0, 1), -95);
        assert_eq!(fk_area_protect_check(&area, 2, 1, 2, 1), -13);
        assert_eq!(fk_area_mincore(&area, 0, 1, 0, 0), 0);
        assert_eq!(fk_area_mincore(&area, 1, 0, 0, 0), 2);
        assert_eq!(plan(MINCORE, 2 * PAGE, PAGE + 1, 1, &mut w), 0);
        assert_eq!(w.value, 2);
    }
}
