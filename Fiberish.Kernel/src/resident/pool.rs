//! Shared lifecycle for a pool of resident workers.
//!
//! The pool owns unique generation identities, lane admission, generation-
//! checked resume delivery, opt-in tracked job completions and stop/quiesce
//! ordering. Thread creation stays in the platform adapter so Browser and
//! Native drive the same state transitions.
mod completion;
mod observation;

pub use completion::{CompletionPhase, TrackedCompletion, TrackedTicket};
pub use observation::PoolObservation;

use super::worker::{
    ResumeToken, StepContext, StepOutcome, StepPublication, Worker, WorkerPhase, WorkerStep,
};
use completion::CompletionBook;
use std::fmt;
use std::sync::atomic::{AtomicU64, AtomicU8, Ordering};
use std::sync::{Condvar, Mutex, MutexGuard};

const STARTING: u8 = 0;
const RUNNING: u8 = 1;
const STOPPING: u8 = 2;
const STOPPED: u8 = 3;
const FAILED: u8 = 4;
const QUIESCING: u8 = 5;

static NEXT_POOL_GENERATION: AtomicU64 = AtomicU64::new(1);

// Checked, non-recycling generation allocation. `0` is reserved and reaching
// `u64::MAX` exhausts the counter permanently.
fn allocate_generation(counter: &AtomicU64) -> Option<u64> {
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

#[repr(u8)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum PoolState {
    Starting = STARTING,
    Running = RUNNING,
    Stopping = STOPPING,
    Stopped = STOPPED,
    Failed = FAILED,
    Quiescing = QUIESCING,
}

impl PoolState {
    fn from_raw(raw: u8) -> Self {
        match raw {
            STARTING => Self::Starting,
            RUNNING => Self::Running,
            STOPPING => Self::Stopping,
            STOPPED => Self::Stopped,
            FAILED => Self::Failed,
            QUIESCING => Self::Quiescing,
            _ => unreachable!("invalid pool state {raw}"),
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum PoolError {
    InvalidLane(usize),
    InvalidLaneCount(usize),
    LaneHosted(usize),
    LaneBusy(usize),
    NotRunning,
    GenerationExhausted,
    NotQuiescing,
    NotQuiescent,
    EpochExhausted,
}

impl fmt::Display for PoolError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::InvalidLane(lane) => write!(f, "invalid pool lane {lane}"),
            Self::InvalidLaneCount(count) => {
                write!(f, "invalid pool lane count {count}")
            }
            Self::LaneHosted(lane) => {
                write!(f, "pool lane {lane} runs on a thread")
            }
            Self::LaneBusy(lane) => write!(f, "pool lane {lane} has an active or unconsumed job"),
            Self::NotRunning => write!(f, "pool admission is not open"),
            Self::GenerationExhausted => write!(f, "pool generation exhausted"),
            Self::NotQuiescing => write!(f, "pool is not quiescing"),
            Self::NotQuiescent => write!(f, "pool has not drained for quiesce"),
            Self::EpochExhausted => write!(f, "pool admission epoch exhausted"),
        }
    }
}

impl std::error::Error for PoolError {}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum PoolFinish {
    Completed,
    Stopped,
    Failed,
    Yielded(PoolToken),
}

/// Resume handle bound to one pool generation, admission epoch and lane.
/// Stale callbacks from an older pool, epoch or yield are rejected by
/// `Pool::resume`.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct PoolToken {
    pool: u64,
    epoch: u64,
    lane: u32,
    resume: ResumeToken,
}

impl PoolToken {
    pub fn pool_generation(self) -> u64 {
        self.pool
    }

    pub fn epoch(self) -> u64 {
        self.epoch
    }

    pub fn lane(self) -> u32 {
        self.lane
    }

    pub fn resume(self) -> ResumeToken {
        self.resume
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ResumeRejection {
    WrongPool,
    WrongLane,
    Stopped,
    Stale,
}

pub struct Pool {
    generation: u64,
    epoch: AtomicU64,
    lanes: Vec<Worker>,
    state: AtomicU8,
    gate: Mutex<()>,
    completions: Mutex<CompletionBook>,
    completion_cv: Condvar,
    quiesce_cv: Condvar,
}

fn completion_phase(phase: WorkerPhase) -> Option<CompletionPhase> {
    match phase {
        WorkerPhase::Done => Some(CompletionPhase::Completed),
        WorkerPhase::Stopped => Some(CompletionPhase::Stopped),
        WorkerPhase::Failed => Some(CompletionPhase::Failed),
        _ => None,
    }
}

impl Pool {
    /// Create a starting pool. Lanes accept no work and no resumes until the
    /// platform adapter calls `activate` after all startup work succeeds.
    pub fn new(lanes: usize, spin_us: u32) -> Result<Self, PoolError> {
        Self::new_with_generation_counter(lanes, spin_us, &NEXT_POOL_GENERATION)
    }

    fn new_with_generation_counter(
        lanes: usize,
        spin_us: u32,
        generation_counter: &AtomicU64,
    ) -> Result<Self, PoolError> {
        if lanes == 0 || lanes > 64 {
            return Err(PoolError::InvalidLaneCount(lanes));
        }
        let generation =
            allocate_generation(generation_counter).ok_or(PoolError::GenerationExhausted)?;
        Ok(Self {
            generation,
            epoch: AtomicU64::new(1),
            lanes: (0..lanes).map(|_| Worker::new(spin_us)).collect(),
            state: AtomicU8::new(STARTING),
            gate: Mutex::new(()),
            completions: Mutex::new(CompletionBook::new(lanes)),
            completion_cv: Condvar::new(),
            quiesce_cv: Condvar::new(),
        })
    }

    pub fn generation(&self) -> u64 {
        self.generation
    }

    /// Current admission epoch. `restore_admission` increments it after a
    /// checkpoint so pre-checkpoint resume callbacks are rejected.
    pub fn epoch(&self) -> u64 {
        self.epoch.load(Ordering::Acquire)
    }

    pub fn lane_count(&self) -> usize {
        self.lanes.len()
    }

    pub fn state(&self) -> PoolState {
        self.refresh_stopped();
        PoolState::from_raw(self.state.load(Ordering::Acquire))
    }

    fn refresh_stopped(&self) {
        if self.state.load(Ordering::Acquire) == STOPPING
            && self.lanes.iter().all(Worker::is_terminal)
        {
            let _ =
                self.state
                    .compare_exchange(STOPPING, STOPPED, Ordering::AcqRel, Ordering::Acquire);
        }
    }

    /// Open admission after every lane has been prepared. Returns false if
    /// the pool was already activated or stopped.
    pub fn activate(&self) -> bool {
        let _gate = self.gate.lock().unwrap();
        self.state
            .compare_exchange(STARTING, RUNNING, Ordering::AcqRel, Ordering::Acquire)
            .is_ok()
    }

    pub fn is_running(&self) -> bool {
        self.state.load(Ordering::Acquire) == RUNNING
    }

    fn lane(&self, lane: usize) -> Result<&Worker, PoolError> {
        self.lanes.get(lane).ok_or(PoolError::InvalidLane(lane))
    }

    pub fn lane_phase(&self, lane: usize) -> Result<WorkerPhase, PoolError> {
        Ok(self.lane(lane)?.phase())
    }

    /// Publish an untracked job to one lane. Admission closes as soon as stop
    /// or quiesce begins or a lane fails. A tracked lane cannot be reused
    /// until its completion has been consumed.
    pub fn submit(&self, lane: usize, payload: usize) -> bool {
        let _gate = self.gate.lock().unwrap();
        if self.state.load(Ordering::Acquire) != RUNNING {
            return false;
        }
        let worker = match self.lane(lane) {
            Ok(worker) => worker,
            Err(_) => return false,
        };
        if !self.completions.lock().unwrap().is_empty(lane) {
            return false;
        }
        worker.submit_job(payload)
    }

    /// Publish an opt-in tracked job. The returned ticket binds the pool, lane
    /// and a distinct monotonic per-lane submission generation. A lane accepts
    /// no tracked or untracked resubmission until the old tracked completion
    /// has been consumed with `try_take` or `take_any`.
    pub fn submit_tracked(&self, lane: usize, payload: usize) -> Result<TrackedTicket, PoolError> {
        let _gate = self.gate.lock().unwrap();
        if self.state.load(Ordering::Acquire) != RUNNING {
            return Err(PoolError::NotRunning);
        }
        let worker = self.lane(lane)?;
        let generation = {
            let book = self.completions.lock().unwrap();
            if !book.is_empty(lane) {
                return Err(PoolError::LaneBusy(lane));
            }
            book.next_generation(lane)
                .ok_or(PoolError::GenerationExhausted)?
        };
        if !worker.submit_job(payload) {
            return Err(PoolError::LaneBusy(lane));
        }
        let activated = self
            .completions
            .lock()
            .unwrap()
            .activate(lane, generation, payload);
        debug_assert!(activated, "tracked lane changed under admission gate");
        Ok(TrackedTicket {
            pool: self.generation,
            lane: lane as u32,
            generation,
        })
    }

    fn sync_terminal_locked(&self, book: &mut CompletionBook) -> bool {
        let mut active = book.active_mask();
        let mut changed = false;
        while active != 0 {
            let lane = active.trailing_zeros() as usize;
            active &= active - 1;
            if let Some(phase) = completion_phase(self.lanes[lane].phase()) {
                changed |= book.complete(lane, phase);
            }
        }
        changed
    }

    /// Claim a tracked completion without blocking. Returns `None` when the
    /// ticket is foreign, stale, or the lane's job has not terminated yet.
    pub fn try_take(&self, ticket: TrackedTicket) -> Option<TrackedCompletion> {
        if ticket.pool_generation() != self.generation {
            return None;
        }
        let lane = ticket.lane() as usize;
        if lane >= self.lanes.len() {
            return None;
        }
        let phase = completion_phase(self.lanes[lane].phase());
        let mut book = self.completions.lock().unwrap();
        let synced = phase.is_some_and(|phase| book.complete(lane, phase));
        let completion = book.take_ticket(self.generation, ticket);
        drop(book);
        if synced {
            self.completion_cv.notify_all();
        }
        if synced || completion.is_some() {
            self.quiesce_cv.notify_all();
        }
        completion
    }

    /// Take one ready tracked completion from any lane without blocking.
    pub fn take_any(&self) -> Option<TrackedCompletion> {
        let mut book = self.completions.lock().unwrap();
        let synced = self.sync_terminal_locked(&mut book);
        let completion = book.take_any(self.generation);
        drop(book);
        if synced {
            self.completion_cv.notify_all();
        }
        if completion.is_some() {
            self.quiesce_cv.notify_all();
        }
        completion
    }

    /// Drain up to `out.len()` ready tracked completions without blocking.
    /// Returns the number written.
    pub fn take_any_into(&self, out: &mut [TrackedCompletion]) -> usize {
        if out.is_empty() {
            return 0;
        }
        let mut book = self.completions.lock().unwrap();
        let synced = self.sync_terminal_locked(&mut book);
        let count = book.take_any_into(self.generation, out);
        drop(book);
        if synced {
            self.completion_cv.notify_all();
        }
        if count != 0 {
            self.quiesce_cv.notify_all();
        }
        count
    }

    /// Block until any tracked completion is ready, then remove one. Returns
    /// `None` once the pool is closed and no tracked job remains active.
    /// Browser owners must not block on this method; they call `take_any`
    /// from their wake path instead.
    pub fn wait_any(&self) -> Option<TrackedCompletion> {
        let book = self.completions.lock().unwrap();
        let mut book = self.wait_ready(book)?;
        let completion = book.take_any(self.generation);
        drop(book);
        if completion.is_some() {
            self.quiesce_cv.notify_all();
        }
        completion
    }

    /// Block until at least one tracked completion is ready, then drain up to
    /// `out.len()` of them without leaving a notification behind. Returns 0
    /// once the pool is closed and no tracked job remains active.
    pub fn wait_any_into(&self, out: &mut [TrackedCompletion]) -> usize {
        if out.is_empty() {
            return 0;
        }
        let book = self.completions.lock().unwrap();
        let Some(mut book) = self.wait_ready(book) else {
            return 0;
        };
        let count = book.take_any_into(self.generation, out);
        drop(book);
        if count != 0 {
            self.quiesce_cv.notify_all();
        }
        count
    }

    fn wait_ready<'a>(
        &self,
        mut book: MutexGuard<'a, CompletionBook>,
    ) -> Option<MutexGuard<'a, CompletionBook>> {
        loop {
            let synced = self.sync_terminal_locked(&mut book);
            if book.has_ready() {
                if synced {
                    self.completion_cv.notify_all();
                }
                return Some(book);
            }
            let raw = self.state.load(Ordering::Acquire);
            if !matches!(raw, STARTING | RUNNING | QUIESCING) && !book.has_active() {
                return None;
            }
            book = self
                .completion_cv
                .wait(book)
                .unwrap_or_else(|error| error.into_inner());
        }
    }

