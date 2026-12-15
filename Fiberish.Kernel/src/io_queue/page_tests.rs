use super::*;
use std::ptr::null;

fn submit(q: &mut IoQueue, op: i32, ino: i64, offset: i64, len: i32) -> i32 {
    let data = vec![42u8; len as usize];
    unsafe {
        fk_io_submit(
            q,
            op,
            ino,
            offset,
            len,
            if op == WRITE { data.as_ptr() } else { null() },
        )
    }
}

fn next_id(q: &mut IoQueue) -> i32 {
    let mut sub = Submission::default();
    fk_io_next(q, &mut sub);
    sub.id
}

fn credits(q: &mut IoQueue) -> (usize, usize) {
    let admission = q.admission();
    (admission.used, admission.bytes)
}

fn wait_ids(q: &IoQueue) -> Vec<i32> {
    q.waits.keys().copied().collect()
}

fn pending_ids(q: &IoQueue) -> Vec<i32> {
    q.pending.iter().map(|r| r.sub.id).collect()
}

#[test]
fn page_submit_validates_allocates_and_retires() {
    let mut q = IoQueue::default();
    let overflow = (i64::MAX / 4096) * 4096;
    for (ino, offset) in [
        (-1, 0),
        (1, -4096),
        (1, 1),
        (1, 4095),
        (1, 4097),
        (1, overflow),
    ] {
        assert_eq!(q.submit_page_or_wait(ino, offset), Err(INVALID));
        assert_eq!(q.admission().last, 0);
        assert_eq!(credits(&mut q), (0, 0));
        assert!(q.waits.is_empty());
    }
    q.admission().last = i32::MAX;
    assert_eq!(q.submit_page_or_wait(1, 0), Err(-75));
    assert_eq!(q.admission().last, i32::MAX);
    assert!(q.waits.is_empty());

    let mut q = IoQueue::default();
    let id = q.submit_page_or_wait(7, 8192).unwrap();
    assert_eq!(id, 1);
    assert_eq!(q.admission().last, 1);
    assert_eq!(credits(&mut q), (1, 4096));
    assert_eq!(pending_ids(&q), [id]);
    assert_eq!(
        q.pending[0].sub,
        Submission {
            id,
            length: 4096,
            ino: 7,
            offset: 8192,
            op: READ,
        }
    );
    assert_eq!(q.start_page(), Some((id, 7, 8192)));
    assert_eq!(q.start_page(), None);
    assert!(q.finish_page(id, 3, b"abc"));
    assert_eq!(q.page_result(id), Some((3, b"abc".as_slice())));
    assert_eq!(fk_io_retire(&mut q, id), 0);
    assert_eq!(credits(&mut q), (0, 0));
    assert_eq!(q.page_result(id), None);
}

#[test]
fn start_page_shares_selector_and_respects_mutation_barriers() {
    let mut q = IoQueue::default();
    let write = submit(&mut q, WRITE, 1, 0, 4);
    let short = submit(&mut q, READ, 2, 0, 8);
    let same_page = q.submit_page_or_wait(1, 0).unwrap();
    let other_page = q.submit_page_or_wait(2, 4096).unwrap();

    assert_eq!(q.start_page(), None);
    assert_eq!(pending_ids(&q), [write, short, same_page, other_page]);
    assert!(q.pending.iter().all(|r| r.phase == Phase::Queued));
    assert_eq!(q.active, 0);

    assert_eq!(next_id(&mut q), write);
    assert_eq!(q.start_page(), None);
    assert_eq!(q.active, 1);
    assert_eq!(q.pending[1].phase, Phase::Queued);

    assert_eq!(next_id(&mut q), short);
    assert_eq!(q.active, 2);
    assert_eq!(q.start_page(), Some((other_page, 2, 4096)));
    assert_eq!(q.active, 3);
    assert_eq!(q.start_page(), None);

    assert_eq!(fk_io_retire(&mut q, write), 0);
    assert_eq!(q.pending[0].phase, Phase::Detached);
    assert_eq!(q.active, 3);
    assert_eq!(q.start_page(), None);
    assert_eq!(fk_io_complete(&mut q, write, 0), 0);
    assert_eq!(q.active, 2);
    assert_eq!(q.start_page(), Some((same_page, 1, 0)));
    assert_eq!(q.active, 3);
}

