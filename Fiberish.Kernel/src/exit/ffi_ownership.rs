//! Native-only ownership proof for the production SafeHandle factories.
use super::{
    fk_exit_free, fk_exit_group_close, fk_exit_group_register, fk_exit_group_valid, fk_exit_new,
    fk_exit_task_close, fk_exit_task_register_owned, fk_exit_task_valid, ExitCoordinator, TaskKey,
};
use crate::exit::dispatch::Disposition;
use crate::mm_lifetime::{
    fk_mm_lifetime_active, fk_mm_lifetime_close, fk_mm_lifetime_drop, fk_mm_lifetime_enter,
    fk_mm_lifetime_new, MemoryLifetime,
};
use crate::scheduler::ReadySpec;
use crate::task::{fk_process_write, fk_task_drop, fk_task_new, fk_task_status, Process, Task};
use std::sync::mpsc::sync_channel;
use std::sync::{Arc, Barrier, Weak};
use std::time::Duration;

fn process_with_tgid(tgid: i32) -> Process {
    let process = Process::default();
    assert_eq!(fk_process_write(&process, 0, tgid), 0);
    process
}

fn new_task(process: &Process, tid: i32) -> Arc<Task> {
    // SAFETY: the production factory returns exactly one Arc strong reference.
    unsafe { Arc::from_raw(fk_task_new(process, tid)) }
}

fn register_owned(
    coord: &ExitCoordinator,
    tid: i32,
    tgid: i32,
    group: u64,
    task: &Arc<Task>,
) -> u64 {
    // SAFETY: `raw` comes from Arc::into_raw on a legitimate Arc clone and is
    // kept alive for this synchronous call; the caller's Arc stays alive, and
    // the export retains a separate reference only on success.
    let raw = Arc::into_raw(Arc::clone(task));
    let epoch = unsafe { fk_exit_task_register_owned(coord, tid, tgid, group, raw) };
    // SAFETY: reclaims exactly the single reference created by Arc::into_raw
    // above; a successful slot reference is independent.
    drop(unsafe { Arc::from_raw(raw) });
    epoch
}

