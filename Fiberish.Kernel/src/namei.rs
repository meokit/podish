//! Native VFS syscall decisions. Driver and guest-memory work remains in the host.
const O_CREAT: u32 = 64;
const O_EXCL: u32 = 128;
const O_TRUNC: u32 = 512;
const O_DIRECTORY: u32 = 65536;
const O_NOFOLLOW: u32 = 131072;
const O_CLOEXEC: u32 = 524288;
const O_PATH: u32 = 0x200000;
const O_TMPFILE: u32 = 0x400000;
const DIRECTORY: u32 = 0x4000;
const SYMLINK: u32 = 0xa000;
const FIFO: u32 = 0x1000;
const SOCKET: u32 = 0xc000;

#[repr(C)]
pub struct OpenPlan {
    flags: u32,
    bits: u32,
    access: u32,
}
// bits: path-only, directory, create, exclusive, truncation, no-follow, tmpfile.
#[no_mangle]
pub extern "C" fn fk_namei_open_plan(mut flags: u32) -> OpenPlan {
    let path = flags & O_PATH != 0;
    if path {
        flags &= O_PATH | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC;
    }
    let bits = (path as u32)
        | (((flags & O_DIRECTORY != 0) as u32) << 1)
        | (((!path && flags & O_CREAT != 0) as u32) << 2)
        | (((!path && flags & O_EXCL != 0) as u32) << 3)
        | (((!path && flags & O_TRUNC != 0) as u32) << 4)
        | (((flags & O_NOFOLLOW != 0) as u32) << 5)
        | (((flags & O_TMPFILE != 0) as u32) << 6);
    let access = match flags & 3 {
        0 => 4,
        1 => 2,
        2 => 6,
        _ => 0,
    } | if flags & O_TRUNC != 0 { 2 } else { 0 };
    OpenPlan {
        flags,
        bits,
        access,
    }
}
// Called only after ordinary lookup; negative is an errno, 0 means continue.
#[no_mangle]
pub extern "C" fn fk_namei_open_target(flags: u32, exists: i32, inode_type: u32) -> i32 {
    let p = fk_namei_open_plan(flags);
    let path = p.bits & 1 != 0;
    let dir = p.bits & 2 != 0;
    let create = p.bits & 4 != 0;
    if p.bits & 64 != 0 {
        return if exists == 0 || inode_type != DIRECTORY {
            -20
        } else {
            0
        };
    }
    if dir && create {
        return -22;
    }
    if exists == 0 {
        return if create { 0 } else { -2 };
    }
    if p.bits & 32 != 0 && !path && inode_type == SYMLINK {
        return -40;
    }
    if dir && inode_type != DIRECTORY {
        return -20;
    }
    if create && p.bits & 8 != 0 {
        return -17;
    }
    if !path && inode_type == DIRECTORY && (p.flags & 3 != 0 || p.bits & 16 != 0 || create) {
        return -21;
    }
    if !path && inode_type == SOCKET {
        return -6;
    }
    0
}
#[no_mangle]
pub extern "C" fn fk_namei_open_readonly(flags: u32, inode_type: u32, readonly: i32) -> i32 {
    let plan = fk_namei_open_plan(flags);
    if plan.bits & 1 == 0
        && (plan.flags & 3 != 0 || plan.bits & 16 != 0)
        && readonly != 0
        && inode_type != FIFO
    {
        -30
    } else {
        0
    }
}
// Relative operations may choose to validate directory type separately.
#[no_mangle]
pub extern "C" fn fk_namei_dirfd(
    dirfd: i32,
    absolute: i32,
    exists: i32,
    directory: i32,
    require_directory: i32,
    absolute_bypasses_fd: i32,
) -> i32 {
    if dirfd == -100 || (absolute != 0 && absolute_bypasses_fd != 0) {
        return 0;
    }
    if exists == 0 {
        return -9;
    }
    if absolute == 0 && require_directory != 0 && directory == 0 {
        return -20;
    }
    1 // use descriptor's path
}
#[no_mangle]
pub extern "C" fn fk_namei_rename_flags(flags: u32) -> i32 {
    if flags & !3 != 0 || flags & 3 == 3 {
        -22
    } else {
        0
    }
}
// remove mode 0 unlink, 1 rmdir; target existence has already been established.
#[no_mangle]
pub extern "C" fn fk_namei_remove(
    directory: i32,
    is_dir: i32,
    same_mount: i32,
    readonly: i32,
    dot: i32,
) -> i32 {
    if directory != 0 && dot != 0 {
        -22
    } else if directory != 0 && is_dir == 0 {
        -20
    } else if directory == 0 && is_dir != 0 {
        -21
    } else if same_mount == 0 {
        -16
    } else if readonly != 0 {
        -30
    } else {
        0
    }
}
#[no_mangle]
pub extern "C" fn fk_namei_link(
    source_dir: i32,
    destination_exists: i32,
    same_mount: i32,
    readonly: i32,
) -> i32 {
    if source_dir != 0 {
        if destination_exists != 0 {
            -17
        } else {
            -1
        }
    } else if same_mount == 0 {
        -18
    } else if readonly != 0 {
        -30
    } else {
        0
    }
}
#[no_mangle]
pub extern "C" fn fk_namei_rename_topology(
    same_parents_mount: i32,
    readonly: i32,
    source_same_mount: i32,
) -> i32 {
    if same_parents_mount == 0 {
        -18
    } else if readonly != 0 {
        -30
    } else if source_same_mount == 0 {
        -16
    } else {
        0
    }
}
#[no_mangle]
pub extern "C" fn fk_namei_rename_target(
    target_exists: i32,
    target_same_mount: i32,
    same_inode: i32,
) -> i32 {
    if target_exists != 0 && target_same_mount == 0 {
        -16
    } else if target_exists != 0 && same_inode != 0 {
        1
    } else {
        0
    }
}
#[no_mangle]
pub extern "C" fn fk_namei_readonly(readonly: i32, exists: i32, distinguish_exists: i32) -> i32 {
    if readonly == 0 {
        0
    } else if distinguish_exists != 0 && exists != 0 {
        -17
    } else {
        -30
    }
}
#[no_mangle]
pub extern "C" fn fk_namei_flags(flags: u32, allowed: u32) -> i32 {
    if flags & !allowed == 0 {
        0
    } else {
        -22
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_namei_special_path(bytes: *const u8, len: usize, root: i32) -> i32 {
    let path = if len == 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(bytes, len) }
    };
    if root != 0 {
        (!path.is_empty() && path.iter().all(|b| *b == b'/')) as i32
    } else {
        (path == b"." || path.ends_with(b"/.")) as i32
    }
}
// Supported resolve constraints are enforced by the native path controller.
// Confinement and cached-only modes are rejected until their complete semantics
// are available, rather than silently weakening a caller's request.
#[no_mangle]
pub unsafe extern "C" fn fk_namei_openat2(
    flags: u64,
    mode: u64,
    resolve: u64,
    lookup: *mut u32,
) -> i32 {
    if flags > u32::MAX as u64 || mode > 0o7777 || resolve & !0x3f != 0 {
        return -22;
    }
    if mode != 0 && flags & ((O_CREAT | O_TMPFILE) as u64) == 0 {
        return -22;
    }
    if resolve & 0x38 != 0 {
        return -95;
    }
    let mut result = 0;
    if resolve & 1 != 0 {
        result |= 1 << 10;
    }
    if resolve & 2 != 0 {
        result |= 1 << 11;
    }
    if resolve & 4 != 0 {
        result |= 1 << 12;
    }
    unsafe {
        *lookup = result;
    }
    0
}

