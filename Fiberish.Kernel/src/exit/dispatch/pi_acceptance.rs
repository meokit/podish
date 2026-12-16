//! B34m–n public acceptance tests for controlled Rust PI futex lock/handoff.

use crate::resident::{
    DispatchGroup, DispatchPiFutex, DispatchSession, DispatchTask, Disposition, PiLock,
    PiWaitTicket, ReadySpec, RunTicket,
};
use std::sync::atomic::{AtomicI64, Ordering};
use std::sync::Arc;

const WAITERS: u32 = 0x8000_0000;

fn spec(allowed: u64, rank: i32, since: i64, order: i64) -> ReadySpec {
    ReadySpec {
        allowed,
        rank,
        since,
        order,
    }
}

fn admit(group: &DispatchGroup, tid: i32, allowed: u64, rank: i32, order: i64) -> DispatchTask {
    group
        .admit(tid, tid as u64, spec(allowed, rank, 0, order))
        .expect("admit task")
}

fn setup(
    tgid: i32,
) -> (
    DispatchSession,
    DispatchGroup,
    Arc<AtomicI64>,
    DispatchPiFutex,
) {
    let session = DispatchSession::default();
    let group = session.create_group(tgid).expect("group");
    let clock = Arc::new(AtomicI64::new(0));
    let futex = session.create_pi_futex(Arc::clone(&clock)).expect("futex");
    (session, group, clock, futex)
}

fn extra_futex(session: &DispatchSession, clock: &Arc<AtomicI64>) -> DispatchPiFutex {
    session.create_pi_futex(Arc::clone(clock)).expect("futex")
}

fn expect_run(
    session: &DispatchSession,
    lane: u32,
    now: i64,
    mut execute: impl FnMut(RunTicket) -> Disposition,
) -> RunTicket {
    let mut seen = None;
    let ran = session.run_ready(
        lane,
        1,
        || now,
        |run| {
            seen = Some(run);
            execute(run)
        },
    );
    assert_eq!(ran, 1, "expected a dispatch on lane {lane}");
    seen.expect("run ticket")
}

fn expect_waiting(outcome: Result<PiLock, i32>) -> PiWaitTicket {
    match outcome {
        Ok(PiLock::Waiting(ticket)) => ticket,
        other => panic!("expected Waiting, got {other:?}"),
    }
}

fn invalid_run_errors(
    futex: &DispatchPiFutex,
    run: RunTicket,
) -> (Option<i32>, Option<i32>, Option<i32>) {
    (
        futex.lock(run).err(),
        futex.try_lock(run).err(),
        futex.unlock(run).err(),
    )
}

fn no_run(session: &DispatchSession, lane: u32, now: i64) {
    assert_eq!(
        session.run_ready(lane, 1, || now, |_| panic!("unexpected dispatch")),
        0
    );
}

fn pick(session: &DispatchSession, lane: u32, now: i64, disposition: Disposition) -> i32 {
    expect_run(session, lane, now, |_| disposition).tid()
}

fn acquire_park(
    session: &DispatchSession,
    futex: &DispatchPiFutex,
    lane: u32,
    now: i64,
    tid: i32,
) -> RunTicket {
    expect_run(session, lane, now, |run| {
        assert_eq!(run.tid(), tid);
        assert_eq!(futex.lock(run), Ok(PiLock::Acquired));
        assert_eq!(futex.word(), tid as u32);
        Disposition::Park
    })
}

fn wait_park(
    session: &DispatchSession,
    futex: &DispatchPiFutex,
    lane: u32,
    now: i64,
    tid: i32,
    task: &DispatchTask,
) -> (RunTicket, PiWaitTicket) {
    let mut ticket = None;
    let run = expect_run(session, lane, now, |run| {
        assert_eq!(run.tid(), tid);
        let wait = expect_waiting(futex.lock(run));
        ticket = Some(wait);
        assert_eq!(futex.take_result(run), None);
        Disposition::Requeue
    });
    assert!(!task.wake(now), "pending PI wait blocks external wake");
    (run, ticket.expect("wait ticket"))
}

