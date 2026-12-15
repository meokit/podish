//! B36b15-17 public acceptance for controlled Binder call waits.

use crate::binder::{
    BinderCommand, BinderDevice, BinderTransaction, CallEvent, CallId, ConnectionHandle,
    ThreadHandle, ThreadIdentity,
};
use crate::resident::{
    DispatchBinder, DispatchGroup, DispatchSession, Disposition, ReadySpec, RunTicket,
};
use std::sync::atomic::{AtomicI64, Ordering};
use std::sync::mpsc::{self, Receiver};
use std::sync::Arc;
use std::thread;
use std::time::Duration;

const WAIT: Duration = Duration::from_secs(5);
const PLAIN: BinderTransaction = BinderTransaction {
    handle: 0,
    code: 0,
    flags: 0,
    data_size: 0,
    offsets_size: 0,
    data_address: 0,
    offsets_address: 0,
    buffers_size: None,
};

fn spec(allowed: u64, rank: i32, order: i64) -> ReadySpec {
    ReadySpec {
        allowed,
        rank,
        since: 0,
        order,
    }
}

fn tid_ident(tid: i32, group: &DispatchGroup, run: RunTicket) -> ThreadIdentity {
    ThreadIdentity::new(tid, run.epoch(), group.binder_identity()).unwrap()
}

fn bind(
    device: &BinderDevice,
    group: &DispatchGroup,
    connection: ConnectionHandle,
    run: RunTicket,
) -> ThreadHandle {
    device
        .bind_thread(connection, tid_ident(run.tid(), group, run))
        .unwrap()
}

fn send(device: &BinderDevice, thread: ThreadHandle, handle: u32, code: u32) {
    let body = BinderTransaction {
        handle,
        code,
        ..PLAIN
    };
    device
        .apply_command(thread, BinderCommand::Transaction(body))
        .unwrap();
}

fn reply(device: &BinderDevice, thread: ThreadHandle, code: u32) {
    let body = BinderTransaction { code, ..PLAIN };
    device
        .apply_command(thread, BinderCommand::Reply(body))
        .unwrap();
}

fn take(device: &BinderDevice, thread: ThreadHandle) -> Option<CallEvent> {
    device.take_call_event(thread).unwrap()
}

fn txn(device: &BinderDevice, thread: ThreadHandle) -> (CallId, ThreadHandle, u32) {
    match take(device, thread) {
        Some(CallEvent::Transaction { call, sender, code }) => (call, sender, code),
        other => panic!("expected transaction: {other:?}"),
    }
}

fn got(device: &BinderDevice, thread: ThreadHandle, event: CallEvent) {
    assert_eq!(take(device, thread), Some(event));
}

fn got_reply(device: &BinderDevice, thread: ThreadHandle, call: CallId, code: u32) {
    assert_eq!(take(device, thread), Some(CallEvent::Reply { call, code }));
}

fn hint(binder: &DispatchBinder, run: RunTicket, thread: ThreadHandle) {
    assert_eq!(binder.take_call_wake(run), Some(thread));
    assert_eq!(binder.take_call_wake(run), None);
}

fn check_resume(original: RunTicket, current: RunTicket, prior: &[RunTicket]) {
    assert_eq!(
        (
            current.tid(),
            current.epoch(),
            current.engine(),
            current.lane()
        ),
        (
            original.tid(),
            original.epoch(),
            original.engine(),
            original.lane()
        )
    );
    for &ticket in prior {
        assert_ne!(current.generation(), ticket.generation());
    }
}

fn once(
    session: &DispatchSession,
    lane: u32,
    mut execute: impl FnMut(RunTicket) -> Disposition,
) -> RunTicket {
    let caller = thread::current().id();
    let mut seen = None;
    let ran = session.run_ready(
        lane,
        1,
        || 0,
        |run| {
            assert_eq!((thread::current().id(), run.lane()), (caller, lane));
            assert!(seen.is_none());
            seen = Some(run);
            execute(run)
        },
    );
    assert_eq!(ran, 1);
    seen.unwrap()
}

fn none(session: &DispatchSession, lane: u32) -> u32 {
    session.run_ready(lane, 1, || 0, |_| panic!("unexpected runnable task"))
}

fn gate(receiver: &Receiver<()>) {
    receiver.recv_timeout(WAIT).expect("worker gate");
}

