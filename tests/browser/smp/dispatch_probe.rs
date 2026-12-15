// Probe-only Browser dispatch-session checks; compiled only with browser-smp-probe.
use fiberish_kernel::resident::{
    CompletionPhase, DispatchGroup, DispatchSession, DispatchTask, Disposition, InterruptReason,
    InterruptReceipt, Pool, PoolFinish, ReadySpec, RunTicket, StepOutcome, WorkerStep,
};
use std::sync::atomic::{
    AtomicU32,
    Ordering::{AcqRel, Acquire, Release},
};
use std::sync::{Arc, OnceLock};

const LANE_COUNTS: [usize; 2] = [2, 4];
const BASE_NOW: i64 = 1000;
const BASE_TID: i32 = 0x5300;
const BASE_ENGINE: u64 = 0x10000;

type ThreadId = std::thread::ThreadId;
type LaneResult = Result<(ThreadId, Vec<RunTicket>), String>;
type Join = std::thread::JoinHandle<LaneResult>;

struct Shared {
    session: Arc<DispatchSession>,
    pool: Arc<Pool>,
    lanes: usize,
    holder: usize,
    holder_entered: AtomicU32,
    holder_ticket: OnceLock<RunTicket>,
    interrupt_receipt: OnceLock<InterruptReceipt>,
    free_done: AtomicU32,
    abort: AtomicU32,
}

fn aborting<T>(state: &Shared, error: String) -> Result<T, String> {
    state.abort.store(1, Release);
    Err(error)
}

fn task_identity(lane: usize, index: usize) -> (i32, u64) {
    (
        BASE_TID + lane as i32 * 16 + index as i32 + 1,
        BASE_ENGINE + lane as u64 * 0x100 + index as u64 + 1,
    )
}

fn close_tasks(tasks: &[Vec<DispatchTask>]) {
    tasks.iter().flatten().for_each(|task| {
        let _ = task.close();
    });
}

fn admit_tasks(
    group: &DispatchGroup,
    lanes: usize,
    holder: usize,
) -> Result<Vec<Vec<DispatchTask>>, String> {
    let mut tasks: Vec<Vec<DispatchTask>> = (0..lanes).map(|_| Vec::new()).collect();
    for lane in 0..lanes {
        let count = if lane == holder { 1 } else { 2 };
        for index in 0..count {
            let (tid, engine) = task_identity(lane, index);
            let spec = ReadySpec {
                allowed: 1u64 << lane,
                rank: if lane == holder { 100 } else { 101 },
                since: BASE_NOW,
                order: index as i64,
            };
            let Some(task) = group.admit(tid, engine, spec) else {
                close_tasks(&tasks);
                return Err(format!("admit lane={lane} tid={tid} failed"));
            };
            if task.wake(BASE_NOW) {
                let _ = task.close();
                close_tasks(&tasks);
                return Err(format!("pre-Park wake accepted lane={lane} tid={tid}"));
            }
            tasks[lane].push(task);
        }
    }
    Ok(tasks)
}

fn fail(state: &Shared, slot: &mut Option<String>, message: String) {
    slot.get_or_insert(message);
    state.abort.store(1, Release);
}

fn send_held_interrupts(state: &Shared, slot: &mut Option<String>) {
    let Some(target) = state.holder_ticket.get().copied() else {
        fail(state, slot, "held ticket missing".to_string());
        return;
    };
    let mut last = 0;
    for reason in [
        InterruptReason::Debug,
        InterruptReason::Preempt,
        InterruptReason::Debug,
    ] {
        let Some(receipt) = state.session.request_interrupt(target, reason) else {
            fail(state, slot, format!("request {reason:?} rejected"));
            return;
        };
        let sequence = receipt.sequence();
        if receipt.ticket() != target || receipt.reason() != reason || sequence <= last {
            fail(state, slot, format!("bad receipt {reason:?}"));
            return;
        }
        if state.session.interrupt_retired(receipt) != Some(false) {
            fail(state, slot, format!("premature retirement {reason:?}"));
            return;
        }
        last = sequence;
        if reason == InterruptReason::Debug && state.interrupt_receipt.get().is_none() {
            let _ = state.interrupt_receipt.set(receipt);
        }
    }
}

