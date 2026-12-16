//! Browser vCPU pool adapter for the shared resident worker state machine.
//!
//! Rust owns the pool, pthread creation/join, job submission, claim/finish,
//! parking, stop and the generation-checked JS resume bindings. C++ keeps the
//! per-lane CPU/JIT callbacks, templates, pair pages and module channels.
use super::cpu::{
    CPU_SLICE_EXIT_BUDGET, CPU_SLICE_EXIT_FAILURE, CPU_SLICE_EXIT_FAULT, CPU_SLICE_EXIT_SERVICE,
    CPU_SLICE_EXIT_STOP, CPU_SLICE_EXIT_WAIT,
};
use super::pool::{CompletionPhase, Pool, PoolFinish, PoolState, PoolToken, TrackedCompletion};
use super::stop_trace::{
    StopTraceCause, StopTraceObservation, StopTraceRecorder, StopTraceV1, STOP_TRACE_SIZE,
};
use super::worker::{StepContext, StepOutcome, WorkerStep};
use crate::browser::{accumulate_work, BrowserKernel};
use crate::leases::Leases;
use std::cell::UnsafeCell;
use std::collections::HashMap;
use std::ffi::c_void;
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::ptr;
use std::sync::atomic::{AtomicBool, AtomicI32, AtomicU32, AtomicU64, Ordering};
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
const RESERVED_TICKET: u64 = u64::MAX;
const SWITCH_DISABLED: u32 = 0;
const SWITCH_STAGING: u32 = 1;
const SWITCH_OPEN: u32 = 2;
const SWITCH_BLOCKED: u32 = 3;
// Owned rounds have at most MAX_LANES primary targets and candidates with
// MAX_TARGET_CONTINUATIONS continuations each (mode-3 renewal is plan-less).
// Each candidate's initial run is counted once whether the owner or the worker
// claims it, so the round can never exceed fresh_cap or MAX_FRESH_JOBS.
const _: () = assert!(
    MAX_LANES * MAX_TARGET_CONTINUATIONS + MAX_LANES * (MAX_TARGET_CONTINUATIONS + 1)
        <= MAX_FRESH_JOBS
);
static NEXT_SUBMISSION_ID: AtomicU64 = AtomicU64::new(1);

fn next_submission_id() -> Option<u64> {
    // Issue IDs strictly in 1..RESERVED_TICKET. Reaching RESERVED_TICKET (or
    // an invalid zero counter) is a permanent fail-closed state: no ID is
    // issued again for the lifetime of the process.
    NEXT_SUBMISSION_ID
        .try_update(Ordering::Relaxed, Ordering::Relaxed, |current| {
            if current == 0 || current == RESERVED_TICKET {
                None
            } else {
                current.checked_add(1)
            }
        })
        .ok()
}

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

/// True when the completed lane's own kernel slot records no direct kernel
/// activity. C++ resets these activity fields when preparing each lane record.
/// Raw test targets with `kernel.enabled == 0` also satisfy this check when no
/// kernel work occurred. Only the completed target is read.
unsafe fn kernel_activity_clear(target: *mut u8) -> bool {
    unsafe {
        // C++ resets an idle hint to -1. Zero-initialized raw ABI test targets
        // use 0; treat both as idle and detect real hints on nonzero values.
        let fd_hint = slice_kernel_i32(target, std::mem::offset_of!(BrowserKernel, fd_hint));
        (fd_hint == -1 || fd_hint == 0)
            && slice_kernel_u64(target, std::mem::offset_of!(BrowserKernel, last_pc)) == 0
            && slice_kernel_u32(target, std::mem::offset_of!(BrowserKernel, identities)) == 0
            && slice_kernel_u32(target, std::mem::offset_of!(BrowserKernel, fallbacks)) == 0
            && slice_kernel_u32(target, std::mem::offset_of!(BrowserKernel, queries)) == 0
            && slice_kernel_u32(target, std::mem::offset_of!(BrowserKernel, clocks)) == 0
            && slice_kernel_u64(target, std::mem::offset_of!(BrowserKernel, address)) == 0
            && slice_kernel_u64(target, std::mem::offset_of!(BrowserKernel, ticket)) == 0
            && slice_kernel_u32(target, std::mem::offset_of!(BrowserKernel, mask)) == 0
            && slice_kernel_i32(target, std::mem::offset_of!(BrowserKernel, created)) == 0
            && slice_kernel_i32(target, std::mem::offset_of!(BrowserKernel, woken)) == 0
            && slice_kernel_u32(target, std::mem::offset_of!(BrowserKernel, futexes)) == 0
            && slice_kernel_u32(target, std::mem::offset_of!(BrowserKernel, fd_calls)) == 0
            && slice_kernel_u32(target, std::mem::offset_of!(BrowserKernel, reads)) == 0
            && slice_kernel_u32(target, std::mem::offset_of!(BrowserKernel, dups)) == 0
            && slice_kernel_u32(target, std::mem::offset_of!(BrowserKernel, closes)) == 0
            && slice_kernel_u32(target, std::mem::offset_of!(BrowserKernel, preads)) == 0
            && slice_kernel_u32(target, std::mem::offset_of!(BrowserKernel, cross_closes)) == 0
            && slice_kernel_u32(target, std::mem::offset_of!(BrowserKernel, page_reads)) == 0
            && slice_kernel_u32(target, std::mem::offset_of!(BrowserKernel, deferred_nr)) == 0
            && slice_kernel_u32(target, std::mem::offset_of!(BrowserKernel, deferred_reason)) == 0
    }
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

/// Compact copy of one initial primary lane's immutable early-switch inputs.
/// Written by the owner before initial submit, kept in that lane's cell across
/// a pre-execution pending/pump yield, and taken by the owning worker only when
/// its step is actually about to execute. Never shared with sibling lanes.
#[derive(Clone, Copy)]
struct EarlySwitchInput {
    leases: usize,
    lease_generation: u64,
    target_ptr: usize,
    target_state: u64,
    target_tid: i32,
    pinned_cpu: u32,
    candidate_states: [u64; MAX_LANES as usize],
    candidate_tids: [i32; MAX_LANES as usize],
    candidate_allowed: [u64; MAX_LANES as usize],
    candidate_count: u32,
    horizon: Option<Instant>,
}

#[derive(Clone, Copy, Default)]
struct EarlySwitchDone {
    slot: u32,
    result: BrowserStepResult,
}

#[derive(Clone, Copy, Default)]
struct LaneOutput {
    primary: BrowserStepResult,
    early: Option<EarlySwitchDone>,
}

#[derive(Clone, Copy, Default)]
struct LaneCell {
    output: LaneOutput,
    input: Option<EarlySwitchInput>,
}

struct LaneResult {
    cell: UnsafeCell<LaneCell>,
}

// SAFETY: the owner writes `input` before submitting that lane's tracked job;
// the owning worker leaves it in place across a pre-execution pending/pump
// yield, takes and clears it only immediately before executing that step, then
// overwrites `output` before publishing the tracked completion. A yielded job
// blocks further submits on that lane, and every terminal path clears inputs:
// begin clears before staging a new generation and again on start failure,
// terminal advance and destroy drain clear before a new round or join, and
// partial startup never stages an input. The owner reads `output` only after
// consuming that completion (the pool completion mutex provides the
// release/acquire edge). No lane touches a sibling's cell.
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
    switch_gate: AtomicU32,
    results: [LaneResult; MAX_LANES as usize],
}

impl BrowserPoolCore {
    fn reset_switch(&self, owned: bool) {
        self.switch_gate.store(
            if owned {
                SWITCH_STAGING
            } else {
                SWITCH_DISABLED
            },
            Ordering::Release,
        );
    }

    fn publish_switch(&self) -> bool {
        self.switch_gate
            .compare_exchange(
                SWITCH_STAGING,
                SWITCH_OPEN,
                Ordering::AcqRel,
                Ordering::Acquire,
            )
            .is_ok()
    }

    fn block_switch(&self) {
        let mut state = self.switch_gate.load(Ordering::Acquire);
        loop {
            if state != SWITCH_STAGING && state != SWITCH_OPEN {
                return;
            }
            match self.switch_gate.compare_exchange_weak(
                state,
                SWITCH_BLOCKED,
                Ordering::AcqRel,
                Ordering::Acquire,
            ) {
                Ok(_) => return,
                Err(actual) => state = actual,
            }
        }
    }

    fn switch_open(&self) -> bool {
        self.switch_gate.load(Ordering::Acquire) == SWITCH_OPEN
    }