#[test]
fn same_inode_reads_run_concurrently_and_complete_independently() {
    let mut q = IoQueue::default();
    let abi = submit(&mut q, READ, 5, 0, 4096);
    let first = q.submit_page_or_wait(5, 4096).unwrap();
    let second = q.submit_page_or_wait(5, 8192).unwrap();

    assert_eq!(q.start_page(), Some((abi, 5, 0)));
    assert_eq!(q.start_page(), Some((first, 5, 4096)));
    assert_eq!(q.start_page(), Some((second, 5, 8192)));
    assert_eq!(q.active, 3);

    assert_eq!(fk_io_complete(&mut q, abi, 4), 0);
    assert_eq!(q.page_result(abi), Some((4, [0u8; 4].as_slice())));
    assert!(q.finish_page(first, 6, b"second"));
    assert_eq!(q.page_result(first), Some((6, b"second".as_slice())));
    assert!(q.finish_page(second, -13, &[]));
    assert_eq!(q.page_result(second), Some((-13, b"".as_slice())));

    assert_eq!(credits(&mut q), (3, 3 * 4096));
    for id in [abi, first, second] {
        assert_eq!(fk_io_retire(&mut q, id), 0);
    }
    assert_eq!(credits(&mut q), (0, 0));
}

#[test]
fn finish_page_rejects_bad_completions_without_mutation() {
    let mut q = IoQueue::default();
    let id = q.submit_page_or_wait(3, 0).unwrap();
    assert!(!q.finish_page(id, 1, b"x"));
    assert_eq!(credits(&mut q), (1, 4096));
    assert_eq!(q.pending[0].phase, Phase::Queued);
    assert!(q.completed.is_empty());

    assert_eq!(q.start_page(), Some((id, 3, 0)));
    assert_eq!(q.active, 1);
    let big = vec![0u8; 4097];
    for (result, data) in [
        (5, b"abc".as_slice()),
        (1, b"xy".as_slice()),
        (0, b"x".as_slice()),
        (-5, b"x".as_slice()),
        (4096, &big[..4095]),
        (4097, big.as_slice()),
    ] {
        assert!(!q.finish_page(id, result, data));
        assert_eq!(q.active, 1);
        assert_eq!(q.pending.len(), 1);
        assert_eq!(q.pending[0].phase, Phase::Active);
        assert!(q.completed.is_empty());
        assert_eq!(credits(&mut q), (1, 4096));
        assert_eq!(q.page_result(id), None);
    }
    assert!(!q.finish_page(id + 100, 1, b"x"));
    assert_eq!(q.active, 1);

    let full = vec![9u8; 4096];
    assert!(q.finish_page(id, 4096, &full));
    assert_eq!(q.page_result(id), Some((4096, full.as_slice())));
    assert!(!q.finish_page(id, 1, b"z"));
    assert_eq!(q.page_result(id), Some((4096, full.as_slice())));
    assert_eq!(credits(&mut q), (1, 4096));
    assert_eq!(fk_io_retire(&mut q, id), 0);
    assert_eq!(credits(&mut q), (0, 0));

    let write = submit(&mut q, WRITE, 4, 0, 4);
    assert_eq!(next_id(&mut q), write);
    assert!(!q.finish_page(write, 1, b"a"));
    assert_eq!(q.pending[0].phase, Phase::Active);
    assert_eq!(q.active, 1);
    assert_eq!(fk_io_complete(&mut q, write, 0), 0);
    assert_eq!(q.page_result(write), None);
    assert_eq!(fk_io_retire(&mut q, write), 0);

    let eof = q.submit_page_or_wait(6, 0).unwrap();
    assert_eq!(q.start_page(), Some((eof, 6, 0)));
    assert!(q.finish_page(eof, 0, &[]));
    assert_eq!(q.page_result(eof), Some((0, b"".as_slice())));
    assert_eq!(fk_io_retire(&mut q, eof), 0);

    let error = q.submit_page_or_wait(7, 0).unwrap();
    assert_eq!(q.start_page(), Some((error, 7, 0)));
    assert!(q.finish_page(error, -5, &[]));
    assert_eq!(q.page_result(error), Some((-5, b"".as_slice())));
    assert_eq!(fk_io_retire(&mut q, error), 0);
}

