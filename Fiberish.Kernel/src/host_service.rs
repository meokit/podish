//! Bounded per-session FIFO for managed host device drivers.
//!
//! `ServiceQueue` owns queue ordering, capacity, nonreusable tickets, queued
//! cancellation and out-of-order active completion. `HostService` is the
//! current single-active ABI adapter over the same core. No guest or host
//! pointer is retained: a guest address is only a `u64` scalar that the real
//! managed driver validates at execution time. C# owns the managed file/task
//! roots, driver invocation and ValueTask completion.

use std::collections::VecDeque;
use std::sync::atomic::{AtomicI64, Ordering};

const DEPTH: usize = 16;
const AGAIN: i32 = -11; // -EAGAIN: bounded queue saturated
const CLOSED: i32 = -5; // -EIO: session queue shut down
const OVERFLOW: i32 = -75; // -EOVERFLOW: ticket space exhausted

// Tickets are process-wide and never reused, including across sessions.
static NEXT_TICKET: AtomicI64 = AtomicI64::new(1);

fn allocate_ticket(counter: &AtomicI64) -> Option<i64> {
    let mut current = counter.load(Ordering::Relaxed);
    loop {
        if current <= 0 {
            return None;
        }
        let next = current.checked_add(1)?;
        match counter.compare_exchange_weak(current, next, Ordering::Relaxed, Ordering::Relaxed) {
            Ok(_) => return Some(current),
            Err(actual) => current = actual,
        }
    }
}

