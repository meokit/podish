//! Death notifications for the Rust Binder device model.
//!
//! Mirrors the cookie/lifecycle state of `BinderDeviceInode.Objects.cs`
//! `SetDeathNotification`, `NotifyDeath`, `ClearDeathNotification`,
//! `AcknowledgeDeath` and the manager/ordinary-node parts of `Release`.
//! No managed calls, scheduler callbacks, guest ABI or production ioctl
//! wiring are provided here.
//!
//! All mutable state lives under the existing per-device `Mutex<State>`. Watch
//! identity is a checked generation tuple (device, holder connection, typed
//! target and one shared watch generation), so cookie reuse, manager restart
//! and handle reuse cannot alias old and new watches. Per-holder queues hold
//! at most one `DeadBinder` per live watch in a single FIFO across manager and
//! handle targets. Cleanup indexes by manager, handle target, node owner and
//! holder avoid scanning unrelated connections or devices. Two small
//! per-holder indexes hold generation IDs only: active manager watches by
//! cookie (oldest generation first) and delivered `DeadBinder` watches by
//! cookie (delivery order).
//!
//! Ordinary handle watches retain the exact holder handle while the watch
//! exists (even with zero strong/weak/transfer references) without fabricating
//! reference or pin counts. Completing an exact clear removes the handle only
//! if no references remain; the owner node stays until both the last handle
//! and the owner's `DecRefs` delivery are complete, whichever comes last.
//!
//! Guest commands resolve against the caller's exact live member and the
//! per-holder indexes: handle-0 request targets the current manager, nonzero
//! request/clear target the live holder handle, handle-0 clear picks the
//! oldest active manager generation for the holder cookie (rejecting a
//! duplicate pending clear without skipping), and `DeadBinderDone(cookie)`
//! picks the oldest delivered unacknowledged watch in delivery order across
//! targets. Same-cookie wire commands cannot distinguish a replay from the
//! next eligible watch once the prior one finished.

use super::object::NodeId;
use super::{
    BinderDevice, BinderError, BinderResult, ConnectionHandle, DeviceId, ManagerId, State,
};
use std::collections::hash_map::Entry;
use std::collections::{BTreeSet, HashMap, HashSet, VecDeque};

/// Exact watched object for a death watch. Manager watches track a context
/// manager generation; ordinary handle watches track a held nonzero handle and
/// the node it refers to.
#[derive(Clone, Copy, Debug, Eq, Hash, PartialEq)]
pub enum DeathTarget {
    Manager(ManagerId),
    Handle { node: NodeId, handle: u32 },
}

/// Opaque, device-local watch identity. Includes the owning device, holder
/// connection, typed target and a unique watch generation; the guest-visible
/// cookie is checked separately.
#[derive(Clone, Copy, Debug, Eq, Hash, PartialEq)]
pub struct DeathWatchId {
    device: DeviceId,
    holder: ConnectionHandle,
    target: DeathTarget,
    generation: u64,
}

impl DeathWatchId {
    pub fn device(self) -> DeviceId {
        self.device
    }

    pub fn holder(self) -> ConnectionHandle {
        self.holder
    }

    pub fn target(self) -> DeathTarget {
        self.target
    }

    /// The watched manager generation for context-handle watches; `None` for
    /// ordinary handle watches.
    pub fn manager(self) -> Option<ManagerId> {
        match self.target {
            DeathTarget::Manager(manager) => Some(manager),
            DeathTarget::Handle { .. } => None,
        }
    }

    pub fn generation(self) -> u64 {
        self.generation
    }
}

/// Queued `BrDeadBinder` or `BrClearDeathDone` notification kind.
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum DeathEventKind {
    DeadBinder,
    ClearDeathDone,
}

