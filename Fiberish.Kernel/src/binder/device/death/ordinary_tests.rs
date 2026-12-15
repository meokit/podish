use super::*;
use crate::binder::{NodeNotificationKind, OwnerNotification, ProcessIdentity};

fn process(tgid: i32, epoch: u64) -> ProcessIdentity {
    ProcessIdentity::new(tgid, epoch).unwrap()
}

fn open(device: &BinderDevice, tgid: i32) -> ConnectionHandle {
    device.open_connection(process(tgid, 1)).unwrap()
}

fn open_manager(
    device: &BinderDevice,
    owner: ProcessIdentity,
    uid: u32,
) -> (ConnectionHandle, ManagerId) {
    let connection = device.open_connection(owner).unwrap();
    let manager = device
        .register_context_manager(connection, owner, uid)
        .unwrap();
    (connection, manager)
}

fn kinds(notifications: &[OwnerNotification]) -> Vec<NodeNotificationKind> {
    notifications
        .iter()
        .map(|notification| notification.kind)
        .collect()
}

fn take_owner(
    device: &BinderDevice,
    owner: ConnectionHandle,
    expected: &[NodeNotificationKind],
) -> Vec<OwnerNotification> {
    let notifications = device.take_owner_notifications(owner).unwrap();
    assert_eq!(kinds(&notifications).as_slice(), expected);
    notifications
}

fn ack_owner(device: &BinderDevice, owner: ConnectionHandle, notification: &OwnerNotification) {
    device
        .acknowledge_owner_notification(owner, notification.id)
        .unwrap();
}

fn ack_new(device: &BinderDevice, owner: ConnectionHandle, notifications: &[OwnerNotification]) {
    for notification in notifications {
        if matches!(
            notification.kind,
            NodeNotificationKind::IncRefs | NodeNotificationKind::Acquire
        ) {
            ack_owner(device, owner, notification);
        }
    }
}

fn drain_owner(device: &BinderDevice, owner: ConnectionHandle) -> Vec<OwnerNotification> {
    let notifications = device.take_owner_notifications(owner).unwrap();
    ack_new(device, owner, &notifications);
    notifications
}

fn new_strong_handle(
    device: &BinderDevice,
    owner: ConnectionHandle,
    holder: ConnectionHandle,
    pointer: u64,
) -> (NodeId, u32) {
    let node = device.export_node(owner, pointer, 1, 0).unwrap();
    let handle = device.acquire_handle(holder, node, true).unwrap();
    drain_owner(device, owner);
    (node, handle)
}

fn release(device: &BinderDevice, holder: ConnectionHandle, handle: u32) {
    device
        .change_buffer_reference(holder, handle, true, -1)
        .unwrap();
}

fn watch(
    device: &BinderDevice,
    holder: ConnectionHandle,
    handle: u32,
    cookie: u64,
) -> DeathWatchId {
    device
        .request_handle_death_notification(holder, handle, cookie)
        .unwrap()
}

fn expect_event(
    device: &BinderDevice,
    holder: ConnectionHandle,
    watch: DeathWatchId,
    kind: DeathEventKind,
    cookie: u64,
) {
    let event = device.take_death_event(holder).unwrap().unwrap();
    assert_eq!(
        event,
        DeathEvent {
            watch,
            kind,
            cookie
        }
    );
}

fn expect_dead(device: &BinderDevice, holder: ConnectionHandle, watch: DeathWatchId, cookie: u64) {
    expect_event(device, holder, watch, DeathEventKind::DeadBinder, cookie);
}

fn expect_clear(device: &BinderDevice, holder: ConnectionHandle, watch: DeathWatchId, cookie: u64) {
    expect_event(
        device,
        holder,
        watch,
        DeathEventKind::ClearDeathDone,
        cookie,
    );
}

fn close_all(device: &BinderDevice, connections: &[ConnectionHandle]) {
    for &connection in connections {
        device.close_connection(connection).unwrap();
    }
}

