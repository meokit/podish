//! B36b12-14 acceptance for controlled call-readiness waits, cancellation,
//! reentrant wake rechecks and the arm-vs-enqueue race.

use crate::binder::{
    BinderCommand, BinderDevice, BinderError, BinderResult, BinderTransaction, CallEvent, CallId,
    CallWait, ConnectionHandle, ProcessIdentity, ThreadHandle, ThreadIdentity,
};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::mpsc::sync_channel;
use std::sync::{Arc, Mutex, Weak};
use std::task::{Wake, Waker};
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

fn dev() -> Arc<BinderDevice> {
    Arc::new(BinderDevice::new(0x3f).unwrap())
}

fn p(tgid: i32) -> ProcessIdentity {
    ProcessIdentity::new(tgid, 1).unwrap()
}

fn ident(owner: ProcessIdentity, tid: i32) -> ThreadIdentity {
    ThreadIdentity::new(tid, 1, owner).unwrap()
}

fn pair(d: &BinderDevice, tgid: i32, tid: i32, looper: bool) -> (ConnectionHandle, ThreadHandle) {
    let owner = p(tgid);
    let conn = d.open_connection(owner).unwrap();
    let thread = d.bind_thread(conn, ident(owner, tid)).unwrap();
    if looper {
        d.enter_looper(thread).unwrap();
    }
    (conn, thread)
}

fn manager(
    d: &BinderDevice,
    tgid: i32,
    tid: i32,
    looper: bool,
) -> (ConnectionHandle, ThreadHandle) {
    let (conn, thread) = pair(d, tgid, tid, looper);
    d.register_context_manager(conn, p(tgid), 42).unwrap();
    (conn, thread)
}

fn send(d: &BinderDevice, t: ThreadHandle, handle: u32, code: u32) -> BinderResult<()> {
    let transaction = BinderTransaction {
        handle,
        code,
        ..PLAIN
    };
    d.apply_command(t, BinderCommand::Transaction(transaction))
}

fn reply(d: &BinderDevice, t: ThreadHandle, code: u32) -> BinderResult<()> {
    d.apply_command(t, BinderCommand::Reply(BinderTransaction { code, ..PLAIN }))
}

fn local_event(d: &BinderDevice, t: ThreadHandle, code: u32) {
    send(d, t, 77, code).unwrap();
}

fn take(d: &BinderDevice, t: ThreadHandle) -> Option<CallEvent> {
    d.take_call_event(t).unwrap()
}

fn got(d: &BinderDevice, t: ThreadHandle, event: CallEvent) {
    assert_eq!(take(d, t), Some(event));
}

fn readable(d: &BinderDevice, t: ThreadHandle) -> bool {
    d.call_readable(t).unwrap()
}

fn txn(event: Option<CallEvent>) -> (CallId, ThreadHandle, u32) {
    let Some(CallEvent::Transaction { call, sender, code }) = event else {
        panic!("expected transaction: {event:?}");
    };
    (call, sender, code)
}

struct ProbeStats {
    device: Weak<BinderDevice>,
    thread: ThreadHandle,
    wakes: AtomicUsize,
    drops: AtomicUsize,
    outcome: Mutex<Option<BinderResult<bool>>>,
}

struct Probe(Arc<ProbeStats>);

impl ProbeStats {
    fn new(device: &Arc<BinderDevice>, thread: ThreadHandle) -> Arc<Self> {
        let device = Arc::downgrade(device);
        Arc::new(Self {
            device,
            thread,
            wakes: AtomicUsize::new(0),
            drops: AtomicUsize::new(0),
            outcome: Mutex::new(None),
        })
    }

    fn waker(self: &Arc<Self>) -> Waker {
        Waker::from(Arc::new(Probe(Arc::clone(self))))
    }

    fn record(&self, wake: bool) {
        if wake {
            self.wakes.fetch_add(1, Ordering::SeqCst);
        }
        let result = self
            .device
            .upgrade()
            .map_or(Err(BinderError::PermissionDenied), |d| {
                d.call_readable(self.thread)
            });
        let mut outcome = self.outcome.lock().unwrap();
        if outcome.is_none() {
            *outcome = Some(result);
        }
    }
}

