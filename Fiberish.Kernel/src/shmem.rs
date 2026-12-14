//! tmpfs and memfd share one length, seal set and sparse mapping per inode.
//! The caller holds the inode lock across page acquisition and publication.
//! No guest or mapped pointer survives an ABI call.
use std::sync::{Arc, Mutex};

const EPERM: i32 = -1;
const EBUSY: i32 = -16;
const EINVAL: i32 = -22;
const EFBIG: i32 = -27;
const ENOSPC: i32 = -28;
const PAGE: i64 = 4096;
// The exclusive page end must fit the mapping's u32 range API.
const MAX_SIZE: i64 = u32::MAX as i64 * PAGE;
const SEAL: u32 = 1;
const SHRINK: u32 = 2;
const GROW: u32 = 4;
const WRITE: u32 = 8;
const FUTURE_WRITE: u32 = 16;
const KNOWN: u32 = SEAL | SHRINK | GROW | WRITE | FUTURE_WRITE;

pub struct Budget {
    limit: i64,
    used: Mutex<i64>,
}

impl Budget {
    fn adjust(&self, delta: i64) -> i32 {
        if delta == 0 {
            return 0;
        }
        let mut used = self.used.lock().unwrap();
        let Some(next) = used.checked_add(delta) else {
            return ENOSPC;
        };
        if self.limit > 0 && next > self.limit {
            return ENOSPC;
        }
        *used = next.max(0);
        0
    }
}

#[no_mangle]
pub extern "C" fn fk_shmem_budget_new(limit: i64) -> *mut Arc<Budget> {
    Box::into_raw(Box::new(Arc::new(Budget {
        limit,
        used: Mutex::new(0),
    })))
}
#[no_mangle]
pub unsafe extern "C" fn fk_shmem_budget_free(budget: *mut Arc<Budget>) {
    drop(Box::from_raw(budget));
}
#[no_mangle]
pub extern "C" fn fk_shmem_used(budget: &Arc<Budget>) -> i64 {
    *budget.used.lock().unwrap()
}
#[no_mangle]
pub extern "C" fn fk_shmem_adjust(budget: &Arc<Budget>, delta: i64) -> i32 {
    budget.adjust(delta)
}

struct Reservation {
    offset: i64,
    length: i32,
    growth: i64,
}

struct State {
    size: i64,
    seals: u32,
    attributes: u32,
    pending: Option<Reservation>,
}

pub struct Shmem {
    budget: Arc<Budget>,
    state: Mutex<State>,
}

impl Shmem {
    fn new(budget: &Arc<Budget>) -> Self {
        Self {
            budget: Arc::clone(budget),
            state: Mutex::new(State {
                size: 0,
                seals: SEAL,
                attributes: 0,
                pending: None,
            }),
        }
    }
}

impl Drop for Shmem {
    fn drop(&mut self) {
        let state = self.state.get_mut().unwrap();
        let pending = state.pending.as_ref().map_or(0, |p| p.growth);
        self.budget.adjust(-state.size - pending);
    }
}

#[no_mangle]
pub extern "C" fn fk_shmem_new(budget: &Arc<Budget>) -> *mut Shmem {
    Box::into_raw(Box::new(Shmem::new(budget)))
}
#[no_mangle]
pub unsafe extern "C" fn fk_shmem_free(file: *mut Shmem) {
    drop(Box::from_raw(file));
}
#[no_mangle]
pub extern "C" fn fk_shmem_validate(
    memfd: i32,
    allowed: i32,
    seals: u32,
    executable: i32,
    noexec: i32,
) -> i32 {
    if seals & !KNOWN != 0
        || allowed == 0 && seals != SEAL
        || executable != 0 && noexec != 0
        || memfd == 0 && (allowed != 0 || executable != 0 || noexec != 0)
    {
        return EINVAL;
    }
    0
}
#[no_mangle]
pub extern "C" fn fk_shmem_init_memfd(
    file: &Shmem,
    allowed: i32,
    seals: u32,
    executable: i32,
    noexec: i32,
) -> i32 {
    if fk_shmem_validate(1, allowed, seals, executable, noexec) != 0 {
        return EINVAL;
    }
    let mut s = file.state.lock().unwrap();
    if s.attributes != 0 || s.pending.is_some() {
        return EBUSY;
    }
    s.seals = seals;
    s.attributes = 1
        | ((allowed != 0) as u32) << 1
        | ((executable != 0) as u32) << 2
        | ((noexec != 0) as u32) << 3;
    0
}
#[no_mangle]
pub extern "C" fn fk_shmem_attributes(file: &Shmem) -> u32 {
    file.state.lock().unwrap().attributes
}
#[no_mangle]
pub extern "C" fn fk_shmem_seals(file: &Shmem) -> i32 {
    let s = file.state.lock().unwrap();
    if s.attributes != 0 {
        s.seals as i32
    } else {
        EINVAL
    }
}
#[no_mangle]
pub extern "C" fn fk_shmem_add_seals(file: &Shmem, seals: u32, writable_mapping: i32) -> i32 {
    let mut s = file.state.lock().unwrap();
    if s.attributes == 0 || seals & !KNOWN != 0 {
        return EINVAL;
    }
    if s.seals & SEAL != 0 {
        return EPERM;
    }
    if s.pending.is_some() || (seals & WRITE & !s.seals != 0 && writable_mapping != 0) {
        return EBUSY;
    }
    s.seals |= seals;
    0
}
#[no_mangle]
pub extern "C" fn fk_shmem_size(file: &Shmem) -> i64 {
    file.state.lock().unwrap().size
}
#[no_mangle]
pub extern "C" fn fk_shmem_resize(file: &Shmem, size: i64) -> i32 {
    let mut s = file.state.lock().unwrap();
    if size < 0 {
        return EINVAL;
    }
    if size > MAX_SIZE {
        return EFBIG;
    }
    if s.pending.is_some() {
        return EBUSY;
    }
    if size > s.size && s.seals & GROW != 0 || size < s.size && s.seals & SHRINK != 0 {
        return EPERM;
    }
    let rc = file.budget.adjust(size - s.size);
    if rc == 0 {
        s.size = size;
    }
    rc
}
#[no_mangle]
pub extern "C" fn fk_shmem_unlink_final(file: &Shmem) {
    let mut s = file.state.lock().unwrap();
    let pending = s.pending.take().map_or(0, |p| p.growth);
    file.budget.adjust(-s.size - pending);
    s.size = 0;
}

