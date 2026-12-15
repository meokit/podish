//! Safe Rust TLB invalidation log shared by Native and Browser.
//!
//! Intended to replace the C++ `MmuCore::RuntimeTlbShootdownRing`, which is
//! still the production path until C++/FFI integration lands. The log keeps a
//! fixed ring of exact 32-bit per-core tokens (i386 aligned address or AArch64
//! tag). Each writer publishes a contiguous run of sequences; readers keep a
//! local cursor and apply all changes through `TlbRead::through` before
//! adopting it. A publication's returned cursor is that publication's position
//! only: it never advances any reader cursor and is not a substitute for
//! consuming changes published by concurrent siblings. A foreign or future
//! cursor, a full flush after the cursor, a lag above [`TLB_CAPACITY`], or an
//! output buffer too short for every page yields [`TlbChange::FlushAll`] at a
//! coherent current cursor without touching the output. Publications preserve
//! order and duplicates and never deduplicate tokens across publishers.

use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Mutex, MutexGuard};

mod abi;

/// Maximum number of page tokens retained for a reader behind the cursor.
pub const TLB_CAPACITY: usize = 1024;

static NEXT_IDENTITY: AtomicU64 = AtomicU64::new(0);

// Returns the next nonzero identity or `None` once the u64 space is exhausted.
// The counter stays at `u64::MAX` after exhaustion, so identities are never
// reused.
fn allocate_identity(counter: &AtomicU64) -> Option<u64> {
    counter
        .try_update(Ordering::Relaxed, Ordering::Relaxed, |current| {
            current.checked_add(1)
        })
        .ok()
        .map(|previous| previous + 1)
}

// Splits a `len`-entry span starting at `start` into contiguous and wrapped
// parts of the fixed ring. `len` must not exceed `TLB_CAPACITY`.
fn ring_split(start: usize, len: usize) -> (usize, usize) {
    debug_assert!(start < TLB_CAPACITY && len <= TLB_CAPACITY);
    let first = len.min(TLB_CAPACITY - start);
    (first, len - first)
}

struct LogState {
    entries: [u32; TLB_CAPACITY],
    sequence: u64,
    last_flush_all: u64,
}

/// One core's TLB invalidation stream.
pub struct TlbLog {
    identity: u64,
    committed: AtomicU64,
    state: Mutex<LogState>,
}

/// Caller-local reader cursor. Only the owning caller advances it, and only by
/// adopting a returned `TlbRead::through` after applying local flushes.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct TlbCursor {
    identity: u64,
    sequence: u64,
}

impl TlbCursor {
    /// Returns the sequence included by this cursor.
    pub fn sequence(self) -> u64 {
        self.sequence
    }
}

/// Result of [`TlbLog::read_since`].
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct TlbRead {
    /// Coherent current cursor through which all local flushes are applied.
    pub through: TlbCursor,
    /// Work required to bring a local TLB up to `through`.
    pub change: TlbChange,
}

/// Local TLB action for one snapshot.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum TlbChange {
    /// No publication occurred after the supplied cursor.
    Unchanged,
    /// Apply the first `n` entries written to the output slice, in order.
    Pages(usize),
    /// Flush the whole local TLB instead of reading page tokens.
    FlushAll,
}

impl TlbLog {
    /// Creates a log with a fresh nonzero identity and initial sequence zero.
    /// Returns `None` only if the process-wide identity space is exhausted.
    pub fn new() -> Option<Self> {
        let identity = allocate_identity(&NEXT_IDENTITY)?;
        Some(Self {
            identity,
            committed: AtomicU64::new(0),
            state: Mutex::new(LogState {
                entries: [0; TLB_CAPACITY],
                sequence: 0,
                last_flush_all: 0,
            }),
        })
    }

