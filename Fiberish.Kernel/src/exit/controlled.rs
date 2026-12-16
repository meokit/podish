//! Public safe driver and capability plumbing for controlled Rust groups.
//! Lifecycle, readiness, execution claims and retirement belong to
//! `exit::dispatch` under the existing `ExitCoordinator` authority. These
//! handles bind capabilities to exact group/task epochs and drive bounded
//! callbacks without owning a second scheduler or state table.
use super::dispatch::service::{PageReadTicket, ServiceTicket};
use super::{ensure_group_locked, ExitCoordinator, TaskKey};
use crate::binder::{
    BinderDevice, BinderResult, BinderTransaction, CallDelivery, ProcessIdentity, ThreadHandle,
};
use crate::exit::dispatch::idle::IdleWait;
use crate::exit::dispatch::mm_pause::{self, MemoryPause};
use crate::exit::dispatch::priority::{self, PriorityDonation};
use crate::exit::dispatch::service::deadline::{
    self, DeadlineResult, DeadlineTicket, DeadlineWait,
};
use crate::exit::dispatch::service::pi::{self, DispatchPiFutex};
use crate::exit::dispatch::service::private_futex::{
    FutexWait, FutexWaitTicket, RequeueArgs, WaitArgs, WakeOpArgs,
};
use crate::exit::dispatch::Disposition;
use crate::exit::{fk_exit_group_close, fk_exit_task_close, fk_exit_task_register};
use crate::mm_lifetime::MemoryLifetime;
use crate::resident::execution::{InterruptReason, InterruptReceipt, InterruptSet, RunTicket};
use crate::scheduler::ReadySpec;
use crate::task::{fk_process_write, Process, Task};
use std::sync::atomic::{AtomicI64, AtomicU32};
use std::sync::{Arc, Weak};

fn create_group_locked(coordinator: &ExitCoordinator, tgid: i32) -> Option<u64> {
    if tgid <= 0 {
        return None;
    }
    let mut state = coordinator.lock();
    if state.groups.contains_key(&tgid) {
        return None;
    }
    ensure_group_locked(&mut state, tgid)
}

/// Controlled Rust dispatch session. The coordinator is the single lifecycle
/// and execution authority; capabilities keep it alive but own no global state.
#[derive(Default)]
pub struct DispatchSession {
    coordinator: Arc<ExitCoordinator>,
}

impl DispatchSession {
    /// Create a Rust-only process group. An already live TGID is rejected.
    pub fn create_group(&self, tgid: i32) -> Option<DispatchGroup> {
        if tgid <= 0 {
            return None;
        }
        let process = Process::default();
        let _ = fk_process_write(&process, 0, tgid);
        let mm = Arc::new(MemoryLifetime::default());
        let epoch = create_group_locked(&self.coordinator, tgid)?;
        Some(DispatchGroup {
            coordinator: Arc::clone(&self.coordinator),
            tgid,
            epoch,
            process,
            mm,
        })
    }

    /// Create a new Binder device bound to this exact coordinator through a
    /// weak reference. `clock` is caller-owned scheduler time in `run_ready`
    /// units, read when a registered call wait notifies rather than at arm.
    pub fn create_binder(&self, minor: u32, clock: Arc<AtomicI64>) -> BinderResult<DispatchBinder> {
        let device = Arc::new(BinderDevice::new(minor)?);
        Ok(DispatchBinder {
            coordinator: Arc::downgrade(&self.coordinator),
            device,
            clock,
        })
    }

    /// Create one controlled PI futex capability naming a distinct Rust-owned
    /// aligned 32-bit lock word. The capability holds this session weakly and
    /// samples `clock` only when publishing a completion.
    pub fn create_pi_futex(&self, clock: Arc<AtomicI64>) -> Option<DispatchPiFutex> {
        pi::create_pi_futex(&self.coordinator, clock)
    }

    #[cfg(test)]
    pub(in crate::exit) fn set_priority_edge_token_for_test(&self, next: u64) -> bool {
        priority::set_next_edge_for_test(&self.coordinator, next)
    }

    /// Register one idle lane wait atomically with readiness and execution
    /// ownership checks. Returns `None` for an invalid or already armed lane,
    /// a lane holding an execution right or a lane with eligible ready work.
    pub fn arm_idle(&self, lane: u32, now: i64) -> Option<IdleWait> {
        super::dispatch::idle::arm(&self.coordinator, lane, now)
    }

    /// Drive bounded executions on one lane until a claim fails, the limit is
    /// reached or no task is eligible. The clock is called outside every lock.
    pub fn run_ready(
        &self,
        lane: u32,
        limit: u32,
        mut now: impl FnMut() -> i64,
        mut execute: impl FnMut(RunTicket) -> Disposition,
    ) -> u32 {
        let mut count = 0;
        while count < limit {
            let timestamp = now();
            let ran = self
                .coordinator
                .run_one(lane, timestamp, |ticket, _task| execute(ticket));
            if !ran {
                break;
            }
            count += 1;
        }
        count
    }

    /// Post a cooperative interrupt against one exact executing right. The
    /// request is accepted while its ticket is current, including a run whose
    /// task has closed and is waiting for its callback to return.
    pub fn request_interrupt(
        &self,
        ticket: RunTicket,
        reason: InterruptReason,
    ) -> Option<InterruptReceipt> {
        self.coordinator.request_interrupt(ticket, reason)
    }

    /// Read the accumulated reasons for one exact current run. Returns the
    /// union of exact sticky run interrupts and the pending task-scoped hints
    /// on the ticket's task entry, including while the task is running.
    /// Stale, foreign, retired and wrong-session tickets return `None`; a
    /// current run with no requests returns an empty set.
    pub fn interrupts(&self, ticket: RunTicket) -> Option<InterruptSet> {
        self.coordinator.interrupts(ticket)
    }