impl State {
    fn check(&self, offset: i64, length: i64) -> i32 {
        if offset < 0 || length < 0 {
            return EINVAL;
        }
        if length == 0 {
            return 0;
        }
        if offset > MAX_SIZE - length {
            return EFBIG;
        }
        if self.seals & (WRITE | FUTURE_WRITE) != 0
            || self.seals & GROW != 0 && offset + length > self.size
        {
            return EPERM;
        }
        if self.pending.is_some() {
            return EBUSY;
        }
        0
    }
}
#[no_mangle]
pub extern "C" fn fk_shmem_check_write(file: &Shmem, offset: i64, length: i64) -> i32 {
    file.state.lock().unwrap().check(offset, length)
}

// Reserve logical growth (the mount's size= contract) before allocating any
// pages. Publishing only a prefix releases the rest, including the gap on failure.
#[no_mangle]
pub extern "C" fn fk_shmem_begin(file: &Shmem, offset: i64, length: i32) -> i32 {
    let mut s = file.state.lock().unwrap();
    let rc = s.check(offset, i64::from(length));
    if rc != 0 || length == 0 {
        return rc;
    }
    let growth = (offset + i64::from(length) - s.size).max(0);
    let rc = file.budget.adjust(growth);
    if rc == 0 {
        s.pending = Some(Reservation {
            offset,
            length,
            growth,
        });
    }
    rc
}
#[no_mangle]
pub extern "C" fn fk_shmem_finish(file: &Shmem, completed: i32) -> i32 {
    let mut s = file.state.lock().unwrap();
    let Some(p) = s.pending.take() else {
        return EINVAL;
    };
    let valid = (0..=p.length).contains(&completed);
    let end = if valid && completed > 0 {
        s.size.max(p.offset + i64::from(completed))
    } else {
        s.size
    };
    file.budget.adjust(end - s.size - p.growth);
    s.size = end;
    if valid {
        0
    } else {
        EINVAL
    }
}

// A null source is a sparse hole. The two ranges may alias for mapped I/O.
// The owner supplies a live 4 KiB page and a buffer valid for length bytes.
#[no_mangle]
pub unsafe extern "C" fn fk_shmem_copy(
    page: *mut u8,
    offset: i32,
    buffer: *mut u8,
    length: i32,
    write: i32,
) -> i32 {
    if offset < 0 || length <= 0 || offset > PAGE as i32 - length || buffer.is_null() {
        return EINVAL;
    }
    let n = length as usize;
    if page.is_null() {
        if write != 0 {
            return EINVAL;
        }
        buffer.write_bytes(0, n);
    } else {
        let at = page.add(offset as usize);
        if write != 0 {
            std::ptr::copy(buffer, at, n);
        } else {
            std::ptr::copy(at, buffer, n);
        }
    }
    length
}

#[cfg(test)]
mod tests {
    use super::*;

    fn budget(limit: i64) -> Arc<Budget> {
        Arc::new(Budget {
            limit,
            used: Mutex::new(0),
        })
    }