#[no_mangle]
pub extern "C" fn fk_namei_noatime(
    flags: u32,
    inode: i32,
    process: i32,
    euid: i32,
    fsuid: i32,
    owner: i32,
) -> i32 {
    if flags & 0x40000 != 0 && inode != 0 && (process == 0 || (euid != 0 && fsuid != owner)) {
        -1
    } else {
        0
    }
}
#[no_mangle]
pub extern "C" fn fk_namei_unlinkat(flags: u32) -> i32 {
    if flags & !0x200 != 0 {
        -22
    } else if flags & 0x200 != 0 {
        1
    } else {
        0
    }
}
#[no_mangle]
pub extern "C" fn fk_namei_rename_descendant(directory: i32, descendant: i32) -> i32 {
    if directory != 0 && descendant != 0 {
        -22
    } else {
        0
    }
}
#[no_mangle]
pub extern "C" fn fk_namei_rename_noreplace(flags: u32, exists: i32) -> i32 {
    if flags & 1 != 0 && exists != 0 {
        -17
    } else {
        0
    }
}
#[no_mangle]
pub extern "C" fn fk_namei_openat2_size(size: u32) -> i32 {
    if size < 24 {
        -22
    } else if size > 4096 {
        -7
    } else {
        0
    }
}
// Timestamp actions: 0 = explicit, 1 = current time, 2 = omit, negative = errno.
#[no_mangle]
pub extern "C" fn fk_namei_time_action(current: i32, nanoseconds: i32) -> i32 {
    if current != 0 || nanoseconds == 0x3fff_ffff {
        1
    } else if nanoseconds == 0x3fff_fffe {
        2
    } else if (0..1_000_000_000).contains(&nanoseconds) {
        0
    } else {
        -22
    }
}

