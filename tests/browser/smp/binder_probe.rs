// Probe-only Browser controlled Binder call-wait checks; compiled only with browser-smp-probe.
use fiberish_kernel::binder::{
    BinderCommand, BinderDevice, BinderTransaction, CallEvent, CallId, ConnectionHandle,
    ProcessIdentity, ThreadHandle, ThreadIdentity,
};
use fiberish_kernel::resident::{
    DispatchBinder, DispatchGroup, DispatchSession, DispatchTask, Disposition, ReadySpec, RunTicket,
};
use std::sync::atomic::{
    AtomicI64, AtomicU32,
    Ordering::{Acquire, Release},
};
use std::sync::{Arc, OnceLock};
use std::thread::{JoinHandle, ThreadId};

type Res<T> = Result<T, String>;
type WorkerResult = Res<ThreadId>;
type Join = JoinHandle<WorkerResult>;

const NOW: i64 = 1000;
const MINOR: u32 = 0x36;
const TGID: i32 = 0x6700;
const B_TID: i32 = 0x6701;
const B_ENGINE: u64 = 0x7701;
const A_TID: i32 = 0x6702;
const A_ENGINE: u64 = 0x7702;
const I_TID: i32 = 0x6703;
const I_ENGINE: u64 = 0x7703;
const M_TID: i32 = 0x6704;
const M_ENGINE: u64 = 0x7704;
const SEND_CODE: u32 = 0x1122_3344;
const REPLY_CODE: u32 = 0x5566_7788;
const B_ARMED: u32 = 1;
const INDEPENDENT_EXIT: u32 = 2;
const B_EXITED: u32 = 3;

fn err(what: &str, error: impl std::fmt::Debug) -> String {
    format!("{what}: {error:?}")
}

fn check(ok: bool, what: &str) -> Res<()> {
    ok.then_some(()).ok_or_else(|| what.to_string())
}

fn message(handle: u32, code: u32) -> BinderTransaction {
    BinderTransaction {
        handle,
        code,
        flags: 0,
        data_size: 0,
        offsets_size: 0,
        data_address: 0,
        offsets_address: 0,
        buffers_size: None,
    }
}

struct Shared {
    session: DispatchSession,
    binder: DispatchBinder,
    caller_conn: ConnectionHandle,
    manager_conn: ConnectionHandle,
    identity: ProcessIdentity,
    owner: ThreadId,
    abort: AtomicU32,
    stage: AtomicU32,
    a: OnceLock<(ThreadHandle, RunTicket)>,
    b: OnceLock<(ThreadHandle, RunTicket)>,
    b_task: DispatchTask,
    m_task: DispatchTask,
    call: OnceLock<CallId>,
}

fn await_stage(s: &Shared, stage: u32, what: &str) -> Res<()> {
    super::wait_until(
        || s.abort.load(Acquire) != 0 || s.stage.load(Acquire) >= stage,
        15000,
        what,
    )?;
    check(s.abort.load(Acquire) == 0, "aborted")
}

fn verify(s: &Shared, run: RunTicket, want: (u32, i32, u64), me: ThreadId) -> Res<()> {
    let (lane, tid, engine) = want;
    let current = std::thread::current().id();
    let same = (run.lane(), run.tid(), run.engine()) == (lane, tid, engine);
    check(current == me && current != s.owner && same, "callback run")
}

fn fresh(run: RunTicket, prior: RunTicket) -> Res<()> {
    let ok = run.epoch() == prior.epoch() && run.generation() != prior.generation();
    check(ok, "resume generation")
}

