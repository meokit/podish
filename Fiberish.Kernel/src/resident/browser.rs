//! Browser vCPU pool adapter for the shared resident worker state machine.
//!
//! Rust owns the pool, pthread creation/join, job submission, claim/finish,
//! parking, stop and the generation-checked JS resume bindings. C++ keeps the
//! per-lane CPU/JIT callbacks, templates, pair pages and module channels.
use super::cpu::{
    CPU_SLICE_EXIT_BUDGET, CPU_SLICE_EXIT_FAILURE, CPU_SLICE_EXIT_FAULT, CPU_SLICE_EXIT_SERVICE,
    CPU_SLICE_EXIT_STOP, CPU_SLICE_EXIT_WAIT,
};
use super::pool::{CompletionPhase, Pool, PoolFinish, PoolState, PoolToken};
use super::worker::{StepContext, StepOutcome, WorkerStep};
use crate::browser::{accumulate_work, BrowserKernel};
use crate::leases::Leases;
use std::cell::UnsafeCell;
use std::collections::HashMap;
use std::ffi::c_void;
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::ptr;
use std::sync::atomic::{AtomicBool, AtomicI32, AtomicU32, Ordering};
use std::sync::{Arc, Condvar, LazyLock, Mutex, MutexGuard};
use std::time::{Duration, Instant};

const MAX_LANES: u32 = 4;
const BROWSER_SPIN_US: u32 = 50;
const MAX_FRESH_JOBS: u32 = 40;
const MAX_TARGET_CONTINUATIONS: u32 = 4;
const MAX_HORIZON_US: u64 = 60_000_000;
const SLICE_STRIDE: usize = 264;
const SLICE_KERNEL_OFFSET: usize = 32;
const SLICE_CONTINUATION_LIMIT: usize = 248;
const SLICE_EXECUTED_LANE: usize = 252;
const SLICE_EXECUTED_WORK: usize = 256;
const SLICE_ROUND_MAX_US: usize = 260;
const SLICE_SERVICE: usize = 4;
const SLICE_STATE: usize = 0;
const JOB_KIND_PRIMARY: usize = 0;
const JOB_KIND_LEASE: usize = 1;
const JOB_KIND_MASK: usize = 3;
const JOB_INDEX_SHIFT: usize = 2;
const JOB_PINNED_SHIFT: usize = 6;
const CREATE_OK: i32 = 1;
const CREATE_CLEAN_FAILURE: i32 = 0;
const CREATE_LIVE_PEER: i32 = 2;
const GUEST_ROUND_SERVICE_STOP: u32 = 1;
const GUEST_ROUND_URGENT_INGRESS: u32 = 2;

type BindHook = unsafe extern "C" fn(*mut c_void, u32) -> i32;
type PumpHook = unsafe extern "C" fn(*mut c_void, u32, u32) -> i32;
type CloseHook = unsafe extern "C" fn(*mut c_void, u32);
type RetireHook = unsafe extern "C" fn(*mut c_void, u32);
type PendingHook = unsafe extern "C" fn(*mut c_void, u32) -> i32;
type ExecuteV2Hook = unsafe extern "C" fn(*mut c_void, u32, usize, *mut BrowserStepResult) -> i32;
type StopHook = unsafe extern "C" fn(*mut c_void, u32) -> i32;

/// Mirrors `BrowserStepResult` in `libfibercpu/src/browser_smp.h`.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct BrowserStepResult {
    pub accepted: u32,
    pub exit: u32,
    pub consumed_work: u32,
    pub stop_requested: u32,
    pub deferred_interrupts: u64,
    pub deferred_faults: u64,
    pub service: i32,
    pub interrupt_vector: i32,
    pub promoted: u32,
    pub tid: i32,
    pub pinned_cpu: u32,
    pub reserved: u32,
}

const _: () = {
    assert!(std::mem::size_of::<BrowserStepResult>() == 56);
    assert!(std::mem::offset_of!(BrowserStepResult, deferred_interrupts) == 16);
    assert!(std::mem::offset_of!(BrowserStepResult, service) == 32);
    assert!(std::mem::offset_of!(BrowserStepResult, promoted) == 40);
    assert!(std::mem::offset_of!(BrowserStepResult, pinned_cpu) == 48);
};

/// Mirrors the wasm32 `BrowserLeasePlan` layout (72 bytes).
#[repr(C)]
pub struct BrowserLeasePlan {
    pub candidates: *mut c_void,
    pub candidate_count: u32,
    pub leases: *mut c_void,
    pub reserved: u32,
    pub generation: u64,
    pub first_work: [u32; MAX_LANES as usize],
    pub slot: [i32; MAX_LANES as usize],
    pub next_work: [u32; MAX_LANES as usize],
}

const _: () = {
    assert!(std::mem::size_of::<BrowserLeasePlan>() == 72);
    assert!(std::mem::offset_of!(BrowserLeasePlan, candidate_count) == 4);
    assert!(std::mem::offset_of!(BrowserLeasePlan, leases) == 8);
    assert!(std::mem::offset_of!(BrowserLeasePlan, reserved) == 12);
    assert!(std::mem::offset_of!(BrowserLeasePlan, generation) == 16);
    assert!(std::mem::offset_of!(BrowserLeasePlan, first_work) == 24);
    assert!(std::mem::offset_of!(BrowserLeasePlan, slot) == 40);
    assert!(std::mem::offset_of!(BrowserLeasePlan, next_work) == 56);
};

// BrowserSmpSlice is 264 bytes on wasm32. Never instantiate this mirror:
// slice fields are read/written with unaligned offsets because C# stackalloc
// and C++ callers only promise byte-addressable wasm stack storage.
const _: () = {
    assert!(std::mem::size_of::<BrowserKernel>() == 216);
    assert!(std::mem::offset_of!(BrowserKernel, enabled) == 0);
    assert!(std::mem::offset_of!(BrowserKernel, tid) == 28);
    assert!(std::mem::offset_of!(BrowserKernel, allowed_cpus) == 56);
    assert!(std::mem::offset_of!(BrowserKernel, cpu) == 68);
};

unsafe fn slice_u32(target: *mut u8, offset: usize) -> u32 {
    unsafe { target.add(offset).cast::<u32>().read_unaligned() }
}