    /// Atomically consume the task-scoped hints for this exact task while
    /// `ticket` is still its exact current run. Stale, foreign, retired and
    /// wrong-session tickets return `None`. A current run consumes and returns
    /// only the coalesced task hints (`Some(empty)` if none); exact sticky
    /// run interrupts on the ticket are never erased, even for the same
    /// reason, and remain visible through `interrupts`.
    ///
    /// Linearization is the single session mutex shared with
    /// `DispatchTask::request_interrupt`, claim, close and retirement. A hint
    /// posted after this take either waits for a later take across
    /// `Requeue`/`Park` and lane migration, or is dropped if the task closes
    /// before it is consumed. Hints never wake a lane, unpark a task, complete
    /// a parked operation or authorize signal payload delivery; callers that
    /// need execution must perform an explicit `wake` and must re-check exact
    /// sticky interrupts separately.
    pub fn take_task_interrupts(&self, ticket: RunTicket) -> Option<InterruptSet> {
        self.coordinator.take_task_interrupts(ticket)
    }

    /// Report whether the run named by a receipt has retired. Receipts are
    /// unforgeable and only issued by this session for a current ticket, so a
    /// stale same-session ticket means its exact run retired. A request can
    /// still race the final callback exit and be accepted without the callback
    /// observing it.
    ///
    /// Retirement proves only that the exact ticket stopped executing; it is
    /// not an acknowledgement of TLB synchronization, signal consumption or a
    /// ban on reentry.
    pub fn interrupt_retired(&self, receipt: InterruptReceipt) -> Option<bool> {
        self.coordinator.interrupt_retired(receipt)
    }

    /// Submit one owned opaque scalar host-service request for this exact
    /// live running ticket. Returns `-22` for a stale, foreign, closing or
    /// non-running ticket, `-16` when the task already owns an outstanding
    /// operation (including an unread result), and `-11` when the bounded
    /// 16-entry queue is saturated. Saturation rolls back the provisional task
    /// operation so the caller can retry.
    pub fn submit_service(&self, run: RunTicket, payload: u64) -> Result<ServiceTicket, i32> {
        self.coordinator.submit_service(run, payload)
    }

    /// Submit like `submit_service`, but when all 16 queued and active slots
    /// are occupied enroll this task as a FIFO wait for credit and return its
    /// unique ticket immediately. The request stays hidden from
    /// `start_service` until a queued cancellation or active completion frees
    /// a slot; promotion fills the queue tail first and never wakes a lane.
    /// The task keeps the same ticket and async operation while waiting, so
    /// repeated submission returns `-16` and external wake stays blocked.
    pub fn submit_service_or_wait(
        &self,
        run: RunTicket,
        payload: u64,
    ) -> Result<ServiceTicket, i32> {
        self.coordinator.submit_service_or_wait(run, payload)
    }

    /// Start the oldest queued host-service request. Multiple active requests
    /// may coexist and complete out of order; total queued plus active is
    /// bounded by the shared queue capacity.
    pub fn start_service(&self) -> Option<(ServiceTicket, u64)> {
        self.coordinator.start_service()
    }

    /// Retire one active host-service ticket and deliver its result to its
    /// task. Returns true only for the first retirement of an active ticket,
    /// including a ticket detached after task close; queued, canceled, stale,
    /// foreign and duplicate tickets return false.
    pub fn complete_service(&self, ticket: ServiceTicket, result: i64, now: i64) -> bool {
        self.coordinator.complete_service(ticket, result, now)
    }

    /// Take the published host-service result exactly once while `run` is the
    /// task's live exact current execution. Stale, foreign, closing and
    /// non-running tickets return `None`.
    pub fn take_service_result(&self, run: RunTicket) -> Option<(ServiceTicket, i64)> {
        self.coordinator.take_service_result(run)
    }

    /// Submit one controlled page read for this exact live running ticket.
    /// The request is an aligned 4096-byte read into the session's single
    /// page queue. Invalid or overflowing arguments return `-22`; an already
    /// pending page read, pending scalar request or unread result in either
    /// direction returns `-16`. Saturation waits inside the queue without a
    /// second service-side wait list.
    pub fn submit_page_read(
        &self,
        run: RunTicket,
        ino: i64,
        offset: i64,
    ) -> Result<PageReadTicket, i32> {
        self.coordinator.submit_page_read(run, ino, offset)
    }

    /// Start one ready page read from the session's queue. The returned ticket
    /// carries the exact request and task operation identity; the caller
    /// completes it later from outside the session lock.
    pub fn start_page_read(&self) -> Option<(PageReadTicket, i64, i64)> {
        self.coordinator.start_page_read()
    }

    /// Complete one active page read with its result and returned bytes.
    /// Positive results require exactly that many bytes; zero or negative
    /// results require no bytes. Wrong lengths, duplicates, stale or foreign
    /// tickets return false without changing state. Completion publishes once
    /// to the task but keeps its byte credit until take or cleanup retires it.
    pub fn complete_page_read(
        &self,
        ticket: PageReadTicket,
        result: i32,
        data: &[u8],
        now: i64,
    ) -> bool {
        self.coordinator
            .complete_page_read(ticket, result, data, now)
    }

    /// Copy and consume a published page-read result exactly once while `run`
    /// is the task's live exact current execution. A too-small output returns
    /// `None` untouched so the caller can retry. EOF and negative errors yield
    /// `Some` without changing output bytes.
    pub fn take_page_read(
        &self,
        run: RunTicket,
        output: &mut [u8],
    ) -> Option<(PageReadTicket, i32)> {
        self.coordinator.take_page_read(run, output)
    }

