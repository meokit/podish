//! B36b7/8 death command wire acceptance through `BinderDevice::apply_command`.
//!
//! `RequestDeath` and `ClearDeath` carry a handle plus cookie, while
//! `DeadBinderDone` carries only a cookie. Once a prior watch finishes, a
//! repeated clear or acknowledgement with the same cookie cannot be
//! distinguished on the wire from the next eligible watch of that holder: the
//! commands match the oldest eligible still-active or delivered watch of the
//! calling connection, never a global or registration-order first match.

use crate::binder::NodeNotificationKind::{Acquire, IncRefs};
use crate::binder::{
    consume_commands, BinderCommand, BinderDevice, BinderError, ConnectionHandle, DeathEventKind,
    DeathWatchId, ProcessIdentity, ThreadHandle, ThreadIdentity,
};

const BC_REQUEST_DEATH_NOTIFICATION: u32 = 0x400c_630e;
const BC_CLEAR_DEATH_NOTIFICATION: u32 = 0x400c_630f;
const BC_DEAD_BINDER_DONE: u32 = 0x4008_6310;
const DEAD: DeathEventKind = DeathEventKind::DeadBinder;
const CLEARED: DeathEventKind = DeathEventKind::ClearDeathDone;
const INVALID: BinderError = BinderError::Invalid;
const DENIED: BinderError = BinderError::PermissionDenied;
type Conn = ConnectionHandle;

fn process(tgid: i32) -> ProcessIdentity {
    ProcessIdentity::new(tgid, 1).unwrap()
}

fn open(d: &BinderDevice, o: ProcessIdentity) -> Conn {
    d.open_connection(o).unwrap()
}

fn ident(o: ProcessIdentity, tid: i32) -> ThreadIdentity {
    ThreadIdentity::new(tid, 1, o).unwrap()
}

fn bind(d: &BinderDevice, c: Conn, o: ProcessIdentity, tid: i32) -> ThreadHandle {
    d.bind_thread(c, ident(o, tid)).unwrap()
}

fn request(handle: u32, cookie: u64) -> BinderCommand {
    BinderCommand::RequestDeath { handle, cookie }
}

fn clear(handle: u32, cookie: u64) -> BinderCommand {
    BinderCommand::ClearDeath { handle, cookie }
}

fn done(cookie: u64) -> BinderCommand {
    BinderCommand::DeadBinderDone(cookie)
}

fn err(d: &BinderDevice, m: ThreadHandle, c: BinderCommand, e: BinderError) {
    assert_eq!(d.apply_command(m, c), Err(e));
}

fn none(d: &BinderDevice, holder: Conn) {
    assert_eq!(d.take_death_event(holder), Ok(None));
}

fn take(d: &BinderDevice, holder: Conn, kind: DeathEventKind, cookie: u64) -> DeathWatchId {
    let e = d.take_death_event(holder).unwrap().unwrap();
    assert_eq!((e.kind, e.cookie), (kind, cookie));
    e.watch
}

fn death_bytes(opcode: u32, handle: u32, cookie: u64) -> Vec<u8> {
    let mut b = opcode.to_le_bytes().to_vec();
    b.extend_from_slice(&handle.to_le_bytes());
    b.extend_from_slice(&cookie.to_le_bytes());
    b
}

fn done_bytes(cookie: u64) -> Vec<u8> {
    let mut b = BC_DEAD_BINDER_DONE.to_le_bytes().to_vec();
    b.extend_from_slice(&cookie.to_le_bytes());
    b
}

fn drive(d: &BinderDevice, m: ThreadHandle, bytes: &[u8], cursor: &mut u64) -> Result<(), i32> {
    consume_commands(
        bytes.len() as u64,
        cursor,
        |offset, dst| {
            let start = usize::try_from(offset).unwrap();
            let Some(src) = bytes.get(start..start + dst.len()) else {
                return false;
            };
            dst.copy_from_slice(src);
            true
        },
        |c| d.apply_command(m, c).map_err(BinderError::errno),
    )
}

fn node_handle(d: &BinderDevice, owner: Conn, holder: Conn, pointer: u64) -> u32 {
    let node = d.export_node(owner, pointer, 1, 0).unwrap();
    let handle = d.acquire_handle(holder, node, true).unwrap();
    let events = d.take_owner_notifications(owner).unwrap();
    assert_eq!(events.len(), 2);
    for (event, kind) in events.into_iter().zip([IncRefs, Acquire]) {
        assert_eq!(event.kind, kind);
        d.acknowledge_owner_notification(owner, event.id).unwrap();
    }
    handle
}

