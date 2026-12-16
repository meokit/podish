use super::*;
use crate::exit::{
    fk_exit_group_register, fk_exit_task_close, fk_exit_task_register_owned, ExitCoordinator,
};
use crate::scheduler::{fk_ready_pop, fk_ready_push, ReadyQueue};
use crate::task::{
    fk_process_write, fk_task_new, fk_task_ready_slot, fk_task_set_status, fk_task_status, Process,
    Task,
};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::mpsc;
use std::sync::Arc;
use std::thread;
use std::time::Duration;

const RACE_WAIT: Duration = Duration::from_secs(5);

type Snapshot = (u64, u64, bool, i32);

struct TaskHandle {
    task: Arc<Task>,
    tid: i32,
    epoch: u64,
    token: u64,
    ready_slot: i32,
}

impl TaskHandle {
    fn route(&self, slot: i32, rank: i32, allowed: u64, state: u64) -> OwnedRoute {
        OwnedRoute {
            allowed,
            slot,
            rank,
            epoch: self.epoch,
            task: self.token,
            state,
            tid: self.tid,
            ready_slot: self.ready_slot,
        }
    }

    fn binding(&self, state: u64) -> OwnedBinding {
        OwnedBinding {
            task: self.token,
            state,
            tid: self.tid,
        }
    }
}

fn new_leases() -> Box<Leases> {
    // SAFETY: `fk_leases_new` returns a live owned Box<Leases> pointer.
    unsafe { Box::from_raw(fk_leases_new()) }
}

fn begin_owned(
    leases: &Leases,
    coord: &ExitCoordinator,
    routes: &[OwnedRoute],
    active: u64,
) -> u64 {
    // SAFETY: `routes` is a valid slice for this call and no pointer escapes.
    unsafe { fk_leases_begin_owned(leases, coord, routes.as_ptr(), routes.len(), active) }
}

fn setup(coord: &ExitCoordinator, tgid: i32, tids: &[i32]) -> (ReadyQueue, Vec<TaskHandle>) {
    let group = fk_exit_group_register(coord, tgid);
    assert_ne!(group, 0);
    let process = Process::default();
    assert_eq!(fk_process_write(&process, 0, tgid), 0);
    let mut queue = ReadyQueue::default();
    let handles = tids
        .iter()
        .map(|&tid| {
            let raw = fk_task_new(&process, tid);
            // SAFETY: `raw` is the original factory pointer owning one strong
            // reference kept live until registration returns.
            let epoch = unsafe { fk_exit_task_register_owned(coord, tid, tgid, group, raw) };
            assert_ne!(epoch, 0);
            // SAFETY: `fk_task_new` returned `raw` via `Arc::into_raw`; this
            // adopts its original strong reference once, balanced by drop.
            let task = unsafe { Arc::from_raw(raw) };
            let token = Arc::as_ptr(&task) as usize as u64;
            let ready_slot = fk_ready_push(&mut queue, &task);
            assert_ne!(ready_slot, -1);
            TaskHandle {
                task,
                tid,
                epoch,
                token,
                ready_slot,
            }
        })
        .collect();
    (queue, handles)
}

fn close_task(coord: &ExitCoordinator, handle: &TaskHandle) {
    assert_eq!(fk_exit_task_close(coord, handle.tid, handle.epoch), 1);
}

fn state_of(leases: &Leases) -> Snapshot {
    let state = leases.state.lock().unwrap();
    (state.generation, state.active, state.open, state.claimed)
}

fn task_counts(handles: &[TaskHandle]) -> Vec<usize> {
    handles.iter().map(|h| Arc::strong_count(&h.task)).collect()
}

fn rejected(
    leases: &Leases,
    coord: &ExitCoordinator,
    handles: &[TaskHandle],
    routes: &[OwnedRoute],
    active: u64,
) {
    let state = state_of(leases);
    let counts = task_counts(handles);
    assert_eq!(begin_owned(leases, coord, routes, active), 0);
    assert_eq!(state_of(leases), state);
    assert_eq!(task_counts(handles), counts);
}

fn claim_all(leases: &Leases, generation: u64, cpu: u32) -> (Option<i32>, Option<OwnedBinding>) {
    let mut seen = None;
    let slot = leases.claim_filtered(generation, cpu, |slot, binding| {
        seen = Some((slot, binding));
        true
    });
    let binding = slot.and(seen.and_then(|(_, binding)| binding));
    (slot, binding)
}

fn claim_expect(
    leases: &Leases,
    generation: u64,
    cpu: u32,
    slot: i32,
    handle: &TaskHandle,
    state: u64,
) {
    let (got, binding) = claim_all(leases, generation, cpu);
    assert_eq!(got, Some(slot));
    assert_eq!(binding, Some(handle.binding(state)));
}

