//! Controlled Rust task dispatch for one kernel session.
//!
//! Dispatch state lives under the existing `ExitCoordinator` mutex and shares
//! that lock with the group/task lifetime graph. The lock is released before
//! pinning the memory lifetime or running the CPU callback.

use super::{ExitCoordinator, TaskKey};
pub(crate) mod idle;
pub(crate) mod mm_pause;
pub(crate) mod priority;
pub(crate) mod service;
use crate::mm_lifetime::MemoryLifetime;
use crate::resident::execution::{
    InterruptReason, InterruptReceipt, InterruptSet, RunBook, RunTicket,
};
use crate::scheduler::{ReadyQueue, ReadySpec, ReadyTicket};
use crate::task::{fk_task_identity, Task};
use std::collections::HashMap;
use std::panic::{catch_unwind, resume_unwind, AssertUnwindSafe};
use std::sync::{atomic::Ordering, Arc};

// Match LaneStatus values; only an unqueued READY task can be bound and only
// a WAITING task can be woken from Park.
const TASK_READY: i32 = 0;
const TASK_WAITING: i32 = 2;
// Match FiberTaskStatus.Terminated.
const TASK_TERMINATED: i32 = 4;

fn terminate(task: &Task) {
    task.status.0.store(TASK_TERMINATED, Ordering::Release);
}

/// Outcome requested by the controlled Rust worker callback.
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum Disposition {
    /// Re-admit the task at the tail of the ready queue.
    Requeue,
    /// Release the lane and memory guard while keeping the live task parked.
    Park,
    /// Remove the task from this session's live membership.
    Exit,
}

#[derive(Clone, Copy)]
enum RunOutcome {
    Finished(Disposition),
    Failed,
}

#[derive(Clone, Copy)]
enum Phase {
    Ready(ReadyTicket),
    Running,
    Closing,
    Parked,
}

struct Entry {
    task: Arc<Task>,
    engine: u64,
    mm: Arc<MemoryLifetime>,
    spec: ReadySpec,
    phase: Phase,
    // Task-scoped cooperative hint bits. They follow the entry across Ready,
    // Running and Parked and across lane migration until taken or dropped with
    // the entry on close/terminal retirement.
    pending: InterruptSet,
    // One outstanding host service link: queue ticket and the exact task async
    // operation id that owns the result slot. Cleared once consumed or when
    // terminal cleanup detaches the queue entry.
    service: Option<service::ServiceLink>,
    // Armed one-shot Binder call wait guard for the binder service link above.
    // Dropping it cancels the member wait; cleared with the link on take or
    // terminal cleanup.
    binder_wait: Option<crate::binder::CallWait>,
}

#[derive(Default)]
pub(super) struct DispatchState {
    queue: ReadyQueue,
    // Reverse index from ReadyQueue slot to (TaskKey, ticket generation).
    // The generation is checked against the queue token before resolving.
    slots: Vec<Option<(TaskKey, u64)>>,
    entries: HashMap<TaskKey, Entry>,
    runbook: RunBook,
    pauses: mm_pause::MemoryPauses,
    idle: idle::IdleRegistry,
    priority: priority::PriorityState,
    service: service::ServiceState,
    pi: service::pi::PiState,
}

impl Drop for DispatchState {
    fn drop(&mut self) {
        self.pi.abandon();
        self.service.abandon_deadlines();
        let Self {
            entries,
            idle,
            service,
            ..
        } = self;
        for (_, mut entry) in entries.drain() {
            service::cleanup_service(service, &mut entry);
            terminate(&entry.task);
        }
        idle.offline_all();
    }
}

impl DispatchState {
    pub(super) fn has_pi_waiters(&self) -> bool {
        self.pi.has_waiters()
    }

    fn set_slot_in(slots: &mut Vec<Option<(TaskKey, u64)>>, ticket: ReadyTicket, key: TaskKey) {
        let Ok(index) = usize::try_from(ticket.slot) else {
            return;
        };
        if slots.len() <= index {
            slots.resize(index + 1, None);
        }
        slots[index] = Some((key, ticket.generation));
    }

    fn set_slot(&mut self, ticket: ReadyTicket, key: TaskKey) {
        Self::set_slot_in(&mut self.slots, ticket, key);
    }

    fn clear_slot(&mut self, ticket: ReadyTicket, key: TaskKey) {
        Self::clear_slot_in(&mut self.slots, ticket, key);
    }

    fn clear_slot_in(slots: &mut [Option<(TaskKey, u64)>], ticket: ReadyTicket, key: TaskKey) {
        let Ok(index) = usize::try_from(ticket.slot) else {
            return;
        };
        if let Some(slot) = slots.get_mut(index) {
            if *slot == Some((key, ticket.generation)) {
                *slot = None;
            }
        }
    }

    /// Shared parked admission for external wakes and host completions. On
    /// failure the entry remains parked and no ready token or idle notification
    /// is left behind, including on ready queue generation exhaustion.
    fn wake_parked_entry(&mut self, key: TaskKey, now: i64) -> bool {
        let ticket = {
            let Self {
                queue,
                slots,
                entries,
                ..
            } = self;
            let Some(entry) = entries.get_mut(&key) else {
                return false;
            };
            if !matches!(entry.phase, Phase::Parked)
                || entry.task.status.0.load(Ordering::Acquire) != TASK_WAITING
            {
                return false;
            }
            let Some(ticket) = queue.admit(&entry.task.ready_slot) else {
                return false;
            };
            if !entry.task.status.make_ready() {
                let _ = queue.remove_ticket(ticket);
                return false;
            }
            Self::set_slot_in(slots, ticket, key);
            entry.spec.since = now;
            entry.phase = Phase::Ready(ticket);
            ticket
        };
        self.notify_ready(ticket);
        true
    }

