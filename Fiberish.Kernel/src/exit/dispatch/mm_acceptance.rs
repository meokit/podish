//! B32b acceptance tests for controlled same-MM memory pauses.
//!
//! Cover the public `DispatchGroup::pause_memory` admission, target mask,
//! interrupt and idle-notification contract. Do not claim TLB synchronization
//! or real guest memory mutation.

use crate::resident::{
    DispatchSession, Disposition, IdleWait, InterruptReason, MemoryPause, ReadySpec, RunTicket,
    WaitOutcome,
};
use std::sync::mpsc::{self, SyncSender};
use std::sync::Arc;
use std::thread::{self, ScopedJoinHandle, ThreadId};
use std::time::Duration;

const NOW: i64 = 0;
const WAIT: Duration = Duration::from_secs(5);

fn spec(allowed: u64, rank: i32, order: i64) -> ReadySpec {
    ReadySpec {
        allowed,
        rank,
        since: NOW,
        order,
    }
}

fn assert_send_sync<T: Send + Sync>() {}

fn check_ticket(ticket: RunTicket, tid: i32, engine: u64, lane: u32) {
    assert_eq!(ticket.tid(), tid);
    assert_eq!(ticket.engine(), engine);
    assert_eq!(ticket.lane(), lane);
    assert_ne!(ticket.epoch(), 0);
    assert_ne!(ticket.generation(), 0);
}

fn interrupted(session: &DispatchSession, ticket: RunTicket) {
    assert!(session
        .interrupts(ticket)
        .expect("live ticket")
        .contains(InterruptReason::Invalidate));
}

fn clean(session: &DispatchSession, ticket: RunTicket) {
    assert!(session.interrupts(ticket).expect("live ticket").is_empty());
}

fn no_eligible(session: &DispatchSession, lane: u32) {
    assert_eq!(
        session.run_ready(lane, 1, || NOW, |_| panic!("blocked task ran")),
        0
    );
}

fn quiet(idle: &IdleWait) {
    assert_eq!(idle.recheck(), Ok(None), "unexpected idle notification");
    assert_eq!(idle.wait(Duration::ZERO), WaitOutcome::TimedOut);
}

fn send<T: std::fmt::Debug>(tx: &SyncSender<T>, value: T) {
    tx.try_send(value).expect("bounded gate send");
}

/// One real worker thread holding a claimed ticket inside a bounded callback.
struct Hold<'scope> {
    ticket: RunTicket,
    thread: ThreadId,
    release: SyncSender<Disposition>,
    join: Option<ScopedJoinHandle<'scope, u32>>,
}

fn hold<'scope, 'env>(
    scope: &'scope thread::Scope<'scope, 'env>,
    session: &Arc<DispatchSession>,
    lane: u32,
) -> Hold<'scope> {
    let (ticket_tx, ticket_rx) = mpsc::sync_channel::<(RunTicket, ThreadId)>(1);
    let (release_tx, release_rx) = mpsc::sync_channel::<Disposition>(1);
    let runner = Arc::clone(session);
    let join = scope.spawn(move || {
        runner.run_ready(
            lane,
            1,
            || NOW,
            |ticket| {
                send(&ticket_tx, (ticket, thread::current().id()));
                match release_rx.recv_timeout(WAIT) {
                    Ok(disposition) => disposition,
                    Err(mpsc::RecvTimeoutError::Disconnected) => Disposition::Exit,
                    Err(mpsc::RecvTimeoutError::Timeout) => panic!("held callback timed out"),
                }
            },
        )
    });
    let (ticket, thread) = ticket_rx
        .recv_timeout(WAIT)
        .expect("worker did not claim a task");
    Hold {
        ticket,
        thread,
        release: release_tx,
        join: Some(join),
    }
}

