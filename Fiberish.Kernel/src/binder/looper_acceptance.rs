//! B36b3/4 looper membership, per-connection quota and BC_* stream acceptance.

use crate::binder::{
    consume_commands, BinderCommand, BinderDevice, BinderError, BinderResult, ConnectionHandle,
    ProcessIdentity, ThreadHandle, ThreadIdentity,
};
use std::sync::mpsc::{sync_channel, Receiver};
use std::time::Duration;

const WAIT: Duration = Duration::from_secs(5);
const INVALID: BinderError = BinderError::Invalid;
const DENIED: BinderError = BinderError::PermissionDenied;
type Conn = ConnectionHandle;
type Member = ThreadHandle;

fn member(owner: ProcessIdentity, tid: i32, epoch: u64) -> ThreadIdentity {
    ThreadIdentity::new(tid, epoch, owner).unwrap()
}

fn setup(tgid: i32) -> (BinderDevice, Conn, ProcessIdentity) {
    let device = BinderDevice::new(0x3f).unwrap();
    let owner = ProcessIdentity::new(tgid, 1).unwrap();
    let conn = device.open_connection(owner).unwrap();
    (device, conn, owner)
}

fn bind(device: &BinderDevice, conn: Conn, owner: ProcessIdentity, tid: i32) -> Member {
    device.bind_thread(conn, member(owner, tid, 1)).unwrap()
}

fn snapshot(device: &BinderDevice, conn: Conn, member: Member) -> (u32, u32, bool, bool) {
    let ci = device.connection_info(conn).unwrap();
    let ti = device.thread_info(member).unwrap();
    let (max, used) = (ci.max_registered_loopers, ci.registered_loopers);
    (max, used, ti.looper, ti.registered)
}

fn count(device: &BinderDevice, conn: Conn) -> (u32, u32) {
    let c = device.connection_info(conn).unwrap();
    (c.max_registered_loopers, c.registered_loopers)
}

#[test]
fn looper_states_quota_and_safe_exits_keep_membership() {
    let (d, c, o) = setup(100);
    let a = bind(&d, c, o, 100);
    let b = bind(&d, c, o, 101);
    let idle = bind(&d, c, o, 102);
    assert_eq!(snapshot(&d, c, a), (0, 0, false, false));
    assert_eq!(d.exit_looper(idle), Ok(()));
    assert_eq!(snapshot(&d, c, idle), (0, 0, false, false));
    assert_eq!(d.register_looper(a), Err(INVALID));
    assert_eq!(snapshot(&d, c, a), (0, 0, false, false));
    assert_eq!(d.enter_looper(a), Ok(()));
    assert_eq!(snapshot(&d, c, a), (0, 0, true, false));
    assert_eq!(d.enter_looper(a), Err(INVALID));
    assert_eq!(d.register_looper(a), Err(INVALID));
    assert_eq!(snapshot(&d, c, a), (0, 0, true, false));
    assert_eq!(d.set_max_threads(c, 2), Ok(()));
    assert_eq!(d.register_looper(b), Ok(()));
    assert_eq!(snapshot(&d, c, b), (2, 1, true, true));
    assert_eq!(d.register_looper(b), Err(INVALID));
    assert_eq!(d.enter_looper(b), Err(INVALID));
    assert_eq!(snapshot(&d, c, b), (2, 1, true, true));
    assert_eq!(d.exit_looper(b), Ok(()));
    assert_eq!(snapshot(&d, c, b), (2, 0, false, false));
    assert_eq!(d.exit_looper(b), Ok(()));
    assert_eq!(count(&d, c), (2, 0));
    assert_eq!(d.exit_looper(a), Ok(()));
    assert_eq!(snapshot(&d, c, a), (2, 0, false, false));
    assert_eq!(d.register_looper(a), Ok(()));
    assert_eq!(d.register_looper(b), Ok(()));
    assert_eq!(d.set_max_threads(c, 1), Ok(()));
    assert_eq!(snapshot(&d, c, a), (1, 2, true, true));
    assert_eq!(snapshot(&d, c, b), (1, 2, true, true));
    assert_eq!(d.register_looper(idle), Err(INVALID));
    assert_eq!(snapshot(&d, c, idle), (1, 2, false, false));
    let task = member(o, 100, 1);
    assert_eq!(d.exit_thread(c, task), Ok(()));
    assert_eq!(count(&d, c), (1, 1));
    assert_eq!(d.thread_info(a).unwrap_err(), INVALID);
    assert_eq!(d.exit_thread(c, task), Ok(()));
    assert_eq!(count(&d, c), (1, 1));
    assert_eq!(d.retire_thread(b), Ok(()));
    assert_eq!(count(&d, c), (1, 0));
    assert_eq!(d.thread_info(b).unwrap_err(), INVALID);
    assert_eq!(d.retire_thread(b), Err(INVALID));
    assert_eq!(count(&d, c), (1, 0));
}

