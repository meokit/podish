//! Open file description state. Host callbacks run after the final transition.
use std::sync::atomic::{AtomicI32, AtomicI64, Ordering};

pub struct FileState {
    refs: AtomicI32,
    position: AtomicI64,
    flags: AtomicI32,
    position_busy: std::sync::atomic::AtomicBool,
}

#[no_mangle]
pub extern "C" fn fk_file_new() -> *mut FileState {
    Box::into_raw(Box::new(FileState {
        refs: AtomicI32::new(1),
        position: AtomicI64::new(0),
        flags: AtomicI32::new(0),
        position_busy: std::sync::atomic::AtomicBool::new(false),
    }))
}
#[no_mangle]
pub unsafe extern "C" fn fk_file_drop(state: *mut FileState) {
    drop(unsafe { Box::from_raw(state) });
}
#[no_mangle]
pub extern "C" fn fk_file_refs(state: &FileState) -> i32 {
    state.refs.load(Ordering::SeqCst)
}
#[no_mangle]
pub extern "C" fn fk_file_get(state: &FileState) -> i32 {
    fk_file_try_get(state)
}
#[no_mangle]
pub extern "C" fn fk_file_try_get(state: &FileState) -> i32 {
    let mut observed = state.refs.load(Ordering::SeqCst);
    while observed > 0 && observed < i32::MAX {
        match state.refs.compare_exchange_weak(
            observed,
            observed + 1,
            Ordering::SeqCst,
            Ordering::SeqCst,
        ) {
            Ok(_) => return 1,
            Err(current) => observed = current,
        }
    }
    0
}
#[no_mangle]
pub extern "C" fn fk_file_close(state: &FileState) -> i32 {
    let mut observed = state.refs.load(Ordering::SeqCst);
    while observed > 0 {
        match state.refs.compare_exchange_weak(
            observed,
            observed - 1,
            Ordering::SeqCst,
            Ordering::SeqCst,
        ) {
            Ok(_) => return (observed == 1) as i32,
            Err(current) => observed = current,
        }
    }
    0
}
// The reservation is an atomic ownership token; no Rust mutex is held while
// host I/O runs or awaits. Contending workers defer to the owner.
#[no_mangle]
pub extern "C" fn fk_file_position_begin(state: &FileState) -> i32 {
    state
        .position_busy
        .compare_exchange(false, true, Ordering::SeqCst, Ordering::SeqCst)
        .is_ok() as i32
}
#[no_mangle]
pub extern "C" fn fk_file_position_end(state: &FileState) {
    state.position_busy.store(false, Ordering::SeqCst);
}
#[no_mangle]
pub extern "C" fn fk_file_position(state: &FileState) -> i64 {
    state.position.load(Ordering::SeqCst)
}
#[no_mangle]
pub extern "C" fn fk_file_set_position(state: &FileState, position: i64) {
    state.position.store(position, Ordering::SeqCst);
}
#[no_mangle]
pub extern "C" fn fk_file_flags(state: &FileState) -> i32 {
    state.flags.load(Ordering::SeqCst)
}
#[no_mangle]
pub extern "C" fn fk_file_set_flags(state: &FileState, flags: i32) {
    state.flags.store(flags, Ordering::SeqCst);
}

