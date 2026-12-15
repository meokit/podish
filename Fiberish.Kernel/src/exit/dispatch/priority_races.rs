//! B34b-d priority-inheritance lifecycle and concurrency acceptance tests.
//! Uses only public `resident` handles plus std bounded channels.

use crate::resident::{
    DispatchGroup, DispatchSession, DispatchTask, Disposition, PriorityDonation, ReadySpec,
};
use std::sync::mpsc::{self, Receiver, SyncSender};
use std::thread;
use std::time::Duration;

const WAIT: Duration = Duration::from_secs(5);

fn admit(g: &DispatchGroup, tid: i32, allowed: u64, rank: i32, order: i64) -> DispatchTask {
    let spec = ReadySpec {
        allowed,
        rank,
        since: 0,
        order,
    };
    g.admit(tid, tid as u64, spec).expect("admit")
}

fn rank_of(t: &DispatchTask) -> Option<i32> {
    t.effective_rank()
}

fn donate(donor: &DispatchTask, owner: &DispatchTask) -> PriorityDonation {
    donor.donate_priority_to(owner).expect("donate")
}

fn pick(s: &DispatchSession, lane: u32, now: i64, d: Disposition) -> i32 {
    let mut tid = 0;
    let ran = s.run_ready(
        lane,
        1,
        || now,
        |run| {
            tid = run.tid();
            d
        },
    );
    assert_eq!(ran, 1);
    tid
}

fn run_one(s: &DispatchSession, lane: u32, now: i64, tid: i32, d: Disposition) {
    assert_eq!(pick(s, lane, now, d), tid);
}

fn held_requeue<'s, 'e>(
    scope: &'s thread::Scope<'s, 'e>,
    session: &'s DispatchSession,
    tid: i32,
    mut check: impl FnMut() + Send + 's,
) -> (
    Receiver<()>,
    SyncSender<()>,
    thread::ScopedJoinHandle<'s, ()>,
) {
    let (etx, erx) = mpsc::sync_channel(1);
    let (rtx, rrx) = mpsc::sync_channel(1);
    let handle = scope.spawn(move || {
        let ran = session.run_ready(
            0,
            1,
            || 0,
            |run| {
                assert_eq!(run.tid(), tid);
                etx.try_send(()).expect("entered");
                rrx.recv_timeout(WAIT).expect("release");
                check();
                Disposition::Requeue
            },
        );
        assert_eq!(ran, 1);
    });
    (erx, rtx, handle)
}

fn race_drop_and_close(guard: PriorityDonation, close: &DispatchTask) {
    thread::scope(|scope| {
        let (ready_tx, ready_rx) = mpsc::sync_channel(2);
        let (drop_tx, drop_rx) = mpsc::sync_channel(1);
        let (close_tx, close_rx) = mpsc::sync_channel(1);
        let ready = ready_tx.clone();
        let dropper = scope.spawn(move || {
            ready.try_send(()).expect("ready");
            drop_rx.recv_timeout(WAIT).expect("drop go");
            drop(guard);
        });
        let ready = ready_tx;
        let closer = scope.spawn(move || {
            ready.try_send(()).expect("ready");
            close_rx.recv_timeout(WAIT).expect("close go");
            assert!(close.close());
        });
        ready_rx.recv_timeout(WAIT).expect("ready one");
        ready_rx.recv_timeout(WAIT).expect("ready two");
        drop_tx.try_send(()).expect("drop gate");
        close_tx.try_send(()).expect("close gate");
        dropper.join().expect("dropper");
        closer.join().expect("closer");
    });
}

#[test]
fn held_running_donation_requeues_without_preemption_or_unrelated_wake() {
    let s = DispatchSession::default();
    let g = s.create_group(400).unwrap();
    let donor = admit(&g, 2, 0b10, 80, 0);
    run_one(&s, 1, 0, 2, Disposition::Park);
    let owner = admit(&g, 1, 1, 10, 1);
    thread::scope(|scope| {
        let owner_ref = &owner;
        let (erx, rtx, worker) = held_requeue(scope, &s, 1, move || {
            assert_eq!(rank_of(owner_ref), Some(80));
        });
        erx.recv_timeout(WAIT).expect("entered");
        let idle = s.arm_idle(1, 0).expect("lane 1 idle");
        let guard = donor.donate_priority_to(&owner).expect("running owner");
        assert_eq!(rank_of(&owner), Some(80));
        assert_eq!(idle.recheck(), Ok(None), "donation woke lane 1");
        let preempted = s.run_ready(0, 1, || 0, |_| panic!("preempted running"));
        assert_eq!(preempted, 0);
        rtx.try_send(()).expect("release");
        worker.join().expect("worker");
        assert_eq!(rank_of(&owner), Some(80), "requeued keeps boost");
        let rival = admit(&g, 3, 1, 50, 0);
        assert_eq!(pick(&s, 0, 0, Disposition::Exit), 1, "inherited pick");
        assert_eq!((rank_of(&owner), rank_of(&rival)), (None, Some(50)));
        drop(guard);
        drop(idle);
    });
}