unsafe fn slice_i32(target: *mut u8, offset: usize) -> i32 {
    unsafe { target.add(offset).cast::<i32>().read_unaligned() }
}

unsafe fn slice_u64(target: *mut u8, offset: usize) -> u64 {
    unsafe { target.add(offset).cast::<u64>().read_unaligned() }
}

unsafe fn write_slice_u32(target: *mut u8, offset: usize, value: u32) {
    unsafe { target.add(offset).cast::<u32>().write_unaligned(value) };
}

unsafe fn slice_state(target: *mut u8) -> *mut c_void {
    unsafe {
        target
            .add(SLICE_STATE)
            .cast::<*mut c_void>()
            .read_unaligned()
    }
}

unsafe fn slice_kernel_u32(target: *mut u8, offset: usize) -> u32 {
    unsafe { slice_u32(target, SLICE_KERNEL_OFFSET + offset) }
}

unsafe fn slice_kernel_i32(target: *mut u8, offset: usize) -> i32 {
    unsafe { slice_i32(target, SLICE_KERNEL_OFFSET + offset) }
}

unsafe fn slice_kernel_u64(target: *mut u8, offset: usize) -> u64 {
    unsafe { slice_u64(target, SLICE_KERNEL_OFFSET + offset) }
}

unsafe fn slice_tid(target: *mut u8) -> i32 {
    unsafe { slice_kernel_i32(target, std::mem::offset_of!(BrowserKernel, tid)) }
}

unsafe fn slice_enabled(target: *mut u8) -> u32 {
    unsafe { slice_kernel_u32(target, std::mem::offset_of!(BrowserKernel, enabled)) }
}

unsafe fn slice_allowed_cpus(target: *mut u8) -> u64 {
    unsafe { slice_kernel_u64(target, std::mem::offset_of!(BrowserKernel, allowed_cpus)) }
}

unsafe fn slice_kernel_cpu(target: *mut u8) -> u32 {
    unsafe { slice_kernel_u32(target, std::mem::offset_of!(BrowserKernel, cpu)) }
}

unsafe fn slice_service(target: *mut u8) -> i32 {
    unsafe { slice_i32(target, SLICE_SERVICE) }
}

unsafe fn primary_slice(base: *mut u8, lane: usize) -> *mut u8 {
    unsafe { base.add(lane * SLICE_STRIDE) }
}

unsafe fn candidate_slice(base: *mut u8, slot: usize) -> *mut u8 {
    unsafe { base.add(slot * SLICE_STRIDE) }
}

fn encode_primary(lane: usize, pinned_cpu: u32) -> usize {
    (JOB_KIND_PRIMARY & JOB_KIND_MASK)
        | ((lane & 0xf) << JOB_INDEX_SHIFT)
        | (((pinned_cpu as usize) & 0x3f) << JOB_PINNED_SHIFT)
}

fn encode_lease(slot: usize, pinned_cpu: u32) -> usize {
    (JOB_KIND_LEASE & JOB_KIND_MASK)
        | ((slot & 0xf) << JOB_INDEX_SHIFT)
        | (((pinned_cpu as usize) & 0x3f) << JOB_PINNED_SHIFT)
}

/// Mirrors `BrowserPoolHooks` in `libfibercpu/src/browser_smp.cpp`.
#[repr(C)]
#[derive(Clone, Copy)]
pub struct BrowserPoolHooks {
    pub context: *mut c_void,
    pub bind: Option<BindHook>,
    pub pump: Option<PumpHook>,
    pub close: Option<CloseHook>,
    pub retire: Option<RetireHook>,
    pub pending: Option<PendingHook>,
    pub execute_v2: Option<ExecuteV2Hook>,
    pub stop_requested: Option<StopHook>,
}

const _: () = assert!(std::mem::size_of::<BrowserPoolHooks>() == 8 * std::mem::size_of::<usize>());

// SAFETY: the hook table and its context are owned by the C++ pool wrapper for
// the lifetime of the Rust pool and are explicitly designed for lane access.
unsafe impl Send for BrowserPoolHooks {}
unsafe impl Sync for BrowserPoolHooks {}

unsafe fn plan_candidates(plan: *const BrowserLeasePlan) -> *mut c_void {
    unsafe { std::ptr::addr_of!((*plan).candidates).read() }
}
unsafe fn plan_candidate_count(plan: *const BrowserLeasePlan) -> u32 {
    unsafe { std::ptr::addr_of!((*plan).candidate_count).read() }
}
unsafe fn plan_leases(plan: *const BrowserLeasePlan) -> *mut c_void {
    unsafe { std::ptr::addr_of!((*plan).leases).read() }
}
unsafe fn plan_reserved(plan: *const BrowserLeasePlan) -> u32 {
    unsafe { std::ptr::addr_of!((*plan).reserved).read() }
}
unsafe fn plan_generation(plan: *const BrowserLeasePlan) -> u64 {
    unsafe { std::ptr::addr_of!((*plan).generation).read() }
}
unsafe fn plan_first_work(plan: *mut BrowserLeasePlan, lane: usize) -> *mut u32 {
    unsafe {
        std::ptr::addr_of_mut!((*plan).first_work)
            .cast::<u32>()
            .add(lane)
    }
}
unsafe fn plan_slot(plan: *mut BrowserLeasePlan, lane: usize) -> *mut i32 {
    unsafe { std::ptr::addr_of_mut!((*plan).slot).cast::<i32>().add(lane) }
}
unsafe fn plan_next_work(plan: *mut BrowserLeasePlan, lane: usize) -> *mut u32 {
    unsafe {
        std::ptr::addr_of_mut!((*plan).next_work)
            .cast::<u32>()
            .add(lane)
    }
}

unsafe fn validate_plan_shape(plan: *const BrowserLeasePlan, lanes: u32, count: u32) -> bool {
    if unsafe { plan_candidates(plan) }.is_null()
        || unsafe { plan_leases(plan) }.is_null()
        || unsafe { plan_reserved(plan) } != 0
        || unsafe { plan_generation(plan) } == 0
    {
        return false;
    }
    let candidate_count = unsafe { plan_candidate_count(plan) };
    if candidate_count == 0
        || candidate_count > MAX_LANES
        || candidate_count > lanes
        || candidate_count > count
    {
        return false;
    }
    let slots = unsafe { std::ptr::addr_of!((*plan).slot).cast::<i32>() };
    for lane in 0..MAX_LANES as usize {
        if unsafe { slots.add(lane).read() } != -1 {
            return false;
        }
    }
    true
}

