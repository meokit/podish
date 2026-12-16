// Probe-only Browser controlled deadline wait checks; compiled only with
// browser-smp-probe.
use fiberish_kernel::resident::{
    DeadlineResult, DeadlineTicket, DeadlineWait, DispatchGroup, DispatchSession, DispatchTask,
    Disposition, IdleWait, ReadySpec, RecheckBusy, RunTicket, WaitOutcome,
};
use std::sync::atomic::{
    AtomicU32,
    Ordering::{Acquire, Release},
};
use std::sync::{Arc, OnceLock};
use std::thread::{JoinHandle, ThreadId};

type Res<T> = Result<T, String>;
type WorkerResult = Res<ThreadId>;
type Join = JoinHandle<WorkerResult>;

const NOW: i64 = 1000;
const TGID: i32 = 0x6a00;
const A: (i32, u64) = (0x6a01, 0x7a01);
const B: (i32, u64) = (0x6a02, 0x7a02);
const I: (i32, u64) = (0x6a03, 0x7a03);
const LANE: u32 = 0;
const UNRELATED_LANE: u32 = 1;
const MASK: u64 = 0b01;
const RANK_A: i32 = 120;
const RANK_B: i32 = 80;
const RANK_I: i32 = 10;

const STAGE_A_PARKED: u32 = 1;
const STAGE_WAIT90_READY: u32 = 2;
const STAGE_LANE0_IDLE: u32 = 3;
const STAGE_QUIET_29: u32 = 4;
const STAGE_LANE0_QUIET: u32 = 5;
const STAGE_ADVANCED_30: u32 = 6;
const STAGE_B_EXITED_IDLE: u32 = 7;
const STAGE_CANCELLED: u32 = 8;
const STAGE_DONE: u32 = 9;

fn check(ok: bool, what: &str) -> Res<()> {
    ok.then_some(()).ok_or_else(|| what.to_string())
}

struct Shared {
    session: DispatchSession,
    a: DispatchTask,
    b: DispatchTask,
    i: DispatchTask,
    a_ticket: OnceLock<DeadlineTicket>,
    owner: ThreadId,
    abort: AtomicU32,
    stage: AtomicU32,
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
    check(current == me && current != s.owner && same, "callback run")?;
    check(run.epoch() != 0 && run.generation() != 0, "callback ticket")
}

fn fresh(run: RunTicket, prior: RunTicket) -> Res<()> {
    let ok = run.epoch() == prior.epoch()
        && run.generation() != prior.generation()
        && run.lane() == prior.lane()
        && run.engine() == prior.engine();
    check(ok, "fresh generation")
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
    Ok(ticket)
}

fn no_ready(s: &Shared, lane: u32, what: &str) -> Res<()> {
    let stray = s.session.run_ready(lane, 1, || NOW, |_| Disposition::Exit);
    check(stray == 0, what)
}

fn recheck(
    mut attempt: impl FnMut() -> Result<Option<WaitOutcome>, RecheckBusy>,
    what: &str,
) -> Res<Option<WaitOutcome>> {
    for _ in 0..100_000 {
        match attempt() {
            Ok(outcome) => return Ok(outcome),
            Err(RecheckBusy) => std::thread::yield_now(),
        }
    }
    Err(format!("{what}: recheck busy"))
}

fn quiet_deadline(wait: &DeadlineWait, what: &str) -> Res<()> {
    check(recheck(|| wait.recheck(), what)?.is_none(), what)
}

fn quiet_idle(wait: &IdleWait, what: &str) -> Res<()> {
    check(recheck(|| wait.recheck(), what)?.is_none(), what)
}

fn notified_deadline(wait: &DeadlineWait, what: &str) -> Res<()> {
    check(
        recheck(|| wait.recheck(), what)? == Some(WaitOutcome::Notified),
        what,
    )
}

fn notified_idle(wait: &IdleWait, what: &str) -> Res<()> {
    check(
        recheck(|| wait.recheck(), what)? == Some(WaitOutcome::Notified),
        what,
    )
}

