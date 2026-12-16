//! B34s-u controlled deadline wait race acceptance through `crate::resident`.

use crate::resident::{
    DeadlineResult, DeadlineTicket, DeadlineWait, DispatchGroup, DispatchSession, DispatchTask,
    Disposition, IdleWait, ReadySpec, RunTicket, WaitOutcome,
};
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::sync::mpsc::{self, Receiver, RecvTimeoutError, SyncSender};
use std::thread;
use std::time::Duration;

const WAIT: Duration = Duration::from_secs(5);

fn assert_send_sync<T: Send + Sync>() {}

fn spec(allowed: u64, order: i64) -> ReadySpec {
    ReadySpec {
        allowed,
        rank: 10,
        since: 0,
        order,
    }
}

fn admit_task(
    group: &DispatchGroup,
    tid: i32,
    engine: u64,
    allowed: u64,
    order: i64,
) -> DispatchTask {
    group
        .admit(tid, engine, spec(allowed, order))
        .expect("admit task")
}

fn recv<T>(rx: &Receiver<T>) -> T {
    rx.recv_timeout(WAIT).expect("bounded event")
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

fn expect_one(
    session: &DispatchSession,
    lane: u32,
    now: i64,
    execute: impl FnMut(RunTicket) -> Disposition,
) {
    assert_eq!(
        session.run_ready(lane, 1, || now, execute),
        1,
        "expected one dispatch on lane {lane}"
    );
}

fn expect_none(session: &DispatchSession, lane: u32, now: i64) {
    assert_eq!(
        session.run_ready(lane, 1, || now, |_| panic!("unexpected ready task")),
        0,
        "unexpected dispatch on lane {lane}"
    );
}

fn expect_no_dispatch(session: &DispatchSession, lanes: &[u32], now: i64) {
    for &lane in lanes {
        expect_none(session, lane, now);
    }
}

fn setup(tgid: i32) -> (DispatchSession, DispatchGroup) {
    let session = DispatchSession::default();
    let group = session.create_group(tgid).expect("group");
    (session, group)
}

fn arm_three_lanes(session: &DispatchSession, now: i64) -> [IdleWait; 3] {
    [
        session.arm_idle(0, now).expect("lane 0 idle"),
        session.arm_idle(1, now).expect("lane 1 idle"),
        session.arm_idle(2, now).expect("lane 2 idle"),
    ]
}

fn take_deadline_once(
    session: &DispatchSession,
    run: RunTicket,
    ticket: DeadlineTicket,
    result: DeadlineResult,
) {
    assert_eq!(session.take_deadline(run), Some((ticket, result)));
    assert_eq!(session.take_deadline(run), None);
}

fn park_with_deadline(
    session: &DispatchSession,
    lane: u32,
    now: i64,
    tid: i32,
    deadline: i64,
) -> DeadlineTicket {
    let mut ticket = None;
    expect_one(session, lane, now, |run| {
        assert_eq!(run.tid(), tid);
        ticket = Some(session.arm_deadline(run, deadline).expect("arm deadline"));
        Disposition::Park
    });
    ticket.expect("parked deadline ticket")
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
        let first_handle = scope.spawn(move || {
            first_ready.try_send(()).expect("race ready");
            first_go_rx.recv_timeout(WAIT).expect("first race go");
            first()
        });
        let second_handle = scope.spawn(move || {
            ready_tx.try_send(()).expect("race ready");
            second_go_rx.recv_timeout(WAIT).expect("second race go");
            second()
        });
        recv(&ready_rx);
        recv(&ready_rx);
        first_go_tx.try_send(()).expect("first race gate");
        second_go_tx.try_send(()).expect("second race gate");
        (
            first_handle.join().expect("first raced worker"),
            second_handle.join().expect("second raced worker"),
        )
    })
}

