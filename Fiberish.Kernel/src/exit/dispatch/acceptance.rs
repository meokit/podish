//! B30g acceptance tests for Rust-owned ready admission and execution.
//!
//! Each test owns one `ExitCoordinator` session. Callbacks run outside the
//! session mutex; the hosted test drives the same session from real
//! `NativePool` lane threads.

use super::Disposition;
use crate::exit::{
    fk_exit_group_close, fk_exit_group_register, fk_exit_task_close, fk_exit_task_register,
    ExitCoordinator, TaskKey,
};
use crate::mm_lifetime::{
    fk_mm_lifetime_active, fk_mm_lifetime_pending, fk_mm_lifetime_released, fk_mm_lifetime_retire,
    fk_mm_lifetime_retired, fk_mm_lifetime_try_take, MemoryLifetime,
};
use crate::resident::execution::RunTicket;
use crate::scheduler::ReadySpec;
use crate::task::{fk_process_write, Process, Task};
use std::sync::{Arc, Condvar, Mutex};
use std::thread::{self, JoinHandle, ThreadId};
use std::time::{Duration, Instant};

#[cfg(not(target_arch = "wasm32"))]
use crate::resident::{DispatchSession, NativePool, StepHandler, StepOutcome};

const NOW: i64 = 0;
const WAIT: Duration = Duration::from_secs(5);

struct Waiter<T> {
    value: Mutex<T>,
    changed: Condvar,
}

impl<T> Waiter<T> {
    fn new(value: T) -> Arc<Self> {
        Arc::new(Self {
            value: Mutex::new(value),
            changed: Condvar::new(),
        })
    }

    fn update<R>(&self, update: impl FnOnce(&mut T) -> R) -> R {
        let mut value = self.value.lock().unwrap();
        let result = update(&mut value);
        self.changed.notify_all();
        result
    }

    fn inspect<R>(&self, inspect: impl FnOnce(&T) -> R) -> R {
        let value = self.value.lock().unwrap();
        inspect(&value)
    }

    fn wait_until(&self, timeout: Duration, mut ready: impl FnMut(&T) -> bool) -> bool {
        let deadline = Instant::now() + timeout;
        let mut value = self.value.lock().unwrap();
        loop {
            if ready(&value) {
                return true;
            }
            let Some(remaining) = deadline.checked_duration_since(Instant::now()) else {
                return false;
            };
            let (next, _) = self.changed.wait_timeout(value, remaining).unwrap();
            value = next;
        }
    }
}

impl Waiter<bool> {
    fn open(&self) {
        self.update(|flag| *flag = true);
    }

    fn wait_open(&self, timeout: Duration) -> bool {
        self.wait_until(timeout, |flag| *flag)
    }
}

struct OpenOnDrop(Arc<Waiter<bool>>);

impl Drop for OpenOnDrop {
    fn drop(&mut self) {
        self.0.open();
    }
}

fn new_task(tgid: i32, tid: i32) -> Arc<Task> {
    let process = Process::default();
    let _ = fk_process_write(&process, 0, tgid);
    Arc::new(Task::new(&process, tid))
}

fn ready(allowed: u64, rank: i32, order: i64) -> ReadySpec {
    ReadySpec {
        allowed,
        rank,
        since: NOW,
        order,
    }
}

fn assert_ticket(ticket: RunTicket, tid: i32, epoch: u64, engine: u64, lane: u32) {
    assert_eq!(ticket.tid(), tid);
    assert_eq!(ticket.epoch(), epoch);
    assert_eq!(ticket.engine(), engine);
    assert_eq!(ticket.lane(), lane);
    assert_ne!(ticket.generation(), 0);
}

fn run_once(
    coord: &ExitCoordinator,
    lane: u32,
    expected: &Arc<Task>,
    disposition: Disposition,
) -> RunTicket {
    let mut ticket = None;
    assert!(coord.run_one(lane, NOW, |current_ticket, current| {
        assert!(std::ptr::eq(current, expected.as_ref()));
        ticket = Some(current_ticket);
        disposition
    }));
    ticket.expect("run_one returned true without a callback")
}

