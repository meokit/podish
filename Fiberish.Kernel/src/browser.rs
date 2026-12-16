//! Per-lane values borrowed from the scheduler for one synchronous Wasm round.
//! No managed references or persistent guest pointers cross the worker boundary.
use crate::fd;
use crate::futex::Table;
use crate::vcpu::{dispatch_futex, Round, FALLBACK, FUTEX, PARK, RETURN, WAKE_PRIVATE};

mod clock;
mod pread;
mod user;

// Zero means no deferred SVC in this lane. The first fallback ends the
// slice, so the owner needs just one number/reason pair per lane.
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
#[repr(u32)]
enum DeferredReason {
    Disabled = 1,
    Output = 2,
    Futex = 3,
    Descriptor = 4,
    ReadSource = 5,
    Arguments = 6,
    Unhandled = 7,
}

const PROFILE_SLOTS: usize = 512;
const DUP: u32 = 23;
const FCNTL: u32 = 25;
const CLOSE: u32 = 57;

pub(crate) fn accumulate_work(current: u32, delta: u32) -> u32 {
    current.saturating_add(delta)
}

#[cfg(test)]
mod accounting_tests {
    use super::accumulate_work;

    #[test]
    fn work_accounting_accumulates_and_saturates() {
        assert_eq!(accumulate_work(0, 3), 3);
        assert_eq!(accumulate_work(3, 4), 7);
        assert_eq!(accumulate_work(u32::MAX - 1, 4), u32::MAX);
    }
}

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
    pub futex_table: u64,
    pub owner: u64,
    pub user_limit: u64,
    pub address: u64,
    pub ticket: u64,
    pub mask: u32,
    pub created: i32,
    pub woken: i32,
    pub futexes: u32,
    pub fd_table: u64,
    pub fd_calls: u32,
    pub reads: u32,
    pub nofile: u64,
    pub fd_hint: i32,
    pub dups: u32,
    pub closes: u32,
    pub preads: u32,
    pub cross_closes: u32,
    pub page_reads: u32,
    pub deferred_nr: u32,
    pub deferred_reason: u32,
    pub profile_counts: u64,
}

impl BrowserKernel {
    fn defer(&mut self, nr: u32, reason: DeferredReason) -> i32 {
        self.deferred_nr = nr;
        self.deferred_reason = reason as u32;
        // Preserve the existing count of fallbacks on admitted lanes.
        if self.enabled != 0 {
            self.fallbacks = self.fallbacks.saturating_add(1);
        }
        FALLBACK
    }

    // A leased lane has enabled == 0 and only the verified round tuple,
    // positive tid, and no other borrowed capability.
    fn leased_wake_authority(&self) -> bool {
        self.tid > 0
            && self.futex_table != 0
            && self.owner != 0
            && self.user_limit != 0
            && self.writable_page == 0
            && self.fd_table == 0
            && self.nofile == 0
            && self.profile_counts == 0
    }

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

    // Like SysFcntl64, narrow fd, cmd and the minimum fd to their low 32 bits.
    unsafe fn descriptor(&mut self, x: &[u64; 9]) -> Option<i32> {
        const F_DUPFD: u32 = 0;
        const F_GETFD: u32 = 1;
        const F_SETFD: u32 = 2;
        const F_DUPFD_CLOEXEC: u32 = 1030;
        let nr = x[8] as u32;
        let ptr = usize::try_from(self.fd_table).ok()? as *const fd::Table;
        // SAFETY: the owner excludes structural changes until the join.
        let table = unsafe { ptr.as_ref()? };
        let fd = x[0] as i32;
        let cmd = x[1] as u32;
        let (result, count) = match (nr, cmd) {
            (FCNTL, F_GETFD | F_SETFD) => {
                let set = (cmd == F_SETFD).then_some(x[2] & 1 != 0);
                (table.browser_flags(fd, set), &mut self.fd_calls)
            }
            (DUP, _) | (FCNTL, F_DUPFD | F_DUPFD_CLOEXEC) => {
                let min = if nr == DUP { 0 } else { x[2] as i32 };
                let cloexec = nr == FCNTL && cmd == F_DUPFD_CLOEXEC;
                let value = table.browser_dup(fd, min, self.nofile, cloexec, &mut self.fd_hint)?;
                (value, &mut self.dups)
            }
            (CLOSE, _) => {
                if table.browser_close(fd)? {
                    self.cross_closes = self.cross_closes.saturating_add(1);
                }
                (0, &mut self.closes)
            }
            _ => return None,
        };
        *count = count.saturating_add(1);
        Some(result)
    }
}

