//! Versioned bounded-CPU slice ABI and Native owner dispatch bridge.
//!
//! The C layout mirrors `libfibercpu/src/cpu_slice.h` and is shared with both
//! Native and wasm32 builds. The C++ entry pointer is supplied by the managed
//! owner; Rust never links the CPU library or stores a request pointer beyond
//! the synchronous owner call. Every lane calls the validated entry directly
//! through the shared resident worker step engine. SMP pools host all lanes,
//! including lane zero, on named Rust threads; a single-vCPU pool keeps lane
//! zero inline on the owner.

/// Shared ABI version for `FiberCpuSliceRequestV1` and
/// `FiberCpuSliceResultV1`.
pub const CPU_SLICE_ABI_VERSION: u32 = 1;
pub const CPU_SLICE_REQUEST_SIZE: usize = 112;
pub const CPU_SLICE_RESULT_SIZE: usize = 144;

/// Typed outcomes written by the CPU entry into `SliceResult::exit`.
/// BUDGET through STOP are accepted outcomes (entry return 1); FAILURE is
/// written on rejection (entry return 0). An accepted entry must return an
/// exit in `BUDGET..=STOP`; FAILURE and unknown values are rejected by Rust.
pub const CPU_SLICE_EXIT_BUDGET: u32 = 0;
pub const CPU_SLICE_EXIT_YIELD: u32 = 1;
pub const CPU_SLICE_EXIT_FAULT: u32 = 2;
pub const CPU_SLICE_EXIT_SERVICE: u32 = 3;
pub const CPU_SLICE_EXIT_WAIT: u32 = 4;
pub const CPU_SLICE_EXIT_STOP: u32 = 5;
pub const CPU_SLICE_EXIT_FAILURE: u32 = 6;

pub const CPU_SLICE_FLAG_STEPPING: u32 = 1 << 0;
pub const CPU_SLICE_FLAG_SHARED_MEMORY: u32 = 1 << 1;
pub const CPU_SLICE_FLAG_MIXED_OWNER: u32 = 1 << 2;
pub const CPU_SLICE_FLAG_EXCLUSIVE_DATA: u32 = 1 << 3;
pub const CPU_SLICE_FLAG_LOCAL_FUTEX_RESUME: u32 = 1 << 4;
pub const CPU_SLICE_FLAG_NATIVE_SERVICES: u32 = 1 << 5;

pub const CPU_SLICE_KIND_AARCH64_COOPERATIVE: u32 = 1;

pub const FK_CPU_FOLLOWUP_READY_LEASE: u32 = 1;
pub const FK_CPU_FOLLOWUP_LOCAL_FUTEX: u32 = 2;

pub const FK_CPU_FOLLOWUP_STOP_NONE: u32 = 0;
pub const FK_CPU_FOLLOWUP_STOP_LIMIT: u32 = 1;
pub const FK_CPU_FOLLOWUP_STOP_URGENT: u32 = 2;
pub const FK_CPU_FOLLOWUP_STOP_DEFERRED: u32 = 3;
pub const FK_CPU_FOLLOWUP_STOP_FAILURE: u32 = 4;
pub const FK_CPU_FOLLOWUP_STOP_EMPTY: u32 = 5;

pub const LANE_TIMING_SIZE: usize = 32;
pub const BORROWED_RUN_SIZE: usize = 40;
pub const POOL_FOLLOWUP_SIZE: usize = 96;

const ACCEPTED_EXITS: [u32; 6] = [
    CPU_SLICE_EXIT_BUDGET,
    CPU_SLICE_EXIT_YIELD,
    CPU_SLICE_EXIT_FAULT,
    CPU_SLICE_EXIT_SERVICE,
    CPU_SLICE_EXIT_WAIT,
    CPU_SLICE_EXIT_STOP,
];

/// Opaque handles and borrowed kernel objects are pointer values encoded as
/// `u64`. Except for a live nonzero `kernel_task` as specified below, handles
/// are valid only for the synchronous slice call.
///
/// In a round, active slots (`cpu != 0`) must have distinct nonzero `cpu`
/// state pointers, distinct `task` identities, `lane_count` equal to the pool
/// lane count, and `lane` equal to the buffer index. A nonzero mutable
/// `kernel_round` pointer must be unique to its lane and must not alias any
/// other lane's mutable handle or another field of the same request. For an
/// active request with `kernel_enter != 0`, a nonzero `kernel_round` must be
/// a live Rust `Round*` borrowed through terminal Advance: continuation,
/// mode 3 renewal and the hosted early owned switch (ready lease, first
/// published direct private futex wait park, or verified local futex wake)
/// may inspect its activity after the synchronous entry returns.
/// Early-switch eligibility never dereferences `kernel_round` for
/// anonymous/no-plan, stepping/mixed, inline or fake `kernel_enter == 0`
/// requests; regular continuation and mode 3 may still inspect a live `Round`
/// for active `kernel_enter != 0` requests without a plan. A slot with
/// `cpu == 0` is an inactive hole.
///
/// Every active request with nonzero `kernel_task` must carry a live Rust
/// `Task*` borrowed by the caller for the whole round through the terminal
/// `0`/`1` return from Advance, not merely for the synchronous CPU entry
/// callback. This applies to primary requests, including those with
/// `kernel_enter != 0`, and to candidate requests. The borrowed `Task` must
/// remain valid while custom lane callbacks run and after a callback returns,
/// because owner completion processing, stop-trace/TID accounting and later
/// Advance calls may dereference `kernel_task` after the slice call has
/// returned. A zero `kernel_task` is opaque and never dereferenced, and a zero
/// candidate `kernel_task` performs no candidate-entry pointer status CAS. An
/// owned LOCAL_FUTEX route pin still claims its exact parked operation and
/// performs `Waiting -> Running` with async `Claimed` even when
/// `kernel_task == 0`; candidate entry does not repeat that claim. A nonzero
/// candidate `kernel_task` claims its lane status immediately before candidate
/// entry unless the owned local route already preclaimed it: `Ready -> Running`
/// for READY_LEASE or `Waiting -> Running` for LOCAL_FUTEX, rejecting
/// stale/terminal states without execution. Primary `kernel_task` is already
/// Running and is left unchanged; primary entry validation and failure paths do
/// not dereference it, but accepted primary completions with `kernel_enter != 0`
/// may read its immutable logical TID for trace accounting.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct SliceRequest {
    pub size: u32,
    pub version: u32,
    pub kind: u32,
    pub flags: u32,
    pub cpu: u64,
    pub stop: u64,
    pub task: u64,
    pub dispatch_generation: u64,
    pub address_space_generation: u64,
    pub budget: u64,
    pub lane: u32,
    pub lane_count: u32,
    pub cache_lane: u32,
    pub pinned_cpu: u32,
    pub kernel_enter: u64,
    pub kernel_task: u64,
    pub kernel_futex: u64,
    pub kernel_round: u64,
}

/// Result returned per lane. Size and version are written by the CPU entry;
/// scheduler identity fields must echo the request. `exit` carries the typed
/// `CPU_SLICE_EXIT_*` outcome. An accepted entry returns 1 for every typed
/// exit (BUDGET, YIELD, FAULT, SERVICE, WAIT, STOP); it returns 0 with
/// `exit == FAILURE` when the request is rejected or cannot run.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct SliceResult {
    pub size: u32,
    pub version: u32,
    pub exit: u32,
    pub status: u32,
    pub flags: u32,
    pub fault_vector: i32,
    pub pc: u64,
    pub fault_address: u64,
    pub task: u64,
    pub dispatch_generation: u64,
    pub address_space_generation: u64,
    pub lane: u32,
    pub pinned_cpu: u32,
    pub stop_requested: u32,
    pub consumed_work: u32,
    pub interrupt_vector: i32,
    pub fault_access: u32,
    pub fault_pc: u64,
    pub interrupt_pc: u64,
    pub deferred_interrupts: u64,
    pub deferred_faults: u64,
    pub deferred_mem_hooks: u64,
    pub deferred_logs: u64,
    pub i386_claim_request: u64,
}

/// Function pointer returned by `FiberCpu_SliceEntryV1`. Rust calls it
/// directly for each active lane; it is valid for the lifetime of the owning
/// pool.
///
/// # Safety
/// The caller must pass non-null request/result pointers valid for the call.
/// The entry must be safe for concurrent calls on distinct per-lane `cpu` and
/// `kernel_round` objects, must not retain borrowed handles or kernel objects
/// after returning, and must not unwind through this C ABI. No panic may cross
/// the call boundary; the worker's existing panic handling is outside this
/// entry contract.
pub type SliceEntry = unsafe extern "C" fn(*const SliceRequest, *mut SliceResult) -> i32;

/// Per-lane timing and physical host-thread identity for one split round.
/// Hosted lanes, including lane zero in an SMP pool, use stable nonzero opaque
/// pool lane ids. An inactive lane zero and the inline single-vCPU lane zero
/// preserve the caller-provided managed owner id (0 if left zero).
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct FkCpuLaneTimingV1 {
    pub size: u32,
    pub lane: u32,
    pub host_thread_id: u32,
    pub reserved: u32,
    pub elapsed_ns: u64,
    pub reserved2: u64,
}

/// One borrowed follow-up slice executed on a worker lane after its primary.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct FkCpuBorrowedRunV1 {
    pub size: u32,
    pub lane: u32,
    pub slot: u32,
    pub kind: u32,
    pub host_thread_id: u32,
    pub reserved: u32,
    pub ticket: u64,
    pub elapsed_ns: u64,
}

/// Per-round follow-up plan and output storage supplied by the owner.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct FkCpuPoolFollowupV1 {
    pub size: u32,
    pub version: u32,
    pub mode: u32,
    pub candidate_count: u32,
    pub requests: u64,
    pub results: u64,
    pub leases_generation: u64,
    pub max_runs: u32,
    pub run_capacity: u32,
    pub runs: u64,
    pub lane_count: u32,
    pub cache_lane: u32,
    pub stop: u64,
    pub source: u64,
    pub tickets: u64,
    pub run_counts: u64,
}

const _: () = {
    let _: Option<SliceEntry> = None;
    assert!(CPU_SLICE_ABI_VERSION == 1);
    assert!(CPU_SLICE_FLAG_STEPPING == 1);
    assert!(CPU_SLICE_FLAG_SHARED_MEMORY == 2);
    assert!(CPU_SLICE_FLAG_MIXED_OWNER == 4);
    assert!(CPU_SLICE_FLAG_EXCLUSIVE_DATA == 8);
    assert!(CPU_SLICE_FLAG_LOCAL_FUTEX_RESUME == 16);
    assert!(CPU_SLICE_FLAG_NATIVE_SERVICES == 32);
    assert!(CPU_SLICE_KIND_AARCH64_COOPERATIVE == 1);
    assert!(FK_CPU_FOLLOWUP_READY_LEASE == 1);
    assert!(FK_CPU_FOLLOWUP_LOCAL_FUTEX == 2);
    assert!(FK_CPU_FOLLOWUP_STOP_NONE == 0);
    assert!(FK_CPU_FOLLOWUP_STOP_LIMIT == 1);
    assert!(FK_CPU_FOLLOWUP_STOP_URGENT == 2);
    assert!(FK_CPU_FOLLOWUP_STOP_DEFERRED == 3);
    assert!(FK_CPU_FOLLOWUP_STOP_FAILURE == 4);
    assert!(FK_CPU_FOLLOWUP_STOP_EMPTY == 5);
    assert!(std::mem::size_of::<FkCpuLaneTimingV1>() == LANE_TIMING_SIZE);
    assert!(std::mem::offset_of!(FkCpuLaneTimingV1, size) == 0);
    assert!(std::mem::offset_of!(FkCpuLaneTimingV1, lane) == 4);
    assert!(std::mem::offset_of!(FkCpuLaneTimingV1, host_thread_id) == 8);
    assert!(std::mem::offset_of!(FkCpuLaneTimingV1, reserved) == 12);
    assert!(std::mem::offset_of!(FkCpuLaneTimingV1, elapsed_ns) == 16);
    assert!(std::mem::offset_of!(FkCpuLaneTimingV1, reserved2) == 24);
    assert!(std::mem::size_of::<FkCpuBorrowedRunV1>() == BORROWED_RUN_SIZE);
    assert!(std::mem::offset_of!(FkCpuBorrowedRunV1, size) == 0);
    assert!(std::mem::offset_of!(FkCpuBorrowedRunV1, lane) == 4);
    assert!(std::mem::offset_of!(FkCpuBorrowedRunV1, slot) == 8);
    assert!(std::mem::offset_of!(FkCpuBorrowedRunV1, kind) == 12);
    assert!(std::mem::offset_of!(FkCpuBorrowedRunV1, host_thread_id) == 16);
    assert!(std::mem::offset_of!(FkCpuBorrowedRunV1, reserved) == 20);
    assert!(std::mem::offset_of!(FkCpuBorrowedRunV1, ticket) == 24);
    assert!(std::mem::offset_of!(FkCpuBorrowedRunV1, elapsed_ns) == 32);
    assert!(std::mem::size_of::<FkCpuPoolFollowupV1>() == POOL_FOLLOWUP_SIZE);
    assert!(std::mem::offset_of!(FkCpuPoolFollowupV1, size) == 0);
    assert!(std::mem::offset_of!(FkCpuPoolFollowupV1, version) == 4);
    assert!(std::mem::offset_of!(FkCpuPoolFollowupV1, mode) == 8);
    assert!(std::mem::offset_of!(FkCpuPoolFollowupV1, candidate_count) == 12);
    assert!(std::mem::offset_of!(FkCpuPoolFollowupV1, requests) == 16);
    assert!(std::mem::offset_of!(FkCpuPoolFollowupV1, results) == 24);
    assert!(std::mem::offset_of!(FkCpuPoolFollowupV1, leases_generation) == 32);
    assert!(std::mem::offset_of!(FkCpuPoolFollowupV1, max_runs) == 40);
    assert!(std::mem::offset_of!(FkCpuPoolFollowupV1, run_capacity) == 44);
    assert!(std::mem::offset_of!(FkCpuPoolFollowupV1, runs) == 48);
    assert!(std::mem::offset_of!(FkCpuPoolFollowupV1, lane_count) == 56);
    assert!(std::mem::offset_of!(FkCpuPoolFollowupV1, cache_lane) == 60);
    assert!(std::mem::offset_of!(FkCpuPoolFollowupV1, stop) == 64);
    assert!(std::mem::offset_of!(FkCpuPoolFollowupV1, source) == 72);
    assert!(std::mem::offset_of!(FkCpuPoolFollowupV1, tickets) == 80);
    assert!(std::mem::offset_of!(FkCpuPoolFollowupV1, run_counts) == 88);
    let _: Option<SliceEntry> = None;
    assert!(CPU_SLICE_ABI_VERSION == 1);
    assert!(ACCEPTED_EXITS[0] == CPU_SLICE_EXIT_BUDGET);
    assert!(ACCEPTED_EXITS[5] == CPU_SLICE_EXIT_STOP);
    assert!(CPU_SLICE_EXIT_FAILURE == CPU_SLICE_EXIT_STOP + 1);
    assert!(std::mem::size_of::<SliceRequest>() == CPU_SLICE_REQUEST_SIZE);
    assert!(std::mem::offset_of!(SliceRequest, size) == 0);
    assert!(std::mem::offset_of!(SliceRequest, version) == 4);
    assert!(std::mem::offset_of!(SliceRequest, kind) == 8);
    assert!(std::mem::offset_of!(SliceRequest, flags) == 12);
    assert!(std::mem::offset_of!(SliceRequest, cpu) == 16);
    assert!(std::mem::offset_of!(SliceRequest, stop) == 24);
    assert!(std::mem::offset_of!(SliceRequest, task) == 32);
    assert!(std::mem::offset_of!(SliceRequest, dispatch_generation) == 40);
    assert!(std::mem::offset_of!(SliceRequest, address_space_generation) == 48);
    assert!(std::mem::offset_of!(SliceRequest, budget) == 56);
    assert!(std::mem::offset_of!(SliceRequest, lane) == 64);
    assert!(std::mem::offset_of!(SliceRequest, lane_count) == 68);
    assert!(std::mem::offset_of!(SliceRequest, cache_lane) == 72);
    assert!(std::mem::offset_of!(SliceRequest, pinned_cpu) == 76);
    assert!(std::mem::offset_of!(SliceRequest, kernel_enter) == 80);
    assert!(std::mem::offset_of!(SliceRequest, kernel_task) == 88);
    assert!(std::mem::offset_of!(SliceRequest, kernel_futex) == 96);
    assert!(std::mem::offset_of!(SliceRequest, kernel_round) == 104);
    assert!(std::mem::size_of::<SliceResult>() == CPU_SLICE_RESULT_SIZE);
    assert!(std::mem::offset_of!(SliceResult, size) == 0);
    assert!(std::mem::offset_of!(SliceResult, version) == 4);
    assert!(std::mem::offset_of!(SliceResult, exit) == 8);
    assert!(std::mem::offset_of!(SliceResult, status) == 12);
    assert!(std::mem::offset_of!(SliceResult, flags) == 16);
    assert!(std::mem::offset_of!(SliceResult, fault_vector) == 20);
    assert!(std::mem::offset_of!(SliceResult, pc) == 24);
    assert!(std::mem::offset_of!(SliceResult, fault_address) == 32);
    assert!(std::mem::offset_of!(SliceResult, task) == 40);
    assert!(std::mem::offset_of!(SliceResult, dispatch_generation) == 48);
    assert!(std::mem::offset_of!(SliceResult, address_space_generation) == 56);
    assert!(std::mem::offset_of!(SliceResult, lane) == 64);
    assert!(std::mem::offset_of!(SliceResult, pinned_cpu) == 68);
    assert!(std::mem::offset_of!(SliceResult, stop_requested) == 72);
    assert!(std::mem::offset_of!(SliceResult, consumed_work) == 76);
    assert!(std::mem::offset_of!(SliceResult, interrupt_vector) == 80);
    assert!(std::mem::offset_of!(SliceResult, fault_access) == 84);
    assert!(std::mem::offset_of!(SliceResult, fault_pc) == 88);
    assert!(std::mem::offset_of!(SliceResult, interrupt_pc) == 96);
    assert!(std::mem::offset_of!(SliceResult, deferred_interrupts) == 104);
    assert!(std::mem::offset_of!(SliceResult, deferred_faults) == 112);
    assert!(std::mem::offset_of!(SliceResult, deferred_mem_hooks) == 120);
    assert!(std::mem::offset_of!(SliceResult, deferred_logs) == 128);
    assert!(std::mem::offset_of!(SliceResult, i386_claim_request) == 136);
};

#[cfg(not(target_arch = "wasm32"))]
mod native {
    use super::*;
    use crate::resident::pool::{CompletionPhase, TrackedTicket};
    use crate::resident::stop_trace::{
        StopTraceCause, StopTraceObservation, StopTraceRecorder, StopTraceV1, STOP_TID_NONE,
        STOP_TRACE_SIZE,
    };
    use crate::resident::threads::{InlineOutcome, NativePool, StepHandler};
    use std::cell::UnsafeCell;
    use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, Ordering};
    use std::sync::Arc;
    use std::time::{Duration, Instant};

    const MAX_LANES: u32 = 64;
    const MAX_CANDIDATES: u32 = 65536;
    const SERVICE_STOP: u32 = 1;
    const URGENT_INGRESS: u32 = 2;
    const RESULT_OWNER_RETRY: u32 = 1 << 0;
    const RESULT_OWNER_REPLAY: u32 = 1 << 1;
    // Mirrors `EmuStatus` in libfibercpu/src/common.h.
    const EMU_STATUS_YIELD: u32 = 3;
    const EMU_STATUS_CACHE_PRESSURE: u32 = 4;
    const THREAD_NAME: &str = "Podish vCPU";

    fn stop_requested_bits(handle: u64) -> u32 {
        if handle == 0 {
            return 0;
        }
        // SAFETY: nonzero stop handles are borrowed AArch64_RoundStop objects
        // whose first field is an atomic uint32 requested bitmask.
        unsafe { (&*(handle as usize as *const AtomicU32)).load(Ordering::Acquire) }
    }

    fn post_stop_bits(handle: u64, bits: u32) {
        if handle != 0 {
            // SAFETY: same live stop object contract as stop_requested_bits.
            unsafe {
                (&*(handle as usize as *const AtomicU32)).fetch_or(bits, Ordering::AcqRel);
            }
        }
    }

    fn with_stop_trace<R>(owner: &OwnerCall<'_>, f: impl FnOnce(&mut StopTraceRecorder) -> R) -> R {
        // SAFETY: OwnerCall is the pool's nonblocking single-owner guard; all
        // workers and the public ABI only touch the recorder through it.
        unsafe { f(&mut *owner.pool.stop_trace.get()) }
    }

    /// Resolve the logical TID from a live kernel task pointer.
    ///
    /// # Safety
    /// Call only with a validated active `SliceRequest` from a completed,
    /// accepted slice whose `kernel_enter != 0` and nonzero `kernel_task` is
    /// the live Rust `Task` borrowed for the whole synchronous round per the
    /// CPU slice ABI. Never call on a failed, stale or untrusted request:
    /// the pointer is dereferenced only after validating the request envelope
    /// and kernel entry contract.
    unsafe fn logical_tid_for_request(request: &SliceRequest) -> i32 {
        if request.size != CPU_SLICE_REQUEST_SIZE as u32
            || request.version != CPU_SLICE_ABI_VERSION
            || request.kernel_enter == 0
            || request.kernel_task == 0
        {
            return STOP_TID_NONE;
        }
        // SAFETY: caller contract above guarantees a live Rust Task; tid is
        // immutable after task creation and the borrow covers this round.
        let task = unsafe { &*(request.kernel_task as usize as *const crate::task::Task) };
        let tid = crate::task::fk_task_identity(task, 14);
        if tid > 0 {
            tid
        } else {
            STOP_TID_NONE
        }
    }

    struct DetectedStopCause {
        cause: StopTraceCause,
        lane_attributed: bool,
        stop_bits: u32,
    }

    fn detect_stop_cause(run_kind: u8, result: &SliceResult) -> Option<DetectedStopCause> {
        let stop_bits = result.stop_requested;
        let urgent_bit = stop_bits & URGENT_INGRESS != 0;
        let service_bit = stop_bits & SERVICE_STOP != 0;
        if result.exit == CPU_SLICE_EXIT_FAILURE {
            return Some(DetectedStopCause {
                cause: StopTraceCause::Failed,
                lane_attributed: true,
                stop_bits,
            });
        }
        let local_repark = run_kind as u32 == FK_CPU_FOLLOWUP_LOCAL_FUTEX
            && matches!(
                result.exit,
                CPU_SLICE_EXIT_BUDGET | CPU_SLICE_EXIT_YIELD | CPU_SLICE_EXIT_WAIT
            )
            && !urgent_bit
            && result.deferred_interrupts == 0
            && result.deferred_faults == 0
            && result.flags & (RESULT_OWNER_RETRY | RESULT_OWNER_REPLAY) == 0;
        if local_repark {
            return None;
        }
        if urgent_bit || result.exit == CPU_SLICE_EXIT_STOP {
            return Some(DetectedStopCause {
                cause: StopTraceCause::Urgent,
                lane_attributed: !urgent_bit && result.exit == CPU_SLICE_EXIT_STOP,
                stop_bits,
            });
        }
        let owner_replay = result.flags & (RESULT_OWNER_RETRY | RESULT_OWNER_REPLAY) != 0;
        if result.exit == CPU_SLICE_EXIT_FAULT || result.deferred_faults != 0 || owner_replay {
            return Some(DetectedStopCause {
                cause: StopTraceCause::FaultReplay,
                lane_attributed: true,
                stop_bits,
            });
        }
        if result.exit == CPU_SLICE_EXIT_WAIT {
            return Some(DetectedStopCause {
                cause: StopTraceCause::Wait,
                lane_attributed: true,
                stop_bits,
            });
        }
        // Mirror FillOutcome in libfibercpu/src/cpu_slice.cpp and managed
        // EmuYield deferrals:
        // - deferred interrupts and owner-retry exits name the lane;
        // - Yield status with a SERVICE exit is kernel-wake/browser-service;
        // - CachePressure status with a SERVICE exit is lane-triggered;
        // - an unflagged plain YIELD is not itself a stop;
        // - a real shared SERVICE bit on an ordinary primary (including YIELD
        //   produced by managed TryDeferGuestService -> EmuYield) is ambient
        //   service evidence and must not invent a lane;
        // - SERVICE with Stopped/other status and only the shared bit is an
        //   ambient stop flag and must not invent a lane.
        let deferred_service = result.deferred_interrupts != 0 || result.interrupt_vector >= 0;
        let yield_service_exit =
            result.exit == CPU_SLICE_EXIT_SERVICE && result.status == EMU_STATUS_YIELD;
        let cache_pressure_service =
            result.exit == CPU_SLICE_EXIT_SERVICE && result.status == EMU_STATUS_CACHE_PRESSURE;
        let direct_service_exit = result.exit == CPU_SLICE_EXIT_SERVICE && !service_bit;
        let direct_service =
            deferred_service || yield_service_exit || cache_pressure_service || direct_service_exit;
        if direct_service {
            return Some(DetectedStopCause {
                cause: StopTraceCause::Service,
                lane_attributed: true,
                stop_bits,
            });
        }
        if service_bit {
            return Some(DetectedStopCause {
                cause: StopTraceCause::Service,
                lane_attributed: false,
                stop_bits,
            });
        }
        None
    }

    fn active_peer_mask(pool: &CpuPool, lane: Option<u32>) -> u64 {
        // SAFETY: owner reads its own round state.
        let active = unsafe { (*pool.round.get()).active_mask };
        match lane {
            Some(lane) if lane < MAX_LANES => active & !(1u64 << lane),
            _ => active,
        }
    }

    fn record_result_cause(
        owner: &OwnerCall<'_>,
        lane: u32,
        run_kind: u8,
        request: &SliceRequest,
        result: &SliceResult,
    ) {
        if !with_stop_trace(owner, |recorder| recorder.is_enabled()) {
            return;
        }
        let Some(detected) = detect_stop_cause(run_kind, result) else {
            return;
        };
        let observed_lane = detected.lane_attributed.then_some(lane);
        let logical_tid = if detected.lane_attributed {
            // SAFETY: accepted completion from a validated active request.
            unsafe { logical_tid_for_request(request) }
        } else {
            STOP_TID_NONE
        };
        let remaining = owner.trace_remaining();
        let observation = StopTraceObservation {
            cause: detected.cause,
            lane: observed_lane,
            logical_tid,
            peer_mask: active_peer_mask(owner.pool, observed_lane),
            remaining_ticket_mask: remaining,
            stop_bits: detected.stop_bits,
        };
        with_stop_trace(owner, |recorder| {
            recorder.observe(observation, Instant::now());
        });
    }

    fn record_completion_failure(owner: &OwnerCall<'_>, lane: Option<u32>, stop_bits: u32) {
        if !with_stop_trace(owner, |recorder| recorder.is_enabled()) {
            return;
        }
        let remaining = owner.trace_remaining();
        let peer_mask = active_peer_mask(owner.pool, lane);
        with_stop_trace(owner, |recorder| {
            // Failure paths never dereference a task pointer from an invalid
            // or rejected request; logical TID is intentionally unavailable.
            recorder.observe_failure(
                lane,
                STOP_TID_NONE,
                peer_mask,
                remaining,
                stop_bits,
                Instant::now(),
            );
        });
    }

    static NEXT_LANE_TOKEN: AtomicU32 = AtomicU32::new(0x1000_0000);
    static NEXT_CPU_GENERATION: AtomicU64 = AtomicU64::new(1);

    pub(super) fn allocate_generation(counter: &AtomicU64) -> Option<u64> {
        let mut current = counter.load(Ordering::Relaxed);
        loop {
            if current == 0 || current == u64::MAX {
                return None;
            }
            match counter.compare_exchange_weak(
                current,
                current + 1,
                Ordering::Relaxed,
                Ordering::Relaxed,
            ) {
                Ok(_) => return Some(current),
                Err(actual) => current = actual,
            }
        }
    }

    fn next_generation() -> Option<u64> {
        allocate_generation(&NEXT_CPU_GENERATION)
    }

    fn next_lane_token() -> u32 {
        loop {
            let token = NEXT_LANE_TOKEN.fetch_add(1, Ordering::Relaxed);
            if token != 0 && token <= i32::MAX as u32 {
                return token;
            }
        }
    }

    fn elapsed_since(start: Instant) -> u64 {
        let nanos = start.elapsed().as_nanos();
        if nanos > u128::from(u64::MAX) {
            u64::MAX
        } else {
            nanos as u64
        }
    }

    #[derive(Clone, Copy)]
    struct PlanState {
        mode: u32,
        candidate_count: u32,
        requests: *const SliceRequest,
        results: *mut SliceResult,
        leases_generation: u64,
        max_runs: u32,
        runs: *mut FkCpuBorrowedRunV1,
        lane_count: u32,
        stop: u64,
        source: u64,
        tickets: *const u64,
        run_counts: *mut u32,
        /// Candidates safe for the worker early switch under the mode's mask.
        early_switch: bool,
    }

    const MAX_CONTINUATION_SLICES: u8 = 8;
    const CONTINUATION_HORIZON: Duration = Duration::from_millis(2);
    const STEPPING_MIXED_FLAGS: u32 = CPU_SLICE_FLAG_STEPPING | CPU_SLICE_FLAG_MIXED_OWNER;
    const MODE3_DISALLOWED_FLAGS: u32 = STEPPING_MIXED_FLAGS | CPU_SLICE_FLAG_LOCAL_FUTEX_RESUME;
    struct RoundState {
        requests: *const SliceRequest,
        results: *mut SliceResult,
        timings: *mut FkCpuLaneTimingV1,
        count: u32,
        active_mask: u64,
        plan: Option<PlanState>,
        live_stop: u64,
        service_stop: AtomicBool,
        urgent_stop: AtomicBool,
        continuation_limit: u64,
        failed: AtomicBool,
        draining: AtomicBool,
        /// Release-published after all hosted primary submissions succeed.
        initial_submitted: AtomicBool,
    }

    #[derive(Clone, Copy)]
    struct LaneRun {
        entry: Option<SliceEntry>,
        request: SliceRequest,
        result: *mut SliceResult,
        timing: *mut FkCpuLaneTimingV1,
        kind: u8,
        ready_slot: u32,
        ticket: u64,
        elapsed_ns: u64,
        consumed_work: u32,
        continuation_slices: u8,
        continuation_work: u64,
        deadline: Option<Instant>,
    }

    #[derive(Clone, Copy)]
    struct LaneSwitch {
        primary_elapsed_ns: u64,
        entry_ran: bool,
    }

    #[derive(Clone, Copy, Default)]
    struct WorkerSlice {
        ok: bool,
        elapsed_ns: u64,
        /// This slice won the round's first READY-plan service publication.
        /// Local to this run so later workers cannot reuse the WAIT exception.
        first_service: bool,
    }

    // Early-switch service-stop admission. Shared SERVICE bits may come from
    // this slice's C++ Yield or an earlier peer; `round.service_stop` records
    // first Rust publication and is never cleared before owner cleanup.
    #[derive(Clone, Copy, PartialEq, Eq)]
    enum SwitchService {
        PureBudget,
        DirectWake,
        FirstWait,
    }

    /// Until the tracked completion is consumed only the worker writes `run`,
    /// `elapsed_ns`, `accepted` and `switch`. With `switch`, `run` describes
    /// one owned Ready or local futex candidate the worker ran after the
    /// initial primary (`LaneOwnerState::job`, original elapsed in
    /// `primary_elapsed_ns`).
    /// Pointers are round-borrowed through terminal Advance.
    #[derive(Clone, Copy)]
    struct LaneJob {
        run: LaneRun,
        round: *const RoundState,
        plan_mode: u32,
        elapsed_ns: u64,
        accepted: bool,
        switch: Option<LaneSwitch>,
    }

    impl LaneJob {
        fn empty() -> Self {
            Self {
                run: LaneRun::empty(),
                round: std::ptr::null(),
                plan_mode: 0,
                elapsed_ns: 0,
                accepted: false,
                switch: None,
            }
        }
    }

    struct LaneOwnerState {
        job: Option<LaneRun>,
        ticket: Option<TrackedTicket>,
        pinned_cpu: u32,
        lane_elapsed_ns: u64,
        lane_consumed_work: u64,
        runs_done: u32,
        local_runs_done: u32,
        local_stop: bool,
    }

    impl LaneOwnerState {
        fn empty() -> Self {
            Self {
                job: None,
                ticket: None,
                pinned_cpu: 0,
                lane_elapsed_ns: 0,
                lane_consumed_work: 0,
                runs_done: 0,
                local_runs_done: 0,
                local_stop: false,
            }
        }

        fn clear(&mut self) {
            *self = Self::empty();
        }
    }

    impl LaneRun {
        fn empty() -> Self {
            Self {
                entry: None,
                request: SliceRequest::default(),
                result: std::ptr::null_mut(),
                timing: std::ptr::null_mut(),
                kind: 0,
                ready_slot: u32::MAX,
                ticket: 0,
                elapsed_ns: 0,
                consumed_work: 0,
                continuation_slices: 0,
                continuation_work: 0,
                deadline: None,
            }
        }
    }

    #[derive(Clone, Copy)]
    struct CandidateStart {
        slot: u32,
        kind: u32,
        ticket: u64,
        preclaimed: bool,
    }

    impl CandidateStart {
        fn ready_lease(slot: u32) -> Self {
            Self {
                slot,
                kind: FK_CPU_FOLLOWUP_READY_LEASE,
                ticket: 0,
                preclaimed: false,
            }
        }

        fn local_futex(slot: u32, ticket: u64, preclaimed: bool) -> Self {
            Self {
                slot,
                kind: FK_CPU_FOLLOWUP_LOCAL_FUTEX,
                ticket,
                preclaimed,
            }
        }
    }

    #[derive(Default)]
    struct ValidationScratch {
        tasks: Vec<u64>,
        cpus: Vec<u64>,
        kernel_tasks: Vec<u64>,
        primary_kernel_tasks: Vec<u64>,
        rounds: Vec<u64>,
        handles: Vec<u64>,
    }

    impl ValidationScratch {
        fn clear(&mut self) {
            self.tasks.clear();
            self.cpus.clear();
            self.kernel_tasks.clear();
            self.primary_kernel_tasks.clear();
            self.rounds.clear();
            self.handles.clear();
        }
    }

    pub struct CpuPool {
        pool: NativePool,
        lanes: u32,
        entry: SliceEntry,
        inline_lane_zero: bool,
        lane_tokens: [u32; MAX_LANES as usize],
        active_generation: AtomicU64,
        owner_busy: AtomicBool,
        inline_started: AtomicBool,
        round: UnsafeCell<RoundState>,
        owner: UnsafeCell<[LaneOwnerState; MAX_LANES as usize]>,
        lanes_job: UnsafeCell<[LaneJob; MAX_LANES as usize]>,
        validation: UnsafeCell<ValidationScratch>,
        stop_trace: UnsafeCell<StopTraceRecorder>,
        trace_outstanding: UnsafeCell<u64>,
    }

    struct OwnerCall<'a> {
        pool: &'a CpuPool,
    }

    impl<'a> OwnerCall<'a> {
        fn enter(pool: &'a CpuPool) -> Option<Self> {
            if pool
                .owner_busy
                .compare_exchange(false, true, Ordering::AcqRel, Ordering::Acquire)
                .is_ok()
            {
                Some(Self { pool })
            } else {
                None
            }
        }

        fn trace_remaining(&self) -> u64 {
            // SAFETY: owner-only mirror disjoint from lane owner records and
            // only accessed through this single-owner guard.
            unsafe { *self.pool.trace_outstanding.get() }
        }

        fn trace_clear_mirror(&self) {
            // SAFETY: owner-only mirror accessed through the single-owner
            // guard while idle or during owner round cleanup.
            unsafe {
                *self.pool.trace_outstanding.get() = 0;
            }
        }

        fn trace_reset(&self) {
            if !with_stop_trace(self, |recorder| recorder.is_enabled()) {
                return;
            }
            self.trace_clear_mirror();
        }

        fn trace_ticket_set(&self, lane: u32, active: bool) {
            if lane >= MAX_LANES || !with_stop_trace(self, |recorder| recorder.is_enabled()) {
                return;
            }
            // SAFETY: owner-only mirror disjoint from lane owner records and
            // only accessed through this single-owner guard; enabled state is
            // owner-serialized and cannot change during an active generation.
            unsafe {
                let mask = &mut *self.pool.trace_outstanding.get();
                let bit = 1u64 << lane;
                if active {
                    *mask |= bit;
                } else {
                    *mask &= !bit;
                }
            }
        }
    }

    impl Drop for OwnerCall<'_> {
        fn drop(&mut self) {
            self.pool.owner_busy.store(false, Ordering::Release);
        }
    }

    fn result_valid(request: &SliceRequest, result: &SliceResult) -> bool {
        result.size == CPU_SLICE_RESULT_SIZE as u32
            && result.version == CPU_SLICE_ABI_VERSION
            && ACCEPTED_EXITS.contains(&result.exit)
            && result.lane == request.lane
            && result.pinned_cpu == request.pinned_cpu
            && result.task == request.task
            && result.dispatch_generation == request.dispatch_generation
            && result.address_space_generation == request.address_space_generation
    }

    fn write_failure_result(request: &SliceRequest, result: *mut SliceResult) {
        // SAFETY: the owner lends one writable result slot per indexed lane.
        unsafe {
            *result = SliceResult {
                size: CPU_SLICE_RESULT_SIZE as u32,
                version: CPU_SLICE_ABI_VERSION,
                exit: CPU_SLICE_EXIT_FAILURE,
                status: 0,
                flags: 0,
                fault_vector: -1,
                pc: 0,
                fault_address: 0,
                task: request.task,
                dispatch_generation: request.dispatch_generation,
                address_space_generation: request.address_space_generation,
                lane: request.lane,
                pinned_cpu: request.pinned_cpu,
                stop_requested: 0,
                consumed_work: 0,
                interrupt_vector: -1,
                fault_access: 0,
                fault_pc: 0,
                interrupt_pc: 0,
                deferred_interrupts: 0,
                deferred_faults: 0,
                deferred_mem_hooks: 0,
                deferred_logs: 0,
                i386_claim_request: u64::MAX,
            };
        }
    }

    fn round_pointer_aliases(
        round: u64,
        cpu: u64,
        stop: u64,
        kernel_task: u64,
        kernel_futex: u64,
    ) -> bool {
        round != 0
            && (round == cpu || round == stop || round == kernel_task || round == kernel_futex)
    }

    fn validate_primary_requests(requests: *const SliceRequest, count: u32) -> Option<u64> {
        let mut active = 0u64;
        for lane in 0..count as usize {
            // SAFETY: caller provides `count` request slots.
            let request = unsafe { &*requests.add(lane) };
            if request.cpu == 0 {
                continue;
            }
            if request.lane as usize != lane
                || request.lane_count != count
                || request.size != CPU_SLICE_REQUEST_SIZE as u32
                || request.version != CPU_SLICE_ABI_VERSION
            {
                return None;
            }
            if round_pointer_aliases(
                request.kernel_round,
                request.cpu,
                request.stop,
                request.kernel_task,
                request.kernel_futex,
            ) {
                return None;
            }
            for earlier in 0..lane {
                if active & (1u64 << earlier) == 0 {
                    continue;
                }
                // SAFETY: earlier is an active slot in the same request buffer.
                let previous = unsafe { &*requests.add(earlier) };
                if previous.task == request.task || previous.cpu == request.cpu {
                    return None;
                }
                if request.kernel_round != 0
                    && (request.kernel_round == previous.kernel_round
                        || request.kernel_round == previous.cpu
                        || request.kernel_round == previous.stop
                        || request.kernel_round == previous.kernel_task
                        || request.kernel_round == previous.kernel_futex)
                {
                    return None;
                }
                if previous.kernel_round != 0
                    && (previous.kernel_round == request.cpu
                        || previous.kernel_round == request.stop
                        || previous.kernel_round == request.kernel_task
                        || previous.kernel_round == request.kernel_futex)
                {
                    return None;
                }
            }
            active |= 1u64 << lane;
        }
        Some(active)
    }

    fn primary_live_identity(
        requests: *const SliceRequest,
        active_mask: u64,
        count: u32,
    ) -> Result<Option<(u64, u64)>, ()> {
        let mut live = None;
        for lane in 0..count as usize {
            if active_mask & (1u64 << lane) == 0 {
                continue;
            }
            // SAFETY: lane is an active slot in the primary request buffer.
            let request = unsafe { &*requests.add(lane) };
            match live {
                None => live = Some((request.stop, request.dispatch_generation)),
                Some((stop, generation))
                    if stop == request.stop && generation == request.dispatch_generation => {}
                Some(_) => return Err(()),
            }
        }
        Ok(live)
    }

    const SMALL_CANDIDATES: u32 = 64;

    #[derive(Clone, Copy)]
    struct CandidateValidation {
        requests: *const SliceRequest,
        count: u32,
        stop: u64,
        primary_requests: *const SliceRequest,
        primary_active: u64,
        primary_count: u32,
        live_dispatch: Option<u64>,
    }

    fn validate_candidates(
        validation: CandidateValidation,
        scratch: &mut ValidationScratch,
    ) -> bool {
        if validation.count <= SMALL_CANDIDATES {
            validate_candidates_small(validation)
        } else {
            validate_candidates_large(validation, scratch)
        }
    }

    fn validate_candidates_small(validation: CandidateValidation) -> bool {
        let CandidateValidation {
            requests,
            count,
            stop,
            primary_requests,
            primary_active,
            primary_count,
            live_dispatch,
        } = validation;
        for slot in 0..count as usize {
            // SAFETY: caller provides `count` candidate request slots.
            let request = unsafe { &*requests.add(slot) };
            if request.size != CPU_SLICE_REQUEST_SIZE as u32
                || request.version != CPU_SLICE_ABI_VERSION
                || request.kind != CPU_SLICE_KIND_AARCH64_COOPERATIVE
                || request.cpu == 0
                || request.task == 0
                || request.stop != stop
            {
                return false;
            }
            if let Some(generation) = live_dispatch {
                if request.dispatch_generation != generation {
                    return false;
                }
            }
            if round_pointer_aliases(
                request.kernel_round,
                request.cpu,
                stop,
                request.kernel_task,
                request.kernel_futex,
            ) {
                return false;
            }
            for earlier in 0..slot {
                // SAFETY: earlier is in the same candidate buffer.
                let previous = unsafe { &*requests.add(earlier) };
                if previous.task == request.task
                    || previous.cpu == request.cpu
                    || (request.kernel_task != 0 && request.kernel_task == previous.kernel_task)
                {
                    return false;
                }
                if request.kernel_round != 0
                    && (request.kernel_round == previous.kernel_round
                        || request.kernel_round == previous.cpu
                        || request.kernel_round == previous.kernel_task
                        || request.kernel_round == previous.kernel_futex)
                {
                    return false;
                }
                if previous.kernel_round != 0
                    && (previous.kernel_round == request.cpu
                        || previous.kernel_round == request.kernel_task
                        || previous.kernel_round == request.kernel_futex)
                {
                    return false;
                }
            }
            for lane in 0..primary_count as usize {
                if primary_active & (1u64 << lane) == 0 {
                    continue;
                }
                // SAFETY: lane is an active primary slot.
                let primary = unsafe { &*primary_requests.add(lane) };
                if primary.task == request.task
                    || primary.cpu == request.cpu
                    || (request.kernel_task != 0 && request.kernel_task == primary.kernel_task)
                {
                    return false;
                }
                if request.kernel_round != 0
                    && (request.kernel_round == primary.kernel_round
                        || request.kernel_round == primary.cpu
                        || request.kernel_round == primary.stop
                        || request.kernel_round == primary.kernel_task
                        || request.kernel_round == primary.kernel_futex)
                {
                    return false;
                }
                if primary.kernel_round != 0
                    && (primary.kernel_round == request.cpu
                        || primary.kernel_round == request.stop
                        || primary.kernel_round == request.kernel_task
                        || primary.kernel_round == request.kernel_futex
                        || primary.kernel_round == request.kernel_round)
                {
                    return false;
                }
            }
        }
        true
    }

    fn sorted_duplicates(values: &mut [u64]) -> bool {
        values.sort_unstable();
        values.windows(2).any(|pair| pair[0] == pair[1])
    }

    fn validate_candidates_large(
        validation: CandidateValidation,
        scratch: &mut ValidationScratch,
    ) -> bool {
        let CandidateValidation {
            requests,
            count,
            stop,
            primary_requests,
            primary_active,
            primary_count,
            live_dispatch,
        } = validation;
        scratch.clear();
        if stop != 0 {
            scratch.handles.push(stop);
        }
        for lane in 0..primary_count as usize {
            if primary_active & (1u64 << lane) == 0 {
                continue;
            }
            // SAFETY: lane is an active primary slot.
            let primary = unsafe { &*primary_requests.add(lane) };
            scratch.tasks.push(primary.task);
            scratch.cpus.push(primary.cpu);
            scratch.handles.push(primary.cpu);
            if primary.stop != 0 {
                scratch.handles.push(primary.stop);
            }
            if primary.kernel_task != 0 {
                scratch.primary_kernel_tasks.push(primary.kernel_task);
                scratch.handles.push(primary.kernel_task);
            }
            if primary.kernel_futex != 0 {
                scratch.handles.push(primary.kernel_futex);
            }
            if primary.kernel_round != 0 {
                scratch.rounds.push(primary.kernel_round);
            }
        }
        scratch.primary_kernel_tasks.sort_unstable();
        for slot in 0..count as usize {
            // SAFETY: caller provides `count` candidate request slots.
            let request = unsafe { &*requests.add(slot) };
            if request.size != CPU_SLICE_REQUEST_SIZE as u32
                || request.version != CPU_SLICE_ABI_VERSION
                || request.kind != CPU_SLICE_KIND_AARCH64_COOPERATIVE
                || request.cpu == 0
                || request.task == 0
                || request.stop != stop
            {
                return false;
            }
            if let Some(generation) = live_dispatch {
                if request.dispatch_generation != generation {
                    return false;
                }
            }
            if request.kernel_task != 0
                && scratch
                    .primary_kernel_tasks
                    .binary_search(&request.kernel_task)
                    .is_ok()
            {
                return false;
            }
            scratch.tasks.push(request.task);
            scratch.cpus.push(request.cpu);
            scratch.handles.push(request.cpu);
            if request.kernel_task != 0 {
                scratch.kernel_tasks.push(request.kernel_task);
                scratch.handles.push(request.kernel_task);
            }
            if request.kernel_futex != 0 {
                scratch.handles.push(request.kernel_futex);
            }
            if request.kernel_round != 0 {
                scratch.rounds.push(request.kernel_round);
            }
        }
        if sorted_duplicates(&mut scratch.tasks)
            || sorted_duplicates(&mut scratch.cpus)
            || sorted_duplicates(&mut scratch.kernel_tasks)
            || sorted_duplicates(&mut scratch.rounds)
        {
            return false;
        }
        scratch.handles.sort_unstable();
        scratch
            .rounds
            .iter()
            .all(|round| scratch.handles.binary_search(round).is_err())
    }

    fn validate_plan(
        plan: &FkCpuPoolFollowupV1,
        count: u32,
        primary_requests: *const SliceRequest,
        primary_active: u64,
        live: Option<(u64, u64)>,
        scratch: &mut ValidationScratch,
    ) -> Option<PlanState> {
        if plan.size != POOL_FOLLOWUP_SIZE as u32
            || plan.version != CPU_SLICE_ABI_VERSION
            || (plan.mode != FK_CPU_FOLLOWUP_READY_LEASE
                && plan.mode != FK_CPU_FOLLOWUP_LOCAL_FUTEX)
            || plan.lane_count != count
            || plan.source == 0
            || plan.run_counts == 0
            || plan.runs == 0
            || plan.candidate_count > MAX_CANDIDATES
        {
            return None;
        }
        if let Some((live_stop, _)) = live {
            if plan.stop != live_stop {
                return None;
            }
        }
        let max_runs = match plan.mode {
            FK_CPU_FOLLOWUP_READY_LEASE => {
                if plan.max_runs == 0
                    || plan.max_runs > 8
                    || plan.tickets != 0
                    || plan.leases_generation == 0
                {
                    return None;
                }
                plan.max_runs
            }
            FK_CPU_FOLLOWUP_LOCAL_FUTEX => {
                if plan.max_runs == 0 || plan.max_runs > 8 {
                    return None;
                }
                if plan.candidate_count > 0 && plan.tickets == 0 {
                    return None;
                }
                plan.max_runs
            }
            _ => return None,
        };
        let required = (count as usize).checked_mul(max_runs as usize)?;
        if plan.run_capacity == 0 || (plan.run_capacity as usize) < required {
            return None;
        }
        if plan.candidate_count > 0 {
            if plan.requests == 0 || plan.results == 0 {
                return None;
            }
            if !validate_candidates(
                CandidateValidation {
                    requests: plan.requests as usize as *const SliceRequest,
                    count: plan.candidate_count,
                    stop: plan.stop,
                    primary_requests,
                    primary_active,
                    primary_count: count,
                    live_dispatch: live.map(|(_, generation)| generation),
                },
                scratch,
            ) {
                return None;
            }
        }
        // LOCAL_FUTEX permits a pre-set LOCAL_FUTEX_RESUME before candidate
        // normalization; READY_LEASE rejects it.
        let early_disallowed = if plan.mode == FK_CPU_FOLLOWUP_READY_LEASE {
            MODE3_DISALLOWED_FLAGS
        } else {
            STEPPING_MIXED_FLAGS
        };
        let early_switch = plan.candidate_count > 0
            && (0..plan.candidate_count as usize).all(|slot| {
                // SAFETY: successful validation guarantees candidate_count
                // live immutable request slots for this round.
                let request =
                    unsafe { &*(plan.requests as usize as *const SliceRequest).add(slot) };
                request.flags & early_disallowed == 0
            });
        Some(PlanState {
            mode: plan.mode,
            candidate_count: plan.candidate_count,
            requests: plan.requests as usize as *const SliceRequest,
            results: plan.results as usize as *mut SliceResult,
            leases_generation: plan.leases_generation,
            max_runs,
            runs: plan.runs as usize as *mut FkCpuBorrowedRunV1,
            lane_count: plan.lane_count,
            stop: plan.stop,
            source: plan.source,
            tickets: plan.tickets as usize as *const u64,
            run_counts: plan.run_counts as usize as *mut u32,
            early_switch,
        })
    }

    fn init_timings(pool: &CpuPool, timings: *mut FkCpuLaneTimingV1, count: u32, active_mask: u64) {
        // A hosted active lane zero runs on its named pool thread; an inline
        // or inactive lane zero preserves the caller-provided managed id.
        // SAFETY: caller lends `count` timing records and initializes lane 0.
        let owner_id = unsafe { (*timings).host_thread_id };
        for lane in 0..count as usize {
            let host_thread_id = if lane == 0 && (pool.inline_lane_zero || active_mask & 1 == 0) {
                owner_id
            } else {
                pool.lane_tokens[lane]
            };
            // SAFETY: lane is within the caller-lent timing buffer.
            unsafe {
                *timings.add(lane) = FkCpuLaneTimingV1 {
                    size: LANE_TIMING_SIZE as u32,
                    lane: lane as u32,
                    host_thread_id,
                    reserved: 0,
                    elapsed_ns: 0,
                    reserved2: 0,
                };
            }
        }
    }

    fn mark_all_failure_results(
        requests: *const SliceRequest,
        results: *mut SliceResult,
        count: u32,
    ) {
        for lane in 0..count as usize {
            // SAFETY: caller lends `count` request/result slots.
            unsafe {
                write_failure_result(&*requests.add(lane), results.add(lane));
            }
        }
    }

    fn is_continuation_kind(kind: u32) -> bool {
        kind == CPU_SLICE_KIND_AARCH64_COOPERATIVE || kind == 4
    }

    fn kernel_round_has_activity(request: &SliceRequest) -> bool {
        if request.kernel_enter == 0 || request.kernel_round == 0 {
            return false;
        }
        // SAFETY: the ABI contract requires an active kernel request with
        // nonzero kernel_enter to lend a live KernelRound through terminal
        // Advance; continuation and the owned early switch inspect it only
        // after their plan/flag/kernel_enter gates while that round is borrowed.
        let round = unsafe { &*(request.kernel_round as usize as *const crate::vcpu::Round) };
        round.identities != 0
            || round.futexes != 0
            || round.last_pc != 0
            || round.address != 0
            || round.ticket != 0
            || round.mask != 0
            || round.created != 0
            || round.woken != 0
            || round.resumed != 0
            || round.inline_wakes != 0
    }

    fn result_pure_budget(request: &SliceRequest, result: &SliceResult) -> bool {
        is_continuation_kind(request.kind)
            && request.flags
                & (CPU_SLICE_FLAG_STEPPING
                    | CPU_SLICE_FLAG_MIXED_OWNER
                    | CPU_SLICE_FLAG_LOCAL_FUTEX_RESUME)
                == 0
            && result.exit == CPU_SLICE_EXIT_BUDGET
            && result.flags == 0
            && (result.stop_requested & (SERVICE_STOP | URGENT_INGRESS)) == 0
            && result.interrupt_vector < 0
            && result.fault_vector < 0
            && result.deferred_interrupts == 0
            && result.deferred_faults == 0
            && result.deferred_mem_hooks == 0
            && result.deferred_logs == 0
            && (request.kind != 4 || result.i386_claim_request == u64::MAX)
            && !kernel_round_has_activity(request)
    }

    fn primary_blocks_ready_followup(result: &SliceResult) -> bool {
        result.exit == CPU_SLICE_EXIT_SERVICE
            || result.exit == CPU_SLICE_EXIT_FAULT
            || result.exit == CPU_SLICE_EXIT_WAIT
            || result.deferred_interrupts != 0
            || result.deferred_faults != 0
            || (result.stop_requested & SERVICE_STOP) != 0
    }

    // Shared owned local futex candidate match; never dereferences a task.
    // SAFETY: plan is Begin-validated and live for the active round.
    unsafe fn local_candidate_matches(plan: &PlanState, ready: &crate::lanes::OwnedReady) -> bool {
        if ready.slot < 0 {
            return false;
        }
        let slot = ready.slot as u32;
        if slot >= plan.candidate_count {
            return false;
        }
        // SAFETY: slot is within the validated ticket/request arrays, so
        // borrowed storage is live.
        let ticket = unsafe { *plan.tickets.add(slot as usize) };
        if ticket != ready.ticket {
            return false;
        }
        // SAFETY: slot is within the validated candidate request array.
        let request = unsafe { &*plan.requests.add(slot as usize) };
        request.size == CPU_SLICE_REQUEST_SIZE as u32
            && request.version == CPU_SLICE_ABI_VERSION
            && request.kind == CPU_SLICE_KIND_AARCH64_COOPERATIVE
            && request.cpu != 0
            && request.task != 0
            && request.stop == plan.stop
            && request.task == ready.task
            && request.cpu == ready.state
            && (request.kernel_task == 0 || request.kernel_task == ready.task)
    }

    // Owned Ready candidate binding match; never dereferences a task.
    // SAFETY: plan is Begin-validated and live for the active round.
    unsafe fn ready_candidate_matches(
        plan: &PlanState,
        slot: i32,
        binding: crate::leases::OwnedBinding,
    ) -> bool {
        if slot < 0 || slot as u32 >= plan.candidate_count {
            return false;
        }
        // SAFETY: slot is within the validated candidate array.
        let request = unsafe { &*plan.requests.add(slot as usize) };
        request.task == binding.task
            && request.cpu == binding.state
            && (request.kernel_task == 0 || request.kernel_task == binding.task)
    }

    // Shared candidate rewrite and LaneRun construction for owner and worker.
    // SAFETY: plan is Begin-validated and live for the active round.
    unsafe fn candidate_lane_run(
        entry: SliceEntry,
        plan: &PlanState,
        slot: u32,
        kind: u32,
        lane: u32,
        pinned_cpu: u32,
        ticket: u64,
    ) -> Option<LaneRun> {
        if slot >= plan.candidate_count {
            return None;
        }
        // SAFETY: slot is within the validated candidate array.
        let candidate = unsafe { &*plan.requests.add(slot as usize) };
        if candidate.size != CPU_SLICE_REQUEST_SIZE as u32
            || candidate.version != CPU_SLICE_ABI_VERSION
            || candidate.cpu == 0
        {
            return None;
        }
        let mut request = *candidate;
        request.lane = lane;
        request.lane_count = plan.lane_count;
        request.cache_lane = lane;
        request.pinned_cpu = pinned_cpu;
        request.stop = plan.stop;
        request.flags &= !CPU_SLICE_FLAG_NATIVE_SERVICES;
        if kind == FK_CPU_FOLLOWUP_LOCAL_FUTEX {
            request.flags |= CPU_SLICE_FLAG_LOCAL_FUTEX_RESUME;
        } else {
            request.flags &= !CPU_SLICE_FLAG_LOCAL_FUTEX_RESUME;
        }
        Some(LaneRun {
            entry: Some(entry),
            request,
            // SAFETY: slot is within the validated result array.
            result: unsafe { plan.results.add(slot as usize) },
            timing: std::ptr::null_mut(),
            kind: kind as u8,
            ready_slot: slot,
            ticket,
            elapsed_ns: 0,
            consumed_work: 0,
            continuation_slices: 0,
            continuation_work: 0,
            deadline: None,
        })
    }

    // Claim a nonzero candidate status; zero kernel_task stays opaque and a
    // preclaimed owned local route already claims Waiting -> Running once.
    // SAFETY: nonzero kernel_task is the round-borrowed live Rust Task.
    unsafe fn claim_candidate_task(run: &LaneRun, kind: u32, preclaimed: bool) -> bool {
        let request = &run.request;
        if request.kernel_task == 0 || preclaimed {
            return true;
        }
        // SAFETY: ABI/validation guarantee a live borrowed Task.
        let task = unsafe { &*(request.kernel_task as usize as *const crate::task::Task) };
        let claimed = if kind == FK_CPU_FOLLOWUP_LOCAL_FUTEX {
            task.status.claim_waiting()
        } else {
            task.status.claim_ready()
        };
        if !claimed {
            write_failure_result(request, run.result);
        }
        claimed
    }

    // Invoke one slice entry and validate its result, writing failure on reject.
    // SAFETY: entry/request/result follow the CPU slice ABI and stay live.
    unsafe fn invoke_slice(
        entry: SliceEntry,
        request: &SliceRequest,
        result: *mut SliceResult,
    ) -> (bool, u64) {
        let start = Instant::now();
        let accepted = unsafe { entry(request as *const SliceRequest, result) };
        let elapsed_ns = elapsed_since(start);
        // SAFETY: result is the lent writable slot for this request.
        let ok = accepted == 1 && result_valid(request, unsafe { &*result });
        if !ok {
            write_failure_result(request, result);
        }
        (ok, elapsed_ns)
    }

    // Worker result stop-bit publication (round atomics/stop handles only).
    // Returns whether this result won the first READY-plan service publication
    // for the round. Publication itself is never suppressed: later results and
    // peers still see round.service_stop and the posted shared SERVICE bit.
    // SAFETY: nonzero handles are live atomic-u32 stops for the active round.
    unsafe fn publish_worker_stop_atomics(
        round_ptr: *const RoundState,
        plan_mode: u32,
        request: &SliceRequest,
        result: &SliceResult,
    ) -> bool {
        if round_ptr.is_null() {
            return false;
        }
        // SAFETY: round is live for the active generation; only atomics are
        // written by the worker.
        let round = unsafe { &*round_ptr };
        if (result.stop_requested & URGENT_INGRESS) != 0 || result.exit == CPU_SLICE_EXIT_STOP {
            round.urgent_stop.store(true, Ordering::Release);
            post_stop_bits(round.live_stop, URGENT_INGRESS);
            post_stop_bits(request.stop, URGENT_INGRESS);
        }
        if plan_mode == FK_CPU_FOLLOWUP_READY_LEASE && primary_blocks_ready_followup(result) {
            let first = !round.service_stop.swap(true, Ordering::AcqRel);
            post_stop_bits(round.live_stop, SERVICE_STOP);
            return first;
        }
        false
    }

    // Common primary/early-candidate slice call including stop publication.
    // SAFETY: same ABI and round-borrowed handles as invoke_slice.
    unsafe fn run_worker_slice(
        round_ptr: *const RoundState,
        plan_mode: u32,
        entry: SliceEntry,
        request: &SliceRequest,
        result: *mut SliceResult,
    ) -> WorkerSlice {
        let (ok, elapsed_ns) = unsafe { invoke_slice(entry, request, result) };
        let mut first_service = false;
        if ok {
            // SAFETY: result was accepted and belongs to this round.
            first_service =
                unsafe { publish_worker_stop_atomics(round_ptr, plan_mode, request, &*result) };
        }
        WorkerSlice {
            ok,
            elapsed_ns,
            first_service,
        }
    }

    // Early-switch admission under the selection scope (atomics only); drain,
    // failure and urgent preempt. Shared SERVICE bits are expected for the
    // DirectWake/FirstWait paths, while the round.service_stop equality rejects
    // earlier service or WAIT publications.
    fn worker_switch_allowed(
        round: &RoundState,
        primary_stop: u64,
        service: SwitchService,
    ) -> bool {
        let mask = if service == SwitchService::PureBudget {
            SERVICE_STOP | URGENT_INGRESS
        } else {
            URGENT_INGRESS
        };
        round.initial_submitted.load(Ordering::Acquire)
            && !round.draining.load(Ordering::Acquire)
            && !round.failed.load(Ordering::Acquire)
            && !round.urgent_stop.load(Ordering::Acquire)
            && round.service_stop.load(Ordering::Acquire) == (service == SwitchService::FirstWait)
            && ((stop_requested_bits(round.live_stop) | stop_requested_bits(primary_stop)) & mask)
                == 0
    }

    // Shared direct kernel result envelope (no borrowed Round read). Direct
    // wake and direct WAIT both require a cooperative non-stepping/mixed
    // primary with all four kernel handles nonzero, no fault/interrupt/deferred
    // evidence and no owner replay/retry flags.
    fn direct_kernel_result(request: &SliceRequest, result: &SliceResult) -> bool {
        request.kind == CPU_SLICE_KIND_AARCH64_COOPERATIVE
            && request.flags & MODE3_DISALLOWED_FLAGS == 0
            && result.flags == 0
            && result.fault_vector < 0
            && result.interrupt_vector < 0
            && result.fault_access == 0
            && result.fault_pc == 0
            && result.interrupt_pc == 0
            && result.deferred_interrupts == 0
            && result.deferred_faults == 0
            && result.deferred_mem_hooks == 0
            && result.deferred_logs == 0
            && (result.stop_requested & !SERVICE_STOP) == 0
            && request.kernel_enter != 0
            && request.kernel_task != 0
            && request.kernel_round != 0
            && request.kernel_futex != 0
    }

    // Verified direct guest wake: the primary's own kernel path used the
    // plan's task/futex table and borrowed Round, and that Round recorded at
    // least one futex wake with woken waiters and no parked ticket. Never
    // dereferences kernel_task or kernel_round unless an owned,
    // non-stepping/mixed, non-inline plan gate passed and the request carries
    // nonzero kernel_enter, kernel_task, kernel_round and matching kernel_futex.
    fn result_direct_guest_wake(
        request: &SliceRequest,
        result: &SliceResult,
        plan_source: u64,
    ) -> bool {
        if !direct_kernel_result(request, result)
            || result.exit != CPU_SLICE_EXIT_SERVICE
            || result.status != EMU_STATUS_YIELD
            || request.kernel_futex != plan_source
        {
            return false;
        }
        // SAFETY: caller holds the owned-plan gate; ABI validation guarantees
        // a unique live Round* for an active request with nonzero kernel_enter
        // and nonzero kernel_round, borrowed through terminal Advance.
        let round = unsafe { &*(request.kernel_round as usize as *const crate::vcpu::Round) };
        round.futexes > 0 && round.woken > 0 && round.ticket == 0
    }

    // Validated direct private futex WAIT park result envelope. Does not read
    // kernel_round: callers may use this to decide whether to enter a selector,
    // and only the owned-plan gate may dereference the borrowed Round.
    fn result_direct_guest_wait_request(request: &SliceRequest, result: &SliceResult) -> bool {
        direct_kernel_result(request, result)
            && request.kernel_task == request.task
            && result.exit == CPU_SLICE_EXIT_WAIT
            && result.status == EMU_STATUS_YIELD
            && result.stop_requested == SERVICE_STOP
    }

    // `created` is intentionally unchecked: an already registered key parks
    // with created == 0, while a new key parks with created == 1. READY_LEASE
    // `source` is the Leases handle, so it is never compared with kernel_futex.
    fn direct_guest_wait_round(round: &crate::vcpu::Round) -> bool {
        round.futexes > 0
            && round.ticket > 0
            && round.mask != 0
            && round.address & 3 == 0
            && round.woken == 0
    }

    // Local futex primary eligibility: a pure BUDGET primary uses the strict
    // stop gate, while a SERVICE primary may carry the shared SERVICE_STOP bit
    // only when verified as a direct kernel wake. The owned-plan gate and stop
    // check run before any kernel_round read; the direct-wake helper checks all
    // four kernel handles before dereferencing the borrowed Round.
    fn local_primary_switch_allowed(
        round: &RoundState,
        request: &SliceRequest,
        result: &SliceResult,
        plan_source: u64,
    ) -> bool {
        match result.exit {
            CPU_SLICE_EXIT_BUDGET => {
                worker_switch_allowed(round, request.stop, SwitchService::PureBudget)
                    && result_pure_budget(request, result)
            }
            CPU_SLICE_EXIT_SERVICE => {
                worker_switch_allowed(round, request.stop, SwitchService::DirectWake)
                    && result_direct_guest_wake(request, result, plan_source)
            }
            _ => false,
        }
    }

    // Run at most one owned Ready or local futex candidate inside this tracked
    // job for an initial hosted AArch64 cooperative primary with an eligible
    // plan. Ready leases require a pure BUDGET primary or this primary's first
    // published direct private futex WAIT park; local futex candidates require
    // a pure BUDGET primary or a verified direct guest wake. Anonymous plans,
    // inline lanes and ineligible rounds never read kernel_round or pop a lane
    // notification here.
    // SAFETY: job is worker-owned; its pointers are round-borrowed.
    unsafe fn try_worker_switch(job: &mut LaneJob, lane: u32, first_service: bool) {
        if !job.accepted || job.round.is_null() {
            return;
        }
        // SAFETY: round is live while this tracked job is outstanding.
        let round = unsafe { &*job.round };
        // Reject no-plan/ineligible rounds cheaply before copying the large run.
        let Some(plan) = round.plan else {
            return;
        };
        if !plan.early_switch
            || job.run.kind != 0
            || job.run.continuation_slices != 0
            || job.run.ready_slot != u32::MAX
            || job.run.request.kind != CPU_SLICE_KIND_AARCH64_COOPERATIVE
            || job.run.request.flags & MODE3_DISALLOWED_FLAGS != 0
        {
            return;
        }
        let pinned_cpu = job.run.request.pinned_cpu;
        if pinned_cpu >= 64 {
            return;
        }
        let Some(entry) = job.run.entry else {
            return;
        };
        let primary_run = job.run;
        let primary_elapsed_ns = job.elapsed_ns;
        // SAFETY: primary result is this lane's lent result slot.
        let primary_result = unsafe { &*primary_run.result };
        let candidate = match plan.mode {
            FK_CPU_FOLLOWUP_READY_LEASE => {
                if plan.leases_generation == 0 {
                    return;
                }
                // Select the service gate once without reading kernel_round;
                // the selected activity predicate runs only after the owned gate.
                let service = match primary_result.exit {
                    CPU_SLICE_EXIT_BUDGET => SwitchService::PureBudget,
                    CPU_SLICE_EXIT_WAIT
                        if first_service
                            && result_direct_guest_wait_request(
                                &primary_run.request,
                                primary_result,
                            ) =>
                    {
                        SwitchService::FirstWait
                    }
                    _ => return,
                };
                if !worker_switch_allowed(round, primary_run.request.stop, service) {
                    return;
                }
                // SAFETY: READY_LEASE validation guarantees a live Leases
                // handle in `source` for the active round.
                let leases = unsafe { &*(plan.source as usize as *const crate::leases::Leases) };
                // Leases checks owned mode before the predicate, so anonymous
                // plans never read kernel_round; the same admission gate and
                // selected activity check run once under the Leases lock.
                leases
                    .claim_owned_filtered(
                        plan.leases_generation,
                        pinned_cpu,
                        || {
                            if !worker_switch_allowed(round, primary_run.request.stop, service) {
                                return false;
                            }
                            match service {
                                SwitchService::PureBudget => {
                                    result_pure_budget(&primary_run.request, primary_result)
                                }
                                SwitchService::FirstWait => {
                                    // SAFETY: the selected WAIT envelope verified
                                    // nonzero kernel_enter/kernel_round; ABI
                                    // validation keeps this unique Round* live
                                    // through terminal Advance, and this runs
                                    // only behind the owned Leases gate.
                                    let kernel_round = unsafe {
                                        &*(primary_run.request.kernel_round as usize
                                            as *const crate::vcpu::Round)
                                    };
                                    direct_guest_wait_round(kernel_round)
                                }
                                _ => false,
                            }
                        },
                        |slot, binding| unsafe { ready_candidate_matches(&plan, slot, binding) },
                    )
                    .map(|slot| CandidateStart::ready_lease(slot as u32))
            }
            FK_CPU_FOLLOWUP_LOCAL_FUTEX => {
                // Precheck publication/stop/drain before touching plan.source;
                // inline and ineligible rounds must not dereference the table.
                let service = match primary_result.exit {
                    CPU_SLICE_EXIT_BUDGET => SwitchService::PureBudget,
                    CPU_SLICE_EXIT_SERVICE => SwitchService::DirectWake,
                    _ => return,
                };
                if !worker_switch_allowed(round, primary_run.request.stop, service) {
                    return;
                }
                // SAFETY: LOCAL_FUTEX validated the live table handle.
                let table = unsafe { &*(plan.source as usize as *const crate::futex::Table) };
                // The lanes owned-only path checks owned mode before any
                // eligibility callback or pop, so anonymous plans never read
                // kernel_round; local_primary_switch_allowed rechecks the
                // mode-specific stop/drain gate before pin claim under the plan
                // read lock.
                crate::lanes::take_owned_route(
                    table,
                    pinned_cpu,
                    || {
                        local_primary_switch_allowed(
                            round,
                            &primary_run.request,
                            primary_result,
                            plan.source,
                        )
                    },
                    |ready| unsafe { local_candidate_matches(&plan, ready) },
                )
                .map(|ready| CandidateStart::local_futex(ready.slot as u32, ready.ticket, true))
            }
            _ => return,
        };
        let Some(candidate) = candidate else {
            return;
        };
        let Some(run) = (unsafe {
            candidate_lane_run(
                entry,
                &plan,
                candidate.slot,
                candidate.kind,
                lane,
                pinned_cpu,
                candidate.ticket,
            )
        }) else {
            return; // Immutable Begin-validated envelope cannot fail here.
        };
        let entry_ran = unsafe { claim_candidate_task(&run, candidate.kind, candidate.preclaimed) };
        let candidate_slice = if entry_ran {
            unsafe { run_worker_slice(job.round, job.plan_mode, entry, &run.request, run.result) }
        } else {
            WorkerSlice::default()
        };
        job.run = run;
        job.elapsed_ns = candidate_slice.elapsed_ns;
        job.accepted = candidate_slice.ok;
        job.switch = Some(LaneSwitch {
            primary_elapsed_ns,
            entry_ran,
        });
    }

    fn saturating_add_u64(a: u64, b: u64) -> u64 {
        a.saturating_add(b)
    }

    fn saturating_add_u32(a: u32, b: u32) -> u32 {
        a.saturating_add(b)
    }

    fn clamp_u32(value: u64) -> u32 {
        if value > u32::MAX as u64 {
            u32::MAX
        } else {
            value as u32
        }
    }

    fn round_urgent(pool: &CpuPool) -> bool {
        // SAFETY: owner reads its own round state while workers do not write it.
        let round = unsafe { &*pool.round.get() };
        round.urgent_stop.load(Ordering::Acquire)
            || (stop_requested_bits(round.live_stop) & URGENT_INGRESS) != 0
    }

    fn round_service(pool: &CpuPool) -> bool {
        // SAFETY: owner reads its own round state while workers do not write it.
        let round = unsafe { &*pool.round.get() };
        round.service_stop.load(Ordering::Acquire)
            || (stop_requested_bits(round.live_stop) & SERVICE_STOP) != 0
    }

    fn full_lane_mask(lanes: u32) -> u64 {
        if lanes >= 64 {
            u64::MAX
        } else if lanes == 0 {
            0
        } else {
            (1u64 << lanes) - 1
        }
    }

    fn round_stop_requested(pool: &CpuPool, run: &LaneRun) -> bool {
        // SAFETY: owner reads its own round state while workers do not write it.
        let round = unsafe { &*pool.round.get() };
        let mask = SERVICE_STOP | URGENT_INGRESS;
        if (stop_requested_bits(round.live_stop) & mask) != 0
            || (stop_requested_bits(run.request.stop) & mask) != 0
        {
            return true;
        }
        if round.plan.is_none() && !round.requests.is_null() {
            for lane in 0..round.count as usize {
                if round.active_mask & (1u64 << lane) == 0 {
                    continue;
                }
                // SAFETY: active primary slot within caller-lent requests array;
                // inactive holes may carry an arbitrary non-handle stop value.
                let request = unsafe { &*round.requests.add(lane) };
                if (stop_requested_bits(request.stop) & mask) != 0 {
                    return true;
                }
            }
        }
        false
    }

    fn full_primary_pure_aarch64(round: &RoundState) -> bool {
        if round.requests.is_null() || round.active_mask != full_lane_mask(round.count) {
            return false;
        }
        for lane in 0..round.count as usize {
            // SAFETY: active primary slot within caller-lent requests array.
            let request = unsafe { &*round.requests.add(lane) };
            if request.kind != CPU_SLICE_KIND_AARCH64_COOPERATIVE
                || (request.flags & MODE3_DISALLOWED_FLAGS) != 0
            {
                return false;
            }
        }
        true
    }

    fn mode3_renewal_eligible(
        pool: &CpuPool,
        run: &LaneRun,
        result: &SliceResult,
        urgent: bool,
        all_lanes_outstanding: bool,
    ) -> bool {
        // SAFETY: owner reads its own round state while workers do not write it.
        let round = unsafe { &*pool.round.get() };
        if pool.lanes < 2 || pool.inline_lane_zero || round.plan.is_some() {
            return false;
        }
        if round.count != pool.lanes {
            return false;
        }
        let full = full_lane_mask(round.count);
        if round.active_mask != full || !all_lanes_outstanding {
            return false;
        }
        if round.continuation_limit == 0
            || round.draining.load(Ordering::Acquire)
            || round.failed.load(Ordering::Acquire)
            || round.urgent_stop.load(Ordering::Acquire)
            || round.service_stop.load(Ordering::Acquire)
        {
            return false;
        }
        if urgent || result.consumed_work == 0 || run.kind != 0 {
            return false;
        }
        if !full_primary_pure_aarch64(round) {
            return false;
        }
        if run.request.kind != CPU_SLICE_KIND_AARCH64_COOPERATIVE
            || (run.request.flags & MODE3_DISALLOWED_FLAGS) != 0
        {
            return false;
        }
        if round_stop_requested(pool, run) || round_urgent(pool) || round_service(pool) {
            return false;
        }
        result_pure_budget(&run.request, result)
    }

    fn stop_for_urgent(pool: &CpuPool) {
        // SAFETY: owner mutates only its own round state.
        let round = unsafe { &*pool.round.get() };
        round.urgent_stop.store(true, Ordering::Release);
        post_stop_bits(round.live_stop, URGENT_INGRESS);
    }

    fn stop_for_service(pool: &CpuPool) {
        // SAFETY: owner mutates only its own round state.
        let round = unsafe { &*pool.round.get() };
        round.service_stop.store(true, Ordering::Release);
        post_stop_bits(round.live_stop, SERVICE_STOP);
    }

    fn mark_round_failed(pool: &CpuPool, owner: &OwnerCall<'_>) {
        // SAFETY: owner and workers share round state; `failed` is atomic.
        unsafe {
            (*pool.round.get()).failed.store(true, Ordering::Release);
        }
        if with_stop_trace(owner, |recorder| recorder.is_enabled()) {
            let peer_mask = active_peer_mask(pool, None);
            let remaining = owner.trace_remaining();
            with_stop_trace(owner, |recorder| {
                recorder.observe_failure(
                    None,
                    STOP_TID_NONE,
                    peer_mask,
                    remaining,
                    0,
                    Instant::now(),
                );
            });
        }
    }

    /// Return a raw pointer to one owner-maintained lane record. The owner is
    /// the only writer/reader of these fields; using element pointers avoids
    /// creating a `&mut` to the whole lane array while tracked jobs are active.
    unsafe fn lane_owner(pool: &CpuPool, lane: u32) -> *mut LaneOwnerState {
        unsafe { std::ptr::addr_of_mut!((*pool.owner.get())[lane as usize]) }
    }

    /// Submit one fresh tracked job and return its ticket. Owner state is left
    /// untouched so callers can update their existing single-lane borrow.
    unsafe fn submit_lane_job(pool: &CpuPool, lane: u32, run: LaneRun) -> Option<TrackedTicket> {
        // SAFETY: owner reads its own round state to copy immutable plan mode.
        let plan_mode = unsafe { (*pool.round.get()).plan.map(|plan| plan.mode).unwrap_or(0) };
        let job = LaneJob {
            run,
            round: pool.round.get() as *const RoundState,
            plan_mode,
            elapsed_ns: 0,
            accepted: false,
            switch: None,
        };
        let job_ptr = unsafe { std::ptr::addr_of_mut!((*pool.lanes_job.get())[lane as usize]) };
        unsafe {
            *job_ptr = job;
        }
        pool.pool
            .pool()
            .submit_tracked(lane as usize, job_ptr as usize)
            .ok()
    }

    fn drain_started_jobs(pool: &CpuPool, owner: &OwnerCall<'_>, count: u32) {
        let mut active = 0u64;
        // SAFETY: owner reads lane state after stop request.
        unsafe {
            for lane in 0..count as usize {
                let state = lane_owner(pool, lane as u32);
                if (*state).ticket.is_some() {
                    active |= 1u64 << lane;
                }
            }
            while active != 0 {
                if let Some(completion) = pool.pool.pool().take_any() {
                    let lane = completion.lane();
                    if lane < count && active & (1u64 << lane) != 0 {
                        active &= !(1u64 << lane);
                        let state = lane_owner(pool, lane);
                        (*state).ticket = None;
                        (*state).job = None;
                        owner.trace_ticket_set(lane, false);
                    }
                    continue;
                }
                match pool.pool.pool().wait_any() {
                    Some(completion) => {
                        let lane = completion.lane();
                        if lane < count && active & (1u64 << lane) != 0 {
                            active &= !(1u64 << lane);
                            let state = lane_owner(pool, lane);
                            (*state).ticket = None;
                            (*state).job = None;
                            owner.trace_ticket_set(lane, false);
                        }
                    }
                    None => break,
                }
            }
        }
    }

    fn clear_round(pool: &CpuPool, owner: &OwnerCall<'_>) {
        // SAFETY: owner clears round state only after all tracked jobs ended.
        unsafe {
            let round = &mut *pool.round.get();
            round.requests = std::ptr::null();
            round.results = std::ptr::null_mut();
            round.timings = std::ptr::null_mut();
            round.count = 0;
            round.active_mask = 0;
            round.plan = None;
            round.live_stop = 0;
            round.service_stop.store(false, Ordering::Release);
            round.urgent_stop.store(false, Ordering::Release);
            round.continuation_limit = 0;
            round.failed.store(false, Ordering::Release);
            round.draining.store(false, Ordering::Release);
            round.initial_submitted.store(false, Ordering::Release);
            for lane in 0..MAX_LANES {
                let state = lane_owner(pool, lane);
                (*state).clear();
            }
        }
        owner.trace_reset();
    }

    fn continuation_allowed(
        pool: &CpuPool,
        lane: u32,
        run: &LaneRun,
        result: &SliceResult,
    ) -> bool {
        // SAFETY: owner reads round state between job completions.
        let round = unsafe { &*pool.round.get() };
        if round.continuation_limit == 0
            || round.draining.load(Ordering::Acquire)
            || round.failed.load(Ordering::Acquire)
            || round.urgent_stop.load(Ordering::Acquire)
            || round.service_stop.load(Ordering::Acquire)
            || round_stop_requested(pool, run)
        {
            return false;
        }
        let mut request = run.request;
        request.flags &= !CPU_SLICE_FLAG_LOCAL_FUTEX_RESUME;
        if !result_pure_budget(&request, result) {
            return false;
        }
        if run.continuation_slices >= MAX_CONTINUATION_SLICES {
            return false;
        }
        if run.continuation_work >= round.continuation_limit {
            return false;
        }
        if let Some(deadline) = run.deadline {
            if Instant::now() >= deadline {
                return false;
            }
        }
        let _ = lane;
        true
    }

    fn prepare_continuation(run: &mut LaneRun) {
        run.request.flags &= !CPU_SLICE_FLAG_LOCAL_FUTEX_RESUME;
        if run.continuation_slices == 0 && run.deadline.is_none() {
            run.deadline = Some(Instant::now() + CONTINUATION_HORIZON);
        }
        run.continuation_slices = run.continuation_slices.saturating_add(1);
    }

    unsafe fn finalize_primary(
        pool: &CpuPool,
        lane: u32,
        state: &mut LaneOwnerState,
        run: &LaneRun,
        accepted: bool,
    ) {
        let _ = pool;
        let _ = lane;
        // SAFETY: result/timing pointers belong to this lane's lent buffers.
        unsafe {
            if let Some(result) = run.result.as_mut() {
                if accepted {
                    result.consumed_work = clamp_u32(state.lane_consumed_work);
                }
            }
            if let Some(timing) = run.timing.as_mut() {
                timing.elapsed_ns = state.lane_elapsed_ns;
            }
        }
    }

    unsafe fn retire_candidate(
        pool: &CpuPool,
        owner: &OwnerCall<'_>,
        lane: u32,
        state: &mut LaneOwnerState,
        run: &LaneRun,
        accepted: bool,
    ) -> bool {
        // SAFETY: owner reads round plan and writes caller-owned run storage.
        let round = unsafe { &*pool.round.get() };
        let Some(plan) = round.plan else {
            mark_round_failed(pool, owner);
            return false;
        };
        if state.runs_done >= plan.max_runs {
            mark_round_failed(pool, owner);
            return false;
        }
        let run_index = lane as usize * plan.max_runs as usize + state.runs_done as usize;
        // SAFETY: plan validation covered `count * max_runs` run records.
        unsafe {
            if accepted {
                if let Some(result) = run.result.as_mut() {
                    result.consumed_work = clamp_u32(run.consumed_work as u64);
                }
            }
            *plan.runs.add(run_index) = FkCpuBorrowedRunV1 {
                size: BORROWED_RUN_SIZE as u32,
                lane,
                slot: run.ready_slot,
                kind: run.kind as u32,
                host_thread_id: (*round.timings.add(lane as usize)).host_thread_id,
                reserved: 0,
                ticket: run.ticket,
                elapsed_ns: run.elapsed_ns,
            };
            *plan.run_counts.add(lane as usize) = state.runs_done + 1;
        }
        state.runs_done += 1;
        if run.kind as u32 == FK_CPU_FOLLOWUP_LOCAL_FUTEX {
            state.local_runs_done += 1;
        }
        true
    }

    fn claim_ready_candidate(pool: &CpuPool, pinned_cpu: u32) -> Result<Option<u32>, ()> {
        // SAFETY: owner reads round plan; validation guarantees live handles.
        let round = unsafe { &*pool.round.get() };
        let Some(plan) = round.plan else {
            return Ok(None);
        };
        if pinned_cpu >= 64 {
            return Ok(None);
        }
        // SAFETY: READY_LEASE plan validation guarantees a live Leases handle
        // in `source`; selection holds only its own mutex (no coordinator lock).
        let leases = unsafe { &*(plan.source as usize as *const crate::leases::Leases) };
        let claimed = leases.claim_filtered(plan.leases_generation, pinned_cpu, |slot, binding| {
            let Some(binding) = binding else {
                // Anonymous callbacks keep post-claim corrupt-index errors.
                return true;
            };
            // Reject owned out-of-bounds without consuming so the next best
            // candidate can run.
            unsafe { ready_candidate_matches(&plan, slot, binding) }
        });
        let Some(slot) = claimed else {
            return Ok(None);
        };
        if slot < 0 || slot as u32 >= plan.candidate_count {
            return Err(());
        }
        Ok(Some(slot as u32))
    }

    fn take_local_candidate(pool: &CpuPool, pinned_cpu: u32) -> Result<Option<CandidateStart>, ()> {
        // SAFETY: owner reads round plan; validation guarantees live handles.
        let round = unsafe { &*pool.round.get() };
        let Some(plan) = round.plan else {
            return Ok(None);
        };
        if pinned_cpu >= 64 {
            return Ok(None);
        }
        // SAFETY: LOCAL_FUTEX validated the live table handle.
        let table = unsafe { &*(plan.source as usize as *const crate::futex::Table) };
        let Some(route) = crate::lanes::take_route(
            table,
            pinned_cpu,
            |ready: &crate::lanes::OwnedReady| unsafe { local_candidate_matches(&plan, ready) },
        ) else {
            return Ok(None);
        };
        match route {
            crate::lanes::LocalRoute::Legacy { slot } => {
                if slot < 0 {
                    return Ok(None);
                }
                if slot as u32 >= plan.candidate_count {
                    return Err(());
                }
                // SAFETY: plan validation validated tickets[slot] storage.
                let ticket = unsafe { *plan.tickets.add(slot as usize) };
                Ok(Some(CandidateStart::local_futex(
                    slot as u32,
                    ticket,
                    false,
                )))
            }
            crate::lanes::LocalRoute::Owned(ready) => Ok(Some(CandidateStart::local_futex(
                ready.slot as u32,
                ready.ticket,
                true,
            ))),
        }
    }

    unsafe fn start_candidate_job(
        pool: &CpuPool,
        owner: &OwnerCall<'_>,
        lane: u32,
        state: &mut LaneOwnerState,
        candidate_start: CandidateStart,
    ) -> bool {
        let CandidateStart {
            slot,
            kind,
            ticket,
            preclaimed,
        } = candidate_start;
        // SAFETY: owner reads round plan and writes candidate result slot.
        let round = unsafe { &*pool.round.get() };
        let Some(plan) = round.plan else {
            mark_round_failed(pool, owner);
            return false;
        };
        let Some(run) = (unsafe {
            candidate_lane_run(
                pool.entry,
                &plan,
                slot,
                kind,
                lane,
                state.pinned_cpu,
                ticket,
            )
        }) else {
            mark_round_failed(pool, owner);
            return false;
        };
        if !unsafe { claim_candidate_task(&run, kind, preclaimed) } {
            let _ = unsafe { retire_candidate(pool, owner, lane, state, &run, false) };
            mark_round_failed(pool, owner);
            return false;
        }
        match unsafe { submit_lane_job(pool, lane, run) } {
            Some(ticket) => {
                state.ticket = Some(ticket);
                state.job = Some(run);
                owner.trace_ticket_set(lane, true);
                true
            }
            None => {
                mark_round_failed(pool, owner);
                false
            }
        }
    }

    fn run_inline_if_inline(pool: &CpuPool, lane: u32) -> bool {
        if !pool.inline_lane_zero || lane != 0 {
            return true;
        }
        matches!(pool.pool.run_inline(), Ok(InlineOutcome::Completed))
    }

    unsafe fn process_completion(
        pool: &CpuPool,
        owner: &OwnerCall<'_>,
        completion: crate::resident::pool::TrackedCompletion,
        renewal_opt_in: bool,
    ) {
        let lane = completion.lane();
        if lane >= pool.lanes || lane >= MAX_LANES {
            mark_round_failed(pool, owner);
            return;
        }
        let state_ptr = unsafe { lane_owner(pool, lane) };
        let job_ptr = unsafe { std::ptr::addr_of!((*pool.lanes_job.get())[lane as usize]) };
        // Reject a stale, duplicate or foreign completion before touching a
        // newer submission on this lane. Only a completion whose ticket matches
        // the current owner ticket may retire that owner state.
        // SAFETY: owner reads this lane ticket before mutating owner state.
        if unsafe { (*state_ptr).ticket } != Some(completion.ticket()) {
            mark_round_failed(pool, owner);
            return;
        }
        // Capture the full-cohort condition just before retiring this ticket.
        // Only mode 3 consults it, avoiding extra lane scans on ordinary modes.
        let all_lanes_outstanding =
            renewal_opt_in && started_lane_mask(pool) == full_lane_mask(pool.lanes);
        let state = unsafe { &mut *state_ptr };
        // Preserve the original primary run while the tracked ticket is live;
        // a switched job's descriptor carries only the early candidate.
        let owner_job = state.job.take();
        state.ticket = None;
        owner.trace_ticket_set(lane, false);
        if completion.phase() != CompletionPhase::Completed
            || completion.payload() as *const LaneJob != job_ptr
        {
            record_completion_failure(owner, Some(lane), 0);
            mark_round_failed(pool, owner);
            return;
        }
        // SAFETY: only owner writes this lane descriptor, after completion.
        let job = unsafe { (*pool.lanes_job.get())[lane as usize] };
        let mut run = job.run;
        let elapsed_ns = job.elapsed_ns;
        let accepted_slice = job.accepted;
        // SAFETY: round state and pointers stay live until end.
        let round = unsafe { &*pool.round.get() };
        let plan = round.plan;
        let draining = round.draining.load(Ordering::Acquire);
        if let Some(switch) = job.switch {
            let Some(primary_run) = owner_job else {
                mark_round_failed(pool, owner);
                return;
            };
            state.lane_elapsed_ns =
                saturating_add_u64(state.lane_elapsed_ns, switch.primary_elapsed_ns);
            // SAFETY: saved primary result/timing slots stay lent until end.
            let primary_result = unsafe { &mut *primary_run.result };
            record_result_cause(owner, lane, 0, &primary_run.request, primary_result);
            state.lane_consumed_work = saturating_add_u64(
                state.lane_consumed_work,
                primary_result.consumed_work as u64,
            );
            // SAFETY: original primary pointers remain live until end.
            unsafe {
                finalize_primary(pool, lane, state, &primary_run, true);
            }
            if !switch.entry_ran {
                let run = job.run;
                let _ = unsafe { retire_candidate(pool, owner, lane, state, &run, false) };
                mark_round_failed(pool, owner);
                return;
            }
        }
        if run.kind == 0 {
            state.lane_elapsed_ns = saturating_add_u64(state.lane_elapsed_ns, elapsed_ns);
        } else {
            run.elapsed_ns = saturating_add_u64(run.elapsed_ns, elapsed_ns);
        }
        // SAFETY: result pointer belongs to the completed job's lent slot.
        let result = unsafe { &mut *run.result };
        if !accepted_slice {
            record_completion_failure(owner, Some(lane), result.stop_requested);
            mark_round_failed(pool, owner);
            if run.kind == 0 {
                unsafe {
                    finalize_primary(pool, lane, state, &run, false);
                }
            } else {
                let _ = unsafe { retire_candidate(pool, owner, lane, state, &run, false) };
            }
            return;
        }
        record_result_cause(owner, lane, run.kind, &run.request, result);
        if run.kind == 0 {
            state.lane_consumed_work =
                saturating_add_u64(state.lane_consumed_work, result.consumed_work as u64);
        } else {
            run.consumed_work = saturating_add_u32(run.consumed_work, result.consumed_work);
        }
        if run.continuation_slices > 0 {
            run.continuation_work = run
                .continuation_work
                .saturating_add(result.consumed_work as u64);
        }
        let urgent =
            (result.stop_requested & URGENT_INGRESS) != 0 || result.exit == CPU_SLICE_EXIT_STOP;
        if urgent {
            stop_for_urgent(pool);
        }
        let mut blocks_ready = false;
        if let Some(plan) = plan {
            if plan.mode == FK_CPU_FOLLOWUP_READY_LEASE && primary_blocks_ready_followup(result) {
                blocks_ready = true;
                stop_for_service(pool);
            }
            if plan.mode == FK_CPU_FOLLOWUP_LOCAL_FUTEX
                && run.kind != 0
                && (result.deferred_interrupts != 0 || result.deferred_faults != 0)
            {
                state.local_stop = true;
            }
        }
        if run.kind == 0 {
            // Primary completion: prefer owner-granted ready/local follow-up,
            // then continue ordinary pure BUDGET compute in a fresh tracked
            // job when no other work is available on this lane.
            if draining {
                unsafe {
                    finalize_primary(pool, lane, state, &run, true);
                }
                return;
            }
            let primary_urgent = urgent || round_urgent(pool);
            let mut candidate_started = false;
            if let Some(plan) = plan {
                if !primary_urgent
                    && plan.candidate_count > 0
                    && !round.failed.load(Ordering::Acquire)
                {
                    match plan.mode {
                        FK_CPU_FOLLOWUP_READY_LEASE => {
                            if !round_service(pool) && !primary_blocks_ready_followup(result) {
                                match claim_ready_candidate(pool, state.pinned_cpu) {
                                    Ok(Some(slot)) => {
                                        unsafe {
                                            finalize_primary(pool, lane, state, &run, true);
                                        }
                                        if !unsafe {
                                            start_candidate_job(
                                                pool,
                                                owner,
                                                lane,
                                                state,
                                                CandidateStart::ready_lease(slot),
                                            )
                                        } {
                                            mark_round_failed(pool, owner);
                                        }
                                        candidate_started = true;
                                    }
                                    Ok(None) => {}
                                    Err(()) => {
                                        mark_round_failed(pool, owner);
                                        candidate_started = true;
                                    }
                                }
                            }
                        }
                        FK_CPU_FOLLOWUP_LOCAL_FUTEX if state.local_runs_done < plan.max_runs => {
                            match take_local_candidate(pool, state.pinned_cpu) {
                                Ok(Some(candidate)) => {
                                    unsafe {
                                        finalize_primary(pool, lane, state, &run, true);
                                    }
                                    if !unsafe {
                                        start_candidate_job(pool, owner, lane, state, candidate)
                                    } {
                                        mark_round_failed(pool, owner);
                                    }
                                    candidate_started = true;
                                }
                                Ok(None) => {}
                                Err(()) => {
                                    mark_round_failed(pool, owner);
                                    candidate_started = true;
                                }
                            }
                        }
                        _ => {}
                    }
                }
            }
            if candidate_started {
                let _ = run_inline_if_inline(pool, lane);
                return;
            }
            if renewal_opt_in
                && mode3_renewal_eligible(pool, &run, result, urgent, all_lanes_outstanding)
            {
                // Mode 3 grants exactly one rolling resubmission of this
                // primary target, bypassing legacy slice/work caps and the
                // continuation horizon for this completion only.
                prepare_continuation(&mut run);
                match unsafe { submit_lane_job(pool, lane, run) } {
                    Some(ticket) => {
                        state.ticket = Some(ticket);
                        state.job = Some(run);
                        owner.trace_ticket_set(lane, true);
                        let _ = run_inline_if_inline(pool, lane);
                        return;
                    }
                    None => mark_round_failed(pool, owner),
                }
                unsafe {
                    finalize_primary(pool, lane, state, &run, true);
                }
                return;
            }
            if continuation_allowed(pool, lane, &run, result) {
                prepare_continuation(&mut run);
                match unsafe { submit_lane_job(pool, lane, run) } {
                    Some(ticket) => {
                        state.ticket = Some(ticket);
                        state.job = Some(run);
                        owner.trace_ticket_set(lane, true);
                        let _ = run_inline_if_inline(pool, lane);
                        return;
                    }
                    None => mark_round_failed(pool, owner),
                }
            }
            unsafe {
                finalize_primary(pool, lane, state, &run, true);
            }
            return;
        }

        // Candidate completion.
        let Some(plan) = plan else {
            mark_round_failed(pool, owner);
            return;
        };
        if draining {
            let _ = unsafe { retire_candidate(pool, owner, lane, state, &run, true) };
            return;
        }
        let candidate_kind = run.kind as u32;
        let chain_budget = result.exit == CPU_SLICE_EXIT_BUDGET
            && result.deferred_interrupts == 0
            && result.deferred_faults == 0
            && !urgent
            && !round_urgent(pool)
            && !round.failed.load(Ordering::Acquire)
            && !draining;
        if candidate_kind == FK_CPU_FOLLOWUP_READY_LEASE {
            if !chain_budget || blocks_ready || round_service(pool) {
                let _ = unsafe { retire_candidate(pool, owner, lane, state, &run, true) };
                return;
            }
            if state.runs_done + 2 <= plan.max_runs {
                match claim_ready_candidate(pool, state.pinned_cpu) {
                    Ok(Some(slot)) => {
                        if !unsafe { retire_candidate(pool, owner, lane, state, &run, true) } {
                            mark_round_failed(pool, owner);
                            return;
                        }
                        if !unsafe {
                            start_candidate_job(
                                pool,
                                owner,
                                lane,
                                state,
                                CandidateStart::ready_lease(slot),
                            )
                        } {
                            mark_round_failed(pool, owner);
                        }
                        let _ = run_inline_if_inline(pool, lane);
                        return;
                    }
                    Ok(None) => {}
                    Err(()) => {
                        mark_round_failed(pool, owner);
                        let _ = unsafe { retire_candidate(pool, owner, lane, state, &run, false) };
                        return;
                    }
                }
            }
            if continuation_allowed(pool, lane, &run, result) {
                prepare_continuation(&mut run);
                match unsafe { submit_lane_job(pool, lane, run) } {
                    Some(ticket) => {
                        state.ticket = Some(ticket);
                        state.job = Some(run);
                        owner.trace_ticket_set(lane, true);
                        let _ = run_inline_if_inline(pool, lane);
                        return;
                    }
                    None => mark_round_failed(pool, owner),
                }
            }
            let _ = unsafe { retire_candidate(pool, owner, lane, state, &run, true) };
            return;
        }

        if candidate_kind == FK_CPU_FOLLOWUP_LOCAL_FUTEX {
            // Local futex resume runs a pinned wake batch on the lane: a
            // resumed waiter may immediately re-park in another futex syscall
            // (YIELD/WAIT), which C++ marks with the shared service-stop bit.
            // That normal re-park is not an owner/MM rendezvous, but explicit
            // FAULT/SERVICE exits with zero deferred counts still stop the
            // chain.
            let repark_exit = matches!(
                result.exit,
                CPU_SLICE_EXIT_BUDGET | CPU_SLICE_EXIT_YIELD | CPU_SLICE_EXIT_WAIT
            );
            let local_chain = repark_exit
                && !urgent
                && !round_urgent(pool)
                && !state.local_stop
                && result.deferred_interrupts == 0
                && result.deferred_faults == 0
                && !round.failed.load(Ordering::Acquire);
            if local_chain && state.local_runs_done + 2 <= plan.max_runs {
                match take_local_candidate(pool, state.pinned_cpu) {
                    Ok(Some(candidate)) => {
                        if !unsafe { retire_candidate(pool, owner, lane, state, &run, true) } {
                            mark_round_failed(pool, owner);
                            return;
                        }
                        if !unsafe { start_candidate_job(pool, owner, lane, state, candidate) } {
                            mark_round_failed(pool, owner);
                        }
                        let _ = run_inline_if_inline(pool, lane);
                        return;
                    }
                    Ok(None) => {}
                    Err(()) => {
                        mark_round_failed(pool, owner);
                        let _ = unsafe { retire_candidate(pool, owner, lane, state, &run, true) };
                        return;
                    }
                }
            }
            if local_chain && continuation_allowed(pool, lane, &run, result) {
                prepare_continuation(&mut run);
                match unsafe { submit_lane_job(pool, lane, run) } {
                    Some(ticket) => {
                        state.ticket = Some(ticket);
                        state.job = Some(run);
                        owner.trace_ticket_set(lane, true);
                        let _ = run_inline_if_inline(pool, lane);
                        return;
                    }
                    None => mark_round_failed(pool, owner),
                }
            }
            let _ = unsafe { retire_candidate(pool, owner, lane, state, &run, true) };
        }
    }

    fn started_lane_mask(pool: &CpuPool) -> u64 {
        let mut mask = 0u64;
        // SAFETY: owner alone reads lane owner tickets between native calls.
        unsafe {
            for lane in 0..pool.lanes {
                if (*lane_owner(pool, lane)).ticket.is_some() {
                    mask |= 1u64 << lane;
                }
            }
        }
        mask
    }

    fn clear_lane_tickets(pool: &CpuPool, owner: &OwnerCall<'_>) {
        // SAFETY: called only after the pool has no active tracked job that can
        // still reference a lane job descriptor.
        unsafe {
            for lane in 0..pool.lanes {
                let state = lane_owner(pool, lane);
                (*state).ticket = None;
                (*state).job = None;
            }
        }
        owner.trace_reset();
    }

    unsafe fn fail_missing_inline(pool: &CpuPool, owner: &OwnerCall<'_>) {
        let round = unsafe { &*pool.round.get() };
        if !pool.inline_lane_zero
            || round.active_mask & 1 == 0
            || pool.inline_started.load(Ordering::Acquire)
        {
            return;
        }
        let state = unsafe { lane_owner(pool, 0) };
        if unsafe { (*state).ticket.is_some() } {
            return;
        }
        mark_round_failed(pool, owner);
        // SAFETY: active primary slot zero owns the fixed request/result slots.
        unsafe {
            if !round.requests.is_null() && !round.results.is_null() {
                write_failure_result(&*round.requests, round.results);
            }
            (*state).ticket = None;
            (*state).job = None;
        }
        owner.trace_ticket_set(0, false);
    }

    unsafe fn fail_stuck_inline_lane(pool: &CpuPool, owner: &OwnerCall<'_>) {
        let state = unsafe { lane_owner(pool, 0) };
        // SAFETY: run_inline returned without a running step and no completion
        // was available. Write a terminal failure result and retire owner state
        // rather than spinning on the same lane zero ticket.
        unsafe {
            if let Some(job) = (*state).job {
                if let Some(result) = job.result.as_mut() {
                    write_failure_result(&job.request, result);
                }
            }
            (*state).ticket = None;
            (*state).job = None;
        }
        owner.trace_ticket_set(0, false);
        mark_round_failed(pool, owner);
    }

    unsafe fn inline_step_completion(
        pool: &CpuPool,
        owner: &OwnerCall<'_>,
    ) -> Option<crate::resident::pool::TrackedCompletion> {
        match pool.pool.run_inline() {
            Ok(InlineOutcome::Completed) => match pool.pool.pool().take_any() {
                Some(completion) => Some(completion),
                None => {
                    mark_round_failed(pool, owner);
                    unsafe { fail_stuck_inline_lane(pool, owner) };
                    None
                }
            },
            _ => {
                mark_round_failed(pool, owner);
                if let Some(completion) = pool.pool.pool().take_any() {
                    Some(completion)
                } else {
                    unsafe { fail_stuck_inline_lane(pool, owner) };
                    None
                }
            }
        }
    }

    fn request_urgent_stop(pool: &CpuPool, owner: &OwnerCall<'_>) {
        if with_stop_trace(owner, |recorder| recorder.is_enabled()) {
            // SAFETY: owner reads its own round state and owner-only ticket
            // mirror; workers never access the recorder.
            unsafe {
                let round = &*pool.round.get();
                let remaining_ticket_mask = owner.trace_remaining();
                if round.active_mask != 0 && remaining_ticket_mask != 0 {
                    let observed_stop_bits = (if round.service_stop.load(Ordering::Acquire) {
                        SERVICE_STOP
                    } else {
                        0
                    }) | (if round.urgent_stop.load(Ordering::Acquire) {
                        URGENT_INGRESS
                    } else {
                        0
                    }) | (stop_requested_bits(round.live_stop)
                        & (SERVICE_STOP | URGENT_INGRESS));
                    let observation = StopTraceObservation {
                        cause: StopTraceCause::Mode2,
                        lane: None,
                        logical_tid: STOP_TID_NONE,
                        peer_mask: round.active_mask,
                        remaining_ticket_mask,
                        stop_bits: observed_stop_bits,
                    };
                    with_stop_trace(owner, |recorder| {
                        recorder.observe(observation, Instant::now());
                    });
                }
            }
        }
        // SAFETY: owner mutates round state and posts urgent bits to the
        // caller-lent stop handles for this active generation.
        unsafe {
            let round = &*pool.round.get();
            round.urgent_stop.store(true, Ordering::Release);
            post_stop_bits(round.live_stop, URGENT_INGRESS);
            for lane in 0..pool.lanes {
                let state = lane_owner(pool, lane);
                if let Some(job) = (*state).job {
                    post_stop_bits(job.request.stop, URGENT_INGRESS);
                }
            }
            for lane in 0..round.count as usize {
                if round.active_mask & (1u64 << lane) != 0 {
                    post_stop_bits((*round.requests.add(lane)).stop, URGENT_INGRESS);
                }
            }
        }
    }

    unsafe fn finish_round(pool: &CpuPool, owner: &OwnerCall<'_>, generation: u64) -> i32 {
        let failed = unsafe { (*pool.round.get()).failed.load(Ordering::Acquire) };
        if pool
            .active_generation
            .compare_exchange(generation, 0, Ordering::AcqRel, Ordering::Acquire)
            .is_err()
        {
            return -1;
        }
        if with_stop_trace(owner, |recorder| recorder.is_enabled()) {
            with_stop_trace(owner, |recorder| {
                recorder.finish(generation, failed, Instant::now());
            });
        }
        clear_round(pool, owner);
        pool.inline_started.store(false, Ordering::Release);
        if failed {
            0
        } else {
            1
        }
    }

    unsafe fn advance_once(
        pool: &CpuPool,
        owner: &OwnerCall<'_>,
        generation: u64,
        wait: bool,
        renewal_opt_in: bool,
    ) -> i32 {
        unsafe { fail_missing_inline(pool, owner) };
        if started_lane_mask(pool) == 0 {
            return unsafe { finish_round(pool, owner, generation) };
        }
        let mut completion = pool.pool.pool().take_any();
        if completion.is_none() && pool.inline_lane_zero {
            let pending = unsafe { (*lane_owner(pool, 0)).ticket.is_some() };
            if pending {
                completion = unsafe { inline_step_completion(pool, owner) };
            }
        }
        if completion.is_none() && wait && !pool.inline_lane_zero && started_lane_mask(pool) != 0 {
            // Level-triggered wait for one completion. wait_any returns None
            // only when the pool has left the active states and the completion
            // book has no active tracked job, so no worker can still reference
            // this round's borrowed buffers. Retire stale owner tickets and
            // report terminal failure.
            completion = pool.pool.pool().wait_any();
            if completion.is_none() {
                mark_round_failed(pool, owner);
                clear_lane_tickets(pool, owner);
                return unsafe { finish_round(pool, owner, generation) };
            }
        }
        match completion {
            Some(completion) => {
                unsafe { process_completion(pool, owner, completion, renewal_opt_in) };
                if started_lane_mask(pool) == 0 {
                    unsafe { finish_round(pool, owner, generation) }
                } else {
                    3
                }
            }
            None => {
                if started_lane_mask(pool) == 0 {
                    unsafe { finish_round(pool, owner, generation) }
                } else {
                    2
                }
            }
        }
    }

    unsafe fn advance_drain(pool: &CpuPool, owner: &OwnerCall<'_>, generation: u64) -> i32 {
        let round = unsafe { &*pool.round.get() };
        round.draining.store(true, Ordering::Release);
        unsafe { fail_missing_inline(pool, owner) };
        if started_lane_mask(pool) == 0 {
            return unsafe { finish_round(pool, owner, generation) };
        }
        request_urgent_stop(pool, owner);
        loop {
            while let Some(completion) = pool.pool.pool().take_any() {
                unsafe { process_completion(pool, owner, completion, false) };
            }
            if pool.inline_lane_zero {
                let pending = unsafe { (*lane_owner(pool, 0)).ticket.is_some() };
                if pending {
                    match pool.pool.run_inline() {
                        Ok(InlineOutcome::Completed) => continue,
                        _ => {
                            mark_round_failed(pool, owner);
                            if let Some(completion) = pool.pool.pool().take_any() {
                                unsafe { process_completion(pool, owner, completion, false) };
                            } else {
                                unsafe { fail_stuck_inline_lane(pool, owner) };
                            }
                            continue;
                        }
                    }
                }
            }
            if started_lane_mask(pool) == 0 {
                return unsafe { finish_round(pool, owner, generation) };
            }
            match pool.pool.pool().wait_any() {
                Some(completion) => unsafe { process_completion(pool, owner, completion, false) },
                None => {
                    // wait_any returned None only after the pool left active
                    // states and reported no active tracked job, so no worker
                    // retains the round buffers. Terminal failure is safe.
                    mark_round_failed(pool, owner);
                    clear_lane_tickets(pool, owner);
                    return unsafe { finish_round(pool, owner, generation) };
                }
            }
        }
    }

    #[cfg(test)]
    pub(super) fn test_wait_completion(
        pool: &CpuPool,
    ) -> Option<crate::resident::pool::TrackedCompletion> {
        let deadline = Instant::now() + Duration::from_secs(2);
        loop {
            if let Some(completion) = pool.pool.pool().take_any() {
                return Some(completion);
            }
            if Instant::now() >= deadline {
                return None;
            }
            std::thread::yield_now();
        }
    }

    #[cfg(test)]
    pub(super) fn test_trace_outstanding(pool: &CpuPool) -> u64 {
        let Some(owner) = OwnerCall::enter(pool) else {
            panic!("trace mirror inspection requires the idle single-owner gate");
        };
        owner.trace_remaining()
    }

    #[cfg(test)]
    pub(super) fn test_process_completion(
        pool: &CpuPool,
        completion: crate::resident::pool::TrackedCompletion,
    ) {
        let Some(owner) = OwnerCall::enter(pool) else {
            panic!("test completion requires the idle single-owner gate");
        };
        // SAFETY: test drives one consumed tracked completion on the owner.
        unsafe {
            process_completion(pool, &owner, completion, false);
        }
    }

    #[cfg(test)]
    pub(super) fn test_process_completion_renewing(
        pool: &CpuPool,
        completion: crate::resident::pool::TrackedCompletion,
    ) {
        let Some(owner) = OwnerCall::enter(pool) else {
            panic!("test completion requires the idle single-owner gate");
        };
        // SAFETY: test drives one consumed tracked completion on the owner
        // with mode-3 renewal opted in.
        unsafe {
            process_completion(pool, &owner, completion, true);
        }
    }

    #[cfg(test)]
    pub(super) fn test_expire_lane_deadline(pool: &CpuPool, lane: u32) {
        if lane >= pool.lanes {
            return;
        }
        let expired = Instant::now()
            .checked_sub(Duration::from_secs(1))
            .unwrap_or_else(Instant::now);
        // SAFETY: test calls this only after taking the lane's tracked
        // completion, so its worker has finished and the lane descriptor is
        // not in use until the owner processes the completion.
        unsafe {
            let state = lane_owner(pool, lane);
            if let Some(job) = (*state).job.as_mut() {
                job.deadline = Some(expired);
            }
            (*pool.lanes_job.get())[lane as usize].run.deadline = Some(expired);
        }
    }

    fn lane_handler(lane: u32, step: crate::resident::StepContext) -> crate::resident::StepOutcome {
        if step.payload == 0 {
            return crate::resident::StepOutcome::Failed;
        }
        // SAFETY: only this module submits steps with a pointer to the live
        // pool-owned per-lane LaneJob for the active generation.
        unsafe {
            let job = &mut *(step.payload as *mut LaneJob);
            let Some(entry) = job.run.entry else {
                job.accepted = false;
                return crate::resident::StepOutcome::Complete;
            };
            let slice = run_worker_slice(
                job.round,
                job.plan_mode,
                entry,
                &job.run.request,
                job.run.result,
            );
            job.elapsed_ns = slice.elapsed_ns;
            job.accepted = slice.ok;
            if slice.ok && job.run.kind == 0 {
                try_worker_switch(job, lane, slice.first_service);
            }
        }
        crate::resident::StepOutcome::Complete
    }

    /// Create a Native CPU pool with `total_lanes` logical lanes.
    ///
    /// A single-lane pool keeps lane zero inline on the owner through the
    /// shared worker step engine. A pool with more than one lane starts named
    /// Rust threads for every lane, including lane zero. Returns null when
    /// `entry` is null, `total_lanes` is outside `1..=64`, or thread startup
    /// fails. Startup failure stops and joins every thread already started
    /// before returning.
    ///
    /// `entry` must be a valid process-lifetime function pointer returned by
    /// `FiberCpu_SliceEntryV1(1, 112, 144)`. It must be callable concurrently
    /// for distinct per-lane objects, must not retain borrowed handles, and
    /// must not unwind across the C ABI.
    #[no_mangle]
    pub extern "C" fn fk_cpu_pool_new_v1(
        total_lanes: u32,
        spin_us: u32,
        entry: Option<SliceEntry>,
    ) -> *mut CpuPool {
        let Some(entry) = entry else {
            return std::ptr::null_mut();
        };
        if total_lanes == 0 || total_lanes > MAX_LANES {
            return std::ptr::null_mut();
        }
        let handler: Arc<StepHandler> = Arc::new(lane_handler);
        let inline_lane_zero = total_lanes == 1;
        let pool = if inline_lane_zero {
            NativePool::start_with_first_thread_lane(1, 1, spin_us, THREAD_NAME, handler)
        } else {
            NativePool::start(total_lanes as usize, spin_us, THREAD_NAME, handler)
        };
        let pool = match pool {
            Ok(pool) => pool,
            Err(_) => return std::ptr::null_mut(),
        };
        let mut lane_tokens = [0u32; MAX_LANES as usize];
        if !inline_lane_zero {
            for token in lane_tokens.iter_mut().take(total_lanes as usize) {
                *token = next_lane_token();
            }
        }
        let round = RoundState {
            requests: std::ptr::null(),
            results: std::ptr::null_mut(),
            timings: std::ptr::null_mut(),
            count: 0,
            active_mask: 0,
            plan: None,
            live_stop: 0,
            service_stop: AtomicBool::new(false),
            urgent_stop: AtomicBool::new(false),
            continuation_limit: 0,
            failed: AtomicBool::new(false),
            draining: AtomicBool::new(false),
            initial_submitted: AtomicBool::new(false),
        };
        let owners: [LaneOwnerState; MAX_LANES as usize] =
            std::array::from_fn(|_| LaneOwnerState::empty());
        let jobs = [LaneJob::empty(); MAX_LANES as usize];
        Box::into_raw(Box::new(CpuPool {
            pool,
            lanes: total_lanes,
            entry,
            inline_lane_zero,
            lane_tokens,
            active_generation: AtomicU64::new(0),
            owner_busy: AtomicBool::new(false),
            inline_started: AtomicBool::new(false),
            round: UnsafeCell::new(round),
            owner: UnsafeCell::new(owners),
            lanes_job: UnsafeCell::new(jobs),
            validation: UnsafeCell::new(ValidationScratch::default()),
            stop_trace: UnsafeCell::new(StopTraceRecorder::new()),
            trace_outstanding: UnsafeCell::new(0),
        }))
    }

    unsafe fn begin_round(
        pool: *mut CpuPool,
        requests: *const SliceRequest,
        results: *mut SliceResult,
        timings: *mut FkCpuLaneTimingV1,
        count: u32,
        plan: *const FkCpuPoolFollowupV1,
        continuation_limit: u64,
    ) -> u64 {
        if pool.is_null() || requests.is_null() || results.is_null() || timings.is_null() {
            return 0;
        }
        // SAFETY: caller lends the pool and buffers for this synchronous round.
        let pool = unsafe { &*pool };
        if count == 0 || count != pool.lanes {
            return 0;
        }
        if pool.active_generation.load(Ordering::Acquire) != 0 {
            return 0;
        }
        let Some(owner) = OwnerCall::enter(pool) else {
            return 0;
        };
        if pool.active_generation.load(Ordering::Acquire) != 0 {
            return 0;
        }
        let Some(generation) = next_generation() else {
            return 0;
        };
        // Claim single-owner admission before validating or touching round
        // storage. A losing concurrent begin returns without clearing state.
        if pool
            .active_generation
            .compare_exchange(0, generation, Ordering::AcqRel, Ordering::Acquire)
            .is_err()
        {
            return 0;
        }
        let active_mask = validate_primary_requests(requests, count);
        init_timings(pool, timings, count, active_mask.unwrap_or(0));
        let Some(active_mask) = active_mask else {
            mark_all_failure_results(requests, results, count);
            pool.active_generation.store(0, Ordering::Release);
            return 0;
        };
        let live = if plan.is_null() {
            None
        } else {
            match primary_live_identity(requests, active_mask, count) {
                Ok(value) => value,
                Err(()) => {
                    mark_all_failure_results(requests, results, count);
                    pool.active_generation.store(0, Ordering::Release);
                    return 0;
                }
            }
        };
        let plan_state = if plan.is_null() {
            None
        } else {
            // SAFETY: caller supplies a valid plan record for this call.
            let scratch = unsafe { &mut *pool.validation.get() };
            match validate_plan(
                unsafe { &*plan },
                count,
                requests,
                active_mask,
                live,
                scratch,
            ) {
                Some(state) => Some(state),
                None => {
                    mark_all_failure_results(requests, results, count);
                    pool.active_generation.store(0, Ordering::Release);
                    return 0;
                }
            }
        };
        if let Some(state) = plan_state {
            let required = count as usize * state.max_runs as usize;
            for lane in 0..count as usize {
                // SAFETY: validated run_counts has `count` entries.
                unsafe {
                    *state.run_counts.add(lane) = 0;
                }
            }
            for slot in 0..required {
                // SAFETY: validated run storage covers `count * max_runs`.
                unsafe {
                    *state.runs.add(slot) = FkCpuBorrowedRunV1::default();
                }
            }
        }
        for lane in 0..count as usize {
            if active_mask & (1u64 << lane) == 0 {
                // SAFETY: caller lends `count` request/result slots.
                unsafe {
                    write_failure_result(&*requests.add(lane), results.add(lane));
                }
            }
        }
        clear_round(pool, &owner);
        // SAFETY: no peer is running yet; owner writes the stable round state.
        unsafe {
            std::ptr::write(
                pool.round.get(),
                RoundState {
                    requests,
                    results,
                    timings,
                    count,
                    active_mask,
                    plan: plan_state,
                    live_stop: plan_state.map(|state| state.stop).unwrap_or(0),
                    service_stop: AtomicBool::new(false),
                    urgent_stop: AtomicBool::new(false),
                    continuation_limit,
                    failed: AtomicBool::new(false),
                    draining: AtomicBool::new(false),
                    initial_submitted: AtomicBool::new(false),
                },
            );
            for lane in 0..MAX_LANES {
                let owner = lane_owner(pool, lane);
                (*owner).clear();
            }
            for lane in 0..count as usize {
                if active_mask & (1u64 << lane) != 0 {
                    let request = &*requests.add(lane);
                    let owner = lane_owner(pool, lane as u32);
                    (*owner).pinned_cpu = request.pinned_cpu;
                }
            }
            for lane in 0..MAX_LANES {
                let job = std::ptr::addr_of_mut!((*pool.lanes_job.get())[lane as usize]);
                *job = LaneJob::empty();
            }
        }
        pool.inline_started.store(false, Ordering::Release);

        let mut failed = false;
        let first_lane = usize::from(pool.inline_lane_zero);
        for lane in first_lane..count as usize {
            if active_mask & (1u64 << lane) == 0 {
                continue;
            }
            // SAFETY: validated active primary request/result/timing slots.
            let request = unsafe { *requests.add(lane) };
            let run = LaneRun {
                entry: Some(pool.entry),
                request,
                result: unsafe { results.add(lane) },
                timing: unsafe { timings.add(lane) },
                kind: 0,
                ready_slot: u32::MAX,
                ticket: 0,
                elapsed_ns: 0,
                consumed_work: 0,
                continuation_slices: 0,
                continuation_work: 0,
                deadline: None,
            };
            match unsafe { submit_lane_job(pool, lane as u32, run) } {
                Some(ticket) => {
                    let state = unsafe { lane_owner(pool, lane as u32) };
                    unsafe {
                        (*state).ticket = Some(ticket);
                        (*state).job = Some(run);
                    }
                    owner.trace_ticket_set(lane as u32, true);
                }
                None => failed = true,
            }
        }
        if failed {
            pool.pool.request_stop();
            drain_started_jobs(pool, &owner, count);
            clear_round(pool, &owner);
            pool.active_generation.store(0, Ordering::Release);
            return 0;
        }
        if with_stop_trace(&owner, |recorder| recorder.is_enabled()) {
            with_stop_trace(&owner, |recorder| {
                recorder.begin(generation, active_mask);
            });
        }
        // Release only after every hosted primary submission succeeded. An
        // early completing lane observing false skips the switch and retires
        // through the ordinary owner follow-up path. Inline lane zero is
        // submitted later and keeps this false, so inline never switches.
        if !pool.inline_lane_zero {
            // SAFETY: owner initializes this round state before releasing it.
            unsafe {
                (*pool.round.get())
                    .initial_submitted
                    .store(true, Ordering::Release);
            }
        }
        generation
    }

    /// Begin one independent-retirement split round with an optional owner
    /// continuation grant in consumed-work units (0 disables fresh BUDGET
    /// continuation). One tracked completion may include an initial hosted
    /// primary plus one owned READY_LEASE or LOCAL_FUTEX candidate run by the
    /// worker before Advance; owner handling still finalizes the primary
    /// separately from the candidate's existing accounting.
    ///
    /// # Safety
    /// `pool` must be null or a live pointer returned by `fk_cpu_pool_new_v1`.
    /// The caller must be the single owner: no other begin, inline, advance or
    /// drop may overlap this call, and Begin must observe no active generation.
    /// `requests`, `results` and `timings` must be valid pinned arrays of
    /// `count == pool.lanes` entries and remain live and unchanged until a
    /// subsequent `fk_cpu_pool_advance_v1` returns terminal 0 or 1; the same
    /// lifetime applies to every plan request/result/ticket/run/run-count
    /// array lent through `plan`, and to the linked lease/futex source table.
    /// For every active request (primary or candidate) with nonzero
    /// `kernel_task`, the caller must provide a live Rust `Task*` borrowed for
    /// that same full lifetime through terminal Advance (0/1), including a
    /// primary request with `kernel_enter != 0` and nonzero `kernel_task`. The
    /// borrowed `Task` must stay valid while custom lane callbacks run and
    /// after callbacks return, because owner completion, trace/TID access and
    /// later Advance calls may dereference it after the synchronous CPU entry
    /// call returns. Validation/rejection paths and failed-completion
    /// accounting never dereference an untrusted `kernel_task`; a zero
    /// `kernel_task` is opaque and never dereferenced, though an owned
    /// LOCAL_FUTEX pin still claims its exact parked operation and performs
    /// `Waiting -> Running` with async `Claimed` even when `kernel_task == 0`,
    /// and primary `kernel_task` is already Running and left unchanged.
    /// Any nonzero `stop` value in primary requests, candidate requests or the
    /// plan must be a real live atomic-u32 round-stop handle for that same
    /// lifetime, because lane handlers and advance mode 2 post stop bits to it;
    /// zero is treated as no stop handle. For any active request with
    /// `kernel_enter != 0`, a nonzero `kernel_round` must remain a live Rust
    /// `Round*` for that same lifetime (early owned eligibility and
    /// continuation may inspect its activity after entry returns). Early
    /// switch eligibility never dereferences `kernel_round` for
    /// anonymous/no-plan, stepping/mixed, inline or fake `kernel_enter == 0`
    /// requests; regular continuation and mode 3 may still inspect a live
    /// `Round` for active `kernel_enter != 0` requests without a plan. Early
    /// local futex switching additionally requires nonzero `kernel_task` and
    /// `kernel_enter`/`kernel_round`/matching `kernel_futex`, and reads
    /// `futexes`/`woken`/`ticket` only after owned-plan and stop gating.
    /// Early Ready-plan direct WAIT switching requires a first READY-plan
    /// service publication (`service_stop` swap), all four kernel handles,
    /// `kernel_task == request.task`, and reads `futexes`/`ticket`/`mask`/
    /// `address`/`woken` only after the owned Leases gate.
    #[no_mangle]
    pub unsafe extern "C" fn fk_cpu_pool_begin_v2(
        pool: *mut CpuPool,
        requests: *const SliceRequest,
        results: *mut SliceResult,
        timings: *mut FkCpuLaneTimingV1,
        count: u32,
        plan: *const FkCpuPoolFollowupV1,
        continuation_limit: u64,
    ) -> u64 {
        unsafe {
            begin_round(
                pool,
                requests,
                results,
                timings,
                count,
                plan,
                continuation_limit,
            )
        }
    }

    #[no_mangle]
    pub unsafe extern "C" fn fk_cpu_pool_begin_v1(
        pool: *mut CpuPool,
        requests: *const SliceRequest,
        results: *mut SliceResult,
        timings: *mut FkCpuLaneTimingV1,
        count: u32,
        plan: *const FkCpuPoolFollowupV1,
    ) -> u64 {
        unsafe { begin_round(pool, requests, results, timings, count, plan, 0) }
    }

    #[no_mangle]
    pub unsafe extern "C" fn fk_cpu_pool_inline_v1(pool: *mut CpuPool, generation: u64) -> i32 {
        if pool.is_null() || generation == 0 {
            return 0;
        }
        // SAFETY: caller lends the active pool for this owner call.
        let pool = unsafe { &*pool };
        if pool.active_generation.load(Ordering::Acquire) != generation {
            return 0;
        }
        if !pool.inline_lane_zero {
            return 0;
        }
        let Some(owner) = OwnerCall::enter(pool) else {
            return 0;
        };
        if pool.active_generation.load(Ordering::Acquire) != generation {
            return 0;
        }
        if pool
            .inline_started
            .compare_exchange(false, true, Ordering::AcqRel, Ordering::Acquire)
            .is_err()
        {
            return 0;
        }
        // SAFETY: active round is stable until end.
        let round = unsafe { &*pool.round.get() };
        if round.active_mask & 1 == 0 {
            return 1;
        }
        // SAFETY: active lane zero owns slot zero in the fixed buffers.
        let request = unsafe { *round.requests };
        let run = LaneRun {
            entry: Some(pool.entry),
            request,
            result: round.results,
            timing: round.timings,
            kind: 0,
            ready_slot: u32::MAX,
            ticket: 0,
            elapsed_ns: 0,
            consumed_work: 0,
            continuation_slices: 0,
            continuation_work: 0,
            deadline: None,
        };
        let Some(ticket) = (unsafe { submit_lane_job(pool, 0, run) }) else {
            mark_round_failed(pool, &owner);
            return 0;
        };
        let state = unsafe { lane_owner(pool, 0) };
        unsafe {
            (*state).ticket = Some(ticket);
            (*state).job = Some(run);
        }
        owner.trace_ticket_set(0, true);
        match pool.pool.run_inline() {
            Ok(InlineOutcome::Completed) => {
                // SAFETY: job descriptor is owned by lane zero and finished.
                let accepted = unsafe { (*pool.lanes_job.get())[0].accepted };
                if accepted {
                    1
                } else {
                    0
                }
            }
            _ => {
                mark_round_failed(pool, &owner);
                0
            }
        }
    }

    /// Advance the active native CPU round.
    ///
    /// Return values: -1 rejected (null/invalid mode/wrong generation; no
    /// mutation), 0 drained failed, 1 drained success, 2 pending without
    /// progress, 3 pending after one completed job (which may have resubmitted).
    /// A completed tracked job may include an owned READY_LEASE or LOCAL_FUTEX
    /// candidate the worker ran before this call; the owner finalizes the
    /// saved primary and then applies the ordinary candidate accounting. Only
    /// terminal 0/1 cleanup releases the active generation.
    ///
    /// Mode 0 tries at most one completion nonblocking (hosted pools use
    /// take_any; inline lane zero runs at most one pending step). Mode 1 waits
    /// for one completion via the pool's level wait and handles inline lane
    /// zero. Mode 2 closes fresh admission, requests urgent stop, and drains
    /// every started job without submitting follow-ups or continuations. Mode
    /// 3 waits like mode 1 for one completion and, only for a full hosted SMP
    /// pure AArch64 primary cohort with positive continuation permission and
    /// no service/stop/plan/mixed/i386/stepping/fault activity, permits one
    /// fresh tracked resubmission of that same primary target on the completing
    /// lane beyond the legacy slice/work caps and 2ms continuation horizon.
    /// Mode 3 returns 3 after such a resubmission and grants no extra budget
    /// to later advance calls; when ineligible it falls back to mode 1's
    /// bounded policy. Modes 4 and above are rejected with -1.
    ///
    /// # Safety
    /// `pool` must be a live pointer returned by `fk_cpu_pool_new_v1` and
    /// `generation` its current single-owner active generation; begin, inline,
    /// advance and drop must not overlap. Every request/result/timing array,
    /// plan candidate/run/ticket storage and nonzero `stop` handle lent to
    /// `fk_cpu_pool_begin_v2` must remain live, pinned and unchanged through
    /// the call until terminal 0 or 1 is returned; only terminal 0/1 releases
    /// the generation and ends that borrow. Nonzero stops must be real live
    /// atomic-u32 round-stop handles for that lifetime. Mode 2 requests urgent
    /// stop on every nonzero lent stop handle, drains all started jobs
    /// (including any already claimed early candidate) and reports its result
    /// before returning. `-1` rejects without mutating the active generation.
    #[no_mangle]
    pub unsafe extern "C" fn fk_cpu_pool_advance_v1(
        pool: *mut CpuPool,
        generation: u64,
        mode: u32,
    ) -> i32 {
        if pool.is_null() || generation == 0 || mode > 3 {
            return -1;
        }
        // SAFETY: caller lends the active pool for this owner call.
        let pool = unsafe { &*pool };
        if pool.active_generation.load(Ordering::Acquire) != generation {
            return -1;
        }
        let Some(owner) = OwnerCall::enter(pool) else {
            return -1;
        };
        if pool.active_generation.load(Ordering::Acquire) != generation {
            return -1;
        }
        // SAFETY: active generation is stable under the single-owner guard.
        let round = unsafe { &*pool.round.get() };
        if round.active_mask == 0 {
            return unsafe { finish_round(pool, &owner, generation) };
        }
        unsafe {
            match mode {
                0 => advance_once(pool, &owner, generation, false, false),
                1 => advance_once(pool, &owner, generation, true, false),
                2 => advance_drain(pool, &owner, generation),
                3 => advance_once(pool, &owner, generation, true, true),
                _ => -1,
            }
        }
    }

    /// Test-only compatibility wrapper mapping the former synchronous whole
    /// round end to repeated single-completion advances. It schedules nothing
    /// itself and preserves old test outcomes (1 success, 0 failure/rejected).
    #[cfg(test)]
    #[no_mangle]
    pub unsafe extern "C" fn fk_cpu_pool_end_v1(pool: *mut CpuPool, generation: u64) -> i32 {
        loop {
            // SAFETY: tests own the active generation for this synchronous end.
            match unsafe { fk_cpu_pool_advance_v1(pool, generation, 1) } {
                0 => return 0,
                1 => return 1,
                3 => continue,
                _ => return 0,
            }
        }
    }

    /// Test-only whole-round wrapper over begin/inline/end. Production
    /// dispatch uses the split API directly.
    #[cfg(test)]
    #[no_mangle]
    pub unsafe extern "C" fn fk_cpu_pool_run_v1(
        pool: *mut CpuPool,
        requests: *const SliceRequest,
        results: *mut SliceResult,
        count: u32,
    ) -> i32 {
        if pool.is_null() {
            return 0;
        }
        let mut timings = [FkCpuLaneTimingV1::default(); 64];
        // SAFETY: all buffers live through end; plan is null for this wrapper.
        let generation = unsafe {
            fk_cpu_pool_begin_v1(
                pool,
                requests,
                results,
                timings.as_mut_ptr(),
                count,
                std::ptr::null(),
            )
        };
        if generation == 0 {
            return 0;
        }
        // SAFETY: split round generation is active.
        let inline = if unsafe { (*pool).inline_lane_zero } {
            unsafe { fk_cpu_pool_inline_v1(pool, generation) }
        } else {
            1
        };
        // SAFETY: end always runs after begin, even after inline failure.
        let end = unsafe { fk_cpu_pool_end_v1(pool, generation) };
        if inline == 1 && end == 1 {
            1
        } else {
            0
        }
    }

    /// Enable or disable stop accounting for a pool. Only valid while idle
    /// (`enabled` is 0 or 1). Returns 1 when accepted, 0 when rejected.
    ///
    /// # Safety
    /// `pool` must be null or a live pointer returned by `fk_cpu_pool_new_v1`.
    #[no_mangle]
    pub unsafe extern "C" fn fk_cpu_pool_set_stop_trace_v1(
        pool: *mut CpuPool,
        enabled: u32,
    ) -> i32 {
        if pool.is_null() || enabled > 1 {
            return 0;
        }
        // SAFETY: caller lends a live pool pointer for this synchronous call.
        let pool = unsafe { &*pool };
        let Some(owner) = OwnerCall::enter(pool) else {
            return 0;
        };
        if pool.active_generation.load(Ordering::Acquire) != 0 {
            return 0;
        }
        // SAFETY: owner guard serializes all recorder access.
        let accepted = with_stop_trace(&owner, |recorder| recorder.set_enabled(enabled == 1));
        if accepted {
            // Idle toggle is the only transition point; always clear the
            // owner-only trace mirror so enabling and disabling both start
            // without stale ticket bits regardless of the new enabled state.
            owner.trace_clear_mirror();
            1
        } else {
            0
        }
    }

    /// Copy the current partial snapshot for the active generation or the
    /// last terminal generation. Nonblocking. Returns 1 when a snapshot was
    /// written, 0 for invalid/null/unaligned size or pointer, disabled trace,
    /// stale/foreign generation, or re-entrant/concurrent owner calls without
    /// mutating `out` or the recorded state.
    ///
    /// # Safety
    /// `pool` must be null or a live pointer returned by `fk_cpu_pool_new_v1`.
    /// `out` must be null or point to writable, 8-byte aligned storage of
    /// exactly `size` (80) bytes that is disjoint from `pool`, its recorder
    /// and every live round request/result/timing/plan buffer. The writer
    /// validates all arguments and obtains the owner guard before touching
    /// recorder state or writing `out`.
    #[no_mangle]
    pub unsafe extern "C" fn fk_cpu_pool_stop_trace_v1(
        pool: *mut CpuPool,
        generation: u64,
        out: *mut StopTraceV1,
        size: u32,
    ) -> i32 {
        if pool.is_null()
            || out.is_null()
            || size != STOP_TRACE_SIZE as u32
            || generation == 0
            || !(out as usize).is_multiple_of(std::mem::align_of::<StopTraceV1>())
        {
            return 0;
        }
        // SAFETY: caller lends a live pool pointer for this synchronous call.
        let pool = unsafe { &*pool };
        let Some(owner) = OwnerCall::enter(pool) else {
            return 0;
        };
        // SAFETY: owner guard acquires exclusive single-owner serialization
        // before any recorder access; recorder is untouched outside it.
        let snapshot = with_stop_trace(&owner, |recorder| {
            recorder.snapshot(generation, Instant::now())
        });
        let Some(snapshot) = snapshot else {
            return 0;
        };
        // SAFETY: checked non-null, 8-byte aligned, exact-size and disjoint out
        // pointer above; no recorder access remains.
        unsafe {
            *out = snapshot;
        }
        1
    }

    /// Stop, join every hosted lane thread and release the pool.
    ///
    /// # Safety
    /// `pool` must be null or a pointer returned by `fk_cpu_pool_new_v1` that
    /// has not been dropped and has no active, concurrent or re-entrant round.
    /// Drop joins every started lane thread before returning; no borrowed
    /// request/result/entry state is accessed after join.
    #[no_mangle]
    pub unsafe extern "C" fn fk_cpu_pool_drop_v1(pool: *mut CpuPool) {
        if !pool.is_null() {
            // SAFETY: the pointer originates from Box::into_raw in new_v1.
            unsafe {
                drop(Box::from_raw(pool));
            }
        }
    }
}

#[cfg(all(test, not(target_arch = "wasm32")))]
mod tests {
    use super::native::{
        allocate_generation, fk_cpu_pool_advance_v1, fk_cpu_pool_begin_v1, fk_cpu_pool_begin_v2,
        fk_cpu_pool_drop_v1, fk_cpu_pool_end_v1, fk_cpu_pool_inline_v1, fk_cpu_pool_new_v1,
        fk_cpu_pool_run_v1, fk_cpu_pool_set_stop_trace_v1, fk_cpu_pool_stop_trace_v1,
        test_expire_lane_deadline, test_process_completion, test_process_completion_renewing,
        test_trace_outstanding, test_wait_completion, CpuPool,
    };
    use super::*;
    use crate::resident::stop_trace::{
        StopTraceV1, STOP_LANE_NONE, STOP_PHASE_RUNNING, STOP_PHASE_TERMINAL,
        STOP_REASON_FAULT_REPLAY, STOP_REASON_MODE2, STOP_REASON_NONE, STOP_REASON_NORMAL,
        STOP_REASON_SERVICE, STOP_REASON_URGENT, STOP_REASON_WAIT, STOP_TERMINAL_FAILED,
        STOP_TERMINAL_NONE, STOP_TERMINAL_SUCCESS, STOP_TID_NONE, STOP_TRACE_SIZE,
        STOP_TRACE_VERSION,
    };
    use std::sync::atomic::{
        AtomicBool, AtomicI32, AtomicU32, AtomicU64, AtomicU8, AtomicUsize, Ordering,
    };
    use std::sync::Mutex;
    use std::thread::{self, ThreadId};
    use std::time::{Duration, Instant};

    #[derive(Clone, Copy, Debug, PartialEq, Eq)]
    struct CallRecord {
        lane: u32,
        task: u64,
        pinned_cpu: u32,
        cache_lane: u32,
        lane_count: u32,
        stop: u64,
        flags: u32,
        kind: u32,
        cpu: u64,
        budget: u64,
        dispatch_generation: u64,
        address_space_generation: u64,
        kernel_enter: u64,
        kernel_task: u64,
        kernel_futex: u64,
        kernel_round: u64,
    }

    const CORRUPT_TASK: u8 = 1;
    const CORRUPT_DISPATCH: u8 = 2;
    const CORRUPT_ADDRESS_SPACE: u8 = 3;
    const CORRUPT_LANE: u8 = 4;
    const CORRUPT_PINNED: u8 = 5;
    const CORRUPT_SIZE: u8 = 6;
    const CORRUPT_VERSION: u8 = 7;

    struct TestContext {
        total_arrivals: AtomicUsize,
        arrived: AtomicUsize,
        entered: AtomicU32,
        completed: AtomicU32,
        timed_out: AtomicBool,
        corrupt: AtomicU8,
        reject_lane: AtomicI32,
        defer_lane: AtomicI32,
        defer_until: AtomicU32,
        kernel_check: AtomicBool,
        kernel_ok: AtomicBool,
        extended: AtomicBool,
        exit_override: AtomicI32,
        status_override: AtomicI32,
        result_flags: AtomicU32,
        stop_requested: AtomicU32,
        consumed_work: AtomicU32,
        deferred_interrupts: AtomicU64,
        deferred_faults: AtomicU64,
        gate_lane: AtomicI32,
        gate_mask: AtomicU32,
        gate_open: AtomicBool,
        urgent_after_calls: AtomicU32,
        reentrant_pool: AtomicUsize,
        reentrant_generation: AtomicU64,
        reentrant_result: AtomicI32,
        reentrant_unchanged: AtomicBool,
        reentrant_set_result: AtomicI32,
        concurrent_result: AtomicI32,
        concurrent_unchanged: AtomicBool,
        delay_lane: AtomicI32,
        delay_nanos: AtomicU64,
        observed: Mutex<Vec<CallRecord>>,
        ids: Mutex<Vec<(u32, ThreadId, String)>>,
    }

    impl Default for TestContext {
        fn default() -> Self {
            Self {
                total_arrivals: AtomicUsize::new(0),
                arrived: AtomicUsize::new(0),
                entered: AtomicU32::new(0),
                completed: AtomicU32::new(0),
                timed_out: AtomicBool::new(false),
                corrupt: AtomicU8::new(0),
                reject_lane: AtomicI32::new(-1),
                defer_lane: AtomicI32::new(-1),
                defer_until: AtomicU32::new(0),
                kernel_check: AtomicBool::new(false),
                kernel_ok: AtomicBool::new(false),
                extended: AtomicBool::new(false),
                exit_override: AtomicI32::new(-1),
                status_override: AtomicI32::new(-1),
                result_flags: AtomicU32::new(0),
                stop_requested: AtomicU32::new(0),
                consumed_work: AtomicU32::new(0),
                deferred_interrupts: AtomicU64::new(0),
                deferred_faults: AtomicU64::new(0),
                gate_lane: AtomicI32::new(-1),
                gate_mask: AtomicU32::new(0),
                gate_open: AtomicBool::new(false),
                urgent_after_calls: AtomicU32::new(0),
                reentrant_pool: AtomicUsize::new(0),
                reentrant_generation: AtomicU64::new(0),
                reentrant_result: AtomicI32::new(i32::MIN),
                reentrant_unchanged: AtomicBool::new(false),
                reentrant_set_result: AtomicI32::new(i32::MIN),
                concurrent_result: AtomicI32::new(i32::MIN),
                concurrent_unchanged: AtomicBool::new(false),
                delay_lane: AtomicI32::new(-1),
                delay_nanos: AtomicU64::new(0),
                observed: Mutex::new(Vec::new()),
                ids: Mutex::new(Vec::new()),
            }
        }
    }

    struct FakeEngine {
        context: *const TestContext,
    }

    struct TestSetup {
        context: Box<TestContext>,
        engines: Vec<FakeEngine>,
    }

    impl TestSetup {
        fn new(lanes: usize) -> Self {
            let context = Box::new(TestContext::default());
            let engines = (0..lanes)
                .map(|_| FakeEngine {
                    context: &*context as *const TestContext,
                })
                .collect();
            Self { context, engines }
        }

        fn request(&self, lane: u32, lanes: u32) -> SliceRequest {
            request(lane, lanes, &self.engines[lane as usize])
        }
    }

    fn failure_result(request: &SliceRequest) -> SliceResult {
        SliceResult {
            size: CPU_SLICE_RESULT_SIZE as u32,
            version: CPU_SLICE_ABI_VERSION,
            exit: CPU_SLICE_EXIT_FAILURE,
            status: 0,
            flags: 0,
            fault_vector: -1,
            pc: 0,
            fault_address: 0,
            task: request.task,
            dispatch_generation: request.dispatch_generation,
            address_space_generation: request.address_space_generation,
            lane: request.lane,
            pinned_cpu: request.pinned_cpu,
            stop_requested: 0,
            consumed_work: 0,
            interrupt_vector: -1,
            fault_access: 0,
            fault_pc: 0,
            interrupt_pc: 0,
            deferred_interrupts: 0,
            deferred_faults: 0,
            deferred_mem_hooks: 0,
            deferred_logs: 0,
            i386_claim_request: u64::MAX,
        }
    }

    unsafe extern "C" fn fake_entry(request: *const SliceRequest, result: *mut SliceResult) -> i32 {
        if request.is_null() || result.is_null() {
            return 0;
        }
        // SAFETY: tests point request.cpu at a live per-lane FakeEngine
        // stand-in whose context remains alive for the synchronous call.
        let request = unsafe { &*request };
        let result = unsafe { &mut *result };
        let engine = unsafe { &*(request.cpu as usize as *const FakeEngine) };
        let context = unsafe { &*engine.context };
        let lane = request.lane;
        context.observed.lock().unwrap().push(CallRecord {
            lane,
            task: request.task,
            pinned_cpu: request.pinned_cpu,
            cache_lane: request.cache_lane,
            lane_count: request.lane_count,
            stop: request.stop,
            flags: request.flags,
            kind: request.kind,
            cpu: request.cpu,
            budget: request.budget,
            dispatch_generation: request.dispatch_generation,
            address_space_generation: request.address_space_generation,
            kernel_enter: request.kernel_enter,
            kernel_task: request.kernel_task,
            kernel_futex: request.kernel_futex,
            kernel_round: request.kernel_round,
        });
        let urgent_after = context.urgent_after_calls.load(Ordering::Relaxed);
        if urgent_after > 0 {
            let calls = context
                .observed
                .lock()
                .unwrap()
                .iter()
                .filter(|record| record.lane == lane)
                .count() as u32;
            if calls >= urgent_after {
                context.stop_requested.store(2, Ordering::Relaxed);
            }
        }
        let delay_lane = context.delay_lane.load(Ordering::Relaxed);
        if delay_lane >= 0 && delay_lane == lane as i32 {
            thread::sleep(Duration::from_nanos(
                context.delay_nanos.load(Ordering::Relaxed),
            ));
        }
        let thread = thread::current();
        context.ids.lock().unwrap().push((
            lane,
            thread.id(),
            thread.name().unwrap_or("").to_owned(),
        ));
        context.entered.fetch_or(1u32 << lane, Ordering::SeqCst);
        let gate_lane = context.gate_lane.load(Ordering::Acquire);
        let gated = (gate_lane >= 0 && gate_lane == lane as i32)
            || context.gate_mask.load(Ordering::Acquire) & (1u32 << lane) != 0;
        if gated {
            let deadline = Instant::now() + Duration::from_secs(2);
            while !context.gate_open.load(Ordering::Acquire) {
                if Instant::now() >= deadline {
                    context.timed_out.store(true, Ordering::Release);
                    *result = failure_result(request);
                    return 0;
                }
                thread::yield_now();
            }
        }
        let reentrant_pool = context.reentrant_pool.load(Ordering::Acquire);
        let reentrant_generation = context.reentrant_generation.load(Ordering::Acquire);
        if reentrant_pool != 0 && reentrant_generation != 0 {
            let mut trace = StopTraceV1 {
                size: 0xDEAD_BEEF,
                version: 0xA5A5_5A5A,
                generation: 0x1234_5678,
                ..StopTraceV1::default()
            };
            let sentinel = trace;
            let result = unsafe {
                fk_cpu_pool_stop_trace_v1(
                    reentrant_pool as *mut CpuPool,
                    reentrant_generation,
                    &mut trace,
                    STOP_TRACE_SIZE as u32,
                )
            };
            context.reentrant_result.store(result, Ordering::Release);
            context
                .reentrant_unchanged
                .store(trace == sentinel, Ordering::Release);
            let set_result =
                unsafe { fk_cpu_pool_set_stop_trace_v1(reentrant_pool as *mut CpuPool, 0) };
            context
                .reentrant_set_result
                .store(set_result, Ordering::Release);
            let (concurrent_result, concurrent_unchanged) = std::thread::scope(|scope| {
                scope
                    .spawn(move || {
                        let mut trace = StopTraceV1 {
                            size: 0xDEAD_BEEF,
                            version: 0xA5A5_5A5A,
                            generation: 0x1234_5678,
                            ..StopTraceV1::default()
                        };
                        let sentinel = trace;
                        let result = unsafe {
                            fk_cpu_pool_stop_trace_v1(
                                reentrant_pool as *mut CpuPool,
                                reentrant_generation,
                                &mut trace,
                                STOP_TRACE_SIZE as u32,
                            )
                        };
                        (result, trace == sentinel)
                    })
                    .join()
                    .expect("concurrent snapshot thread")
            });
            context
                .concurrent_result
                .store(concurrent_result, Ordering::Release);
            context
                .concurrent_unchanged
                .store(concurrent_unchanged, Ordering::Release);
        }

        if context.kernel_check.load(Ordering::Acquire) {
            let ok = request.kernel_enter == 0x1111_1111_1111_1111
                && request.kernel_task == 0x2222_2222_2222_2222
                && request.kernel_futex == 0x3333_3333_3333_3333
                && request.kernel_round == 0x4444_4444_4444_4444
                && request.kind == 1
                && request.stop == 0x5555_5555_5555_5555
                && request.budget == 99;
            context.kernel_ok.store(ok, Ordering::Release);
        }

        let total = context.total_arrivals.load(Ordering::Acquire);
        if total > 0 {
            context.arrived.fetch_add(1, Ordering::SeqCst);
            let deadline = Instant::now() + Duration::from_secs(2);
            while context.arrived.load(Ordering::SeqCst) < total {
                if Instant::now() >= deadline {
                    context.timed_out.store(true, Ordering::Release);
                    *result = failure_result(request);
                    return 0;
                }
                thread::yield_now();
            }
        }

        let defer_lane = context.defer_lane.load(Ordering::Acquire);
        if defer_lane >= 0 && defer_lane == lane as i32 {
            let until = context.defer_until.load(Ordering::Acquire);
            let deadline = Instant::now() + Duration::from_secs(2);
            while context.completed.load(Ordering::SeqCst) & until != until {
                if Instant::now() >= deadline {
                    context.timed_out.store(true, Ordering::Release);
                    *result = failure_result(request);
                    return 0;
                }
                thread::yield_now();
            }
        }

        let reject_lane = context.reject_lane.load(Ordering::Acquire);
        if reject_lane >= 0 && reject_lane == lane as i32 {
            *result = failure_result(request);
            return 0;
        }

        let status_override = context.status_override.load(Ordering::Relaxed);
        *result = SliceResult {
            size: CPU_SLICE_RESULT_SIZE as u32,
            version: CPU_SLICE_ABI_VERSION,
            exit: CPU_SLICE_EXIT_BUDGET,
            status: if status_override >= 0 {
                status_override as u32
            } else {
                1
            },
            flags: context.result_flags.load(Ordering::Relaxed),
            fault_vector: -1,
            pc: 0x1000 + lane as u64,
            fault_address: 0,
            task: request.task,
            dispatch_generation: request.dispatch_generation,
            address_space_generation: request.address_space_generation,
            lane: request.lane,
            pinned_cpu: request.pinned_cpu,
            stop_requested: context.stop_requested.load(Ordering::Relaxed),
            consumed_work: context.consumed_work.load(Ordering::Relaxed),
            interrupt_vector: -1,
            fault_access: 0,
            fault_pc: 0,
            interrupt_pc: 0,
            deferred_interrupts: context.deferred_interrupts.load(Ordering::Relaxed),
            deferred_faults: context.deferred_faults.load(Ordering::Relaxed),
            deferred_mem_hooks: 0,
            deferred_logs: 0,
            i386_claim_request: u64::MAX,
        };
        if context.extended.load(Ordering::Relaxed) {
            result.interrupt_vector = 0x40 + lane as i32;
            result.fault_access = 2;
            result.fault_pc = 0x2000 + lane as u64;
            result.interrupt_pc = 0x3000 + lane as u64;
            result.deferred_interrupts = 0x10 + lane as u64;
            result.deferred_faults = 0x20 + lane as u64;
            result.deferred_mem_hooks = 0x30 + lane as u64;
            result.deferred_logs = 0x40 + lane as u64;
            result.i386_claim_request = 0x5000 + lane as u64;
        }
        let exit_override = context.exit_override.load(Ordering::Relaxed);
        if exit_override >= 0 {
            result.exit = exit_override as u32;
        }
        match context.corrupt.load(Ordering::Acquire) {
            CORRUPT_TASK => result.task ^= 1,
            CORRUPT_DISPATCH => result.dispatch_generation ^= 1,
            CORRUPT_ADDRESS_SPACE => result.address_space_generation ^= 1,
            CORRUPT_LANE => result.lane ^= 1,
            CORRUPT_PINNED => result.pinned_cpu ^= 1,
            CORRUPT_SIZE => result.size ^= 8,
            CORRUPT_VERSION => result.version ^= 1,
            _ => {}
        }
        context.completed.fetch_or(1u32 << lane, Ordering::SeqCst);
        1
    }

    fn request(lane: u32, lanes: u32, engine: &FakeEngine) -> SliceRequest {
        SliceRequest {
            size: CPU_SLICE_REQUEST_SIZE as u32,
            version: CPU_SLICE_ABI_VERSION,
            kind: 3,
            flags: 0,
            cpu: engine as *const FakeEngine as usize as u64,
            stop: 0,
            task: 0x100 + lane as u64,
            dispatch_generation: 0x200 + lane as u64,
            address_space_generation: 0x300 + lane as u64,
            budget: 32,
            lane,
            lane_count: lanes,
            cache_lane: lane,
            pinned_cpu: lane,
            kernel_enter: 0,
            kernel_task: 0,
            kernel_futex: 0,
            kernel_round: 0,
        }
    }

    fn new_pool(lanes: u32) -> *mut CpuPool {
        let pool = fk_cpu_pool_new_v1(lanes, 0, Some(fake_entry));
        assert!(!pool.is_null());
        pool
    }

    fn enable_stop_trace(pool: *mut CpuPool) {
        assert_eq!(unsafe { fk_cpu_pool_set_stop_trace_v1(pool, 1) }, 1);
    }

    fn read_stop_trace(pool: *mut CpuPool, generation: u64) -> StopTraceV1 {
        let mut trace = StopTraceV1::default();
        assert_eq!(
            unsafe {
                fk_cpu_pool_stop_trace_v1(pool, generation, &mut trace, STOP_TRACE_SIZE as u32)
            },
            1
        );
        trace
    }

    fn trace_sentinel() -> StopTraceV1 {
        StopTraceV1 {
            size: 0xDEAD_BEEF,
            version: 0xA5A5_5A5A,
            phase: 0x1357_2468,
            reason: 0x2468_1357,
            generation: 0x1234_5678_9ABC_DEF0,
            ..StopTraceV1::default()
        }
    }

    fn held_lane_trace_partial(
        tid: Option<i32>,
        configure: impl FnOnce(&TestSetup),
    ) -> (StopTraceV1, StopTraceV1) {
        let lanes = 2u32;
        let setup = TestSetup::new(lanes as usize);
        let task = tid.map(|tid| TestTask::new_tid(1, tid));
        let pool = new_pool(lanes);
        enable_stop_trace(pool);
        let mut requests = [setup.request(0, lanes), setup.request(1, lanes)];
        requests[0].pinned_cpu = 0;
        requests[1].pinned_cpu = 1;
        if let Some(task) = &task {
            requests[1].kernel_enter = 1;
            requests[1].kernel_round = 0;
            requests[1].kernel_task = task.handle();
        }
        setup.context.gate_lane.store(0, Ordering::Relaxed);
        setup.context.gate_open.store(false, Ordering::Release);
        configure(&setup);
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        let mut guard = ActivePoolGuard::with_gate(pool, &setup.context.gate_open);
        let generation = begin_split(
            pool,
            &requests,
            &mut results,
            &mut timings,
            std::ptr::null(),
        );
        guard.activate(generation);
        assert_ne!(generation, 0);
        bounded_wait(
            || setup.context.entered.load(Ordering::SeqCst) == 0b11,
            "cause lane and held peer enter",
        );
        let deadline = Instant::now() + Duration::from_secs(2);
        let mut advanced = guard.advance(0);
        while advanced == 2 {
            assert!(
                Instant::now() < deadline,
                "lane 1 cause completion was not observed"
            );
            thread::yield_now();
            advanced = guard.advance(0);
        }
        assert_eq!(advanced, 3);
        let partial = read_stop_trace(pool, generation);
        setup.context.gate_open.store(true, Ordering::Release);
        assert_eq!(guard.advance_until_terminal(), 1);
        let terminal = read_stop_trace(pool, generation);
        drop(guard);
        (partial, terminal)
    }

    struct TestTask {
        process: *mut crate::task::Process,
        task: *mut crate::task::Task,
    }

    impl TestTask {
        fn new(status: i32) -> Self {
            Self::new_tid(status, 1)
        }

        fn new_tid(status: i32, tid: i32) -> Self {
            let process = crate::task::fk_process_new();
            // SAFETY: process was just created and is owned by this fixture.
            let task = crate::task::fk_task_new(unsafe { &*process }, tid);
            // SAFETY: task was just created and is owned by this fixture.
            crate::task::fk_task_set_status(unsafe { &*task }, status);
            Self { process, task }
        }

        fn handle(&self) -> u64 {
            self.task as usize as u64
        }

        fn status(&self) -> i32 {
            // SAFETY: the fixture owns the live Task pointer.
            crate::task::fk_task_status(unsafe { &*self.task })
        }
    }

    impl Drop for TestTask {
        fn drop(&mut self) {
            // SAFETY: the fixture owns both allocations exactly once.
            unsafe {
                crate::task::fk_task_drop(self.task);
                crate::task::fk_process_drop(self.process);
            }
        }
    }

    #[repr(C)]
    struct FakeLaneRoute {
        ticket: u64,
        allowed: u64,
        preferred: i32,
        rank: i32,
    }

    macro_rules! followup_plan {
        (
            $mode:expr, $candidate_requests:expr, $candidate_results:expr,
            $max_runs:expr, $run_capacity:expr, $runs:expr, $run_counts:expr,
            $lane_count:expr, $stop:expr, $source:expr, $tickets:expr,
            $leases_generation:expr $(,)?
        ) => {
            FkCpuPoolFollowupV1 {
                size: POOL_FOLLOWUP_SIZE as u32,
                version: CPU_SLICE_ABI_VERSION,
                mode: $mode,
                candidate_count: $candidate_requests.len() as u32,
                requests: $candidate_requests.as_ptr() as usize as u64,
                results: $candidate_results.as_mut_ptr() as usize as u64,
                leases_generation: $leases_generation,
                max_runs: $max_runs,
                run_capacity: $run_capacity,
                runs: $runs.as_mut_ptr() as usize as u64,
                lane_count: $lane_count,
                cache_lane: 0,
                stop: $stop,
                source: $source,
                tickets: $tickets,
                run_counts: $run_counts.as_mut_ptr() as usize as u64,
            }
        };
    }

    fn wait_for_stop_bits(stop: &AtomicU32, bits: u32) {
        let deadline = Instant::now() + Duration::from_secs(2);
        while stop.load(Ordering::Acquire) & bits == 0 {
            assert!(
                Instant::now() < deadline,
                "stop bits {bits:#x} were not observed"
            );
            thread::yield_now();
        }
    }

    fn begin_split(
        pool: *mut CpuPool,
        requests: &[SliceRequest],
        results: &mut [SliceResult],
        timings: &mut [FkCpuLaneTimingV1],
        plan: *const FkCpuPoolFollowupV1,
    ) -> u64 {
        assert_eq!(requests.len(), results.len());
        assert_eq!(requests.len(), timings.len());
        unsafe {
            fk_cpu_pool_begin_v1(
                pool,
                requests.as_ptr(),
                results.as_mut_ptr(),
                timings.as_mut_ptr(),
                requests.len() as u32,
                plan,
            )
        }
    }

    fn run(pool: *mut CpuPool, requests: &[SliceRequest], results: &mut [SliceResult]) -> i32 {
        assert_eq!(requests.len(), results.len());
        unsafe {
            fk_cpu_pool_run_v1(
                pool,
                requests.as_ptr(),
                results.as_mut_ptr(),
                requests.len() as u32,
            )
        }
    }

    #[test]
    fn abi_layout_matches_the_c_header() {
        assert_eq!(std::mem::size_of::<SliceRequest>(), 112);
        assert_eq!(std::mem::size_of::<SliceResult>(), 144);
        assert_eq!(std::mem::offset_of!(SliceRequest, kernel_round), 104);
        assert_eq!(std::mem::offset_of!(SliceResult, stop_requested), 72);
        assert_eq!(std::mem::offset_of!(SliceResult, interrupt_vector), 80);
        assert_eq!(std::mem::offset_of!(SliceResult, fault_access), 84);
        assert_eq!(std::mem::offset_of!(SliceResult, fault_pc), 88);
        assert_eq!(std::mem::offset_of!(SliceResult, interrupt_pc), 96);
        assert_eq!(std::mem::offset_of!(SliceResult, deferred_interrupts), 104);
        assert_eq!(std::mem::offset_of!(SliceResult, deferred_faults), 112);
        assert_eq!(std::mem::offset_of!(SliceResult, deferred_mem_hooks), 120);
        assert_eq!(std::mem::offset_of!(SliceResult, deferred_logs), 128);
        assert_eq!(std::mem::offset_of!(SliceResult, i386_claim_request), 136);
    }

    #[test]
    fn hosted_lanes_run_concurrently_on_distinct_threads_for_two_and_four_lanes() {
        for lanes in [2u32, 4] {
            let setup = TestSetup::new(lanes as usize);
            setup
                .context
                .total_arrivals
                .store(lanes as usize, Ordering::SeqCst);
            let pool = new_pool(lanes);
            let requests: Vec<_> = (0..lanes).map(|lane| setup.request(lane, lanes)).collect();
            let mut results = vec![SliceResult::default(); lanes as usize];
            assert_eq!(run(pool, &requests, &mut results), 1);
            assert!(!setup.context.timed_out.load(Ordering::Acquire));
            let all = (1u32 << lanes) - 1;
            assert_eq!(setup.context.entered.load(Ordering::SeqCst), all);
            assert_eq!(setup.context.completed.load(Ordering::SeqCst), all);
            let caller = thread::current().id();
            let ids = setup.context.ids.lock().unwrap().clone();
            assert_eq!(ids.len(), lanes as usize);
            for lane in 0..lanes {
                let id = ids.iter().find(|(seen, _, _)| *seen == lane).unwrap();
                assert_ne!(id.1, caller);
                assert_eq!(id.2, format!("Podish vCPU {lane}"));
                for earlier in 0..lane {
                    let previous = ids.iter().find(|(seen, _, _)| *seen == earlier).unwrap();
                    assert_ne!(previous.1, id.1);
                }
            }
            for (lane, result) in results.iter().enumerate() {
                let request = &requests[lane];
                assert_eq!(result.size, CPU_SLICE_RESULT_SIZE as u32);
                assert_eq!(result.version, CPU_SLICE_ABI_VERSION);
                assert_eq!(result.exit, CPU_SLICE_EXIT_BUDGET);
                assert_eq!(result.fault_vector, -1);
                assert_eq!(result.pc, 0x1000 + lane as u64);
                assert_eq!(result.task, request.task);
                assert_eq!(result.dispatch_generation, request.dispatch_generation);
                assert_eq!(
                    result.address_space_generation,
                    request.address_space_generation
                );
                assert_eq!(result.lane, request.lane);
                assert_eq!(result.pinned_cpu, request.pinned_cpu);
                assert_eq!(result.interrupt_vector, -1);
                assert_eq!(result.fault_access, 0);
                assert_eq!(result.fault_pc, 0);
                assert_eq!(result.interrupt_pc, 0);
                assert_eq!(result.consumed_work, 0);
                assert_eq!(result.i386_claim_request, u64::MAX);
            }
            unsafe { fk_cpu_pool_drop_v1(pool) };
        }
    }

    #[test]
    fn single_lane_inline_round_runs_on_owner_and_requires_inline_driver() {
        let setup = TestSetup::new(1);
        let pool = new_pool(1);
        let requests = [setup.request(0, 1)];
        let mut results = [SliceResult::default(); 1];
        let mut timings = [FkCpuLaneTimingV1::default(); 1];
        timings[0].host_thread_id = 0x1234_5678;
        let generation = begin_split(
            pool,
            &requests,
            &mut results,
            &mut timings,
            std::ptr::null(),
        );
        assert_ne!(generation, 0);
        assert_eq!(setup.context.entered.load(Ordering::SeqCst), 0);
        assert_eq!(
            unsafe { fk_cpu_pool_inline_v1(pool, generation.wrapping_add(99)) },
            0
        );
        assert_eq!(unsafe { fk_cpu_pool_inline_v1(pool, generation) }, 1);
        assert_eq!(setup.context.entered.load(Ordering::SeqCst), 1);
        assert_eq!(unsafe { fk_cpu_pool_inline_v1(pool, generation) }, 0);
        assert_eq!(
            unsafe { fk_cpu_pool_end_v1(pool, generation.wrapping_add(99)) },
            0
        );
        assert_eq!(unsafe { fk_cpu_pool_end_v1(pool, generation) }, 1);
        assert_eq!(unsafe { fk_cpu_pool_end_v1(pool, generation) }, 0);
        assert_eq!(setup.context.completed.load(Ordering::SeqCst), 1);
        assert_eq!(results[0].exit, CPU_SLICE_EXIT_BUDGET);
        assert_eq!(results[0].pc, 0x1000);
        assert_eq!(timings[0].host_thread_id, 0x1234_5678);
        assert!(timings[0].elapsed_ns > 0);
        let ids = setup.context.ids.lock().unwrap().clone();
        assert_eq!(ids.len(), 1);
        assert_eq!(ids[0].0, 0);
        assert_eq!(ids[0].1, thread::current().id());
        assert_ne!(ids[0].2, "Podish vCPU 0");

        setup.context.reject_lane.store(0, Ordering::Relaxed);
        let mut failed_results = [SliceResult::default(); 1];
        let mut failed_timings = [FkCpuLaneTimingV1::default(); 1];
        let failed = begin_split(
            pool,
            &requests,
            &mut failed_results,
            &mut failed_timings,
            std::ptr::null(),
        );
        assert_ne!(failed, 0);
        assert_eq!(unsafe { fk_cpu_pool_inline_v1(pool, failed) }, 0);
        assert_eq!(unsafe { fk_cpu_pool_end_v1(pool, failed) }, 0);
        assert_eq!(failed_results[0].exit, CPU_SLICE_EXIT_FAILURE);
        setup.context.reject_lane.store(-1, Ordering::Relaxed);
        let mut retry_results = [SliceResult::default(); 1];
        let mut retry_timings = [FkCpuLaneTimingV1::default(); 1];
        let retry = begin_split(
            pool,
            &requests,
            &mut retry_results,
            &mut retry_timings,
            std::ptr::null(),
        );
        assert_ne!(retry, 0);
        assert_eq!(unsafe { fk_cpu_pool_inline_v1(pool, retry) }, 1);
        assert_eq!(unsafe { fk_cpu_pool_end_v1(pool, retry) }, 1);
        assert_eq!(retry_results[0].exit, CPU_SLICE_EXIT_BUDGET);
        unsafe { fk_cpu_pool_drop_v1(pool) };
    }

    #[test]
    fn hosted_pool_rejects_inline_and_repeats_rounds_with_stable_threads() {
        for lanes in [2u32, 4] {
            let setup = TestSetup::new(lanes as usize);
            let pool = new_pool(lanes);
            let requests: Vec<_> = (0..lanes).map(|lane| setup.request(lane, lanes)).collect();
            let all = (1u32 << lanes) - 1;
            let mut expected_ids = Vec::new();
            let mut expected_tokens = Vec::new();
            for round in 0..6 {
                setup.context.entered.store(0, Ordering::SeqCst);
                setup.context.completed.store(0, Ordering::SeqCst);
                setup.context.ids.lock().unwrap().clear();
                let mut results = vec![SliceResult::default(); lanes as usize];
                let mut timings = vec![FkCpuLaneTimingV1::default(); lanes as usize];
                timings[0].host_thread_id = 0x1234_0000 + round;
                let generation = begin_split(
                    pool,
                    &requests,
                    &mut results,
                    &mut timings,
                    std::ptr::null(),
                );
                assert_ne!(generation, 0, "lanes={lanes} round={round}");
                assert_eq!(
                    unsafe { fk_cpu_pool_inline_v1(pool, generation) },
                    0,
                    "SMP inline must be rejected"
                );
                assert_eq!(unsafe { fk_cpu_pool_end_v1(pool, generation) }, 1);
                assert_eq!(setup.context.entered.load(Ordering::SeqCst), all);
                assert_eq!(setup.context.completed.load(Ordering::SeqCst), all);
                let ids = setup.context.ids.lock().unwrap().clone();
                let round_ids: Vec<_> = (0..lanes)
                    .map(|lane| {
                        let item = ids.iter().find(|(seen, _, _)| *seen == lane).unwrap();
                        (item.1, item.2.clone())
                    })
                    .collect();
                let tokens: Vec<_> = (0..lanes as usize)
                    .map(|lane| {
                        assert_eq!(timings[lane].size, LANE_TIMING_SIZE as u32);
                        assert_eq!(timings[lane].lane, lane as u32);
                        assert_ne!(timings[lane].host_thread_id, 0);
                        assert!(timings[lane].elapsed_ns > 0);
                        timings[lane].host_thread_id
                    })
                    .collect();
                for (lane, item) in round_ids.iter().enumerate() {
                    assert_eq!(item.1, format!("Podish vCPU {lane}"));
                }
                for first in 0..lanes as usize {
                    assert_ne!(round_ids[first].0, thread::current().id());
                    assert_ne!(tokens[first], 0x1234_0000 + round);
                    for second in first + 1..lanes as usize {
                        assert_ne!(round_ids[first].0, round_ids[second].0);
                        assert_ne!(tokens[first], tokens[second]);
                    }
                }
                if round == 0 {
                    expected_ids = round_ids;
                    expected_tokens = tokens;
                } else {
                    assert_eq!(round_ids, expected_ids);
                    assert_eq!(tokens, expected_tokens);
                }
            }
            setup.context.reject_lane.store(0, Ordering::Relaxed);
            let mut failed_results = vec![SliceResult::default(); lanes as usize];
            let mut failed_timings = vec![FkCpuLaneTimingV1::default(); lanes as usize];
            let failed = begin_split(
                pool,
                &requests,
                &mut failed_results,
                &mut failed_timings,
                std::ptr::null(),
            );
            assert_ne!(failed, 0);
            assert_eq!(unsafe { fk_cpu_pool_end_v1(pool, failed) }, 0);
            assert_eq!(failed_results[0].exit, CPU_SLICE_EXIT_FAILURE);
            for result in failed_results.iter().skip(1) {
                assert_eq!(result.exit, CPU_SLICE_EXIT_BUDGET);
            }
            setup.context.reject_lane.store(-1, Ordering::Relaxed);
            let mut results = vec![SliceResult::default(); lanes as usize];
            let mut timings = vec![FkCpuLaneTimingV1::default(); lanes as usize];
            let generation = begin_split(
                pool,
                &requests,
                &mut results,
                &mut timings,
                std::ptr::null(),
            );
            assert_ne!(generation, 0);
            assert_eq!(unsafe { fk_cpu_pool_end_v1(pool, generation) }, 1);
            unsafe { fk_cpu_pool_drop_v1(pool) };
        }
    }

    #[test]
    fn null_arguments_holes_and_count_mismatches_are_handled() {
        assert!(fk_cpu_pool_new_v1(0, 0, Some(fake_entry)).is_null());
        assert!(fk_cpu_pool_new_v1(65, 0, Some(fake_entry)).is_null());
        assert!(fk_cpu_pool_new_v1(2, 0, None).is_null());

        let pool = new_pool(4);
        let setup = TestSetup::new(4);
        let mut requests: Vec<_> = (0..4).map(|lane| setup.request(lane, 4)).collect();
        requests[0] = SliceRequest::default();
        requests[2] = SliceRequest::default();
        let mut results = vec![SliceResult::default(); 4];
        assert_eq!(
            unsafe {
                fk_cpu_pool_run_v1(
                    std::ptr::null_mut(),
                    requests.as_ptr(),
                    results.as_mut_ptr(),
                    4,
                )
            },
            0
        );
        assert_eq!(
            unsafe { fk_cpu_pool_run_v1(pool, std::ptr::null(), results.as_mut_ptr(), 4) },
            0
        );
        assert_eq!(
            unsafe { fk_cpu_pool_run_v1(pool, requests.as_ptr(), std::ptr::null_mut(), 4) },
            0
        );
        assert_eq!(run(pool, &requests[..0], &mut results[..0]), 0);
        assert_eq!(run(pool, &requests[..3], &mut results[..3]), 0);
        assert_eq!(
            unsafe { fk_cpu_pool_run_v1(pool, requests.as_ptr(), results.as_mut_ptr(), 5) },
            0
        );

        assert_eq!(run(pool, &requests, &mut results), 1);
        assert!(!setup.context.timed_out.load(Ordering::Acquire));
        assert_eq!(setup.context.entered.load(Ordering::SeqCst), 0b1010);
        assert_eq!(setup.context.completed.load(Ordering::SeqCst), 0b1010);
        for lane in [0usize, 2] {
            let result = &results[lane];
            assert_eq!(result.size, CPU_SLICE_RESULT_SIZE as u32);
            assert_eq!(result.version, CPU_SLICE_ABI_VERSION);
            assert_eq!(result.exit, CPU_SLICE_EXIT_FAILURE);
            assert_eq!(result.fault_vector, -1);
            assert_eq!(result.interrupt_vector, -1);
            assert_eq!(result.fault_access, 0);
            assert_eq!(result.fault_pc, 0);
            assert_eq!(result.interrupt_pc, 0);
            assert_eq!(result.consumed_work, 0);
            assert_eq!(result.deferred_interrupts, 0);
            assert_eq!(result.deferred_faults, 0);
            assert_eq!(result.deferred_mem_hooks, 0);
            assert_eq!(result.deferred_logs, 0);
            assert_eq!(result.i386_claim_request, u64::MAX);
            assert_eq!(result.task, requests[lane].task);
            assert_eq!(
                result.dispatch_generation,
                requests[lane].dispatch_generation
            );
            assert_eq!(
                result.address_space_generation,
                requests[lane].address_space_generation
            );
            assert_eq!(result.lane, requests[lane].lane);
            assert_eq!(result.pinned_cpu, requests[lane].pinned_cpu);
        }
        for lane in [1usize, 3] {
            assert_eq!(results[lane].pc, 0x1000 + lane as u64);
        }
        unsafe { fk_cpu_pool_drop_v1(pool) };

        let all_holes_pool = new_pool(2);
        let holes = [SliceRequest::default(), SliceRequest::default()];
        let mut hole_results = [SliceResult::default(); 2];
        assert_eq!(run(all_holes_pool, &holes, &mut hole_results), 1);
        for result in &hole_results {
            assert_eq!(result.exit, CPU_SLICE_EXIT_FAILURE);
            assert_eq!(result.fault_vector, -1);
            assert_eq!(result.interrupt_vector, -1);
            assert_eq!(result.i386_claim_request, u64::MAX);
        }
        unsafe { fk_cpu_pool_drop_v1(all_holes_pool) };
    }

    #[test]
    fn rejects_invalid_request_lane_or_abi_shape_without_dispatch() {
        let pool = new_pool(2);
        let setup = TestSetup::new(2);
        let mut requests = [setup.request(0, 2), setup.request(1, 2)];
        let mut results = [SliceResult::default(); 2];

        requests[0].lane = 1;
        assert_eq!(run(pool, &requests, &mut results), 0);
        assert_eq!(setup.context.entered.load(Ordering::SeqCst), 0);

        requests[0] = setup.request(0, 2);
        requests[1].size -= 8;
        assert_eq!(run(pool, &requests, &mut results), 0);
        assert_eq!(setup.context.entered.load(Ordering::SeqCst), 0);

        requests[1] = setup.request(1, 2);
        requests[1].version = 2;
        assert_eq!(run(pool, &requests, &mut results), 0);
        assert_eq!(setup.context.entered.load(Ordering::SeqCst), 0);

        requests[1] = setup.request(1, 2);
        assert_eq!(run(pool, &requests, &mut results), 1);
        assert_eq!(setup.context.entered.load(Ordering::SeqCst), 0b11);
        unsafe { fk_cpu_pool_drop_v1(pool) };
    }

    #[test]
    fn rejects_lane_count_duplicates_and_kernel_round_aliases_before_dispatch() {
        let lanes = 2u32;
        let pool = new_pool(lanes);
        let setup = TestSetup::new(lanes as usize);
        let base = [setup.request(0, lanes), setup.request(1, lanes)];
        macro_rules! rejected {
            ($requests:expr, $label:expr) => {{
                let mut results = [SliceResult::default(); 2];
                assert_eq!(run(pool, &$requests, &mut results), 0, $label);
                assert_eq!(
                    setup.context.entered.load(Ordering::SeqCst),
                    0,
                    "{} dispatched an entry",
                    $label
                );
            }};
        }

        let mut changed = base;
        changed[0].lane_count = 3;
        rejected!(changed, "lane_count mismatch");

        let mut changed = base;
        changed[1].task = changed[0].task;
        rejected!(changed, "duplicate task identity");

        let mut changed = base;
        changed[1].cpu = changed[0].cpu;
        rejected!(changed, "duplicate cpu pointer");

        let mut changed = base;
        changed[0].kernel_round = 0x4444;
        changed[1].kernel_round = 0x4444;
        rejected!(changed, "duplicate kernel_round");

        let mut changed = base;
        changed[1].kernel_round = changed[0].cpu;
        rejected!(changed, "kernel_round aliases peer cpu");

        let mut changed = base;
        changed[0].kernel_round = changed[0].cpu;
        rejected!(changed, "kernel_round aliases own cpu");

        let mut changed = base;
        changed[0].stop = 0x5555;
        changed[1].kernel_round = 0x5555;
        rejected!(changed, "kernel_round aliases stop");

        let mut changed = base;
        changed[0].kernel_task = 0x6666;
        changed[1].kernel_round = 0x6666;
        rejected!(changed, "kernel_round aliases kernel task");

        let mut changed = base;
        changed[0].kernel_futex = 0x7777;
        changed[1].kernel_round = 0x7777;
        rejected!(changed, "kernel_round aliases kernel futex");

        let mut valid = base;
        valid[0].kernel_round = 0x1111;
        valid[1].kernel_round = 0x2222;
        let mut results = [SliceResult::default(); 2];
        assert_eq!(run(pool, &valid, &mut results), 1);
        assert_eq!(setup.context.entered.load(Ordering::SeqCst), 0b11);
        unsafe { fk_cpu_pool_drop_v1(pool) };
    }

    #[test]
    fn validates_echoed_lane_task_and_generations() {
        let pool = new_pool(2);
        let setup = TestSetup::new(2);
        let requests = [setup.request(0, 2), setup.request(1, 2)];
        for corrupt in [
            CORRUPT_TASK,
            CORRUPT_DISPATCH,
            CORRUPT_ADDRESS_SPACE,
            CORRUPT_LANE,
            CORRUPT_PINNED,
            CORRUPT_SIZE,
            CORRUPT_VERSION,
        ] {
            setup.context.corrupt.store(corrupt, Ordering::Relaxed);
            let mut results = [SliceResult::default(); 2];
            assert_eq!(
                run(pool, &requests, &mut results),
                0,
                "corruption {corrupt}"
            );
        }
        setup.context.corrupt.store(0, Ordering::Relaxed);
        let mut results = [SliceResult::default(); 2];
        assert_eq!(run(pool, &requests, &mut results), 1);
        assert_eq!(results[0].pc, 0x1000);
        assert_eq!(results[1].pc, 0x1001);
        unsafe { fk_cpu_pool_drop_v1(pool) };
    }

    #[test]
    fn failure_waits_for_started_peers_and_preserves_pool_reuse() {
        let lanes = 3u32;
        let pool = new_pool(lanes);
        let setup = TestSetup::new(lanes as usize);
        setup.context.reject_lane.store(1, Ordering::Relaxed);
        setup.context.defer_lane.store(2, Ordering::Relaxed);
        setup.context.defer_until.store(1, Ordering::Relaxed);
        let requests: Vec<_> = (0..lanes).map(|lane| setup.request(lane, lanes)).collect();
        let mut results = vec![SliceResult::default(); lanes as usize];
        assert_eq!(run(pool, &requests, &mut results), 0);
        assert!(!setup.context.timed_out.load(Ordering::Acquire));
        assert_eq!(setup.context.entered.load(Ordering::SeqCst), 0b111);
        assert_eq!(
            setup.context.completed.load(Ordering::SeqCst) & 0b101,
            0b101
        );
        assert_eq!(results[2].pc, 0x1002);
        assert_eq!(results[1].exit, CPU_SLICE_EXIT_FAILURE);

        let good = TestSetup::new(lanes as usize);
        let good_requests: Vec<_> = (0..lanes).map(|lane| good.request(lane, lanes)).collect();
        let mut good_results = vec![SliceResult::default(); lanes as usize];
        assert_eq!(run(pool, &good_requests, &mut good_results), 1);
        assert_eq!(good.context.entered.load(Ordering::SeqCst), 0b111);
        assert_eq!(good.context.completed.load(Ordering::SeqCst), 0b111);
        for (lane, result) in good_results.iter().enumerate() {
            assert_eq!(result.pc, 0x1000 + lane as u64);
        }
        unsafe { fk_cpu_pool_drop_v1(pool) };
    }

    #[test]
    fn accepts_typed_exits_and_forwards_extended_result_fields() {
        let pool = new_pool(2);
        let setup = TestSetup::new(2);
        setup.context.extended.store(true, Ordering::Relaxed);
        setup.context.consumed_work.store(777, Ordering::Relaxed);
        let requests = [setup.request(0, 2), setup.request(1, 2)];
        for exit in [
            CPU_SLICE_EXIT_BUDGET,
            CPU_SLICE_EXIT_YIELD,
            CPU_SLICE_EXIT_FAULT,
            CPU_SLICE_EXIT_SERVICE,
            CPU_SLICE_EXIT_WAIT,
            CPU_SLICE_EXIT_STOP,
        ] {
            setup
                .context
                .exit_override
                .store(exit as i32, Ordering::Relaxed);
            let mut results = [SliceResult::default(); 2];
            assert_eq!(run(pool, &requests, &mut results), 1, "exit {exit}");
            for (lane, result) in results.iter().enumerate() {
                assert_eq!(result.exit, exit);
                assert_eq!(result.interrupt_vector, 0x40 + lane as i32);
                assert_eq!(result.fault_access, 2);
                assert_eq!(result.fault_pc, 0x2000 + lane as u64);
                assert_eq!(result.interrupt_pc, 0x3000 + lane as u64);
                assert_eq!(result.deferred_interrupts, 0x10 + lane as u64);
                assert_eq!(result.deferred_faults, 0x20 + lane as u64);
                assert_eq!(result.deferred_mem_hooks, 0x30 + lane as u64);
                assert_eq!(result.deferred_logs, 0x40 + lane as u64);
                assert_eq!(result.consumed_work, 777);
                assert_eq!(result.i386_claim_request, 0x5000 + lane as u64);
            }
        }
        for invalid in [CPU_SLICE_EXIT_FAILURE, CPU_SLICE_EXIT_STOP + 1, 99, 1000] {
            setup
                .context
                .exit_override
                .store(invalid as i32, Ordering::Relaxed);
            let mut results = [SliceResult::default(); 2];
            assert_eq!(
                run(pool, &requests, &mut results),
                0,
                "invalid exit {invalid}"
            );
        }
        setup.context.exit_override.store(-1, Ordering::Relaxed);
        setup.context.consumed_work.store(0, Ordering::Relaxed);
        let mut results = [SliceResult::default(); 2];
        assert_eq!(run(pool, &requests, &mut results), 1);
        assert_eq!(results[0].exit, CPU_SLICE_EXIT_BUDGET);
        unsafe { fk_cpu_pool_drop_v1(pool) };
    }

    #[test]
    fn forwards_kernel_round_and_request_fields() {
        let pool = new_pool(2);
        let setup = TestSetup::new(2);
        setup.context.kernel_check.store(true, Ordering::Relaxed);
        let mut request = setup.request(0, 2);
        request.kind = 1;
        request.stop = 0x5555_5555_5555_5555;
        request.budget = 99;
        request.kernel_enter = 0x1111_1111_1111_1111;
        request.kernel_task = 0x2222_2222_2222_2222;
        request.kernel_futex = 0x3333_3333_3333_3333;
        request.kernel_round = 0x4444_4444_4444_4444;
        let requests = [request, SliceRequest::default()];
        let mut results = [SliceResult::default(); 2];
        assert_eq!(run(pool, &requests, &mut results), 1);
        assert!(setup.context.kernel_ok.load(Ordering::Acquire));
        assert_eq!(setup.context.entered.load(Ordering::SeqCst) & 0b1, 0b1);
        assert_eq!(results[1].exit, CPU_SLICE_EXIT_FAILURE);
        unsafe { fk_cpu_pool_drop_v1(pool) };
    }

    #[test]
    fn split_hosted_lane_zero_generations_timing_and_mixed_owner() {
        let lanes = 3u32;
        let setup = TestSetup::new(lanes as usize);
        let pool = new_pool(lanes);
        let requests: Vec<_> = (0..lanes).map(|lane| setup.request(lane, lanes)).collect();
        let mut results = vec![SliceResult::default(); lanes as usize];
        let mut timings = [FkCpuLaneTimingV1::default(); 3];
        timings[0].host_thread_id = 0x1234_5678;

        let generation = begin_split(
            pool,
            &requests,
            &mut results,
            &mut timings,
            std::ptr::null(),
        );
        assert_ne!(generation, 0);
        assert_eq!(
            begin_split(
                pool,
                &requests,
                &mut results,
                &mut timings,
                std::ptr::null()
            ),
            0
        );
        assert_eq!(
            unsafe { fk_cpu_pool_inline_v1(pool, generation.wrapping_add(99)) },
            0
        );
        assert_eq!(unsafe { fk_cpu_pool_inline_v1(pool, generation) }, 0);
        assert_eq!(
            unsafe { fk_cpu_pool_end_v1(pool, generation.wrapping_add(99)) },
            0
        );
        assert_eq!(unsafe { fk_cpu_pool_end_v1(pool, generation) }, 1);
        assert_eq!(unsafe { fk_cpu_pool_end_v1(pool, generation) }, 0);

        assert_eq!(setup.context.entered.load(Ordering::SeqCst), 0b111);
        assert_eq!(setup.context.completed.load(Ordering::SeqCst), 0b111);
        for lane in 0..lanes as usize {
            assert_eq!(timings[lane].size, LANE_TIMING_SIZE as u32);
            assert_eq!(timings[lane].lane, lane as u32);
            assert_eq!(timings[lane].reserved, 0);
            assert_eq!(timings[lane].reserved2, 0);
            assert_eq!(results[lane].exit, CPU_SLICE_EXIT_BUDGET);
            assert_eq!(results[lane].pc, 0x1000 + lane as u64);
            assert!(timings[lane].elapsed_ns > 0);
        }
        assert_ne!(timings[0].host_thread_id, 0);
        assert_ne!(timings[0].host_thread_id, 0x1234_5678);
        for lane in 1..lanes as usize {
            assert_ne!(timings[lane].host_thread_id, 0);
            assert_ne!(timings[lane].host_thread_id, 0x1234_5678);
            assert_ne!(timings[lane].host_thread_id, timings[0].host_thread_id);
        }
        assert_ne!(timings[1].host_thread_id, timings[2].host_thread_id);
        let peer_tokens = [
            timings[0].host_thread_id,
            timings[1].host_thread_id,
            timings[2].host_thread_id,
        ];

        setup.context.entered.store(0, Ordering::SeqCst);
        setup.context.completed.store(0, Ordering::SeqCst);
        let mut mixed_requests = requests.clone();
        mixed_requests[0] = SliceRequest::default();
        let mut mixed_results = vec![SliceResult::default(); lanes as usize];
        let mut mixed_timings = [FkCpuLaneTimingV1::default(); 3];
        mixed_timings[0].host_thread_id = 0xABCD_EF01;
        let generation2 = begin_split(
            pool,
            &mixed_requests,
            &mut mixed_results,
            &mut mixed_timings,
            std::ptr::null(),
        );
        assert!(generation2 > generation);
        assert_eq!(unsafe { fk_cpu_pool_inline_v1(pool, generation) }, 0);
        assert_eq!(unsafe { fk_cpu_pool_end_v1(pool, generation) }, 0);
        assert_eq!(unsafe { fk_cpu_pool_inline_v1(pool, generation2) }, 0);
        assert_eq!(unsafe { fk_cpu_pool_end_v1(pool, generation2) }, 1);
        assert_eq!(setup.context.entered.load(Ordering::SeqCst), 0b110);
        assert_eq!(setup.context.completed.load(Ordering::SeqCst), 0b110);
        assert_eq!(mixed_results[0].exit, CPU_SLICE_EXIT_FAILURE);
        assert_eq!(mixed_results[1].pc, 0x1001);
        assert_eq!(mixed_results[2].pc, 0x1002);
        assert_eq!(mixed_timings[0].host_thread_id, 0xABCD_EF01);
        assert_eq!(mixed_timings[0].elapsed_ns, 0);
        assert_eq!(mixed_timings[1].host_thread_id, peer_tokens[1]);
        assert_eq!(mixed_timings[2].host_thread_id, peer_tokens[2]);
        unsafe { fk_cpu_pool_drop_v1(pool) };
    }

    #[test]
    fn split_rejects_invalid_plan_without_dispatch_and_recovers() {
        let lanes = 2u32;
        let setup = TestSetup::new(lanes as usize);
        let pool = new_pool(lanes);
        let stop = AtomicU32::new(0);
        let stop_handle = &stop as *const AtomicU32 as usize as u64;
        let mut requests = [setup.request(0, lanes), setup.request(1, lanes)];
        for request in &mut requests {
            request.stop = stop_handle;
            request.dispatch_generation = 0x500;
        }
        let candidate_setup = TestSetup::new(lanes as usize);
        let candidate_requests: Vec<_> = (0..lanes)
            .map(|slot| {
                let mut request = candidate_setup.request(slot, lanes);
                request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
                request.task = 0x200 + slot as u64;
                request.stop = stop_handle;
                request.dispatch_generation = 0x500;
                request
            })
            .collect();
        let mut candidate_results = [SliceResult::default(); 2];
        let mut runs = [FkCpuBorrowedRunV1::default(); 4];
        let mut run_counts = [0u32; 2];
        let base_plan = followup_plan!(
            FK_CPU_FOLLOWUP_READY_LEASE,
            &candidate_requests,
            &mut candidate_results,
            1,
            2,
            &mut runs,
            &mut run_counts,
            lanes,
            stop_handle,
            0x1000,
            0,
            7,
        );
        let reject = |primary: &[SliceRequest], plan: &FkCpuPoolFollowupV1| {
            let mut results = [SliceResult::default(); 2];
            let mut timings = [FkCpuLaneTimingV1::default(); 2];
            assert_eq!(
                begin_split(pool, primary, &mut results, &mut timings, plan),
                0
            );
            assert_eq!(setup.context.entered.load(Ordering::SeqCst), 0);
            assert_eq!(results[0].exit, CPU_SLICE_EXIT_FAILURE);
            assert_eq!(results[1].exit, CPU_SLICE_EXIT_FAILURE);
            assert_eq!(timings[0].elapsed_ns, 0);
            assert_eq!(timings[1].elapsed_ns, 0);
        };
        let mut bad = base_plan;
        bad.size = 95;
        reject(&requests, &bad);
        bad = base_plan;
        bad.version = 2;
        reject(&requests, &bad);
        bad = base_plan;
        bad.mode = 3;
        reject(&requests, &bad);
        bad = base_plan;
        bad.lane_count = 1;
        reject(&requests, &bad);
        bad = base_plan;
        bad.source = 0;
        reject(&requests, &bad);
        bad = base_plan;
        bad.max_runs = 2;
        reject(&requests, &bad);
        bad = base_plan;
        bad.leases_generation = 0;
        reject(&requests, &bad);
        bad = base_plan;
        bad.tickets = 0x2000;
        reject(&requests, &bad);
        bad = base_plan;
        bad.run_capacity = 1;
        reject(&requests, &bad);
        bad = base_plan;
        bad.requests = 0;
        reject(&requests, &bad);
        bad = base_plan;
        bad.stop = 0x9000;
        reject(&requests, &bad);
        let mut inconsistent_stop = requests;
        inconsistent_stop[1].stop = 0x9000;
        reject(&inconsistent_stop, &base_plan);
        let mut inconsistent_generation = requests;
        inconsistent_generation[1].dispatch_generation = 0x501;
        reject(&inconsistent_generation, &base_plan);

        let mut bad_candidates = candidate_requests.clone();
        bad_candidates[0].size -= 8;
        let mut bad_plan = base_plan;
        bad_plan.requests = bad_candidates.as_ptr() as usize as u64;
        reject(&requests, &bad_plan);
        let mut duplicate_task = candidate_requests.clone();
        duplicate_task[1].task = duplicate_task[0].task;
        bad_plan = base_plan;
        bad_plan.requests = duplicate_task.as_ptr() as usize as u64;
        reject(&requests, &bad_plan);
        let mut duplicate_cpu = candidate_requests.clone();
        duplicate_cpu[1].cpu = duplicate_cpu[0].cpu;
        bad_plan = base_plan;
        bad_plan.requests = duplicate_cpu.as_ptr() as usize as u64;
        reject(&requests, &bad_plan);
        let mut duplicate_round = candidate_requests.clone();
        duplicate_round[0].kernel_round = 0x9000;
        duplicate_round[1].kernel_round = 0x9000;
        bad_plan = base_plan;
        bad_plan.requests = duplicate_round.as_ptr() as usize as u64;
        reject(&requests, &bad_plan);

        let mut bad_kind = candidate_requests.clone();
        bad_kind[0].kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE + 2;
        bad_plan = base_plan;
        bad_plan.requests = bad_kind.as_ptr() as usize as u64;
        reject(&requests, &bad_plan);
        let mut zero_task = candidate_requests.clone();
        zero_task[0].task = 0;
        bad_plan = base_plan;
        bad_plan.requests = zero_task.as_ptr() as usize as u64;
        reject(&requests, &bad_plan);
        let mut wrong_stop = candidate_requests.clone();
        wrong_stop[0].stop = 0x9000;
        bad_plan = base_plan;
        bad_plan.requests = wrong_stop.as_ptr() as usize as u64;
        reject(&requests, &bad_plan);
        let mut wrong_generation = candidate_requests.clone();
        wrong_generation[0].dispatch_generation = 0x501;
        bad_plan = base_plan;
        bad_plan.requests = wrong_generation.as_ptr() as usize as u64;
        reject(&requests, &bad_plan);
        let mut cross_cpu = candidate_requests.clone();
        cross_cpu[0].cpu = requests[0].cpu;
        bad_plan = base_plan;
        bad_plan.requests = cross_cpu.as_ptr() as usize as u64;
        reject(&requests, &bad_plan);
        let mut cross_task = candidate_requests.clone();
        cross_task[0].task = requests[0].task;
        bad_plan = base_plan;
        bad_plan.requests = cross_task.as_ptr() as usize as u64;
        reject(&requests, &bad_plan);
        let mut cross_round = candidate_requests.clone();
        cross_round[0].kernel_round = requests[0].cpu;
        bad_plan = base_plan;
        bad_plan.requests = cross_round.as_ptr() as usize as u64;
        reject(&requests, &bad_plan);
        let mut primary_round_alias = requests;
        primary_round_alias[0].kernel_task = 0x7777;
        let mut candidate_round_alias = candidate_requests.clone();
        candidate_round_alias[0].kernel_round = 0x7777;
        bad_plan = base_plan;
        bad_plan.requests = candidate_round_alias.as_ptr() as usize as u64;
        reject(&primary_round_alias, &bad_plan);
        let mut primary_round = requests;
        primary_round[0].kernel_round = candidate_requests[1].cpu;
        reject(&primary_round, &base_plan);

        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        let generation = begin_split(
            pool,
            &requests,
            &mut results,
            &mut timings,
            std::ptr::null(),
        );
        assert_ne!(generation, 0);
        assert_eq!(unsafe { fk_cpu_pool_inline_v1(pool, generation) }, 0);
        assert_eq!(unsafe { fk_cpu_pool_end_v1(pool, generation) }, 1);
        assert_eq!(setup.context.entered.load(Ordering::SeqCst), 0b11);
        unsafe { fk_cpu_pool_drop_v1(pool) };
    }

    #[test]
    fn ready_lease_followup_runs_on_peer_and_skips_primary_service() {
        let lanes = 2u32;
        let primary = TestSetup::new(lanes as usize);
        let candidate = TestSetup::new(lanes as usize);
        let stop = AtomicU32::new(0);
        let stop_handle = &stop as *const AtomicU32 as usize as u64;
        let candidate_requests: Vec<_> = (0..lanes)
            .map(|slot| {
                let mut request = candidate.request(slot, lanes);
                request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
                request.task = 0x200 + slot as u64;
                request.dispatch_generation = 0x900;
                request.stop = stop_handle;
                request.flags = CPU_SLICE_FLAG_NATIVE_SERVICES;
                request.lane = 99;
                request.lane_count = 1;
                request.cache_lane = 77;
                request.pinned_cpu = 66;
                request.budget = 123;
                request
            })
            .collect();
        let mut candidate_results = [SliceResult::default(); 2];
        let mut runs = [FkCpuBorrowedRunV1::default(); 2];
        let mut run_counts = [0u32; 2];
        let mut requests = [SliceRequest::default(), primary.request(1, lanes)];
        requests[1].pinned_cpu = 1;
        requests[1].dispatch_generation = 0x900;
        requests[1].stop = stop_handle;
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        timings[0].host_thread_id = 0x2222;

        // SAFETY: the lease handle lives through end and is dropped below.
        let leases = crate::leases::fk_leases_new();
        let routes = [crate::leases::Route {
            allowed: 2,
            slot: 0,
            rank: 0,
        }];
        let generation =
            unsafe { crate::leases::fk_leases_begin(&*leases, routes.as_ptr(), routes.len(), 2) };
        assert_ne!(generation, 0);
        let plan = followup_plan!(
            FK_CPU_FOLLOWUP_READY_LEASE,
            &candidate_requests,
            &mut candidate_results,
            1,
            2,
            &mut runs,
            &mut run_counts,
            lanes,
            stop_handle,
            leases as usize as u64,
            0,
            generation,
        );
        let pool = new_pool(lanes);
        let split = begin_split(pool, &requests, &mut results, &mut timings, &plan);
        assert_ne!(split, 0);
        assert_eq!(unsafe { fk_cpu_pool_end_v1(pool, split) }, 1);
        assert_eq!(run_counts, [0, 1]);
        let record = runs[1];
        assert_eq!(record.size, BORROWED_RUN_SIZE as u32);
        assert_eq!(record.lane, 1);
        assert_eq!(record.slot, 0);
        assert_eq!(record.kind, FK_CPU_FOLLOWUP_READY_LEASE);
        assert_eq!(record.ticket, 0);
        assert_eq!(record.host_thread_id, timings[1].host_thread_id);
        assert_ne!(record.host_thread_id, 0);
        assert_ne!(record.host_thread_id, timings[0].host_thread_id);
        assert!(record.elapsed_ns > 0);
        assert_eq!(candidate_results[0].pc, 0x1001);
        assert_eq!(candidate_results[0].task, candidate_requests[0].task);
        assert_eq!(candidate_results[0].lane, 1);
        assert_eq!(candidate_results[0].pinned_cpu, 1);
        assert_eq!(candidate.context.entered.load(Ordering::SeqCst), 0b10);
        let observed = candidate.context.observed.lock().unwrap().clone();
        assert_eq!(observed.len(), 1);
        assert_eq!(observed[0].lane, 1);
        assert_eq!(observed[0].cache_lane, 1);
        assert_eq!(observed[0].lane_count, lanes);
        assert_eq!(observed[0].pinned_cpu, 1);
        assert_eq!(observed[0].stop, stop_handle);
        assert_eq!(observed[0].flags, 0);
        assert_eq!(observed[0].kind, CPU_SLICE_KIND_AARCH64_COOPERATIVE);
        assert_eq!(observed[0].budget, 123);
        assert_eq!(observed[0].task, candidate_requests[0].task);
        assert_eq!(observed[0].cpu, candidate_requests[0].cpu);
        assert_eq!(candidate_requests[0].lane, 99);
        assert_eq!(candidate_requests[0].flags, CPU_SLICE_FLAG_NATIVE_SERVICES);
        assert_eq!(
            unsafe { crate::leases::fk_leases_end(&*leases, generation) },
            1
        );

        // Primary service/result deferral blocks READY_LEASE followups.
        primary
            .context
            .exit_override
            .store(CPU_SLICE_EXIT_SERVICE as i32, Ordering::Relaxed);
        candidate.context.entered.store(0, Ordering::SeqCst);
        candidate.context.observed.lock().unwrap().clear();
        let generation2 =
            unsafe { crate::leases::fk_leases_begin(&*leases, routes.as_ptr(), routes.len(), 2) };
        assert_ne!(generation2, 0);
        let plan2 = followup_plan!(
            FK_CPU_FOLLOWUP_READY_LEASE,
            &candidate_requests,
            &mut candidate_results,
            1,
            2,
            &mut runs,
            &mut run_counts,
            lanes,
            stop_handle,
            leases as usize as u64,
            0,
            generation2,
        );
        let mut results2 = [SliceResult::default(); 2];
        let mut timings2 = [FkCpuLaneTimingV1::default(); 2];
        let split2 = begin_split(pool, &requests, &mut results2, &mut timings2, &plan2);
        assert_ne!(split2, 0);
        assert_eq!(unsafe { fk_cpu_pool_end_v1(pool, split2) }, 1);
        assert_eq!(run_counts, [0, 0]);
        assert_eq!(candidate.context.entered.load(Ordering::SeqCst), 0);
        assert_ne!(stop.load(Ordering::Acquire) & 1, 0);
        assert_eq!(
            unsafe { crate::leases::fk_leases_end(&*leases, generation2) },
            0
        );
        unsafe {
            crate::leases::fk_leases_drop(leases);
            fk_cpu_pool_drop_v1(pool);
        }
    }

    #[test]
    fn local_futex_followups_use_physical_lane_and_resume_flag() {
        let lanes = 2u32;
        let primary = TestSetup::new(lanes as usize);
        let candidate = TestSetup::new(lanes as usize);
        let stop = AtomicU32::new(0);
        let stop_handle = &stop as *const AtomicU32 as usize as u64;
        let candidate_requests: Vec<_> = (0..lanes)
            .map(|slot| {
                let mut request = candidate.request(slot, lanes);
                request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
                request.task = 0x200 + slot as u64;
                request.dispatch_generation = 0x900;
                request.stop = stop_handle;
                request.flags = CPU_SLICE_FLAG_NATIVE_SERVICES;
                request.lane = 99;
                request.lane_count = 1;
                request.cache_lane = 77;
                request.pinned_cpu = 66;
                request.budget = 321;
                request
            })
            .collect();
        let mut candidate_results = [SliceResult::default(); 2];
        let mut runs = [FkCpuBorrowedRunV1::default(); 16];
        let mut run_counts = [0u32; 2];
        let mut requests = [SliceRequest::default(), primary.request(1, lanes)];
        requests[1].pinned_cpu = 1;
        requests[1].dispatch_generation = 0x900;
        requests[1].stop = stop_handle;
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        timings[0].host_thread_id = 0x3333;
        let tickets = [0x111u64, 0x222u64];
        let routes = [
            FakeLaneRoute {
                ticket: 0x111,
                allowed: 2,
                preferred: 1,
                rank: 0,
            },
            FakeLaneRoute {
                ticket: 0x222,
                allowed: 2,
                preferred: 1,
                rank: 0,
            },
        ];
        let table = crate::futex::Table::default();
        assert_eq!(
            unsafe {
                crate::lanes::fk_lanes_begin(&table, routes.as_ptr().cast(), routes.len(), 2)
            },
            1
        );
        primary.context.gate_lane.store(1, Ordering::Relaxed);
        let plan = followup_plan!(
            FK_CPU_FOLLOWUP_LOCAL_FUTEX,
            &candidate_requests,
            &mut candidate_results,
            8,
            16,
            &mut runs,
            &mut run_counts,
            lanes,
            stop_handle,
            &table as *const crate::futex::Table as usize as u64,
            tickets.as_ptr() as usize as u64,
            0,
        );
        let pool = new_pool(lanes);
        let generation = begin_split(pool, &requests, &mut results, &mut timings, &plan);
        assert_ne!(generation, 0);
        table.lanes.get().unwrap().publish(0x111);
        table.lanes.get().unwrap().publish(0x222);
        primary.context.gate_open.store(true, Ordering::Release);
        assert_eq!(unsafe { fk_cpu_pool_end_v1(pool, generation) }, 1);
        assert_eq!(run_counts, [0, 2]);
        let first = runs[8];
        let second = runs[9];
        assert_eq!(first.size, BORROWED_RUN_SIZE as u32);
        assert_eq!(first.lane, 1);
        assert_eq!(first.slot, 0);
        assert_eq!(first.kind, FK_CPU_FOLLOWUP_LOCAL_FUTEX);
        assert_eq!(first.ticket, 0x111);
        assert_eq!(first.host_thread_id, timings[1].host_thread_id);
        assert_ne!(first.host_thread_id, 0);
        assert!(first.elapsed_ns > 0);
        assert_eq!(second.slot, 1);
        assert_eq!(second.ticket, 0x222);
        assert_eq!(second.host_thread_id, first.host_thread_id);
        for slot in 0..2 {
            assert_eq!(candidate_results[slot].pc, 0x1001);
            assert_eq!(candidate_results[slot].task, candidate_requests[slot].task);
            assert_eq!(candidate_results[slot].lane, 1);
            assert_eq!(candidate_results[slot].pinned_cpu, 1);
        }
        let observed = candidate.context.observed.lock().unwrap().clone();
        assert_eq!(observed.len(), 2);
        for record in &observed {
            assert_eq!(record.lane, 1);
            assert_eq!(record.cache_lane, 1);
            assert_eq!(record.lane_count, lanes);
            assert_eq!(record.pinned_cpu, 1);
            assert_eq!(record.stop, stop_handle);
            assert_eq!(record.flags, CPU_SLICE_FLAG_LOCAL_FUTEX_RESUME);
            assert_eq!(record.kind, CPU_SLICE_KIND_AARCH64_COOPERATIVE);
        }
        assert_eq!(observed[0].budget, 321);
        assert_eq!(observed[0].cpu, candidate_requests[0].cpu);
        assert_eq!(candidate_requests[0].lane, 99);
        assert_eq!(candidate_requests[0].flags, CPU_SLICE_FLAG_NATIVE_SERVICES);
        crate::lanes::fk_lanes_end(&table);

        // Unlike READY_LEASE, a primary service result does not suppress
        // LOCAL_FUTEX continuation on the same worker.
        primary
            .context
            .exit_override
            .store(CPU_SLICE_EXIT_SERVICE as i32, Ordering::Relaxed);
        candidate.context.entered.store(0, Ordering::SeqCst);
        candidate.context.observed.lock().unwrap().clear();
        let table2 = crate::futex::Table::default();
        let routes2 = [FakeLaneRoute {
            ticket: 0x333,
            allowed: 2,
            preferred: 1,
            rank: 0,
        }];
        assert_eq!(
            unsafe { crate::lanes::fk_lanes_begin(&table2, routes2.as_ptr().cast(), 1, 2) },
            1
        );
        let tickets2 = [0x333u64];
        let mut runs2 = [FkCpuBorrowedRunV1::default(); 16];
        let mut run_counts2 = [0u32; 2];
        let mut candidate_results2 = [SliceResult::default(); 2];
        let plan2 = followup_plan!(
            FK_CPU_FOLLOWUP_LOCAL_FUTEX,
            &candidate_requests,
            &mut candidate_results2,
            8,
            16,
            &mut runs2,
            &mut run_counts2,
            lanes,
            stop_handle,
            &table2 as *const crate::futex::Table as usize as u64,
            tickets2.as_ptr() as usize as u64,
            0,
        );
        let mut results2 = [SliceResult::default(); 2];
        let mut timings2 = [FkCpuLaneTimingV1::default(); 2];
        primary.context.gate_open.store(false, Ordering::Release);
        let generation2 = begin_split(pool, &requests, &mut results2, &mut timings2, &plan2);
        assert_ne!(generation2, 0);
        table2.lanes.get().unwrap().publish(0x333);
        primary.context.gate_open.store(true, Ordering::Release);
        assert_eq!(unsafe { fk_cpu_pool_end_v1(pool, generation2) }, 1);
        assert_eq!(run_counts2[1], 1);
        assert_eq!(runs2[8].ticket, 0x333);
        assert_eq!(runs2[8].kind, FK_CPU_FOLLOWUP_LOCAL_FUTEX);
        assert_eq!(candidate_results2[0].pc, 0x1001);
        assert_eq!(candidate.context.entered.load(Ordering::SeqCst), 0b10);
        candidate.context.exit_override.store(-1, Ordering::Relaxed);
        primary.context.exit_override.store(-1, Ordering::Relaxed);
        crate::lanes::fk_lanes_end(&table2);
        unsafe { fk_cpu_pool_drop_v1(pool) };
    }

    #[test]
    fn local_futex_chain_continues_after_wait_repark_exit() {
        let lanes = 2u32;
        let primary = TestSetup::new(lanes as usize);
        let candidate = TestSetup::new(3);
        // A re-parking WAIT slice sets the shared service-stop bit in C++;
        // the pinned wake chain must still drain the remaining waiters.
        let stop = AtomicU32::new(1);
        let stop_handle = &stop as *const AtomicU32 as usize as u64;
        let candidate_requests: Vec<_> = (0..3)
            .map(|slot| {
                let mut request = candidate.request(slot as u32, lanes);
                request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
                request.task = 0x200 + slot as u64;
                request.dispatch_generation = 0x900;
                request.stop = stop_handle;
                request
            })
            .collect();
        let mut candidate_results = [SliceResult::default(); 3];
        let mut runs = [FkCpuBorrowedRunV1::default(); 16];
        let mut run_counts = [0u32; 2];
        let mut requests = [SliceRequest::default(), primary.request(1, lanes)];
        requests[1].pinned_cpu = 1;
        requests[1].dispatch_generation = 0x900;
        requests[1].stop = stop_handle;
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        let tickets = [0x111u64, 0x222u64, 0x333u64];
        let routes = [
            FakeLaneRoute {
                ticket: 0x111,
                allowed: 2,
                preferred: 1,
                rank: 0,
            },
            FakeLaneRoute {
                ticket: 0x222,
                allowed: 2,
                preferred: 1,
                rank: 0,
            },
            FakeLaneRoute {
                ticket: 0x333,
                allowed: 2,
                preferred: 1,
                rank: 0,
            },
        ];
        let table = crate::futex::Table::default();
        assert_eq!(
            unsafe {
                crate::lanes::fk_lanes_begin(&table, routes.as_ptr().cast(), routes.len(), 2)
            },
            1
        );
        candidate
            .context
            .exit_override
            .store(CPU_SLICE_EXIT_YIELD as i32, Ordering::Relaxed);
        primary.context.gate_lane.store(1, Ordering::Relaxed);
        let plan = followup_plan!(
            FK_CPU_FOLLOWUP_LOCAL_FUTEX,
            &candidate_requests,
            &mut candidate_results,
            8,
            16,
            &mut runs,
            &mut run_counts,
            lanes,
            stop_handle,
            &table as *const crate::futex::Table as usize as u64,
            tickets.as_ptr() as usize as u64,
            0,
        );
        let pool = new_pool(lanes);
        let generation = begin_split(pool, &requests, &mut results, &mut timings, &plan);
        assert_ne!(generation, 0);
        table.lanes.get().unwrap().publish(0x111);
        table.lanes.get().unwrap().publish(0x222);
        table.lanes.get().unwrap().publish(0x333);
        primary.context.gate_open.store(true, Ordering::Release);
        assert_eq!(unsafe { fk_cpu_pool_end_v1(pool, generation) }, 1);
        assert_eq!(run_counts, [0, 3]);
        for slot in 0..3 {
            let run = runs[8 + slot];
            assert_eq!(run.size, BORROWED_RUN_SIZE as u32);
            assert_eq!(run.lane, 1);
            assert_eq!(run.slot, slot as u32);
            assert_eq!(run.kind, FK_CPU_FOLLOWUP_LOCAL_FUTEX);
            assert_eq!(run.ticket, tickets[slot]);
            assert_eq!(run.host_thread_id, timings[1].host_thread_id);
            assert!(run.elapsed_ns > 0);
        }
        let observed = candidate.context.observed.lock().unwrap().clone();
        assert_eq!(observed.len(), 3);
        assert!(observed.iter().all(|record| {
            record.lane == 1
                && record.flags == CPU_SLICE_FLAG_LOCAL_FUTEX_RESUME
                && record.kind == CPU_SLICE_KIND_AARCH64_COOPERATIVE
        }));
        assert!(candidate_results[..3]
            .iter()
            .all(|result| result.exit == CPU_SLICE_EXIT_YIELD));
        crate::lanes::fk_lanes_end(&table);
        unsafe { fk_cpu_pool_drop_v1(pool) };
    }

    fn local_futex_chain_case(
        exit: u32,
        initial_stop: u32,
        trace: bool,
    ) -> (
        [u32; 2],
        [SliceResult; 3],
        Vec<FkCpuBorrowedRunV1>,
        usize,
        Option<StopTraceV1>,
    ) {
        let lanes = 2u32;
        let primary = TestSetup::new(lanes as usize);
        let candidate = TestSetup::new(3);
        let stop = AtomicU32::new(initial_stop);
        let stop_handle = &stop as *const AtomicU32 as usize as u64;
        let candidate_requests: Vec<_> = (0..3)
            .map(|slot| {
                let mut request = candidate.request(slot as u32, lanes);
                request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
                request.task = 0x200 + slot as u64;
                request.dispatch_generation = 0x900;
                request.stop = stop_handle;
                request
            })
            .collect();
        let mut candidate_results = [SliceResult::default(); 3];
        let mut runs = [FkCpuBorrowedRunV1::default(); 16];
        let mut run_counts = [0u32; 2];
        let mut requests = [SliceRequest::default(), primary.request(1, lanes)];
        requests[1].pinned_cpu = 1;
        requests[1].dispatch_generation = 0x900;
        requests[1].stop = stop_handle;
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        let tickets = [0x111u64, 0x222u64, 0x333u64];
        let routes = [
            FakeLaneRoute {
                ticket: 0x111,
                allowed: 2,
                preferred: 1,
                rank: 0,
            },
            FakeLaneRoute {
                ticket: 0x222,
                allowed: 2,
                preferred: 1,
                rank: 0,
            },
            FakeLaneRoute {
                ticket: 0x333,
                allowed: 2,
                preferred: 1,
                rank: 0,
            },
        ];
        let table = crate::futex::Table::default();
        assert_eq!(
            unsafe {
                crate::lanes::fk_lanes_begin(&table, routes.as_ptr().cast(), routes.len(), 2)
            },
            1
        );
        candidate
            .context
            .exit_override
            .store(exit as i32, Ordering::Relaxed);
        primary.context.gate_lane.store(1, Ordering::Relaxed);
        let plan = followup_plan!(
            FK_CPU_FOLLOWUP_LOCAL_FUTEX,
            &candidate_requests,
            &mut candidate_results,
            8,
            16,
            &mut runs,
            &mut run_counts,
            lanes,
            stop_handle,
            &table as *const crate::futex::Table as usize as u64,
            tickets.as_ptr() as usize as u64,
            0,
        );
        let pool = new_pool(lanes);
        if trace {
            enable_stop_trace(pool);
            candidate
                .context
                .stop_requested
                .store(initial_stop, Ordering::Relaxed);
        }
        let generation = begin_split(pool, &requests, &mut results, &mut timings, &plan);
        assert_ne!(generation, 0);
        table.lanes.get().unwrap().publish(0x111);
        table.lanes.get().unwrap().publish(0x222);
        table.lanes.get().unwrap().publish(0x333);
        primary.context.gate_open.store(true, Ordering::Release);
        assert_eq!(unsafe { fk_cpu_pool_end_v1(pool, generation) }, 1);
        let observed_len = candidate.context.observed.lock().unwrap().len();
        let trace_snapshot = trace.then(|| read_stop_trace(pool, generation));
        crate::lanes::fk_lanes_end(&table);
        unsafe { fk_cpu_pool_drop_v1(pool) };
        (
            run_counts,
            candidate_results,
            runs[8..11].to_vec(),
            observed_len,
            trace_snapshot,
        )
    }

    #[test]
    fn local_futex_chain_accepts_wait_repark_with_ambient_service_stop() {
        let (run_counts, results, runs, observed, _) =
            local_futex_chain_case(CPU_SLICE_EXIT_WAIT, 1, false);
        assert_eq!(run_counts, [0, 3]);
        assert_eq!(observed, 3);
        assert!(results
            .iter()
            .all(|result| result.exit == CPU_SLICE_EXIT_WAIT));
        for (slot, run) in runs.iter().enumerate() {
            assert_eq!(run.size, BORROWED_RUN_SIZE as u32);
            assert_eq!(run.slot, slot as u32);
            assert_eq!(run.kind, FK_CPU_FOLLOWUP_LOCAL_FUTEX);
            assert!(run.elapsed_ns > 0);
        }
    }

    #[test]
    fn local_futex_chain_stops_after_fault_or_service_without_deferred() {
        for exit in [CPU_SLICE_EXIT_FAULT, CPU_SLICE_EXIT_SERVICE] {
            let (run_counts, results, runs, observed, _) = local_futex_chain_case(exit, 1, false);
            assert_eq!(run_counts, [0, 1], "exit={exit}");
            assert_eq!(observed, 1, "exit={exit}");
            assert_eq!(results[0].exit, exit);
            assert_eq!(runs[0].size, BORROWED_RUN_SIZE as u32);
            assert_eq!(runs[0].slot, 0);
            assert_eq!(runs[0].kind, FK_CPU_FOLLOWUP_LOCAL_FUTEX);
        }
    }

    const TEST_CANDIDATE_LANE: u32 = 1;
    const TEST_CANDIDATE_ENTERED: u32 = 1 << TEST_CANDIDATE_LANE;
    const TEST_CANDIDATE_HOLD: u32 = 1 << 31;

    fn prepare_sibling_failure_case(primary: &TestSetup, candidate: &TestSetup) {
        primary.context.gate_lane.store(0, Ordering::Relaxed);
        primary.context.gate_open.store(false, Ordering::Release);
        primary.context.reject_lane.store(0, Ordering::Relaxed);
        candidate
            .context
            .defer_lane
            .store(TEST_CANDIDATE_LANE as i32, Ordering::Relaxed);
        candidate
            .context
            .defer_until
            .store(TEST_CANDIDATE_HOLD, Ordering::Release);
    }

    fn wait_for_candidate_entered(candidate: &TestSetup) {
        let deadline = Instant::now() + Duration::from_secs(2);
        while candidate.context.entered.load(Ordering::Acquire) & TEST_CANDIDATE_ENTERED == 0 {
            assert!(
                Instant::now() < deadline,
                "candidate lane entry was not observed before failing primary release"
            );
            thread::yield_now();
        }
    }

    struct SiblingFailureGuard<'a> {
        pool: *mut CpuPool,
        generation: u64,
        primary: &'a TestSetup,
        candidate: &'a TestSetup,
    }

    impl<'a> SiblingFailureGuard<'a> {
        fn new(pool: *mut CpuPool, primary: &'a TestSetup, candidate: &'a TestSetup) -> Self {
            Self {
                pool,
                generation: 0,
                primary,
                candidate,
            }
        }

        fn pool(&self) -> *mut CpuPool {
            self.pool
        }

        fn activate(&mut self, generation: u64) {
            debug_assert_eq!(self.generation, 0);
            self.generation = generation;
        }

        fn open_gates(&self) {
            self.primary
                .context
                .gate_open
                .store(true, Ordering::Release);
            self.candidate
                .context
                .completed
                .fetch_or(TEST_CANDIDATE_HOLD, Ordering::SeqCst);
        }

        fn end(&mut self) -> i32 {
            self.open_gates();
            let generation = std::mem::take(&mut self.generation);
            if generation == 0 {
                return 0;
            }
            // SAFETY: this owner guard was constructed before begin and this
            // is the single end/drain call for the active generation.
            unsafe { fk_cpu_pool_end_v1(self.pool, generation) }
        }
    }

    impl Drop for SiblingFailureGuard<'_> {
        fn drop(&mut self) {
            self.open_gates();
            let generation = std::mem::take(&mut self.generation);
            if !self.pool.is_null() {
                if generation != 0 {
                    // SAFETY: unwinding before the owner ended its active
                    // generation; gates are open so workers can finish.
                    let _ = unsafe { fk_cpu_pool_end_v1(self.pool, generation) };
                }
                // SAFETY: the generation is drained or inactive; dropping the
                // pool joins all lane threads before borrowed state drops.
                unsafe { fk_cpu_pool_drop_v1(self.pool) };
                self.pool = std::ptr::null_mut();
            }
        }
    }

    fn drive_sibling_failure_before_candidate_completion(
        guard: &mut SiblingFailureGuard<'_>,
    ) -> i32 {
        let pool = guard.pool();
        let primary = guard.primary;
        let candidate = guard.candidate;
        // SAFETY: the guard owns a live pool until its drop after this round.
        let pool_ref = unsafe { &*pool };
        let first = test_wait_completion(pool_ref).expect("primary lane completion");
        let first_lane = first.lane();
        test_process_completion(pool_ref, first);
        assert_eq!(first_lane, 1);
        wait_for_candidate_entered(candidate);
        primary.context.gate_open.store(true, Ordering::Release);
        let failed = test_wait_completion(pool_ref).expect("failed sibling completion");
        let failed_lane = failed.lane();
        test_process_completion(pool_ref, failed);
        assert_eq!(failed_lane, 0);
        candidate
            .context
            .completed
            .fetch_or(TEST_CANDIDATE_HOLD, Ordering::SeqCst);
        let held = test_wait_completion(pool_ref).expect("held candidate completion");
        let held_lane = held.lane();
        test_process_completion(pool_ref, held);
        assert_eq!(held_lane, TEST_CANDIDATE_LANE);
        guard.end()
    }

    #[test]
    fn ready_lease_chain_stops_after_coordinator_observes_sibling_failure() {
        let lanes = 2u32;
        let primary = TestSetup::new(lanes as usize);
        let candidate = TestSetup::new(2);
        let stop = AtomicU32::new(0);
        let stop_handle = &stop as *const AtomicU32 as usize as u64;
        let mut requests = [primary.request(0, lanes), primary.request(1, lanes)];
        for request in &mut requests {
            request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
            request.dispatch_generation = 0x900;
            request.stop = stop_handle;
            request.pinned_cpu = request.lane;
        }
        let candidate_requests: Vec<_> = (0..2)
            .map(|slot| {
                let mut request = candidate.request(slot as u32, lanes);
                request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
                request.task = 0x200 + slot as u64;
                request.dispatch_generation = 0x900;
                request.stop = stop_handle;
                request
            })
            .collect();
        let leases = crate::leases::fk_leases_new();
        let routes = [
            crate::leases::Route {
                allowed: 2,
                slot: 0,
                rank: 0,
            },
            crate::leases::Route {
                allowed: 2,
                slot: 1,
                rank: 0,
            },
        ];
        let lease_generation =
            unsafe { crate::leases::fk_leases_begin(&*leases, routes.as_ptr(), routes.len(), 2) };
        assert_ne!(lease_generation, 0);
        let mut candidate_results = [SliceResult::default(); 2];
        let mut runs = [FkCpuBorrowedRunV1::default(); 4];
        let mut run_counts = [0u32; 2];
        let plan = followup_plan!(
            FK_CPU_FOLLOWUP_READY_LEASE,
            &candidate_requests,
            &mut candidate_results,
            2,
            4,
            &mut runs,
            &mut run_counts,
            lanes,
            stop_handle,
            leases as usize as u64,
            0,
            lease_generation,
        );
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        let pool = new_pool(lanes);
        let mut guard = SiblingFailureGuard::new(pool, &primary, &candidate);
        prepare_sibling_failure_case(&primary, &candidate);
        let generation = begin_split(pool, &requests, &mut results, &mut timings, &plan);
        guard.activate(generation);
        assert_ne!(generation, 0);
        let end = drive_sibling_failure_before_candidate_completion(&mut guard);
        assert_eq!(end, 0);
        assert!(!primary.context.timed_out.load(Ordering::Acquire));
        assert!(!candidate.context.timed_out.load(Ordering::Acquire));
        assert_eq!(run_counts, [0, 1]);
        assert_eq!(candidate.context.observed.lock().unwrap().len(), 1);
        assert_eq!(runs[2].size, BORROWED_RUN_SIZE as u32);
        assert!(runs[2].slot < 2);
        assert_eq!(runs[2].kind, FK_CPU_FOLLOWUP_READY_LEASE);
        assert!(runs[2].elapsed_ns > 0);
        assert_eq!(runs[3].size, 0);
        assert_eq!(
            unsafe { crate::leases::fk_leases_end(&*leases, lease_generation) },
            1
        );
        unsafe {
            crate::leases::fk_leases_drop(leases);
        }
    }

    #[test]
    fn local_futex_chain_stops_after_coordinator_observes_sibling_failure() {
        let lanes = 2u32;
        let primary = TestSetup::new(lanes as usize);
        let candidate = TestSetup::new(2);
        let stop = AtomicU32::new(0);
        let stop_handle = &stop as *const AtomicU32 as usize as u64;
        let mut requests = [primary.request(0, lanes), primary.request(1, lanes)];
        for request in &mut requests {
            request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
            request.dispatch_generation = 0x900;
            request.stop = stop_handle;
            request.pinned_cpu = request.lane;
        }
        let candidate_requests: Vec<_> = (0..2)
            .map(|slot| {
                let mut request = candidate.request(slot as u32, lanes);
                request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
                request.task = 0x200 + slot as u64;
                request.dispatch_generation = 0x900;
                request.stop = stop_handle;
                request
            })
            .collect();
        let mut candidate_results = [SliceResult::default(); 2];
        let mut runs = [FkCpuBorrowedRunV1::default(); 16];
        let mut run_counts = [0u32; 2];
        let tickets = [0x111u64, 0x222u64];
        let routes = [
            FakeLaneRoute {
                ticket: 0x111,
                allowed: 2,
                preferred: 1,
                rank: 0,
            },
            FakeLaneRoute {
                ticket: 0x222,
                allowed: 2,
                preferred: 1,
                rank: 0,
            },
        ];
        let table = crate::futex::Table::default();
        assert_eq!(
            unsafe {
                crate::lanes::fk_lanes_begin(&table, routes.as_ptr().cast(), routes.len(), 2)
            },
            1
        );
        table.lanes.get().unwrap().publish(0x111);
        table.lanes.get().unwrap().publish(0x222);
        let plan = followup_plan!(
            FK_CPU_FOLLOWUP_LOCAL_FUTEX,
            &candidate_requests,
            &mut candidate_results,
            8,
            16,
            &mut runs,
            &mut run_counts,
            lanes,
            stop_handle,
            &table as *const crate::futex::Table as usize as u64,
            tickets.as_ptr() as usize as u64,
            0,
        );
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        let pool = new_pool(lanes);
        let mut guard = SiblingFailureGuard::new(pool, &primary, &candidate);
        prepare_sibling_failure_case(&primary, &candidate);
        let generation = begin_split(pool, &requests, &mut results, &mut timings, &plan);
        guard.activate(generation);
        assert_ne!(generation, 0);
        let end = drive_sibling_failure_before_candidate_completion(&mut guard);
        assert_eq!(end, 0);
        assert!(!primary.context.timed_out.load(Ordering::Acquire));
        assert!(!candidate.context.timed_out.load(Ordering::Acquire));
        assert_eq!(run_counts, [0, 1]);
        assert_eq!(candidate.context.observed.lock().unwrap().len(), 1);
        assert_eq!(runs[8].size, BORROWED_RUN_SIZE as u32);
        assert_eq!(runs[8].slot, 0);
        assert_eq!(runs[8].ticket, 0x111);
        assert_eq!(runs[8].kind, FK_CPU_FOLLOWUP_LOCAL_FUTEX);
        assert!(runs[8].elapsed_ns > 0);
        assert_eq!(runs[9].size, 0);
        crate::lanes::fk_lanes_end(&table);
    }

    #[test]
    fn global_ready_service_and_local_urgent_suppress_peer_claims() {
        let lanes = 2u32;
        let primary = TestSetup::new(lanes as usize);
        let candidate = TestSetup::new(lanes as usize);
        let stop = AtomicU32::new(0);
        let stop_handle = &stop as *const AtomicU32 as usize as u64;
        let candidate_requests: Vec<_> = (0..lanes)
            .map(|slot| {
                let mut request = candidate.request(slot, lanes);
                request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
                request.task = 0x200 + slot as u64;
                request.dispatch_generation = 0x900;
                request.stop = stop_handle;
                request.flags = CPU_SLICE_FLAG_NATIVE_SERVICES;
                request
            })
            .collect();
        let mut requests = [primary.request(0, lanes), primary.request(1, lanes)];
        for request in &mut requests {
            request.pinned_cpu = request.lane;
            request.dispatch_generation = 0x900;
            request.stop = stop_handle;
        }
        let pool = new_pool(lanes);
        primary.context.gate_lane.store(1, Ordering::Relaxed);
        primary.context.gate_open.store(false, Ordering::Release);

        // A service result on lane 0 blocks lane 1's ready-lease claim.
        primary
            .context
            .exit_override
            .store(CPU_SLICE_EXIT_SERVICE as i32, Ordering::Relaxed);
        let leases = crate::leases::fk_leases_new();
        let routes = [crate::leases::Route {
            allowed: 2,
            slot: 0,
            rank: 0,
        }];
        let lease_generation =
            unsafe { crate::leases::fk_leases_begin(&*leases, routes.as_ptr(), routes.len(), 2) };
        assert_ne!(lease_generation, 0);
        let mut candidate_results = [SliceResult::default(); 2];
        let mut runs = [FkCpuBorrowedRunV1::default(); 2];
        let mut run_counts = [0u32; 2];
        let plan = followup_plan!(
            FK_CPU_FOLLOWUP_READY_LEASE,
            &candidate_requests,
            &mut candidate_results,
            1,
            2,
            &mut runs,
            &mut run_counts,
            lanes,
            stop_handle,
            leases as usize as u64,
            0,
            lease_generation,
        );
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        let generation = begin_split(pool, &requests, &mut results, &mut timings, &plan);
        assert_ne!(generation, 0);
        wait_for_stop_bits(&stop, 1);
        primary.context.gate_open.store(true, Ordering::Release);
        assert_eq!(unsafe { fk_cpu_pool_end_v1(pool, generation) }, 1);
        assert_eq!(run_counts, [0, 0]);
        assert_eq!(candidate.context.entered.load(Ordering::SeqCst), 0);
        assert_ne!(stop.load(Ordering::Acquire) & 1, 0);
        assert_eq!(
            unsafe { crate::leases::fk_leases_end(&*leases, lease_generation) },
            0
        );
        unsafe { crate::leases::fk_leases_drop(leases) };

        // An urgent primary result on lane 0 blocks lane 1's local claims.
        stop.store(0, Ordering::Release);
        primary.context.exit_override.store(-1, Ordering::Relaxed);
        primary.context.stop_requested.store(2, Ordering::Relaxed);
        primary.context.gate_open.store(false, Ordering::Release);
        let table = crate::futex::Table::default();
        let routes = [
            FakeLaneRoute {
                ticket: 0x411,
                allowed: 2,
                preferred: 1,
                rank: 0,
            },
            FakeLaneRoute {
                ticket: 0x422,
                allowed: 2,
                preferred: 1,
                rank: 0,
            },
        ];
        assert_eq!(
            unsafe {
                crate::lanes::fk_lanes_begin(&table, routes.as_ptr().cast(), routes.len(), 2)
            },
            1
        );
        let tickets = [0x411u64, 0x422u64];
        let mut runs = [FkCpuBorrowedRunV1::default(); 16];
        let plan = followup_plan!(
            FK_CPU_FOLLOWUP_LOCAL_FUTEX,
            &candidate_requests,
            &mut candidate_results,
            8,
            16,
            &mut runs,
            &mut run_counts,
            lanes,
            stop_handle,
            &table as *const crate::futex::Table as usize as u64,
            tickets.as_ptr() as usize as u64,
            0,
        );
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        let generation = begin_split(pool, &requests, &mut results, &mut timings, &plan);
        assert_ne!(generation, 0);
        wait_for_stop_bits(&stop, 2);
        table.lanes.get().unwrap().publish(0x411);
        table.lanes.get().unwrap().publish(0x422);
        primary.context.gate_open.store(true, Ordering::Release);
        assert_eq!(unsafe { fk_cpu_pool_end_v1(pool, generation) }, 1);
        assert_eq!(run_counts, [0, 0]);
        assert_eq!(candidate.context.entered.load(Ordering::SeqCst), 0);
        assert_ne!(stop.load(Ordering::Acquire) & 2, 0);
        crate::lanes::fk_lanes_end(&table);
        primary.context.stop_requested.store(0, Ordering::Relaxed);
        unsafe { fk_cpu_pool_drop_v1(pool) };
    }

    #[test]
    fn ready_candidate_claims_live_task_and_rejects_stale_or_terminal() {
        let lanes = 2u32;
        let primary = TestSetup::new(lanes as usize);
        let candidate = TestSetup::new(1);
        let stop = AtomicU32::new(0);
        let stop_handle = &stop as *const AtomicU32 as usize as u64;
        let primary_task = TestTask::new(1);
        let ready_task = TestTask::new(0);
        let mut candidate_request = candidate.request(0, 1);
        candidate_request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
        candidate_request.task = 0x200;
        candidate_request.dispatch_generation = 0x900;
        candidate_request.stop = stop_handle;
        candidate_request.flags = CPU_SLICE_FLAG_NATIVE_SERVICES;
        candidate_request.kernel_task = ready_task.handle();
        let mut candidate_requests = [candidate_request];
        let mut candidate_results = [SliceResult::default(); 1];
        let mut runs = [FkCpuBorrowedRunV1::default(); 2];
        let mut run_counts = [0u32; 2];
        let mut requests = [SliceRequest::default(), primary.request(1, lanes)];
        requests[1].pinned_cpu = 1;
        requests[1].dispatch_generation = 0x900;
        requests[1].stop = stop_handle;
        requests[1].kernel_task = primary_task.handle();
        let pool = new_pool(lanes);
        let leases = crate::leases::fk_leases_new();
        let routes = [crate::leases::Route {
            allowed: 2,
            slot: 0,
            rank: 0,
        }];
        let generation =
            unsafe { crate::leases::fk_leases_begin(&*leases, routes.as_ptr(), routes.len(), 2) };
        assert_ne!(generation, 0);
        let plan = followup_plan!(
            FK_CPU_FOLLOWUP_READY_LEASE,
            &candidate_requests,
            &mut candidate_results,
            1,
            2,
            &mut runs,
            &mut run_counts,
            lanes,
            stop_handle,
            leases as usize as u64,
            0,
            generation,
        );
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        let split = begin_split(pool, &requests, &mut results, &mut timings, &plan);
        assert_ne!(split, 0);
        assert_eq!(unsafe { fk_cpu_pool_end_v1(pool, split) }, 1);
        assert_eq!(run_counts, [0, 1]);
        assert_eq!(ready_task.status(), 1);
        assert_eq!(primary_task.status(), 1);
        assert_eq!(candidate_results[0].pc, 0x1001);
        assert_eq!(candidate.context.entered.load(Ordering::SeqCst), 0b10);
        assert_eq!(runs[1].slot, 0);
        assert!(runs[1].elapsed_ns > 0);
        assert_eq!(
            unsafe { crate::leases::fk_leases_end(&*leases, generation) },
            1
        );

        for status in [2, 4] {
            candidate.context.entered.store(0, Ordering::SeqCst);
            candidate.context.observed.lock().unwrap().clear();
            let stale_task = TestTask::new(status);
            candidate_requests[0].kernel_task = stale_task.handle();
            candidate_results = [SliceResult::default(); 1];
            runs = [FkCpuBorrowedRunV1::default(); 2];
            run_counts = [0u32; 2];
            let generation = unsafe {
                crate::leases::fk_leases_begin(&*leases, routes.as_ptr(), routes.len(), 2)
            };
            assert_ne!(generation, 0);
            let plan = followup_plan!(
                FK_CPU_FOLLOWUP_READY_LEASE,
                &candidate_requests,
                &mut candidate_results,
                1,
                2,
                &mut runs,
                &mut run_counts,
                lanes,
                stop_handle,
                leases as usize as u64,
                0,
                generation,
            );
            let mut results = [SliceResult::default(); 2];
            let mut timings = [FkCpuLaneTimingV1::default(); 2];
            let split = begin_split(pool, &requests, &mut results, &mut timings, &plan);
            assert_ne!(split, 0);
            assert_eq!(unsafe { fk_cpu_pool_end_v1(pool, split) }, 0);
            assert_eq!(stale_task.status(), status);
            assert_eq!(candidate.context.entered.load(Ordering::SeqCst), 0);
            assert_eq!(run_counts, [0, 1]);
            assert_eq!(runs[1].elapsed_ns, 0);
            assert_eq!(candidate_results[0].exit, CPU_SLICE_EXIT_FAILURE);
            assert_eq!(
                unsafe { crate::leases::fk_leases_end(&*leases, generation) },
                1
            );
        }
        unsafe {
            crate::leases::fk_leases_drop(leases);
            fk_cpu_pool_drop_v1(pool);
        }
    }

    #[test]
    fn local_candidate_claims_waiting_task_and_rejects_ready_or_terminal() {
        let lanes = 2u32;
        let primary = TestSetup::new(lanes as usize);
        let candidate = TestSetup::new(1);
        let stop = AtomicU32::new(0);
        let stop_handle = &stop as *const AtomicU32 as usize as u64;
        let waiting_task = TestTask::new(2);
        let mut candidate_request = candidate.request(0, 1);
        candidate_request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
        candidate_request.task = 0x200;
        candidate_request.dispatch_generation = 0x900;
        candidate_request.stop = stop_handle;
        candidate_request.flags = CPU_SLICE_FLAG_NATIVE_SERVICES;
        candidate_request.kernel_task = waiting_task.handle();
        let mut candidate_requests = [candidate_request];
        let mut candidate_results = [SliceResult::default(); 1];
        let mut runs = [FkCpuBorrowedRunV1::default(); 16];
        let mut run_counts = [0u32; 2];
        let mut requests = [SliceRequest::default(), primary.request(1, lanes)];
        requests[1].pinned_cpu = 1;
        requests[1].dispatch_generation = 0x900;
        requests[1].stop = stop_handle;
        primary.context.gate_lane.store(1, Ordering::Relaxed);
        let pool = new_pool(lanes);
        let table = crate::futex::Table::default();
        let routes = [FakeLaneRoute {
            ticket: 0x511,
            allowed: 2,
            preferred: 1,
            rank: 0,
        }];
        assert_eq!(
            unsafe { crate::lanes::fk_lanes_begin(&table, routes.as_ptr().cast(), 1, 2) },
            1
        );
        let tickets = [0x511u64];
        let plan = followup_plan!(
            FK_CPU_FOLLOWUP_LOCAL_FUTEX,
            &candidate_requests,
            &mut candidate_results,
            8,
            16,
            &mut runs,
            &mut run_counts,
            lanes,
            stop_handle,
            &table as *const crate::futex::Table as usize as u64,
            tickets.as_ptr() as usize as u64,
            0,
        );
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        let split = begin_split(pool, &requests, &mut results, &mut timings, &plan);
        assert_ne!(split, 0);
        table.lanes.get().unwrap().publish(0x511);
        primary.context.gate_open.store(true, Ordering::Release);
        assert_eq!(unsafe { fk_cpu_pool_end_v1(pool, split) }, 1);
        assert_eq!(waiting_task.status(), 1);
        assert_eq!(run_counts, [0, 1]);
        assert_eq!(candidate_results[0].pc, 0x1001);
        assert_eq!(runs[8].ticket, 0x511);
        assert_eq!(candidate.context.entered.load(Ordering::SeqCst), 0b10);
        crate::lanes::fk_lanes_end(&table);

        for status in [0, 4] {
            candidate.context.entered.store(0, Ordering::SeqCst);
            candidate.context.observed.lock().unwrap().clear();
            let stale_task = TestTask::new(status);
            candidate_requests[0].kernel_task = stale_task.handle();
            candidate_results = [SliceResult::default(); 1];
            runs = [FkCpuBorrowedRunV1::default(); 16];
            run_counts = [0u32; 2];
            let table = crate::futex::Table::default();
            let routes = [FakeLaneRoute {
                ticket: 0x512,
                allowed: 2,
                preferred: 1,
                rank: 0,
            }];
            assert_eq!(
                unsafe { crate::lanes::fk_lanes_begin(&table, routes.as_ptr().cast(), 1, 2) },
                1
            );
            let tickets = [0x512u64];
            let plan = followup_plan!(
                FK_CPU_FOLLOWUP_LOCAL_FUTEX,
                &candidate_requests,
                &mut candidate_results,
                8,
                16,
                &mut runs,
                &mut run_counts,
                lanes,
                stop_handle,
                &table as *const crate::futex::Table as usize as u64,
                tickets.as_ptr() as usize as u64,
                0,
            );
            let mut results = [SliceResult::default(); 2];
            let mut timings = [FkCpuLaneTimingV1::default(); 2];
            primary.context.gate_open.store(false, Ordering::Release);
            let split = begin_split(pool, &requests, &mut results, &mut timings, &plan);
            assert_ne!(split, 0);
            table.lanes.get().unwrap().publish(0x512);
            primary.context.gate_open.store(true, Ordering::Release);
            assert_eq!(unsafe { fk_cpu_pool_end_v1(pool, split) }, 0);
            assert_eq!(stale_task.status(), status);
            assert_eq!(candidate.context.entered.load(Ordering::SeqCst), 0);
            assert_eq!(run_counts, [0, 1]);
            assert_eq!(runs[8].elapsed_ns, 0);
            assert_eq!(candidate_results[0].exit, CPU_SLICE_EXIT_FAILURE);
            crate::lanes::fk_lanes_end(&table);
        }
        unsafe { fk_cpu_pool_drop_v1(pool) };
    }

    #[test]
    fn many_candidate_validation_uses_reusable_scratch_and_detects_late_alias() {
        let lanes = 2u32;
        let candidate_count = 65536usize;
        let mut candidate_requests = Vec::with_capacity(candidate_count);
        for slot in 0..candidate_count {
            candidate_requests.push(SliceRequest {
                size: CPU_SLICE_REQUEST_SIZE as u32,
                version: CPU_SLICE_ABI_VERSION,
                kind: CPU_SLICE_KIND_AARCH64_COOPERATIVE,
                flags: 0,
                cpu: 0x1000_0000 + slot as u64,
                stop: 0,
                task: 0x2000_0000 + slot as u64,
                dispatch_generation: 7,
                address_space_generation: 11,
                budget: 16,
                lane: 0,
                lane_count: lanes,
                cache_lane: 0,
                pinned_cpu: 0,
                kernel_enter: 0,
                kernel_task: 0,
                kernel_futex: 0,
                kernel_round: 0,
            });
        }
        let mut candidate_results = vec![SliceResult::default(); candidate_count];
        let mut runs = [FkCpuBorrowedRunV1::default(); 2];
        let mut run_counts = [0u32; 2];
        let plan = followup_plan!(
            FK_CPU_FOLLOWUP_READY_LEASE,
            &candidate_requests,
            &mut candidate_results,
            1,
            2,
            &mut runs,
            &mut run_counts,
            lanes,
            0,
            0x1000,
            0,
            7,
        );
        let pool = new_pool(lanes);
        let requests = [SliceRequest::default(); 2];
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        let generation = begin_split(pool, &requests, &mut results, &mut timings, &plan);
        assert_ne!(generation, 0);
        assert_eq!(unsafe { fk_cpu_pool_end_v1(pool, generation) }, 1);

        let original_cpu = candidate_requests[candidate_count - 1].cpu;
        candidate_requests[candidate_count - 1].cpu = candidate_requests[0].cpu;
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        assert_eq!(
            begin_split(pool, &requests, &mut results, &mut timings, &plan),
            0
        );
        assert_eq!(results[0].exit, CPU_SLICE_EXIT_FAILURE);
        candidate_requests[candidate_count - 1].cpu = original_cpu;
        candidate_requests[candidate_count - 1].task = candidate_requests[0].task;
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        assert_eq!(
            begin_split(pool, &requests, &mut results, &mut timings, &plan),
            0
        );
        candidate_requests[candidate_count - 1].task = 0x2000_0000 + candidate_count as u64 - 1;
        candidate_requests[candidate_count - 1].kernel_round = candidate_requests[0].cpu;
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        assert_eq!(
            begin_split(pool, &requests, &mut results, &mut timings, &plan),
            0
        );
        candidate_requests[candidate_count - 1].kernel_round = 0;
        unsafe { fk_cpu_pool_drop_v1(pool) };
    }

    #[test]
    fn followup_early_stops_and_failure_record_runs_and_surface_errors() {
        let lanes = 2u32;
        for mode_case in 0..3 {
            let primary = TestSetup::new(lanes as usize);
            let candidate = TestSetup::new(lanes as usize);
            let stop = AtomicU32::new(0);
            let stop_handle = &stop as *const AtomicU32 as usize as u64;
            let candidate_requests: Vec<_> = (0..lanes)
                .map(|slot| {
                    let mut request = candidate.request(slot, lanes);
                    request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
                    request.task = 0x200 + slot as u64;
                    request.dispatch_generation = 0x900;
                    request.stop = stop_handle;
                    request.flags = CPU_SLICE_FLAG_NATIVE_SERVICES;
                    request
                })
                .collect();
            let mut candidate_results = [SliceResult::default(); 2];
            let mut runs = [FkCpuBorrowedRunV1::default(); 16];
            let mut run_counts = [0u32; 2];
            let mut requests = [SliceRequest::default(), primary.request(1, lanes)];
            requests[1].pinned_cpu = 1;
            requests[1].dispatch_generation = 0x900;
            requests[1].stop = stop_handle;
            let mut results = [SliceResult::default(); 2];
            let mut timings = [FkCpuLaneTimingV1::default(); 2];
            let tickets = [0x311u64, 0x322u64];
            let routes = [
                FakeLaneRoute {
                    ticket: 0x311,
                    allowed: 2,
                    preferred: 1,
                    rank: 0,
                },
                FakeLaneRoute {
                    ticket: 0x322,
                    allowed: 2,
                    preferred: 1,
                    rank: 0,
                },
            ];
            let table = crate::futex::Table::default();
            assert_eq!(
                unsafe {
                    crate::lanes::fk_lanes_begin(&table, routes.as_ptr().cast(), routes.len(), 2)
                },
                1
            );
            primary.context.gate_lane.store(1, Ordering::Relaxed);
            if mode_case == 0 {
                candidate
                    .context
                    .deferred_interrupts
                    .store(1, Ordering::Relaxed);
            } else if mode_case == 1 {
                candidate.context.stop_requested.store(2, Ordering::Relaxed);
            } else {
                candidate.context.reject_lane.store(1, Ordering::Relaxed);
            }
            let plan = followup_plan!(
                FK_CPU_FOLLOWUP_LOCAL_FUTEX,
                &candidate_requests,
                &mut candidate_results,
                8,
                16,
                &mut runs,
                &mut run_counts,
                lanes,
                stop_handle,
                &table as *const crate::futex::Table as usize as u64,
                tickets.as_ptr() as usize as u64,
                0,
            );
            let pool = new_pool(lanes);
            let generation = begin_split(pool, &requests, &mut results, &mut timings, &plan);
            assert_ne!(generation, 0);
            table.lanes.get().unwrap().publish(0x311);
            table.lanes.get().unwrap().publish(0x322);
            primary.context.gate_open.store(true, Ordering::Release);
            let end = unsafe { fk_cpu_pool_end_v1(pool, generation) };
            assert_eq!(run_counts, [0, 1], "case {mode_case}");
            assert_eq!(runs[8].size, BORROWED_RUN_SIZE as u32);
            assert_eq!(runs[8].slot, 0);
            assert_eq!(runs[8].ticket, 0x311);
            if mode_case == 2 {
                assert_eq!(end, 0);
                assert_eq!(candidate_results[0].exit, CPU_SLICE_EXIT_FAILURE);
                // Pool is reusable after a failed closed round.
                primary.context.gate_lane.store(-1, Ordering::Relaxed);
                let mut next = [SliceRequest::default(), primary.request(1, lanes)];
                next[1].pinned_cpu = 1;
                let mut next_results = [SliceResult::default(); 2];
                let mut next_timings = [FkCpuLaneTimingV1::default(); 2];
                let next_gen = begin_split(
                    pool,
                    &next,
                    &mut next_results,
                    &mut next_timings,
                    std::ptr::null(),
                );
                assert_ne!(next_gen, 0);
                assert_eq!(unsafe { fk_cpu_pool_end_v1(pool, next_gen) }, 1);
            } else {
                assert_eq!(end, 1);
                assert_eq!(candidate_results[0].exit, CPU_SLICE_EXIT_BUDGET);
                assert_eq!(candidate_results[1].exit, 0);
            }
            crate::lanes::fk_lanes_end(&table);
            unsafe { fk_cpu_pool_drop_v1(pool) };
        }
    }

    #[test]
    fn independent_pure_budget_continuation_runs_before_blocked_primary_release() {
        let lanes = 2u32;
        let primary = TestSetup::new(lanes as usize);
        let pool = new_pool(lanes);
        let mut requests = [primary.request(0, lanes), primary.request(1, lanes)];
        requests[0].kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
        requests[0].flags = CPU_SLICE_FLAG_STEPPING;
        requests[0].pinned_cpu = 0;
        requests[1].kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
        requests[1].pinned_cpu = 1;
        primary.context.gate_lane.store(0, Ordering::Relaxed);
        primary.context.gate_open.store(false, Ordering::Release);
        primary.context.consumed_work.store(100, Ordering::Relaxed);
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        let observed = &primary.context.observed;
        let gate_open = &primary.context.gate_open;
        let fresh_before_release = AtomicBool::new(false);
        let (_generation, end) = thread::scope(|scope| {
            let watcher = scope.spawn(|| {
                let deadline = Instant::now() + Duration::from_secs(2);
                loop {
                    let lane1_calls = observed
                        .lock()
                        .unwrap()
                        .iter()
                        .filter(|record| record.lane == 1 && record.task == 0x101)
                        .count();
                    if lane1_calls >= 2 {
                        fresh_before_release
                            .store(!gate_open.load(Ordering::Acquire), Ordering::Release);
                        break;
                    }
                    if Instant::now() >= deadline {
                        break;
                    }
                    thread::yield_now();
                }
                gate_open.store(true, Ordering::Release);
            });
            let generation = unsafe {
                fk_cpu_pool_begin_v2(
                    pool,
                    requests.as_ptr(),
                    results.as_mut_ptr(),
                    timings.as_mut_ptr(),
                    lanes,
                    std::ptr::null(),
                    100,
                )
            };
            assert_ne!(generation, 0);
            let end = unsafe { fk_cpu_pool_end_v1(pool, generation) };
            watcher.join().unwrap();
            (generation, end)
        });
        assert_eq!(end, 1);
        assert!(fresh_before_release.load(Ordering::Acquire));
        assert!(!primary.context.timed_out.load(Ordering::Acquire));
        assert_eq!(results[0].consumed_work, 100);
        assert_eq!(results[1].consumed_work, 200);
        assert!(timings[1].elapsed_ns > 0);
        let lane1_calls = primary
            .context
            .observed
            .lock()
            .unwrap()
            .iter()
            .filter(|record| record.lane == 1)
            .count();
        assert_eq!(lane1_calls, 2);
        unsafe { fk_cpu_pool_drop_v1(pool) };
    }

    #[test]
    fn independent_ready_lease_fresh_jobs_steal_before_blocked_primary_release() {
        let lanes = 2u32;
        let primary = TestSetup::new(lanes as usize);
        let candidate = TestSetup::new(lanes as usize);
        let stop = AtomicU32::new(0);
        let stop_handle = &stop as *const AtomicU32 as usize as u64;
        let mut requests = [primary.request(0, lanes), primary.request(1, lanes)];
        for request in &mut requests {
            request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
            request.pinned_cpu = request.lane;
            request.dispatch_generation = 0x900;
            request.stop = stop_handle;
        }
        primary.context.gate_lane.store(0, Ordering::Relaxed);
        primary.context.gate_open.store(false, Ordering::Release);
        let candidate_requests: Vec<_> = (0..2)
            .map(|slot| {
                let mut request = candidate.request(slot, lanes);
                request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
                request.task = 0x200 + slot as u64;
                request.dispatch_generation = 0x900;
                request.stop = stop_handle;
                request
            })
            .collect();
        let leases = crate::leases::fk_leases_new();
        let routes = [
            crate::leases::Route {
                allowed: 2,
                slot: 0,
                rank: 0,
            },
            crate::leases::Route {
                allowed: 2,
                slot: 1,
                rank: 0,
            },
        ];
        let lease_generation =
            unsafe { crate::leases::fk_leases_begin(&*leases, routes.as_ptr(), routes.len(), 2) };
        assert_ne!(lease_generation, 0);
        let mut candidate_results = [SliceResult::default(); 2];
        let mut runs = [FkCpuBorrowedRunV1::default(); 4];
        let mut run_counts = [0u32; 2];
        let plan = followup_plan!(
            FK_CPU_FOLLOWUP_READY_LEASE,
            &candidate_requests,
            &mut candidate_results,
            2,
            4,
            &mut runs,
            &mut run_counts,
            lanes,
            stop_handle,
            leases as usize as u64,
            0,
            lease_generation,
        );
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        let pool = new_pool(lanes);
        let observed = &candidate.context.observed;
        let gate_open = &primary.context.gate_open;
        let fresh_before_release = AtomicBool::new(false);
        let (_generation, end) = thread::scope(|scope| {
            let watcher = scope.spawn(|| {
                let deadline = Instant::now() + Duration::from_secs(2);
                loop {
                    let records = observed.lock().unwrap();
                    let saw_first = records.iter().any(|record| record.task == 0x200);
                    let saw_second = records.iter().any(|record| record.task == 0x201);
                    drop(records);
                    if saw_first && saw_second {
                        fresh_before_release
                            .store(!gate_open.load(Ordering::Acquire), Ordering::Release);
                        break;
                    }
                    if Instant::now() >= deadline {
                        break;
                    }
                    thread::yield_now();
                }
                gate_open.store(true, Ordering::Release);
            });
            let generation = unsafe {
                fk_cpu_pool_begin_v2(
                    pool,
                    requests.as_ptr(),
                    results.as_mut_ptr(),
                    timings.as_mut_ptr(),
                    lanes,
                    &plan,
                    0,
                )
            };
            assert_ne!(generation, 0);
            let end = unsafe { fk_cpu_pool_end_v1(pool, generation) };
            watcher.join().unwrap();
            (generation, end)
        });
        assert_eq!(end, 1);
        assert!(fresh_before_release.load(Ordering::Acquire));
        assert_eq!(run_counts, [0, 2]);
        let executed = candidate.context.observed.lock().unwrap().clone();
        assert_eq!(executed.len(), 2);
        assert!(executed.iter().all(|record| record.lane == 1));
        let mut slots: Vec<_> = runs[2..4].iter().map(|run| run.slot).collect();
        slots.sort_unstable();
        assert_eq!(slots, vec![0, 1]);
        assert!(runs[2..4]
            .iter()
            .all(|run| run.kind == 1 && run.lane == 1 && run.elapsed_ns > 0));
        assert_eq!(candidate_results[0].exit, CPU_SLICE_EXIT_BUDGET);
        assert_eq!(candidate_results[1].exit, CPU_SLICE_EXIT_BUDGET);
        assert_eq!(
            unsafe { crate::leases::fk_leases_end(&*leases, lease_generation) },
            2
        );
        unsafe { crate::leases::fk_leases_drop(leases) };
        unsafe { fk_cpu_pool_drop_v1(pool) };
    }

    #[test]
    fn independent_continuation_stops_on_urgent_ingress_before_release() {
        let lanes = 2u32;
        let primary = TestSetup::new(lanes as usize);
        let stop = AtomicU32::new(0);
        let stop_handle = &stop as *const AtomicU32 as usize as u64;
        let pool = new_pool(lanes);
        let mut requests = [primary.request(0, lanes), primary.request(1, lanes)];
        for request in &mut requests {
            request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
            request.stop = stop_handle;
        }
        requests[0].flags = CPU_SLICE_FLAG_STEPPING;
        requests[0].pinned_cpu = 0;
        requests[1].pinned_cpu = 1;
        primary.context.gate_lane.store(0, Ordering::Relaxed);
        primary.context.gate_open.store(false, Ordering::Release);
        primary.context.consumed_work.store(10, Ordering::Relaxed);
        primary
            .context
            .urgent_after_calls
            .store(2, Ordering::Relaxed);
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        let observed = &primary.context.observed;
        let gate_open = &primary.context.gate_open;
        let fresh_before_release = AtomicBool::new(false);
        let (_generation, end) = thread::scope(|scope| {
            let watcher = scope.spawn(|| {
                let deadline = Instant::now() + Duration::from_secs(2);
                loop {
                    let calls = observed
                        .lock()
                        .unwrap()
                        .iter()
                        .filter(|record| record.lane == 1)
                        .count();
                    if calls >= 2 {
                        fresh_before_release
                            .store(!gate_open.load(Ordering::Acquire), Ordering::Release);
                        break;
                    }
                    if Instant::now() >= deadline {
                        break;
                    }
                    thread::yield_now();
                }
                gate_open.store(true, Ordering::Release);
            });
            let generation = unsafe {
                fk_cpu_pool_begin_v2(
                    pool,
                    requests.as_ptr(),
                    results.as_mut_ptr(),
                    timings.as_mut_ptr(),
                    lanes,
                    std::ptr::null(),
                    1_000_000,
                )
            };
            assert_ne!(generation, 0);
            let end = unsafe { fk_cpu_pool_end_v1(pool, generation) };
            watcher.join().unwrap();
            (generation, end)
        });
        assert_eq!(end, 1);
        assert!(fresh_before_release.load(Ordering::Acquire));
        assert!(!primary.context.timed_out.load(Ordering::Acquire));
        let lane1_calls = primary
            .context
            .observed
            .lock()
            .unwrap()
            .iter()
            .filter(|record| record.lane == 1)
            .count();
        assert_eq!(lane1_calls, 2);
        assert_eq!(results[1].consumed_work, 20);
        assert_ne!(results[1].stop_requested & 2, 0);
        assert_ne!(stop.load(Ordering::Acquire) & 2, 0);
        unsafe { fk_cpu_pool_drop_v1(pool) };
    }

    #[test]
    fn independent_continuation_honors_deadline_before_release() {
        let lanes = 2u32;
        let primary = TestSetup::new(lanes as usize);
        let pool = new_pool(lanes);
        let mut requests = [primary.request(0, lanes), primary.request(1, lanes)];
        for request in &mut requests {
            request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
        }
        requests[0].flags = CPU_SLICE_FLAG_STEPPING;
        requests[0].pinned_cpu = 0;
        requests[1].pinned_cpu = 1;
        primary.context.gate_lane.store(0, Ordering::Relaxed);
        primary.context.gate_open.store(false, Ordering::Release);
        primary.context.consumed_work.store(100, Ordering::Relaxed);
        primary.context.delay_lane.store(1, Ordering::Relaxed);
        primary
            .context
            .delay_nanos
            .store(5_000_000, Ordering::Relaxed);
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        let observed = &primary.context.observed;
        let gate_open = &primary.context.gate_open;
        let fresh_before_release = AtomicBool::new(false);
        let (_generation, end) = thread::scope(|scope| {
            let watcher = scope.spawn(|| {
                let deadline = Instant::now() + Duration::from_secs(2);
                loop {
                    let calls = observed
                        .lock()
                        .unwrap()
                        .iter()
                        .filter(|record| record.lane == 1)
                        .count();
                    if calls >= 2 {
                        fresh_before_release
                            .store(!gate_open.load(Ordering::Acquire), Ordering::Release);
                        break;
                    }
                    if Instant::now() >= deadline {
                        break;
                    }
                    thread::yield_now();
                }
                gate_open.store(true, Ordering::Release);
            });
            let generation = unsafe {
                fk_cpu_pool_begin_v2(
                    pool,
                    requests.as_ptr(),
                    results.as_mut_ptr(),
                    timings.as_mut_ptr(),
                    lanes,
                    std::ptr::null(),
                    1_000_000,
                )
            };
            assert_ne!(generation, 0);
            let end = unsafe { fk_cpu_pool_end_v1(pool, generation) };
            watcher.join().unwrap();
            (generation, end)
        });
        assert_eq!(end, 1);
        assert!(fresh_before_release.load(Ordering::Acquire));
        assert!(!primary.context.timed_out.load(Ordering::Acquire));
        let lane1_calls = primary
            .context
            .observed
            .lock()
            .unwrap()
            .iter()
            .filter(|record| record.lane == 1)
            .count();
        assert_eq!(lane1_calls, 2);
        assert_eq!(results[1].consumed_work, 200);
        assert!(timings[1].elapsed_ns >= 5_000_000);
        unsafe { fk_cpu_pool_drop_v1(pool) };
    }

    fn bounded_wait(mut condition: impl FnMut() -> bool, label: &str) {
        let deadline = Instant::now() + Duration::from_secs(2);
        while !condition() {
            assert!(Instant::now() < deadline, "{label}");
            thread::yield_now();
        }
    }

    struct ActivePoolGuard<'a> {
        pool: *mut CpuPool,
        generation: u64,
        gate: Option<&'a AtomicBool>,
    }

    impl<'a> ActivePoolGuard<'a> {
        fn new(pool: *mut CpuPool) -> Self {
            Self {
                pool,
                generation: 0,
                gate: None,
            }
        }

        fn with_gate(pool: *mut CpuPool, gate: &'a AtomicBool) -> Self {
            Self {
                pool,
                generation: 0,
                gate: Some(gate),
            }
        }

        fn activate(&mut self, generation: u64) {
            if generation != 0 {
                self.generation = generation;
            }
        }

        fn advance(&mut self, mode: u32) -> i32 {
            if self.generation == 0 {
                return -1;
            }
            let result = unsafe { fk_cpu_pool_advance_v1(self.pool, self.generation, mode) };
            if matches!(result, 0 | 1) {
                self.generation = 0;
            }
            result
        }

        fn advance_until_terminal(&mut self) -> i32 {
            let deadline = Instant::now() + Duration::from_secs(2);
            loop {
                let result = self.advance(1);
                match result {
                    -1..=1 => return result,
                    3 => assert!(
                        Instant::now() < deadline,
                        "advance made no terminal progress"
                    ),
                    2 => {
                        assert!(Instant::now() < deadline, "advance stayed pending");
                        thread::yield_now();
                    }
                    other => return other,
                }
            }
        }
    }

    impl Drop for ActivePoolGuard<'_> {
        fn drop(&mut self) {
            if let Some(gate) = self.gate {
                gate.store(true, Ordering::Release);
            }
            let generation = std::mem::take(&mut self.generation);
            if !self.pool.is_null() {
                if generation != 0 {
                    let deadline = Instant::now() + Duration::from_secs(2);
                    loop {
                        let result = unsafe { fk_cpu_pool_advance_v1(self.pool, generation, 1) };
                        match result {
                            -1..=1 => break,
                            3 => {
                                if Instant::now() >= deadline {
                                    let _ =
                                        unsafe { fk_cpu_pool_advance_v1(self.pool, generation, 2) };
                                    break;
                                }
                            }
                            2 => {
                                if Instant::now() >= deadline {
                                    let _ =
                                        unsafe { fk_cpu_pool_advance_v1(self.pool, generation, 2) };
                                    break;
                                }
                                thread::yield_now();
                            }
                            _ => break,
                        }
                    }
                }
                // SAFETY: terminal drain (or a rejected generation) precedes
                // pool drop; all backing locals declared before this guard stay
                // live until after this Drop returns.
                unsafe { fk_cpu_pool_drop_v1(self.pool) };
                self.pool = std::ptr::null_mut();
            }
        }
    }

    fn open_gate_on_urgent_stop(
        stop: &AtomicU32,
        gate: &AtomicBool,
        observed: &AtomicBool,
    ) -> bool {
        let deadline = Instant::now() + Duration::from_secs(2);
        loop {
            if stop.load(Ordering::Acquire) & 2 != 0 {
                observed.store(true, Ordering::Release);
                gate.store(true, Ordering::Release);
                return true;
            }
            if Instant::now() >= deadline {
                gate.store(true, Ordering::Release);
                return false;
            }
            thread::yield_now();
        }
    }

    #[test]
    fn advance_mode_zero_and_one_process_one_without_joining_held_worker() {
        let lanes = 2u32;
        {
            let setup = TestSetup::new(lanes as usize);
            setup.context.gate_lane.store(1, Ordering::Relaxed);
            setup.context.gate_open.store(false, Ordering::Release);
            let pool = new_pool(lanes);
            let requests = [setup.request(0, lanes), setup.request(1, lanes)];
            let mut results = [SliceResult::default(); 2];
            let mut timings = [FkCpuLaneTimingV1::default(); 2];
            let mut guard = ActivePoolGuard::with_gate(pool, &setup.context.gate_open);
            let generation = begin_split(
                pool,
                &requests,
                &mut results,
                &mut timings,
                std::ptr::null(),
            );
            guard.activate(generation);
            assert_ne!(generation, 0);
            bounded_wait(
                || setup.context.entered.load(Ordering::SeqCst) == 0b11,
                "both lanes enter before mode zero",
            );
            let deadline = Instant::now() + Duration::from_secs(2);
            let mut result = guard.advance(0);
            assert!(result == 2 || result == 3, "mode zero returned {result}");
            while result == 2 {
                assert!(
                    Instant::now() < deadline,
                    "lane zero completion was not observed"
                );
                thread::yield_now();
                result = guard.advance(0);
            }
            assert_eq!(result, 3);
            assert!(!setup.context.gate_open.load(Ordering::Acquire));
            assert_eq!(results[0].exit, CPU_SLICE_EXIT_BUDGET);
            assert_eq!(setup.context.completed.load(Ordering::SeqCst) & 0b10, 0);
            assert_eq!(guard.advance(0), 2);
            setup.context.gate_open.store(true, Ordering::Release);
            assert_eq!(guard.advance(1), 1);
            assert_eq!(results[1].exit, CPU_SLICE_EXIT_BUDGET);
            drop(guard);
        }

        {
            let setup = TestSetup::new(lanes as usize);
            setup.context.gate_lane.store(1, Ordering::Relaxed);
            setup.context.gate_open.store(false, Ordering::Release);
            let pool = new_pool(lanes);
            let requests = [setup.request(0, lanes), setup.request(1, lanes)];
            let mut results = [SliceResult::default(); 2];
            let mut timings = [FkCpuLaneTimingV1::default(); 2];
            let mut guard = ActivePoolGuard::with_gate(pool, &setup.context.gate_open);
            let generation = begin_split(
                pool,
                &requests,
                &mut results,
                &mut timings,
                std::ptr::null(),
            );
            guard.activate(generation);
            assert_ne!(generation, 0);
            bounded_wait(
                || setup.context.entered.load(Ordering::SeqCst) == 0b11,
                "both lanes enter before mode one",
            );
            assert_eq!(guard.advance(1), 3);
            assert!(!setup.context.gate_open.load(Ordering::Acquire));
            assert_eq!(results[0].exit, CPU_SLICE_EXIT_BUDGET);
            assert_eq!(setup.context.completed.load(Ordering::SeqCst) & 0b10, 0);
            setup.context.gate_open.store(true, Ordering::Release);
            assert_eq!(guard.advance(1), 1);
            assert_eq!(results[1].exit, CPU_SLICE_EXIT_BUDGET);
            drop(guard);
        }
    }

    #[test]
    fn advance_mode_two_drains_pure_budget_without_continuation() {
        let lanes = 2u32;
        let setup = TestSetup::new(lanes as usize);
        let stop = AtomicU32::new(0);
        let stop_handle = &stop as *const AtomicU32 as usize as u64;
        let mut requests = [setup.request(0, lanes), setup.request(1, lanes)];
        for request in &mut requests {
            request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
            request.stop = stop_handle;
            request.pinned_cpu = request.lane;
        }
        setup.context.gate_lane.store(0, Ordering::Relaxed);
        setup.context.gate_open.store(false, Ordering::Release);
        setup.context.consumed_work.store(10, Ordering::Relaxed);
        let pool = new_pool(lanes);
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        let mut guard = ActivePoolGuard::with_gate(pool, &setup.context.gate_open);
        let generation = unsafe {
            fk_cpu_pool_begin_v2(
                pool,
                requests.as_ptr(),
                results.as_mut_ptr(),
                timings.as_mut_ptr(),
                lanes,
                std::ptr::null(),
                1_000,
            )
        };
        guard.activate(generation);
        assert_ne!(generation, 0);
        bounded_wait(
            || setup.context.entered.load(Ordering::SeqCst) == 0b11,
            "primary cohort enters",
        );
        let saw_stop = AtomicBool::new(false);
        let result = thread::scope(|scope| {
            let watcher = scope
                .spawn(|| open_gate_on_urgent_stop(&stop, &setup.context.gate_open, &saw_stop));
            let result = guard.advance(2);
            let saw_stop = watcher.join().unwrap();
            (result, saw_stop)
        });
        assert_eq!(result.0, 1);
        assert!(result.1);
        assert!(saw_stop.load(Ordering::Acquire));
        assert_ne!(stop.load(Ordering::Acquire) & 2, 0);
        assert_eq!(setup.context.observed.lock().unwrap().len(), 2);
        assert_eq!(results[0].exit, CPU_SLICE_EXIT_BUDGET);
        assert_eq!(results[1].exit, CPU_SLICE_EXIT_BUDGET);
        assert_eq!(results[0].consumed_work, 10);
        assert_eq!(results[1].consumed_work, 10);
        assert_eq!(guard.advance(0), -1);
        drop(guard);
    }

    #[test]
    fn advance_mode_two_forbids_ready_lease_and_local_followups() {
        for local_futex in [false, true] {
            let lanes = 2u32;
            let primary = TestSetup::new(lanes as usize);
            let candidate = TestSetup::new(lanes as usize);
            let stop = AtomicU32::new(0);
            let stop_handle = &stop as *const AtomicU32 as usize as u64;
            let mut requests = [primary.request(0, lanes), primary.request(1, lanes)];
            for request in &mut requests {
                request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
                request.stop = stop_handle;
                request.dispatch_generation = 0x900;
                request.pinned_cpu = request.lane;
            }
            let candidate_requests: Vec<_> = (0..lanes)
                .map(|slot| {
                    let mut request = candidate.request(slot, lanes);
                    request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
                    request.task = 0x200 + slot as u64;
                    request.dispatch_generation = 0x900;
                    request.stop = stop_handle;
                    request
                })
                .collect();
            let mut candidate_results = [SliceResult::default(); 2];
            let mut runs = [FkCpuBorrowedRunV1::default(); 16];
            let mut run_counts = [0u32; 2];
            let plan;
            let leases;
            let table = crate::futex::Table::default();
            let tickets = [0x311u64, 0x322u64];
            if local_futex {
                let routes = [
                    FakeLaneRoute {
                        ticket: 0x311,
                        allowed: 2,
                        preferred: 1,
                        rank: 0,
                    },
                    FakeLaneRoute {
                        ticket: 0x322,
                        allowed: 2,
                        preferred: 1,
                        rank: 0,
                    },
                ];
                assert_eq!(
                    unsafe {
                        crate::lanes::fk_lanes_begin(
                            &table,
                            routes.as_ptr().cast(),
                            routes.len(),
                            2,
                        )
                    },
                    1
                );
                table.lanes.get().unwrap().publish(0x311);
                table.lanes.get().unwrap().publish(0x322);
                leases = std::ptr::null_mut();
                plan = followup_plan!(
                    FK_CPU_FOLLOWUP_LOCAL_FUTEX,
                    &candidate_requests,
                    &mut candidate_results,
                    8,
                    16,
                    &mut runs,
                    &mut run_counts,
                    lanes,
                    stop_handle,
                    &table as *const crate::futex::Table as usize as u64,
                    tickets.as_ptr() as usize as u64,
                    0,
                );
            } else {
                leases = crate::leases::fk_leases_new();
                let routes = [
                    crate::leases::Route {
                        allowed: 2,
                        slot: 0,
                        rank: 0,
                    },
                    crate::leases::Route {
                        allowed: 2,
                        slot: 1,
                        rank: 0,
                    },
                ];
                let lease_generation = unsafe {
                    crate::leases::fk_leases_begin(&*leases, routes.as_ptr(), routes.len(), 2)
                };
                assert_ne!(lease_generation, 0);
                plan = followup_plan!(
                    FK_CPU_FOLLOWUP_READY_LEASE,
                    &candidate_requests,
                    &mut candidate_results,
                    2,
                    4,
                    &mut runs,
                    &mut run_counts,
                    lanes,
                    stop_handle,
                    leases as usize as u64,
                    0,
                    lease_generation,
                );
            }
            primary.context.gate_lane.store(0, Ordering::Relaxed);
            primary.context.gate_open.store(false, Ordering::Release);
            let pool = new_pool(lanes);
            let mut results = [SliceResult::default(); 2];
            let mut timings = [FkCpuLaneTimingV1::default(); 2];
            let mut guard = ActivePoolGuard::with_gate(pool, &primary.context.gate_open);
            let generation = begin_split(pool, &requests, &mut results, &mut timings, &plan);
            guard.activate(generation);
            assert_ne!(generation, 0);
            bounded_wait(
                || primary.context.entered.load(Ordering::SeqCst) == 0b11,
                "plan cohort enters",
            );
            let saw_stop = AtomicBool::new(false);
            let result = thread::scope(|scope| {
                let watcher = scope.spawn(|| {
                    open_gate_on_urgent_stop(&stop, &primary.context.gate_open, &saw_stop)
                });
                let result = guard.advance(2);
                let saw_stop = watcher.join().unwrap();
                (result, saw_stop)
            });
            assert_eq!(result.0, 1, "local_futex={local_futex}");
            assert!(result.1, "local_futex={local_futex}");
            assert_ne!(stop.load(Ordering::Acquire) & 2, 0);
            assert_eq!(run_counts, [0, 0], "local_futex={local_futex}");
            assert_eq!(candidate.context.entered.load(Ordering::SeqCst), 0);
            assert!(candidate.context.observed.lock().unwrap().is_empty());
            assert_eq!(results[0].exit, CPU_SLICE_EXIT_BUDGET);
            assert_eq!(results[1].exit, CPU_SLICE_EXIT_BUDGET);
            if local_futex {
                crate::lanes::fk_lanes_end(&table);
            } else {
                unsafe { crate::leases::fk_leases_drop(leases) };
            }
            drop(guard);
        }
    }

    #[test]
    fn advance_rejects_stale_malformed_and_duplicate_without_clearing_newer_round() {
        let lanes = 2u32;
        let setup = TestSetup::new(lanes as usize);
        let pool = new_pool(lanes);
        let requests = [setup.request(0, lanes), setup.request(1, lanes)];
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        let second_requests = [setup.request(0, lanes), setup.request(1, lanes)];
        let mut second_results = [SliceResult::default(); 2];
        let mut second_timings = [FkCpuLaneTimingV1::default(); 2];
        let mut other_results = [SliceResult::default(); 2];
        let mut other_timings = [FkCpuLaneTimingV1::default(); 2];
        let mut guard = ActivePoolGuard::with_gate(pool, &setup.context.gate_open);
        let first = begin_split(
            pool,
            &requests,
            &mut results,
            &mut timings,
            std::ptr::null(),
        );
        guard.activate(first);
        assert_ne!(first, 0);
        assert_eq!(guard.advance_until_terminal(), 1);

        setup.context.entered.store(0, Ordering::SeqCst);
        setup.context.completed.store(0, Ordering::SeqCst);
        setup.context.observed.lock().unwrap().clear();
        setup.context.gate_lane.store(0, Ordering::Relaxed);
        setup.context.gate_open.store(false, Ordering::Release);
        let second = begin_split(
            pool,
            &second_requests,
            &mut second_results,
            &mut second_timings,
            std::ptr::null(),
        );
        guard.activate(second);
        assert_ne!(second, 0);
        bounded_wait(
            || setup.context.entered.load(Ordering::SeqCst) & 1 != 0,
            "newer round lane zero entered",
        );
        for mode in [0u32, 1, 2, 3] {
            assert_eq!(
                unsafe { fk_cpu_pool_advance_v1(pool, first, mode) },
                -1,
                "stale mode {mode}"
            );
        }
        for mode in [4u32, u32::MAX] {
            assert_eq!(
                unsafe { fk_cpu_pool_advance_v1(pool, second, mode) },
                -1,
                "malformed mode {mode}"
            );
        }
        assert_eq!(unsafe { fk_cpu_pool_advance_v1(pool, 0, 0) }, -1);
        assert_eq!(
            unsafe { fk_cpu_pool_advance_v1(std::ptr::null_mut(), second, 0) },
            -1
        );
        assert_eq!(
            begin_split(
                pool,
                &second_requests,
                &mut other_results,
                &mut other_timings,
                std::ptr::null()
            ),
            0
        );
        assert_eq!(other_results[0].size, 0);
        assert_eq!(other_timings[0].size, 0);
        setup.context.gate_open.store(true, Ordering::Release);
        assert_eq!(guard.advance_until_terminal(), 1);
        assert_eq!(second_results[0].exit, CPU_SLICE_EXIT_BUDGET);
        assert_eq!(second_results[1].exit, CPU_SLICE_EXIT_BUDGET);
        assert_eq!(guard.advance(0), -1);
        assert_eq!(unsafe { fk_cpu_pool_advance_v1(pool, second, 0) }, -1);
        assert_eq!(unsafe { fk_cpu_pool_advance_v1(pool, first, 2) }, -1);
        drop(guard);
    }

    #[test]
    fn advance_distinguishes_failed_drain_from_stale_rejection() {
        let lanes = 2u32;
        let setup = TestSetup::new(lanes as usize);
        setup.context.reject_lane.store(0, Ordering::Relaxed);
        let pool = new_pool(lanes);
        let requests = [setup.request(0, lanes), setup.request(1, lanes)];
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        let mut next_results = [SliceResult::default(); 2];
        let mut next_timings = [FkCpuLaneTimingV1::default(); 2];
        let mut guard = ActivePoolGuard::new(pool);
        let generation = begin_split(
            pool,
            &requests,
            &mut results,
            &mut timings,
            std::ptr::null(),
        );
        guard.activate(generation);
        assert_ne!(generation, 0);
        assert_eq!(guard.advance(2), 0);
        assert_eq!(results[0].exit, CPU_SLICE_EXIT_FAILURE);
        assert_eq!(results[1].exit, CPU_SLICE_EXIT_BUDGET);
        assert_eq!(guard.advance(0), -1);
        assert_eq!(guard.advance(2), -1);
        setup.context.reject_lane.store(-1, Ordering::Relaxed);
        let next = begin_split(
            pool,
            &requests,
            &mut next_results,
            &mut next_timings,
            std::ptr::null(),
        );
        guard.activate(next);
        assert_ne!(next, 0);
        assert_eq!(guard.advance_until_terminal(), 1);
        drop(guard);
    }

    #[test]
    fn advance_inline_handles_missing_driver_and_fresh_followups() {
        let pool = new_pool(1);
        let setup = TestSetup::new(1);
        setup.context.consumed_work.store(10, Ordering::Relaxed);
        let mut request = setup.request(0, 1);
        request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
        let requests = [request];
        let mut missing_results = [SliceResult::default(); 1];
        let mut missing_timings = [FkCpuLaneTimingV1::default(); 1];
        let mut mode_results = [[SliceResult::default(); 1]; 2];
        let mut mode_timings = [[FkCpuLaneTimingV1::default(); 1]; 2];
        let mut guard = ActivePoolGuard::new(pool);
        let missing = unsafe {
            fk_cpu_pool_begin_v2(
                pool,
                requests.as_ptr(),
                missing_results.as_mut_ptr(),
                missing_timings.as_mut_ptr(),
                1,
                std::ptr::null(),
                10,
            )
        };
        guard.activate(missing);
        assert_ne!(missing, 0);
        assert_eq!(guard.advance(1), 0);
        assert_eq!(missing_results[0].exit, CPU_SLICE_EXIT_FAILURE);
        assert!(setup.context.observed.lock().unwrap().is_empty());
        assert_eq!(guard.advance(1), -1);

        for (index, mode) in [0u32, 1].into_iter().enumerate() {
            setup.context.entered.store(0, Ordering::SeqCst);
            setup.context.completed.store(0, Ordering::SeqCst);
            setup.context.observed.lock().unwrap().clear();
            let results = &mut mode_results[index];
            let timings = &mut mode_timings[index];
            let generation = unsafe {
                fk_cpu_pool_begin_v2(
                    pool,
                    requests.as_ptr(),
                    results.as_mut_ptr(),
                    timings.as_mut_ptr(),
                    1,
                    std::ptr::null(),
                    10,
                )
            };
            guard.activate(generation);
            assert_ne!(generation, 0);
            assert_eq!(unsafe { fk_cpu_pool_inline_v1(pool, generation) }, 1);
            assert_eq!(guard.advance(mode), 3);
            assert_eq!(setup.context.observed.lock().unwrap().len(), 2);
            assert_eq!(guard.advance(mode), 1);
            assert_eq!(setup.context.observed.lock().unwrap().len(), 2);
            assert_eq!(results[0].exit, CPU_SLICE_EXIT_BUDGET);
            assert_eq!(results[0].consumed_work, 20);
            assert_eq!(timings[0].size, LANE_TIMING_SIZE as u32);
            assert!(timings[0].elapsed_ns > 0);
        }
        drop(guard);
    }

    #[test]
    fn advance_retires_ready_lease_followup_before_held_peer_returns() {
        let lanes = 2u32;
        let primary = TestSetup::new(lanes as usize);
        let candidate = TestSetup::new(lanes as usize);
        let stop = AtomicU32::new(0);
        let stop_handle = &stop as *const AtomicU32 as usize as u64;
        let mut requests = [primary.request(0, lanes), primary.request(1, lanes)];
        for request in &mut requests {
            request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
            request.stop = stop_handle;
            request.dispatch_generation = 0x900;
            request.pinned_cpu = request.lane;
        }
        let candidate_requests: Vec<_> = (0..lanes)
            .map(|slot| {
                let mut request = candidate.request(slot, lanes);
                request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
                request.task = 0x200 + slot as u64;
                request.dispatch_generation = 0x900;
                request.stop = stop_handle;
                request
            })
            .collect();
        let leases = crate::leases::fk_leases_new();
        let routes = [
            crate::leases::Route {
                allowed: 2,
                slot: 0,
                rank: 0,
            },
            crate::leases::Route {
                allowed: 2,
                slot: 1,
                rank: 0,
            },
        ];
        let lease_generation =
            unsafe { crate::leases::fk_leases_begin(&*leases, routes.as_ptr(), routes.len(), 2) };
        assert_ne!(lease_generation, 0);
        let mut candidate_results = [SliceResult::default(); 2];
        let mut runs = [FkCpuBorrowedRunV1::default(); 4];
        let mut run_counts = [0u32; 2];
        let plan = followup_plan!(
            FK_CPU_FOLLOWUP_READY_LEASE,
            &candidate_requests,
            &mut candidate_results,
            2,
            4,
            &mut runs,
            &mut run_counts,
            lanes,
            stop_handle,
            leases as usize as u64,
            0,
            lease_generation,
        );
        primary.context.gate_lane.store(0, Ordering::Relaxed);
        primary.context.gate_open.store(false, Ordering::Release);
        let pool = new_pool(lanes);
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        let mut guard = ActivePoolGuard::with_gate(pool, &primary.context.gate_open);
        let generation = begin_split(pool, &requests, &mut results, &mut timings, &plan);
        guard.activate(generation);
        assert_ne!(generation, 0);
        bounded_wait(
            || primary.context.entered.load(Ordering::SeqCst) == 0b11,
            "primary cohort enters",
        );
        assert_eq!(guard.advance(1), 3);
        assert_eq!(guard.advance(1), 3);
        assert!(!primary.context.gate_open.load(Ordering::Acquire));
        assert_eq!(run_counts[0], 0);
        assert!(run_counts[1] >= 1);
        assert!(!candidate.context.observed.lock().unwrap().is_empty());
        primary.context.gate_open.store(true, Ordering::Release);
        assert_eq!(guard.advance_until_terminal(), 1);
        assert_eq!(run_counts, [0, 2]);
        assert_eq!(
            unsafe { crate::leases::fk_leases_end(&*leases, lease_generation) },
            2
        );
        unsafe {
            crate::leases::fk_leases_drop(leases);
        }
        drop(guard);
    }

    #[test]
    fn advance_duplicate_completion_does_not_free_a_newer_lane_job() {
        let lanes = 2u32;
        let setup = TestSetup::new(lanes as usize);
        let stop = AtomicU32::new(0);
        let stop_handle = &stop as *const AtomicU32 as usize as u64;
        let mut requests = [setup.request(0, lanes), setup.request(1, lanes)];
        for request in &mut requests {
            request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
            request.stop = stop_handle;
            request.pinned_cpu = request.lane;
        }
        setup.context.gate_lane.store(1, Ordering::Relaxed);
        setup.context.gate_open.store(false, Ordering::Release);
        setup.context.consumed_work.store(10, Ordering::Relaxed);
        let pool = new_pool(lanes);
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        let mut guard = ActivePoolGuard::with_gate(pool, &setup.context.gate_open);
        let generation = unsafe {
            fk_cpu_pool_begin_v2(
                pool,
                requests.as_ptr(),
                results.as_mut_ptr(),
                timings.as_mut_ptr(),
                lanes,
                std::ptr::null(),
                1,
            )
        };
        guard.activate(generation);
        assert_ne!(generation, 0);
        let pool_ref = unsafe { &*pool };
        let first = test_wait_completion(pool_ref).expect("lane zero primary completion");
        assert_eq!(first.lane(), 0);
        test_process_completion(pool_ref, first);
        bounded_wait(
            || {
                setup
                    .context
                    .observed
                    .lock()
                    .unwrap()
                    .iter()
                    .filter(|record| record.lane == 0)
                    .count()
                    >= 2
            },
            "fresh continuation starts on lane zero",
        );
        // A duplicate of the retired completion must not clear the newer lane
        // zero ticket or its completion state.
        test_process_completion(pool_ref, first);
        let deadline = Instant::now() + Duration::from_secs(2);
        let mut result = guard.advance(0);
        while result == 2 {
            assert!(
                Instant::now() < deadline,
                "newer lane zero completion was lost"
            );
            thread::yield_now();
            result = guard.advance(0);
        }
        assert_eq!(result, 3);
        assert_eq!(results[0].consumed_work, 20);
        setup.context.gate_open.store(true, Ordering::Release);
        assert_eq!(guard.advance_until_terminal(), 0);
        assert_eq!(guard.advance(0), -1);
        drop(guard);
    }

    #[test]
    fn advance_generation_is_process_global_and_exhausts_permanently() {
        let counter = AtomicU64::new(u64::MAX - 1);
        assert_eq!(allocate_generation(&counter), Some(u64::MAX - 1));
        assert_eq!(allocate_generation(&counter), None);
        assert_eq!(allocate_generation(&counter), None);
        assert_eq!(counter.load(Ordering::Relaxed), u64::MAX);

        let lanes = 2u32;
        let setup1 = TestSetup::new(lanes as usize);
        let setup2 = TestSetup::new(lanes as usize);
        setup1.context.gate_lane.store(0, Ordering::Relaxed);
        setup1.context.gate_open.store(false, Ordering::Release);
        setup2.context.gate_lane.store(0, Ordering::Relaxed);
        setup2.context.gate_open.store(false, Ordering::Release);
        let pool1 = new_pool(lanes);
        let pool2 = new_pool(lanes);
        let requests1 = [setup1.request(0, lanes), setup1.request(1, lanes)];
        let mut results1 = [SliceResult::default(); 2];
        let mut timings1 = [FkCpuLaneTimingV1::default(); 2];
        let requests2 = [setup2.request(0, lanes), setup2.request(1, lanes)];
        let mut results2 = [SliceResult::default(); 2];
        let mut timings2 = [FkCpuLaneTimingV1::default(); 2];
        let mut guard1 = ActivePoolGuard::with_gate(pool1, &setup1.context.gate_open);
        let mut guard2 = ActivePoolGuard::with_gate(pool2, &setup2.context.gate_open);
        let first = begin_split(
            pool1,
            &requests1,
            &mut results1,
            &mut timings1,
            std::ptr::null(),
        );
        guard1.activate(first);
        assert_ne!(first, 0);
        let second = begin_split(
            pool2,
            &requests2,
            &mut results2,
            &mut timings2,
            std::ptr::null(),
        );
        guard2.activate(second);
        assert_ne!(second, 0);
        assert_ne!(first, second);
        bounded_wait(
            || setup1.context.entered.load(Ordering::SeqCst) & 1 != 0,
            "first pool lane zero entered",
        );
        bounded_wait(
            || setup2.context.entered.load(Ordering::SeqCst) & 1 != 0,
            "second pool lane zero entered",
        );
        for mode in [0u32, 1, 2, 3] {
            assert_eq!(
                unsafe { fk_cpu_pool_advance_v1(pool2, first, mode) },
                -1,
                "cross-pool stale mode {mode}"
            );
        }
        setup1.context.gate_open.store(true, Ordering::Release);
        setup2.context.gate_open.store(true, Ordering::Release);
        assert_eq!(guard1.advance_until_terminal(), 1);
        assert_eq!(guard2.advance_until_terminal(), 1);
        assert_eq!(results1[0].exit, CPU_SLICE_EXIT_BUDGET);
        assert_eq!(results2[0].exit, CPU_SLICE_EXIT_BUDGET);
        drop(guard1);
        drop(guard2);
    }

    fn prepare_mode3_requests(setup: &TestSetup, lanes: u32) -> [SliceRequest; 2] {
        let mut requests = [setup.request(0, lanes), setup.request(1, lanes)];
        for (lane, request) in requests.iter_mut().enumerate() {
            request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
            request.flags = CPU_SLICE_FLAG_NATIVE_SERVICES;
            request.pinned_cpu = lane as u32;
        }
        requests
    }

    #[test]
    fn advance_mode3_rolls_full_hosted_primary_cohort_past_legacy_caps() {
        let lanes = 2u32;
        let setup = TestSetup::new(lanes as usize);
        setup.context.gate_lane.store(1, Ordering::Relaxed);
        setup.context.gate_open.store(false, Ordering::Release);
        setup.context.consumed_work.store(10, Ordering::Relaxed);
        let requests = prepare_mode3_requests(&setup, lanes);
        let pool = new_pool(lanes);
        enable_stop_trace(pool);
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        let mut guard = ActivePoolGuard::with_gate(pool, &setup.context.gate_open);
        let generation = unsafe {
            fk_cpu_pool_begin_v2(
                pool,
                requests.as_ptr(),
                results.as_mut_ptr(),
                timings.as_mut_ptr(),
                lanes,
                std::ptr::null(),
                1,
            )
        };
        guard.activate(generation);
        assert_ne!(generation, 0);
        bounded_wait(
            || setup.context.entered.load(Ordering::SeqCst) == 0b11,
            "both primary lanes enter",
        );

        for roll in 0..12usize {
            assert_eq!(guard.advance(3), 3, "mode3 roll {roll}");
            let expected = roll + 2;
            bounded_wait(
                || {
                    setup
                        .context
                        .observed
                        .lock()
                        .unwrap()
                        .iter()
                        .filter(|record| record.lane == 0)
                        .count()
                        == expected
                },
                "mode3 resubmitted primary enters",
            );
        }
        let observed = setup.context.observed.lock().unwrap().clone();
        let lane0: Vec<_> = observed.iter().filter(|record| record.lane == 0).collect();
        let lane1: Vec<_> = observed.iter().filter(|record| record.lane == 1).collect();
        assert_eq!(lane0.len(), 13);
        assert_eq!(lane1.len(), 1);
        assert!(lane0.iter().all(|record| {
            record.task == 0x100
                && record.kind == CPU_SLICE_KIND_AARCH64_COOPERATIVE
                && record.flags == CPU_SLICE_FLAG_NATIVE_SERVICES
                && record.pinned_cpu == 0
                && record.budget == 32
        }));
        let partial = read_stop_trace(pool, generation);
        assert_eq!(partial.phase, STOP_PHASE_RUNNING);
        assert_eq!(partial.reason, STOP_REASON_NONE);
        assert_eq!(partial.duration_ns, 0);
        assert_eq!(partial.failed, 0);

        setup.context.gate_open.store(true, Ordering::Release);
        assert_eq!(guard.advance(2), 1);
        assert_eq!(results[0].exit, CPU_SLICE_EXIT_BUDGET);
        assert_eq!(results[1].exit, CPU_SLICE_EXIT_BUDGET);
        assert_eq!(results[0].consumed_work, 13 * 10);
        assert_eq!(results[1].consumed_work, 10);
        assert_eq!(
            setup
                .context
                .observed
                .lock()
                .unwrap()
                .iter()
                .filter(|record| record.lane == 0)
                .count(),
            13
        );
        assert_eq!(guard.advance(0), -1);
        drop(guard);
    }

    #[test]
    fn advance_mode3_withdrawal_honors_legacy_cap() {
        let lanes = 2u32;
        let setup = TestSetup::new(lanes as usize);
        setup.context.gate_lane.store(1, Ordering::Relaxed);
        setup.context.gate_open.store(false, Ordering::Release);
        setup.context.consumed_work.store(10, Ordering::Relaxed);
        let requests = prepare_mode3_requests(&setup, lanes);
        let pool = new_pool(lanes);
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        let mut guard = ActivePoolGuard::with_gate(pool, &setup.context.gate_open);
        let generation = unsafe {
            fk_cpu_pool_begin_v2(
                pool,
                requests.as_ptr(),
                results.as_mut_ptr(),
                timings.as_mut_ptr(),
                lanes,
                std::ptr::null(),
                1,
            )
        };
        guard.activate(generation);
        assert_ne!(generation, 0);
        bounded_wait(
            || setup.context.entered.load(Ordering::SeqCst) == 0b11,
            "both primary lanes enter",
        );

        for roll in 0..9usize {
            assert_eq!(guard.advance(3), 3, "mode3 roll {roll}");
            let expected = roll + 2;
            bounded_wait(
                || {
                    setup
                        .context
                        .observed
                        .lock()
                        .unwrap()
                        .iter()
                        .filter(|record| record.lane == 0)
                        .count()
                        == expected
                },
                "mode3 resubmitted primary enters",
            );
        }
        assert_eq!(guard.advance(1), 3, "mode1 leaves held peer active");
        assert_eq!(
            setup
                .context
                .observed
                .lock()
                .unwrap()
                .iter()
                .filter(|record| record.lane == 0)
                .count(),
            10,
            "withdrawn mode1 stops at the saturated legacy slice cap"
        );
        setup.context.gate_open.store(true, Ordering::Release);
        assert_eq!(guard.advance(2), 1);
        assert_eq!(results[0].consumed_work, 10 * 10);
        assert_eq!(results[1].consumed_work, 10);
        drop(guard);
    }

    #[test]
    fn advance_mode3_without_full_cohort_or_permission_is_bounded() {
        let lanes = 2u32;
        {
            let setup = TestSetup::new(lanes as usize);
            setup.context.consumed_work.store(10, Ordering::Relaxed);
            let requests = prepare_mode3_requests(&setup, lanes);
            let pool = new_pool(lanes);
            let mut results = [SliceResult::default(); 2];
            let mut timings = [FkCpuLaneTimingV1::default(); 2];
            let mut guard = ActivePoolGuard::new(pool);
            let generation = unsafe {
                fk_cpu_pool_begin_v2(
                    pool,
                    requests.as_ptr(),
                    results.as_mut_ptr(),
                    timings.as_mut_ptr(),
                    lanes,
                    std::ptr::null(),
                    0,
                )
            };
            guard.activate(generation);
            assert_ne!(generation, 0);
            assert_eq!(guard.advance(3), 3);
            assert_eq!(guard.advance(3), 1);
            let observed = setup.context.observed.lock().unwrap().clone();
            assert_eq!(observed.iter().filter(|record| record.lane == 0).count(), 1);
            assert_eq!(observed.iter().filter(|record| record.lane == 1).count(), 1);
            assert_eq!(results[0].consumed_work, 10);
            assert_eq!(results[1].consumed_work, 10);
            drop(guard);
        }

        {
            let setup = TestSetup::new(lanes as usize);
            setup.context.consumed_work.store(1, Ordering::Relaxed);
            let mut requests = [setup.request(0, lanes), SliceRequest::default()];
            requests[0].kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
            requests[0].flags = 0;
            requests[0].pinned_cpu = 0;
            let pool = new_pool(lanes);
            let mut results = [SliceResult::default(); 2];
            let mut timings = [FkCpuLaneTimingV1::default(); 2];
            let mut guard = ActivePoolGuard::new(pool);
            let generation = unsafe {
                fk_cpu_pool_begin_v2(
                    pool,
                    requests.as_ptr(),
                    results.as_mut_ptr(),
                    timings.as_mut_ptr(),
                    lanes,
                    std::ptr::null(),
                    1000,
                )
            };
            guard.activate(generation);
            assert_ne!(generation, 0);
            let mut calls = 0usize;
            let mut terminal = 0;
            for _ in 0..12 {
                let result = guard.advance(3);
                calls += 1;
                if result == 1 {
                    terminal = 1;
                    break;
                }
                assert_eq!(result, 3, "hole fallback pending");
            }
            assert_eq!(terminal, 1);
            assert!(calls <= 9, "hole round exceeded legacy slice cap: {calls}");
            let lane0_calls = setup
                .context
                .observed
                .lock()
                .unwrap()
                .iter()
                .filter(|record| record.lane == 0)
                .count();
            assert_eq!(lane0_calls, calls);
            assert_eq!(results[0].consumed_work as usize, calls);
            assert_eq!(results[1].exit, CPU_SLICE_EXIT_FAILURE);
            drop(guard);
        }
    }

    #[test]
    fn advance_mode3_rejects_service_urgent_and_live_stops() {
        let lanes = 2u32;
        {
            let setup = TestSetup::new(lanes as usize);
            setup.context.gate_lane.store(1, Ordering::Relaxed);
            setup.context.gate_open.store(false, Ordering::Release);
            setup.context.consumed_work.store(10, Ordering::Relaxed);
            setup
                .context
                .exit_override
                .store(CPU_SLICE_EXIT_SERVICE as i32, Ordering::Relaxed);
            let requests = prepare_mode3_requests(&setup, lanes);
            let pool = new_pool(lanes);
            let mut results = [SliceResult::default(); 2];
            let mut timings = [FkCpuLaneTimingV1::default(); 2];
            let mut guard = ActivePoolGuard::with_gate(pool, &setup.context.gate_open);
            let generation = unsafe {
                fk_cpu_pool_begin_v2(
                    pool,
                    requests.as_ptr(),
                    results.as_mut_ptr(),
                    timings.as_mut_ptr(),
                    lanes,
                    std::ptr::null(),
                    1000,
                )
            };
            guard.activate(generation);
            assert_ne!(generation, 0);
            bounded_wait(
                || setup.context.entered.load(Ordering::SeqCst) == 0b11,
                "both primary lanes enter",
            );
            assert_eq!(guard.advance(3), 3);
            assert_eq!(results[0].exit, CPU_SLICE_EXIT_SERVICE);
            assert_eq!(
                setup
                    .context
                    .observed
                    .lock()
                    .unwrap()
                    .iter()
                    .filter(|record| record.lane == 0)
                    .count(),
                1,
                "service result must not renew"
            );
            setup.context.gate_open.store(true, Ordering::Release);
            assert_eq!(guard.advance(2), 1);
            assert_eq!(results[0].consumed_work, 10);
            drop(guard);
        }

        {
            let setup = TestSetup::new(lanes as usize);
            setup.context.gate_lane.store(1, Ordering::Relaxed);
            setup.context.gate_open.store(false, Ordering::Release);
            setup.context.consumed_work.store(10, Ordering::Relaxed);
            setup.context.stop_requested.store(2, Ordering::Relaxed);
            let requests = prepare_mode3_requests(&setup, lanes);
            let pool = new_pool(lanes);
            let mut results = [SliceResult::default(); 2];
            let mut timings = [FkCpuLaneTimingV1::default(); 2];
            let mut guard = ActivePoolGuard::with_gate(pool, &setup.context.gate_open);
            let generation = unsafe {
                fk_cpu_pool_begin_v2(
                    pool,
                    requests.as_ptr(),
                    results.as_mut_ptr(),
                    timings.as_mut_ptr(),
                    lanes,
                    std::ptr::null(),
                    1000,
                )
            };
            guard.activate(generation);
            assert_ne!(generation, 0);
            bounded_wait(
                || setup.context.entered.load(Ordering::SeqCst) == 0b11,
                "both primary lanes enter",
            );
            assert_eq!(guard.advance(3), 3);
            assert_eq!(results[0].exit, CPU_SLICE_EXIT_BUDGET);
            assert_ne!(results[0].stop_requested & 2, 0);
            assert_eq!(
                setup
                    .context
                    .observed
                    .lock()
                    .unwrap()
                    .iter()
                    .filter(|record| record.lane == 0)
                    .count(),
                1,
                "urgent result must not renew"
            );
            setup.context.gate_open.store(true, Ordering::Release);
            assert_eq!(guard.advance(2), 1);
            assert_eq!(results[0].consumed_work, 10);
            drop(guard);
        }

        {
            let setup = TestSetup::new(lanes as usize);
            setup.context.gate_lane.store(1, Ordering::Relaxed);
            setup.context.gate_open.store(false, Ordering::Release);
            setup.context.consumed_work.store(10, Ordering::Relaxed);
            let stop = AtomicU32::new(0);
            let stop_handle = &stop as *const AtomicU32 as usize as u64;
            let mut requests = prepare_mode3_requests(&setup, lanes);
            for request in &mut requests {
                request.stop = stop_handle;
            }
            let pool = new_pool(lanes);
            let mut results = [SliceResult::default(); 2];
            let mut timings = [FkCpuLaneTimingV1::default(); 2];
            let mut guard = ActivePoolGuard::with_gate(pool, &setup.context.gate_open);
            let generation = unsafe {
                fk_cpu_pool_begin_v2(
                    pool,
                    requests.as_ptr(),
                    results.as_mut_ptr(),
                    timings.as_mut_ptr(),
                    lanes,
                    std::ptr::null(),
                    1000,
                )
            };
            guard.activate(generation);
            assert_ne!(generation, 0);
            bounded_wait(
                || setup.context.entered.load(Ordering::SeqCst) == 0b11,
                "both primary lanes enter",
            );
            stop.store(1, Ordering::Release);
            assert_eq!(guard.advance(3), 3);
            assert_eq!(
                setup
                    .context
                    .observed
                    .lock()
                    .unwrap()
                    .iter()
                    .filter(|record| record.lane == 0)
                    .count(),
                1,
                "live primary stop must not renew"
            );
            setup.context.gate_open.store(true, Ordering::Release);
            assert_eq!(guard.advance(2), 1);
            assert_eq!(results[0].consumed_work, 10);
            drop(guard);
        }
    }

    #[test]
    fn advance_stop_checks_ignore_inactive_holes_and_mode2_skips_them() {
        let lanes = 2u32;
        {
            let setup = TestSetup::new(lanes as usize);
            setup.context.consumed_work.store(10, Ordering::Relaxed);
            let active_stop = AtomicU32::new(0);
            let hole_stop = AtomicU32::new(2);
            let active_handle = &active_stop as *const AtomicU32 as usize as u64;
            let hole_handle = &hole_stop as *const AtomicU32 as usize as u64;
            let mut requests = [setup.request(0, lanes), SliceRequest::default()];
            requests[0].kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
            requests[0].flags = 0;
            requests[0].pinned_cpu = 0;
            requests[0].stop = active_handle;
            requests[1].stop = hole_handle;
            let pool = new_pool(lanes);
            let mut results = [SliceResult::default(); 2];
            let mut timings = [FkCpuLaneTimingV1::default(); 2];
            let mut guard = ActivePoolGuard::new(pool);
            let generation = unsafe {
                fk_cpu_pool_begin_v2(
                    pool,
                    requests.as_ptr(),
                    results.as_mut_ptr(),
                    timings.as_mut_ptr(),
                    lanes,
                    std::ptr::null(),
                    1000,
                )
            };
            guard.activate(generation);
            assert_ne!(generation, 0);
            assert_eq!(guard.advance(1), 3);
            bounded_wait(
                || {
                    setup
                        .context
                        .observed
                        .lock()
                        .unwrap()
                        .iter()
                        .filter(|record| record.lane == 0)
                        .count()
                        == 2
                },
                "active lane continues despite urgent bit in inactive hole",
            );
            assert_eq!(hole_stop.load(Ordering::Acquire), 2);
            active_stop.store(2, Ordering::Release);
            assert_eq!(guard.advance(1), 1);
            assert_eq!(
                setup
                    .context
                    .observed
                    .lock()
                    .unwrap()
                    .iter()
                    .filter(|record| record.lane == 0)
                    .count(),
                2,
                "active lane stop handle blocks ordinary continuation"
            );
            assert_eq!(results[0].consumed_work, 20);
            assert_eq!(results[1].exit, CPU_SLICE_EXIT_FAILURE);
            assert_eq!(hole_stop.load(Ordering::Acquire), 2);
            drop(guard);
        }

        {
            let setup = TestSetup::new(lanes as usize);
            setup.context.gate_lane.store(0, Ordering::Relaxed);
            setup.context.gate_open.store(false, Ordering::Release);
            setup.context.consumed_work.store(10, Ordering::Relaxed);
            let active_stop = AtomicU32::new(0);
            let hole_stop = AtomicU32::new(0);
            let active_handle = &active_stop as *const AtomicU32 as usize as u64;
            let hole_handle = &hole_stop as *const AtomicU32 as usize as u64;
            let mut requests = [setup.request(0, lanes), SliceRequest::default()];
            requests[0].kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
            requests[0].flags = 0;
            requests[0].pinned_cpu = 0;
            requests[0].stop = active_handle;
            requests[1].stop = hole_handle;
            let pool = new_pool(lanes);
            let mut results = [SliceResult::default(); 2];
            let mut timings = [FkCpuLaneTimingV1::default(); 2];
            let mut guard = ActivePoolGuard::with_gate(pool, &setup.context.gate_open);
            let generation = unsafe {
                fk_cpu_pool_begin_v2(
                    pool,
                    requests.as_ptr(),
                    results.as_mut_ptr(),
                    timings.as_mut_ptr(),
                    lanes,
                    std::ptr::null(),
                    0,
                )
            };
            guard.activate(generation);
            assert_ne!(generation, 0);
            bounded_wait(
                || setup.context.entered.load(Ordering::SeqCst) & 1 != 0,
                "active lane enters before mode2",
            );
            let saw_stop = AtomicBool::new(false);
            let result = thread::scope(|scope| {
                let watcher = scope.spawn(|| {
                    open_gate_on_urgent_stop(&active_stop, &setup.context.gate_open, &saw_stop)
                });
                let result = guard.advance(2);
                let saw_stop = watcher.join().unwrap();
                (result, saw_stop)
            });
            assert_eq!(result.0, 1);
            assert!(result.1);
            assert_ne!(active_stop.load(Ordering::Acquire) & 2, 0);
            assert_eq!(hole_stop.load(Ordering::Acquire), 0);
            assert_eq!(results[0].consumed_work, 10);
            assert_eq!(results[1].exit, CPU_SLICE_EXIT_FAILURE);
            drop(guard);
        }
    }

    #[test]
    fn advance_mode3_deadline_override_only_when_granted() {
        let lanes = 2u32;
        {
            let setup = TestSetup::new(lanes as usize);
            setup.context.gate_lane.store(1, Ordering::Relaxed);
            setup.context.gate_open.store(false, Ordering::Release);
            setup.context.consumed_work.store(10, Ordering::Relaxed);
            let requests = prepare_mode3_requests(&setup, lanes);
            let pool = new_pool(lanes);
            let mut results = [SliceResult::default(); 2];
            let mut timings = [FkCpuLaneTimingV1::default(); 2];
            let mut guard = ActivePoolGuard::with_gate(pool, &setup.context.gate_open);
            let generation = unsafe {
                fk_cpu_pool_begin_v2(
                    pool,
                    requests.as_ptr(),
                    results.as_mut_ptr(),
                    timings.as_mut_ptr(),
                    lanes,
                    std::ptr::null(),
                    1000,
                )
            };
            guard.activate(generation);
            assert_ne!(generation, 0);
            bounded_wait(
                || setup.context.entered.load(Ordering::SeqCst) == 0b11,
                "both primary lanes enter",
            );
            let pool_ref = unsafe { &*pool };
            let completion = test_wait_completion(pool_ref).expect("lane zero completion");
            assert_eq!(completion.lane(), 0);
            test_expire_lane_deadline(pool_ref, 0);
            test_process_completion_renewing(pool_ref, completion);
            bounded_wait(
                || {
                    setup
                        .context
                        .observed
                        .lock()
                        .unwrap()
                        .iter()
                        .filter(|record| record.lane == 0)
                        .count()
                        == 2
                },
                "granted mode3 renewal enters despite expired deadline",
            );
            setup.context.gate_open.store(true, Ordering::Release);
            assert_eq!(guard.advance(2), 1);
            assert_eq!(results[0].consumed_work, 20);
            assert_eq!(results[1].consumed_work, 10);
            drop(guard);
        }

        {
            let setup = TestSetup::new(lanes as usize);
            setup.context.gate_lane.store(1, Ordering::Relaxed);
            setup.context.gate_open.store(false, Ordering::Release);
            setup.context.consumed_work.store(0, Ordering::Relaxed);
            let requests = prepare_mode3_requests(&setup, lanes);
            let pool = new_pool(lanes);
            let mut results = [SliceResult::default(); 2];
            let mut timings = [FkCpuLaneTimingV1::default(); 2];
            let mut guard = ActivePoolGuard::with_gate(pool, &setup.context.gate_open);
            let generation = unsafe {
                fk_cpu_pool_begin_v2(
                    pool,
                    requests.as_ptr(),
                    results.as_mut_ptr(),
                    timings.as_mut_ptr(),
                    lanes,
                    std::ptr::null(),
                    1000,
                )
            };
            guard.activate(generation);
            assert_ne!(generation, 0);
            bounded_wait(
                || setup.context.entered.load(Ordering::SeqCst) == 0b11,
                "both primary lanes enter",
            );
            let pool_ref = unsafe { &*pool };
            let completion = test_wait_completion(pool_ref).expect("lane zero completion");
            assert_eq!(completion.lane(), 0);
            test_expire_lane_deadline(pool_ref, 0);
            test_process_completion_renewing(pool_ref, completion);
            assert_eq!(
                setup
                    .context
                    .observed
                    .lock()
                    .unwrap()
                    .iter()
                    .filter(|record| record.lane == 0)
                    .count(),
                1,
                "ineligible mode3 falls back to deadline-bounded mode1"
            );
            setup.context.gate_open.store(true, Ordering::Release);
            assert_eq!(guard.advance(2), 1);
            assert_eq!(results[0].consumed_work, 0);
            drop(guard);
        }
    }

    #[test]
    fn advance_zero_active_mask_drains_success() {
        let lanes = 2u32;
        let setup = TestSetup::new(lanes as usize);
        let pool = new_pool(lanes);
        let requests = [SliceRequest::default(), SliceRequest::default()];
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        let mut guard = ActivePoolGuard::new(pool);
        let generation = begin_split(
            pool,
            &requests,
            &mut results,
            &mut timings,
            std::ptr::null(),
        );
        guard.activate(generation);
        assert_ne!(generation, 0);
        assert_eq!(setup.context.entered.load(Ordering::SeqCst), 0);
        assert_eq!(guard.advance(0), 1);
        assert_eq!(results[0].exit, CPU_SLICE_EXIT_FAILURE);
        assert_eq!(results[1].exit, CPU_SLICE_EXIT_FAILURE);
        assert_eq!(guard.advance(0), -1);
        drop(guard);
    }

    #[test]
    fn stop_trace_records_sparse_held_lane_service_cause_once() {
        let lanes = 3u32;
        let setup = TestSetup::new(lanes as usize);
        let tid_task = TestTask::new_tid(1, 4242);
        let pool = new_pool(lanes);
        enable_stop_trace(pool);
        let mut requests = [
            setup.request(0, lanes),
            SliceRequest::default(),
            setup.request(2, lanes),
        ];
        requests[0].pinned_cpu = 0;
        requests[2].pinned_cpu = 2;
        requests[2].kernel_enter = 1;
        requests[2].kernel_round = 0;
        requests[2].kernel_task = tid_task.handle();
        // Inactive hole: a trace implementation must never dereference it.
        requests[1].stop = 0x10;
        requests[1].kernel_task = 0x10;
        setup.context.gate_lane.store(0, Ordering::Relaxed);
        setup.context.gate_open.store(false, Ordering::Release);
        setup
            .context
            .deferred_interrupts
            .store(1, Ordering::Relaxed);
        setup.context.stop_requested.store(1, Ordering::Relaxed);
        setup
            .context
            .exit_override
            .store(CPU_SLICE_EXIT_SERVICE as i32, Ordering::Relaxed);
        let mut results = [SliceResult::default(); 3];
        let mut timings = [FkCpuLaneTimingV1::default(); 3];
        let mut guard = ActivePoolGuard::with_gate(pool, &setup.context.gate_open);
        let generation = begin_split(
            pool,
            &requests,
            &mut results,
            &mut timings,
            std::ptr::null(),
        );
        guard.activate(generation);
        assert_ne!(generation, 0);
        assert_eq!(unsafe { fk_cpu_pool_set_stop_trace_v1(pool, 0) }, 0);
        assert_eq!(unsafe { fk_cpu_pool_set_stop_trace_v1(pool, 1) }, 0);
        bounded_wait(
            || setup.context.entered.load(Ordering::SeqCst) & 0b101 == 0b101,
            "sparse active lanes enter",
        );
        let deadline = Instant::now() + Duration::from_secs(2);
        let mut advanced = guard.advance(0);
        while advanced == 2 {
            assert!(
                Instant::now() < deadline,
                "lane 2 service completion was not observed"
            );
            thread::yield_now();
            advanced = guard.advance(0);
        }
        assert_eq!(advanced, 3);
        let partial = read_stop_trace(pool, generation);
        assert_eq!(partial.size, STOP_TRACE_SIZE as u32);
        assert_eq!(partial.version, STOP_TRACE_VERSION);
        assert_eq!(partial.phase, STOP_PHASE_RUNNING);
        assert_eq!(partial.reason, STOP_REASON_SERVICE);
        assert_eq!(partial.generation, generation);
        assert_eq!(partial.initial_active_mask, 0b101);
        assert_eq!(partial.observed_lane, 2);
        assert_eq!(partial.logical_tid, 4242);
        assert_eq!(partial.observed_peer_mask, 0b001);
        assert_eq!(partial.remaining_ticket_mask, 0b001);
        assert_eq!(partial.observed_stop_bits & 1, 1);
        assert_eq!(partial.terminal_state, STOP_TERMINAL_NONE);
        assert_eq!(partial.failed, 0);
        assert_eq!(partial.failed_lane, STOP_LANE_NONE);
        thread::sleep(Duration::from_millis(2));
        setup.context.gate_open.store(true, Ordering::Release);
        assert_eq!(guard.advance_until_terminal(), 1);
        let terminal = read_stop_trace(pool, generation);
        assert_eq!(terminal.phase, STOP_PHASE_TERMINAL);
        assert_eq!(terminal.reason, STOP_REASON_SERVICE);
        assert_eq!(terminal.observed_lane, 2);
        assert_eq!(terminal.logical_tid, 4242);
        assert_eq!(terminal.observed_peer_mask, 0b001);
        assert_eq!(terminal.remaining_ticket_mask, 0b001);
        assert_eq!(terminal.terminal_state, STOP_TERMINAL_SUCCESS);
        assert_eq!(terminal.failed, 0);
        assert!(
            terminal.duration_ns >= 1_000_000,
            "duration {}",
            terminal.duration_ns
        );
        drop(guard);
    }

    #[test]
    fn stop_trace_keeps_later_failure_separate_from_initial_cause() {
        let lanes = 2u32;
        let setup = TestSetup::new(lanes as usize);
        let lane_one_task = TestTask::new_tid(1, 77);
        let pool = new_pool(lanes);
        enable_stop_trace(pool);
        let mut requests = [setup.request(0, lanes), setup.request(1, lanes)];
        requests[0].pinned_cpu = 0;
        requests[1].pinned_cpu = 1;
        // Failure on lane zero must never dereference this untrusted task
        // pointer; only the accepted lane one completion may resolve a TID.
        requests[0].kernel_enter = 1;
        requests[0].kernel_round = 0;
        requests[0].kernel_task = 0x10;
        requests[1].kernel_enter = 1;
        requests[1].kernel_round = 0;
        requests[1].kernel_task = lane_one_task.handle();
        setup.context.gate_lane.store(0, Ordering::Relaxed);
        setup.context.gate_open.store(false, Ordering::Release);
        setup
            .context
            .deferred_interrupts
            .store(1, Ordering::Relaxed);
        setup.context.stop_requested.store(1, Ordering::Relaxed);
        setup
            .context
            .exit_override
            .store(CPU_SLICE_EXIT_SERVICE as i32, Ordering::Relaxed);
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        let mut guard = ActivePoolGuard::with_gate(pool, &setup.context.gate_open);
        let generation = begin_split(
            pool,
            &requests,
            &mut results,
            &mut timings,
            std::ptr::null(),
        );
        guard.activate(generation);
        assert_ne!(generation, 0);
        bounded_wait(
            || setup.context.entered.load(Ordering::SeqCst) == 0b11,
            "service lane and held peer enter",
        );
        let deadline = Instant::now() + Duration::from_secs(2);
        let mut advanced = guard.advance(0);
        while advanced == 2 {
            assert!(
                Instant::now() < deadline,
                "lane 1 service completion was not observed"
            );
            thread::yield_now();
            advanced = guard.advance(0);
        }
        assert_eq!(advanced, 3);
        let partial = read_stop_trace(pool, generation);
        assert_eq!(partial.reason, STOP_REASON_SERVICE);
        assert_eq!(partial.observed_lane, 1);
        assert_eq!(partial.logical_tid, 77);
        setup.context.reject_lane.store(0, Ordering::Relaxed);
        thread::sleep(Duration::from_millis(2));
        setup.context.gate_open.store(true, Ordering::Release);
        assert_eq!(guard.advance_until_terminal(), 0);
        let terminal = read_stop_trace(pool, generation);
        assert_eq!(terminal.phase, STOP_PHASE_TERMINAL);
        assert_eq!(terminal.reason, STOP_REASON_SERVICE);
        assert_eq!(terminal.observed_lane, 1);
        assert_eq!(terminal.logical_tid, 77);
        assert_eq!(terminal.terminal_state, STOP_TERMINAL_FAILED);
        assert_eq!(terminal.failed, 1);
        assert_eq!(terminal.failed_lane, 0);
        assert!(
            terminal.duration_ns >= 1_000_000,
            "duration {}",
            terminal.duration_ns
        );
        drop(guard);
    }

    #[test]
    fn stop_trace_records_held_lane_urgent_and_owner_mode2() {
        {
            let lanes = 2u32;
            let setup = TestSetup::new(lanes as usize);
            let pool = new_pool(lanes);
            enable_stop_trace(pool);
            let requests = [setup.request(0, lanes), setup.request(1, lanes)];
            setup.context.gate_lane.store(0, Ordering::Relaxed);
            setup.context.gate_open.store(false, Ordering::Release);
            setup.context.stop_requested.store(2, Ordering::Relaxed);
            setup
                .context
                .exit_override
                .store(CPU_SLICE_EXIT_STOP as i32, Ordering::Relaxed);
            let mut results = [SliceResult::default(); 2];
            let mut timings = [FkCpuLaneTimingV1::default(); 2];
            let mut guard = ActivePoolGuard::with_gate(pool, &setup.context.gate_open);
            let generation = begin_split(
                pool,
                &requests,
                &mut results,
                &mut timings,
                std::ptr::null(),
            );
            guard.activate(generation);
            assert_ne!(generation, 0);
            bounded_wait(
                || setup.context.entered.load(Ordering::SeqCst) == 0b11,
                "urgent lane and held peer enter",
            );
            let deadline = Instant::now() + Duration::from_secs(2);
            let mut advanced = guard.advance(0);
            while advanced == 2 {
                assert!(
                    Instant::now() < deadline,
                    "lane 1 urgent completion was not observed"
                );
                thread::yield_now();
                advanced = guard.advance(0);
            }
            assert_eq!(advanced, 3);
            let partial = read_stop_trace(pool, generation);
            assert_eq!(partial.phase, STOP_PHASE_RUNNING);
            assert_eq!(partial.reason, STOP_REASON_URGENT);
            assert_eq!(partial.observed_lane, STOP_LANE_NONE);
            assert_eq!(partial.logical_tid, STOP_TID_NONE);
            assert_eq!(partial.initial_active_mask, 0b11);
            assert_eq!(partial.observed_peer_mask, 0b11);
            assert_eq!(partial.remaining_ticket_mask, 0b001);
            assert_eq!(partial.observed_stop_bits & 2, 2);
            assert_eq!(partial.terminal_state, STOP_TERMINAL_NONE);
            thread::sleep(Duration::from_millis(2));
            setup.context.gate_open.store(true, Ordering::Release);
            assert_eq!(guard.advance_until_terminal(), 1);
            let terminal = read_stop_trace(pool, generation);
            assert_eq!(terminal.phase, STOP_PHASE_TERMINAL);
            assert_eq!(terminal.reason, STOP_REASON_URGENT);
            assert_eq!(terminal.observed_lane, STOP_LANE_NONE);
            assert_eq!(terminal.observed_peer_mask, 0b11);
            assert_eq!(terminal.remaining_ticket_mask, 0b001);
            assert_eq!(terminal.terminal_state, STOP_TERMINAL_SUCCESS);
            assert!(
                terminal.duration_ns >= 1_000_000,
                "duration {}",
                terminal.duration_ns
            );
            drop(guard);
        }

        {
            let lanes = 2u32;
            let setup = TestSetup::new(lanes as usize);
            let stop = AtomicU32::new(0);
            let stop_handle = &stop as *const AtomicU32 as usize as u64;
            let mut requests = [setup.request(0, lanes), setup.request(1, lanes)];
            for request in &mut requests {
                request.kind = CPU_SLICE_KIND_AARCH64_COOPERATIVE;
                request.stop = stop_handle;
                request.pinned_cpu = request.lane;
            }
            setup.context.gate_mask.store(0b11, Ordering::Relaxed);
            setup.context.gate_open.store(false, Ordering::Release);
            let pool = new_pool(lanes);
            enable_stop_trace(pool);
            let mut results = [SliceResult::default(); 2];
            let mut timings = [FkCpuLaneTimingV1::default(); 2];
            let mut guard = ActivePoolGuard::with_gate(pool, &setup.context.gate_open);
            let generation = begin_split(
                pool,
                &requests,
                &mut results,
                &mut timings,
                std::ptr::null(),
            );
            guard.activate(generation);
            assert_ne!(generation, 0);
            bounded_wait(
                || setup.context.entered.load(Ordering::SeqCst) == 0b11,
                "both held lanes enter before mode2",
            );
            let (end, saw_stop) = thread::scope(|scope| {
                let gate = &setup.context.gate_open;
                let stop_ref = &stop;
                let watcher = scope.spawn(move || {
                    let deadline = Instant::now() + Duration::from_secs(2);
                    while stop_ref.load(Ordering::Acquire) & 2 == 0 {
                        if Instant::now() >= deadline {
                            break;
                        }
                        thread::yield_now();
                    }
                    let saw = stop_ref.load(Ordering::Acquire) & 2 != 0;
                    thread::sleep(Duration::from_millis(2));
                    gate.store(true, Ordering::Release);
                    saw
                });
                let end = guard.advance(2);
                let saw = watcher.join().unwrap();
                (end, saw)
            });
            assert_eq!(end, 1);
            assert!(saw_stop, "mode2 urgent stop bits were not posted");
            let trace = read_stop_trace(pool, generation);
            assert_eq!(trace.phase, STOP_PHASE_TERMINAL);
            assert_eq!(trace.reason, STOP_REASON_MODE2);
            assert_eq!(trace.observed_lane, STOP_LANE_NONE);
            assert_eq!(trace.logical_tid, STOP_TID_NONE);
            assert_eq!(trace.initial_active_mask, 0b11);
            assert_eq!(trace.observed_peer_mask, 0b11);
            assert_eq!(trace.remaining_ticket_mask, 0b11);
            assert_eq!(trace.terminal_state, STOP_TERMINAL_SUCCESS);
            assert_eq!(trace.failed, 0);
            assert!(
                trace.duration_ns >= 1_000_000,
                "duration {}",
                trace.duration_ns
            );
            drop(guard);
        }
    }

    #[test]
    fn stop_trace_pure_budget_disabled_stale_foreign_and_size_checks() {
        let lanes = 3u32;
        let setup = TestSetup::new(lanes as usize);
        let pool = new_pool(lanes);
        let mut sentinel = trace_sentinel();
        let before = sentinel;
        assert_eq!(
            unsafe { fk_cpu_pool_stop_trace_v1(pool, 1, &mut sentinel, STOP_TRACE_SIZE as u32) },
            0
        );
        assert_eq!(sentinel, before);
        assert_eq!(unsafe { fk_cpu_pool_set_stop_trace_v1(pool, 2) }, 0);
        assert_eq!(
            unsafe { fk_cpu_pool_set_stop_trace_v1(std::ptr::null_mut(), 1) },
            0
        );
        enable_stop_trace(pool);
        let mut requests = [
            setup.request(0, lanes),
            SliceRequest::default(),
            setup.request(2, lanes),
        ];
        requests[0].pinned_cpu = 0;
        requests[2].pinned_cpu = 2;
        requests[1].stop = 0x10;
        requests[1].kernel_task = 0x10;
        let mut results = [SliceResult::default(); 3];
        let mut timings = [FkCpuLaneTimingV1::default(); 3];
        let mut guard = ActivePoolGuard::new(pool);
        let first = begin_split(
            pool,
            &requests,
            &mut results,
            &mut timings,
            std::ptr::null(),
        );
        guard.activate(first);
        assert_ne!(first, 0);
        assert_eq!(guard.advance_until_terminal(), 1);
        let trace = read_stop_trace(pool, first);
        assert_eq!(trace.phase, STOP_PHASE_TERMINAL);
        assert_eq!(trace.reason, STOP_REASON_NORMAL);
        assert_eq!(trace.generation, first);
        assert_eq!(trace.initial_active_mask, 0b101);
        assert_eq!(trace.observed_peer_mask, 0);
        assert_eq!(trace.remaining_ticket_mask, 0);
        assert_eq!(trace.duration_ns, 0);
        assert_eq!(trace.terminal_state, STOP_TERMINAL_SUCCESS);
        assert_eq!(trace.failed, 0);
        assert_eq!(trace.observed_lane, STOP_LANE_NONE);
        assert_eq!(trace.logical_tid, STOP_TID_NONE);
        assert_eq!(trace.observed_stop_bits, 0);
        assert_eq!(trace.failed_lane, STOP_LANE_NONE);

        let mut second_results = [SliceResult::default(); 3];
        let mut second_timings = [FkCpuLaneTimingV1::default(); 3];
        let second = begin_split(
            pool,
            &requests,
            &mut second_results,
            &mut second_timings,
            std::ptr::null(),
        );
        guard.activate(second);
        assert_ne!(second, 0);
        assert_eq!(guard.advance_until_terminal(), 1);

        let mut stale_out = trace_sentinel();
        let before_stale = stale_out;
        assert_eq!(
            unsafe {
                fk_cpu_pool_stop_trace_v1(pool, first, &mut stale_out, STOP_TRACE_SIZE as u32)
            },
            0
        );
        assert_eq!(stale_out, before_stale);
        for size in [0u32, 79, 81, 160] {
            let mut size_out = trace_sentinel();
            let before_size = size_out;
            assert_eq!(
                unsafe { fk_cpu_pool_stop_trace_v1(pool, second, &mut size_out, size) },
                0
            );
            assert_eq!(size_out, before_size);
        }
        let mut invalid_out = trace_sentinel();
        let before_invalid = invalid_out;
        assert_eq!(
            unsafe { fk_cpu_pool_stop_trace_v1(pool, 0, &mut invalid_out, STOP_TRACE_SIZE as u32) },
            0
        );
        assert_eq!(invalid_out, before_invalid);
        assert_eq!(
            unsafe {
                fk_cpu_pool_stop_trace_v1(
                    std::ptr::null_mut(),
                    second,
                    &mut invalid_out,
                    STOP_TRACE_SIZE as u32,
                )
            },
            0
        );
        assert_eq!(
            unsafe {
                fk_cpu_pool_stop_trace_v1(
                    pool,
                    second,
                    std::ptr::null_mut(),
                    STOP_TRACE_SIZE as u32,
                )
            },
            0
        );
        let mut unknown_out = trace_sentinel();
        let before_unknown = unknown_out;
        assert_eq!(
            unsafe {
                fk_cpu_pool_stop_trace_v1(
                    pool,
                    second.wrapping_add(77),
                    &mut unknown_out,
                    STOP_TRACE_SIZE as u32,
                )
            },
            0
        );
        assert_eq!(unknown_out, before_unknown);
        let mut words = [0xDEAD_BEEF_DEAD_BEEF_u64; 11];
        let before_words = words;
        let misaligned = unsafe { (words.as_mut_ptr() as *mut u8).add(1) as *mut StopTraceV1 };
        assert_eq!(
            unsafe { fk_cpu_pool_stop_trace_v1(pool, second, misaligned, STOP_TRACE_SIZE as u32) },
            0
        );
        assert_eq!(words, before_words);

        let other = new_pool(2);
        enable_stop_trace(other);
        let mut foreign_out = trace_sentinel();
        let before_foreign = foreign_out;
        assert_eq!(
            unsafe {
                fk_cpu_pool_stop_trace_v1(other, second, &mut foreign_out, STOP_TRACE_SIZE as u32)
            },
            0
        );
        assert_eq!(foreign_out, before_foreign);
        unsafe { fk_cpu_pool_drop_v1(other) };

        assert_eq!(unsafe { fk_cpu_pool_set_stop_trace_v1(pool, 0) }, 1);
        let mut disabled_out = trace_sentinel();
        let before_disabled = disabled_out;
        assert_eq!(
            unsafe {
                fk_cpu_pool_stop_trace_v1(pool, second, &mut disabled_out, STOP_TRACE_SIZE as u32)
            },
            0
        );
        assert_eq!(disabled_out, before_disabled);
        assert_eq!(unsafe { fk_cpu_pool_set_stop_trace_v1(pool, 1) }, 1);
        let mut fresh_out = trace_sentinel();
        let before_fresh = fresh_out;
        assert_eq!(
            unsafe {
                fk_cpu_pool_stop_trace_v1(pool, second, &mut fresh_out, STOP_TRACE_SIZE as u32)
            },
            0
        );
        assert_eq!(fresh_out, before_fresh);
        drop(guard);
    }

    #[test]
    fn stop_trace_rejects_reentrant_snapshot_and_set_without_mutation() {
        let pool = new_pool(1);
        enable_stop_trace(pool);
        let setup = TestSetup::new(1);
        let requests = [setup.request(0, 1)];
        let mut results = [SliceResult::default(); 1];
        let mut timings = [FkCpuLaneTimingV1::default(); 1];
        let generation = begin_split(
            pool,
            &requests,
            &mut results,
            &mut timings,
            std::ptr::null(),
        );
        assert_ne!(generation, 0);
        setup
            .context
            .reentrant_pool
            .store(pool as usize, Ordering::Release);
        setup
            .context
            .reentrant_generation
            .store(generation, Ordering::Release);
        assert_eq!(unsafe { fk_cpu_pool_inline_v1(pool, generation) }, 1);
        assert_eq!(setup.context.reentrant_result.load(Ordering::Acquire), 0);
        assert!(setup.context.reentrant_unchanged.load(Ordering::Acquire));
        assert_eq!(
            setup.context.reentrant_set_result.load(Ordering::Acquire),
            0
        );
        assert_eq!(setup.context.concurrent_result.load(Ordering::Acquire), 0);
        assert!(setup.context.concurrent_unchanged.load(Ordering::Acquire));
        let partial = read_stop_trace(pool, generation);
        assert_eq!(partial.phase, STOP_PHASE_RUNNING);
        assert_eq!(partial.reason, STOP_REASON_NONE);
        assert_eq!(partial.observed_lane, STOP_LANE_NONE);
        assert_eq!(partial.terminal_state, STOP_TERMINAL_NONE);
        assert_eq!(unsafe { fk_cpu_pool_end_v1(pool, generation) }, 1);
        let terminal = read_stop_trace(pool, generation);
        assert_eq!(terminal.phase, STOP_PHASE_TERMINAL);
        assert_eq!(terminal.reason, STOP_REASON_NORMAL);
        assert_eq!(terminal.terminal_state, STOP_TERMINAL_SUCCESS);
        unsafe { fk_cpu_pool_drop_v1(pool) };
    }

    #[test]
    fn stop_trace_classifies_fault_replay_wait_and_service_statuses() {
        const OWNER_RETRY: u32 = 1 << 0;
        const OWNER_REPLAY: u32 = 1 << 1;
        const EMU_YIELD: i32 = 3;
        const EMU_CACHE_PRESSURE: i32 = 4;

        let (fault, fault_terminal) = held_lane_trace_partial(Some(91), |setup| {
            setup
                .context
                .exit_override
                .store(CPU_SLICE_EXIT_FAULT as i32, Ordering::Relaxed);
            setup.context.deferred_faults.store(1, Ordering::Relaxed);
            setup.context.stop_requested.store(1, Ordering::Relaxed);
        });
        assert_eq!(fault.reason, STOP_REASON_FAULT_REPLAY);
        assert_eq!(fault.observed_lane, 1);
        assert_eq!(fault.logical_tid, 91);
        assert_eq!(fault_terminal.reason, STOP_REASON_FAULT_REPLAY);

        let (replay, _) = held_lane_trace_partial(Some(92), |setup| {
            setup
                .context
                .result_flags
                .store(OWNER_REPLAY, Ordering::Relaxed);
        });
        assert_eq!(replay.reason, STOP_REASON_FAULT_REPLAY);
        assert_eq!(replay.observed_lane, 1);
        assert_eq!(replay.logical_tid, 92);

        let (retry, _) = held_lane_trace_partial(Some(93), |setup| {
            setup
                .context
                .exit_override
                .store(CPU_SLICE_EXIT_SERVICE as i32, Ordering::Relaxed);
            setup
                .context
                .result_flags
                .store(OWNER_RETRY, Ordering::Relaxed);
            setup.context.stop_requested.store(1, Ordering::Relaxed);
        });
        assert_eq!(retry.reason, STOP_REASON_FAULT_REPLAY);
        assert_eq!(retry.observed_lane, 1);
        assert_eq!(retry.logical_tid, 93);

        let (wait, _) = held_lane_trace_partial(Some(94), |setup| {
            setup
                .context
                .exit_override
                .store(CPU_SLICE_EXIT_WAIT as i32, Ordering::Relaxed);
            setup.context.stop_requested.store(1, Ordering::Relaxed);
        });
        assert_eq!(wait.reason, STOP_REASON_WAIT);
        assert_eq!(wait.observed_lane, 1);
        assert_eq!(wait.logical_tid, 94);

        let (ambient_service, _) = held_lane_trace_partial(None, |setup| {
            setup
                .context
                .exit_override
                .store(CPU_SLICE_EXIT_SERVICE as i32, Ordering::Relaxed);
            setup.context.status_override.store(1, Ordering::Relaxed);
            setup.context.stop_requested.store(1, Ordering::Relaxed);
        });
        assert_eq!(ambient_service.reason, STOP_REASON_SERVICE);
        assert_eq!(ambient_service.observed_lane, STOP_LANE_NONE);
        assert_eq!(ambient_service.logical_tid, STOP_TID_NONE);
        assert_eq!(ambient_service.observed_stop_bits & 1, 1);

        let (yield_service, _) = held_lane_trace_partial(Some(95), |setup| {
            setup
                .context
                .exit_override
                .store(CPU_SLICE_EXIT_SERVICE as i32, Ordering::Relaxed);
            setup
                .context
                .status_override
                .store(EMU_YIELD, Ordering::Relaxed);
            setup.context.stop_requested.store(1, Ordering::Relaxed);
        });
        assert_eq!(yield_service.reason, STOP_REASON_SERVICE);
        assert_eq!(yield_service.observed_lane, 1);
        assert_eq!(yield_service.logical_tid, 95);

        let (cache_service, _) = held_lane_trace_partial(Some(96), |setup| {
            setup
                .context
                .exit_override
                .store(CPU_SLICE_EXIT_SERVICE as i32, Ordering::Relaxed);
            setup
                .context
                .status_override
                .store(EMU_CACHE_PRESSURE, Ordering::Relaxed);
            setup.context.stop_requested.store(1, Ordering::Relaxed);
        });
        assert_eq!(cache_service.reason, STOP_REASON_SERVICE);
        assert_eq!(cache_service.observed_lane, 1);
        assert_eq!(cache_service.logical_tid, 96);

        let (plain_yield, plain_terminal) = held_lane_trace_partial(None, |setup| {
            setup
                .context
                .exit_override
                .store(CPU_SLICE_EXIT_YIELD as i32, Ordering::Relaxed);
            setup
                .context
                .status_override
                .store(EMU_YIELD, Ordering::Relaxed);
            setup.context.stop_requested.store(0, Ordering::Relaxed);
        });
        assert_eq!(plain_yield.reason, STOP_REASON_NONE);
        assert_eq!(plain_yield.observed_lane, STOP_LANE_NONE);
        assert_eq!(plain_terminal.reason, STOP_REASON_NORMAL);
        assert_eq!(plain_terminal.duration_ns, 0);

        // Native primary YIELD with a real shared service bit (e.g. managed
        // TryDeferGuestService -> EmuYield) is ambient service evidence, even
        // when the request carries a live Task/TID.
        let (ambient_yield_service, terminal_yield_service) =
            held_lane_trace_partial(Some(97), |setup| {
                setup
                    .context
                    .exit_override
                    .store(CPU_SLICE_EXIT_YIELD as i32, Ordering::Relaxed);
                setup
                    .context
                    .status_override
                    .store(EMU_YIELD, Ordering::Relaxed);
                setup.context.stop_requested.store(1, Ordering::Relaxed);
            });
        assert_eq!(ambient_yield_service.reason, STOP_REASON_SERVICE);
        assert_eq!(ambient_yield_service.observed_lane, STOP_LANE_NONE);
        assert_eq!(ambient_yield_service.logical_tid, STOP_TID_NONE);
        assert_eq!(ambient_yield_service.observed_stop_bits & 1, 1);
        assert_eq!(terminal_yield_service.reason, STOP_REASON_SERVICE);
        assert_eq!(terminal_yield_service.observed_lane, STOP_LANE_NONE);
        assert_eq!(terminal_yield_service.logical_tid, STOP_TID_NONE);
    }

    #[test]
    fn stop_trace_disabled_mirror_stays_untouched_and_rebuilds_after_enable() {
        let lanes = 2u32;
        let setup = TestSetup::new(lanes as usize);
        let pool = new_pool(lanes);
        assert_eq!(unsafe { fk_cpu_pool_set_stop_trace_v1(pool, 0) }, 1);
        assert_eq!(test_trace_outstanding(unsafe { &*pool }), 0);

        // Disabled round with both workers actually inside gated jobs.
        setup.context.gate_mask.store(0b11, Ordering::Relaxed);
        setup.context.gate_open.store(false, Ordering::Release);
        let mut requests = [setup.request(0, lanes), setup.request(1, lanes)];
        requests[0].pinned_cpu = 0;
        requests[1].pinned_cpu = 1;
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        let mut guard = ActivePoolGuard::with_gate(pool, &setup.context.gate_open);
        let first = begin_split(
            pool,
            &requests,
            &mut results,
            &mut timings,
            std::ptr::null(),
        );
        guard.activate(first);
        assert_ne!(first, 0);
        bounded_wait(
            || setup.context.entered.load(Ordering::SeqCst) == 0b11,
            "disabled lanes enter gated jobs",
        );
        assert_eq!(test_trace_outstanding(unsafe { &*pool }), 0);
        let mut snapshot = trace_sentinel();
        let before = snapshot;
        assert_eq!(
            unsafe {
                fk_cpu_pool_stop_trace_v1(pool, first, &mut snapshot, STOP_TRACE_SIZE as u32)
            },
            0
        );
        assert_eq!(snapshot, before);
        setup.context.gate_open.store(true, Ordering::Release);
        assert_eq!(guard.advance_until_terminal(), 1);
        assert_eq!(test_trace_outstanding(unsafe { &*pool }), 0);

        // Idle enable starts clean, then the reused pool records real tickets.
        enable_stop_trace(pool);
        assert_eq!(test_trace_outstanding(unsafe { &*pool }), 0);
        setup.context.gate_mask.store(0, Ordering::Relaxed);
        setup.context.gate_lane.store(0, Ordering::Relaxed);
        setup.context.gate_open.store(false, Ordering::Release);
        setup.context.entered.store(0, Ordering::SeqCst);
        setup
            .context
            .exit_override
            .store(CPU_SLICE_EXIT_SERVICE as i32, Ordering::Relaxed);
        setup
            .context
            .deferred_interrupts
            .store(1, Ordering::Relaxed);
        setup.context.stop_requested.store(1, Ordering::Relaxed);
        let mut enabled_requests = [setup.request(0, lanes), setup.request(1, lanes)];
        enabled_requests[0].pinned_cpu = 0;
        enabled_requests[1].pinned_cpu = 1;
        let mut enabled_results = [SliceResult::default(); 2];
        let mut enabled_timings = [FkCpuLaneTimingV1::default(); 2];
        let second = begin_split(
            pool,
            &enabled_requests,
            &mut enabled_results,
            &mut enabled_timings,
            std::ptr::null(),
        );
        guard.activate(second);
        assert_ne!(second, 0);
        assert_eq!(test_trace_outstanding(unsafe { &*pool }), 0b11);
        bounded_wait(
            || setup.context.entered.load(Ordering::SeqCst) == 0b11,
            "enabled cause lane and held peer enter",
        );
        let deadline = Instant::now() + Duration::from_secs(2);
        let mut advanced = guard.advance(0);
        while advanced == 2 {
            assert!(
                Instant::now() < deadline,
                "enabled lane one completion was not observed"
            );
            thread::yield_now();
            advanced = guard.advance(0);
        }
        assert_eq!(advanced, 3);
        let partial = read_stop_trace(pool, second);
        assert_eq!(partial.phase, STOP_PHASE_RUNNING);
        assert_eq!(partial.reason, STOP_REASON_SERVICE);
        assert_eq!(partial.observed_lane, 1);
        assert_eq!(partial.initial_active_mask, 0b11);
        assert_eq!(partial.observed_peer_mask, 0b001);
        assert_eq!(partial.remaining_ticket_mask, 0b001);
        assert_eq!(test_trace_outstanding(unsafe { &*pool }), 0b001);
        setup.context.gate_open.store(true, Ordering::Release);
        assert_eq!(guard.advance_until_terminal(), 1);
        assert_eq!(test_trace_outstanding(unsafe { &*pool }), 0);

        // Idle disable clears any retained mirror state and keeps it zero.
        assert_eq!(unsafe { fk_cpu_pool_set_stop_trace_v1(pool, 0) }, 1);
        assert_eq!(test_trace_outstanding(unsafe { &*pool }), 0);
        drop(guard);
    }

    #[test]
    fn stop_trace_mode2_empty_active_mask_is_not_a_stop() {
        let lanes = 2u32;
        let pool = new_pool(lanes);
        enable_stop_trace(pool);
        let requests = [SliceRequest::default(), SliceRequest::default()];
        let mut results = [SliceResult::default(); 2];
        let mut timings = [FkCpuLaneTimingV1::default(); 2];
        let mut guard = ActivePoolGuard::new(pool);
        let generation = begin_split(
            pool,
            &requests,
            &mut results,
            &mut timings,
            std::ptr::null(),
        );
        guard.activate(generation);
        assert_ne!(generation, 0);
        assert_eq!(guard.advance(2), 1);
        let trace = read_stop_trace(pool, generation);
        assert_eq!(trace.phase, STOP_PHASE_TERMINAL);
        assert_eq!(trace.reason, STOP_REASON_NORMAL);
        assert_eq!(trace.initial_active_mask, 0);
        assert_eq!(trace.observed_peer_mask, 0);
        assert_eq!(trace.remaining_ticket_mask, 0);
        assert_eq!(trace.observed_lane, STOP_LANE_NONE);
        assert_eq!(trace.duration_ns, 0);
        assert_eq!(trace.terminal_state, STOP_TERMINAL_SUCCESS);
        assert_eq!(trace.failed, 0);
        drop(guard);
    }

    #[test]
    fn stop_trace_ignores_local_futex_chain_repark_as_global_stop() {
        let (run_counts, results, runs, observed, trace) =
            local_futex_chain_case(CPU_SLICE_EXIT_WAIT, 1, true);
        assert_eq!(run_counts, [0, 3]);
        assert_eq!(observed, 3);
        assert!(results
            .iter()
            .all(|result| result.exit == CPU_SLICE_EXIT_WAIT));
        assert_eq!(runs.len(), 3);
        let trace = trace.expect("trace snapshot");
        assert_eq!(trace.phase, STOP_PHASE_TERMINAL);
        assert_eq!(trace.reason, STOP_REASON_NORMAL);
        assert_eq!(trace.duration_ns, 0);
        assert_eq!(trace.terminal_state, STOP_TERMINAL_SUCCESS);
        assert_eq!(trace.failed, 0);
        assert_eq!(trace.observed_lane, STOP_LANE_NONE);
        assert_eq!(trace.logical_tid, STOP_TID_NONE);
    }

    mod owned_leases;
    mod owned_local_futex;
}
