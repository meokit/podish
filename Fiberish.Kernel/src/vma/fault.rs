//! Fault decisions run on the address-space owner. The first phase validates
//! access before the adapter touches a backing. File refresh can evict a
//! mapping, so the second phase consumes the resulting residency snapshot.
use super::*;

const STORE: u32 = 1;
const PTRACE: u32 = 2;
const STALE: u32 = 4;
const FILE: u32 = 8;
const AUTO_LOCK: u32 = 16;

#[repr(C)]
#[derive(Default)]
pub struct Fault {
    page: u64,
    relative: i64,
    absolute: i64,
    index: u32,
    access: u32,
    private: u8,
    sync_file: u8,
    lock: u8,
    writable_file: u8,
    perms: u8,
    map_perms: u8,
    executable: u8,
    synthetic: u8,
}

#[repr(i32)]
#[derive(PartialEq, Debug)]
pub enum Action {
    Bus = 2,
    AlreadyMapped = 3,
    MapBacking,
    WriteBacking,
    ReadPrivate,
    WritePrivate,
    CopyPrivate,
    CopyBacking,
    ZeroTail,
}

#[no_mangle]
pub extern "C" fn fk_area_begin_fault(
    area: &Range,
    addr: u64,
    access: u32,
    out: &mut Fault,
) -> i32 {
    let page = addr & !(PAGE - 1);
    let start = area.start();
    let flags = area.field(FLAGS);
    let perms = area.field(PERMS);
    let private = flags & PRIVATE != 0;
    let ptrace = access & PTRACE != 0;
    let write = access & STORE != 0;
    if page < start
        || addr >= area.end()
        || (!ptrace && perms == 0)
        || (write && perms & WRITE == 0 && !(ptrace && private))
    {
        return 1;
    }
    let offset = page - start;
    let Some(index) = area
        .field(PGOFF)
        .checked_add(offset / PAGE)
        .and_then(|v| u32::try_from(v).ok())
    else {
        return 2;
    };
    let relative = offset as i64;
    let Some(absolute) = (area.field(OFFSET) as i64).checked_add(relative) else {
        return 2;
    };
    let synthetic =
        area.field(ZERO_START).max(page) < area.field(ZERO_END).min(page.saturating_add(PAGE));
    let map_perms = match (private, write) {
        (false, _) => perms | WRITE,
        (true, false) => perms & !WRITE,
        (true, true) => perms,
    };
    *out = Fault {
        page,
        relative,
        absolute,
        index,
        access,
        private: private as u8,
        sync_file: (access & (FILE | STALE) == FILE) as u8,
        lock: (access & AUTO_LOCK != 0 && flags & LOCKED != 0) as u8,
        writable_file: (!private && access & FILE != 0 && flags & SHARED != 0 && perms & WRITE != 0)
            as u8,
        perms: perms as u8,
        map_perms: map_perms as u8,
        executable: (perms & EXEC != 0) as u8,
        synthetic: synthetic as u8,
    };
    0
}

#[no_mangle]
pub extern "C" fn fk_area_resolve_fault(
    f: &Fault,
    resident: i32,
    zero: i32,
    owners: i32,
    mapped: i32,
) -> Action {
    let private = f.private != 0;
    let write = f.access & STORE != 0;
    if f.access & STALE != 0 && (!private || resident == 0) {
        return Action::Bus;
    }
    if f.access & PTRACE != 0 && !write && mapped != 0 {
        return Action::AlreadyMapped;
    }
    match (private, write, resident != 0) {
        (false, true, _) => Action::WriteBacking,
        (false, false, _) => Action::MapBacking,
        (true, false, true) => Action::ReadPrivate,
        (true, false, false) if f.synthetic != 0 => Action::ZeroTail,
        (true, false, false) => Action::MapBacking,
        (true, true, false) => Action::CopyBacking,
        (true, true, true) if zero == 0 && owners == 1 => Action::WritePrivate,
        (true, true, true) => Action::CopyPrivate,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn stale_and_ptrace_are_checked_before_reusing_a_mapping() {
        let a = Range::default();
        fk_area_set_end(&a, PAGE);
        fk_area_set(&a, FLAGS as u32, PRIVATE);
        let mut f = Fault::default();
        assert_eq!(fk_area_begin_fault(&a, 0, STALE, &mut f), 1);
        assert_eq!(fk_area_begin_fault(&a, 0, STALE | PTRACE, &mut f), 0);
        assert_eq!(fk_area_resolve_fault(&f, 0, 0, 0, 1), Action::Bus);
        assert_eq!(fk_area_resolve_fault(&f, 1, 0, 1, 1), Action::AlreadyMapped);
        assert_eq!(
            fk_area_begin_fault(&a, 0, STALE | PTRACE | STORE, &mut f),
            0
        );
        assert_eq!(fk_area_resolve_fault(&f, 1, 0, 2, 1), Action::CopyPrivate);
        assert_eq!(fk_area_resolve_fault(&f, 1, 0, 1, 0), Action::WritePrivate);
        assert_eq!(fk_area_resolve_fault(&f, 1, 1, 1, 0), Action::CopyPrivate);
        fk_area_set(&a, FLAGS as u32, SHARED);
        assert_eq!(fk_area_begin_fault(&a, 0, STORE | PTRACE, &mut f), 1);
    }
    #[test]
    fn file_tail_and_page_coordinates() {
        let a = Range::default();
        fk_area_set_start(&a, PAGE);
        fk_area_set_end(&a, 4 * PAGE);
        fk_area_set(&a, PERMS as u32, READ | WRITE);
        fk_area_set(&a, FLAGS as u32, PRIVATE | LOCKED);
        fk_area_set(&a, OFFSET as u32, PAGE * 8);
        fk_area_set(&a, PGOFF as u32, 5);
        fk_area_set(&a, ZERO_START as u32, PAGE * 2 + 5);
        fk_area_set(&a, ZERO_END as u32, PAGE * 3);
        let mut f = Fault::default();
        assert_eq!(
            fk_area_begin_fault(&a, PAGE * 2 + 1, FILE | AUTO_LOCK, &mut f),
            0
        );
        assert_eq!((f.index, f.relative, f.absolute), (6, 4096, 9 * 4096));
        assert_eq!(
            (f.map_perms, f.lock, f.sync_file, f.writable_file),
            (1, 1, 1, 0)
        );
        assert_eq!(fk_area_resolve_fault(&f, 0, 0, 0, 0), Action::ZeroTail);
        assert_eq!(fk_area_begin_fault(&a, PAGE * 3, FILE, &mut f), 0);
        assert_eq!(fk_area_resolve_fault(&f, 0, 0, 0, 0), Action::MapBacking);
        fk_area_set(&a, FLAGS as u32, SHARED);
        assert_eq!(fk_area_begin_fault(&a, PAGE * 3, FILE | STORE, &mut f), 0);
        assert_eq!(fk_area_resolve_fault(&f, 0, 0, 0, 0), Action::WriteBacking);
        assert_eq!(f.writable_file, 1);
        fk_area_set(&a, PGOFF as u32, u32::MAX as u64);
        assert_eq!(fk_area_begin_fault(&a, 2 * PAGE, FILE, &mut f), 2);
    }
}
