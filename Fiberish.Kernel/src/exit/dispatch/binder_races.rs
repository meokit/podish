//! B36b15-17 public acceptance for Binder call waits on controlled tasks.

use crate::binder::{
    BinderCommand, BinderDevice, BinderError, BinderTransaction, CallEvent, ConnectionHandle,
    ProcessIdentity, ThreadHandle, ThreadIdentity,
};
use crate::resident::{
    DispatchBinder, DispatchGroup, DispatchSession, DispatchTask, Disposition, ReadySpec,
    RunTicket, WaitOutcome,
};
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::sync::atomic::{AtomicI64, AtomicUsize, Ordering};
use std::sync::mpsc::{self, Receiver, RecvTimeoutError};
use std::sync::Arc;
use std::task::{Wake, Waker};
use std::thread;
use std::time::Duration;

const WAIT: Duration = Duration::from_secs(5);
const PLAIN: BinderTransaction = BinderTransaction {
    handle: 77,
    code: 1,
    flags: 0,
    data_size: 0,
    offsets_size: 0,
    data_address: 0,
    offsets_address: 0,
    buffers_size: None,
};

fn spec(allowed: u64, rank: i32, since: i64, order: i64) -> ReadySpec {
    ReadySpec {
        allowed,
        rank,
        since,
        order,
    }
}

fn one(group: &DispatchGroup, tid: i32, engine: u64, allowed: u64) -> DispatchTask {
    group.admit(tid, engine, spec(allowed, 10, 0, 0)).unwrap()
}

fn make_binder(session: &DispatchSession, minor: u32) -> (DispatchBinder, Arc<AtomicI64>) {
    let clock = Arc::new(AtomicI64::new(0));
    let binder = session.create_binder(minor, Arc::clone(&clock)).unwrap();
    (binder, clock)
}

fn bind(
    device: &BinderDevice,
    owner: ProcessIdentity,
    tid: i32,
    epoch: u64,
) -> (ConnectionHandle, ThreadHandle) {
    let connection = device.open_connection(owner).unwrap();
    let identity = ThreadIdentity::new(tid, epoch, owner).unwrap();
    (
        connection,
        device.bind_thread(connection, identity).unwrap(),
    )
}

fn publish(device: &BinderDevice, thread: ThreadHandle) {
    let command = BinderCommand::Transaction(PLAIN);
    device.apply_command(thread, command).unwrap();
}

fn take_failed(device: &BinderDevice, thread: ThreadHandle) {
    assert_eq!(
        device.take_call_event(thread).unwrap(),
        Some(CallEvent::FailedReply)
    );
}

fn recv<T>(rx: &Receiver<T>) -> T {
    rx.recv_timeout(WAIT).expect("bounded event")
}

fn run1(
    session: &DispatchSession,
    lane: u32,
    now: i64,
    execute: impl FnMut(RunTicket) -> Disposition,
) -> u32 {
    session.run_ready(lane, 1, || now, execute)
}

fn expect_one(
    session: &DispatchSession,
    lane: u32,
    now: i64,
    execute: impl FnMut(RunTicket) -> Disposition,
) {
    assert_eq!(run1(session, lane, now, execute), 1);
}

fn expect_none(session: &DispatchSession, lane: u32, now: i64) {
    assert_eq!(
        run1(session, lane, now, |_| panic!("unexpected ready task")),
        0
    );
}

fn wait_release(rx: &Receiver<()>) -> Disposition {
    match rx.recv_timeout(WAIT) {
        Ok(()) => Disposition::Park,
        Err(RecvTimeoutError::Disconnected) => Disposition::Exit,
        Err(RecvTimeoutError::Timeout) => panic!("callback release timed out"),
    }
}

fn hint_once(binder: &DispatchBinder, run: RunTicket, thread: ThreadHandle) {
    assert_eq!(binder.take_call_wake(run), Some(thread));
    assert_eq!(binder.take_call_wake(run), None);
}

