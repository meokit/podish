use crate::exit::{ExitCoordinator, ReadyLeasePin};
use std::sync::Mutex;

const MAX_ROUTES: usize = 256;
const REJECTED_WORDS: usize = MAX_ROUTES.div_ceil(64);

#[repr(C)]
#[derive(Clone, Copy)]
pub struct Route {
    pub allowed: u64,
    pub slot: i32,
    pub rank: i32,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct OwnedRoute {
    pub allowed: u64,
    pub slot: i32,
    pub rank: i32,
    pub epoch: u64,
    pub task: u64,
    pub state: u64,
    pub tid: i32,
    pub ready_slot: i32,
}

const _: () = {
    assert!(std::mem::size_of::<Route>() == 16);
    assert!(std::mem::offset_of!(Route, allowed) == 0);
    assert!(std::mem::offset_of!(Route, slot) == 8);
    assert!(std::mem::offset_of!(Route, rank) == 12);
    assert!(std::mem::size_of::<OwnedRoute>() == 48);
    assert!(std::mem::offset_of!(OwnedRoute, allowed) == 0);
    assert!(std::mem::offset_of!(OwnedRoute, slot) == 8);
    assert!(std::mem::offset_of!(OwnedRoute, rank) == 12);
    assert!(std::mem::offset_of!(OwnedRoute, epoch) == 16);
    assert!(std::mem::offset_of!(OwnedRoute, task) == 24);
    assert!(std::mem::offset_of!(OwnedRoute, state) == 32);
    assert!(std::mem::offset_of!(OwnedRoute, tid) == 40);
    assert!(std::mem::offset_of!(OwnedRoute, ready_slot) == 44);
};

// Opaque task/state numbers snapshotted from the plan. Never dereferenced or
// retained as borrowed CPU data.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) struct OwnedBinding {
    // Native predicates compare the task identity; Browser compares the TID.
    pub(crate) task: u64,
    pub(crate) state: u64,
    pub(crate) tid: i32,
}

struct OwnedEntry {
    binding: OwnedBinding,
    pin: ReadyLeasePin,
}

struct Entry {
    route: Route,
    claimed: bool,
    owned: Option<OwnedEntry>,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum ClaimFilter {
    Any,
    AnonymousOnly,
    OwnedOnly,
}

struct State {
    generation: u64,
    active: u64,
    open: bool,
    claimed: i32,
    entries: Vec<Entry>,
}

impl State {
    // Shared rank/mask/claim under the state lock; mode guard precedes the
    // whole-plan predicate and route scan.
    fn claim_next(
        &mut self,
        generation: u64,
        mask: u64,
        filter: ClaimFilter,
        primary_eligible: impl FnOnce() -> bool,
        accept: &mut impl FnMut(i32, Option<OwnedBinding>) -> bool,
    ) -> Option<i32> {
        if !self.open || self.generation != generation || self.active & mask == 0 {
            return None;
        }
        let has_owned = self
            .entries
            .first()
            .is_some_and(|entry| entry.owned.is_some());
        if match filter {
            ClaimFilter::AnonymousOnly => has_owned,
            ClaimFilter::OwnedOnly => !has_owned,
            _ => false,
        } {
            return None;
        }
        if !primary_eligible() {
            return None;
        }
        let mut rejected = [0u64; REJECTED_WORDS];
        loop {
            let mut best: Option<usize> = None;
            for (index, entry) in self.entries.iter().enumerate() {
                if entry.claimed || entry.route.allowed & mask == 0 {
                    continue;
                }
                if rejected[index / 64] & (1u64 << (index % 64)) != 0 {
                    continue;
                }
                if best.is_none_or(|best| entry.route.rank > self.entries[best].route.rank) {
                    best = Some(index);
                }
            }
            let index = best?;
            let entry = &self.entries[index];
            let slot = entry.route.slot;
            let owned = entry.owned.as_ref();
            // Run the pure predicate before the final lock-free eligibility
            // check. That check linearizes selection against task close: a
            // close before it rejects, a later close is already in flight.
            if !accept(slot, owned.map(|owned| owned.binding))
                || owned.is_some_and(|owned| !owned.pin.eligible())
            {
                rejected[index / 64] |= 1u64 << (index % 64);
                continue;
            }
            self.entries[index].claimed = true;
            self.claimed += 1;
            return Some(slot);
        }
    }
}

// Lock order: Leases::state, then ExitCoordinator only while pinning owned
// routes at begin. Selection never takes the coordinator lock; only pure
// predicates run under the mutex and callbacks run outside it.
pub struct Leases {
    state: Mutex<State>,
}

impl Leases {
    /// Claim one route for `cpu` accepted by `accept(slot, binding)`, where
    /// `binding` is present for owned routes and absent for anonymous ones.
    /// Rejected/stale routes stay unclaimed and are skipped for this call; the
    /// highest ranked remaining route is considered next. Used by Native and
    /// Browser selection gates without consuming a lease on a mismatch.
    pub(crate) fn claim_filtered(
        &self,
        generation: u64,
        cpu: u32,
        mut accept: impl FnMut(i32, Option<OwnedBinding>) -> bool,
    ) -> Option<i32> {
        if cpu >= 64 || generation == 0 {
            return None;
        }
        let mask = 1u64 << cpu;
        let mut state = self.state.lock().unwrap();
        state.claim_next(generation, mask, ClaimFilter::Any, || true, &mut accept)
    }

