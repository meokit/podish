// Probe-only Browser priority inheritance checks; compiled only with browser-smp-probe.
use fiberish_kernel::resident::{
    DispatchGroup, DispatchSession, DispatchTask, Disposition, ReadySpec, RunTicket,
};
use std::sync::atomic::{
    AtomicU32,
    Ordering::{Acquire, Release},
};
use std::sync::{Arc, Mutex, OnceLock};
use std::thread::{JoinHandle, ThreadId};

type Res<T> = Result<T, String>;
type WorkerResult = Res<ThreadId>;
type Join = JoinHandle<WorkerResult>;

const NOW: i64 = 1000;
const TGID: i32 = 0x6800;
const H: (i32, u64) = (0x6801, 0x7801);
const B: (i32, u64) = (0x6802, 0x7802);
const M: (i32, u64) = (0x6803, 0x7803);
const L: (i32, u64) = (0x6804, 0x7804);
const PAIRED: u32 = 1;
const BASELINE: u32 = 2;
const DONATED: u32 = 3;
const BOOSTED_RUN: u32 = 4;
const WITHDRAWN: u32 = 5;
const MEDIUM_EXITED: u32 = 6;
const RELEASED: u32 = 7;

fn check(ok: bool, what: &str) -> Res<()> {
    ok.then_some(()).ok_or_else(|| what.to_string())
}

struct Shared {
    session: DispatchSession,
    h: DispatchTask,
    b: DispatchTask,
    m: DispatchTask,
    l: DispatchTask,
    owner: ThreadId,
    abort: AtomicU32,
    stage: AtomicU32,
    order: Mutex<Vec<i32>>,
    l_ticket: OnceLock<RunTicket>,
}

fn await_stage(s: &Shared, stage: u32, what: &str) -> Res<()> {
    super::wait_until(
        || s.abort.load(Acquire) != 0 || s.stage.load(Acquire) >= stage,
        15000,
        what,
    )?;
    check(s.abort.load(Acquire) == 0, "aborted")
}

fn verify(s: &Shared, run: RunTicket, lane: u32, want: (i32, u64), me: ThreadId) -> Res<()> {
    let current = std::thread::current().id();
    let same = (run.lane(), run.tid(), run.engine()) == (lane, want.0, want.1);
    check(current == me && current != s.owner && same, "callback run")
}

fn run_one(
    s: &Shared,
    lane: u32,
    me: ThreadId,
    want: (i32, u64),
    mut step: impl FnMut(RunTicket) -> Res<Disposition>,
) -> Res<RunTicket> {
    let mut failure = None;
    let mut ticket = None;
    let count = s.session.run_ready(
        lane,
        1,
        || NOW,
        |run| match verify(s, run, lane, want, me).and_then(|()| step(run)) {
            Ok(disposition) => {
                ticket = Some(run);
                disposition
            }
            Err(error) => {
                failure.get_or_insert(error);
                Disposition::Exit
            }
        },
    );
    if let Some(error) = failure {
        return Err(error);
    }
    check(count == 1, "run count")?;
    let ticket = ticket.ok_or_else(|| "missing ticket".to_string())?;
    let mut order = s.order.lock().map_err(|_| "order lock".to_string())?;
    order.push(want.0);
    Ok(ticket)
}

fn rank_is(task: &DispatchTask, want: i32, what: &str) -> Res<()> {
    match task.effective_rank() {
        Some(seen) if seen == want => Ok(()),
        other => Err(format!("{what}: {other:?} != {want}")),
    }
}

fn no_ready(s: &Shared, lane: u32, what: &str) -> Res<()> {
    let stray = s.session.run_ready(lane, 1, || NOW, |_| Disposition::Exit);
    check(stray == 0, what)
}

