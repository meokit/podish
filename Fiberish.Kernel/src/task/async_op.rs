//! Per-task state for one observed asynchronous syscall result.
//!
//! C# owns the ValueTask observer, exception object, roots, queue delivery and
//! finalization. Rust owns the nonblocking decision state: a unique operation
//! id that is never reused across tasks or recycled TIDs, the park/ready
//! handshake, exactly-once result publication/take and retirement cancellation.

use std::sync::atomic::{AtomicI64, Ordering};

// Keep operation ids process-wide so a delayed callback from an old task can
// never match a new task that reuses the same TID.
static NEXT_OPERATION_ID: AtomicI64 = AtomicI64::new(1);

pub(crate) const PHASE_NONE: i32 = 0;
pub(crate) const PHASE_PARKED: i32 = 1;
pub(crate) const PHASE_READY: i32 = 2;
pub(crate) const PHASE_CLAIMED: i32 = 3;
pub(crate) const PHASE_PUBLISHED: i32 = 4;

// Checked allocation stops permanently at i64::MAX instead of wrapping into
// old ids. A failed fetch_update leaves the counter unchanged, so every later
// park also fails closed.
fn allocate_operation_id(counter: &AtomicI64) -> Option<i64> {
    let mut current = counter.load(Ordering::Relaxed);
    loop {
        if current <= 0 {
            return None;
        }
        let next = current.checked_add(1)?;
        match counter.compare_exchange_weak(current, next, Ordering::Relaxed, Ordering::Relaxed) {
            Ok(_) => return Some(current),
            Err(actual) => current = actual,
        }
    }
}

