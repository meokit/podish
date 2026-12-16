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
use std::sync::atomic::{AtomicU32, Ordering};
use std::sync::Arc;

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
    Outcome { run_counts, runs }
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
    assert_eq!(outcome.runs[8].lane, 1);
    assert_eq!(outcome.runs[8].slot, slot as u32);
    assert_eq!(outcome.runs[8].kind, FK_CPU_FOLLOWUP_LOCAL_FUTEX);
    assert_eq!(outcome.runs[8].ticket, ticket);
    assert_eq!(outcome.runs[9].size, 0);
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
        let task_ref = fixture.task(0);
        assert_eq!(fk_task_status(task_ref), 1);
        assert_eq!(fk_task_ready_slot(task_ref), -1);
        assert_eq!(fk_task_async_phase(task_ref, task.operation), PHASE_CLAIMED);
        assert_eq!(fk_task_async_wake(task_ref, task.operation), 0);
        assert_eq!(fk_task_async_cancel(task_ref, task.operation), 1);
        assert_eq!(fk_task_async_phase(task_ref, task.operation), PHASE_NONE);
        assert_eq!(fk_task_status(task_ref), 1);
        assert_eq!(fk_task_async_cancel(task_ref, task.operation), 0);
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