fn no_scalar_page(session: &DispatchSession, run: RunTicket, out: &mut [u8]) {
    assert_eq!(session.take_service_result(run), None);
    assert_eq!(session.take_page_read(run, out), None);
}

struct CountWake(Arc<AtomicUsize>);

impl Wake for CountWake {
    fn wake(self: Arc<Self>) {
        self.0.fetch_add(1, Ordering::SeqCst);
    }
    fn wake_by_ref(self: &Arc<Self>) {
        self.0.fetch_add(1, Ordering::SeqCst);
    }
}

fn waker() -> (Arc<AtomicUsize>, Waker) {
    let count = Arc::new(AtomicUsize::new(0));
    let wake = Waker::from(Arc::new(CountWake(Arc::clone(&count))));
    (count, wake)
}

fn assert_rearmed(device: &Arc<BinderDevice>, thread: ThreadHandle) {
    let (count, wake) = waker();
    let guard = device
        .arm_call_wait(thread, wake)
        .unwrap()
        .expect("registration was not canceled");
    assert_eq!(count.load(Ordering::SeqCst), 0);
    drop(guard);
}

#[test]
fn early_publish_waits_for_retirement_then_migrates_once() {
    let session = DispatchSession::default();
    let group = session.create_group(100).unwrap();
    let owner = group.binder_identity();
    let (binder, _) = make_binder(&session, 0x3f);
    let device = binder.device();
    let _task = one(&group, 101, 1, 0b11);
    let (old, thread) = thread::scope(|scope| {
        let (run_tx, run_rx) = mpsc::sync_channel::<(RunTicket, ThreadHandle)>(1);
        let (release_tx, release_rx) = mpsc::sync_channel::<()>(1);
        let (s, d, b) = (&session, device, &binder);
        let worker = scope.spawn(move || {
            run1(s, 0, 0, |run| {
                let (_, thread) = bind(d, owner, run.tid(), run.epoch());
                assert_eq!(b.wait_call(run, thread), Ok(false));
                run_tx.try_send((run, thread)).unwrap();
                wait_release(&release_rx)
            })
        });
        let (run, thread) = recv(&run_rx);
        let idle = session.arm_idle(1, 0).expect("lane 1 idle");
        scope.spawn(move || publish(d, thread)).join().unwrap();
        assert_eq!(idle.recheck(), Ok(None));
        drop(idle);
        expect_none(&session, 1, 0);
        let idle = session.arm_idle(1, 0).expect("lane 1 idle");
        assert_eq!(idle.recheck(), Ok(None));
        release_tx.try_send(()).unwrap();
        assert_eq!(worker.join().unwrap(), 1);
        assert_eq!(idle.recheck(), Ok(Some(WaitOutcome::Notified)));
        (run, thread)
    });
    expect_one(&session, 1, 10, |run| {
        assert_eq!(
            (run.tid(), run.epoch(), run.lane()),
            (old.tid(), old.epoch(), 1)
        );
        assert_ne!(run.generation(), old.generation());
        assert_eq!(binder.wait_call(old, thread), Err(-22));
        assert_eq!(binder.take_call_wake(old), None);
        assert_eq!(binder.wait_call(run, thread), Err(-16));
        hint_once(&binder, run, thread);
        assert!(device.call_readable(thread).unwrap());
        take_failed(device, thread);
        Disposition::Exit
    });
    expect_none(&session, 0, 11);
    assert!(group.close());
}