    pub(super) fn remove_task(&mut self, key: TaskKey) {
        let Self {
            queue,
            slots,
            entries,
            priority,
            runbook,
            service,
            ..
        } = self;
        match entries.entry(key) {
            std::collections::hash_map::Entry::Occupied(mut occupied) => {
                let phase = occupied.get().phase;
                priority.remove_node(key);
                match phase {
                    Phase::Ready(ticket) => {
                        let mut entry = occupied.remove();
                        service::cleanup_service(service, &mut entry);
                        let _ = queue.remove_ticket(ticket);
                        Self::clear_slot_in(slots, ticket, key);
                        terminate(&entry.task);
                    }
                    Phase::Parked => {
                        let mut entry = occupied.remove();
                        service::cleanup_service(service, &mut entry);
                        terminate(&entry.task);
                    }
                    Phase::Running | Phase::Closing => {
                        let entry = occupied.get_mut();
                        entry.pending = InterruptSet::default();
                        service::cleanup_service(service, entry);
                        runbook.signal_exit(key.tid, key.epoch);
                        if matches!(phase, Phase::Running) {
                            entry.phase = Phase::Closing;
                        }
                    }
                }
            }
            std::collections::hash_map::Entry::Vacant(_) => {}
        }
    }

    fn notify_ready(&self, ready: ReadyTicket) {
        if let Some((_, spec)) = resolve_ready(self, ready) {
            if spec.allowed != 0 {
                self.idle.notify_allowed(spec.allowed);
            }
        }
    }

    // Resolve a retired running entry in place. Returns true when it was
    // re-admitted or parked. Terminal outcomes are left to the caller's
    // finish_terminal path, which settles PI waits/ownership before removing
    // the priority node and cleans entry and task membership exactly once.
    fn settle_entry(&mut self, key: TaskKey, now: i64, outcome: RunOutcome) -> bool {
        let mut published = None;
        let keep = {
            let Self {
                queue,
                slots,
                entries,
                service,
                ..
            } = self;
            let Some(entry) = entries.get_mut(&key) else {
                return false;
            };
            let terminal = if !matches!(entry.phase, Phase::Running) {
                true
            } else {
                // A provisional Binder link whose guard was never committed
                // is not a pending wait: cancel only that exact operation and
                // preserve the caller's original disposition.
                if service::is_uncommitted_binder(entry) {
                    service::cleanup_service(service, entry);
                }
                // A pending service decides the retirement: an unresolved
                // operation parks the task, while an already published but
                // untaken result requeues it once so the next run can take it.
                let outcome = service::resolve_outcome(entry, outcome);
                match outcome {
                    RunOutcome::Failed => true,
                    RunOutcome::Finished(Disposition::Exit) => true,
                    RunOutcome::Finished(Disposition::Requeue) => {
                        if entry.task.status.make_ready() {
                            match queue.admit(&entry.task.ready_slot) {
                                Some(ready) => {
                                    Self::set_slot_in(slots, ready, key);
                                    entry.spec.since = now;
                                    entry.phase = Phase::Ready(ready);
                                    published = Some(ready);
                                    false
                                }
                                None => true,
                            }
                        } else {
                            true
                        }
                    }
                    RunOutcome::Finished(Disposition::Park) => {
                        if entry.task.status.park() {
                            entry.phase = Phase::Parked;
                            false
                        } else {
                            true
                        }
                    }
                }
            };
            !terminal
        };
        if let Some(ready) = published {
            self.notify_ready(ready);
        }
        keep
    }
}

fn resolve_ready(dispatch: &DispatchState, ticket: ReadyTicket) -> Option<(TaskKey, ReadySpec)> {
    let index = usize::try_from(ticket.slot).ok()?;
    let (key, generation) = *dispatch.slots.get(index)?.as_ref()?;
    if generation != ticket.generation {
        return None;
    }
    let entry = dispatch.entries.get(&key)?;
    if dispatch.pauses.is_paused(&entry.mm) {
        return None;
    }
    match entry.phase {
        Phase::Ready(current)
            if current == ticket && entry.task.status.0.load(Ordering::Acquire) == TASK_READY =>
        {
            Some((key, dispatch.priority.overlay(key, entry.spec)))
        }
        _ => None,
    }
}

// Common completion path for normal callback results, panic unwinds and
// admission failures. Retiring the ticket must succeed before any state of the
// old task is finalized or re-admitted.
fn finalize_run(
    coordinator: &ExitCoordinator,
    key: TaskKey,
    ticket: RunTicket,
    now: i64,
    outcome: RunOutcome,
) {
    let mut state = coordinator.lock();
    let keep = {
        if key.tid != ticket.tid() || key.epoch != ticket.epoch() {
            return;
        }
        let Some(dispatch) = state.dispatch.as_deref_mut() else {
            return;
        };
        if !dispatch.runbook.retire(ticket) {
            return;
        }
        dispatch.settle_entry(key, now, outcome)
    };
    if !keep {
        finish_terminal(&mut state, key);
    }
}

fn finish_terminal(state: &mut crate::exit::State, key: TaskKey) {
    service::pi::settle_task_pi(state, key);
    if let Some(dispatch) = state.dispatch.as_deref_mut() {
        let entry = dispatch.entries.remove(&key);
        if let Some(mut entry) = entry {
            service::cleanup_service(&mut dispatch.service, &mut entry);
            terminate(&entry.task);
        }
        dispatch.priority.remove_node(key);
    }
    state.remove_settled_task_if_epoch(key);
}

