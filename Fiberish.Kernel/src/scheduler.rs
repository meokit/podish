//! One run queue per scheduler. The owner serializes admission, selection and
//! removal. Only root slots cross the ABI, never managed pointers or TIDs.
use crate::task::Task;
use std::cmp::Reverse;
use std::collections::VecDeque;
use std::sync::{
    atomic::{AtomicI32, Ordering},
    Arc,
};

#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct Candidate {
    generation: u64,
    order: i64,
    since: i64,
    allowed: u64,
    rank: i32,
    slot: i32,
    cpu: i32,
    sequence: i32,
}

struct Placement {
    occupied: u64,
    slots: [usize; 64],
}

impl Placement {
    // Follow an augmenting path to move a flexible higher-priority thread,
    // never evicting one to run a lower-priority thread.
    fn place(&mut self, items: &mut [Candidate], index: usize, seen: &mut u64) -> bool {
        let options = items[index].allowed;
        while options & !*seen != 0 {
            let free = options & !self.occupied;
            let cpu = if free != 0 { free } else { options & !*seen }.trailing_zeros() as usize;
            let bit = 1u64 << cpu;
            *seen |= bit;
            if self.occupied & bit != 0 && !self.place(items, self.slots[cpu], seen) {
                continue;
            }
            self.slots[cpu] = index;
            self.occupied |= bit;
            items[index].cpu = cpu as i32;
            return true;
        }
        false
    }
}

fn plan(items: &mut [Candidate], now: i64, cpus: u32) {
    for item in items.iter_mut() {
        item.cpu = -1;
        if item.rank < 100 && now.saturating_sub(item.since) >= 100 {
            item.rank = 99;
        }
    }
    items.sort_unstable_by_key(|c| (Reverse(c.rank), c.order, c.sequence));
    if cpus <= 1 || cpus > 64 {
        return;
    }
    let mut placement = Placement {
        occupied: 0,
        slots: [0; 64],
    };
    let mask = u64::MAX >> (64 - cpus);
    for i in 0..items.len() {
        if placement.occupied == mask {
            break;
        }
        if items[i].allowed != 0 {
            items[i].allowed &= mask;
            placement.place(items, i, &mut 0);
        }
    }
    // Keep both the scheduled and deferred groups in priority order.
    items.sort_unstable_by_key(|c| (c.cpu < 0, Reverse(c.rank), c.order, c.sequence));
}

// Keep order separate from token ownership. A detached task's TID and
// managed root may be recycled independently of outstanding observations.
struct ReadyToken {
    generation: u64,
    membership: Arc<AtomicI32>,
}

impl Drop for ReadyToken {
    fn drop(&mut self) {
        self.membership.store(-1, Ordering::Release);
    }
}

#[derive(Default)]
pub struct ReadyQueue {
    slots: VecDeque<i32>,
    tokens: Vec<Option<ReadyToken>>,
    free: Vec<i32>,
    last_generation: u64,
}

impl ReadyQueue {
    fn push(&mut self, membership: &Arc<AtomicI32>) -> i32 {
        let Some(generation) = self.last_generation.checked_add(1) else {
            return -1;
        };
        let slot = match self.free.last() {
            Some(&slot) => slot,
            None => match i32::try_from(self.tokens.len()) {
                Ok(slot) => slot,
                Err(_) => return -1,
            },
        };
        // Only one queue can admit this exact task, including across schedulers.
        if membership
            .compare_exchange(-1, slot, Ordering::AcqRel, Ordering::Acquire)
            .is_err()
        {
            return -1;
        }
        if self.free.pop().is_none() {
            self.tokens.push(None);
        }
        self.last_generation = generation;
        self.tokens[slot as usize] = Some(ReadyToken {
            generation,
            membership: membership.clone(),
        });
        self.slots.push_back(slot);
        slot
    }

    fn generation(&self, slot: i32) -> u64 {
        self.tokens[slot as usize].as_ref().unwrap().generation
    }
}

#[no_mangle]
pub extern "C" fn fk_ready_new() -> *mut ReadyQueue {
    Box::into_raw(Box::default())
}

#[no_mangle]
pub unsafe extern "C" fn fk_ready_drop(queue: *mut ReadyQueue) {
    drop(Box::from_raw(queue));
}

#[no_mangle]
pub extern "C" fn fk_ready_clear(queue: &mut ReadyQueue) {
    queue.slots.clear();
    queue.tokens.clear();
    queue.free.clear();
}

#[no_mangle]
pub extern "C" fn fk_ready_push(queue: &mut ReadyQueue, task: &Task) -> i32 {
    queue.push(&task.ready_slot)
}

#[no_mangle]
pub extern "C" fn fk_ready_pop(queue: &mut ReadyQueue) -> i32 {
    let Some(slot) = queue.slots.pop_front() else {
        return -1;
    };
    queue.tokens[slot as usize] = None;
    queue.free.push(slot);
    slot
}

