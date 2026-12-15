//! Causal routing tests for task-scoped cooperative interrupt hints.

use super::Disposition;
use crate::exit::controlled::DispatchSession;
use crate::resident::execution::{InterruptSet, RunTicket};
use crate::resident::{InterruptReason, WaitOutcome};
use crate::scheduler::ReadySpec;
use std::sync::mpsc;
use std::sync::Arc;
use std::time::Duration;

const WAIT: Duration = Duration::from_secs(5);

fn spec(allowed: u64, order: i64) -> ReadySpec {
    ReadySpec {
        allowed,
        rank: 10,
        since: 0,
        order,
    }
}

fn set(reasons: &[InterruptReason]) -> InterruptSet {
    let mut set = InterruptSet::default();
    for &reason in reasons {
        set.insert(reason);
    }
    set
}

fn run_once(
    session: &DispatchSession,
    lane: u32,
    now: i64,
    execute: impl FnMut(RunTicket) -> Disposition,
) -> bool {
    session.run_ready(lane, 1, || now, execute) == 1
}

#[test]
fn task_hints_accept_only_live_safe_point_reasons_and_reject_stale_or_closing_tasks() {
    let session = DispatchSession::default();
    let group = session.create_group(100).unwrap();
    let task = group.admit(101, 1, spec(1, 0)).unwrap();
    assert!(!task.request_interrupt(InterruptReason::Exit));
    assert!(!task.request_interrupt(InterruptReason::Invalidate));
    assert!(task.request_interrupt(InterruptReason::Preempt));
    assert!(task.request_interrupt(InterruptReason::Preempt));
    assert!(run_once(&session, 0, 0, |ticket| {
        assert_eq!(
            session.interrupts(ticket),
            Some(set(&[InterruptReason::Preempt]))
        );
        assert_eq!(
            session.take_task_interrupts(ticket),
            Some(set(&[InterruptReason::Preempt]))
        );
        assert_eq!(
            session.take_task_interrupts(ticket),
            Some(InterruptSet::default())
        );
        assert!(task.request_interrupt(InterruptReason::Debug));
        Disposition::Park
    }));
    assert!(group.close());
    assert!(!task.request_interrupt(InterruptReason::Signal));
    assert!(!task.wake(1));

    let orphan = {
        let session = DispatchSession::default();
        let group = session.create_group(800).unwrap();
        group.admit(801, 11, spec(1, 0)).unwrap()
    };
    assert!(!orphan.request_interrupt(InterruptReason::Preempt));
    assert!(!orphan.wake(0));
    assert!(!orphan.close());
}

#[test]
fn close_clears_running_hints_and_rejects_posts_while_exact_sticky_remains() {
    let session = Arc::new(DispatchSession::default());
    let group = session.create_group(110).unwrap();
    let task = group.admit(111, 2, spec(1, 0)).unwrap();
    let (ticket_tx, ticket_rx) = mpsc::channel();
    let (release_tx, release_rx) = mpsc::channel::<()>();
    std::thread::scope(|scope| {
        let release_tx = release_tx;
        let worker_session = Arc::clone(&session);
        let held = scope.spawn(move || {
            run_once(&worker_session, 0, 0, |ticket| {
                ticket_tx.send(ticket).unwrap();
                match release_rx.recv_timeout(WAIT) {
                    Ok(()) => {}
                    Err(mpsc::RecvTimeoutError::Timeout) => {
                        panic!("held callback timed out waiting for release")
                    }
                    Err(mpsc::RecvTimeoutError::Disconnected) => return Disposition::Exit,
                }
                let seen = worker_session
                    .interrupts(ticket)
                    .expect("held target ticket must remain current");
                assert!(seen.contains(InterruptReason::Exit));
                assert!(seen.contains(InterruptReason::Preempt));
                assert!(!seen.contains(InterruptReason::Debug));
                Disposition::Requeue
            })
        });

        let ticket = ticket_rx
            .recv_timeout(WAIT)
            .expect("held callback did not start");
        assert!(task.request_interrupt(InterruptReason::Debug));
        assert_eq!(
            session.interrupts(ticket),
            Some(set(&[InterruptReason::Debug]))
        );
        assert!(task.close());
        assert!(!task.request_interrupt(InterruptReason::Signal));
        assert_eq!(
            session.interrupts(ticket),
            Some(set(&[InterruptReason::Exit]))
        );
        let receipt = session
            .request_interrupt(ticket, InterruptReason::Preempt)
            .expect("closed run keeps exact sticky protocol");
        assert_eq!(receipt.reason(), InterruptReason::Preempt);
        assert_eq!(
            session.take_task_interrupts(ticket),
            Some(InterruptSet::default())
        );
        assert_eq!(
            session.interrupts(ticket),
            Some(set(&[InterruptReason::Preempt, InterruptReason::Exit]))
        );
        assert_eq!(session.interrupt_retired(receipt), Some(false));

        release_tx.send(()).expect("release held callback");
        assert!(held.join().unwrap());
        assert_eq!(session.interrupts(ticket), None);
        assert_eq!(session.take_task_interrupts(ticket), None);
        assert_eq!(session.interrupt_retired(receipt), Some(true));
        assert!(!task.close());
    });
}

