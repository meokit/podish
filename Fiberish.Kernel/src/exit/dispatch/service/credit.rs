//! Focused credit-wait regressions for controlled host service submission.

use crate::resident::{
    DispatchGroup, DispatchSession, DispatchTask, Disposition, ReadySpec, RunTicket, ServiceTicket,
    WaitOutcome,
};
use std::cell::Cell;
use std::panic::AssertUnwindSafe;

fn spec(allowed: u64, order: i64) -> ReadySpec {
    ReadySpec {
        allowed,
        rank: 10,
        since: 0,
        order,
    }
}

struct Fixture {
    session: DispatchSession,
    group: DispatchGroup,
    tasks: Vec<DispatchTask>,
    first_tid: i32,
}

impl Fixture {
    fn new(tgid: i32, first_tid: i32, count: usize, allowed: impl Fn(usize) -> u64) -> Self {
        let session = DispatchSession::default();
        let group = session.create_group(tgid).unwrap();
        let tasks = (0..count)
            .map(|index| {
                let tid = first_tid + index as i32;
                group
                    .admit(tid, index as u64 + 1, spec(allowed(index), index as i64))
                    .unwrap()
            })
            .collect();
        Self {
            session,
            group,
            tasks,
            first_tid,
        }
    }

    fn saturated(
        tgid: i32,
        first_tid: i32,
        count: usize,
        allowed: impl Fn(usize) -> u64,
    ) -> (Self, Vec<ServiceTicket>) {
        let fixture = Self::new(tgid, first_tid, count, allowed);
        let mut tickets = Vec::new();
        for _ in 0..16 {
            fixture.run_once(0, 0, |run| {
                tickets.push(fixture.submit(run, u64::from(run.tid() as u32)));
                Disposition::Park
            });
        }
        (fixture, tickets)
    }

    fn submit(&self, run: RunTicket, payload: u64) -> ServiceTicket {
        self.session.submit_service_or_wait(run, payload).unwrap()
    }

    fn pending(&self, run: RunTicket, payload: u64) -> ServiceTicket {
        let ticket = self.submit(run, payload);
        assert_eq!(self.session.submit_service_or_wait(run, 0), Err(-16));
        ticket
    }

    fn run_once(&self, lane: u32, now: i64, execute: impl FnMut(RunTicket) -> Disposition) {
        assert_eq!(self.session.run_ready(lane, 1, || now, execute), 1);
    }

    fn no_run(&self, lane: u32, now: i64) {
        assert_eq!(self.session.run_ready(lane, 1, || now, |_| panic!()), 0);
    }

    fn enroll(&self, lane: u32, payload: u64) -> ServiceTicket {
        let mut ticket = None;
        self.run_once(lane, 0, |run| {
            ticket = Some(self.pending(run, payload));
            Disposition::Park
        });
        ticket.unwrap()
    }

    fn complete(&self, ticket: ServiceTicket, result: i64, now: i64) -> bool {
        self.session.complete_service(ticket, result, now)
    }

    fn service(&self, expected: Option<(ServiceTicket, u64)>) {
        assert_eq!(self.session.start_service(), expected);
    }

    fn take(&self, run: RunTicket) -> Option<(ServiceTicket, i64)> {
        self.session.take_service_result(run)
    }

    fn activate_all(&self, tickets: &[ServiceTicket]) {
        let mut active = Vec::new();
        while let Some((ticket, _)) = self.session.start_service() {
            active.push(ticket);
        }
        assert_eq!(active, tickets);
    }

    fn start_ordered(&self, expected: &[ServiceTicket]) -> Vec<(ServiceTicket, u64)> {
        let mut started = Vec::new();
        while let Some(entry) = self.session.start_service() {
            started.push(entry);
        }
        assert_eq!(
            started
                .iter()
                .map(|(ticket, _)| *ticket)
                .collect::<Vec<_>>(),
            expected
        );
        started
    }
}

#[test]
fn waiting_request_is_hidden_until_credit_and_promotes_in_ticket_fifo_order() {
    let (fixture, tickets) = Fixture::saturated(220, 221, 19, |_| 1);
    let mut first = None;
    fixture.run_once(0, 0, |run| {
        let ticket = fixture.pending(run, 0x1717);
        assert!(ticket.0 > tickets[15].0);
        first = Some(ticket);
        Disposition::Requeue
    });
    let first = first.unwrap();
    assert!(
        !fixture.tasks[16].wake(1),
        "unresolved wait must still park"
    );
    let second = fixture.enroll(0, 0x1818);
    assert!(second.0 > first.0);
    assert!(fixture.tasks[5].close(), "cancel one queued request");
    let newcomer = fixture.enroll(0, 0x1919);
    assert!(newcomer.0 > second.0);

    let expected = tickets
        .iter()
        .enumerate()
        .filter(|(index, _)| *index != 5)
        .map(|(_, ticket)| *ticket)
        .chain(std::iter::once(first))
        .collect::<Vec<_>>();
    let started = fixture.start_ordered(&expected);
    assert_eq!(started.len(), 16);
    assert_eq!(started.last(), Some(&(first, 0x1717)));
    fixture.service(None);

    assert!(fixture.tasks[0].close());
    assert!(fixture.complete(tickets[0], 0x10, 10));
    fixture.service(Some((second, 0x1818)));
    assert!(fixture.tasks[1].close());
    assert!(fixture.complete(tickets[1], 0x11, 11));
    fixture.service(Some((newcomer, 0x1919)));
    fixture.service(None);
}