fn next_ticket() -> Option<i64> {
    allocate_ticket(&NEXT_TICKET)
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
struct Request {
    fd: i32,
    request: u32,
    arg: u64,
}

// Detached ticket allocated by `ServiceQueue` for a request waiting on
// bounded credit. Only this module constructs it, and enqueueing consumes it,
// so queued ordering can only gain tickets issued by the shared allocator.
pub(crate) struct ReservedTicket(i64);

impl ReservedTicket {
    pub(crate) fn id(&self) -> i64 {
        self.0
    }
}

pub(crate) enum Admission {
    Queued(i64),
    Reserved(ReservedTicket),
}

// Bounded queue core shared by the single-active managed adapter and Rust
// clients. Every operation runs under an exclusive caller borrow; storage is
// reserved once at construction so no operation allocates.
pub(crate) struct ServiceQueue<T: Copy> {
    queued: VecDeque<(i64, T)>,
    active: Vec<(i64, T)>,
    closed: bool,
}

impl<T: Copy> Default for ServiceQueue<T> {
    fn default() -> Self {
        Self {
            queued: VecDeque::with_capacity(DEPTH),
            active: Vec::with_capacity(DEPTH),
            closed: false,
        }
    }
}

impl<T: Copy> ServiceQueue<T> {
    fn occupied(&self) -> usize {
        self.queued.len() + self.active.len()
    }

    // Accept one owned payload or reject it before any external side effect.
    pub(crate) fn submit(&mut self, payload: T) -> Result<i64, i32> {
        if self.closed {
            return Err(CLOSED);
        }
        if self.occupied() >= DEPTH {
            return Err(AGAIN);
        }
        let Some(ticket) = next_ticket() else {
            return Err(OVERFLOW);
        };
        self.queued.push_back((ticket, payload));
        Ok(ticket)
    }

    // Accept immediately while a slot is free, otherwise allocate a detached
    // reservation from the same ticket allocator for a FIFO credit wait.
    pub(crate) fn submit_or_reserve(&mut self, payload: T) -> Result<Admission, i32> {
        match self.submit(payload) {
            Ok(ticket) => Ok(Admission::Queued(ticket)),
            Err(AGAIN) => {
                let Some(ticket) = next_ticket() else {
                    return Err(OVERFLOW);
                };
                Ok(Admission::Reserved(ReservedTicket(ticket)))
            }
            Err(error) => Err(error),
        }
    }

    // Enqueue one detached reservation at the queued tail. The reservation and
    // payload are returned unchanged when no slot is available.
    pub(crate) fn enqueue_reserved(
        &mut self,
        ticket: ReservedTicket,
        payload: T,
    ) -> Result<(), (ReservedTicket, T)> {
        if self.closed || self.occupied() >= DEPTH {
            return Err((ticket, payload));
        }
        self.queued.push_back((ticket.0, payload));
        Ok(())
    }

    // Start the oldest queued entry while fewer than max_active calls are
    // outstanding. Active calls stay tracked until complete().
    pub(crate) fn start(&mut self, max_active: usize) -> Option<(i64, T)> {
        if self.closed || self.active.len() >= max_active.min(DEPTH) {
            return None;
        }
        let entry = self.queued.pop_front()?;
        self.active.push(entry);
        Some(entry)
    }

    // Cancel only a queued entry; an active call already has an external side
    // effect and must complete through complete().
    pub(crate) fn cancel(&mut self, ticket: i64) -> Option<T> {
        let index = self.queued.iter().position(|(id, _)| *id == ticket)?;
        self.queued.remove(index).map(|(_, payload)| payload)
    }

    // Release any active ticket exactly once, in any order. Late, duplicate and
    // foreign tickets are ignored.
    pub(crate) fn complete(&mut self, ticket: i64) -> Option<T> {
        let index = self.active.iter().position(|(id, _)| *id == ticket)?;
        Some(self.active.swap_remove(index).1)
    }

    // Reject new submissions and starts and drop queued entries. Active calls
    // remain until completed so their accepted side effects are not lost.
    pub(crate) fn close(&mut self) -> usize {
        self.closed = true;
        let dropped = self.queued.len();
        self.queued.clear();
        dropped
    }
}

#[derive(Default)]
pub struct HostService {
    queue: ServiceQueue<Request>,
}

impl HostService {
    // Accept one owned scalar ioctl request or reject it before any managed
    // driver side effect can be scheduled.
    pub(crate) fn submit(&mut self, fd: i32, request: u32, arg: u64, out_ticket: &mut i64) -> i32 {
        *out_ticket = 0;
        match self.queue.submit(Request { fd, request, arg }) {
            Ok(ticket) => {
                *out_ticket = ticket;
                0
            }
            Err(error) => error,
        }
    }

    // Start the oldest accepted operation only when no other driver call is
    // active. Rust clears the queue position and marks the ticket active
    // atomically; the caller invokes the managed driver after this returns.
    pub(crate) fn next(
        &mut self,
        out_ticket: &mut i64,
        out_fd: &mut i32,
        out_request: &mut u32,
        out_arg: &mut u64,
    ) -> i32 {
        *out_ticket = 0;
        *out_fd = 0;
        *out_request = 0;
        *out_arg = 0;
        let Some((ticket, request)) = self.queue.start(1) else {
            return 0;
        };
        *out_ticket = ticket;
        *out_fd = request.fd;
        *out_request = request.request;
        *out_arg = request.arg;
        1
    }

    // Cancel a request that has not started yet. An active call has already
    // dispatched its side effect and must complete through complete().
    pub(crate) fn cancel(&mut self, ticket: i64) -> i32 {
        i32::from(self.queue.cancel(ticket).is_some())
    }

    // Release the single active ticket exactly once. A late or duplicate
    // completion for a stale ticket is ignored.
    pub(crate) fn complete(&mut self, ticket: i64) -> i32 {
        i32::from(self.queue.complete(ticket).is_some())
    }

    // Close rejects new submissions and drops every queued request. An
    // already active call still completes through complete() so its accepted
    // side effect is not lost.
    pub(crate) fn close(&mut self) -> i32 {
        self.queue.close() as i32
    }
}

#[no_mangle]
pub extern "C" fn fk_host_service_new() -> *mut HostService {
    Box::into_raw(Box::new(HostService::default()))
}

#[no_mangle]
pub unsafe extern "C" fn fk_host_service_drop(ptr: *mut HostService) {
    drop(Box::from_raw(ptr));
}

#[no_mangle]
pub extern "C" fn fk_host_service_submit(
    service: &mut HostService,
    fd: i32,
    request: u32,
    arg: u64,
    out_ticket: &mut i64,
) -> i32 {
    service.submit(fd, request, arg, out_ticket)
}

#[no_mangle]
pub extern "C" fn fk_host_service_next(
    service: &mut HostService,
    out_ticket: &mut i64,
    out_fd: &mut i32,
    out_request: &mut u32,
    out_arg: &mut u64,
) -> i32 {
    service.next(out_ticket, out_fd, out_request, out_arg)
}

#[no_mangle]
pub extern "C" fn fk_host_service_cancel(service: &mut HostService, ticket: i64) -> i32 {
    service.cancel(ticket)
}

#[no_mangle]
pub extern "C" fn fk_host_service_complete(service: &mut HostService, ticket: i64) -> i32 {
    service.complete(ticket)
}

#[no_mangle]
pub extern "C" fn fk_host_service_close(service: &mut HostService) -> i32 {
    service.close()
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::mpsc::{self, RecvTimeoutError};
    use std::sync::Mutex;
    use std::time::Duration;

    fn start(service: &mut HostService) -> Option<(i64, i32, u32, u64)> {
        let (mut ticket, mut fd, mut request, mut arg) = (0, 0, 0, 0);
        (service.next(&mut ticket, &mut fd, &mut request, &mut arg) != 0)
            .then_some((ticket, fd, request, arg))
    }

    #[test]
    fn fifo_and_owned_scalar_args_round_trip_exactly() {
        let mut service = HostService::default();
        let mut tickets = [0i64; 3];
        assert_eq!(
            service.submit(7, 0x8004_6201, 0x1234_5678_9abc_def0, &mut tickets[0]),
            0
        );
        assert_eq!(
            service.submit(8, 0x4008_6200, 0xffff_ffff_ffff_ffff, &mut tickets[1]),
            0
        );
        assert_eq!(service.submit(9, 3, 0, &mut tickets[2]), 0);
        assert!(tickets[0] > 0 && tickets[1] > tickets[0] && tickets[2] > tickets[1]);

        // Only one driver is active; the FIFO preserves acceptance order.
        assert_eq!(
            start(&mut service),
            Some((tickets[0], 7, 0x8004_6201, 0x1234_5678_9abc_def0))
        );
        assert_eq!(
            start(&mut service),
            None,
            "second start must wait for completion"
        );
        assert_eq!(
            service.complete(tickets[1]),
            0,
            "wrong ticket cannot complete active"
        );
        assert_eq!(service.complete(tickets[0]), 1);
        assert_eq!(
            service.complete(tickets[0]),
            0,
            "double completion must be ignored"
        );

        assert_eq!(
            start(&mut service),
            Some((tickets[1], 8, 0x4008_6200, 0xffff_ffff_ffff_ffff))
        );
        assert_eq!(service.complete(tickets[1]), 1);
        assert_eq!(start(&mut service), Some((tickets[2], 9, 3, 0)));
        assert_eq!(service.complete(tickets[2]), 1);
        assert_eq!(start(&mut service), None);
    }

    #[test]
    fn saturation_is_deterministic_and_preserves_accepted_requests() {
        let mut service = HostService::default();
        let mut tickets = Vec::new();
        for i in 0..DEPTH {
            let mut ticket = 0;
            assert_eq!(service.submit(i as i32, i as u32, i as u64, &mut ticket), 0);
            tickets.push(ticket);
        }
        for _ in 0..4 {
            let mut rejected = 0;
            assert_eq!(service.submit(99, 99, 99, &mut rejected), AGAIN);
            assert_eq!(rejected, 0, "rejection must not allocate a ticket");
        }
        // Accepted entries remain intact, in order, and capacity returns only
        // after an accepted operation is canceled or completed.
        for (i, &ticket) in tickets.iter().enumerate() {
            let expected = (ticket, i as i32, i as u32, i as u64);
            assert_eq!(start(&mut service), Some(expected));
            assert_eq!(service.complete(ticket), 1);
        }
        let mut next = 0;
        assert_eq!(service.submit(1, 2, 3, &mut next), 0);
        assert!(next > *tickets.last().unwrap());
    }

    #[test]
    fn cancellation_before_start_keeps_order_and_active_cancel_is_rejected() {
        let mut service = HostService::default();
        let (mut a, mut b, mut c) = (0, 0, 0);
        assert_eq!(service.submit(1, 10, 100, &mut a), 0);
        assert_eq!(service.submit(2, 20, 200, &mut b), 0);
        assert_eq!(service.submit(3, 30, 300, &mut c), 0);

        assert_eq!(service.cancel(b), 1);
        assert_eq!(service.cancel(b), 0);
        assert_eq!(start(&mut service), Some((a, 1, 10, 100)));
        assert_eq!(
            service.cancel(a),
            0,
            "active side effect cannot be canceled"
        );
        assert_eq!(service.complete(a), 1);
        assert_eq!(start(&mut service), Some((c, 3, 30, 300)));
        assert_eq!(service.complete(c), 1);
        assert_eq!(start(&mut service), None);
    }

    #[test]
    fn close_cancels_queued_but_preserves_active_completion_and_rejects_new() {
        let mut service = HostService::default();
        let (mut a, mut b) = (0, 0);
        assert_eq!(service.submit(1, 2, 3, &mut a), 0);
        assert_eq!(service.submit(4, 5, 6, &mut b), 0);
        assert_eq!(start(&mut service), Some((a, 1, 2, 3)));
        assert_eq!(service.close(), 1, "one queued request was dropped");

        let mut rejected = 0;
        assert_eq!(service.submit(7, 8, 9, &mut rejected), CLOSED);
        assert_eq!(rejected, 0);
        assert_eq!(service.next(&mut 0, &mut 0, &mut 0, &mut 0), 0);
        assert_eq!(service.complete(a), 1);
        assert_eq!(service.complete(b), 0, "queued canceled ticket is stale");
        assert_eq!(start(&mut service), None);
    }

    #[test]
    fn ticket_allocation_fails_closed_permanently_on_exhaustion() {
        let counter = AtomicI64::new(i64::MAX - 1);
        assert_eq!(allocate_ticket(&counter), Some(i64::MAX - 1));
        assert_eq!(allocate_ticket(&counter), None);
        assert_eq!(allocate_ticket(&counter), None);
        assert_eq!(counter.load(Ordering::Relaxed), i64::MAX);
        let exhausted = AtomicI64::new(0);
        assert_eq!(allocate_ticket(&exhausted), None);
    }

    #[test]
    fn multiple_outstanding_start_and_complete_out_of_order() {
        let mut queue = ServiceQueue::<u32>::default();
        let a = queue.submit(10).unwrap();
        let b = queue.submit(20).unwrap();
        let c = queue.submit(30).unwrap();
        assert_eq!(queue.start(2), Some((a, 10)));
        assert_eq!(queue.start(2), Some((b, 20)));
        assert_eq!(queue.start(2), None, "max_active bounds starts");
        assert_eq!(queue.complete(b), Some(20));
        assert_eq!(queue.complete(b), None, "duplicate completion is ignored");
        assert_eq!(queue.start(2), Some((c, 30)));
        assert_eq!(queue.complete(c), Some(30));
        assert_eq!(queue.complete(a), Some(10), "held oldest completes late");
        assert_eq!(queue.complete(a), None);

        let d = queue.submit(40).unwrap();
        assert_eq!(queue.start(0), None, "zero max_active never starts");
        assert_eq!(queue.start(1), Some((d, 40)));
        assert_eq!(queue.complete(d), Some(40));
    }

    #[test]
    fn mixed_queued_active_saturation_and_cancellation() {
        let mut queue = ServiceQueue::<u32>::default();
        let mut tickets = Vec::new();
        for payload in 0..DEPTH as u32 {
            tickets.push((queue.submit(payload).unwrap(), payload));
        }
        assert_eq!(queue.start(2), Some(tickets[0]));
        assert_eq!(queue.start(2), Some(tickets[1]));
        assert_eq!(
            queue.submit(99),
            Err(AGAIN),
            "active and queued share DEPTH"
        );

        assert_eq!(
            queue.cancel(tickets[0].0),
            None,
            "active call cannot be canceled"
        );
        let canceled = tickets[5];
        assert_eq!(queue.cancel(canceled.0), Some(canceled.1));
        assert_eq!(queue.cancel(canceled.0), None);

        let replacement = queue.submit(100).unwrap();
        assert!(replacement > tickets.last().unwrap().0);
        assert_eq!(queue.submit(101), Err(AGAIN));
        assert_eq!(queue.complete(tickets[1].0), Some(tickets[1].1));
        assert_eq!(queue.complete(tickets[1].0), None);
        for ticket in &tickets[2..=4] {
            assert_eq!(queue.start(2), Some(*ticket));
            assert_eq!(queue.complete(ticket.0), Some(ticket.1));
        }
        assert_eq!(
            queue.start(2),
            Some(tickets[6]),
            "FIFO skips canceled entry"
        );
        assert_eq!(queue.complete(tickets[6].0), Some(tickets[6].1));
        assert_eq!(queue.complete(tickets[0].0), Some(tickets[0].1));
        assert_eq!(queue.complete(canceled.0), None, "canceled ticket is stale");
        for (ticket, payload) in tickets[7..]
            .iter()
            .copied()
            .chain(std::iter::once((replacement, 100)))
        {
            assert_eq!(queue.start(1), Some((ticket, payload)));
            assert_eq!(queue.complete(ticket), Some(payload));
        }
        assert_eq!(queue.start(1), None);
    }

    #[test]
    fn close_drops_queued_preserves_active_and_rejects_new_work() {
        let mut queue = ServiceQueue::<u32>::default();
        let a = queue.submit(1).unwrap();
        let b = queue.submit(2).unwrap();
        let c = queue.submit(3).unwrap();
        assert_eq!(queue.start(2), Some((a, 1)));
        assert_eq!(queue.start(2), Some((b, 2)));
        assert_eq!(queue.close(), 1, "drops only queued work");
        assert_eq!(queue.close(), 0);
        assert_eq!(queue.submit(4), Err(CLOSED));
        assert_eq!(queue.start(1), None);
        assert_eq!(queue.cancel(c), None, "queued ticket is gone after close");
        assert_eq!(queue.complete(a), Some(1));
        assert_eq!(queue.complete(b), Some(2));
        assert_eq!(queue.complete(a), None);
        assert_eq!(queue.complete(b), None);
        assert_eq!(queue.complete(c), None, "late queued ticket is stale");
    }

    #[test]
    fn foreign_tickets_are_rejected_between_live_queues() {
        let mut first = ServiceQueue::<u32>::default();
        let mut second = ServiceQueue::<u32>::default();
        let first_active = first.submit(10).unwrap();
        let first_queued = first.submit(11).unwrap();
        let second_active = second.submit(20).unwrap();
        let second_queued = second.submit(21).unwrap();
        assert_eq!(first.start(1), Some((first_active, 10)));
        assert_eq!(second.start(1), Some((second_active, 20)));

        for (queue, active, queued) in [
            (&mut first, second_active, second_queued),
            (&mut second, first_active, first_queued),
        ] {
            assert_eq!(queue.cancel(active), None);
            assert_eq!(queue.cancel(queued), None);
            assert_eq!(queue.complete(active), None);
            assert_eq!(queue.complete(queued), None);
        }
        assert_eq!(first.complete(first_queued), None, "queued cannot complete");
        assert_eq!(second.cancel(second_active), None, "active cannot cancel");

        assert_eq!(first.complete(first_active), Some(10));
        assert_eq!(first.cancel(first_queued), Some(11));
        assert_eq!(second.complete(second_active), Some(20));
        assert_eq!(second.cancel(second_queued), Some(21));
        assert_eq!(first.start(1), None);
        assert_eq!(second.start(1), None);
    }

    #[test]
    fn full_depth_starts_with_unbounded_limit_and_drains_reverse_through_close() {
        let mut queue = ServiceQueue::<u32>::default();
        let queued_capacity = queue.queued.capacity();
        let active_capacity = queue.active.capacity();
        let mut tickets = Vec::new();
        for payload in 0..DEPTH as u32 {
            tickets.push((queue.submit(payload).unwrap(), payload));
        }
        assert_eq!(queue.submit(999), Err(AGAIN));
        let mut active = Vec::new();
        while let Some(entry) = queue.start(usize::MAX) {
            active.push(entry);
        }
        assert_eq!(active, tickets);
        assert_eq!(queue.start(usize::MAX), None);
        assert_eq!(
            queue.submit(999),
            Err(AGAIN),
            "active calls still occupy DEPTH"
        );

        let (last_ticket, last_payload) = active.pop().unwrap();
        assert_eq!(queue.complete(last_ticket), Some(last_payload));
        let replacement = queue.submit(999).unwrap();
        assert!(replacement > tickets.last().unwrap().0);
        assert_eq!(queue.close(), 1, "drops the released queued replacement");
        assert_eq!(queue.submit(1000), Err(CLOSED));
        assert_eq!(queue.start(1), None);
        for (ticket, payload) in active.into_iter().rev() {
            assert_eq!(queue.complete(ticket), Some(payload));
            assert_eq!(queue.complete(ticket), None, "completed ticket stays stale");
        }
        assert_eq!(queue.complete(replacement), None, "dropped ticket is stale");
        assert_eq!(queue.close(), 0);
        assert_eq!(queue.queued.len(), 0);
        assert_eq!(queue.active.len(), 0);
        assert_eq!(
            queue.queued.capacity(),
            queued_capacity,
            "queued storage stays preallocated"
        );
        assert_eq!(
            queue.active.capacity(),
            active_capacity,
            "active storage stays preallocated"
        );
    }

    #[test]
    fn cross_thread_start_and_cancel_resolve_each_ticket_once() {
        const WATCHDOG: Duration = Duration::from_secs(10);
        let service = Mutex::new(ServiceQueue::<u32>::default());
        std::thread::scope(|scope| {
            let service = &service;
            let (cancel_tx, cancel_rx) = mpsc::sync_channel::<i64>(1);
            let (start_tx, start_rx) = mpsc::sync_channel::<()>(1);
            let (cancel_done_tx, cancel_done_rx) = mpsc::sync_channel::<Option<u32>>(1);
            let (start_done_tx, start_done_rx) = mpsc::sync_channel::<Option<(i64, u32)>>(1);
            let (cancel_ready_tx, cancel_ready_rx) = mpsc::sync_channel::<()>(1);
            let (start_ready_tx, start_ready_rx) = mpsc::sync_channel::<()>(1);

            scope.spawn(move || {
                if cancel_ready_tx.try_send(()).is_err() {
                    return;
                }
                loop {
                    match cancel_rx.recv_timeout(WATCHDOG) {
                        Ok(ticket) => {
                            let canceled = service.lock().unwrap().cancel(ticket);
                            if cancel_done_tx.try_send(canceled).is_err() {
                                return;
                            }
                        }
                        Err(RecvTimeoutError::Disconnected) => return,
                        Err(RecvTimeoutError::Timeout) => panic!("cancel worker timed out"),
                    }
                }
            });
            scope.spawn(move || {
                if start_ready_tx.try_send(()).is_err() {
                    return;
                }
                loop {
                    match start_rx.recv_timeout(WATCHDOG) {
                        Ok(()) => {
                            let started = service.lock().unwrap().start(1);
                            if start_done_tx.try_send(started).is_err() {
                                return;
                            }
                        }
                        Err(RecvTimeoutError::Disconnected) => return,
                        Err(RecvTimeoutError::Timeout) => panic!("start worker timed out"),
                    }
                }
            });

            cancel_ready_rx
                .recv_timeout(WATCHDOG)
                .expect("cancel worker must become ready");
            start_ready_rx
                .recv_timeout(WATCHDOG)
                .expect("start worker must become ready");
            for iteration in 0..16u32 {
                let ticket = service.lock().unwrap().submit(iteration).unwrap();
                // Hold the mutex across both nonblocking command sends so the
                // workers race for a common start after both commands are queued.
                let guard = service.lock().unwrap();
                cancel_tx
                    .try_send(ticket)
                    .expect("cancel worker must accept the ticket");
                start_tx
                    .try_send(())
                    .expect("start worker must accept the start");
                drop(guard);

                let canceled = cancel_done_rx
                    .recv_timeout(WATCHDOG)
                    .expect("cancel worker result");
                let started = start_done_rx
                    .recv_timeout(WATCHDOG)
                    .expect("start worker result");
                match (canceled, started) {
                    (Some(payload), None) => {
                        assert_eq!(payload, iteration);
                        assert_eq!(
                            service.lock().unwrap().complete(ticket),
                            None,
                            "canceled ticket cannot complete"
                        );
                    }
                    (None, Some((id, payload))) => {
                        assert_eq!(id, ticket);
                        assert_eq!(payload, iteration);
                        assert_eq!(service.lock().unwrap().complete(id), Some(iteration));
                        assert_eq!(service.lock().unwrap().complete(id), None);
                    }
                    other => panic!("exactly one owner must resolve the ticket: {other:?}"),
                }
                assert_eq!(service.lock().unwrap().start(1), None);
            }
        });
    }

    #[test]
    fn detached_reservation_uses_shared_allocator_and_enqueues_on_free_credit() {
        let mut queue = ServiceQueue::<u32>::default();
        let mut tickets = Vec::new();
        for payload in 0..DEPTH as u32 {
            tickets.push((queue.submit(payload).unwrap(), payload));
        }
        assert_eq!(queue.submit(99), Err(AGAIN));
        let reserved = match queue.submit_or_reserve(100).unwrap() {
            Admission::Reserved(ticket) => ticket,
            Admission::Queued(_) => panic!("full queue admitted a queued ticket"),
        };
        let id = reserved.id();
        assert!(id > tickets.last().unwrap().0);
        let (reserved, payload) = match queue.enqueue_reserved(reserved, 100) {
            Ok(()) => panic!("full queue accepted a reserved ticket"),
            Err(pair) => pair,
        };
        assert_eq!(payload, 100);
        assert_eq!(reserved.id(), id);

        let canceled = tickets[3];
        assert_eq!(queue.cancel(canceled.0), Some(canceled.1));
        assert!(queue.enqueue_reserved(reserved, 100).is_ok());
        let mut started = Vec::new();
        while let Some(entry) = queue.start(usize::MAX) {
            started.push(entry);
        }
        let expected = tickets
            .iter()
            .enumerate()
            .filter(|(index, _)| *index != 3)
            .map(|(_, entry)| *entry)
            .chain(std::iter::once((id, 100)))
            .collect::<Vec<_>>();
        assert_eq!(started, expected);
        for (ticket, _) in started {
            assert!(queue.complete(ticket).is_some());
        }
        assert!(queue.start(usize::MAX).is_none());

        let immediate = match queue.submit_or_reserve(7).unwrap() {
            Admission::Queued(ticket) => ticket,
            Admission::Reserved(_) => panic!("free queue reserved a ticket"),
        };
        assert!(immediate > id);
        assert_eq!(queue.start(1), Some((immediate, 7)));
        assert_eq!(queue.complete(immediate), Some(7));
    }
}
