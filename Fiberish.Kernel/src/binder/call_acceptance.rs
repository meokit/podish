//! B36b9-11 acceptance for synchronous call frames, exact reply routing and
//! typed call events in the zero-size, zero-flag transaction protocol.

use crate::binder::{
    consume_commands, BinderDevice, BinderError, CallEvent, CallId, ConnectionHandle,
    ProcessIdentity, ThreadHandle, ThreadIdentity,
};

const BC_TRANSACTION: u32 = 0x4040_6300;
const BC_REPLY: u32 = 0x4040_6301;
const BC_TRANSACTION_SG: u32 = 0x4048_6311;
const BC_REPLY_SG: u32 = 0x4048_6312;
const BC_FREE_BUFFER: u32 = 0x4008_6303;
const BC_ENTER_LOOPER: u32 = 0x630c;
const BC_EXIT_LOOPER: u32 = 0x630d;

fn dev() -> BinderDevice {
    BinderDevice::new(0x3f).unwrap()
}

fn p(tgid: i32) -> ProcessIdentity {
    ProcessIdentity::new(tgid, 1).unwrap()
}

fn id(tid: i32, o: ProcessIdentity) -> ThreadIdentity {
    ThreadIdentity::new(tid, 1, o).unwrap()
}

fn bind(d: &BinderDevice, o: ProcessIdentity, tid: i32) -> (ConnectionHandle, ThreadHandle) {
    let c = d.open_connection(o).unwrap();
    (c, d.bind_thread(c, id(tid, o)).unwrap())
}

fn manager(d: &BinderDevice, o: ProcessIdentity, tid: i32) -> (ConnectionHandle, ThreadHandle) {
    let (c, t) = bind(d, o, tid);
    d.enter_looper(t).unwrap();
    d.register_context_manager(c, o, 0).unwrap();
    (c, t)
}

fn wire(op: u32, sg: bool, handle: u32, code: u32, flags: u32, data: u64, offsets: u64) -> Vec<u8> {
    let len = if sg { 72 } else { 64 };
    let mut raw = vec![0u8; 4 + len];
    raw[..4].copy_from_slice(&op.to_le_bytes());
    raw[4..8].copy_from_slice(&handle.to_le_bytes());
    raw[4 + 16..4 + 20].copy_from_slice(&code.to_le_bytes());
    raw[4 + 20..4 + 24].copy_from_slice(&flags.to_le_bytes());
    raw[4 + 32..4 + 40].copy_from_slice(&data.to_le_bytes());
    raw[4 + 40..4 + 48].copy_from_slice(&offsets.to_le_bytes());
    raw[4 + 48..4 + 56].copy_from_slice(&0x1000u64.to_le_bytes());
    raw[4 + 56..4 + 64].copy_from_slice(&0x2000u64.to_le_bytes());
    raw
}

fn apply_raw(d: &BinderDevice, t: ThreadHandle, raw: &[u8], consumed: &mut u64) -> Result<(), i32> {
    consume_commands(
        raw.len() as u64,
        consumed,
        |o, b| {
            usize::try_from(o)
                .ok()
                .and_then(|s| raw.get(s..s.checked_add(b.len())?))
                .map(|src| b.copy_from_slice(src))
                .is_some()
        },
        |cmd| d.apply_command(t, cmd).map_err(BinderError::errno),
    )
}

fn apply_ok(d: &BinderDevice, t: ThreadHandle, raw: &[u8]) {
    let mut consumed = 0;
    apply_raw(d, t, raw, &mut consumed).unwrap();
    assert_eq!(consumed, raw.len() as u64);
}

fn rejected(d: &BinderDevice, t: ThreadHandle, raw: &[u8]) {
    let mut consumed = 0;
    assert_eq!(
        apply_raw(d, t, raw, &mut consumed),
        Err(BinderError::Unsupported.errno())
    );
    assert_eq!(consumed, 0);
}

fn send(d: &BinderDevice, t: ThreadHandle, handle: u32, code: u32) {
    apply_ok(d, t, &wire(BC_TRANSACTION, false, handle, code, 0, 0, 0));
}

fn reply(d: &BinderDevice, t: ThreadHandle, code: u32) {
    apply_ok(d, t, &wire(BC_REPLY, false, 0, code, 0, 0, 0));
}

fn event(d: &BinderDevice, t: ThreadHandle) -> Option<CallEvent> {
    d.take_call_event(t).unwrap()
}

fn frames(d: &BinderDevice, t: ThreadHandle) -> (usize, bool) {
    let i = d.thread_info(t).unwrap();
    (i.frame_depth, i.waiting_for_reply)
}

fn quiet(d: &BinderDevice, t: ThreadHandle) {
    assert!(!d.call_readable(t).unwrap());
    assert_eq!(event(d, t), None);
}

