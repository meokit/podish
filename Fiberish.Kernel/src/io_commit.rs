//! Cursor operations shared by synchronous page copies and resumed I/O.
//! The caller holds the position token for an implicit-offset operation.
//! Guest faults and async driver waits always run outside that token.
use crate::file::{fk_file_io_offset, fk_file_position, fk_file_set_position, FileState};

/// At a page boundary, a changed position (or append EOF) ends a previously
/// committed prefix. Before the first byte, use the latest offset instead.
#[no_mangle]
pub extern "C" fn fk_io_cursor(
    state: &FileState,
    expected: i64,
    completed: i32,
    writing: i32,
    size: i64,
) -> i64 {
    let next = fk_file_io_offset(state, expected, 1, writing, size);
    if completed > 0 && (next != expected || fk_file_position(state) != expected) {
        return -1;
    }
    next
}

/// Publish only the bytes successfully transferred. Positioned I/O advances
/// its local cursor without touching the open description shared by dup.
#[no_mangle]
pub extern "C" fn fk_io_commit(
    state: &FileState,
    start: i64,
    transferred: i32,
    shared: i32,
) -> i64 {
    if transferred <= 0 {
        return start;
    }
    let Some(end) = start.checked_add(i64::from(transferred)) else {
        return -75; // EOVERFLOW
    };
    if shared != 0 {
        fk_file_set_position(state, end);
    }
    end
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::file::{fk_file_new, fk_file_set_flags};

    #[test]
    fn short_copy_and_positioned_retry_keep_the_shared_prefix() {
        let file = unsafe { Box::from_raw(fk_file_new()) };
        let far = 1_i64 << 33;
        assert_eq!(fk_io_commit(&file, far, 3, 1), far + 3);
        assert_eq!(fk_io_commit(&file, 0, 9, 0), 9);
        assert_eq!(fk_io_commit(&file, far, -14, 1), far);
        assert_eq!(fk_io_commit(&file, 0, 0, 1), 0);
        assert_eq!(fk_io_commit(&file, i64::MAX, 1, 1), -75);
        assert_eq!(fk_file_position(&file), far + 3);
    }

    #[test]
    fn seek_or_another_appender_ends_only_a_nonempty_vector() {
        let file = unsafe { Box::from_raw(fk_file_new()) };
        fk_file_set_position(&file, 40);
        assert_eq!(fk_io_cursor(&file, 16, 0, 0, 0), 40);
        assert_eq!(fk_io_cursor(&file, 16, 5, 0, 0), -1);
        fk_file_set_flags(&file, 1024);
        assert_eq!(fk_io_cursor(&file, 40, 0, 1, 64), 64);
        assert_eq!(fk_io_cursor(&file, 40, 4, 1, 64), -1);
        assert_eq!(fk_io_cursor(&file, 64, 4, 1, 64), -1);
        assert_eq!(fk_io_cursor(&file, 40, 4, 1, 40), 40);
    }
}
