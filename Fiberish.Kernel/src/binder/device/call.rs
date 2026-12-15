//! Controlled synchronous Binder call stack and exact reply routing (B36b9-11).
//!
//! Mirrors the synchronous transaction path of `BinderDeviceInode.cs`
//! `SendTransaction`, `FindCallingThread`, `CanTakeIncoming`, `ReadMessages`,
//! `DropThread` and `Release` without guest memory, parcels, fd/object
//! transfers or FFI. Controlled delivery may install one scheduler priority
//! donation edge for an authorized call (B34f-h); raw sends and takes never
//! authorize or install one. The same queues also carry typed one-way events
//! from `super::oneway` (no synchronous frame or call ID); guest wire
//! transactions still accept only plain zero-size, zero-flag synchronous forms.
//!
//! All call state shares the existing per-device mutex. Thread-local event
//! queues and transaction frames live inside `ThreadRecord`; process incoming
//! events live inside `ConnectionRecord.incoming`; per-call sender/target/
//! parent metadata lives in `CallState`. Call events are delivered one per
//! take; `take_call_delivery` also latches one looper spawn request per
//! connection. Publications wake only addressed local waits or the addressed
//! connection's eligible process waiters; owner and death notification queues
//! remain separate.

use std::collections::{HashMap, VecDeque};

use super::super::command::BinderTransaction;
use super::call_wait::{CallDelivery, WakeBatch};
use super::oneway::{BufferId, OneWayTarget};
use super::{
    call_readable_member, process_eligible, BinderDevice, BinderError, BinderResult,
    ConnectionHandle, ConnectionRecord, DeviceId, LooperState, State, ThreadHandle, ThreadRecord,
};
use crate::exit::dispatch::priority::{BinderDonation, PriorityDonation};
use crate::exit::TaskKey;

/// Maximum queued call-protocol events per thread or connection incoming FIFO.
/// Owed reply/dead completions are never dropped when this capacity is reached.
pub(super) const MAX_CALL_MESSAGES: usize = 256;

/// Exact synchronous call identity: owning device and checked nonzero
/// never-reused generation.
#[derive(Clone, Copy, Debug, Eq, Hash, PartialEq)]
pub struct CallId {
    device: DeviceId,
    generation: u64,
}

impl CallId {
    pub fn device(self) -> DeviceId {
        self.device
    }

    pub fn generation(self) -> u64 {
        self.generation
    }
}

