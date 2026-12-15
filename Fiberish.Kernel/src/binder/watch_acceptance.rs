//! Acceptance coverage for ordinary-handle death watches using public APIs.

use crate::binder::NodeNotificationKind::{Acquire, DecRefs, IncRefs, Release};
use crate::binder::{
    BinderDevice, BinderError, BinderResult, ConnectionHandle, DeathEventKind, DeathTarget,
    DeathWatchId, NodeId, NodeNotificationKind, ProcessIdentity,
};
use std::sync::mpsc::sync_channel;
use std::time::Duration;

const WAIT: Duration = Duration::from_secs(5);
type Conn = ConnectionHandle;
type Live = (Conn, Conn, NodeId, u32, DeathWatchId);

fn open(d: &BinderDevice) -> Conn {
    d.open_connection(ProcessIdentity::new(100, 1).unwrap())
        .unwrap()
}
fn event(d: &BinderDevice, watch: DeathWatchId, kind: DeathEventKind, cookie: u64) {
    let event = d.take_death_event(watch.holder()).unwrap().unwrap();
    assert_eq!((event.watch, event.cookie), (watch, cookie));
    assert_eq!(event.kind, kind);
}
fn none(d: &BinderDevice, holder: Conn) {
    assert_eq!(d.take_death_event(holder), Ok(None));
}
fn invalid<T: std::fmt::Debug>(result: BinderResult<T>) {
    assert_eq!(result.unwrap_err(), BinderError::Invalid);
}
fn denied<T: std::fmt::Debug>(result: BinderResult<T>) {
    assert_eq!(result.unwrap_err(), BinderError::PermissionDenied);
}
fn busy<T: std::fmt::Debug>(result: BinderResult<T>) {
    assert_eq!(result.unwrap_err(), BinderError::Busy);
}
fn stale(d: &BinderDevice, watch: DeathWatchId, cookie: u64) {
    invalid(d.clear_death_notification(watch, cookie));
    invalid(d.acknowledge_death(watch, cookie));
}
fn release(d: &BinderDevice, holder: Conn, handle: u32) {
    d.change_buffer_reference(holder, handle, true, -1).unwrap();
}
fn watch_h(d: &BinderDevice, holder: Conn, handle: u32, cookie: u64) -> DeathWatchId {
    d.request_handle_death_notification(holder, handle, cookie)
        .unwrap()
}
fn target_h(node: NodeId, handle: u32) -> DeathTarget {
    DeathTarget::Handle { node, handle }
}
fn clear_done(d: &BinderDevice, watch: DeathWatchId, cookie: u64) {
    d.clear_death_notification(watch, cookie).unwrap();
    event(d, watch, DeathEventKind::ClearDeathDone, cookie);
    none(d, watch.holder());
}
fn ack_acquire(d: &BinderDevice, owner: Conn) {
    let events = d.take_owner_notifications(owner).unwrap();
    assert_eq!(events.len(), 2);
    for (event, kind) in events.into_iter().zip([IncRefs, Acquire]) {
        assert_eq!(event.kind, kind);
        d.acknowledge_owner_notification(owner, event.id).unwrap();
    }
}
fn owner_kinds(d: &BinderDevice, owner: Conn) -> Vec<NodeNotificationKind> {
    let events = d.take_owner_notifications(owner).unwrap();
    events.into_iter().map(|e| e.kind).collect()
}
fn assert_watch_only(d: &BinderDevice, holder: Conn, handle: u32, node: NodeId) {
    let h = d.handle_info(holder, handle).unwrap();
    assert_eq!(h.node, node);
    assert_eq!((h.strong_count, h.transfer_strong), (0, 0));
    assert_eq!((h.weak_count, h.transfer_weak), (0, 0));
    assert_eq!([h.has_strong, h.has_reference], [false; 2]);
    let n = d.node_info(node).unwrap();
    assert_eq!(n.handle_count, 1);
    assert_eq!((n.strong_count, n.weak_count), (0, 0));
    assert_eq!((n.target_buffers, n.active_pins), (0, 0));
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
        let first_thread = scope.spawn(move || {
            first_ready.try_send(()).expect("first ready");
            first_rx.recv_timeout(WAIT).expect("first start");
            first()
        });
        let second_ready = ready_tx.clone();
        let second_thread = scope.spawn(move || {
            second_ready.try_send(()).expect("second ready");
            second_rx.recv_timeout(WAIT).expect("second start");
            second()
        });
        ready_rx.recv_timeout(WAIT).expect("first ready signal");
        ready_rx.recv_timeout(WAIT).expect("second ready signal");
        first_tx.try_send(()).expect("release first");
        second_tx.try_send(()).expect("release second");
        (first_thread.join().unwrap(), second_thread.join().unwrap())
    })
}
fn live_watch_only(d: &BinderDevice, pointer: u64, cookie: u64) -> Live {
    let owner = open(d);
    let holder = open(d);
    let node = d.export_node(owner, pointer, 1, 0).unwrap();
    let handle = d.acquire_handle(holder, node, true).unwrap();
    ack_acquire(d, owner);
    let watch = watch_h(d, holder, handle, cookie);
    release(d, holder, handle);
    assert_watch_only(d, holder, handle, node);
    (owner, holder, node, handle, watch)
}