unsafe extern "C" fn count_anonymous(context: usize, _slot: i32) -> i32 {
    // SAFETY: dispatch passes the live AtomicUsize pointer only for this call.
    let counter = unsafe { &*(context as *const AtomicUsize) };
    counter.fetch_add(1, Ordering::Relaxed);
    1
}

fn race_claims(
    leases: &Leases,
    generation: u64,
    workers: usize,
    close: Option<(&ExitCoordinator, i32, u64)>,
) -> (Vec<Option<i32>>, Option<i32>) {
    thread::scope(|scope| {
        let total = workers + usize::from(close.is_some());
        let (ready_tx, ready_rx) = mpsc::sync_channel::<()>(total);
        let mut starts = Vec::with_capacity(total);
        let mut joins = Vec::with_capacity(workers);
        for _ in 0..workers {
            let (start_tx, start_rx) = mpsc::sync_channel::<()>(1);
            starts.push(start_tx);
            let ready = ready_tx.clone();
            joins.push(scope.spawn(move || -> Option<i32> {
                ready.try_send(()).expect("claim ready");
                start_rx.recv_timeout(RACE_WAIT).expect("claim start");
                leases.claim_filtered(generation, 0, |_, _| true)
            }));
        }
        let closer = close.map(|(coord, tid, epoch)| {
            let (start_tx, start_rx) = mpsc::sync_channel::<()>(1);
            starts.push(start_tx);
            let ready = ready_tx.clone();
            scope.spawn(move || -> Option<i32> {
                ready.try_send(()).expect("closer ready");
                start_rx.recv_timeout(RACE_WAIT).expect("closer start");
                Some(fk_exit_task_close(coord, tid, epoch))
            })
        });
        drop(ready_tx);
        for _ in 0..total {
            ready_rx.recv_timeout(RACE_WAIT).expect("ready fanin");
        }
        for start in starts {
            start.try_send(()).expect("release worker");
        }
        let mut slots = Vec::with_capacity(workers);
        for join in joins {
            slots.push(join.join().expect("claim worker"));
        }
        let closed = closer.map(|join| join.join().expect("close worker").expect("close outcome"));
        (slots, closed)
    })
}

#[test]
fn failed_owned_begin_is_atomic_and_retries_without_leaks() {
    let coord = ExitCoordinator::default();
    let (_queue, handles) = setup(&coord, 10, &[11, 12, 13]);
    let valid = [
        handles[0].route(0, 10, 1, 101),
        handles[1].route(1, 5, 3, 102),
        handles[2].route(2, 1, 2, 103),
    ];
    let leases = new_leases();
    rejected(&leases, &coord, &handles, &[], 3);
    rejected(&leases, &coord, &handles, &[valid[0]; 257], 3);
    rejected(&leases, &coord, &handles, &valid, 0);
    let last = valid[2];
    let invalid = [
        OwnedRoute { tid: 0, ..last },
        OwnedRoute {
            tid: valid[0].tid,
            ..last
        },
        OwnedRoute { epoch: 0, ..last },
        OwnedRoute {
            epoch: last.epoch + 1,
            ..last
        },
        OwnedRoute { task: 0, ..last },
        OwnedRoute {
            task: valid[0].task,
            ..last
        },
        OwnedRoute {
            task: last.task.wrapping_add(8),
            ..last
        },
        OwnedRoute { state: 0, ..last },
        OwnedRoute {
            state: valid[0].state,
            ..last
        },
        OwnedRoute {
            ready_slot: -1,
            ..last
        },
        OwnedRoute {
            ready_slot: valid[0].ready_slot,
            ..last
        },
        OwnedRoute {
            ready_slot: last.ready_slot + 7,
            ..last
        },
        OwnedRoute { allowed: 4, ..last },
        OwnedRoute { slot: -1, ..last },
        OwnedRoute { slot: 5, ..last },
        OwnedRoute { slot: 0, ..last },
    ];
    for route in invalid {
        let mut bad = valid;
        bad[2] = route;
        rejected(&leases, &coord, &handles, &bad, 3);
    }

    close_task(&coord, &handles[2]);
    rejected(&leases, &coord, &handles, &valid, 3);
    assert_eq!(state_of(&leases), (0, 0, false, 0));

    let anon = [Route {
        allowed: 1,
        slot: 0,
        rank: 1,
    }];
    // SAFETY: `anon` is a valid immutable slice for this call.
    let anon_gen = unsafe { fk_leases_begin(&leases, anon.as_ptr(), anon.len(), 1) };
    assert_eq!(anon_gen, 1);
    let anon_state = state_of(&leases);
    rejected(&leases, &coord, &handles, &valid[..1], 3);
    assert_eq!(state_of(&leases), anon_state);
    assert_eq!(fk_leases_end(&leases, anon_gen), 0);

    let generation = begin_owned(&leases, &coord, &valid[..1], 3);
    assert_eq!((generation, state_of(&leases)), (2, (2, 3, true, 0)));
    assert_eq!(begin_owned(&leases, &coord, &valid[..1], 3), 0);
    // SAFETY: `anon` remains valid for this call.
    let anon_retry = unsafe { fk_leases_begin(&leases, anon.as_ptr(), anon.len(), 1) };
    assert_eq!((anon_retry, state_of(&leases)), (0, (2, 3, true, 0)));
    assert_eq!(fk_leases_end(&leases, generation), 0);

    let generation = begin_owned(&leases, &coord, &valid[..1], 3);
    claim_expect(&leases, generation, 0, 0, &handles[0], 101);
    assert_eq!(fk_leases_end(&leases, generation), 1);
    let ended = state_of(&leases);
    assert_eq!(ended, (3, 3, false, 1));
    let mut bad = [valid[0]];
    bad[0].epoch = valid[0].epoch + 1;
    rejected(&leases, &coord, &handles, &bad, 3);

    leases.state.lock().unwrap().generation = u64::MAX;
    rejected(&leases, &coord, &handles, &valid[..1], 3);
    assert_eq!(state_of(&leases), (u64::MAX, 3, false, 1));
    leases.state.lock().unwrap().generation = ended.0;
    let retry = begin_owned(&leases, &coord, &valid[..1], 3);
    assert_eq!((retry, state_of(&leases)), (4, (4, 3, true, 0)));
    assert_eq!(fk_leases_end(&leases, retry), 0);
}