#[test]
fn canceling_wait_and_closing_active_free_no_credit_until_detached_completion() {
    let (fixture, tickets) = Fixture::saturated(230, 231, 18, |_| 0b11);
    let first = fixture.enroll(0, 0x1717);
    let second = fixture.enroll(0, 0x1818);
    assert!(fixture.tasks[16].close(), "cancel a waiting task");
    assert!(!fixture.complete(first, 0xBAD, 1));
    fixture.activate_all(&tickets);
    fixture.service(None);

    assert!(fixture.tasks[0].close(), "close an active task");
    fixture.service(None);
    let idle = fixture.session.arm_idle(1, 0).expect("lane 1 idle");
    assert!(fixture.complete(tickets[0], 0xDEAD, 10));
    assert!(!fixture.complete(tickets[0], 0xDEAD, 10));
    assert_eq!(idle.recheck(), Ok(None), "promotion notified an idle lane");
    drop(idle);
    fixture.service(Some((second, 0x1818)));

    let _replacement = fixture
        .group
        .admit(fixture.first_tid + 16, 99, spec(0b11, -1))
        .unwrap();
    let mut fresh = None;
    fixture.run_once(0, 12, |run| {
        assert_eq!(run.tid(), fixture.first_tid + 16);
        assert_eq!(fixture.take(run), None);
        let ticket = fixture.submit(run, 0x222);
        assert_ne!(ticket, first);
        assert!(ticket.0 > second.0);
        fresh = Some(ticket);
        Disposition::Park
    });
    let fresh = fresh.unwrap();
    assert!(fixture.complete(second, 0x77, 13));
    fixture.service(Some((fresh, 0x222)));
    assert!(!fixture.complete(first, 0, 14));
}

#[test]
fn unwind_and_exit_remove_waits_without_credit_or_promotion() {
    let (fixture, tickets) = Fixture::saturated(250, 251, 20, |_| 1);
    let first = fixture.enroll(0, 0x101);
    let second = fixture.enroll(0, 0x202);
    let unwound = Cell::new(None);
    let panic = std::panic::catch_unwind(AssertUnwindSafe(|| {
        fixture.run_once(0, 0, |run| {
            unwound.set(Some(fixture.submit(run, 0x303)));
            panic!("controlled wait unwind");
        });
    }));
    let payload = panic.expect_err("callback panic must unwind");
    assert_eq!(
        payload.downcast_ref::<&str>(),
        Some(&"controlled wait unwind")
    );
    let third = unwound.get().unwrap();
    assert!(third.0 > second.0);
    assert!(!fixture.complete(third, 0, 0));
    assert!(!fixture.tasks[18].close());

    let exited = Cell::new(None);
    fixture.run_once(0, 0, |run| {
        exited.set(Some(fixture.submit(run, 0x404)));
        Disposition::Exit
    });
    let exited = exited.get().unwrap();
    assert!(exited.0 > third.0);
    assert!(!fixture.complete(exited, 0, 0));
    assert!(!fixture.tasks[19].close());

    for index in 0..3 {
        assert!(fixture.tasks[index].close());
    }
    let expected = tickets[3..]
        .iter()
        .copied()
        .chain([first, second])
        .collect::<Vec<_>>();
    let started = fixture.start_ordered(&expected);
    assert_eq!(started.len(), 15);
    assert_eq!(started.last(), Some(&(second, 0x202)));
    assert!(started
        .iter()
        .all(|(ticket, _)| *ticket != third && *ticket != exited));
    fixture.service(None);
}

#[test]
fn waiting_ticket_early_reply_overrides_park_and_requeues_once() {
    let (fixture, tickets) = Fixture::saturated(280, 281, 17, |_| 1);
    fixture.activate_all(&tickets);
    assert!(fixture.tasks[0].close());
    let mut waiting = None;
    fixture.run_once(0, 0, |run| {
        let ticket = fixture.pending(run, 0x1717);
        assert!(fixture.complete(tickets[0], 0x10, 10));
        fixture.service(Some((ticket, 0x1717)));
        assert!(fixture.complete(ticket, 0x20, 11));
        waiting = Some(ticket);
        Disposition::Park
    });
    let waiting = waiting.unwrap();
    fixture.run_once(0, 12, |run| {
        assert_eq!(run.tid(), fixture.first_tid + 16);
        assert_eq!(fixture.take(run), Some((waiting, 0x20)));
        assert_eq!(fixture.take(run), None);
        Disposition::Exit
    });
    fixture.no_run(0, 13);
}

