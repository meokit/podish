//! Shared opt-in stop accounting for the Native and Browser pools.
//!
//! The recorder is a fixed-size, single-owner state machine. Each pool owns
//! one instance; there is no global, singleton, allocation or environment
//! access. Callers serialize access under their existing owner gate and pass
//! monotonic `Instant` observations. The C ABI wrapper in the Native adapter
//! serves `StopTraceV1` snapshots from the same recorded state.
use std::time::Instant;

/// Shared ABI version for `StopTraceV1`.
pub const STOP_TRACE_VERSION: u32 = 1;
/// Fixed size of `StopTraceV1` in bytes.
pub const STOP_TRACE_SIZE: usize = 80;

/// Snapshot phase: the generation is currently active and may still change.
pub const STOP_PHASE_RUNNING: u32 = 1;
/// Snapshot phase: the generation has drained and is the last terminal one.
pub const STOP_PHASE_TERMINAL: u32 = 2;

/// No stop cause has been observed yet (or a normal terminal round uses
/// `STOP_REASON_NORMAL`).
pub const STOP_REASON_NONE: u32 = 0;
/// No stop cause; the round drained through ordinary budget/normal finish.
pub const STOP_REASON_NORMAL: u32 = 1;
/// Service exit or deferred SVC/interrupt observed from a lane or ambient
/// service stop bit.
pub const STOP_REASON_SERVICE: u32 = 2;
/// Fault exit, deferred fault, or owner retry/replay result flags.
pub const STOP_REASON_FAULT_REPLAY: u32 = 3;
/// Explicit wait exit.
pub const STOP_REASON_WAIT: u32 = 4;
/// Urgent ingress/stop result or ambient urgent stop bit.
pub const STOP_REASON_URGENT: u32 = 5;
/// Owner-initiated mode-2 urgent drain.
pub const STOP_REASON_MODE2: u32 = 6;
/// Failure exit/completion invalidated the round.
pub const STOP_REASON_FAILED: u32 = 7;

/// Terminal state for a partial snapshot.
pub const STOP_TERMINAL_NONE: u32 = 0;
/// Terminal state for a successfully drained round.
pub const STOP_TERMINAL_SUCCESS: u32 = 1;
/// Terminal state for a failed or invalidated round.
pub const STOP_TERMINAL_FAILED: u32 = 2;

/// Sentinel for no observed triggering lane (ambient stop flag, owner mode 2
/// or failure without a lane).
pub const STOP_LANE_NONE: u32 = u32::MAX;
/// Sentinel for no logical TID available.
pub const STOP_TID_NONE: i32 = -1;

/// Stable fixed-width snapshot for one pool generation. Every field is
/// fixed-width and no host pointer is exposed.
///
/// `observed_lane` is the completion lane whose result first exposed the
/// cause to the owner when that cause is attributable to a lane; ambient stop
/// flags, mode 2 and untracked failures use `STOP_LANE_NONE` and
/// `STOP_TID_NONE`. `observed_peer_mask` is the active-lane mask excluding the
/// observed lane (all active lanes when no lane is named). `duration_ns` is
/// measured from the first owner-observed cause to drain for a terminal
/// snapshot, or to the snapshot time for a running partial; it is zero when
/// no cause was observed.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct StopTraceV1 {
    pub size: u32,
    pub version: u32,
    pub phase: u32,
    pub reason: u32,
    pub generation: u64,
    pub initial_active_mask: u64,
    pub observed_peer_mask: u64,
    pub remaining_ticket_mask: u64,
    pub duration_ns: u64,
    pub terminal_state: u32,
    pub failed: u32,
    pub observed_lane: u32,
    pub logical_tid: i32,
    pub observed_stop_bits: u32,
    pub failed_lane: u32,
}