#[test]
fn parked_publish_respects_pause_affinity_notification_clock_and_closed_member() {
    for close_connection in [false, true] {
        let session = DispatchSession::default();
        let group = session.create_group(200).unwrap();
        let owner = group.binder_identity();
        let (binder, clock) = make_binder(&session, 0x3f);
        let device = binder.device();
        let _task = one(&group, 201, 1, 0b101);
        let mut slot = None;
        expect_one(&session, 0, 0, |run| {
            let (conn, thread) = bind(device, owner, run.tid(), run.epoch());
            assert_eq!(binder.wait_call(run, thread), Ok(false));
            slot = Some((run, conn, thread));
            Disposition::Park
        });
        let (old, conn, thread) = slot.unwrap();
        clock.store(200, Ordering::SeqCst);
        let idle_affinity = session.arm_idle(2, 0).expect("lane 2 idle");
        let idle_other = session.arm_idle(1, 0).expect("lane 1 idle");
        let pause = group.pause_memory().expect("pause group");
        assert!(pause.is_drained());
        if close_connection {
            device.close_connection(conn).unwrap();
        } else {
            device.retire_thread(thread).unwrap();
        }
        assert_eq!(idle_affinity.recheck(), Ok(None));
        assert_eq!(idle_other.recheck(), Ok(None));
        drop(idle_affinity);
        expect_none(&session, 2, 250);
        let idle_affinity = session.arm_idle(2, 0).expect("lane 2 idle while paused");
        assert_eq!(idle_affinity.recheck(), Ok(None));
        drop(pause);
        assert_eq!(idle_affinity.recheck(), Ok(Some(WaitOutcome::Notified)));
        assert_eq!(idle_other.recheck(), Ok(None));
        drop((idle_affinity, idle_other));
        let other = session.create_group(201).unwrap();
        let _b = other.admit(202, 2, spec(0b100, 50, 250, 0)).unwrap();
        expect_one(&session, 2, 250, |run| {
            assert_eq!(run.tid(), 202);
            Disposition::Exit
        });
        expect_one(&session, 2, 251, |run| {
            assert_eq!((run.tid(), run.epoch(), run.lane()), (201, old.epoch(), 2));
            assert_ne!(run.generation(), old.generation());
            hint_once(&binder, run, thread);
            let expected = if close_connection {
                BinderError::PermissionDenied
            } else {
                BinderError::Invalid
            };
            assert_eq!(device.call_readable(thread).unwrap_err(), expected);
            Disposition::Exit
        });
        expect_none(&session, 2, 252);
        assert!(group.close());
        assert!(other.close());
    }
}

#[test]
fn validation_rejects_foreign_wrong_identity_stale_and_closed() {
    let a = DispatchSession::default();
    let b = DispatchSession::default();
    let ga = a.create_group(500).unwrap();
    let gb = b.create_group(500).unwrap();
    assert_eq!(ga.binder_identity(), gb.binder_identity());
    let (ba, _) = make_binder(&a, 0x3f);
    let (bb, _) = make_binder(&b, 0x40);
    let (da, db) = (ba.device(), bb.device());
    let owner = ga.binder_identity();
    let task_a = one(&ga, 501, 1, 0b11);
    let _task_b = one(&gb, 501, 1, 0b11);
    thread::scope(|scope| {
        let (ra_tx, ra_rx) = mpsc::sync_channel::<RunTicket>(1);
        let (rb_tx, rb_rx) = mpsc::sync_channel::<RunTicket>(1);
        let (rel_a_tx, rel_a_rx) = mpsc::sync_channel::<()>(1);
        let (rel_b_tx, rel_b_rx) = mpsc::sync_channel::<()>(1);
        let (sa, sb) = (&a, &b);
        let wa = scope.spawn(move || {
            run1(sa, 0, 0, |run| {
                ra_tx.try_send(run).unwrap();
                wait_release(&rel_a_rx)
            })
        });
        let wb = scope.spawn(move || {
            run1(sb, 0, 0, |run| {
                rb_tx.try_send(run).unwrap();
                wait_release(&rel_b_rx)
            })
        });
        let run_a = recv(&ra_rx);
        let run_b = recv(&rb_rx);
        assert_eq!((run_a.tid(), run_a.epoch()), (run_b.tid(), run_b.epoch()));
        let (_, valid) = bind(da, owner, run_a.tid(), run_a.epoch());
        let (_, foreign) = bind(db, owner, run_b.tid(), run_b.epoch());
        assert_eq!(ba.wait_call(run_b, valid), Err(-22));
        assert_eq!(ba.wait_call(run_a, foreign), Err(-1));
        let reject = |thread| assert_eq!(ba.wait_call(run_a, thread), Err(-22));
        reject(bind(da, owner, run_a.tid() + 1, run_a.epoch()).1);
        reject(bind(da, owner, run_a.tid(), run_a.epoch() + 1).1);
        let other_tgid = ProcessIdentity::new(owner.tgid() + 1, owner.epoch()).unwrap();
        reject(bind(da, other_tgid, run_a.tid(), run_a.epoch()).1);
        let other_epoch = ProcessIdentity::new(owner.tgid(), owner.epoch() + 1).unwrap();
        reject(bind(da, other_epoch, run_a.tid(), run_a.epoch()).1);
        let (_, stale) = bind(da, owner, run_a.tid(), run_a.epoch());
        da.retire_thread(stale).unwrap();
        reject(stale);
        let (closed_conn, closed) = bind(da, owner, run_a.tid(), run_a.epoch());
        da.close_connection(closed_conn).unwrap();
        assert_eq!(ba.wait_call(run_a, closed), Err(-1));
        assert!(a.submit_service(run_a, 0x55).is_ok());
        assert!(task_a.close());
        reject(valid);
        rel_a_tx.try_send(()).unwrap();
        rel_b_tx.try_send(()).unwrap();
        assert_eq!(wa.join().unwrap(), 1);
        assert_eq!(wb.join().unwrap(), 1);
        assert!(a.start_service().is_none());
        reject(valid);
        assert_eq!(ba.take_call_wake(run_b), None);
        assert_eq!(bb.wait_call(run_b, foreign), Err(-22));
        assert!(ga.close());
        assert!(gb.close());
    });
}

