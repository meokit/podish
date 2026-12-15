//! B34b acceptance tests for scheduler-owned priority inheritance in
//! controlled Rust dispatch.

use crate::resident::{
    DispatchGroup, DispatchSession, DispatchTask, Disposition, PriorityDonation, ReadySpec,
    RunTicket, WaitOutcome,
};

const NOW: i64 = 0;

fn spec(allowed: u64, rank: i32, since: i64, order: i64) -> ReadySpec {
    ReadySpec {
        allowed,
        rank,
        since,
        order,
    }
}

fn admit(group: &DispatchGroup, tid: i32, spec: ReadySpec) -> DispatchTask {
    group.admit(tid, tid as u64, spec).expect("admit task")
}

fn new_session(tgid: i32) -> (DispatchSession, DispatchGroup) {
    let session = DispatchSession::default();
    let group = session.create_group(tgid).expect("group");
    (session, group)
}

fn donate(donor: &DispatchTask, owner: &DispatchTask) -> PriorityDonation {
    donor.donate_priority_to(owner).expect("priority donation")
}

fn run_one(
    session: &DispatchSession,
    lane: u32,
    now: i64,
    execute: impl FnMut(RunTicket) -> Disposition,
) -> u32 {
    session.run_ready(lane, 1, || now, execute)
}

fn pick(session: &DispatchSession, lane: u32, now: i64, disposition: Disposition) -> i32 {
    let mut tid = 0;
    let ran = run_one(session, lane, now, |ticket| {
        tid = ticket.tid();
        disposition
    });
    assert_eq!(ran, 1, "expected dispatch on lane {lane}");
    tid
}

fn nothing(session: &DispatchSession, lane: u32, now: i64) {
    assert_eq!(
        run_one(session, lane, now, |_| panic!("unexpected dispatch")),
        0
    );
}

fn assert_send<T: Send>() {}

#[test]
fn donation_steers_run_ready_and_withdrawal_reverts_without_requeue() {
    assert_send::<PriorityDonation>();
    let (session, group) = new_session(100);
    let owner = admit(&group, 1, spec(1, 10, NOW, 0));
    let _medium = admit(&group, 2, spec(1, 50, NOW, 1));
    let donor = admit(&group, 3, spec(1 << 1, 80, NOW, 2));
    assert_eq!(pick(&session, 0, NOW, Disposition::Requeue), 2);
    let boost = donate(&donor, &owner);
    assert_eq!(owner.effective_rank(), Some(80));
    assert_eq!(pick(&session, 0, NOW, Disposition::Requeue), 1);
    drop(boost);
    assert_eq!(owner.effective_rank(), Some(10));
    assert_eq!(pick(&session, 0, NOW, Disposition::Park), 2);
    assert_eq!(pick(&session, 0, NOW, Disposition::Park), 1);
}

#[test]
fn equal_rank_queue_order_secondary_order_fifo_and_ready_age_survive_restore() {
    let (session, group) = new_session(200);
    let late = admit(&group, 1, spec(1, 10, NOW, 5));
    let early = admit(&group, 2, spec(1, 10, NOW, 2));
    let late_donor = admit(&group, 3, spec(1 << 1, 80, NOW, 0));
    let early_donor = admit(&group, 4, spec(1 << 1, 80, NOW, 1));
    let early_boost = donate(&early_donor, &early);
    let late_boost = donate(&late_donor, &late);
    assert_eq!(late.effective_rank(), Some(80));
    assert_eq!(early.effective_rank(), Some(80));
    assert_eq!(pick(&session, 0, NOW, Disposition::Park), 2);
    assert_eq!(pick(&session, 0, NOW, Disposition::Park), 1);
    drop(early_boost);
    drop(late_boost);

    let (session, group) = new_session(201);
    let head = admit(&group, 1, spec(1, 10, NOW, 0));
    let tail = admit(&group, 2, spec(1, 10, NOW, 0));
    let tail_donor = admit(&group, 3, spec(1 << 1, 80, NOW, 0));
    let head_donor = admit(&group, 4, spec(1 << 1, 80, NOW, 1));
    let tail_boost = donate(&tail_donor, &tail);
    let head_boost = donate(&head_donor, &head);
    assert_eq!(head.effective_rank(), Some(80));
    assert_eq!(tail.effective_rank(), Some(80));
    assert_eq!(pick(&session, 0, NOW, Disposition::Park), 1);
    assert_eq!(pick(&session, 0, NOW, Disposition::Park), 2);
    drop(tail_boost);
    drop(head_boost);

    let (session, group) = new_session(202);
    let head = admit(&group, 1, spec(1, 10, NOW, 0));
    let _tail = admit(&group, 2, spec(1, 10, NOW, 0));
    let donor = admit(&group, 3, spec(1 << 1, 80, NOW, 0));
    let head_boost = donate(&donor, &head);
    assert_eq!(head.effective_rank(), Some(80));
    drop(head_boost);
    assert_eq!(head.effective_rank(), Some(10));
    assert_eq!(pick(&session, 0, NOW, Disposition::Park), 1);
    let (session, group) = new_session(203);
    let owner = admit(&group, 1, spec(1, 40, 0, 0));
    let _rival = admit(&group, 2, spec(1, 50, 50, 1));
    let donor = admit(&group, 3, spec(1 << 1, 60, 0, 2));
    assert_eq!(pick(&session, 1, 90, Disposition::Park), 3);
    let boost = donate(&donor, &owner);
    assert_eq!(owner.effective_rank(), Some(60));
    drop(boost);
    assert_eq!(owner.effective_rank(), Some(40));
    assert_eq!(pick(&session, 0, 100, Disposition::Park), 1);
}