    /// Arm one deadline wait for this exact live running ticket. `deadline` is
    /// an absolute scheduler timestamp in milliseconds. The session watermark
    /// starts at 0 and is driven explicitly only by `advance_deadlines`;
    /// deadlines at or past the watermark, including negative ones, publish
    /// `Expired` immediately without entering the wheel. Returns `-22` for a
    /// stale, foreign, closing or non-running ticket and `-16` when the task
    /// already owns an outstanding operation or unread result.
    pub fn arm_deadline(&self, run: RunTicket, deadline: i64) -> Result<DeadlineTicket, i32> {
        self.coordinator.arm_deadline(run, deadline)
    }

    /// Consume this task's published deadline result exactly once while `run`
    /// is its live exact current execution. Wrong typed or stale takes are
    /// inert.
    pub fn take_deadline(&self, run: RunTicket) -> Option<(DeadlineTicket, DeadlineResult)> {
        self.coordinator.take_deadline(run)
    }

    /// Cancel one exact pending deadline wait and publish `Cancelled` with the
    /// caller's ready timestamp. Cancellation does not advance the watermark.
    /// Stale, foreign, closed, duplicate and expired tickets return false
    /// without side effects.
    pub fn cancel_deadline(&self, ticket: DeadlineTicket, now: i64) -> bool {
        self.coordinator.cancel_deadline(ticket, now)
    }

    /// Advance the scheduler deadline watermark to `max(previous, now)` and
    /// publish all newly expired waits in deadline then enrollment order using
    /// `now` as their ready timestamp. The watermark starts at 0 and changes
    /// only here; the caller explicitly drives expiry. Backward or repeated
    /// timestamps return zero. Timed private futex waits share this wheel and
    /// watermark: an expired one publishes `Err(-110)` after unlinking its
    /// futex queue entry, and counts toward the returned total.
    pub fn advance_deadlines(&self, now: i64) -> usize {
        self.coordinator.advance_deadlines(now)
    }

    /// Absolute minimum pending deadline in scheduler milliseconds, or `None`
    /// when no unresolved wait is queued. Expired and canceled waits do not
    /// contribute. Timed private futex timers participate in the same minimum.
    pub fn next_deadline(&self) -> Option<i64> {
        self.coordinator.next_deadline()
    }

    /// Register the single separate clock consumer without occupying a worker
    /// lane. Returns `None` while a registration exists; notification is only a
    /// retry hint, and the registration stays occupied after a notification
    /// until the guard is dropped. Drop and rearm to capture the new minimum.
    /// Timed private futex insertions and batch timer removals notify this
    /// consumer when the minimum changes. Final coordinator teardown reports
    /// `Offline`.
    pub fn arm_deadline_wait(&self) -> Option<DeadlineWait> {
        deadline::arm_wait(&self.coordinator)
    }

    /// Interrupt one exact pending private futex wait with `Err(-4)` and
    /// wake its task with ready timestamp `now`. Only a ticket still queued
    /// under its exact session/group/operation is pending, including after any
    /// number of requeues; stale, foreign, already-published and wrong-typed
    /// tickets return false without side effects. The wait queue entry at its
    /// current key and any linked wheel timer are unlinked before publication,
    /// so wake, interrupt, deadline expiry and cleanup cannot both win. `now`
    /// is a ready timestamp only: this never advances the deadline watermark
    /// or session clock.
    pub fn interrupt_futex(&self, ticket: FutexWaitTicket, now: i64) -> bool {
        self.coordinator.interrupt_futex(ticket, now)
    }

    /// Consume the published private futex result exactly once for this exact
    /// live current execution. Wrong-typed, stale, foreign, closing and
    /// non-running takes are inert and leave any other link untouched. A
    /// wake publishes `Ok(())`, an interrupt publishes `Err(-4)` and deadline
    /// expiry publishes `Err(-110)`.
    pub fn take_futex_result(&self, run: RunTicket) -> Option<(FutexWaitTicket, Result<(), i32>)> {
        self.coordinator.take_futex_result(run)
    }
}

/// A process-group capability bound to one exact group epoch. Dropping it does
/// not close the group.
pub struct DispatchGroup {
    coordinator: Arc<ExitCoordinator>,
    tgid: i32,
    epoch: u64,
    process: Process,
    mm: Arc<MemoryLifetime>,
}

impl DispatchGroup {
    /// Register and admit one task into this live group. A failed bind rolls
    /// back only the exact epoch registered for this attempt.
    pub fn admit(&self, tid: i32, engine: u64, spec: ReadySpec) -> Option<DispatchTask> {
        if tid <= 0 {
            return None;
        }
        let task = Arc::new(Task::new(&self.process, tid));
        let epoch = fk_exit_task_register(&self.coordinator, tid, self.tgid, self.epoch);
        if epoch == 0 {
            return None;
        }
        let key = TaskKey { tid, epoch };
        if !self
            .coordinator
            .bind_ready(key, task, engine, Arc::clone(&self.mm), spec)
        {
            let _ = fk_exit_task_close(&self.coordinator, tid, epoch);
            return None;
        }
        Some(DispatchTask {
            coordinator: Arc::downgrade(&self.coordinator),
            key,
        })
    }

    /// Process identity for this exact group epoch. Identity only; it does
    /// not report whether the group or task is still live.
    pub fn binder_identity(&self) -> ProcessIdentity {
        ProcessIdentity::new(self.tgid, self.epoch).expect("live group identity is nonzero")
    }

