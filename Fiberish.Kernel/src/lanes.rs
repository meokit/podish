//! A round borrows a set of approved sleepers from the scheduler. A futex
//! wake publishes a slot here *in addition* to its normal completion. The
//! owner reconciles claimed slots at join and handles the rest normally.
use crate::exit::{ExitCoordinator, LocalFutexPin};
use crate::futex::Table;
use std::collections::{HashMap, HashSet};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Mutex, RwLock};

#[repr(C)]
pub struct Route {
    ticket: u64,
    allowed: u64,
    preferred: i32,
    rank: i32,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct OwnedRoute {
    pub ticket: u64,
    pub allowed: u64,
    pub preferred: i32,
    pub rank: i32,
    pub epoch: u64,
    pub task: u64,
    pub state: u64,
    pub operation: i64,
    pub tid: i32,
    pub reserved: u32,
}

const _: () = {
    assert!(std::mem::size_of::<OwnedRoute>() == 64);
    assert!(std::mem::offset_of!(OwnedRoute, ticket) == 0);
    assert!(std::mem::offset_of!(OwnedRoute, allowed) == 8);
    assert!(std::mem::offset_of!(OwnedRoute, preferred) == 16);
    assert!(std::mem::offset_of!(OwnedRoute, rank) == 20);
    assert!(std::mem::offset_of!(OwnedRoute, epoch) == 24);
    assert!(std::mem::offset_of!(OwnedRoute, task) == 32);
    assert!(std::mem::offset_of!(OwnedRoute, state) == 40);
    assert!(std::mem::offset_of!(OwnedRoute, operation) == 48);
    assert!(std::mem::offset_of!(OwnedRoute, tid) == 56);
    assert!(std::mem::offset_of!(OwnedRoute, reserved) == 60);
};

#[derive(Clone, Copy)]
struct Ready {
    allowed: u64,
    rank: i32,
    slot: i32,
    ticket: u64,
}

struct OwnedBinding {
    task: u64,
    state: u64,
    pin: LocalFutexPin,
}

struct Target {
    home: usize,
    item: Ready,
    published: AtomicBool,
    owned: Option<OwnedBinding>,
}

#[derive(Default)]
struct Plan {
    targets: HashMap<u64, Target>,
    queues: Vec<Mutex<Vec<Ready>>>,
    // For each CPU, which queues might contain work it can run?
    sources: Vec<u64>,
    owned: bool,
    scratch: HashSet<u64>,
}

fn bits(mut mask: u64) -> impl Iterator<Item = usize> {
    std::iter::from_fn(move || {
        if mask == 0 {
            return None;
        }
        let i = mask.trailing_zeros() as usize;
        mask &= mask - 1;
        Some(i)
    })
}

impl Plan {
    fn clear(&mut self) {
        self.targets.clear();
        self.sources.clear();
        self.owned = false;
        self.scratch.clear();
        for queue in &mut self.queues {
            queue.get_mut().unwrap().clear();
        }
    }

    fn prepare_routes(
        &mut self,
        count: usize,
        cpus: usize,
        owned: bool,
        mut route: impl FnMut(usize) -> Option<(u64, u64, i32, i32)>,
    ) -> bool {
        let mask = u64::MAX >> (64 - cpus);
        self.owned = owned;
        self.targets.reserve(count);
        self.sources.resize(cpus, 0);
        if self.queues.len() < cpus {
            self.queues.resize_with(cpus, Mutex::default);
        }
        let mut load = [0usize; 64];
        for slot in 0..count {
            let Some((ticket, raw_allowed, preferred, rank)) = route(slot) else {
                return false;
            };
            let allowed = raw_allowed & mask;
            if allowed == 0 || ticket == 0 {
                return false;
            }
            let preferred = preferred as usize;
            let home = if preferred < cpus && allowed & (1 << preferred) != 0 {
                preferred
            } else {
                bits(allowed).min_by_key(|&i| load[i]).unwrap()
            };
            let target = Target {
                home,
                item: Ready {
                    allowed,
                    rank,
                    slot: slot as i32,
                    ticket,
                },
                published: AtomicBool::new(false),
                owned: None,
            };
            if self.targets.insert(ticket, target).is_some() {
                return false;
            }
            load[home] += 1;
            for i in bits(allowed) {
                self.sources[i] |= 1 << home;
            }
        }
        // Reserve on the owner. A worker can publish while holding a futex
        // bucket, so it should never grow a queue or call back into the host.
        for (queue, capacity) in self.queues.iter_mut().zip(load) {
            queue.get_mut().unwrap().reserve(capacity);
        }
        true
    }