#[test]
fn running_close_revokes_outgoing_edges_before_callback_retires() {
    let s = DispatchSession::default();
    let g = s.create_group(410).unwrap();
    let owner = admit(&g, 1, 1, 10, 1);
    let downstream = admit(&g, 2, 0b10, 5, 0);
    thread::scope(|scope| {
        let owner_ref = &owner;
        let (erx, rtx, worker) = held_requeue(scope, &s, 1, move || {
            assert_eq!(rank_of(owner_ref), None, "closing before return");
        });
        erx.recv_timeout(WAIT).expect("entered");
        let upstream = admit(&g, 3, 1, 90, 0);
        let outgoing = owner.donate_priority_to(&downstream).expect("outgoing");
        let incoming = upstream.donate_priority_to(&owner).expect("incoming");
        assert_eq!(
            (rank_of(&owner), rank_of(&downstream)),
            (Some(90), Some(90))
        );
        assert!(owner.close(), "close running owner");
        assert_eq!(rank_of(&owner), None, "revoked immediately");
        assert_eq!(rank_of(&downstream), Some(5), "outgoing edge revoked");
        assert_eq!(rank_of(&upstream), Some(90));
        assert!(upstream.donate_priority_to(&owner).is_none());
        assert!(owner.donate_priority_to(&downstream).is_none());
        rtx.try_send(()).expect("release");
        worker.join().expect("worker");
        drop(incoming);
        drop(outgoing);
        assert_eq!(rank_of(&downstream), Some(5), "stale guards safe");
    });
}

#[test]
fn concurrent_guards_and_drop_races_preserve_surviving_donor() {
    let s = DispatchSession::default();
    let g = s.create_group(500).unwrap();
    let owner = admit(&g, 1, 1, 5, 3);
    let low = admit(&g, 2, 1, 40, 1);
    let high = admit(&g, 3, 1, 80, 2);
    let (guard_low, guard_high) = thread::scope(|scope| {
        let (low_ready_tx, low_ready_rx) = mpsc::sync_channel(1);
        let (high_ready_tx, high_ready_rx) = mpsc::sync_channel(1);
        let (low_go_tx, low_go_rx) = mpsc::sync_channel(1);
        let (high_go_tx, high_go_rx) = mpsc::sync_channel(1);
        let (lr, or) = (&low, &owner);
        let t_low = scope.spawn(move || {
            low_ready_tx.try_send(()).expect("low ready");
            low_go_rx.recv_timeout(WAIT).expect("low go");
            let guard = lr.donate_priority_to(or).expect("low edge");
            assert!(rank_of(or).expect("live") >= 40);
            guard
        });
        let (hr, or) = (&high, &owner);
        let t_high = scope.spawn(move || {
            high_ready_tx.try_send(()).expect("high ready");
            high_go_rx.recv_timeout(WAIT).expect("high go");
            let guard = hr.donate_priority_to(or).expect("high edge");
            assert!(rank_of(or).expect("live") >= 80);
            guard
        });
        low_ready_rx.recv_timeout(WAIT).expect("low ready");
        high_ready_rx.recv_timeout(WAIT).expect("high ready");
        low_go_tx.try_send(()).expect("low go");
        high_go_tx.try_send(()).expect("high go");
        let gl = t_low.join().expect("low thread");
        let gh = t_high.join().expect("high thread");
        (gl, gh)
    });
    assert_eq!(rank_of(&owner), Some(80));
    race_drop_and_close(guard_high, &high);
    assert_eq!(rank_of(&owner), Some(40), "surviving low donor");
    assert_eq!((rank_of(&high), rank_of(&low)), (None, Some(40)));
    race_drop_and_close(guard_low, &owner);
    assert_eq!(rank_of(&owner), None);
    assert_eq!(rank_of(&low), Some(40), "surviving donor intact");
}