fn run_one(
    s: &Shared,
    lane: u32,
    mut step: impl FnMut(RunTicket) -> Res<Disposition>,
) -> Res<RunTicket> {
    let mut failure = None;
    let mut ticket = None;
    let count = s.session.run_ready(
        lane,
        1,
        || NOW,
        |run| match step(run) {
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
    ticket.ok_or_else(|| "missing ticket".to_string())
}

fn rank_is(task: &DispatchTask, want: i32, what: &str) -> Res<()> {
    match task.effective_rank() {
        Some(seen) if seen == want => Ok(()),
        other => Err(format!("{what}: {other:?} != {want}")),
    }
}

fn event(s: &Shared, th: ThreadHandle, what: &str) -> Res<Option<CallEvent>> {
    let dev = s.binder.device();
    dev.take_call_event(th).map_err(|e| err(what, e))
}

fn complete(s: &Shared, th: ThreadHandle, what: &str) -> Res<()> {
    match event(s, th, what)? {
        Some(CallEvent::TransactionComplete) => Ok(()),
        other => Err(err(what, other)),
    }
}

fn command(dev: &BinderDevice, th: ThreadHandle, op: BinderCommand) -> Res<()> {
    dev.apply_command(th, op).map_err(|e| err("command", e))
}

fn no_wrong_takes(s: &Shared, run: RunTicket, what: &str) -> Res<()> {
    let mut out = [0u8; 8];
    let service = s.session.take_service_result(run).is_none();
    let page = s.session.take_page_read(run, &mut out).is_none();
    check(service && page, what)
}

fn resume_hint(
    s: &Shared,
    run: RunTicket,
    state: (ThreadHandle, RunTicket),
    what: &str,
) -> Res<()> {
    let (th, prior) = state;
    let binder = &s.binder;
    let stale = binder.wait_call(prior, th) == Err(-22);
    check(stale && binder.take_call_wake(prior).is_none(), what)?;
    no_wrong_takes(s, run, what)?;
    match binder.take_call_wake(run) {
        Some(seen) if seen == th => {}
        _ => return Err(err(what, "missing hint")),
    }
    check(binder.take_call_wake(run).is_none(), what)
}

fn bind(s: &Shared, dev: &BinderDevice, run: RunTicket, server: bool) -> Res<ThreadHandle> {
    let conn = if server {
        s.manager_conn
    } else {
        s.caller_conn
    };
    let ident = ThreadIdentity::new(run.tid(), run.epoch(), s.identity).ok_or("identity")?;
    dev.bind_thread(conn, ident).map_err(|e| err("bind", e))
}

fn worker1(s: &Shared) -> WorkerResult {
    let me = std::thread::current().id();
    let (dev, binder) = (s.binder.device(), &s.binder);
    rank_is(&s.m_task, 150, "m base")?;
    rank_is(&s.b_task, 10, "b base")?;
    let m_prior = run_one(s, 1, |run| {
        verify(s, run, (1, M_TID, M_ENGINE), me)?;
        Ok(Disposition::Park)
    })?;
    run_one(s, 1, |run| {
        verify(s, run, (1, B_TID, B_ENGINE), me)?;
        let th = bind(s, dev, run, true)?;
        dev.enter_looper(th).map_err(|e| err("b looper", e))?;
        check(s.b.set((th, run)).is_ok(), "dup b state")?;
        check(dev.call_readable(th) == Ok(false), "b readable")?;
        check(binder.wait_call(run, th) == Ok(false), "b arm")?;
        check(dev.call_readable(th) == Ok(false), "b armed")?;
        Ok(Disposition::Park)
    })?;
    s.stage.store(B_ARMED, Release);
    await_stage(s, INDEPENDENT_EXIT, "independent exit")?;
    let state = *s.b.get().ok_or("missing b state")?;
    let (th, prior) = state;
    let (a_th, _) = *s.a.get().ok_or("missing a state")?;
    let b_take = run_one(s, 1, |run| {
        verify(s, run, (1, B_TID, B_ENGINE), me)?;
        fresh(run, prior)?;
        resume_hint(s, run, state, "b hint")?;
        rank_is(&s.b_task, 10, "b pre-delivery")?;
        let delivery = binder
            .take_call_delivery(run, th, false)
            .map_err(|e| err("b delivery", e))?
            .ok_or_else(|| "missing b delivery".to_string())?;
        check(!delivery.spawn_looper, "b spawn")?;
        let call = match delivery.event {
            CallEvent::Transaction { call, sender, code } => {
                let ok = sender == a_th && code == SEND_CODE;
                check(ok && call.device() == dev.id(), "b txn")?;
                check(call.generation() > 0, "b call id")?;
                call
            }
            other => return Err(err("b txn", other)),
        };
        check(event(s, th, "b extra")?.is_none(), "b dup take")?;
        let info = dev.thread_info(th).map_err(|e| err("b info", e))?;
        check(info.frame_depth == 1 && !info.waiting_for_reply, "b frame")?;
        check(s.call.set(call).is_ok(), "one call")?;
        rank_is(&s.b_task, 300, "b boosted")?;
        check(s.m_task.wake(NOW), "wake m")?;
        Ok(Disposition::Requeue)
    })?;
    let b_replied = run_one(s, 1, |run| {
        verify(s, run, (1, B_TID, B_ENGINE), me)?;
        fresh(run, b_take)?;
        rank_is(&s.b_task, 300, "b inherited")?;
        command(dev, th, BinderCommand::Reply(message(0, REPLY_CODE)))?;
        rank_is(&s.b_task, 10, "b replied")?;
        let info = dev.thread_info(th).map_err(|e| err("b info", e))?;
        check(
            info.frame_depth == 0 && !info.waiting_for_reply,
            "b reply frame",
        )?;
        complete(s, th, "b done")?;
        check(event(s, th, "b drain")?.is_none(), "b dup drain")?;
        Ok(Disposition::Requeue)
    })?;
    run_one(s, 1, |run| {
        verify(s, run, (1, M_TID, M_ENGINE), me)?;
        fresh(run, m_prior)?;
        rank_is(&s.m_task, 150, "m exit rank")?;
        Ok(Disposition::Exit)
    })?;
    run_one(s, 1, |run| {
        verify(s, run, (1, B_TID, B_ENGINE), me)?;
        fresh(run, b_replied)?;
        rank_is(&s.b_task, 10, "b final rank")?;
        check(event(s, th, "b final")?.is_none(), "b final event")?;
        Ok(Disposition::Exit)
    })?;
    s.stage.store(B_EXITED, Release);
    Ok(me)
}

fn worker0(s: &Shared) -> WorkerResult {
    let me = std::thread::current().id();
    let (dev, binder) = (s.binder.device(), &s.binder);
    await_stage(s, B_ARMED, "b armed")?;
    run_one(s, 0, |run| {
        verify(s, run, (0, A_TID, A_ENGINE), me)?;
        let th = bind(s, dev, run, false)?;
        check(s.a.set((th, run)).is_ok(), "dup a state")?;
        binder
            .send_call(run, th, message(0, SEND_CODE))
            .map_err(|e| err("a send", e))?;
        rank_is(&s.b_task, 10, "b queued")?;
        complete(s, th, "a sent")?;
        check(event(s, th, "a extra")?.is_none(), "a dup take")?;
        check(dev.call_readable(th) == Ok(false), "a readable")?;
        check(binder.wait_call(run, th) == Ok(false), "a arm")?;
        check(dev.call_readable(th) == Ok(false), "a armed")?;
        let busy = binder.wait_call(run, th) == Err(-16);
        let service = s.session.submit_service(run, 0) == Err(-16);
        let page = s.session.submit_page_read(run, 0, 0) == Err(-16);
        check(busy && service && page, "a slot")?;
        no_wrong_takes(s, run, "a wrong take")?;
        Ok(Disposition::Requeue)
    })?;
    run_one(s, 0, |run| {
        verify(s, run, (0, I_TID, I_ENGINE), me)?;
        Ok(Disposition::Exit)
    })?;
    let stray = s.session.run_ready(0, 1, || NOW, |_| Disposition::Exit);
    check(stray == 0, "lane 0 work")?;
    s.stage.store(INDEPENDENT_EXIT, Release);
    await_stage(s, B_EXITED, "b exit")?;
    let state = *s.a.get().ok_or("missing a state")?;
    let (th, prior) = state;
    let call = *s.call.get().ok_or("missing call")?;
    run_one(s, 0, |run| {
        verify(s, run, (0, A_TID, A_ENGINE), me)?;
        fresh(run, prior)?;
        resume_hint(s, run, state, "a hint")?;
        match event(s, th, "a reply")? {
            Some(CallEvent::Reply { call: seen, code }) if seen == call && code == REPLY_CODE => {}
            other => return Err(err("a reply", other)),
        }
        check(event(s, th, "a dup")?.is_none(), "a dup reply")?;
        Ok(Disposition::Exit)
    })?;
    Ok(me)
}

fn admit(
    group: &DispatchGroup,
    tid: i32,
    engine: u64,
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

fn open(dev: &BinderDevice, owner: ProcessIdentity, what: &str) -> Res<ConnectionHandle> {
    dev.open_connection(owner).map_err(|e| err(what, e))
}

fn run_probe() -> Res<()> {
    let session = DispatchSession::default();
    let clock = Arc::new(AtomicI64::new(NOW));
    let created = session.create_binder(MINOR, clock);
    let binder = created.map_err(|e| err("binder", e))?;
    let group = session.create_group(TGID).ok_or("group")?;
    let identity = group.binder_identity();
    let setup = binder.device();
    let manager = open(setup, identity, "manager")?;
    let reg = setup.register_context_manager(manager, identity, 0);
    reg.map_err(|e| err("register", e))?;
    let caller = open(setup, identity, "caller")?;
    let task_a = admit(&group, A_TID, A_ENGINE, (1, 300, 0))?;
    let task_i = admit(&group, I_TID, I_ENGINE, (1, 101, 1))?;
    let task_b = admit(&group, B_TID, B_ENGINE, (0b10, 10, 0))?;
    let task_m = admit(&group, M_TID, M_ENGINE, (0b10, 150, 1))?;
    let shared = Arc::new(Shared {
        session,
        binder,
        caller_conn: caller,
        manager_conn: manager,
        identity,
        owner: std::thread::current().id(),
        abort: AtomicU32::new(0),
        stage: AtomicU32::new(0),
        a: OnceLock::new(),
        b: OnceLock::new(),
        b_task: task_b,
        m_task: task_m,
        call: OnceLock::new(),
    });
    let device = shared.binder.device();
    let validate = || -> Res<()> {
        let session = &shared.session;
        for (name, task) in [
            ("a", &task_a),
            ("i", &task_i),
            ("b", &shared.b_task),
            ("m", &shared.m_task),
        ] {
            check(!task.wake(NOW) && !task.close(), name)?;
            check(task.effective_rank().is_none(), name)?;
        }
        let idle = session.start_service().is_none();
        let page = session.start_page_read().is_none();
        check(idle && page, "leftover work")?;
        for lane in [0u32, 1u32] {
            let stray = session.run_ready(lane, 1, || NOW, |_| Disposition::Exit);
            check(stray == 0, "ready work")?;
        }
        check(group.close() && !group.close(), "group close")?;
        let closed = device.close_connection(caller).is_ok();
        check(
            closed && device.close_connection(manager).is_ok(),
            "conn close",
        )
    };
    let owner = std::thread::current().id();
    let mut handles: Vec<(u32, Join)> = Vec::with_capacity(2);
    let mut spawn_error = None;
    for (name, lane) in [("fk-binder-0", 0u32), ("fk-binder-1", 1u32)] {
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
        let _ = (group.close(), device.close_connection(caller));
        let _ = device.close_connection(manager);
    }
    outcome
}

pub(super) fn run() -> Res<()> {
    run_probe()?;
    println!("[b36] browser rust binder ok workers=distinct server=armed caller=parked same_lane=independent reply=matched hints=unique_once owner_pump=none");
    println!("[b34] browser rust binder priority ok queued=10 delivered=300 replied=10 order=server,medium,server owner_pump=none");
    Ok(())
}
