//! A program break belongs to an address space. A second syscall interface
//! over a shared MM must never overwrite the active heap with a copied value.
use super::*;
use crate::mm_syscall::fk_mm_brk_plan;

#[derive(Default)]
pub(super) struct Heap {
    base: u64,
    current: u64,
    initialized: bool,
}

#[no_mangle]
pub extern "C" fn fk_vm_heap(index: &Index, op: i32, value: u64, base: u64) -> u64 {
    let mut heap = index.heap.lock().unwrap();
    match op {
        1 => return heap.base,
        2 => heap.current = value,
        3 if !heap.initialized => {
            heap.base = base;
            heap.current = value;
            heap.initialized = true;
        }
        _ => (),
    }
    heap.current
}
#[derive(Default)]
#[repr(C)]
pub struct HeapPlan {
    start: u64,
    end: u64,
    current: u64,
    flags: u32,
    lock: i32,
}
#[no_mangle]
pub extern "C" fn fk_vm_heap_plan(
    index: &Index,
    value: u64,
    task: u64,
    lock_limit: u64,
    out: &mut HeapPlan,
) -> i32 {
    let heap = index.heap.lock().unwrap();
    let mut plan = HeapPlan {
        current: heap.current,
        flags: 0x100022,
        ..Default::default()
    };
    let mut action = unsafe {
        fk_mm_brk_plan(
            value,
            heap.current,
            heap.base,
            task,
            &mut plan.start,
            &mut plan.end,
        )
    };
    drop(heap);
    if action != 0 && plan.start == plan.end {
        action = 3;
    }
    let future = index.future.load(Ordering::Acquire);
    if action == 1 && future & 1 != 0 {
        let bytes = pin::fk_vm_bytes(index, 0, u64::MAX, 1) as u64;
        if plan.end - plan.start > lock_limit.saturating_sub(bytes) {
            action = 0;
        }
        plan.flags |= LOCKED as u32;
        plan.lock = if future & 2 != 0 { 2 } else { 1 };
    }
    *out = plan;
    action
}

#[repr(C)]
#[derive(Default)]
pub struct Layout32 {
    max: u64,
    top: u64,
    floor: u64,
    mmap: u64,
    legacy: u64,
    pie: u64,
    interpreter: u64,
    vdso: u64,
    stack_random: u64,
    mmap_random: u64,
    guard: u64,
}
#[no_mangle]
pub extern "C" fn fk_compat_layout(
    task: u64,
    min: u64,
    limit: u64,
    stack_seed: u32,
    mmap_seed: u32,
    out: &mut Layout32,
) -> i32 {
    if task < 0x10000000 || min > task - 3 * PAGE || task > u32::MAX as u64 {
        return 0;
    }
    let down = |v: u64| v & !(PAGE - 1);
    let up = |v: u64| v.div_ceil(PAGE) * PAGE;
    let max = down(task - 2 * PAGE);
    let vdso = down(task - PAGE);
    let guard = 256 * PAGE;
    let stack_random = u64::from(stack_seed & 0x7ff) * PAGE;
    let mmap_random = u64::from(mmap_seed & 0x7ff) * PAGE;
    let effective = up(limit.clamp(1, max - min));
    let top = down(max - stack_random);
    let floor = down(top.saturating_sub(effective)).max(min);
    let gap = (effective + guard + 2048 * PAGE).clamp(128 * 1024 * 1024, task / 6 * 5);
    let mmap = down(down(task - gap.min(task - min)).saturating_sub(mmap_random)).max(min);
    let legacy = up(task / 3);
    let pie = down(legacy + 0x01000000);
    let mut interpreter = down((pie + 0x02000000).max(mmap.saturating_sub(0x02000000)));
    if interpreter >= vdso {
        interpreter = down(vdso - 0x02000000);
    }
    if interpreter <= pie {
        interpreter = pie + PAGE;
    }
    *out = Layout32 {
        max,
        top,
        floor,
        mmap,
        legacy,
        pie,
        interpreter,
        vdso,
        stack_random,
        mmap_random,
        guard,
    };
    1
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn shared_heap_is_initialized_once_and_checks_future_locks() {
        let index = Index::default();
        fk_vm_heap(&index, 3, 0x11000, 0x10000);
        fk_vm_heap(&index, 2, 0x12000, 0);
        assert_eq!(fk_vm_heap(&index, 3, 0x10000, 0), 0x12000);
        assert_eq!(fk_vm_heap(&index, 1, 0, 0), 0x10000);
        let mut plan = HeapPlan::default();
        pin::fk_vm_pin_future(&index, 1, 1);
        assert_eq!(fk_vm_heap_plan(&index, 0x13000, 0x20000, 0, &mut plan), 0);
        assert_eq!(
            fk_vm_heap_plan(&index, 0x13000, 0x20000, PAGE, &mut plan),
            1
        );
        assert_eq!(plan.lock, 1);
        assert_eq!(fk_vm_heap_plan(&index, 0x11ffe, 0x20000, 0, &mut plan), 3);
    }
    #[test]
    fn layout_masks_seeds_and_clamps_unlimited_stack() {
        let mut out = Layout32::default();
        assert_eq!(
            fk_compat_layout(0xffffe000, 65536, u64::MAX, u32::MAX, 2048, &mut out),
            1
        );
        assert_eq!(out.floor, 65536);
        assert_eq!(out.stack_random, 2047 * PAGE);
        assert_eq!(out.mmap_random, 0);
        assert!(out.interpreter > out.pie && out.interpreter < out.vdso);
    }
}
