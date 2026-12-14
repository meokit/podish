//! Prepare detached mappings before acquiring a file, shmem or zero object.
//! Caller owns the VM while attaching the backing. Publication rejects a plan
//! if a reentrant host operation has edited the address space in the meantime.
use super::*;

const GROW_DOWN: u64 = 0x100;
const FIXED: u64 = 0x10 | 0x100000;
const HIGH: u64 = 1 << 32;
const MIN: u64 = 0x10000;
const NO_MEMORY: i32 = -12;
const OVERLAP: i32 = -17;
const INVALID: i32 = -22;

#[repr(C)]
pub struct Layout {
    task_size: u64,
    low_base: u64,
    android: i32,
    max_maps: i32,
}

fn choose(entries: &VecDeque<Arc<Range>>, layout: &Layout, size: u64) -> u64 {
    if size == 0 {
        return 0;
    }
    let top = layout.low_base.min(layout.task_size);
    let low = (top, MIN);
    let high = (layout.task_size, HIGH);
    // ART's boot image and adjacent heap reservation are preferred last.
    let windows = if layout.android != 0 && layout.task_size > HIGH {
        [(top, 0x80000000), (top.min(0x6f000000), MIN), high, low]
    } else {
        [low, high, (0, 0), (0, 0)]
    };
    for (upper, lower) in windows {
        if upper <= lower || upper - lower < size {
            continue;
        }
        let addr = gap(entries, upper, lower, size, !(PAGE - 1));
        if addr != 0 {
            return addr;
        }
    }
    0
}

#[no_mangle]
pub extern "C" fn fk_vm_choose(index: &Index, layout: &Layout, size: u64) -> u64 {
    choose(&index.entries.read().unwrap(), layout, size)
}

#[repr(C)]
#[derive(Default)]
pub struct MapPlan {
    start: u64,
    end: u64,
    generation: u64,
    slot: i32,
    backing: i32,
}

#[no_mangle]
pub extern "C" fn fk_vm_prepare_map(
    index: &Index,
    layout: &Layout,
    area: &Range,
    hint: u64,
    length: u64,
    perms: u32,
    flags: u32,
    offset: i64,
    file: i32,
    out: &mut MapPlan,
) -> i32 {
    if !hint.is_multiple_of(PAGE) || length == 0 {
        return INVALID;
    }
    let Some(len) = length.checked_add(PAGE - 1).map(|v| v & !(PAGE - 1)) else {
        return NO_MEMORY;
    };
    let entries = index.entries.read().unwrap();
    if entries.len() >= layout.max_maps.max(0) as usize {
        return NO_MEMORY;
    }
    let flags = u64::from(flags);
    let mut start = hint;
    if hint != 0 {
        let Some(end) = hint.checked_add(len).filter(|&end| end <= layout.task_size) else {
            return NO_MEMORY;
        };
        let at = entries.partition_point(|v| v.end() <= hint);
        if entries.get(at).is_some_and(|v| v.start() < end) {
            if flags & FIXED != 0 {
                return OVERLAP;
            }
            start = 0;
        }
    }
    if start == 0 {
        start = choose(&entries, layout, len);
    }
    if start == 0 {
        return NO_MEMORY;
    }
    let end = start + len;
    let slot = entries.partition_point(|v| v.start() < start) as i32;
    let backing = if file != 0 {
        3
    } else if flags & SHARED != 0 {
        2
    } else if flags & PRIVATE != 0 {
        1
    } else {
        0
    };
    let base = if file != 0 {
        let Ok(offset) = u64::try_from(offset) else {
            return NO_MEMORY;
        };
        offset / PAGE
    } else if flags & GROW_DOWN != 0 && backing != 0 {
        start / PAGE
    } else {
        0
    };
    if base
        .checked_add(len / PAGE)
        .is_none_or(|v| v > u32::MAX as u64)
    {
        return NO_MEMORY;
    }
    // The incoming range is detached. No readers can observe initialization.
    fk_area_set_start(area, start);
    fk_area_set_end(area, end);
    for (field, value) in [
        (PERMS, u64::from(perms)),
        (FLAGS, flags),
        (OFFSET, offset as u64),
        (PGOFF, base),
    ] {
        fk_area_set(area, field as u32, value);
    }
    *out = MapPlan {
        start,
        end,
        generation: fk_vm_generation(index),
        slot,
        backing,
    };
    0
}

#[no_mangle]
pub unsafe extern "C" fn fk_vm_publish_map(
    index: &Index,
    plan: &MapPlan,
    ptr: *const Range,
) -> i32 {
    let mut entries = index.entries.write().unwrap();
    let slot = plan.slot as usize;
    if fk_vm_generation(index) != plan.generation
        || slot > entries.len()
        || (*ptr).start() != plan.start
        || (*ptr).end() != plan.end
        || slot > 0 && entries[slot - 1].end() > plan.start
        || entries.get(slot).is_some_and(|a| a.start() < plan.end)
    {
        return 0;
    }
    Arc::increment_strong_count(ptr);
    let range = Arc::from_raw(ptr);
    range.register(&index.generation);
    entries.insert(slot, range);
    index.generation.fetch_add(1, Ordering::Release);
    1
}