fn next_operation_id() -> Option<i64> {
    allocate_operation_id(&NEXT_OPERATION_ID)
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Phase {
    Parked,
    Ready,
    Claimed,
    Published,
}

struct Operation {
    id: i64,
    phase: Phase,
    result: i64,
}

#[derive(Default)]
pub(crate) struct AsyncOperationState {
    current: Option<Operation>,
    retired: bool,
}

impl AsyncOperationState {
    // Register the one pending syscall operation for this task. Reject a
    // second live owner, every admission after task retirement and allocation
    // after global exhaustion.
    pub(crate) fn park(&mut self) -> i64 {
        if self.retired || self.current.is_some() {
            return 0;
        }
        let Some(id) = next_operation_id() else {
            return 0;
        };
        self.current = Some(Operation {
            id,
            phase: Phase::Parked,
            result: 0,
        });
        id
    }

    // A completion notification races park, cancellation and exit under the
    // same lock. Only the first accepted wake owns scheduling.
    pub(crate) fn wake(&mut self, id: i64) -> bool {
        match self.current.as_mut() {
            Some(operation) if operation.id == id && operation.phase == Phase::Parked => {
                operation.phase = Phase::Ready;
                true
            }
            _ => false,
        }
    }

    // Grant the single result consumer. The host then reads its ValueTask
    // outside this lock and publishes the scalar result for a single take.
    pub(crate) fn claim(&mut self, id: i64) -> bool {
        match self.current.as_mut() {
            Some(operation) if operation.id == id && operation.phase == Phase::Ready => {
                operation.phase = Phase::Claimed;
                true
            }
            _ => false,
        }
    }

    // Publish the exact scalar payload into the claimed operation. A retired
    // task discards the operation instead of retaining a result that could
    // later be published. Cancellation or any other phase mismatch fails.
    pub(crate) fn publish(&mut self, id: i64, result: i64) -> bool {
        let Some(operation) = self.current.as_mut() else {
            return false;
        };
        if operation.id != id || operation.phase != Phase::Claimed {
            return false;
        }
        if self.retired {
            self.current = None;
            return false;
        }
        operation.result = result;
        operation.phase = Phase::Published;
        true
    }

    // Take the published payload exactly once. Retirement or cancellation
    // discards it: out_result stays zero and no publication is reported.
    pub(crate) fn take(&mut self, id: i64, out_result: &mut i64) -> bool {
        *out_result = 0;
        let Some(operation) = self.current.as_ref() else {
            return false;
        };
        if operation.id != id || operation.phase != Phase::Published {
            return false;
        }
        let result = operation.result;
        let publish = !self.retired;
        self.current = None;
        if publish {
            *out_result = result;
            true
        } else {
            false
        }
    }

    // Cancel and discard an operation whose host wait was reset or handled
    // locally. Late callbacks for the id are stale and ignored.
    pub(crate) fn cancel(&mut self, id: i64) -> bool {
        match self.current.as_ref() {
            Some(operation) if operation.id == id => {
                self.current = None;
                true
            }
            _ => false,
        }
    }

    // Mark the task exiting. Active external observations remain claimable
    // for reclamation, but publish()/take() will refuse publication. New parks
    // fail.
    pub(crate) fn retire(&mut self) -> i64 {
        self.retired = true;
        self.current.as_ref().map_or(0, |operation| operation.id)
    }

    // Exact unretired Parked operation; a retired task still reports phase
    // Parked until cancellation or the first refused publish/take discards it.
    #[cfg(not(target_arch = "wasm32"))]
    pub(super) fn parked_for_claim(&self, id: i64) -> bool {
        !self.retired && self.phase(id) == PHASE_PARKED
    }

    // Record the validated operation as Claimed; late wakes no longer match.
    #[cfg(not(target_arch = "wasm32"))]
    pub(super) fn mark_claimed(&mut self, id: i64) {
        debug_assert!(self.parked_for_claim(id));
        self.current
            .as_mut()
            .expect("validated parked local futex operation")
            .phase = Phase::Claimed;
    }

    pub(crate) fn phase(&self, id: i64) -> i32 {
        match self.current.as_ref() {
            Some(operation) if operation.id == id => match operation.phase {
                Phase::Parked => PHASE_PARKED,
                Phase::Ready => PHASE_READY,
                Phase::Claimed => PHASE_CLAIMED,
                Phase::Published => PHASE_PUBLISHED,
            },
            _ => PHASE_NONE,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::super::{
        fk_task_async_cancel, fk_task_async_claim, fk_task_async_park, fk_task_async_phase,
        fk_task_async_publish, fk_task_async_retire, fk_task_async_take, fk_task_async_wake,
        fk_task_new, fk_wait_active, fk_wait_begin, fk_wait_complete, fk_wait_set, Process, Task,
    };
    use super::{
        allocate_operation_id, PHASE_CLAIMED, PHASE_NONE, PHASE_PARKED, PHASE_PUBLISHED,
        PHASE_READY,
    };
    use std::sync::{atomic::AtomicI64, Arc, Barrier};

    fn new_task(process: &Process, tid: i32) -> Arc<Task> {
        unsafe { Arc::from_raw(fk_task_new(process, tid)) }
    }

    fn take_result(task: &Task, id: i64) -> (i32, i64) {
        let mut result = i64::MIN;
        let taken = fk_task_async_take(task, id, &mut result);
        (taken, result)
    }

    #[test]
    fn completion_publish_and_take_deliver_exactly_once() {
        let process = Process::default();
        let task = new_task(&process, 31);
        let id = fk_task_async_park(&task);
        assert!(id > 0);
        assert_eq!(fk_task_async_phase(&task, id), PHASE_PARKED);
        assert_eq!(
            fk_task_async_park(&task),
            0,
            "second owner must be rejected"
        );

        // A completed ValueTask can wake before any scheduler delivery.
        assert_eq!(fk_task_async_wake(&task, id), 1);
        assert_eq!(fk_task_async_phase(&task, id), PHASE_READY);
        assert_eq!(
            fk_task_async_wake(&task, id),
            0,
            "duplicate wake must be ignored"
        );
        assert_eq!(fk_task_async_claim(&task, id), 1);
        assert_eq!(fk_task_async_phase(&task, id), PHASE_CLAIMED);
        assert_eq!(
            fk_task_async_claim(&task, id),
            0,
            "double claim must be ignored"
        );
        assert_eq!(fk_task_async_publish(&task, id, 42), 1);
        assert_eq!(fk_task_async_phase(&task, id), PHASE_PUBLISHED);
        assert_eq!(
            fk_task_async_publish(&task, id, 43),
            0,
            "double publish must be ignored"
        );
        assert_eq!(take_result(&task, id), (1, 42));
        assert_eq!(fk_task_async_phase(&task, id), PHASE_NONE);
        assert_eq!(
            take_result(&task, id),
            (0, 0),
            "double take must be ignored"
        );
        assert_eq!(
            fk_task_async_publish(&task, id, 42),
            0,
            "late publish must be ignored"
        );
        assert_eq!(
            fk_task_async_wake(&task, id),
            0,
            "late wake must be ignored"
        );
        assert_eq!(
            fk_task_async_claim(&task, id),
            0,
            "late claim must be ignored"
        );

        // A fresh operation after take gets a different id.
        let next = fk_task_async_park(&task);
        assert!(next > id);
        assert_eq!(fk_task_async_wake(&task, id), 0);
        assert_eq!(fk_task_async_claim(&task, id), 0);
        assert_eq!(fk_task_async_wake(&task, next), 1);
        assert_eq!(fk_task_async_claim(&task, next), 1);
        assert_eq!(fk_task_async_publish(&task, next, 7), 1);
        assert_eq!(take_result(&task, next), (1, 7));
    }

    #[test]
    fn wide_payload_round_trips_exactly_once() {
        let process = Process::default();
        let task = new_task(&process, 33);
        for payload in [
            0x1234_5678_9abc_def0_i64,
            -0x4000_0000_0000_0001_i64,
            i64::MIN,
            i64::MAX,
            -1,
        ] {
            let id = fk_task_async_park(&task);
            assert_eq!(fk_task_async_wake(&task, id), 1);
            assert_eq!(fk_task_async_claim(&task, id), 1);
            assert_eq!(fk_task_async_publish(&task, id, payload), 1);
            assert_eq!(take_result(&task, id), (1, payload));
            assert_eq!(take_result(&task, id), (0, 0));
        }
    }

    #[test]
    fn stale_ids_and_tid_reuse_cannot_cross_tasks() {
        let process = Process::default();
        let first = new_task(&process, 77);
        let old = fk_task_async_park(&first);
        let duplicate = fk_task_async_park(&first);
        assert_eq!(duplicate, 0);
        assert_eq!(fk_task_async_cancel(&first, old), 1);
        assert_eq!(fk_task_async_cancel(&first, old), 0);
        assert_eq!(fk_task_async_wake(&first, old), 0);
        assert_eq!(fk_task_async_claim(&first, old), 0);
        assert_eq!(fk_task_async_publish(&first, old, 1), 0);
        assert_eq!(take_result(&first, old), (0, 0));

        let retry = fk_task_async_park(&first);
        assert!(retry > old);
        // Retiring drops the task's right to publish, not the uniqueness of ids.
        assert_eq!(fk_task_async_retire(&first), retry);
        assert_eq!(
            fk_task_async_park(&first),
            0,
            "retired task cannot park again"
        );
        assert_eq!(fk_task_async_wake(&first, retry), 1);
        assert_eq!(fk_task_async_claim(&first, retry), 1);
        assert_eq!(
            fk_task_async_publish(&first, retry, 9),
            0,
            "retired task must discard published work"
        );
        assert_eq!(fk_task_async_phase(&first, retry), PHASE_NONE);
        assert_eq!(take_result(&first, retry), (0, 0));
        assert_eq!(
            fk_task_async_publish(&first, retry, 9),
            0,
            "cannot republish"
        );
        drop(first);

        // A new task reusing the TID has independent state but a fresh id.
        let second = new_task(&process, 77);
        assert_eq!(fk_task_async_cancel(&second, retry), 0);
        assert_eq!(fk_task_async_wake(&second, retry), 0);
        let fresh = fk_task_async_park(&second);
        assert!(fresh > retry);
        assert_eq!(fk_task_async_wake(&second, retry), 0);
        assert_eq!(fk_task_async_claim(&second, retry), 0);
        assert_eq!(fk_task_async_wake(&second, fresh), 1);
        assert_eq!(fk_task_async_claim(&second, fresh), 1);
        assert_eq!(fk_task_async_publish(&second, fresh, 3), 1);
        assert_eq!(take_result(&second, fresh), (1, 3));
    }

    #[test]
    fn cancellation_rejects_late_completion_and_discards_published_result() {
        let process = Process::default();
        let task = new_task(&process, 41);
        let id = fk_task_async_park(&task);
        assert_eq!(fk_task_async_wake(&task, id), 1);
        // The wait is reset locally or retired before the queued delivery runs.
        assert_eq!(fk_task_async_cancel(&task, id), 1);
        assert_eq!(fk_task_async_phase(&task, id), PHASE_NONE);
        assert_eq!(fk_task_async_claim(&task, id), 0);
        assert_eq!(fk_task_async_publish(&task, id, 0), 0);
        assert_eq!(take_result(&task, id), (0, 0));
        assert_eq!(fk_task_async_wake(&task, id), 0);

        // Cancellation between publish and take discards the stored payload
        // and leaves no operation that can later be taken or republished.
        let published = fk_task_async_park(&task);
        assert_eq!(fk_task_async_wake(&task, published), 1);
        assert_eq!(fk_task_async_claim(&task, published), 1);
        assert_eq!(fk_task_async_publish(&task, published, 0x55), 1);
        assert_eq!(fk_task_async_phase(&task, published), PHASE_PUBLISHED);
        assert_eq!(fk_task_async_cancel(&task, published), 1);
        assert_eq!(take_result(&task, published), (0, 0));
        assert_eq!(take_result(&task, published), (0, 0));
        assert_eq!(fk_task_async_publish(&task, published, 0x56), 0);
        assert_eq!(fk_task_async_phase(&task, published), PHASE_NONE);

        // Cancellation works while still parked, and a retry is valid.
        let parked = fk_task_async_park(&task);
        assert_eq!(fk_task_async_cancel(&task, parked), 1);
        assert_eq!(fk_task_async_wake(&task, parked), 0);
        let retry = fk_task_async_park(&task);
        assert!(retry > parked);
        assert_eq!(fk_task_async_wake(&task, retry), 1);
        assert_eq!(fk_task_async_claim(&task, retry), 1);
        assert_eq!(fk_task_async_publish(&task, retry, 0), 1);
        assert_eq!(take_result(&task, retry), (1, 0));
    }

    #[test]
    fn retirement_after_claim_or_publish_discards_once() {
        let process = Process::default();
        let task = new_task(&process, 43);
        let id = fk_task_async_park(&task);
        assert_eq!(fk_task_async_wake(&task, id), 1);
        assert_eq!(fk_task_async_claim(&task, id), 1);
        assert_eq!(fk_task_async_retire(&task), id);
        assert_eq!(fk_task_async_publish(&task, id, 5), 0);
        assert_eq!(fk_task_async_phase(&task, id), PHASE_NONE);
        assert_eq!(take_result(&task, id), (0, 0));
        assert_eq!(fk_task_async_publish(&task, id, 5), 0);

        let process2 = Process::default();
        let task2 = new_task(&process2, 44);
        let published = fk_task_async_park(&task2);
        assert_eq!(fk_task_async_wake(&task2, published), 1);
        assert_eq!(fk_task_async_claim(&task2, published), 1);
        assert_eq!(fk_task_async_publish(&task2, published, 0x77), 1);
        assert_eq!(fk_task_async_retire(&task2), published);
        assert_eq!(take_result(&task2, published), (0, 0));
        assert_eq!(take_result(&task2, published), (0, 0));
        assert_eq!(fk_task_async_publish(&task2, published, 0x78), 0);
        assert_eq!(fk_task_async_phase(&task2, published), PHASE_NONE);
    }

    #[test]
    fn generation_exhaustion_fails_closed_permanently() {
        let counter = AtomicI64::new(i64::MAX - 2);
        assert_eq!(allocate_operation_id(&counter), Some(i64::MAX - 2));
        assert_eq!(allocate_operation_id(&counter), Some(i64::MAX - 1));
        assert_eq!(counter.load(std::sync::atomic::Ordering::Relaxed), i64::MAX);
        assert_eq!(allocate_operation_id(&counter), None);
        assert_eq!(allocate_operation_id(&counter), None);
        assert_eq!(counter.load(std::sync::atomic::Ordering::Relaxed), i64::MAX);
    }

    #[test]
    fn operation_state_does_not_alias_wait_generation_or_signal_restart() {
        let process = Process::default();
        let task = new_task(&process, 55);
        let wait = fk_wait_begin(&task);
        assert!(wait > 0);
        // Signal restart reason belongs to the inner wait token while a
        // separate async operation is parked and consumed.
        assert_eq!(fk_wait_set(&task, wait, 1, 0), 1); // WakeReason::Signal
        let id = fk_task_async_park(&task);
        assert_eq!(fk_task_async_wake(&task, id), 1);
        assert_eq!(fk_task_async_claim(&task, id), 1);
        assert_eq!(fk_task_async_publish(&task, id, 0x55), 1);
        assert_eq!(take_result(&task, id), (1, 0x55));
        assert_eq!(fk_wait_complete(&task, wait), 1);

        let next_wait = fk_wait_begin(&task);
        assert!(next_wait > wait);
        assert_eq!(
            fk_wait_set(&task, wait, 2, 0),
            0,
            "old wait generation is stale"
        );
        assert_eq!(fk_wait_set(&task, next_wait, 3, 0), 1);
        let retry = fk_task_async_park(&task);
        assert!(retry > id);
        assert_eq!(fk_task_async_wake(&task, id), 0);
        assert_eq!(fk_task_async_wake(&task, retry), 1);
        assert_eq!(fk_task_async_cancel(&task, retry), 1);
        assert_eq!(fk_wait_complete(&task, next_wait), 3);
        assert_eq!(fk_wait_active(&task), 0);

        // Retirement releases stale observation state and rejects new parks.
        assert_eq!(fk_task_async_retire(&task), 0);
        assert_eq!(fk_task_async_phase(&task, id), PHASE_NONE);
        assert_eq!(fk_task_async_phase(&task, retry), PHASE_NONE);
        assert_eq!(fk_task_async_park(&task), 0);
        assert_eq!(fk_task_async_wake(&task, id), 0);
        assert_eq!(fk_task_async_claim(&task, retry), 0);
    }

    #[test]
    fn simultaneous_wake_park_and_exit_preserve_single_owner() {
        let process = Process::default();
        for iteration in 0..200 {
            let task = new_task(&process, 100 + iteration);
            let barrier = Barrier::new(3);
            let (first, second, retired) = std::thread::scope(|scope| {
                let task: &Task = &task;
                let barrier: &Barrier = &barrier;
                let wake = move || {
                    let id = fk_task_async_park(task);
                    barrier.wait();
                    let woke = if id > 0 {
                        fk_task_async_wake(task, id)
                    } else {
                        0
                    };
                    (id, woke)
                };
                let first = scope.spawn(wake);
                let second = scope.spawn(wake);
                let retire = scope.spawn(move || {
                    barrier.wait();
                    fk_task_async_retire(task)
                });
                (
                    first.join().unwrap(),
                    second.join().unwrap(),
                    retire.join().unwrap(),
                )
            });
            let parked = (first.0 > 0) as i32 + (second.0 > 0) as i32;
            assert_eq!(parked, 1, "exactly one park must own the task");
            let id = if first.0 > 0 { first.0 } else { second.0 };
            assert_eq!(retired, id, "retirement observes the parked operation");
            assert_eq!(first.1 + second.1, 1, "wake delivers exactly once");
            assert_eq!(fk_task_async_claim(&task, id), 1);
            assert_eq!(
                fk_task_async_publish(&task, id, 11),
                0,
                "retired result is discarded before publication"
            );
            assert_eq!(take_result(&task, id), (0, 0));
            assert_eq!(fk_task_async_publish(&task, id, 11), 0);
            assert_eq!(fk_task_async_claim(&task, id), 0);
            assert_eq!(fk_task_async_wake(&task, id), 0);
            assert_eq!(
                fk_task_async_park(&task),
                0,
                "retired task cannot park again"
            );
        }
    }
}
