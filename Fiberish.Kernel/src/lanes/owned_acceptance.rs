use super::*;
use crate::exit::{fk_exit_group_register, fk_exit_task_register_owned, ExitCoordinator};
use crate::futex::{
    fk_futex_drain, fk_futex_epoch, fk_futex_register, fk_futex_wake_parallel, Completion, Key,
};
use crate::task::{
    fk_process_write, fk_task_async_cancel, fk_task_async_park, fk_task_async_phase,
    fk_task_async_wake, fk_task_claim_ready, fk_task_new, fk_task_status, Process, Task,
    PHASE_CLAIMED, PHASE_NONE, PHASE_PARKED,
};
use std::sync::{mpsc, Arc};
use std::time::Duration;

const RACE_WAIT: Duration = Duration::from_secs(5);
const RUNNING: i32 = 1;
const WAITING: i32 = 2;

struct TaskHandle {
    task: Arc<Task>,
    tid: i32,
    epoch: u64,
    identity: u64,
}

impl TaskHandle {
    fn route(
        &self,
        ticket: u64,
        operation: i64,
        allowed: u64,
        preferred: i32,
        rank: i32,
        state: u64,
    ) -> OwnedRoute {
        OwnedRoute {
            ticket,
            allowed,
            preferred,
            rank,
            epoch: self.epoch,
            task: self.identity,
            state,
            operation,
            tid: self.tid,
            reserved: 0,
        }
    }
}

struct Fixture {
    coord: ExitCoordinator,
    table: Table,
    key: Key,
    handles: Vec<TaskHandle>,
}

impl Fixture {
    fn new(tgid: i32, tids: &[i32]) -> Self {
        let coord = ExitCoordinator::default();
        let process = Process::default();
        assert_eq!(fk_process_write(&process, 0, tgid), 0);
        let group = fk_exit_group_register(&coord, tgid);
        assert_ne!(group, 0);
        let mut handles = Vec::new();
        for &tid in tids {
            let raw = fk_task_new(&process, tid);
            assert!(!raw.is_null());
            // SAFETY: `raw` is the original factory pointer owning one strong
            // reference kept live until `register_owned` returns.
            let epoch = unsafe { fk_exit_task_register_owned(&coord, tid, tgid, group, raw) };
            assert_ne!(epoch, 0);
            // SAFETY: adopt the factory's original strong reference once.
            let task = unsafe { Arc::from_raw(raw) };
            let identity = Arc::as_ptr(&task) as usize as u64;
            handles.push(TaskHandle {
                task,
                tid,
                epoch,
                identity,
            });
        }
        Self {
            coord,
            table: Table::default(),
            key: Key::private(3, 0x5000),
            handles,
        }
    }

    fn arm(&self, index: usize) -> i64 {
        arm(&self.handles[index].task)
    }

    fn enqueue(&self, mask: u32) -> u64 {
        let epoch = fk_futex_epoch(&self.table, self.key);
        let mut ticket = 0;
        assert!(fk_futex_register(&self.table, self.key, mask, 0, epoch, &mut ticket) >= 0);
        assert_ne!(ticket, 0);
        ticket
    }

    fn begin(&self, routes: &[OwnedRoute], cpus: u32) -> i32 {
        // SAFETY: `routes` is a valid immutable slice for this call.
        let (table, coord) = (&self.table, &self.coord);
        unsafe { fk_lanes_begin_owned(table, coord, routes.as_ptr(), routes.len(), cpus) }
    }

    fn counts(&self) -> Vec<usize> {
        self.handles
            .iter()
            .map(|h| Arc::strong_count(&h.task))
            .collect()
    }
}

fn arm(task: &Task) -> i64 {
    assert_eq!(fk_task_claim_ready(task), 1);
    assert!(task.status.park());
    let operation = fk_task_async_park(task);
    assert!(operation > 0);
    assert_eq!(fk_task_status(task), WAITING);
    assert_eq!(fk_task_async_phase(task, operation), PHASE_PARKED);
    operation
}

fn drain_tickets(table: &Table, key: Key) -> Vec<u64> {
    let mut out = [Completion::default(); 8];
    let mut tickets = Vec::new();
    loop {
        // SAFETY: `out` is writable for 8 Completion records and `fk_futex_drain`
        // initializes the returned prefix while the scheduler owns the table.
        let n = unsafe { fk_futex_drain(table, key, out.as_mut_ptr(), 8) };
        assert!((0..=8).contains(&n));
        for item in &out[..n as usize] {
            // SAFETY: Completion is repr(C) and its documented first field is
            // the u64 ticket at offset zero for each initialized item.
            tickets.push(unsafe { std::ptr::from_ref(item).cast::<u64>().read() });
        }
        if n < 8 {
            return tickets;
        }
    }
}