struct Startup {
    expected_peers: usize,
    ready: usize,
    failed: bool,
}

struct LaneResult {
    cell: UnsafeCell<BrowserStepResult>,
}

// SAFETY: only the owning lane writes its slot before publishing a tracked
// completion; the host reads it only after consuming that completion. The
// pool completion mutex provides the release/acquire edge between them.
unsafe impl Sync for LaneResult {}

struct BrowserPoolCore {
    pool: Arc<Pool>,
    hooks: BrowserPoolHooks,
    lanes: usize,
    generation: u64,
    startup: Mutex<Startup>,
    startup_cv: Condvar,
    failed_lane: AtomicI32,
    closing: AtomicBool,
    closed_mask: AtomicU32,
    results: [LaneResult; MAX_LANES as usize],
}

impl BrowserPoolCore {
    fn record_failure(&self, lane: u32) {
        let _ =
            self.failed_lane
                .compare_exchange(-1, lane as i32, Ordering::AcqRel, Ordering::Acquire);
    }

    fn bind(&self, lane: u32) -> bool {
        match self.hooks.bind {
            Some(hook) => unsafe { hook(self.hooks.context, lane) != 0 },
            None => false,
        }
    }

    fn pending(&self, lane: u32) -> bool {
        match self.hooks.pending {
            Some(hook) => unsafe { hook(self.hooks.context, lane) != 0 },
            None => false,
        }
    }

    fn pump(&self, lane: u32, resume_id: u32) -> i32 {
        match self.hooks.pump {
            Some(hook) => unsafe { hook(self.hooks.context, lane, resume_id) },
            None => -1,
        }
    }

    fn execute_v2(&self, lane: u32, payload: usize, out: &mut BrowserStepResult) -> bool {
        match self.hooks.execute_v2 {
            Some(hook) => unsafe { hook(self.hooks.context, lane, payload, out) != 0 },
            None => false,
        }
    }

    fn stop_requested(&self, lane: u32) -> u32 {
        match self.hooks.stop_requested {
            Some(hook) => unsafe { hook(self.hooks.context, lane) as u32 },
            None => 0,
        }
    }

    fn close(&self, lane: u32) {
        if let Some(hook) = self.hooks.close {
            unsafe { hook(self.hooks.context, lane) };
        }
    }

    fn cleanup_lane(&self, lane: u32) {
        if lane >= self.lanes as u32 {
            return;
        }
        let bit = 1u32 << lane;
        if self.closed_mask.fetch_or(bit, Ordering::AcqRel) & bit == 0 {
            self.close(lane);
        }
    }

    fn retire(&self, lane: u32) {
        if let Some(hook) = self.hooks.retire {
            unsafe { hook(self.hooks.context, lane) };
        }
    }
}

struct ResumeBinding {
    core: Arc<BrowserPoolCore>,
    lane: u32,
    token: Option<PoolToken>,
    generation: u64,
}

static RESUME_BINDINGS: LazyLock<Mutex<HashMap<u32, ResumeBinding>>> =
    LazyLock::new(|| Mutex::new(HashMap::new()));
static NEXT_RESUME_ID: AtomicU32 = AtomicU32::new(0x4000_0000);
static ORPHANED_CORES: LazyLock<Mutex<Vec<Arc<BrowserPoolCore>>>> =
    LazyLock::new(|| Mutex::new(Vec::new()));
static ORPHANED_HANDLES: LazyLock<Mutex<Vec<BrowserPoolHandle>>> =
    LazyLock::new(|| Mutex::new(Vec::new()));

fn lock<T>(mutex: &Mutex<T>) -> MutexGuard<'_, T> {
    mutex.lock().unwrap_or_else(|error| error.into_inner())
}

fn reserve_binding(core: &Arc<BrowserPoolCore>, lane: u32) -> u32 {
    let mut bindings = lock(&RESUME_BINDINGS);
    loop {
        let id = NEXT_RESUME_ID.fetch_add(1, Ordering::Relaxed);
        if id == 0 || bindings.contains_key(&id) {
            continue;
        }
        bindings.insert(
            id,
            ResumeBinding {
                core: Arc::clone(core),
                lane,
                token: None,
                generation: core.generation,
            },
        );
        return id;
    }
}

fn activate_binding(id: u32, core: &Arc<BrowserPoolCore>, lane: u32, token: PoolToken) -> bool {
    let mut bindings = lock(&RESUME_BINDINGS);
    match bindings.get_mut(&id) {
        Some(binding)
            if binding.generation == core.generation
                && binding.lane == lane
                && binding.token.is_none() =>
        {
            binding.token = Some(token);
            true
        }
        _ => false,
    }
}

fn cancel_binding(id: u32) {
    lock(&RESUME_BINDINGS).remove(&id);
}

