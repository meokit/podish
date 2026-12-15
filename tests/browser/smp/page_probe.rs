// Probe-only Browser controlled page-read checks; compiled only with browser-smp-probe.
use fiberish_kernel::resident::{
    DispatchSession, Disposition, PageReadTicket, ReadySpec, RunTicket,
};
use std::sync::atomic::{
    AtomicU32,
    Ordering::{Acquire, Release},
};
use std::sync::{Arc, OnceLock};
use std::thread::{JoinHandle, ThreadId};

const NOW: i64 = 1000;
const A_TID: i32 = 0x6501;
const A_ENGINE: u64 = 0x7501;
const B_TID: i32 = 0x6502;
const B_ENGINE: u64 = 0x7502;
const PAGE: i64 = 4096;
const B_DATA: [u8; 4] = [0x11, 0x22, 0x33, 0x44];
const A_SUBMITTED: u32 = 1;
const A_STARTED: u32 = 2;
const B_SUBMITTED: u32 = 3;
const B_PUBLISHED: u32 = 4;
const B_RETURNED: u32 = 5;
const B_EXITED: u32 = 6;
const A_RELEASED: u32 = 7;
const A_EXITED: u32 = 8;

macro_rules! bail {
    ($($arg:tt)*) => { return Err(format!($($arg)*)) };
}

type WorkerResult = Result<ThreadId, String>;
type Join = JoinHandle<WorkerResult>;
type PageOp = (PageReadTicket, RunTicket);

struct Shared {
    session: DispatchSession,
    abort: AtomicU32,
    stage: AtomicU32,
    a: OnceLock<PageOp>,
    b: OnceLock<PageOp>,
}

impl Shared {
    fn new() -> Self {
        Self {
            session: DispatchSession::default(),
            abort: AtomicU32::new(0),
            stage: AtomicU32::new(0),
            a: OnceLock::new(),
            b: OnceLock::new(),
        }
    }
}

fn await_stage(s: &Shared, stage: u32, what: &str) -> Result<(), String> {
    super::wait_until(
        || s.abort.load(Acquire) != 0 || s.stage.load(Acquire) >= stage,
        15000,
        what,
    )?;
    if s.abort.load(Acquire) != 0 {
        bail!("aborted waiting for {what}");
    }
    Ok(())
}

fn a_byte(index: usize) -> u8 {
    (index.wrapping_mul(73).wrapping_add(0x5A) & 0xFF) as u8
}

fn run_one(
    s: &Shared,
    lane: u32,
    mut step: impl FnMut(RunTicket) -> Result<Disposition, String>,
) -> Result<(), String> {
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
    match (failure, count) {
        (Some(error), _) => Err(error),
        (None, 1) => Ok(()),
        (None, count) => Err(format!("lane {lane}: ran {count}")),
    }
}

fn check(
    run: RunTicket,
    tid: i32,
    engine: u64,
    lane: u32,
    worker: ThreadId,
    fresh: Option<RunTicket>,
) -> Result<(), String> {
    let current = std::thread::current().id();
    if current != worker || (run.tid(), run.engine(), run.lane()) != (tid, engine, lane) {
        bail!("lane {lane}: wrong callback run");
    }
    if let Some(submit) = fresh {
        if run.epoch() != submit.epoch() || run.generation() == submit.generation() {
            bail!("lane {lane}: stale generation");
        }
    }
    Ok(())
}

