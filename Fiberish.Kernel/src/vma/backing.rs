//! Address-space lifetime and file-backed range policy. Reference transitions
//! return the remaining count. A negative value leaves the state unchanged.
use super::*;
use std::sync::atomic::{AtomicBool, AtomicI32};

pub(super) struct Count(AtomicI32);
impl Default for Count {
    fn default() -> Self {
        Self(AtomicI32::new(1))
    }
}
impl Count {
    fn update(&self, delta: i32) -> i32 {
        if delta == 0 {
            return self.0.load(Ordering::Acquire);
        }
        self.0
            .try_update(Ordering::AcqRel, Ordering::Acquire, |old| {
                if old <= 0 || !matches!(delta, -1 | 1) {
                    None
                } else {
                    old.checked_add(delta)
                }
            })
            .map_or(-1, |prev| prev + delta)
    }
}

#[no_mangle]
pub extern "C" fn fk_vm_ref(index: &Index, futex: i32, delta: i32) -> i32 {
    index.refs[usize::from(futex != 0)].update(delta)
}

#[derive(Default)]
pub struct Mapping {
    refs: Count,
    sealed: AtomicBool,
}
#[no_mangle]
pub extern "C" fn fk_mapping_new() -> *mut Mapping {
    Box::into_raw(Box::default())
}
#[no_mangle]
pub unsafe extern "C" fn fk_mapping_drop(m: *mut Mapping) {
    drop(Box::from_raw(m));
}
#[no_mangle]
pub extern "C" fn fk_mapping_ref(m: &Mapping, delta: i32) -> i32 {
    m.refs.update(delta)
}
#[no_mangle]
pub extern "C" fn fk_mapping_seal(m: &Mapping, set: i32) -> i32 {
    if set >= 0 {
        m.sealed.store(set != 0, Ordering::Release);
    }
    m.sealed.load(Ordering::Acquire) as i32
}

#[repr(C)]
#[derive(Default)]
pub struct Truncate {
    from: u64,
    length: u64,
    tail: u64,
    tail_index: u32,
    tail_action: i32,
}
#[no_mangle]
pub extern "C" fn fk_area_truncate(area: &Range, size: u64, out: &mut Truncate) -> i32 {
    let len = area.end().saturating_sub(area.start());
    let valid = size.saturating_sub(area.field(OFFSET));
    if valid >= len {
        return 0;
    }
    let rounded = valid.div_ceil(PAGE).saturating_mul(PAGE).min(len);
    let mut plan = Truncate {
        from: area.start() + rounded,
        length: len - rounded,
        ..Default::default()
    };
    if !valid.is_multiple_of(PAGE) {
        plan.tail = area.start() + (valid & !(PAGE - 1));
        let Some(index) = area
            .field(PGOFF)
            .checked_add(valid / PAGE)
            .and_then(|n| u32::try_from(n).ok())
        else {
            return -1;
        };
        plan.tail_index = index;
        plan.tail_action = if area.field(FLAGS) & PRIVATE != 0 {
            2
        } else {
            1
        };
    }
    *out = plan;
    1
}

#[no_mangle]
pub extern "C" fn fk_area_code_range(
    area: &Range,
    start: i64,
    len: i64,
    guest: &mut u64,
    length: &mut u64,
) -> i32 {
    if len <= 0 || area.field(PERMS) & EXEC == 0 {
        return 0;
    }
    let offset = area.field(OFFSET) as i64;
    let left = start.max(offset);
    let right = start
        .saturating_add(len)
        .min(offset.saturating_add_unsigned(area.end().saturating_sub(area.start())));
    if left >= right {
        return 0;
    }
    *guest = area.start() + left.abs_diff(offset);
    *length = right.abs_diff(left);
    1
}
#[repr(C)]
#[derive(Default)]
pub struct DontNeed {
    first: u32,
    after: u32,
    reset_code: i32,
    release_private: i32,
}
/// Plan the overlapping portion of one VMA. The caller validates the entire
/// window before applying any host or backing effects.
#[no_mangle]
pub extern "C" fn fk_area_dontneed(
    area: &Range,
    start: u64,
    end: u64,
    has_anon: i32,
    out: &mut DontNeed,
) -> i32 {
    if area.field(FLAGS) & LOCKED != 0 {
        return -2;
    }
    let left = area.start().max(start);
    let right = area.end().min(end);
    if left >= right {
        return 0;
    }
    let mut plan = DontNeed {
        reset_code: i32::from(area.field(PERMS) & EXEC != 0),
        ..Default::default()
    };
    if area.field(FLAGS) & PRIVATE != 0 && has_anon != 0 {
        let first_page = left & !(PAGE - 1);
        let Some(last_page) = right.checked_add(PAGE - 1).map(|v| v & !(PAGE - 1)) else {
            return -1;
        };
        let Some(first) = area
            .field(PGOFF)
            .checked_add((first_page - area.start()) / PAGE)
            .and_then(|v| u32::try_from(v).ok())
        else {
            return -1;
        };
        let Some(after) = u32::try_from((last_page - first_page) / PAGE)
            .ok()
            .and_then(|n| first.checked_add(n))
        else {
            return -1;
        };
        plan.first = first;
        plan.after = after;
        plan.release_private = i32::from(first < after);
    }
    *out = plan;
    1
}
/// A partial mapped-window tail must be invalidated unless a private COW page
/// shadows it. Host code supplies whether that backing is actually present.
#[no_mangle]
pub extern "C" fn fk_area_truncate_tail(
    action: i32,
    private_present: i32,
    host_window: i32,
) -> i32 {
    i32::from(host_window != 0 && (action == 1 || action == 2 && private_present == 0))
}

