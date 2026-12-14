//! FileLockState owns one domain per lock-target inode and holds its gate
//! through the operation and waiter registration. Owners are reference-identity
//! tokens local to that domain. POSIX/OFD intervals and flock are independent.
use std::collections::BTreeSet;

const READ: i32 = 0;
const WRITE: i32 = 1;
const UNLOCK: i32 = 2;
const SHARED: i32 = 1;
const EXCLUSIVE: i32 = 2;
const RELEASE: i32 = 8;

#[repr(C)]
#[derive(Clone, Copy, Default, Debug, PartialEq, Eq)]
pub struct Record {
    owner: u64,
    start: i64,
    end: i64,
    pid: i32,
    kind: i32,
}

#[derive(Default)]
pub struct Domain {
    records: Vec<Record>,
    shared: BTreeSet<u64>,
    exclusive: Option<u64>,
}

impl Domain {
    fn conflict(&self, request: Record, from: usize) -> Option<(usize, Record)> {
        self.records
            .iter()
            .copied()
            .enumerate()
            .skip(from)
            .find(|(_, other)| {
                request.owner != other.owner
                    && request.start <= other.end
                    && other.start <= request.end
                    && (request.kind == WRITE || other.kind == WRITE)
            })
    }

    // Retain insertion order for GETLK, including when ranges are split.
    fn apply(&mut self, mut request: Record) -> bool {
        let mut wake = false;
        for i in (0..self.records.len()).rev() {
            let other = self.records[i];
            if request.owner != other.owner
                || request.start > other.end
                || other.start > request.end
            {
                continue;
            }
            wake |= request.kind == UNLOCK || (other.kind == WRITE && request.kind == READ);
            self.records.remove(i);
            if other.start < request.start {
                self.records.push(Record {
                    end: request.start - 1,
                    ..other
                });
            }
            if other.end > request.end {
                self.records.push(Record {
                    start: request.end + 1,
                    ..other
                });
            }
        }
        if request.kind == UNLOCK {
            return wake;
        }
        for i in (0..self.records.len()).rev() {
            let other = self.records[i];
            if other.owner == request.owner
                && other.kind == request.kind
                && (other.end.checked_add(1) == Some(request.start)
                    || request.end.checked_add(1) == Some(other.start))
            {
                request.start = request.start.min(other.start);
                request.end = request.end.max(other.end);
                self.records.remove(i);
            }
        }
        self.records.push(request);
        wake
    }
}

#[no_mangle]
pub extern "C" fn fk_lock_new() -> *mut Domain {
    Box::into_raw(Box::default())
}

#[no_mangle]
pub unsafe extern "C" fn fk_lock_drop(p: *mut Domain) {
    drop(unsafe { Box::from_raw(p) });
}

#[no_mangle]
pub extern "C" fn fk_lock_count(p: &Domain) -> i32 {
    p.records.len() as i32
}

#[no_mangle]
pub extern "C" fn fk_lock_record(p: &Domain, index: i32, entry: &mut Record) -> i32 {
    let Some(&r) = p.records.get(index as usize) else {
        return -1;
    };
    *entry = r;
    0
}

// Checkpoint records are already validated for owner, type and overlap.
// Append exactly in image order without merging adjacent records.
#[no_mangle]
pub extern "C" fn fk_lock_restore(p: &mut Domain, entry: &Record) {
    p.records.push(*entry);
}

#[no_mangle]
pub extern "C" fn fk_lock_conflict(
    p: &Domain,
    request: &Record,
    from: i32,
    result: &mut Record,
) -> i32 {
    let Some((i, r)) = p.conflict(*request, from as usize) else {
        return -1;
    };
    *result = r;
    i as i32
}

// Snapshot distinct blocking identities in record order. The host owns their
// roots and runs wake/cancellation effects after this function returns.
#[no_mangle]
pub unsafe extern "C" fn fk_lock_blockers(
    p: &Domain,
    request: &Record,
    output: *mut u64,
    capacity: usize,
) -> usize {
    let mut owners = Vec::new();
    let mut from = 0;
    while let Some((index, record)) = p.conflict(*request, from) {
        if !owners.contains(&record.owner) {
            owners.push(record.owner);
        }
        from = index + 1;
    }
    if capacity >= owners.len() && !owners.is_empty() {
        unsafe {
            std::ptr::copy_nonoverlapping(owners.as_ptr(), output, owners.len());
        }
    }
    owners.len()
}

