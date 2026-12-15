//! One synchronous round under the owner's SharedFdTable gate. All base
//! references and read grants stay pinned until join, even if a lane closes
//! a published duplicate. Only the owner can release a driver reference.
use super::{Table, EBADF, EINVAL};
use crate::file::FileState;
use crate::io_queue::{IoQueue, LanePort};
use std::sync::Mutex;

const MAX_GRANTS: usize = 8;
const MAX_COPIES: usize = 64;
const MAX_LANES: usize = 4;

struct ReadGrant {
    port: LanePort,
    ino: i64,
    size: u64,
}

struct LaneRead {
    port: LanePort,
    id: i32,
    tid: i32,
    root: i32,
}

impl Drop for LaneRead {
    fn drop(&mut self) {
        // Only a successful take transfers retirement to the owner.
        if self.id > 0 {
            self.port.discard(self.id);
        }
    }
}

struct Grant {
    root: i32,
    pages: [u64; 4],
    bytes: u64,
    description: usize,
    close_ok: bool,
    io: Option<ReadGrant>,
}

struct CopySlot {
    fd: i32,
    source: i32,
    cloexec: bool,
}

#[derive(Default)]
struct Pending {
    // Sorted by fd. Both vectors are preallocated before entering worker code.
    copies: Vec<CopySlot>,
    removed: Vec<i32>,
    reads: [Option<LaneRead>; MAX_LANES],
}

impl Pending {
    fn submit(&mut self, grant: &Grant, tid: i32, offset: u64) {
        let Some(io) = &grant.io else { return };
        if tid <= 0
            || io.size.saturating_sub(offset) < 4096
            || self.reads.iter().flatten().any(|r| r.tid == tid)
        {
            return;
        }
        let Some(slot) = self.reads.iter_mut().find(|slot| slot.is_none()) else {
            return;
        };
        if let Some(id) = io.port.submit(io.ino, offset as i64) {
            *slot = Some(LaneRead {
                port: io.port.clone(),
                id,
                tid,
                root: grant.root,
            });
        }
    }

    fn index(&self, fd: i32) -> Result<usize, usize> {
        self.copies.binary_search_by_key(&fd, |slot| slot.fd)
    }

    // A copy keeps its grant even if its source was subsequently closed.
    fn source(&self, t: &Table, fd: i32) -> Option<i32> {
        if t.slots.contains_key(&fd) && !self.removed.contains(&fd) {
            return Some(fd);
        }
        Some(self.copies[self.index(fd).ok()?].source)
    }
}

#[derive(Default)]
pub(super) struct Overlay {
    grants: Vec<Grant>,
    pending: Mutex<Pending>,
}

impl Overlay {
    fn grant(&self, root: i32) -> Option<&Grant> {
        self.grants.iter().find(|g| g.root == root)
    }
}

/// A zero page cannot supply read data. close_ok attests that the managed
/// sibling still refers to the same description as this root.
#[no_mangle]
pub extern "C" fn fk_fd_browser_grant(
    t: &mut Table,
    root: i32,
    page0: u64,
    page1: u64,
    page2: u64,
    page3: u64,
    bytes: u64,
    close_ok: i32,
) {
    if root < 0 {
        return;
    }
    let grant = Grant {
        root,
        pages: [page0, page1, page2, page3],
        bytes,
        description: 0,
        close_ok: close_ok != 0,
        io: None,
    };
    let grants = &mut t.browser.grants;
    if let Some(existing) = grants.iter_mut().find(|g| g.root == root) {
        *existing = grant;
    } else if grants.len() < MAX_GRANTS {
        if grants.is_empty() {
            let pending = t.browser.pending.get_mut().unwrap();
            pending.copies.reserve_exact(MAX_COPIES);
            pending.removed.reserve_exact(MAX_GRANTS);
        }
        grants.push(grant);
    }
}

/// Attach the open description only to an existing readable grant. The
/// owner retains its SafeHandle in the root array through the entire round.
#[no_mangle]
pub extern "C" fn fk_fd_browser_description(t: &mut Table, root: i32, description: &FileState) {
    if let Some(grant) = t
        .browser
        .grants
        .iter_mut()
        .find(|g| g.root == root && g.pages != [0; 4])
    {
        grant.description = std::ptr::from_ref(description) as usize;
    }
}

