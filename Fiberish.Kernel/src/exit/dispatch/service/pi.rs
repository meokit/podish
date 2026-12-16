//! Controlled Rust PI futex lock word, wait queue and handoff.
//!
//! One capability names one distinct aligned 32-bit lock word owned by the
//! session coordinator. The word itself is only written while the session
//! mutex is held; callers can read a snapshot through `word()`. While a lock
//! is owned or contended, the coordinator keeps an active record with its
//! exact `TaskKey` owner, shared word and caller clock. One session-wide
//! `PiQueue<WaiterMeta>` holds every pending waiter keyed by its lock and
//! globally unique task async operation. Idle locks keep no map entry.
//!
//! Invariants under the single coordinator mutex:
//! - `locks[key].owner` is live, owns the lock and has an entry in `owned`.
//! - Every pending waiter has one `PiQueue` node for its lock and operation,
//!   one exact PI edge token in `priority`, and
//!   `entry.service == Some(ServiceLink { Pi(ticket), operation })` in the
//!   parked async phase. Published (unread acquisition or cancellation)
//!   results are no longer queued and never own a PI edge.
//! - The lock word's TID names `owner`; `WAITERS` iff the lock's queue is
//!   non-empty; `OWNER_DIED` survives handoff or free acquisition until a
//!   normal unlock.
//! - Ownership teardown withdraws pending waits, detaches the dying task's
//!   outgoing donations, transfers every owned lock with `OWNER_DIED` to the
//!   highest effective-rank live waiter (FIFO ties) and only then lets the
//!   priority node be removed.

use super::{publish_and_wake, running_entry, submit_link, ServiceLinkTicket, BUSY, INVALID};
use crate::exit::dispatch::priority::PriorityState;
use crate::exit::dispatch::{DispatchState, Entry, Phase};
use crate::exit::{ExitCoordinator, State, TaskKey};
use crate::futex::{Key, PiQueue};
use crate::resident::execution::RunTicket;
use crate::task::{
    fk_task_async_cancel, fk_task_async_phase, fk_task_async_take, PHASE_PARKED, PHASE_PUBLISHED,
};
use std::collections::{HashMap, HashSet};
use std::sync::atomic::{AtomicI64, AtomicU32, Ordering};
use std::sync::{Arc, Weak};

const TID_MASK: u32 = 0x3fff_ffff;
const OWNER_DIED: u32 = 0x4000_0000;
const WAITERS: u32 = 0x8000_0000;

const ERROR_NON_OWNER: i32 = -1;
const ERROR_CANCELED: i32 = -4;
const ERROR_DEADLOCK: i32 = -35;
const ERROR_TOKEN_EXHAUSTED: i32 = -75;

// Private task async result encodings for one published PI completion.
const RESULT_ACQUIRED: i64 = 0;
const RESULT_OWNER_DIED: i64 = 1;
const RESULT_CANCELED: i64 = -4;

/// Opaque wait ticket binding one exact lock capability and task async
/// operation. Fields stay private; callers only present handles returned by
/// their own `lock` call.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct PiWaitTicket {
    lock: Key,
    operation: i64,
}

/// Result of a PI lock attempt. `Waiting` names the exact pending wait; later
/// `take_result` delivers `Ok(Acquired)`, `Ok(OwnerDied)` or `Err(-4)` for
/// cancellation, never `Waiting`.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum PiLock {
    Acquired,
    OwnerDied,
    Waiting(PiWaitTicket),
}

#[derive(Clone, Copy, Debug)]
struct WaiterMeta {
    key: TaskKey,
    edge: u64,
}

struct PiFutex {
    owner: TaskKey,
    word: Arc<AtomicU32>,
    clock: Arc<AtomicI64>,
}

/// One session's active PI futex metadata. Locks are inserted only while
/// owned or contended and removed when idle.
#[derive(Default)]
pub(crate) struct PiState {
    next_key: u64,
    locks: HashMap<Key, PiFutex>,
    waiters: PiQueue<WaiterMeta>,
    owned: HashMap<TaskKey, HashSet<Key>>,
}

