//! B36b12-14 acceptance for call readiness waits and looper spawn requests.

use crate::binder::CallEvent::{FailedReply, TransactionComplete};
use crate::binder::{
    BinderCommand, BinderDevice, BinderError, BinderResult, BinderTransaction, CallDelivery,
    CallEvent, CallWait, ConnectionHandle, ProcessIdentity, ThreadHandle, ThreadIdentity,
};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::mpsc::sync_channel;
use std::sync::Arc;
use std::task::{Wake, Waker};
use std::time::Duration;

type Dev = Arc<BinderDevice>;
type Thr = ThreadHandle;
type Ctr = Arc<Counter>;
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

#[derive(Default)]
struct Counter(AtomicUsize);

impl Wake for Counter {
    fn wake(self: Arc<Self>) {
        self.0.fetch_add(1, Ordering::SeqCst);
    }
}

#[derive(Clone, Copy)]
enum ExpectedSpawn {
    None,
    Latched,
    Spawned,
}

fn p(tgid: i32) -> ProcessIdentity {
    ProcessIdentity::new(tgid, 1).unwrap()
}

fn member(d: &BinderDevice, c: ConnectionHandle, tgid: i32, tid: i32) -> Thr {
    d.bind_thread(c, ThreadIdentity::new(tid, 1, p(tgid)).unwrap())
        .unwrap()
}

fn bind(d: &BinderDevice, tgid: i32, tid: i32) -> (ConnectionHandle, Thr) {
    let c = d.open_connection(p(tgid)).unwrap();
    (c, member(d, c, tgid, tid))
}

fn sender(d: &BinderDevice, tgid: i32, tid: i32) -> Thr {
    bind(d, tgid, tid).1
}

fn send(d: &BinderDevice, t: Thr, handle: u32, code: u32) {
    let mut body = PLAIN;
    body.handle = handle;
    body.code = code;
    d.apply_command(t, BinderCommand::Transaction(body))
        .unwrap();
}

fn reply(d: &BinderDevice, t: Thr, code: u32) {
    let command = BinderCommand::Reply(BinderTransaction { code, ..PLAIN });
    d.apply_command(t, command).unwrap();
}

fn local_failed(d: &BinderDevice, t: Thr) {
    send(d, t, u32::MAX, 0);
}

fn delivery(d: &BinderDevice, t: Thr, allow_spawn: bool) -> Option<CallDelivery> {
    d.take_call_delivery(t, allow_spawn).unwrap()
}

fn req(d: &BinderDevice, c: ConnectionHandle) -> bool {
    d.connection_info(c).unwrap().looper_requested
}

fn invalid<T>(result: BinderResult<T>) {
    assert!(matches!(result, Err(BinderError::Invalid)));
}

fn armed(d: &Dev, t: Thr, counter: &Ctr) -> CallWait {
    let waker = Waker::from(counter.clone());
    d.arm_call_wait(t, waker).unwrap().unwrap()
}

fn count(counter: &Ctr) -> usize {
    counter.0.load(Ordering::SeqCst)
}

fn same(states: &[(&Ctr, usize)]) {
    for &(counter, expected) in states {
        assert_eq!(count(counter), expected);
    }
}

fn woken(counter: &Ctr, guard: CallWait) {
    assert_eq!(count(counter), 1);
    drop(guard);
    assert_eq!(count(counter), 1);
}

fn event(d: &Dev, t: Thr, allow_spawn: bool, want: CallEvent, expected: ExpectedSpawn) {
    let got = delivery(d, t, allow_spawn).expect("delivery");
    assert_eq!(got.event, want);
    let actual = (got.spawn_looper, req(d, t.connection()));
    let expected = match expected {
        ExpectedSpawn::None => (false, false),
        ExpectedSpawn::Latched => (false, true),
        ExpectedSpawn::Spawned => (true, true),
    };
    assert_eq!(actual, expected);
}

