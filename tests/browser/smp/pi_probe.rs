// Probe-only Browser controlled PI futex checks; compiled only with browser-smp-probe.
use fiberish_kernel::resident::{
    DispatchGroup, DispatchPiFutex, DispatchSession, DispatchTask, Disposition, PiLock, ReadySpec,
    RunTicket,
};
use std::sync::atomic::{
    AtomicI64, AtomicU32,
    Ordering::{Acquire, Release},
};
use std::sync::Arc;
use std::thread::{JoinHandle, ThreadId};

type Res<T> = Result<T, String>;
type WorkerResult = Res<ThreadId>;
type Join = JoinHandle<WorkerResult>;

const NOW: i64 = 1000;
const TGID: i32 = 0x6900;
const H: (i32, u64) = (0x6901, 0x7901);
const W: (i32, u64) = (0x6902, 0x7902);
const I: (i32, u64) = (0x6903, 0x7903);
const M: (i32, u64) = (0x6904, 0x7904);
const L: (i32, u64) = (0x6905, 0x7905);
const OWNER_DIED: u32 = 0x4000_0000;
const WAITERS: u32 = 0x8000_0000;
const LOW_LOCKED: u32 = 1;
const WAITERS_ARMED: u32 = 2;
const LANE0_DONE: u32 = 3;

fn check(ok: bool, what: &str) -> Res<()> {
    ok.then_some(()).ok_or_else(|| what.to_string())
}

fn owner_word((tid, _): (i32, u64)) -> u32 {
    (tid as u32) & !(OWNER_DIED | WAITERS)
}

struct Shared {
    session: DispatchSession,
    futex: DispatchPiFutex,
    h: DispatchTask,
    w: DispatchTask,
    i: DispatchTask,
    m: DispatchTask,
    l: DispatchTask,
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
    check(current == me && current != s.owner && same, "callback run")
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
    rank_is(&s.w, 70, "w base")?;
    rank_is(&s.i, 20, "i base")?;
    await_stage(s, LOW_LOCKED, "l locked")?;
    let mut h_ticket = None;
    let h_prior = run_one(s, 1, me, H, |run| {
        let ticket = match s.futex.lock(run) {
            Ok(PiLock::Waiting(ticket)) => ticket,
            other => return Err(format!("h lock: {other:?}")),
        };
        h_ticket = Some(ticket);
        check(s.futex.word() == owner_word(L) | WAITERS, "h wait word")?;
        rank_is(&s.l, 120, "l inherited h")?;
        Ok(Disposition::Requeue)
    })?;
    let h_ticket = h_ticket.ok_or("h ticket")?;
    let w_prior = run_one(s, 1, me, W, |run| {
        check(
            matches!(s.futex.lock(run), Ok(PiLock::Waiting(_))),
            "w lock wait",
        )?;
        check(s.futex.word() == owner_word(L) | WAITERS, "w wait word")?;
        rank_is(&s.l, 120, "l inherited w")?;
        Ok(Disposition::Park)
    })?;
    run_one(s, 1, me, I, |_| Ok(Disposition::Exit))?;
    no_ready(s, 1, "lane1 parked waits")?;
    check(!s.h.wake(NOW) && !s.w.wake(NOW), "wait wake refused")?;
    check(s.futex.word() == owner_word(L) | WAITERS, "wait word")?;
    rank_is(&s.l, 120, "l inherited both")?;
    rank_is(&s.h, 120, "h donor")?;
    rank_is(&s.w, 70, "w donor")?;
    s.stage.store(WAITERS_ARMED, Release);
    await_stage(s, LANE0_DONE, "lane0 done")?;
    check(s.futex.word() == owner_word(H) | WAITERS, "grant word")?;
    run_one(s, 1, me, H, |run| {
        fresh(run, h_prior)?;
        check(s.futex.word() == owner_word(H) | WAITERS, "h owner word")?;
        check(!s.futex.cancel_wait(h_ticket), "cancel granted")?;
        check(s.futex.take_result(h_prior).is_none(), "stale h take")?;
        check(s.futex.take_result(w_prior).is_none(), "stale w take")?;
        check(
            matches!(s.futex.take_result(run), Some(Ok(PiLock::Acquired))),
            "h take",
        )?;
        check(s.futex.take_result(run).is_none(), "h take once")?;
        Ok(Disposition::Exit)
    })?;
    check(
        s.futex.word() == owner_word(W) | OWNER_DIED,
        "owner died word",
    )?;
    check(s.h.effective_rank().is_none(), "h retired")?;
    run_one(s, 1, me, W, |run| {
        fresh(run, w_prior)?;
        check(s.futex.word() == owner_word(W) | OWNER_DIED, "w died word")?;
        rank_is(&s.w, 70, "w granted rank")?;
        check(matches!(s.futex.unlock(run), Err(-16)), "w unread unlock")?;
        check(
            matches!(s.futex.take_result(run), Some(Ok(PiLock::OwnerDied))),
            "w take",
        )?;
        check(s.futex.take_result(run).is_none(), "w take once")?;
        check(matches!(s.futex.unlock(run), Ok(())), "w unlock")?;
        check(s.futex.word() == 0, "w clear word")?;
        Ok(Disposition::Exit)
    })?;
    no_ready(s, 1, "lane1 done")?;
    check(s.w.effective_rank().is_none(), "w retired")?;
    Ok(me)
}