impl PiState {
    fn allocate(&mut self) -> Option<(Key, Arc<AtomicU32>)> {
        let id = self.next_key.checked_add(1)?;
        self.next_key = id;
        Some((Key::private(id, 0), Arc::new(AtomicU32::new(0))))
    }

    pub(crate) fn has_waiters(&self) -> bool {
        !self.waiters.is_empty()
    }

    /// Session destruction abandons every active holder. Surviving capability
    /// handles only read the word snapshot and can no longer upgrade the
    /// weak session reference.
    pub(crate) fn abandon(&mut self) {
        for lock in self.locks.values() {
            lock.word.store(OWNER_DIED, Ordering::Release);
        }
        self.locks.clear();
        self.waiters = PiQueue::default();
        self.owned.clear();
    }
}

/// Controlled PI futex capability. Holds the session only weakly and shares
/// the lock word with the coordinator's metadata.
pub struct DispatchPiFutex {
    coordinator: Weak<ExitCoordinator>,
    key: Key,
    word: Arc<AtomicU32>,
    clock: Arc<AtomicI64>,
}

impl DispatchPiFutex {
    /// Read-only snapshot of the lock word.
    pub fn word(&self) -> u32 {
        self.word.load(Ordering::Acquire)
    }

    /// Acquire the lock or park as the next PI waiter.
    pub fn lock(&self, run: RunTicket) -> Result<PiLock, i32> {
        let Some(coordinator) = self.coordinator.upgrade() else {
            return Err(INVALID);
        };
        let mut state = coordinator.lock();
        lock_run(&mut state, self, run, false)
    }

    /// Acquire only if the word is free. A self-lock is `-35`; a lock owned
    /// by another task is `-16`.
    pub fn try_lock(&self, run: RunTicket) -> Result<PiLock, i32> {
        let Some(coordinator) = self.coordinator.upgrade() else {
            return Err(INVALID);
        };
        let mut state = coordinator.lock();
        lock_run(&mut state, self, run, true)
    }

    /// Release the lock to the highest effective-rank live waiter, FIFO ties.
    pub fn unlock(&self, run: RunTicket) -> Result<(), i32> {
        let Some(coordinator) = self.coordinator.upgrade() else {
            return Err(INVALID);
        };
        let mut state = coordinator.lock();
        let caller = valid_run_key(&state, run).ok_or(INVALID)?;
        let Some((waiter, operation, clock)) = unlock_locked(&mut state, self.key, caller)? else {
            return Ok(());
        };
        let now = clock.load(Ordering::Acquire);
        publish_and_wake(&mut state, waiter, operation, RESULT_ACQUIRED, now);
        Ok(())
    }

    /// Cancel one exact pending wait and publish `Err(-4)` once.
    pub fn cancel_wait(&self, ticket: PiWaitTicket) -> bool {
        if ticket.lock != self.key {
            return false;
        }
        let Some(coordinator) = self.coordinator.upgrade() else {
            return false;
        };
        let mut state = coordinator.lock();
        cancel_pending(&mut state, self, ticket)
    }

    /// Take the published result of this task's exact lock wait.
    pub fn take_result(&self, run: RunTicket) -> Option<Result<PiLock, i32>> {
        let coordinator = self.coordinator.upgrade()?;
        let mut state = coordinator.lock();
        let key = valid_run_key(&state, run)?;
        let dispatch = state.dispatch.as_deref_mut()?;
        let (entry, _) = running_entry(dispatch, key, run)?;
        let link = entry.service?;
        let ServiceLinkTicket::Pi(ticket) = link.ticket else {
            return None;
        };
        if ticket.lock != self.key || ticket.operation != link.operation {
            return None;
        }
        let mut stored = i64::MIN;
        if fk_task_async_take(&entry.task, link.operation, &mut stored) != 1 {
            return None;
        }
        entry.service = None;
        Some(decode_result(stored))
    }
}

