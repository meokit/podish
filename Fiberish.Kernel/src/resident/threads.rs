//! Native thread adapter for the shared resident worker pool.
//!
//! Each lane runs on a named Rust thread with an owned join handle. Partial
//! startup stops and joins every thread that was already started before
//! returning the spawn error. No managed callback is installed here; callers
//! supply a Rust step handler until the execution boundary cutover.
use super::pool::{Pool, PoolError, PoolFinish, PoolToken, ResumeRejection};
use super::worker::{ResumeToken, StepContext, StepOutcome, WorkerPhase, WorkerStep};
use std::fmt;
use std::io;
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::sync::Arc;
use std::thread::{self, JoinHandle};

pub type StepHandler = dyn Fn(u32, StepContext) -> StepOutcome + Send + Sync + 'static;

#[derive(Debug)]
pub struct StartError {
    lane: usize,
    source: io::Error,
}

impl StartError {
    pub fn lane(&self) -> usize {
        self.lane
    }

    pub fn source(&self) -> &io::Error {
        &self.source
    }
}

impl fmt::Display for StartError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(
            f,
            "could not start pool lane {}: {}",
            self.lane, self.source
        )
    }
}

impl std::error::Error for StartError {
    fn source(&self) -> Option<&(dyn std::error::Error + 'static)> {
        Some(&self.source)
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ShutdownError {
    Panicked(usize),
}

impl fmt::Display for ShutdownError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::Panicked(lane) => write!(f, "pool lane {lane} panicked"),
        }
    }
}

impl std::error::Error for ShutdownError {}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum InlineOutcome {
    Park,
    Completed,
    Stopped,
    Failed,
    Yielded(PoolToken),
}

pub struct NativePool {
    pool: Arc<Pool>,
    threads: Vec<(usize, JoinHandle<()>)>,
    handler: Arc<StepHandler>,
    first_thread_lane: usize,
}

fn run_lane(pool: Arc<Pool>, lane: usize, handler: Arc<StepHandler>) {
    loop {
        match pool.claim_step(lane) {
            Ok(WorkerStep::Park) => {
                if pool.wait_for_step(lane).is_err() {
                    break;
                }
            }
            Ok(WorkerStep::Exit) => break,
            Ok(WorkerStep::Run(step)) => {
                let outcome = catch_unwind(AssertUnwindSafe(|| handler(lane as u32, step)))
                    .unwrap_or(StepOutcome::Failed);
                let _ = pool.finish_step(lane, step, outcome);
                if outcome == StepOutcome::Failed {
                    break;
                }
            }
            Err(_) => break,
        }
    }
}

fn spawn_native(
    _lane: usize,
    name: String,
    task: Box<dyn FnOnce() + Send>,
) -> io::Result<JoinHandle<()>> {
    thread::Builder::new().name(name).spawn(task)
}

fn rollback(pool: &Pool, threads: Vec<(usize, JoinHandle<()>)>) {
    pool.stop();
    for (_, handle) in threads {
        let _ = handle.join();
    }
    pool.wait_stopped();
}

fn start_inner(
    first_thread_lane: usize,
    lanes: usize,
    spin_us: u32,
    name: &str,
    handler: Arc<StepHandler>,
    mut spawn: impl FnMut(usize, String, Box<dyn FnOnce() + Send>) -> io::Result<JoinHandle<()>>,
) -> Result<NativePool, StartError> {
    if first_thread_lane > 1 || first_thread_lane > lanes || (first_thread_lane == 1 && lanes != 1)
    {
        return Err(StartError {
            lane: first_thread_lane,
            source: io::Error::new(
                io::ErrorKind::InvalidInput,
                "inline lane zero requires exactly one lane",
            ),
        });
    }
    let pool = Arc::new(Pool::new(lanes, spin_us).map_err(|error| StartError {
        lane: 0,
        source: io::Error::new(io::ErrorKind::InvalidInput, error.to_string()),
    })?);
    let mut threads = Vec::with_capacity(lanes.saturating_sub(first_thread_lane));
    for lane in first_thread_lane..lanes {
        let thread_name = format!("{name} {lane}");
        let pool_thread = Arc::clone(&pool);
        let handler_thread = Arc::clone(&handler);
        let task: Box<dyn FnOnce() + Send> =
            Box::new(move || run_lane(pool_thread, lane, handler_thread));
        match spawn(lane, thread_name, task) {
            Ok(handle) => threads.push((lane, handle)),
            Err(source) => {
                rollback(&pool, threads);
                return Err(StartError { lane, source });
            }
        }
    }
    if !pool.activate() {
        rollback(&pool, threads);
        return Err(StartError {
            lane: lanes,
            source: io::Error::other("pool could not activate"),
        });
    }
    Ok(NativePool {
        pool,
        threads,
        handler,
        first_thread_lane,
    })
}

