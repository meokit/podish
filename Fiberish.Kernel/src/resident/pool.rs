//! Shared lifecycle for a pool of resident workers.
//!
//! The pool owns unique generation identities, lane admission, generation-
//! checked resume delivery and stop ordering. Thread creation stays in the
//! platform adapter so Browser and Native drive the same state transitions.
use super::worker::{
    ResumeToken, StepContext, StepOutcome, StepPublication, Worker, WorkerPhase, WorkerStep,
};
use std::fmt;
use std::sync::atomic::{AtomicU64, AtomicU8, Ordering};
use std::sync::Mutex;

const STARTING: u8 = 0;
const RUNNING: u8 = 1;
const STOPPING: u8 = 2;
const STOPPED: u8 = 3;
const FAILED: u8 = 4;

static NEXT_POOL_GENERATION: AtomicU64 = AtomicU64::new(1);

fn next_generation() -> u64 {
    loop {
        let generation = NEXT_POOL_GENERATION.fetch_add(1, Ordering::Relaxed);
        if generation != 0 {
            return generation;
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
}

impl PoolState {
    fn from_raw(raw: u8) -> Self {
        match raw {
            STARTING => Self::Starting,
            RUNNING => Self::Running,
            STOPPING => Self::Stopping,
            STOPPED => Self::Stopped,
            FAILED => Self::Failed,
            _ => unreachable!("invalid pool state {raw}"),
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum PoolError {
    InvalidLane(usize),
    InvalidLaneCount(usize),
    LaneHosted(usize),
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

/// Resume handle bound to one pool generation and lane. Stale callbacks from
/// an older pool or an older yield are rejected by `Pool::resume`.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct PoolToken {
    pool: u64,
    lane: u32,
    resume: ResumeToken,
}

impl PoolToken {
    pub fn pool_generation(self) -> u64 {
        self.pool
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
    lanes: Vec<Worker>,
    state: AtomicU8,
    gate: Mutex<()>,
}

impl Pool {
    /// Create a starting pool. Lanes accept no work and no resumes until the
    /// platform adapter calls `activate` after all startup work succeeds.
    pub fn new(lanes: usize, spin_us: u32) -> Result<Self, PoolError> {
        if lanes == 0 || lanes > 64 {
            return Err(PoolError::InvalidLaneCount(lanes));
        }
        Ok(Self {
            generation: next_generation(),
            lanes: (0..lanes).map(|_| Worker::new(spin_us)).collect(),
            state: AtomicU8::new(STARTING),
            gate: Mutex::new(()),
        })
    }

    pub fn generation(&self) -> u64 {
        self.generation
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

    /// Publish a job to one lane. Admission closes as soon as stop begins or
    /// a lane fails.
    pub fn submit(&self, lane: usize, payload: usize) -> bool {
        let _gate = self.gate.lock().unwrap();
        if self.state.load(Ordering::Acquire) != RUNNING {
            return false;
        }
        match self.lane(lane) {
            Ok(worker) => worker.submit_job(payload),
            Err(_) => false,
        }
    }

    /// Claim one resumable step from a lane. The admission gate linearizes
    /// this against `stop`, so no claim can succeed after admission closes.
    pub fn claim_step(&self, lane: usize) -> Result<WorkerStep, PoolError> {
        let _gate = self.gate.lock().unwrap();
        let worker = self.lane(lane)?;
        match self.state.load(Ordering::Acquire) {
            RUNNING => Ok(worker.claim_step()),
            STARTING => Ok(WorkerStep::Park),
            _ => Ok(WorkerStep::Exit),
        }
    }

    /// Publish a claimed step outcome and wrap a yield in the pool identity.
    /// A failed step closes pool admission and is reported separately.
    pub fn finish_step(
        &self,
        lane: usize,
        step: StepContext,
        outcome: StepOutcome,
    ) -> Result<PoolFinish, PoolError> {
        let _gate = self.gate.lock().unwrap();
        let worker = self.lane(lane)?;
        let failed = outcome == StepOutcome::Failed;
        if failed && self.state.load(Ordering::Acquire) == RUNNING {
            self.state.store(FAILED, Ordering::Release);
        }
        if failed {
            for (index, other) in self.lanes.iter().enumerate() {
                if index != lane {
                    other.cancel_for_failure();
                }
            }
        }
        let publication = worker.finish_step(step, outcome);
        Ok(match publication {
            StepPublication::Completed => PoolFinish::Completed,
            StepPublication::Stopped => PoolFinish::Stopped,
            StepPublication::Failed => PoolFinish::Failed,
            StepPublication::Yielded(resume) => PoolFinish::Yielded(PoolToken {
                pool: self.generation,
                lane: lane as u32,
                resume,
            }),
        })
    }

    /// Deliver a resume callback. The pool generation, lane and worker token
    /// must all still match an open pool and yielded lane.
    pub fn resume(&self, token: PoolToken) -> Result<(), ResumeRejection> {
        if token.pool != self.generation {
            return Err(ResumeRejection::WrongPool);
        }
        self.resume_lane(token.lane, token.resume)
    }

    /// Deliver a lane-scoped resume token for a driver that already owns the
    /// lane binding. The worker still validates its unique token and phase.
    pub fn resume_lane(&self, lane: u32, token: ResumeToken) -> Result<(), ResumeRejection> {
        let _gate = self.gate.lock().unwrap();
        let worker = self
            .lanes
            .get(lane as usize)
            .ok_or(ResumeRejection::WrongLane)?;
        if self.state.load(Ordering::Acquire) != RUNNING {
            return Err(ResumeRejection::Stopped);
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
    /// starting work. The driver must still join every started lane.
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
        }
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
}
