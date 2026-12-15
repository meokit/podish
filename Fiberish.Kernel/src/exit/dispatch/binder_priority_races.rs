//! B34f-h lifecycle and race acceptance for controlled Binder priority donation.

use crate::binder::{
    BinderCommand, BinderDevice, BinderError, BinderResult, BinderTransaction, CallDelivery,
    CallEvent, CallPollTarget, ConnectionHandle, ProcessIdentity, ThreadHandle, ThreadIdentity,
};
use crate::resident::{
    DispatchBinder, DispatchGroup, DispatchSession, DispatchTask, Disposition, ReadySpec, RunTicket,
};
use std::sync::atomic::{AtomicI64, AtomicUsize, Ordering};
use std::sync::mpsc;
use std::sync::{Arc, Mutex};
use std::task::{Wake, Waker};
use std::thread;
use std::time::Duration;

const WAIT: Duration = Duration::from_secs(5);
fn tx(handle: u32, code: u32) -> BinderTransaction {
    BinderTransaction {
        handle,
        code,
        flags: 0,
        data_size: 0,
        offsets_size: 0,
        data_address: 0,
        offsets_address: 0,
        buffers_size: None,
    }
}

fn spec(lane: u32, rank: i32) -> ReadySpec {
    ReadySpec {
        allowed: 1 << lane,
        rank,
        since: 0,
        order: 0,
    }
}

fn run1(session: &DispatchSession, lane: u32, f: impl FnMut(RunTicket) -> Disposition) {
    assert_eq!(session.run_ready(lane, 1, || 0, f), 1);
}

fn on_run<T>(session: &DispatchSession, lane: u32, mut f: impl FnMut(RunTicket) -> T) -> T {
    let mut out = None;
    run1(session, lane, |run| {
        out = Some(f(run));
        Disposition::Requeue
    });
    out.unwrap()
}

fn bad_tx(code: u32) -> BinderTransaction {
    let mut body = tx(0, code);
    body.data_size = 1;
    body
}

fn open_member(
    device: &BinderDevice,
    owner: ProcessIdentity,
    tid: i32,
    epoch: u64,
) -> ThreadHandle {
    let conn = device.open_connection(owner).unwrap();
    let ident = ThreadIdentity::new(tid, epoch, owner).unwrap();
    device.bind_thread(conn, ident).unwrap()
}

fn new_binder(session: &DispatchSession, minor: u32) -> DispatchBinder {
    session
        .create_binder(minor, Arc::new(AtomicI64::new(0)))
        .unwrap()
}

fn run_fields(run: RunTicket) -> (i32, u64, u64, u32, u64) {
    (
        run.tid(),
        run.epoch(),
        run.engine(),
        run.lane(),
        run.generation(),
    )
}

fn expect_txn(event: CallEvent, sender: ThreadHandle, code: u32) {
    match event {
        CallEvent::Transaction {
            sender: s, code: c, ..
        } => assert_eq!((s, c), (sender, code)),
        other => panic!("unexpected event: {other:?}"),
    }
}

fn expect_reply(event: CallEvent, code: u32) {
    match event {
        CallEvent::Reply { code: c, .. } => assert_eq!(c, code),
        other => panic!("unexpected event: {other:?}"),
    }
}

struct Pair {
    session: DispatchSession,
    group: DispatchGroup,
    binder: DispatchBinder,
    sender: Arc<DispatchTask>,
    receiver: Arc<DispatchTask>,
    sender_thread: ThreadHandle,
    receiver_thread: ThreadHandle,
    stale_sender: RunTicket,
    stale_receiver: RunTicket,
}

