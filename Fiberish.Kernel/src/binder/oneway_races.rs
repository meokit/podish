//! B36b20-22 acceptance for one-way buffer lifetime, exact pins and races.

use crate::binder::NodeNotificationKind::{Acquire, DecRefs, IncRefs, Release};
use crate::binder::{
    BinderDevice, BinderError, BinderResult, BufferId, CallEvent, CallWait, ConnectionHandle,
    NodeId, OneWayTarget, ProcessIdentity, ThreadHandle, ThreadIdentity,
};
use std::fmt::Debug;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::mpsc::sync_channel;
use std::sync::{Arc, Weak};
use std::task::{Wake, Waker};
use std::time::Duration;

const WAIT: Duration = Duration::from_secs(5);
const ARENA: u32 = 4096;
type Conn = ConnectionHandle;
type Event = (OneWayTarget, BufferId, u32, u32);

struct Peer {
    owner: ProcessIdentity,
    conn: Conn,
    thread: ThreadHandle,
}

fn peer(d: &BinderDevice, tgid: i32, tid: i32, looper: bool) -> Peer {
    let owner = ProcessIdentity::new(tgid, 1).unwrap();
    let conn = d.open_connection(owner).unwrap();
    let ident = ThreadIdentity::new(tid, 1, owner).unwrap();
    let thread = d.bind_thread(conn, ident).unwrap();
    if looper {
        d.enter_looper(thread).unwrap();
    }
    Peer {
        owner,
        conn,
        thread,
    }
}

fn member(d: &BinderDevice, peer: &Peer, tid: i32, looper: bool) -> ThreadHandle {
    let ident = ThreadIdentity::new(tid, 1, peer.owner).unwrap();
    let thread = d.bind_thread(peer.conn, ident).unwrap();
    if looper {
        d.enter_looper(thread).unwrap();
    }
    thread
}

fn recipient(d: &BinderDevice, tgid: i32, tid: i32) -> (Peer, ThreadHandle) {
    let peer = peer(d, tgid, tid, true);
    d.bind_arena(peer.conn, ARENA).unwrap();
    let other = member(d, &peer, tid + 1, false);
    (peer, other)
}

fn strong(d: &BinderDevice, owner: Conn, holder: Conn, ptr: u64) -> (NodeId, u32) {
    let node = d.export_node(owner, ptr, ptr ^ 0x55, 0).unwrap();
    let handle = d.acquire_handle(holder, node, true).unwrap();
    let events = d.take_owner_notifications(owner).unwrap();
    let kinds: Vec<_> = events.iter().map(|e| e.kind).collect();
    assert_eq!(kinds, [IncRefs, Acquire]);
    for event in events {
        d.acknowledge_owner_notification(owner, event.id).unwrap();
    }
    (node, handle)
}

fn send(d: &BinderDevice, sender: ThreadHandle, handle: u32, code: u32, payload: &[u8]) {
    d.send_one_way(sender, handle, code, payload).unwrap();
    let complete = Some(CallEvent::TransactionComplete);
    assert_eq!(d.take_call_event(sender).unwrap(), complete);
}

fn event(d: &BinderDevice, thread: ThreadHandle) -> Event {
    match d.take_call_event(thread).unwrap().expect("one-way event") {
        CallEvent::OneWay {
            target,
            buffer,
            code,
            size,
        } => (target, buffer, code, size),
        other => panic!("unexpected call event: {other:?}"),
    }
}

fn read(d: &BinderDevice, thread: ThreadHandle, buffer: BufferId, expected: &[u8]) {
    let mut out = vec![0u8; expected.len()];
    assert_eq!(d.read_buffer(thread, buffer, &mut out), Ok(expected.len()));
    assert_eq!(out, expected);
}

fn pins(d: &BinderDevice, node: NodeId) -> (i32, usize) {
    let info = d.node_info(node).unwrap();
    (info.target_buffers, info.active_pins)
}

fn invalid<T: Debug>(result: BinderResult<T>) {
    assert_eq!(result.unwrap_err(), BinderError::Invalid);
}

fn denied<T: Debug>(result: BinderResult<T>) {
    assert_eq!(result.unwrap_err(), BinderError::PermissionDenied);
}

