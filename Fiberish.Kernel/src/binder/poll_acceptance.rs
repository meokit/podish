//! B36b23-25 acceptance for call-poll readiness semantics.

use crate::binder::CallEvent::{FailedReply, OneWay, Reply, Transaction, TransactionComplete};
use crate::binder::CallPollTarget::{Connection as PollConnection, Member as PollMember};
use crate::binder::*;
use std::sync::atomic::{AtomicUsize, Ordering::SeqCst};
use std::sync::Arc;
use std::task::{Wake, Waker};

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

#[derive(Default)]
struct WakeCounter {
    wakes: AtomicUsize,
}

type Peer = (ConnectionHandle, ThreadHandle);
type Probe = Arc<WakeCounter>;

struct ArmedPoll {
    probe: Probe,
    guard: CallPollWait,
}

impl WakeCounter {
    fn waker(self: &Probe) -> Waker {
        Waker::from(Arc::clone(self))
    }

    fn count(&self) -> usize {
        self.wakes.load(SeqCst)
    }
}

impl Wake for WakeCounter {
    fn wake(self: Arc<Self>) {
        self.wakes.fetch_add(1, SeqCst);
    }
}

impl ArmedPoll {
    fn expect(&self, expected: usize) {
        assert_eq!(self.probe.count(), expected);
    }

    fn canceled(self, expected: usize) {
        assert_eq!(self.probe.count(), expected);
        drop(self.guard);
        assert_eq!(self.probe.count(), expected);
    }
}

fn new_device() -> Arc<BinderDevice> {
    Arc::new(BinderDevice::new(0x3f).unwrap())
}

fn owner(tgid: i32) -> ProcessIdentity {
    ProcessIdentity::new(tgid, 1).unwrap()
}

fn bind(
    device: &BinderDevice,
    connection: ConnectionHandle,
    tgid: i32,
    tid: i32,
    looper: bool,
) -> ThreadHandle {
    let identity = ThreadIdentity::new(tid, 1, owner(tgid)).unwrap();
    let thread = device.bind_thread(connection, identity).unwrap();
    if looper {
        device.enter_looper(thread).unwrap();
    }
    thread
}

fn peer(device: &BinderDevice, tgid: i32, tid: i32, looper: bool) -> Peer {
    let connection = device.open_connection(owner(tgid)).unwrap();
    (connection, bind(device, connection, tgid, tid, looper))
}

fn apply(device: &BinderDevice, thread: ThreadHandle, command: BinderCommand) {
    device.apply_command(thread, command).unwrap();
}

fn send(device: &BinderDevice, thread: ThreadHandle, handle: u32, code: u32) {
    let mut transaction = PLAIN;
    transaction.handle = handle;
    transaction.code = code;
    apply(device, thread, BinderCommand::Transaction(transaction));
}

fn reply(device: &BinderDevice, thread: ThreadHandle, code: u32) {
    let transaction = BinderTransaction { code, ..PLAIN };
    apply(device, thread, BinderCommand::Reply(transaction));
}

fn export_node(device: &BinderDevice, connection: ConnectionHandle, pointer: u64) -> NodeId {
    let node = device.export_node(connection, pointer, pointer ^ 0x55, 0);
    node.unwrap()
}

fn acquire_handle(device: &BinderDevice, connection: ConnectionHandle, node: NodeId) -> u32 {
    device.acquire_handle(connection, node, true).unwrap()
}

fn armed(device: &Arc<BinderDevice>, target: CallPollTarget) -> ArmedPoll {
    let probe: Probe = Arc::default();
    let result = device.arm_call_poll(target, POLLIN, probe.waker());
    let guard = result.unwrap().expect("poll should arm");
    ArmedPoll { probe, guard }
}

fn expect_poll(device: &BinderDevice, target: CallPollTarget, events: u16, expected: u16) {
    assert_eq!(device.poll_calls(target, events), Ok(expected));
}

fn expect_event(device: &BinderDevice, thread: ThreadHandle, expected: CallEvent) {
    assert_eq!(device.take_call_event(thread).unwrap(), Some(expected));
}

fn expect_empty(device: &BinderDevice, thread: ThreadHandle) {
    assert_eq!(device.take_call_event(thread).unwrap(), None);
}

fn transaction(device: &BinderDevice, thread: ThreadHandle) -> (CallId, ThreadHandle, u32) {
    match device.take_call_event(thread).unwrap() {
        Some(Transaction { call, sender, code }) => (call, sender, code),
        other => panic!("expected transaction, got {other:?}"),
    }
}