fn quiescent(d: &BinderDevice, t: ThreadHandle, depth: usize, waiting: bool) {
    assert_eq!(frames(d, t), (depth, waiting));
    quiet(d, t);
}

fn incoming(d: &BinderDevice, t: ThreadHandle, sender: ThreadHandle, code: u32) -> CallId {
    let Some(CallEvent::Transaction {
        call,
        sender: s,
        code: c,
    }) = event(d, t)
    else {
        panic!("expected transaction on {t:?}");
    };
    assert_eq!((s, c), (sender, code));
    assert_eq!(call.device(), d.id());
    assert!(call.generation() > 0);
    call
}

fn got_reply(d: &BinderDevice, t: ThreadHandle, call: CallId, code: u32) {
    assert_eq!(event(d, t), Some(CallEvent::Reply { call, code }));
}

fn strong(d: &BinderDevice, owner: ConnectionHandle, holder: ConnectionHandle, ptr: u64) -> u32 {
    let n = d.export_node(owner, ptr, ptr ^ 0x55, 0).unwrap();
    d.acquire_handle(holder, n, true).unwrap()
}

fn denied<T>(r: Result<T, BinderError>) {
    assert!(matches!(r, Err(BinderError::PermissionDenied)));
}

#[test]
fn real_wire_transaction_reply_and_reply_errors() {
    let d = dev();
    let (_, mt) = manager(&d, p(100), 1);
    let (_, st) = bind(&d, p(200), 2);
    let raw = wire(BC_TRANSACTION, false, 0, 0x1122_3344, 0, 0, 0);
    apply_ok(&d, st, &raw);
    assert!(d.call_readable(st).unwrap());
    assert_eq!(frames(&d, st), (1, true));
    assert_eq!(event(&d, st), Some(CallEvent::TransactionComplete));
    quiescent(&d, st, 1, true);
    let call = incoming(&d, mt, st, 0x1122_3344);
    for raw in [
        wire(BC_REPLY, false, 0, 0x31, 1, 0, 0),
        wire(BC_REPLY, false, 0, 0x32, 0, 4, 0),
        wire(BC_REPLY_SG, true, 0, 0x33, 0, 0, 0),
    ] {
        rejected(&d, mt, &raw);
        quiescent(&d, mt, 1, false);
    }
    reply(&d, st, 0x77);
    assert_eq!(event(&d, st), Some(CallEvent::FailedReply));
    quiescent(&d, st, 1, true);
    let raw = wire(BC_REPLY, false, 0, 0x5566_7788, 0, 0, 0);
    apply_ok(&d, mt, &raw);
    assert_eq!(event(&d, mt), Some(CallEvent::TransactionComplete));
    reply(&d, mt, 0x88);
    assert_eq!(event(&d, mt), Some(CallEvent::FailedReply));
    quiescent(&d, mt, 0, false);
    got_reply(&d, st, call, 0x5566_7788);
    quiescent(&d, st, 0, false);
}

#[test]
fn nested_callback_reaches_waiting_non_looper_not_other_looper() {
    let d = dev();
    let (bc, bt) = bind(&d, p(100), 1);
    d.enter_looper(bt).unwrap();
    let ao = p(200);
    let (ac, at) = bind(&d, ao, 2);
    let a2 = d.bind_thread(ac, id(3, ao)).unwrap();
    d.enter_looper(a2).unwrap();
    let outer = strong(&d, bc, ac, 0xb000);
    let callback = strong(&d, ac, bc, 0xa000);
    send(&d, at, outer, 0x101);
    assert_eq!(frames(&d, at), (1, true));
    let c1 = incoming(&d, bt, at, 0x101);
    send(&d, bt, callback, 0x202);
    assert_eq!(frames(&d, bt), (2, true));
    quiet(&d, a2);
    assert_eq!(event(&d, at), Some(CallEvent::TransactionComplete));
    let c2 = incoming(&d, at, bt, 0x202);
    assert!(c1 != c2);
    assert_eq!(frames(&d, at), (2, false));
    reply(&d, at, 0x303);
    assert_eq!(frames(&d, at), (1, true));
    assert_eq!(event(&d, at), Some(CallEvent::TransactionComplete));
    assert_eq!(event(&d, bt), Some(CallEvent::TransactionComplete));
    got_reply(&d, bt, c2, 0x303);
    assert_eq!(frames(&d, bt), (1, false));
    reply(&d, bt, 0x404);
    assert_eq!(event(&d, bt), Some(CallEvent::TransactionComplete));
    quiescent(&d, bt, 0, false);
    quiet(&d, a2);
    assert_eq!(frames(&d, at), (1, true));
    assert!(d.call_readable(at).unwrap());
    got_reply(&d, at, c1, 0x404);
    quiescent(&d, at, 0, false);
}