fn local(d: &Dev, t: Thr, expected: ExpectedSpawn) {
    local_failed(d, t);
    event(d, t, true, FailedReply, expected);
}

fn take_txn(d: &BinderDevice, t: Thr) -> (Thr, u32) {
    let Some(CallEvent::Transaction { sender, code, .. }) = d.take_call_event(t).unwrap() else {
        panic!("expected transaction");
    };
    (sender, code)
}

#[test]
fn delivery_spawn_gate_tracks_allowance_quota_latch_and_exit() {
    let d = Dev::new(BinderDevice::new(0x3f).unwrap());
    let (c, m) = bind(&d, 100, 1);
    d.enter_looper(m).unwrap();
    d.register_context_manager(c, p(100), 0).unwrap();
    assert_eq!(delivery(&d, m, true), None);
    send(&d, sender(&d, 200, 10), 0, 1);
    let got = delivery(&d, m, true).unwrap();
    assert!(matches!(got.event, CallEvent::Transaction { .. }));
    assert!(!got.spawn_looper && !req(&d, c));
    reply(&d, m, 10);
    event(&d, m, true, TransactionComplete, ExpectedSpawn::None);
    d.set_max_threads(c, 2).unwrap();
    send(&d, sender(&d, 201, 11), 0, 2);
    take_txn(&d, m);
    assert!(!req(&d, c));
    reply(&d, m, 20);
    event(&d, m, true, TransactionComplete, ExpectedSpawn::Spawned);
    local(&d, m, ExpectedSpawn::Latched);
    d.register_looper(member(&d, c, 100, 2)).unwrap();
    assert!(!req(&d, c));
    d.set_max_threads(c, 1).unwrap();
    let m2 = member(&d, c, 100, 3);
    d.enter_looper(m2).unwrap();
    local(&d, m2, ExpectedSpawn::None);
    d.set_max_threads(c, 3).unwrap();
    local(&d, member(&d, c, 100, 4), ExpectedSpawn::None);
    local(&d, m2, ExpectedSpawn::Spawned);
    d.apply_command(member(&d, c, 100, 5), BinderCommand::RegisterLooper)
        .unwrap();
    assert!(!req(&d, c));
    d.register_looper(member(&d, c, 100, 6)).unwrap();
    d.set_max_threads(c, 5).unwrap();
    assert!(!req(&d, c));
    assert_eq!(delivery(&d, m2, true), None);
    send(&d, sender(&d, 202, 12), 0, 3);
    let got = delivery(&d, m2, true).unwrap();
    assert!(matches!(got.event, CallEvent::Transaction { .. }));
    assert!(got.spawn_looper && req(&d, c));
    assert_eq!(d.take_call_event(m2).unwrap(), None);
    reply(&d, m2, 30);
    assert_eq!(d.take_call_event(m2).unwrap(), Some(TransactionComplete));
    assert!(req(&d, c));
    d.register_looper(member(&d, c, 100, 7)).unwrap();
    assert!(!req(&d, c));
    assert_eq!(delivery(&d, m2, true), None);
    send(&d, sender(&d, 203, 13), 0, 4);
    let got = delivery(&d, m2, false).unwrap();
    assert!(matches!(got.event, CallEvent::Transaction { .. }));
    assert!(!got.spawn_looper && !req(&d, c));
    reply(&d, m2, 40);
    assert_eq!(d.take_call_event(m2).unwrap(), Some(TransactionComplete));
}

