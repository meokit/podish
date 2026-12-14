//! Per-inode leases and file notification state; signal delivery stays in the host.
use std::collections::BTreeSet;
use std::sync::Mutex;
#[derive(Default)]
struct InodeState {
    opens: i32,
    writers: i32,
    lease: i32,
    file: u64,
    owner: u64,
    watchers: BTreeSet<u64>,
}
pub struct InodeNotifier(Mutex<InodeState>);
#[no_mangle]
pub extern "C" fn fk_notify_inode_new() -> *mut InodeNotifier {
    Box::into_raw(Box::new(InodeNotifier(Mutex::new(InodeState::default()))))
}
#[no_mangle]
pub unsafe extern "C" fn fk_notify_inode_drop(p: *mut InodeNotifier) {
    if !p.is_null() {
        drop(Box::from_raw(p));
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_notify_lease(
    p: *mut InodeNotifier,
    file: u64,
    owner: u64,
    kind: i32,
    permitted: i32,
    access: i32,
) -> i32 {
    let Some(p) = p.as_ref() else { return -22 };
    let mut s = p.0.lock().unwrap();
    if kind == 2 {
        if s.file != 0 && s.file != file {
            return -22;
        }
        s.lease = 0;
        s.file = 0;
        s.owner = 0;
        return 0;
    }
    if kind != 0 && kind != 1 {
        return -22;
    }
    if permitted == 0 {
        return -1;
    }
    if s.lease != 0 && s.file != file {
        return -11;
    }
    if kind == 0 {
        if access != 0 || s.writers > 0 {
            return -11;
        }
    } else if access == 0 || s.opens > 1 {
        return -11;
    }
    s.lease = kind + 1;
    s.file = file;
    s.owner = owner;
    0
}
#[no_mangle]
pub unsafe extern "C" fn fk_notify_get_lease(p: *mut InodeNotifier) -> i32 {
    p.as_ref().map_or(2, |p| {
        let s = p.0.lock().unwrap();
        if s.lease == 0 {
            2
        } else {
            s.lease - 1
        }
    })
}
/// action 0 open, 1 close, 2 release owner, 3 add watch, 4 remove watch.
#[no_mangle]
pub unsafe extern "C" fn fk_notify_inode_event(
    p: *mut InodeNotifier,
    action: i32,
    file: u64,
    owner: u64,
    access: i32,
) -> i32 {
    let Some(p) = p.as_ref() else { return 0 };
    let mut s = p.0.lock().unwrap();
    match action {
        0 => {
            s.opens = s.opens.wrapping_add(1);
            if access != 0 {
                s.writers = s.writers.wrapping_add(1);
            }
            0
        }
        1 => {
            if s.opens > 0 {
                s.opens -= 1;
            }
            if access != 0 && s.writers > 0 {
                s.writers -= 1;
            }
            let clear = s.file != 0 && s.file == file;
            if clear {
                s.lease = 0;
                s.file = 0;
                s.owner = 0;
            }
            s.watchers.remove(&file);
            clear as i32
        }
        2 => {
            let clear = s.owner != 0 && s.owner == owner;
            if clear {
                s.lease = 0;
                s.file = 0;
                s.owner = 0;
            }
            clear as i32
        }
        3 => s.watchers.insert(file) as i32,
        4 => s.watchers.remove(&file) as i32,
        _ => 0,
    }
}
#[derive(Default)]
struct BarrierState {
    mappings: i32,
    closed: bool,
    emitted: bool,
}
pub struct Barrier(Mutex<BarrierState>);
#[no_mangle]
pub extern "C" fn fk_notify_barrier_new() -> *mut Barrier {
    Box::into_raw(Box::new(Barrier(Mutex::new(BarrierState::default()))))
}
#[no_mangle]
pub unsafe extern "C" fn fk_notify_barrier_drop(p: *mut Barrier) {
    if !p.is_null() {
        drop(Box::from_raw(p));
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_notify_barrier_event(p: *mut Barrier, action: i32) -> i32 {
    let Some(p) = p.as_ref() else { return 0 };
    let mut s = p.0.lock().unwrap();
    if action == 0 {
        s.mappings = s.mappings.wrapping_add(1);
        return 0;
    }
    if action == 1 {
        s.closed = true;
    } else if action == 2 && s.mappings > 0 {
        s.mappings -= 1;
    }
    if s.closed && s.mappings == 0 && !s.emitted {
        s.emitted = true;
        1
    } else {
        0
    }
}
/// bit 0 send, bit 1 remove one-shot watcher.
#[no_mangle]
pub extern "C" fn fk_notify_dnotify(mask: i32, event: i32, scheduler: i32, pid: i32) -> i32 {
    if mask & event == 0 || scheduler == 0 || pid <= 0 {
        return 0;
    }
    1 | if mask & i32::MIN == 0 { 2 } else { 0 }
}
#[no_mangle]
pub extern "C" fn fk_notify_async(flags: i32, owner: i32) -> i32 {
    ((flags & 0x2000 != 0) && (flags & 3 != 1) && owner > 0) as i32
}
#[no_mangle]
pub extern "C" fn fk_notify_signal(signal: i32, fallback: i32) -> i32 {
    if signal > 0 {
        signal
    } else {
        fallback
    }
}
#[repr(C)]
struct FileState {
    values: [i32; 6],
}
pub struct FileNotifier(Mutex<FileState>);
#[no_mangle]
pub extern "C" fn fk_notify_file_new() -> *mut FileNotifier {
    Box::into_raw(Box::new(FileNotifier(Mutex::new(FileState {
        values: [0, 0, 0, 0, -1, 0],
    }))))
}
#[no_mangle]
pub unsafe extern "C" fn fk_notify_file_drop(p: *mut FileNotifier) {
    if !p.is_null() {
        drop(Box::from_raw(p));
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_notify_file_field(
    p: *mut FileNotifier,
    index: usize,
    set: i32,
    value: i32,
) -> i32 {
    let Some(p) = p.as_ref() else { return 0 };
    let mut s = p.0.lock().unwrap();
    let Some(v) = s.values.get_mut(index) else {
        return 0;
    };
    if set != 0 {
        *v = value;
    }
    *v
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn lease_validation_and_watch_membership() {
        unsafe {
            let p = fk_notify_inode_new();
            fk_notify_inode_event(p, 0, 1, 0, 1);
            assert_eq!(fk_notify_lease(p, 1, 2, 0, 1, 0), -11);
            assert_eq!(fk_notify_lease(p, 1, 2, 1, 0, 1), -1);
            assert_eq!(fk_notify_lease(p, 1, 2, 1, 1, 1), 0);
            assert_eq!(fk_notify_lease(p, 3, 4, 2, 1, 1), -22);
            assert_eq!(fk_notify_inode_event(p, 3, 1, 0, 0), 1);
            assert_eq!(fk_notify_inode_event(p, 3, 1, 0, 0), 0);
            assert_eq!(fk_notify_inode_event(p, 1, 1, 0, 1), 1);
            assert_eq!(fk_notify_inode_event(p, 4, 1, 0, 0), 0);
            assert_eq!(fk_notify_get_lease(p), 2);
            fk_notify_inode_drop(p);
        }
    }
    #[test]
    fn concurrent_barrier_fires_once() {
        unsafe {
            let barrier = fk_notify_barrier_new();
            for _ in 0..32 {
                fk_notify_barrier_event(barrier, 0);
            }
            let address = barrier as usize;
            let mut threads: Vec<_> = (0..32)
                .map(|_| {
                    std::thread::spawn(move || fk_notify_barrier_event(address as *mut Barrier, 2))
                })
                .collect();
            threads.push(std::thread::spawn(move || {
                fk_notify_barrier_event(address as *mut Barrier, 1)
            }));
            assert_eq!(
                threads.into_iter().map(|t| t.join().unwrap()).sum::<i32>(),
                1
            );
            assert_eq!(fk_notify_barrier_event(barrier, 1), 0);
            fk_notify_barrier_drop(barrier);
        }
    }
    #[test]
    fn lease_and_barrier() {
        unsafe {
            let p = fk_notify_inode_new();
            fk_notify_inode_event(p, 0, 1, 0, 0);
            assert_eq!(fk_notify_lease(p, 1, 4, 0, 1, 0), 0);
            assert_eq!(fk_notify_get_lease(p), 0);
            assert_eq!(fk_notify_lease(p, 2, 5, 1, 1, 1), -11);
            assert_eq!(fk_notify_inode_event(p, 2, 0, 4, 0), 1);
            assert_eq!(fk_notify_get_lease(p), 2);
            fk_notify_inode_drop(p);
            let b = fk_notify_barrier_new();
            fk_notify_barrier_event(b, 0);
            assert_eq!(fk_notify_barrier_event(b, 1), 0);
            assert_eq!(fk_notify_barrier_event(b, 2), 1);
            assert_eq!(fk_notify_barrier_event(b, 2), 0);
            fk_notify_barrier_drop(b);
        }
    }
}
