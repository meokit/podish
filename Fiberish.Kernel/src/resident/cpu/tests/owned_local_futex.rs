use super::*;

use crate::exit::{
    fk_exit_group_register, fk_exit_task_close, fk_exit_task_register_owned, ExitCoordinator,
};
use crate::futex::{
    fk_futex_count, fk_futex_drain, fk_futex_register, fk_futex_wake_parallel, Completion, Key,
    Table,
};
use crate::lanes::{fk_lanes_begin_owned, fk_lanes_end, OwnedRoute};
use crate::task::{
    fk_process_write, fk_task_async_cancel, fk_task_async_park, fk_task_async_phase,
    fk_task_async_retire, fk_task_async_wake, fk_task_new, fk_task_ready_slot, fk_task_set_status,
    fk_task_status, Process, Task, PHASE_CLAIMED, PHASE_NONE, PHASE_PARKED, PHASE_READY,
};
use std::sync::atomic::{AtomicBool, AtomicU32, Ordering};
use std::sync::Arc;
use std::thread;

const TGID: i32 = 0x5100;
const FIRST_TID: i32 = 0x5101;
const LANES: u32 = 2;
const DISPATCH_GENERATION: u64 = 0x900;

struct OwnedTask {
    task: Arc<Task>,
    tid: i32,
    epoch: u64,
    operation: i64,
    ticket: u64,
}

impl OwnedTask {
    fn identity(&self) -> u64 {
        Arc::as_ptr(&self.task) as usize as u64
    }
}

struct Fixture {
    coord: ExitCoordinator,
    tasks: Vec<OwnedTask>,
    table: Table,
    key: Key,
}

impl Fixture {
    fn new(tids: &[i32]) -> Self {
        let process = Process::default();
        assert_eq!(fk_process_write(&process, 0, TGID), 0);
        let coord = ExitCoordinator::default();
        let group = fk_exit_group_register(&coord, TGID);
        assert_ne!(group, 0);
        let table = Table::default();
        let key = Key::private(0x7000, 4096);
        let mut tasks = Vec::with_capacity(tids.len());
        for &tid in tids {
            let raw = fk_task_new(&process, tid);
            assert!(!raw.is_null());
            // SAFETY: raw is the factory pointer with its reference live.
            let epoch = unsafe { fk_exit_task_register_owned(&coord, tid, TGID, group, raw) };
            assert_ne!(epoch, 0);
            // SAFETY: adopt the factory's single strong reference once.
            let task = unsafe { Arc::from_raw(raw) };
            fk_task_set_status(&task, 2);
            assert_eq!(fk_task_status(&task), 2);
            assert_eq!(fk_task_ready_slot(&task), -1);
            let operation = fk_task_async_park(&task);
            assert!(operation > 0);
            let mut ticket = 0u64;
            assert!(fk_futex_register(&table, key, 1, 0, 0, &mut ticket) >= 0);
            assert_ne!(ticket, 0);
            tasks.push(OwnedTask {
                task,
                tid,
                epoch,
                operation,
                ticket,
            });
        }
        Self {
            coord,
            tasks,
            table,
            key,
        }
    }

    fn task(&self, index: usize) -> &Task {
        self.tasks[index].task.as_ref()
    }

    fn route(&self, index: usize, request: &SliceRequest, rank: i32) -> OwnedRoute {
        let task = &self.tasks[index];
        OwnedRoute {
            ticket: task.ticket,
            allowed: 1 << 1,
            preferred: 1,
            rank,
            epoch: task.epoch,
            task: task.identity(),
            state: request.cpu,
            operation: task.operation,
            tid: task.tid,
            reserved: 0,
        }
    }

    fn begin(&self, routes: &[OwnedRoute], cpus: u32) -> i32 {
        let (table, coord) = (&self.table, &self.coord);
        // SAFETY: routes is an immutable slice for this call only.
        unsafe { fk_lanes_begin_owned(table, coord, routes.as_ptr(), routes.len(), cpus) }
    }

    fn end(&self) {
        fk_lanes_end(&self.table);
    }

    // Wake the first count waiters (FIFO on the single key), leaving spare
    // waiters queued.
    fn wake(&self, count: usize) {
        let count = count as i32;
        assert_eq!(
            fk_futex_wake_parallel(&self.table, self.key, 1, count),
            count
        );
        assert_eq!(
            fk_futex_count(&self.table, self.key),
            self.tasks.len() as i32 - count
        );
    }

