//! Admission for restartable and worker faults. Reservations are per MM,
//! versioned, and removed by ticket so delayed cleanup cannot remove a retry.
use super::*;
use std::collections::HashMap;

const ANON: u64 = 0x20;
const GROW: u64 = 0x100;

#[repr(C)]
#[derive(Default)]
pub struct FileRead {
    pub offset: i64,
    pub page_index: u32,
    pub length: i32,
}
fn coordinates(area: &Range, page: u64) -> Option<(u64, u32)> {
    if page < area.start() || page >= area.end() {
        return None;
    }
    let relative = page - area.start();
    Some((
        relative,
        u32::try_from(area.field(PGOFF).checked_add(relative / PAGE)?).ok()?,
    ))
}
#[no_mangle]
pub extern "C" fn fk_area_file_bytes(area: &Range, size: u64) -> u64 {
    size.saturating_sub(area.field(OFFSET))
        .min(area.end().saturating_sub(area.start()))
}
#[no_mangle]
pub extern "C" fn fk_area_file_read(
    area: &Range,
    addr: u64,
    size: u64,
    access: u32,
    parallel: i32,
    out: &mut FileRead,
) -> i32 {
    let page = addr & !(PAGE - 1);
    let Some((relative, page_index)) = coordinates(area, page) else {
        return 0;
    };
    let perms = area.field(PERMS);
    let flags = area.field(FLAGS);
    let required = if access & 2 != 0 {
        EXEC
    } else if access & 1 != 0 {
        WRITE
    } else {
        READ
    };
    if perms & required == 0 || flags & SHARED != 0 && perms & WRITE != 0 {
        return 0;
    }
    let bytes = fk_area_file_bytes(area, size)
        .saturating_sub(relative)
        .min(PAGE);
    let Some(offset) = area
        .field(OFFSET)
        .checked_add(relative)
        .and_then(|v| i64::try_from(v).ok())
    else {
        return 0;
    };
    if bytes == 0 {
        return 0;
    }
    if parallel != 0 {
        let synthetic =
            area.field(ZERO_START).max(page) < area.field(ZERO_END).min(page.saturating_add(PAGE));
        if flags & (SHARED | PRIVATE | ANON | GROW | LOCKED) != PRIVATE
            || area.field(LOCK_ON_FAULT) != 0
            || (perms != READ && perms != READ | EXEC)
            || bytes != PAGE
            || synthetic
            || offset as u64 != page_index as u64 * PAGE
        {
            return 0;
        }
    }
    *out = FileRead {
        offset,
        page_index,
        length: bytes as i32,
    };
    1
}
#[no_mangle]
pub extern "C" fn fk_area_zero_candidate(area: &Range, page: u64, live: i32, out: &mut u32) -> i32 {
    let Some((_, index)) = coordinates(area, page) else {
        return 0;
    };
    let perms = area.field(PERMS);
    if area.field(FLAGS) & (PRIVATE | SHARED | ANON | LOCKED | GROW) != PRIVATE | ANON
        || area.field(LOCK_ON_FAULT) != 0
        || perms & (WRITE | EXEC) != WRITE
        || live != 0 && perms != READ | WRITE
        || area.field(ZERO_START) < area.field(ZERO_END)
    {
        return 0;
    }
    *out = index;
    1
}

