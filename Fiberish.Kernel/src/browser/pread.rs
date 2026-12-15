//! A bounded window of unmapped memfd pages pinned through the round,
//! or a metadata-only submission for an external aligned page read.
use super::DeferredReason::{Arguments, Output, ReadSource};
use super::{user::GuestAccess, BrowserKernel, DeferredReason};
use crate::fd::Table;
use crate::file::{fk_file_position, fk_file_position_begin, fk_file_position_end, FileState};

pub(super) const READ: u32 = 63;
pub(super) const PREAD64: u32 = 67;
const PAGE: u64 = 4096;

struct ReadPosition<'a>(&'a FileState);

impl Drop for ReadPosition<'_> {
    fn drop(&mut self) {
        fk_file_position_end(self.0);
    }
}

/// # Safety
/// The caller retains the table, open descriptions and read-only grants
/// until join. A granted buffer cannot alias any guest destination.
pub(super) unsafe fn dispatch(
    context: &mut BrowserKernel,
    x: &[u64; 9],
    guest: &mut impl GuestAccess,
) -> Result<i64, DeferredReason> {
    let shared = x[8] as u32 == READ;
    if x[2] == 0 || x[2] > PAGE || (!shared && x[3] > i64::MAX as u64) {
        return Err(Arguments);
    }
    let table = usize::try_from(context.fd_table).map_err(|_| ReadSource)? as *const Table;
    // SAFETY: the synchronous round holds the owning table handle.
    let table = unsafe { table.as_ref() }.ok_or(ReadSource)?;
    let fd = x[0] as i32;
    let request =
        (!shared && x[2] == PAGE && x[3].is_multiple_of(PAGE)).then_some((context.tid, x[3]));
    let (pages, bytes, description) = table.browser_read(fd, request).map_err(|hint| {
        // The owner validates the original syscall and destination before
        // adopting a submitted read. No guest pointer reaches the queue.
        context.fd_hint = hint;
        ReadSource
    })?;
    let position = if shared {
        // SAFETY: even a closed duplicate keeps its base root until join.
        let file = unsafe { (description as *const FileState).as_ref() }.ok_or(ReadSource)?;
        if bytes > i64::MAX as u64 || fk_file_position_begin(file) == 0 {
            return Err(ReadSource);
        }
        Some(ReadPosition(file))
    } else {
        None
    };
    let start = match &position {
        Some(lease) => u64::try_from(fk_file_position(lease.0)).map_err(|_| ReadSource)?,
        None => x[3],
    };
    let len = x[2].min(bytes.saturating_sub(start));
    if len == 0 {
        return Ok(0);
    }
    let index = usize::try_from(start / PAGE).map_err(|_| ReadSource)?;
    let offset = start % PAGE;
    let prefix = len.min(PAGE - offset);
    // SAFETY: both ranges are clipped to EOF and their own pinned page.
    // No guest bytes are changed until the whole source is available.
    let page = |i: usize| pages.get(i).copied().ok_or(ReadSource);
    let first = unsafe { segment(page(index)?, offset, prefix) }.ok_or(ReadSource)?;
    let copied = if prefix == len {
        guest.write(x[1], first)
    } else {
        let second = unsafe { segment(page(index + 1)?, 0, len - prefix) }.ok_or(ReadSource)?;
        write_pair(guest, x[1], first, second)
    };
    if !copied {
        return Err(Output);
    }
    if let Some(lease) = position {
        // The count was clipped to a signed EOF before the guest store.
        crate::io_commit::fk_io_commit(lease.0, start as i64, len as i32, 1);
    }
    if index != 0 || prefix != len {
        context.page_reads = context.page_reads.saturating_add(1);
    }
    Ok(len as i64)
}

// SAFETY: a nonzero page must be pinned and readable over the requested
// segment for the borrow's lifetime, and must not alias guest writes.
unsafe fn segment<'a>(page: u64, offset: u64, len: u64) -> Option<&'a [u8]> {
    if page == 0 {
        return None;
    }
    let start = usize::try_from(page.checked_add(offset)?).ok()?;
    start.checked_add(len as usize)?;
    Some(unsafe { std::slice::from_raw_parts(start as *const u8, len as usize) })
}