    /// Claim one owned route under the existing state mutex: generation/open/
    /// mode check once, zero-arg `primary_eligible` once under that lock, then
    /// ranked pure `accept`. `primary_eligible` must not invoke callbacks or
    /// re-enter locks, but may perform this claim's single atomic reservation
    /// (such as consuming a switch gate); `accept` stays a pure predicate.
    /// Rejected/ineligible routes stay unclaimed and fall through; the lock is
    /// released before return (no CPU entry under it).
    pub(crate) fn claim_owned_filtered(
        &self,
        generation: u64,
        cpu: u32,
        primary_eligible: impl FnOnce() -> bool,
        mut accept: impl FnMut(i32, OwnedBinding) -> bool,
    ) -> Option<i32> {
        if cpu >= 64 || generation == 0 {
            return None;
        }
        let mask = 1u64 << cpu;
        let mut state = self.state.lock().unwrap();
        state.claim_next(
            generation,
            mask,
            ClaimFilter::OwnedOnly,
            primary_eligible,
            &mut |slot, binding| binding.is_some_and(|binding| accept(slot, binding)),
        )
    }

    /// Browser-only lookup: true once for a generation begun through
    /// `fk_leases_begin_owned` while that generation is still open. Anonymous
    /// plans return false without exposing any route or pin.
    #[cfg(target_arch = "wasm32")]
    pub(crate) fn owned_open(&self, generation: u64) -> bool {
        if generation == 0 {
            return false;
        }
        let state = self.state.lock().unwrap();
        state.open
            && state.generation == generation
            && state
                .entries
                .first()
                .is_some_and(|entry| entry.owned.is_some())
    }
}

#[no_mangle]
pub extern "C" fn fk_leases_new() -> *mut Leases {
    Box::into_raw(Box::new(Leases {
        state: Mutex::new(State {
            generation: 0,
            active: 0,
            open: false,
            claimed: 0,
            entries: Vec::with_capacity(MAX_ROUTES),
        }),
    }))
}

#[no_mangle]
pub unsafe extern "C" fn fk_leases_drop(leases: *mut Leases) {
    if !leases.is_null() {
        drop(Box::from_raw(leases));
    }
}

#[no_mangle]
pub unsafe extern "C" fn fk_leases_begin(
    leases: &Leases,
    routes: *const Route,
    count: usize,
    active: u64,
) -> u64 {
    if count > MAX_ROUTES || (count != 0 && routes.is_null()) {
        return 0;
    }
    let routes = if count == 0 {
        &[]
    } else {
        std::slice::from_raw_parts(routes, count)
    };
    for (i, route) in routes.iter().enumerate() {
        if route.slot < 0 || routes[..i].iter().any(|other| other.slot == route.slot) {
            return 0;
        }
    }
    let mut state = leases.state.lock().unwrap();
    if state.open || state.generation == u64::MAX {
        return 0;
    }
    state.generation += 1;
    state.active = active;
    state.open = true;
    state.claimed = 0;
    state.entries.clear();
    state
        .entries
        .extend(routes.iter().copied().map(|route| Entry {
            route,
            claimed: false,
            owned: None,
        }));
    state.generation
}

/// # Safety
/// `routes` may be null, which is rejected with `0`. Otherwise, when `count`
/// is within `1..=256`, `routes` must point to a valid, aligned, immutable,
/// readable array of `count` `OwnedRoute` values for the duration of this
/// call. The borrow never escapes: retained pins own only the validated task
/// allocation, never this slice or borrowed CPU data. `slot` is the dense plan
/// index (`0..count`), while `ready_slot` is the task's ready-queue token
/// index.
#[no_mangle]
pub unsafe extern "C" fn fk_leases_begin_owned(
    leases: &Leases,
    coord: &ExitCoordinator,
    routes: *const OwnedRoute,
    count: usize,
    active: u64,
) -> u64 {
    if count == 0 || count > MAX_ROUTES || routes.is_null() || active == 0 {
        return 0;
    }
    // SAFETY: the checks above rejected null/out-of-range counts, and the
    // caller guarantees a valid aligned immutable readable slice of `count`
    // OwnedRoute values for this call; the borrow does not escape.
    let routes = unsafe { std::slice::from_raw_parts(routes, count) };
    for (i, route) in routes.iter().enumerate() {
        if route.slot != i as i32
            || route.allowed & active == 0
            || route.tid <= 0
            || route.task == 0
            || route.state == 0
            || route.epoch == 0
            || route.ready_slot < 0
            || routes[..i].iter().any(|other| {
                other.tid == route.tid
                    || other.task == route.task
                    || other.state == route.state
                    || other.ready_slot == route.ready_slot
            })
        {
            return 0;
        }
    }
    let mut state = leases.state.lock().unwrap();
    // Closed/generation preflight before any pin is acquired.
    if state.open || state.generation == u64::MAX {
        return 0;
    }
    state.entries.clear();
    for route in routes {
        let Some(pin) = coord.pin_ready_lease(route.tid, route.epoch, route.task, route.ready_slot)
        else {
            state.entries.clear();
            return 0;
        };
        state.entries.push(Entry {
            route: Route {
                allowed: route.allowed,
                slot: route.slot,
                rank: route.rank,
            },
            claimed: false,
            owned: Some(OwnedEntry {
                binding: OwnedBinding {
                    task: route.task,
                    state: route.state,
                    tid: route.tid,
                },
                pin,
            }),
        });
    }
    state.generation += 1;
    state.active = active;
    state.open = true;
    state.claimed = 0;
    state.generation
}

#[no_mangle]
pub unsafe extern "C" fn fk_leases_dispatch(
    leases: &Leases,
    generation: u64,
    cpu: u32,
    limit: u32,
    callback: unsafe extern "C" fn(usize, i32) -> i32,
    context: usize,
) -> u32 {
    if cpu >= 64 || generation == 0 {
        return 0;
    }
    let mask = 1u64 << cpu;
    let mut claimed = 0;
    // Anonymous callbacks only; owned homogeneous batches stop before scanning.
    let mut accept = |_: i32, binding: Option<OwnedBinding>| binding.is_none();
    while claimed < limit {
        let slot = {
            let mut state = leases.state.lock().unwrap();
            let Some(slot) = state.claim_next(
                generation,
                mask,
                ClaimFilter::AnonymousOnly,
                || true,
                &mut accept,
            ) else {
                break;
            };
            slot
        };
        claimed += 1;
        if callback(context, slot) == 0 {
            break;
        }
    }
    claimed
}

#[no_mangle]
pub extern "C" fn fk_leases_end(leases: &Leases, generation: u64) -> i32 {
    let mut state = leases.state.lock().unwrap();
    if generation == 0 || !state.open || state.generation != generation {
        return -1;
    }
    state.open = false;
    let claimed = state.claimed;
    // Release owned pins and their retained Task references immediately.
    state.entries.clear();
    claimed
}

#[cfg(all(test, not(target_arch = "wasm32")))]
mod owned_acceptance;

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::{Arc, Mutex};