#[test]
fn ffi_factories_own_one_arc_reference_each() {
    const TGID: i32 = 71;
    const TID: i32 = 72;
    const LANE: u32 = 0;
    const ENGINE: u64 = 0x5a17_0001;
    const WATCHDOG: Duration = Duration::from_secs(5);

    let process = Process::default();
    assert_eq!(fk_process_write(&process, 0, TGID), 0);
    let coord_raw = fk_exit_new();
    let mm_raw = fk_mm_lifetime_new();
    let task_raw = fk_task_new(&process, TID);
    assert!(!coord_raw.is_null());
    assert!(!mm_raw.is_null());
    assert!(!task_raw.is_null());

    // SAFETY: each pointer is live and was returned by its production factory
    // as one Arc strong reference. Retaining one extra strong count and taking
    // it with from_raw yields an owned Arc over the exact same allocation while
    // the original raw handle remains the other owner until its release below.
    unsafe {
        Arc::increment_strong_count(coord_raw);
        Arc::increment_strong_count(mm_raw);
        Arc::increment_strong_count(task_raw);
    }
    let coord = unsafe { Arc::from_raw(coord_raw) };
    let mm = unsafe { Arc::from_raw(mm_raw) };
    let task = unsafe { Arc::from_raw(task_raw) };
    assert_eq!(Arc::as_ptr(&coord).cast_mut(), coord_raw);
    assert_eq!(Arc::as_ptr(&mm).cast_mut(), mm_raw);
    assert_eq!(Arc::as_ptr(&task).cast_mut(), task_raw);
    assert_eq!(Arc::strong_count(&coord), 2);
    assert_eq!(Arc::strong_count(&mm), 2);
    assert_eq!(Arc::strong_count(&task), 2);

    let coord_weak: Weak<ExitCoordinator> = Arc::downgrade(&coord);
    let mm_weak: Weak<MemoryLifetime> = Arc::downgrade(&mm);
    let task_weak: Weak<Task> = Arc::downgrade(&task);

    let group = fk_exit_group_register(&coord, TGID);
    assert_ne!(group, 0);
    // SAFETY: `task_raw` is the live factory handle, and the retained `task`
    // Arc plus the factory handle both keep that allocation alive for the call.
    let epoch = unsafe { fk_exit_task_register_owned(&coord, TID, TGID, group, task_raw) };
    assert_ne!(epoch, 0);
    assert_eq!(task_weak.strong_count(), 3);
    let key = TaskKey { tid: TID, epoch };
    assert!(coord.bind_ready(
        key,
        Arc::clone(&task),
        ENGINE,
        Arc::clone(&mm),
        ReadySpec {
            allowed: (1 << LANE) | (1 << (LANE + 1)),
            rank: 10,
            since: 0,
            order: 0,
        },
    ));
    assert_eq!(task_weak.strong_count(), 4);

    let (task_probe, mm_probe) = std::thread::scope(|scope| {
        let (entered_tx, entered_rx) = sync_channel(1);
        let (release_tx, release_rx) = sync_channel(1);
        let worker_coord = Arc::clone(&coord);
        let worker = scope.spawn(move || {
            worker_coord.run_one(LANE, 0, move |ticket, current| {
                assert_eq!(ticket.tid(), TID);
                assert_eq!(ticket.epoch(), epoch);
                assert_eq!(ticket.engine(), ENGINE);
                assert_eq!(ticket.lane(), LANE);
                assert_eq!(fk_task_status(current), 1);
                entered_tx
                    .try_send(ticket)
                    .expect("callback must announce entry once");
                release_rx
                    .recv_timeout(WATCHDOG)
                    .expect("controller must release callback");
                Disposition::Exit
            })
        });

        let ticket = entered_rx
            .recv_timeout(WATCHDOG)
            .expect("worker must enter the callback");
        // SAFETY: each raw pointer still owns its original factory strong
        // reference. Production drop/free releases exactly that handle's
        // reference; retained Arcs keep the same allocations live, and raw
        // pointers never leave the controlling thread.
        unsafe {
            fk_task_drop(task_raw);
            fk_mm_lifetime_drop(mm_raw);
            fk_exit_free(coord_raw);
        }
        let state = coord.lock();
        assert_eq!(state.task_key(TID), Some(key));
        assert!(state.is_live(key));
        drop(state);
        assert!(coord.take_task_interrupts(ticket).is_some());
        assert_eq!(fk_task_status(task.as_ref()), 1);
        assert_eq!(fk_mm_lifetime_active(mm.as_ref()), 1);
        assert!(!coord.run_one(LANE + 1, 0, |_, _| panic!("task ran twice")));

        let task_addr = Arc::as_ptr(&task);
        let mm_addr = Arc::as_ptr(&mm);
        drop(task);
        drop(mm);
        // Worker is still blocked at the release gate; the owned slot, dispatch
        // entry and run_one are now the strong owners of task, and the dispatch
        // entry and run_one own mm.
        assert_eq!(task_weak.strong_count(), 3);
        assert_eq!(mm_weak.strong_count(), 2);
        let task_probe = task_weak.upgrade().expect("dispatch/run holds task");
        let mm_probe = mm_weak.upgrade().expect("dispatch/run holds mm");
        assert_eq!(Arc::as_ptr(&task_probe), task_addr);
        assert_eq!(Arc::as_ptr(&mm_probe), mm_addr);
        assert_eq!(fk_task_status(task_probe.as_ref()), 1);
        assert_eq!(fk_mm_lifetime_active(mm_probe.as_ref()), 1);
        assert_eq!(unsafe { fk_mm_lifetime_close(Arc::as_ptr(&mm_probe)) }, 0);

        release_tx
            .try_send(())
            .expect("controller must release the callback once");
        assert!(worker.join().expect("worker must finish"));
        (task_probe, mm_probe)
    });

    assert_eq!(fk_exit_task_valid(&coord, TID, epoch), 0);
    assert_eq!(fk_exit_task_close(&coord, TID, epoch), 0);
    assert_eq!(task_weak.strong_count(), 1);
    assert_eq!(mm_weak.strong_count(), 1);
    assert_eq!(fk_task_status(task_probe.as_ref()), 4);
    assert!(!coord.run_one(LANE, 0, |_, _| panic!("exited task requeued")));
    assert_eq!(fk_mm_lifetime_active(mm_probe.as_ref()), 0);
    assert_eq!(unsafe { fk_mm_lifetime_close(Arc::as_ptr(&mm_probe)) }, 1);
    assert_eq!(unsafe { fk_mm_lifetime_enter(Arc::as_ptr(&mm_probe)) }, 0);
    assert_eq!(fk_exit_group_close(&coord, TGID, group), 0);
    assert_eq!(fk_exit_group_valid(&coord, TGID, group), 0);
    drop(task_probe);
    assert!(task_weak.upgrade().is_none());
    drop(mm_probe);
    assert!(mm_weak.upgrade().is_none());
    drop(coord);
    assert!(coord_weak.upgrade().is_none());
}