#[test]
fn latch_is_isolated_per_connection_and_reopen_resets() {
    let d = Dev::new(BinderDevice::new(0x3f).unwrap());
    let (c, m) = bind(&d, 100, 1);
    d.enter_looper(m).unwrap();
    d.set_max_threads(c, 1).unwrap();
    local(&d, m, ExpectedSpawn::Spawned);
    let blocker = member(&d, c, 100, 2);
    d.set_max_threads(c, 0).unwrap();
    invalid(d.register_looper(blocker));
    d.set_max_threads(c, 2).unwrap();
    d.enter_looper(member(&d, c, 100, 3)).unwrap();
    d.exit_looper(m).unwrap();
    d.retire_thread(m).unwrap();
    assert!(req(&d, c));
    d.register_looper(blocker).unwrap();
    assert!(!req(&d, c));
    let c2 = d.open_connection(p(200)).unwrap();
    let b = member(&d, c2, 200, 4);
    d.enter_looper(b).unwrap();
    d.set_max_threads(c2, 1).unwrap();
    local(&d, b, ExpectedSpawn::Spawned);
    assert!(req(&d, c2) && !req(&d, c));
    d.close_connection(c2).unwrap();
    let r = d.open_connection(p(200)).unwrap();
    let a = member(&d, r, 200, 5);
    d.enter_looper(a).unwrap();
    d.set_max_threads(r, 1).unwrap();
    assert!(!req(&d, r));
    local(&d, a, ExpectedSpawn::Spawned);
}

#[test]
fn armed_waiter_eligibility_gates_wakes_and_spawn_requests() {
    let d = Dev::new(BinderDevice::new(0x3f).unwrap());
    let c = d.open_connection(p(100)).unwrap();
    d.register_context_manager(c, p(100), 7).unwrap();
    d.set_max_threads(c, 4).unwrap();
    let r = member(&d, c, 100, 1);
    let w = member(&d, c, 100, 2);
    let framed = member(&d, c, 100, 3);
    let nl = member(&d, c, 100, 4);
    for t in [r, w, framed] {
        d.enter_looper(t).unwrap();
    }
    let pr = Ctr::new(Counter::default());
    let pw = Ctr::new(Counter::default());
    let pn = Ctr::new(Counter::default());
    let gr = armed(&d, r, &pr);
    let gw = armed(&d, w, &pw);
    let gn = armed(&d, nl, &pn);
    send(&d, sender(&d, 201, 10), 0, 1);
    same(&[(&pw, 1), (&pr, 1), (&pn, 0)]);
    assert!(d.call_readable(w).unwrap() && d.call_readable(r).unwrap());
    take_txn(&d, w);
    reply(&d, w, 2);
    let ev = d.take_call_event(w).unwrap();
    assert_eq!(ev, Some(TransactionComplete));
    local(&d, nl, ExpectedSpawn::None);
    same(&[(&pw, 1), (&pr, 1), (&pn, 1)]);
    drop((gw, gr, gn));
    let pw2 = Ctr::new(Counter::default());
    let gw2 = armed(&d, w, &pw2);
    local(&d, r, ExpectedSpawn::None);
    drop(gw2);
    assert_eq!(count(&pw2), 0);
    local(&d, r, ExpectedSpawn::Spawned);
    d.register_looper(member(&d, c, 100, 5)).unwrap();
    send(&d, sender(&d, 202, 11), 0, 2);
    take_txn(&d, framed);
    let pf = Ctr::new(Counter::default());
    let gf = armed(&d, framed, &pf);
    send(&d, sender(&d, 203, 12), 0, 3);
    assert_eq!(count(&pf), 0);
    local(&d, r, ExpectedSpawn::Spawned);
    d.register_looper(member(&d, c, 100, 6)).unwrap();
    assert!(!req(&d, c));
    let pn3 = Ctr::new(Counter::default());
    let _gn3 = armed(&d, nl, &pn3);
    local(&d, r, ExpectedSpawn::Spawned);
    local_failed(&d, framed);
    woken(&pf, gf);
}