fn wake_unlock(
    session: &DispatchSession,
    futex: &DispatchPiFutex,
    task: &DispatchTask,
    lane: u32,
    now: i64,
    tid: i32,
) -> RunTicket {
    assert!(task.wake(now), "wake parked owner");
    expect_run(session, lane, now, |run| {
        assert_eq!(run.tid(), tid);
        assert_eq!(futex.unlock(run), Ok(()));
        Disposition::Park
    })
}

fn grant_and_unlock(
    session: &DispatchSession,
    futex: &DispatchPiFutex,
    lane: u32,
    now: i64,
    tid: i32,
    disposition: Disposition,
) -> RunTicket {
    expect_run(session, lane, now, |run| {
        assert_eq!(run.tid(), tid);
        assert_eq!(futex.take_result(run), Some(Ok(PiLock::Acquired)));
        assert_eq!(futex.take_result(run), None);
        assert_eq!(futex.unlock(run), Ok(()));
        disposition
    })
}

fn assert_send_sync<T: Send + Sync>() {}
fn assert_value<T: Copy + std::fmt::Debug + Eq>() {}

#[test]
fn validation_errors_busy_try_nonowner_and_free_roundtrip() {
    assert_send_sync::<DispatchPiFutex>();
    assert_value::<PiLock>();
    assert_value::<PiWaitTicket>();
    let (session, group, _clock, futex) = setup(100);
    assert_eq!(futex.word(), 0);
    let owner = admit(&group, 1, 1, 20, 0);
    let owner_run = expect_run(&session, 0, 0, |run| {
        assert_eq!(run.tid(), 1);
        assert_eq!(futex.lock(run), Ok(PiLock::Acquired));
        assert_eq!(futex.word(), 1);
        assert_eq!(futex.lock(run), Err(-35));
        Disposition::Park
    });
    let _rival = admit(&group, 2, 1, 30, 1);
    expect_run(&session, 0, 0, |run| {
        assert_eq!(run.tid(), 2);
        assert_eq!(futex.try_lock(run), Err(-16));
        assert_eq!(futex.unlock(run), Err(-1));
        assert_eq!(futex.word(), 1);
        Disposition::Park
    });
    assert_eq!(
        invalid_run_errors(&futex, owner_run),
        (Some(-22), Some(-22), Some(-22))
    );

    let _huge = group
        .admit(0x4000_0000, 9, spec(1, 50, 0, 2))
        .expect("huge tid task");
    expect_run(&session, 0, 0, |run| {
        assert_eq!(
            invalid_run_errors(&futex, run),
            (Some(-22), Some(-22), Some(-22))
        );
        assert_eq!(futex.word(), 1);
        Disposition::Exit
    });
    wake_unlock(&session, &futex, &owner, 0, 0, 1);
    assert_eq!(futex.word(), 0);
}

