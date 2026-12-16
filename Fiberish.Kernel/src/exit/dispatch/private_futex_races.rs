//! B34y-za controlled ordinary private futex race acceptance tests.
//! Uses only public `crate::resident` capabilities and std threads.
use crate::resident::FutexWait::{Retry, Waiting};
use crate::resident::{
    DeadlineResult, DispatchGroup, DispatchSession, DispatchTask, Disposition, FutexWait,
    FutexWaitTicket, ReadySpec, RunTicket, WaitOutcome,
};
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::sync::atomic::{AtomicU32, Ordering};
use std::sync::mpsc::{self, Receiver, RecvTimeoutError, SyncSender};
use std::thread;
use std::time::Duration;

const WAIT: Duration = Duration::from_secs(5);
const ADDR: u64 = 0x1000;
const MASK: u32 = 1;
const WORD: u32 = 7;

fn setup(tgid: i32) -> (DispatchSession, DispatchGroup) {
    let session = DispatchSession::default();
    let group = session.create_group(tgid).expect("group");
    (session, group)
}

fn admit(group: &DispatchGroup, tid: i32, engine: u64, allowed: u64) -> DispatchTask {
    let spec = ReadySpec {
        allowed,
        rank: 10,
        since: 0,
        order: 0,
    };
    group.admit(tid, engine, spec).expect("admit")
}

fn recv<T>(rx: &Receiver<T>) -> T {
    match rx.recv_timeout(WAIT) {
        Ok(value) => value,
        Err(RecvTimeoutError::Disconnected) => panic!("bounded channel disconnected"),
        Err(RecvTimeoutError::Timeout) => panic!("bounded channel timed out"),
    }
}

fn send<T>(tx: &SyncSender<T>, value: T) {
    tx.try_send(value).expect("bounded channel capacity");
}

fn await_release(rx: &Receiver<Disposition>) -> Disposition {
    match rx.recv_timeout(WAIT) {
        Ok(disposition) => disposition,
        Err(RecvTimeoutError::Disconnected) => Disposition::Exit,
        Err(RecvTimeoutError::Timeout) => panic!("held callback release timed out"),
    }
}

fn expect_one(s: &DispatchSession, lane: u32, now: i64, f: impl FnMut(RunTicket) -> Disposition) {
    assert_eq!(s.run_ready(lane, 1, || now, f), 1, "expected dispatch");
}

fn expect_none(s: &DispatchSession, lane: u32, now: i64) {
    let none = s.run_ready(lane, 1, || now, |_| panic!("unexpected ready task"));
    assert_eq!(none, 0, "unexpected lane {lane} dispatch");
}

fn expect_no_dispatch(s: &DispatchSession, lanes: &[u32], now: i64) {
    for &lane in lanes {
        expect_none(s, lane, now);
    }
}

fn race<A: Send, B: Send>(
    first: impl FnOnce() -> A + Send,
    second: impl FnOnce() -> B + Send,
) -> (A, B) {
    thread::scope(|scope| {
        let (ready_tx, ready_rx) = mpsc::sync_channel::<()>(2);
        let (first_go_tx, first_go_rx) = mpsc::sync_channel::<()>(1);
        let (second_go_tx, second_go_rx) = mpsc::sync_channel::<()>(1);
        let first_ready = ready_tx.clone();
        let first_worker = scope.spawn(move || {
            send(&first_ready, ());
            recv(&first_go_rx);
            first()
        });
        let second_ready = ready_tx.clone();
        let second_worker = scope.spawn(move || {
            send(&second_ready, ());
            recv(&second_go_rx);
            second()
        });
        drop(ready_tx);
        recv(&ready_rx);
        recv(&ready_rx);
        send(&first_go_tx, ());
        send(&second_go_tx, ());
        drop((first_go_tx, second_go_tx));
        let first_out = first_worker.join().expect("first raced worker");
        let second_out = second_worker.join().expect("second raced worker");
        (first_out, second_out)
    })
}

fn waiting(result: Result<FutexWait, i32>) -> FutexWaitTicket {
    match result {
        Ok(Waiting(ticket)) => ticket,
        other => panic!("expected waiting futex wait, got {other:?}"),
    }
}

fn no_read() -> Option<u32> {
    panic!("rejected wait must not invoke read")
}