/// Only lend the independent submission port. The worker never borrows
/// the volume queue itself or reads from an owner buffer.
#[no_mangle]
pub extern "C" fn fk_fd_browser_io(t: &mut Table, root: i32, queue: &IoQueue, ino: i64, size: u64) {
    if let Some(grant) = t
        .browser
        .grants
        .iter_mut()
        .find(|g| g.root == root && g.pages == [0; 4])
    {
        grant.io = Some(ReadGrant {
            port: queue.lane_port(),
            ino,
            size,
        });
    }
}

/// Join before publishing descriptor changes. The owner must capture the
/// original root's description and queue before finish can reuse that root.
#[no_mangle]
pub extern "C" fn fk_fd_browser_take_io(t: &mut Table, tid: i32, root: &mut i32) -> i32 {
    let pending = t.browser.pending.get_mut().unwrap();
    *root = -1;
    for slot in &mut pending.reads {
        if slot.as_ref().is_some_and(|r| r.tid == tid) {
            let mut read = slot.take().unwrap();
            *root = read.root;
            return std::mem::take(&mut read.id);
        }
    }
    0
}

impl Table {
    // An anchor cannot itself be closed in this round. C# proves identity,
    // Rust checks membership and prevents chains or cycles of close grants.
    fn browser_anchor(&self, fd: i32) -> Option<i32> {
        let slot = self.slots.get(&fd)?;
        let anchor = slot.duplicate_of?;
        if self.browser.grant(slot.root)?.close_ok
            && self.slots.get(&anchor)?.duplicate_of.is_none()
        {
            Some(anchor)
        } else {
            None
        }
    }

    // Resolve once under the same lock as dup/close. A memfd grant stays
    // pinned until join. For a deferred read, submit against this exact
    // root and return the next-round fd hint, even for a surviving alias.
    pub(crate) fn browser_read(
        &self,
        fd: i32,
        request: Option<(i32, u64)>,
    ) -> Result<([u64; 4], u64, usize), i32> {
        let mut pending = self.browser.pending.lock().unwrap();
        let source = pending.source(self, fd).ok_or(-1)?;
        if let Some(grant) = self.browser.grant(self.slots[&source].root) {
            if grant.pages != [0; 4] {
                return Ok((grant.pages, grant.bytes, grant.description));
            }
            if let Some((tid, offset)) = request {
                pending.submit(grant, tid, offset);
            }
        }
        Err(if pending.removed.contains(&source) {
            self.browser_anchor(source).unwrap_or(-1)
        } else {
            source
        })
    }

    pub(crate) fn browser_flags(&self, fd: i32, set: Option<bool>) -> i32 {
        // Slots with no close grant cannot be shadowed by a new copy.
        let base = self.slots.get(&fd);
        if let Some(slot) = base {
            if slot.duplicate_of.is_none()
                || !self.browser.grant(slot.root).is_some_and(|g| g.close_ok)
            {
                return slot.flags(set);
            }
        }
        let mut pending = self.browser.pending.lock().unwrap();
        if let Some(slot) = base {
            if !pending.removed.contains(&fd) {
                return slot.flags(set);
            }
        }
        let Ok(i) = pending.index(fd) else {
            return EBADF;
        };
        if let Some(flag) = set {
            pending.copies[i].cloexec = flag;
            0
        } else {
            i32::from(pending.copies[i].cloexec)
        }
    }

    pub(crate) fn browser_dup(
        &self,
        fd: i32,
        min: i32,
        limit: u64,
        cloexec: bool,
        hint: &mut i32,
    ) -> Option<i32> {
        let mut pending = self.browser.pending.lock().unwrap();
        let Some(source) = pending.source(self, fd) else {
            return Some(EBADF);
        };
        if min < 0 || min as u64 >= limit {
            return Some(EINVAL);
        }
        if self.browser.grant(self.slots[&source].root).is_none() {
            *hint = source;
            return None;
        }
        if pending.copies.len() >= MAX_COPIES {
            return None;
        }

        let mut target = self.candidate(min, limit, |n| pending.index(n).is_ok());
        // The immutable base still occupies these numbers. They are free
        // even below prefix or at EMFILE, unless another copy reused them.
        for &n in &pending.removed {
            if n >= min
                && (n as u64) < limit
                && (target < 0 || n < target)
                && pending.index(n).is_err()
            {
                target = n;
            }
        }
        if target >= 0 {
            let i = pending.index(target).unwrap_err();
            pending.copies.insert(
                i,
                CopySlot {
                    fd: target,
                    source,
                    cloexec,
                },
            );
        }
        Some(target)
    }

