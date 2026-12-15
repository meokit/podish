//! Resumable worker state machine shared by Native and Browser.
//!
//! A worker owns at most one job at a time. The driver claims a step, executes
//! it outside every lock and publishes the outcome with `finish_step`. A step
//! either completes, fails or yields with a generation-checked resume token.
//! No Rust stack frame or borrowed reference survives a yield: only owned
//! scalar state and the token stay in the worker.
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Condvar, Mutex};
use std::time::{Duration, Instant};

const IDLE: u8 = 0;
const PENDING: u8 = 1;
const RUNNING: u8 = 2;
const DONE: u8 = 3;
const STOPPING: u8 = 4;
const STOPPED: u8 = 5;
const YIELDED: u8 = 6;
const RESUMED: u8 = 7;
const FAILED: u8 = 8;

static NEXT_WORKER_ID: AtomicU64 = AtomicU64::new(1);

fn next_worker_id() -> u64 {
    loop {
        let id = NEXT_WORKER_ID.fetch_add(1, Ordering::Relaxed);
        if id != 0 {
            return id;
        }
    }
}

#[repr(u8)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum WorkerPhase {
    Idle = IDLE,
    Pending = PENDING,
    Running = RUNNING,
    Done = DONE,
    Stopping = STOPPING,
    Stopped = STOPPED,
    Yielded = YIELDED,
    Resumed = RESUMED,
    Failed = FAILED,
}

impl WorkerPhase {
    fn from_raw(raw: u8) -> Self {
        match raw {
            IDLE => Self::Idle,
            PENDING => Self::Pending,
            RUNNING => Self::Running,
            DONE => Self::Done,
            STOPPING => Self::Stopping,
            STOPPED => Self::Stopped,
            YIELDED => Self::Yielded,
            RESUMED => Self::Resumed,
            FAILED => Self::Failed,
            _ => unreachable!("invalid worker phase {raw}"),
        }
    }
}

/// Identity of one yielded step. Stale or foreign tokens are rejected.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct ResumeToken {
    worker: u64,
    generation: u64,
}

impl ResumeToken {
    pub fn worker_id(self) -> u64 {
        self.worker
    }

    pub fn generation(self) -> u64 {
        self.generation
    }
}