#[test]
fn masks_level_sampling_and_ready_arm_are_inert() {
    fn assert_send<T: Send>() {}
    assert_send::<CallPollWait>();
    let device = new_device();
    let (_connection, member) = peer(&device, 100, 1, false);
    let target = PollMember(member);
    expect_poll(&device, target, 0, 0);
    expect_poll(&device, target, 4, 0);
    expect_poll(&device, target, 5, 0);
    let zero_interest: Probe = Arc::default();
    let result = device.arm_call_poll(target, 0, zero_interest.waker());
    assert!(matches!(result, Ok(None)));
    assert_eq!(zero_interest.count(), 0);
    let probe = armed(&device, target);
    send(&device, member, u32::MAX, 0);
    probe.expect(1);
    expect_poll(&device, target, 1, 1);
    expect_poll(&device, target, 5, 1);
    expect_poll(&device, target, 5, 1);
    expect_poll(&device, target, 0, 0);
    expect_poll(&device, target, 4, 0);
    assert!(device.call_readable(member).unwrap());
    let ready: Probe = Arc::default();
    let result = device.arm_call_poll(target, 1, ready.waker());
    assert!(matches!(result, Ok(None)));
    assert_eq!(ready.count(), 0);
    expect_event(&device, member, FailedReply);
    probe.canceled(1);
    expect_poll(&device, target, 5, 0);
}

#[test]
fn member_peer_unrelated_and_coexisting_polls_are_isolated() {
    let device = new_device();
    let (home_connection, _) = peer(&device, 100, 1, false);
    let home_member = bind(&device, home_connection, 100, 2, false);
    let home_peer = bind(&device, home_connection, 100, 3, false);
    let (other_connection, other_member) = peer(&device, 200, 4, false);
    let member_probe = armed(&device, PollMember(home_member));
    let second_probe = armed(&device, PollMember(home_member));
    let peer_probe = armed(&device, PollMember(home_peer));
    let home_probe = armed(&device, PollConnection(home_connection));
    let other_probe = armed(&device, PollConnection(other_connection));
    let other_member_probe = armed(&device, PollMember(other_member));
    let task_wake: Probe = Arc::default();
    let wait = device.arm_call_wait(home_member, task_wake.waker());
    let _task_wait = wait.unwrap().expect("task wait armed");
    send(&device, home_peer, u32::MAX, 0);
    peer_probe.expect(1);
    home_probe.expect(1);
    member_probe.expect(0);
    second_probe.expect(0);
    other_probe.expect(0);
    other_member_probe.expect(0);
    assert_eq!(task_wake.count(), 0);
    expect_event(&device, home_peer, FailedReply);
    send(&device, home_member, u32::MAX, 0);
    member_probe.expect(1);
    second_probe.expect(1);
    assert_eq!(task_wake.count(), 1);
    other_probe.expect(0);
    other_member_probe.expect(0);
    expect_event(&device, home_member, FailedReply);
    send(&device, other_member, u32::MAX, 0);
    other_probe.expect(1);
    other_member_probe.expect(1);
    expect_event(&device, other_member, FailedReply);
}

#[test]
fn empty_connection_and_connection_only_subscriber_polls() {
    let device = new_device();
    let empty_connection = device.open_connection(owner(900)).unwrap();
    expect_poll(&device, PollConnection(empty_connection), 5, 0);
    let empty_probe = armed(&device, PollConnection(empty_connection));
    empty_probe.expect(0);
    empty_probe.canceled(0);
    let (connection, member) = peer(&device, 100, 1, false);
    let probe = armed(&device, PollConnection(connection));
    send(&device, member, u32::MAX, 0);
    probe.canceled(1);
    expect_event(&device, member, FailedReply);
    expect_poll(&device, PollConnection(connection), 1, 0);
}

