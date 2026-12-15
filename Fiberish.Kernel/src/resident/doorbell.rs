//! Per-lane idle notification primitive for a controlled `DispatchSession`.
//!
//! One standalone `LaneDoorbell` belongs to one lane. Tokens bind an
//! unforgeable (instance, online epoch, sequence) identity; stale or foreign
//! tokens and epoch handles are rejected. No global tables, no scheduler, no
//! unsafe.
//!
//! Integration order:
//! 1. Create offline with `new`, then `online()` to open an epoch. `LaneEpoch`
//!    is the notification/close handle.
//! 2. The lane calls `capture()` *before* inspecting its work predicate. If no
//!    work exists it calls `wait(token, timeout)` on a Native worker thread, or
//!    `recheck(token)` from a Browser event loop. `recheck` uses `try_lock` and
//!    returns `Err(RecheckBusy)` when contended; the owner retries on a later
//!    event-loop turn and never blocks or spins.
//! 3. Publishers publish work through the subsystem predicate, then call
//!    `notify(epoch)`. Any number of concurrent senders need only the active
//!    epoch, never the exact sequence. A notification before `wait` is still
//!    observed.
//! 4. Closing requires the current epoch: `offline(epoch)` rejects stale,
//!    foreign or already-offline handles without touching state and wakes all
//!    waiters. A later `online()` opens a fresh epoch; old tokens return
//!    `Stale` unless a waiter reacquired the state mutex while still offline,
//!    in which case it returns `Offline`. Old epoch handles cannot notify or
//!    close the new epoch.
//!
//! The mutex is a leaf lock: no callback runs under it and waiters release it
//! while parked. Do not hold subsystem locks across `wait`; `capture` takes
//! only a short lock. Sequence, epoch and instance counters use checked
//! arithmetic; sequence exhaustion takes the doorbell offline and wakes
//! waiters before returning `Exhausted`.

use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Condvar, Mutex, MutexGuard, TryLockError};
use std::time::{Duration, Instant};

static NEXT_INSTANCE_ID: AtomicU64 = AtomicU64::new(1);

// Zero is rejected and counter exhaustion leaves the counter untouched.
fn allocate_instance(counter: &AtomicU64) -> Option<u64> {
    counter
        .try_update(Ordering::Relaxed, Ordering::Relaxed, |current| {
            if current == 0 {
                None
            } else {
                current.checked_add(1)
            }
        })
        .ok()
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum DoorbellError {
    /// A counter cannot advance without wrapping.
    Exhausted,
    /// `online` was called while the doorbell was already online.
    AlreadyOnline,
}

/// Active online identity of one doorbell.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct LaneEpoch {
    instance: u64,
    epoch: u64,
}

impl LaneEpoch {
    pub fn instance_id(self) -> u64 {
        self.instance
    }

    pub fn epoch(self) -> u64 {
        self.epoch
    }
}

/// Captured state of a lane before it inspects its work predicate.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct LaneToken {
    instance: u64,
    epoch: u64,
    sequence: u64,
}

impl LaneToken {
    pub fn instance_id(self) -> u64 {
        self.instance
    }

    pub fn epoch(self) -> LaneEpoch {
        LaneEpoch {
            instance: self.instance,
            epoch: self.epoch,
        }
    }

