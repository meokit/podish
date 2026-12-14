//! The same native time sources as the Browser runtime's Stopwatch and UtcNow.
//! No managed code or scheduler callback on a worker.
use super::{user::GuestAccess, BrowserKernel, DeferredReason};

#[cfg(target_arch = "wasm32")]
fn host_ns(realtime: bool) -> Option<i64> {
    unsafe extern "C" {
        fn SystemNative_GetTimestamp() -> i64;
        fn SystemNative_GetSystemTimeAsTicks() -> i64;
    }
    // SAFETY: stateless System.Native queries, with no arguments or borrowed data.
    unsafe {
        if realtime {
            SystemNative_GetSystemTimeAsTicks().checked_mul(100)
        } else {
            Some(SystemNative_GetTimestamp())
        }
    }
}

#[cfg(not(target_arch = "wasm32"))]
fn host_ns(_: bool) -> Option<i64> {
    None
}

pub(super) fn dispatch(
    context: &BrowserKernel,
    x: &[u64; 9],
    guest: &mut impl GuestAccess,
) -> Result<i64, DeferredReason> {
    query(context, x, guest, host_ns)
}

fn query(
    context: &BrowserKernel,
    x: &[u64; 9],
    guest: &mut impl GuestAccess,
    now: impl FnOnce(bool) -> Option<i64>,
) -> Result<i64, DeferredReason> {
    let (address, realtime, divisor) = match x[8] as u32 {
        113 => match x[0] as i32 {
            0 | 5 | 11 => (x[1], true, 1),
            1 | 4 | 6 | 7 => (x[1], false, 1),
            // CPU accounting and unsupported clock IDs stay with the owner.
            _ => return Err(DeferredReason::Arguments),
        },
        // A non-null timezone would require a second independently faultable write.
        169 if x[1] == 0 && x[0] == 0 => return Ok(0),
        169 if x[1] == 0 => (x[0], true, 1000),
        _ => return Err(DeferredReason::Arguments),
    };
    let mut ns = now(realtime).ok_or(DeferredReason::Arguments)?;
    if !realtime {
        ns = ns
            .checked_sub(context.monotonic_origin_ns)
            .ok_or(DeferredReason::Arguments)?;
    }
    if ns < 0 {
        return Err(DeferredReason::Arguments);
    }
    let mut pair = [0; 16];
    pair[..8].copy_from_slice(&(ns / 1_000_000_000).to_le_bytes());
    pair[8..].copy_from_slice(&(ns % 1_000_000_000 / divisor).to_le_bytes());
    guest.store(address, &pair, 0)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[derive(Default)]
    struct Output(Vec<u8>);

    impl GuestAccess for Output {
        fn write(&mut self, address: u64, data: &[u8]) -> bool {
            if address != 0x1_0000_0100 {
                return false;
            }
            self.0.extend_from_slice(data);
            true
        }
    }

    #[test]
    fn guest_origin_applies_only_to_monotonic_clocks() {
        let ctx = BrowserKernel {
            monotonic_origin_ns: 1_000_000_001,
            ..Default::default()
        };
        for (nr, clock, seconds, fraction) in [
            (113, 1, 3i64, 123_456_699i64),
            (113, 7, 3, 123_456_699),
            (113, 0, 4, 123_456_700),
            (169, 0, 4, 123_456),
        ] {
            let mut x = [0; 9];
            x[8] = nr;
            x[0] = clock;
            x[usize::from(nr == 113)] = 0x1_0000_0100;
            let mut out = Output::default();
            assert_eq!(query(&ctx, &x, &mut out, |_| Some(4_123_456_700)), Ok(0));
            assert_eq!(
                out.0,
                [seconds.to_le_bytes(), fraction.to_le_bytes()].concat()
            );
        }
    }

    #[test]
    fn unsupported_or_unsafe_results_do_not_write() {
        let mut out = Output::default();
        let ctx = BrowserKernel {
            monotonic_origin_ns: 42,
            ..Default::default()
        };
        for (nr, arg, ptr) in [
            (113, 2, 0x1_0000_0100),
            (169, 0x1_0000_0100, 1),
            (113, 1, 0x1_0000_0100),
            (113, 0, 1),
        ] {
            let mut x = [0; 9];
            x[8] = nr;
            x[0] = arg;
            x[1] = ptr;
            assert!(query(&ctx, &x, &mut out, |_| Some(41)).is_err());
            assert!(out.0.is_empty());
        }
    }
}
