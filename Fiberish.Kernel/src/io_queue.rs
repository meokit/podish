//! One scheduler-owned queue per backend and volume. Worker submissions and
//! both rings share a request and byte budget, including unread completions. No submission
//! keeps a guest address, a host callback or a borrowed input buffer.
use std::collections::{BTreeMap, VecDeque};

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

#[derive(Debug, PartialEq)]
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

// Lanes cannot borrow the owner queue, allocate Wasm memory or touch guest
// pages. Reserve an ID and both credits here. The owner validates the file
// before making this read visible to dispatch, in owner FIFO order.
const LANE_SLOTS: usize = if cfg!(any(test, target_arch = "wasm32")) {
    4
} else {
    0
};
#[derive(Default)]
struct Admission {
    last: i32,
    used: usize,
    bytes: usize,
    closed: bool,
    reads: [Option<Submission>; LANE_SLOTS],
}

impl Admission {
    fn next_id(&self) -> Result<i32, i32> {
        if self.closed {
            return Err(STALE);
        }
        self.last.checked_add(1).ok_or(-75)
    }

    fn room(&self, len: usize) -> bool {
        !self.closed && self.used < CAPACITY && self.bytes + len <= BYTES
    }

    fn charge(&mut self, len: usize) -> bool {
        if !self.room(len) {
            return false;
        }
        self.used += 1;
        self.bytes += len;
        true
    }

    fn reserve(&mut self, len: usize) -> Result<i32, i32> {
        let id = self.next_id()?;
        if !self.charge(len) {
            return Err(AGAIN);
        }
        self.last = id;
        Ok(id)
    }

    fn allocate(&mut self) -> Result<i32, i32> {
        let id = self.next_id()?;
        self.last = id;
        Ok(id)
    }

    fn release(&mut self, len: usize) {
        self.used -= 1;
        self.bytes -= len;
    }

    fn slot(&mut self, id: i32) -> Option<&mut Option<Submission>> {
        self.reads
            .iter_mut()
            .find(|r| r.is_some_and(|s| s.id == id))
    }

    fn discard(&mut self, id: i32) -> bool {
        if let Some(sub) = self.slot(id).and_then(Option::take) {
            self.release(sub.length as usize);
            return true;
        }
        false
    }

    fn close(&mut self) {
        self.closed = true;
        for sub in std::mem::take(&mut self.reads).into_iter().flatten() {
            self.release(sub.length as usize);
        }
    }
}

#[cfg(any(test, target_arch = "wasm32"))]
#[derive(Clone, Default)]
pub(crate) struct LanePort(std::sync::Arc<std::sync::Mutex<Admission>>);

#[cfg(any(test, target_arch = "wasm32"))]
impl LanePort {
    pub(crate) fn submit(&self, ino: i64, offset: i64) -> Option<i32> {
        let mut sub = Submission {
            ino,
            offset,
            length: 4096,
            op: READ,
            id: 0,
        };
        if offset % 4096 != 0 || !sub.valid() {
            return None;
        }
        let mut gate = self.0.lock().unwrap();
        let index = gate.reads.iter().position(Option::is_none)?;
        sub.id = gate.reserve(sub.length as usize).ok()?;
        gate.reads[index] = Some(sub);
        Some(sub.id)
    }

    // Only for unclaimed grants before owner submissions resume. No owner
    // could have slept on these credits. After join use fk_io_retire to wake.
    pub(crate) fn discard(&self, id: i32) {
        self.0.lock().unwrap().discard(id);
    }
}

#[derive(Default)]
pub struct IoQueue {
    #[cfg(any(test, target_arch = "wasm32"))]
    port: LanePort,
    #[cfg(not(any(test, target_arch = "wasm32")))]
    gate: Admission,
    pending: VecDeque<Request>,
    completed: VecDeque<(Request, i32)>,
    // Waiters keep only their immutable request identity in ID order. They are
    // not dispatchable until promoted into `pending`; promotion appends them at
    // the tail, so already admitted same-inode barriers ahead of them still
    // take precedence under the normal selector.
    waits: BTreeMap<i32, Submission>,
    active: usize,
    blocked: bool,
}

impl IoQueue {
    #[cfg(any(test, target_arch = "wasm32"))]
    pub(crate) fn lane_port(&self) -> LanePort {
        self.port.clone()
    }