fn assert_no_death_state(device: &BinderDevice) {
    let state = device.state.lock().unwrap();
    assert!(state.death.watches.is_empty());
    assert!(state.death.by_manager.is_empty());
    assert!(state.death.by_handle.is_empty());
    assert!(state.death.by_owner.is_empty());
    assert!(state.death.by_holder.is_empty());
    assert!(state.death.events.is_empty());
}

fn assert_zero_refs(device: &BinderDevice, holder: ConnectionHandle, handle: u32) {
    let info = device.handle_info(holder, handle).unwrap();
    assert_eq!(
        (
            info.strong_count,
            info.weak_count,
            info.transfer_strong,
            info.transfer_weak,
            info.has_reference,
        ),
        (0, 0, 0, 0, false)
    );
}

fn assert_node(device: &BinderDevice, node: NodeId, expected: (i64, i64, usize, i32, usize)) {
    let info = device.node_info(node).unwrap();
    assert_eq!(
        (
            info.strong_count,
            info.weak_count,
            info.handle_count,
            info.target_buffers,
            info.active_pins,
        ),
        expected
    );
}

fn assert_stale_watch(device: &BinderDevice, watch: DeathWatchId, cookie: u64) {
    assert_eq!(
        device.clear_death_notification(watch, cookie),
        Err(BinderError::Invalid)
    );
    assert_eq!(
        device.acknowledge_death(watch, cookie),
        Err(BinderError::Invalid)
    );
}

#[test]
fn request_handle_error_order_and_shared_generation_overflow() {
    let device = BinderDevice::new(0x3f).unwrap();
    let owner = open(&device, 100);
    let holder = open(&device, 200);
    let (_, handle) = new_strong_handle(&device, owner, holder, 0x1000);

    let other = BinderDevice::new(0x3e).unwrap();
    let foreign = other.open_connection(process(100, 1)).unwrap();
    let closed = open(&device, 300);
    let (_, closed_handle) = new_strong_handle(&device, owner, closed, 0x1001);
    device.close_connection(closed).unwrap();
    drain_owner(&device, owner);
    for (candidate, target) in [(foreign, handle), (closed, closed_handle)] {
        assert_eq!(
            device.request_handle_death_notification(candidate, target, 1),
            Err(BinderError::PermissionDenied)
        );
    }
    for target in [0, u32::MAX] {
        assert_eq!(
            device.request_handle_death_notification(holder, target, 1),
            Err(BinderError::Invalid)
        );
    }
    assert_eq!(device.state.lock().unwrap().death.next_watch_generation, 0);

    let owner_process = process(100, 1);
    let (manager_connection, manager) = open_manager(&device, owner_process, 1000);
    device.state.lock().unwrap().death.next_watch_generation = u64::MAX;
    assert_eq!(
        device.request_handle_death_notification(holder, handle, 5),
        Err(BinderError::Overflow)
    );
    assert_eq!(
        device.request_death_notification(holder, manager, 5),
        Err(BinderError::Overflow)
    );
    assert_eq!(
        device.state.lock().unwrap().death.next_watch_generation,
        u64::MAX
    );
    assert_no_death_state(&device);

    device.state.lock().unwrap().death.next_watch_generation = u64::MAX - 1;
    let last = watch(&device, holder, handle, 7);
    assert_eq!(last.generation(), u64::MAX);
    assert_eq!(
        device.request_handle_death_notification(holder, handle, 8),
        Err(BinderError::Busy)
    );
    let other_holder = open(&device, 500);
    assert_eq!(
        device.request_death_notification(other_holder, manager, 9),
        Err(BinderError::Overflow)
    );
    {
        let state = device.state.lock().unwrap();
        assert_eq!(state.death.next_watch_generation, u64::MAX);
        assert_eq!(
            (state.death.watches.len(), state.death.by_holder.len()),
            (1, 1)
        );
    }

    device.clear_death_notification(last, 7).unwrap();
    expect_clear(&device, holder, last, 7);
    assert_eq!(device.take_death_event(holder).unwrap(), None);
    device.close_connection(holder).unwrap();
    drain_owner(&device, owner);
    device.close_connection(manager_connection).unwrap();
    device.close_connection(other_holder).unwrap();
    device.close_connection(owner).unwrap();
    assert_no_death_state(&device);
}

