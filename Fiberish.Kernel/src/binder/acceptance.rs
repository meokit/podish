//! B36a independent graph acceptance over the public `crate::binder` API.

use crate::binder::{
    BinderDevice, BinderError, ConnectionHandle, DeathEvent, DeathEventKind, DeathWatchId, NodeId,
    NodeNotificationKind, OwnerNotification, ProcessIdentity,
};
use std::fmt::Debug;
use std::sync::mpsc::sync_channel;
use std::time::Duration;

const WAIT: Duration = Duration::from_secs(5);

fn process(tgid: i32, epoch: u64) -> ProcessIdentity {
    ProcessIdentity::new(tgid, epoch).unwrap()
}

fn kinds(notifications: &[OwnerNotification]) -> Vec<NodeNotificationKind> {
    notifications.iter().map(|entry| entry.kind).collect()
}

#[derive(Debug, PartialEq, Eq)]
struct Shape(i64, usize, i32, usize);

fn shape(device: &BinderDevice, node: NodeId) -> Shape {
    let info = device.node_info(node).unwrap();
    Shape(
        info.strong_count,
        info.handle_count,
        info.target_buffers,
        info.active_pins,
    )
}

fn death(watch: DeathWatchId, cookie: u64) -> Option<DeathEvent> {
    Some(DeathEvent {
        watch,
        kind: DeathEventKind::DeadBinder,
        cookie,
    })
}

fn bad<T: Debug>(result: Result<T, BinderError>) {
    assert_eq!(result.unwrap_err(), BinderError::Invalid);
}

fn denied<T: Debug>(result: Result<T, BinderError>) {
    assert_eq!(result.unwrap_err(), BinderError::PermissionDenied);
}

fn ack_all(device: &BinderDevice, owner: ConnectionHandle, entries: &[OwnerNotification]) {
    for entry in entries {
        device
            .acknowledge_owner_notification(owner, entry.id)
            .unwrap();
    }
}

fn run_pair<A, B, R>(a: A, b: B) -> (R, R)
where
    A: FnOnce() -> R + Send,
    B: FnOnce() -> R + Send,
    R: Send,
{
    std::thread::scope(|scope| {
        let (a_go_tx, a_go_rx) = sync_channel::<()>(1);
        let (b_go_tx, b_go_rx) = sync_channel::<()>(1);
        let (a_done_tx, a_done_rx) = sync_channel::<R>(1);
        let (b_done_tx, b_done_rx) = sync_channel::<R>(1);
        let a_join = scope.spawn(move || {
            a_go_rx.recv_timeout(WAIT).expect("worker A release");
            let _ = a_done_tx.try_send(a());
        });
        let b_join = scope.spawn(move || {
            b_go_rx.recv_timeout(WAIT).expect("worker B release");
            let _ = b_done_tx.try_send(b());
        });
        a_go_tx.try_send(()).expect("worker A start");
        b_go_tx.try_send(()).expect("worker B start");
        let a_value = a_done_rx.recv_timeout(WAIT).expect("worker A result");
        let b_value = b_done_rx.recv_timeout(WAIT).expect("worker B result");
        a_join.join().expect("worker A join");
        b_join.join().expect("worker B join");
        (a_value, b_value)
    })
}