struct Reservation {
    ticket: u64,
    generation: u64,
    ready: bool,
    area: u64,
    anon: u64,
    index: u32,
}
#[derive(Default)]
pub(super) struct Pending {
    sequence: u64,
    pages: HashMap<u64, Reservation>,
}
fn reserve_zero(index: &Index, page: u64, area: u64, anon: u64, page_index: u32) -> u64 {
    let mut pending = index.pending.lock().unwrap();
    if pending.pages.contains_key(&page) {
        return 0;
    }
    let Some(ticket) = pending.sequence.checked_add(1) else {
        return 0;
    };
    pending.sequence = ticket;
    pending.pages.insert(
        page,
        Reservation {
            ticket,
            generation: fk_vm_generation(index),
            ready: false,
            area,
            anon,
            index: page_index,
        },
    );
    ticket
}
#[no_mangle]
pub extern "C" fn fk_vm_zero_reserve(index: &Index, page: u64) -> u64 {
    reserve_zero(index, page, 0, 0, 0)
}
#[no_mangle]
pub extern "C" fn fk_vm_zero_reserve_identity(
    index: &Index,
    page: u64,
    area: u64,
    anon: u64,
    page_index: u32,
) -> u64 {
    reserve_zero(index, page, area, anon, page_index)
}
#[no_mangle]
pub extern "C" fn fk_vm_zero_matches(
    index: &Index,
    page: u64,
    ticket: u64,
    area: u64,
    anon: u64,
    page_index: u32,
) -> i32 {
    let pending = index.pending.lock().unwrap();
    let Some(r) = pending.pages.get(&page) else {
        return 0;
    };
    i32::from(
        r.ticket == ticket
            && r.area == area
            && (r.anon == 0 || r.anon == anon)
            && r.index == page_index
            && r.generation == fk_vm_generation(index),
    )
}
#[no_mangle]
pub extern "C" fn fk_vm_zero_ticket(index: &Index, page: u64) -> u64 {
    index
        .pending
        .lock()
        .unwrap()
        .pages
        .get(&page)
        .map_or(0, |r| r.ticket)
}
// Publishing data and transferring the backing are serialized by the host
// payload gate. Cancellation may also run before the allocator returns.
#[no_mangle]
pub extern "C" fn fk_vm_zero_transition(index: &Index, page: u64, ticket: u64, action: i32) -> i32 {
    let mut pending = index.pending.lock().unwrap();
    let Some(r) = pending.pages.get_mut(&page) else {
        return 0;
    };
    if r.ticket != ticket {
        return 0;
    }
    match action {
        0 if !r.ready => r.ready = true,
        1 if r.ready && r.generation == fk_vm_generation(index) => {
            pending.pages.remove(&page);
        }
        2 => {
            pending.pages.remove(&page);
        }
        _ => return 0,
    }
    1
}

// Callers serialize validation and installation with the MM owner. A driver
// reply never authorizes a write by itself. Address space edits, a different
// backing object and an inode version change can all invalidate it.
const PREPARE: i32 = 0;
const POPULATE: i32 = 1;
const FAULT: i32 = 2;
const INSTALL: i32 = 1;
const RETRY: i32 = 2;
const SKIP: i32 = 3;
const STOP: i32 = 4;
const SEGV: i32 = 5;
const OOM: i32 = 6;
const RESTART: i32 = -512;
const AGAIN: i32 = -11;
const BAD_ADDRESS: i32 = -14;

#[no_mangle]
pub extern "C" fn fk_vm_read_finish(
    index: &Index,
    generation: u64,
    kind: i32,
    live: i32,
    current: i32,
    expected: i32,
    result: i32,
    installed: i32,
) -> i32 {
    if live == 0 || result == RESTART {
        return if kind == PREPARE {
            if live == 0 {
                BAD_ADDRESS
            } else {
                RESTART
            }
        } else {
            STOP
        };
    }
    if current == 0 {
        return 0;
    }
    if generation != fk_vm_generation(index) || current != 1 {
        return if kind == PREPARE { RETRY } else { SKIP };
    }
    if result != expected {
        return match kind {
            FAULT => SEGV,
            POPULATE => SKIP,
            _ if result == AGAIN => AGAIN,
            _ => BAD_ADDRESS,
        };
    }
    match installed {
        -1 => INSTALL,
        1 => 0,
        _ if kind == FAULT => OOM,
        _ if kind == POPULATE => SKIP,
        _ => BAD_ADDRESS,
    }
}