#[test]
fn handle_watch_retains_zero_refs_and_reclaims_in_both_orders() {
    let device = BinderDevice::new(0x3f).unwrap();
    let owner = open(&device, 100);
    let holder = open(&device, 200);

    // DecRefs taken first: watch clear removes handle and node together.
    let (node, handle) = new_strong_handle(&device, owner, holder, 0x1100);
    let first = watch(&device, holder, handle, 11);
    assert_eq!(first.target(), DeathTarget::Handle { node, handle });
    assert_eq!(
        (first.manager(), first.holder(), first.device()),
        (None, holder, device.id())
    );
    assert_ne!(first.generation(), 0);
    release(&device, holder, handle);
    assert_zero_refs(&device, holder, handle);
    assert_node(&device, node, (0, 0, 1, 0, 0));
    take_owner(
        &device,
        owner,
        &[NodeNotificationKind::Release, NodeNotificationKind::DecRefs],
    );
    assert_node(&device, node, (0, 0, 1, 0, 0));
    device.clear_death_notification(first, 11).unwrap();
    assert_eq!(
        device.handle_info(holder, handle),
        Err(BinderError::Invalid)
    );
    assert_eq!(device.node_info(node), Err(BinderError::Invalid));
    expect_clear(&device, holder, first, 11);

    // Clear first: handle drops, but live node waits for the queued DecRefs.
    let (node, handle) = new_strong_handle(&device, owner, holder, 0x1101);
    let second = watch(&device, holder, handle, 12);
    release(&device, holder, handle);
    device.clear_death_notification(second, 12).unwrap();
    assert_eq!(
        device.handle_info(holder, handle),
        Err(BinderError::Invalid)
    );
    assert_node(&device, node, (0, 0, 0, 0, 0));
    take_owner(
        &device,
        owner,
        &[NodeNotificationKind::Release, NodeNotificationKind::DecRefs],
    );
    assert_eq!(device.node_info(node), Err(BinderError::Invalid));
    expect_clear(&device, holder, second, 12);
    assert_eq!(device.take_death_event(holder).unwrap(), None);
    close_all(&device, &[holder, owner]);
    assert_no_death_state(&device);
}

#[test]
fn handle_watch_keeps_pin_lifetime_and_exact_counts() {
    let device = BinderDevice::new(0x3f).unwrap();
    let owner = open(&device, 100);
    let holder = open(&device, 200);
    let (node, handle) = new_strong_handle(&device, owner, holder, 0x1200);
    let pin = device.pin_target_buffer(holder, handle).unwrap();
    let watch = watch(&device, holder, handle, 13);

    release(&device, holder, handle);
    assert!(device.take_owner_notifications(owner).unwrap().is_empty());
    assert_node(&device, node, (0, 0, 1, 1, 1));
    device.clear_death_notification(watch, 13).unwrap();
    assert_eq!(
        device.handle_info(holder, handle),
        Err(BinderError::Invalid)
    );
    assert_node(&device, node, (0, 0, 0, 1, 1));
    expect_clear(&device, holder, watch, 13);

    device.unpin_target_buffer(pin).unwrap();
    take_owner(
        &device,
        owner,
        &[NodeNotificationKind::Release, NodeNotificationKind::DecRefs],
    );
    assert_eq!(device.node_info(node), Err(BinderError::Invalid));
    close_all(&device, &[holder, owner]);
    assert_no_death_state(&device);
}