    /// Consume the open early-switch gate for the round's first valid parked
    /// WAIT primary. Runs as the owned primary predicate under the Leases
    /// lock and only performs an atomic transition; no hook or target read.
    fn consume_park_switch(&self) -> bool {
        self.switch_gate
            .compare_exchange(
                SWITCH_OPEN,
                SWITCH_BLOCKED,
                Ordering::AcqRel,
                Ordering::Acquire,
            )
            .is_ok()
    }

    fn switch_blocked(&self) -> bool {
        self.switch_gate.load(Ordering::Acquire) == SWITCH_BLOCKED
    }

    fn record_failure(&self, lane: u32) {
        self.block_switch();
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

fn prep_early_input(core: &BrowserPoolCore, lane: u32, input: EarlySwitchInput) {
    if (lane as usize) < MAX_LANES as usize {
        unsafe {
            (*core.results[lane as usize].cell.get()).input = Some(input);
        }
    }
}

fn clear_early_inputs(core: &BrowserPoolCore) {
    for lane in 0..MAX_LANES as usize {
        unsafe {
            (*core.results[lane].cell.get()).input = None;
        }
    }
}

fn take_early_input(core: &BrowserPoolCore, lane: u32) -> Option<EarlySwitchInput> {
    if (lane as usize) >= MAX_LANES as usize {
        return None;
    }
    unsafe { (*core.results[lane as usize].cell.get()).input.take() }
}

fn store_output(core: &BrowserPoolCore, lane: u32, output: LaneOutput) {
    if (lane as usize) < MAX_LANES as usize {
        unsafe {
            (*core.results[lane as usize].cell.get()).output = output;
        }
    }
}

fn load_output(core: &BrowserPoolCore, lane: usize) -> LaneOutput {
    unsafe { (*core.results[lane].cell.get()).output }
}

fn result_identity_valid(out: &BrowserStepResult, target_tid: i32, pinned_cpu: u32) -> bool {
    out.accepted != 0
        && out.tid == target_tid
        && target_tid >= 0
        && out.pinned_cpu == pinned_cpu
        && out.pinned_cpu < 64
}

fn browser_result_valid(
    target: *mut u8,
    target_state: usize,
    target_tid: i32,
    pinned_cpu: u32,
    result: &BrowserStepResult,
) -> bool {
    result_identity_valid(result, target_tid, pinned_cpu)
        && target_state != 0
        && unsafe { slice_state(target) as usize == target_state }
        && unsafe { slice_tid(target) == target_tid }
}

/// Verified result envelope for an initial owned Browser primary that parked
/// in an untimed private futex WAIT. Common payload/target/identity checks
/// already ran in `try_early_switch`; this reads only result fields and this
/// lane's own target record. `futex_table` stays an opaque nonzero word and is
/// never dereferenced, and kernel fields are not walked for pure-budget results.
fn parked_wait_primary(
    target: *mut u8,
    input: &EarlySwitchInput,
    primary: &BrowserStepResult,
    raw_service: i32,
) -> bool {
    if primary.exit != CPU_SLICE_EXIT_SERVICE
        || primary.service != 3
        || raw_service != 3
        || primary.stop_requested != GUEST_ROUND_SERVICE_STOP
        || input.target_tid <= 0
        || primary.consumed_work == 0
        || primary.promoted != 0
        || primary.deferred_interrupts != 0
        || primary.deferred_faults != 0
        || primary.interrupt_vector >= 0
    {
        return false;
    }
    unsafe {
        let futex_table =
            slice_kernel_u64(target, std::mem::offset_of!(BrowserKernel, futex_table));
        let allowed = slice_allowed_cpus(target);
        slice_enabled(target) == 1
            && slice_kernel_cpu(target) == input.pinned_cpu
            && (allowed == 0 || allowed & (1u64 << input.pinned_cpu) != 0)
            && futex_table != 0
            && slice_kernel_u32(target, std::mem::offset_of!(BrowserKernel, futexes)) > 0
            && slice_kernel_u64(target, std::mem::offset_of!(BrowserKernel, ticket)) != 0
            && slice_kernel_u32(target, std::mem::offset_of!(BrowserKernel, mask)) != 0
            && slice_kernel_u64(target, std::mem::offset_of!(BrowserKernel, address)) & 3 == 0
            && matches!(
                slice_kernel_i32(target, std::mem::offset_of!(BrowserKernel, created)),
                0 | 1
            )
            && slice_kernel_i32(target, std::mem::offset_of!(BrowserKernel, woken)) == 0
    }
}

fn early_primary_payload(payload: usize, lane: u32, input: &EarlySwitchInput) -> bool {
    let kind = payload & JOB_KIND_MASK;
    let index = (payload >> JOB_INDEX_SHIFT) & 0xf;
    let pinned = ((payload >> JOB_PINNED_SHIFT) & 0x3f) as u32;
    kind == JOB_KIND_PRIMARY && index == lane as usize && pinned == input.pinned_cpu
}

fn early_leases(input: &EarlySwitchInput) -> &Leases {
    // SAFETY: the plan's Leases handle is live for the whole active round and
    // is only used for pure admission/claim under its own mutex.
    unsafe { &*(input.leases as *const Leases) }
}

fn early_candidate_matches(
    input: &EarlySwitchInput,
    cpu: u32,
    slot: i32,
    binding: crate::leases::OwnedBinding,
) -> bool {
    if slot < 0 || slot as u32 >= input.candidate_count {
        return false;
    }
    let slot = slot as usize;
    if slot >= MAX_LANES as usize {
        return false;
    }
    let state = input.candidate_states[slot];
    let tid = input.candidate_tids[slot];
    if state == 0 || tid <= 0 {
        return false;
    }
    let allowed = input.candidate_allowed[slot];
    if allowed != 0 && allowed & (1u64 << cpu) == 0 {
        return false;
    }
    binding.tid == tid && binding.state == state
}

fn run_early_lease(
    core: &Arc<BrowserPoolCore>,
    lane: u32,
    input: &EarlySwitchInput,
    slot: u32,
) -> EarlySwitchDone {
    let mut result = BrowserStepResult::default();
    let ok = core.execute_v2(
        lane,
        encode_lease(slot as usize, input.pinned_cpu),
        &mut result,
    );
    if !ok {
        result.accepted = 0;
    }
    let candidate_tid = input.candidate_tids[slot as usize];
    if !ok
        || !result_identity_valid(&result, candidate_tid, input.pinned_cpu)
        || result.stop_requested != 0
        || needs_owner_rendezvous(&result)
    {
        core.block_switch();
    }
    EarlySwitchDone { slot, result }
}

fn try_early_switch(
    core: &Arc<BrowserPoolCore>,
    lane: u32,
    payload: usize,
    input: &EarlySwitchInput,
    primary: &mut BrowserStepResult,
) -> Option<EarlySwitchDone> {
    if !early_primary_payload(payload, lane, input) {
        if needs_owner_rendezvous(primary) || primary.stop_requested != 0 {
            core.block_switch();
        }
        return None;
    }
    let target = input.target_ptr as *mut u8;
    if target.is_null() || input.pinned_cpu >= 64 {
        core.block_switch();
        return None;
    }
    if !browser_result_valid(
        target,
        input.target_state as usize,
        input.target_tid,
        input.pinned_cpu,
        primary,
    ) {
        core.block_switch();
        return None;
    }
    let raw_service = unsafe { slice_service(target) };
    let park = parked_wait_primary(target, input, primary, raw_service);
    if !park {
        if primary.stop_requested != 0 || raw_service != 0 || needs_owner_rendezvous(primary) {
            core.block_switch();
            return None;
        }
        if !pure_budget_can_continue(primary) || !unsafe { kernel_activity_clear(target) } {
            return None;
        }
    }
    // Both pure-budget and parked WAIT switches share the wall horizon. An
    // expired park closes the gate permanently before completion; pure-budget
    // expiry keeps its existing no-block result.
    if input
        .horizon
        .is_some_and(|horizon| Instant::now() >= horizon)
    {
        if park {
            core.block_switch();
        }
        return None;
    }
    if !park && unsafe { slice_enabled(target) } != 0 {
        let allowed = unsafe { slice_allowed_cpus(target) };
        if allowed != 0 && allowed & (1u64 << input.pinned_cpu) == 0 {
            return None;
        }
    }
    // Live hooks stay outside every Rust lock. Pending module work and a live
    // stop make the initial step ineligible; park rejection closes the gate
    // permanently while pure-budget keeps its existing result.
    if core.pending(lane) {
        if park {
            core.block_switch();
        }
        return None;
    }
    let expected_stop = if park { GUEST_ROUND_SERVICE_STOP } else { 0 };
    let live_stop = core.stop_requested(lane);
    if live_stop != expected_stop {
        // Carry exactly the observed SERVICE/URGENT bits so owner tracing does
        // not have to re-read a transient hook; the service bit stays set.
        primary.stop_requested |=
            live_stop & (GUEST_ROUND_SERVICE_STOP | GUEST_ROUND_URGENT_INGRESS);
        core.block_switch();
        return None;
    }
    let claimed = early_leases(input).claim_owned_filtered(
        input.lease_generation,
        input.pinned_cpu,
        || {
            if park {
                // Only the first valid park consumes OPEN -> BLOCKED inside
                // the existing owned primary predicate.
                core.consume_park_switch()
            } else {
                core.switch_open()
            }
        },
        |slot, binding| early_candidate_matches(input, input.pinned_cpu, slot, binding),
    );
    let Some(slot) = claimed else {
        if park {
            // A valid park leaves the gate blocked even when the owned primary
            // predicate was skipped (closed/stale leases, no active CPU mask,
            // staging or already-blocked gate) or no candidate route matched.
            core.block_switch();
        }
        return None;
    };
    debug_assert!(slot >= 0 && (slot as u32) < input.candidate_count);
    Some(run_early_lease(core, lane, input, slot as u32))
}

fn step_action(core: &Arc<BrowserPoolCore>, lane: u32, step: StepContext) -> StepAction {
    store_output(core, lane, LaneOutput::default());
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
                    core.block_switch();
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
    // Consume the initial primary's early input only once this step is about
    // to execute: a pre-execution pending/pump yield above retains it in the
    // lane cell for the validated resumed step, which never pumps a second time.
    let early = take_early_input(core, lane);

    let mut result = BrowserStepResult::default();
    let ok = core.execute_v2(lane, step.payload, &mut result);
    if !ok || result.accepted == 0 {
        return fail_step(core, lane, step);
    }
    let mut output = LaneOutput {
        primary: result,
        early: None,
    };
    if early.is_none()
        && (needs_owner_rendezvous(&output.primary) || output.primary.stop_requested != 0)
    {
        core.block_switch();
    }
    if let Some(input) = &early {
        // Both a direct initial step and a validated resumed initial primary
        // may attempt the switch (pure budget or a parked private WAIT);
        // try_early_switch makes the single payload/identity/eligibility
        // decision and closes the gate for every rendezvous/stop rejection,
        // including invalid payload, elapsed horizon, pending work or stop.
        output.early = try_early_switch(core, lane, step.payload, input, &mut output.primary);
    }
    store_output(core, lane, output);
    match core
        .pool
        .finish_step(lane as usize, step, StepOutcome::Complete)
    {
        Ok(PoolFinish::Completed) => StepAction::Continue,
        Ok(PoolFinish::Stopped) => {
            core.block_switch();
            StepAction::Exited
        }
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
    /// 0 when no owner round is active, `RESERVED_TICKET` while `begin` is
    /// validating/starting/draining, or the unique Rust submission ticket for
    /// the active round. Only the single scheduler owner mutates this.
    active_ticket: AtomicU64,
    /// Owner-only persisted round state. Workers only observe `BrowserPoolCore`
    /// and scalar payloads; no worker retains a reference into this slot. The
    /// owner validates `active_ticket` (or its own reservation) before
    /// borrowing this cell, and drops every borrow before waiting on the pool
    /// or invoking an external hook.
    round: UnsafeCell<Option<BrowserRound>>,
    /// Owner-only stop recorder. Accessed only while the single owner holds a
    /// reservation from `active_ticket`; the CAS rejects reentrant/concurrent
    /// API calls and workers never borrow this cell.
    stop_trace: UnsafeCell<StopTraceRecorder>,
}

// SAFETY: `BrowserPoolHandle` is used by the single scheduler owner. It may be
// moved into ORPHANED_HANDLES after an owner destroy failed to join a lane; at
// that point no owner or worker dereferences the round cell.
unsafe impl Send for BrowserPoolHandle {}

impl BrowserPoolHandle {
    /// # Safety
    /// The caller must be the single scheduler owner and must hold the active
    /// ticket reservation or a validated active ticket. No borrow may escape
    /// across a pool wait or external callback.
    unsafe fn round_cell(&self) -> *mut Option<BrowserRound> {
        self.round.get()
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
        switch_gate: AtomicU32::new(SWITCH_DISABLED),
        results: std::array::from_fn(|_| LaneResult {
            cell: UnsafeCell::new(LaneCell::default()),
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
        active_ticket: AtomicU64::new(0),
        round: UnsafeCell::new(None),
        stop_trace: UnsafeCell::new(StopTraceRecorder::new()),
    })) as *mut c_void
}

/// Destroy a Browser pool, joining every lane before releasing its buffers.
///
/// # Safety
/// `handle` must be null or a live pointer returned by `fk_browser_pool_create`
/// that has not been destroyed. The caller must be the single owner and must
/// not call any other API concurrently with destroy (single-owner lifetime is
/// required; concurrent access with destroy is forbidden). Reentrant destroy
/// from a hook is rejected while the active reservation is held. If a round is
/// active, the slice array, plan and every referenced host root must stay alive
/// until this function returns, because active completions are drained before
/// lanes are joined and the handle is freed.
#[no_mangle]
pub unsafe extern "C" fn fk_browser_pool_destroy(handle: *mut c_void) -> i32 {
    if handle.is_null() {
        return 0;
    }
    let owner = unsafe { &*handle.cast::<BrowserPoolHandle>() };
    let current = owner.active_ticket.load(Ordering::Acquire);
    if current == RESERVED_TICKET {
        return 0;
    }
    if owner
        .active_ticket
        .compare_exchange(
            current,
            RESERVED_TICKET,
            Ordering::AcqRel,
            Ordering::Acquire,
        )
        .is_err()
    {
        return 0;
    }
    let handle = unsafe { Box::from_raw(handle.cast::<BrowserPoolHandle>()) };
    let core = Arc::clone(&handle.core);
    // If the owner leaves an active round behind, close fresh admission and
    // drain every started tracked job to terminal before joining. C++ callers
    // normally advance/drain first; then `active_ticket` is already zero and
    // this is a no-op (no double drain).
    if current != 0 {
        let trace = unsafe { &mut *handle.stop_trace.get() };
        drain_reserved_round_for_destroy(&core, &handle, trace, current);
    }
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

fn trace_peer_mask(initial_active_mask: u64, lane: Option<u32>) -> u64 {
    match lane {
        Some(lane) => match 1u64.checked_shl(lane) {
            Some(bit) => initial_active_mask & !bit,
            None => initial_active_mask,
        },
        None => initial_active_mask,
    }
}

struct OwnerTrace<'a> {
    generation: u64,
    recorder: &'a mut StopTraceRecorder,
}

fn observe_trace(trace: &mut StopTraceRecorder, observation: StopTraceObservation) -> bool {
    if !trace.is_enabled() {
        return false;
    }
    trace.observe(observation, Instant::now())
}

fn observe_trace_failure(
    trace: &mut StopTraceRecorder,
    lane: Option<u32>,
    logical_tid: i32,
    peer_mask: u64,
    remaining_ticket_mask: u64,
    stop_bits: u32,
) -> bool {
    if !trace.is_enabled() {
        return false;
    }
    trace.observe_failure(
        lane,
        logical_tid,
        peer_mask,
        remaining_ticket_mask,
        stop_bits,
        Instant::now(),
    )
}

fn finish_trace(trace: &mut StopTraceRecorder, generation: u64, failed: bool) -> bool {
    if !trace.is_enabled() {
        return false;
    }
    trace.finish(generation, failed, Instant::now())
}

fn browser_result_cause(
    target: *mut u8,
    result: &BrowserStepResult,
) -> Option<(StopTraceCause, bool)> {
    let stop_bits = result.stop_requested;
    if result.exit == CPU_SLICE_EXIT_FAULT
        || result.deferred_faults != 0
        || result.service == 2
        || result.promoted != 0
    {
        return Some((StopTraceCause::FaultReplay, true));
    }
    if result.exit == CPU_SLICE_EXIT_WAIT {
        return Some((StopTraceCause::Wait, true));
    }
    if result.service == 3 {
        // service=3 covers both park (ticket != 0) and wake (ticket == 0 and
        // woken > 0). Read only this just-completed lane's own target kernel;
        // the caller checked tracing is enabled and validated the target.
        let ticket =
            unsafe { slice_kernel_u64(target, std::mem::offset_of!(BrowserKernel, ticket)) };
        let woken = unsafe { slice_kernel_i32(target, std::mem::offset_of!(BrowserKernel, woken)) };
        let cause = if ticket == 0 && woken > 0 {
            StopTraceCause::Service
        } else {
            StopTraceCause::Wait
        };
        return Some((cause, true));
    }
    if result.service == 1 || result.deferred_interrupts != 0 || result.interrupt_vector >= 0 {
        return Some((StopTraceCause::Service, true));
    }
    if result.exit == CPU_SLICE_EXIT_STOP {
        return Some((
            StopTraceCause::Urgent,
            stop_bits & GUEST_ROUND_URGENT_INGRESS == 0,
        ));
    }
    if result.exit == CPU_SLICE_EXIT_SERVICE {
        if stop_bits & GUEST_ROUND_URGENT_INGRESS != 0 {
            return Some((StopTraceCause::Urgent, false));
        }
        return Some((
            StopTraceCause::Service,
            stop_bits & GUEST_ROUND_SERVICE_STOP == 0,
        ));
    }
    if stop_bits & GUEST_ROUND_URGENT_INGRESS != 0 {
        return Some((StopTraceCause::Urgent, false));
    }
    if stop_bits & GUEST_ROUND_SERVICE_STOP != 0 {
        return Some((StopTraceCause::Service, false));
    }
    None
}

fn observe_browser_result(
    trace: &mut StopTraceRecorder,
    round: &BrowserRound,
    lane: usize,
    logical_tid: i32,
    target: *mut u8,
    result: &BrowserStepResult,
) -> bool {
    if !trace.is_enabled() {
        return false;
    }
    let Some((cause, attributed)) = browser_result_cause(target, result) else {
        return false;
    };
    let observed_lane = attributed.then_some(lane as u32);
    trace.observe(
        StopTraceObservation {
            cause,
            lane: observed_lane,
            logical_tid: if attributed { logical_tid } else { -1 },
            peer_mask: trace_peer_mask(round.initial_active_mask, observed_lane),
            remaining_ticket_mask: round.running as u64,
            stop_bits: result.stop_requested,
        },
        Instant::now(),
    )
}

fn observe_ambient_stop_bits(
    trace: &mut StopTraceRecorder,
    round: &BrowserRound,
    stop_bits: u32,
) -> bool {
    let cause = if stop_bits & GUEST_ROUND_URGENT_INGRESS != 0 {
        StopTraceCause::Urgent
    } else if stop_bits & GUEST_ROUND_SERVICE_STOP != 0 {
        StopTraceCause::Service
    } else {
        return false;
    };
    observe_trace(
        trace,
        StopTraceObservation {
            cause,
            lane: None,
            logical_tid: -1,
            peer_mask: round.initial_active_mask,
            remaining_ticket_mask: round.running as u64,
            stop_bits,
        },
    )
}

fn observe_mode2(trace: &mut StopTraceRecorder, round: &BrowserRound) -> bool {
    if round.running == 0 {
        return false;
    }
    observe_trace(
        trace,
        StopTraceObservation {
            cause: StopTraceCause::Mode2,
            lane: None,
            logical_tid: -1,
            peer_mask: round.initial_active_mask,
            remaining_ticket_mask: round.running as u64,
            stop_bits: 0,
        },
    )
}

fn fail_round_trace(
    trace: &mut StopTraceRecorder,
    round: &BrowserRound,
    lane: Option<u32>,
    logical_tid: i32,
    stop_bits: u32,
) -> bool {
    observe_trace_failure(
        trace,
        lane,
        logical_tid,
        trace_peer_mask(round.initial_active_mask, lane),
        round.running as u64,
        stop_bits,
    )
}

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

/// Claim-time candidate check using only immutable metadata snapshotted at
/// begin, plus owner-side running/claimed masks. No candidate or sibling
/// primary slice fields are read after admission.
fn candidate_valid_at(round: &BrowserRound, running_mask: u32, slot: i32, cpu: u32) -> bool {
    if cpu >= 64 || slot < 0 || slot as u32 >= round.candidate_count {
        return false;
    }
    let slot = slot as usize;
    if slot >= MAX_LANES as usize || round.candidate_claimed & (1u32 << slot) != 0 {
        return false;
    }
    let state = round.candidate_states[slot];
    let tid = round.candidate_tids[slot];
    if state.is_null() || tid <= 0 {
        return false;
    }
    let allowed = round.candidate_allowed[slot];
    if allowed != 0 && allowed & (1u64 << cpu) == 0 {
        return false;
    }
    for lane in 0..round.count as usize {
        let primary_state = round.primary_states[lane];
        if primary_state.is_null() {
            continue;
        }
        let primary_tid = round.primary_tids[lane];
        if primary_state == state || (primary_tid > 0 && primary_tid == tid) {
            return false;
        }
    }
    for (lane, job) in round.lanes.iter().enumerate() {
        if lane >= round.count as usize || running_mask & (1u32 << lane) == 0 {
            continue;
        }
        if job.target_state == state || (job.target_tid > 0 && job.target_tid == tid) {
            return false;
        }
    }
    for other in 0..round.candidate_count as usize {
        if other == slot {
            continue;
        }
        let other_state = round.candidate_states[other];
        if other_state.is_null() {
            continue;
        }
        if other_state == state || round.candidate_tids[other] == tid {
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

struct BrowserRound {
    count: u32,
    /// Active lane mask fixed at begin; sparse holes stay zero.
    initial_active_mask: u64,
    /// True only for a full hosted pool submission: at least two pool lanes,
    /// count equals the configured pool lane count, and every primary lane is
    /// active with no holes.
    full_active: bool,
    plan: *mut BrowserLeasePlan,
    fresh_cap: u32,
    cand_base: *mut u8,
    candidate_count: u32,
    primary_states: [*mut c_void; MAX_LANES as usize],
    primary_tids: [i32; MAX_LANES as usize],
    candidate_states: [*mut c_void; MAX_LANES as usize],
    candidate_tids: [i32; MAX_LANES as usize],
    candidate_allowed: [u64; MAX_LANES as usize],
    candidate_claimed: u32,
    horizon: Option<Instant>,
    lanes: LaneJobs,
    running: u32,
    failed: bool,
    stop_new: bool,
    fresh_jobs: u32,
    /// Set once any completion retires its lane without a fresh tracked job
    /// (renewal or bounded continuation). No further mode-3 renewal is allowed
    /// for this submission after that point.
    renewal_closed: bool,
}

fn within_horizon(round: &BrowserRound) -> bool {
    match round.horizon {
        Some(deadline) => Instant::now() < deadline,
        None => true,
    }
}

fn drain_started_tickets(core: &Arc<BrowserPoolCore>, mut running: u32) -> u32 {
    while running != 0 {
        let completion = core.pool.take_any().or_else(|| core.pool.wait_any());
        let Some(completion) = completion else {
            return 0;
        };
        let lane = completion.lane();
        if lane < MAX_LANES && running & (1u32 << lane) != 0 {
            running &= !(1u32 << lane);
        }
    }
    running
}

unsafe fn slice_futex_grant(target: *mut u8) -> (u64, u64, u64) {
    unsafe {
        (
            slice_kernel_u64(target, std::mem::offset_of!(BrowserKernel, futex_table)),
            slice_kernel_u64(target, std::mem::offset_of!(BrowserKernel, owner)),
            slice_kernel_u64(target, std::mem::offset_of!(BrowserKernel, user_limit)),
        )
    }
}

unsafe fn slice_other_grants_clear(target: *mut u8) -> bool {
    unsafe {
        slice_kernel_u64(target, std::mem::offset_of!(BrowserKernel, writable_page)) == 0
            && slice_kernel_u64(target, std::mem::offset_of!(BrowserKernel, fd_table)) == 0
            && slice_kernel_u64(target, std::mem::offset_of!(BrowserKernel, nofile)) == 0
            && slice_kernel_u64(target, std::mem::offset_of!(BrowserKernel, profile_counts)) == 0
    }
}

/// Validate and start one owner submission, persisting its state in the
/// returned [`BrowserRound`]. If submission fails after starting one or more
/// tracked jobs, stop admission and drain every started ticket before returning
/// `None`.
unsafe fn begin_round(
    core: &Arc<BrowserPoolCore>,
    active_mask: u32,
    count: u32,
    payload: usize,
    plan: *mut BrowserLeasePlan,
    dispatch_generation: u64,
    trace: OwnerTrace<'_>,
) -> Option<BrowserRound> {
    let OwnerTrace {
        generation,
        recorder: trace,
    } = trace;
    if payload == 0 {
        return None;
    }
    if count == 0 || count > core.lanes as u32 || count > MAX_LANES {
        return None;
    }
    if active_mask & !((1u32 << count) - 1) != 0 || dispatch_generation == 0 {
        return None;
    }
    if !plan.is_null() && !unsafe { validate_plan_shape(plan, core.lanes as u32, count) } {
        return None;
    }
    if core.pool.state() != PoolState::Running {
        return None;
    }
    let start = Instant::now();
    let slices_base = payload as *mut u8;
    let candidate_count = if plan.is_null() {
        0usize
    } else {
        unsafe { plan_candidate_count(plan) as usize }
    };
    let cand_base = if plan.is_null() {
        ptr::null_mut()
    } else {
        unsafe { plan_candidates(plan) as *mut u8 }
    };
    let fresh_cap = count
        .saturating_mul(MAX_TARGET_CONTINUATIONS)
        .saturating_add(
            (candidate_count as u32).saturating_mul(MAX_TARGET_CONTINUATIONS.saturating_add(1)),
        )
        .min(MAX_FRESH_JOBS);
    clear_early_inputs(core);
    let mut lanes = [LaneJob::EMPTY; MAX_LANES as usize];
    let mut max_us = 0u32;
    let mut primary_states: [*mut c_void; MAX_LANES as usize] =
        [ptr::null_mut(); MAX_LANES as usize];
    let mut primary_tids = [0i32; MAX_LANES as usize];
    // Validate every active primary, duplicate identity and pin/mask before
    // mutating any output buffer or submitting the first tracked job. With a
    // lease plan, also snapshot every primary record (including inactive sparse
    // slots) once while the pool is quiescent; the old claim-time collision
    // check read all `count` primary identities.
    for lane in 0..count as usize {
        let active = active_mask & (1u32 << lane) != 0;
        if !active && plan.is_null() {
            continue;
        }
        let target = unsafe { primary_slice(slices_base, lane) };
        let state = unsafe { slice_state(target) };
        let tid = unsafe { slice_tid(target) };
        primary_states[lane] = state;
        primary_tids[lane] = tid;
        if !active {
            continue;
        }
        if state.is_null() {
            return None;
        }
        if tid < 0 {
            return None;
        }
        for (earlier, job) in lanes.iter().enumerate().take(lane) {
            if active_mask & (1u32 << earlier) == 0 {
                continue;
            }
            if job.target_state == state || (tid > 0 && job.target_tid == tid) {
                return None;
            }
        }
        let round_us = unsafe { slice_u32(target, SLICE_ROUND_MAX_US) };
        max_us = max_us.max(round_us);
        let enabled = unsafe { slice_enabled(target) };
        if enabled == 0 && unsafe { slice_futex_grant(target) } != (0, 0, 0) {
            return None;
        }
        let pinned = if enabled != 0 {
            unsafe { slice_kernel_cpu(target) }
        } else {
            lane as u32
        };
        if pinned >= 64 {
            return None;
        }
        if enabled != 0 {
            let allowed = unsafe { slice_allowed_cpus(target) };
            if allowed != 0 && allowed & (1u64 << pinned) == 0 {
                return None;
            }
        }
        lanes[lane].target_ptr = target;
        lanes[lane].target_state = state;
        lanes[lane].target_tid = tid;
        lanes[lane].is_primary_target = true;
        lanes[lane].lease_slot = 0;
        lanes[lane].continuation_count = 0;
        lanes[lane].allow_leases = false;
        lanes[lane].job_pinned_cpu = pinned;
        lanes[lane].available_cpu = pinned;
    }
    if !plan.is_null() && candidate_count > MAX_LANES as usize {
        return None;
    }
    // Anonymous and no-plan submissions stay entirely out of the early path.
    // Candidate futex grants also require this exact owned-open generation; the
    // single lookup here is reused by the early-switch admission below.
    let owned_early = if plan.is_null() {
        None
    } else {
        let leases_ptr = unsafe { plan_leases(plan) };
        let generation = unsafe { plan_generation(plan) };
        if generation != 0
            && !leases_ptr.is_null()
            && unsafe { &*(leases_ptr as *const Leases) }.owned_open(generation)
        {
            Some((leases_ptr as *const Leases, generation))
        } else {
            None
        }
    };
    let mut candidate_states: [*mut c_void; MAX_LANES as usize] =
        [ptr::null_mut(); MAX_LANES as usize];
    let mut candidate_tids = [0i32; MAX_LANES as usize];
    let mut candidate_allowed = [0u64; MAX_LANES as usize];
    if !plan.is_null() {
        // Overlapping begins are rejected before entering begin_round and prior
        // rounds drain on terminal; candidate slots are quiescent here. Read
        // candidate metadata once before admission and use only these immutable
        // snapshots/owner masks after jobs start.
        for slot in 0..candidate_count {
            let target = unsafe { candidate_slice(cand_base, slot) };
            let state = unsafe { slice_state(target) };
            if state.is_null() {
                return None;
            }
            let tid = unsafe { slice_tid(target) };
            if tid <= 0 {
                return None;
            }
            if unsafe { slice_enabled(target) } != 0
                || unsafe { slice_service(target) } != 0
                || unsafe { slice_u32(target, SLICE_EXECUTED_LANE) } != 0
                || unsafe { slice_u32(target, SLICE_EXECUTED_WORK) } != 0
            {
                return None;
            }
            if !unsafe { slice_other_grants_clear(target) } {
                return None;
            }
            let (futex_table, owner, user_limit) = unsafe { slice_futex_grant(target) };
            if (futex_table != 0 || owner != 0 || user_limit != 0)
                && (futex_table == 0
                    || owner == 0
                    || user_limit == 0
                    || futex_table > u64::from(u32::MAX)
                    || owned_early.is_none()
                    || active_mask == 0
                    || !unsafe { kernel_activity_clear(target) })
            {
                return None;
            }
            if futex_table != 0 || owner != 0 || user_limit != 0 {
                for lane in 0..count as usize {
                    if active_mask & (1u32 << lane) == 0 {
                        continue;
                    }
                    let primary = unsafe { primary_slice(slices_base, lane) };
                    if unsafe { slice_enabled(primary) } != 1
                        || unsafe { slice_futex_grant(primary) } != (futex_table, owner, user_limit)
                    {
                        return None;
                    }
                }
            }
            for lane in 0..count as usize {
                let primary_state = primary_states[lane];
                if primary_state.is_null() {
                    continue;
                }
                let primary_tid = primary_tids[lane];
                if primary_state == state || (primary_tid > 0 && primary_tid == tid) {
                    return None;
                }
            }
            for prior in 0..slot {
                let other_state = candidate_states[prior];
                if other_state.is_null() {
                    continue;
                }
                if other_state == state || candidate_tids[prior] == tid {
                    return None;
                }
            }
            candidate_states[slot] = state;
            candidate_tids[slot] = tid;
            candidate_allowed[slot] = unsafe { slice_allowed_cpus(target) };
        }
    }
    let horizon = if max_us == 0 {
        None
    } else {
        let micros = (max_us as u64).saturating_mul(2).min(MAX_HORIZON_US);
        start.checked_add(Duration::from_micros(micros))
    };
    if !plan.is_null() {
        for lane in 0..MAX_LANES as usize {
            unsafe {
                plan_first_work(plan, lane).write(0);
                plan_next_work(plan, lane).write(0);
            }
        }
        for slot in 0..candidate_count.min(MAX_LANES as usize) {
            let target = unsafe { candidate_slice(cand_base, slot) };
            unsafe {
                write_slice_u32(target, SLICE_EXECUTED_LANE, 0);
                write_slice_u32(target, SLICE_EXECUTED_WORK, 0);
            }
        }
    }
    for (lane, job) in lanes.iter().enumerate().take(count as usize) {
        if active_mask & (1u32 << lane) == 0 {
            continue;
        }
        let target = job.target_ptr;
        unsafe {
            write_slice_u32(target, SLICE_EXECUTED_LANE, 0);
            write_slice_u32(target, SLICE_EXECUTED_WORK, 0);
        }
    }
    let all_lanes = (1u32 << count) - 1;
    let full_active = core.lanes >= 2 && count == core.lanes as u32 && active_mask == all_lanes;
    core.reset_switch(owned_early.is_some());
    let mut round = BrowserRound {
        count,
        initial_active_mask: active_mask as u64,
        full_active,
        plan,
        fresh_cap,
        cand_base,
        candidate_count: candidate_count as u32,
        primary_states,
        primary_tids,
        candidate_states,
        candidate_tids,
        candidate_allowed,
        candidate_claimed: 0,
        horizon,
        lanes,
        running: 0,
        failed: false,
        stop_new: false,
        fresh_jobs: 0,
        renewal_closed: false,
    };
    if let Some((leases, lease_generation)) = owned_early {
        let leases = leases as usize;
        let candidate_states: [u64; MAX_LANES as usize] =
            std::array::from_fn(|slot| round.candidate_states[slot] as usize as u64);
        for lane in 0..count as usize {
            if active_mask & (1u32 << lane) == 0 {
                continue;
            }
            let job = round.lanes[lane];
            prep_early_input(
                core,
                lane as u32,
                EarlySwitchInput {
                    leases,
                    lease_generation,
                    target_ptr: job.target_ptr as usize,
                    target_state: job.target_state as usize as u64,
                    target_tid: job.target_tid,
                    pinned_cpu: job.job_pinned_cpu,
                    candidate_states,
                    candidate_tids: round.candidate_tids,
                    candidate_allowed: round.candidate_allowed,
                    candidate_count: round.candidate_count,
                    horizon: round.horizon,
                },
            );
        }
    }
    trace.begin(generation, active_mask as u64);
    let mut failed_start_lane = None;
    for lane in 0..count as usize {
        if active_mask & (1u32 << lane) == 0 {
            continue;
        }
        let pinned = round.lanes[lane].job_pinned_cpu;
        let payload = encode_primary(lane, pinned);
        if !start_tracked_job(
            core,
            &mut round.lanes,
            &mut round.running,
            lane,
            payload,
            true,
        ) {
            failed_start_lane = Some(lane as u32);
            round.failed = true;
            break;
        }
    }
    if round.failed {
        core.block_switch();
        if let Some(lane) = failed_start_lane {
            let tid =
                if (lane as usize) < MAX_LANES as usize && (lane as usize) < round.count as usize {
                    round.lanes[lane as usize].target_tid
                } else {
                    -1
                };
            fail_round_trace(trace, &round, Some(lane), tid, 0);
        }
        if round.running != 0 {
            core.pool.stop();
            let _ = drain_started_tickets(core, round.running);
        }
        clear_early_inputs(core);
        finish_trace(trace, generation, true);
        return None;
    }
    if owned_early.is_some() {
        let _ = core.publish_switch();
    }
    Some(round)
}

fn apply_result_accounting(
    round: &mut BrowserRound,
    lane: usize,
    target: *mut u8,
    result: &BrowserStepResult,
) {
    let previous_work = unsafe { slice_u32(target, SLICE_EXECUTED_WORK) };
    unsafe {
        write_slice_u32(target, SLICE_EXECUTED_LANE, lane as u32 + 1);
        write_slice_u32(
            target,
            SLICE_EXECUTED_WORK,
            accumulate_work(previous_work, result.consumed_work),
        );
    }
    if !round.plan.is_null() {
        unsafe {
            let field = if round.lanes[lane].is_primary_target {
                plan_first_work(round.plan, lane)
            } else {
                plan_next_work(round.plan, lane)
            };
            let previous = field.read();
            field.write(accumulate_work(previous, result.consumed_work));
        }
    }
}

fn record_lane_lease(round: &mut BrowserRound, lane: usize, slot: usize, cpu: u32) -> bool {
    if slot >= MAX_LANES as usize
        || slot >= round.candidate_count as usize
        || round.plan.is_null()
        || round.candidate_claimed & (1u32 << slot) != 0
    {
        return false;
    }
    let target = unsafe { candidate_slice(round.cand_base, slot) };
    let state = round.candidate_states[slot];
    let tid = round.candidate_tids[slot];
    round.candidate_claimed |= 1u32 << slot;
    let job = &mut round.lanes[lane];
    job.target_ptr = target;
    job.target_state = state;
    job.target_tid = tid;
    job.is_primary_target = false;
    job.lease_slot = slot as u32;
    job.job_pinned_cpu = cpu;
    job.continuation_count = 0;
    unsafe {
        plan_slot(round.plan, lane).write(slot as i32);
    }
    true
}

fn fail_round(
    core: &Arc<BrowserPoolCore>,
    round: &mut BrowserRound,
    trace: &mut StopTraceRecorder,
    lane: Option<u32>,
    tid: i32,
    stop_bits: u32,
) {
    fail_round_trace(trace, round, lane, tid, stop_bits);
    round.failed = true;
    round.stop_new = true;
    core.block_switch();
    if core.pool.state() == PoolState::Running {
        core.pool.stop();
    }
}

fn settle_lane_result(
    core: &Arc<BrowserPoolCore>,
    round: &mut BrowserRound,
    trace: &mut StopTraceRecorder,
    lane: usize,
    result: &BrowserStepResult,
) -> bool {
    let job = round.lanes[lane];
    apply_result_accounting(round, lane, job.target_ptr, result);
    if !browser_result_valid(
        job.target_ptr,
        job.target_state as usize,
        job.target_tid,
        job.job_pinned_cpu,
        result,
    ) {
        fail_round(
            core,
            round,
            trace,
            Some(lane as u32),
            job.target_tid,
            result.stop_requested,
        );
        return false;
    }
    observe_browser_result(trace, round, lane, job.target_tid, job.target_ptr, result);
    if needs_owner_rendezvous(result) {
        round.stop_new = true;
        core.block_switch();
    }
    true
}

/// Process one tracked completion for the actively owned round. The caller
/// removed `round` from the owner slot and holds the RESERVED ticket, so hooks
/// may re-enter the public API and observe invalid/busy without aliasing it.
fn process_completion(
    core: &Arc<BrowserPoolCore>,
    round: &mut BrowserRound,
    completion: TrackedCompletion,
    allow_renewal: bool,
    trace: &mut StopTraceRecorder,
) {
    let lane = completion.lane() as usize;
    if lane >= MAX_LANES as usize
        || lane >= round.count as usize
        || round.running & (1u32 << lane) == 0
    {
        let fail_lane = (lane < MAX_LANES as usize).then_some(lane as u32);
        let tid = fail_lane
            .filter(|_| lane < round.count as usize)
            .map_or(-1, |_| round.lanes[lane].target_tid);
        fail_round(core, round, trace, fail_lane, tid, 0);
        return;
    }
    let all_lanes_mask = (1u32 << round.count) - 1;
    let renewal_window = allow_renewal
        && round.full_active
        && round.plan.is_null()
        && !round.renewal_closed
        && !round.failed
        && !round.stop_new
        && round.running == all_lanes_mask
        && core.pool.state() == PoolState::Running;
    let expected_generation = round.lanes[lane].submission_generation;
    let expected_payload = round.lanes[lane].payload;
    let envelope_valid = completion.pool_generation() == core.generation
        && completion.submission_generation() == expected_generation
        && completion.payload() == expected_payload;
    let phase = completion.phase();
    round.running &= !(1u32 << lane);
    let prior_renewal_closed = round.renewal_closed;
    // Any completion retires its lane unless it successfully starts a fresh
    // tracked job below; success restores the previous open/closed state.
    round.renewal_closed = true;
    let was_initial = round.lanes[lane].initial;
    if round.failed {
        return;
    }
    if !envelope_valid || phase != CompletionPhase::Completed {
        let tid = round.lanes[lane].target_tid;
        fail_round(core, round, trace, Some(lane as u32), tid, 0);
        return;
    }
    let LaneOutput { primary, early } = load_output(core, lane);
    if !settle_lane_result(core, round, trace, lane, &primary) {
        return;
    }
    if was_initial {
        round.lanes[lane].available_cpu = primary.pinned_cpu;
        round.lanes[lane].allow_leases = primary_can_followup(&primary);
    }
    if early.is_some() && !was_initial {
        fail_round(
            core,
            round,
            trace,
            Some(lane as u32),
            round.lanes[lane].target_tid,
            primary.stop_requested,
        );
        return;
    }
    let mut result = primary;
    let mut target = round.lanes[lane].target_ptr;
    if let Some(early) = early {
        let slot = early.slot as usize;
        debug_assert!(slot < round.candidate_count as usize && slot < MAX_LANES as usize);
        if !record_lane_lease(round, lane, slot, primary.pinned_cpu) {
            fail_round(
                core,
                round,
                trace,
                Some(lane as u32),
                round.lanes[lane].target_tid,
                primary.stop_requested,
            );
            return;
        }
        round.fresh_jobs = round.fresh_jobs.saturating_add(1);
        if !settle_lane_result(core, round, trace, lane, &early.result) {
            return;
        }
        result = early.result;
        target = round.lanes[lane].target_ptr;
    }
    if core.switch_blocked() {
        round.stop_new = true;
    }
    let mode3_live_stop = if allow_renewal {
        core.stop_requested(lane as u32)
    } else {
        0
    };
    if allow_renewal {
        // Live stop is respected even when the ordinary 2ms horizon has
        // already elapsed.
        if mode3_live_stop & (GUEST_ROUND_SERVICE_STOP | GUEST_ROUND_URGENT_INGRESS) != 0 {
            observe_ambient_stop_bits(trace, round, mode3_live_stop);
            round.stop_new = true;
            core.block_switch();
            return;
        }
        if renewal_window
            && !round.failed
            && !round.stop_new
            && round.lanes[lane].is_primary_target
            && pure_budget_can_continue(&result)
            && result.stop_requested == 0
            && unsafe { slice_u32(target, SLICE_CONTINUATION_LIMIT) } > 0
            && unsafe { kernel_activity_clear(target) }
        {
            // One fresh tracked resubmission of the same primary target on
            // the same lane, beyond the ordinary per-lane slice/continuation
            // caps and wall horizon. Account it against the ordinary budgets
            // so later mode-1/mode-0 calls never gain extra continuation.
            round.lanes[lane].continuation_count =
                round.lanes[lane].continuation_count.saturating_add(1);
            round.fresh_jobs = round.fresh_jobs.saturating_add(1);
            let payload = encode_primary(lane, round.lanes[lane].job_pinned_cpu);
            if start_tracked_job(
                core,
                &mut round.lanes,
                &mut round.running,
                lane,
                payload,
                false,
            ) {
                round.renewal_closed = prior_renewal_closed;
            } else {
                let tid = round.lanes[lane].target_tid;
                fail_round(core, round, trace, Some(lane as u32), tid, 0);
            }
            return;
        }
    }
    if round.failed
        || round.stop_new
        || round.fresh_jobs >= round.fresh_cap
        || !within_horizon(round)
    {
        return;
    }
    let live_stop = if allow_renewal {
        mode3_live_stop
    } else {
        core.stop_requested(lane as u32)
    };
    if live_stop & (GUEST_ROUND_SERVICE_STOP | GUEST_ROUND_URGENT_INGRESS) != 0 {
        observe_ambient_stop_bits(trace, round, live_stop);
        round.stop_new = true;
        core.block_switch();
        return;
    }
    let mut scheduled = false;
    if !round.plan.is_null() && round.lanes[lane].allow_leases && primary_can_followup(&result) {
        let cpu = round.lanes[lane].available_cpu;
        if cpu < 64 {
            let leases_ptr = unsafe { plan_leases(round.plan) };
            let generation = unsafe { plan_generation(round.plan) };
            let leases = unsafe { &*(leases_ptr as *const Leases) };
            let running_snapshot = round.running;
            let round_ref: &BrowserRound = round;
            // Selection runs this pure snapshot predicate before the final
            // lock-free owned-pin eligibility check under the Leases mutex.
            let claimed = leases.claim_filtered(generation, cpu, |slot, binding| {
                if binding.is_some() && core.switch_blocked() {
                    return false;
                }
                if !candidate_valid_at(round_ref, running_snapshot, slot, cpu) {
                    return false;
                }
                let Some(binding) = binding else {
                    return true;
                };
                let slot = slot as usize;
                round_ref.candidate_tids[slot] == binding.tid
                    && round_ref.candidate_states[slot] as usize as u64 == binding.state
            });
            if let Some(slot) = claimed {
                if slot < 0 || !record_lane_lease(round, lane, slot as usize, cpu) {
                    let tid = round.lanes[lane].target_tid;
                    fail_round(core, round, trace, Some(lane as u32), tid, 0);
                    return;
                }
                let slot = slot as usize;
                let payload = encode_lease(slot, cpu);
                if start_tracked_job(
                    core,
                    &mut round.lanes,
                    &mut round.running,
                    lane,
                    payload,
                    false,
                ) {
                    round.fresh_jobs = round.fresh_jobs.saturating_add(1);
                    round.renewal_closed = prior_renewal_closed;
                    scheduled = true;
                } else {
                    let tid = round.lanes[lane].target_tid;
                    fail_round(core, round, trace, Some(lane as u32), tid, 0);
                }
            }
        }
    }
    if round.failed || round.stop_new || scheduled {
        return;
    }
    if pure_budget_can_continue(&result) {
        let limit =
            unsafe { slice_u32(target, SLICE_CONTINUATION_LIMIT) }.min(MAX_TARGET_CONTINUATIONS);
        if round.lanes[lane].continuation_count < limit
            && !unsafe {
                continuation_aliases_running(
                    &round.lanes,
                    round.running,
                    lane,
                    round.lanes[lane].target_state,
                    round.lanes[lane].target_tid,
                )
            }
        {
            round.lanes[lane].continuation_count += 1;
            let payload = if round.lanes[lane].is_primary_target {
                encode_primary(lane, round.lanes[lane].job_pinned_cpu)
            } else {
                encode_lease(
                    round.lanes[lane].lease_slot as usize,
                    round.lanes[lane].job_pinned_cpu,
                )
            };
            if !start_tracked_job(
                core,
                &mut round.lanes,
                &mut round.running,
                lane,
                payload,
                false,
            ) {
                let tid = round.lanes[lane].target_tid;
                fail_round(core, round, trace, Some(lane as u32), tid, 0);
            } else {
                round.fresh_jobs = round.fresh_jobs.saturating_add(1);
                round.renewal_closed = prior_renewal_closed;
            }
        }
    }
}

fn drained_status(core: &Arc<BrowserPoolCore>, round: &BrowserRound) -> i32 {
    if round.failed || core.pool.state() != PoolState::Running {
        0
    } else {
        1
    }
}

fn pending_or_drained(core: &Arc<BrowserPoolCore>, round: &BrowserRound) -> i32 {
    if round.running != 0 {
        3
    } else {
        drained_status(core, round)
    }
}

/// Wait for one tracked completion and process it.
///
/// `Pool::wait_any` returns `None` only after the pool is closed (its state is
/// neither Starting, Running nor Quiescing) and its tracked completion book has
/// no active or ready entries: no started ticket can ever publish another
/// completion. Reaching that closed-and-drained state with stale `running` bits
/// is treated as failure with all started tickets gone rather than waiting again
/// forever on a failed/closed pool.
fn wait_and_process_one(
    core: &Arc<BrowserPoolCore>,
    round: &mut BrowserRound,
    allow_renewal: bool,
    trace: &mut StopTraceRecorder,
) -> bool {
    let Some(completion) = core.pool.wait_any() else {
        let remaining = round.running as u64;
        round.failed = true;
        round.stop_new = true;
        core.block_switch();
        round.running = 0;
        observe_trace_failure(trace, None, -1, round.initial_active_mask, remaining, 0);
        return false;
    };
    process_completion(core, round, completion, allow_renewal, trace);
    true
}

/// Stop admitting fresh jobs and drain every started tracked job to terminal.
/// Shared by advance mode 2 and destroy's active-round drain.
fn drain_round(
    core: &Arc<BrowserPoolCore>,
    round: &mut BrowserRound,
    trace: &mut StopTraceRecorder,
) -> i32 {
    round.stop_new = true;
    core.block_switch();
    while round.running != 0 {
        if !wait_and_process_one(core, round, false, trace) {
            break;
        }
    }
    drained_status(core, round)
}

fn advance_owned_round(
    core: &Arc<BrowserPoolCore>,
    round: &mut BrowserRound,
    mode: u32,
    trace: &mut StopTraceRecorder,
) -> i32 {
    if round.running == 0 {
        return drained_status(core, round);
    }
    match mode {
        0 => {
            let Some(completion) = core.pool.take_any() else {
                return 2;
            };
            process_completion(core, round, completion, false, trace);
            pending_or_drained(core, round)
        }
        1 => {
            if !wait_and_process_one(core, round, false, trace) {
                return 0;
            }
            pending_or_drained(core, round)
        }
        2 => {
            observe_mode2(trace, round);
            drain_round(core, round, trace)
        }
        3 => {
            if !wait_and_process_one(core, round, true, trace) {
                return 0;
            }
            pending_or_drained(core, round)
        }
        _ => -1,
    }
}

/// Begin one owner submission. Returns a new unique nonzero Rust ticket (never
/// recycled across pools) or 0 if validation/startup failed after draining any
/// started jobs. Overlapping begins are rejected before touching inputs or the
/// active slot.
///
/// # Safety
/// `handle` must be a live pointer returned by `fk_browser_pool_create`. When
/// `payload` is nonzero it must point to `count` contiguous 264-byte
/// `BrowserSmpSlice` records, each active lane carrying stable state/kernel
/// metadata, and every host root referenced by those slices must stay alive
/// until this round returns 0/1 from advance or `fk_browser_pool_destroy` drains
/// it. `plan`, when non-null, and its candidate slice array and borrowed
/// lease/futex tables must likewise remain valid for the round lifetime. A
/// candidate futex grant names a live table borrowed until that same terminal
/// point; begin validates only its opaque pointer-range word and never
/// dereferences it. The caller must be the single owner and must not overlap
/// begins or run concurrent access with destroy.
#[no_mangle]
pub unsafe extern "C" fn fk_browser_pool_begin(
    handle: *mut c_void,
    active_mask: u32,
    count: u32,
    payload: usize,
    plan: *mut BrowserLeasePlan,
    dispatch_generation: u64,
) -> u64 {
    if handle.is_null() {
        return 0;
    }
    let handle = unsafe { &*handle.cast::<BrowserPoolHandle>() };
    if handle.active_ticket.load(Ordering::Acquire) != 0 {
        return 0;
    }
    if handle
        .active_ticket
        .compare_exchange(0, RESERVED_TICKET, Ordering::AcqRel, Ordering::Acquire)
        .is_err()
    {
        return 0;
    }
    let Some(ticket) = next_submission_id() else {
        handle.active_ticket.store(0, Ordering::Release);
        return 0;
    };
    let trace = unsafe { &mut *handle.stop_trace.get() };
    let round = unsafe {
        begin_round(
            &handle.core,
            active_mask,
            count,
            payload,
            plan,
            dispatch_generation,
            OwnerTrace {
                generation: ticket,
                recorder: trace,
            },
        )
    };
    match round {
        Some(round) => {
            unsafe {
                *handle.round_cell() = Some(round);
            }
            handle.active_ticket.store(ticket, Ordering::Release);
            ticket
        }
        None => {
            handle.active_ticket.store(0, Ordering::Release);
            0
        }
    }
}

/// Advance one active owner submission.
///
/// Modes: 0 nonblocking try one completion; 1 wait for one completion; 2 stop
/// admitting fresh jobs and drain all started jobs to terminal; 3
/// WaitRenewOne, like mode 1, consumes at most one tracked completion via a
/// level wait and, only for an eligible full hosted pure-budget AArch64 round,
/// allows one fresh tracked resubmission of the same primary target on the same
/// lane beyond the ordinary per-lane work/slice caps and wall horizon. Once any
/// lane retires without renewing, no later mode-3 call renews this submission.
/// Mode 3 ineligible behaves like mode 1 using the prior bounded policy; it
/// never grants later calls extra continuation budget. Returns -1 for
/// invalid/busy/stale calls without touching state, 0 failure fully drained,
/// 1 success fully drained, 2 pending with no progress, 3 pending after
/// processing one completion (possibly resubmitted). Modes 4 and above are
/// invalid.
///
/// # Safety
/// `handle` must be a live pointer returned by `fk_browser_pool_create` and
/// `ticket` must be the active ticket returned by `fk_browser_pool_begin`. All
/// round inputs (the slice array, plan/candidate array, lease tables and host
/// roots) must remain valid until advance returns a terminal 0/1 or destroy
/// drains the active round. Calls must be serialized by the single owner; a
/// reentrant advance/destroy from an owner callback is rejected via the active
/// reservation without touching the round slot.
#[no_mangle]
pub unsafe extern "C" fn fk_browser_pool_advance(
    handle: *mut c_void,
    ticket: u64,
    mode: u32,
) -> i32 {
    if handle.is_null() || ticket == 0 || ticket == RESERVED_TICKET || mode > 3 {
        return -1;
    }
    let handle = unsafe { &*handle.cast::<BrowserPoolHandle>() };
    if handle
        .active_ticket
        .compare_exchange(ticket, RESERVED_TICKET, Ordering::AcqRel, Ordering::Acquire)
        .is_err()
    {
        return -1;
    }
    let trace = unsafe { &mut *handle.stop_trace.get() };
    let cell = unsafe { handle.round_cell() };
    let Some(mut round) = (unsafe { (*cell).take() }) else {
        handle.active_ticket.store(ticket, Ordering::Release);
        return -1;
    };
    let status = advance_owned_round(&handle.core, &mut round, mode, trace);
    if status == 2 || status == 3 {
        unsafe {
            *cell = Some(round);
        }
        handle.active_ticket.store(ticket, Ordering::Release);
    } else {
        handle.core.block_switch();
        clear_early_inputs(&handle.core);
        finish_trace(trace, ticket, status != 1);
        handle.active_ticket.store(0, Ordering::Release);
    }
    status
}

fn drain_reserved_round_for_destroy(
    core: &Arc<BrowserPoolCore>,
    handle: &BrowserPoolHandle,
    trace: &mut StopTraceRecorder,
    generation: u64,
) {
    let cell = unsafe { handle.round_cell() };
    let Some(mut round) = (unsafe { (*cell).take() }) else {
        return;
    };
    let status = drain_round(core, &mut round, trace);
    core.block_switch();
    clear_early_inputs(core);
    finish_trace(trace, generation, status != 1);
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

/// Enable or disable per-pool stop accounting. Accepted only while idle and
/// non-reentrant; returns 1 accepted, 0 rejected without mutation.
///
/// # Safety
/// `handle` must be null or a live pointer returned by `fk_browser_pool_create`
/// that has not been destroyed. The caller must be the single scheduler owner
/// and must not race destroy or any other owner API on this handle; reentrant
/// or concurrent calls are rejected through the owner reservation.
#[no_mangle]
pub unsafe extern "C" fn fk_browser_pool_set_stop_trace_v1(
    handle: *mut c_void,
    enabled: u32,
) -> i32 {
    if handle.is_null() || enabled > 1 {
        return 0;
    }
    let owner = unsafe { &*handle.cast::<BrowserPoolHandle>() };
    if owner.active_ticket.load(Ordering::Acquire) != 0 {
        return 0;
    }
    if owner
        .active_ticket
        .compare_exchange(0, RESERVED_TICKET, Ordering::AcqRel, Ordering::Acquire)
        .is_err()
    {
        return 0;
    }
    let accepted = {
        let recorder = unsafe { &mut *owner.stop_trace.get() };
        recorder.set_enabled(enabled != 0)
    };
    owner.active_ticket.store(0, Ordering::Release);
    i32::from(accepted)
}

/// Copy a fixed 80-byte stop trace snapshot for a valid active partial or
/// retained terminal generation. Returns 1 written, 0 rejected without
/// mutating `out`; the owner reservation rejects reentrant/concurrent calls.
///
/// # Safety
/// `handle` must be null or a live pointer returned by `fk_browser_pool_create`
/// that has not been destroyed. The caller must be the single scheduler owner
/// and must not race destroy or any other owner API on this handle. `out` must
/// be null or, when `size == STOP_TRACE_SIZE`, point to `size` writable bytes
/// aligned to `std::mem::align_of::<StopTraceV1>()` that are disjoint from the
/// pool handle, its recorder state, and any concurrently borrowed memory; any
/// non-null `out` passed must remain writable for the duration of the call.
/// Misaligned, null, wrong-size, disabled, stale or busy calls are rejected
/// without writing and leave `out` untouched.
#[no_mangle]
pub unsafe extern "C" fn fk_browser_pool_stop_trace_v1(
    handle: *mut c_void,
    ticket: u64,
    out: *mut c_void,
    size: u32,
) -> i32 {
    if handle.is_null()
        || out.is_null()
        || size as usize != STOP_TRACE_SIZE
        || !(out as usize).is_multiple_of(std::mem::align_of::<StopTraceV1>())
        || ticket == 0
    {
        return 0;
    }
    let owner = unsafe { &*handle.cast::<BrowserPoolHandle>() };
    let current = owner.active_ticket.load(Ordering::Acquire);
    if current == RESERVED_TICKET {
        return 0;
    }
    if owner
        .active_ticket
        .compare_exchange(
            current,
            RESERVED_TICKET,
            Ordering::AcqRel,
            Ordering::Acquire,
        )
        .is_err()
    {
        return 0;
    }
    let written = {
        let recorder = unsafe { &mut *owner.stop_trace.get() };
        if recorder.is_enabled() {
            match recorder.snapshot(ticket, Instant::now()) {
                Some(snapshot) => {
                    unsafe {
                        out.cast::<StopTraceV1>().write(snapshot);
                    }
                    true
                }
                None => false,
            }
        } else {
            false
        }
    };
    owner.active_ticket.store(current, Ordering::Release);
    i32::from(written)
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
