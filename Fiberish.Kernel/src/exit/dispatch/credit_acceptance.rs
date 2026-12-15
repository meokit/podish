//! B33e controlled host-service credit-wait acceptance tests.

use crate::resident::{
    DispatchGroup, DispatchSession, DispatchTask, Disposition, ReadySpec, RunTicket, ServiceTicket,
    WaitOutcome,
};
use std::sync::mpsc::{self, RecvTimeoutError, SyncSender};
use std::thread;
use std::time::Duration;

const WAIT: Duration = Duration::from_secs(5);

struct Request {
    task: DispatchTask,
    ticket: ServiceTicket,
    payload: u64,
}

fn admit(group: &DispatchGroup, tid: i32, order: i64, allowed: u64) -> DispatchTask {
    group
        .admit(
            tid,
            tid as u64,
            ReadySpec {
                allowed,
                rank: 10,
                since: 0,
                order,
            },
        )
        .expect("admit task")
}

fn send<T: std::fmt::Debug>(tx: &SyncSender<T>, value: T) {
    tx.try_send(value).expect("bounded gate send");
}

fn recv<T>(rx: &mpsc::Receiver<T>) -> T {
    match rx.recv_timeout(WAIT) {
        Ok(value) => value,
        Err(RecvTimeoutError::Disconnected) => panic!("gate sender disconnected"),
        Err(RecvTimeoutError::Timeout) => panic!("gate timed out"),
    }
}

fn run_one(
    session: &DispatchSession,
    lane: u32,
    tid: i32,
    now: i64,
    mut execute: impl FnMut(RunTicket) -> Disposition,
) -> RunTicket {
    let mut fresh = None;
    let ran = session.run_ready(
        lane,
        1,
        || now,
        |run| {
            assert_eq!(run.tid(), tid);
            assert_eq!(run.lane(), lane);
            fresh = Some(run);
            execute(run)
        },
    );
    assert_eq!(ran, 1, "task {tid} did not run");
    fresh.expect("run ticket")
}

fn park_submit(
    session: &DispatchSession,
    lane: u32,
    tid: i32,
    payload: u64,
) -> (RunTicket, ServiceTicket) {
    let mut ticket = None;
    let run = run_one(session, lane, tid, 0, |run| {
        ticket = Some(
            session
                .submit_service(run, payload)
                .expect("submit service"),
        );
        Disposition::Park
    });
    (run, ticket.expect("service ticket"))
}

fn park_wait(
    session: &DispatchSession,
    lane: u32,
    tid: i32,
    payload: u64,
) -> (RunTicket, ServiceTicket) {
    let mut ticket = None;
    let run = run_one(session, lane, tid, 0, |run| {
        let wait = session
            .submit_service_or_wait(run, payload)
            .expect("enroll credit wait");
        assert_eq!(session.submit_service(run, 0), Err(-16));
        assert_eq!(session.submit_service_or_wait(run, 0), Err(-16));
        ticket = Some(wait);
        Disposition::Requeue
    });
    (run, ticket.expect("wait ticket"))
}

fn submit_attempt(
    session: &DispatchSession,
    lane: u32,
    tid: i32,
    payload: u64,
) -> (Result<ServiceTicket, i32>, RunTicket) {
    let mut result = None;
    let run = run_one(session, lane, tid, 0, |run| {
        result = Some(session.submit_service(run, payload));
        Disposition::Park
    });
    (result.expect("submit attempt"), run)
}

fn take_result_once(
    session: &DispatchSession,
    lane: u32,
    tid: i32,
    now: i64,
    expected: (ServiceTicket, i64),
) -> RunTicket {
    run_one(session, lane, tid, now, |run| {
        assert_eq!(session.take_service_result(run), Some(expected));
        assert_eq!(session.take_service_result(run), None);
        Disposition::Exit
    })
}

fn requests(
    session: &DispatchSession,
    group: &DispatchGroup,
    first_tid: i32,
    payload_base: u64,
    allowed: u64,
    active: usize,
) -> Vec<Request> {
    let mut requests = Vec::with_capacity(16);
    for i in 0..16 {
        let tid = first_tid + i;
        let payload = payload_base + i as u64;
        let task = admit(group, tid, i as i64, allowed);
        let (_, ticket) = park_submit(session, 0, tid, payload);
        requests.push(Request {
            task,
            ticket,
            payload,
        });
    }
    for request in &requests[..active] {
        assert_eq!(
            session.start_service(),
            Some((request.ticket, request.payload))
        );
    }
    requests
}