/// Allocate one distinct checked lock key and shared word for this session.
pub(crate) fn create_pi_futex(
    coordinator: &Arc<ExitCoordinator>,
    clock: Arc<AtomicI64>,
) -> Option<DispatchPiFutex> {
    let mut state = coordinator.lock();
    if state.dispatch.is_none() {
        state.dispatch = Some(Box::new(DispatchState::default()));
    }
    let dispatch = state.dispatch.as_deref_mut()?;
    let (key, word) = dispatch.pi.allocate()?;
    Some(DispatchPiFutex {
        coordinator: Arc::downgrade(coordinator),
        key,
        word,
        clock,
    })
}

fn decode_result(value: i64) -> Result<PiLock, i32> {
    match value {
        RESULT_ACQUIRED => Ok(PiLock::Acquired),
        RESULT_OWNER_DIED => Ok(PiLock::OwnerDied),
        RESULT_CANCELED => Err(ERROR_CANCELED),
        _ => Err(INVALID),
    }
}

fn running_entry_key(state: &State, run: RunTicket) -> Option<(TaskKey, &Entry)> {
    let tid = run.tid();
    if tid <= 0 || (tid as u32) > TID_MASK {
        return None;
    }
    let key = TaskKey {
        tid,
        epoch: run.epoch(),
    };
    if !state.is_live(key) {
        return None;
    }
    let dispatch = state.dispatch.as_deref()?;
    if !dispatch.runbook.is_current(run) {
        return None;
    }
    let entry = dispatch.entries.get(&key)?;
    if !matches!(entry.phase, Phase::Running) {
        return None;
    }
    Some((key, entry))
}

fn valid_run_key(state: &State, run: RunTicket) -> Option<TaskKey> {
    running_entry_key(state, run).map(|(key, _)| key)
}

fn add_owned(owned: &mut HashMap<TaskKey, HashSet<Key>>, key: TaskKey, lock: Key) {
    owned.entry(key).or_default().insert(lock);
}

fn remove_owned(owned: &mut HashMap<TaskKey, HashSet<Key>>, key: TaskKey, lock: Key) {
    let empty = if let Some(keys) = owned.get_mut(&key) {
        keys.remove(&lock);
        keys.is_empty()
    } else {
        false
    };
    if empty {
        owned.remove(&key);
    }
}

fn select_successor(state: &State, lock_key: Key) -> Option<(i64, WaiterMeta)> {
    let dispatch = state.dispatch.as_deref()?;
    let DispatchState {
        entries,
        priority,
        pi,
        ..
    } = dispatch;
    pi.waiters
        .highest(lock_key, |meta| {
            if !state.is_live(meta.key) {
                return None;
            }
            let entry = entries.get(&meta.key)?;
            if matches!(entry.phase, Phase::Closing) {
                return None;
            }
            Some(priority.effective(meta.key).unwrap_or(entry.spec.rank))
        })
        .map(|(operation, meta)| (operation, *meta))
}

fn would_cycle(state: &State, owner: TaskKey, waiter: TaskKey) -> bool {
    let Some(dispatch) = state.dispatch.as_deref() else {
        return false;
    };
    let mut current = owner;
    for _ in 0..dispatch.entries.len() {
        if current == waiter {
            return true;
        }
        if !state.is_live(current) {
            return false;
        }
        let Some(entry) = dispatch.entries.get(&current) else {
            return false;
        };
        let Some(link) = entry.service else {
            return false;
        };
        let ServiceLinkTicket::Pi(ticket) = link.ticket else {
            return false;
        };
        // Only unresolved PI waits form a wait chain; unread acquisition or
        // cancellation results are published and do not wait on any owner.
        if fk_task_async_phase(&entry.task, link.operation) != PHASE_PARKED {
            return false;
        }
        let Some(lock) = dispatch.pi.locks.get(&ticket.lock) else {
            return false;
        };
        current = lock.owner;
    }
    false
}

enum LockCurrent {
    Free { died: bool },
    Owned(TaskKey),
}