#[test]
fn real_workers_cancel_vs_advance_and_close_vs_advance_keep_single_outcome() {
    {
        let (session, group) = setup(100);
        let _task = admit_task(&group, 101, 1, 0b11, 0);
        let ticket = park_with_deadline(&session, 0, 0, 101, 100);
        assert_eq!(session.next_deadline(), Some(100));
        // run_ready timestamps do not advance the deadline watermark.
        expect_none(&session, 1, 1_000_000);
        assert_eq!(session.next_deadline(), Some(100));

        let session_ref = &session;
        let (cancel_won, expired) = race(
            move || session_ref.cancel_deadline(ticket, 55),
            move || session_ref.advance_deadlines(100),
        );
        if cancel_won {
            assert_eq!(expired, 0, "advance expired a canceled wait");
        } else {
            assert_eq!(expired, 1, "advance missed the surviving wait");
        }
        let expected = if cancel_won {
            DeadlineResult::Cancelled
        } else {
            DeadlineResult::Expired
        };
        assert_eq!(session.next_deadline(), None);
        assert!(!session.cancel_deadline(ticket, 66));
        expect_one(&session, 1, 77, |run| {
            assert_eq!(run.tid(), 101);
            take_deadline_once(&session, run, ticket, expected);
            assert!(!session.cancel_deadline(ticket, 67));
            Disposition::Exit
        });
        assert_eq!(session.next_deadline(), None);
        assert_eq!(session.advance_deadlines(100), 0);
        expect_no_dispatch(&session, &[0, 1], 100);
        assert!(group.close());
    }

    {
        let (session, group) = setup(110);
        let task = admit_task(&group, 111, 1, 0b11, 1);
        let ticket = park_with_deadline(&session, 0, 0, 111, 120);
        let session_ref = &session;
        let task_ref = &task;
        let (closed, expired) = race(
            move || task_ref.close(),
            move || session_ref.advance_deadlines(120),
        );
        assert!(closed, "first close must win its exact task");
        assert!(expired <= 1, "advance expired one pending wait at most");
        assert_eq!(session.next_deadline(), None);
        assert!(!session.cancel_deadline(ticket, 70));
        assert_eq!(session.advance_deadlines(200), 0);
        assert!(!task.wake(71));
        assert!(!task.close());
        expect_no_dispatch(&session, &[0, 1], 200);
        assert!(group.close());
    }
}

#[test]
fn held_enrolled_wait_expires_at_retirement_with_forced_requeue_or_inline_take() {
    for consume_inline in [false, true] {
        let tgid = 200 + if consume_inline { 1 } else { 0 };
        let (session, group) = setup(tgid);
        let task = admit_task(&group, 201, 1, 0b11, 0);
        thread::scope(|scope| {
            let (run_tx, run_rx) = mpsc::sync_channel::<(RunTicket, DeadlineTicket)>(1);
            let (release_tx, release_rx) = mpsc::sync_channel::<Disposition>(1);
            let session_ref = &session;
            let worker = scope.spawn(move || {
                let mut taken: Option<(DeadlineTicket, DeadlineResult)> = None;
                let ran = session_ref.run_ready(
                    0,
                    1,
                    || 0,
                    |run| {
                        let ticket = session_ref.arm_deadline(run, 50).expect("arm deadline");
                        send(&run_tx, (run, ticket));
                        let disposition = await_release(&release_rx);
                        if consume_inline {
                            taken = session_ref.take_deadline(run);
                        }
                        disposition
                    },
                );
                (ran, taken)
            });
            let (run, ticket) = recv(&run_rx);
            let idle = session.arm_idle(1, 0).expect("lane 1 idle");
            assert_eq!(session.advance_deadlines(50), 1, "expiry published once");
            assert_eq!(
                idle.recheck(),
                Ok(None),
                "expiry notified before retirement"
            );
            drop(idle);
            expect_none(&session, 1, 50);
            let idle = session.arm_idle(1, 50).expect("lane 1 idle before release");
            assert_eq!(session.next_deadline(), None);
            send(&release_tx, Disposition::Park);
            let (ran, taken) = worker.join().expect("held worker");
            assert_eq!(ran, 1);
            if consume_inline {
                assert_eq!(taken, Some((ticket, DeadlineResult::Expired)));
                assert_eq!(idle.recheck(), Ok(None), "consumed result kept Park");
                drop(idle);
                expect_none(&session, 1, 51);
                assert!(!session.cancel_deadline(ticket, 52));
                assert_eq!(session.take_deadline(run), None);
                let idle = session.arm_idle(1, 52).expect("lane 1 idle after wake");
                assert!(task.wake(52));
                assert_eq!(idle.recheck(), Ok(Some(WaitOutcome::Notified)));
                drop(idle);
                expect_one(&session, 1, 52, |run| {
                    assert_eq!(run.tid(), 201);
                    assert_eq!(session.take_deadline(run), None);
                    Disposition::Exit
                });
            } else {
                assert_eq!(taken, None);
                assert_eq!(
                    idle.recheck(),
                    Ok(Some(WaitOutcome::Notified)),
                    "unread result forced requeue"
                );
                drop(idle);
                expect_one(&session, 1, 50, |run| {
                    assert_eq!(run.tid(), 201);
                    take_deadline_once(&session, run, ticket, DeadlineResult::Expired);
                    assert!(!session.cancel_deadline(ticket, 53));
                    Disposition::Exit
                });
            }
            assert_eq!(session.next_deadline(), None);
            assert_eq!(session.advance_deadlines(1000), 0);
            expect_no_dispatch(&session, &[0, 1], 1001);
            assert!(group.close());
        });
    }
}