#[test]
fn looper_transitions_update_waiting_member_eligibility() {
    let d = Dev::new(BinderDevice::new(0x3f).unwrap());
    let c = d.open_connection(p(100)).unwrap();
    d.register_context_manager(c, p(100), 9).unwrap();
    d.set_max_threads(c, 2).unwrap();
    let nl = member(&d, c, 100, 1);
    let en = Ctr::new(Counter::default());
    let guard = armed(&d, nl, &en);
    send(&d, sender(&d, 200, 10), 0, 1);
    assert_eq!(count(&en), 0);
    d.enter_looper(nl).unwrap();
    woken(&en, guard);
    take_txn(&d, nl);
    let nr = member(&d, c, 100, 2);
    let rg = Ctr::new(Counter::default());
    let guard = armed(&d, nr, &rg);
    send(&d, sender(&d, 201, 11), 0, 3);
    assert_eq!(count(&rg), 0);
    d.register_looper(nr).unwrap();
    woken(&rg, guard);
    take_txn(&d, nr);
    let x = member(&d, c, 100, 3);
    d.enter_looper(x).unwrap();
    assert!(!d.call_readable(x).unwrap());
    let lx = Ctr::new(Counter::default());
    let guard = armed(&d, x, &lx);
    d.exit_looper(x).unwrap();
    let s4 = sender(&d, 202, 12);
    send(&d, s4, 0, 4);
    assert!(!d.call_readable(x).unwrap());
    assert_eq!(count(&lx), 0);
    local_failed(&d, x);
    woken(&lx, guard);
    assert_eq!(d.take_call_event(x).unwrap(), Some(FailedReply));
    assert!(!d.call_readable(x).unwrap());
    let lx2 = Ctr::new(Counter::default());
    let guard = armed(&d, x, &lx2);
    assert_eq!(count(&lx2), 0);
    d.enter_looper(x).unwrap();
    woken(&lx2, guard);
    assert_eq!(take_txn(&d, x), (s4, 4));
}

#[test]
fn concurrent_local_takes_request_a_single_looper() {
    let d = Dev::new(BinderDevice::new(0x3f).unwrap());
    let c = d.open_connection(p(100)).unwrap();
    d.register_context_manager(c, p(100), 5).unwrap();
    d.set_max_threads(c, 2).unwrap();
    let t1 = member(&d, c, 100, 1);
    let t2 = member(&d, c, 100, 2);
    d.enter_looper(t1).unwrap();
    d.enter_looper(t2).unwrap();
    send(&d, sender(&d, 200, 10), 0, 1);
    take_txn(&d, t1);
    reply(&d, t1, 2);
    local_failed(&d, t2);
    let [a, b] = race_take(&d, [t1, t2]);
    assert_eq!(a.event, TransactionComplete);
    assert_eq!(b.event, FailedReply);
    assert_ne!(a.spawn_looper, b.spawn_looper);
    assert!(req(&d, c));
}

fn race_take(d: &BinderDevice, ts: [Thr; 2]) -> [CallDelivery; 2] {
    std::thread::scope(|scope| {
        let [ta, tb] = ts;
        let (ready_tx, ready_rx) = sync_channel::<()>(2);
        let (go_a_tx, go_a_rx) = sync_channel::<()>(1);
        let (go_b_tx, go_b_rx) = sync_channel::<()>(1);
        let ready_a = ready_tx.clone();
        let ja = scope.spawn(move || {
            ready_a.try_send(()).expect("a ready");
            go_a_rx.recv_timeout(WAIT).expect("a go");
            d.take_call_delivery(ta, true).unwrap().expect("a event")
        });
        let jb = scope.spawn(move || {
            ready_tx.try_send(()).expect("b ready");
            go_b_rx.recv_timeout(WAIT).expect("b go");
            d.take_call_delivery(tb, true).unwrap().expect("b event")
        });
        ready_rx.recv_timeout(WAIT).expect("a ready signal");
        ready_rx.recv_timeout(WAIT).expect("b ready signal");
        go_a_tx.try_send(()).expect("start a");
        drop(go_a_tx);
        go_b_tx.try_send(()).expect("start b");
        drop(go_b_tx);
        [ja.join().expect("a join"), jb.join().expect("b join")]
    })
}
