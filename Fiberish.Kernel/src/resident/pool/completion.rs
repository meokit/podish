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

    pub(super) fn take_any(&mut self, pool: u64) -> Option<TrackedCompletion> {
        if self.ready == 0 {
            return None;
        }
        let lane = self.ready.trailing_zeros() as usize;
        self.take_ready(lane, pool)
    }

    pub(super) fn take_any_into(&mut self, pool: u64, out: &mut [TrackedCompletion]) -> usize {
        let mut count = 0;
        while count < out.len() && self.ready != 0 {
            let lane = self.ready.trailing_zeros() as usize;
            let Some(completion) = self.take_ready(lane, pool) else {
                break;
            };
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

    /// True when every tracked lane has neither an active job nor an
    /// unconsumed completion payload.
    pub(super) fn is_drained(&self) -> bool {
        self.active == 0 && self.ready == 0
    }
}