#[test]
fn packed_manager_restart_stream_and_ack_before_delivery_retry() {
    let d = BinderDevice::new(0x3f).unwrap();
    let owner = process(100);
    let manager = open(&d, owner);
    d.register_context_manager(manager, owner, 1000).unwrap();
    let holder = open(&d, owner);
    let member = bind(&d, holder, owner, 10);
    let mut cursor = 0;
    let req = death_bytes(BC_REQUEST_DEATH_NOTIFICATION, 0, 42);
    assert_eq!(drive(&d, member, &req, &mut cursor), Ok(()));
    d.close_connection(manager).unwrap();

    let manager = open(&d, owner);
    d.register_context_manager(manager, owner, 1000).unwrap();
    let req = death_bytes(BC_REQUEST_DEATH_NOTIFICATION, 0, 43);
    let mut cursor = 0;
    assert_eq!(drive(&d, member, &req, &mut cursor), Ok(()));

    // Clear commits and defers; the following ack fails before delivery and
    // preserves the cursor for the retry of the same packed buffer.
    let mut packed = death_bytes(BC_CLEAR_DEATH_NOTIFICATION, 0, 42);
    packed.extend_from_slice(&done_bytes(42));
    let mut cursor = 0;
    assert_eq!(
        drive(&d, member, &packed, &mut cursor),
        Err(BinderError::Invalid.errno())
    );
    assert_eq!(cursor, 16);
    let watch_42 = take(&d, holder, DEAD, 42);
    none(&d, holder);
    assert_eq!(drive(&d, member, &packed, &mut cursor), Ok(()));
    assert_eq!(cursor, 28);
    assert_eq!(take(&d, holder, CLEARED, 42), watch_42);
    none(&d, holder);

    d.close_connection(manager).unwrap();
    let watch_43 = take(&d, holder, DEAD, 43);
    let mut packed = done_bytes(43);
    packed.extend_from_slice(&death_bytes(BC_CLEAR_DEATH_NOTIFICATION, 0, 43));
    let mut cursor = 0;
    assert_eq!(drive(&d, member, &packed, &mut cursor), Ok(()));
    assert_eq!(cursor, packed.len() as u64);
    assert_eq!(take(&d, holder, CLEARED, 43), watch_43);
    none(&d, holder);
}

#[test]
fn fifo_delivery_order_and_out_of_order_typed_ack_with_equal_cookies() {
    let d = BinderDevice::new(0x3f).unwrap();
    let owner = process(100);
    let holder = open(&d, owner);
    let member = bind(&d, holder, owner, 10);
    let (a, b, c) = (open(&d, owner), open(&d, owner), open(&d, owner));
    let ha = node_handle(&d, a, holder, 0x1100);
    let hb = node_handle(&d, b, holder, 0x1200);
    let hc = node_handle(&d, c, holder, 0x1300);
    for handle in [ha, hb, hc] {
        d.apply_command(member, request(handle, 7)).unwrap();
    }
    err(&d, member, request(ha, 7), BinderError::Busy);

    // Nodes die in reverse registration order C, B, A.
    for conn in [c, b, a] {
        d.close_connection(conn).unwrap();
    }
    err(&d, member, done(7), INVALID);
    let wc = take(&d, holder, DEAD, 7);
    let wb = take(&d, holder, DEAD, 7);
    let wa = take(&d, holder, DEAD, 7);
    none(&d, holder);
    assert!(wa.generation() < wb.generation() && wb.generation() < wc.generation());

    // The oldest actually delivered watch is C, not registration-oldest A.
    d.apply_command(member, done(7)).unwrap();
    assert_eq!(d.acknowledge_death(wc, 7), Err(INVALID));
    // A typed acknowledgement consumes a newer delivered watch out of order.
    d.acknowledge_death(wa, 7).unwrap();
    d.apply_command(member, done(7)).unwrap();
    assert_eq!(d.acknowledge_death(wb, 7), Err(INVALID));
    err(&d, member, done(7), INVALID);
    err(&d, member, clear(ha, 8), INVALID);
    for (handle, watch) in [(ha, wa), (hb, wb), (hc, wc)] {
        assert_eq!(d.apply_command(member, clear(handle, 7)), Ok(()));
        assert_eq!(take(&d, holder, CLEARED, 7), watch);
        none(&d, holder);
    }

    // A watch on an already closed node owner queues its death immediately.
    let node_owner = open(&d, owner);
    let dead_handle = node_handle(&d, node_owner, holder, 0x1400);
    d.close_connection(node_owner).unwrap();
    d.apply_command(member, request(dead_handle, 9)).unwrap();
    err(&d, member, request(dead_handle, 9), BinderError::Busy);
    let dead = take(&d, holder, DEAD, 9);
    none(&d, holder);
    d.apply_command(member, done(9)).unwrap();
    d.apply_command(member, clear(dead_handle, 9)).unwrap();
    assert_eq!(take(&d, holder, CLEARED, 9), dead);
    none(&d, holder);
}