/// Owned step inputs. `payload` is opaque to the worker and stays valid across
/// yields only as a scalar value; the owner must keep any referenced state
/// alive until completion or join.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct StepContext {
    pub generation: u64,
    pub payload: usize,
    /// Set when this is the continuation of a previously yielded step.
    pub resume: Option<ResumeToken>,
    /// Token to register with external completion if this step yields.
    pub yield_token: ResumeToken,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum StepOutcome {
    Complete,
    /// Park the worker until `resume` accepts `StepContext::yield_token`.
    Yield,
    /// Terminate the lane without publishing a resumable token.
    Failed,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum WorkerStep {
    Park,
    Exit,
    Run(StepContext),
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum StepPublication {
    Completed,
    Stopped,
    Failed,
    Yielded(ResumeToken),
}

struct Meta {
    claim: u64,
    next_resume: u64,
    active_resume: Option<u64>,
    payload: usize,
    /// True while a driver has registered a `wait_for_step` wait under
    /// `lock` and the step predicate was still false. Observers recheck the
    /// predicate under `lock`, so a woken lane is never reported parked.
    step_wait_registered: bool,
}

pub struct Worker {
    id: u64,
    phase: std::sync::atomic::AtomicU8,
    wake_parked: AtomicBool,
    lock: Mutex<Meta>,
    changed: Condvar,
    spin: Duration,
}

impl Worker {
    pub fn new(spin_us: u32) -> Self {
        Self::with_spin(Duration::from_micros(spin_us as u64))
    }

    pub fn with_spin(spin: Duration) -> Self {
        Self {
            id: next_worker_id(),
            phase: std::sync::atomic::AtomicU8::new(IDLE),
            wake_parked: AtomicBool::new(false),
            lock: Mutex::new(Meta {
                claim: 0,
                next_resume: 0,
                active_resume: None,
                payload: 0,
                step_wait_registered: false,
            }),
            changed: Condvar::new(),
            spin,
        }
    }

    pub fn id(&self) -> u64 {
        self.id
    }

    pub fn phase(&self) -> WorkerPhase {
        WorkerPhase::from_raw(self.phase.load(Ordering::Acquire))
    }

    pub fn is_stopped(&self) -> bool {
        self.phase() == WorkerPhase::Stopped
    }

    pub fn is_terminal(&self) -> bool {
        matches!(self.phase(), WorkerPhase::Stopped | WorkerPhase::Failed)
    }

    /// Publish a new job. Only an idle or completed worker accepts a job; a
    /// yielded, running or stopped worker rejects it without disturbing state.
    pub fn submit_job(&self, payload: usize) -> bool {
        let mut meta = self.lock.lock().unwrap();
        let raw = self.phase.load(Ordering::Acquire);
        if raw != IDLE && raw != DONE {
            return false;
        }
        meta.payload = payload;
        self.phase.store(PENDING, Ordering::Release);
        self.changed.notify_all();
        true
    }

    /// Claim the next runnable step, or report that the worker must park or
    /// exit. The caller must later publish exactly one outcome for `Run`.
    pub fn claim_step(&self) -> WorkerStep {
        let mut meta = self.lock.lock().unwrap();
        let raw = self.phase.load(Ordering::Acquire);
        let (resume, payload) = match raw {
            PENDING => (None, meta.payload),
            RESUMED => match meta.active_resume.take() {
                Some(generation) => (
                    Some(ResumeToken {
                        worker: self.id,
                        generation,
                    }),
                    meta.payload,
                ),
                None => {
                    self.stop_locked(&mut meta);
                    return WorkerStep::Exit;
                }
            },
            STOPPED | FAILED => return WorkerStep::Exit,
            _ => return WorkerStep::Park,
        };
        let (Some(claim), Some(next_resume)) =
            (meta.claim.checked_add(1), meta.next_resume.checked_add(1))
        else {
            self.stop_locked(&mut meta);
            return WorkerStep::Exit;
        };
        meta.claim = claim;
        meta.next_resume = next_resume;
        self.phase.store(RUNNING, Ordering::Release);
        WorkerStep::Run(StepContext {
            generation: claim,
            payload,
            resume,
            yield_token: ResumeToken {
                worker: self.id,
                generation: next_resume,
            },
        })
    }

    /// Publish the outcome of a claimed step. Stop preempts a yield. Overflow
    /// of the generation counter terminates the worker rather than reusing a
    /// token.
    pub fn finish_step(&self, step: StepContext, outcome: StepOutcome) -> StepPublication {
        let mut meta = self.lock.lock().unwrap();
        let raw = self.phase.load(Ordering::Acquire);
        assert!(
            raw == RUNNING || raw == STOPPING,
            "finish_step without a running step"
        );
        assert_eq!(
            meta.claim, step.generation,
            "finish_step for a stale or foreign claim"
        );
        assert_eq!(
            step.yield_token.worker, self.id,
            "finish_step with a foreign token"
        );
        if outcome == StepOutcome::Failed {
            meta.active_resume = None;
            meta.payload = 0;
            self.phase.store(FAILED, Ordering::Release);
            self.changed.notify_all();
            return StepPublication::Failed;
        }
        if raw == STOPPING {
            self.stop_locked(&mut meta);
            return StepPublication::Stopped;
        }
        match outcome {
            StepOutcome::Complete => {
                meta.active_resume = None;
                meta.payload = 0;
                self.phase.store(DONE, Ordering::Release);
                self.changed.notify_all();
                StepPublication::Completed
            }
            StepOutcome::Yield => {
                meta.active_resume = Some(step.yield_token.generation);
                self.phase.store(YIELDED, Ordering::Release);
                self.changed.notify_all();
                StepPublication::Yielded(step.yield_token)
            }
            StepOutcome::Failed => unreachable!(),
        }
    }

    /// Accept a resume token once for the currently yielded step. A token from
    /// another worker, an old yield or a stopped worker is rejected.
    pub fn resume(&self, token: ResumeToken) -> bool {
        let meta = self.lock.lock().unwrap();
        if token.worker != self.id {
            return false;
        }
        if self.phase.load(Ordering::Acquire) != YIELDED {
            return false;
        }
        if meta.active_resume != Some(token.generation) {
            return false;
        }
        self.phase.store(RESUMED, Ordering::Release);
        self.changed.notify_all();
        true
    }

    /// Close admission and stop the worker. A pending or yielded job is
    /// cancelled immediately; an executing step finishes first.
    pub fn stop(&self) {
        let mut meta = self.lock.lock().unwrap();
        let raw = self.phase.load(Ordering::Acquire);
        match raw {
            STOPPED | FAILED => (),
            RUNNING => {
                self.phase.store(STOPPING, Ordering::Release);
                self.changed.notify_all();
            }
            STOPPING => {}
            _ => self.stop_locked(&mut meta),
        }
    }

    /// Pool-failure cancellation. Pending, yielded, resumed and idle lanes
    /// stop immediately; running lanes drain through their current step and
    /// publish no new resume token; completed lanes keep their Done state but
    /// wake a parked driver so it can exit.
    pub(super) fn cancel_for_failure(&self) {
        let mut meta = self.lock.lock().unwrap();
        match self.phase.load(Ordering::Acquire) {
            IDLE | PENDING | YIELDED | RESUMED => self.stop_locked(&mut meta),
            RUNNING => self.phase.store(STOPPING, Ordering::Release),
            DONE => self.wake_parked.store(true, Ordering::Release),
            _ => {}
        }
        self.changed.notify_all();
    }

    fn stop_locked(&self, meta: &mut Meta) {
        meta.active_resume = None;
        meta.payload = 0;
        self.phase.store(STOPPED, Ordering::Release);
        self.changed.notify_all();
    }

    fn await_phase(&self, track_step_wait: bool, ready: impl Fn(u8) -> bool) {
        if ready(self.phase.load(Ordering::Acquire)) {
            return;
        }
        if !self.spin.is_zero() {
            let until = Instant::now() + self.spin;
            while Instant::now() < until {
                if ready(self.phase.load(Ordering::Acquire)) {
                    return;
                }
                std::hint::spin_loop();
            }
        }
        let mut meta = self.lock.lock().unwrap();
        while !ready(self.phase.load(Ordering::Acquire)) {
            if track_step_wait {
                meta.step_wait_registered = true;
            }
            meta = self.changed.wait(meta).unwrap();
            if track_step_wait {
                meta.step_wait_registered = false;
            }
        }
    }

    fn step_predicate(&self, raw: u8) -> bool {
        matches!(raw, PENDING | RESUMED | STOPPED | FAILED)
            || self.wake_parked.load(Ordering::Acquire)
    }

    fn step_ready(&self) -> bool {
        self.step_predicate(self.phase.load(Ordering::Acquire))
    }

    /// Park until a step is runnable or the worker is stopped. Only this wait
    /// registers step-wait tracking under the existing lock.
    pub fn wait_for_step(&self) {
        self.await_phase(true, |raw| self.step_predicate(raw));
    }

    /// Read the phase and effective registered step wait as one lock-consistent
    /// pair. A notification may leave `step_wait_registered` set until the
    /// waiter reacquires `Meta`, so the predicate is rechecked under the lock.
    pub(super) fn observe_phase_and_parked(&self) -> (WorkerPhase, bool) {
        let meta = self.lock.lock().unwrap();
        let phase = WorkerPhase::from_raw(self.phase.load(Ordering::Acquire));
        let parked = meta.step_wait_registered && !self.step_ready();
        (phase, parked)
    }

    /// Wait for the current job, including a job already running at stop time.
    /// An idle worker returns immediately, matching the Native ABI. Returns the
    /// terminal phase so the owner can distinguish failure from completion or
    /// stop.
    pub fn wait_job(&self) -> WorkerPhase {
        self.await_phase(false, |raw| matches!(raw, IDLE | DONE | STOPPED | FAILED));
        self.phase()
    }

    /// Wait until the current step yields or reaches a terminal phase.
    /// Returns true when the worker is yielded.
    pub fn wait_yielded(&self) -> bool {
        self.await_phase(false, |raw| {
            matches!(raw, YIELDED | DONE | STOPPED | FAILED)
        });
        self.phase() == WorkerPhase::Yielded
    }

    /// Wait until a stopped or failed worker reaches a terminal phase.
    pub fn wait_stopped(&self) {
        self.await_phase(false, |raw| matches!(raw, STOPPED | FAILED));
    }

    #[cfg(test)]
    pub(super) fn set_registered_step_wait_for_test(&self, registered: bool) {
        self.lock.lock().unwrap().step_wait_registered = registered;
    }

    #[cfg(test)]
    pub(super) fn registered_step_wait_for_test(&self) -> bool {
        self.lock.lock().unwrap().step_wait_registered
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn yields_resume_once_and_reject_stale_or_foreign_tokens() {
        let worker = Worker::new(0);
        let other = Worker::new(0);
        assert!(worker.submit_job(7));
        assert!(!worker.submit_job(8));
        let WorkerStep::Run(first) = worker.claim_step() else {
            panic!("expected first step");
        };
        assert_eq!(first.payload, 7);
        assert_eq!(first.generation, 1);
        assert!(first.resume.is_none());
        let token1 = first.yield_token;
        let StepPublication::Yielded(published) = worker.finish_step(first, StepOutcome::Yield)
        else {
            panic!("expected yield");
        };
        assert_eq!(published, token1);
        assert_eq!(worker.phase(), WorkerPhase::Yielded);
        assert!(!worker.submit_job(9));
        assert!(!other.resume(token1));
        let mut wrong = token1;
        wrong.generation += 1;
        assert!(!worker.resume(wrong));
        assert!(worker.resume(token1));
        assert!(!worker.resume(token1));
        let WorkerStep::Run(second) = worker.claim_step() else {
            panic!("expected resumed step");
        };
        assert_eq!(second.payload, 7);
        assert_eq!(second.resume, Some(token1));
        assert_ne!(second.yield_token, token1);
        let token2 = second.yield_token;
        let StepPublication::Yielded(published) = worker.finish_step(second, StepOutcome::Yield)
        else {
            panic!("expected second yield");
        };
        assert_eq!(published, token2);
        assert!(!worker.resume(token1));
        assert!(worker.resume(token2));
        let WorkerStep::Run(third) = worker.claim_step() else {
            panic!("expected final resume");
        };
        assert_eq!(third.resume, Some(token2));
        assert_eq!(
            worker.finish_step(third, StepOutcome::Complete),
            StepPublication::Completed
        );
        assert_eq!(worker.phase(), WorkerPhase::Done);
        worker.wait_job();
        assert!(!worker.resume(token2));
        assert!(worker.submit_job(11));
        let WorkerStep::Run(fourth) = worker.claim_step() else {
            panic!("expected next job");
        };
        assert_eq!(fourth.payload, 11);
        assert_eq!(fourth.generation, 4);
    }

    #[test]
    fn stop_cancels_pending_and_yielded_work() {
        let pending = Worker::new(0);
        assert!(pending.submit_job(1));
        pending.stop();
        assert_eq!(pending.phase(), WorkerPhase::Stopped);
        assert_eq!(pending.claim_step(), WorkerStep::Exit);
        assert!(!pending.submit_job(2));

        let yielded = Worker::new(0);
        yielded.submit_job(3);
        let WorkerStep::Run(step) = yielded.claim_step() else {
            panic!("expected step");
        };
        yielded.finish_step(step, StepOutcome::Yield);
        yielded.stop();
        assert_eq!(yielded.phase(), WorkerPhase::Stopped);
        assert!(!yielded.resume(step.yield_token));
        assert_eq!(yielded.claim_step(), WorkerStep::Exit);
    }

    #[test]
    fn stop_during_running_preempts_completion_and_yield() {
        let worker = Worker::new(0);
        worker.submit_job(1);
        let WorkerStep::Run(step) = worker.claim_step() else {
            panic!("expected step");
        };
        worker.stop();
        assert_eq!(worker.phase(), WorkerPhase::Stopping);
        assert_eq!(
            worker.finish_step(step, StepOutcome::Yield),
            StepPublication::Stopped
        );
        assert_eq!(worker.phase(), WorkerPhase::Stopped);
        assert!(!worker.resume(step.yield_token));
        worker.wait_stopped();

        let resumed = Worker::new(0);
        resumed.submit_job(2);
        let WorkerStep::Run(first) = resumed.claim_step() else {
            panic!("expected first step");
        };
        resumed.finish_step(first, StepOutcome::Yield);
        assert!(resumed.resume(first.yield_token));
        assert_eq!(resumed.phase(), WorkerPhase::Resumed);
        resumed.stop();
        assert_eq!(resumed.phase(), WorkerPhase::Stopped);
        assert_eq!(resumed.claim_step(), WorkerStep::Exit);
    }

    #[test]
    fn failed_outcome_terminates_lane() {
        let worker = Worker::new(0);
        worker.submit_job(4);
        let WorkerStep::Run(step) = worker.claim_step() else {
            panic!("expected step");
        };
        assert_eq!(
            worker.finish_step(step, StepOutcome::Failed),
            StepPublication::Failed
        );
        assert_eq!(worker.phase(), WorkerPhase::Failed);
        assert_eq!(worker.claim_step(), WorkerStep::Exit);
        assert!(!worker.submit_job(5));
        worker.stop();
        assert_eq!(worker.phase(), WorkerPhase::Failed);
        assert_eq!(worker.wait_job(), WorkerPhase::Failed);
        worker.wait_stopped();
    }

    #[test]
    fn parked_worker_wakes_for_resume_and_stop() {
        let worker = std::sync::Arc::new(Worker::new(10));
        let token = std::sync::Arc::new(Mutex::new(None));
        let driver = worker.clone();
        let driver_token = token.clone();
        let thread = std::thread::spawn(move || loop {
            match driver.claim_step() {
                WorkerStep::Park => driver.wait_for_step(),
                WorkerStep::Exit => break,
                WorkerStep::Run(step) => {
                    if step.resume.is_none() {
                        *driver_token.lock().unwrap() = Some(step.yield_token);
                        driver.finish_step(step, StepOutcome::Yield);
                    } else {
                        driver.finish_step(step, StepOutcome::Complete);
                    }
                }
            }
        });
        assert!(worker.submit_job(0));
        assert!(worker.wait_yielded());
        let yielded = token.lock().unwrap().expect("yield token");
        assert!(worker.resume(yielded));
        worker.wait_job();
        assert_eq!(worker.phase(), WorkerPhase::Done);
        worker.stop();
        thread.join().unwrap();
        assert_eq!(worker.phase(), WorkerPhase::Stopped);
    }

    #[test]
    fn wait_for_step_publishes_parked_only_while_sleeping() {
        use std::sync::mpsc;
        use std::time::Duration;

        struct WaiterGuard {
            worker: std::sync::Arc<Worker>,
            handle: Option<std::thread::JoinHandle<()>>,
        }

        impl WaiterGuard {
            fn join(mut self) {
                if let Some(handle) = self.handle.take() {
                    handle.join().unwrap();
                }
            }
        }

        impl Drop for WaiterGuard {
            fn drop(&mut self) {
                if let Some(handle) = self.handle.take() {
                    self.worker.stop();
                    let _ = handle.join();
                }
            }
        }

        let worker = std::sync::Arc::new(Worker::new(0));
        let waiter = std::sync::Arc::clone(&worker);
        let (sender, receiver) = mpsc::channel();
        let waiter_guard = WaiterGuard {
            worker: std::sync::Arc::clone(&worker),
            handle: Some(std::thread::spawn(move || {
                waiter.wait_for_step();
                let _ = sender.send(());
            })),
        };
        let deadline = Instant::now() + Duration::from_secs(2);
        loop {
            let (phase, parked) = worker.observe_phase_and_parked();
            if parked {
                assert_eq!(phase, WorkerPhase::Idle);
                break;
            }
            assert!(Instant::now() < deadline, "worker never parked");
            std::thread::yield_now();
        }
        assert!(worker.submit_job(9));
        receiver
            .recv_timeout(Duration::from_secs(2))
            .expect("wait_for_step did not wake");
        waiter_guard.join();
        let (phase, parked) = worker.observe_phase_and_parked();
        assert_eq!(phase, WorkerPhase::Pending);
        assert!(!parked);
    }
}
