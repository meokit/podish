// Probe-only Browser controlled host-service checks; compiled only with browser-smp-probe.
use fiberish_kernel::resident::{
    DispatchSession, DispatchTask, Disposition, ReadySpec, RunTicket, ServiceTicket,
};
use std::cell::Cell;
use std::sync::atomic::{
    AtomicU32,
    Ordering::{Acquire, Release},
};
use std::sync::{Arc, OnceLock};
use std::thread::{JoinHandle, ThreadId};

const LANE_COUNTS: [usize; 2] = [2, 4];
const FILLER_COUNT: usize = 15;
const FILLER_RESULT: i64 = 0x6000;
const NOW: i64 = 1000;
const A_SUBMITTED: u32 = 1;
const A_STARTED: u32 = 2;
const SEC_RELEASED: u32 = 3;
const A_RELEASED: u32 = 4;

type LaneResult = Result<(ThreadId, u32), String>;
type Join = JoinHandle<LaneResult>;

#[derive(Clone, Copy)]
struct TaskSpec {
    lane: usize,
    tid: i32,
    engine: u64,
    payload: u64,
    result: i64,
}

const TASK_A: TaskSpec = TaskSpec {
    lane: 0,
    tid: 0x6100,
    engine: 0x7100,
    payload: 0x4141_0001,
    result: 0x5151,
};

fn secondary(lane: usize) -> TaskSpec {
    TaskSpec {
        lane,
        tid: 0x6200 + lane as i32,
        engine: 0x7200 + lane as u64,
        payload: 0x1000 + lane as u64,
        result: 0x2000 + lane as i64,
    }
}

fn independent(lane: usize) -> TaskSpec {
    TaskSpec {
        lane,
        tid: 0x6400 + lane as i32,
        engine: 0x7400 + lane as u64,
        payload: 0,
        result: 0,
    }
}

struct Shared {
    session: DispatchSession,
    lanes: usize,
    saturated: bool,
    owner: ThreadId,
    abort: AtomicU32,
    stage: AtomicU32,
    sec_submitted: AtomicU32,
    sec_exited: AtomicU32,
    a_ticket: OnceLock<ServiceTicket>,
    sec_tickets: Vec<OnceLock<ServiceTicket>>,
}

impl Shared {
    fn new(lanes: usize, saturated: bool) -> Self {
        Self {
            session: DispatchSession::default(),
            lanes,
            saturated,
            owner: std::thread::current().id(),
            abort: AtomicU32::new(0),
            stage: AtomicU32::new(0),
            sec_submitted: AtomicU32::new(0),
            sec_exited: AtomicU32::new(0),
            a_ticket: OnceLock::new(),
            sec_tickets: (0..lanes).map(|_| OnceLock::new()).collect(),
        }
    }
}

fn wait_for(s: &Shared, mut ready: impl FnMut() -> bool, what: &str) -> Result<(), String> {
    super::wait_until(|| s.abort.load(Acquire) != 0 || ready(), 15000, what)?;
    if s.abort.load(Acquire) != 0 {
        return Err(format!("aborted waiting for {what}"));
    }
    Ok(())
}

fn await_stage(s: &Shared, stage: u32, what: &str) -> Result<(), String> {
    wait_for(s, || s.stage.load(Acquire) >= stage, what)
}

fn verify(s: &Shared, run: RunTicket, spec: TaskSpec, worker: ThreadId) -> Result<(), String> {
    let current = std::thread::current().id();
    if current != worker || current == s.owner {
        return Err(format!("lane {}: wrong thread", spec.lane));
    }
    if (run.lane(), run.tid(), run.engine()) != (spec.lane as u32, spec.tid, spec.engine) {
        return Err(format!("lane {}: wrong run", spec.lane));
    }
    if !s.session.interrupts(run).is_some_and(|set| set.is_empty()) {
        return Err(format!("lane {}: interrupt", spec.lane));
    }
    Ok(())
}

