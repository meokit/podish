use crate::binder::{
    BinderDevice, BinderError, ConnectionHandle, NodeNotificationKind, OwnerNotification,
    ProcessIdentity, FLAT_BINDER_FLAG_ACCEPTS_FDS, FLAT_BINDER_FLAG_SECURITY_CONTEXT,
};

fn open(device: &BinderDevice, tgid: i32) -> ConnectionHandle {
    device
        .open_connection(ProcessIdentity::new(tgid, 1).unwrap())
        .unwrap()
}

fn kinds(notifications: &[OwnerNotification]) -> Vec<NodeNotificationKind> {
    notifications
        .iter()
        .map(|notification| notification.kind)
        .collect()
}

#[test]
fn export_rejects_invalid_objects_and_preserves_first_flags() {
    let device = BinderDevice::new(0x3f).unwrap();
    let owner = open(&device, 100);

    assert_eq!(
        device.export_node(owner, 0, 1, 0),
        Err(BinderError::Invalid)
    );
    assert_eq!(
        device.export_node(owner, 1, 1, FLAT_BINDER_FLAG_SECURITY_CONTEXT),
        Err(BinderError::Invalid)
    );
    let node = device
        .export_node(owner, 0x1000, 7, FLAT_BINDER_FLAG_ACCEPTS_FDS)
        .unwrap();
    assert_eq!(node.owner(), owner);
    assert_eq!(
        device.export_node(owner, 0x1000, 7, 0).unwrap(),
        node,
        "repeated export reuses the node and keeps the first accepts_fds"
    );
    let info = device.node_info(node).unwrap();
    assert!(info.accepts_fds);
    assert_eq!((info.pointer, info.cookie), (0x1000, 7));
    assert_eq!(
        device.export_node(owner, 0x1000, 8, 0),
        Err(BinderError::Invalid)
    );
    assert_eq!(device.node_info(node).unwrap(), info);

    let other = BinderDevice::new(0x3e).unwrap();
    let foreign = open(&other, 100);
    assert_eq!(
        device.export_node(foreign, 1, 1, 0),
        Err(BinderError::PermissionDenied)
    );
    assert_eq!(
        other.export_node(owner, 1, 1, 0),
        Err(BinderError::PermissionDenied)
    );
}

#[test]
fn handle_transfer_references_and_notifications() {
    let device = BinderDevice::new(0x3f).unwrap();
    let owner = open(&device, 100);
    let holder = open(&device, 200);
    let node = device.export_node(owner, 0x2000, 9, 0).unwrap();

    let handle = device.acquire_handle(holder, node, true).unwrap();
    assert_eq!(handle, 1, "handle zero is reserved for the context manager");
    let info = device.handle_info(holder, handle).unwrap();
    assert_eq!(info.strong_count, 0);
    assert_eq!(info.transfer_strong, 1);
    assert!(info.has_strong && info.has_reference);
    let node_info = device.node_info(node).unwrap();
    assert_eq!((node_info.strong_count, node_info.weak_count), (1, 0));
    assert!(node_info.strong_notified && node_info.weak_notified);
    assert!(node_info.strong_awaiting_ack && node_info.weak_awaiting_ack);
    assert_eq!(node_info.handle_count, 1);

    let notifications = device.take_owner_notifications(owner).unwrap();
    assert_eq!(
        kinds(&notifications),
        [NodeNotificationKind::IncRefs, NodeNotificationKind::Acquire]
    );
    assert!(notifications
        .iter()
        .all(|entry| entry.node == node && entry.pointer == 0x2000 && entry.cookie == 9));
    let weak_event = notifications[0].id;
    let strong_event = notifications[1].id;
    assert_eq!(
        device.acknowledge_owner_notification(holder, strong_event),
        Err(BinderError::Invalid),
        "only the owning connection may acknowledge"
    );
    assert_eq!(
        device.acknowledge_owner_notification(owner, strong_event),
        Ok(())
    );
    assert_eq!(
        device.acknowledge_owner_notification(owner, weak_event),
        Ok(())
    );
    assert!(device.take_owner_notifications(owner).unwrap().is_empty());

    // Invalid accounting operations leave both sides untouched.
    assert_eq!(
        device.update_handle_reference(holder, handle, true, -1),
        Err(BinderError::Invalid)
    );
    assert_eq!(
        device.change_buffer_reference(holder, handle, true, 0),
        Err(BinderError::Invalid)
    );
    let info = device.handle_info(holder, handle).unwrap();
    assert_eq!(info.transfer_strong, 1);
    assert_eq!(device.node_info(node).unwrap().strong_count, 1);

    device
        .update_handle_reference(holder, handle, true, 1)
        .unwrap();
    assert_eq!(device.node_info(node).unwrap().strong_count, 2);
    device
        .update_handle_reference(holder, handle, true, -1)
        .unwrap();
    device
        .change_buffer_reference(holder, handle, true, -1)
        .unwrap();
    assert_eq!(
        device.handle_info(holder, handle),
        Err(BinderError::Invalid),
        "the unused handle is dropped"
    );
    let notifications = device.take_owner_notifications(owner).unwrap();
    assert_eq!(
        kinds(&notifications),
        [NodeNotificationKind::Release, NodeNotificationKind::DecRefs]
    );
    assert_eq!(
        device.node_info(node),
        Err(BinderError::Invalid),
        "delivering DecRefs retires the unreferenced node"
    );
}

