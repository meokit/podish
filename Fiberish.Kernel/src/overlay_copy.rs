//! One copy-up per attempt. A suspended read never owns an upper name or
//! borrows a managed buffer. The adapter serializes publication with rename.
use std::collections::VecDeque;

const CHUNK: usize = 64 * 1024;
const IO: i32 = -5;
const NOENT: i32 = -2;
const AGAIN: i32 = -11;

#[repr(C)]
#[derive(Clone, Copy, PartialEq)]
pub struct Source {
    lower: i64,
    parent: i64,
    entry: i64,
    version: i64,
    size: u64,
}

enum Phase {
    Reading,
    Aborted,
    Writing,
}

pub struct CopyUp {
    source: Source,
    chunks: VecDeque<Vec<u8>>,
    offset: u64,
    phase: Phase,
}

impl CopyUp {
    fn new(source: Source) -> Self {
        Self {
            source,
            chunks: VecDeque::new(),
            offset: 0,
            phase: Phase::Reading,
        }
    }

    fn next(&self) -> i32 {
        if !matches!(self.phase, Phase::Reading) {
            return IO;
        }
        if self.source.size > i64::MAX as u64 {
            return -27;
        }
        (self.source.size - self.offset).min(CHUNK as u64) as i32
    }

    fn append(&mut self, mut bytes: &[u8]) -> i32 {
        if bytes.is_empty() || bytes.len() as i32 > self.next() {
            return IO;
        }
        // Pack short reads too. No per-read allocation when a lower driver
        // returns one byte at a time.
        while !bytes.is_empty() {
            if self.chunks.back().is_none_or(|b| b.len() == CHUNK) {
                let mut chunk = Vec::new();
                let len = (self.source.size - self.offset).min(CHUNK as u64) as usize;
                if chunk.try_reserve_exact(len).is_err() || self.chunks.try_reserve(1).is_err() {
                    return -12;
                }
                self.chunks.push_back(chunk);
            }
            let tail = self.chunks.back_mut().unwrap();
            let n = bytes.len().min(CHUNK - tail.len());
            tail.extend_from_slice(&bytes[..n]);
            bytes = &bytes[n..];
            self.offset += n as u64;
        }
        0
    }

    fn seal(&mut self, now: Source, attached: bool, promoted: bool) -> i32 {
        if !matches!(self.phase, Phase::Reading) {
            return IO;
        }
        self.phase = Phase::Aborted;
        if promoted {
            return 1;
        } // Another copy-up won. Use its backing.
        if !attached || self.source.entry != now.entry || self.source.parent != now.parent {
            return NOENT;
        }
        if self.source != now {
            return AGAIN;
        }
        if self.offset != self.source.size {
            return IO;
        }
        self.phase = Phase::Writing;
        self.offset = 0;
        0
    }
}

#[no_mangle]
pub extern "C" fn fk_overlay_copy_new(source: &Source) -> *mut CopyUp {
    Box::into_raw(Box::new(CopyUp::new(*source)))
}

/// # Safety
/// Release a live handle exactly once after its last call.
#[no_mangle]
pub unsafe extern "C" fn fk_overlay_copy_free(copy: *mut CopyUp) {
    drop(unsafe { Box::from_raw(copy) });
}

#[no_mangle]
pub extern "C" fn fk_overlay_copy_next(copy: &CopyUp, offset: &mut i64) -> i32 {
    *offset = copy.offset as i64;
    copy.next()
}

/// # Safety
/// On success the source span remains readable during this call.
#[no_mangle]
pub unsafe extern "C" fn fk_overlay_copy_append(
    copy: &mut CopyUp,
    data: *const u8,
    count: i32,
) -> i32 {
    if count < 0 {
        return count;
    }
    if count == 0 || count > copy.next() || data.is_null() {
        return IO;
    }
    copy.append(unsafe { std::slice::from_raw_parts(data, count as usize) })
}

#[no_mangle]
pub extern "C" fn fk_overlay_copy_seal(
    copy: &mut CopyUp,
    now: &Source,
    attached: i32,
    promoted: i32,
) -> i32 {
    copy.seal(*now, attached != 0, promoted != 0)
}