#[test]
fn parked_expiry_under_pause_memory_waits_for_release_and_keeps_affinity() {
    let (session, group) = setup(300);
    let task = admit_task(&group, 301, 1, 0b10, 0);
    let mut armed = None;
    expect_one(&session, 1, 0, |run| {
        armed = Some(session.arm_deadline(run, 100).expect("arm deadline"));
        Disposition::Requeue
    });
    let ticket = armed.expect("armed deadline");
    assert_eq!(session.next_deadline(), Some(100));
    assert!(!task.wake(50), "external wake bypassed pending deadline");
    expect_none(&session, 1, 50);

    let pause = group.pause_memory().expect("pause memory");
    let [idle0, idle1, idle2] = arm_three_lanes(&session, 0);
    assert_eq!(session.advance_deadlines(100), 1);
    assert_eq!(session.next_deadline(), None);
    assert_eq!(idle0.recheck(), Ok(None), "paused expiry signaled lane 0");
    assert_eq!(idle1.recheck(), Ok(None), "paused expiry signaled lane 1");
    assert_eq!(idle2.recheck(), Ok(None), "paused expiry signaled lane 2");
    drop((idle0, idle1, idle2));
    expect_no_dispatch(&session, &[0, 1, 2], 100);
    let [idle0, idle1, idle2] = arm_three_lanes(&session, 100);
    drop(pause);
    assert_eq!(idle1.recheck(), Ok(Some(WaitOutcome::Notified)));
    assert_eq!(idle0.recheck(), Ok(None));
    assert_eq!(idle2.recheck(), Ok(None));
    drop((idle0, idle1, idle2));
    expect_one(&session, 1, 101, |run| {
        assert_eq!(run.tid(), 301);
        take_deadline_once(&session, run, ticket, DeadlineResult::Expired);
        Disposition::Exit
    });
    expect_no_dispatch(&session, &[0, 2], 102);
    assert_eq!(session.advance_deadlines(200), 0);
    assert!(group.close());
}

#[test]
fn terminal_exit_and_unwind_cleanup_cancel_pending_and_unread_deadlines() {
    for unwind in [false, true] {
        for with_unread in [false, true] {
            let tgid = 400 + if with_unread { 1 } else { 0 } + if unwind { 2 } else { 0 };
            let (session, group) = setup(tgid);
            let task = admit_task(&group, 401, 1, 0b11, 0);
            let mut idle = None;
            let mut ticket = None;
            let mut old_run = None;
            let caught = catch_unwind(AssertUnwindSafe(|| {
                expect_one(&session, 0, 0, |run| {
                    old_run = Some(run);
                    idle = session.arm_idle(1, 0);
                    let armed = session.arm_deadline(run, 220).expect("arm deadline");
                    ticket = Some(armed);
                    if with_unread {
                        assert_eq!(session.advance_deadlines(220), 1);
                    }
                    if unwind {
                        panic!("unwind with deadline");
                    }
                    Disposition::Exit
                });
            }));
            match (unwind, caught) {
                (true, Err(payload)) => assert_eq!(
                    payload.downcast_ref::<&'static str>().copied(),
                    Some("unwind with deadline")
                ),
                (true, Ok(())) => panic!("unwind expected"),
                (false, Ok(())) => {}
                (false, Err(_)) => panic!("terminal Exit panicked"),
            }
            let idle = idle.expect("lane 1 idle");
            assert_eq!(idle.recheck(), Ok(None), "cleanup woke lane 1");
            drop(idle);
            assert_eq!(session.next_deadline(), None);
            assert_eq!(session.advance_deadlines(1000), 0);
            assert!(!session.cancel_deadline(ticket.expect("ticket"), 5));
            assert_eq!(session.take_deadline(old_run.expect("old run")), None);
            assert!(!task.wake(6));
            expect_no_dispatch(&session, &[0, 1], 1000);
            assert!(group.close());
        }
    }
}

