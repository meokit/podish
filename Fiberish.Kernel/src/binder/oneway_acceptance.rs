//! B36b20-22 acceptance for one-way target ordering, recipient arena buffers
//! and synchronous interleaving through public binder APIs.

use crate::binder::{
    BinderCommand, BinderDevice,
    BinderError::{Again, Busy, Invalid, PermissionDenied},
    BinderTransaction, BufferId,
    CallEvent::{self, DeadReply, FailedReply, OneWay, Reply, Transaction, TransactionComplete},
    ConnectionHandle, NodeId, OneWayTarget, ProcessIdentity, ThreadHandle, ThreadIdentity,
    MAX_REFERENCES,
};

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
    conn: ConnectionHandle,
    thread: ThreadHandle,
}

fn dev() -> BinderDevice {
    BinderDevice::new(0x3f).unwrap()
}

fn p(tgid: i32) -> ProcessIdentity {
    ProcessIdentity::new(tgid, 1).unwrap()
}

fn id(tgid: i32, tid: i32) -> ThreadIdentity {
    ThreadIdentity::new(tid, 1, p(tgid)).unwrap()
}

fn peer(d: &BinderDevice, tgid: i32, tid: i32, looper: bool) -> Peer {
    let conn = d.open_connection(p(tgid)).unwrap();
    let thread = d.bind_thread(conn, id(tgid, tid)).unwrap();
    if looper {
        d.enter_looper(thread).unwrap();
    }
    Peer { conn, thread }
}

fn member(d: &BinderDevice, r: Peer, tgid: i32, tid: i32) -> Peer {
    let thread = d.bind_thread(r.conn, id(tgid, tid)).unwrap();
    Peer {
        conn: r.conn,
        thread,
    }
}

fn target(d: &BinderDevice, r: Peer, s: Peer, ptr: u64) -> (NodeId, u32) {
    let node = d.export_node(r.conn, ptr, ptr ^ 0x55, 0).unwrap();
    (node, d.acquire_handle(s.conn, node, true).unwrap())
}

fn local(d: &BinderDevice, t: Peer) -> CallEvent {
    d.take_call_event(t.thread).unwrap().unwrap()
}

fn send(device: &BinderDevice, sender: Peer, handle: u32, code: u32, payload: &[u8]) -> CallEvent {
    device
        .send_one_way(sender.thread, handle, code, payload)
        .unwrap();
    local(device, sender)
}

fn sent(device: &BinderDevice, sender: Peer, handle: u32, code: u32, payload: &[u8]) {
    assert_eq!(
        send(device, sender, handle, code, payload),
        TransactionComplete
    );
}

fn sync(d: &BinderDevice, t: Peer, code: u32) {
    let txn = BinderTransaction { code, ..PLAIN };
    let cmd = BinderCommand::Transaction(txn);
    d.apply_command(t.thread, cmd).unwrap();
}

fn reply(d: &BinderDevice, t: Peer, code: u32) {
    let txn = BinderTransaction { code, ..PLAIN };
    let cmd = BinderCommand::Reply(txn);
    d.apply_command(t.thread, cmd).unwrap();
}

fn read(d: &BinderDevice, t: Peer, b: BufferId) -> Vec<u8> {
    let mut out = vec![0u8; 64];
    let n = d.read_buffer(t.thread, b, &mut out).unwrap();
    out.truncate(n);
    out
}

fn parts(event: CallEvent) -> (OneWayTarget, BufferId, u32, u32) {
    match event {
        OneWay {
            target,
            buffer,
            code,
            size,
        } => (target, buffer, code, size),
        _ => panic!("one-way"),
    }
}

fn way(
    device: &BinderDevice,
    receiver: Peer,
    target: OneWayTarget,
    code: u32,
    offset: u32,
    payload: &[u8],
) -> BufferId {
    let event = device.take_call_event(receiver.thread).unwrap().unwrap();
    let (actual_target, buffer, actual_code, size) = parts(event);
    assert_eq!(
        (actual_target, actual_code, size),
        (target, code, payload.len() as u32)
    );
    assert_eq!(
        (buffer.connection(), buffer.offset()),
        (receiver.conn, offset)
    );
    assert_ne!(buffer.generation(), 0);
    assert_eq!(read(device, receiver, buffer), payload);
    buffer
}