const _: () = {
    assert!(STOP_TRACE_VERSION == 1);
    assert!(STOP_TRACE_SIZE == 80);
    assert!(std::mem::size_of::<StopTraceV1>() == STOP_TRACE_SIZE);
    assert!(std::mem::align_of::<StopTraceV1>() == 8);
    assert!(std::mem::offset_of!(StopTraceV1, size) == 0);
    assert!(std::mem::offset_of!(StopTraceV1, version) == 4);
    assert!(std::mem::offset_of!(StopTraceV1, phase) == 8);
    assert!(std::mem::offset_of!(StopTraceV1, reason) == 12);
    assert!(std::mem::offset_of!(StopTraceV1, generation) == 16);
    assert!(std::mem::offset_of!(StopTraceV1, initial_active_mask) == 24);
    assert!(std::mem::offset_of!(StopTraceV1, observed_peer_mask) == 32);
    assert!(std::mem::offset_of!(StopTraceV1, remaining_ticket_mask) == 40);
    assert!(std::mem::offset_of!(StopTraceV1, duration_ns) == 48);
    assert!(std::mem::offset_of!(StopTraceV1, terminal_state) == 56);
    assert!(std::mem::offset_of!(StopTraceV1, failed) == 60);
    assert!(std::mem::offset_of!(StopTraceV1, observed_lane) == 64);
    assert!(std::mem::offset_of!(StopTraceV1, logical_tid) == 68);
    assert!(std::mem::offset_of!(StopTraceV1, observed_stop_bits) == 72);
    assert!(std::mem::offset_of!(StopTraceV1, failed_lane) == 76);
};

/// Reusable reason for a first observed owner-rendezvous cause.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum StopTraceCause {
    Service,
    FaultReplay,
    Wait,
    Urgent,
    Mode2,
    Failed,
}

impl StopTraceCause {
    pub const fn reason(self) -> u32 {
        match self {
            Self::Service => STOP_REASON_SERVICE,
            Self::FaultReplay => STOP_REASON_FAULT_REPLAY,
            Self::Wait => STOP_REASON_WAIT,
            Self::Urgent => STOP_REASON_URGENT,
            Self::Mode2 => STOP_REASON_MODE2,
            Self::Failed => STOP_REASON_FAILED,
        }
    }
}

/// One owner-observed cause and the outstanding state at that observation.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct StopTraceObservation {
    pub cause: StopTraceCause,
    /// Observed triggering lane, or `None` for an ambient stop flag/mode 2.
    pub lane: Option<u32>,
    /// Logical guest TID when the lane is known and available; `STOP_TID_NONE`
    /// otherwise.
    pub logical_tid: i32,
    /// Active lane mask excluding `lane`, or the full active mask when no lane
    /// is named.
    pub peer_mask: u64,
    /// Tracked tickets still outstanding at the observation.
    pub remaining_ticket_mask: u64,
    /// Raw stop bits observed with the cause, if any.
    pub stop_bits: u32,
}

#[derive(Clone, Copy)]
struct CapturedCause {
    reason: u32,
    lane: Option<u32>,
    logical_tid: i32,
    peer_mask: u64,
    remaining_ticket_mask: u64,
    stop_bits: u32,
}

struct ActiveStopTrace {
    generation: u64,
    initial_active_mask: u64,
    cause: Option<CapturedCause>,
    first_observed_at: Option<Instant>,
    failed: bool,
    failed_lane: Option<u32>,
}

/// Fixed-storage per-pool stop recorder shared by Native and Browser owners.
pub struct StopTraceRecorder {
    enabled: bool,
    active: Option<ActiveStopTrace>,
    last_terminal: Option<StopTraceV1>,
}

impl StopTraceRecorder {
    pub const fn new() -> Self {
        Self {
            enabled: false,
            active: None,
            last_terminal: None,
        }
    }

    pub fn is_enabled(&self) -> bool {
        self.enabled
    }

    /// Change opt-in state. The pool wrapper enforces idle; this method also
    /// refuses to change while a generation is active. Changing state clears
    /// retained trace data so re-enabling cannot reveal a stale snapshot.
    pub fn set_enabled(&mut self, enabled: bool) -> bool {
        if self.enabled == enabled {
            return true;
        }
        if self.active.is_some() {
            return false;
        }
        self.enabled = enabled;
        self.last_terminal = None;
        true
    }

    /// Begin recording one active generation. Returns false when disabled,
    /// generation zero, or another generation is already active.
    pub fn begin(&mut self, generation: u64, initial_active_mask: u64) -> bool {
        if !self.enabled || generation == 0 || self.active.is_some() {
            return false;
        }
        self.active = Some(ActiveStopTrace {
            generation,
            initial_active_mask,
            cause: None,
            first_observed_at: None,
            failed: false,
            failed_lane: None,
        });
        true
    }