#[test]
fn owned_registration_releases_exact_task_on_task_group_and_coordinator_close() {
    const TGID: i32 = 810;
    const TID: i32 = 811;

    let coord = Arc::new(ExitCoordinator::default());
    let group = fk_exit_group_register(&coord, TGID);
    let closed = new_task(&process_with_tgid(TGID), TID);
    let closed_weak = Arc::downgrade(&closed);
    let closed_ptr = Arc::as_ptr(&closed);
    let member = new_task(&process_with_tgid(TGID), TID + 1);
    let member_weak = Arc::downgrade(&member);
    let closed_epoch = register_owned(&coord, TID, TGID, group, &closed);
    let member_epoch = register_owned(&coord, TID + 1, TGID, group, &member);
    assert_ne!(closed_epoch, 0);
    assert_ne!(member_epoch, 0);
    assert_eq!(Arc::strong_count(&closed), 2);
    drop(closed);
    drop(member);
    assert_eq!(
        Arc::as_ptr(&closed_weak.upgrade().expect("retained")),
        closed_ptr
    );
    assert_eq!(member_weak.strong_count(), 1);
    assert_eq!(fk_exit_task_close(&coord, TID, closed_epoch), 1);
    assert!(closed_weak.upgrade().is_none());
    assert_eq!(member_weak.strong_count(), 1);
    assert_eq!(fk_exit_group_close(&coord, TGID, group), 1);
    assert!(member_weak.upgrade().is_none());

    let other = Arc::new(ExitCoordinator::default());
    let other_group = fk_exit_group_register(&other, TGID + 10);
    let owned = new_task(&process_with_tgid(TGID + 10), TID + 10);
    let owned_weak = Arc::downgrade(&owned);
    let owned_ptr = Arc::as_ptr(&owned);
    let owned_epoch = register_owned(&other, TID + 10, TGID + 10, other_group, &owned);
    assert_ne!(owned_epoch, 0);
    drop(owned);
    assert_eq!(
        Arc::as_ptr(&owned_weak.upgrade().expect("retained")),
        owned_ptr
    );
    drop(other);
    assert!(owned_weak.upgrade().is_none());
}

#[test]
fn rejected_owned_registration_is_inert_and_claim_is_permanent_after_close() {
    const TGID: i32 = 901;
    const TID: i32 = 902;

    let process = process_with_tgid(TGID);
    let coord = ExitCoordinator::default();
    let group = fk_exit_group_register(&coord, TGID);
    let other_group = fk_exit_group_register(&coord, TGID + 100);
    let stale_group = fk_exit_group_register(&coord, TGID + 300);
    let task = new_task(&process, TID);
    let weak = Arc::downgrade(&task);

    let stale_process = process_with_tgid(TGID + 200);
    let stale = new_task(&stale_process, TID);
    assert_eq!(fk_process_write(&stale_process, 0, TGID + 300), TGID + 200);
    let next_epoch = coord.lock().next_epoch;
    let inert = |epoch: u64| {
        assert_eq!(epoch, 0);
        let state = coord.lock();
        assert_eq!(state.next_epoch, next_epoch);
        assert!(state.tasks.is_empty());
        assert!(state.groups.get(&TGID).unwrap().members.is_empty());
        drop(state);
        assert_eq!(Arc::strong_count(&task), 1);
        assert!(weak.upgrade().is_some());
    };

    // null, non-positive IDs, zero/live-mismatched group, wrong TID/TGID and stale PID
    inert(unsafe { fk_exit_task_register_owned(&coord, TID, TGID, group, std::ptr::null()) });
    inert(register_owned(&coord, 0, TGID, group, &task));
    inert(register_owned(&coord, TID, 0, group, &task));
    inert(register_owned(&coord, TID, TGID, 0, &task));
    inert(register_owned(&coord, TID, TGID, group + 1, &task));
    inert(register_owned(&coord, TID + 1, TGID, group, &task));
    inert(register_owned(&coord, TID, TGID + 100, other_group, &task));
    assert_eq!(
        register_owned(&coord, TID, TGID + 300, stale_group, &stale),
        0
    );
    assert_eq!(Arc::strong_count(&stale), 1);
    drop(stale);

    let epoch = register_owned(&coord, TID, TGID, group, &task);
    assert_ne!(epoch, 0);
    assert_eq!(Arc::strong_count(&task), 2);
    let duplicate = new_task(&process, TID);
    let duplicate_weak = Arc::downgrade(&duplicate);
    assert_eq!(register_owned(&coord, TID, TGID, group, &duplicate), 0);
    assert_eq!(Arc::strong_count(&duplicate), 1);
    assert!(duplicate_weak.upgrade().is_some());

    assert_eq!(fk_exit_task_close(&coord, TID, epoch), 1);
    assert_eq!(Arc::strong_count(&task), 1);
    let replacement = register_owned(&coord, TID, TGID, group, &duplicate);
    assert_ne!(replacement, 0);
    assert_ne!(replacement, epoch);
    assert_eq!(Arc::strong_count(&duplicate), 2);
    assert_eq!(fk_exit_task_close(&coord, TID, replacement), 1);
    let before = coord.lock().next_epoch;
    assert_eq!(register_owned(&coord, TID, TGID, group, &duplicate), 0);
    assert_eq!(coord.lock().next_epoch, before);
    assert_eq!(Arc::strong_count(&duplicate), 1);
    assert!(duplicate_weak.upgrade().is_some());
}