impl ExitCoordinator {
    /// Bind one live task identity to a unique engine, memory lifetime and
    /// ready specification. The task must be unqueued, not running or parked,
    /// and unassigned for its whole handle lifetime. A slot registered by the
    /// owned entry requires the exact retained Arc allocation, reuses its
    /// prior registration claim and never rolls that claim back here.
    pub(crate) fn bind_ready(
        &self,
        key: TaskKey,
        task: Arc<Task>,
        engine: u64,
        mm: Arc<MemoryLifetime>,
        spec: ReadySpec,
    ) -> bool {
        if engine == 0 || spec.allowed == 0 {
            return false;
        }
        let task_tid = fk_task_identity(&task, 14);
        if task_tid != key.tid {
            return false;
        }
        let task_tgid = fk_task_identity(&task, 0);
        let task_pid = fk_task_identity(&task, 15);
        let mut state = self.lock();
        let Some(slot) = state.tasks.get(&key.tid) else {
            return false;
        };
        if slot.epoch != key.epoch
            || slot.tgid != task_tgid
            || slot.tgid != task_pid
            || !state.is_live(key)
            || slot
                .task
                .as_ref()
                .is_some_and(|owned| !Arc::ptr_eq(owned, &task))
        {
            return false;
        }
        let claimed_here = slot.task.is_none();
        if task.status.0.load(Ordering::Acquire) != TASK_READY
            || task.ready_slot.load(Ordering::Acquire) != -1
        {
            return false;
        }
        if let Some(dispatch) = state.dispatch.as_deref() {
            if dispatch.entries.contains_key(&key)
                || dispatch
                    .entries
                    .values()
                    .any(|entry| entry.engine == engine)
                || dispatch.runbook.engine_busy(engine)
            {
                return false;
            }
        }
        // Owned registration already claimed the lifetime marker; reuse it
        // and never roll it back if dispatch admission fails below.
        if claimed_here && !task.claim_dispatch_binding() {
            return false;
        }
        let created = state.dispatch.is_none();
        if created {
            state.dispatch = Some(Box::new(DispatchState::default()));
        }
        let admitted = match state.dispatch.as_deref_mut() {
            Some(dispatch) => match dispatch.queue.admit(&task.ready_slot) {
                Some(ticket) => {
                    dispatch.set_slot(ticket, key);
                    dispatch.entries.insert(
                        key,
                        Entry {
                            task: Arc::clone(&task),
                            engine,
                            mm,
                            spec,
                            phase: Phase::Ready(ticket),
                            pending: InterruptSet::default(),
                            service: None,
                            binder_wait: None,
                        },
                    );
                    Some(ticket)
                }
                None => None,
            },
            None => None,
        };
        let Some(ticket) = admitted else {
            if claimed_here {
                task.rollback_dispatch_binding();
            }
            if created {
                state.dispatch = None;
            }
            return false;
        };
        if let Some(dispatch) = state.dispatch.as_deref() {
            dispatch.notify_ready(ticket);
        }
        true
    }

    /// Pick and claim one permitted ready task on `lane`, then run `execute`
    /// outside the session lock with only the task's memory guard pinned.
    /// Returns whether the callback ran.
    pub(crate) fn run_one(
        &self,
        lane: u32,
        now: i64,
        execute: impl FnOnce(RunTicket, &Task) -> Disposition,
    ) -> bool {
        let mut failed_claim = None;
        let prepared = {
            let mut state = self.lock();
            let picked = {
                let Some(dispatch) = state.dispatch.as_deref() else {
                    return false;
                };
                if dispatch.runbook.lane_busy(lane) || dispatch.idle.is_registered(lane) {
                    return false;
                }
                dispatch.queue.pick(lane, now, |ticket| {
                    resolve_ready(dispatch, ticket).map(|(_, spec)| spec)
                })
            };
            let Some(ready) = picked else {
                return false;
            };
            let Some(dispatch) = state.dispatch.as_deref_mut() else {
                return false;
            };
            let Some((key, _)) = resolve_ready(dispatch, ready) else {
                return false;
            };
            let Some(entry) = dispatch.entries.get(&key) else {
                return false;
            };
            let task = Arc::clone(&entry.task);
            let engine = entry.engine;
            let mm = Arc::clone(&entry.mm);
            let Some(ticket) = dispatch.runbook.claim(key.tid, key.epoch, lane, engine) else {
                return false;
            };
            if !dispatch.queue.remove_ticket(ready) {
                let _ = dispatch.runbook.retire(ticket);
                return false;
            }
            dispatch.clear_slot(ready, key);
            if !task.status.claim_ready() {
                failed_claim = Some((key, ticket));
                None
            } else {
                if let Some(entry) = dispatch.entries.get_mut(&key) {
                    entry.phase = Phase::Running;
                }
                Some((key, ticket, task, mm))
            }
        };
        if let Some((key, ticket)) = failed_claim {
            finalize_run(self, key, ticket, now, RunOutcome::Failed);
            return false;
        }
        let Some((key, ticket, task, mm)) = prepared else {
            return false;
        };

        let outcome = {
            let Some(guard) = mm.try_enter() else {
                finalize_run(self, key, ticket, now, RunOutcome::Failed);
                return false;
            };
            let outcome = catch_unwind(AssertUnwindSafe(move || execute(ticket, task.as_ref())));
            drop(guard);
            outcome
        };
        match outcome {
            Ok(disposition) => {
                finalize_run(self, key, ticket, now, RunOutcome::Finished(disposition));
                true
            }
            Err(payload) => {
                finalize_run(self, key, ticket, now, RunOutcome::Failed);
                resume_unwind(payload)
            }
        }
    }

