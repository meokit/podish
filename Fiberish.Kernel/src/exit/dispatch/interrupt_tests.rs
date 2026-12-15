//! B31 targeted interrupt slice: public `resident` API only.
//! An acknowledgement proves only the named run stopped; it says nothing about
//! TLB synchronization, signal consumption or future reentry.

use crate::resident::InterruptReason::{Debug, Exit, Invalidate, Preempt, Signal};
use crate::resident::*;
use std::sync::mpsc::{self, Receiver, SyncSender};
use std::sync::Arc;
use std::thread::{self, JoinHandle};
use std::time::Duration;

const NOW: i64 = 0;
const WAIT: Duration = Duration::from_secs(5);
const ALL: [InterruptReason; 5] = [Preempt, Signal, Debug, Invalidate, Exit];

fn ready(allowed: u64) -> ReadySpec {
    ReadySpec {
        allowed,
        rank: 0,
        since: NOW,
        order: 0,
    }
}

fn check(session: &DispatchSession, ticket: RunTicket, expected: &[InterruptReason]) {
    let set = session.interrupts(ticket).expect("active ticket");
    for reason in ALL {
        assert_eq!(set.contains(reason), expected.contains(&reason));
    }
    assert_eq!(set.is_empty(), expected.is_empty());
}

fn run_one(
    session: &DispatchSession,
    lane: u32,
    mut decide: impl FnMut(RunTicket) -> Disposition,
) -> RunTicket {
    let mut seen = None;
    let ran = session.run_ready(
        lane,
        1,
        || NOW,
        |ticket| {
            seen = Some(ticket);
            decide(ticket)
        },
    );
    assert_eq!(ran, 1);
    seen.expect("callback")
}

struct Held {
    ticket: RunTicket,
    release: SyncSender<()>,
    handle: Option<JoinHandle<()>>,
}

impl Held {
    fn finish(mut self) -> RunTicket {
        let _ = self.release.try_send(());
        self.handle.take().unwrap().join().expect("held worker");
        self.ticket
    }
}

impl Drop for Held {
    fn drop(&mut self) {
        let _ = self.release.try_send(());
        let _ = self.handle.take().map(|handle| handle.join());
    }
}

fn hold(
    session: Arc<DispatchSession>,
    lane: u32,
    mut decide: impl FnMut(RunTicket) -> Disposition + Send + 'static,
) -> Held {
    let (ticket_tx, ticket_rx) = mpsc::sync_channel(1);
    let (release_tx, release_rx) = mpsc::sync_channel(1);
    let handle = thread::spawn(move || {
        let ran = session.run_ready(
            lane,
            1,
            || NOW,
            |ticket| {
                ticket_tx.send(ticket).expect("handshake");
                release_rx.recv_timeout(WAIT).expect("release");
                decide(ticket)
            },
        );
        assert_eq!(ran, 1);
    });
    let ticket = match ticket_rx.recv_timeout(WAIT) {
        Ok(ticket) => ticket,
        Err(err) => {
            let _ = release_tx.try_send(());
            let _ = handle.join();
            panic!("held worker did not publish a ticket: {err}");
        }
    };
    Held {
        ticket,
        release: release_tx,
        handle: Some(handle),
    }
}

struct Channels {
    own: SyncSender<RunTicket>,
    peer: Receiver<RunTicket>,
    posted: SyncSender<()>,
    peer_posted: Receiver<()>,
}

fn mutual_worker(
    session: &DispatchSession,
    lane: u32,
    tid: i32,
    engine: u64,
    reason: InterruptReason,
    expected: InterruptReason,
    channels: Channels,
) -> (RunTicket, InterruptReceipt) {
    let mut result = None;
    let ran = session.run_ready(
        lane,
        1,
        || NOW,
        |ticket| {
            let got = (ticket.tid(), ticket.engine(), ticket.lane());
            assert_eq!(got, (tid, engine, lane));
            channels.own.send(ticket).expect("handshake");
            let peer = channels.peer.recv_timeout(WAIT).expect("peer ticket");
            let receipt = session.request_interrupt(peer, reason).expect("peer");
            channels.posted.send(()).expect("handshake");
            channels
                .peer_posted
                .recv_timeout(WAIT)
                .expect("peer posted");
            check(session, ticket, &[expected]);
            check(session, peer, &[reason]);
            // Neither worker may retire until both checked their own and peer sets.
            channels.posted.send(()).expect("handshake");
            channels
                .peer_posted
                .recv_timeout(WAIT)
                .expect("peer checked");
            result = Some((ticket, receipt));
            Disposition::Exit
        },
    );
    assert_eq!(ran, 1);
    result.expect("callback ran")
}