// Return 1 when the caller must perform a write-access DAC check.
#[no_mangle]
pub extern "C" fn fk_namei_time_permission(
    process: i32,
    owner: i32,
    current: i32,
    a: i32,
    m: i32,
) -> i32 {
    if process == 0 || owner != 0 {
        0
    } else if current != 0 || (a == 0x3fff_ffff && m == 0x3fff_ffff) {
        1
    } else {
        -1
    }
}

#[no_mangle]
pub extern "C" fn fk_namei_timeval_valid(a: i32, m: i32) -> i32 {
    i32::from((0..1_000_000).contains(&a) && (0..1_000_000).contains(&m))
}

#[no_mangle]
pub extern "C" fn fk_namei_utimens_preflight(flags: u32, fd: i32, null_path: i32) -> i32 {
    if flags & !(0x100 | 0x1000) != 0 {
        return -22;
    }
    if null_path != 0 {
        if fd == -100 {
            return -14;
        }
        if flags & 0x100 != 0 {
            return -22;
        }
    }
    0
}

// 0 = walk from cwd, 1 = cwd itself, 2 = fd itself, 3 = walk from fd.
#[no_mangle]
pub extern "C" fn fk_namei_utimens_path(
    flags: u32,
    fd: i32,
    null_path: i32,
    empty: i32,
    absolute: i32,
    exists: i32,
) -> i32 {
    if null_path != 0 || (flags & 0x1000 != 0 && empty != 0) {
        if null_path == 0 && fd == -100 {
            return 1;
        }
        return if exists != 0 { 2 } else { -9 };
    }
    if fd != -100 && absolute == 0 {
        return if exists != 0 { 3 } else { -9 };
    }
    0
}

#[no_mangle]
pub extern "C" fn fk_namei_fallocate_args(mode: i32, offset: i64, length: i64) -> i32 {
    if mode < 0 || mode & !3 != 0 {
        -95
    } else if offset < 0 || length <= 0 {
        -22
    } else {
        0
    }
}