fn run_one(
    s: &Shared,
    lane: u32,
    mut step: impl FnMut(RunTicket) -> Result<Disposition, String>,
) -> Result<u32, String> {
    let mut failure = None;
    let count = s.session.run_ready(
        lane,
        1,
        || NOW,
        |run| match step(run) {
            Ok(disposition) => disposition,
            Err(error) => {
                failure.get_or_insert(error);
                Disposition::Exit
            }
        },
    );
    if let Some(error) = failure {
        return Err(error);
    }
    if count != 1 {
        return Err(format!("lane {lane}: ran {count}"));
    }
    Ok(count)
}

fn prefill(s: &Shared) -> Result<Vec<ServiceTicket>, String> {
    let group = s
        .session
        .create_group(0x63F0 + s.lanes as i32)
        .ok_or("create prefill group failed")?;
    let mut tickets = Vec::with_capacity(FILLER_COUNT);
    for i in 0..FILLER_COUNT {
        let tid = 0x6300 + i as i32;
        let engine = 0x7300 + i as u64;
        let payload = 0xF000 + i as u64;
        let Some(_task) = group.admit(
            tid,
            engine,
            ReadySpec {
                allowed: 1,
                rank: 100,
                since: NOW,
                order: i as i64,
            },
        ) else {
            let _ = group.close();
            return Err(format!("admit filler {i} failed"));
        };
        let mut fresh = None;
        let submitted = run_one(s, 0, |run| {
            if (run.lane(), run.tid(), run.engine()) != (0, tid, engine) {
                return Err(format!("filler {i}: wrong run"));
            }
            fresh = Some(
                s.session
                    .submit_service(run, payload)
                    .map_err(|code| format!("filler {i}: submit {code}"))?,
            );
            Ok(Disposition::Park)
        });
        if let Err(error) = submitted {
            let _ = group.close();
            return Err(error);
        }
        let Some(ticket) = fresh else {
            let _ = group.close();
            return Err(format!("filler {i}: missing ticket"));
        };
        if s.session.start_service() != Some((ticket, payload))
            || s.session.start_service().is_some()
        {
            let _ = group.close();
            return Err(format!("filler {i}: start mismatch"));
        }
        tickets.push(ticket);
    }
    if !group.close() {
        return Err("prefill group close failed".to_string());
    }
    Ok(tickets)
}

fn start_secondary(
    s: &Shared,
    started: &mut Vec<(ServiceTicket, usize)>,
    what: &str,
) -> Result<(), String> {
    let Some((ticket, payload)) = s.session.start_service() else {
        return Err(format!("missing {what}"));
    };
    let lane = payload
        .checked_sub(0x1000)
        .and_then(|value| usize::try_from(value).ok())
        .filter(|&lane| lane < s.lanes)
        .ok_or_else(|| format!("bad secondary payload {payload:#x}"))?;
    let expected = s.sec_tickets[lane]
        .get()
        .copied()
        .ok_or_else(|| format!("lane {lane}: missing ticket"))?;
    if ticket != expected || started.iter().any(|&(seen, _)| seen == ticket) {
        return Err(format!("lane {lane}: ticket mismatch"));
    }
    started.push((ticket, lane));
    Ok(())
}

fn submit(
    s: &Shared,
    run: RunTicket,
    spec: TaskSpec,
    worker: ThreadId,
    slot: &OnceLock<ServiceTicket>,
) -> Result<Disposition, String> {
    verify(s, run, spec, worker)?;
    let ticket = s
        .session
        .submit_service(run, spec.payload)
        .map_err(|code| format!("lane {}: submit {code}", spec.lane))?;
    slot.set(ticket)
        .map_err(|_| format!("lane {}: duplicate ticket", spec.lane))?;
    Ok(Disposition::Park)
}