impl Wake for Probe {
    fn wake(self: Arc<Self>) {
        self.0.record(true);
    }

    fn wake_by_ref(self: &Arc<Self>) {
        self.0.record(true);
    }
}

impl Drop for Probe {
    fn drop(&mut self) {
        self.0.drops.fetch_add(1, Ordering::SeqCst);
        self.0.record(false);
    }
}

fn armed(d: &Arc<BinderDevice>, t: ThreadHandle) -> (Arc<ProbeStats>, CallWait) {
    let stats = ProbeStats::new(d, t);
    let guard = d
        .arm_call_wait(t, stats.waker())
        .unwrap()
        .expect("wait armed");
    (stats, guard)
}

fn rejected(d: &Arc<BinderDevice>, t: ThreadHandle, expected: BinderError) {
    let stats = ProbeStats::new(d, t);
    assert_eq!(d.arm_call_wait(t, stats.waker()).err(), Some(expected));
    chk(&stats, 0, 1, Err(expected));
}

fn seen(s: &ProbeStats) -> (usize, usize, Option<BinderResult<bool>>) {
    (
        s.wakes.load(Ordering::SeqCst),
        s.drops.load(Ordering::SeqCst),
        *s.outcome.lock().unwrap(),
    )
}

fn chk(s: &ProbeStats, wakes: usize, drops: usize, outcome: BinderResult<bool>) {
    assert_eq!(seen(s), (wakes, drops, Some(outcome)));
}

fn quiet(s: &ProbeStats) {
    assert_eq!(seen(s), (0, 0, None));
}

#[test]
fn readiness_arm_is_immediate_busy_safe_cancelable_and_rearmable() {
    fn assert_send<T: Send>() {}
    assert_send::<CallWait>();
    let d = dev();
    let (_, t) = pair(&d, 100, 1, false);
    local_event(&d, t, 1);
    assert!(readable(&d, t));
    let p0 = ProbeStats::new(&d, t);
    assert!(d.arm_call_wait(t, p0.waker()).unwrap().is_none());
    chk(&p0, 0, 1, Ok(true));
    got(&d, t, CallEvent::FailedReply);
    let (p1, g1) = armed(&d, t);
    quiet(&p1);
    drop(g1);
    chk(&p1, 0, 1, Ok(false));
    local_event(&d, t, 2);
    chk(&p1, 0, 1, Ok(false));
    got(&d, t, CallEvent::FailedReply);
    let (p2, g2) = armed(&d, t);
    let dup = ProbeStats::new(&d, t);
    assert_eq!(
        d.arm_call_wait(t, dup.waker()).err(),
        Some(BinderError::Busy)
    );
    chk(&dup, 0, 1, Ok(false));
    local_event(&d, t, 3);
    chk(&p2, 1, 1, Ok(true));
    got(&d, t, CallEvent::FailedReply);
    let (p3, g3) = armed(&d, t);
    quiet(&p3);
    drop(g2);
    quiet(&p3);
    local_event(&d, t, 4);
    chk(&p3, 1, 1, Ok(true));
    got(&d, t, CallEvent::FailedReply);
    drop(g3);
    chk(&p3, 1, 1, Ok(true));
    assert!(!readable(&d, t));
}

