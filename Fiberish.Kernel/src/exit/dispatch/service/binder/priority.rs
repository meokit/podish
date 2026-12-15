//! Controlled synchronous Binder priority donation (B34f-h).
//!
//! Lock order is coordinator -> Binder. Controlled send/delivery validate the
//! exact live running ticket under the coordinator mutex, then take the short
//! device mutex while still holding it. The donation context passed into the
//! Binder take operates on that already-locked coordinator state and never
//! reacquires the mutex. A successful controlled send only marks the exact
//! call record authorized; a later controlled take attempts the checked edge
//! token and installs one exact B34b edge immediately before the infallible
//! dequeue, storing the RAII guard in the device call state. Raw replies,
//! thread exits/retirement and closes detach that guard under the Binder mutex
//! and drop it after unlock and before waking. Dropping `DispatchBinder`
//! removes its remaining device donations before releasing its device
//! reference.

use super::{binder_connection_owner, validate_binder_run};
use crate::binder::{BinderDevice, BinderError, BinderTransaction, CallDelivery, ThreadHandle};
use crate::exit::dispatch::priority::BinderDonation;
use crate::exit::ExitCoordinator;
use crate::resident::execution::RunTicket;
use std::sync::Arc;

impl ExitCoordinator {
    /// Controlled synchronous send for one exact live running ticket. Uses the
    /// same device transaction path and errors as `apply_command(Transaction)`
    /// and marks the resulting call record authorized for later donation.
    /// Wakes collected by the device run only after both locks are released.
    pub(crate) fn send_call(
        self: &Arc<Self>,
        device: &Arc<BinderDevice>,
        run: RunTicket,
        thread: ThreadHandle,
        transaction: BinderTransaction,
    ) -> Result<(), i32> {
        let owner = binder_connection_owner(device, run, thread)?;
        let (result, wakes) = {
            let mut state = self.lock();
            validate_binder_run(&mut state, run, owner)?;
            let (outcome, wakes) = device.send_call_authorized(thread, transaction);
            (outcome.map_err(BinderError::errno), wakes)
        };
        wakes.wake();
        result
    }

    /// Controlled call delivery for one exact live running ticket. Shares the
    /// device take with raw delivery and installs one donation edge on actual
    /// delivery of an authorized synchronous transaction. Exhausted edge
    /// tokens return `-75` before any dequeue.
    pub(crate) fn take_call_delivery(
        self: &Arc<Self>,
        device: &Arc<BinderDevice>,
        run: RunTicket,
        thread: ThreadHandle,
        allow_spawn: bool,
    ) -> Result<Option<CallDelivery>, i32> {
        let owner = binder_connection_owner(device, run, thread)?;
        let mut guard = self.lock();
        let key = validate_binder_run(&mut guard, run, owner)?;
        let mut donation = BinderDonation::new(self, &mut guard);
        device
            .take_call_delivery_controlled(thread, allow_spawn, key, &mut donation)
            .map_err(BinderError::errno)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::binder::{
        BinderCommand, BinderError, CallEvent, ConnectionHandle, ProcessIdentity, ThreadIdentity,
    };
    use crate::resident::{DispatchSession, Disposition, ReadySpec};
    use std::sync::atomic::AtomicI64;

    fn spec(rank: i32, order: i64) -> ReadySpec {
        ReadySpec {
            allowed: 1,
            rank,
            since: 0,
            order,
        }
    }

    fn body(code: u32, flags: u32) -> BinderTransaction {
        BinderTransaction {
            handle: 0,
            code,
            flags,
            data_size: 0,
            offsets_size: 0,
            data_address: 0,
            offsets_address: 0,
            buffers_size: None,
        }
    }

    fn bind(
        device: &BinderDevice,
        connection: ConnectionHandle,
        owner: ProcessIdentity,
        run: RunTicket,
    ) -> ThreadHandle {
        device
            .bind_thread(
                connection,
                ThreadIdentity::new(run.tid(), run.epoch(), owner).unwrap(),
            )
            .unwrap()
    }

    #[test]
    fn exhausted_donation_token_leaves_delivery_untouched_then_retries() {
        let session = DispatchSession::default();
        let clock = Arc::new(AtomicI64::new(0));
        let binder = session.create_binder(0x3f, Arc::clone(&clock)).unwrap();
        let device = binder.device();
        let group = session.create_group(1200).unwrap();
        let owner = group.binder_identity();
        let receiver_conn = device.open_connection(owner).unwrap();
        device
            .register_context_manager(receiver_conn, owner, 42)
            .unwrap();
        device.set_max_threads(receiver_conn, 1).unwrap();
        let sender_conn = device.open_connection(owner).unwrap();

        let receiver_task = group.admit(1202, 2, spec(20, 1)).unwrap();
        let mut receiver_thread = None;
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 0,
                |run| {
                    let thread = bind(device, receiver_conn, owner, run);
                    device.enter_looper(thread).unwrap();
                    receiver_thread = Some(thread);
                    Disposition::Park
                }
            ),
            1
        );
        let receiver_thread = receiver_thread.unwrap();