fn wait_value(
    g: &DispatchGroup,
    run: RunTicket,
    expected: u32,
    deadline: Option<i64>,
    value: u32,
) -> Result<FutexWait, i32> {
    g.wait_private_futex(run, ADDR, expected, MASK, deadline, || Some(value))
}

fn wake_word(g: &DispatchGroup, count: i32, now: i64) -> Result<usize, i32> {
    g.wake_private_futex(ADDR, MASK, count, now)
}

type Outcome = (FutexWaitTicket, Result<(), i32>);

fn exit_result(s: &DispatchSession, lane: u32, now: i64, expected: Outcome) {
    expect_one(s, lane, now, |run| {
        assert_eq!(s.take_futex_result(run), Some(expected));
        assert_eq!(s.take_futex_result(run), None);
        Disposition::Exit
    });
}

fn assert_rejected(g: &DispatchGroup, run: RunTicket, address: u64, mask: u32) {
    let rejected = g.wait_private_futex(run, address, WORD, mask, None, no_read);
    assert_eq!(rejected, Err(-22));
}

fn park_waiter(
    session: &DispatchSession,
    group: &DispatchGroup,
    lane: u32,
    deadline: Option<i64>,
    word: u32,
) -> (RunTicket, FutexWaitTicket) {
    let mut parked = None;
    expect_one(session, lane, 0, |run| {
        let ticket = waiting(wait_value(group, run, word, deadline, word));
        parked = Some((run, ticket));
        Disposition::Park
    });
    parked.expect("parked futex waiter")
}

#[test]
fn compare_window_and_slot_contracts() {
    let (session, group) = setup(100);
    let _task = admit(&group, 101, 1, 0b1);
    let word = AtomicU32::new(WORD);
    let (entered_tx, entered_rx) = mpsc::sync_channel::<()>(1);
    let (s, g, w) = (&session, &group, &word);
    thread::scope(|scope| {
        let (release_tx, release_rx) = mpsc::sync_channel::<()>(1);
        let worker = scope.spawn(move || {
            let mut ticket = None;
            expect_one(s, 0, 0, |run| {
                let mut reads = 0;
                let first = g.wait_private_futex(run, ADDR, WORD, MASK, Some(80), || {
                    reads += 1;
                    let old = w.load(Ordering::SeqCst);
                    entered_tx.try_send(()).expect("read entered");
                    recv(&release_rx);
                    Some(old)
                });
                assert_eq!((reads, first), (1, Ok(Retry)));
                assert_eq!(s.take_futex_result(run), None, "retry published a result");
                assert_eq!(s.next_deadline(), None, "retry left a timer");
                let changed = w.load(Ordering::SeqCst);
                assert_eq!(wait_value(g, run, WORD, None, changed), Err(-11));
                assert_eq!(
                    s.take_futex_result(run),
                    None,
                    "mismatch published a result"
                );
                ticket = Some(waiting(wait_value(g, run, 9, Some(100), 9)));
                Disposition::Park
            });
            ticket.expect("ticket")
        });
        recv(&entered_rx);
        word.store(9, Ordering::SeqCst);
        assert_eq!(wake_word(&group, 1, 10), Ok(0));
        send(&release_tx, ());
        let ticket = worker.join().expect("compare window worker");
        assert_eq!(session.next_deadline(), Some(100));
        assert_eq!(wake_word(&group, 1, 20), Ok(1));
        assert_eq!(session.next_deadline(), None);
        exit_result(&session, 0, 20, (ticket, Ok(())));
    });

    let (session, group) = setup(200);
    let other = session.create_group(201).expect("other group");
    let _task = admit(&group, 201, 1, 0b1);
    let mut parked = None;
    expect_one(&session, 0, 0, |run| {
        let mut reads = 0;
        let first = group.wait_private_futex(run, ADDR, 5, MASK, None, || {
            reads += 1;
            assert_eq!(group.wake_private_futex(ADDR + 4, MASK, 1, 5), Ok(0));
            assert_eq!(other.wake_private_futex(ADDR, MASK, 1, 5), Ok(0));
            Some(5)
        });
        assert_eq!((reads, first), (1, Ok(Retry)));
        let second = group.wait_private_futex(run, ADDR, 5, MASK, None, || {
            assert_eq!(group.wake_private_futex(ADDR, MASK, 0, 6), Ok(0));
            assert_eq!(group.wake_private_futex(ADDR + 1, MASK, 1, 6), Err(-22));
            assert_eq!(group.wake_private_futex(ADDR, 0, 1, 6), Err(-22));
            assert_eq!(group.wake_private_futex(ADDR, MASK, -1, 6), Err(-22));
            Some(5)
        });
        parked = Some(waiting(second));
        Disposition::Park
    });
    let ticket = parked.expect("ticket");
    assert_eq!(wake_word(&group, 1, 10), Ok(1));
    exit_result(&session, 0, 10, (ticket, Ok(())));
    expect_no_dispatch(&session, &[0, 1], 11);

    let (session, group) = setup(300);
    let _task = admit(&group, 301, 1, 0b1);
    let mut inner = None;
    expect_one(&session, 0, 0, |run| {
        let mut reads = 0;
        let outer = group.wait_private_futex(run, ADDR, WORD, MASK, None, || {
            reads += 1;
            inner = Some(session.arm_deadline(run, 100).expect("inner deadline"));
            Some(WORD)
        });
        assert_eq!((reads, outer), (1, Err(-16)));
        let inner_ticket = inner.expect("inner deadline installed");
        assert_eq!(session.next_deadline(), Some(100));
        assert_eq!(session.advance_deadlines(100), 1);
        let taken = session.take_deadline(run);
        assert_eq!(taken, Some((inner_ticket, DeadlineResult::Expired)));
        Disposition::Exit
    });
    assert_eq!(session.next_deadline(), None);
}