    fn drain_ready(&self, expected: usize) {
        let mut output = [Completion::default(); 2];
        let out = output.as_mut_ptr();
        // SAFETY: output holds exclusive writable completion capacity.
        assert_eq!(
            unsafe { fk_futex_drain(&self.table, self.key, out, 2) },
            expected as i32
        );
        assert_eq!(unsafe { fk_futex_drain(&self.table, self.key, out, 2) }, 0);
    }
}

struct Outcome {
    run_counts: [u32; 2],
    runs: [FkCpuBorrowedRunV1; 16],
    max_runs: u32,
}

fn candidate_request(
    candidate: &TestSetup,
    slot: u32,
    task: &OwnedTask,
    kernel_task: u64,
) -> SliceRequest {
    let mut request = candidate.request(slot, LANES);
    request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
    request.task = task.identity();
    request.kernel_task = kernel_task;
    request.dispatch_generation = DISPATCH_GENERATION;
    request.flags = CPU_SLICE_FLAG_NATIVE_SERVICES;
    request
}

fn run_local(
    fixture: &Fixture,
    requests: &mut [SliceRequest],
    candidate_results: &mut [SliceResult],
    tickets: &[u64],
) -> Outcome {
    assert_eq!(requests.len(), candidate_results.len());
    assert_eq!(requests.len(), tickets.len());
    let stop = AtomicU32::new(0);
    let stop_handle = &stop as *const AtomicU32 as usize as u64;
    for request in requests.iter_mut() {
        request.stop = stop_handle;
    }
    let primary = TestSetup::new(LANES as usize);
    let mut primary_requests = [SliceRequest::default(), primary.request(1, LANES)];
    primary_requests[1].pinned_cpu = 1;
    primary_requests[1].dispatch_generation = DISPATCH_GENERATION;
    primary_requests[1].stop = stop_handle;
    primary.context.gate_lane.store(1, Ordering::Relaxed);
    primary.context.gate_open.store(false, Ordering::Release);
    let mut results = [SliceResult::default(); 2];
    let mut timings = [FkCpuLaneTimingV1::default(); 2];
    let mut runs = [FkCpuBorrowedRunV1::default(); 16];
    let mut run_counts = [0u32; 2];
    let plan = followup_plan!(
        FK_CPU_FOLLOWUP_LOCAL_FUTEX,
        requests,
        candidate_results,
        8,
        16,
        &mut runs,
        &mut run_counts,
        LANES,
        stop_handle,
        &fixture.table as *const Table as usize as u64,
        tickets.as_ptr() as usize as u64,
        0,
    );
    let pool = new_pool(LANES);
    let mut guard = ActivePoolGuard::with_gate(pool, &primary.context.gate_open);
    let generation = begin_split(pool, &primary_requests, &mut results, &mut timings, &plan);
    guard.activate(generation);
    assert_ne!(generation, 0);
    fixture.wake(requests.len());
    primary.context.gate_open.store(true, Ordering::Release);
    let end = guard.advance_until_terminal();
    drop(guard);
    assert_eq!(end, 1);
    assert_eq!(results[1].exit, CPU_SLICE_EXIT_BUDGET);
    let completed = primary.context.completed.load(Ordering::SeqCst);
    assert_eq!(completed & 0b10, 0b10);
    assert!(!primary.context.timed_out.load(Ordering::Acquire));
    Outcome {
        run_counts,
        runs,
        max_runs: 8,
    }
}

fn assert_local_run(
    candidate: &TestSetup,
    results: &[SliceResult],
    outcome: &Outcome,
    slot: usize,
    task: &OwnedTask,
    request: &SliceRequest,
    ticket: u64,
) {
    assert_eq!(outcome.run_counts, [0, 1]);
    let used = outcome.max_runs as usize;
    assert_eq!(outcome.runs[used].lane, 1);
    assert_eq!(outcome.runs[used].slot, slot as u32);
    assert_eq!(outcome.runs[used].kind, FK_CPU_FOLLOWUP_LOCAL_FUTEX);
    assert_eq!(outcome.runs[used].ticket, ticket);
    assert_eq!(outcome.runs[used + 1].size, 0);
    assert_eq!(results[slot].pc, 0x1001);
    assert_eq!(candidate.context.entered.load(Ordering::SeqCst), 0b10);
    let observed = candidate.context.observed.lock().unwrap().clone();
    assert_eq!(observed.len(), 1);
    let record = observed[0];
    assert_eq!(record.lane, 1);
    assert_eq!(record.task, task.identity());
    assert_eq!(record.cpu, request.cpu);
    assert_eq!(record.kernel_task, request.kernel_task);
    assert_eq!(record.flags, CPU_SLICE_FLAG_LOCAL_FUTEX_RESUME);
}

