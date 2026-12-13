//! Native futex queues. The scheduler registers, wakes, transfers PI and cancels
//! waits. SMP lanes only probe, never dereference a managed waiter. No callbacks
//! or guest memory accesses are made under the table lock.
use std::collections::HashMap;
use std::sync::RwLock;

type Ticket = u64;

// Identity is a non-reused ID of a VMAManager or backing inode, never a host
// pointer. Preserve the full guest page number even for 32-bit native targets.
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub struct Key {
    owner: u64,
    page: u64,
    offset: u32,
    kind: u32,
}

#[derive(Default)]
struct Queue {
    first: Ticket,
    last: Ticket,
    count: i32,
}

struct Node {
    key: Key,
    mask: u32,
    prev: Ticket,
    next: Ticket,
}

#[derive(Default)]
struct State {
    queues: HashMap<Key, Queue>,
    // Intrusive links keep arbitrary cancellation O(1), including after requeue.
    nodes: HashMap<Ticket, Node>,
}

#[repr(C)]
#[derive(Default, Debug)]
pub struct Batch {
    count: i32,
    drained: i32,
    created: i32,
}

impl State {
    fn enqueue(&mut self, key: Key, id: Ticket, mask: u32) -> bool {
        let q = self.queues.entry(key).or_default();
        let prev = q.last;
        if prev == 0 {
            q.first = id;
        } else {
            self.nodes.get_mut(&prev).unwrap().next = id;
        }
        q.last = id;
        q.count += 1;
        self.nodes.insert(
            id,
            Node {
                key,
                mask,
                prev,
                next: 0,
            },
        );
        prev == 0
    }

    fn remove(&mut self, key: Key, id: Ticket) -> Option<bool> {
        if self.nodes.get(&id)?.key != key {
            return None;
        }
        let node = self.nodes.remove(&id).unwrap();
        let q = self.queues.get_mut(&key).unwrap();
        if node.prev == 0 {
            q.first = node.next;
        } else {
            self.nodes.get_mut(&node.prev).unwrap().next = node.next;
        }
        if node.next == 0 {
            q.last = node.prev;
        } else {
            self.nodes.get_mut(&node.next).unwrap().prev = node.prev;
        }
        q.count -= 1;
        let drained = q.count == 0;
        if drained {
            self.queues.remove(&key);
        }
        Some(drained)
    }

    fn first(&self, key: Key) -> Ticket {
        self.queues.get(&key).map_or(0, |q| q.first)
    }

    fn iter(&self, key: Key) -> impl Iterator<Item = Ticket> + '_ {
        let mut id = self.first(key);
        std::iter::from_fn(move || {
            let current = id;
            id = self.nodes.get(&id)?.next;
            Some(current)
        })
    }

    fn select(&mut self, key: Key, target: Option<Key>, mask: u32, out: &mut [Ticket]) -> Batch {
        let mut batch = Batch::default();
        if target == Some(key) {
            return batch;
        }
        let mut id = self.first(key);
        while id != 0 && (batch.count as usize) < out.len() {
            let node = &self.nodes[&id];
            let next = node.next;
            let bits = node.mask;
            if target.is_some() || bits & mask != 0 {
                batch.drained = self.remove(key, id).unwrap() as i32;
                if let Some(dest) = target {
                    batch.created |= self.enqueue(dest, id, bits) as i32;
                }
                out[batch.count as usize] = id;
                batch.count += 1;
            }
            id = next;
        }
        batch
    }
}

#[derive(Default)]
pub struct Table(RwLock<State>);

// C ABI: a SafeHandle owns each table and holds a reference across each call.
// Ticket zero is the end sentinel. IDs are assigned once by the owning scheduler.
#[no_mangle]
pub extern "C" fn fk_futex_new() -> *mut Table {
    Box::into_raw(Box::default())
}

/// # Safety
/// The pointer must come from fk_futex_new and have no other users.
#[no_mangle]
pub unsafe extern "C" fn fk_futex_free(table: *mut Table) {
    // SAFETY: SafeHandle releases the sole allocation after the last call.
    unsafe { drop(Box::from_raw(table)) }
}

#[no_mangle]
pub extern "C" fn fk_futex_wait(table: &Table, key: Key, id: Ticket, mask: u32) -> i32 {
    let mut state = table.0.write().unwrap();
    if id == 0 || state.nodes.contains_key(&id) {
        return -1;
    }
    state.enqueue(key, id, mask) as i32
}

#[no_mangle]
pub extern "C" fn fk_futex_remove(table: &Table, key: Key, id: Ticket) -> i32 {
    table
        .0
        .write()
        .unwrap()
        .remove(key, id)
        .map_or(-1, i32::from)
}

#[no_mangle]
pub extern "C" fn fk_futex_has_match(table: &Table, key: Key, mask: u32) -> i32 {
    let state = table.0.read().unwrap();
    let found = state.iter(key).any(|id| state.nodes[&id].mask & mask != 0);
    found as i32
}

#[no_mangle]
pub extern "C" fn fk_futex_count(table: &Table, key: Key) -> i32 {
    table
        .0
        .read()
        .unwrap()
        .queues
        .get(&key)
        .map_or(0, |q| q.count)
}

#[no_mangle]
pub extern "C" fn fk_futex_ordinal(table: &Table, key: Key, id: Ticket) -> i32 {
    table
        .0
        .read()
        .unwrap()
        .iter(key)
        .position(|t| t == id)
        .map_or(-1, |i| i as i32)
}