fn clear_pool_bindings(generation: u64) {
    lock(&RESUME_BINDINGS).retain(|_, binding| binding.generation != generation);
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum DriverExit {
    Yielded,
    Exited,
}

enum StepAction {
    Continue,
    Yielded,
    Exited,
}

fn fail_step(core: &Arc<BrowserPoolCore>, lane: u32, step: StepContext) -> StepAction {
    core.record_failure(lane);
    let _ = core
        .pool
        .finish_step(lane as usize, step, StepOutcome::Failed);
    StepAction::Exited
}

fn primary_can_followup(out: &BrowserStepResult) -> bool {
    if out.accepted == 0 || out.consumed_work == 0 || out.service != 0 || out.promoted != 0 {
        return false;
    }
    if matches!(
        out.exit,
        CPU_SLICE_EXIT_SERVICE
            | CPU_SLICE_EXIT_FAULT
            | CPU_SLICE_EXIT_WAIT
            | CPU_SLICE_EXIT_STOP
            | CPU_SLICE_EXIT_FAILURE
    ) {
        return false;
    }
    if out.stop_requested & (GUEST_ROUND_SERVICE_STOP | GUEST_ROUND_URGENT_INGRESS) != 0 {
        return false;
    }
    out.interrupt_vector < 0 && out.deferred_interrupts == 0 && out.deferred_faults == 0
}

fn pure_budget_can_continue(out: &BrowserStepResult) -> bool {
    out.accepted != 0
        && out.consumed_work != 0
        && out.service == 0
        && out.promoted == 0
        && out.exit == CPU_SLICE_EXIT_BUDGET
        && out.stop_requested & (GUEST_ROUND_SERVICE_STOP | GUEST_ROUND_URGENT_INGRESS) == 0
        && out.interrupt_vector < 0
        && out.deferred_interrupts == 0
        && out.deferred_faults == 0
}

fn needs_owner_rendezvous(out: &BrowserStepResult) -> bool {
    out.accepted == 0
        || out.service != 0
        || out.promoted != 0
        || matches!(
            out.exit,
            CPU_SLICE_EXIT_SERVICE
                | CPU_SLICE_EXIT_FAULT
                | CPU_SLICE_EXIT_WAIT
                | CPU_SLICE_EXIT_STOP
                | CPU_SLICE_EXIT_FAILURE
        )
        || out.stop_requested & (GUEST_ROUND_SERVICE_STOP | GUEST_ROUND_URGENT_INGRESS) != 0
        || out.interrupt_vector >= 0
        || out.deferred_interrupts != 0
        || out.deferred_faults != 0
}

fn store_result(core: &Arc<BrowserPoolCore>, lane: u32, result: BrowserStepResult) {
    if (lane as usize) < MAX_LANES as usize {
        unsafe {
            *core.results[lane as usize].cell.get() = result;
        }
    }
}

fn load_result(core: &BrowserPoolCore, lane: usize) -> BrowserStepResult {
    unsafe { *core.results[lane].cell.get() }
}

fn step_action(core: &Arc<BrowserPoolCore>, lane: u32, step: StepContext) -> StepAction {
    if step.resume.is_none() && core.pending(lane) {
        let id = reserve_binding(core, lane);
        let armed = core.pump(lane, id);
        if armed < 0 {
            cancel_binding(id);
            return fail_step(core, lane, step);
        }
        if armed > 0 {
            return match core
                .pool
                .finish_step(lane as usize, step, StepOutcome::Yield)
            {
                Ok(PoolFinish::Yielded(token))
                    if token.pool_generation() == core.generation && token.lane() == lane =>
                {
                    if activate_binding(id, core, lane, token) {
                        StepAction::Yielded
                    } else {
                        core.record_failure(lane);
                        core.pool.stop();
                        StepAction::Exited
                    }
                }
                Ok(PoolFinish::Yielded(_)) => {
                    cancel_binding(id);
                    core.record_failure(lane);
                    core.pool.stop();
                    StepAction::Exited
                }
                Ok(PoolFinish::Failed) => {
                    cancel_binding(id);
                    core.record_failure(lane);
                    StepAction::Exited
                }
                Ok(PoolFinish::Completed) | Ok(PoolFinish::Stopped) => {
                    cancel_binding(id);
                    StepAction::Exited
                }
                Err(_) => {
                    cancel_binding(id);
                    core.record_failure(lane);
                    core.pool.stop();
                    StepAction::Exited
                }
            };
        }
        cancel_binding(id);
    }

    let mut result = BrowserStepResult::default();
    let ok = core.execute_v2(lane, step.payload, &mut result);
    store_result(core, lane, result);
    if !ok || result.accepted == 0 {
        return fail_step(core, lane, step);
    }
    match core
        .pool
        .finish_step(lane as usize, step, StepOutcome::Complete)
    {
        Ok(PoolFinish::Completed) => StepAction::Continue,
        Ok(PoolFinish::Stopped) => StepAction::Exited,
        Ok(PoolFinish::Failed) => {
            core.record_failure(lane);
            StepAction::Exited
        }
        Ok(PoolFinish::Yielded(_)) => {
            core.record_failure(lane);
            StepAction::Exited
        }
        Err(_) => {
            core.record_failure(lane);
            StepAction::Exited
        }
    }
}

fn drive_lane(core: &Arc<BrowserPoolCore>, lane: u32) -> DriverExit {
    loop {
        match core.pool.claim_step(lane as usize) {
            Ok(WorkerStep::Park) => {
                if core.pool.wait_for_step(lane as usize).is_err() {
                    return DriverExit::Exited;
                }
            }
            Ok(WorkerStep::Exit) => return DriverExit::Exited,
            Ok(WorkerStep::Run(step)) => match step_action(core, lane, step) {
                StepAction::Continue => {}
                StepAction::Yielded => return DriverExit::Yielded,
                StepAction::Exited => return DriverExit::Exited,
            },
            Err(_) => return DriverExit::Exited,
        }
    }
}

unsafe extern "C" fn peer_entry(arg: *mut c_void) -> *mut c_void {
    let launch = unsafe { Box::from_raw(arg as *mut PeerLaunch) };
    let core = launch.core;
    let lane = launch.lane;
    let outcome = catch_unwind(AssertUnwindSafe(|| {
        if !core.bind(lane) {
            {
                let mut startup = lock(&core.startup);
                startup.failed = true;
                core.startup_cv.notify_all();
            }
            core.record_failure(lane);
            core.cleanup_lane(lane);
            return;
        }
        {
            let mut startup = lock(&core.startup);
            startup.ready += 1;
            core.startup_cv.notify_all();
        }
        if drive_lane(&core, lane) == DriverExit::Exited {
            core.cleanup_lane(lane);
        }
    }));
    if outcome.is_err() {
        {
            let mut startup = lock(&core.startup);
            startup.failed = true;
            core.startup_cv.notify_all();
        }
        core.record_failure(lane);
        core.cleanup_lane(lane);
    }
    ptr::null_mut()
}

#[no_mangle]
pub extern "C" fn fk_browser_pool_resume(resume_id: u32) {
    if resume_id == 0 {
        return;
    }
    let binding = lock(&RESUME_BINDINGS).remove(&resume_id);
    let Some(binding) = binding else {
        return;
    };
    let core = Arc::clone(&binding.core);
    let lane = binding.lane;
    let outcome = catch_unwind(AssertUnwindSafe(|| {
        let Some(token) = binding.token else {
            core.cleanup_lane(lane);
            return;
        };
        if core.closing.load(Ordering::Acquire) || core.pool.resume(token).is_err() {
            core.cleanup_lane(lane);
            return;
        }
        if drive_lane(&core, lane) == DriverExit::Exited {
            core.cleanup_lane(lane);
        }
    }));
    if outcome.is_err() {
        core.record_failure(lane);
        core.pool.stop();
        core.cleanup_lane(lane);
    }
}

struct PeerLaunch {
    core: Arc<BrowserPoolCore>,
    lane: u32,
}

struct BrowserPoolHandle {
    core: Arc<BrowserPoolCore>,
    threads: Vec<u32>,
    busy: AtomicBool,
}

struct RoundGuard<'a> {
    handle: &'a BrowserPoolHandle,
}

