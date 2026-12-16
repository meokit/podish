//! Public acceptance tests for controlled Rust ordinary private futex waits.

use crate::resident::{
    DeadlineResult, DeadlineTicket, DeadlineWait, DispatchGroup, DispatchSession, DispatchTask,
    Disposition, FutexWait, FutexWaitTicket, PiLock, ReadySpec, RunTicket, WaitOutcome,
};
use std::cell::Cell;
use std::sync::atomic::AtomicI64;
use std::sync::Arc;
use std::time::Duration;

fn setup(tgid: i32) -> (DispatchSession, DispatchGroup) {
    let session = DispatchSession::default();
    let group = session.create_group(tgid).expect("group");
    (session, group)
}

fn admit(group: &DispatchGroup, tid: i32, rank: i32) -> DispatchTask {
    group
        .admit(
            tid,
            tid as u64,
            ReadySpec {
                allowed: 1,
                rank,
                since: 0,
                order: 0,
            },
        )
        .expect("admit task")
}

fn expect_run(
    session: &DispatchSession,
    now: i64,
    mut execute: impl FnMut(RunTicket) -> Disposition,
) -> RunTicket {
    let mut seen = None;
    let ran = session.run_ready(
        0,
        1,
        || now,
        |run| {
            seen = Some(run);
            execute(run)
        },
    );
    assert_eq!(ran, 1, "expected a dispatch");
    seen.expect("run ticket")
}

fn expect_none(session: &DispatchSession, now: i64) {
    assert_eq!(
        session.run_ready(0, 1, || now, |_| panic!("unexpected dispatch")),
        0
    );
}

fn wait_denied(
    group: &DispatchGroup,
    run: RunTicket,
    address: u64,
    expected: u32,
    mask: u32,
    deadline: Option<i64>,
) -> Result<FutexWait, i32> {
    let deny = || -> Option<u32> { panic!("read must not run") };
    group.wait_private_futex(run, address, expected, mask, deadline, deny)
}

fn wait_ticket(
    group: &DispatchGroup,
    run: RunTicket,
    address: u64,
    expected: u32,
    mask: u32,
    deadline: Option<i64>,
) -> FutexWaitTicket {
    let read = || Some(expected);
    match group.wait_private_futex(run, address, expected, mask, deadline, read) {
        Ok(FutexWait::Waiting(ticket)) => ticket,
        other => panic!("expected Waiting, got {other:?}"),
    }
}

fn take_futex_assert(
    session: &DispatchSession,
    run: RunTicket,
    ticket: FutexWaitTicket,
    result: Result<(), i32>,
) {
    assert_eq!(session.take_futex_result(run), Some((ticket, result)));
    assert_eq!(session.take_futex_result(run), None);
}

fn take_deadline_assert(
    session: &DispatchSession,
    run: RunTicket,
    ticket: DeadlineTicket,
    result: DeadlineResult,
) {
    assert_eq!(session.take_deadline(run), Some((ticket, result)));
    assert_eq!(session.take_deadline(run), None);
}

fn dispatch_futex(
    session: &DispatchSession,
    now: i64,
    tid: i32,
    ticket: FutexWaitTicket,
    expected: Result<(), i32>,
) {
    expect_run(session, now, |run| {
        assert_eq!(run.tid(), tid);
        take_futex_assert(session, run, ticket, expected);
        Disposition::Park
    });
}

fn dispatch_deadline(
    session: &DispatchSession,
    now: i64,
    tid: i32,
    ticket: DeadlineTicket,
    expected: DeadlineResult,
) {
    expect_run(session, now, |run| {
        assert_eq!(run.tid(), tid);
        take_deadline_assert(session, run, ticket, expected);
        Disposition::Park
    });
}

fn enroll_futex_waiter(
    session: &DispatchSession,
    group: &DispatchGroup,
    tid: i32,
    address: u64,
    mask: u32,
    rank: i32,
    deadline: Option<i64>,
) -> (DispatchTask, FutexWaitTicket) {
    let task = admit(group, tid, rank);
    let mut ticket = None;
    expect_run(session, 0, |run| {
        assert_eq!(run.tid(), tid);
        ticket = Some(wait_ticket(group, run, address, 7, mask, deadline));
        Disposition::Requeue
    });
    expect_none(session, 0);
    (task, ticket.expect("futex wait ticket"))
}