#[no_mangle]
pub extern "C" fn fk_vm_inherited_count(index: &Index) -> i32 {
    index
        .entries
        .read()
        .unwrap()
        .iter()
        .filter(|r| r.field(DONT_FORK) == 0)
        .count() as i32
}

pub(super) fn copy_labels(area: &Range, child: &Range) {
    let labels = area.labels.lock().unwrap().clone();
    {
        let mut target = child.labels.lock().unwrap();
        if *target != labels {
            *target = labels;
            drop(target);
            child.changed();
        }
    }
}

#[no_mangle]
pub extern "C" fn fk_area_copy(area: &Range, child: &Range, fork: i32) -> i32 {
    if fork != 0 && area.field(DONT_FORK) != 0 {
        return 0;
    }
    copy_labels(area, child);
    fk_area_set_start(child, area.start());
    fk_area_set_end(child, area.end());
    for i in 0..METADATA_COUNT {
        let value = match (fork != 0, i) {
            (true, FLAGS) => area.field(FLAGS) & !LOCKED,
            (true, LOCK_ON_FAULT) => 0,
            _ => area.field(i),
        };
        fk_area_set(child, i as u32, value);
    }
    if fork != 0 && area.field(WIPE_ON_FORK) != 0 {
        2
    } else {
        1
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn layout() -> Layout {
        Layout {
            task_size: HIGH * 2,
            low_base: 0x90000000,
            android: 1,
            max_maps: 4,
        }
    }

    #[test]
    fn hint_fallback_stale_plan_and_fork() {
        let index = Index::default();
        let first = Arc::new(Range::default());
        let second = Arc::new(Range::default());
        let mut plan = MapPlan::default();
        let l = layout();
        let addr = 0x80000000;
        assert_eq!(
            fk_vm_prepare_map(
                &index,
                &l,
                &first,
                addr,
                3,
                3,
                (SHARED | LOCKED) as u32,
                0,
                0,
                &mut plan
            ),
            0
        );
        assert_eq!((plan.start, plan.end, plan.backing), (addr, addr + PAGE, 2));
        assert_eq!(
            unsafe { fk_vm_publish_map(&index, &plan, Arc::as_ptr(&first)) },
            1
        );
        assert_eq!(
            fk_vm_prepare_map(
                &index,
                &l,
                &second,
                addr,
                PAGE,
                3,
                FIXED as u32,
                0,
                0,
                &mut plan
            ),
            OVERLAP
        );
        assert_eq!(second.start(), 0);
        assert_eq!(
            fk_vm_prepare_map(
                &index,
                &l,
                &second,
                addr,
                PAGE,
                3,
                PRIVATE as u32,
                8192,
                1,
                &mut plan
            ),
            0
        );
        assert_eq!(
            (plan.start, plan.backing, second.field(PGOFF)),
            (l.low_base - PAGE, 3, 2)
        );
        fk_area_set(&first, WIPE_ON_FORK as u32, 1);
        assert_eq!(
            unsafe { fk_vm_publish_map(&index, &plan, Arc::as_ptr(&second)) },
            0
        );
        assert_eq!(fk_vm_find(&index, plan.start), -1);
        let child = Range::default();
        assert_eq!(fk_area_copy(&first, &child, 1), 2);
        assert_eq!(child.field(FLAGS), SHARED);
        assert_eq!(first.field(FLAGS), SHARED | LOCKED);
        fk_area_set(&first, DONT_FORK as u32, 1);
        assert_eq!(fk_area_copy(&first, &child, 1), 0);
        assert_eq!(fk_vm_inherited_count(&index), 0);
    }
    #[test]
    fn android_holes_and_overflow_are_checked_before_mutation() {
        let l = layout();
        let index = Index::default();
        assert_eq!(fk_vm_choose(&index, &l, 0x20000000), 0x4f000000);
        assert_eq!(
            fk_vm_choose(&index, &l, 0x70000000),
            l.task_size - 0x70000000
        );
        let area = Range::default();
        let mut plan = MapPlan::default();
        for (hint, size, off) in [
            (0, u64::MAX, 0),
            (u64::MAX - PAGE + 1, PAGE, 0),
            (0, PAGE, i64::MAX),
        ] {
            assert_eq!(
                fk_vm_prepare_map(&index, &l, &area, hint, size, 3, 2, off, 1, &mut plan),
                NO_MEMORY
            );
            assert_eq!(area.start(), 0);
        }
    }
}
