//! Controlled Binder one-way ordering and recipient arena lifetime (B36b20-22).
//!
//! Mirrors the one-way parts of `BinderDeviceInode.SendTransaction`,
//! `Connection.TryAllocate`, `Connection.Deliver`, `Connection.MarkDelivered`,
//! `Connection.Free`, `Connection.ReleaseBuffers` and `BinderDeviceInode.Release`
//! without guest memory, fd/object transfers, priority donation, flags, or FFI.
//!
//! All state lives behind the existing per-device mutex. Each live connection
//! may bind one logical arena (1..=4 MiB). Each accepted one-way payload is
//! snapshotted as an immutable `Arc<[u8]>` outside the lock, reserved by sorted
//! first-fit offset and charged to the allocation count and recipient
//! connection. The first allocation for an exact target enters the shared
//! process incoming FIFO; later allocations for the same target wait in a
//! bounded per-target deferred FIFO. Ordinary node targets are pinned by
//! exactly one existing `BufferPin` per live allocation, including deferred
//! ones; context-manager targets stay pinned by registration. Freeing a
//! delivered allocation unpins it, drops its payload outside the lock and
//! promotes at most one deferred allocation onto the incoming tail. Closing a
//! connection drops all of its allocations and releases pins with
//! notifications suppressed and without promotion.

use std::collections::hash_map::Entry;
use std::collections::{BTreeMap, VecDeque};
use std::sync::Arc;

use super::call::{CallEvent, QueuedEvent, MAX_CALL_MESSAGES};
use super::call_wait::WakeBatch;
use super::object::{BufferPin, NodeId, MAX_REFERENCES};
use super::{
    BinderDevice, BinderError, BinderResult, ConnectionHandle, ConnectionRecord, ManagerId, State,
    ThreadHandle,
};

const MAX_ARENA_SIZE: u32 = 4 * 1024 * 1024;

/// Exact one-way destination: a context-manager generation or an ordinary
/// non-context node identity. Both use device-local never-reused generations.
#[derive(Clone, Copy, Debug, Eq, Hash, PartialEq)]
pub enum OneWayTarget {
    Manager(ManagerId),
    Node(NodeId),
}

/// Opaque identity of one recipient-arena allocation. Includes the recipient
/// connection, its arena offset and a checked nonzero never-reused generation.
#[derive(Clone, Copy, Debug, Eq, Hash, PartialEq)]
pub struct BufferId {
    connection: ConnectionHandle,
    offset: u32,
    generation: u64,
}

impl BufferId {
    pub fn connection(self) -> ConnectionHandle {
        self.connection
    }

    pub fn offset(self) -> u32 {
        self.offset
    }

    pub fn generation(self) -> u64 {
        self.generation
    }
}

pub(super) struct ArenaState {
    length: u32,
    allocations: BTreeMap<u32, Allocation>,
}

struct Allocation {
    generation: u64,
    raw_size: u32,
    size: u32,
    bytes: Arc<[u8]>,
    code: u32,
    target: OneWayTarget,
    pin: Option<BufferPin>,
    delivered: bool,
}

/// Key presence means this exact target has an in-flight allocation.
pub(super) struct OneWayOrder {
    in_flight: BufferId,
    deferred: VecDeque<BufferId>,
}

enum OneWayResolution {
    Ready(OneWayTarget, ConnectionHandle),
    Failed,
    Dead,
}

fn checked_lengths(len: usize) -> Option<(u32, u32)> {
    let raw = u32::try_from(len).ok()?;
    if raw > MAX_ARENA_SIZE {
        return None;
    }
    let aligned = raw.checked_add(7)? & !7;
    Some((raw, aligned.max(8)))
}