impl Pair {
    fn new(tgid: i32) -> Self {
        let session = DispatchSession::default();
        let group = session.create_group(tgid).unwrap();
        let owner = group.binder_identity();
        let clock = Arc::new(AtomicI64::new(0));
        let binder = session.create_binder(0x3f, clock).unwrap();
        let device = binder.device();
        let receiver_conn = device.open_connection(owner).unwrap();
        device
            .register_context_manager(receiver_conn, owner, 1)
            .unwrap();
        let sender_conn = device.open_connection(owner).unwrap();
        let sender = Arc::new(group.admit(101, 1, spec(0, 90)).unwrap());
        let receiver = Arc::new(group.admit(102, 2, spec(1, 10)).unwrap());
        let bind = |lane: u32, conn: ConnectionHandle| {
            let mut out = None;
            run1(&session, lane, |run| {
                let ident = ThreadIdentity::new(run.tid(), run.epoch(), owner).unwrap();
                let thread = device.bind_thread(conn, ident).unwrap();
                if lane == 1 {
                    device.enter_looper(thread).unwrap();
                }
                out = Some((thread, run));
                Disposition::Requeue
            });
            out.unwrap()
        };
        let (receiver_thread, stale_receiver) = bind(1, receiver_conn);
        let (sender_thread, stale_sender) = bind(0, sender_conn);
        Self {
            session,
            group,
            binder,
            sender,
            receiver,
            sender_thread,
            receiver_thread,
            stale_sender,
            stale_receiver,
        }
    }

    fn ident(&self, thread: ThreadHandle) -> ThreadIdentity {
        let owner = self.group.binder_identity();
        ThreadIdentity::new(thread.tid(), thread.epoch(), owner).unwrap()
    }

    fn dev(&self) -> &Arc<BinderDevice> {
        self.binder.device()
    }

    fn ranks(&self, sender: i32, receiver: i32) {
        let got = (self.sender.effective_rank(), self.receiver.effective_rank());
        assert_eq!(got, (Some(sender), Some(receiver)));
    }

    fn consume(&self, thread: ThreadHandle) {
        let event = self.dev().take_call_event(thread).unwrap();
        assert_eq!(event, Some(CallEvent::TransactionComplete));
    }

    fn send(&self, code: u32) {
        on_run(&self.session, 0, |run| {
            self.binder
                .send_call(run, self.sender_thread, tx(0, code))
                .unwrap();
            self.consume(self.sender_thread);
        });
    }

    fn take(&self, allow_spawn: bool) -> Option<CallDelivery> {
        on_run(&self.session, 1, |run| {
            self.binder
                .take_call_delivery(run, self.receiver_thread, allow_spawn)
                .unwrap()
        })
    }

    fn reply(&self, code: u32) {
        let command = BinderCommand::Reply(tx(0, code));
        self.dev()
            .apply_command(self.receiver_thread, command)
            .unwrap();
    }

    fn edge(&self, code: u32) -> CallEvent {
        self.send(code);
        let event = self.take(false).expect("queued transaction").event;
        assert_eq!(self.receiver.effective_rank(), Some(90));
        event
    }
}

struct ProbeState {
    wakes: AtomicUsize,
    drops: AtomicUsize,
    seen: Mutex<Vec<(Option<i32>, BinderResult<u16>)>>,
}

struct Probe {
    state: Arc<ProbeState>,
    task: Arc<DispatchTask>,
    device: Arc<BinderDevice>,
    thread: ThreadHandle,
}

impl Probe {
    fn recheck(&self) {
        let rank = self.task.effective_rank();
        let poll = self
            .device
            .poll_calls(CallPollTarget::Member(self.thread), 1);
        self.state.seen.lock().unwrap().push((rank, poll));
    }
}

impl Wake for Probe {
    fn wake(self: Arc<Self>) {
        self.wake_by_ref();
    }
    fn wake_by_ref(self: &Arc<Self>) {
        self.state.wakes.fetch_add(1, Ordering::SeqCst);
        self.recheck();
    }
}

impl Drop for Probe {
    fn drop(&mut self) {
        self.state.drops.fetch_add(1, Ordering::SeqCst);
        self.recheck();
    }
}