    // Native has a single producer and keeps inline counters without a lock.
    fn admission(&mut self) -> impl std::ops::DerefMut<Target = Admission> + '_ {
        #[cfg(any(test, target_arch = "wasm32"))]
        return self.port.0.lock().unwrap();
        #[cfg(not(any(test, target_arch = "wasm32")))]
        return &mut self.gate;
    }

    fn enqueue(&mut self, sub: Submission, bytes: Box<[u8]>) -> i32 {
        self.pending.push_back(Request {
            sub,
            phase: Phase::Queued,
            bytes,
        });
        sub.id
    }

    fn admit_page(&mut self, sub: Submission) -> Result<(), Submission> {
        let len = sub.length as usize;
        if !self.admission().charge(len) {
            return Err(sub);
        }
        self.enqueue(sub, vec![0; len].into_boxed_slice());
        Ok(())
    }

    // Only the owner promotes credit waiters, and only after a real credit
    // return. Oldest IDs run first; no later waiter may skip a blocked one.
    fn promote_waits(&mut self) {
        while let Some(sub) = self.waits.first_key_value().map(|(_, &sub)| sub) {
            match self.admit_page(sub) {
                Ok(()) => {
                    let _ = self.waits.pop_first();
                }
                Err(_) => break,
            }
        }
    }

    fn next_index(&self) -> Option<usize> {
        if self.active == DEPTH {
            return None;
        }
        self.pending.iter().enumerate().position(|(i, r)| {
            r.phase == Phase::Queued
                && !self
                    .pending
                    .iter()
                    .take(i)
                    .any(|p| p.sub.ino == r.sub.ino && (p.sub.op != READ || r.sub.op != READ))
        })
    }

    fn activate(&mut self, index: usize) -> Submission {
        let r = &mut self.pending[index];
        r.phase = Phase::Active;
        let sub = r.sub;
        self.active += 1;
        sub
    }

    fn complete_pending(&mut self, id: i32, result: i32, page: Option<&[u8]>) -> Result<(), i32> {
        let Some(index) = self.pending.iter().position(|r| r.sub.id == id) else {
            return Err(STALE);
        };
        let r = &self.pending[index];
        match page {
            None => {
                if r.phase == Phase::Queued || result > r.sub.length {
                    return Err(INVALID);
                }
            }
            Some(data) => {
                if r.phase != Phase::Active || r.sub.op != READ {
                    return Err(INVALID);
                }
                if result > 0 {
                    let len = result as usize;
                    if data.len() != len || len > 4096 || len > r.sub.length as usize {
                        return Err(INVALID);
                    }
                } else if !data.is_empty() {
                    return Err(INVALID);
                }
            }
        }
        if let Some(data) = page {
            if result > 0 {
                self.pending[index].bytes[..result as usize].copy_from_slice(data);
            }
        }
        let r = self.pending.remove(index).unwrap();
        self.active -= 1;
        if r.phase == Phase::Detached {
            self.admission().release(r.bytes.len());
            self.promote_waits();
        } else {
            self.completed.push_back((r, result));
        }
        Ok(())
    }

    pub(crate) fn submit_page_or_wait(&mut self, ino: i64, offset: i64) -> Result<i32, i32> {
        let mut sub = Submission {
            id: 0,
            length: 4096,
            ino,
            offset,
            op: READ,
        };
        if offset % 4096 != 0 || !sub.valid() {
            return Err(INVALID);
        }
        sub.id = self.admission().allocate()?;
        let id = sub.id;
        self.promote_waits();
        if !self.waits.is_empty() {
            self.waits.insert(id, sub);
        } else if let Err(sub) = self.admit_page(sub) {
            self.waits.insert(id, sub);
        }
        Ok(id)
    }

    pub(crate) fn start_page(&mut self) -> Option<(i32, i64, i64)> {
        self.promote_waits();
        let index = self.next_index()?;
        let sub = self.pending[index].sub;
        if sub.op != READ || sub.length != 4096 {
            return None;
        }
        let sub = self.activate(index);
        Some((sub.id, sub.ino, sub.offset))
    }

    pub(crate) fn finish_page(&mut self, id: i32, result: i32, data: &[u8]) -> bool {
        self.complete_pending(id, result, Some(data)).is_ok()
    }

    pub(crate) fn page_result(&self, id: i32) -> Option<(i32, &[u8])> {
        let (r, result) = self
            .completed
            .iter()
            .find(|(r, _)| r.sub.id == id && r.sub.op == READ)?;
        let result = *result;
        if result <= 0 {
            return Some((result, &[]));
        }
        Some((result, r.bytes.get(..result as usize)?))
    }
}