    pub(crate) fn request_interrupt(
        &self,
        ticket: RunTicket,
        reason: InterruptReason,
    ) -> Option<InterruptReceipt> {
        let mut state = self.lock();
        let dispatch = state.dispatch.as_deref_mut()?;
        dispatch.runbook.request_interrupt(ticket, reason)
    }

    /// Coalesce a task-scoped cooperative hint on a live, non-closing entry.
    /// Linearizes under the session mutex with close, wake and claim; never
    /// touches the ready queue, parked wait state or idle doorbells.
    pub(crate) fn request_task_interrupt(&self, key: TaskKey, reason: InterruptReason) -> bool {
        if !reason.is_task_hint() {
            return false;
        }
        let mut state = self.lock();
        if !state.is_live(key) {
            return false;
        }
        let Some(dispatch) = state.dispatch.as_deref_mut() else {
            return false;
        };
        let Some(entry) = dispatch.entries.get_mut(&key) else {
            return false;
        };
        if matches!(entry.phase, Phase::Closing) {
            return false;
        }
        entry.pending.insert(reason);
        true
    }

    /// Union of exact sticky run reasons for a current ticket and the pending
    /// task hints stored on its entry. Stale, foreign and retired tickets
    /// return `None`.
    pub(crate) fn interrupts(&self, ticket: RunTicket) -> Option<InterruptSet> {
        let state = self.lock();
        let dispatch = state.dispatch.as_deref()?;
        let sticky = dispatch.runbook.interrupts(ticket)?;
        let key = TaskKey {
            tid: ticket.tid(),
            epoch: ticket.epoch(),
        };
        let pending = dispatch
            .entries
            .get(&key)
            .map_or(InterruptSet::default(), |entry| entry.pending);
        Some(sticky.union(pending))
    }

    /// Consume only the task-scoped hints when `ticket` is still the exact
    /// current run for its exact task. Exact sticky ticket interrupts are
    /// never cleared, even for the same reason.
    pub(crate) fn take_task_interrupts(&self, ticket: RunTicket) -> Option<InterruptSet> {
        let mut state = self.lock();
        let dispatch = state.dispatch.as_deref_mut()?;
        if !dispatch.runbook.is_current(ticket) {
            return None;
        }
        let key = TaskKey {
            tid: ticket.tid(),
            epoch: ticket.epoch(),
        };
        let entry = dispatch.entries.get_mut(&key)?;
        Some(std::mem::take(&mut entry.pending))
    }

    /// A same-session receipt is unforgeable and was issued only for a current
    /// ticket, so `None` means foreign and `Some(true)` means that exact run
    /// retired. A request can race the final callback exit and become
    /// accepted without the callback ever observing it.
    pub(crate) fn interrupt_retired(&self, receipt: InterruptReceipt) -> Option<bool> {
        let state = self.lock();
        let dispatch = state.dispatch.as_deref()?;
        dispatch.runbook.interrupt_retired(receipt)
    }

    /// Move one parked task back to ready exactly once, resetting its wait age.
    /// External wakes reject while an outstanding service link owns readiness.
    pub(crate) fn wake_parked(&self, key: TaskKey, now: i64) -> bool {
        let mut state = self.lock();
        if !state.is_live(key) {
            return false;
        }
        let Some(dispatch) = state.dispatch.as_deref_mut() else {
            return false;
        };
        if dispatch
            .entries
            .get(&key)
            .is_some_and(|entry| entry.service.is_some())
        {
            return false;
        }
        dispatch.wake_parked_entry(key, now)
    }
}

#[cfg(all(test, not(target_arch = "wasm32")))]
mod routing_tests;

#[cfg(test)]
mod tests {
    use super::*;
    use crate::exit::{
        fk_exit_group_close, fk_exit_group_register, fk_exit_task_close, fk_exit_task_register,
    };
    use crate::mm_lifetime::{fk_mm_lifetime_active, fk_mm_lifetime_close};
    use crate::task::{
        fk_process_write, fk_task_claim_ready, fk_task_set_status, fk_task_status, Process,
    };
    use std::sync::mpsc;
    use std::time::Duration;

    fn spec(allowed: u64, rank: i32, order: i64) -> ReadySpec {
        ReadySpec {
            allowed,
            rank,
            since: 0,
            order,
        }
    }

    fn new_task(tgid: i32, tid: i32) -> Arc<Task> {
        let process = Process::default();
        assert_eq!(fk_process_write(&process, 0, tgid), 0);
        Arc::new(Task::new(&process, tid))
    }

    fn register_group(coord: &ExitCoordinator, tgid: i32) -> u64 {
        let group = fk_exit_group_register(coord, tgid);
        assert_ne!(group, 0);
        group
    }

    fn register_task(coord: &ExitCoordinator, tid: i32, tgid: i32, group: u64) -> TaskKey {
        let epoch = fk_exit_task_register(coord, tid, tgid, group);
        assert_ne!(epoch, 0);
        TaskKey { tid, epoch }
    }