#[test]
fn handle_watch_deferred_clear_and_ack_order() {
    let device = BinderDevice::new(0x3f).unwrap();
    let owner = open(&device, 100);
    let holder = open(&device, 200);
    let (node, handle) = new_strong_handle(&device, owner, holder, 0x2000);
    let watch = watch(&device, holder, handle, 21);
    release(&device, holder, handle);
    take_owner(
        &device,
        owner,
        &[NodeNotificationKind::Release, NodeNotificationKind::DecRefs],
    );

    device.close_connection(owner).unwrap();
    assert!(device.node_info(node).unwrap().owner_closed);
    assert_eq!(
        device.acknowledge_death(watch, 21),
        Err(BinderError::Invalid)
    );
    device.clear_death_notification(watch, 21).unwrap();
    assert_eq!(
        device.clear_death_notification(watch, 21),
        Err(BinderError::Invalid)
    );
    expect_dead(&device, holder, watch, 21);
    assert_eq!(device.take_death_event(holder).unwrap(), None);
    assert_zero_refs(&device, holder, handle);
    assert_node(&device, node, (0, 0, 1, 0, 0));
    assert_eq!(
        device.acknowledge_death(watch, 20),
        Err(BinderError::Invalid)
    );
    device.acknowledge_death(watch, 21).unwrap();
    assert_eq!(
        device.handle_info(holder, handle),
        Err(BinderError::Invalid)
    );
    assert_eq!(device.node_info(node), Err(BinderError::Invalid));
    expect_clear(&device, holder, watch, 21);
    assert_eq!(device.take_death_event(holder).unwrap(), None);
    assert_stale_watch(&device, watch, 21);
    device.close_connection(holder).unwrap();
    assert_no_death_state(&device);
}

#[test]
fn same_cookie_across_targets_holders_and_combined_self_cleanup() {
    let device = BinderDevice::new(0x3f).unwrap();
    let owner = process(100, 1);
    let (manager_connection, manager) = open_manager(&device, owner, 1000);
    let node = device
        .export_node(manager_connection, 0x5000, 1, 0)
        .unwrap();
    let holder_one = open(&device, 200);
    let holder_two = open(&device, 300);
    let handle_one = device.acquire_handle(holder_one, node, true).unwrap();
    drain_owner(&device, manager_connection);
    let handle_two = device.acquire_handle(holder_two, node, true).unwrap();
    drain_owner(&device, manager_connection);
    let self_handle = device
        .acquire_handle(manager_connection, node, true)
        .unwrap();
    drain_owner(&device, manager_connection);

    let self_manager = device
        .request_death_notification(manager_connection, manager, 90)
        .unwrap();
    let self_handle_watch = watch(&device, manager_connection, self_handle, 91);
    let watch_manager = device
        .request_death_notification(holder_one, manager, 42)
        .unwrap();
    let watch_handle = watch(&device, holder_one, handle_one, 42);
    let watch_other = watch(&device, holder_two, handle_two, 42);
    assert_ne!(watch_manager, watch_handle);
    assert_eq!(
        (watch_manager.manager(), watch_handle.manager()),
        (Some(manager), None)
    );
    assert_eq!(watch_handle.target(), watch_other.target());
    assert_ne!(watch_handle, watch_other);

    device.close_connection(manager_connection).unwrap();
    assert!(device.context_manager().is_none());
    assert_eq!(
        device.resolve_context_manager(manager),
        Err(BinderError::Invalid)
    );
    assert_eq!(
        device.take_death_event(manager_connection),
        Err(BinderError::PermissionDenied)
    );
    expect_dead(&device, holder_one, watch_manager, 42);
    expect_dead(&device, holder_one, watch_handle, 42);
    assert_eq!(device.take_death_event(holder_one).unwrap(), None);
    expect_dead(&device, holder_two, watch_other, 42);
    assert_eq!(device.take_death_event(holder_two).unwrap(), None);
    {
        let state = device.state.lock().unwrap();
        assert_eq!(state.death.watches.len(), 3);
        assert!(state.death.by_manager.is_empty() && state.death.by_owner.is_empty());
    }

    device.clear_death_notification(watch_manager, 42).unwrap();
    device.clear_death_notification(watch_handle, 42).unwrap();
    assert_eq!(
        device.acknowledge_death(watch_handle, 41),
        Err(BinderError::Invalid)
    );
    device.acknowledge_death(watch_handle, 42).unwrap();
    expect_clear(&device, holder_one, watch_handle, 42);
    device.acknowledge_death(watch_manager, 42).unwrap();
    expect_clear(&device, holder_one, watch_manager, 42);
    assert_stale_watch(&device, watch_manager, 42);
    assert_stale_watch(&device, watch_handle, 42);
    device.acknowledge_death(watch_other, 42).unwrap();
    device.clear_death_notification(watch_other, 42).unwrap();
    expect_clear(&device, holder_two, watch_other, 42);
    assert_eq!(
        device.handle_info(holder_one, handle_one).unwrap().handle,
        handle_one
    );
    assert_eq!(
        device.handle_info(holder_two, handle_two).unwrap().handle,
        handle_two
    );
    assert_stale_watch(&device, self_handle_watch, 91);
    assert_eq!(
        device.acknowledge_death(self_manager, 90),
        Err(BinderError::Invalid)
    );

    device.close_connection(holder_one).unwrap();
    assert!(device.node_info(node).is_ok());
    device.close_connection(holder_two).unwrap();
    assert_eq!(device.node_info(node), Err(BinderError::Invalid));
    assert_no_death_state(&device);
}