#[test]
fn twin_devices_reject_foreign_nodes_handles_and_pins_without_side_effects() {
    let (a, b) = (
        BinderDevice::new(0x3f).unwrap(),
        BinderDevice::new(0x3f).unwrap(),
    );
    assert_eq!(a.metadata(), b.metadata());
    assert_ne!(a.id(), b.id());
    let (owner_id, holder_id) = (process(100, 1), process(200, 1));
    let (oa, ha) = (
        a.open_connection(owner_id).unwrap(),
        a.open_connection(holder_id).unwrap(),
    );
    let (ob, hb) = (
        b.open_connection(owner_id).unwrap(),
        b.open_connection(holder_id).unwrap(),
    );
    assert_eq!(oa.generation(), ob.generation());
    assert_eq!(ha.generation(), hb.generation());
    assert_ne!(oa, ob);
    assert_ne!(ha, hb);

    let n_a = a.export_node(oa, 0x1000, 7, 0).unwrap();
    let n_b = b.export_node(ob, 0x1000, 7, 0).unwrap();
    assert_eq!(n_a.generation(), n_b.generation());
    assert_ne!(n_a, n_b);
    let h_a = a.acquire_handle(ha, n_a, true).unwrap();
    let h_b = b.acquire_handle(hb, n_b, true).unwrap();
    assert_eq!(h_a, h_b);
    let (notes_a, notes_b) = (
        a.take_owner_notifications(oa).unwrap(),
        b.take_owner_notifications(ob).unwrap(),
    );
    for entries in [&notes_a, &notes_b] {
        assert_eq!(
            kinds(entries),
            [NodeNotificationKind::IncRefs, NodeNotificationKind::Acquire]
        );
    }
    let (pa, pb) = (
        a.pin_target_buffer(ha, h_a).unwrap(),
        b.pin_target_buffer(hb, h_b).unwrap(),
    );
    let state = || {
        (
            a.node_info(n_a).unwrap(),
            a.handle_info(ha, h_a).unwrap(),
            b.node_info(n_b).unwrap(),
            b.handle_info(hb, h_b).unwrap(),
        )
    };
    let before = state();

    for rejected in [
        a.export_node(ob, 0x2000, 1, 0).map(|_| ()),
        a.acquire_handle(ha, n_b, true).map(|_| ()),
        a.acquire_handle(hb, n_a, true).map(|_| ()),
        b.acquire_handle(hb, n_a, true).map(|_| ()),
        a.pin_target_buffer(hb, h_a).map(|_| ()),
        b.pin_target_buffer(ha, h_b).map(|_| ()),
        a.unpin_target_buffer(pb),
        b.unpin_target_buffer(pa),
        a.handle_info(hb, h_a).map(|_| ()),
        b.handle_info(ha, h_b).map(|_| ()),
        a.update_handle_reference(hb, h_a, true, 1),
        a.change_buffer_reference(hb, h_a, true, -1),
        a.close_connection(hb),
        a.close_connection(ob),
        a.take_owner_notifications(ob).map(|_| ()),
        a.acknowledge_owner_notification(ob, notes_a[1].id),
        a.acknowledge_owner_notification(oa, notes_b[1].id),
        b.acknowledge_owner_notification(ob, notes_a[1].id),
        a.node_info(n_b).map(|_| ()),
        b.node_info(n_a).map(|_| ()),
    ] {
        denied(rejected);
    }
    assert_eq!(state(), before);
    assert!(a.take_owner_notifications(oa).unwrap().is_empty());
    assert!(b.take_owner_notifications(ob).unwrap().is_empty());

    ack_all(&a, oa, &notes_a);
    ack_all(&b, ob, &notes_b);
    assert!(!a.node_info(n_a).unwrap().strong_awaiting_ack);
    a.update_handle_reference(ha, h_a, true, 1).unwrap();
    assert_eq!(a.node_info(n_a).unwrap().strong_count, 2);
    a.update_handle_reference(ha, h_a, true, -1).unwrap();
    assert_eq!(a.node_info(n_a).unwrap().strong_count, 1);
    a.unpin_target_buffer(pa).unwrap();
    b.unpin_target_buffer(pb).unwrap();
    assert_eq!(shape(&a, n_a), Shape(1, 1, 0, 0));
    assert_eq!(shape(&b, n_b), Shape(1, 1, 0, 0));
    assert_eq!(a.handle_info(ha, h_a).unwrap().strong_count, 0);
    a.close_connection(ha).unwrap();
    b.close_connection(hb).unwrap();
}

#[test]
fn holder_races_keep_shared_pin_and_delayed_decrefs_do_not_retire_rebound_node() {
    let d = BinderDevice::new(0x3f).unwrap();
    let owner = d.open_connection(process(100, 1)).unwrap();
    let node = d.export_node(owner, 0x4000, 11, 0).unwrap();
    let (ha, hb) = (
        d.open_connection(process(200, 1)).unwrap(),
        d.open_connection(process(201, 1)).unwrap(),
    );
    let (h1, h2) = run_pair(
        || d.acquire_handle(ha, node, true).unwrap(),
        || d.acquire_handle(hb, node, true).unwrap(),
    );
    let notes = d.take_owner_notifications(owner).unwrap();
    assert_eq!(
        kinds(&notes),
        [NodeNotificationKind::IncRefs, NodeNotificationKind::Acquire],
        "the second holder must not emit another notification pair"
    );
    ack_all(&d, owner, &notes);
    let (first_weak, first_strong) = (notes[0].id, notes[1].id);
    let (p1, p2) = (
        d.pin_target_buffer(ha, h1).unwrap(),
        d.pin_target_buffer(hb, h2).unwrap(),
    );
    let (stale_a, stale_b) = run_pair(
        || {
            d.change_buffer_reference(ha, h1, true, -1).unwrap();
            let stale = d.change_buffer_reference(ha, h1, true, -1);
            d.close_connection(ha).unwrap();
            stale
        },
        || {
            d.close_connection(hb).unwrap();
            d.change_buffer_reference(hb, h2, true, -1)
        },
    );
    bad(stale_a);
    denied(stale_b);
    let settled = d.node_info(node).unwrap();
    assert_eq!(shape(&d, node), Shape(0, 0, 2, 2));
    assert!(settled.has_strong && settled.has_weak);
    assert!(d.take_owner_notifications(owner).unwrap().is_empty());
    denied(d.change_buffer_reference(ha, h1, true, -1));
    denied(d.update_handle_reference(ha, h1, true, 1));
    denied(d.close_connection(hb));

    d.unpin_target_buffer(p1).unwrap();
    assert_eq!(shape(&d, node), Shape(0, 0, 1, 1));
    assert!(d.take_owner_notifications(owner).unwrap().is_empty());
    bad(d.unpin_target_buffer(p1));
    d.unpin_target_buffer(p2).unwrap();
    bad(d.unpin_target_buffer(p2));
    let hc = d.open_connection(process(202, 1)).unwrap();
    let rebound = d.export_node(owner, 0x4000, 11, 0).unwrap();
    assert_eq!(rebound, node);
    let _h3 = d.acquire_handle(hc, rebound, true).unwrap();
    let notes = d.take_owner_notifications(owner).unwrap();
    assert_eq!(
        kinds(&notes),
        [
            NodeNotificationKind::Release,
            NodeNotificationKind::DecRefs,
            NodeNotificationKind::IncRefs,
            NodeNotificationKind::Acquire,
        ]
    );
    let rebound_info = d.node_info(node).unwrap();
    assert_eq!(
        (rebound_info.strong_count, rebound_info.handle_count),
        (1, 1)
    );
    assert!(rebound_info.strong_awaiting_ack && rebound_info.weak_awaiting_ack);
    for stale in [first_weak, first_strong, notes[0].id, notes[1].id] {
        bad(d.acknowledge_owner_notification(owner, stale));
    }
    let pending = d.node_info(node).unwrap();
    assert!(pending.strong_awaiting_ack && pending.weak_awaiting_ack);
    let new_strong = notes[3].id;
    ack_all(&d, owner, &[notes[2], notes[3]]);
    bad(d.acknowledge_owner_notification(owner, new_strong));
}

