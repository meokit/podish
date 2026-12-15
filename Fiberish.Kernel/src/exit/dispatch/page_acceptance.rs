//! Public-API page-read acceptance tests over a private file-backed scratch.

use crate::resident::{
    DispatchGroup, DispatchSession, DispatchTask, Disposition, PageReadTicket, ReadySpec,
    RunTicket, WaitOutcome,
};
use std::fs::{File, OpenOptions};
use std::io::Write;
use std::path::PathBuf;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::mpsc::{self, Receiver, RecvTimeoutError, SyncSender};
use std::thread;
use std::time::Duration;

const PAGE: usize = 4096;
const NOW: i64 = 0;
const WAIT: Duration = Duration::from_secs(5);

struct Scratch {
    path: PathBuf,
    file: File,
    contents: Vec<u8>,
}

impl Scratch {
    fn new(contents: Vec<u8>) -> Self {
        static NEXT: AtomicU64 = AtomicU64::new(0);
        let id = NEXT.fetch_add(1, Ordering::Relaxed);
        let path = std::env::temp_dir().join(format!("fp-{}-{id}.bin", std::process::id()));
        let file = OpenOptions::new()
            .read(true)
            .write(true)
            .create_new(true)
            .open(&path)
            .expect("scratch");
        let mut scratch = Self {
            path,
            file,
            contents,
        };
        scratch.file.write_all(&scratch.contents).expect("write");
        scratch.file.flush().expect("flush");
        scratch
    }
}

impl Drop for Scratch {
    fn drop(&mut self) {
        let _ = std::fs::remove_file(&self.path);
    }
}

#[cfg(unix)]
fn read_page(file: &File, offset: i64) -> Vec<u8> {
    use std::os::unix::fs::FileExt;
    let mut buffer = [0u8; PAGE];
    let read = file.read_at(&mut buffer, offset as u64).expect("read");
    buffer[..read].to_vec()
}

#[cfg(not(unix))]
fn read_page(file: &File, offset: i64) -> Vec<u8> {
    use std::io::{Read, Seek, SeekFrom};
    let mut file = file.try_clone().expect("clone scratch");
    file.seek(SeekFrom::Start(offset as u64)).expect("seek");
    let mut buffer = [0u8; PAGE];
    let read = file.read(&mut buffer).expect("read");
    buffer[..read].to_vec()
}

fn pattern(len: usize) -> Vec<u8> {
    (0..len)
        .map(|i| ((i.wrapping_mul(37).wrapping_add(11)) ^ (i >> 8)) as u8)
        .collect()
}

fn spec(allowed: u64, order: i64) -> ReadySpec {
    ReadySpec {
        allowed,
        rank: 10,
        since: 0,
        order,
    }
}

fn admit(group: &DispatchGroup, tid: i32, engine: u64, allowed: u64, order: i64) -> DispatchTask {
    group
        .admit(tid, engine, spec(allowed, order))
        .expect("admit task")
}

fn once(
    session: &DispatchSession,
    lane: u32,
    tid: i32,
    mut execute: impl FnMut(RunTicket) -> Disposition,
) -> RunTicket {
    let mut fresh = None;
    let ran = session.run_ready(
        lane,
        1,
        || NOW,
        |run| {
            fresh = Some(run);
            execute(run)
        },
    );
    let fresh = fresh.expect("run ticket");
    assert_eq!((ran, fresh.tid(), fresh.lane()), (1, tid, lane));
    fresh
}

fn park(
    session: &DispatchSession,
    lane: u32,
    tid: i32,
    ino: i64,
    offset: i64,
) -> (RunTicket, PageReadTicket) {
    let mut ticket = None;
    let run = once(session, lane, tid, |run| {
        ticket = Some(session.submit_page_read(run, ino, offset).expect("submit"));
        Disposition::Park
    });
    (run, ticket.expect("page read ticket"))
}

