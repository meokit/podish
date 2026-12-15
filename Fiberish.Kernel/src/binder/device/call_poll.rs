//! Controlled Binder call-queue poll checks and one-shot readiness
//! subscriptions (B36b23-25).
//!
//! Mirrors `BinderDeviceInode.Poll(file)` / `Poll(file, task)` over the
//! existing call queues and device mutex. Subscriptions are independent
//! one-shot poll hints: they never consume, reserve or spawn work, and callers
//! must rearm explicitly. Validation, readiness evaluation, arming and
//! cancellation linearize under the device lock with event publications and
//! looper transitions. Wakers move to `WakeBatch` under the lock and are woken
//! or dropped only after unlock, including inert returns, errors and guard
//! destruction; a waker may run before `arm_call_poll` returns, so prefer weak
//! captures to avoid device/task reference cycles.

use std::collections::HashMap;
use std::sync::Arc;
use std::task::Waker;

use super::call_wait::WakeBatch;
use super::{
    call_readable_member, call_readable_parts, connection_readable, BinderDevice, BinderError,
    BinderResult, ConnectionHandle, DeviceId, State, ThreadHandle, ThreadRecord,
};

const POLL_IN: u16 = 1;

/// Poll target for the controlled Binder call queues.
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum CallPollTarget {
    Member(ThreadHandle),
    Connection(ConnectionHandle),
}

impl CallPollTarget {
    fn connection(self) -> ConnectionHandle {
        match self {
            Self::Member(thread) => thread.connection(),
            Self::Connection(connection) => connection,
        }
    }
}

/// One-shot poll-readiness subscription. Dropping it cancels silently if the
/// wake has not been detached; an already detached wake still runs.
pub struct CallPollWait {
    device: Arc<BinderDevice>,
    target: CallPollTarget,
    token: u64,
}

impl Drop for CallPollWait {
    fn drop(&mut self) {
        let waker = {
            let mut state = self.device.state.lock().unwrap();
            state.cancel_call_poll(self.target, self.token)
        };
        drop(waker);
    }
}

#[derive(Default)]
pub(super) struct Polls {
    connection: HashMap<u64, Waker>,
    members: HashMap<ThreadHandle, HashMap<u64, Waker>>,
}

impl Polls {
    fn insert(&mut self, target: CallPollTarget, token: u64, waker: Waker) {
        match target {
            CallPollTarget::Member(thread) => {
                self.members.entry(thread).or_default().insert(token, waker);
            }
            CallPollTarget::Connection(_) => {
                self.connection.insert(token, waker);
            }
        }
    }

    fn remove(&mut self, target: CallPollTarget, token: u64) -> Option<Waker> {
        match target {
            CallPollTarget::Member(thread) => {
                let polls = self.members.get_mut(&thread)?;
                let waker = polls.remove(&token)?;
                if polls.is_empty() {
                    self.members.remove(&thread);
                }
                Some(waker)
            }
            CallPollTarget::Connection(_) => self.connection.remove(&token),
        }
    }

    pub(super) fn is_empty(&self) -> bool {
        self.connection.is_empty() && self.members.is_empty()
    }

    pub(super) fn take_connection(&mut self, wakes: &mut WakeBatch) {
        for (_, waker) in self.connection.drain() {
            wakes.push(waker);
        }
    }

    pub(super) fn take_member(&mut self, thread: ThreadHandle, wakes: &mut WakeBatch) {
        if let Some(polls) = self.members.remove(&thread) {
            for (_, waker) in polls {
                wakes.push(waker);
            }
        }
    }

    /// A thread-local event makes the exact member and its connection readable.
    pub(super) fn wake_member_readable(&mut self, thread: ThreadHandle, wakes: &mut WakeBatch) {
        self.take_member(thread, wakes);
        if !self.connection.is_empty() {
            self.take_connection(wakes);
        }
    }

    /// Successful connection close wakes every outstanding subscription there.
    pub(super) fn take_all(&mut self, wakes: &mut WakeBatch) {
        self.take_connection(wakes);
        for (_, polls) in self.members.drain() {
            for (_, waker) in polls {
                wakes.push(waker);
            }
        }
    }

