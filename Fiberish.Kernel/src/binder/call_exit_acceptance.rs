//! B36b9-11 acceptance for synchronous call stacks, exact reply routing,
//! exits and bounded queues over the public `crate::binder` API.

use crate::binder::{
    BinderCommand, BinderDevice, BinderError, BinderResult, BinderTransaction, CallEvent, CallId,
    ConnectionHandle, ProcessIdentity, ThreadHandle, ThreadIdentity,
};
use std::fmt::Debug;
use std::sync::mpsc::sync_channel;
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

#[derive(Clone, Copy)]
struct Peer {
    owner: ProcessIdentity,
    conn: ConnectionHandle,
    thread: ThreadHandle,
}

fn dev() -> BinderDevice {
    BinderDevice::new(0x3f).unwrap()
}

fn p(tgid: i32) -> ProcessIdentity {
    ProcessIdentity::new(tgid, 1).unwrap()
}

fn member(tid: i32, owner: ProcessIdentity) -> ThreadIdentity {
    ThreadIdentity::new(tid, 1, owner).unwrap()
}

fn peer(d: &BinderDevice, tgid: i32, tid: i32, looper: bool) -> Peer {
    let owner = p(tgid);
    let conn = d.open_connection(owner).unwrap();
    let thread = d.bind_thread(conn, member(tid, owner)).unwrap();
    if looper {
        d.enter_looper(thread).unwrap();
    }
    Peer {
        owner,
        conn,
        thread,
    }
}

fn manager(d: &BinderDevice, tgid: i32, tid: i32) -> Peer {
    let m = peer(d, tgid, tid, true);
    d.register_context_manager(m.conn, m.owner, 42).unwrap();
    m
}

fn send(d: &BinderDevice, s: ThreadHandle, handle: u32, code: u32) -> BinderResult<()> {
    d.apply_command(
        s,
        BinderCommand::Transaction(BinderTransaction {
            handle,
            code,
            ..PLAIN
        }),
    )
}

fn reply(d: &BinderDevice, r: ThreadHandle, code: u32) -> BinderResult<()> {
    d.apply_command(r, BinderCommand::Reply(BinderTransaction { code, ..PLAIN }))
}

fn fill_failed(d: &BinderDevice, s: ThreadHandle, count: u32) {
    for i in 0..count {
        send(d, s, 0, 100 + i).unwrap();
    }
}

fn take(d: &BinderDevice, t: ThreadHandle) -> Option<CallEvent> {
    d.take_call_event(t).unwrap()
}

fn readable(d: &BinderDevice, t: ThreadHandle) -> bool {
    d.call_readable(t).unwrap()
}

fn state(d: &BinderDevice, t: ThreadHandle) -> (usize, bool) {
    let info = d.thread_info(t).unwrap();
    (info.frame_depth, info.waiting_for_reply)
}

fn idle(d: &BinderDevice, t: ThreadHandle) {
    assert_eq!(state(d, t), (0, false));
}

fn quiet(d: &BinderDevice, t: ThreadHandle) {
    assert_eq!(take(d, t), None);
}

fn complete(d: &BinderDevice, t: ThreadHandle) {
    assert_eq!(take(d, t), Some(CallEvent::TransactionComplete));
}

fn failed(d: &BinderDevice, t: ThreadHandle) {
    assert_eq!(take(d, t), Some(CallEvent::FailedReply));
}

fn dead(d: &BinderDevice, t: ThreadHandle) {
    assert_eq!(take(d, t), Some(CallEvent::DeadReply));
}

fn got_reply(d: &BinderDevice, t: ThreadHandle, call: CallId, code: u32) {
    assert_eq!(take(d, t), Some(CallEvent::Reply { call, code }));
}

fn err<T: Debug>(r: BinderResult<T>, e: BinderError) {
    assert_eq!(r.unwrap_err(), e);
}