#[test]
fn nested_calls_park_only_caller_and_resume_exact_hints() {
    let session = DispatchSession::default();
    let clock = Arc::new(AtomicI64::new(0));
    let binder: DispatchBinder = session.create_binder(0x3f, Arc::clone(&clock)).unwrap();
    let wrong_binder = session.create_binder(0x3f, Arc::clone(&clock)).unwrap();
    let device: &BinderDevice = binder.device();
    assert_ne!(wrong_binder.device().id(), device.id());
    let ga = session.create_group(100).unwrap();
    let gb = session.create_group(200).unwrap();
    let gd = session.create_group(300).unwrap();
    let (ida, idb) = (ga.binder_identity(), gb.binder_identity());
    let ac = device.open_connection(ida).unwrap();
    let bc = device.open_connection(idb).unwrap();
    device.register_context_manager(bc, idb, 42).unwrap();
    let node = device.export_node(ac, 0xA000, 0xA055, 0).unwrap();
    let callback = device.acquire_handle(bc, node, true).unwrap();
    let task_a = ga.admit(1, 11, spec(0b1, 10, 1)).unwrap();
    let task_b = gb.admit(2, 12, spec(0b1, 10, 0)).unwrap();
    let (step_tx, step_rx) = mpsc::sync_channel::<()>(1);
    let (go_tx, go_rx) = mpsc::sync_channel::<()>(1);
    let owner = thread::current().id();
    let (session, binder, wrong_binder, ga, gb, gd, clock) =
        (&session, &binder, &wrong_binder, &ga, &gb, &gd, &clock);
    thread::scope(|scope| {
        let go_tx = go_tx;
        let worker = scope.spawn(move || {
            assert_ne!(thread::current().id(), owner);
            let (mut at, mut bt) = (None, None);
            let b_first = once(session, 0, |run| {
                assert_eq!(run.tid(), 2);
                let thread = bind(device, gb, bc, run);
                bt = Some(thread);
                device.enter_looper(thread).unwrap();
                assert_eq!(binder.wait_call(run, thread), Ok(false));
                Disposition::Requeue
            });
            let a_first = once(session, 0, |run| {
                assert_eq!(run.tid(), 1);
                let thread = bind(device, ga, ac, run);
                at = Some(thread);
                send(device, thread, 0, 0x101);
                got(device, thread, CallEvent::TransactionComplete);
                assert_eq!(binder.wait_call(run, thread), Ok(false));
                Disposition::Requeue
            });
            step_tx.try_send(()).unwrap();
            gate(&go_rx);
            once(session, 0, |run| {
                assert_eq!(run.tid(), 3);
                Disposition::Exit
            });
            let mut outer = None;
            let b_second = once(session, 0, |run| {
                let thread = bt.unwrap();
                assert_eq!(binder.take_call_wake(b_first), None);
                assert_eq!(wrong_binder.take_call_wake(run), None);
                hint(binder, run, thread);
                let (call, sender, code) = txn(device, thread);
                assert_eq!(
                    (call.device(), sender, code),
                    (device.id(), at.unwrap(), 0x101)
                );
                outer = Some(call);
                send(device, thread, callback, 0x202);
                got(device, thread, CallEvent::TransactionComplete);
                assert_eq!(binder.wait_call(run, thread), Ok(false));
                Disposition::Requeue
            });
            check_resume(b_first, b_second, &[b_first]);
            let mut inner = None;
            let a_second = once(session, 0, |run| {
                let thread = at.unwrap();
                assert_eq!(binder.take_call_wake(a_first), None);
                hint(binder, run, thread);
                let (call, sender, code) = txn(device, thread);
                assert_eq!((sender, code), (bt.unwrap(), 0x202));
                assert_ne!(call, outer.unwrap());
                inner = Some(call);
                reply(device, thread, 0x303);
                got(device, thread, CallEvent::TransactionComplete);
                assert_eq!(binder.wait_call(run, thread), Ok(false));
                Disposition::Requeue
            });
            check_resume(a_first, a_second, &[a_first]);
            let b_third = once(session, 0, |run| {
                let thread = bt.unwrap();
                assert_eq!(binder.take_call_wake(b_second), None);
                hint(binder, run, thread);
                got_reply(device, thread, inner.unwrap(), 0x303);
                reply(device, thread, 0x404);
                got(device, thread, CallEvent::TransactionComplete);
                Disposition::Exit
            });
            check_resume(b_first, b_third, &[b_first, b_second]);
            let a_third = once(session, 0, |run| {
                let thread = at.unwrap();
                assert_eq!(binder.take_call_wake(a_second), None);
                hint(binder, run, thread);
                got_reply(device, thread, outer.unwrap(), 0x404);
                Disposition::Exit
            });
            check_resume(a_first, a_third, &[a_first, a_second]);
            assert_eq!(none(session, 0), 0);
            assert!(session.start_service().is_none());
            assert!(session.start_page_read().is_none());
            (outer.unwrap(), inner.unwrap(), at.unwrap(), bt.unwrap())
        });
        gate(&step_rx);
        assert!(!task_a.wake(0));
        assert!(!task_b.wake(0));
        clock.store(40, Ordering::SeqCst);
        let task_d = gd.admit(3, 13, spec(0b1, 20, 0)).unwrap();
        go_tx.try_send(()).unwrap();
        let (outer, inner, at, bt) = worker.join().unwrap();
        assert_eq!(outer.device(), device.id());
        assert_eq!(inner.device(), device.id());
        assert!(inner.generation() > outer.generation());
        assert!(!task_a.close());
        assert!(!task_b.close());
        assert!(!task_d.close());
        for thread in [at, bt] {
            let info = device.thread_info(thread).unwrap();
            assert_eq!((info.frame_depth, info.waiting_for_reply), (0, false));
            assert!(!device.call_readable(thread).unwrap());
            assert_eq!(take(device, thread), None);
        }
        assert!(ga.close());
        assert!(gb.close());
        assert!(gd.close());
    });
    device.close_connection(ac).unwrap();
    device.close_connection(bc).unwrap();
}