#[test]
fn exact_sticky_and_task_hints_union_take_and_repost_same_reason() {
    let session = DispatchSession::default();
    let group = session.create_group(200).unwrap();
    let task = group.admit(201, 3, spec(0b11, 0)).unwrap();
    let mut old = None;
    assert!(run_once(&session, 0, 0, |ticket| {
        assert_eq!(session.interrupts(ticket), Some(InterruptSet::default()));
        assert_eq!(
            session.take_task_interrupts(ticket),
            Some(InterruptSet::default())
        );
        assert!(task.request_interrupt(InterruptReason::Preempt));
        assert!(task.request_interrupt(InterruptReason::Preempt));
        assert!(task.request_interrupt(InterruptReason::Debug));
        assert!(task.request_interrupt(InterruptReason::Debug));
        assert!(session
            .request_interrupt(ticket, InterruptReason::Preempt)
            .is_some());
        assert!(session
            .request_interrupt(ticket, InterruptReason::Signal)
            .is_some());
        assert_eq!(
            session.interrupts(ticket),
            Some(set(&[
                InterruptReason::Preempt,
                InterruptReason::Debug,
                InterruptReason::Signal,
            ]))
        );
        assert_eq!(
            session.take_task_interrupts(ticket),
            Some(set(&[InterruptReason::Preempt, InterruptReason::Debug]))
        );
        assert_eq!(
            session.interrupts(ticket),
            Some(set(&[InterruptReason::Preempt, InterruptReason::Signal]))
        );
        assert_eq!(
            session.take_task_interrupts(ticket),
            Some(InterruptSet::default())
        );
        assert!(task.request_interrupt(InterruptReason::Preempt));
        assert!(task.request_interrupt(InterruptReason::Preempt));
        assert_eq!(
            session.take_task_interrupts(ticket),
            Some(set(&[InterruptReason::Preempt]))
        );
        assert_eq!(
            session.interrupts(ticket),
            Some(set(&[InterruptReason::Preempt, InterruptReason::Signal]))
        );
        old = Some(ticket);
        Disposition::Park
    }));
    let old = old.unwrap();
    assert_eq!(session.interrupts(old), None);
    assert_eq!(session.take_task_interrupts(old), None);
    assert_eq!(
        session.request_interrupt(old, InterruptReason::Preempt),
        None
    );
    assert!(task.wake(5));
    let mut next = None;
    assert!(run_once(&session, 1, 5, |ticket| {
        assert_eq!(ticket.lane(), 1);
        assert_eq!(session.interrupts(ticket), Some(InterruptSet::default()));
        assert_eq!(
            session.take_task_interrupts(ticket),
            Some(InterruptSet::default())
        );
        next = Some(ticket);
        Disposition::Exit
    }));
    assert_ne!(next.unwrap().generation(), old.generation());
    assert_eq!(session.interrupts(old), None);
}