fn expect_txn(e: Option<CallEvent>) -> (CallId, ThreadHandle, u32) {
    match e {
        Some(CallEvent::Transaction { call, sender, code }) => (call, sender, code),
        other => panic!("expected transaction event, got {other:?}"),
    }
}

fn rebind(d: &BinderDevice, old: &Peer) -> ThreadHandle {
    let fresh = d
        .bind_thread(old.conn, member(old.thread.tid(), old.owner))
        .unwrap();
    assert_ne!(fresh, old.thread);
    fresh
}

#[test]
fn caller_exit_before_and_after_delivery_cleans_calls() {
    let d = dev();
    let m = manager(&d, 100, 1);
    let c = d.open_connection(p(200)).unwrap();
    let s1 = d.bind_thread(c, member(10, p(200))).unwrap();
    let s2 = d.bind_thread(c, member(11, p(200))).unwrap();
    send(&d, s1, 0, 5).unwrap();
    complete(&d, s1);
    assert!(readable(&d, m.thread));
    d.retire_thread(s1).unwrap();
    err(d.take_call_event(s1), BinderError::Invalid);
    assert!(!readable(&d, m.thread));
    quiet(&d, m.thread);

    send(&d, s2, 0, 6).unwrap();
    complete(&d, s2);
    let (first, sender, code) = expect_txn(take(&d, m.thread));
    assert_eq!((sender, code), (s2, 6));
    assert_eq!((first.device(), first.generation() != 0), (d.id(), true));
    assert_eq!(state(&d, m.thread), (1, false));
    reply(&d, m.thread, 60).unwrap();
    complete(&d, m.thread);
    got_reply(&d, s2, first, 60);
    idle(&d, s2);
    quiet(&d, s2);

    send(&d, s2, 0, 7).unwrap();
    complete(&d, s2);
    let (second, sender, code) = expect_txn(take(&d, m.thread));
    assert_eq!((sender, code), (s2, 7));
    assert_ne!(second, first);
    d.exit_thread(c, member(11, p(200))).unwrap();
    let fresh = d.bind_thread(c, member(11, p(200))).unwrap();
    assert_ne!(fresh, s2);
    reply(&d, m.thread, 70).unwrap();
    dead(&d, m.thread);
    idle(&d, m.thread);
    idle(&d, fresh);
    assert!(!readable(&d, fresh));
    quiet(&d, fresh);
    err(d.take_call_event(s2), BinderError::Invalid);
    err(d.call_readable(s2), BinderError::Invalid);
    err(reply(&d, s2, 1), BinderError::Invalid);
}

#[test]
fn receiver_retire_unwinds_delivered_call_and_rebind_is_stale() {
    let d = dev();
    let m = manager(&d, 100, 1);
    let s = peer(&d, 200, 2, false);
    send(&d, s.thread, 0, 8).unwrap();
    complete(&d, s.thread);
    let (call, sender, code) = expect_txn(take(&d, m.thread));
    assert_eq!((sender, code), (s.thread, 8));
    assert_eq!(state(&d, m.thread), (1, false));
    d.retire_thread(m.thread).unwrap();
    dead(&d, s.thread);
    idle(&d, s.thread);
    quiet(&d, s.thread);
    err(d.take_call_event(m.thread), BinderError::Invalid);
    err(d.call_readable(m.thread), BinderError::Invalid);
    err(reply(&d, m.thread, 9), BinderError::Invalid);
    let fresh = rebind(&d, &m);
    d.enter_looper(fresh).unwrap();
    idle(&d, fresh);
    assert!(!readable(&d, fresh));
    quiet(&d, fresh);
    send(&d, s.thread, 0, 10).unwrap();
    let (call2, sender, code) = expect_txn(take(&d, fresh));
    assert_eq!((sender, code), (s.thread, 10));
    assert_ne!(call2, call);
    assert!(!readable(&d, fresh));
    reply(&d, fresh, 11).unwrap();
    complete(&d, fresh);
    complete(&d, s.thread);
    got_reply(&d, s.thread, call2, 11);
    idle(&d, s.thread);
}