fn lane_work(state: &Shared, lane: usize, worker: ThreadId) -> Result<Vec<RunTicket>, String> {
    let holder = lane == state.holder;
    let aborted = || state.abort.load(Acquire) != 0;
    let held = || state.holder_entered.load(Acquire) == 1;
    if !holder {
        super::wait_until(|| aborted() || held(), 5000, "holder entry")?;
        if aborted() {
            return Err(format!("lane {lane}: aborted before dispatch"));
        }
    }
    let limit: u32 = if holder { 1 } else { 2 };
    let expected = limit as usize;
    let mask = ((1u32 << state.lanes) - 1) & !(1u32 << state.holder);
    let mut tickets = Vec::with_capacity(expected);
    let mut error: Option<String> = None;
    let count = state.session.run_ready(
        lane as u32,
        limit,
        || BASE_NOW,
        |ticket| {
            error = (std::thread::current().id() != worker)
                .then(|| "off worker".to_string())
                .or(error.take());
            tickets.push(ticket);
            if !holder {
                error = (!held())
                    .then(|| "no held holder".to_string())
                    .or(error.take());
                let own = state.session.interrupts(ticket);
                if own.is_none_or(|set| !set.is_empty()) {
                    fail(state, &mut error, "own interrupts not empty".to_string());
                }
                if lane == 0 && tickets.len() == 1 {
                    send_held_interrupts(state, &mut error);
                }
                if lane == 0 && tickets.len() == 2 {
                    let receipt = state.interrupt_receipt.get().copied();
                    if receipt.is_none_or(|r| state.session.interrupt_retired(r) != Some(false)) {
                        fail(
                            state,
                            &mut error,
                            "target retired during progress".to_string(),
                        );
                    }
                }
                return match tickets.len() {
                    1 => Disposition::Park,
                    _ => Disposition::Exit,
                };
            }
            let _ = state.holder_ticket.set(ticket);
            state.holder_entered.store(1, Release);
            let wait = super::wait_until(
                || aborted() || (state.free_done.load(Acquire) & mask) == mask,
                15000,
                "holder wait for free lanes",
            );
            let incomplete = aborted() || (state.free_done.load(Acquire) & mask) != mask;
            error = wait
                .err()
                .or_else(|| incomplete.then(|| "holder wait aborted".to_string()))
                .or(error.take());
            let exact = state.session.interrupts(ticket).is_some_and(|set| {
                set.contains(InterruptReason::Debug)
                    && set.contains(InterruptReason::Preempt)
                    && !set.contains(InterruptReason::Exit)
            });
            if state.holder_ticket.get().copied() != Some(ticket) || !exact {
                fail(state, &mut error, "held interrupts mismatch".to_string());
            }
            Disposition::Exit
        },
    );
    if holder {
        state.holder_entered.store(0, Release);
    }
    if let Some(error) = error {
        return Err(format!("lane {lane}: {error}"));
    }
    if count != limit || tickets.len() != expected {
        return Err(format!("lane {lane}: bad count {count}"));
    }
    state
        .free_done
        .fetch_or(if holder { 0 } else { 1u32 << lane }, AcqRel);
    Ok(tickets)
}

fn worker_thread(state: Arc<Shared>, lane: usize) -> LaneResult {
    let thread = std::thread::current().id();
    let step = match state.pool.claim_step(lane) {
        Ok(WorkerStep::Run(step)) => step,
        result => return aborting(&state, format!("lane {lane}: bad claim {result:?}")),
    };
    let result = if step.payload == lane {
        lane_work(&state, lane, thread)
    } else {
        aborting(
            &state,
            format!("lane {lane}: payload {} != lane", step.payload),
        )
    };
    if result.is_err() {
        state.abort.store(1, Release);
    }
    let finish = match state.pool.finish_step(lane, step, StepOutcome::Complete) {
        Ok(PoolFinish::Completed) => None,
        Ok(other) => Some(format!("finish_step {other:?}")),
        Err(error) => Some(format!("finish_step failed: {error}")),
    };
    match (result, finish) {
        (Ok(tickets), None) => Ok((thread, tickets)),
        (Err(error), None) | (Ok(_), Some(error)) => Err(format!("lane {lane}: {error}")),
        (Err(error), Some(finish)) => Err(format!("lane {lane}: {error}; {finish}")),
    }
}

fn join_handles(handles: Vec<Join>, join_failed: &mut bool) -> (Vec<LaneResult>, Option<String>) {
    let mut results = Vec::with_capacity(handles.len());
    let mut failure = None;
    for (lane, handle) in handles.into_iter().enumerate() {
        let joined = handle.join().unwrap_or_else(|_| {
            *join_failed = true;
            Err("worker thread panicked".to_string())
        });
        failure = failure.or_else(|| {
            joined
                .as_ref()
                .err()
                .map(|error| format!("lane {lane}: {error}"))
        });
        results.push(joined);
    }
    (results, failure)
}

fn validate_records(results: &[LaneResult], holder: usize) -> Result<(), String> {
    let owner = std::thread::current().id();
    let mut threads = Vec::new();
    let mut generations = Vec::new();
    for (lane, result) in results.iter().enumerate() {
        let (thread, tickets) = result
            .as_ref()
            .map_err(|error| format!("lane {lane}: {error}"))?;
        let expected = if lane == holder { 1 } else { 2 };
        if *thread == owner || threads.contains(thread) || tickets.len() != expected {
            return Err(format!("lane {lane}: bad worker thread or callback count"));
        }
        threads.push(*thread);
        for (index, ticket) in tickets.iter().copied().enumerate() {
            let (tid, engine) = task_identity(lane, index);
            let generation = ticket.generation();
            if (ticket.lane(), ticket.tid(), ticket.engine()) != (lane as u32, tid, engine)
                || ticket.epoch() == 0
                || generation == 0
                || generations.contains(&generation)
            {
                return Err(format!("lane {lane} cb {index}: invalid ticket"));
            }
            generations.push(generation);
        }
    }
    Ok(())
}

