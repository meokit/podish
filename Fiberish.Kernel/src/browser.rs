//! Per-lane values borrowed from the scheduler for one synchronous Wasm round.
//! No managed references or persistent guest pointers cross the worker boundary.
// The Browser build omits the native scheduler. Match ARM_KERNEL_* in kernel_abi.g.h.
const FALLBACK: i32 = 0;
const RETURN: i32 = 1;

mod clock;
mod user;

#[repr(C)]
#[derive(Default)]
pub struct BrowserKernel {
    pub enabled: u32,
    pub tgid: i32,
    pub ppid: i32,
    pub uid: i32,
    pub euid: i32,
    pub gid: i32,
    pub egid: i32,
    pub tid: i32,
    pub last_pc: u64,
    pub identities: u32,
    pub fallbacks: u32,
    pub policy: i32,
    pub rt_priority: i32,
    pub allowed_cpus: u64,
    pub nice: i32,
    pub cpu: u32,
    pub queries: u32,
    pub clocks: u32,
    pub monotonic_origin_ns: i64,
    pub writable_page: u64,
}

impl BrowserKernel {
    // As in AArch64_ReadSyscall, Linux syscall numbers use the low 32 bits
    // of X8. Identity syscalls do not inspect any argument registers.
    fn identity(&self, nr: u32) -> Option<i32> {
        match nr {
            172 => Some(self.tgid),
            173 => Some(self.ppid),
            174 => Some(self.uid),
            175 => Some(self.euid),
            176 => Some(self.gid),
            177 => Some(self.egid),
            178 => Some(self.tid),
            _ => None,
        }
    }
}

/// Dispatch one AArch64 SVC. Only successful calls commit the advanced PC
/// and output value. Fallback leaves the original SVC for the scheduler.
///
/// # Safety
/// The CPU lends a live lane context, nine readable registers X0..X8
/// and a separate writable result slot for the duration of the call.
#[no_mangle]
pub unsafe extern "C" fn fk_browser_svc(
    context: &mut BrowserKernel,
    pc_after: u64,
    x: &[u64; 9],
    result: *mut u64,
) -> i32 {
    if context.enabled == 0 {
        return FALLBACK;
    }
    let mut guest = user::WritablePage(context.writable_page);
    let value = if let Some(id) = context.identity(x[8] as u32) {
        context.identities = context.identities.saturating_add(1);
        i64::from(id)
    } else if let Some(time) = clock::dispatch(context, x, &mut guest) {
        context.clocks = context.clocks.saturating_add(1);
        time
    } else if let Some(query) = user::dispatch(context, x, &mut guest) {
        context.queries = context.queries.saturating_add(1);
        query
    } else {
        context.fallbacks = context.fallbacks.saturating_add(1);
        return FALLBACK;
    };
    context.last_pc = pc_after;
    // C# StoreSyscallResult widens signed int to long before writing X0.
    unsafe { result.write(value as u64) };
    RETURN
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn borrowed_round() {
        assert_eq!(std::mem::offset_of!(BrowserKernel, last_pc), 32);
        assert_eq!(std::mem::offset_of!(BrowserKernel, writable_page), 88);
        assert_eq!(std::mem::size_of::<BrowserKernel>(), 96);
    }

    #[test]
    fn each_identity_uses_the_admitted_lane_and_advances_last_pc() {
        let mut lane = BrowserKernel {
            enabled: 1,
            tgid: 31,
            ppid: 16,
            uid: 10001,
            euid: 0,
            gid: 10004,
            egid: i32::MIN,
            tid: 32,
            ..Default::default()
        };
        let mut value = u64::MAX;
        for (i, expected) in [31, 16, 10001, 0, 10004, i32::MIN, 32]
            .into_iter()
            .enumerate()
        {
            let mut x = [u64::MAX; 9];
            x[8] = (1 << 32) + 172 + i as u64;
            let pc = 0x1_0000_0004 + i as u64 * 4;
            assert_eq!(
                unsafe { fk_browser_svc(&mut lane, pc, &x, &mut value) },
                RETURN
            );
            assert_eq!(value, expected as u64);
            assert_eq!(lane.last_pc, pc);
            assert_eq!(lane.identities, i as u32 + 1);
            assert_eq!(lane.fallbacks, 0);
        }
    }

    #[test]
    fn queries_and_identity_commit_once_and_failed_copies_defer() {
        let mut lane = BrowserKernel {
            enabled: 1,
            tid: 42,
            policy: 2,
            ..Default::default()
        };
        let mut value = 0;
        for (nr, pc, action, expected) in [
            (178, 4, RETURN, 42),
            (120, 8, RETURN, 2),
            (121, 12, FALLBACK, 2),
        ] {
            let mut x = [0; 9];
            x[1] = 0x1000;
            x[8] = nr;
            assert_eq!(
                unsafe { fk_browser_svc(&mut lane, pc, &x, &mut value) },
                action
            );
            assert_eq!(value, expected);
        }
        assert_eq!(lane.last_pc, 8);
        assert_eq!(
            (lane.identities, lane.queries, lane.clocks, lane.fallbacks),
            (1, 1, 0, 1)
        );
    }

    #[test]
    fn fallback_does_not_commit_a_result_or_replace_the_previous_pc() {
        let mut lane = BrowserKernel {
            last_pc: 0x104,
            identities: 1,
            ..Default::default()
        };
        let mut value = 0xcafe;
        for (enabled, nr, fallbacks) in [(0, 172, 0), (1, 171, 1), (1, 179, 2)] {
            lane.enabled = enabled;
            let mut x = [0; 9];
            x[8] = nr;
            assert_eq!(
                unsafe { fk_browser_svc(&mut lane, 0x108, &x, &mut value) },
                FALLBACK
            );
            assert_eq!(value, 0xcafe);
            assert_eq!(lane.last_pc, 0x104);
            assert_eq!(lane.identities, 1);
            assert_eq!(lane.fallbacks, fallbacks);
        }
    }
}
