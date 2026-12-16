//! B34m-o controlled PI futex lock and handoff race acceptance tests.
//! Uses only public `crate::resident` capabilities and std threads.

use crate::resident::PiLock::{Acquired, OwnerDied, Waiting};
use crate::resident::{
    DispatchGroup, DispatchPiFutex, DispatchSession, DispatchTask, Disposition, PiLock,
    PiWaitTicket, ReadySpec, RunTicket, WaitOutcome,
};
use std::panic::{catch_unwind, panic_any, AssertUnwindSafe};
use std::sync::atomic::{AtomicI64, Ordering};
use std::sync::mpsc::{self, Receiver, SyncSender};
use std::sync::Arc;
use std::thread;
use std::time::Duration;

const WAIT: Duration = Duration::from_secs(5);
const OWNER_DIED: u32 = 0x4000_0000;
const WAITERS: u32 = 0x8000_0000;

fn spec(allowed: u64, rank: i32, since: i64, order: i64) -> ReadySpec {
    ReadySpec {
        allowed,
        rank,
        since,
        order,
    }
}

fn admit(g: &DispatchGroup, tid: i32, allowed: u64, rank: i32, order: i64) -> DispatchTask {
    g.admit(tid, tid as u64, spec(allowed, rank, 0, order))
        .expect("admit")
}

fn make_lock(s: &DispatchSession) -> (DispatchPiFutex, Arc<AtomicI64>) {
    let clock = Arc::new(AtomicI64::new(0));
    (s.create_pi_futex(Arc::clone(&clock)).expect("futex"), clock)
}

fn send<T>(tx: &SyncSender<T>, v: T) {
    tx.try_send(v).expect("bounded send");
}

fn recv<T>(rx: &Receiver<T>) -> T {
    rx.recv_timeout(WAIT).expect("bounded receive")
}

fn run1(s: &DispatchSession, lane: u32, now: i64, f: impl FnMut(RunTicket) -> Disposition) -> u32 {
    s.run_ready(lane, 1, || now, f)
}

fn one(s: &DispatchSession, lane: u32, now: i64, f: impl FnMut(RunTicket) -> Disposition) {
    assert_eq!(run1(s, lane, now, f), 1);
}

fn no_run(s: &DispatchSession, lane: u32, now: i64) {
    assert_eq!(run1(s, lane, now, |_| panic!("unexpected run")), 0);
}

fn wait_ticket(p: &DispatchPiFutex, run: RunTicket) -> PiWaitTicket {
    match p.lock(run) {
        Ok(Waiting(ticket)) => ticket,
        other => panic!("expected PI wait, got {other:?}"),
    }
}

fn park_acquired(s: &DispatchSession, lane: u32, tid: i32, p: &DispatchPiFutex) -> RunTicket {
    let mut out = None;
    one(s, lane, 0, |run| {
        assert_eq!(run.tid(), tid);
        assert_eq!(p.lock(run), Ok(Acquired));
        out = Some(run);
        Disposition::Park
    });
    out.expect("acquired run")
}

fn park_waiting(
    s: &DispatchSession,
    lane: u32,
    tid: i32,
    p: &DispatchPiFutex,
) -> (RunTicket, PiWaitTicket) {
    let mut out = None;
    one(s, lane, 0, |run| {
        assert_eq!(run.tid(), tid);
        out = Some((run, wait_ticket(p, run)));
        Disposition::Park
    });
    out.expect("waiting run")
}

fn finish(
    s: &DispatchSession,
    lane: u32,
    tid: i32,
    p: &DispatchPiFutex,
    expected: Result<PiLock, i32>,
) {
    one(s, lane, 0, |run| {
        let unlock = expected.is_ok();
        assert_eq!(run.tid(), tid);
        assert_eq!(p.take_result(run), Some(expected));
        assert_eq!(p.take_result(run), None);
        if unlock {
            assert_eq!(p.unlock(run), Ok(()));
            assert_eq!(p.word(), 0);
        }
        Disposition::Exit
    });
}

