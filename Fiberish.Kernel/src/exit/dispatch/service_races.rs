//! B33b host-service race regressions through the public resident APIs.

use crate::resident::{DispatchSession, Disposition, ReadySpec, WaitOutcome};
use std::sync::mpsc::{self, RecvTimeoutError};
use std::thread;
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

fn runs(session: &DispatchSession, lane: u32, now: i64) -> u32 {
    session.run_ready(lane, 1, || now, |_| panic!("unexpected runnable work"))
}

#[test]
fn early_reply_retires_then_migrates_before_stale_ticket_and_single_take() {
    let session = &DispatchSession::default();
    let group = session.create_group(100).unwrap();
    let _task = group.admit(101, 1, spec(0b11, 0)).unwrap();
    let (started_tx, started_rx) = mpsc::sync_channel(1);
    let (release_tx, release_rx) = mpsc::sync_channel::<()>(1);
    let (old_run, old_ticket) = thread::scope(|scope| {
        let release_tx = release_tx;
        let worker_session = session;
        let worker = scope.spawn(move || {
            worker_session.run_ready(
                0,
                1,
                || 0,
                |run| {
                    let ticket = worker_session.submit_service(run, 0xA1).unwrap();
                    started_tx.try_send((run, ticket)).expect("send held run");
                    match release_rx.recv_timeout(WAIT) {
                        Ok(()) => Disposition::Park,
                        Err(RecvTimeoutError::Disconnected) => Disposition::Exit,
                        Err(RecvTimeoutError::Timeout) => panic!("held callback timed out"),
                    }
                },
            )
        });
        let (old_run, old_ticket) = started_rx.recv_timeout(WAIT).expect("worker start");
        let (started, payload) = session.start_service().expect("start request");
        assert_eq!((started, payload), (old_ticket, 0xA1));
        let idle = session.arm_idle(1, 0).expect("lane 1 idle");
        let reply = scope.spawn(move || session.complete_service(old_ticket, 0x5A, 10));
        assert!(reply.join().unwrap(), "reply before retirement accepted");
        assert_eq!(idle.recheck(), Ok(None), "early reply notified");
        drop(idle);
        assert_eq!(runs(session, 1, 11), 0);
        let idle = session.arm_idle(1, 11).expect("lane 1 rearmed idle");
        assert_eq!(idle.recheck(), Ok(None), "requeue woke before retirement");
        release_tx.try_send(()).expect("release held callback");
        assert_eq!(worker.join().unwrap(), 1);
        assert_eq!(idle.recheck(), Ok(Some(WaitOutcome::Notified)));
        drop(idle);
        (old_run, old_ticket)
    });
    assert_eq!(
        (old_run.tid(), old_run.engine(), old_run.lane()),
        (101, 1, 0)
    );
    assert_eq!(
        session.run_ready(
            1,
            1,
            || 12,
            |run| {
                assert_eq!(
                    (run.tid(), run.epoch(), run.engine(), run.lane()),
                    (old_run.tid(), old_run.epoch(), old_run.engine(), 1)
                );
                assert_ne!(run.generation(), old_run.generation());
                assert_eq!(session.take_service_result(old_run), None);
                assert_eq!(session.submit_service(old_run, 0), Err(-22));
                assert_eq!(session.take_service_result(run), Some((old_ticket, 0x5A)));
                assert_eq!(session.take_service_result(run), None);
                Disposition::Exit
            }
        ),
        1
    );
    assert_eq!(runs(session, 0, 13), 0);
    assert_eq!(runs(session, 1, 13), 0);
}

#[test]
fn group_close_cancels_queued_and_late_active_reply_leaves_reused_tid_waiting() {
    let session = &DispatchSession::default();
    let group = session.create_group(200).unwrap();
    group.admit(201, 5, spec(1, 0)).unwrap();
    group.admit(202, 6, spec(1, 1)).unwrap();
    let mut old_tickets = Vec::new();
    let mut old_run = None;
    assert_eq!(
        session.run_ready(
            0,
            2,
            || 0,
            |run| {
                if run.tid() == 201 {
                    old_run = Some(run);
                }
                let ticket = session.submit_service(run, run.tid() as u64).unwrap();
                old_tickets.push(ticket);
                Disposition::Park
            }
        ),
        2
    );
    let old_run = old_run.unwrap();
    let (active, queued) = (old_tickets[0], old_tickets[1]);
    assert_eq!(session.start_service(), Some((active, 201)));
    assert!(group.close());
    assert!(!session.complete_service(queued, 0xBAD, 1));
    assert!(session.start_service().is_none());

    let group = session.create_group(200).expect("reuse TGID");
    let replacement = group.admit(201, 5, spec(1, 0)).expect("reuse TID/engine");
    let mut new_ticket = None;
    let mut new_run = None;
    assert_eq!(
        session.run_ready(
            0,
            1,
            || 2,
            |run| {
                assert_eq!((run.tid(), run.engine()), (201, 5));
                new_run = Some(run);
                new_ticket = Some(session.submit_service(run, 0x222).unwrap());
                Disposition::Park
            }
        ),
        1
    );
    let new_ticket = new_ticket.unwrap();
    let new_run = new_run.unwrap();
    assert_eq!((old_run.tid(), old_run.engine()), (201, 5));
    assert_ne!(new_run.epoch(), old_run.epoch());
    assert_ne!(new_ticket, active);
    let idle0 = session.arm_idle(0, 2).expect("lane 0 idle");
    let idle1 = session.arm_idle(1, 2).expect("lane 1 idle");
    assert!(!replacement.wake(3), "service pending blocks external wake");
    let (first, duplicate) = thread::scope(|scope| {
        scope
            .spawn(move || {
                let first = session.complete_service(active, 0xDEAD, 10);
                let duplicate = session.complete_service(active, 0xDEAD, 10);
                (first, duplicate)
            })
            .join()
            .unwrap()
    });
    assert_eq!((first, duplicate), (true, false));
    assert_eq!(idle0.recheck(), Ok(None), "old completion woke replacement");
    assert_eq!(idle1.recheck(), Ok(None));
    drop((idle0, idle1));
    assert_eq!(runs(session, 0, 11), 0);
    let idle0 = session.arm_idle(0, 11).expect("lane 0 idle");
    let idle1 = session.arm_idle(1, 11).expect("lane 1 idle");
    assert_eq!(session.start_service(), Some((new_ticket, 0x222)));
    assert!(session.complete_service(new_ticket, 0x77, 12));
    assert!(!session.complete_service(new_ticket, 0x77, 12));
    assert_eq!(idle0.recheck(), Ok(Some(WaitOutcome::Notified)));
    assert_eq!(idle1.recheck(), Ok(None), "unrelated idle lane notified");
    drop((idle0, idle1));
    assert_eq!(runs(session, 1, 13), 0);
    assert_eq!(
        session.run_ready(
            0,
            1,
            || 13,
            |run| {
                assert_eq!(
                    (run.tid(), run.epoch(), run.engine(), run.lane()),
                    (201, new_run.epoch(), 5, 0)
                );
                assert_ne!(run.generation(), new_run.generation());
                assert_eq!(session.take_service_result(old_run), None);
                assert_eq!(session.submit_service(old_run, 0), Err(-22));
                assert_eq!(session.take_service_result(run), Some((new_ticket, 0x77)));
                assert_eq!(session.take_service_result(run), None);
                Disposition::Exit
            }
        ),
        1
    );
    assert!(group.close());
    assert!(!group.close());
}
