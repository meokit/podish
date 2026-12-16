//! B34zf public acceptance for controlled private futex requeue.

use crate::resident::{
    DeadlineResult, DeadlineTicket, DeadlineWait, DispatchGroup, DispatchSession, DispatchTask,
    Disposition, FutexWait, FutexWaitTicket, ReadySpec, RunTicket, WaitOutcome,
};
use std::sync::atomic::{AtomicU32, Ordering};
use std::time::Duration;

const NOW: i64 = 0;
const ADDR: u64 = 0x1000;
const OTHER: u64 = 0x2000;
const MASK: u32 = 0x1;
const MASK_B: u32 = 0x2;
const ALL: u32 = 0xF;

fn setup(tgid: i32) -> (DispatchSession, DispatchGroup) {
    let session = DispatchSession::default();
    let group = session.create_group(tgid).expect("group");
    (session, group)
}

fn spec(rank: i32, order: i64) -> ReadySpec {
    ReadySpec {
        allowed: 1,
        rank,
        since: 0,
        order,
    }
}

fn admit(group: &DispatchGroup, tid: i32, rank: i32, order: i64) -> DispatchTask {
    group
        .admit(tid, tid as u64, spec(rank, order))
        .expect("admit task")
}

fn step(
    session: &DispatchSession,
    now: i64,
    mut f: impl FnMut(RunTicket) -> Disposition,
) -> RunTicket {
    let mut seen = None;
    let ran = session.run_ready(
        0,
        1,
        || now,
        |run| {
            seen = Some(run);
            f(run)
        },
    );
    assert_eq!(ran, 1, "expected one dispatch");
    seen.expect("run ticket")
}

fn no_run(session: &DispatchSession, now: i64) {
    assert_eq!(
        session.run_ready(0, 1, || now, |_| panic!("unexpected dispatch")),
        0
    );
}

fn req(
    group: &DispatchGroup,
    source: u64,
    target: u64,
    wake: i32,
    moves: i32,
    now: i64,
) -> Result<usize, i32> {
    group.requeue_private_futex(source, target, wake, moves, None, now)
}

fn waiting(outcome: Result<FutexWait, i32>) -> FutexWaitTicket {
    match outcome.expect("futex wait") {
        FutexWait::Waiting(ticket) => ticket,
        FutexWait::Retry => panic!("unexpected futex retry"),
    }
}

fn park(
    session: &DispatchSession,
    group: &DispatchGroup,
    tid: i32,
    address: u64,
    expected: u32,
    mask: u32,
    deadline: Option<i64>,
) -> (DispatchTask, FutexWaitTicket) {
    let task = admit(group, tid, 10, 0);
    let mut ticket = None;
    step(session, NOW, |run| {
        assert_eq!(run.tid(), tid);
        let read = || Some(expected);
        ticket = Some(waiting(
            group.wait_private_futex(run, address, expected, mask, deadline, read),
        ));
        assert_eq!(session.take_futex_result(run), None);
        Disposition::Park
    });
    assert!(!task.wake(NOW), "pending futex rejects external wake");
    (task, ticket.expect("futex wait ticket"))
}

fn take(
    session: &DispatchSession,
    now: i64,
    tid: i32,
    expected: (FutexWaitTicket, Result<(), i32>),
) {
    step(session, now, |run| {
        assert_eq!(run.tid(), tid);
        assert_eq!(session.take_futex_result(run), Some(expected));
        assert_eq!(session.take_futex_result(run), None);
        Disposition::Park
    });
    no_run(session, now);
}

fn probe_key(
    session: &DispatchSession,
    group: &DispatchGroup,
    tid: i32,
    address: u64,
    decoy_group: &DispatchGroup,
    decoy_source: u64,
) {
    let destination = address + 0x10000;
    let (_, ticket) = park(session, group, tid, address, 1, ALL, None);
    let decoy = decoy_group.requeue_private_futex(decoy_source, destination, 0, 1, None, NOW);
    assert_eq!(decoy, Ok(0), "decoy requeue must not move live waiter");
    assert_eq!(
        group.requeue_private_futex(address, destination, 0, 1, None, NOW),
        Ok(1)
    );
    assert_eq!(group.wake_private_futex(address, ALL, 1, NOW), Ok(0));
    assert_eq!(group.wake_private_futex(destination, ALL, 1, NOW), Ok(1));
    take(session, NOW, tid, (ticket, Ok(())));
}

