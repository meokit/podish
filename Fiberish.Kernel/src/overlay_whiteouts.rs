//! The overlay superblock gate covers both the marker index and the adapter's
//! backing updates. Snapshots copy bytes out under that same gate.
use std::collections::{BTreeMap, BTreeSet};

const PREFIX: &[u8] = b".wh.";
const OPAQUE: &[u8] = b".wh..wh..opq";
const CHAR_DEVICE: i32 = 0x2000;

#[derive(Default)]
struct Directory {
    names: BTreeSet<Vec<u8>>,
    opaque: bool,
}

#[derive(Default)]
pub struct Whiteouts(BTreeMap<(u32, u64), Directory>);

#[no_mangle]
pub extern "C" fn fk_ovl_whiteouts_new() -> *mut Whiteouts {
    Box::into_raw(Box::default())
}

/// # Safety
/// Release one owned handle after all users have left the gate.
#[no_mangle]
pub unsafe extern "C" fn fk_ovl_whiteouts_free(state: *mut Whiteouts) {
    drop(unsafe { Box::from_raw(state) })
}

// An empty pinned span can have a null address.
unsafe fn bytes<'a>(ptr: *const u8, len: usize) -> &'a [u8] {
    if len == 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(ptr, len) }
    }
}

/// # Safety
/// The component is readable for the duration of the operation.
#[no_mangle]
pub unsafe extern "C" fn fk_ovl_whiteout_set(
    state: &mut Whiteouts,
    dev: u32,
    ino: u64,
    name: *const u8,
    len: usize,
    add: i32,
) -> i32 {
    let name = unsafe { bytes(name, len) };
    let key = (dev, ino);
    if add != 0 {
        if name.is_empty() || name.contains(&0) || name.contains(&b'/') {
            return -22;
        }
        state.0.entry(key).or_default().names.insert(name.to_vec());
    } else if let Some(dir) = state.0.get_mut(&key) {
        dir.names.remove(name);
        if dir.names.is_empty() && !dir.opaque {
            state.0.remove(&key);
        }
    }
    0
}

#[no_mangle]
pub extern "C" fn fk_ovl_mark_opaque(state: &mut Whiteouts, dev: u32, ino: u64) {
    state.0.entry((dev, ino)).or_default().opaque = true;
}

#[no_mangle]
pub extern "C" fn fk_ovl_forget_dir(state: &mut Whiteouts, dev: u32, ino: u64) {
    state.0.remove(&(dev, ino));
}

// Bit 0 hides this name entirely, bit 1 disables lookup in all lower layers.
/// # Safety
/// The component is readable for the duration of the operation.
#[no_mangle]
pub unsafe extern "C" fn fk_ovl_visibility(
    state: &Whiteouts,
    dev: u32,
    ino: u64,
    name: *const u8,
    len: usize,
    encoded_whiteout: i32,
    encoded_opaque: i32,
) -> i32 {
    let name = unsafe { bytes(name, len) };
    let dir = state.0.get(&(dev, ino));
    let hidden = encoded_whiteout != 0 || dir.is_some_and(|d| d.names.contains(name));
    let opaque = encoded_opaque != 0 || dir.is_some_and(|d| d.opaque);
    i32::from(hidden) | (i32::from(opaque) << 1)
}

/// # Safety
/// Output is null for a size query or writable for capacity bytes.
/// Components cannot contain NUL, so a snapshot needs no host-sized offsets.
#[no_mangle]
pub unsafe extern "C" fn fk_ovl_whiteout_names(
    state: &Whiteouts,
    dev: u32,
    ino: u64,
    out: *mut u8,
    capacity: usize,
) -> usize {
    let Some(dir) = state.0.get(&(dev, ino)) else {
        return 0;
    };
    let needed = dir.names.iter().map(|name| name.len() + 1).sum();
    if !out.is_null() && capacity >= needed {
        let mut cursor = out;
        for name in &dir.names {
            unsafe {
                std::ptr::copy_nonoverlapping(name.as_ptr(), cursor, name.len());
                cursor.add(name.len()).write(0);
                cursor = cursor.add(name.len() + 1);
            }
        }
    }
    needed
}

/// # Safety
/// Output is null or writable for capacity pairs of u64 values.
#[no_mangle]
pub unsafe extern "C" fn fk_ovl_whiteout_dirs(
    state: &Whiteouts,
    out: *mut u64,
    capacity: usize,
) -> usize {
    if !out.is_null() && capacity >= state.0.len() {
        for (i, &(dev, ino)) in state.0.keys().enumerate() {
            unsafe {
                out.add(i * 2).write(u64::from(dev));
                out.add(i * 2 + 1).write(ino);
            }
        }
    }
    state.0.len()
}

// A positive value is the byte offset of the encoded target. A bare
// prefix is reserved but does not represent a valid hidden component.
const OPAQUE_MARKER: i32 = -1;
const EMPTY_MARKER: i32 = -2;
const DEVICE_MARKER: i32 = -3;

/// # Safety
/// The raw name is readable for this call.
#[no_mangle]
pub unsafe extern "C" fn fk_ovl_marker(name: *const u8, len: usize, kind: i32, rdev: u32) -> i32 {
    let name = unsafe { bytes(name, len) };
    if name == OPAQUE {
        OPAQUE_MARKER
    } else if name == PREFIX {
        EMPTY_MARKER
    } else if name.starts_with(PREFIX) {
        PREFIX.len() as i32
    } else if kind == CHAR_DEVICE && rdev == 0 {
        DEVICE_MARKER
    } else {
        0
    }
}

