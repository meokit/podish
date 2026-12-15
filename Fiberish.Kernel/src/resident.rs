//! Resident vCPU worker and shared pool state machine.
//!
//! The resumable worker loop is shared with Browser. Native adds local futex
//! dispatch and named Rust threads; the legacy C ABI stays available until the
//! execution boundary and pool cutover replace managed callbacks.
#[cfg(target_arch = "wasm32")]
mod browser;
#[cfg(not(target_arch = "wasm32"))]
mod dispatch;
mod pool;
#[cfg(not(target_arch = "wasm32"))]
mod threads;
mod worker;

#[cfg(not(target_arch = "wasm32"))]
pub use dispatch::fk_worker_dispatch;
pub use pool::{Pool, PoolError, PoolFinish, PoolState, PoolToken, ResumeRejection};
#[cfg(not(target_arch = "wasm32"))]
pub use threads::{InlineOutcome, NativePool, ShutdownError, StartError, StepHandler};
pub use worker::{
    ResumeToken, StepContext, StepOutcome, StepPublication, Worker, WorkerPhase, WorkerStep,
};

/// # Safety
/// The pointer must come from `fk_worker_new`; all calls and the loop must
/// have finished before it is freed.
#[no_mangle]
pub extern "C" fn fk_worker_new(spin_us: u32) -> *mut Worker {
    Box::into_raw(Box::new(Worker::new(spin_us)))
}

/// # Safety
/// The pointer must come from `fk_worker_new`; all calls and the loop must
/// have finished before it is freed.
#[no_mangle]
pub unsafe extern "C" fn fk_worker_free(worker: *mut Worker) {
    if !worker.is_null() {
        unsafe {
            drop(Box::from_raw(worker));
        }
    }
}

/// # Safety
/// The callback and context must remain valid until this loop returns. The
/// caller must enter the loop only once, on its dedicated thread. The callback
/// runs synchronously and completes the claimed step; it must not retain a
/// reference to worker state after returning.
#[no_mangle]
pub unsafe extern "C" fn fk_worker_loop(
    worker: &Worker,
    callback: unsafe extern "C" fn(usize),
    context: usize,
) {
    loop {
        match worker.claim_step() {
            WorkerStep::Park => worker.wait_for_step(),
            WorkerStep::Exit => return,
            WorkerStep::Run(step) => {
                unsafe {
                    callback(context);
                }
                worker.finish_step(step, StepOutcome::Complete);
            }
        }
    }
}

/// Submit one job. The owner must have waited for the preceding job.
#[no_mangle]
pub extern "C" fn fk_worker_start(worker: &Worker) {
    let _ = worker.submit_job(0);
}

/// Wait for the submitted job, including a job already running at stop time.
#[no_mangle]
pub extern "C" fn fk_worker_wait(worker: &Worker) {
    let _ = worker.wait_job();
}

/// Stop cancels an unclaimed or yielded job; an executing callback finishes
/// first.
#[no_mangle]
pub extern "C" fn fk_worker_stop(worker: &Worker) {
    worker.stop();
}

#[cfg(all(test, not(target_arch = "wasm32")))]
mod tests {
    use super::*;
    use std::sync::atomic::AtomicUsize;
    use std::sync::Barrier;

    unsafe extern "C" fn increment(context: usize) {
        let count = unsafe { &*(context as *const AtomicUsize) };
        count.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
    }

    #[test]
    fn prestart_reuse_and_instance_isolation() {
        for spin in [0, 10] {
            let a = Worker::new(spin);
            let b = Worker::new(spin);
            let count = AtomicUsize::new(0);
            fk_worker_start(&a);
            let context = &count as *const AtomicUsize as usize;
            std::thread::scope(|scope| {
                scope.spawn(|| unsafe { fk_worker_loop(&a, increment, context) });
                fk_worker_wait(&a);
                assert_eq!(count.load(std::sync::atomic::Ordering::Relaxed), 1);
                for _ in 0..2000 {
                    fk_worker_start(&a);
                    fk_worker_wait(&a);
                }
                assert_eq!(count.load(std::sync::atomic::Ordering::Relaxed), 2001);
                fk_worker_stop(&a);
            });
            fk_worker_start(&b);
            fk_worker_stop(&b);
            unsafe { fk_worker_loop(&b, increment, &count as *const AtomicUsize as usize) };
            fk_worker_wait(&b);
            assert_eq!(count.load(std::sync::atomic::Ordering::Relaxed), 2001);
        }
    }

    struct Block {
        entered: Barrier,
        release: Barrier,
        finished: AtomicUsize,
    }
    unsafe extern "C" fn block_callback(context: usize) {
        let block = unsafe { &*(context as *const Block) };
        block.entered.wait();
        block.release.wait();
        block
            .finished
            .store(1, std::sync::atomic::Ordering::Release);
    }

    #[test]
    fn stop_during_callback_waits_for_completion() {
        let worker = Worker::new(0);
        let block = Block {
            entered: Barrier::new(2),
            release: Barrier::new(2),
            finished: AtomicUsize::new(0),
        };
        let context = &block as *const Block as usize;
        std::thread::scope(|scope| {
            scope.spawn(|| unsafe { fk_worker_loop(&worker, block_callback, context) });
            fk_worker_start(&worker);
            block.entered.wait();
            fk_worker_stop(&worker);
            assert_eq!(worker.phase(), WorkerPhase::Stopping);
            block.release.wait();
            fk_worker_wait(&worker);
            assert_eq!(block.finished.load(std::sync::atomic::Ordering::Acquire), 1);
        });
    }
}
