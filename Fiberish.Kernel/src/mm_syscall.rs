//! Native memory syscall argument policy. Host memory and file operations stay with the caller.
const EINVAL: i32 = -22;
const ENOMEM: i32 = -12;
const EOPNOTSUPP: i32 = -95;
const PAGE_MASK: u64 = !4095;

#[repr(C)]
pub struct MmapPlan {
    pub addr: u64,
    pub map_len: u64,
    pub flags: i32,
    pub shared: i32,
    pub no_replace: i32,
}

#[no_mangle]
pub unsafe extern "C" fn fk_mm_mmap_plan(
    addr: u64,
    len: u64,
    flags: i32,
    task_size: u64,
    out: *mut MmapPlan,
) -> i32 {
    if out.is_null() {
        return EINVAL;
    }
    if len == 0 {
        return EINVAL;
    }
    if len > task_size {
        return ENOMEM;
    }
    let no_replace = flags & 0x100000 != 0;
    let fixed = flags & 0x10 != 0 || no_replace;
    if fixed && (addr & 4095 != 0 || addr == 0) {
        return EINVAL;
    }
    let addr = if fixed {
        addr
    } else if addr >= task_size {
        0
    } else {
        addr & PAGE_MASK
    };
    let anon = flags & 0x20 != 0;
    let map_type = flags & 0xf;
    let validate = map_type == 3;
    if map_type != 1 && map_type != 2 && (!validate || anon) {
        return EINVAL;
    }
    let shared = map_type == 1 || validate;
    let flags = if validate {
        const LEGACY: i32 = 0x01
            | 0x02
            | 0x10
            | 0x20
            | 0x40
            | 0x100
            | 0x800
            | 0x1000
            | 0x2000
            | 0x4000
            | 0x8000
            | 0x10000
            | 0x20000
            | 0x40000
            | 0x100000;
        if flags & !LEGACY != 0 {
            return EOPNOTSUPP;
        }
        (flags & !0xf) | 1
    } else {
        flags
    };
    let map_len = len.wrapping_add(4095) & PAGE_MASK;
    if fixed && (addr >= task_size || map_len > task_size - addr) {
        return ENOMEM;
    }
    *out = MmapPlan {
        addr,
        map_len,
        flags,
        shared: shared as i32,
        no_replace: no_replace as i32,
    };
    0
}

#[no_mangle]
pub extern "C" fn fk_mm_mlockall_flags(flags: u32) -> i32 {
    if flags == 0 || flags & !7 != 0 || (flags & 4 != 0 && flags & 3 == 0) {
        EINVAL
    } else {
        0
    }
}

/// Lock limit policy. `zero_error` differs between mmap, mlock and mremap.
#[no_mangle]
pub extern "C" fn fk_mm_lock_limit(
    limit: u64,
    used: u64,
    extra: u64,
    zero_error: i32,
    over_error: i32,
) -> i32 {
    if limit == 0 {
        return zero_error;
    }
    if used.wrapping_add(extra) > limit {
        return over_error;
    }
    0
}

/// Per-area madvise policy, after the caller has located a contiguous window.
#[no_mangle]
pub extern "C" fn fk_mm_advise_vma(
    advice: u32,
    writable: i32,
    shared: i32,
    private: i32,
    file_backed: i32,
    tmpfs: i32,
    blocks_writes: i32,
) -> i32 {
    if advice == 9 {
        if writable == 0 || shared == 0 || tmpfs == 0 {
            return EINVAL;
        }
        if blocks_writes != 0 {
            return -1;
        }
    } else if ((advice == 12 || advice == 13) && shared != 0 && writable == 0)
        || (advice == 8 && (file_backed != 0 || private == 0 || shared != 0))
    {
        return EINVAL;
    }
    0
}

/// brk action: 0 unchanged, 1 grow, 2 shrink.
#[no_mangle]
pub unsafe extern "C" fn fk_mm_brk_plan(
    value: u64,
    current: u64,
    base: u64,
    task: u64,
    start: *mut u64,
    end: *mut u64,
) -> i32 {
    if start.is_null()
        || end.is_null()
        || value == 0
        || value < base
        || value > task
        || value == current
    {
        return 0;
    }
    let grow = value > current;
    let (lo, hi) = if grow {
        (current, value)
    } else {
        (value, current)
    };
    *start = lo.wrapping_add(4095) & PAGE_MASK;
    *end = hi.wrapping_add(4095) & PAGE_MASK;
    if grow {
        1
    } else {
        2
    }
}

