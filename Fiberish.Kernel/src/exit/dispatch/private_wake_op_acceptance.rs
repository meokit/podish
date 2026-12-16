//! B34zk public acceptance for controlled private futex WAKE_OP.

use crate::resident::{
    DeadlineWait, DispatchGroup, DispatchSession, Disposition, FutexWait, FutexWaitTicket,
    ReadySpec, RunTicket, WaitOutcome,
};
use std::sync::atomic::{AtomicU32, Ordering};
use std::time::Duration;

const NOW: i64 = 0;
const LATE: i64 = 9000;
const ADDR: u64 = 0x1000;
const OTHER: u64 = 0x2000;
const MASK: u32 = 0x1;
const SHIFT: u32 = 1 << 31;

fn encode(op: u32, cmp: u32, arg: i32, cmparg: i32) -> u32 {
    (op << 28) | (cmp << 24) | (((arg as u32) & 0xFFF) << 12) | ((cmparg as u32) & 0xFFF)
}

fn setup(tgid: i32) -> (DispatchSession, DispatchGroup) {
    let session = DispatchSession::default();
    let group = session.create_group(tgid).expect("group");
    (session, group)
}

fn admit(group: &DispatchGroup, tid: i32, rank: i32, order: i64) {
    let spec = ReadySpec {
        allowed: 1,
        rank,
        since: 0,
        order,
    };
    group.admit(tid, tid as u64, spec).expect("admit task");
}

fn step(s: &DispatchSession, now: i64, mut f: impl FnMut(RunTicket) -> Disposition) -> RunTicket {
    let mut seen = None;
    let n = s.run_ready(
        0,
        1,
        || now,
        |run| {
            seen = Some(run);
            f(run)
        },
    );
    assert_eq!(n, 1, "expected one dispatch");
    seen.expect("run ticket")
}

fn no_run(s: &DispatchSession, now: i64) {
    assert_eq!(s.run_ready(0, 1, || now, |_| panic!("unexpected")), 0);
}

fn waiting(outcome: Result<FutexWait, i32>) -> FutexWaitTicket {
    match outcome.expect("futex wait") {
        FutexWait::Waiting(ticket) => ticket,
        FutexWait::Retry => panic!("unexpected futex retry"),
    }
}

fn park(
    s: &DispatchSession,
    g: &DispatchGroup,
    (tid, addr, expected, mask, deadline): (i32, u64, u32, u32, Option<i64>),
) -> FutexWaitTicket {
    admit(g, tid, 10, 0);
    let mut ticket = None;
    step(s, NOW, |run| {
        let wait = g.wait_private_futex(run, addr, expected, mask, deadline, || Some(expected));
        ticket = Some(waiting(wait));
        Disposition::Park
    });
    ticket.expect("futex wait ticket")
}

fn take(s: &DispatchSession, now: i64, tid: i32, expected: (FutexWaitTicket, Result<(), i32>)) {
    step(s, now, |run| {
        assert_eq!(run.tid(), tid);
        assert_eq!(s.take_futex_result(run), Some(expected));
        assert_eq!(s.take_futex_result(run), None);
        Disposition::Park
    });
    no_run(s, now);
}

fn drain(s: &DispatchSession, now: i64, expected: &[(i32, FutexWaitTicket)]) {
    for &(tid, ticket) in expected {
        step(s, now, |run| {
            assert_eq!(run.tid(), tid, "dispatch order");
            assert_eq!(s.take_futex_result(run), Some((ticket, Ok(()))));
            assert_eq!(s.take_futex_result(run), None);
            Disposition::Park
        });
    }
    no_run(s, now);
}

fn req(
    g: &DispatchGroup,
    (source, target, first, second, now): (u64, u64, i32, i32, i64),
    word: &AtomicU32,
    encoded: u32,
) -> Result<usize, i32> {
    g.wake_op_private_futex(source, target, first, second, (word, encoded), now)
}

fn notified(s: &DispatchSession, wait: DeadlineWait) -> DeadlineWait {
    assert_eq!(wait.recheck(), Ok(Some(WaitOutcome::Notified)));
    assert_eq!(wait.wait(Duration::ZERO), WaitOutcome::Notified);
    drop(wait);
    s.arm_deadline_wait().expect("arm deadline wait")
}

fn quiet(wait: &DeadlineWait) {
    assert_eq!(wait.recheck(), Ok(None));
    assert_eq!(wait.wait(Duration::ZERO), WaitOutcome::TimedOut);
}