fn worker1(s: &Shared) -> WorkerResult {
    let me = std::thread::current().id();
    rank_is(&s.h, 120, "h base")?;
    rank_is(&s.b, 20, "b base")?;
    rank_is(&s.m, 60, "m base")?;
    rank_is(&s.l, 10, "l base")?;
    run_one(s, 1, me, H, |_| Ok(Disposition::Park))?;
    run_one(s, 1, me, B, |_| Ok(Disposition::Park))?;
    no_ready(s, 1, "lane1 parked")?;
    s.stage.store(PAIRED, Release);
    await_stage(s, BASELINE, "baseline")?;
    let b_to_l = s.b.donate_priority_to(&s.l).ok_or("b->l")?;
    let h_to_b = s.h.donate_priority_to(&s.b).ok_or("h->b")?;
    rank_is(&s.l, 120, "l boosted")?;
    rank_is(&s.b, 120, "b boosted")?;
    rank_is(&s.h, 120, "h donor")?;
    rank_is(&s.m, 60, "m unchanged")?;
    s.stage.store(DONATED, Release);
    await_stage(s, BOOSTED_RUN, "boosted run")?;
    drop(h_to_b);
    rank_is(&s.l, 20, "l partial")?;
    rank_is(&s.b, 20, "b restored")?;
    rank_is(&s.h, 120, "h kept")?;
    no_ready(s, 1, "parked stay parked")?;
    s.stage.store(WITHDRAWN, Release);
    await_stage(s, MEDIUM_EXITED, "medium exit")?;
    drop(b_to_l);
    rank_is(&s.l, 10, "l restored")?;
    rank_is(&s.b, 20, "b base again")?;
    rank_is(&s.h, 120, "h base again")?;
    check(s.b.close(), "close b")?;
    check(s.h.close(), "close h")?;
    let stale = s.b.effective_rank().is_none() && s.h.effective_rank().is_none();
    check(stale, "stale rank")?;
    check(!s.b.close() && !s.h.close(), "close once")?;
    no_ready(s, 1, "closed parked ready")?;
    s.stage.store(RELEASED, Release);
    Ok(me)
}

fn worker0(s: &Shared) -> WorkerResult {
    let me = std::thread::current().id();
    await_stage(s, PAIRED, "h b parked")?;
    run_one(s, 0, me, M, |_| {
        rank_is(&s.m, 60, "m baseline")?;
        Ok(Disposition::Requeue)
    })?;
    s.stage.store(BASELINE, Release);
    await_stage(s, DONATED, "donated")?;
    let l_run = run_one(s, 0, me, L, |_| {
        rank_is(&s.l, 120, "l runs boosted")?;
        rank_is(&s.m, 60, "m waits")?;
        Ok(Disposition::Requeue)
    })?;
    check(s.l_ticket.set(l_run).is_ok(), "one l ticket")?;
    s.stage.store(BOOSTED_RUN, Release);
    await_stage(s, WITHDRAWN, "withdrawn")?;
    run_one(s, 0, me, M, |_| {
        rank_is(&s.m, 60, "m next")?;
        rank_is(&s.l, 20, "l below m")?;
        Ok(Disposition::Exit)
    })?;
    s.stage.store(MEDIUM_EXITED, Release);
    await_stage(s, RELEASED, "released")?;
    run_one(s, 0, me, L, |run| {
        let prior = *s.l_ticket.get().ok_or("missing l ticket")?;
        let fresh = run.epoch() == prior.epoch()
            && run.generation() != prior.generation()
            && run.lane() == prior.lane()
            && run.engine() == prior.engine();
        check(fresh, "l fresh ticket")?;
        rank_is(&s.l, 10, "l restored run")?;
        Ok(Disposition::Exit)
    })?;
    Ok(me)
}

fn admit(
    group: &DispatchGroup,
    (tid, engine): (i32, u64),
    (allowed, rank, order): (u64, i32, i64),
) -> Res<DispatchTask> {
    let spec = ReadySpec {
        allowed,
        rank,
        since: NOW,
        order,
    };
    group
        .admit(tid, engine, spec)
        .ok_or_else(|| "admit".to_string())
}