fn worker0(s: &Shared) -> WorkerResult {
    let me = std::thread::current().id();
    let mut a_ticket = None;
    let a_prior = run_one(s, LANE, me, A, |run| {
        let ticket = s
            .session
            .arm_deadline(run, 90)
            .map_err(|error| format!("a arm: {error}"))?;
        check(s.session.next_deadline() == Some(90), "a deadline queued")?;
        a_ticket = Some(ticket);
        Ok(Disposition::Requeue)
    })?;
    let a_ticket = a_ticket.ok_or_else(|| "a ticket missing".to_string())?;
    s.a_ticket
        .set(a_ticket)
        .map_err(|_| "a ticket recorded twice".to_string())?;
    s.stage.store(STAGE_A_PARKED, Release);
    await_stage(s, STAGE_WAIT90_READY, "worker1 deadline wait 90")?;

    let mut b_ticket = None;
    let b_prior = run_one(s, LANE, me, B, |run| {
        let ticket = s
            .session
            .arm_deadline(run, 30)
            .map_err(|error| format!("b arm: {error}"))?;
        check(
            s.session.next_deadline() == Some(30),
            "b deadline queued earlier",
        )?;
        b_ticket = Some(ticket);
        Ok(Disposition::Park)
    })?;
    let b_ticket = b_ticket.ok_or_else(|| "b ticket missing".to_string())?;
    run_one(s, LANE, me, I, |_| Ok(Disposition::Exit))?;
    no_ready(s, LANE, "a and b parked before idle")?;
    let lane0 = s
        .session
        .arm_idle(LANE, NOW)
        .ok_or_else(|| "lane0 idle arm".to_string())?;
    quiet_idle(&lane0, "lane0 idle quiet before 29")?;
    s.stage.store(STAGE_LANE0_IDLE, Release);
    await_stage(s, STAGE_QUIET_29, "advance 29 quiet")?;
    quiet_idle(&lane0, "lane0 idle still quiet at 29")?;
    s.stage.store(STAGE_LANE0_QUIET, Release);
    await_stage(s, STAGE_ADVANCED_30, "advance 30")?;
    notified_idle(&lane0, "lane0 idle notified at 30")?;
    drop(lane0);

    run_one(s, LANE, me, B, |run| {
        fresh(run, b_prior)?;
        check(
            s.session.take_deadline(b_prior).is_none(),
            "b stale run take",
        )?;
        check(
            s.session.take_deadline(a_prior).is_none(),
            "a stale run take",
        )?;
        check(
            s.session.take_deadline(run) == Some((b_ticket, DeadlineResult::Expired)),
            "b expired once",
        )?;
        check(s.session.take_deadline(run).is_none(), "b take twice")?;
        Ok(Disposition::Exit)
    })?;
    no_ready(s, LANE, "a still asleep despite b expiry")?;
    let lane0 = s
        .session
        .arm_idle(LANE, NOW)
        .ok_or_else(|| "lane0 idle rearm".to_string())?;
    quiet_idle(&lane0, "lane0 idle quiet before cancel")?;
    s.stage.store(STAGE_B_EXITED_IDLE, Release);
    await_stage(s, STAGE_CANCELLED, "cancel a")?;
    notified_idle(&lane0, "lane0 idle notified by cancel")?;
    drop(lane0);

    run_one(s, LANE, me, A, |run| {
        fresh(run, a_prior)?;
        check(
            s.session.take_deadline(a_prior).is_none(),
            "a stale run take",
        )?;
        check(
            s.session.take_deadline(run) == Some((a_ticket, DeadlineResult::Cancelled)),
            "a cancelled once",
        )?;
        check(s.session.take_deadline(run).is_none(), "a take twice")?;
        check(s.session.next_deadline().is_none(), "no pending deadline")?;
        Ok(Disposition::Exit)
    })?;
    no_ready(s, LANE, "lane0 clean")?;
    s.stage.store(STAGE_DONE, Release);
    Ok(me)
}