#[test]
fn handoff_current_rank_retarget_fifo_affinity_and_competitor() {
    let (session, group, _clock, futex) = setup(200);
    let other_group = session.create_group(201).expect("second group");
    let owner = admit(&group, 10, 1, 10, 0);
    acquire_park(&session, &futex, 0, 0, 10);
    let wb = admit(&other_group, 12, 0b10, 70, 1);
    let wc = admit(&group, 13, 1, 70, 2);
    let (wb_run, _) = wait_park(&session, &futex, 1, 0, 12, &wb);
    let (wc_run, _) = wait_park(&session, &futex, 0, 0, 13, &wc);
    let wa = admit(&group, 11, 1, 50, 3);
    let (wa_run, _) = wait_park(&session, &futex, 0, 0, 11, &wa);
    assert_eq!(futex.word(), 10 | WAITERS);
    no_run(&session, 0, 0);
    no_run(&session, 1, 0);
    let donor = admit(&group, 14, 1 << 2, i32::MAX, 4);
    let boost = donor.donate_priority_to(&wa).expect("dynamic boost");
    assert_eq!(wa.effective_rank(), Some(i32::MAX));
    assert_eq!(owner.effective_rank(), Some(i32::MAX));
    let _medium = admit(&group, 20, 1, 75, 0);
    assert!(owner.wake(0));
    expect_run(&session, 0, 0, |run| {
        assert_eq!(run.tid(), 10);
        assert_eq!(futex.unlock(run), Ok(()));
        Disposition::Requeue
    });
    assert_eq!(futex.word(), 11 | WAITERS);
    assert_eq!(owner.effective_rank(), Some(10));
    assert_eq!(wa.effective_rank(), Some(i32::MAX));
    drop(boost);
    assert_eq!(wa.effective_rank(), Some(70), "remaining waiters retarget");
    assert_eq!(pick(&session, 0, 0, Disposition::Park), 20);
    expect_run(&session, 0, 0, |run| {
        assert_eq!(run.tid(), 11);
        assert_ne!(run.generation(), wa_run.generation());
        assert_eq!(futex.take_result(run), Some(Ok(PiLock::Acquired)));
        assert_eq!(futex.take_result(run), None);
        Disposition::Park
    });
    assert_eq!(pick(&session, 0, 0, Disposition::Park), 10);
    no_run(&session, 0, 0);
    no_run(&session, 1, 0);
    wake_unlock(&session, &futex, &wa, 0, 0, 11);
    assert_eq!(futex.word(), 12 | WAITERS);
    assert_eq!(wa.effective_rank(), Some(50));
    no_run(&session, 0, 0);
    expect_run(&session, 1, 0, |run| {
        assert_eq!((run.tid(), run.lane(), run.engine()), (12, 1, 12));
        assert_eq!(run.epoch(), wb_run.epoch());
        assert_ne!(run.generation(), wb_run.generation());
        assert_eq!(futex.take_result(run), Some(Ok(PiLock::Acquired)));
        assert_eq!(futex.take_result(run), None);
        Disposition::Park
    });
    assert_eq!(futex.word(), 12 | WAITERS);
    no_run(&session, 0, 0);
    wake_unlock(&session, &futex, &wb, 1, 0, 12);
    assert_eq!(futex.word(), 13);
    expect_run(&session, 0, 0, |run| {
        assert_eq!(run.tid(), 13);
        assert_eq!(run.epoch(), wc_run.epoch());
        assert_ne!(run.generation(), wc_run.generation());
        assert_eq!(futex.take_result(run), Some(Ok(PiLock::Acquired)));
        assert_eq!(futex.take_result(run), None);
        assert_eq!(futex.unlock(run), Ok(()));
        Disposition::Park
    });
    assert_eq!(futex.word(), 0);
    no_run(&session, 0, 0);
    no_run(&session, 1, 0);
}