#[test]
fn target_buffer_pin_persists_past_holder_close() {
    let device = BinderDevice::new(0x3f).unwrap();
    let owner = open(&device, 100);
    let holder = open(&device, 200);
    let node = device.export_node(owner, 0x3000, 5, 0).unwrap();

    let weak_handle = device.acquire_handle(holder, node, false).unwrap();
    assert_eq!(
        device.pin_target_buffer(holder, weak_handle),
        Err(BinderError::Invalid),
        "a weak handle cannot pin a target"
    );
    device
        .change_buffer_reference(holder, weak_handle, false, -1)
        .unwrap();
    let notifications = device.take_owner_notifications(owner).unwrap();
    let weak_event = notifications[0].id;
    device
        .acknowledge_owner_notification(owner, weak_event)
        .unwrap();
    let notifications = device.take_owner_notifications(owner).unwrap();
    assert_eq!(kinds(&notifications), [NodeNotificationKind::DecRefs]);
    assert_eq!(device.node_info(node), Err(BinderError::Invalid));

    let node = device.export_node(owner, 0x3001, 6, 0).unwrap();
    let handle = device.acquire_handle(holder, node, true).unwrap();
    let notifications = device.take_owner_notifications(owner).unwrap();
    assert_eq!(
        kinds(&notifications),
        [NodeNotificationKind::IncRefs, NodeNotificationKind::Acquire]
    );
    assert_eq!(
        device.acknowledge_owner_notification(owner, notifications[0].id),
        Ok(())
    );
    assert_eq!(
        device.acknowledge_owner_notification(owner, notifications[1].id),
        Ok(())
    );

    let pin = device.pin_target_buffer(holder, handle).unwrap();
    assert!(device.take_owner_notifications(owner).unwrap().is_empty());
    let info = device.node_info(node).unwrap();
    assert_eq!(info.target_buffers, 1);
    assert_eq!(info.active_pins, 1);

    device.close_connection(holder).unwrap();
    let info = device.node_info(node).unwrap();
    assert_eq!(info.target_buffers, 1);
    assert_eq!(info.handle_count, 0);
    assert!(info.has_strong);
    assert!(device.take_owner_notifications(owner).unwrap().is_empty());

    device.unpin_target_buffer(pin).unwrap();
    assert_eq!(device.unpin_target_buffer(pin), Err(BinderError::Invalid));
    let notifications = device.take_owner_notifications(owner).unwrap();
    assert_eq!(
        kinds(&notifications),
        [NodeNotificationKind::Release, NodeNotificationKind::DecRefs]
    );
    assert_eq!(device.node_info(node), Err(BinderError::Invalid));
}