#[test]
fn real_credit_wait_parks_requeue_and_scoped_thread_runs_other_task_before_reply() {
    let session = DispatchSession::default();
    let group = session.create_group(1000).expect("group");
    let active = requests(&session, &group, 1001, 0x1000, 0b11, 16);
    assert_eq!(session.start_service(), None);

    let wait_task = admit(&group, 1017, 16, 0b11);
    let wait_payload = 0x1777;
    let (started_tx, started_rx) = mpsc::sync_channel(1);
    let (go_tx, go_rx) = mpsc::sync_channel::<()>(1);
    let owner = thread::current().id();
    let (wait_run, wait_ticket) = thread::scope(|scope| {
        let go_tx = go_tx;
        let worker_session = &session;
        let worker = scope.spawn(move || {
            let worker_id = thread::current().id();
            let mut ticket = None;
            let run = run_one(worker_session, 0, 1017, 0, |run| {
                assert_eq!(thread::current().id(), worker_id);
                assert_ne!(worker_id, owner);
                assert_eq!((run.tid(), run.lane()), (1017, 0));
                let wait = worker_session
                    .submit_service_or_wait(run, wait_payload)
                    .expect("wait ticket");
                assert_eq!(worker_session.submit_service(run, 0), Err(-16));
                assert_eq!(worker_session.submit_service_or_wait(run, 0), Err(-16));
                ticket = Some(wait);
                Disposition::Requeue
            });
            let ticket = ticket.expect("wait ticket");
            send(&started_tx, (run, ticket, worker_id));
            match go_rx.recv_timeout(WAIT) {
                Ok(()) => {
                    let independent = run_one(worker_session, 0, 1018, 1, |run| {
                        assert_eq!(thread::current().id(), worker_id);
                        assert_ne!(worker_id, owner);
                        assert_eq!((run.tid(), run.lane()), (1018, 0));
                        Disposition::Park
                    });
                    assert_eq!((independent.tid(), independent.lane()), (1018, 0));
                }
                Err(RecvTimeoutError::Disconnected) => {}
                Err(RecvTimeoutError::Timeout) => panic!("worker gate timed out"),
            }
            (run, ticket, worker_id)
        });
        let (wait_run, wait_ticket, worker_id) = recv(&started_rx);
        assert_ne!(worker_id, owner);
        assert!(!active.iter().any(|request| request.ticket == wait_ticket));
        assert!(!wait_task.wake(2), "regular wake bypassed credit wait");
        assert_eq!(
            session.run_ready(0, 1, || 2, |_| panic!("waiting task ran")),
            0
        );
        assert_eq!(
            session.start_service(),
            None,
            "waiting request visible to host"
        );
        assert!(
            !session.complete_service(wait_ticket, 0xBAD, 2),
            "waiting request completed"
        );
        let _other = admit(&group, 1018, 17, 0b11);
        send(&go_tx, ());
        let returned = worker.join().expect("worker panicked");
        assert_eq!(returned, (wait_run, wait_ticket, worker_id));
        (wait_run, wait_ticket)
    });

    let idle = session.arm_idle(1, 3).expect("lane 1 idle");
    assert!(active[0].task.close(), "close active task");
    assert_eq!(
        session.start_service(),
        None,
        "closing active task freed credit"
    );
    assert!(session.complete_service(active[0].ticket, 0xDEAD, 4));
    assert!(!session.complete_service(active[0].ticket, 0xDEAD, 4));
    assert_eq!(idle.recheck(), Ok(None), "promotion notified idle");
    assert!(
        !wait_task.wake(5),
        "promoted waiter bypassed pending service"
    );
    assert_eq!(session.start_service(), Some((wait_ticket, wait_payload)));
    assert_eq!(session.start_service(), None);
    assert!(session.complete_service(wait_ticket, 0x2222, 6));
    assert!(!session.complete_service(wait_ticket, 0x2222, 6));
    assert_eq!(idle.recheck(), Ok(Some(WaitOutcome::Notified)));
    drop(idle);
    let fresh = take_result_once(&session, 0, 1017, 7, (wait_ticket, 0x2222));
    assert_eq!((wait_run.tid(), wait_run.lane()), (1017, 0));
    assert_eq!(fresh.lane(), 0);
    assert_ne!(fresh.generation(), wait_run.generation());
    assert_eq!(fresh.epoch(), wait_run.epoch());
}

