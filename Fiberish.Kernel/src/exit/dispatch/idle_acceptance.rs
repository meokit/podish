//! B31e acceptance tests for controlled session idle handoff.
//!
//! Arm/drop, publication and teardown run through the public
//! `DispatchSession` API. Waiters use bounded channels and scoped threads; the
//! timeout is only a watchdog, never the expected wake path.

use crate::resident::{DispatchSession, Disposition, ReadySpec, WaitOutcome};
use std::sync::mpsc::{self, Receiver};
use std::sync::Arc;
use std::thread;
use std::time::Duration;

const NOW: i64 = 0;
const WAIT: Duration = Duration::from_secs(5);

fn spec(allowed: u64, rank: i32, order: i64) -> ReadySpec {
    ReadySpec {
        allowed,
        rank,
        since: NOW,
        order,
    }
}

fn recv<T>(rx: &Receiver<T>) -> T {
    rx.recv_timeout(WAIT).expect("worker did not respond")
}

#[test]
fn work_before_arm_and_invalid_lane_leave_ready_work_runnable() {
    let session = DispatchSession::default();
    let group = session.create_group(10).expect("group");
    let task = group.admit(1, 1, spec(1, 10, 0)).expect("task");

    assert!(session.arm_idle(0, NOW).is_none(), "eligible ready work");
    assert!(session.arm_idle(64, NOW).is_none(), "invalid lane");
    assert!(session.arm_idle(u32::MAX, NOW).is_none(), "invalid lane");

    assert_eq!(session.run_ready(0, 1, || NOW, |_| Disposition::Park), 1);

    let idle = session.arm_idle(0, NOW).expect("parked lane idle");
    assert!(session.arm_idle(0, NOW).is_none(), "already armed");
    assert_eq!(idle.recheck(), Ok(None));
    drop(idle);
    assert!(task.close());
}

#[test]
fn park_wake_from_another_thread_wakes_only_the_allowed_lane() {
    let session = DispatchSession::default();
    let group = session.create_group(20).expect("group");
    let task = group.admit(1, 2, spec(1, 10, 0)).expect("task");
    assert_eq!(session.run_ready(0, 1, || NOW, |_| Disposition::Park), 1);

    let idle = session.arm_idle(0, NOW).expect("allowed lane idle");
    let unrelated = session.arm_idle(1, NOW).expect("unrelated lane idle");
    let (go_tx, go_rx) = mpsc::sync_channel(1);
    thread::scope(|scope| {
        let publisher = scope.spawn(move || {
            recv(&go_rx);
            task.wake(NOW)
        });
        go_tx.try_send(()).unwrap();
        assert_eq!(idle.wait(WAIT), WaitOutcome::Notified);
        assert!(publisher.join().unwrap());
    });
    assert_eq!(unrelated.recheck(), Ok(None));
}

#[test]
fn requeue_wakes_two_allowed_idle_lanes_and_excludes_unrelated() {
    let session = DispatchSession::default();
    let group = session.create_group(30).expect("group");
    let _first = group.admit(1, 1, spec(0b111, 10, 0)).expect("task");
    let mut idle0 = None;
    let mut idle1 = None;
    let mut idle3 = None;
    assert_eq!(
        session.run_ready(
            2,
            1,
            || NOW,
            |ticket| {
                assert_eq!((ticket.tid(), ticket.lane()), (1, 2));
                idle0 = session.arm_idle(0, NOW);
                idle1 = session.arm_idle(1, NOW);
                idle3 = session.arm_idle(3, NOW);
                Disposition::Requeue
            }
        ),
        1
    );
    let idle0 = idle0.expect("lane 0 idle");
    let idle1 = idle1.expect("lane 1 idle");
    let idle3 = idle3.expect("lane 3 idle");
    assert_eq!(idle0.recheck(), Ok(Some(WaitOutcome::Notified)));
    assert_eq!(idle1.recheck(), Ok(Some(WaitOutcome::Notified)));
    assert_eq!(idle3.recheck(), Ok(None), "lane outside affinity mask");

    // The unrelated registration still identifies lane 3 for later work.
    let _second = group.admit(2, 2, spec(1 << 3, 10, 1)).expect("task");
    assert_eq!(idle3.recheck(), Ok(Some(WaitOutcome::Notified)));
}

