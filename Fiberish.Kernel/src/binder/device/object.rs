//! Controlled non-context Binder node/handle graph under the device mutex.
//!
//! Mirrors `BinderNode`, `HandleReference`, `UpdateHandleReference`,
//! `ChangeBufferReference`, `RemoveUnusedHandle`, `RefreshNodeNotifications`,
//! `TryResolveObjectTransfers` object creation, `GetOrAddHandle`, target-buffer
//! pinning and the connection-close cleanup in
//! `Fiberish.Core/VFS/BinderDeviceInode.Objects.cs` and `BinderDeviceInode.cs`.
//!
//! All state lives inside `device::State` behind the single existing device
//! mutex. Node/handle accounting is delegated to the private
//! `device::reference` module; this module owns identities, indexes, pins,
//! ordered per-owner notifications and acknowledgement tokens. Context-manager
//! nodes (pointer/handle zero) and death-watch policy are handled by separate
//! modules and are rejected here. Context nodes are the only other reason
//! `RefreshNodeNotifications` suppresses delivery, so for this graph
//! suppression is exactly `owner_closed`.
//!
//! An ordinary handle with a live death watch is retained even when its
//! reference counts reach zero; the handle counts stay exact (no fabricated
//! strong/weak or pin values) and the owner node remains until both the last
//! handle is gone and its `DecRefs` notification has been taken, whichever
//! comes last.

use std::collections::{BTreeMap, HashMap, HashSet};

use super::death::DeathState;
use super::reference::{
    HandleReference, NodeNotification, NodeState, NotificationBatch, ReferenceError,
};
use super::{
    BinderDevice, BinderError, BinderResult, ConnectionHandle, DeviceId, State,
    FLAT_BINDER_FLAG_ACCEPTS_FDS,
};

/// `FLAT_BINDER_FLAG_SECURITY_CONTEXT` from `BinderDeviceInode.Objects.cs`.
pub const FLAT_BINDER_FLAG_SECURITY_CONTEXT: u32 = 0x1000;

/// `MaxReferences` from `BinderDeviceInode.Objects.cs`. Bounds both nodes
/// owned by one connection and live handles held by one connection.
pub const MAX_REFERENCES: usize = 8192;

/// Opaque node identity: device, owning connection and never-reused node
/// generation. A node removed and re-exported for the same pointer gets a new
/// generation, so stale ids never alias rebound nodes.
#[derive(Clone, Copy, Debug, Eq, Hash, PartialEq)]
pub struct NodeId {
    device: DeviceId,
    owner: ConnectionHandle,
    generation: u64,
}

impl NodeId {
    pub fn device(self) -> DeviceId {
        self.device
    }

    pub fn owner(self) -> ConnectionHandle {
        self.owner
    }

    pub fn generation(self) -> u64 {
        self.generation
    }
}

/// Public view of the four node notifications ordered as in the managed
/// `RefreshNodeNotifications`.
#[derive(Clone, Copy, Debug, Eq, Hash, PartialEq)]
pub enum NodeNotificationKind {
    IncRefs,
    Acquire,
    Release,
    DecRefs,
}

fn notification_kind(notification: NodeNotification) -> NodeNotificationKind {
    match notification {
        NodeNotification::IncRefs => NodeNotificationKind::IncRefs,
        NodeNotification::Acquire => NodeNotificationKind::Acquire,
        NodeNotification::Release => NodeNotificationKind::Release,
        NodeNotification::DecRefs => NodeNotificationKind::DecRefs,
    }
}

/// Opaque identity of one queued owner notification. The unique sequence keeps
/// delayed acknowledgements from matching later Acquire/IncRefs events, even
/// for the same node.
#[derive(Clone, Copy, Debug, Eq, Hash, PartialEq)]
pub struct NotificationId {
    node: NodeId,
    sequence: u64,
    kind: NodeNotificationKind,
}

impl NotificationId {
    pub fn node(self) -> NodeId {
        self.node
    }

    pub fn sequence(self) -> u64 {
        self.sequence
    }

    pub fn kind(self) -> NodeNotificationKind {
        self.kind
    }
}

/// Exact target-buffer pin token. Pins outlive the pinning handle or holder
/// connection and must be released by their own token.
#[derive(Clone, Copy, Debug, Eq, Hash, PartialEq)]
pub struct BufferPin {
    node: NodeId,
    generation: u64,
}

impl BufferPin {
    pub fn node(self) -> NodeId {
        self.node
    }

    pub fn generation(self) -> u64 {
        self.generation
    }
}