fn no_run(coord: &ExitCoordinator, lane: u32) -> bool {
    !coord.run_one(lane, NOW, |_, _| Disposition::Exit)
}

struct Fixture {
    coord: Arc<ExitCoordinator>,
    tgid: i32,
    group: u64,
}

impl Fixture {
    fn new(tgid: i32) -> Self {
        Self::on(Arc::new(ExitCoordinator::default()), tgid)
    }

    fn on(coord: Arc<ExitCoordinator>, tgid: i32) -> Self {
        let group = fk_exit_group_register(&coord, tgid);
        assert_ne!(group, 0);
        Self { coord, tgid, group }
    }

    fn task(&self, tid: i32) -> Arc<Task> {
        new_task(self.tgid, tid)
    }

    fn register(&self, tid: i32) -> TaskKey {
        let epoch = fk_exit_task_register(&self.coord, tid, self.tgid, self.group);
        assert_ne!(epoch, 0);
        TaskKey { tid, epoch }
    }

    fn bind(
        &self,
        key: TaskKey,
        task: &Arc<Task>,
        engine: u64,
        mm: &Arc<MemoryLifetime>,
        spec: ReadySpec,
    ) -> bool {
        self.coord
            .bind_ready(key, Arc::clone(task), engine, Arc::clone(mm), spec)
    }

    fn add(
        &self,
        tid: i32,
        engine: u64,
        spec: ReadySpec,
    ) -> (TaskKey, Arc<Task>, Arc<MemoryLifetime>) {
        let key = self.register(tid);
        let task = self.task(tid);
        let mm = Arc::new(MemoryLifetime::default());
        assert!(self.bind(key, &task, engine, &mm, spec));
        (key, task, mm)
    }
}

#[derive(Clone, Copy, Debug, Default)]
struct HeldObs {
    ticket: Option<RunTicket>,
    task_matches: bool,
    released: bool,
}

struct Held {
    entered: Arc<Waiter<bool>>,
    release: Arc<Waiter<bool>>,
    observed: Arc<Waiter<HeldObs>>,
    handle: Option<JoinHandle<bool>>,
}

impl Held {
    fn wait_ticket(&self) -> RunTicket {
        assert!(self.entered.wait_open(WAIT), "held callback did not start");
        let observed = self.observed.inspect(|observed| *observed);
        assert!(observed.task_matches, "held callback ran another task");
        observed.ticket.expect("held callback recorded no ticket")
    }

    fn join(mut self) {
        self.release.open();
        let ran = self.handle.take().unwrap().join().unwrap();
        assert!(ran, "held run_one did not execute");
        assert!(
            self.observed.inspect(|observed| observed.released),
            "held callback timed out waiting for release"
        );
    }
}

impl Drop for Held {
    fn drop(&mut self) {
        self.release.open();
        if let Some(handle) = self.handle.take() {
            let _ = handle.join();
        }
    }
}

fn hold(
    coord: Arc<ExitCoordinator>,
    lane: u32,
    task: Arc<Task>,
    after: impl FnOnce() -> Disposition + Send + 'static,
) -> Held {
    let entered = Waiter::new(false);
    let release = Waiter::new(false);
    let observed = Waiter::new(HeldObs::default());
    let handle = {
        let entered = Arc::clone(&entered);
        let release = Arc::clone(&release);
        let observed = Arc::clone(&observed);
        thread::spawn(move || {
            coord.run_one(lane, NOW, move |ticket, current| {
                observed.update(|observed| {
                    observed.ticket = Some(ticket);
                    observed.task_matches = std::ptr::eq(current, task.as_ref());
                });
                entered.open();
                let released = release.wait_open(WAIT);
                observed.update(|observed| observed.released = released);
                after()
            })
        })
    };
    Held {
        entered,
        release,
        observed,
        handle: Some(handle),
    }
}