impl NativePool {
    /// Start `lanes` named threads (`"{name} {lane}"`) running the shared
    /// worker loop. Any failure stops and joins all threads already started.
    pub fn start(
        lanes: usize,
        spin_us: u32,
        name: &str,
        handler: Arc<StepHandler>,
    ) -> Result<Self, StartError> {
        start_inner(0, lanes, spin_us, name, handler, spawn_native)
    }

    /// Start a single-vCPU pool with lane zero inline for the owner to drive
    /// through `run_inline` using the same step handler. No thread is started.
    /// Passing `first_thread_lane` other than 1 with one lane, or 1 with more
    /// than one lane, is rejected. Any failure releases the pool state.
    pub fn start_with_first_thread_lane(
        first_thread_lane: usize,
        lanes: usize,
        spin_us: u32,
        name: &str,
        handler: Arc<StepHandler>,
    ) -> Result<Self, StartError> {
        start_inner(
            first_thread_lane,
            lanes,
            spin_us,
            name,
            handler,
            spawn_native,
        )
    }

    /// Execute one step of the inline lane zero with the pool's step handler.
    /// Returns `Park` when no step is runnable, `Yielded` when the step parked
    /// for an external resume, or the terminal outcome.
    pub fn run_inline(&self) -> Result<InlineOutcome, PoolError> {
        if self.first_thread_lane == 0 {
            return Err(PoolError::LaneHosted(0));
        }
        match self.pool.claim_step(0)? {
            WorkerStep::Park => Ok(InlineOutcome::Park),
            WorkerStep::Exit => {
                if self.pool.lane_phase(0)? == WorkerPhase::Failed {
                    Ok(InlineOutcome::Failed)
                } else {
                    Ok(InlineOutcome::Stopped)
                }
            }
            WorkerStep::Run(step) => {
                let outcome = catch_unwind(AssertUnwindSafe(|| (self.handler)(0, step)))
                    .unwrap_or(StepOutcome::Failed);
                Ok(match self.pool.finish_step(0, step, outcome)? {
                    PoolFinish::Completed => InlineOutcome::Completed,
                    PoolFinish::Stopped => InlineOutcome::Stopped,
                    PoolFinish::Failed => InlineOutcome::Failed,
                    PoolFinish::Yielded(token) => InlineOutcome::Yielded(token),
                })
            }
        }
    }

    pub fn pool(&self) -> &Arc<Pool> {
        &self.pool
    }

    pub fn submit(&self, lane: usize, payload: usize) -> bool {
        self.pool.submit(lane, payload)
    }

    pub fn wait_job(&self, lane: usize) -> Result<WorkerPhase, PoolError> {
        self.pool.wait_job(lane)
    }

    pub fn wait_yielded(&self, lane: usize) -> Result<bool, PoolError> {
        self.pool.wait_yielded(lane)
    }

    pub fn resume(&self, token: PoolToken) -> Result<(), ResumeRejection> {
        self.pool.resume(token)
    }

    pub fn resume_lane(&self, lane: u32, token: ResumeToken) -> Result<(), ResumeRejection> {
        self.pool.resume_lane(lane, token)
    }

    /// Close admission and stop every lane without joining yet.
    pub fn request_stop(&self) {
        self.pool.stop();
    }

    fn stop_and_join(&mut self) -> Result<(), ShutdownError> {
        self.pool.stop();
        let mut panicked = None;
        for (lane, handle) in std::mem::take(&mut self.threads) {
            if handle.join().is_err() && panicked.is_none() {
                panicked = Some(lane);
            }
        }
        if panicked.is_none() {
            self.pool.wait_stopped();
        } else {
            self.pool.mark_stopped();
        }
        match panicked {
            Some(lane) => Err(ShutdownError::Panicked(lane)),
            None => Ok(()),
        }
    }

