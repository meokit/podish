//! B36b5-6 acceptance for `BinderDevice::apply_command` and the typed stream.
//!
//! The guest wire cannot distinguish a replay carrying the same pointer,
//! cookie and kind after a later delivery; each cycle here gets its own
//! delivery before acknowledgement.

use crate::binder::NodeNotificationKind::{Acquire, DecRefs, IncRefs, Release};
use crate::binder::{
    consume_commands, BinderCommand, BinderDevice, BinderError, BinderResult, ConnectionHandle,
    NodeId, NodeNotificationKind, OwnerNotification, ProcessIdentity, ThreadHandle, ThreadIdentity,
};
use std::fmt::Debug;

const BC_INCREFS: u32 = 0x4004_6304;
const BC_ACQUIRE: u32 = 0x4004_6305;
const BC_RELEASE: u32 = 0x4004_6306;
const BC_DECREFS: u32 = 0x4004_6307;
const BC_INCREFS_DONE: u32 = 0x4010_6308;
const BC_ACQUIRE_DONE: u32 = 0x4010_6309;
const BC_FREE_BUFFER: u32 = 0x4008_6303;
const BC_REGISTER_LOOPER: u32 = 0x630b;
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

fn live(d: &BinderDevice, o: ProcessIdentity, tid: i32) -> (ConnectionHandle, ThreadHandle) {
    let c = d.open_connection(o).unwrap();
    (c, d.bind_thread(c, id(tid, o)).unwrap())
}

fn put32(out: &mut Vec<u8>, v: u32) {
    out.extend_from_slice(&v.to_le_bytes());
}

fn put64(out: &mut Vec<u8>, v: u64) {
    out.extend_from_slice(&v.to_le_bytes());
}

fn ref_op(out: &mut Vec<u8>, op: u32, handle: u32) {
    put32(out, op);
    put32(out, handle);
}

fn done_op(out: &mut Vec<u8>, op: u32, pointer: u64, cookie: u64) {
    put32(out, op);
    put64(out, pointer);
    put64(out, cookie);
}

fn copy_raw(raw: &[u8], offset: u64, out: &mut [u8]) -> bool {
    usize::try_from(offset)
        .ok()
        .and_then(|s| raw.get(s..s.checked_add(out.len())?))
        .map(|src| out.copy_from_slice(src))
        .is_some()
}

fn apply_raw(d: &BinderDevice, t: ThreadHandle, raw: &[u8], consumed: &mut u64) -> Result<(), i32> {
    consume_commands(
        raw.len() as u64,
        consumed,
        |o, b| copy_raw(raw, o, b),
        |cmd| d.apply_command(t, cmd).map_err(BinderError::errno),
    )
}

fn kinds(n: &[OwnerNotification]) -> Vec<NodeNotificationKind> {
    n.iter().map(|e| e.kind).collect()
}

fn take(d: &BinderDevice, c: ConnectionHandle) -> Vec<OwnerNotification> {
    d.take_owner_notifications(c).unwrap()
}

fn invalid<T: Debug>(r: BinderResult<T>) {
    assert_eq!(r.unwrap_err(), BinderError::Invalid);
}

fn denied<T: Debug>(r: BinderResult<T>) {
    assert_eq!(r.unwrap_err(), BinderError::PermissionDenied);
}

fn state(d: &BinderDevice, c: ConnectionHandle, h: u32) -> (i32, i32, i32) {
    let i = d.handle_info(c, h).unwrap();
    (i.strong_count, i.weak_count, i.transfer_strong)
}

fn waiting(d: &BinderDevice, n: NodeId) -> (bool, bool) {
    let i = d.node_info(n).unwrap();
    (i.weak_awaiting_ack, i.strong_awaiting_ack)
}

fn flags(d: &BinderDevice, t: ThreadHandle) -> (bool, bool) {
    let i = d.thread_info(t).unwrap();
    (i.looper, i.registered)
}

fn regs(d: &BinderDevice, c: ConnectionHandle) -> (u32, u32) {
    let i = d.connection_info(c).unwrap();
    (i.max_registered_loopers, i.registered_loopers)
}

fn done(d: &BinderDevice, t: ThreadHandle, strong: bool, p: u64, c: u64) -> BinderResult<()> {
    let cmd = match strong {
        true => BinderCommand::AcquireDone {
            pointer: p,
            cookie: c,
        },
        false => BinderCommand::IncRefsDone {
            pointer: p,
            cookie: c,
        },
    };
    d.apply_command(t, cmd)
}

