//! Controlled ordinary (non-PI) private futex waits over one session-owned
//! `WaitQueue<TaskKey>`.
//!
//! A wait binds the live group epoch and full aligned address to one exact
//! task async operation. The queue stores only the exact `TaskKey`; the shared
//! operation id also names the optional single wheel timer and remains the
//! wait's identity across requeues, so the dispatch entry keeps one
//! `ServiceLinkTicket::Futex` link without extra per-waiter state. Only the
//! wait read callback runs outside the lock and without a provisional
//! operation; requeue comparisons are atomic loads inside the coordinator
//! lock. Wake, requeue, interrupt, expiry and cleanup remove the opposite
//! registration under the same lock before publishing a result, so exactly
//! one wins; only the woken subset loses timers.

use super::super::Entry;
use super::{
    publish_and_wake, running_entry, submit_link, ServiceLinkTicket, ServiceState, BUSY, INVALID,
};
use crate::exit::{ExitCoordinator, State, TaskKey};
use crate::futex::{Key, WakeOp};
use crate::resident::execution::RunTicket;
use crate::task::fk_task_async_take;
use std::sync::atomic::{AtomicU32, Ordering};

const OVERFLOW: i32 = -75;
const FAULT: i32 = -14;
const AGAIN: i32 = -11;
const INTERRUPTED: i32 = -4;
pub(super) const TIMED_OUT: i32 = -110;
const RESULT_OK: i64 = 0;
const RESULT_INTERRUPTED: i64 = INTERRUPTED as i64;

/// Outcome of one controlled private futex compare-and-wait attempt.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum FutexWait {
    /// The word matched but the session-wide wait epoch advanced before
    /// enrollment. Re-read and retry; no wait or task state changed. Any
    /// positive valid wake, or requeue with positive `moves` to a distinct key
    /// in this session (even an empty source), advances that epoch, including
    /// on another address or with no match, so this retry is conservative.
    Retry,
    /// Enrolled in the private futex queue. Return `Disposition::Park` and
    /// consume the result with `DispatchSession::take_futex_result`.
    Waiting(FutexWaitTicket),
}

/// Opaque, globally unique pending private futex wait ticket. Its id is the
/// task's global async operation, so stale, foreign and unrelated-session
/// handles never alias a live wait and repeated requeues keep the ticket.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct FutexWaitTicket(pub(super) i64);

/// Internal argument bundle for one controlled private futex compare-and-wait.
pub(crate) struct WaitArgs {
    pub(crate) tgid: i32,
    pub(crate) group_epoch: u64,
    pub(crate) run: RunTicket,
    pub(crate) address: u64,
    pub(crate) expected: u32,
    pub(crate) mask: u32,
    pub(crate) deadline: Option<i64>,
}

/// Internal argument bundle for one controlled private futex requeue.
pub(crate) struct RequeueArgs<'a> {
    pub(crate) tgid: i32,
    pub(crate) group_epoch: u64,
    pub(crate) source: u64,
    pub(crate) target: u64,
    pub(crate) wake: i32,
    pub(crate) moves: i32,
    pub(crate) compare: Option<(&'a AtomicU32, u32)>,
    pub(crate) now: i64,
}

/// Internal argument bundle for one controlled private futex wake-op.
pub(crate) struct WakeOpArgs<'a> {
    pub(crate) tgid: i32,
    pub(crate) group_epoch: u64,
    pub(crate) source: u64,
    pub(crate) target: u64,
    pub(crate) first: i32,
    pub(crate) second: i32,
    pub(crate) update: (&'a AtomicU32, u32),
    pub(crate) now: i64,
}

fn task_in_group(state: &State, tgid: i32, group_epoch: u64, key: TaskKey) -> bool {
    state
        .groups
        .get(&tgid)
        .is_some_and(|group| group.epoch == group_epoch && group.members.contains(&key.tid))
        && state
            .tasks
            .get(&key.tid)
            .is_some_and(|task| task.tgid == tgid && task.epoch == key.epoch)
}