#[test]
fn hint_survives_requeue_and_park_across_lane_migration() {
    let session = DispatchSession::default();
    let group = session.create_group(300).unwrap();
    let task = group.admit(301, 4, spec(0b11, 0)).unwrap();
    assert!(run_once(&session, 0, 0, |ticket| {
        assert_eq!(ticket.lane(), 0);
        assert!(task.request_interrupt(InterruptReason::Signal));
        assert_eq!(
            session.take_task_interrupts(ticket),
            Some(set(&[InterruptReason::Signal]))
        );
        assert!(task.request_interrupt(InterruptReason::Preempt));
        Disposition::Requeue
    }));
    assert!(run_once(&session, 1, 1, |ticket| {
        assert_eq!(ticket.lane(), 1);
        assert_eq!(
            session.interrupts(ticket),
            Some(set(&[InterruptReason::Preempt]))
        );
        assert_eq!(
            session.take_task_interrupts(ticket),
            Some(set(&[InterruptReason::Preempt]))
        );
        assert!(task.request_interrupt(InterruptReason::Debug));
        Disposition::Park
    }));
    assert!(!run_once(&session, 0, 2, |_| panic!(
        "parked task ran after hint"
    )));
    assert!(task.wake(10));
    assert!(run_once(&session, 0, 10, |ticket| {
        assert_eq!(
            session.interrupts(ticket),
            Some(set(&[InterruptReason::Debug]))
        );
        assert_eq!(
            session.take_task_interrupts(ticket),
            Some(set(&[InterruptReason::Debug]))
        );
        Disposition::Exit
    }));
}

#[test]
fn parked_hint_does_not_wake_any_lane_until_explicit_unpark() {
    let session = DispatchSession::default();
    let group = session.create_group(400).unwrap();
    let task = group.admit(401, 5, spec(0b11, 0)).unwrap();
    assert!(run_once(&session, 0, 0, |ticket| {
        assert_eq!(ticket.tid(), 401);
        Disposition::Park
    }));

    let idle0 = session.arm_idle(0, 0).expect("idle lane 0");
    let idle1 = session.arm_idle(1, 0).expect("idle lane 1");
    let idle2 = session.arm_idle(2, 0).expect("idle lane 2");
    assert!(task.request_interrupt(InterruptReason::Signal));
    assert!(task.request_interrupt(InterruptReason::Debug));
    for idle in [&idle0, &idle1, &idle2] {
        assert_eq!(idle.recheck(), Ok(None));
    }
    assert_eq!(idle0.wait(Duration::ZERO), WaitOutcome::TimedOut);
    assert_eq!(idle1.wait(Duration::ZERO), WaitOutcome::TimedOut);
    assert_eq!(idle2.wait(Duration::ZERO), WaitOutcome::TimedOut);
    drop(idle0);
    drop(idle1);
    drop(idle2);
    assert!(!run_once(&session, 0, 0, |_| panic!(
        "hint must not make parked task ready"
    )));

    let idle0 = session.arm_idle(0, 0).expect("idle lane 0");
    let idle1 = session.arm_idle(1, 0).expect("idle lane 1");
    let idle2 = session.arm_idle(2, 0).expect("idle lane 2");
    assert!(task.wake(7));
    assert_eq!(idle0.wait(Duration::ZERO), WaitOutcome::Notified);
    assert_eq!(idle1.wait(Duration::ZERO), WaitOutcome::Notified);
    assert_eq!(idle2.recheck(), Ok(None));
    assert_eq!(idle2.wait(Duration::ZERO), WaitOutcome::TimedOut);
    drop(idle0);
    drop(idle1);
    drop(idle2);
    assert!(run_once(&session, 1, 7, |ticket| {
        assert_eq!(ticket.tid(), 401);
        assert_eq!(ticket.lane(), 1);
        assert_eq!(
            session.interrupts(ticket),
            Some(set(&[InterruptReason::Signal, InterruptReason::Debug]))
        );
        assert_eq!(
            session.take_task_interrupts(ticket),
            Some(set(&[InterruptReason::Signal, InterruptReason::Debug]))
        );
        Disposition::Exit
    }));
}