fn find_first_fit(arena: &ArenaState, allocation_size: u32) -> Option<u32> {
    let fit = u64::from(allocation_size);
    let mut offset = 0u64;
    for (&start, allocation) in &arena.allocations {
        let start = u64::from(start);
        if start >= offset + fit {
            break;
        }
        offset = offset.max(start + u64::from(allocation.size));
    }
    let end = offset + fit;
    (end <= u64::from(arena.length)).then_some(offset as u32)
}

fn preflight_one_way(
    connection: &ConnectionRecord,
    target: OneWayTarget,
    allocation_size: u32,
) -> Option<u32> {
    // New admissions stop at the shared incoming capacity even when this call
    // would be deferred. Promotions already owed bypass this check.
    if connection.incoming.len() >= MAX_CALL_MESSAGES {
        return None;
    }
    if connection
        .one_way_targets
        .get(&target)
        .is_some_and(|order| order.deferred.len() >= MAX_CALL_MESSAGES)
    {
        return None;
    }
    let arena = connection.arena.as_ref()?;
    if arena.allocations.len() >= MAX_REFERENCES {
        return None;
    }
    find_first_fit(arena, allocation_size)
}

fn enqueue_one_way(
    connection: &mut ConnectionRecord,
    target: OneWayTarget,
    buffer: BufferId,
    code: u32,
    size: u32,
    wakes: &mut WakeBatch,
) {
    connection
        .incoming
        .push_back(QueuedEvent::local(CallEvent::OneWay {
            target,
            buffer,
            code,
            size,
        }));
    connection.wake_process_waiters(wakes);
}

impl State {
    pub(super) fn send_one_way(
        &mut self,
        thread: ThreadHandle,
        handle: u32,
        code: u32,
        staged: Option<Arc<[u8]>>,
        wakes: &mut WakeBatch,
    ) -> BinderResult<()> {
        if self.thread_event_len(thread)? >= MAX_CALL_MESSAGES {
            return Err(BinderError::Again);
        }
        let resolution = if handle == 0 {
            match self.manager {
                None => OneWayResolution::Dead,
                Some(manager) => {
                    if manager.connection == thread.connection {
                        OneWayResolution::Failed
                    } else if !self
                        .connections
                        .contains_key(&manager.connection.generation())
                    {
                        OneWayResolution::Dead
                    } else {
                        OneWayResolution::Ready(
                            OneWayTarget::Manager(manager.id),
                            manager.connection,
                        )
                    }
                }
            }
        } else {
            match self.objects.resolve_strong_node(thread.connection, handle) {
                None => OneWayResolution::Failed,
                Some((node, owner_closed)) => {
                    let owner = node.owner();
                    if owner == thread.connection {
                        OneWayResolution::Failed
                    } else if owner_closed || !self.connections.contains_key(&owner.generation()) {
                        OneWayResolution::Dead
                    } else {
                        OneWayResolution::Ready(OneWayTarget::Node(node), owner)
                    }
                }
            }
        };
        let (target, recipient) = match resolution {
            OneWayResolution::Failed => {
                self.push_local_event(thread, CallEvent::FailedReply, wakes);
                return Ok(());
            }
            OneWayResolution::Dead => {
                self.push_local_event(thread, CallEvent::DeadReply, wakes);
                return Ok(());
            }
            OneWayResolution::Ready(target, recipient) => (target, recipient),
        };
        let Some(payload) = staged else {
            self.push_local_event(thread, CallEvent::FailedReply, wakes);
            return Ok(());
        };
        let Some((raw_size, allocation_size)) = checked_lengths(payload.len()) else {
            self.push_local_event(thread, CallEvent::FailedReply, wakes);
            return Ok(());
        };
        let placement = {
            let connection = self
                .connections
                .get(&recipient.generation())
                .expect("resolved recipient connection is live");
            preflight_one_way(connection, target, allocation_size)
        };
        let Some(offset) = placement else {
            self.push_local_event(thread, CallEvent::FailedReply, wakes);
            return Ok(());
        };
        let buffer_generation = self
            .next_buffer_generation
            .checked_add(1)
            .ok_or(BinderError::Overflow)?;
        let pin = match target {
            OneWayTarget::Node(_) => {
                // Reuses the exact strong/transfer-strong handle validation and
                // pin accounting; failure leaves every counter untouched.
                Some(self.objects.pin_target_buffer(thread.connection, handle)?)
            }
            OneWayTarget::Manager(_) => None,
        };
        let buffer = BufferId {
            connection: recipient,
            offset,
            generation: buffer_generation,
        };
        self.next_buffer_generation = buffer_generation;
        {
            let connection = self
                .connections
                .get_mut(&recipient.generation())
                .expect("resolved recipient connection is live");
            let arena = connection
                .arena
                .as_mut()
                .expect("preflighted recipient arena is bound");
            arena.allocations.insert(
                offset,
                Allocation {
                    generation: buffer_generation,
                    raw_size,
                    size: allocation_size,
                    bytes: payload,
                    code,
                    target,
                    pin,
                    delivered: false,
                },
            );
            let first = match connection.one_way_targets.entry(target) {
                Entry::Occupied(mut entry) => {
                    entry.get_mut().deferred.push_back(buffer);
                    false
                }
                Entry::Vacant(entry) => {
                    entry.insert(OneWayOrder {
                        in_flight: buffer,
                        deferred: VecDeque::new(),
                    });
                    true
                }
            };
            if first {
                enqueue_one_way(connection, target, buffer, code, raw_size, wakes);
            }
        }
        self.push_local_event(thread, CallEvent::TransactionComplete, wakes);
        Ok(())
    }