/// Ordered notification delivered to the owner connection.
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub struct OwnerNotification {
    pub id: NotificationId,
    pub node: NodeId,
    pub pointer: u64,
    pub cookie: u64,
    pub kind: NodeNotificationKind,
}

/// Read-only node metadata exercising the `NodeState` accounting getters.
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub struct NodeInfo {
    pub id: NodeId,
    pub owner: ConnectionHandle,
    pub pointer: u64,
    pub cookie: u64,
    pub accepts_fds: bool,
    pub owner_closed: bool,
    pub strong_count: i64,
    pub weak_count: i64,
    pub target_buffers: i32,
    pub strong_notified: bool,
    pub weak_notified: bool,
    pub strong_awaiting_ack: bool,
    pub weak_awaiting_ack: bool,
    pub has_strong: bool,
    pub has_weak: bool,
    pub handle_count: usize,
    pub active_pins: usize,
}

/// Read-only handle metadata exercising the `HandleReference` getters.
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub struct HandleInfo {
    pub holder: ConnectionHandle,
    pub handle: u32,
    pub node: NodeId,
    pub strong_count: i32,
    pub weak_count: i32,
    pub transfer_strong: i32,
    pub transfer_weak: i32,
    pub has_strong: bool,
    pub has_reference: bool,
}