fn race<A, B>(a: impl FnOnce() -> A + Send, b: impl FnOnce() -> B + Send) -> (A, B)
where
    A: Send,
    B: Send,
{
    thread::scope(|scope| {
        let (a_tx, a_rx) = mpsc::sync_channel::<()>(1);
        let (b_tx, b_rx) = mpsc::sync_channel::<()>(1);
        let (ready_tx, ready_rx) = mpsc::sync_channel::<()>(2);
        let a_ready = ready_tx.clone();
        let aw = scope.spawn(move || {
            a_ready.try_send(()).expect("a ready");
            recv(&a_rx);
            a()
        });
        let bw = scope.spawn(move || {
            ready_tx.try_send(()).expect("b ready");
            recv(&b_rx);
            b()
        });
        recv(&ready_rx);
        recv(&ready_rx);
        send(&a_tx, ());
        send(&b_tx, ());
        (aw.join().unwrap(), bw.join().unwrap())
    })
}

#[test]
fn validation_stale_foreign_closing_and_died_reacquisition() {
    let first = DispatchSession::default();
    let second = DispatchSession::default();
    let ga = first.create_group(100).unwrap();
    let gb = second.create_group(100).unwrap();
    let (pi, _) = make_lock(&first);
    let (other, _) = make_lock(&first);
    assert_eq!((pi.word(), other.word()), (0, 0));
    let _owner = admit(&ga, 101, 0b1, 10, 0);
    let _mirror = admit(&gb, 101, 0b1, 10, 0);

    let mut owner_run = None;
    one(&first, 0, 0, |run| {
        owner_run = Some(run);
        one(&second, 0, 0, |mirror_run| {
            assert_eq!(
                (
                    run.tid(),
                    run.epoch(),
                    run.engine(),
                    run.lane(),
                    run.generation()
                ),
                (
                    mirror_run.tid(),
                    mirror_run.epoch(),
                    mirror_run.engine(),
                    mirror_run.lane(),
                    mirror_run.generation()
                )
            );
            assert_eq!(pi.lock(mirror_run), Err(-22));
            assert_eq!(pi.try_lock(mirror_run), Err(-22));
            assert_eq!(pi.unlock(mirror_run), Err(-22));
            assert_eq!(pi.take_result(mirror_run), None);
            Disposition::Exit
        });
        assert_eq!(pi.lock(run), Ok(Acquired));
        assert_eq!(pi.word(), 101);
        Disposition::Exit
    });
    let owner_run = owner_run.expect("owner ticket");

    assert_eq!(pi.word(), OWNER_DIED);
    assert_eq!(pi.lock(owner_run), Err(-22));
    assert_eq!(pi.try_lock(owner_run), Err(-22));
    assert_eq!(pi.unlock(owner_run), Err(-22));
    assert_eq!(pi.take_result(owner_run), None);
    assert_eq!(pi.word(), OWNER_DIED);

    let _reacquired = admit(&ga, 103, 0b1, 10, 2);
    one(&first, 0, 0, |run| {
        assert_eq!(pi.lock(run), Ok(OwnerDied));
        assert_eq!(pi.word(), 103 | OWNER_DIED);
        assert_eq!(pi.unlock(run), Ok(()));
        assert_eq!(pi.word(), 0);
        assert_eq!(pi.take_result(run), None);
        Disposition::Exit
    });

    let closing = first.create_group(106).unwrap();
    let closing_task = closing.admit(107, 107, spec(0b1000, 10, 0, 0)).unwrap();
    one(&first, 3, 0, |run| {
        assert!(closing_task.close());
        assert_eq!(other.lock(run), Err(-22));
        assert_eq!(other.try_lock(run), Err(-22));
        assert_eq!(other.unlock(run), Err(-22));
        assert_eq!(other.word(), 0);
        Disposition::Exit
    });
    assert!(!closing_task.close());
    assert_eq!(other.word(), 0);
}

