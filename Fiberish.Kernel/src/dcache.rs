//! Directory cache indexes exact filename bytes to host-owned dentry roots.
//! Bucket slot reuse and within-bucket ordering mirror FsNameMap enumeration.
use std::collections::HashMap;
use std::slice;

struct Bucket {
    hash: i32,
    entries: Vec<(Vec<u8>, u64)>,
}
#[derive(Default)]
pub struct Dcache {
    by_hash: HashMap<i32, usize>,
    buckets: Vec<Option<Bucket>>,
    free: Vec<usize>,
    count: usize,
}
impl Dcache {
    fn lookup(&self, hash: i32, name: &[u8]) -> u64 {
        self.by_hash
            .get(&hash)
            .and_then(|&i| self.buckets[i].as_ref())
            .and_then(|b| b.entries.iter().find(|e| e.0 == name))
            .map_or(0, |e| e.1)
    }
    fn set(&mut self, hash: i32, name: &[u8], root: u64) -> u64 {
        assert_ne!(root, 0);
        let i = match self.by_hash.get(&hash) {
            Some(&i) => i,
            None => {
                let i = self.free.pop().unwrap_or(self.buckets.len());
                if i == self.buckets.len() {
                    self.buckets.push(None);
                }
                self.buckets[i] = Some(Bucket {
                    hash,
                    entries: Vec::new(),
                });
                self.by_hash.insert(hash, i);
                i
            }
        };
        let entries = &mut self.buckets[i].as_mut().unwrap().entries;
        if let Some(entry) = entries.iter_mut().find(|e| e.0 == name) {
            return std::mem::replace(&mut entry.1, root);
        }
        entries.push((name.to_vec(), root));
        self.count += 1;
        0
    }
    fn remove(&mut self, hash: i32, name: &[u8]) -> u64 {
        let Some(&i) = self.by_hash.get(&hash) else {
            return 0;
        };
        let bucket = self.buckets[i].as_mut().unwrap();
        let Some(position) = bucket.entries.iter().position(|e| e.0 == name) else {
            return 0;
        };
        let (_, root) = bucket.entries.remove(position);
        self.count -= 1;
        if bucket.entries.is_empty() {
            self.by_hash.remove(&bucket.hash);
            self.buckets[i] = None;
            self.free.push(i);
        }
        root
    }
}
unsafe fn name<'a>(bytes: *const u8, len: usize) -> &'a [u8] {
    if len == 0 {
        &[]
    } else {
        unsafe { slice::from_raw_parts(bytes, len) }
    }
}
#[no_mangle]
pub extern "C" fn fk_dcache_new() -> *mut Dcache {
    Box::into_raw(Box::default())
}
#[no_mangle]
pub unsafe extern "C" fn fk_dcache_drop(cache: *mut Dcache) {
    drop(unsafe { Box::from_raw(cache) });
}
#[no_mangle]
pub extern "C" fn fk_dcache_count(cache: &Dcache) -> usize {
    cache.count
}
#[no_mangle]
pub unsafe extern "C" fn fk_dcache_lookup(
    cache: &Dcache,
    hash: i32,
    bytes: *const u8,
    len: usize,
) -> u64 {
    cache.lookup(hash, unsafe { name(bytes, len) })
}
#[no_mangle]
pub unsafe extern "C" fn fk_dcache_set(
    cache: &mut Dcache,
    hash: i32,
    bytes: *const u8,
    len: usize,
    root: u64,
) -> u64 {
    cache.set(hash, unsafe { name(bytes, len) }, root)
}
#[no_mangle]
pub unsafe extern "C" fn fk_dcache_remove(
    cache: &mut Dcache,
    hash: i32,
    bytes: *const u8,
    len: usize,
) -> u64 {
    cache.remove(hash, unsafe { name(bytes, len) })
}
#[no_mangle]
pub unsafe extern "C" fn fk_dcache_snapshot(
    cache: &Dcache,
    output: *mut u64,
    capacity: usize,
) -> usize {
    if capacity >= cache.count {
        let mut i = 0;
        for bucket in cache.buckets.iter().flatten() {
            for (_, root) in &bucket.entries {
                unsafe {
                    output.add(i).write(*root);
                }
                i += 1;
            }
        }
    }
    cache.count
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn byte_names_collisions_replacement_and_bucket_reuse() {
        let mut cache = Dcache::default();
        assert_eq!(cache.set(1, &[0xff], 1), 0);
        assert_eq!(cache.set(2, b"b", 2), 0);
        assert_eq!(cache.set(1, b"c", 3), 0);
        assert_eq!(cache.set(1, &[0xff], 4), 1);
        assert_eq!(cache.lookup(1, &[0xff]), 4);
        assert_eq!(cache.remove(2, b"b"), 2);
        assert_eq!(cache.set(3, b"d", 5), 0);
        let mut output = [0; 3];
        assert_eq!(
            unsafe { fk_dcache_snapshot(&cache, output.as_mut_ptr(), 3) },
            3
        );
        assert_eq!(output, [4, 3, 5]);
        assert_eq!(cache.remove(1, &[0xff]), 4);
        assert_eq!(cache.remove(1, &[0xff]), 0);
    }
    #[test]
    fn snapshot_requires_complete_buffer_and_empty_name() {
        let mut cache = Dcache::default();
        unsafe {
            fk_dcache_set(&mut cache, 0, std::ptr::null(), 0, 3);
            fk_dcache_set(&mut cache, 1, b"x".as_ptr(), 1, 4);
            let mut roots = [99; 2];
            assert_eq!(fk_dcache_snapshot(&cache, roots.as_mut_ptr(), 1), 2);
            assert_eq!(roots, [99, 99]);
            assert_eq!(fk_dcache_snapshot(&cache, roots.as_mut_ptr(), 2), 2);
            assert_eq!(roots, [3, 4]);
        }
    }
}