#[test]
fn owner_close_notifies_live_holders_once_and_holder_close_discards() {
    let device = BinderDevice::new(0x3f).unwrap();
    let owner = open(&device, 100);
    let holder_one = open(&device, 200);
    let holder_two = open(&device, 300);
    let (node, handle_one) = new_strong_handle(&device, owner, holder_one, 0x6000);
    let handle_two = device.acquire_handle(holder_two, node, true).unwrap();
    drain_owner(&device, owner);
    let self_handle = device.acquire_handle(owner, node, true).unwrap();
    drain_owner(&device, owner);

    let watch_one = watch(&device, holder_one, handle_one, 1);
    let watch_two = watch(&device, holder_two, handle_two, 2);
    let self_watch = watch(&device, owner, self_handle, 3);
    let holder_three = open(&device, 400);
    let handle_three = device.acquire_handle(holder_three, node, true).unwrap();
    drain_owner(&device, owner);
    let watch_three = watch(&device, holder_three, handle_three, 4);
    device.close_connection(holder_three).unwrap();
    assert_stale_watch(&device, watch_three, 4);
    assert_eq!(
        device.take_death_event(holder_three),
        Err(BinderError::PermissionDenied)
    );

    device.close_connection(owner).unwrap();
    assert_eq!(
        device.close_connection(owner),
        Err(BinderError::PermissionDenied)
    );
    assert!(device.node_info(node).unwrap().owner_closed);
    assert_eq!(
        device.take_death_event(owner),
        Err(BinderError::PermissionDenied)
    );
    expect_dead(&device, holder_one, watch_one, 1);
    assert_eq!(device.take_death_event(holder_one).unwrap(), None);
    expect_dead(&device, holder_two, watch_two, 2);
    assert_eq!(device.take_death_event(holder_two).unwrap(), None);
    assert_stale_watch(&device, self_watch, 3);
    {
        let state = device.state.lock().unwrap();
        assert_eq!(state.death.watches.len(), 2);
        assert!(state.death.by_owner.is_empty());
        assert_eq!(state.death.by_handle.len(), 2);
    }

    release(&device, holder_one, handle_one);
    assert_zero_refs(&device, holder_one, handle_one);
    device.clear_death_notification(watch_one, 1).unwrap();
    device.acknowledge_death(watch_one, 1).unwrap();
    assert_eq!(
        device.handle_info(holder_one, handle_one),
        Err(BinderError::Invalid)
    );
    assert_eq!(device.node_info(node).unwrap().handle_count, 1);
    expect_clear(&device, holder_one, watch_one, 1);
    assert_eq!(device.take_death_event(holder_one).unwrap(), None);
    device.close_connection(holder_one).unwrap();

    device.close_connection(holder_two).unwrap();
    assert_eq!(
        device.take_death_event(holder_two),
        Err(BinderError::PermissionDenied)
    );
    assert_stale_watch(&device, watch_two, 2);
    assert_eq!(device.node_info(node), Err(BinderError::Invalid));
    assert_no_death_state(&device);
}

