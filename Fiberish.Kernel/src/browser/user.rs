//! Read-only AArch64 queries on one admitted task. An unhandled request is
//! replayed by the owner, so a direct query may commit at most one guest copy.
use super::{BrowserKernel, DeferredReason};

const EINVAL: i64 = -22;
const SCHED_FIFO: i32 = 1;
const SCHED_RR: i32 = 2;
const RESET_ON_FORK: i32 = 0x4000_0000;

pub(super) trait GuestAccess {
    /// Commit the complete range, or return false without touching guest bytes.
    /// Page faults, COW and JIT invalidations must go through the owner.
    fn write(&mut self, address: u64, data: &[u8]) -> bool;

    fn store(&mut self, address: u64, data: &[u8], value: i64) -> Result<i64, DeferredReason> {
        self.write(address, data)
            .then_some(value)
            .ok_or(DeferredReason::Output)
    }
}

pub(super) struct WritablePage(pub(super) u64);

impl WritablePage {
    fn contains(&self, address: u64, len: usize) -> bool {
        const PAGE: u64 = 4096;
        self.0 != 0
            && self.0.is_multiple_of(PAGE)
            && len != 0
            && address >= self.0
            && address
                .checked_add(len as u64)
                .is_some_and(|end| end - self.0 <= PAGE)
    }
}

impl GuestAccess for WritablePage {
    fn write(&mut self, address: u64, data: &[u8]) -> bool {
        if !self.contains(address, data.len()) {
            return false;
        }
        #[cfg(target_arch = "wasm32")]
        {
            unsafe extern "C" {
                fn fk_browser_write(address: u64, data: *const u8, size: usize) -> i32;
            }
            // SAFETY: the active CPU lane checks the final translation and
            // borrows the bytes for this synchronous copy only.
            unsafe { fk_browser_write(address, data.as_ptr(), data.len()) == 1 }
        }
        // No active Browser lane in the host-side dispatcher tests.
        #[cfg(not(target_arch = "wasm32"))]
        false
    }
}

fn timespec(guest: &mut impl GuestAccess, address: u64, nanos: u64) -> Result<i64, DeferredReason> {
    let mut buf = [0; 16];
    buf[8..].copy_from_slice(&nanos.to_le_bytes());
    guest.store(address, &buf, 0)
}

