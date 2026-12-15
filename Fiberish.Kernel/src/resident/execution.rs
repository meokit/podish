//! Execution-right ledger for one kernel session.
//!
//! The caller holds the session mutex (the existing `ExitCoordinator::State`
//! path) around every operation. This ledger owns no lock, queue or scheduler;
//! it only reserves one lane, one engine and one logical task for an execution
//! right until the exact issuing ticket is explicitly retired. Task close or
//! cancellation never retires a right on its own.

use std::sync::atomic::{AtomicU64, Ordering};

const LANE_COUNT: usize = 64;

/// Cooperative stop request recorded against one exact execution right.
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum InterruptReason {
    Preempt,
    Signal,
    Debug,
    Invalidate,
    Exit,
}

impl InterruptReason {
    /// Task-scoped hints are safe-point requests for a live dispatch task.
    /// `Exit` and `Invalidate` require the close and scope protocols instead.
    pub(crate) fn is_task_hint(self) -> bool {
        matches!(self, Self::Preempt | Self::Debug | Self::Signal)
    }

    fn bit(self) -> u8 {
        match self {
            Self::Preempt => 1 << 0,
            Self::Signal => 1 << 1,
            Self::Debug => 1 << 2,
            Self::Invalidate => 1 << 3,
            Self::Exit => 1 << 4,
        }
    }
}

/// Reasons accumulated for one execution right until its ticket retires.
#[derive(Clone, Copy, Debug, Default, Eq, PartialEq)]
pub struct InterruptSet(u8);

impl InterruptSet {
    pub fn contains(self, reason: InterruptReason) -> bool {
        self.0 & reason.bit() != 0
    }

    pub fn is_empty(self) -> bool {
        self.0 == 0
    }

    pub(crate) fn insert(&mut self, reason: InterruptReason) {
        self.0 |= reason.bit();
    }

    pub(crate) fn union(self, other: Self) -> Self {
        Self(self.0 | other.0)
    }
}

/// Evidence that one interrupt request was accepted for an executing run.
/// The sequence is monotonic per run generation and distinguishes repeated
/// requests even when their reasons coalesce.
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub struct InterruptReceipt {
    ticket: RunTicket,
    sequence: u64,
    reason: InterruptReason,
}

impl InterruptReceipt {
    pub fn ticket(self) -> RunTicket {
        self.ticket
    }

    pub fn sequence(self) -> u64 {
        self.sequence
    }

    pub fn reason(self) -> InterruptReason {
        self.reason
    }
}

static NEXT_SESSION: AtomicU64 = AtomicU64::new(1);

// Match resident pool generation allocation: zero is rejected and counter
// exhaustion leaves the counter untouched.
fn allocate_generation(counter: &AtomicU64) -> Option<u64> {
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

pub(crate) fn allocate_local_generation(next: &mut u64) -> Option<u64> {
    if *next == 0 || *next == u64::MAX {
        return None;
    }
    let generation = *next;
    *next += 1;
    Some(generation)
}

/// Active execution right stored at its lane index. A zero generation marks
/// an empty slot; issued generations are always nonzero.
#[derive(Clone, Copy, Default)]
struct Active {
    tid: i32,
    epoch: u64,
    engine: u64,
    generation: u64,
    interrupt_sequence: u64,
    interrupts: InterruptSet,
}

/// Externally unforgeable receipt for one claimed execution right. The private
/// session identity rejects receipts from another `RunBook` even when every
/// getter and generation value matches.
///
/// A copy identifies one execution only; it cannot extend that execution's
/// lifetime or authorize late operations after retirement.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct RunTicket {
    session: u64,
    tid: i32,
    epoch: u64,
    engine: u64,
    lane: u32,
    generation: u64,
}

impl RunTicket {
    pub fn tid(self) -> i32 {
        self.tid
    }

    pub fn epoch(self) -> u64 {
        self.epoch
    }

    pub fn engine(self) -> u64 {
        self.engine
    }

    pub fn lane(self) -> u32 {
        self.lane
    }

    pub fn generation(self) -> u64 {
        self.generation
    }
}