fn start(session: &DispatchSession, ticket: PageReadTicket, ino: i64, offset: i64) {
    assert_eq!(session.start_page_read(), Some((ticket, ino, offset)));
}

fn complete(
    session: &DispatchSession,
    ticket: PageReadTicket,
    file: &Scratch,
    offset: i64,
) -> Vec<u8> {
    let mut scratch = read_page(&file.file, offset);
    let expected = scratch.clone();
    let result = scratch.len() as i32;
    assert!(session.complete_page_read(ticket, result, &scratch, NOW));
    scratch.fill(0xEE);
    let _ = std::hint::black_box(&scratch);
    assert!(!session.complete_page_read(ticket, result, &expected, NOW));
    expected
}

fn take(session: &DispatchSession, run: RunTicket, ticket: PageReadTicket, expected: &[u8]) {
    let result = expected.len() as i32;
    if !expected.is_empty() {
        let mut small = vec![0xA5u8; expected.len() - 1];
        assert_eq!(session.take_page_read(run, &mut small), None);
        assert!(small.iter().all(|&byte| byte == 0xA5));
    }
    let mut output = vec![0xA5u8; expected.len() + 7];
    assert_eq!(
        session.take_page_read(run, &mut output),
        Some((ticket, result))
    );
    assert_eq!(&output[..expected.len()], expected);
    assert!(output[expected.len()..].iter().all(|&byte| byte == 0xA5));
    assert_eq!(session.take_page_read(run, &mut output), None);
}

fn send<T: std::fmt::Debug>(tx: &SyncSender<T>, value: T) {
    tx.try_send(value).expect("bounded gate send");
}

fn recv<T>(rx: &Receiver<T>) -> T {
    rx.recv_timeout(WAIT)
        .unwrap_or_else(|error| panic!("gate failed: {error:?}"))
}

fn release(rx: &Receiver<()>) -> bool {
    match rx.recv_timeout(WAIT) {
        Ok(()) => true,
        Err(RecvTimeoutError::Disconnected) => false,
        Err(RecvTimeoutError::Timeout) => panic!("held gate timed out"),
    }
}

#[test]
fn file_pages_copy_full_short_and_eof_with_retry_and_scratch_poison() {
    let session = DispatchSession::default();
    let group = session.create_group(1000).expect("group");
    let task = admit(&group, 1001, 1, 0b1, 0);
    let file = Scratch::new(pattern(PAGE * 2 + 137));
    let submit = |run, offset| session.submit_page_read(run, 0x7001, offset).expect("page");

    let _ = once(&session, 0, 1001, |run| {
        let ticket = submit(run, 0);
        assert_eq!(session.submit_page_read(run, 0x7001, PAGE as i64), Err(-16));
        start(&session, ticket, 0x7001, 0);
        let expected = complete(&session, ticket, &file, 0);
        assert_eq!(expected.as_slice(), &file.contents[..PAGE]);
        assert_eq!(session.submit_page_read(run, 0x7001, PAGE as i64), Err(-16));
        take(&session, run, ticket, &expected);
        Disposition::Park
    });
    assert_eq!(session.run_ready(0, 1, || NOW, |_| panic!("requeued")), 0);
    assert!(task.wake(NOW));

    let _ = once(&session, 0, 1001, |run| {
        let short = submit(run, (PAGE * 2) as i64);
        start(&session, short, 0x7001, (PAGE * 2) as i64);
        let short_expected = complete(&session, short, &file, (PAGE * 2) as i64);
        assert_eq!(short_expected.as_slice(), &file.contents[PAGE * 2..]);
        take(&session, run, short, &short_expected);

        let eof = submit(run, (PAGE * 3) as i64);
        start(&session, eof, 0x7001, (PAGE * 3) as i64);
        let eof_expected = complete(&session, eof, &file, (PAGE * 3) as i64);
        assert!(eof_expected.is_empty());
        take(&session, run, eof, &eof_expected);
        Disposition::Exit
    });
    assert_eq!(session.run_ready(0, 1, || NOW, |_| panic!("ran")), 0);
    assert!(session.start_page_read().is_none());
    assert!(!task.close());
}