    fn prepare(&mut self, routes: &[Route], cpus: usize) -> bool {
        self.prepare_routes(routes.len(), cpus, false, |slot| {
            let route = &routes[slot];
            Some((route.ticket, route.allowed, route.preferred, route.rank))
        })
    }

    fn prepare_owned(&mut self, routes: &[OwnedRoute], cpus: usize) -> bool {
        let mut scratch = std::mem::take(&mut self.scratch);
        scratch.clear();
        let prepared = self.prepare_routes(routes.len(), cpus, true, |slot| {
            let route = &routes[slot];
            if route.tid <= 0
                || route.epoch == 0
                || route.task == 0
                || route.state == 0
                || route.operation <= 0
                || route.reserved != 0
                || !scratch.insert(route.task)
            {
                return None;
            }
            Some((route.ticket, route.allowed, route.preferred, route.rank))
        });
        scratch.clear();
        self.scratch = scratch;
        prepared
    }
}

// Snapshot of the target metadata captured when an owned notification is
// taken. The pin remains owned by the plan until claim or end.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) struct OwnedReady {
    pub(crate) ticket: u64,
    pub(crate) slot: i32,
    pub(crate) task: u64,
    pub(crate) state: u64,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum LocalRoute {
    Legacy { slot: i32 },
    Owned(OwnedReady),
}

// Pop one eligible notification. Home queue locks are released before the
// returned metadata is inspected or any pin is claimed.
fn take_ready(plan: &Plan, nonempty: &AtomicU64, cpu: usize) -> Option<Ready> {
    let sources = *plan.sources.get(cpu)?;
    loop {
        let mask = nonempty.load(Ordering::Acquire) & sources;
        if mask == 0 {
            return None;
        }
        // Acquire only eligible, nonempty queues, in CPU order. Disjoint
        // sets never wait for one another. No queue lock takes a bucket.
        let mut held = [const { None }; 64];
        let mut best = None;
        for home in bits(mask) {
            let queue = plan.queues[home].lock().unwrap();
            for (pos, item) in queue.iter().enumerate() {
                if item.allowed & (1 << cpu) == 0 {
                    continue;
                }
                // Prefer local work at equal rank. Keep FIFO order on ties.
                let key = (item.rank, home == cpu);
                if best.is_none_or(|(previous, _, _)| key > previous) {
                    best = Some((key, home, pos));
                }
            }
            held[home] = Some(queue);
        }
        // A newly nonempty source could have a higher-ranked candidate.
        if nonempty.load(Ordering::Acquire) & sources & !mask != 0 {
            continue;
        }
        let (_, home, pos) = best?;
        let queue = held[home].as_mut().unwrap();
        let item = queue.remove(pos);
        if queue.is_empty() {
            nonempty.fetch_and(!(1 << home), Ordering::Release);
        }
        return Some(item);
    }
}

#[derive(Default)]
pub(crate) struct Lanes {
    plan: RwLock<Plan>,
    nonempty: AtomicU64,
    active: AtomicBool,
}

impl Lanes {
    pub(crate) fn publish(&self, ticket: u64) {
        if !self.active.load(Ordering::Acquire) {
            return;
        }
        let plan = self.plan.read().unwrap();
        let Some(target) = plan.targets.get(&ticket) else {
            return;
        };
        if target.published.swap(true, Ordering::Relaxed) {
            return;
        }
        let mut queue = plan.queues[target.home].lock().unwrap();
        queue.push(target.item);
        self.nonempty.fetch_or(1 << target.home, Ordering::Release);
    }

    // Anonymous legacy facade for existing tests. Owned plans never select
    // through this path: selection must validate metadata and claim the pin.
    #[cfg(test)]
    fn take(&self, cpu: usize) -> i32 {
        if self.nonempty.load(Ordering::Acquire) == 0 {
            return -1;
        }
        let plan = self.plan.read().unwrap();
        if plan.owned {
            return -1;
        }
        take_ready(&plan, &self.nonempty, cpu).map_or(-1, |item| item.slot)
    }