#[test]
fn delayed_ack_does_not_affect_later_event_on_same_node() {
    let device = BinderDevice::new(0x3f).unwrap();
    let owner = open(&device, 100);
    let holder = open(&device, 200);
    let node = device.export_node(owner, 0x4000, 11, 0).unwrap();

    let first_handle = device.acquire_handle(holder, node, true).unwrap();
    let notifications = device.take_owner_notifications(owner).unwrap();
    assert_eq!(
        kinds(&notifications),
        [NodeNotificationKind::IncRefs, NodeNotificationKind::Acquire]
    );
    let old_weak = notifications[0].id;
    let old_strong = notifications[1].id;
    device
        .acknowledge_owner_notification(owner, old_weak)
        .unwrap();
    device
        .acknowledge_owner_notification(owner, old_strong)
        .unwrap();
    assert_eq!(
        device.acknowledge_owner_notification(owner, old_strong),
        Err(BinderError::Invalid)
    );

    device
        .change_buffer_reference(holder, first_handle, true, -1)
        .unwrap();
    let second_handle = device.acquire_handle(holder, node, true).unwrap();
    assert_eq!(second_handle, 2);
    let notifications = device.take_owner_notifications(owner).unwrap();
    assert_eq!(
        kinds(&notifications),
        [
            NodeNotificationKind::Release,
            NodeNotificationKind::DecRefs,
            NodeNotificationKind::IncRefs,
            NodeNotificationKind::Acquire
        ],
        "the old DecRefs delivery must not retire the rebound reference"
    );
    let new_strong = notifications[3].id;
    assert_ne!(new_strong, old_strong);
    assert_eq!(
        device.acknowledge_owner_notification(owner, notifications[0].id),
        Err(BinderError::Invalid),
        "Release is not acknowledgeable"
    );
    assert_eq!(
        device.acknowledge_owner_notification(owner, notifications[1].id),
        Err(BinderError::Invalid),
        "DecRefs is not acknowledgeable"
    );
    assert_eq!(
        device.acknowledge_owner_notification(owner, old_strong),
        Err(BinderError::Invalid)
    );
    assert!(device.node_info(node).unwrap().strong_awaiting_ack);
    assert_eq!(
        device.acknowledge_owner_notification(owner, new_strong),
        Ok(())
    );
}

#[test]
fn reused_pointer_gets_new_node_and_handle_identity() {
    let device = BinderDevice::new(0x3f).unwrap();
    let owner = open(&device, 100);
    let holder = open(&device, 200);
    let first = device.export_node(owner, 0x5000, 1, 0).unwrap();
    let handle = device.acquire_handle(holder, first, true).unwrap();
    let notifications = device.take_owner_notifications(owner).unwrap();
    device
        .acknowledge_owner_notification(owner, notifications[0].id)
        .unwrap();
    device
        .acknowledge_owner_notification(owner, notifications[1].id)
        .unwrap();
    device
        .change_buffer_reference(holder, handle, true, -1)
        .unwrap();
    let notifications = device.take_owner_notifications(owner).unwrap();
    assert_eq!(
        kinds(&notifications),
        [NodeNotificationKind::Release, NodeNotificationKind::DecRefs]
    );
    assert_eq!(device.node_info(first), Err(BinderError::Invalid));

    let second = device.export_node(owner, 0x5000, 1, 0).unwrap();
    assert_ne!(second, first);
    assert!(second.generation() > first.generation());
    assert_eq!(
        device.acquire_handle(holder, first, true),
        Err(BinderError::Invalid)
    );
    let rebound_handle = device.acquire_handle(holder, second, true).unwrap();
    assert_eq!(rebound_handle, 2);
    assert_eq!(
        device.handle_info(holder, rebound_handle).unwrap().node,
        second
    );
}