#[test]
fn unlock_ignores_aging_and_uses_publication_clock() {
    let session = DispatchSession::default();
    let group = session.create_group(210).expect("group");
    let clock = Arc::new(AtomicI64::new(1000));
    let futex = extra_futex(&session, &clock);
    let owner = admit(&group, 1, 1, 200, 0);
    acquire_park(&session, &futex, 0, 0, 1);
    let low = admit(&group, 2, 1, 10, 1);
    let (low_run, _) = wait_park(&session, &futex, 0, 0, 2, &low);
    let high = group
        .admit(3, 3, spec(1, 80, 1000, 2))
        .expect("fresh high waiter");
    let (high_run, _) = wait_park(&session, &futex, 0, 1000, 3, &high);
    assert_eq!(futex.word(), 1 | WAITERS);
    wake_unlock(&session, &futex, &owner, 0, 1000, 1);
    assert_eq!(futex.word(), 3 | WAITERS, "rank 80 beats aged rank 10");
    expect_run(&session, 0, 1000, |run| {
        assert_eq!(run.tid(), 3);
        assert_ne!(run.generation(), high_run.generation());
        assert_eq!(futex.take_result(run), Some(Ok(PiLock::Acquired)));
        Disposition::Park
    });
    no_run(&session, 0, 1000);
    wake_unlock(&session, &futex, &high, 0, 1000, 3);
    assert_eq!(futex.word(), 2);
    expect_run(&session, 0, 1000, |run| {
        assert_eq!(run.tid(), 2);
        assert_ne!(run.generation(), low_run.generation());
        assert_eq!(futex.take_result(run), Some(Ok(PiLock::Acquired)));
        assert_eq!(futex.unlock(run), Ok(()));
        Disposition::Park
    });
    assert_eq!(futex.word(), 0);

    let session = DispatchSession::default();
    let group = session.create_group(220).expect("clock group");
    let clock = Arc::new(AtomicI64::new(0));
    let futex = extra_futex(&session, &clock);
    let owner = admit(&group, 1, 1, 200, 0);
    acquire_park(&session, &futex, 0, 0, 1);
    let waiter = admit(&group, 2, 1, 10, 1);
    let (waiter_run, _) = wait_park(&session, &futex, 0, 0, 2, &waiter);
    assert_eq!(clock.load(Ordering::SeqCst), 0);
    assert!(owner.wake(0));
    expect_run(&session, 0, 0, |run| {
        assert_eq!(run.tid(), 1);
        assert_eq!(clock.load(Ordering::SeqCst), 0);
        clock.store(50, Ordering::SeqCst);
        assert_eq!(futex.unlock(run), Ok(()));
        Disposition::Park
    });
    clock.store(500, Ordering::SeqCst);
    let _rival = group
        .admit(3, 3, spec(1, 50, 50, 0))
        .expect("rival with publication baseline");
    assert_eq!(pick(&session, 0, 149, Disposition::Requeue), 3);
    expect_run(&session, 0, 150, |run| {
        assert_eq!(run.tid(), 2);
        assert_ne!(run.generation(), waiter_run.generation());
        assert_eq!(futex.take_result(run), Some(Ok(PiLock::Acquired)));
        assert_eq!(futex.unlock(run), Ok(()));
        Disposition::Park
    });
    assert_eq!(futex.word(), 0);
    assert_eq!(pick(&session, 0, 150, Disposition::Park), 3);
}

#[test]
fn independent_same_pair_manual_donation_survives_handoff() {
    let (session, group, _clock, futex) = setup(230);
    let owner = admit(&group, 1, 1, 10, 0);
    acquire_park(&session, &futex, 0, 0, 1);
    let waiter = admit(&group, 2, 1, 70, 1);
    let _ = wait_park(&session, &futex, 0, 0, 2, &waiter);
    assert_eq!(owner.effective_rank(), Some(70));
    let manual = waiter.donate_priority_to(&owner).expect("manual");
    assert_eq!(owner.effective_rank(), Some(70));
    drop(manual);
    assert_eq!(owner.effective_rank(), Some(70), "PI wait edge remains");
    let manual = waiter.donate_priority_to(&owner).expect("manual again");
    wake_unlock(&session, &futex, &owner, 0, 0, 1);
    assert_eq!(futex.word(), 2);
    assert_eq!(owner.effective_rank(), Some(70), "manual edge outlives PI");
    grant_and_unlock(&session, &futex, 0, 0, 2, Disposition::Park);
    assert_eq!(futex.word(), 0);
    drop(manual);
    assert_eq!(owner.effective_rank(), Some(10));
    assert_eq!(waiter.effective_rank(), Some(70));
}

