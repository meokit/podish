//! Resident vCPU worker. The owner submits at most one job and waits before
//! submitting the next; the loop is entered once on its dedicated thread.
use crate::futex::Table;
use std::sync::atomic::{AtomicU8, Ordering};
use std::sync::{Condvar, Mutex};
use std::time::{Duration, Instant};

const IDLE: u8 = 0;
const PENDING: u8 = 1;
const RUNNING: u8 = 2;
const DONE: u8 = 3;
const STOPPING: u8 = 4;
const STOPPED: u8 = 5;

pub struct Worker {
    state: AtomicU8,
    lock: Mutex<()>,
    changed: Condvar,
    spin: Duration,
}

impl Worker {
    fn new(spin_us: u32) -> Self {
        Self {
            state: AtomicU8::new(IDLE),
            lock: Mutex::new(()),
            changed: Condvar::new(),
            spin: Duration::from_micros(spin_us as u64),
        }
    }

    // Writers hold the mutex while changing the predicate and notifying, so
    // the transition between polling and sleeping cannot lose a notification.
    fn await_state(&self, ready: impl Fn(u8) -> bool) {
        if ready(self.state.load(Ordering::Acquire)) {
            return;
        }
        if !self.spin.is_zero() {
            let until = Instant::now() + self.spin;
            while Instant::now() < until {
                if ready(self.state.load(Ordering::Acquire)) {
                    return;
                }
                std::hint::spin_loop();
            }
        }
        let mut guard = self.lock.lock().unwrap();
        while !ready(self.state.load(Ordering::Acquire)) {
            guard = self.changed.wait(guard).unwrap();
        }
    }
}

#[no_mangle]
pub extern "C" fn fk_worker_new(spin_us: u32) -> *mut Worker {
    Box::into_raw(Box::new(Worker::new(spin_us)))
}

/// # Safety
/// The pointer must come from `fk_worker_new`; all calls and the loop must
/// have finished before it is freed.
#[no_mangle]
pub unsafe extern "C" fn fk_worker_free(worker: *mut Worker) {
    unsafe {
        drop(Box::from_raw(worker));
    }
}

/// # Safety
/// The callback and context must remain valid until this loop returns. The
/// caller must enter the loop only once, on its dedicated thread.
#[no_mangle]
pub unsafe extern "C" fn fk_worker_loop(
    worker: &Worker,
    callback: unsafe extern "C" fn(usize),
    context: usize,
) {
    loop {
        worker.await_state(|s| s == PENDING || s == STOPPED);
        {
            let _guard = worker.lock.lock().unwrap();
            if worker.state.load(Ordering::Acquire) == STOPPED {
                return;
            }
            worker.state.store(RUNNING, Ordering::Release);
        }
        unsafe {
            callback(context);
        }
        let _guard = worker.lock.lock().unwrap();
        let state = worker.state.load(Ordering::Acquire);
        worker.state.store(
            if state == STOPPING { STOPPED } else { DONE },
            Ordering::Release,
        );
        worker.changed.notify_all();
    }
}

/// Submit one job. The owner must have waited for the preceding job.
#[no_mangle]
pub extern "C" fn fk_worker_start(worker: &Worker) {
    let _guard = worker.lock.lock().unwrap();
    if matches!(worker.state.load(Ordering::Acquire), IDLE | DONE) {
        worker.state.store(PENDING, Ordering::Release);
        worker.changed.notify_all();
    }
}

/// Wait for the submitted job, including a job already running at stop time.
#[no_mangle]
pub extern "C" fn fk_worker_wait(worker: &Worker) {
    worker.await_state(|s| matches!(s, IDLE | DONE | STOPPED));
}

/// Stop cancels an unclaimed job; an executing callback finishes first.
#[no_mangle]
pub extern "C" fn fk_worker_stop(worker: &Worker) {
    let _guard = worker.lock.lock().unwrap();
    let state = worker.state.load(Ordering::Acquire);
    worker.state.store(
        if matches!(state, RUNNING | STOPPING) {
            STOPPING
        } else {
            STOPPED
        },
        Ordering::Release,
    );
    worker.changed.notify_all();
}

