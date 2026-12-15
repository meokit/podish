// Probe-only Browser per-event idle wake checks for thread_probe's module run.
use fiberish_kernel::resident::{
    DispatchGroup, DispatchSession, DispatchTask, Disposition, IdleWait, ReadySpec, RunTicket,
    WaitOutcome,
};
use std::sync::{Arc, Mutex};
use std::thread::ThreadId;

const NOW: i64 = 1000;
const TID: i32 = 0x7101;
const ENGINE: u64 = 0x71001;
const GROUP_ID: i32 = 0x7100;
const LANE: u32 = 1;
const UNRELATED_LANE: u32 = 0;

pub(super) type ProbeHandle = Arc<Mutex<Option<Probe>>>;

pub(super) struct Probe {
    session: Arc<DispatchSession>,
    owner: ThreadId,
    worker: Option<ThreadId>,
    next_round: u32,
    wait: Option<IdleWait>,
    parked: Option<RunTicket>,
    exited: Option<RunTicket>,
    error: Option<&'static str>,
}

fn valid_ticket(ticket: RunTicket) -> bool {
    (ticket.tid(), ticket.engine(), ticket.lane()) == (TID, ENGINE, LANE)
        && ticket.epoch() != 0
        && ticket.generation() != 0
}

fn fresh_same_epoch(exited: RunTicket, parked: RunTicket) -> bool {
    valid_ticket(exited)
        && (exited.tid(), exited.epoch(), exited.engine(), exited.lane())
            == (parked.tid(), parked.epoch(), parked.engine(), parked.lane())
        && exited.generation() != parked.generation()
}

impl Probe {
    fn advance(&mut self, round: u32) -> Result<(), &'static str> {
        let thread = std::thread::current().id();
        if thread == self.owner {
            return Err("idle callback ran on owner");
        }
        match self.worker {
            Some(worker) if worker == thread => {}
            None if round == 1 => self.worker = Some(thread),
            Some(_) => return Err("idle callback changed threads"),
            None => return Err("idle callback missed worker"),
        }
        if self.next_round != round {
            return Err("idle callback round mismatch");
        }
        match round {
            1 => self.wait = Some(self.checked_idle()?),
            2 => {
                let ticket = self.discharge(thread, false, None)?;
                self.parked = Some(ticket);
                self.wait = Some(self.checked_idle()?);
            }
            3 => {
                let parked = self
                    .parked
                    .ok_or("third idle callback missed parked ticket")?;
                let ticket = self.discharge(thread, true, Some(parked))?;
                self.exited = Some(ticket);
            }
            _ => return Err("unexpected idle round"),
        }
        self.next_round = round + 1;
        Ok(())
    }

    fn checked_idle(&self) -> Result<IdleWait, &'static str> {
        let wait = self
            .session
            .arm_idle(LANE, NOW)
            .ok_or("arm_idle lane rejected")?;
        if matches!(wait.recheck(), Ok(None)) {
            Ok(wait)
        } else {
            Err("idle recheck was not unnotified")
        }
    }

    fn evidence_ok(&self, round: u32) -> Result<(), &'static str> {
        if let Some(error) = self.error {
            return Err(error);
        }
        let worker_ok = self.worker.is_some_and(|worker| worker != self.owner);
        let (wait_ok, tickets_ok) = match round {
            1 => (
                self.wait.is_some(),
                self.parked.is_none() && self.exited.is_none(),
            ),
            2 => (
                self.wait.is_some(),
                self.parked.is_some() && self.exited.is_none(),
            ),
            3 => (
                self.wait.is_none(),
                self.parked.is_some() && self.exited.is_some(),
            ),
            _ => (false, false),
        };
        if self.next_round != round + 1 || !worker_ok || !wait_ok || !tickets_ok {
            return Err("idle callback state mismatch");
        }
        Ok(())
    }

    fn discharge(
        &mut self,
        worker: ThreadId,
        exit: bool,
        expected: Option<RunTicket>,
    ) -> Result<RunTicket, &'static str> {
        let wait = self.wait.take().ok_or("idle callback missing armed wait")?;
        let notified = matches!(wait.recheck(), Ok(Some(WaitOutcome::Notified)));
        drop(wait);
        if !notified {
            return Err("idle recheck did not report notified");
        }
        let mut ticket = None;
        let mut invalid = false;
        let count = self.session.run_ready(
            LANE,
            1,
            || NOW,
            |claimed| {
                invalid |= ticket.is_some()
                    || !valid_ticket(claimed)
                    || std::thread::current().id() != worker
                    || expected.is_some_and(|parked| !fresh_same_epoch(claimed, parked));
                ticket = Some(claimed);
                if exit {
                    Disposition::Exit
                } else {
                    Disposition::Park
                }
            },
        );
        if invalid || count != 1 {
            return Err("idle run_ready ticket or count mismatch");
        }
        ticket.ok_or("idle run_ready produced no ticket")
    }
}

