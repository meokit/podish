//! Per-CLONE_FILES descriptor namespace. A root is a compact index into the host's
//! table-local array of live driver references. Browser read grants may also
//! lend a pinned payload pointer until join. No driver pointer crosses the ABI.
//! SharedFdTable holds its gate across each mutation and matching root update.
//! Readers take the same gate until they have acquired a pin (never during I/O).
//! During a Browser round the owner holds that gate for all participating
//! lanes. The base slots stay fixed except for atomic CLOEXEC bits. Worker
//! duplicates and pending closes are published when their owner joins.
use std::collections::{BTreeMap, BTreeSet};
use std::sync::atomic::{AtomicBool, Ordering};

#[cfg(any(test, target_arch = "wasm32"))]
pub(crate) mod browser;

// Membership and order are native; slots only identify host-owned roots.
pub struct TaskTables {
    entries: Vec<Option<(u64, usize)>>,
    lookup: BTreeMap<u64, usize>,
    free: Vec<usize>,
    initial: bool,
}
#[no_mangle]
pub extern "C" fn fk_fd_tasks_new() -> *mut TaskTables {
    Box::into_raw(Box::new(TaskTables {
        entries: Vec::new(),
        lookup: BTreeMap::new(),
        free: Vec::new(),
        initial: true,
    }))
}
#[no_mangle]
pub unsafe extern "C" fn fk_fd_tasks_drop(p: *mut TaskTables) {
    drop(Box::from_raw(p));
}
#[no_mangle]
pub extern "C" fn fk_fd_tasks_lookup(p: &TaskTables, task: u64) -> i32 {
    p.lookup.get(&task).map_or(-1, |&i| i as i32)
}
// -2 transfers the bootstrap reference, -1 retains the fallback; otherwise retain this slot.
#[no_mangle]
pub extern "C" fn fk_fd_tasks_choose(p: &TaskTables) -> i32 {
    if p.initial {
        -2
    } else {
        p.entries
            .iter()
            .position(Option::is_some)
            .map_or(-1, |i| i as i32)
    }
}
#[no_mangle]
pub extern "C" fn fk_fd_tasks_insert(
    p: &mut TaskTables,
    task: u64,
    table: usize,
    bootstrap: i32,
) -> i32 {
    if task == 0 || table == 0 || fk_fd_tasks_lookup(p, task) >= 0 || (bootstrap != 0 && !p.initial)
    {
        return -1;
    }
    let slot = p.free.pop().unwrap_or(p.entries.len());
    if slot == p.entries.len() {
        p.entries.push(Some((task, table)));
    } else {
        p.entries[slot] = Some((task, table));
    }
    p.lookup.insert(task, slot);
    if bootstrap != 0 {
        p.initial = false;
    }
    slot as i32
}
#[no_mangle]
pub extern "C" fn fk_fd_tasks_replace(p: &mut TaskTables, task: u64, table: usize) -> i32 {
    let slot = fk_fd_tasks_lookup(p, task);
    if slot >= 0 && table != 0 {
        p.entries[slot as usize] = Some((task, table));
        slot
    } else {
        -1
    }
}
#[no_mangle]
pub extern "C" fn fk_fd_tasks_remove(p: &mut TaskTables, task: u64) -> i32 {
    let slot = fk_fd_tasks_lookup(p, task);
    if slot >= 0 {
        p.entries[slot as usize] = None;
        p.lookup.remove(&task);
        p.free.push(slot as usize);
    }
    slot
}
#[no_mangle]
pub extern "C" fn fk_fd_tasks_first(p: &TaskTables) -> i32 {
    p.entries
        .iter()
        .position(Option::is_some)
        .map_or(-1, |i| i as i32)
}
#[no_mangle]
pub unsafe extern "C" fn fk_fd_tasks_snapshot(
    p: &TaskTables,
    output: *mut usize,
    capacity: usize,
) -> usize {
    let count = p.lookup.len();
    if !output.is_null() && capacity >= count {
        let mut at = 0;
        for (slot, entry) in p.entries.iter().enumerate() {
            if entry.is_some() {
                *output.add(at) = slot;
                at += 1;
            }
        }
    }
    count
}
#[no_mangle]
pub extern "C" fn fk_fd_tasks_take_initial(p: &mut TaskTables) -> i32 {
    i32::from(std::mem::replace(&mut p.initial, false))
}
// 1 selects retaining the table; 0 selects a private copy.
#[no_mangle]
pub extern "C" fn fk_fd_tasks_inherit_shared(table: &Table, share: i32) -> i32 {
    if share == 0 {
        return 0;
    }
    fk_fd_ref(table, 1);
    1
}
#[no_mangle]
pub extern "C" fn fk_fd_tasks_unshare(table: &Table) -> i32 {
    i32::from(fk_fd_refs(table) > 1)
}
#[no_mangle]
pub unsafe extern "C" fn fk_fd_tasks_checkpoint(
    p: &TaskTables,
    tasks: *const u64,
    count: usize,
    current: usize,
    refs: i32,
) -> i32 {
    if count == 0 || tasks.is_null() || refs != count as i32 {
        return 0;
    }
    let tasks = std::slice::from_raw_parts(tasks, count);
    i32::from(tasks.iter().all(|&task| {
        let slot = fk_fd_tasks_lookup(p, task);
        slot >= 0 && p.entries[slot as usize].is_some_and(|(_, table)| table == current)
    }))
}