/// # Safety
/// The callback and context must be valid for the duration of this call.
#[no_mangle]
pub unsafe extern "C" fn fk_worker_dispatch(
    table: &Table,
    cpu: u32,
    limit: u32,
    callback: unsafe extern "C" fn(usize, i32) -> i32,
    context: usize,
) -> u32 {
    let mut count = 0;
    while count < limit {
        let slot = crate::lanes::fk_lanes_take(table, cpu);
        if slot < 0 {
            break;
        }
        count += 1;
        if unsafe { callback(context, slot) } == 0 {
            break;
        }
    }
    count
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicUsize, Ordering};
    use std::sync::Barrier;

    unsafe extern "C" fn increment(context: usize) {
        let count = unsafe { &*(context as *const AtomicUsize) };
        count.fetch_add(1, Ordering::Relaxed);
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
                assert_eq!(count.load(Ordering::Relaxed), 1);
                for _ in 0..2000 {
                    fk_worker_start(&a);
                    fk_worker_wait(&a);
                }
                assert_eq!(count.load(Ordering::Relaxed), 2001);
                fk_worker_stop(&a);
            });
            fk_worker_start(&b);
            fk_worker_stop(&b);
            unsafe { fk_worker_loop(&b, increment, &count as *const AtomicUsize as usize) };
            fk_worker_wait(&b);
            assert_eq!(count.load(Ordering::Relaxed), 2001);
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
        let context = &block as *const Block as usize;
        std::thread::scope(|scope| {
            scope.spawn(|| unsafe { fk_worker_loop(&worker, block_callback, context) });
            fk_worker_start(&worker);
            block.entered.wait();
            fk_worker_stop(&worker);
            assert_eq!(worker.state.load(Ordering::Acquire), STOPPING);
            block.release.wait();
            fk_worker_wait(&worker);
            assert_eq!(block.finished.load(Ordering::Acquire), 1);
        });
    }

    #[repr(C)]
    struct TestRoute {
        ticket: u64,
        allowed: u64,
        preferred: i32,
        rank: i32,
    }
    unsafe extern "C" fn collect(context: usize, slot: i32) -> i32 {
        let slots = unsafe { &mut *(context as *mut Vec<i32>) };
        slots.push(slot);
        (slots.len() < 2) as i32
    }

    #[test]
    fn dispatch_respects_budget_stop_and_stealing() {
        let table = Table::default();
        let routes: Vec<_> = (1..=3)
            .map(|ticket| TestRoute {
                ticket,
                allowed: 3,
                preferred: 0,
                rank: 0,
            })
            .collect();
        assert_eq!(
            unsafe {
                crate::lanes::fk_lanes_begin(&table, routes.as_ptr().cast(), routes.len(), 2)
            },
            1
        );
        let lanes = table.lanes.get().unwrap();
        for ticket in 1..=3 {
            lanes.publish(ticket);
        }
        let mut slots = Vec::new();
        let context = &mut slots as *mut Vec<i32> as usize;
        assert_eq!(
            unsafe { fk_worker_dispatch(&table, 1, 0, collect, context) },
            0
        );
        assert_eq!(
            unsafe { fk_worker_dispatch(&table, 1, 1, collect, context) },
            1
        );
        assert_eq!(
            unsafe { fk_worker_dispatch(&table, 1, 10, collect, context) },
            1
        );
        assert_eq!(slots, [0, 1]);
        slots.clear();
        let context = &mut slots as *mut Vec<i32> as usize;
        assert_eq!(
            unsafe { fk_worker_dispatch(&table, 0, 10, collect, context) },
            1
        );
        assert_eq!(slots, [2]);
        crate::lanes::fk_lanes_end(&table);
    }
}
