//! Sparse page transfers and writeback windows. The address space owner
//! excludes mapping edits until all effects in a transfer have run.
use super::*;

fn page_index(area: &Range, address: u64) -> Option<u32> {
    let delta = address.checked_sub(area.start())?;
    if !delta.is_multiple_of(PAGE) || address >= area.end() {
        return None;
    }
    area.field(PGOFF).checked_add(delta / PAGE)?.try_into().ok()
}

#[derive(Default, Clone, Copy)]
#[repr(C)]
pub struct Transfer {
    source: u64,
    destination: u64,
    from: u32,
    to: u32,
}

/// The input is the concatenation of installed translations and resident
/// private slots (including unmapped ones). Deduplicate before moving any
/// slots. Reject the entire batch if any page has an invalid destination.
/// # Safety
/// The buffer must be exclusive and valid for count initialized records.
#[no_mangle]
pub unsafe extern "C" fn fk_vm_transfers(
    src: &Range,
    dst: &Range,
    start: u64,
    target: u64,
    length: u64,
    buf: *mut Transfer,
    count: i32,
) -> i32 {
    if count == 0 {
        return 0;
    }
    if count < 0 || buf.is_null() || !length.is_multiple_of(PAGE) {
        return -1;
    }
    let records = unsafe { std::slice::from_raw_parts_mut(buf, count as usize) };
    records.sort_unstable_by_key(|r| r.source);
    let mut n = 0;
    for i in 0..records.len() {
        let source = records[i].source;
        if n > 0 && records[n - 1].source == source {
            continue;
        }
        let Some(offset) = source.checked_sub(start).filter(|&v| v < length) else {
            return -1;
        };
        let Some(destination) = target.checked_add(offset) else {
            return -1;
        };
        let (Some(from), Some(to)) = (page_index(src, source), page_index(dst, destination)) else {
            return -1;
        };
        records[n] = Transfer {
            source,
            destination,
            from,
            to,
        };
        n += 1;
    }
    n as i32
}

const MOVE: u32 = 1;
const DIRTY: u32 = 2;
const UNMAP: u32 = 4;
const ANON: u32 = 8;
const SHARED_PAGE: u32 = 16;
const REBIND: u32 = 32;
const PIN: u32 = 64;
const WX: u32 = 128;

#[no_mangle]
pub extern "C" fn fk_vm_transfer_action(
    dst: &Range,
    binding: i32,
    dirty: i32,
    private_slot: i32,
    shared_slot: i32,
) -> u32 {
    let mut action = 0;
    if private_slot != 0 {
        action |= MOVE;
    }
    if binding != 0 {
        action |= UNMAP;
        if dirty != 0 {
            action |= DIRTY;
        }
        let perms = dst.field(PERMS);
        if perms == 0 {
            return action;
        }
        action |= match (binding, shared_slot) {
            (2, _) => ANON,
            (_, 0) => REBIND,
            _ => SHARED_PAGE,
        };
        if perms & EXEC != 0 {
            action |= WX;
        }
    }
    if dst.field(FLAGS) & LOCKED != 0 {
        action |= PIN;
    }
    action
}

#[no_mangle]
pub extern "C" fn fk_vm_transfer_perms(dst: &Range, anon: i32, zero: i32, owners: i32) -> u8 {
    let mut perms = dst.field(PERMS);
    if dst.field(FLAGS) & PRIVATE != 0 && (anon == 0 || zero != 0 || owners > 1) {
        perms &= !WRITE;
    }
    perms as u8
}

#[repr(C)]
#[derive(Default)]
pub struct Writeback {
    start: u64,
    end: u64,
    first: u32,
    last: u32,
}
#[no_mangle]
pub extern "C" fn fk_area_writeback(
    area: &Range,
    start: u64,
    end: u64,
    out: &mut Writeback,
) -> i32 {
    let start = start.max(area.start());
    let end = end.min(area.end());
    if area.field(FLAGS) & SHARED == 0 || start >= end {
        return 0;
    }
    let start = start & !(PAGE - 1);
    let last = (end - 1) & !(PAGE - 1);
    let (Some(first), Some(final_index), Some(end)) = (
        page_index(area, start),
        page_index(area, last),
        last.checked_add(PAGE),
    ) else {
        return -1;
    };
    *out = Writeback {
        start,
        end,
        first,
        last: final_index,
    };
    1
}