#[test]
fn withheld_and_out_of_order_pages_reject_stale_reuse() {
    const TGID: i32 = 1100;
    const TID_A: i32 = 1101;
    const TID_B: i32 = 1102;
    const ENGINE_A: u64 = 11;
    const ENGINE_B: u64 = 12;
    const INO: i64 = 0x7011;
    let session = DispatchSession::default();
    let group = session.create_group(TGID).expect("group");
    let task_a = admit(&group, TID_A, ENGINE_A, 0b1, 0);
    let task_b = admit(&group, TID_B, ENGINE_B, 0b1, 1);
    let file = Scratch::new(pattern(PAGE * 2 + 37));
    let submit = |run, offset| session.submit_page_read(run, INO, offset).expect("page");

    let (ready_tx, ready_rx) = mpsc::sync_channel::<PageReadTicket>(1);
    let (cmd_tx, cmd_rx) = mpsc::sync_channel::<()>(1);
    let owner = thread::current().id();
    thread::scope(|scope| {
        let cmd_tx = cmd_tx;
        let s = &session;
        let f = &file;
        let worker = scope.spawn(move || {
            let id = thread::current().id();
            assert_ne!(id, owner);
            let park_submit = |tid: i32, offset: i64| {
                let mut ticket = None;
                let _ = once(s, 0, tid, |run| {
                    assert_eq!(thread::current().id(), id);
                    ticket = Some(submit(run, offset));
                    Disposition::Park
                });
                ticket.expect("ticket")
            };
            let a = park_submit(TID_A, 0);
            send(&ready_tx, a);
            if !release(&cmd_rx) {
                return;
            }
            let b = park_submit(TID_B, PAGE as i64);
            send(&ready_tx, b);
            if !release(&cmd_rx) {
                return;
            }
            let _ = once(s, 0, TID_B, |run| {
                assert_eq!(thread::current().id(), id);
                take(s, run, b, &f.contents[PAGE..PAGE * 2]);
                Disposition::Exit
            });
            if ready_tx.try_send(b).is_err() || !release(&cmd_rx) {
                return;
            }
            let _ = once(s, 0, TID_A, |run| {
                assert_eq!(thread::current().id(), id);
                take(s, run, a, &f.contents[..PAGE]);
                Disposition::Exit
            });
        });
        let ticket_a = recv(&ready_rx);
        start(&session, ticket_a, INO, 0);
        assert!(session.start_page_read().is_none());
        send(&cmd_tx, ());
        let ticket_b = recv(&ready_rx);
        start(&session, ticket_b, INO, PAGE as i64);
        let _ = complete(&session, ticket_b, &file, PAGE as i64);
        send(&cmd_tx, ());
        assert_eq!(recv(&ready_rx), ticket_b);
        assert_eq!(session.run_ready(0, 1, || NOW, |_| panic!("A early")), 0);
        let _ = complete(&session, ticket_a, &file, 0);
        send(&cmd_tx, ());
        worker.join().expect("worker");
    });
    assert!(!task_a.close() && !task_b.close());
    assert!(group.close());

    let old_group = session.create_group(TGID).expect("old group");
    let _old_task = admit(&old_group, TID_A, ENGINE_A, 0b1, 0);
    let (old_run, old_ticket) = park(&session, 0, TID_A, INO, 0);
    start(&session, old_ticket, INO, 0);
    assert!(old_group.close());
    assert!(session.start_page_read().is_none());

    let new_group = session.create_group(TGID).expect("new group");
    let new_task = admit(&new_group, TID_A, ENGINE_A, 0b1, 0);
    let (new_run, new_ticket) = park(&session, 0, TID_A, INO, PAGE as i64);
    assert!(new_run.epoch() != old_run.epoch() && new_ticket != old_ticket);
    start(&session, new_ticket, INO, PAGE as i64);
    assert!(!session.complete_page_read(old_ticket, PAGE as i32, &file.contents[..PAGE], NOW));
    assert_eq!(
        session.run_ready(
            0,
            1,
            || NOW,
            |_| panic!("replacement dispatched while waiting")
        ),
        0
    );
    let replacement = complete(&session, new_ticket, &file, PAGE as i64);
    assert_eq!(replacement.as_slice(), &file.contents[PAGE..PAGE * 2]);
    assert!(!session.complete_page_read(old_ticket, PAGE as i32, &file.contents[..PAGE], NOW));
    let mut old_out = vec![0xA5u8; PAGE + 5];
    assert_eq!(session.take_page_read(old_run, &mut old_out), None);
    assert!(old_out.iter().all(|&byte| byte == 0xA5));
    let fresh = once(&session, 0, TID_A, |run| {
        assert!(run.epoch() == new_run.epoch());
        assert!(run.generation() != new_run.generation());
        take(&session, run, new_ticket, &replacement);
        Disposition::Exit
    });
    assert!(fresh.epoch() != old_run.epoch() && new_run.generation() != old_run.generation());
    assert!(!new_task.close());
}