#[test]
fn owner_death_unread_grant_then_next_owner_is_exact() {
    let session = DispatchSession::default();
    let group = session.create_group(200).unwrap();
    let (pi, _) = make_lock(&session);
    let (other, _) = make_lock(&session);
    let owner = admit(&group, 201, 0b1, 20, 0);
    let high = admit(&group, 202, 0b10, 60, 1);
    let low = admit(&group, 203, 0b100, 40, 2);
    let _ = park_acquired(&session, 0, 201, &pi);
    let (_high_run, high_ticket) = park_waiting(&session, 1, 202, &pi);
    let (low_run, _low_ticket) = park_waiting(&session, 2, 203, &pi);
    assert_eq!(pi.word(), 201 | WAITERS);
    let idle_high = session.arm_idle(1, 0).unwrap();
    let idle_low = session.arm_idle(2, 0).unwrap();
    assert!(owner.close());
    assert_eq!(pi.word(), 202 | OWNER_DIED | WAITERS);
    assert_eq!(
        (owner.effective_rank(), high.effective_rank()),
        (None, Some(60))
    );
    assert_eq!(low.effective_rank(), Some(40));
    assert_eq!(
        (idle_high.recheck(), idle_low.recheck()),
        (Ok(Some(WaitOutcome::Notified)), Ok(None))
    );
    drop((idle_high, idle_low));

    let idle_low = session.arm_idle(2, 0).unwrap();
    assert!(high.close());
    assert_eq!(pi.word(), 203 | OWNER_DIED);
    assert_eq!(
        (high.effective_rank(), low.effective_rank()),
        (None, Some(40))
    );
    assert_eq!(idle_low.recheck(), Ok(Some(WaitOutcome::Notified)));
    drop(idle_low);
    assert!(!pi.cancel_wait(high_ticket));
    assert_eq!(pi.take_result(low_run), None);
    one(&session, 2, 0, |run| {
        assert_eq!(run.tid(), 203);
        assert_ne!(run.generation(), low_run.generation());
        assert_eq!(session.take_service_result(run), None);
        let mut out = [0u8; 4];
        assert_eq!(session.take_page_read(run, &mut out), None);
        assert_eq!(pi.unlock(run), Err(-16));
        assert_eq!(other.lock(run), Err(-16));
        assert_eq!(other.try_lock(run), Err(-16));
        assert_eq!(pi.take_result(run), Some(Ok(OwnerDied)));
        assert_eq!(pi.take_result(run), None);
        assert_eq!(pi.unlock(run), Ok(()));
        assert_eq!(pi.word(), 0);
        Disposition::Exit
    });
}

#[test]
fn owner_terminal_exit_and_panic_preserve_payload_and_died_grant() {
    enum End {
        Exit,
        Panic,
    }
    for (step, end) in [End::Exit, End::Panic].into_iter().enumerate() {
        let session = DispatchSession::default();
        let group = session.create_group(300 + step as i32).unwrap();
        let (pi, _) = make_lock(&session);
        let owner_tid = 301 + step as i32 * 10;
        let waiter_tid = 302 + step as i32 * 10;
        let owner = admit(&group, owner_tid, 0b1, 20, 0);
        let _waiter = admit(&group, waiter_tid, 0b10, 50, 1);
        let _ = park_acquired(&session, 0, owner_tid, &pi);
        let _ = park_waiting(&session, 1, waiter_tid, &pi);
        assert!(owner.wake(0));
        match end {
            End::Exit => one(&session, 0, 0, |_| Disposition::Exit),
            End::Panic => {
                let payload = catch_unwind(AssertUnwindSafe(|| {
                    one(&session, 0, 0, |_| panic_any("b34m-o owner panic"))
                }))
                .expect_err("owner panic must unwind");
                assert_eq!(
                    payload.downcast_ref::<&str>().copied(),
                    Some("b34m-o owner panic")
                );
            }
        }
        assert_eq!(pi.word(), waiter_tid as u32 | OWNER_DIED);
        assert_eq!(owner.effective_rank(), None);
        finish(&session, 1, waiter_tid, &pi, Ok(OwnerDied));
    }
}

#[test]
fn group_close_skips_dying_high_waiter_and_grants_survivor() {
    let session = DispatchSession::default();
    let dying = session.create_group(400).unwrap();
    let surviving = session.create_group(401).unwrap();
    let (pi, _) = make_lock(&session);
    let owner = admit(&dying, 401, 0b1, 20, 0);
    let high = admit(&dying, 402, 0b10, 90, 1);
    let survivor = admit(&surviving, 403, 0b100, 50, 2);
    let _ = park_acquired(&session, 0, 401, &pi);
    let (_high_run, high_ticket) = park_waiting(&session, 1, 402, &pi);
    let _ = park_waiting(&session, 2, 403, &pi);
    assert_eq!(pi.word(), 401 | WAITERS);
    assert_eq!(owner.effective_rank(), Some(90));
    let idle_high = session.arm_idle(1, 0).unwrap();
    let idle_survivor = session.arm_idle(2, 0).unwrap();
    assert!(dying.close());
    assert!(!dying.close());
    assert_eq!(pi.word(), 403 | OWNER_DIED);
    assert_eq!(
        (
            owner.effective_rank(),
            high.effective_rank(),
            survivor.effective_rank()
        ),
        (None, None, Some(50))
    );
    assert_eq!(idle_high.recheck(), Ok(None));
    assert_eq!(idle_survivor.recheck(), Ok(Some(WaitOutcome::Notified)));
    drop((idle_high, idle_survivor));
    assert!(!pi.cancel_wait(high_ticket));
    no_run(&session, 1, 0);
    finish(&session, 2, 403, &pi, Ok(OwnerDied));
}