#[test]
fn real_le_mixed_stream_keeps_membership_and_committed_cursor() {
    let d = dev();
    let (c, t) = live(&d, p(100), 7);
    d.set_max_threads(c, 1).unwrap();
    let (pointer, cookie) = (0x1234, 0x5678);
    let n = d.export_node(c, pointer, cookie, 0).unwrap();
    let h = d.acquire_handle(c, n, true).unwrap();
    let mut raw = Vec::new();
    for op in [BC_ACQUIRE, BC_INCREFS, BC_RELEASE, BC_DECREFS] {
        ref_op(&mut raw, op, h);
    }
    put32(&mut raw, BC_REGISTER_LOOPER);
    let mut consumed = 0;
    apply_raw(&d, t, &raw, &mut consumed).unwrap();
    assert_eq!(consumed, raw.len() as u64);
    assert_eq!(d.thread_info(t).unwrap().handle, t);
    assert_eq!(flags(&d, t), (true, true));
    assert_eq!(regs(&d, c), (1, 1));
    assert_eq!(state(&d, c, h), (0, 0, 1));
    assert_eq!(kinds(&take(&d, c)), [IncRefs, Acquire]);
    for op in [BC_EXIT_LOOPER, BC_ENTER_LOOPER, BC_EXIT_LOOPER] {
        put32(&mut raw, op);
    }
    done_op(&mut raw, BC_INCREFS_DONE, pointer, cookie);
    done_op(&mut raw, BC_ACQUIRE_DONE, pointer, cookie);
    apply_raw(&d, t, &raw, &mut consumed).unwrap();
    assert_eq!(consumed, raw.len() as u64);
    assert_eq!(d.thread_info(t).unwrap().handle, t);
    assert_eq!(flags(&d, t), (false, false));
    assert_eq!(regs(&d, c), (1, 0));
    assert_eq!(waiting(&d, n), (false, false));
    assert!(take(&d, c).is_empty());
}

#[test]
fn underflow_commits_cursor_and_retry_does_not_replay_prefix() {
    let d = dev();
    let (c, t) = live(&d, p(100), 7);
    let n = d.export_node(c, 0x2000, 0x21, 0).unwrap();
    let h = d.acquire_handle(c, n, true).unwrap();
    let mut raw = Vec::new();
    put32(&mut raw, BC_ENTER_LOOPER);
    ref_op(&mut raw, BC_ACQUIRE, h);
    ref_op(&mut raw, BC_RELEASE, h);
    ref_op(&mut raw, BC_RELEASE, h);
    let failed = raw.len() as u64 - 8;
    let mut consumed = 0;
    let result = apply_raw(&d, t, &raw, &mut consumed);
    assert_eq!(result, Err(BinderError::Invalid.errno()));
    assert_eq!(consumed, failed);
    assert_eq!(state(&d, c, h), (0, 0, 1));
    assert_eq!(kinds(&take(&d, c)), [IncRefs, Acquire]);
    d.update_handle_reference(c, h, true, 1).unwrap();
    apply_raw(&d, t, &raw, &mut consumed).unwrap();
    assert_eq!(consumed, raw.len() as u64);
    assert_eq!(state(&d, c, h), (0, 0, 1));
    assert_eq!(flags(&d, t), (true, false));
    assert!(take(&d, c).is_empty());
}

#[test]
fn zero_handle_is_inert_and_reference_deltas_keep_transfers_and_other_holders() {
    let d = dev();
    let (c, t) = live(&d, p(100), 7);
    let mut raw = Vec::new();
    for op in [BC_INCREFS, BC_ACQUIRE, BC_RELEASE, BC_DECREFS] {
        ref_op(&mut raw, op, 0);
    }
    let mut consumed = 0;
    apply_raw(&d, t, &raw, &mut consumed).unwrap();
    assert_eq!(consumed, raw.len() as u64);
    assert!(d.context_manager().is_none());
    assert!(take(&d, c).is_empty());
    invalid(d.update_handle_reference(c, 0, true, 1));
    invalid(d.change_buffer_reference(c, 0, false, -1));
    let (holder, ht) = live(&d, p(200), 8);
    let other = d.open_connection(p(201)).unwrap();
    let n = d.export_node(c, 0x3000, 0x33, 0).unwrap();
    let h = d.acquire_handle(holder, n, true).unwrap();
    assert_eq!(d.acquire_handle(holder, n, false).unwrap(), h);
    assert_eq!(d.acquire_handle(other, n, true).unwrap(), h);
    let other_before = state(&d, other, h);
    d.apply_command(ht, BinderCommand::Acquire(h)).unwrap();
    d.apply_command(ht, BinderCommand::IncRefs(h)).unwrap();
    assert_eq!(state(&d, holder, h), (1, 1, 1));
    assert_eq!(d.handle_info(holder, h).unwrap().transfer_weak, 1);
    d.apply_command(ht, BinderCommand::Release(h)).unwrap();
    d.apply_command(ht, BinderCommand::DecRefs(h)).unwrap();
    assert_eq!(state(&d, holder, h), (0, 0, 1));
    assert_eq!(d.handle_info(holder, h).unwrap().transfer_weak, 1);
    assert_eq!(state(&d, other, h), other_before);
}