fn frames(d: &BinderDevice, t: Peer) -> (usize, bool) {
    let i = d.thread_info(t.thread).unwrap();
    (i.frame_depth, i.waiting_for_reply)
}

#[test]
fn one_way_fifo_interleaves_holders_sync_waiting_and_other_member_free() {
    let d = dev();
    let r = peer(&d, 100, 1, true);
    d.bind_arena(r.conn, 256).unwrap();
    let busy = member(&d, r, 100, 2);
    d.enter_looper(busy.thread).unwrap();
    let other = member(&d, r, 100, 3);
    let s1 = peer(&d, 200, 4, false);
    let s2 = peer(&d, 300, 5, false);
    let (a, ha1) = target(&d, r, s1, 0xa000);
    let ha2 = d.acquire_handle(s2.conn, a, true).unwrap();
    let (b, hb1) = target(&d, r, s1, 0xb000);
    d.register_context_manager(r.conn, p(100), 0).unwrap();
    sync(&d, s1, 0x10);
    assert_eq!(local(&d, s1), TransactionComplete);
    let busy_event = d.take_call_event(busy.thread).unwrap().unwrap();
    let Transaction {
        call: busy_call,
        sender: busy_sender,
        code: busy_code,
    } = busy_event
    else {
        panic!("busy transaction")
    };
    assert_eq!((busy_sender, busy_code), (s1.thread, 0x10));
    assert_eq!(busy_call.device(), d.id());
    assert_ne!(busy_call.generation(), 0);
    assert_eq!(frames(&d, busy), (1, false));
    d.send_one_way(s1.thread, ha1, 0x11, b"alpha").unwrap();
    assert_eq!(local(&d, s1), TransactionComplete);
    assert_eq!(frames(&d, s1), (1, true));
    sent(&d, s2, ha2, 0x22, b"beta-len9");
    sent(&d, s1, hb1, 0x33, b"gamma");
    sync(&d, s2, 0x44);
    assert_eq!(local(&d, s2), TransactionComplete);
    assert_eq!(frames(&d, s2), (1, true));
    for t in [other, busy] {
        assert!(!d.call_readable(t.thread).unwrap());
        assert_eq!(d.take_call_event(t.thread).unwrap(), None);
        assert_eq!(d.take_call_delivery(t.thread, false).unwrap(), None);
    }
    let a1 = way(&d, r, OneWayTarget::Node(a), 0x11, 0, b"alpha");
    assert_eq!(frames(&d, r), (0, false));
    let delivery = d.take_call_delivery(r.thread, false).unwrap().unwrap();
    let (actual_target, buffer, code, size) = parts(delivery.event);
    assert_eq!(
        (actual_target, code, size),
        (OneWayTarget::Node(b), 0x33, 5)
    );
    assert_eq!((buffer.connection(), buffer.offset()), (r.conn, 24));
    assert_ne!(buffer.generation(), 0);
    assert_eq!(read(&d, r, buffer), b"gamma");
    d.free_buffer(r.thread, buffer).unwrap();
    let e = d.take_call_event(r.thread).unwrap().unwrap();
    let Transaction { call, sender, code } = e else {
        panic!("transaction")
    };
    assert_eq!((sender, code), (s2.thread, 0x44));
    reply(&d, r, 0x45);
    assert_eq!(local(&d, r), TransactionComplete);
    assert_eq!(local(&d, s2), Reply { call, code: 0x45 });
    assert_eq!(frames(&d, s2), (0, false));
    assert_eq!(frames(&d, s1), (1, true));
    assert!(!d.call_readable(r.thread).unwrap());
    d.free_buffer(other.thread, a1).unwrap();
    assert!(d.call_readable(r.thread).unwrap());
    assert!(!d.call_readable(other.thread).unwrap());
    let a2 = way(&d, r, OneWayTarget::Node(a), 0x22, 8, b"beta-len9");
    d.free_buffer(other.thread, a2).unwrap();
    assert!(!d.call_readable(r.thread).unwrap());
    reply(&d, busy, 0x55);
    assert_eq!(local(&d, busy), TransactionComplete);
    assert_eq!(
        local(&d, s1),
        Reply {
            call: busy_call,
            code: 0x55
        }
    );
    assert_eq!(frames(&d, busy), (0, false));
    assert_eq!(frames(&d, s1), (0, false));
    assert_eq!(frames(&d, r), (0, false));
    assert_eq!(frames(&d, s2), (0, false));
    for thread in [s1, s2, r, busy, other] {
        assert!(!d.call_readable(thread.thread).unwrap());
        assert_eq!(d.take_call_event(thread.thread).unwrap(), None);
    }
}