#[test]
fn waiters_stay_behind_queued_work_and_newcomers_cannot_bypass_credits() {
    let session = DispatchSession::default();
    let group = session.create_group(2000).expect("group");
    let q = requests(&session, &group, 2001, 0x2000, 0b1, 10);
    let w1_task = admit(&group, 2101, 100, 0b1);
    let (_, w1_ticket) = park_wait(&session, 0, 2101, 0x2101);
    let _w2_task = admit(&group, 2102, 101, 0b1);
    let w2_payload = 0x2102;
    let (_, w2_ticket) = park_wait(&session, 0, 2102, w2_payload);
    let w3_task = admit(&group, 2103, 102, 0b1);
    let (_, w3_ticket) = park_wait(&session, 0, 2103, 0x2103);
    for request in &q[10..13] {
        assert_eq!(
            session.start_service(),
            Some((request.ticket, request.payload))
        );
    }

    assert!(w1_task.close(), "cancel head waiter");
    assert!(!session.complete_service(w1_ticket, 0xBAD, 1));
    let reused_task = admit(&group, 2101, 103, 0b1);
    let reused_payload = 0x2111;
    let (_, reused_ticket) = park_wait(&session, 0, 2101, reused_payload);
    assert_ne!(reused_ticket, w1_ticket);
    assert!(!session.complete_service(w1_ticket, 0xBAD, 2));

    assert!(w3_task.close(), "cancel middle waiter");
    assert!(!session.complete_service(w3_ticket, 0xBAD, 2));
    assert!(q[13].task.close(), "cancel queued request");
    assert!(!session.complete_service(q[13].ticket, 0xBAD, 2));
    assert_eq!(session.start_service(), Some((q[14].ticket, q[14].payload)));
    assert_eq!(session.start_service(), Some((q[15].ticket, q[15].payload)));
    assert_eq!(session.start_service(), Some((w2_ticket, w2_payload)));
    assert_eq!(
        session.start_service(),
        None,
        "reused waiter promoted early"
    );

    let n_task = admit(&group, 2200, 0, 0b10);
    let n_payload = 0x2200;
    let (rejected, _) = submit_attempt(&session, 1, 2200, n_payload);
    assert_eq!(rejected, Err(-11));
    assert!(n_task.wake(3));
    let (rejected, _) = submit_attempt(&session, 1, 2200, n_payload);
    assert_eq!(rejected, Err(-11), "retry at capacity");

    let w2_result = 0x2222;
    assert!(session.complete_service(w2_ticket, w2_result, 4));
    assert!(!session.complete_service(w2_ticket, w2_result, 4));
    let w2_fresh = take_result_once(&session, 0, 2102, 5, (w2_ticket, w2_result));
    assert_eq!((w2_fresh.tid(), w2_fresh.lane()), (2102, 0));
    assert!(n_task.wake(5));
    let (rejected, _) = submit_attempt(&session, 1, 2200, n_payload);
    assert_eq!(rejected, Err(-11), "newcomer bypassed promoted waiter");
    assert_eq!(
        session.start_service(),
        Some((reused_ticket, reused_payload))
    );
    assert_eq!(session.start_service(), None);

    assert!(reused_task.close(), "close active reused waiter");
    assert_eq!(session.start_service(), None);
    assert!(n_task.wake(6));
    let (rejected, _) = submit_attempt(&session, 1, 2200, n_payload);
    assert_eq!(rejected, Err(-11), "closing active task freed credit");
    assert!(session.complete_service(reused_ticket, 0xDEAD, 6));
    assert!(!session.complete_service(reused_ticket, 0xDEAD, 6));
    assert!(!session.complete_service(w1_ticket, 0xBAD, 6));

    assert!(n_task.wake(7));
    let (accepted, _) = submit_attempt(&session, 1, 2200, n_payload);
    let n_ticket = accepted.expect("newcomer retry");
    assert_ne!(n_ticket, reused_ticket);
    assert_eq!(session.start_service(), Some((n_ticket, n_payload)));
    let n_result = 0x2255;
    assert!(session.complete_service(n_ticket, n_result, 8));
    let n_fresh = take_result_once(&session, 1, 2200, 9, (n_ticket, n_result));
    assert_eq!((n_fresh.tid(), n_fresh.lane()), (2200, 1));
    assert_eq!(session.start_service(), None);
}