impl Drop for RoundGuard<'_> {
    fn drop(&mut self) {
        self.handle.busy.store(false, Ordering::Release);
    }
}

fn write_status(status_out: *mut i32, value: i32) {
    if !status_out.is_null() {
        unsafe {
            *status_out = value;
        }
    }
}

fn rollback_startup(core: &Arc<BrowserPoolCore>, launched: &[(u32, u32)]) -> bool {
    core.closing.store(true, Ordering::Release);
    core.pool.stop();
    let mut joined = true;
    for &(lane, thread) in launched {
        let mut retval = ptr::null_mut();
        let rc = unsafe { pthread_join(thread, &mut retval) };
        if rc != 0 {
            core.record_failure(lane);
            joined = false;
        }
    }
    if joined {
        clear_pool_bindings(core.generation);
        for &(lane, _) in launched {
            core.retire(lane);
        }
    } else {
        lock(&ORPHANED_CORES).push(Arc::clone(core));
    }
    joined
}

fn validate_hooks(hooks: &BrowserPoolHooks) -> bool {
    hooks.bind.is_some()
        && hooks.pump.is_some()
        && hooks.close.is_some()
        && hooks.retire.is_some()
        && hooks.pending.is_some()
        && hooks.execute_v2.is_some()
        && hooks.stop_requested.is_some()
}

/// Create a Browser pool owned by Rust and start one pthread per lane.
///
/// # Safety
/// `hooks` must point to a live hook table for the pool lifetime and
/// `threads_out` to at least `lanes` writable `u32` pthread handles.
#[no_mangle]
pub unsafe extern "C" fn fk_browser_pool_create(
    lanes: u32,
    hooks: *const BrowserPoolHooks,
    threads_out: *mut u32,
    status_out: *mut i32,
) -> *mut c_void {
    write_status(status_out, CREATE_CLEAN_FAILURE);
    if !(2..=MAX_LANES).contains(&lanes) || hooks.is_null() || threads_out.is_null() {
        return ptr::null_mut();
    }
    let Some(hooks) = (unsafe { hooks.as_ref() }).copied() else {
        return ptr::null_mut();
    };
    if !validate_hooks(&hooks) {
        return ptr::null_mut();
    }
    let pool = match Pool::new(lanes as usize, BROWSER_SPIN_US) {
        Ok(pool) => Arc::new(pool),
        Err(_) => return ptr::null_mut(),
    };
    let core = Arc::new(BrowserPoolCore {
        generation: pool.generation(),
        pool,
        hooks,
        lanes: lanes as usize,
        startup: Mutex::new(Startup {
            expected_peers: lanes as usize,
            ready: 0,
            failed: false,
        }),
        startup_cv: Condvar::new(),
        failed_lane: AtomicI32::new(-1),
        closing: AtomicBool::new(false),
        closed_mask: AtomicU32::new(0),
        results: std::array::from_fn(|_| LaneResult {
            cell: UnsafeCell::new(BrowserStepResult::default()),
        }),
    });

    let mut threads = vec![0u32; lanes as usize];
    let mut launched = Vec::new();
    let mut spawn_failed = false;
    for lane in 0..lanes {
        let launch = Box::new(PeerLaunch {
            core: Arc::clone(&core),
            lane,
        });
        let raw = Box::into_raw(launch);
        let mut thread = 0u32;
        let rc =
            unsafe { pthread_create(&mut thread, ptr::null(), peer_entry, raw.cast::<c_void>()) };
        if rc != 0 {
            unsafe {
                drop(Box::from_raw(raw));
            }
            spawn_failed = true;
            break;
        }
        threads[lane as usize] = thread;
        launched.push((lane, thread));
    }

    let startup_ok = if spawn_failed {
        false
    } else {
        let mut startup = lock(&core.startup);
        while startup.ready < startup.expected_peers && !startup.failed {
            startup = core
                .startup_cv
                .wait(startup)
                .unwrap_or_else(|error| error.into_inner());
        }
        !startup.failed && startup.ready == startup.expected_peers
    };
    if !startup_ok || !core.pool.activate() {
        let joined = rollback_startup(&core, &launched);
        write_status(
            status_out,
            if joined {
                CREATE_CLEAN_FAILURE
            } else {
                CREATE_LIVE_PEER
            },
        );
        return ptr::null_mut();
    }

    for (lane, thread) in threads.iter().enumerate() {
        unsafe {
            *threads_out.add(lane) = *thread;
        }
    }
    write_status(status_out, CREATE_OK);
    Box::into_raw(Box::new(BrowserPoolHandle {
        core,
        threads,
        busy: AtomicBool::new(false),
    })) as *mut c_void
}

