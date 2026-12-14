//! epoll interest, delivery and waiter queues. Tokens identify registrations,
//! not fds: reuse of an fd must never wake a replacement watch. The host owns
//! file objects, polling callbacks and continuations. None are run under lock.
use std::collections::{HashMap, VecDeque};
use std::sync::Mutex;

const EPOLLET: u32 = 1 << 31;
const EPOLLONESHOT: u32 = 1 << 30;
const EPOLLEXCLUSIVE: u32 = 1 << 28;
const ERR_HUP: u16 = 0x18;

#[derive(Clone, Copy, Default)]
#[repr(C)]
struct Watch {
    data: u64,
    events: u32,
    observed: u16,
    ready: u8,
    disabled: u8,
}

impl Watch {
    fn mask(self) -> u16 {
        self.events as u16 | ERR_HUP
    }
    fn edge(self) -> bool {
        self.events & EPOLLET != 0
    }
}

// Same order as NativeEpoll.FollowUp.
#[repr(u32)]
#[derive(Default, PartialEq, Eq, Debug)]
enum FollowUp {
    #[default]
    None,
    Poll,
    ArmEdge,
    Requeue,
}

#[derive(Default)]
#[repr(C)]
struct Delivery {
    data: u64,
    events: u32,
    next: FollowUp,
}

const READY: i32 = 0;
const DEFERRED: i32 = 1;
const WAITERS: i32 = 2;

#[derive(Default)]
struct State {
    watches: HashMap<u64, Watch>,
    queues: [VecDeque<u64>; 3],
}

type Epoll = Mutex<State>;

impl State {
    fn detach(&mut self, key: u64) {
        if let Some(old) = self.watches.remove(&key) {
            if old.ready != 0 {
                self.queues[0].retain(|id| *id != key);
            }
            self.queues[1].retain(|id| *id != key);
        }
    }

    fn notify(&mut self, key: u64) -> bool {
        let Some(w) = self.watches.get_mut(&key) else {
            return false;
        };
        if w.disabled != 0 {
            return false;
        }
        if w.ready == 0 {
            self.queues[0].push_back(key);
            w.ready = 1;
        }
        true
    }

    fn harvest(&mut self, key: u64, sample: u16, persistent: bool) -> Delivery {
        // The host samples exactly once, outside the lock. Removal or MOD
        // during the poll can invalidate the candidate.
        if self.queues[0].front() != Some(&key) {
            return Delivery::default();
        }
        self.queues[0].pop_front();
        let Some(w) = self.watches.get_mut(&key) else {
            return Delivery::default();
        };
        w.ready = 0;
        let events = sample & w.mask();
        if w.edge() {
            w.observed = events;
        }
        let next = if events == 0 {
            // Stale candidates do not consume an event slot or disarm ONESHOT.
            if persistent || w.events as u16 == 0 {
                FollowUp::None
            } else {
                FollowUp::Poll
            }
        } else if w.events & EPOLLONESHOT != 0 {
            w.events &= !0xffff;
            w.disabled = 1;
            FollowUp::None
        } else if w.edge() {
            if persistent {
                FollowUp::None
            } else {
                FollowUp::ArmEdge
            }
        } else if persistent {
            // Re-polling a procfs/event source here could consume the next event.
            FollowUp::Requeue
        } else {
            FollowUp::Poll
        };
        Delivery {
            data: w.data,
            events: events as u32,
            next,
        }
    }
}

#[no_mangle]
extern "C" fn fk_epoll_new() -> *mut Epoll {
    Box::into_raw(Box::new(Epoll::default()))
}

#[no_mangle]
unsafe extern "C" fn fk_epoll_free(ptr: *mut Epoll) {
    drop(Box::from_raw(ptr));
}

#[no_mangle]
extern "C" fn fk_epoll_ctl(ep: &Epoll, key: u64, op: i32, events: u32, data: u64) -> i32 {
    let mut s = ep.lock().unwrap();
    match (op, s.watches.get(&key)) {
        (1, None) => (),
        (2, Some(_)) => {
            s.detach(key);
            return 1;
        }
        (3, Some(w)) if w.events & EPOLLEXCLUSIVE == 0 => s.detach(key),
        _ => return 0,
    }
    s.watches.insert(
        key,
        Watch {
            events,
            data,
            ..Watch::default()
        },
    );
    1
}

