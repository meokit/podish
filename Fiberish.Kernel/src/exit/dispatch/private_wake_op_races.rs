//! B34zm controlled ordinary private futex WAKE_OP race acceptance tests.
//! Uses only public `crate::resident` capabilities and std scoped threads.
use crate::resident::FutexWait::{Retry, Waiting};
use crate::resident::{
    DispatchGroup, DispatchSession, DispatchTask, Disposition, FutexWait, FutexWaitTicket,
    ReadySpec, RunTicket,
};
use std::sync::atomic::{AtomicU32, Ordering};
use std::sync::mpsc::{self, Receiver, RecvTimeoutError, SyncSender};
use std::thread;
use std::time::Duration;

const WAIT: Duration = Duration::from_secs(5);
const A: u64 = 0x1000;
const B: u64 = 0x2000;
const C: u64 = 0x3000;
const MASK: u32 = 1;
const WORD: u32 = 7;
// FUTEX_WAKE_OP: ADD 1, compare old == 0, zero shift flag.
const ADD_ONE_EQ_ZERO: u32 = (1 << 28) | (1 << 12);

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

fn expect_one(s: &DispatchSession, lane: u32, now: i64, f: impl FnMut(RunTicket) -> Disposition) {
    assert_eq!(s.run_ready(lane, 1, || now, f), 1, "expected dispatch");
}

fn expect_no_dispatch(s: &DispatchSession, lanes: &[u32], now: i64) {
    for &lane in lanes {
        let none = s.run_ready(lane, 1, || now, |_| panic!("unexpected ready task"));
        assert_eq!(none, 0, "unexpected lane {lane} dispatch");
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
        let first_out = first_worker.join().expect("first race worker");
        let second_out = second_worker.join().expect("second race worker");
        (first_out, second_out)
    })
}

fn waiting(result: Result<FutexWait, i32>) -> FutexWaitTicket {
    match result {
        Ok(Waiting(ticket)) => ticket,
        other => panic!("expected waiting futex wait, got {other:?}"),
    }
}

fn wake_op(
    g: &DispatchGroup,
    source: u64,
    target: u64,
    first: i32,
    second: i32,
    word: &AtomicU32,
    now: i64,
) -> Result<usize, i32> {
    g.wake_op_private_futex(source, target, first, second, (word, ADD_ONE_EQ_ZERO), now)
}

type Outcome = (FutexWaitTicket, Result<(), i32>);

fn assert_results(s: &DispatchSession, lane: u32, now: i64, expected: &[Outcome]) {
    let mut seen = Vec::new();
    let count = expected.len() as u32;
    let ran = s.run_ready(
        lane,
        count,
        || now,
        |run| {
            let outcome = s.take_futex_result(run).expect("published futex result");
            assert_eq!(s.take_futex_result(run), None);
            seen.push(outcome);
            Disposition::Exit
        },
    );
    assert_eq!(ran, count, "expected {count} ready task(s)");
    assert_eq!(seen.as_slice(), expected);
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
        let read = group.wait_private_futex(run, address, word, mask, deadline, || Some(word));
        parked = Some((run, waiting(read)));
        Disposition::Park
    });
    parked.expect("parked futex waiter")
}

fn assert_clean(
    s: &DispatchSession,
    g: &DispatchGroup,
    tickets: &[FutexWaitTicket],
    keys: &[u64],
    now: i64,
) {
    assert_eq!(s.next_deadline(), None);
    assert_eq!(s.advance_deadlines(now), 0);
    for &key in keys {
        assert_eq!(g.wake_private_futex(key, !0, 1, now), Ok(0));
    }
    for &ticket in tickets {
        assert!(!s.interrupt_futex(ticket, now));
    }
    expect_no_dispatch(s, &[0, 1], now);
}