#[test]
fn operation_slot_isolation_fast_readable_rollback_and_inline_wake() {
    let session = DispatchSession::default();
    let group = session.create_group(300).unwrap();
    let owner = group.binder_identity();
    let (binder, _) = make_binder(&session, 0x3f);
    let device = binder.device();
    let task = one(&group, 301, 1, 0b1);
    let mut seen = Vec::new();
    let mut out = [0u8; 4];
    expect_one(&session, 0, 0, |run| {
        let (_, thread) = bind(device, owner, run.tid(), run.epoch());
        let scalar = session.submit_service(run, 0x11).unwrap();
        assert_eq!(binder.wait_call(run, thread), Err(-16));
        assert_eq!(session.start_service(), Some((scalar, 0x11)));
        assert!(session.complete_service(scalar, 0x77, 1));
        assert_eq!(binder.wait_call(run, thread), Err(-16));
        assert_eq!(binder.take_call_wake(run), None);
        assert_eq!(session.take_page_read(run, &mut out), None);
        assert_eq!(session.take_service_result(run), Some((scalar, 0x77)));
        let page = session.submit_page_read(run, 9, 0).unwrap();
        assert_eq!(binder.wait_call(run, thread), Err(-16));
        assert_eq!(session.start_page_read(), Some((page, 9, 0)));
        assert!(session.complete_page_read(page, 4, &[1, 2, 3, 4], 2));
        assert_eq!(binder.wait_call(run, thread), Err(-16));
        assert_eq!(binder.take_call_wake(run), None);
        assert_eq!(session.take_service_result(run), None);
        assert_eq!(session.take_page_read(run, &mut out), Some((page, 4)));
        assert_eq!(out, [1, 2, 3, 4]);
        assert_eq!(binder.wait_call(run, thread), Ok(false));
        assert_eq!(binder.wait_call(run, thread), Err(-16));
        assert_eq!(session.submit_service(run, 1), Err(-16));
        assert_eq!(session.submit_page_read(run, 0, 0), Err(-16));
        assert_eq!(binder.take_call_wake(run), None);
        publish(device, thread);
        assert_eq!(binder.wait_call(run, thread), Err(-16));
        no_scalar_page(&session, run, &mut out);
        hint_once(&binder, run, thread);
        take_failed(device, thread);
        seen.push(thread);
        Disposition::Park
    });
    let thread = seen[0];
    expect_none(&session, 0, 5);
    assert!(task.wake(5));
    expect_one(&session, 0, 6, |run| {
        let (_, t) = bind(device, owner, run.tid(), run.epoch());
        publish(device, t);
        assert_eq!(binder.wait_call(run, t), Ok(true));
        assert_eq!(binder.take_call_wake(run), None);
        take_failed(device, t);
        let (count, wake) = waker();
        let guard = device
            .arm_call_wait(t, wake)
            .unwrap()
            .expect("wait left installed");
        assert_eq!(binder.take_call_wake(run), None);
        let scalar = session
            .submit_service(run, 0x33)
            .expect("fast result left a link");
        assert_eq!(session.start_service(), Some((scalar, 0x33)));
        assert!(session.complete_service(scalar, 0x44, 1));
        assert_eq!(session.take_service_result(run), Some((scalar, 0x44)));
        assert_eq!(binder.wait_call(run, t), Err(-16));
        assert_eq!(binder.take_call_wake(run), None);
        let probe = session
            .submit_service(run, 0x55)
            .expect("failed arm left a link");
        assert_eq!(session.start_service(), Some((probe, 0x55)));
        assert!(session.complete_service(probe, 0x56, 2));
        assert_eq!(session.take_service_result(run), Some((probe, 0x56)));
        publish(device, t);
        assert_eq!(count.load(Ordering::SeqCst), 1);
        drop(guard);
        assert_eq!(binder.wait_call(run, t), Ok(true));
        take_failed(device, t);
        assert_eq!(binder.wait_call(run, t), Ok(false));
        seen.push(t);
        Disposition::Exit
    });
    assert_ne!(seen[1], thread);
    assert!(group.close());
}

