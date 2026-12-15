// Probe-only Browser dispatch-session checks; compiled only with browser-smp-probe.
use fiberish_kernel::resident::{
    CompletionPhase, DispatchGroup, DispatchSession, DispatchTask, Disposition, InterruptReason,
    InterruptReceipt, MemoryPause, Pool, PoolFinish, ReadySpec, RunTicket, StepOutcome, WorkerStep,
};
use std::sync::atomic::{
    AtomicU32,
    Ordering::{AcqRel, Acquire, Release},
};
use std::sync::{Arc, Mutex, MutexGuard, OnceLock};

const LANE_COUNTS: [usize; 2] = [2, 4];
const BASE_NOW: i64 = 1000;
const BASE_TID: i32 = 0x5300;
const BASE_ENGINE: u64 = 0x10000;
const SENTINEL_RANK: i32 = 200;

type ThreadId = std::thread::ThreadId;
type LaneResult = Result<(ThreadId, Vec<RunTicket>), String>;
type Join = std::thread::JoinHandle<LaneResult>;

#[derive(Clone, Copy, PartialEq, Eq)]
enum Scenario {
    SingleGroup,
    PausedMemory,
}

struct Shared {
    session: Arc<DispatchSession>,
    pool: Arc<Pool>,
    lanes: usize,
    holder: usize,
    scenario: Scenario,
    pause_group: Option<Arc<DispatchGroup>>,
    holder_entered: AtomicU32,
    holder_ticket: OnceLock<RunTicket>,
    interrupt_receipt: OnceLock<InterruptReceipt>,
    pause: Mutex<Option<MemoryPause>>,
    pause_generation: OnceLock<u64>,
    sentinel: OnceLock<DispatchTask>,
    free_done: AtomicU32,
    abort: AtomicU32,
}

fn pause_guard(state: &Shared) -> MutexGuard<'_, Option<MemoryPause>> {
    state
        .pause
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner())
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

fn sentinel_identity() -> (i32, u64) {
    task_identity(0, 2)
}

fn close_tasks(tasks: &[Vec<DispatchTask>]) {
    tasks.iter().flatten().for_each(|task| {
        let _ = task.close();
    });
}