fn lock_current(
    state: &State,
    handle: &DispatchPiFutex,
    run: RunTicket,
    try_only: bool,
) -> Result<(TaskKey, LockCurrent), i32> {
    let (waiter, entry) = running_entry_key(state, run).ok_or(INVALID)?;
    if entry.service.is_some() {
        return Err(BUSY);
    }
    let dispatch = state.dispatch.as_deref().ok_or(INVALID)?;
    let current = match dispatch.pi.locks.get(&handle.key) {
        Some(lock) if lock.owner == waiter => return Err(ERROR_DEADLOCK),
        Some(_) if try_only => return Err(BUSY),
        Some(lock) => LockCurrent::Owned(lock.owner),
        None => LockCurrent::Free {
            died: handle.word.load(Ordering::Acquire) & OWNER_DIED != 0,
        },
    };
    Ok((waiter, current))
}

fn lock_run(
    state: &mut State,
    handle: &DispatchPiFutex,
    run: RunTicket,
    try_only: bool,
) -> Result<PiLock, i32> {
    let (waiter, current) = lock_current(state, handle, run, try_only)?;
    match current {
        LockCurrent::Free { died } => {
            let dispatch = state.dispatch.as_deref_mut().ok_or(INVALID)?;
            let DispatchState { pi, .. } = &mut *dispatch;
            let lock = PiFutex {
                owner: waiter,
                word: Arc::clone(&handle.word),
                clock: Arc::clone(&handle.clock),
            };
            let previous = pi.locks.insert(handle.key, lock);
            debug_assert!(previous.is_none());
            add_owned(&mut pi.owned, waiter, handle.key);
            let word = (waiter.tid as u32) | if died { OWNER_DIED } else { 0 };
            handle.word.store(word, Ordering::Release);
            Ok(if died {
                PiLock::OwnerDied
            } else {
                PiLock::Acquired
            })
        }
        LockCurrent::Owned(owner) => {
            if would_cycle(state, owner, waiter) {
                return Err(ERROR_DEADLOCK);
            }
            let dispatch = state.dispatch.as_deref_mut().ok_or(INVALID)?;
            let DispatchState {
                entries,
                priority,
                pi,
                ..
            } = &mut *dispatch;
            let owner_base = entries.get(&owner).ok_or(INVALID)?.spec.rank;
            let PiState { waiters, .. } = pi;
            let entry = entries.get_mut(&waiter).ok_or(INVALID)?;
            let waiter_base = entry.spec.rank;
            let lock_key = handle.key;
            let word = &handle.word;
            let ticket = submit_link(
                entry,
                |operation| {
                    // Allocate the checked edge before touching the queue or
                    // word. Exhaustion leaves every previous state intact.
                    let Some(edge) = priority.add_pi_edge(waiter, owner, waiter_base, owner_base)
                    else {
                        return Err(ERROR_TOKEN_EXHAUSTED);
                    };
                    if !waiters.insert(lock_key, operation, WaiterMeta { key: waiter, edge }) {
                        priority.remove_edge(waiter, owner, edge);
                        return Err(BUSY);
                    }
                    let current = word.load(Ordering::Acquire) | WAITERS;
                    word.store(current, Ordering::Release);
                    Ok(PiWaitTicket {
                        lock: lock_key,
                        operation,
                    })
                },
                ServiceLinkTicket::Pi,
            )?;
            Ok(PiLock::Waiting(ticket))
        }
    }
}