#[test]
fn ordinary_watch_race_owner_close_keeps_holder_reference() {
    let device = BinderDevice::new(0x3f).unwrap();
    for round in 0..8u64 {
        let owner = open(&device);
        let holder = open(&device);
        let node = device.export_node(owner, 0x1000 + round, 1, 0).unwrap();
        let handle = device.acquire_handle(holder, node, true).unwrap();
        let cookie = 10 + round;
        let (watch, closed) = race(
            || device.request_handle_death_notification(holder, handle, cookie),
            || device.close_connection(owner),
        );
        closed.unwrap();
        let watch = watch.unwrap();
        assert_eq!((watch.device(), watch.holder()), (device.id(), holder));
        assert_eq!(watch.manager(), None);
        assert_ne!(watch.generation(), 0);
        assert_eq!(watch.target(), target_h(node, handle));
        invalid(device.acknowledge_death(watch, cookie));
        event(&device, watch, DeathEventKind::DeadBinder, cookie);
        none(&device, holder);
        let info = device.handle_info(holder, handle).unwrap();
        assert_eq!((info.strong_count, info.transfer_strong), (0, 1));
        assert!(info.has_strong && info.has_reference);
        invalid(device.clear_death_notification(watch, cookie + 1));
        device.clear_death_notification(watch, cookie).unwrap();
        none(&device, holder);
        invalid(device.acknowledge_death(watch, cookie + 1));
        device.acknowledge_death(watch, cookie).unwrap();
        event(&device, watch, DeathEventKind::ClearDeathDone, cookie);
        none(&device, holder);
        invalid(device.acknowledge_death(watch, cookie));
        let info = device.handle_info(holder, handle).unwrap();
        assert_eq!((info.strong_count, info.transfer_strong), (0, 1));
        let n = device.node_info(node).unwrap();
        assert!(n.owner_closed && n.handle_count == 1 && n.strong_count == 1);
        release(&device, holder, handle);
        invalid(device.handle_info(holder, handle));
        invalid(device.node_info(node));
        stale(&device, watch, cookie);
        device.close_connection(holder).unwrap();
    }
    let owner = open(&device);
    let holder = open(&device);
    let node = device.export_node(owner, 0x1f00, 2, 0).unwrap();
    let handle = device.acquire_handle(holder, node, true).unwrap();
    device.close_connection(owner).unwrap();
    let watch = watch_h(&device, holder, handle, 0x55);
    assert_eq!(watch.manager(), None);
    assert_eq!(watch.target(), target_h(node, handle));
    invalid(device.acknowledge_death(watch, 0x55));
    event(&device, watch, DeathEventKind::DeadBinder, 0x55);
    none(&device, holder);
    device.acknowledge_death(watch, 0x55).unwrap();
    clear_done(&device, watch, 0x55);
    assert_eq!(device.handle_info(holder, handle).unwrap().node, node);
    release(&device, holder, handle);
    invalid(device.node_info(node));
    device.close_connection(holder).unwrap();
}

