//! B29l deterministic evidence for task wait, lane-local yield/resume, parked
//! driver and explicit quiescence in one real 2-lane NativePool.
//!
//! Exercises Rust state only: NativePool StepHandler threads; owned
//! fk_task_new tasks with claim_ready/LaneStatus and the real async operation
//! park/phase/wake/claim/publish/take; Pool tracked tickets, quiesce/restore
//! and observe() masks. No guest engine, host driver, shared stop word or
//! fabricated signal. Observation waits are bounded snapshot stabilizers, not
//! progress evidence; handlers never block on a test gate, so NativePool::drop
//! stops and joins lanes before the Arc tasks drop on panic.

use super::pool::CompletionPhase;
use super::{NativePool, PoolError, PoolState, ResumeToken, StepContext, StepHandler, StepOutcome};
use crate::task::{
    fk_task_async_claim, fk_task_async_park, fk_task_async_phase, fk_task_async_publish,
    fk_task_async_take, fk_task_async_wake, fk_task_claim_ready, fk_task_make_ready, fk_task_new,
    fk_task_status, Process, Task,
};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

const JOB_WAITING_TASK: usize = 11;
const JOB_RUNNABLE_TASK: usize = 12;
const JOB_YIELD_HOLD: usize = 13;
const JOB_REJECTED: usize = 14;
const WAIT_RESULT: i64 = 0x5a17_c0de;
const WAIT_TID: i32 = 71;
const RUNNABLE_TID: i32 = 72;
const SNAPSHOT_BOUND: Duration = Duration::from_secs(10);
const LANE0: u64 = 1 << 0;
const LANE1: u64 = 1 << 1;
const ASYNC_PHASE_NONE: i32 = 0;
const ASYNC_PHASE_PARKED: i32 = 1;
const TASK_STATUS_READY: i32 = 0;
const TASK_STATUS_RUNNING: i32 = 1;
const TASK_STATUS_WAITING: i32 = 2;

#[derive(Default)]
struct Facts {
    waiting_lane: Option<u32>,
    operation: i64,
    waiting_checks: bool,
    runnable_lane: Option<u32>,
    runnable_checks: bool,
    yielded: Option<(u32, ResumeToken)>,
    resumed: Option<(u32, Option<ResumeToken>)>,
}

fn wait_until(mut condition: impl FnMut() -> bool) -> bool {
    let deadline = Instant::now() + SNAPSHOT_BOUND;
    loop {
        if condition() {
            return true;
        }
        if Instant::now() >= deadline {
            return false;
        }
        std::thread::yield_now();
    }
}