#[test]
fn promoted_reply_obeys_mm_pause_and_early_reply_retires_before_wake() {
    let session = DispatchSession::default();
    let active_group = session.create_group(3000).expect("active group");
    let wait_group = session.create_group(3100).expect("wait group");
    let active = requests(&session, &active_group, 3001, 0x3000, 0b1, 16);
    let _waiter = admit(&wait_group, 3101, 0, 0b11);
    let wait_payload = 0x3101;
    let (wait_run, wait_ticket) = park_wait(&session, 0, 3101, wait_payload);
    assert!(active[0].task.close());
    assert_eq!(session.start_service(), None);
    assert!(session.complete_service(active[0].ticket, 0xDEAD, 1));
    let pause = wait_group.pause_memory().expect("pause wait MM");
    let idle = session.arm_idle(1, 2).expect("lane 1 idle");
    assert_eq!(session.start_service(), Some((wait_ticket, wait_payload)));
    assert!(session.complete_service(wait_ticket, 0x5151, 3));
    assert!(!session.complete_service(wait_ticket, 0x5151, 3));
    assert_eq!(idle.recheck(), Ok(None), "paused reply notified idle");
    assert_eq!(
        session.run_ready(0, 1, || 4, |_| panic!("paused task ran")),
        0
    );
    drop(pause);
    assert_eq!(idle.recheck(), Ok(Some(WaitOutcome::Notified)));
    drop(idle);
    let fresh = take_result_once(&session, 0, 3101, 5, (wait_ticket, 0x5151));
    assert_eq!((wait_run.tid(), wait_run.lane()), (3101, 0));
    assert_eq!(fresh.lane(), 0);
    assert_ne!(fresh.generation(), wait_run.generation());
    assert_eq!(fresh.epoch(), wait_run.epoch());

    let filler_task = admit(&active_group, 3017, 17, 0b1);
    let filler_payload = 0x3017;
    let (_, filler_ticket) = park_submit(&session, 0, 3017, filler_payload);
    assert_eq!(
        session.start_service(),
        Some((filler_ticket, filler_payload))
    );
    let _early_task = admit(&wait_group, 3102, 1, 0b11);
    let (started_tx, started_rx) = mpsc::sync_channel(1);
    let (release_tx, release_rx) = mpsc::sync_channel::<()>(1);
    let early_payload = 0xE2;
    let early_result = 0xE3;
    let (early_run, early_ticket) = thread::scope(|scope| {
        let release_tx = release_tx;
        let worker_session = &session;
        let worker = scope.spawn(move || {
            let mut ticket = None;
            let run = run_one(worker_session, 0, 3102, 6, |run| {
                let wait = worker_session
                    .submit_service_or_wait(run, early_payload)
                    .expect("early wait");
                send(&started_tx, (run, wait));
                ticket = Some(wait);
                match release_rx.recv_timeout(WAIT) {
                    Ok(()) => Disposition::Park,
                    Err(RecvTimeoutError::Disconnected) => Disposition::Exit,
                    Err(RecvTimeoutError::Timeout) => panic!("held callback timed out"),
                }
            });
            (run, ticket.expect("early wait ticket"))
        });
        let (early_run, early_ticket) = recv(&started_rx);
        assert!(filler_task.close(), "close filler task");
        assert_eq!(session.start_service(), None);
        assert!(session.complete_service(filler_ticket, 0xDEAD, 7));
        let idle = session.arm_idle(1, 8).expect("lane 1 idle");
        assert_eq!(session.start_service(), Some((early_ticket, early_payload)));
        assert!(session.complete_service(early_ticket, early_result, 9));
        assert!(!session.complete_service(early_ticket, early_result, 9));
        assert_eq!(
            idle.recheck(),
            Ok(None),
            "early reply notified before retirement"
        );
        drop(idle);
        assert_eq!(
            session.run_ready(1, 1, || 10, |_| panic!("early reply dispatched")),
            0
        );
        let idle = session.arm_idle(1, 10).expect("lane 1 rearmed");
        send(&release_tx, ());
        let returned = worker.join().expect("held worker panicked");
        assert_eq!(returned, (early_run, early_ticket));
        assert_eq!(idle.recheck(), Ok(Some(WaitOutcome::Notified)));
        drop(idle);
        (early_run, early_ticket)
    });
    let fresh = take_result_once(&session, 1, 3102, 11, (early_ticket, early_result));
    assert_eq!((early_run.tid(), early_run.lane()), (3102, 0));
    assert_eq!(fresh.lane(), 1);
    assert_ne!(fresh.lane(), early_run.lane());
    assert_eq!(fresh.epoch(), early_run.epoch());
    assert_ne!(fresh.generation(), early_run.generation());
}