// Used only by the scheduler for PI selection and donation, where priorities
// may have changed since registration. No writers race that traversal.
#[no_mangle]
pub extern "C" fn fk_futex_next(table: &Table, key: Key, id: Ticket) -> Ticket {
    let state = table.0.read().unwrap();
    if id == 0 {
        state.first(key)
    } else {
        state
            .nodes
            .get(&id)
            .filter(|n| n.key == key)
            .map_or(0, |n| n.next)
    }
}

/// Target owner 0 selects a masked wake. Otherwise append to the target FIFO.
/// The scheduler batches IDs on its stack and runs callbacks after unlocking.
///
/// # Safety
/// The caller must supply an exclusive, writable buffer for `capacity` tickets.
#[no_mangle]
pub unsafe extern "C" fn fk_futex_select(
    table: &Table,
    key: Key,
    target: Key,
    mask: u32,
    out: *mut Ticket,
    capacity: i32,
) -> Batch {
    if out.is_null() || capacity <= 0 || capacity > 64 {
        return Batch::default();
    }
    // SAFETY: the caller provides capacity writable, non-aliased tickets.
    let ids = unsafe { std::slice::from_raw_parts_mut(out, capacity as usize) };
    table
        .0
        .write()
        .unwrap()
        .select(key, (target.owner != 0).then_some(target), mask, ids)
}

// FUTEX_WAKE_OP compares the pre-update value as a signed 32-bit integer.
// The caller handles guest memory faults and commits the returned word before
// dispatching either wake. Invalid encodings leave the guest word untouched.
#[no_mangle]
pub extern "C" fn fk_futex_wake_op(encoded: u32, old: u32, result: &mut u32) -> i32 {
    *result = old;
    let old = old as i32;
    let cmp = ((encoded << 20) as i32) >> 20;
    let arg = ((encoded << 8) as i32) >> 20;
    let arg = if encoded >> 31 != 0 {
        let Some(shifted) = 1i32.checked_shl(arg as u32) else {
            return -1;
        };
        shifted
    } else {
        arg
    };
    let wake = match (encoded >> 24) & 15 {
        0 => old == cmp,
        1 => old != cmp,
        2 => old < cmp,
        3 => old <= cmp,
        4 => old > cmp,
        5 => old >= cmp,
        _ => return -1,
    };
    *result = match (encoded >> 28) & 7 {
        0 => arg,
        1 => old.wrapping_add(arg),
        2 => old | arg,
        3 => old & !arg,
        4 => old ^ arg,
        _ => return -1,
    } as u32;
    wake as i32
}

#[cfg(test)]
mod tests {
    use super::*;

    const A: Key = Key {
        owner: 1,
        page: 1 << 40,
        offset: 32,
        kind: 0,
    };
    const B: Key = Key { owner: 2, ..A };

    #[test]
    fn masked_wake_then_requeue_append_and_cancel() {
        let mut s = State::default();
        s.enqueue(B, 5, 1);
        for i in 1..=4 {
            s.enqueue(A, i, 1 << (i % 2));
        }
        let mut out = [0; 2];
        let batch = s.select(A, None, 1, &mut out);
        assert_eq!(out, [2, 4]);
        assert_eq!((batch.count, batch.drained), (2, 0));
        let batch = s.select(A, Some(B), 0, &mut out);
        assert_eq!((batch.count, batch.drained, batch.created), (2, 1, 0));
        assert_eq!(s.remove(A, 1), None);
        assert_eq!(s.iter(B).collect::<Vec<_>>(), [5, 1, 3]);
        assert_eq!(s.remove(B, 1), Some(false));
        assert_eq!(s.remove(B, 1), None);
        assert_eq!(s.select(B, None, 2, &mut out).count, 1);
        assert_eq!(out[0], 3);
        assert_eq!(s.remove(B, 5), Some(true));
        assert!(s.queues.is_empty() && s.nodes.is_empty());
    }

    #[test]
    fn wake_op_signed_operands_and_invalid_shift() {
        let mut word = 0;
        assert_eq!(fk_futex_wake_op(0x1200_1fff, (-2i32) as u32, &mut word), 1);
        assert_eq!(word, u32::MAX);
        assert_eq!(fk_futex_wake_op(0x1000_1000, i32::MAX as u32, &mut word), 0);
        assert_eq!(word, i32::MIN as u32);
        assert_eq!(fk_futex_wake_op(0x8001_f000, 0, &mut word), 1);
        assert_eq!(word, 1 << 31);
        assert_eq!(fk_futex_wake_op(0x8002_0000, 55, &mut word), -1);
        assert_eq!(word, 55);
        assert_eq!(fk_futex_wake_op(0x00ff_f000, 0, &mut word), 1);
        assert_eq!(word, u32::MAX);
    }

    #[test]
    fn wake_cancel_have_one_winner() {
        let table = Table::default();
        for i in 1..=1024 {
            assert_eq!(fk_futex_wait(&table, A, i, 1), i32::from(i == 1));
        }
        std::thread::scope(|scope| {
            let cancel = scope.spawn(|| {
                (1..=1024)
                    .filter(|&i| fk_futex_remove(&table, A, i) >= 0)
                    .count()
            });
            let mut woken = 0;
            while fk_futex_has_match(&table, A, 1) != 0 {
                woken += table
                    .0
                    .write()
                    .unwrap()
                    .select(A, None, 1, &mut [0; 16])
                    .count;
            }
            assert_eq!(cancel.join().unwrap() + woken as usize, 1024);
        });
        assert_eq!(fk_futex_count(&table, A), 0);
    }
}