    #[test]
    fn bind_rejects_invalid_identity_lifecycle_and_queued_membership_with_rollback() {
        let coord = ExitCoordinator::default();
        let group = register_group(&coord, 20);
        let key = register_task(&coord, 21, 20, group);
        let task = new_task(20, 21);
        let mm = Arc::new(MemoryLifetime::default());

        assert!(!coord.bind_ready(key, Arc::clone(&task), 0, Arc::clone(&mm), spec(1, 10, 0)));
        assert!(!coord.bind_ready(key, Arc::clone(&task), 5, Arc::clone(&mm), spec(0, 10, 0)));
        assert!(!coord.bind_ready(
            TaskKey {
                tid: 21,
                epoch: key.epoch + 1,
            },
            Arc::clone(&task),
            5,
            Arc::clone(&mm),
            spec(1, 10, 0)
        ));
        assert!(!coord.bind_ready(
            TaskKey {
                tid: 22,
                epoch: key.epoch,
            },
            Arc::clone(&task),
            5,
            Arc::clone(&mm),
            spec(1, 10, 0)
        ));

        let wrong_tid = new_task(20, 99);
        assert!(!coord.bind_ready(key, wrong_tid, 5, Arc::clone(&mm), spec(1, 10, 0)));
        let wrong_group = new_task(30, 21);
        assert!(!coord.bind_ready(key, wrong_group, 5, Arc::clone(&mm), spec(1, 10, 0)));
        let process = Process::default();
        assert_eq!(fk_process_write(&process, 0, 30), 0);
        let stale_pid = Arc::new(Task::new(&process, 21));
        assert_eq!(fk_process_write(&process, 0, 20), 30);
        assert!(!coord.bind_ready(key, stale_pid, 5, Arc::clone(&mm), spec(1, 10, 0)));

        // An already queued task cannot be bound; failure leaves no residue.
        let mut queue = ReadyQueue::default();
        assert!(queue.admit(&task.ready_slot).is_some());
        assert!(!coord.bind_ready(key, Arc::clone(&task), 5, Arc::clone(&mm), spec(1, 10, 0)));
        assert_eq!(fk_task_status(&task), 0);
        drop(queue);
        assert_eq!(task.ready_slot.load(Ordering::Acquire), -1);

        assert!(coord.bind_ready(key, Arc::clone(&task), 5, Arc::clone(&mm), spec(1, 10, 0)));
        assert_eq!(task.ready_slot.load(Ordering::Acquire), 0);
        assert!(!coord.bind_ready(key, Arc::clone(&task), 6, Arc::clone(&mm), spec(1, 10, 0)));
    }

    #[test]
    fn bind_rejects_duplicate_key_engine_running_and_parked_tasks() {
        let coord = ExitCoordinator::default();
        let group = register_group(&coord, 30);
        let key31 = register_task(&coord, 31, 30, group);
        let key32 = register_task(&coord, 32, 30, group);
        let key33 = register_task(&coord, 33, 30, group);
        let task31 = new_task(30, 31);
        let task32 = new_task(30, 32);
        let task33 = new_task(30, 33);
        let mm = Arc::new(MemoryLifetime::default());

        assert!(coord.bind_ready(
            key31,
            Arc::clone(&task31),
            7,
            Arc::clone(&mm),
            spec(1, 10, 0)
        ));
        assert!(!coord.bind_ready(
            key31,
            Arc::clone(&task31),
            8,
            Arc::clone(&mm),
            spec(1, 10, 0)
        ));
        assert!(!coord.bind_ready(
            key32,
            Arc::clone(&task32),
            7,
            Arc::clone(&mm),
            spec(1, 10, 0)
        ));
        assert_eq!(task32.ready_slot.load(Ordering::Acquire), -1);

        assert_eq!(fk_task_claim_ready(&task32), 1);
        assert!(!coord.bind_ready(key32, task32, 8, Arc::clone(&mm), spec(1, 10, 0)));

        fk_task_set_status(&task33, 2);
        assert!(!coord.bind_ready(key33, task33, 8, Arc::clone(&mm), spec(1, 10, 0)));
        assert_eq!(
            fk_exit_group_close(&coord, 30, group),
            3,
            "rejected binds did not remove live task membership"
        );
        assert_eq!(fk_task_status(&task31), 4);
    }

    #[test]
    fn run_one_honors_affinity_tie_order_and_requeues_fifo() {
        let coord = ExitCoordinator::default();
        let group = register_group(&coord, 40);
        let key41 = register_task(&coord, 41, 40, group);
        let key42 = register_task(&coord, 42, 40, group);
        let key43 = register_task(&coord, 43, 40, group);
        let task41 = new_task(40, 41);
        let task42 = new_task(40, 42);
        let task43 = new_task(40, 43);
        let mm = Arc::new(MemoryLifetime::default());
        assert!(coord.bind_ready(
            key41,
            Arc::clone(&task41),
            1,
            Arc::clone(&mm),
            spec(1, 10, 0)
        ));
        assert!(coord.bind_ready(
            key42,
            Arc::clone(&task42),
            2,
            Arc::clone(&mm),
            spec(1, 10, 0)
        ));
        assert!(coord.bind_ready(
            key43,
            Arc::clone(&task43),
            3,
            Arc::clone(&mm),
            spec(1, 10, 0)
        ));

        let mut seen = Vec::new();
        assert!(!coord.run_one(1, 0, |_, _| panic!("lane not allowed")));
        assert!(coord.run_one(0, 0, |ticket, _| {
            seen.push(ticket.tid());
            Disposition::Requeue
        }));
        assert!(coord.run_one(0, 0, |ticket, _| {
            seen.push(ticket.tid());
            Disposition::Requeue
        }));
        assert!(coord.run_one(0, 0, |ticket, _| {
            seen.push(ticket.tid());
            Disposition::Park
        }));
        assert_eq!(seen, vec![41, 42, 43]);
        assert_eq!(fk_task_status(&task43), 2);

        assert!(coord.run_one(0, 0, |ticket, _| {
            seen.push(ticket.tid());
            Disposition::Park
        }));
        assert!(coord.run_one(0, 0, |ticket, _| {
            seen.push(ticket.tid());
            Disposition::Park
        }));
        assert_eq!(seen, vec![41, 42, 43, 41, 42]);
        assert!(!coord.run_one(0, 0, |_, _| panic!("queue empty")));
        assert_eq!(fk_task_status(&task41), 2);
        assert_eq!(fk_task_status(&task42), 2);
    }