/// Destroy a Browser pool, joining every lane before releasing its buffers.
#[no_mangle]
pub unsafe extern "C" fn fk_browser_pool_destroy(handle: *mut c_void) -> i32 {
    if handle.is_null() {
        return 0;
    }
    let handle = unsafe { Box::from_raw(handle.cast::<BrowserPoolHandle>()) };
    let core = Arc::clone(&handle.core);
    core.closing.store(true, Ordering::Release);
    core.pool.stop();
    let mut joined = true;
    for lane in 0..core.lanes {
        let thread = handle.threads[lane];
        if thread == 0 {
            core.record_failure(lane as u32);
            joined = false;
            continue;
        }
        let mut retval = ptr::null_mut();
        let rc = unsafe { pthread_join(thread, &mut retval) };
        if rc != 0 {
            core.record_failure(lane as u32);
            joined = false;
        }
    }
    if !joined {
        lock(&ORPHANED_HANDLES).push(*handle);
        return 0;
    }
    clear_pool_bindings(core.generation);
    for lane in 0..core.lanes {
        core.retire(lane as u32);
    }
    drop(handle);
    1
}

#[derive(Clone, Copy)]
struct LaneJob {
    target_ptr: *mut u8,
    target_state: *mut c_void,
    target_tid: i32,
    payload: usize,
    submission_generation: u64,
    available_cpu: u32,
    job_pinned_cpu: u32,
    continuation_count: u32,
    allow_leases: bool,
    lease_slot: u32,
    is_primary_target: bool,
    initial: bool,
}

impl LaneJob {
    const EMPTY: Self = Self {
        target_ptr: ptr::null_mut(),
        target_state: ptr::null_mut(),
        target_tid: 0,
        payload: 0,
        submission_generation: 0,
        available_cpu: 0,
        job_pinned_cpu: 0,
        continuation_count: 0,
        allow_leases: false,
        lease_slot: 0,
        is_primary_target: true,
        initial: false,
    };
}

type LaneJobs = [LaneJob; MAX_LANES as usize];

fn start_tracked_job(
    core: &Arc<BrowserPoolCore>,
    lanes: &mut LaneJobs,
    running: &mut u32,
    lane: usize,
    payload: usize,
    initial: bool,
) -> bool {
    match core.pool.submit_tracked(lane, payload) {
        Ok(ticket) => {
            lanes[lane].payload = payload;
            lanes[lane].submission_generation = ticket.submission_generation();
            lanes[lane].initial = initial;
            *running |= 1u32 << lane;
            true
        }
        Err(_) => {
            core.record_failure(lane as u32);
            false
        }
    }
}

#[derive(Clone, Copy)]
struct LeaseView {
    plan: *const BrowserLeasePlan,
    cand_base: *mut u8,
    slices_base: *mut u8,
    count: usize,
}

unsafe fn candidate_valid_at(
    view: LeaseView,
    slot: i32,
    cpu: u32,
    lanes: &LaneJobs,
    running_mask: u32,
) -> bool {
    if cpu >= 64 || slot < 0 || slot as u32 >= unsafe { plan_candidate_count(view.plan) } {
        return false;
    }
    let slot = slot as usize;
    let target = unsafe { candidate_slice(view.cand_base, slot) };
    let state = unsafe { slice_state(target) };
    let tid = unsafe { slice_tid(target) };
    if state.is_null() || tid <= 0 {
        return false;
    }
    if unsafe { slice_enabled(target) } != 0
        || unsafe { slice_service(target) } != 0
        || unsafe { slice_u32(target, SLICE_EXECUTED_LANE) } != 0
        || unsafe { slice_u32(target, SLICE_EXECUTED_WORK) } != 0
    {
        return false;
    }
    let allowed = unsafe { slice_allowed_cpus(target) };
    if allowed != 0 && allowed & (1u64 << cpu) == 0 {
        return false;
    }
    for lane in 0..view.count {
        let primary = unsafe { primary_slice(view.slices_base, lane) };
        let primary_state = unsafe { slice_state(primary) };
        if primary_state.is_null() {
            continue;
        }
        let primary_tid = unsafe { slice_tid(primary) };
        if primary_state == state || (primary_tid > 0 && primary_tid == tid) {
            return false;
        }
    }
    for (lane, job) in lanes.iter().enumerate() {
        if lane >= view.count || running_mask & (1u32 << lane) == 0 {
            continue;
        }
        if job.target_state == state || (job.target_tid > 0 && job.target_tid == tid) {
            return false;
        }
    }
    for prior in 0..slot {
        let other = unsafe { candidate_slice(view.cand_base, prior) };
        let other_state = unsafe { slice_state(other) };
        if other_state.is_null() {
            continue;
        }
        let other_tid = unsafe { slice_tid(other) };
        if other_state == state || (other_tid > 0 && other_tid == tid) {
            return false;
        }
    }
    true
}

unsafe fn continuation_aliases_running(
    lanes: &LaneJobs,
    running_mask: u32,
    lane: usize,
    target_state: *mut c_void,
    target_tid: i32,
) -> bool {
    for (other, job) in lanes.iter().enumerate() {
        if other == lane || running_mask & (1u32 << other) == 0 {
            continue;
        }
        if job.target_state == target_state || (target_tid > 0 && job.target_tid == target_tid) {
            return true;
        }
    }
    false
}