// Seek evaluates and publishes the new shared offset as one native transition.
#[no_mangle]
pub extern "C" fn fk_file_seek(
    state: &FileState,
    offset: i64,
    whence: i32,
    size: u64,
    nonseekable: i32,
) -> i64 {
    if nonseekable != 0 {
        return -29;
    } // ESPIPE
    let mut current = state.position.load(Ordering::SeqCst);
    loop {
        let position = match whence {
            0 => Some(offset),
            1 => current.checked_add(offset),
            2 => i64::try_from(size)
                .ok()
                .and_then(|size| size.checked_add(offset)),
            _ => None,
        };
        let Some(position) = position.filter(|p| *p >= 0) else {
            return -22;
        }; // EINVAL
        match state.position.compare_exchange_weak(
            current,
            position,
            Ordering::SeqCst,
            Ordering::SeqCst,
        ) {
            Ok(_) => return position,
            Err(observed) => current = observed,
        }
    }
}
#[no_mangle]
pub extern "C" fn fk_file_io_offset(
    state: &FileState,
    offset: i64,
    shared: i32,
    append: i32,
    size: i64,
) -> i64 {
    if shared == 0 {
        offset
    } else if append != 0 && state.flags.load(Ordering::SeqCst) & 1024 != 0 {
        size
    } else {
        state.position.load(Ordering::SeqCst)
    }
}
// Positioned-I/O and iovec validation return Linux errno values to the host.
#[no_mangle]
pub extern "C" fn fk_file_iov_count(count: i32) -> i32 {
    if (0..=1024).contains(&count) {
        0
    } else {
        -22
    }
}
#[no_mangle]
pub extern "C" fn fk_file_rwf_flags(flags: u32) -> i32 {
    if flags & !0x3f == 0 {
        0
    } else {
        -95
    }
}
#[no_mangle]
pub extern "C" fn fk_file_positioned_io(
    state: &FileState,
    offset: i64,
    allow_current: i32,
    nonseekable: i32,
) -> i32 {
    if state.flags.load(Ordering::SeqCst) & 0x200000 != 0 {
        return -9;
    }
    if offset < 0 && !(allow_current != 0 && offset == -1) {
        return -22;
    }
    if offset != -1 && nonseekable != 0 {
        return -29;
    }
    0
}
#[no_mangle]
pub unsafe extern "C" fn fk_file_iovec(
    length: u64,
    word_size: i32,
    total: u32,
    address: u64,
    limit: u64,
    validate: i32,
    count: *mut u32,
) -> i32 {
    let max_length = if word_size == 8 {
        i64::MAX as u64
    } else {
        i32::MAX as u64
    };
    if length > max_length || total > 0x7ffff000 {
        return -22;
    }
    let n = length.min((0x7ffff000 - total) as u64) as u32;
    if validate != 0 && (address >= limit || n as u64 > limit - address) {
        return -14;
    }
    unsafe {
        *count = n;
    }
    0
}
#[no_mangle]
pub extern "C" fn fk_file_partial_result(total: i32, result: i32) -> i32 {
    if total > 0 {
        total
    } else {
        result
    }
}
// sendfile result: 0 = continue, 1 = finish accumulated bytes, 2 = return
// error, 3 = wait for readiness then retry. Host delivers EPIPE signal.
#[no_mangle]
pub extern "C" fn fk_file_sendfile_step(
    writing: i32,
    result: i32,
    total: i32,
    nonblock: i32,
    has_task: i32,
) -> i32 {
    if result > 0 || (writing != 0 && result == 0) {
        return 0;
    }
    if result == 0 || total > 0 {
        return 1;
    }
    if result == -11 && nonblock == 0 && has_task != 0 {
        return 3;
    }
    2
}
#[no_mangle]
pub extern "C" fn fk_file_copy_access(
    in_path: i32,
    out_path: i32,
    in_flags: u32,
    out_flags: u32,
) -> i32 {
    if in_path != 0
        || out_path != 0
        || in_flags & 3 == 1
        || out_flags & 3 == 0
        || out_flags & 0x400 != 0
    {
        -9
    } else {
        0
    }
}
#[no_mangle]
pub extern "C" fn fk_file_copy_offsets(
    input: i64,
    output: i64,
    length: u32,
    same_inode: i32,
) -> i32 {
    if input < 0 || output < 0 {
        return -22;
    }
    if same_inode != 0 && input.abs_diff(output) < length as u64 {
        return -22;
    }
    0
}
// Copy read: 0 continue, 1 finish, 2 return error, 3 refresh offsets.
#[no_mangle]
pub extern "C" fn fk_file_copy_read(result: i32, total: i32, changed: i32) -> i32 {
    if result < 0 {
        if total == 0 {
            2
        } else {
            1
        }
    } else if changed != 0 {
        if total > 0 {
            1
        } else {
            3
        }
    } else if result == 0 {
        1
    } else {
        0
    }
}
#[no_mangle]
pub extern "C" fn fk_file_copy_write(result: i32, total: i32) -> i32 {
    if result < 0 {
        if total == 0 {
            2
        } else {
            1
        }
    } else if result == 0 {
        1
    } else {
        0
    }
}
#[no_mangle]
pub extern "C" fn fk_file_vmsplice_validate(count: u32, flags: u32) -> i32 {
    if count > 1024 || flags & !15 != 0 {
        -22
    } else {
        0
    }
}
// vmsplice: 0 proceed, 1 return completed count, 2 return error/EOF,
// 3 await readiness, 4 deliver SIGPIPE then return error.
#[no_mangle]
pub extern "C" fn fk_file_vmsplice_step(
    writing: i32,
    result: i32,
    total: i32,
    nonblock: i32,
) -> i32 {
    if result > 0 || (writing != 0 && result == 0) {
        return 0;
    }
    if total > 0 {
        return 1;
    }
    if result == -11 && nonblock == 0 {
        return 3;
    }
    if writing != 0 && result == -32 {
        return 4;
    }
    2
}
/// Duplicate a pinned host descriptor for a file mapping. Let the platform
/// library choose its close-on-exec ABI (including variadic fcntl on Darwin).
/// # Safety
/// On Unix, handle must name an open descriptor throughout the call. The
/// caller assumes ownership of the nonnegative descriptor returned.
#[cfg(not(target_arch = "wasm32"))]
#[no_mangle]
pub unsafe extern "C" fn fk_file_duplicate_handle(handle: isize) -> i32 {
    #[cfg(unix)]
    {
        use std::os::fd::{BorrowedFd, IntoRawFd};
        let Ok(fd) = i32::try_from(handle) else {
            return -9;
        };
        if fd < 0 {
            return -9;
        }
        unsafe { BorrowedFd::borrow_raw(fd) }
            .try_clone_to_owned()
            .map_or_else(
                |error| -error.raw_os_error().unwrap_or(5),
                |owned| owned.into_raw_fd(),
            )
    }
    #[cfg(not(unix))]
    {
        let _ = handle;
        -95
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn copy_and_vmsplice_policy_preserves_short_transfers() {
        assert_eq!(fk_file_copy_access(0, 0, 0, 1), 0);
        assert_eq!(fk_file_copy_access(0, 0, 0, 0x401), -9);
        assert_eq!(fk_file_copy_offsets(0, 5, 6, 1), -22);
        assert_eq!(fk_file_copy_offsets(0, 6, 6, 1), 0);
        assert_eq!(fk_file_copy_read(-5, 0, 1), 2);
        assert_eq!(fk_file_copy_read(1, 1, 1), 1);
        assert_eq!(fk_file_copy_read(1, 0, 1), 3);
        assert_eq!(fk_file_copy_write(-5, 1), 1);
        assert_eq!(fk_file_vmsplice_validate(1025, 0), -22);
        assert_eq!(fk_file_vmsplice_validate(1, 16), -22);
        assert_eq!(fk_file_vmsplice_step(1, -32, 0, 0), 4);
        assert_eq!(fk_file_vmsplice_step(1, -32, 3, 0), 1);
        assert_eq!(fk_file_vmsplice_step(0, -11, 0, 0), 3);
        assert_eq!(fk_file_vmsplice_step(0, -11, 0, 1), 2);
    }

    #[test]
    fn sendfile_short_error_and_wait_policy() {
        assert_eq!(fk_file_sendfile_step(0, 0, 0, 0, 1), 1);
        assert_eq!(fk_file_sendfile_step(0, -11, 0, 0, 1), 3);
        assert_eq!(fk_file_sendfile_step(0, -11, 0, 1, 1), 2);
        assert_eq!(fk_file_sendfile_step(1, -32, 7, 0, 1), 1);
        assert_eq!(fk_file_sendfile_step(1, -32, 0, 0, 1), 2);
        assert_eq!(fk_file_sendfile_step(1, 0, 0, 0, 1), 0);
    }

    #[test]
    fn position_reservation_has_one_owner_and_can_be_released() {
        let state = std::sync::Arc::new(FileState {
            refs: AtomicI32::new(1),
            position: AtomicI64::new(0),
            flags: AtomicI32::new(0),
            position_busy: std::sync::atomic::AtomicBool::new(false),
        });
        let wins = AtomicI32::new(0);
        std::thread::scope(|scope| {
            for _ in 0..8 {
                let state = state.clone();
                let wins = &wins;
                scope.spawn(move || {
                    if fk_file_position_begin(&state) != 0 {
                        wins.fetch_add(1, Ordering::SeqCst);
                    }
                });
            }
        });
        assert_eq!(wins.load(Ordering::SeqCst), 1);
        assert_eq!(fk_file_position_begin(&state), 0);
        fk_file_position_end(&state);
        assert_eq!(fk_file_position_begin(&state), 1);
        fk_file_position_end(&state);
    }

    #[test]
    fn shared_state_and_final_close() {
        let state = FileState {
            refs: AtomicI32::new(1),
            position: AtomicI64::new(0),
            flags: AtomicI32::new(0),
            position_busy: std::sync::atomic::AtomicBool::new(false),
        };
        fk_file_set_position(&state, 42);
        fk_file_set_flags(&state, 7);
        assert_eq!(fk_file_position(&state), 42);
        assert_eq!(fk_file_flags(&state), 7);
        assert_eq!(fk_file_try_get(&state), 1);
        assert_eq!(fk_file_close(&state), 0);
        assert_eq!(fk_file_close(&state), 1);
        assert_eq!(fk_file_try_get(&state), 0);
    }
    #[test]
    fn positioned_vector_and_partial_policy() {
        let state = FileState {
            refs: AtomicI32::new(1),
            position: AtomicI64::new(0),
            flags: AtomicI32::new(0),
            position_busy: std::sync::atomic::AtomicBool::new(false),
        };
        assert_eq!(fk_file_positioned_io(&state, -1, 0, 0), -22);
        assert_eq!(fk_file_positioned_io(&state, -1, 1, 1), 0);
        assert_eq!(fk_file_positioned_io(&state, 2, 1, 1), -29);
        let mut count = 0;
        assert_eq!(
            unsafe { fk_file_iovec(20, 8, 0x7fffeff8, 1, 100, 1, &mut count) },
            0
        );
        assert_eq!(count, 8);
        assert_eq!(
            unsafe { fk_file_iovec(2, 8, 0, 99, 100, 1, &mut count) },
            -14
        );
        assert_eq!(
            unsafe { fk_file_iovec(i64::MAX as u64 + 1, 8, 0, 0, 100, 0, &mut count) },
            -22
        );
        assert_eq!(fk_file_partial_result(5, -14), 5);
        assert_eq!(fk_file_partial_result(0, -14), -14);
    }
    #[test]
    fn seek_and_shared_offset_policy() {
        let state = FileState {
            refs: AtomicI32::new(1),
            position: AtomicI64::new(10),
            flags: AtomicI32::new(1024),
            position_busy: std::sync::atomic::AtomicBool::new(false),
        };
        assert_eq!(fk_file_seek(&state, 2, 1, 0, 0), 12);
        assert_eq!(fk_file_seek(&state, -1, 0, 0, 0), -22);
        assert_eq!(fk_file_seek(&state, 0, 0, 0, 1), -29);
        assert_eq!(fk_file_io_offset(&state, 7, 0, 1, 100), 7);
        assert_eq!(fk_file_io_offset(&state, -1, 1, 1, 100), 100);
        assert_eq!(fk_file_io_offset(&state, -1, 1, 0, 100), 12);
    }

    #[test]
    fn duplicated_description_keeps_wide_position_and_independent_open_does_not() {
        let file = unsafe { Box::from_raw(fk_file_new()) };
        let other = unsafe { Box::from_raw(fk_file_new()) };
        assert_eq!(fk_file_get(&file), 1);
        let alias = &*file;
        let far = (1_i64 << 32) + 17;
        assert_eq!(fk_file_seek(&file, far, 0, 0, 0), far);
        assert_eq!(fk_file_position_begin(alias), 1);
        assert_eq!(fk_file_position_begin(&file), 0);
        assert_eq!(fk_file_position_begin(&other), 1);
        assert_eq!(fk_file_position(&other), 0);
        fk_file_position_end(&other);

        fk_file_set_flags(alias, 1024);
        assert_eq!(fk_file_io_offset(&file, -1, 1, 1, far + 1), far + 1);
        assert_eq!(fk_file_io_offset(&file, far - 1, 0, 1, far + 1), far - 1);
        assert_eq!(fk_file_position(alias), far);
        assert_eq!(fk_file_flags(&other), 0);
        fk_file_position_end(alias);
        assert_eq!(fk_file_close(&file), 0);

        assert_eq!(fk_file_position_begin(alias), 1);
        assert_eq!(fk_file_seek(alias, i64::MAX, 1, 0, 0), -22);
        assert_eq!(fk_file_seek(alias, 0, 2, u64::MAX, 0), -22);
        assert_eq!(fk_file_position(alias), far);
        fk_file_position_end(alias);
        assert_eq!(fk_file_close(alias), 1);
        assert_eq!(fk_file_try_get(alias), 0);
        assert_eq!(fk_file_close(&other), 1);
    }

    #[test]
    fn overflow_and_closed_state_reject_new_refs() {
        let state = FileState {
            refs: AtomicI32::new(i32::MAX),
            position: AtomicI64::new(0),
            flags: AtomicI32::new(0),
            position_busy: std::sync::atomic::AtomicBool::new(false),
        };
        assert_eq!(fk_file_get(&state), 0);
        assert_eq!(fk_file_refs(&state), i32::MAX);
        state.refs.store(0, Ordering::SeqCst);
        assert_eq!(fk_file_close(&state), 0);
        assert_eq!(fk_file_get(&state), 0);
        assert_eq!(fk_file_refs(&state), 0);
    }
    #[test]
    fn concurrent_final_close_has_one_winner() {
        let state = std::sync::Arc::new(FileState {
            refs: AtomicI32::new(1),
            position: AtomicI64::new(0),
            flags: AtomicI32::new(0),
            position_busy: std::sync::atomic::AtomicBool::new(false),
        });
        let wins = AtomicI32::new(0);
        std::thread::scope(|scope| {
            for _ in 0..8 {
                let state = state.clone();
                let wins = &wins;
                scope.spawn(move || {
                    wins.fetch_add(fk_file_close(&state), Ordering::SeqCst);
                });
            }
        });
        assert_eq!(wins.load(Ordering::SeqCst), 1);
        assert_eq!(fk_file_refs(&state), 0);
        assert_eq!(fk_file_try_get(&state), 0);
    }
    #[test]
    fn concurrent_refs_release_once() {
        let state = std::sync::Arc::new(FileState {
            refs: AtomicI32::new(1),
            position: AtomicI64::new(0),
            flags: AtomicI32::new(0),
            position_busy: std::sync::atomic::AtomicBool::new(false),
        });
        std::thread::scope(|scope| {
            for _ in 0..8 {
                let state = state.clone();
                scope.spawn(move || {
                    for _ in 0..1000 {
                        assert_eq!(fk_file_try_get(&state), 1);
                        assert_eq!(fk_file_close(&state), 0);
                    }
                });
            }
        });
        assert_eq!(fk_file_close(&state), 1);
    }
}