#[test]
fn arena_geometry_bind_limits_capacity_and_no_arena_errors() {
    let d = dev();
    let unbound = peer(&d, 100, 1, true);
    assert_eq!(d.bind_arena(unbound.conn, 0), Err(Invalid));
    assert_eq!(
        d.bind_arena(unbound.conn, 4 * 1024 * 1024 + 1),
        Err(Invalid)
    );
    d.bind_arena(unbound.conn, 1).unwrap();
    assert_eq!(d.bind_arena(unbound.conn, 8), Err(Busy));
    let arena_limit: u32 = 4 * 1024 * 1024;
    let max = peer(&d, 150, 2, true);
    d.bind_arena(max.conn, arena_limit).unwrap();
    let closed = d.open_connection(p(160)).unwrap();
    d.close_connection(closed).unwrap();
    assert_eq!(d.bind_arena(closed, 16), Err(PermissionDenied));
    let s = peer(&d, 200, 3, false);
    let no_arena = peer(&d, 300, 4, true);
    let (_, h0) = target(&d, no_arena, s, 0xa000);
    assert_eq!(send(&d, s, h0, 0x01, b"x"), FailedReply);
    let (max_node, max_handle) = target(&d, max, s, 0xd000);
    let oversized = vec![0u8; arena_limit as usize + 1];
    assert_eq!(send(&d, s, max_handle, 0x0e, &oversized), FailedReply);
    let mut exact_payload = vec![0u8; arena_limit as usize];
    exact_payload[0] = 0x11;
    exact_payload[arena_limit as usize - 1] = 0x22;
    sent(&d, s, max_handle, 0x0f, &exact_payload);
    let exact_event = d.take_call_event(max.thread).unwrap().unwrap();
    let (actual_target, buffer, code, size) = parts(exact_event);
    assert_eq!(
        (actual_target, code, size),
        (OneWayTarget::Node(max_node), 0x0f, arena_limit)
    );
    assert_eq!((buffer.connection(), buffer.offset()), (max.conn, 0));
    assert_ne!(buffer.generation(), 0);
    let mut output = vec![0u8; arena_limit as usize];
    assert_eq!(
        d.read_buffer(max.thread, buffer, &mut output),
        Ok(arena_limit as usize)
    );
    assert_eq!(output, exact_payload);
    assert_eq!(output[arena_limit as usize - 1], 0x22);
    assert_eq!(send(&d, s, max_handle, 0x10, b""), FailedReply);
    assert!(!d.call_readable(max.thread).unwrap());
    d.free_buffer(max.thread, buffer).unwrap();
    sent(&d, s, max_handle, 0x11, b"");
    let empty = way(&d, max, OneWayTarget::Node(max_node), 0x11, 0, b"");
    assert_ne!(empty.generation(), buffer.generation());
    d.free_buffer(max.thread, empty).unwrap();

    let r = peer(&d, 400, 5, true);
    d.bind_arena(r.conn, 64).unwrap();
    let (nodes, hs): (Vec<_>, Vec<_>) = (0..6u64).map(|i| target(&d, r, s, 0xa000 + i)).unzip();
    sent(&d, s, hs[0], 0x10, b"a");
    sent(&d, s, hs[1], 0x11, b"123456789");
    sent(&d, s, hs[2], 0x12, b"c");
    let a = way(&d, r, OneWayTarget::Node(nodes[0]), 0x10, 0, b"a");
    let b = way(&d, r, OneWayTarget::Node(nodes[1]), 0x11, 8, b"123456789");
    way(&d, r, OneWayTarget::Node(nodes[2]), 0x12, 24, b"c");
    d.free_buffer(r.thread, b).unwrap();
    let mut guard = [0xAAu8; 9];
    assert_eq!(d.read_buffer(r.thread, b, &mut guard), Err(Invalid));
    assert_eq!(guard, [0xAAu8; 9]);
    assert_eq!(d.free_buffer(r.thread, b), Err(Invalid));
    sent(&d, s, hs[3], 0x13, b"abcdefghi");
    let reused = way(&d, r, OneWayTarget::Node(nodes[3]), 0x13, 8, b"abcdefghi");
    assert_eq!(reused.offset(), b.offset());
    assert_ne!(reused.generation(), b.generation());
    assert_eq!(d.free_buffer(r.thread, b), Err(Invalid));
    d.free_buffer(r.thread, a).unwrap();
    assert_eq!(d.read_buffer(r.thread, a, &mut guard), Err(Invalid));
    sent(&d, s, hs[4], 0x14, b"hole-skip");
    let skipped = way(&d, r, OneWayTarget::Node(nodes[4]), 0x14, 32, b"hole-skip");
    sent(&d, s, hs[5], 0x15, b"12345678");
    let filled = way(&d, r, OneWayTarget::Node(nodes[5]), 0x15, 0, b"12345678");
    assert_ne!(filled.generation(), a.generation());

    let cap = peer(&d, 500, 6, true);
    d.bind_arena(cap.conn, 16).unwrap();
    let (node, h) = target(&d, cap, s, 0xb000);
    sent(&d, s, h, 0x0a, b"123456789");
    let full = way(&d, cap, OneWayTarget::Node(node), 0x0a, 0, b"123456789");
    assert_eq!(send(&d, s, h, 0x0b, b"z"), FailedReply);
    d.free_buffer(cap.thread, full).unwrap();
    sent(&d, s, h, 0x0c, b"z");
    let fresh = way(&d, cap, OneWayTarget::Node(node), 0x0c, 0, b"z");
    assert_ne!(fresh.generation(), full.generation());
    assert_eq!(read(&d, r, reused), b"abcdefghi");
    assert_eq!(read(&d, r, skipped), b"hole-skip");
}

