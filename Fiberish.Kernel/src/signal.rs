//! Native pending signals. One queue belongs to each task and one to its
//! process. Cross-queue operations always lock task first, then process, and
//! never call the scheduler or touch guest memory while holding either lock.
//! Handles come from fk_signal_new; SafeHandle pins both owners for each call.
use std::collections::VecDeque;
use std::sync::Mutex;

const fn bit(sig: i32) -> u64 {
    if sig >= 1 && sig <= 64 {
        1 << (sig - 1)
    } else {
        0
    }
}

const UNMASKABLE: u64 = bit(9) | bit(19);
const SYNC_FAULTS: u64 = bit(4) | bit(7) | bit(8) | bit(11);
const IGNORE_DEFAULT: u64 = bit(17) | bit(23) | bit(28);
const SA_NODEFER: u32 = 0x4000_0000;
const SA_RESETHAND: u32 = 0x8000_0000;

// Host wire format only. Guest siginfo_t retains its architecture-specific
// layout. The option flags distinguish e.g. fault address zero from absent.
#[derive(Default, Clone, Copy)]
#[repr(C)]
struct Info {
    utime: i64,
    stime: i64,
    value: u64,
    arm_fault_address: u64,
    band: i64,
    signo: i32,
    errno: i32,
    code: i32,
    owner: i32,
    trap_number: u32,
    trap_error: u32,
    fault_cr2: u32,
    pid: i32,
    uid: u32,
    status: i32,
    addr: u32,
    timer_id: i32,
    overrun: i32,
    fd: i32,
    flags: u32,
}

const HAS_OWNER: u32 = 1;
const WITHOUT_INFO: u32 = 2;

#[repr(C)]
#[derive(Default, Clone, Copy)]
struct Action {
    handler: u64,
    flags: u32,
    restorer: u64,
    mask: u64,
}

#[derive(Default)]
struct State {
    blocked: u64,
    pending: u64,
    queue: VecDeque<Info>,
    // Only process queues allocate dispositions.
    actions: Option<Box<[Option<Action>; 64]>>,
}

type Signals = Mutex<State>;

impl State {
    fn enqueue(&mut self, info: Info) {
        let sig = info.signo;
        if bit(sig) == 0 {
            return;
        }
        self.pending |= bit(sig);
        // A pending bit without siginfo consumes no RLIMIT_SIGPENDING quota.
        if info.flags & WITHOUT_INFO != 0 {
            return;
        }
        if sig >= 32 || !self.queue.iter().any(|item| item.signo == sig) {
            self.queue.push_back(info);
        }
    }

    fn take(&mut self, sig: i32) -> Option<Info> {
        if self.pending & bit(sig) == 0 {
            return None;
        }
        let item = self
            .queue
            .iter()
            .position(|i| i.signo == sig)
            .and_then(|pos| self.queue.remove(pos))
            .unwrap_or(Info {
                signo: sig,
                ..Info::default()
            });
        if sig < 32 || !self.queue.iter().any(|i| i.signo == sig) {
            self.pending &= !bit(sig);
        }
        Some(item)
    }

    fn action(&self, sig: i32) -> Option<Action> {
        if bit(sig) == 0 {
            return None;
        }
        self.actions.as_ref()?[(sig - 1) as usize]
    }
}

#[no_mangle]
extern "C" fn fk_signal_new() -> *mut Signals {
    Box::into_raw(Box::new(Signals::default()))
}

#[no_mangle]
unsafe extern "C" fn fk_signal_free(ptr: *mut Signals) {
    drop(Box::from_raw(ptr));
}

#[no_mangle]
extern "C" fn fk_signal_pending(s: &Signals) -> u64 {
    s.lock().unwrap().pending
}

#[no_mangle]
extern "C" fn fk_signal_set_pending(s: &Signals, pending: u64) {
    let mut s = s.lock().unwrap();
    // SIGCONT must also discard siginfo for the cleared stop bits.
    s.queue.retain(|info| pending & bit(info.signo) != 0);
    s.pending = pending;
}

#[no_mangle]
extern "C" fn fk_signal_mask(s: &Signals) -> u64 {
    s.lock().unwrap().blocked
}

#[no_mangle]
extern "C" fn fk_signal_set_mask(s: &Signals, blocked: u64) {
    s.lock().unwrap().blocked = blocked;
}