    pub fn sequence(self) -> u64 {
        self.sequence
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum NotifyOutcome {
    /// Sequence advanced to the given value and waiters were woken.
    Notified(u64),
    /// The doorbell is offline; nothing was recorded.
    Offline,
    /// The handle belongs to another instance or an old epoch.
    Stale,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum WaitOutcome {
    Notified,
    Offline,
    Stale,
    TimedOut,
}

/// `recheck` could not inspect the state without blocking; retry later.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct RecheckBusy;

struct State {
    epoch: u64,
    online: bool,
    sequence: u64,
    #[cfg(test)]
    waiting: usize,
}

pub struct LaneDoorbell {
    instance: u64,
    state: Mutex<State>,
    changed: Condvar,
}

impl LaneDoorbell {
    /// Creates an offline doorbell with a fresh instance identity.
    pub fn new() -> Result<Self, DoorbellError> {
        let instance = allocate_instance(&NEXT_INSTANCE_ID).ok_or(DoorbellError::Exhausted)?;
        Ok(Self {
            instance,
            state: Mutex::new(State {
                epoch: 0,
                online: false,
                sequence: 0,
                #[cfg(test)]
                waiting: 0,
            }),
            changed: Condvar::new(),
        })
    }

    pub fn instance_id(&self) -> u64 {
        self.instance
    }

    pub fn is_online(&self) -> bool {
        self.lock().online
    }

    /// Current active epoch, or `None` while offline.
    pub fn epoch(&self) -> Option<LaneEpoch> {
        let state = self.lock();
        state.online.then(|| LaneEpoch {
            instance: self.instance,
            epoch: state.epoch,
        })
    }

    /// Opens the lane with a new epoch and sequence 0.
    pub fn online(&self) -> Result<LaneEpoch, DoorbellError> {
        let mut state = self.lock();
        if state.online {
            return Err(DoorbellError::AlreadyOnline);
        }
        let epoch = state.epoch.checked_add(1).ok_or(DoorbellError::Exhausted)?;
        state.epoch = epoch;
        state.online = true;
        state.sequence = 0;
        Ok(LaneEpoch {
            instance: self.instance,
            epoch,
        })
    }

    /// Closes the given active epoch and wakes all waiters. Returns false
    /// without touching state for a stale, foreign or already-offline handle.
    pub fn offline(&self, epoch: LaneEpoch) -> bool {
        let mut state = self.lock();
        if epoch.instance != self.instance || !state.online || epoch.epoch != state.epoch {
            return false;
        }
        state.online = false;
        self.changed.notify_all();
        true
    }

    /// Captures the current online identity and sequence. Returns `None` while
    /// offline. Call before inspecting the work predicate.
    pub fn capture(&self) -> Option<LaneToken> {
        let state = self.lock();
        state.online.then(|| LaneToken {
            instance: self.instance,
            epoch: state.epoch,
            sequence: state.sequence,
        })
    }

    /// Publishes a wake for an active epoch. Concurrent senders only need the
    /// epoch, not the sequence.
    pub fn notify(&self, epoch: LaneEpoch) -> Result<NotifyOutcome, DoorbellError> {
        let mut state = self.lock();
        if epoch.instance != self.instance {
            return Ok(NotifyOutcome::Stale);
        }
        if !state.online {
            return Ok(NotifyOutcome::Offline);
        }
        if epoch.epoch != state.epoch {
            return Ok(NotifyOutcome::Stale);
        }
        let Some(next) = state.sequence.checked_add(1) else {
            state.online = false;
            self.changed.notify_all();
            return Err(DoorbellError::Exhausted);
        };
        state.sequence = next;
        self.changed.notify_all();
        Ok(NotifyOutcome::Notified(next))
    }

    /// Nonblocking recheck for Browser event-loop owners. Returns `Err` if the
    /// state mutex is held, `Ok(None)` if the token is still current and
    /// unnotified, or the terminal outcome for that token.
    pub fn recheck(&self, token: LaneToken) -> Result<Option<WaitOutcome>, RecheckBusy> {
        let state = match self.state.try_lock() {
            Ok(state) => state,
            Err(TryLockError::Poisoned(error)) => error.into_inner(),
            Err(TryLockError::WouldBlock) => return Err(RecheckBusy),
        };
        Ok(self.classify(&state, token))
    }

    /// Waits until the token becomes notified, offline or stale, or the timeout
    /// elapses. Releases the mutex while parked and loops through spurious
    /// wakes. Never returns `Pending`/`RecheckBusy` style errors.
    pub fn wait(&self, token: LaneToken, timeout: Duration) -> WaitOutcome {
        let started = Instant::now();
        let mut state = self.lock();
        loop {
            if let Some(outcome) = self.classify(&state, token) {
                return outcome;
            }
            let remaining = timeout.saturating_sub(started.elapsed());
            if remaining.is_zero() {
                return WaitOutcome::TimedOut;
            }
            #[cfg(test)]
            {
                state.waiting += 1;
            }
            let (next, _) = self
                .changed
                .wait_timeout(state, remaining)
                .unwrap_or_else(|error| error.into_inner());
            state = next;
            #[cfg(test)]
            {
                state.waiting -= 1;
            }
        }
    }

    fn classify(&self, state: &State, token: LaneToken) -> Option<WaitOutcome> {
        if token.instance != self.instance {
            return Some(WaitOutcome::Stale);
        }
        if !state.online {
            return Some(WaitOutcome::Offline);
        }
        if token.epoch != state.epoch {
            return Some(WaitOutcome::Stale);
        }
        if token.sequence != state.sequence {
            return Some(WaitOutcome::Notified);
        }
        None
    }

    fn lock(&self) -> MutexGuard<'_, State> {
        self.state.lock().unwrap_or_else(|error| error.into_inner())
    }

    #[cfg(test)]
    fn waiting_count(&self) -> usize {
        self.lock().waiting
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::AtomicBool;

    const WAIT_TIMEOUT: Duration = Duration::from_secs(5);
    const WATCHDOG: Duration = Duration::from_secs(2);

    fn online_doorbell() -> (LaneDoorbell, LaneEpoch) {
        let bell = LaneDoorbell::new().unwrap();
        let epoch = bell.online().unwrap();
        (bell, epoch)
    }

    fn wait_for_sleeper(bell: &LaneDoorbell) {
        let deadline = Instant::now() + WATCHDOG;
        while bell.waiting_count() == 0 {
            assert!(Instant::now() < deadline, "waiter did not park");
            std::thread::yield_now();
        }
    }

    struct WakeOnDrop<'a> {
        bell: &'a LaneDoorbell,
        epoch: LaneEpoch,
    }

    impl Drop for WakeOnDrop<'_> {
        fn drop(&mut self) {
            let _ = self.bell.offline(self.epoch);
        }
    }

    #[test]
    fn notify_before_wait_and_recheck_are_visible() {
        let (bell, epoch) = online_doorbell();
        let token = bell.capture().unwrap();
        assert_eq!(bell.recheck(token), Ok(None));
        assert_eq!(bell.wait(token, Duration::ZERO), WaitOutcome::TimedOut);

        assert_eq!(bell.notify(epoch), Ok(NotifyOutcome::Notified(1)));
        assert_eq!(bell.recheck(token), Ok(Some(WaitOutcome::Notified)));
        assert_eq!(bell.wait(token, Duration::ZERO), WaitOutcome::Notified);

        let fresh = bell.capture().unwrap();
        assert_eq!(fresh.sequence(), 1);
        assert_eq!(bell.recheck(fresh), Ok(None));
        assert_eq!(bell.notify(epoch), Ok(NotifyOutcome::Notified(2)));
        assert_eq!(bell.notify(epoch), Ok(NotifyOutcome::Notified(3)));
        assert_eq!(bell.recheck(fresh), Ok(Some(WaitOutcome::Notified)));
        assert_eq!(bell.wait(fresh, Duration::ZERO), WaitOutcome::Notified);
    }

    #[test]
    fn notify_during_wait_wakes_lane() {
        let (bell, epoch) = online_doorbell();
        let token = bell.capture().unwrap();
        std::thread::scope(|scope| {
            let bell = &bell;
            let _cleanup = WakeOnDrop { bell, epoch };
            let waiter = scope.spawn(move || bell.wait(token, WAIT_TIMEOUT));
            wait_for_sleeper(bell);
            assert_eq!(bell.notify(epoch), Ok(NotifyOutcome::Notified(1)));
            assert_eq!(waiter.join().unwrap(), WaitOutcome::Notified);
        });
    }

    struct ReleaseOnDrop<'a>(&'a AtomicBool);