/// Bounded execution-right ledger: fixed per-lane storage, no allocation on
/// claim or retirement, and one in-flight right per lane, engine and logical
/// task `(tid, epoch)`.
pub(crate) struct RunBook {
    session: u64,
    next_generation: u64,
    active: u64,
    lanes: [Active; LANE_COUNT],
}

impl Default for RunBook {
    fn default() -> Self {
        Self {
            session: allocate_generation(&NEXT_SESSION).unwrap_or(0),
            next_generation: 1,
            active: 0,
            lanes: [Active::default(); LANE_COUNT],
        }
    }
}

impl RunBook {
    pub(crate) fn claim(
        &mut self,
        tid: i32,
        epoch: u64,
        lane: u32,
        engine: u64,
    ) -> Option<RunTicket> {
        if self.session == 0 || tid <= 0 || epoch == 0 || engine == 0 || lane >= LANE_COUNT as u32 {
            return None;
        }
        if self.lane_busy(lane) || self.engine_busy(engine) || self.task_busy(tid, epoch) {
            return None;
        }
        let generation = allocate_local_generation(&mut self.next_generation)?;
        let index = lane as usize;
        self.lanes[index] = Active {
            tid,
            epoch,
            engine,
            generation,
            interrupt_sequence: 0,
            interrupts: InterruptSet::default(),
        };
        self.active |= 1u64 << lane;
        Some(RunTicket {
            session: self.session,
            tid,
            epoch,
            engine,
            lane,
            generation,
        })
    }

    pub(crate) fn is_current(&self, ticket: RunTicket) -> bool {
        if ticket.session == 0 || ticket.session != self.session {
            return false;
        }
        let Some(active) = self.lanes.get(ticket.lane as usize) else {
            return false;
        };
        active.generation != 0
            && active.generation == ticket.generation
            && active.tid == ticket.tid
            && active.epoch == ticket.epoch
            && active.engine == ticket.engine
    }

    pub(crate) fn retire(&mut self, ticket: RunTicket) -> bool {
        if !self.is_current(ticket) {
            return false;
        }
        let index = ticket.lane as usize;
        self.lanes[index] = Active::default();
        self.active &= !(1u64 << ticket.lane);
        true
    }

    pub(crate) fn request_interrupt(
        &mut self,
        ticket: RunTicket,
        reason: InterruptReason,
    ) -> Option<InterruptReceipt> {
        if !self.is_current(ticket) {
            return None;
        }
        let active = &mut self.lanes[ticket.lane as usize];
        let sequence = active.interrupt_sequence.checked_add(1)?;
        active.interrupt_sequence = sequence;
        active.interrupts.insert(reason);
        Some(InterruptReceipt {
            ticket,
            sequence,
            reason,
        })
    }

    pub(crate) fn interrupts(&self, ticket: RunTicket) -> Option<InterruptSet> {
        if !self.is_current(ticket) {
            return None;
        }
        Some(self.lanes[ticket.lane as usize].interrupts)
    }

    /// Receipts are unforgeable and only issued by this session while their
    /// exact ticket is current, so a same-session receipt whose ticket is no
    /// longer current names a retired run. A request may still race the final
    /// callback exit and be accepted just before retirement without the
    /// callback ever observing it.
    pub(crate) fn interrupt_retired(&self, receipt: InterruptReceipt) -> Option<bool> {
        if receipt.ticket.session == 0 || receipt.ticket.session != self.session {
            return None;
        }
        Some(!self.is_current(receipt.ticket))
    }

    // Task and group close must still record Exit even when the receipt
    // sequence counter is exhausted, so this path does not allocate one.
    // At most one active run exists per `(tid, epoch)`.
    pub(crate) fn signal_exit(&mut self, tid: i32, epoch: u64) -> bool {
        if tid <= 0 || epoch == 0 {
            return false;
        }
        let mut mask = self.active;
        while mask != 0 {
            let lane = mask.trailing_zeros() as usize;
            let active = &mut self.lanes[lane];
            if active.tid == tid && active.epoch == epoch {
                active.interrupts.insert(InterruptReason::Exit);
                return true;
            }
            mask &= mask - 1;
        }
        false
    }