fn arm_parked_deadline(
    session: &DispatchSession,
    group: &DispatchGroup,
    tid: i32,
    rank: i32,
    deadline: i64,
) -> (DispatchTask, DeadlineTicket) {
    let task = admit(group, tid, rank);
    let mut ticket = None;
    expect_run(session, 0, |run| {
        assert_eq!(run.tid(), tid);
        ticket = Some(session.arm_deadline(run, deadline).expect("arm deadline"));
        Disposition::Requeue
    });
    expect_none(session, 0);
    (task, ticket.expect("deadline ticket"))
}

fn assert_slot_held(
    session: &DispatchSession,
    group: &DispatchGroup,
    run: RunTicket,
    address: u64,
) {
    assert_eq!(session.arm_deadline(run, 100), Err(-16));
    assert_eq!(wait_denied(group, run, address, 7, !0, None), Err(-16));
    assert_eq!(session.take_deadline(run), None);
    assert_eq!(session.take_futex_result(run), None);
}

fn rearm_deadline_wait(session: &DispatchSession, deadline: Option<i64>) -> DeadlineWait {
    let guard = session.arm_deadline_wait().expect("deadline wait");
    assert_eq!(guard.deadline(), deadline);
    assert_eq!(guard.recheck(), Ok(None));
    guard
}

fn notified_rearm(
    session: &DispatchSession,
    guard: DeadlineWait,
    next: Option<i64>,
) -> DeadlineWait {
    assert_eq!(guard.recheck(), Ok(Some(WaitOutcome::Notified)));
    assert_eq!(guard.wait(Duration::ZERO), WaitOutcome::Notified);
    assert!(
        session.arm_deadline_wait().is_none(),
        "occupied until dropped"
    );
    drop(guard);
    rearm_deadline_wait(session, next)
}

fn assert_value<T: Copy + std::fmt::Debug + Eq>() {}

#[test]
fn validation_no_read_closing_and_wrong_group() {
    assert_value::<FutexWait>();
    assert_value::<FutexWaitTicket>();
    let (session, group) = setup(100);
    let other = session.create_group(101).expect("other group");
    let _task = admit(&group, 1, 10);
    let run = expect_run(&session, 0, |run| {
        assert_eq!(wait_denied(&group, run, 2, 1, 1, None), Err(-22));
        assert_eq!(wait_denied(&group, run, 4, 1, 0, None), Err(-22));
        assert_eq!(wait_denied(&other, run, 4, 1, !0, None), Err(-22));
        Disposition::Park
    });
    assert_eq!(wait_denied(&group, run, 4, 1, !0, None), Err(-22));
    assert_eq!(group.wake_private_futex(2, !0, 1, 0), Err(-22));
    assert_eq!(group.wake_private_futex(4, 0, 1, 0), Err(-22));
    assert_eq!(group.wake_private_futex(4, !0, -1, 0), Err(-22));
    assert_eq!(group.wake_private_futex(4, !0, 0, 0), Ok(0));
    let closing = admit(&group, 4, 10);
    expect_run(&session, 0, |run| {
        assert!(closing.close());
        assert_eq!(wait_denied(&group, run, 4, 1, !0, None), Err(-22));
        Disposition::Exit
    });
    assert!(other.close());
    assert_eq!(other.wake_private_futex(4, !0, 1, 0), Err(-22));
}

#[test]
fn read_errors_precede_past_deadline_and_watermark_is_inclusive() {
    let (session, group) = setup(200);
    let task = admit(&group, 1, 10);
    let address = 0x40;
    let reads = Cell::new(0);
    expect_run(&session, 0, |run| {
        let counted = |deadline, value| {
            group.wait_private_futex(run, address, 7, !0, deadline, || {
                reads.set(reads.get() + 1);
                value
            })
        };
        assert_eq!(counted(Some(-5), None), Err(-14));
        assert_eq!(counted(Some(0), Some(8)), Err(-11));
        assert_eq!(counted(Some(0), Some(7)), Err(-110));
        assert_eq!(reads.get(), 3);
        assert_eq!(session.next_deadline(), None);
        Disposition::Park
    });
    assert_eq!(session.advance_deadlines(50), 0);
    assert_eq!(session.advance_deadlines(49), 0);
    assert!(task.wake(0));
    expect_run(&session, 1000, |run| {
        let read = || Some(7);
        let err = group.wait_private_futex(run, address, 7, !0, Some(50), read);
        assert_eq!(err, Err(-110));
        let ticket = wait_ticket(&group, run, address, 7, !0, Some(51));
        assert_eq!(group.wake_private_futex(address, !0, 1, 1234), Ok(1));
        take_futex_assert(&session, run, ticket, Ok(()));
        assert_eq!(session.next_deadline(), None);
        Disposition::Park
    });
    expect_none(&session, 2000);
}