    #[test]
    fn requeue_resets_wait_age_using_run_now() {
        let coord = ExitCoordinator::default();
        let group = register_group(&coord, 120);
        let key_a = register_task(&coord, 121, 120, group);
        let task_a = new_task(120, 121);
        let mm = Arc::new(MemoryLifetime::default());
        assert!(coord.bind_ready(key_a, task_a, 1, Arc::clone(&mm), spec(1, 10, 0)));

        assert!(coord.run_one(0, 200, |ticket, _| {
            assert_eq!(ticket.tid(), 121);
            Disposition::Requeue
        }));

        let key_b = register_task(&coord, 122, 120, group);
        let task_b = new_task(120, 122);
        assert!(coord.bind_ready(
            key_b,
            task_b,
            2,
            Arc::clone(&mm),
            ReadySpec {
                allowed: 1,
                rank: 60,
                since: 250,
                order: 0,
            }
        ));
        // With since reset to 200, task A stays rank 10 at 250 instead of
        // aging to 99, so rank 60 task B runs first.
        assert!(coord.run_one(0, 250, |ticket, _| {
            assert_eq!(ticket.tid(), 122);
            Disposition::Park
        }));
    }

    #[test]
    fn park_wakes_once_and_close_cleans_parked_entry() {
        let coord = ExitCoordinator::default();
        let group = register_group(&coord, 50);
        let key = register_task(&coord, 51, 50, group);
        let task = new_task(50, 51);
        let mm = Arc::new(MemoryLifetime::default());
        assert!(coord.bind_ready(key, Arc::clone(&task), 10, Arc::clone(&mm), spec(1, 10, 0)));

        assert!(coord.run_one(0, 0, |ticket, _| {
            assert_eq!(ticket.tid(), 51);
            Disposition::Park
        }));
        assert_eq!(fk_task_status(&task), 2);
        assert_eq!(task.ready_slot.load(Ordering::Acquire), -1);
        assert_eq!(fk_mm_lifetime_active(&mm), 0);
        assert!(coord.wake_parked(key, 5));
        assert_eq!(fk_task_status(&task), 0);
        assert_ne!(task.ready_slot.load(Ordering::Acquire), -1);
        assert!(!coord.wake_parked(key, 5));

        assert!(coord.run_one(0, 0, |_, _| Disposition::Park));
        assert_eq!(fk_task_status(&task), 2);
        assert_eq!(fk_exit_task_close(&coord, 51, key.epoch), 1);
        assert_eq!(fk_task_status(&task), 4);
        assert!(!coord.wake_parked(key, 7));
        assert!(!coord.run_one(0, 0, |_, _| panic!("parked task was closed")));
    }

    #[test]
    fn membership_cleanup_covers_task_group_close_and_group_renewal() {
        let coord = ExitCoordinator::default();
        let group = register_group(&coord, 60);
        let key61 = register_task(&coord, 61, 60, group);
        let key62 = register_task(&coord, 62, 60, group);
        let task61 = new_task(60, 61);
        let task62 = new_task(60, 62);
        let mm = Arc::new(MemoryLifetime::default());
        assert!(coord.bind_ready(key61, task61.clone(), 11, Arc::clone(&mm), spec(1, 10, 0)));
        assert!(coord.bind_ready(key62, task62.clone(), 12, Arc::clone(&mm), spec(1, 10, 0)));

        assert_eq!(fk_exit_task_close(&coord, 61, key61.epoch), 1);
        assert_eq!(task61.ready_slot.load(Ordering::Acquire), -1);
        assert_eq!(fk_task_status(&task61), 4);
        let mut ran = 0;
        assert!(coord.run_one(0, 0, |ticket, _| {
            assert_eq!(ticket.tid(), 62);
            ran += 1;
            Disposition::Park
        }));
        assert_eq!(ran, 1);
        assert_eq!(fk_exit_group_close(&coord, 60, group), 1);
        assert_eq!(fk_task_status(&task62), 4);
        assert_eq!(fk_exit_task_close(&coord, 62, key62.epoch), 0);
        assert_eq!(task62.ready_slot.load(Ordering::Acquire), -1);

        let renewal_group = register_group(&coord, 80);
        let key81 = register_task(&coord, 81, 80, renewal_group);
        let task81 = new_task(80, 81);
        assert!(coord.bind_ready(key81, task81.clone(), 13, Arc::clone(&mm), spec(1, 10, 0)));
        let renewed = fk_exit_group_register(&coord, 80);
        assert_ne!(renewed, renewal_group);
        assert_eq!(task81.ready_slot.load(Ordering::Acquire), -1);
        assert_eq!(fk_task_status(&task81), 4);
        assert!(!coord.run_one(0, 0, |_, _| panic!("renewed member stayed queued")));
        assert_eq!(fk_exit_task_close(&coord, 81, key81.epoch), 0);
        assert_eq!(fk_exit_group_close(&coord, 80, renewed), 0);
    }

