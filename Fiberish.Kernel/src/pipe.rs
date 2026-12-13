//! Native pipe storage. The host owns endpoint generations, page quota and
//! wakeups. Its per-pipe gate also spans the guest copy between peek and commit.
//! No borrowed guest/host slices outlive an ABI call.
use std::collections::VecDeque;

const PIPE_BUF: usize = 4096;
const EAGAIN: i32 = -11;
const ENOMEM: i32 = -12;
const EBUSY: i32 = -16;
const EINVAL: i32 = -22;
const EPIPE: i32 = -32;

pub struct Pipe {
    limit: usize,
    bytes: VecDeque<u8>,
    // Entries describe the unread portion of each packet, including a head
    // partially spliced to another file. A stream never stores lengths.
    packets: Option<VecDeque<i32>>,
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
        limit: 0,
        bytes: VecDeque::new(),
        packets: (packet_mode != 0).then(VecDeque::new),
    };
    if fk_pipe_resize(&mut pipe, limit) < 0 {
        return std::ptr::null_mut();
    }
    Box::into_raw(Box::new(pipe))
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
    p.resize(target as usize)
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
        if !p.bytes.is_empty() {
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
    p.consume(n as usize, splice != 0)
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
}