    // Shared owned-notification loop for owner selection and the worker early
    // local futex switch. `plan` is already read-locked; home queue locks are
    // released inside take_ready before metadata inspection or pin claim.
    // Rejected metadata or a revoked pin skips without touching Table.ready;
    // eligibility is checked before each pop and rechecked after pop right
    // before trying to claim the pin.
    fn take_owned_ready(
        &self,
        plan: &Plan,
        cpu: usize,
        mut eligible: impl FnMut() -> bool,
        mut accept_owned: impl FnMut(&OwnedReady) -> bool,
    ) -> Option<OwnedReady> {
        loop {
            if !eligible() {
                return None;
            }
            let item = take_ready(plan, &self.nonempty, cpu)?;
            let target = plan
                .targets
                .get(&item.ticket)
                .expect("published owned ticket must name a prepared target");
            let owned = target
                .owned
                .as_ref()
                .expect("owned plan target must carry a local futex binding");
            let ready = OwnedReady {
                ticket: item.ticket,
                slot: item.slot,
                task: owned.task,
                state: owned.state,
            };
            if !accept_owned(&ready) {
                continue;
            }
            if !eligible() {
                return None;
            }
            if !owned.pin.try_claim() {
                continue;
            }
            return Some(ready);
        }
    }

    fn take_route(
        &self,
        cpu: usize,
        accept_owned: impl FnMut(&OwnedReady) -> bool,
    ) -> Option<LocalRoute> {
        if self.nonempty.load(Ordering::Acquire) == 0 {
            return None;
        }
        let plan = self.plan.read().unwrap();
        if !plan.owned {
            return take_ready(&plan, &self.nonempty, cpu)
                .map(|item| LocalRoute::Legacy { slot: item.slot });
        }
        self.take_owned_ready(&plan, cpu, || true, accept_owned)
            .map(LocalRoute::Owned)
    }