/// Run one owner round with an explicit BrowserSmpSlice array.
///
/// # Safety
/// `slices_base` must point to `count` contiguous 264-byte BrowserSmpSlice ABI
/// records (`BrowserSmpSlice` in `libfibercpu/src/bindings.h`), and each active
/// lane's record must carry a valid non-null `state` and stable kernel
/// metadata. `plan`, when non-null, must be the validated plan built from a
/// separate candidate BrowserSmpSlice array. The caller keeps both arrays,
/// borrowed futex/FD tables, and worker stack storage alive until every
/// started tracked job has been drained before this function returns.
unsafe fn run_coordinated(
    core: &Arc<BrowserPoolCore>,
    active_mask: u32,
    count: u32,
    slices_base: *mut u8,
    plan: *mut BrowserLeasePlan,
) -> i32 {
    let mut lanes = [LaneJob::EMPTY; MAX_LANES as usize];
    let mut running = 0u32;
    let mut failed = false;
    let mut stop_new = false;
    let mut fresh_jobs = 0u32;
    let start = Instant::now();
    let candidate_count = if plan.is_null() {
        0usize
    } else {
        unsafe { plan_candidate_count(plan) as usize }
    };
    let fresh_cap = count
        .saturating_mul(MAX_TARGET_CONTINUATIONS)
        .saturating_add(
            (candidate_count as u32).saturating_mul(MAX_TARGET_CONTINUATIONS.saturating_add(1)),
        )
        .min(MAX_FRESH_JOBS);
    let cand_base = if plan.is_null() {
        ptr::null_mut()
    } else {
        unsafe { plan_candidates(plan) as *mut u8 }
    };

    if !plan.is_null() {
        for slot in 0..candidate_count.min(MAX_LANES as usize) {
            let target = unsafe { candidate_slice(cand_base, slot) };
            unsafe {
                write_slice_u32(target, SLICE_EXECUTED_LANE, 0);
                write_slice_u32(target, SLICE_EXECUTED_WORK, 0);
            }
        }
    }

    let mut max_us = 0u32;
    for lane in 0..count as usize {
        if active_mask & (1u32 << lane) == 0 {
            continue;
        }
        let target = unsafe { primary_slice(slices_base, lane) };
        let state = unsafe { slice_state(target) };
        if state.is_null() {
            failed = true;
            break;
        }
        let tid = unsafe { slice_tid(target) };
        if tid < 0 {
            failed = true;
            break;
        }
        for (earlier, job) in lanes.iter().enumerate().take(lane) {
            if active_mask & (1u32 << earlier) == 0 {
                continue;
            }
            if job.target_state == state || (tid > 0 && job.target_tid == tid) {
                failed = true;
                break;
            }
        }
        if failed {
            break;
        }
        unsafe {
            write_slice_u32(target, SLICE_EXECUTED_LANE, 0);
            write_slice_u32(target, SLICE_EXECUTED_WORK, 0);
        }
        let round_us = unsafe { slice_u32(target, SLICE_ROUND_MAX_US) };
        max_us = max_us.max(round_us);
        lanes[lane].target_ptr = target;
        lanes[lane].target_state = state;
        lanes[lane].target_tid = tid;
        lanes[lane].is_primary_target = true;
        lanes[lane].lease_slot = 0;
        lanes[lane].continuation_count = 0;
        lanes[lane].allow_leases = false;
    }
    if failed {
        return 0;
    }
    let horizon = if max_us == 0 {
        None
    } else {
        let micros = (max_us as u64).saturating_mul(2).min(MAX_HORIZON_US);
        start.checked_add(Duration::from_micros(micros))
    };
    let within_horizon = || match horizon {
        Some(deadline) => Instant::now() < deadline,
        None => true,
    };

    for lane in 0..count as usize {
        if active_mask & (1u32 << lane) == 0 {
            continue;
        }
        let target = lanes[lane].target_ptr;
        let enabled = unsafe { slice_enabled(target) };
        let pinned = if enabled != 0 {
            unsafe { slice_kernel_cpu(target) }
        } else {
            lane as u32
        };
        if pinned >= 64 {
            failed = true;
            break;
        }
        if enabled != 0 {
            let allowed = unsafe { slice_allowed_cpus(target) };
            if allowed != 0 && allowed & (1u64 << pinned) == 0 {
                failed = true;
                break;
            }
        }
        lanes[lane].job_pinned_cpu = pinned;
        lanes[lane].available_cpu = pinned;
        let payload = encode_primary(lane, pinned);
        if !start_tracked_job(core, &mut lanes, &mut running, lane, payload, true) {
            failed = true;
            break;
        }
    }
    if failed && running != 0 {
        core.pool.stop();
    }

    while running != 0 {
        let completion = core.pool.take_any().or_else(|| core.pool.wait_any());
        let Some(completion) = completion else {
            failed = true;
            break;
        };
        let lane = completion.lane() as usize;
        if lane >= MAX_LANES as usize || lane >= count as usize || running & (1u32 << lane) == 0 {
            failed = true;
            stop_new = true;
            if core.pool.state() == PoolState::Running {
                core.pool.stop();
            }
            continue;
        }
        let expected_generation = lanes[lane].submission_generation;
        let expected_payload = lanes[lane].payload;
        let envelope_valid = completion.pool_generation() == core.generation
            && completion.submission_generation() == expected_generation
            && completion.payload() == expected_payload;
        let phase = completion.phase();
        running &= !(1u32 << lane);
        let was_initial = lanes[lane].initial;
        if failed {
            continue;
        }
        if !envelope_valid || phase != CompletionPhase::Completed {
            failed = true;
            stop_new = true;
            if core.pool.state() == PoolState::Running {
                core.pool.stop();
            }
            continue;
        }

        let result = load_result(core, lane);
        let target = lanes[lane].target_ptr;
        let previous_work = unsafe { slice_u32(target, SLICE_EXECUTED_WORK) };
        unsafe {
            write_slice_u32(target, SLICE_EXECUTED_LANE, lane as u32 + 1);
            write_slice_u32(
                target,
                SLICE_EXECUTED_WORK,
                accumulate_work(previous_work, result.consumed_work),
            );
        }
        if !plan.is_null() {
            unsafe {
                if lanes[lane].is_primary_target {
                    let field = plan_first_work(plan, lane);
                    let previous = field.read();
                    field.write(accumulate_work(previous, result.consumed_work));
                } else {
                    let field = plan_next_work(plan, lane);
                    let previous = field.read();
                    field.write(accumulate_work(previous, result.consumed_work));
                }
            }
        }
        let target_tid = lanes[lane].target_tid;
        let result_valid = result.accepted != 0
            && result.tid == target_tid
            && target_tid >= 0
            && unsafe { slice_state(target) } == lanes[lane].target_state
            && unsafe { slice_tid(target) } == target_tid
            && result.pinned_cpu == lanes[lane].job_pinned_cpu
            && result.pinned_cpu < 64;
        if !result_valid {
            failed = true;
            stop_new = true;
            if core.pool.state() == PoolState::Running {
                core.pool.stop();
            }
            continue;
        }
        if needs_owner_rendezvous(&result) {
            stop_new = true;
        }
        if was_initial {
            lanes[lane].available_cpu = result.pinned_cpu;
            lanes[lane].allow_leases = primary_can_followup(&result);
        }
        if failed || stop_new || fresh_jobs >= fresh_cap || !within_horizon() {
            continue;
        }
        let live_stop = core.stop_requested(lane as u32);
        if live_stop & (GUEST_ROUND_SERVICE_STOP | GUEST_ROUND_URGENT_INGRESS) != 0 {
            stop_new = true;
            continue;
        }

        let mut scheduled = false;
        if !plan.is_null() && lanes[lane].allow_leases && primary_can_followup(&result) {
            let cpu = lanes[lane].available_cpu;
            if cpu < 64 {
                let leases_ptr = unsafe { plan_leases(plan) };
                let generation = unsafe { plan_generation(plan) };
                let leases = unsafe { &*(leases_ptr as *const Leases) };
                let running_snapshot = running;
                let lanes_ref = &lanes;
                let view = LeaseView {
                    plan,
                    cand_base,
                    slices_base,
                    count: count as usize,
                };
                let claimed = leases.claim_filtered(generation, cpu, |slot| unsafe {
                    candidate_valid_at(view, slot, cpu, lanes_ref, running_snapshot)
                });
                if let Some(slot) = claimed {
                    if slot < 0 || slot as u32 >= unsafe { plan_candidate_count(plan) } {
                        failed = true;
                        stop_new = true;
                        core.pool.stop();
                        continue;
                    }
                    let slot = slot as usize;
                    let candidate = unsafe { candidate_slice(cand_base, slot) };
                    let state = unsafe { slice_state(candidate) };
                    let tid = unsafe { slice_tid(candidate) };
                    lanes[lane].target_ptr = candidate;
                    lanes[lane].target_state = state;
                    lanes[lane].target_tid = tid;
                    lanes[lane].is_primary_target = false;
                    lanes[lane].lease_slot = slot as u32;
                    lanes[lane].job_pinned_cpu = cpu;
                    lanes[lane].continuation_count = 0;
                    unsafe {
                        plan_slot(plan, lane).write(slot as i32);
                    }
                    let payload = encode_lease(slot, cpu);
                    if start_tracked_job(core, &mut lanes, &mut running, lane, payload, false) {
                        fresh_jobs = fresh_jobs.saturating_add(1);
                        scheduled = true;
                    } else {
                        failed = true;
                        stop_new = true;
                        core.pool.stop();
                    }
                }
            }
        }
        if failed || stop_new || scheduled {
            continue;
        }
        if pure_budget_can_continue(&result) {
            let limit = unsafe { slice_u32(target, SLICE_CONTINUATION_LIMIT) }
                .min(MAX_TARGET_CONTINUATIONS);
            if lanes[lane].continuation_count < limit
                && !unsafe {
                    continuation_aliases_running(
                        &lanes,
                        running,
                        lane,
                        lanes[lane].target_state,
                        lanes[lane].target_tid,
                    )
                }
            {
                lanes[lane].continuation_count += 1;
                let payload = if lanes[lane].is_primary_target {
                    encode_primary(lane, lanes[lane].job_pinned_cpu)
                } else {
                    encode_lease(lanes[lane].lease_slot as usize, lanes[lane].job_pinned_cpu)
                };
                if !start_tracked_job(core, &mut lanes, &mut running, lane, payload, false) {
                    failed = true;
                    stop_new = true;
                    core.pool.stop();
                } else {
                    fresh_jobs = fresh_jobs.saturating_add(1);
                }
            }
        }
    }
    if failed || core.pool.state() != PoolState::Running {
        0
    } else {
        1
    }
}