#[test]
fn lookalike_task_cannot_bind_owned_slot_and_rejection_keeps_claims() {
    const TGID: i32 = 1001;
    const TID: i32 = 1002;

    let process = process_with_tgid(TGID);
    let coord = ExitCoordinator::default();
    let group = fk_exit_group_register(&coord, TGID);
    let exact = new_task(&process, TID);
    let lookalike = new_task(&process, TID);
    let epoch = register_owned(&coord, TID, TGID, group, &exact);
    assert_ne!(epoch, 0);
    let key = TaskKey { tid: TID, epoch };
    let mm = Arc::new(MemoryLifetime::default());
    let spec = ReadySpec {
        allowed: 1,
        rank: 0,
        since: 0,
        order: 0,
    };
    assert!(!coord.bind_ready(key, Arc::clone(&lookalike), 7, Arc::clone(&mm), spec));
    assert!(coord.bind_ready(key, Arc::clone(&exact), 7, Arc::clone(&mm), spec));

    let other = ExitCoordinator::default();
    let other_group = fk_exit_group_register(&other, TGID);
    let other_epoch = register_owned(&other, TID, TGID, other_group, &lookalike);
    assert_ne!(other_epoch, 0);
    let other_key = TaskKey {
        tid: TID,
        epoch: other_epoch,
    };
    let other_mm = Arc::new(MemoryLifetime::default());
    assert!(other.bind_ready(other_key, Arc::clone(&lookalike), 8, other_mm, spec));
}

#[test]
fn shared_factory_task_registers_once_across_two_live_coordinators() {
    const TGID: i32 = 1101;
    const TID: i32 = 1102;

    let process = process_with_tgid(TGID);
    // Factory-provenance Arc; the original owner stays alive through both calls.
    let task = new_task(&process, TID);
    let weak = Arc::downgrade(&task);
    let coord_a = Arc::new(ExitCoordinator::default());
    let coord_b = Arc::new(ExitCoordinator::default());
    let group_a = fk_exit_group_register(&coord_a, TGID);
    let group_b = fk_exit_group_register(&coord_b, TGID);
    let gate = Barrier::new(3);
    let (a, b) = std::thread::scope(|scope| {
        let spawn = |coord: &Arc<ExitCoordinator>, group: u64| {
            let coord = Arc::clone(coord);
            let task = Arc::clone(&task);
            let gate = &gate;
            scope.spawn(move || {
                gate.wait();
                // The Arc clone keeps the factory allocation live on this
                // thread; the registration helper keeps its pointer local.
                register_owned(&coord, TID, TGID, group, &task)
            })
        };
        let (wa, wb) = (spawn(&coord_a, group_a), spawn(&coord_b, group_b));
        gate.wait();
        (wa.join().unwrap(), wb.join().unwrap())
    });
    assert!((a != 0) ^ (b != 0));
    let (winner, winner_group, winner_epoch, loser, loser_group) = if a != 0 {
        (&*coord_a, group_a, a, &*coord_b, group_b)
    } else {
        (&*coord_b, group_b, b, &*coord_a, group_a)
    };
    assert_eq!(Arc::strong_count(&task), 2);
    assert_eq!(fk_exit_task_valid(winner, TID, winner_epoch), 1);
    assert_eq!(fk_exit_task_valid(loser, TID, winner_epoch), 0);
    assert!(loser.lock().task_key(TID).is_none());
    assert_eq!(fk_exit_task_close(winner, TID, winner_epoch), 1);
    assert_eq!(Arc::strong_count(&task), 1);
    let before_winner = winner.lock().next_epoch;
    let before_loser = loser.lock().next_epoch;
    assert_eq!(register_owned(winner, TID, TGID, winner_group, &task), 0);
    assert_eq!(register_owned(loser, TID, TGID, loser_group, &task), 0);
    assert_eq!(Arc::strong_count(&task), 1);
    assert_eq!(winner.lock().next_epoch, before_winner);
    assert_eq!(loser.lock().next_epoch, before_loser);
    assert!(winner.lock().tasks.is_empty());
    assert!(loser.lock().tasks.is_empty());
    drop(task);
    assert!(weak.upgrade().is_none());
}