impl Hold<'_> {
    fn held(&self, session: &DispatchSession) {
        assert!(session.interrupts(self.ticket).is_some(), "ticket retired");
    }

    fn finish(mut self, disposition: Disposition) {
        let join = self.join.take().expect("worker already joined");
        send(&self.release, disposition);
        let ran = join.join().expect("held worker panicked");
        assert_eq!(ran, 1, "held worker did not run exactly once");
    }
}

impl Drop for Hold<'_> {
    fn drop(&mut self) {
        if let Some(join) = self.join.take() {
            let _ = self.release.try_send(Disposition::Exit);
            let _ = join.join();
        }
    }
}

#[test]
fn same_mm_pause_tracks_exact_targets_through_partial_retirement_and_lane_reuse() {
    assert_send_sync::<MemoryPause>();
    let session = Arc::new(DispatchSession::default());
    let group_a = session.create_group(10).expect("group A");
    let group_b = session.create_group(20).expect("group B");
    let _a1 = group_a.admit(1, 101, spec(1 << 0, 100, 0)).expect("A1");
    let _a2 = group_a.admit(2, 102, spec(1 << 1, 100, 1)).expect("A2");
    let _b1 = group_b.admit(3, 103, spec(1 << 2, 100, 0)).expect("B1");
    thread::scope(|scope| {
        let a1 = hold(scope, &session, 0);
        let a2 = hold(scope, &session, 1);
        let b1 = hold(scope, &session, 2);
        check_ticket(a1.ticket, 1, 101, 0);
        check_ticket(a2.ticket, 2, 102, 1);
        check_ticket(b1.ticket, 3, 103, 2);
        assert!(
            a1.thread != a2.thread && a1.thread != b1.thread && a2.thread != b1.thread,
            "targets must use distinct worker threads"
        );
        let pause = group_a.pause_memory().expect("pause A");
        assert_eq!(pause.target_mask(), 0b11);
        assert_eq!(pause.remaining_mask(), 0b11);
        assert!(!pause.is_drained());
        assert!(group_a.pause_memory().is_none(), "second pause of same MM");
        interrupted(&session, a1.ticket);
        interrupted(&session, a2.ticket);
        clean(&session, b1.ticket);
        a1.held(&session);
        a2.held(&session);
        b1.held(&session);
        // Retire only A1: its physical lane frees, A2 stays a target.
        let a1_ticket = a1.ticket;
        a1.finish(Disposition::Exit);
        assert_eq!(session.interrupts(a1_ticket), None);
        assert_eq!(pause.remaining_mask(), 0b10);
        assert_eq!(pause.target_mask(), 0b11);
        assert!(!pause.is_drained());
        // An unrelated MM task reuses lane 0 before A2 retires.
        let _b2 = group_b.admit(4, 104, spec(1 << 0, 100, 0)).expect("B2");
        let b2 = hold(scope, &session, 0);
        check_ticket(b2.ticket, 4, 104, 0);
        assert_eq!(pause.remaining_mask(), 0b10, "mask followed lane reuse");
        clean(&session, b2.ticket);
        b2.finish(Disposition::Exit);
        b1.held(&session);
        let a2_ticket = a2.ticket;
        a2.finish(Disposition::Exit);
        assert_eq!(pause.remaining_mask(), 0);
        assert!(pause.is_drained());
        assert_eq!(pause.target_mask(), 0b11);
        assert_eq!(session.interrupts(a2_ticket), None);
        drop(pause);
        b1.finish(Disposition::Exit);
    });
}