#[test]
fn cleanup_on_exit_unwind_close_and_teardown_rearms_external_member() {
    let session = DispatchSession::default();
    let group = session.create_group(400).unwrap();
    let owner = group.binder_identity();
    let (binder, _) = make_binder(&session, 0x3f);
    let device = binder.device();
    let _t1 = one(&group, 401, 1, 0b1);
    let mut thread = None;
    expect_one(&session, 0, 0, |run| {
        let (_, t) = bind(device, owner, run.tid(), run.epoch());
        assert_eq!(binder.wait_call(run, t), Ok(false));
        thread = Some(t);
        Disposition::Exit
    });
    assert_rearmed(device, thread.unwrap());
    let _t2 = one(&group, 402, 2, 0b1);
    let mut t2 = None;
    let unwound = catch_unwind(AssertUnwindSafe(|| {
        run1(&session, 0, 1, |run| {
            let (_, t) = bind(device, owner, run.tid(), run.epoch());
            assert_eq!(binder.wait_call(run, t), Ok(false));
            t2 = Some(t);
            panic!("unwind while waiting");
        })
    }));
    let payload = match unwound {
        Err(payload) => payload,
        Ok(ran) => panic!("unwind expected, ran {ran}"),
    };
    assert_eq!(
        payload.downcast_ref::<&'static str>().copied(),
        Some("unwind while waiting")
    );
    assert_rearmed(device, t2.unwrap());
    assert!(group.close());
    for close_group in [false, true] {
        let session = DispatchSession::default();
        let group = session.create_group(500).unwrap();
        let owner = group.binder_identity();
        let (binder, _) = make_binder(&session, 0x3f);
        let device = binder.device();
        let task = one(&group, 501, 1, 0b1);
        thread::scope(|scope| {
            let (run_tx, run_rx) = mpsc::sync_channel::<(RunTicket, ThreadHandle)>(1);
            let (rel_tx, rel_rx) = mpsc::sync_channel::<()>(1);
            let (s, d, b) = (&session, device, &binder);
            let worker = scope.spawn(move || {
                run1(s, 0, 0, |run| {
                    let (_, thread) = bind(d, owner, run.tid(), run.epoch());
                    assert_eq!(b.wait_call(run, thread), Ok(false));
                    run_tx.try_send((run, thread)).unwrap();
                    wait_release(&rel_rx)
                })
            });
            let (_, thread) = recv(&run_rx);
            assert!(if close_group {
                group.close()
            } else {
                task.close()
            });
            assert_rearmed(device, thread);
            rel_tx.try_send(()).unwrap();
            assert_eq!(worker.join().unwrap(), 1);
            expect_none(&session, 0, 4);
        });
        if !close_group {
            assert!(group.close());
        }
    }
    let session = DispatchSession::default();
    let group = session.create_group(600).unwrap();
    let owner = group.binder_identity();
    let (binder, _) = make_binder(&session, 0x3f);
    let device = binder.device();
    let task = one(&group, 601, 1, 0b1);
    let mut slot = None;
    expect_one(&session, 0, 0, |run| {
        let (_, thread) = bind(device, owner, run.tid(), run.epoch());
        assert_eq!(binder.wait_call(run, thread), Ok(false));
        slot = Some((run, thread));
        Disposition::Park
    });
    let (old, thread) = slot.unwrap();
    drop((task, group, session));
    assert_eq!(binder.wait_call(old, thread), Err(-22));
    assert_rearmed(device, thread);
}