#[test]
fn signed_realtime_aging_and_donor_age_contracts() {
    let (session, group) = new_session(300);
    let owner = admit(&group, 1, spec(1, -30, NOW, 0));
    let _rival = admit(&group, 2, spec(1, -20, NOW, 1));
    let donor = admit(&group, 3, spec(1 << 1, -10, NOW, 2));
    assert_eq!(pick(&session, 0, NOW, Disposition::Requeue), 2);
    let boost = donate(&donor, &owner);
    assert_eq!(owner.effective_rank(), Some(-10));
    assert_eq!(pick(&session, 0, NOW, Disposition::Requeue), 1);
    drop(boost);
    assert_eq!(owner.effective_rank(), Some(-30));
    assert_eq!(pick(&session, 0, NOW, Disposition::Park), 2);
    assert_eq!(pick(&session, 0, NOW, Disposition::Park), 1);
    let floor = admit(&group, 4, spec(1 << 1, i32::MIN, NOW, 0));
    let ceiling = admit(&group, 5, spec(1 << 1, i32::MAX, NOW, 1));
    let middle = admit(&group, 6, spec(1 << 1, 5, NOW, 2));
    let ceiling_to_floor = donate(&ceiling, &floor);
    let floor_to_middle = donate(&floor, &middle);
    let ceiling_to_middle = donate(&ceiling, &middle);
    assert_eq!(floor.effective_rank(), Some(i32::MAX));
    assert_eq!(middle.effective_rank(), Some(i32::MAX));
    drop(ceiling_to_middle);
    assert_eq!(
        middle.effective_rank(),
        Some(i32::MAX),
        "ceiling still reaches middle through floor"
    );
    drop(ceiling_to_floor);
    assert_eq!(floor.effective_rank(), Some(i32::MIN));
    assert_eq!(
        middle.effective_rank(),
        Some(5),
        "floor's original rank stops contributing"
    );
    drop(floor_to_middle);
    assert_eq!(middle.effective_rank(), Some(5));
    let (session, group) = new_session(310);
    let owner = admit(&group, 1, spec(1, 10, 0, 0));
    let _rival = admit(&group, 2, spec(1, 100, -100, 1));
    let donor = admit(&group, 3, spec(1 << 1, 100, 0, 2));
    assert_eq!(pick(&session, 0, 100, Disposition::Requeue), 2);
    let boost = donate(&donor, &owner);
    assert_eq!(owner.effective_rank(), Some(100));
    assert_eq!(pick(&session, 0, 100, Disposition::Requeue), 1);
    drop(boost);
    let (session, group) = new_session(311);
    let owner = admit(&group, 1, spec(1, 10, 0, 0));
    let _rival = admit(&group, 2, spec(1, 98, 50, 1));
    assert_eq!(owner.effective_rank(), Some(10));
    assert_eq!(pick(&session, 0, 99, Disposition::Requeue), 2);
    assert_eq!(owner.effective_rank(), Some(10));
    assert_eq!(pick(&session, 0, 100, Disposition::Park), 1);
    assert_eq!(owner.effective_rank(), Some(10));
    let (session, group) = new_session(312);
    let owner = admit(&group, 1, spec(1, 10, 140, 0));
    let _rival = admit(&group, 2, spec(1, 60, 140, 1));
    let donor = admit(&group, 3, spec(1 << 1, 50, 0, 2));
    let boost = donate(&donor, &owner);
    assert_eq!(donor.effective_rank(), Some(50));
    assert_eq!(owner.effective_rank(), Some(50));
    assert_eq!(pick(&session, 0, 150, Disposition::Park), 2);
    drop(boost);
    assert_eq!(owner.effective_rank(), Some(10));
}