#[test]
fn occupied_slots_and_unread_bytes_gate_promotion_independently() {
    let mut q = IoQueue::default();
    for i in 0..CAPACITY as i64 {
        assert!(submit(&mut q, READ, 100 + i, 0, 1) > 0);
    }
    let wait = q.submit_page_or_wait(1, 0).unwrap();
    assert_eq!(credits(&mut q), (CAPACITY, CAPACITY));
    assert_eq!(wait_ids(&q), [wait]);
    let victim = q.pending[0].sub.id;
    assert_eq!(fk_io_retire(&mut q, victim), 2);
    assert!(q.waits.is_empty());
    assert_eq!(credits(&mut q), (CAPACITY, CAPACITY - 1 + 4096));
    assert_eq!(*pending_ids(&q).last().unwrap(), wait);

    let mut q = IoQueue::default();
    let page = q.submit_page_or_wait(9, 0).unwrap();
    let write = submit(&mut q, WRITE, 8, 0, (BYTES - 4096) as i32);
    let wait = q.submit_page_or_wait(10, 0).unwrap();
    assert_eq!(credits(&mut q), (2, BYTES));
    assert_eq!(wait_ids(&q), [wait]);
    assert_eq!(q.start_page(), Some((page, 9, 0)));
    assert!(q.finish_page(page, 5, b"hello"));
    assert_eq!(q.page_result(page), Some((5, b"hello".as_slice())));
    assert_eq!(credits(&mut q), (2, BYTES));
    assert_eq!(wait_ids(&q), [wait]);

    assert_eq!(fk_io_retire(&mut q, write), 2);
    assert!(q.waits.is_empty());
    assert_eq!(credits(&mut q), (2, 8192));
    assert_eq!(*pending_ids(&q).last().unwrap(), wait);
    assert_eq!(fk_io_retire(&mut q, page), 2);
    assert_eq!(credits(&mut q), (1, 4096));
}

#[test]
fn unread_abi_completion_and_fifo_promotion() {
    let mut q = IoQueue::default();
    let first = submit(&mut q, WRITE, 1, 0, 4096);
    assert_eq!(next_id(&mut q), first);
    let second = submit(&mut q, WRITE, 2, 0, (BYTES - 4096) as i32);
    let wait = q.submit_page_or_wait(3, 0).unwrap();
    assert_eq!(credits(&mut q), (2, BYTES));
    assert_eq!(fk_io_complete(&mut q, first, 0), 0);
    assert_eq!(credits(&mut q), (2, BYTES));
    assert_eq!(wait_ids(&q), [wait]);
    assert_eq!(fk_io_retire(&mut q, first), 2);
    assert!(q.waits.is_empty());
    assert_eq!(credits(&mut q), (2, BYTES));
    assert_eq!(q.page_result(first), None);
    assert_eq!(fk_io_retire(&mut q, second), 2);
    assert!(q.waits.is_empty());
    assert_eq!(credits(&mut q), (1, 4096));
    assert_eq!(pending_ids(&q), [wait]);

    let mut q = IoQueue::default();
    let large = submit(&mut q, WRITE, 4, 0, 8192);
    let fill = submit(&mut q, WRITE, 5, 0, (BYTES - 8192) as i32);
    let p1 = q.submit_page_or_wait(1, 0).unwrap();
    let p2 = q.submit_page_or_wait(2, 0).unwrap();
    let p3 = q.submit_page_or_wait(3, 0).unwrap();
    assert_eq!(wait_ids(&q), [p1, p2, p3]);
    assert_eq!(fk_io_retire(&mut q, large), 2);
    assert_eq!(credits(&mut q), (3, BYTES));
    assert_eq!(wait_ids(&q), [p3]);
    let ids = pending_ids(&q);
    assert_eq!(&ids[ids.len() - 2..], [p1, p2]);
    assert_eq!(q.pending[ids.len() - 2].sub.ino, 1);
    assert_eq!(q.pending[ids.len() - 1].sub.ino, 2);
    assert_eq!(fk_io_retire(&mut q, fill), 2);
    assert!(q.waits.is_empty());
    assert_eq!(credits(&mut q), (3, 3 * 4096));
    assert_eq!(*pending_ids(&q).last().unwrap(), p3);
}

