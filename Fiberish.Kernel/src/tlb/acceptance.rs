//! B32d independent TLB publication acceptance over the public `crate::tlb` API.

use crate::tlb::*;
use std::sync::mpsc::sync_channel;
use std::thread;
use std::time::Duration;

const WAIT: Duration = Duration::from_secs(5);
const BATCH: usize = 16;
const SENTINEL: u32 = 0x5a5a_a5a5;

fn assert_untouched(buffer: &[u32], from: usize) {
    assert!(buffer[from..].iter().all(|&token| token == SENTINEL));
}

fn batch(writer: usize, wave: usize) -> Vec<u32> {
    let mut tags: Vec<u32> = (0..BATCH)
        .map(|i| 0x1000_0000 | ((writer as u32) << 16) | ((wave as u32) << 12) | i as u32)
        .collect();
    if writer == 0 && wave == 0 {
        tags[0] = 0;
    }
    if writer == 0 && wave == 1 {
        tags[BATCH - 1] = u32::MAX;
    }
    tags
}

fn read_step(log: &TlbLog, local: TlbCursor, out: &mut [u32]) -> (TlbCursor, Vec<u32>) {
    assert_eq!(local.sequence() % BATCH as u64, 0);
    out.fill(SENTINEL);
    let read = log.read_since(local, out);
    match read.change {
        TlbChange::Unchanged => {
            assert_eq!(read.through, local);
            assert_untouched(out, 0);
            (read.through, Vec::new())
        }
        TlbChange::Pages(n) => {
            assert!(n > 0 && n <= out.len());
            assert_eq!(n % BATCH, 0, "snapshot must contain whole batches");
            assert_eq!(read.through.sequence() % BATCH as u64, 0);
            assert_eq!(read.through.sequence(), local.sequence() + n as u64);
            assert_untouched(out, n);
            (read.through, out[..n].to_vec())
        }
        TlbChange::FlushAll => panic!("concurrent pages cannot require a flush"),
    }
}

fn run_concurrent(writers: usize) {
    let log = TlbLog::new().expect("tlb log");
    let zero = log.cursor();
    assert_eq!(zero.sequence(), 0);
    let wave = writers * BATCH;
    thread::scope(|scope| {
        let log_ref = &log;
        let (ready_tx, ready_rx) = sync_channel::<()>(writers);
        let (first_tx, first_rx) = sync_channel::<(u64, usize)>(writers);
        let mut releases = Vec::new();
        let mut handles = Vec::new();
        for writer in 0..writers {
            let (release_tx, release_rx) = sync_channel::<()>(1);
            releases.push(release_tx);
            let ready = ready_tx.clone();
            let first = first_tx.clone();
            handles.push(scope.spawn(move || {
                ready.try_send(()).expect("writer ready");
                release_rx.recv_timeout(WAIT).expect("wave 1 release");
                let one = log_ref
                    .publish_pages(&batch(writer, 0))
                    .expect("wave 1 publish");
                first
                    .try_send((one.sequence(), writer))
                    .expect("first commit");
                release_rx.recv_timeout(WAIT).expect("wave 2 release");
                let two = log_ref
                    .publish_pages(&batch(writer, 1))
                    .expect("wave 2 publish");
                [
                    (one.sequence(), writer, 0usize),
                    (two.sequence(), writer, 1usize),
                ]
            }));
        }
        drop(ready_tx);
        drop(first_tx);
        for _ in 0..writers {
            ready_rx.recv_timeout(WAIT).expect("writer ready");
        }
        let mut out = vec![SENTINEL; TLB_CAPACITY];
        for release in &releases {
            release.try_send(()).expect("wave 1 start");
        }
        let (race1, race1_pages) = read_step(&log, zero, &mut out);
        let mut first = Vec::with_capacity(writers);
        for _ in 0..writers {
            first.push(first_rx.recv_timeout(WAIT).expect("first commit"));
        }
        first.sort_by_key(|&(end, _)| end);
        let mut first_stream = Vec::with_capacity(wave);
        for (index, &(end, writer)) in first.iter().enumerate() {
            assert_eq!(end, (index + 1) as u64 * BATCH as u64);
            first_stream.extend_from_slice(&batch(writer, 0));
        }
        assert!(race1.sequence() <= wave as u64);
        assert_eq!(race1_pages, first_stream[..race1.sequence() as usize]);
        let (mid, mid_pages) = read_step(&log, zero, &mut out);
        assert_eq!(mid.sequence(), wave as u64);
        assert_eq!(mid_pages, first_stream);
        let mut local = mid;

        for release in &releases {
            release.try_send(()).expect("wave 2 start");
        }
        let (race2, race2_pages) = read_step(&log, local, &mut out);
        let mut commits = Vec::with_capacity(2 * writers);
        for handle in handles {
            commits.extend(handle.join().expect("writer join"));
        }
        commits.sort_by_key(|&(end, _, _)| end);
        assert_eq!(commits.len(), 2 * writers);
        let mut next_wave = vec![0usize; writers];
        for (index, &(end, writer, step)) in commits.iter().enumerate() {
            assert_eq!(end, (index + 1) as u64 * BATCH as u64);
            assert_eq!(step, next_wave[writer], "writer commits strictly increase");
            next_wave[writer] += 1;
        }
        assert!(next_wave.iter().all(|&step| step == 2));
        let mut canonical = Vec::with_capacity(2 * wave);
        for &(_, writer, step) in &commits {
            canonical.extend_from_slice(&batch(writer, step));
        }
        assert_eq!(first_stream, canonical[..wave]);
        assert!(race2.sequence() <= (2 * wave) as u64);
        assert_eq!(
            race2_pages,
            canonical[local.sequence() as usize..race2.sequence() as usize]
        );
        local = race2;
        let (done, tail) = read_step(&log, local, &mut out);
        assert_eq!(done.sequence(), (2 * wave) as u64);
        assert_eq!(tail, canonical[local.sequence() as usize..]);
        local = done;
        let (quiet, quiet_pages) = read_step(&log, local, &mut out);
        assert_eq!(quiet, local);
        assert!(quiet_pages.is_empty());
    });
}