fn ready(handle: &TaskHandle, ticket: u64, slot: i32, state: u64) -> OwnedReady {
    OwnedReady {
        ticket,
        slot,
        task: handle.identity,
        state,
    }
}

fn owned(handle: &TaskHandle, ticket: u64, slot: i32, state: u64) -> Option<LocalRoute> {
    Some(LocalRoute::Owned(ready(handle, ticket, slot, state)))
}

fn assert_drained(f: &Fixture, expected: Vec<u64>) {
    assert_eq!(drain_tickets(&f.table, f.key), expected);
    assert!(drain_tickets(&f.table, f.key).is_empty());
}

fn race<T: Send>(work: impl Fn(u32) -> T + Sync) -> [T; 2] {
    let work = &work;
    std::thread::scope(|scope| {
        let (ready_tx, ready_rx) = mpsc::sync_channel::<()>(2);
        let mut starts = Vec::new();
        let joins: Vec<_> = (0..2u32)
            .map(|cpu| {
                let (start_tx, start_rx) = mpsc::sync_channel::<()>(1);
                starts.push(start_tx);
                let ready = ready_tx.clone();
                scope.spawn(move || {
                    ready.try_send(()).expect("ready");
                    start_rx.recv_timeout(RACE_WAIT).expect("go");
                    work(cpu)
                })
            })
            .collect();
        drop(ready_tx);
        for _ in 0..2 {
            ready_rx.recv_timeout(RACE_WAIT).expect("ready fanin");
        }
        for start in starts {
            start.try_send(()).expect("release worker");
        }
        let mut joins = joins.into_iter().map(|join| join.join().expect("join"));
        [joins.next().unwrap(), joins.next().unwrap()]
    })
}

#[test]
fn owned_admission_and_active_plans() {
    let f = Fixture::new(7000, &[7001, 7002]);
    let (h0, h1) = (&f.handles[0], &f.handles[1]);
    let (op0, op1) = (f.arm(0), f.arm(1));
    let (t0, t1) = (f.enqueue(1), f.enqueue(2));
    let valid = [
        h0.route(t0, op0, 3, 0, 10, 0x101),
        h1.route(t1, op1, 3, 1, 5, 0x102),
    ];
    let base = f.counts();
    let rejected = |routes: &[OwnedRoute], cpus: u32| {
        assert_eq!(f.begin(routes, cpus), 0);
        assert_eq!(f.counts(), base);
    };
    // SAFETY: null is rejected before any slice is formed.
    assert_eq!(
        unsafe { fk_lanes_begin_owned(&f.table, &f.coord, std::ptr::null(), 0, 2) },
        0
    );
    // SAFETY: null is rejected before any slice is formed.
    assert_eq!(
        unsafe { fk_lanes_begin_owned(&f.table, &f.coord, std::ptr::null(), 1, 2) },
        0
    );
    // SAFETY: counts above i32::MAX are rejected before reading `valid`.
    assert_eq!(
        unsafe {
            fk_lanes_begin_owned(&f.table, &f.coord, valid.as_ptr(), i32::MAX as usize + 1, 2)
        },
        0
    );
    // SAFETY: counts above isize bounds are rejected before reading `valid`.
    assert_eq!(
        unsafe { fk_lanes_begin_owned(&f.table, &f.coord, valid.as_ptr(), usize::MAX, 2) },
        0
    );
    rejected(&[], 2);
    rejected(&valid[..1], 0);
    rejected(&valid[..1], 65);
    let bad = |edit: fn(&mut OwnedRoute)| {
        let mut r = valid[0];
        edit(&mut r);
        rejected(&[r], 2);
    };
    bad(|r| r.allowed = 0);
    bad(|r| r.allowed = 4);
    bad(|r| r.reserved = 1);
    bad(|r| r.ticket = 0);
    bad(|r| r.epoch = 0);
    bad(|r| r.task = 0);
    bad(|r| r.state = 0);
    bad(|r| r.operation = 0);
    bad(|r| r.operation = -1);
    bad(|r| r.tid = 0);
    rejected(
        &[
            valid[0],
            OwnedRoute {
                ticket: t0,
                ..valid[1]
            },
        ],
        2,
    );
    rejected(
        &[
            valid[0],
            OwnedRoute {
                ticket: t1,
                state: 0x103,
                ..valid[0]
            },
        ],
        2,
    );
    rejected(
        &[
            valid[0],
            OwnedRoute {
                state: valid[0].state,
                ..valid[1]
            },
        ],
        2,
    );
    rejected(
        &[
            valid[0],
            OwnedRoute {
                epoch: valid[1].epoch + 1,
                ..valid[1]
            },
        ],
        2,
    );

    assert_eq!(f.begin(&valid[..1], 2), 1);
    assert_eq!(f.counts(), [base[0] + 1, base[1]]);
    assert_eq!(f.begin(&valid[..1], 2), 0);
    let legacy = [Route {
        ticket: t0,
        allowed: 1,
        preferred: 0,
        rank: 1,
    }];
    let legacy_begin = || {
        // SAFETY: `legacy` is a valid immutable nonempty route slice.
        unsafe { fk_lanes_begin(&f.table, legacy.as_ptr(), legacy.len(), 2) }
    };
    assert_eq!(legacy_begin(), 0);
    assert_eq!(f.counts(), [base[0] + 1, base[1]]);
    let table = &f.table;
    assert_eq!(fk_futex_wake_parallel(table, f.key, 1, 1), 1);
    assert_eq!(take_route(table, 0, |_| true), owned(h0, t0, 0, 0x101));
    assert_eq!(fk_task_status(&h0.task), RUNNING);
    assert_eq!(fk_task_async_phase(&h0.task, op0), PHASE_CLAIMED);
    assert_eq!(f.counts(), [base[0] + 1, base[1]]);
    fk_lanes_end(table);
    assert_eq!(f.counts(), base);

    assert_eq!(legacy_begin(), 1);
    let route1 = [h1.route(t1, op1, 1, 0, 4, 0x202)];
    assert_eq!(f.begin(&route1, 2), 0);
    assert_eq!(legacy_begin(), 0);
    assert_eq!(f.counts(), base);
    fk_lanes_end(table);
    assert_eq!(f.begin(&route1, 2), 1);
    assert_eq!(f.counts(), [base[0], base[1] + 1]);
    fk_lanes_end(table);
    assert_eq!(f.counts(), base);
    assert_drained(&f, vec![t0]);
}