#[test]
fn three_hop_ancestor_callback_unwinds_frames_in_reverse() {
    let d = dev();
    let (bc, bt) = manager(&d, p(100), 1);
    let (ac, at) = bind(&d, p(200), 2);
    let (cc, ct) = bind(&d, p(300), 3);
    d.enter_looper(ct).unwrap();
    let h_bc = strong(&d, cc, bc, 0xc000);
    let h_ca = strong(&d, ac, cc, 0xa000);
    send(&d, at, 0, 0x11);
    let c1 = incoming(&d, bt, at, 0x11);
    send(&d, bt, h_bc, 0x22);
    assert_eq!(frames(&d, bt), (2, true));
    let c2 = incoming(&d, ct, bt, 0x22);
    send(&d, ct, h_ca, 0x33);
    assert_eq!(frames(&d, ct), (2, true));
    assert_eq!(event(&d, at), Some(CallEvent::TransactionComplete));
    let c3 = incoming(&d, at, ct, 0x33);
    assert!(c1 != c2 && c2 != c3 && c1 != c3);
    assert_eq!(frames(&d, at), (2, false));
    reply(&d, at, 0x44);
    assert_eq!(event(&d, ct), Some(CallEvent::TransactionComplete));
    got_reply(&d, ct, c3, 0x44);
    assert_eq!(frames(&d, ct), (1, false));
    reply(&d, ct, 0x55);
    assert_eq!(event(&d, ct), Some(CallEvent::TransactionComplete));
    quiescent(&d, ct, 0, false);
    assert_eq!(event(&d, bt), Some(CallEvent::TransactionComplete));
    got_reply(&d, bt, c2, 0x55);
    assert_eq!(frames(&d, bt), (1, false));
    reply(&d, bt, 0x66);
    assert_eq!(event(&d, bt), Some(CallEvent::TransactionComplete));
    quiescent(&d, bt, 0, false);
    assert_eq!(frames(&d, at), (1, true));
    assert_eq!(event(&d, at), Some(CallEvent::TransactionComplete));
    got_reply(&d, at, c1, 0x66);
    quiescent(&d, at, 0, false);
}

#[test]
fn two_senders_and_local_priority_over_process_work() {
    let d = dev();
    let o = p(100);
    let mc = d.open_connection(o).unwrap();
    d.register_context_manager(mc, o, 0).unwrap();
    d.set_max_threads(mc, 1).unwrap();
    let m1 = d.bind_thread(mc, id(1, o)).unwrap();
    d.register_looper(m1).unwrap();
    let m2 = d.bind_thread(mc, id(2, o)).unwrap();
    let so = p(200);
    let sc = d.open_connection(so).unwrap();
    let s1 = d.bind_thread(sc, id(3, so)).unwrap();
    let s2 = d.bind_thread(sc, id(4, so)).unwrap();
    send(&d, s1, 0, 0x1111);
    assert_eq!(event(&d, s1), Some(CallEvent::TransactionComplete));
    quiet(&d, m2);
    let c1 = incoming(&d, m1, s1, 0x1111);
    send(&d, s2, 0, 0x2222);
    assert_eq!(event(&d, s2), Some(CallEvent::TransactionComplete));
    assert_eq!((frames(&d, s1), frames(&d, s2)), ((1, true), (1, true)));
    quiet(&d, m1);
    reply(&d, m1, 0xaaaa);
    assert_eq!(frames(&d, m1), (0, false));
    assert_eq!(event(&d, m1), Some(CallEvent::TransactionComplete));
    assert_eq!((frames(&d, s1), frames(&d, s2)), ((1, true), (1, true)));
    assert!(d.call_readable(s1).unwrap());
    quiet(&d, s2);
    got_reply(&d, s1, c1, 0xaaaa);
    quiescent(&d, s1, 0, false);
    assert_eq!(frames(&d, s2), (1, true));
    quiet(&d, s2);
    assert!(d.call_readable(m1).unwrap());
    let c2 = incoming(&d, m1, s2, 0x2222);
    assert!(c1 != c2);
    reply(&d, m1, 0xbbbb);
    assert_eq!(frames(&d, m1), (0, false));
    assert_eq!(event(&d, m1), Some(CallEvent::TransactionComplete));
    assert_eq!(frames(&d, s2), (1, true));
    assert!(d.call_readable(s2).unwrap());
    quiet(&d, s1);
    got_reply(&d, s2, c2, 0xbbbb);
    quiescent(&d, s2, 0, false);
    quiescent(&d, m1, 0, false);
}