#[test]
fn concurrent_writers_and_reader_keep_exact_order() {
    for writers in [2, 4] {
        run_concurrent(writers);
    }
}

#[test]
fn held_snapshot_ring_lag_catchup_and_foreign_log() {
    assert_eq!(TLB_CAPACITY, 1024);
    let log = TlbLog::new().expect("tlb log");
    let other = TlbLog::new().expect("other tlb log");
    let baseline = log.cursor();
    assert_eq!(baseline.sequence(), 0);
    assert_ne!(baseline, other.cursor());

    let prefix = [0u32, 0x1111_0000, u32::MAX];
    let first = log.publish_pages(&prefix).expect("prefix publish");
    assert_eq!(first.sequence(), prefix.len() as u64);
    let mut snapshot = [SENTINEL; 16];
    let read = log.read_since(baseline, &mut snapshot);
    assert_eq!(read.change, TlbChange::Pages(prefix.len()));
    assert_eq!(read.through, first);
    assert_eq!(&snapshot[..prefix.len()], &prefix);
    assert_untouched(&snapshot, prefix.len());
    let saved = snapshot;
    let held = read.through;
    assert_eq!(log.publish_pages(&[]).expect("empty publish"), held);

    let chunk: Vec<u32> = (0..TLB_CAPACITY as u32).map(|i| 0x4000_0000 | i).collect();
    let b_cursor = thread::scope(|scope| {
        let log_ref = &log;
        let chunk_ref = &chunk;
        let (first_tx, first_rx) = sync_channel::<TlbCursor>(1);
        let (next_tx, next_rx) = sync_channel::<()>(1);
        let handle = scope.spawn(move || {
            let a = log_ref.publish_pages(chunk_ref).expect("capacity publish");
            first_tx.try_send(a).expect("first cursor");
            next_rx.recv_timeout(WAIT).expect("overflow gate");
            log_ref
                .publish_pages(&[0x1234_5678])
                .expect("overflow publish")
        });
        let a = first_rx.recv_timeout(WAIT).expect("capacity cursor");
        assert_eq!(a.sequence(), held.sequence() + TLB_CAPACITY as u64);
        let mut out = vec![SENTINEL; TLB_CAPACITY];
        let read = log.read_since(held, &mut out);
        assert_eq!(read.change, TlbChange::Pages(TLB_CAPACITY));
        assert_eq!(read.through, a);
        assert_eq!(out, chunk);
        assert_eq!(snapshot, saved);
        next_tx.try_send(()).expect("overflow start");
        handle.join().expect("writer join")
    });
    assert_eq!(
        b_cursor.sequence(),
        held.sequence() + TLB_CAPACITY as u64 + 1
    );

    let current = log.cursor();
    assert_eq!(current.sequence(), b_cursor.sequence());
    let mut overflow = vec![SENTINEL; TLB_CAPACITY + 1];
    let stale = log.read_since(held, &mut overflow);
    assert_eq!(stale.change, TlbChange::FlushAll);
    assert_eq!(stale.through, current);
    assert!(overflow.iter().all(|&token| token == SENTINEL));
    assert_eq!(snapshot, saved);

    let mut local = stale.through;
    let two = log
        .publish_pages(&[0x1111_2222, 0x3333_4444])
        .expect("two pages");
    let mut short = [SENTINEL; 1];
    let denied = log.read_since(local, &mut short);
    assert_eq!(denied.change, TlbChange::FlushAll);
    assert_eq!(denied.through, two);
    assert_untouched(&short, 0);
    local = denied.through;

    let next = log.publish_pages(&[0x5555_6666]).expect("post flush page");
    let mut out = [SENTINEL; 4];
    let read = log.read_since(local, &mut out);
    assert_eq!(read.change, TlbChange::Pages(1));
    assert_eq!(out[0], 0x5555_6666);
    assert_untouched(&out, 1);
    assert_eq!(read.through, next);
    let target = next.sequence();

    let fill = vec![0x9999_0000u32; TLB_CAPACITY];
    assert_eq!(
        other.publish_pages(&fill).expect("other fill").sequence(),
        TLB_CAPACITY as u64
    );
    let remainder: Vec<u32> = (0..target as usize - TLB_CAPACITY)
        .map(|i| 0x8800_0000 | i as u32)
        .collect();
    let other_cursor = other.publish_pages(&remainder).expect("other remainder");
    assert_eq!(other_cursor.sequence(), target);
    let foreign = other.cursor();
    assert_eq!(foreign.sequence(), target);
    let mut foreign_out = [SENTINEL; 4];
    let rejected = log.read_since(foreign, &mut foreign_out);
    assert_eq!(rejected.change, TlbChange::FlushAll);
    assert_eq!(rejected.through, log.cursor());
    assert_eq!(rejected.through.sequence(), target);
    assert_untouched(&foreign_out, 0);
}