fn worker1(s: &Shared) -> WorkerResult {
    let me = std::thread::current().id();
    await_stage(s, STAGE_A_PARKED, "a parked")?;
    let wait90 = s
        .session
        .arm_deadline_wait()
        .ok_or_else(|| "deadline wait 90 arm".to_string())?;
    check(wait90.deadline() == Some(90), "deadline snapshot 90")?;
    check(
        s.session.arm_deadline_wait().is_none(),
        "deadline wait exclusive",
    )?;
    quiet_deadline(&wait90, "deadline wait quiet at 90")?;
    s.stage.store(STAGE_WAIT90_READY, Release);

    await_stage(s, STAGE_LANE0_IDLE, "lane0 idle")?;
    notified_deadline(&wait90, "earlier minimum notified")?;
    check(
        s.session.arm_deadline_wait().is_none(),
        "notified wait still occupied",
    )?;
    check(
        wait90.deadline() == Some(90),
        "snapshot unchanged after notify",
    )?;
    drop(wait90);
    let wait30 = s
        .session
        .arm_deadline_wait()
        .ok_or_else(|| "deadline wait 30 arm".to_string())?;
    check(wait30.deadline() == Some(30), "deadline snapshot 30")?;
    quiet_deadline(&wait30, "deadline wait quiet at 30")?;
    let lane1 = s
        .session
        .arm_idle(UNRELATED_LANE, NOW)
        .ok_or_else(|| "lane1 idle arm".to_string())?;
    quiet_idle(&lane1, "unrelated lane1 quiet armed")?;

    check(s.session.advance_deadlines(29) == 0, "advance 29 zero")?;
    check(
        s.session.next_deadline() == Some(30),
        "minimum still 30 after 29",
    )?;
    quiet_deadline(&wait30, "deadline wait quiet after 29")?;
    quiet_idle(&lane1, "lane1 quiet after 29")?;
    s.stage.store(STAGE_QUIET_29, Release);
    await_stage(s, STAGE_LANE0_QUIET, "worker0 lane0 quiet at 29")?;

    check(
        s.session.advance_deadlines(30) == 1,
        "advance 30 expired one",
    )?;
    check(s.session.next_deadline() == Some(90), "minimum 90 after 30")?;
    notified_deadline(&wait30, "consumer notified at 30")?;
    quiet_idle(&lane1, "lane1 quiet after 30")?;
    s.stage.store(STAGE_ADVANCED_30, Release);

    await_stage(s, STAGE_B_EXITED_IDLE, "worker0 b exited idle")?;
    drop(wait30);
    let wait90b = s
        .session
        .arm_deadline_wait()
        .ok_or_else(|| "deadline wait 90 rearm".to_string())?;
    check(wait90b.deadline() == Some(90), "new 90 snapshot")?;
    quiet_deadline(&wait90b, "new 90 registration quiet")?;

    let a_ticket = *s
        .a_ticket
        .get()
        .ok_or_else(|| "a ticket missing".to_string())?;
    check(s.session.cancel_deadline(a_ticket, 31), "a cancel")?;
    check(
        !s.session.cancel_deadline(a_ticket, 31),
        "duplicate a cancel",
    )?;
    check(
        s.session.next_deadline().is_none(),
        "next deadline none after cancel",
    )?;
    notified_deadline(&wait90b, "new 90 registration notified")?;
    check(wait90b.deadline() == Some(90), "new 90 snapshot unchanged")?;
    check(s.session.advance_deadlines(90) == 0, "advance 90 zero")?;
    quiet_idle(&lane1, "lane1 quiet after cancel")?;
    s.stage.store(STAGE_CANCELLED, Release);

    await_stage(s, STAGE_DONE, "worker0 done")?;
    quiet_idle(&lane1, "unrelated lane1 final quiet")?;
    drop(lane1);
    drop(wait90b);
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
    let a = admit(&group, A, (MASK, RANK_A, 0))?;
    let b = admit(&group, B, (MASK, RANK_B, 1))?;
    let i = admit(&group, I, (MASK, RANK_I, 2))?;
    let shared = Arc::new(Shared {
        session,
        a,
        b,
        i,
        a_ticket: OnceLock::new(),
        owner: std::thread::current().id(),
        abort: AtomicU32::new(0),
        stage: AtomicU32::new(0),
    });
    let validate = || -> Res<()> {
        check(shared.a_ticket.get().is_some(), "a ticket recorded")?;
        for (name, task) in [("a", &shared.a), ("b", &shared.b), ("i", &shared.i)] {
            check(!task.wake(NOW) && !task.close(), name)?;
            check(task.effective_rank().is_none(), name)?;
        }
        let service = shared.session.start_service().is_none();
        let page = shared.session.start_page_read().is_none();
        check(service && page, "leftover service")?;
        check(
            shared.session.next_deadline().is_none(),
            "leftover deadline",
        )?;
        check(group.close() && !group.close(), "group close")
    };
    let owner = shared.owner;
    let mut handles: Vec<(u32, Join)> = Vec::with_capacity(2);
    let mut spawn_error = None;
    for (name, lane) in [("fk-deadline-0", 0u32), ("fk-deadline-1", 1u32)] {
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
    println!("[b34] browser rust deadlines ok workers=distinct min=90,30,90,none expired=once cancelled=once unrelated=quiet owner_pump=none");
    Ok(())
}