#[test]
fn clear_races_owner_close_on_watch_only_handle() {
    let device = BinderDevice::new(0x3f).unwrap();
    for round in 0..8u64 {
        let owner = open(&device);
        let holder = open(&device);
        let node = device.export_node(owner, 0x2000 + round, 7, 0).unwrap();
        let handle = device.acquire_handle(holder, node, true).unwrap();
        let cookie = 100 + round;
        let watch = watch_h(&device, holder, handle, cookie);
        release(&device, holder, handle);
        assert_watch_only(&device, holder, handle, node);
        let (cleared, closed) = race(
            || device.clear_death_notification(watch, cookie),
            || device.close_connection(owner),
        );
        cleared.unwrap();
        closed.unwrap();
        let first = device.take_death_event(holder).unwrap().unwrap();
        assert_eq!((first.watch, first.cookie), (watch, cookie));
        match first.kind {
            DeathEventKind::ClearDeathDone => {
                none(&device, holder);
                invalid(device.handle_info(holder, handle));
                invalid(device.node_info(node));
                stale(&device, watch, cookie);
            }
            DeathEventKind::DeadBinder => {
                none(&device, holder);
                invalid(device.clear_death_notification(watch, cookie));
                invalid(device.acknowledge_death(watch, cookie + 1));
                assert_watch_only(&device, holder, handle, node);
                assert!(device.node_info(node).unwrap().owner_closed);
                device.acknowledge_death(watch, cookie).unwrap();
                event(&device, watch, DeathEventKind::ClearDeathDone, cookie);
                none(&device, holder);
                invalid(device.handle_info(holder, handle));
                invalid(device.node_info(node));
                stale(&device, watch, cookie);
            }
        }
        device.close_connection(holder).unwrap();
    }
}

