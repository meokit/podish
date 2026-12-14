//! Shared AArch64 private futex dispatch and native SMP entry. The wrapper lends
//! SafeHandle-backed objects for the duration of the synchronous CPU call.
//! Only the current lane can write its Round. The table and task are shared.
use crate::futex::{self, Key, Table};
use crate::lane_status::LaneStatus;
#[cfg(not(target_arch = "wasm32"))]
use crate::task::{fk_identity_aarch64, Task};
#[cfg(not(target_arch = "wasm32"))]
use std::ffi::c_void;

pub(crate) const FALLBACK: i32 = 0;
pub(crate) const RETURN: i32 = 1;
pub(crate) const PARK: i32 = 2;
pub(crate) const WAKE: i32 = 3;

pub(crate) const FUTEX: u32 = 98;
const WAIT_PRIVATE: u32 = 128;
const WAKE_PRIVATE: u32 = 129;
const WAIT_BITSET_PRIVATE: u32 = 137;
const WAKE_BITSET_PRIVATE: u32 = 138;

// See AArch64Native.KernelRound. Owner, user_limit and allow_handoff are inputs.
// A pending ticket or owner wake ends execution until all workers join.
#[repr(C)]
#[derive(Default)]
pub struct Round {
    pub owner: u64,
    pub user_limit: u64,
    pub last_pc: u64,
    pub identities: u64,
    pub futexes: u64,
    pub address: u64,
    pub ticket: u64,
    pub mask: u32,
    pub created: i32,
    pub woken: i32,
    pub allow_handoff: u32,
    pub resumed: u64,
    pub inline_wakes: u64,
}

#[cfg(not(target_arch = "wasm32"))]
type ReadWord = unsafe extern "C" fn(*mut c_void, u64, *mut u32) -> i32;
#[cfg(not(target_arch = "wasm32"))]
type Entry = unsafe extern "C" fn(
    &Task,
    &Table,
    &mut Round,
    *mut c_void,
    ReadWord,
    u64,
    &[u64; 9],
    &mut u64,
) -> i32;

// Return a genuine native function pointer. No managed trampoline or second
// copy of the Rust runtime is needed in the CPU library.
#[cfg(not(target_arch = "wasm32"))]
#[no_mangle]
pub extern "C" fn fk_vcpu_entry_v1(size: usize) -> Option<Entry> {
    (size == std::mem::size_of::<Round>()).then_some(enter)
}

// SAFETY: the CPU lends x0..x8 and a separate return slot, and supplies its
// own no-fault read function and live CPU pointer. Neither escapes the call.
#[cfg(not(target_arch = "wasm32"))]
unsafe extern "C" fn enter(
    task: &Task,
    table: &Table,
    round: &mut Round,
    cpu: *mut c_void,
    read: ReadWord,
    pc_after: u64,
    x: &[u64; 9],
    result: &mut u64,
) -> i32 {
    let nr = x[8] as u32;
    let action = match nr {
        172..=178 => {
            *result = fk_identity_aarch64(task, nr) as u64;
            round.identities += 1;
            RETURN
        }
        FUTEX => {
            let Some((action, value)) =
                dispatch_futex(table, Some(&task.status), round, x, |word| {
                    // SAFETY: read synchronously borrows the CPU, never calls the
                    // host fault handler and only writes a single aligned word.
                    unsafe { read(cpu, x[0], word) != 0 }
                })
            else {
                return FALLBACK;
            };
            *result = value as u64;
            round.futexes += 1;
            action
        }
        _ => return FALLBACK,
    };
    round.last_pc = pc_after;
    action
}

pub(crate) fn dispatch_futex(
    table: &Table,
    lane: Option<&LaneStatus>,
    round: &mut Round,
    x: &[u64; 9],
    read: impl FnOnce(*mut u32) -> bool,
) -> Option<(i32, i32)> {
    let op = x[1] as u32;
    let wait = match op {
        WAIT_PRIVATE | WAIT_BITSET_PRIVATE if x[3] == 0 => true,
        WAKE_PRIVATE | WAKE_BITSET_PRIVATE => false,
        _ => return None,
    };
    let address = x[0];
    let mask = if matches!(op, WAIT_BITSET_PRIVATE | WAKE_BITSET_PRIVATE) {
        x[5] as u32
    } else {
        u32::MAX
    };
    if address & 3 != 0 || mask == 0 {
        return Some((RETURN, -22)); // EINVAL
    }
    if address >= round.user_limit {
        return None;
    }
    let key = Key::private(round.owner, address);
    if wait {
        let epoch = futex::fk_futex_epoch(table, key);
        let mut word = 0;
        if !read(&mut word) {
            return None;
        }
        if word != x[2] as u32 {
            return Some((RETURN, -11)); // EAGAIN
        }
        let (ticket, created) = if let Some(lane) = lane.filter(|_| round.allow_handoff != 0) {
            match table.park(key, mask, epoch, lane)? {
                futex::Park::Resumed => {
                    round.resumed += 1;
                    return Some((RETURN, 0));
                }
                futex::Park::Handoff { ticket, created } => (ticket, i32::from(created)),
            }
        } else {
            let mut ticket = 0;
            let created = futex::fk_futex_register(table, key, mask, 0, epoch, &mut ticket);
            if created < 0 {
                return None;
            }
            (ticket, created)
        };
        round.address = address;
        round.ticket = ticket;
        round.mask = mask;
        round.created = created;
        Some((PARK, 0))
    } else {
        if !read(std::ptr::null_mut()) {
            return None;
        }
        let (n, pending) = table.wake_parallel(key, mask, x[2] as i32)?;
        round.inline_wakes += (n - pending) as u64;
        if pending == 0 {
            return Some((RETURN, n));
        }
        round.address = address;
        round.woken = pending;
        Some((WAKE, n))
    }
}