#[test]
fn sixteen_active_pages_promote_fifo_on_take_and_close() {
    let session = DispatchSession::default();
    let group = session.create_group(3000).expect("group");
    let file = Scratch::new(pattern(PAGE * 2 + 53));
    let mut active = Vec::with_capacity(16);
    for index in 0..16i32 {
        let tid = 3001 + index;
        let offset = i64::from(index) * PAGE as i64;
        let task = admit(&group, tid, 100 + index as u64, 0b1, i64::from(index));
        let (_, ticket) = park(&session, 0, tid, 0x7031, offset);
        start(&session, ticket, 0x7031, offset);
        active.push((task, ticket, offset));
    }
    assert!(session.start_page_read().is_none());

    let wait = |tid, engine, order| {
        let task = admit(&group, tid, engine, 0b1, order);
        let ticket = park(&session, 0, tid, 0x7031, order * PAGE as i64).1;
        (task, ticket)
    };
    let (task17, ticket17) = wait(3018, 117, 17);
    let (task18, ticket18) = wait(3019, 118, 18);
    let (task19, ticket19) = wait(3020, 119, 19);
    assert!(session.start_page_read().is_none());
    assert!(task19.close());
    assert!(!session.complete_page_read(ticket19, 0, &[], NOW));

    let ticket0 = active[0].1;
    let expected0 = complete(&session, ticket0, &file, active[0].2);
    assert_eq!(expected0.as_slice(), &file.contents[..PAGE]);
    assert!(session.start_page_read().is_none());
    let _ = once(&session, 0, 3001, |run| {
        take(&session, run, ticket0, &expected0);
        Disposition::Exit
    });
    start(&session, ticket17, 0x7031, 17 * PAGE as i64);
    assert!(session.start_page_read().is_none());

    assert!(task17.close());
    assert!(!session.complete_page_read(ticket17, 0, &[], NOW));
    start(&session, ticket18, 0x7031, 18 * PAGE as i64);
    assert!(session.start_page_read().is_none());

    let task20 = admit(&group, 3021, 120, 0b1, 20);
    let ticket20 = park(&session, 0, 3021, 0x7031, 20 * PAGE as i64).1;
    assert!(session.start_page_read().is_none());
    assert!(session.complete_page_read(ticket18, 0, &[], NOW));
    assert!(!session.complete_page_read(ticket18, 0, &[], NOW));
    assert!(session.start_page_read().is_none());
    assert!(task18.close());
    assert!(!session.complete_page_read(ticket18, 0, &[], NOW));
    start(&session, ticket20, 0x7031, 20 * PAGE as i64);
    assert!(session.start_page_read().is_none());
    assert!(task20.close());
    assert!(!session.complete_page_read(ticket20, 0, &[], NOW));
}