#[repr(C)]
#[derive(Default, Debug)]
pub struct UnmapBackingPlan {
    start: u64,
    end: u64,
    first: u64,
    after: u64,
    exclude_cow: i32,
}
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct UnmapBackingRange {
    start: u64,
    length: u64,
}
/// Plan the aligned guest intersection of a file range. When private COW
/// pages must be preserved, the host supplies their sparse resident indices to
/// fk_unmap_backing_exclude rather than walking every guest page.
#[no_mangle]
pub extern "C" fn fk_area_unmap_backing(
    area: &Range,
    start: i64,
    length: i64,
    even_cows: i32,
    has_anon: i32,
    out: &mut UnmapBackingPlan,
) -> i32 {
    if length <= 0 {
        return 0;
    }
    let file_start = i128::from(area.field(OFFSET) as i64);
    let file_end = file_start + i128::from(area.end().saturating_sub(area.start()));
    let request_start = i128::from(start);
    let request_end = i128::from(start.saturating_add(length));
    let left = request_start.max(file_start);
    let right = request_end.min(file_end);
    if left >= right {
        return 0;
    }
    let Some(guest_start) = area
        .start()
        .checked_add((left - file_start) as u64)
        .map(|v| v & !(PAGE - 1))
    else {
        return -1;
    };
    let Some(guest_end) = area
        .start()
        .checked_add((right - file_start) as u64)
        .and_then(|v| v.checked_add(PAGE - 1))
        .map(|v| v & !(PAGE - 1))
    else {
        return -1;
    };
    if guest_end <= guest_start {
        return 0;
    }
    let exclude = even_cows == 0 && area.field(FLAGS) & PRIVATE != 0 && has_anon != 0;
    let (first, after) = if exclude {
        let Some(first) = area
            .field(PGOFF)
            .checked_add((guest_start - area.start()) / PAGE)
        else {
            return -1;
        };
        let Some(after) = first.checked_add((guest_end - guest_start) / PAGE) else {
            return -1;
        };
        if first > u32::MAX as u64 || after > u32::MAX as u64 + 1 {
            return -1;
        }
        (first, after)
    } else {
        (0, 0)
    };
    *out = UnmapBackingPlan {
        start: guest_start,
        end: guest_end,
        first,
        after,
        exclude_cow: i32::from(exclude),
    };
    1
}
/// # Safety
/// Inputs and output must be live; output capacity must be at least count + 1.
#[no_mangle]
pub unsafe extern "C" fn fk_unmap_backing_exclude(
    plan: &UnmapBackingPlan,
    indices: *const u32,
    count: usize,
    output: *mut UnmapBackingRange,
    capacity: usize,
) -> usize {
    if capacity < count.saturating_add(1) {
        return 0;
    }
    let input = if count == 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(indices, count) }
    };
    let mut pages: Vec<u32> = input
        .iter()
        .copied()
        .filter(|p| u64::from(*p) >= plan.first && u64::from(*p) < plan.after)
        .collect();
    pages.sort_unstable();
    pages.dedup();
    let mut cursor = plan.start;
    let mut written = 0;
    for page in pages {
        let at = plan.start + (u64::from(page) - plan.first) * PAGE;
        if at > cursor {
            unsafe {
                *output.add(written) = UnmapBackingRange {
                    start: cursor,
                    length: at - cursor,
                }
            };
            written += 1;
        }
        cursor = at + PAGE;
    }
    if cursor < plan.end {
        unsafe {
            *output.add(written) = UnmapBackingRange {
                start: cursor,
                length: plan.end - cursor,
            }
        };
        written += 1;
    }
    written
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn final_mapping_release_is_unique() {
        let m = Mapping::default();
        assert_eq!(fk_mapping_ref(&m, 1), 2);
        assert_eq!(fk_mapping_seal(&m, 1), 1);
        assert_eq!(fk_mapping_ref(&m, -1), 1);
        assert_eq!(fk_mapping_ref(&m, -1), 0);
        assert_eq!(fk_mapping_ref(&m, 1), -1);
        assert_eq!(fk_mapping_ref(&m, -1), -1);
    }
    #[test]
    fn sparse_unmap_excludes_cow_without_scanning_guest_span() {
        let area = Range::default();
        fk_area_set_start(&area, 0x10000);
        fk_area_set_end(&area, 0x10000 + (1u64 << 40));
        fk_area_set(&area, FLAGS as u32, PRIVATE);
        fk_area_set(&area, PGOFF as u32, 0);
        let mut plan = UnmapBackingPlan::default();
        assert_eq!(
            fk_area_unmap_backing(&area, 0, 1i64 << 40, 0, 1, &mut plan),
            1
        );
        assert_eq!(plan.exclude_cow, 1);
        let resident = [7u32, 7, 100_000_000];
        let mut ranges = [UnmapBackingRange::default(); 4];
        let count = unsafe {
            fk_unmap_backing_exclude(
                &plan,
                resident.as_ptr(),
                resident.len(),
                ranges.as_mut_ptr(),
                ranges.len(),
            )
        };
        assert_eq!(count, 3);
        assert_eq!(
            ranges[0],
            UnmapBackingRange {
                start: 0x10000,
                length: 7 * PAGE
            }
        );
        assert_eq!(ranges[1].start, 0x10000 + 8 * PAGE);
        assert_eq!(ranges[2].start, 0x10000 + 100_000_001 * PAGE);
        assert_eq!(ranges[2].start + ranges[2].length, plan.end);
        assert_eq!(
            fk_area_unmap_backing(&area, 0, 1i64 << 40, 1, 1, &mut plan),
            1
        );
        assert_eq!(plan.exclude_cow, 0);
    }

    #[test]
    fn dontneed_plans_private_ranges_and_rejects_locked_areas() {
        let area = Range::default();
        fk_area_set_start(&area, 2 * PAGE);
        fk_area_set_end(&area, 6 * PAGE);
        fk_area_set(&area, PGOFF as u32, 3);
        fk_area_set(&area, FLAGS as u32, PRIVATE);
        fk_area_set(&area, PERMS as u32, READ | EXEC);
        let mut plan = DontNeed::default();
        assert_eq!(
            fk_area_dontneed(&area, 2 * PAGE + 1, 4 * PAGE, 1, &mut plan),
            1
        );
        assert_eq!(
            (
                plan.first,
                plan.after,
                plan.reset_code,
                plan.release_private
            ),
            (3, 5, 1, 1)
        );
        assert_eq!(fk_area_dontneed(&area, 2 * PAGE, 4 * PAGE, 0, &mut plan), 1);
        assert_eq!(plan.release_private, 0);
        fk_area_set(&area, FLAGS as u32, PRIVATE | LOCKED);
        assert_eq!(
            fk_area_dontneed(&area, 2 * PAGE, 4 * PAGE, 1, &mut plan),
            -2
        );
        assert_eq!(fk_area_truncate_tail(1, 0, 1), 1);
        assert_eq!(fk_area_truncate_tail(2, 1, 1), 0);
        assert_eq!(fk_area_truncate_tail(2, 0, 1), 1);
        assert_eq!(fk_area_truncate_tail(2, 0, 0), 0);
    }

    #[test]
    fn partial_tail_and_code_overlap_respect_backing_offset() {
        let area = Range::default();
        fk_area_set_start(&area, 2 * PAGE);
        fk_area_set_end(&area, 6 * PAGE);
        fk_area_set(&area, PERMS as u32, EXEC);
        fk_area_set(&area, OFFSET as u32, PAGE);
        fk_area_set(&area, PGOFF as u32, 1);
        fk_area_set(&area, FLAGS as u32, PRIVATE);
        let mut plan = Truncate::default();
        assert_eq!(fk_area_truncate(&area, 2 * PAGE + 5, &mut plan), 1);
        assert_eq!(
            (
                plan.from,
                plan.length,
                plan.tail,
                plan.tail_index,
                plan.tail_action
            ),
            (4 * PAGE, 2 * PAGE, 3 * PAGE, 2, 2)
        );
        let (mut guest, mut n) = (0, 0);
        assert_eq!(fk_area_code_range(&area, 4094, 8, &mut guest, &mut n), 1);
        assert_eq!((guest, n), (2 * PAGE, 6));
    }
}
