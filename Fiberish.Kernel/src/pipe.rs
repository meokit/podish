//! Native pipe storage. Rust owns endpoint generations and page quota. The host delivers
//! wakeups. Its per-pipe gate also spans the guest copy between peek and commit.
//! No borrowed guest/host slices outlive an ABI call.
use std::collections::VecDeque;

const PIPE_BUF: usize = 4096;
const EAGAIN: i32 = -11;
const ENOMEM: i32 = -12;
const EBUSY: i32 = -16;
const EINVAL: i32 = -22;
const EPIPE: i32 = -32;
const ENXIO: i32 = -6;

use std::collections::HashMap;
use std::sync::{Arc, Mutex};

struct Budget {
    limits: [i32; 3],
    users: HashMap<i32, i64>,
}
#[derive(Clone)]
pub struct PipeBudget(Arc<Mutex<Budget>>);

#[no_mangle]
pub extern "C" fn fk_pipe_budget_new() -> *mut PipeBudget {
    Box::into_raw(Box::new(PipeBudget(Arc::new(Mutex::new(Budget {
        limits: [1 << 20, 16384, 0],
        users: HashMap::new(),
    })))))
}
/// # Safety
/// No caller may use the handle after release. Live pipes have separate holds.
#[no_mangle]
pub unsafe extern "C" fn fk_pipe_budget_drop(b: *mut PipeBudget) {
    drop(unsafe { Box::from_raw(b) });
}
#[no_mangle]
pub extern "C" fn fk_pipe_limit(b: &PipeBudget, key: usize, write: i32, value: i32) -> i32 {
    let mut budget = b.0.lock().unwrap();
    let Some(limit) = budget.limits.get_mut(key) else {
        return EINVAL;
    };
    if write != 0 {
        *limit = value;
    }
    *limit
}
impl Budget {
    fn charge(&mut self, uid: i32, pages: i32, soft: bool) -> i32 {
        if uid < 0 || pages <= 0 {
            return pages;
        }
        let current = self.users.get(&uid).copied().unwrap_or_default();
        let [_, low, high] = self.limits;
        let granted = if soft && low > 0 && current.saturating_add(pages as i64) > low as i64 {
            1
        } else {
            pages
        };
        let Some(next) = current.checked_add(granted as i64) else {
            return -1;
        };
        if high > 0 && next > high as i64 {
            return -1;
        }
        self.users.insert(uid, next);
        granted
    }
    fn release(&mut self, uid: i32, pages: i32) {
        if pages <= 0 {
            return;
        }
        if let Some(count) = self.users.get_mut(&uid) {
            *count -= pages as i64;
            if *count <= 0 {
                self.users.remove(&uid);
            }
        }
    }
}
#[no_mangle]
pub extern "C" fn fk_pipe_charge(b: &PipeBudget, uid: i32, pages: i32, action: i32) -> i32 {
    let mut budget = b.0.lock().unwrap();
    if action < 0 {
        budget.release(uid, pages);
        return 0;
    }
    budget.charge(uid, pages, action == 1)
}
struct Charge {
    budget: PipeBudget,
    uid: i32,
    pages: i32,
}
impl Drop for Charge {
    fn drop(&mut self) {
        self.budget.0.lock().unwrap().release(self.uid, self.pages);
    }
}