fn map_reference_error(error: ReferenceError) -> BinderError {
    match error {
        ReferenceError::Invalid => BinderError::Invalid,
        ReferenceError::Overflow => BinderError::Overflow,
    }
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
struct PendingEvent {
    id: NotificationId,
    delivered: bool,
}

struct NodeRecord {
    pointer: u64,
    cookie: u64,
    accepts_fds: bool,
    owner_closed: bool,
    state: NodeState,
    holder_handles: usize,
    pins: HashSet<u64>,
    strong_event: Option<PendingEvent>,
    weak_event: Option<PendingEvent>,
    /// A `DecRefs` notification for the latest weak-notification cycle has
    /// been taken by the owner. A live node is reclaimable only after this and
    /// its final handle are both gone.
    dec_refs_delivered: bool,
    /// Sequence of the latest queued `DecRefs`, so delivery of an older
    /// cycle's event cannot mark the current cycle delivered. Cleared when a
    /// new `IncRefs` starts the next cycle or the matching event is taken.
    pending_dec_refs: Option<u64>,
}

#[derive(Clone, Copy)]
struct HandleSlot {
    node: NodeId,
    reference: HandleReference,
}

struct ConnectionObjects {
    owned_nodes: HashMap<u64, NodeId>,
    handles: BTreeMap<u32, HandleSlot>,
    handles_by_node: HashMap<NodeId, u32>,
    next_handle: u32,
    notifications: Vec<OwnerNotification>,
}

impl Default for ConnectionObjects {
    fn default() -> Self {
        Self {
            owned_nodes: HashMap::new(),
            handles: BTreeMap::new(),
            handles_by_node: HashMap::new(),
            next_handle: 1,
            notifications: Vec::new(),
        }
    }
}

/// Object-graph state stored inside `device::State`.
#[derive(Default)]
pub(super) struct Objects {
    connections: HashMap<u64, ConnectionObjects>,
    nodes: HashMap<NodeId, NodeRecord>,
    next_node_generation: u64,
    next_notification_sequence: u64,
    next_pin_generation: u64,
}

impl Objects {
    /// Checks that the exact number of events in `batch` fits the notification
    /// sequence. Zero-event transitions always fit, including at `u64::MAX`.
    fn ensure_notification_capacity(&self, batch: NotificationBatch) -> BinderResult<()> {
        let count = u64::try_from(batch.as_slice().len()).map_err(|_| BinderError::Overflow)?;
        self.next_notification_sequence
            .checked_add(count)
            .map(|_| ())
            .ok_or(BinderError::Overflow)
    }

    #[cfg(test)]
    pub(super) fn set_notification_sequence(&mut self, value: u64) {
        self.next_notification_sequence = value;
    }

    #[cfg(test)]
    pub(super) fn notification_sequence(&self) -> u64 {
        self.next_notification_sequence
    }

    #[cfg(test)]
    pub(super) fn set_pin_generation(&mut self, value: u64) {
        self.next_pin_generation = value;
    }

    #[cfg(test)]
    pub(super) fn pin_generation(&self) -> u64 {
        self.next_pin_generation
    }

    fn enqueue_batch(&mut self, node_id: NodeId, batch: NotificationBatch) {
        let owner_generation = node_id.owner.generation();
        for notification in batch.as_slice().iter().copied() {
            let kind = notification_kind(notification);
            let sequence = self.next_notification_sequence + 1;
            self.next_notification_sequence = sequence;
            let id = NotificationId {
                node: node_id,
                sequence,
                kind,
            };
            let node = self
                .nodes
                .get_mut(&node_id)
                .expect("notification node exists");
            let pointer = node.pointer;
            let cookie = node.cookie;
            match notification {
                NodeNotification::Acquire => {
                    node.strong_event = Some(PendingEvent {
                        id,
                        delivered: false,
                    });
                }
                NodeNotification::IncRefs => {
                    node.dec_refs_delivered = false;
                    node.pending_dec_refs = None;
                    node.weak_event = Some(PendingEvent {
                        id,
                        delivered: false,
                    });
                }
                NodeNotification::Release => {}
                NodeNotification::DecRefs => {
                    node.dec_refs_delivered = false;
                    node.pending_dec_refs = Some(sequence);
                }
            }
            let owner = self
                .connections
                .get_mut(&owner_generation)
                .expect("notification owner connection exists");
            owner.notifications.push(OwnerNotification {
                id,
                node: node_id,
                pointer,
                cookie,
                kind,
            });
        }
    }

    fn remove_node(&mut self, node_id: NodeId) {
        if let Some(node) = self.nodes.remove(&node_id) {
            if let Some(owner) = self.connections.get_mut(&node_id.owner.generation()) {
                if owner.owned_nodes.get(&node.pointer) == Some(&node_id) {
                    owner.owned_nodes.remove(&node.pointer);
                }
            }
        }
    }

    fn maybe_remove_node(&mut self, node_id: NodeId) {
        let remove = self.nodes.get(&node_id).is_some_and(|node| {
            node.holder_handles == 0
                && node.state.target_buffers() == 0
                && (node.owner_closed
                    || (node.dec_refs_delivered
                        && node.pending_dec_refs.is_none()
                        && !node.state.weak_notified()))
        });
        if remove {
            self.remove_node(node_id);
        }
    }

    fn remove_handle(&mut self, holder: ConnectionHandle, handle: u32) {
        let Some(connection) = self.connections.get_mut(&holder.generation()) else {
            return;
        };
        let Some(slot) = connection.handles.remove(&handle) else {
            return;
        };
        if connection.handles_by_node.get(&slot.node) == Some(&handle) {
            connection.handles_by_node.remove(&slot.node);
        }
        if let Some(node) = self.nodes.get_mut(&slot.node) {
            debug_assert!(node.holder_handles > 0);
            node.holder_handles = node.holder_handles.saturating_sub(1);
        }
        self.maybe_remove_node(slot.node);
    }

    fn export_node(
        &mut self,
        device: DeviceId,
        owner: ConnectionHandle,
        pointer: u64,
        cookie: u64,
        flags: u32,
    ) -> BinderResult<NodeId> {
        if pointer == 0 || flags & FLAT_BINDER_FLAG_SECURITY_CONTEXT != 0 {
            return Err(BinderError::Invalid);
        }
        let existing = self
            .connections
            .get(&owner.generation())
            .and_then(|connection| connection.owned_nodes.get(&pointer).copied());
        if let Some(node_id) = existing {
            let node = self.nodes.get(&node_id).ok_or(BinderError::Invalid)?;
            if node.cookie != cookie {
                return Err(BinderError::Invalid);
            }
            // The first export fixes accepts_fds.
            return Ok(node_id);
        }
        let owned_count = self
            .connections
            .get(&owner.generation())
            .map_or(0, |connection| connection.owned_nodes.len());
        if owned_count >= MAX_REFERENCES {
            return Err(BinderError::Overflow);
        }
        let generation = self
            .next_node_generation
            .checked_add(1)
            .ok_or(BinderError::Overflow)?;
        let node_id = NodeId {
            device,
            owner,
            generation,
        };
        self.next_node_generation = generation;
        self.connections
            .entry(owner.generation())
            .or_default()
            .owned_nodes
            .insert(pointer, node_id);
        self.nodes.insert(
            node_id,
            NodeRecord {
                pointer,
                cookie,
                accepts_fds: flags & FLAT_BINDER_FLAG_ACCEPTS_FDS != 0,
                owner_closed: false,
                state: NodeState::default(),
                holder_handles: 0,
                pins: HashSet::new(),
                strong_event: None,
                weak_event: None,
                dec_refs_delivered: false,
                pending_dec_refs: None,
            },
        );
        Ok(node_id)
    }

    fn acquire_handle(
        &mut self,
        holder: ConnectionHandle,
        node_id: NodeId,
        strong: bool,
        death: &DeathState,
    ) -> BinderResult<u32> {
        let owner_closed = self
            .nodes
            .get(&node_id)
            .ok_or(BinderError::Invalid)?
            .owner_closed;
        if owner_closed {
            return Err(BinderError::Invalid);
        }
        if let Some(handle) = self
            .connections
            .get(&holder.generation())
            .and_then(|connection| connection.handles_by_node.get(&node_id).copied())
        {
            self.apply_handle_reference(holder, handle, strong, 1, true, death)?;
            return Ok(handle);
        }
        let (handle_count, next_handle) = match self.connections.get(&holder.generation()) {
            Some(connection) => (connection.handles.len(), connection.next_handle),
            None => (0, 1),
        };
        if handle_count >= MAX_REFERENCES || next_handle == 0 {
            return Err(BinderError::Overflow);
        }
        let node = self.nodes.get(&node_id).ok_or(BinderError::Invalid)?;
        let mut reference = HandleReference::default();
        let mut state = node.state;
        let batch = reference
            .change_buffer_reference(&mut state, strong, 1, false)
            .map_err(map_reference_error)?;
        self.ensure_notification_capacity(batch)?;
        let handle = next_handle;
        {
            let Objects {
                connections, nodes, ..
            } = self;
            let node = nodes.get_mut(&node_id).ok_or(BinderError::Invalid)?;
            let connection = connections.entry(holder.generation()).or_default();
            node.state = state;
            node.holder_handles += 1;
            connection.next_handle = handle.wrapping_add(1);
            connection.handles.insert(
                handle,
                HandleSlot {
                    node: node_id,
                    reference,
                },
            );
            connection.handles_by_node.insert(node_id, handle);
        }
        self.enqueue_batch(node_id, batch);
        Ok(handle)
    }

    pub(super) fn apply_handle_reference(
        &mut self,
        holder: ConnectionHandle,
        handle: u32,
        strong: bool,
        delta: i32,
        transfer: bool,
        death: &DeathState,
    ) -> BinderResult<()> {
        if handle == 0 {
            return Err(BinderError::Invalid);
        }
        let (node_id, reference) = {
            let connection = self
                .connections
                .get(&holder.generation())
                .ok_or(BinderError::Invalid)?;
            let slot = connection
                .handles
                .get(&handle)
                .ok_or(BinderError::Invalid)?;
            (slot.node, slot.reference)
        };
        let node = self.nodes.get(&node_id).ok_or(BinderError::Invalid)?;
        let suppress = node.owner_closed;
        if delta > 0 && suppress {
            return Err(BinderError::Invalid);
        }
        let mut next_reference = reference;
        let mut next_state = node.state;
        let batch = if transfer {
            next_reference
                .change_buffer_reference(&mut next_state, strong, delta, suppress)
                .map_err(map_reference_error)?
        } else {
            next_reference
                .update_handle_reference(&mut next_state, strong, delta, suppress)
                .map_err(map_reference_error)?
        };
        self.ensure_notification_capacity(batch)?;
        let remove_handle = !next_reference.has_reference();
        let retain_unused = death.has_handle_watch(holder, node_id, handle);
        {
            let Objects {
                connections, nodes, ..
            } = self;
            let node = nodes.get_mut(&node_id).ok_or(BinderError::Invalid)?;
            let connection = connections
                .get_mut(&holder.generation())
                .ok_or(BinderError::Invalid)?;
            let slot = connection
                .handles
                .get_mut(&handle)
                .ok_or(BinderError::Invalid)?;
            node.state = next_state;
            slot.reference = next_reference;
        }
        if !suppress {
            self.enqueue_batch(node_id, batch);
        }
        if remove_handle && !retain_unused {
            self.remove_handle(holder, handle);
        }
        Ok(())
    }

    /// Strong-handle resolution returning the exact node identity and whether
    /// its owner already closed, or `None` when the handle is missing or has
    /// no strong/transfer-strong reference.
    pub(super) fn resolve_strong_node(
        &self,
        holder: ConnectionHandle,
        handle: u32,
    ) -> Option<(NodeId, bool)> {
        if handle == 0 {
            return None;
        }
        let connection = self.connections.get(&holder.generation())?;
        let slot = connection.handles.get(&handle)?;
        if !slot.reference.has_strong() {
            return None;
        }
        let node = self.nodes.get(&slot.node)?;
        Some((slot.node, node.owner_closed))
    }

    /// Minimal strong-handle target resolution for synchronous transactions:
    /// returns the node owner connection and whether its owner already closed,
    /// or `None` when the handle is missing or has no strong/transfer-strong
    /// reference.
    pub(super) fn resolve_strong_target(
        &self,
        holder: ConnectionHandle,
        handle: u32,
    ) -> Option<(ConnectionHandle, bool)> {
        let (node, owner_closed) = self.resolve_strong_node(holder, handle)?;
        Some((node.owner(), owner_closed))
    }

    pub(super) fn handle_death_target(
        &self,
        holder: ConnectionHandle,
        handle: u32,
    ) -> BinderResult<(NodeId, bool)> {
        let connection = self
            .connections
            .get(&holder.generation())
            .ok_or(BinderError::Invalid)?;
        let slot = connection
            .handles
            .get(&handle)
            .ok_or(BinderError::Invalid)?;
        let node = self.nodes.get(&slot.node).ok_or(BinderError::Invalid)?;
        Ok((slot.node, node.owner_closed))
    }

    /// Exact-clear cleanup for a retained ordinary handle: remove the handle
    /// only when it still names the watched node and has no remaining
    /// references. Node retirement continues through the normal lifetime.
    pub(super) fn remove_handle_if_unused(
        &mut self,
        holder: ConnectionHandle,
        node_id: NodeId,
        handle: u32,
    ) {
        let unused = self
            .connections
            .get(&holder.generation())
            .and_then(|connection| connection.handles.get(&handle))
            .is_some_and(|slot| slot.node == node_id && !slot.reference.has_reference());
        if unused {
            self.remove_handle(holder, handle);
        }
    }

    pub(super) fn pin_target_buffer(
        &mut self,
        holder: ConnectionHandle,
        handle: u32,
    ) -> BinderResult<BufferPin> {
        if handle == 0 {
            return Err(BinderError::Invalid);
        }
        let (node_id, reference) = {
            let connection = self
                .connections
                .get(&holder.generation())
                .ok_or(BinderError::Invalid)?;
            let slot = connection
                .handles
                .get(&handle)
                .ok_or(BinderError::Invalid)?;
            (slot.node, slot.reference)
        };
        if !reference.has_strong() {
            return Err(BinderError::Invalid);
        }
        let node = self.nodes.get(&node_id).ok_or(BinderError::Invalid)?;
        if node.owner_closed || node.pointer == 0 {
            return Err(BinderError::Invalid);
        }
        let mut state = node.state;
        state.pin_target_buffer().map_err(map_reference_error)?;
        let generation = self
            .next_pin_generation
            .checked_add(1)
            .ok_or(BinderError::Overflow)?;
        {
            let node = self.nodes.get_mut(&node_id).ok_or(BinderError::Invalid)?;
            node.state = state;
            node.pins.insert(generation);
        }
        self.next_pin_generation = generation;
        Ok(BufferPin {
            node: node_id,
            generation,
        })
    }

    pub(super) fn unpin_target_buffer(&mut self, pin: BufferPin) -> BinderResult<()> {
        let node_id = pin.node;
        let node = self.nodes.get(&node_id).ok_or(BinderError::Invalid)?;
        if !node.pins.contains(&pin.generation) {
            return Err(BinderError::Invalid);
        }
        let owner_closed = node.owner_closed;
        let mut state = node.state;
        let batch = state
            .unpin_target_buffer(owner_closed)
            .map_err(map_reference_error)?;
        self.ensure_notification_capacity(batch)?;
        {
            let node = self.nodes.get_mut(&node_id).ok_or(BinderError::Invalid)?;
            node.state = state;
            node.pins.remove(&pin.generation);
        }
        if !owner_closed {
            self.enqueue_batch(node_id, batch);
        }
        self.maybe_remove_node(node_id);
        Ok(())
    }

    fn take_owner_notifications(&mut self, owner: ConnectionHandle) -> Vec<OwnerNotification> {
        let Some(connection) = self.connections.get_mut(&owner.generation()) else {
            return Vec::new();
        };
        let delivered = std::mem::take(&mut connection.notifications);
        for entry in &delivered {
            if let Some(node) = self.nodes.get_mut(&entry.node) {
                match entry.kind {
                    NodeNotificationKind::Acquire => {
                        if let Some(slot) = node.strong_event.as_mut() {
                            if slot.id == entry.id {
                                slot.delivered = true;
                            }
                        }
                    }
                    NodeNotificationKind::IncRefs => {
                        if let Some(slot) = node.weak_event.as_mut() {
                            if slot.id == entry.id {
                                slot.delivered = true;
                            }
                        }
                    }
                    NodeNotificationKind::Release | NodeNotificationKind::DecRefs => {}
                }
            }
            if entry.kind == NodeNotificationKind::DecRefs {
                if let Some(node) = self.nodes.get_mut(&entry.node) {
                    if node.pending_dec_refs == Some(entry.id.sequence()) {
                        node.pending_dec_refs = None;
                        node.dec_refs_delivered = true;
                    }
                }
                self.maybe_remove_node(entry.node);
            }
        }
        delivered
    }

    /// Resolves a node acknowledgement command through the owner's indexed
    /// pointer, exact cookie and current strong/weak event slot for `kind`.
    /// Delivery and node ACK checks stay in `acknowledge_notification`.
    pub(super) fn acknowledge_node_command(
        &mut self,
        owner: ConnectionHandle,
        pointer: u64,
        cookie: u64,
        kind: NodeNotificationKind,
    ) -> BinderResult<()> {
        let connection = self
            .connections
            .get(&owner.generation())
            .ok_or(BinderError::Invalid)?;
        let node_id = connection
            .owned_nodes
            .get(&pointer)
            .copied()
            .ok_or(BinderError::Invalid)?;
        let node = self.nodes.get(&node_id).ok_or(BinderError::Invalid)?;
        if node.cookie != cookie {
            return Err(BinderError::Invalid);
        }
        let event = match kind {
            NodeNotificationKind::Acquire => node.strong_event,
            NodeNotificationKind::IncRefs => node.weak_event,
            NodeNotificationKind::Release | NodeNotificationKind::DecRefs => {
                return Err(BinderError::Invalid);
            }
        };
        let event = event.ok_or(BinderError::Invalid)?;
        if event.id.kind != kind {
            return Err(BinderError::Invalid);
        }
        self.acknowledge_notification(owner, event.id)
    }

    fn acknowledge_notification(
        &mut self,
        owner: ConnectionHandle,
        notification: NotificationId,
    ) -> BinderResult<()> {
        if notification.node.owner != owner {
            return Err(BinderError::Invalid);
        }
        let strong = match notification.kind {
            NodeNotificationKind::Acquire => true,
            NodeNotificationKind::IncRefs => false,
            NodeNotificationKind::Release | NodeNotificationKind::DecRefs => {
                return Err(BinderError::Invalid);
            }
        };
        let node = self
            .nodes
            .get(&notification.node)
            .ok_or(BinderError::Invalid)?;
        if node.owner_closed {
            return Err(BinderError::Invalid);
        }
        let slot = if strong {
            node.strong_event
        } else {
            node.weak_event
        };
        let Some(slot) = slot else {
            return Err(BinderError::Invalid);
        };
        if slot.id != notification || !slot.delivered {
            return Err(BinderError::Invalid);
        }
        let mut state = node.state;
        let batch = state
            .acknowledge(strong, false)
            .map_err(map_reference_error)?;
        self.ensure_notification_capacity(batch)?;
        {
            let node = self
                .nodes
                .get_mut(&notification.node)
                .ok_or(BinderError::Invalid)?;
            node.state = state;
            if strong {
                node.strong_event = None;
            } else {
                node.weak_event = None;
            }
        }
        self.enqueue_batch(notification.node, batch);
        Ok(())
    }

    fn node_info(&self, node_id: NodeId) -> BinderResult<NodeInfo> {
        let node = self.nodes.get(&node_id).ok_or(BinderError::Invalid)?;
        let state = &node.state;
        Ok(NodeInfo {
            id: node_id,
            owner: node_id.owner,
            pointer: node.pointer,
            cookie: node.cookie,
            accepts_fds: node.accepts_fds,
            owner_closed: node.owner_closed,
            strong_count: state.strong_count(),
            weak_count: state.weak_count(),
            target_buffers: state.target_buffers(),
            strong_notified: state.strong_notified(),
            weak_notified: state.weak_notified(),
            strong_awaiting_ack: state.strong_awaiting_ack(),
            weak_awaiting_ack: state.weak_awaiting_ack(),
            has_strong: state.has_strong(),
            has_weak: state.has_weak(),
            handle_count: node.holder_handles,
            active_pins: node.pins.len(),
        })
    }

    fn handle_info(&self, holder: ConnectionHandle, handle: u32) -> BinderResult<HandleInfo> {
        if handle == 0 {
            return Err(BinderError::Invalid);
        }
        let connection = self
            .connections
            .get(&holder.generation())
            .ok_or(BinderError::Invalid)?;
        let slot = connection
            .handles
            .get(&handle)
            .ok_or(BinderError::Invalid)?;
        let reference = slot.reference;
        Ok(HandleInfo {
            holder,
            handle,
            node: slot.node,
            strong_count: reference.strong_count(),
            weak_count: reference.weak_count(),
            transfer_strong: reference.transfer_strong(),
            transfer_weak: reference.transfer_weak(),
            has_strong: reference.has_strong(),
            has_reference: reference.has_reference(),
        })
    }

    pub(super) fn close_connection(&mut self, connection: ConnectionHandle) -> BinderResult<()> {
        let Some(connection_objects) = self.connections.get(&connection.generation()) else {
            return Ok(());
        };
        let mut total_events = 0u64;
        for slot in connection_objects.handles.values() {
            let node = self.nodes.get(&slot.node).ok_or(BinderError::Invalid)?;
            let suppress = node.owner_closed || slot.node.owner == connection;
            let mut reference = slot.reference;
            let mut state = node.state;
            let batch = reference
                .close_holder(&mut state, suppress)
                .map_err(map_reference_error)?;
            let events =
                u64::try_from(batch.as_slice().len()).map_err(|_| BinderError::Overflow)?;
            total_events = total_events
                .checked_add(events)
                .ok_or(BinderError::Overflow)?;
        }
        self.next_notification_sequence
            .checked_add(total_events)
            .ok_or(BinderError::Overflow)?;

        let Some(detached) = self.connections.remove(&connection.generation()) else {
            return Ok(());
        };
        let ConnectionObjects {
            owned_nodes,
            handles,
            notifications,
            ..
        } = detached;
        drop(notifications);
        for &node_id in owned_nodes.values() {
            if let Some(node) = self.nodes.get_mut(&node_id) {
                node.owner_closed = true;
                node.strong_event = None;
                node.weak_event = None;
            }
        }
        for (_, slot) in handles {
            let node_id = slot.node;
            let mut reference = slot.reference;
            let (suppress, batch) = {
                let node = self
                    .nodes
                    .get_mut(&node_id)
                    .expect("close node preflighted");
                let suppress = node.owner_closed;
                let mut state = node.state;
                let batch = reference
                    .close_holder(&mut state, suppress)
                    .expect("close accounting preflighted");
                node.state = state;
                debug_assert!(node.holder_handles > 0);
                node.holder_handles = node.holder_handles.saturating_sub(1);
                (suppress, batch)
            };
            if !suppress {
                self.enqueue_batch(node_id, batch);
            }
            self.maybe_remove_node(node_id);
        }
        for &node_id in owned_nodes.values() {
            self.maybe_remove_node(node_id);
        }
        Ok(())
    }
}

impl BinderDevice {
    fn check_connection_device(&self, connection: ConnectionHandle) -> BinderResult<()> {
        if connection.device() != self.id {
            Err(BinderError::PermissionDenied)
        } else {
            Ok(())
        }
    }

    fn check_node_device(&self, node: NodeId) -> BinderResult<()> {
        if node.device != self.id || node.owner.device() != self.id {
            Err(BinderError::PermissionDenied)
        } else {
            Ok(())
        }
    }

    /// Exports a nonzero owner pointer as a non-context node. The first export
    /// fixes `accepts_fds`; repeated exports must keep the exact cookie.
    /// Security-context objects and zero pointers are rejected.
    pub fn export_node(
        &self,
        owner: ConnectionHandle,
        pointer: u64,
        cookie: u64,
        flags: u32,
    ) -> BinderResult<NodeId> {
        self.check_connection_device(owner)?;
        let mut state = self.state.lock().unwrap();
        if !state.connections.contains_key(&owner.generation()) {
            return Err(BinderError::PermissionDenied);
        }
        state
            .objects
            .export_node(self.id, owner, pointer, cookie, flags)
    }

    /// Allocates or reuses the holder's nonzero handle for the exact node
    /// identity and immediately adds one temporary strong/weak transfer
    /// reference, so a new handle is never empty.
    pub fn acquire_handle(
        &self,
        holder: ConnectionHandle,
        node: NodeId,
        strong: bool,
    ) -> BinderResult<u32> {
        self.check_connection_device(holder)?;
        self.check_node_device(node)?;
        let mut state = self.state.lock().unwrap();
        if !state.connections.contains_key(&holder.generation()) {
            return Err(BinderError::PermissionDenied);
        }
        let State { objects, death, .. } = &mut *state;
        objects.acquire_handle(holder, node, strong, death)
    }

    fn change_handle_reference(
        &self,
        holder: ConnectionHandle,
        handle: u32,
        strong: bool,
        delta: i32,
        transfer: bool,
    ) -> BinderResult<()> {
        self.check_connection_device(holder)?;
        let mut state = self.state.lock().unwrap();
        if !state.connections.contains_key(&holder.generation()) {
            return Err(BinderError::PermissionDenied);
        }
        let State { objects, death, .. } = &mut *state;
        objects.apply_handle_reference(holder, handle, strong, delta, transfer, death)
    }

    /// Applies one permanent `BcAcquire`/`BcIncRefs` (+1) or
    /// `BcRelease`/`BcDecRefs` (-1) handle-reference change.
    pub fn update_handle_reference(
        &self,
        holder: ConnectionHandle,
        handle: u32,
        strong: bool,
        delta: i32,
    ) -> BinderResult<()> {
        self.change_handle_reference(holder, handle, strong, delta, false)
    }

    /// Applies one temporary buffer-owned transfer reference change. Dropping
    /// the last reference retires an unused handle unless a death watch retains it.
    pub fn change_buffer_reference(
        &self,
        holder: ConnectionHandle,
        handle: u32,
        strong: bool,
        delta: i32,
    ) -> BinderResult<()> {
        self.change_handle_reference(holder, handle, strong, delta, true)
    }

    /// Pins a target buffer through a live strong handle owned by `holder`.
    /// Pinning emits no notification and persists after the handle or holder
    /// connection is released until `unpin_target_buffer` with the exact token.
    pub fn pin_target_buffer(
        &self,
        holder: ConnectionHandle,
        handle: u32,
    ) -> BinderResult<BufferPin> {
        self.check_connection_device(holder)?;
        let mut state = self.state.lock().unwrap();
        if !state.connections.contains_key(&holder.generation()) {
            return Err(BinderError::PermissionDenied);
        }
        state.objects.pin_target_buffer(holder, handle)
    }

    /// Releases exactly the pin identified by `pin`. Unpin continues to work
    /// after the node owner closes, suppressing owner notifications.
    pub fn unpin_target_buffer(&self, pin: BufferPin) -> BinderResult<()> {
        self.check_node_device(pin.node)?;
        let mut state = self.state.lock().unwrap();
        state.objects.unpin_target_buffer(pin)
    }

    /// Drains queued notifications for the owner connection in publication
    /// order and marks Acquire/IncRefs events delivered. Delivering the current
    /// cycle's `DecRefs` event retires that exact node when it has no handles
    /// or pins left and is no longer weak-notified.
    pub fn take_owner_notifications(
        &self,
        owner: ConnectionHandle,
    ) -> BinderResult<Vec<OwnerNotification>> {
        self.check_connection_device(owner)?;
        let mut state = self.state.lock().unwrap();
        if !state.connections.contains_key(&owner.generation()) {
            return Err(BinderError::PermissionDenied);
        }
        Ok(state.objects.take_owner_notifications(owner))
    }

    /// Acknowledges one delivered Acquire or IncRefs notification. Undelivered,
    /// stale, already acknowledged, wrong-owner and Release/DecRefs tokens fail
    /// without touching node state.
    pub fn acknowledge_owner_notification(
        &self,
        owner: ConnectionHandle,
        notification: NotificationId,
    ) -> BinderResult<()> {
        self.check_connection_device(owner)?;
        self.check_node_device(notification.node)?;
        let mut state = self.state.lock().unwrap();
        if !state.connections.contains_key(&owner.generation()) {
            return Err(BinderError::PermissionDenied);
        }
        state.objects.acknowledge_notification(owner, notification)
    }

    /// Read-only node metadata while the exact node identity is retained.
    pub fn node_info(&self, node: NodeId) -> BinderResult<NodeInfo> {
        self.check_node_device(node)?;
        let state = self.state.lock().unwrap();
        state.objects.node_info(node)
    }

    /// Read-only handle metadata for a live holder connection and handle.
    pub fn handle_info(&self, holder: ConnectionHandle, handle: u32) -> BinderResult<HandleInfo> {
        self.check_connection_device(holder)?;
        let state = self.state.lock().unwrap();
        if !state.connections.contains_key(&holder.generation()) {
            return Err(BinderError::PermissionDenied);
        }
        state.objects.handle_info(holder, handle)
    }
}

#[cfg(test)]
mod tests;
