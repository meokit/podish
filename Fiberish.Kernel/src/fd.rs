//! Per-CLONE_FILES descriptor namespace. A root is a compact index into the host's
//! table-local array of live driver references. No host address crosses this ABI.
//! SharedFdTable holds its gate across each mutation and matching root update.
//! Readers take the same gate until they have acquired a pin (never during I/O).
use std::collections::{BTreeMap, BTreeSet};

const EBADF: i32 = -9;
const EBUSY: i32 = -16;
const EINVAL: i32 = -22;
const EMFILE: i32 = -24;

#[derive(Clone, Copy)]
struct Slot {
    root: i32,
    cloexec: bool,
    // A hint only. The host must check for the same file description before
    // using a sibling as proof that a close cannot run the driver destructor.
    duplicate_of: Option<i32>,
}

#[derive(Default)]
pub struct Table {
    slots: BTreeMap<i32, Slot>,
    reserved: BTreeSet<i32>,
    free_roots: Vec<i32>,
    prefix: i32,
}

impl Table {
    fn fork(&self) -> Self {
        // An in-progress open (Binder, FIFO, DMA) belongs to the parent alone.
        Self {
            slots: self.slots.clone(),
            free_roots: self.free_roots.clone(),
            ..Self::default()
        }
    }

    fn find(&mut self, min: i32, limit: u64) -> i32 {
        if min < 0 {
            return EINVAL;
        }
        let mut fd = self.prefix.max(min);
        while (fd as u64) < limit {
            if !self.slots.contains_key(&fd) && !self.reserved.contains(&fd) {
                if min <= self.prefix {
                    self.prefix = fd;
                }
                return fd;
            }
            let Some(next) = fd.checked_add(1) else { break };
            fd = next;
        }
        EMFILE
    }

    fn put(&mut self, fd: i32, cloexec: bool, duplicate_of: Option<i32>) -> i32 {
        // Replacements reuse their old binding. A new high-water index is bounded by
        // the live count before insertion, even for a sparse, high fd.
        let root = match self.slots.get(&fd) {
            Some(slot) => slot.root,
            None => self.free_roots.pop().unwrap_or(self.slots.len() as i32),
        };
        self.slots.insert(
            fd,
            Slot {
                root,
                cloexec,
                duplicate_of,
            },
        );
        root
    }

    fn remove(&mut self, fd: i32) -> i32 {
        let Some(slot) = self.slots.remove(&fd) else {
            return EBADF;
        };
        self.prefix = self.prefix.min(fd);
        self.free_roots.push(slot.root);
        slot.root
    }
}

#[no_mangle]
pub extern "C" fn fk_fd_new() -> *mut Table {
    Box::into_raw(Box::default())
}

// The only caller is the owning SafeHandle's ReleaseHandle.
#[no_mangle]
pub unsafe extern "C" fn fk_fd_drop(t: *mut Table) {
    drop(unsafe { Box::from_raw(t) });
}

#[no_mangle]
pub extern "C" fn fk_fd_fork(t: &Table) -> *mut Table {
    Box::into_raw(Box::new(t.fork()))
}

#[no_mangle]
pub extern "C" fn fk_fd_count(t: &Table) -> i32 {
    t.slots.len() as i32
}

#[no_mangle]
pub extern "C" fn fk_fd_has_cloexec(t: &Table) -> i32 {
    i32::from(t.slots.values().any(|slot| slot.cloexec))
}

#[no_mangle]
pub extern "C" fn fk_fd_lookup(t: &Table, fd: i32) -> i32 {
    t.slots.get(&fd).map_or(EBADF, |s| s.root)
}

#[no_mangle]
pub extern "C" fn fk_fd_sibling(t: &Table, fd: i32) -> i32 {
    t.slots
        .get(&fd)
        .and_then(|s| s.duplicate_of)
        .map_or(EBADF, |source| fk_fd_lookup(t, source))
}

#[no_mangle]
pub extern "C" fn fk_fd_flags(t: &Table, fd: i32) -> i32 {
    t.slots.get(&fd).map_or(EBADF, |s| i32::from(s.cloexec))
}

#[no_mangle]
pub extern "C" fn fk_fd_set_flags(t: &mut Table, fd: i32, cloexec: i32) -> i32 {
    let Some(slot) = t.slots.get_mut(&fd) else {
        return EBADF;
    };
    slot.cloexec = cloexec != 0;
    0
}

#[no_mangle]
pub extern "C" fn fk_fd_reserve(t: &mut Table, limit: u64) -> i32 {
    let fd = t.find(0, limit);
    if fd >= 0 {
        t.reserved.insert(fd);
    }
    fd
}

#[no_mangle]
pub extern "C" fn fk_fd_unreserve(t: &mut Table, fd: i32) {
    if t.reserved.remove(&fd) {
        t.prefix = t.prefix.min(fd);
    }
}

#[no_mangle]
pub extern "C" fn fk_fd_install(t: &mut Table, fd: i32, cloexec: i32, reserved: i32) -> i32 {
    if fd < 0 {
        return EBADF;
    }
    if reserved != 0 && (!t.reserved.contains(&fd) || t.slots.contains_key(&fd)) {
        return EBUSY;
    }
    t.put(fd, cloexec != 0, None)
}

#[no_mangle]
pub extern "C" fn fk_fd_alloc(
    t: &mut Table,
    min: i32,
    limit: u64,
    cloexec: i32,
    root: &mut i32,
) -> i32 {
    let fd = t.find(min, limit);
    if fd >= 0 {
        *root = t.put(fd, cloexec != 0, None);
    }
    fd
}