#[test]
fn retire_cancels_wait_and_promotes_on_detached_and_active_read_returns() {
    let mut q = IoQueue::default();
    let fill = submit(&mut q, WRITE, 1, 0, BYTES as i32);
    let w1 = q.submit_page_or_wait(2, 0).unwrap();
    let w2 = q.submit_page_or_wait(3, 0).unwrap();
    let w3 = q.submit_page_or_wait(4, 0).unwrap();
    assert_eq!(wait_ids(&q), [w1, w2, w3]);
    assert_eq!(submit(&mut q, READ, 9, 0, 1), AGAIN);
    assert!(q.blocked);
    assert_eq!(fk_io_retire(&mut q, w1), 0);
    assert_eq!(wait_ids(&q), [w2, w3]);
    assert!(q.blocked);
    assert_eq!(credits(&mut q), (1, BYTES));
    assert_eq!(fk_io_retire(&mut q, fill), 2);
    assert!(!q.blocked);
    assert!(q.waits.is_empty());
    assert_eq!(credits(&mut q), (2, 8192));
    let ids = pending_ids(&q);
    assert_eq!(&ids[ids.len() - 2..], [w2, w3]);

    let mut q = IoQueue::default();
    let write = submit(&mut q, WRITE, 9, 0, BYTES as i32);
    let wait = q.submit_page_or_wait(1, 0).unwrap();
    assert_eq!(next_id(&mut q), write);
    assert_eq!(fk_io_retire(&mut q, write), 0);
    assert_eq!(q.pending[0].phase, Phase::Detached);
    assert_eq!(credits(&mut q), (1, BYTES));
    assert_eq!(wait_ids(&q), [wait]);
    assert_eq!(fk_io_complete(&mut q, write, 0), 0);
    assert!(q.waits.is_empty());
    assert_eq!(credits(&mut q), (1, 4096));
    assert_eq!(pending_ids(&q), [wait]);

    let mut q = IoQueue::default();
    let page = q.submit_page_or_wait(1, 0).unwrap();
    let fill = submit(&mut q, WRITE, 2, 0, (BYTES - 4096) as i32);
    let p1 = q.submit_page_or_wait(3, 0).unwrap();
    let p2 = q.submit_page_or_wait(4, 0).unwrap();
    assert_eq!(q.start_page(), Some((page, 1, 0)));
    assert_eq!(fk_io_retire(&mut q, page), 3);
    assert_eq!(wait_ids(&q), [p2]);
    assert_eq!(credits(&mut q), (2, BYTES));
    assert_eq!(pending_ids(&q), [fill, p1]);
    assert_eq!(fk_io_retire(&mut q, page), 0);
    assert_eq!(fk_io_retire(&mut q, 999), 0);
}