const EBADF: i32 = -9;
const EBUSY: i32 = -16;
const EINVAL: i32 = -22;
const EMFILE: i32 = -24;

struct Slot {
    root: i32,
    cloexec: AtomicBool,
    // A hint only. The host must check for the same file description before
    // using a sibling as proof that a close cannot run the driver destructor.
    duplicate_of: Option<i32>,
}

impl Clone for Slot {
    fn clone(&self) -> Self {
        // fork copies the current flag, not a shared reference to the bit.
        Self {
            root: self.root,
            cloexec: AtomicBool::new(self.cloexec.load(Ordering::SeqCst)),
            duplicate_of: self.duplicate_of,
        }
    }
}

impl Slot {
    fn flags(&self, set: Option<bool>) -> i32 {
        if let Some(flag) = set {
            self.cloexec.store(flag, Ordering::SeqCst);
            0
        } else {
            i32::from(self.cloexec.load(Ordering::SeqCst))
        }
    }
}

pub struct Table {
    slots: BTreeMap<i32, Slot>,
    reserved: BTreeSet<i32>,
    free_roots: Vec<i32>,
    prefix: i32,
    refs: std::sync::atomic::AtomicI32,
    #[cfg(any(test, target_arch = "wasm32"))]
    browser: browser::Overlay,
}
impl Default for Table {
    fn default() -> Self {
        Self {
            slots: BTreeMap::new(),
            reserved: BTreeSet::new(),
            free_roots: Vec::new(),
            prefix: 0,
            refs: std::sync::atomic::AtomicI32::new(1),
            #[cfg(any(test, target_arch = "wasm32"))]
            browser: browser::Overlay::default(),
        }
    }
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
        let fd = self.candidate(min, limit, |_| false);
        if fd >= 0 && min <= self.prefix {
            self.prefix = fd;
        }
        fd
    }

    fn candidate(&self, min: i32, limit: u64, occupied: impl Fn(i32) -> bool) -> i32 {
        if min < 0 {
            return EINVAL;
        }
        let mut fd = self.prefix.max(min);
        while (fd as u64) < limit {
            if !self.slots.contains_key(&fd) && !self.reserved.contains(&fd) && !occupied(fd) {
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
                cloexec: AtomicBool::new(cloexec),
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
pub extern "C" fn fk_fd_refs(t: &Table) -> i32 {
    t.refs.load(std::sync::atomic::Ordering::SeqCst)
}
#[no_mangle]
pub extern "C" fn fk_fd_ref(t: &Table, delta: i32) -> i32 {
    t.refs
        .fetch_add(delta, std::sync::atomic::Ordering::SeqCst)
        .wrapping_add(delta)
}

#[no_mangle]
pub extern "C" fn fk_fd_count(t: &Table) -> i32 {
    t.slots.len() as i32
}

#[no_mangle]
pub extern "C" fn fk_fd_has_cloexec(t: &Table) -> i32 {
    i32::from(
        t.slots
            .values()
            .any(|slot| slot.cloexec.load(Ordering::SeqCst)),
    )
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
    t.slots.get(&fd).map_or(EBADF, |s| s.flags(None))
}

#[no_mangle]
pub extern "C" fn fk_fd_set_flags(t: &Table, fd: i32, cloexec: i32) -> i32 {
    let Some(slot) = t.slots.get(&fd) else {
        return EBADF;
    };
    slot.flags(Some(cloexec != 0))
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

// Installs an already-pinned source description. Its descriptor may have
// closed or been reused since lookup, but the pinned description stays valid.
#[no_mangle]
pub extern "C" fn fk_fd_alloc_dup(
    t: &mut Table,
    min: i32,
    limit: u64,
    cloexec: i32,
    root: &mut i32,
) -> i32 {
    if min < 0 || min as u64 >= limit {
        return EINVAL;
    }
    fk_fd_alloc(t, min, limit, cloexec, root)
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
        if cloexec_only == 0 || slot.cloexec.load(Ordering::SeqCst) {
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
            *slot.cloexec.get_mut() = true;
        }
        return 0;
    }
    if cap < t.slots.len() {
        return EINVAL;
    }
    let mut n = 0;
    t.slots.retain(|&fd, slot| {
        if !range.contains(&fd) || cloexec_only != 0 && !*slot.cloexec.get_mut() {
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

#[no_mangle]
pub extern "C" fn fk_fd_dup3_policy(source: i32, target: i32, flags: u32) -> i32 {
    if flags & !0x80000 != 0 || source == target {
        EINVAL
    } else {
        0
    }
}
#[no_mangle]
pub extern "C" fn fk_fd_dup_target(source: i32, target: i32, has_limit: i32, limit: u64) -> i32 {
    if source != target && (target < 0 || (has_limit != 0 && target as u64 >= limit)) {
        EBADF
    } else {
        0
    }
}

// fcntl status and command policy; async inode notification stays in host.
#[no_mangle]
pub extern "C" fn fk_fd_fcntl_access(path: i32, cmd: u32) -> i32 {
    if path != 0 && !matches!(cmd, 0..=3 | 1030) {
        EBADF
    } else {
        0
    }
}
fn arm_flags(flags: u32) -> u32 {
    (flags & !0x3c000) | ((flags & 0xc000) << 2) | ((flags & 0x30000) >> 2)
}
#[no_mangle]
pub extern "C" fn fk_fd_status_get(flags: u32, arm: i32) -> u32 {
    let flags = flags & !0x80000;
    if arm != 0 {
        arm_flags(flags)
    } else {
        flags
    }
}
#[no_mangle]
pub extern "C" fn fk_fd_status_set(current: u32, value: u32, arm: i32) -> u32 {
    const SETTABLE: u32 = 0x400 | 0x800 | 0x2000;
    let value = if arm != 0 { arm_flags(value) } else { value };
    (current & !SETTABLE) | (value & SETTABLE)
}
// Bits: OFD, wide record, GETLK, blocking SETLKW.
#[no_mangle]
pub extern "C" fn fk_fd_lock_plan(command: u32, arm: i32) -> u32 {
    let ofd = matches!(command, 36..=38);
    let wide = arm != 0 || ofd || matches!(command, 12..=14);
    let get = matches!(command, 5 | 12 | 36);
    let blocking = matches!(command, 7 | 14 | 38);
    ofd as u32 | ((wide as u32) << 1) | ((get as u32) << 2) | ((blocking as u32) << 3)
}
#[no_mangle]
pub extern "C" fn fk_fd_owner_from_pid(pid: i32, kind: &mut i32, id: &mut i32) -> i32 {
    if pid == i32::MIN {
        return EINVAL;
    }
    *kind = if pid < 0 { 2 } else { 1 };
    *id = pid.abs();
    0
}
#[no_mangle]
pub extern "C" fn fk_fd_owner_to_pid(kind: i32, id: i32) -> i32 {
    if kind == 2 {
        id.wrapping_neg()
    } else {
        id
    }
}
#[no_mangle]
pub extern "C" fn fk_fd_signal_valid(sig: i32) -> i32 {
    if (0..=64).contains(&sig) {
        0
    } else {
        EINVAL
    }
}
#[no_mangle]
pub extern "C" fn fk_fd_owner_valid(kind: i32, id: i32) -> i32 {
    if !(0..=2).contains(&kind) || id < 0 {
        EINVAL
    } else {
        0
    }
}
#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn task_table_membership_bootstrap_replacement_and_checkpoint() {
        let mut p = TaskTables {
            entries: Vec::new(),
            lookup: BTreeMap::new(),
            free: Vec::new(),
            initial: true,
        };
        assert_eq!(fk_fd_tasks_choose(&p), -2);
        assert_eq!(fk_fd_tasks_insert(&mut p, 10, 100, 1), 0);
        assert_eq!(fk_fd_tasks_choose(&p), 0);
        // Task keys retain their high bits even when table pointers are 32-bit.
        let peer = (1u64 << 32) | 10;
        assert_eq!(fk_fd_tasks_insert(&mut p, peer, 100, 0), 1);
        let stale = [10, peer + (1 << 32)];
        assert_eq!(
            unsafe { fk_fd_tasks_checkpoint(&p, stale.as_ptr(), 2, 100, 2) },
            0
        );
        let tasks = [10, peer];
        assert_eq!(
            unsafe { fk_fd_tasks_checkpoint(&p, tasks.as_ptr(), 2, 100, 2) },
            1
        );
        assert_eq!(fk_fd_tasks_replace(&mut p, peer, 200), 1);
        assert_eq!(
            unsafe { fk_fd_tasks_checkpoint(&p, tasks.as_ptr(), 2, 100, 2) },
            0
        );
        assert_eq!(fk_fd_tasks_remove(&mut p, 10), 0);
        assert_eq!(fk_fd_tasks_first(&p), 1);
        assert_eq!(fk_fd_tasks_insert(&mut p, 30, 200, 0), 0);
        assert_eq!(fk_fd_tasks_first(&p), 0);
        assert_eq!(fk_fd_tasks_take_initial(&mut p), 0);
        let t = Table::default();
        assert_eq!(fk_fd_tasks_unshare(&t), 0);
        assert_eq!(fk_fd_tasks_inherit_shared(&t, 0), 0);
        assert_eq!(fk_fd_refs(&t), 1);
        assert_eq!(fk_fd_tasks_inherit_shared(&t, 1), 1);
        assert_eq!(fk_fd_tasks_unshare(&t), 1);
    }

    #[test]
    fn fcntl_policy_and_shared_table_lifetime() {
        let t = std::sync::Arc::new(Table::default());
        std::thread::scope(|scope| {
            for _ in 0..8 {
                let t = t.clone();
                scope.spawn(move || {
                    for _ in 0..1000 {
                        assert!(fk_fd_ref(&t, 1) > 1);
                        assert!(fk_fd_ref(&t, -1) >= 1);
                    }
                });
            }
        });
        assert_eq!(fk_fd_refs(&t), 1);
        assert_eq!(fk_fd_refs(&t.fork()), 1);
        assert_eq!(fk_fd_fcntl_access(1, 1030), 0);
        assert_eq!(fk_fd_fcntl_access(1, 4), EBADF);
        assert_eq!(fk_fd_status_set(3, 0x2c00, 0), 0x2c03);
        assert_eq!(fk_fd_status_get(0x80000 | 3, 0), 3);
        assert_eq!(fk_fd_signal_valid(65), EINVAL);
        assert_eq!(fk_fd_owner_valid(3, 1), EINVAL);
        let (mut kind, mut id) = (0, 0);
        assert_eq!(fk_fd_owner_from_pid(-42, &mut kind, &mut id), 0);
        assert_eq!((kind, id), (2, 42));
        assert_eq!(fk_fd_owner_to_pid(kind, id), -42);
        assert_eq!(fk_fd_owner_from_pid(i32::MIN, &mut kind, &mut id), EINVAL);
        assert_eq!(fk_fd_lock_plan(38, 0), 0b1011);
        assert_eq!(fk_fd_lock_plan(5, 0), 0b0100);
        assert_eq!(fk_fd_lock_plan(5, 1), 0b0110);
    }

    #[test]
    fn concurrent_flag_updates_share_one_slot_but_not_its_fork() {
        let mut parent = Table::default();
        assert_eq!(fk_fd_install(&mut parent, 7, 1, 0), 0);
        let child = parent.fork();
        // Only shared borrows cross the lane boundary. The host gate prevents
        // install, fork and removal during this scope.
        std::thread::scope(|scope| {
            let table = &parent;
            for lane in 0..4 {
                scope.spawn(move || {
                    for i in 0..1000 {
                        assert_eq!(fk_fd_set_flags(table, 7, (i + lane) & 1), 0);
                        assert!(matches!(fk_fd_flags(table, 7), 0 | 1));
                    }
                    assert_eq!(fk_fd_set_flags(table, 7, 0), 0);
                });
            }
        });
        assert_eq!(fk_fd_has_cloexec(&parent), 0);
        assert_eq!(fk_fd_flags(&child, 7), 1);
        assert_eq!(fk_fd_remove(&mut parent, 7), 0);
        assert_eq!(fk_fd_install(&mut parent, 7, 1, 0), 0);
        assert_eq!(fk_fd_flags(&parent, 7), 1);
    }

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
        assert_eq!(fk_fd_set_flags(&child, 0, 0), 0);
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