#[test]
fn inline_consumed_wait_keeps_regular_park_and_allows_resubmission() {
    let (fixture, tickets) = Fixture::saturated(290, 291, 17, |_| 1);
    fixture.activate_all(&tickets);
    assert!(fixture.tasks[0].close());
    let mut consumed = None;
    fixture.run_once(0, 0, |run| {
        let ticket = fixture.pending(run, 0x1111);
        assert!(fixture.complete(tickets[0], 0x10, 10));
        fixture.service(Some((ticket, 0x1111)));
        assert!(fixture.complete(ticket, 0x55, 11));
        assert_eq!(fixture.take(run), Some((ticket, 0x55)));
        assert_eq!(fixture.take(run), None);
        let next = fixture.submit(run, 0x2222);
        assert_ne!(next, ticket);
        fixture.service(Some((next, 0x2222)));
        assert!(fixture.complete(next, 0x66, 12));
        assert_eq!(fixture.take(run), Some((next, 0x66)));
        consumed = Some(ticket);
        Disposition::Park
    });
    assert!(consumed.is_some());
    fixture.no_run(0, 13);
    assert!(fixture.tasks[16].wake(13));
    assert!(!fixture.tasks[16].wake(13));
    fixture.run_once(0, 14, |run| {
        assert_eq!(run.tid(), fixture.first_tid + 16);
        Disposition::Exit
    });
}

#[test]
fn promoted_wait_completion_honors_mm_pause_and_idle_rules() {
    let (fixture, tickets) =
        Fixture::saturated(300, 301, 17, |index| if index == 16 { 0b100 } else { 1 });
    fixture.activate_all(&tickets);
    assert!(fixture.tasks[0].close());
    let waiting = fixture.enroll(2, 0xCAFE);
    let idle = fixture.session.arm_idle(2, 0).expect("lane 2 idle");
    assert!(fixture.complete(tickets[0], 0x10, 10));
    assert_eq!(idle.recheck(), Ok(None), "promotion notified idle lane");
    fixture.service(Some((waiting, 0xCAFE)));
    assert_eq!(idle.recheck(), Ok(None), "start notified idle lane");

    let pause = fixture.group.pause_memory().expect("pause task MM");
    assert!(pause.is_drained());
    assert!(fixture.complete(waiting, 0x55, 11));
    assert_eq!(
        idle.recheck(),
        Ok(None),
        "paused completion notified idle lane"
    );
    drop(idle);
    fixture.no_run(2, 12);
    let idle = fixture
        .session
        .arm_idle(2, 12)
        .expect("lane 2 idle while paused");
    drop(pause);
    assert_eq!(idle.recheck(), Ok(Some(WaitOutcome::Notified)));
    drop(idle);
    fixture.run_once(2, 13, |run| {
        assert_eq!(run.tid(), fixture.first_tid + 16);
        assert_eq!(fixture.take(run), Some((waiting, 0x55)));
        assert_eq!(fixture.take(run), None);
        Disposition::Exit
    });
}

#[test]
fn group_close_cleans_waits_and_promotions_without_notification() {
    let (fixture, tickets) = Fixture::saturated(320, 321, 18, |_| 0b11);
    let first = fixture.enroll(0, 0x111);
    let second = fixture.enroll(0, 0x222);
    let idle = fixture.session.arm_idle(1, 0).expect("lane 1 idle");
    assert!(fixture.group.close());
    assert_eq!(idle.recheck(), Ok(None));
    fixture.service(None);
    for ticket in tickets.iter().copied().chain([first, second]) {
        assert!(!fixture.complete(ticket, 0, 0));
    }
    drop(idle);

    let replacement_group = fixture.session.create_group(320).expect("reuse TGID");
    let _replacement = replacement_group
        .admit(321, 1, spec(1, 0))
        .expect("reuse TID");
    let mut fresh = None;
    fixture.run_once(0, 1, |run| {
        let ticket = fixture.submit(run, 0x999);
        assert!(!tickets.contains(&ticket));
        assert_ne!(ticket, first);
        assert_ne!(ticket, second);
        fixture.service(Some((ticket, 0x999)));
        assert!(fixture.complete(ticket, 0x44, 2));
        assert_eq!(fixture.take(run), Some((ticket, 0x44)));
        fresh = Some(ticket);
        Disposition::Exit
    });
    assert!(fresh.is_some());
    fixture.service(None);
}