/// mremap initial action after source validation: shrink, unchanged, or growth/move.
#[no_mangle]
pub extern "C" fn fk_mm_remap_action(fixed: i32, old_len: u64, new_len: u64) -> i32 {
    if fixed == 0 && new_len < old_len {
        1
    } else if fixed == 0 && new_len == old_len {
        2
    } else {
        3
    }
}

/// Decide whether in-place growth can be attempted; host supplies overlap information.
#[no_mangle]
pub extern "C" fn fk_mm_remap_grow(
    fixed: i32,
    old_addr: u64,
    new_len: u64,
    task_size: u64,
    overlap: i32,
) -> i32 {
    (fixed == 0 && old_addr.wrapping_add(new_len) <= task_size && overlap == 0) as i32
}

#[no_mangle]
pub extern "C" fn fk_mm_remap_move(
    may_move: i32,
    has_capacity: i32,
    fixed: i32,
    target: u64,
) -> i32 {
    if may_move == 0 || has_capacity == 0 || (fixed == 0 && target == 0) {
        ENOMEM
    } else {
        0
    }
}

#[no_mangle]
pub extern "C" fn fk_mm_msync_locked(flags: u32, locked: i32) -> i32 {
    if flags & 2 != 0 && locked != 0 {
        -16
    } else {
        0
    }
}

#[no_mangle]
pub extern "C" fn fk_mm_remap_source(old_len: u64, shared: i32) -> i32 {
    if old_len == 0 && shared == 0 {
        EINVAL
    } else {
        0
    }
}

#[no_mangle]
pub extern "C" fn fk_mm_mmap_fd(exists: i32, flags: i32, offset: i64) -> i32 {
    if exists == 0 || flags & 0x200000 != 0 {
        -9
    } else if offset < 0 {
        -75
    } else {
        0
    }
}

/// File checks are split around the driver backing callback to retain errno order.
#[no_mangle]
pub extern "C" fn fk_mm_mmap_file_check(
    stage: i32,
    file_flags: i32,
    has_inode: i32,
    supports_mmap: i32,
    writable_shared: i32,
    blocks_writes: i32,
) -> i32 {
    if stage == 0 {
        if has_inode == 0 {
            return -9;
        }
        if file_flags & 3 == 1 {
            return -13;
        }
    } else if stage == 2 {
        if supports_mmap == 0 {
            return -19;
        }
    } else {
        if writable_shared == 0 {
            return EOPNOTSUPP;
        }
        if blocks_writes != 0 {
            return -1;
        }
        if file_flags & 3 == 0 {
            return -13;
        }
    }
    0
}