fn read_word(address: u64, word: *mut u32) -> bool {
    #[cfg(target_arch = "wasm32")]
    {
        unsafe extern "C" {
            fn fk_browser_word(address: u64, word: *mut u32) -> i32;
        }
        // SAFETY: dispatch_futex supplies a local word for a synchronous
        // read, or null for a no-fault readability probe.
        unsafe { fk_browser_word(address, word) != 0 }
    }
    #[cfg(not(target_arch = "wasm32"))]
    {
        let _ = (address, word);
        false
    }
}

/// Dispatch one AArch64 SVC. Fallback leaves the original SVC for the
/// scheduler. A parked WAIT also preserves X0 for owner-side restart.
///
/// # Safety
/// The CPU lends a live lane context, nine readable registers X0..X8
/// and a separate writable result slot for the duration of the call.
/// A nonzero futex_table must be a borrowed live Table from fk_futex_new
/// retained by the submitting scheduler until all lanes join.
/// A nonzero fd_table must likewise be a live descriptor table borrowed
/// under the owning SharedFdTable gate until every lane has returned.
/// Nonzero read grants must point at pinned, initialized bytes that stay
/// immutable and unmapped in the guest for the entire round.
/// Each attached description must stay alive through the same join.
/// A nonzero profile_counts points to 512 initialized u64 counters that
/// the owner lends exclusively to this lane for the synchronous call.
/// This array must not alias the context, registers, result or guest memory.
/// For enabled == 0, only exact FUTEX_WAKE_PRIVATE may run, with tid > 0, a
/// nonzero owned (futex_table, owner, user_limit) tuple matching the primary
/// snapshot at round begin, and zero writable_page, fd_table, nofile and
/// profile_counts. The caller verifies the owned leased candidate; round
/// admission guards both primary and candidate in the scheduler snapshot.
#[no_mangle]
pub unsafe extern "C" fn fk_browser_svc(
    context: &mut BrowserKernel,
    pc_after: u64,
    x: &[u64; 9],
    result: *mut u64,
) -> i32 {
    // SAFETY: forward the CPU's synchronous table and result borrows.
    unsafe { enter(context, pc_after, x, result, read_word) }
}

unsafe fn enter(
    context: &mut BrowserKernel,
    pc_after: u64,
    x: &[u64; 9],
    result: *mut u64,
    read: impl FnOnce(u64, *mut u32) -> bool,
) -> i32 {
    let action = unsafe { dispatch(context, pc_after, x, result, read) };
    if context.profile_counts != 0 && action != FALLBACK {
        let nr = x[8] as u32 as usize;
        if nr < PROFILE_SLOTS {
            // SAFETY: this lane exclusively owns the borrowed counters.
            let counts = context.profile_counts as *mut u64;
            let count = unsafe { &mut *counts.add(nr) };
            *count = count.saturating_add(1);
        }
    }
    action
}

