//! Bounded tracked-job completion slots shared by every pool host.
//!
//! Each lane owns at most one tracked job and one unconsumed terminal result.
//! Submission generations are monotonic per lane and independent of worker
//! resume tokens. All storage is allocated once when the pool is created; the
//! submission, completion and take paths allocate nothing.

/// Identity of one accepted tracked submission. It cannot be constructed
/// outside the pool, and it is rejected once another submission or epoch
/// state has replaced the lane's job.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct TrackedTicket {
    pub(super) pool: u64,
    pub(super) lane: u32,
    pub(super) generation: u64,
}

impl TrackedTicket {
    pub fn pool_generation(self) -> u64 {
        self.pool
    }

    pub fn lane(self) -> u32 {
        self.lane
    }

    pub fn submission_generation(self) -> u64 {
        self.generation
    }
}

#[repr(u8)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum CompletionPhase {
    Completed,
    Stopped,
    Failed,
}

/// Terminal result of a tracked job, delivered exactly once.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct TrackedCompletion {
    pub ticket: TrackedTicket,
    pub payload: usize,
    pub phase: CompletionPhase,
}

impl TrackedCompletion {
    pub fn ticket(self) -> TrackedTicket {
        self.ticket
    }

    pub fn pool_generation(self) -> u64 {
        self.ticket.pool
    }

    pub fn lane(self) -> u32 {
        self.ticket.lane
    }

    pub fn submission_generation(self) -> u64 {
        self.ticket.generation
    }

    pub fn payload(self) -> usize {
        self.payload
    }

    pub fn phase(self) -> CompletionPhase {
        self.phase
    }
}

#[derive(Clone, Copy, Debug)]
enum Slot {
    Empty,
    Active {
        generation: u64,
        payload: usize,
    },
    Ready {
        generation: u64,
        payload: usize,
        phase: CompletionPhase,
    },
}

struct LaneState {
    next: u64,
    slot: Slot,
}

pub(super) struct CompletionBook {
    lanes: Box<[LaneState]>,
    ready: u64,
    active: u64,
    /// First lane considered by the next `take_any` / `take_any_into` scan.
    /// Always in `0..64`; scans rotate through the bit mask and wrap at 64.
    cursor: u32,
}

impl CompletionBook {
    pub(super) fn new(lanes: usize) -> Self {
        debug_assert!((1..=64).contains(&lanes));
        Self {
            lanes: (0..lanes)
                .map(|_| LaneState {
                    next: 0,
                    slot: Slot::Empty,
                })
                .collect::<Vec<_>>()
                .into_boxed_slice(),
            ready: 0,
            active: 0,
            cursor: 0,
        }
    }

    pub(super) fn is_empty(&self, lane: usize) -> bool {
        self.lanes
            .get(lane)
            .is_some_and(|state| matches!(state.slot, Slot::Empty))
    }

    pub(super) fn next_generation(&self, lane: usize) -> Option<u64> {
        self.lanes.get(lane)?.next.checked_add(1)
    }

    pub(super) fn activate(&mut self, lane: usize, generation: u64, payload: usize) -> bool {
        let Some(state) = self.lanes.get_mut(lane) else {
            return false;
        };
        if !matches!(state.slot, Slot::Empty) || state.next.checked_add(1) != Some(generation) {
            return false;
        }
        state.next = generation;
        state.slot = Slot::Active {
            generation,
            payload,
        };
        self.active |= 1u64 << lane;
        true
    }

    /// Move an active job to its terminal slot. A repeated or stale terminal
    /// publication has no effect on a ready or consumed slot.
    pub(super) fn complete(&mut self, lane: usize, phase: CompletionPhase) -> bool {
        let Some(state) = self.lanes.get_mut(lane) else {
            return false;
        };
        let Slot::Active {
            generation,
            payload,
        } = state.slot
        else {
            return false;
        };
        state.slot = Slot::Ready {
            generation,
            payload,
            phase,
        };
        let bit = 1u64 << lane;
        self.active &= !bit;
        self.ready |= bit;
        true
    }

    pub(super) fn take_ticket(
        &mut self,
        pool: u64,
        ticket: TrackedTicket,
    ) -> Option<TrackedCompletion> {
        if ticket.pool != pool {
            return None;
        }
        let lane = ticket.lane as usize;
        let state = self.lanes.get_mut(lane)?;
        let Slot::Ready {
            generation,
            payload,
            phase,
        } = state.slot
        else {
            return None;
        };
        if generation != ticket.generation {
            return None;
        }
        state.slot = Slot::Empty;
        self.ready &= !(1u64 << lane);
        Some(TrackedCompletion {
            ticket,
            payload,
            phase,
        })
    }