#[test]
fn concurrent_workers_interrupt_each_other_and_see_both_requests() {
    let session = DispatchSession::default();
    let group = session.create_group(100).unwrap();
    let _a = group.admit(1, 10, ready(1)).unwrap();
    let _b = group.admit(2, 20, ready(2)).unwrap();
    let (own_a_tx, own_a_rx) = mpsc::sync_channel(1);
    let (own_b_tx, own_b_rx) = mpsc::sync_channel(1);
    let (post_a_tx, post_a_rx) = mpsc::sync_channel(1);
    let (post_b_tx, post_b_rx) = mpsc::sync_channel(1);
    let session_ref = &session;
    let (a, b) = thread::scope(|scope| {
        let worker_a = scope.spawn(move || {
            let channels = Channels {
                own: own_a_tx,
                peer: own_b_rx,
                posted: post_a_tx,
                peer_posted: post_b_rx,
            };
            mutual_worker(session_ref, 0, 1, 10, Preempt, Signal, channels)
        });
        let worker_b = scope.spawn(move || {
            let channels = Channels {
                own: own_b_tx,
                peer: own_a_rx,
                posted: post_b_tx,
                peer_posted: post_a_rx,
            };
            mutual_worker(session_ref, 1, 2, 20, Signal, Preempt, channels)
        });
        let a = worker_a.join();
        let b = worker_b.join();
        (a, b)
    });
    let (ticket_a, receipt_a) = a.unwrap();
    let (ticket_b, receipt_b) = b.unwrap();
    assert_eq!(receipt_a.ticket(), ticket_b);
    assert_eq!(receipt_b.ticket(), ticket_a);
    assert_eq!((receipt_a.reason(), receipt_b.reason()), (Preempt, Signal));
    assert_ne!(receipt_a, receipt_b);
    assert_eq!(session.interrupt_retired(receipt_a), Some(true));
    assert_eq!(session.interrupt_retired(receipt_b), Some(true));
    assert_eq!(session.interrupts(ticket_a), None);
    assert_eq!(session.request_interrupt(ticket_b, Debug), None);
}

#[test]
fn repeated_requests_are_distinct_receipts_but_reasons_coalesce_until_retirement() {
    let session = Arc::new(DispatchSession::default());
    let group = session.create_group(200).unwrap();
    let _task = group.admit(1, 30, ready(1)).unwrap();
    let callback_session = Arc::clone(&session);
    let held = hold(Arc::clone(&session), 0, move |ticket| {
        check(&callback_session, ticket, &ALL);
        Disposition::Exit
    });
    let ticket = held.ticket;
    check(&session, ticket, &[]);
    let first = session.request_interrupt(ticket, Preempt).unwrap();
    let second = session.request_interrupt(ticket, Preempt).unwrap();
    assert_ne!(first, second);
    assert_eq!((first.ticket(), first.reason()), (ticket, Preempt));
    assert_ne!(first.sequence(), 0);
    assert!(second.sequence() > first.sequence());
    check(&session, ticket, &[Preempt]);
    assert_eq!(session.interrupt_retired(first), Some(false));

    let mut receipts = vec![first, second];
    let mut previous = second;
    for reason in [Signal, Debug, Invalidate, Exit] {
        let receipt = session.request_interrupt(ticket, reason).unwrap();
        assert_eq!((receipt.ticket(), receipt.reason()), (ticket, reason));
        assert!(receipt.sequence() > previous.sequence());
        assert_eq!(session.interrupt_retired(receipt), Some(false));
        receipts.push(receipt);
        previous = receipt;
    }
    check(&session, ticket, &ALL);
    check(&session, ticket, &ALL);

    assert_eq!(held.finish(), ticket);
    for receipt in receipts {
        assert_eq!(session.interrupt_retired(receipt), Some(true));
    }
    assert_eq!(session.interrupts(ticket), None);
    assert_eq!(session.request_interrupt(ticket, Debug), None);
}