#[test]
fn pending_waiter_retirement_and_tid_reuse_leave_no_stale_effect() {
    let session = DispatchSession::default();
    let group = session.create_group(500).unwrap();
    let (pi, _) = make_lock(&session);
    let owner = admit(&group, 501, 0b1, 10, 0);
    let high = admit(&group, 502, 0b10, 80, 1);
    let low = admit(&group, 503, 0b100, 50, 2);
    let _owner_run = park_acquired(&session, 0, 501, &pi);
    let (high_run, high_ticket) = park_waiting(&session, 1, 502, &pi);
    let (low_run, low_ticket) = park_waiting(&session, 2, 503, &pi);
    assert_eq!(pi.word(), 501 | WAITERS);
    assert_eq!(owner.effective_rank(), Some(80));

    assert!(high.close());
    assert_eq!(pi.word(), 501 | WAITERS);
    assert_eq!(
        (owner.effective_rank(), high.effective_rank()),
        (Some(50), None)
    );
    assert!(!pi.cancel_wait(high_ticket));
    assert_eq!(pi.take_result(high_run), None);
    no_run(&session, 1, 0);

    let _exit_task = admit(&group, 504, 0b1000, 70, 3);
    let mut exit_slot = None;
    one(&session, 3, 0, |run| {
        exit_slot = Some((run, wait_ticket(&pi, run)));
        Disposition::Exit
    });
    let (exit_run, exit_ticket) = exit_slot.unwrap();
    assert_eq!(pi.word(), 501 | WAITERS);
    assert_eq!(owner.effective_rank(), Some(50));
    assert!(!pi.cancel_wait(exit_ticket));
    assert_eq!(pi.take_result(exit_run), None);
    no_run(&session, 3, 0);

    assert!(low.close());
    assert_eq!(pi.word(), 501);
    assert_eq!(
        (owner.effective_rank(), low.effective_rank()),
        (Some(10), None)
    );
    assert!(!pi.cancel_wait(low_ticket));
    assert_eq!(pi.take_result(low_run), None);
    no_run(&session, 2, 0);

    let reused_waiter = admit(&group, 502, 0b10, 80, 1);
    let _ = park_waiting(&session, 1, 502, &pi);
    assert_eq!(pi.word(), 501 | WAITERS);
    assert_eq!(owner.effective_rank(), Some(80));
    assert!(!pi.cancel_wait(high_ticket));
    assert_eq!(pi.lock(high_run), Err(-22));
    assert!(owner.wake(0));
    one(&session, 0, 0, |run| {
        assert_eq!(run.tid(), 501);
        assert_eq!(pi.unlock(run), Ok(()));
        Disposition::Exit
    });
    assert_eq!(pi.word(), 502);
    assert_eq!(
        (owner.effective_rank(), reused_waiter.effective_rank()),
        (None, Some(80))
    );
    one(&session, 1, 0, |run| {
        assert_eq!(run.tid(), 502);
        assert_ne!(run.epoch(), high_run.epoch());
        assert_eq!(pi.take_result(run), Some(Ok(Acquired)));
        assert_eq!(pi.take_result(run), None);
        assert_eq!(pi.unlock(run), Ok(()));
        assert_eq!(pi.word(), 0);
        Disposition::Exit
    });
    assert!(group.close());
}