fn take(
    s: &Shared,
    run: RunTicket,
    spec: TaskSpec,
    worker: ThreadId,
    ticket: ServiceTicket,
) -> Result<Disposition, String> {
    verify(s, run, spec, worker)?;
    if s.session.take_service_result(run) != Some((ticket, spec.result)) {
        return Err(format!("lane {}: result mismatch", spec.lane));
    }
    if s.session.take_service_result(run).is_some() {
        return Err(format!("lane {}: duplicate result", spec.lane));
    }
    Ok(Disposition::Exit)
}

fn worker_body(s: &Shared, thread: ThreadId, lane: usize) -> Result<u32, String> {
    if thread == s.owner {
        return Err("worker ran on owner thread".to_string());
    }
    let mut runs = 0;
    if lane == 0 {
        runs += run_one(s, 0, |run| submit(s, run, TASK_A, thread, &s.a_ticket))?;
        s.stage.store(A_SUBMITTED, Release);
    }
    await_stage(s, A_STARTED, "A started")?;
    let spec = secondary(lane);
    if s.saturated {
        runs += run_one(s, lane as u32, |run| {
            verify(s, run, spec, thread)?;
            if s.session.submit_service(run, spec.payload) != Err(-11) {
                return Err(format!("lane {lane}: saturation not rejected"));
            }
            let ticket = s
                .session
                .submit_service_or_wait(run, spec.payload)
                .map_err(|code| format!("lane {lane}: wait {code}"))?;
            s.sec_tickets[lane]
                .set(ticket)
                .map_err(|_| format!("lane {lane}: duplicate ticket"))?;
            if s.session.submit_service(run, spec.payload) != Err(-16)
                || s.session.submit_service_or_wait(run, spec.payload) != Err(-16)
            {
                return Err(format!("lane {lane}: duplicate accepted"));
            }
            Ok(Disposition::Requeue)
        })?;
        let independent_spec = independent(lane);
        runs += run_one(s, lane as u32, |run| {
            verify(s, run, independent_spec, thread)?;
            Ok(Disposition::Exit)
        })?;
    } else {
        runs += run_one(s, lane as u32, |run| {
            submit(s, run, spec, thread, &s.sec_tickets[lane])
        })?;
    }
    s.sec_submitted.fetch_add(1, Release);
    await_stage(s, SEC_RELEASED, "secondary release")?;
    let ticket = s.sec_tickets[lane]
        .get()
        .copied()
        .ok_or_else(|| format!("lane {lane}: missing ticket"))?;
    runs += run_one(s, lane as u32, |run| take(s, run, spec, thread, ticket))?;
    s.sec_exited.fetch_add(1, Release);
    if lane == 0 {
        await_stage(s, A_RELEASED, "A release")?;
        let a = s.a_ticket.get().copied().ok_or("missing A ticket")?;
        runs += run_one(s, 0, |run| take(s, run, TASK_A, thread, a))?;
    }
    Ok(runs)
}

fn worker_thread(s: Arc<Shared>, lane: usize) -> LaneResult {
    let thread = std::thread::current().id();
    match worker_body(s.as_ref(), thread, lane) {
        Ok(runs) => Ok((thread, runs)),
        Err(error) => {
            s.abort.store(1, Release);
            Err(error)
        }
    }
}

fn expect_no_ready(session: &DispatchSession, lane: u32, what: &str) -> Result<(), String> {
    let ran = Cell::new(false);
    let count = session.run_ready(
        lane,
        1,
        || NOW,
        |_| {
            ran.set(true);
            Disposition::Exit
        },
    );
    if count != 0 || ran.get() {
        return Err(format!("{what}: unexpected dispatch {count}"));
    }
    Ok(())
}

fn complete_once(
    session: &DispatchSession,
    ticket: ServiceTicket,
    result: i64,
    what: &str,
) -> Result<(), String> {
    if !session.complete_service(ticket, result, NOW) {
        return Err(format!("{what}: rejected"));
    }
    if session.complete_service(ticket, result + 1, NOW) {
        return Err(format!("{what}: duplicate accepted"));
    }
    Ok(())
}