#[test]
fn stale_and_foreign_tickets_and_receipts_are_rejected() {
    let session = Arc::new(DispatchSession::default());
    let other = Arc::new(DispatchSession::default());
    let group = session.create_group(300).unwrap();
    let other_group = other.create_group(300).unwrap();
    let _task = group.admit(1, 40, ready(1)).unwrap();
    let _other_task = other_group.admit(1, 40, ready(1)).unwrap();
    let held = hold(Arc::clone(&session), 0, |_| Disposition::Exit);
    let other_held = hold(Arc::clone(&other), 0, |_| Disposition::Exit);
    let ticket = held.ticket;
    let other_ticket = other_held.ticket;
    assert_eq!(other_ticket.tid(), ticket.tid());
    assert_eq!(other_ticket.engine(), ticket.engine());
    assert_eq!(other_ticket.lane(), ticket.lane());
    assert_eq!(session.request_interrupt(other_ticket, Preempt), None);
    assert_eq!(session.interrupts(other_ticket), None);
    assert_eq!(other.request_interrupt(ticket, Preempt), None);
    assert_eq!(other.interrupts(ticket), None);
    check(&session, ticket, &[]);

    let local = session.request_interrupt(ticket, Signal).unwrap();
    let foreign = other.request_interrupt(other_ticket, Debug).unwrap();
    assert_eq!(session.interrupt_retired(foreign), None);
    assert_eq!(other.interrupt_retired(local), None);
    assert_eq!(session.interrupt_retired(local), Some(false));
    assert_eq!(other.interrupt_retired(foreign), Some(false));
    check(&session, ticket, &[Signal]);
    check(&other, other_ticket, &[Debug]);

    assert_eq!(held.finish(), ticket);
    assert_eq!(other_held.finish(), other_ticket);
    assert_eq!(session.request_interrupt(ticket, Signal), None);
    assert_eq!(session.interrupts(ticket), None);
    assert_eq!(session.interrupt_retired(local), Some(true));
    assert_eq!(session.interrupt_retired(foreign), None);
    assert_eq!(other.interrupt_retired(foreign), Some(true));
}

#[test]
fn requeued_run_migrates_fresh_and_reused_lane_engine_tid_start_empty() {
    let session = DispatchSession::default();
    let group = session.create_group(400).unwrap();
    let _old = group.admit(1, 50, ready(3)).unwrap();
    let mut old_receipts = Vec::new();
    let old = run_one(&session, 0, |ticket| {
        let first = session.request_interrupt(ticket, Preempt).unwrap();
        let second = session.request_interrupt(ticket, Signal).unwrap();
        old_receipts.extend([first, second]);
        check(&session, ticket, &[Preempt, Signal]);
        Disposition::Requeue
    });
    assert_eq!(session.request_interrupt(old, Debug), None);
    assert_eq!(session.interrupt_retired(old_receipts[0]), Some(true));

    let mut new_receipt = None;
    let migrated = run_one(&session, 1, |ticket| {
        let got = (ticket.tid(), ticket.epoch(), ticket.engine(), ticket.lane());
        assert_eq!(got, (1, old.epoch(), 50, 1));
        assert_ne!(ticket.generation(), old.generation());
        assert_eq!(session.interrupt_retired(old_receipts[0]), Some(true));
        assert_eq!(session.interrupt_retired(old_receipts[1]), Some(true));
        assert_eq!(session.request_interrupt(old, Debug), None);
        check(&session, ticket, &[]);
        new_receipt = Some(session.request_interrupt(ticket, Debug).unwrap());
        check(&session, ticket, &[Debug]);
        Disposition::Exit
    });
    assert_eq!(session.interrupt_retired(new_receipt.unwrap()), Some(true));
    assert_eq!(session.interrupts(migrated), None);

    let _reused = group.admit(2, 50, ready(3)).unwrap();
    run_one(&session, 1, |ticket| {
        assert_eq!((ticket.tid(), ticket.engine(), ticket.lane()), (2, 50, 1));
        check(&session, ticket, &[]);
        Disposition::Exit
    });

    let _reused_tid = group.admit(1, 60, ready(1)).unwrap();
    run_one(&session, 0, |ticket| {
        assert_eq!((ticket.tid(), ticket.engine(), ticket.lane()), (1, 60, 0));
        assert_ne!(ticket.epoch(), old.epoch());
        check(&session, ticket, &[]);
        Disposition::Exit
    });
}