    // Record a sticky Invalidate on every active ticket matching `matches`,
    // bounded by the active-lane mask. This deliberately does not allocate a
    // receipt sequence or clear existing reasons, like `signal_exit`.
    pub(crate) fn invalidate_matching(
        &mut self,
        mut matches: impl FnMut(i32, u64) -> bool,
        mut capture: impl FnMut(RunTicket),
    ) -> u64 {
        if self.session == 0 {
            return 0;
        }
        let session = self.session;
        let mut remaining = self.active;
        let mut matched = 0u64;
        while remaining != 0 {
            let lane = remaining.trailing_zeros() as usize;
            remaining &= remaining - 1;
            let active = &mut self.lanes[lane];
            if active.generation == 0 || !matches(active.tid, active.epoch) {
                continue;
            }
            active.interrupts.insert(InterruptReason::Invalidate);
            capture(RunTicket {
                session,
                tid: active.tid,
                epoch: active.epoch,
                engine: active.engine,
                lane: lane as u32,
                generation: active.generation,
            });
            matched |= 1u64 << lane;
        }
        matched
    }

    pub(crate) fn lane_busy(&self, lane: u32) -> bool {
        if lane >= LANE_COUNT as u32 {
            return false;
        }
        self.active & (1u64 << lane) != 0
    }

    fn active_any(&self, mut matches: impl FnMut(&Active) -> bool) -> bool {
        let mut mask = self.active;
        while mask != 0 {
            let lane = mask.trailing_zeros() as usize;
            if matches(&self.lanes[lane]) {
                return true;
            }
            mask &= mask - 1;
        }
        false
    }

    pub(crate) fn engine_busy(&self, engine: u64) -> bool {
        engine != 0 && self.active_any(|active| active.engine == engine)
    }