#[test]
fn owner_delivery_strong_weak_acks_and_release_once() {
    let d = dev();
    let (owner, ot) = live(&d, p(100), 1);
    let (holder, ht) = live(&d, p(200), 2);
    let (p0, c0) = (0x4444, 0x99);
    let n = d.export_node(owner, p0, c0, 0).unwrap();
    let h = d.acquire_handle(holder, n, true).unwrap();
    invalid(done(&d, ot, true, p0, c0));
    invalid(done(&d, ot, false, p0, c0));
    assert_eq!(waiting(&d, n), (true, true));
    assert_eq!(kinds(&take(&d, owner)), [IncRefs, Acquire]);
    let delivered = d.node_info(n).unwrap();
    assert_eq!(waiting(&d, n), (true, true));
    for (strong, p, c) in [
        (true, p0 + 1, c0),
        (true, p0, c0 + 1),
        (false, p0 + 1, c0),
        (false, p0, c0 + 1),
    ] {
        invalid(done(&d, ot, strong, p, c));
    }
    invalid(done(&d, ht, true, p0, c0));
    invalid(done(&d, ht, false, p0, c0));
    assert_eq!(d.node_info(n).unwrap(), delivered);
    done(&d, ot, true, p0, c0).unwrap();
    invalid(done(&d, ot, true, p0, c0));
    assert_eq!(waiting(&d, n), (true, false));
    done(&d, ot, false, p0, c0).unwrap();
    invalid(done(&d, ot, false, p0, c0));
    assert_eq!(waiting(&d, n), (false, false));
    assert!(take(&d, owner).is_empty());
    d.apply_command(ht, BinderCommand::Acquire(h)).unwrap();
    d.apply_command(ht, BinderCommand::IncRefs(h)).unwrap();
    d.change_buffer_reference(holder, h, true, -1).unwrap();
    assert!(take(&d, owner).is_empty());
    d.apply_command(ht, BinderCommand::Release(h)).unwrap();
    assert_eq!(kinds(&take(&d, owner)), [Release]);
    invalid(d.apply_command(ht, BinderCommand::Release(h)));
    assert!(take(&d, owner).is_empty());
    d.apply_command(ht, BinderCommand::DecRefs(h)).unwrap();
    assert_eq!(kinds(&take(&d, owner)), [DecRefs]);
    invalid(d.apply_command(ht, BinderCommand::DecRefs(h)));
    assert!(take(&d, owner).is_empty());
    invalid(d.handle_info(holder, h));
}