#[no_mangle]
pub extern "C" fn fk_pipe_open(
    b: &PipeBudget,
    uid: i32,
    capacity: i32,
    packet: i32,
    error: &mut i32,
) -> *mut Pipe {
    let mut size = capacity;
    let mut charge = None;
    if uid >= 0 {
        let mut budget = b.0.lock().unwrap();
        let max = budget.limits[0].max(PIPE_BUF as i32).min(capacity) as u32;
        let pages = budget.charge(
            uid,
            (max.next_power_of_two() as usize / PIPE_BUF) as i32,
            true,
        );
        if pages < 0 {
            *error = -1;
            return std::ptr::null_mut();
        }
        size = pages * PIPE_BUF as i32;
        charge = Some(Charge {
            budget: b.clone(),
            uid,
            pages,
        });
    }
    let p = fk_pipe_new(size, packet);
    if let Some(pipe) = unsafe { p.as_mut() } {
        pipe.charge = charge;
        *error = 0;
    } else {
        *error = ENOMEM;
    }
    p
}
#[no_mangle]
pub extern "C" fn fk_pipe_restore_charge(p: &mut Pipe, b: &PipeBudget, uid: i32) -> i32 {
    if p.lifecycle_closed || p.charge.is_some() {
        return EINVAL;
    }
    if uid < 0 {
        return 0;
    }
    let pages = (p.limit / PIPE_BUF) as i32;
    if fk_pipe_charge(b, uid, pages, 0) < 0 {
        return -1;
    }
    p.charge = Some(Charge {
        budget: b.clone(),
        uid,
        pages,
    });
    0
}
#[no_mangle]
pub extern "C" fn fk_pipe_uid(p: &Pipe) -> i32 {
    p.charge.as_ref().map_or(-1, |c| c.uid)
}

/// Return the position in the compact root array. Removal swaps in its last
/// element. Zero means no change, positive adds, negative removes.
#[no_mangle]
pub extern "C" fn fk_pipe_async(p: &mut Pipe, identity: usize, flags: i32) -> i32 {
    let register = !p.lifecycle_closed && flags >= 0 && flags & 0x2000 != 0 && flags & 3 != 1;
    match (register, p.subscribers.iter().position(|&v| v == identity)) {
        (true, None) => {
            p.subscribers.push(identity);
            p.subscribers.len() as i32
        }
        (false, Some(slot)) => {
            p.subscribers.swap_remove(slot);
            -(slot as i32 + 1)
        }
        _ => 0,
    }
}
#[no_mangle]
pub extern "C" fn fk_pipe_checkpoint(
    p: &Pipe,
    named: i32,
    waiting: i32,
    max: i32,
    read: i32,
) -> i32 {
    if named != 0 || p.lifecycle_closed || p.reservation != 0 {
        return 0;
    }
    if read != 0 {
        return i32::from(p.packets.is_none() && p.bytes.is_empty() && !p.writers_closed);
    }
    i32::from(
        p.limit <= max as usize
            && p.subscribers.is_empty()
            && waiting == 0
            && p.readers_closed == (p.readers == 0)
            && p.writers_closed == (p.writers == 0),
    )
}

pub struct Pipe {
    charge: Option<Charge>,
    subscribers: Vec<usize>,
    limit: usize,
    bytes: VecDeque<u8>,
    // Entries describe the unread portion of each packet, including a head
    // partially spliced to another file. A stream never stores lengths.
    packets: Option<VecDeque<i32>>,
    reservation: u64,
    next_reservation: u64,
    reserved_len: usize,
    readers: i32,
    writers: i32,
    reader_generation: u64,
    writer_generation: u64,
    readers_closed: bool,
    writers_closed: bool,
    lifecycle_closed: bool,
}

impl Pipe {
    fn resize(&mut self, target: usize) -> i32 {
        if target < self.bytes.len() {
            return EBUSY;
        }
        let mut bytes = VecDeque::new();
        if bytes.try_reserve_exact(target).is_err() {
            return ENOMEM;
        }
        bytes.extend(self.bytes.iter().copied());
        self.bytes = bytes;
        self.limit = target;
        target as i32
    }

    fn write(&mut self, src: &[u8], broken: bool) -> i32 {
        if src.is_empty() {
            return 0;
        }
        if broken {
            return EPIPE;
        }
        let free = self.limit - self.bytes.len();
        let requested = if self.packets.is_some() {
            src.len().min(PIPE_BUF)
        } else {
            src.len()
        };
        if free == 0 || requested <= PIPE_BUF && free < requested {
            return EAGAIN;
        }
        let len = requested.min(free);
        if let Some(packets) = &mut self.packets {
            if packets.try_reserve(1).is_err() {
                return ENOMEM;
            }
            packets.push_back(len as i32);
        }
        self.bytes.extend(src[..len].iter().copied());
        len as i32
    }

    fn copy(&self, dst: &mut [u8]) {
        let (a, b) = self.bytes.as_slices();
        let first = dst.len().min(a.len());
        let (start, end) = dst.split_at_mut(first);
        start.copy_from_slice(&a[..first]);
        end.copy_from_slice(&b[..end.len()]);
    }