/// Shared handoff for normal unlock and owner death. The caller has already
/// verified the exact current owner; incoming PI edges stay attached to
/// `old_owner` until `transfer_pi` consumes the granted edge and moves the
/// remaining waiters in one recomputation.
fn handoff_owned(
    state: &mut State,
    lock_key: Key,
    old_owner: TaskKey,
    died: bool,
) -> Option<(TaskKey, i64, Arc<AtomicI64>)> {
    let successor = select_successor(state, lock_key);
    let dispatch = state.dispatch.as_deref_mut()?;
    let DispatchState { priority, pi, .. } = &mut *dispatch;
    let PiState {
        locks,
        waiters,
        owned,
        ..
    } = pi;
    let Some((operation, meta)) = successor else {
        let lock = locks.remove(&lock_key)?;
        debug_assert_eq!(lock.owner, old_owner);
        remove_owned(owned, old_owner, lock_key);
        lock.word
            .store(if died { OWNER_DIED } else { 0 }, Ordering::Release);
        return None;
    };
    let lock = locks.get_mut(&lock_key)?;
    debug_assert_eq!(lock.owner, old_owner);
    let removed = waiters.remove(lock_key, operation)?;
    debug_assert_eq!((removed.key, removed.edge), (meta.key, meta.edge));
    priority.transfer_pi(
        old_owner,
        meta.key,
        meta.edge,
        waiters
            .iter(lock_key)
            .map(|(_, waiter)| (waiter.key, waiter.edge)),
    );
    lock.owner = meta.key;
    remove_owned(owned, old_owner, lock_key);
    add_owned(owned, meta.key, lock_key);
    let word = (meta.key.tid as u32)
        | if died { OWNER_DIED } else { 0 }
        | if waiters.len(lock_key) > 0 {
            WAITERS
        } else {
            0
        };
    lock.word.store(word, Ordering::Release);
    let clock = Arc::clone(&lock.clock);
    Some((meta.key, operation, clock))
}

fn unlock_locked(
    state: &mut State,
    lock_key: Key,
    caller: TaskKey,
) -> Result<Option<(TaskKey, i64, Arc<AtomicI64>)>, i32> {
    {
        let Some(dispatch) = state.dispatch.as_deref() else {
            return Err(ERROR_NON_OWNER);
        };
        let DispatchState { entries, pi, .. } = dispatch;
        let Some(lock) = pi.locks.get(&lock_key) else {
            return Err(ERROR_NON_OWNER);
        };
        if lock.owner != caller {
            return Err(ERROR_NON_OWNER);
        }
        if let Some(entry) = entries.get(&caller) {
            if let Some(link) = entry.service {
                if let ServiceLinkTicket::Pi(ticket) = link.ticket {
                    if ticket.lock == lock_key
                        && fk_task_async_phase(&entry.task, link.operation) == PHASE_PUBLISHED
                    {
                        return Err(BUSY);
                    }
                }
            }
        }
    }
    Ok(handoff_owned(state, lock_key, caller, false))
}

fn unlink_pending(
    priority: &mut PriorityState,
    pi: &mut PiState,
    lock_key: Key,
    operation: i64,
) -> Option<WaiterMeta> {
    let PiState { locks, waiters, .. } = pi;
    let lock = locks.get_mut(&lock_key)?;
    let waiter = waiters.remove(lock_key, operation)?;
    priority.remove_edge(waiter.key, lock.owner, waiter.edge);
    if waiters.len(lock_key) == 0 {
        let word = lock.word.load(Ordering::Acquire) & !WAITERS;
        lock.word.store(word, Ordering::Release);
    }
    Some(waiter)
}

fn cancel_pending(state: &mut State, handle: &DispatchPiFutex, ticket: PiWaitTicket) -> bool {
    let operation = ticket.operation;
    let (waiter, operation, clock) = {
        let Some(dispatch) = state.dispatch.as_deref_mut() else {
            return false;
        };
        let DispatchState { priority, pi, .. } = &mut *dispatch;
        let Some(meta) = unlink_pending(priority, pi, handle.key, operation) else {
            return false;
        };
        let clock = Arc::clone(&pi.locks.get(&handle.key).expect("pi wait lock").clock);
        (meta.key, operation, clock)
    };
    let now = clock.load(Ordering::Acquire);
    publish_and_wake(state, waiter, operation, RESULT_CANCELED, now);
    true
}

