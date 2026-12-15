//! One scheduler-owned queue per backend and volume. The two rings share
//! one request and byte budget, including unread completions. No submission
//! keeps a guest address, a host callback or a borrowed input buffer.
use std::collections::VecDeque;

const DEPTH: usize = 16;
const CAPACITY: usize = 2 * DEPTH;
const BYTES: usize = DEPTH * 4096;
const AGAIN: i32 = -11;
const INVALID: i32 = -22;
const STALE: i32 = -2;

const READ: i32 = 0;
const WRITE: i32 = 1;
const FLUSH: i32 = 2;
const CLOSE: i32 = 3;
const TRUNCATE: i32 = 4;
const REMOVE: i32 = 5;
const OPEN: i32 = 6;

#[repr(C)]
#[derive(Clone, Copy, Default, Debug, PartialEq, Eq)]
pub struct Submission {
    id: i32,
    length: i32,
    ino: i64,
    offset: i64,
    op: i32,
}

impl Submission {
    fn valid(&self) -> bool {
        if self.ino < 0 || self.offset < 0 || self.offset.checked_add(self.length as i64).is_none()
        {
            return false;
        }
        match self.op {
            READ => (1..=4096).contains(&self.length),
            WRITE => (1..=BYTES as i32).contains(&self.length),
            TRUNCATE | OPEN => self.length == 0,
            FLUSH | CLOSE | REMOVE => self.offset == 0 && self.length == 0,
            _ => false,
        }
    }
}

#[derive(PartialEq)]
enum Phase {
    Queued,
    Active,
    // The waiter went away after a side effect was dispatched. Its file
    // barrier survives until the transport acknowledges completion.
    Detached,
}

struct Request {
    sub: Submission,
    phase: Phase,
    bytes: Box<[u8]>,
}

#[derive(Default)]
pub struct IoQueue {
    last: i32,
    pending: VecDeque<Request>,
    completed: VecDeque<(Request, i32)>,
    active: usize,
    bytes: usize,
    blocked: bool,
}

#[no_mangle]
pub extern "C" fn fk_io_new() -> *mut IoQueue {
    Box::into_raw(Box::default())
}

/// # Safety
/// The pointer must be returned by fk_io_new and have no remaining users.
#[no_mangle]
pub unsafe extern "C" fn fk_io_free(queue: *mut IoQueue) {
    // SAFETY: the owning SafeHandle has finished its final call.
    unsafe { drop(Box::from_raw(queue)) }
}

/// # Safety
/// For writes, source must point to length readable bytes for this call.
#[no_mangle]
pub unsafe extern "C" fn fk_io_submit(
    queue: &mut IoQueue,
    op: i32,
    ino: i64,
    offset: i64,
    length: i32,
    source: *const u8,
) -> i32 {
    let Some(id) = queue.last.checked_add(1) else {
        return -75;
    };
    let sub = Submission {
        id,
        length,
        ino,
        offset,
        op,
    };
    if !sub.valid() || (op == WRITE) == source.is_null() {
        return INVALID;
    }
    let len = length as usize;
    if queue.pending.len() + queue.completed.len() == CAPACITY || queue.bytes + len > BYTES {
        queue.blocked = true;
        return AGAIN;
    }
    let bytes = if op == WRITE {
        // SAFETY: validated non-null input, copied before returning.
        unsafe { std::slice::from_raw_parts(source, len) }.into()
    } else {
        vec![0; len].into_boxed_slice()
    };
    queue.pending.push_back(Request {
        sub,
        phase: Phase::Queued,
        bytes,
    });
    queue.last = id;
    queue.bytes += len;
    id
}

// Concurrent reads may pass each other. Every other operation is a file
// barrier, even when still queued behind an older request on that file.
#[no_mangle]
pub extern "C" fn fk_io_next(queue: &mut IoQueue, out: &mut Submission) -> i32 {
    if queue.active == DEPTH {
        return 0;
    }
    let Some(index) = queue.pending.iter().enumerate().position(|(i, r)| {
        r.phase == Phase::Queued
            && !queue
                .pending
                .iter()
                .take(i)
                .any(|p| p.sub.ino == r.sub.ino && (p.sub.op != READ || r.sub.op != READ))
    }) else {
        return 0;
    };
    let r = &mut queue.pending[index];
    r.phase = Phase::Active;
    queue.active += 1;
    *out = r.sub;
    1
}

// A busy transport did not accept this operation. Preserve its position.
#[no_mangle]
pub extern "C" fn fk_io_defer(queue: &mut IoQueue, id: i32) -> i32 {
    let Some(r) = queue.pending.iter_mut().find(|r| r.sub.id == id) else {
        return STALE;
    };
    if r.phase != Phase::Active {
        return INVALID;
    }
    r.phase = Phase::Queued;
    queue.active -= 1;
    0
}