#[test]
fn close_and_rebind_during_read_returns_stale_without_touching_fresh_wait() {
    let (session, group) = setup(400);
    let old_task = admit(&group, 401, 1, 0b1);
    let (entered_tx, entered_rx) = mpsc::sync_channel::<()>(1);
    let (s, g) = (&session, &group);
    thread::scope(|scope| {
        let (release_tx, release_rx) = mpsc::sync_channel::<()>(1);
        let worker = scope.spawn(move || {
            let mut old_run = None;
            let mut result = None;
            expect_one(s, 0, 0, |run| {
                old_run = Some(run);
                result = Some(g.wait_private_futex(run, ADDR, 5, MASK, None, || {
                    entered_tx.try_send(()).expect("read entered");
                    recv(&release_rx);
                    Some(5)
                }));
                Disposition::Exit
            });
            (old_run.expect("old run"), result.expect("old"))
        });
        recv(&entered_rx);
        assert!(old_task.close());
        let _fresh_task = admit(&group, 401, 2, 0b10);
        let mut fresh = None;
        expect_one(&session, 1, 1, |run| {
            fresh = Some((run, waiting(wait_value(&group, run, 5, Some(200), 5))));
            Disposition::Park
        });
        let (fresh_run, fresh_ticket) = fresh.expect("fresh wait");
        send(&release_tx, ());
        let (old_run, old_result) = worker.join().expect("stale worker");
        assert_eq!(old_result, Err(-22));
        assert_ne!(fresh_run.epoch(), old_run.epoch());
        assert_rejected(&group, old_run, ADDR, MASK);
        assert_eq!(session.next_deadline(), Some(200));
        expect_no_dispatch(&session, &[0, 1], 50);
        assert_eq!(wake_word(&group, 1, 60), Ok(1));
        exit_result(&session, 1, 60, (fresh_ticket, Ok(())));
        assert_eq!(session.advance_deadlines(1000), 0);
    });
}