#[test]
fn reused_tid_new_epoch_ignores_old_event_and_hint() {
    let session = DispatchSession::default();
    let group = session.create_group(700).unwrap();
    let owner = group.binder_identity();
    let (binder, _) = make_binder(&session, 0x3f);
    let device = binder.device();
    let _old_task = one(&group, 701, 1, 0b1);
    let mut old = None;
    expect_one(&session, 0, 0, |run| {
        let (_, thread) = bind(device, owner, run.tid(), run.epoch());
        assert_eq!(binder.wait_call(run, thread), Ok(false));
        publish(device, thread);
        assert_eq!(binder.wait_call(run, thread), Err(-16));
        old = Some((run, thread));
        Disposition::Exit
    });
    let (old_run, old_thread) = old.unwrap();
    assert_eq!(binder.take_call_wake(old_run), None);
    assert_eq!(binder.wait_call(old_run, old_thread), Err(-22));
    assert!(device.call_readable(old_thread).unwrap());
    let new_task = group.admit(701, 2, spec(0b1, 10, 0, 0)).unwrap();
    let mut fresh = None;
    expect_one(&session, 0, 1, |run| {
        let (_, thread) = bind(device, owner, run.tid(), run.epoch());
        assert_ne!(run.epoch(), old_run.epoch());
        assert_ne!(thread, old_thread);
        assert_eq!(binder.wait_call(run, thread), Ok(false));
        fresh = Some((run, thread));
        Disposition::Requeue
    });
    let (new_run, new_thread) = fresh.unwrap();
    expect_none(&session, 0, 2);
    let idle = session.arm_idle(0, 2).expect("lane 0 idle");
    assert_eq!(idle.recheck(), Ok(None));
    publish(device, old_thread);
    assert_eq!(idle.recheck(), Ok(None));
    assert!(!new_task.wake(2));
    drop(idle);
    expect_none(&session, 0, 2);
    let idle = session.arm_idle(0, 2).expect("lane 0 idle");
    assert_eq!(idle.recheck(), Ok(None));
    publish(device, new_thread);
    assert_eq!(idle.recheck(), Ok(Some(WaitOutcome::Notified)));
    drop(idle);
    expect_one(&session, 0, 3, |run| {
        assert_eq!(run.epoch(), new_run.epoch());
        assert_ne!(run.generation(), new_run.generation());
        hint_once(&binder, run, new_thread);
        take_failed(device, new_thread);
        Disposition::Exit
    });
    take_failed(device, old_thread);
    take_failed(device, old_thread);
    assert_eq!(device.take_call_event(old_thread).unwrap(), None);
    assert!(group.close());
}