/// Withdraw this task's pending PI wait without waking, or discard its unread
/// PI completion link, and cancel the task async operation. Ownership release
/// is a separate step so all pending waits can be withdrawn first.
pub(in crate::exit) fn discard_task_pi_link(state: &mut State, key: TaskKey) {
    let Some(dispatch) = state.dispatch.as_deref_mut() else {
        return;
    };
    let DispatchState {
        entries,
        priority,
        pi,
        ..
    } = &mut *dispatch;
    let Some(entry) = entries.get_mut(&key) else {
        return;
    };
    let Some(link) = entry.service else {
        return;
    };
    let ServiceLinkTicket::Pi(ticket) = link.ticket else {
        return;
    };
    if fk_task_async_phase(&entry.task, link.operation) == PHASE_PARKED {
        unlink_pending(priority, pi, ticket.lock, link.operation);
    }
    entry.service = None;
    let _ = fk_task_async_cancel(&entry.task, link.operation);
}

/// Detach a dying task's outgoing donations after its pending PI wait has been
/// unlinked, preserving incoming PI edges until lock handoff.
fn detach_dying_donations(state: &mut State, key: TaskKey) {
    if let Some(dispatch) = state.dispatch.as_deref_mut() {
        dispatch.priority.remove_outgoing(key);
    }
}

/// Withdraw a dying task's pending PI wait and detach its outgoing donations.
pub(in crate::exit) fn withdraw_dying_task(state: &mut State, key: TaskKey) {
    discard_task_pi_link(state, key);
    detach_dying_donations(state, key);
}

fn release_owned(state: &mut State, owner: TaskKey) {
    let Some(keys) = state
        .dispatch
        .as_deref_mut()
        .and_then(|dispatch| dispatch.pi.owned.remove(&owner))
    else {
        return;
    };
    for lock_key in keys {
        let owned_here = state
            .dispatch
            .as_ref()
            .and_then(|dispatch| dispatch.pi.locks.get(&lock_key))
            .is_some_and(|lock| lock.owner == owner);
        if !owned_here {
            continue;
        }
        if let Some((successor, operation, clock)) = handoff_owned(state, lock_key, owner, true) {
            let now = clock.load(Ordering::Acquire);
            publish_and_wake(state, successor, operation, RESULT_OWNER_DIED, now);
        }
    }
}

/// Settle all PI waits and owned locks for a closing/terminal task. Must run
/// before the task's priority node is removed.
pub(in crate::exit) fn settle_task_pi(state: &mut State, key: TaskKey) {
    withdraw_dying_task(state, key);
    release_owned(state, key);
}

#[cfg(test)]
mod tests {
    use super::{PiLock, OWNER_DIED, WAITERS};
    use crate::exit::controlled::DispatchSession;
    use crate::resident::{Disposition, ReadySpec, RunTicket};
    use std::sync::atomic::AtomicI64;
    use std::sync::Arc;

    fn spec(rank: i32, order: i64) -> ReadySpec {
        ReadySpec {
            allowed: 1,
            rank,
            since: 0,
            order,
        }
    }

    fn clock() -> Arc<AtomicI64> {
        Arc::new(AtomicI64::new(0))
    }

    fn waiting(value: Result<PiLock, i32>) -> super::PiWaitTicket {
        match value {
            Ok(PiLock::Waiting(ticket)) => ticket,
            other => panic!("expected waiting, got {other:?}"),
        }
    }

    fn run_one(session: &DispatchSession, now: i64, execute: impl FnMut(RunTicket) -> Disposition) {
        assert_eq!(session.run_ready(0, 1, || now, execute), 1);
    }

