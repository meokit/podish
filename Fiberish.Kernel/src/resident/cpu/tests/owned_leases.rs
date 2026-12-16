use super::*;

use crate::exit::{
    fk_exit_group_register, fk_exit_task_close, fk_exit_task_register_owned, ExitCoordinator,
};
use crate::leases::{
    fk_leases_begin_owned, fk_leases_drop, fk_leases_end, fk_leases_new, OwnedRoute,
};
use crate::scheduler::{fk_ready_push, ReadyQueue};
use crate::task::{
    fk_process_write, fk_task_new, fk_task_ready_slot, fk_task_status, Process, Task,
};
use std::sync::atomic::{AtomicU32, Ordering};
use std::sync::Arc;

const TGID: i32 = 40;
const FIRST_TID: i32 = 41;
const LANES: u32 = 2;
const DISPATCH_GENERATION: u64 = 0x900;
const CANDIDATE_LANE: u32 = 1;
const CANDIDATE_ALLOWED: u64 = 1 << CANDIDATE_LANE;

struct OwnedTask {
    task: Arc<Task>,
    epoch: u64,
    tid: i32,
    ready_slot: i32,
}
impl OwnedTask {
    fn handle(&self) -> u64 {
        Arc::as_ptr(&self.task) as usize as u64
    }
    fn status(&self) -> i32 {
        fk_task_status(&self.task)
    }
    fn current_ready_slot(&self) -> i32 {
        fk_task_ready_slot(&self.task)
    }
}
// Coordinator slot, then queue tokens, then Task Arcs drop in field order.
struct OwnedPlan {
    coord: ExitCoordinator,
    _queue: ReadyQueue,
    tasks: Vec<OwnedTask>,
}
impl OwnedPlan {
    fn new(count: usize) -> Self {
        let process = Process::default();
        assert_eq!(fk_process_write(&process, 0, TGID), 0);
        let coord = ExitCoordinator::default();
        let group = fk_exit_group_register(&coord, TGID);
        assert_ne!(group, 0);
        let mut queue = ReadyQueue::default();
        let mut tasks = Vec::with_capacity(count);
        for index in 0..count {
            let tid = FIRST_TID + index as i32;
            let raw = fk_task_new(&process, tid);
            assert!(!raw.is_null());
            // SAFETY: raw owns the factory reference; TGID/TID match the slot.
            let epoch = unsafe { fk_exit_task_register_owned(&coord, tid, TGID, group, raw) };
            assert_ne!(epoch, 0);
            // SAFETY: registration retained its Arc; consume the factory one.
            let task = unsafe { Arc::from_raw(raw) };
            let ready_slot = fk_ready_push(&mut queue, &task);
            assert!(ready_slot >= 0);
            assert_eq!(fk_task_ready_slot(&task), ready_slot);
            tasks.push(OwnedTask {
                task,
                epoch,
                tid,
                ready_slot,
            });
        }
        Self {
            coord,
            _queue: queue,
            tasks,
        }
    }
    fn close(&self, index: usize) {
        let task = &self.tasks[index];
        assert_eq!(fk_exit_task_close(&self.coord, task.tid, task.epoch), 1);
    }
}
struct Harness {
    foreign: TestSetup,
    stop: Box<AtomicU32>,
    owned: OwnedPlan,
    candidates: Vec<TestSetup>,
    requests: Vec<SliceRequest>,
    routes: Vec<OwnedRoute>,
    spare: TestTask,
}
impl Harness {
    fn new(routes: usize) -> Self {
        let foreign = TestSetup::new(1);
        let stop = Box::new(AtomicU32::new(0));
        let stop_handle = &*stop as *const AtomicU32 as usize as u64;
        let owned = OwnedPlan::new(routes);
        let candidates: Vec<TestSetup> = (0..routes).map(|_| TestSetup::new(1)).collect();
        let spare = TestTask::new_tid(0, FIRST_TID + 10);
        let mut requests = Vec::with_capacity(routes);
        let mut routes_out = Vec::with_capacity(routes);
        for (slot, candidate) in candidates.iter().enumerate() {
            let mut request = candidate.request(0, 1);
            let task = owned.tasks[slot].handle();
            request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
            request.task = task;
            request.dispatch_generation = DISPATCH_GENERATION;
            request.stop = stop_handle;
            request.flags = CPU_SLICE_FLAG_NATIVE_SERVICES;
            request.kernel_task = task;
            routes_out.push(OwnedRoute {
                allowed: CANDIDATE_ALLOWED,
                slot: slot as i32,
                rank: 0,
                epoch: owned.tasks[slot].epoch,
                task,
                state: request.cpu,
                tid: owned.tasks[slot].tid,
                ready_slot: owned.tasks[slot].ready_slot,
            });
            requests.push(request);
        }
        Self {
            foreign,
            stop,
            owned,
            candidates,
            requests,
            routes: routes_out,
            spare,
        }
    }
    fn stop_handle(&self) -> u64 {
        &*self.stop as *const AtomicU32 as usize as u64
    }
    fn assert_idle(&self, candidate_results: &[SliceResult], index: usize) {
        let candidate = &self.candidates[index];
        assert_eq!(candidate.context.entered.load(Ordering::SeqCst), 0);
        assert_eq!(candidate.context.completed.load(Ordering::SeqCst), 0);
        assert!(candidate.context.observed.lock().unwrap().is_empty());
        assert_eq!(candidate_results[index], SliceResult::default());
        let task = &self.owned.tasks[index];
        assert_eq!(task.status(), 0);
        assert_eq!(task.current_ready_slot(), task.ready_slot);
    }
    fn run_round(&mut self, plan_count: usize, close: Option<usize>, expect: Option<(usize, i32)>) {
        let primary = TestSetup::new(LANES as usize);
        let primary_task = TestTask::new(1);
        let leases = fk_leases_new();
        assert!(!leases.is_null());
        // SAFETY: live leases/coordinator/routes/queued tokens through round.
        let lease_generation = unsafe {
            fk_leases_begin_owned(
                &*leases,
                &self.owned.coord,
                self.routes.as_ptr(),
                self.routes.len(),
                CANDIDATE_ALLOWED,
            )
        };
        assert_ne!(lease_generation, 0);
        if let Some(index) = close {
            self.owned.close(index);
        }
        for task in &self.owned.tasks {
            assert_eq!(task.status(), 0);
            assert_eq!(task.current_ready_slot(), task.ready_slot);
        }
        let mut candidate_results = vec![SliceResult::default(); self.requests.len()];
        let mut runs = [FkCpuBorrowedRunV1::default(); 2];
        let mut run_counts = [0u32; 2];
        let mut plan = followup_plan!(
            FK_CPU_FOLLOWUP_READY_LEASE,
            &self.requests,
            &mut candidate_results,
            1,
            2,
            &mut runs,
            &mut run_counts,
            LANES,
            self.stop_handle(),
            leases as usize as u64,
            0,
            lease_generation,
        );
        plan.candidate_count = plan_count as u32;
        let mut requests = [SliceRequest::default(), primary.request(1, LANES)];
        requests[1].pinned_cpu = 1;
        requests[1].dispatch_generation = DISPATCH_GENERATION;
        requests[1].stop = self.stop_handle();
        requests[1].kernel_task = primary_task.handle();
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        let pool = new_pool(LANES);
        // All buffers and ready tokens stay live and pinned through terminal end.
        let split = begin_split(pool, &requests, &mut results, &mut timings, &plan);
        assert_ne!(split, 0);
        // SAFETY: unique owner active generation over live pinned buffers.
        assert_eq!(unsafe { fk_cpu_pool_end_v1(pool, split) }, 1);
        // SAFETY: generation ended; both live owners released exactly once.
        let claimed = unsafe { fk_leases_end(&*leases, lease_generation) };
        unsafe {
            fk_leases_drop(leases);
            fk_cpu_pool_drop_v1(pool);
        }
        assert!(!primary.context.timed_out.load(Ordering::Acquire));
        for candidate in &self.candidates {
            assert!(!candidate.context.timed_out.load(Ordering::Acquire));
        }
        let completed = primary.context.completed.load(Ordering::SeqCst);
        assert_eq!(completed & 0b10, 0b10);
        assert_eq!(results[1].exit, CPU_SLICE_EXIT_BUDGET);
        assert_eq!(primary_task.status(), 1);
        assert_eq!(self.foreign.context.entered.load(Ordering::SeqCst), 0);
        assert_eq!(self.spare.status(), 0);
        // SAFETY: spare TestTask owns a live unregistered Task allocation.
        let spare_slot = unsafe { crate::task::fk_task_ready_slot(&*self.spare.task) };
        assert_eq!(spare_slot, -1);
        assert_eq!(claimed, i32::from(expect.is_some()));
        if let Some((slot, status)) = expect {
            assert_eq!(run_counts, [0, 1]);
            assert_eq!(runs[0], FkCpuBorrowedRunV1::default());
            assert_eq!(runs[1].size, BORROWED_RUN_SIZE as u32);
            assert_eq!(runs[1].slot, slot as u32);
            assert_eq!(runs[1].kind, FK_CPU_FOLLOWUP_READY_LEASE);
            let candidate = &self.candidates[slot];
            assert_eq!(candidate.context.entered.load(Ordering::SeqCst), 0b10);
            let observed = candidate.context.observed.lock().unwrap();
            assert_eq!(observed.len(), 1);
            assert_eq!(observed[0].lane, CANDIDATE_LANE);
            assert_eq!(observed[0].task, self.requests[slot].task);
            assert_eq!(observed[0].kernel_task, self.requests[slot].kernel_task);
            drop(observed);
            assert_eq!(candidate_results[slot].exit, CPU_SLICE_EXIT_BUDGET);
            assert_eq!(candidate_results[slot].pc, 0x1001);
            let task = &self.owned.tasks[slot];
            assert_eq!(task.status(), status);
            assert_eq!(task.current_ready_slot(), task.ready_slot);
            for index in 0..self.candidates.len() {
                if index != slot {
                    self.assert_idle(&candidate_results, index);
                }
            }
        } else {
            assert_eq!(run_counts, [0, 0]);
            assert_eq!(runs, [FkCpuBorrowedRunV1::default(); 2]);
            for index in 0..self.candidates.len() {
                self.assert_idle(&candidate_results, index);
            }
        }
    }
}