#[test]
fn pending_wait_forces_park_rejects_wake_and_delivers_exact_once() {
    let (session, group) = setup(300);
    let task = admit(&group, 1, 20);
    let address = 0x1000;
    let mut stored = None;
    expect_run(&session, 0, |run| {
        stored = Some(wait_ticket(&group, run, address, 7, 0b10, None));
        assert_eq!(session.take_futex_result(run), None);
        Disposition::Requeue
    });
    let ticket = stored.expect("wait ticket");
    expect_none(&session, 0);
    assert_eq!(session.next_deadline(), None);
    assert!(!task.wake(10), "pending futex rejects external wake");
    assert_eq!(group.wake_private_futex(address, 0b01, 1, 100), Ok(0));
    expect_none(&session, 100);
    assert_eq!(group.wake_private_futex(address, 0b10, 1, 200), Ok(1));
    assert_eq!(group.wake_private_futex(address, 0b10, 1, 200), Ok(0));
    dispatch_futex(&session, 200, 1, ticket, Ok(()));
}

#[test]
fn early_futex_wake_requeues_until_result_is_taken() {
    let (session, group) = setup(310);
    let _task = admit(&group, 1, 20);
    let address = 0x1800;
    let mut stored = None;
    expect_run(&session, 0, |run| {
        let ticket = wait_ticket(&group, run, address, 7, !0, None);
        stored = Some(ticket);
        assert_eq!(group.wake_private_futex(address, !0, 1, 5), Ok(1));
        Disposition::Park
    });
    let ticket = stored.expect("wait ticket");
    expect_run(&session, 5, |run| {
        assert_eq!(run.tid(), 1);
        take_futex_assert(&session, run, ticket, Ok(()));
        Disposition::Park
    });
    expect_none(&session, 5);
    assert_eq!(session.next_deadline(), None);
}

#[test]
fn masked_fifo_skips_count_cap_and_priority_dispatch() {
    let (session, group) = setup(400);
    let address = 0x2000;
    let (_, t1) = enroll_futex_waiter(&session, &group, 1, address, 0b0001, 10, None);
    let (_, t2) = enroll_futex_waiter(&session, &group, 2, address, 0b0010, 20, None);
    let (_, t3) = enroll_futex_waiter(&session, &group, 3, address, 0b0011, 30, None);
    let (w4, t4) = enroll_futex_waiter(&session, &group, 4, address, 0b0001, 40, None);
    assert_eq!(group.wake_private_futex(address, 0b1111, 0, 50), Ok(0));
    expect_none(&session, 50);
    assert_eq!(group.wake_private_futex(address, 0b0010, 1, 60), Ok(1));
    dispatch_futex(&session, 60, 2, t2, Ok(()));
    assert_eq!(group.wake_private_futex(address, 0b0001, 2, 70), Ok(2));
    dispatch_futex(&session, 70, 3, t3, Ok(()));
    dispatch_futex(&session, 70, 1, t1, Ok(()));
    expect_none(&session, 70);
    assert!(!w4.wake(75), "count cap leaves the last waiter pending");
    assert_eq!(group.wake_private_futex(address, 0b0100, 5, 80), Ok(0));
    assert_eq!(group.wake_private_futex(address, 0b1111, 5, 90), Ok(1));
    dispatch_futex(&session, 90, 4, t4, Ok(()));
}