#[test]
fn early_publication_during_held_wait_requeues_unless_taken_inline() {
    for take_inline in [false, true] {
        let session = DispatchSession::default();
        let group = session.create_group(600).unwrap();
        let (pi, _) = make_lock(&session);
        let owner = admit(&group, 601, 0b1, 20, 0);
        let waiter = admit(&group, 602, 0b11, 10, 1);
        let _ = park_acquired(&session, 0, 601, &pi);
        let old_run = thread::scope(|scope| {
            let (wtx, wrx) = mpsc::sync_channel::<(RunTicket, PiWaitTicket)>(1);
            let (wrel_tx, wrel_rx) = mpsc::sync_channel::<()>(1);
            let s = &session;
            let p = &pi;
            let ww = scope.spawn(move || {
                run1(s, 1, 0, |run| {
                    let ticket = wait_ticket(p, run);
                    assert_eq!(s.submit_service(run, 0), Err(-16));
                    send(&wtx, (run, ticket));
                    wrel_rx.recv_timeout(WAIT).expect("release");
                    if take_inline {
                        assert_eq!(p.take_result(run), Some(Ok(Acquired)));
                        assert_eq!(p.take_result(run), None);
                    }
                    Disposition::Park
                })
            });
            let (waiter_run, ticket) = recv(&wrx);
            assert_eq!(pi.word(), 601 | WAITERS);
            assert!(owner.wake(0));
            one(&session, 0, 0, |run| {
                assert_eq!(run.tid(), 601);
                assert_eq!(pi.unlock(run), Ok(()));
                Disposition::Exit
            });
            assert!(!pi.cancel_wait(ticket));
            assert_eq!(pi.word(), 602);
            no_run(&session, 0, 1);
            send(&wrel_tx, ());
            assert_eq!(ww.join().unwrap(), 1);
            waiter_run
        });
        assert_eq!(pi.word(), 602);
        if take_inline {
            no_run(&session, 0, 1);
            assert!(waiter.wake(1));
        } else {
            assert_eq!(pi.take_result(old_run), None);
        }
        one(&session, 0, 1, |run| {
            assert_eq!(run.tid(), 602);
            assert_ne!(run.generation(), old_run.generation());
            let expected: Option<Result<PiLock, i32>> = if take_inline {
                None
            } else {
                Some(Ok(Acquired))
            };
            assert_eq!(pi.take_result(run), expected);
            assert_eq!(pi.take_result(run), None);
            assert_eq!(pi.unlock(run), Ok(()));
            assert_eq!(pi.word(), 0);
            Disposition::Exit
        });
    }
}

#[test]
fn paused_wake_honors_affinity_and_publication_clock() {
    let session = DispatchSession::default();
    let owner_group = session.create_group(700).unwrap();
    let waiter_group = session.create_group(701).unwrap();
    let (pi, clock) = make_lock(&session);
    let owner = admit(&owner_group, 701, 0b1, 20, 0);
    let waiter = admit(&waiter_group, 702, 0b100, 10, 0);
    let _ = park_acquired(&session, 0, 701, &pi);
    let _ = park_waiting(&session, 2, 702, &pi);
    assert_eq!(pi.word(), 701 | WAITERS);
    let pause = waiter_group.pause_memory().expect("pause waiter MM");
    let idle_allowed = session.arm_idle(2, 0).unwrap();
    let idle_other = session.arm_idle(1, 0).unwrap();
    clock.store(500, Ordering::SeqCst);
    assert!(owner.close());
    assert_eq!(pi.word(), 702 | OWNER_DIED);
    assert_eq!(
        (idle_allowed.recheck(), idle_other.recheck()),
        (Ok(None), Ok(None))
    );
    no_run(&session, 2, 500);
    assert_eq!(waiter.effective_rank(), Some(10));
    clock.store(1000, Ordering::SeqCst);
    drop(pause);
    assert_eq!(idle_allowed.recheck(), Ok(Some(WaitOutcome::Notified)));
    assert_eq!(idle_other.recheck(), Ok(None));
    drop((idle_allowed, idle_other));
    let _rival = owner_group
        .admit(703, 703, spec(0b100, 50, 500, 1))
        .unwrap();
    one(&session, 2, 599, |run| {
        assert_eq!(run.tid(), 703);
        Disposition::Requeue
    });
    one(&session, 2, 600, |run| {
        assert_eq!(run.tid(), 702);
        assert_eq!(pi.take_result(run), Some(Ok(OwnerDied)));
        assert_eq!(pi.unlock(run), Ok(()));
        assert_eq!(pi.word(), 0);
        Disposition::Exit
    });
    one(&session, 2, 601, |run| {
        assert_eq!(run.tid(), 703);
        Disposition::Exit
    });
    no_run(&session, 2, 602);
}