    fn lock_state(&self) -> MutexGuard<'_, LogState> {
        self.state
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner())
    }

    fn cursor_at(&self, sequence: u64) -> TlbCursor {
        TlbCursor {
            identity: self.identity,
            sequence,
        }
    }

    fn snapshot(&self, sequence: u64, change: TlbChange) -> TlbRead {
        TlbRead {
            through: self.cursor_at(sequence),
            change,
        }
    }

    /// Returns a fresh local TLB baseline. The caller must flush its local TLB
    /// before using this cursor, because the baseline includes all changes
    /// through the current sequence.
    pub fn cursor(&self) -> TlbCursor {
        self.cursor_at(self.committed.load(Ordering::Acquire))
    }

    /// Publishes page tokens in order, preserving duplicates. The returned
    /// cursor is this publication's position only, not a substitute for
    /// consuming sibling changes. An empty slice returns the unchanged current
    /// cursor. More than [`TLB_CAPACITY`] tokens publish one full flush
    /// instead. Returns `None` without mutation if the sequence space is
    /// exhausted.
    pub fn publish_pages(&self, pages: &[u32]) -> Option<TlbCursor> {
        if pages.is_empty() {
            return Some(self.cursor());
        }
        if pages.len() > TLB_CAPACITY {
            return self.publish_all();
        }
        let mut state = self.lock_state();
        let next = state.sequence.checked_add(pages.len() as u64)?;
        let start = (state.sequence % TLB_CAPACITY as u64) as usize;
        let (first_len, second_len) = ring_split(start, pages.len());
        let (head, tail) = state.entries.split_at_mut(start);
        tail[..first_len].copy_from_slice(&pages[..first_len]);
        head[..second_len].copy_from_slice(&pages[first_len..]);
        state.sequence = next;
        // Release only after every ring entry is written under the lock.
        self.committed.store(next, Ordering::Release);
        Some(self.cursor_at(next))
    }

    /// Publishes one explicit full-flush sequence and returns its publication
    /// position only. Returns `None` without mutation if the sequence space is
    /// exhausted.
    pub fn publish_all(&self) -> Option<TlbCursor> {
        let mut state = self.lock_state();
        let next = state.sequence.checked_add(1)?;
        state.sequence = next;
        state.last_flush_all = next;
        self.committed.store(next, Ordering::Release);
        Some(self.cursor_at(next))
    }

    /// Snapshots all changes after `cursor` without consuming or advancing it.
    ///
    /// On [`TlbChange::Pages`], only the returned prefix of `output` is
    /// written. [`TlbChange::Unchanged`] and [`TlbChange::FlushAll`] never
    /// modify `output`.
    pub fn read_since(&self, cursor: TlbCursor, output: &mut [u32]) -> TlbRead {
        let committed = self.committed.load(Ordering::Acquire);
        let fast = if cursor.identity == self.identity {
            committed.checked_sub(cursor.sequence)
        } else {
            None
        };
        let proceed = match fast {
            Some(0) => return self.snapshot(committed, TlbChange::Unchanged),
            Some(lag) if lag <= TLB_CAPACITY as u64 => true,
            _ => false,
        };
        if !proceed {
            return self.snapshot(committed, TlbChange::FlushAll);
        }

        let state = self.lock_state();
        let through = state.sequence;
        // Sequence is monotonic, so cursor.sequence <= committed <= state.sequence.
        let lag = state.sequence - cursor.sequence;
        if lag > TLB_CAPACITY as u64
            || lag > output.len() as u64
            || state.last_flush_all > cursor.sequence
        {
            return self.snapshot(through, TlbChange::FlushAll);
        }
        let lag = lag as usize;
        let start = (cursor.sequence % TLB_CAPACITY as u64) as usize;
        let (first_len, second_len) = ring_split(start, lag);
        output[..first_len].copy_from_slice(&state.entries[start..start + first_len]);
        output[first_len..lag].copy_from_slice(&state.entries[..second_len]);
        self.snapshot(through, TlbChange::Pages(lag))
    }
}

#[cfg(test)]
mod tests {
    use super::{allocate_identity, TlbChange, TlbCursor, TlbLog, TlbRead, TLB_CAPACITY};
    use std::sync::atomic::{AtomicU64, Ordering};

    const SENTINEL: u32 = 0xDEAD_BEEF;

    fn log() -> TlbLog {
        TlbLog::new().expect("identity space available")
    }

    fn expect(
        log: &TlbLog,
        cursor: TlbCursor,
        output: &mut [u32],
        through: TlbCursor,
        change: TlbChange,
    ) -> TlbRead {
        let read = log.read_since(cursor, output);
        assert_eq!(read, TlbRead { through, change });
        read
    }