#[test]
fn retiring_unrelated_looper_preserves_process_fifo() {
    let d = dev();
    let owner = p(100);
    let mconn = d.open_connection(owner).unwrap();
    let l1 = d.bind_thread(mconn, member(1, owner)).unwrap();
    let l2 = d.bind_thread(mconn, member(2, owner)).unwrap();
    d.enter_looper(l1).unwrap();
    d.enter_looper(l2).unwrap();
    d.register_context_manager(mconn, owner, 42).unwrap();
    let s1 = peer(&d, 200, 10, false);
    let s2 = peer(&d, 201, 11, false);
    send(&d, s1.thread, 0, 21).unwrap();
    complete(&d, s1.thread);
    let (call1, sender, code) = expect_txn(take(&d, l1));
    assert_eq!((sender, code), (s1.thread, 21));
    send(&d, s2.thread, 0, 22).unwrap();
    complete(&d, s2.thread);
    assert!(readable(&d, l2));
    assert!(!readable(&d, l1));
    d.retire_thread(l1).unwrap();
    dead(&d, s1.thread);
    idle(&d, s1.thread);
    assert!(readable(&d, l2));
    let (call2, sender, code) = expect_txn(take(&d, l2));
    assert_eq!((sender, code), (s2.thread, 22));
    assert_ne!(call2, call1);
    reply(&d, l2, 23).unwrap();
    complete(&d, l2);
    got_reply(&d, s2.thread, call2, 23);
    idle(&d, s2.thread);
}

#[test]
fn manager_close_dead_replies_calls_then_restart_routes_cleanly() {
    let d = dev();
    let m = manager(&d, 100, 1);
    let (s1, s2, s3) = (
        peer(&d, 200, 10, false),
        peer(&d, 201, 11, false),
        peer(&d, 202, 12, false),
    );
    send(&d, s3.thread, 0, 33).unwrap();
    complete(&d, s3.thread);
    let _ = expect_txn(take(&d, m.thread));
    for (s, code) in [(&s1, 31), (&s2, 32)] {
        send(&d, s.thread, 0, code).unwrap();
        complete(&d, s.thread);
    }
    assert_eq!(d.close_connection(m.conn), Ok(()));
    for s in [s1, s2, s3] {
        dead(&d, s.thread);
        idle(&d, s.thread);
        quiet(&d, s.thread);
    }
    err(d.take_call_event(m.thread), BinderError::PermissionDenied);
    err(d.call_readable(m.thread), BinderError::PermissionDenied);
    err(reply(&d, m.thread, 1), BinderError::PermissionDenied);
    assert!(d.context_manager().is_none());
    send(&d, s1.thread, 0, 34).unwrap();
    dead(&d, s1.thread);
    idle(&d, s1.thread);

    let m2 = manager(&d, 300, 2);
    send(&d, s1.thread, 0, 35).unwrap();
    complete(&d, s1.thread);
    let (call, sender, code) = expect_txn(take(&d, m2.thread));
    assert_eq!((sender, code), (s1.thread, 35));
    reply(&d, m2.thread, 36).unwrap();
    complete(&d, m2.thread);
    got_reply(&d, s1.thread, call, 36);
    idle(&d, s1.thread);
    assert_eq!(call.device(), d.id());
}