#[test]
fn execution_right_and_idle_registration_exclude_each_other() {
    let session = Arc::new(DispatchSession::default());
    let group = session.create_group(40).expect("group");

    let idle = session.arm_idle(0, NOW).expect("lane 0 idle");
    let _first = group.admit(1, 1, spec(1, 10, 0)).expect("task");
    assert_eq!(idle.recheck(), Ok(Some(WaitOutcome::Notified)));
    assert_eq!(
        session.run_ready(0, 1, || NOW, |_| panic!("armed lane ran")),
        0
    );
    drop(idle);
    assert_eq!(session.run_ready(0, 1, || NOW, |_| Disposition::Park), 1);

    let _second = group.admit(2, 2, spec(1, 10, 1)).expect("task");
    let (entered_tx, entered_rx) = mpsc::sync_channel(1);
    let (release_tx, release_rx) = mpsc::sync_channel(1);
    thread::scope(|scope| {
        let worker = Arc::clone(&session);
        let handle = scope.spawn(move || {
            worker.run_ready(
                0,
                1,
                || NOW,
                |ticket| {
                    assert_eq!(ticket.tid(), 2);
                    entered_tx.try_send(()).unwrap();
                    release_rx.recv_timeout(WAIT).unwrap();
                    Disposition::Park
                },
            )
        });
        recv(&entered_rx);
        assert!(session.arm_idle(0, NOW).is_none(), "active lane busy");
        assert!(session.arm_idle(1, NOW).is_some(), "unrelated lane free");
        release_tx.try_send(()).unwrap();
        assert_eq!(handle.join().unwrap(), 1);
    });
    let idle = session.arm_idle(0, NOW).expect("lane released");
    assert_eq!(idle.recheck(), Ok(None));
}

#[test]
fn stale_close_and_failed_publications_do_not_notify() {
    let session = DispatchSession::default();
    let group = session.create_group(50).expect("group");
    let idle0 = session.arm_idle(0, NOW).expect("lane 0 idle");
    let idle1 = session.arm_idle(1, NOW).expect("lane 1 idle");

    assert!(
        group.admit(1, 0, spec(1, 10, 0)).is_none(),
        "invalid engine"
    );
    assert!(group.admit(2, 2, spec(0, 10, 0)).is_none(), "empty mask");
    assert_eq!(idle0.recheck(), Ok(None));
    assert_eq!(idle1.recheck(), Ok(None));

    let task = group.admit(3, 3, spec(1 << 2, 10, 0)).expect("task");
    assert_eq!(session.run_ready(2, 1, || NOW, |_| Disposition::Park), 1);
    let idle2 = session.arm_idle(2, NOW).expect("lane 2 idle");
    assert!(task.close());
    assert!(!task.close(), "stale close");
    assert!(!task.wake(NOW), "failed wake publication");
    assert!(group.close());
    assert!(!group.close(), "stale group close");
    assert!(group.admit(4, 4, spec(1, 10, 0)).is_none());
    assert_eq!(idle0.recheck(), Ok(None));
    assert_eq!(idle1.recheck(), Ok(None));
    assert_eq!(idle2.recheck(), Ok(None));
    drop(idle0);
    drop(idle1);
    drop(idle2);

    let closed_group = session.create_group(51).expect("group");
    let running = closed_group.admit(1, 1, spec(0b101, 10, 0)).expect("task");
    let mut idle0 = None;
    assert_eq!(
        session.run_ready(
            2,
            1,
            || NOW,
            |_| {
                idle0 = session.arm_idle(0, NOW);
                assert!(running.close(), "close while running");
                assert!(!running.close(), "stale close");
                Disposition::Requeue
            }
        ),
        1
    );
    let idle0 = idle0.expect("lane 0 idle");
    assert_eq!(idle0.recheck(), Ok(None), "failed requeue publication");
}

#[test]
fn drop_cancels_exact_registration_and_allows_rearm() {
    let session = DispatchSession::default();
    let group = session.create_group(60).expect("group");
    let idle0 = session.arm_idle(0, NOW).expect("lane 0 idle");
    let idle1 = session.arm_idle(1, NOW).expect("lane 1 idle");
    assert!(session.arm_idle(0, NOW).is_none());
    drop(idle0);

    let idle0 = session.arm_idle(0, NOW).expect("lane 0 rearmed");
    assert!(session.arm_idle(1, NOW).is_none(), "lane 1 still armed");
    let _task = group.admit(1, 1, spec(0b10, 10, 0)).expect("task");
    assert_eq!(idle1.recheck(), Ok(Some(WaitOutcome::Notified)));
    assert_eq!(idle0.recheck(), Ok(None));
    drop(idle0);
    drop(idle1);

    assert_eq!(session.run_ready(1, 1, || NOW, |_| Disposition::Exit), 1);
    let idle1 = session.arm_idle(1, NOW).expect("lane 1 reusable");
    assert_eq!(idle1.recheck(), Ok(None));
}