fn assert_no_run(
    fixture: &Fixture,
    candidate: &TestSetup,
    results: &[SliceResult],
    outcome: &Outcome,
    expected_phases: &[i32],
    drained: usize,
) {
    assert_eq!(outcome.run_counts, [0, 0]);
    assert!(outcome.runs.iter().all(|run| run.size == 0));
    assert_eq!(candidate.context.entered.load(Ordering::SeqCst), 0);
    assert_eq!(candidate.context.completed.load(Ordering::SeqCst), 0);
    assert!(candidate.context.observed.lock().unwrap().is_empty());
    let default_result = SliceResult::default();
    assert!(results.iter().all(|result| *result == default_result));
    for (index, task) in fixture.tasks.iter().enumerate() {
        let task_ref = fixture.task(index);
        assert_eq!(fk_task_status(task_ref), 2);
        assert_eq!(fk_task_ready_slot(task_ref), -1);
        assert_eq!(
            fk_task_async_phase(task_ref, task.operation),
            expected_phases[index]
        );
    }
    fixture.drain_ready(drained);
}

fn assert_claimed_and_cancel(fixture: &Fixture, index: usize) {
    let task = &fixture.tasks[index];
    let task_ref = fixture.task(index);
    assert_eq!(fk_task_status(task_ref), 1);
    assert_eq!(fk_task_ready_slot(task_ref), -1);
    assert_eq!(fk_task_async_phase(task_ref, task.operation), PHASE_CLAIMED);
    assert_eq!(fk_task_async_wake(task_ref, task.operation), 0);
    assert_eq!(fk_task_async_cancel(task_ref, task.operation), 1);
    assert_eq!(fk_task_async_phase(task_ref, task.operation), PHASE_NONE);
    assert_eq!(fk_task_status(task_ref), 1);
    assert_eq!(fk_task_async_cancel(task_ref, task.operation), 0);
}

type TwoCandidates = (
    [SliceRequest; 2],
    [OwnedRoute; 2],
    [u64; 2],
    [SliceResult; 2],
);

fn two_candidates(fixture: &Fixture, candidate: &TestSetup) -> TwoCandidates {
    let requests = [
        candidate_request(candidate, 0, &fixture.tasks[0], 0),
        candidate_request(candidate, 1, &fixture.tasks[1], 0),
    ];
    let routes = [
        fixture.route(0, &requests[0], 0),
        fixture.route(1, &requests[1], 0),
    ];
    let tickets = [fixture.tasks[0].ticket, fixture.tasks[1].ticket];
    (requests, routes, tickets, [SliceResult::default(); 2])
}

#[test]
fn owned_local_futex_claims_waiting_once_and_keeps_ready_until_owner_cancel() {
    for nonzero_kernel_task in [false, true] {
        let fixture = Fixture::new(&[FIRST_TID]);
        let candidate = TestSetup::new(1);
        let task = &fixture.tasks[0];
        let kernel_task = if nonzero_kernel_task {
            task.identity()
        } else {
            0
        };
        let mut requests = [candidate_request(&candidate, 0, task, kernel_task)];
        let mut candidate_results = [SliceResult::default(); 1];
        let tickets = [task.ticket];
        let route = fixture.route(0, &requests[0], 0);
        assert_eq!(fixture.begin(&[route], LANES), 1);
        let outcome = run_local(&fixture, &mut requests, &mut candidate_results, &tickets);
        fixture.end();

        assert_local_run(
            &candidate,
            &candidate_results,
            &outcome,
            0,
            task,
            &requests[0],
            tickets[0],
        );
        fixture.drain_ready(1);
        assert_claimed_and_cancel(&fixture, 0);
    }
}

#[derive(Clone, Copy, Debug)]
enum Reject {
    Cancel,
    Replace,
    Retire,
    Wake,
    ClosedZeroKernel,
    ClosedNonzeroKernel,
    TaskMismatch,
    CpuMismatch,
    KernelTaskMismatch,
}