#[no_mangle]
extern "C" fn fk_signal_enqueue(s: &Signals, info: &Info) {
    s.lock().unwrap().enqueue(*info);
}

#[no_mangle]
extern "C" fn fk_signal_take(s: &Signals, sig: i32, out: &mut Info) -> i32 {
    if let Some(i) = s.lock().unwrap().take(sig) {
        *out = i;
        return 1;
    }
    0
}

#[no_mangle]
extern "C" fn fk_signal_count(s: &Signals, by_owner: i32, uid: i32) -> usize {
    let s = s.lock().unwrap();
    if by_owner == 0 {
        return s.queue.len();
    }
    s.queue
        .iter()
        .filter(|i| i.flags & HAS_OWNER != 0 && i.owner == uid)
        .count()
}

// Copy the complete checkpoint in a single critical section. If a concurrent
// producer outgrew the array the caller retries with the returned capacity.
#[no_mangle]
unsafe extern "C" fn fk_signal_snapshot(s: &Signals, out: *mut Info, capacity: usize) -> usize {
    let s = s.lock().unwrap();
    if s.queue.len() <= capacity {
        for (index, info) in s.queue.iter().enumerate() {
            out.add(index).write(*info);
        }
    }
    s.queue.len()
}

#[no_mangle]
extern "C" fn fk_signal_action(s: &Signals, sig: i32, out: &mut Action) -> i32 {
    if let Some(action) = s.lock().unwrap().action(sig) {
        *out = action;
        return 1;
    }
    *out = Action::default();
    0
}

#[no_mangle]
extern "C" fn fk_signal_set_action(s: &Signals, sig: i32, action: &Action, add_only: i32) -> i32 {
    if bit(sig) == 0 {
        return 0;
    }
    let mut s = s.lock().unwrap();
    let actions = s.actions.get_or_insert_with(|| Box::new([None; 64]));
    let slot = &mut actions[(sig - 1) as usize];
    if add_only != 0 && slot.is_some() {
        return 0;
    }
    *slot = Some(*action);
    1
}

#[no_mangle]
extern "C" fn fk_signal_remove_action(s: &Signals, sig: i32) -> i32 {
    if bit(sig) == 0 {
        return 0;
    }
    let mut s = s.lock().unwrap();
    let Some(actions) = s.actions.as_mut() else {
        return 0;
    };
    actions[(sig - 1) as usize].take().is_some() as i32
}

// Fork copies dispositions, never the process pending queue. Acquire one
// lock at a time, so snapshots of children do not nest process locks.
#[no_mangle]
extern "C" fn fk_signal_fork(parent: &Signals, child: &Signals) {
    let snapshot = parent.lock().unwrap().actions.clone();
    child.lock().unwrap().actions = snapshot;
}

#[no_mangle]
extern "C" fn fk_signal_exec(s: &Signals) {
    if let Some(actions) = &mut s.lock().unwrap().actions {
        for slot in actions.iter_mut() {
            if slot.is_some_and(|action| action.handler > 1) {
                *slot = None;
            }
        }
    }
}

#[no_mangle]
extern "C" fn fk_signal_enter(task: &Signals, process: &Signals, sig: i32, action: &Action) {
    if action.handler <= 1 || bit(sig) == 0 {
        return;
    }
    let mut task = task.lock().unwrap();
    if action.flags & SA_RESETHAND != 0 {
        // Preserve flags and restorer on the one-shot reset.
        let mut process = process.lock().unwrap();
        if let Some(actions) = process.actions.as_mut() {
            actions[(sig - 1) as usize] = Some(Action {
                handler: 0,
                ..*action
            });
        }
    }
    task.blocked |= action.mask;
    if action.flags & SA_NODEFER == 0 {
        task.blocked |= bit(sig);
    }
}

const VISIBLE: i32 = 0;
const DELIVER: i32 = 1;
const INTERRUPT: i32 = 2;
const SIGNALFD: i32 = 3;