#[test]
fn mixed_watch_fifo_and_reused_handle_identities() {
    let device = BinderDevice::new(0x3f).unwrap();
    let other = BinderDevice::new(0x3e).unwrap();
    let mgr_conn = open(&device);
    let manager = device
        .register_context_manager(mgr_conn, ProcessIdentity::new(100, 1).unwrap(), 1000)
        .unwrap();
    let owner_a = open(&device);
    let owner_b = open(&device);
    let node_a = device.export_node(owner_a, 0x3000, 1, 0).unwrap();
    let node_b = device.export_node(owner_b, 0x3001, 2, 0).unwrap();
    let holder = open(&device);
    let handle_a = device.acquire_handle(holder, node_a, true).unwrap();
    let handle_b = device.acquire_handle(holder, node_b, true).unwrap();
    assert_eq!((handle_a, handle_b), (1, 2));
    let cookie = 77;
    invalid(device.request_handle_death_notification(holder, 0, cookie));
    invalid(device.request_handle_death_notification(holder, 999, cookie));
    denied(device.request_handle_death_notification(open(&other), handle_a, cookie));
    let wm = device
        .request_death_notification(holder, manager, cookie)
        .unwrap();
    let wa = watch_h(&device, holder, handle_a, cookie);
    let wb = watch_h(&device, holder, handle_b, cookie);
    let watches = [wm, wa, wb];
    assert_eq!((wm.device(), wm.holder()), (device.id(), holder));
    assert_eq!(wm.target(), DeathTarget::Manager(manager));
    assert_eq!(wm.manager(), Some(manager));
    for (watch, (node, handle)) in [(wa, (node_a, handle_a)), (wb, (node_b, handle_b))] {
        assert_eq!((watch.device(), watch.holder()), (device.id(), holder));
        assert_eq!(watch.target(), target_h(node, handle));
        assert_eq!(watch.manager(), None);
    }
    assert!(wm.generation() > 0);
    assert!(wm.generation() < wa.generation() && wa.generation() < wb.generation());
    assert!(wm != wa && wm != wb && wa != wb);
    busy(device.request_death_notification(holder, manager, cookie));
    busy(device.request_handle_death_notification(holder, handle_a, cookie));
    busy(device.request_handle_death_notification(holder, handle_a, cookie + 1));
    invalid(device.clear_death_notification(wa, cookie + 1));
    none(&device, holder);
    device.close_connection(mgr_conn).unwrap();
    device.close_connection(owner_a).unwrap();
    device.close_connection(owner_b).unwrap();
    device.clear_death_notification(wb, cookie).unwrap();
    device.clear_death_notification(wa, cookie).unwrap();
    device.clear_death_notification(wm, cookie).unwrap();
    invalid(device.clear_death_notification(wb, cookie));
    for watch in watches {
        invalid(device.acknowledge_death(watch, cookie));
    }
    for watch in watches {
        event(&device, watch, DeathEventKind::DeadBinder, cookie);
    }
    none(&device, holder);
    for watch in [wb, wa, wm] {
        device.acknowledge_death(watch, cookie).unwrap();
    }
    for watch in [wb, wa, wm] {
        event(&device, watch, DeathEventKind::ClearDeathDone, cookie);
    }
    none(&device, holder);
    invalid(device.acknowledge_death(wb, cookie));
    invalid(device.clear_death_notification(wa, cookie + 1));
    invalid(device.clear_death_notification(wm, cookie));
    for (handle, node) in [(handle_a, node_a), (handle_b, node_b)] {
        assert_eq!(device.handle_info(holder, handle).unwrap().node, node);
        release(&device, holder, handle);
        invalid(device.handle_info(holder, handle));
        invalid(device.node_info(node));
    }
    device.close_connection(holder).unwrap();
    let owner = open(&device);
    let node = device.export_node(owner, 0x3100, 3, 0).unwrap();
    let first_h = open(&device);
    let h_first = device.acquire_handle(first_h, node, true).unwrap();
    assert_eq!(h_first, 1);
    let first = watch_h(&device, first_h, h_first, cookie);
    let first_target = first.target();
    device.close_connection(first_h).unwrap();
    denied(device.request_handle_death_notification(first_h, h_first, cookie));
    denied(device.take_death_event(first_h));
    denied(device.handle_info(first_h, h_first));
    assert_eq!(device.node_info(node).unwrap().handle_count, 0);
    stale(&device, first, cookie);
    let second_h = open(&device);
    assert_ne!(
        (second_h, second_h.generation()),
        (first_h, first_h.generation())
    );
    let reused = device.acquire_handle(second_h, node, true).unwrap();
    assert_eq!(reused, h_first);
    let second = watch_h(&device, second_h, reused, cookie);
    assert_ne!(second, first);
    assert_eq!(second.target(), first_target);
    invalid(device.clear_death_notification(second, cookie + 1));
    invalid(device.acknowledge_death(second, cookie));
    device.close_connection(owner).unwrap();
    denied(device.take_death_event(first_h));
    event(&device, second, DeathEventKind::DeadBinder, cookie);
    none(&device, second_h);
    stale(&device, first, cookie);
    invalid(device.acknowledge_death(second, cookie + 1));
    device.acknowledge_death(second, cookie).unwrap();
    none(&device, second_h);
    clear_done(&device, second, cookie);
    stale(&device, second, cookie);
    invalid(device.clear_death_notification(first, cookie));
    assert_eq!(device.handle_info(second_h, reused).unwrap().node, node);
    release(&device, second_h, reused);
    invalid(device.handle_info(second_h, reused));
    invalid(device.node_info(node));
    device.close_connection(second_h).unwrap();
}