fn owner_flow(s: &Shared, fillers: &[ServiceTicket]) -> Result<(), String> {
    let session = &s.session;
    wait_for(s, || s.stage.load(Acquire) >= A_SUBMITTED, "A submit")?;
    let a_ticket = s.a_ticket.get().copied().ok_or("missing A ticket")?;
    let Some((started, payload)) = session.start_service() else {
        return Err("A not queued".to_string());
    };
    if started != a_ticket || payload != TASK_A.payload {
        return Err("A start mismatch".to_string());
    }
    if session.start_service().is_some() {
        return Err("extra queued request".to_string());
    }
    s.stage.store(A_STARTED, Release);

    wait_for(
        s,
        || s.sec_submitted.load(Acquire) == s.lanes as u32,
        "secondary submit",
    )?;
    let mut started_sec = Vec::with_capacity(s.lanes);
    if s.saturated {
        for lane in 0..s.lanes {
            expect_no_ready(session, lane as u32, "saturated ready")?;
        }
        if session.start_service().is_some() {
            return Err("startable waiting secondary".to_string());
        }
        for lane in 0..s.lanes {
            let ticket = s.sec_tickets[lane]
                .get()
                .copied()
                .ok_or_else(|| format!("lane {lane}: missing ticket"))?;
            if session.complete_service(ticket, secondary(lane).result, NOW) {
                return Err(format!("lane {lane}: waiting secondary completed"));
            }
        }
        if fillers.len() != FILLER_COUNT {
            return Err(format!("fillers: {}", fillers.len()));
        }
        for filler in &fillers[..s.lanes] {
            complete_once(session, *filler, FILLER_RESULT, "detached filler")?;
            start_secondary(s, &mut started_sec, "promoted secondary request")?;
            if session.start_service().is_some() {
                return Err("extra promoted secondary request".to_string());
            }
        }
    } else {
        for _ in 0..s.lanes {
            start_secondary(s, &mut started_sec, "secondary request")?;
        }
        if session.start_service().is_some() {
            return Err("extra secondary request".to_string());
        }
    }
    for (ticket, lane) in started_sec.into_iter().rev() {
        complete_once(
            session,
            ticket,
            secondary(lane).result,
            &format!("lane {lane}"),
        )?;
    }
    s.stage.store(SEC_RELEASED, Release);
    wait_for(
        s,
        || s.sec_exited.load(Acquire) == s.lanes as u32,
        "secondary exit",
    )?;
    expect_no_ready(session, 0, "A while withheld")?;
    if s.saturated {
        for filler in &fillers[s.lanes..] {
            complete_once(session, *filler, FILLER_RESULT, "detached filler")?;
        }
        if session.start_service().is_some() {
            return Err("drained filler request queued".to_string());
        }
        expect_no_ready(session, 0, "A while withheld after drain")?;
    }
    complete_once(session, a_ticket, TASK_A.result, "A")?;
    s.stage.store(A_RELEASED, Release);
    Ok(())
}

fn join_validate(handles: Vec<Join>, lanes: usize, saturated: bool) -> Result<(), String> {
    let owner = std::thread::current().id();
    let mut threads = Vec::with_capacity(lanes);
    let mut failure = None;
    for (lane, handle) in handles.into_iter().enumerate() {
        let result = match handle.join() {
            Ok(result) => result,
            Err(_) => {
                failure.get_or_insert_with(|| format!("lane {lane}: panic"));
                continue;
            }
        };
        match result {
            Ok((thread, runs)) => {
                let expected = match (lane == 0, saturated) {
                    (true, true) => 5,
                    (false, true) => 3,
                    (true, false) => 4,
                    (false, false) => 2,
                };
                if thread == owner || threads.contains(&thread) || runs != expected {
                    failure.get_or_insert_with(|| format!("lane {lane}: bad worker runs={runs}"));
                } else {
                    threads.push(thread);
                }
            }
            Err(error) => {
                failure.get_or_insert_with(|| format!("lane {lane}: {error}"));
            }
        }
    }
    match failure {
        Some(error) => Err(error),
        None => Ok(()),
    }
}