#[test]
fn timed_waiter_races_pick_single_legal_winner_and_clean_up() {
    for scenario in 0..3 {
        let tid = 501 + scenario;
        let (session, group) = setup(500 + scenario);
        let _task = admit(&group, tid, 1, 0b1);
        let (_run, ticket) = park_waiter(&session, &group, 0, Some(100), WORD);
        let (s, g) = (&session, &group);
        let expected = match scenario {
            0 => match race(
                move || wake_word(g, 1, 10),
                move || s.advance_deadlines(100),
            ) {
                (Ok(1), 0) => Ok(()),
                (Ok(0), 1) => Err(-110),
                other => panic!("illegal wake/expiry winners: {other:?}"),
            },
            1 => match race(
                move || s.interrupt_futex(ticket, 10),
                move || wake_word(g, 1, 10),
            ) {
                (true, Ok(0)) => Err(-4),
                (false, Ok(1)) => Ok(()),
                other => panic!("illegal interrupt/wake winners: {other:?}"),
            },
            _ => match race(
                move || s.interrupt_futex(ticket, 10),
                move || s.advance_deadlines(100),
            ) {
                (true, 0) => Err(-4),
                (false, 1) => Err(-110),
                other => panic!("illegal interrupt/expiry winners: {other:?}"),
            },
        };
        assert_eq!(session.next_deadline(), None, "race left a deadline");
        assert_eq!(session.advance_deadlines(150), 0, "race left an expiry");
        assert_eq!(wake_word(&group, 1, 150), Ok(0), "race left a waiter");
        assert!(!session.interrupt_futex(ticket, 150), "race left a ticket");
        expect_one(&session, 0, 150, |run| {
            assert_eq!(run.tid(), tid);
            assert_eq!(session.take_futex_result(run), Some((ticket, expected)));
            assert_eq!(session.take_futex_result(run), None);
            Disposition::Exit
        });
        expect_no_dispatch(&session, &[0, 1], 151);
    }
}

#[test]
fn terminal_exit_and_unwind_clean_pending_and_published_futex_waits() {
    for case in 0..8 {
        let unwind = case & 1 != 0;
        let timed = case & 2 != 0;
        let published = case & 4 != 0;
        let (session, group) = setup(600 + case);
        let task = admit(&group, 601, 1, 0b1);
        let mut old_run = None;
        let mut ticket = None;
        let mut idle = None;
        let caught = catch_unwind(AssertUnwindSafe(|| {
            expect_one(&session, 0, 0, |run| {
                old_run = Some(run);
                idle = session.arm_idle(1, 0);
                let deadline = if timed { Some(220) } else { None };
                ticket = Some(waiting(wait_value(&group, run, WORD, deadline, WORD)));
                if published {
                    assert_eq!(wake_word(&group, 1, 50), Ok(1));
                    assert_eq!(session.next_deadline(), None);
                }
                if unwind {
                    panic!("unwind private futex");
                }
                Disposition::Exit
            });
        }));
        match (unwind, caught) {
            (true, Err(payload)) => assert_eq!(
                payload.downcast_ref::<&'static str>().copied(),
                Some("unwind private futex")
            ),
            (true, Ok(())) => panic!("unwind expected"),
            (false, Ok(())) => {}
            (false, Err(_)) => panic!("terminal Exit panicked"),
        }
        let idle = idle.expect("lane 1 idle");
        assert_eq!(idle.recheck(), Ok(None));
        drop(idle);
        let (ticket, old_run) = (ticket.expect("ticket"), old_run.expect("run"));
        assert_eq!(session.next_deadline(), None);
        assert_eq!(session.advance_deadlines(1000), 0);
        assert_eq!(wake_word(&group, 1, 1000), Ok(0));
        assert!(!session.interrupt_futex(ticket, 1000));
        assert_eq!(session.take_futex_result(old_run), None);
        expect_no_dispatch(&session, &[0, 1], 1000);
        assert!(!task.wake(1001));
    }
}

#[test]
fn close_while_running_cleans_pending_and_unread_futex_without_wake() {
    for case in 0..2 {
        let with_unread = case == 1;
        let (session, group) = setup(700 + case);
        let task = admit(&group, 701, 1, 0b1);
        thread::scope(|scope| {
            let (run_tx, run_rx) = mpsc::sync_channel::<(RunTicket, FutexWaitTicket)>(1);
            let (release_tx, release_rx) = mpsc::sync_channel::<Disposition>(1);
            let (s, g) = (&session, &group);
            let worker = scope.spawn(move || {
                expect_one(s, 0, 0, |run| {
                    let ticket = waiting(wait_value(g, run, WORD, Some(180), WORD));
                    run_tx.try_send((run, ticket)).expect("held run");
                    await_release(&release_rx)
                });
            });
            let (run, ticket) = recv(&run_rx);
            let idle = session.arm_idle(1, 0).expect("lane 1 idle");
            if with_unread {
                assert_eq!(session.advance_deadlines(180), 1);
                assert_eq!(idle.recheck(), Ok(None));
            }
            assert!(task.close());
            if !with_unread {
                assert_eq!(session.advance_deadlines(180), 0);
            }
            send(&release_tx, Disposition::Requeue);
            worker.join().expect("held worker");
            assert_eq!(idle.recheck(), Ok(None));
            drop(idle);
            assert_eq!(session.next_deadline(), None);
            assert_eq!(session.advance_deadlines(300), 0);
            assert_eq!(wake_word(&group, 1, 300), Ok(0));
            assert!(!session.interrupt_futex(ticket, 300));
            assert_eq!(session.take_futex_result(run), None);
            expect_no_dispatch(&session, &[0, 1], 300);
        });
    }
}