#[cfg(any(test, target_arch = "wasm32"))]
impl Drop for IoQueue {
    fn drop(&mut self) {
        self.admission().close();
    }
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
    let mut sub = Submission {
        id: 0,
        length,
        ino,
        offset,
        op,
    };
    if !sub.valid() || (op == WRITE) == source.is_null() {
        return INVALID;
    }
    queue.promote_waits();
    let len = length as usize;
    let admission = queue.admission().reserve(len);
    sub.id = match admission {
        Ok(id) => id,
        Err(error) => {
            queue.blocked |= error == AGAIN;
            return error;
        }
    };
    let bytes = if op == WRITE {
        // SAFETY: validated non-null input, copied before returning.
        unsafe { std::slice::from_raw_parts(source, len) }.into()
    } else {
        vec![0; len].into_boxed_slice()
    };
    queue.enqueue(sub, bytes)
}

// A mismatch leaves the ticket with its caller for normal retirement.
#[no_mangle]
pub extern "C" fn fk_io_adopt(
    queue: &mut IoQueue,
    id: i32,
    ino: i64,
    offset: i64,
    length: i32,
) -> i32 {
    let sub = {
        let mut gate = queue.admission();
        let Some(slot) = gate.slot(id) else {
            return STALE;
        };
        let sub = slot.unwrap();
        if (sub.ino, sub.offset, sub.length) != (ino, offset, length) {
            return INVALID;
        }
        *slot = None;
        sub
    };
    queue.enqueue(sub, vec![0; sub.length as usize].into_boxed_slice())
}

// Concurrent reads may pass each other. Every other operation is a file
// barrier, even when still queued behind an older request on that file.
#[no_mangle]
pub extern "C" fn fk_io_next(queue: &mut IoQueue, out: &mut Submission) -> i32 {
    queue.promote_waits();
    let Some(index) = queue.next_index() else {
        return 0;
    };
    *out = queue.activate(index);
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
    match queue.complete_pending(id, result, None) {
        Ok(()) => 0,
        Err(error) => error,
    }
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
        let (r, _) = queue.completed.remove(index).unwrap();
        queue.admission().release(r.bytes.len());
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
        let r = queue.pending.remove(index).unwrap();
        queue.admission().release(r.bytes.len());
    } else if !queue.admission().discard(id) {
        queue.waits.remove(&id);
        return 0;
    }
    queue.promote_waits();
    let wake = std::mem::take(&mut queue.blocked)
        || (queue.active < DEPTH && queue.pending.iter().any(|r| r.phase == Phase::Queued));
    i32::from(cancel) | (i32::from(wake) << 1)
}

// Final shutdown: abandon each transport mailbox exactly once. Workers own
// their copies and the backend is responsible for draining accepted writes.
#[no_mangle]
pub extern "C" fn fk_io_shutdown(queue: &mut IoQueue) -> i32 {
    queue.admission().close();
    queue.waits.clear();
    while let Some(r) = queue.pending.pop_front() {
        queue.admission().release(r.bytes.len());
        if r.phase != Phase::Queued {
            queue.active -= 1;
            return r.sub.id;
        }
    }
    while let Some((r, _)) = queue.completed.pop_front() {
        queue.admission().release(r.bytes.len());
    }
    0
}