    fn consume(&mut self, mut len: usize, splice: bool) -> i32 {
        if len > self.bytes.len() {
            return EINVAL;
        }
        if let Some(packets) = &mut self.packets {
            if !splice && len != 0 {
                // read(2) discards the rest of a short packet. Splice advances
                // exactly by the number of bytes accepted by the destination.
                let first = packets.front().copied().unwrap_or(0) as usize;
                if len > first {
                    return EINVAL;
                }
                len = first;
            }
            let mut remaining = len;
            while remaining > 0 {
                let Some(head) = packets.front_mut() else {
                    return EINVAL;
                };
                if remaining < *head as usize {
                    *head -= remaining as i32;
                    break;
                }
                remaining -= *head as usize;
                packets.pop_front();
            }
        }
        self.bytes.drain(..len);
        self.bytes.len() as i32
    }
}

#[no_mangle]
pub extern "C" fn fk_pipe_new(limit: i32, packet_mode: i32) -> *mut Pipe {
    let mut pipe = Pipe {
        charge: None,
        subscribers: Vec::new(),
        limit: 0,
        bytes: VecDeque::new(),
        packets: (packet_mode != 0).then(VecDeque::new),
        reservation: 0,
        next_reservation: 0,
        reserved_len: 0,
        readers: 0,
        writers: 0,
        reader_generation: 0,
        writer_generation: 0,
        readers_closed: false,
        writers_closed: false,
        lifecycle_closed: false,
    };
    if fk_pipe_resize(&mut pipe, limit) < 0 {
        return std::ptr::null_mut();
    }
    Box::into_raw(Box::new(pipe))
}

#[no_mangle]
pub extern "C" fn fk_pipe_endpoint_count(p: &Pipe, writer: i32) -> i32 {
    if writer != 0 {
        p.writers
    } else {
        p.readers
    }
}

#[no_mangle]
pub extern "C" fn fk_pipe_capacity(p: &Pipe) -> i32 {
    p.limit as i32
}
#[no_mangle]
pub extern "C" fn fk_pipe_peer_closed(p: &Pipe, writer: i32) -> i32 {
    if writer != 0 {
        p.writers_closed as i32
    } else {
        p.readers_closed as i32
    }
}
#[no_mangle]
pub extern "C" fn fk_pipe_restore_closed(p: &mut Pipe, readers: i32, writers: i32) {
    p.readers_closed = readers != 0;
    p.writers_closed = writers != 0;
}
#[no_mangle]
pub extern "C" fn fk_pipe_close_begin(p: &mut Pipe) -> i32 {
    if p.lifecycle_closed {
        return 0;
    }
    p.lifecycle_closed = true;
    p.charge = None;
    p.subscribers.clear();
    p.readers_closed = true;
    p.writers_closed = true;
    1
}
#[no_mangle]
pub extern "C" fn fk_pipe_is_closed(p: &Pipe) -> i32 {
    p.lifecycle_closed as i32
}

#[no_mangle]
pub extern "C" fn fk_pipe_resize_plan(
    requested: i32,
    max: i32,
    privileged: i32,
    array_max: i32,
) -> i64 {
    if requested < 0 {
        return EINVAL as i64;
    }
    let target = (requested.max(PIPE_BUF as i32) as u64).next_power_of_two();
    if privileged == 0 && target > max as u64 {
        return -1;
    }
    if target > array_max as u64 {
        return ENOMEM as i64;
    }
    target as i64
}

#[no_mangle]
pub extern "C" fn fk_fifo_open_plan(exists: i32, readers: i32, mode: i32, nonblock: i32) -> i32 {
    if mode == 1 && nonblock != 0 && readers == 0 {
        return ENXIO;
    }
    (exists == 0) as i32
}

#[no_mangle]
pub extern "C" fn fk_pipe_endpoints_empty(p: &Pipe) -> i32 {
    (p.readers == 0 && p.writers == 0) as i32
}