/// # Safety
/// Name is a borrowed component. Output is null or a distinct writable
/// buffer with the given capacity. An empty component requests the opaque marker.
#[no_mangle]
pub unsafe extern "C" fn fk_ovl_encode_marker(
    name: *const u8,
    len: usize,
    out: *mut u8,
    capacity: usize,
) -> usize {
    let name = unsafe { bytes(name, len) };
    let prefix = if name.is_empty() { OPAQUE } else { PREFIX };
    let needed = prefix.len() + name.len();
    if !out.is_null() && capacity >= needed {
        unsafe {
            std::ptr::copy_nonoverlapping(prefix.as_ptr(), out, prefix.len());
            std::ptr::copy_nonoverlapping(name.as_ptr(), out.add(prefix.len()), name.len());
        }
    }
    needed
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::ptr;

    #[test]
    fn names_are_isolated_by_device_and_full_inode_and_snapshots_are_bounded() {
        let mut state = Whiteouts::default();
        let ino = u64::MAX;
        let name = b"a\xff";
        unsafe {
            for _ in 0..2 {
                assert_eq!(
                    fk_ovl_whiteout_set(&mut state, 3, ino, name.as_ptr(), 2, 1),
                    0
                );
            }
            assert_eq!(
                fk_ovl_whiteout_set(&mut state, 3, 5, b"/".as_ptr(), 1, 1),
                -22
            );
            assert_eq!(
                fk_ovl_whiteout_set(&mut state, 3, 5, ptr::null(), 0, 1),
                -22
            );
            let mut dirs = [0; 2];
            assert_eq!(fk_ovl_whiteout_dirs(&state, dirs.as_mut_ptr(), 1), 1);
            assert_eq!(dirs, [3, ino]);
            let mut out = [0x11; 3];
            assert_eq!(
                fk_ovl_whiteout_names(&state, 3, ino, out.as_mut_ptr(), 2),
                3
            );
            assert_eq!(out, [0x11; 3]);
            assert_eq!(
                fk_ovl_whiteout_names(&state, 3, ino, out.as_mut_ptr(), 3),
                3
            );
            assert_eq!(out, *b"a\xff\0");
            assert_eq!(fk_ovl_visibility(&state, 3, ino, name.as_ptr(), 2, 0, 0), 1);
            assert_eq!(
                fk_ovl_visibility(&state, 3, u32::MAX.into(), name.as_ptr(), 2, 0, 0),
                0
            );
            assert_eq!(fk_ovl_visibility(&state, 4, ino, name.as_ptr(), 2, 0, 0), 0);
            fk_ovl_whiteout_set(&mut state, 3, ino, name.as_ptr(), 2, 0);
            assert_eq!(fk_ovl_whiteout_dirs(&state, ptr::null_mut(), 0), 0);
        }
    }

    #[test]
    fn opacity_survives_last_removal_and_encoded_probes_are_transient() {
        let mut state = Whiteouts::default();
        let p = b"x".as_ptr();
        unsafe {
            assert_eq!(fk_ovl_visibility(&state, 0, 1, p, 1, 1, 1), 3);
            assert_eq!(fk_ovl_visibility(&state, 0, 1, p, 1, 0, 0), 0);
            fk_ovl_mark_opaque(&mut state, 0, 1);
            fk_ovl_whiteout_set(&mut state, 0, 1, p, 1, 1);
            assert_eq!(fk_ovl_visibility(&state, 0, 1, p, 1, 0, 0), 3);
            fk_ovl_whiteout_set(&mut state, 0, 1, p, 1, 0);
            assert_eq!(fk_ovl_visibility(&state, 0, 1, p, 1, 0, 0), 2);
            assert_eq!(fk_ovl_whiteout_dirs(&state, ptr::null_mut(), 0), 1);
            fk_ovl_forget_dir(&mut state, 0, 1);
            assert_eq!(fk_ovl_whiteout_dirs(&state, ptr::null_mut(), 0), 0);
        }
    }

    #[test]
    fn markers_preserve_raw_bytes_and_device_rules() {
        let marker = |s: &[u8], kind, dev| unsafe { fk_ovl_marker(s.as_ptr(), s.len(), kind, dev) };
        assert_eq!(marker(OPAQUE, CHAR_DEVICE, 0), OPAQUE_MARKER);
        assert_eq!(marker(PREFIX, CHAR_DEVICE, 0), EMPTY_MARKER);
        assert_eq!(marker(b"a", CHAR_DEVICE, 0), DEVICE_MARKER);
        assert_eq!(marker(b"a", CHAR_DEVICE, 1), 0);
        assert_eq!(marker(b"a", 0x6000, 0), 0);
        let mut encoded = [0; 6];
        unsafe {
            let len = fk_ovl_encode_marker(b"a\xff".as_ptr(), 2, encoded.as_mut_ptr(), 6);
            assert_eq!(len, 6);
            assert_eq!(encoded, *b".wh.a\xff");
            assert_eq!(marker(&encoded, CHAR_DEVICE, 0), 4);
            assert_eq!(
                fk_ovl_encode_marker(ptr::null(), 0, ptr::null_mut(), 0),
                OPAQUE.len()
            );
        }
    }
}