#[test]
fn owner_close_invalidates_exports_and_allows_holder_cleanup() {
    let device = BinderDevice::new(0x3f).unwrap();
    let owner = open(&device, 100);
    let holder = open(&device, 200);
    let node = device.export_node(owner, 0x6000, 3, 0).unwrap();
    let handle = device.acquire_handle(holder, node, true).unwrap();

    device.close_connection(owner).unwrap();
    let info = device.node_info(node).unwrap();
    assert!(info.owner_closed);
    assert_eq!((info.strong_count, info.handle_count), (1, 1));
    assert_eq!(
        device.export_node(owner, 0x6000, 3, 0),
        Err(BinderError::PermissionDenied)
    );
    assert_eq!(
        device.acquire_handle(holder, node, true),
        Err(BinderError::Invalid)
    );
    assert_eq!(
        device.update_handle_reference(holder, handle, true, 1),
        Err(BinderError::Invalid)
    );
    assert_eq!(
        device.pin_target_buffer(holder, handle),
        Err(BinderError::Invalid)
    );
    assert_eq!(
        device.take_owner_notifications(owner),
        Err(BinderError::PermissionDenied)
    );

    device
        .change_buffer_reference(holder, handle, true, -1)
        .unwrap();
    assert_eq!(
        device.handle_info(holder, handle),
        Err(BinderError::Invalid)
    );
    assert_eq!(
        device.node_info(node),
        Err(BinderError::Invalid),
        "cleanup removes an owner-closed node with no handles or pins"
    );

    device.close_connection(holder).unwrap();
    let replacement = open(&device, 100);
    let rebound = device.export_node(replacement, 0x6000, 3, 0).unwrap();
    assert_ne!(rebound, node);
}

#[test]
fn owner_close_keeps_pinned_node_for_exact_unpin() {
    let device = BinderDevice::new(0x3f).unwrap();
    let owner = open(&device, 100);
    let holder = open(&device, 200);
    let node = device.export_node(owner, 0x7000, 4, 0).unwrap();
    let handle = device.acquire_handle(holder, node, true).unwrap();
    let pin = device.pin_target_buffer(holder, handle).unwrap();

    device.close_connection(owner).unwrap();
    device.close_connection(holder).unwrap();
    let info = device.node_info(node).unwrap();
    assert!(info.owner_closed);
    assert_eq!((info.target_buffers, info.handle_count), (1, 0));

    device.unpin_target_buffer(pin).unwrap();
    assert_eq!(device.node_info(node), Err(BinderError::Invalid));
}

fn set_notification_sequence(device: &BinderDevice, value: u64) {
    device
        .state
        .lock()
        .unwrap()
        .objects
        .next_notification_sequence = value;
}

fn notification_sequence(device: &BinderDevice) -> u64 {
    device
        .state
        .lock()
        .unwrap()
        .objects
        .next_notification_sequence
}

#[test]
fn near_max_sequence_counts_exact_emitted_events() {
    let device = BinderDevice::new(0x3f).unwrap();
    let owner = open(&device, 100);
    let holder = open(&device, 200);
    let node = device.export_node(owner, 0x8000, 1, 0).unwrap();
    set_notification_sequence(&device, u64::MAX - 1);

    // Two events cannot fit the one remaining sequence value. Failure leaves
    // node state, the handle ID allocator and the notification sequence intact.
    assert_eq!(
        device.acquire_handle(holder, node, true),
        Err(BinderError::Overflow)
    );
    let info = device.node_info(node).unwrap();
    assert_eq!((info.strong_count, info.weak_count), (0, 0));
    assert!(!info.strong_notified && !info.weak_notified);
    assert!(!info.strong_awaiting_ack && !info.weak_awaiting_ack);
    assert_eq!(info.handle_count, 0);
    assert_eq!(device.handle_info(holder, 1), Err(BinderError::Invalid));
    assert_eq!(notification_sequence(&device), u64::MAX - 1);
    assert!(device.take_owner_notifications(owner).unwrap().is_empty());

    // A one-event emission fits the final sequence value.
    let handle = device.acquire_handle(holder, node, false).unwrap();
    assert_eq!(handle, 1, "failed acquisition consumed no handle number");
    assert_eq!(notification_sequence(&device), u64::MAX);
    let notifications = device.take_owner_notifications(owner).unwrap();
    assert_eq!(kinds(&notifications), [NodeNotificationKind::IncRefs]);
    assert_eq!(notifications[0].id.sequence(), u64::MAX);

    // Zero-event ACK and permanent reference changes still succeed at MAX.
    assert_eq!(
        device.acknowledge_owner_notification(owner, notifications[0].id),
        Ok(())
    );
    assert_eq!(notification_sequence(&device), u64::MAX);
    device
        .update_handle_reference(holder, handle, false, 1)
        .unwrap();
    let info = device.node_info(node).unwrap();
    assert_eq!((info.weak_count, info.handle_count), (2, 1));

    // A one-event emission (adding a strong transfer emits Acquire) is
    // rejected at MAX, leaving both sides untouched.
    assert_eq!(
        device.acquire_handle(holder, node, true),
        Err(BinderError::Overflow)
    );
    let info = device.node_info(node).unwrap();
    assert_eq!((info.strong_count, info.weak_count), (0, 2));
    assert!(!info.strong_notified);
    let handle_info = device.handle_info(holder, handle).unwrap();
    assert_eq!(
        (handle_info.transfer_strong, handle_info.weak_count),
        (0, 1)
    );
    assert!(device.take_owner_notifications(owner).unwrap().is_empty());
    assert_eq!(notification_sequence(&device), u64::MAX);
}