#[test]
fn concurrent_peer_post_after_final_take_survives_requeue_and_migrates() {
    let session = Arc::new(DispatchSession::default());
    let group = session.create_group(500).unwrap();
    let task = group.admit(501, 6, spec(0b11, 0)).unwrap();
    let (ticket_tx, ticket_rx) = mpsc::channel();
    let (take_tx, take_rx) = mpsc::channel::<()>();
    let (taken_tx, taken_rx) = mpsc::channel::<InterruptSet>();
    let (posted_tx, posted_rx) = mpsc::channel::<()>();
    std::thread::scope(|scope| {
        let worker_session = Arc::clone(&session);
        let worker = scope.spawn(move || {
            run_once(&worker_session, 0, 0, |ticket| {
                ticket_tx.send(ticket).unwrap();
                if take_rx.recv_timeout(WAIT).is_err() {
                    return Disposition::Exit;
                }
                let taken = worker_session
                    .take_task_interrupts(ticket)
                    .expect("target ticket must remain current");
                taken_tx.send(taken).unwrap();
                if posted_rx.recv_timeout(WAIT).is_err() {
                    return Disposition::Exit;
                }
                // Return immediately after this last polling point. The peer
                // post below must survive in the task entry across Requeue.
                Disposition::Requeue
            })
        });

        let ticket = ticket_rx
            .recv_timeout(WAIT)
            .expect("target callback did not start");
        assert_eq!(ticket.lane(), 0);
        assert!(task.request_interrupt(InterruptReason::Preempt));
        take_tx.send(()).expect("target take gate");
        let taken = taken_rx.recv_timeout(WAIT).expect("target take result");
        assert_eq!(taken, set(&[InterruptReason::Preempt]));

        assert!(task.request_interrupt(InterruptReason::Debug));
        posted_tx.send(()).expect("publisher gate");
        assert!(worker.join().unwrap());

        assert!(run_once(&session, 1, 1, |ticket| {
            assert_eq!(ticket.lane(), 1);
            assert_eq!(
                session.interrupts(ticket),
                Some(set(&[InterruptReason::Debug]))
            );
            assert_eq!(
                session.take_task_interrupts(ticket),
                Some(set(&[InterruptReason::Debug]))
            );
            assert_eq!(
                session.take_task_interrupts(ticket),
                Some(InterruptSet::default())
            );
            Disposition::Exit
        }));
    });
}

#[test]
fn stale_old_ticket_cannot_touch_new_active_hint_across_migration_and_lane_reuse() {
    let session = DispatchSession::default();
    let group = session.create_group(250).unwrap();
    let task = group.admit(251, 12, spec(0b11, 0)).unwrap();
    let mut old_lane0 = None;
    assert!(run_once(&session, 0, 0, |ticket| {
        assert_eq!(ticket.lane(), 0);
        old_lane0 = Some(ticket);
        Disposition::Requeue
    }));
    let old_lane0 = old_lane0.unwrap();

    let mut old_lane1 = None;
    assert!(run_once(&session, 1, 1, |ticket| {
        assert_eq!(ticket.lane(), 1);
        assert!(task.request_interrupt(InterruptReason::Signal));
        assert_eq!(
            session.interrupts(ticket),
            Some(set(&[InterruptReason::Signal]))
        );
        assert_eq!(session.interrupts(old_lane0), None);
        assert_eq!(session.take_task_interrupts(old_lane0), None);
        assert_eq!(
            session.request_interrupt(old_lane0, InterruptReason::Preempt),
            None
        );
        assert_eq!(
            session
                .take_task_interrupts(ticket)
                .expect("current migrated ticket must remain active"),
            set(&[InterruptReason::Signal])
        );
        assert_eq!(
            session.take_task_interrupts(ticket),
            Some(InterruptSet::default())
        );
        old_lane1 = Some(ticket);
        Disposition::Requeue
    }));
    let old_lane1 = old_lane1.unwrap();

    assert!(run_once(&session, 0, 2, |ticket| {
        assert_eq!(ticket.lane(), 0);
        // Same tid, epoch, engine and lane as old_lane0; only the ticket
        // generation differs, so a lane/task/engine-only check would pass it.
        assert_eq!(ticket.tid(), old_lane0.tid());
        assert_eq!(ticket.epoch(), old_lane0.epoch());
        assert_eq!(ticket.engine(), old_lane0.engine());
        assert_eq!(ticket.lane(), old_lane0.lane());
        assert_ne!(ticket.generation(), old_lane0.generation());
        assert!(task.request_interrupt(InterruptReason::Preempt));
        assert_eq!(
            session.interrupts(ticket),
            Some(set(&[InterruptReason::Preempt]))
        );
        assert_eq!(session.interrupts(old_lane0), None);
        assert_eq!(session.take_task_interrupts(old_lane0), None);
        assert_eq!(
            session.request_interrupt(old_lane0, InterruptReason::Debug),
            None
        );
        assert_eq!(session.interrupts(old_lane1), None);
        assert_eq!(session.take_task_interrupts(old_lane1), None);
        assert_eq!(
            session.request_interrupt(old_lane1, InterruptReason::Debug),
            None
        );
        assert_eq!(
            session.interrupts(ticket),
            Some(set(&[InterruptReason::Preempt]))
        );
        assert_eq!(
            session
                .take_task_interrupts(ticket)
                .expect("current reused-lane ticket must remain active"),
            set(&[InterruptReason::Preempt])
        );
        assert_eq!(session.interrupts(ticket), Some(InterruptSet::default()));
        assert_eq!(
            session.take_task_interrupts(ticket),
            Some(InterruptSet::default())
        );
        Disposition::Exit
    }));
}