    #[test]
    fn token_exhaustion_rolls_back_wait_and_preserves_state() {
        let session = DispatchSession::default();
        let futex = session.create_pi_futex(clock()).unwrap();
        let group = session.create_group(400).unwrap();
        let task_a = group.admit(401, 1, spec(10, 0)).unwrap();
        run_one(&session, 1, |run| {
            assert_eq!(futex.lock(run), Ok(PiLock::Acquired));
            Disposition::Requeue
        });
        let task_b = group.admit(402, 2, spec(90, 1)).unwrap();
        let mut ticket = None;
        run_one(&session, 1, |run| {
            assert!(session.set_priority_edge_token_for_test(u64::MAX));
            assert_eq!(futex.lock(run), Err(-75));
            assert_eq!(futex.word(), 401);
            assert_eq!(task_a.effective_rank(), Some(10));
            assert!(session.set_priority_edge_token_for_test(0));
            ticket = Some(waiting(futex.lock(run)));
            assert_eq!(futex.word(), 401 | WAITERS);
            assert_eq!(task_a.effective_rank(), Some(90));
            Disposition::Park
        });
        let ticket = ticket.unwrap();
        assert!(futex.cancel_wait(ticket));
        assert_eq!(futex.word(), 401);
        assert_eq!(task_a.effective_rank(), Some(10));
        run_one(&session, 2, |run| {
            assert_eq!(run.tid(), 402);
            assert_eq!(futex.take_result(run), Some(Err(-4)));
            Disposition::Park
        });
        run_one(&session, 2, |run| {
            assert_eq!(run.tid(), 401);
            assert_eq!(futex.unlock(run), Ok(()));
            assert_eq!(futex.word(), 0);
            Disposition::Park
        });
        drop((task_a, task_b));
    }

    #[test]
    fn dying_owner_outgoing_donation_does_not_bias_handoff() {
        let session = DispatchSession::default();
        let futex = session.create_pi_futex(clock()).unwrap();
        let group = session.create_group(800).unwrap();
        let owner = group.admit(801, 1, spec(100, 0)).unwrap();
        run_one(&session, 1, |run| {
            assert_eq!(futex.lock(run), Ok(PiLock::Acquired));
            Disposition::Park
        });
        let low = group.admit(802, 2, spec(10, 1)).unwrap();
        let guard = owner.donate_priority_to(&low).unwrap();
        assert_eq!(low.effective_rank(), Some(100));
        run_one(&session, 1, |run| {
            assert!(matches!(futex.lock(run), Ok(PiLock::Waiting(_))));
            Disposition::Park
        });
        let high = group.admit(803, 3, spec(80, 2)).unwrap();
        run_one(&session, 1, |run| {
            assert!(matches!(futex.lock(run), Ok(PiLock::Waiting(_))));
            Disposition::Park
        });
        assert!(owner.close());
        assert_eq!(futex.word(), 803 | OWNER_DIED | WAITERS);
        drop(guard);
        assert_eq!(futex.word(), 803 | OWNER_DIED | WAITERS);
        run_one(&session, 2, |run| {
            assert_eq!(run.tid(), 803);
            assert_eq!(futex.take_result(run), Some(Ok(PiLock::OwnerDied)));
            assert_eq!(futex.unlock(run), Ok(()));
            assert_eq!(futex.word(), 802);
            Disposition::Park
        });
        run_one(&session, 2, |run| {
            assert_eq!(run.tid(), 802);
            assert_eq!(futex.take_result(run), Some(Ok(PiLock::Acquired)));
            assert_eq!(futex.unlock(run), Ok(()));
            assert_eq!(futex.word(), 0);
            Disposition::Park
        });
        drop((owner, low, high));
    }