#[test]
fn near_max_holder_close_preflights_before_detaching() {
    let device = BinderDevice::new(0x3f).unwrap();
    let owner = open(&device, 100);
    let holder = open(&device, 200);
    let node = device.export_node(owner, 0x8100, 2, 0).unwrap();
    let handle = device.acquire_handle(holder, node, true).unwrap();
    let notifications = device.take_owner_notifications(owner).unwrap();
    assert_eq!(
        kinds(&notifications),
        [NodeNotificationKind::IncRefs, NodeNotificationKind::Acquire]
    );
    device
        .acknowledge_owner_notification(owner, notifications[0].id)
        .unwrap();
    device
        .acknowledge_owner_notification(owner, notifications[1].id)
        .unwrap();
    set_notification_sequence(&device, u64::MAX - 1);

    // Closing the holder would emit Release + DecRefs, exceeding the one
    // remaining sequence value. Preflight must reject before detaching.
    assert_eq!(device.close_connection(holder), Err(BinderError::Overflow));
    assert!(device.connection_info(holder).is_ok());
    let handle_info = device.handle_info(holder, handle).unwrap();
    assert_eq!(
        (handle_info.strong_count, handle_info.transfer_strong),
        (0, 1)
    );
    let info = device.node_info(node).unwrap();
    assert_eq!((info.strong_count, info.handle_count), (1, 1));
    assert!(info.strong_notified && info.weak_notified);
    assert_eq!(notification_sequence(&device), u64::MAX - 1);
    assert!(device.take_owner_notifications(owner).unwrap().is_empty());

    // At exact MAX, zero-event owner close and suppressed holder cleanup must
    // still succeed.
    set_notification_sequence(&device, u64::MAX);
    device.close_connection(owner).unwrap();
    assert!(device.node_info(node).unwrap().owner_closed);
    device.close_connection(holder).unwrap();
    assert_eq!(device.node_info(node), Err(BinderError::Invalid));
    assert_eq!(
        device.handle_info(holder, handle),
        Err(BinderError::PermissionDenied)
    );
    assert_eq!(notification_sequence(&device), u64::MAX);
}

#[test]
fn handle_numbers_stop_at_u32_max_and_never_reuse_zero() {
    let device = BinderDevice::new(0x3f).unwrap();
    let owner = open(&device, 100);
    let holder = open(&device, 200);
    let first_node = device.export_node(owner, 0x9000, 1, 0).unwrap();
    let second_node = device.export_node(owner, 0x9001, 2, 0).unwrap();
    let first = device.acquire_handle(holder, first_node, true).unwrap();
    assert_eq!(first, 1);
    device
        .state
        .lock()
        .unwrap()
        .objects
        .connections
        .get_mut(&holder.generation())
        .unwrap()
        .next_handle = u32::MAX;

    let last = device.acquire_handle(holder, second_node, true).unwrap();
    assert_eq!(last, u32::MAX);
    device
        .change_buffer_reference(holder, last, true, -1)
        .unwrap();
    assert_eq!(device.handle_info(holder, last), Err(BinderError::Invalid));

    // MAX -> terminal zero sentinel: no new handle is issued or wrapped.
    assert_eq!(
        device.acquire_handle(holder, second_node, true),
        Err(BinderError::Overflow)
    );
    assert_eq!(device.handle_info(holder, 0), Err(BinderError::Invalid));
    assert_eq!(
        device.pin_target_buffer(holder, 0),
        Err(BinderError::Invalid)
    );
    assert_eq!(device.handle_info(holder, first).unwrap().handle, 1);
}