#[cfg(test)]
mod page_tests;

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
    fn staged_reads_require_an_exact_single_adoption_and_obey_barriers() {
        let mut q = IoQueue::default();
        let port = q.lane_port();
        let write = submit(&mut q, WRITE, 8, 1);
        let id = port.submit(8, 4096).unwrap();
        assert_eq!(next(&mut q), write);
        for (ino, offset, length) in [(9, 4096, 4096), (8, 0, 4096), (8, 4096, 1)] {
            assert_eq!(fk_io_adopt(&mut q, id, ino, offset, length), INVALID);
        }
        assert_eq!(fk_io_adopt(&mut q, id, 8, 4096, 4096), id);
        assert_eq!(fk_io_adopt(&mut q, id, 8, 4096, 4096), STALE);
        port.discard(id);
        assert_eq!(next(&mut q), 0);
        assert_eq!(fk_io_complete(&mut q, write, 1), 0);
        let mut sub = Submission::default();
        assert_eq!(fk_io_next(&mut q, &mut sub), 1);
        assert_eq!(
            sub,
            Submission {
                op: READ,
                id,
                ino: 8,
                offset: 4096,
                length: 4096
            }
        );
        assert_eq!(fk_io_retire(&mut q, id), 1);
        assert_eq!(fk_io_complete(&mut q, id, 0), STALE);
        assert_eq!(q.admission().bytes, 1);
    }

    #[test]
    fn worker_and_owner_share_credits_and_wake_on_unadopted_retirement() {
        let mut q = IoQueue::default();
        let port = q.lane_port();
        let staged = port.submit(1, 0).unwrap();
        let owner = submit(&mut q, WRITE, 2, BYTES as i32 - 4096);
        assert!(owner > staged);
        assert_eq!(port.submit(1, 0), None);
        assert_eq!(submit(&mut q, READ, 2, 1), AGAIN);
        assert_eq!(fk_io_retire(&mut q, staged), 2);
        assert_eq!(fk_io_adopt(&mut q, staged, 1, 0, 4096), STALE);
        assert_eq!(fk_io_retire(&mut q, staged), 0);
        assert_eq!(fk_io_retire(&mut q, owner), 0);
        for _ in 0..CAPACITY - 1 {
            assert!(submit(&mut q, CLOSE, 3, 0) > owner);
        }
        let id = port.submit(1, 0).unwrap();
        assert_eq!(port.submit(1, 0), None);
        assert_eq!(submit(&mut q, CLOSE, 3, 0), AGAIN);
        assert_eq!(fk_io_retire(&mut q, id), 2);
        assert!(submit(&mut q, CLOSE, 3, 0) > id);
    }

    #[test]
    fn worker_page_validation_and_revocation() {
        let mut q = IoQueue::default();
        let port = q.lane_port();
        for (ino, offset) in [(-1, 0), (1, -4096), (1, 1), (1, i64::MAX - 4095)] {
            assert_eq!(port.submit(ino, offset), None);
        }
        assert_eq!(port.submit(1, 0), Some(1));
        port.discard(1);
        assert_eq!(q.admission().bytes, 0);
        q.admission().last = i32::MAX - 1;
        assert_eq!(port.submit(1, 0), Some(i32::MAX));
        assert_eq!(port.submit(1, 0), None);
        let mut q = IoQueue::default();
        let port = q.lane_port();
        let id = port.submit(1, 0).unwrap();
        assert_eq!(fk_io_shutdown(&mut q), 0);
        assert_eq!(q.admission().used, 0);
        assert_eq!(fk_io_adopt(&mut q, id, 1, 0, 4096), STALE);
        assert_eq!(port.submit(1, 0), None);
        assert_eq!(submit(&mut q, READ, 1, 1), STALE);
        let stale = IoQueue::default().lane_port();
        assert_eq!(stale.submit(1, 0), None);
    }

    #[cfg(not(target_arch = "wasm32"))]
    #[test]
    fn competing_lanes_bound_and_reuse_ingress_without_reusing_ids() {
        let mut q = IoQueue::default();
        let port = q.lane_port();
        let mut ids = std::thread::scope(|scope| {
            let threads: Vec<_> = (0..12).map(|_| scope.spawn(|| port.submit(8, 0))).collect();
            threads
                .into_iter()
                .filter_map(|t| t.join().unwrap())
                .collect::<Vec<_>>()
        });
        ids.sort_unstable();
        assert_eq!(ids, [1, 2, 3, 4]);
        assert_eq!(next(&mut q), 0);
        for id in ids {
            port.discard(id);
        }
        assert_eq!(port.submit(8, 0), Some(5));
        assert_eq!(q.admission().bytes, 4096);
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
        assert_eq!(q.admission().bytes, 0);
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
            assert_eq!((q.active, q.admission().bytes), (0, 0));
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
        q.admission().last = i32::MAX;
        assert_eq!(submit(&mut q, READ, 1, 1), -75);
    }
}