fn test_lanes(lanes: usize, saturated: bool) -> Result<(), String> {
    if !(2..=super::POOL_WORKERS).contains(&lanes) {
        return Err(format!("invalid lane count {lanes}"));
    }
    let shared = Arc::new(Shared::new(lanes, saturated));
    let fillers = if saturated {
        prefill(shared.as_ref())?
    } else {
        Vec::new()
    };
    let Some(group) = shared.session.create_group(0x6100 + lanes as i32) else {
        return Err("create_group failed".to_string());
    };
    let admit = |tid: i32, engine: u64, lane: usize, rank: i32, order: i64| {
        group.admit(
            tid,
            engine,
            ReadySpec {
                allowed: 1u64 << lane,
                rank,
                since: NOW,
                order,
            },
        )
    };
    let mut tasks: Vec<DispatchTask> = Vec::with_capacity(lanes + 1);
    let Some(a) = admit(TASK_A.tid, TASK_A.engine, 0, 200, 0) else {
        let _ = group.close();
        return Err("admit A failed".to_string());
    };
    tasks.push(a);
    for lane in 0..lanes {
        let spec = secondary(lane);
        let Some(task) = admit(spec.tid, spec.engine, lane, 101, 1) else {
            let _ = group.close();
            return Err(format!("admit secondary lane={lane} failed"));
        };
        tasks.push(task);
        if saturated {
            let spec = independent(lane);
            let Some(task) = admit(spec.tid, spec.engine, lane, 100, 2) else {
                let _ = group.close();
                return Err(format!("admit independent lane={lane} failed"));
            };
            tasks.push(task);
        }
    }
    let mut handles = Vec::with_capacity(lanes);
    let mut spawn_error = None;
    for lane in 0..lanes {
        let state = Arc::clone(&shared);
        match std::thread::Builder::new()
            .name(format!("fk-service-{lane}"))
            .spawn(move || worker_thread(state, lane))
        {
            Ok(handle) => handles.push(handle),
            Err(error) => {
                spawn_error.get_or_insert_with(|| format!("spawn lane={lane}: {error}"));
                break;
            }
        }
    }
    let owner_result = match spawn_error {
        Some(error) => Err(error),
        None => owner_flow(shared.as_ref(), &fillers),
    };
    if owner_result.is_err() {
        shared.abort.store(1, Release);
    }
    let join_result = join_validate(handles, lanes, saturated);
    let mut outcome = match (owner_result, join_result) {
        (Ok(()), other) => other,
        (Err(owner), Ok(())) => Err(owner),
        (Err(owner), Err(worker)) => Err(if owner.starts_with("aborted waiting") {
            worker
        } else {
            owner
        }),
    };
    if outcome.is_ok() {
        for task in &tasks {
            let wake = task.wake(NOW);
            let close = task.close();
            if wake || close {
                outcome = Err(format!("exit accepted wake={wake} close={close}"));
                break;
            }
        }
        if outcome.is_ok() {
            for lane in 0..lanes {
                if let Err(error) = expect_no_ready(&shared.session, lane as u32, "post-exit ready")
                {
                    outcome = Err(error);
                    break;
                }
            }
        }
    }
    let closed = group.close() && !group.close();
    outcome?;
    if !closed {
        return Err("group close mismatch".to_string());
    }
    Ok(())
}

pub(super) fn run() -> Result<(), String> {
    for lanes in LANE_COUNTS {
        test_lanes(lanes, false)?;
        test_lanes(lanes, true)?;
    }
    println!("[b33] browser rust service ok lanes=2,4 workers=distinct pinned=all a=withheld secondary=reverse duplicates=rejected results=unique_once a=blocked_until_reply lane0=stable");
    println!("[b33] browser rust service credit ok lanes=2,4 prefill=15 detached=15 waiting=blocked independent=exit promoted=matched replies=reverse results=unique_once a=withheld_last drained=exact duplicates=rejected");
    Ok(())
}
