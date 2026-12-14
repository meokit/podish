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