    /// Claim one resumable step from a lane. The admission gate linearizes
    /// this against `stop` and `quiesce`, so no claim can succeed after
    /// admission closes. Pending work submitted before quiesce still drains.
    pub fn claim_step(&self, lane: usize) -> Result<WorkerStep, PoolError> {
        let _gate = self.gate.lock().unwrap();
        let worker = self.lane(lane)?;
        match self.state.load(Ordering::Acquire) {
            RUNNING | QUIESCING => Ok(worker.claim_step()),
            STARTING => Ok(WorkerStep::Park),
            _ => Ok(WorkerStep::Exit),
        }
    }

    /// Publish a claimed step outcome and wrap a yield in the pool identity.
    /// A failed step closes pool admission and is reported separately. A
    /// terminating step publishes the lane's tracked completion once.
    pub fn finish_step(
        &self,
        lane: usize,
        step: StepContext,
        outcome: StepOutcome,
    ) -> Result<PoolFinish, PoolError> {
        let _gate = self.gate.lock().unwrap();
        let worker = self.lane(lane)?;
        let failed = outcome == StepOutcome::Failed;
        if failed {
            let raw = self.state.load(Ordering::Acquire);
            if raw == RUNNING || raw == QUIESCING {
                self.state.store(FAILED, Ordering::Release);
            }
            for (index, other) in self.lanes.iter().enumerate() {
                if index != lane {
                    other.cancel_for_failure();
                }
            }
        }
        let publication = worker.finish_step(step, outcome);
        let published = {
            let mut book = self.completions.lock().unwrap();
            let mut published = false;
            if failed {
                for (index, other) in self.lanes.iter().enumerate() {
                    if index != lane && other.is_stopped() {
                        published |= book.complete(index, CompletionPhase::Stopped);
                    }
                }
            }
            published |= match publication {
                StepPublication::Completed => book.complete(lane, CompletionPhase::Completed),
                StepPublication::Stopped => book.complete(lane, CompletionPhase::Stopped),
                StepPublication::Failed => book.complete(lane, CompletionPhase::Failed),
                StepPublication::Yielded(_) => false,
            };
            published
        };
        if published {
            self.completion_cv.notify_all();
        }
        self.quiesce_cv.notify_all();
        let epoch = self.epoch.load(Ordering::Acquire);
        Ok(match publication {
            StepPublication::Completed => PoolFinish::Completed,
            StepPublication::Stopped => PoolFinish::Stopped,
            StepPublication::Failed => PoolFinish::Failed,
            StepPublication::Yielded(resume) => PoolFinish::Yielded(PoolToken {
                pool: self.generation,
                epoch,
                lane: lane as u32,
                resume,
            }),
        })
    }

    /// Deliver a resume callback. The pool generation, admission epoch, lane
    /// and worker token must all still match an open pool and yielded lane.
    pub fn resume(&self, token: PoolToken) -> Result<(), ResumeRejection> {
        if token.pool != self.generation {
            return Err(ResumeRejection::WrongPool);
        }
        self.resume_inner(token.lane, token.resume, Some(token.epoch))
    }

    /// Deliver a lane-scoped resume token for a driver that already owns the
    /// lane binding. The worker still validates its unique token and phase.
    pub fn resume_lane(&self, lane: u32, token: ResumeToken) -> Result<(), ResumeRejection> {
        self.resume_inner(lane, token, None)
    }

    fn resume_inner(
        &self,
        lane: u32,
        token: ResumeToken,
        epoch: Option<u64>,
    ) -> Result<(), ResumeRejection> {
        let _gate = self.gate.lock().unwrap();
        let worker = self
            .lanes
            .get(lane as usize)
            .ok_or(ResumeRejection::WrongLane)?;
        let raw = self.state.load(Ordering::Acquire);
        if raw != RUNNING && raw != QUIESCING {
            return Err(ResumeRejection::Stopped);
        }
        if epoch.is_some_and(|epoch| epoch != self.epoch.load(Ordering::Acquire)) {
            return Err(ResumeRejection::Stale);
        }
        if worker.resume(token) {
            Ok(())
        } else if matches!(
            worker.phase(),
            WorkerPhase::Stopped | WorkerPhase::Stopping | WorkerPhase::Failed
        ) {
            Err(ResumeRejection::Stopped)
        } else {
            Err(ResumeRejection::Stale)
        }
    }

    pub fn wait_for_step(&self, lane: usize) -> Result<(), PoolError> {
        self.lane(lane)?.wait_for_step();
        Ok(())
    }

    pub fn wait_job(&self, lane: usize) -> Result<WorkerPhase, PoolError> {
        Ok(self.lane(lane)?.wait_job())
    }

    pub fn wait_yielded(&self, lane: usize) -> Result<bool, PoolError> {
        Ok(self.lane(lane)?.wait_yielded())
    }

