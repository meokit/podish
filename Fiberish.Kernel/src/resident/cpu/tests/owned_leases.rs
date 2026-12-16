use super::*;

use crate::exit::{
    fk_exit_group_register, fk_exit_task_close, fk_exit_task_register_owned, ExitCoordinator,
};
use crate::futex::Table;
use crate::leases::{
    fk_leases_begin_owned, fk_leases_drop, fk_leases_end, fk_leases_new, OwnedRoute,
};
use crate::scheduler::{fk_ready_push, ReadyQueue};
use crate::task::{
    fk_process_write, fk_task_new, fk_task_ready_slot, fk_task_status, Process, Task,
};
use crate::vcpu::Round;
use std::sync::atomic::{AtomicBool, AtomicU32, Ordering};
use std::sync::Arc;
use std::thread;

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

const CANDIDATE_BIT: u32 = 1 << CANDIDATE_LANE;
const PRIMARY_ENTER: &str = "gated primary did not enter";
const EARLY_ENTER: &str = "ready lease did not enter before owner Advance";
const EARLY_DONE: &str = "ready lease did not execute before owner Advance";

const WAIT_TICKET: u64 = 0x5a5a_0001;
const WAIT_ADDRESS: u64 = 0x6000;
const WAIT_SERVICE_STOP: u32 = 1;
const WAIT_URGENT_INGRESS: u32 = 2;
const WAIT_STATUS_YIELD: u32 = 3;

#[derive(Clone, Copy, Debug)]
enum WaitCase {
    Valid(i32),
    MissingTicket,
    Ordinary,
    MalformedMask,
    UnalignedAddress,
    Woken,
    KernelTaskMismatch,
    Urgent,
    Mode2,
    EarlierService,
}

#[derive(Clone, Copy)]
enum SwitchCase {
    Normal,
    SteppingOwnerFollowup,
    DuringPrimary,
    DuringCandidate,
    EntryReject,
    Wait(WaitCase),
}

struct TestLeases(*mut crate::leases::Leases);
impl Drop for TestLeases {
    fn drop(&mut self) {
        // SAFETY: fk_leases_new returns Box::into_raw(Box::new(Leases)).
        unsafe { fk_leases_drop(self.0) };
    }
}

struct OpenGateOnDrop<'a>(&'a AtomicBool);
impl Drop for OpenGateOnDrop<'_> {
    fn drop(&mut self) {
        self.0.store(true, Ordering::Release);
    }
}

fn assert_lane_record(record: &CallRecord, request: &SliceRequest, stop: u64, flags: u32) {
    assert_eq!(record.lane, CANDIDATE_LANE);
    assert_eq!(record.cache_lane, CANDIDATE_LANE);
    assert_eq!(record.lane_count, LANES);
    assert_eq!(record.pinned_cpu, CANDIDATE_LANE);
    assert_eq!(record.task, request.task);
    assert_eq!(record.cpu, request.cpu);
    assert_eq!(record.stop, stop);
    assert_eq!(record.kind, CPU_SLICE_KIND_AARCH64_COOPERATIVE);
    assert_eq!(record.flags, flags);
    assert_eq!(record.budget, request.budget);
    assert_eq!(record.dispatch_generation, DISPATCH_GENERATION);
    assert_eq!(record.kernel_enter, request.kernel_enter);
    assert_eq!(record.kernel_task, request.kernel_task);
    assert_eq!(record.kernel_futex, request.kernel_futex);
    assert_eq!(record.kernel_round, request.kernel_round);
}

