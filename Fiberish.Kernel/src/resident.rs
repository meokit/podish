//! Resident vCPU worker and shared pool state machine.
//!
//! The resumable worker loop is shared with Browser. Native adds local
//! dispatch and named Rust threads; Native CPU pool dispatch lives in `cpu`.

#[cfg(all(test, not(target_arch = "wasm32")))]
mod boundaries;
#[cfg(target_arch = "wasm32")]
mod browser;
pub(crate) mod cpu;
mod doorbell;
pub(crate) mod execution;
mod pool;
pub mod stop_trace;
#[cfg(not(target_arch = "wasm32"))]
mod threads;
mod worker;

pub use crate::exit::controlled::{DispatchBinder, DispatchGroup, DispatchSession, DispatchTask};
pub use crate::exit::dispatch::idle::IdleWait;
pub use crate::exit::dispatch::mm_pause::MemoryPause;
pub use crate::exit::dispatch::priority::PriorityDonation;
pub use crate::exit::dispatch::service::deadline::{DeadlineResult, DeadlineTicket, DeadlineWait};
pub use crate::exit::dispatch::service::pi::{DispatchPiFutex, PiLock, PiWaitTicket};
pub use crate::exit::dispatch::service::private_futex::{FutexWait, FutexWaitTicket};
pub use crate::exit::dispatch::service::{PageReadTicket, ServiceTicket};
pub use crate::exit::dispatch::Disposition;
pub use crate::scheduler::ReadySpec;
pub use doorbell::{
    DoorbellError, LaneDoorbell, LaneEpoch, LaneToken, NotifyOutcome, RecheckBusy, WaitOutcome,
};
pub use execution::{InterruptReason, InterruptReceipt, InterruptSet, RunTicket};
pub use pool::{
    CompletionPhase, Pool, PoolError, PoolFinish, PoolObservation, PoolState, PoolToken,
    ResumeRejection, TrackedCompletion, TrackedTicket,
};
#[cfg(not(target_arch = "wasm32"))]
pub use threads::{InlineOutcome, NativePool, ShutdownError, StartError, StepHandler};
pub use worker::{
    ResumeToken, StepContext, StepOutcome, StepPublication, Worker, WorkerPhase, WorkerStep,
};

#[cfg(all(test, not(target_arch = "wasm32")))]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicUsize, Ordering};
    use std::sync::Barrier;

    fn drive_worker(worker: &Worker, count: &AtomicUsize) {
        loop {
            match worker.claim_step() {
                WorkerStep::Park => worker.wait_for_step(),
                WorkerStep::Exit => return,
                WorkerStep::Run(step) => {
                    count.fetch_add(1, Ordering::Relaxed);
                    worker.finish_step(step, StepOutcome::Complete);
                }
            }
        }
    }

    #[test]
    fn prestart_reuse_and_instance_isolation() {
        for spin in [0, 10] {
            let a = Worker::new(spin);
            let b = Worker::new(spin);
            let count = AtomicUsize::new(0);
            std::thread::scope(|scope| {
                scope.spawn(|| drive_worker(&a, &count));
                assert!(a.submit_job(0));
                assert_eq!(a.wait_job(), WorkerPhase::Done);
                assert_eq!(count.load(Ordering::Relaxed), 1);
                for _ in 0..2000 {
                    assert!(a.submit_job(0));
                    assert_eq!(a.wait_job(), WorkerPhase::Done);
                }
                assert_eq!(count.load(Ordering::Relaxed), 2001);
                a.stop();
            });
            assert!(b.submit_job(0));
            b.stop();
            drive_worker(&b, &count);
            let _ = b.wait_job();
            assert_eq!(count.load(Ordering::Relaxed), 2001);
        }
    }

    struct Block {
        entered: Barrier,
        release: Barrier,
        finished: AtomicUsize,
    }

    fn block_callback(block: &Block) {
        block.entered.wait();
        block.release.wait();
        block.finished.store(1, Ordering::Release);
    }

    #[test]
    fn stop_during_callback_waits_for_completion() {
        let worker = Worker::new(0);
        let block = Block {
            entered: Barrier::new(2),
            release: Barrier::new(2),
            finished: AtomicUsize::new(0),
        };
        std::thread::scope(|scope| {
            scope.spawn(|| loop {
                match worker.claim_step() {
                    WorkerStep::Park => worker.wait_for_step(),
                    WorkerStep::Exit => break,
                    WorkerStep::Run(step) => {
                        block_callback(&block);
                        worker.finish_step(step, StepOutcome::Complete);
                    }
                }
            });
            assert!(worker.submit_job(0));
            block.entered.wait();
            worker.stop();
            assert_eq!(worker.phase(), WorkerPhase::Stopping);
            block.release.wait();
            let _ = worker.wait_job();
            assert_eq!(block.finished.load(Ordering::Acquire), 1);
        });
    }
}