#[test]
fn group_close_and_foreign_session_contracts() {
    let (session, group) = setup(800);
    let _timed_task = admit(&group, 801, 1, 0b1);
    let _untimed_task = admit(&group, 802, 2, 0b1);
    let (timed_run, timed_ticket) = park_waiter(&session, &group, 0, Some(100), WORD);
    let (untimed_run, untimed_ticket) = park_waiter(&session, &group, 0, None, 9);
    let idle0 = session.arm_idle(0, 0).expect("lane 0 idle");
    assert!(group.close());
    assert_eq!(session.next_deadline(), None);
    assert_rejected(&group, timed_run, ADDR, MASK);
    assert!(!session.interrupt_futex(timed_ticket, 5));
    assert!(!session.interrupt_futex(untimed_ticket, 5));
    assert_eq!(session.take_futex_result(timed_run), None);
    assert_eq!(session.take_futex_result(untimed_run), None);
    assert_eq!(idle0.recheck(), Ok(None));
    drop(idle0);
    expect_no_dispatch(&session, &[0, 1], 100);
    let replacement_group = session.create_group(800).expect("reuse tgid");
    let _replacement_task = admit(&replacement_group, 801, 5, 0b1);
    let mut replacement = None;
    expect_one(&session, 0, 10, |run| {
        assert_eq!((run.tid(), run.engine()), (801, 5));
        assert_ne!(run.epoch(), timed_run.epoch());
        assert_rejected(&replacement_group, timed_run, ADDR, MASK);
        let ticket = waiting(wait_value(&replacement_group, run, WORD, Some(200), WORD));
        assert_ne!(ticket, timed_ticket);
        replacement = Some((run, ticket));
        Disposition::Park
    });
    let (new_run, new_ticket) = replacement.expect("replacement");
    assert_eq!(session.next_deadline(), Some(200));
    assert_eq!(wake_word(&group, 1, 90), Err(-22));
    assert_eq!(session.take_futex_result(new_run), None);
    expect_no_dispatch(&session, &[0, 1], 90);
    assert_eq!(
        session.advance_deadlines(100),
        0,
        "stale timer expired work"
    );
    assert!(!session.interrupt_futex(timed_ticket, 101));
    assert!(!session.interrupt_futex(untimed_ticket, 102));
    assert_eq!(session.next_deadline(), Some(200));
    assert_eq!(wake_word(&replacement_group, 1, 104), Ok(1));
    exit_result(&session, 0, 104, (new_ticket, Ok(())));
    assert_eq!(session.advance_deadlines(1000), 0);

    let session_a = DispatchSession::default();
    let session_b = DispatchSession::default();
    let group_a = session_a.create_group(900).expect("group A");
    let group_b = session_b.create_group(900).expect("group B");
    let _task_a = admit(&group_a, 901, 1, 0b1);
    let _task_b = admit(&group_b, 901, 1, 0b1);
    let other_group_a = session_a.create_group(901).expect("other group A");
    expect_one(&session_a, 0, 0, |run_a| {
        expect_one(&session_b, 0, 0, |run_b| {
            assert_eq!(
                (
                    run_a.tid(),
                    run_a.epoch(),
                    run_a.engine(),
                    run_a.lane(),
                    run_a.generation()
                ),
                (
                    run_b.tid(),
                    run_b.epoch(),
                    run_b.engine(),
                    run_b.lane(),
                    run_b.generation()
                )
            );
            assert_rejected(&group_a, run_b, ADDR, MASK);
            assert_rejected(&group_b, run_a, ADDR, MASK);
            assert_rejected(&other_group_a, run_a, ADDR, MASK);
            assert_rejected(&group_a, run_a, ADDR + 1, MASK);
            assert_rejected(&group_a, run_a, ADDR, 0);
            let ticket_a = waiting(wait_value(&group_a, run_a, WORD, None, WORD));
            let ticket_b = waiting(wait_value(&group_b, run_b, WORD, None, WORD));
            assert_ne!(ticket_a, ticket_b);
            assert!(!session_a.interrupt_futex(ticket_b, 5));
            assert!(!session_b.interrupt_futex(ticket_a, 5));
            assert_eq!(session_a.take_futex_result(run_b), None);
            assert_eq!(wake_word(&other_group_a, 1, 6), Ok(0));
            assert_eq!(session_a.take_futex_result(run_a), None);
            assert_eq!(wake_word(&group_b, 1, 7), Ok(1));
            assert_eq!(session_a.take_futex_result(run_a), None);
            assert_eq!(
                session_b.take_futex_result(run_a),
                None,
                "foreign run consumed B result"
            );
            assert_eq!(session_b.take_futex_result(run_b), Some((ticket_b, Ok(()))));
            assert_eq!(session_b.take_futex_result(run_b), None);
            assert_eq!(wake_word(&group_a, 1, 8), Ok(1));
            assert_eq!(
                session_a.take_futex_result(run_b),
                None,
                "foreign run consumed A result"
            );
            assert_eq!(session_a.take_futex_result(run_a), Some((ticket_a, Ok(()))));
            assert_eq!(session_a.take_futex_result(run_a), None);
            Disposition::Exit
        });
        Disposition::Exit
    });
}