#[test]
fn owned_local_futex_skips_stale_or_mismatched_candidates_without_claim() {
    use Reject::*;
    for case in [
        Cancel,
        Replace,
        Retire,
        Wake,
        ClosedZeroKernel,
        ClosedNonzeroKernel,
        TaskMismatch,
        CpuMismatch,
        KernelTaskMismatch,
    ] {
        let fixture = Fixture::new(&[FIRST_TID, FIRST_TID + 1]);
        let candidate = TestSetup::new(2);
        let task = &fixture.tasks[0];
        let mut request = candidate_request(&candidate, 0, task, 0);
        let route = fixture.route(0, &request, 0);
        match case {
            ClosedNonzeroKernel => request.kernel_task = task.identity(),
            TaskMismatch => request.task = fixture.tasks[1].identity(),
            CpuMismatch => request.cpu = candidate.request(1, LANES).cpu,
            KernelTaskMismatch => request.kernel_task = fixture.tasks[1].identity(),
            _ => {}
        }
        let mut requests = [request];
        let mut candidate_results = [SliceResult::default(); 1];
        let tickets = [task.ticket];
        assert_eq!(fixture.begin(&[route], LANES), 1);
        let mut replacement = 0;
        match case {
            Cancel => {
                assert_eq!(fk_task_async_cancel(fixture.task(0), task.operation), 1);
            }
            Replace => {
                assert_eq!(fk_task_async_cancel(fixture.task(0), task.operation), 1);
                replacement = fk_task_async_park(fixture.task(0));
                assert_ne!(replacement, 0);
                assert_ne!(replacement, task.operation);
            }
            Retire => {
                assert_eq!(fk_task_async_retire(fixture.task(0)), task.operation);
            }
            Wake => {
                assert_eq!(fk_task_async_wake(fixture.task(0), task.operation), 1);
            }
            ClosedZeroKernel | ClosedNonzeroKernel => {
                assert_eq!(fk_exit_task_close(&fixture.coord, task.tid, task.epoch), 1);
            }
            TaskMismatch | CpuMismatch | KernelTaskMismatch => {}
        }
        let outcome = run_local(&fixture, &mut requests, &mut candidate_results, &tickets);
        fixture.end();
        if replacement != 0 {
            assert_eq!(
                fk_task_async_phase(fixture.task(0), replacement),
                PHASE_PARKED
            );
        }
        let expected_phase = match case {
            Cancel | Replace => PHASE_NONE,
            Wake => PHASE_READY,
            _ => PHASE_PARKED,
        };
        assert_no_run(
            &fixture,
            &candidate,
            &candidate_results,
            &outcome,
            &[expected_phase, PHASE_PARKED],
            1,
        );
    }
}

#[test]
fn owned_local_futex_rejects_swapped_plan_tickets_before_claim() {
    let fixture = Fixture::new(&[FIRST_TID, FIRST_TID + 1]);
    let candidate = TestSetup::new(2);
    let (mut requests, routes, mut tickets, mut candidate_results) =
        two_candidates(&fixture, &candidate);
    tickets.swap(0, 1);
    assert_eq!(fixture.begin(&routes, LANES), 1);
    let outcome = run_local(&fixture, &mut requests, &mut candidate_results, &tickets);
    fixture.end();
    assert_no_run(
        &fixture,
        &candidate,
        &candidate_results,
        &outcome,
        &[PHASE_PARKED, PHASE_PARKED],
        2,
    );
}

#[test]
fn owned_local_futex_higher_rank_stale_falls_through_to_eligible() {
    let fixture = Fixture::new(&[FIRST_TID, FIRST_TID + 1]);
    let candidate = TestSetup::new(2);
    let (mut requests, mut routes, tickets, mut candidate_results) =
        two_candidates(&fixture, &candidate);
    routes[0].rank = 5;
    routes[1].rank = 1;
    assert_eq!(fixture.begin(&routes, LANES), 1);
    assert_eq!(
        fk_exit_task_close(&fixture.coord, fixture.tasks[0].tid, fixture.tasks[0].epoch),
        1
    );
    let outcome = run_local(&fixture, &mut requests, &mut candidate_results, &tickets);
    fixture.end();

    assert_local_run(
        &candidate,
        &candidate_results,
        &outcome,
        1,
        &fixture.tasks[1],
        &requests[1],
        tickets[1],
    );
    assert_eq!(candidate_results[0], SliceResult::default());

    let stale = fixture.task(0);
    assert_eq!(fk_task_status(stale), 2);
    assert_eq!(
        fk_task_async_phase(stale, fixture.tasks[0].operation),
        PHASE_PARKED
    );
    let eligible = fixture.task(1);
    assert_eq!(fk_task_status(eligible), 1);
    assert_eq!(fk_task_ready_slot(eligible), -1);
    assert_eq!(
        fk_task_async_phase(eligible, fixture.tasks[1].operation),
        PHASE_CLAIMED
    );
    fixture.drain_ready(2);
}