fn run_probe() -> Res<()> {
    let session = DispatchSession::default();
    let group = session.create_group(TGID).ok_or("group")?;
    let h = admit(&group, H, (0b10, 120, 0))?;
    let b = admit(&group, B, (0b10, 20, 1))?;
    let m = admit(&group, M, (0b01, 60, 0))?;
    let l = admit(&group, L, (0b01, 10, 1))?;
    let shared = Arc::new(Shared {
        session,
        h,
        b,
        m,
        l,
        owner: std::thread::current().id(),
        abort: AtomicU32::new(0),
        stage: AtomicU32::new(0),
        order: Mutex::new(Vec::new()),
        l_ticket: OnceLock::new(),
    });
    let validate = || -> Res<()> {
        let order = shared.order.lock().map_err(|_| "order lock".to_string())?;
        check(
            order.as_slice() == [H.0, B.0, M.0, L.0, M.0, L.0],
            "exact sequence",
        )?;
        drop(order);
        for task in [&shared.h, &shared.b, &shared.m, &shared.l] {
            check(!task.wake(NOW) && !task.close(), "task close")?;
            check(task.effective_rank().is_none(), "task rank")?;
        }
        let idle = shared.session.start_service().is_none();
        let page = shared.session.start_page_read().is_none();
        check(idle && page, "leftover work")?;
        for lane in [0u32, 1u32] {
            let stray = shared
                .session
                .run_ready(lane, 1, || NOW, |_| Disposition::Exit);
            check(stray == 0, "ready work")?;
        }
        check(group.close() && !group.close(), "group close")
    };
    let owner = std::thread::current().id();
    let mut handles: Vec<(u32, Join)> = Vec::with_capacity(2);
    let mut spawn_error = None;
    for (name, lane) in [("fk-priority-0", 0u32), ("fk-priority-1", 1u32)] {
        let state = Arc::clone(&shared);
        let spawn = std::thread::Builder::new().name(name.to_string());
        let body = move || {
            let result = if lane == 0 {
                worker0(&state)
            } else {
                worker1(&state)
            };
            if result.is_err() {
                state.abort.store(1, Release);
            }
            result
        };
        match spawn.spawn(body) {
            Ok(handle) => handles.push((lane, handle)),
            Err(error) => {
                let _ = spawn_error.get_or_insert_with(|| format!("spawn: {error}"));
                break;
            }
        }
    }
    if spawn_error.is_some() {
        shared.abort.store(1, Release);
    }
    let mut failure = None;
    let mut workers = Vec::new();
    for (lane, handle) in handles {
        let joined = handle.join().map_err(|_| format!("lane {lane}: panic"));
        match joined {
            Ok(Ok(thread)) if thread != owner && !workers.contains(&thread) => workers.push(thread),
            Ok(Ok(_)) => {
                let _ = failure.get_or_insert(format!("lane {lane}: thread"));
            }
            Ok(Err(error)) | Err(error) => {
                let wrapped = format!("lane {lane}: {error}");
                let replace = failure
                    .as_deref()
                    .is_none_or(|seen| seen.contains("aborted") && !wrapped.contains("aborted"));
                if replace {
                    failure = Some(wrapped);
                }
            }
        }
    }
    let outcome = match (spawn_error, failure) {
        (Some(error), _) | (None, Some(error)) => Err(error),
        (None, None) if workers.len() == 2 => validate(),
        (None, None) => Err("worker count".to_string()),
    };
    if outcome.is_err() {
        let _ = group.close();
    }
    outcome
}

pub(super) fn run() -> Res<()> {
    run_probe()?;
    println!("[b34] browser rust priority ok workers=distinct donors=parked order=medium,low,medium,low ranks=10,120,20,10 owner_pump=none");
    Ok(())
}