#[test]
fn cancel_unlock_race_has_only_legal_once_outcomes() {
    let session = DispatchSession::default();
    let group = session.create_group(800).unwrap();
    let (pi, _) = make_lock(&session);
    let owner = admit(&group, 801, 0b1, 10, 0);
    let waiter = admit(&group, 802, 0b10, 80, 1);
    let _ = park_acquired(&session, 0, 801, &pi);
    let (_waiter_run, ticket) = park_waiting(&session, 1, 802, &pi);
    assert_eq!(pi.word(), 801 | WAITERS);
    assert_eq!(owner.effective_rank(), Some(80));
    assert_eq!(waiter.effective_rank(), Some(80));
    assert!(!waiter.wake(0));
    no_run(&session, 1, 0);
    assert!(owner.wake(0));
    let mut canceled = None;
    one(&session, 0, 0, |run| {
        assert_eq!(run.tid(), 801);
        let p = &pi;
        let result = race(move || p.unlock(run), move || p.cancel_wait(ticket));
        assert_eq!(result.0, Ok(()));
        canceled = Some(result.1);
        assert_eq!(owner.effective_rank(), Some(10));
        assert_eq!(waiter.effective_rank(), Some(80));
        assert_eq!(pi.word(), if result.1 { 0 } else { 802 });
        assert!(!pi.cancel_wait(ticket));
        Disposition::Exit
    });
    let canceled = canceled.expect("race result");
    let expected = if canceled { Err(-4) } else { Ok(Acquired) };
    finish(&session, 1, 802, &pi, expected);
    assert_eq!(pi.word(), 0);
    no_run(&session, 1, 1);
    assert!(!waiter.close());
}

#[test]
fn waiter_close_and_grant_race_transfers_or_selects_survivor() {
    let session = DispatchSession::default();
    let group = session.create_group(810).unwrap();
    let (pi, _) = make_lock(&session);
    let owner = admit(&group, 811, 0b1, 10, 0);
    let first = admit(&group, 812, 0b10, 80, 1);
    let second = admit(&group, 813, 0b100, 50, 2);
    let _ = park_acquired(&session, 0, 811, &pi);
    let (_first_run, first_ticket) = park_waiting(&session, 1, 812, &pi);
    let (second_run, _second_ticket) = park_waiting(&session, 2, 813, &pi);
    assert_eq!(pi.word(), 811 | WAITERS);
    assert_eq!(owner.effective_rank(), Some(80));
    assert_eq!(
        (first.effective_rank(), second.effective_rank()),
        (Some(80), Some(50))
    );
    assert!(owner.wake(0));
    let mut died = None;
    one(&session, 0, 0, |run| {
        assert_eq!(run.tid(), 811);
        let p = &pi;
        let first_ref = &first;
        let (unlock, closed) = race(move || p.unlock(run), move || first_ref.close());
        assert_eq!((unlock, closed), (Ok(()), true));
        assert_eq!(owner.effective_rank(), Some(10));
        assert_eq!(
            (first.effective_rank(), second.effective_rank()),
            (None, Some(50))
        );
        let word = pi.word();
        let observed = word & OWNER_DIED != 0;
        assert_eq!(word, if observed { 813 | OWNER_DIED } else { 813 });
        assert!(!pi.cancel_wait(first_ticket));
        assert!(!first.close());
        died = Some(observed);
        Disposition::Exit
    });
    let died = died.expect("death outcome");
    assert_eq!(pi.take_result(second_run), None);
    one(&session, 2, 0, |run| {
        assert_eq!(run.tid(), 813);
        assert_eq!(pi.unlock(run), Err(-16));
        assert_eq!(session.take_service_result(run), None);
        let expected: Result<PiLock, i32> = if died { Ok(OwnerDied) } else { Ok(Acquired) };
        assert_eq!(pi.take_result(run), Some(expected));
        assert_eq!(pi.take_result(run), None);
        assert_eq!(pi.unlock(run), Ok(()));
        assert_eq!(pi.word(), 0);
        Disposition::Exit
    });
    assert_eq!(pi.word(), 0);
    no_run(&session, 1, 1);
    assert!(!second.close());
}
