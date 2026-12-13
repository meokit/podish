//! Pure dispatch policy. No retained pointers, allocations, or CLR callbacks.
use std::cmp::Reverse;

#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct Candidate {
    order: i64,
    since: i64,
    allowed: u64,
    rank: i32,
    index: i32,
    cpu: i32,
    ready: i32,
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
    items.sort_unstable_by_key(|c| (Reverse(c.rank), c.order, c.index));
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
        if items[i].ready != 0 {
            items[i].allowed &= mask;
            placement.place(items, i, &mut 0);
        }
    }
    // Keep both the scheduled and deferred groups in priority order.
    items.sort_unstable_by_key(|c| (c.cpu < 0, Reverse(c.rank), c.order, c.index));
}

#[no_mangle]
pub unsafe extern "C" fn fk_schedule(ptr: *mut Candidate, count: usize, now: i64, cpus: u32) {
    if count != 0 {
        plan(std::slice::from_raw_parts_mut(ptr, count), now, cpus);
    }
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
    #[test]
    fn pinned_candidate_can_relocate_but_not_displace() {
        let mut items = [Candidate::default(); 4];
        for (i, x) in items.iter_mut().enumerate() {
            x.index = i as i32;
            x.ready = 1;
            x.allowed = [3, 1, 1, 2][i];
            x.rank = [103, 102, 101, 3][i];
        }
        plan(&mut items, 101, 2);
        assert_eq!(items.map(|x| x.cpu), [1, 0, -1, -1]);
        assert_eq!(items[3].rank, 99);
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