#[test]
fn writer_local_cursor_sees_siblings_and_flush_fence_dominates() {
    let log = TlbLog::new().expect("tlb log");
    let a_local = log.cursor();
    assert_eq!(a_local.sequence(), 0);
    let b_published = thread::scope(|scope| {
        scope
            .spawn(|| log.publish_pages(&[0xb0, 0xb1]).expect("B publish"))
            .join()
            .expect("B join")
    });
    assert_eq!(b_published.sequence(), 2);
    let a_published = log.publish_pages(&[0xb1, 0xa0]).expect("A publish");
    assert_eq!(a_published.sequence(), 4);
    assert_eq!(a_local.sequence(), 0);
    let mut out = [SENTINEL; 8];
    let read = log.read_since(a_local, &mut out);
    assert_eq!(read.change, TlbChange::Pages(4));
    assert_eq!(&out[..4], &[0xb0, 0xb1, 0xb1, 0xa0]);
    assert_untouched(&out, 4);
    assert_eq!(read.through, a_published);
    let mut local = read.through;

    let stale = local;
    let flushed = log.publish_all().expect("publish all");
    assert_eq!(flushed.sequence(), stale.sequence() + 1);
    let after = log.publish_pages(&[0xc0, 0xc1]).expect("after flush");
    assert_eq!(after.sequence(), flushed.sequence() + 2);
    let mut fence = [SENTINEL; 8];
    let dump = log.read_since(stale, &mut fence);
    assert_eq!(dump.change, TlbChange::FlushAll);
    assert_eq!(dump.through, after);
    assert_untouched(&fence, 0);
    local = dump.through;

    out.fill(SENTINEL);
    let quiet = log.read_since(local, &mut out);
    assert_eq!(quiet.change, TlbChange::Unchanged);
    assert_eq!(quiet.through, local);
    assert_untouched(&out, 0);

    let later = log.publish_pages(&[0xd0]).expect("later page");
    let read = log.read_since(local, &mut out);
    assert_eq!(read.change, TlbChange::Pages(1));
    assert_eq!(out[0], 0xd0);
    assert_untouched(&out, 1);
    assert_eq!(read.through, later);
    local = read.through;

    let big = vec![0xe0; TLB_CAPACITY + 1];
    let big_cursor = log.publish_pages(&big).expect("oversize publish");
    assert_eq!(big_cursor.sequence(), local.sequence() + 1);
    let dump = log.read_since(local, &mut fence);
    assert_eq!(dump.change, TlbChange::FlushAll);
    assert_eq!(dump.through, big_cursor);
    assert_untouched(&fence, 0);
}
