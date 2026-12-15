//! Public safe driver and capability plumbing for controlled Rust groups.
//! Lifecycle, readiness, execution claims and retirement belong to
//! `exit::dispatch` under the existing `ExitCoordinator` authority. These
//! handles bind capabilities to exact group/task epochs and drive bounded
//! callbacks without owning a second scheduler or state table.
use super::{ensure_group_locked, ExitCoordinator, TaskKey};
use crate::exit::dispatch::Disposition;
use crate::exit::{fk_exit_group_close, fk_exit_task_close, fk_exit_task_register};
use crate::mm_lifetime::MemoryLifetime;
use crate::resident::execution::RunTicket;
use crate::scheduler::ReadySpec;
use crate::task::{fk_process_write, Process, Task};
use std::sync::{Arc, Weak};

fn create_group_locked(coordinator: &ExitCoordinator, tgid: i32) -> Option<u64> {
    if tgid <= 0 {
        return None;
    }
    let mut state = coordinator.lock();
    if state.groups.contains_key(&tgid) {
        return None;
    }
    ensure_group_locked(&mut state, tgid)
}

/// Controlled Rust dispatch session. The coordinator is the single lifecycle
/// and execution authority; capabilities keep it alive but own no global state.
#[derive(Default)]
pub struct DispatchSession {
    coordinator: Arc<ExitCoordinator>,
}

impl DispatchSession {
    /// Create a Rust-only process group. An already live TGID is rejected.
    pub fn create_group(&self, tgid: i32) -> Option<DispatchGroup> {
        if tgid <= 0 {
            return None;
        }
        let process = Process::default();
        let _ = fk_process_write(&process, 0, tgid);
        let mm = Arc::new(MemoryLifetime::default());
        let epoch = create_group_locked(&self.coordinator, tgid)?;
        Some(DispatchGroup {
            coordinator: Arc::clone(&self.coordinator),
            tgid,
            epoch,
            process,
            mm,
        })
    }

    /// Drive bounded executions on one lane until a claim fails, the limit is
    /// reached or no task is eligible. The clock is called outside every lock.
    pub fn run_ready(
        &self,
        lane: u32,
        limit: u32,
        mut now: impl FnMut() -> i64,
        mut execute: impl FnMut(RunTicket) -> Disposition,
    ) -> u32 {
        let mut count = 0;
        while count < limit {
            let timestamp = now();
            let ran = self
                .coordinator
                .run_one(lane, timestamp, |ticket, _task| execute(ticket));
            if !ran {
                break;
            }
            count += 1;
        }
        count
    }
}

/// A process-group capability bound to one exact group epoch. Dropping it does
/// not close the group.
pub struct DispatchGroup {
    coordinator: Arc<ExitCoordinator>,
    tgid: i32,
    epoch: u64,
    process: Process,
    mm: Arc<MemoryLifetime>,
}

impl DispatchGroup {
    /// Register and admit one task into this live group. A failed bind rolls
    /// back only the exact epoch registered for this attempt.
    pub fn admit(&self, tid: i32, engine: u64, spec: ReadySpec) -> Option<DispatchTask> {
        if tid <= 0 {
            return None;
        }
        let task = Arc::new(Task::new(&self.process, tid));
        let epoch = fk_exit_task_register(&self.coordinator, tid, self.tgid, self.epoch);
        if epoch == 0 {
            return None;
        }
        let key = TaskKey { tid, epoch };
        if !self
            .coordinator
            .bind_ready(key, task, engine, Arc::clone(&self.mm), spec)
        {
            let _ = fk_exit_task_close(&self.coordinator, tid, epoch);
            return None;
        }
        Some(DispatchTask {
            coordinator: Arc::downgrade(&self.coordinator),
            key,
        })
    }

    /// Close this exact group epoch. The first valid close succeeds even when
    /// the group has no task members and invalidates all admitted tasks.
    pub fn close(&self) -> bool {
        fk_exit_group_close(&self.coordinator, self.tgid, self.epoch) >= 0
    }
}

/// A task capability bound to one exact task epoch. Dropping it does not close
/// the task. The weak session reference keeps stale handles from retaining the
/// coordinator or unrelated tasks and memory lifetimes after close/teardown.
pub struct DispatchTask {
    coordinator: Weak<ExitCoordinator>,
    key: TaskKey,
}

impl DispatchTask {
    /// Wake this exact parked task once and append it to the ready queue.
    pub fn wake(&self, now: i64) -> bool {
        let Some(coordinator) = self.coordinator.upgrade() else {
            return false;
        };
        coordinator.wake_parked(self.key, now)
    }

