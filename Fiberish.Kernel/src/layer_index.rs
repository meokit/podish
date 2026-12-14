//! Immutable layer namespace. The adapter's gate spans mutations and publication
//! of the corresponding managed payloads. No host pointer survives a call.
use std::collections::HashMap;

const SLASH: u16 = b'/' as u16;
const INVALID: i32 = -1;
const NOT_DIRECTORY: i32 = -2;

#[derive(Default)]
struct Children {
    names: HashMap<Vec<u8>, i32>,
    order: Vec<i32>,
}

struct Entry {
    slot: i32,
    directory: bool,
}

#[derive(Default)]
pub struct LayerIndex {
    // UTF-16 preserves ordinal path ordering for stable inode numbers. Guest
    // component lookups use the raw name bytes, including on invalid UTF-8.
    paths: HashMap<Vec<u16>, Entry>,
    children: HashMap<i32, Children>,
}

impl LayerIndex {
    fn set(&mut self, path: &[u16], directory: bool) -> i32 {
        if let Some(existing) = self.paths.get_mut(path) {
            existing.directory = directory;
            return existing.slot;
        }
        if path.first() != Some(&SLASH)
            || path.contains(&0)
            || char::decode_utf16(path.iter().copied()).any(|c| c.is_err())
        {
            return INVALID;
        }
        // Allocate the leaf first, then each missing ancestor, preserving
        // Entries iteration order. Validate the entire edit before publishing.
        let mut prefix = path;
        let mut count = 1;
        while prefix.len() > 1 {
            let slash = prefix.iter().rposition(|&c| c == SLASH).unwrap();
            if slash + 1 == prefix.len() || (slash > 0 && prefix[slash - 1] == SLASH) {
                return INVALID;
            }
            prefix = &prefix[..slash.max(1)];
            if let Some(parent) = self.paths.get(prefix) {
                if !parent.directory {
                    return NOT_DIRECTORY;
                }
                break;
            }
            count += 1;
        }
        if self.paths.len() + count > i32::MAX as usize {
            return INVALID;
        }
        let slot = self.paths.len() as i32;
        let mut current = path;
        for offset in 0..count {
            let id = slot + offset as i32;
            self.paths.insert(
                current.to_vec(),
                Entry {
                    slot: id,
                    directory: directory || offset != 0,
                },
            );
            if current.len() == 1 {
                break;
            }
            let slash = current.iter().rposition(|&c| c == SLASH).unwrap();
            let name = String::from_utf16(&current[slash + 1..])
                .unwrap()
                .into_bytes();
            current = &current[..slash.max(1)];
            let parent = self.paths.get(current).map_or(id + 1, |e| e.slot);
            let siblings = self.children.entry(parent).or_default();
            siblings.names.insert(name, id);
            siblings.order.push(id);
        }
        slot
    }

    fn directory(&self, slot: i32) -> &[i32] {
        self.children.get(&slot).map_or(&[], |c| c.order.as_slice())
    }

    fn numbers(&self, out: &mut [i32]) {
        let mut paths: Vec<_> = self.paths.iter().collect();
        paths.sort_unstable_by_key(|(path, _)| *path);
        for (ordinal, (_, entry)) in paths.into_iter().enumerate() {
            out[entry.slot as usize] = ordinal as i32 + 1;
        }
    }
}

#[no_mangle]
pub extern "C" fn fk_layer_index_new() -> *mut LayerIndex {
    Box::into_raw(Box::default())
}

/// # Safety
/// Release the index once, after its last use.
#[no_mangle]
pub unsafe extern "C" fn fk_layer_index_drop(index: *mut LayerIndex) {
    drop(unsafe { Box::from_raw(index) });
}

/// # Safety
/// `path` contains `len` readable UTF-16 units. The caller holds the index gate.
#[no_mangle]
pub unsafe extern "C" fn fk_layer_index_set(
    index: &mut LayerIndex,
    path: *const u16,
    len: usize,
    directory: i32,
    count: &mut i32,
) -> i32 {
    if path.is_null() {
        return INVALID;
    }
    let slot = index.set(
        unsafe { std::slice::from_raw_parts(path, len) },
        directory != 0,
    );
    *count = index.paths.len() as i32;
    slot
}