#[no_mangle]
extern "C" fn fk_epoll_view(ep: &Epoll, key: u64, out: &mut Watch) {
    *out = ep
        .lock()
        .unwrap()
        .watches
        .get(&key)
        .copied()
        .unwrap_or(Watch {
            disabled: 1,
            ..Watch::default()
        });
}

#[no_mangle]
extern "C" fn fk_epoll_restore(ep: &Epoll, key: u64, observed: u16, disabled: u8) {
    if let Some(w) = ep.lock().unwrap().watches.get_mut(&key) {
        w.observed = observed;
        w.disabled = disabled;
    }
}

// The host passes rising_only for a passive sample. A source callback or
// fresh registration can establish readiness even on consecutive high samples.
#[no_mangle]
extern "C" fn fk_epoll_observe(ep: &Epoll, key: u64, sample: u16, rising_only: i32) -> i32 {
    let mut s = ep.lock().unwrap();
    let Some(w) = s.watches.get_mut(&key) else {
        return 0;
    };
    if w.disabled != 0 {
        return 0;
    }
    let current = sample & w.mask();
    let previous = std::mem::replace(&mut w.observed, current);
    let trigger = if rising_only != 0 && w.edge() {
        current & !previous
    } else {
        current
    };
    (trigger != 0) as i32
}

#[no_mangle]
extern "C" fn fk_epoll_harvest(
    ep: &Epoll,
    key: u64,
    sample: u16,
    persistent: i32,
    out: &mut Delivery,
) {
    *out = ep.lock().unwrap().harvest(key, sample, persistent != 0);
}

#[no_mangle]
extern "C" fn fk_epoll_count(ep: &Epoll, queue: i32) -> usize {
    ep.lock()
        .unwrap()
        .queues
        .get(queue as usize)
        .map_or(0, VecDeque::len)
}

#[no_mangle]
extern "C" fn fk_epoll_at(ep: &Epoll, queue: i32, index: usize) -> u64 {
    ep.lock()
        .unwrap()
        .queues
        .get(queue as usize)
        .and_then(|q| q.get(index))
        .copied()
        .unwrap_or(0)
}

#[no_mangle]
extern "C" fn fk_epoll_push(ep: &Epoll, queue: i32, key: u64) -> i32 {
    let mut s = ep.lock().unwrap();
    match queue {
        READY => return s.notify(key) as i32,
        DEFERRED if s.watches.contains_key(&key) => s.queues[1].push_back(key),
        WAITERS => s.queues[2].push_back(key),
        _ => return 0,
    }
    1
}

#[no_mangle]
extern "C" fn fk_epoll_pop_deferred(ep: &Epoll) -> u64 {
    ep.lock().unwrap().queues[1].pop_front().unwrap_or(0)
}

#[no_mangle]
extern "C" fn fk_epoll_cancel_wait(ep: &Epoll, key: u64) {
    let mut s = ep.lock().unwrap();
    if let Some(i) = s.queues[2].iter().position(|id| *id == key) {
        s.queues[2].remove(i);
    }
}

#[no_mangle]
extern "C" fn fk_epoll_clear(ep: &Epoll, queue: i32) {
    let mut s = ep.lock().unwrap();
    if queue == READY {
        for w in s.watches.values_mut() {
            w.ready = 0;
        }
    }
    if let Some(q) = s.queues.get_mut(queue as usize) {
        q.clear();
    }
}

