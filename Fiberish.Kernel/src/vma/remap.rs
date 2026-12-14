//! mremap uses a single read-side snapshot for coverage, source
//! compatibility, extension, relocation and the lock/capacity budgets.
//! Driver and MMU effects are run under the calling address space owner.
use super::*;
use crate::mm_syscall::{fk_mm_remap_action, fk_mm_remap_plan, fk_mm_remap_source, RemapPlan};
const EFAULT: i32 = -14;
const ENOMEM: i32 = -12;
const EINVAL: i32 = -22;
const GROW: u32 = 3;
const APPEND: u32 = 4;
const MOVE: u32 = 5;
const FIXED: u32 = 6;

#[repr(C)]
#[derive(Default)]
pub struct Request {
    addr: u64,
    old: u64,
    new: u64,
    target: u64,
    limit: u64,
    min: u64,
    lock_limit: u64,
    flags: i32,
    max_maps: i32,
}
#[repr(C)]
#[derive(Default)]
pub struct Plan {
    addr: u64,
    old: u64,
    new: u64,
    grow: u64,
    copy: u64,
    target: u64,
    generation: u64,
    first: i32,
    after: i32,
    action: u32,
    lock_tail: i32,
    fallback: i32,
}
#[repr(C)]
#[derive(Default)]
pub struct Piece {
    source: u64,
    target: u64,
    len: u64,
}

fn compatible(a: &Range, b: &Range) -> bool {
    let required = PRIVATE | 0x20;
    let left = a.labels.lock().unwrap()[0].clone();
    let right = b.labels.lock().unwrap()[0].clone();
    left.as_deref().unwrap_or_default() == right.as_deref().unwrap_or_default()
        && a.field(FLAGS) & required == required
        && a.field(ZERO_START) >= a.field(ZERO_END)
        && b.field(ZERO_START) >= b.field(ZERO_END)
        && a.end() == b.start()
        && a.field(PGOFF).checked_add((a.end() - a.start()) / PAGE) == Some(b.field(PGOFF))
        && [
            PERMS,
            FLAGS,
            DONT_FORK,
            WIPE_ON_FORK,
            LOCK_ON_FAULT,
            GROW_LIMIT,
            9,
        ]
        .iter()
        .all(|&f| a.field(f) == b.field(f))
}

#[no_mangle]
pub extern "C" fn fk_vm_remap_begin(index: &Index, r: &Request, out: &mut Plan) -> i32 {
    let mut aligned = RemapPlan {
        old_len: 0,
        new_len: 0,
        may_move: 0,
        fixed: 0,
    };
    let rc = unsafe {
        fk_mm_remap_plan(
            r.addr,
            r.old,
            r.new,
            r.flags,
            r.target,
            r.limit,
            r.min,
            &mut aligned,
        )
    };
    if rc != 0 {
        return rc;
    }
    let old = aligned.old_len;
    let new = aligned.new_len;
    let end = r.addr + old;
    let entries = index.entries.read().unwrap();
    let first = entries.partition_point(|v| v.end() <= r.addr);
    let Some(head) = entries.get(first).filter(|v| v.start() <= r.addr) else {
        return EFAULT;
    };
    let rc = fk_mm_remap_source(old, i32::from(head.field(FLAGS) & SHARED != 0));
    if rc != 0 {
        return rc;
    }
    let mut after = first + 1;
    while entries[after - 1].end() < end {
        if !entries
            .get(after)
            .is_some_and(|next| compatible(&entries[after - 1], next))
        {
            return EFAULT;
        }
        after += 1;
    }
    let tail = &entries[after - 1];
    let mut action = fk_mm_remap_action(aligned.fixed, old, new) as u32;
    let grow = new.saturating_sub(old);
    let mut fallback = 0;
    if action == GROW {
        let extra = 1 + usize::from(r.addr > head.start() && end < head.end());
        if aligned.may_move == 0 || entries.len() + extra > r.max_maps.max(0) as usize {
            fallback = ENOMEM;
        }
        let in_place = aligned.fixed == 0
            && new <= r.limit - r.addr
            && tail.end() == end
            && entries
                .get(after)
                .is_none_or(|next| next.start() >= end + grow);
        if !in_place {
            if fallback != 0 {
                return fallback;
            }
            action = if aligned.fixed != 0 { FIXED } else { MOVE };
        } else if r.addr > tail.start() {
            action = APPEND;
        }
        if grow != 0 && head.field(FLAGS) & LOCKED != 0 && r.lock_limit != u64::MAX {
            let used = entries
                .iter()
                .filter(|v| v.field(FLAGS) & LOCKED != 0)
                .fold(0u64, |n, v| n.saturating_add(v.end() - v.start()));
            if grow > r.lock_limit.saturating_sub(used) {
                return ENOMEM;
            }
        }
        if head
            .field(PGOFF)
            .checked_add((r.addr - head.start()) / PAGE)
            .and_then(|n| n.checked_add(new / PAGE))
            .is_none_or(|last| last > u32::MAX as u64)
        {
            return ENOMEM;
        }
    }
    *out = Plan {
        addr: r.addr,
        old,
        new,
        grow,
        copy: old.min(new),
        target: r.target,
        generation: fk_vm_generation(index),
        first: first as i32,
        after: after as i32,
        action,
        lock_tail: i32::from(
            grow != 0 && tail.field(FLAGS) & LOCKED != 0 && tail.field(LOCK_ON_FAULT) == 0,
        ),
        fallback,
    };
    0
}

