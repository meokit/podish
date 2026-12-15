//! Controlled Binder call readiness handoff and looper spawn requests (B36b12-14).
//!
//! Mirrors `BinderDeviceInode.CanRead`, `CanTakeIncoming`, `EnqueueIncoming`
//! and `ReadMessages` spawn-request gating for the synchronous call queues.
//! Armed waits live on the exact member record behind the existing device
//! mutex; eligible process waiters are indexed per connection so sends avoid
//! scanning nonwaiting threads and broadcasts touch only armed eligible
//! members. Wakers leave the lock before they are called or dropped; a wake
//! may run before `arm_call_wait` returns, so callers should use weak captures
//! in wakers to avoid device/task reference cycles.

use std::sync::Arc;
use std::task::Waker;

use super::{
    call_readable_parts, process_eligible, BinderDevice, BinderError, BinderResult,
    ConnectionRecord, State, ThreadHandle,
};
use crate::exit::dispatch::priority::PriorityDonation;

/// One-shot call-readiness registration. Dropping it cancels silently if the
/// wait is still pending; an already detached wake still runs.
pub struct CallWait {
    device: Arc<BinderDevice>,
    thread: ThreadHandle,
    token: u64,
}

impl Drop for CallWait {
    fn drop(&mut self) {
        let waker = {
            let mut state = self.device.state.lock().unwrap();
            let Some(connection) = state
                .connections
                .get_mut(&self.thread.connection.generation())
            else {
                return;
            };
            let Some(member) = connection
                .threads
                .get_mut(&self.thread.tid)
                .filter(|member| member.matches(self.thread))
            else {
                return;
            };
            if !matches!(
                member.wait.as_ref(),
                Some(wait) if wait.token == self.token
            ) {
                return;
            }
            let wait = member.wait.take().expect("wait token matched");
            connection.eligible_waiters.remove(&self.thread);
            wait.waker
        };
        drop(waker);
    }
}

/// One taken call event plus whether this read requested a fresh looper.
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub struct CallDelivery {
    pub event: super::call::CallEvent,
    pub spawn_looper: bool,
}

pub(super) struct PendingWait {
    token: u64,
    waker: Waker,
}

impl PendingWait {
    pub(super) fn into_waker(self) -> Waker {
        self.waker
    }
}

pub(crate) struct WakeBatch {
    wakers: Vec<Waker>,
    donations: Vec<PriorityDonation>,
}

impl WakeBatch {
    pub(super) fn new() -> Self {
        Self {
            wakers: Vec::new(),
            donations: Vec::new(),
        }
    }

    pub(super) fn push(&mut self, waker: Waker) {
        self.wakers.push(waker);
    }

    pub(super) fn push_donation(&mut self, donation: PriorityDonation) {
        self.donations.push(donation);
    }

    /// Revoke detached donations before waking anyone. Called only after the
    /// device mutex is released and without the coordinator mutex held.
    pub(crate) fn wake(self) {
        let Self { wakers, donations } = self;
        drop(donations);
        for waker in wakers {
            waker.wake();
        }
    }
}

impl ConnectionRecord {
    pub(super) fn take_member_wait(&mut self, thread: ThreadHandle, wakes: &mut WakeBatch) {
        let ConnectionRecord {
            threads,
            eligible_waiters,
            call_polls,
            ..
        } = self;
        let Some(member) = threads
            .get_mut(&thread.tid)
            .filter(|member| member.matches(thread))
        else {
            return;
        };
        if let Some(wait) = member.wait.take() {
            eligible_waiters.remove(&thread);
            wakes.push(wait.into_waker());
        }
        call_polls.take_member(thread, wakes);
    }

    pub(super) fn take_all_waits(&mut self, wakes: &mut WakeBatch) {
        self.eligible_waiters.clear();
        for member in self.threads.values_mut() {
            if let Some(wait) = member.wait.take() {
                wakes.push(wait.into_waker());
            }
        }
        self.call_polls.take_all(wakes);
    }

    pub(super) fn wake_process_waiters(&mut self, wakes: &mut WakeBatch) {
        if !self.eligible_waiters.is_empty() {
            let ConnectionRecord {
                threads,
                eligible_waiters,
                ..
            } = self;
            for waiter in eligible_waiters.drain() {
                let Some(member) = threads
                    .get_mut(&waiter.tid)
                    .filter(|member| member.matches(waiter))
                else {
                    continue;
                };
                if !process_eligible(member) {
                    continue;
                }
                if let Some(wait) = member.wait.take() {
                    wakes.push(wait.into_waker());
                }
            }
        }
        if !self.call_polls.is_empty() {
            let ConnectionRecord {
                threads,
                incoming,
                call_polls,
                ..
            } = self;
            let incoming_empty = incoming.is_empty();
            call_polls.wake_readable(threads, incoming_empty, wakes);
        }
    }

