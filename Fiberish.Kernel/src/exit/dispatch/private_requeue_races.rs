//! B34ze-zg controlled ordinary private futex requeue race acceptance tests.
//! Uses only public `crate::resident` capabilities and std scoped threads.
use crate::resident::FutexWait::Waiting;
use crate::resident::{
    DispatchGroup, DispatchSession, DispatchTask, Disposition, FutexWait, FutexWaitTicket,
    ReadySpec, RunTicket, WaitOutcome,
};
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::sync::mpsc::{self, Receiver, RecvTimeoutError, SyncSender};
use std::thread;
use std::time::Duration;

const WAIT: Duration = Duration::from_secs(5);
const A: u64 = 0x1000;
const B: u64 = 0x2000;
const C: u64 = 0x3000;
const D: u64 = 0x4000;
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
    rx.recv_timeout(WAIT)
        .unwrap_or_else(|error| panic!("bounded channel: {error:?}"))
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

fn wait_at(
    g: &DispatchGroup,
    run: RunTicket,
    address: u64,
    word: u32,
    mask: u32,
    deadline: Option<i64>,
) -> Result<FutexWait, i32> {
    g.wait_private_futex(run, address, word, mask, deadline, || Some(word))
}

fn requeue(
    g: &DispatchGroup,
    source: u64,
    target: u64,
    wake: i32,
    moves: i32,
    now: i64,
) -> Result<usize, i32> {
    g.requeue_private_futex(source, target, wake, moves, None, now)
}

type Outcome = (FutexWaitTicket, Result<(), i32>);

fn exit_result(s: &DispatchSession, lane: u32, now: i64, expected: Outcome) {
    expect_one(s, lane, now, |run| {
        assert_eq!(s.take_futex_result(run), Some(expected));
        assert_eq!(s.take_futex_result(run), None);
        Disposition::Exit
    });
}

type ReadyResult = (i32, FutexWaitTicket, Result<(), i32>);

fn expect_ready(s: &DispatchSession, lane: u32, now: i64, count: u32) -> Vec<ReadyResult> {
    let mut out = Vec::new();
    let ran = s.run_ready(
        lane,
        count,
        || now,
        |run| {
            let (ticket, result) = s.take_futex_result(run).expect("published futex result");
            assert_eq!(s.take_futex_result(run), None);
            out.push((run.tid(), ticket, result));
            Disposition::Exit
        },
    );
    assert_eq!(ran, count, "expected {count} ready task(s)");
    out
}

fn park_waiter_at(
    session: &DispatchSession,
    group: &DispatchGroup,
    address: u64,
    mask: u32,
    deadline: Option<i64>,
    word: u32,
) -> (RunTicket, FutexWaitTicket) {
    let mut parked = None;
    expect_one(session, 0, 0, |run| {
        let ticket = waiting(wait_at(group, run, address, word, mask, deadline));
        parked = Some((run, ticket));
        Disposition::Park
    });
    parked.expect("parked futex waiter")
}

fn identity(run: RunTicket) -> (i32, u64, u64, u32, u64) {
    (
        run.tid(),
        run.epoch(),
        run.engine(),
        run.lane(),
        run.generation(),
    )
}

fn assert_no_residue(
    s: &DispatchSession,
    g: &DispatchGroup,
    ticket: FutexWaitTicket,
    keys: &[u64],
    live: bool,
    now: i64,
) {
    assert_eq!(s.next_deadline(), None);
    assert_eq!(s.advance_deadlines(now), 0);
    let expected = if live { Ok(0) } else { Err(-22) };
    for &key in keys {
        assert_eq!(g.wake_private_futex(key, MASK, 1, now), expected);
    }
    assert!(!s.interrupt_futex(ticket, now));
    expect_no_dispatch(s, &[0, 1], now + 1);
}