#[cfg(all(test, not(target_arch = "wasm32")))]
mod tests {
    use super::*;
    use crate::task::{fk_task_drop, fk_task_new, Process};

    fn regs(op: u32) -> [u64; 9] {
        [0x1_0000_003c, op as u64, 1, 0, 0, 2, 0, 0, FUTEX as u64]
    }

    fn round() -> Round {
        Round {
            owner: 42,
            user_limit: 1 << 39,
            ..Round::default()
        }
    }

    #[test]
    fn unsupported_calls_preserve_registers_and_round() {
        unsafe extern "C" fn unavailable(_: *mut c_void, _: u64, _: *mut u32) -> i32 {
            0
        }
        let table = Table::default();
        let mut r = round();
        assert!(fk_vcpu_entry_v1(0).is_none());
        let entry = fk_vcpu_entry_v1(std::mem::size_of::<Round>()).unwrap();
        let task = fk_task_new(&Process::default(), 234);
        let mut result = 0xfeed;
        let mut x = regs(WAIT_PRIVATE);
        for nr in [FUTEX, 93, 0xffff_ffff] {
            x[8] = nr as u64;
            assert_eq!(
                unsafe {
                    entry(
                        &*task,
                        &table,
                        &mut r,
                        std::ptr::null_mut(),
                        unavailable,
                        80,
                        &x,
                        &mut result,
                    )
                },
                FALLBACK
            );
            assert_eq!(result, 0xfeed);
            assert_eq!((r.identities, r.futexes, r.last_pc, r.ticket), (0, 0, 0, 0));
        }
        x[8] = 178;
        assert_eq!(
            unsafe {
                entry(
                    &*task,
                    &table,
                    &mut r,
                    std::ptr::null_mut(),
                    unavailable,
                    84,
                    &x,
                    &mut result,
                )
            },
            RETURN
        );
        assert_eq!((result, r.identities, r.last_pc), (234, 1, 84));
        unsafe {
            fk_task_drop(task);
        }
    }

    #[test]
    fn timed_shared_and_pi_requests_are_deferred_before_probing() {
        let table = Table::default();
        let mut r = round();
        let lane = LaneStatus::running();
        for op in [0, 1, 128 + 6, 128 + 3, 128 + 5, 128 + 9 + 256, WAIT_PRIVATE] {
            let mut x = regs(op);
            if op == WAIT_PRIVATE {
                x[3] = 4096;
            }
            assert_eq!(
                dispatch_futex(&table, Some(&lane), &mut r, &x, |_| panic!(
                    "unexpected read"
                )),
                None
            );
        }
        let mut x = regs(WAIT_BITSET_PRIVATE);
        x[5] = 0;
        assert_eq!(
            dispatch_futex(&table, Some(&lane), &mut r, &x, |_| panic!(
                "unexpected read"
            )),
            Some((RETURN, -22))
        );
        x[0] += 2;
        x[5] = 1;
        assert_eq!(
            dispatch_futex(&table, Some(&lane), &mut r, &x, |_| panic!(
                "unexpected read"
            )),
            Some((RETURN, -22))
        );
    }

    #[test]
    fn wake_during_read_forces_retry_and_mixed_paths_share_one_fifo() {
        let t = Table::default();
        let x = regs(WAIT_BITSET_PRIVATE);
        let lane = LaneStatus::running();
        let mut r = round();
        r.allow_handoff = 1;
        let key = Key::private(r.owner, x[0]);
        assert_eq!(
            dispatch_futex(&t, Some(&lane), &mut r, &x, |ptr| {
                unsafe { ptr.write(1) };
                assert_eq!(futex::fk_futex_wake_parallel(&t, key, 2, 1), 0);
                true
            }),
            None
        );
        assert_eq!(r.ticket, 0);
        assert_eq!(futex::fk_futex_count(&t, key), 0);
        assert_eq!(
            dispatch_futex(&t, Some(&lane), &mut r, &x, |ptr| {
                unsafe { ptr.write(0) };
                true
            }),
            Some((RETURN, -11))
        );
        let mut managed = 0;
        assert_eq!(
            futex::fk_futex_register(&t, key, 1, 0, futex::fk_futex_epoch(&t, key), &mut managed),
            1
        );
        assert_eq!(
            dispatch_futex(&t, Some(&lane), &mut r, &x, |ptr| {
                unsafe { ptr.write(1) };
                true
            }),
            Some((PARK, 0))
        );
        assert_ne!(managed, r.ticket);
        assert!(lane.is_running());
        assert_eq!((r.created, r.mask, r.address), (0, 2, x[0]));
        let mut waker = round();
        assert_eq!(
            dispatch_futex(
                &t,
                Some(&lane),
                &mut waker,
                &regs(WAKE_BITSET_PRIVATE),
                |ptr| ptr.is_null()
            ),
            Some((WAKE, 1))
        );
        assert_eq!((waker.address, waker.woken), (x[0], 1));
        assert_eq!(futex::fk_futex_remove(&t, key, r.ticket), -1);
        assert_eq!(futex::fk_futex_remove(&t, key, managed), 1);
    }
}