#[test]
fn same_task_rebind_preserves_state_and_stale_handles_are_inert() {
    let (d, c, o) = setup(200);
    let task = member(o, 201, 1);
    let first = d.bind_thread(c, task).unwrap();
    assert_eq!(d.set_max_threads(c, 1), Ok(()));
    assert_eq!(d.register_looper(first), Ok(()));
    assert_eq!(d.bind_thread(c, task).unwrap(), first);
    assert_eq!(snapshot(&d, c, first), (1, 1, true, true));
    assert_eq!(d.exit_thread(c, task), Ok(()));
    assert_eq!(d.enter_looper(first), Err(INVALID));
    assert_eq!(d.register_looper(first), Err(INVALID));
    assert_eq!(d.exit_looper(first), Err(INVALID));
    assert_eq!(d.retire_thread(first), Err(INVALID));
    let fresh = d.bind_thread(c, task).unwrap();
    assert_ne!(fresh, first);
    assert_eq!(snapshot(&d, c, fresh), (1, 0, false, false));
    assert_eq!(d.register_looper(fresh), Ok(()));
    assert_eq!(d.retire_thread(first), Err(INVALID));
    assert_eq!(d.exit_looper(first), Err(INVALID));
    assert_eq!(snapshot(&d, c, fresh), (1, 1, true, true));
    assert_eq!(d.retire_thread(fresh), Ok(()));
    assert_eq!(d.exit_looper(fresh), Err(INVALID));
    let entered = d.bind_thread(c, task).unwrap();
    assert_ne!(entered, fresh);
    assert_eq!(snapshot(&d, c, entered), (1, 0, false, false));
    assert_eq!(d.enter_looper(entered), Ok(()));
    assert_eq!(d.bind_thread(c, task).unwrap(), entered);
    assert_eq!(snapshot(&d, c, entered), (1, 0, true, false));
    assert_eq!(d.exit_thread(c, task), Ok(()));
    assert_eq!(count(&d, c), (1, 0));
    assert_eq!(d.thread_info(entered).unwrap_err(), INVALID);
}

#[test]
fn device_connection_and_closed_handles_do_not_alias_local_identities() {
    let (d1, c1, o) = setup(300);
    let d2 = BinderDevice::new(0x3f).unwrap();
    let c2 = d1.open_connection(o).unwrap();
    let c3 = d2.open_connection(o).unwrap();
    assert_eq!(c1.generation(), c3.generation());
    let t1 = bind(&d1, c1, o, 400);
    let t2 = bind(&d1, c2, o, 400);
    let t3 = bind(&d2, c3, o, 400);
    assert_eq!(t1.membership_generation(), t3.membership_generation());
    assert!(t1 != t3 && t1 != t2);
    assert_eq!(d1.set_max_threads(c3, 3), Err(DENIED));
    assert_eq!(d1.enter_looper(t3), Err(DENIED));
    assert_eq!(d1.register_looper(t3), Err(DENIED));
    assert_eq!(d1.exit_looper(t3), Err(DENIED));
    assert_eq!(d2.set_max_threads(c1, 2), Err(DENIED));
    assert_eq!(snapshot(&d2, c3, t3), (0, 0, false, false));
    assert_eq!(snapshot(&d1, c1, t1), (0, 0, false, false));
    assert_eq!(d1.set_max_threads(c1, 1), Ok(()));
    assert_eq!(d1.set_max_threads(c2, 2), Ok(()));
    assert_eq!(d1.register_looper(t1), Ok(()));
    assert_eq!(d1.register_looper(t2), Ok(()));
    assert_eq!(snapshot(&d1, c1, t1), (1, 1, true, true));
    assert_eq!(snapshot(&d1, c2, t2), (2, 1, true, true));
    d1.close_connection(c1).unwrap();
    assert_eq!(d1.set_max_threads(c1, 1), Err(DENIED));
    assert_eq!(d1.enter_looper(t1), Err(DENIED));
    assert_eq!(d1.register_looper(t1), Err(DENIED));
    assert_eq!(d1.exit_looper(t1), Err(DENIED));
    assert_eq!(d1.retire_thread(t1), Err(DENIED));
    assert_eq!(d1.exit_thread(c1, member(o, 400, 1)), Err(DENIED));
    assert_eq!(snapshot(&d1, c2, t2), (2, 1, true, true));
    let reopened = d1.open_connection(o).unwrap();
    assert_ne!(reopened, c1);
    let fresh = bind(&d1, reopened, o, 400);
    assert_eq!(d1.enter_looper(t1), Err(DENIED));
    assert_eq!(d1.register_looper(t1), Err(DENIED));
    assert_eq!(d1.exit_looper(t1), Err(DENIED));
    assert_eq!(snapshot(&d1, reopened, fresh), (0, 0, false, false));
}