    #[test]
    fn identity_is_checked_nonzero_and_never_reused() {
        let counter = AtomicU64::new(0);
        assert_eq!(allocate_identity(&counter), Some(1));
        assert_eq!(allocate_identity(&counter), Some(2));

        let near_max = AtomicU64::new(u64::MAX - 1);
        assert_eq!(allocate_identity(&near_max), Some(u64::MAX));
        assert_eq!(allocate_identity(&near_max), None);
        assert_eq!(near_max.load(Ordering::Relaxed), u64::MAX);
        assert_eq!(allocate_identity(&near_max), None);

        let first = log();
        let second = log();
        assert_eq!(first.cursor().sequence(), 0);
        assert_eq!(second.cursor().sequence(), 0);
        assert_ne!(first.cursor(), second.cursor());
        let first_cursor = first.cursor();
        drop(first);
        let replacement = log();
        assert_ne!(replacement.cursor(), first_cursor);
    }

    #[test]
    fn publish_pages_preserves_tokens_duplicates_and_empty_noop() {
        let log = log();
        let baseline = log.cursor();
        let mut unchanged_output = [SENTINEL; 1];
        expect(
            &log,
            baseline,
            &mut unchanged_output,
            baseline,
            TlbChange::Unchanged,
        );
        assert_eq!(unchanged_output, [SENTINEL]);

        assert_eq!(log.publish_pages(&[]), Some(baseline));
        assert_eq!(log.cursor(), baseline);

        let published = log.publish_pages(&[0, u32::MAX, 7, 7]).unwrap();
        assert_eq!(published.sequence(), 4);
        assert_eq!(log.cursor(), published);
        let mut output = [SENTINEL; 5];
        expect(&log, baseline, &mut output, published, TlbChange::Pages(4));
        assert_eq!(output, [0, u32::MAX, 7, 7, SENTINEL]);
    }

    #[test]
    fn publications_do_not_advance_readers_or_skip_siblings() {
        let log = log();
        let local = log.cursor();
        let first = log.publish_pages(&[9]).unwrap();
        let mut untouched = [SENTINEL; 1];
        expect(&log, first, &mut untouched, first, TlbChange::Unchanged);
        assert_eq!(untouched, [SENTINEL]);

        let second = log.publish_pages(&[9, 10]).unwrap();
        assert_eq!(second.sequence(), 3);

        let mut output = [SENTINEL; 3];
        let read = expect(&log, local, &mut output, second, TlbChange::Pages(3));
        assert_eq!(output, [9, 9, 10]);

        // Repeated reads from the same local cursor remain stable until the
        // caller explicitly adopts the returned through cursor.
        let mut again = [SENTINEL; 3];
        expect(&log, local, &mut again, second, TlbChange::Pages(3));
        assert_eq!(again, [9, 9, 10]);

        let mut sibling = [SENTINEL; 3];
        expect(&log, first, &mut sibling, second, TlbChange::Pages(2));
        assert_eq!(sibling, [9, 10, SENTINEL]);

        let mut adopted = [SENTINEL; 1];
        expect(
            &log,
            read.through,
            &mut adopted,
            second,
            TlbChange::Unchanged,
        );
        assert_eq!(adopted, [SENTINEL]);

        // Adoption by one reader never advances another reader's cursor.
        let mut still = [SENTINEL; 3];
        expect(&log, first, &mut still, second, TlbChange::Pages(2));
        assert_eq!(still, [9, 10, SENTINEL]);
    }

    #[test]
    fn short_output_and_bad_cursors_flush_at_current_without_writing() {
        let log = log();
        let baseline = log.cursor();
        let published = log.publish_pages(&[1, 2, 3]).unwrap();

        let mut short = [SENTINEL; 2];
        expect(&log, baseline, &mut short, published, TlbChange::FlushAll);
        assert_eq!(short, [SENTINEL; 2]);

        let mut empty: [u32; 0] = [];
        expect(&log, baseline, &mut empty, published, TlbChange::FlushAll);

        let future = TlbCursor {
            identity: log.identity,
            sequence: published.sequence() + 1,
        };
        let mut untouched = [SENTINEL; 3];
        expect(&log, future, &mut untouched, published, TlbChange::FlushAll);
        assert_eq!(untouched, [SENTINEL; 3]);
    }

