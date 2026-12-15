//! B36b23-25 acceptance for controlled Binder call polls, lifetimes and races.

use crate::binder::{
    BinderCommand, BinderDevice,
    BinderError::{self, Invalid, PermissionDenied},
    BinderResult, BinderTransaction, CallEvent, CallId, CallPollTarget, CallPollWait,
    ConnectionHandle, ProcessIdentity, ThreadHandle, ThreadIdentity,
};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::mpsc::sync_channel;
use std::sync::{Arc, Weak};
use std::task::{Wake, Waker};
use std::time::Duration;

const WAIT: Duration = Duration::from_secs(5);
const POLLIN: u16 = 1;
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

fn dev() -> Arc<BinderDevice> {
    Arc::new(BinderDevice::new(0x3f).unwrap())
}

fn member(d: &BinderDevice, tgid: i32, tid: i32, looper: bool) -> (ConnectionHandle, ThreadHandle) {
    let owner = ProcessIdentity::new(tgid, 1).unwrap();
    let conn = d.open_connection(owner).unwrap();
    let identity = ThreadIdentity::new(tid, 1, owner).unwrap();
    let thread = d.bind_thread(conn, identity).unwrap();
    if looper {
        d.enter_looper(thread).unwrap();
    }
    (conn, thread)
}

fn manager(d: &BinderDevice, tgid: i32, tid: i32) -> (ConnectionHandle, ThreadHandle) {
    let (conn, thread) = member(d, tgid, tid, true);
    let owner = ProcessIdentity::new(tgid, 1).unwrap();
    d.register_context_manager(conn, owner, 42).unwrap();
    (conn, thread)
}

fn send(d: &BinderDevice, t: ThreadHandle, handle: u32, code: u32) -> BinderResult<()> {
    let body = BinderTransaction {
        handle,
        code,
        ..PLAIN
    };
    d.apply_command(t, BinderCommand::Transaction(body))
}

fn reply(d: &BinderDevice, t: ThreadHandle, code: u32) -> BinderResult<()> {
    d.apply_command(t, BinderCommand::Reply(BinderTransaction { code, ..PLAIN }))
}

fn event(d: &BinderDevice, t: ThreadHandle, expected: CallEvent) {
    assert_eq!(d.take_call_event(t).unwrap(), Some(expected));
}

fn txn(event: Option<CallEvent>) -> (CallId, ThreadHandle, u32) {
    match event {
        Some(CallEvent::Transaction { call, sender, code }) => (call, sender, code),
        other => panic!("expected transaction: {other:?}"),
    }
}

struct Probe {
    device: Weak<BinderDevice>,
    target: CallPollTarget,
    wakes: AtomicUsize,
    drops: AtomicUsize,
}

struct WakeToken(Arc<Probe>);

impl Probe {
    fn new(device: &Arc<BinderDevice>, target: CallPollTarget) -> Arc<Self> {
        Arc::new(Self {
            device: Arc::downgrade(device),
            target,
            wakes: AtomicUsize::new(0),
            drops: AtomicUsize::new(0),
        })
    }

    fn waker(self: &Arc<Self>) -> Waker {
        Waker::from(Arc::new(WakeToken(Arc::clone(self))))
    }

    fn touch(&self, wake: bool) {
        let counter = if wake { &self.wakes } else { &self.drops };
        counter.fetch_add(1, Ordering::SeqCst);
        if let Some(d) = self.device.upgrade() {
            let _ = d.poll_calls(self.target, POLLIN);
        }
    }
}

impl Wake for WakeToken {
    fn wake(self: Arc<Self>) {
        self.0.touch(true);
    }

    fn wake_by_ref(self: &Arc<Self>) {
        self.0.touch(true);
    }
}

impl Drop for WakeToken {
    fn drop(&mut self) {
        self.0.touch(false);
    }
}

fn counts(probe: &Probe, wakes: usize, drops: usize) {
    let seen = (
        probe.wakes.load(Ordering::SeqCst),
        probe.drops.load(Ordering::SeqCst),
    );
    assert_eq!(seen, (wakes, drops));
}

fn all(armed: &[(Arc<Probe>, CallPollWait)], wakes: usize, drops: usize) {
    for (probe, _guard) in armed {
        counts(probe, wakes, drops);
    }
}

fn watch(d: &Arc<BinderDevice>, target: CallPollTarget) -> (Arc<Probe>, CallPollWait) {
    let probe = Probe::new(d, target);
    let waker = probe.waker();
    let result = d.arm_call_poll(target, POLLIN, waker);
    (probe, result.unwrap().expect("armed"))
}

