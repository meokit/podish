// Callers serialize validation and installation with the MM owner. A driver
// reply never authorizes a write by itself. Address space edits, a different
// backing object and an inode version change can all invalidate it.
const PREPARE: i32 = 0;
const POPULATE: i32 = 1;
const FAULT: i32 = 2;
const INSTALL: i32 = 1;
const RETRY: i32 = 2;
const SKIP: i32 = 3;
const STOP: i32 = 4;
const SEGV: i32 = 5;
const OOM: i32 = 6;
const RESTART: i32 = -512;
const AGAIN: i32 = -11;
const BAD_ADDRESS: i32 = -14;

#[no_mangle]
pub extern "C" fn fk_page_read_finish(
    observed: u64,
    generation: u64,
    kind: i32,
    live: i32,
    current: i32,
    expected: i32,
    result: i32,
    installed: i32,
) -> i32 {
    if live == 0 || result == RESTART {
        return if kind == PREPARE {
            if live == 0 {
                BAD_ADDRESS
            } else {
                RESTART
            }
        } else {
            STOP
        };
    }
    if current == 0 {
        return 0;
    }
    if generation != observed || current != 1 {
        return if kind == PREPARE { RETRY } else { SKIP };
    }
    if result != expected {
        return match kind {
            FAULT => SEGV,
            POPULATE => SKIP,
            _ if result == AGAIN => AGAIN,
            _ => BAD_ADDRESS,
        };
    }
    match installed {
        -1 => INSTALL,
        1 => 0,
        _ if kind == FAULT => OOM,
        _ if kind == POPULATE => SKIP,
        _ => BAD_ADDRESS,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn async_reads_recheck_generation_before_install_and_keep_caller_errors() {
        let generation = 1u64 << 32;
        let observed = std::cell::Cell::new(generation);
        let finish = |kind, current, result, installed| {
            fk_page_read_finish(
                observed.get(),
                generation,
                kind,
                1,
                current,
                4,
                result,
                installed,
            )
        };
        assert_eq!(finish(PREPARE, 1, 4, -1), INSTALL);
        assert_eq!(finish(PREPARE, 1, AGAIN, -1), AGAIN);
        assert_eq!(finish(FAULT, 1, 3, -1), SEGV);
        assert_eq!(finish(FAULT, 1, 4, 0), OOM);
        assert_eq!(finish(POPULATE, 1, 4, 0), SKIP);
        assert_eq!(finish(PREPARE, 2, 4, -1), RETRY);
        observed.set(0);
        assert_eq!(finish(PREPARE, 1, 4, -1), RETRY);
        assert_eq!(finish(PREPARE, 0, 4, -1), 0);
        assert_eq!(finish(FAULT, 1, 4, -1), SKIP);
        assert_eq!(finish(PREPARE, 1, RESTART, -1), RESTART);
    }

    #[test]
    fn retired_and_interrupted_reads_never_publish() {
        for kind in [PREPARE, POPULATE, FAULT] {
            let finish = |live, result| fk_page_read_finish(7, 7, kind, live, 1, 4, result, -1);
            assert_eq!(
                finish(0, 4),
                if kind == PREPARE { BAD_ADDRESS } else { STOP }
            );
            assert_eq!(
                finish(1, RESTART),
                if kind == PREPARE { RESTART } else { STOP }
            );
            assert_eq!(finish(1, 4), INSTALL);
        }
    }
}