fn probe_waker(
    task: Arc<DispatchTask>,
    device: Arc<BinderDevice>,
    thread: ThreadHandle,
) -> (Arc<ProbeState>, Waker) {
    let state = Arc::new(ProbeState {
        wakes: AtomicUsize::new(0),
        drops: AtomicUsize::new(0),
        seen: Mutex::new(Vec::new()),
    });
    let probe = Probe {
        state: Arc::clone(&state),
        task,
        device,
        thread,
    };
    (state, Waker::from(Arc::new(probe)))
}

fn assert_probe(state: &ProbeState, expected: (Option<i32>, BinderResult<u16>)) {
    assert_eq!(state.wakes.load(Ordering::SeqCst), 1);
    assert_eq!(state.drops.load(Ordering::SeqCst), 1);
    assert_eq!(*state.seen.lock().unwrap(), vec![expected, expected]);
}

fn race<A: Send, B: Send>(
    first: impl FnOnce() -> A + Send,
    second: impl FnOnce() -> B + Send,
) -> (A, B) {
    thread::scope(|scope| {
        let (ready_tx, ready_rx) = mpsc::sync_channel::<()>(2);
        let (first_tx, first_rx) = mpsc::sync_channel::<()>(1);
        let (second_tx, second_rx) = mpsc::sync_channel::<()>(1);
        let first_ready = ready_tx.clone();
        let first_handle = scope.spawn(move || {
            first_ready.try_send(()).expect("first ready");
            first_rx.recv_timeout(WAIT).expect("first go");
            first()
        });
        let second_ready = ready_tx.clone();
        let second_handle = scope.spawn(move || {
            second_ready.try_send(()).expect("second ready");
            second_rx.recv_timeout(WAIT).expect("second go");
            second()
        });
        drop(ready_tx);
        ready_rx.recv_timeout(WAIT).expect("first ready");
        ready_rx.recv_timeout(WAIT).expect("second ready");
        first_tx.try_send(()).expect("release first");
        second_tx.try_send(()).expect("release second");
        drop((ready_rx, first_tx, second_tx));
        (
            first_handle.join().expect("first worker"),
            second_handle.join().expect("second worker"),
        )
    })
}