fn eligible(task: &State, process: &State, mode: i32, filter: u64) -> u64 {
    let pending = (task.pending | process.pending) & filter;
    match mode {
        VISIBLE => pending,
        DELIVER => pending & (!task.blocked | UNMASKABLE),
        SIGNALFD => pending & !(UNMASKABLE | SYNC_FAULTS),
        INTERRUPT => {
            let mut bits = pending & (!task.blocked | UNMASKABLE);
            let mut remaining = bits;
            while remaining != 0 {
                let sig = remaining.trailing_zeros() as i32 + 1;
                let handler = process.action(sig).unwrap_or_default().handler;
                if handler == 1 || (handler == 0 && IGNORE_DEFAULT & bit(sig) != 0) {
                    bits &= !bit(sig);
                }
                remaining &= remaining - 1;
            }
            bits
        }
        _ => 0,
    }
}

#[no_mangle]
extern "C" fn fk_signal_visible(task: &Signals, process: &Signals, mode: i32, filter: u64) -> u64 {
    let task = task.lock().unwrap();
    let process = process.lock().unwrap();
    eligible(&task, &process, mode, filter)
}

#[no_mangle]
extern "C" fn fk_signal_select(
    task: &Signals,
    process: &Signals,
    mode: i32,
    filter: u64,
    out: &mut Info,
) -> i32 {
    let mut task = task.lock().unwrap();
    let mut process = process.lock().unwrap();
    let bits = eligible(&task, &process, mode, filter);
    if bits == 0 {
        return 0;
    }
    // Preserve Fiberish ordering: lowest number, thread before process on ties.
    let sig = bits.trailing_zeros() as i32 + 1;
    if let Some(info) = task.take(sig).or_else(|| process.take(sig)) {
        *out = info;
        return 1;
    }
    0
}
#[repr(C)]
#[derive(Default, Clone, Copy)]
struct TargetCandidate {
    tid: i32,
    leader: i32,
    prefers: i32,
    ignored: i32,
    blocked: i32,
}

// Select the thread most likely to consume a process-directed signal. The
// caller supplies live task state; the ranking stays shared across Native and
// Browser and matches the previous scheduler policy:
// waiting leader, waiting peer, eligible leader, eligible peer, leader, peer.
#[no_mangle]
unsafe extern "C" fn fk_signal_select_target(
    candidates: *const TargetCandidate,
    count: usize,
) -> i32 {
    if candidates.is_null() || count == 0 {
        return -1;
    }
    let candidates = unsafe { std::slice::from_raw_parts(candidates, count) };
    let (mut wait_leader, mut wait_peer) = (-1i32, -1i32);
    let (mut eligible_leader, mut eligible_peer) = (-1i32, -1i32);
    let (mut leader, mut fallback) = (-1i32, -1i32);
    for (index, candidate) in candidates.iter().enumerate() {
        if candidate.tid <= 0 {
            continue;
        }
        let index = index as i32;
        if fallback < 0 {
            fallback = index;
        }
        let is_leader = candidate.leader != 0;
        if is_leader {
            leader = index;
        }
        if candidate.prefers != 0 {
            if is_leader {
                wait_leader = index;
            } else if wait_peer < 0 {
                wait_peer = index;
            }
        }
        if candidate.ignored == 0 && candidate.blocked == 0 {
            if is_leader {
                eligible_leader = index;
            } else if eligible_peer < 0 {
                eligible_peer = index;
            }
        }
    }
    [
        wait_leader,
        wait_peer,
        eligible_leader,
        eligible_peer,
        leader,
        fallback,
    ]
    .into_iter()
    .find(|&index| index >= 0)
    .unwrap_or(-1)
}

const SIG_IGN: u64 = 1;
const DEFAULT_IGNORE: i32 = 0;
const DEFAULT_TERMINATE: i32 = 1;
const DEFAULT_CORE: i32 = 2;
const DEFAULT_STOP: i32 = 3;
const DEFAULT_CONTINUE: i32 = 4;

#[no_mangle]
extern "C" fn fk_signal_default_action(sig: i32) -> i32 {
    match sig {
        17 | 23 | 28 => DEFAULT_IGNORE,
        19..=22 => DEFAULT_STOP,
        18 => DEFAULT_CONTINUE,
        3 | 4 | 5 | 6 | 7 | 8 | 11 | 24 | 25 | 31 => DEFAULT_CORE,
        _ => DEFAULT_TERMINATE,
    }
}