fn rearm(session: &DispatchSession) -> DeadlineWait {
    session.arm_deadline_wait().expect("arm deadline wait")
}

fn notify(session: &DispatchSession, wait: DeadlineWait, deadline: Option<i64>) -> DeadlineWait {
    let wait = notified(session, wait);
    assert_eq!(wait.deadline(), deadline);
    wait
}

fn arm_park(
    session: &DispatchSession,
    group: &DispatchGroup,
    tid: i32,
    deadline: i64,
) -> DeadlineTicket {
    admit(group, tid, 10, 0);
    let mut ticket = None;
    step(session, NOW, |run| {
        assert_eq!(run.tid(), tid);
        ticket = Some(session.arm_deadline(run, deadline).expect("deadline"));
        Disposition::Park
    });
    ticket.expect("deadline ticket")
}

fn notified(session: &DispatchSession, wait: DeadlineWait) -> DeadlineWait {
    assert_eq!(wait.recheck(), Ok(Some(WaitOutcome::Notified)));
    assert_eq!(wait.wait(Duration::ZERO), WaitOutcome::Notified);
    assert!(session.arm_deadline_wait().is_none(), "occupied until drop");
    drop(wait);
    rearm(session)
}

fn quiet(wait: &DeadlineWait) {
    assert_eq!(wait.recheck(), Ok(None));
    assert_eq!(wait.wait(Duration::ZERO), WaitOutcome::TimedOut);
}

#[test]
fn masked_requeue_wakes_then_moves_before_suffix_in_fifo_order() {
    let (session, group) = setup(300);
    let (_s1, s1_ticket) = park(&session, &group, 10, ADDR, 1, 0x1, None);
    let (s2, s2_ticket) = park(&session, &group, 11, ADDR, 1, 0x2, None);
    let (s3, s3_ticket) = park(&session, &group, 12, ADDR, 1, 0x4, None);
    let (s4, s4_ticket) = park(&session, &group, 13, ADDR, 1, 0x8, None);
    let (_t1, t1_ticket) = park(&session, &group, 20, OTHER, 2, 0x4, None);
    let (_t2, t2_ticket) = park(&session, &group, 21, OTHER, 2, 0x8, None);
    no_run(&session, NOW);
    assert_eq!(group.wake_private_futex(ADDR, 0x10, 1, NOW), Ok(0));
    assert_eq!(req(&group, ADDR, OTHER, 1, 2, NOW), Ok(3));
    take(&session, NOW, 10, (s1_ticket, Ok(())));
    for task in [&s2, &s3, &s4] {
        assert!(!task.wake(NOW));
    }
    assert_eq!(group.wake_private_futex(ADDR, 0x1, 0, NOW), Ok(0));
    no_run(&session, NOW);
    assert_eq!(group.wake_private_futex(ADDR, ALL, i32::MAX, NOW), Ok(1));
    take(&session, NOW, 13, (s4_ticket, Ok(())));
    assert_eq!(group.wake_private_futex(OTHER, 0x4, 1, NOW), Ok(1));
    take(&session, NOW, 20, (t1_ticket, Ok(())));
    assert_eq!(group.wake_private_futex(OTHER, 0x4, 1, NOW), Ok(1));
    take(&session, NOW, 12, (s3_ticket, Ok(())));
    assert_eq!(group.wake_private_futex(OTHER, 0x2, 1, NOW), Ok(1));
    take(&session, NOW, 11, (s2_ticket, Ok(())));
    assert_eq!(group.wake_private_futex(OTHER, 0x8, i32::MAX, NOW), Ok(1));
    take(&session, NOW, 21, (t2_ticket, Ok(())));
    assert_eq!(group.wake_private_futex(OTHER, ALL, i32::MAX, NOW), Ok(0));
}