#[test]
fn terminal_owner_donor_exit_and_unwind_are_exact() {
    let s = DispatchSession::default();
    let g = s.create_group(520).unwrap();
    let owner = admit(&g, 1, 1, 10, 0);
    let donor = admit(&g, 2, 1, 80, 1);
    let guard = donate(&donor, &owner);
    run_one(&s, 0, 0, 1, Disposition::Exit);
    assert_eq!((rank_of(&owner), rank_of(&donor)), (None, Some(80)));
    assert!(donor.donate_priority_to(&owner).is_none());
    assert!(owner.donate_priority_to(&donor).is_none());
    drop(guard);
    let eg = s.create_group(510).unwrap();
    let eo = admit(&eg, 10, 1, 5, 1);
    let ex = admit(&eg, 11, 1, 90, 0);
    let guard = donate(&ex, &eo);
    run_one(&s, 0, 0, 11, Disposition::Exit);
    assert_eq!((rank_of(&ex), rank_of(&eo)), (None, Some(5)));
    drop(guard);
    assert_eq!(rank_of(&eo), Some(5), "stale guard drop");
    let pg = s.create_group(530).unwrap();
    let po = admit(&pg, 20, 1, 5, 1);
    let pk = admit(&pg, 21, 1, 99, 0);
    let panic_guard = donate(&pk, &po);
    assert_eq!((rank_of(&po), rank_of(&pk)), (Some(99), Some(99)));
    let payload = thread::scope(|scope| {
        let session_ref = &s;
        scope
            .spawn(move || {
                session_ref.run_ready(
                    0,
                    1,
                    || 0,
                    |run| {
                        assert_eq!(run.tid(), 21);
                        std::panic::panic_any("b34b-d donor unwind");
                    },
                )
            })
            .join()
            .expect_err("donor panic must unwind")
    });
    assert_eq!(
        payload.downcast_ref::<&str>().copied(),
        Some("b34b-d donor unwind")
    );
    assert_eq!(rank_of(&pk), None);
    assert_eq!(rank_of(&po), Some(5), "downgrade before guard drop");
    drop(panic_guard);
    assert_eq!(rank_of(&po), Some(5));
}

#[test]
fn teardown_uses_weak_refs_and_stale_guards_ignore_reused_identities() {
    let s = DispatchSession::default();
    let g = s.create_group(700).unwrap();
    let donor = admit(&g, 1, 1, 80, 1);
    let owner = admit(&g, 2, 1, 5, 0);
    let guard = donate(&donor, &owner);
    assert_eq!(rank_of(&owner), Some(80));
    drop(g);
    drop(s);
    assert_eq!((rank_of(&donor), rank_of(&owner)), (None, None));
    assert!(donor.donate_priority_to(&owner).is_none());
    assert!(owner.donate_priority_to(&donor).is_none());
    drop(guard);
    let s = DispatchSession::default();
    let g = s.create_group(710).unwrap();
    let old_donor = admit(&g, 1, 1, 80, 1);
    let old_owner = admit(&g, 2, 1, 5, 0);
    let stale = donate(&old_donor, &old_owner);
    assert_eq!(rank_of(&old_owner), Some(80));
    assert!(old_donor.close(), "close donor endpoint");
    assert_eq!((rank_of(&old_donor), rank_of(&old_owner)), (None, Some(5)));
    let new_donor = admit(&g, 1, 1, 60, 1);
    let fresh = donate(&new_donor, &old_owner);
    assert_eq!(rank_of(&old_owner), Some(60));
    drop(stale);
    assert_eq!(rank_of(&old_owner), Some(60), "stale touched replacement");
    assert!(old_donor.donate_priority_to(&old_owner).is_none());
    assert!(new_donor.donate_priority_to(&old_donor).is_none());
    drop(fresh);
    assert_eq!(rank_of(&old_owner), Some(5));
    let group_stale = donate(&new_donor, &old_owner);
    assert!(g.close());
    assert_eq!((rank_of(&new_donor), rank_of(&old_owner)), (None, None));
    let g2 = s.create_group(710).expect("reuse TGID");
    let nd = admit(&g2, 1, 1, 70, 1);
    let no = admit(&g2, 2, 1, 10, 0);
    let guard = donate(&nd, &no);
    assert_eq!(rank_of(&no), Some(70));
    drop(group_stale);
    assert_eq!(rank_of(&no), Some(70), "stale group guard ignored");
    assert!(new_donor.donate_priority_to(&no).is_none());
    assert!(nd.donate_priority_to(&old_owner).is_none());
    drop(guard);
    assert_eq!(rank_of(&no), Some(10));
}

#[test]
fn cross_session_mirrored_identities_reject_donations() {
    let s1 = DispatchSession::default();
    let s2 = DispatchSession::default();
    let g1 = s1.create_group(900).unwrap();
    let g2 = s2.create_group(900).unwrap();
    let a1 = admit(&g1, 1, 1, 70, 0);
    let a2 = admit(&g1, 2, 1, 10, 1);
    let b1 = admit(&g2, 1, 1, 80, 0);
    let b2 = admit(&g2, 2, 1, 15, 1);
    assert!(a1.donate_priority_to(&b2).is_none(), "first to second");
    assert!(b1.donate_priority_to(&a2).is_none());
    assert!(a2.donate_priority_to(&b1).is_none());
    assert!(b2.donate_priority_to(&a1).is_none());
    assert!(a1.donate_priority_to(&a1).is_none());
    assert_eq!((rank_of(&a1), rank_of(&a2)), (Some(70), Some(10)));
    assert_eq!((rank_of(&b1), rank_of(&b2)), (Some(80), Some(15)));
    let own = donate(&a1, &a2);
    assert_eq!((rank_of(&a2), rank_of(&b2)), (Some(70), Some(15)));
    drop(own);
    assert_eq!(rank_of(&a2), Some(10));
}
