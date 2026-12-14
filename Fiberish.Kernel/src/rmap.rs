//! Owner-relative reverse mappings. The CLR owner gate covers the index and
//! its root slots. An alias is identified by its address space and VMA, even
//! when the same VMA object occurs in more than one address space.
use std::collections::{BTreeMap, HashMap};

#[repr(C)]
#[derive(Clone, Copy, Default, Eq, PartialEq, Ord, PartialOrd)]
pub struct Alias {
    mm: u64,
    area: u64,
}
#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct Hit {
    address: u64,
    slot: u32,
    kind: u32,
}

enum Bucket {
    Single(Alias, Hit),
    Multiple(BTreeMap<Alias, Hit>),
}
impl Bucket {
    fn get(&self, key: Alias) -> Option<Hit> {
        match self {
            Self::Single(k, h) => (*k == key).then_some(*h),
            Self::Multiple(map) => map.get(&key).copied(),
        }
    }
    fn put(&mut self, key: Alias, hit: Hit) {
        match self {
            Self::Single(k, h) if *k == key => *h = hit,
            Self::Single(k, h) => *self = Self::Multiple(BTreeMap::from([(*k, *h), (key, hit)])),
            Self::Multiple(map) => {
                map.insert(key, hit);
            }
        }
    }
}

#[derive(Default)]
pub struct ReverseMap {
    buckets: HashMap<(u32, usize), Bucket>,
    free: Vec<u32>,
    next: u32,
}

#[no_mangle]
pub extern "C" fn fk_rmap_new() -> *mut ReverseMap {
    Box::into_raw(Box::default())
}
/// # Safety
/// The owner must no longer use the directory or any of its slots.
#[no_mangle]
pub unsafe extern "C" fn fk_rmap_drop(index: *mut ReverseMap) {
    drop(unsafe { Box::from_raw(index) });
}

#[no_mangle]
pub extern "C" fn fk_rmap_slot(index: &ReverseMap) -> u32 {
    index.free.last().copied().unwrap_or(index.next)
}

/// 0 lookup, 1 insert or update, 2 remove, 3 rebind. Return 1 for an
/// existing alias, 2 for insertion. A conflict leaves both aliases intact.
#[no_mangle]
pub extern "C" fn fk_rmap_change(
    index: &mut ReverseMap,
    page: u32,
    host: usize,
    kind: u32,
    op: u32,
    key: Alias,
    new: Alias,
    address: u64,
    out: &mut Hit,
) -> i32 {
    let id = (page, host);
    let Some(old) = index.buckets.get(&id).and_then(|b| b.get(key)) else {
        if op != 1 {
            return 0;
        }
        let slot = match index.free.pop() {
            Some(slot) => slot,
            None if index.next < i32::MAX as u32 => {
                index.next += 1;
                index.next - 1
            }
            None => return -1,
        };
        *out = Hit {
            slot,
            address,
            kind,
        };
        index
            .buckets
            .entry(id)
            .and_modify(|b| b.put(key, *out))
            .or_insert(Bucket::Single(key, *out));
        return 2;
    };
    if old.kind != kind {
        return 0;
    }
    *out = old;
    let bucket = index.buckets.get_mut(&id).unwrap();
    match op {
        0 => {}
        1 => bucket.put(key, Hit { address, ..old }),
        2 => {
            match bucket {
                Bucket::Single(..) => {
                    index.buckets.remove(&id);
                }
                Bucket::Multiple(map) => {
                    map.remove(&key);
                    if map.len() == 1 {
                        let (&alias, &hit) = map.first_key_value().unwrap();
                        *bucket = Bucket::Single(alias, hit);
                    }
                }
            }
            index.free.push(old.slot);
        }
        3 => {
            if key != new && bucket.get(new).is_some() {
                return 0;
            }
            let updated = Hit { address, ..old };
            match bucket {
                Bucket::Single(..) => *bucket = Bucket::Single(new, updated),
                Bucket::Multiple(map) => {
                    map.remove(&key);
                    map.insert(new, updated);
                }
            }
        }
        _ => return 0,
    }
    1
}

/// No writes on insufficient capacity. All callbacks run after the borrow.
/// # Safety
/// Output must be writable for capacity hits and disjoint from the index.
#[no_mangle]
pub unsafe extern "C" fn fk_rmap_snapshot(
    index: &ReverseMap,
    page: u32,
    host: usize,
    output: *mut Hit,
    capacity: usize,
) -> usize {
    match index.buckets.get(&(page, host)) {
        None => 0,
        Some(Bucket::Single(_, h)) => {
            if capacity > 0 {
                unsafe {
                    *output = *h;
                }
            }
            1
        }
        Some(Bucket::Multiple(map)) => {
            if map.len() <= capacity {
                for (i, hit) in map.values().enumerate() {
                    unsafe {
                        *output.add(i) = *hit;
                    }
                }
            }
            map.len()
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn conflicting_rebind_and_recycled_slots_preserve_other_hosts() {
        let mut index = ReverseMap::default();
        let a = Alias { mm: 1, area: 1 };
        let b = Alias { mm: 2, area: 1 };
        let mut h = Hit::default();
        assert_eq!(fk_rmap_change(&mut index, 3, 7, 1, 1, a, a, 41, &mut h), 2);
        assert_eq!(fk_rmap_change(&mut index, 3, 7, 1, 1, b, b, 42, &mut h), 2);
        assert_eq!(fk_rmap_change(&mut index, 3, 7, 1, 3, b, a, 99, &mut h), 0);
        assert_eq!(fk_rmap_change(&mut index, 3, 7, 1, 0, b, b, 0, &mut h), 1);
        assert_eq!(h.address, 42);
        assert_eq!(fk_rmap_change(&mut index, 3, 7, 1, 2, a, a, 0, &mut h), 1);
        assert_eq!(fk_rmap_change(&mut index, 3, 9, 1, 1, a, a, 51, &mut h), 2);
        assert_eq!(h.slot, 0);
        assert_eq!(unsafe { fk_rmap_snapshot(&index, 3, 7, &mut h, 1) }, 1);
        assert_eq!((h.address, h.slot), (42, 1));
    }
}