#[test]
fn read_buffer_guards_empty_snapshot_and_member_errors() {
    let d = dev();
    let r = peer(&d, 100, 1, true);
    d.bind_arena(r.conn, 128).unwrap();
    let other = member(&d, r, 100, 2);
    let s = peer(&d, 200, 3, false);
    let (node, h) = target(&d, r, s, 0xa000);
    sent(&d, s, h, 0x01, b"");
    let empty = way(&d, r, OneWayTarget::Node(node), 0x01, 0, b"");
    let (mut first, mut second) = (b"hello world".to_vec(), b"second".to_vec());
    sent(&d, s, h, 0x02, &first);
    sent(&d, s, h, 0x03, &second);
    first.fill(b'X');
    second.fill(b'Y');
    d.free_buffer(r.thread, empty).unwrap();
    let buffer = way(&d, r, OneWayTarget::Node(node), 0x02, 8, b"hello world");
    let mut none = [0u8; 0];
    assert_eq!(d.read_buffer(r.thread, buffer, &mut none), Err(Invalid));
    let mut short = [0xAAu8; 4];
    assert_eq!(d.read_buffer(r.thread, buffer, &mut short), Err(Invalid));
    assert_eq!(short, [0xAAu8; 4]);
    let mut exact = [0u8; 11];
    assert_eq!(d.read_buffer(r.thread, buffer, &mut exact), Ok(11));
    assert_eq!(&exact, b"hello world");
    let mut large = [0xEEu8; 16];
    assert_eq!(d.read_buffer(other.thread, buffer, &mut large), Ok(11));
    assert_eq!(&large[..11], b"hello world");
    assert_eq!(&large[11..], &[0xEEu8; 5]);
    let foreign = peer(&dev(), 900, 9, true);
    let stale = d.bind_thread(r.conn, id(100, 4)).unwrap();
    d.retire_thread(stale).unwrap();
    for t in [s.thread, stale] {
        assert_eq!(d.read_buffer(t, buffer, &mut large), Err(Invalid));
        assert_eq!(d.free_buffer(t, buffer), Err(Invalid));
    }
    let cc = d.open_connection(p(700)).unwrap();
    let closed = d.bind_thread(cc, id(700, 5)).unwrap();
    d.close_connection(cc).unwrap();
    for t in [foreign.thread, closed] {
        assert_eq!(d.read_buffer(t, buffer, &mut large), Err(PermissionDenied));
        assert_eq!(d.free_buffer(t, buffer), Err(PermissionDenied));
    }
    assert_eq!(read(&d, r, buffer), b"hello world");
    assert!(!d.call_readable(r.thread).unwrap());
    d.free_buffer(other.thread, buffer).unwrap();
    assert_eq!(d.read_buffer(r.thread, buffer, &mut exact), Err(Invalid));
    let promoted = way(&d, r, OneWayTarget::Node(node), 0x03, 24, b"second");
    d.free_buffer(r.thread, promoted).unwrap();
}