    fn one_way_buffer(&self, thread: ThreadHandle, buffer: BufferId) -> BinderResult<&Allocation> {
        let connection = self
            .connections
            .get(&thread.connection.generation)
            .ok_or(BinderError::PermissionDenied)?;
        let _ = connection.exact_member(thread)?;
        if buffer.connection != thread.connection {
            return Err(BinderError::Invalid);
        }
        let arena = connection.arena.as_ref().ok_or(BinderError::Invalid)?;
        let allocation = arena
            .allocations
            .get(&buffer.offset)
            .ok_or(BinderError::Invalid)?;
        if allocation.generation != buffer.generation || !allocation.delivered {
            return Err(BinderError::Invalid);
        }
        Ok(allocation)
    }

    pub(super) fn mark_one_way_delivered(&mut self, buffer: BufferId) {
        let connection = self
            .connections
            .get_mut(&buffer.connection.generation)
            .expect("queued one-way recipient connection is live");
        let arena = connection
            .arena
            .as_mut()
            .expect("queued one-way recipient arena is bound");
        let allocation = arena
            .allocations
            .get_mut(&buffer.offset)
            .expect("queued one-way allocation exists");
        assert_eq!(
            allocation.generation, buffer.generation,
            "queued one-way allocation generation matches its event"
        );
        allocation.delivered = true;
    }

    pub(super) fn free_one_way_buffer(
        &mut self,
        thread: ThreadHandle,
        buffer: BufferId,
        wakes: &mut WakeBatch,
    ) -> BinderResult<Arc<[u8]>> {
        let (pin, target) = {
            let allocation = self.one_way_buffer(thread, buffer)?;
            (allocation.pin, allocation.target)
        };
        if let Some(pin) = pin {
            // Notification overflow aborts before removing bytes, pins, target
            // order or promoting a deferred allocation.
            self.objects.unpin_target_buffer(pin)?;
        }
        let connection = self
            .connections
            .get_mut(&buffer.connection.generation)
            .expect("validated one-way recipient connection is live");
        let arena = connection
            .arena
            .as_mut()
            .expect("validated one-way recipient arena is bound");
        let allocation = arena
            .allocations
            .remove(&buffer.offset)
            .expect("validated one-way allocation exists");
        assert_eq!(allocation.generation, buffer.generation);
        let next = {
            let order = connection
                .one_way_targets
                .get_mut(&target)
                .expect("one-way target order exists while its buffer is live");
            assert_eq!(
                order.in_flight, buffer,
                "freed one-way buffer is its target's in-flight allocation"
            );
            match order.deferred.pop_front() {
                Some(next) => {
                    order.in_flight = next;
                    Some(next)
                }
                None => None,
            }
        };
        if let Some(next) = next {
            let (next_code, next_size) = {
                let allocation = arena
                    .allocations
                    .get(&next.offset)
                    .expect("deferred one-way allocation exists");
                assert_eq!(allocation.generation, next.generation);
                (allocation.code, allocation.raw_size)
            };
            enqueue_one_way(connection, target, next, next_code, next_size, wakes);
        } else {
            connection.one_way_targets.remove(&target);
        }
        Ok(allocation.bytes)
    }