impl Harness {
    fn run_early_lease_case(
        &mut self,
        max_runs: u32,
        close_after_begin: Option<usize>,
        zero_kernel_task: bool,
        expect_slot: usize,
        switch_case: SwitchCase,
    ) {
        let wait_case = match switch_case {
            SwitchCase::Wait(case) => Some(case),
            _ => None,
        };
        let wait_valid = matches!(wait_case, Some(WaitCase::Valid(_)));
        let earlier_service = matches!(wait_case, Some(WaitCase::EarlierService));
        let primary = TestSetup::new(LANES as usize);
        let primary_task = TestTask::new(1);
        primary.context.gate_lane.store(1, Ordering::Relaxed);
        primary.context.gate_open.store(false, Ordering::Release);
        primary.context.consumed_work.store(29, Ordering::Relaxed);
        if wait_case.is_some() {
            primary
                .context
                .exit_override
                .store(CPU_SLICE_EXIT_WAIT as i32, Ordering::Relaxed);
            primary
                .context
                .status_override
                .store(WAIT_STATUS_YIELD as i32, Ordering::Relaxed);
            primary
                .context
                .stop_requested
                .store(WAIT_SERVICE_STOP, Ordering::Relaxed);
        }
        // Live borrowed WAIT kernel and optional earlier lane service fixtures stay
        // pinned in this scope through terminal Advance.
        let mut wait_round = Round::default();
        let wait_futex = Box::new(Table::default());
        let mut wait_ticket = 0u64;
        let service_parts =
            earlier_service.then(|| (TestSetup::new(LANES as usize), TestTask::new_tid(1, 2)));
        let mut service_request = SliceRequest::default();
        if let Some((service, service_task)) = &service_parts {
            let context = &service.context;
            context
                .exit_override
                .store(CPU_SLICE_EXIT_SERVICE as i32, Ordering::Relaxed);
            context
                .status_override
                .store(WAIT_STATUS_YIELD as i32, Ordering::Relaxed);
            context
                .stop_requested
                .store(WAIT_SERVICE_STOP, Ordering::Relaxed);
            service_request = service.request(0, LANES);
            service_request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
            service_request.flags = CPU_SLICE_FLAG_NATIVE_SERVICES;
            service_request.pinned_cpu = 0;
            service_request.dispatch_generation = DISPATCH_GENERATION;
            service_request.stop = self.stop_handle();
            service_request.task = service_task.handle();
            service_request.kernel_task = service_task.handle();
        }
        for candidate in &self.candidates {
            let context = &candidate.context;
            context.consumed_work.store(13, Ordering::Relaxed);
        }
        if zero_kernel_task {
            self.requests[expect_slot].kernel_task = 0;
        }
        let candidate = &self.candidates[expect_slot];
        let candidate_gate = &candidate.context.gate_open;
        if matches!(switch_case, SwitchCase::DuringCandidate) {
            candidate.context.gate_lane.store(1, Ordering::Relaxed);
            candidate_gate.store(false, Ordering::Release);
        }
        if matches!(switch_case, SwitchCase::EntryReject) {
            candidate
                .context
                .reject_lane
                .store(CANDIDATE_LANE as i32, Ordering::Relaxed);
        }
        let mut primary_request = primary.request(CANDIDATE_LANE, LANES);
        primary_request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
        primary_request.flags = CPU_SLICE_FLAG_NATIVE_SERVICES;
        if matches!(switch_case, SwitchCase::SteppingOwnerFollowup) {
            primary_request.flags |= CPU_SLICE_FLAG_STEPPING;
        }
        primary_request.pinned_cpu = CANDIDATE_LANE;
        primary_request.dispatch_generation = DISPATCH_GENERATION;
        primary_request.stop = self.stop_handle();
        primary_request.kernel_task = primary_task.handle();
        if let Some(case) = wait_case {
            primary_request.task = primary_task.handle();
            if matches!(case, WaitCase::KernelTaskMismatch) {
                primary_request.kernel_task = self.spare.handle();
            }
            wait_round = Round {
                owner: 0x40,
                user_limit: 1 << 39,
                futexes: 1,
                address: WAIT_ADDRESS,
                ticket: WAIT_TICKET,
                mask: 1,
                created: match case {
                    WaitCase::Valid(created) => created,
                    _ => 0,
                },
                ..Round::default()
            };
            match case {
                WaitCase::MissingTicket => wait_round.ticket = 0,
                WaitCase::MalformedMask => wait_round.mask = 0,
                WaitCase::UnalignedAddress => wait_round.address = WAIT_ADDRESS + 2,
                WaitCase::Woken => wait_round.woken = 1,
                _ => {}
            }
            wait_ticket = wait_round.ticket;
            if !matches!(case, WaitCase::Ordinary) {
                primary_request.kernel_enter = 1;
                primary_request.kernel_futex = (&*wait_futex as *const Table) as usize as u64;
                primary_request.kernel_round = (&wait_round as *const Round) as usize as u64;
            }
        }
        let requests = [service_request, primary_request];
        let leases = TestLeases(fk_leases_new());
        assert!(!leases.0.is_null());
        // SAFETY: live leases/coordinator/routes/task tokens live through terminal end.
        let lease_generation = unsafe {
            fk_leases_begin_owned(
                &*leases.0,
                &self.owned.coord,
                self.routes.as_ptr(),
                self.routes.len(),
                CANDIDATE_ALLOWED,
            )
        };
        assert_ne!(lease_generation, 0);
        let mut candidate_results = vec![SliceResult::default(); self.requests.len()];
        let mut runs = vec![FkCpuBorrowedRunV1::default(); LANES as usize * max_runs as usize];
        let mut run_counts = [0u32; LANES as usize];
        let plan = followup_plan!(
            FK_CPU_FOLLOWUP_READY_LEASE,
            &self.requests,
            &mut candidate_results,
            max_runs,
            LANES * max_runs,
            &mut runs,
            &mut run_counts,
            LANES,
            self.stop_handle(),
            leases.0 as usize as u64,
            0,
            lease_generation,
        );
        let mut results = [SliceResult::default(); LANES as usize];
        let mut timings = [FkCpuLaneTimingV1::default(); LANES as usize];
        let pool = new_pool(LANES);
        let mut guard = ActivePoolGuard::with_gate(pool, &primary.context.gate_open);
        let _candidate_gate = matches!(switch_case, SwitchCase::DuringCandidate)
            .then(|| OpenGateOnDrop(candidate_gate));
        let entered = |setup: &TestSetup| setup.context.entered.load(Ordering::SeqCst);
        let completed = |setup: &TestSetup| setup.context.completed.load(Ordering::SeqCst);
        let c_done = || entered(candidate) & completed(candidate) == CANDIDATE_BIT;
        let split = begin_split(pool, &requests, &mut results, &mut timings, &plan);
        guard.activate(split);
        assert_ne!(split, 0);
        bounded_wait(|| entered(&primary) == CANDIDATE_BIT, PRIMARY_ENTER);
        if let Some(index) = close_after_begin {
            self.owned.close(index);
        }
        if matches!(switch_case, SwitchCase::Wait(WaitCase::Urgent)) {
            self.stop.fetch_or(WAIT_URGENT_INGRESS, Ordering::AcqRel);
        }
        let opens_primary = !matches!(
            switch_case,
            SwitchCase::DuringPrimary
                | SwitchCase::Wait(WaitCase::Mode2)
                | SwitchCase::Wait(WaitCase::EarlierService)
        );
        if opens_primary {
            primary.context.gate_open.store(true, Ordering::Release);
            match switch_case {
                SwitchCase::DuringCandidate => {
                    bounded_wait(|| entered(candidate) == CANDIDATE_BIT, EARLY_ENTER);
                    assert_eq!(completed(candidate) & CANDIDATE_BIT, 0);
                }
                SwitchCase::EntryReject => {
                    bounded_wait(
                        || entered(candidate) == CANDIDATE_BIT,
                        "rejected candidate did not enter",
                    );
                }
                SwitchCase::SteppingOwnerFollowup => {}
                SwitchCase::Normal | SwitchCase::Wait(WaitCase::Valid(_)) => {
                    bounded_wait(c_done, EARLY_DONE)
                }
                SwitchCase::Wait(_) => {}
                SwitchCase::DuringPrimary => unreachable!(),
            }
        }
        if matches!(
            switch_case,
            SwitchCase::Normal
                | SwitchCase::DuringCandidate
                | SwitchCase::EntryReject
                | SwitchCase::Wait(WaitCase::Valid(_))
        ) {
            // Observe only callback atomics/test records before terminal; borrowed
            // result, run and timing buffers stay unread until owner terminal.
            let primary_ids = primary.context.ids.lock().unwrap().clone();
            let candidate_ids = candidate.context.ids.lock().unwrap().clone();
            let (p, c) = (&primary_ids[0], &candidate_ids[0]);
            assert_eq!((primary_ids.len(), candidate_ids.len()), (1, 1));
            assert_eq!((p.0, c.0), (CANDIDATE_LANE, CANDIDATE_LANE));
            assert_eq!(p.1, c.1);
            assert_ne!(p.1, thread::current().id());
        }
        let terminal = match switch_case {
            SwitchCase::Normal | SwitchCase::EntryReject => guard.advance(1),
            SwitchCase::SteppingOwnerFollowup => {
                assert_eq!(guard.advance(1), 3);
                guard.advance(1)
            }
            SwitchCase::Wait(WaitCase::EarlierService) => {
                bounded_wait(
                    || self.stop.load(Ordering::Acquire) & WAIT_SERVICE_STOP != 0,
                    "earlier lane SERVICE stop bit was not posted",
                );
                assert_eq!(guard.advance(1), 3);
                primary.context.gate_open.store(true, Ordering::Release);
                guard.advance(1)
            }
            SwitchCase::DuringPrimary
            | SwitchCase::DuringCandidate
            | SwitchCase::Wait(WaitCase::Mode2) => {
                let gate = match switch_case {
                    SwitchCase::DuringCandidate => candidate_gate,
                    _ => &primary.context.gate_open,
                };
                thread::scope(|scope| {
                    let stop = &*self.stop;
                    let watcher = scope.spawn(move || {
                        let _open = OpenGateOnDrop(gate);
                        bounded_wait(
                            || stop.load(Ordering::Acquire) & WAIT_URGENT_INGRESS != 0,
                            "mode2 urgent stop bit was not posted",
                        );
                    });
                    let end = guard.advance(2);
                    watcher.join().unwrap();
                    end
                })
            }
            SwitchCase::Wait(_) => guard.advance(1),
        };
        assert_eq!(
            terminal,
            i32::from(!matches!(switch_case, SwitchCase::EntryReject))
        );
        // SAFETY: ActivePoolGuard keeps pool alive and split was terminal.
        assert_eq!(unsafe { fk_cpu_pool_advance_v1(pool, split, 0) }, -1);
        assert!(!primary.context.timed_out.load(Ordering::Acquire));
        for candidate in &self.candidates {
            assert!(!candidate.context.timed_out.load(Ordering::Acquire));
        }
        let claimed = unsafe { fk_leases_end(&*leases.0, lease_generation) };
        let stop = self.stop_handle();
        assert_eq!(entered(&primary), CANDIDATE_BIT);
        assert_eq!(completed(&primary), CANDIDATE_BIT);
        assert_eq!(primary_task.status(), 1);
        let primary_observed = primary.context.observed.lock().unwrap().clone();
        assert_eq!(primary_observed.len(), 1);
        assert_lane_record(&primary_observed[0], &requests[1], stop, requests[1].flags);
        let primary_result = &results[1];
        if wait_case.is_some() {
            assert_eq!(primary_result.exit, CPU_SLICE_EXIT_WAIT);
            assert_eq!(primary_result.status, WAIT_STATUS_YIELD);
            assert_eq!(primary_result.stop_requested, WAIT_SERVICE_STOP);
        } else {
            assert_eq!(primary_result.exit, CPU_SLICE_EXIT_BUDGET);
        }
        assert_eq!(primary_result.pc, 0x1001);
        assert_eq!(primary_result.lane, CANDIDATE_LANE);
        assert_eq!(primary_result.task, requests[1].task);
        assert_eq!(primary_result.consumed_work, 29);
        if let Some(case) = wait_case {
            assert_eq!(wait_round.ticket, wait_ticket, "case {case:?}");
            let stop_bits = self.stop.load(Ordering::Acquire);
            assert_ne!(stop_bits & WAIT_SERVICE_STOP, 0, "case {case:?}");
            assert_eq!(
                stop_bits & WAIT_URGENT_INGRESS != 0,
                matches!(case, WaitCase::Urgent | WaitCase::Mode2),
                "case {case:?}"
            );
            if earlier_service {
                assert_eq!(results[0].exit, CPU_SLICE_EXIT_SERVICE);
            }
        }

        let expect_candidate = matches!(
            switch_case,
            SwitchCase::Normal
                | SwitchCase::SteppingOwnerFollowup
                | SwitchCase::DuringCandidate
                | SwitchCase::EntryReject
        ) || wait_valid;
        if !expect_candidate {
            assert_eq!(claimed, 0);
            assert_eq!(run_counts, [0, 0]);
            for run in &runs {
                assert_eq!(*run, FkCpuBorrowedRunV1::default());
            }
            for index in 0..self.candidates.len() {
                self.assert_idle(&candidate_results, index);
            }
        } else {
            let request = &self.requests[expect_slot];
            let observed = candidate.context.observed.lock().unwrap().clone();
            assert_eq!(observed.len(), 1);
            assert_lane_record(&observed[0], request, stop, 0);
            assert_eq!(entered(candidate), CANDIDATE_BIT);
            let reject = matches!(switch_case, SwitchCase::EntryReject);
            assert_eq!(completed(candidate), if reject { 0 } else { CANDIDATE_BIT });
            let result = &candidate_results[expect_slot];
            if reject {
                assert_eq!(result.exit, CPU_SLICE_EXIT_FAILURE);
                assert_eq!(result.consumed_work, 0);
            } else {
                assert_eq!((result.exit, result.pc), (CPU_SLICE_EXIT_BUDGET, 0x1001));
                assert_eq!(result.consumed_work, 13);
            }
            assert_eq!(run_counts, [0, 1]);
            let used_run = CANDIDATE_LANE as usize * max_runs as usize;
            for (index, run) in runs.iter().enumerate() {
                if index != used_run {
                    assert_eq!(*run, FkCpuBorrowedRunV1::default());
                }
            }
            let run = runs[used_run];
            assert_eq!(run.size, BORROWED_RUN_SIZE as u32);
            assert_eq!(run.lane, CANDIDATE_LANE);
            assert_eq!(run.slot, expect_slot as u32);
            assert_eq!(run.kind, FK_CPU_FOLLOWUP_READY_LEASE);
            assert_eq!(run.host_thread_id, timings[1].host_thread_id);
            assert_ne!(run.host_thread_id, 0);
            let task = &self.owned.tasks[expect_slot];
            assert_eq!(task.status(), (!zero_kernel_task) as i32);
            assert_eq!(task.current_ready_slot(), task.ready_slot);
            for index in (0..self.candidates.len()).filter(|index| *index != expect_slot) {
                self.assert_idle(&candidate_results, index);
            }
            assert_eq!(claimed, 1);
        }
    }
}

