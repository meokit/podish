//! B34s–t public acceptance for controlled Rust deadline waits.

use crate::binder::{
    BinderCommand, BinderDevice, BinderTransaction, CallEvent, ThreadHandle, ThreadIdentity,
};
use crate::resident::{
    DeadlineResult, DeadlineTicket, DeadlineWait, DispatchBinder, DispatchGroup, DispatchSession,
    DispatchTask, Disposition, PiLock, ReadySpec, RunTicket, WaitOutcome,
};
use std::sync::atomic::AtomicI64;
use std::sync::Arc;
use std::time::Duration;

const NOW: i64 = 0;
const PLAIN: BinderTransaction = BinderTransaction {
    handle: 77,
    code: 1,
    flags: 0,
    data_size: 0,
    offsets_size: 0,
    data_address: 0,
    offsets_address: 0,
    buffers_size: None,
};

fn setup(tgid: i32) -> (DispatchSession, DispatchGroup) {
    let s = DispatchSession::default();
    let g = s.create_group(tgid).unwrap();
    (s, g)
}

fn spec(rank: i32, since: i64, order: i64) -> ReadySpec {
    ReadySpec {
        allowed: 1,
        rank,
        since,
        order,
    }
}

fn admit(group: &DispatchGroup, tid: i32, rank: i32, order: i64) -> DispatchTask {
    group
        .admit(tid, tid as u64, spec(rank, 0, order))
        .expect("admit")
}

fn run_n(
    session: &DispatchSession,
    limit: u32,
    now: i64,
    f: impl FnMut(RunTicket) -> Disposition,
) -> u32 {
    session.run_ready(0, limit, || now, f)
}

fn step(
    session: &DispatchSession,
    now: i64,
    mut f: impl FnMut(RunTicket) -> Disposition,
) -> RunTicket {
    let mut seen = None;
    let ran = run_n(session, 1, now, |r| {
        seen = Some(r);
        f(r)
    });
    assert_eq!(ran, 1);
    seen.expect("run")
}

fn no_run(session: &DispatchSession, now: i64) {
    assert_eq!(run_n(session, 1, now, |_| panic!("unexpected run")), 0);
}

fn arm(session: &DispatchSession, run: RunTicket, deadline: i64) -> DeadlineTicket {
    session.arm_deadline(run, deadline).expect("arm deadline")
}

fn arm_err(session: &DispatchSession, run: RunTicket, deadline: i64, want: i32) {
    assert_eq!(session.arm_deadline(run, deadline), Err(want));
}

fn taken(
    session: &DispatchSession,
    run: RunTicket,
    expected: Option<(DeadlineTicket, DeadlineResult)>,
) {
    assert_eq!(session.take_deadline(run), expected);
}

fn step_arm(session: &DispatchSession, now: i64, deadline: i64) -> (RunTicket, DeadlineTicket) {
    let mut armed = None;
    let run = step(session, now, |r| {
        armed = Some(arm(session, r, deadline));
        Disposition::Park
    });
    (run, armed.unwrap())
}

fn take_parked(session: &DispatchSession, ticket: DeadlineTicket, result: DeadlineResult) {
    step(session, NOW, |run| {
        taken(session, run, Some((ticket, result)));
        Disposition::Park
    });
}

fn park_at(
    session: &DispatchSession,
    group: &DispatchGroup,
    tid: i32,
    deadline: i64,
) -> (DispatchTask, DeadlineTicket) {
    let task = admit(group, tid, 10, 0);
    let (_, ticket) = step_arm(session, NOW, deadline);
    (task, ticket)
}

fn slot_blocks(
    session: &DispatchSession,
    run: RunTicket,
    mut wrong: impl FnMut(),
    mut attempt: impl FnMut() -> bool,
) {
    let deadline = arm(session, run, 0);
    wrong();
    assert!(attempt(), "unread deadline must occupy async slot");
    taken(session, run, Some((deadline, DeadlineResult::Expired)));
    let deadline = arm(session, run, 600);
    assert!(attempt(), "pending deadline must occupy async slot");
    assert!(session.cancel_deadline(deadline, NOW));
    taken(session, run, Some((deadline, DeadlineResult::Cancelled)));
}