#[test]
fn owned_selection_rank_fifo_masks_binding_dispatch_and_cleanup() {
    let coord = ExitCoordinator::default();
    let (_queue, handles) = setup(&coord, 20, &[21, 22, 23, 24, 25]);
    let routes = [
        handles[0].route(0, 10, 1, 201),
        handles[1].route(1, 10, 1, 202),
        handles[2].route(2, 10, 2, 203),
        handles[3].route(3, 5, 3, 204),
        handles[4].route(4, 1, 3, 205),
    ];
    let leases = new_leases();
    let generation = begin_owned(&leases, &coord, &routes, 3);
    assert_eq!((generation, state_of(&leases)), (1, (1, 3, true, 0)));
    assert!(task_counts(&handles).iter().all(|&count| count == 3));
    let calls = AtomicUsize::new(0);
    let context = std::ptr::from_ref(&calls) as usize;
    // SAFETY: `leases` is live, `context` points to the stack counter for this
    // call, and the callback does not unwind.
    let consumed =
        unsafe { fk_leases_dispatch(&leases, generation, 0, 10, count_anonymous, context) };
    assert_eq!((consumed, calls.load(Ordering::Relaxed)), (0, 0));
    assert_eq!(state_of(&leases), (1, 3, true, 0));
    assert_eq!(claim_all(&leases, 0, 0), (None, None));
    assert_eq!(claim_all(&leases, generation + 1, 0), (None, None));
    assert_eq!(claim_all(&leases, generation, 64), (None, None));
    assert_eq!(claim_all(&leases, generation, 2), (None, None));

    claim_expect(&leases, generation, 0, 0, &handles[0], 201);
    claim_expect(&leases, generation, 0, 1, &handles[1], 202);
    claim_expect(&leases, generation, 1, 2, &handles[2], 203);
    claim_expect(&leases, generation, 1, 3, &handles[3], 204);
    claim_expect(&leases, generation, 0, 4, &handles[4], 205);
    assert_eq!(claim_all(&leases, generation, 0), (None, None));
    for (index, handle) in handles.iter().enumerate() {
        assert_eq!(fk_task_status(&handle.task), 0);
        assert_eq!(fk_task_ready_slot(&handle.task), index as i32);
    }
    assert_eq!(fk_leases_end(&leases, generation), 5);
    assert_eq!(fk_leases_end(&leases, generation), -1);
    assert_eq!(claim_all(&leases, generation, 0), (None, None));
    assert!(task_counts(&handles).iter().all(|&count| count == 2));
    assert_eq!(begin_owned(&leases, &coord, &routes[..1], 3), 2);
    assert_eq!(task_counts(&handles), [3, 2, 2, 2, 2]);
    drop(leases);
    assert!(task_counts(&handles).iter().all(|&count| count == 2));
}

