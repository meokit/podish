//! Context-handle death notifications for the Rust Binder device model.
//!
//! Mirrors the cookie/lifecycle state of `BinderDeviceInode.Objects.cs`
//! `SetDeathNotification`, `NotifyDeath`, `ClearDeathNotification`,
//! `AcknowledgeDeath` and the context-manager part of `Release`, restricted to
//! the device model's context handle 0. No managed calls, scheduler callbacks,
//! guest ABI or production ioctl wiring are provided here.
//!
//! All mutable state lives under the existing per-device `Mutex<State>`. Watch
//! identity is a checked generation tuple (device, holder connection, manager
//! generation, watch generation), so cookie reuse and manager restart cannot
//! alias old and new watches. Per-holder queues hold at most one `DeadBinder`
//! per live watch, and cleanup indexes by manager and holder avoid scanning
//! unrelated connections or devices.
//!
//! The public API is deliberately typed by `DeathWatchId`. Guest commands
//! (`BcRequestDeath`, `BcClearDeath`, `BcDeadBinderDone`) carry handle 0 and a
//! cookie only; resolving a cookie to the matching watch (C#'s per-connection
//! first-match scan) is left to the later syscall adapter, not performed
//! implicitly here. The phase/record/index helpers are reusable when ordinary
//! handle watches are added to the object graph.

use super::{
    BinderDevice, BinderError, BinderResult, ConnectionHandle, DeviceId, ManagerId, State,
};
use std::collections::{HashMap, HashSet, VecDeque};

/// Opaque, device-local watch identity. Includes the owning device, holder
/// connection, watched context-manager generation and a unique watch
/// generation; the guest-visible cookie is checked separately.
#[derive(Clone, Copy, Debug, Eq, Hash, PartialEq)]
pub struct DeathWatchId {
    device: DeviceId,
    holder: ConnectionHandle,
    manager: ManagerId,
    generation: u64,
}

impl DeathWatchId {
    pub fn device(self) -> DeviceId {
        self.device
    }

    pub fn holder(self) -> ConnectionHandle {
        self.holder
    }

    pub fn manager(self) -> ManagerId {
        self.manager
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
    /// Live watch waiting for manager close or cancellation.
    Watching,
    /// Manager closed; one `DeadBinder` is queued for delivery.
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
    /// Per holder connection: its active watch generations, for close cleanup.
    by_holder: HashMap<ConnectionHandle, HashSet<u64>>,
    /// FIFO notifications for each live holder connection.
    events: HashMap<ConnectionHandle, VecDeque<DeathEvent>>,
}

impl DeathState {
    fn enqueue(&mut self, holder: ConnectionHandle, event: DeathEvent) {
        self.events.entry(holder).or_default().push_back(event);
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
        if let Some(holders) = self.by_manager.get_mut(&record.id.manager) {
            holders.remove(&record.id.holder);
            if holders.is_empty() {
                self.by_manager.remove(&record.id.manager);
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
            let event = {
                let Some(record) = death.watches.get_mut(&generation) else {
                    continue;
                };
                if record.phase != DeathPhase::Watching {
                    continue;
                }
                record.phase = DeathPhase::Queued;
                DeathEvent {
                    watch: record.id,
                    kind: DeathEventKind::DeadBinder,
                    cookie: record.cookie,
                }
            };
            death.enqueue(holder, event);
        }
    }

    /// Holder connection close: drop all its watches and pending notices so
    /// no later manager close can resurrect them.
    pub(super) fn on_connection_closed(&mut self, connection: ConnectionHandle) {
        self.death.discard_holder(connection);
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
        let generation = state
            .death
            .next_watch_generation
            .checked_add(1)
            .ok_or(BinderError::Overflow)?;
        state.death.next_watch_generation = generation;
        let id = DeathWatchId {
            device: self.id,
            holder,
            manager,
            generation,
        };
        state.death.watches.insert(
            generation,
            DeathWatchRecord {
                id,
                cookie,
                phase: DeathPhase::Watching,
                clear_pending: false,
            },
        );
        state
            .death
            .by_manager
            .entry(manager)
            .or_default()
            .insert(holder, generation);
        state
            .death
            .by_holder
            .entry(holder)
            .or_default()
            .insert(generation);
        Ok(id)
    }

    /// Requests clear of an exact watch. While death is queued or delivered,
    /// clear is deferred until the matching acknowledgement; otherwise one
    /// `ClearDeathDone` is queued and the watch is removed. Stale/foreign
    /// watches, cookie mismatches and duplicate clear requests are rejected
    /// before mutation.
    pub fn clear_death_notification(&self, watch: DeathWatchId, cookie: u64) -> BinderResult<()> {
        validate_watch_device(self.id, watch)?;
        let mut state = self.state.lock().unwrap();
        let death = &mut state.death;
        {
            let record = death.watch_mut(watch, cookie)?;
            if record.clear_pending {
                return Err(BinderError::Invalid);
            }
            if matches!(record.phase, DeathPhase::Queued | DeathPhase::Delivered) {
                record.clear_pending = true;
                return Ok(());
            }
        }
        death.complete_clear(watch, cookie);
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
        let death = &mut state.death;
        let clear_pending = {
            let record = death.watch_mut(watch, cookie)?;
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
            death.complete_clear(watch, cookie);
        }
        Ok(())
    }
}

fn validate_watch_device(device: DeviceId, watch: DeathWatchId) -> BinderResult<()> {
    if watch.device != device || watch.holder.device() != device || watch.manager.device() != device
    {
        return Err(BinderError::PermissionDenied);
    }
    Ok(())
}

#[cfg(test)]
mod tests;