#[no_mangle]
pub extern "C" fn fk_area_reclaim(
    area: &Range,
    page: u64,
    dirty: i32,
    private_slot: i32,
    zero_source: i32,
    matches: i32,
    recoverable: i32,
    backing_dirty: i32,
) -> i32 {
    if area.field(FLAGS) & LOCKED != 0
        || dirty != 0
        || private_slot != 0
        || page_index(area, page).is_none()
    {
        return 0;
    }
    if zero_source != 0 {
        return i32::from(matches != 0);
    }
    i32::from(recoverable != 0 && backing_dirty == 0)
}

#[cfg(test)]
mod tests {
    use super::*;
    fn area(start: u64, flags: u64) -> Range {
        let a = Range::default();
        fk_area_set_start(&a, start);
        fk_area_set_end(&a, start + 4 * PAGE);
        fk_area_set(&a, FLAGS as u32, flags);
        fk_area_set(&a, PERMS as u32, READ | WRITE | EXEC);
        fk_area_set(&a, PGOFF as u32, 7);
        a
    }
    #[test]
    fn discontiguous_private_and_bound_pages_move_once() {
        let a = area(PAGE, PRIVATE);
        let b = area(8 * PAGE, PRIVATE | LOCKED);
        let mut buf = [4, 2, 4, 2].map(|p| Transfer {
            source: p * PAGE,
            ..Default::default()
        });
        let prepare = |buf: &mut [Transfer]| unsafe {
            fk_vm_transfers(
                &a,
                &b,
                PAGE * 2,
                PAGE * 8,
                PAGE * 3,
                buf.as_mut_ptr(),
                buf.len() as i32,
            )
        };
        assert_eq!(prepare(&mut buf), 2);
        assert_eq!(
            (buf[0].from, buf[0].to, buf[1].destination),
            (8, 7, 10 * PAGE)
        );
        assert_eq!(
            fk_vm_transfer_action(&b, 1, 1, 0, 0),
            UNMAP | DIRTY | REBIND | PIN | WX
        );
        assert_eq!(fk_vm_transfer_action(&b, 0, 0, 1, 0), MOVE | PIN);
        assert_eq!(fk_vm_transfer_perms(&b, 1, 0, 2), 5);
        assert_eq!(fk_vm_transfer_perms(&b, 1, 0, 1), 7);
        assert_eq!(fk_vm_transfer_perms(&b, 0, 0, 1), 5);
        fk_area_set(&b, PGOFF as u32, u32::MAX as u64);
        assert_eq!(prepare(&mut buf), -1);
    }
    #[test]
    fn dirty_ranges_clip_to_inclusive_backing_indices() {
        let a = area(PAGE, SHARED);
        let mut r = Writeback::default();
        assert_eq!(fk_area_writeback(&a, PAGE * 2 + 1, u64::MAX, &mut r), 1);
        assert_eq!(
            (r.start, r.end, r.first, r.last),
            (PAGE * 2, PAGE * 5, 8, 10)
        );
        assert_eq!(fk_area_writeback(&a, PAGE * 5, u64::MAX, &mut r), 0);
        assert_eq!(fk_area_reclaim(&a, PAGE, 0, 0, 0, 0, 1, 0), 1);
        assert_eq!(fk_area_reclaim(&a, PAGE, 0, 0, 0, 0, 1, 1), 0);
        assert_eq!(fk_area_reclaim(&a, PAGE, 0, 0, 1, 0, 1, 0), 0);
        fk_area_set(&a, FLAGS as u32, SHARED | LOCKED);
        assert_eq!(fk_area_reclaim(&a, PAGE, 0, 0, 1, 1, 1, 0), 0);
    }
}
