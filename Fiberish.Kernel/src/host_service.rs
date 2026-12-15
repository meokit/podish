//! Bounded per-session FIFO for managed host device drivers.
//!
//! Rust owns queue ordering, capacity, nonreusable tickets and the scalar
//! ioctl arguments copied in from the caller. No guest or host pointer is
//! retained: a guest address is only a `u64` scalar that the real managed
//! driver validates at execution time. C# owns the managed file/task roots,
//! driver invocation and ValueTask completion.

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
    ticket: i64,
    fd: i32,
    request: u32,
    arg: u64,
}

#[derive(Default)]
pub struct HostService {
    queued: VecDeque<Request>,
    active: Option<Request>,
    closed: bool,
}

impl HostService {
    fn occupied(&self) -> usize {
        self.queued.len() + usize::from(self.active.is_some())
    }

    // Accept one owned scalar ioctl request or reject it before any managed
    // driver side effect can be scheduled.
    pub(crate) fn submit(&mut self, fd: i32, request: u32, arg: u64, out_ticket: &mut i64) -> i32 {
        *out_ticket = 0;
        if self.closed {
            return CLOSED;
        }
        if self.occupied() >= DEPTH {
            return AGAIN;
        }
        let Some(ticket) = next_ticket() else {
            return OVERFLOW;
        };
        self.queued.push_back(Request {
            ticket,
            fd,
            request,
            arg,
        });
        *out_ticket = ticket;
        0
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
        if self.closed || self.active.is_some() {
            return 0;
        }
        let Some(request) = self.queued.pop_front() else {
            return 0;
        };
        self.active = Some(request);
        *out_ticket = request.ticket;
        *out_fd = request.fd;
        *out_request = request.request;
        *out_arg = request.arg;
        1
    }

    // Cancel a request that has not started yet. An active call has already
    // dispatched its side effect and must complete through complete().
    pub(crate) fn cancel(&mut self, ticket: i64) -> i32 {
        if ticket <= 0 {
            return 0;
        }
        let Some(index) = self.queued.iter().position(|r| r.ticket == ticket) else {
            return 0;
        };
        self.queued.remove(index);
        1
    }

    // Release the single active ticket exactly once. A late or duplicate
    // completion for a stale ticket is ignored.
    pub(crate) fn complete(&mut self, ticket: i64) -> i32 {
        if ticket <= 0 || self.active.as_ref().map(|r| r.ticket) != Some(ticket) {
            return 0;
        }
        self.active = None;
        1
    }

    // Close rejects new submissions and drops every queued request. An
    // already active call still completes through complete() so its accepted
    // side effect is not lost.
    pub(crate) fn close(&mut self) -> i32 {
        let dropped = self.queued.len() as i32;
        self.closed = true;
        self.queued.clear();
        dropped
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
    use std::sync::{Arc, Barrier, Mutex};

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
    fn simultaneous_cancel_and_start_never_lose_an_accepted_request() {
        let service = Arc::new(Mutex::new(HostService::default()));
        for iteration in 0..500 {
            let ticket = {
                let mut guard = service.lock().unwrap();
                let mut ticket = 0;
                assert_eq!(guard.submit(iteration, 1, 2, &mut ticket), 0);
                ticket
            };
            // A second queued entry makes cancellation of a non-head entry
            // observable without changing the active/queue invariant.
            let barrier = Barrier::new(2);
            let (canceled, started) = std::thread::scope(|scope| {
                let canceler = {
                    let service = service.clone();
                    let barrier = &barrier;
                    scope.spawn(move || {
                        barrier.wait();
                        service.lock().unwrap().cancel(ticket)
                    })
                };
                let starter = {
                    let service = service.clone();
                    let barrier = &barrier;
                    scope.spawn(move || {
                        barrier.wait();
                        let (mut id, mut fd, mut request, mut arg) = (0, 0, 0, 0);
                        let rc =
                            service
                                .lock()
                                .unwrap()
                                .next(&mut id, &mut fd, &mut request, &mut arg);
                        (rc, id)
                    })
                };
                (canceler.join().unwrap(), starter.join().unwrap())
            });
            let (rc, started_ticket) = started;
            assert_eq!(canceled + rc, 1, "exactly one owner resolves the ticket");
            let mut guard = service.lock().unwrap();
            if rc == 1 {
                assert_eq!(started_ticket, ticket);
                assert_eq!(guard.complete(started_ticket), 1);
            }
            let (mut next_id, mut fd, mut request, mut arg) = (0, 0, 0, 0);
            assert_eq!(guard.next(&mut next_id, &mut fd, &mut request, &mut arg), 0);
        }
    }
}