#[test]
fn missing_weak_self_dead_manager_errors_and_sender_queue_limit() {
    let d = dev();
    let s = peer(&d, 200, 2, false);
    assert_eq!(send(&d, s, 0, 0x01, b"x"), DeadReply);
    let r = peer(&d, 100, 1, true);
    d.bind_arena(r.conn, 128).unwrap();
    d.register_context_manager(r.conn, p(100), 0).unwrap();
    assert_eq!(send(&d, r, 0, 0x02, b""), FailedReply);
    let (node, h) = target(&d, r, s, 0xa000);
    assert_eq!(send(&d, s, h + 1, 0x03, b""), FailedReply);
    let w = peer(&d, 300, 3, false);
    let weak = d.acquire_handle(w.conn, node, false).unwrap();
    assert_eq!(send(&d, w, weak, 0x04, b""), FailedReply);
    let own = d.acquire_handle(r.conn, node, true).unwrap();
    assert_eq!(send(&d, r, own, 0x05, b""), FailedReply);
    let owner = peer(&d, 400, 4, false);
    let (_, dead) = target(&d, owner, s, 0xb000);
    d.close_connection(owner.conn).unwrap();
    assert_eq!(send(&d, s, dead, 0x06, b""), DeadReply);
    sent(&d, s, h, 0x11, b"ok");
    let b = way(&d, r, OneWayTarget::Node(node), 0x11, 0, b"ok");
    d.free_buffer(r.thread, b).unwrap();
    for i in 0..256u32 {
        d.send_one_way(s.thread, 999, i, b"").unwrap();
    }
    assert!(d.call_readable(s.thread).unwrap());
    assert_eq!(d.send_one_way(s.thread, h, 1, b"x"), Err(Again));
    assert!(!d.call_readable(r.thread).unwrap());
    for _ in 0..256 {
        assert_eq!(local(&d, s), FailedReply);
    }
    assert!(!d.call_readable(s.thread).unwrap());
    assert_eq!(d.take_call_event(s.thread).unwrap(), None);
    sent(&d, s, h, 0x33, b"ok");
    let b = way(&d, r, OneWayTarget::Node(node), 0x33, 0, b"ok");
    d.free_buffer(r.thread, b).unwrap();
    let md = dev();
    let m = peer(&md, 500, 5, true);
    let mid = md.register_context_manager(m.conn, p(500), 0).unwrap();
    let ms = peer(&md, 600, 6, false);
    assert_eq!(send(&md, ms, 0, 0x07, b"m"), FailedReply);
    md.bind_arena(m.conn, 128).unwrap();
    sent(&md, ms, 0, 0x08, b"mgr");
    let b = way(&md, m, OneWayTarget::Manager(mid), 0x08, 0, b"mgr");
    md.free_buffer(m.thread, b).unwrap();
}