#[test]
fn node_lifetime_waits_for_decrefs_and_final_watch_retained_handle() {
    let device = BinderDevice::new(0x3f).unwrap();
    for round in 0..3u64 {
        let cookie = 7 + round;
        let (owner, holder, node, handle, watch) = live_watch_only(&device, 0x4000 + round, cookie);
        match round {
            0 => {
                assert_eq!(owner_kinds(&device, owner), [Release, DecRefs]);
                assert_watch_only(&device, holder, handle, node);
                clear_done(&device, watch, cookie);
                invalid(device.handle_info(holder, handle));
            }
            1 => {
                clear_done(&device, watch, cookie);
                invalid(device.handle_info(holder, handle));
                assert_eq!(device.node_info(node).unwrap().handle_count, 0);
                assert_eq!(owner_kinds(&device, owner), [Release, DecRefs]);
            }
            _ => {
                device.close_connection(holder).unwrap();
                denied(device.take_death_event(holder));
                denied(device.handle_info(holder, handle));
                stale(&device, watch, cookie);
                assert_eq!(device.node_info(node).unwrap().handle_count, 0);
                assert_eq!(owner_kinds(&device, owner), [Release, DecRefs]);
            }
        }
        invalid(device.node_info(node));
        device.close_connection(owner).unwrap();
        if round != 2 {
            device.close_connection(holder).unwrap();
        }
    }
    let owner = open(&device);
    let h1 = open(&device);
    let h2 = open(&device);
    let node = device.export_node(owner, 0x4003, 4, 0).unwrap();
    let handle1 = device.acquire_handle(h1, node, true).unwrap();
    ack_acquire(&device, owner);
    let watch1 = watch_h(&device, h1, handle1, 10);
    let pin = device.pin_target_buffer(h1, handle1).unwrap();
    release(&device, h1, handle1);
    let handle2 = device.acquire_handle(h2, node, true).unwrap();
    let watch2 = watch_h(&device, h2, handle2, 10);
    release(&device, h2, handle2);
    assert_eq!(device.node_info(node).unwrap().target_buffers, 1);
    device.close_connection(owner).unwrap();
    for watch in [watch1, watch2] {
        event(&device, watch, DeathEventKind::DeadBinder, 10);
        none(&device, watch.holder());
        device.acknowledge_death(watch, 10).unwrap();
        none(&device, watch.holder());
    }
    for (holder, handle) in [(h1, handle1), (h2, handle2)] {
        let info = device.handle_info(holder, handle).unwrap();
        assert_eq!((info.strong_count, info.weak_count), (0, 0));
        assert_eq!((info.transfer_strong, info.transfer_weak), (0, 0));
        assert!(!info.has_strong && !info.has_reference);
    }
    clear_done(&device, watch2, 10);
    invalid(device.handle_info(h2, handle2));
    let node_info = device.node_info(node).unwrap();
    assert_eq!((node_info.handle_count, node_info.target_buffers), (1, 1));
    clear_done(&device, watch1, 10);
    invalid(device.handle_info(h1, handle1));
    none(&device, h1);
    none(&device, h2);
    invalid(device.acknowledge_death(watch1, 10));
    invalid(device.clear_death_notification(watch2, 10));
    let node_info = device.node_info(node).unwrap();
    assert!(node_info.owner_closed && node_info.handle_count == 0);
    assert_eq!((node_info.target_buffers, node_info.active_pins), (1, 1));
    device.close_connection(h1).unwrap();
    device.close_connection(h2).unwrap();
    assert_eq!(device.node_info(node).unwrap().target_buffers, 1);
    device.unpin_target_buffer(pin).unwrap();
    invalid(device.node_info(node));
}