// Match SyscallHandlers.AArch64 and SyscallHandlers.Scheduling. These calls
// have zero argument-size masks. Scalar arguments are narrowed to 32 bits,
// while user addresses retain the entire register.
pub(super) fn dispatch(
    context: &BrowserKernel,
    x: &[u64; 9],
    guest: &mut impl GuestAccess,
) -> Result<i64, DeferredReason> {
    let nr = x[8] as u32;
    let arg = x[0] as i32;
    let current = |tid: i32| tid == 0 || tid == context.tid;
    let policy = context.policy & !RESET_ON_FORK;
    match nr {
        114 => match arg {
            // clock_getres. CPU clock precision depends on the managed clock.
            2 | 3 => Err(DeferredReason::Arguments),
            0 | 1 | 4..=9 | 11 if x[1] == 0 => Ok(0),
            0 | 1 | 4..=9 | 11 => timespec(guest, x[1], 1_000_000),
            _ => Ok(EINVAL),
        },
        120 | 121 | 127 | 275 if arg < 0 => Ok(EINVAL),
        120 if current(arg) => Ok(context.policy.into()), // sched_getscheduler
        121 if current(arg) => {
            // sched_getparam
            if x[1] == 0 {
                return Ok(EINVAL);
            }
            guest.store(x[1], &context.rt_priority.to_le_bytes(), 0)
        }
        123 if current(arg) => {
            // sched_getaffinity
            let size = x[1] as u32;
            if size < 8 || !size.is_multiple_of(8) {
                return Ok(EINVAL);
            }
            guest.store(x[2], &context.allowed_cpus.to_le_bytes(), 8)
        }
        125 | 126 => match arg {
            // sched_get_priority_max, sched_get_priority_min
            SCHED_FIFO | SCHED_RR => Ok(if nr == 125 { 99 } else { 1 }),
            0 | 3 | 5 | 6 => Ok(0),
            _ => Ok(EINVAL),
        },
        127 if current(arg) => {
            // sched_rr_get_interval
            timespec(
                guest,
                x[1],
                if policy == SCHED_RR { 100_000_000 } else { 0 },
            )
        }
        141 if arg == 0 && current(x[1] as i32) => Ok(20 - i64::from(context.nice)), // getpriority
        168 => match (x[0], x[1]) {
            // getcpu. Two output pointers can alias or fault independently.
            (0, 0) => Ok(0),
            (cpu, 0) => guest.store(cpu, &context.cpu.to_le_bytes(), 0),
            (0, node) => guest.store(node, &[0; 4], 0),
            _ => Err(DeferredReason::Arguments),
        },
        275 if current(arg) => {
            // sched_getattr
            let size = x[2] as u32;
            if x[1] == 0 || x[3] as u32 != 0 || !(48..=4096).contains(&size) {
                return Ok(EINVAL);
            }
            let len = size.min(56);
            let mut buf = [0; 56];
            buf[..4].copy_from_slice(&len.to_le_bytes());
            buf[4..8].copy_from_slice(&policy.to_le_bytes());
            buf[8] = u8::from(context.policy & RESET_ON_FORK != 0);
            if !matches!(policy, SCHED_FIFO | SCHED_RR) {
                buf[16..20].copy_from_slice(&context.nice.to_le_bytes());
            }
            buf[20..24].copy_from_slice(&context.rt_priority.to_le_bytes());
            guest.store(x[1], &buf[..len as usize], 0)
        }
        120 | 121 | 123 | 127 | 141 | 275 => Err(DeferredReason::Arguments),
        _ => Err(DeferredReason::Unhandled),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const PTR: u64 = 0x1_0000_0100;

    #[test]
    fn only_ranges_wholly_within_the_admitted_page_can_reach_the_cpu() {
        let page = WritablePage(0x1_0000_0000);
        assert!(page.contains(page.0, 4096));
        assert!(page.contains(page.0 + 4092, 4));
        assert!(!page.contains(page.0 - 1, 4));
        assert!(!page.contains(page.0 + 4093, 4));
        assert!(!page.contains(page.0 + 4096, 1));
        assert!(!page.contains(page.0, 0));
        assert!(!page.contains(u64::MAX, 16));
        assert!(!WritablePage(0).contains(4, 4));
        assert!(!WritablePage(PTR).contains(PTR, 8));
    }

    #[derive(Default)]
    struct Output(Option<Vec<u8>>);

    impl GuestAccess for Output {
        fn write(&mut self, address: u64, data: &[u8]) -> bool {
            if address != PTR {
                return false;
            }
            assert!(self.0.replace(data.to_vec()).is_none());
            true
        }
    }

    fn query(nr: u64, args: [u64; 4]) -> (Option<i64>, Option<Vec<u8>>) {
        let context = BrowserKernel {
            tid: 42,
            policy: SCHED_RR | RESET_ON_FORK,
            rt_priority: 19,
            nice: -5,
            cpu: 3,
            allowed_cpus: 0x1000_0000_0000_0008,
            ..Default::default()
        };
        let mut x = [0; 9];
        x[8] = nr;
        x[..4].copy_from_slice(&args);
        let mut output = Output::default();
        (dispatch(&context, &x, &mut output).ok(), output.0)
    }

    #[test]
    fn self_queries_narrow_scalars_and_keep_full_width_pointers() {
        assert_eq!(query(120, [0; 4]), (Some(0x4000_0002), None));
        assert_eq!(
            query(121, [0x1_0000_002a, PTR, 0, 0]),
            (Some(0), Some(vec![19, 0, 0, 0]))
        );
        assert_eq!(
            query(123, [42, 0x1_0000_0080, PTR, 0]),
            (Some(8), Some(vec![8, 0, 0, 0, 0, 0, 0, 16]))
        );
        assert_eq!(query(125, [1, 0, 0, 0]), (Some(99), None));
        assert_eq!(query(126, [2, 0, 0, 0]), (Some(1), None));
        assert_eq!(query(141, [0, 42, 0, 0]), (Some(25), None));
        assert_eq!(
            query(168, [PTR, 0, 1, 0]),
            (Some(0), Some(vec![3, 0, 0, 0]))
        );
        assert_eq!(query(168, [0, PTR, 1, 0]), (Some(0), Some(vec![0; 4])));
    }

    #[test]
    fn extended_attr_output_is_bounded_and_separates_reset_from_policy() {
        for size in [48u64, 50, 56, 4096] {
            let (rc, bytes) = query(275, [0, PTR, size, 0]);
            let mut expected = vec![0; size.min(56) as usize];
            expected[0] = size.min(56) as u8;
            expected[4] = 2;
            expected[8] = 1;
            expected[20] = 19;
            assert_eq!((rc, bytes), (Some(0), Some(expected)));
        }
    }

    #[test]
    fn resolution_and_rr_interval_use_aarch64_timespec() {
        assert_eq!(query(114, [11, 0, 0, 0]), (Some(0), None));
        for (nr, id, nanos) in [(114, 8, 1_000_000u64), (127, 42, 100_000_000)] {
            let mut expected = vec![0; 8];
            expected.extend_from_slice(&nanos.to_le_bytes());
            assert_eq!(query(nr, [id, PTR, 0, 0]), (Some(0), Some(expected)));
        }
    }

    #[test]
    fn invalid_arguments_and_owner_fallback_are_distinct() {
        for (nr, args) in [
            (114, [10, PTR, 0, 0]),
            (120, [u64::MAX, 0, 0, 0]),
            (121, [0; 4]),
            (123, [0, 12, PTR, 0]),
            (125, [4, 0, 0, 0]),
            (275, [42, PTR, 47, 0]),
            (275, [42, PTR, 56, 1]),
        ] {
            assert_eq!(query(nr, args), (Some(EINVAL), None));
        }
        for (nr, args) in [
            (114, [2, PTR, 0, 0]),
            (120, [43, 0, 0, 0]),
            (121, [42, PTR + 1, 0, 0]),
            (123, [43, 8, PTR, 0]),
            (141, [1, 42, 0, 0]),
            (168, [PTR, PTR + 1, 0, 0]),
        ] {
            assert_eq!(query(nr, args), (None, None));
        }
    }
}