    #[test]
    fn foreign_same_sequence_cursors_flush_at_current_without_writing() {
        let first = log();
        let second = log();
        let first_cursor = first.publish_pages(&[10, 20]).unwrap();
        let second_cursor = second.publish_pages(&[30, 40]).unwrap();
        assert_eq!(first_cursor.sequence(), second_cursor.sequence());

        let mut output = [SENTINEL; 2];
        expect(
            &second,
            first_cursor,
            &mut output,
            second_cursor,
            TlbChange::FlushAll,
        );
        assert_eq!(output, [SENTINEL; 2]);

        let fresh_first = log();
        let fresh_second = log();
        let fresh_second_cursor = fresh_second.cursor();
        let mut none: [u32; 0] = [];
        expect(
            &fresh_second,
            fresh_first.cursor(),
            &mut none,
            fresh_second_cursor,
            TlbChange::FlushAll,
        );

        let later_foreign = first.publish_pages(&[50]).unwrap();
        let mut after = [SENTINEL; 1];
        expect(
            &second,
            later_foreign,
            &mut after,
            second_cursor,
            TlbChange::FlushAll,
        );
        assert_eq!(after, [SENTINEL]);
    }

    #[test]
    fn exact_capacity_boundary_and_ring_wrap() {
        let log = log();
        let baseline = log.cursor();
        let first = log.publish_pages(&[11]).unwrap();
        assert_eq!(first.sequence(), 1);
        let batch: Vec<u32> = (2..=TLB_CAPACITY as u32).collect();
        let through_capacity = log.publish_pages(&batch).unwrap();
        assert_eq!(through_capacity.sequence(), TLB_CAPACITY as u64);

        let mut all = [0u32; TLB_CAPACITY];
        expect(
            &log,
            baseline,
            &mut all,
            through_capacity,
            TlbChange::Pages(TLB_CAPACITY),
        );
        assert_eq!(all[0], 11);
        assert_eq!(all[1], 2);
        assert_eq!(all[TLB_CAPACITY - 1], TLB_CAPACITY as u32);

        let mut window = [0u32; TLB_CAPACITY];
        expect(
            &log,
            first,
            &mut window,
            through_capacity,
            TlbChange::Pages(TLB_CAPACITY - 1),
        );
        assert_eq!(window[0], 2);
        assert_eq!(window[TLB_CAPACITY - 2], TLB_CAPACITY as u32);
        assert_eq!(window[TLB_CAPACITY - 1], 0);

        let overflow = log.publish_pages(&[5]).unwrap();
        assert_eq!(overflow.sequence(), TLB_CAPACITY as u64 + 1);
        let mut too_old = [SENTINEL; 4];
        expect(&log, baseline, &mut too_old, overflow, TlbChange::FlushAll);
        assert_eq!(too_old, [SENTINEL; 4]);

        let mut wrapped = [0u32; TLB_CAPACITY];
        expect(
            &log,
            first,
            &mut wrapped,
            overflow,
            TlbChange::Pages(TLB_CAPACITY),
        );
        assert_eq!(wrapped[0], 2);
        assert_eq!(wrapped[TLB_CAPACITY - 2], TLB_CAPACITY as u32);
        assert_eq!(wrapped[TLB_CAPACITY - 1], 5);
    }