#[test]
fn bind_validates_lifecycle_identity_engine_mask_and_once() {
    let fixture = Fixture::new(10);
    let key_one = fixture.register(1);
    let key_two = fixture.register(2);
    let task_one = fixture.task(1);
    let task_two = fixture.task(2);
    let mm = Arc::new(MemoryLifetime::default());
    let stale = TaskKey {
        tid: 1,
        epoch: key_one.epoch + 1,
    };
    let crossed = TaskKey {
        tid: 2,
        epoch: key_one.epoch,
    };

    assert!(!fixture.coord.bind_ready(
        stale,
        Arc::clone(&task_one),
        1,
        Arc::clone(&mm),
        ready(1, 0, 0),
    ));
    assert!(!fixture.coord.bind_ready(
        crossed,
        Arc::clone(&task_two),
        1,
        Arc::clone(&mm),
        ready(1, 0, 0),
    ));
    assert!(!fixture.coord.bind_ready(
        key_one,
        new_task(10, 2),
        1,
        Arc::clone(&mm),
        ready(1, 0, 0),
    ));
    assert!(!fixture.coord.bind_ready(
        key_one,
        new_task(11, 1),
        1,
        Arc::clone(&mm),
        ready(1, 0, 0),
    ));
    assert!(!fixture.bind(key_one, &task_one, 0, &mm, ready(1, 0, 0)));
    assert!(!fixture.bind(key_one, &task_one, 1, &mm, ready(0, 0, 0)));

    assert!(fixture.bind(key_one, &task_one, 1, &mm, ready(1, 0, 0)));
    assert!(!fixture.bind(key_one, &task_one, 1, &mm, ready(1, 0, 0)));
    assert!(!fixture.bind(key_one, &task_one, 2, &mm, ready(1, 0, 0)));

    let mm_two = Arc::new(MemoryLifetime::default());
    assert!(!fixture.bind(key_two, &task_two, 1, &mm_two, ready(1, 0, 0)));
    assert!(fixture.bind(key_two, &task_two, 2, &mm_two, ready(1, 0, 0)));
}

#[derive(Clone, Copy, Debug)]
struct RaceWin {
    thread: ThreadId,
    ticket: RunTicket,
    task_matches: bool,
}

#[derive(Default)]
struct RaceLog {
    callbacks: usize,
    failures: usize,
    winner: Option<RaceWin>,
}