/// Returns zero to continue and one when brk must return its current value.
#[no_mangle]
pub extern "C" fn fk_mm_brk_rejected(new_brk: u64, base: u64, task_size: u64) -> i32 {
    (new_brk == 0 || new_brk < base || new_brk > task_size) as i32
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
        let aligned = len.wrapping_add(4095) & PAGE_MASK;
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

#[repr(C)]
pub struct RemapPlan {
    pub old_len: u64,
    pub new_len: u64,
    pub may_move: i32,
    pub fixed: i32,
}

#[no_mangle]
pub unsafe extern "C" fn fk_mm_remap_plan(
    old_addr: u64,
    old_len: u64,
    new_len: u64,
    flags: i32,
    new_addr: u64,
    task_size: u64,
    min_addr: u64,
    out: *mut RemapPlan,
) -> i32 {
    if out.is_null() {
        return EINVAL;
    }
    if new_len == 0 || old_addr & 4095 != 0 || flags & !3 != 0 {
        return EINVAL;
    }
    if old_len > task_size || new_len > task_size {
        return ENOMEM;
    }
    let may_move = flags & 1 != 0;
    let fixed = flags & 2 != 0;
    if fixed && (!may_move || new_addr & 4095 != 0) {
        return EINVAL;
    }
    let old_aligned = old_len.wrapping_add(4095) & PAGE_MASK;
    let new_aligned = new_len.wrapping_add(4095) & PAGE_MASK;
    if old_addr >= task_size || old_aligned > task_size - old_addr {
        return -14;
    }
    if fixed {
        if new_addr >= task_size || new_aligned > task_size - new_addr {
            return EINVAL;
        }
        if new_addr < old_addr + old_aligned && old_addr < new_addr + new_aligned {
            return EINVAL;
        }
        if new_addr < min_addr {
            return -1;
        }
    }
    *out = RemapPlan {
        old_len: old_aligned,
        new_len: new_aligned,
        may_move: may_move as i32,
        fixed: fixed as i32,
    };
    0
}

#[cfg(test)]
mod tests {
    use super::*;
    fn plan(addr: u64, len: u64, flags: i32, size: u64) -> (i32, MmapPlan) {
        let mut p = MmapPlan {
            addr: 0,
            map_len: 0,
            flags: 0,
            shared: 0,
            no_replace: 0,
        };
        let rc = unsafe { fk_mm_mmap_plan(addr, len, flags, size, &mut p) };
        (rc, p)
    }
    #[test]
    fn range_policy_error_order_and_alignment() {
        unsafe {
            let (mut start, mut end) = (0, 0);
            assert_eq!(
                fk_mm_range(0, 1, 0, 100, 0x10000, &mut start, &mut end),
                EINVAL
            );
            assert_eq!(fk_mm_range(0, 1, 0, 99, 0x10000, &mut start, &mut end), 1);
            assert_eq!(
                fk_mm_range(1, 1, 0, 0, 0x10000, &mut start, &mut end),
                EINVAL
            );
            assert_eq!(
                fk_mm_range(2, 0x1234, 2, 1, 0x10000, &mut start, &mut end),
                0
            );
            assert_eq!((start, end), (0x1000, 0x2000));
            assert_eq!(
                fk_mm_range(0, 0x1000, 1, 5, 0x10000, &mut start, &mut end),
                EINVAL
            );
        }
    }
    #[test]
    fn remap_validation() {
        let mut p = RemapPlan {
            old_len: 0,
            new_len: 0,
            may_move: 0,
            fixed: 0,
        };
        unsafe {
            assert_eq!(
                fk_mm_remap_plan(0x2000, 4096, 1, 3, 0x2000, 0x10000, 0x1000, &mut p),
                EINVAL
            );
            assert_eq!(
                fk_mm_remap_plan(0x2000, 4096, 1, 3, 0x4000, 0x10000, 0x1000, &mut p),
                0
            );
            assert_eq!((p.old_len, p.new_len, p.fixed), (4096, 4096, 1));
        }
    }
    #[test]
    fn policy_decisions() {
        assert_eq!(fk_mm_lock_limit(0, 0, 1, -1, ENOMEM), -1);
        assert_eq!(fk_mm_lock_limit(10, 8, 3, -1, ENOMEM), ENOMEM);
        assert_eq!(fk_mm_advise_vma(9, 1, 1, 0, 1, 1, 1), -1);
        assert_eq!(fk_mm_advise_vma(8, 1, 0, 1, 0, 0, 0), 0);
        assert_eq!(fk_mm_remap_action(0, 8192, 4096), 1);
        assert_eq!(fk_mm_remap_grow(0, 0x2000, 4096, 0x10000, 0), 1);
        assert_eq!(fk_mm_remap_move(0, 1, 0, 0x4000), ENOMEM);
        let (mut start, mut end) = (0, 0);
        unsafe {
            assert_eq!(
                fk_mm_brk_plan(0x2800, 0x1100, 0x1000, 0x10000, &mut start, &mut end),
                1
            );
        }
        assert_eq!((start, end), (0x2000, 0x3000));
    }
    #[test]
    fn mmap_normalizes_and_validates() {
        let (rc, p) = plan(0x1234, 4097, 2 | 0x20, 0x10000);
        assert_eq!((rc, p.addr, p.map_len), (0, 0x1000, 0x2000));
        assert_eq!(plan(1, 4096, 2 | 0x10, 0x10000).0, EINVAL);
        assert_eq!(plan(0, 4096, 3 | 0x20, 0x10000).0, EINVAL);
        assert_eq!(plan(0, 4096, 3 | 0x800000, 0x10000).0, EOPNOTSUPP);
        let (rc, p) = plan(0, 4096, 3, 0x10000);
        assert_eq!((rc, p.flags, p.shared), (0, 1, 1));
        assert_eq!(plan(0xf000, 8192, 2 | 0x10, 0x10000).0, ENOMEM);
    }
}
