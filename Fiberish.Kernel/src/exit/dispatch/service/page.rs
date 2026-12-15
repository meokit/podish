//! Controlled page-read requests over one session-owned `IoQueue`.
//!
//! Each session owns a single default page queue. Tickets carry only the
//! queue-local request id and the globally unique task operation id; the
//! queue and its reverse index remain the only request, byte and barrier
//! authority. Waiting, queued, active and unread page reads are all abandoned
//! immediately through `fk_io_retire`.

use crate::exit::TaskKey;
use crate::io_queue::{fk_io_retire, IoQueue};
use std::collections::HashMap;

/// Opaque page-read ticket bound to one queue-local request and one task
/// async operation. Fields stay private; callers only present handles from
/// their own session's submission.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct PageReadTicket {
    id: i32,
    operation: i64,
}

impl PageReadTicket {
    pub(super) fn id(self) -> i32 {
        self.id
    }
}

#[derive(Default)]
pub(super) struct PageState {
    queue: IoQueue,
    owners: HashMap<i32, (TaskKey, i64)>,
}

impl PageState {
    pub(super) fn submit(
        &mut self,
        key: TaskKey,
        operation: i64,
        ino: i64,
        offset: i64,
    ) -> Result<PageReadTicket, i32> {
        let id = self.queue.submit_page_or_wait(ino, offset)?;
        let previous = self.owners.insert(id, (key, operation));
        debug_assert!(previous.is_none(), "page request id allocated twice");
        Ok(PageReadTicket { id, operation })
    }

    pub(super) fn start(&mut self) -> Option<(PageReadTicket, i64, i64)> {
        loop {
            let (id, ino, offset) = self.queue.start_page()?;
            if let Some(&(_, operation)) = self.owners.get(&id) {
                return Some((PageReadTicket { id, operation }, ino, offset));
            }
            // Without an owner this cannot be a session request; retire it so
            // an active slot is never leaked.
            let _ = fk_io_retire(&mut self.queue, id);
        }
    }

    pub(super) fn owner(&self, ticket: PageReadTicket) -> Option<(TaskKey, i64)> {
        let &(key, operation) = self.owners.get(&ticket.id)?;
        if operation != ticket.operation {
            return None;
        }
        Some((key, operation))
    }

    pub(super) fn finish(&mut self, id: i32, result: i32, data: &[u8]) -> bool {
        self.queue.finish_page(id, result, data)
    }

    pub(super) fn result(&self, id: i32) -> Option<(i32, &[u8])> {
        self.queue.page_result(id)
    }

    pub(super) fn retire(&mut self, ticket: PageReadTicket) {
        if self.owner(ticket).is_none() {
            return;
        }
        self.retire_verified(ticket.id);
    }

    pub(super) fn retire_verified(&mut self, id: i32) {
        self.owners.remove(&id);
        let _ = fk_io_retire(&mut self.queue, id);
    }
}