#[test]
fn validation_and_closed_group_are_inert() {
    let (s, g) = setup(700);
    let closed = s.create_group(701).expect("closed group");
    assert!(closed.close());
    let word = AtomicU32::new(7);
    let guard = s.arm_deadline_wait().expect("arm");
    let ticket = park(&s, &g, (1, ADDR, 7, MASK, Some(500)));
    let guard = notified(&s, guard);
    let ok = encode(0, 0, 0, 0);
    for (source, target, first, second, enc) in [
        (ADDR + 2, OTHER, 0, 0, ok),
        (ADDR, OTHER + 1, 0, 0, ok),
        (ADDR, 0, 0, 0, ok),
        (ADDR, OTHER, -1, 0, ok),
        (ADDR, OTHER, 0, -1, ok),
        (ADDR, OTHER, 0, 0, encode(5, 0, 0, 0)),
        (ADDR, OTHER, 0, 0, encode(6, 0, 0, 0)),
        (ADDR, OTHER, 0, 0, encode(0, 6, 0, 0)),
        (ADDR, OTHER, 0, 0, encode(0, 15, 0, 0)),
        (ADDR, OTHER, 0, 0, encode(0, 0, 32, 0) | SHIFT),
    ] {
        let args = (source, target, first, second, NOW);
        assert_eq!(req(&g, args, &word, enc), Err(-22));
    }
    assert_eq!(req(&closed, (ADDR, OTHER, 0, 0, NOW), &word, ok), Err(-22));
    assert_eq!(word.load(Ordering::SeqCst), 7);
    assert_eq!(s.next_deadline(), Some(500));
    quiet(&guard);
    no_run(&s, NOW);
    assert_eq!(s.advance_deadlines(500), 1);
    let _guard = notified(&s, guard);
    take(&s, 500, 1, (ticket, Err(-110)));
}

#[test]
fn decoder_matrix_signed_compare_wrap_and_pre_update() {
    let (s, g) = setup(710);
    let word = AtomicU32::new(5);
    let enc = encode(1, 0, 3, 5);
    assert_eq!(req(&g, (0, OTHER, 1, 2, 99), &word, enc), Ok(0));
    assert_eq!(word.load(Ordering::SeqCst), 8);
    let comparisons: [(u32, i32, i32, i32, i32); 6] = [
        (0, 5, 5, 5, 4),
        (1, 4, 5, 5, 5),
        (2, -1, 1, 1, -1),
        (3, -1, 0, 1, -1),
        (4, 0, -1, -1, 0),
        (5, 0, -1, -1, 0),
    ];
    for (i, &(cmp, t_old, t_arg, f_old, f_arg)) in comparisons.iter().enumerate() {
        let tid = 10 + i as i32;
        let addr = OTHER + 4 * i as u64;
        let ticket = park(&s, &g, (tid, addr, 7, MASK, None));
        for (old, cmparg, n) in [(f_old, f_arg, 0), (t_old, t_arg, 1)] {
            word.store(old as u32, Ordering::SeqCst);
            let enc = encode(1, cmp, 5, cmparg);
            assert_eq!(req(&g, (0, addr, 0, 1, NOW), &word, enc), Ok(n));
        }
        take(&s, NOW, tid, (ticket, Ok(())));
    }
    let operations: [(u32, i32, i32, u32); 5] = [
        (0, 0, -1, u32::MAX),
        (1, i32::MAX, 1, i32::MIN as u32),
        (2, 0, -1, u32::MAX),
        (3, -1, 0xF, 0xFFFF_FFF0),
        (4, -2, -1, 1),
    ];
    for (op, old, arg, new) in operations {
        word.store(old as u32, Ordering::SeqCst);
        let enc = encode(op, 0, arg, 0);
        assert_eq!(req(&g, (ADDR, OTHER, 0, 0, NOW), &word, enc), Ok(0));
        assert_eq!(word.load(Ordering::SeqCst), new);
    }
    word.store(0, Ordering::SeqCst);
    let shifted = encode(0, 0, 31, 0) | SHIFT;
    assert_eq!(req(&g, (ADDR, OTHER, 0, 0, NOW), &word, shifted), Ok(0));
    assert_eq!(word.load(Ordering::SeqCst), 1 << 31);
}