    pub(super) fn release_connection_one_way_pins(&mut self, connection: ConnectionHandle) {
        let State {
            connections,
            objects,
            ..
        } = self;
        let Some(record) = connections.get_mut(&connection.generation) else {
            return;
        };
        let Some(arena) = record.arena.as_mut() else {
            return;
        };
        for allocation in arena.allocations.values_mut() {
            if let Some(pin) = allocation.pin.take() {
                debug_assert_eq!(pin.node().owner(), connection);
                objects
                    .unpin_target_buffer(pin)
                    .expect("owner close suppresses one-way target pin notifications");
            }
        }
    }
}

impl BinderDevice {
    /// Binds the logical recipient arena for one live connection. `length`
    /// must be 1..=4 MiB; a second valid bind returns `EBUSY`. No guest mapping
    /// or backing store is created here.
    pub fn bind_arena(&self, connection: ConnectionHandle, length: u32) -> BinderResult<()> {
        if connection.device != self.id {
            return Err(BinderError::PermissionDenied);
        }
        let mut state = self.state.lock().unwrap();
        let record = state.connection_mut(connection.generation)?;
        if length == 0 || length > MAX_ARENA_SIZE {
            return Err(BinderError::Invalid);
        }
        if record.arena.is_some() {
            return Err(BinderError::Busy);
        }
        record.arena = Some(ArenaState {
            length,
            allocations: BTreeMap::new(),
        });
        Ok(())
    }

    /// Submits one plain opaque one-way transaction with no synchronous frame
    /// or subsequent reply. The payload is snapshotted into an immutable
    /// `Arc<[u8]>` outside the device lock after a bounded-size check and
    /// reserved atomically inside it. Protocol failures enqueue only a local
    /// `FailedReply`/`DeadReply` and return `Ok(())`; generation/pin exhaustion
    /// returns `EOVERFLOW` without mutation.
    pub fn send_one_way(
        &self,
        thread: ThreadHandle,
        handle: u32,
        code: u32,
        payload: &[u8],
    ) -> BinderResult<()> {
        if thread.connection.device != self.id {
            return Err(BinderError::PermissionDenied);
        }
        let staged: Option<Arc<[u8]>> = if payload.len() <= MAX_ARENA_SIZE as usize {
            Some(Arc::from(payload))
        } else {
            None
        };
        self.with_wakes(|state, wakes| state.send_one_way(thread, handle, code, staged, wakes))
    }

    /// Copies the exact raw payload of a delivered allocation into the prefix
    /// of `output` without consuming it. Short output fails `EINVAL` untouched.
    /// Validation, size check and snapshot cloning are linearized under the
    /// device mutex; a read that begins successfully finishes from its
    /// immutable payload snapshot even if another thread frees the allocation
    /// and reuses its arena offset, while a later stale read fails untouched.
    pub fn read_buffer(
        &self,
        thread: ThreadHandle,
        buffer: BufferId,
        output: &mut [u8],
    ) -> BinderResult<usize> {
        if thread.connection.device != self.id {
            return Err(BinderError::PermissionDenied);
        }
        let (bytes, len) = {
            let state = self.state.lock().unwrap();
            let allocation = state.one_way_buffer(thread, buffer)?;
            if output.len() < allocation.bytes.len() {
                return Err(BinderError::Invalid);
            }
            let bytes = Arc::clone(&allocation.bytes);
            let len = bytes.len();
            (bytes, len)
        };
        output[..len].copy_from_slice(&bytes);
        Ok(len)
    }