#[derive(Clone, Copy)]
enum SingleCase {
    LiveZeroKernel,
    LiveEqualKernel,
    ClosedAfterBegin,
    TaskMismatch,
    KernelTaskMismatch,
    CpuMismatch,
}

#[test]
fn owned_ready_lease_requires_live_queued_task_and_matching_request_metadata() {
    for case in [
        SingleCase::LiveZeroKernel,
        SingleCase::LiveEqualKernel,
        SingleCase::ClosedAfterBegin,
        SingleCase::TaskMismatch,
        SingleCase::KernelTaskMismatch,
        SingleCase::CpuMismatch,
    ] {
        let mut harness = Harness::new(1);
        let close = matches!(case, SingleCase::ClosedAfterBegin).then_some(0);
        let expect = match case {
            SingleCase::LiveZeroKernel => {
                harness.requests[0].kernel_task = 0;
                Some((0, 0))
            }
            SingleCase::LiveEqualKernel => Some((0, 1)),
            SingleCase::ClosedAfterBegin => None,
            SingleCase::TaskMismatch => {
                harness.requests[0].task = harness.spare.handle();
                None
            }
            SingleCase::KernelTaskMismatch => {
                harness.requests[0].kernel_task = harness.spare.handle();
                None
            }
            SingleCase::CpuMismatch => {
                let foreign_cpu = harness.foreign.request(0, 1).cpu;
                harness.requests[0].cpu = foreign_cpu;
                None
            }
        };
        harness.run_round(1, close, expect);
    }
}

#[test]
fn highest_rank_stale_candidate_falls_through_to_live_lower_rank() {
    let mut harness = Harness::new(2);
    harness.routes[0].rank = 5;
    harness.routes[1].rank = 0;
    assert_eq!(harness.owned.tasks[0].ready_slot, 0);
    assert_eq!(harness.owned.tasks[1].ready_slot, 1);
    harness.run_round(2, Some(0), Some((1, 1)));
}

#[test]
fn out_of_bounds_higher_rank_owned_route_stays_unclaimed_and_lower_rank_runs() {
    let mut harness = Harness::new(2);
    harness.routes[0].rank = 0;
    harness.routes[1].rank = 5;
    assert_eq!(harness.owned.tasks[1].ready_slot, 1);
    harness.run_round(1, None, Some((0, 1)));
}