    /// Find the next ready lane at or after the rotating cursor, wrapping
    /// once across all 64 bits. The ready mask only sets lane bits below
    /// `lanes.len()`, so rotating the `u64` is constant time for both sparse
    /// and dense pools and handles lane 63 -> lane 0 without a shift-by-64.
    fn next_ready_lane(&self) -> Option<usize> {
        if self.ready == 0 {
            return None;
        }
        let start = self.cursor & 63;
        let offset = self.ready.rotate_right(start).trailing_zeros();
        let lane = ((start + offset) & 63) as usize;
        Some(lane)
    }

    fn advance_cursor(&mut self, lane: usize) {
        self.cursor = if lane == 63 { 0 } else { (lane as u32) + 1 };
    }

    pub(super) fn take_any(&mut self, pool: u64) -> Option<TrackedCompletion> {
        let lane = self.next_ready_lane()?;
        let completion = self.take_ready(lane, pool)?;
        self.advance_cursor(lane);
        Some(completion)
    }

    pub(super) fn take_any_into(&mut self, pool: u64, out: &mut [TrackedCompletion]) -> usize {
        let mut count = 0;
        while count < out.len() {
            let Some(lane) = self.next_ready_lane() else {
                break;
            };
            let Some(completion) = self.take_ready(lane, pool) else {
                break;
            };
            self.advance_cursor(lane);
            out[count] = completion;
            count += 1;
        }
        count
    }

    fn take_ready(&mut self, lane: usize, pool: u64) -> Option<TrackedCompletion> {
        let state = self.lanes.get_mut(lane)?;
        let Slot::Ready {
            generation,
            payload,
            phase,
        } = state.slot
        else {
            self.ready &= !(1u64 << lane);
            return None;
        };
        state.slot = Slot::Empty;
        self.ready &= !(1u64 << lane);
        Some(TrackedCompletion {
            ticket: TrackedTicket {
                pool,
                lane: lane as u32,
                generation,
            },
            payload,
            phase,
        })
    }

    pub(super) fn has_ready(&self) -> bool {
        self.ready != 0
    }

    pub(super) fn has_active(&self) -> bool {
        self.active != 0
    }

    pub(super) fn active_mask(&self) -> u64 {
        self.active
    }

    /// Lanes whose terminal result is stored but has not been consumed by
    /// `take_any`, `take_any_into` or `try_take`. Independent of the active
    /// mask: a ready lane is never executing.
    pub(super) fn ready_mask(&self) -> u64 {
        self.ready
    }