    /// Frees one delivered allocation, releases its exact pin and payload and
    /// promotes at most one deferred allocation for the same target. Pin
    /// notification overflow preserves the allocation and order for retry.
    pub fn free_buffer(&self, thread: ThreadHandle, buffer: BufferId) -> BinderResult<()> {
        if thread.connection.device != self.id {
            return Err(BinderError::PermissionDenied);
        }
        let freed =
            self.with_wakes(|state, wakes| state.free_one_way_buffer(thread, buffer, wakes))?;
        drop(freed);
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::binder::{
        BinderDevice, BinderError, CallEvent, ConnectionHandle, NodeId, NodeNotificationKind,
        ProcessIdentity, ThreadHandle, ThreadIdentity,
    };

    fn process(tgid: i32) -> ProcessIdentity {
        ProcessIdentity::new(tgid, 1).unwrap()
    }

    fn identity(owner: ProcessIdentity, tid: i32) -> ThreadIdentity {
        ThreadIdentity::new(tid, 1, owner).unwrap()
    }

    fn member(
        device: &BinderDevice,
        owner: ProcessIdentity,
        tid: i32,
        looper: bool,
    ) -> (ConnectionHandle, ThreadHandle) {
        let connection = device.open_connection(owner).unwrap();
        let thread = device
            .bind_thread(connection, identity(owner, tid))
            .unwrap();
        if looper {
            device.enter_looper(thread).unwrap();
        }
        (connection, thread)
    }

    struct Fixture {
        device: BinderDevice,
        recipient: ConnectionHandle,
        recipient_thread: ThreadHandle,
        sender_connection: ConnectionHandle,
        sender_thread: ThreadHandle,
        node: NodeId,
        handle: u32,
    }

    fn fixture(pointer: u64, cookie: u64) -> Fixture {
        let device = BinderDevice::new(0x3f).unwrap();
        let owner = process(100);
        let sender = process(200);
        let (recipient, recipient_thread) = member(&device, owner, 1, true);
        let (sender_connection, sender_thread) = member(&device, sender, 2, false);
        let node = device.export_node(recipient, pointer, cookie, 0).unwrap();
        let handle = device
            .acquire_handle(sender_connection, node, true)
            .unwrap();
        device.bind_arena(recipient, 4096).unwrap();
        Fixture {
            device,
            recipient,
            recipient_thread,
            sender_connection,
            sender_thread,
            node,
            handle,
        }
    }

    fn only_buffer(device: &BinderDevice, connection: ConnectionHandle) -> BufferId {
        let state = device.state.lock().unwrap();
        let record = &state.connections[&connection.generation()];
        let arena = record.arena.as_ref().unwrap();
        let (&offset, allocation) = arena.allocations.iter().next().unwrap();
        BufferId {
            connection,
            offset,
            generation: allocation.generation,
        }
    }

    fn allocation_count(device: &BinderDevice, connection: ConnectionHandle) -> usize {
        let state = device.state.lock().unwrap();
        state
            .connections
            .get(&connection.generation())
            .and_then(|record| record.arena.as_ref())
            .map_or(0, |arena| arena.allocations.len())
    }

    #[test]
    fn undelivered_read_and_free_are_rejected_without_mutation() {
        let f = fixture(0x1000, 7);
        let device = &f.device;
        device
            .send_one_way(f.sender_thread, f.handle, 0x11, b"hello")
            .unwrap();
        assert_eq!(
            device.take_call_event(f.sender_thread),
            Ok(Some(CallEvent::TransactionComplete))
        );
        assert!(device.call_readable(f.recipient_thread).unwrap());

        let buffer = only_buffer(device, f.recipient);
        let mut output = [0xaa; 8];
        assert_eq!(
            device.read_buffer(f.recipient_thread, buffer, &mut output),
            Err(BinderError::Invalid)
        );
        assert_eq!(output, [0xaa; 8]);
        assert_eq!(
            device.free_buffer(f.recipient_thread, buffer),
            Err(BinderError::Invalid)
        );
        assert_eq!(allocation_count(device, f.recipient), 1);
        assert_eq!(device.node_info(f.node).unwrap().active_pins, 1);
        assert_eq!(device.node_info(f.node).unwrap().target_buffers, 1);
        assert!(device.call_readable(f.recipient_thread).unwrap());

        let delivered = device.take_call_event(f.recipient_thread).unwrap();
        assert_eq!(
            delivered,
            Some(CallEvent::OneWay {
                target: OneWayTarget::Node(f.node),
                buffer,
                code: 0x11,
                size: 5,
            })
        );
        let mut short = [0xbb; 4];
        assert_eq!(
            device.read_buffer(f.recipient_thread, buffer, &mut short),
            Err(BinderError::Invalid)
        );
        assert_eq!(short, [0xbb; 4]);
        let mut exact = [0xcc; 12];
        assert_eq!(
            device.read_buffer(f.recipient_thread, buffer, &mut exact),
            Ok(5)
        );
        assert_eq!(&exact[..5], b"hello");
        assert_eq!(&exact[5..], [0xcc; 7]);
        assert_eq!(
            device.read_buffer(f.recipient_thread, buffer, &mut exact),
            Ok(5)
        );
        device.free_buffer(f.recipient_thread, buffer).unwrap();
        assert_eq!(
            device.read_buffer(f.recipient_thread, buffer, &mut exact),
            Err(BinderError::Invalid)
        );
        assert_eq!(
            device.free_buffer(f.recipient_thread, buffer),
            Err(BinderError::Invalid)
        );
        assert_eq!(allocation_count(device, f.recipient), 0);
        assert_eq!(device.node_info(f.node).unwrap().active_pins, 0);
        assert_eq!(device.node_info(f.node).unwrap().target_buffers, 0);
    }

    #[test]
    fn generation_and_pin_exhaustion_are_atomic() {
        let f = fixture(0x1000, 7);
        let device = &f.device;
        {
            let mut state = device.state.lock().unwrap();
            state.next_buffer_generation = u64::MAX;
        }
        assert_eq!(
            device.send_one_way(f.sender_thread, f.handle, 1, b"abc"),
            Err(BinderError::Overflow)
        );
        assert_eq!(device.take_call_event(f.sender_thread), Ok(None));
        assert!(!device.call_readable(f.recipient_thread).unwrap());
        assert_eq!(allocation_count(device, f.recipient), 0);
        assert_eq!(device.node_info(f.node).unwrap().active_pins, 0);
        assert_eq!(device.node_info(f.node).unwrap().target_buffers, 0);
        {
            let state = device.state.lock().unwrap();
            assert_eq!(state.next_buffer_generation, u64::MAX);
            let record = &state.connections[&f.recipient.generation()];
            assert!(record.incoming.is_empty());
            assert!(record.one_way_targets.is_empty());
        }

        {
            let mut state = device.state.lock().unwrap();
            state.next_buffer_generation = 0;
            state.objects.set_pin_generation(u64::MAX);
        }
        assert_eq!(
            device.send_one_way(f.sender_thread, f.handle, 2, b"abc"),
            Err(BinderError::Overflow)
        );
        assert_eq!(device.take_call_event(f.sender_thread), Ok(None));
        assert!(!device.call_readable(f.recipient_thread).unwrap());
        assert_eq!(allocation_count(device, f.recipient), 0);
        assert_eq!(device.node_info(f.node).unwrap().active_pins, 0);
        assert_eq!(device.node_info(f.node).unwrap().target_buffers, 0);
        {
            let state = device.state.lock().unwrap();
            assert_eq!(state.next_buffer_generation, 0);
            assert_eq!(state.objects.pin_generation(), u64::MAX);
            let record = &state.connections[&f.recipient.generation()];
            assert!(record.incoming.is_empty());
            assert!(record.one_way_targets.is_empty());
        }
    }

    #[test]
    fn free_notification_overflow_preserves_state_then_retries() {
        let f = fixture(0x2000, 3);
        let device = &f.device;
        for entry in device.take_owner_notifications(f.recipient).unwrap() {
            assert!(matches!(
                entry.kind,
                NodeNotificationKind::IncRefs | NodeNotificationKind::Acquire
            ));
            device
                .acknowledge_owner_notification(f.recipient, entry.id)
                .unwrap();
        }
        device
            .send_one_way(f.sender_thread, f.handle, 0x20, b"data")
            .unwrap();
        assert_eq!(
            device.take_call_event(f.sender_thread),
            Ok(Some(CallEvent::TransactionComplete))
        );
        let buffer = only_buffer(device, f.recipient);
        let Some(CallEvent::OneWay { buffer: taken, .. }) =
            device.take_call_event(f.recipient_thread).unwrap()
        else {
            panic!("expected delivered one-way event");
        };
        assert_eq!(taken, buffer);
        device
            .change_buffer_reference(f.sender_connection, f.handle, true, -1)
            .unwrap();
        assert_eq!(device.node_info(f.node).unwrap().active_pins, 1);
        assert_eq!(device.node_info(f.node).unwrap().target_buffers, 1);
        let saved = device.state.lock().unwrap().objects.notification_sequence();
        device
            .state
            .lock()
            .unwrap()
            .objects
            .set_notification_sequence(u64::MAX);
        assert_eq!(
            device.free_buffer(f.recipient_thread, buffer),
            Err(BinderError::Overflow)
        );
        assert_eq!(allocation_count(device, f.recipient), 1);
        assert_eq!(device.node_info(f.node).unwrap().active_pins, 1);
        assert_eq!(device.node_info(f.node).unwrap().target_buffers, 1);
        assert_eq!(
            device.state.lock().unwrap().objects.notification_sequence(),
            u64::MAX
        );
        {
            let state = device.state.lock().unwrap();
            let record = &state.connections[&f.recipient.generation()];
            assert_eq!(
                record.one_way_targets[&OneWayTarget::Node(f.node)].in_flight,
                buffer
            );
            let allocation = &record.arena.as_ref().unwrap().allocations[&buffer.offset()];
            assert!(allocation.pin.is_some());
        }
        let mut output = [0u8; 4];
        assert_eq!(
            device.read_buffer(f.recipient_thread, buffer, &mut output),
            Ok(4)
        );
        assert_eq!(&output, b"data");

        device
            .state
            .lock()
            .unwrap()
            .objects
            .set_notification_sequence(saved);
        device.free_buffer(f.recipient_thread, buffer).unwrap();
        assert_eq!(allocation_count(device, f.recipient), 0);
        assert_eq!(device.node_info(f.node).unwrap().active_pins, 0);
        assert_eq!(device.node_info(f.node).unwrap().target_buffers, 0);
        let kinds = device
            .take_owner_notifications(f.recipient)
            .unwrap()
            .into_iter()
            .map(|entry| entry.kind)
            .collect::<Vec<_>>();
        assert_eq!(
            kinds,
            [NodeNotificationKind::Release, NodeNotificationKind::DecRefs]
        );
    }

    #[test]
    fn owner_close_preflight_failure_preserves_and_success_cleans_pins() {
        let f = fixture(0x3000, 1);
        let device = &f.device;
        // A handle held by the recipient connection pointing at a node owned by
        // the sender connection; closing it emits Release/DecRefs to the sender,
        // so notification-sequence exhaustion blocks owner close in preflight.
        let sender_node = device
            .export_node(f.sender_connection, 0x4000, 2, 0)
            .unwrap();
        let _closing_handle = device
            .acquire_handle(f.recipient, sender_node, true)
            .unwrap();
        for entry in device
            .take_owner_notifications(f.sender_connection)
            .unwrap()
        {
            device
                .acknowledge_owner_notification(f.sender_connection, entry.id)
                .unwrap();
        }
        device
            .send_one_way(f.sender_thread, f.handle, 0x21, b"first")
            .unwrap();
        device
            .send_one_way(f.sender_thread, f.handle, 0x22, b"second")
            .unwrap();
        assert_eq!(
            device.take_call_event(f.sender_thread),
            Ok(Some(CallEvent::TransactionComplete))
        );
        assert_eq!(
            device.take_call_event(f.sender_thread),
            Ok(Some(CallEvent::TransactionComplete))
        );
        assert_eq!(device.node_info(f.node).unwrap().active_pins, 2);
        assert_eq!(device.node_info(f.node).unwrap().target_buffers, 2);
        let Some(CallEvent::OneWay { buffer: first, .. }) =
            device.take_call_event(f.recipient_thread).unwrap()
        else {
            panic!("expected delivered one-way event");
        };
        assert_eq!(allocation_count(device, f.recipient), 2);
        {
            let state = device.state.lock().unwrap();
            let record = &state.connections[&f.recipient.generation()];
            let order = &record.one_way_targets[&OneWayTarget::Node(f.node)];
            assert_eq!(order.in_flight, first);
            assert_eq!(order.deferred.len(), 1);
        }
        let saved = device.state.lock().unwrap().objects.notification_sequence();
        device
            .state
            .lock()
            .unwrap()
            .objects
            .set_notification_sequence(u64::MAX);
        assert_eq!(
            device.close_connection(f.recipient),
            Err(BinderError::Overflow)
        );
        assert!(device.connection_info(f.recipient).is_ok());
        assert_eq!(device.node_info(f.node).unwrap().active_pins, 2);
        assert_eq!(device.node_info(f.node).unwrap().target_buffers, 2);
        assert_eq!(allocation_count(device, f.recipient), 2);
        let mut output = [0u8; 5];
        assert_eq!(
            device.read_buffer(f.recipient_thread, first, &mut output),
            Ok(5)
        );
        assert_eq!(&output, b"first");
        {
            let state = device.state.lock().unwrap();
            let record = &state.connections[&f.recipient.generation()];
            let order = &record.one_way_targets[&OneWayTarget::Node(f.node)];
            assert_eq!(order.in_flight, first);
            assert_eq!(order.deferred.len(), 1);
        }

        device
            .state
            .lock()
            .unwrap()
            .objects
            .set_notification_sequence(saved);
        device.close_connection(f.recipient).unwrap();
        assert_eq!(
            device.connection_info(f.recipient),
            Err(BinderError::PermissionDenied)
        );
        assert_eq!(
            device.thread_info(f.recipient_thread),
            Err(BinderError::PermissionDenied)
        );
        assert!(!device
            .state
            .lock()
            .unwrap()
            .connections
            .contains_key(&f.recipient.generation()));
        let info = device.node_info(f.node).unwrap();
        assert!(info.owner_closed);
        assert_eq!(info.active_pins, 0);
        assert_eq!(info.target_buffers, 0);
        assert_eq!(device.node_info(sender_node).unwrap().active_pins, 0);
        assert_eq!(device.node_info(sender_node).unwrap().target_buffers, 0);
    }
}