/// Execute one synchronous owner round.
///
/// # Safety
/// `payload` is the non-null address of the owner's `BrowserSmpSlice` array
/// (`count` contiguous 264-byte records, stride 264; `AArch64_RunBrowserRound`
/// passes its `slices` pointer, C# passes its stackalloc work array). A null
/// payload is rejected before any lane is touched. Every actual run uses the
/// tracked coordinator: initial primary jobs, stolen ready lease jobs and
/// bounded pure-BUDGET continuations are tracked jobs; the array, plan
/// candidate array and borrowed futex/FD tables stay pinned until all started
/// tracked jobs are drained before returning to C#.
#[no_mangle]
pub unsafe extern "C" fn fk_browser_pool_run(
    handle: *mut c_void,
    active_mask: u32,
    count: u32,
    payload: usize,
    plan: *mut BrowserLeasePlan,
    dispatch_generation: u64,
) -> i32 {
    if handle.is_null() || payload == 0 {
        return 0;
    }
    let handle = unsafe { &*handle.cast::<BrowserPoolHandle>() };
    let core = &handle.core;
    if count == 0 || count > core.lanes as u32 || count > MAX_LANES {
        return 0;
    }
    if active_mask & !((1u32 << count) - 1) != 0 || dispatch_generation == 0 {
        return 0;
    }
    if !plan.is_null() && !unsafe { validate_plan_shape(plan, core.lanes as u32, count) } {
        return 0;
    }
    if handle
        .busy
        .compare_exchange(false, true, Ordering::AcqRel, Ordering::Acquire)
        .is_err()
    {
        return 0;
    }
    let _guard = RoundGuard { handle };
    if !plan.is_null() {
        for lane in 0..MAX_LANES as usize {
            unsafe {
                plan_first_work(plan, lane).write(0);
                plan_next_work(plan, lane).write(0);
            }
        }
    }

    unsafe { run_coordinated(core, active_mask, count, payload as *mut u8, plan) }
}

#[no_mangle]
pub unsafe extern "C" fn fk_browser_pool_failed_lane(handle: *mut c_void) -> i32 {
    if handle.is_null() {
        return -1;
    }
    let handle = unsafe { &*handle.cast::<BrowserPoolHandle>() };
    handle.core.failed_lane.load(Ordering::Acquire)
}

/// Configured lane count of the pool.
#[no_mangle]
pub unsafe extern "C" fn fk_browser_pool_lanes(handle: *mut c_void) -> u32 {
    if handle.is_null() {
        return 0;
    }
    let handle = unsafe { &*handle.cast::<BrowserPoolHandle>() };
    handle.core.lanes as u32
}

extern "C" {
    fn pthread_create(
        thread: *mut u32,
        attr: *const c_void,
        start: unsafe extern "C" fn(*mut c_void) -> *mut c_void,
        arg: *mut c_void,
    ) -> i32;
    fn pthread_join(thread: u32, retval: *mut *mut c_void) -> i32;
}