fn watch_all(
    d: &Arc<BinderDevice>,
    targets: impl IntoIterator<Item = CallPollTarget>,
) -> Vec<(Arc<Probe>, CallPollWait)> {
    targets.into_iter().map(|target| watch(d, target)).collect()
}

fn rejected(d: &Arc<BinderDevice>, target: CallPollTarget, expected: BinderError) {
    assert_eq!(d.poll_calls(target, 0), Err(expected));
    assert_eq!(d.poll_calls(target, POLLIN), Err(expected));
    let probe = Probe::new(d, target);
    let result = d.arm_call_poll(target, 0, probe.waker());
    assert_eq!(result.err(), Some(expected));
    counts(&probe, 0, 1);
}

fn race<A: Send, B: Send>(
    first: impl FnOnce() -> A + Send,
    second: impl FnOnce() -> B + Send,
) -> (A, B) {
    std::thread::scope(|scope| {
        let (ready_tx, ready_rx) = sync_channel::<()>(2);
        let (a_tx, a_rx) = sync_channel::<()>(1);
        let (b_tx, b_rx) = sync_channel::<()>(1);
        let a_ready = ready_tx.clone();
        let a = scope.spawn(move || {
            a_ready.try_send(()).expect("first ready");
            a_rx.recv_timeout(WAIT).expect("first start");
            first()
        });
        let b = scope.spawn(move || {
            ready_tx.try_send(()).expect("second ready");
            b_rx.recv_timeout(WAIT).expect("second start");
            second()
        });
        ready_rx.recv_timeout(WAIT).expect("first ready signal");
        ready_rx.recv_timeout(WAIT).expect("second ready signal");
        a_tx.try_send(()).expect("first go");
        b_tx.try_send(()).expect("second go");
        (
            a.join().expect("first join"),
            b.join().expect("second join"),
        )
    })
}

#[test]
fn validation_failure_mask_readiness_and_reentrant_discard_are_exact() {
    let d = dev();
    let other = dev();
    let (foreign, foreign_t) = member(&other, 100, 1, false);
    let (closed, closed_t) = member(&d, 200, 2, false);
    d.close_connection(closed).unwrap();
    let (_, stale_t) = member(&d, 300, 3, false);
    d.retire_thread(stale_t).unwrap();
    let (conn, t) = member(&d, 400, 4, false);
    rejected(&d, CallPollTarget::Connection(foreign), PermissionDenied);
    rejected(&d, CallPollTarget::Member(foreign_t), PermissionDenied);
    rejected(&d, CallPollTarget::Connection(closed), PermissionDenied);
    rejected(&d, CallPollTarget::Member(closed_t), PermissionDenied);
    rejected(&d, CallPollTarget::Member(stale_t), Invalid);
    let target = CallPollTarget::Member(t);
    let (live, _guard) = watch(&d, target);
    let inert = Probe::new(&d, target);
    assert!(d.arm_call_poll(target, 0, inert.waker()).unwrap().is_none());
    counts(&inert, 0, 1);
    // An invalid handle queues local FailedReply, waking the exact member poll.
    send(&d, t, 77, 1).unwrap();
    counts(&live, 1, 1);
    assert_eq!(d.poll_calls(target, 1), Ok(1));
    assert_eq!(d.poll_calls(target, 3), Ok(1));
    assert_eq!(d.poll_calls(target, 2), Ok(0));
    assert_eq!(
        d.poll_calls(CallPollTarget::Connection(conn), 0xffff),
        Ok(1)
    );
    let ready = Probe::new(&d, target);
    let armed = d.arm_call_poll(target, POLLIN, ready.waker());
    assert!(armed.unwrap().is_none());
    counts(&ready, 0, 1);
    event(&d, t, CallEvent::FailedReply);
    assert_eq!(d.poll_calls(target, POLLIN), Ok(0));
}

#[test]
fn independent_polls_cancel_silently_and_coexist_with_call_wait() {
    let d = dev();
    let (rc, rt) = manager(&d, 100, 1);
    let mt = CallPollTarget::Member(rt);
    let ct = CallPollTarget::Connection(rc);
    let wait = Probe::new(&d, mt);
    let _call_wait = d.arm_call_wait(rt, wait.waker()).unwrap().unwrap();
    let (p1, g1) = watch(&d, mt);
    let (p2, g2) = watch(&d, mt);
    let (c1, gc1) = watch(&d, ct);
    let (c2, gc2) = watch(&d, ct);
    let busy = Probe::new(&d, mt);
    assert_eq!(
        d.arm_call_wait(rt, busy.waker()).err(),
        Some(BinderError::Busy)
    );
    counts(&busy, 0, 1);
    drop(g2);
    counts(&p2, 0, 1);
    send(&d, rt, 77, 1).unwrap();
    for probe in [&wait, &p1, &c1, &c2] {
        counts(probe, 1, 1);
    }
    counts(&p2, 0, 1);
    event(&d, rt, CallEvent::FailedReply);
    let (a, _ga) = watch(&d, mt);
    let (c, _gc) = watch(&d, ct);
    drop((g1, gc1, gc2));
    send(&d, rt, 77, 2).unwrap();
    for probe in [&a, &c, &p1, &c1] {
        counts(probe, 1, 1);
    }
    event(&d, rt, CallEvent::FailedReply);
    counts(&wait, 1, 1);
}