    fn new() -> Box<Leases> {
        unsafe { Box::from_raw(fk_leases_new()) }
    }

    unsafe extern "C" fn collect(context: usize, slot: i32) -> i32 {
        let slots = &*(context as *const Mutex<Vec<i32>>);
        slots.lock().unwrap().push(slot);
        1
    }

    unsafe extern "C" fn stop(context: usize, slot: i32) -> i32 {
        collect(context, slot);
        0
    }

    #[test]
    fn rank_fifo_affinity_limit_and_stop() {
        let leases = new();
        let routes = [
            Route {
                allowed: 1,
                slot: 0,
                rank: 1,
            },
            Route {
                allowed: 3,
                slot: 1,
                rank: 4,
            },
            Route {
                allowed: 1,
                slot: 2,
                rank: 4,
            },
            Route {
                allowed: 2,
                slot: 3,
                rank: 10,
            },
        ];
        let generation = unsafe { fk_leases_begin(&leases, routes.as_ptr(), routes.len(), 3) };
        let slots = Mutex::new(Vec::<i32>::new());
        let context = &slots as *const _ as usize;
        assert_eq!(
            unsafe { fk_leases_dispatch(&leases, generation, 0, 1, collect, context) },
            1
        );
        assert_eq!(
            unsafe { fk_leases_dispatch(&leases, generation, 0, 5, stop, context) },
            1
        );
        assert_eq!(
            unsafe { fk_leases_dispatch(&leases, generation, 1, 5, collect, context) },
            1
        );
        assert_eq!(*slots.lock().unwrap(), [1, 2, 3]);
        assert_eq!(fk_leases_end(&leases, generation), 3);
    }