#[test]
fn full_width_address_and_live_group_isolation() {
    let (session, first) = setup(500);
    let second = session.create_group(501).expect("second group");
    const HIGH: u64 = 0xffff_ffff_ffff_fff0;
    let (_, first_ticket) = enroll_futex_waiter(&session, &first, 1, HIGH, !0, 10, None);
    let (_, second_ticket) = enroll_futex_waiter(&session, &second, 2, HIGH, !0, 10, None);
    let truncated = u64::from(HIGH as u32);
    assert_eq!(first.wake_private_futex(truncated, !0, 1, 10), Ok(0));
    assert_eq!(first.wake_private_futex(HIGH + 4, !0, 1, 10), Ok(0));
    assert_eq!(
        first.wake_private_futex(0x7fff_ffff_ffff_fff0, !0, 1, 10),
        Ok(0)
    );
    expect_none(&session, 10);
    assert_eq!(second.wake_private_futex(HIGH, !0, 1, 20), Ok(1));
    dispatch_futex(&session, 20, 2, second_ticket, Ok(()));
    expect_none(&session, 20);
    assert_eq!(first.wake_private_futex(HIGH, !0, 1, 30), Ok(1));
    dispatch_futex(&session, 30, 1, first_ticket, Ok(()));
    assert_eq!(second.wake_private_futex(HIGH, !0, 1, 40), Ok(0));
}

#[test]
fn shared_slot_exclusion_scalar_deadline_futex_and_pi() {
    let (session, group) = setup(600);
    let clock = Arc::new(AtomicI64::new(0));
    let pi = session.create_pi_futex(clock).expect("pi futex");
    let _owner = admit(&group, 2, 50);
    expect_run(&session, 0, |run| {
        assert_eq!(pi.lock(run), Ok(PiLock::Acquired));
        Disposition::Park
    });
    let _task = admit(&group, 1, 10);
    let address = 0x3000;
    let mut service = None;
    let mut deadline = None;
    let mut futex = None;
    expect_run(&session, 0, |run| {
        service = Some(session.submit_service(run, 0xAA).expect("service"));
        assert_slot_held(&session, &group, run, address);
        Disposition::Park
    });
    let service = service.expect("service ticket");
    assert_eq!(session.start_service(), Some((service, 0xAA)));
    assert!(session.complete_service(service, 7, 0));
    expect_run(&session, 0, |run| {
        assert_slot_held(&session, &group, run, address);
        assert_eq!(session.take_service_result(run), Some((service, 7)));
        deadline = Some(session.arm_deadline(run, 500).expect("future deadline"));
        assert_eq!(session.submit_service(run, 0xBB), Err(-16));
        assert_eq!(wait_denied(&group, run, address, 7, !0, None), Err(-16));
        assert_eq!(session.take_service_result(run), None);
        assert!(matches!(pi.lock(run), Err(-16)));
        Disposition::Requeue
    });
    let deadline = deadline.expect("deadline ticket");
    assert!(session.cancel_deadline(deadline, 200));
    let stale = expect_run(&session, 0, |run| {
        assert_eq!(wait_denied(&group, run, address, 7, !0, None), Err(-16));
        assert_eq!(session.submit_service(run, 0xBB), Err(-16));
        assert_eq!(session.take_futex_result(run), None);
        assert_eq!(session.take_service_result(run), None);
        assert_eq!(pi.take_result(run), None);
        take_deadline_assert(&session, run, deadline, DeadlineResult::Cancelled);
        futex = Some(wait_ticket(&group, run, address, 7, !0, None));
        assert_eq!(wait_denied(&group, run, address, 7, !0, None), Err(-16));
        assert_eq!(session.arm_deadline(run, 500), Err(-16));
        assert_eq!(session.submit_service(run, 0xCC), Err(-16));
        assert_eq!(session.submit_page_read(run, 9, 0), Err(-16));
        assert!(matches!(pi.lock(run), Err(-16)));
        assert_eq!(pi.take_result(run), None);
        assert_eq!(session.take_deadline(run), None);
        assert_eq!(session.take_service_result(run), None);
        Disposition::Requeue
    });
    let futex = futex.expect("futex ticket");
    assert!(session.interrupt_futex(futex, 50));
    expect_run(&session, 50, |run| {
        assert_eq!(wait_denied(&group, run, address, 7, !0, None), Err(-16));
        assert_eq!(session.arm_deadline(run, 500), Err(-16));
        assert_eq!(session.submit_service(run, 0xCD), Err(-16));
        assert_eq!(session.submit_page_read(run, 9, 0), Err(-16));
        assert!(matches!(pi.lock(run), Err(-16)));
        assert_eq!(pi.take_result(run), None);
        assert_eq!(session.take_deadline(run), None);
        assert_eq!(session.take_service_result(run), None);
        assert_eq!(session.take_futex_result(stale), None);
        take_futex_assert(&session, run, futex, Err(-4));
        Disposition::Park
    });
    expect_none(&session, 50);
    assert_eq!(session.next_deadline(), None);
}

