//! On-demand pool observation snapshot.
//!
//! Fixed-size, allocation-free copy with no callbacks or state mutation.
//! Diagnostic only: the existing `Pool` quiescence predicate remains the sole
//! checkpoint/global-stop proof.

use super::super::worker::WorkerPhase;
use super::super::PoolState;

/// Point-in-time pool snapshot. Masks use bit `lane` for `0..lane_count`;
/// lanes are sampled one at a time, so this is not an atomic multi-worker
/// instant.
///
/// `parked_mask` reports an unsatisfied registered `wait_for_step` wait: the
/// step predicate was still false under the worker lock. It does not claim
/// the OS descheduled the thread. Merely Idle/Done lanes are excluded, as are
/// runnable or terminal/woken states (Pending, Resumed, Stopped, Failed, or
/// Done with `wake_parked`).
///
/// `yielded_mask` is a lane-local yield awaiting resume; `resumed_mask` is an
/// accepted resume awaiting claim; `running_mask` is a claimed executing step.
/// `tracked_active_mask` and `tracked_ready_mask` are the completion book's
/// disjoint active and unconsumed-terminal masks, read without sync or
/// consumption. `quiescent` is the existing predicate (`Quiescing`, empty
/// book, all lanes Idle/Done) at observation time and can go stale
/// immediately. Compare `generation` and `epoch` before reusing evidence.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct PoolObservation {
    /// Unique pool generation; never reused while the process runs.
    pub generation: u64,
    /// Admission epoch. Incremented by `Pool::restore_admission` after a
    /// quiescent checkpoint with checked arithmetic, so it never wraps or
    /// repeats for this pool.
    pub epoch: u64,
    pub state: PoolState,
    pub lane_count: u32,
    pub idle_mask: u64,
    pub pending_mask: u64,
    pub running_mask: u64,
    pub done_mask: u64,
    pub stopping_mask: u64,
    pub stopped_mask: u64,
    pub yielded_mask: u64,
    pub resumed_mask: u64,
    pub failed_mask: u64,
    /// Unsatisfied registered `Worker::wait_for_step` wait, rechecked under
    /// the worker lock; not an instantaneous OS scheduling state.
    pub parked_mask: u64,
    /// Tracked submissions accepted and not yet terminal in the completion
    /// book.
    pub tracked_active_mask: u64,
    /// Terminal tracked completions stored but not yet consumed. Disjoint from
    /// `tracked_active_mask`.
    pub tracked_ready_mask: u64,
    /// Exact existing quiescence predicate: explicit `Quiescing` state, empty
    /// completion book and every lane `Idle` or `Done`.
    pub quiescent: bool,
}

impl PoolObservation {
    pub(super) fn new(generation: u64, epoch: u64, state: PoolState, lane_count: usize) -> Self {
        Self {
            generation,
            epoch,
            state,
            lane_count: lane_count as u32,
            idle_mask: 0,
            pending_mask: 0,
            running_mask: 0,
            done_mask: 0,
            stopping_mask: 0,
            stopped_mask: 0,
            yielded_mask: 0,
            resumed_mask: 0,
            failed_mask: 0,
            parked_mask: 0,
            tracked_active_mask: 0,
            tracked_ready_mask: 0,
            quiescent: false,
        }
    }

    pub(super) fn record_lane(&mut self, lane: usize, phase: WorkerPhase, parked: bool) {
        debug_assert!(lane < 64);
        let bit = 1u64 << lane;
        let phase_mask = match phase {
            WorkerPhase::Idle => &mut self.idle_mask,
            WorkerPhase::Pending => &mut self.pending_mask,
            WorkerPhase::Running => &mut self.running_mask,
            WorkerPhase::Done => &mut self.done_mask,
            WorkerPhase::Stopping => &mut self.stopping_mask,
            WorkerPhase::Stopped => &mut self.stopped_mask,
            WorkerPhase::Yielded => &mut self.yielded_mask,
            WorkerPhase::Resumed => &mut self.resumed_mask,
            WorkerPhase::Failed => &mut self.failed_mask,
        };
        *phase_mask |= bit;
        if parked {
            self.parked_mask |= bit;
        }
    }

    pub fn is_quiescing(&self) -> bool {
        self.state == PoolState::Quiescing
    }

    pub fn is_quiescent(&self) -> bool {
        self.quiescent
    }

    /// True when this observation still belongs to the same generation and
    /// admission epoch. Both are non-recycling, so stale evidence cannot
    /// alias after restore or pool recreation.
    pub fn matches(&self, generation: u64, epoch: u64) -> bool {
        self.generation == generation && self.epoch == epoch
    }
}