#[test]
fn validation_rejects_invalid_identity_and_does_not_touch_queue() {
    let p = Pair::new(500);
    let foreign = Pair::new(500);
    let d = p.dev();
    let b = &p.binder;
    let owner = p.group.binder_identity();
    let (st, se) = (p.sender_thread.tid(), p.sender_thread.epoch());
    let (rt, re) = (p.receiver_thread.tid(), p.receiver_thread.epoch());
    d.set_max_threads(p.receiver_thread.connection(), 1)
        .unwrap();
    let gone_session = DispatchSession::default();
    let gone_binder = new_binder(&gone_session, 0x42);
    let gone_owner = ProcessIdentity::new(700, 1).unwrap();
    let gone_thread = open_member(gone_binder.device(), gone_owner, 1, 1);
    drop(gone_session);
    let other = new_binder(&p.session, 0x40);
    let foreign_sender = open_member(other.device(), owner, st, se);
    let foreign_receiver = open_member(other.device(), owner, rt, re);
    let other_tgid = ProcessIdentity::new(owner.tgid() + 1, owner.epoch()).unwrap();
    let other_epoch = ProcessIdentity::new(owner.tgid(), owner.epoch() + 1).unwrap();
    let wrong_tid = open_member(d, owner, st + 1, se);
    let wrong_tgid = open_member(d, other_tgid, st, se);
    let stale_member = open_member(d, owner, st, se);
    d.retire_thread(stale_member).unwrap();
    let closed_sender = open_member(d, owner, st, se);
    d.close_connection(closed_sender.connection()).unwrap();
    let wrong_receiver_tid = open_member(d, owner, rt + 1, re);
    let wrong_receiver_group = open_member(d, other_epoch, rt, re);
    let stale_receiver = open_member(d, owner, rt, re);
    d.retire_thread(stale_receiver).unwrap();
    let closed_receiver = open_member(d, owner, rt, re);
    d.close_connection(closed_receiver.connection()).unwrap();
    on_run(&p.session, 0, |p_send| {
        on_run(&foreign.session, 0, |foreign_send| {
            assert_eq!(run_fields(foreign_send), run_fields(p_send));
            assert_eq!(
                b.send_call(foreign_send, p.sender_thread, tx(0, 1)),
                Err(-22)
            );
        });
        let rejects = [
            b.send_call(p.stale_sender, p.sender_thread, tx(0, 1)),
            b.send_call(p_send, wrong_tid, tx(0, 1)),
            b.send_call(p_send, wrong_tgid, tx(0, 1)),
            b.send_call(p_send, stale_member, tx(0, 1)),
            gone_binder.send_call(p_send, gone_thread, tx(0, 1)),
        ];
        for result in rejects {
            assert_eq!(result, Err(-22));
        }
        assert_eq!(b.send_call(p_send, foreign_sender, tx(0, 1)), Err(-1));
        assert_eq!(b.send_call(p_send, closed_sender, tx(0, 1)), Err(-1));
        let bad = bad_tx(1);
        assert_eq!(b.send_call(p_send, p.sender_thread, bad), Err(-95));
        assert_eq!(
            d.apply_command(p.sender_thread, BinderCommand::Transaction(bad)),
            Err(BinderError::Unsupported)
        );
        assert_eq!(
            d.poll_calls(CallPollTarget::Member(p.receiver_thread), 1),
            Ok(0)
        );
        assert_eq!(d.call_readable(p.receiver_thread), Ok(false));
        assert!(
            !d.connection_info(p.receiver_thread.connection())
                .unwrap()
                .looper_requested
        );
        b.send_call(p_send, p.sender_thread, tx(0, 77)).unwrap();
        p.consume(p.sender_thread);
    });
    on_run(&p.session, 1, |p_take| {
        on_run(&foreign.session, 1, |foreign_take| {
            assert_eq!(run_fields(foreign_take), run_fields(p_take));
            assert_eq!(
                b.take_call_delivery(foreign_take, p.receiver_thread, true),
                Err(-22)
            );
            assert_eq!(
                d.poll_calls(CallPollTarget::Member(p.receiver_thread), 1),
                Ok(1)
            );
            assert!(
                !d.connection_info(p.receiver_thread.connection())
                    .unwrap()
                    .looper_requested
            );
        });
        let rejects = [
            b.take_call_delivery(p.stale_receiver, p.receiver_thread, true),
            b.take_call_delivery(p_take, wrong_receiver_tid, true),
            b.take_call_delivery(p_take, wrong_receiver_group, true),
            b.take_call_delivery(p_take, stale_receiver, true),
            gone_binder.take_call_delivery(p_take, gone_thread, true),
        ];
        for result in rejects {
            assert_eq!(result, Err(-22));
        }
        assert_eq!(
            b.take_call_delivery(p_take, foreign_receiver, true),
            Err(-1)
        );
        assert_eq!(b.take_call_delivery(p_take, closed_receiver, true), Err(-1));
        assert_eq!(
            d.poll_calls(CallPollTarget::Member(p.receiver_thread), 1),
            Ok(1)
        );
        assert!(
            !d.connection_info(p.receiver_thread.connection())
                .unwrap()
                .looper_requested
        );
        let delivery = b
            .take_call_delivery(p_take, p.receiver_thread, true)
            .unwrap()
            .expect("queued transaction");
        assert!(delivery.spawn_looper);
        expect_txn(delivery.event, p.sender_thread, 77);
        assert_eq!(p.receiver.effective_rank(), Some(90));
    });
    assert!(p.group.close());
    assert!(foreign.group.close());
}

