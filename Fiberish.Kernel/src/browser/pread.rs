//! One live, unmapped memfd page pinned by the owner through the round.
use super::{user::GuestAccess, BrowserKernel};
use crate::fd::Table;

const PREAD64: u32 = 67;
const PAGE: u64 = 4096;

/// # Safety
/// The caller retains the table and its read-only grants. A granted buffer
/// cannot alias any guest destination.
pub(super) unsafe fn dispatch(
    context: &mut BrowserKernel,
    x: &[u64; 9],
    guest: &mut impl GuestAccess,
) -> Option<i64> {
    if x[8] as u32 != PREAD64 || x[2] == 0 || x[2] > PAGE || x[3] >= PAGE {
        return None;
    }
    let table = usize::try_from(context.fd_table).ok()? as *const Table;
    // SAFETY: the synchronous round holds the owning table handle.
    let table = unsafe { table.as_ref()? };
    let fd = x[0] as i32;
    let Some((page, bytes)) = table.browser_read(fd) else {
        context.fd_hint = table.browser_source(fd).unwrap_or(-1);
        return None;
    };
    if page == 0 || u64::from(bytes) > PAGE {
        return None;
    }
    let len = x[2].min(u64::from(bytes).saturating_sub(x[3]));
    if len == 0 {
        return Some(0);
    }
    let start = usize::try_from(page.checked_add(x[3])?).ok()?;
    start.checked_add(len as usize)?;
    // SAFETY: the subrange stays within the pinned allocation. write()
    // probes the destination first and never retains the source borrow.
    let data = unsafe { std::slice::from_raw_parts(start as *const u8, len as usize) };
    guest.write(x[1], data).then_some(len as i64)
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
        assert_eq!(unsafe { dispatch(&mut lane, &x, &mut sink) }, None);
        assert_eq!(lane.fd_hint, 3);
        let source = b"abcde";
        fk_fd_browser_grant(&mut table, root, source.as_ptr() as usize as u64, 5);
        lane.fd_table = std::ptr::from_ref(&table) as usize as u64;
        assert_eq!(
            table.browser_dup(3, 4, 32, false, &mut lane.fd_hint),
            Some(4)
        );
        x[0] = 4;
        assert_eq!(unsafe { dispatch(&mut lane, &x, &mut sink) }, Some(2));
        assert_eq!(table.browser_close(4), Some(0));
        assert_eq!(unsafe { dispatch(&mut lane, &x, &mut sink) }, None);
        x[0] = 3;
        x[1] = 41;
        assert_eq!(unsafe { dispatch(&mut lane, &x, &mut sink) }, None);
        x[3] = 5;
        assert_eq!(unsafe { dispatch(&mut lane, &x, &mut sink) }, Some(0));
        x[3] = u64::MAX;
        assert_eq!(unsafe { dispatch(&mut lane, &x, &mut sink) }, None);
        x[1] = 42;
        x[3] = 0;
        x[2] = 0x1_0000_0001;
        assert_eq!(unsafe { dispatch(&mut lane, &x, &mut sink) }, None);
        assert_eq!(sink.0, b"de");
    }
}