    /// Close admission, cancel unclaimed and yielded work and mark running
    /// lanes stopping. The admission gate prevents any later claim from
    /// starting work. Every active tracked job receives one terminal
    /// completion, immediately for cancelled work or on drain for running
    /// steps. The driver must still join every started lane.
    pub fn stop(&self) {
        {
            let _gate = self.gate.lock().unwrap();
            let raw = self.state.load(Ordering::Acquire);
            if raw != STOPPING && raw != STOPPED {
                self.state.store(STOPPING, Ordering::Release);
            }
            for worker in &self.lanes {
                worker.stop();
            }
            let mut book = self.completions.lock().unwrap();
            for (index, worker) in self.lanes.iter().enumerate() {
                if worker.is_stopped() {
                    let _ = book.complete(index, CompletionPhase::Stopped);
                }
            }
        }
        self.completion_cv.notify_all();
        self.quiesce_cv.notify_all();
        self.refresh_stopped();
    }

    /// Wait for every lane to publish a terminal phase after `stop` and seal
    /// the pool as stopped. Never call this while a running step needs the
    /// current thread to finish or resume.
    pub fn wait_stopped(&self) {
        for worker in &self.lanes {
            worker.wait_stopped();
        }
        self.refresh_stopped();
    }

    /// Close admission for a normal checkpoint without cancelling or stopping
    /// any lane. Pending, yielded and running work continues to drain through
    /// `claim_step`, `resume` and `finish_step`. Returns false unless the pool
    /// was running.
    pub fn quiesce(&self) -> bool {
        let _gate = self.gate.lock().unwrap();
        if self.state.load(Ordering::Acquire) != RUNNING {
            return false;
        }
        {
            let _book = self.completions.lock().unwrap();
            self.state.store(QUIESCING, Ordering::Release);
        }
        self.quiesce_cv.notify_all();
        true
    }

    fn quiescent_locked(&self, book: &CompletionBook) -> bool {
        self.state.load(Ordering::Acquire) == QUIESCING
            && book.is_drained()
            && self
                .lanes
                .iter()
                .all(|worker| matches!(worker.phase(), WorkerPhase::Idle | WorkerPhase::Done))
    }

    /// Read an allocation-free diagnostic snapshot of pool identity, worker
    /// phases, real parked drivers and tracked completion masks. See
    /// `PoolObservation` for snapshot consistency and limits: this is not a
    /// global stop, and `is_quiescent`/`wait_quiescent` remain the only
    /// checkpoint rendezvous proof. Observation does not sync or consume
    /// completions and never changes admission, jobs or wakeups.
    pub fn observe(&self) -> PoolObservation {
        let _gate = self.gate.lock().unwrap();
        let mut state = PoolState::from_raw(self.state.load(Ordering::Acquire));
        if state == PoolState::Stopping && self.lanes.iter().all(Worker::is_terminal) {
            state = PoolState::Stopped;
        }
        let mut observation = PoolObservation::new(
            self.generation,
            self.epoch.load(Ordering::Acquire),
            state,
            self.lanes.len(),
        );
        for (lane, worker) in self.lanes.iter().enumerate() {
            let (phase, parked) = worker.observe_phase_and_parked();
            observation.record_lane(lane, phase, parked);
        }
        let book = self.completions.lock().unwrap();
        observation.tracked_active_mask = book.active_mask();
        observation.tracked_ready_mask = book.ready_mask();
        observation.quiescent = self.quiescent_locked(&book);
        observation
    }

    /// Explicit rendezvous check for checkpoint: admission is closed, every
    /// tracked lane is empty (no active job and no unconsumed completion
    /// payload), and every worker has drained its current job.
    pub fn is_quiescent(&self) -> bool {
        let book = self.completions.lock().unwrap();
        self.quiescent_locked(&book)
    }

    /// Block until the checkpoint rendezvous succeeds. Returns false if the
    /// pool left quiescing (stopped or failed) before draining.
    pub fn wait_quiescent(&self) -> bool {
        let mut book = self.completions.lock().unwrap();
        loop {
            if self.quiescent_locked(&book) {
                return true;
            }
            if self.state.load(Ordering::Acquire) != QUIESCING {
                return false;
            }
            book = self
                .quiesce_cv
                .wait(book)
                .unwrap_or_else(|error| error.into_inner());
        }
    }

    /// Restore admission after a completed checkpoint rendezvous with a fresh
    /// admission epoch. Every resume token issued before the checkpoint is
    /// rejected as stale and every lane's submission counter stays monotonic.
    pub fn restore_admission(&self) -> Result<u64, PoolError> {
        let _gate = self.gate.lock().unwrap();
        let book = self.completions.lock().unwrap();
        if self.state.load(Ordering::Acquire) != QUIESCING {
            return Err(PoolError::NotQuiescing);
        }
        if !self.quiescent_locked(&book) {
            return Err(PoolError::NotQuiescent);
        }
        let next = self
            .epoch
            .load(Ordering::Acquire)
            .checked_add(1)
            .ok_or(PoolError::EpochExhausted)?;
        self.epoch.store(next, Ordering::Release);
        self.state.store(RUNNING, Ordering::Release);
        drop(book);
        self.quiesce_cv.notify_all();
        Ok(next)
    }