fn group_live(state: &State, tgid: i32, group_epoch: u64) -> bool {
    state
        .groups
        .get(&tgid)
        .is_some_and(|group| group.epoch == group_epoch)
}

fn validate_wait<'a>(
    state: &'a mut State,
    args: &WaitArgs,
) -> Result<(TaskKey, &'a mut Entry, &'a mut ServiceState), i32> {
    let key = TaskKey {
        tid: args.run.tid(),
        epoch: args.run.epoch(),
    };
    if !task_in_group(state, args.tgid, args.group_epoch, key) {
        return Err(INVALID);
    }
    let dispatch = state.dispatch.as_deref_mut().ok_or(INVALID)?;
    let (entry, service) = running_entry(dispatch, key, args.run).ok_or(INVALID)?;
    if entry.service.is_some() {
        return Err(BUSY);
    }
    Ok((key, entry, service))
}

fn finish_wait(
    state: &mut State,
    args: &WaitArgs,
    epoch: u64,
    value: Option<u32>,
) -> Result<FutexWait, i32> {
    let (key, entry, service) = validate_wait(state, args)?;
    let Some(word) = value else {
        return Err(FAULT);
    };
    if word != args.expected {
        return Err(AGAIN);
    }
    if service.futexes.epoch() != epoch {
        return Ok(FutexWait::Retry);
    }
    if args
        .deadline
        .is_some_and(|deadline| deadline <= service.deadlines.now())
    {
        return Err(TIMED_OUT);
    }
    let futex_key = Key::private(args.group_epoch, args.address);
    let ticket = submit_link(
        entry,
        |operation| {
            let ticket = FutexWaitTicket(operation);
            if !service
                .futexes
                .insert_masked(futex_key, operation, args.mask, key)
            {
                return Err(BUSY);
            }
            if let Some(deadline) = args.deadline {
                if !service.deadlines.insert(operation, deadline, key) {
                    let _ = service.futexes.remove(futex_key, operation);
                    return Err(BUSY);
                }
            }
            Ok(ticket)
        },
        ServiceLinkTicket::Futex,
    )?;
    Ok(FutexWait::Waiting(ticket))
}

/// Remove the timers of one woken batch in a single deadline mutation, then
/// publish `Ok(())` for each woken task. Caller holds the coordinator lock.
fn publish_woken(state: &mut State, woken: Vec<(i64, TaskKey)>, now: i64) {
    state
        .dispatch
        .as_deref_mut()
        .expect("woken batch requires dispatch")
        .service
        .deadlines
        .remove_timers(&woken);
    for (operation, key) in woken {
        publish_and_wake(state, key, operation, RESULT_OK, now);
    }
}

impl ExitCoordinator {
    pub(crate) fn wait_private_futex(
        &self,
        args: WaitArgs,
        read: impl FnOnce() -> Option<u32>,
    ) -> Result<FutexWait, i32> {
        if args.address & 3 != 0 || args.mask == 0 {
            return Err(INVALID);
        }
        let epoch = {
            let mut state = self.lock();
            let (_, _, service) = validate_wait(&mut state, &args)?;
            service.futexes.epoch()
        };
        let value = read();
        let mut state = self.lock();
        finish_wait(&mut state, &args, epoch, value)
    }

    pub(crate) fn wake_private_futex(
        &self,
        tgid: i32,
        group_epoch: u64,
        address: u64,
        mask: u32,
        count: i32,
        now: i64,
    ) -> Result<usize, i32> {
        if address & 3 != 0 || mask == 0 || count < 0 {
            return Err(INVALID);
        }
        let mut state = self.lock();
        if !group_live(&state, tgid, group_epoch) {
            return Err(INVALID);
        }
        if count == 0 {
            return Ok(0);
        }
        let key = Key::private(group_epoch, address);
        let Some(dispatch) = state.dispatch.as_deref_mut() else {
            return Ok(0);
        };
        let woken = dispatch.service.futexes.wake(key, mask, count);
        let total = woken.len();
        publish_woken(&mut state, woken, now);
        Ok(total)
    }