    /// Record the single initial cause. Later causes are ignored so a
    /// propagated ambient stop bit cannot replace the first observation.
    pub fn observe(&mut self, observation: StopTraceObservation, now: Instant) -> bool {
        let Some(active) = self.active.as_mut() else {
            return false;
        };
        if active.cause.is_some() {
            return false;
        }
        let (lane, logical_tid) = normalize_lane(observation.lane, observation.logical_tid);
        active.cause = Some(CapturedCause {
            reason: observation.cause.reason(),
            lane,
            logical_tid,
            peer_mask: observation.peer_mask,
            remaining_ticket_mask: observation.remaining_ticket_mask,
            stop_bits: observation.stop_bits,
        });
        active.first_observed_at = Some(now);
        true
    }

    /// Record a failed completion. Failure is always tracked separately; if no
    /// cause was observed yet, the failure becomes the initial cause.
    ///
    /// When there was no earlier cause, the failure cause carries `lane` (or
    /// `STOP_LANE_NONE` when no completion lane is attributable) and its
    /// normalized TID; callers must pass `STOP_TID_NONE` when the request was
    /// not validated as a live task. `mark_failed` uses this with no lane and
    /// zero masks so an owner-detected failure without a lane records
    /// `STOP_REASON_FAILED`, `STOP_LANE_NONE`, `STOP_TID_NONE` and
    /// `failed_lane = STOP_LANE_NONE` unless a lane was supplied.
    pub fn observe_failure(
        &mut self,
        lane: Option<u32>,
        logical_tid: i32,
        peer_mask: u64,
        remaining_ticket_mask: u64,
        stop_bits: u32,
        now: Instant,
    ) -> bool {
        let Some(active) = self.active.as_mut() else {
            return false;
        };
        active.failed = true;
        if lane.is_some() && active.failed_lane.is_none() {
            active.failed_lane = lane;
        }
        if active.cause.is_none() {
            let (lane, logical_tid) = normalize_lane(lane, logical_tid);
            active.cause = Some(CapturedCause {
                reason: STOP_REASON_FAILED,
                lane,
                logical_tid,
                peer_mask,
                remaining_ticket_mask,
                stop_bits,
            });
            active.first_observed_at = Some(now);
        }
        true
    }

    /// Mark a failure that did not come with lane attribution. Preserves any
    /// earlier cause and any previously recorded failed lane.
    pub fn mark_failed(&mut self, lane: Option<u32>, now: Instant) -> bool {
        self.observe_failure(lane, STOP_TID_NONE, 0, 0, 0, now)
    }

    /// Finish the active generation and retain its terminal snapshot as the
    /// last terminal generation. `failed` folds in any owner round failure.
    /// With no observed cause, a successful generation reports NORMAL and a
    /// failed one reports FAILED with no observed lane.
    pub fn finish(&mut self, generation: u64, failed: bool, now: Instant) -> bool {
        if !self.enabled || generation == 0 {
            return false;
        }
        let Some(active) = self.active.as_ref() else {
            return false;
        };
        if active.generation != generation {
            return false;
        }
        let Some(active) = self.active.take() else {
            return false;
        };
        let failed = failed || active.failed;
        let default_reason = if failed {
            STOP_REASON_FAILED
        } else {
            STOP_REASON_NORMAL
        };
        let terminal_state = if failed {
            STOP_TERMINAL_FAILED
        } else {
            STOP_TERMINAL_SUCCESS
        };
        let snapshot = build_snapshot(
            &active,
            STOP_PHASE_TERMINAL,
            default_reason,
            terminal_state,
            failed,
            now,
        );
        self.last_terminal = Some(snapshot);
        true
    }

    /// Copy the current partial snapshot for the active generation or the
    /// retained terminal snapshot for the last terminal generation. Returns
    /// `None` when disabled or the generation is stale/foreign.
    pub fn snapshot(&self, generation: u64, now: Instant) -> Option<StopTraceV1> {
        if !self.enabled || generation == 0 {
            return None;
        }
        if let Some(active) = &self.active {
            if active.generation == generation {
                return Some(build_snapshot(
                    active,
                    STOP_PHASE_RUNNING,
                    STOP_REASON_NONE,
                    STOP_TERMINAL_NONE,
                    active.failed,
                    now,
                ));
            }
        }
        self.last_terminal
            .filter(|snapshot| snapshot.generation == generation)
    }
}

impl Default for StopTraceRecorder {
    fn default() -> Self {
        Self::new()
    }
}

