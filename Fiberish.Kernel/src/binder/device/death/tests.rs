use super::*;
use crate::binder::ProcessIdentity;

fn process(tgid: i32, epoch: u64) -> ProcessIdentity {
    ProcessIdentity::new(tgid, epoch).unwrap()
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

fn assert_death_state_empty(device: &BinderDevice) {
    let state = device.state.lock().unwrap();
    assert!(state.death.watches.is_empty());
    assert!(state.death.by_manager.is_empty());
    assert!(state.death.by_handle.is_empty());
    assert!(state.death.by_owner.is_empty());
    assert!(state.death.by_holder.is_empty());
    assert!(state.death.events.is_empty());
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

#[test]
fn manager_restart_preserves_old_death_cookie() {
    let device = BinderDevice::new(0x3f).unwrap();
    let owner = process(100, 1);
    let (manager_connection, manager_one) = open_manager(&device, owner, 1000);
    let holder = device.open_connection(owner).unwrap();

    let watch_42 = device
        .request_death_notification(holder, manager_one, 42)
        .unwrap();
    assert_eq!(watch_42.device(), device.id());
    assert_eq!(watch_42.holder(), holder);
    assert_eq!(watch_42.manager(), Some(manager_one));
    assert_eq!(watch_42.target(), DeathTarget::Manager(manager_one));
    assert_ne!(watch_42.generation(), 0);

    device.close_connection(manager_connection).unwrap();
    expect_event(&device, holder, watch_42, DeathEventKind::DeadBinder, 42);
    assert_eq!(device.take_death_event(holder).unwrap(), None);

    // Restart the manager with the sticky UID and register a second watch
    // with a different cookie while the old notice is being retired.
    let (manager_connection, manager_two) = open_manager(&device, owner, 1000);
    assert_ne!(manager_two, manager_one);
    let watch_43 = device
        .request_death_notification(holder, manager_two, 43)
        .unwrap();
    assert_ne!(watch_43, watch_42);
    assert_eq!(watch_43.manager(), Some(manager_two));

    // Deferred clear plus matching ack produces exactly one ClearDeathDone.
    device.clear_death_notification(watch_42, 42).unwrap();
    assert_eq!(device.take_death_event(holder).unwrap(), None);
    assert_eq!(
        device.clear_death_notification(watch_42, 42),
        Err(BinderError::Invalid)
    );
    device.acknowledge_death(watch_42, 42).unwrap();
    expect_event(
        &device,
        holder,
        watch_42,
        DeathEventKind::ClearDeathDone,
        42,
    );
    assert_eq!(device.take_death_event(holder).unwrap(), None);

    // Old watch identities and cookies never affect the new watch.
    assert_eq!(
        device.acknowledge_death(watch_42, 42),
        Err(BinderError::Invalid)
    );
    assert_eq!(
        device.clear_death_notification(watch_42, 42),
        Err(BinderError::Invalid)
    );
    assert_eq!(
        device.clear_death_notification(watch_43, 42),
        Err(BinderError::Invalid)
    );
    assert_eq!(
        device.acknowledge_death(watch_43, 42),
        Err(BinderError::Invalid)
    );

    device.close_connection(manager_connection).unwrap();
    expect_event(&device, holder, watch_43, DeathEventKind::DeadBinder, 43);
    device.clear_death_notification(watch_43, 43).unwrap();
    device.acknowledge_death(watch_43, 43).unwrap();
    expect_event(
        &device,
        holder,
        watch_43,
        DeathEventKind::ClearDeathDone,
        43,
    );
    assert_eq!(device.take_death_event(holder).unwrap(), None);

    device.close_connection(holder).unwrap();
    assert_death_state_empty(&device);
    assert_eq!(
        device.clear_death_notification(watch_43, 43),
        Err(BinderError::Invalid)
    );
    assert_eq!(
        device.acknowledge_death(watch_43, 43),
        Err(BinderError::Invalid)
    );
}

#[test]
fn same_holder_same_cookie_two_outstanding_deaths_stay_distinct() {
    let device = BinderDevice::new(0x3f).unwrap();
    let owner = process(100, 1);
    let holder = device.open_connection(owner).unwrap();

    let (manager_connection_one, manager_one) = open_manager(&device, owner, 1000);
    let first = device
        .request_death_notification(holder, manager_one, 42)
        .unwrap();
    device.close_connection(manager_connection_one).unwrap();

    let (manager_connection_two, manager_two) = open_manager(&device, owner, 1000);
    let second = device
        .request_death_notification(holder, manager_two, 42)
        .unwrap();
    device.close_connection(manager_connection_two).unwrap();

    assert_ne!(first, second);
    assert_eq!((first.holder(), second.holder()), (holder, holder));
    assert_eq!(
        (first.manager(), second.manager()),
        (Some(manager_one), Some(manager_two))
    );

    // Both deaths are outstanding but neither event has been delivered.
    assert_eq!(
        device.acknowledge_death(second, 42),
        Err(BinderError::Invalid)
    );
    assert_eq!(
        device.acknowledge_death(first, 42),
        Err(BinderError::Invalid)
    );
    expect_event(&device, holder, first, DeathEventKind::DeadBinder, 42);
    expect_event(&device, holder, second, DeathEventKind::DeadBinder, 42);
    assert_eq!(device.take_death_event(holder).unwrap(), None);

    // Clear both while death is pending; each clear is deferred exactly once.
    device.clear_death_notification(first, 42).unwrap();
    device.clear_death_notification(second, 42).unwrap();
    assert_eq!(
        device.clear_death_notification(first, 42),
        Err(BinderError::Invalid)
    );
    assert_eq!(
        device.clear_death_notification(second, 42),
        Err(BinderError::Invalid)
    );
    assert_eq!(device.take_death_event(holder).unwrap(), None);

    // Acknowledge out of order (second before first).
    device.acknowledge_death(second, 42).unwrap();
    expect_event(&device, holder, second, DeathEventKind::ClearDeathDone, 42);
    assert_eq!(
        device.acknowledge_death(second, 42),
        Err(BinderError::Invalid)
    );
    assert_eq!(
        device.clear_death_notification(second, 42),
        Err(BinderError::Invalid)
    );

    // Stale second operations leave first pending until its matching ack.
    assert_eq!(device.take_death_event(holder).unwrap(), None);
    device.acknowledge_death(first, 42).unwrap();
    expect_event(&device, holder, first, DeathEventKind::ClearDeathDone, 42);
    assert_eq!(device.take_death_event(holder).unwrap(), None);
    assert_eq!(
        device.acknowledge_death(first, 42),
        Err(BinderError::Invalid)
    );
    assert_eq!(
        device.clear_death_notification(first, 42),
        Err(BinderError::Invalid)
    );

    device.close_connection(holder).unwrap();
    assert_death_state_empty(&device);
}

#[test]
fn acknowledgement_requires_delivery_and_clear_before_ack_defers() {
    let device = BinderDevice::new(0x3f).unwrap();
    let owner = process(100, 1);
    let (manager_connection, manager) = open_manager(&device, owner, 1000);
    let holder = device.open_connection(owner).unwrap();
    let watch = device
        .request_death_notification(holder, manager, 7)
        .unwrap();

    device.close_connection(manager_connection).unwrap();
    // No acknowledgement before the DeadBinder event is taken.
    assert_eq!(
        device.acknowledge_death(watch, 7),
        Err(BinderError::Invalid)
    );
    assert_eq!(
        device.take_death_event(holder).unwrap().unwrap().kind,
        DeathEventKind::DeadBinder
    );
    device.acknowledge_death(watch, 7).unwrap();
    assert_eq!(
        device.acknowledge_death(watch, 7),
        Err(BinderError::Invalid)
    );
    assert_eq!(device.take_death_event(holder).unwrap(), None);

    // Clear after acknowledgement emits one ClearDeathDone and retires watch.
    device.clear_death_notification(watch, 7).unwrap();
    expect_event(&device, holder, watch, DeathEventKind::ClearDeathDone, 7);
    assert_eq!(device.take_death_event(holder).unwrap(), None);
    assert_eq!(
        device.clear_death_notification(watch, 7),
        Err(BinderError::Invalid)
    );
    assert_eq!(
        device.acknowledge_death(watch, 7),
        Err(BinderError::Invalid)
    );
    device.close_connection(holder).unwrap();
    assert_death_state_empty(&device);
}

#[test]
fn clear_while_dead_pending_waits_for_matching_delivery_and_ack() {
    let device = BinderDevice::new(0x3f).unwrap();
    let owner = process(100, 1);
    let (manager_connection, manager) = open_manager(&device, owner, 1000);
    let holder = device.open_connection(owner).unwrap();
    let watch = device
        .request_death_notification(holder, manager, 11)
        .unwrap();
    device.close_connection(manager_connection).unwrap();

    // Ack still requires delivery even with ClearPending recorded.
    assert_eq!(
        device.acknowledge_death(watch, 11),
        Err(BinderError::Invalid)
    );
    device.clear_death_notification(watch, 11).unwrap();
    assert_eq!(
        device.clear_death_notification(watch, 11),
        Err(BinderError::Invalid)
    );
    expect_event(&device, holder, watch, DeathEventKind::DeadBinder, 11);
    assert_eq!(device.take_death_event(holder).unwrap(), None);
    device.acknowledge_death(watch, 11).unwrap();
    expect_event(&device, holder, watch, DeathEventKind::ClearDeathDone, 11);
    assert_eq!(device.take_death_event(holder).unwrap(), None);
    assert_eq!(
        device.acknowledge_death(watch, 11),
        Err(BinderError::Invalid)
    );
    device.close_connection(holder).unwrap();
    assert_death_state_empty(&device);
}

#[test]
fn ack_without_clear_then_clear_later_works() {
    let device = BinderDevice::new(0x3f).unwrap();
    let owner = process(100, 1);
    let (manager_connection, manager) = open_manager(&device, owner, 1000);
    let holder = device.open_connection(owner).unwrap();
    let watch = device
        .request_death_notification(holder, manager, 9)
        .unwrap();
    device.close_connection(manager_connection).unwrap();
    expect_event(&device, holder, watch, DeathEventKind::DeadBinder, 9);
    device.acknowledge_death(watch, 9).unwrap();
    assert_eq!(device.take_death_event(holder).unwrap(), None);

    // The watch remains active until cleared; wrong cookie does not mutate.
    assert_eq!(
        device.clear_death_notification(watch, 10),
        Err(BinderError::Invalid)
    );
    assert_eq!(device.take_death_event(holder).unwrap(), None);
    device.clear_death_notification(watch, 9).unwrap();
    expect_event(&device, holder, watch, DeathEventKind::ClearDeathDone, 9);
    assert_eq!(device.take_death_event(holder).unwrap(), None);
    device.close_connection(holder).unwrap();
    assert_death_state_empty(&device);
}

#[test]
fn clear_before_death_emits_once_and_stale_registration_is_rejected() {
    let device = BinderDevice::new(0x3f).unwrap();
    let owner = process(100, 1);
    let (manager_connection, manager) = open_manager(&device, owner, 1000);
    let holder = device.open_connection(owner).unwrap();
    let watch = device
        .request_death_notification(holder, manager, 5)
        .unwrap();

    assert_eq!(
        device.clear_death_notification(watch, 6),
        Err(BinderError::Invalid)
    );
    assert_eq!(
        device.acknowledge_death(watch, 5),
        Err(BinderError::Invalid)
    );
    device.clear_death_notification(watch, 5).unwrap();
    expect_event(&device, holder, watch, DeathEventKind::ClearDeathDone, 5);
    assert_eq!(device.take_death_event(holder).unwrap(), None);

    // Manager death after cancellation emits nothing.
    device.close_connection(manager_connection).unwrap();
    assert_eq!(device.take_death_event(holder).unwrap(), None);
    // Stale manager registration is rejected before mutation.
    assert_eq!(
        device.request_death_notification(holder, manager, 5),
        Err(BinderError::Invalid)
    );
    assert_death_state_empty(&device);

    // Failed registration and clear do not consume a watch generation.
    let before = device.state.lock().unwrap().death.next_watch_generation;
    let (manager_connection, manager_two) = open_manager(&device, owner, 1000);
    let watch = device
        .request_death_notification(holder, manager_two, 12)
        .unwrap();
    assert_eq!(watch.generation(), before + 1);
    assert_eq!(
        device.request_death_notification(holder, manager_two, 13),
        Err(BinderError::Busy)
    );
    let after_busy = device.state.lock().unwrap().death.next_watch_generation;
    assert_eq!(after_busy, before + 1);
    assert_eq!(
        device.clear_death_notification(watch, 13),
        Err(BinderError::Invalid)
    );
    assert_eq!(
        device.state.lock().unwrap().death.next_watch_generation,
        before + 1
    );
    device.clear_death_notification(watch, 12).unwrap();
    expect_event(&device, holder, watch, DeathEventKind::ClearDeathDone, 12);
    device.close_connection(manager_connection).unwrap();
    assert_eq!(device.take_death_event(holder).unwrap(), None);
    device.close_connection(holder).unwrap();
    assert_death_state_empty(&device);
}

#[test]
fn same_cookie_reuse_and_multiple_independent_clients() {
    let device = BinderDevice::new(0x3f).unwrap();
    let owner = process(100, 1);
    let (manager_connection, manager) = open_manager(&device, owner, 1000);
    let holder_one = device.open_connection(owner).unwrap();
    let holder_two = device.open_connection(owner).unwrap();
    let holder_three = device.open_connection(owner).unwrap();

    let old_watch = device
        .request_death_notification(holder_one, manager, 42)
        .unwrap();
    assert_eq!(
        device.request_death_notification(holder_one, manager, 43),
        Err(BinderError::Busy)
    );
    assert_eq!(
        device.request_death_notification(holder_one, manager, 42),
        Err(BinderError::Busy)
    );
    let other_watch = device
        .request_death_notification(holder_two, manager, 42)
        .unwrap();
    let third_watch = device
        .request_death_notification(holder_three, manager, 99)
        .unwrap();
    assert_ne!(old_watch, other_watch);
    assert_ne!(old_watch, third_watch);
    assert_ne!(other_watch, third_watch);

    // Holder close discards only its own watch and pending notice.
    device.close_connection(holder_two).unwrap();
    assert_eq!(
        device.take_death_event(holder_two),
        Err(BinderError::PermissionDenied)
    );
    device.close_connection(manager_connection).unwrap();
    expect_event(
        &device,
        holder_one,
        old_watch,
        DeathEventKind::DeadBinder,
        42,
    );
    expect_event(
        &device,
        holder_three,
        third_watch,
        DeathEventKind::DeadBinder,
        99,
    );
    assert_eq!(device.take_death_event(holder_one).unwrap(), None);
    assert_eq!(device.take_death_event(holder_three).unwrap(), None);

    // Independent acknowledgement and clearing do not cross clients.
    device.acknowledge_death(old_watch, 42).unwrap();
    assert_eq!(
        device.acknowledge_death(other_watch, 42),
        Err(BinderError::Invalid)
    );
    device.clear_death_notification(old_watch, 42).unwrap();
    expect_event(
        &device,
        holder_one,
        old_watch,
        DeathEventKind::ClearDeathDone,
        42,
    );
    device.clear_death_notification(third_watch, 99).unwrap();
    assert_eq!(
        device.clear_death_notification(third_watch, 99),
        Err(BinderError::Invalid)
    );
    assert_eq!(device.take_death_event(holder_three).unwrap(), None);
    device.acknowledge_death(third_watch, 99).unwrap();
    expect_event(
        &device,
        holder_three,
        third_watch,
        DeathEventKind::ClearDeathDone,
        99,
    );

    // A reused cookie on a fresh manager generation creates a distinct watch
    // and an old acknowledgement cannot touch it.
    let (manager_connection, manager_two) = open_manager(&device, owner, 1000);
    let reused_watch = device
        .request_death_notification(holder_one, manager_two, 42)
        .unwrap();
    assert_ne!(reused_watch, old_watch);
    assert_ne!(reused_watch, other_watch);
    assert_eq!(
        device.acknowledge_death(old_watch, 42),
        Err(BinderError::Invalid)
    );
    device.close_connection(manager_connection).unwrap();
    expect_event(
        &device,
        holder_one,
        reused_watch,
        DeathEventKind::DeadBinder,
        42,
    );

    device.close_connection(holder_one).unwrap();
    device.close_connection(holder_three).unwrap();
    assert_death_state_empty(&device);
}

#[test]
fn cross_device_operations_are_rejected_before_mutation() {
    let binder = BinderDevice::new(0x3f).unwrap();
    let hwbinder = BinderDevice::new(0x3e).unwrap();
    let owner = process(100, 1);
    let (binder_manager_connection, binder_manager) = open_manager(&binder, owner, 1000);
    let (hw_manager_connection, hw_manager) = open_manager(&hwbinder, owner, 2000);
    let binder_holder = binder.open_connection(owner).unwrap();
    let hw_holder = hwbinder.open_connection(owner).unwrap();
    let binder_watch = binder
        .request_death_notification(binder_holder, binder_manager, 1)
        .unwrap();
    let hw_watch = hwbinder
        .request_death_notification(hw_holder, hw_manager, 1)
        .unwrap();

    assert_eq!(
        hwbinder.request_death_notification(binder_holder, hw_manager, 1),
        Err(BinderError::PermissionDenied)
    );
    assert_eq!(
        hwbinder.request_death_notification(hw_holder, binder_manager, 1),
        Err(BinderError::Invalid)
    );
    assert_eq!(
        binder.request_death_notification(hw_holder, binder_manager, 1),
        Err(BinderError::PermissionDenied)
    );
    assert_eq!(
        hwbinder.take_death_event(binder_holder),
        Err(BinderError::PermissionDenied)
    );
    assert_eq!(
        hwbinder.clear_death_notification(binder_watch, 1),
        Err(BinderError::PermissionDenied)
    );
    assert_eq!(
        hwbinder.acknowledge_death(binder_watch, 1),
        Err(BinderError::PermissionDenied)
    );
    assert_eq!(
        binder.clear_death_notification(hw_watch, 1),
        Err(BinderError::PermissionDenied)
    );
    assert_eq!(
        binder.acknowledge_death(hw_watch, 1),
        Err(BinderError::PermissionDenied)
    );
    assert_eq!(
        binder.take_death_event(hw_holder),
        Err(BinderError::PermissionDenied)
    );

    binder.close_connection(binder_manager_connection).unwrap();
    expect_event(
        &binder,
        binder_holder,
        binder_watch,
        DeathEventKind::DeadBinder,
        1,
    );
    assert_eq!(hwbinder.take_death_event(hw_holder).unwrap(), None);
    hwbinder.close_connection(hw_manager_connection).unwrap();
    expect_event(
        &hwbinder,
        hw_holder,
        hw_watch,
        DeathEventKind::DeadBinder,
        1,
    );

    binder.close_connection(binder_holder).unwrap();
    hwbinder.close_connection(hw_holder).unwrap();
    assert_death_state_empty(&binder);
    assert_death_state_empty(&hwbinder);
}

#[test]
fn own_connection_close_does_not_notify_itself() {
    let device = BinderDevice::new(0x3f).unwrap();
    let owner = process(100, 1);
    let (manager_connection, manager) = open_manager(&device, owner, 1000);
    let watch = device
        .request_death_notification(manager_connection, manager, 5)
        .unwrap();

    device.close_connection(manager_connection).unwrap();
    assert_eq!(watch.manager(), Some(manager));
    assert_eq!(
        device.take_death_event(manager_connection),
        Err(BinderError::PermissionDenied)
    );
    assert_death_state_empty(&device);
}

#[test]
fn watch_generation_overflow_does_not_mutate() {
    let device = BinderDevice::new(0x3f).unwrap();
    let owner = process(100, 1);
    let (manager_connection, manager) = open_manager(&device, owner, 1000);
    let holder = device.open_connection(owner).unwrap();
    let other_holder = device.open_connection(owner).unwrap();

    device.state.lock().unwrap().death.next_watch_generation = u64::MAX - 1;
    let last = device
        .request_death_notification(holder, manager, 1)
        .unwrap();
    assert_eq!(last.generation(), u64::MAX);
    assert_eq!(
        device.request_death_notification(other_holder, manager, 2),
        Err(BinderError::Overflow)
    );
    {
        let state = device.state.lock().unwrap();
        assert_eq!(state.death.next_watch_generation, u64::MAX);
        assert_eq!(state.death.watches.len(), 1);
        assert_eq!(state.death.by_holder.len(), 1);
        assert_eq!(state.death.by_manager[&manager].len(), 1);
        assert!(state.death.events.is_empty());
    }
    // Idempotent duplicate rejection reports EBUSY without consuming anything.
    assert_eq!(
        device.request_death_notification(holder, manager, 1),
        Err(BinderError::Busy)
    );
    assert_eq!(device.take_death_event(other_holder).unwrap(), None);
    device.clear_death_notification(last, 1).unwrap();
    assert_eq!(
        device.request_death_notification(other_holder, manager, 2),
        Err(BinderError::Overflow)
    );
    device.close_connection(holder).unwrap();
    device.close_connection(other_holder).unwrap();
    device.close_connection(manager_connection).unwrap();
    assert_death_state_empty(&device);
}

#[cfg(not(target_arch = "wasm32"))]
#[test]
fn owner_holder_close_races_clean_up_without_resurrection() {
    use std::sync::mpsc::sync_channel;
    use std::sync::Arc;
    use std::time::Duration;

    let device = Arc::new(BinderDevice::new(0x3f).unwrap());
    let owner = process(100, 1);
    for round in 0..8u64 {
        let manager_connection = device.open_connection(owner).unwrap();
        let manager = device
            .register_context_manager(manager_connection, owner, 1000)
            .unwrap();
        let holder = device.open_connection(owner).unwrap();
        let watch = device
            .request_death_notification(holder, manager, round + 1)
            .unwrap();

        let results = std::thread::scope(|scope| {
            let (manager_tx, manager_rx) = sync_channel::<()>(1);
            let (holder_tx, holder_rx) = sync_channel::<()>(1);
            let manager_device = Arc::clone(&device);
            let manager_join = scope.spawn(move || {
                manager_rx
                    .recv_timeout(Duration::from_secs(5))
                    .ok()
                    .map(|()| manager_device.close_connection(manager_connection))
            });
            let holder_device = Arc::clone(&device);
            let holder_join = scope.spawn(move || {
                holder_rx
                    .recv_timeout(Duration::from_secs(5))
                    .ok()
                    .map(|()| holder_device.close_connection(holder))
            });
            let _ = manager_tx.try_send(());
            let _ = holder_tx.try_send(());
            [manager_join.join().unwrap(), holder_join.join().unwrap()]
        });
        assert_eq!(results, [Some(Ok(())), Some(Ok(()))]);
        assert_eq!(
            device.clear_death_notification(watch, round + 1),
            Err(BinderError::Invalid)
        );
        assert_eq!(
            device.take_death_event(holder),
            Err(BinderError::PermissionDenied)
        );
        assert_death_state_empty(&device);
        assert!(device.state.lock().unwrap().connections.is_empty());
    }
}