    // Owned-only selection for the worker early local futex switch. Owned mode
    // is verified before any eligibility callback or notification pop.
    fn take_owned_route(
        &self,
        cpu: usize,
        eligible: impl FnMut() -> bool,
        accept_owned: impl FnMut(&OwnedReady) -> bool,
    ) -> Option<OwnedReady> {
        if self.nonempty.load(Ordering::Acquire) == 0 {
            return None;
        }
        let plan = self.plan.read().unwrap();
        if !plan.owned {
            return None;
        }
        self.take_owned_ready(&plan, cpu, eligible, accept_owned)
    }
}

/// # Safety
/// The scheduler supplies count readable routes for this call. Begin and
/// end are owner-only, with all guest workers quiescent.
#[no_mangle]
pub unsafe extern "C" fn fk_lanes_begin(
    table: &Table,
    items: *const Route,
    count: usize,
    cpus: u32,
) -> i32 {
    if !(1..=64).contains(&cpus)
        || count > i32::MAX as usize
        || count > isize::MAX as usize / size_of::<Route>()
        || (count != 0 && items.is_null())
    {
        return 0;
    }
    if count == 0 {
        fk_lanes_end(table);
        return 1;
    }
    let lanes = table.lanes.get_or_init(Lanes::default);
    let mut plan = lanes.plan.write().unwrap();
    if lanes.active.load(Ordering::Relaxed) {
        return 0;
    }
    let routes = unsafe { std::slice::from_raw_parts(items, count) };
    if !plan.prepare(routes, cpus as usize) {
        plan.clear();
        return 0;
    }
    lanes.active.store(true, Ordering::Release);
    1
}

/// # Safety
/// Begin and end are owner-only, with all guest workers quiescent. `items`
/// may be null, which is rejected without being read, as are count/bounds
/// failures and an already-active plan. Otherwise, when `count` is in
/// bounds, `items` must point to a valid, aligned, immutable, readable array
/// of `count` OwnedRoute values for the duration of this call; it is only
/// read after argument and active-plan rejection. Retained pins own validated
/// task references; the borrow never escapes. On failure every acquired pin
/// is released and no active plan remains installed.
#[no_mangle]
pub unsafe extern "C" fn fk_lanes_begin_owned(
    table: &Table,
    coord: &ExitCoordinator,
    items: *const OwnedRoute,
    count: usize,
    cpus: u32,
) -> i32 {
    if count == 0
        || !(1..=64).contains(&cpus)
        || count > i32::MAX as usize
        || count > isize::MAX as usize / size_of::<OwnedRoute>()
        || items.is_null()
    {
        return 0;
    }
    let lanes = table.lanes.get_or_init(Lanes::default);
    let mut plan = lanes.plan.write().unwrap();
    if lanes.active.load(Ordering::Relaxed) {
        return 0;
    }
    plan.clear();
    // SAFETY: count is nonzero, bounded and items is non-null; the caller
    // guarantees a valid aligned immutable readable slice for this call and
    // the borrow never escapes. Rejections above returned before reading it.
    let routes = unsafe { std::slice::from_raw_parts(items, count) };
    if !plan.prepare_owned(routes, cpus as usize) {
        plan.clear();
        return 0;
    }
    // Lock order: lanes plan write, coordinator, task async. Pins are only
    // acquired while the owner is quiescent, never under a futex bucket or
    // home queue lock.
    plan.scratch.clear();
    for route in routes {
        if !plan.scratch.insert(route.state) {
            plan.clear();
            return 0;
        }
        let Some(pin) = coord.pin_local_futex(route.tid, route.epoch, route.task, route.operation)
        else {
            plan.clear();
            return 0;
        };
        let Some(target) = plan.targets.get_mut(&route.ticket) else {
            plan.clear();
            return 0;
        };
        target.owned = Some(OwnedBinding {
            task: route.task,
            state: route.state,
            pin,
        });
    }
    plan.scratch.clear();
    lanes.active.store(true, Ordering::Release);
    1
}

pub(crate) fn take_route(
    table: &Table,
    cpu: u32,
    accept_owned: impl FnMut(&OwnedReady) -> bool,
) -> Option<LocalRoute> {
    if cpu >= 64 {
        return None;
    }
    let lanes = table.lanes.get()?;
    lanes.take_route(cpu as usize, accept_owned)
}

/// Take one already-published owned local futex notification for `cpu`.
/// Anonymous plans return `None` before any pop or eligibility callback.
/// Eligibility is checked before each pop and again immediately before the
/// pin claim. Rejected metadata and revoked pins are skipped without failed
/// records; Table.ready remains for owner drain.
pub(crate) fn take_owned_route(
    table: &Table,
    cpu: u32,
    eligible: impl FnMut() -> bool,
    accept_owned: impl FnMut(&OwnedReady) -> bool,
) -> Option<OwnedReady> {
    if cpu >= 64 {
        return None;
    }
    let lanes = table.lanes.get()?;
    lanes.take_owned_route(cpu as usize, eligible, accept_owned)
}

#[cfg(test)]
pub(crate) fn take(table: &Table, cpu: u32) -> i32 {
    table
        .lanes
        .get()
        .map_or(-1, |lanes| lanes.take(cpu as usize))
}

#[no_mangle]
pub extern "C" fn fk_lanes_end(table: &Table) {
    if let Some(lanes) = table.lanes.get() {
        let mut plan = lanes.plan.write().unwrap();
        lanes.active.store(false, Ordering::Release);
        lanes.nonempty.store(0, Ordering::Release);
        plan.clear();
    }
}

#[cfg(test)]
mod owned_acceptance;

#[cfg(test)]
mod tests {
    use super::*;
    use crate::futex::{
        fk_futex_drain, fk_futex_register, fk_futex_wake_parallel, Completion, Key,
    };

    fn route(ticket: u64, allowed: u64, preferred: i32, rank: i32) -> Route {
        Route {
            ticket,
            allowed,
            preferred,
            rank,
        }
    }

    fn begin(table: &Table, items: &[Route], cpus: u32) -> bool {
        unsafe { fk_lanes_begin(table, items.as_ptr(), items.len(), cpus) == 1 }
    }