#[no_mangle]
pub extern "C" fn fk_pipe_endpoint_generation(p: &Pipe, writer: i32) -> u64 {
    if writer != 0 {
        p.writer_generation
    } else {
        p.reader_generation
    }
}

// mode: 0 read, 1 write, 2 read/write. The host serializes this with
// publication and readiness signaling, but Rust owns endpoint transitions.
#[no_mangle]
pub extern "C" fn fk_pipe_endpoint_change(p: &mut Pipe, mode: i32, add: i32) -> i32 {
    if !(0..=2).contains(&mode) || !(0..=1).contains(&add) {
        return EINVAL;
    }
    let read = mode != 1;
    let write = mode != 0;
    if add == 0 && (read && p.readers == 0 || write && p.writers == 0) {
        return EINVAL;
    }
    if add != 0 && (read && p.readers == i32::MAX || write && p.writers == i32::MAX) {
        return EINVAL;
    }
    if read {
        if add != 0 {
            p.readers += 1;
            p.reader_generation = p.reader_generation.wrapping_add(1);
            p.readers_closed = false;
        } else {
            p.readers -= 1;
            if p.readers == 0 {
                p.readers_closed = true;
            }
        }
    }
    if write {
        if add != 0 {
            p.writers += 1;
            p.writer_generation = p.writer_generation.wrapping_add(1);
            p.writers_closed = false;
        } else {
            p.writers -= 1;
            if p.writers == 0 {
                p.writers_closed = true;
            }
        }
    }
    0
}

#[no_mangle]
pub extern "C" fn fk_pipe_peer_snapshot(p: &Pipe, mode: i32) -> u64 {
    match mode {
        0 if p.writers == 0 => p.writer_generation,
        1 => p.reader_generation,
        _ => u64::MAX,
    }
}

#[no_mangle]
pub extern "C" fn fk_pipe_needs_peer(p: &Pipe, mode: i32, generation: u64, nonblock: i32) -> i32 {
    if nonblock != 0 {
        return 0;
    }
    match mode {
        0 => (p.writers == 0 && p.writer_generation == generation) as i32,
        1 => (p.readers == 0 && p.reader_generation == generation) as i32,
        _ => 0,
    }
}

#[no_mangle]
pub unsafe extern "C" fn fk_pipe_drop(p: *mut Pipe) {
    drop(unsafe { Box::from_raw(p) });
}

#[no_mangle]
pub extern "C" fn fk_pipe_resize(p: &mut Pipe, target: i32) -> i32 {
    if target < PIPE_BUF as i32 {
        return EINVAL;
    }
    if p.lifecycle_closed {
        return -9;
    }
    if (target as usize) < p.bytes.len() {
        return EBUSY;
    }
    if target as usize == p.limit {
        return target;
    }
    let delta = p
        .charge
        .as_ref()
        .map_or(0, |c| target / (PIPE_BUF as i32) - c.pages);
    if let Some(c) = &p.charge {
        if delta > 0 && fk_pipe_charge(&c.budget, c.uid, delta, 0) < 0 {
            return -1;
        }
    }
    let rc = p.resize(target as usize);
    if let Some(c) = &mut p.charge {
        if rc < 0 {
            if delta > 0 {
                fk_pipe_charge(&c.budget, c.uid, delta, -1);
            }
        } else {
            if delta < 0 {
                fk_pipe_charge(&c.budget, c.uid, -delta, -1);
            }
            c.pages += delta;
        }
    }
    rc
}

#[no_mangle]
pub extern "C" fn fk_pipe_count(p: &Pipe) -> i32 {
    p.bytes.len() as i32
}

#[no_mangle]
pub extern "C" fn fk_pipe_packet_count(p: &Pipe) -> i32 {
    p.packets.as_ref().map_or(0, |q| q.len() as i32)
}

#[no_mangle]
pub extern "C" fn fk_pipe_space(p: &Pipe) -> i32 {
    (p.limit - p.bytes.len()) as i32
}