    #[test]
    fn live_donor_still_biases_normal_unlock() {
        let session = DispatchSession::default();
        let futex = session.create_pi_futex(clock()).unwrap();
        let group = session.create_group(810).unwrap();
        let owner = group.admit(811, 1, spec(100, 0)).unwrap();
        run_one(&session, 1, |run| {
            assert_eq!(futex.lock(run), Ok(PiLock::Acquired));
            Disposition::Park
        });
        let low = group.admit(812, 2, spec(10, 1)).unwrap();
        let guard = owner.donate_priority_to(&low).unwrap();
        run_one(&session, 1, |run| {
            assert!(matches!(futex.lock(run), Ok(PiLock::Waiting(_))));
            Disposition::Park
        });
        let high = group.admit(813, 3, spec(80, 2)).unwrap();
        run_one(&session, 1, |run| {
            assert!(matches!(futex.lock(run), Ok(PiLock::Waiting(_))));
            Disposition::Park
        });
        assert!(owner.wake(2));
        run_one(&session, 2, |run| {
            assert_eq!(run.tid(), 811);
            assert_eq!(futex.unlock(run), Ok(()));
            assert_eq!(futex.word(), 812 | WAITERS);
            Disposition::Park
        });
        run_one(&session, 2, |run| {
            assert_eq!(run.tid(), 812);
            assert_eq!(futex.take_result(run), Some(Ok(PiLock::Acquired)));
            assert_eq!(futex.unlock(run), Ok(()));
            assert_eq!(futex.word(), 813);
            Disposition::Park
        });
        run_one(&session, 2, |run| {
            assert_eq!(run.tid(), 813);
            assert_eq!(futex.take_result(run), Some(Ok(PiLock::Acquired)));
            assert_eq!(futex.unlock(run), Ok(()));
            assert_eq!(futex.word(), 0);
            Disposition::Park
        });
        drop(guard);
        drop((owner, low, high));
    }

    #[test]
    fn dying_group_manual_donor_does_not_bias_handoff() {
        let session = DispatchSession::default();
        let futex = session.create_pi_futex(clock()).unwrap();
        let dying = session.create_group(820).unwrap();
        let outside = session.create_group(830).unwrap();
        let owner = dying.admit(821, 1, spec(50, 0)).unwrap();
        run_one(&session, 1, |run| {
            assert_eq!(futex.lock(run), Ok(PiLock::Acquired));
            Disposition::Park
        });
        let donor = dying.admit(822, 2, spec(100, 1)).unwrap();
        run_one(&session, 1, |_| Disposition::Park);
        let low = outside.admit(831, 3, spec(10, 2)).unwrap();
        let guard = donor.donate_priority_to(&low).unwrap();
        assert_eq!(low.effective_rank(), Some(100));
        run_one(&session, 1, |run| {
            assert!(matches!(futex.lock(run), Ok(PiLock::Waiting(_))));
            Disposition::Park
        });
        let high = outside.admit(832, 4, spec(80, 3)).unwrap();
        run_one(&session, 1, |run| {
            assert!(matches!(futex.lock(run), Ok(PiLock::Waiting(_))));
            Disposition::Park
        });
        assert!(dying.close());
        assert_eq!(futex.word(), 832 | OWNER_DIED | WAITERS);
        drop(guard);
        assert_eq!(futex.word(), 832 | OWNER_DIED | WAITERS);
        run_one(&session, 2, |run| {
            assert_eq!(run.tid(), 832);
            assert_eq!(futex.take_result(run), Some(Ok(PiLock::OwnerDied)));
            assert_eq!(futex.unlock(run), Ok(()));
            assert_eq!(futex.word(), 831);
            Disposition::Park
        });
        run_one(&session, 2, |run| {
            assert_eq!(run.tid(), 831);
            assert_eq!(futex.take_result(run), Some(Ok(PiLock::Acquired)));
            assert_eq!(futex.unlock(run), Ok(()));
            assert_eq!(futex.word(), 0);
            Disposition::Park
        });
        drop((owner, donor, low, high));
    }

    #[test]
    fn session_teardown_abandons_active_word() {
        let futex = {
            let session = DispatchSession::default();
            let futex = session.create_pi_futex(clock()).unwrap();
            let group = session.create_group(900).unwrap();
            let _task = group.admit(901, 1, spec(10, 0)).unwrap();
            run_one(&session, 1, |run| {
                assert_eq!(futex.lock(run), Ok(PiLock::Acquired));
                Disposition::Park
            });
            assert_eq!(futex.word(), 901);
            futex
        };
        assert_eq!(futex.word(), OWNER_DIED);
    }

    fn assert_handle_send_sync() {
        fn assert_send_sync<T: Send + Sync>() {}
        assert_send_sync::<super::DispatchPiFutex>();
    }

    #[test]
    fn capability_is_send_sync() {
        assert_handle_send_sync();
    }
}