// The owner may borrow this storage only until its next queue call. No
// backend may retain the pointer across asynchronous execution.
#[no_mangle]
pub extern "C" fn fk_io_buffer(queue: &mut IoQueue, id: i32) -> *mut u8 {
    queue
        .pending
        .iter_mut()
        .chain(queue.completed.iter_mut().map(|(r, _)| r))
        .find(|r| r.sub.id == id && r.phase == Phase::Active && !r.bytes.is_empty())
        .map_or(std::ptr::null_mut(), |r| r.bytes.as_mut_ptr())
}

#[no_mangle]
pub extern "C" fn fk_io_complete(queue: &mut IoQueue, id: i32, result: i32) -> i32 {
    let Some(index) = queue.pending.iter().position(|r| r.sub.id == id) else {
        return STALE;
    };
    let r = &queue.pending[index];
    if r.phase == Phase::Queued || result > r.sub.length {
        return INVALID;
    }
    let r = queue.pending.remove(index).unwrap();
    queue.active -= 1;
    if r.phase == Phase::Detached {
        queue.bytes -= r.bytes.len();
    } else {
        queue.completed.push_back((r, result));
    }
    0
}

#[no_mangle]
pub extern "C" fn fk_io_status(queue: &IoQueue, id: i32, out: &mut i32) -> i32 {
    if let Some((_, result)) = queue.completed.iter().find(|(r, _)| r.sub.id == id) {
        *out = *result;
        return 2;
    }
    match queue
        .pending
        .iter()
        .find(|r| r.sub.id == id)
        .map(|r| &r.phase)
    {
        Some(Phase::Queued) => 0,
        Some(Phase::Active) => 1,
        _ => STALE,
    }
}

#[no_mangle]
pub extern "C" fn fk_io_detached(queue: &IoQueue, after: i32) -> i32 {
    queue
        .pending
        .iter()
        .find(|r| r.phase == Phase::Detached && r.sub.id > after)
        .map_or(0, |r| r.sub.id)
}

// Bit 0 cancels a live read, bit 1 wakes capacity/dispatch waiters.
// Retiring a mutation in flight only drops its waiter, never its barrier.
#[no_mangle]
pub extern "C" fn fk_io_retire(queue: &mut IoQueue, id: i32) -> i32 {
    let mut cancel = false;
    if let Some(index) = queue.completed.iter().position(|(r, _)| r.sub.id == id) {
        queue.bytes -= queue.completed.remove(index).unwrap().0.bytes.len();
    } else if let Some(index) = queue.pending.iter().position(|r| r.sub.id == id) {
        let r = &mut queue.pending[index];
        if r.phase != Phase::Queued {
            if r.sub.op != READ {
                r.phase = Phase::Detached;
                return 0;
            }
            cancel = true;
            queue.active -= 1;
        }
        queue.bytes -= queue.pending.remove(index).unwrap().bytes.len();
    } else {
        return 0;
    }
    let wake = std::mem::take(&mut queue.blocked)
        || (queue.active < DEPTH && queue.pending.iter().any(|r| r.phase == Phase::Queued));
    i32::from(cancel) | (i32::from(wake) << 1)
}