#[test]
fn requeue_validation_live_word_and_key_isolation() {
    let (session, group) = setup(400);
    let word = AtomicU32::new(7);
    let mismatch = group.requeue_private_futex(ADDR, OTHER, 0, 0, Some((&word, 8)), NOW);
    assert_eq!(mismatch, Err(-11));
    let matched = group.requeue_private_futex(ADDR, OTHER, 1, 1, Some((&word, 7)), NOW);
    assert_eq!(matched, Ok(0));
    let zero_source = group.requeue_private_futex(0, OTHER, 1, 1, None, NOW);
    assert_eq!(zero_source, Ok(0));
    no_run(&session, NOW);
    let (a, a_ticket) = park(&session, &group, 1, ADDR, 7, MASK, None);
    assert_eq!(req(&group, ADDR + 1, OTHER, 0, 1, NOW), Err(-22));
    assert_eq!(req(&group, ADDR, OTHER + 2, 0, 1, NOW), Err(-22));
    assert_eq!(req(&group, ADDR, 0, 0, 1, NOW), Err(-22));
    assert_eq!(
        group.requeue_private_futex(ADDR, 0, 0, 0, Some((&word, 8)), NOW),
        Err(-22)
    );
    assert_eq!(req(&group, ADDR, OTHER, -1, 0, NOW), Err(-22));
    assert_eq!(req(&group, ADDR, OTHER, 0, -1, NOW), Err(-22));
    assert_eq!(
        group.requeue_private_futex(ADDR, OTHER, 0, 0, Some((&word, 8)), NOW),
        Err(-11)
    );
    assert_eq!(
        group.requeue_private_futex(ADDR + 0x100, OTHER, 0, 0, Some((&word, 8)), NOW),
        Err(-11)
    );
    no_run(&session, NOW);
    assert!(!a.wake(NOW));
    let (_t, t_ticket) = park(&session, &group, 2, OTHER, 1, MASK, None);
    assert_eq!(req(&group, ADDR, OTHER, 0, i32::MAX, NOW), Ok(1));
    assert_eq!(group.wake_private_futex(ADDR, ALL, 1, NOW), Ok(0));
    assert_eq!(group.wake_private_futex(OTHER, ALL, 1, NOW), Ok(1));
    take(&session, NOW, 2, (t_ticket, Ok(())));
    assert_eq!(group.wake_private_futex(OTHER, ALL, 1, NOW), Ok(1));
    take(&session, NOW, 1, (a_ticket, Ok(())));
    let (b, b_ticket) = park(&session, &group, 3, ADDR, 11, MASK_B, None);
    word.store(10, Ordering::SeqCst);
    assert_eq!(
        group.requeue_private_futex(ADDR, OTHER, 0, 1, Some((&word, 9)), NOW),
        Err(-11)
    );
    assert!(!b.wake(NOW));
    word.store(11, Ordering::SeqCst);
    assert_eq!(
        group.requeue_private_futex(ADDR, OTHER, 1, 0, Some((&word, 11)), NOW),
        Ok(1)
    );
    take(&session, NOW, 3, (b_ticket, Ok(())));
    let high = ADDR + (1u64 << 32);
    probe_key(&session, &group, 4, high, &group, ADDR);
    probe_key(&session, &group, 5, ADDR, &group, ADDR + 4);
    let g2 = session.create_group(401).expect("second group");
    probe_key(&session, &g2, 6, ADDR, &group, ADDR);
    assert!(g2.close());
    let closed = g2.requeue_private_futex(ADDR, OTHER, 0, 1, Some((&word, 8)), NOW);
    assert_eq!(closed, Err(-22));
    let g3 = session.create_group(401).expect("reused tgid");
    probe_key(&session, &g3, 7, ADDR, &group, ADDR);
    let other = DispatchSession::default();
    let og = other.create_group(400).expect("other session group");
    probe_key(&other, &og, 8, ADDR, &group, ADDR);
    let (_, first_ticket) = park(&session, &group, 9, 0x5000, 1, MASK, None);
    let (second, second_ticket) = park(&session, &group, 10, 0x5000, 1, MASK, None);
    no_run(&session, NOW);
    assert_eq!(req(&group, 0x5000, 0x5000, 1, i32::MAX, NOW), Ok(1));
    take(&session, NOW, 9, (first_ticket, Ok(())));
    assert_eq!(req(&group, 0x5000, 0x5000, 0, i32::MAX, NOW), Ok(0));
    assert_eq!(req(&group, 0x5000, 0x5000, 0, 0, NOW), Ok(0));
    no_run(&session, NOW);
    assert!(!second.wake(NOW));
    assert_eq!(group.wake_private_futex(0x5000, MASK, 1, NOW), Ok(1));
    take(&session, NOW, 10, (second_ticket, Ok(())));
}