    /// Stop, join every started thread and seal the pool as stopped.
    pub fn shutdown(mut self) -> Result<(), ShutdownError> {
        self.stop_and_join()
    }
}

impl Drop for NativePool {
    fn drop(&mut self) {
        let _ = self.stop_and_join();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::resident::pool::PoolState;
    use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
    use std::sync::{Barrier, Mutex};

    #[test]
    fn named_threads_publish_completion_and_join() {
        let seen = Arc::new(Mutex::new(Vec::new()));
        let handler_seen = Arc::clone(&seen);
        let handler: Arc<StepHandler> = Arc::new(move |lane, step| {
            let name = thread::current().name().unwrap_or("").to_owned();
            handler_seen
                .lock()
                .unwrap()
                .push((lane, name, step.payload, step.generation));
            StepOutcome::Complete
        });
        let pool = NativePool::start(2, 10, "Podish vCPU", handler).unwrap();
        assert_eq!(pool.pool().state(), PoolState::Running);
        assert!(pool.submit(0, 41));
        assert!(pool.submit(1, 42));
        pool.wait_job(0).unwrap();
        pool.wait_job(1).unwrap();
        let mut seen = seen.lock().unwrap().clone();
        seen.sort_unstable_by_key(|item| item.0);
        assert_eq!(seen[0].0, 0);
        assert_eq!(seen[0].1, "Podish vCPU 0");
        assert_eq!(seen[0].2, 41);
        assert_eq!(seen[0].3, 1);
        assert_eq!(seen[1].0, 1);
        assert_eq!(seen[1].1, "Podish vCPU 1");
        assert_eq!(seen[1].2, 42);
        assert_eq!(seen[1].3, 1);
        let shared = Arc::clone(pool.pool());
        pool.shutdown().unwrap();
        assert_eq!(shared.state(), PoolState::Stopped);
    }

    #[test]
    fn yielded_native_lane_resumes_with_owned_token() {
        let token = Arc::new(Mutex::new(None));
        let resumed = Arc::new(AtomicBool::new(false));
        let handler_token = Arc::clone(&token);
        let handler_resumed = Arc::clone(&resumed);
        let handler: Arc<StepHandler> = Arc::new(move |_, step| {
            let expected = *handler_token.lock().unwrap();
            if let Some(resume) = step.resume {
                let valid = expected == Some(resume) && step.payload == 7;
                handler_resumed.store(valid, Ordering::Release);
                StepOutcome::Complete
            } else {
                assert!(expected.is_none());
                *handler_token.lock().unwrap() = Some(step.yield_token);
                StepOutcome::Yield
            }
        });
        let pool = NativePool::start(1, 0, "yield vCPU", handler).unwrap();
        assert!(pool.submit(0, 7));
        assert!(pool.wait_yielded(0).unwrap());
        let token = token.lock().unwrap().expect("yield token");
        assert_eq!(pool.resume_lane(0, token), Ok(()));
        pool.wait_job(0).unwrap();
        assert!(resumed.load(Ordering::Acquire));
        pool.shutdown().unwrap();
    }

    struct ActiveGuard(Arc<AtomicUsize>);
    impl Drop for ActiveGuard {
        fn drop(&mut self) {
            self.0.fetch_sub(1, Ordering::AcqRel);
        }
    }

    #[test]
    fn lane_zero_spawn_failure_returns_no_threads() {
        let active = Arc::new(AtomicUsize::new(0));
        let started = Arc::new(AtomicUsize::new(0));
        let handler: Arc<StepHandler> = Arc::new(|_, _| StepOutcome::Complete);
        let active_count = Arc::clone(&active);
        let started_count = Arc::clone(&started);
        let result = start_inner(
            0,
            2,
            0,
            "rollback zero vCPU",
            handler,
            move |lane, name, task| {
                if lane == 0 {
                    return Err(io::Error::other("injected lane zero failure"));
                }
                let active_count = Arc::clone(&active_count);
                let started_count = Arc::clone(&started_count);
                thread::Builder::new().name(name).spawn(move || {
                    started_count.fetch_add(1, Ordering::AcqRel);
                    active_count.fetch_add(1, Ordering::AcqRel);
                    let _guard = ActiveGuard(Arc::clone(&active_count));
                    task()
                })
            },
        );
        let error = result.err().expect("lane zero startup must fail");
        assert_eq!(error.lane(), 0);
        assert_eq!(started.load(Ordering::Acquire), 0);
        assert_eq!(active.load(Ordering::Acquire), 0);
    }

    #[test]
    fn partial_startup_rolls_back_started_threads() {
        let active = Arc::new(AtomicUsize::new(0));
        let started = Arc::new(AtomicUsize::new(0));
        let handler: Arc<StepHandler> = Arc::new(|_, _| StepOutcome::Complete);
        let active_count = Arc::clone(&active);
        let started_count = Arc::clone(&started);
        let result = start_inner(
            0,
            4,
            0,
            "rollback vCPU",
            handler,
            move |lane, name, task| {
                if lane == 2 {
                    return Err(io::Error::other("injected spawn failure"));
                }
                let active_count = Arc::clone(&active_count);
                let started_count = Arc::clone(&started_count);
                thread::Builder::new().name(name).spawn(move || {
                    started_count.fetch_add(1, Ordering::AcqRel);
                    active_count.fetch_add(1, Ordering::AcqRel);
                    let _guard = ActiveGuard(Arc::clone(&active_count));
                    task()
                })
            },
        );
        let error = result.err().expect("startup must fail");
        assert_eq!(error.lane(), 2);
        assert_eq!(started.load(Ordering::Acquire), 2);
        assert_eq!(active.load(Ordering::Acquire), 0);
    }

    #[test]
    fn stop_during_running_callback_finishes_then_joins() {
        let entered = Arc::new(Barrier::new(2));
        let release = Arc::new(Barrier::new(2));
        let finished = Arc::new(AtomicBool::new(false));
        let handler_entered = Arc::clone(&entered);
        let handler_release = Arc::clone(&release);
        let handler_finished = Arc::clone(&finished);
        let handler: Arc<StepHandler> = Arc::new(move |_, _| {
            handler_entered.wait();
            handler_release.wait();
            handler_finished.store(true, Ordering::Release);
            StepOutcome::Complete
        });
        let pool = NativePool::start(1, 0, "stop vCPU", handler).unwrap();
        assert!(pool.submit(0, 1));
        entered.wait();
        pool.request_stop();
        assert_eq!(
            pool.pool().lane_phase(0).unwrap(),
            super::super::worker::WorkerPhase::Stopping
        );
        assert!(!pool.submit(0, 2));
        release.wait();
        let shared = Arc::clone(pool.pool());
        pool.shutdown().unwrap();
        assert!(finished.load(Ordering::Acquire));
        assert_eq!(shared.state(), PoolState::Stopped);
    }

    #[test]
    fn idle_pool_stops_and_joins_cleanly() {
        let handler: Arc<StepHandler> = Arc::new(|_, _| StepOutcome::Complete);
        let pool = NativePool::start(3, 0, "idle vCPU", handler).unwrap();
        let shared = Arc::clone(pool.pool());
        pool.request_stop();
        pool.shutdown().unwrap();
        assert_eq!(shared.state(), PoolState::Stopped);
    }

    #[test]
    fn repeated_pool_creation_registers_fresh_generations() {
        let completed = Arc::new(AtomicUsize::new(0));
        let mut generations = Vec::new();
        for round in 0..4 {
            let count = Arc::clone(&completed);
            let handler: Arc<StepHandler> = Arc::new(move |_, _| {
                count.fetch_add(1, Ordering::AcqRel);
                StepOutcome::Complete
            });
            let pool = NativePool::start(2, 0, "repeat vCPU", handler).unwrap();
            generations.push(pool.pool().generation());
            assert!(pool.submit(0, round));
            assert!(pool.submit(1, round));
            pool.wait_job(0).unwrap();
            pool.wait_job(1).unwrap();
            let shared = Arc::clone(pool.pool());
            pool.shutdown().unwrap();
            assert_eq!(shared.state(), PoolState::Stopped);
        }
        assert_eq!(completed.load(Ordering::Acquire), 8);
        for pair in generations.windows(2) {
            assert_ne!(pair[0], pair[1]);
        }
    }
    #[test]
    fn inline_lane_zero_runs_on_owner_for_single_vcpu() {
        let seen = Arc::new(Mutex::new(Vec::new()));
        let handler_seen = Arc::clone(&seen);
        let handler: Arc<StepHandler> = Arc::new(move |lane, step| {
            let name = thread::current().name().unwrap_or("").to_owned();
            handler_seen
                .lock()
                .unwrap()
                .push((lane, name, step.payload));
            StepOutcome::Complete
        });
        let pool =
            NativePool::start_with_first_thread_lane(1, 1, 0, "inline vCPU", handler).unwrap();
        assert!(pool.submit(0, 100));
        assert_eq!(pool.run_inline().unwrap(), InlineOutcome::Completed);
        assert_eq!(pool.pool().lane_phase(0).unwrap(), WorkerPhase::Done);
        assert_eq!(pool.run_inline().unwrap(), InlineOutcome::Park);
        let seen = seen.lock().unwrap().clone();
        assert_eq!(seen.len(), 1);
        assert_eq!(seen[0].0, 0);
        assert_eq!(seen[0].2, 100);
        assert_ne!(seen[0].1, "inline vCPU 0");
        let shared = Arc::clone(pool.pool());
        pool.shutdown().unwrap();
        assert_eq!(shared.state(), PoolState::Stopped);
    }

    #[test]
    fn hosted_lanes_use_distinct_named_threads_for_two_and_four_lanes() {
        for lanes in [2usize, 4] {
            let caller = thread::current().id();
            let seen = Arc::new(Mutex::new(Vec::new()));
            let handler_seen = Arc::clone(&seen);
            let handler: Arc<StepHandler> = Arc::new(move |lane, step| {
                let thread = thread::current();
                handler_seen.lock().unwrap().push((
                    lane,
                    thread.id(),
                    thread.name().unwrap_or("").to_owned(),
                    step.payload,
                ));
                StepOutcome::Complete
            });
            let pool = NativePool::start(lanes, 0, "hosted vCPU", handler).unwrap();
            for lane in 0..lanes {
                assert!(pool.submit(lane, 100 + lane));
            }
            for lane in 0..lanes {
                assert_eq!(pool.wait_job(lane).unwrap(), WorkerPhase::Done);
            }
            let seen = seen.lock().unwrap().clone();
            assert_eq!(seen.len(), lanes);
            for lane in 0..lanes {
                let item = seen
                    .iter()
                    .find(|item| item.0 == lane as u32)
                    .expect("lane completed");
                assert_eq!(item.3, 100 + lane);
                assert_eq!(item.2, format!("hosted vCPU {lane}"));
                assert_ne!(item.1, caller);
            }
            for first in 0..seen.len() {
                for second in first + 1..seen.len() {
                    assert_ne!(seen[first].1, seen[second].1);
                }
            }
            let shared = Arc::clone(pool.pool());
            pool.shutdown().unwrap();
            assert_eq!(shared.state(), PoolState::Stopped);
        }
    }

    #[test]
    fn mixed_inline_lane_zero_is_rejected_for_smp() {
        let spawned = Arc::new(AtomicBool::new(false));
        let handler: Arc<StepHandler> = Arc::new(|_, _| StepOutcome::Complete);
        let spawned_in_spawn = Arc::clone(&spawned);
        let result = start_inner(1, 2, 0, "mixed vCPU", handler, move |_lane, name, task| {
            spawned_in_spawn.store(true, Ordering::Release);
            thread::Builder::new().name(name).spawn(task)
        });
        let error = result.err().expect("mixed inline startup must fail");
        assert_eq!(error.lane(), 1);
        assert!(!spawned.load(Ordering::Acquire));
    }

    #[test]
    fn hosted_lane_zero_cannot_run_inline() {
        let handler: Arc<StepHandler> = Arc::new(|_, _| StepOutcome::Complete);
        let pool = NativePool::start(1, 0, "hosted vCPU", handler).unwrap();
        assert!(matches!(pool.run_inline(), Err(PoolError::LaneHosted(0))));
        pool.shutdown().unwrap();
    }

    #[test]
    fn failed_outcome_closes_pool_and_surfaces_to_owner() {
        let handler: Arc<StepHandler> = Arc::new(|lane, _| {
            if lane == 0 {
                StepOutcome::Failed
            } else {
                StepOutcome::Complete
            }
        });
        let pool = NativePool::start(2, 0, "failed vCPU", handler).unwrap();
        assert!(pool.submit(1, 2));
        assert!(pool.submit(0, 1));
        assert_eq!(pool.wait_job(0).unwrap(), WorkerPhase::Failed);
        assert_eq!(pool.pool().state(), PoolState::Failed);
        assert!(!pool.submit(0, 3));
        assert!(!pool.submit(1, 3));
        let shared = Arc::clone(pool.pool());
        pool.shutdown().unwrap();
        assert_eq!(shared.state(), PoolState::Stopped);
        assert_eq!(shared.lane_phase(0).unwrap(), WorkerPhase::Failed);
    }

    #[test]
    fn handler_panic_becomes_failed_lane_without_deadlock() {
        let handler: Arc<StepHandler> = Arc::new(|_, _| panic!("handler failure"));
        let pool = NativePool::start(1, 0, "panic vCPU", handler).unwrap();
        assert!(pool.submit(0, 1));
        assert_eq!(pool.wait_job(0).unwrap(), WorkerPhase::Failed);
        assert_eq!(pool.pool().state(), PoolState::Failed);
        assert!(!pool.submit(0, 2));
        let shared = Arc::clone(pool.pool());
        pool.shutdown().unwrap();
        assert_eq!(shared.state(), PoolState::Stopped);
        assert_eq!(shared.lane_phase(0).unwrap(), WorkerPhase::Failed);
    }

    #[test]
    fn inline_failure_and_panic_surface_to_owner() {
        let handler: Arc<StepHandler> = Arc::new(|_, _| StepOutcome::Failed);
        let pool =
            NativePool::start_with_first_thread_lane(1, 1, 0, "inline fail vCPU", handler).unwrap();
        assert!(pool.submit(0, 1));
        assert_eq!(pool.run_inline().unwrap(), InlineOutcome::Failed);
        assert_eq!(pool.pool().state(), PoolState::Failed);
        assert_eq!(pool.pool().lane_phase(0).unwrap(), WorkerPhase::Failed);
        assert!(!pool.submit(0, 2));
        let shared = Arc::clone(pool.pool());
        pool.shutdown().unwrap();
        assert_eq!(shared.state(), PoolState::Stopped);
        assert_eq!(shared.lane_phase(0).unwrap(), WorkerPhase::Failed);

        let panic_handler: Arc<StepHandler> = Arc::new(|_, _| panic!("inline failure"));
        let pool =
            NativePool::start_with_first_thread_lane(1, 1, 0, "inline panic vCPU", panic_handler)
                .unwrap();
        assert!(pool.submit(0, 1));
        assert_eq!(pool.run_inline().unwrap(), InlineOutcome::Failed);
        assert_eq!(pool.pool().lane_phase(0).unwrap(), WorkerPhase::Failed);
        let shared = Arc::clone(pool.pool());
        pool.shutdown().unwrap();
        assert_eq!(shared.state(), PoolState::Stopped);
    }

    #[test]
    fn failure_retires_idle_and_completed_hosted_lanes() {
        let handler: Arc<StepHandler> = Arc::new(|lane, _| {
            if lane == 0 {
                StepOutcome::Failed
            } else {
                StepOutcome::Complete
            }
        });
        let pool = NativePool::start(3, 0, "retire vCPU", handler).unwrap();
        assert!(pool.submit(1, 10));
        assert_eq!(pool.wait_job(1).unwrap(), WorkerPhase::Done);
        assert!(pool.submit(0, 11));
        assert_eq!(pool.wait_job(0).unwrap(), WorkerPhase::Failed);
        assert_eq!(pool.pool().state(), PoolState::Failed);
        assert_eq!(pool.pool().lane_phase(1).unwrap(), WorkerPhase::Done);
        assert_eq!(pool.pool().lane_phase(2).unwrap(), WorkerPhase::Stopped);
        assert_eq!(pool.wait_job(2).unwrap(), WorkerPhase::Stopped);
        assert!(!pool.submit(2, 12));
        let shared = Arc::clone(pool.pool());
        pool.shutdown().unwrap();
        assert_eq!(shared.state(), PoolState::Stopped);
        assert_eq!(shared.lane_phase(0).unwrap(), WorkerPhase::Failed);
    }
}