#[no_mangle]
pub extern "C" fn fk_area_populate_access(area: &Range) -> u32 {
    let perm = area.field(PERMS);
    if perm & READ != 0 {
        0
    } else if perm & EXEC != 0 {
        2
    } else {
        1
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn async_reads_recheck_generation_before_install_and_keep_caller_errors() {
        let index = Index::default();
        let generation = fk_vm_generation(&index);
        let finish = |kind, current, result, installed| {
            fk_vm_read_finish(&index, generation, kind, 1, current, 4, result, installed)
        };
        assert_eq!(finish(PREPARE, 1, 4, -1), INSTALL);
        assert_eq!(finish(PREPARE, 1, AGAIN, -1), AGAIN);
        assert_eq!(finish(FAULT, 1, 3, -1), SEGV);
        assert_eq!(finish(FAULT, 1, 4, 0), OOM);
        assert_eq!(finish(POPULATE, 1, 4, 0), SKIP);
        assert_eq!(finish(PREPARE, 2, 4, -1), RETRY);
        index.generation.fetch_add(1, Ordering::Release);
        assert_eq!(finish(PREPARE, 1, 4, -1), RETRY);
        assert_eq!(finish(PREPARE, 0, 4, -1), 0);
        assert_eq!(finish(FAULT, 1, 4, -1), SKIP);
        assert_eq!(finish(PREPARE, 1, RESTART, -1), RESTART);
    }
    #[test]
    fn demand_zero_ticket_validates_area_anon_index_and_generation() {
        let index = Index::default();
        let ticket = fk_vm_zero_reserve_identity(&index, 4096, 11, 22, 3);
        assert_eq!(fk_vm_zero_matches(&index, 4096, ticket, 11, 22, 3), 1);
        assert_eq!(fk_vm_zero_matches(&index, 4096, ticket, 12, 22, 3), 0);
        assert_eq!(fk_vm_zero_matches(&index, 4096, ticket, 11, 23, 3), 0);
        assert_eq!(fk_vm_zero_matches(&index, 4096, ticket, 11, 22, 4), 0);
        index.generation.fetch_add(1, Ordering::Release);
        assert_eq!(fk_vm_zero_matches(&index, 4096, ticket, 11, 22, 3), 0);
        assert_eq!(fk_vm_zero_transition(&index, 4096, ticket, 2), 1);
        let wildcard = fk_vm_zero_reserve_identity(&index, 4096, 11, 0, 3);
        assert_eq!(fk_vm_zero_matches(&index, 4096, wildcard, 11, 99, 3), 1);
    }

    #[test]
    fn delayed_cancel_cannot_consume_a_new_reservation() {
        let index = Index::default();
        let t = fk_vm_zero_reserve(&index, 0);
        assert_ne!(t, 0);
        assert_eq!(fk_vm_zero_reserve(&index, 0), 0);
        assert_eq!(fk_vm_zero_transition(&index, 0, t, 1), 0);
        assert_eq!(fk_vm_zero_transition(&index, 0, t, 0), 1);
        index.generation.fetch_add(1, Ordering::Release);
        assert_eq!(fk_vm_zero_transition(&index, 0, t, 1), 0);
        assert_eq!(fk_vm_zero_transition(&index, 0, t, 2), 1);
        let retry = fk_vm_zero_reserve(&index, 0);
        assert_eq!(fk_vm_zero_transition(&index, 0, t, 2), 0);
        assert_eq!(fk_vm_zero_ticket(&index, 0), retry);
        assert_eq!(fk_vm_zero_transition(&index, 0, retry, 0), 1);
        assert_eq!(fk_vm_zero_transition(&index, 0, retry, 1), 1);
        assert_eq!(fk_vm_zero_transition(&index, 0, retry, 1), 0);
    }
    #[test]
    fn short_reads_and_write_intent_stay_on_owner() {
        let area = Range::default();
        fk_area_set_end(&area, 2 * PAGE);
        fk_area_set(&area, PERMS as u32, READ);
        fk_area_set(&area, FLAGS as u32, PRIVATE);
        let mut read = FileRead::default();
        assert_eq!(fk_area_file_read(&area, PAGE, PAGE + 9, 0, 0, &mut read), 1);
        assert_eq!(read.length, 9);
        assert_eq!(fk_area_file_read(&area, PAGE, PAGE + 9, 0, 1, &mut read), 0);
        assert_eq!(fk_area_file_read(&area, 1, PAGE + 9, 0, 1, &mut read), 1);
        assert_eq!(fk_area_file_read(&area, 1, PAGE + 9, 2, 1, &mut read), 0);
        fk_area_set(&area, PERMS as u32, READ | WRITE);
        assert_eq!(fk_area_file_read(&area, 1, PAGE + 9, 1, 1, &mut read), 0);
        fk_area_set(&area, FLAGS as u32, PRIVATE | ANON);
        let mut n = 0;
        assert_eq!(fk_area_zero_candidate(&area, PAGE, 1, &mut n), 1);
        assert_eq!(n, 1);
        fk_area_set(&area, FLAGS as u32, PRIVATE | ANON | LOCKED);
        assert_eq!(fk_area_zero_candidate(&area, PAGE, 0, &mut n), 0);
    }
}