    pub(crate) fn requeue_private_futex(&self, args: RequeueArgs<'_>) -> Result<usize, i32> {
        if args.source & 3 != 0
            || args.target & 3 != 0
            || args.target == 0
            || args.wake < 0
            || args.moves < 0
        {
            return Err(INVALID);
        }
        let mut state = self.lock();
        if !group_live(&state, args.tgid, args.group_epoch) {
            return Err(INVALID);
        }
        if let Some((word, expected)) = args.compare {
            // Single SeqCst load under the coordinator lock immediately before
            // the queue operation; the caller supplies the stable controlled
            // word and no copy callback or guest pointer runs here.
            if word.load(Ordering::SeqCst) != expected {
                return Err(AGAIN);
            }
        }
        let source = Key::private(args.group_epoch, args.source);
        let target = Key::private(args.group_epoch, args.target);
        let Some(dispatch) = state.dispatch.as_deref_mut() else {
            return Ok(0);
        };
        let batch = dispatch
            .service
            .futexes
            .requeue(source, target, args.wake, args.moves)
            .ok_or(OVERFLOW)?;
        let total = batch.woken.len() + batch.moved;
        publish_woken(&mut state, batch.woken, args.now);
        Ok(total)
    }

    pub(crate) fn wake_op_private_futex(&self, args: WakeOpArgs<'_>) -> Result<usize, i32> {
        if args.source & 3 != 0
            || args.target & 3 != 0
            || args.target == 0
            || args.first < 0
            || args.second < 0
        {
            return Err(INVALID);
        }
        let Some(op) = WakeOp::decode(args.update.1) else {
            return Err(INVALID);
        };
        let mut state = self.lock();
        if !group_live(&state, args.tgid, args.group_epoch) {
            return Err(INVALID);
        }
        // One SeqCst read-modify-write of the caller-supplied stable controlled
        // word for every valid operation, even with no dispatch or waiters.
        let matched = op.apply_atomic(args.update.0);
        let source = Key::private(args.group_epoch, args.source);
        let target = Key::private(args.group_epoch, args.target);
        let Some(dispatch) = state.dispatch.as_deref_mut() else {
            return Ok(0);
        };
        // wake_pair invalidates the session wait epoch exactly once, including
        // zero/zero, false comparison and unchanged words.
        let woken = dispatch.service.futexes.wake_pair(
            source,
            target,
            args.first,
            if matched { args.second } else { 0 },
        );
        let total = woken.len();
        publish_woken(&mut state, woken, args.now);
        Ok(total)
    }

    pub(crate) fn interrupt_futex(&self, ticket: FutexWaitTicket, now: i64) -> bool {
        let mut state = self.lock();
        let key = {
            let Some(dispatch) = state.dispatch.as_deref_mut() else {
                return false;
            };
            let Some(key) = dispatch.service.futexes.remove_operation(ticket.0) else {
                return false;
            };
            dispatch.service.deadlines.remove_pending(ticket.0);
            key
        };
        publish_and_wake(&mut state, key, ticket.0, RESULT_INTERRUPTED, now);
        true
    }

    pub(crate) fn take_futex_result(
        &self,
        run: RunTicket,
    ) -> Option<(FutexWaitTicket, Result<(), i32>)> {
        let key = TaskKey {
            tid: run.tid(),
            epoch: run.epoch(),
        };
        let mut state = self.lock();
        if !state.is_live(key) {
            return None;
        }
        let dispatch = state.dispatch.as_deref_mut()?;
        let (entry, _) = running_entry(dispatch, key, run)?;
        let link = entry.service?;
        let ServiceLinkTicket::Futex(ticket) = link.ticket else {
            return None;
        };
        if ticket.0 != link.operation {
            return None;
        }
        let mut stored = 0i64;
        if fk_task_async_take(&entry.task, link.operation, &mut stored) != 1 {
            return None;
        }
        let result = match stored {
            RESULT_OK => Ok(()),
            RESULT_INTERRUPTED => Err(INTERRUPTED),
            value if value == i64::from(TIMED_OUT) => Err(TIMED_OUT),
            _ => unreachable!("published futex result"),
        };
        entry.service = None;
        Some((ticket, result))
    }
}