#[test]
fn owned_claim_skips_ineligible_and_predicate_rejected_routes() {
    let coord = ExitCoordinator::default();
    let (_queue, handles) = setup(&coord, 30, &[31, 32, 33]);
    let routes = [
        handles[0].route(0, 10, 1, 301),
        handles[1].route(1, 5, 1, 302),
        handles[2].route(2, 1, 1, 303),
    ];
    let leases = new_leases();
    let generation = begin_owned(&leases, &coord, &routes, 1);
    assert_ne!(generation, 0);

    fk_task_set_status(&handles[0].task, 2);
    claim_expect(&leases, generation, 0, 1, &handles[1], 302);
    assert_eq!(fk_task_status(&handles[0].task), 2);
    assert_eq!(fk_task_ready_slot(&handles[0].task), 0);
    fk_task_set_status(&handles[0].task, 0);

    let mut rejected_binding = None;
    let slot = leases.claim_filtered(generation, 0, |slot, binding| {
        if slot != 0 {
            return true;
        }
        rejected_binding = binding;
        false
    });
    assert_eq!(slot, Some(2));
    assert_eq!(rejected_binding, Some(handles[0].binding(301)));
    claim_expect(&leases, generation, 0, 0, &handles[0], 301);
    assert_eq!(claim_all(&leases, generation, 0), (None, None));
    assert_eq!(fk_leases_end(&leases, generation), 3);
    for (index, handle) in handles.iter().enumerate() {
        assert_eq!(fk_task_status(&handle.task), 0);
        assert_eq!(fk_task_ready_slot(&handle.task), index as i32);
        assert_eq!(Arc::strong_count(&handle.task), 2);
    }
}

#[test]
fn closed_dequeued_and_torn_down_routes_are_skipped_unconsumed() {
    let coord = Arc::new(ExitCoordinator::default());
    let (mut queue, handles) = setup(&coord, 40, &[41, 42, 43, 44]);
    let routes = [
        handles[0].route(0, 30, 1, 401),
        handles[1].route(1, 20, 1, 402),
        handles[2].route(2, 10, 1, 403),
        handles[3].route(3, 5, 1, 404),
    ];
    let leases = new_leases();
    let generation = begin_owned(&leases, &coord, &routes, 1);
    assert_ne!(generation, 0);
    close_task(&coord, &handles[0]);
    assert_eq!(fk_ready_pop(&mut queue), handles[0].ready_slot);
    assert_eq!(fk_ready_pop(&mut queue), handles[1].ready_slot);
    assert_eq!(fk_task_ready_slot(&handles[1].task), -1);
    claim_expect(&leases, generation, 0, 2, &handles[2], 403);
    drop(coord);
    assert_eq!(claim_all(&leases, generation, 0), (None, None));
    assert_eq!(fk_leases_end(&leases, generation), 1);
    assert_eq!(task_counts(&handles), [1, 1, 1, 1]);
    for handle in &handles {
        assert_eq!(fk_task_status(&handle.task), 0);
    }
}

#[test]
fn concurrent_claims_and_close_stay_unique_and_legal() {
    let coord = ExitCoordinator::default();
    let (_queue, handles) = setup(&coord, 50, &[51, 52, 53]);
    let routes = [
        handles[0].route(0, 30, 1, 501),
        handles[1].route(1, 20, 1, 502),
        handles[2].route(2, 10, 1, 503),
    ];
    let leases = new_leases();
    let generation = begin_owned(&leases, &coord, &routes, 1);
    assert_ne!(generation, 0);
    let (slots, closed) = race_claims(&leases, generation, 6, None);
    assert!(closed.is_none());
    let mut raced: Vec<i32> = slots.into_iter().flatten().collect();
    raced.sort_unstable();
    assert_eq!(raced, [0, 1, 2]);
    assert_eq!(fk_leases_end(&leases, generation), 3);
    assert!(task_counts(&handles).iter().all(|&count| count == 2));

    let generation = begin_owned(&leases, &coord, &routes, 1);
    assert_eq!(generation, 2);
    let close_tid = handles[0].tid;
    let close_epoch = handles[0].epoch;
    let (slots, closed) = race_claims(
        &leases,
        generation,
        3,
        Some((&coord, close_tid, close_epoch)),
    );
    assert_eq!(closed, Some(1));
    let mut raced: Vec<i32> = slots.into_iter().flatten().collect();
    raced.sort_unstable();
    let expected = if raced.contains(&0) {
        vec![0, 1, 2]
    } else {
        vec![1, 2]
    };
    assert_eq!(raced, expected);
    assert_eq!(leases.claim_filtered(generation, 0, |_, _| true), None);
    assert_eq!(fk_leases_end(&leases, generation), raced.len() as i32);
    for handle in &handles {
        assert_eq!(fk_task_status(&handle.task), 0);
    }
    assert_eq!(task_counts(&handles), [1, 2, 2]);
}