const SA_RESTART: u32 = 0x1000_0000;
const ERESTARTSYS: i32 = 512;
const ERESTARTNOINTR: i32 = 513;
const ERESTARTNOHAND: i32 = 514;
const ERESTART_RESTARTBLOCK: i32 = 516;

const FUTEX_WAIT: u32 = 0;
const FUTEX_WAIT_BITSET: u32 = 9;
const FUTEX_WAIT_REQUEUE_PI: u32 = 11;
const IPC: u32 = 117;
const SEMOP: u32 = 1;
const SEMTIMEDOP: u32 = 4;

fn semaphore_wait(syscall: u32, arg1: u32) -> bool {
    syscall == 420 || syscall == IPC && matches!(arg1 & 0xffff, SEMOP | SEMTIMEDOP)
}

// Linux syscalls that never restart even when the handler has SA_RESTART.
#[no_mangle]
extern "C" fn fk_signal_never_restart(
    syscall: u32,
    arg1: u32,
    arg2: u32,
    socket_timeout: i32,
) -> i32 {
    let futex_wait = matches!(syscall, 240 | 422)
        && matches!(
            arg2 & 0x7f,
            FUTEX_WAIT | FUTEX_WAIT_BITSET | FUTEX_WAIT_REQUEUE_PI
        );
    i32::from(
        matches!(
            syscall,
            29 | 179 | 162 | 267 | 256 | 319 | 441 | 309 | 414 | 308 | 413 | 168 | 82 | 142
        ) || futex_wait
            || semaphore_wait(syscall, arg1)
            || socket_timeout != 0,
    )
}

#[no_mangle]
extern "C" fn fk_signal_stop_interrupts(syscall: u32, arg1: u32, socket_timeout: i32) -> i32 {
    i32::from(
        matches!(syscall, 256 | 319 | 441) || semaphore_wait(syscall, arg1) || socket_timeout != 0,
    )
}

const RESTART_NONE: i32 = 0;
const RESTART_HANDLER: i32 = 1;
const RESTART_INTERRUPT_HANDLER: i32 = 2;
const RESTART_NO_HANDLER: i32 = 3;

// Decide how an interrupted syscall resumes once a signal is selected.
#[no_mangle]
extern "C" fn fk_signal_restart_decision(
    result: i32,
    handler: u64,
    flags: u32,
    never_restart: i32,
) -> i32 {
    let code = result.checked_neg().unwrap_or(0);
    if !matches!(
        code,
        ERESTARTSYS | ERESTARTNOINTR | ERESTARTNOHAND | ERESTART_RESTARTBLOCK
    ) {
        return RESTART_NONE;
    }
    if handler <= SIG_IGN {
        return RESTART_NO_HANDLER;
    }
    let restart = if code == ERESTARTNOINTR {
        true
    } else if matches!(code, ERESTARTNOHAND | ERESTART_RESTARTBLOCK) {
        false
    } else {
        flags & SA_RESTART != 0
    };
    if restart && never_restart == 0 {
        RESTART_HANDLER
    } else {
        RESTART_INTERRUPT_HANDLER
    }
}

