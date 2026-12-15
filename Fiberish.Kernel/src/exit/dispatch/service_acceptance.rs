//! B33b acceptance test for held host-service requests and exact-once delivery.

use crate::resident::{
    DispatchSession, Disposition, ReadySpec, RunTicket, ServiceTicket, WaitOutcome,
};
use std::sync::mpsc::{self, Receiver};
use std::thread::{self, ThreadId};
use std::time::Duration;

const NOW: i64 = 0;
const WAIT: Duration = Duration::from_secs(5);
const A_TID: i32 = 1;
const B_TID: i32 = 2;
const PAYLOAD_A: u64 = 0xA0;
const PAYLOAD_B: u64 = 0xB0;

type Event = (ServiceTicket, ThreadId);

fn spec(allowed: u64, order: i64) -> ReadySpec {
    ReadySpec {
        allowed,
        rank: 10,
        since: NOW,
        order,
    }
}

fn recv<T>(rx: &Receiver<T>) -> T {
    rx.recv_timeout(WAIT).expect("worker event")
}

fn result_of(payload: u64) -> i64 {
    0x4000 + i64::try_from(payload).expect("payload fits")
}

fn on_thread<'scope, 'env>(
    scope: &'scope thread::Scope<'scope, 'env>,
    run: impl FnOnce() + Send + 'scope,
) -> ThreadId {
    let handle = scope.spawn(move || {
        run();
        thread::current().id()
    });
    handle.join().expect("scoped thread")
}

fn run_one(
    s: &DispatchSession,
    lane: u32,
    d: Disposition,
    mut f: impl FnMut(&DispatchSession, RunTicket),
) {
    let caller = thread::current().id();
    let ran = s.run_ready(
        lane,
        1,
        || NOW,
        |run| {
            assert_eq!(thread::current().id(), caller, "callback thread changed");
            f(s, run);
            d
        },
    );
    assert_eq!(ran, 1);
}

fn park_submit(s: &DispatchSession, lane: u32, tid: i32, payload: u64) -> Event {
    let mut event = None;
    run_one(s, lane, Disposition::Park, |s, run| {
        assert_eq!((run.tid(), run.lane()), (tid, lane));
        let ticket = s.submit_service(run, payload).expect("submit");
        event = Some((ticket, thread::current().id()));
    });
    event.expect("service event")
}

fn take_result(s: &DispatchSession, lane: u32, tid: i32, ticket: ServiceTicket, payload: u64) {
    run_one(s, lane, Disposition::Exit, |s, run| {
        assert_eq!((run.tid(), run.lane()), (tid, lane));
        let result = Some((ticket, result_of(payload)));
        assert_eq!(s.take_service_result(run), result);
        assert_eq!(s.take_service_result(run), None);
    });
}

fn complete_twice(s: &DispatchSession, ticket: ServiceTicket, result: i64) {
    assert!(s.complete_service(ticket, result, NOW));
    assert!(!s.complete_service(ticket, result, NOW));
}