#[no_mangle]
pub extern "C" fn fk_fd_dup(
    t: &mut Table,
    source: i32,
    min: i32,
    limit: u64,
    cloexec: i32,
    exact: i32,
    source_root: &mut i32,
    target_root: &mut i32,
) -> i32 {
    let Some(slot) = t.slots.get(&source) else {
        return EBADF;
    };
    *source_root = slot.root;
    let target = if exact != 0 {
        if min < 0 {
            return EBADF;
        }
        if source == min {
            *target_root = -1;
            return source;
        }
        if t.reserved.contains(&min) {
            return EBUSY;
        }
        min
    } else {
        if min < 0 || min as u64 >= limit {
            return EINVAL;
        }
        let fd = t.find(min, limit);
        if fd < 0 {
            return fd;
        }
        fd
    };
    *target_root = t.put(target, cloexec != 0, Some(source));
    target
}

#[no_mangle]
pub extern "C" fn fk_fd_remove(t: &mut Table, fd: i32) -> i32 {
    t.remove(fd)
}

#[repr(C)]
pub struct Binding {
    fd: i32,
    root: i32,
}

// Output buffers below are provided by the adapter under the table gate.
// A zero-sized array may arrive as null. Check capacity before touching it.
#[no_mangle]
pub unsafe extern "C" fn fk_fd_snapshot(
    t: &Table,
    cloexec_only: i32,
    out: *mut Binding,
    cap: usize,
) -> i32 {
    if cap < t.slots.len() {
        return EINVAL;
    }
    let mut n = 0;
    for (&fd, slot) in &t.slots {
        if cloexec_only == 0 || slot.cloexec {
            unsafe {
                out.add(n).write(Binding {
                    fd,
                    root: slot.root,
                })
            };
            n += 1;
        }
    }
    n as i32
}

#[no_mangle]
pub unsafe extern "C" fn fk_fd_range(
    t: &mut Table,
    first: u32,
    last: u32,
    mark: i32,
    cloexec_only: i32,
    out: *mut i32,
    cap: usize,
) -> i32 {
    if first > last || first > i32::MAX as u32 {
        return 0;
    }
    let range = first as i32..=last.min(i32::MAX as u32) as i32;
    if mark != 0 {
        for (_, slot) in t.slots.range_mut(range) {
            slot.cloexec = true;
        }
        return 0;
    }
    if cap < t.slots.len() {
        return EINVAL;
    }
    let mut n = 0;
    t.slots.retain(|&fd, slot| {
        if !range.contains(&fd) || cloexec_only != 0 && !slot.cloexec {
            return true;
        }
        t.free_roots.push(slot.root);
        unsafe { out.add(n).write(slot.root) };
        n += 1;
        false
    });
    if n > 0 {
        t.prefix = t.prefix.min(first as i32);
    }
    if t.slots.is_empty() {
        t.free_roots = Vec::new();
    }
    n as i32
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn sparse_dup_and_fork_reservations() {
        let mut t = Table::default();
        let mut src = 0;
        let mut dst = 0;
        assert_eq!(fk_fd_alloc(&mut t, 0, 16, 1, &mut src), 0);
        assert_eq!(fk_fd_reserve(&mut t, 2), 1);
        assert_eq!(fk_fd_dup(&mut t, 0, 1, 16, 0, 1, &mut src, &mut dst), EBUSY);
        assert_eq!(fk_fd_dup(&mut t, 0, 0, 2, 0, 0, &mut src, &mut dst), EMFILE);
        assert_eq!(
            fk_fd_dup(&mut t, 0, i32::MAX, u64::MAX, 0, 0, &mut src, &mut dst),
            i32::MAX
        );
        assert_eq!((src, dst), (0, 1));
        assert_eq!(fk_fd_sibling(&t, i32::MAX), 0);
        let mut child = t.fork();
        assert_eq!(fk_fd_reserve(&mut child, 2), 1);
        assert_eq!(fk_fd_set_flags(&mut child, 0, 0), 0);
        assert_eq!(fk_fd_flags(&t, 0), 1);
        assert_eq!(fk_fd_install(&mut t, 1, 1, 1), 2);
        assert_eq!(fk_fd_install(&mut t, 1, 0, 1), EBUSY);
        fk_fd_unreserve(&mut t, 1);
        assert_eq!(fk_fd_dup(&mut t, 0, 1, 16, 0, 1, &mut src, &mut dst), 1);
        assert_eq!(dst, 2);
        assert_eq!(fk_fd_flags(&t, 1), 0);
        assert_eq!(fk_fd_remove(&mut t, 0), 0);
        assert_eq!(fk_fd_sibling(&t, 1), EBADF);
        assert_eq!(fk_fd_lookup(&child, 0), 0);
    }

    #[test]
    fn close_range_and_recycle_compact_roots() {
        let mut t = Table::default();
        let mut root = -1;
        for i in 0..16 {
            assert_eq!(fk_fd_alloc(&mut t, 0, 16, 0, &mut root), i);
            assert_eq!(root, i);
        }
        let mut removed = [0; 16];
        unsafe {
            assert_eq!(fk_fd_range(&mut t, 2, 5, 1, 0, std::ptr::null_mut(), 0), 0);
            assert_eq!(
                fk_fd_range(&mut t, 0, u32::MAX, 0, 1, removed.as_mut_ptr(), 16),
                4
            );
        }
        assert_eq!(removed[..4], [2, 3, 4, 5]);
        for i in 2..6 {
            assert_eq!(fk_fd_alloc(&mut t, 0, 16, 0, &mut root), i);
            assert!((2..=5).contains(&root));
        }
        assert_eq!(fk_fd_alloc(&mut t, 0, 16, 0, &mut root), EMFILE);
        assert_eq!(
            t.slots
                .values()
                .map(|x| x.root)
                .collect::<BTreeSet<_>>()
                .len(),
            16
        );
    }
}