#[test]
fn manager_death_cleanup_and_restart_are_isolated_from_old_ack_and_unpin() {
    let d = BinderDevice::new(0x3f).unwrap();
    let owner = process(100, 1);
    let manager = d.open_connection(owner).unwrap();
    let m1 = d.register_context_manager(manager, owner, 1000).unwrap();
    let n1 = d.export_node(manager, 0x6000, 21, 0).unwrap();
    let holder = d.open_connection(process(200, 1)).unwrap();
    let h1 = d.acquire_handle(holder, n1, true).unwrap();
    let notices = d.take_owner_notifications(manager).unwrap();
    ack_all(&d, manager, &notices);
    let p1 = d.pin_target_buffer(holder, h1).unwrap();
    let w1 = d.request_death_notification(holder, m1, 42).unwrap();

    d.close_connection(manager).unwrap();
    assert!(d.context_manager().is_none());
    assert_eq!(d.manager_uid(), Some(1000));
    bad(d.resolve_context_manager(m1));
    assert!(d.node_info(n1).unwrap().owner_closed);
    assert_eq!(shape(&d, n1), Shape(1, 1, 1, 1));
    assert_eq!(d.take_death_event(holder).unwrap(), death(w1, 42));
    assert_eq!(d.take_death_event(holder).unwrap(), None);
    bad(d.acquire_handle(holder, n1, true));
    bad(d.pin_target_buffer(holder, h1));
    bad(d.update_handle_reference(holder, h1, true, 1));
    d.change_buffer_reference(holder, h1, true, -1).unwrap();
    assert_eq!(shape(&d, n1), Shape(0, 0, 1, 1));

    let restarted = d.open_connection(owner).unwrap();
    let m2 = d.register_context_manager(restarted, owner, 1000).unwrap();
    assert_ne!(m2, m1);
    assert_eq!(d.resolve_context_manager(m2).unwrap().uid, 1000);
    let n2 = d.export_node(restarted, 0x6000, 21, 0).unwrap();
    assert_ne!(n2, n1);
    assert_eq!(n2.owner(), restarted);
    bad(d.acquire_handle(holder, n1, true));
    let h2 = d.acquire_handle(holder, n2, true).unwrap();
    let p2 = d.pin_target_buffer(holder, h2).unwrap();
    let w2 = d.request_death_notification(holder, m2, 42).unwrap();
    assert_ne!(w2, w1);
    assert_eq!(w2.manager(), Some(m2));

    d.close_connection(restarted).unwrap();
    bad(d.acknowledge_death(w2, 42));
    d.acknowledge_death(w1, 42).unwrap();
    assert_eq!(d.take_death_event(holder).unwrap(), death(w2, 42));
    assert_eq!(d.take_death_event(holder).unwrap(), None);
    d.acknowledge_death(w2, 42).unwrap();

    d.unpin_target_buffer(p1).unwrap();
    bad(d.unpin_target_buffer(p1));
    bad(d.node_info(n1));
    assert!(d.node_info(n2).unwrap().owner_closed);
    assert_eq!(shape(&d, n2), Shape(1, 1, 1, 1));
    bad(d.change_buffer_reference(holder, h1, true, -1));
    d.change_buffer_reference(holder, h2, true, -1).unwrap();
    d.unpin_target_buffer(p2).unwrap();
    bad(d.node_info(n2));
    d.close_connection(holder).unwrap();
}