// Generic syscall policy. Poll callbacks and guest memory remain host-owned.
#[no_mangle]
extern "C" fn fk_poll_timeout(sec: i64, nsec: i64, out: &mut i32) -> i32 {
    *out = -1;
    if sec < 0 || !(0..1_000_000_000).contains(&nsec) {
        return -22;
    }
    if sec >= (i32::MAX / 1000) as i64 {
        *out = i32::MAX;
        return 0;
    }
    let ms = (sec as i128) * 1000 + ((nsec as i128) + 999_999) / 1_000_000;
    *out = ms.min(i32::MAX as i128) as i32;
    0
}
#[no_mangle]
extern "C" fn fk_poll_result(fd: i32, exists: i32, requested: u16, observed: u16) -> u16 {
    if fd < 0 {
        0
    } else if exists == 0 {
        0x20
    } else {
        observed & (requested | 0x38)
    }
}
// requested and result bits are read=1, write=2, except=4.
// Walk Linux fd_sets by words without invoking a host poll under a Rust lock.
#[no_mangle]
unsafe extern "C" fn fk_select_next(
    input: *const u32,
    output: *const u32,
    except: *const u32,
    words: usize,
    start: i32,
    limit: i32,
    requested: &mut u32,
) -> i32 {
    if start < 0 || limit < 0 || start >= limit || limit as usize > words.saturating_mul(32) {
        return -1;
    }
    let input = unsafe { std::slice::from_raw_parts(input, words) };
    let output = unsafe { std::slice::from_raw_parts(output, words) };
    let except = unsafe { std::slice::from_raw_parts(except, words) };
    let mut word = start as usize / 32;
    let mut bit = start as u32 % 32;
    while word < words {
        let available = (input[word] | output[word] | except[word]) & (u32::MAX << bit);
        if available != 0 {
            let offset = available.trailing_zeros();
            let fd = word * 32 + offset as usize;
            if fd >= limit as usize {
                return -1;
            }
            let mask = 1u32 << offset;
            *requested = ((input[word] & mask != 0) as u32)
                | (((output[word] & mask != 0) as u32) << 1)
                | (((except[word] & mask != 0) as u32) << 2);
            return fd as i32;
        }
        word += 1;
        bit = 0;
    }
    -1
}
#[no_mangle]
unsafe extern "C" fn fk_select_store(
    input: *mut u32,
    output: *mut u32,
    except: *mut u32,
    words: usize,
    fd: i32,
    selected: u32,
) -> i32 {
    if fd < 0 || fd as usize / 32 >= words {
        return -22;
    }
    let word = fd as usize / 32;
    let mask = 1u32 << (fd as u32 % 32);
    unsafe {
        if selected & 1 != 0 {
            *input.add(word) |= mask;
        }
        if selected & 2 != 0 {
            *output.add(word) |= mask;
        }
        if selected & 4 != 0 {
            *except.add(word) |= mask;
        }
    }
    (selected & 7).count_ones() as i32
}
#[no_mangle]
extern "C" fn fk_select_result(requested: u32, observed: u16) -> u32 {
    let mut ready = 0;
    if requested & 1 != 0 && observed & 0x19 != 0 {
        ready |= 1;
    }
    if requested & 2 != 0 && observed & 0x0c != 0 {
        ready |= 2;
    }
    if requested & 4 != 0 && observed & 0x02 != 0 {
        ready |= 4;
    }
    ready
}
#[no_mangle]
extern "C" fn fk_select_interest(requested: u32) -> u16 {
    ((requested & 1 != 0) as u16)
        | (((requested & 2 != 0) as u16) << 2)
        | (((requested & 4 != 0) as u16) << 1)
}
#[no_mangle]
extern "C" fn fk_poll_validate_count(count: u32, limit: u64) -> i32 {
    if count as u64 > limit {
        -22
    } else {
        0
    }
}
#[no_mangle]
extern "C" fn fk_select_word_count(count: i32, arm: i32) -> i32 {
    if !(0..=1024).contains(&count) {
        return -22;
    }
    let width = if arm != 0 { 64 } else { 32 };
    ((count + width - 1) & !(width - 1)).min(1024) / 32
}
#[no_mangle]
extern "C" fn fk_select_validate_count(count: i32) -> i32 {
    if !(0..=1024).contains(&count) {
        -22
    } else {
        0
    }
}
#[no_mangle]
extern "C" fn fk_epoll_events(events: &mut u32) -> i32 {
    const SUPPORTED: u32 = 0xf000_27df;
    if *events & !SUPPORTED != 0 {
        return -22;
    }
    *events &= !(1 << 29);
    if *events & (1 << 28) != 0 {
        -22
    } else {
        0
    }
}
#[no_mangle]
extern "C" fn fk_epoll_ctl_validate(
    ep: i32,
    is_epoll: i32,
    target: i32,
    same: i32,
    forbidden: i32,
    supported: i32,
) -> i32 {
    if ep == 0 {
        -9
    } else if is_epoll == 0 {
        -22
    } else if target == 0 {
        -9
    } else if same != 0 {
        -22
    } else if forbidden != 0 {
        -9
    } else if supported == 0 {
        -1
    } else {
        0
    }
}
#[no_mangle]
extern "C" fn fk_epoll_create_validate(value: i32, create1: i32) -> i32 {
    if (create1 == 0 && value <= 0) || (create1 != 0 && value & !0x80000 != 0) {
        -22
    } else {
        0
    }
}
#[no_mangle]
extern "C" fn fk_poll_wait_action(ready: i32, timeout: i32) -> i32 {
    if ready > 0 || timeout == 0 {
        0
    } else {
        1
    }
}
#[no_mangle]
extern "C" fn fk_epoll_wait_validate(count: i32, event_size: i32) -> i32 {
    if count <= 0 || event_size <= 0 || count > i32::MAX / event_size {
        -22
    } else {
        0
    }
}
/// Runtime-local epoll graph. Keys include both fd and open-description identity.
type GraphMap = std::collections::BTreeMap<u64, std::collections::BTreeMap<(i32, u64), u64>>;
#[derive(Default)]
pub struct EpollGraph(std::sync::Mutex<GraphMap>);
#[no_mangle]
pub extern "C" fn fk_epoll_graph_new() -> *mut EpollGraph {
    Box::into_raw(Box::new(EpollGraph::default()))
}
#[no_mangle]
pub unsafe extern "C" fn fk_epoll_graph_drop(graph: *mut EpollGraph) {
    if !graph.is_null() {
        drop(Box::from_raw(graph));
    }
}
fn graph_children(graph: &GraphMap, id: u64) -> Vec<u64> {
    graph.get(&id).map_or_else(Vec::new, |w| {
        w.values().copied().filter(|&v| v != 0).collect()
    })
}
fn graph_depth(graph: &GraphMap, id: u64, ancestors: bool) -> usize {
    if ancestors {
        graph
            .iter()
            .filter(|(_, w)| w.values().any(|&v| v == id))
            .map(|(&parent, _)| 1 + graph_depth(graph, parent, true))
            .max()
            .unwrap_or(0)
    } else {
        graph_children(graph, id)
            .into_iter()
            .map(|child| 1 + graph_depth(graph, child, false))
            .max()
            .unwrap_or(0)
    }
}
fn graph_reaches(graph: &GraphMap, from: u64, target: u64) -> bool {
    let mut todo = vec![from];
    let mut seen = std::collections::BTreeSet::new();
    while let Some(node) = todo.pop() {
        if node == target {
            return true;
        }
        if seen.insert(node) {
            todo.extend(graph_children(graph, node));
        }
    }
    false
}
#[no_mangle]
pub unsafe extern "C" fn fk_epoll_graph_add(
    graph: *mut EpollGraph,
    parent: u64,
    fd: i32,
    file: u64,
    child: u64,
) -> i32 {
    let Some(graph) = graph.as_ref() else {
        return -22;
    };
    let mut g = graph.0.lock().unwrap();
    if g.get(&parent).is_some_and(|w| w.contains_key(&(fd, file))) {
        return -17;
    }
    if child != 0 {
        if graph_reaches(&g, child, parent) {
            return -40;
        }
        if graph_depth(&g, parent, true) + 1 + graph_depth(&g, child, false) > 4 {
            return -22;
        }
    }
    g.entry(parent).or_default().insert((fd, file), child);
    0
}
/// Returns 2 if this removed the final edge to the child, 1 for another watch, 0 if absent.
#[no_mangle]
pub unsafe extern "C" fn fk_epoll_graph_remove(
    graph: *mut EpollGraph,
    parent: u64,
    fd: i32,
    file: u64,
) -> i32 {
    let Some(graph) = graph.as_ref() else {
        return 0;
    };
    let mut g = graph.0.lock().unwrap();
    let Some(w) = g.get_mut(&parent) else {
        return 0;
    };
    let Some(child) = w.remove(&(fd, file)) else {
        return 0;
    };
    let last = child != 0 && !w.values().any(|&v| v == child);
    if w.is_empty() {
        g.remove(&parent);
    }
    if last {
        2
    } else {
        1
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_epoll_graph_contains(
    graph: *mut EpollGraph,
    parent: u64,
    fd: i32,
    file: u64,
) -> i32 {
    graph.as_ref().map_or(0, |g| {
        g.0.lock()
            .unwrap()
            .get(&parent)
            .is_some_and(|w| w.contains_key(&(fd, file))) as i32
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn concurrent_graph_additions_cannot_form_cycle() {
        unsafe {
            let graph = fk_epoll_graph_new();
            let ptr = graph as usize;
            let a =
                std::thread::spawn(move || fk_epoll_graph_add(ptr as *mut EpollGraph, 1, 1, 11, 2));
            let b =
                std::thread::spawn(move || fk_epoll_graph_add(ptr as *mut EpollGraph, 2, 2, 22, 1));
            let (a, b) = (a.join().unwrap(), b.join().unwrap());
            assert!((a == 0 && b == -40) || (b == 0 && a == -40));
            fk_epoll_graph_drop(graph);
        }
    }
    #[test]
    fn graph_depth_limit_and_file_identity() {
        unsafe {
            let g = fk_epoll_graph_new();
            for id in 1..5 {
                assert_eq!(fk_epoll_graph_add(g, id, 4, id + 100, id + 1), 0);
            }
            assert_eq!(fk_epoll_graph_add(g, 5, 4, 105, 6), -22);
            assert_eq!(fk_epoll_graph_add(g, 1, 4, 999, 0), 0);
            assert_eq!(fk_epoll_graph_add(g, 1, 4, 999, 0), -17);
            fk_epoll_graph_drop(g);
        }
    }
    #[test]
    fn nested_graph_identity_and_removal() {
        unsafe {
            let g = fk_epoll_graph_new();
            assert_eq!(fk_epoll_graph_add(g, 1, 4, 44, 2), 0);
            assert_eq!(fk_epoll_graph_add(g, 1, 4, 44, 2), -17);
            assert_eq!(fk_epoll_graph_add(g, 1, 5, 44, 2), 0);
            assert_eq!(fk_epoll_graph_add(g, 2, 4, 45, 3), 0);
            assert_eq!(fk_epoll_graph_add(g, 3, 4, 46, 1), -40);
            assert_eq!(fk_epoll_graph_remove(g, 1, 4, 44), 1);
            assert_eq!(fk_epoll_graph_remove(g, 1, 5, 44), 2);
            assert_eq!(fk_epoll_graph_contains(g, 1, 5, 44), 0);
            fk_epoll_graph_drop(g);
        }
    }
    #[test]
    fn select_walk_and_store_cross_word_boundaries() {
        let input = [1u32 << 31, 1u32 << 1, 0];
        let output = [1u32 << 31, 0, 1u32 << 2];
        let except = [0, 1u32 << 1, 0];
        let mut requested = 0;
        let next = |start, req: &mut u32| unsafe {
            fk_select_next(
                input.as_ptr(),
                output.as_ptr(),
                except.as_ptr(),
                3,
                start,
                66,
                req,
            )
        };
        assert_eq!(next(0, &mut requested), 31);
        assert_eq!(requested, 3);
        assert_eq!(next(32, &mut requested), 33);
        assert_eq!(requested, 5);
        assert_eq!(next(34, &mut requested), -1);
        let (mut read, mut write, mut ex) = ([0u32; 3], [0u32; 3], [0u32; 3]);
        assert_eq!(
            unsafe {
                fk_select_store(
                    read.as_mut_ptr(),
                    write.as_mut_ptr(),
                    ex.as_mut_ptr(),
                    3,
                    33,
                    5,
                )
            },
            2
        );
        assert_eq!(read[1], 2);
        assert_eq!(write[1], 0);
        assert_eq!(ex[1], 2);
    }

    #[test]
    fn syscall_poll_masks_timeout_and_epoll_validation() {
        let mut timeout = -1;
        assert_eq!(fk_poll_timeout(0, 1, &mut timeout), 0);
        assert_eq!(timeout, 1);
        assert_eq!(fk_poll_timeout(0, 1_000_000_000, &mut timeout), -22);
        assert_eq!(timeout, -1);
        assert_eq!(fk_poll_timeout(i64::MAX, 0, &mut timeout), 0);
        assert_eq!(timeout, i32::MAX);
        assert_eq!(fk_poll_result(-1, 0, 1, 0), 0);
        assert_eq!(fk_poll_result(1, 0, 1, 0), 0x20);
        assert_eq!(fk_poll_result(1, 1, 1, 0x1f), 0x19);
        assert_eq!(fk_select_interest(7), 7);
        assert_eq!(fk_select_result(7, 0x18), 3);
        assert_eq!(fk_select_result(7, 2), 4);
        assert_eq!(fk_poll_validate_count(1025, 1024), -22);
        assert_eq!(fk_select_validate_count(1025), -22);
        let mut events = 1 | (1 << 29);
        assert_eq!(fk_epoll_events(&mut events), 0);
        assert_eq!(events, 1);
        events = 1 << 28;
        assert_eq!(fk_epoll_events(&mut events), -22);
        assert_eq!(fk_epoll_ctl_validate(0, 0, 0, 0, 0, 0), -9);
        assert_eq!(fk_epoll_ctl_validate(1, 0, 0, 0, 0, 0), -22);
        assert_eq!(fk_epoll_ctl_validate(1, 1, 1, 0, 0, 0), -1);
        assert_eq!(fk_epoll_wait_validate(0, 12), -22);
    }

    #[test]
    fn edge_sampling_reports_only_new_bits_and_implicit_hangups() {
        let ep = Epoll::default();
        assert_eq!(fk_epoll_ctl(&ep, 1, 1, EPOLLET | 1, 42), 1);
        for (sample, expected) in [(1, 1), (1, 0), (5, 0), (9, 1), (0, 0), (1, 1)] {
            assert_eq!(fk_epoll_observe(&ep, 1, sample, 1), expected);
        }
        fk_epoll_push(&ep, READY, 1);
        let d = ep.lock().unwrap().harvest(1, 0x1f, false);
        assert_eq!(d.events, 0x19);
        assert_eq!(d.next, FollowUp::ArmEdge);
    }

    #[test]
    fn stale_oneshot_rearms_only_after_successful_delivery_and_mod() {
        let ep = Epoll::default();
        fk_epoll_ctl(&ep, 1, 1, EPOLLONESHOT | 1, u64::MAX);
        fk_epoll_push(&ep, READY, 1);
        let stale = ep.lock().unwrap().harvest(1, 0, false);
        assert_eq!(stale.next, FollowUp::Poll);
        assert_eq!(fk_epoll_push(&ep, READY, 1), 1);
        let d = ep.lock().unwrap().harvest(1, 1, false);
        assert_eq!(d.next, FollowUp::None);
        assert_eq!(d.data, u64::MAX);
        assert_eq!(fk_epoll_push(&ep, READY, 1), 0);
        assert_eq!(fk_epoll_ctl(&ep, 1, 3, 1, 3), 1);
        assert_eq!(fk_epoll_push(&ep, READY, 1), 1);
        assert_eq!(
            ep.lock().unwrap().harvest(1, 1, true).next,
            FollowUp::Requeue
        );
    }

    #[test]
    fn queue_coalesces_concurrent_notifications_and_removes_stale_tokens() {
        let ep = Epoll::default();
        fk_epoll_ctl(&ep, 1, 1, 1, 7);
        fk_epoll_ctl(&ep, 2, 1, 1, 8);
        std::thread::scope(|scope| {
            for _ in 0..4 {
                scope.spawn(|| {
                    for _ in 0..64 {
                        fk_epoll_push(&ep, READY, 1);
                    }
                });
            }
        });
        fk_epoll_push(&ep, READY, 2);
        fk_epoll_push(&ep, DEFERRED, 1);
        assert_eq!(fk_epoll_count(&ep, READY), 2);
        fk_epoll_ctl(&ep, 1, 2, 0, 0);
        assert_eq!(fk_epoll_count(&ep, READY), 1);
        assert_eq!(fk_epoll_count(&ep, DEFERRED), 0);
        assert_eq!(fk_epoll_at(&ep, READY, 0), 2);
        assert_eq!(fk_epoll_push(&ep, READY, 1), 0);
    }

    #[test]
    fn waiter_cancellation_preserves_fifo() {
        let ep = Epoll::default();
        for token in 1..=4 {
            fk_epoll_push(&ep, WAITERS, token);
        }
        for token in [2, 3, 2] {
            fk_epoll_cancel_wait(&ep, token);
        }
        assert_eq!(fk_epoll_count(&ep, WAITERS), 2);
        assert_eq!(fk_epoll_at(&ep, WAITERS, 0), 1);
        assert_eq!(fk_epoll_at(&ep, WAITERS, 1), 4);
    }
}