    /// Compare an aligned private futex word and enroll this exact running
    /// task when it matches `expected`. The key is the exact live group epoch
    /// plus the full 4-byte-aligned address, isolating reused TGIDs and other
    /// sessions.
    ///
    /// Errors in order: invalid/closed group, stale/foreign/closing run,
    /// non-member task, unaligned address or zero mask -> `-22`; occupied
    /// async slot including unread results -> `-16` before `read`. `read`
    /// runs once with no lock and no provisional operation; its captures drop
    /// outside every lock on all paths. After `read`, revalidation returns
    /// stale `-22`, occupied slot `-16`, `None` `-14`, mismatch `-11`. A
    /// matching word whose snapshot of the session-wide wait epoch changed
    /// returns `Retry` with no state change and no automatic retry; every
    /// positive valid wake, or requeue with positive `moves` to a distinct key
    /// in this session (even an empty source), advances that epoch even on
    /// another key or with no match, so other-key activity conservatively
    /// forces `Retry`.
    ///
    /// With a stable epoch, `Some(deadline)` is an absolute timestamp and a
    /// deadline at or before the session watermark returns `-110` without a
    /// wait; `None` registers no timer (an untimed wake or interrupt still
    /// probes the shared wheel by operation but has no timer entry). The
    /// watermark starts at zero and moves only in `advance_deadlines`; wake,
    /// interrupt, requeue and `run_ready` never advance it. Otherwise the task
    /// joins the FIFO queue with one global operation id and optional single
    /// timer, notifying `arm_deadline_wait` when the minimum changes. Pending
    /// waits force `Park`, reject external wake, and force `Requeue` after
    /// early publication unless the result was taken inline.
    pub fn wait_private_futex(
        &self,
        run: RunTicket,
        address: u64,
        expected: u32,
        mask: u32,
        deadline: Option<i64>,
        read: impl FnOnce() -> Option<u32>,
    ) -> Result<FutexWait, i32> {
        self.coordinator.wait_private_futex(
            WaitArgs {
                tgid: self.tgid,
                group_epoch: self.epoch,
                run,
                address,
                expected,
                mask,
                deadline,
            },
            read,
        )
    }

    /// Wake up to `count` oldest waiters in FIFO enrollment order on this
    /// exact live group epoch and 4-byte-aligned address whose mask intersects
    /// `mask`, ignoring ranks. Invalid group, alignment, zero mask or negative
    /// `count` -> `-22`; `count == 0` -> `Ok(0)` without touching state or
    /// epoch. A positive valid wake advances the session-wide wait epoch even
    /// with no matches or waiters, conservatively forcing concurrent
    /// compare-and-waits on other keys to `Retry`, as does a requeue with
    /// positive `moves` to a distinct key (even an empty source).
    ///
    /// Selected waiters' timers are removed first in one deadline batch, then
    /// `Ok(())` is published and the number woken returned. `now` is only the
    /// ready timestamp and never advances the watermark or session clock.
    /// Untimed waits register no timer, though waking still probes the wheel
    /// by operation.
    pub fn wake_private_futex(
        &self,
        address: u64,
        mask: u32,
        count: i32,
        now: i64,
    ) -> Result<usize, i32> {
        self.coordinator
            .wake_private_futex(self.tgid, self.epoch, address, mask, count, now)
    }

    /// Requeue waiters between two 4-byte-aligned addresses of this live group.
    /// Invalid/closed group, unaligned address, zero `target` or negative counts
    /// -> `-22` before `compare`; mismatch -> `-11` even for zero counts or an
    /// empty queue; destination count overflow -> `-75` before any mutation;
    /// errors leave queue, timers and epoch intact. `compare` performs one
    /// `SeqCst` load of the caller-supplied stable controlled word under the
    /// coordinator lock before the queue operation (`None` unconditional).
    ///
    /// Wakes up to `wake` oldest source waiters regardless of mask, then moves
    /// up to `moves` next to target's tail preserving FIFO, masks, deadlines
    /// and tickets; returns woken plus moved. Woken tasks publish `Ok(())` and
    /// lose timers in one batch; moved waits stay parked under the original
    /// ticket. A positive wake or positive distinct-key move request advances
    /// the session wait epoch even with an empty source; same-key move-only and
    /// `(0, 0)` are inert. `now` only stamps ready; no clock/watermark advance.
    pub fn requeue_private_futex(
        &self,
        source: u64,
        target: u64,
        wake: i32,
        moves: i32,
        compare: Option<(&AtomicU32, u32)>,
        now: i64,
    ) -> Result<usize, i32> {
        self.coordinator.requeue_private_futex(RequeueArgs {
            tgid: self.tgid,
            group_epoch: self.epoch,
            source,
            target,
            wake,
            moves,
            compare,
            now,
        })
    }

    /// Atomically apply one encoded `FUTEX_WAKE_OP` transform to the
    /// caller-supplied stable controlled target word and wake matching waiters.
    /// `update` is `(&word, encoded)`; the word must outlive the call. Invalid
    /// or closed group, either address unaligned, zero `target`, negative
    /// `first`/`second` or an invalid encoded operation, comparison or shift
    /// -> `-22` before touching the word, queue, timers or epoch. `source` zero
    /// is allowed.
    ///
    /// Every valid call performs exactly one `SeqCst` read-modify-write on
    /// `word` under the coordinator lock, even with no waiters, zero limits or
    /// no dispatch; the comparison uses the signed pre-update word and selects
    /// the target wake only when true. When dispatch exists the session-wide
    /// wait epoch advances once regardless of wake count, comparison result or
    /// word change. Wakes up to `first` oldest source waiters then, if the
    /// comparison holds, up to `second` oldest target waiters, all masks, FIFO,
    /// with a shared key continuing from the remaining queue; returns the total
    /// actually woken. Selected timers are removed in one deadline batch and
    /// selected tasks publish `Ok(())` with `now` as ready timestamp only.
    pub fn wake_op_private_futex(
        &self,
        source: u64,
        target: u64,
        first: i32,
        second: i32,
        update: (&AtomicU32, u32),
        now: i64,
    ) -> Result<usize, i32> {
        self.coordinator.wake_op_private_futex(WakeOpArgs {
            tgid: self.tgid,
            group_epoch: self.epoch,
            source,
            target,
            first,
            second,
            update,
            now,
        })
    }