const EARLY_DONE: &str = "owned local futex candidate did not execute before owner Advance";

struct OpenGate<'a>(&'a AtomicBool);
impl Drop for OpenGate<'_> {
    fn drop(&mut self) {
        self.0.store(true, Ordering::Release);
    }
}

struct LanesEnd<'a>(&'a Fixture);
impl Drop for LanesEnd<'_> {
    fn drop(&mut self) {
        self.0.end();
    }
}

#[derive(Clone, Copy)]
enum Early {
    Normal,
    Higher,
    Mode2,
    Stepping,
    Service,
}

fn run_early(fixture: &Fixture, candidate: &TestSetup, requests: &mut [SliceRequest], case: Early) {
    let expect_slot = usize::from(matches!(case, Early::Higher));
    let stop = AtomicU32::new(0);
    let stop_handle = &stop as *const AtomicU32 as usize as u64;
    for request in requests.iter_mut() {
        request.stop = stop_handle;
    }
    let mut routes = [fixture.route(0, &requests[0], 0); 2];
    for (slot, request) in requests.iter().enumerate() {
        routes[slot] = fixture.route(slot, request, 0);
    }
    if matches!(case, Early::Higher) {
        routes[0].rank = 5;
        routes[1].rank = 0;
    }
    let routes = &routes[..requests.len()];
    let tickets = [
        fixture.tasks[0].ticket,
        fixture.tasks.get(1).map_or(0, |t| t.ticket),
    ];

    let primary = TestSetup::new(LANES as usize);
    let primary_task = TestTask::new(1);
    let primary_ctx = &primary.context;
    let candidate_ctx = &candidate.context;
    primary_ctx.gate_lane.store(1, Ordering::Relaxed);
    primary_ctx.gate_open.store(false, Ordering::Release);
    primary_ctx.consumed_work.store(29, Ordering::Relaxed);
    candidate_ctx.consumed_work.store(13, Ordering::Relaxed);
    if matches!(case, Early::Service) {
        let exit = &primary_ctx.exit_override;
        exit.store(CPU_SLICE_EXIT_SERVICE as i32, Ordering::Relaxed);
        primary_ctx.status_override.store(3, Ordering::Relaxed);
    }
    let mut primary_request = primary.request(1, LANES);
    primary_request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
    primary_request.flags = CPU_SLICE_FLAG_NATIVE_SERVICES;
    if matches!(case, Early::Stepping) {
        primary_request.flags |= CPU_SLICE_FLAG_STEPPING;
    }
    primary_request.pinned_cpu = 1;
    primary_request.dispatch_generation = DISPATCH_GENERATION;
    primary_request.stop = stop_handle;
    primary_request.kernel_task = primary_task.handle();
    let primary_requests = [SliceRequest::default(), primary_request];

    assert_eq!(fixture.begin(routes, LANES), 1);
    let lanes = LanesEnd(fixture);
    let mut cand_out = [SliceResult::default(); 2];
    let mut runs = [FkCpuBorrowedRunV1::default(); 16];
    let mut run_counts = [0u32; 2];
    let plan = followup_plan!(
        FK_CPU_FOLLOWUP_LOCAL_FUTEX,
        requests,
        &mut cand_out,
        1,
        16,
        &mut runs,
        &mut run_counts,
        LANES,
        stop_handle,
        &fixture.table as *const Table as usize as u64,
        tickets.as_ptr() as usize as u64,
        0,
    );
    let mut results = [SliceResult::default(); 2];
    let mut timings = [FkCpuLaneTimingV1::default(); 2];
    let pool = new_pool(LANES);
    let mut guard = ActivePoolGuard::with_gate(pool, &primary_ctx.gate_open);
    let generation = begin_split(pool, &primary_requests, &mut results, &mut timings, &plan);
    guard.activate(generation);
    assert_ne!(generation, 0);
    bounded_wait(
        || primary_ctx.entered.load(Ordering::SeqCst) & 0b10 != 0,
        "gated primary did not enter",
    );
    if matches!(case, Early::Higher) {
        let task = &fixture.tasks[0];
        assert_eq!(fk_task_async_cancel(fixture.task(0), task.operation), 1);
    }
    fixture.wake(requests.len());

    let terminal = match case {
        Early::Normal | Early::Higher => {
            primary_ctx.gate_open.store(true, Ordering::Release);
            bounded_wait(
                || {
                    candidate_ctx.entered.load(Ordering::SeqCst) & 0b10 != 0
                        && candidate_ctx.completed.load(Ordering::SeqCst) & 0b10 != 0
                },
                EARLY_DONE,
            );
            let primary_ids = primary_ctx.ids.lock().unwrap().clone();
            let candidate_ids = candidate_ctx.ids.lock().unwrap().clone();
            assert_eq!((primary_ids.len(), candidate_ids.len()), (1, 1));
            let (p, c) = (&primary_ids[0], &candidate_ids[0]);
            assert_eq!((p.0, c.0), (1, 1));
            assert_eq!(p.1, c.1);
            assert_ne!(p.1, thread::current().id());
            guard.advance(1)
        }
        Early::Mode2 => {
            let gate = &primary_ctx.gate_open;
            thread::scope(|scope| {
                let stop = &stop;
                let watcher = scope.spawn(move || {
                    let _open = OpenGate(gate);
                    bounded_wait(
                        || stop.load(Ordering::Acquire) & 2 != 0,
                        "mode2 urgent stop bit was not posted",
                    );
                });
                let end = guard.advance(2);
                watcher.join().unwrap();
                end
            })
        }
        Early::Stepping | Early::Service => {
            primary_ctx.gate_open.store(true, Ordering::Release);
            assert_eq!(guard.advance(1), 3);
            guard.advance(1)
        }
    };
    assert_eq!(terminal, 1);
    drop(lanes);
    let service = matches!(case, Early::Service);
    let exits = [CPU_SLICE_EXIT_BUDGET, CPU_SLICE_EXIT_SERVICE];
    assert_eq!(results[1].exit, exits[usize::from(service)]);
    assert_eq!(results[1].status, if service { 3 } else { 1 });
    assert_eq!(results[1].consumed_work, 29);

    let outcome = Outcome {
        run_counts,
        runs,
        max_runs: 1,
    };
    if matches!(case, Early::Mode2) {
        assert_no_run(fixture, candidate, &cand_out, &outcome, &[PHASE_PARKED], 1);
        let task = &fixture.tasks[0];
        let task_ref = fixture.task(0);
        assert_eq!(fk_task_async_cancel(task_ref, task.operation), 1);
        assert_eq!(fk_task_async_phase(task_ref, task.operation), PHASE_NONE);
        assert_eq!(fk_task_status(task_ref), 2);
        return;
    }
    assert_local_run(
        candidate,
        &cand_out,
        &outcome,
        expect_slot,
        &fixture.tasks[expect_slot],
        &requests[expect_slot],
        tickets[expect_slot],
    );
    assert_eq!(cand_out[expect_slot].consumed_work, 13);
    fixture.drain_ready(requests.len());
    assert_claimed_and_cancel(fixture, expect_slot);
}