#[test]
fn parked_timed_move_races_source_wake_once() {
    let (session, group) = setup(400);
    admit(&group, 401, 1, 0b1);
    let (_, ticket) = park_waiter_at(&session, &group, A, MASK, Some(100), WORD);
    let g = &group;
    let (moved, woken) = race(
        move || requeue(g, A, B, 0, 1, 10),
        move || g.wake_private_futex(A, MASK, 1, 10),
    );
    match (moved, woken) {
        (Ok(1), Ok(0)) => {
            assert_eq!(session.next_deadline(), Some(100));
            assert_eq!(group.wake_private_futex(A, MASK, 1, 12), Ok(0));
            assert_eq!(group.wake_private_futex(B, MASK, 1, 20), Ok(1));
        }
        (Ok(0), Ok(1)) => assert_eq!(session.next_deadline(), None),
        other => panic!("illegal move/wake winners: {other:?}"),
    }
    exit_result(&session, 0, 20, (ticket, Ok(())));
    assert_no_residue(&session, &group, ticket, &[A, B], true, 100);
}

#[test]
fn parked_timed_move_races_interrupt_and_expiry_once() {
    for expiry in [false, true] {
        let (session, group) = setup(500 + expiry as i32);
        admit(&group, 501, 1, 0b1);
        let (_, ticket) = park_waiter_at(&session, &group, A, MASK, Some(100), WORD);
        let (s, g) = (&session, &group);
        let (moved, expected) = if expiry {
            let (moved, expired) = race(
                move || requeue(g, A, B, 0, 1, 10),
                move || s.advance_deadlines(100),
            );
            assert_eq!(expired, 1, "expiry must run exactly once");
            (moved, Err(-110))
        } else {
            let (moved, interrupted) = race(
                move || requeue(g, A, B, 0, 1, 10),
                move || s.interrupt_futex(ticket, 10),
            );
            assert!(interrupted, "interrupt must still find the moved waiter");
            (moved, Err(-4))
        };
        assert!(
            matches!(moved, Ok(0) | Ok(1)),
            "illegal move result: {moved:?}"
        );
        exit_result(&session, 0, 20, (ticket, expected));
        assert_no_residue(&session, &group, ticket, &[A, B], true, 100);
    }
}

#[test]
fn opposite_moves_keep_one_fifo_order_at_the_final_key() {
    let (session, group) = setup(600);
    admit(&group, 601, 1, 0b1);
    admit(&group, 602, 2, 0b1);
    let (run_a, ticket_a) = park_waiter_at(&session, &group, A, MASK, None, WORD);
    let (run_b, ticket_b) = park_waiter_at(&session, &group, B, MASK, None, WORD);
    let (tid_a, tid_b) = (run_a.tid(), run_b.tid());
    let g = &group;
    let (first, second) = race(
        move || requeue(g, A, B, 0, 2, 10),
        move || requeue(g, B, A, 0, 2, 10),
    );
    let (final_key, other_key, order) = match (first, second) {
        (Ok(1), Ok(2)) => (A, B, [(tid_b, ticket_b), (tid_a, ticket_a)]),
        (Ok(2), Ok(1)) => (B, A, [(tid_a, ticket_a), (tid_b, ticket_b)]),
        other => panic!("illegal opposite move winners: {other:?}"),
    };
    assert_eq!(group.wake_private_futex(other_key, MASK, 2, 20), Ok(0));
    assert_eq!(group.wake_private_futex(final_key, MASK, 2, 20), Ok(2));
    let results = expect_ready(&session, 0, 20, 2);
    let expected = vec![
        (order[0].0, order[0].1, Ok(())),
        (order[1].0, order[1].1, Ok(())),
    ];
    assert_eq!(results, expected);
    assert!(!session.interrupt_futex(ticket_a, 21));
    assert!(!session.interrupt_futex(ticket_b, 21));
    assert_no_residue(&session, &group, ticket_a, &[A, B], true, 21);
}

