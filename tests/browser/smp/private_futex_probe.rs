// Probe-only Browser controlled ordinary private futex checks; compiled only
// with browser-smp-probe.
use fiberish_kernel::resident::{
    DispatchGroup, DispatchSession, DispatchTask, Disposition, FutexWait, FutexWaitTicket,
    ReadySpec, RunTicket,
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
const TGID: i32 = 0x6b00;
const A: (i32, u64) = (0x6b01, 0x7b01);
const I: (i32, u64) = (0x6b02, 0x7b02);
const P: (i32, u64) = (0x6b03, 0x7b03);
const Q: (i32, u64) = (0x6b04, 0x7b04);
const LANE: u32 = 0;
const MASK: u64 = 0b01;
const RANK_A: i32 = 120;
const RANK_I: i32 = 10;
const ADDRESS: u64 = 0x7b40_0000;
const TARGET: u64 = ADDRESS + (1u64 << 32);
const WORD: u32 = 0x1234_5678;
const MASK_EMPTY: u32 = 1;
const MASK_TIMED: u32 = 2;
const DEADLINE_90: i64 = 90;
const DEADLINE_30: i64 = 30;
const DEADLINE_120: i64 = 120;
const DEADLINE_130: i64 = 130;
const WAKE_OP_ADD1_EQ0: u32 = 0x1000_1000;

const STAGE_WAKE_REQUESTED: u32 = 1;
const STAGE_WAKE_DONE: u32 = 2;
const STAGE_LANE0_IDLE: u32 = 3;
const STAGE_TICKET_WOKEN: u32 = 4;
const STAGE_A_SECOND_PARKED: u32 = 5;
const STAGE_TIMEOUT_DONE: u32 = 6;
const STAGE_WAKE_OP_PARKED: u32 = 7;
const STAGE_WAKE_OP_DONE: u32 = 8;
const STAGE_DONE: u32 = 9;

fn check(ok: bool, what: &str) -> Res<()> {
    ok.then_some(()).ok_or_else(|| what.to_string())
}

struct Shared {
    session: DispatchSession,
    group: DispatchGroup,
    a: DispatchTask,
    i: DispatchTask,
    word: AtomicU32,
    target_word: AtomicU32,
    ticket30: OnceLock<FutexWaitTicket>,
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

fn park_wake_op_task(
    s: &Shared,
    me: ThreadId,
    want: (i32, u64),
    address: u64,
    expected: u32,
    deadline: i64,
) -> Res<(RunTicket, FutexWaitTicket)> {
    let mut ticket = None;
    let run = run_one(s, LANE, me, want, |run| {
        let mut reads = 0u32;
        let waited = s
            .group
            .wait_private_futex(run, address, expected, MASK_TIMED, Some(deadline), || {
                reads += 1;
                Some(if address == ADDRESS {
                    s.word.load(Acquire)
                } else {
                    s.target_word.load(Acquire)
                })
            })
            .map_err(|error| format!("wake op wait: {error}"))?;
        check(reads == 1, "wake op read once")?;
        match waited {
            FutexWait::Waiting(value) => {
                check(ticket.replace(value).is_none(), "wake op ticket once")?
            }
            other => return Err(format!("wake op wait: {other:?}")),
        }
        Ok(Disposition::Park)
    })?;
    let ticket = ticket.ok_or_else(|| "wake op ticket missing".to_string())?;
    Ok((run, ticket))
}

fn finish_wake_op_task(
    s: &Shared,
    me: ThreadId,
    want: (i32, u64),
    parked: RunTicket,
    ticket: FutexWaitTicket,
) -> Res<()> {
    run_one(s, LANE, me, want, |run| {
        fresh(run, parked)?;
        check(
            s.session.take_futex_result(parked).is_none(),
            "wake op stale take",
        )?;
        check(
            s.session.take_futex_result(run) == Some((ticket, Ok(()))),
            "wake op result once",
        )?;
        check(
            s.session.take_futex_result(run).is_none(),
            "wake op result twice",
        )?;
        Ok(Disposition::Exit)
    })?;
    Ok(())
}

fn worker0(s: &Shared) -> WorkerResult {
    let me = std::thread::current().id();
    let mut ticket90 = None;
    let a_first = run_one(s, LANE, me, A, |run| {
        let mut reads = 0u32;
        let mut read_error = None;
        let result = s
            .group
            .wait_private_futex(run, ADDRESS, WORD, MASK_EMPTY, None, || {
                reads += 1;
                let snapshot = s.word.load(Acquire);
                s.stage.store(STAGE_WAKE_REQUESTED, Release);
                if let Err(error) = await_stage(s, STAGE_WAKE_DONE, "worker1 empty wake") {
                    let _ = read_error.get_or_insert(error);
                }
                Some(snapshot)
            })
            .map_err(|error| format!("retry wait: {error}"))?;
        if let Some(error) = read_error {
            return Err(error);
        }
        check(reads == 1, "retry read once")?;
        check(result == FutexWait::Retry, "retry result")?;
        check(
            s.session.next_deadline().is_none(),
            "retry leaves no deadline",
        )?;
        check(
            s.session.take_futex_result(run).is_none(),
            "retry leaves no result",
        )?;

        let mut timed_reads = 0u32;
        let timed = s
            .group
            .wait_private_futex(run, ADDRESS, WORD, MASK_TIMED, Some(DEADLINE_90), || {
                timed_reads += 1;
                Some(s.word.load(Acquire))
            })
            .map_err(|error| format!("timed wait 90: {error}"))?;
        check(timed_reads == 1, "timed 90 read once")?;
        let ticket = match timed {
            FutexWait::Waiting(ticket) => ticket,
            other => return Err(format!("timed 90 wait: {other:?}")),
        };
        check(
            s.session.next_deadline() == Some(DEADLINE_90),
            "timed 90 deadline queued",
        )?;
        ticket90 = Some(ticket);
        Ok(Disposition::Requeue)
    })?;
    let ticket90 = ticket90.ok_or_else(|| "ticket 90 missing".to_string())?;
    check(!s.a.wake(NOW), "pending wait rejects wake")?;
    run_one(s, LANE, me, I, |_| Ok(Disposition::Exit))?;
    no_ready(s, LANE, "a parked after requeue")?;
    s.stage.store(STAGE_LANE0_IDLE, Release);
    await_stage(s, STAGE_TICKET_WOKEN, "worker1 matching wake")?;

    let a_second = run_one(s, LANE, me, A, |run| {
        fresh(run, a_first)?;
        check(
            s.session.take_futex_result(a_first).is_none(),
            "stale first take",
        )?;
        check(
            s.session.take_futex_result(run) == Some((ticket90, Ok(()))),
            "wake result once",
        )?;
        check(
            s.session.take_futex_result(run).is_none(),
            "wake result twice",
        )?;
        let mut reads = 0u32;
        let timed = s
            .group
            .wait_private_futex(run, ADDRESS, WORD, MASK_TIMED, Some(DEADLINE_30), || {
                reads += 1;
                Some(s.word.load(Acquire))
            })
            .map_err(|error| format!("timed wait 30: {error}"))?;
        check(reads == 1, "timed 30 read once")?;
        let ticket = match timed {
            FutexWait::Waiting(ticket) => ticket,
            other => return Err(format!("timed 30 wait: {other:?}")),
        };
        check(
            s.session.next_deadline() == Some(DEADLINE_30),
            "timed 30 deadline queued",
        )?;
        check(s.ticket30.set(ticket).is_ok(), "ticket 30 recorded once")?;
        Ok(Disposition::Park)
    })?;
    check(!s.a.wake(NOW), "parked wait rejects wake")?;
    s.stage.store(STAGE_A_SECOND_PARKED, Release);
    await_stage(s, STAGE_TIMEOUT_DONE, "worker1 timeout")?;

    run_one(s, LANE, me, A, |run| {
        fresh(run, a_second)?;
        check(
            s.session.take_futex_result(a_second).is_none(),
            "stale second take",
        )?;
        check(
            s.session.take_futex_result(a_first).is_none(),
            "stale first take after timeout",
        )?;
        let ticket30 = *s
            .ticket30
            .get()
            .ok_or_else(|| "ticket 30 missing".to_string())?;
        check(
            s.session.take_futex_result(run) == Some((ticket30, Err(-110))),
            "timeout result once",
        )?;
        check(
            s.session.take_futex_result(run).is_none(),
            "timeout result twice",
        )?;
        check(
            s.session.next_deadline().is_none(),
            "no deadline after timeout",
        )?;
        Ok(Disposition::Exit)
    })?;
    no_ready(s, LANE, "lane0 clean")?;
    let p = admit(&s.group, P, (MASK, RANK_A, 2))?;
    let q = admit(&s.group, Q, (MASK, RANK_I, 3))?;
    let (p_run, p_ticket) = park_wake_op_task(s, me, P, ADDRESS, WORD, DEADLINE_120)?;
    let (q_run, q_ticket) = park_wake_op_task(s, me, Q, TARGET, u32::MAX, DEADLINE_130)?;
    check(!p.wake(NOW) && !q.wake(NOW), "wake op parked rejects wake")?;
    check(
        s.session.next_deadline() == Some(DEADLINE_120),
        "wake op min 120",
    )?;
    no_ready(s, LANE, "wake op waiters parked")?;
    s.stage.store(STAGE_WAKE_OP_PARKED, Release);
    await_stage(s, STAGE_WAKE_OP_DONE, "worker1 wake op")?;

    check(s.target_word.load(Acquire) == 1, "wake op visible word")?;
    finish_wake_op_task(s, me, P, p_run, p_ticket)?;
    finish_wake_op_task(s, me, Q, q_run, q_ticket)?;
    no_ready(s, LANE, "wake op lane0 clean")?;
    check(
        !p.wake(NOW)
            && !p.close()
            && p.effective_rank().is_none()
            && !q.wake(NOW)
            && !q.close()
            && q.effective_rank().is_none(),
        "wake op tasks gone",
    )?;
    s.stage.store(STAGE_DONE, Release);
    Ok(me)
}

fn worker1(s: &Shared) -> WorkerResult {
    let me = std::thread::current().id();
    check(me != s.owner, "worker1 owner")?;
    await_stage(s, STAGE_WAKE_REQUESTED, "retry wake request")?;
    check(
        s.group.wake_private_futex(ADDRESS, MASK_EMPTY, 1, NOW) == Ok(0),
        "empty wake zero",
    )?;
    check(
        s.session.next_deadline().is_none(),
        "empty wake leaves no deadline",
    )?;
    s.stage.store(STAGE_WAKE_DONE, Release);

    await_stage(s, STAGE_LANE0_IDLE, "a parked and i exited")?;
    check(
        s.group.wake_private_futex(ADDRESS, MASK_EMPTY, 1, NOW) == Ok(0),
        "nonmatching wake zero",
    )?;
    check(
        s.session.next_deadline() == Some(DEADLINE_90),
        "nonmatching wake keeps 90",
    )?;
    let wrong = WORD.wrapping_add(1);
    check(
        s.group
            .requeue_private_futex(ADDRESS, TARGET, 0, 1, Some((&s.word, wrong)), NOW)
            == Err(-11),
        "compare requeue mismatch",
    )?;
    check(
        s.group.wake_private_futex(TARGET, MASK_TIMED, 1, NOW) == Ok(0),
        "mismatch target wake zero",
    )?;
    check(
        s.session.next_deadline() == Some(DEADLINE_90),
        "mismatch keeps 90",
    )?;
    check(
        s.group
            .requeue_private_futex(ADDRESS, TARGET, 0, 1, Some((&s.word, WORD)), NOW)
            == Ok(1),
        "compare requeue move one",
    )?;
    check(
        s.group.wake_private_futex(ADDRESS, MASK_TIMED, 1, NOW) == Ok(0),
        "source quiet after move",
    )?;
    check(
        s.group.wake_private_futex(TARGET, MASK_EMPTY, 1, NOW) == Ok(0),
        "nonmatching target wake zero",
    )?;
    check(
        s.session.next_deadline() == Some(DEADLINE_90),
        "target nonmatching keeps 90",
    )?;
    check(
        s.group.wake_private_futex(TARGET, MASK_TIMED, 1, NOW) == Ok(1),
        "target matching wake one",
    )?;
    check(
        s.group.wake_private_futex(TARGET, MASK_TIMED, 1, NOW) == Ok(0),
        "target duplicate wake zero",
    )?;
    check(
        s.session.next_deadline().is_none(),
        "matching wake clears deadline",
    )?;
    s.stage.store(STAGE_TICKET_WOKEN, Release);

    await_stage(s, STAGE_A_SECOND_PARKED, "a second wait parked")?;
    check(
        s.session.next_deadline() == Some(DEADLINE_30),
        "deadline 30 after retirement",
    )?;
    check(
        s.group
            .requeue_private_futex(ADDRESS, TARGET, 0, 1, None, NOW)
            == Ok(1),
        "unconditional requeue move one",
    )?;
    check(
        s.session.next_deadline() == Some(DEADLINE_30),
        "requeue keeps 30",
    )?;
    check(s.session.advance_deadlines(29) == 0, "advance 29 quiet")?;
    check(
        s.session.next_deadline() == Some(DEADLINE_30),
        "deadline 30 after 29",
    )?;
    check(
        s.session.advance_deadlines(30) == 1,
        "advance 30 expires one",
    )?;
    check(
        s.session.next_deadline().is_none(),
        "timeout removes deadline",
    )?;
    check(
        s.group.wake_private_futex(ADDRESS, MASK_TIMED, 1, NOW) == Ok(0),
        "late source wake zero",
    )?;
    check(
        s.group.wake_private_futex(TARGET, MASK_TIMED, 1, NOW) == Ok(0),
        "late target wake zero",
    )?;
    let ticket30 = *s
        .ticket30
        .get()
        .ok_or_else(|| "ticket 30 missing".to_string())?;
    check(
        !s.session.interrupt_futex(ticket30, NOW),
        "stale interrupt false",
    )?;
    check(s.session.advance_deadlines(90) == 0, "advance 90 quiet")?;
    check(s.session.next_deadline().is_none(), "no timers remaining")?;
    s.stage.store(STAGE_TIMEOUT_DONE, Release);
    await_stage(s, STAGE_WAKE_OP_PARKED, "wake op waiters parked")?;
    check(
        s.group.wake_op_private_futex(
            ADDRESS,
            TARGET,
            0,
            1,
            (&s.target_word, WAKE_OP_ADD1_EQ0),
            NOW,
        ) == Ok(0),
        "wake op old -1 false",
    )?;
    check(
        s.target_word.load(Acquire) == 0,
        "wake op target updated to 0",
    )?;
    check(
        s.session.next_deadline() == Some(DEADLINE_120),
        "wake op min stays 120",
    )?;
    check(
        s.group.wake_op_private_futex(
            ADDRESS,
            TARGET,
            1,
            1,
            (&s.target_word, WAKE_OP_ADD1_EQ0),
            NOW,
        ) == Ok(2),
        "wake op old 0 wakes two",
    )?;
    check(
        s.target_word.load(Acquire) == 1,
        "wake op target updated to 1",
    )?;
    check(
        s.session.next_deadline().is_none(),
        "wake op clears deadlines",
    )?;
    check(
        s.group.wake_private_futex(ADDRESS, MASK_TIMED, 1, NOW) == Ok(0),
        "wake op late source wake zero",
    )?;
    check(
        s.group.wake_private_futex(TARGET, MASK_TIMED, 1, NOW) == Ok(0),
        "wake op late target wake zero",
    )?;
    check(
        s.session.advance_deadlines(DEADLINE_130) == 0,
        "wake op advance 130 quiet",
    )?;
    check(
        s.session.next_deadline().is_none(),
        "wake op no timers after 130",
    )?;
    s.stage.store(STAGE_WAKE_OP_DONE, Release);
    await_stage(s, STAGE_DONE, "worker0 done")?;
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
    let i = admit(&group, I, (MASK, RANK_I, 1))?;
    let shared = Arc::new(Shared {
        session,
        group,
        a,
        i,
        word: AtomicU32::new(WORD),
        target_word: AtomicU32::new(u32::MAX),
        ticket30: OnceLock::new(),
        owner: std::thread::current().id(),
        abort: AtomicU32::new(0),
        stage: AtomicU32::new(0),
    });
    let validate = || -> Res<()> {
        check(shared.ticket30.get().is_some(), "ticket 30 recorded")?;
        for (name, task) in [("a", &shared.a), ("i", &shared.i)] {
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
        check(
            shared.group.wake_private_futex(ADDRESS, MASK_TIMED, 1, NOW) == Ok(0),
            "leftover futex waiter",
        )?;
        check(
            shared.group.wake_private_futex(TARGET, MASK_TIMED, 1, NOW) == Ok(0),
            "leftover futex waiter target",
        )?;
        check(shared.group.close() && !shared.group.close(), "group close")
    };
    let owner = shared.owner;
    let mut handles: Vec<(u32, Join)> = Vec::with_capacity(2);
    let mut spawn_error = None;
    for (name, lane) in [("fk-futex-0", 0u32), ("fk-futex-1", 1u32)] {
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
        let _ = shared.group.close();
    }
    outcome
}

pub(super) fn run() -> Res<()> {
    run_probe()?;
    println!(
        "[b34] browser rust private futex ok workers=distinct retry=once masked=quiet wake=once timeout=once owner_pump=none"
    );
    println!(
        "[b34] browser rust private requeue ok compare=mismatch,match source=quiet target=once timeout=original owner_pump=none"
    );
    println!(
        "[b34] browser rust private wake op ok old=-1,0 word=1 wakes=0,2 timers=clear owner_pump=none"
    );
    Ok(())
}