#[test]
fn drained_pause_blocks_admission_and_notifies_only_allowed_idle_lanes_on_release() {
    let session = Arc::new(DispatchSession::default());
    let group_a = session.create_group(30).expect("group A");
    let group_b = session.create_group(31).expect("group B");
    let a_park = group_a.admit(2, 2, spec(0b10, 60, 1)).expect("parked A");
    assert_eq!(session.run_ready(1, 1, || NOW, |_| Disposition::Park), 1);
    let _a_hold = group_a.admit(1, 1, spec(0b11, 50, 0)).expect("held A");
    thread::scope(|scope| {
        let held_a = hold(scope, &session, 0);
        let old_ticket = held_a.ticket;
        let old_thread = held_a.thread;
        check_ticket(old_ticket, 1, 1, 0);
        let pause = group_a.pause_memory().expect("pause A");
        assert_eq!(pause.target_mask(), 0b01);
        assert_eq!(pause.remaining_mask(), 0b01);
        interrupted(&session, old_ticket);
        // A ready same-MM task is blocked and must not make lane 1 ineligible.
        let a_hi = group_a.admit(3, 3, spec(0b110, 100, 0)).expect("A hi");
        let idle1 = session.arm_idle(1, NOW).expect("blocked A is not eligible");
        let idle4 = session.arm_idle(4, NOW).expect("lane 4 idle");
        let a_late = group_a.admit(4, 4, spec(0b10, 10, 1)).expect("A late");
        quiet(&idle1);
        // Woken same-MM task stays blocked and silent.
        assert!(a_park.wake(NOW));
        quiet(&idle1);
        assert!(group_a.pause_memory().is_none());
        // Lower-rank unrelated B proceeds while higher-rank A is blocked.
        let _b = group_b.admit(5, 5, spec(0b100, 0, 0)).expect("B");
        let b = hold(scope, &session, 2);
        check_ticket(b.ticket, 5, 5, 2);
        clean(&session, b.ticket);
        b.finish(Disposition::Exit);
        // Requeued same-MM task stays ready, silent and unadmitted after drain.
        held_a.finish(Disposition::Requeue);
        assert_eq!(pause.remaining_mask(), 0);
        assert!(pause.is_drained());
        quiet(&idle1);
        assert!(group_a.pause_memory().is_none(), "drained gate still held");
        no_eligible(&session, 0);
        // Release notifies the allowed registered lane only.
        drop(pause);
        assert_eq!(idle1.recheck(), Ok(Some(WaitOutcome::Notified)));
        quiet(&idle4);
        drop(idle1);
        drop(idle4);
        assert!(a_hi.close());
        assert!(a_late.close());
        assert!(a_park.close());
        let migrated = hold(scope, &session, 1);
        check_ticket(migrated.ticket, 1, 1, 1);
        assert_ne!(migrated.thread, old_thread);
        assert!(migrated.ticket.generation() > old_ticket.generation());
        clean(&session, migrated.ticket);
        migrated.finish(Disposition::Exit);
    });
}