#[test]
fn send_errors_emit_exact_failed_or_dead_replies() {
    let d = dev();
    let (c, t) = bind(&d, p(100), 1);
    let h = strong(&d, c, c, 0x1000);
    let (dest, _) = bind(&d, p(200), 2);
    let nw = d.export_node(dest, 0x2000, 2, 0).unwrap();
    let weak = d.acquire_handle(t.connection(), nw, false).unwrap();
    let hs = strong(&d, dest, t.connection(), 0x3000);
    send(&d, t, weak, 0x24);
    assert_eq!(event(&d, t), Some(CallEvent::FailedReply));
    quiescent(&d, t, 0, false);
    d.close_connection(dest).unwrap();
    for (handle, code, e) in [
        (h, 0x11, CallEvent::FailedReply),
        (0, 0x22, CallEvent::DeadReply),
        (77, 0x23, CallEvent::FailedReply),
        (weak, 0x25, CallEvent::FailedReply),
        (hs, 0x26, CallEvent::DeadReply),
    ] {
        send(&d, t, handle, code);
        assert_eq!(event(&d, t), Some(e));
    }
    quiescent(&d, t, 0, false);
    let (_, mt) = manager(&d, p(300), 3);
    let (_, s) = bind(&d, p(400), 4);
    send(&d, s, 0, 0x31);
    send(&d, s, 0, 0x32);
    assert_eq!(frames(&d, s), (1, true));
    assert_eq!(event(&d, s), Some(CallEvent::TransactionComplete));
    assert_eq!(event(&d, s), Some(CallEvent::FailedReply));
    quiescent(&d, s, 1, true);
    let c1 = incoming(&d, mt, s, 0x31);
    send(&d, mt, 0, 0x33);
    assert_eq!(event(&d, mt), Some(CallEvent::FailedReply));
    quiescent(&d, mt, 1, false);
    reply(&d, mt, 0x34);
    assert_eq!(event(&d, mt), Some(CallEvent::TransactionComplete));
    quiescent(&d, mt, 0, false);
    got_reply(&d, s, c1, 0x34);
}

#[test]
fn unsupported_send_shapes_leave_cursor_and_routing_unchanged() {
    let d = dev();
    let (_, mt) = manager(&d, p(100), 1);
    let (_, st) = bind(&d, p(200), 2);
    let bad = [
        wire(BC_TRANSACTION, false, 0, 0x11, 0, 4, 0),
        wire(BC_TRANSACTION, false, 0, 0x12, 0, 0, 8),
        wire(BC_TRANSACTION, false, 0, 0x13, 1, 0, 0),
        wire(BC_TRANSACTION, false, 0, 0x14, 2, 0, 0),
        wire(BC_TRANSACTION_SG, true, 0, 0x15, 0, 0, 0),
    ];
    for raw in &bad {
        rejected(&d, st, raw);
    }
    let mut free = BC_FREE_BUFFER.to_le_bytes().to_vec();
    free.extend_from_slice(&0x1000u64.to_le_bytes());
    rejected(&d, st, &free);
    quiescent(&d, st, 0, false);
    quiet(&d, mt);
}

#[test]
fn unsupported_after_committed_prefix_stops_without_apply() {
    let d = dev();
    let (_, t) = bind(&d, p(100), 1);
    let mut raw = BC_ENTER_LOOPER.to_le_bytes().to_vec();
    raw.extend_from_slice(&wire(BC_TRANSACTION, false, 0, 0x11, 0, 4, 0));
    raw.extend_from_slice(&BC_EXIT_LOOPER.to_le_bytes());
    let mut consumed = 0;
    assert_eq!(
        apply_raw(&d, t, &raw, &mut consumed),
        Err(BinderError::Unsupported.errno())
    );
    assert_eq!(consumed, 4);
    let info = d.thread_info(t).unwrap();
    assert!(info.looper);
    assert!(!info.registered);
    quiescent(&d, t, 0, false);
}

#[test]
fn call_queries_require_exact_live_membership() {
    let (d, other) = (dev(), dev());
    let owner = p(100);
    let (_, foreign) = bind(&other, owner, 1);
    denied(d.call_readable(foreign));
    denied(d.take_call_event(foreign));
    let ident = id(2, owner);
    let (c, t) = bind(&d, owner, 2);
    assert!(!d.call_readable(t).unwrap());
    assert_eq!(d.take_call_event(t).unwrap(), None);
    d.exit_thread(c, ident).unwrap();
    assert_eq!(d.call_readable(t).unwrap_err(), BinderError::Invalid);
    assert_eq!(d.take_call_event(t).unwrap_err(), BinderError::Invalid);
    let fresh = d.bind_thread(c, ident).unwrap();
    assert!(fresh != t);
    assert_eq!(d.call_readable(t).unwrap_err(), BinderError::Invalid);
    assert_eq!(d.take_call_event(t).unwrap_err(), BinderError::Invalid);
    let (closed_c, closed_t) = bind(&d, owner, 3);
    d.close_connection(closed_c).unwrap();
    denied(d.call_readable(closed_t));
    denied(d.take_call_event(closed_t));
    assert_eq!(BinderError::Again.errno(), -11);
}
