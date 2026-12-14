//! One synchronous round under the owner's SharedFdTable gate. A grant pins
//! the original driver reference. Even a chain of dup/close calls points at
//! that stable base descriptor, so closing a temporary copy needs no callback.
use super::{fk_fd_flags, fk_fd_set_flags, Table, EBADF, EINVAL};
use std::sync::Mutex;

const MAX_GRANTS: usize = 8;
const MAX_COPIES: usize = 64;

struct Grant {
    root: i32,
    page: u64,
    bytes: u32,
}

struct CopySlot {
    fd: i32,
    source: i32,
    cloexec: bool,
}

#[derive(Default)]
pub(super) struct Overlay {
    grants: Vec<Grant>,
    // Sorted by fd. Preallocated by the owner before entering worker code.
    copies: Mutex<Vec<CopySlot>>,
}

fn index(copies: &[CopySlot], fd: i32) -> Result<usize, usize> {
    copies.binary_search_by_key(&fd, |slot| slot.fd)
}

/// Pass zero for page and bytes to grant duplication alone. A nonzero
/// page is consumed only by fk_browser_svc under its read-grant contract.
#[no_mangle]
pub extern "C" fn fk_fd_browser_grant(t: &mut Table, root: i32, page: u64, bytes: u32) {
    if root < 0 {
        return;
    }
    let grant = Grant { root, page, bytes };
    let grants = &mut t.browser.grants;
    if let Some(existing) = grants.iter_mut().find(|g| g.root == root) {
        *existing = grant;
    } else if grants.len() < MAX_GRANTS {
        if grants.is_empty() {
            t.browser
                .copies
                .get_mut()
                .unwrap()
                .reserve_exact(MAX_COPIES);
        }
        grants.push(grant);
    }
}

impl Table {
    pub(crate) fn browser_source(&self, fd: i32) -> Option<i32> {
        if self.slots.contains_key(&fd) {
            return Some(fd);
        }
        let copies = self.browser.copies.lock().unwrap();
        Some(copies[index(&copies, fd).ok()?].source)
    }

    pub(crate) fn browser_read(&self, fd: i32) -> Option<(u64, u32)> {
        let source = self.browser_source(fd)?;
        let root = self.slots[&source].root;
        let grant = self.browser.grants.iter().find(|g| g.root == root)?;
        (grant.page != 0).then_some((grant.page, grant.bytes))
    }