    #[test]
    fn sparse_affinity_priority_locality_and_fifo() {
        let table = Table::default();
        let high = 1 << 63;
        let both = high | 1;
        let routes = [
            route(10, both, 63, 10),
            route(11, both, 63, 11),
            route(12, both, 0, 10),
            route(13, both, 0, 10),
            route(14, high, 0, 100),
        ];
        assert!(begin(&table, &routes, 64));
        let lanes = table.lanes.get().unwrap();
        for ticket in [10, 13, 12, 11, 14] {
            lanes.publish(ticket);
        }
        assert_eq!(take(&table, 1), -1);
        assert_eq!(take(&table, 64), -1);
        assert_eq!(take(&table, 0), 1); // steal higher rank
        assert_eq!(take(&table, 0), 3); // local, in publish order
        assert_eq!(take(&table, 0), 2);
        assert_eq!(take(&table, 0), 0);
        assert_eq!(take(&table, 0), -1); // pinned to CPU 63
        assert_eq!(take(&table, 63), 4);
        lanes.publish(14);
        assert_eq!(take(&table, 63), -1);
    }

    #[test]
    fn stale_tickets_and_duplicate_plans_do_not_cross_rounds_or_tables() {
        let a = Table::default();
        let b = Table::default();
        assert!(begin(&a, &[], 2));
        assert!(a.lanes.get().is_none());
        assert!(!begin(&a, &[route(3, 4, -1, 0)], 2));
        assert!(!begin(&a, &[route(3, 1, 0, 0), route(3, 2, 1, 0)], 2));
        assert!(begin(&a, &[route(3, 2, 1, 0)], 2));
        assert!(begin(&b, &[route(3, 2, 1, 0)], 2));
        let lanes = a.lanes.get().unwrap();
        lanes.publish(3);
        assert_eq!(take(&b, 1), -1);
        fk_lanes_end(&a);
        lanes.publish(3);
        assert_eq!(take(&a, 1), -1);
        assert!(begin(&a, &[route(4, 1, -1, 0)], 1));
        lanes.publish(3);
        assert_eq!(take(&a, 0), -1);
        lanes.publish(4);
        assert_eq!(take(&a, 0), 0);
        b.lanes.get().unwrap().publish(3);
        assert_eq!(take(&b, 1), 0);
    }

    #[test]
    fn mixed_wakes_keep_owner_completions_even_after_steal() {
        let table = Table::default();
        let key = Key::private(5, 4096);
        let (mut owner, mut peer) = (0, 0);
        assert_eq!(fk_futex_register(&table, key, 1, 0, 0, &mut owner), 1);
        assert_eq!(fk_futex_register(&table, key, 2, 0, 0, &mut peer), 0);
        assert!(begin(&table, &[route(peer, 3, 0, 1)], 2));
        assert_eq!(fk_futex_wake_parallel(&table, key, 1, 1), 1);
        assert_eq!(take(&table, 1), -1);
        assert_eq!(fk_futex_wake_parallel(&table, key, 2, 1), 1);
        assert_eq!(take(&table, 1), 0);
        assert_eq!(take(&table, 0), -1);
        fk_lanes_end(&table);
        let mut output = [Completion::default(); 2];
        assert_eq!(
            unsafe { fk_futex_drain(&table, key, output.as_mut_ptr(), 2) },
            2
        );
    }

    #[test]
    fn concurrent_publishers_and_thieves_cannot_run_a_slot_twice() {
        let table = Table::default();
        let routes: Vec<_> = (0..256)
            .map(|i| route(i + 1, 0xff, (i % 8) as i32, 0))
            .collect();
        assert!(begin(&table, &routes, 8));
        let lanes = table.lanes.get().unwrap();
        let start = std::sync::Barrier::new(8);
        let mut taken = std::thread::scope(|scope| {
            let workers: Vec<_> = (0..8usize)
                .map(|cpu| {
                    let barrier = &start;
                    scope.spawn(move || {
                        let mut taken = vec![];
                        barrier.wait();
                        for i in 0..256 {
                            lanes.publish(1 + ((i + cpu * 31) % 256) as u64);
                            let slot = lanes.take(cpu);
                            if slot >= 0 {
                                taken.push(slot);
                            }
                        }
                        taken
                    })
                })
                .collect();
            workers
                .into_iter()
                .flat_map(|worker| worker.join().unwrap())
                .collect::<Vec<_>>()
        });
        taken.sort_unstable();
        assert_eq!(taken, (0..256).collect::<Vec<_>>());
        assert_eq!(lanes.take(0), -1);
    }
}