    #[test]
    fn exit_disposition_removes_membership_and_terminates() {
        let coord = ExitCoordinator::default();
        let group = register_group(&coord, 70);
        let key = register_task(&coord, 71, 70, group);
        let task = new_task(70, 71);
        let mm = Arc::new(MemoryLifetime::default());
        assert!(coord.bind_ready(key, Arc::clone(&task), 20, Arc::clone(&mm), spec(1, 10, 0)));
        assert!(coord.run_one(0, 0, |ticket, _| {
            assert_eq!(ticket.tid(), 71);
            Disposition::Exit
        }));
        assert_eq!(fk_exit_task_close(&coord, 71, key.epoch), 0);
        assert_eq!(fk_exit_group_close(&coord, 70, group), 0);
        assert!(!coord.run_one(0, 0, |_, _| panic!("exited task requeued")));
        assert_eq!(task.ready_slot.load(Ordering::Acquire), -1);
        assert_eq!(fk_task_status(&task), 4);
    }

    #[test]
    fn concurrent_close_holds_engine_lane_and_cannot_affect_replacement() {
        let coord = Arc::new(ExitCoordinator::default());
        let group = register_group(&coord, 80);
        let key = register_task(&coord, 81, 80, group);
        let task = new_task(80, 81);
        let mm = Arc::new(MemoryLifetime::default());
        assert!(coord.bind_ready(key, Arc::clone(&task), 30, Arc::clone(&mm), spec(1, 10, 0)));

        let (entered_tx, entered_rx) = mpsc::channel();
        let (release_tx, release_rx) = mpsc::channel::<()>();
        std::thread::scope(|scope| {
            let worker_coord = Arc::clone(&coord);
            let worker_mm = Arc::clone(&mm);
            let old_epoch = key.epoch;
            let handle = scope.spawn(move || {
                worker_coord.run_one(0, 0, move |ticket, current| {
                    assert_eq!(ticket.tid(), 81);
                    assert_eq!(ticket.epoch(), old_epoch);
                    assert_eq!(ticket.engine(), 30);
                    assert_eq!(ticket.lane(), 0);
                    assert_eq!(current.status.0.load(Ordering::Acquire), 1);
                    assert_eq!(fk_mm_lifetime_active(&worker_mm), 1);
                    assert!(entered_tx.send(()).is_ok());
                    let _ = release_rx.recv_timeout(Duration::from_secs(5));
                    Disposition::Requeue
                })
            });

            let entered = entered_rx.recv_timeout(Duration::from_secs(5));
            if entered.is_err() {
                let _ = release_tx.send(());
                let _ = handle.join();
                panic!("worker did not enter callback: {entered:?}");
            }
            assert!(!coord.wake_parked(key, 0));
            assert_eq!(fk_exit_task_close(&coord, 81, key.epoch), 1);
            assert_eq!(fk_task_status(&task), 1);
            let replacement = new_task(80, 81);
            let new_key = register_task(&coord, 81, 80, group);
            assert_ne!(new_key, key);
            let new_mm = Arc::new(MemoryLifetime::default());
            assert!(!coord.bind_ready(
                new_key,
                Arc::clone(&replacement),
                30,
                Arc::clone(&new_mm),
                spec(3, 10, 0)
            ));
            assert!(coord.bind_ready(
                new_key,
                Arc::clone(&replacement),
                31,
                Arc::clone(&new_mm),
                spec(3, 10, 0)
            ));
            assert!(coord.run_one(1, 0, |ticket, current| {
                assert_eq!(ticket.tid(), 81);
                assert_eq!(ticket.epoch(), new_key.epoch);
                assert!(!std::ptr::eq(current, task.as_ref()));
                Disposition::Park
            }));
            assert!(coord.wake_parked(new_key, 1));
            // The old callback still owns lane 0 even though the replacement
            // is queued and can run on another lane.
            assert!(!coord.run_one(0, 0, |_, _| panic!("lane 0 ownership overlapped")));

            assert!(release_tx.send(()).is_ok());
            assert!(handle.join().unwrap());

            assert_eq!(fk_mm_lifetime_active(&mm), 0);
            assert_eq!(fk_task_status(&task), 4);
            assert!(coord.run_one(1, 0, |ticket, current| {
                assert_eq!(ticket.epoch(), new_key.epoch);
                assert!(std::ptr::eq(current, replacement.as_ref()));
                Disposition::Park
            }));
            assert_eq!(fk_exit_task_close(&coord, 81, new_key.epoch), 1);
            assert_eq!(fk_task_status(&replacement), 4);
            assert!(!coord.run_one(0, 0, |_, _| panic!("old Requeue leaked")));
            let final_task = new_task(80, 82);
            let final_key = register_task(&coord, 82, 80, group);
            assert!(coord.bind_ready(final_key, final_task, 30, Arc::clone(&mm), spec(1, 10, 0)));
        });
    }