fn admit_tasks(
    held_group: &DispatchGroup,
    free_group: &DispatchGroup,
    lanes: usize,
    holder: usize,
) -> Result<Vec<Vec<DispatchTask>>, String> {
    let mut tasks: Vec<Vec<DispatchTask>> = (0..lanes).map(|_| Vec::new()).collect();
    for lane in 0..lanes {
        let group = if lane == holder {
            held_group
        } else {
            free_group
        };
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

fn pause_and_admit_sentinel(state: &Shared, slot: &mut Option<String>) {
    let Some(group) = state.pause_group.as_deref() else {
        fail(state, slot, "missing pause group".to_string());
        return;
    };
    let Some(pause) = group.pause_memory() else {
        fail(state, slot, "pause A rejected".to_string());
        return;
    };
    let holder_bit = 1u64 << state.holder;
    let generation = pause.generation();
    let target = pause.target_mask();
    let remaining = pause.remaining_mask();
    let drained = pause.is_drained();
    if generation == 0 || target != holder_bit || remaining != holder_bit || drained {
        fail(
            state,
            slot,
            format!(
                "pause A mismatch gen={generation} target={target} remaining={remaining} drained={drained}"
            ),
        );
        return;
    }
    if group.pause_memory().is_some() {
        fail(state, slot, "second pause accepted".to_string());
        return;
    }
    if state.pause_generation.set(generation).is_err() {
        fail(state, slot, "duplicate pause generation".to_string());
        return;
    }
    {
        let mut guard = pause_guard(state);
        if guard.is_some() {
            drop(guard);
            fail(state, slot, "duplicate pause handle".to_string());
            return;
        }
        *guard = Some(pause);
    }
    let (tid, engine) = sentinel_identity();
    let spec = ReadySpec {
        allowed: 1,
        rank: SENTINEL_RANK,
        since: BASE_NOW,
        order: 0,
    };
    let Some(sentinel) = group.admit(tid, engine, spec) else {
        fail(state, slot, format!("admit sentinel tid={tid} failed"));
        return;
    };
    if let Err(sentinel) = state.sentinel.set(sentinel) {
        let _ = sentinel.close();
        fail(state, slot, "duplicate sentinel admission".to_string());
    }
}

fn check_paused_peer(state: &Shared, ticket: RunTicket, slot: &mut Option<String>) {
    let holder_bit = 1u64 << state.holder;
    let (mismatch, missing) = {
        let guard = pause_guard(state);
        match guard.as_ref() {
            Some(pause) => {
                let generation = pause.generation();
                (
                    generation == 0
                        || state.pause_generation.get().copied() != Some(generation)
                        || pause.target_mask() != holder_bit
                        || pause.remaining_mask() != holder_bit
                        || pause.is_drained(),
                    false,
                )
            }
            None => (false, true),
        }
    };
    if missing {
        fail(state, slot, "pause missing during peer".to_string());
    } else if mismatch {
        fail(state, slot, "pause changed during peer".to_string());
    }
    let (tid, engine) = task_identity(0, 1);
    if (ticket.lane(), ticket.tid(), ticket.engine()) != (0, tid, engine) {
        fail(
            state,
            slot,
            "lane 0 second callback was not B work".to_string(),
        );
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
                    if state.scenario == Scenario::PausedMemory {
                        pause_and_admit_sentinel(state, &mut error);
                    }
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
                    if state.scenario == Scenario::PausedMemory {
                        check_paused_peer(state, ticket, &mut error);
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
            let exact = state
                .session
                .interrupts(ticket)
                .is_some_and(|set| match state.scenario {
                    Scenario::SingleGroup => {
                        set.contains(InterruptReason::Debug)
                            && set.contains(InterruptReason::Preempt)
                            && !set.contains(InterruptReason::Invalidate)
                            && !set.contains(InterruptReason::Exit)
                    }
                    Scenario::PausedMemory => {
                        set.contains(InterruptReason::Invalidate)
                            && set.contains(InterruptReason::Debug)
                            && set.contains(InterruptReason::Preempt)
                            && !set.contains(InterruptReason::Exit)
                    }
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

fn validate_memory_pause(state: &Shared, holder: usize) -> Result<(), String> {
    let holder_bit = 1u64 << holder;
    let pause = {
        let mut guard = pause_guard(state);
        guard
            .take()
            .ok_or_else(|| "b32 missing pause handle".to_string())?
    };
    let generation = pause.generation();
    let target = pause.target_mask();
    let remaining = pause.remaining_mask();
    let drained = pause.is_drained();
    if generation == 0
        || state.pause_generation.get().copied() != Some(generation)
        || target != holder_bit
        || remaining != 0
        || !drained
    {
        return Err(format!(
            "b32 drained pause mismatch gen={generation} target={target} remaining={remaining} drained={drained}"
        ));
    }
    let mut blocked_called = false;
    let blocked = state.session.run_ready(
        0,
        1,
        || BASE_NOW,
        |_| {
            blocked_called = true;
            Disposition::Exit
        },
    );
    if blocked != 0 || blocked_called {
        return Err("b32 paused sentinel was admitted".to_string());
    }
    drop(pause);
    let sentinel = state
        .sentinel
        .get()
        .ok_or_else(|| "b32 missing sentinel".to_string())?;
    let (tid, engine) = sentinel_identity();
    let mut runs = 0u32;
    let mut ran_ticket = None;
    let mut clean = false;
    let count = state.session.run_ready(
        0,
        2,
        || BASE_NOW,
        |ticket| {
            runs += 1;
            ran_ticket = Some(ticket);
            clean = state
                .session
                .interrupts(ticket)
                .is_some_and(|set| set.is_empty());
            Disposition::Exit
        },
    );
    let Some(ticket) = ran_ticket else {
        return Err("b32 sentinel did not run".to_string());
    };
    if count != 1
        || runs != 1
        || (ticket.lane(), ticket.tid(), ticket.engine()) != (0, tid, engine)
        || ticket.generation() == 0
        || ticket.epoch() == 0
        || !clean
    {
        return Err(format!(
            "b32 sentinel mismatch count={count} runs={runs} tid={} engine={} clean={clean}",
            ticket.tid(),
            ticket.engine()
        ));
    }
    let mut extra_called = false;
    let extra = state.session.run_ready(
        0,
        1,
        || BASE_NOW,
        |_| {
            extra_called = true;
            Disposition::Exit
        },
    );
    if extra != 0 || extra_called {
        return Err("b32 sentinel ran more than once".to_string());
    }
    if sentinel.close() {
        return Err("b32 sentinel close accepted after exit".to_string());
    }
    Ok(())
}

#[allow(clippy::redundant_closure_call)]
fn test_lanes(lanes: usize, scenario: Scenario) -> Result<(), String> {
    if !(2..=super::POOL_WORKERS).contains(&lanes) {
        return Err(format!("invalid lane count {lanes}"));
    }
    let holder = lanes - 1;
    let session = Arc::new(DispatchSession::default());
    let Some(held_group) = session.create_group(0x4b30_i32 + lanes as i32) else {
        return Err("create_group failed".to_string());
    };
    let held_group = Arc::new(held_group);
    let free_group = if scenario == Scenario::PausedMemory {
        let Some(group) = session.create_group(0x4b40_i32 + lanes as i32) else {
            let _ = held_group.close();
            return Err("create free group failed".to_string());
        };
        Some(Arc::new(group))
    } else {
        None
    };
    let free_group_ref: &DispatchGroup = match free_group.as_deref() {
        Some(group) => group,
        None => held_group.as_ref(),
    };
    let tasks = admit_tasks(&held_group, free_group_ref, lanes, holder).inspect_err(|_| {
        let _ = held_group.close();
        if let Some(group) = &free_group {
            let _ = group.close();
        }
    })?;
    let mut pool_opt: Option<Arc<Pool>> = None;
    let mut join_failed = false;
    let mut shared_opt: Option<Arc<Shared>> = None;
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
            scenario,
            pause_group: (scenario == Scenario::PausedMemory).then(|| Arc::clone(&held_group)),
            holder_entered: AtomicU32::new(0),
            holder_ticket: OnceLock::new(),
            interrupt_receipt: OnceLock::new(),
            pause: Mutex::new(None),
            pause_generation: OnceLock::new(),
            sentinel: OnceLock::new(),
            free_done: AtomicU32::new(0),
            abort: AtomicU32::new(0),
        });
        shared_opt = Some(Arc::clone(&shared));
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
        if scenario == Scenario::PausedMemory {
            validate_memory_pause(&shared, holder)?;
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
    if let Some(shared) = shared_opt.take() {
        let pending = pause_guard(&shared).take();
        drop(pending);
        if let Some(sentinel) = shared.sentinel.get() {
            let _ = sentinel.close();
        }
    }
    close_tasks(&tasks);
    let held_closed = held_group.close() && !held_group.close();
    let free_closed = free_group
        .as_ref()
        .is_none_or(|group| group.close() && !group.close());
    outcome?;
    if !held_closed {
        return Err("main group close mismatch".to_string());
    }
    if !free_closed {
        return Err("free group close mismatch".to_string());
    }
    Ok(())
}

pub(super) fn run() -> Result<(), String> {
    for lanes in LANE_COUNTS {
        test_lanes(lanes, Scenario::SingleGroup)?;
        test_lanes(lanes, Scenario::PausedMemory)?;
    }
    println!("[b30] browser rust dispatch ok lanes=2,4 workers=distinct held_lane=highest free_callbacks=2 generations=unique pre_park_wake=rejected park_wake=once exit_wake=rejected pool_completions=exact");
    println!("[b31] browser directed interrupt ok lanes=2,4 target=held reasons=debug+preempt receipts=ascending retired=after_exit own_sets=empty");
    println!("[b32] browser rust mm pause ok lanes=2,4 target=held second_pause=rejected sentinel=blocked_then_once held=invalidate+debug+preempt peer_clean=yes drained=after_exit single=no_invalidate");
    Ok(())
}