fn worker0(s: &Shared) -> WorkerResult {
    let me = std::thread::current().id();
    run_one(s, 0, |run| {
        check(run, A_TID, A_ENGINE, 0, me, None)?;
        for (ino, offset) in [(-1, 0), (0, 1), (0, i64::MAX & !(PAGE - 1))] {
            if s.session.submit_page_read(run, ino, offset) != Err(-22) {
                bail!("A invalid page arguments accepted");
            }
        }
        let ticket = s
            .session
            .submit_page_read(run, 0, 0)
            .map_err(|_| "A submit")?;
        s.a.set((ticket, run)).map_err(|_| "duplicate A page")?;
        Ok(Disposition::Requeue)
    })?;
    s.stage.store(A_SUBMITTED, Release);
    await_stage(s, A_STARTED, "A start")?;
    run_one(s, 0, |run| {
        check(run, B_TID, B_ENGINE, 0, me, None)?;
        let ticket = s
            .session
            .submit_page_read(run, 1, PAGE)
            .map_err(|_| "B submit")?;
        s.b.set((ticket, run)).map_err(|_| "duplicate B page")?;
        if s.session.submit_page_read(run, 1, PAGE) != Err(-16)
            || s.session.submit_service(run, 1) != Err(-16)
        {
            bail!("pending B duplicate accepted");
        }
        s.stage.store(B_SUBMITTED, Release);
        await_stage(s, B_PUBLISHED, "B publish")?;
        Ok(Disposition::Park)
    })?;
    s.stage.store(B_RETURNED, Release);
    await_stage(s, A_RELEASED, "A release")?;
    run_one(s, 0, |run| {
        let (ticket, submit) = *s.a.get().ok_or("missing A page")?;
        check(run, A_TID, A_ENGINE, 0, me, Some(submit))?;
        let mut out = [0xCCu8; 4096];
        match s.session.take_page_read(run, &mut out) {
            Some((seen, 4096)) if seen == ticket => {}
            _ => bail!("A take mismatch"),
        }
        if !out.iter().enumerate().all(|(i, &b)| b == a_byte(i)) {
            bail!("A data mismatch");
        }
        if s.session.take_page_read(run, &mut out).is_some() {
            bail!("A duplicate take accepted");
        }
        Ok(Disposition::Exit)
    })?;
    s.stage.store(A_EXITED, Release);
    Ok(me)
}

fn worker1(s: &Shared) -> WorkerResult {
    let me = std::thread::current().id();
    await_stage(s, B_RETURNED, "B return")?;
    run_one(s, 1, |run| {
        let (ticket, submit) = *s.b.get().ok_or("missing B page")?;
        check(run, B_TID, B_ENGINE, 1, me, Some(submit))?;
        if submit.lane() != 0 || run.lane() != 1 {
            bail!("B did not migrate");
        }
        let mut tiny = [0x77u8; 2];
        if s.session.take_page_read(run, &mut tiny).is_some() || tiny != [0x77u8; 2] {
            bail!("B short output accepted or changed");
        }
        let mut out = [0xEEu8; 16];
        match s.session.take_page_read(run, &mut out) {
            Some((seen, 4)) if seen == ticket => {}
            _ => bail!("B take mismatch"),
        }
        if out[..4] != B_DATA || out[4..] != [0xEEu8; 12] {
            bail!("B short read or suffix mismatch");
        }
        if s.session.take_page_read(run, &mut out).is_some()
            || s.session.complete_page_read(ticket, 4, &B_DATA, NOW)
        {
            bail!("B duplicate accepted");
        }
        Ok(Disposition::Exit)
    })?;
    s.stage.store(B_EXITED, Release);
    Ok(me)
}

fn worker_thread(s: Arc<Shared>, lane: u32) -> WorkerResult {
    let result = if lane == 0 { worker0(&s) } else { worker1(&s) };
    if result.is_err() {
        s.abort.store(1, Release);
    }
    result
}