fn validate_wakes(tasks: &[Vec<DispatchTask>], holder: usize) -> Result<(), String> {
    let now = BASE_NOW + 10;
    for (lane, lane_tasks) in tasks.iter().enumerate() {
        let (first, rest) = lane_tasks
            .split_first()
            .ok_or_else(|| format!("lane {lane}: missing task"))?;
        if lane == holder {
            if first.wake(now) {
                return Err(format!("holder lane {lane}: exit wake accepted"));
            }
            continue;
        }
        if !first.wake(now) || first.wake(now) {
            return Err(format!("lane {lane}: Park wake rejected or duplicated"));
        }
        if rest.first().is_none_or(|second| second.wake(now)) {
            return Err(format!("lane {lane}: exit task missing or wake accepted"));
        }
    }
    Ok(())
}

#[allow(clippy::redundant_closure_call)]
fn test_lanes(lanes: usize) -> Result<(), String> {
    if !(2..=super::POOL_WORKERS).contains(&lanes) {
        return Err(format!("invalid lane count {lanes}"));
    }
    let holder = lanes - 1;
    let session = Arc::new(DispatchSession::default());
    let group = session
        .create_group(0x4b30_i32 + lanes as i32)
        .ok_or_else(|| "create_group failed".to_string())?;
    let tasks = admit_tasks(&group, lanes, holder).inspect_err(|_| {
        let _ = group.close();
    })?;
    let mut pool_opt: Option<Arc<Pool>> = None;
    let mut join_failed = false;
    let outcome = (|| -> Result<(), String> {
        let pool = Pool::new(lanes, 0)
            .map(Arc::new)
            .map_err(|error| format!("Pool::new: {error}"))?;
        pool_opt = Some(Arc::clone(&pool));
        if !pool.activate() {
            return Err("Pool::activate failed".to_string());
        }
        let mut tickets = Vec::new();
        for lane in 0..lanes {
            let ticket = pool
                .submit_tracked(lane, lane)
                .map_err(|error| format!("submit lane={lane}: {error}"))?;
            tickets.push(ticket);
        }
        let shared = Arc::new(Shared {
            session: Arc::clone(&session),
            pool: Arc::clone(&pool),
            lanes,
            holder,
            holder_entered: AtomicU32::new(0),
            holder_ticket: OnceLock::new(),
            interrupt_receipt: OnceLock::new(),
            free_done: AtomicU32::new(0),
            abort: AtomicU32::new(0),
        });
        let mut handles = Vec::with_capacity(lanes);
        for lane in 0..lanes {
            let state = Arc::clone(&shared);
            match std::thread::Builder::new()
                .name(format!("fk-dispatch-{lane}"))
                .spawn(move || worker_thread(state, lane))
            {
                Ok(handle) => handles.push(handle),
                Err(error) => {
                    shared.abort.store(1, Release);
                    let _ = join_handles(handles, &mut join_failed);
                    return Err(format!("spawn lane={lane}: {error}"));
                }
            }
        }
        let (results, mut failure) = join_handles(handles, &mut join_failed);
        if join_failed {
            shared.abort.store(1, Release);
        }
        if let Some(error) = failure.take() {
            return Err(error);
        }
        validate_records(&results, holder)?;
        let (held, receipt) = (shared.holder_ticket.get(), shared.interrupt_receipt.get());
        let (Some(&held), Some(&receipt)) = (held, receipt) else {
            return Err("missing held ticket or receipt".to_string());
        };
        if receipt.ticket() != held
            || shared.session.interrupt_retired(receipt) != Some(true)
            || shared
                .session
                .request_interrupt(held, InterruptReason::Signal)
                .is_some()
            || shared.session.interrupts(held).is_some()
        {
            return Err("b31 retirement mismatch".to_string());
        }
        for (lane, &ticket) in tickets.iter().enumerate() {
            if !matches!(pool.try_take(ticket), Some(c) if c.ticket() == ticket && c.payload() == lane && c.phase() == CompletionPhase::Completed)
            {
                return Err(format!("lane {lane}: completion mismatch"));
            }
            if pool.try_take(ticket).is_some() {
                return Err(format!("lane {lane}: duplicate completion"));
            }
        }
        if pool.take_any().is_some() {
            return Err("stray completion".to_string());
        }
        validate_wakes(&tasks, holder)
    })();
    if let Some(pool) = pool_opt {
        pool.stop();
        let _ = (!join_failed).then(|| pool.wait_stopped());
    }
    close_tasks(&tasks);
    let group_closed = group.close() && !group.close();
    outcome?;
    if !group_closed {
        return Err("main group close mismatch".to_string());
    }
    Ok(())
}

pub(super) fn run() -> Result<(), String> {
    for lanes in LANE_COUNTS {
        test_lanes(lanes)?;
    }
    println!("[b30] browser rust dispatch ok lanes=2,4 workers=distinct held_lane=highest free_callbacks=2 generations=unique pre_park_wake=rejected park_wake=once exit_wake=rejected pool_completions=exact");
    println!("[b31] browser directed interrupt ok lanes=2,4 target=held reasons=debug+preempt receipts=ascending retired=after_exit own_sets=empty");
    Ok(())
}