#[test]
fn pause_suppresses_publication_and_early_reply_migrates_after_retirement() {
    const TGID_A: i32 = 4000;
    const TID_A: i32 = 4001;
    const TGID_B: i32 = 4100;
    const TID_B: i32 = 4101;
    const INO: i64 = 0x7051;
    let session = DispatchSession::default();
    let file = Scratch::new(pattern(PAGE * 2 + 37));
    let submit = |run, offset| session.submit_page_read(run, INO, offset).expect("page");

    let group = session.create_group(TGID_A).expect("group");
    let task = admit(&group, TID_A, 1, 0b11, 0);
    let mut ticket_a = None;
    let old_run = once(&session, 0, TID_A, |run| {
        ticket_a = Some(submit(run, 0));
        Disposition::Requeue
    });
    let ticket_a = ticket_a.expect("ticket");
    start(&session, ticket_a, INO, 0);
    assert_eq!(session.run_ready(0, 1, || NOW, |_| panic!("requeued")), 0);
    assert!(!task.wake(NOW));
    let pause = group.pause_memory().expect("pause");
    let idle = session.arm_idle(1, NOW).expect("idle");
    assert_eq!(idle.recheck(), Ok(None));
    let expected_a = complete(&session, ticket_a, &file, 0);
    assert_eq!(expected_a.as_slice(), &file.contents[..PAGE]);
    assert_eq!(idle.recheck(), Ok(None));
    assert_eq!(session.run_ready(0, 1, || NOW, |_| panic!("paused")), 0);
    drop(pause);
    assert_eq!(idle.recheck(), Ok(Some(WaitOutcome::Notified)));
    drop(idle);
    let fresh = once(&session, 1, TID_A, |run| {
        take(&session, run, ticket_a, &expected_a);
        Disposition::Exit
    });
    assert!(old_run.lane() == 0 && fresh.lane() == 1 && fresh.epoch() == old_run.epoch());
    assert!(fresh.generation() != old_run.generation() && !task.close());

    let group_b = session.create_group(TGID_B).expect("group b");
    let task_b = admit(&group_b, TID_B, 2, 0b11, 0);
    let (sub_tx, sub_rx) = mpsc::sync_channel::<(RunTicket, PageReadTicket)>(1);
    let (release_tx, release_rx) = mpsc::sync_channel::<()>(1);
    let (old_run_b, ticket_b) = thread::scope(|scope| {
        let release_tx = release_tx;
        let s = &session;
        let worker = scope.spawn(move || {
            let _ = once(s, 0, TID_B, |run| {
                let current = submit(run, PAGE as i64);
                send(&sub_tx, (run, current));
                if release(&release_rx) {
                    Disposition::Park
                } else {
                    Disposition::Exit
                }
            });
        });
        let (run_b, ticket_b) = recv(&sub_rx);
        let idle = session.arm_idle(1, NOW).expect("idle");
        assert_eq!(idle.recheck(), Ok(None));
        start(&session, ticket_b, INO, PAGE as i64);
        let expected_b = complete(&session, ticket_b, &file, PAGE as i64);
        assert_eq!(expected_b.as_slice(), &file.contents[PAGE..PAGE * 2]);
        assert_eq!(idle.recheck(), Ok(None));
        drop(idle);
        assert_eq!(session.run_ready(1, 1, || NOW, |_| panic!("early")), 0);
        let idle = session.arm_idle(1, NOW).expect("idle again");
        send(&release_tx, ());
        worker.join().expect("worker");
        assert_eq!(idle.recheck(), Ok(Some(WaitOutcome::Notified)));
        (run_b, ticket_b)
    });
    let fresh_b = once(&session, 1, TID_B, |run| {
        take(&session, run, ticket_b, &file.contents[PAGE..PAGE * 2]);
        Disposition::Exit
    });
    assert!(old_run_b.lane() == 0 && fresh_b.lane() == 1 && fresh_b.epoch() == old_run_b.epoch());
    assert!(fresh_b.generation() != old_run_b.generation() && !task_b.close());
}