#[test]
fn owned_selection_rejects_stale_and_owner_drains_all_tickets_once() {
    let f = Fixture::new(7200, &[7201, 7202, 7203, 7204, 7205, 7206]);
    let (h0, h1, h2) = (&f.handles[0], &f.handles[1], &f.handles[2]);
    let (h3, h4, h5) = (&f.handles[3], &f.handles[4], &f.handles[5]);
    let ops: Vec<i64> = (0..6).map(|i| f.arm(i)).collect();
    let tickets: Vec<u64> = (0..6).map(|i| f.enqueue(1 << i)).collect();
    let routes = [
        h0.route(tickets[0], ops[0], 3, 1, 10, 0x301),
        h1.route(tickets[1], ops[1], 3, 1, 10, 0x302),
        h2.route(tickets[2], ops[2], 3, 0, 10, 0x303),
        h3.route(tickets[3], ops[3], 2, 1, 20, 0x304),
        h4.route(tickets[4], ops[4], 1, 0, 30, 0x305),
        h5.route(tickets[5], ops[5], 1, 0, 25, 0x306),
    ];
    let base = f.counts();
    let table = &f.table;
    assert_eq!(f.begin(&routes, 2), 1);
    let mut calls = 0usize;
    {
        let mut accept = |ready: &OwnedReady| {
            calls += 1;
            ready.task != h4.identity
        };
        assert_eq!(take_route(table, 0, &mut accept), None);
        assert!(drain_tickets(table, f.key).is_empty());
        for index in 0..6 {
            assert_eq!(fk_futex_wake_parallel(table, f.key, 1 << index, 1), 1);
        }
        let lanes = table.lanes.get().expect("owned lanes");
        for _ in 0..3 {
            lanes.publish(tickets[0]);
        }
        assert_eq!(take(table, 0), -1);
        assert_eq!(fk_task_async_cancel(&h5.task, ops[5]), 1);
        let mut take = |cpu: u32, expected: Option<LocalRoute>| {
            assert_eq!(take_route(table, cpu, &mut accept), expected);
        };
        take(0, owned(h2, tickets[2], 2, 0x303));
        take(1, owned(h3, tickets[3], 3, 0x304));
        take(0, owned(h0, tickets[0], 0, 0x301));
        take(1, owned(h1, tickets[1], 1, 0x302));
        take(0, None);
    }
    assert_eq!(calls, 6);
    assert_eq!(fk_task_status(&h4.task), WAITING);
    assert_eq!(fk_task_async_phase(&h4.task, ops[4]), PHASE_PARKED);
    assert_eq!(fk_task_status(&h5.task), WAITING);
    assert_eq!(fk_task_async_phase(&h5.task, ops[5]), PHASE_NONE);
    for (index, operation) in ops.iter().enumerate().take(4) {
        let handle = &f.handles[index];
        assert_eq!(fk_task_status(&handle.task), RUNNING);
        assert_eq!(fk_task_async_phase(&handle.task, *operation), PHASE_CLAIMED);
    }
    assert_eq!(fk_task_async_wake(&h2.task, ops[2]), 0);
    assert_eq!(fk_task_async_phase(&h2.task, ops[2]), PHASE_CLAIMED);
    assert_eq!(fk_task_async_cancel(&h2.task, ops[2]), 1);
    assert_eq!(fk_task_async_phase(&h2.task, ops[2]), PHASE_NONE);
    assert_eq!(
        f.counts(),
        base.iter().map(|count| count + 1).collect::<Vec<_>>()
    );
    fk_lanes_end(table);
    assert_eq!(f.counts(), base);
    assert_drained(&f, tickets);
}

