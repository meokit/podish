//! A bounded window of unmapped memfd pages pinned through the round.
use super::DeferredReason::{Arguments, Output, ReadSource};
use super::{user::GuestAccess, BrowserKernel, DeferredReason};
use crate::fd::Table;

pub(super) const PREAD64: u32 = 67;
const PAGE: u64 = 4096;

/// # Safety
/// The caller retains the table and its read-only grants. A granted buffer
/// cannot alias any guest destination.
pub(super) unsafe fn dispatch(
    context: &mut BrowserKernel,
    x: &[u64; 9],
    guest: &mut impl GuestAccess,
) -> Result<i64, DeferredReason> {
    if x[2] == 0 || x[2] > PAGE || x[3] > i64::MAX as u64 {
        return Err(Arguments);
    }
    let table = usize::try_from(context.fd_table).map_err(|_| ReadSource)? as *const Table;
    // SAFETY: the synchronous round holds the owning table handle.
    let table = unsafe { table.as_ref() }.ok_or(ReadSource)?;
    let fd = x[0] as i32;
    let Some((pages, bytes)) = table.browser_read(fd) else {
        context.fd_hint = table.browser_source(fd).unwrap_or(-1);
        return Err(ReadSource);
    };
    let len = x[2].min(bytes.saturating_sub(x[3]));
    if len == 0 {
        return Ok(0);
    }
    let index = usize::try_from(x[3] / PAGE).map_err(|_| ReadSource)?;
    let offset = x[3] % PAGE;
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
    use crate::fd::{browser::fk_fd_browser_grant, fk_fd_install};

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
}