/// One call-protocol event delivered by `BinderDevice::take_call_event`.
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum CallEvent {
    TransactionComplete,
    Transaction {
        call: CallId,
        sender: ThreadHandle,
        code: u32,
    },
    Reply {
        call: CallId,
        code: u32,
    },
    OneWay {
        target: OneWayTarget,
        buffer: BufferId,
        code: u32,
        size: u32,
    },
    FailedReply,
    DeadReply,
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub(super) struct TransactionFrame {
    call: CallId,
    outgoing: bool,
}

impl TransactionFrame {
    pub(super) fn outgoing(self) -> bool {
        self.outgoing
    }
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub(super) struct QueuedEvent {
    event: CallEvent,
    /// Outgoing call frame to remove when this event is consumed, matching the
    /// managed `Message.Completes` field.
    completes: Option<CallId>,
}

impl QueuedEvent {
    pub(super) fn local(event: CallEvent) -> Self {
        Self {
            event,
            completes: None,
        }
    }

    fn completion(event: CallEvent, call: CallId) -> Self {
        Self {
            event,
            completes: Some(call),
        }
    }
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
struct CallRecord {
    sender: ThreadHandle,
    target: ConnectionHandle,
    target_thread: Option<ThreadHandle>,
    parent: Option<CallId>,
    delivered: bool,
    /// Only a controlled `DispatchBinder` send authorizes priority inheritance
    /// for this synchronous call.
    authorized: bool,
}

#[derive(Default)]
pub(super) struct CallState {
    next_generation: u64,
    records: HashMap<u64, CallRecord>,
    /// Live Binder-delivery donations keyed by exact call generation. Entries
    /// exist only while the delivered call keeps its exact edge.
    donations: HashMap<u64, PriorityDonation>,
}

impl State {
    fn member(&self, thread: ThreadHandle) -> Option<&ThreadRecord> {
        self.connections
            .get(&thread.connection.generation())
            .and_then(|connection| connection.threads.get(&thread.tid))
            .filter(|member| member.matches(thread))
    }

    fn member_mut(&mut self, thread: ThreadHandle) -> Option<&mut ThreadRecord> {
        let connection = self.connections.get_mut(&thread.connection.generation())?;
        let member = connection.threads.get_mut(&thread.tid)?;
        member.matches(thread).then_some(member)
    }

    fn member_live(&self, thread: ThreadHandle) -> bool {
        self.member(thread).is_some()
    }

    pub(super) fn thread_event_len(&self, thread: ThreadHandle) -> BinderResult<usize> {
        let connection = self.connection(thread.connection.generation())?;
        let member = connection.exact_member(thread)?;
        Ok(member.events.len())
    }

    fn push_thread_event(
        &mut self,
        thread: ThreadHandle,
        event: QueuedEvent,
        wakes: &mut WakeBatch,
    ) -> bool {
        let Some(connection) = self.connections.get_mut(&thread.connection.generation()) else {
            return false;
        };
        let ConnectionRecord {
            threads,
            eligible_waiters,
            call_polls,
            ..
        } = connection;
        let Some(member) = threads
            .get_mut(&thread.tid)
            .filter(|member| member.matches(thread))
        else {
            return false;
        };
        member.events.push_back(event);
        if let Some(wait) = member.wait.take() {
            eligible_waiters.remove(&thread);
            wakes.push(wait.into_waker());
        }
        call_polls.wake_member_readable(thread, wakes);
        true
    }

    pub(super) fn push_local_event(
        &mut self,
        thread: ThreadHandle,
        event: CallEvent,
        wakes: &mut WakeBatch,
    ) {
        let pushed = self.push_thread_event(thread, QueuedEvent::local(event), wakes);
        debug_assert!(pushed, "issuing thread membership was validated");
    }

    fn top_frame(&self, thread: ThreadHandle) -> BinderResult<Option<TransactionFrame>> {
        let connection = self.connection(thread.connection.generation())?;
        let member = connection.exact_member(thread)?;
        Ok(member.frames.last().copied())
    }

    fn complete_outgoing(&mut self, thread: ThreadHandle, call: CallId) {
        let Some(member) = self.member_mut(thread) else {
            return;
        };
        if let Some(index) = member
            .frames
            .iter()
            .rposition(|frame| frame.outgoing && frame.call == call)
        {
            member.frames.remove(index);
        }
    }

    fn pop_top_incoming(&mut self, thread: ThreadHandle, call: CallId) {
        let Some(member) = self.member_mut(thread) else {
            return;
        };
        if member
            .frames
            .last()
            .is_some_and(|frame| !frame.outgoing && frame.call == call)
        {
            member.frames.pop();
        }
    }

    fn remove_queued_transaction(
        &mut self,
        target: ConnectionHandle,
        target_thread: Option<ThreadHandle>,
        call: CallId,
    ) {
        match target_thread {
            Some(thread) => {
                if let Some(member) = self.member_mut(thread) {
                    if let Some(index) = member.events.iter().position(|queued| {
                        matches!(queued.event, CallEvent::Transaction { call: queued_call, .. }
                            if queued_call == call)
                    }) {
                        member.events.remove(index);
                    }
                }
            }
            None => {
                let Some(connection) = self.connections.get_mut(&target.generation()) else {
                    return;
                };
                if let Some(index) = connection.incoming.iter().position(|queued| {
                    matches!(queued.event, CallEvent::Transaction { call: queued_call, .. }
                        if queued_call == call)
                }) {
                    connection.incoming.remove(index);
                }
            }
        }
    }

    fn retire_call(&mut self, call: CallId, wakes: &mut WakeBatch) {
        self.calls.records.remove(&call.generation());
        self.detach_donation(call, wakes);
    }

    fn detach_donation(&mut self, call: CallId, wakes: &mut WakeBatch) {
        if let Some(donation) = self.calls.donations.remove(&call.generation()) {
            wakes.push_donation(donation);
        }
    }

    fn find_calling_thread(
        &self,
        target: ConnectionHandle,
        pending: Option<CallId>,
    ) -> Option<ThreadHandle> {
        let mut cursor = pending;
        while let Some(call) = cursor {
            let Some(record) = self.calls.records.get(&call.generation()) else {
                // Retired calls break ancestry immediately; never fall through
                // to an older retained chain.
                break;
            };
            if record.sender.connection() == target && self.member_live(record.sender) {
                return Some(record.sender);
            }
            cursor = record.parent;
        }
        None
    }

    fn validate_transaction_body(body: &BinderTransaction) -> BinderResult<()> {
        if body.flags != 0
            || body.data_size != 0
            || body.offsets_size != 0
            || body.buffers_size.is_some()
        {
            return Err(BinderError::Unsupported);
        }
        Ok(())
    }

    pub(super) fn apply_transaction_command(
        &mut self,
        device: DeviceId,
        thread: ThreadHandle,
        body: BinderTransaction,
        authorized: bool,
        wakes: &mut WakeBatch,
    ) -> BinderResult<()> {
        Self::validate_transaction_body(&body)?;
        if self.thread_event_len(thread)? >= MAX_CALL_MESSAGES {
            return Err(BinderError::Again);
        }
        let top = self.top_frame(thread)?;
        let waiting_for_reply = top.is_some_and(|frame| frame.outgoing);
        let pending = top.filter(|frame| !frame.outgoing).map(|frame| frame.call);

        let mut target = None;
        let mut target_closed = false;
        if body.handle == 0 {
            if let Some(manager) = self.manager {
                let connection = manager.connection;
                target_closed = !self.connections.contains_key(&connection.generation());
                target = Some(connection);
            }
        } else if let Some((owner, owner_closed)) = self
            .objects
            .resolve_strong_target(thread.connection, body.handle)
        {
            target_closed = owner_closed || !self.connections.contains_key(&owner.generation());
            target = Some(owner);
        }

        let failed = waiting_for_reply
            || (body.handle != 0 && target.is_none())
            || target.is_some_and(|connection| connection == thread.connection);
        if failed {
            self.push_local_event(thread, CallEvent::FailedReply, wakes);
            return Ok(());
        }
        let Some(target) = target.filter(|_| !target_closed) else {
            self.push_local_event(thread, CallEvent::DeadReply, wakes);
            return Ok(());
        };

        let target_thread = self.find_calling_thread(target, pending);
        let destination_len = match target_thread {
            Some(caller) => self.thread_event_len(caller)?,
            None => self.connection(target.generation())?.incoming.len(),
        };
        if destination_len >= MAX_CALL_MESSAGES {
            self.push_local_event(thread, CallEvent::FailedReply, wakes);
            return Ok(());
        }

        let generation = self
            .calls
            .next_generation
            .checked_add(1)
            .ok_or(BinderError::Overflow)?;
        let call = CallId { device, generation };
        let parent = pending.filter(|parent| self.calls.records.contains_key(&parent.generation()));
        self.calls.next_generation = generation;
        self.calls.records.insert(
            generation,
            CallRecord {
                sender: thread,
                target,
                target_thread,
                parent,
                delivered: false,
                authorized,
            },
        );
        self.member_mut(thread)
            .expect("sender membership validated before call routing")
            .frames
            .push(TransactionFrame {
                call,
                outgoing: true,
            });
        self.push_local_event(thread, CallEvent::TransactionComplete, wakes);
        let routed = QueuedEvent {
            event: CallEvent::Transaction {
                call,
                sender: thread,
                code: body.code,
            },
            completes: None,
        };
        if let Some(caller) = target_thread {
            let pushed = self.push_thread_event(caller, routed, wakes);
            assert!(pushed, "nested caller membership validated before routing");
        } else {
            let connection = self
                .connections
                .get_mut(&target.generation())
                .expect("target connection validated before routing");
            connection.incoming.push_back(routed);
            connection.wake_process_waiters(wakes);
        }
        Ok(())
    }

    pub(super) fn apply_reply_command(
        &mut self,
        thread: ThreadHandle,
        body: BinderTransaction,
        wakes: &mut WakeBatch,
    ) -> BinderResult<()> {
        Self::validate_transaction_body(&body)?;
        if self.thread_event_len(thread)? >= MAX_CALL_MESSAGES {
            return Err(BinderError::Again);
        }
        let top = self.top_frame(thread)?;
        let Some(frame) = top.filter(|frame| !frame.outgoing) else {
            self.push_local_event(thread, CallEvent::FailedReply, wakes);
            return Ok(());
        };
        let call = frame.call;
        let sender = self
            .calls
            .records
            .get(&call.generation())
            .map(|record| record.sender)
            .filter(|&sender| self.member_live(sender));
        self.pop_top_incoming(thread, call);
        self.retire_call(call, wakes);
        let Some(sender) = sender else {
            self.push_local_event(thread, CallEvent::DeadReply, wakes);
            return Ok(());
        };
        let pushed = self.push_thread_event(
            sender,
            QueuedEvent::completion(
                CallEvent::Reply {
                    call,
                    code: body.code,
                },
                call,
            ),
            wakes,
        );
        assert!(pushed, "live sender membership validated before reply");
        self.push_local_event(thread, CallEvent::TransactionComplete, wakes);
        Ok(())
    }

    pub(super) fn deliver_queued_event(&mut self, thread: ThreadHandle, queued: QueuedEvent) {
        match queued.event {
            CallEvent::Transaction { call, .. } => {
                let Some(member) = self.member_mut(thread) else {
                    return;
                };
                member.frames.push(TransactionFrame {
                    call,
                    outgoing: false,
                });
                if let Some(record) = self.calls.records.get_mut(&call.generation()) {
                    record.delivered = true;
                }
            }
            CallEvent::OneWay { buffer, .. } => self.mark_one_way_delivered(buffer),
            _ => {}
        }
        if let Some(call) = queued.completes {
            self.complete_outgoing(thread, call);
        }
    }

    fn cleanup_queued_transactions(
        &mut self,
        events: impl IntoIterator<Item = QueuedEvent>,
        wakes: &mut WakeBatch,
    ) {
        for queued in events {
            let CallEvent::Transaction { call, .. } = queued.event else {
                continue;
            };
            let Some(record) = self.calls.records.get(&call.generation()).copied() else {
                continue;
            };
            if record.delivered {
                continue;
            }
            if self.member_live(record.sender) {
                let pushed = self.push_thread_event(
                    record.sender,
                    QueuedEvent::completion(CallEvent::DeadReply, call),
                    wakes,
                );
                debug_assert!(pushed, "live sender membership was verified");
            }
            self.retire_call(call, wakes);
        }
    }

    fn cleanup_thread_queues(
        &mut self,
        events: VecDeque<QueuedEvent>,
        frames: Vec<TransactionFrame>,
        wakes: &mut WakeBatch,
    ) {
        // Managed `DropThread` unwinds active incoming frames first, then
        // queued thread-local messages.
        for frame in frames {
            let Some(record) = self.calls.records.get(&frame.call.generation()).copied() else {
                continue;
            };
            if frame.outgoing {
                if !record.delivered {
                    self.remove_queued_transaction(record.target, record.target_thread, frame.call);
                    self.retire_call(frame.call, wakes);
                } else {
                    // The delivered call record and receiver frame survive
                    // sender retirement, but its donation must not.
                    self.detach_donation(frame.call, wakes);
                }
            } else {
                if self.member_live(record.sender) {
                    let pushed = self.push_thread_event(
                        record.sender,
                        QueuedEvent::completion(CallEvent::DeadReply, frame.call),
                        wakes,
                    );
                    debug_assert!(pushed, "live sender membership was verified");
                }
                self.retire_call(frame.call, wakes);
            }
        }
        self.cleanup_queued_transactions(events, wakes);
    }

    pub(super) fn cleanup_thread_member(&mut self, member: ThreadRecord, wakes: &mut WakeBatch) {
        self.cleanup_thread_queues(member.events, member.frames, wakes);
    }

    pub(super) fn cleanup_connection_calls(
        &mut self,
        record: &mut ConnectionRecord,
        wakes: &mut WakeBatch,
    ) {
        let incoming = std::mem::take(&mut record.incoming);
        for member in record.threads.values_mut() {
            let events = std::mem::take(&mut member.events);
            let frames = std::mem::take(&mut member.frames);
            self.cleanup_thread_queues(events, frames, wakes);
        }
        self.cleanup_queued_transactions(incoming, wakes);
    }
}

impl BinderDevice {
    /// Pops the next call-protocol event for a live member. Thread-local events
    /// always precede connection incoming transactions; only an entered or
    /// registered looper with no frames may take process incoming work.
    pub fn take_call_event(&self, thread: ThreadHandle) -> BinderResult<Option<CallEvent>> {
        Ok(self
            .take_call_delivery(thread, false)?
            .map(|delivery| delivery.event))
    }

    /// Pops the next call event and, when `allow_spawn` marks the first event
    /// of a read with room for a spawn prefix, requests one looper thread.
    pub fn take_call_delivery(
        &self,
        thread: ThreadHandle,
        allow_spawn: bool,
    ) -> BinderResult<Option<CallDelivery>> {
        self.take_call_delivery_inner(thread, allow_spawn, None)
    }

    /// One take implementation for raw and controlled delivery. The selected
    /// member, local-first FIFO, looper spawn latch and frame delivery are
    /// shared; only a qualifying authorized controlled transaction installs
    /// its exact donation immediately before the infallible pop and delivery.
    fn take_call_delivery_inner(
        &self,
        thread: ThreadHandle,
        allow_spawn: bool,
        controlled: Option<(TaskKey, &mut BinderDonation<'_>)>,
    ) -> BinderResult<Option<CallDelivery>> {
        if thread.connection.device != self.id {
            return Err(BinderError::PermissionDenied);
        }
        let mut state = self.state.lock().unwrap();
        let (queued, spawn_looper) = {
            let State {
                connections, calls, ..
            } = &mut *state;
            let connection = connections
                .get_mut(&thread.connection.generation)
                .ok_or(BinderError::PermissionDenied)?;
            let ConnectionRecord {
                threads,
                incoming,
                eligible_waiters,
                registered_loopers,
                max_registered_loopers,
                looper_requested,
                ..
            } = connection;
            let member = threads
                .get_mut(&thread.tid)
                .filter(|member| member.matches(thread))
                .ok_or(BinderError::Invalid)?;
            let spawn_looper = allow_spawn
                && member.looper != LooperState::None
                && eligible_waiters.is_empty()
                && *registered_loopers < *max_registered_loopers
                && !*looper_requested;
            let queue = if !member.events.is_empty() {
                &mut member.events
            } else if process_eligible(member) && !incoming.is_empty() {
                incoming
            } else {
                return Ok(None);
            };
            let event = queue
                .front()
                .expect("selected call queue is nonempty")
                .event;
            if let (Some((owner, donation)), CallEvent::Transaction { call, sender, .. }) =
                (controlled, event)
            {
                let authorized = calls
                    .records
                    .get(&call.generation())
                    .is_some_and(|record| record.authorized && record.sender == sender);
                if authorized {
                    let donor = TaskKey {
                        tid: sender.tid(),
                        epoch: sender.epoch(),
                    };
                    let guard = donation
                        .donate(donor, owner)
                        .map_err(|_| BinderError::Overflow)?;
                    if let Some(guard) = guard {
                        let previous = calls.donations.insert(call.generation(), guard);
                        debug_assert!(previous.is_none(), "one donation per delivered call");
                    }
                }
            }
            let queued = queue.pop_front().expect("selected call queue is nonempty");
            if spawn_looper {
                *looper_requested = true;
            }
            (queued, spawn_looper)
        };
        state.deliver_queued_event(thread, queued);
        Ok(Some(CallDelivery {
            event: queued.event,
            spawn_looper,
        }))
    }

    /// Controlled delivery used by `DispatchBinder`. Same event, looper,
    /// spawn and FIFO rules as `take_call_delivery`, plus priority inheritance
    /// for an authorized synchronous transaction. `donation` operates on the
    /// coordinator state locked by the caller; this method only takes the
    /// device lock, never the coordinator lock.
    pub(crate) fn take_call_delivery_controlled(
        &self,
        thread: ThreadHandle,
        allow_spawn: bool,
        owner: TaskKey,
        donation: &mut BinderDonation<'_>,
    ) -> BinderResult<Option<CallDelivery>> {
        self.take_call_delivery_inner(thread, allow_spawn, Some((owner, donation)))
    }

    /// Apply one controlled synchronous transaction using the same validation
    /// and errors as `apply_command(Transaction)`, marking the resulting call
    /// record authorized for priority inheritance on a later controlled take.
    /// The returned wake batch is collected under the device lock and must be
    /// woken only after both the device and coordinator locks are released.
    pub(crate) fn send_call_authorized(
        &self,
        thread: ThreadHandle,
        body: BinderTransaction,
    ) -> (BinderResult<()>, WakeBatch) {
        let mut wakes = WakeBatch::new();
        let result = if thread.connection.device != self.id {
            Err(BinderError::PermissionDenied)
        } else {
            let mut state = self.state.lock().unwrap();
            let validated = state
                .connection(thread.connection.generation)
                .and_then(|connection| connection.exact_member(thread).map(|_| ()));
            match validated {
                Ok(()) => state.apply_transaction_command(self.id, thread, body, true, &mut wakes),
                Err(error) => Err(error),
            }
        };
        (result, wakes)
    }

    /// Remove all remaining live delivery donations without touching device
    /// state, waits or unrelated edges. Called by `DispatchBinder::drop` before
    /// its device reference is released; the caller drops the returned map
    /// outside the device lock.
    pub(crate) fn take_call_donations(&self) -> HashMap<u64, PriorityDonation> {
        let mut state = self.state.lock().unwrap();
        std::mem::take(&mut state.calls.donations)
    }

    /// Nonconsuming readability check for a live member's call events.
    pub fn call_readable(&self, thread: ThreadHandle) -> BinderResult<bool> {
        if thread.connection.device != self.id {
            return Err(BinderError::PermissionDenied);
        }
        let state = self.state.lock().unwrap();
        let connection = state.connection(thread.connection.generation)?;
        let member = connection.exact_member(thread)?;
        Ok(call_readable_member(connection, member))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::binder::{BinderCommand, NodeNotificationKind, ProcessIdentity, ThreadIdentity};

    fn process(tgid: i32) -> ProcessIdentity {
        ProcessIdentity::new(tgid, 1).unwrap()
    }

    fn transaction(handle: u32, code: u32) -> BinderTransaction {
        BinderTransaction {
            handle,
            code,
            flags: 0,
            data_size: 0,
            offsets_size: 0,
            data_address: 0,
            offsets_address: 0,
            buffers_size: None,
        }
    }

    fn routed(device: &BinderDevice) -> (ThreadHandle, ThreadHandle, ConnectionHandle) {
        let manager_owner = process(100);
        let manager_connection = device.open_connection(manager_owner).unwrap();
        device
            .register_context_manager(manager_connection, manager_owner, 1000)
            .unwrap();
        let manager_thread = device
            .bind_thread(
                manager_connection,
                ThreadIdentity::new(1, 1, manager_owner).unwrap(),
            )
            .unwrap();
        device.enter_looper(manager_thread).unwrap();
        let caller_owner = process(200);
        let caller_connection = device.open_connection(caller_owner).unwrap();
        let caller = device
            .bind_thread(
                caller_connection,
                ThreadIdentity::new(2, 1, caller_owner).unwrap(),
            )
            .unwrap();
        (caller, manager_thread, manager_connection)
    }

    #[test]
    fn call_id_exhaustion_is_overflow_without_mutation_and_no_reuse() {
        let device = BinderDevice::new(0x3f).unwrap();
        let (caller, receiver, _) = routed(&device);
        device.state.lock().unwrap().calls.next_generation = u64::MAX;

        assert_eq!(
            device.apply_command(caller, BinderCommand::Transaction(transaction(0, 7))),
            Err(BinderError::Overflow)
        );
        assert!(!device.call_readable(caller).unwrap());
        assert!(!device.call_readable(receiver).unwrap());
        assert_eq!(device.take_call_event(caller), Ok(None));
        assert_eq!(device.take_call_event(receiver), Ok(None));
        let info = device.thread_info(caller).unwrap();
        assert_eq!(info.frame_depth, 0);
        assert!(!info.waiting_for_reply);
        {
            let state = device.state.lock().unwrap();
            assert_eq!(state.calls.next_generation, u64::MAX);
            assert!(state.calls.records.is_empty());
            assert!(state.connections.values().all(|connection| {
                connection.incoming.is_empty()
                    && connection
                        .threads
                        .values()
                        .all(|member| member.events.is_empty() && member.frames.is_empty())
            }));
        }
    }

    #[test]
    fn completed_and_unwound_calls_leave_no_routing_state() {
        let device = BinderDevice::new(0x3f).unwrap();
        let (caller, receiver, _) = routed(&device);
        device
            .apply_command(caller, BinderCommand::Transaction(transaction(0, 11)))
            .unwrap();
        let Some(CallEvent::Transaction { call, sender, code }) =
            device.take_call_event(receiver).unwrap()
        else {
            panic!("receiver expected transaction");
        };
        assert_eq!(code, 11);
        assert_eq!(sender, caller);
        assert_eq!(device.thread_info(receiver).unwrap().frame_depth, 1);
        device
            .apply_command(receiver, BinderCommand::Reply(transaction(0, 22)))
            .unwrap();
        assert_eq!(
            device.take_call_event(caller).unwrap(),
            Some(CallEvent::TransactionComplete)
        );
        assert!(device.thread_info(caller).unwrap().waiting_for_reply);
        assert_eq!(
            device.take_call_event(caller).unwrap(),
            Some(CallEvent::Reply { call, code: 22 })
        );
        let info = device.thread_info(caller).unwrap();
        assert_eq!(info.frame_depth, 0);
        assert!(!info.waiting_for_reply);
        assert_eq!(
            device.take_call_event(receiver).unwrap(),
            Some(CallEvent::TransactionComplete)
        );

        // Sender death before delivery drops the queued transaction and frees
        // receiver readability and capacity.
        device
            .apply_command(caller, BinderCommand::Transaction(transaction(0, 33)))
            .unwrap();
        assert!(device.call_readable(receiver).unwrap());
        let caller_identity = ThreadIdentity::new(
            caller.tid(),
            caller.epoch(),
            device.thread_info(caller).unwrap().owner,
        )
        .unwrap();
        device
            .exit_thread(caller.connection(), caller_identity)
            .unwrap();
        assert!(!device.call_readable(receiver).unwrap());
        assert_eq!(device.take_call_event(receiver), Ok(None));
        {
            let state = device.state.lock().unwrap();
            assert!(state.calls.records.is_empty());
            assert!(state.connections.values().all(|connection| {
                connection.incoming.is_empty()
                    && connection
                        .threads
                        .values()
                        .all(|member| member.events.is_empty() && member.frames.is_empty())
            }));
        }
    }

    #[test]
    fn close_preflight_overflow_leaves_binder_calls_intact() {
        let device = BinderDevice::new(0x3f).unwrap();
        let manager_owner = process(400);
        let manager_connection = device.open_connection(manager_owner).unwrap();
        let manager = device
            .register_context_manager(manager_connection, manager_owner, 1000)
            .unwrap();
        let receiver = device
            .bind_thread(
                manager_connection,
                ThreadIdentity::new(1, 1, manager_owner).unwrap(),
            )
            .unwrap();
        device.enter_looper(receiver).unwrap();

        // Closing the manager must emit Release and DecRefs to the other owner,
        // so sequence u64::MAX - 1 makes object-close preflight fail.
        let other_owner = device.open_connection(process(500)).unwrap();
        let other_node = device.export_node(other_owner, 0x9100, 2, 0).unwrap();
        let _other_handle = device
            .acquire_handle(manager_connection, other_node, true)
            .unwrap();
        let notifications = device.take_owner_notifications(other_owner).unwrap();
        assert_eq!(notifications.len(), 2);
        for notification in notifications {
            if matches!(
                notification.kind,
                NodeNotificationKind::IncRefs | NodeNotificationKind::Acquire
            ) {
                device
                    .acknowledge_owner_notification(other_owner, notification.id)
                    .unwrap();
            }
        }

        let sender_owner_a = process(200);
        let sender_connection_a = device.open_connection(sender_owner_a).unwrap();
        let sender_a = device
            .bind_thread(
                sender_connection_a,
                ThreadIdentity::new(2, 1, sender_owner_a).unwrap(),
            )
            .unwrap();
        let sender_owner_b = process(300);
        let sender_connection_b = device.open_connection(sender_owner_b).unwrap();
        let sender_b = device
            .bind_thread(
                sender_connection_b,
                ThreadIdentity::new(3, 1, sender_owner_b).unwrap(),
            )
            .unwrap();
        device
            .apply_command(sender_a, BinderCommand::Transaction(transaction(0, 10)))
            .unwrap();
        device
            .apply_command(sender_b, BinderCommand::Transaction(transaction(0, 11)))
            .unwrap();
        let Some(CallEvent::Transaction {
            call: first_call,
            sender: first_sender,
            code: first_code,
        }) = device.take_call_event(receiver).unwrap()
        else {
            panic!("receiver expected first transaction");
        };
        assert_eq!((first_sender, first_code), (sender_a, 10));
        assert_eq!(
            device.take_call_event(sender_a).unwrap(),
            Some(CallEvent::TransactionComplete)
        );
        assert_eq!(
            device.take_call_event(sender_b).unwrap(),
            Some(CallEvent::TransactionComplete)
        );
        let second_call = {
            let state = device.state.lock().unwrap();
            let connection = state
                .connections
                .get(&manager_connection.generation())
                .unwrap();
            assert_eq!(connection.incoming.len(), 1);
            match connection.incoming.front().unwrap().event {
                CallEvent::Transaction { call, sender, code } => {
                    assert_eq!((sender, code), (sender_b, 11));
                    call
                }
                _ => panic!("second call expected in connection incoming"),
            }
        };
        assert_ne!(first_call, second_call);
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
        assert!(!device.call_readable(sender_a).unwrap());
        assert!(!device.call_readable(sender_b).unwrap());
        assert_eq!(device.take_call_event(sender_a), Ok(None));
        assert_eq!(device.take_call_event(sender_b), Ok(None));
        for sender in [sender_a, sender_b] {
            let info = device.thread_info(sender).unwrap();
            assert_eq!(info.frame_depth, 1);
            assert!(info.waiting_for_reply);
        }
        let info = device.thread_info(receiver).unwrap();
        assert_eq!(info.frame_depth, 1);
        assert!(!info.waiting_for_reply);
        {
            let state = device.state.lock().unwrap();
            assert_eq!(
                state
                    .connections
                    .get(&manager_connection.generation())
                    .unwrap()
                    .incoming
                    .len(),
                1
            );
            assert_eq!(state.calls.records.len(), 2);
        }

        device
            .apply_command(receiver, BinderCommand::Reply(transaction(0, 21)))
            .unwrap();
        assert_eq!(
            device.take_call_event(sender_a).unwrap(),
            Some(CallEvent::Reply {
                call: first_call,
                code: 21,
            })
        );
        assert_eq!(device.thread_info(sender_a).unwrap().frame_depth, 0);
        assert_eq!(
            device.take_call_event(receiver).unwrap(),
            Some(CallEvent::TransactionComplete)
        );
        assert_eq!(
            device.take_call_event(receiver).unwrap(),
            Some(CallEvent::Transaction {
                call: second_call,
                sender: sender_b,
                code: 11,
            })
        );
        device
            .apply_command(receiver, BinderCommand::Reply(transaction(0, 31)))
            .unwrap();
        assert_eq!(
            device.take_call_event(sender_b).unwrap(),
            Some(CallEvent::Reply {
                call: second_call,
                code: 31,
            })
        );
        assert_eq!(device.thread_info(sender_b).unwrap().frame_depth, 0);
        assert_eq!(
            device.take_call_event(receiver).unwrap(),
            Some(CallEvent::TransactionComplete)
        );
        assert!(!device.call_readable(sender_a).unwrap());
        assert!(!device.call_readable(sender_b).unwrap());
        assert!(!device.call_readable(receiver).unwrap());
        {
            let state = device.state.lock().unwrap();
            assert!(state.calls.records.is_empty());
            assert!(state.connections.values().all(|connection| {
                connection.incoming.is_empty()
                    && connection
                        .threads
                        .values()
                        .all(|member| member.events.is_empty() && member.frames.is_empty())
            }));
        }

        device
            .state
            .lock()
            .unwrap()
            .objects
            .set_notification_sequence(0);
        device.close_connection(manager_connection).unwrap();
        device.close_connection(other_owner).unwrap();
        device.close_connection(sender_connection_a).unwrap();
        device.close_connection(sender_connection_b).unwrap();
        assert!(device.state.lock().unwrap().calls.records.is_empty());
    }
}