#[test]
fn concurrent_claims_are_unique_and_cancellation_races_stay_consistent() {
    let f = Fixture::new(7400, &[7401]);
    let h = &f.handles[0];
    let table = &f.table;
    let base = f.counts();
    let mut tickets = Vec::new();
    let mut op = f.arm(0);
    let mut ticket = f.enqueue(1);
    for round in 0..16 {
        let routes = [h.route(ticket, op, 3, 0, 10, 0x501)];
        assert_eq!(f.begin(&routes, 2), 1);
        assert_eq!(fk_futex_wake_parallel(table, f.key, 1, 1), 1);
        tickets.push(ticket);
        let results = race(move |cpu| take_route(table, cpu, |_| true));
        let owned_routes: Vec<_> = results.into_iter().flatten().collect();
        assert_eq!(owned_routes.len(), 1, "round {round}");
        let Some(LocalRoute::Owned(got)) = owned_routes.into_iter().next() else {
            panic!("expected owned route");
        };
        assert_eq!(got, ready(h, ticket, 0, 0x501));
        assert_eq!(fk_task_status(&h.task), RUNNING);
        assert_eq!(fk_task_async_cancel(&h.task, op), 1);
        assert_eq!(fk_task_async_phase(&h.task, op), PHASE_NONE);
        fk_lanes_end(table);
        if round + 1 < 16 {
            assert!(h.task.status.park());
            op = fk_task_async_park(&h.task);
            assert!(op > 0);
            ticket = f.enqueue(1);
            assert_eq!(fk_task_status(&h.task), WAITING);
        }
    }
    assert!(h.task.status.park());
    op = fk_task_async_park(&h.task);
    assert!(op > 0);
    for round in 0..8 {
        let ticket = f.enqueue(1);
        let routes = [h.route(ticket, op, 1, 0, 10, 0x502)];
        assert_eq!(f.begin(&routes, 1), 1);
        assert_eq!(fk_futex_wake_parallel(table, f.key, 1, 1), 1);
        tickets.push(ticket);
        let task = &h.task;
        let results = race(move |cpu| {
            if cpu == 0 {
                take_route(table, 0, |_| true)
            } else {
                assert_eq!(fk_task_async_cancel(task, op), 1);
                None
            }
        });
        let claimed = results[0].is_some();
        assert!(results[1].is_none());
        assert!(!claimed || results[0] == owned(h, ticket, 0, 0x502));
        assert_eq!(
            fk_task_status(task),
            if claimed { RUNNING } else { WAITING }
        );
        assert_eq!(fk_task_async_phase(task, op), PHASE_NONE);
        fk_lanes_end(table);
        if round + 1 < 8 {
            if claimed {
                assert!(task.status.park());
            }
            op = fk_task_async_park(task);
            assert!(op > 0);
        }
    }
    assert_eq!(f.counts(), base);
    assert_drained(&f, tickets);
}