// 0 = no effect, 1 = punch hole, 2 = truncate/extend; negative = errno.
#[no_mangle]
pub extern "C" fn fk_namei_fallocate(
    mode: i32,
    offset: i64,
    length: i64,
    exists: i32,
    directory: i32,
    writable: i32,
    blocked: i32,
    size: u64,
) -> i32 {
    if exists == 0 {
        return -9;
    }
    if directory != 0 {
        return -21;
    }
    let Some(end) = offset.checked_add(length) else {
        return -27;
    };
    if mode & 2 != 0 {
        if mode & 1 == 0 {
            return -22;
        }
        if writable == 0 {
            return -9;
        }
        if blocked != 0 {
            return -1;
        }
        1
    } else if mode & 1 != 0 || end <= size as i64 {
        0
    } else {
        2
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn utimens_routing_and_fallocate_precedence() {
        assert_eq!(fk_namei_utimens_preflight(0x2000, -100, 1), -22);
        assert_eq!(fk_namei_utimens_preflight(0x100, -100, 1), -14);
        assert_eq!(fk_namei_utimens_preflight(0x100, 4, 1), -22);
        assert_eq!(fk_namei_utimens_path(0x1000, -100, 0, 1, 0, 0), 1);
        assert_eq!(fk_namei_utimens_path(0, 4, 0, 0, 1, 0), 0);
        assert_eq!(fk_namei_utimens_path(0, 4, 0, 0, 0, 0), -9);
        assert_eq!(fk_namei_utimens_path(0, 4, 0, 0, 0, 1), 3);
        assert_eq!(fk_namei_fallocate_args(4, -1, 0), -95);
        assert_eq!(fk_namei_fallocate_args(0, -1, 0), -22);
        assert_eq!(fk_namei_fallocate(2, i64::MAX, 1, 0, 0, 0, 0, 0), -9);
        assert_eq!(fk_namei_fallocate(2, i64::MAX, 1, 1, 0, 0, 0, 0), -27);
        assert_eq!(fk_namei_fallocate(2, 0, 1, 1, 0, 1, 0, 0), -22);
        assert_eq!(fk_namei_fallocate(3, 0, 1, 1, 0, 1, 0, 0), 1);
        assert_eq!(fk_namei_fallocate(0, 0, 1, 1, 0, 1, 0, 0), 2);
    }
    #[test]
    fn timestamps_classify_and_apply_owner_policy() {
        assert_eq!(fk_namei_time_action(0, -1), -22);
        assert_eq!(fk_namei_time_action(0, 999_999_999), 0);
        assert_eq!(fk_namei_time_action(0, 1_000_000_000), -22);
        assert_eq!(fk_namei_time_action(0, 0x3fff_ffff), 1);
        assert_eq!(fk_namei_time_action(0, 0x3fff_fffe), 2);
        assert_eq!(fk_namei_time_action(1, -1), 1);
        assert_eq!(fk_namei_time_permission(0, 0, 0, 0, 0), 0);
        assert_eq!(fk_namei_time_permission(1, 1, 0, 0, 0), 0);
        assert_eq!(fk_namei_time_permission(1, 0, 1, 0, 0), 1);
        assert_eq!(
            fk_namei_time_permission(1, 0, 0, 0x3fff_ffff, 0x3fff_ffff),
            1
        );
        assert_eq!(
            fk_namei_time_permission(1, 0, 0, 0x3fff_ffff, 0x3fff_fffe),
            -1
        );
        assert_eq!(fk_namei_timeval_valid(999_999, 0), 1);
        assert_eq!(fk_namei_timeval_valid(1_000_000, 0), 0);
    }
    #[test]
    fn open_flags_and_target_order() {
        let p = fk_namei_open_plan(O_PATH | O_CREAT | O_TRUNC | O_NOFOLLOW);
        assert_eq!(p.flags, O_PATH | O_NOFOLLOW);
        assert_eq!(fk_namei_open_target(O_DIRECTORY | O_CREAT, 0, 0), -22);
        assert_eq!(fk_namei_open_target(O_NOFOLLOW, 1, SYMLINK), -40);
        assert_eq!(fk_namei_open_target(O_CREAT | O_EXCL, 1, DIRECTORY), -17);
        assert_eq!(fk_namei_open_target(1, 1, DIRECTORY), -21);
        assert_eq!(fk_namei_open_target(0, 1, SOCKET), -6);
        assert_eq!(fk_namei_open_readonly(1, FIFO, 1), 0);
        assert_eq!(fk_namei_open_readonly(1, DIRECTORY, 1), -30);
    }
    #[test]
    fn fd_mutation_and_precedence() {
        assert_eq!(fk_namei_dirfd(7, 1, 0, 0, 1, 1), 0);
        assert_eq!(fk_namei_dirfd(7, 1, 0, 0, 1, 0), -9);
        assert_eq!(fk_namei_dirfd(7, 0, 1, 0, 1, 1), -20);
        assert_eq!(fk_namei_remove(1, 0, 0, 1, 1), -22);
        assert_eq!(fk_namei_remove(1, 0, 0, 1, 0), -20);
        assert_eq!(fk_namei_remove(0, 0, 0, 1, 0), -16);
        assert_eq!(fk_namei_link(1, 1, 0, 1), -17);
        assert_eq!(fk_namei_link(1, 0, 0, 1), -1);
        assert_eq!(fk_namei_rename_flags(3), -22);
        assert_eq!(fk_namei_rename_topology(0, 1, 0), -18);
        assert_eq!(fk_namei_rename_target(1, 0, 1), -16);
        assert_eq!(fk_namei_rename_target(1, 1, 1), 1);
    }
    #[test]
    fn resolve_constraints_and_special_names() {
        let mut lookup = 0;
        assert_eq!(unsafe { fk_namei_openat2(0, 0, 7, &mut lookup) }, 0);
        assert_eq!(lookup, (1 << 10) | (1 << 11) | (1 << 12));
        assert_eq!(unsafe { fk_namei_openat2(0, 0, 0x40, &mut lookup) }, -22);
        assert_eq!(unsafe { fk_namei_openat2(0, 0, 8, &mut lookup) }, -95);
        assert_eq!(unsafe { fk_namei_openat2(0, 0o600, 0, &mut lookup) }, -22);
        assert_eq!(
            unsafe { fk_namei_openat2(O_CREAT as u64, 0o600, 0, &mut lookup) },
            0
        );
        assert_eq!(unsafe { fk_namei_special_path(b"/a/.".as_ptr(), 4, 0) }, 1);
        assert_eq!(unsafe { fk_namei_special_path(b"///".as_ptr(), 3, 1) }, 1);
    }
}