    /// True when every tracked lane has neither an active job nor an
    /// unconsumed completion payload.
    pub(super) fn is_drained(&self) -> bool {
        self.active == 0 && self.ready == 0
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const POOL: u64 = 7;

    fn ticket(lane: usize, generation: u64) -> TrackedTicket {
        TrackedTicket {
            pool: POOL,
            lane: lane as u32,
            generation,
        }
    }

    fn activate(book: &mut CompletionBook, lane: usize, payload: usize) -> TrackedTicket {
        let generation = book.next_generation(lane).expect("lane generation");
        assert!(book.activate(lane, generation, payload));
        ticket(lane, generation)
    }

    fn ready(book: &mut CompletionBook, lane: usize, phase: CompletionPhase) -> TrackedTicket {
        let ticket = activate(book, lane, lane * 10 + 1);
        assert!(book.complete(lane, phase));
        ticket
    }

    fn dummy_completion() -> TrackedCompletion {
        TrackedCompletion {
            ticket: ticket(0, 0),
            payload: 0,
            phase: CompletionPhase::Completed,
        }
    }

    #[test]
    fn continuously_republished_low_lane_rotates_through_all_ready_lanes() {
        let mut book = CompletionBook::new(4);
        for lane in 0..4 {
            let _ = ready(&mut book, lane, CompletionPhase::Completed);
        }
        let mut lanes = Vec::new();
        for _ in 0..16 {
            let completion = book.take_any(POOL).expect("ready completion");
            lanes.push(completion.lane());
            // Lane zero is immediately republished every time; no lane may
            // stay ready for longer than one full rotation.
            let _ = ready(
                &mut book,
                completion.lane() as usize,
                CompletionPhase::Completed,
            );
        }
        for round in 0..4 {
            assert_eq!(&lanes[round * 4..round * 4 + 4], &[0, 1, 2, 3]);
        }
    }

    #[test]
    fn sparse_ready_mask_rotates_and_wraps_without_scanning_empty_lanes() {
        let mut book = CompletionBook::new(64);
        let _ = ready(&mut book, 37, CompletionPhase::Completed);
        assert_eq!(book.take_any(POOL).unwrap().lane(), 37);

        let _ = ready(&mut book, 5, CompletionPhase::Completed);
        assert_eq!(book.take_any(POOL).unwrap().lane(), 5);

        let _ = ready(&mut book, 37, CompletionPhase::Completed);
        let _ = ready(&mut book, 5, CompletionPhase::Completed);
        // Cursor is past lane 5; the next ready lane at or after 6 is 37,
        // then the scan wraps to 5.
        assert_eq!(book.take_any(POOL).unwrap().lane(), 37);
        assert_eq!(book.take_any(POOL).unwrap().lane(), 5);
        assert!(book.take_any(POOL).is_none());

        let mut one = CompletionBook::new(1);
        let _ = ready(&mut one, 0, CompletionPhase::Completed);
        assert_eq!(one.take_any(POOL).unwrap().lane(), 0);
        let _ = ready(&mut one, 0, CompletionPhase::Completed);
        assert_eq!(one.take_any(POOL).unwrap().lane(), 0);
    }

    #[test]
    fn sixty_four_lanes_take_one_and_multi_take_wrap_cleanly() {
        let mut book = CompletionBook::new(64);
        for lane in 0..64 {
            let _ = ready(&mut book, lane, CompletionPhase::Completed);
        }
        let mut out = vec![dummy_completion(); 64];
        assert_eq!(book.take_any_into(POOL, &mut out), 64);
        assert_eq!(
            out.iter().map(|entry| entry.lane()).collect::<Vec<_>>(),
            (0..64).collect::<Vec<_>>()
        );
        assert!(!book.has_ready());

        // Cursor wrapped from lane 63 to lane 0.
        let _ = ready(&mut book, 63, CompletionPhase::Stopped);
        let _ = ready(&mut book, 0, CompletionPhase::Completed);
        assert_eq!(book.take_any(POOL).unwrap().lane(), 0);
        assert_eq!(book.take_any(POOL).unwrap().lane(), 63);

        // Taking lane 63 again leaves the cursor at zero for the next lane 0.
        let _ = ready(&mut book, 63, CompletionPhase::Completed);
        let _ = ready(&mut book, 0, CompletionPhase::Completed);
        assert_eq!(book.take_any(POOL).unwrap().lane(), 0);
        assert_eq!(book.take_any(POOL).unwrap().lane(), 63);
        assert_eq!(book.cursor, 0);
        assert!(book.take_any(POOL).is_none());
    }

    #[test]
    fn multi_take_rotates_across_ready_lanes_and_resubmissions() {
        let mut book = CompletionBook::new(8);
        for lane in [0, 2, 5, 7] {
            let _ = ready(&mut book, lane, CompletionPhase::Completed);
        }
        let mut out = [dummy_completion(); 3];
        assert_eq!(book.take_any_into(POOL, &mut out[..2]), 2);
        assert_eq!([out[0].lane(), out[1].lane()], [0, 2]);

        let _ = ready(&mut book, 0, CompletionPhase::Completed);
        assert_eq!(book.take_any_into(POOL, &mut out[..2]), 2);
        assert_eq!([out[0].lane(), out[1].lane()], [5, 7]);

        assert_eq!(book.take_any_into(POOL, &mut out[..1]), 1);
        assert_eq!(out[0].lane(), 0);
        assert!(!book.has_ready());
    }

    #[test]
    fn pending_resubmit_stop_and_ticket_specific_stale_protection_remain_intact() {
        let mut book = CompletionBook::new(4);
        let first = activate(&mut book, 0, 10);
        let stopped = activate(&mut book, 1, 11);
        assert!(book.take_any(POOL).is_none());
        assert!(book.take_ticket(POOL, stopped).is_none());

        assert!(book.complete(1, CompletionPhase::Stopped));
        let completion = book.take_any(POOL).expect("stopped lane");
        assert_eq!(completion.lane(), 1);
        assert_eq!(completion.payload(), 11);
        assert_eq!(completion.phase(), CompletionPhase::Stopped);
        assert!(book.take_any(POOL).is_none());

        // Resubmitting lane 1 must use a fresh generation and still rotates
        // fairly behind the older completed lane 0.
        let fresh = activate(&mut book, 1, 12);
        assert!(book.complete(1, CompletionPhase::Completed));
        assert!(book.complete(0, CompletionPhase::Failed));
        let failed = book.take_any(POOL).expect("wrapped to lane 0");
        assert_eq!(failed.ticket(), first);
        assert_eq!(failed.phase(), CompletionPhase::Failed);
        let resubmitted = book.take_any(POOL).expect("fresh lane 1");
        assert_eq!(resubmitted.ticket(), fresh);

        // Stale tickets, wrong pools and repeated delivery are rejected.
        assert!(book.take_ticket(POOL, stopped).is_none());
        assert!(book.take_ticket(POOL + 1, fresh).is_none());
        let next = activate(&mut book, 0, 13);
        assert!(book.complete(0, CompletionPhase::Stopped));
        assert!(book.take_ticket(POOL, first).is_none());
        let current = book.take_ticket(POOL, next).expect("current ticket");
        assert_eq!(current.lane(), 0);
        assert_eq!(current.payload(), 13);
        assert!(book.take_ticket(POOL, next).is_none());
        assert!(book.take_any(POOL).is_none());
    }
}