unsafe fn dispatch(
    context: &mut BrowserKernel,
    pc_after: u64,
    x: &[u64; 9],
    result: *mut u64,
    read: impl FnOnce(u64, *mut u32) -> bool,
) -> i32 {
    let nr = x[8] as u32;
    if context.enabled == 0 {
        let leased = nr == FUTEX && x[1] as u32 == WAKE_PRIVATE && context.leased_wake_authority();
        if !leased {
            return context.defer(nr, DeferredReason::Disabled);
        }
    }
    if nr == FUTEX {
        let mut round = Round {
            owner: context.owner,
            user_limit: context.user_limit,
            ..Round::default()
        };
        let call = usize::try_from(context.futex_table)
            .ok()
            // SAFETY: the scheduler pins the table across the entire round.
            .and_then(|ptr| unsafe { (ptr as *const Table).as_ref() })
            .and_then(|table| dispatch_futex(table, None, &mut round, x, |word| read(x[0], word)));
        let Some((action, value)) = call else {
            return context.defer(nr, DeferredReason::Futex);
        };
        context.futexes = context.futexes.saturating_add(1);
        context.last_pc = pc_after;
        context.address = round.address;
        context.ticket = round.ticket;
        context.mask = round.mask;
        context.created = round.created;
        context.woken = round.woken;
        if action != PARK {
            unsafe { result.write(value as u64) };
        }
        return action;
    }
    let mut guest = user::WritablePage(context.writable_page);
    let value = if let Some(id) = context.identity(nr) {
        context.identities = context.identities.saturating_add(1);
        i64::from(id)
    } else if matches!(nr, DUP | FCNTL | CLOSE) {
        let Some(value) = (unsafe { context.descriptor(x) }) else {
            return context.defer(nr, DeferredReason::Descriptor);
        };
        i64::from(value)
    } else {
        let (call, count) = match nr {
            pread::READ => (
                unsafe { pread::dispatch(context, x, &mut guest) },
                &mut context.reads,
            ),
            pread::PREAD64 => (
                unsafe { pread::dispatch(context, x, &mut guest) },
                &mut context.preads,
            ),
            113 | 169 => (clock::dispatch(context, x, &mut guest), &mut context.clocks),
            _ => (user::dispatch(context, x, &mut guest), &mut context.queries),
        };
        match call {
            Ok(value) => {
                *count = count.saturating_add(1);
                value
            }
            Err(reason) => return context.defer(nr, reason),
        }
    };
    context.last_pc = pc_after;
    // C# StoreSyscallResult widens signed int to long before writing X0.
    unsafe { result.write(value as u64) };
    RETURN
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::futex::{self, Key};
    use crate::vcpu::WAKE;

    #[test]
    fn borrowed_round() {
        assert_eq!(std::mem::offset_of!(BrowserKernel, last_pc), 32);
        assert_eq!(std::mem::offset_of!(BrowserKernel, writable_page), 88);
        assert_eq!(std::mem::offset_of!(BrowserKernel, futex_table), 96);
        assert_eq!(std::mem::offset_of!(BrowserKernel, fd_table), 152);
        assert_eq!(std::mem::offset_of!(BrowserKernel, reads), 164);
        assert_eq!(std::mem::offset_of!(BrowserKernel, nofile), 168);
        assert_eq!(std::mem::offset_of!(BrowserKernel, fd_hint), 176);
        assert_eq!(std::mem::offset_of!(BrowserKernel, deferred_nr), 200);
        assert_eq!(std::mem::offset_of!(BrowserKernel, deferred_reason), 204);
        assert_eq!(std::mem::offset_of!(BrowserKernel, profile_counts), 208);
        assert_eq!(std::mem::size_of::<BrowserKernel>(), 216);
    }

    #[test]
    fn descriptor_queries_touch_only_the_borrowed_table_and_cloexec_bit() {
        let mut table = fd::Table::default();
        assert_eq!(fd::fk_fd_install(&mut table, 7, 0, 0), 0);
        let mut lane = BrowserKernel {
            enabled: 1,
            ..Default::default()
        };
        let mut result = 42;
        let mut x = [0x1_0000_0007, 0x1_0000_0002, u64::MAX, 0, 0, 0, 0, 0, 25];
        assert_eq!(
            unsafe { fk_browser_svc(&mut lane, 4, &x, &mut result) },
            FALLBACK
        );
        assert_eq!(result, 42);
        assert_eq!(fd::fk_fd_flags(&table, 7), 0);
        lane.fd_table = std::ptr::from_ref(&table) as usize as u64;
        for (i, (cmd, arg, expected)) in [
            (0x1_0000_0002, u64::MAX, 0),
            (1, 0, 1),
            (2, 0xffff_fffe, 0),
            (1, 1, 0),
        ]
        .into_iter()
        .enumerate()
        {
            x[1] = cmd;
            x[2] = arg;
            let pc = 8 + 4 * i as u64;
            assert_eq!(
                unsafe { fk_browser_svc(&mut lane, pc, &x, &mut result) },
                RETURN
            );
            assert_eq!((lane.last_pc, result), (pc, expected));
        }
        for (descriptor, cmd) in [(u64::MAX, 1), (8, 2)] {
            x[0] = descriptor;
            x[1] = cmd;
            assert_eq!(
                unsafe { fk_browser_svc(&mut lane, 24, &x, &mut result) },
                RETURN
            );
            assert_eq!(result as i64, -9);
        }
        // An unsupported command must return to C# even on an invalid fd.
        x[1] = 12;
        assert_eq!(
            unsafe { fk_browser_svc(&mut lane, 28, &x, &mut result) },
            FALLBACK
        );
        assert_eq!((lane.last_pc, result as i64), (24, -9));
        assert_eq!((lane.fd_calls, lane.fallbacks), (6, 2));
    }

    #[test]
    fn cold_dup_defers_then_lanes_can_duplicate_and_close_each_others_copies() {
        let mut table = fd::Table::default();
        let root = fd::fk_fd_install(&mut table, 7, 1, 0);
        let lane = |table: &fd::Table| BrowserKernel {
            enabled: 1,
            nofile: 16,
            fd_hint: -1,
            fd_table: std::ptr::from_ref(table) as usize as u64,
            ..Default::default()
        };
        let call = |lane: &mut BrowserKernel, nr, fd, cmd, arg| {
            let x = [fd, cmd, arg, 0, 0, 0, 0, 0, nr];
            let mut value = 99;
            let action = unsafe { fk_browser_svc(lane, 44, &x, &mut value) };
            (action, value as i64)
        };
        let mut cold = lane(&table);
        assert_eq!(call(&mut cold, 23, 7, 0, 0), (FALLBACK, 99));
        assert_eq!((cold.fd_hint, cold.dups, cold.last_pc), (7, 0, 0));
        fd::browser::fk_fd_browser_grant(&mut table, root, 0, 0, 0, 0, 0, 0);
        let mut a = lane(&table);
        let mut b = lane(&table);
        assert_eq!(call(&mut a, 23, 7, 1030, 8), (RETURN, 0));
        assert_eq!(call(&mut b, 25, 0, 1, 0), (RETURN, 0));
        assert_eq!(call(&mut b, 25, 0, 1030, 8), (RETURN, 8));
        assert_eq!(call(&mut a, 25, 8, 1, 0), (RETURN, 1));
        assert_eq!(call(&mut a, 25, 8, 0, 0x1_0000_0008), (RETURN, 9));
        assert_eq!(call(&mut b, 25, 9, 1, 0), (RETURN, 0));
        assert_eq!(call(&mut b, 57, 0, 0, 0), (RETURN, 0));
        assert_eq!(call(&mut a, 57, 8, 0, 0), (RETURN, 0));
        assert_eq!(call(&mut b, 57, 7, 0, 0), (FALLBACK, 99));
        assert_eq!((a.dups, a.fd_calls, a.closes, a.fallbacks), (2, 1, 1, 0));
        assert_eq!((b.dups, b.fd_calls, b.closes, b.fallbacks), (1, 2, 1, 1));
    }

    fn futex_lane(table: &Table) -> BrowserKernel {
        BrowserKernel {
            enabled: 1,
            futex_table: std::ptr::from_ref(table) as usize as u64,
            owner: 42,
            user_limit: 1 << 39,
            ..Default::default()
        }
    }

    fn leased_lane(table: &Table) -> BrowserKernel {
        BrowserKernel {
            tid: 42,
            futex_table: std::ptr::from_ref(table) as usize as u64,
            owner: 42,
            user_limit: 1 << 39,
            ..Default::default()
        }
    }

    fn call(
        lane: &mut BrowserKernel,
        pc: u64,
        x: &[u64; 9],
        read: impl FnOnce(u64, *mut u32) -> bool,
    ) -> (i32, u64) {
        let mut result = 0xfeed;
        let action = unsafe { enter(lane, pc, x, &mut result, read) };
        (action, result)
    }

    fn no_probe(_: u64, _: *mut u32) -> bool {
        panic!("unexpected probe")
    }

    fn probe(expected: u64, ok: bool) -> impl FnOnce(u64, *mut u32) -> bool {
        move |address, word| {
            assert_eq!(address, expected);
            assert!(word.is_null());
            ok
        }
    }

    fn regs(address: u64, nr: u32, op: u32) -> [u64; 9] {
        [address, u64::from(op), 1, 0, 0, 0, 0, 0, u64::from(nr)]
    }

    fn leased_with(table: &Table, mutate: impl FnOnce(&mut BrowserKernel)) -> BrowserKernel {
        let mut lane = leased_lane(table);
        mutate(&mut lane);
        lane
    }

    fn assert_leased_wake(lane: &BrowserKernel, pc: u64, futexes: u32, woken: i32, address: u64) {
        assert_eq!(
            (
                lane.last_pc,
                lane.futexes,
                lane.fallbacks,
                lane.deferred_nr,
                lane.deferred_reason,
                lane.ticket,
                lane.mask,
                lane.created,
                lane.woken,
                lane.address
            ),
            (pc, futexes, 0, 0, 0, 0, 0, 0, woken, address)
        );
    }

    fn direct_wait(waiter: &mut BrowserKernel, address: u64) {
        let x = [address, 128, 7, 0, 0, 0, 0, 0, FUTEX as u64];
        let (action, result) = call(waiter, 0x100, &x, |_, word| {
            unsafe { word.write(7) };
            true
        });
        assert_eq!((action, result), (PARK, 0xfeed));
        assert_ne!(waiter.ticket, 0);
    }

    fn assert_disabled(lane: &mut BrowserKernel, x: &[u64; 9]) {
        assert_eq!(call(lane, 0x200, x, no_probe), (FALLBACK, 0xfeed));
        assert_eq!((lane.last_pc, lane.futexes, lane.fallbacks), (0, 0, 0));
        assert_eq!(
            (lane.deferred_nr, lane.deferred_reason),
            (x[8] as u32, DeferredReason::Disabled as u32)
        );
    }

    #[test]
    fn parked_browser_wait_preserves_x0_and_wake_claims_the_ticket_once() {
        let table = Table::default();
        let mut waiter = futex_lane(&table);
        let mut waker = futex_lane(&table);
        let mut waits = [0u64; PROFILE_SLOTS];
        let mut wakes = [0u64; PROFILE_SLOTS];
        waiter.profile_counts = waits.as_mut_ptr() as usize as u64;
        waker.profile_counts = wakes.as_mut_ptr() as usize as u64;
        let mut x = [0x1_0000_003c, 137, 7, 0, 0, 2, 0, 0, FUTEX as u64];
        let key = Key::private(waiter.owner, x[0]);
        let mut result = 0xfeed;
        let action = unsafe {
            enter(&mut waiter, 0x100, &x, &mut result, |address, word| {
                assert_eq!(address, x[0]);
                word.write(7);
                true
            })
        };
        assert_eq!((action, result), (PARK, 0xfeed));
        assert_eq!((waiter.address, waiter.mask, waiter.created), (x[0], 2, 1));
        assert_ne!(waiter.ticket, 0);
        assert_eq!(futex::fk_futex_count(&table, key), 1);

        x[1] = 138;
        x[2] = 1;
        for (mask, expected) in [(1, RETURN), (2, WAKE)] {
            x[5] = mask;
            let action =
                unsafe { enter(&mut waker, 0x200, &x, &mut result, |_, word| word.is_null()) };
            assert_eq!(action, expected);
            assert_eq!(result, u64::from(expected == WAKE));
        }
        assert_eq!((waker.address, waker.woken, waker.futexes), (x[0], 1, 2));
        // PARK counts once, and both RETURN and WAKE count on the waking lane.
        assert_eq!(waits[FUTEX as usize], 1);
        assert_eq!(wakes[FUTEX as usize], 2);
        assert_eq!(futex::fk_futex_remove(&table, key, waiter.ticket), -1);
        let mut completion = futex::Completion::default();
        for count in [1, 0] {
            assert_eq!(
                unsafe { futex::fk_futex_drain(&table, key, &mut completion, 1) },
                count
            );
        }
    }

    #[test]
    fn leased_wake_completes_one_primary_wait_and_leaves_the_other_ticket() {
        let table = Table::default();
        let address = 0x1_0000_003c;
        let key = Key::private(42, address);
        let mut first = futex_lane(&table);
        let mut second = futex_lane(&table);
        direct_wait(&mut first, address);
        direct_wait(&mut second, address);
        assert_ne!(first.ticket, second.ticket);
        assert_eq!(futex::fk_futex_count(&table, key), 2);

        // Low 32 bits of X1 and X8 select the operation and syscall.
        let mut wake = regs(address, FUTEX, WAKE_PRIVATE);
        wake[1] |= 1u64 << 32;
        wake[8] |= 1u64 << 32;
        let mut lease = leased_lane(&table);
        assert_eq!(
            call(&mut lease, 0x200, &wake, probe(address, true)),
            (WAKE, 1)
        );
        assert_leased_wake(&lease, 0x200, 1, 1, address);
        assert_eq!(futex::fk_futex_count(&table, key), 1);
        assert_eq!(futex::fk_futex_ordinal(&table, key, second.ticket), 0);
        assert_eq!(futex::fk_futex_ordinal(&table, key, first.ticket), -1);
        let mut completion = futex::Completion::default();
        for expected in [1, 0] {
            assert_eq!(
                unsafe { futex::fk_futex_drain(&table, key, &mut completion, 1) },
                expected
            );
        }
        assert_eq!(futex::fk_futex_remove(&table, key, second.ticket), 1);
        assert_eq!(futex::fk_futex_count(&table, key), 0);
    }

    #[test]
    fn leased_wake_reports_no_waiter_and_refuses_failed_probes() {
        let table = Table::default();
        let address = 0x1_0000_0040;
        let key = Key::private(42, address);
        let wake = regs(address, FUTEX, WAKE_PRIVATE);
        let mut lease = leased_lane(&table);
        assert_eq!(
            call(&mut lease, 0x100, &wake, probe(address, true)),
            (RETURN, 0)
        );
        assert_leased_wake(&lease, 0x100, 1, 0, 0);
        assert_eq!(futex::fk_futex_count(&table, key), 0);

        let mut waiter = futex_lane(&table);
        direct_wait(&mut waiter, address);
        assert_eq!(futex::fk_futex_count(&table, key), 1);

        let mut lease = leased_lane(&table);
        assert_eq!(
            call(&mut lease, 0x108, &wake, probe(address, false)),
            (FALLBACK, 0xfeed)
        );
        assert_eq!(
            (
                lease.last_pc,
                lease.futexes,
                lease.fallbacks,
                lease.deferred_nr,
                lease.deferred_reason,
                lease.woken,
                lease.address
            ),
            (0, 0, 0, FUTEX, DeferredReason::Futex as u32, 0, 0)
        );
        assert_eq!(futex::fk_futex_count(&table, key), 1);
        assert_eq!(futex::fk_futex_remove(&table, key, waiter.ticket), 1);

        // Shared futex policy rejects alignment and the user limit without a probe.
        let mut misaligned = wake;
        misaligned[0] = address + 2;
        let mut lease = leased_lane(&table);
        let (action, result) = call(&mut lease, 0x10c, &misaligned, no_probe);
        assert_eq!((action, result as i32), (RETURN, -22));
        assert_eq!((lease.futexes, lease.last_pc), (1, 0x10c));
        let mut out_of_limit = wake;
        out_of_limit[0] = 1 << 39;
        let mut lease = leased_lane(&table);
        assert_eq!(
            call(&mut lease, 0x110, &out_of_limit, no_probe),
            (FALLBACK, 0xfeed)
        );
        assert_eq!(
            (lease.deferred_nr, lease.deferred_reason),
            (FUTEX, DeferredReason::Futex as u32)
        );
        assert_eq!((lease.futexes, lease.last_pc), (0, 0));
    }

    #[test]
    fn leased_lane_rejects_other_ops_syscalls_and_partial_grants() {
        let table = Table::default();
        let address = 0x1_0000_0044;
        let key = Key::private(42, address);
        let mut waiter = futex_lane(&table);
        direct_wait(&mut waiter, address);
        assert_eq!(futex::fk_futex_count(&table, key), 1);

        let rejected = [
            (FUTEX, 128),
            (FUTEX, 137),
            (FUTEX, 138),
            (FUTEX, 0),
            (FUTEX, 1),
            (FUTEX, 9),
            (FUTEX, 10),
            (FUTEX, WAKE_PRIVATE | 0x100),
            (172, 0),
            (178, 0),
            (23, 0),
            (25, 1),
            (57, 0),
            (63, 0),
            (67, 0),
            (113, 0),
            (169, 0),
            (u32::MAX, 0),
        ];
        for (nr, op) in rejected {
            assert_disabled(&mut leased_lane(&table), &regs(address, nr, op));
        }
        assert_eq!(futex::fk_futex_count(&table, key), 1);

        let fd_table = fd::Table::default();
        let mut profiles = [0u64; PROFILE_SLOTS];
        let fd_ptr = std::ptr::from_ref(&fd_table) as usize as u64;
        let profile_ptr = profiles.as_mut_ptr() as usize as u64;
        let partial = [
            leased_with(&table, |l| {
                (l.tid, l.futex_table, l.owner, l.user_limit) = (1, 0, 0, 0);
            }),
            leased_with(&table, |l| l.tid = 0),
            leased_with(&table, |l| l.tid = -1),
            leased_with(&table, |l| l.futex_table = 0),
            leased_with(&table, |l| l.owner = 0),
            leased_with(&table, |l| l.user_limit = 0),
            leased_with(&table, |l| l.writable_page = 0x1000),
            leased_with(&table, |l| l.fd_table = fd_ptr),
            leased_with(&table, |l| l.nofile = 1),
            leased_with(&table, |l| l.profile_counts = profile_ptr),
        ];
        let x = regs(address, FUTEX, WAKE_PRIVATE);
        for mut lane in partial {
            assert_disabled(&mut lane, &x);
        }
        assert_eq!(profiles, [0u64; PROFILE_SLOTS]);
        assert_eq!(futex::fk_futex_count(&table, key), 1);
        assert_eq!(futex::fk_futex_remove(&table, key, waiter.ticket), 1);
    }

    #[test]
    fn browser_wait_defers_without_a_table_or_after_an_intervening_wake() {
        let table = Table::default();
        let mut waiter = futex_lane(&table);
        let x = [0x1000, 128, 7, 0, 0, 0, 0, 0, FUTEX as u64];
        let key = Key::private(waiter.owner, x[0]);
        let mut result = 0xfeed;
        let action = unsafe {
            enter(&mut waiter, 0x100, &x, &mut result, |_, word| {
                word.write(7);
                assert_eq!(futex::fk_futex_wake_parallel(&table, key, u32::MAX, 1), 0);
                true
            })
        };
        assert_eq!(action, FALLBACK);
        waiter.futex_table = 0;
        let action = unsafe {
            enter(&mut waiter, 0x104, &x, &mut result, |_, _| {
                panic!("unexpected probe")
            })
        };
        assert_eq!((action, result), (FALLBACK, 0xfeed));
        assert_eq!(
            (waiter.futexes, waiter.fallbacks, waiter.last_pc),
            (0, 2, 0)
        );
        assert_eq!(waiter.ticket, 0);
        assert_eq!(futex::fk_futex_count(&table, key), 0);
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
    fn profile_counts_only_direct_calls_and_uses_linux_syscall_width() {
        let mut counts = [0u64; PROFILE_SLOTS];
        counts[172] = u64::MAX;
        let mut lane = BrowserKernel {
            enabled: 1,
            profile_counts: counts.as_mut_ptr() as usize as u64,
            ..Default::default()
        };
        let mut value = 0;
        let mut x = [0; 9];
        for nr in [172, 178, 178] {
            x[8] = (1 << 32) | nr;
            assert_eq!(
                unsafe { fk_browser_svc(&mut lane, 8, &x, &mut value) },
                RETURN
            );
        }
        assert_eq!(counts[172], u64::MAX);
        assert_eq!(counts[178], 2);
        assert_eq!(lane.deferred_reason, 0);
        assert_eq!(lane.fallbacks, 0);
    }

    #[test]
    fn fallback_reports_the_first_failed_operation_without_counting_a_direct_call() {
        use DeferredReason::*;
        let mut counts = [0u64; PROFILE_SLOTS];
        for (enabled, nr, args, reason) in [
            (0, 172, [0; 3], Disabled),
            (1, 121, [0, 0x1000, 0], Output),
            (1, FUTEX, [0x1000, 128, 0], Futex),
            (1, CLOSE, [3, 0, 0], Descriptor),
            (1, pread::READ, [3, 0x1000, 1], ReadSource),
            (1, pread::READ, [3, 0x1000, 4097], Arguments),
            (1, pread::PREAD64, [3, 0x1000, 1], ReadSource),
            (1, pread::PREAD64, [3, 0x1000, 4097], Arguments),
            (1, 168, [0x1000, 0x1004, 0], Arguments),
            (1, 113, [2, 0, 0], Arguments),
            (1, 0, [0; 3], Unhandled),
            (1, u32::MAX, [0; 3], Unhandled),
        ] {
            let mut lane = BrowserKernel {
                enabled,
                profile_counts: counts.as_mut_ptr() as usize as u64,
                ..Default::default()
            };
            let mut x = [0; 9];
            x[8] = (1 << 32) | u64::from(nr);
            x[..3].copy_from_slice(&args);
            let mut value = 0xcafe;
            assert_eq!(
                unsafe { fk_browser_svc(&mut lane, 8, &x, &mut value) },
                FALLBACK
            );
            assert_eq!(
                (lane.deferred_nr, lane.deferred_reason),
                (nr, reason as u32)
            );
            assert_eq!(lane.fallbacks, enabled);
            assert_eq!(value, 0xcafe);
        }
        assert_eq!(counts, [0; PROFILE_SLOTS]);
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