#[test]
fn request_while_owner_closed_issues_immediate_dead_binder() {
    let device = BinderDevice::new(0x3f).unwrap();
    let owner = open(&device, 100);
    let holder = open(&device, 200);
    let (node, handle) = new_strong_handle(&device, owner, holder, 0x7000);
    device.close_connection(owner).unwrap();
    assert!(device.node_info(node).unwrap().owner_closed);

    let watch = watch(&device, holder, handle, 77);
    assert_eq!(watch.target(), DeathTarget::Handle { node, handle });
    assert_eq!(watch.manager(), None);
    assert_eq!(
        device.acknowledge_death(watch, 77),
        Err(BinderError::Invalid)
    );
    expect_dead(&device, holder, watch, 77);
    assert_eq!(device.take_death_event(holder).unwrap(), None);

    release(&device, holder, handle);
    assert_zero_refs(&device, holder, handle);
    assert_node(&device, node, (0, 0, 1, 0, 0));
    device.clear_death_notification(watch, 77).unwrap();
    assert!(device.handle_info(holder, handle).is_ok());
    assert_eq!(device.take_death_event(holder).unwrap(), None);
    device.acknowledge_death(watch, 77).unwrap();
    assert_eq!(
        device.handle_info(holder, handle),
        Err(BinderError::Invalid)
    );
    assert_eq!(device.node_info(node), Err(BinderError::Invalid));
    expect_clear(&device, holder, watch, 77);
    assert_eq!(device.take_death_event(holder).unwrap(), None);
    device.close_connection(holder).unwrap();
    assert_no_death_state(&device);
}

#[test]
fn fresh_cycle_after_handle_watch_clear_does_not_alias() {
    let device = BinderDevice::new(0x3f).unwrap();
    let owner = open(&device, 100);
    let holder = open(&device, 200);
    let (first_node, first_handle) = new_strong_handle(&device, owner, holder, 0x8000);
    let first_watch = watch(&device, holder, first_handle, 5);
    release(&device, holder, first_handle);
    take_owner(
        &device,
        owner,
        &[NodeNotificationKind::Release, NodeNotificationKind::DecRefs],
    );
    device.clear_death_notification(first_watch, 5).unwrap();
    expect_clear(&device, holder, first_watch, 5);
    assert_eq!(device.node_info(first_node), Err(BinderError::Invalid));

    let second_node = device.export_node(owner, 0x8000, 1, 0).unwrap();
    assert_ne!(second_node, first_node);
    let second_handle = device.acquire_handle(holder, second_node, true).unwrap();
    assert_ne!(second_handle, first_handle);
    drain_owner(&device, owner);
    let second_watch = watch(&device, holder, second_handle, 5);
    assert_ne!(second_watch, first_watch);
    assert!(second_watch.generation() > first_watch.generation());
    assert_eq!(
        second_watch.target(),
        DeathTarget::Handle {
            node: second_node,
            handle: second_handle
        }
    );
    assert_stale_watch(&device, first_watch, 5);
    assert_eq!(device.take_death_event(holder).unwrap(), None);

    device.close_connection(owner).unwrap();
    expect_dead(&device, holder, second_watch, 5);
    assert_eq!(device.take_death_event(holder).unwrap(), None);
    assert_eq!(
        device.acknowledge_death(first_watch, 5),
        Err(BinderError::Invalid)
    );
    device.acknowledge_death(second_watch, 5).unwrap();
    device.clear_death_notification(second_watch, 5).unwrap();
    expect_clear(&device, holder, second_watch, 5);
    assert!(device.node_info(second_node).is_ok());
    release(&device, holder, second_handle);
    assert_eq!(device.node_info(second_node), Err(BinderError::Invalid));
    device.close_connection(holder).unwrap();
    assert_no_death_state(&device);
}