    pub(crate) fn browser_flags(&self, fd: i32, set: Option<bool>) -> i32 {
        let result = match set {
            None => fk_fd_flags(self, fd),
            Some(flag) => fk_fd_set_flags(self, fd, i32::from(flag)),
        };
        if result != EBADF || self.browser.grants.is_empty() {
            return result;
        }
        let mut copies = self.browser.copies.lock().unwrap();
        let Ok(i) = index(&copies, fd) else {
            return EBADF;
        };
        if let Some(flag) = set {
            copies[i].cloexec = flag;
            0
        } else {
            i32::from(copies[i].cloexec)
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
        // Source resolution and allocation must be atomic with respect to
        // close and reuse of a copy by another lane.
        let mut copies = self.browser.copies.lock().unwrap();
        let source = if self.slots.contains_key(&fd) {
            fd
        } else if let Ok(i) = index(&copies, fd) {
            copies[i].source
        } else {
            return Some(EBADF);
        };
        if min < 0 || min as u64 >= limit {
            return Some(EINVAL);
        }
        let root = self.slots[&source].root;
        if !self.browser.grants.iter().any(|grant| grant.root == root) {
            *hint = source;
            return None;
        }
        if copies.len() >= MAX_COPIES {
            return None;
        }

        let target = self.candidate(min, limit, |n| index(&copies, n).is_ok());
        if target >= 0 {
            let i = index(&copies, target).unwrap_err();
            copies.insert(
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

    pub(crate) fn browser_close(&self, fd: i32) -> Option<i32> {
        let mut copies = self.browser.copies.lock().unwrap();
        let i = index(&copies, fd).ok()?;
        copies.remove(i);
        Some(0)
    }
}

#[repr(C)]
pub struct BrowserBinding {
    source_root: i32,
    target_root: i32,
}

/// Materialize surviving descriptors only after all lanes have joined.
/// A capacity failure leaves the overlay intact for retry.
///
/// # Safety
/// A non-null out must have room for capacity bindings and not overlap t.
#[no_mangle]
pub unsafe extern "C" fn fk_fd_browser_finish(
    t: &mut Table,
    out: *mut BrowserBinding,
    capacity: i32,
) -> i32 {
    let pending = t.browser.copies.get_mut().unwrap();
    let count = pending.len() as i32;
    if count > capacity || (count > 0 && out.is_null()) {
        return EINVAL;
    }
    let mut copies = std::mem::take(pending);
    for (i, slot) in copies.drain(..).enumerate() {
        let source_root = t.slots[&slot.source].root;
        let target_root = t.put(slot.fd, slot.cloexec, Some(slot.source));
        // SAFETY: the capacity check covers the entire pending list.
        unsafe {
            out.add(i).write(BrowserBinding {
                source_root,
                target_root,
            })
        };
    }
    *t.browser.copies.get_mut().unwrap() = copies;
    t.browser.grants.clear();
    count
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fd::{fk_fd_install, fk_fd_lookup, fk_fd_reserve, fk_fd_sibling, EMFILE};
    use std::ptr::null_mut;

    #[test]
    fn grants_are_round_local_and_follow_the_original_description_after_reuse() {
        let mut t = Table::default();
        let a = fk_fd_install(&mut t, 90, 1, 0);
        let b = fk_fd_install(&mut t, 70, 0, 0);
        fk_fd_browser_grant(&mut t, a, 0x1000, 123);
        fk_fd_browser_grant(&mut t, b, 0, 0);
        assert_eq!(t.browser_dup(90, 0, 100, false, &mut -1), Some(0));
        assert_eq!(t.browser_dup(0, 0, 100, true, &mut -1), Some(1));
        assert_eq!(t.browser_close(0), Some(0));
        assert_eq!(t.browser_close(0), None);
        assert_eq!(t.browser_close(90), None);
        assert_eq!(t.browser_dup(70, 0, 100, false, &mut -1), Some(0));
        assert_eq!(t.browser_source(1), Some(90));
        assert_eq!(t.browser_read(1), Some((0x1000, 123)));
        assert_eq!(t.browser_source(0), Some(70));
        assert_eq!(t.browser_read(0), None);
        assert_eq!(t.browser_read(70), None);
        assert_eq!(t.browser_flags(1, None), 1);
        assert_eq!(t.browser_flags(0, Some(true)), 0);
        assert_eq!(t.browser_flags(70, None), 0);
        assert_eq!(fk_fd_lookup(&t, 0), EBADF);

        let mut bindings = [const {
            BrowserBinding {
                source_root: -1,
                target_root: -1,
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
        assert_eq!(t.browser_read(1), Some((0x1000, 123)));
        assert_eq!(unsafe { fk_fd_browser_finish(&mut t, out, 2) }, 2);
        for (fd, src) in [(0, b), (1, a)] {
            assert_eq!(bindings[fd as usize].source_root, src);
            assert_eq!(bindings[fd as usize].target_root, fk_fd_lookup(&t, fd));
            assert_eq!(fk_fd_sibling(&t, fd), src);
            assert_eq!(fk_fd_flags(&t, fd), 1);
            assert_eq!(t.browser_read(fd), None);
            assert_eq!(t.browser_close(fd), None);
        }
        assert_eq!(t.browser_read(90), None);
        assert_eq!(unsafe { fk_fd_browser_finish(&mut t, null_mut(), 0) }, 0);
    }

    #[test]
    fn duplicate_limits_and_reservations_match_the_owner_path() {
        let mut t = Table::default();
        let root = fk_fd_install(&mut t, 1, 0, 0);
        assert_eq!(fk_fd_reserve(&mut t, 10), 0);
        fk_fd_browser_grant(&mut t, root, 0, 0);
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
            fk_fd_browser_grant(&mut t, root, 0x1000, 7);
        }
        fk_fd_browser_grant(&mut t, 7, 0x4000, 8);
        assert_eq!(t.browser_read(7), Some((0x4000, 8)));
        assert_eq!(t.browser_read(8), None);
        let mut hint = -1;
        assert_eq!(t.browser_dup(8, 0, 10, false, &mut hint), None);
        assert_eq!(hint, 8);
        assert_eq!(unsafe { fk_fd_browser_finish(&mut t, null_mut(), 0) }, 0);
        assert_eq!(t.browser_read(7), None);
    }

    #[test]
    fn concurrent_lanes_share_one_bounded_pool_and_reuse_closed_slots() {
        let mut t = Table::default();
        let root = fk_fd_install(&mut t, 100, 0, 0);
        fk_fd_browser_grant(&mut t, root, 0, 0);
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
        assert_eq!(t.browser_close(32), Some(0));
        assert_eq!(dup(), Some(32));
        assert_eq!(dup(), None);
        assert_eq!(t.slots.len(), 1);
    }
}