#[test]
fn held_running_wait_moves_without_side_effects_and_wakes_on_peer_lane() {
    let (session, group) = setup(700);
    let task = admit(&group, 701, 1, 0b11);
    thread::scope(|scope| {
        let (wait_tx, wait_rx) = mpsc::sync_channel::<(RunTicket, FutexWaitTicket)>(1);
        let (release_tx, release_rx) = mpsc::sync_channel::<Disposition>(1);
        let (s, g) = (&session, &group);
        let worker = scope.spawn(move || {
            expect_one(s, 0, 0, |run| {
                let ticket = waiting(wait_at(g, run, A, WORD, MASK, Some(200)));
                wait_tx.try_send((run, ticket)).expect("held wait");
                await_release(&release_rx)
            });
        });
        let (old_run, ticket) = recv(&wait_rx);
        let clock = session.arm_deadline_wait().expect("clock");
        assert_eq!((clock.deadline(), clock.recheck()), (Some(200), Ok(None)));
        assert_eq!(requeue(&group, A, B, 0, 1, 10), Ok(1));
        expect_none(&session, 1, 10);
        assert!(!task.wake(10));
        assert_eq!(
            (session.next_deadline(), clock.recheck()),
            (Some(200), Ok(None))
        );
        send(&release_tx, Disposition::Requeue);
        worker.join().expect("held worker");
        expect_no_dispatch(&session, &[0, 1], 15);
        assert!(!task.wake(15));
        assert_eq!(clock.recheck(), Ok(None));
        let idle = session.arm_idle(1, 16).expect("lane 1 idle");
        assert_eq!(group.wake_private_futex(B, MASK, 1, 20), Ok(1));
        assert_eq!(clock.recheck(), Ok(Some(WaitOutcome::Notified)));
        assert_eq!(idle.recheck(), Ok(Some(WaitOutcome::Notified)));
        drop(idle);
        expect_one(&session, 1, 20, |run| {
            assert_eq!(run.tid(), old_run.tid());
            assert_eq!(run.epoch(), old_run.epoch());
            assert_eq!(run.engine(), old_run.engine());
            assert_eq!((old_run.lane(), run.lane()), (0, 1));
            assert_ne!(run.generation(), old_run.generation());
            assert_eq!(session.take_futex_result(old_run), None);
            assert_eq!(session.take_futex_result(run), Some((ticket, Ok(()))));
            assert_eq!(session.take_futex_result(run), None);
            Disposition::Exit
        });
        assert_no_residue(&session, &group, ticket, &[A, B], true, 200);
    });
}

#[test]
fn repeated_moves_clean_on_task_group_close_exit_and_unwind() {
    for group_close in [false, true] {
        let (session, group) = setup(800 + group_close as i32);
        let task = admit(&group, 801, 1, 0b1);
        let (run, ticket) = park_waiter_at(&session, &group, A, MASK, Some(200), WORD);
        for (from, to) in [(A, B), (B, C), (C, D)] {
            assert_eq!(requeue(&group, from, to, 0, 1, 10), Ok(1));
        }
        assert_eq!(session.next_deadline(), Some(200));
        assert!(if group_close {
            group.close()
        } else {
            task.close()
        });
        assert_no_residue(&session, &group, ticket, &[A, B, C, D], !group_close, 200);
        assert_eq!(session.take_futex_result(run), None);
        assert!(!task.wake(203));
    }
    for unwind in [false, true] {
        let (session, group) = setup(810 + unwind as i32);
        let task = admit(&group, 811, 1, 0b1);
        let mut old_run = None;
        let mut ticket = None;
        let caught = catch_unwind(AssertUnwindSafe(|| {
            expect_one(&session, 0, 0, |run| {
                old_run = Some(run);
                let wait = waiting(wait_at(&group, run, A, WORD, MASK, Some(200)));
                ticket = Some(wait);
                for (from, to) in [(A, B), (B, C), (C, D)] {
                    assert_eq!(requeue(&group, from, to, 0, 1, 10), Ok(1));
                }
                assert_eq!(session.next_deadline(), Some(200));
                if unwind {
                    panic!("unwind requeued wait");
                }
                Disposition::Exit
            });
        }));
        if unwind {
            let payload = caught.expect_err("unwind expected");
            let message = payload.downcast_ref::<&'static str>().copied();
            assert_eq!(message, Some("unwind requeued wait"));
        } else {
            assert!(caught.is_ok(), "terminal Exit panicked");
        }
        let ticket = ticket.expect("ticket");
        assert_no_residue(&session, &group, ticket, &[A, B, C, D], true, 200);
        assert_eq!(session.take_futex_result(old_run.expect("run")), None);
        assert!(!task.wake(203));
    }
}