#[test]
fn directed_queued_callback_target_exit_yields_one_dead_reply_without_alias() {
    let d = dev();
    let a = peer(&d, 100, 1, false);
    let b = peer(&d, 200, 2, true);
    let nb = d.export_node(b.conn, 0x1000, 1, 0).unwrap();
    let hb = d.acquire_handle(a.conn, nb, true).unwrap();
    let na = d.export_node(a.conn, 0x2000, 2, 0).unwrap();
    let ha = d.acquire_handle(b.conn, na, true).unwrap();
    send(&d, a.thread, hb, 41).unwrap();
    complete(&d, a.thread);
    let (outer, sender, code) = expect_txn(take(&d, b.thread));
    assert_eq!((sender, code), (a.thread, 41));
    send(&d, b.thread, ha, 42).unwrap();
    complete(&d, b.thread);
    assert_eq!(state(&d, b.thread), (2, true));
    assert!(readable(&d, a.thread));
    d.retire_thread(a.thread).unwrap();
    assert_eq!(state(&d, b.thread), (2, true));
    dead(&d, b.thread);
    assert_eq!(state(&d, b.thread), (1, false));
    reply(&d, b.thread, 43).unwrap();
    dead(&d, b.thread);
    idle(&d, b.thread);
    quiet(&d, b.thread);
    err(d.take_call_event(a.thread), BinderError::Invalid);
    err(d.call_readable(a.thread), BinderError::Invalid);
    err(send(&d, a.thread, hb, 44), BinderError::Invalid);
    let fresh = rebind(&d, &a);
    idle(&d, fresh);
    assert!(!readable(&d, fresh));
    quiet(&d, fresh);
    assert_eq!(outer.device(), d.id());
}

#[test]
fn incoming_queue_full_retires_stale_caller_and_recovers() {
    let d = dev();
    let m = manager(&d, 100, 1);
    let sconn = d.open_connection(p(200)).unwrap();
    let senders: Vec<_> = (1..=257)
        .map(|tid| d.bind_thread(sconn, member(tid, p(200))).unwrap())
        .collect();
    for (i, s) in senders[..256].iter().enumerate() {
        send(&d, *s, 0, i as u32).unwrap();
        complete(&d, *s);
        assert_eq!(state(&d, *s), (1, true));
    }
    let extra = senders[256];
    send(&d, extra, 0, 999).unwrap();
    failed(&d, extra);
    idle(&d, extra);
    quiet(&d, extra);
    assert!(readable(&d, m.thread));
    assert!(readable(&d, m.thread)); // nonconsuming
    let stale = senders[1];
    d.retire_thread(stale).unwrap();
    err(d.take_call_event(stale), BinderError::Invalid);
    err(d.call_readable(stale), BinderError::Invalid);
    send(&d, extra, 0, 1000).unwrap();
    complete(&d, extra);
    assert_eq!(state(&d, extra), (1, true));
    let expected: Vec<_> = std::iter::once((senders[0], 0u32))
        .chain(
            senders[2..256]
                .iter()
                .enumerate()
                .map(|(i, s)| (*s, (i + 2) as u32)),
        )
        .chain(std::iter::once((extra, 1000)))
        .collect();
    for (sender, code) in expected {
        let (call, got_sender, got_code) = expect_txn(take(&d, m.thread));
        assert_eq!((got_sender, got_code), (sender, code));
        reply(&d, m.thread, 200).unwrap();
        complete(&d, m.thread);
        got_reply(&d, sender, call, 200);
        idle(&d, sender);
        quiet(&d, sender);
    }
    idle(&d, m.thread);
    quiet(&d, m.thread);
}