    /// Wake only targets readable after an incoming publication. Readable
    /// member subscriptions already prove connection readiness.
    pub(super) fn wake_readable(
        &mut self,
        threads: &HashMap<i32, ThreadRecord>,
        incoming_empty: bool,
        wakes: &mut WakeBatch,
    ) {
        let mut member_readable = false;
        if !self.members.is_empty() {
            for (_, polls) in self.members.extract_if(|handle, _| {
                threads
                    .get(&handle.tid)
                    .filter(|member| member.matches(*handle))
                    .is_some_and(|member| call_readable_parts(member, incoming_empty))
            }) {
                member_readable = true;
                for (_, waker) in polls {
                    wakes.push(waker);
                }
            }
        }
        if !self.connection.is_empty()
            && (member_readable || connection_readable(threads, incoming_empty))
        {
            self.take_connection(wakes);
        }
    }

    #[cfg(test)]
    fn counts(&self) -> (usize, usize) {
        (
            self.connection.len(),
            self.members.values().map(HashMap::len).sum(),
        )
    }
}

fn poll_ready(
    state: &State,
    device: DeviceId,
    target: CallPollTarget,
    interested: bool,
) -> BinderResult<bool> {
    let connection = target.connection();
    if connection.device() != device {
        return Err(BinderError::PermissionDenied);
    }
    let record = state.connection(connection.generation())?;
    match target {
        CallPollTarget::Member(thread) => {
            let member = record.exact_member(thread)?;
            Ok(interested && call_readable_member(record, member))
        }
        CallPollTarget::Connection(_) => {
            Ok(interested && connection_readable(&record.threads, record.incoming.is_empty()))
        }
    }
}

impl State {
    fn cancel_call_poll(&mut self, target: CallPollTarget, token: u64) -> Option<Waker> {
        let connection = target.connection();
        self.connections
            .get_mut(&connection.generation())?
            .call_polls
            .remove(target, token)
    }
}

impl BinderDevice {
    /// Non-consuming poll readiness check for call queues. Validates the target
    /// even without read interest (foreign device/closed connection `EPERM`,
    /// stale/missing member `EINVAL`) and returns `events & 1` (`POLLIN`) when
    /// readable, otherwise `0`.
    pub fn poll_calls(&self, target: CallPollTarget, events: u16) -> BinderResult<u16> {
        let state = self.state.lock().unwrap();
        let interested = events & POLL_IN != 0;
        let readable = poll_ready(&state, self.id, target, interested)?;
        Ok(if readable { events & POLL_IN } else { 0 })
    }