#[test]
fn task_and_group_close_post_exit_without_early_retirement() {
    let session = Arc::new(DispatchSession::default());
    let group = session.create_group(500).unwrap();
    let task = group.admit(1, 70, ready(1)).unwrap();
    let callback_session = Arc::clone(&session);
    let held = hold(Arc::clone(&session), 0, move |ticket| {
        check(&callback_session, ticket, &[Preempt, Exit, Debug]);
        Disposition::Requeue
    });
    let ticket = held.ticket;
    let pre = session.request_interrupt(ticket, Preempt).unwrap();
    assert!(task.close());
    assert!(!task.close());
    check(&session, ticket, &[Preempt, Exit]);
    assert_eq!(session.interrupt_retired(pre), Some(false));
    let debug = session.request_interrupt(ticket, Debug).unwrap();
    check(&session, ticket, &[Preempt, Exit, Debug]);
    let _sibling = group.admit(2, 71, ready(1)).unwrap();
    assert!(group.admit(1, 70, ready(1)).is_none());
    assert_eq!(session.run_ready(0, 1, || NOW, |_| panic!("lane held")), 0);
    assert_eq!(held.finish(), ticket);
    assert_eq!(session.interrupt_retired(pre), Some(true));
    assert_eq!(session.interrupt_retired(debug), Some(true));
    run_one(&session, 0, |ticket| {
        assert_eq!((ticket.tid(), ticket.engine(), ticket.lane()), (2, 71, 0));
        check(&session, ticket, &[]);
        Disposition::Exit
    });

    let group = session.create_group(600).unwrap();
    let first = group.admit(1, 80, ready(1)).unwrap();
    let _second = group.admit(2, 81, ready(2)).unwrap();
    let callback_session = Arc::clone(&session);
    let held_a = hold(Arc::clone(&session), 0, move |ticket| {
        check(&callback_session, ticket, &[Signal, Exit]);
        Disposition::Requeue
    });
    let held_b = hold(Arc::clone(&session), 1, |_| Disposition::Exit);
    let ticket_a = held_a.ticket;
    let ticket_b = held_b.ticket;
    let receipt_a = session.request_interrupt(ticket_a, Signal).unwrap();
    let receipt_b = session.request_interrupt(ticket_b, Signal).unwrap();
    assert!(group.close());
    assert!(!first.close());
    check(&session, ticket_a, &[Signal, Exit]);
    check(&session, ticket_b, &[Signal, Exit]);
    assert_eq!(session.interrupt_retired(receipt_a), Some(false));
    assert_eq!(session.interrupt_retired(receipt_b), Some(false));

    let other = session.create_group(601).unwrap();
    assert!(other.admit(9, 80, ready(1 << 2)).is_none());
    let _other_task = other.admit(10, 82, ready(1 << 1)).unwrap();
    assert_eq!(session.run_ready(1, 1, || NOW, |_| panic!("lane held")), 0);
    assert_eq!(held_a.finish(), ticket_a);
    assert_eq!(session.interrupt_retired(receipt_a), Some(true));
    assert_eq!(session.interrupt_retired(receipt_b), Some(false));
    check(&session, ticket_b, &[Signal, Exit]);
    assert_eq!(held_b.finish(), ticket_b);
    assert_eq!(session.interrupt_retired(receipt_b), Some(true));
    let _replacement = other.admit(9, 80, ready(1 << 2)).unwrap();
    run_one(&session, 2, |ticket| {
        assert_eq!((ticket.tid(), ticket.engine(), ticket.lane()), (9, 80, 2));
        check(&session, ticket, &[]);
        Disposition::Exit
    });
}

#[test]
fn held_target_interrupt_stays_private_and_other_lanes_progress() {
    let session = Arc::new(DispatchSession::default());
    let group = session.create_group(700).unwrap();
    let _target = group.admit(1, 90, ready(1)).unwrap();
    let callback_session = Arc::clone(&session);
    let held = hold(Arc::clone(&session), 0, move |ticket| {
        check(&callback_session, ticket, &[Invalidate]);
        Disposition::Exit
    });
    let target = held.ticket;
    let receipt = session.request_interrupt(target, Invalidate).unwrap();
    assert_eq!(session.interrupt_retired(receipt), Some(false));

    let parked = group.admit(11, 100, ready(2)).unwrap();
    let exited = group.admit(12, 101, ready(2)).unwrap();
    let mut calls = 0;
    let expected = [(11, 100), (12, 101)];
    let ran = session.run_ready(
        1,
        2,
        || NOW,
        |ticket| {
            let index = calls;
            calls += 1;
            let (tid, engine) = expected[index];
            assert_eq!(
                (ticket.tid(), ticket.engine(), ticket.lane()),
                (tid, engine, 1)
            );
            check(&session, ticket, &[]);
            if index == 0 {
                Disposition::Park
            } else {
                Disposition::Exit
            }
        },
    );
    assert_eq!((ran, calls), (2, 2));
    assert!(parked.wake(NOW));
    assert!(!parked.wake(NOW));
    assert!(!exited.wake(NOW));
    let resumed = run_one(&session, 1, |ticket| {
        assert_eq!((ticket.tid(), ticket.engine(), ticket.lane()), (11, 100, 1));
        check(&session, ticket, &[]);
        Disposition::Exit
    });
    assert_eq!(resumed.tid(), 11);

    for (lane, tid, engine) in [(2u32, 21, 102u64), (3, 22, 103)] {
        let _task = group.admit(tid, engine, ready(1u64 << lane)).unwrap();
        run_one(&session, lane, |ticket| {
            let got = (ticket.lane(), ticket.tid(), ticket.engine());
            assert_eq!(got, (lane, tid, engine));
            check(&session, ticket, &[]);
            Disposition::Exit
        });
    }
    assert_eq!(session.interrupt_retired(receipt), Some(false));
    check(&session, target, &[Invalidate]);
    assert_eq!(held.finish(), target);
    assert_eq!(session.interrupt_retired(receipt), Some(true));
}