#[no_mangle]
pub extern "C" fn fk_pipe_poll(
    p: &Pipe,
    mode: i32,
    events: i32,
    readers_closed: i32,
    hangup: i32,
) -> i32 {
    const IN: i32 = 1;
    const OUT: i32 = 4;
    const ERR: i32 = 8;
    const HUP: i32 = 16;
    let mut ready = 0;
    if mode == 0 || mode == 2 {
        if !p.bytes.is_empty() && p.reservation == 0 {
            ready |= events & IN;
        }
        if hangup != 0 {
            ready |= HUP;
        }
    }
    if mode == 1 || mode == 2 {
        if readers_closed != 0 {
            ready |= ERR;
        } else if fk_pipe_space(p) >= PIPE_BUF as i32 {
            ready |= events & OUT;
        }
    }
    ready
}

#[no_mangle]
pub extern "C" fn fk_pipe_readable(p: &Pipe, max: i32, eof: i32) -> i32 {
    if max < 0 {
        return EINVAL;
    }
    if p.reservation != 0 {
        return EAGAIN;
    }
    if p.bytes.is_empty() {
        return if eof != 0 { 0 } else { EAGAIN };
    }
    let available = p
        .packets
        .as_ref()
        .and_then(|q| q.front().copied())
        .unwrap_or(p.bytes.len() as i32);
    max.min(available)
}

#[no_mangle]
pub unsafe extern "C" fn fk_pipe_write(p: &mut Pipe, src: *const u8, n: usize, broken: i32) -> i32 {
    if n == 0 {
        return 0;
    }
    p.write(unsafe { std::slice::from_raw_parts(src, n) }, broken != 0)
}

#[no_mangle]
pub unsafe extern "C" fn fk_pipe_peek(p: &Pipe, dst: *mut u8, n: usize) -> i32 {
    if n > p.bytes.len() {
        return EINVAL;
    }
    if n != 0 {
        p.copy(unsafe { std::slice::from_raw_parts_mut(dst, n) });
    }
    n as i32
}

#[no_mangle]
pub extern "C" fn fk_pipe_consume(p: &mut Pipe, n: i32, splice: i32) -> i32 {
    if p.reservation != 0 {
        return EAGAIN;
    }
    p.consume(n as usize, splice != 0)
}

// A reservation owns the head only until the synchronous destination callback
// returns. The host cancels it before waiting, so no lock or reservation spans a wait.
#[no_mangle]
pub unsafe extern "C" fn fk_pipe_reserve_read(
    p: &mut Pipe,
    dst: *mut u8,
    n: usize,
    eof: i32,
    token: &mut u64,
) -> i32 {
    *token = 0;
    let count = fk_pipe_readable(p, n.min(i32::MAX as usize) as i32, eof);
    if count <= 0 {
        return count;
    }
    p.next_reservation = p.next_reservation.wrapping_add(1).max(1);
    p.reservation = p.next_reservation;
    p.reserved_len = count as usize;
    p.copy(unsafe { std::slice::from_raw_parts_mut(dst, count as usize) });
    *token = p.reservation;
    count
}

#[no_mangle]
pub extern "C" fn fk_pipe_finish_read(p: &mut Pipe, token: u64, count: i32) -> i32 {
    if token == 0 || token != p.reservation || count < 0 || count as usize > p.reserved_len {
        return EINVAL;
    }
    let result = p.consume(count as usize, true);
    if result >= 0 {
        p.reservation = 0;
        p.reserved_len = 0;
    }
    result
}

#[no_mangle]
pub unsafe extern "C" fn fk_pipe_packets(p: &Pipe, dst: *mut i32, n: usize) -> i32 {
    if n != fk_pipe_packet_count(p) as usize {
        return EINVAL;
    }
    if let Some(packets) = &p.packets {
        for (i, &len) in packets.iter().enumerate() {
            unsafe { dst.add(i).write(len) };
        }
    }
    0
}