    #[cfg(not(target_arch = "wasm32"))]
    pub(super) fn mark_stopped(&self) {
        let _gate = self.gate.lock().unwrap();
        if self.lanes.iter().all(Worker::is_terminal) {
            let _ =
                self.state
                    .compare_exchange(STOPPING, STOPPED, Ordering::AcqRel, Ordering::Acquire);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn pooled(lanes: usize) -> Pool {
        let pool = Pool::new(lanes, 0).unwrap();
        assert_eq!(pool.state(), PoolState::Starting);
        assert!(!pool.submit(0, 1));
        assert!(pool.activate());
        assert!(!pool.activate());
        assert_eq!(pool.state(), PoolState::Running);
        pool
    }

    #[test]
    fn validates_lane_count_and_generations() {
        assert!(matches!(
            Pool::new(0, 0),
            Err(PoolError::InvalidLaneCount(0))
        ));
        assert!(matches!(
            Pool::new(65, 0),
            Err(PoolError::InvalidLaneCount(65))
        ));
        let a = pooled(1);
        let b = pooled(1);
        assert_ne!(a.generation(), b.generation());
        assert_eq!(a.claim_step(1).unwrap_err(), PoolError::InvalidLane(1));
        assert_eq!(a.state(), PoolState::Running);
    }

    #[test]
    fn stops_an_entire_pool_and_rejects_resumes() {
        let pool = pooled(2);
        assert!(pool.submit(0, 10));
        assert!(pool.submit(1, 20));
        let WorkerStep::Run(step) = pool.claim_step(0).unwrap() else {
            panic!("expected step");
        };
        let PoolFinish::Yielded(token) = pool.finish_step(0, step, StepOutcome::Yield).unwrap()
        else {
            panic!("expected yield");
        };
        assert_eq!(token.lane(), 0);
        assert_eq!(token.pool_generation(), pool.generation());
        assert_eq!(pool.resume(token), Ok(()));
        let WorkerStep::Run(resumed) = pool.claim_step(0).unwrap() else {
            panic!("expected resumed step");
        };
        assert_eq!(resumed.resume, Some(token.resume()));
        pool.stop();
        assert_eq!(pool.state(), PoolState::Stopping);
        assert_eq!(pool.resume(token), Err(ResumeRejection::Stopped));
        assert!(!pool.submit(0, 30));
        assert_eq!(pool.claim_step(1).unwrap(), WorkerStep::Exit);
        assert_eq!(
            pool.finish_step(0, resumed, StepOutcome::Yield).unwrap(),
            PoolFinish::Stopped
        );
        assert_eq!(pool.state(), PoolState::Stopped);
        assert_eq!(pool.claim_step(0).unwrap(), WorkerStep::Exit);
        pool.stop();
        pool.wait_stopped();
        assert_eq!(pool.state(), PoolState::Stopped);
    }

    #[test]
    fn stale_lane_and_pool_tokens_are_rejected() {
        let first = pooled(1);
        let second = pooled(1);
        assert!(first.submit(0, 1));
        let WorkerStep::Run(step) = first.claim_step(0).unwrap() else {
            panic!("expected step");
        };
        let PoolFinish::Yielded(token) = first.finish_step(0, step, StepOutcome::Yield).unwrap()
        else {
            panic!("expected yield");
        };
        assert_eq!(second.resume(token), Err(ResumeRejection::WrongPool));
        let wrong_lane = PoolToken {
            pool: first.generation(),
            epoch: token.epoch(),
            lane: 3,
            resume: token.resume(),
        };
        assert_eq!(first.resume(wrong_lane), Err(ResumeRejection::WrongLane));
        assert_eq!(first.resume(token), Ok(()));
        assert_eq!(first.resume(token), Err(ResumeRejection::Stale));
        let WorkerStep::Run(resumed) = first.claim_step(0).unwrap() else {
            panic!("expected resumed step");
        };
        let PoolFinish::Yielded(next) = first.finish_step(0, resumed, StepOutcome::Yield).unwrap()
        else {
            panic!("expected second yield");
        };
        assert_ne!(next, token);
        assert_eq!(first.resume(token), Err(ResumeRejection::Stale));
        assert_eq!(first.resume(next), Ok(()));
    }

    #[test]
    fn pending_stop_cancels_unclaimed_work_without_running_step() {
        let pool = pooled(1);
        assert!(pool.submit(0, 5));
        pool.stop();
        assert_eq!(pool.claim_step(0).unwrap(), WorkerStep::Exit);
        assert_eq!(pool.lane_phase(0).unwrap(), WorkerPhase::Stopped);
        assert_eq!(pool.state(), PoolState::Stopped);
    }

    #[test]
    fn stopping_wait_is_bounded_by_running_step() {
        let pool = pooled(1);
        assert!(pool.submit(0, 5));
        let WorkerStep::Run(step) = pool.claim_step(0).unwrap() else {
            panic!("expected step");
        };
        pool.stop();
        assert_eq!(pool.lane_phase(0).unwrap(), WorkerPhase::Stopping);
        assert_eq!(pool.state(), PoolState::Stopping);
        assert_eq!(
            pool.finish_step(0, step, StepOutcome::Complete).unwrap(),
            PoolFinish::Stopped
        );
        assert_eq!(pool.state(), PoolState::Stopped);
        pool.wait_stopped();
    }
    #[test]
    fn failed_step_closes_admission_and_reports_failure() {
        let pool = pooled(2);
        assert!(pool.submit(0, 1));
        assert!(pool.submit(1, 2));
        let WorkerStep::Run(step) = pool.claim_step(0).unwrap() else {
            panic!("expected step");
        };
        assert_eq!(
            pool.finish_step(0, step, StepOutcome::Failed).unwrap(),
            PoolFinish::Failed
        );
        assert_eq!(pool.lane_phase(0).unwrap(), WorkerPhase::Failed);
        assert_eq!(pool.wait_job(0).unwrap(), WorkerPhase::Failed);
        assert_eq!(pool.state(), PoolState::Failed);
        assert!(!pool.submit(0, 3));
        assert!(!pool.submit(1, 3));
        assert_eq!(pool.claim_step(0).unwrap(), WorkerStep::Exit);
        assert_eq!(pool.claim_step(1).unwrap(), WorkerStep::Exit);
        pool.stop();
        assert_eq!(pool.claim_step(0).unwrap(), WorkerStep::Exit);
        pool.wait_stopped();
        assert_eq!(pool.state(), PoolState::Stopped);
        assert_eq!(pool.lane_phase(0).unwrap(), WorkerPhase::Failed);
    }

    #[test]
    fn stop_cancels_pending_work_across_all_lanes() {
        let pool = pooled(4);
        for lane in 0..4 {
            assert!(pool.submit(lane, lane));
        }
        pool.stop();
        for lane in 0..4 {
            assert_eq!(pool.claim_step(lane).unwrap(), WorkerStep::Exit);
            assert_eq!(pool.lane_phase(lane).unwrap(), WorkerPhase::Stopped);
        }
        assert_eq!(pool.state(), PoolState::Stopped);
    }

    #[test]
    fn stop_race_never_runs_a_job_twice_or_after_close() {
        use std::sync::{Arc, Barrier};

        for _ in 0..50 {
            let pool = Arc::new(pooled(2));
            assert!(pool.submit(0, 1));
            assert!(pool.submit(1, 2));
            let barrier = Arc::new(Barrier::new(3));
            let mut workers = Vec::new();
            for lane in 0..2 {
                let pool = Arc::clone(&pool);
                let barrier = Arc::clone(&barrier);
                workers.push(std::thread::spawn(move || {
                    barrier.wait();
                    let mut ran = 0usize;
                    loop {
                        match pool.claim_step(lane).unwrap() {
                            WorkerStep::Park => std::thread::yield_now(),
                            WorkerStep::Exit => break,
                            WorkerStep::Run(step) => {
                                ran += 1;
                                let _ = pool.finish_step(lane, step, StepOutcome::Complete);
                            }
                        }
                    }
                    ran
                }));
            }
            barrier.wait();
            pool.stop();
            let ran: usize = workers
                .into_iter()
                .map(|worker| worker.join().unwrap())
                .sum();
            assert!(ran <= 2);
            assert_eq!(pool.claim_step(0).unwrap(), WorkerStep::Exit);
            assert_eq!(pool.claim_step(1).unwrap(), WorkerStep::Exit);
            pool.wait_stopped();
            assert_eq!(pool.state(), PoolState::Stopped);
        }
    }

    fn bounded_wait(pool: std::sync::Arc<Pool>, lane: usize) -> WorkerPhase {
        let (sender, receiver) = std::sync::mpsc::channel();
        std::thread::spawn(move || {
            let _ = sender.send(pool.wait_job(lane).unwrap());
        });
        receiver
            .recv_timeout(std::time::Duration::from_secs(2))
            .expect("wait_job blocked after pool failure")
    }

    #[test]
    fn failure_cancels_pending_yielded_running_and_idle_siblings() {
        use std::sync::Arc;
        let pool = Arc::new(pooled(7));
        assert!(pool.submit(0, 10));
        let WorkerStep::Run(running_yield) = pool.claim_step(0).unwrap() else {
            panic!("expected running yield lane");
        };
        assert!(pool.submit(1, 11));
        assert!(pool.submit(2, 12));
        let WorkerStep::Run(yielded_step) = pool.claim_step(2).unwrap() else {
            panic!("expected yielded lane");
        };
        let PoolFinish::Yielded(token) = pool
            .finish_step(2, yielded_step, StepOutcome::Yield)
            .unwrap()
        else {
            panic!("expected yield");
        };
        assert!(pool.submit(3, 13));
        let WorkerStep::Run(done_step) = pool.claim_step(3).unwrap() else {
            panic!("expected completed lane");
        };
        assert_eq!(
            pool.finish_step(3, done_step, StepOutcome::Complete)
                .unwrap(),
            PoolFinish::Completed
        );
        assert!(pool.submit(6, 16));
        let WorkerStep::Run(running_complete) = pool.claim_step(6).unwrap() else {
            panic!("expected running complete lane");
        };
        assert!(pool.submit(5, 15));
        let WorkerStep::Run(fail_step) = pool.claim_step(5).unwrap() else {
            panic!("expected failing lane");
        };
        assert_eq!(
            pool.finish_step(5, fail_step, StepOutcome::Failed).unwrap(),
            PoolFinish::Failed
        );
        assert_eq!(pool.state(), PoolState::Failed);
        assert_eq!(pool.lane_phase(5).unwrap(), WorkerPhase::Failed);

        assert_eq!(bounded_wait(Arc::clone(&pool), 1), WorkerPhase::Stopped);
        assert_eq!(pool.lane_phase(1).unwrap(), WorkerPhase::Stopped);
        assert_eq!(pool.lane_phase(2).unwrap(), WorkerPhase::Stopped);
        assert_eq!(pool.resume(token), Err(ResumeRejection::Stopped));
        assert_eq!(bounded_wait(Arc::clone(&pool), 2), WorkerPhase::Stopped);
        assert_eq!(pool.lane_phase(3).unwrap(), WorkerPhase::Done);
        assert_eq!(bounded_wait(Arc::clone(&pool), 3), WorkerPhase::Done);
        assert_eq!(pool.lane_phase(4).unwrap(), WorkerPhase::Stopped);
        assert_eq!(bounded_wait(Arc::clone(&pool), 4), WorkerPhase::Stopped);

        assert_eq!(pool.lane_phase(0).unwrap(), WorkerPhase::Stopping);
        assert_eq!(
            pool.finish_step(0, running_yield, StepOutcome::Yield)
                .unwrap(),
            PoolFinish::Stopped
        );
        assert_eq!(pool.lane_phase(0).unwrap(), WorkerPhase::Stopped);
        assert_eq!(pool.lane_phase(6).unwrap(), WorkerPhase::Stopping);
        assert_eq!(
            pool.finish_step(6, running_complete, StepOutcome::Complete)
                .unwrap(),
            PoolFinish::Stopped
        );
        assert_eq!(bounded_wait(Arc::clone(&pool), 0), WorkerPhase::Stopped);
        assert_eq!(bounded_wait(Arc::clone(&pool), 6), WorkerPhase::Stopped);
        for lane in 0..7 {
            assert_eq!(pool.claim_step(lane).unwrap(), WorkerStep::Exit);
            assert!(!pool.submit(lane, 99));
        }
        pool.stop();
        pool.wait_stopped();
        assert_eq!(pool.state(), PoolState::Stopped);
        assert_eq!(pool.lane_phase(5).unwrap(), WorkerPhase::Failed);
    }

    #[test]
    fn tracked_submissions_have_distinct_generations_and_single_delivery() {
        let pool = pooled(2);
        let first = pool.submit_tracked(0, 41).unwrap();
        assert_ticket(&first, &pool, 0, 1);
        assert_eq!(
            pool.submit_tracked(0, 42).unwrap_err(),
            PoolError::LaneBusy(0)
        );
        assert!(!pool.submit(0, 42));

        let WorkerStep::Run(step) = pool.claim_step(0).unwrap() else {
            panic!("expected tracked step");
        };
        assert_eq!(step.payload, 41);
        assert!(pool.try_take(first).is_none());
        assert_eq!(
            pool.finish_step(0, step, StepOutcome::Complete).unwrap(),
            PoolFinish::Completed
        );
        assert_eq!(
            pool.submit_tracked(0, 42).unwrap_err(),
            PoolError::LaneBusy(0)
        );
        assert!(!pool.submit(0, 42));

        let completion = pool.try_take(first).expect("completion visible once");
        assert_eq!(completion.ticket, first);
        assert_eq!(completion.payload, 41);
        assert_eq!(completion.phase(), CompletionPhase::Completed);
        assert!(pool.try_take(first).is_none());

        let second = pool.submit_tracked(0, 42).unwrap();
        assert_ticket(&second, &pool, 0, 2);
        assert_ne!(
            first.submission_generation(),
            second.submission_generation()
        );
        let WorkerStep::Run(step) = pool.claim_step(0).unwrap() else {
            panic!("expected second step");
        };
        pool.finish_step(0, step, StepOutcome::Complete).unwrap();
        // An old ticket cannot consume the new generation's completion.
        assert!(pool.try_take(first).is_none());
        let completion = pool.try_take(second).expect("new generation completion");
        assert_eq!(completion.payload, 42);
        assert_eq!(completion.phase(), CompletionPhase::Completed);
    }

    fn assert_ticket(ticket: &TrackedTicket, pool: &Pool, lane: u32, generation: u64) {
        assert_eq!(ticket.pool_generation(), pool.generation());
        assert_eq!(ticket.lane(), lane);
        assert_eq!(ticket.submission_generation(), generation);
    }

    #[test]
    fn wait_any_and_take_any_deliver_multiple_completions_without_loss() {
        use std::sync::mpsc;
        use std::time::Duration;

        let pool = std::sync::Arc::new(pooled(4));
        let a = pool.submit_tracked(1, 11).unwrap();
        let b = pool.submit_tracked(3, 33).unwrap();
        let c = pool.submit_tracked(0, 5).unwrap();
        let d = pool.submit_tracked(2, 7).unwrap();
        for lane in [0usize, 1, 2, 3] {
            let WorkerStep::Run(step) = pool.claim_step(lane).unwrap() else {
                panic!("expected step on lane {lane}");
            };
            pool.finish_step(lane, step, StepOutcome::Complete).unwrap();
        }
        let mut out = [pool.take_any().expect("first take_any"); 4];
        assert_eq!(pool.take_any_into(&mut out[1..]), 3);
        let mut seen = out
            .iter()
            .map(|item| (item.lane(), item.payload(), item.phase()))
            .collect::<Vec<_>>();
        seen.sort_unstable_by_key(|item| item.0);
        assert_eq!(
            seen,
            vec![
                (0, 5, CompletionPhase::Completed),
                (1, 11, CompletionPhase::Completed),
                (2, 7, CompletionPhase::Completed),
                (3, 33, CompletionPhase::Completed),
            ]
        );
        assert!(pool.try_take(a).is_none());
        assert!(pool.try_take(b).is_none());
        assert!(pool.try_take(c).is_none());
        assert!(pool.try_take(d).is_none());

        let (sender, receiver) = mpsc::channel();
        let waiter_pool = std::sync::Arc::clone(&pool);
        let waiter = std::thread::spawn(move || {
            let first = waiter_pool.wait_any().expect("first waited completion");
            let mut rest = [first; 4];
            let count = waiter_pool.wait_any_into(&mut rest[..3]);
            let mut collected = vec![(first.lane(), first.payload(), first.phase())];
            for item in &rest[..count] {
                collected.push((item.lane(), item.payload(), item.phase()));
            }
            let _ = sender.send(collected);
        });
        let e = pool.submit_tracked(1, 91).unwrap();
        let f = pool.submit_tracked(3, 93).unwrap();
        let WorkerStep::Run(step) = pool.claim_step(1).unwrap() else {
            panic!("expected step on lane 1");
        };
        pool.finish_step(1, step, StepOutcome::Complete).unwrap();
        std::thread::sleep(Duration::from_millis(10));
        let WorkerStep::Run(step) = pool.claim_step(3).unwrap() else {
            panic!("expected step on lane 3");
        };
        pool.finish_step(3, step, StepOutcome::Complete).unwrap();
        let mut collected = receiver
            .recv_timeout(Duration::from_secs(2))
            .expect("wait-any lost a completion notification");
        waiter.join().unwrap();
        collected.sort_unstable_by_key(|item| item.0);
        assert_eq!(
            collected,
            vec![
                (1, 91, CompletionPhase::Completed),
                (3, 93, CompletionPhase::Completed),
            ]
        );
        assert!(pool.try_take(e).is_none());
        assert!(pool.try_take(f).is_none());
    }

    #[test]
    fn cancellation_paths_publish_once_without_stale_writes() {
        // Pending cancellation.
        let pool = pooled(1);
        let pending = pool.submit_tracked(0, 9).unwrap();
        pool.stop();
        let completion = pool.try_take(pending).expect("pending completion");
        assert_eq!(completion.payload, 9);
        assert_eq!(completion.phase, CompletionPhase::Stopped);
        assert!(pool.try_take(pending).is_none());
        pool.stop();
        pool.wait_stopped();
        assert!(pool.try_take(pending).is_none());

        // Yielded cancellation and stale resume callback.
        let pool = pooled(1);
        let yielded = pool.submit_tracked(0, 8).unwrap();
        let WorkerStep::Run(step) = pool.claim_step(0).unwrap() else {
            panic!("expected step");
        };
        let PoolFinish::Yielded(token) = pool.finish_step(0, step, StepOutcome::Yield).unwrap()
        else {
            panic!("expected yield");
        };
        assert!(pool.try_take(yielded).is_none());
        pool.stop();
        assert_eq!(pool.resume(token), Err(ResumeRejection::Stopped));
        let completion = pool.try_take(yielded).expect("yielded completion");
        assert_eq!(completion.phase, CompletionPhase::Stopped);
        assert_eq!(completion.payload, 8);
        assert!(pool.try_take(yielded).is_none());
        pool.wait_stopped();

        // Running drain publishes Stopped rather than Completed.
        let pool = pooled(1);
        let running = pool.submit_tracked(0, 6).unwrap();
        let WorkerStep::Run(step) = pool.claim_step(0).unwrap() else {
            panic!("expected step");
        };
        pool.stop();
        assert!(pool.try_take(running).is_none());
        assert_eq!(
            pool.finish_step(0, step, StepOutcome::Complete).unwrap(),
            PoolFinish::Stopped
        );
        let completion = pool.try_take(running).expect("drained completion");
        assert_eq!(completion.phase, CompletionPhase::Stopped);
        assert_eq!(completion.payload, 6);
        assert!(pool.try_take(running).is_none());
        pool.wait_stopped();
    }

    #[test]
    fn failed_sibling_completes_cancelled_and_draining_tracked_lanes() {
        let pool = pooled(4);
        let pending = pool.submit_tracked(0, 10).unwrap();
        let yielded = pool.submit_tracked(1, 11).unwrap();
        let running = pool.submit_tracked(2, 12).unwrap();
        let failing = pool.submit_tracked(3, 13).unwrap();

        let WorkerStep::Run(yielded_step) = pool.claim_step(1).unwrap() else {
            panic!("expected yielded step");
        };
        let PoolFinish::Yielded(_) = pool
            .finish_step(1, yielded_step, StepOutcome::Yield)
            .unwrap()
        else {
            panic!("expected yield");
        };
        let WorkerStep::Run(running_step) = pool.claim_step(2).unwrap() else {
            panic!("expected running step");
        };
        let WorkerStep::Run(fail_step) = pool.claim_step(3).unwrap() else {
            panic!("expected failing step");
        };
        assert_eq!(
            pool.finish_step(3, fail_step, StepOutcome::Failed).unwrap(),
            PoolFinish::Failed
        );
        assert_eq!(pool.state(), PoolState::Failed);

        let failed_completion = pool.try_take(failing).expect("failed lane completion");
        assert_eq!(failed_completion.phase, CompletionPhase::Failed);
        let pending_completion = pool.try_take(pending).expect("pending sibling completion");
        assert_eq!(pending_completion.phase, CompletionPhase::Stopped);
        let yielded_completion = pool.try_take(yielded).expect("yielded sibling completion");
        assert_eq!(yielded_completion.phase, CompletionPhase::Stopped);
        assert!(pool.try_take(running).is_none());
        assert_eq!(
            pool.finish_step(2, running_step, StepOutcome::Complete)
                .unwrap(),
            PoolFinish::Stopped
        );
        let running_completion = pool.try_take(running).expect("running sibling completion");
        assert_eq!(running_completion.phase, CompletionPhase::Stopped);
        assert_eq!(running_completion.payload, 12);
        assert!(pool.try_take(pending).is_none());
        assert!(pool.try_take(yielded).is_none());
        assert!(pool.try_take(failing).is_none());
        assert!(pool.try_take(running).is_none());
        pool.stop();
        pool.wait_stopped();
    }

    #[test]
    fn quiesce_drains_checkpoint_restores_fresh_epoch_and_rejects_stale() {
        let pool = pooled(2);
        let epoch = pool.epoch();

        // A pending tracked job survives quiesce and drains without cancellation.
        let pending = pool.submit_tracked(1, 77).unwrap();
        assert!(pool.quiesce());
        assert!(!pool.quiesce());
        assert_eq!(pool.state(), PoolState::Quiescing);
        assert_eq!(
            pool.submit_tracked(0, 1).unwrap_err(),
            PoolError::NotRunning
        );
        assert!(!pool.submit(0, 1));
        assert!(!pool.is_quiescent());
        assert_eq!(
            pool.restore_admission().unwrap_err(),
            PoolError::NotQuiescent
        );

        let WorkerStep::Run(step) = pool.claim_step(1).unwrap() else {
            panic!("quiesce must still drain pending work");
        };
        assert_eq!(step.payload, 77);
        assert_eq!(
            pool.finish_step(1, step, StepOutcome::Complete).unwrap(),
            PoolFinish::Completed
        );
        // The completion payload must be consumed before checkpoint rendezvous.
        assert!(!pool.is_quiescent());
        let completion = pool.try_take(pending).expect("drained completion");
        assert_eq!(completion.payload, 77);
        assert_eq!(completion.phase, CompletionPhase::Completed);
        assert!(pool.is_quiescent());

        let restored = pool.restore_admission().unwrap();
        assert_eq!(restored, epoch + 1);
        assert_eq!(pool.epoch(), epoch + 1);
        assert_eq!(pool.state(), PoolState::Running);
        assert_eq!(
            pool.restore_admission().unwrap_err(),
            PoolError::NotQuiescing
        );

        // Restored admission uses a fresh epoch and keeps submission
        // generations monotonic, rejecting both stale tickets and callbacks.
        let fresh = pool.submit_tracked(1, 88).unwrap();
        assert_ticket(&fresh, &pool, 1, 2);
        let WorkerStep::Run(step) = pool.claim_step(1).unwrap() else {
            panic!("expected restored step");
        };
        pool.finish_step(1, step, StepOutcome::Complete).unwrap();
        assert!(pool.try_take(pending).is_none());
        let completion = pool.try_take(fresh).expect("fresh generation completion");
        assert_eq!(completion.payload, 88);
        assert_eq!(completion.phase, CompletionPhase::Completed);

        // Yield on lane zero after restore to exercise epoch-checked resumes.
        let yielded_job = pool.submit_tracked(0, 99).unwrap();
        let WorkerStep::Run(step) = pool.claim_step(0).unwrap() else {
            panic!("expected yield step");
        };
        let PoolFinish::Yielded(token) = pool.finish_step(0, step, StepOutcome::Yield).unwrap()
        else {
            panic!("expected yield");
        };
        assert_eq!(token.epoch(), epoch + 1);
        let stale_epoch = PoolToken { epoch, ..token };
        assert_eq!(pool.resume(stale_epoch), Err(ResumeRejection::Stale));
        assert_eq!(pool.resume(token), Ok(()));
        let WorkerStep::Run(step) = pool.claim_step(0).unwrap() else {
            panic!("expected resumed step");
        };
        pool.finish_step(0, step, StepOutcome::Complete).unwrap();
        let completion = pool.try_take(yielded_job).expect("yielded completion");
        assert_eq!(completion.phase, CompletionPhase::Completed);
    }

    #[test]
    fn quiesce_drains_yielded_work_and_wait_quiescent_wakes() {
        use std::sync::mpsc;
        use std::time::Duration;

        let pool = std::sync::Arc::new(pooled(1));
        let ticket = pool.submit_tracked(0, 31).unwrap();
        let WorkerStep::Run(step) = pool.claim_step(0).unwrap() else {
            panic!("expected yield step");
        };
        let PoolFinish::Yielded(token) = pool.finish_step(0, step, StepOutcome::Yield).unwrap()
        else {
            panic!("expected yield");
        };
        assert!(pool.quiesce());
        let (sender, receiver) = mpsc::channel();
        let waiter = {
            let pool = std::sync::Arc::clone(&pool);
            std::thread::spawn(move || {
                let _ = sender.send(pool.wait_quiescent());
            })
        };
        std::thread::sleep(Duration::from_millis(10));
        assert!(!pool.is_quiescent());
        // Resume is still accepted while quiescing so yielded work drains.
        assert_eq!(pool.resume(token), Ok(()));
        let WorkerStep::Run(step) = pool.claim_step(0).unwrap() else {
            panic!("expected resumed step");
        };
        assert_eq!(
            pool.finish_step(0, step, StepOutcome::Complete).unwrap(),
            PoolFinish::Completed
        );
        assert!(!pool.is_quiescent());
        let completion = pool.try_take(ticket).expect("drained yielded completion");
        assert_eq!(completion.phase, CompletionPhase::Completed);
        assert!(receiver.recv_timeout(Duration::from_secs(2)).unwrap());
        waiter.join().unwrap();
        assert!(pool.restore_admission().is_ok());
    }

    #[test]
    fn stop_during_quiesce_fails_rendezvous_and_closes_waiters() {
        let pool = std::sync::Arc::new(pooled(1));
        let ticket = pool.submit_tracked(0, 12).unwrap();
        assert!(pool.quiesce());
        let waiter = {
            let pool = std::sync::Arc::clone(&pool);
            std::thread::spawn(move || pool.wait_quiescent())
        };
        std::thread::sleep(std::time::Duration::from_millis(10));
        pool.stop();
        assert!(!waiter.join().unwrap());
        assert!(!pool.wait_quiescent());
        let completion = pool.try_take(ticket).expect("stopped completion");
        assert_eq!(completion.phase, CompletionPhase::Stopped);
        assert!(pool.wait_any().is_none());
    }

    #[cfg(not(target_arch = "wasm32"))]
    #[test]
    fn native_pool_hosted_lanes_retire_resubmit_and_shutdown_tracked() {
        use crate::resident::{NativePool, StepHandler};
        use std::sync::Barrier;

        let entered = std::sync::Arc::new(Barrier::new(2));
        let release = std::sync::Arc::new(Barrier::new(2));
        let handler: std::sync::Arc<StepHandler> = {
            let entered = std::sync::Arc::clone(&entered);
            let release = std::sync::Arc::clone(&release);
            std::sync::Arc::new(move |lane, _step| {
                if lane == 1 {
                    entered.wait();
                    release.wait();
                }
                StepOutcome::Complete
            })
        };
        let pool = NativePool::start(2, 0, "tracked vCPU", handler).unwrap();
        let blocked = pool.pool().submit_tracked(1, 0x1111).unwrap();
        entered.wait();
        assert_eq!(pool.pool().lane_phase(1).unwrap(), WorkerPhase::Running);

        let mut previous = None;
        for round in 0..5usize {
            let ticket = pool.pool().submit_tracked(0, 200 + round).unwrap();
            assert_eq!(ticket.submission_generation(), round as u64 + 1);
            if round % 2 == 0 {
                let completion = pool.pool().wait_any().expect("tracked completion");
                assert_eq!(completion.ticket, ticket);
                assert_eq!(completion.payload, 200 + round);
                assert_eq!(completion.phase, CompletionPhase::Completed);
            } else {
                assert_eq!(pool.wait_job(0).unwrap(), WorkerPhase::Done);
                let completion = pool.pool().try_take(ticket).expect("try_take completion");
                assert_eq!(completion.payload, 200 + round);
                assert_eq!(completion.phase, CompletionPhase::Completed);
            }
            if let Some(old) = previous {
                assert!(pool.pool().try_take(old).is_none());
            }
            previous = Some(ticket);
            // Resubmission succeeds only after the old completion is consumed.
            assert_eq!(pool.pool().lane_phase(0).unwrap(), WorkerPhase::Done);
        }

        release.wait();
        let completion = pool.pool().wait_any().expect("blocked lane completion");
        assert_eq!(completion.ticket, blocked);
        assert_eq!(completion.payload, 0x1111);
        assert_eq!(completion.phase, CompletionPhase::Completed);
        pool.shutdown().unwrap();
    }

    #[test]
    fn pool_stop_cancels_pending_and_drains_running_tracked_once() {
        let pool = pooled(2);
        let running = pool.submit_tracked(0, 0x31).unwrap();
        let pending = pool.submit_tracked(1, 0x52).unwrap();
        let WorkerStep::Run(step) = pool.claim_step(0).unwrap() else {
            panic!("expected running tracked step");
        };
        assert_eq!(step.payload, 0x31);
        pool.stop();

        let cancelled = pool.try_take(pending).expect("pending cancellation");
        assert_eq!(cancelled.ticket, pending);
        assert_eq!(cancelled.payload, 0x52);
        assert_eq!(cancelled.phase, CompletionPhase::Stopped);
        assert!(pool.try_take(pending).is_none());
        assert!(pool.try_take(running).is_none());
        assert_eq!(pool.lane_phase(0).unwrap(), WorkerPhase::Stopping);
        assert_eq!(pool.lane_phase(1).unwrap(), WorkerPhase::Stopped);

        assert_eq!(
            pool.finish_step(0, step, StepOutcome::Complete).unwrap(),
            PoolFinish::Stopped
        );
        let drained = pool.try_take(running).expect("running drain completion");
        assert_eq!(drained.ticket, running);
        assert_eq!(drained.payload, 0x31);
        assert_eq!(drained.phase, CompletionPhase::Stopped);
        assert!(pool.try_take(running).is_none());
        assert!(pool.try_take(pending).is_none());
        assert_eq!(pool.state(), PoolState::Stopped);
        pool.wait_stopped();
    }

    #[cfg(not(target_arch = "wasm32"))]
    #[test]
    fn native_pool_shutdown_drains_held_running_tracked_once() {
        use crate::resident::{NativePool, StepHandler};
        use std::sync::mpsc;
        use std::sync::{Arc, Mutex};
        use std::time::Duration;

        let (entered_tx, entered_rx) = mpsc::sync_channel::<()>(1);
        let (release_tx, release_rx) = mpsc::sync_channel::<()>(1);
        let release_rx = Mutex::new(release_rx);
        let handler: Arc<StepHandler> = Arc::new(move |_lane, _step| {
            entered_tx.try_send(()).expect("handler entry signal");
            match release_rx
                .lock()
                .expect("release receiver lock")
                .recv_timeout(Duration::from_secs(2))
            {
                Ok(()) => StepOutcome::Complete,
                Err(_) => StepOutcome::Failed,
            }
        });
        let pool = NativePool::start(1, 0, "shutdown vCPU", handler).unwrap();
        let release = release_tx;
        let ticket = pool.pool().submit_tracked(0, 0xabc).unwrap();
        entered_rx
            .recv_timeout(Duration::from_secs(2))
            .expect("handler did not enter");
        assert_eq!(pool.pool().lane_phase(0).unwrap(), WorkerPhase::Running);
        pool.request_stop();
        assert_eq!(pool.pool().lane_phase(0).unwrap(), WorkerPhase::Stopping);
        assert!(pool.pool().try_take(ticket).is_none());

        release.try_send(()).expect("release handler");
        let shared = Arc::clone(pool.pool());
        pool.shutdown().unwrap();
        let completion = shared.try_take(ticket).expect("shutdown completion");
        assert_eq!(completion.ticket, ticket);
        assert_eq!(completion.payload, 0xabc);
        assert_eq!(completion.phase, CompletionPhase::Stopped);
        assert!(shared.try_take(ticket).is_none());
        assert_eq!(shared.lane_phase(0).unwrap(), WorkerPhase::Stopped);
        assert_eq!(shared.state(), PoolState::Stopped);
    }

    #[test]
    fn observation_tracks_single_lane_phases_yield_resume_and_ready_masks() {
        let pool = pooled(1);
        let initial = pool.observe();
        assert_eq!(initial.generation, pool.generation());
        assert_eq!(initial.epoch, pool.epoch());
        assert_eq!(initial.state, PoolState::Running);
        assert_eq!(initial.lane_count, 1);
        assert_eq!(initial.idle_mask, 1);
        // Merely Idle is not a parked driver.
        assert_eq!(initial.parked_mask, 0);
        assert_eq!(initial.tracked_active_mask, 0);
        assert_eq!(initial.tracked_ready_mask, 0);
        assert!(!initial.is_quiescing());
        assert!(!initial.is_quiescent());

        let ticket = pool.submit_tracked(0, 55).unwrap();
        let pending = pool.observe();
        assert_eq!(pending.pending_mask, 1);
        assert_eq!(pending.idle_mask, 0);
        assert_eq!(pending.tracked_active_mask, 1);
        assert_eq!(pending.tracked_ready_mask, 0);

        let WorkerStep::Run(step) = pool.claim_step(0).unwrap() else {
            panic!("expected running step");
        };
        let running = pool.observe();
        assert_eq!(running.running_mask, 1);
        assert_eq!(running.pending_mask, 0);
        assert_eq!(running.parked_mask, 0);
        assert_eq!(running.tracked_active_mask, 1);

        let PoolFinish::Yielded(token) = pool.finish_step(0, step, StepOutcome::Yield).unwrap()
        else {
            panic!("expected yield");
        };
        let yielded = pool.observe();
        assert_eq!(yielded.yielded_mask, 1);
        assert_eq!(yielded.running_mask, 0);
        assert_eq!(yielded.resumed_mask, 0);
        assert_eq!(yielded.parked_mask, 0);
        assert_eq!(yielded.tracked_active_mask, 1);
        assert_eq!(yielded.tracked_ready_mask, 0);

        assert_eq!(pool.resume(token), Ok(()));
        let resumed = pool.observe();
        assert_eq!(resumed.resumed_mask, 1);
        assert_eq!(resumed.yielded_mask, 0);
        assert_eq!(resumed.running_mask, 0);

        let WorkerStep::Run(step) = pool.claim_step(0).unwrap() else {
            panic!("expected resumed step");
        };
        pool.finish_step(0, step, StepOutcome::Complete).unwrap();
        let ready = pool.observe();
        assert_eq!(ready.done_mask, 1);
        assert_eq!(ready.parked_mask, 0);
        assert_eq!(ready.tracked_active_mask, 0);
        assert_eq!(ready.tracked_ready_mask, 1);
        assert_eq!(pool.try_take(ticket).unwrap().payload, 55);
        let consumed = pool.observe();
        assert_eq!(consumed.tracked_active_mask, 0);
        assert_eq!(consumed.tracked_ready_mask, 0);
    }

    fn observe_until(pool: &Pool, ready: impl Fn(&PoolObservation) -> bool) -> PoolObservation {
        use std::time::{Duration, Instant};
        let deadline = Instant::now() + Duration::from_secs(2);
        loop {
            let observation = pool.observe();
            if ready(&observation) {
                return observation;
            }
            assert!(
                Instant::now() < deadline,
                "observation condition not reached: {observation:?}"
            );
            std::thread::yield_now();
        }
    }

    #[test]
    fn observation_separates_parked_waiter_from_idle_done_and_running_lanes() {
        use std::sync::Arc;

        struct WaiterGuard {
            pool: Arc<Pool>,
            handle: Option<std::thread::JoinHandle<()>>,
        }

        impl WaiterGuard {
            fn shutdown(mut self) {
                self.pool.stop();
                if let Some(handle) = self.handle.take() {
                    handle.join().unwrap();
                }
            }
        }

        impl Drop for WaiterGuard {
            fn drop(&mut self) {
                if let Some(handle) = self.handle.take() {
                    self.pool.stop();
                    let _ = handle.join();
                }
            }
        }

        let pool = Arc::new(pooled(2));
        let waiter = WaiterGuard {
            pool: Arc::clone(&pool),
            handle: Some({
                let pool = Arc::clone(&pool);
                std::thread::spawn(move || loop {
                    match pool.claim_step(1).unwrap() {
                        WorkerStep::Park => {
                            if pool.wait_for_step(1).is_err() {
                                return;
                            }
                        }
                        WorkerStep::Exit => return,
                        WorkerStep::Run(step) => {
                            pool.finish_step(1, step, StepOutcome::Complete).unwrap();
                        }
                    }
                })
            }),
        };
        // Lane 0 is merely Idle; lane 1 is registered in wait_for_step.
        let parked = observe_until(&pool, |o| o.parked_mask == 0b10);
        assert_eq!(parked.idle_mask, 0b11);
        assert_eq!(parked.parked_mask, 0b10);
        assert_eq!(parked.running_mask, 0);

        let held = pool.submit_tracked(0, 10).unwrap();
        let WorkerStep::Run(held_step) = pool.claim_step(0).unwrap() else {
            panic!("expected held step");
        };
        let held_observation = pool.observe();
        assert_eq!(held_observation.running_mask, 0b01);
        assert_eq!(held_observation.idle_mask, 0b10);
        assert_eq!(held_observation.parked_mask, 0b10);
        assert_eq!(held_observation.tracked_active_mask, 0b01);

        assert!(pool.submit(1, 20));
        let completed_waiter = observe_until(&pool, |o| {
            o.done_mask == 0b10 && o.parked_mask == 0b10 && o.running_mask == 0b01
        });
        assert_eq!(completed_waiter.tracked_ready_mask, 0);
        assert_eq!(completed_waiter.tracked_active_mask, 0b01);

        assert_eq!(
            pool.finish_step(0, held_step, StepOutcome::Complete)
                .unwrap(),
            PoolFinish::Completed
        );
        let done = pool.observe();
        assert_eq!(done.done_mask, 0b11);
        // Lane 0 is Done without a parked driver; lane 1 is Done and parked.
        assert_eq!(done.parked_mask, 0b10);
        assert_eq!(done.tracked_active_mask, 0);
        assert_eq!(done.tracked_ready_mask, 0b01);
        assert_eq!(pool.try_take(held).unwrap().payload, 10);

        waiter.shutdown();
        let stopped = pool.observe();
        assert_eq!(stopped.state, PoolState::Stopped);
        assert_eq!(stopped.stopped_mask, 0b11);
        assert_eq!(stopped.parked_mask, 0);
        assert_eq!(stopped.tracked_active_mask, 0);
        assert_eq!(stopped.tracked_ready_mask, 0);
    }

    #[test]
    fn observation_handles_sparse_sixty_four_lane_masks() {
        let pool = pooled(64);
        let idle = pool.observe();
        assert_eq!(idle.lane_count, 64);
        assert_eq!(idle.idle_mask, u64::MAX);
        assert_eq!(idle.parked_mask, 0);
        assert_eq!(idle.tracked_active_mask, 0);
        assert_eq!(idle.tracked_ready_mask, 0);

        let done_ticket = pool.submit_tracked(0, 10).unwrap();
        let WorkerStep::Run(step0) = pool.claim_step(0).unwrap() else {
            panic!("expected lane 0 step");
        };
        pool.finish_step(0, step0, StepOutcome::Complete).unwrap();
        assert_eq!(done_ticket.pool_generation(), pool.generation());

        assert!(pool.submit(5, 11));
        let _yielded_ticket = pool.submit_tracked(37, 12).unwrap();
        let WorkerStep::Run(step37) = pool.claim_step(37).unwrap() else {
            panic!("expected lane 37 step");
        };
        let PoolFinish::Yielded(_) = pool.finish_step(37, step37, StepOutcome::Yield).unwrap()
        else {
            panic!("expected lane 37 yield");
        };

        let _running_ticket = pool.submit_tracked(63, 13).unwrap();
        let WorkerStep::Run(_step63) = pool.claim_step(63).unwrap() else {
            panic!("expected lane 63 step");
        };

        let occupied = (1u64 << 0) | (1u64 << 5) | (1u64 << 37) | (1u64 << 63);
        let sparse = pool.observe();
        assert_eq!(sparse.idle_mask, !occupied);
        assert_eq!(sparse.done_mask, 1u64 << 0);
        assert_eq!(sparse.pending_mask, 1u64 << 5);
        assert_eq!(sparse.yielded_mask, 1u64 << 37);
        assert_eq!(sparse.running_mask, 1u64 << 63);
        assert_eq!(sparse.parked_mask, 0);
        assert_eq!(sparse.tracked_active_mask, (1u64 << 37) | (1u64 << 63));
        assert_eq!(sparse.tracked_ready_mask, 1u64 << 0);
        assert!(!sparse.is_quiescent());
    }

    #[test]
    fn observation_ready_completion_blocks_quiescence_until_consumed_and_restore_changes_epoch() {
        let pool = pooled(1);
        let initial = pool.observe();
        let ticket = pool.submit_tracked(0, 7).unwrap();
        let WorkerStep::Run(step) = pool.claim_step(0).unwrap() else {
            panic!("expected tracked step");
        };
        pool.finish_step(0, step, StepOutcome::Complete).unwrap();

        let ready = pool.observe();
        assert_eq!(ready.tracked_active_mask, 0);
        assert_eq!(ready.tracked_ready_mask, 1);
        assert_eq!(ready.done_mask, 1);
        assert!(!ready.is_quiescent());

        assert!(pool.quiesce());
        let quiescing = pool.observe();
        assert_eq!(quiescing.state, PoolState::Quiescing);
        assert!(quiescing.is_quiescing());
        assert!(!quiescing.is_quiescent());
        assert_eq!(quiescing.tracked_active_mask, 0);
        assert_eq!(quiescing.tracked_ready_mask, 1);
        assert_eq!(
            pool.restore_admission().unwrap_err(),
            PoolError::NotQuiescent
        );

        assert_eq!(pool.try_take(ticket).unwrap().payload, 7);
        let quiescent = pool.observe();
        assert!(quiescent.is_quiescing());
        assert!(quiescent.is_quiescent());
        assert_eq!(quiescent.tracked_ready_mask, 0);
        assert_eq!(quiescent.tracked_active_mask, 0);

        let next_epoch = pool.restore_admission().unwrap();
        let reopened = pool.observe();
        assert_eq!(reopened.generation, initial.generation);
        assert_eq!(reopened.epoch, next_epoch);
        assert_eq!(reopened.state, PoolState::Running);
        assert!(!reopened.is_quiescing());
        assert!(!reopened.is_quiescent());

        // Retained snapshots from before restore cannot match the reopened
        // pool's epoch, and a newly created pool gets a fresh generation.
        assert!(initial.matches(initial.generation, initial.epoch));
        assert!(!initial.matches(reopened.generation, reopened.epoch));
        assert!(!quiescent.matches(reopened.generation, reopened.epoch));
        assert!(reopened.matches(reopened.generation, reopened.epoch));
        let other = pooled(1);
        let other_observation = other.observe();
        assert_ne!(other_observation.generation, reopened.generation);
        assert!(!reopened.matches(other_observation.generation, other_observation.epoch));
    }

    #[test]
    fn pool_generation_allocator_is_checked_and_exhaustion_returns_error() {
        use std::sync::atomic::Ordering;

        let local = AtomicU64::new(u64::MAX - 1);
        assert_eq!(allocate_generation(&local), Some(u64::MAX - 1));
        assert_eq!(local.load(Ordering::Relaxed), u64::MAX);
        assert_eq!(allocate_generation(&local), None);
        assert_eq!(allocate_generation(&local), None);
        assert_eq!(local.load(Ordering::Relaxed), u64::MAX);

        let sentinel = AtomicU64::new(0);
        assert_eq!(allocate_generation(&sentinel), None);
        assert_eq!(sentinel.load(Ordering::Relaxed), 0);

        let exhausted = AtomicU64::new(u64::MAX);
        assert_eq!(
            Pool::new_with_generation_counter(1, 0, &exhausted).err(),
            Some(PoolError::GenerationExhausted)
        );
        assert_eq!(exhausted.load(Ordering::Relaxed), u64::MAX);
    }

    #[test]
    fn observation_reports_only_unsatisfied_registered_step_waits() {
        // Real submit notifies while the synthetic registration remains set,
        // modeling the publisher-releases-Meta-before-waiter-reacquires window.
        let pool = pooled(1);
        pool.lanes[0].set_registered_step_wait_for_test(true);
        assert_eq!(pool.observe().parked_mask, 1);
        assert!(pool.submit(0, 1));
        assert!(pool.lanes[0].registered_step_wait_for_test());
        let submitted = pool.observe();
        assert_eq!(submitted.pending_mask, 1);
        assert_eq!(submitted.parked_mask, 0);

        // Real resume leaves the registration set but Resumed is runnable.
        let pool = pooled(1);
        assert!(pool.submit(0, 2));
        let WorkerStep::Run(step) = pool.claim_step(0).unwrap() else {
            panic!("expected yielded step");
        };
        let PoolFinish::Yielded(token) = pool.finish_step(0, step, StepOutcome::Yield).unwrap()
        else {
            panic!("expected yield");
        };
        pool.lanes[0].set_registered_step_wait_for_test(true);
        assert_eq!(pool.resume(token), Ok(()));
        assert!(pool.lanes[0].registered_step_wait_for_test());
        let resumed = pool.observe();
        assert_eq!(resumed.resumed_mask, 1);
        assert_eq!(resumed.parked_mask, 0);

        // Real stop leaves the terminal Stopped lane excluded.
        let pool = pooled(1);
        pool.lanes[0].set_registered_step_wait_for_test(true);
        pool.stop();
        assert!(pool.lanes[0].registered_step_wait_for_test());
        let stopped = pool.observe();
        assert_eq!(stopped.stopped_mask, 1);
        assert_eq!(stopped.state, PoolState::Stopped);
        assert_eq!(stopped.parked_mask, 0);

        // A failed step excludes the terminal Failed lane.
        let pool = pooled(1);
        assert!(pool.submit(0, 3));
        let WorkerStep::Run(step) = pool.claim_step(0).unwrap() else {
            panic!("expected failing step");
        };
        pool.lanes[0].set_registered_step_wait_for_test(true);
        assert_eq!(
            pool.finish_step(0, step, StepOutcome::Failed).unwrap(),
            PoolFinish::Failed
        );
        assert!(pool.lanes[0].registered_step_wait_for_test());
        let failed = pool.observe();
        assert_eq!(failed.failed_mask, 1);
        assert_eq!(failed.parked_mask, 0);

        // A Done lane is a valid registered wait until failure cancellation
        // sets wake_parked; then the same Done phase must not report parked.
        let pool = pooled(2);
        assert!(pool.submit(0, 4));
        let WorkerStep::Run(done_step) = pool.claim_step(0).unwrap() else {
            panic!("expected completed step");
        };
        pool.finish_step(0, done_step, StepOutcome::Complete)
            .unwrap();
        assert!(pool.submit(1, 5));
        let WorkerStep::Run(fail_step) = pool.claim_step(1).unwrap() else {
            panic!("expected failing sibling step");
        };
        pool.lanes[0].set_registered_step_wait_for_test(true);
        let waiting_done = pool.observe();
        assert_eq!(waiting_done.done_mask, 0b01);
        assert_eq!(waiting_done.parked_mask, 0b01);
        assert_eq!(
            pool.finish_step(1, fail_step, StepOutcome::Failed).unwrap(),
            PoolFinish::Failed
        );
        assert!(pool.lanes[0].registered_step_wait_for_test());
        let woken_done = pool.observe();
        assert_eq!(woken_done.done_mask & 0b01, 0b01);
        assert_eq!(woken_done.failed_mask & 0b10, 0b10);
        assert_eq!(woken_done.parked_mask & 0b01, 0);
    }
}