struct Probe {
    device: Weak<BinderDevice>,
    thread: ThreadHandle,
    wakes: AtomicUsize,
    drops: AtomicUsize,
}

struct WakeToken(Arc<Probe>);

impl Probe {
    fn waker(self: &Arc<Self>) -> Waker {
        Waker::from(Arc::new(WakeToken(Arc::clone(self))))
    }

    fn touch(&self) {
        let _ = self.device.upgrade().map(|d| d.call_readable(self.thread));
    }

    fn seen(&self) -> (usize, usize) {
        (
            self.wakes.load(Ordering::SeqCst),
            self.drops.load(Ordering::SeqCst),
        )
    }
}

impl Wake for WakeToken {
    fn wake(self: Arc<Self>) {
        self.0.wakes.fetch_add(1, Ordering::SeqCst);
        self.0.touch();
    }
}

impl Drop for WakeToken {
    fn drop(&mut self) {
        self.0.drops.fetch_add(1, Ordering::SeqCst);
        self.0.touch();
    }
}

fn arm(d: &Arc<BinderDevice>, thread: ThreadHandle) -> (Arc<Probe>, CallWait) {
    let probe = Arc::new(Probe {
        device: Arc::downgrade(d),
        thread,
        wakes: AtomicUsize::new(0),
        drops: AtomicUsize::new(0),
    });
    let wait = d.arm_call_wait(thread, probe.waker());
    let guard = wait.unwrap().expect("armed");
    (probe, guard)
}

fn race<A: Send, B: Send>(
    first: impl FnOnce() -> A + Send,
    second: impl FnOnce() -> B + Send,
) -> (A, B) {
    std::thread::scope(|scope| {
        let (ready_tx, ready_rx) = sync_channel::<()>(2);
        let (first_tx, first_rx) = sync_channel::<()>(1);
        let (second_tx, second_rx) = sync_channel::<()>(1);
        let first_ready = ready_tx.clone();
        let first = scope.spawn(move || {
            first_ready.try_send(()).expect("first ready");
            first_rx.recv_timeout(WAIT).expect("first start");
            first()
        });
        let second = scope.spawn(move || {
            ready_tx.try_send(()).expect("second ready");
            second_rx.recv_timeout(WAIT).expect("second start");
            second()
        });
        ready_rx.recv_timeout(WAIT).expect("first ready signal");
        ready_rx.recv_timeout(WAIT).expect("second ready signal");
        first_tx.try_send(()).expect("release first");
        second_tx.try_send(()).expect("release second");
        (first.join().unwrap(), second.join().unwrap())
    })
}

#[test]
fn delivered_and_deferred_buffers_survive_sender_and_member_changes() {
    let d = Arc::new(BinderDevice::new(0x3f).unwrap());
    let (rec, other) = recipient(&d, 100, 1);
    let sender = peer(&d, 200, 2, false);
    let (node, handle) = strong(&d, rec.conn, sender.conn, 0x1000);
    send(&d, sender.thread, handle, 10, b"first");
    assert_eq!(pins(&d, node), (1, 1));
    send(&d, sender.thread, handle, 11, b"second!");
    assert_eq!(pins(&d, node), (2, 2));
    let (target, b1, code, size) = event(&d, rec.thread);
    assert_eq!((target, code, size), (OneWayTarget::Node(node), 10, 5));
    assert!(b1.connection() == rec.conn && b1.generation() != 0 && b1.offset() < ARENA);
    assert_eq!(d.take_call_event(rec.thread).unwrap(), None);
    let mut out = [0xcc; 8];
    assert_eq!(d.read_buffer(other, b1, &mut out), Ok(5));
    assert_eq!(&out, b"first\xcc\xcc\xcc");
    d.close_connection(sender.conn).unwrap();
    let count = d.node_info(node).unwrap().strong_count;
    assert_eq!((pins(&d, node), count), ((2, 2), 0));
    assert!(d.take_owner_notifications(rec.conn).unwrap().is_empty());
    d.retire_thread(rec.thread).unwrap();
    invalid(d.read_buffer(rec.thread, b1, &mut [0u8; 8]));
    invalid(d.free_buffer(rec.thread, b1));
    let fresh = member(&d, &rec, rec.thread.tid(), true);
    d.free_buffer(other, b1).unwrap();
    assert_eq!(pins(&d, node), (1, 1));
    let (target, b2, code, size) = event(&d, fresh);
    assert_eq!((target, code, size), (OneWayTarget::Node(node), 11, 7));
    read(&d, fresh, b2, b"second!");
    d.free_buffer(fresh, b2).unwrap();
    assert_eq!(pins(&d, node), (0, 0));
    let owner = d.take_owner_notifications(rec.conn).unwrap();
    assert!(owner.iter().map(|n| n.kind).eq([Release, DecRefs]));
    invalid(d.node_info(node));
}