#[test]
fn issuer_queue_full_and_reply_backpressure_preserve_frames_and_events() {
    assert_eq!(BinderError::Again.errno(), -11);
    let d = dev();
    let m = manager(&d, 100, 1);
    let s = peer(&d, 200, 10, false);
    send(&d, s.thread, 0, 1).unwrap();
    fill_failed(&d, s.thread, 255);
    assert_eq!(state(&d, s.thread), (1, true));
    err(send(&d, s.thread, 0, 999), BinderError::Again);
    assert_eq!(state(&d, s.thread), (1, true));
    complete(&d, s.thread);
    send(&d, s.thread, 0, 998).unwrap();
    for _ in 0..256 {
        failed(&d, s.thread);
    }
    assert_eq!(state(&d, s.thread), (1, true));
    let (first, sender, code) = expect_txn(take(&d, m.thread));
    assert_eq!((sender, code), (s.thread, 1));
    reply(&d, m.thread, 10).unwrap();
    complete(&d, m.thread);
    got_reply(&d, s.thread, first, 10);
    idle(&d, s.thread);
    quiet(&d, s.thread);

    send(&d, s.thread, 0, 2).unwrap();
    fill_failed(&d, s.thread, 255);
    let (second, sender, code) = expect_txn(take(&d, m.thread));
    assert_eq!((sender, code), (s.thread, 2));
    assert_ne!(second, first);
    assert_eq!(state(&d, m.thread), (1, false));
    match reply(&d, m.thread, 20) {
        Err(BinderError::Again) => {
            assert_eq!(state(&d, m.thread), (1, false));
            quiet(&d, m.thread);
            assert_eq!(state(&d, s.thread), (1, true));
            complete(&d, s.thread);
            reply(&d, m.thread, 20).unwrap();
        }
        Ok(()) => complete(&d, s.thread),
        other => panic!("unexpected reply result {other:?}"),
    }
    idle(&d, m.thread);
    complete(&d, m.thread);
    for _ in 0..255 {
        failed(&d, s.thread);
    }
    got_reply(&d, s.thread, second, 20);
    quiet(&d, s.thread);
    idle(&d, s.thread);
}

#[test]
fn receiver_retire_at_sender_capacity_delivers_one_dead_reply() {
    let d = dev();
    let m = manager(&d, 100, 1);
    let s = peer(&d, 200, 10, false);
    send(&d, s.thread, 0, 3).unwrap();
    let (_, sender, code) = expect_txn(take(&d, m.thread));
    assert_eq!((sender, code), (s.thread, 3));
    fill_failed(&d, s.thread, 255);
    assert_eq!(state(&d, s.thread), (1, true));
    d.retire_thread(m.thread).unwrap();
    complete(&d, s.thread);
    for _ in 0..255 {
        failed(&d, s.thread);
    }
    dead(&d, s.thread);
    quiet(&d, s.thread);
    idle(&d, s.thread);
}

#[test]
fn concurrent_reply_versus_receiver_retire_yields_one_completion() {
    let d = dev();
    let m = manager(&d, 100, 1);
    let s = peer(&d, 200, 10, false);
    send(&d, s.thread, 0, 77).unwrap();
    complete(&d, s.thread);
    let (call, sender, code) = expect_txn(take(&d, m.thread));
    assert_eq!((sender, code), (s.thread, 77));
    let dev_ref = &d;
    let mt = m.thread;
    let (rep, ret) = std::thread::scope(|scope| {
        let (ready_tx, ready_rx) = sync_channel::<()>(2);
        let (r_go_tx, r_go_rx) = sync_channel::<()>(1);
        let (t_go_tx, t_go_rx) = sync_channel::<()>(1);
        let reply_ready = ready_tx.clone();
        let reply_join = scope.spawn(move || {
            reply_ready.try_send(()).expect("reply ready");
            r_go_rx.recv_timeout(WAIT).expect("reply go");
            reply(dev_ref, mt, 78)
        });
        let retire_join = scope.spawn(move || {
            ready_tx.try_send(()).expect("retire ready");
            t_go_rx.recv_timeout(WAIT).expect("retire go");
            dev_ref.retire_thread(mt)
        });
        ready_rx.recv_timeout(WAIT).expect("reply ready signal");
        ready_rx.recv_timeout(WAIT).expect("retire ready signal");
        r_go_tx.try_send(()).expect("go reply");
        t_go_tx.try_send(()).expect("go retire");
        let rep = reply_join.join().expect("reply join");
        let ret = retire_join.join().expect("retire join");
        (rep, ret)
    });
    assert_eq!(ret, Ok(()));
    let event = take(&d, s.thread);
    match rep {
        Ok(()) => assert_eq!(event, Some(CallEvent::Reply { call, code: 78 })),
        Err(BinderError::Invalid) => assert_eq!(event, Some(CallEvent::DeadReply)),
        other => panic!("unexpected reply result {other:?}"),
    }
    quiet(&d, s.thread);
    idle(&d, s.thread);
    err(d.take_call_event(m.thread), BinderError::Invalid);
    err(d.call_readable(m.thread), BinderError::Invalid);
    let fresh = rebind(&d, &m);
    idle(&d, fresh);
    assert!(!readable(&d, fresh));
    quiet(&d, fresh);
}