// -1 means blocked, 1 means progress may be possible for a waiter.
#[no_mangle]
pub extern "C" fn fk_lock_set(p: &mut Domain, request: &Record) -> i32 {
    if request.kind != UNLOCK && p.conflict(*request, 0).is_some() {
        return -1;
    }
    i32::from(p.apply(*request))
}

#[no_mangle]
pub extern "C" fn fk_lock_release(p: &mut Domain, owner: u64) -> i32 {
    let old = p.records.len();
    p.records.retain(|entry| entry.owner != owner);
    i32::from(old != p.records.len())
}

#[no_mangle]
pub extern "C" fn fk_lock_held(p: &Domain, owner: u64) -> i32 {
    i32::from(fk_lock_flock_kind(p, owner) != 0 || p.records.iter().any(|r| r.owner == owner))
}

#[no_mangle]
pub extern "C" fn fk_lock_flock_kind(p: &Domain, owner: u64) -> i32 {
    if p.exclusive == Some(owner) {
        EXCLUSIVE
    } else if p.shared.contains(&owner) {
        SHARED
    } else {
        0
    }
}

#[no_mangle]
pub extern "C" fn fk_lock_flock(p: &mut Domain, owner: u64, op: i32) -> i32 {
    let same = p.exclusive == Some(owner);
    if p.exclusive.is_some() && !same && op != RELEASE {
        return -1;
    }
    match op {
        RELEASE => {
            if same {
                p.exclusive = None;
            }
            i32::from(p.shared.remove(&owner) || same)
        }
        SHARED => {
            p.exclusive = None;
            p.shared.insert(owner);
            i32::from(same)
        }
        EXCLUSIVE if p.shared.is_empty() || (p.shared.len() == 1 && p.shared.contains(&owner)) => {
            p.shared.remove(&owner);
            p.exclusive = Some(owner);
            0
        }
        _ => -1,
    }
}

