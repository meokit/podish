//! One queue per host backend, serialized by its scheduler owner. No host
//! buffer, guest pointer or callback crosses the submission boundary.
use std::collections::VecDeque;

const DEPTH: usize = 16;
const CAPACITY: usize = 2 * DEPTH;
const AGAIN: i32 = -11;
const INVALID: i32 = -22;
const STALE: i32 = -2;

#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct Submission {
    id: i32,
    length: i32,
    ino: i64,
    offset: i64,
}

#[derive(PartialEq)]
enum Phase {
    Queued,
    Active,
    Complete(i32),
}

#[derive(Default)]
pub struct IoQueue {
    last: i32,
    requests: VecDeque<(Submission, Phase)>,
    active: usize,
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

#[no_mangle]
pub extern "C" fn fk_io_read(queue: &mut IoQueue, ino: i64, offset: i64, length: i32) -> i32 {
    if ino < 0
        || offset < 0
        || !(1..=4096).contains(&length)
        || offset.checked_add(length as i64).is_none()
    {
        return INVALID;
    }
    if queue.requests.len() == CAPACITY {
        return AGAIN;
    }
    // Never recycle a ticket within a volume, even after cancellation.
    let Some(id) = queue.last.checked_add(1) else {
        return -75;
    };
    queue.last = id;
    queue.requests.push_back((
        Submission {
            id,
            length,
            ino,
            offset,
        },
        Phase::Queued,
    ));
    id
}

#[no_mangle]
pub extern "C" fn fk_io_next(queue: &mut IoQueue, out: &mut Submission) -> i32 {
    if queue.active == DEPTH {
        return 0;
    }
    let Some((request, phase)) = queue
        .requests
        .iter_mut()
        .find(|(_, phase)| *phase == Phase::Queued)
    else {
        return 0;
    };
    *phase = Phase::Active;
    queue.active += 1;
    *out = *request;
    1
}

#[no_mangle]
pub extern "C" fn fk_io_complete(queue: &mut IoQueue, id: i32, result: i32) -> i32 {
    let Some((request, phase)) = queue
        .requests
        .iter_mut()
        .find(|(request, _)| request.id == id)
    else {
        return STALE;
    };
    if *phase != Phase::Active || result > request.length {
        return INVALID;
    }
    *phase = Phase::Complete(result);
    queue.active -= 1;
    0
}

// Keyed delivery avoids blocking a later reader on a slow earlier one.
// Consume terminal results exactly once. Retire is shared by the normal
// return, interrupted wait and task teardown paths.
#[no_mangle]
pub extern "C" fn fk_io_status(queue: &IoQueue, id: i32, out: &mut i32) -> i32 {
    match queue.requests.iter().find(|(request, _)| request.id == id) {
        None => STALE,
        Some((_, Phase::Queued)) => 0,
        Some((_, Phase::Active)) => 1,
        Some((_, Phase::Complete(result))) => {
            *out = *result;
            2
        }
    }
}

// Bit 0 cancels a live transport, bit 1 wakes waiters for newly available
// queue or dispatch capacity. A repeated retirement has no side effects.
#[no_mangle]
pub extern "C" fn fk_io_retire(queue: &mut IoQueue, id: i32) -> i32 {
    let Some(index) = queue
        .requests
        .iter()
        .position(|(request, _)| request.id == id)
    else {
        return 0;
    };
    let full = queue.requests.len() == CAPACITY;
    let active = matches!(queue.requests.remove(index), Some((_, Phase::Active)));
    queue.active -= active as usize;
    let wake =
        full || (queue.active < DEPTH && queue.requests.iter().any(|(_, p)| *p == Phase::Queued));
    i32::from(active) | (i32::from(wake) << 1)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn bounded_fifo_and_cancellation() {
        let mut q = IoQueue::default();
        let mut req = Submission::default();
        for id in 1..=CAPACITY as i32 {
            assert_eq!(fk_io_read(&mut q, 7, id as i64, 4096), id);
        }
        assert_eq!(fk_io_read(&mut q, 7, 0, 1), AGAIN);
        for id in 1..=DEPTH as i32 {
            assert_eq!(fk_io_next(&mut q, &mut req), 1);
            assert_eq!(
                (req.id, req.ino, req.offset, req.length),
                (id, 7, id as i64, 4096)
            );
        }
        assert_eq!(fk_io_next(&mut q, &mut req), 0);
        let queued = DEPTH as i32 + 1;
        assert_eq!(fk_io_complete(&mut q, queued, 0), INVALID);
        assert_eq!(fk_io_retire(&mut q, queued), 2);
        assert_eq!(fk_io_retire(&mut q, 1), 3);
        assert_eq!(fk_io_retire(&mut q, 1), 0);
        assert_eq!(fk_io_next(&mut q, &mut req), 1);
        assert_eq!(req.id, queued + 1);
        assert_eq!(fk_io_complete(&mut q, 1, 4), STALE);
        assert_eq!(fk_io_read(&mut q, 8, 0, 1), CAPACITY as i32 + 1);
    }

    #[test]
    fn keyed_short_read_and_error() {
        let mut q = IoQueue::default();
        let mut out = 0;
        let a = fk_io_read(&mut q, 5, 0, 8);
        let b = fk_io_read(&mut q, 5, 8, 8);
        assert_eq!(fk_io_status(&q, b, &mut out), 0);
        for _ in 0..2 {
            assert_eq!(fk_io_next(&mut q, &mut Submission::default()), 1);
        }
        assert_eq!(fk_io_complete(&mut q, b, 9), INVALID);
        assert_eq!(fk_io_complete(&mut q, b, 5), 0);
        assert_eq!(fk_io_complete(&mut q, b, 1), INVALID);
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
    fn invalid_ranges_and_exhausted_identity() {
        let mut q = IoQueue::default();
        for (offset, len) in [(-1, 1), (0, 0), (0, 4097), (i64::MAX, 1)] {
            assert_eq!(fk_io_read(&mut q, 1, offset, len), INVALID);
        }
        q.last = i32::MAX;
        assert_eq!(fk_io_read(&mut q, 1, 0, 1), -75);
    }
}