#[test]
fn membership_changes_reject_and_notify_exactly_without_stale_cancel() {
    let d = dev();
    let owner = p(100);
    let c1 = d.open_connection(owner).unwrap();
    let tid = ident(owner, 10);
    let t1 = d.bind_thread(c1, tid).unwrap();
    let (p1, g1) = armed(&d, t1);
    d.exit_thread(c1, tid).unwrap();
    chk(&p1, 1, 1, Err(BinderError::Invalid));
    rejected(&d, t1, BinderError::Invalid);
    let t2 = d.bind_thread(c1, tid).unwrap();
    assert_ne!(t2, t1);
    let (p2, g2) = armed(&d, t2);
    drop(g1);
    quiet(&p2);
    local_event(&d, t2, 1);
    chk(&p2, 1, 1, Ok(true));
    got(&d, t2, CallEvent::FailedReply);
    drop(g2);
    let (p3, g3) = armed(&d, t2);
    d.retire_thread(t2).unwrap();
    chk(&p3, 1, 1, Err(BinderError::Invalid));
    assert_eq!(d.retire_thread(t2), Err(BinderError::Invalid));
    chk(&p3, 1, 1, Err(BinderError::Invalid));
    drop(g3);
    let (c2, t3) = pair(&d, 200, 20, false);
    let (p4, g4) = armed(&d, t3);
    d.close_connection(c2).unwrap();
    chk(&p4, 1, 1, Err(BinderError::PermissionDenied));
    rejected(&d, t3, BinderError::PermissionDenied);
    assert_eq!(d.close_connection(c2), Err(BinderError::PermissionDenied));
    chk(&p4, 1, 1, Err(BinderError::PermissionDenied));
    drop(g4);
    let other = dev();
    let foreign = other.open_connection(p(300)).unwrap();
    let (_, t4) = pair(&d, 400, 40, false);
    let (p5, g5) = armed(&d, t4);
    assert_eq!(
        d.close_connection(foreign),
        Err(BinderError::PermissionDenied)
    );
    quiet(&p5);
    rejected(&other, t4, BinderError::PermissionDenied);
    local_event(&d, t4, 2);
    chk(&p5, 1, 1, Ok(true));
    drop(g5);
}

#[test]
fn eligible_process_waiters_wake_per_connection_and_one_take_wins() {
    let d = dev();
    let owner = p(100);
    let (c, t1) = manager(&d, 100, 1, true);
    let t2 = d.bind_thread(c, ident(owner, 2)).unwrap();
    d.enter_looper(t2).unwrap();
    let t3 = d.bind_thread(c, ident(owner, 3)).unwrap();
    let (_, t4) = pair(&d, 200, 4, true);
    let (p1, g1) = armed(&d, t1);
    let (p2, g2) = armed(&d, t2);
    let (p3, g3) = armed(&d, t3);
    let (p4, g4) = armed(&d, t4);
    let s1 = pair(&d, 300, 5, false).1;
    send(&d, s1, 0, 51).unwrap();
    chk(&p1, 1, 1, Ok(true));
    chk(&p2, 1, 1, Ok(true));
    quiet(&p3);
    quiet(&p4);
    assert!(!readable(&d, t3));
    assert_eq!(take(&d, t3), None);
    assert_eq!(take(&d, t4), None);
    let (_, sender, code) = txn(take(&d, t1));
    assert_eq!((sender, code), (s1, 51));
    assert!(!readable(&d, t2));
    let (p2b, g2b) = armed(&d, t2);
    let s2 = pair(&d, 301, 6, false).1;
    send(&d, s2, 0, 52).unwrap();
    chk(&p2b, 1, 1, Ok(true));
    let (_, sender, code) = txn(take(&d, t2));
    assert_eq!((sender, code), (s2, 52));
    assert_eq!(take(&d, t2), None);
    quiet(&p3);
    quiet(&p4);
    drop((g1, g2, g2b, g3, g4));
}