#[test]
fn concurrent_claim_runs_once_across_both_affine_lanes() {
    const WORKERS: usize = 8;
    let fixture = Fixture::new(100);
    let (key, task, _) = fixture.add(1, 1, ready(0b11, 0, 0));
    let start = Waiter::new(false);
    let release = Waiter::new(false);
    let log = Waiter::new(RaceLog::default());

    let mut workers = Vec::with_capacity(WORKERS);
    for worker in 0..WORKERS {
        let coord = Arc::clone(&fixture.coord);
        let task = Arc::clone(&task);
        let start = Arc::clone(&start);
        let release = Arc::clone(&release);
        let log = Arc::clone(&log);
        let lane = u32::try_from(worker % 2).unwrap();
        workers.push(thread::spawn(move || {
            let thread_id = thread::current().id();
            if !start.wait_open(WAIT) {
                return (thread_id, lane, false);
            }
            let ran = coord.run_one(lane, NOW, |ticket, current| {
                log.update(|log| {
                    log.callbacks += 1;
                    log.winner = Some(RaceWin {
                        thread: thread_id,
                        ticket,
                        task_matches: std::ptr::eq(current, task.as_ref()),
                    });
                });
                assert!(release.wait_open(WAIT), "race holder release");
                Disposition::Exit
            });
            if !ran {
                log.update(|log| log.failures += 1);
            }
            (thread_id, lane, ran)
        }));
    }
    let _start_guard = OpenOnDrop(Arc::clone(&start));
    let _release_guard = OpenOnDrop(Arc::clone(&release));
    start.open();
    assert!(
        log.wait_until(WAIT, |log| log.callbacks >= 1),
        "no worker claimed the task"
    );
    assert!(
        log.wait_until(WAIT, |log| log.failures == WORKERS - 1),
        "more than one worker claimed the running task"
    );
    assert_eq!(log.inspect(|log| log.callbacks), 1);
    assert_eq!(log.inspect(|log| log.callbacks + log.failures), WORKERS);
    release.open();

    let outcomes: Vec<_> = workers
        .into_iter()
        .map(|worker| worker.join().unwrap())
        .collect();
    assert_eq!(outcomes.iter().filter(|(_, _, ran)| *ran).count(), 1);
    assert!(outcomes.iter().any(|(_, lane, _)| *lane == 0));
    assert!(outcomes.iter().any(|(_, lane, _)| *lane == 1));
    let winner = log.inspect(|log| log.winner).expect("winner");
    let (thread_id, lane, _) = *outcomes
        .iter()
        .find(|(_, _, ran)| *ran)
        .expect("one successful run");
    assert_eq!(winner.thread, thread_id);
    assert_eq!(winner.ticket.lane(), lane);
    assert!(winner.task_matches);
    assert_ticket(winner.ticket, 1, key.epoch, 1, lane);
    assert!(no_run(&fixture.coord, 0));
    assert!(no_run(&fixture.coord, 1));
}

#[test]
fn requeue_places_equal_priority_task_at_tail() {
    let fixture = Fixture::new(200);
    let (key_one, task_one, _) = fixture.add(1, 21, ready(1, 0, 0));
    let (key_two, task_two, _) = fixture.add(2, 22, ready(1, 0, 0));
    let (key_three, task_three, _) = fixture.add(3, 23, ready(1, 0, 0));
    let keys = [key_one, key_two, key_three];
    let engines = [21, 22, 23];
    let tasks = [task_one, task_two, task_three];

    let mut order = Vec::with_capacity(4);
    let mut first_task_runs = 0;
    for _ in 0..4 {
        assert!(fixture.coord.run_one(0, NOW, |ticket, current| {
            let index = usize::try_from(ticket.tid()).unwrap() - 1;
            assert_eq!(ticket.epoch(), keys[index].epoch);
            assert_eq!(ticket.engine(), engines[index]);
            assert_eq!(ticket.lane(), 0);
            assert!(std::ptr::eq(current, tasks[index].as_ref()));
            order.push(ticket.tid());
            if ticket.tid() == 1 {
                first_task_runs += 1;
                if first_task_runs == 1 {
                    return Disposition::Requeue;
                }
            }
            Disposition::Exit
        }));
    }
    assert!(no_run(&fixture.coord, 0));
    assert_eq!(order, vec![1, 2, 3, 1]);
    assert_eq!(first_task_runs, 2);
}

