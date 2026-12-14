//! Growth is committed under the index write lock. As for splits, the owner
//! replaces rmap attachments before allowing execution to resume.
use super::*;

const GROW_DOWN: u64 = 0x100;
const FIXED_BITS: u64 = 0x10 | 0x100000;

#[expect(
    clippy::readonly_write_lock,
    reason = "exclude index readers during in-place range edits"
)]
#[no_mangle]
pub extern "C" fn fk_vm_expand_stack(index: &Index, addr: u64, min: u64) -> i32 {
    let page = addr & !(PAGE - 1);
    let entries = index.entries.write().unwrap();
    let slot = entries.partition_point(|a| a.start() <= page);
    let Some(area) = entries.get(slot) else {
        return -1;
    };
    let guard = if slot == 0 {
        min
    } else {
        entries[slot - 1].end().saturating_add(PAGE)
    };
    if area.field(FLAGS) & GROW_DOWN == 0 || page < guard || page < area.field(GROW_LIMIT) {
        return -1;
    }
    let delta = area.start() - page;
    let Some(offset) = area.field(PGOFF).checked_sub(delta / PAGE) else {
        return -1;
    };
    if !delta.is_multiple_of(PAGE) || offset > u32::MAX as u64 {
        return -1;
    }
    area.metadata[PGOFF].store(offset, Ordering::Release);
    area.start.store(page, Ordering::Release);
    area.changed();
    slot as i32
}

// Check the restored internal heap label under the index lock. A user
// anonymous label cannot turn an unrelated mapping into a heap candidate.
const HEAP: &[u16] = &[b'H' as u16, b'E' as u16, b'A' as u16, b'P' as u16];
#[expect(
    clippy::readonly_write_lock,
    reason = "exclude index readers during in-place range edits"
)]
#[no_mangle]
pub extern "C" fn fk_vm_extend_heap(
    index: &Index,
    heap: &Range,
    start: u64,
    end: u64,
    min: u64,
    flags: u64,
    on_fault: i32,
) -> i32 {
    if start >= end || start <= min {
        return 0;
    }
    let entries = index.entries.write().unwrap();
    let after = entries.partition_point(|a| a.start() < start);
    if after == 0
        || !std::ptr::eq(entries[after - 1].as_ref(), heap)
        || heap.end() != start
        || heap.labels.lock().unwrap()[0].as_deref() != Some(HEAP)
        || entries.get(after).is_some_and(|a| a.start() < end)
        || heap.field(PERMS) != (READ | WRITE)
        || (heap.field(FLAGS) ^ flags) & !FIXED_BITS != 0
        || heap.field(DONT_FORK) != 0
        || heap.field(WIPE_ON_FORK) != 0
        || heap.field(LOCK_ON_FAULT) != on_fault as u64
        || heap.field(GROW_LIMIT) != 0
        || heap
            .field(PGOFF)
            .checked_add((end - 1 - heap.start()) / PAGE)
            .is_none_or(|v| v > u32::MAX as u64)
    {
        return 0;
    }
    fk_area_set_end(heap, end);
    1
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn guard_offset_and_single_publication() {
        let index = Index::default();
        let heap = Arc::new(Range::default());
        let stack = Arc::new(Range::default());
        fk_area_set_start(&heap, PAGE);
        fk_area_set_end(&heap, 2 * PAGE);
        fk_area_set(&heap, PERMS as u32, READ | WRITE);
        fk_area_set_start(&stack, 8 * PAGE);
        fk_area_set_end(&stack, 10 * PAGE);
        fk_area_set(&stack, FLAGS as u32, GROW_DOWN);
        fk_area_set(&stack, PGOFF as u32, 5);
        unsafe {
            fk_vm_put(&index, 0, Arc::as_ptr(&heap), 0);
            fk_vm_put(&index, 1, Arc::as_ptr(&stack), 0);
        }
        assert_eq!(
            fk_vm_extend_heap(&index, &heap, 2 * PAGE, 4 * PAGE, PAGE, FIXED_BITS, 0),
            0
        );
        unsafe { fk_area_set_label(&heap, 0, HEAP.as_ptr(), 4) };
        let old = fk_vm_generation(&index);
        assert_eq!(fk_vm_expand_stack(&index, 2 * PAGE, PAGE), -1);
        assert_eq!(
            fk_vm_extend_heap(&index, &heap, 2 * PAGE, 9 * PAGE, PAGE, 0, 0),
            0
        );
        assert_eq!(fk_vm_generation(&index), old);
        assert_eq!(
            fk_vm_extend_heap(&index, &heap, 2 * PAGE, 4 * PAGE, PAGE, FIXED_BITS, 0),
            1
        );
        assert_eq!(fk_vm_expand_stack(&index, 4 * PAGE + 1, PAGE), -1);
        assert_eq!(fk_vm_expand_stack(&index, 5 * PAGE + 1, PAGE), 1);
        assert_eq!(stack.start(), 5 * PAGE);
        assert_eq!(stack.field(PGOFF), 2);
        assert_eq!(fk_vm_generation(&index), old + 2);
    }
}