    #[test]
    fn filtered_claim_skips_without_consuming_and_respects_rank() {
        let leases = new();
        let routes = [
            Route {
                allowed: 1,
                slot: 0,
                rank: 10,
            },
            Route {
                allowed: 1,
                slot: 1,
                rank: 4,
            },
        ];
        let generation = unsafe { fk_leases_begin(&leases, routes.as_ptr(), 2, 1) };
        assert!(generation != 0);
        let first = leases.claim_filtered(generation, 0, |slot, binding| {
            assert!(binding.is_none());
            slot != 0
        });
        assert_eq!(first, Some(1));
        let second = leases.claim_filtered(generation, 0, |_, binding| {
            assert!(binding.is_none());
            true
        });
        assert_eq!(second, Some(0));
        assert_eq!(leases.claim_filtered(generation, 0, |_, _| true), None);
        assert_eq!(fk_leases_end(&leases, generation), 2);
    }

    #[test]
    fn rejects_invalid_and_stale_rounds() {
        let leases = new();
        let routes = [Route {
            allowed: 1,
            slot: 1,
            rank: 0,
        }; 2];
        assert_eq!(
            unsafe { fk_leases_begin(&leases, routes.as_ptr(), 2, 1) },
            0
        );
        assert_eq!(
            unsafe { fk_leases_begin(&leases, std::ptr::null(), 1, 1) },
            0
        );
        assert_eq!(
            unsafe { fk_leases_begin(&leases, routes.as_ptr(), 257, 1) },
            0
        );
        let first = unsafe { fk_leases_begin(&leases, routes.as_ptr(), 1, 0) };
        assert_ne!(first, 0);
        assert_eq!(
            unsafe { fk_leases_begin(&leases, routes.as_ptr(), 1, 1) },
            0
        );
        let slots = Mutex::new(Vec::<i32>::new());
        let context = &slots as *const _ as usize;
        assert_eq!(
            unsafe { fk_leases_dispatch(&leases, first, 0, 1, collect, context) },
            0
        );
        assert_eq!(fk_leases_end(&leases, first), 0);
        let second = unsafe { fk_leases_begin(&leases, routes.as_ptr(), 1, 1) };
        assert_ne!(first, second);
        assert_eq!(fk_leases_end(&leases, first), -1);
        assert_eq!(
            unsafe { fk_leases_dispatch(&leases, first, 0, 1, collect, context) },
            0
        );
        assert_eq!(
            unsafe { fk_leases_dispatch(&leases, second, 64, 1, collect, context) },
            0
        );
        assert_eq!(
            unsafe { fk_leases_dispatch(&leases, second, 0, 1, collect, context) },
            1
        );
        assert_eq!(fk_leases_end(&leases, second), 1);
        assert_eq!(fk_leases_end(&leases, second), -1);
    }

    #[test]
    fn concurrent_workers_claim_each_slot_once() {
        let leases = Arc::from(new());
        let routes: Vec<_> = (0..256)
            .map(|slot| Route {
                allowed: u64::MAX,
                slot,
                rank: slot % 7,
            })
            .collect();
        let generation =
            unsafe { fk_leases_begin(&leases, routes.as_ptr(), routes.len(), u64::MAX) };
        let slots = Arc::new(Mutex::new(Vec::<i32>::new()));
        std::thread::scope(|scope| {
            for cpu in 0..16 {
                let leases = Arc::clone(&leases);
                let slots = Arc::clone(&slots);
                scope.spawn(move || unsafe {
                    fk_leases_dispatch(
                        &leases,
                        generation,
                        cpu,
                        256,
                        collect,
                        Arc::as_ptr(&slots) as usize,
                    )
                });
            }
        });
        assert_eq!(fk_leases_end(&leases, generation), 256);
        let mut result = slots.lock().unwrap().clone();
        result.sort_unstable();
        assert_eq!(result, (0..256).collect::<Vec<_>>());
    }
}
