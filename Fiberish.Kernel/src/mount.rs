//! Namespace-local mount topology. IDs identify host-owned objects, never pointers.
use std::collections::HashMap;

#[derive(Default)]
pub struct MountIndex {
    locations: HashMap<(u64, u64), u64>,
    mounts: HashMap<u64, (u64, u64)>,
    order: Vec<u64>,
}

impl MountIndex {
    fn insert(&mut self, id: u64, parent: u64, dentry: u64) -> bool {
        if id == 0
            || dentry == 0
            || self.mounts.contains_key(&id)
            || self.locations.contains_key(&(parent, dentry))
        {
            return false;
        }
        self.locations.insert((parent, dentry), id);
        self.mounts.insert(id, (parent, dentry));
        self.order.push(id);
        true
    }
    fn remove(&mut self, id: u64) -> bool {
        let Some(location) = self.mounts.remove(&id) else {
            return false;
        };
        self.locations.remove(&location);
        self.order.retain(|&entry| entry != id);
        true
    }
}

#[no_mangle]
pub extern "C" fn fk_mount_new() -> *mut MountIndex {
    Box::into_raw(Box::default())
}
#[no_mangle]
pub unsafe extern "C" fn fk_mount_drop(index: *mut MountIndex) {
    drop(unsafe { Box::from_raw(index) });
}
#[no_mangle]
pub extern "C" fn fk_mount_contains(index: &MountIndex, id: u64) -> i32 {
    index.mounts.contains_key(&id) as i32
}
#[no_mangle]
pub extern "C" fn fk_mount_lookup(index: &MountIndex, parent: u64, dentry: u64) -> u64 {
    index.locations.get(&(parent, dentry)).copied().unwrap_or(0)
}
#[no_mangle]
pub extern "C" fn fk_mount_insert(
    index: &mut MountIndex,
    id: u64,
    parent: u64,
    dentry: u64,
) -> i32 {
    index.insert(id, parent, dentry) as i32
}
#[no_mangle]
pub extern "C" fn fk_mount_remove(index: &mut MountIndex, id: u64) -> i32 {
    index.remove(id) as i32
}
#[no_mangle]
pub extern "C" fn fk_mount_count(index: &MountIndex) -> usize {
    index.order.len()
}
#[no_mangle]
pub unsafe extern "C" fn fk_mount_snapshot(
    index: &MountIndex,
    output: *mut u64,
    capacity: usize,
) -> usize {
    let count = index.order.len();
    if capacity >= count && count != 0 {
        unsafe {
            std::ptr::copy_nonoverlapping(index.order.as_ptr(), output, count);
        }
    }
    count
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn identity_duplicates_and_reinsertion() {
        let mut i = MountIndex::default();
        assert!(i.insert(1, 0, 10));
        assert!(i.insert(2, 1, 10)); // same dentry in a different mount
        assert!(!i.insert(3, 1, 10));
        assert!(!i.insert(2, 0, 11));
        assert!(i.remove(1));
        assert!(!i.remove(1));
        assert!(i.insert(1, 0, 10));
        assert_eq!(i.order, [2, 1]);
        assert_eq!(fk_mount_lookup(&i, 1, 10), 2);
    }
    #[test]
    fn snapshot_requires_complete_buffer() {
        let mut i = MountIndex::default();
        i.insert(1, 0, 1);
        i.insert(2, 1, 2);
        let mut a = [99; 2];
        assert_eq!(unsafe { fk_mount_snapshot(&i, a.as_mut_ptr(), 1) }, 2);
        assert_eq!(a, [99, 99]);
        assert_eq!(unsafe { fk_mount_snapshot(&i, a.as_mut_ptr(), 2) }, 2);
        assert_eq!(a, [1, 2]);
    }
}