    /// Close this exact task epoch. Returns false for closed, stale, exited or
    /// replaced tasks, and when the owning session is already gone.
    pub fn close(&self) -> bool {
        let Some(coordinator) = self.coordinator.upgrade() else {
            return false;
        };
        fk_exit_task_close(&coordinator, self.key.tid, self.key.epoch) == 1
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::mm_lifetime::fk_mm_lifetime_active;

    fn spec(allowed: u64, rank: i32, since: i64, order: i64) -> ReadySpec {
        ReadySpec {
            allowed,
            rank,
            since,
            order,
        }
    }

    #[test]
    fn failed_admission_rolls_back_its_own_epoch() {
        let session = DispatchSession::default();
        let group = session.create_group(100).unwrap();

        assert!(group.admit(101, 0, spec(1, 10, 0, 0)).is_none());
        assert!(group.admit(102, 1, spec(0, 10, 0, 0)).is_none());
        let first = group.admit(101, 1, spec(1, 10, 0, 0)).unwrap();
        assert!(group.admit(102, 1, spec(1, 10, 0, 1)).is_none());
        let second = group.admit(102, 2, spec(1, 10, 0, 1)).unwrap();

        let mut seen = Vec::new();
        assert_eq!(
            session.run_ready(
                0,
                2,
                || 10,
                |ticket| {
                    seen.push((ticket.tid(), ticket.engine()));
                    assert_ne!(ticket.epoch(), 0);
                    Disposition::Exit
                }
            ),
            2
        );
        seen.sort_unstable();
        assert_eq!(seen, vec![(101, 1), (102, 2)]);
        assert!(!first.close());
        assert!(!second.close());
    }

    #[test]
    fn stale_group_and_task_capabilities_do_not_touch_replacement() {
        let session = DispatchSession::default();
        let empty = session.create_group(250).unwrap();
        assert!(empty.close());
        assert!(!empty.close());

        let group = session.create_group(200).unwrap();
        assert!(session.create_group(200).is_none());
        let old_task = group.admit(201, 7, spec(1, 10, 0, 0)).unwrap();
        let mut old_epoch = 0;
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 1,
                |ticket| {
                    old_epoch = ticket.epoch();
                    assert_eq!(ticket.tid(), 201);
                    assert_eq!(ticket.engine(), 7);
                    Disposition::Park
                }
            ),
            1
        );

        assert!(group.close());
        assert!(!group.close());
        assert!(!old_task.wake(2));
        assert!(!old_task.close());
        assert!(group.admit(202, 8, spec(1, 10, 0, 0)).is_none());

        let replacement_group = session.create_group(200).unwrap();
        assert!(!group.close());
        let replacement = replacement_group.admit(201, 9, spec(1, 10, 0, 0)).unwrap();
        assert!(!old_task.close());
        assert!(!old_task.wake(2));
        assert!(group.admit(201, 10, spec(1, 10, 0, 0)).is_none());

        let mut new_epoch = 0;
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 3,
                |ticket| {
                    assert_eq!(ticket.tid(), 201);
                    assert_eq!(ticket.engine(), 9);
                    new_epoch = ticket.epoch();
                    Disposition::Exit
                }
            ),
            1
        );
        assert_ne!(old_epoch, new_epoch);
        assert!(!replacement.close());
    }

    #[test]
    fn group_tasks_share_memory_lifetime_and_pin_it_during_each_callback() {
        let session = DispatchSession::default();
        let group = session.create_group(300).unwrap();
        let _first = group.admit(301, 1, spec(1, 10, 0, 5)).unwrap();
        let _second = group.admit(302, 2, spec(1, 10, 0, 5)).unwrap();
        assert_eq!(fk_mm_lifetime_active(group.mm.as_ref()), 0);

        let mut seen = Vec::new();
        assert_eq!(
            session.run_ready(
                0,
                2,
                || 10,
                |ticket| {
                    assert_eq!(fk_mm_lifetime_active(group.mm.as_ref()), 1);
                    seen.push(ticket.tid());
                    Disposition::Exit
                }
            ),
            2
        );
        assert_eq!(seen, vec![301, 302]);
        assert_eq!(fk_mm_lifetime_active(group.mm.as_ref()), 0);
    }

    #[test]
    fn run_ready_limits_zero_redispatch_and_wake() {
        let session = DispatchSession::default();
        let group = session.create_group(400).unwrap();
        let task = group.admit(401, 1, spec(1, 10, 0, 5)).unwrap();

        assert_eq!(
            session.run_ready(
                0,
                0,
                || panic!("zero limit must not read the clock"),
                |_| panic!("zero limit must not execute")
            ),
            0
        );

        let mut calls = 0;
        let mut seen = Vec::new();
        assert_eq!(
            session.run_ready(
                0,
                2,
                || 10,
                |ticket| {
                    calls += 1;
                    seen.push(ticket.tid());
                    if calls == 1 {
                        Disposition::Requeue
                    } else {
                        Disposition::Park
                    }
                }
            ),
            2
        );
        assert_eq!(seen, vec![401, 401]);
        assert_eq!(
            session.run_ready(0, 1, || 20, |_| panic!("parked task must not run")),
            0
        );
        assert!(task.wake(30));
        assert!(!task.wake(30));
        assert_eq!(
            session.run_ready(
                0,
                1,
                || 30,
                |ticket| {
                    assert_eq!(ticket.tid(), 401);
                    Disposition::Exit
                }
            ),
            1
        );
        assert!(!task.close());
    }

    #[test]
    fn requeue_is_fifo_among_equal_priority() {
        let session = DispatchSession::default();
        let group = session.create_group(500).unwrap();
        let _first = group.admit(501, 1, spec(1, 10, 0, 5)).unwrap();
        let _second = group.admit(502, 2, spec(1, 10, 0, 5)).unwrap();
        let mut calls = 0;
        let mut seen = Vec::new();
        assert_eq!(
            session.run_ready(
                0,
                2,
                || 10,
                |ticket| {
                    calls += 1;
                    seen.push(ticket.tid());
                    if calls == 1 {
                        Disposition::Requeue
                    } else {
                        Disposition::Park
                    }
                }
            ),
            2
        );
        assert_eq!(seen, vec![501, 502]);
    }

    #[test]
    fn task_handle_does_not_retain_session() {
        let task = {
            let session = DispatchSession::default();
            let group = session.create_group(600).unwrap();
            group.admit(601, 1, spec(1, 10, 0, 0)).unwrap()
        };
        assert!(!task.wake(10));
        assert!(!task.close());
    }
}