/// # Safety
/// The caller supplies a writable scratch buffer of capacity bytes.
#[no_mangle]
pub unsafe extern "C" fn fk_overlay_copy_take(
    copy: &mut CopyUp,
    data: *mut u8,
    capacity: i32,
    offset: &mut i64,
) -> i32 {
    if !matches!(copy.phase, Phase::Writing) {
        return IO;
    }
    *offset = copy.offset as i64;
    let Some(chunk) = copy.chunks.front() else {
        return if copy.offset == copy.source.size {
            0
        } else {
            IO
        };
    };
    let n = chunk.len() as i32;
    if data.is_null() || n > capacity {
        return IO;
    }
    unsafe { std::ptr::copy_nonoverlapping(chunk.as_ptr(), data, n as usize) };
    copy.offset += n as u64;
    copy.chunks.pop_front();
    n
}

// Keep in sync with NativeOverlayCopy.Action. The adapter only executes
// the selected operation, under the namespace gate.
#[no_mangle]
pub extern "C" fn fk_overlay_copy_action(kind: i32, existing: i32, staged: i32) -> i32 {
    if existing != 0 {
        return if existing == kind && staged == 0 {
            1
        } else {
            -17
        };
    }
    match kind {
        0x4000 => 2,                            // directory
        0xa000 => 3,                            // symlink
        0x1000 | 0x2000 | 0x6000 | 0xc000 => 4, // mknod
        0x8000 => 5,                            // regular file
        _ => -22,
    }
}

#[no_mangle]
pub extern "C" fn fk_overlay_copy_written(expected: i32, result: i32) -> i32 {
    if result < 0 {
        result
    } else if result != expected {
        IO
    } else {
        0
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn source(size: u64) -> Source {
        Source {
            lower: 42,
            parent: 1,
            entry: 2,
            version: 3,
            size,
        }
    }
    #[test]
    fn short_reads_drain_once_in_order() {
        let key = source(CHUNK as u64 + 2);
        let mut c = CopyUp::new(key);
        assert_eq!(c.append(&[1; CHUNK - 1]), 0);
        assert_eq!(c.next(), 3);
        assert_eq!(c.append(&[2, 3, 4]), 0);
        let mut out = [0; CHUNK];
        let mut offset = -1;
        let take = |c: &mut CopyUp, out: &mut [u8], offset: &mut i64| unsafe {
            fk_overlay_copy_take(c, out.as_mut_ptr(), out.len() as i32, offset)
        };
        assert_eq!(take(&mut c, &mut out, &mut offset), IO);
        assert_eq!(c.seal(key, true, false), 0);
        assert_eq!(c.append(&[1]), IO);
        assert_eq!(take(&mut c, &mut out, &mut offset), CHUNK as i32);
        assert_eq!((offset, out[0], out[CHUNK - 1]), (0, 1, 2));
        assert_eq!(take(&mut c, &mut out, &mut offset), 2);
        assert_eq!(offset, CHUNK as i64);
        assert_eq!(&out[..2], &[3, 4]);
        assert_eq!(take(&mut c, &mut out, &mut offset), 0);
    }
    #[test]
    fn revalidate_source_and_discard_losers() {
        let key = source(0);
        for stale in [
            Source { lower: 9, ..key },
            Source { version: 4, ..key },
            source(1),
        ] {
            assert_eq!(CopyUp::new(key).seal(stale, true, false), AGAIN);
        }
        for stale in [Source { entry: 3, ..key }, Source { parent: 4, ..key }] {
            assert_eq!(CopyUp::new(key).seal(stale, true, false), NOENT);
        }
        assert_eq!(CopyUp::new(key).seal(key, false, false), NOENT);
        assert_eq!(CopyUp::new(key).seal(key, false, true), 1);
        assert_eq!(CopyUp::new(key).seal(key, true, false), 0);
    }
    #[test]
    fn no_publication_on_truncated_reads_or_short_writes() {
        let key = source(2);
        let mut c = CopyUp::new(key);
        assert_eq!(c.append(&[]), IO);
        assert_eq!(c.append(&[1; 3]), IO);
        assert_eq!(c.append(&[1]), 0);
        assert_eq!(c.seal(key, true, false), IO);
        assert_eq!(fk_overlay_copy_written(8, 4), IO);
        assert_eq!(fk_overlay_copy_written(8, -28), -28);
        assert_eq!(fk_overlay_copy_action(0x8000, 0x8000, 1), -17);
        assert_eq!(fk_overlay_copy_action(0x4000, 0x4000, 0), 1);
        assert_eq!(fk_overlay_copy_action(0x8000, 0x4000, 0), -17);
    }
}