fn rearm(session: &DispatchSession) -> DeadlineWait {
    session.arm_deadline_wait().expect("arm deadline wait")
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

fn bind_thread(device: &BinderDevice, group: &DispatchGroup, run: RunTicket) -> ThreadHandle {
    let connection = device.open_connection(group.binder_identity()).unwrap();
    let identity = ThreadIdentity::new(run.tid(), run.epoch(), group.binder_identity()).unwrap();
    device.bind_thread(connection, identity).unwrap()
}

fn assert_send_sync<T: Send + Sync>() {}
fn assert_copy_debug_eq<T: Copy + std::fmt::Debug + Eq>() {}

#[test]
fn inclusive_boundary_monotone_clock_pending_park_and_far_max() {
    assert_copy_debug_eq::<DeadlineTicket>();
    assert_copy_debug_eq::<DeadlineResult>();
    let session = DispatchSession::default();
    assert_eq!(session.next_deadline(), None);
    assert_eq!(session.advance_deadlines(50), 0, "empty pre-dispatch clock");
    assert_eq!(session.next_deadline(), None);
    let group = session.create_group(100).unwrap();
    admit(&group, 4, 10, 0);
    step(&session, NOW, |run| {
        let ticket = arm(&session, run, 50);
        assert_eq!(session.next_deadline(), None);
        taken(&session, run, Some((ticket, DeadlineResult::Expired)));
        Disposition::Exit
    });
    let task = admit(&group, 1, 10, 0);
    let mut ticket = None;
    step(&session, NOW, |run| {
        ticket = Some(arm(&session, run, 100));
        assert_eq!(session.next_deadline(), Some(100));
        taken(&session, run, None);
        Disposition::Requeue
    });
    let ticket = ticket.unwrap();
    assert_eq!(run_n(&session, 2, 1000, |_| panic!()), 0);
    assert!(!task.wake(1000));
    for now in [99, 99, 50] {
        assert_eq!(session.advance_deadlines(now), 0);
    }
    assert_eq!(session.next_deadline(), Some(100));
    assert_eq!(run_n(&session, 1, 1000, |_| panic!()), 0);
    assert_eq!(session.advance_deadlines(100), 1);
    for now in [100, 50] {
        assert_eq!(session.advance_deadlines(now), 0);
    }
    assert_eq!(session.next_deadline(), None);
    step(&session, 100, |run| {
        taken(&session, run, Some((ticket, DeadlineResult::Expired)));
        taken(&session, run, None);
        Disposition::Park
    });
    no_run(&session, 100);
    admit(&group, 2, 10, 0);
    step(&session, 100, |run| {
        let ticket = arm(&session, run, 100);
        assert_eq!(session.next_deadline(), None);
        taken(&session, run, Some((ticket, DeadlineResult::Expired)));
        Disposition::Park
    });
    let (_, max) = park_at(&session, &group, 3, i64::MAX);
    assert_eq!(session.next_deadline(), Some(i64::MAX));
    assert_eq!(session.advance_deadlines(i64::MAX - 1), 0);
    assert_eq!(session.advance_deadlines(i64::MAX), 1);
    step(&session, i64::MAX, |run| {
        taken(&session, run, Some((max, DeadlineResult::Expired)));
        Disposition::Exit
    });
    assert_eq!(session.next_deadline(), None);
    assert!(task.close());
}

#[test]
fn past_and_negative_arms_with_inline_and_unread_publication() {
    let (session, group) = setup(110);
    admit(&group, 1, 10, 0);
    step(&session, 50, |run| {
        let ticket = arm(&session, run, -5);
        assert_eq!(session.next_deadline(), None);
        taken(&session, run, Some((ticket, DeadlineResult::Expired)));
        taken(&session, run, None);
        Disposition::Park
    });
    assert_eq!(session.advance_deadlines(0), 0);
    no_run(&session, NOW);
    admit(&group, 2, 10, 0);
    let mut armed = None;
    let mut seen = Vec::new();
    let ran = run_n(&session, 2, NOW, |run| {
        seen.push(run.tid());
        if let Some(ticket) = armed {
            taken(&session, run, Some((ticket, DeadlineResult::Expired)));
        } else {
            armed = Some(arm(&session, run, 0));
        }
        Disposition::Park
    });
    assert_eq!((ran, seen), (2, vec![2, 2]));
    no_run(&session, NOW);
}

#[test]
fn stable_ties_at_256_and_16384_publish_in_ready_order() {
    let (session, group) = setup(130);
    let plan = [
        (50, 16384),
        (10, 256),
        (40, 256),
        (20, 16384),
        (60, 256),
        (30, 16384),
    ];
    let mut tickets = Vec::new();
    for (tid, deadline) in plan {
        admit(&group, tid, 10, 0);
        let (run, ticket) = step_arm(&session, NOW, deadline);
        assert_eq!(run.tid(), tid);
        tickets.push((tid, ticket));
    }
    assert_eq!(session.advance_deadlines(16384), 6);
    assert_eq!(session.next_deadline(), None);
    let mut order = Vec::new();
    let ran = run_n(&session, 6, 16384, |run| {
        order.push(run.tid());
        let ticket = tickets
            .iter()
            .find(|entry| entry.0 == run.tid())
            .expect("exact ticket")
            .1;
        taken(&session, run, Some((ticket, DeadlineResult::Expired)));
        Disposition::Park
    });
    assert_eq!((ran, order.as_slice()), (6, &[10, 40, 60, 50, 20, 30][..]));
    no_run(&session, 16384);
}

#[test]
fn publication_timestamp_drives_aging_at_99_and_100() {
    let (session, group) = setup(140);
    admit(&group, 1, 98, 0);
    let (_, ticket) = step_arm(&session, NOW, 400);
    group.admit(2, 2, spec(99, 500, 1)).unwrap();
    assert_eq!(session.advance_deadlines(500), 1, "published at 500");
    step(&session, 599, |run| {
        assert_eq!(run.tid(), 2, "99 after publication");
        Disposition::Requeue
    });
    step(&session, 600, |run| {
        assert_eq!(run.tid(), 1, "100 after publication");
        taken(&session, run, Some((ticket, DeadlineResult::Expired)));
        Disposition::Exit
    });
}

#[test]
fn takes_require_exact_current_run_and_typed_result() {
    let (session, group) = setup(150);
    admit(&group, 1, 10, 0);
    let (first, ticket) = step_arm(&session, NOW, 0);
    admit(&group, 2, 20, 1);
    step(&session, NOW, |run| {
        assert_eq!(run.tid(), 2);
        taken(&session, run, None);
        taken(&session, first, None);
        arm_err(&session, first, 50, -22);
        Disposition::Exit
    });
    step(&session, NOW, |run| {
        assert_eq!(run.tid(), 1);
        taken(&session, first, None);
        taken(&session, run, Some((ticket, DeadlineResult::Expired)));
        taken(&session, run, None);
        arm_err(&session, first, 50, -22);
        Disposition::Exit
    });
    arm_err(&session, first, 50, -22);
    assert!(!session.cancel_deadline(ticket, NOW));
}

#[test]
fn cancellation_stale_duplicate_foreign_closed_expired_and_caller_time() {
    let (session, group) = setup(160);
    admit(&group, 1, 98, 0);
    let (_, ticket) = step_arm(&session, NOW, 500);
    assert!(session.cancel_deadline(ticket, 200));
    assert!(!session.cancel_deadline(ticket, 300));
    assert_eq!(session.next_deadline(), None);
    group.admit(2, 2, spec(99, 200, 1)).unwrap();
    step(&session, 299, |run| {
        assert_eq!(run.tid(), 2);
        Disposition::Requeue
    });
    step(&session, 300, |run| {
        assert_eq!(run.tid(), 1, "caller timestamp ages at 100");
        taken(&session, run, Some((ticket, DeadlineResult::Cancelled)));
        Disposition::Exit
    });
    assert!(!session.cancel_deadline(ticket, 400));
    step(&session, 300, |run| {
        assert_eq!(run.tid(), 2, "drain retained rival");
        Disposition::Exit
    });
    admit(&group, 3, 10, 0);
    step_arm(&session, NOW, 101);
    assert_eq!(session.next_deadline(), Some(101));
    assert_eq!(
        session.advance_deadlines(100),
        0,
        "cancel time stayed off wheel"
    );
    assert_eq!(session.advance_deadlines(101), 1);
    step(&session, 101, |run| {
        assert!(matches!(
            session.take_deadline(run),
            Some((_, DeadlineResult::Expired))
        ));
        Disposition::Exit
    });
    let (closed, closed_ticket) = park_at(&session, &group, 4, 600);
    assert!(closed.close());
    assert_eq!(session.next_deadline(), None);
    assert!(!session.cancel_deadline(closed_ticket, NOW));
    let (_, expired_ticket) = park_at(&session, &group, 5, 700);
    assert_eq!(session.advance_deadlines(700), 1);
    assert!(!session.cancel_deadline(expired_ticket, 800));
    step(&session, 700, |run| {
        taken(
            &session,
            run,
            Some((expired_ticket, DeadlineResult::Expired)),
        );
        Disposition::Exit
    });
    let (other, other_group) = setup(161);
    let (_, foreign) = park_at(&other, &other_group, 6, 500);
    assert!(!session.cancel_deadline(foreign, NOW));
    assert_eq!(other.next_deadline(), Some(500));
    assert!(other.cancel_deadline(foreign, NOW));
    let dying = admit(&group, 7, 10, 0);
    step(&session, NOW, |run| {
        arm(&session, run, 0);
        assert!(dying.close());
        Disposition::Park
    });
    no_run(&session, NOW);
    assert_eq!(session.next_deadline(), None);
}

#[test]
fn async_slot_scalar_and_page_conflict_with_deadlines_both_directions() {
    let (session, group) = setup(170);
    let scalar_task = admit(&group, 1, 10, 0);
    let stale = step(&session, NOW, |_| Disposition::Park);
    assert!(scalar_task.wake(NOW));
    let mut scalar = None;
    step(&session, NOW, |run| {
        scalar = Some(session.submit_service(run, 0xAA).unwrap());
        arm_err(&session, stale, 500, -22);
        arm_err(&session, run, 500, -16);
        Disposition::Park
    });
    let scalar = scalar.unwrap();
    assert_eq!(session.start_service(), Some((scalar, 0xAA)));
    assert!(session.complete_service(scalar, 7, 0));
    step(&session, NOW, |run| {
        arm_err(&session, run, 500, -16);
        taken(&session, run, None);
        assert_eq!(session.take_service_result(run), Some((scalar, 7)));
        slot_blocks(
            &session,
            run,
            || {
                assert_eq!(session.take_service_result(run), None);
                assert_eq!(session.take_page_read(run, &mut []), None);
            },
            || session.submit_service(run, 0xBB) == Err(-16),
        );
        Disposition::Exit
    });
    admit(&group, 2, 10, 0);
    let mut page = None;
    step(&session, NOW, |run| {
        page = Some(session.submit_page_read(run, 0x77, 0).unwrap());
        arm_err(&session, run, 500, -16);
        Disposition::Park
    });
    let page = page.unwrap();
    assert_eq!(session.start_page_read(), Some((page, 0x77, 0)));
    assert!(session.complete_page_read(page, 0, &[], 0));
    step(&session, NOW, |run| {
        arm_err(&session, run, 500, -16);
        taken(&session, run, None);
        assert_eq!(session.take_page_read(run, &mut []), Some((page, 0)));
        slot_blocks(
            &session,
            run,
            || assert_eq!(session.take_page_read(run, &mut []), None),
            || session.submit_page_read(run, 0x77, 0) == Err(-16),
        );
        Disposition::Exit
    });
}

#[test]
fn async_slot_binder_conflicts_with_deadlines_both_directions() {
    let (session, group) = setup(180);
    let binder: DispatchBinder = session
        .create_binder(0x3f, Arc::new(AtomicI64::new(0)))
        .unwrap();
    let device = binder.device();
    let task = admit(&group, 1, 10, 0);
    let mut bound = None;
    step(&session, NOW, |run| {
        let thread = bind_thread(device, &group, run);
        bound = Some(thread);
        assert_eq!(binder.wait_call(run, thread), Ok(false));
        arm_err(&session, run, 500, -16);
        Disposition::Park
    });
    let thread = bound.unwrap();
    device
        .apply_command(thread, BinderCommand::Transaction(PLAIN))
        .unwrap();
    step(&session, NOW, |run| {
        arm_err(&session, run, 500, -16);
        taken(&session, run, None);
        assert_eq!(binder.take_call_wake(run), Some(thread));
        assert!(binder.take_call_wake(run).is_none());
        assert_eq!(
            device.take_call_event(thread).unwrap(),
            Some(CallEvent::FailedReply)
        );
        slot_blocks(
            &session,
            run,
            || assert!(binder.take_call_wake(run).is_none()),
            || binder.wait_call(run, thread) == Err(-16),
        );
        Disposition::Park
    });
    no_run(&session, NOW);
    assert!(task.close());
}

#[test]
fn async_slot_pi_futex_conflicts_with_deadlines_both_directions() {
    let (session, group) = setup(190);
    let pi = session
        .create_pi_futex(Arc::new(AtomicI64::new(0)))
        .expect("pi futex");
    let holder = admit(&group, 1, 20, 0);
    step(&session, NOW, |run| {
        assert!(matches!(pi.lock(run), Ok(PiLock::Acquired)));
        Disposition::Park
    });
    admit(&group, 2, 10, 1);
    step(&session, NOW, |run| {
        assert!(matches!(pi.lock(run), Ok(PiLock::Waiting(_))));
        arm_err(&session, run, 500, -16);
        Disposition::Park
    });
    assert!(holder.wake(NOW));
    step(&session, NOW, |run| {
        assert_eq!(pi.unlock(run), Ok(()));
        Disposition::Exit
    });
    step(&session, NOW, |run| {
        arm_err(&session, run, 500, -16);
        taken(&session, run, None);
        assert!(matches!(pi.take_result(run), Some(Ok(PiLock::Acquired))));
        assert!(pi.take_result(run).is_none());
        assert_eq!(pi.unlock(run), Ok(()));
        slot_blocks(
            &session,
            run,
            || assert!(pi.take_result(run).is_none()),
            || pi.lock(run).err() == Some(-16),
        );
        assert!(matches!(pi.lock(run), Ok(PiLock::Acquired)));
        assert_eq!(pi.unlock(run), Ok(()));
        Disposition::Exit
    });
    assert!(group.close());
}

#[test]
fn deadline_wait_consumer_notifies_only_on_minimum_changes() {
    assert_send_sync::<DeadlineWait>();
    let (session, group) = setup(200);
    let wait = rearm(&session);
    assert_eq!(wait.deadline(), None);
    quiet(&wait);
    assert!(session.arm_deadline_wait().is_none());
    let (task_a, _ticket_a) = park_at(&session, &group, 1, 500);
    assert_eq!(wait.deadline(), None, "captured at arm");
    let wait = notified(&session, wait);
    assert_eq!(wait.deadline(), Some(500));
    quiet(&wait);
    let (_later, ticket_b) = park_at(&session, &group, 2, 700);
    quiet(&wait);
    park_at(&session, &group, 3, 500);
    quiet(&wait);
    let (_earlier, ticket_d) = park_at(&session, &group, 4, 300);
    let wait = notified(&session, wait);
    assert_eq!(wait.deadline(), Some(300));
    let (_equal_earlier, ticket_e) = park_at(&session, &group, 5, 300);
    quiet(&wait);
    assert!(session.cancel_deadline(ticket_d, NOW));
    quiet(&wait);
    take_parked(&session, ticket_d, DeadlineResult::Cancelled);
    assert!(session.cancel_deadline(ticket_e, NOW));
    let wait = notified(&session, wait);
    assert_eq!(wait.deadline(), Some(500));
    take_parked(&session, ticket_e, DeadlineResult::Cancelled);
    assert_eq!(session.advance_deadlines(500), 2);
    let wait = notified(&session, wait);
    assert_eq!(wait.deadline(), Some(700));
    let ran = run_n(&session, 2, 500, |run| {
        assert!(matches!(
            session.take_deadline(run),
            Some((_, DeadlineResult::Expired))
        ));
        Disposition::Park
    });
    assert_eq!(ran, 2);
    assert!(session.cancel_deadline(ticket_b, NOW));
    let wait = notified(&session, wait);
    assert_eq!(wait.deadline(), None);
    take_parked(&session, ticket_b, DeadlineResult::Cancelled);
    let (cleanup, _ticket_f) = park_at(&session, &group, 6, 900);
    let wait = notified(&session, wait);
    assert_eq!(wait.deadline(), Some(900));
    quiet(&wait);
    let idle = session.arm_idle(0, NOW).expect("lane free while wait held");
    drop(idle);
    assert!(cleanup.close());
    let wait = notified(&session, wait);
    assert_eq!(wait.deadline(), None);
    assert_eq!(session.next_deadline(), None);
    drop(wait);
    assert!(task_a.close());
    assert!(group.close());
}