    /// Freeze admission for this exact group's memory lifetime. The pause owns
    /// the coordinator until dropped, rejects a stale group or duplicate MM
    /// pause, and records sticky `InterruptReason::Invalidate` on the exact
    /// executing tickets of this MM without waiting for workers.
    pub fn pause_memory(&self) -> Option<MemoryPause> {
        mm_pause::pause(&self.coordinator, self.tgid, self.epoch, &self.mm)
    }

    /// Close this exact group epoch. The first valid close succeeds even when
    /// the group has no task members and invalidates all admitted tasks.
    pub fn close(&self) -> bool {
        fk_exit_group_close(&self.coordinator, self.tgid, self.epoch) >= 0
    }
}

/// A Binder device capability bound to one controlled session through a weak
/// coordinator reference. Dropping it does not close the device or cancel
/// registered waits; task cleanup does. It revokes every remaining priority
/// donation installed by its controlled calls before releasing its device
/// reference.
pub struct DispatchBinder {
    coordinator: Weak<ExitCoordinator>,
    device: Arc<BinderDevice>,
    clock: Arc<AtomicI64>,
}

impl Drop for DispatchBinder {
    fn drop(&mut self) {
        // Take the donation map under the device mutex, then drop every guard
        // outside both the device mutex and coordinator mutex. This must
        // complete before the device Arc field is released so surviving raw
        // device Arcs and CallWait values hold no live donation guards.
        let donations = self.device.take_call_donations();
        drop(donations);
    }
}

impl DispatchBinder {
    /// The Binder device created for this capability.
    pub fn device(&self) -> &Arc<BinderDevice> {
        &self.device
    }

    /// Arm one one-shot Binder call wait for this exact live running ticket.
    /// Returns `Ok(true)` when the member was already readable without arming
    /// or consuming an event, `Ok(false)` when the wait was installed (and may
    /// already have fired), `-22` for a wrong, stale, foreign, closing run or
    /// mismatched thread/group identity, `-1` for a foreign device or closed
    /// connection, `-22` for stale membership, and `-16` for an existing task
    /// operation or competing waiter. Failed validation, readability and arm
    /// leave no provisional operation.
    pub fn wait_call(&self, run: RunTicket, thread: ThreadHandle) -> Result<bool, i32> {
        let Some(coordinator) = self.coordinator.upgrade() else {
            return Err(-22);
        };
        coordinator.wait_call(&self.device, &self.clock, run, thread)
    }

    /// Submit one controlled synchronous Binder transaction for this exact
    /// live running ticket and thread. Uses the same plain zero-body behavior
    /// and errors as `BinderDevice::apply_command(Transaction)` and marks the
    /// resulting call record authorized for priority donation on controlled
    /// delivery. Returns `-22` for invalid/stale/foreign-session run or
    /// member/group mismatch and `-1` for a foreign device or closed
    /// connection. Invalid attempts change no Binder state.
    pub fn send_call(
        &self,
        run: RunTicket,
        thread: ThreadHandle,
        transaction: BinderTransaction,
    ) -> Result<(), i32> {
        let Some(coordinator) = self.coordinator.upgrade() else {
            return Err(-22);
        };
        coordinator.send_call(&self.device, run, thread, transaction)
    }

    /// Take the next call delivery for this exact live running ticket and
    /// thread with the same event, looper, spawn and FIFO rules as
    /// `BinderDevice::take_call_delivery`. A successful take of an authorized
    /// synchronous transaction installs one priority edge from the live
    /// sending task to the receiving task before returning. An exhausted
    /// priority edge token returns `-75` with event, frames and looper spawn
    /// latch unchanged. Validation errors match `wait_call`: `-22` for
    /// invalid/stale/mismatched run or membership, `-1` for a foreign device
    /// or closed connection.
    pub fn take_call_delivery(
        &self,
        run: RunTicket,
        thread: ThreadHandle,
        allow_spawn: bool,
    ) -> Result<Option<CallDelivery>, i32> {
        let Some(coordinator) = self.coordinator.upgrade() else {
            return Err(-22);
        };
        coordinator.take_call_delivery(&self.device, run, thread, allow_spawn)
    }

    /// Consume this device's published retry hint exactly once for `run`.
    /// Returns the original `ThreadHandle` used to arm the wait, including
    /// when its membership has since closed. The caller must recheck
    /// `call_readable` or `take_call_event` and may then rearm.
    pub fn take_call_wake(&self, run: RunTicket) -> Option<ThreadHandle> {
        let coordinator = self.coordinator.upgrade()?;
        coordinator.take_call_wake(self.device.id(), run)
    }
}

/// A task capability bound to one exact task epoch. Dropping it does not close
/// the task. The weak session reference keeps stale handles from retaining the
/// coordinator or unrelated tasks and memory lifetimes after close/teardown.
pub struct DispatchTask {
    coordinator: Weak<ExitCoordinator>,
    key: TaskKey,
}