#[test]
fn close_running_cancels_pending_and_discards_unread_deadline_without_wake() {
    for with_unread in [false, true] {
        let tgid = 440 + if with_unread { 1 } else { 0 };
        let (session, group) = setup(tgid);
        let task = admit_task(&group, 441, 1, 0b11, 0);
        thread::scope(|scope| {
            let (run_tx, run_rx) = mpsc::sync_channel::<(RunTicket, DeadlineTicket)>(1);
            let (release_tx, release_rx) = mpsc::sync_channel::<Disposition>(1);
            let session_ref = &session;
            let worker = scope.spawn(move || {
                let ran = session_ref.run_ready(
                    0,
                    1,
                    || 0,
                    |run| {
                        let ticket = session_ref.arm_deadline(run, 180).expect("arm deadline");
                        send(&run_tx, (run, ticket));
                        await_release(&release_rx)
                    },
                );
                assert_eq!(ran, 1);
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
            assert_eq!(session.next_deadline(), None);
            send(&release_tx, Disposition::Requeue);
            worker.join().expect("held worker");
            assert_eq!(idle.recheck(), Ok(None), "close wake after retirement");
            drop(idle);
            assert_eq!(session.take_deadline(run), None);
            assert!(!session.cancel_deadline(ticket, 181));
            assert_eq!(session.advance_deadlines(300), 0);
            assert!(!task.wake(182));
            assert!(!task.close());
            expect_no_dispatch(&session, &[0, 1], 300);
            assert!(group.close());
        });
    }
}

#[test]
fn group_close_and_reused_tid_reject_stale_run_and_ticket() {
    let (session, group) = setup(500);
    let old_task = admit_task(&group, 501, 1, 0b11, 0);
    let mut old_run = None;
    let mut old_ticket = None;
    expect_one(&session, 0, 0, |run| {
        old_run = Some(run);
        old_ticket = Some(session.arm_deadline(run, 100).expect("old deadline"));
        Disposition::Park
    });
    let old_run = old_run.expect("old run");
    let old_ticket = old_ticket.expect("old ticket");
    assert_eq!(session.next_deadline(), Some(100));
    assert!(group.close());
    assert_eq!(
        session.next_deadline(),
        None,
        "group close left pending wait"
    );
    assert_eq!(session.advance_deadlines(100), 0);
    assert!(!session.cancel_deadline(old_ticket, 1));
    assert!(!old_task.wake(2));
    expect_no_dispatch(&session, &[0, 1], 100);

    let replacement_group = session.create_group(500).expect("reuse tgid");
    let replacement = admit_task(&replacement_group, 501, 5, 0b1, 0);
    let mut new_ticket = None;
    expect_one(&session, 0, 3, |run| {
        assert_eq!((run.tid(), run.engine()), (501, 5));
        assert_ne!(run.epoch(), old_run.epoch());
        assert_eq!(session.arm_deadline(old_run, 125), Err(-22));
        assert_eq!(session.take_deadline(old_run), None);
        assert_eq!(session.take_deadline(run), None);
        let ticket = session.arm_deadline(run, 200).expect("new deadline");
        assert_ne!(ticket, old_ticket, "deadline ticket not globally unique");
        assert!(
            !session.cancel_deadline(old_ticket, 4),
            "stale cancel removed new wait"
        );
        assert_eq!(session.next_deadline(), Some(200));
        new_ticket = Some(ticket);
        Disposition::Park
    });
    let new_ticket = new_ticket.expect("new ticket");
    assert_eq!(session.advance_deadlines(200), 1);
    expect_one(&session, 0, 200, |run| {
        assert_eq!(run.tid(), 501);
        assert_eq!(session.take_deadline(old_run), None);
        let mut bytes = [0u8; 4];
        assert_eq!(session.take_service_result(run), None);
        assert_eq!(session.take_page_read(run, &mut bytes), None);
        take_deadline_once(&session, run, new_ticket, DeadlineResult::Expired);
        assert_eq!(session.take_deadline(old_run), None);
        Disposition::Exit
    });
    assert_eq!(session.next_deadline(), None);
    assert_eq!(session.advance_deadlines(300), 0);
    assert!(!replacement.wake(301));
    assert!(replacement_group.close());
    assert!(!session.cancel_deadline(new_ticket, 302));
}

#[test]
fn mirrored_sessions_reject_foreign_current_runs_and_tickets() {
    let session_a = DispatchSession::default();
    let session_b = DispatchSession::default();
    let group_a = session_a.create_group(600).expect("group A");
    let group_b = session_b.create_group(600).expect("group B");
    let _task_a = admit_task(&group_a, 601, 1, 0b1, 0);
    let _task_b = admit_task(&group_b, 601, 1, 0b1, 0);
    expect_one(&session_a, 0, 0, |run_a| {
        let ticket_a = session_a.arm_deadline(run_a, 100).expect("deadline A");
        expect_one(&session_b, 0, 0, |run_b| {
            let ticket_b = session_b.arm_deadline(run_b, 100).expect("deadline B");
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
            assert_ne!(
                ticket_a, ticket_b,
                "deadline tickets collided across sessions"
            );
            assert_eq!(session_a.arm_deadline(run_b, 500), Err(-22));
            assert_eq!(session_b.arm_deadline(run_a, 500), Err(-22));
            assert_eq!(session_a.take_deadline(run_b), None);
            assert_eq!(session_b.take_deadline(run_a), None);
            assert!(!session_a.cancel_deadline(ticket_b, 9));
            assert!(!session_b.cancel_deadline(ticket_a, 9));
            assert_eq!(session_a.next_deadline(), Some(100));
            assert_eq!(session_b.next_deadline(), Some(100));
            assert_eq!(session_a.advance_deadlines(100), 1);
            assert_eq!(session_b.advance_deadlines(100), 1);
            assert_eq!(session_a.take_deadline(run_b), None);
            assert_eq!(session_b.take_deadline(run_a), None);
            take_deadline_once(&session_a, run_a, ticket_a, DeadlineResult::Expired);
            take_deadline_once(&session_b, run_b, ticket_b, DeadlineResult::Expired);
            assert!(!session_a.cancel_deadline(ticket_a, 11));
            assert!(!session_b.cancel_deadline(ticket_b, 11));
            Disposition::Exit
        });
        Disposition::Exit
    });
    assert_eq!(session_a.next_deadline(), None);
    assert_eq!(session_b.next_deadline(), None);
    assert_eq!(session_a.advance_deadlines(200), 0);
    assert_eq!(session_b.advance_deadlines(200), 0);
    assert!(group_a.close());
    assert!(group_b.close());
}

#[test]
fn idle_lanes_and_blocked_clock_consumer_wake_only_for_clock_changes() {
    let (session, group) = setup(700);
    thread::scope(|scope| {
        let (registered_tx, registered_rx) = mpsc::sync_channel::<Option<i64>>(1);
        let session_ref = &session;
        let clock_worker = scope.spawn(move || {
            let guard = session_ref.arm_deadline_wait().expect("clock consumer");
            send(&registered_tx, guard.deadline());
            guard.wait(WAIT)
        });
        assert_eq!(
            recv(&registered_rx),
            None,
            "session started with a deadline"
        );
        let _task_a = admit_task(&group, 701, 1, 0b011, 0);
        let _task_b = admit_task(&group, 702, 2, 0b100, 1);
        let a_ticket = park_with_deadline(&session, 0, 0, 701, 1000);
        assert_eq!(
            clock_worker.join().expect("clock worker"),
            WaitOutcome::Notified,
            "first deadline did not wake the blocked clock consumer"
        );
        assert_eq!(session.next_deadline(), Some(1000));

        let clock = session.arm_deadline_wait().expect("rearmed clock");
        assert_eq!(clock.deadline(), Some(1000));
        let b_ticket = park_with_deadline(&session, 2, 1, 702, 500);
        assert_eq!(
            clock.recheck(),
            Ok(Some(WaitOutcome::Notified)),
            "earlier insertion did not wake the clock consumer"
        );
        drop(clock);
        assert_eq!(session.next_deadline(), Some(500));

        let clock = session.arm_deadline_wait().expect("clock for advance");
        assert_eq!(clock.deadline(), Some(500));
        let [idle0, idle1, idle2] = arm_three_lanes(&session, 2);
        assert_eq!(session.advance_deadlines(500), 1);
        assert_eq!(session.next_deadline(), Some(1000));
        assert_eq!(idle0.recheck(), Ok(None));
        assert_eq!(idle1.recheck(), Ok(None));
        assert_eq!(idle2.recheck(), Ok(Some(WaitOutcome::Notified)));
        assert_eq!(clock.recheck(), Ok(Some(WaitOutcome::Notified)));
        drop((idle0, idle1, idle2));
        drop(clock);
        expect_one(&session, 2, 500, |run| {
            assert_eq!(run.tid(), 702);
            take_deadline_once(&session, run, b_ticket, DeadlineResult::Expired);
            Disposition::Exit
        });

        let clock = session.arm_deadline_wait().expect("clock for last expiry");
        assert_eq!(clock.deadline(), Some(1000));
        let [idle0, idle1, idle2] = arm_three_lanes(&session, 501);
        assert_eq!(session.advance_deadlines(1000), 1);
        assert_eq!(session.next_deadline(), None);
        assert_eq!(clock.recheck(), Ok(Some(WaitOutcome::Notified)));
        assert_eq!(idle0.recheck(), Ok(Some(WaitOutcome::Notified)));
        assert_eq!(idle1.recheck(), Ok(Some(WaitOutcome::Notified)));
        assert_eq!(idle2.recheck(), Ok(None));
        drop((idle0, idle1, idle2));
        expect_one(&session, 1, 1000, |run| {
            assert_eq!(run.tid(), 701);
            take_deadline_once(&session, run, a_ticket, DeadlineResult::Expired);
            Disposition::Exit
        });
        assert_eq!(session.next_deadline(), None);
        assert_eq!(session.advance_deadlines(2000), 0);
        expect_no_dispatch(&session, &[0, 1, 2], 2000);
        drop(clock);
        assert!(group.close());
    });
}

#[test]
fn clock_registration_races_earlier_insertion_with_snapshot_or_notification() {
    for round in 0..8i32 {
        let tgid = 800 + round;
        let (session, group) = setup(tgid);
        let later_tid = tgid * 10 + 1;
        let earlier_tid = later_tid + 1;
        let _later = admit_task(&group, later_tid, 1, 0b1, 0);
        let _earlier = admit_task(&group, earlier_tid, 2, 0b1, 1);
        let _later_ticket = park_with_deadline(&session, 0, 0, later_tid, 5000);
        assert_eq!(session.next_deadline(), Some(5000));
        let session_ref = &session;
        let mut earlier_ticket = None;
        expect_one(&session, 0, 0, |run| {
            let (armed, waiting) = race(
                move || session_ref.arm_deadline(run, 1000),
                move || session_ref.arm_deadline_wait().expect("clock registration"),
            );
            let ticket = armed.expect("earlier deadline");
            let snapshot = waiting.deadline();
            if snapshot == Some(1000) {
                assert_eq!(
                    waiting.recheck(),
                    Ok(None),
                    "registration after insertion notified spuriously"
                );
            } else {
                assert_eq!(snapshot, Some(5000));
                assert_eq!(
                    waiting.recheck(),
                    Ok(Some(WaitOutcome::Notified)),
                    "insertion after registration missed the clock wake"
                );
            }
            drop(waiting);
            earlier_ticket = Some(ticket);
            Disposition::Park
        });
        let earlier_ticket = earlier_ticket.expect("earlier ticket");
        assert_eq!(session.next_deadline(), Some(1000));
        assert_eq!(session.advance_deadlines(1000), 1);
        expect_one(&session, 0, 1000, |run| {
            assert_eq!(run.tid(), earlier_tid);
            take_deadline_once(&session, run, earlier_ticket, DeadlineResult::Expired);
            assert!(!session.cancel_deadline(earlier_ticket, 1001));
            Disposition::Exit
        });
        assert_eq!(session.next_deadline(), Some(5000));
        assert!(group.close());
        assert_eq!(session.next_deadline(), None);
        assert!(!session.cancel_deadline(earlier_ticket, 1002));
        assert_eq!(session.advance_deadlines(10_000), 0);
        expect_no_dispatch(&session, &[0, 1], 10_000);
    }
}

#[test]
fn clock_wait_offlines_when_session_is_dropped() {
    let (session, group) = setup(900);
    let _task = admit_task(&group, 901, 1, 0b1, 0);
    let _ticket = park_with_deadline(&session, 0, 0, 901, 120);
    let waiting = session.arm_deadline_wait().expect("clock wait");
    assert_send_sync::<DeadlineWait>();
    assert_eq!(waiting.deadline(), Some(120));
    let (outcome, guard) = thread::scope(|scope| {
        let waiter = scope.spawn(move || {
            let outcome = waiting.wait(WAIT);
            (outcome, waiting)
        });
        drop(group);
        drop(session);
        waiter.join().expect("clock waiter")
    });
    assert_eq!(outcome, WaitOutcome::Offline);
    assert_eq!(guard.recheck(), Ok(Some(WaitOutcome::Offline)));
    drop(guard);
}