#[test]
fn held_read_returns_retry_after_zero_limit_wake_op_updates_word() {
    let (session, group) = setup(100);
    let _task = admit(&group, 101, 1, 0b1);
    let word = AtomicU32::new(WORD);
    let (s, g, w) = (&session, &group, &word);
    let ticket = thread::scope(|scope| {
        let (entered_tx, entered_rx) = mpsc::sync_channel::<()>(1);
        let (release_tx, release_rx) = mpsc::sync_channel::<()>(1);
        let worker = scope.spawn(move || {
            let mut parked = None;
            expect_one(s, 0, 0, |run| {
                let mut reads = 0;
                let first = g.wait_private_futex(run, A, WORD, MASK, Some(100), || {
                    reads += 1;
                    let old = w.load(Ordering::SeqCst);
                    send(&entered_tx, ());
                    recv(&release_rx);
                    Some(old)
                });
                assert_eq!((reads, first), (1, Ok(Retry)));
                assert_eq!(s.take_futex_result(run), None, "retry published");
                assert_eq!(s.next_deadline(), None, "retry left a timer");
                let changed = w.load(Ordering::SeqCst);
                assert_eq!(changed, WORD + 1);
                let mismatch = g.wait_private_futex(run, A, WORD, MASK, None, || Some(changed));
                assert_eq!(mismatch, Err(-11), "next wait saw stale word");
                assert_eq!(s.take_futex_result(run), None, "mismatch published");
                assert_eq!(s.next_deadline(), None, "mismatch left a timer");
                let next = g.wait_private_futex(run, A, changed, MASK, Some(100), || Some(changed));
                parked = Some(waiting(next));
                Disposition::Park
            });
            parked.expect("parked waiter")
        });
        recv(&entered_rx);
        assert_eq!(wake_op(g, B, A, 0, 0, w, 10), Ok(0));
        assert_eq!(w.load(Ordering::SeqCst), WORD + 1);
        send(&release_tx, ());
        drop(release_tx);
        worker.join().expect("held read worker")
    });
    assert_eq!(session.next_deadline(), Some(100));
    assert_eq!(group.wake_private_futex(A, MASK, 1, 20), Ok(1));
    assert_results(&session, 0, 20, &[(ticket, Ok(()))]);
    assert_clean(&session, &group, &[ticket], &[A, B], 1000);
}

#[test]
fn wake_op_wrapping_add_races_external_word_update() {
    for swap in [false, true] {
        let (session, group) = setup(200 + swap as i32);
        let _source_task = admit(&group, 201, 1, 0b1);
        let _target_task = admit(&group, 202, 2, 0b1);
        let (_, source_ticket) = park_waiter_at(&session, &group, A, 0x1, Some(100), u32::MAX);
        let (_, target_ticket) = park_waiter_at(&session, &group, B, 0x2, Some(200), u32::MAX);
        let word = AtomicU32::new(u32::MAX);
        let (g, w) = (&group, &word);
        let (woke, seen) = if swap {
            race(
                move || wake_op(g, A, B, 1, 1, w, 10),
                move || w.swap(0, Ordering::SeqCst),
            )
        } else {
            race(
                move || wake_op(g, A, B, 1, 1, w, 10),
                move || w.fetch_add(1, Ordering::SeqCst),
            )
        };
        let condition_true = match (seen, word.load(Ordering::SeqCst), woke) {
            (u32::MAX, 1, Ok(2)) => true,
            (0, 0, Ok(1)) if swap => false,
            (0, 1, Ok(1)) if !swap => false,
            other => panic!("illegal external/WAKE_OP linearization: {other:?}"),
        };
        if condition_true {
            assert_eq!(session.next_deadline(), None);
            assert_results(
                &session,
                0,
                10,
                &[(source_ticket, Ok(())), (target_ticket, Ok(()))],
            );
        } else {
            assert_eq!(session.next_deadline(), Some(200));
            assert_eq!(session.advance_deadlines(150), 0);
            assert_eq!(session.next_deadline(), Some(200));
            assert_results(&session, 0, 10, &[(source_ticket, Ok(()))]);
            assert_eq!(group.wake_private_futex(B, 0x2, 1, 20), Ok(1));
            assert_eq!(session.next_deadline(), None);
            assert_results(&session, 0, 20, &[(target_ticket, Ok(()))]);
        }
        assert_clean(
            &session,
            &group,
            &[source_ticket, target_ticket],
            &[A, B],
            1000,
        );
    }
}

#[test]
fn simultaneous_wake_ops_old_drives_one_second_wake_and_both_first() {
    let (session, group) = setup(300);
    let _first_task = admit(&group, 301, 1, 0b1);
    let _second_task = admit(&group, 302, 2, 0b1);
    let _moved_task = admit(&group, 303, 3, 0b1);
    let (_, source_one) = park_waiter_at(&session, &group, A, 0x1, Some(100), 0);
    let (_, source_two) = park_waiter_at(&session, &group, A, 0x2, Some(200), 0);
    let (_, moved_ticket) = park_waiter_at(&session, &group, C, 0x4, Some(300), 0);
    assert_eq!(group.requeue_private_futex(C, B, 0, 1, None, 5), Ok(1));
    assert_eq!(session.next_deadline(), Some(100));
    let word = AtomicU32::new(0);
    let (g, w) = (&group, &word);
    let (first, second) = race(
        move || wake_op(g, A, B, 1, 1, w, 10),
        move || wake_op(g, A, B, 1, 1, w, 10),
    );
    assert!(
        matches!((first, second), (Ok(1), Ok(2)) | (Ok(2), Ok(1))),
        "illegal double wake results: {first:?}, {second:?}"
    );
    assert_eq!(word.load(Ordering::SeqCst), 2);
    assert_eq!(session.next_deadline(), None);
    let expected = [
        (source_one, Ok(())),
        (moved_ticket, Ok(())),
        (source_two, Ok(())),
    ];
    assert_results(&session, 0, 10, &expected);
    let tickets = [source_one, source_two, moved_ticket];
    assert_clean(&session, &group, &tickets, &[A, B, C], 1000);
}