#[test]
fn waiting_owner_chain_and_pi_cycles_vs_raw_priority_cycles() {
    let (session, group, clock, l1) = setup(300);
    let l2 = extra_futex(&session, &clock);
    let a = admit(&group, 1, 1, 20, 0);
    acquire_park(&session, &l1, 0, 0, 1);
    let b = admit(&group, 2, 1, 30, 1);
    acquire_park(&session, &l2, 0, 0, 2);
    assert!(b.wake(0));
    let (b_wait_run, _) = wait_park(&session, &l1, 0, 0, 2, &b);
    let c = admit(&group, 3, 1, 90, 2);
    let _ = wait_park(&session, &l2, 0, 0, 3, &c);
    assert_eq!((l1.word(), l2.word()), (1 | WAITERS, 2 | WAITERS));
    assert_eq!(a.effective_rank(), Some(90));
    assert_eq!(b.effective_rank(), Some(90));
    wake_unlock(&session, &l1, &a, 0, 0, 1);
    assert_eq!(l1.word(), 2);
    assert_eq!(a.effective_rank(), Some(20));
    assert_eq!(b.effective_rank(), Some(90));
    expect_run(&session, 0, 0, |run| {
        assert_eq!(run.tid(), 2);
        assert_ne!(run.generation(), b_wait_run.generation());
        assert_eq!(l1.take_result(run), Some(Ok(PiLock::Acquired)));
        assert_eq!(l1.unlock(run), Ok(()));
        assert_eq!(l2.word(), 2 | WAITERS);
        Disposition::Park
    });
    assert_eq!(l1.word(), 0);
    wake_unlock(&session, &l2, &b, 0, 0, 2);
    assert_eq!(l2.word(), 3);
    assert_eq!(b.effective_rank(), Some(30));
    grant_and_unlock(&session, &l2, 0, 0, 3, Disposition::Park);
    assert_eq!(l2.word(), 0);

    let l3 = extra_futex(&session, &clock);
    let l4 = extra_futex(&session, &clock);
    let x = admit(&group, 4, 1, 40, 3);
    acquire_park(&session, &l3, 0, 0, 4);
    let y = admit(&group, 5, 1, 60, 4);
    acquire_park(&session, &l4, 0, 0, 5);
    let xy = x.donate_priority_to(&y).expect("raw cycle x->y");
    let yx = y.donate_priority_to(&x).expect("raw cycle y->x");
    assert_eq!(x.effective_rank(), Some(60));
    assert_eq!(y.effective_rank(), Some(60));
    assert!(x.wake(0));
    let (x_wait_run, _) = wait_park(&session, &l4, 0, 0, 4, &x);
    assert_eq!(l4.word(), 5 | WAITERS);
    assert!(y.wake(0));
    expect_run(&session, 0, 0, |run| {
        assert_eq!(run.tid(), 5);
        assert_eq!(l3.lock(run), Err(-35));
        assert_eq!(l3.word(), 4);
        assert_eq!(l4.unlock(run), Ok(()));
        Disposition::Park
    });
    assert_eq!(l4.word(), 4);
    drop(xy);
    drop(yx);
    assert_eq!(x.effective_rank(), Some(40));
    assert_eq!(y.effective_rank(), Some(60));
    expect_run(&session, 0, 0, |run| {
        assert_eq!(run.tid(), 4);
        assert_ne!(run.generation(), x_wait_run.generation());
        assert_eq!(l4.take_result(run), Some(Ok(PiLock::Acquired)));
        assert_eq!(l4.unlock(run), Ok(()));
        assert_eq!(l3.unlock(run), Ok(()));
        Disposition::Park
    });
    assert_eq!((l3.word(), l4.word()), (0, 0));
}