#[test]
fn exit_wait_direct_guest_wait_grants_one_owned_ready_switch_before_owner_advance() {
    for created in [0, 1] {
        let mut harness = Harness::new(2);
        harness.run_early_lease_case(
            2,
            None,
            false,
            0,
            SwitchCase::Wait(WaitCase::Valid(created)),
        );
    }
}

#[test]
fn unverified_or_ordinary_wait_blocks_ordinary_owned_ready_followup() {
    for case in [
        WaitCase::MissingTicket,
        WaitCase::Ordinary,
        WaitCase::MalformedMask,
        WaitCase::UnalignedAddress,
        WaitCase::Woken,
        WaitCase::KernelTaskMismatch,
    ] {
        let mut harness = Harness::new(2);
        harness.run_early_lease_case(2, None, false, 0, SwitchCase::Wait(case));
    }
}

#[test]
fn urgent_stop_or_mode2_before_wait_primary_exit_skips_owned_ready_switch() {
    for case in [WaitCase::Urgent, WaitCase::Mode2] {
        let mut harness = Harness::new(2);
        harness.run_early_lease_case(2, None, false, 0, SwitchCase::Wait(case));
    }
}

#[test]
fn earlier_lane_service_stop_blocks_owned_ready_switch_before_wait_primary_exit() {
    let mut harness = Harness::new(2);
    harness.run_early_lease_case(
        2,
        None,
        false,
        0,
        SwitchCase::Wait(WaitCase::EarlierService),
    );
}