#[test]
fn sync_call_events_track_exact_calls_and_hidden_incoming() {
    let device = new_device();
    let (receiver_connection, receiver) = peer(&device, 100, 1, true);
    let non_looper_peer = bind(&device, receiver_connection, 100, 2, false);
    let (sender_connection, sender) = peer(&device, 200, 3, false);
    let second_sender = bind(&device, sender_connection, 200, 4, false);
    let node = export_node(&device, receiver_connection, 0xa000);
    let handle = acquire_handle(&device, sender_connection, node);
    let sender_probe = armed(&device, PollMember(sender));
    let connection_probe = armed(&device, PollConnection(receiver_connection));
    send(&device, sender, handle, 10);
    sender_probe.expect(1);
    connection_probe.expect(1);
    assert!(device.thread_info(sender).unwrap().waiting_for_reply);
    expect_event(&device, sender, TransactionComplete);
    let (first_call, first_sender, first_code) = transaction(&device, receiver);
    assert_eq!((first_sender, first_code), (sender, 10));
    assert_eq!(first_call.device(), device.id());
    assert_eq!(device.thread_info(receiver).unwrap().frame_depth, 1);
    let receiver_probe = armed(&device, PollMember(receiver));
    let hidden_connection_probe = armed(&device, PollConnection(receiver_connection));
    let second_sender_probe = armed(&device, PollMember(second_sender));
    send(&device, second_sender, handle, 20);
    second_sender_probe.expect(1);
    receiver_probe.expect(0);
    hidden_connection_probe.expect(0);
    expect_event(&device, second_sender, TransactionComplete);
    expect_poll(&device, PollConnection(receiver_connection), 5, 0);
    send(&device, non_looper_peer, u32::MAX, 0);
    hidden_connection_probe.expect(1);
    receiver_probe.expect(0);
    expect_event(&device, non_looper_peer, FailedReply);
    let reply_connection_probe = armed(&device, PollConnection(receiver_connection));
    let reply_sender_probe = armed(&device, PollMember(sender));
    reply(&device, receiver, 30);
    reply_sender_probe.expect(1);
    receiver_probe.expect(1);
    reply_connection_probe.expect(1);
    expect_poll(&device, PollMember(receiver), 1, 1);
    expect_event(&device, receiver, TransactionComplete);
    expect_poll(&device, PollMember(receiver), 1, 1);
    let (second_call, second_sender_seen, second_code) = transaction(&device, receiver);
    assert_eq!((second_sender_seen, second_code), (second_sender, 20));
    assert_ne!(second_call, first_call);
    expect_poll(&device, PollMember(receiver), 1, 0);
    expect_event(
        &device,
        sender,
        Reply {
            call: first_call,
            code: 30,
        },
    );
    let second_reply_probe = armed(&device, PollMember(second_sender));
    reply(&device, receiver, 40);
    second_reply_probe.expect(1);
    expect_event(
        &device,
        second_sender,
        Reply {
            call: second_call,
            code: 40,
        },
    );
    expect_event(&device, receiver, TransactionComplete);
    expect_empty(&device, receiver);
    expect_empty(&device, sender);
    expect_empty(&device, second_sender);
    expect_poll(&device, PollConnection(receiver_connection), 1, 0);
}

#[test]
fn eligible_member_only_incoming_poll_wakes_without_connection_or_task_wait() {
    let device = new_device();
    let (receiver_connection, receiver) = peer(&device, 100, 1, true);
    let (sender_connection, sender) = peer(&device, 200, 2, false);
    let node = export_node(&device, receiver_connection, 0xa000);
    let handle = acquire_handle(&device, sender_connection, node);
    let probe = armed(&device, PollMember(receiver));
    send(&device, sender, handle, 7);
    probe.expect(1);
    let (call, received_sender, code) = transaction(&device, receiver);
    assert_eq!((received_sender, code), (sender, 7));
    assert_eq!(call.device(), device.id());
    probe.canceled(1);
    expect_poll(&device, PollMember(receiver), 1, 0);
}

#[test]
fn looper_enter_register_expose_queued_work_and_exit_keeps_local_wake() {
    let device = new_device();
    let (receiver_connection, receiver) = peer(&device, 100, 1, false);
    let (sender_connection, sender) = peer(&device, 200, 2, false);
    let node = export_node(&device, receiver_connection, 0xa000);
    let handle = acquire_handle(&device, sender_connection, node);
    let member_probe = armed(&device, PollMember(receiver));
    let connection_probe = armed(&device, PollConnection(receiver_connection));
    send(&device, sender, handle, 1);
    member_probe.expect(0);
    connection_probe.expect(0);
    expect_poll(&device, PollConnection(receiver_connection), 5, 0);
    device.enter_looper(receiver).unwrap();
    member_probe.expect(1);
    connection_probe.expect(1);
    let (first_call, first_sender, first_code) = transaction(&device, receiver);
    assert_eq!((first_sender, first_code), (sender, 1));
    reply(&device, receiver, 2);
    expect_event(&device, receiver, TransactionComplete);
    expect_event(&device, sender, TransactionComplete);
    expect_event(
        &device,
        sender,
        Reply {
            call: first_call,
            code: 2,
        },
    );
    let exit_member_probe = armed(&device, PollMember(receiver));
    let exit_connection_probe = armed(&device, PollConnection(receiver_connection));
    device.exit_looper(receiver).unwrap();
    send(&device, sender, handle, 3);
    exit_member_probe.expect(0);
    exit_connection_probe.expect(0);
    expect_poll(&device, PollConnection(receiver_connection), 5, 0);
    send(&device, receiver, u32::MAX, 0);
    exit_member_probe.expect(1);
    exit_connection_probe.expect(1);
    expect_event(&device, receiver, FailedReply);
    device.set_max_threads(receiver_connection, 1).unwrap();
    let register_member_probe = armed(&device, PollMember(receiver));
    let register_connection_probe = armed(&device, PollConnection(receiver_connection));
    device.register_looper(receiver).unwrap();
    register_member_probe.expect(1);
    register_connection_probe.expect(1);
    let (_registered_call, registered_sender, registered_code) = transaction(&device, receiver);
    assert_eq!((registered_sender, registered_code), (sender, 3));
}