impl DispatchTask {
    /// Record one coalesced task-scoped cooperative hint for this exact task
    /// epoch. Accepts only `Preempt`, `Debug` and `Signal`; `Exit` and
    /// `Invalidate` require the close and scope protocols. Returns false for
    /// stale, dead, group-closed, closing, unbound and session-gone tasks.
    ///
    /// Linearizes under the session mutex on the task's live entry, so the
    /// hint follows the task across Ready, Running and Parked and across lane
    /// migration until `take_task_interrupts` consumes it or close/terminal
    /// cancellation drops it. Repeated equal requests coalesce. Posting never
    /// allocates, runs callbacks under the lock, mutates the ready queue or
    /// wait state, or wakes any lane (including unrelated lanes); a parked
    /// task retains the hint until an explicit `wake`. A hint is a safe-point
    /// request only: it is not a signal payload and does not authorize
    /// completing a parked operation.
    pub fn request_interrupt(&self, reason: InterruptReason) -> bool {
        let Some(coordinator) = self.coordinator.upgrade() else {
            return false;
        };
        coordinator.request_task_interrupt(self.key, reason)
    }

    /// Add one directed priority inheritance edge from this task to `owner`.
    /// Both endpoints must be distinct live bound members of the same
    /// coordinator; Ready, Running and Parked tasks are accepted. Returns
    /// `None` for self, stale, closing, terminal, foreign or session-gone
    /// endpoints or exhausted edge tokens. Dropping the guard removes exactly
    /// this edge once; dropping never preempts or wakes any lane.
    pub fn donate_priority_to(&self, owner: &DispatchTask) -> Option<PriorityDonation> {
        if !Weak::ptr_eq(&self.coordinator, &owner.coordinator) {
            return None;
        }
        let coordinator = self.coordinator.upgrade()?;
        priority::donate(&coordinator, self.key, owner.key)
    }

    /// Effective priority rank of this live bound task: the maximum of its
    /// original rank and every transitively contributing live donor's original
    /// rank, never including aging. Stale, closing, terminal, unbound and
    /// session-gone tasks return `None`.
    pub fn effective_rank(&self) -> Option<i32> {
        let coordinator = self.coordinator.upgrade()?;
        priority::effective_rank(&coordinator, self.key)
    }

    /// Wake this exact parked task once and append it to the ready queue.
    pub fn wake(&self, now: i64) -> bool {
        let Some(coordinator) = self.coordinator.upgrade() else {
            return false;
        };
        coordinator.wake_parked(self.key, now)
    }

    /// Close this exact task epoch. Returns false for closed, stale, exited or
    /// replaced tasks, and when the owning session is already gone.
    pub fn close(&self) -> bool {
        let Some(coordinator) = self.coordinator.upgrade() else {
            return false;
        };
        fk_exit_task_close(&coordinator, self.key.tid, self.key.epoch) == 1
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::mm_lifetime::fk_mm_lifetime_active;

    fn spec(allowed: u64, rank: i32, since: i64, order: i64) -> ReadySpec {
        ReadySpec {
            allowed,
            rank,
            since,
            order,
        }
    }

    #[test]
    fn failed_admission_rolls_back_its_own_epoch() {
        let session = DispatchSession::default();
        let group = session.create_group(100).unwrap();

        assert!(group.admit(101, 0, spec(1, 10, 0, 0)).is_none());
        assert!(group.admit(102, 1, spec(0, 10, 0, 0)).is_none());
        let first = group.admit(101, 1, spec(1, 10, 0, 0)).unwrap();
        assert!(group.admit(102, 1, spec(1, 10, 0, 1)).is_none());
        let second = group.admit(102, 2, spec(1, 10, 0, 1)).unwrap();

        let mut seen = Vec::new();
        assert_eq!(
            session.run_ready(
                0,
                2,
                || 10,
                |ticket| {
                    seen.push((ticket.tid(), ticket.engine()));
                    assert_ne!(ticket.epoch(), 0);
                    Disposition::Exit
                }
            ),
            2
        );
        seen.sort_unstable();
        assert_eq!(seen, vec![(101, 1), (102, 2)]);
        assert!(!first.close());
        assert!(!second.close());
    }

    #[test]
    fn stale_group_and_task_capabilities_do_not_touch_replacement() {
        let session = DispatchSession::default();
        let empty = session.create_group(250).unwrap();
        assert!(empty.close());
        assert!(!empty.close());

        let group = session.create_group(200).unwrap();
        assert!(session.create_group(200).is_none());
        let old_task = group.admit(201, 7, spec(1, 10, 0, 0)).unwrap();
        let mut old_epoch = 0;
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 1,
                |ticket| {
                    old_epoch = ticket.epoch();
                    assert_eq!(ticket.tid(), 201);
                    assert_eq!(ticket.engine(), 7);
                    Disposition::Park
                }
            ),
            1
        );

        assert!(group.close());
        assert!(!group.close());
        assert!(!old_task.wake(2));
        assert!(!old_task.close());
        assert!(group.admit(202, 8, spec(1, 10, 0, 0)).is_none());

        let replacement_group = session.create_group(200).unwrap();
        assert!(!group.close());
        let replacement = replacement_group.admit(201, 9, spec(1, 10, 0, 0)).unwrap();
        assert!(!old_task.close());
        assert!(!old_task.wake(2));
        assert!(group.admit(201, 10, spec(1, 10, 0, 0)).is_none());