#[test]
fn member_exit_retire_rebind_and_close_keep_exact_readiness() {
    let d = dev();
    let owner = ProcessIdentity::new(100, 1).unwrap();
    let identity = ThreadIdentity::new(1, 1, owner).unwrap();
    let conn = d.open_connection(owner).unwrap();
    let t1 = d.bind_thread(conn, identity).unwrap();
    let old = CallPollTarget::Member(t1);
    let ct = CallPollTarget::Connection(conn);
    let (tp, tg) = watch(&d, old);
    let (cp, _cg) = watch(&d, ct);
    d.exit_thread(conn, identity).unwrap();
    counts(&tp, 1, 1);
    counts(&cp, 0, 0);
    let fresh = d.bind_thread(conn, identity).unwrap();
    assert_ne!(fresh, t1);
    rejected(&d, old, Invalid);
    let (fp, _fg) = watch(&d, CallPollTarget::Member(fresh));
    drop(tg);
    send(&d, fresh, 77, 1).unwrap();
    counts(&fp, 1, 1);
    counts(&cp, 1, 1);
    event(&d, fresh, CallEvent::FailedReply);
    let second = ThreadIdentity::new(2, 1, owner).unwrap();
    let t2 = d.bind_thread(conn, second).unwrap();
    let (rp, rg) = watch(&d, CallPollTarget::Member(t2));
    d.retire_thread(t2).unwrap();
    counts(&rp, 1, 1);
    let rebound = d.bind_thread(conn, second).unwrap();
    assert_ne!(rebound, t2);
    rejected(&d, CallPollTarget::Member(t2), Invalid);
    let (np, _ng) = watch(&d, CallPollTarget::Member(rebound));
    drop(rg);
    send(&d, rebound, 77, 2).unwrap();
    counts(&np, 1, 1);
    event(&d, rebound, CallEvent::FailedReply);

    let (_, other_t) = member(&d, 500, 5, false);
    let (cl, _clg) = watch(&d, CallPollTarget::Connection(conn));
    let (mp, _mg) = watch(&d, CallPollTarget::Member(rebound));
    let (qp, _qg) = watch(&d, CallPollTarget::Member(other_t));
    d.close_connection(conn).unwrap();
    counts(&cl, 1, 1);
    counts(&mp, 1, 1);
    counts(&qp, 0, 0);
    rejected(&d, ct, PermissionDenied);
    rejected(&d, CallPollTarget::Member(rebound), PermissionDenied);
    send(&d, other_t, 77, 3).unwrap();
    counts(&qp, 1, 1);
    event(&d, other_t, CallEvent::FailedReply);
}

#[test]
fn sync_events_replies_and_nested_callbacks_follow_readiness() {
    let d = dev();
    let (rc, rt) = manager(&d, 100, 1);
    let (sc, st) = member(&d, 200, 2, false);
    let (_, ut) = member(&d, 300, 3, true);
    assert!(!d.thread_info(st).unwrap().looper);
    let rmt = CallPollTarget::Member(rt);
    let armed = watch_all(
        &d,
        [
            rmt,
            CallPollTarget::Connection(rc),
            CallPollTarget::Member(st),
            CallPollTarget::Member(ut),
        ],
    );
    send(&d, st, 0, 10).unwrap();
    all(&armed[..3], 1, 1);
    counts(&armed[3].0, 0, 0);
    event(&d, st, CallEvent::TransactionComplete);
    let (call, sender, code) = txn(d.take_call_event(rt).unwrap());
    assert_eq!((sender, code), (st, 10));
    let reply_armed = watch_all(&d, [rmt, CallPollTarget::Member(st)]);
    reply(&d, rt, 20).unwrap();
    all(&reply_armed, 1, 1);
    event(&d, rt, CallEvent::TransactionComplete);
    event(&d, st, CallEvent::Reply { call, code: 20 });

    let rnode = d.export_node(rc, 0xb000, 0xb055, 0).unwrap();
    let outer = d.acquire_handle(sc, rnode, true).unwrap();
    let snode = d.export_node(sc, 0xa000, 0xa055, 0).unwrap();
    let callback = d.acquire_handle(rc, snode, true).unwrap();
    send(&d, st, outer, 30).unwrap();
    event(&d, st, CallEvent::TransactionComplete);
    let (outer_call, sender, code) = txn(d.take_call_event(rt).unwrap());
    assert_eq!((sender, code), (st, 30));
    let nested = watch_all(
        &d,
        [CallPollTarget::Member(st), CallPollTarget::Connection(sc)],
    );
    send(&d, rt, callback, 31).unwrap();
    all(&nested, 1, 1);
    let (nested_call, sender, code) = txn(d.take_call_event(st).unwrap());
    assert_eq!((sender, code), (rt, 31));
    event(&d, rt, CallEvent::TransactionComplete);
    reply(&d, st, 32).unwrap();
    event(&d, st, CallEvent::TransactionComplete);
    event(
        &d,
        rt,
        CallEvent::Reply {
            call: nested_call,
            code: 32,
        },
    );
    reply(&d, rt, 33).unwrap();
    event(&d, rt, CallEvent::TransactionComplete);
    event(
        &d,
        st,
        CallEvent::Reply {
            call: outer_call,
            code: 33,
        },
    );
}

