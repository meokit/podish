//! Raw-byte path checks shared by Native walks and wasm32 guests:
//! creation-time validation, the last-component split, and the component
//! scanner Native `PathWalk` iterates with. Nothing here validates UTF-8,
//! folds `.` or `..`, or touches a filesystem; input stays raw bytes.
use std::slice;

pub(super) const ENOENT: i32 = -2;
const ENAMETOOLONG: i32 = -36;
const PATH_MAX: usize = 4096;
const NAME_MAX: usize = 255;

fn validate(bytes: &[u8]) -> i32 {
    if bytes.is_empty() {
        return ENOENT;
    }
    if bytes.len() >= PATH_MAX {
        return ENAMETOOLONG;
    }
    let mut len = 0;
    for &b in bytes {
        if b == 0 {
            return ENOENT;
        }
        if b == b'/' {
            len = 0;
        } else {
            len += 1;
            if len > NAME_MAX {
                return ENAMETOOLONG;
            }
        }
    }
    0
}

#[no_mangle]
pub unsafe extern "C" fn fk_path_validate(bytes: *const u8, len: usize) -> i32 {
    if bytes.is_null() {
        return ENOENT;
    }
    validate(slice::from_raw_parts(bytes, len))
}

#[no_mangle]
pub unsafe extern "C" fn fk_path_split(
    bytes: *const u8,
    len: usize,
    slash: &mut i32,
    end: &mut i32,
) -> i32 {
    if bytes.is_null() {
        return ENOENT;
    }
    let path = slice::from_raw_parts(bytes, len);
    let error = validate(path);
    if error != 0 {
        return error;
    }
    let Some(last) = path.iter().rposition(|&b| b != b'/') else {
        return ENOENT;
    };
    *end = (last + 1) as i32;
    *slash = path[..last]
        .iter()
        .rposition(|&b| b == b'/')
        .map_or(-1, |i| i as i32);
    0
}