#[test]
fn local_events_wake_only_addressed_member_and_other_looper_cannot_steal() {
    let d = dev();
    let (mc, bt) = manager(&d, 100, 1, true);
    let owner = p(200);
    let ac = d.open_connection(owner).unwrap();
    let at = d.bind_thread(ac, ident(owner, 2)).unwrap();
    let a2 = d.bind_thread(ac, ident(owner, 3)).unwrap();
    d.enter_looper(a2).unwrap();
    let (other, _g_other) = armed(&d, a2);
    let node = d.export_node(ac, 0xa000, 0xa055, 0).unwrap();
    let cb = d.acquire_handle(mc, node, true).unwrap();

    let (p1, _g1) = armed(&d, at);
    send(&d, at, 0, 21).unwrap();
    chk(&p1, 1, 1, Ok(true));
    got(&d, at, CallEvent::TransactionComplete);
    let (c1, sender, code) = txn(take(&d, bt));
    assert_eq!((sender, code), (at, 21));
    let (p2, _g2) = armed(&d, at);
    reply(&d, bt, 31).unwrap();
    chk(&p2, 1, 1, Ok(true));
    assert_eq!(take(&d, at), Some(CallEvent::Reply { call: c1, code: 31 }));
    assert_eq!(take(&d, a2), None);
    got(&d, bt, CallEvent::TransactionComplete);

    send(&d, at, 0, 22).unwrap();
    got(&d, at, CallEvent::TransactionComplete);
    let (c2, sender, code) = txn(take(&d, bt));
    assert_eq!((sender, code), (at, 22));
    let (p3, _g3) = armed(&d, at);
    send(&d, bt, cb, 23).unwrap();
    chk(&p3, 1, 1, Ok(true));
    assert_eq!(take(&d, a2), None);
    let (c3, sender, code) = txn(take(&d, at));
    assert_eq!((sender, code), (bt, 23));
    reply(&d, at, 33).unwrap();
    got(&d, at, CallEvent::TransactionComplete);
    got(&d, bt, CallEvent::TransactionComplete);
    assert_eq!(take(&d, bt), Some(CallEvent::Reply { call: c3, code: 33 }));
    reply(&d, bt, 34).unwrap();
    assert_eq!(take(&d, at), Some(CallEvent::Reply { call: c2, code: 34 }));
    got(&d, bt, CallEvent::TransactionComplete);

    let (p4, _g4) = armed(&d, at);
    local_event(&d, at, 0);
    chk(&p4, 1, 1, Ok(true));
    got(&d, at, CallEvent::FailedReply);

    send(&d, at, 0, 41).unwrap();
    got(&d, at, CallEvent::TransactionComplete);
    let (_, sender, code) = txn(take(&d, bt));
    assert_eq!((sender, code), (at, 41));
    let (p5, _g5) = armed(&d, at);
    d.retire_thread(bt).unwrap();
    chk(&p5, 1, 1, Ok(true));
    got(&d, at, CallEvent::DeadReply);
    d.close_connection(mc).unwrap();
    let (p6, _g6) = armed(&d, at);
    send(&d, at, 0, 42).unwrap();
    chk(&p6, 1, 1, Ok(true));
    got(&d, at, CallEvent::DeadReply);
    quiet(&other);
}

#[test]
fn arm_and_enqueue_race_has_one_linearized_outcome_and_one_event() {
    for round in 0..4u32 {
        let d = dev();
        let (_, r) = manager(&d, 100, 1, true);
        let s = pair(&d, 200, 2, false).1;
        let p = ProbeStats::new(&d, r);
        let waker = p.waker();
        let code = 100 + round;
        let d_ref = &d;
        let result = std::thread::scope(|scope| {
            let (ready_tx, ready_rx) = sync_channel::<()>(2);
            let (arm_go_tx, arm_go_rx) = sync_channel::<()>(1);
            let (enq_go_tx, enq_go_rx) = sync_channel::<()>(1);
            let arm_ready = ready_tx.clone();
            let arm_join = scope.spawn(move || {
                arm_ready.try_send(()).expect("arm ready");
                arm_go_rx.recv_timeout(WAIT).expect("arm go");
                d_ref.arm_call_wait(r, waker)
            });
            let enq_ready = ready_tx.clone();
            let enq_join = scope.spawn(move || {
                enq_ready.try_send(()).expect("enqueue ready");
                enq_go_rx.recv_timeout(WAIT).expect("enqueue go");
                send(d_ref, s, 0, code).expect("enqueue transaction");
            });
            ready_rx.recv_timeout(WAIT).expect("arm ready signal");
            ready_rx.recv_timeout(WAIT).expect("enqueue ready signal");
            arm_go_tx.try_send(()).expect("arm start");
            enq_go_tx.try_send(()).expect("enqueue start");
            let arm_result = arm_join.join().expect("arm join");
            enq_join.join().expect("enqueue join");
            arm_result.expect("arm result")
        });
        assert!(readable(&d, r));
        chk(&p, usize::from(result.is_some()), 1, Ok(true));
        let (_, sender, got) = txn(take(&d, r));
        assert_eq!((sender, got), (s, code));
        assert_eq!(take(&d, r), None);
        assert!(!readable(&d, r));
    }
}