// The scheduler lends its reusable scratch buffer for a single call. It
// resolves the slots and supplies current priorities, masks and wait ages.
#[no_mangle]
pub unsafe extern "C" fn fk_ready_snapshot(
    queue: &ReadyQueue,
    ptr: *mut Candidate,
    count: usize,
) -> bool {
    if count == 0 || count != queue.slots.len() {
        return false;
    }
    let items = std::slice::from_raw_parts_mut(ptr, count);
    for (item, &slot) in items.iter_mut().zip(&queue.slots) {
        item.slot = slot;
        item.generation = queue.generation(slot);
    }
    true
}

#[no_mangle]
pub unsafe extern "C" fn fk_ready_order(
    queue: &mut ReadyQueue,
    ptr: *mut Candidate,
    count: usize,
    now: i64,
    cpus: u32,
) -> bool {
    if count == 0 || count != queue.slots.len() {
        return false;
    }
    let items = std::slice::from_raw_parts_mut(ptr, count);
    for (i, (item, &slot)) in items.iter_mut().zip(&queue.slots).enumerate() {
        if item.slot != slot || item.generation != queue.generation(slot) {
            return false;
        }
        // Slot reuse must never influence equal-rank FIFO order.
        item.sequence = i as i32;
    }
    plan(items, now, cpus);
    for (slot, item) in queue.slots.iter_mut().zip(items) {
        *slot = item.slot;
    }
    true
}

// The mixed/i386 collectors validate address-space compatibility on the
// host. Remove their ascending positions in one pass without rotating all
// skipped tasks across the FFI boundary. On success return the freed slots
// in the same buffer. No mutations on a malformed selection.
#[no_mangle]
pub unsafe extern "C" fn fk_ready_take(
    queue: &mut ReadyQueue,
    ptr: *mut i32,
    count: usize,
) -> bool {
    if count == 0 || count > queue.slots.len() {
        return false;
    }
    let positions = std::slice::from_raw_parts_mut(ptr, count);
    if positions[0] < 0
        || positions[count - 1] as usize >= queue.slots.len()
        || positions.windows(2).any(|pair| pair[0] >= pair[1])
    {
        return false;
    }
    let mut selected = 0;
    let mut index = 0;
    queue.slots.retain(|&slot| {
        let take = positions.get(selected) == Some(&index);
        if take {
            positions[selected] = slot;
            queue.tokens[slot as usize] = None;
            queue.free.push(slot);
            selected += 1;
        }
        index += 1;
        !take
    });
    true
}

#[repr(C)]
pub struct Edge {
    waiter: usize,
    owner: usize,
}