fn owner_flow(s: &Shared) -> Result<(), String> {
    await_stage(s, A_SUBMITTED, "A submit")?;
    let (a_ticket, _) = *s.a.get().ok_or("missing A page")?;
    if !matches!(s.session.start_page_read(), Some((t, 0, 0)) if t == a_ticket) {
        bail!("A start mismatch");
    }
    s.stage.store(A_STARTED, Release);
    await_stage(s, B_SUBMITTED, "B submit")?;
    let (b_ticket, _) = *s.b.get().ok_or("missing B page")?;
    if !matches!(s.session.start_page_read(), Some((t, 1, off)) if t == b_ticket && off == PAGE) {
        bail!("B start mismatch");
    }
    let zeros = [0u8; 5];
    for (result, len) in [(4, 0), (4, 3), (4, 5), (5, 4), (0, 4), (-5, 4)] {
        if s.session
            .complete_page_read(b_ticket, result, &zeros[..len], NOW)
        {
            bail!("B invalid completion result={result} len={len}");
        }
    }
    let mut scratch = B_DATA;
    if !s.session.complete_page_read(b_ticket, 4, &scratch, NOW) {
        bail!("B publish rejected");
    }
    scratch.fill(0xDD);
    let _ = std::hint::black_box(&scratch);
    if s.session.complete_page_read(b_ticket, 4, &B_DATA, NOW) {
        bail!("B duplicate completion accepted");
    }
    let stray = s.session.run_ready(1, 1, || NOW, |_| Disposition::Exit);
    if stray != 0 {
        bail!("B early ready work {stray}");
    }
    s.stage.store(B_PUBLISHED, Release);
    await_stage(s, B_EXITED, "B exit")?;
    let mut a_data = [0u8; 4096];
    for (i, byte) in a_data.iter_mut().enumerate() {
        *byte = a_byte(i);
    }
    if !s.session.complete_page_read(a_ticket, 4096, &a_data, NOW) {
        bail!("A publish rejected");
    }
    if s.session.complete_page_read(a_ticket, 4096, &a_data, NOW) {
        bail!("A duplicate completion accepted");
    }
    s.stage.store(A_RELEASED, Release);
    await_stage(s, A_EXITED, "A exit")?;
    Ok(())
}

fn run_probe() -> Result<(), String> {
    let shared = Arc::new(Shared::new());
    let group = shared
        .session
        .create_group(0x6500)
        .ok_or("create_group failed")?;
    let ready = |allowed: u64, rank: i32, order: i64| ReadySpec {
        allowed,
        rank,
        since: NOW,
        order,
    };
    let a_task = group
        .admit(A_TID, A_ENGINE, ready(1, 200, 0))
        .ok_or("admit A failed")?;
    let b_task = group
        .admit(B_TID, B_ENGINE, ready(0b11, 101, 1))
        .ok_or("admit B failed")?;
    let owner = std::thread::current().id();
    let mut handles: Vec<(u32, Join)> = Vec::with_capacity(2);
    let mut spawn_error = None;
    for (name, lane) in [("fk-page-0", 0u32), ("fk-page-1", 1u32)] {
        let state = Arc::clone(&shared);
        match std::thread::Builder::new()
            .name(name.to_string())
            .spawn(move || worker_thread(state, lane))
        {
            Ok(handle) => handles.push((lane, handle)),
            Err(error) => {
                spawn_error.get_or_insert_with(|| format!("spawn lane {lane}: {error}"));
            }
        }
    }
    let owner_result = spawn_error.map_or_else(|| owner_flow(shared.as_ref()), Err);
    if owner_result.is_err() {
        shared.abort.store(1, Release);
    }
    let mut failure = None;
    let mut workers = Vec::new();
    for (lane, handle) in handles {
        match handle.join() {
            Ok(Ok(thread)) if thread != owner && !workers.contains(&thread) => {
                workers.push(thread);
            }
            Ok(Ok(_)) => {
                failure.get_or_insert(format!("lane {lane}: bad worker thread"));
            }
            Ok(Err(error)) => {
                failure.get_or_insert(format!("lane {lane}: {error}"));
            }
            Err(_) => {
                failure.get_or_insert(format!("lane {lane}: panicked"));
            }
        }
    }
    let outcome = match (owner_result, failure) {
        (Err(owner), Some(worker)) if owner.starts_with("aborted") => Err(worker),
        (Err(owner), _) => Err(owner),
        (Ok(()), Some(worker)) => Err(worker),
        (Ok(()), None) => Ok(()),
    };
    outcome?;
    if a_task.close() || b_task.close() {
        bail!("task close accepted after exit");
    }
    if !group.close() || group.close() {
        bail!("group close mismatch");
    }
    Ok(())
}

pub(super) fn run() -> Result<(), String> {
    run_probe()?;
    println!("[b33] browser rust page ok workers=distinct a=withheld b=early_published take=migrated short=untouched suffix=intact invalid=rejected scratch=overwritten a=full4096 a_after_b=yes duplicates=rejected close=rejected");
    Ok(())
}