#[test]
fn cycles_chains_and_remaining_donors_recompute_exactly() {
    let (_session, group) = new_session(400);
    let a = admit(&group, 1, spec(1 << 1, 30, NOW, 0));
    let b = admit(&group, 2, spec(1 << 1, 70, NOW, 1));
    let c = admit(&group, 3, spec(1 << 1, 90, NOW, 2));
    let a_to_b = donate(&a, &b);
    let b_to_a = donate(&b, &a);
    assert_eq!(a.effective_rank(), Some(70));
    assert_eq!(b.effective_rank(), Some(70));
    let c_to_a = donate(&c, &a);
    assert_eq!(a.effective_rank(), Some(90));
    assert_eq!(b.effective_rank(), Some(90));
    drop(c_to_a);
    assert_eq!(b.effective_rank(), Some(70));
    drop(b_to_a);
    assert_eq!(a.effective_rank(), Some(30));
    assert_eq!(b.effective_rank(), Some(70));
    drop(a_to_b);
    let sink = admit(&group, 4, spec(1 << 1, 10, NOW, 3));
    let mid = admit(&group, 5, spec(1 << 1, 40, NOW, 4));
    let root = admit(&group, 6, spec(1 << 1, 60, NOW, 5));
    let direct = admit(&group, 7, spec(1 << 1, 50, NOW, 6));
    let root_to_mid = donate(&root, &mid);
    let mid_to_sink = donate(&mid, &sink);
    let direct_to_sink = donate(&direct, &sink);
    assert_eq!(mid.effective_rank(), Some(60));
    assert_eq!(sink.effective_rank(), Some(60));
    drop(root_to_mid);
    assert_eq!(mid.effective_rank(), Some(40));
    assert_eq!(sink.effective_rank(), Some(50));
    drop(direct_to_sink);
    assert_eq!(sink.effective_rank(), Some(40));
    drop(mid_to_sink);
    assert_eq!(sink.effective_rank(), Some(10));
}

#[test]
fn duplicate_edges_self_rejection_and_cross_group_or_foreign_sessions() {
    let (session, group) = new_session(410);
    let owner = admit(&group, 1, spec(1 << 1, 10, NOW, 0));
    let strong = admit(&group, 2, spec(1 << 1, 80, NOW, 1));
    let weak = admit(&group, 3, spec(1 << 1, 60, NOW, 2));
    assert!(owner.donate_priority_to(&owner).is_none());
    assert_eq!(owner.effective_rank(), Some(10));
    let first = donate(&strong, &owner);
    let second = donate(&strong, &owner);
    let weak_edge = donate(&weak, &owner);
    assert_eq!(owner.effective_rank(), Some(80));
    drop(first);
    assert_eq!(owner.effective_rank(), Some(80));
    drop(second);
    assert_eq!(owner.effective_rank(), Some(60));
    drop(weak_edge);
    assert_eq!(owner.effective_rank(), Some(10));
    let other = session.create_group(411).expect("group");
    let cross = admit(&other, 4, spec(1 << 1, 120, NOW, 0));
    let cross_edge = donate(&cross, &owner);
    assert_eq!(owner.effective_rank(), Some(120));
    let (_foreign_session, foreign_group) = new_session(420);
    let foreign = admit(&foreign_group, 5, spec(1 << 1, 40, NOW, 0));
    assert!(foreign.donate_priority_to(&owner).is_none());
    assert!(owner.donate_priority_to(&foreign).is_none());
    assert_eq!(owner.effective_rank(), Some(120));
    assert_eq!(foreign.effective_rank(), Some(40));
    drop(cross_edge);
    assert_eq!(owner.effective_rank(), Some(10));
}