#[test]
fn wait_read_retries_only_after_valid_inflight_move() {
    let (session, group) = setup(410);
    let word = AtomicU32::new(3);
    let (_, source_ticket) = park(&session, &group, 1, ADDR, 1, MASK, None);
    let m = admit(&group, 2, 20, 1);
    let mut m_ticket = None;
    step(&session, NOW, |run| {
        let empty_move = group.wait_private_futex(run, OTHER, 5, ALL, None, || {
            assert_eq!(req(&group, 0x3000, 0x4000, 0, 1, NOW), Ok(0));
            Some(5)
        });
        assert_eq!(empty_move, Ok(FutexWait::Retry));
        assert_eq!(session.take_futex_result(run), None);
        let moved = group.wait_private_futex(run, OTHER, 5, ALL, None, || {
            assert_eq!(req(&group, ADDR, 0x3000, 0, 1, NOW), Ok(1));
            Some(5)
        });
        assert_eq!(moved, Ok(FutexWait::Retry));
        assert_eq!(session.take_futex_result(run), None);
        let stable = group.wait_private_futex(run, OTHER, 5, ALL, None, || {
            assert_eq!(req(&group, OTHER + 1, 0x4000, 0, 1, NOW), Err(-22));
            assert_eq!(req(&group, OTHER, OTHER, 0, 1, NOW), Ok(0));
            assert_eq!(req(&group, OTHER, OTHER, 0, 0, NOW), Ok(0));
            assert_eq!(
                group.requeue_private_futex(OTHER, 0x4000, 0, 1, Some((&word, 4)), NOW),
                Err(-11)
            );
            Some(5)
        });
        m_ticket = Some(waiting(stable));
        assert_eq!(req(&group, OTHER, 0x6000, 0, 1, NOW), Ok(1));
        assert_eq!(session.take_futex_result(run), None);
        Disposition::Requeue
    });
    no_run(&session, NOW);
    let m_ticket = m_ticket.expect("ticket");
    assert!(!m.wake(NOW));
    assert_eq!(group.wake_private_futex(ADDR, ALL, 1, NOW), Ok(0));
    assert_eq!(group.wake_private_futex(OTHER, ALL, 1, NOW), Ok(0));
    assert_eq!(group.wake_private_futex(0x6000, ALL, 1, NOW), Ok(1));
    take(&session, NOW, 2, (m_ticket, Ok(())));
    assert_eq!(group.wake_private_futex(0x3000, MASK, 1, NOW), Ok(1));
    take(&session, NOW, 1, (source_ticket, Ok(())));
    assert!(group.close());
}

#[test]
fn early_wake_forces_requeue_unless_taken_inline() {
    let (session, group) = setup(420);
    admit(&group, 1, 10, 0);
    let mut early_ticket = None;
    step(&session, NOW, |run| {
        let ticket = waiting(group.wait_private_futex(run, ADDR, 2, MASK, None, || Some(2)));
        early_ticket = Some(ticket);
        assert_eq!(
            group.requeue_private_futex(ADDR, 0x3000, 1, 0, None, NOW),
            Ok(1)
        );
        Disposition::Park
    });
    let early_ticket = early_ticket.expect("ticket");
    take(&session, NOW, 1, (early_ticket, Ok(())));
    admit(&group, 2, 20, 1);
    step(&session, NOW, |run| {
        let ticket = waiting(group.wait_private_futex(run, OTHER, 3, MASK, None, || Some(3)));
        assert_eq!(req(&group, OTHER, OTHER, 1, 0, NOW), Ok(1));
        assert_eq!(session.take_futex_result(run), Some((ticket, Ok(()))));
        assert_eq!(session.take_futex_result(run), None);
        Disposition::Park
    });
    no_run(&session, NOW);
}