#[test]
fn shutdown_discards_waits_and_keeps_admission_closed() {
    let mut q = IoQueue::default();
    let active = submit(&mut q, WRITE, 1, 0, 4096);
    let queued = submit(&mut q, WRITE, 2, 0, (BYTES - 4096) as i32);
    let wait = q.submit_page_or_wait(3, 0).unwrap();
    assert_eq!(next_id(&mut q), active);
    assert_eq!(wait_ids(&q), [wait]);
    assert_eq!(fk_io_shutdown(&mut q), active);
    assert!(q.admission().closed);
    assert!(q.waits.is_empty());
    assert_eq!(q.active, 0);
    assert_eq!(pending_ids(&q), [queued]);
    assert_eq!(credits(&mut q), (1, (BYTES - 4096)));
    assert_eq!(q.submit_page_or_wait(4, 0), Err(STALE));
    assert_eq!(q.admission().last, wait);
    assert_eq!(credits(&mut q), (1, (BYTES - 4096)));
    assert_eq!(fk_io_retire(&mut q, queued), 0);
    assert_eq!(credits(&mut q), (0, 0));
    assert!(q.waits.is_empty());
    assert_eq!(q.submit_page_or_wait(4, 0), Err(STALE));

    let mut q = IoQueue::default();
    let write = submit(&mut q, WRITE, 5, 0, BYTES as i32);
    let wait = q.submit_page_or_wait(6, 0).unwrap();
    assert_eq!(fk_io_shutdown(&mut q), 0);
    assert!(q.waits.is_empty());
    assert_eq!(credits(&mut q), (0, 0));
    assert_eq!(q.submit_page_or_wait(6, 0), Err(STALE));
    assert_eq!(q.start_page(), None);
    assert_eq!(fk_io_retire(&mut q, write), 0);
    assert_eq!(fk_io_retire(&mut q, wait), 0);
    assert_eq!(q.admission().last, wait);
}

#[test]
fn owner_rechecks_promotion_before_next_and_submit_after_lane_discard() {
    let mut q = IoQueue::default();
    let port = q.lane_port();
    let staged = port.submit(1, 0).unwrap();
    let write = submit(&mut q, WRITE, 2, 0, (BYTES - 4096) as i32);
    let wait = q.submit_page_or_wait(3, 0).unwrap();
    assert_eq!(credits(&mut q), (2, BYTES));
    assert_eq!(wait_ids(&q), [wait]);
    port.discard(staged);
    assert_eq!(credits(&mut q), (1, BYTES - 4096));
    assert_eq!(wait_ids(&q), [wait]);
    assert_eq!(submit(&mut q, READ, 4, 0, 1), AGAIN);
    assert!(q.blocked);
    assert!(q.waits.is_empty());
    assert_eq!(credits(&mut q), (2, BYTES));
    assert_eq!(pending_ids(&q), [write, wait]);

    let mut q = IoQueue::default();
    let port = q.lane_port();
    let staged = port.submit(1, 0).unwrap();
    let write = submit(&mut q, WRITE, 2, 0, (BYTES - 4096) as i32);
    let wait = q.submit_page_or_wait(3, 0).unwrap();
    port.discard(staged);
    assert_eq!(wait_ids(&q), [wait]);
    assert_eq!(next_id(&mut q), write);
    assert!(q.waits.is_empty());
    assert_eq!(credits(&mut q), (2, BYTES));
    assert_eq!(next_id(&mut q), wait);
}