    /// Validates `target` and arms one independent one-shot subscription when
    /// `events` has read interest and the target is not already readable.
    /// Otherwise returns `Ok(None)` and drops the waker unlocked without
    /// waking. Validation and generation exhaustion leave state unchanged; a
    /// wake may run before this returns, so prefer weak captures in wakers.
    pub fn arm_call_poll(
        self: &Arc<Self>,
        target: CallPollTarget,
        events: u16,
        waker: Waker,
    ) -> BinderResult<Option<CallPollWait>> {
        let mut state = self.state.lock().unwrap();
        let interested = events & POLL_IN != 0;
        let readable = poll_ready(&state, self.id, target, interested)?;
        if !interested || readable {
            return Ok(None);
        }
        let token = state
            .next_poll_generation
            .checked_add(1)
            .ok_or(BinderError::Overflow)?;
        state.next_poll_generation = token;
        let connection = target.connection();
        let record = state
            .connections
            .get_mut(&connection.generation())
            .expect("validated poll connection is live");
        record.call_polls.insert(target, token, waker);
        Ok(Some(CallPollWait {
            device: Arc::clone(self),
            target,
            token,
        }))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::binder::{NodeNotificationKind, ProcessIdentity, ThreadIdentity};
    use std::sync::atomic::{AtomicUsize, Ordering};

    struct CountWake(Arc<AtomicUsize>);

    impl std::task::Wake for CountWake {
        fn wake(self: Arc<Self>) {
            self.0.fetch_add(1, Ordering::SeqCst);
        }

        fn wake_by_ref(self: &Arc<Self>) {
            self.0.fetch_add(1, Ordering::SeqCst);
        }
    }

    fn counter_waker() -> (Arc<AtomicUsize>, Waker) {
        let count = Arc::new(AtomicUsize::new(0));
        let waker = Waker::from(Arc::new(CountWake(Arc::clone(&count))));
        (count, waker)
    }

    #[test]
    fn last_valid_poll_token_then_exhaustion_keeps_first_registration_armed() {
        let device = Arc::new(BinderDevice::new(0x3f).unwrap());
        let owner = ProcessIdentity::new(100, 1).unwrap();
        let identity = ThreadIdentity::new(1, 1, owner).unwrap();
        let connection = device.open_connection(owner).unwrap();
        let thread = device.bind_thread(connection, identity).unwrap();
        device.enter_looper(thread).unwrap();
        device.state.lock().unwrap().next_poll_generation = u64::MAX - 1;

        let (member_count, member_waker) = counter_waker();
        let member_guard = device
            .arm_call_poll(CallPollTarget::Member(thread), POLL_IN, member_waker)
            .unwrap()
            .expect("last token arms a non-readable member");
        assert_eq!(member_count.load(Ordering::SeqCst), 0);
        let (connection_count, connection_waker) = counter_waker();
        assert!(matches!(
            device.arm_call_poll(
                CallPollTarget::Connection(connection),
                POLL_IN,
                connection_waker
            ),
            Err(BinderError::Overflow)
        ));
        assert_eq!(connection_count.load(Ordering::SeqCst), 0);
        {
            let state = device.state.lock().unwrap();
            assert_eq!(state.next_poll_generation, u64::MAX);
            let record = &state.connections[&connection.generation()];
            assert_eq!(record.call_polls.counts(), (0, 1));
        }

        device.exit_thread(connection, identity).unwrap();
        assert_eq!(member_count.load(Ordering::SeqCst), 1);
        drop(member_guard);
        assert_eq!(member_count.load(Ordering::SeqCst), 1);
        assert!(matches!(
            device.poll_calls(CallPollTarget::Member(thread), POLL_IN),
            Err(BinderError::Invalid)
        ));
        let (_stale_count, stale_waker) = counter_waker();
        assert!(matches!(
            device.arm_call_poll(CallPollTarget::Member(thread), 0, stale_waker),
            Err(BinderError::Invalid)
        ));
    }

    #[test]
    fn close_preflight_overflow_retains_polls_and_close_wakes_them() {
        let device = Arc::new(BinderDevice::new(0x3f).unwrap());
        let manager_owner = ProcessIdentity::new(400, 1).unwrap();
        let manager_connection = device.open_connection(manager_owner).unwrap();
        device
            .register_context_manager(manager_connection, manager_owner, 1000)
            .unwrap();
        let receiver = device
            .bind_thread(
                manager_connection,
                ThreadIdentity::new(1, 1, manager_owner).unwrap(),
            )
            .unwrap();
        device.enter_looper(receiver).unwrap();

        let other_owner = device
            .open_connection(ProcessIdentity::new(500, 1).unwrap())
            .unwrap();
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

        let (member_count, member_waker) = counter_waker();
        let member_guard = device
            .arm_call_poll(CallPollTarget::Member(receiver), POLL_IN, member_waker)
            .unwrap()
            .expect("member not readable");
        let (connection_count, connection_waker) = counter_waker();
        let connection_guard = device
            .arm_call_poll(
                CallPollTarget::Connection(manager_connection),
                POLL_IN,
                connection_waker,
            )
            .unwrap()
            .expect("connection not readable");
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
        assert_eq!(member_count.load(Ordering::SeqCst), 0);
        assert_eq!(connection_count.load(Ordering::SeqCst), 0);
        assert!(device.connection_info(manager_connection).is_ok());
        assert!(device.thread_info(receiver).is_ok());
        {
            let state = device.state.lock().unwrap();
            let record = &state.connections[&manager_connection.generation()];
            assert_eq!(record.call_polls.counts(), (1, 1));
        }

        device
            .state
            .lock()
            .unwrap()
            .objects
            .set_notification_sequence(0);
        device.close_connection(manager_connection).unwrap();
        assert_eq!(member_count.load(Ordering::SeqCst), 1);
        assert_eq!(connection_count.load(Ordering::SeqCst), 1);
        drop(member_guard);
        drop(connection_guard);
        assert_eq!(member_count.load(Ordering::SeqCst), 1);
        assert_eq!(connection_count.load(Ordering::SeqCst), 1);
        assert!(matches!(
            device.poll_calls(CallPollTarget::Member(receiver), POLL_IN),
            Err(BinderError::PermissionDenied)
        ));
    }
}