fn build_snapshot(
    active: &ActiveStopTrace,
    phase: u32,
    default_reason: u32,
    terminal_state: u32,
    failed: bool,
    now: Instant,
) -> StopTraceV1 {
    let (reason, observed_lane, logical_tid, peer_mask, remaining, stop_bits, start) =
        match active.cause {
            Some(cause) => (
                cause.reason,
                cause.lane.unwrap_or(STOP_LANE_NONE),
                cause.logical_tid,
                cause.peer_mask,
                cause.remaining_ticket_mask,
                cause.stop_bits,
                active.first_observed_at,
            ),
            None => (
                default_reason,
                STOP_LANE_NONE,
                STOP_TID_NONE,
                0,
                0,
                0,
                active.first_observed_at,
            ),
        };
    let duration_ns = match start {
        Some(start) => elapsed_ns(start, now),
        None => 0,
    };
    StopTraceV1 {
        size: STOP_TRACE_SIZE as u32,
        version: STOP_TRACE_VERSION,
        phase,
        reason,
        generation: active.generation,
        initial_active_mask: active.initial_active_mask,
        observed_peer_mask: peer_mask,
        remaining_ticket_mask: remaining,
        duration_ns,
        terminal_state,
        failed: u32::from(failed),
        observed_lane,
        logical_tid,
        observed_stop_bits: stop_bits,
        failed_lane: active.failed_lane.unwrap_or(STOP_LANE_NONE),
    }
}

fn normalize_lane(lane: Option<u32>, logical_tid: i32) -> (Option<u32>, i32) {
    match lane {
        Some(lane) => (
            Some(lane),
            if logical_tid > 0 {
                logical_tid
            } else {
                STOP_TID_NONE
            },
        ),
        None => (None, STOP_TID_NONE),
    }
}