    /// Enter/register can expose already queued incoming work; exit removes
    /// process eligibility while retaining a wait for thread-local events.
    /// Poll subscriptions are independent of armed task waits.
    pub(super) fn looper_changed(&mut self, thread: ThreadHandle, wakes: &mut WakeBatch) {
        let ConnectionRecord {
            threads,
            incoming,
            eligible_waiters,
            call_polls,
            ..
        } = self;
        let Some(member) = threads
            .get_mut(&thread.tid)
            .filter(|member| member.matches(thread))
        else {
            return;
        };
        if !process_eligible(member) {
            eligible_waiters.remove(&thread);
            return;
        }
        if !incoming.is_empty() {
            eligible_waiters.remove(&thread);
            if let Some(wait) = member.wait.take() {
                wakes.push(wait.into_waker());
            }
            call_polls.wake_member_readable(thread, wakes);
        } else if member.wait.is_some() {
            eligible_waiters.insert(thread);
        } else {
            eligible_waiters.remove(&thread);
        }
    }
}

impl BinderDevice {
    /// Arms one one-shot readiness wait for an exact live member. Returns
    /// `Ok(None)` without waking when already readable, `EBUSY` when one is
    /// already armed, and `EPERM`/`EINVAL` for closed/foreign or stale members.
    /// A wake may run before this returns; prefer weak captures in wakers.
    pub fn arm_call_wait(
        self: &Arc<Self>,
        thread: ThreadHandle,
        waker: Waker,
    ) -> BinderResult<Option<CallWait>> {
        if thread.connection.device != self.id {
            return Err(BinderError::PermissionDenied);
        }
        let outcome = {
            let mut state = self.state.lock().unwrap();
            'lock: {
                let State {
                    connections,
                    next_wait_generation,
                    ..
                } = &mut *state;
                let Some(connection) = connections.get_mut(&thread.connection.generation) else {
                    break 'lock Err(BinderError::PermissionDenied);
                };
                let ConnectionRecord {
                    threads,
                    incoming,
                    eligible_waiters,
                    ..
                } = connection;
                let Some(member) = threads
                    .get_mut(&thread.tid)
                    .filter(|member| member.matches(thread))
                else {
                    break 'lock Err(BinderError::Invalid);
                };
                if call_readable_parts(member, incoming.is_empty()) {
                    break 'lock Ok(None);
                }
                if member.wait.is_some() {
                    break 'lock Err(BinderError::Busy);
                }
                let Some(token) = next_wait_generation.checked_add(1) else {
                    break 'lock Err(BinderError::Overflow);
                };
                *next_wait_generation = token;
                member.wait = Some(PendingWait { token, waker });
                if process_eligible(member) {
                    eligible_waiters.insert(thread);
                }
                break 'lock Ok(Some(token));
            }
        };
        match outcome {
            Ok(Some(token)) => Ok(Some(CallWait {
                device: Arc::clone(self),
                thread,
                token,
            })),
            Ok(None) => Ok(None),
            Err(error) => Err(error),
        }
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

    fn counter_waker() -> (Arc<AtomicUsize>, std::task::Waker) {
        let count = Arc::new(AtomicUsize::new(0));
        let waker = std::task::Waker::from(Arc::new(CountWake(Arc::clone(&count))));
        (count, waker)
    }

    #[test]
    fn close_preflight_overflow_retains_wait_then_successful_close_wakes_it() {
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

        let (count, waker) = counter_waker();
        let guard = device
            .arm_call_wait(receiver, waker)
            .unwrap()
            .expect("member is not readable");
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
        assert_eq!(count.load(Ordering::SeqCst), 0);
        let (_duplicate_count, duplicate_waker) = counter_waker();
        assert!(matches!(
            device.arm_call_wait(receiver, duplicate_waker),
            Err(BinderError::Busy)
        ));
        assert!(device.connection_info(manager_connection).is_ok());

        device
            .state
            .lock()
            .unwrap()
            .objects
            .set_notification_sequence(0);
        device.close_connection(manager_connection).unwrap();
        assert_eq!(count.load(Ordering::SeqCst), 1);
        assert_eq!(
            device.call_readable(receiver),
            Err(BinderError::PermissionDenied)
        );
        drop(guard);
        assert_eq!(count.load(Ordering::SeqCst), 1);
    }
}