#[test]
fn stale_rebound_closed_foreign_and_equal_numeric_identities_are_isolated() {
    let (a, b) = (dev(), dev());
    let owner = p(100);
    let (ca, ta) = live(&a, owner, 42);
    let (cb, tb) = live(&b, owner, 42);
    let ident = id(42, owner);
    assert_eq!(ca.generation(), cb.generation());
    assert_eq!((ta.tid(), ta.epoch()), (tb.tid(), tb.epoch()));
    assert_eq!(ta.membership_generation(), tb.membership_generation());
    let na = a.export_node(ca, 0x1000, 9, 0).unwrap();
    let nb = b.export_node(cb, 0x1000, 9, 0).unwrap();
    let ha = a.acquire_handle(ca, na, true).unwrap();
    let hb = b.acquire_handle(cb, nb, true).unwrap();
    assert_eq!(ha, hb);
    for cmd in [
        BinderCommand::IncRefs(ha),
        BinderCommand::EnterLooper,
        BinderCommand::FreeBuffer(0),
    ] {
        denied(b.apply_command(ta, cmd));
    }
    assert_eq!(state(&a, ca, ha), (0, 0, 1));
    assert_eq!(state(&b, cb, hb), (0, 0, 1));
    assert_eq!(flags(&b, tb), (false, false));
    b.apply_command(tb, BinderCommand::EnterLooper).unwrap();
    assert_eq!(flags(&b, tb), (true, false));
    let (other, to) = live(&a, owner, 42);
    let no = a.export_node(other, 0x1000, 9, 0).unwrap();
    let ho = a.acquire_handle(other, no, true).unwrap();
    assert_eq!(ho, ha);
    a.apply_command(ta, BinderCommand::Acquire(ha)).unwrap();
    assert_eq!(state(&a, ca, ha), (1, 0, 1));
    assert_eq!(state(&a, other, ho), (0, 0, 1));
    assert_eq!(kinds(&take(&a, ca)), [IncRefs, Acquire]);
    invalid(done(&a, to, false, 0x1000, 9));
    invalid(done(&a, to, true, 0x1000, 9));
    assert_eq!(waiting(&a, na), (true, true));
    assert_eq!(kinds(&take(&a, other)), [IncRefs, Acquire]);
    done(&a, to, false, 0x1000, 9).unwrap();
    done(&a, to, true, 0x1000, 9).unwrap();
    assert_eq!(waiting(&a, no), (false, false));
    assert_eq!(waiting(&a, na), (true, true));
    a.exit_thread(ca, ident).unwrap();
    invalid(a.apply_command(ta, BinderCommand::IncRefs(0)));
    invalid(a.apply_command(ta, BinderCommand::FreeBuffer(0)));
    let rebound = a.bind_thread(ca, ident).unwrap();
    assert_ne!(rebound, ta);
    invalid(a.apply_command(ta, BinderCommand::EnterLooper));
    assert_eq!(flags(&a, rebound), (false, false));
    let closed = a.open_connection(owner).unwrap();
    let tc = a.bind_thread(closed, id(43, owner)).unwrap();
    a.close_connection(closed).unwrap();
    denied(a.apply_command(tc, BinderCommand::EnterLooper));
    denied(a.apply_command(tc, BinderCommand::IncRefs(0)));
    denied(a.apply_command(tc, BinderCommand::FreeBuffer(0)));
}

#[test]
fn unsupported_command_stops_at_known_cursor_without_state_change() {
    let d = dev();
    let (c, t) = live(&d, p(100), 5);
    let mut raw = Vec::new();
    put32(&mut raw, BC_ENTER_LOOPER);
    put32(&mut raw, BC_FREE_BUFFER);
    put64(&mut raw, 0);
    put32(&mut raw, BC_EXIT_LOOPER);
    let mut consumed = 0;
    let result = apply_raw(&d, t, &raw, &mut consumed);
    assert_eq!(result, Err(BinderError::Unsupported.errno()));
    assert_eq!(consumed, 4);
    assert_eq!(flags(&d, t), (true, false));
    assert_eq!(regs(&d, c), (0, 0));
}

#[test]
fn copy_callback_retire_rebind_cannot_apply_to_stale_membership() {
    let d = dev();
    let owner = p(100);
    let (c, old) = live(&d, owner, 9);
    let ident = id(9, owner);
    let n = d.export_node(c, 0x6000, 0x61, 0).unwrap();
    let h = d.acquire_handle(c, n, true).unwrap();
    assert_eq!(state(&d, c, h), (0, 0, 1));
    let mut raw = Vec::new();
    ref_op(&mut raw, BC_ACQUIRE, h);
    let (mut swapped, mut fresh) = (false, None);
    let mut offsets = Vec::new();
    let mut consumed = 0;
    let result = consume_commands(
        raw.len() as u64,
        &mut consumed,
        |offset, out| {
            offsets.push((offset, out.len()));
            if offset == 4 && !swapped {
                swapped = true;
                d.retire_thread(old).unwrap();
                fresh = Some(d.bind_thread(c, ident).unwrap());
            }
            copy_raw(&raw, offset, out)
        },
        |cmd| d.apply_command(old, cmd).map_err(BinderError::errno),
    );
    assert_eq!(offsets, [(0, 4), (4, 4)]);
    assert_eq!(result, Err(BinderError::Invalid.errno()));
    assert!(swapped);
    assert_eq!(consumed, 0);
    assert_eq!(state(&d, c, h), (0, 0, 1));
    assert_eq!(d.handle_info(c, h).unwrap().transfer_weak, 0);
    let fresh = fresh.unwrap();
    assert_ne!(fresh, old);
    invalid(d.apply_command(old, BinderCommand::Acquire(h)));
    assert_eq!(state(&d, c, h), (0, 0, 1));
    let mut consumed = 0;
    apply_raw(&d, fresh, &raw, &mut consumed).unwrap();
    assert_eq!(consumed, 8);
    assert_eq!(state(&d, c, h), (1, 0, 1));
    assert_eq!(d.handle_info(c, h).unwrap().transfer_weak, 0);
}