#[test]
fn controlled_delivery_donates_before_return_and_reply_withdraws_before_wake() {
    let p = Pair::new(600);
    let d = Arc::clone(p.dev());
    let (send_state, send_waker) =
        probe_waker(Arc::clone(&p.receiver), Arc::clone(&d), p.receiver_thread);
    let send_guard = d
        .arm_call_wait(p.receiver_thread, send_waker)
        .unwrap()
        .expect("receiver wait");
    p.send(7);
    p.ranks(90, 10);
    assert_probe(&send_state, (Some(10), Ok(1)));
    drop(send_guard);
    let (event, rank) = on_run(&p.session, 1, |run| {
        let event = p
            .binder
            .take_call_delivery(run, p.receiver_thread, false)
            .unwrap();
        (event, p.receiver.effective_rank())
    });
    assert_eq!(rank, Some(90));
    expect_txn(event.unwrap().event, p.sender_thread, 7);
    let failed = bad_tx(30);
    assert_eq!(
        d.apply_command(p.receiver_thread, BinderCommand::Reply(failed)),
        Err(BinderError::Unsupported)
    );
    p.ranks(90, 90);
    let (reply_state, reply_waker) =
        probe_waker(Arc::clone(&p.receiver), Arc::clone(&d), p.sender_thread);
    let reply_guard = d
        .arm_call_wait(p.sender_thread, reply_waker)
        .unwrap()
        .expect("sender wait");
    p.reply(31);
    p.ranks(90, 10);
    assert_probe(&reply_state, (Some(10), Ok(1)));
    drop(reply_guard);
    expect_reply(
        d.take_call_event(p.sender_thread).unwrap().expect("reply"),
        31,
    );
}

#[test]
fn raw_lifecycle_cuts_and_failed_close_withdraw_exact_edges() {
    for sender_endpoint in [true, false] {
        for cut in 0..3 {
            let p = Pair::new(800);
            let d = p.dev();
            p.edge(2);
            let (conn, ident, thread) = if sender_endpoint {
                (
                    p.sender_thread.connection(),
                    p.ident(p.sender_thread),
                    p.sender_thread,
                )
            } else {
                (
                    p.receiver_thread.connection(),
                    p.ident(p.receiver_thread),
                    p.receiver_thread,
                )
            };
            match cut {
                0 => d.exit_thread(conn, ident).unwrap(),
                1 => d.retire_thread(thread).unwrap(),
                _ => d.close_connection(conn).unwrap(),
            }
            p.ranks(90, 10);
            if sender_endpoint {
                assert_eq!(d.thread_info(p.receiver_thread).unwrap().frame_depth, 1);
            }
            assert!(p.group.close());
        }
    }
    let p = Pair::new(810);
    let d = p.dev();
    p.edge(3);
    let unrelated = open_member(d, p.group.binder_identity(), 900, 1);
    assert_eq!(d.close_connection(unrelated.connection()), Ok(()));
    assert_eq!(
        d.close_connection(unrelated.connection()),
        Err(BinderError::PermissionDenied)
    );
    p.ranks(90, 90);
    let duplicate = p.sender.donate_priority_to(p.receiver.as_ref()).unwrap();
    p.ranks(90, 90);
    p.reply(4);
    p.ranks(90, 90);
    drop(duplicate);
    p.ranks(90, 10);
    let p = Pair::new(820);
    p.edge(5);
    run1(&p.session, 1, |_| Disposition::Park);
    p.ranks(90, 90);
    assert!(p.receiver.wake(1));
    run1(&p.session, 1, |_| {
        assert_eq!(p.receiver.effective_rank(), Some(90));
        p.reply(6);
        assert_eq!(p.receiver.effective_rank(), Some(10));
        Disposition::Exit
    });
    assert!(p.group.close());
}