#[test]
fn arm_versus_enqueue_race_wakes_once_or_returns_none_with_single_event() {
    for round in 0..6u32 {
        let d = dev();
        let (rc, rt) = manager(&d, 100, 1);
        let (_, st) = member(&d, 200, 2, false);
        let target = if round % 2 == 0 {
            CallPollTarget::Member(rt)
        } else {
            CallPollTarget::Connection(rc)
        };
        let probe = Probe::new(&d, target);
        let waker = probe.waker();
        let d_ref = &d;
        let code = 10 + round;
        let (armed, sent) = race(
            move || d_ref.arm_call_poll(target, POLLIN, waker),
            move || send(d_ref.as_ref(), st, 0, code),
        );
        sent.unwrap();
        let guard = armed.unwrap();
        let wakes = usize::from(guard.is_some());
        counts(&probe, wakes, 1);
        assert_eq!(d.poll_calls(target, POLLIN), Ok(1));
        let (call, sender, got) = txn(d.take_call_event(rt).unwrap());
        assert!(call.generation() != 0);
        assert_eq!((sender, got), (st, code));
        assert_eq!(d.take_call_event(rt).unwrap(), None);
        assert_eq!(d.poll_calls(target, POLLIN), Ok(0));
        drop(guard);
    }
}

#[test]
fn cancel_races_close_and_publication_drop_once_with_legal_outcomes() {
    for round in 0..4u32 {
        let d = dev();
        let (rc, rt) = manager(&d, 100, 1);
        let (_, st) = member(&d, 200, 2, false);
        let target = if round % 2 == 0 {
            CallPollTarget::Member(rt)
        } else {
            CallPollTarget::Connection(rc)
        };
        let (probe, guard) = watch(&d, target);
        let d_ref = &d;
        let code = 20 + round;
        let ((), sent) = race(
            move || drop(guard),
            move || send(d_ref.as_ref(), st, 0, code),
        );
        sent.unwrap();
        let wakes = probe.wakes.load(Ordering::SeqCst);
        assert!(wakes <= 1 && probe.drops.load(Ordering::SeqCst) == 1);
        assert_eq!(d.poll_calls(target, POLLIN), Ok(1));
        let (call, sender, got) = txn(d.take_call_event(rt).unwrap());
        assert!(call.generation() != 0);
        assert_eq!((sender, got), (st, code));
        assert_eq!(d.take_call_event(rt).unwrap(), None);
        assert_eq!(d.poll_calls(target, POLLIN), Ok(0));
    }
    for round in 0..4u32 {
        let d = dev();
        let (pc, pt) = member(&d, 100, 1, true);
        let target = if round % 2 == 0 {
            CallPollTarget::Member(pt)
        } else {
            CallPollTarget::Connection(pc)
        };
        let (probe, guard) = watch(&d, target);
        let d_ref = &d;
        let ((), closed) = race(move || drop(guard), move || d_ref.close_connection(pc));
        assert_eq!(closed, Ok(()));
        let wakes = probe.wakes.load(Ordering::SeqCst);
        assert!(wakes <= 1 && probe.drops.load(Ordering::SeqCst) == 1);
        assert_eq!(d.poll_calls(target, POLLIN), Err(PermissionDenied));
        assert_eq!(d.connection_info(pc), Err(PermissionDenied));
    }
}