#[no_mangle]
pub unsafe extern "C" fn fk_inherit(ranks: *mut i32, count: usize, edges: *const Edge, len: usize) {
    if count == 0 || len == 0 {
        return;
    }
    let ranks = std::slice::from_raw_parts_mut(ranks, count);
    let edges = std::slice::from_raw_parts(edges, len);
    for _ in 0..count {
        let mut changed = false;
        for edge in edges {
            if ranks[edge.waiter] > ranks[edge.owner] {
                ranks[edge.owner] = ranks[edge.waiter];
                changed = true;
            }
        }
        if !changed {
            break;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn push(queue: &mut ReadyQueue) -> i32 {
        queue.push(&Arc::new(AtomicI32::new(-1)))
    }

    #[test]
    fn membership_lasts_until_release_and_stale_snapshots_cannot_match_recycled_slots() {
        use crate::task::{fk_task_new, fk_task_ready_slot, Process};
        let process = Process::default();
        let new_task = || unsafe { Box::from_raw(fk_task_new(&process, 17)) };
        let task = new_task();
        let replacement = new_task();
        let mut a = ReadyQueue::default();
        let mut b = ReadyQueue::default();
        assert_eq!(fk_ready_push(&mut a, &task), 0);
        assert_eq!(fk_ready_push(&mut a, &task), -1);
        assert_eq!(fk_ready_push(&mut b, &task), -1);
        assert_eq!(fk_task_ready_slot(&task), 0);
        let mut snapshot = Candidate::default();
        unsafe { assert!(fk_ready_snapshot(&a, &mut snapshot, 1)) };
        assert_eq!(fk_ready_pop(&mut a), 0);
        assert_eq!(fk_task_ready_slot(&task), -1);
        assert_eq!(fk_ready_push(&mut a, &replacement), 0);
        unsafe { assert!(!fk_ready_order(&mut a, &mut snapshot, 1, 0, 1)) };
        fk_ready_clear(&mut a);
        assert_eq!(fk_task_ready_slot(&replacement), -1);
        assert_eq!(fk_ready_push(&mut a, &task), 0);
        unsafe { assert!(!fk_ready_order(&mut a, &mut snapshot, 1, 0, 1)) };
        drop(a);
        assert_eq!(fk_task_ready_slot(&task), -1);
        assert_eq!(fk_ready_push(&mut b, &task), 0);
        drop(task);
        assert_eq!(fk_ready_pop(&mut b), 0);
    }

    #[test]
    fn simultaneous_admission_has_one_owner() {
        let membership = Arc::new(AtomicI32::new(-1));
        let start = std::sync::Barrier::new(4);
        let mut queues = std::thread::scope(|scope| {
            let workers: Vec<_> = (0..4)
                .map(|_| {
                    scope.spawn(|| {
                        let mut queue = ReadyQueue::default();
                        start.wait();
                        queue.push(&membership);
                        queue
                    })
                })
                .collect();
            workers
                .into_iter()
                .map(|w| w.join().unwrap())
                .collect::<Vec<_>>()
        });
        assert_eq!(queues.iter().map(|q| q.slots.len()).sum::<usize>(), 1);
        let q = queues.iter_mut().find(|q| !q.slots.is_empty()).unwrap();
        let mut pos = 0;
        unsafe { assert!(fk_ready_take(q, &mut pos, 1)) };
        assert_eq!(membership.load(Ordering::Acquire), -1);
    }

    #[test]
    fn pinned_candidate_can_relocate_but_not_displace() {
        let mut items = [Candidate::default(); 4];
        for (i, x) in items.iter_mut().enumerate() {
            x.sequence = i as i32;
            x.allowed = [3, 1, 1, 2][i];
            x.rank = [103, 102, 101, 3][i];
        }
        plan(&mut items, 101, 2);
        assert_eq!(items.map(|x| x.cpu), [1, 0, -1, -1]);
        assert_eq!(items[3].rank, 99);
    }
    #[test]
    fn fifo_is_per_scheduler_and_independent_of_slot_reuse() {
        let mut a = ReadyQueue::default();
        let mut b = ReadyQueue::default();
        for queue in [&mut a, &mut b] {
            for i in 0..4 {
                assert_eq!(push(queue), i);
            }
        }
        assert_eq!(fk_ready_pop(&mut a), 0);
        assert_eq!(push(&mut a), 0);
        let mut items = [Candidate::default(); 4];
        unsafe {
            assert!(fk_ready_snapshot(&a, items.as_mut_ptr(), 4));
            assert_eq!(items.map(|c| c.slot), [1, 2, 3, 0]);
            items[2].rank = 101;
            assert!(fk_ready_order(&mut a, items.as_mut_ptr(), 4, 0, 1));
            assert_eq!(items.map(|c| c.slot), [3, 1, 2, 0]);
        }
        for (i, slot) in [3, 1, 2, 0].into_iter().enumerate() {
            assert_eq!(fk_ready_pop(&mut a), slot);
            assert_eq!(fk_ready_pop(&mut b), i as i32);
        }
        assert_eq!(fk_ready_pop(&mut b), -1);
        fk_ready_clear(&mut a);
        assert_eq!(push(&mut a), 0);
    }

    #[test]
    fn take_validates_before_releasing_and_preserves_skipped_tasks() {
        let mut queue = ReadyQueue::default();
        for _ in 0..6 {
            push(&mut queue);
        }
        for mut invalid in [[0, 0], [-1, 2], [1, 6], [2, 1]] {
            unsafe { assert!(!fk_ready_take(&mut queue, invalid.as_mut_ptr(), 2)) };
        }
        assert_eq!(fk_ready_pop(&mut queue), 0);
        let mut selected = [0, 2, 4];
        unsafe { assert!(fk_ready_take(&mut queue, selected.as_mut_ptr(), 3)) };
        assert_eq!(selected, [1, 3, 5]);
        assert_eq!(fk_ready_pop(&mut queue), 2);
        assert_eq!(fk_ready_pop(&mut queue), 4);
        assert_eq!(fk_ready_pop(&mut queue), -1);
        let mut slots = [0; 7];
        for slot in &mut slots {
            *slot = push(&mut queue);
        }
        slots.sort_unstable();
        assert_eq!(slots, [0, 1, 2, 3, 4, 5, 6]);
    }

    #[test]
    fn priority_cycles_converge() {
        let mut ranks = [9, 0, 110];
        let edges = [
            Edge {
                waiter: 0,
                owner: 1,
            },
            Edge {
                waiter: 1,
                owner: 0,
            },
            Edge {
                waiter: 2,
                owner: 1,
            },
        ];
        unsafe {
            fk_inherit(ranks.as_mut_ptr(), 3, edges.as_ptr(), 3);
        }
        assert_eq!(ranks, [110; 3]);
    }
}