    #[test]
    fn short_write_and_zero_progress_release_unused_reservation() {
        let mount = budget(2 * PAGE);
        let f = Shmem::new(&mount);
        assert_eq!(fk_shmem_begin(&f, PAGE, 32), 0);
        assert_eq!(fk_shmem_size(&f), 0);
        assert_eq!(fk_shmem_used(&mount), PAGE + 32);
        assert_eq!(fk_shmem_begin(&f, 0, 32), EBUSY);
        assert_eq!(fk_shmem_resize(&f, 0), EBUSY);
        assert_eq!(fk_shmem_finish(&f, 3), 0);
        assert_eq!(fk_shmem_finish(&f, 3), EINVAL);
        assert_eq!(fk_shmem_size(&f), PAGE + 3);
        assert_eq!(fk_shmem_begin(&f, 2 * PAGE - 1, 1), 0);
        assert_eq!(fk_shmem_finish(&f, 0), 0);
        assert_eq!(fk_shmem_used(&mount), PAGE + 3);
        assert_eq!(fk_shmem_begin(&f, PAGE - 1, 10), 0);
        assert_eq!(fk_shmem_finish(&f, 2), 0);
        assert_eq!(fk_shmem_used(&mount), PAGE + 3);
        assert_eq!(fk_shmem_begin(&f, PAGE + 3, 1), 0);
        drop(f);
        assert_eq!(fk_shmem_used(&mount), 0);
    }

    #[test]
    fn independent_inodes_cannot_overbook_the_mount() {
        let mount = budget(PAGE);
        let files = [Shmem::new(&mount), Shmem::new(&mount)];
        let start = std::sync::Barrier::new(2);
        std::thread::scope(|scope| {
            let jobs = files.each_ref().map(|file| {
                scope.spawn(|| {
                    start.wait();
                    fk_shmem_resize(file, PAGE)
                })
            });
            let mut results = jobs.map(|job| job.join().unwrap());
            results.sort();
            assert_eq!(results, [ENOSPC, 0]);
        });
        assert_eq!(fk_shmem_used(&mount), PAGE);
        for f in &files {
            fk_shmem_unlink_final(f);
            fk_shmem_unlink_final(f);
        }
        assert_eq!(fk_shmem_used(&mount), 0);
    }

    #[test]
    fn rejected_seals_do_not_publish_and_cannot_be_reset() {
        let f = Shmem::new(&budget(0));
        assert_eq!(fk_shmem_add_seals(&f, SEAL, 0), EINVAL);
        assert_eq!(fk_shmem_init_memfd(&f, 1, 0, 1, 1), EINVAL);
        assert_eq!(fk_shmem_init_memfd(&f, 0, 0, 0, 0), EINVAL);
        assert_eq!(fk_shmem_init_memfd(&f, 1, 0, 0, 1), 0);
        assert_eq!(fk_shmem_attributes(&f), 11);
        assert_eq!(fk_shmem_resize(&f, PAGE), 0);
        assert_eq!(fk_shmem_add_seals(&f, !KNOWN, 0), EINVAL);
        assert_eq!(fk_shmem_add_seals(&f, WRITE | GROW, 1), EBUSY);
        assert_eq!(fk_shmem_seals(&f), 0);
        assert_eq!(fk_shmem_add_seals(&f, FUTURE_WRITE, 1), 0);
        assert_eq!(fk_shmem_check_write(&f, 0, 1), EPERM);
        assert_eq!(fk_shmem_begin(&f, 0, 1), EPERM);
        assert_eq!(fk_shmem_resize(&f, 1), 0);
        assert_eq!(fk_shmem_add_seals(&f, WRITE | SEAL | SHRINK, 0), 0);
        assert_eq!(fk_shmem_add_seals(&f, GROW, 0), EPERM);
        assert_eq!(fk_shmem_resize(&f, 0), EPERM);
        assert_eq!(fk_shmem_init_memfd(&f, 1, 0, 0, 0), EBUSY);
        fk_shmem_unlink_final(&f);
        assert_eq!(fk_shmem_size(&f), 0);
    }

    #[test]
    fn sparse_offsets_and_page_bounds_are_checked_before_copy() {
        let f = Shmem::new(&budget(0));
        assert_eq!(fk_shmem_check_write(&f, i64::MAX, i64::MAX), EFBIG);
        assert_eq!(fk_shmem_begin(&f, MAX_SIZE, 1), EFBIG);
        assert_eq!(fk_shmem_resize(&f, MAX_SIZE + 1), EFBIG);
        assert_eq!(fk_shmem_begin(&f, MAX_SIZE - 1, 1), 0);
        assert_eq!(fk_shmem_finish(&f, 1), 0);
        assert_eq!(fk_shmem_size(&f), MAX_SIZE);
        let mut page = [1u8; 4096];
        let mut data = [9u8; 4];
        unsafe {
            let p = page.as_mut_ptr();
            let b = data.as_mut_ptr();
            assert_eq!(fk_shmem_copy(p, 4093, b, 4, 1), EINVAL);
            assert_eq!(fk_shmem_copy(p, 4092, b, 4, 1), 4);
            assert_eq!(fk_shmem_copy(std::ptr::null_mut(), 0, b, 3, 0), 3);
            assert_eq!(data, [0, 0, 0, 9]);
            assert_eq!(fk_shmem_copy(p, 4090, b, 4, 0), 4);
            assert_eq!(data, [1, 1, 9, 9]);
        }
    }
}