/// One pending death notification for a holder connection.
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub struct DeathEvent {
    pub watch: DeathWatchId,
    pub kind: DeathEventKind,
    pub cookie: u64,
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
enum DeathPhase {
    /// Live watch waiting for its manager or node owner to close, or cancellation.
    Watching,
    /// Target closed; one `DeadBinder` is queued for delivery.
    Queued,
    /// `DeadBinder` was taken once; acknowledgement is now allowed.
    Delivered,
    /// Death acknowledged without clear; watch stays active until clear.
    Acknowledged,
}

struct DeathWatchRecord {
    id: DeathWatchId,
    cookie: u64,
    phase: DeathPhase,
    /// Deferred clear request recorded only while death is Queued/Delivered.
    clear_pending: bool,
}

#[derive(Default)]
pub(super) struct DeathState {
    next_watch_generation: u64,
    watches: HashMap<u64, DeathWatchRecord>,
    /// Per manager: holder -> watch generation. A manager can have at most one
    /// active watch per holder; removal keeps this O(1).
    by_manager: HashMap<ManagerId, HashMap<ConnectionHandle, u64>>,
    /// Exact ordinary handle target per holder -> watch generation.
    by_handle: HashMap<(ConnectionHandle, NodeId, u32), u64>,
    /// Per node-owning connection: ordinary handle watch generations, for one
    /// indexed owner-close lookup without scanning unrelated watches.
    by_owner: HashMap<ConnectionHandle, BTreeSet<u64>>,
    /// Per holder connection: its active watch generations, for close cleanup.
    by_holder: HashMap<ConnectionHandle, HashSet<u64>>,
    /// Per holder and cookie: active manager watch generations ordered by
    /// registration (generation) for handle-0 clear resolution.
    manager_cookies: HashMap<(ConnectionHandle, u64), BTreeSet<u64>>,
    /// Per holder and cookie: delivered, not yet acknowledged `DeadBinder`
    /// watch generations in delivery order for cookie-only `DeadBinderDone`.
    delivered: HashMap<(ConnectionHandle, u64), VecDeque<u64>>,
    /// FIFO notifications for each live holder connection.
    events: HashMap<ConnectionHandle, VecDeque<DeathEvent>>,
}

impl DeathState {
    fn enqueue(&mut self, holder: ConnectionHandle, event: DeathEvent) {
        self.events.entry(holder).or_default().push_back(event);
    }

    fn remove_delivered(&mut self, holder: ConnectionHandle, cookie: u64, generation: u64) {
        if let Entry::Occupied(mut entry) = self.delivered.entry((holder, cookie)) {
            let queue = entry.get_mut();
            if queue.front() == Some(&generation) {
                queue.pop_front();
            } else if let Some(index) = queue.iter().position(|&candidate| candidate == generation)
            {
                let _ = queue.remove(index);
            }
            if queue.is_empty() {
                entry.remove();
            }
        }
    }

    fn remove_manager_cookie(&mut self, holder: ConnectionHandle, cookie: u64, generation: u64) {
        if let Entry::Occupied(mut entry) = self.manager_cookies.entry((holder, cookie)) {
            let generations = entry.get_mut();
            generations.remove(&generation);
            if generations.is_empty() {
                entry.remove();
            }
        }
    }

    fn oldest_manager_watch(
        &self,
        holder: ConnectionHandle,
        cookie: u64,
    ) -> BinderResult<DeathWatchId> {
        let generation = self
            .manager_cookies
            .get(&(holder, cookie))
            .and_then(BTreeSet::first)
            .copied()
            .ok_or(BinderError::Invalid)?;
        let record = self.watches.get(&generation).ok_or(BinderError::Invalid)?;
        if record.cookie != cookie
            || record.id.holder != holder
            || !matches!(record.id.target, DeathTarget::Manager(_))
        {
            return Err(BinderError::Invalid);
        }
        Ok(record.id)
    }

    fn handle_watch(
        &self,
        holder: ConnectionHandle,
        node: NodeId,
        handle: u32,
        cookie: u64,
    ) -> BinderResult<DeathWatchId> {
        let generation = self
            .by_handle
            .get(&(holder, node, handle))
            .copied()
            .ok_or(BinderError::Invalid)?;
        let record = self.watches.get(&generation).ok_or(BinderError::Invalid)?;
        if record.cookie != cookie
            || record.id.holder != holder
            || record.id.target != (DeathTarget::Handle { node, handle })
        {
            return Err(BinderError::Invalid);
        }
        Ok(record.id)
    }

    fn oldest_delivered(
        &self,
        holder: ConnectionHandle,
        cookie: u64,
    ) -> BinderResult<DeathWatchId> {
        let generation = self
            .delivered
            .get(&(holder, cookie))
            .and_then(|queue| queue.front().copied())
            .ok_or(BinderError::Invalid)?;
        let record = self.watches.get(&generation).ok_or(BinderError::Invalid)?;
        if record.cookie != cookie
            || record.id.holder != holder
            || record.phase != DeathPhase::Delivered
        {
            return Err(BinderError::Invalid);
        }
        Ok(record.id)
    }

    fn insert_watch(
        &mut self,
        device: DeviceId,
        holder: ConnectionHandle,
        target: DeathTarget,
        cookie: u64,
        phase: DeathPhase,
    ) -> BinderResult<DeathWatchId> {
        let generation = self
            .next_watch_generation
            .checked_add(1)
            .ok_or(BinderError::Overflow)?;
        self.next_watch_generation = generation;
        let id = DeathWatchId {
            device,
            holder,
            target,
            generation,
        };
        self.watches.insert(
            generation,
            DeathWatchRecord {
                id,
                cookie,
                phase,
                clear_pending: false,
            },
        );
        match target {
            DeathTarget::Manager(manager) => {
                self.by_manager
                    .entry(manager)
                    .or_default()
                    .insert(holder, generation);
                self.manager_cookies
                    .entry((holder, cookie))
                    .or_default()
                    .insert(generation);
            }
            DeathTarget::Handle { node, handle } => {
                self.by_handle.insert((holder, node, handle), generation);
                if phase == DeathPhase::Watching {
                    self.by_owner
                        .entry(node.owner())
                        .or_default()
                        .insert(generation);
                }
            }
        }
        self.by_holder.entry(holder).or_default().insert(generation);
        Ok(id)
    }

    /// Shared `Watching` -> `Queued` transition for manager and node-owner
    /// close. Returns the holder and single queued `DeadBinder`.
    fn queue_watching_death(&mut self, generation: u64) -> Option<(ConnectionHandle, DeathEvent)> {
        let record = self.watches.get_mut(&generation)?;
        if record.phase != DeathPhase::Watching {
            return None;
        }
        record.phase = DeathPhase::Queued;
        Some((
            record.id.holder,
            DeathEvent {
                watch: record.id,
                kind: DeathEventKind::DeadBinder,
                cookie: record.cookie,
            },
        ))
    }

    fn watch_mut(
        &mut self,
        watch: DeathWatchId,
        cookie: u64,
    ) -> BinderResult<&mut DeathWatchRecord> {
        let record = self
            .watches
            .get_mut(&watch.generation)
            .ok_or(BinderError::Invalid)?;
        if record.id != watch || record.cookie != cookie {
            return Err(BinderError::Invalid);
        }
        Ok(record)
    }

    /// Shared end of cancellation/acknowledged clear: queue exactly one
    /// `ClearDeathDone` and retire the watch from all indexes.
    fn complete_clear(&mut self, watch: DeathWatchId, cookie: u64) {
        self.enqueue(
            watch.holder,
            DeathEvent {
                watch,
                kind: DeathEventKind::ClearDeathDone,
                cookie,
            },
        );
        self.remove_watch(watch.generation);
    }

    fn remove_watch(&mut self, generation: u64) -> Option<DeathWatchRecord> {
        let record = self.watches.remove(&generation)?;
        match record.id.target {
            DeathTarget::Manager(manager) => {
                if let Some(holders) = self.by_manager.get_mut(&manager) {
                    holders.remove(&record.id.holder);
                    if holders.is_empty() {
                        self.by_manager.remove(&manager);
                    }
                }
                self.remove_manager_cookie(record.id.holder, record.cookie, generation);
            }
            DeathTarget::Handle { node, handle } => {
                self.by_handle.remove(&(record.id.holder, node, handle));
                let owner = node.owner();
                if let Some(watches) = self.by_owner.get_mut(&owner) {
                    watches.remove(&generation);
                    if watches.is_empty() {
                        self.by_owner.remove(&owner);
                    }
                }
            }
        }
        if let Some(watches) = self.by_holder.get_mut(&record.id.holder) {
            watches.remove(&generation);
            if watches.is_empty() {
                self.by_holder.remove(&record.id.holder);
            }
        }
        Some(record)
    }

    pub(super) fn has_handle_watch(
        &self,
        holder: ConnectionHandle,
        node: NodeId,
        handle: u32,
    ) -> bool {
        self.by_handle.contains_key(&(holder, node, handle))
    }

    fn discard_holder(&mut self, holder: ConnectionHandle) {
        if let Some(generations) = self.by_holder.remove(&holder) {
            for generation in generations {
                if let Some(record) = self.remove_watch(generation) {
                    self.delivered.remove(&(record.id.holder, record.cookie));
                }
            }
        }
        self.events.remove(&holder);
    }
}

impl State {
    /// Manager connection close: notify one `DeadBinder` per watching watch of
    /// this exact manager generation. Watches held by the closing connection
    /// or an already closed holder are skipped and later discarded by holder
    /// cleanup.
    pub(super) fn on_manager_closed(&mut self, manager: ManagerId, closing: ConnectionHandle) {
        let State {
            connections, death, ..
        } = self;
        let Some(watchers) = death.by_manager.remove(&manager) else {
            return;
        };
        for (holder, generation) in watchers {
            if holder == closing || !connections.contains_key(&holder.generation()) {
                continue;
            }
            if let Some((queued_holder, event)) = death.queue_watching_death(generation) {
                death.enqueue(queued_holder, event);
            }
        }
    }

    /// Holder connection close: drop all its watches and pending notices so
    /// no later manager or node-owner close can resurrect them.
    pub(super) fn on_connection_closed(&mut self, connection: ConnectionHandle) {
        self.death.discard_holder(connection);
    }

    /// Shared manager-watch registration after caller connection validation.
    /// `requested` is `Some(manager)` for the typed API and `None` for the
    /// guest handle-0 command, which always targets the current manager.
    pub(super) fn request_manager_death_watch(
        &mut self,
        device: DeviceId,
        holder: ConnectionHandle,
        requested: Option<ManagerId>,
        cookie: u64,
    ) -> BinderResult<DeathWatchId> {
        let current = self.manager.ok_or(BinderError::Invalid)?.id;
        if requested.is_some_and(|requested| requested != current) {
            return Err(BinderError::Invalid);
        }
        if self
            .death
            .by_manager
            .get(&current)
            .is_some_and(|holders| holders.contains_key(&holder))
        {
            return Err(BinderError::Busy);
        }
        self.death.insert_watch(
            device,
            holder,
            DeathTarget::Manager(current),
            cookie,
            DeathPhase::Watching,
        )
    }

    /// Shared ordinary-handle watch registration after caller connection
    /// validation.
    pub(super) fn request_handle_death_watch(
        &mut self,
        device: DeviceId,
        holder: ConnectionHandle,
        handle: u32,
        cookie: u64,
    ) -> BinderResult<DeathWatchId> {
        if handle == 0 {
            return Err(BinderError::Invalid);
        }
        let (node, owner_closed) = self.objects.handle_death_target(holder, handle)?;
        if self.death.has_handle_watch(holder, node, handle) {
            return Err(BinderError::Busy);
        }
        let phase = if owner_closed {
            DeathPhase::Queued
        } else {
            DeathPhase::Watching
        };
        let watch = self.death.insert_watch(
            device,
            holder,
            DeathTarget::Handle { node, handle },
            cookie,
            phase,
        )?;
        if owner_closed {
            self.death.enqueue(
                holder,
                DeathEvent {
                    watch,
                    kind: DeathEventKind::DeadBinder,
                    cookie,
                },
            );
        }
        Ok(watch)
    }

    /// Shared clear transition for one exact watch and cookie. Queues one
    /// `ClearDeathDone` immediately or defers it until the matching
    /// acknowledgement; duplicate clears of a pending watch fail `EINVAL`.
    fn clear_death_watch(&mut self, watch: DeathWatchId, cookie: u64) -> BinderResult<()> {
        let complete_now = {
            let record = self.death.watch_mut(watch, cookie)?;
            if record.clear_pending {
                return Err(BinderError::Invalid);
            }
            if matches!(record.phase, DeathPhase::Queued | DeathPhase::Delivered) {
                record.clear_pending = true;
                false
            } else {
                true
            }
        };
        if complete_now {
            self.complete_death_clear(watch, cookie);
        }
        Ok(())
    }

    /// Guest `BC_CLEAR_DEATH_NOTIFICATION`: resolve the watch from the holder
    /// connection's handle and cookie, then apply the shared clear transition.
    pub(super) fn clear_death_command(
        &mut self,
        holder: ConnectionHandle,
        handle: u32,
        cookie: u64,
    ) -> BinderResult<()> {
        let watch = if handle == 0 {
            self.death.oldest_manager_watch(holder, cookie)?
        } else {
            let node = self.objects.handle_death_target(holder, handle)?.0;
            self.death.handle_watch(holder, node, handle, cookie)?
        };
        self.clear_death_watch(watch, cookie)
    }

    /// Shared acknowledgement transition for one exact delivered watch.
    fn acknowledge_death_watch(&mut self, watch: DeathWatchId, cookie: u64) -> BinderResult<()> {
        let clear_pending = {
            let record = self.death.watch_mut(watch, cookie)?;
            if record.phase != DeathPhase::Delivered {
                return Err(BinderError::Invalid);
            }
            if record.clear_pending {
                true
            } else {
                record.phase = DeathPhase::Acknowledged;
                false
            }
        };
        self.death
            .remove_delivered(watch.holder, cookie, watch.generation);
        if clear_pending {
            self.complete_death_clear(watch, cookie);
        }
        Ok(())
    }

    /// Guest `BC_DEAD_BINDER_DONE`: cookie-only resolution to the oldest
    /// delivered, not yet acknowledged `DeadBinder` of this holder and cookie.
    pub(super) fn dead_binder_done_command(
        &mut self,
        holder: ConnectionHandle,
        cookie: u64,
    ) -> BinderResult<()> {
        let watch = self.death.oldest_delivered(holder, cookie)?;
        self.acknowledge_death_watch(watch, cookie)
    }

    /// Node-owner connection close: enqueue one `DeadBinder` per live ordinary
    /// handle watch on nodes owned by this exact connection generation. Watches
    /// held by the closing connection itself or an already closed holder are
    /// skipped and later discarded by holder cleanup.
    pub(super) fn on_owner_closed(&mut self, owner: ConnectionHandle) {
        let State {
            connections, death, ..
        } = self;
        let Some(generations) = death.by_owner.remove(&owner) else {
            return;
        };
        for generation in generations {
            let Some(holder) = death
                .watches
                .get(&generation)
                .map(|record| record.id.holder)
            else {
                continue;
            };
            if holder == owner || !connections.contains_key(&holder.generation()) {
                continue;
            }
            if let Some((queued_holder, event)) = death.queue_watching_death(generation) {
                death.enqueue(queued_holder, event);
            }
        }
    }

    /// Shared exact-clear completion: queue one `ClearDeathDone`, retire the
    /// watch from all indexes, and drop an ordinary handle that has no
    /// remaining references. Node retirement still follows normal reference
    /// and `DecRefs` delivery lifetime.
    fn complete_death_clear(&mut self, watch: DeathWatchId, cookie: u64) {
        self.death.complete_clear(watch, cookie);
        if let DeathTarget::Handle { node, handle } = watch.target {
            self.objects
                .remove_handle_if_unused(watch.holder, node, handle);
        }
    }
}

impl BinderDevice {
    /// Registers an exact death watch on `manager`'s context handle 0 for a
    /// live holder `ConnectionHandle`. Rejects foreign/closed holders and
    /// stale managers before mutation; a duplicate active watch on the same
    /// manager and holder returns `EBUSY`. Watch generation exhaustion returns
    /// `EOVERFLOW` with no mutation.
    pub fn request_death_notification(
        &self,
        holder: ConnectionHandle,
        manager: ManagerId,
        cookie: u64,
    ) -> BinderResult<DeathWatchId> {
        if holder.device() != self.id() {
            return Err(BinderError::PermissionDenied);
        }
        if manager.device() != self.id() {
            return Err(BinderError::Invalid);
        }
        let mut state = self.state.lock().unwrap();
        if !state.connections.contains_key(&holder.generation()) {
            return Err(BinderError::PermissionDenied);
        }
        state.request_manager_death_watch(self.id, holder, Some(manager), cookie)
    }

    /// Registers an exact death watch on an ordinary nonzero handle held by a
    /// live holder connection. Invalid zero/missing handles return `EINVAL`,
    /// closed or foreign holders `EPERM`, and a duplicate active watch on the
    /// same holder handle `EBUSY`. Generation exhaustion returns `EOVERFLOW`
    /// with no mutation. If the watched node owner is already closed, the new
    /// watch immediately queues one `DeadBinder` for the holder.
    pub fn request_handle_death_notification(
        &self,
        holder: ConnectionHandle,
        handle: u32,
        cookie: u64,
    ) -> BinderResult<DeathWatchId> {
        if holder.device() != self.id() {
            return Err(BinderError::PermissionDenied);
        }
        let mut state = self.state.lock().unwrap();
        if !state.connections.contains_key(&holder.generation()) {
            return Err(BinderError::PermissionDenied);
        }
        state.request_handle_death_watch(self.id, holder, handle, cookie)
    }

    /// Requests clear of an exact watch. While death is queued or delivered,
    /// clear is deferred until the matching acknowledgement; otherwise one
    /// `ClearDeathDone` is queued and the watch is removed. Stale/foreign
    /// watches, cookie mismatches and duplicate clear requests are rejected
    /// before mutation.
    pub fn clear_death_notification(&self, watch: DeathWatchId, cookie: u64) -> BinderResult<()> {
        validate_watch_device(self.id, watch)?;
        let mut state = self.state.lock().unwrap();
        state.clear_death_watch(watch, cookie)
    }

    /// Pops the next pending notification for a live holder connection. A
    /// `DeadBinder` is popped only when its exact watch is still queued and
    /// can be marked delivered; otherwise this fails `EINVAL` without popping.
    /// Closed/foreign holders fail `EPERM`; an empty queue returns `None`.
    pub fn take_death_event(&self, holder: ConnectionHandle) -> BinderResult<Option<DeathEvent>> {
        if holder.device() != self.id() {
            return Err(BinderError::PermissionDenied);
        }
        let mut state = self.state.lock().unwrap();
        let State {
            connections, death, ..
        } = &mut *state;
        let DeathState {
            watches,
            delivered,
            events,
            ..
        } = death;
        if !connections.contains_key(&holder.generation()) {
            return Err(BinderError::PermissionDenied);
        }
        let Some(queue) = events.get_mut(&holder) else {
            return Ok(None);
        };
        let Some(event) = queue.front().copied() else {
            return Ok(None);
        };
        if event.kind == DeathEventKind::DeadBinder {
            let record = watches
                .get_mut(&event.watch.generation)
                .ok_or(BinderError::Invalid)?;
            if record.id != event.watch
                || record.cookie != event.cookie
                || record.phase != DeathPhase::Queued
            {
                return Err(BinderError::Invalid);
            }
            record.phase = DeathPhase::Delivered;
            delivered
                .entry((event.watch.holder, event.cookie))
                .or_default()
                .push_back(event.watch.generation);
        }
        queue.pop_front();
        let empty = queue.is_empty();
        if empty {
            events.remove(&holder);
        }
        Ok(Some(event))
    }

    /// Acknowledges a delivered death for an exact watch and cookie. Rejected
    /// before mutation when the watch is stale/foreign, the cookie differs,
    /// no death is delivered, or a duplicate acknowledgement is attempted.
    /// A pending deferred clear then queues one `ClearDeathDone` and removes
    /// the watch; otherwise the watch becomes acknowledged and stays active
    /// until a later clear.
    pub fn acknowledge_death(&self, watch: DeathWatchId, cookie: u64) -> BinderResult<()> {
        validate_watch_device(self.id, watch)?;
        let mut state = self.state.lock().unwrap();
        state.acknowledge_death_watch(watch, cookie)
    }
}

fn validate_watch_device(device: DeviceId, watch: DeathWatchId) -> BinderResult<()> {
    if watch.device != device || watch.holder.device() != device {
        return Err(BinderError::PermissionDenied);
    }
    let target_device_ok = match watch.target {
        DeathTarget::Manager(manager) => manager.device() == device,
        DeathTarget::Handle { node, .. } => {
            node.device() == device && node.owner().device() == device
        }
    };
    if !target_device_ok {
        return Err(BinderError::PermissionDenied);
    }
    Ok(())
}

#[cfg(test)]
mod ordinary_tests;
#[cfg(test)]
mod tests;

#[cfg(test)]
mod index_tests {
    use super::*;
    use crate::binder::{BinderCommand, ProcessIdentity, ThreadIdentity};

    fn assert_death_indexes_empty(device: &BinderDevice) {
        let state = device.state.lock().unwrap();
        assert!(state.death.watches.is_empty());
        assert!(state.death.by_manager.is_empty());
        assert!(state.death.by_handle.is_empty());
        assert!(state.death.by_owner.is_empty());
        assert!(state.death.by_holder.is_empty());
        assert!(state.death.manager_cookies.is_empty());
        assert!(state.death.delivered.is_empty());
        assert!(state.death.events.is_empty());
    }

    #[test]
    fn command_ack_clear_and_holder_close_prune_death_indexes() {
        let device = BinderDevice::new(0x3f).unwrap();
        let manager_owner = ProcessIdentity::new(100, 1).unwrap();
        let holder_owner = ProcessIdentity::new(200, 1).unwrap();
        let manager_connection = device.open_connection(manager_owner).unwrap();
        let holder = device.open_connection(holder_owner).unwrap();
        let member = device
            .bind_thread(holder, ThreadIdentity::new(7, 1, holder_owner).unwrap())
            .unwrap();
        device
            .register_context_manager(manager_connection, manager_owner, 1000)
            .unwrap();

        device
            .apply_command(
                member,
                BinderCommand::RequestDeath {
                    handle: 0,
                    cookie: 9,
                },
            )
            .unwrap();
        device.close_connection(manager_connection).unwrap();
        assert_eq!(
            device.take_death_event(holder).unwrap().unwrap().kind,
            DeathEventKind::DeadBinder
        );
        assert!(!device.state.lock().unwrap().death.delivered.is_empty());
        device
            .apply_command(member, BinderCommand::DeadBinderDone(9))
            .unwrap();
        assert!(device.state.lock().unwrap().death.delivered.is_empty());
        device
            .apply_command(
                member,
                BinderCommand::ClearDeath {
                    handle: 0,
                    cookie: 9,
                },
            )
            .unwrap();
        assert_eq!(
            device.take_death_event(holder).unwrap().unwrap().kind,
            DeathEventKind::ClearDeathDone
        );
        assert_death_indexes_empty(&device);

        let other_owner = ProcessIdentity::new(300, 1).unwrap();
        let other_holder = device.open_connection(other_owner).unwrap();
        let other_member = device
            .bind_thread(
                other_holder,
                ThreadIdentity::new(8, 1, other_owner).unwrap(),
            )
            .unwrap();
        let owner_connection = device.open_connection(manager_owner).unwrap();
        let node_one = device.export_node(owner_connection, 0x1000, 1, 0).unwrap();
        let node_two = device.export_node(owner_connection, 0x2000, 2, 0).unwrap();
        let first_handle = device.acquire_handle(holder, node_one, true).unwrap();
        let second_handle = device.acquire_handle(holder, node_two, true).unwrap();
        let other_handle = device.acquire_handle(other_holder, node_one, true).unwrap();
        for (member, handle) in [
            (member, first_handle),
            (member, second_handle),
            (other_member, other_handle),
        ] {
            device
                .apply_command(member, BinderCommand::RequestDeath { handle, cookie: 11 })
                .unwrap();
        }
        device.close_connection(owner_connection).unwrap();
        for _ in 0..2 {
            assert_eq!(
                device.take_death_event(holder).unwrap().unwrap().kind,
                DeathEventKind::DeadBinder
            );
        }
        assert_eq!(
            device.take_death_event(other_holder).unwrap().unwrap().kind,
            DeathEventKind::DeadBinder
        );
        {
            let state = device.state.lock().unwrap();
            assert_eq!(
                state.death.delivered.get(&(holder, 11)).map(VecDeque::len),
                Some(2)
            );
            assert_eq!(
                state
                    .death
                    .delivered
                    .get(&(other_holder, 11))
                    .map(VecDeque::len),
                Some(1)
            );
        }
        device.close_connection(holder).unwrap();
        {
            let state = device.state.lock().unwrap();
            assert!(!state.death.delivered.contains_key(&(holder, 11)));
            assert_eq!(
                state
                    .death
                    .delivered
                    .get(&(other_holder, 11))
                    .map(VecDeque::len),
                Some(1)
            );
        }
        device
            .apply_command(other_member, BinderCommand::DeadBinderDone(11))
            .unwrap();
        {
            let state = device.state.lock().unwrap();
            assert!(state.death.delivered.is_empty());
        }
        device
            .apply_command(
                other_member,
                BinderCommand::ClearDeath {
                    handle: other_handle,
                    cookie: 11,
                },
            )
            .unwrap();
        assert_eq!(
            device.take_death_event(other_holder).unwrap().unwrap().kind,
            DeathEventKind::ClearDeathDone
        );
        device.close_connection(other_holder).unwrap();
        assert_death_indexes_empty(&device);
    }
}