    pub(crate) fn task_busy(&self, tid: i32, epoch: u64) -> bool {
        tid > 0
            && epoch != 0
            && self.active_any(|active| active.tid == tid && active.epoch == epoch)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::{Barrier, Mutex};

    fn fields(ticket: RunTicket) -> (i32, u64, u64, u32, u64) {
        (
            ticket.tid(),
            ticket.epoch(),
            ticket.engine(),
            ticket.lane(),
            ticket.generation(),
        )
    }

    #[test]
    fn claim_reserves_lane_engine_and_task_until_retire() {
        let mut book = RunBook::default();
        let ticket = book.claim(10, 1, 2, 100).unwrap();
        assert_eq!(fields(ticket), (10, 1, 100, 2, 1));
        assert!(book.is_current(ticket));
        assert!(book.lane_busy(2));
        assert!(book.engine_busy(100));
        assert!(book.task_busy(10, 1));
        assert!(!book.task_busy(10, 2));
        assert!(!book.task_busy(11, 1));

        assert!(book.claim(20, 1, 2, 200).is_none());
        assert!(book.claim(20, 1, 3, 100).is_none());
        assert!(book.claim(10, 1, 3, 200).is_none());
        assert!(book.claim(10, 1, 2, 100).is_none());
        assert!(book.is_current(ticket));
        assert!(!book.lane_busy(3));
        assert!(!book.engine_busy(200));

        assert!(book.retire(ticket));
        assert!(!book.is_current(ticket));
        assert!(!book.retire(ticket));
        assert!(!book.lane_busy(2));
        assert!(!book.engine_busy(100));
        assert!(!book.task_busy(10, 1));
    }

    #[test]
    fn migration_and_engine_reuse_require_retirement() {
        let mut book = RunBook::default();
        let first = book.claim(7, 5, 0, 55).unwrap();
        assert!(book.claim(7, 5, 1, 66).is_none());
        assert!(book.retire(first));

        let migrated = book.claim(7, 5, 1, 66).unwrap();
        assert_ne!(migrated.generation(), first.generation());
        assert_eq!(fields(migrated), (7, 5, 66, 1, 2));
        assert!(!book.is_current(first));
        assert!(!book.retire(first));
        assert!(book.is_current(migrated));
        assert!(book.lane_busy(1));
        assert!(book.engine_busy(66));

        let reused_engine = book.claim(8, 1, 0, 55).unwrap();
        assert!(book.is_current(reused_engine));
        assert!(book.engine_busy(55));
        assert!(book.engine_busy(66));
        assert!(book.retire(reused_engine));
        assert!(book.retire(migrated));
        assert!(!book.lane_busy(0));
        assert!(!book.lane_busy(1));
        assert!(!book.engine_busy(55));
        assert!(!book.engine_busy(66));
    }

    #[test]
    fn reused_tid_with_new_epoch_is_distinct_but_keeps_old_resources_busy() {
        let mut book = RunBook::default();
        let old = book.claim(9, 1, 4, 40).unwrap();
        let reused = book.claim(9, 2, 5, 50).unwrap();
        assert!(book.is_current(old));
        assert!(book.is_current(reused));
        assert!(book.task_busy(9, 1));
        assert!(book.task_busy(9, 2));
        assert!(book.claim(30, 1, 6, 40).is_none());
        assert!(book.claim(30, 1, 4, 60).is_none());
        assert!(book.claim(30, 1, 5, 70).is_none());
        assert!(book.claim(30, 1, 6, 50).is_none());

        assert!(book.retire(reused));
        assert!(book.is_current(old));
        assert!(book.lane_busy(4));
        assert!(book.engine_busy(40));
        assert!(book.task_busy(9, 1));
        assert!(!book.task_busy(9, 2));
        assert!(book.retire(old));
        assert!(!book.lane_busy(4));
        assert!(!book.engine_busy(40));
    }

    #[test]
    fn stale_retire_after_same_identity_reclaimed_leaves_new_ticket_current() {
        let mut book = RunBook::default();
        let first = book.claim(42, 3, 63, 900).unwrap();
        assert!(book.retire(first));
        let second = book.claim(42, 3, 63, 900).unwrap();
        assert_eq!(
            (first.tid(), first.epoch(), first.engine(), first.lane()),
            (second.tid(), second.epoch(), second.engine(), second.lane())
        );
        assert_ne!(second.generation(), first.generation());

        assert!(!book.is_current(first));
        assert!(!book.retire(first));
        assert!(book.is_current(second));
        assert!(book.lane_busy(63));
        assert!(book.engine_busy(900));
        assert!(book.task_busy(42, 3));
        assert!(book.claim(43, 3, 63, 901).is_none());
        assert!(book.claim(43, 3, 62, 900).is_none());
        assert!(book.claim(42, 3, 62, 901).is_none());

        assert!(book.retire(second));
        assert!(!book.retire(second));
        assert!(!book.lane_busy(63));
        assert!(!book.engine_busy(900));
        assert!(!book.task_busy(42, 3));
    }

    #[test]
    fn foreign_receipt_with_identical_fields_is_rejected() {
        let mut first = RunBook::default();
        let mut second = RunBook::default();
        let first_ticket = first.claim(5, 1, 4, 77).unwrap();
        let second_ticket = second.claim(5, 1, 4, 77).unwrap();
        assert_eq!(fields(first_ticket), fields(second_ticket));
        assert_ne!(first_ticket, second_ticket);

        assert!(first.is_current(first_ticket));
        assert!(!first.is_current(second_ticket));
        assert!(second.is_current(second_ticket));
        assert!(!second.is_current(first_ticket));
        assert!(!first.retire(second_ticket));
        assert!(first.is_current(first_ticket));
        assert!(!second.retire(first_ticket));
        assert!(second.is_current(second_ticket));
    }

    #[test]
    fn interrupts_coalesce_reasons_with_distinct_receipts_and_reset_on_reuse() {
        let mut book = RunBook::default();
        let first = book.claim(12, 3, 6, 77).unwrap();
        assert_eq!(book.interrupts(first), Some(InterruptSet::default()));

        let preempt = book
            .request_interrupt(first, InterruptReason::Preempt)
            .unwrap();
        let repeated = book
            .request_interrupt(first, InterruptReason::Preempt)
            .unwrap();
        let signal = book
            .request_interrupt(first, InterruptReason::Signal)
            .unwrap();
        assert_eq!(
            book.interrupts(first),
            Some({
                let mut set = InterruptSet::default();
                set.insert(InterruptReason::Preempt);
                set.insert(InterruptReason::Signal);
                set
            })
        );
        assert_eq!(preempt.ticket(), first);
        assert_eq!(preempt.reason(), InterruptReason::Preempt);
        assert_eq!(repeated.reason(), InterruptReason::Preempt);
        assert_eq!(signal.reason(), InterruptReason::Signal);
        assert_eq!(preempt.sequence(), 1);
        assert_eq!(repeated.sequence(), 2);
        assert_eq!(signal.sequence(), 3);
        assert_ne!(preempt, repeated);
        assert_eq!(book.interrupt_retired(preempt), Some(false));

        assert!(book.retire(first));
        assert_eq!(book.interrupts(first), None);
        assert_eq!(book.interrupt_retired(preempt), Some(true));
        assert!(book
            .request_interrupt(first, InterruptReason::Debug)
            .is_none());

        let reused = book.claim(12, 3, 6, 77).unwrap();
        assert_ne!(reused.generation(), first.generation());
        assert_eq!(book.interrupts(reused), Some(InterruptSet::default()));
        let fresh = book
            .request_interrupt(reused, InterruptReason::Invalidate)
            .unwrap();
        assert_eq!(fresh.sequence(), 1);
        assert_eq!(fresh.ticket(), reused);
        assert_eq!(
            book.interrupts(reused),
            Some({
                let mut set = InterruptSet::default();
                set.insert(InterruptReason::Invalidate);
                set
            })
        );
        assert_eq!(book.interrupt_retired(preempt), Some(true));
        assert_eq!(book.interrupt_retired(fresh), Some(false));
    }

    #[test]
    fn interrupt_sequence_overflow_rejects_without_mutation_but_close_still_signals() {
        let mut book = RunBook::default();
        let ticket = book.claim(13, 4, 9, 88).unwrap();
        book.lanes[ticket.lane() as usize].interrupt_sequence = u64::MAX;
        assert!(book
            .request_interrupt(ticket, InterruptReason::Preempt)
            .is_none());
        assert_eq!(book.interrupts(ticket), Some(InterruptSet::default()));
        assert_eq!(
            book.lanes[ticket.lane() as usize].interrupt_sequence,
            u64::MAX
        );

        assert!(book.signal_exit(13, 4));
        let set = book.interrupts(ticket).unwrap();
        assert!(set.contains(InterruptReason::Exit));
        assert!(!set.contains(InterruptReason::Preempt));
        assert_eq!(
            book.lanes[ticket.lane() as usize].interrupt_sequence,
            u64::MAX
        );
    }

    #[test]
    fn foreign_receipts_and_tickets_are_rejected() {
        let mut first = RunBook::default();
        let mut second = RunBook::default();
        let first_ticket = first.claim(5, 1, 4, 77).unwrap();
        let second_ticket = second.claim(5, 1, 4, 77).unwrap();
        assert_eq!(fields(first_ticket), fields(second_ticket));
        let receipt = first
            .request_interrupt(first_ticket, InterruptReason::Signal)
            .unwrap();

        assert_eq!(first.interrupts(second_ticket), None);
        assert!(first
            .request_interrupt(second_ticket, InterruptReason::Debug)
            .is_none());
        assert_eq!(first.interrupt_retired(receipt), Some(false));
        assert_eq!(second.interrupt_retired(receipt), None);
        assert_eq!(
            second.interrupts(second_ticket),
            Some(InterruptSet::default())
        );
        assert!(!second.signal_exit(5, 2));
        assert!(second.interrupts(second_ticket).unwrap().is_empty());
        assert!(second
            .request_interrupt(second_ticket, InterruptReason::Signal)
            .is_some());
        assert_eq!(second.interrupt_retired(receipt), None);
    }

    #[test]
    fn invalid_requests_reject_without_mutation() {
        let mut book = RunBook::default();
        for (tid, epoch, lane, engine) in [
            (0, 1, 0, 1),
            (-1, 1, 0, 1),
            (1, 0, 0, 1),
            (1, 1, 0, 0),
            (1, 1, 64, 1),
            (1, 1, u32::MAX, 1),
        ] {
            assert!(book.claim(tid, epoch, lane, engine).is_none());
        }
        assert!(!book.lane_busy(0));
        assert!(!book.lane_busy(63));
        assert!(!book.lane_busy(64));
        assert!(!book.lane_busy(u32::MAX));
        assert!(!book.engine_busy(0));
        assert!(!book.engine_busy(1));
        assert!(!book.task_busy(0, 1));
        assert!(!book.task_busy(-1, 1));
        assert!(!book.task_busy(1, 0));
        assert!(!book.task_busy(1, 1));

        let ticket = book.claim(1, 1, 63, 1).unwrap();
        assert_eq!(ticket.generation(), 1);
        assert!(book.is_current(ticket));
    }

    #[test]
    fn all_lanes_are_bounded_and_lane_63_is_usable() {
        let mut book = RunBook::default();
        let mut tickets = Vec::with_capacity(LANE_COUNT);
        for lane in 0..LANE_COUNT as u32 {
            tickets.push(
                book.claim(1000 + lane as i32, 1, lane, 5000 + u64::from(lane))
                    .unwrap(),
            );
        }
        for (lane, ticket) in tickets.iter().copied().enumerate() {
            assert!(book.is_current(ticket));
            assert!(book.lane_busy(lane as u32));
            assert!(book.engine_busy(5000 + lane as u64));
            assert!(book.task_busy(1000 + lane as i32, 1));
        }
        assert!(book.is_current(tickets[63]));
        assert!(book.claim(2000, 1, 64, 6000).is_none());
        assert!(book.claim(2000, 1, 0, 6000).is_none());
        assert!(book.claim(2000, 1, 63, 6000).is_none());

        assert!(book.retire(tickets[63]));
        assert!(!book.lane_busy(63));
        assert!(!book.engine_busy(5063));
        assert!(book.lane_busy(0));
        assert!(book.is_current(tickets[0]));
    }

    #[test]
    fn session_counter_rejects_zero_and_saturates_without_wrap() {
        let zero = AtomicU64::new(0);
        assert_eq!(allocate_generation(&zero), None);
        assert_eq!(zero.load(Ordering::Relaxed), 0);

        let fresh = AtomicU64::new(1);
        assert_eq!(allocate_generation(&fresh), Some(1));
        assert_eq!(fresh.load(Ordering::Relaxed), 2);

        let last = AtomicU64::new(u64::MAX - 1);
        assert_eq!(allocate_generation(&last), Some(u64::MAX - 1));
        assert_eq!(last.load(Ordering::Relaxed), u64::MAX);
        assert_eq!(allocate_generation(&last), None);
        assert_eq!(allocate_generation(&last), None);
        assert_eq!(last.load(Ordering::Relaxed), u64::MAX);
    }

    #[test]
    fn local_generation_exhaustion_fails_closed_without_touching_globals() {
        let mut book = RunBook {
            next_generation: u64::MAX - 1,
            ..RunBook::default()
        };
        let ticket = book.claim(1, 1, 0, 10).unwrap();
        assert_eq!(ticket.generation(), u64::MAX - 1);

        assert!(book.claim(2, 1, 1, 20).is_none());
        assert!(!book.lane_busy(1));
        assert!(!book.engine_busy(20));
        assert!(!book.task_busy(2, 1));
        assert!(book.task_busy(1, 1));
        assert!(book.is_current(ticket));
        assert!(book.retire(ticket));

        book.next_generation = 0;
        assert!(book.claim(2, 1, 1, 20).is_none());
        assert!(!book.lane_busy(1));
        assert!(!book.engine_busy(20));
        assert!(!book.task_busy(2, 1));
    }

    #[test]
    fn contention_under_session_mutex_issues_one_ticket() {
        const THREADS: usize = 8;
        let book = Mutex::new(RunBook::default());
        let barrier = Barrier::new(THREADS);
        let winners = std::thread::scope(|scope| {
            let handles: Vec<_> = (0..THREADS)
                .map(|_| {
                    scope.spawn(|| {
                        barrier.wait();
                        book.lock().unwrap().claim(11, 4, 5, 700)
                    })
                })
                .collect();
            handles
                .into_iter()
                .filter_map(|handle| handle.join().unwrap())
                .collect::<Vec<_>>()
        });
        assert_eq!(winners.len(), 1);
        let winner = winners[0];
        let mut book = book.lock().unwrap();
        assert_eq!(fields(winner), (11, 4, 700, 5, 1));
        assert!(book.is_current(winner));
        assert!(book.lane_busy(5));
        assert!(book.engine_busy(700));
        assert!(book.task_busy(11, 4));
        assert!(book.retire(winner));
        assert!(!book.retire(winner));
    }
}