#[test]
fn failed_close_preflights_before_permanent_object_or_death_changes() {
    let device = BinderDevice::new(0x3f).unwrap();
    let owner = process(100, 1);
    let (manager_connection, manager) = open_manager(&device, owner, 1000);
    let node = device
        .export_node(manager_connection, 0x9000, 1, 0)
        .unwrap();
    let holder = device.open_connection(owner).unwrap();
    let handle = device.acquire_handle(holder, node, true).unwrap();
    drain_owner(&device, manager_connection);
    let other_owner = device.open_connection(owner).unwrap();
    let other_node = device.export_node(other_owner, 0x9100, 2, 0).unwrap();
    let other_handle = device
        .acquire_handle(manager_connection, other_node, true)
        .unwrap();
    drain_owner(&device, other_owner);

    let watch_manager = device
        .request_death_notification(holder, manager, 10)
        .unwrap();
    let watch_handle = watch(&device, holder, handle, 11);
    device
        .state
        .lock()
        .unwrap()
        .objects
        .set_notification_sequence(u64::MAX - 1);

    assert_eq!(
        device.close_connection(manager_connection),
        Err(BinderError::Overflow)
    );
    assert!(device.connection_info(manager_connection).is_ok());
    assert_eq!(
        device.resolve_context_manager(manager).unwrap().connection,
        manager_connection
    );
    assert_eq!(device.take_death_event(holder).unwrap(), None);
    {
        let state = device.state.lock().unwrap();
        assert_eq!(state.death.watches.len(), 2);
        assert!(state.death.events.is_empty());
        assert!(state
            .death
            .by_manager
            .get(&manager)
            .is_some_and(|holders| holders.contains_key(&holder)));
        assert_eq!(state.death.by_handle.len(), 1);
        assert!(state
            .death
            .watches
            .values()
            .all(|record| record.phase == DeathPhase::Watching));
        assert_eq!(state.objects.notification_sequence(), u64::MAX - 1);
    }
    assert!(!device.node_info(node).unwrap().owner_closed);
    for (holder_id, handle_id) in [(holder, handle), (manager_connection, other_handle)] {
        let info = device.handle_info(holder_id, handle_id).unwrap();
        assert_eq!((info.strong_count, info.transfer_strong), (0, 1));
    }
    assert!(device
        .take_owner_notifications(manager_connection)
        .unwrap()
        .is_empty());
    assert!(device
        .take_owner_notifications(other_owner)
        .unwrap()
        .is_empty());
    assert_eq!(
        device.request_death_notification(holder, manager, 12),
        Err(BinderError::Busy)
    );
    assert_eq!(
        device.request_handle_death_notification(holder, handle, 12),
        Err(BinderError::Busy)
    );

    device
        .state
        .lock()
        .unwrap()
        .objects
        .set_notification_sequence(0);
    device.close_connection(manager_connection).unwrap();
    assert!(device.context_manager().is_none());
    expect_dead(&device, holder, watch_manager, 10);
    expect_dead(&device, holder, watch_handle, 11);
    assert_eq!(device.take_death_event(holder).unwrap(), None);
    for (watch, cookie) in [(watch_handle, 11), (watch_manager, 10)] {
        device.clear_death_notification(watch, cookie).unwrap();
    }
    device.acknowledge_death(watch_handle, 11).unwrap();
    expect_clear(&device, holder, watch_handle, 11);
    device.acknowledge_death(watch_manager, 10).unwrap();
    expect_clear(&device, holder, watch_manager, 10);
    release(&device, holder, handle);
    assert_eq!(device.node_info(node), Err(BinderError::Invalid));
    drain_owner(&device, other_owner);
    assert_eq!(device.node_info(other_node), Err(BinderError::Invalid));
    close_all(&device, &[holder, other_owner]);
    assert_no_death_state(&device);
}