#[test]
fn hosted_worker_runs_first_owned_ready_lease_before_owner_advance() {
    for zero_kernel_task in [false, true] {
        let mut harness = Harness::new(1);
        harness.run_early_lease_case(1, None, zero_kernel_task, 0, SwitchCase::Normal);
    }
}

#[test]
fn hosted_worker_skips_closed_highest_ranked_owned_lease_before_owner_advance() {
    let mut harness = Harness::new(2);
    harness.routes[0].rank = 5;
    harness.routes[1].rank = 0;
    harness.run_early_lease_case(1, Some(0), false, 1, SwitchCase::Normal);
}

#[test]
fn mode2_drain_during_gated_early_owned_lease_skips_second_eligible() {
    let mut harness = Harness::new(2);
    harness.run_early_lease_case(2, None, false, 0, SwitchCase::DuringCandidate);
}

#[test]
fn mode2_drain_while_primary_gated_skips_owned_ready_lease() {
    let mut harness = Harness::new(2);
    harness.run_early_lease_case(2, None, false, 0, SwitchCase::DuringPrimary);
}

#[test]
fn stepping_primary_defers_owned_ready_lease_to_owner_followup() {
    let mut harness = Harness::new(2);
    harness.run_early_lease_case(1, None, false, 0, SwitchCase::SteppingOwnerFollowup);
}

#[test]
fn early_owned_ready_lease_entry_rejection_keeps_claim_without_extra_run() {
    let mut harness = Harness::new(2);
    harness.run_early_lease_case(1, None, false, 0, SwitchCase::EntryReject);
}
