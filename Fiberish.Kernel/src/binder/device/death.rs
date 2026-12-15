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
//! holder avoid scanning unrelated connections or devices.
//!
//! Ordinary handle watches retain the exact holder handle while the watch
//! exists (even with zero strong/weak/transfer references) without fabricating
//! reference or pin counts. Completing an exact clear removes the handle only
//! if no references remain; the owner node stays until both the last handle
//! and the owner's `DecRefs` delivery are complete, whichever comes last.
//!
//! The public API is deliberately typed by `DeathWatchId` and `DeathTarget`.
//! Guest `BcRequestDeath`/`BcClearDeath` carry a handle and cookie, while the
//! `BcDeadBinderDone` acknowledgement is cookie-only; resolving a cookie to the
//! matching watch (C#'s per-connection first-match scan) is left to the later
//! syscall adapter, not performed implicitly here.

use super::object::NodeId;
use super::{
    BinderDevice, BinderError, BinderResult, ConnectionHandle, DeviceId, ManagerId, State,
};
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
    /// FIFO notifications for each live holder connection.
    events: HashMap<ConnectionHandle, VecDeque<DeathEvent>>,
}

impl DeathState {
    fn enqueue(&mut self, holder: ConnectionHandle, event: DeathEvent) {
        self.events.entry(holder).or_default().push_back(event);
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
                self.remove_watch(generation);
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
        if !state.manager.is_some_and(|current| current.id == manager) {
            return Err(BinderError::Invalid);
        }
        if state
            .death
            .by_manager
            .get(&manager)
            .is_some_and(|holders| holders.contains_key(&holder))
        {
            return Err(BinderError::Busy);
        }
        state.death.insert_watch(
            self.id,
            holder,
            DeathTarget::Manager(manager),
            cookie,
            DeathPhase::Watching,
        )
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
        if handle == 0 {
            return Err(BinderError::Invalid);
        }
        let (node, owner_closed) = state.objects.handle_death_target(holder, handle)?;
        if state.death.has_handle_watch(holder, node, handle) {
            return Err(BinderError::Busy);
        }
        let phase = if owner_closed {
            DeathPhase::Queued
        } else {
            DeathPhase::Watching
        };
        let watch = state.death.insert_watch(
            self.id,
            holder,
            DeathTarget::Handle { node, handle },
            cookie,
            phase,
        )?;
        if owner_closed {
            state.death.enqueue(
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

    /// Requests clear of an exact watch. While death is queued or delivered,
    /// clear is deferred until the matching acknowledgement; otherwise one
    /// `ClearDeathDone` is queued and the watch is removed. Stale/foreign
    /// watches, cookie mismatches and duplicate clear requests are rejected
    /// before mutation.
    pub fn clear_death_notification(&self, watch: DeathWatchId, cookie: u64) -> BinderResult<()> {
        validate_watch_device(self.id, watch)?;
        let mut state = self.state.lock().unwrap();
        let complete_now = {
            let record = state.death.watch_mut(watch, cookie)?;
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
            state.complete_death_clear(watch, cookie);
        }
        Ok(())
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
        if !connections.contains_key(&holder.generation()) {
            return Err(BinderError::PermissionDenied);
        }
        let Some(queue) = death.events.get_mut(&holder) else {
            return Ok(None);
        };
        let Some(event) = queue.front().copied() else {
            return Ok(None);
        };
        if event.kind == DeathEventKind::DeadBinder {
            let record = death
                .watches
                .get_mut(&event.watch.generation)
                .ok_or(BinderError::Invalid)?;
            if record.id != event.watch
                || record.cookie != event.cookie
                || record.phase != DeathPhase::Queued
            {
                return Err(BinderError::Invalid);
            }
            record.phase = DeathPhase::Delivered;
        }
        queue.pop_front();
        let empty = queue.is_empty();
        if empty {
            death.events.remove(&holder);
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
        let clear_pending = {
            let record = state.death.watch_mut(watch, cookie)?;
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
        if clear_pending {
            state.complete_death_clear(watch, cookie);
        }
        Ok(())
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