fn worker0(s: &Shared) -> WorkerResult {
    let me = std::thread::current().id();
    rank_is(&s.m, 60, "m base")?;
    rank_is(&s.l, 10, "l base")?;
    let m_prior = run_one(s, 0, me, M, |_| {
        rank_is(&s.m, 60, "m park rank")?;
        Ok(Disposition::Park)
    })?;
    let l_prior = run_one(s, 0, me, L, |run| {
        rank_is(&s.l, 10, "l lock rank")?;
        check(s.futex.word() == 0, "l initial word")?;
        check(matches!(s.futex.lock(run), Ok(PiLock::Acquired)), "l lock")?;
        check(s.futex.word() == owner_word(L), "l word")?;
        Ok(Disposition::Requeue)
    })?;
    // Publish only after the lock callback retired and its Requeue is visible.
    s.stage.store(LOW_LOCKED, Release);
    await_stage(s, WAITERS_ARMED, "waiters armed")?;
    check(s.m.wake(NOW), "wake m")?;
    let l_unlocked = run_one(s, 0, me, L, |run| {
        fresh(run, l_prior)?;
        rank_is(&s.l, 120, "l inherited run")?;
        check(s.futex.word() == owner_word(L) | WAITERS, "l held word")?;
        check(matches!(s.futex.unlock(run), Ok(())), "l unlock")?;
        rank_is(&s.l, 10, "l restored")?;
        check(s.futex.word() == owner_word(H) | WAITERS, "l grant word")?;
        Ok(Disposition::Requeue)
    })?;
    run_one(s, 0, me, M, |run| {
        fresh(run, m_prior)?;
        rank_is(&s.m, 60, "m next")?;
        Ok(Disposition::Exit)
    })?;
    run_one(s, 0, me, L, |run| {
        fresh(run, l_unlocked)?;
        rank_is(&s.l, 10, "l restored run")?;
        Ok(Disposition::Exit)
    })?;
    no_ready(s, 0, "lane0 done")?;
    check(
        s.futex.word() == owner_word(H) | WAITERS,
        "lane0 grant word",
    )?;
    s.stage.store(LANE0_DONE, Release);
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
    let clock = Arc::new(AtomicI64::new(NOW));
    let futex = session.create_pi_futex(clock).ok_or("pi futex")?;
    let group = session.create_group(TGID).ok_or("group")?;
    let h = admit(&group, H, (0b10, 120, 0))?;
    let w = admit(&group, W, (0b10, 70, 1))?;
    let i = admit(&group, I, (0b10, 20, 2))?;
    let m = admit(&group, M, (0b01, 60, 0))?;
    let l = admit(&group, L, (0b01, 10, 1))?;
    let shared = Arc::new(Shared {
        session,
        futex,
        h,
        w,
        i,
        m,
        l,
        owner: std::thread::current().id(),
        abort: AtomicU32::new(0),
        stage: AtomicU32::new(0),
    });
    let validate = || -> Res<()> {
        check(shared.futex.word() == 0, "lock word zero")?;
        for (name, task) in [
            ("h", &shared.h),
            ("w", &shared.w),
            ("i", &shared.i),
            ("m", &shared.m),
            ("l", &shared.l),
        ] {
            check(!task.wake(NOW) && !task.close(), name)?;
            check(task.effective_rank().is_none(), name)?;
        }
        let idle = shared.session.start_service().is_none();
        let page = shared.session.start_page_read().is_none();
        check(idle && page, "leftover work")?;
        check(group.close() && !group.close(), "group close")
    };
    let owner = std::thread::current().id();
    let mut handles: Vec<(u32, Join)> = Vec::with_capacity(2);
    let mut spawn_error = None;
    for (name, lane) in [("fk-pi-0", 0u32), ("fk-pi-1", 1u32)] {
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
    println!("[b34] browser rust PI futex ok workers=distinct ranks=10,120,10 order=low,medium,low grant=high owner_died=waiter owner_pump=none");
    Ok(())
}