#[test]
fn wakers_fire_exactly_on_publish_and_deferred_promotion() {
    let d = Arc::new(BinderDevice::new(0x3f).unwrap());
    let (rec, _) = recipient(&d, 100, 1);
    let sender = peer(&d, 200, 2, false);
    let (_, handle) = strong(&d, rec.conn, sender.conn, 0x1000);
    let (_, handle2) = strong(&d, rec.conn, sender.conn, 0x2000);
    let (p1, _g1) = arm(&d, rec.thread);
    send(&d, sender.thread, handle, 10, b"one");
    assert_eq!(p1.seen(), (1, 1));
    let (_, b1, ..) = event(&d, rec.thread);
    let (p2, _g2) = arm(&d, rec.thread);
    let (ps, _gs) = arm(&d, sender.thread);
    send(&d, sender.thread, handle, 11, b"two");
    assert_eq!(ps.seen(), (1, 1));
    assert_eq!(p2.seen(), (0, 0));
    assert_eq!(d.take_call_event(rec.thread).unwrap(), None);
    send(&d, sender.thread, handle2, 20, b"other");
    assert_eq!(p2.seen(), (1, 1));
    let (_, other, ..) = event(&d, rec.thread);
    d.free_buffer(rec.thread, other).unwrap();
    let (p3, _g3) = arm(&d, rec.thread);
    d.free_buffer(rec.thread, b1).unwrap();
    assert_eq!(p3.seen(), (1, 1));
    let (_, b2, code, _) = event(&d, rec.thread);
    assert_eq!(code, 11);
    let (p4, g4) = arm(&d, rec.thread);
    d.free_buffer(rec.thread, b2).unwrap();
    assert_eq!(p4.seen(), (0, 0));
    drop(g4);
    assert_eq!(p4.seen(), (0, 1));
}

#[test]
fn stale_members_and_foreign_buffers_are_rejected_without_mutation() {
    let d = BinderDevice::new(0x3f).unwrap();
    let (rec, other) = recipient(&d, 100, 1);
    let sender = peer(&d, 200, 2, false);
    let (_, handle) = strong(&d, rec.conn, sender.conn, 0x1000);
    send(&d, sender.thread, handle, 7, b"payload");
    let (_, buf, ..) = event(&d, rec.thread);
    let od = BinderDevice::new(0x3e).unwrap();
    let (foreign_rec, _) = recipient(&od, 900, 90);
    let foreign_sender = peer(&od, 901, 91, false);
    let (_, foreign_handle) = strong(&od, foreign_rec.conn, foreign_sender.conn, 0x9000);
    send(&od, foreign_sender.thread, foreign_handle, 1, b"f");
    let (_, foreign_buf, ..) = event(&od, foreign_rec.thread);
    denied(od.read_buffer(rec.thread, buf, &mut [0u8; 8]));
    denied(od.free_buffer(rec.thread, buf));
    invalid(d.read_buffer(rec.thread, foreign_buf, &mut [0u8; 8]));
    invalid(d.free_buffer(rec.thread, foreign_buf));
    read(&od, foreign_rec.thread, foreign_buf, b"f");
    od.free_buffer(foreign_rec.thread, foreign_buf).unwrap();
    let stale = member(&d, &rec, 5, false);
    d.retire_thread(stale).unwrap();
    invalid(d.read_buffer(stale, buf, &mut [0u8; 8]));
    invalid(d.free_buffer(stale, buf));
    read(&d, other, buf, b"payload");
    d.free_buffer(other, buf).unwrap();
    send(&d, sender.thread, handle, 9, b"again");
    let (_, fresh, ..) = event(&d, rec.thread);
    assert_eq!((fresh.offset(), fresh == buf), (buf.offset(), false));
    invalid(d.read_buffer(rec.thread, buf, &mut [0u8; 5]));
    invalid(d.free_buffer(rec.thread, buf));
    read(&d, rec.thread, fresh, b"again");
    d.free_buffer(rec.thread, fresh).unwrap();
}