// Decode/normalize a flock request without holding a lock or calling the host.
#[no_mangle]
pub extern "C" fn fk_lock_range(
    kind: i32,
    whence: i32,
    start: i64,
    len: i64,
    pid: i32,
    get: i32,
    ofd: i32,
    wide: i32,
    position: i64,
    size: u64,
    out_start: &mut i64,
    out_end: &mut i64,
) -> i32 {
    if !(READ..=UNLOCK).contains(&kind) || (get != 0 && kind == UNLOCK) || (ofd != 0 && pid != 0) {
        return -22;
    }
    let base = match whence {
        0 => 0,
        1 => position,
        2 => size as i64,
        _ => return -22,
    };
    let Some(pos) = base.checked_add(start) else {
        return -75;
    };
    let (first, last) = if len > 0 {
        let Some(last) = pos.checked_add(len).and_then(|v| v.checked_sub(1)) else {
            return -75;
        };
        (pos, last)
    } else if len == 0 {
        (pos, i64::MAX)
    } else {
        let Some(first) = pos.checked_add(len) else {
            return -75;
        };
        let Some(last) = pos.checked_sub(1) else {
            return -75;
        };
        (first, last)
    };
    if first < 0 {
        return -22;
    }
    if wide == 0 && (first > i32::MAX as i64 || (last != i64::MAX && last > i32::MAX as i64)) {
        return -75;
    }
    *out_start = first;
    *out_end = last;
    0
}
#[no_mangle]
pub extern "C" fn fk_lock_access(kind: i32, flags: u32) -> i32 {
    if (kind == READ && flags & 3 == 1) || (kind == WRITE && flags & 3 == 0) {
        -9
    } else {
        0
    }
}
#[no_mangle]
pub extern "C" fn fk_lock_flock_op(operation: i32) -> i32 {
    let op = operation & !4;
    if op == SHARED || op == EXCLUSIVE || op == RELEASE {
        op
    } else {
        -22
    }
}
/// Runtime-scoped wait-for graph shared across inode lock domains.
#[derive(Default)]
pub struct WaitGraph(std::sync::Mutex<std::collections::HashMap<u64, BTreeSet<u64>>>);
#[no_mangle]
pub extern "C" fn fk_lock_wait_graph_new() -> *mut WaitGraph {
    Box::into_raw(Box::new(WaitGraph::default()))
}
#[no_mangle]
pub unsafe extern "C" fn fk_lock_wait_graph_drop(graph: *mut WaitGraph) {
    if !graph.is_null() {
        drop(Box::from_raw(graph));
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_lock_wait_graph_register(
    graph: *mut WaitGraph,
    owner: u64,
    blockers: *const u64,
    count: usize,
) -> i32 {
    let Some(graph) = graph.as_ref() else {
        return 0;
    };
    if count != 0 && blockers.is_null() {
        return 0;
    }
    let blockers = if count == 0 {
        &[]
    } else {
        std::slice::from_raw_parts(blockers, count)
    };
    let mut edges = graph.0.lock().unwrap();
    let mut stack = blockers.to_vec();
    let mut seen = BTreeSet::new();
    while let Some(node) = stack.pop() {
        if node == owner {
            return 0;
        }
        if !seen.insert(node) {
            continue;
        }
        if let Some(next) = edges.get(&node) {
            stack.extend(next.iter().copied());
        }
    }
    edges.insert(owner, blockers.iter().copied().collect());
    1
}
#[no_mangle]
pub unsafe extern "C" fn fk_lock_wait_graph_clear(graph: *mut WaitGraph, owner: u64) {
    if let Some(graph) = graph.as_ref() {
        graph.0.lock().unwrap().remove(&owner);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn concurrent_wait_edges_cannot_form_cycle() {
        unsafe {
            let graph = fk_lock_wait_graph_new();
            let ptr = graph as usize;
            let a = std::thread::spawn(move || {
                fk_lock_wait_graph_register(ptr as *mut WaitGraph, 1, [2].as_ptr(), 1)
            });
            let b = std::thread::spawn(move || {
                fk_lock_wait_graph_register(ptr as *mut WaitGraph, 2, [1].as_ptr(), 1)
            });
            let (a, b) = (a.join().unwrap(), b.join().unwrap());
            assert_eq!(a + b, 1);
            fk_lock_wait_graph_drop(graph);
        }
    }
    #[test]
    fn wait_graph_detects_cross_domain_cycles_and_preserves_old_edges() {
        unsafe {
            let graph = fk_lock_wait_graph_new();
            assert_eq!(fk_lock_wait_graph_register(graph, 1, [2].as_ptr(), 1), 1);
            assert_eq!(fk_lock_wait_graph_register(graph, 2, [3].as_ptr(), 1), 1);
            assert_eq!(fk_lock_wait_graph_register(graph, 3, [1].as_ptr(), 1), 0);
            assert_eq!(fk_lock_wait_graph_register(graph, 2, [1].as_ptr(), 1), 0);
            assert_eq!(fk_lock_wait_graph_register(graph, 3, [2].as_ptr(), 1), 0);
            fk_lock_wait_graph_clear(graph, 2);
            assert_eq!(fk_lock_wait_graph_register(graph, 3, [1].as_ptr(), 1), 1);
            fk_lock_wait_graph_drop(graph);
        }
    }
    #[test]
    fn blocker_snapshot_is_unique_ordered_and_all_or_nothing() {
        let mut domain = Domain::default();
        for (owner, start, end) in [(2, 0, 3), (3, 4, 7), (2, 8, 9)] {
            fk_lock_restore(
                &mut domain,
                &Record {
                    owner,
                    start,
                    end,
                    kind: READ,
                    ..Default::default()
                },
            );
        }
        let request = Record {
            owner: 1,
            start: 0,
            end: 9,
            kind: WRITE,
            ..Default::default()
        };
        let mut result = [99; 2];
        assert_eq!(
            unsafe { fk_lock_blockers(&domain, &request, result.as_mut_ptr(), 1) },
            2
        );
        assert_eq!(result, [99, 99]);
        assert_eq!(
            unsafe { fk_lock_blockers(&domain, &request, result.as_mut_ptr(), 2) },
            2
        );
        assert_eq!(result, [2, 3]);
    }

    #[test]
    fn range_validation_handles_reverse_and_overflow() {
        let (mut first, mut last) = (0, 0);
        assert_eq!(
            fk_lock_range(WRITE, 1, 5, -3, 0, 0, 1, 1, 10, 0, &mut first, &mut last),
            0
        );
        assert_eq!((first, last), (12, 14));
        assert_eq!(
            fk_lock_range(READ, 0, 0, 0, 0, 0, 0, 0, 0, 0, &mut first, &mut last),
            0
        );
        assert_eq!(last, i64::MAX);
        assert_eq!(
            fk_lock_range(
                READ,
                0,
                i64::MAX,
                1,
                0,
                0,
                0,
                1,
                0,
                0,
                &mut first,
                &mut last
            ),
            -75
        );
        assert_eq!(
            fk_lock_range(UNLOCK, 0, 0, 1, 0, 1, 0, 1, 0, 0, &mut first, &mut last),
            -22
        );
        assert_eq!(
            fk_lock_range(READ, 0, 0, 1, 1, 0, 1, 1, 0, 0, &mut first, &mut last),
            -22
        );
        assert_eq!(fk_lock_access(WRITE, 0), -9);
        assert_eq!(fk_lock_flock_op(3), -22);
        assert_eq!(fk_lock_flock_op(SHARED | 4), SHARED);
    }

    #[test]
    fn split_downgrade_merge_unlock_to_eof() {
        let mut d = Domain::default();
        let all = Record {
            owner: 1,
            pid: 23,
            start: 0,
            end: i64::MAX,
            kind: WRITE,
        };
        let span = Record {
            start: 4,
            end: 8,
            kind: READ,
            ..all
        };
        assert_eq!(fk_lock_set(&mut d, &all), 0);
        assert_eq!(fk_lock_set(&mut d, &span), 1);
        assert_eq!(d.records.len(), 3);
        let peer = Record {
            owner: 2,
            pid: -1,
            ..span
        };
        assert_eq!(fk_lock_set(&mut d, &peer), 0);
        assert_eq!(fk_lock_set(&mut d, &all), -1);
        assert_eq!(fk_lock_release(&mut d, 2), 1);
        assert_eq!(
            fk_lock_set(
                &mut d,
                &Record {
                    kind: WRITE,
                    ..span
                }
            ),
            0
        );
        assert_eq!(d.records, [all]);
        assert_eq!(
            fk_lock_set(
                &mut d,
                &Record {
                    start: 1,
                    kind: UNLOCK,
                    ..all
                }
            ),
            1
        );
        assert_eq!(d.records, [Record { end: 0, ..all }]);
    }

    #[test]
    fn flock_upgrade_downgrade_and_ofd_lifetime() {
        let mut d = Domain::default();
        assert_eq!(fk_lock_flock(&mut d, 1, SHARED), 0);
        assert_eq!(fk_lock_flock(&mut d, 2, SHARED), 0);
        assert_eq!(fk_lock_flock(&mut d, 1, EXCLUSIVE), -1);
        assert_eq!(fk_lock_flock(&mut d, 2, RELEASE), 1);
        assert_eq!(fk_lock_flock(&mut d, 1, EXCLUSIVE), 0);
        assert_eq!(
            fk_lock_set(
                &mut d,
                &Record {
                    owner: 1,
                    pid: -1,
                    ..Default::default()
                }
            ),
            0
        );
        assert_eq!(fk_lock_flock(&mut d, 1, SHARED), 1);
        assert_eq!(fk_lock_flock(&mut d, 1, RELEASE), 1);
        assert_eq!(fk_lock_held(&d, 1), 1);
        assert_eq!(fk_lock_release(&mut d, 1), 1);
        assert_eq!(fk_lock_held(&d, 1), 0);
    }
}