#[test]
fn paused_mm_and_early_wake_hold_dispatch_until_release_and_retirement() {
    let (session, group) = setup(1000);
    let _task = admit(&group, 1001, 1, 0b101);
    let (_run, ticket) = park_waiter(&session, &group, 0, None, WORD);
    let pause = group.pause_memory().expect("pause memory");
    let idle_eligible = session.arm_idle(2, 0).expect("lane 2 idle");
    let idle_other = session.arm_idle(1, 0).expect("lane 1 idle");
    assert_eq!(wake_word(&group, 1, 10), Ok(1));
    assert_eq!(idle_eligible.recheck(), Ok(None));
    assert_eq!(idle_other.recheck(), Ok(None));
    drop(idle_eligible);
    expect_none(&session, 2, 10);
    let idle_eligible = session.arm_idle(2, 0).expect("lane 2 idle while paused");
    assert_eq!(idle_eligible.recheck(), Ok(None));
    drop(pause);
    assert_eq!(idle_eligible.recheck(), Ok(Some(WaitOutcome::Notified)));
    assert_eq!(idle_other.recheck(), Ok(None));
    drop((idle_eligible, idle_other));
    exit_result(&session, 2, 20, (ticket, Ok(())));

    let (session, group) = setup(1100);
    let _task = admit(&group, 1101, 1, 0b11);
    let (s, g) = (&session, &group);
    thread::scope(|scope| {
        let (wait_tx, wait_rx) = mpsc::sync_channel::<(RunTicket, FutexWaitTicket)>(1);
        let (release_tx, release_rx) = mpsc::sync_channel::<Disposition>(1);
        let worker = scope.spawn(move || {
            expect_one(s, 0, 0, |run| {
                let ticket = waiting(wait_value(g, run, WORD, None, WORD));
                wait_tx.try_send((run, ticket)).expect("early wait");
                await_release(&release_rx)
            });
        });
        let (_old_run, ticket) = recv(&wait_rx);
        let idle = session.arm_idle(1, 0).expect("lane 1 idle");
        assert_eq!(wake_word(&group, 1, 10), Ok(1));
        assert_eq!(idle.recheck(), Ok(None));
        drop(idle);
        expect_none(&session, 1, 10);
        let idle = session.arm_idle(1, 10).expect("lane 1 idle before release");
        assert_eq!(idle.recheck(), Ok(None));
        send(&release_tx, Disposition::Park);
        worker.join().expect("held worker");
        assert_eq!(idle.recheck(), Ok(Some(WaitOutcome::Notified)));
        drop(idle);
        exit_result(&session, 1, 10, (ticket, Ok(())));
        expect_no_dispatch(&session, &[0, 1], 1001);
    });
}