#[test]
fn affinity_lane_occupancy_and_park_wake_release_resources() {
    let fixture = Fixture::new(300);
    // B has the lower rank and is queued first; A has the higher rank and a
    // later order. Rank is the primary key, so A must win.
    let (key_b, task_b, _) = fixture.add(2, 12, ready(1 << 2, 0, 0));
    let (key_a, task_a, _) = fixture.add(1, 11, ready(1 << 2, 10, 1));
    let key_c = fixture.register(3);
    let task_c = fixture.task(3);
    let mm_c = Arc::new(MemoryLifetime::default());

    assert!(no_run(&fixture.coord, 0));
    assert!(no_run(&fixture.coord, 1));

    let held = hold(Arc::clone(&fixture.coord), 2, Arc::clone(&task_a), || {
        Disposition::Park
    });
    let claim_a = held.wait_ticket();
    assert_ticket(claim_a, 1, key_a.epoch, 11, 2);

    // B remains ready on lane two, but the active callback vetoes the lane.
    assert!(no_run(&fixture.coord, 2));
    assert!(!fixture.bind(key_c, &task_c, 11, &mm_c, ready(1 << 2, 0, 0)));

    held.join();
    let claim_b = run_once(&fixture.coord, 2, &task_b, Disposition::Exit);
    assert_ticket(claim_b, 2, key_b.epoch, 12, 2);
    assert!(no_run(&fixture.coord, 2));

    assert!(fixture.coord.wake_parked(key_a, NOW));
    assert!(!fixture.coord.wake_parked(key_a, NOW));
    let claim_a2 = run_once(&fixture.coord, 2, &task_a, Disposition::Exit);
    assert_ticket(claim_a2, 1, key_a.epoch, 11, 2);
    assert!(no_run(&fixture.coord, 2));

    assert!(fixture.bind(key_c, &task_c, 11, &mm_c, ready(1 << 2, 0, 0)));
    let claim_c = run_once(&fixture.coord, 2, &task_c, Disposition::Exit);
    assert_ticket(claim_c, 3, key_c.epoch, 11, 2);
    assert!(no_run(&fixture.coord, 2));
}

#[test]
fn task_close_while_running_recycles_tid_without_stale_overwrite() {
    let fixture = Fixture::new(400);
    let (old_key, old_task, _) = fixture.add(1, 101, ready(0b11, 0, 0));
    let (sibling_key, sibling_task, _) = fixture.add(2, 102, ready(0b10, 10, 1));

    let held = hold(Arc::clone(&fixture.coord), 0, Arc::clone(&old_task), || {
        Disposition::Requeue
    });
    let old_ticket = held.wait_ticket();
    assert_ticket(old_ticket, 1, old_key.epoch, 101, 0);

    assert_eq!(fk_exit_task_close(&fixture.coord, 1, old_key.epoch), 1);
    assert!(!fixture.bind(
        old_key,
        &old_task,
        103,
        &Arc::new(MemoryLifetime::default()),
        ready(0b11, 0, 0),
    ));
    assert!(!fixture.coord.wake_parked(old_key, NOW));

    let sibling_ticket = run_once(&fixture.coord, 1, &sibling_task, Disposition::Exit);
    assert_ticket(sibling_ticket, 2, sibling_key.epoch, 102, 1);

    let new_epoch = fk_exit_task_register(&fixture.coord, 1, fixture.tgid, fixture.group);
    assert_ne!(new_epoch, 0);
    assert_ne!(new_epoch, old_key.epoch);
    let new_key = TaskKey {
        tid: 1,
        epoch: new_epoch,
    };
    let new_task = fixture.task(1);
    let new_mm = Arc::new(MemoryLifetime::default());
    assert!(!fixture.bind(new_key, &new_task, 101, &new_mm, ready(0b11, 0, 0)));
    assert!(fixture.bind(new_key, &new_task, 103, &new_mm, ready(0b11, 0, 0)));
    assert!(no_run(&fixture.coord, 0));
    let replacement_ticket = run_once(&fixture.coord, 1, &new_task, Disposition::Park);
    assert_ticket(replacement_ticket, 1, new_epoch, 103, 1);
    assert!(!fixture.coord.wake_parked(old_key, NOW));

    held.join();
    assert!(!fixture.coord.wake_parked(old_key, NOW));
    assert!(fixture.coord.wake_parked(new_key, NOW));
    assert!(!fixture.coord.wake_parked(new_key, NOW));
    let migrated = run_once(&fixture.coord, 0, &new_task, Disposition::Exit);
    assert_ticket(migrated, 1, new_epoch, 103, 0);
    assert_ne!(migrated.generation(), old_ticket.generation());
    assert!(no_run(&fixture.coord, 0));
    assert!(no_run(&fixture.coord, 1));
}