#[test]
fn disjoint_pauses_and_early_cancel_leave_other_mm_controlled() {
    let session = Arc::new(DispatchSession::default());
    let group_a = session.create_group(40).expect("group A");
    let group_b = session.create_group(41).expect("group B");
    let _a1 = group_a.admit(1, 1, spec(1 << 0, 10, 0)).expect("A1");
    let _b1 = group_b.admit(2, 2, spec(1 << 1, 10, 0)).expect("B1");
    thread::scope(|scope| {
        let a1 = hold(scope, &session, 0);
        let b1 = hold(scope, &session, 1);
        check_ticket(a1.ticket, 1, 1, 0);
        check_ticket(b1.ticket, 2, 2, 1);
        let pause_a = group_a.pause_memory().expect("pause A");
        let pause_b = group_b.pause_memory().expect("pause B");
        assert_ne!(pause_a.generation(), 0);
        assert!(pause_b.generation() > pause_a.generation());
        assert_eq!(pause_a.target_mask(), 0b01);
        assert_eq!(pause_b.target_mask(), 0b10);
        assert_eq!(pause_a.remaining_mask(), 0b01);
        assert_eq!(pause_b.remaining_mask(), 0b10);
        interrupted(&session, a1.ticket);
        interrupted(&session, b1.ticket);
        assert!(group_a.pause_memory().is_none());
        let _a2 = group_a.admit(3, 3, spec(1 << 2, 10, 0)).expect("A2");
        let _b2 = group_b.admit(4, 4, spec(1 << 3, 10, 0)).expect("B2");
        no_eligible(&session, 2);
        no_eligible(&session, 3);
        // Early cancel releases A's gate while A1 is still executing.
        drop(pause_a);
        interrupted(&session, a1.ticket);
        let a2 = hold(scope, &session, 2);
        check_ticket(a2.ticket, 3, 3, 2);
        a2.finish(Disposition::Exit);
        no_eligible(&session, 3);
        let pause_a2 = group_a.pause_memory().expect("pause A after cancel");
        assert!(pause_a2.generation() > pause_b.generation());
        assert_eq!(pause_a2.target_mask(), 0b01);
        assert_eq!(pause_a2.remaining_mask(), 0b01);
        a1.finish(Disposition::Park);
        assert_eq!(pause_a2.remaining_mask(), 0);
        assert!(pause_a2.is_drained());
        let _a3 = group_a.admit(5, 5, spec(1 << 0, 10, 1)).expect("A3");
        no_eligible(&session, 0);
        drop(pause_a2);
        // B stays excluded after its own drain until release.
        b1.finish(Disposition::Exit);
        assert!(pause_b.is_drained());
        no_eligible(&session, 3);
        drop(pause_b);
        let b2 = hold(scope, &session, 3);
        check_ticket(b2.ticket, 4, 4, 3);
        b2.finish(Disposition::Exit);
        let a3 = hold(scope, &session, 0);
        check_ticket(a3.ticket, 5, 5, 0);
        a3.finish(Disposition::Exit);
    });
}

#[test]
fn closing_target_tid_reuse_and_fresh_group_generation() {
    let session = Arc::new(DispatchSession::default());
    let group = session.create_group(50).expect("group");
    let old = group.admit(1, 1, spec(1 << 0, 10, 0)).expect("old tid");
    let old_generation = thread::scope(|scope| {
        let held = hold(scope, &session, 0);
        let old_ticket = held.ticket;
        check_ticket(old_ticket, 1, 1, 0);
        assert!(old.close(), "close running target");
        held.held(&session);
        let pause = group.pause_memory().expect("pause closing target");
        let generation = pause.generation();
        assert_eq!(pause.target_mask(), 0b01);
        assert_eq!(pause.remaining_mask(), 0b01);
        interrupted(&session, old_ticket);
        // Reuse the same TID while the closing target still executes.
        let new_tid = group.admit(1, 2, spec(1 << 1, 10, 0)).expect("reused tid");
        no_eligible(&session, 1);
        // A closing run stays terminal even when its callback asks to requeue.
        held.finish(Disposition::Requeue);
        assert_eq!(session.interrupts(old_ticket), None);
        assert_eq!(pause.remaining_mask(), 0);
        assert!(pause.is_drained());
        no_eligible(&session, 1);
        drop(pause);
        let fresh = hold(scope, &session, 1);
        check_ticket(fresh.ticket, 1, 2, 1);
        assert_ne!(fresh.ticket.epoch(), old_ticket.epoch());
        clean(&session, fresh.ticket);
        fresh.finish(Disposition::Exit);
        assert!(!new_tid.close(), "exited reused tid still live");
        generation
    });
    assert!(group.close());
    assert!(group.pause_memory().is_none(), "stale group paused");
    let replacement = session.create_group(50).expect("reused tgid");
    let _task = replacement
        .admit(2, 3, spec(1 << 2, 10, 0))
        .expect("new task");
    let fresh_pause = replacement.pause_memory().expect("fresh group pause");
    assert!(fresh_pause.generation() > old_generation);
    assert_eq!(fresh_pause.target_mask(), 0);
    assert_eq!(fresh_pause.remaining_mask(), 0);
    assert!(fresh_pause.is_drained());
    drop(fresh_pause);
    assert!(replacement.close());
}
