//! Browser vCPU pool adapter for the shared resident worker state machine.
//!
//! Rust owns the pool, pthread creation/join, job submission, claim/finish,
//! parking, stop and the generation-checked JS resume bindings. C++ keeps the
//! per-lane CPU/JIT callbacks, templates, pair pages and module channels.
use super::cpu::{
    CPU_SLICE_EXIT_FAILURE, CPU_SLICE_EXIT_FAULT, CPU_SLICE_EXIT_SERVICE, CPU_SLICE_EXIT_STOP,
    CPU_SLICE_EXIT_WAIT,
};
use super::pool::{Pool, PoolFinish, PoolState, PoolToken};
use super::worker::{StepContext, StepOutcome, WorkerPhase, WorkerStep};
use crate::leases::{fk_leases_dispatch, Leases};
use std::collections::HashMap;
use std::ffi::c_void;
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::ptr;
use std::sync::atomic::{AtomicBool, AtomicI32, AtomicU32, AtomicUsize, Ordering};
use std::sync::{Arc, Condvar, LazyLock, Mutex, MutexGuard};

const MAX_LANES: u32 = 4;
const BROWSER_SPIN_US: u32 = 50;
const CREATE_OK: i32 = 1;
const CREATE_CLEAN_FAILURE: i32 = 0;
const CREATE_LIVE_PEER: i32 = 2;
const GUEST_ROUND_SERVICE_STOP: u32 = 1;
const GUEST_ROUND_URGENT_INGRESS: u32 = 2;

type BindHook = unsafe extern "C" fn(*mut c_void, u32) -> i32;
type PumpHook = unsafe extern "C" fn(*mut c_void, u32, u32) -> i32;
type ExecuteHook = unsafe extern "C" fn(*mut c_void, u32, usize) -> i32;
type CloseHook = unsafe extern "C" fn(*mut c_void, u32);
type RetireHook = unsafe extern "C" fn(*mut c_void, u32);
type PendingHook = unsafe extern "C" fn(*mut c_void, u32) -> i32;
type ExecuteV2Hook = unsafe extern "C" fn(*mut c_void, u32, usize, *mut BrowserStepResult) -> i32;
type FollowupHook = unsafe extern "C" fn(*mut c_void, u32, u32, u32, *mut BrowserStepResult) -> i32;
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