#[test]
fn parked_pending_service_owner_inherits_without_wake_or_idle_notify() {
    let (session, group) = new_session(500);
    let owner = admit(&group, 1, spec(1, 20, NOW, 0));
    let donor = admit(&group, 2, spec(1 << 1, 80, NOW, 1));
    let mut service_slot = None;
    let ran = run_one(&session, 0, NOW, |run| {
        service_slot = Some(session.submit_service(run, 0xAA).expect("service"));
        Disposition::Park
    });
    assert_eq!(ran, 1);
    let ticket = service_slot.expect("service ticket");
    assert_eq!(pick(&session, 1, NOW, Disposition::Park), 2);
    let idle0 = session.arm_idle(0, NOW).expect("lane 0 idle");
    let idle1 = session.arm_idle(1, NOW).expect("lane 1 idle");
    let boost = donate(&donor, &owner);
    assert_eq!(owner.effective_rank(), Some(80));
    assert_eq!(idle0.recheck(), Ok(None));
    assert_eq!(idle1.recheck(), Ok(None));
    drop(boost);
    assert_eq!(owner.effective_rank(), Some(20));
    assert_eq!(idle0.recheck(), Ok(None));
    assert_eq!(idle1.recheck(), Ok(None));
    let boost = donate(&donor, &owner);
    assert_eq!(owner.effective_rank(), Some(80));
    assert_eq!(idle0.recheck(), Ok(None));
    assert_eq!(idle1.recheck(), Ok(None));
    drop(idle0);
    drop(idle1);
    nothing(&session, 0, NOW);
    nothing(&session, 1, NOW);
    assert!(!owner.wake(NOW), "pending service blocks wake");
    let idle0 = session
        .arm_idle(0, NOW)
        .expect("lane 0 idle before completion");
    let idle1 = session
        .arm_idle(1, NOW)
        .expect("lane 1 idle before completion");
    assert_eq!(idle0.recheck(), Ok(None));
    assert_eq!(idle1.recheck(), Ok(None));
    assert_eq!(session.start_service(), Some((ticket, 0xAA)));
    assert!(session.complete_service(ticket, 0x123, 5));
    assert_eq!(idle0.recheck(), Ok(Some(WaitOutcome::Notified)));
    assert_eq!(idle1.recheck(), Ok(None));
    drop(idle0);
    drop(idle1);
    let _rival = admit(&group, 3, spec(1, 50, NOW, 2));
    let mut took = None;
    let ran = run_one(&session, 0, 5, |run| {
        took = Some(session.take_service_result(run).expect("service result"));
        Disposition::Park
    });
    assert_eq!((ran, took), (1, Some((ticket, 0x123))));
    drop(boost);
    assert_eq!(owner.effective_rank(), Some(20));
    assert_eq!(pick(&session, 0, 5, Disposition::Park), 3);
    nothing(&session, 0, 5);
}

#[test]
fn paused_tasks_participate_while_pause_gates_execution() {
    let (session, paused_group) = new_session(510);
    let active_group = session.create_group(511).expect("group");
    let paused = admit(&paused_group, 1, spec(1, 85, NOW, 0));
    let owner = admit(&active_group, 2, spec(1, 30, NOW, 1));
    let _rival = admit(&active_group, 3, spec(1, 60, NOW, 2));
    let pause = paused_group.pause_memory().expect("pause donor MM");
    let boost = donate(&paused, &owner);
    assert_eq!(owner.effective_rank(), Some(85));
    assert_eq!(pick(&session, 0, NOW, Disposition::Park), 2);
    assert_eq!(pick(&session, 0, NOW, Disposition::Park), 3);
    drop(boost);
    drop(pause);

    let (session, paused_group) = new_session(520);
    let active_group = session.create_group(521).expect("group");
    let paused_owner = admit(&paused_group, 1, spec(1, 20, NOW, 0));
    let _rival = admit(&active_group, 2, spec(1, 50, NOW, 1));
    let donor = admit(&active_group, 3, spec(1 << 1, 95, NOW, 2));
    let pause = paused_group.pause_memory().expect("pause owner MM");
    let _boost = donate(&donor, &paused_owner);
    assert_eq!(paused_owner.effective_rank(), Some(95));
    assert_eq!(pick(&session, 0, NOW, Disposition::Requeue), 2);
    drop(pause);
    assert_eq!(pick(&session, 0, NOW, Disposition::Park), 1);

    let (session, group) = new_session(530);
    let shifted = admit(&group, 1, spec(1 << 2, 10, NOW, 0));
    let _rival = admit(&group, 2, spec(1, 50, NOW, 1));
    let donor = admit(&group, 3, spec(1 << 3, 120, NOW, 2));
    let _boost = donate(&donor, &shifted);
    assert_eq!(shifted.effective_rank(), Some(120));
    assert_eq!(pick(&session, 0, NOW, Disposition::Park), 2);
    nothing(&session, 1, NOW);
    assert_eq!(pick(&session, 2, NOW, Disposition::Park), 1);
}