#[test]
fn cancel_wait_withdraws_only_exact_pending_ticket() {
    let (session, group, clock, lock) = setup(500);
    let other = extra_futex(&session, &clock);
    let owner = admit(&group, 1, 1, 10, 0);
    acquire_park(&session, &lock, 0, 0, 1);
    let waiter = admit(&group, 2, 1, 20, 1);
    let (waiter_run, ticket) = wait_park(&session, &lock, 0, 0, 2, &waiter);
    assert_eq!(lock.word(), 1 | WAITERS);
    assert_eq!(owner.effective_rank(), Some(20));

    let foreign = DispatchSession::default();
    let fgroup = foreign.create_group(501).expect("foreign group");
    let fclock = Arc::new(AtomicI64::new(0));
    let flock = foreign.create_pi_futex(Arc::clone(&fclock)).expect("lock");
    let fowner = admit(&fgroup, 1, 1, 10, 0);
    acquire_park(&foreign, &flock, 0, 0, 1);
    let fwaiter = admit(&fgroup, 2, 1, 20, 1);
    let (_frun, fticket) = wait_park(&foreign, &flock, 0, 0, 2, &fwaiter);
    assert_eq!(flock.word(), 1 | WAITERS);
    assert_eq!(fowner.effective_rank(), Some(20));
    assert!(!other.cancel_wait(ticket), "wrong lock");
    assert!(!flock.cancel_wait(ticket), "wrong session");
    assert!(!lock.cancel_wait(fticket), "foreign ticket");
    assert_eq!((lock.word(), flock.word()), (1 | WAITERS, 1 | WAITERS));
    assert_eq!(owner.effective_rank(), Some(20), "ranks unchanged");
    assert_eq!(fowner.effective_rank(), Some(20), "ranks unchanged");

    assert!(lock.cancel_wait(ticket));
    assert_eq!(owner.effective_rank(), Some(10), "cancel withdraws PI edge");
    assert!(!lock.cancel_wait(ticket), "duplicate");
    assert_eq!(lock.word(), 1, "last waiter clears WAITERS");
    expect_run(&session, 0, 0, |run| {
        assert_eq!(run.tid(), 2);
        assert_eq!(lock.take_result(waiter_run), None, "stale run");
        assert_eq!(lock.take_result(run), Some(Err(-4)));
        assert_eq!(lock.take_result(run), None);
        Disposition::Park
    });
    assert!(flock.cancel_wait(fticket));
    assert_eq!(
        fowner.effective_rank(),
        Some(10),
        "cancel withdraws PI edge"
    );
    expect_run(&foreign, 0, 0, |run| {
        assert_eq!(run.tid(), 2);
        assert_eq!(flock.take_result(run), Some(Err(-4)));
        Disposition::Park
    });
    assert_eq!(flock.word(), 1);
    wake_unlock(&foreign, &flock, &fowner, 0, 0, 1);
    assert_eq!(flock.word(), 0);
    wake_unlock(&session, &lock, &owner, 0, 0, 1);
    assert_eq!(lock.word(), 0);
    assert!(waiter.wake(0));
    expect_run(&session, 0, 0, |run| {
        assert_eq!(run.tid(), 2);
        assert_eq!(lock.take_result(run), None, "no stale result");
        assert_eq!(lock.lock(run), Ok(PiLock::Acquired));
        assert_eq!(lock.unlock(run), Ok(()));
        Disposition::Park
    });
    assert_eq!(lock.word(), 0);
}