/// Mirrors `BrowserPoolHooks` in `libfibercpu/src/browser_smp.cpp`.
#[repr(C)]
#[derive(Clone, Copy)]
pub struct BrowserPoolHooks {
    pub context: *mut c_void,
    pub bind: Option<BindHook>,
    pub pump: Option<PumpHook>,
    pub execute: Option<ExecuteHook>,
    pub close: Option<CloseHook>,
    pub retire: Option<RetireHook>,
    pub pending: Option<PendingHook>,
    pub execute_v2: Option<ExecuteV2Hook>,
    pub followup: Option<FollowupHook>,
    pub stop_requested: Option<StopHook>,
}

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
    round_plan: AtomicUsize,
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

    fn followup(&self, lane: u32, slot: u32, pinned_cpu: u32, out: &mut BrowserStepResult) -> bool {
        match self.hooks.followup {
            Some(hook) => unsafe { hook(self.hooks.context, lane, slot, pinned_cpu, out) != 0 },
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
        if lane == 0 || lane >= self.lanes as u32 {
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

struct FollowupClaim {
    core: Arc<BrowserPoolCore>,
    lane: u32,
    plan: *mut BrowserLeasePlan,
    primary: BrowserStepResult,
    failed: bool,
}

unsafe extern "C" fn followup_claim(context: usize, slot: i32) -> i32 {
    let state = unsafe { &mut *(context as *mut FollowupClaim) };
    let candidate_count = unsafe { plan_candidate_count(state.plan) };
    if slot < 0 || slot as u32 >= candidate_count {
        state.failed = true;
        return 0;
    }
    let lane = state.lane as usize;
    // Publish the claimed slot even if the second CPU entry later rejects.
    unsafe {
        plan_slot(state.plan, lane).write(slot);
    }
    let mut out = BrowserStepResult::default();
    let ok = state
        .core
        .followup(state.lane, slot as u32, state.primary.pinned_cpu, &mut out);
    unsafe {
        plan_next_work(state.plan, lane).write(out.consumed_work);
    }
    if !ok || out.accepted == 0 {
        state.failed = true;
    }
    0
}

fn step_action(core: &Arc<BrowserPoolCore>, lane: u32, step: StepContext) -> StepAction {
    if lane != 0 && step.resume.is_none() && core.pending(lane) {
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

    let plan_ptr = core.round_plan.load(Ordering::Acquire) as *mut BrowserLeasePlan;
    let mut primary = BrowserStepResult::default();
    let primary_ok = core.execute_v2(lane, step.payload, &mut primary);
    if !plan_ptr.is_null() {
        unsafe {
            plan_first_work(plan_ptr, lane as usize).write(primary.consumed_work);
        }
    }
    if !primary_ok || primary.accepted == 0 {
        return fail_step(core, lane, step);
    }

    let mut followup_failed = false;
    if !plan_ptr.is_null() && primary_can_followup(&primary) {
        let live_stop = core.stop_requested(lane);
        if live_stop & (GUEST_ROUND_SERVICE_STOP | GUEST_ROUND_URGENT_INGRESS) == 0 {
            let mut state = FollowupClaim {
                core: Arc::clone(core),
                lane,
                plan: plan_ptr,
                primary,
                failed: false,
            };
            let leases_ptr = unsafe { plan_leases(plan_ptr) };
            let generation = unsafe { plan_generation(plan_ptr) };
            let leases = unsafe { &*(leases_ptr as *const Leases) };
            unsafe {
                fk_leases_dispatch(
                    leases,
                    generation,
                    primary.pinned_cpu,
                    1,
                    followup_claim,
                    &mut state as *mut FollowupClaim as usize,
                );
            }
            followup_failed = state.failed;
        }
    }
    if followup_failed {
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
        self.handle.core.round_plan.store(0, Ordering::Release);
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
        core.retire(0);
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
        && hooks.execute.is_some()
        && hooks.close.is_some()
        && hooks.retire.is_some()
        && hooks.pending.is_some()
        && hooks.execute_v2.is_some()
        && hooks.followup.is_some()
        && hooks.stop_requested.is_some()
}

/// Create a Browser pool owned by Rust and start the prewarmed peers.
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
            expected_peers: lanes as usize - 1,
            ready: 0,
            failed: false,
        }),
        startup_cv: Condvar::new(),
        failed_lane: AtomicI32::new(-1),
        closing: AtomicBool::new(false),
        closed_mask: AtomicU32::new(0),
        round_plan: AtomicUsize::new(0),
    });

    if !core.bind(0) {
        core.record_failure(0);
        core.retire(0);
        return ptr::null_mut();
    }

    let mut threads = vec![0u32; lanes as usize];
    let mut launched = Vec::new();
    let mut spawn_failed = false;
    for lane in 1..lanes {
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

/// Destroy a Browser pool, joining every peer before releasing its buffers.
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
    for lane in 1..core.lanes {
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

/// Execute one synchronous owner round.
#[no_mangle]
pub unsafe extern "C" fn fk_browser_pool_run(
    handle: *mut c_void,
    active_mask: u32,
    count: u32,
    payload: usize,
    plan: *mut BrowserLeasePlan,
    dispatch_generation: u64,
) -> i32 {
    if handle.is_null() {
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
    core.round_plan.store(plan as usize, Ordering::Release);
    if !plan.is_null() {
        for lane in 0..MAX_LANES as usize {
            unsafe {
                plan_first_work(plan, lane).write(0);
                plan_next_work(plan, lane).write(0);
            }
        }
    }

    let mut submitted = 0u32;
    let mut failed = false;
    for lane in 1..count as usize {
        if active_mask & (1u32 << lane) == 0 {
            continue;
        }
        if core.pool.submit(lane, payload) {
            submitted |= 1u32 << lane;
        } else {
            core.record_failure(lane as u32);
            failed = true;
        }
    }
    if active_mask & 1 != 0 {
        if core.pool.submit(0, payload) {
            match core.pool.claim_step(0) {
                Ok(WorkerStep::Run(step)) => match step_action(core, 0, step) {
                    StepAction::Continue => {}
                    StepAction::Yielded | StepAction::Exited => {
                        core.record_failure(0);
                        failed = true;
                    }
                },
                Ok(WorkerStep::Park) | Ok(WorkerStep::Exit) | Err(_) => {
                    core.record_failure(0);
                    failed = true;
                }
            }
        } else {
            core.record_failure(0);
            failed = true;
        }
    }
    for lane in 1..count as usize {
        if submitted & (1u32 << lane) == 0 {
            continue;
        }
        match core.pool.wait_job(lane) {
            Ok(WorkerPhase::Done) => {}
            Ok(_) | Err(_) => failed = true,
        }
    }
    if failed || core.pool.state() != PoolState::Running {
        0
    } else {
        1
    }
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