#[test]
fn holder_close_discards_watch_events_and_releases_references() {
    let device = BinderDevice::new(0x3f).unwrap();
    let owner = open(&device, 100);
    let holder = open(&device, 200);
    let (node, handle) = new_strong_handle(&device, owner, holder, 0xa000);
    let first_watch = watch(&device, holder, handle, 3);

    device.close_connection(holder).unwrap();
    assert_eq!(
        device.take_death_event(holder),
        Err(BinderError::PermissionDenied)
    );
    assert_stale_watch(&device, first_watch, 3);
    assert_no_death_state(&device);
    assert!(device.node_info(node).is_ok());
    take_owner(
        &device,
        owner,
        &[NodeNotificationKind::Release, NodeNotificationKind::DecRefs],
    );
    assert_eq!(device.node_info(node), Err(BinderError::Invalid));

    // Live owner, DecRefs already taken: holder close removes the final handle.
    let holder_zero = open(&device, 250);
    let (node_zero, handle_zero) = new_strong_handle(&device, owner, holder_zero, 0xa080);
    let watch_zero = watch(&device, holder_zero, handle_zero, 5);
    release(&device, holder_zero, handle_zero);
    take_owner(
        &device,
        owner,
        &[NodeNotificationKind::Release, NodeNotificationKind::DecRefs],
    );
    assert_node(&device, node_zero, (0, 0, 1, 0, 0));
    device.close_connection(holder_zero).unwrap();
    assert_eq!(device.node_info(node_zero), Err(BinderError::Invalid));
    assert_stale_watch(&device, watch_zero, 5);
    assert_eq!(
        device.take_death_event(holder_zero),
        Err(BinderError::PermissionDenied)
    );

    let holder_two = open(&device, 300);
    let (node_two, handle_two) = new_strong_handle(&device, owner, holder_two, 0xa100);
    let watch_two = watch(&device, holder_two, handle_two, 4);
    device.close_connection(owner).unwrap();
    assert!(device.node_info(node_two).unwrap().owner_closed);
    device.close_connection(holder_two).unwrap();
    assert_eq!(
        device.take_death_event(holder_two),
        Err(BinderError::PermissionDenied)
    );
    assert_stale_watch(&device, watch_two, 4);
    assert_eq!(device.node_info(node_two), Err(BinderError::Invalid));
    assert_no_death_state(&device);
}

#[test]
fn reacquire_before_old_dec_refs_take_keeps_node_live_for_latest_cycle() {
    for with_watch in [false, true] {
        let device = BinderDevice::new(0x3f).unwrap();
        let owner = open(&device, 100);
        let holder = open(&device, 200);
        let (node, handle) = new_strong_handle(&device, owner, holder, 0xb000);
        let handle_watch = with_watch.then(|| watch(&device, holder, handle, 1));

        release(&device, holder, handle);
        let reacquired = device.acquire_handle(holder, node, true).unwrap();
        assert_eq!(reacquired == handle, with_watch);
        let notifications = take_owner(
            &device,
            owner,
            &[
                NodeNotificationKind::Release,
                NodeNotificationKind::DecRefs,
                NodeNotificationKind::IncRefs,
                NodeNotificationKind::Acquire,
            ],
        );
        for notification in &notifications[2..] {
            ack_owner(&device, owner, notification);
        }

        release(&device, holder, reacquired);
        if let Some(handle_watch) = handle_watch {
            device.clear_death_notification(handle_watch, 1).unwrap();
        }
        assert!(
            device.node_info(node).is_ok(),
            "node must survive until the new Release/DecRefs are taken"
        );
        take_owner(
            &device,
            owner,
            &[NodeNotificationKind::Release, NodeNotificationKind::DecRefs],
        );
        assert_eq!(device.node_info(node), Err(BinderError::Invalid));
        if let Some(handle_watch) = handle_watch {
            expect_clear(&device, holder, handle_watch, 1);
        }
        close_all(&device, &[holder, owner]);
        assert_no_death_state(&device);
    }
}
