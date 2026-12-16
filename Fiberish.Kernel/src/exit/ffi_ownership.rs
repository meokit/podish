//! Native-only ownership proof for the production SafeHandle factories.
use super::{
    fk_exit_free, fk_exit_group_close, fk_exit_group_register, fk_exit_group_valid, fk_exit_new,
    fk_exit_task_close, fk_exit_task_register, fk_exit_task_valid, ExitCoordinator, TaskKey,
};
use crate::exit::dispatch::Disposition;
use crate::mm_lifetime::{
    fk_mm_lifetime_active, fk_mm_lifetime_close, fk_mm_lifetime_drop, fk_mm_lifetime_enter,
    fk_mm_lifetime_new, MemoryLifetime,
};
use crate::scheduler::ReadySpec;
use crate::task::{fk_process_write, fk_task_drop, fk_task_new, fk_task_status, Process, Task};
use std::sync::mpsc::sync_channel;
use std::sync::{Arc, Weak};
use std::time::Duration;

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
    let epoch = fk_exit_task_register(&coord, TID, TGID, group);
    assert_ne!(epoch, 0);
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
        // Worker is still blocked at the release gate; the dispatch entry and
        // run_one are now the only strong owners of task and mm.
        assert_eq!(task_weak.strong_count(), 2);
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