    impl Drop for ReleaseOnDrop<'_> {
        fn drop(&mut self) {
            self.0.store(true, Ordering::Release);
        }
    }

    #[test]
    fn concurrent_senders_share_epoch_with_distinct_sequences() {
        let (bell, epoch) = online_doorbell();
        let release = AtomicBool::new(false);
        std::thread::scope(|scope| {
            let bell = &bell;
            let release = &release;
            let _guard = ReleaseOnDrop(release);
            let send = move || {
                let deadline = Instant::now() + WATCHDOG;
                while !release.load(Ordering::Acquire) {
                    assert!(Instant::now() < deadline, "sender release watchdog expired");
                    std::thread::yield_now();
                }
                bell.notify(epoch)
            };
            let first = scope.spawn(send);
            let second = scope.spawn(send);
            release.store(true, Ordering::Release);
            let mut sequences = Vec::new();
            for result in [first.join().unwrap(), second.join().unwrap()] {
                match result {
                    Ok(NotifyOutcome::Notified(sequence)) => sequences.push(sequence),
                    other => panic!("unexpected notify result {other:?}"),
                }
            }
            sequences.sort_unstable();
            assert_eq!(sequences, [1, 2]);
            assert_eq!(bell.capture().unwrap().sequence(), 2);
        });
    }

    #[test]
    fn recheck_is_nonblocking_while_state_lock_is_held() {
        let (bell, epoch) = online_doorbell();
        let token = bell.capture().unwrap();
        let held = bell.lock();
        assert_eq!(bell.recheck(token), Err(RecheckBusy));
        drop(held);
        assert_eq!(bell.recheck(token), Ok(None));

        assert_eq!(bell.notify(epoch), Ok(NotifyOutcome::Notified(1)));
        assert_eq!(bell.recheck(token), Ok(Some(WaitOutcome::Notified)));
    }

    #[test]
    fn offline_wakes_and_reopen_rejects_stale_state() {
        let (bell, epoch) = online_doorbell();
        let old_token = bell.capture().unwrap();
        std::thread::scope(|scope| {
            let bell = &bell;
            let _cleanup = WakeOnDrop { bell, epoch };
            let waiter = scope.spawn(move || bell.wait(old_token, WAIT_TIMEOUT));
            wait_for_sleeper(bell);
            assert!(bell.offline(epoch));
            assert!(!bell.offline(epoch));
            assert_eq!(waiter.join().unwrap(), WaitOutcome::Offline);
        });
        assert_eq!(bell.capture(), None);
        assert_eq!(bell.recheck(old_token), Ok(Some(WaitOutcome::Offline)));
        assert_eq!(bell.wait(old_token, Duration::ZERO), WaitOutcome::Offline);
        assert_eq!(bell.notify(epoch), Ok(NotifyOutcome::Offline));

        let new_epoch = bell.online().unwrap();
        assert_ne!(new_epoch, epoch);
        assert_eq!(new_epoch.epoch(), epoch.epoch() + 1);
        assert!(!bell.offline(epoch));
        assert!(bell.is_online());
        assert_eq!(bell.notify(epoch), Ok(NotifyOutcome::Stale));
        assert_eq!(bell.recheck(old_token), Ok(Some(WaitOutcome::Stale)));
        assert_eq!(bell.wait(old_token, Duration::ZERO), WaitOutcome::Stale);

        let new_token = bell.capture().unwrap();
        assert_eq!(new_token.epoch(), new_epoch);
        assert_eq!(new_token.sequence(), 0);
        assert_eq!(bell.recheck(new_token), Ok(None));
        assert_eq!(bell.notify(new_epoch), Ok(NotifyOutcome::Notified(1)));
        assert_eq!(bell.wait(new_token, Duration::ZERO), WaitOutcome::Notified);
    }

    #[test]
    fn rapid_close_reopen_wakes_waiter_offline_or_stale() {
        let (bell, old_epoch) = online_doorbell();
        let old_token = bell.capture().unwrap();
        let (outcome, new_epoch, new_token) = std::thread::scope(|scope| {
            let bell = &bell;
            let _cleanup = WakeOnDrop {
                bell,
                epoch: old_epoch,
            };
            let waiter = scope.spawn(move || bell.wait(old_token, WAIT_TIMEOUT));
            wait_for_sleeper(bell);
            assert!(bell.offline(old_epoch));
            let new_epoch = bell.online().unwrap();
            assert!(!bell.offline(old_epoch));
            let new_token = bell.capture().unwrap();
            let outcome = waiter.join().unwrap();
            (outcome, new_epoch, new_token)
        });
        assert!(matches!(outcome, WaitOutcome::Offline | WaitOutcome::Stale));
        assert_eq!(new_token.epoch(), new_epoch);
        assert!(bell.is_online());
        assert_eq!(bell.notify(old_epoch), Ok(NotifyOutcome::Stale));
        assert_eq!(bell.notify(new_epoch), Ok(NotifyOutcome::Notified(1)));
        assert_eq!(bell.recheck(new_token), Ok(Some(WaitOutcome::Notified)));
    }

    #[test]
    fn other_instances_are_rejected() {
        let (first, first_epoch) = online_doorbell();
        let (second, second_epoch) = online_doorbell();
        assert_ne!(first.instance_id(), second.instance_id());

        let first_token = first.capture().unwrap();
        assert_eq!(second.recheck(first_token), Ok(Some(WaitOutcome::Stale)));
        assert_eq!(second.wait(first_token, Duration::ZERO), WaitOutcome::Stale);
        assert!(!first.offline(second_epoch));
        assert!(!second.offline(first_epoch));
        assert_eq!(second.notify(first_epoch), Ok(NotifyOutcome::Stale));
        assert_eq!(first.notify(second_epoch), Ok(NotifyOutcome::Stale));

        assert_eq!(first.notify(first_epoch), Ok(NotifyOutcome::Notified(1)));
        let second_token = second.capture().unwrap();
        assert_eq!(second.recheck(second_token), Ok(None));
        assert_eq!(second.capture().unwrap().sequence(), 0);
    }

    #[test]
    fn independent_sleepers_only_wake_their_own_doorbell() {
        let (first, first_epoch) = online_doorbell();
        let (second, second_epoch) = online_doorbell();
        let first_token = first.capture().unwrap();
        let second_token = second.capture().unwrap();
        std::thread::scope(|scope| {
            let first = &first;
            let second = &second;
            let _first_cleanup = WakeOnDrop {
                bell: first,
                epoch: first_epoch,
            };
            let _second_cleanup = WakeOnDrop {
                bell: second,
                epoch: second_epoch,
            };
            let first_waiter = scope.spawn(move || first.wait(first_token, WAIT_TIMEOUT));
            let second_waiter = scope.spawn(move || second.wait(second_token, WAIT_TIMEOUT));
            wait_for_sleeper(first);
            wait_for_sleeper(second);

            assert_eq!(first.notify(first_epoch), Ok(NotifyOutcome::Notified(1)));
            assert_eq!(first_waiter.join().unwrap(), WaitOutcome::Notified);
            assert_eq!(second.waiting_count(), 1);
            assert_eq!(second.capture(), Some(second_token));

            assert_eq!(second.notify(second_epoch), Ok(NotifyOutcome::Notified(1)));
            assert_eq!(second_waiter.join().unwrap(), WaitOutcome::Notified);
        });
    }

    #[test]
    fn exhaustion_is_checked() {
        let zero = AtomicU64::new(0);
        assert_eq!(allocate_instance(&zero), None);
        assert_eq!(zero.load(Ordering::Relaxed), 0);

        let fresh = AtomicU64::new(1);
        assert_eq!(allocate_instance(&fresh), Some(1));
        assert_eq!(fresh.load(Ordering::Relaxed), 2);

        let last = AtomicU64::new(u64::MAX - 1);
        assert_eq!(allocate_instance(&last), Some(u64::MAX - 1));
        assert_eq!(last.load(Ordering::Relaxed), u64::MAX);
        assert_eq!(allocate_instance(&last), None);
        assert_eq!(allocate_instance(&last), None);
        assert_eq!(last.load(Ordering::Relaxed), u64::MAX);

        let bell = LaneDoorbell::new().unwrap();
        let epoch = bell.online().unwrap();
        assert_eq!(bell.online(), Err(DoorbellError::AlreadyOnline));
        bell.lock().sequence = u64::MAX;
        let token = bell.capture().unwrap();
        assert_eq!(bell.notify(epoch), Err(DoorbellError::Exhausted));
        assert!(!bell.is_online());
        assert_eq!(bell.recheck(token), Ok(Some(WaitOutcome::Offline)));
        assert_eq!(bell.wait(token, Duration::ZERO), WaitOutcome::Offline);
        let reopened = bell.online().unwrap();
        assert_eq!(bell.notify(reopened), Ok(NotifyOutcome::Notified(1)));

        let bell = LaneDoorbell::new().unwrap();
        bell.lock().epoch = u64::MAX;
        assert_eq!(bell.online(), Err(DoorbellError::Exhausted));
        assert!(!bell.is_online());
        assert_eq!(bell.capture(), None);
    }

    #[test]
    fn sequence_exhaustion_wakes_waiter() {
        let (bell, epoch) = online_doorbell();
        bell.lock().sequence = u64::MAX - 1;
        let token = bell.capture().unwrap();
        std::thread::scope(|scope| {
            let bell = &bell;
            let _cleanup = WakeOnDrop { bell, epoch };
            let waiter = scope.spawn(move || bell.wait(token, WAIT_TIMEOUT));
            wait_for_sleeper(bell);
            assert_eq!(bell.notify(epoch), Ok(NotifyOutcome::Notified(u64::MAX)));
            assert_eq!(waiter.join().unwrap(), WaitOutcome::Notified);

            let next = bell.capture().unwrap();
            let waiter = scope.spawn(move || bell.wait(next, WAIT_TIMEOUT));
            wait_for_sleeper(bell);
            assert_eq!(bell.notify(epoch), Err(DoorbellError::Exhausted));
            assert_eq!(waiter.join().unwrap(), WaitOutcome::Offline);
        });
    }
}