// Keep the scratch space off the single-page path. The CPU checks and
// commits the destination once even for discontiguous source pages.
#[inline(never)]
fn write_pair(guest: &mut impl GuestAccess, address: u64, first: &[u8], second: &[u8]) -> bool {
    let mut buf = [0; PAGE as usize];
    let data = &mut buf[..first.len() + second.len()];
    data[..first.len()].copy_from_slice(first);
    data[first.len()..].copy_from_slice(second);
    guest.write(address, data)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fd::{
        browser::{
            fk_fd_browser_description, fk_fd_browser_finish, fk_fd_browser_grant, fk_fd_browser_io,
            fk_fd_browser_take_io, BrowserBinding,
        },
        fk_fd_install, fk_fd_lookup,
    };
    use crate::file::{fk_file_new, fk_file_set_position};

    #[derive(Default)]
    struct Sink(Vec<u8>);

    impl GuestAccess for Sink {
        fn write(&mut self, address: u64, data: &[u8]) -> bool {
            if address != 42 {
                return false;
            }
            self.0.extend_from_slice(data);
            true
        }
    }

    #[test]
    fn external_pread_submits_only_whole_pages_and_defers_the_guest_copy() {
        use crate::io_queue::{fk_io_adopt, IoQueue};
        let mut table = Table::default();
        let root = fk_fd_install(&mut table, 3, 0, 0);
        let mut q = IoQueue::default();
        fk_fd_browser_grant(&mut table, root, 0, 0, 0, 0, 0, 0);
        fk_fd_browser_io(&mut table, root, &q, 17, 3 * PAGE - 1);
        let mut lane = BrowserKernel {
            tid: 23,
            enabled: 1,
            ..Default::default()
        };
        let mut output = 123;
        for (nr, len, offset, accepted) in [
            (READ, PAGE, 0, false),
            (PREAD64, PAGE - 1, 0, false),
            (PREAD64, PAGE, 1, false),
            (PREAD64, PAGE, PAGE * 2, false),
            (PREAD64, PAGE, PAGE, true),
        ] {
            lane.fd_table = std::ptr::from_ref(&table) as usize as u64;
            let x = [3, u64::MAX, len, offset, 0, 0, 0, 0, nr.into()];
            assert_eq!(
                unsafe { crate::browser::fk_browser_svc(&mut lane, 8, &x, &mut output) },
                crate::vcpu::FALLBACK
            );
            assert_eq!(lane.deferred_reason, ReadSource as u32);
            assert_eq!(
                (output, lane.fd_hint, lane.reads, lane.preads),
                (123, 3, 0, 0)
            );
            let mut taken = -1;
            let id = fk_fd_browser_take_io(&mut table, 23, &mut taken);
            if accepted {
                assert!(id > 0);
                assert_eq!(taken, root);
                assert_eq!(fk_io_adopt(&mut q, id, 17, 4096, 4096), id);
            } else {
                assert_eq!((id, taken), (0, -1));
            }
        }
    }

    #[test]
    fn copy_uses_current_source_and_stops_at_eof() {
        let mut table = Table::default();
        let mut sink = Sink::default();
        let mut lane = BrowserKernel::default();
        let mut x = [3, 42, 16, 3, 0, 0, 0, 0, 67];
        let root = fk_fd_install(&mut table, 3, 0, 0);
        lane.fd_table = std::ptr::from_ref(&table) as usize as u64;
        assert_eq!(
            unsafe { dispatch(&mut lane, &x, &mut sink) },
            Err(ReadSource)
        );
        assert_eq!(lane.fd_hint, 3);
        let source = b"abcde";
        fk_fd_browser_grant(
            &mut table,
            root,
            source.as_ptr() as usize as u64,
            0,
            0,
            0,
            5,
            0,
        );
        lane.fd_table = std::ptr::from_ref(&table) as usize as u64;
        assert_eq!(
            table.browser_dup(3, 4, 32, false, &mut lane.fd_hint),
            Some(4)
        );
        x[0] = 4;
        assert_eq!(unsafe { dispatch(&mut lane, &x, &mut sink) }, Ok(2));
        assert_eq!(table.browser_close(4), Some(false));
        assert_eq!(
            unsafe { dispatch(&mut lane, &x, &mut sink) },
            Err(ReadSource)
        );
        x[0] = 3;
        x[1] = 41;
        assert_eq!(unsafe { dispatch(&mut lane, &x, &mut sink) }, Err(Output));
        x[3] = 5;
        assert_eq!(unsafe { dispatch(&mut lane, &x, &mut sink) }, Ok(0));
        x[3] = u64::MAX;
        assert_eq!(
            unsafe { dispatch(&mut lane, &x, &mut sink) },
            Err(Arguments)
        );
        x[1] = 42;
        x[3] = 0;
        x[2] = 0x1_0000_0001;
        assert_eq!(
            unsafe { dispatch(&mut lane, &x, &mut sink) },
            Err(Arguments)
        );
        assert_eq!(sink.0, b"de");
    }

    #[test]
    fn sparse_grants_never_write_a_prefix_and_clip_at_eof() {
        let mut table = Table::default();
        let mut sink = Sink::default();
        let mut lane = BrowserKernel::default();
        let mut x = [3, 42, 8, PAGE - 2, 0, 0, 0, 0, 67];
        let root = fk_fd_install(&mut table, 3, 0, 0);
        let a = [1u8; PAGE as usize];
        let b = [2u8; 3];
        let first = a.as_ptr() as usize as u64;
        let second = b.as_ptr() as usize as u64;
        fk_fd_browser_grant(&mut table, root, first, 0, 0, first, 5 * PAGE, 0);
        lane.fd_table = std::ptr::from_ref(&table) as usize as u64;
        assert_eq!(
            unsafe { dispatch(&mut lane, &x, &mut sink) },
            Err(ReadSource)
        );
        x[3] = 4 * PAGE - 1;
        assert_eq!(
            unsafe { dispatch(&mut lane, &x, &mut sink) },
            Err(ReadSource)
        );
        assert!(sink.0.is_empty());
        assert_eq!(lane.page_reads, 0);

        fk_fd_browser_grant(&mut table, root, first, second, 0, 0, PAGE + 3, 0);
        lane.fd_table = std::ptr::from_ref(&table) as usize as u64;
        x[3] = PAGE - 2;
        x[1] = 41;
        assert_eq!(unsafe { dispatch(&mut lane, &x, &mut sink) }, Err(Output));
        assert!(sink.0.is_empty());
        x[1] = 42;
        assert_eq!(unsafe { dispatch(&mut lane, &x, &mut sink) }, Ok(5));
        x[3] = PAGE + 1;
        assert_eq!(unsafe { dispatch(&mut lane, &x, &mut sink) }, Ok(2));
        x[3] = PAGE + 3;
        assert_eq!(unsafe { dispatch(&mut lane, &x, &mut sink) }, Ok(0));
        assert_eq!(sink.0, [1, 1, 2, 2, 2, 2, 2]);
        assert_eq!(lane.page_reads, 2);
    }

    #[test]
    fn read_advances_only_after_the_entire_copy_and_releases_on_all_exits() {
        let file = unsafe { Box::from_raw(fk_file_new()) };
        let mut table = Table::default();
        let root = fk_fd_install(&mut table, 3, 0, 0);
        let a = [1u8; PAGE as usize];
        let b = [2u8; 3];
        let first = a.as_ptr() as usize as u64;
        let second = b.as_ptr() as usize as u64;
        fk_fd_browser_grant(&mut table, root, first, 0, 0, 0, PAGE + 3, 0);
        fk_fd_browser_description(&mut table, root, &file);
        let mut lane = BrowserKernel::default();
        let mut sink = Sink::default();
        // SYS_read ignores X3, including a negative would-be offset.
        let mut x = [3, 42, 8, u64::MAX, 0, 0, 0, 0, u64::from(READ)];
        fk_file_set_position(&file, PAGE as i64 - 2);
        lane.fd_table = std::ptr::from_ref(&table) as usize as u64;
        assert_eq!(
            unsafe { dispatch(&mut lane, &x, &mut sink) },
            Err(ReadSource)
        );
        assert_eq!(fk_file_position(&file), PAGE as i64 - 2);
        assert_eq!(fk_file_position_begin(&file), 1);
        fk_file_position_end(&file);

        fk_fd_browser_grant(&mut table, root, first, second, 0, 0, PAGE + 3, 0);
        lane.fd_table = std::ptr::from_ref(&table) as usize as u64;
        // Replacing a grant must never inherit a stale description.
        assert_eq!(
            unsafe { dispatch(&mut lane, &x, &mut sink) },
            Err(ReadSource)
        );
        fk_fd_browser_description(&mut table, root, &file);
        lane.fd_table = std::ptr::from_ref(&table) as usize as u64;
        assert_eq!(fk_file_position_begin(&file), 1);
        assert_eq!(
            unsafe { dispatch(&mut lane, &x, &mut sink) },
            Err(ReadSource)
        );
        assert_eq!(fk_file_position_begin(&file), 0);
        fk_file_position_end(&file);
        x[1] = 41;
        assert_eq!(unsafe { dispatch(&mut lane, &x, &mut sink) }, Err(Output));
        assert_eq!(fk_file_position(&file), PAGE as i64 - 2);
        assert!(sink.0.is_empty());
        x[1] = 42;
        assert_eq!(unsafe { dispatch(&mut lane, &x, &mut sink) }, Ok(5));
        assert_eq!(sink.0, [1, 1, 2, 2, 2]);
        assert_eq!(fk_file_position(&file), PAGE as i64 + 3);
        assert_eq!(unsafe { dispatch(&mut lane, &x, &mut sink) }, Ok(0));
        assert_eq!(fk_file_position(&file), PAGE as i64 + 3);
        assert_eq!(fk_file_position_begin(&file), 1);
        fk_file_position_end(&file);
    }

    #[test]
    fn read_shares_the_cursor_with_new_and_published_duplicates() {
        let file = unsafe { Box::from_raw(fk_file_new()) };
        let mut table = Table::default();
        let root = fk_fd_install(&mut table, 3, 0, 0);
        let first = b"abcdef".as_ptr() as usize as u64;
        fk_fd_browser_grant(&mut table, root, first, 0, 0, 0, 6, 0);
        fk_fd_browser_description(&mut table, root, &file);
        assert_eq!(table.browser_dup(3, 4, 32, false, &mut -1), Some(4));
        let mut lane = BrowserKernel::default();
        let mut sink = Sink::default();
        let mut x = [4, 42, 2, 0, 0, 0, 0, 0, u64::from(READ)];
        lane.fd_table = std::ptr::from_ref(&table) as usize as u64;
        assert_eq!(unsafe { dispatch(&mut lane, &x, &mut sink) }, Ok(2));
        x[0] = 3;
        assert_eq!(unsafe { dispatch(&mut lane, &x, &mut sink) }, Ok(2));
        let mut binding = std::mem::MaybeUninit::<BrowserBinding>::uninit();
        assert_eq!(
            unsafe { fk_fd_browser_finish(&mut table, binding.as_mut_ptr(), 1) },
            1
        );
        x[0] = 4;
        lane.fd_table = std::ptr::from_ref(&table) as usize as u64;
        assert_eq!(
            unsafe { dispatch(&mut lane, &x, &mut sink) },
            Err(ReadSource)
        );
        let published = fk_fd_lookup(&table, 4);
        fk_fd_browser_grant(&mut table, published, first, 0, 0, 0, 6, 1);
        fk_fd_browser_description(&mut table, published, &file);
        lane.fd_table = std::ptr::from_ref(&table) as usize as u64;
        assert_eq!(unsafe { dispatch(&mut lane, &x, &mut sink) }, Ok(2));
        assert_eq!(sink.0, b"abcdef");
        assert_eq!(fk_file_position(&file), 6);

        // EOF needs no real guest store, so exercise direct SVC profiling.
        lane.enabled = 1;
        let mut value = 123;
        assert_eq!(
            unsafe { crate::browser::fk_browser_svc(&mut lane, 8, &x, &mut value) },
            crate::vcpu::RETURN
        );
        assert_eq!((value, lane.reads, lane.preads), (0, 1, 0));
        x[8] = PREAD64.into();
        assert_eq!(unsafe { dispatch(&mut lane, &x, &mut sink) }, Ok(2));
        assert_eq!(sink.0, b"abcdefab");
        assert_eq!(fk_file_position(&file), 6);
    }

    #[test]
    fn concurrent_duplicates_consume_each_byte_once_across_page_boundary() {
        let file = unsafe { Box::from_raw(fk_file_new()) };
        let mut table = Table::default();
        let root = fk_fd_install(&mut table, 3, 0, 0);
        let mut bytes = vec![0u8; 2 * PAGE as usize];
        let first = PAGE as usize - 127;
        for i in 0..256 {
            bytes[first + i] = i as u8;
        }
        fk_fd_browser_grant(
            &mut table,
            root,
            bytes.as_ptr() as usize as u64,
            bytes[PAGE as usize..].as_ptr() as usize as u64,
            0,
            0,
            (first + 256) as u64,
            0,
        );
        fk_fd_browser_description(&mut table, root, &file);
        fk_file_set_position(&file, first as i64);
        for fd in 4..=6 {
            assert_eq!(table.browser_dup(3, fd, 32, false, &mut -1), Some(fd));
        }
        let start = std::sync::Barrier::new(4);
        let mut seen = std::thread::scope(|scope| {
            let jobs = [3u64, 4, 5, 6].map(|fd| {
                let (table, start) = (&table, &start);
                scope.spawn(move || {
                    let mut lane = BrowserKernel {
                        fd_table: std::ptr::from_ref(table) as usize as u64,
                        ..Default::default()
                    };
                    let mut sink = Sink::default();
                    let args = [fd, 42, 2, 0, 0, 0, 0, 0, u64::from(READ)];
                    start.wait();
                    // Retry only in this harness. A real busy lane defers to the owner.
                    for _ in 0..100_000 {
                        match unsafe { dispatch(&mut lane, &args, &mut sink) } {
                            Ok(2) if sink.0.len() == 64 => return sink.0,
                            Ok(2) => (),
                            Err(ReadSource) => std::thread::yield_now(),
                            other => panic!("unexpected read result {other:?}"),
                        }
                    }
                    panic!("position reservation did not retire");
                })
            });
            jobs.into_iter()
                .flat_map(|job| job.join().unwrap())
                .collect::<Vec<_>>()
        });
        assert_eq!(fk_file_position(&file), (first + 256) as i64);
        for pair in seen.as_chunks::<2>().0 {
            assert_eq!(pair[0] % 2, 0);
            assert_eq!(pair[1], pair[0] + 1);
        }
        seen.sort_unstable();
        assert_eq!(seen, (0..=255u8).collect::<Vec<_>>());
    }
}