#[test]
fn stale_callback_ancestor_routes_to_connection_looper_after_retire() {
    let d = dev();
    let a_conn = d.open_connection(p(100)).unwrap();
    let a = d.bind_thread(a_conn, member(1, p(100))).unwrap();
    let a2 = d.bind_thread(a_conn, member(2, p(100))).unwrap();
    d.enter_looper(a2).unwrap();
    let b = peer(&d, 200, 1, true);
    let c = peer(&d, 300, 1, true);
    let dpeer = peer(&d, 400, 1, true);
    let nb = d.export_node(b.conn, 0x1000, 1, 0).unwrap();
    let hb = d.acquire_handle(a_conn, nb, true).unwrap();
    let nc = d.export_node(c.conn, 0x2000, 2, 0).unwrap();
    let hc = d.acquire_handle(b.conn, nc, true).unwrap();
    let na = d.export_node(a_conn, 0x3000, 3, 0).unwrap();
    let ha = d.acquire_handle(c.conn, na, true).unwrap();
    let nd = d.export_node(dpeer.conn, 0x4000, 4, 0).unwrap();
    let hd = d.acquire_handle(a_conn, nd, true).unwrap();

    send(&d, a, hb, 10).unwrap();
    complete(&d, a);
    let (call_ab, sender, code) = expect_txn(take(&d, b.thread));
    assert_eq!((sender, code), (a, 10));
    send(&d, b.thread, hc, 20).unwrap();
    complete(&d, b.thread);
    let _ = expect_txn(take(&d, c.thread));
    assert_eq!(state(&d, a), (1, true));
    assert_eq!(state(&d, b.thread), (2, true));
    assert_eq!(state(&d, c.thread), (1, false));

    d.retire_thread(b.thread).unwrap();
    dead(&d, a);
    idle(&d, a);
    quiet(&d, a);
    assert_eq!(state(&d, c.thread), (1, false));

    send(&d, a, hd, 30).unwrap();
    complete(&d, a);
    let (call_ad, sender, code) = expect_txn(take(&d, dpeer.thread));
    assert_eq!((sender, code), (a, 30));
    assert_eq!(state(&d, a), (1, true));

    send(&d, c.thread, ha, 40).unwrap();
    assert_eq!(state(&d, a), (1, true));
    assert!(!readable(&d, a));
    quiet(&d, a);
    assert!(readable(&d, a2));
    let (call_ca, sender, code) = expect_txn(take(&d, a2));
    assert_eq!((sender, code), (c.thread, 40));
    assert_ne!(call_ca, call_ab);
    assert_ne!(call_ca, call_ad);
    assert_eq!(state(&d, a2), (1, false));
    reply(&d, a2, 41).unwrap();
    idle(&d, a2);
    complete(&d, a2);
    quiet(&d, a2);
    complete(&d, c.thread);
    got_reply(&d, c.thread, call_ca, 41);
    assert_eq!(state(&d, c.thread), (1, false));
    reply(&d, c.thread, 42).unwrap();
    dead(&d, c.thread);
    idle(&d, c.thread);
    quiet(&d, c.thread);

    reply(&d, dpeer.thread, 50).unwrap();
    complete(&d, dpeer.thread);
    got_reply(&d, a, call_ad, 50);
    for thread in [a, a2, c.thread, dpeer.thread] {
        idle(&d, thread);
        quiet(&d, thread);
    }
    assert!(!readable(&d, a2));
    err(d.take_call_event(b.thread), BinderError::Invalid);
}