fn race_register(device: &BinderDevice, handles: [Member; 2]) -> [BinderResult<()>; 2] {
    std::thread::scope(|scope| {
        let (ready_tx, ready_rx) = sync_channel::<()>(2);
        let (go_a_tx, go_a_rx) = sync_channel::<()>(1);
        let (go_b_tx, go_b_rx) = sync_channel::<()>(1);
        let spawn = |index: usize, go_rx: Receiver<()>| {
            let ready = ready_tx.clone();
            scope.spawn(move || {
                ready.try_send(()).expect("worker ready");
                go_rx.recv_timeout(WAIT).expect("worker start");
                device.register_looper(handles[index])
            })
        };
        let worker_a = spawn(0, go_a_rx);
        let worker_b = spawn(1, go_b_rx);
        ready_rx.recv_timeout(WAIT).expect("ready A");
        ready_rx.recv_timeout(WAIT).expect("ready B");
        go_a_tx.try_send(()).expect("start A");
        go_b_tx.try_send(()).expect("start B");
        [
            worker_a.join().expect("join A"),
            worker_b.join().expect("join B"),
        ]
    })
}

#[test]
fn two_workers_race_for_last_registration_slot_and_retry_after_release() {
    let (d, c, o) = setup(500);
    let handles = [bind(&d, c, o, 501), bind(&d, c, o, 502)];
    assert_eq!(d.set_max_threads(c, 1), Ok(()));
    let results = race_register(&d, handles);
    assert_ne!(results[0].is_ok(), results[1].is_ok(), "exactly one winner");
    let (winner, loser) = if results[0].is_ok() { (0, 1) } else { (1, 0) };
    assert_eq!(results[loser], Err(INVALID));
    assert_eq!(snapshot(&d, c, handles[winner]), (1, 1, true, true));
    assert_eq!(snapshot(&d, c, handles[loser]), (1, 1, false, false));
    assert_eq!(d.register_looper(handles[loser]), Err(INVALID));
    assert_eq!(snapshot(&d, c, handles[loser]), (1, 1, false, false));
    assert_eq!(d.exit_looper(handles[winner]), Ok(()));
    assert_eq!(snapshot(&d, c, handles[winner]), (1, 0, false, false));
    assert_eq!(d.register_looper(handles[loser]), Ok(()));
    assert_eq!(snapshot(&d, c, handles[winner]), (1, 1, false, false));
    assert_eq!(snapshot(&d, c, handles[loser]), (1, 1, true, true));
}

#[test]
fn looper_command_stream_commits_prefix_and_resumes_at_cursor() {
    const STREAM: [u8; 12] = [
        0x0c, 0x63, 0x00, 0x00, // BC_ENTER_LOOPER
        0x0d, 0x63, 0x00, 0x00, // BC_EXIT_LOOPER
        0x0b, 0x63, 0x00, 0x00, // BC_REGISTER_LOOPER
    ];

    fn copy(
        stream: &[u8; 12],
        reads: &mut Vec<(u64, usize)>,
        offset: u64,
        bytes: &mut [u8],
    ) -> bool {
        reads.push((offset, bytes.len()));
        let start = usize::try_from(offset).expect("offset fits usize");
        let source = stream
            .get(start..start + bytes.len())
            .expect("fixture bounds");
        bytes.copy_from_slice(source);
        true
    }

    let (d, c, o) = setup(600);
    let member = bind(&d, c, o, 601);
    let mut apply = |command: BinderCommand| -> Result<(), i32> {
        let result = match command {
            BinderCommand::EnterLooper => d.enter_looper(member),
            BinderCommand::RegisterLooper => d.register_looper(member),
            BinderCommand::ExitLooper => d.exit_looper(member),
            other => panic!("unexpected fixture command: {other:?}"),
        };
        result.map_err(BinderError::errno)
    };
    let mut consumed = 0u64;
    let mut first_reads = Vec::new();
    let first = consume_commands(
        STREAM.len() as u64,
        &mut consumed,
        |offset, bytes| copy(&STREAM, &mut first_reads, offset, bytes),
        &mut apply,
    );
    assert_eq!(first, Err(INVALID.errno()));
    assert_eq!(consumed, 8);
    assert_eq!(snapshot(&d, c, member), (0, 0, false, false));
    assert_eq!(first_reads, [(0u64, 4usize), (4, 4), (8, 4)]);

    assert_eq!(d.set_max_threads(c, 1), Ok(()));
    let mut retry_reads = Vec::new();
    let resumed = consume_commands(
        STREAM.len() as u64,
        &mut consumed,
        |offset, bytes| copy(&STREAM, &mut retry_reads, offset, bytes),
        &mut apply,
    );
    assert_eq!(resumed, Ok(()));
    assert_eq!(consumed, STREAM.len() as u64);
    assert_eq!(retry_reads, [(8u64, 4usize)]);
    assert_eq!(snapshot(&d, c, member), (1, 1, true, true));
}
