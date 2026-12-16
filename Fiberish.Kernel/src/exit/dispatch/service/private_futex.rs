//! Controlled ordinary (non-PI) private futex waits over one session-owned
//! `WaitQueue<TaskKey>`.
//!
//! A wait binds the live group epoch and full aligned address to one exact
//! task async operation. The queue stores only the exact `TaskKey`; the shared
//! operation id also names the optional single wheel timer, so the dispatch
//! entry keeps one `ServiceLinkTicket::Futex` link without extra per-waiter
//! state. Reads run outside every lock and without a provisional operation.
//! Wake, interrupt, expiry and cleanup remove the opposite registration under
//! the same coordinator lock before publishing a result, so exactly one wins.

use super::super::Entry;
use super::{
    publish_and_wake, running_entry, submit_link, ServiceLinkTicket, ServiceState, BUSY, INVALID,
};
use crate::exit::{ExitCoordinator, State, TaskKey};
use crate::futex::Key;
use crate::resident::execution::RunTicket;
use crate::task::fk_task_async_take;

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
    /// positive valid wake in this session advances that epoch, including on
    /// another address or with no match, so this retry is conservative.
    Retry,
    /// Enrolled in the private futex queue. Return `Disposition::Park` and
    /// consume the result with `DispatchSession::take_futex_result`.
    Waiting(FutexWaitTicket),
}

/// Opaque ticket naming one exact pending controlled private futex wait. It
/// binds the controlled group-epoch/address key and the task's global async
/// operation, so stale, foreign and unrelated-session handles never alias a
/// live wait.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct FutexWaitTicket {
    pub(super) key: Key,
    pub(super) operation: i64,
}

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
            let ticket = FutexWaitTicket {
                key: futex_key,
                operation,
            };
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
        let woken = {
            let Some(dispatch) = state.dispatch.as_deref_mut() else {
                return Ok(0);
            };
            let woken = dispatch.service.futexes.wake(key, mask, count);
            dispatch.service.deadlines.remove_timers(&woken);
            woken
        };
        let total = woken.len();
        for (operation, task_key) in woken {
            publish_and_wake(&mut state, task_key, operation, RESULT_OK, now);
        }
        Ok(total)
    }

    pub(crate) fn interrupt_futex(&self, ticket: FutexWaitTicket, now: i64) -> bool {
        let mut state = self.lock();
        let key = {
            let Some(dispatch) = state.dispatch.as_deref_mut() else {
                return false;
            };
            let Some(key) = dispatch
                .service
                .futexes
                .remove(ticket.key, ticket.operation)
            else {
                return false;
            };
            dispatch.service.deadlines.remove_pending(ticket.operation);
            key
        };
        publish_and_wake(&mut state, key, ticket.operation, RESULT_INTERRUPTED, now);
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
        if ticket.operation != link.operation {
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