#[test]
fn closed_stale_reused_and_self_sources_keep_delivery_without_donation() {
    for replace in [false, true] {
        let p = Pair::new(830);
        p.send(7);
        assert!(p.sender.close());
        if replace {
            let replacement = p.group.admit(101, 7, spec(0, 99)).unwrap();
            assert_eq!(replacement.effective_rank(), Some(99));
        }
        let delivery = p.take(false).expect("delivery preserved");
        expect_txn(delivery.event, p.sender_thread, 7);
        assert_eq!(p.receiver.effective_rank(), Some(10));
        assert!(p.group.close());
    }
    let p = Pair::new(831);
    let d = p.dev();
    let (sender_ident, sender_conn) = (p.ident(p.sender_thread), p.sender_thread.connection());
    p.edge(8);
    d.exit_thread(sender_conn, sender_ident).unwrap();
    p.ranks(90, 10);
    assert_eq!(d.thread_info(p.receiver_thread).unwrap().frame_depth, 1);
    let rebound = d.bind_thread(sender_conn, sender_ident).unwrap();
    assert_ne!(rebound, p.sender_thread);
    assert_eq!(d.thread_info(rebound).unwrap().frame_depth, 0);
    p.ranks(90, 10);
    p.reply(9);
    p.ranks(90, 10);
    assert_eq!(d.take_call_event(rebound).unwrap(), None);
    assert_eq!(d.call_readable(rebound), Ok(false));
    assert_eq!(
        d.take_call_event(p.receiver_thread).unwrap(),
        Some(CallEvent::DeadReply)
    );
    assert_eq!(d.thread_info(p.receiver_thread).unwrap().frame_depth, 0);
    assert_eq!(d.thread_info(rebound).unwrap().frame_depth, 0);
    assert!(p.group.close());
    let p = Pair::new(832);
    let d = p.dev();
    let sender_ident = p.ident(p.sender_thread);
    let receive = d
        .bind_thread(p.receiver_thread.connection(), sender_ident)
        .unwrap();
    d.enter_looper(receive).unwrap();
    run1(&p.session, 0, |run| {
        p.binder.send_call(run, p.sender_thread, tx(0, 21)).unwrap();
        p.consume(p.sender_thread);
        let delivery = p.binder.take_call_delivery(run, receive, false).unwrap();
        expect_txn(delivery.expect("self delivery").event, p.sender_thread, 21);
        assert_eq!(p.sender.effective_rank(), Some(90));
        Disposition::Exit
    });
    assert!(p.group.close());
}