#[test]
fn group_close_while_running_invalidates_members_but_other_groups_progress() {
    let coord = Arc::new(ExitCoordinator::default());
    let group_a = Fixture::on(Arc::clone(&coord), 500);
    let group_b = Fixture::on(coord, 600);
    let (held_key, held_task, _) = group_a.add(10, 201, ready(0b11, 0, 0));
    let (member_key, member_task, _) = group_a.add(11, 202, ready(0b10, 0, 0));
    let (other_key, other_task, _) = group_b.add(12, 203, ready(0b10, 0, 0));

    let held = hold(
        Arc::clone(&group_a.coord),
        0,
        Arc::clone(&held_task),
        || Disposition::Exit,
    );
    let held_ticket = held.wait_ticket();
    assert_ticket(held_ticket, 10, held_key.epoch, 201, 0);

    assert_eq!(fk_exit_group_close(&group_a.coord, 500, group_a.group), 2);
    assert!(!group_a.bind(
        member_key,
        &member_task,
        999,
        &Arc::new(MemoryLifetime::default()),
        ready(0b10, 0, 0),
    ));
    assert!(!group_a.coord.wake_parked(member_key, NOW));
    assert!(!group_a.coord.wake_parked(held_key, NOW));

    let other_ticket = run_once(&group_b.coord, 1, &other_task, Disposition::Exit);
    assert_ticket(other_ticket, 12, other_key.epoch, 203, 1);
    assert!(no_run(&group_a.coord, 1));

    let next_group = fk_exit_group_register(&group_a.coord, 500);
    assert_ne!(next_group, 0);
    assert_ne!(next_group, group_a.group);
    let new_epoch = fk_exit_task_register(&group_a.coord, 10, 500, next_group);
    assert_ne!(new_epoch, 0);
    assert_ne!(new_epoch, held_key.epoch);
    let new_key = TaskKey {
        tid: 10,
        epoch: new_epoch,
    };
    let new_task = group_a.task(10);
    let new_mm = Arc::new(MemoryLifetime::default());
    assert!(!group_a.bind(new_key, &new_task, 201, &new_mm, ready(0b11, 0, 0)));
    assert!(group_a.bind(new_key, &new_task, 204, &new_mm, ready(0b11, 0, 0)));
    assert!(no_run(&group_a.coord, 0));
    let replacement_ticket = run_once(&group_a.coord, 1, &new_task, Disposition::Exit);
    assert_ticket(replacement_ticket, 10, new_epoch, 204, 1);

    held.join();
    assert!(no_run(&group_a.coord, 0));
    assert!(no_run(&group_a.coord, 1));
}

#[test]
fn memory_lifetime_guard_covers_callback_and_blocks_retirement() {
    let fixture = Fixture::new(700);
    let (key, task, mm) = fixture.add(1, 31, ready(1, 0, 0));
    assert_eq!(fk_mm_lifetime_active(&mm), 0);
    let mm_ptr = Arc::as_ptr(&mm);

    let held = hold(Arc::clone(&fixture.coord), 0, Arc::clone(&task), || {
        Disposition::Park
    });
    let ticket = held.wait_ticket();
    assert_ticket(ticket, 1, key.epoch, 31, 0);
    assert_eq!(fk_mm_lifetime_active(&mm), 1);
    assert_eq!(fk_mm_lifetime_retired(&mm), 0);

    let mut output = [0u64; 1];
    unsafe {
        assert_eq!(fk_mm_lifetime_retire(mm_ptr, 77, 0, 0), 1);
        assert_eq!(
            fk_mm_lifetime_try_take(mm_ptr, output.as_mut_ptr(), output.len()),
            0
        );
    }
    assert_eq!(fk_mm_lifetime_pending(&mm), 1);
    assert_eq!(fk_mm_lifetime_retired(&mm), 1);
    assert_eq!(fk_mm_lifetime_released(&mm), 0);

    held.join();
    assert_eq!(fk_mm_lifetime_active(&mm), 0);
    assert_eq!(fk_mm_lifetime_pending(&mm), 1);
    assert_eq!(
        unsafe { fk_mm_lifetime_try_take(mm_ptr, output.as_mut_ptr(), output.len()) },
        1
    );
    assert_eq!(output[0], 77);
    assert_eq!(fk_mm_lifetime_pending(&mm), 0);
    assert_eq!(fk_mm_lifetime_retired(&mm), 1);
    assert_eq!(fk_mm_lifetime_released(&mm), 1);

    assert!(fixture.coord.wake_parked(key, NOW));
    assert!(!fixture.coord.wake_parked(key, NOW));
}