#[no_mangle]
pub extern "C" fn fk_vm_remap_identity(file: i32, same_mapping: i32, same_anon: i32) -> i32 {
    if file != 0 || same_mapping == 0 || same_anon == 0 {
        EFAULT
    } else {
        0
    }
}
#[no_mangle]
pub extern "C" fn fk_vm_remap_extend(index: &Index, plan: &Plan, tail: &Range) -> i32 {
    let mut entries = index.entries.write().unwrap();
    if plan.action != GROW
        || fk_vm_generation(index) != plan.generation
        || !entries
            .get_mut((plan.after - 1) as usize)
            .is_some_and(|v| std::ptr::eq(v.as_ref(), tail))
        || tail.end() != plan.addr + plan.old
    {
        return -11;
    }
    fk_area_set_end(tail, plan.addr + plan.new);
    0
}
#[no_mangle]
pub extern "C" fn fk_vm_remap_retry(plan: &Plan, rc: i32) -> i32 {
    if rc == ENOMEM && plan.fallback == 0 {
        1
    } else {
        rc
    }
}
#[no_mangle]
pub extern "C" fn fk_vm_remap_piece(plan: &Plan, src: &Range, base: u64, out: &mut Piece) -> i32 {
    let start = plan.addr.max(src.start());
    let end = (plan.addr + plan.copy).min(src.end());
    if end <= start {
        return 0;
    }
    *out = Piece {
        source: start,
        target: base + (start - plan.addr),
        len: end - start,
    };
    1
}
#[no_mangle]
pub extern "C" fn fk_area_remap_inherit(src: &Range, dst: &Range, start: u64, file: i32) {
    mapping::copy_labels(src, dst);
    if file == 0 {
        fk_area_set(
            dst,
            PGOFF as u32,
            src.field(PGOFF) + (start - src.start()) / PAGE,
        );
    }
    for field in [DONT_FORK, WIPE_ON_FORK, LOCK_ON_FAULT, GROW_LIMIT, 9] {
        fk_area_set(dst, field as u32, src.field(field));
    }
}
#[no_mangle]
pub extern "C" fn fk_vm_remap_file(
    index: &Index,
    start: u64,
    size: u64,
    prot: u32,
    flags: u32,
    limit: u64,
    offset: u64,
    out: &mut syscall::Window,
) -> i32 {
    if size == 0
        || !(start | size).is_multiple_of(PAGE)
        || prot != 0
        || flags != 0
        || start >= limit
        || size > limit - start
    {
        return EINVAL;
    }
    let mut first = 0;
    let mut after = 0;
    if window(index, start, start + size, &mut first, &mut after, true) == 0 {
        return ENOMEM;
    }
    let entries = index.entries.read().unwrap();
    if entries
        .range(first as usize..after as usize)
        .any(|v| v.field(FLAGS) & SHARED == 0)
    {
        return EINVAL;
    }
    let Some(off) = offset
        .checked_mul(PAGE)
        .filter(|&n| n.checked_add(size).is_some_and(|v| v <= i64::MAX as u64))
    else {
        return EINVAL;
    };
    out.first = first;
    out.after = after;
    out.start = off;
    0
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn growth_and_move_respect_generation_coverage_and_budgets() {
        let index = Index::default();
        let a = Arc::new(Range::default());
        fk_area_set_start(&a, PAGE);
        fk_area_set_end(&a, PAGE * 3);
        fk_area_set(&a, FLAGS as u32, PRIVATE | LOCKED | 0x20);
        unsafe {
            fk_vm_put(&index, 0, Arc::as_ptr(&a), 0);
        }
        let mut r = Request {
            addr: PAGE,
            old: PAGE * 2,
            new: PAGE * 3,
            limit: PAGE * 12,
            lock_limit: PAGE * 2,
            max_maps: 3,
            ..Default::default()
        };
        let mut p = Plan::default();
        assert_eq!(fk_vm_remap_begin(&index, &r, &mut p), ENOMEM);
        r.lock_limit = PAGE * 3;
        assert_eq!(fk_vm_remap_begin(&index, &r, &mut p), 0);
        assert_eq!(p.action, GROW);
        fk_area_set(&a, PERMS as u32, READ);
        assert_eq!(fk_vm_remap_extend(&index, &p, &a), -11);
        assert_eq!(fk_vm_remap_begin(&index, &r, &mut p), 0);
        assert_eq!(fk_vm_remap_extend(&index, &p, &a), 0);
        assert_eq!(a.end(), PAGE * 4);
        r.flags = 3;
        r.target = PAGE * 6;
        r.new = PAGE * 2;
        assert_eq!(fk_vm_remap_begin(&index, &r, &mut p), 0);
        assert_eq!(p.action, FIXED);
        r.old = PAGE * 5;
        assert_eq!(fk_vm_remap_begin(&index, &r, &mut p), EFAULT);
    }
}