#[test]
fn deadline_wait_notifies_minimum_changes_and_equal_removal_is_silent() {
    let (session, group) = setup(900);
    let guard = rearm_deadline_wait(&session, None);
    let (_f, f_ticket) = arm_parked_deadline(&session, &group, 1, 10, 100);
    let guard = notified_rearm(&session, guard, Some(100));
    let (_w, w_ticket) = enroll_futex_waiter(&session, &group, 2, 0x4000, 0b1, 20, Some(200));
    assert_eq!(session.next_deadline(), Some(100));
    assert_eq!(guard.recheck(), Ok(None), "later insertion stays silent");
    assert!(session.cancel_deadline(f_ticket, 50));
    let guard = notified_rearm(&session, guard, Some(200));
    dispatch_deadline(&session, 50, 1, f_ticket, DeadlineResult::Cancelled);
    let (_, o1_ticket) = arm_parked_deadline(&session, &group, 3, 30, 200);
    assert_eq!(guard.recheck(), Ok(None), "equal earliest insertion silent");
    let (_, o2_ticket) = arm_parked_deadline(&session, &group, 4, 40, 150);
    assert_eq!(
        guard.recheck(),
        Ok(Some(WaitOutcome::Notified)),
        "earlier insertion notifies"
    );
    let guard = notified_rearm(&session, guard, Some(150));
    assert!(session.cancel_deadline(o2_ticket, 60));
    let guard = notified_rearm(&session, guard, Some(200));
    assert_eq!(session.next_deadline(), Some(200));
    assert!(session.cancel_deadline(o1_ticket, 70));
    assert_eq!(guard.recheck(), Ok(None), "equal earliest removal silent");
    assert_eq!(session.next_deadline(), Some(200));
    assert!(session.interrupt_futex(w_ticket, 80));
    assert_eq!(guard.recheck(), Ok(Some(WaitOutcome::Notified)));
    assert_eq!(guard.deadline(), Some(200), "arm snapshot is unchanged");
    assert_eq!(session.next_deadline(), None);
    assert!(
        session.arm_deadline_wait().is_none(),
        "occupied until dropped"
    );
    drop(guard);
    drop(rearm_deadline_wait(&session, None));
    dispatch_deadline(&session, 80, 4, o2_ticket, DeadlineResult::Cancelled);
    dispatch_deadline(&session, 80, 3, o1_ticket, DeadlineResult::Cancelled);
    dispatch_futex(&session, 80, 2, w_ticket, Err(-4));
    expect_none(&session, 80);
}

#[test]
fn mixed_deadlines_advance_and_multi_waiter_wake() {
    let (session, group) = setup(1000);
    let address = 0x5000;
    let (_, f1) = enroll_futex_waiter(&session, &group, 1, address, !0, 30, Some(300));
    let (_, d2) = arm_parked_deadline(&session, &group, 2, 30, 300);
    let (_, f3) = enroll_futex_waiter(&session, &group, 3, address, !0, 30, Some(300));
    let guard = rearm_deadline_wait(&session, Some(300));
    assert_eq!(session.next_deadline(), Some(300));
    assert_eq!(session.advance_deadlines(300), 3);
    assert_eq!(session.next_deadline(), None);
    let guard = notified_rearm(&session, guard, None);
    drop(guard);
    dispatch_futex(&session, 300, 1, f1, Err(-110));
    dispatch_deadline(&session, 300, 2, d2, DeadlineResult::Expired);
    dispatch_futex(&session, 300, 3, f3, Err(-110));
    expect_none(&session, 300);
    assert_eq!(session.advance_deadlines(400), 0);
    assert_eq!(session.next_deadline(), None);

    let (session, group) = setup(1001);
    let key = 0x6000;
    let guard = rearm_deadline_wait(&session, None);
    let (_, d4) = arm_parked_deadline(&session, &group, 4, 30, 800);
    let guard = notified_rearm(&session, guard, Some(800));
    let (_, f1) = enroll_futex_waiter(&session, &group, 1, key, !0, 30, Some(500));
    let guard = notified_rearm(&session, guard, Some(500));
    let (_, f2) = enroll_futex_waiter(&session, &group, 2, key, !0, 30, None);
    assert_eq!(guard.recheck(), Ok(None), "untimed insertion stays silent");
    let (_, f3) = enroll_futex_waiter(&session, &group, 3, key, !0, 30, Some(600));
    assert_eq!(guard.recheck(), Ok(None), "later timed insertion silent");
    assert_eq!(session.next_deadline(), Some(500));
    assert_eq!(group.wake_private_futex(key, !0, 3, 100), Ok(3));
    let guard = notified_rearm(&session, guard, Some(800));
    assert_eq!(session.next_deadline(), Some(800));
    dispatch_futex(&session, 100, 1, f1, Ok(()));
    dispatch_futex(&session, 100, 2, f2, Ok(()));
    dispatch_futex(&session, 100, 3, f3, Ok(()));
    assert_eq!(session.advance_deadlines(600), 0);
    assert_eq!(guard.recheck(), Ok(None), "remaining minimum unchanged");
    assert_eq!(session.next_deadline(), Some(800));
    assert_eq!(session.advance_deadlines(800), 1);
    assert_eq!(guard.recheck(), Ok(Some(WaitOutcome::Notified)));
    dispatch_deadline(&session, 800, 4, d4, DeadlineResult::Expired);
    expect_none(&session, 800);
    assert_eq!(session.next_deadline(), None);
    assert_eq!(session.advance_deadlines(900), 0);
}

