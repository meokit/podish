//! Demand paging effects. Each call returns either a terminal FaultResult
//! or one host action. A private copy keeps its source pinned across the
//! single permitted reclaim pass. Never invoke a driver while holding a lock.
use super::*;
const READY: i32 = 0;
const SEGV: i32 = 1;
const BUS: i32 = 2;
const OOM: i32 = 3;
const ZERO: i32 = 4;
const ALLOC: i32 = 5;
const RECLAIM: i32 = 6;
const COPY_UP: i32 = 7;
const LOOKUP: i32 = 8;
const BUFFERED: i32 = 9;
const FILE: i32 = 10;
const RETRY: i32 = 11;
const COW: i32 = 12;
const CONFLICT: i32 = 13;

#[repr(C)]
#[derive(Default)]
pub struct Source {
    relative: i64,
    absolute: i64,
    available: i64,
    index: u32,
    write: i32,
    file: i32,
    overlay: i32,
    zero: i32,
    valid_zero: i32,
    mapping: i32,
    cold: i32,
    host_smp: i32,
    executable: i32,
    length: i32,
}

#[no_mangle]
pub extern "C" fn fk_area_source(area: &Range, s: &mut Source, action: i32, ok: i32) -> i32 {
    match action {
        0 if s.file != 0 => {
            if s.relative < 0 || s.relative >= s.available {
                return BUS;
            }
            s.length = (s.available - s.relative).min(PAGE as i64) as i32;
            if s.write != 0 && s.overlay != 0 {
                COPY_UP
            } else {
                LOOKUP
            }
        }
        0 if s.mapping == 0 => SEGV,
        0 if s.zero != 0 => match s.valid_zero {
            -1 => CONFLICT,
            1 => ZERO,
            _ => SEGV,
        },
        0 => ALLOC,
        ZERO | RETRY => {
            if ok != 0 {
                READY
            } else {
                OOM
            }
        }
        COW | ALLOC => {
            if ok != 0 {
                READY
            } else {
                RECLAIM
            }
        }
        RECLAIM => {
            if ok != 0 {
                RETRY
            } else {
                OOM
            }
        }
        COPY_UP => {
            if ok != 0 {
                LOOKUP
            } else {
                SEGV
            }
        }
        LOOKUP => {
            if ok == 0 {
                return SEGV;
            }
            if s.cold != 0 {
                return BUS;
            }
            if s.mapping == 0 {
                return SEGV;
            }
            if s.write == 0
                && s.host_smp != 0
                && s.executable != 0
                && area.field(FLAGS) & PRIVATE != 0
                && area.field(PERMS) & WRITE == 0
                && s.absolute == i64::from(s.index) * PAGE as i64
            {
                BUFFERED
            } else {
                FILE
            }
        }
        BUFFERED if ok == 0 => FILE,
        BUFFERED | FILE if ok != 0 => READY,
        _ => SEGV,
    }
}

// Copy only after the source pin and destination allocation are live. Zero
// the ELF tail in the private page before the guest can observe the bytes.
/// # Safety
/// The source and destination are distinct retained guest pages of PAGE bytes.
#[no_mangle]
pub unsafe extern "C" fn fk_area_copy_page(
    area: &Range,
    page: u64,
    src: *const u8,
    dst: *mut u8,
    synthetic: i32,
) {
    unsafe { std::ptr::copy_nonoverlapping(src, dst, PAGE as usize) };
    if synthetic == 0 {
        return;
    }
    let start = area.field(ZERO_START).max(page);
    let end = area.field(ZERO_END).min(page.saturating_add(PAGE));
    if end > start {
        unsafe {
            dst.add((start - page) as usize)
                .write_bytes(0, (end - start) as usize)
        };
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn fault_reclaim_only_retries_once_and_cold_driver_never_blocks() {
        let a = Range::default();
        let mut s = Source {
            mapping: 1,
            ..Default::default()
        };
        assert_eq!(fk_area_source(&a, &mut s, 0, 0), ALLOC);
        assert_eq!(fk_area_source(&a, &mut s, COW, 0), RECLAIM);
        assert_eq!(fk_area_source(&a, &mut s, RECLAIM, 1), RETRY);
        assert_eq!(fk_area_source(&a, &mut s, RETRY, 0), OOM);
        s.file = 1;
        s.write = 1;
        s.overlay = 1;
        assert_eq!(fk_area_source(&a, &mut s, 0, 0), BUS);
        s.available = 15;
        assert_eq!(fk_area_source(&a, &mut s, 0, 0), COPY_UP);
        assert_eq!(s.length, 15);
        assert_eq!(fk_area_source(&a, &mut s, COPY_UP, 1), LOOKUP);
        s.cold = 1;
        assert_eq!(fk_area_source(&a, &mut s, LOOKUP, 1), BUS);
    }

    #[test]
    fn private_copy_clears_only_synthetic_bytes() {
        let a = Range::default();
        fk_area_set(&a, ZERO_START as u32, PAGE + 3);
        fk_area_set(&a, ZERO_END as u32, PAGE + 5);
        let src = [0x55; PAGE as usize];
        let mut dst = [0; PAGE as usize];
        unsafe { fk_area_copy_page(&a, PAGE, src.as_ptr(), dst.as_mut_ptr(), 1) };
        assert_eq!(&dst[..6], &[0x55, 0x55, 0x55, 0, 0, 0x55]);
        assert_eq!(src[3], 0x55);
    }
}