#[test]
fn owner_and_manager_close_drop_own_allocations_without_stale_promotion() {
    let d = BinderDevice::new(0x3f).unwrap();
    let (rec, _) = recipient(&d, 100, 1);
    let sender = peer(&d, 200, 2, false);
    let (node, handle) = strong(&d, rec.conn, sender.conn, 0x1000);
    send(&d, sender.thread, handle, 10, b"one");
    let (_, b1, ..) = event(&d, rec.thread);
    send(&d, sender.thread, handle, 11, b"two");
    assert_eq!(pins(&d, node), (2, 2));
    d.close_connection(rec.conn).unwrap();
    let info = d.node_info(node).unwrap();
    assert!(info.owner_closed);
    let counts = (info.target_buffers, info.active_pins, info.handle_count);
    assert_eq!(counts, (0, 0, 1));
    denied(d.read_buffer(rec.thread, b1, &mut [0u8; 3]));
    denied(d.free_buffer(rec.thread, b1));
    d.change_buffer_reference(sender.conn, handle, true, -1)
        .unwrap();
    invalid(d.node_info(node));
    let first = peer(&d, 300, 3, true);
    d.bind_arena(first.conn, ARENA).unwrap();
    let registered = d.register_context_manager(first.conn, first.owner, 42);
    let m1 = registered.unwrap();
    send(&d, sender.thread, 0, 5, b"mgr");
    let (target, old, code, size) = event(&d, first.thread);
    assert_eq!((target, code, size), (OneWayTarget::Manager(m1), 5, 3));
    send(&d, sender.thread, 0, 6, b"defer");
    d.close_connection(first.conn).unwrap();
    denied(d.read_buffer(first.thread, old, &mut [0u8; 3]));
    denied(d.free_buffer(first.thread, old));
    let next = peer(&d, 400, 4, true);
    d.bind_arena(next.conn, ARENA).unwrap();
    let registered = d.register_context_manager(next.conn, next.owner, 42);
    let m2 = registered.unwrap();
    assert_ne!(m2, m1);
    send(&d, sender.thread, 0, 7, b"new");
    let (target, fresh, code, size) = event(&d, next.thread);
    assert_eq!((target, code, size), (OneWayTarget::Manager(m2), 7, 3));
    invalid(d.read_buffer(next.thread, old, &mut [0u8; 3]));
    read(&d, next.thread, fresh, b"new");
    d.free_buffer(next.thread, fresh).unwrap();
    assert_eq!(d.take_call_event(next.thread).unwrap(), None);
}

#[test]
fn two_members_freeing_same_delivered_buffer_have_one_winner() {
    for round in 0..4u32 {
        let d = BinderDevice::new(0x3f).unwrap();
        let (rec, other) = recipient(&d, 100, 1);
        let sender = peer(&d, 200, 2, false);
        let (node, handle) = strong(&d, rec.conn, sender.conn, 0x1000);
        send(&d, sender.thread, handle, 10 + round, b"one");
        let (_, b1, ..) = event(&d, rec.thread);
        send(&d, sender.thread, handle, 20 + round, b"two");
        assert_eq!(pins(&d, node), (2, 2));
        let free_rec = || d.free_buffer(rec.thread, b1);
        let free_other = || d.free_buffer(other, b1);
        let (a, b) = race(free_rec, free_other);
        assert!(matches!(
            (a, b),
            (Ok(()), Err(BinderError::Invalid)) | (Err(BinderError::Invalid), Ok(()))
        ));
        assert_eq!(pins(&d, node), (1, 1));
        let (_, b2, code, size) = event(&d, rec.thread);
        assert_eq!((code, size), (20 + round, 3));
        assert_eq!(d.take_call_event(rec.thread).unwrap(), None);
        read(&d, other, b2, b"two");
        d.free_buffer(other, b2).unwrap();
        assert_eq!(pins(&d, node), (0, 0));
    }
}