#[test]
fn poll_only_eligible_peer_does_not_suppress_spawn_while_task_wait_does() {
    let device = new_device();
    let connection = device.open_connection(owner(100)).unwrap();
    device.set_max_threads(connection, 2).unwrap();
    let take_thread = bind(&device, connection, 100, 1, true);
    let peer_thread = bind(&device, connection, 100, 2, true);
    let peer_probe = armed(&device, PollMember(peer_thread));
    send(&device, take_thread, u32::MAX, 0);
    peer_probe.expect(0);
    let delivery = device.take_call_delivery(take_thread, true);
    let delivery = delivery.unwrap().expect("event delivery");
    assert_eq!(delivery.event, FailedReply);
    assert!(delivery.spawn_looper);
    let info = device.connection_info(connection).unwrap();
    assert!(info.looper_requested);
    let control_device = new_device();
    let control_connection = control_device.open_connection(owner(200)).unwrap();
    let max = control_device.set_max_threads(control_connection, 2);
    max.unwrap();
    let control_take = bind(&control_device, control_connection, 200, 1, true);
    let task_thread = bind(&control_device, control_connection, 200, 2, true);
    let wait = control_device.arm_call_wait(task_thread, Waker::noop().clone());
    let _task_wait = wait.unwrap().expect("task wait armed");
    send(&control_device, control_take, u32::MAX, 0);
    let delivery = control_device.take_call_delivery(control_take, true);
    let delivery = delivery.unwrap().expect("event delivery");
    assert_eq!(delivery.event, FailedReply);
    assert!(!delivery.spawn_looper);
    let info = control_device.connection_info(control_connection).unwrap();
    assert!(!info.looper_requested);
}

#[test]
fn connection_only_one_way_publication_defers_promotes_and_empties_queues() {
    let device = new_device();
    let (receiver_connection, receiver) = peer(&device, 100, 1, true);
    device.bind_arena(receiver_connection, 256).unwrap();
    let (sender_connection, sender) = peer(&device, 200, 2, false);
    let node = export_node(&device, receiver_connection, 0xa000);
    let handle = acquire_handle(&device, sender_connection, node);
    let publication_probe = armed(&device, PollConnection(receiver_connection));
    device.send_one_way(sender, handle, 1, b"one").unwrap();
    publication_probe.expect(1);
    expect_poll(&device, PollConnection(receiver_connection), 5, 1);
    let first = match device.take_call_event(receiver).unwrap() {
        Some(OneWay { buffer, code, .. }) => {
            assert_eq!(code, 1);
            buffer
        }
        other => panic!("expected one-way, got {other:?}"),
    };
    expect_poll(&device, PollConnection(receiver_connection), 1, 0);
    expect_empty(&device, receiver);
    publication_probe.canceled(1);
    let deferred_probe = armed(&device, PollConnection(receiver_connection));
    device.send_one_way(sender, handle, 2, b"two").unwrap();
    deferred_probe.expect(0);
    expect_poll(&device, PollConnection(receiver_connection), 5, 0);
    expect_empty(&device, receiver);
    device.free_buffer(receiver, first).unwrap();
    deferred_probe.expect(1);
    expect_poll(&device, PollConnection(receiver_connection), 5, 1);
    let second = match device.take_call_event(receiver).unwrap() {
        Some(OneWay { buffer, code, .. }) => {
            assert_eq!(code, 2);
            buffer
        }
        other => panic!("expected promoted one-way, got {other:?}"),
    };
    expect_poll(&device, PollConnection(receiver_connection), 1, 0);
    device.free_buffer(receiver, second).unwrap();
    expect_empty(&device, receiver);
    expect_event(&device, sender, TransactionComplete);
    expect_event(&device, sender, TransactionComplete);
    expect_empty(&device, sender);
    deferred_probe.canceled(1);
}