    #[test]
    fn mm_admission_refusal_removes_ghost_membership_without_requeue_or_leak() {
        let coord = ExitCoordinator::default();
        let group = register_group(&coord, 90);
        let closed_key = register_task(&coord, 93, 90, group);
        let closed_task = new_task(90, 93);
        let closed = Arc::new(MemoryLifetime::default());
        assert_eq!(unsafe { fk_mm_lifetime_close(Arc::as_ptr(&closed)) }, 1);
        assert!(coord.bind_ready(
            closed_key,
            Arc::clone(&closed_task),
            41,
            Arc::clone(&closed),
            spec(1, 10, 0)
        ));

        let mut called = false;
        assert!(!coord.run_one(0, 0, |_, _| {
            called = true;
            Disposition::Requeue
        }));
        assert!(!called);
        assert_eq!(closed_task.ready_slot.load(Ordering::Acquire), -1);
        assert_eq!(closed_task.status.0.load(Ordering::Acquire), 4);
        assert_eq!(fk_mm_lifetime_active(&closed), 0);

        // Even with a reset status, another session cannot bind the same Task Arc.
        let other = ExitCoordinator::default();
        let other_group = register_group(&other, 90);
        let other_key = register_task(&other, 93, 90, other_group);
        fk_task_set_status(&closed_task, 0);
        assert!(!other.bind_ready(
            other_key,
            Arc::clone(&closed_task),
            44,
            Arc::new(MemoryLifetime::default()),
            spec(1, 10, 0)
        ));

        // The ghost membership is gone: the same TID re-registers inside the
        // live group and reuses engine 41 without closing the group.
        assert_eq!(fk_exit_task_close(&coord, 93, closed_key.epoch), 0);
        let readmit_key = register_task(&coord, 93, 90, group);
        let readmit_task = new_task(90, 93);
        let mm = Arc::new(MemoryLifetime::default());
        assert!(coord.bind_ready(
            readmit_key,
            readmit_task,
            41,
            Arc::clone(&mm),
            spec(1, 10, 0)
        ));
        assert!(coord.run_one(0, 0, |ticket, _| {
            assert_eq!(ticket.tid(), 93);
            assert_eq!(ticket.engine(), 41);
            Disposition::Park
        }));
        assert!(!coord.run_one(0, 0, |_, _| panic!("refused task requeued")));
        assert_eq!(fk_mm_lifetime_active(&mm), 0);
    }

    #[test]
    fn panic_unwinds_after_guard_and_ticket_release_without_requeue() {
        let coord = ExitCoordinator::default();
        let group = register_group(&coord, 100);
        let key = register_task(&coord, 101, 100, group);
        let task = new_task(100, 101);
        let mm = Arc::new(MemoryLifetime::default());
        assert!(coord.bind_ready(key, Arc::clone(&task), 50, Arc::clone(&mm), spec(1, 10, 0)));

        let panic = catch_unwind(AssertUnwindSafe(|| {
            coord.run_one(0, 0, |_, _| panic!("controlled callback unwind"));
        }));
        assert!(panic.is_err());
        assert_eq!(fk_mm_lifetime_active(&mm), 0);
        assert_eq!(task.ready_slot.load(Ordering::Acquire), -1);
        assert_eq!(task.status.0.load(Ordering::Acquire), 4);
        assert!(!coord.run_one(0, 0, |_, _| panic!("panicked task requeued")));

        let next_key = register_task(&coord, 101, 100, group);
        let next = new_task(100, 101);
        let next_mm = Arc::new(MemoryLifetime::default());
        assert!(coord.bind_ready(next_key, next, 50, next_mm, spec(1, 10, 0)));
        assert!(coord.run_one(0, 0, |ticket, _| {
            assert_eq!(ticket.tid(), 101);
            Disposition::Park
        }));
    }

    #[test]
    fn session_drop_releases_queue_membership_and_terminates() {
        let coord = ExitCoordinator::default();
        let group = register_group(&coord, 110);
        let key = register_task(&coord, 111, 110, group);
        let task = new_task(110, 111);
        let mm = Arc::new(MemoryLifetime::default());
        assert!(coord.bind_ready(key, Arc::clone(&task), 60, mm, spec(1, 10, 0)));
        assert_ne!(task.ready_slot.load(Ordering::Acquire), -1);
        drop(coord);
        assert_eq!(task.ready_slot.load(Ordering::Acquire), -1);
        assert_eq!(fk_task_status(&task), 4);
    }
}

#[cfg(test)]
mod acceptance;
#[cfg(all(test, not(target_arch = "wasm32")))]
mod idle_acceptance;
#[cfg(all(test, not(target_arch = "wasm32")))]
mod interrupt_tests;
#[cfg(all(test, not(target_arch = "wasm32")))]
mod mm_acceptance;

#[cfg(all(test, not(target_arch = "wasm32")))]
mod credit_acceptance;
#[cfg(all(test, not(target_arch = "wasm32")))]
mod page_acceptance;
#[cfg(all(test, not(target_arch = "wasm32")))]
mod service_acceptance;
#[cfg(all(test, not(target_arch = "wasm32")))]
mod service_races;

#[cfg(all(test, not(target_arch = "wasm32")))]
mod binder_acceptance;
#[cfg(all(test, not(target_arch = "wasm32")))]
mod binder_races;

#[cfg(all(test, not(target_arch = "wasm32")))]
mod priority_acceptance;

#[cfg(all(test, not(target_arch = "wasm32")))]
mod priority_races;

#[cfg(all(test, not(target_arch = "wasm32")))]
mod binder_priority_acceptance;

#[cfg(all(test, not(target_arch = "wasm32")))]
mod binder_priority_races;

#[cfg(all(test, not(target_arch = "wasm32")))]
mod pi_acceptance;

#[cfg(all(test, not(target_arch = "wasm32")))]
mod pi_races;

#[cfg(all(test, not(target_arch = "wasm32")))]
mod deadline_acceptance;

#[cfg(all(test, not(target_arch = "wasm32")))]
mod deadline_races;

#[cfg(all(test, not(target_arch = "wasm32")))]
mod private_futex_acceptance;

#[cfg(all(test, not(target_arch = "wasm32")))]
mod private_futex_races;

#[cfg(all(test, not(target_arch = "wasm32")))]
mod private_requeue_acceptance;

#[cfg(all(test, not(target_arch = "wasm32")))]
mod private_requeue_races;

#[cfg(all(test, not(target_arch = "wasm32")))]
mod private_wake_op_acceptance;

#[cfg(all(test, not(target_arch = "wasm32")))]
mod private_wake_op_races;