#[test]
fn same_cookie_manager_generations_deferred_clear_stays_on_oldest() {
    let d = BinderDevice::new(0x3f).unwrap();
    let owner = process(100);
    let holder = open(&d, owner);
    let member = bind(&d, holder, owner, 10);
    let manager = open(&d, owner);
    d.register_context_manager(manager, owner, 1000).unwrap();
    d.apply_command(member, request(0, 42)).unwrap();
    d.close_connection(manager).unwrap();

    let manager = open(&d, owner);
    d.register_context_manager(manager, owner, 1000).unwrap();
    d.apply_command(member, request(0, 42)).unwrap();
    d.apply_command(member, clear(0, 42)).unwrap();
    err(&d, member, clear(0, 42), INVALID);

    let old = take(&d, holder, DEAD, 42);
    none(&d, holder);
    d.apply_command(member, done(42)).unwrap();
    assert_eq!(take(&d, holder, CLEARED, 42), old);
    none(&d, holder);

    d.close_connection(manager).unwrap();
    let new = take(&d, holder, DEAD, 42);
    assert!(old.generation() < new.generation());
    d.apply_command(member, done(42)).unwrap();
    none(&d, holder);
    d.apply_command(member, clear(0, 42)).unwrap();
    assert_eq!(take(&d, holder, CLEARED, 42), new);
    none(&d, holder);
}

#[test]
fn member_resolution_errors_and_holder_scoped_wire_resolution() {
    let d = BinderDevice::new(0x3f).unwrap();
    let owner = process(100);
    let h1 = open(&d, owner);
    let m1 = bind(&d, h1, owner, 10);
    let h2 = open(&d, owner);
    let m2 = bind(&d, h2, owner, 20);
    err(&d, m1, request(0, 55), INVALID);
    err(&d, m1, request(999, 55), INVALID);
    err(&d, m1, clear(0, 55), INVALID);
    err(&d, m1, done(55), INVALID);
    none(&d, h1);

    let manager = open(&d, owner);
    d.register_context_manager(manager, owner, 1000).unwrap();
    d.apply_command(m1, request(0, 55)).unwrap();
    err(&d, m1, request(0, 55), BinderError::Busy);
    err(&d, m1, request(0, 56), BinderError::Busy);
    d.apply_command(m2, request(0, 55)).unwrap();
    err(&d, m1, clear(0, 56), INVALID);
    err(&d, m1, done(55), INVALID);
    none(&d, h1);

    let other = BinderDevice::new(0x3e).unwrap();
    let foreign_owner = process(200);
    let foreign_conn = open(&other, foreign_owner);
    let foreign = bind(&other, foreign_conn, foreign_owner, 30);
    err(&d, foreign, request(0, 55), DENIED);
    err(&d, foreign, done(55), DENIED);
    err(&other, m1, request(0, 55), DENIED);

    let closed_conn = open(&d, owner);
    let closed = bind(&d, closed_conn, owner, 31);
    d.close_connection(closed_conn).unwrap();
    err(&d, closed, request(0, 88), DENIED);
    err(&d, closed, clear(0, 88), DENIED);
    err(&d, closed, done(88), DENIED);

    let rebound = open(&d, owner);
    let task = ident(owner, 40);
    let stale = d.bind_thread(rebound, task).unwrap();
    d.exit_thread(rebound, task).unwrap();
    err(&d, stale, request(0, 77), INVALID);
    let fresh = d.bind_thread(rebound, task).unwrap();
    assert_ne!(fresh, stale);
    err(&d, stale, request(0, 77), INVALID);
    d.apply_command(fresh, request(0, 77)).unwrap();
    err(&d, stale, clear(0, 77), INVALID);
    err(&d, stale, done(77), INVALID);
    d.apply_command(fresh, clear(0, 77)).unwrap();
    take(&d, rebound, CLEARED, 77);
    none(&d, rebound);

    // Equal cookies across holders and targets resolve the calling holder's
    // oldest actually delivered watch, not registration order.
    let node_owner = open(&d, owner);
    let dead_handle = node_handle(&d, node_owner, h1, 0x1500);
    d.apply_command(m1, request(dead_handle, 55)).unwrap();
    d.close_connection(node_owner).unwrap();
    d.close_connection(manager).unwrap();
    let w_ord = take(&d, h1, DEAD, 55);
    let w1 = take(&d, h1, DEAD, 55);
    let w2 = take(&d, h2, DEAD, 55);
    assert!(w1.generation() < w_ord.generation());
    err(&d, m1, done(56), INVALID);
    d.apply_command(m1, done(55)).unwrap();
    assert_eq!(d.acknowledge_death(w_ord, 55), Err(INVALID));
    d.apply_command(m1, done(55)).unwrap();
    assert_eq!(d.acknowledge_death(w1, 55), Err(INVALID));
    d.apply_command(m2, done(55)).unwrap();
    assert_eq!(d.acknowledge_death(w2, 55), Err(INVALID));
    err(&d, m1, clear(0, 56), INVALID);
    d.apply_command(m1, clear(dead_handle, 55)).unwrap();
    assert_eq!(take(&d, h1, CLEARED, 55), w_ord);
    d.apply_command(m1, clear(0, 55)).unwrap();
    assert_eq!(take(&d, h1, CLEARED, 55), w1);
    none(&d, h1);
    err(&d, m2, clear(0, 56), INVALID);
    d.apply_command(m2, clear(0, 55)).unwrap();
    assert_eq!(take(&d, h2, CLEARED, 55), w2);
    none(&d, h2);
}