#[test]
fn dropping_capability_revokes_only_its_donations() {
    let p = Pair::new(840);
    let d = p.dev();
    p.edge(1);
    let raw = Arc::clone(d);
    let owner = p.group.binder_identity();
    let probe_thread = open_member(&raw, owner, 950, 1);
    let probe_conn = probe_thread.connection();
    raw.enter_looper(probe_thread).unwrap();
    let node = raw.export_node(probe_conn, 0x9000, 0x9055, 0).unwrap();
    let trigger = open_member(&raw, owner, 951, 1);
    let handle = raw
        .acquire_handle(trigger.connection(), node, true)
        .unwrap();
    let (probe_state, probe_waker) =
        probe_waker(Arc::clone(&p.receiver), Arc::clone(&raw), probe_thread);
    let _probe_guard = raw
        .arm_call_wait(probe_thread, probe_waker)
        .unwrap()
        .expect("probe wait");
    let task_three = p.group.admit(103, 5, spec(3, 70)).unwrap();
    let manual = task_three.donate_priority_to(p.receiver.as_ref()).unwrap();
    let binder_two = new_binder(&p.session, 0x40);
    let device_two = binder_two.device();
    let receiver_conn_two = device_two.open_connection(owner).unwrap();
    device_two
        .register_context_manager(receiver_conn_two, owner, 1)
        .unwrap();
    let receiver_ident = p.ident(p.receiver_thread);
    let receiver_thread_two = device_two
        .bind_thread(receiver_conn_two, receiver_ident)
        .unwrap();
    device_two.enter_looper(receiver_thread_two).unwrap();
    let group_two = p.session.create_group(841).unwrap();
    let _task_two = group_two.admit(201, 6, spec(2, 60)).unwrap();
    let sender_conn_two = device_two
        .open_connection(group_two.binder_identity())
        .unwrap();
    on_run(&p.session, 2, |run| {
        let ident =
            ThreadIdentity::new(run.tid(), run.epoch(), group_two.binder_identity()).unwrap();
        let thread = device_two.bind_thread(sender_conn_two, ident).unwrap();
        binder_two.send_call(run, thread, tx(0, 2)).unwrap();
        assert_eq!(
            device_two.take_call_event(thread).unwrap(),
            Some(CallEvent::TransactionComplete)
        );
    });
    let delivery_two = on_run(&p.session, 1, |run| {
        binder_two
            .take_call_delivery(run, receiver_thread_two, false)
            .unwrap()
    });
    assert!(matches!(
        delivery_two.unwrap().event,
        CallEvent::Transaction { .. }
    ));
    p.ranks(90, 90);
    let Pair { binder, .. } = p;
    drop(binder);
    assert_eq!(p.receiver.effective_rank(), Some(70));
    assert_eq!(probe_state.wakes.load(Ordering::SeqCst), 0);
    assert!(raw.connection_info(probe_conn).is_ok());
    raw.apply_command(trigger, BinderCommand::Transaction(tx(handle, 3)))
        .unwrap();
    assert_probe(&probe_state, (Some(70), Ok(1)));
    raw.apply_command(p.receiver_thread, BinderCommand::Reply(tx(0, 33)))
        .unwrap();
    expect_reply(
        raw.take_call_event(p.sender_thread)
            .unwrap()
            .expect("reply"),
        33,
    );
    drop(manual);
    assert_eq!(p.receiver.effective_rank(), Some(60));
    device_two
        .apply_command(receiver_thread_two, BinderCommand::Reply(tx(0, 34)))
        .unwrap();
    assert_eq!(p.receiver.effective_rank(), Some(10));
    assert!(p.group.close() && group_two.close());
}

#[test]
fn reply_versus_receiver_retire_has_legal_outcomes_without_leak() {
    let p = Pair::new(860);
    let d = Arc::clone(p.dev());
    let call = match p.edge(55) {
        CallEvent::Transaction { call, sender, code } => {
            assert_eq!((sender, code), (p.sender_thread, 55));
            call
        }
        other => panic!("unexpected event: {other:?}"),
    };
    let task_three = p.group.admit(103, 5, spec(3, 70)).unwrap();
    let manual = task_three.donate_priority_to(p.receiver.as_ref()).unwrap();
    p.ranks(90, 90);
    let receiver_thread = p.receiver_thread;
    let (reply, retire) = race(
        || d.apply_command(receiver_thread, BinderCommand::Reply(tx(0, 56))),
        || d.retire_thread(receiver_thread),
    );
    assert_eq!(retire, Ok(()));
    assert!(matches!(reply, Ok(()) | Err(BinderError::Invalid)));
    assert_eq!(p.receiver.effective_rank(), Some(70));
    match d.take_call_event(p.sender_thread).unwrap() {
        Some(CallEvent::Reply { call: c, code }) => {
            assert_eq!(reply, Ok(()));
            assert_eq!((c, code), (call, 56));
        }
        Some(CallEvent::DeadReply) => assert_eq!(reply, Err(BinderError::Invalid)),
        other => panic!("unexpected event: {other:?}"),
    }
    assert_eq!(d.take_call_event(p.sender_thread).unwrap(), None);
    assert_eq!(d.thread_info(p.sender_thread).unwrap().frame_depth, 0);
    assert!(d.thread_info(p.receiver_thread).is_err());
    drop(manual);
    p.ranks(90, 10);
    assert!(p.group.close());
}