#[test]
fn deferred_and_incoming_limits_with_owed_promotion_and_recovery() {
    let d = dev();
    let r = peer(&d, 100, 1, true);
    d.bind_arena(r.conn, 8192).unwrap();
    let s = peer(&d, 200, 2, false);
    let (nodes, hs): (Vec<_>, Vec<_>) = (0..258u64).map(|i| target(&d, r, s, 0xa000 + i)).unzip();
    sent(&d, s, hs[0], 0, b"0");
    let first = way(&d, r, OneWayTarget::Node(nodes[0]), 0, 0, b"0");
    for k in 1..=256u32 {
        sent(&d, s, hs[0], k, &[k as u8]);
    }
    assert_eq!(send(&d, s, hs[0], 999, b"bad"), FailedReply);
    assert!(!d.call_readable(r.thread).unwrap());
    d.free_buffer(r.thread, first).unwrap();
    sent(&d, s, hs[0], 257, &[1u8]);
    let t0 = OneWayTarget::Node(nodes[0]);
    for k in 1..=257u32 {
        let off = if k == 257 { 0 } else { k * 8 };
        let b = way(&d, r, t0, k, off, &[k as u8]);
        d.free_buffer(r.thread, b).unwrap();
    }
    assert!(!d.call_readable(r.thread).unwrap());

    for (i, &h) in hs.iter().enumerate().take(257).skip(1) {
        sent(&d, s, h, 100 + i as u32, &[i as u8]);
    }
    let n1 = way(&d, r, OneWayTarget::Node(nodes[1]), 101, 0, b"\x01");
    sent(&d, s, hs[1], 555, b"d");
    sent(&d, s, hs[0], 200, b"f");
    assert_eq!(send(&d, s, hs[257], 201, b"n"), FailedReply);
    assert_eq!(send(&d, s, hs[1], 202, b"d"), FailedReply);
    d.free_buffer(r.thread, n1).unwrap();
    assert_eq!(send(&d, s, hs[257], 203, b"n"), FailedReply);
    assert_eq!(send(&d, s, hs[1], 204, b"d"), FailedReply);
    way(&d, r, OneWayTarget::Node(nodes[2]), 102, 8, b"\x02");
    assert_eq!(send(&d, s, hs[257], 205, b"n"), FailedReply);
    way(&d, r, OneWayTarget::Node(nodes[3]), 103, 16, b"\x03");
    sent(&d, s, hs[257], 206, b"n");
    for (i, &n) in nodes.iter().enumerate().take(257).skip(4) {
        let t = OneWayTarget::Node(n);
        let off = ((i - 1) * 8) as u32;
        way(&d, r, t, 100 + i as u32, off, &[i as u8]);
    }
    way(&d, r, OneWayTarget::Node(nodes[0]), 200, 2056, b"f");
    way(&d, r, OneWayTarget::Node(nodes[1]), 555, 2048, b"d");
    let fresh = way(&d, r, OneWayTarget::Node(nodes[257]), 206, 0, b"n");
    assert_ne!(fresh.generation(), n1.generation());
    let mut guard = [0u8; 1];
    assert_eq!(d.read_buffer(r.thread, n1, &mut guard), Err(Invalid));
    assert_eq!(d.free_buffer(r.thread, n1), Err(Invalid));
    assert!(!d.call_readable(r.thread).unwrap());
}

#[test]
fn allocation_count_limit_admits_one_after_head_free_without_phantom() {
    let d = dev();
    let r = peer(&d, 100, 1, true);
    let arena_length = (MAX_REFERENCES * 16) as u32;
    d.bind_arena(r.conn, arena_length).unwrap();
    let s = peer(&d, 200, 2, false);
    let target_count = MAX_REFERENCES / 256;
    let (nodes, handles): (Vec<_>, Vec<_>) = (0..target_count as u64)
        .map(|i| target(&d, r, s, 0xa000 + i * 0x10))
        .unzip();
    let mut heads = Vec::with_capacity(target_count);
    for (index, &handle) in handles.iter().enumerate() {
        let base_offset = (index * 256 * 8) as u32;
        let code = index as u32;
        sent(&d, s, handle, code, b"");
        let node = OneWayTarget::Node(nodes[index]);
        heads.push(way(&d, r, node, code, base_offset, b""));
        for _ in 0..255 {
            sent(&d, s, handle, code, b"");
        }
    }
    assert!(!d.call_readable(r.thread).unwrap());
    assert_eq!(send(&d, s, handles[0], 0xee, b""), FailedReply);
    assert!(!d.call_readable(r.thread).unwrap());
    assert_eq!(d.take_call_event(r.thread).unwrap(), None);
    assert!(!d.call_readable(s.thread).unwrap());
    assert_eq!(d.take_call_event(s.thread).unwrap(), None);
    d.free_buffer(r.thread, heads[0]).unwrap();
    assert!(d.call_readable(r.thread).unwrap());
    sent(&d, s, handles[0], 0xaa, b"");
    assert_eq!(send(&d, s, handles[0], 0xbb, b""), FailedReply);
    assert!(!d.call_readable(s.thread).unwrap());
    assert_eq!(d.take_call_event(s.thread).unwrap(), None);
    let successor = way(&d, r, OneWayTarget::Node(nodes[0]), 0, 8, b"");
    assert!(!d.call_readable(r.thread).unwrap());
    assert_eq!(d.take_call_event(r.thread).unwrap(), None);
    d.free_buffer(r.thread, successor).unwrap();
    let next = way(&d, r, OneWayTarget::Node(nodes[0]), 0, 16, b"");
    d.free_buffer(r.thread, next).unwrap();
}