#[test]
fn ordered_fifo_same_key_masks_limits_and_original_ticket() {
    let (s, g) = setup(720);
    let word = AtomicU32::new(0);
    let s1 = park(&s, &g, (1, ADDR, 7, 0x1, None));
    let s2 = park(&s, &g, (2, ADDR, 7, 0x2, None));
    let s3 = park(&s, &g, (3, ADDR, 7, 0x4, None));
    let t1 = park(&s, &g, (11, OTHER, 7, 0x8, None));
    let t2 = park(&s, &g, (12, OTHER, 7, 0xF, None));
    let keep = encode(3, 0, 0, 0);
    assert_eq!(req(&g, (ADDR, OTHER, 2, 1, NOW), &word, keep), Ok(3));
    let args = (ADDR, OTHER, i32::MAX, i32::MAX, NOW);
    assert_eq!(req(&g, args, &word, keep), Ok(2));
    drain(&s, NOW, &[(1, s1), (2, s2), (11, t1), (3, s3), (12, t2)]);
    let m1 = park(&s, &g, (20, ADDR, 7, 0x1, None));
    let m2 = park(&s, &g, (21, ADDR, 7, 0x2, None));
    let m3 = park(&s, &g, (22, ADDR, 7, 0x4, None));
    assert_eq!(req(&g, (ADDR, ADDR, 1, 2, NOW), &word, keep), Ok(3));
    drain(&s, NOW, &[(20, m1), (21, m2), (22, m3)]);
    let pending = park(&s, &g, (30, 0x4000, 7, MASK, None));
    let enc = encode(1, 0, 5, 0);
    assert_eq!(req(&g, (ADDR, 0x4000, 0, 0, NOW), &word, enc), Ok(0));
    assert!(s.interrupt_futex(pending, NOW));
    take(&s, NOW, 30, (pending, Err(-4)));
    let requeue_ticket = park(&s, &g, (40, ADDR, 7, MASK, Some(100)));
    assert_eq!(g.requeue_private_futex(ADDR, OTHER, 0, 1, None, NOW), Ok(1));
    assert_eq!(
        g.requeue_private_futex(OTHER, 0x5000, 0, 1, None, NOW),
        Ok(1)
    );
    assert_eq!(s.next_deadline(), Some(100));
    let enc = encode(3, 0, 0, 5);
    assert_eq!(req(&g, (0, 0x5000, 0, 1, NOW), &word, enc), Ok(1));
    assert_eq!(s.next_deadline(), None);
    assert!(!s.interrupt_futex(requeue_ticket, NOW));
    take(&s, NOW, 40, (requeue_ticket, Ok(())));
}

#[test]
fn deadlines_notify_on_minimum_change_and_wake_op_losers() {
    let (s, g) = setup(730);
    let word = AtomicU32::new(0);
    let guard = s.arm_deadline_wait().expect("arm");
    let b = park(&s, &g, (2, OTHER, 7, 0x2, Some(700)));
    let guard = notified(&s, guard);
    let keep = encode(3, 0, 0, 0);
    let off = encode(3, 0, 0, 9);
    assert_eq!(req(&g, (ADDR, OTHER, 0, 1, LATE), &word, off), Ok(0));
    quiet(&guard);
    let a = park(&s, &g, (1, ADDR, 7, MASK, Some(500)));
    let guard = notified(&s, guard);
    let d = park(&s, &g, (3, 0x3000, 7, 0x4, Some(800)));
    quiet(&guard);
    assert_eq!(req(&g, (0x3000, 0x4000, 1, 0, LATE), &word, keep), Ok(1));
    quiet(&guard);
    take(&s, LATE, 3, (d, Ok(())));
    assert_eq!(req(&g, (ADDR, OTHER, 1, 1, LATE), &word, keep), Ok(2));
    let guard = notified(&s, guard);
    drain(&s, LATE, &[(1, a), (2, b)]);
    let c = park(&s, &g, (4, 0x5000, 7, 0xF, Some(100)));
    let _guard = notified(&s, guard);
    assert_eq!(s.advance_deadlines(100), 1);
    take(&s, 100, 4, (c, Err(-110)));
    let expired = park(&s, &g, (5, ADDR, 7, MASK, Some(300)));
    assert_eq!(s.advance_deadlines(300), 1);
    assert_eq!(req(&g, (ADDR, ADDR, 1, 1, 300), &word, keep), Ok(0));
    assert!(!s.interrupt_futex(expired, 300));
    take(&s, 300, 5, (expired, Err(-110)));
    let interrupted = park(&s, &g, (6, ADDR, 7, MASK, Some(400)));
    assert!(s.interrupt_futex(interrupted, 310));
    assert_eq!(req(&g, (ADDR, ADDR, 1, 1, 320), &word, keep), Ok(0));
    assert!(!s.interrupt_futex(interrupted, 320));
    take(&s, 320, 6, (interrupted, Err(-4)));
    assert_eq!(s.advance_deadlines(LATE), 0);
}