fn run_single(case: Early, nonzero_kernel_task: bool) {
    let fixture = Fixture::new(&[FIRST_TID]);
    let candidate = TestSetup::new(1);
    let task = &fixture.tasks[0];
    let kernel_task = if nonzero_kernel_task {
        task.identity()
    } else {
        0
    };
    let mut requests = [candidate_request(&candidate, 0, task, kernel_task)];
    let flags = [
        CPU_SLICE_FLAG_NATIVE_SERVICES,
        CPU_SLICE_FLAG_LOCAL_FUTEX_RESUME,
    ];
    requests[0].flags = flags[usize::from(nonzero_kernel_task)];
    run_early(&fixture, &candidate, &mut requests, case);
}

#[test]
fn hosted_worker_runs_owned_local_futex_before_owner_advance() {
    for nonzero_kernel_task in [false, true] {
        run_single(Early::Normal, nonzero_kernel_task);
    }
}

#[test]
fn hosted_worker_skips_canceled_higher_rank_owned_local_futex_before_owner_advance() {
    let fixture = Fixture::new(&[FIRST_TID, FIRST_TID + 1]);
    let candidate = TestSetup::new(2);
    let (mut requests, ..) = two_candidates(&fixture, &candidate);
    run_early(&fixture, &candidate, &mut requests, Early::Higher);
}

#[test]
fn mode2_drain_while_primary_gated_skips_owned_local_futex() {
    run_single(Early::Mode2, false);
}

#[test]
fn stepping_primary_defers_owned_local_futex_to_owner_followup() {
    run_single(Early::Stepping, false);
}

#[test]
fn service_primary_defers_owned_local_futex_to_owner_followup() {
    run_single(Early::Service, false);
}