    #[test]
    fn large_publication_is_full_flush_and_reads_pages_after_marker() {
        let log = log();
        let baseline = log.cursor();
        let before = log.publish_pages(&[1, 2, 3, 4, 5]).unwrap();
        let oversized = [0u32; TLB_CAPACITY + 1];
        let flushed = log.publish_pages(&oversized).unwrap();
        assert_eq!(flushed.sequence(), before.sequence() + 1);

        let mut output = [SENTINEL; 2];
        expect(&log, before, &mut output, flushed, TlbChange::FlushAll);
        assert_eq!(output, [SENTINEL; 2]);

        let after = log.publish_pages(&[0, u32::MAX]).unwrap();
        assert_eq!(after.sequence(), flushed.sequence() + 2);

        let mut stale = [SENTINEL; 2];
        expect(&log, baseline, &mut stale, after, TlbChange::FlushAll);
        assert_eq!(stale, [SENTINEL; 2]);

        // Within ring capacity, a full flush marker after the cursor still
        // forces FlushAll at the newest coherent cursor.
        let mut just_before = [SENTINEL; 2];
        expect(&log, before, &mut just_before, after, TlbChange::FlushAll);
        assert_eq!(just_before, [SENTINEL; 2]);

        let mut pages = [SENTINEL; 3];
        expect(&log, flushed, &mut pages, after, TlbChange::Pages(2));
        assert_eq!(pages, [0, u32::MAX, SENTINEL]);

        let flush_one = log.publish_all().unwrap();
        let flush_two = log.publish_all().unwrap();
        assert_eq!(flush_one.sequence(), after.sequence() + 1);
        assert_eq!(flush_two.sequence(), after.sequence() + 2);

        let mut untouched = [SENTINEL; 1];
        expect(&log, after, &mut untouched, flush_two, TlbChange::FlushAll);
        expect(
            &log,
            flush_one,
            &mut untouched,
            flush_two,
            TlbChange::FlushAll,
        );
        assert_eq!(untouched, [SENTINEL]);
        expect(
            &log,
            flush_two,
            &mut untouched,
            flush_two,
            TlbChange::Unchanged,
        );
        assert_eq!(untouched, [SENTINEL]);
    }

    #[test]
    fn full_flush_slot_rewraps_with_pages_after_marker() {
        let log = log();
        let flushed = log.publish_all().unwrap();
        let pages: [u32; TLB_CAPACITY] = std::array::from_fn(|i| 1000 + i as u32);
        let after = log.publish_pages(&pages).unwrap();
        assert_eq!(after.sequence(), TLB_CAPACITY as u64 + 1);

        let mut output = [SENTINEL; TLB_CAPACITY];
        expect(
            &log,
            flushed,
            &mut output,
            after,
            TlbChange::Pages(TLB_CAPACITY),
        );
        assert_eq!(output, pages);

        let pre_marker = TlbCursor {
            identity: log.identity,
            sequence: flushed.sequence() - 1,
        };
        let mut untouched = [SENTINEL; 1];
        expect(&log, pre_marker, &mut untouched, after, TlbChange::FlushAll);
        assert_eq!(untouched, [SENTINEL]);
    }

    #[test]
    fn sequence_exhaustion_rejects_without_mutation_or_wrap() {
        let log = log();
        {
            let mut state = log.lock_state();
            state.entries[0] = 0x1234;
            state.sequence = u64::MAX - 1;
            state.last_flush_all = 0;
            log.committed.store(state.sequence, Ordering::Release);
        }
        let entries_before = log.lock_state().entries;
        let oversized = [0u32; TLB_CAPACITY + 1];

        assert_eq!(log.publish_pages(&[1, 2, 3]), None);
        {
            let state = log.lock_state();
            assert_eq!(state.sequence, u64::MAX - 1);
            assert_eq!(state.last_flush_all, 0);
            assert_eq!(state.entries, entries_before);
        }
        assert_eq!(log.cursor().sequence(), u64::MAX - 1);

        let last = log.publish_pages(&[0x5678]).unwrap();
        assert_eq!(last.sequence(), u64::MAX);
        let entries_at_max = log.lock_state().entries;
        let near_end = TlbCursor {
            identity: log.identity,
            sequence: u64::MAX - 1,
        };
        let mut output = [SENTINEL; 1];
        expect(&log, near_end, &mut output, last, TlbChange::Pages(1));
        assert_eq!(output, [0x5678]);

        assert_eq!(log.publish_pages(&[9]), None);
        assert_eq!(log.publish_pages(&oversized), None);
        assert_eq!(log.publish_all(), None);
        {
            let state = log.lock_state();
            assert_eq!(state.sequence, u64::MAX);
            assert_eq!(state.last_flush_all, 0);
            assert_eq!(state.entries, entries_at_max);
        }
        assert_eq!(log.cursor(), last);
        assert_eq!(log.publish_pages(&[]), Some(last));
        assert_eq!(log.cursor().sequence(), u64::MAX);
    }
}

#[cfg(all(test, not(target_arch = "wasm32")))]
mod acceptance;