#[test]
fn foreign_session_ticket_never_sees_or_consumes_local_hints() {
    let session_a = DispatchSession::default();
    let session_b = DispatchSession::default();
    let group_a = session_a.create_group(600).unwrap();
    let task_a = group_a.admit(601, 7, spec(1, 0)).unwrap();
    let group_b = session_b.create_group(600).unwrap();
    let _task_b = group_b.admit(601, 7, spec(1, 0)).unwrap();
    assert!(task_a.request_interrupt(InterruptReason::Debug));
    assert!(run_once(&session_a, 0, 0, |ticket_a| {
        assert!(run_once(&session_b, 0, 0, |ticket_b| {
            assert_eq!(ticket_a.tid(), ticket_b.tid());
            assert_eq!(ticket_a.epoch(), ticket_b.epoch());
            assert_eq!(ticket_a.engine(), ticket_b.engine());
            assert_eq!(ticket_a.lane(), ticket_b.lane());
            assert_eq!(ticket_a.generation(), ticket_b.generation());
            assert_eq!(session_a.interrupts(ticket_b), None);
            assert_eq!(session_a.take_task_interrupts(ticket_b), None);
            assert_eq!(
                session_a.request_interrupt(ticket_b, InterruptReason::Preempt),
                None
            );
            assert_eq!(session_b.interrupts(ticket_a), None);
            assert_eq!(session_b.take_task_interrupts(ticket_a), None);
            assert_eq!(
                session_b.request_interrupt(ticket_a, InterruptReason::Preempt),
                None
            );
            assert_eq!(
                session_a.interrupts(ticket_a),
                Some(set(&[InterruptReason::Debug]))
            );
            Disposition::Exit
        }));
        assert_eq!(
            session_a.interrupts(ticket_a),
            Some(set(&[InterruptReason::Debug]))
        );
        assert_eq!(
            session_a
                .take_task_interrupts(ticket_a)
                .expect("local active ticket must remain current"),
            set(&[InterruptReason::Debug])
        );
        assert_eq!(
            session_a.take_task_interrupts(ticket_a),
            Some(InterruptSet::default())
        );
        Disposition::Exit
    }));
}

#[test]
fn close_and_recycle_drop_pending_hints_without_leaking_across_epochs() {
    let session = DispatchSession::default();
    let group = session.create_group(700).unwrap();
    let old_task = group.admit(701, 8, spec(1, 0)).unwrap();
    assert!(old_task.request_interrupt(InterruptReason::Preempt));
    assert!(old_task.close());
    assert!(!old_task.request_interrupt(InterruptReason::Debug));
    let recycled = group.admit(701, 9, spec(1, 0)).unwrap();
    assert!(!old_task.request_interrupt(InterruptReason::Signal));
    assert!(run_once(&session, 0, 0, |ticket| {
        assert_eq!(ticket.tid(), 701);
        assert_eq!(ticket.engine(), 9);
        assert_eq!(session.interrupts(ticket), Some(InterruptSet::default()));
        assert_eq!(
            session.take_task_interrupts(ticket),
            Some(InterruptSet::default())
        );
        Disposition::Park
    }));
    assert!(recycled.request_interrupt(InterruptReason::Debug));
    assert!(group.close());
    assert!(!recycled.request_interrupt(InterruptReason::Signal));
    assert!(!recycled.wake(1));

    let next_group = session.create_group(700).unwrap();
    let _next_task = next_group.admit(701, 10, spec(1, 0)).unwrap();
    assert!(!recycled.request_interrupt(InterruptReason::Signal));
    assert!(run_once(&session, 0, 0, |ticket| {
        assert_eq!(ticket.engine(), 10);
        assert_eq!(session.interrupts(ticket), Some(InterruptSet::default()));
        assert_eq!(
            session.take_task_interrupts(ticket),
            Some(InterruptSet::default())
        );
        Disposition::Exit
    }));
}