pub(super) struct Owner {
    group: Option<DispatchGroup>,
    task: Option<DispatchTask>,
    unrelated: Option<IdleWait>,
    probe: ProbeHandle,
}

impl Owner {
    pub(super) fn start() -> Result<Self, &'static str> {
        let session = Arc::new(DispatchSession::default());
        let group = session
            .create_group(GROUP_ID)
            .ok_or("idle create_group rejected")?;
        let Some(unrelated) = session.arm_idle(UNRELATED_LANE, NOW) else {
            let _ = group.close();
            return Err("unrelated lane idle arm rejected");
        };
        let probe: ProbeHandle = Arc::new(Mutex::new(Some(Probe {
            session,
            owner: std::thread::current().id(),
            worker: None,
            next_round: 1,
            wait: None,
            parked: None,
            exited: None,
            error: None,
        })));
        let owner = Self {
            group: Some(group),
            task: None,
            unrelated: Some(unrelated),
            probe,
        };
        owner.check_unrelated()?;
        Ok(owner)
    }

    pub(super) fn probe(&self) -> ProbeHandle {
        Arc::clone(&self.probe)
    }

    fn check_unrelated(&self) -> Result<(), &'static str> {
        let unrelated = self
            .unrelated
            .as_ref()
            .ok_or("unrelated idle handle missing")?;
        if matches!(unrelated.recheck(), Ok(None)) {
            Ok(())
        } else {
            Err("unrelated idle lane was not left unnotified")
        }
    }

    pub(super) fn after_round(&mut self, round: u32) -> Result<(), &'static str> {
        self.check_unrelated()?;
        {
            let guard = self.probe.lock().map_err(|_| "idle probe lock poisoned")?;
            guard
                .as_ref()
                .ok_or("idle probe state missing")?
                .evidence_ok(round)?;
        }
        match round {
            1 => {
                if self.task.is_some() {
                    return Err("idle task already admitted");
                }
                let group = self.group.as_ref().ok_or("idle group missing")?;
                let spec = ReadySpec {
                    allowed: 1u64 << LANE,
                    rank: 100,
                    since: NOW,
                    order: 0,
                };
                self.task = Some(
                    group
                        .admit(TID, ENGINE, spec)
                        .ok_or("could not admit pinned idle task")?,
                );
            }
            2 => {
                let task = self.task.as_ref().ok_or("idle task missing for wake")?;
                if !task.wake(NOW) || task.wake(NOW) {
                    return Err("idle wake was not accepted exactly once");
                }
            }
            3 => {
                let task = self
                    .task
                    .as_ref()
                    .ok_or("idle task missing for exit wake")?;
                if task.wake(NOW) {
                    return Err("post-exit idle wake was accepted");
                }
            }
            _ => return Err("unexpected idle owner round"),
        }
        self.check_unrelated()
    }

    fn take_probe(&mut self) -> Option<Probe> {
        self.probe.lock().ok().and_then(|mut guard| guard.take())
    }

    fn release(&mut self) -> bool {
        let _ = self.take_probe();
        if let Some(task) = self.task.take() {
            let _ = task.close();
        }
        drop(self.unrelated.take());
        self.group
            .take()
            .is_some_and(|group| group.close() && !group.close())
    }

    pub(super) fn finish(mut self) -> Result<(), &'static str> {
        self.check_unrelated()?;
        let taken = self.take_probe();
        let probe_error = taken
            .as_ref()
            .map_or(Some("idle probe state missing"), |probe| probe.error);
        let leftover = taken.as_ref().is_some_and(|probe| probe.wait.is_some());
        drop(taken);
        let closed = self.release();
        if let Some(error) = probe_error {
            return Err(error);
        }
        if leftover || !closed {
            return Err(if leftover {
                "idle probe left an armed wait"
            } else {
                "idle group close mismatch"
            });
        }
        Ok(())
    }
}

impl Drop for Owner {
    fn drop(&mut self) {
        let _ = self.release();
    }
}

pub(super) fn on_resume(shared: &ProbeHandle, round: u32) {
    let Some(mut probe) = shared.lock().ok().and_then(|mut guard| guard.take()) else {
        return;
    };
    if probe.error.is_none() {
        probe.error = probe.advance(round).err();
    }
    if let Ok(mut guard) = shared.lock() {
        if guard.is_none() {
            *guard = Some(probe);
        }
    }
}