#[test]
fn single_async_slot_exclusion_early_publication_and_unlock_before_take() {
    let (session, group, clock, lock) = setup(600);
    let free = extra_futex(&session, &clock);
    let owner = admit(&group, 1, 1, 10, 0);
    acquire_park(&session, &lock, 0, 0, 1);

    let _slot = admit(&group, 2, 1, 20, 1);
    let mut service = None;
    expect_run(&session, 0, 0, |run| {
        assert_eq!(run.tid(), 2);
        service = Some(session.submit_service(run, 0xAA).expect("service"));
        assert_eq!(free.lock(run), Err(-16));
        assert_eq!(free.try_lock(run), Err(-16));
        Disposition::Park
    });
    let service = service.expect("service ticket");
    assert_eq!(session.start_service(), Some((service, 0xAA)));
    assert!(session.complete_service(service, 7, 0));
    let mut page_ticket = None;
    expect_run(&session, 0, 0, |run| {
        assert_eq!(run.tid(), 2);
        assert_eq!(session.take_service_result(run), Some((service, 7)));
        page_ticket = Some(session.submit_page_read(run, 9, 0).expect("page"));
        assert_eq!(free.lock(run), Err(-16));
        assert_eq!(free.try_lock(run), Err(-16));
        Disposition::Park
    });
    let page_ticket = page_ticket.expect("page ticket");
    assert_eq!(session.start_page_read(), Some((page_ticket, 9, 0)));
    assert!(session.complete_page_read(page_ticket, 0, &[], 0));
    let mut out = [0u8; 0];
    expect_run(&session, 0, 0, |run| {
        assert_eq!(run.tid(), 2);
        assert_eq!(
            session.take_page_read(run, &mut out),
            Some((page_ticket, 0))
        );
        assert_eq!(free.try_lock(run), Ok(PiLock::Acquired));
        assert_eq!(free.unlock(run), Ok(()));
        Disposition::Park
    });

    let u = admit(&group, 4, 1, 30, 3);
    let mut u_ticket = None;
    let u_run = expect_run(&session, 0, 0, |run| {
        assert_eq!(run.tid(), 4);
        let ticket = expect_waiting(lock.lock(run));
        assert_eq!(session.submit_service(run, 1), Err(-16));
        assert_eq!(session.submit_page_read(run, 1, 0), Err(-16));
        u_ticket = Some(ticket);
        Disposition::Requeue
    });
    let u_ticket = u_ticket.expect("u ticket");
    assert_eq!(lock.word(), 1 | WAITERS);
    assert!(!u.wake(0), "unresolved wait forces Park");
    no_run(&session, 0, 0);

    let requeue_waiter = admit(&group, 5, 1, 40, 4);
    let w_run = expect_run(&session, 0, 0, |run| {
        assert_eq!(run.tid(), 5);
        let ticket = expect_waiting(lock.lock(run));
        assert!(lock.cancel_wait(ticket));
        assert!(!lock.cancel_wait(ticket), "duplicate");
        assert_eq!(lock.word(), 1 | WAITERS);
        Disposition::Park
    });
    assert!(!requeue_waiter.wake(0), "published result must requeue");
    expect_run(&session, 0, 0, |run| {
        assert_eq!(run.tid(), 5);
        assert_ne!(run.generation(), w_run.generation());
        assert_eq!(lock.take_result(run), Some(Err(-4)));
        assert_eq!(lock.take_result(run), None);
        Disposition::Park
    });
    no_run(&session, 0, 0);

    let _inline_waiter = admit(&group, 6, 1, 50, 5);
    expect_run(&session, 0, 0, |run| {
        assert_eq!(run.tid(), 6);
        let ticket = expect_waiting(lock.lock(run));
        assert!(lock.cancel_wait(ticket));
        assert_eq!(lock.word(), 1 | WAITERS);
        assert_eq!(lock.take_result(run), Some(Err(-4)));
        assert_eq!(lock.take_result(run), None);
        Disposition::Park
    });
    no_run(&session, 0, 0);
    assert_eq!(lock.word(), 1 | WAITERS);

    wake_unlock(&session, &lock, &owner, 0, 0, 1);
    assert_eq!(lock.word(), 4);
    assert!(!lock.cancel_wait(u_ticket), "granted ticket is stale");
    let mut output = [0u8; 0];
    expect_run(&session, 0, 0, |run| {
        assert_eq!(run.tid(), 4);
        assert_ne!(run.generation(), u_run.generation());
        assert_eq!(lock.unlock(run), Err(-16));
        assert_eq!(free.lock(run).err(), Some(-16));
        assert_eq!(free.try_lock(run).err(), Some(-16));
        assert_eq!(session.submit_service(run, 2).err(), Some(-16));
        assert_eq!(session.submit_page_read(run, 2, 0).err(), Some(-16));
        assert!(free.take_result(run).is_none(), "wrong lock");
        assert!(session.take_service_result(run).is_none());
        assert!(session.take_page_read(run, &mut output).is_none());
        assert!(lock.take_result(u_run).is_none(), "stale run");
        assert_eq!(lock.take_result(run), Some(Ok(PiLock::Acquired)));
        assert_eq!(lock.take_result(run), None);
        assert_eq!(lock.unlock(run), Ok(()));
        assert_eq!(lock.word(), 0);
        Disposition::Park
    });
    assert_eq!(lock.word(), 0);
    no_run(&session, 0, 0);
}