#[test]
fn held_service_preserves_per_lane_progress_and_exact_once_delivery() {
    for lanes in [2usize, 4] {
        let session = DispatchSession::default();
        let group = session.create_group(300 + lanes as i32).unwrap();
        let mut tasks = vec![
            group.admit(A_TID, 1, spec(1, 0)).unwrap(),
            group.admit(B_TID, 2, spec(1, 1)).unwrap(),
        ];

        thread::scope(|scope| {
            let owner = thread::current().id();
            let (a_tx, a_rx) = mpsc::sync_channel::<Event>(1);
            let (gate_b_tx, gate_b_rx) = mpsc::sync_channel::<()>(1);
            let (go0_tx, go0_rx) = mpsc::sync_channel::<()>(1);
            let (b_done_tx, b_done_rx) = mpsc::sync_channel::<()>(1);
            let (go_a_tx, go_a_rx) = mpsc::sync_channel::<()>(1);
            let s = &session;
            let worker0 = scope.spawn(move || {
                let id = thread::current().id();
                let (a_ticket, a_thread) = park_submit(s, 0, A_TID, PAYLOAD_A);
                a_tx.try_send((a_ticket, a_thread)).unwrap();
                gate_b_rx.recv_timeout(WAIT).unwrap();
                let (b_ticket, b_thread) = park_submit(s, 0, B_TID, PAYLOAD_B);
                a_tx.try_send((b_ticket, b_thread)).unwrap();
                go0_rx.recv_timeout(WAIT).unwrap();
                take_result(s, 0, B_TID, b_ticket, PAYLOAD_B);
                b_done_tx.try_send(()).unwrap();
                go_a_rx.recv_timeout(WAIT).unwrap();
                take_result(s, 0, A_TID, a_ticket, PAYLOAD_A);
                id
            });

            let (a_ticket, a_thread) = recv(&a_rx);
            assert_eq!(session.start_service(), Some((a_ticket, PAYLOAD_A)));
            gate_b_tx.try_send(()).unwrap();

            let mut worker_ids = vec![a_thread];
            let mut expected = vec![(a_ticket, PAYLOAD_A)];
            let mut peers = Vec::new();
            for lane_index in 1..lanes {
                let lane = u32::try_from(lane_index).unwrap();
                let tid = i32::try_from(lane_index + 2).unwrap();
                let payload = 0xC000 + u64::from(lane);
                tasks.push(
                    group
                        .admit(tid, u64::from(lane) + 3, spec(1 << lane, i64::from(lane)))
                        .unwrap(),
                );
                let (sub_tx, sub_rx) = mpsc::sync_channel::<Event>(1);
                let (go_tx, go_rx) = mpsc::sync_channel::<()>(1);
                let worker = scope.spawn(move || {
                    let id = thread::current().id();
                    let (ticket, callback_thread) = park_submit(s, lane, tid, payload);
                    sub_tx.try_send((ticket, callback_thread)).unwrap();
                    go_rx.recv_timeout(WAIT).unwrap();
                    take_result(s, lane, tid, ticket, payload);
                    id
                });
                peers.push((payload, sub_rx, go_tx, worker));
            }

            let (b_ticket, b_thread) = recv(&a_rx);
            assert_eq!(b_thread, a_thread, "A and B callback threads differ");
            expected.push((b_ticket, PAYLOAD_B));
            for (payload, sub_rx, _, _) in &peers {
                let (ticket, callback_thread) = recv(sub_rx);
                assert!(!worker_ids.contains(&callback_thread) && callback_thread != owner);
                worker_ids.push(callback_thread);
                expected.push((ticket, *payload));
            }
            assert!(worker_ids.len() == lanes && !worker_ids.contains(&owner));
            for (i, &(ticket, _)) in expected.iter().enumerate() {
                assert!(expected[..i].iter().all(|&(prior, _)| prior != ticket));
            }

            let mut queued = expected;
            queued.retain(|&(t, _)| t != a_ticket);
            assert_eq!(queued.len(), lanes);
            let mut start_order = vec![(a_ticket, PAYLOAD_A)];
            for _ in 0..lanes {
                let (ticket, payload) = session.start_service().unwrap();
                let i = queued.iter().position(|x| x.0 == ticket).unwrap();
                assert_eq!(payload, queued.swap_remove(i).1);
                start_order.push((ticket, payload));
            }
            assert!(queued.is_empty() && session.start_service().is_none());

            let mut producer_ids = Vec::new();
            for &(ticket, payload) in start_order[1..].iter().rev() {
                let result = result_of(payload);
                let producer = on_thread(scope, move || complete_twice(s, ticket, result));
                assert!(
                    producer != owner
                        && !producer_ids.contains(&producer)
                        && !worker_ids.contains(&producer)
                );
                producer_ids.push(producer);
            }

            go0_tx.try_send(()).unwrap();
            for (i, (_, _, go_tx, worker)) in peers.into_iter().enumerate() {
                go_tx.try_send(()).unwrap();
                assert_eq!(worker.join().unwrap(), worker_ids[i + 1]);
            }
            recv(&b_done_rx);

            let idle = session.arm_idle(0, NOW).unwrap();
            let unrelated: Vec<_> = (1..u32::try_from(lanes).unwrap())
                .map(|lane| session.arm_idle(lane, NOW).unwrap())
                .collect();
            assert_eq!(idle.recheck(), Ok(None));
            assert!(unrelated.iter().all(|w| w.recheck() == Ok(None)));

            let result = result_of(PAYLOAD_A);
            let a_producer = on_thread(scope, move || complete_twice(s, a_ticket, result));
            assert!(
                a_producer != owner
                    && !producer_ids.contains(&a_producer)
                    && !worker_ids.contains(&a_producer)
            );
            assert_eq!(idle.wait(WAIT), WaitOutcome::Notified);
            assert!(unrelated.iter().all(|w| w.recheck() == Ok(None)));
            drop((idle, unrelated));
            go_a_tx.try_send(()).unwrap();
            assert_eq!(worker0.join().unwrap(), a_thread);

            assert_eq!(session.run_ready(0, 1, || NOW, |_| panic!("A requeued")), 0);
            for task in &tasks {
                assert!(!task.close(), "task still live after Exit");
            }
            assert!(group.close());
        });
    }
}