#[test]
fn promoted_page_waits_behind_same_inode_mutation_until_detached_completion() {
    let mut q = IoQueue::default();
    let mutation = submit(&mut q, WRITE, 10, 0, 4096);
    let unrelated = q.submit_page_or_wait(30, 0).unwrap();
    let other = q.submit_page_or_wait(31, 0).unwrap();
    let filler = submit(&mut q, WRITE, 20, 0, (BYTES - 3 * 4096) as i32);
    let blocked = q.submit_page_or_wait(10, 4096).unwrap();
    assert_eq!(credits(&mut q), (4, BYTES));
    assert_eq!(wait_ids(&q), [blocked]);

    assert_eq!(next_id(&mut q), mutation);
    assert_eq!(q.active, 1);
    assert_eq!(q.start_page(), Some((unrelated, 30, 0)));
    assert_eq!(q.active, 2);
    assert!(q.finish_page(unrelated, 4, b"data"));
    assert_eq!(q.active, 1);
    assert_eq!(fk_io_retire(&mut q, unrelated), 2);
    assert!(q.waits.is_empty());
    assert_eq!(credits(&mut q), (4, BYTES));
    assert_eq!(pending_ids(&q), [mutation, other, filler, blocked]);
    assert_eq!(q.pending[3].phase, Phase::Queued);

    assert_eq!(fk_io_retire(&mut q, filler), 2);
    assert_eq!(credits(&mut q), (3, 3 * 4096));
    assert_eq!(pending_ids(&q), [mutation, other, blocked]);
    assert_eq!(q.start_page(), Some((other, 31, 0)));
    assert_eq!(q.active, 2);
    assert_eq!(q.start_page(), None);
    assert_eq!(q.pending[2].phase, Phase::Queued);

    assert_eq!(fk_io_retire(&mut q, mutation), 0);
    assert_eq!(q.pending[0].phase, Phase::Detached);
    assert_eq!(q.start_page(), None);
    assert_eq!(q.pending[2].phase, Phase::Queued);
    assert_eq!(q.active, 2);

    assert_eq!(fk_io_complete(&mut q, mutation, 0), 0);
    assert_eq!(q.active, 1);
    assert_eq!(q.start_page(), Some((blocked, 10, 4096)));
    assert_eq!(q.active, 2);
    assert_eq!(credits(&mut q), (2, 2 * 4096));
}

#[test]
fn last_valid_id_at_saturation_survives_repeated_exhaustion() {
    let mut q = IoQueue::default();
    let fill = submit(&mut q, WRITE, 1, 0, BYTES as i32);
    assert_eq!(fill, 1);
    q.admission().last = i32::MAX - 1;
    let last = q.submit_page_or_wait(2, 0).unwrap();
    assert_eq!(last, i32::MAX);
    assert_eq!(q.admission().last, i32::MAX);
    assert_eq!(wait_ids(&q), [last]);
    assert_eq!(credits(&mut q), (1, BYTES));
    assert_eq!(pending_ids(&q), [fill]);

    for _ in 0..3 {
        assert_eq!(q.submit_page_or_wait(3, 0), Err(-75));
        assert_eq!(q.admission().last, i32::MAX);
        assert_eq!(wait_ids(&q), [last]);
        assert_eq!(credits(&mut q), (1, BYTES));
        assert_eq!(pending_ids(&q), [fill]);
    }

    assert_eq!(fk_io_retire(&mut q, fill), 2);
    assert!(q.waits.is_empty());
    assert_eq!(credits(&mut q), (1, 4096));
    assert_eq!(pending_ids(&q), [last]);
    assert_eq!(q.submit_page_or_wait(4, 0), Err(-75));
    assert_eq!(q.admission().last, i32::MAX);
    assert_eq!(credits(&mut q), (1, 4096));
    assert_eq!(pending_ids(&q), [last]);
    assert_eq!(q.start_page(), Some((last, 2, 0)));
}

#[test]
fn newer_page_queues_behind_remaining_waiters() {
    let mut q = IoQueue::default();
    let large = submit(&mut q, WRITE, 1, 0, 8192);
    let fill = submit(&mut q, WRITE, 2, 0, (BYTES - 8192) as i32);
    let w1 = q.submit_page_or_wait(3, 0).unwrap();
    let w2 = q.submit_page_or_wait(4, 0).unwrap();
    let w3 = q.submit_page_or_wait(5, 0).unwrap();
    assert_eq!(wait_ids(&q), [w1, w2, w3]);
    assert_eq!(fk_io_retire(&mut q, large), 2);
    assert_eq!(wait_ids(&q), [w3]);
    let newer = q.submit_page_or_wait(6, 0).unwrap();
    assert_eq!(wait_ids(&q), [w3, newer]);
    assert_eq!(credits(&mut q), (3, BYTES));

    assert_eq!(fk_io_retire(&mut q, fill), 2);
    assert!(q.waits.is_empty());
    assert_eq!(credits(&mut q), (4, 4 * 4096));
    assert_eq!(pending_ids(&q), [w1, w2, w3, newer]);
}