#[cfg(test)]
mod tests {
    use super::PageReadTicket;
    use crate::resident::{
        DispatchGroup, DispatchSession, DispatchTask, Disposition, InterruptReason, ReadySpec,
        RunTicket,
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

    fn run_once(
        session: &DispatchSession,
        lane: u32,
        now: i64,
        execute: impl FnMut(RunTicket) -> Disposition,
    ) {
        assert_eq!(session.run_ready(lane, 1, || now, execute), 1);
    }

    fn no_run(session: &DispatchSession, lane: u32, now: i64) {
        assert_eq!(
            session.run_ready(lane, 1, || now, |_| panic!("unexpected run")),
            0
        );
    }

    struct Fixture {
        session: DispatchSession,
        group: DispatchGroup,
        first_tid: i32,
        tasks: Vec<DispatchTask>,
    }

    impl Fixture {
        fn new(tgid: i32, first_tid: i32, count: i32) -> Self {
            let session = DispatchSession::default();
            let group = session.create_group(tgid).unwrap();
            let tasks = (0..count)
                .map(|index| {
                    group
                        .admit(
                            first_tid + index,
                            u64::try_from(index).unwrap() + 1,
                            spec(1, i64::from(index)),
                        )
                        .unwrap()
                })
                .collect();
            Self {
                session,
                group,
                first_tid,
                tasks,
            }
        }

        fn run_once(&self, lane: u32, now: i64, execute: impl FnMut(RunTicket) -> Disposition) {
            run_once(&self.session, lane, now, execute);
        }

        fn no_run(&self, lane: u32, now: i64) {
            no_run(&self.session, lane, now);
        }

        fn tid(&self, index: i32) -> i32 {
            self.first_tid + index
        }

        fn park_page_read(&self, now: i64, ino: i64, offset: i64) -> PageReadTicket {
            let mut ticket = None;
            self.run_once(0, now, |run| {
                ticket = Some(self.session.submit_page_read(run, ino, offset).unwrap());
                Disposition::Park
            });
            ticket.unwrap()
        }

        fn park_page_reads(&self, count: i32, ino: i64) -> Vec<PageReadTicket> {
            let mut tickets = Vec::new();
            for index in 0..count {
                let tid = self.tid(index);
                let mut ticket = None;
                self.run_once(0, 0, |run| {
                    assert_eq!(run.tid(), tid);
                    ticket = Some(
                        self.session
                            .submit_page_read(run, ino, 4096 * i64::from(index))
                            .unwrap(),
                    );
                    Disposition::Park
                });
                tickets.push(ticket.unwrap());
            }
            tickets
        }
    }

    #[test]
    fn inline_take_restores_normal_disposition() {
        let fixture = Fixture::new(1901, 1902, 1);
        let session = &fixture.session;
        let mut submitted = None;
        let mut taken = None;
        let data = vec![0x5A; 4096];
        let mut output = [0u8; 4096];
        run_once(session, 0, 0, |run| {
            let ticket = session.submit_page_read(run, 7, 0).unwrap();
            assert_eq!(session.submit_page_read(run, 7, 4096), Err(-16));
            assert_eq!(session.submit_service(run, 1), Err(-16));
            let (started, ino, offset) = session.start_page_read().expect("start page");
            assert_eq!((started, ino, offset), (ticket, 7, 0));
            assert_eq!(session.start_page_read(), None);
            assert!(session.complete_page_read(ticket, 4096, &data, 10));
            assert!(!session.complete_page_read(ticket, 4096, &data, 10));
            taken = session.take_page_read(run, &mut output);
            assert_eq!(session.take_page_read(run, &mut output), None);
            submitted = Some(ticket);
            Disposition::Park
        });
        assert_eq!(taken, Some((submitted.unwrap(), 4096)));
        assert!(output.iter().all(|&b| b == 0x5A));
        // Inline take restored the callback's normal Park disposition.
        fixture.no_run(0, 11);
        assert!(fixture.tasks[0].wake(12));
        run_once(session, 0, 12, |run| {
            assert_eq!(session.take_page_read(run, &mut output), None);
            Disposition::Exit
        });
    }

    #[test]
    fn pending_forces_park_and_early_publication_forces_requeue() {
        let fixture = Fixture::new(1903, 1904, 1);
        let session = &fixture.session;
        let mut pending = None;
        assert_eq!(
            session.run_ready(
                0,
                2,
                || 0,
                |run| {
                    pending = Some(session.submit_page_read(run, 5, 4096).unwrap());
                    Disposition::Requeue
                }
            ),
            1
        );
        let pending = pending.unwrap();
        fixture.no_run(0, 1);
        assert!(!fixture.tasks[0].wake(2), "service link owns readiness");
        let (started, ino, offset) = session.start_page_read().unwrap();
        assert_eq!((started, ino, offset), (pending, 5, 4096));
        let data = vec![0x33; 100];
        assert!(session.complete_page_read(started, 100, &data, 3));
        let mut small = [0u8; 99];
        let mut large = [0u8; 100];
        let mut taken = None;
        run_once(session, 0, 4, |run| {
            assert_eq!(session.take_page_read(run, &mut small), None);
            assert!(small.iter().all(|&b| b == 0));
            taken = session.take_page_read(run, &mut large);
            assert_eq!(session.take_page_read(run, &mut large), None);
            Disposition::Park
        });
        assert_eq!(taken, Some((pending, 100)));
        assert!(large.iter().all(|&b| b == 0x33));
        fixture.no_run(0, 5);

        let early_group = session.create_group(1905).unwrap();
        let _early = early_group.admit(1906, 2, spec(1, 0)).unwrap();
        let mut first_run = None;
        let mut ticket = None;
        run_once(session, 0, 6, |run| {
            first_run = Some(run);
            let t = session.submit_page_read(run, 9, 0).unwrap();
            let (started, _, _) = session.start_page_read().unwrap();
            assert_eq!(started, t);
            assert!(session.complete_page_read(t, 0, &[], 7));
            ticket = Some(t);
            Disposition::Park
        });
        let ticket = ticket.unwrap();
        let first_run = first_run.unwrap();
        let mut output = [0xEEu8; 4];
        let mut second_run = None;
        run_once(session, 0, 8, |run| {
            second_run = Some(run);
            assert_ne!(run.generation(), first_run.generation());
            assert_eq!(session.submit_page_read(run, 9, 0), Err(-16));
            assert_eq!(session.take_page_read(run, &mut output), Some((ticket, 0)));
            assert_eq!(session.take_page_read(run, &mut output), None);
            assert!(output.iter().all(|&b| b == 0xEE));
            Disposition::Exit
        });
        assert!(second_run.is_some());
        fixture.no_run(0, 9);
    }

    #[test]
    fn foreign_session_same_queue_id_is_rejected() {
        let fa = Fixture::new(1910, 1911, 1);
        let fb = Fixture::new(1910, 1911, 1);
        let ticket_a = fa.park_page_read(0, 1, 0);
        let ticket_b = fb.park_page_read(0, 1, 4096);
        assert_eq!(ticket_a.id, ticket_b.id, "numeric queue ids collide");
        assert_ne!(ticket_a, ticket_b);
        let data = vec![0xAB; 4096];
        assert!(!fa.session.complete_page_read(ticket_b, 4096, &data, 1));
        assert!(!fb.session.complete_page_read(ticket_a, 4096, &data, 1));
        let (started_a, ino_a, offset_a) = fa.session.start_page_read().unwrap();
        let (started_b, ino_b, offset_b) = fb.session.start_page_read().unwrap();
        assert_eq!((started_a, ino_a, offset_a), (ticket_a, 1, 0));
        assert_eq!((started_b, ino_b, offset_b), (ticket_b, 1, 4096));
        assert!(!fa.session.complete_page_read(ticket_b, 4096, &data, 2));
        assert!(!fb.session.complete_page_read(ticket_a, 4096, &data, 2));
        let wrong = PageReadTicket {
            id: ticket_a.id,
            operation: ticket_a.operation.wrapping_add(1),
        };
        assert!(!fa.session.complete_page_read(wrong, 4096, &data, 3));
        assert!(fa.session.complete_page_read(ticket_a, 4096, &data, 4));
        assert!(!fb.session.complete_page_read(ticket_a, 4096, &data, 4));
        let mut output = [0u8; 4096];
        let mut run_a = None;
        fa.run_once(0, 5, |run| {
            run_a = Some(run);
            assert_eq!(fb.session.take_page_read(run, &mut output), None);
            assert_eq!(
                fa.session.take_page_read(run, &mut output),
                Some((ticket_a, 4096))
            );
            Disposition::Park
        });
        assert!(output.iter().all(|&b| b == 0xAB));
        assert_eq!(fb.session.take_page_read(run_a.unwrap(), &mut output), None);
        assert!(fb.session.complete_page_read(ticket_b, 2, &[7, 8], 6));
        let mut output_b = [0u8; 2];
        let mut taken_b = None;
        fb.run_once(0, 6, |run| {
            taken_b = fb.session.take_page_read(run, &mut output_b);
            Disposition::Exit
        });
        assert_eq!(taken_b, Some((ticket_b, 2)));
        assert_eq!(output_b, [7, 8]);
    }

    #[test]
    fn stale_run_and_reused_tid_are_rejected() {
        let fixture = Fixture::new(1920, 1921, 1);
        let session = &fixture.session;
        let mut old_run = None;
        let mut old_ticket = None;
        let mut output = [0u8; 8];
        run_once(session, 0, 0, |run| {
            old_run = Some(run);
            let ticket = session.submit_page_read(run, 1, 0).unwrap();
            old_ticket = Some(ticket);
            let (started, _, _) = session.start_page_read().unwrap();
            assert_eq!(started, ticket);
            assert!(session.complete_page_read(started, 3, &[1, 2, 3], 1));
            assert_eq!(session.take_page_read(run, &mut output), Some((ticket, 3)));
            Disposition::Park
        });
        let old_run = old_run.unwrap();
        let old_ticket = old_ticket.unwrap();
        assert_eq!(session.submit_page_read(old_run, 1, 0), Err(-22));
        assert_eq!(session.take_page_read(old_run, &mut output), None);
        assert!(fixture.tasks[0].close());
        let replacement = fixture.group.admit(1921, 2, spec(1, 0)).unwrap();
        let mut new_ticket = None;
        run_once(session, 0, 1, |run| {
            assert_eq!(run.tid(), 1921);
            assert_ne!(run, old_run);
            assert_eq!(session.submit_page_read(old_run, 1, 0), Err(-22));
            assert_eq!(session.take_page_read(old_run, &mut output), None);
            let ticket = session.submit_page_read(run, 1, 4096).unwrap();
            assert_ne!(ticket, old_ticket);
            new_ticket = Some(ticket);
            let (started, _, _) = session.start_page_read().unwrap();
            assert_eq!(started, ticket);
            assert!(session.complete_page_read(started, 2, &[9, 9], 2));
            assert!(!session.complete_page_read(old_ticket, 2, &[8, 8], 2));
            assert_eq!(session.take_page_read(run, &mut output), Some((ticket, 2)));
            Disposition::Exit
        });
        assert!(new_ticket.is_some());
        assert!(!replacement.close());
    }

    #[test]
    fn signal_keeps_read_live_while_close_unwind_and_group_close_retire() {
        let fixture = Fixture::new(1930, 1931, 1);
        let session = &fixture.session;
        let mut run_slot = None;
        let mut active = None;
        let mut output = [0u8; 2];
        run_once(session, 0, 0, |run| {
            run_slot = Some(run);
            let first = session.submit_page_read(run, 3, 0).unwrap();
            let (started, _, _) = session.start_page_read().unwrap();
            assert_eq!(started, first);
            assert!(session
                .request_interrupt(run, InterruptReason::Signal)
                .is_some());
            assert!(session
                .interrupts(run)
                .unwrap()
                .contains(InterruptReason::Signal));
            assert!(session.complete_page_read(first, 2, &[1, 2], 1));
            assert_eq!(session.take_page_read(run, &mut output), Some((first, 2)));
            let second = session.submit_page_read(run, 3, 4096).unwrap();
            let (started, _, _) = session.start_page_read().unwrap();
            assert_eq!(started, second);
            active = Some(second);
            assert!(fixture.tasks[0].close());
            Disposition::Park
        });
        let active = active.unwrap();
        assert!(!session.complete_page_read(active, 0, &[], 2));
        assert_eq!(session.start_page_read(), None);
        fixture.no_run(0, 2);
        assert!(!fixture.tasks[0].close());
        assert_eq!(session.submit_page_read(run_slot.unwrap(), 3, 0), Err(-22));

        let unwind_group = session.create_group(1932).unwrap();
        let unwind_task = unwind_group.admit(1933, 2, spec(1, 0)).unwrap();
        let unwound = Cell::new(None);
        let panic = std::panic::catch_unwind(AssertUnwindSafe(|| {
            run_once(session, 0, 3, |run| {
                let ticket = session.submit_page_read(run, 4, 4096).unwrap();
                let (started, _, _) = session.start_page_read().unwrap();
                assert_eq!(started, ticket);
                unwound.set(Some(ticket));
                panic!("controlled page unwind");
            });
        }));
        let payload = panic.expect_err("callback panic must unwind");
        assert_eq!(
            payload.downcast_ref::<&str>(),
            Some(&"controlled page unwind")
        );
        let ticket = unwound.get().unwrap();
        assert!(!session.complete_page_read(ticket, 0, &[], 4));
        assert_eq!(session.start_page_read(), None);
        assert!(!unwind_task.close());

        let parked_group = session.create_group(1934).unwrap();
        let parked_task = parked_group.admit(1935, 3, spec(1, 0)).unwrap();
        let mut parked = None;
        run_once(session, 0, 5, |run| {
            parked = Some(session.submit_page_read(run, 6, 0).unwrap());
            Disposition::Park
        });
        let parked = parked.unwrap();
        assert!(parked_group.close());
        assert!(!session.complete_page_read(parked, 0, &[], 6));
        assert_eq!(session.start_page_read(), None);
        assert!(!parked_task.close());
    }

    #[test]
    fn validation_preserves_errors_and_eof_without_touching_output() {
        let fixture = Fixture::new(940, 941, 1);
        let session = &fixture.session;
        let mut output = [0xCCu8; 8];
        run_once(session, 0, 0, |run| {
            for (ino, offset) in [(-1, 0), (1, -1), (1, 1), (1, 4095), (1, i64::MAX - 4095)] {
                assert_eq!(session.submit_page_read(run, ino, offset), Err(-22));
            }
            let ticket = session.submit_page_read(run, 1, 0).unwrap();
            assert_eq!(session.submit_page_read(run, 1, 4096), Err(-16));
            assert_eq!(session.submit_service(run, 0), Err(-16));
            let (started, ino, offset) = session.start_page_read().unwrap();
            assert_eq!((started, ino, offset), (ticket, 1, 0));
            let data = vec![0u8; 4096];
            assert!(!session.complete_page_read(ticket, 4096, &data[..100], 1));
            assert!(!session.complete_page_read(ticket, -5, &[1u8], 1));
            assert!(!session.complete_page_read(ticket, 4097, &data, 1));
            assert!(!session.complete_page_read(ticket, 1, &data[..2], 1));
            assert!(session.complete_page_read(ticket, -5, &[], 2));
            assert!(!session.complete_page_read(ticket, -5, &[], 2));
            assert_eq!(session.submit_page_read(run, 1, 0), Err(-16));
            assert_eq!(session.take_page_read(run, &mut output), Some((ticket, -5)));
            assert!(output.iter().all(|&b| b == 0xCC));
            assert_eq!(session.take_page_read(run, &mut output), None);

            let eof = session.submit_page_read(run, 1, 4096).unwrap();
            let (started, _, _) = session.start_page_read().unwrap();
            assert_eq!(started, eof);
            assert!(session.complete_page_read(eof, 0, &[], 3));
            assert_eq!(session.take_page_read(run, &mut output), Some((eof, 0)));
            assert!(output.iter().all(|&b| b == 0xCC));

            let bad = session.submit_page_read(run, 1, 8192).unwrap();
            let (started, _, _) = session.start_page_read().unwrap();
            assert_eq!(started, bad);
            assert!(!session.complete_page_read(bad, 0, &[1u8], 4));
            assert!(session.complete_page_read(bad, 0, &[], 5));
            assert_eq!(session.take_page_read(run, &mut output), Some((bad, 0)));
            Disposition::Exit
        });
    }

    #[test]
    fn scalar_and_page_queues_coexist_without_credit_interference() {
        let fixture = Fixture::new(950, 951, 18);
        let session = &fixture.session;
        let page_tickets = fixture.park_page_reads(17, 1);
        for _ in 0..16 {
            session.start_page_read().expect("page start");
        }
        assert_eq!(session.start_page_read(), None, "17th waits for credit");

        let scalar_tid = fixture.tid(17);
        let mut scalar_ticket = None;
        fixture.run_once(0, 0, |run| {
            assert_eq!(run.tid(), scalar_tid);
            let ticket = session.submit_service(run, 0xBEEF).unwrap();
            assert_eq!(session.submit_page_read(run, 1, 0), Err(-16));
            scalar_ticket = Some(ticket);
            Disposition::Park
        });
        let scalar_ticket = scalar_ticket.unwrap();
        assert_eq!(session.start_service(), Some((scalar_ticket, 0xBEEF)));
        assert!(session.complete_service(scalar_ticket, 0x1234, 1));
        let mut scalar_taken = None;
        fixture.run_once(0, 2, |run| {
            assert_eq!(run.tid(), scalar_tid);
            scalar_taken = session.take_service_result(run);
            assert_eq!(session.take_service_result(run), None);
            Disposition::Exit
        });
        assert_eq!(scalar_taken, Some((scalar_ticket, 0x1234)));

        let first_tid = fixture.tid(0);
        let first_ticket = page_tickets[0];
        let data = vec![0x44; 4096];
        assert!(session.complete_page_read(first_ticket, 4096, &data, 10));
        assert_eq!(
            session.start_page_read(),
            None,
            "unread reply still holds credit"
        );
        let mut output = [0u8; 4096];
        let mut page_taken = None;
        fixture.run_once(0, 11, |run| {
            assert_eq!(run.tid(), first_tid);
            page_taken = session.take_page_read(run, &mut output);
            Disposition::Park
        });
        assert_eq!(page_taken, Some((first_ticket, 4096)));
        let (promoted, ino, offset) = session
            .start_page_read()
            .expect("waiting page promoted after take");
        assert_eq!(promoted, page_tickets[16]);
        assert_eq!((ino, offset), (1, 16 * 4096));
        assert_eq!(session.start_page_read(), None);
    }

    #[test]
    fn saturated_scalar_queue_does_not_block_page_reads() {
        let fixture = Fixture::new(960, 961, 17);
        let session = &fixture.session;
        for index in 0..16 {
            let tid = fixture.tid(index);
            fixture.run_once(0, 0, |run| {
                assert_eq!(run.tid(), tid);
                assert!(session
                    .submit_service(run, 0x10 + u64::try_from(index).unwrap())
                    .is_ok());
                Disposition::Park
            });
        }
        let page_tid = fixture.tid(16);
        let mut ticket = None;
        let mut output = [0u8; 2];
        fixture.run_once(0, 0, |run| {
            assert_eq!(run.tid(), page_tid);
            assert_eq!(session.submit_service(run, 0), Err(-11));
            let t = session.submit_page_read(run, 1, 0).unwrap();
            ticket = Some(t);
            let (started, _, _) = session.start_page_read().unwrap();
            assert_eq!(started, t);
            assert!(session.complete_page_read(t, 2, &[3, 4], 1));
            assert_eq!(session.take_page_read(run, &mut output), Some((t, 2)));
            Disposition::Exit
        });
        assert!(ticket.is_some());
        assert_eq!(output, [3, 4]);
    }

    #[test]
    fn unread_reply_holds_credit_until_cleanup_retires_it() {
        let fixture = Fixture::new(970, 971, 17);
        let session = &fixture.session;
        let tickets = fixture.park_page_reads(17, 2);
        for _ in 0..16 {
            session.start_page_read().expect("page start");
        }
        assert_eq!(session.start_page_read(), None);
        let first = tickets[0];
        let data = vec![0x77; 4096];
        assert!(session.complete_page_read(first, 4096, &data, 1));
        assert_eq!(
            session.start_page_read(),
            None,
            "unread reply keeps its byte credit"
        );
        assert!(fixture.tasks[0].close());
        assert!(!session.complete_page_read(first, 4096, &data, 2));
        let (promoted, ino, offset) = session
            .start_page_read()
            .expect("waiting page promoted after cleanup");
        assert_eq!(promoted, tickets[16]);
        assert_eq!((ino, offset), (2, 16 * 4096));
        assert!(!fixture.tasks[0].close());
    }
}