// Final shutdown: abandon each transport mailbox exactly once. Workers own
// their copies and the backend is responsible for draining accepted writes.
#[no_mangle]
pub extern "C" fn fk_io_shutdown(queue: &mut IoQueue) -> i32 {
    while let Some(r) = queue.pending.pop_front() {
        queue.bytes -= r.bytes.len();
        if r.phase != Phase::Queued {
            queue.active -= 1;
            return r.sub.id;
        }
    }
    queue.completed.clear();
    queue.bytes = 0;
    0
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::ptr::null;

    fn submit(q: &mut IoQueue, op: i32, ino: i64, len: i32) -> i32 {
        let data = vec![42; len as usize];
        unsafe {
            fk_io_submit(
                q,
                op,
                ino,
                0,
                len,
                if op == WRITE { data.as_ptr() } else { null() },
            )
        }
    }
    fn next(q: &mut IoQueue) -> i32 {
        let mut sub = Submission::default();
        fk_io_next(q, &mut sub);
        sub.id
    }

    #[test]
    fn full_queue_and_active_cancellation() {
        let mut q = IoQueue::default();
        for id in 1..=CAPACITY as i32 {
            assert_eq!(submit(&mut q, READ, 1, 1), id);
        }
        assert_eq!(submit(&mut q, READ, 1, 1), AGAIN);
        for id in 1..=DEPTH as i32 {
            assert_eq!(next(&mut q), id);
        }
        assert_eq!(next(&mut q), 0);
        let queued = DEPTH as i32 + 1;
        assert_eq!(fk_io_complete(&mut q, queued, 0), INVALID);
        assert_eq!(fk_io_retire(&mut q, queued), 2);
        assert_eq!(fk_io_retire(&mut q, 1), 3);
        assert_eq!(fk_io_retire(&mut q, 1), 0);
        assert_eq!(next(&mut q), queued + 1);
        assert_eq!(fk_io_complete(&mut q, 1, 1), STALE);
        assert_eq!(submit(&mut q, READ, 1, 1), CAPACITY as i32 + 1);
    }

    #[test]
    fn completions_charge_bytes_until_consumed() {
        let mut q = IoQueue::default();
        let id = submit(&mut q, WRITE, 9, BYTES as i32);
        assert_eq!(next(&mut q), id);
        assert_eq!(unsafe { *fk_io_buffer(&mut q, id) }, 42);
        assert_eq!(submit(&mut q, READ, 8, 1), AGAIN);
        assert_eq!(fk_io_complete(&mut q, id, 7), 0);
        assert_eq!(submit(&mut q, READ, 8, 1), AGAIN);
        assert_eq!(fk_io_retire(&mut q, id), 2);
        assert_eq!(q.bytes, 0);
        assert!(submit(&mut q, READ, 8, 1) > id);
    }

    #[test]
    fn independent_short_read_and_error() {
        let mut q = IoQueue::default();
        let mut out = 0;
        let a = submit(&mut q, READ, 5, 8);
        let b = submit(&mut q, READ, 5, 8);
        assert_eq!(fk_io_status(&q, b, &mut out), 0);
        assert_eq!(next(&mut q), a);
        assert_eq!(next(&mut q), b);
        assert_eq!(fk_io_complete(&mut q, b, 9), INVALID);
        assert_eq!(fk_io_complete(&mut q, b, 5), 0);
        assert_eq!(fk_io_complete(&mut q, b, 1), STALE);
        assert_eq!(fk_io_status(&q, a, &mut out), 1);
        assert_eq!(fk_io_status(&q, b, &mut out), 2);
        assert_eq!(out, 5);
        assert_eq!(fk_io_retire(&mut q, b), 0);
        assert_eq!(fk_io_status(&q, b, &mut out), STALE);
        assert_eq!(fk_io_complete(&mut q, a, -5), 0);
        assert_eq!(fk_io_status(&q, a, &mut out), 2);
        assert_eq!(out, -5);
    }

    #[test]
    fn busy_retry_and_abandoned_mutation_hold_file_barrier() {
        for op in [WRITE, FLUSH, CLOSE, OPEN, REMOVE, TRUNCATE] {
            let mut q = IoQueue::default();
            let id = submit(&mut q, op, 4, i32::from(op == WRITE));
            let later = submit(&mut q, READ, 4, 1);
            let other = submit(&mut q, READ, 5, 2);
            assert_eq!(next(&mut q), id);
            assert_eq!(fk_io_defer(&mut q, id), 0);
            assert_eq!(fk_io_complete(&mut q, id, 0), INVALID);
            assert_eq!(next(&mut q), id);
            assert_eq!(fk_io_retire(&mut q, id), 0);
            assert_eq!(fk_io_retire(&mut q, id), 0);
            assert_eq!(fk_io_detached(&q, 0), id);
            assert_eq!(fk_io_status(&q, id, &mut 0), STALE);
            assert_eq!(next(&mut q), other);
            assert_eq!(next(&mut q), 0);
            assert_eq!(fk_io_complete(&mut q, id, 0), 0);
            assert_eq!(fk_io_complete(&mut q, id, 0), STALE);
            assert_eq!(next(&mut q), later);
            assert_eq!(fk_io_shutdown(&mut q), later);
            assert_eq!(fk_io_shutdown(&mut q), other);
            assert_eq!(fk_io_shutdown(&mut q), 0);
            assert_eq!((q.active, q.bytes), (0, 0));
        }
    }

    #[test]
    fn invalid_ranges_and_exhausted_identity() {
        let mut q = IoQueue::default();
        for (op, offset, len) in [
            (READ, -1, 1),
            (READ, 0, 0),
            (READ, 0, 4097),
            (READ, i64::MAX, 1),
            (WRITE, 0, 1),
            (FLUSH, 1, 0),
            (CLOSE, 0, 1),
            (99, 0, 0),
        ] {
            assert_eq!(
                unsafe { fk_io_submit(&mut q, op, 1, offset, len, null()) },
                INVALID
            );
        }
        q.last = i32::MAX;
        assert_eq!(submit(&mut q, READ, 1, 1), -75);
    }
}