        let sender_task = group.admit(1201, 1, spec(80, 0)).unwrap();
        let mut sender_thread = None;
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 1,
                |run| {
                    let thread = bind(device, sender_conn, owner, run);
                    sender_thread = Some(thread);
                    assert_eq!(binder.send_call(run, thread, body(7, 0)), Ok(()));
                    Disposition::Park
                }
            ),
            1
        );
        let sender_thread = sender_thread.unwrap();
        assert_eq!(receiver_task.effective_rank(), Some(20));
        assert_eq!(sender_task.effective_rank(), Some(80));

        assert!(receiver_task.wake(2));
        assert!(session.set_priority_edge_token_for_test(u64::MAX));
        let mut called = false;
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 2,
                |run| {
                    called = true;
                    assert_eq!(
                        binder.take_call_delivery(run, receiver_thread, true),
                        Err(-75)
                    );
                    let info = device.thread_info(receiver_thread).unwrap();
                    assert_eq!((info.frame_depth, info.waiting_for_reply), (0, false));
                    assert!(device.call_readable(receiver_thread).unwrap());
                    assert!(
                        !device
                            .connection_info(receiver_conn)
                            .unwrap()
                            .looper_requested
                    );
                    assert_eq!(receiver_task.effective_rank(), Some(20));

                    assert!(session.set_priority_edge_token_for_test(0));
                    let delivery = binder
                        .take_call_delivery(run, receiver_thread, true)
                        .unwrap()
                        .expect("delivery");
                    assert!(delivery.spawn_looper);
                    match delivery.event {
                        CallEvent::Transaction { sender, code, .. } => {
                            assert_eq!((sender, code), (sender_thread, 7));
                        }
                        other => panic!("expected transaction: {other:?}"),
                    }
                    assert_eq!(device.thread_info(receiver_thread).unwrap().frame_depth, 1);
                    assert!(
                        device
                            .connection_info(receiver_conn)
                            .unwrap()
                            .looper_requested
                    );
                    assert_eq!(receiver_task.effective_rank(), Some(80));

                    assert_eq!(
                        device.apply_command(receiver_thread, BinderCommand::Reply(body(9, 1))),
                        Err(BinderError::Unsupported)
                    );
                    assert_eq!(device.thread_info(receiver_thread).unwrap().frame_depth, 1);
                    assert_eq!(receiver_task.effective_rank(), Some(80));

                    device
                        .apply_command(receiver_thread, BinderCommand::Reply(body(9, 0)))
                        .unwrap();
                    assert_eq!(device.thread_info(receiver_thread).unwrap().frame_depth, 0);
                    assert_eq!(receiver_task.effective_rank(), Some(20));
                    assert_eq!(sender_task.effective_rank(), Some(80));
                    Disposition::Exit
                }
            ),
            1
        );
        assert!(called);
    }
}