#[test]
fn wait_read_callback_and_early_publication() {
    let (s, g) = setup(740);
    let word = AtomicU32::new(5);
    admit(&g, 1, 10, 0);
    step(&s, NOW, |run| {
        let first = g.wait_private_futex(run, ADDR, 5, MASK, None, || {
            let bad = encode(5, 0, 0, 0);
            assert_eq!(req(&g, (ADDR + 1, OTHER, 0, 0, NOW), &word, bad), Err(-22));
            assert_eq!(req(&g, (0, OTHER, 0, 0, NOW), &word, bad), Err(-22));
            Some(5)
        });
        let ticket = waiting(first);
        assert!(s.interrupt_futex(ticket, NOW));
        assert_eq!(s.take_futex_result(run), Some((ticket, Err(-4))));
        let second = g.wait_private_futex(run, OTHER, 5, MASK, None, || {
            let enc = encode(3, 0, 0, 4);
            assert_eq!(req(&g, (OTHER, OTHER, 0, 0, NOW), &word, enc), Ok(0));
            assert_eq!(word.load(Ordering::SeqCst), 5);
            Some(5)
        });
        assert_eq!(second, Ok(FutexWait::Retry));
        Disposition::Park
    });
    no_run(&s, NOW);
    admit(&g, 2, 10, 1);
    let mut early = None;
    step(&s, NOW, |run| {
        let ticket = waiting(g.wait_private_futex(run, ADDR, 2, MASK, None, || Some(2)));
        early = Some(ticket);
        let enc = encode(0, 0, 1, 5);
        assert_eq!(req(&g, (ADDR, OTHER, 1, 0, NOW), &word, enc), Ok(1));
        Disposition::Park
    });
    take(&s, NOW, 2, (early.expect("ticket"), Ok(())));
    admit(&g, 3, 20, 1);
    step(&s, NOW, |run| {
        let ticket = waiting(g.wait_private_futex(run, OTHER, 3, MASK, None, || Some(3)));
        let enc = encode(0, 0, 2, 1);
        assert_eq!(req(&g, (0, OTHER, 0, 1, NOW), &word, enc), Ok(1));
        assert_eq!(s.take_futex_result(run), Some((ticket, Ok(()))));
        Disposition::Park
    });
    no_run(&s, NOW);
}

#[test]
fn addresses_groups_and_closed_reused_tgid_isolate() {
    let (s, g) = setup(760);
    let word = AtomicU32::new(0);
    let high = ADDR + (1u64 << 32);
    let low_ticket = park(&s, &g, (1, ADDR, 7, MASK, None));
    let high_ticket = park(&s, &g, (2, high, 7, 0x2, None));
    let keep = encode(3, 0, 0, 0);
    assert_eq!(req(&g, (OTHER, high, 0, 1, NOW), &word, keep), Ok(1));
    take(&s, NOW, 2, (high_ticket, Ok(())));
    let enc = encode(1, 0, 1, 0);
    assert_eq!(req(&g, (ADDR, OTHER, 1, 0, NOW), &word, enc), Ok(1));
    take(&s, NOW, 1, (low_ticket, Ok(())));
    let second = s.create_group(761).expect("second group");
    let second_ticket = park(&s, &second, (3, ADDR, 7, MASK, None));
    let keep = encode(3, 0, 0, 1);
    assert_eq!(req(&g, (ADDR, OTHER, 1, 0, NOW), &word, keep), Ok(0));
    assert_eq!(req(&second, (ADDR, OTHER, 1, 0, NOW), &word, keep), Ok(1));
    take(&s, NOW, 3, (second_ticket, Ok(())));
    let closed = s.create_group(762).expect("closed group");
    assert!(closed.close());
    let bad = encode(0, 0, 9, 0);
    assert_eq!(req(&closed, (ADDR, OTHER, 1, 0, NOW), &word, bad), Err(-22));
    let reused = s.create_group(762).expect("reused tgid");
    let reused_ticket = park(&s, &reused, (5, ADDR, 7, MASK, None));
    assert_eq!(req(&closed, (ADDR, OTHER, 1, 0, NOW), &word, bad), Err(-22));
    assert_eq!(word.load(Ordering::SeqCst), 1);
    assert_eq!(req(&reused, (ADDR, OTHER, 1, 0, NOW), &word, keep), Ok(1));
    take(&s, NOW, 5, (reused_ticket, Ok(())));
    let other = DispatchSession::default();
    let foreign = other.create_group(760).expect("foreign group");
    let foreign_ticket = park(&other, &foreign, (6, ADDR, 7, MASK, None));
    assert_eq!(req(&g, (ADDR, OTHER, 1, 0, NOW), &word, keep), Ok(0));
    assert_eq!(req(&foreign, (ADDR, OTHER, 1, 0, NOW), &word, keep), Ok(1));
    take(&other, NOW, 6, (foreign_ticket, Ok(())));
}