#[test]
fn teardown_offlines_idle_handoff_and_stale_drop_is_safe() {
    let session = DispatchSession::default();
    let group = session.create_group(70).expect("group");
    // Lane 0 is reused numerically by the unrelated fresh session below.
    let held = session.arm_idle(0, NOW).expect("lane 0 idle");
    let waiting = session.arm_idle(1, NOW).expect("lane 1 idle");
    let (started_tx, started_rx) = mpsc::sync_channel(1);
    thread::scope(|scope| {
        let waiter = scope.spawn(move || {
            // Handoff precedes wait; teardown may land before or during it.
            started_tx.try_send(()).unwrap();
            waiting.wait(WAIT)
        });
        recv(&started_rx);
        drop(group);
        drop(session);
        assert_eq!(waiter.join().unwrap(), WaitOutcome::Offline);
    });
    assert_eq!(held.recheck(), Ok(Some(WaitOutcome::Offline)));
    assert_eq!(held.wait(Duration::ZERO), WaitOutcome::Offline);

    let next = DispatchSession::default();
    let next_group = next.create_group(71).expect("group");
    let fresh = next.arm_idle(0, NOW).expect("fresh lane 0 idle");
    drop(held);
    assert_eq!(fresh.recheck(), Ok(None), "stale drop touched new session");
    let _task = next_group.admit(1, 1, spec(1, 10, 0)).expect("task");
    assert_eq!(fresh.recheck(), Ok(Some(WaitOutcome::Notified)));
}

#[test]
fn real_worker_lanes_publish_before_wait_and_leave_unrelated_idle() {
    for lanes in [2usize, 4] {
        let session = Arc::new(DispatchSession::default());
        let tgid = 100 + i32::try_from(lanes).unwrap();
        let group = session.create_group(tgid).expect("group");
        let (armed_tx, armed_rx) = mpsc::sync_channel(lanes);
        let mut releases = Vec::with_capacity(lanes);
        let mut gates = Vec::with_capacity(lanes);
        for _ in 0..lanes {
            let (tx, rx) = mpsc::sync_channel(1);
            releases.push(tx);
            gates.push(rx);
        }
        let owner = thread::current().id();
        thread::scope(|scope| {
            let mut workers = Vec::with_capacity(lanes);
            for (index, gate) in gates.into_iter().enumerate() {
                let lane = u32::try_from(index).unwrap();
                let worker = Arc::clone(&session);
                let armed = armed_tx.clone();
                workers.push(scope.spawn(move || {
                    let worker_thread = thread::current().id();
                    assert_ne!(worker_thread, owner);
                    let idle = worker.arm_idle(lane, NOW).expect("lane idle");
                    armed.try_send(lane).unwrap();
                    gate.recv_timeout(WAIT).unwrap();
                    if lane == 0 {
                        assert_eq!(idle.recheck(), Ok(Some(WaitOutcome::Notified)));
                        assert_eq!(idle.wait(WAIT), WaitOutcome::Notified);
                        drop(idle);
                        let ran = worker.run_ready(
                            0,
                            1,
                            || NOW,
                            |ticket| {
                                let ids = (ticket.tid(), ticket.lane(), ticket.engine());
                                assert_eq!(ids, (1, 0, 1));
                                assert_eq!(thread::current().id(), worker_thread);
                                Disposition::Exit
                            },
                        );
                        assert_eq!(ran, 1);
                    } else {
                        assert_eq!(idle.recheck(), Ok(None));
                    }
                }));
            }
            drop(armed_tx);
            let mut armed = vec![false; lanes];
            for _ in 0..lanes {
                armed[usize::try_from(recv(&armed_rx)).unwrap()] = true;
            }
            assert_eq!(armed, vec![true; lanes]);
            let _task = group.admit(1, 1, spec(1, 10, 0)).expect("pinned task");
            for release in releases {
                release.try_send(()).unwrap();
            }
            for worker in workers {
                worker.join().unwrap();
            }
        });
        for lane in 0..u32::try_from(lanes).unwrap() {
            assert_eq!(session.run_ready(lane, 1, || NOW, |_| Disposition::Exit), 0);
        }
        assert!(group.close());
    }
}