#[cfg(not(target_arch = "wasm32"))]
#[derive(Clone, Copy)]
struct ApiHeld {
    ticket: RunTicket,
    thread: ThreadId,
}

#[cfg(not(target_arch = "wasm32"))]
#[derive(Clone)]
struct ApiFree {
    lane: u32,
    calls: u32,
    tickets: Vec<RunTicket>,
    thread: ThreadId,
}

#[cfg(not(target_arch = "wasm32"))]
#[derive(Clone, Default)]
struct ApiLog {
    handlers: Vec<(u32, ThreadId)>,
    held: Option<ApiHeld>,
    held_calls: u32,
    held_waited: bool,
    free: Vec<ApiFree>,
    finished: Vec<u32>,
}

#[cfg(not(target_arch = "wasm32"))]
struct ApiState {
    session: Arc<DispatchSession>,
    held_entered: Arc<Waiter<bool>>,
    log: Arc<Waiter<ApiLog>>,
}

#[cfg(not(target_arch = "wasm32"))]
fn assert_api_ticket(ticket: RunTicket, tid: i32, engine: u64, lane: u32) {
    assert_eq!(ticket.tid(), tid);
    assert_eq!(ticket.engine(), engine);
    assert_eq!(ticket.lane(), lane);
    assert_ne!(ticket.epoch(), 0);
    assert_ne!(ticket.generation(), 0);
}