/// Component scanner for Native walks. Starting at `pos`, which may land
/// mid-component, it skips runs of `/` and returns the next non-empty
/// component as `(start, end, last)`: `end` is the open index after the
/// component's final byte and `last` says no non-slash byte follows, so
/// trailing slashes count as done. `None` means no component remains.
/// Each call rescans only the slash run before the next component, so
/// iterating with the previous `end` costs O(n) across the whole path.
#[cfg(any(test, not(target_arch = "wasm32")))]
pub(crate) fn next_component(path: &[u8], pos: usize) -> Option<(usize, usize, bool)> {
    let mut start = pos;
    while path.get(start) == Some(&b'/') {
        start += 1;
    }
    path.get(start)?;
    let mut end = start;
    while end < path.len() && path[end] != b'/' {
        end += 1;
    }
    let mut next = end;
    while path.get(next) == Some(&b'/') {
        next += 1;
    }
    Some((start, end, next == path.len()))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn component_validation_and_create_split_preserve_bytes() {
        assert_eq!(validate(b"a/\xff"), 0);
        assert_eq!(validate(b"a\0b"), ENOENT);
        let mut long = vec![b'a'; 257];
        long[256] = 0;
        assert_eq!(validate(&long), ENAMETOOLONG);
        let mut slash = 0;
        let mut end = 0;
        let bytes = b"a/\xff///";
        assert_eq!(
            unsafe { fk_path_split(bytes.as_ptr(), bytes.len(), &mut slash, &mut end) },
            0
        );
        assert_eq!((slash, end), (1, 3));
    }

    #[test]
    fn validate_bounds_and_error_priority() {
        assert_eq!(validate(b""), ENOENT);
        // Total length is checked before any byte.
        assert_eq!(validate(&[0; PATH_MAX]), ENAMETOOLONG);
        assert_eq!(validate(&[0; PATH_MAX - 1]), ENOENT);
        // A NUL met before an oversized component wins.
        let mut nul_then_long = vec![b'x', 0];
        nul_then_long.extend(std::iter::repeat_n(b'a', NAME_MAX));
        assert_eq!(validate(&nul_then_long), ENOENT);
        // NAME_MAX per component is fine; one more is not.
        assert_eq!(validate(&vec![b'a'; NAME_MAX]), 0);
        assert_eq!(validate(&vec![b'a'; NAME_MAX + 1]), ENAMETOOLONG);
        // Slashes reset the component length.
        let mut split = vec![b'a'; NAME_MAX];
        split.push(b'/');
        split.push(b'a');
        assert_eq!(validate(&split), 0);
    }

    #[test]
    fn null_pointers_are_enoent_and_keep_outputs() {
        assert_eq!(unsafe { fk_path_validate(std::ptr::null(), 0) }, ENOENT);
        let (mut slash, mut end) = (7, 9);
        assert_eq!(
            unsafe { fk_path_split(std::ptr::null(), 4, &mut slash, &mut end) },
            ENOENT
        );
        assert_eq!((slash, end), (7, 9));
    }

    #[test]
    fn split_reports_last_component_bounds() {
        let cases: [(&[u8], i32, i32); 5] = [
            (b"abc", -1, 3),
            (b"a/b", 1, 3),
            (b"a/b///", 1, 3),
            (b"/abc", 0, 4),
            (b"a///b//", 3, 5),
        ];
        for (bytes, want_slash, want_end) in cases {
            let (mut slash, mut end) = (0, 0);
            assert_eq!(
                unsafe { fk_path_split(bytes.as_ptr(), bytes.len(), &mut slash, &mut end) },
                0
            );
            assert_eq!((slash, end), (want_slash, want_end));
        }
    }

    #[test]
    fn split_failure_keeps_outputs_untouched() {
        for bytes in [&b""[..], &b"///"[..], &b"a\0b"[..]] {
            let (mut slash, mut end) = (7, 9);
            assert_eq!(
                unsafe { fk_path_split(bytes.as_ptr(), bytes.len(), &mut slash, &mut end) },
                ENOENT
            );
            assert_eq!((slash, end), (7, 9));
        }
    }

    #[test]
    fn scanner_returns_components_from_any_offset() {
        let path = b"a//\xff/..";
        assert_eq!(next_component(path, 0), Some((0, 1, false)));
        // Starting inside a slash run or mid-component resumes at the byte.
        assert_eq!(next_component(path, 1), Some((3, 4, false)));
        assert_eq!(next_component(path, 3), Some((3, 4, false)));
        assert_eq!(next_component(path, 4), Some((5, 7, true)));
        assert_eq!(next_component(path, 7), None);
        assert_eq!(next_component(path, usize::MAX), None);
        assert_eq!(next_component(b"", 0), None);
        assert_eq!(next_component(b"///", 0), None);
        // Dots are plain names; no folding, no UTF-8 checks.
        assert_eq!(next_component(b".", 0), Some((0, 1, true)));
        assert_eq!(next_component(b"a/\xff", 2), Some((2, 3, true)));
    }

    #[test]
    fn scanner_treats_nul_as_a_byte_and_accepts_mid_component_offsets() {
        let path = b"//ab///.//..//\0\xff///";
        assert_eq!(next_component(path, 3), Some((3, 4, false)));
        assert_eq!(next_component(path, 12), Some((14, 16, true)));
        assert_eq!(next_component(path, 15), Some((15, 16, true)));
        assert_eq!(next_component(path, 16), None);
        assert_eq!(next_component(path, path.len() + 1), None);
    }

    #[test]
    fn scanner_iteration_covers_the_whole_path() {
        let path = b"alpha//beta/gamma///";
        let mut pos = 0;
        let mut names: Vec<&[u8]> = Vec::new();
        let mut last_flags = Vec::new();
        while let Some((start, end, last)) = next_component(path, pos) {
            names.push(&path[start..end]);
            last_flags.push(last);
            pos = end;
        }
        assert_eq!(names, vec![&b"alpha"[..], &b"beta"[..], &b"gamma"[..]]);
        assert_eq!(last_flags, vec![false, false, true]);
    }
}