#[test]
fn differentiates_task_wait_yield_parked_driver_and_quiescence() {
    let process = Process::default();
    // Each factory handle owns exactly one Arc strong reference; take it
    // directly instead of wrapping the allocation in a second owner.
    let waiting_task: Arc<Task> = unsafe { Arc::from_raw(fk_task_new(&process, WAIT_TID)) };
    let runnable_task: Arc<Task> = unsafe { Arc::from_raw(fk_task_new(&process, RUNNABLE_TID)) };

    let facts = Arc::new(Mutex::new(Facts::default()));

    let handler_waiting = Arc::clone(&waiting_task);
    let handler_runnable = Arc::clone(&runnable_task);
    let handler_facts = Arc::clone(&facts);
    let handler: Arc<StepHandler> =
        Arc::new(move |lane: u32, step: StepContext| match step.payload {
            JOB_WAITING_TASK => {
                let task = &*handler_waiting;
                let claimed = fk_task_claim_ready(task) == 1;
                let operation = fk_task_async_park(task);
                let waiting_published = task.status.park();
                let mut facts = handler_facts.lock().unwrap();
                facts.waiting_lane = Some(lane);
                facts.operation = operation;
                facts.waiting_checks = claimed && waiting_published && operation > 0;
                StepOutcome::Complete
            }
            JOB_RUNNABLE_TASK => {
                let operation = handler_facts.lock().unwrap().operation;
                let waiting = &*handler_waiting;
                let original_phase = fk_task_async_phase(waiting, operation);
                let original_status = fk_task_status(waiting);
                let waiting_claim_refused = fk_task_claim_ready(waiting) == 0;
                let task = &*handler_runnable;
                let claimed = fk_task_claim_ready(task) == 1;
                let released = fk_task_make_ready(task) == 1;
                let mut facts = handler_facts.lock().unwrap();
                facts.runnable_lane = Some(lane);
                facts.runnable_checks = claimed
                    && released
                    && original_phase == ASYNC_PHASE_PARKED
                    && original_status == TASK_STATUS_WAITING
                    && waiting_claim_refused;
                StepOutcome::Complete
            }
            JOB_YIELD_HOLD => {
                let mut facts = handler_facts.lock().unwrap();
                if step.resume.is_none() {
                    facts.yielded = Some((lane, step.yield_token));
                    drop(facts);
                    StepOutcome::Yield
                } else {
                    facts.resumed = Some((lane, step.resume));
                    drop(facts);
                    StepOutcome::Complete
                }
            }
            _ => StepOutcome::Failed,
        });

    let native = NativePool::start(2, 0, "b29l boundaries", handler).expect("start NativePool");
    let pool = Arc::clone(native.pool());
    let wait_task = &*waiting_task;

    // Lane 1 holds a real tracked job locally through StepOutcome::Yield.
    let yield_ticket = pool
        .submit_tracked(1, JOB_YIELD_HOLD)
        .expect("lane 1 accepts yielded work");
    let mut published_token = None;
    assert!(
        wait_until(|| {
            if pool.observe().yielded_mask != LANE1 {
                return false;
            }
            match facts.lock().unwrap().yielded {
                Some((1, token)) => {
                    published_token = Some(token);
                    true
                }
                _ => false,
            }
        }),
        "lane 1 did not publish Yield with its token"
    );
    let yield_token = published_token.expect("yield token");

    // Lane 0 parks task A on a real async operation, publishes Waiting and
    // finishes its lane step; the task wait lives on task state, not the lane.
    let waiting_ticket = pool
        .submit_tracked(0, JOB_WAITING_TASK)
        .expect("lane 0 accepts waiting task");
    assert!(
        wait_until(|| pool.observe().tracked_ready_mask & LANE0 != 0),
        "waiting task completion did not become ready"
    );
    let waiting_completion = pool.try_take(waiting_ticket).expect("waiting ticket ready");
    assert_eq!(waiting_completion.ticket(), waiting_ticket);
    assert_eq!(waiting_completion.lane(), 0);
    assert_eq!(waiting_completion.payload(), JOB_WAITING_TASK);
    assert_eq!(waiting_completion.phase(), CompletionPhase::Completed);

    let (operation, waiting_lane, waiting_checks) = {
        let facts = facts.lock().unwrap();
        (facts.operation, facts.waiting_lane, facts.waiting_checks)
    };
    assert_eq!(waiting_lane, Some(0));
    assert!(waiting_checks);
    assert!(operation > 0);
    assert_eq!(fk_task_status(wait_task), TASK_STATUS_WAITING);
    assert_eq!(
        fk_task_async_phase(wait_task, operation),
        ASYNC_PHASE_PARKED
    );
    assert_eq!(
        fk_task_claim_ready(wait_task),
        0,
        "Waiting task cannot be claimed while its operation is parked"
    );

    // The same lane takes a distinct runnable task while task A stays parked.
    let runnable_ticket = pool
        .submit_tracked(0, JOB_RUNNABLE_TASK)
        .expect("same lane accepts distinct runnable task");
    assert!(
        wait_until(|| pool.observe().tracked_ready_mask & LANE0 != 0),
        "runnable task completion did not become ready"
    );
    let runnable_completion = pool
        .try_take(runnable_ticket)
        .expect("runnable ticket ready");
    assert_eq!(runnable_completion.ticket(), runnable_ticket);
    assert_eq!(runnable_completion.lane(), 0);
    assert_eq!(runnable_completion.payload(), JOB_RUNNABLE_TASK);
    assert_eq!(runnable_completion.phase(), CompletionPhase::Completed);

    let (runnable_lane, runnable_checks) = {
        let facts = facts.lock().unwrap();
        (facts.runnable_lane, facts.runnable_checks)
    };
    assert_eq!(
        runnable_lane,
        Some(0),
        "same lane took the distinct runnable task"
    );
    assert!(runnable_checks);
    assert_eq!(fk_task_status(wait_task), TASK_STATUS_WAITING);
    assert_eq!(
        fk_task_async_phase(wait_task, operation),
        ASYNC_PHASE_PARKED
    );
    assert_eq!(
        fk_task_status(&runnable_task),
        TASK_STATUS_READY,
        "runnable task left Running after its claim"
    );

    // Bounded positive proof of a parked lane driver beside a yielded lane.
    // Parked state is not asserted again after quiesce, where a spurious wake
    // is allowed while the driver remains parked.
    let mut proof = None;
    assert!(
        wait_until(|| {
            let snap = pool.observe();
            if snap.parked_mask & LANE0 != 0 && snap.yielded_mask == LANE1 {
                proof = Some(snap);
                true
            } else {
                false
            }
        }),
        "lane 0 driver did not park while lane 1 remained yielded"
    );
    let proof = proof.expect("parked/yielded snapshot");
    assert_eq!(proof.generation, pool.generation());
    assert_eq!(proof.epoch, pool.epoch());
    assert_eq!(proof.yielded_mask, LANE1);
    assert_eq!(proof.tracked_active_mask, LANE1);
    assert_eq!(proof.tracked_ready_mask, 0);
    assert_eq!(proof.running_mask, 0);
    assert_ne!(proof.done_mask & LANE0, 0);
    assert_eq!(proof.done_mask & LANE1, 0);
    assert_eq!(proof.idle_mask & LANE1, 0);
    assert!(!proof.is_quiescing());
    assert!(!proof.is_quiescent());
    assert!(proof.matches(pool.generation(), pool.epoch()));

    // Complete the original operation and task once, then leave Running.
    assert_eq!(fk_task_async_wake(wait_task, operation), 1);
    assert_eq!(fk_task_async_wake(wait_task, operation), 0);
    assert_eq!(fk_task_async_claim(wait_task, operation), 1);
    assert_eq!(fk_task_async_claim(wait_task, operation), 0);
    assert_eq!(fk_task_async_publish(wait_task, operation, WAIT_RESULT), 1);
    assert_eq!(
        fk_task_async_publish(wait_task, operation, WAIT_RESULT + 1),
        0
    );
    let mut result = 0;
    assert_eq!(fk_task_async_take(wait_task, operation, &mut result), 1);
    assert_eq!(result, WAIT_RESULT);
    assert_eq!(fk_task_async_phase(wait_task, operation), ASYNC_PHASE_NONE);
    let mut duplicate = i64::MIN;
    assert_eq!(fk_task_async_take(wait_task, operation, &mut duplicate), 0);
    assert_eq!(duplicate, 0);
    assert_eq!(fk_task_async_wake(wait_task, operation), 0);
    assert_eq!(fk_task_async_publish(wait_task, operation, WAIT_RESULT), 0);
    assert_eq!(fk_task_make_ready(wait_task), 1, "Waiting becomes Ready");
    assert_eq!(fk_task_status(wait_task), TASK_STATUS_READY);
    assert_eq!(fk_task_claim_ready(wait_task), 1, "Ready claimed once");
    assert_eq!(fk_task_status(wait_task), TASK_STATUS_RUNNING);
    assert_eq!(fk_task_claim_ready(wait_task), 0, "task claim is exclusive");
    assert_eq!(
        fk_task_make_ready(wait_task),
        1,
        "claimed task leaves Running"
    );
    assert_eq!(fk_task_status(wait_task), TASK_STATUS_READY);

    // Explicit quiesce closes admission but lets resumed work drain.
    assert!(pool.quiesce());
    assert_eq!(pool.state(), PoolState::Quiescing);
    assert!(!pool.quiesce());
    assert_eq!(
        pool.submit_tracked(0, JOB_REJECTED),
        Err(PoolError::NotRunning)
    );
    assert!(!pool.submit(0, JOB_REJECTED));
    assert!(!native.submit(0, JOB_REJECTED));
    assert!(!native.submit(1, JOB_REJECTED));

    let quiescing = pool.observe();
    assert_eq!(quiescing.generation, pool.generation());
    assert_eq!(quiescing.epoch, pool.epoch());
    assert_eq!(quiescing.yielded_mask, LANE1);
    assert_eq!(quiescing.tracked_active_mask, LANE1);
    assert_eq!(quiescing.tracked_ready_mask, 0);
    assert_eq!(quiescing.running_mask, 0);
    assert!(quiescing.is_quiescing());
    assert!(!quiescing.is_quiescent());
    assert!(!pool.is_quiescent());
    assert!(quiescing.matches(pool.generation(), pool.epoch()));

    // Resume the yielded lane with its actual published token while quiescing.
    assert_eq!(native.resume_lane(1, yield_token), Ok(()));
    assert!(
        wait_until(|| pool.observe().tracked_ready_mask & LANE1 != 0),
        "resumed lane did not drain to a ready completion"
    );
    let resumed_ready = pool.observe();
    let (resumed_lane, resumed_token) = {
        let facts = facts.lock().unwrap();
        facts.resumed.unwrap_or((u32::MAX, None))
    };
    assert_eq!(resumed_lane, 1);
    assert_eq!(resumed_token, Some(yield_token));
    assert_eq!(resumed_ready.generation, pool.generation());
    assert_eq!(resumed_ready.epoch, pool.epoch());
    assert_eq!(resumed_ready.yielded_mask, 0);
    assert_eq!(resumed_ready.tracked_active_mask, 0);
    assert_eq!(resumed_ready.tracked_ready_mask, LANE1);
    assert_eq!(resumed_ready.running_mask, 0);
    assert_eq!(resumed_ready.done_mask & LANE1, LANE1);
    assert!(resumed_ready.is_quiescing());
    assert!(
        !resumed_ready.is_quiescent(),
        "unconsumed completion prevents quiescence"
    );
    assert!(!pool.is_quiescent());
    assert_eq!(pool.restore_admission(), Err(PoolError::NotQuiescent));
    assert!(resumed_ready.matches(pool.generation(), pool.epoch()));

    // Consuming the completion finally allows quiescence.
    let completion = pool
        .try_take(yield_ticket)
        .expect("resumed completion delivered once");
    assert_eq!(completion.ticket(), yield_ticket);
    assert_eq!(completion.payload(), JOB_YIELD_HOLD);
    assert_eq!(completion.phase(), CompletionPhase::Completed);
    assert!(pool.try_take(yield_ticket).is_none());
    assert!(pool.is_quiescent());

    let quiescent = pool.observe();
    assert_eq!(quiescent.generation, pool.generation());
    assert_eq!(quiescent.epoch, pool.epoch());
    assert_eq!(quiescent.yielded_mask, 0);
    assert_eq!(quiescent.tracked_active_mask, 0);
    assert_eq!(quiescent.tracked_ready_mask, 0);
    assert_eq!(quiescent.running_mask, 0);
    assert_eq!(quiescent.done_mask & LANE0, LANE0);
    assert_eq!(quiescent.done_mask & LANE1, LANE1);
    assert!(quiescent.is_quiescing());
    assert!(quiescent.is_quiescent());
    assert!(quiescent.matches(pool.generation(), pool.epoch()));

    // Restore increments the epoch; a pre-restore snapshot is stale.
    let stale = pool.observe();
    let old_epoch = pool.epoch();
    assert_eq!(stale.epoch, old_epoch);
    let new_epoch = pool
        .restore_admission()
        .expect("quiescent pool restores admission");
    assert_eq!(Some(new_epoch), old_epoch.checked_add(1));
    assert_eq!(pool.epoch(), new_epoch);
    assert_eq!(pool.state(), PoolState::Running);
    assert_eq!(pool.restore_admission(), Err(PoolError::NotQuiescing));
    assert!(
        !stale.matches(pool.generation(), pool.epoch()),
        "pre-restore snapshot rejected by epoch"
    );

    let restored = pool.observe();
    assert_eq!(restored.generation, pool.generation());
    assert_eq!(restored.epoch, new_epoch);
    assert!(!restored.is_quiescing());
    assert!(!restored.is_quiescent());
    assert!(restored.matches(pool.generation(), new_epoch));

    native.shutdown().expect("stop and join NativePool");
    assert_eq!(pool.state(), PoolState::Stopped);
}