// Restart decision for a syscall stop visible to ptrace.
#[no_mangle]
extern "C" fn fk_signal_ptrace_restart(
    signal: i32,
    handler: u64,
    flags: u32,
    result: i32,
    never_restart: i32,
    is_stop: i32,
    stop_interrupts: i32,
) -> i32 {
    let code = result.checked_neg().unwrap_or(0);
    let mut restart = signal == 0
        || handler <= SIG_IGN
        || code == ERESTARTNOINTR
        || (code == ERESTARTSYS && flags & SA_RESTART != 0);
    if (handler > SIG_IGN && never_restart != 0) || (is_stop != 0 && stop_interrupts != 0) {
        restart = false;
    }
    i32::from(restart)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn info(signo: i32, value: u64) -> Info {
        Info {
            signo,
            value,
            flags: HAS_OWNER,
            owner: 123,
            ..Info::default()
        }
    }

    #[test]
    fn payloadless_bits_coalesce_and_do_not_consume_quota() {
        let s = Signals::default();
        for _ in 0..3 {
            fk_signal_enqueue(
                &s,
                &Info {
                    flags: WITHOUT_INFO,
                    ..info(9, 3)
                },
            );
        }
        assert_eq!(fk_signal_pending(&s), bit(9));
        assert_eq!(fk_signal_count(&s, 1, 123), 0);
        let mut out = Info::default();
        assert_eq!(fk_signal_take(&s, 9, &mut out), 1);
        assert_eq!((out.signo, out.value), (9, 0));
        assert_eq!(fk_signal_take(&s, 9, &mut out), 0);
    }

    #[test]
    fn select_preserves_priority_masks_and_realtime_fifo() {
        let t = Signals::default();
        let p = Signals::default();
        fk_signal_set_mask(&t, u64::MAX);
        for (s, sig, value) in [
            (&p, 64, 1),
            (&t, 64, 2),
            (&t, 64, 3),
            (&p, 9, 4),
            (&p, 10, 5),
            (&p, 10, 6),
        ] {
            fk_signal_enqueue(s, &info(sig, value));
        }
        let mut out = Info::default();
        assert_eq!(fk_signal_visible(&t, &p, SIGNALFD, !0), bit(10) | bit(64));
        assert_eq!(fk_signal_select(&t, &p, DELIVER, !0, &mut out), 1);
        assert_eq!(out.value, 4);
        assert_eq!(fk_signal_visible(&t, &p, DELIVER, !0), 0);
        for v in [5, 2, 3, 1] {
            assert_eq!(fk_signal_select(&t, &p, SIGNALFD, !0, &mut out), 1);
            assert_eq!(out.value, v);
        }
        assert_eq!(fk_signal_pending(&p) | fk_signal_pending(&t), 0);
    }

    #[test]
    fn handler_reset_preserves_metadata_and_exec_keeps_ignored_actions() {
        let t = Signals::default();
        let p = Signals::default();
        let a = Action {
            handler: 0x1_0000_0000,
            flags: SA_RESETHAND | SA_NODEFER,
            mask: bit(64),
            restorer: 123,
        };
        fk_signal_set_action(&p, 2, &a, 0);
        fk_signal_set_action(&p, 3, &a, 0);
        fk_signal_set_action(&p, 4, &Action { handler: 1, ..a }, 0);
        let child = Signals::default();
        fk_signal_enqueue(&p, &info(64, 7));
        fk_signal_fork(&p, &child);
        assert_eq!(fk_signal_pending(&child), 0);
        fk_signal_enter(&t, &p, 2, &a);
        assert_eq!(fk_signal_mask(&t), bit(64));
        let mut out = Action::default();
        assert_eq!(fk_signal_action(&child, 2, &mut out), 1);
        assert_eq!(out.handler, a.handler);
        assert_eq!(fk_signal_action(&p, 2, &mut out), 1);
        assert_eq!(
            (out.handler, out.flags, out.restorer),
            (0, a.flags, a.restorer)
        );
        fk_signal_exec(&p);
        assert_eq!(fk_signal_action(&p, 3, &mut out), 0);
        assert_eq!(fk_signal_action(&p, 4, &mut out), 1);
        assert_eq!(out.handler, 1);
    }

    #[test]
    fn concurrent_consumers_cannot_duplicate_process_events() {
        let p = Signals::default();
        for seq in 0..1024 {
            fk_signal_enqueue(&p, &info(32, seq));
        }
        let mut all = std::thread::scope(|scope| {
            let workers: Vec<_> = (0..4)
                .map(|_| {
                    scope.spawn(|| {
                        let t = Signals::default();
                        let mut out = Info::default();
                        let mut values = vec![];
                        while fk_signal_select(&t, &p, DELIVER, !0, &mut out) != 0 {
                            values.push(out.value);
                        }
                        values
                    })
                })
                .collect();
            workers
                .into_iter()
                .flat_map(|w| w.join().unwrap())
                .collect::<Vec<_>>()
        });
        all.sort_unstable();
        assert_eq!(all, (0..1024).collect::<Vec<_>>());
    }

    #[test]
    fn target_selection_preserves_wait_eligibility_and_leader_precedence() {
        use super::*;
        let candidate = |tid, leader, prefers, ignored, blocked| TargetCandidate {
            tid,
            leader,
            prefers,
            ignored,
            blocked,
        };
        let select = |items: &[TargetCandidate]| unsafe {
            fk_signal_select_target(items.as_ptr(), items.len())
        };
        assert_eq!(
            select(&[candidate(10, 1, 0, 0, 0), candidate(11, 0, 0, 0, 0)]),
            0
        );
        assert_eq!(
            select(&[candidate(10, 1, 0, 1, 0), candidate(11, 0, 0, 0, 0)]),
            1
        );
        assert_eq!(
            select(&[
                candidate(10, 1, 0, 0, 1),
                candidate(11, 0, 1, 0, 0),
                candidate(12, 0, 0, 0, 0),
            ]),
            1
        );
        assert_eq!(
            select(&[
                candidate(10, 1, 0, 1, 1),
                candidate(11, 0, 1, 0, 0),
                candidate(12, 1, 1, 0, 0),
            ]),
            2
        );
        assert_eq!(select(&[]), -1);
    }

    #[test]
    fn default_actions_cover_ignored_masked_and_fatal_signals() {
        assert_eq!(fk_signal_default_action(17), DEFAULT_IGNORE);
        assert_eq!(fk_signal_default_action(23), DEFAULT_IGNORE);
        assert_eq!(fk_signal_default_action(28), DEFAULT_IGNORE);
        assert_eq!(fk_signal_default_action(19), DEFAULT_STOP);
        assert_eq!(fk_signal_default_action(22), DEFAULT_STOP);
        assert_eq!(fk_signal_default_action(18), DEFAULT_CONTINUE);
        assert_eq!(fk_signal_default_action(9), DEFAULT_TERMINATE);
        assert_eq!(fk_signal_default_action(11), DEFAULT_CORE);
    }

    #[test]
    fn restart_policy_matches_linux_lists_and_handler_flags() {
        use super::*;
        assert_eq!(fk_signal_never_restart(162, 0, 0, 0), 1);
        assert_eq!(fk_signal_never_restart(422, 0, FUTEX_WAIT, 0), 1);
        assert_eq!(fk_signal_never_restart(422, 0, 1, 0), 0);
        assert_eq!(fk_signal_never_restart(117, SEMOP & 0xffff, 0, 0), 1);
        assert_eq!(fk_signal_never_restart(117, 9, 0, 0), 0);
        assert_eq!(fk_signal_never_restart(0, 0, 0, 1), 1);
        assert_eq!(fk_signal_stop_interrupts(256, 0, 0), 1);
        assert_eq!(fk_signal_stop_interrupts(29, 0, 0), 0);

        let handler = 0x1000_0000_0000_u64;
        assert_eq!(
            fk_signal_restart_decision(-ERESTARTSYS, handler, SA_RESTART, 0),
            RESTART_HANDLER
        );
        assert_eq!(
            fk_signal_restart_decision(-ERESTARTSYS, handler, 0, 0),
            RESTART_INTERRUPT_HANDLER
        );
        assert_eq!(
            fk_signal_restart_decision(-ERESTARTNOINTR, handler, 0, 1),
            RESTART_INTERRUPT_HANDLER
        );
        assert_eq!(
            fk_signal_restart_decision(-ERESTARTNOHAND, handler, SA_RESTART, 0),
            RESTART_INTERRUPT_HANDLER
        );
        assert_eq!(
            fk_signal_restart_decision(-ERESTART_RESTARTBLOCK, handler, SA_RESTART, 0),
            RESTART_INTERRUPT_HANDLER
        );
        assert_eq!(
            fk_signal_restart_decision(-ERESTARTSYS, 0, SA_RESTART, 0),
            RESTART_NO_HANDLER
        );
        assert_eq!(
            fk_signal_restart_decision(-4, handler, SA_RESTART, 0),
            RESTART_NONE
        );
        assert_eq!(
            fk_signal_ptrace_restart(0, 0, 0, -ERESTARTNOHAND, 0, 0, 0),
            1
        );
        assert_eq!(
            fk_signal_ptrace_restart(2, handler, SA_RESTART, -ERESTARTSYS, 0, 0, 0),
            1
        );
        assert_eq!(
            fk_signal_ptrace_restart(2, handler, SA_RESTART, -ERESTARTSYS, 1, 0, 0),
            0
        );
        assert_eq!(
            fk_signal_ptrace_restart(19, handler, SA_RESTART, -ERESTARTSYS, 0, 1, 1),
            0
        );
    }
}