#[test]
fn free_versus_recipient_close_is_atomic_and_never_promotes_late() {
    for round in 0..4u32 {
        let d = BinderDevice::new(0x3f).unwrap();
        let (rec, other) = recipient(&d, 100, 1);
        let sender = peer(&d, 200, 2, false);
        let (node, handle) = strong(&d, rec.conn, sender.conn, 0x1000);
        send(&d, sender.thread, handle, 10 + round, b"one");
        let (_, b1, ..) = event(&d, rec.thread);
        send(&d, sender.thread, handle, 20 + round, b"two");
        assert_eq!(pins(&d, node), (2, 2));
        let (freed, closed) = race(|| d.free_buffer(other, b1), || d.close_connection(rec.conn));
        assert_eq!(closed, Ok(()));
        assert!(matches!(freed, Ok(()) | Err(BinderError::PermissionDenied)));
        let info = d.node_info(node).unwrap();
        assert!(info.owner_closed);
        let counts = (info.target_buffers, info.active_pins, info.handle_count);
        assert_eq!(counts, (0, 0, 1));
        d.change_buffer_reference(sender.conn, handle, true, -1)
            .unwrap();
        invalid(d.node_info(node));
        let (next, _) = recipient(&d, 300, 3);
        let (fresh_node, fresh_handle) = strong(&d, next.conn, sender.conn, 0x1000);
        send(&d, sender.thread, fresh_handle, 30 + round, b"fresh");
        let (target, fresh, code, size) = event(&d, next.thread);
        let expected = (OneWayTarget::Node(fresh_node), 30 + round, 5);
        assert_eq!((target, code, size), expected);
        invalid(d.read_buffer(next.thread, b1, &mut [0u8; 3]));
        d.free_buffer(next.thread, fresh).unwrap();
        assert_eq!(d.take_call_event(next.thread).unwrap(), None);
    }
}

#[test]
fn read_versus_free_and_reuse_never_mixes_bytes_or_mutates_on_stale() {
    let d = BinderDevice::new(0x3f).unwrap();
    let (rec, other) = recipient(&d, 100, 1);
    let sender = peer(&d, 200, 2, false);
    let (node, handle) = strong(&d, rec.conn, sender.conn, 0x1000);
    let old_bytes = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66];
    let new_bytes = [0xa1, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6];
    send(&d, sender.thread, handle, 7, &old_bytes);
    let (_, old, ..) = event(&d, rec.thread);
    assert_eq!(pins(&d, node), (1, 1));
    let mut output = [0xee; 10];
    let (read_result, replacement) = race(
        || d.read_buffer(other, old, &mut output),
        || {
            d.free_buffer(rec.thread, old).unwrap();
            send(&d, sender.thread, handle, 8, &new_bytes);
            event(&d, rec.thread)
        },
    );
    let (target, fresh, code, size) = replacement;
    assert_eq!((target, code, size), (OneWayTarget::Node(node), 8, 6));
    assert_eq!(fresh.offset(), old.offset());
    assert_ne!(fresh.generation(), old.generation());
    match read_result {
        Ok(count) => {
            assert_eq!(count, old_bytes.len());
            assert_eq!(&output[..old_bytes.len()], &old_bytes[..]);
            assert_eq!(&output[old_bytes.len()..], &[0xee; 4][..]);
        }
        Err(error) => {
            assert_eq!(error, BinderError::Invalid);
            assert_eq!(output, [0xee; 10]);
        }
    }
    assert_eq!(pins(&d, node), (1, 1));
    let mut scratch = [0xdd; 10];
    invalid(d.read_buffer(rec.thread, old, &mut scratch));
    assert_eq!(scratch, [0xdd; 10]);
    invalid(d.free_buffer(rec.thread, old));
    read(&d, other, fresh, &new_bytes);
    d.free_buffer(other, fresh).unwrap();
    assert_eq!(pins(&d, node), (0, 0));
}