#[cfg(not(target_arch = "wasm32"))]
#[test]
fn resident_dispatch_runs_free_lanes_while_lane_zero_is_held() {
    for lanes in [2usize, 4] {
        let session = Arc::new(DispatchSession::default());
        let group = session.create_group(900).expect("group");
        assert!(session.create_group(900).is_none());
        let _held_task = group.admit(1, 1000, ready(1, 0, 0)).expect("held task");
        let mut free_tasks = Vec::new();
        for lane in 1..lanes {
            let lane = u32::try_from(lane).unwrap();
            let engine = 2000 + u64::from(lane) * 2;
            let first = group
                .admit(
                    10 * i32::try_from(lane).unwrap() + 1,
                    engine,
                    ready(1u64 << lane, 10, 0),
                )
                .expect("first free task");
            let second = group
                .admit(
                    10 * i32::try_from(lane).unwrap() + 2,
                    engine + 1,
                    ready(1u64 << lane, 0, 1),
                )
                .expect("second free task");
            free_tasks.push((lane, first, second));
        }
        let free_workers = lanes - 1;
        let state = Arc::new(ApiState {
            session: Arc::clone(&session),
            held_entered: Waiter::new(false),
            log: Waiter::new(ApiLog::default()),
        });
        let handler_state = Arc::clone(&state);
        let handler: Arc<StepHandler> = Arc::new(move |lane, _step| {
            let lane_thread = thread::current().id();
            handler_state
                .log
                .update(|log| log.handlers.push((lane, lane_thread)));
            if lane == 0 {
                let calls = handler_state.session.run_ready(
                    0,
                    1,
                    || NOW,
                    |ticket| {
                        handler_state.log.update(|log| {
                            log.held = Some(ApiHeld {
                                ticket,
                                thread: thread::current().id(),
                            })
                        });
                        handler_state.held_entered.open();
                        let waited = handler_state.log.wait_until(WAIT, |log| {
                            log.free.len() == free_workers
                                && log.free.iter().all(|record| record.calls == 2)
                        });
                        handler_state.log.update(|log| log.held_waited = waited);
                        Disposition::Exit
                    },
                );
                handler_state.log.update(|log| log.held_calls = calls);
            } else {
                assert!(
                    handler_state.held_entered.wait_open(WAIT),
                    "held callback did not start"
                );
                let mut tickets = Vec::with_capacity(2);
                let mut callback_thread = None;
                let calls = handler_state.session.run_ready(
                    lane,
                    2,
                    || NOW,
                    |ticket| {
                        let current = thread::current().id();
                        if let Some(first) = callback_thread {
                            assert_eq!(first, current);
                        } else {
                            callback_thread = Some(current);
                        }
                        tickets.push(ticket);
                        if tickets.len() == 1 {
                            Disposition::Park
                        } else {
                            Disposition::Exit
                        }
                    },
                );
                handler_state.log.update(|log| {
                    log.free.push(ApiFree {
                        lane,
                        calls,
                        tickets,
                        thread: callback_thread.unwrap_or_else(|| thread::current().id()),
                    })
                });
            }
            handler_state.log.update(|log| log.finished.push(lane));
            StepOutcome::Complete
        });

        let pool = NativePool::start(lanes, 0, "b30 dispatch API", handler).unwrap();
        for lane in 0..lanes {
            assert!(pool.submit(lane, lane));
        }
        assert!(
            state
                .log
                .wait_until(WAIT, |log| log.finished.len() == lanes),
            "hosted workers did not finish"
        );
        assert!(pool.shutdown().is_ok());

        let log = state.log.inspect(|log| log.clone());
        assert_eq!(log.handlers.len(), lanes);
        let lane_count = u32::try_from(lanes).unwrap();
        let mut finished = log.finished.clone();
        finished.sort_unstable();
        assert_eq!(finished, (0..lane_count).collect::<Vec<_>>());

        let caller = thread::current().id();
        let unique_threads: std::collections::HashSet<_> =
            log.handlers.iter().map(|(_, thread)| *thread).collect();
        assert_eq!(unique_threads.len(), lanes);
        let handler_thread = |lane: u32| {
            log.handlers
                .iter()
                .find(|(seen_lane, _)| *seen_lane == lane)
                .expect("lane handler")
                .1
        };
        for lane in 0..lane_count {
            assert_ne!(handler_thread(lane), caller);
        }

        let held = log.held.expect("held callback");
        assert_api_ticket(held.ticket, 1, 1000, 0);
        assert_eq!(held.thread, handler_thread(0));
        assert_eq!(log.held_calls, 1);
        assert!(log.held_waited);
        assert_eq!(log.free.len(), free_workers);

        for record in &log.free {
            assert_eq!(record.calls, 2);
            assert_eq!(record.tickets.len(), 2);
            let tid_base = 10 * i32::try_from(record.lane).unwrap();
            let engine = 2000 + u64::from(record.lane) * 2;
            assert_api_ticket(record.tickets[0], tid_base + 1, engine, record.lane);
            assert_api_ticket(record.tickets[1], tid_base + 2, engine + 1, record.lane);
            assert_ne!(
                record.tickets[0].generation(),
                record.tickets[1].generation()
            );
            assert_eq!(record.thread, handler_thread(record.lane));
        }

        for (_lane, first, second) in &free_tasks {
            assert!(first.wake(NOW));
            assert!(!first.wake(NOW));
            assert!(!second.wake(NOW));
        }
        assert!(group.close());
        assert!(!group.close());
        let empty = session.create_group(901).expect("empty group");
        assert!(empty.close());
        assert!(!empty.close());
    }
}