#[test]
fn double_wake_races_interrupt_or_expiry_on_one_queued_task() {
    for expiry in [false, true] {
        let (session, group) = setup(400 + expiry as i32);
        let _timed_task = admit(&group, 401, 1, 0b1);
        let _untimed_task = admit(&group, 402, 2, 0b1);
        let (_, timed_ticket) = park_waiter_at(&session, &group, A, 0x1, Some(100), 0);
        let (_, untimed_ticket) = park_waiter_at(&session, &group, A, 0x2, None, 0);
        let word = AtomicU32::new(0);
        let (s, g, w) = (&session, &group, &word);
        let (woke, winner) = if expiry {
            let (woke, expired) = race(
                move || wake_op(g, A, A, 1, 1, w, 100),
                move || s.advance_deadlines(100),
            );
            assert!(expired <= 1, "single timer produced {expired} expiries");
            (woke, expired == 1)
        } else {
            let (woke, interrupted) = race(
                move || wake_op(g, A, A, 1, 1, w, 10),
                move || s.interrupt_futex(timed_ticket, 10),
            );
            (woke, interrupted)
        };
        assert_eq!(word.load(Ordering::SeqCst), 1);
        if winner {
            assert_eq!(woke, Ok(1), "one remaining waiter must wake once");
            assert_eq!(session.next_deadline(), None);
            let error = if expiry { Err(-110) } else { Err(-4) };
            let expected = [(timed_ticket, error), (untimed_ticket, Ok(()))];
            assert_results(&session, 0, 10, &expected);
        } else {
            assert_eq!(woke, Ok(2), "double wake must select both waiters");
            assert_eq!(session.next_deadline(), None);
            let expected = [(timed_ticket, Ok(())), (untimed_ticket, Ok(()))];
            assert_results(&session, 0, 10, &expected);
        }
        assert_clean(
            &session,
            &group,
            &[timed_ticket, untimed_ticket],
            &[A],
            1000,
        );
    }
}

#[test]
fn group_close_races_wake_op_update_without_replacement_leakage() {
    let (session, group) = setup(500);
    let _task = admit(&group, 501, 1, 0b1);
    let (run, ticket) = park_waiter_at(&session, &group, A, MASK, Some(100), WORD);
    let word = AtomicU32::new(WORD);
    let (g, w) = (&group, &word);
    let (closed, woke) = race(move || g.close(), move || wake_op(g, A, B, 1, 1, w, 10));
    assert!(closed, "first group close must succeed");
    let final_word = match woke {
        Ok(1) => {
            assert_eq!(word.load(Ordering::SeqCst), WORD + 1);
            WORD + 1
        }
        Err(-22) => {
            assert_eq!(word.load(Ordering::SeqCst), WORD);
            WORD
        }
        other => panic!("illegal close/wake-op winner: {other:?}"),
    };
    assert_eq!(session.next_deadline(), None);
    assert_eq!(session.advance_deadlines(100), 0);
    assert_eq!(session.take_futex_result(run), None);
    expect_no_dispatch(&session, &[0, 1], 11);

    let replacement = session.create_group(500).expect("replacement group");
    let _fresh_task = admit(&replacement, 501, 2, 0b1);
    let (_, fresh_ticket) = park_waiter_at(&session, &replacement, A, 0b10, Some(200), 9);
    assert_ne!(ticket, fresh_ticket);
    assert!(!session.interrupt_futex(ticket, 11));
    assert_eq!(session.next_deadline(), Some(200));
    assert_eq!(wake_op(&group, A, B, 1, 1, &word, 12), Err(-22));
    assert_eq!(word.load(Ordering::SeqCst), final_word);
    assert_eq!(replacement.wake_private_futex(A, MASK, 1, 13), Ok(0));
    assert_eq!(session.next_deadline(), Some(200));
    assert_eq!(replacement.wake_private_futex(A, 0b10, 1, 20), Ok(1));
    assert_results(&session, 0, 20, &[(fresh_ticket, Ok(()))]);
    assert_clean(&session, &replacement, &[fresh_ticket], &[A, B], 1000);
}