/// # Safety
/// `path` contains `len` readable UTF-16 units.
#[no_mangle]
pub unsafe extern "C" fn fk_layer_index_find(
    index: &LayerIndex,
    path: *const u16,
    len: usize,
) -> i32 {
    if path.is_null() {
        return INVALID;
    }
    index
        .paths
        .get(unsafe { std::slice::from_raw_parts(path, len) })
        .map_or(INVALID, |e| e.slot)
}

/// # Safety
/// `name` contains `len` readable bytes.
#[no_mangle]
pub unsafe extern "C" fn fk_layer_index_child(
    index: &LayerIndex,
    parent: i32,
    name: *const u8,
    len: usize,
) -> i32 {
    if name.is_null() {
        return INVALID;
    }
    let bytes = unsafe { std::slice::from_raw_parts(name, len) };
    index
        .children
        .get(&parent)
        .and_then(|dir| dir.names.get(bytes))
        .copied()
        .unwrap_or(INVALID)
}

/// # Safety
/// `out` contains `capacity` writable slots, or is null for a size query.
#[no_mangle]
pub unsafe extern "C" fn fk_layer_index_children(
    index: &LayerIndex,
    parent: i32,
    out: *mut i32,
    capacity: usize,
) -> usize {
    let order = index.directory(parent);
    if !out.is_null() && capacity >= order.len() {
        unsafe { std::ptr::copy_nonoverlapping(order.as_ptr(), out, order.len()) };
    }
    order.len()
}

/// # Safety
/// `out` contains `count` writable slots.
#[no_mangle]
pub unsafe extern "C" fn fk_layer_index_numbers(
    index: &LayerIndex,
    out: *mut i32,
    count: usize,
) -> i32 {
    if out.is_null() || count != index.paths.len() {
        return INVALID;
    }
    index.numbers(unsafe { std::slice::from_raw_parts_mut(out, count) });
    0
}

#[cfg(test)]
mod tests {
    use super::*;

    fn units(value: &str) -> Vec<u16> {
        value.encode_utf16().collect()
    }

    #[test]
    fn implicit_parents_and_replacements_keep_slots_and_child_order() {
        let mut index = LayerIndex::default();
        assert_eq!(index.set(&units("/"), true), 0);
        assert_eq!(index.set(&units("/a/b/猫"), false), 1);
        assert_eq!(index.set(&units("/a/b/a"), false), 4);
        assert_eq!(index.set(&units("/a"), true), 3);
        assert_eq!(index.set(&units("/a/b/猫"), true), 1);
        assert_eq!(index.directory(0), &[3]);
        assert_eq!(index.directory(3), &[2]);
        assert_eq!(index.directory(2), &[1, 4]);
        assert_eq!(index.children[&2].names["猫".as_bytes()], 1);
    }

    #[test]
    fn malformed_or_blocked_prefix_never_publishes_partial_ancestors() {
        let mut index = LayerIndex::default();
        index.set(&units("/file"), false);
        assert_eq!(index.set(&units("/file/sub/leaf"), false), NOT_DIRECTORY);
        for path in [
            units("/a//b"),
            units("/a/"),
            units("/a/\0"),
            vec![SLASH, 0xd800],
        ] {
            assert_eq!(index.set(&path, false), INVALID);
        }
        assert_eq!(index.paths.len(), 2);
    }

    #[test]
    fn stable_numbers_use_utf16_ordinal_order() {
        let mut index = LayerIndex::default();
        for path in ["/", "/\u{e000}", "/😀", "/abc"] {
            index.set(&units(path), path == "/");
        }
        let mut numbers = [0; 4];
        index.numbers(&mut numbers);
        assert_eq!(numbers, [1, 4, 3, 2]);
    }
}