#[test]
fn timed_futex_first_winner_no_leftover_timer_and_no_implicit_clock() {
    let (session, group) = setup(1100);
    let address = 0x7000;
    let (_, expired) = enroll_futex_waiter(&session, &group, 1, address, !0, 10, Some(300));
    assert_eq!(session.next_deadline(), Some(300));
    assert_eq!(session.advance_deadlines(299), 0);
    expect_none(&session, 299);
    assert_eq!(session.advance_deadlines(300), 1);
    assert_eq!(session.next_deadline(), None);
    assert_eq!(group.wake_private_futex(address, !0, 1, 300), Ok(0));
    assert!(!session.interrupt_futex(expired, 300));
    dispatch_futex(&session, 300, 1, expired, Err(-110));

    let (session, group) = setup(1101);
    let (_, woken) = enroll_futex_waiter(&session, &group, 1, address, !0, 10, Some(400));
    assert_eq!(session.next_deadline(), Some(400));
    assert_eq!(group.wake_private_futex(address, !0, 1, 350), Ok(1));
    assert_eq!(session.next_deadline(), None);
    assert!(!session.interrupt_futex(woken, 360));
    assert_eq!(session.advance_deadlines(1000), 0);
    dispatch_futex(&session, 400, 1, woken, Ok(()));

    let (session, group) = setup(1102);
    let (_, interrupted) = enroll_futex_waiter(&session, &group, 1, address, !0, 10, Some(500));
    assert_eq!(session.next_deadline(), Some(500));
    assert!(session.interrupt_futex(interrupted, 450));
    assert!(!session.interrupt_futex(interrupted, 450));
    assert_eq!(session.next_deadline(), None);
    assert_eq!(group.wake_private_futex(address, !0, 1, 460), Ok(0));
    assert_eq!(session.advance_deadlines(1000), 0);
    dispatch_futex(&session, 500, 1, interrupted, Err(-4));

    let (session, group) = setup(1103);
    let (task, first) = enroll_futex_waiter(&session, &group, 1, address, !0, 10, Some(10));
    assert_eq!(session.next_deadline(), Some(10));
    assert_eq!(group.wake_private_futex(address, !0, 1, 5000), Ok(1));
    dispatch_futex(&session, 5000, 1, first, Ok(()));
    assert!(task.wake(5000));
    expect_run(&session, 5000, |run| {
        let ticket = wait_ticket(&group, run, address, 7, !0, Some(5));
        assert!(session.interrupt_futex(ticket, 6000));
        take_futex_assert(&session, run, ticket, Err(-4));
        Disposition::Park
    });
    assert!(task.wake(6000));
    expect_run(&session, 6000, |run| {
        let ticket = wait_ticket(&group, run, address, 7, !0, Some(1));
        assert!(session.interrupt_futex(ticket, 7000));
        take_futex_assert(&session, run, ticket, Err(-4));
        Disposition::Park
    });
    assert_eq!(session.next_deadline(), None);
}