        let mut new_epoch = 0;
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 3,
                |ticket| {
                    assert_eq!(ticket.tid(), 201);
                    assert_eq!(ticket.engine(), 9);
                    new_epoch = ticket.epoch();
                    Disposition::Exit
                }
            ),
            1
        );
        assert_ne!(old_epoch, new_epoch);
        assert!(!replacement.close());
    }

    #[test]
    fn group_tasks_share_memory_lifetime_and_pin_it_during_each_callback() {
        let session = DispatchSession::default();
        let group = session.create_group(300).unwrap();
        let _first = group.admit(301, 1, spec(1, 10, 0, 5)).unwrap();
        let _second = group.admit(302, 2, spec(1, 10, 0, 5)).unwrap();
        assert_eq!(fk_mm_lifetime_active(group.mm.as_ref()), 0);

        let mut seen = Vec::new();
        assert_eq!(
            session.run_ready(
                0,
                2,
                || 10,
                |ticket| {
                    assert_eq!(fk_mm_lifetime_active(group.mm.as_ref()), 1);
                    seen.push(ticket.tid());
                    Disposition::Exit
                }
            ),
            2
        );
        assert_eq!(seen, vec![301, 302]);
        assert_eq!(fk_mm_lifetime_active(group.mm.as_ref()), 0);
    }

    #[test]
    fn run_ready_limits_zero_redispatch_and_wake() {
        let session = DispatchSession::default();
        let group = session.create_group(400).unwrap();
        let task = group.admit(401, 1, spec(1, 10, 0, 5)).unwrap();

        assert_eq!(
            session.run_ready(
                0,
                0,
                || panic!("zero limit must not read the clock"),
                |_| panic!("zero limit must not execute")
            ),
            0
        );

        let mut calls = 0;
        let mut seen = Vec::new();
        assert_eq!(
            session.run_ready(
                0,
                2,
                || 10,
                |ticket| {
                    calls += 1;
                    seen.push(ticket.tid());
                    if calls == 1 {
                        Disposition::Requeue
                    } else {
                        Disposition::Park
                    }
                }
            ),
            2
        );
        assert_eq!(seen, vec![401, 401]);
        assert_eq!(
            session.run_ready(0, 1, || 20, |_| panic!("parked task must not run")),
            0
        );
        assert!(task.wake(30));
        assert!(!task.wake(30));
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 30,
                |ticket| {
                    assert_eq!(ticket.tid(), 401);
                    Disposition::Exit
                }
            ),
            1
        );
        assert!(!task.close());
    }

    #[test]
    fn requeue_is_fifo_among_equal_priority() {
        let session = DispatchSession::default();
        let group = session.create_group(500).unwrap();
        let _first = group.admit(501, 1, spec(1, 10, 0, 5)).unwrap();
        let _second = group.admit(502, 2, spec(1, 10, 0, 5)).unwrap();
        let mut calls = 0;
        let mut seen = Vec::new();
        assert_eq!(
            session.run_ready(
                0,
                2,
                || 10,
                |ticket| {
                    calls += 1;
                    seen.push(ticket.tid());
                    if calls == 1 {
                        Disposition::Requeue
                    } else {
                        Disposition::Park
                    }
                }
            ),
            2
        );
        assert_eq!(seen, vec![501, 502]);
    }

    #[test]
    fn close_posts_exit_and_retains_resources_until_retirement() {
        use std::sync::mpsc;
        use std::time::Duration;

        let session = Arc::new(DispatchSession::default());
        let group = session.create_group(700).unwrap();
        let task = group.admit(701, 11, spec(1, 10, 0, 0)).unwrap();
        let mm = Arc::clone(&group.mm);
        let (ticket_tx, ticket_rx) = mpsc::channel();
        let (release_tx, release_rx) = mpsc::channel::<()>();
        std::thread::scope(|scope| {
            // Own the sender in this closure so a panic disconnects the
            // worker immediately instead of leaving it to time out.
            let release_tx = release_tx;
            let worker_session = Arc::clone(&session);
            let worker_mm = Arc::clone(&mm);
            let worker = scope.spawn(move || {
                worker_session.run_ready(
                    0,
                    1,
                    || 0,
                    |ticket| {
                        ticket_tx.send(ticket).unwrap();
                        match release_rx.recv_timeout(Duration::from_secs(5)) {
                            Ok(()) => {}
                            Err(mpsc::RecvTimeoutError::Timeout) => {
                                panic!("held callback timed out waiting for release")
                            }
                            Err(mpsc::RecvTimeoutError::Disconnected) => return Disposition::Exit,
                        }
                        assert!(worker_session
                            .interrupts(ticket)
                            .unwrap()
                            .contains(InterruptReason::Exit));
                        assert_eq!(fk_mm_lifetime_active(&worker_mm), 1);
                        Disposition::Requeue
                    },
                )
            });

            let ticket = ticket_rx
                .recv_timeout(Duration::from_secs(5))
                .expect("held callback did not start");
            assert_eq!(session.interrupts(ticket), Some(InterruptSet::default()));
            let first = session
                .request_interrupt(ticket, InterruptReason::Preempt)
                .unwrap();
            assert_eq!(first.ticket(), ticket);
            assert_eq!(first.reason(), InterruptReason::Preempt);
            assert_eq!(first.sequence(), 1);
            assert_eq!(session.interrupt_retired(first), Some(false));

            assert!(task.close());
            let set = session.interrupts(ticket).unwrap();
            assert!(set.contains(InterruptReason::Preempt));
            assert!(set.contains(InterruptReason::Exit));
            assert_eq!(fk_mm_lifetime_active(&mm), 1);
            assert_eq!(session.interrupt_retired(first), Some(false));

            // Closing keeps the executing right current until retirement.
            let second = session
                .request_interrupt(ticket, InterruptReason::Debug)
                .unwrap();
            assert_eq!(second.sequence(), 2);
            assert!(session
                .interrupts(ticket)
                .unwrap()
                .contains(InterruptReason::Debug));

            release_tx.send(()).expect("release held callback");
            assert_eq!(worker.join().unwrap(), 1);
            assert_eq!(fk_mm_lifetime_active(&mm), 0);
            assert_eq!(session.interrupts(ticket), None);
            assert_eq!(session.interrupt_retired(first), Some(true));
            assert_eq!(session.interrupt_retired(second), Some(true));
            assert!(session
                .request_interrupt(ticket, InterruptReason::Signal)
                .is_none());
            assert!(!task.close());
        });
    }

    #[test]
    fn close_only_signals_affected_executing_run_while_peer_progresses() {
        use std::sync::mpsc;
        use std::time::Duration;

        let session = Arc::new(DispatchSession::default());
        let group_a = session.create_group(710).unwrap();
        let group_b = session.create_group(720).unwrap();
        let _task_a = group_a.admit(711, 21, spec(1, 10, 0, 0)).unwrap();
        let _task_b = group_b.admit(721, 22, spec(0b10, 10, 0, 0)).unwrap();

        let (ticket_tx, ticket_rx) = mpsc::channel();
        let (release_tx, release_rx) = mpsc::channel::<()>();
        std::thread::scope(|scope| {
            // Own the sender in this closure so a panic disconnects the
            // worker immediately instead of leaving it to time out.
            let release_tx = release_tx;
            let worker_session = Arc::clone(&session);
            let held = scope.spawn(move || {
                worker_session.run_ready(
                    0,
                    1,
                    || 0,
                    |ticket| {
                        ticket_tx.send(ticket).unwrap();
                        match release_rx.recv_timeout(Duration::from_secs(5)) {
                            Ok(()) => {}
                            Err(mpsc::RecvTimeoutError::Timeout) => {
                                panic!("held callback timed out waiting for release")
                            }
                            Err(mpsc::RecvTimeoutError::Disconnected) => return Disposition::Exit,
                        }
                        assert!(worker_session
                            .interrupts(ticket)
                            .unwrap()
                            .contains(InterruptReason::Exit));
                        Disposition::Requeue
                    },
                )
            });
            let ticket_a = ticket_rx
                .recv_timeout(Duration::from_secs(5))
                .expect("held callback did not start");

            let mut receipt_b = None;
            assert_eq!(
                session.run_ready(
                    1,
                    1,
                    || 0,
                    |ticket| {
                        assert_eq!(session.interrupts(ticket), Some(InterruptSet::default()));
                        assert!(group_a.close());
                        assert_eq!(session.interrupts(ticket), Some(InterruptSet::default()));
                        assert!(session
                            .interrupts(ticket_a)
                            .unwrap()
                            .contains(InterruptReason::Exit));
                        receipt_b = session.request_interrupt(ticket, InterruptReason::Signal);
                        Disposition::Park
                    }
                ),
                1
            );
            let receipt_b = receipt_b.expect("peer run accepts interrupt");
            assert_eq!(receipt_b.sequence(), 1);
            assert_eq!(session.interrupt_retired(receipt_b), Some(true));

            release_tx.send(()).expect("release held callback");
            assert_eq!(held.join().unwrap(), 1);
            assert_eq!(session.interrupts(ticket_a), None);
            assert!(group_b.close());
        });
    }

    #[test]
    fn unwind_after_request_retires_once_and_rejects_replay() {
        let session = DispatchSession::default();
        let group = session.create_group(730).unwrap();
        let task = group.admit(731, 31, spec(1, 10, 0, 0)).unwrap();
        let mm = Arc::clone(&group.mm);
        let mut captured = None;
        let panic = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            session.run_ready(
                0,
                1,
                || 0,
                |ticket| {
                    captured = session.request_interrupt(ticket, InterruptReason::Invalidate);
                    assert!(captured.is_some(), "current run accepts request");
                    panic!("controlled callback unwind after request");
                },
            )
        }));
        let payload = panic.expect_err("callback panic must unwind");
        assert_eq!(
            payload.downcast_ref::<&str>(),
            Some(&"controlled callback unwind after request")
        );
        let receipt = captured.expect("request captured before unwind");
        let ticket = receipt.ticket();
        assert_eq!(receipt.sequence(), 1);
        assert_eq!(session.interrupts(ticket), None);
        assert_eq!(session.interrupt_retired(receipt), Some(true));
        assert_eq!(fk_mm_lifetime_active(&mm), 0);
        assert!(!task.close());
        assert!(session
            .request_interrupt(ticket, InterruptReason::Preempt)
            .is_none());

        let replacement = group.admit(731, 31, spec(1, 10, 0, 0)).unwrap();
        let mut new_ticket = None;
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 0,
                |ticket| {
                    assert_eq!(session.interrupts(ticket), Some(InterruptSet::default()));
                    new_ticket = Some(ticket);
                    Disposition::Exit
                }
            ),
            1
        );
        let new_ticket = new_ticket.unwrap();
        assert_ne!(new_ticket.generation(), ticket.generation());
        assert_eq!(session.interrupts(ticket), None);
        assert_eq!(session.interrupts(new_ticket), None);
        assert_eq!(session.interrupt_retired(receipt), Some(true));
        assert!(!replacement.close());
    }

    #[test]
    fn task_handle_does_not_retain_session() {
        let task = {
            let session = DispatchSession::default();
            let group = session.create_group(600).unwrap();
            group.admit(601, 1, spec(1, 10, 0, 0)).unwrap()
        };
        assert!(!task.wake(10));
        assert!(!task.close());
    }
}