#[no_mangle]
pub unsafe extern "C" fn fk_pipe_restore(
    p: &mut Pipe,
    bytes: *const u8,
    n: usize,
    lengths: *const i32,
    count: usize,
) -> i32 {
    if !p.bytes.is_empty() || n > p.limit || count > n {
        return EINVAL;
    }
    if let Some(packets) = &mut p.packets {
        let sizes = if count == 0 {
            &[]
        } else {
            unsafe { std::slice::from_raw_parts(lengths, count) }
        };
        let mut remaining = n;
        for &size in sizes {
            if size <= 0 || size as usize > PIPE_BUF || size as usize > remaining {
                return EINVAL;
            }
            remaining -= size as usize;
        }
        if remaining != 0 {
            return EINVAL;
        }
        if packets.try_reserve(count).is_err() {
            return ENOMEM;
        }
        packets.extend(sizes.iter().copied());
    } else if count != 0 {
        return EINVAL;
    }
    if n > 0 {
        p.bytes.extend(
            unsafe { std::slice::from_raw_parts(bytes, n) }
                .iter()
                .copied(),
        );
    }
    0
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn budget_survives_failed_resize_and_async_reader_controls_checkpoint() {
        unsafe {
            let b = fk_pipe_budget_new();
            fk_pipe_limit(&*b, 1, 1, 2);
            fk_pipe_limit(&*b, 2, 1, 3);
            let p = fk_pipe_open(&*b, 7, 65536, 0, &mut 0);
            assert_eq!(fk_pipe_capacity(&*p), 4096);
            assert_eq!(fk_pipe_resize(&mut *p, 16384), -1);
            assert_eq!(fk_pipe_resize(&mut *p, 8192), 8192);
            assert_eq!(fk_pipe_charge(&*b, 7, 2, 0), -1);
            fk_pipe_restore_closed(&mut *p, 1, 1);
            assert_eq!(fk_pipe_checkpoint(&*p, 0, 0, 65536, 0), 1);
            assert_eq!(fk_pipe_async(&mut *p, 2, 0x2000), 1);
            assert_eq!(fk_pipe_async(&mut *p, 2, 0x2000), 0);
            assert_eq!(fk_pipe_checkpoint(&*p, 0, 0, 65536, 0), 0);
            assert_eq!(fk_pipe_async(&mut *p, 2, 0), -1);
            assert_eq!(fk_pipe_close_begin(&mut *p), 1);
            assert_eq!(fk_pipe_charge(&*b, 7, 3, 0), 3);
            fk_pipe_drop(p);
            assert_eq!(fk_pipe_charge(&*b, 7, 1, 0), -1);
            fk_pipe_budget_drop(b);
        }
    }

    fn pipe(packet: bool) -> Box<Pipe> {
        unsafe { Box::from_raw(fk_pipe_new(4096, packet as i32)) }
    }

    #[test]
    fn atomic_boundary_wrap_resize_and_poll() {
        let mut p = pipe(false);
        assert_eq!(fk_pipe_poll(&p, 2, 5, 0, 0), 4);
        assert_eq!(p.write(&[3; 4095], false), 4095);
        assert_eq!(p.write(&[5; 2], false), EAGAIN);
        assert_eq!(p.write(&[8; 4097], false), 1);
        assert_eq!(p.consume(4094, false), 2);
        assert_eq!(p.write(&[6, 7], false), 2);
        assert_eq!(fk_pipe_poll(&p, 2, 5, 0, 0), 1);
        assert_eq!(p.resize(8192), 8192);
        let mut out = [0; 4];
        p.copy(&mut out);
        assert_eq!(out, [3, 8, 6, 7]);
        assert_eq!(fk_pipe_poll(&p, 2, 5, 0, 1), 21);
        assert_eq!(fk_pipe_poll(&p, 2, 0, 1, 1), 24);
        assert_eq!(p.write(&[8], true), EPIPE);
    }

    #[test]
    fn packet_splice_restore_and_discard() {
        let mut p = pipe(true);
        assert_eq!(p.write(b"abc", false), 3);
        assert_eq!(p.write(b"def", false), 3);
        assert_eq!(p.consume(1, true), 5);
        let mut sizes = [0; 2];
        let mut data = [0; 5];
        p.copy(&mut data);
        unsafe {
            assert_eq!(fk_pipe_packets(&p, sizes.as_mut_ptr(), 2), 0);
        }
        assert_eq!(sizes, [2, 3]);
        let mut restored = pipe(true);
        unsafe {
            assert_eq!(
                fk_pipe_restore(&mut restored, data.as_ptr(), 4, sizes.as_ptr(), 2),
                EINVAL
            );
            assert_eq!(
                fk_pipe_restore(&mut restored, data.as_ptr(), 5, sizes.as_ptr(), 2),
                0
            );
        }
        assert_eq!(fk_pipe_readable(&restored, 9, 1), 2);
        assert_eq!(restored.consume(1, false), 3);
        let mut out = [0; 3];
        restored.copy(&mut out);
        assert_eq!(&out, b"def");
        assert_eq!(restored.consume(3, true), 0);
        assert_eq!(fk_pipe_readable(&restored, 1, 0), EAGAIN);
        assert_eq!(fk_pipe_readable(&restored, 1, 1), 0);
    }

    #[test]
    fn reservation_cancel_and_partial_commit_preserve_the_head() {
        let mut p = pipe(false);
        assert_eq!(p.write(b"abcdef", false), 6);
        let mut data = [0; 6];
        let mut token = 0;
        assert_eq!(
            unsafe { fk_pipe_reserve_read(&mut p, data.as_mut_ptr(), 6, 0, &mut token) },
            6
        );
        assert_eq!(&data, b"abcdef");
        assert_eq!(fk_pipe_readable(&p, 6, 0), EAGAIN);
        assert_eq!(fk_pipe_consume(&mut p, 1, 0), EAGAIN);
        let first = token;
        assert_eq!(fk_pipe_finish_read(&mut p, token, 0), 6);
        assert_eq!(fk_pipe_readable(&p, 6, 0), 6);
        assert_eq!(
            unsafe { fk_pipe_reserve_read(&mut p, data.as_mut_ptr(), 6, 0, &mut token) },
            6
        );
        assert_ne!(first, token);
        assert_eq!(fk_pipe_finish_read(&mut p, first, 1), EINVAL);
        assert_eq!(fk_pipe_finish_read(&mut p, token, 2), 4);
        p.copy(&mut data[..4]);
        assert_eq!(&data[..4], b"cdef");
    }

    #[test]
    fn fifo_endpoint_generations_keep_short_lived_peer_connections() {
        let mut p = pipe(false);
        let generation = fk_pipe_peer_snapshot(&p, 0);
        assert_eq!(fk_pipe_endpoint_change(&mut p, 0, 1), 0);
        assert_eq!(fk_pipe_needs_peer(&p, 0, generation, 0), 1);
        assert_eq!(fk_pipe_endpoint_change(&mut p, 1, 1), 0);
        assert_eq!(fk_pipe_endpoint_change(&mut p, 1, 0), 0);
        assert_eq!(fk_pipe_needs_peer(&p, 0, generation, 0), 0);
        assert_eq!(fk_pipe_endpoint_change(&mut p, 1, 0), EINVAL);
        assert_eq!(fk_pipe_endpoint_change(&mut p, 0, 0), 0);
    }

    #[test]
    fn resize_and_closed_endpoint_state_follow_native_policy() {
        let mut p = pipe(false);
        assert_eq!(fk_pipe_resize_plan(-1, 65536, 0, i32::MAX), EINVAL as i64);
        assert_eq!(fk_pipe_resize_plan(4097, 4096, 0, i32::MAX), -1);
        assert_eq!(fk_pipe_resize_plan(4097, 4096, 1, i32::MAX), 8192);
        assert_eq!(
            fk_pipe_resize_plan(i32::MAX, i32::MAX, 1, i32::MAX),
            ENOMEM as i64
        );
        fk_pipe_restore_closed(&mut p, 1, 1);
        assert_eq!(fk_pipe_peer_closed(&p, 0), 1);
        assert_eq!(fk_pipe_endpoint_change(&mut p, 2, 1), 0);
        assert_eq!(fk_pipe_peer_closed(&p, 0), 0);
        assert_eq!(fk_pipe_endpoint_change(&mut p, 0, 0), 0);
        assert_eq!(fk_pipe_peer_closed(&p, 0), 1);
        assert_eq!(fk_pipe_peer_closed(&p, 1), 0);
        assert_eq!(fk_pipe_close_begin(&mut p), 1);
        assert_eq!(fk_pipe_close_begin(&mut p), 0);
        assert_eq!(fk_pipe_peer_closed(&p, 1), 1);
    }
}