    pub(crate) fn browser_close(&self, fd: i32) -> Option<bool> {
        let mut pending = self.browser.pending.lock().unwrap();
        if let Ok(i) = pending.index(fd) {
            pending.copies.remove(i);
            return Some(false);
        }
        self.browser_anchor(fd)?;
        if pending.removed.contains(&fd) || self.reserved.contains(&fd) {
            return None;
        }
        pending.removed.push(fd);
        Some(true)
    }
}

#[repr(C)]
pub struct BrowserBinding {
    source_root: i32,
    target_root: i32,
    fd: i32,
}

/// Retire old bindings, then publish copies from stable anchors. A capacity
/// failure leaves all bindings, grants and tombstones intact for retry.
///
/// # Safety
/// A non-null out must have room for capacity bindings and not overlap t.
#[no_mangle]
pub unsafe extern "C" fn fk_fd_browser_finish(
    t: &mut Table,
    out: *mut BrowserBinding,
    capacity: i32,
) -> i32 {
    let pending = t.browser.pending.get_mut().unwrap();
    let copies = pending.copies.len();
    let count = (copies + pending.removed.len()) as i32;
    // Requests not claimed at join (e.g. interrupted rounds) never reach
    // the transport. Drop their tickets even if finish needs a binding retry.
    pending.reads = Default::default();
    if count > capacity || (count > 0 && out.is_null()) {
        return EINVAL;
    }
    let mut pending = std::mem::take(pending);
    // Resolve the original descriptions before any slot or root can be
    // reused. Every removable source has a verified, non-removable anchor.
    for slot in &mut pending.copies {
        slot.source = t.browser_anchor(slot.source).unwrap_or(slot.source);
    }
    let removed = pending.removed.len();
    for (i, fd) in pending.removed.drain(..).enumerate() {
        let target_root = t.remove(fd);
        // SAFETY: capacity covers all removals followed by all copies.
        unsafe {
            out.add(i).write(BrowserBinding {
                source_root: -1,
                target_root,
                fd,
            })
        };
    }
    for (i, slot) in pending.copies.drain(..).enumerate() {
        let source_root = t.slots[&slot.source].root;
        let target_root = t.put(slot.fd, slot.cloexec, Some(slot.source));
        // SAFETY: removed + i is still below count.
        unsafe {
            out.add(removed + i).write(BrowserBinding {
                source_root,
                target_root,
                fd: slot.fd,
            })
        };
    }
    *t.browser.pending.get_mut().unwrap() = pending;
    t.browser.grants.clear();
    count
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fd::{
        fk_fd_flags, fk_fd_install, fk_fd_lookup, fk_fd_reserve, fk_fd_sibling, EMFILE,
    };
    use crate::io_queue::fk_io_adopt;
    use std::ptr::null_mut;

    #[test]
    fn grants_are_round_local_and_follow_the_original_description_after_reuse() {
        let mut t = Table::default();
        let a = fk_fd_install(&mut t, 90, 1, 0);
        let b = fk_fd_install(&mut t, 70, 0, 0);
        fk_fd_browser_grant(&mut t, a, 0x1000, 0, 0, 0, 123, 0);
        fk_fd_browser_grant(&mut t, b, 0, 0, 0, 0, 0, 0);
        assert_eq!(t.browser_dup(90, 0, 100, false, &mut -1), Some(0));
        assert_eq!(t.browser_dup(0, 0, 100, true, &mut -1), Some(1));
        assert_eq!(t.browser_close(0), Some(false));
        assert_eq!(t.browser_close(0), None);
        assert_eq!(t.browser_close(90), None);
        assert_eq!(t.browser_dup(70, 0, 100, false, &mut -1), Some(0));
        assert_eq!(t.browser_read(1, None), Ok(([0x1000, 0, 0, 0], 123, 0)));
        assert_eq!(t.browser_read(0, None), Err(70));
        assert_eq!(t.browser_read(70, None), Err(70));
        assert_eq!(t.browser_flags(1, None), 1);
        assert_eq!(t.browser_flags(0, Some(true)), 0);
        assert_eq!(t.browser_flags(70, None), 0);
        assert_eq!(fk_fd_lookup(&t, 0), EBADF);

        let mut bindings = [const {
            BrowserBinding {
                source_root: -1,
                target_root: -1,
                fd: -1,
            }
        }; 2];
        let out = bindings.as_mut_ptr();
        assert_eq!(unsafe { fk_fd_browser_finish(&mut t, out, 1) }, EINVAL);
        assert_eq!(
            unsafe { fk_fd_browser_finish(&mut t, null_mut(), 2) },
            EINVAL
        );
        assert_eq!(bindings[0].target_root, -1);
        assert_eq!(fk_fd_lookup(&t, 0), EBADF);
        assert_eq!(t.browser_read(1, None), Ok(([0x1000, 0, 0, 0], 123, 0)));
        assert_eq!(unsafe { fk_fd_browser_finish(&mut t, out, 2) }, 2);
        for (fd, src) in [(0, b), (1, a)] {
            assert_eq!(bindings[fd as usize].source_root, src);
            assert_eq!(bindings[fd as usize].target_root, fk_fd_lookup(&t, fd));
            assert_eq!(fk_fd_sibling(&t, fd), src);
            assert_eq!(fk_fd_flags(&t, fd), 1);
            assert_eq!(t.browser_read(fd, None), Err(fd));
            assert_eq!(t.browser_close(fd), None);
        }
        assert_eq!(t.browser_read(90, None), Err(90));
        assert_eq!(unsafe { fk_fd_browser_finish(&mut t, null_mut(), 0) }, 0);
    }

    #[test]
    fn duplicate_limits_and_reservations_match_the_owner_path() {
        let mut t = Table::default();
        let root = fk_fd_install(&mut t, 1, 0, 0);
        assert_eq!(fk_fd_reserve(&mut t, 10), 0);
        fk_fd_browser_grant(&mut t, root, 0, 0, 0, 0, 0, 0);
        let dup = |fd, min, limit| t.browser_dup(fd, min, limit, false, &mut -1);
        assert_eq!(dup(0, -1, 1), Some(EBADF));
        assert_eq!(dup(1, -1, 1), Some(EINVAL));
        assert_eq!(dup(1, 3, 3), Some(EINVAL));
        assert_eq!(dup(1, 0, 2), Some(EMFILE));
        assert_eq!(dup(1, 3, 4), Some(3));
        assert_eq!(dup(3, 0, 4), Some(2));
        assert_eq!(dup(1, 0, 4), Some(EMFILE));
        assert_eq!(dup(1, i32::MAX, u64::MAX), Some(i32::MAX));
        assert_eq!(dup(1, i32::MAX, u64::MAX), Some(EMFILE));
    }

    #[test]
    fn ninth_grant_is_ignored_and_empty_join_expires_all_grants() {
        let mut t = Table::default();
        for fd in 0..9 {
            let root = fk_fd_install(&mut t, fd, 0, 0);
            fk_fd_browser_grant(&mut t, root, 0x1000, 0, 0, 0, 7, 0);
        }
        fk_fd_browser_grant(&mut t, 7, 0x4000, 0, 0, 0, 8, 0);
        assert_eq!(t.browser_read(7, None), Ok(([0x4000, 0, 0, 0], 8, 0)));
        assert_eq!(t.browser_read(8, None), Err(8));
        let mut hint = -1;
        assert_eq!(t.browser_dup(8, 0, 10, false, &mut hint), None);
        assert_eq!(hint, 8);
        assert_eq!(unsafe { fk_fd_browser_finish(&mut t, null_mut(), 0) }, 0);
        assert_eq!(t.browser_read(7, None), Err(7));
    }

    #[test]
    fn concurrent_lanes_share_one_bounded_pool_and_reuse_closed_slots() {
        let mut t = Table::default();
        let root = fk_fd_install(&mut t, 100, 0, 0);
        fk_fd_browser_grant(&mut t, root, 0, 0, 0, 0, 0, 0);
        let dup = || t.browser_dup(100, 0, 200, false, &mut -1);
        let mut descriptors = std::thread::scope(|s| {
            let workers: Vec<_> = (0..8)
                .map(|_| s.spawn(|| (0..8).map(|_| dup().unwrap()).collect::<Vec<_>>()))
                .collect();
            workers
                .into_iter()
                .flat_map(|w| w.join().unwrap())
                .collect::<Vec<_>>()
        });
        descriptors.sort_unstable();
        assert_eq!(descriptors, (0..64).collect::<Vec<_>>());
        assert_eq!(dup(), None);
        assert_eq!(t.browser_close(32), Some(false));
        assert_eq!(dup(), Some(32));
        assert_eq!(dup(), None);
        assert_eq!(t.slots.len(), 1);
    }

    const EMPTY: BrowserBinding = BrowserBinding {
        source_root: -1,
        target_root: -1,
        fd: -1,
    };

    #[test]
    fn lane_reads_retain_the_original_queue_across_close_and_root_reuse() {
        let mut t = Table::default();
        let mut original = IoQueue::default();
        let mut replacement = IoQueue::default();
        fk_fd_install(&mut t, 0, 0, 0);
        let new = fk_fd_install(&mut t, 1, 0, 0);
        let old = t.put(2, false, Some(0));
        fk_fd_browser_grant(&mut t, old, 0, 0, 0, 0, 0, 1);
        fk_fd_browser_grant(&mut t, new, 0, 0, 0, 0, 0, 0);
        fk_fd_browser_io(&mut t, old, &original, 7, 8192);
        fk_fd_browser_io(&mut t, new, &replacement, 7, 8192);
        assert_eq!(t.browser_dup(2, 3, 4, false, &mut -1), Some(3));
        assert_eq!(t.browser_close(2), Some(true));
        assert_eq!(t.browser_read(2, Some((10, 0))), Err(-1));
        assert_eq!(t.browser_read(3, Some((10, 4096))), Err(0));
        assert_eq!(t.browser_dup(1, 2, 3, false, &mut -1), Some(2));
        assert_eq!(t.browser_read(2, Some((11, 0))), Err(1));

        // Ticket numbers and inode numbers may coincide across volumes.
        let mut root = -1;
        let a = fk_fd_browser_take_io(&mut t, 10, &mut root);
        assert!(a > 0);
        assert_eq!(root, old);
        let b = fk_fd_browser_take_io(&mut t, 11, &mut root);
        assert!(b > 0);
        assert_eq!(root, new);
        let mut out = [const { EMPTY }; 3];
        assert_eq!(
            unsafe { fk_fd_browser_finish(&mut t, out.as_mut_ptr(), 3) },
            3
        );
        assert_eq!(fk_fd_lookup(&t, 2), old);
        assert_eq!(fk_io_adopt(&mut original, a, 7, 4096, 4096), a);
        assert_eq!(fk_io_adopt(&mut replacement, b, 7, 0, 4096), b);
    }

    #[test]
    fn four_concurrent_lanes_submit_once_per_tid_and_unclaimed_reads_expire_at_join() {
        let mut t = Table::default();
        let mut q = IoQueue::default();
        let root = fk_fd_install(&mut t, 3, 0, 0);
        fk_fd_browser_grant(&mut t, root, 0, 0, 0, 0, 0, 0);
        fk_fd_browser_io(&mut t, root, &q, 5, 16384);
        let table = &t;
        let start = std::sync::Barrier::new(4);
        std::thread::scope(|s| {
            for tid in 1..=4 {
                let start = &start;
                s.spawn(move || {
                    start.wait();
                    let request = Some((tid, (tid as u64 - 1) * 4096));
                    assert_eq!(table.browser_read(3, request), Err(3));
                    assert_eq!(table.browser_read(3, request), Err(3));
                });
            }
        });
        assert_eq!(t.browser_read(3, Some((5, 0))), Err(3));
        assert_eq!(fk_fd_browser_take_io(&mut t, 5, &mut -1), 0);
        for tid in 1..=3 {
            let id = fk_fd_browser_take_io(&mut t, tid, &mut -1);
            assert!(id > 0);
            assert_eq!(
                fk_io_adopt(&mut q, id, 5, i64::from(tid - 1) * 4096, 4096),
                id
            );
            assert_eq!(fk_fd_browser_take_io(&mut t, tid, &mut -1), 0);
        }
        assert_eq!(unsafe { fk_fd_browser_finish(&mut t, null_mut(), 0) }, 0);
        assert_eq!(fk_fd_browser_take_io(&mut t, 4, &mut -1), 0);
        // All four ingress slots are available, including the discarded one.
        let port = q.lane_port();
        for _ in 0..4 {
            port.submit(5, 0).unwrap();
        }
    }

    #[test]
    fn published_close_is_immediate_but_the_driver_is_retained_until_join() {
        let mut t = Table::default();
        let anchor = fk_fd_install(&mut t, 7, 0, 0);
        let root = t.put(4, false, Some(7));
        fk_fd_browser_grant(&mut t, root, 1, 2, 3, 4, 1 << 33, 1);
        let read = Ok(([1, 2, 3, 4], 1 << 33, 0));
        assert_eq!(t.browser_read(4, None), read);
        assert_eq!(t.browser_dup(4, 10, 100, true, &mut -1), Some(10));
        assert_eq!(t.browser_close(4), Some(true));
        assert_eq!(t.browser_close(4), None);
        assert_eq!(t.browser_read(4, None), Err(-1));
        assert_eq!(t.browser_flags(4, None), EBADF);
        assert_eq!(t.browser_flags(4, Some(true)), EBADF);
        assert_eq!(t.browser_dup(4, 0, 100, false, &mut -1), Some(EBADF));
        assert_eq!(fk_fd_flags(&t, 4), 0);
        assert_eq!(fk_fd_lookup(&t, 4), root);

        // Surviving copies keep their read grant and point hints at a live fd.
        assert_eq!(t.browser_read(10, None), read);
        assert_eq!(t.browser_dup(10, 4, 5, true, &mut -1), Some(4));
        assert_eq!(t.browser_flags(4, None), 1);
        assert_eq!(t.browser_read(4, None), read);
        assert_eq!(t.browser_dup(10, 4, 5, false, &mut -1), Some(EMFILE));
        assert_eq!(t.browser_close(4), Some(false));
        assert_eq!(t.browser_dup(10, 4, 100, false, &mut -1), Some(4));
        assert_eq!(t.browser_close(4), Some(false));
        assert_eq!(t.browser_dup(10, 0, 100, false, &mut -1), Some(0));
        assert_eq!(t.browser_dup(10, 5, 100, false, &mut -1), Some(5));
        assert_eq!(t.browser_close(5), Some(false));

        let mut bindings = [const { EMPTY }; 3];
        let out = bindings.as_mut_ptr();
        assert_eq!(unsafe { fk_fd_browser_finish(&mut t, out, 2) }, EINVAL);
        assert_eq!(fk_fd_lookup(&t, 4), root);
        assert_eq!(fk_fd_lookup(&t, 0), EBADF);
        assert_eq!(unsafe { fk_fd_browser_finish(&mut t, out, 3) }, 3);
        for (i, fd) in [0, 10].into_iter().enumerate() {
            let i = i + 1;
            assert_eq!((bindings[i].fd, bindings[i].source_root), (fd, anchor));
            assert_eq!(bindings[i].target_root, fk_fd_lookup(&t, fd));
            assert_eq!(fk_fd_sibling(&t, fd), anchor);
        }
        let deleted = &bindings[0];
        assert_eq!(
            (deleted.fd, deleted.source_root, deleted.target_root),
            (4, -1, root)
        );
        assert_eq!(fk_fd_lookup(&t, 4), EBADF);
        assert_eq!(fk_fd_flags(&t, 10), 1);
        // The deleted number and driver slot can now be reused by the owner.
        assert_eq!(t.find(4, 5), 4);
        assert_eq!(fk_fd_lookup(&t, 0), root);
        assert_ne!(fk_fd_install(&mut t, 4, 0, 0), root);
        assert_eq!(t.browser_close(4), None);
    }

    #[test]
    fn reused_number_and_root_publish_the_new_file_without_redirecting_old_copies() {
        let mut t = Table::default();
        let old = fk_fd_install(&mut t, 0, 0, 0);
        let new = fk_fd_install(&mut t, 1, 0, 0);
        let retired = t.put(2, true, Some(0));
        let old_file = unsafe { Box::from_raw(crate::file::fk_file_new()) };
        let new_file = unsafe { Box::from_raw(crate::file::fk_file_new()) };
        fk_fd_browser_grant(&mut t, retired, 100, 0, 0, 0, 1, 1);
        fk_fd_browser_grant(&mut t, new, 200, 0, 0, 0, 2, 0);
        fk_fd_browser_description(&mut t, retired, &old_file);
        fk_fd_browser_description(&mut t, new, &new_file);
        assert_eq!(t.browser_dup(2, 3, 4, false, &mut -1), Some(3));
        assert_eq!(t.browser_close(2), Some(true));
        assert_eq!(t.browser_dup(1, 0, 3, false, &mut -1), Some(2));
        assert_eq!(t.browser_flags(2, None), 0);
        assert_eq!(t.browser_flags(2, Some(true)), 0);
        assert_eq!(
            t.browser_read(2, None),
            Ok(([200, 0, 0, 0], 2, std::ptr::from_ref(&*new_file) as usize))
        );
        assert_eq!(
            t.browser_read(3, None),
            Ok(([100, 0, 0, 0], 1, std::ptr::from_ref(&*old_file) as usize))
        );
        let mut out = [const { EMPTY }; 3];
        assert_eq!(
            unsafe { fk_fd_browser_finish(&mut t, out.as_mut_ptr(), 3) },
            3
        );
        assert_eq!((out[0].source_root, out[0].target_root), (-1, retired));
        assert_eq!((out[1].source_root, out[1].target_root), (new, retired));
        assert_eq!(out[2].source_root, old);
        assert_eq!(fk_fd_sibling(&t, 3), old);
        assert_eq!(fk_fd_sibling(&t, 2), new);
        assert_eq!(fk_fd_flags(&t, 2), 1);
    }

    #[test]
    fn close_requires_the_managed_identity_check_and_a_live_non_copy_anchor() {
        let mut t = Table::default();
        let a = fk_fd_install(&mut t, 8, 0, 0);
        let b = t.put(9, false, Some(8));
        let c = t.put(10, false, Some(9));
        let d = t.put(11, false, Some(12));
        for root in [a, c, d] {
            fk_fd_browser_grant(&mut t, root, 0, 0, 0, 0, 0, 1);
        }
        fk_fd_browser_grant(&mut t, b, 0, 0, 0, 0, 0, 0);
        for fd in [8, 9, 10, 11] {
            assert_eq!(t.browser_close(fd), None);
        }
        assert_eq!(unsafe { fk_fd_browser_finish(&mut t, null_mut(), 0) }, 0);
    }

    #[test]
    fn concurrent_closes_claim_each_copy_once_before_publishing_64_survivors() {
        let mut t = Table::default();
        fk_fd_install(&mut t, 100, 0, 0);
        for fd in 0..8 {
            let root = t.put(fd, false, Some(100));
            fk_fd_browser_grant(&mut t, root, 0, 0, 0, 0, 0, 1);
            for _ in 0..8 {
                assert!(t.browser_dup(fd, 8, 100, false, &mut -1).unwrap() >= 8);
            }
        }

        let shared = &t;
        let barrier = std::sync::Barrier::new(8);
        let claimed = std::thread::scope(|s| {
            let workers: Vec<_> = (0..8)
                .map(|_| {
                    s.spawn(|| {
                        barrier.wait();
                        (0..8)
                            .filter(|&fd| shared.browser_close(fd) == Some(true))
                            .count()
                    })
                })
                .collect();
            workers
                .into_iter()
                .map(|w| w.join().unwrap())
                .sum::<usize>()
        });
        assert_eq!(claimed, 8);
        let mut bindings = [const { EMPTY }; 72];
        assert_eq!(
            unsafe { fk_fd_browser_finish(&mut t, bindings.as_mut_ptr(), 72) },
            72
        );
        for b in &bindings[8..] {
            assert!((8..72).contains(&b.fd));
            assert_eq!(b.source_root, 0);
            assert_eq!(b.target_root, fk_fd_lookup(&t, b.fd));
            assert_eq!(fk_fd_sibling(&t, b.fd), 0);
        }
        for b in &bindings[..8] {
            assert_eq!(b.source_root, -1);
            assert_eq!(b.target_root, b.fd + 1);
            assert_eq!(fk_fd_lookup(&t, b.fd), EBADF);
        }
        assert_eq!(t.slots.len(), 65);
    }
}