#[test]
fn reused_identities_and_foreign_sessions_stay_isolated() {
    for close_group in [false, true] {
        let tgid = 820 + close_group as i32;
        let (session, old_group) = setup(tgid);
        let old = admit(&old_group, 821, 1, 0b1);
        let (_, old_ticket) = park_waiter_at(&session, &old_group, A, MASK, Some(150), WORD);
        assert_eq!(requeue(&old_group, A, B, 0, 1, 10), Ok(1));
        let replacement = if close_group {
            assert_eq!(requeue(&old_group, B, C, 0, 1, 10), Ok(1));
            assert!(old_group.close());
            Some(session.create_group(tgid).expect("reuse tgid"))
        } else {
            assert!(old.close());
            None
        };
        let group = replacement.as_ref().unwrap_or(&old_group);
        let fresh_key = if close_group { C } else { B };
        admit(group, 821, 2, 0b1);
        let (_, fresh) = park_waiter_at(&session, group, fresh_key, MASK, Some(300), 9);
        assert_ne!(old_ticket, fresh);
        if close_group {
            let rejected = old_group.requeue_private_futex(C, D, 1, 1, None, 22);
            assert_eq!(rejected, Err(-22));
        }
        assert!(!session.interrupt_futex(old_ticket, 12));
        expect_no_dispatch(&session, &[0, 1], 13);
        assert_eq!(session.advance_deadlines(150), 0);
        assert_eq!(session.next_deadline(), Some(300));
        assert_eq!(group.wake_private_futex(fresh_key, MASK, 1, 20), Ok(1));
        exit_result(&session, 0, 20, (fresh, Ok(())));
        assert_no_residue(&session, group, fresh, &[A, B, D, C], true, 300);
    }

    let (session_a, group_a) = setup(840);
    let (session_b, group_b) = setup(840);
    admit(&group_a, 841, 1, 0b1);
    admit(&group_b, 841, 1, 0b1);
    let (_, a) = park_waiter_at(&session_a, &group_a, A, MASK, Some(150), WORD);
    let (_, b) = park_waiter_at(&session_b, &group_b, A, MASK, Some(150), WORD);
    assert_ne!(a, b);
    assert_eq!(requeue(&group_a, A, B, 0, 1, 10), Ok(1));
    assert_eq!(group_a.wake_private_futex(A, MASK, 1, 10), Ok(0));
    assert_eq!(group_b.wake_private_futex(B, MASK, 1, 10), Ok(0));
    assert_eq!(session_a.next_deadline(), Some(150));
    assert_eq!(session_b.next_deadline(), Some(150));
    assert!(!session_a.interrupt_futex(b, 11));
    assert!(!session_b.interrupt_futex(a, 11));
    assert_eq!(group_a.wake_private_futex(B, MASK, 1, 12), Ok(1));
    assert_eq!(session_a.next_deadline(), None);
    assert_eq!(session_b.next_deadline(), Some(150));
    assert_eq!(group_b.wake_private_futex(A, MASK, 1, 13), Ok(1));
    assert_eq!(session_b.next_deadline(), None);
    expect_one(&session_a, 0, 20, |run_a| {
        expect_one(&session_b, 0, 20, |run_b| {
            assert_eq!(identity(run_a), identity(run_b));
            assert_eq!(session_b.take_futex_result(run_a), None);
            assert_eq!(session_a.take_futex_result(run_b), None);
            assert_eq!(session_a.take_futex_result(run_a), Some((a, Ok(()))));
            assert_eq!(session_a.take_futex_result(run_a), None);
            assert_eq!(session_b.take_futex_result(run_b), Some((b, Ok(()))));
            assert_eq!(session_b.take_futex_result(run_b), None);
            Disposition::Exit
        });
        Disposition::Exit
    });
    assert_no_residue(&session_a, &group_a, a, &[A, B], true, 30);
    assert_no_residue(&session_b, &group_b, b, &[A, B], true, 30);
}