#[test]
fn timed_moves_keep_original_deadlines_and_manage_minimum_notifications() {
    let (session, group) = setup(500);
    let wait = rearm(&session);
    quiet(&wait);
    let (_, a_ticket) = park(&session, &group, 10, ADDR, 1, MASK, Some(500));
    let wait = notify(&session, wait, Some(500));
    let (_, b_ticket) = park(&session, &group, 11, ADDR, 1, MASK_B, None);
    let (_, c_ticket) = park(&session, &group, 12, ADDR, 1, 0x4, Some(600));
    quiet(&wait);
    assert_eq!(session.next_deadline(), Some(500));
    assert_eq!(
        group.requeue_private_futex(ADDR, OTHER, 0, 2, None, 5000),
        Ok(2)
    );
    quiet(&wait);
    assert_eq!(session.next_deadline(), Some(500));
    no_run(&session, 5000);
    assert_eq!(req(&group, OTHER, 0x3000, 0, 1, NOW), Ok(1));
    quiet(&wait);
    let later_ticket = arm_park(&session, &group, 13, 700);
    quiet(&wait);
    let earlier_ticket = arm_park(&session, &group, 14, 300);
    let wait = notify(&session, wait, Some(300));
    assert_eq!(req(&group, 0x3000, 0x9000, 1, 0, NOW), Ok(1));
    quiet(&wait);
    take(&session, NOW, 10, (a_ticket, Ok(())));
    assert_eq!(group.wake_private_futex(OTHER, ALL, 1, NOW), Ok(1));
    quiet(&wait);
    take(&session, NOW, 11, (b_ticket, Ok(())));
    assert!(session.cancel_deadline(earlier_ticket, NOW));
    let wait = notify(&session, wait, Some(600));
    step(&session, NOW, |run| {
        assert_eq!(run.tid(), 14);
        let taken = session.take_deadline(run);
        assert_eq!(taken, Some((earlier_ticket, DeadlineResult::Cancelled)));
        Disposition::Park
    });
    let (_, d_ticket) = park(&session, &group, 15, 0x4000, 1, ALL, Some(650));
    quiet(&wait);
    assert_eq!(req(&group, ADDR, 0x5000, 0, 1, NOW), Ok(1));
    quiet(&wait);
    assert_eq!(req(&group, 0x5000, 0x5200, 1, 0, NOW), Ok(1));
    let wait = notify(&session, wait, Some(650));
    take(&session, NOW, 12, (c_ticket, Ok(())));
    assert_eq!(req(&group, 0x4000, 0x6000, 0, 1, NOW), Ok(1));
    quiet(&wait);
    assert_eq!(req(&group, 0x6000, 0x6200, 0, 1, NOW), Ok(1));
    quiet(&wait);
    assert!(session.interrupt_futex(d_ticket, NOW));
    assert!(!session.interrupt_futex(d_ticket, NOW));
    assert_eq!(group.wake_private_futex(0x6200, ALL, 1, NOW), Ok(0));
    let wait = notify(&session, wait, Some(700));
    take(&session, NOW, 15, (d_ticket, Err(-4)));
    let (_, e_ticket) = park(&session, &group, 16, 0x7000, 1, ALL, Some(800));
    quiet(&wait);
    assert_eq!(req(&group, 0x7000, 0x8000, 0, 1, NOW), Ok(1));
    quiet(&wait);
    assert_eq!(session.advance_deadlines(699), 0);
    no_run(&session, 699);
    assert_eq!(session.advance_deadlines(700), 1);
    let wait = notify(&session, wait, Some(800));
    step(&session, 700, |run| {
        let taken = session.take_deadline(run);
        assert_eq!(taken, Some((later_ticket, DeadlineResult::Expired)));
        Disposition::Park
    });
    assert_eq!(session.advance_deadlines(799), 0);
    no_run(&session, 799);
    assert_eq!(session.advance_deadlines(800), 1);
    assert!(!session.interrupt_futex(e_ticket, 800));
    let _wait = notify(&session, wait, None);
    take(&session, 800, 16, (e_ticket, Err(-110)));
    assert_eq!(group.wake_private_futex(0x8000, ALL, 1, 800), Ok(0));
    assert_eq!(session.advance_deadlines(800), 0);
    assert_eq!(session.next_deadline(), None);
}