fn elapsed_ns(start: Instant, end: Instant) -> u64 {
    let nanos = end.saturating_duration_since(start).as_nanos();
    if nanos > u128::from(u64::MAX) {
        u64::MAX
    } else {
        nanos as u64
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::Duration;

    fn observation(cause: StopTraceCause, lane: Option<u32>, tid: i32) -> StopTraceObservation {
        StopTraceObservation {
            cause,
            lane,
            logical_tid: tid,
            peer_mask: 0b101,
            remaining_ticket_mask: 0b001,
            stop_bits: 1,
        }
    }

    #[test]
    fn duration_uses_first_observed_and_drain_instants() {
        let base = Instant::now();
        let mut recorder = StopTraceRecorder::new();
        assert!(recorder.set_enabled(true));
        assert!(recorder.begin(7, 0b101));
        assert!(recorder.observe(observation(StopTraceCause::Service, Some(2), 4242), base,));
        assert!(!recorder.observe(
            observation(StopTraceCause::Mode2, None, STOP_TID_NONE),
            base + Duration::from_nanos(50),
        ));
        let partial = recorder
            .snapshot(7, base + Duration::from_nanos(250))
            .expect("partial snapshot");
        assert_eq!(partial.phase, STOP_PHASE_RUNNING);
        assert_eq!(partial.reason, STOP_REASON_SERVICE);
        assert_eq!(partial.duration_ns, 250);
        assert_eq!(partial.observed_lane, 2);
        assert_eq!(partial.logical_tid, 4242);
        assert_eq!(partial.terminal_state, STOP_TERMINAL_NONE);
        assert!(recorder.finish(7, false, base + Duration::from_nanos(900)));
        let terminal = recorder
            .snapshot(7, base + Duration::from_nanos(99_999))
            .expect("terminal snapshot");
        assert_eq!(terminal.phase, STOP_PHASE_TERMINAL);
        assert_eq!(terminal.reason, STOP_REASON_SERVICE);
        assert_eq!(terminal.duration_ns, 900);
        assert_eq!(terminal.terminal_state, STOP_TERMINAL_SUCCESS);
        assert_eq!(terminal.failed, 0);
    }

    #[test]
    fn initial_failure_and_later_failure_have_defined_attribution() {
        let base = Instant::now();
        let mut recorder = StopTraceRecorder::new();
        assert!(recorder.set_enabled(true));
        assert!(recorder.begin(11, 0b11));
        assert!(recorder.observe_failure(Some(1), STOP_TID_NONE, 0b001, 0b001, 0, base,));
        assert!(!recorder.observe(
            observation(StopTraceCause::Service, Some(0), 9),
            base + Duration::from_nanos(5),
        ));
        let partial = recorder
            .snapshot(11, base + Duration::from_nanos(10))
            .expect("partial");
        assert_eq!(partial.reason, STOP_REASON_FAILED);
        assert_eq!(partial.observed_lane, 1);
        assert_eq!(partial.logical_tid, STOP_TID_NONE);
        assert_eq!(partial.observed_peer_mask, 0b001);
        assert_eq!(partial.remaining_ticket_mask, 0b001);
        assert_eq!(partial.failed, 1);
        assert_eq!(partial.failed_lane, 1);
        assert_eq!(partial.duration_ns, 10);
        assert!(recorder.finish(11, true, base + Duration::from_nanos(40)));
        let terminal = recorder
            .snapshot(11, base + Duration::from_nanos(100))
            .expect("terminal");
        assert_eq!(terminal.reason, STOP_REASON_FAILED);
        assert_eq!(terminal.observed_lane, 1);
        assert_eq!(terminal.terminal_state, STOP_TERMINAL_FAILED);
        assert_eq!(terminal.failed, 1);
        assert_eq!(terminal.failed_lane, 1);
        assert_eq!(terminal.duration_ns, 40);

        assert!(recorder.set_enabled(true));
        assert!(recorder.begin(12, 0b101));
        assert!(recorder.mark_failed(None, base));
        let failed = recorder
            .snapshot(12, base + Duration::from_nanos(1))
            .expect("failed partial");
        assert_eq!(failed.reason, STOP_REASON_FAILED);
        assert_eq!(failed.observed_lane, STOP_LANE_NONE);
        assert_eq!(failed.logical_tid, STOP_TID_NONE);
        assert_eq!(failed.observed_peer_mask, 0);
        assert_eq!(failed.remaining_ticket_mask, 0);
        assert_eq!(failed.failed, 1);
        assert_eq!(failed.failed_lane, STOP_LANE_NONE);
        assert!(recorder.finish(12, true, base + Duration::from_nanos(2)));

        assert!(recorder.begin(13, 0b11));
        assert!(recorder.observe(observation(StopTraceCause::Service, Some(0), 17), base,));
        assert!(recorder.observe_failure(None, STOP_TID_NONE, 0, 0, 0, base));
        assert!(recorder.finish(13, true, base + Duration::from_nanos(7)));
        let later = recorder
            .snapshot(13, base + Duration::from_nanos(100))
            .expect("later failure terminal");
        assert_eq!(later.reason, STOP_REASON_SERVICE);
        assert_eq!(later.observed_lane, 0);
        assert_eq!(later.logical_tid, 17);
        assert_eq!(later.failed, 1);
        assert_eq!(later.failed_lane, STOP_LANE_NONE);
        assert_eq!(later.terminal_state, STOP_TERMINAL_FAILED);
        assert_eq!(later.duration_ns, 7);
    }

    #[test]
    fn no_cause_terminal_distinguishes_normal_and_failed() {
        let base = Instant::now();
        let mut recorder = StopTraceRecorder::new();
        assert!(recorder.set_enabled(true));
        assert!(recorder.begin(21, 0));
        let partial = recorder
            .snapshot(21, base + Duration::from_secs(5))
            .expect("partial");
        assert_eq!(partial.reason, STOP_REASON_NONE);
        assert_eq!(partial.duration_ns, 0);
        assert!(recorder.finish(21, false, base + Duration::from_secs(9)));
        let normal = recorder
            .snapshot(21, base + Duration::from_secs(10))
            .expect("normal");
        assert_eq!(normal.reason, STOP_REASON_NORMAL);
        assert_eq!(normal.duration_ns, 0);
        assert_eq!(normal.terminal_state, STOP_TERMINAL_SUCCESS);
        assert_eq!(normal.failed, 0);

        assert!(recorder.begin(22, 0b1));
        assert!(recorder.finish(22, true, base + Duration::from_secs(9)));
        let failed = recorder
            .snapshot(22, base + Duration::from_secs(10))
            .expect("failed");
        assert_eq!(failed.reason, STOP_REASON_FAILED);
        assert_eq!(failed.observed_lane, STOP_LANE_NONE);
        assert_eq!(failed.duration_ns, 0);
        assert_eq!(failed.terminal_state, STOP_TERMINAL_FAILED);
        assert_eq!(failed.failed, 1);
        assert_eq!(failed.failed_lane, STOP_LANE_NONE);
    }
}
