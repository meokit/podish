//! Address-keyed futex buckets. Tickets identify managed waiters. Guest memory
//! reads, page faults, scheduler work and callbacks never run under a lock.
use crate::lane_status::LaneStatus;
use std::collections::{hash_map::Entry, HashMap, VecDeque};
use std::hash::{BuildHasher, RandomState};
use std::sync::atomic::{AtomicU32, AtomicU64, Ordering};
use std::sync::RwLock;

type Ticket = u64;

// Identity is a non-reused ID of a VMAManager or backing inode, never a host
// pointer. Preserve the full guest page number even for 32-bit native targets.
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub struct Key {
    owner: u64,
    page: u64,
    offset: u32,
    kind: u32,
}

impl Key {
    pub(crate) fn private(owner: u64, address: u64) -> Self {
        Self {
            owner,
            page: address & !4095,
            offset: (address & 4095) as u32,
            kind: 0,
        }
    }
}

#[derive(Default)]
struct Queue {
    first: Ticket,
    last: Ticket,
    count: i32,
    owner_only: i32,
    // Only published nodes need the managed address-space/inode reference.
    published: i32,
}

struct Node {
    key: Key,
    mask: u32,
    owner_only: bool,
    lane: Option<LaneStatus>,
    prev: Ticket,
    next: Ticket,
}

#[derive(Default)]
struct State {
    // Even an empty wake invalidates an in-flight compare-and-park.
    epoch: u64,
    ready: VecDeque<Completion>,
    queues: HashMap<Key, Queue>,
    // Intrusive links keep arbitrary cancellation O(1), including after requeue.
    nodes: HashMap<Ticket, Node>,
}

#[repr(C)]
#[derive(Default, Debug)]
pub struct Batch {
    first: i32,
    second: i32,
    drained: i32,
    target_created: i32,
    target_drained: i32,
    required: i32,
}

#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct Completion {
    ticket: Ticket,
    drained: u64,
}

#[repr(C)]
#[derive(Clone, Copy)]
pub struct Request {
    source: Key,
    target: Key,
    mask: u32,
    wake: i32,
    second: i32,
    requeue: i32,
}

impl State {
    fn enqueue(&mut self, key: Key, id: Ticket, mask: u32, owner_only: bool) -> bool {
        self.insert(key, id, mask, owner_only, None)
    }

    fn insert(
        &mut self,
        key: Key,
        id: Ticket,
        mask: u32,
        owner_only: bool,
        lane: Option<LaneStatus>,
    ) -> bool {
        let q = self.queues.entry(key).or_default();
        let created = lane.is_none() && q.published == 0;
        q.published += lane.is_none() as i32;
        let prev = q.last;
        if prev == 0 {
            q.first = id;
        } else {
            self.nodes.get_mut(&prev).unwrap().next = id;
        }
        q.last = id;
        q.count += 1;
        q.owner_only += owner_only as i32;
        self.nodes.insert(
            id,
            Node {
                key,
                mask,
                owner_only,
                lane,
                prev,
                next: 0,
            },
        );
        created
    }

    fn remove(&mut self, key: Key, id: Ticket) -> Option<bool> {
        self.unlink(key, id).map(|(drained, lane)| {
            debug_assert!(lane.is_none());
            drained
        })
    }

    fn unlink(&mut self, key: Key, id: Ticket) -> Option<(bool, Option<LaneStatus>)> {
        if self.nodes.get(&id)?.key != key {
            return None;
        }
        let node = self.nodes.remove(&id).unwrap();
        let q = self.queues.get_mut(&key).unwrap();
        if node.prev == 0 {
            q.first = node.next;
        } else {
            self.nodes.get_mut(&node.prev).unwrap().next = node.next;
        }
        if node.next == 0 {
            q.last = node.prev;
        } else {
            self.nodes.get_mut(&node.next).unwrap().prev = node.prev;
        }
        q.count -= 1;
        q.owner_only -= node.owner_only as i32;
        q.published -= node.lane.is_none() as i32;
        let drained = node.lane.is_none() && q.published == 0;
        if q.count == 0 {
            self.queues.remove(&key);
        }
        Some((drained, node.lane))
    }

    fn first(&self, key: Key) -> Ticket {
        self.queues.get(&key).map_or(0, |q| q.first)
    }

    fn iter(&self, key: Key) -> impl Iterator<Item = Ticket> + '_ {
        let mut id = self.first(key);
        std::iter::from_fn(move || {
            let current = id;
            id = self.nodes.get(&id)?.next;
            Some(current)
        })
    }

    fn move_first(
        &mut self,
        mut other: Option<&mut Self>,
        source: Key,
        target: Key,
        limit: i32,
        mut on_move: impl FnMut(Ticket),
    ) -> (i32, bool, bool) {
        // Both call paths exclude reserved lane nodes and keep the same
        // ticket, mask and owner_only across the move.
        debug_assert_ne!(source, target);
        let mut moved = 0;
        let mut drained = false;
        let mut created = false;
        while moved < limit {
            let id = self.first(source);
            if id == 0 {
                break;
            }
            let node = &self.nodes[&id];
            let (mask, owner_only) = (node.mask, node.owner_only);
            drained |= self.remove(source, id).unwrap();
            created |= other
                .as_deref_mut()
                .unwrap_or(self)
                .enqueue(target, id, mask, owner_only);
            on_move(id);
            moved += 1;
        }
        (moved, drained, created)
    }

    fn count(&self, key: Key) -> i32 {
        self.queues.get(&key).map_or(0, |q| q.count)
    }

    fn invalidate(&mut self) {
        self.epoch = self.epoch.wrapping_add(1);
    }

    fn wake(
        &mut self,
        key: Key,
        mask: u32,
        limit: i32,
        deliver: impl FnMut(&mut Self, Completion),
    ) -> i32 {
        self.invalidate();
        self.wake_entries(key, mask, limit, deliver)
    }

    fn wake_entries(
        &mut self,
        key: Key,
        mask: u32,
        limit: i32,
        mut deliver: impl FnMut(&mut Self, Completion),
    ) -> i32 {
        let mut count = 0;
        let mut id = self.first(key);
        while id != 0 && count < limit {
            let node = &self.nodes[&id];
            let next = node.next;
            if node.mask & mask != 0 {
                let (drained, lane) = self.unlink(key, id).unwrap();
                if let Some(lane) = lane {
                    lane.resume();
                } else {
                    deliver(
                        self,
                        Completion {
                            ticket: id,
                            drained: drained as u64,
                        },
                    );
                }
                count += 1;
            }
            id = next;
        }
        count
    }

    // None means both keys hash to this bucket, even for distinct addresses.
    fn select(&mut self, mut other: Option<&mut Self>, r: Request, ids: &mut [Ticket]) -> Batch {
        let mut batch = Batch::default();
        let count = self.count(r.source);
        let need = if r.requeue != 0 || r.source == r.target {
            count.min(r.wake.saturating_add(r.second))
        } else {
            count.min(r.wake).saturating_add(
                other
                    .as_deref()
                    .unwrap_or(self)
                    .count(r.target)
                    .min(r.second),
            )
        };
        // Retry with a larger buffer before removing anything. Large operations
        // have the same linearization point as the stack-buffer fast path.
        if need as usize > ids.len() {
            batch.required = need;
            return batch;
        }

        let mut output = ids.iter_mut();
        batch.first = self.wake(r.source, r.mask, r.wake, |_, c| {
            *output.next().unwrap() = c.ticket;
            batch.drained |= c.drained as i32;
        });
        if r.second == 0 {
            return batch;
        }
        if r.requeue == 0 {
            batch.second = other
                .unwrap_or(self)
                .wake(r.target, u32::MAX, r.second, |_, c| {
                    *output.next().unwrap() = c.ticket;
                    batch.target_drained |= c.drained as i32;
                });
        } else if r.source != r.target {
            if let Some(dest) = other.as_deref_mut() {
                dest.invalidate();
            }
            let (moved, drained, created) =
                self.move_first(other, r.source, r.target, r.second, |id| {
                    *output.next().unwrap() = id;
                });
            batch.second = moved;
            batch.drained |= drained as i32;
            batch.target_created |= created as i32;
        }
        batch
    }
}

// Controlled dispatch holds the session coordinator mutex and owns one PI
// WaitQueue; masked futex waits own a non-PI queue under the same coordinator.
// The positive operation is the queue ticket, unique across every key. The
// rank callback is an internal pure lookup of cached metadata; it must not lock.
pub(crate) struct WaitQueue<T, const PI: bool = false> {
    state: State,
    values: HashMap<Ticket, T>,
}

pub(crate) type PiQueue<T> = WaitQueue<T, true>;

pub(crate) struct RequeueBatch<T> {
    pub(crate) woken: Vec<(i64, T)>,
    pub(crate) moved: usize,
}

impl<T, const PI: bool> Default for WaitQueue<T, PI> {
    fn default() -> Self {
        Self {
            state: State::default(),
            values: HashMap::new(),
        }
    }
}

impl<T, const PI: bool> WaitQueue<T, PI> {
    fn insert_node(
        &mut self,
        key: Key,
        operation: i64,
        mask: u32,
        owner_only: bool,
        value: T,
    ) -> bool {
        if operation <= 0 || mask == 0 || self.state.count(key) == i32::MAX {
            return false;
        }
        let ticket = operation as Ticket;
        let Entry::Vacant(slot) = self.values.entry(ticket) else {
            return false;
        };
        self.state.enqueue(key, ticket, mask, owner_only);
        slot.insert(value);
        true
    }

    pub(crate) fn remove(&mut self, key: Key, operation: i64) -> Option<T> {
        if operation <= 0 {
            return None;
        }
        let ticket = operation as Ticket;
        self.state.remove(key, ticket)?;
        Some(
            self.values
                .remove(&ticket)
                .expect("wait queue metadata matches state node"),
        )
    }

    pub(crate) fn len(&self, key: Key) -> usize {
        self.state.count(key) as usize
    }

    pub(crate) fn is_empty(&self) -> bool {
        self.values.is_empty()
    }
}

impl<T> WaitQueue<T, true> {
    pub(crate) fn insert(&mut self, key: Key, operation: i64, value: T) -> bool {
        self.insert_node(key, operation, u32::MAX, true, value)
    }

    pub(crate) fn iter(&self, key: Key) -> impl Iterator<Item = (i64, &T)> + '_ {
        self.state
            .iter(key)
            .map(|ticket| (ticket as i64, &self.values[&ticket]))
    }

    pub(crate) fn highest(
        &self,
        key: Key,
        mut rank: impl FnMut(&T) -> Option<i32>,
    ) -> Option<(i64, &T)> {
        let mut best: Option<(i64, i32, &T)> = None;
        for (operation, value) in self.iter(key) {
            let Some(current) = rank(value) else {
                continue;
            };
            if best.is_none_or(|(_, best_rank, _)| current > best_rank) {
                best = Some((operation, current, value));
            }
        }
        best.map(|(operation, _, value)| (operation, value))
    }
}

impl<T> WaitQueue<T, false> {
    pub(crate) fn epoch(&self) -> u64 {
        self.state.epoch
    }

    pub(crate) fn insert_masked(&mut self, key: Key, operation: i64, mask: u32, value: T) -> bool {
        self.insert_node(key, operation, mask, false, value)
    }

    fn collect_wakes(&mut self, key: Key, mask: u32, count: i32, output: &mut Vec<(i64, T)>) {
        if mask == 0 || count <= 0 {
            return;
        }
        let values = &mut self.values;
        self.state.wake_entries(key, mask, count, |_, completion| {
            let value = values
                .remove(&completion.ticket)
                .expect("wait queue metadata matches state node");
            output.push((completion.ticket as i64, value));
        });
    }

    pub(crate) fn wake(&mut self, key: Key, mask: u32, count: i32) -> Vec<(i64, T)> {
        if mask == 0 || count <= 0 {
            return Vec::new();
        }
        self.state.invalidate();
        let mut woken = Vec::new();
        self.collect_wakes(key, mask, count, &mut woken);
        woken
    }

    /// A nonnegative pair invalidates even for zero/zero or empty queues: the
    /// paired RMW may already have changed the word, so a racing compare-and-park
    /// must reread it instead of arming against a stale snapshot.
    pub(crate) fn wake_pair(
        &mut self,
        source: Key,
        target: Key,
        first: i32,
        second: i32,
    ) -> Vec<(i64, T)> {
        if first < 0 || second < 0 {
            return Vec::new();
        }
        self.state.invalidate();
        let mut woken = Vec::new();
        self.collect_wakes(source, u32::MAX, first, &mut woken);
        self.collect_wakes(target, u32::MAX, second, &mut woken);
        woken
    }

    pub(crate) fn remove_operation(&mut self, operation: i64) -> Option<T> {
        if operation <= 0 {
            return None;
        }
        let key = self.state.nodes.get(&(operation as Ticket))?.key;
        self.remove(key, operation)
    }

    pub(crate) fn requeue(
        &mut self,
        source: Key,
        target: Key,
        wake: i32,
        moves: i32,
    ) -> Option<RequeueBatch<T>> {
        if wake < 0 || moves < 0 {
            return None;
        }
        let moves_limit = if source == target {
            0
        } else {
            let available = self.state.count(source);
            let after_wake = available - wake.min(available);
            let actual = moves.min(after_wake);
            let target_count = self.state.count(target);
            if actual > i32::MAX - target_count {
                return None;
            }
            actual
        };
        let woken = self.wake(source, u32::MAX, wake);
        if wake == 0 && source != target && moves > 0 {
            self.state.invalidate();
        }
        let moved = if moves_limit > 0 {
            let (moved, _, _) = self
                .state
                .move_first(None, source, target, moves_limit, |_| {});
            moved as usize
        } else {
            0
        };
        Some(RequeueBatch { woken, moved })
    }
}

#[repr(align(64))]
#[derive(Default)]
struct Bucket(RwLock<State>);

pub struct Table {
    #[cfg(not(target_arch = "wasm32"))]
    pub(crate) lanes: std::sync::OnceLock<crate::lanes::Lanes>,
    next_ticket: AtomicU64,
    hash: RandomState,
    buckets: Box<[Bucket]>,
}

impl Default for Table {
    fn default() -> Self {
        Self {
            #[cfg(not(target_arch = "wasm32"))]
            lanes: Default::default(),
            next_ticket: AtomicU64::new(1),
            hash: RandomState::new(),
            buckets: (0..64).map(|_| Bucket::default()).collect(),
        }
    }
}

impl Table {
    fn index(&self, key: Key) -> usize {
        self.hash.hash_one(key) as usize % self.buckets.len()
    }

    fn bucket(&self, key: Key) -> &RwLock<State> {
        &self.buckets[self.index(key)].0
    }

    fn select(&self, r: Request, ids: &mut [Ticket]) -> Batch {
        let a = self.index(r.source);
        let b = if r.second > 0 {
            self.index(r.target)
        } else {
            a
        };
        let mut low = self.buckets[a.min(b)].0.write().unwrap();
        if a == b {
            return low.select(None, r, ids);
        }
        let mut high = self.buckets[a.max(b)].0.write().unwrap();
        if a < b {
            low.select(Some(&mut high), r, ids)
        } else {
            high.select(Some(&mut low), r, ids)
        }
    }
}

// C ABI: a SafeHandle owns each table and holds a reference across each call.
// Ticket zero is the end sentinel. All lanes share one ID source.
#[no_mangle]
pub extern "C" fn fk_futex_new() -> *mut Table {
    Box::into_raw(Box::default())
}

/// # Safety
/// The pointer must come from fk_futex_new and have no other users.
#[no_mangle]
pub unsafe extern "C" fn fk_futex_free(table: *mut Table) {
    // SAFETY: SafeHandle releases the sole allocation after the last call.
    unsafe { drop(Box::from_raw(table)) }
}

// A lane snapshots the epoch, then performs an aligned no-fault atomic load.
// If any wake intervened, even one finding no waiter, the caller must reread
// the word. Concurrent enqueues commute and need not invalidate one another.
#[no_mangle]
pub extern "C" fn fk_futex_epoch(table: &Table, key: Key) -> u64 {
    table.bucket(key).read().unwrap().epoch
}

// Managed and direct waits must never produce the same ticket, including
// while a removed ticket is still queued for delivery at the next join.
#[no_mangle]
pub extern "C" fn fk_futex_register(
    table: &Table,
    key: Key,
    mask: u32,
    owner_only: i32,
    epoch: u64,
    ticket: &mut Ticket,
) -> i32 {
    let id = table.next_ticket.fetch_add(1, Ordering::Relaxed);
    let status = fk_futex_wait(table, key, id, mask, owner_only, epoch);
    *ticket = if status < 0 { 0 } else { id };
    status
}

fn fk_futex_wait(
    table: &Table,
    key: Key,
    id: Ticket,
    mask: u32,
    owner_only: i32,
    epoch: u64,
) -> i32 {
    let mut state = table.bucket(key).write().unwrap();
    if state.epoch != epoch {
        return -2;
    }
    if id == 0 || mask == 0 || state.nodes.contains_key(&id) {
        return -1;
    }
    state.enqueue(key, id, mask, owner_only != 0) as i32
}

pub(crate) enum Park {
    Resumed,
    Handoff { ticket: Ticket, created: bool },
}

impl Table {
    fn reserve_lane(&self, key: Key, mask: u32, epoch: u64, lane: &LaneStatus) -> Option<Ticket> {
        let mut state = self.bucket(key).write().unwrap();
        if state.epoch != epoch || mask == 0 {
            return None;
        }
        let id = self.next_ticket.fetch_add(1, Ordering::Relaxed);
        if id == 0 || state.nodes.contains_key(&id) || !lane.park() {
            return None;
        }
        state.insert(key, id, mask, false, Some(lane.clone()));
        Some(id)
    }

    // Serialize the transfer to the owner with wake selection. A wake that
    // beats this lock has already resumed the lane. A later one must leave a
    // completion for the join, even if C# has not adopted the ticket yet.
    fn handoff(&self, key: Key, id: Ticket) -> Park {
        let mut state = self.bucket(key).write().unwrap();
        let Some(node) = state.nodes.get_mut(&id) else {
            return Park::Resumed;
        };
        let lane = node.lane.take().unwrap();
        let queue = state.queues.get_mut(&key).unwrap();
        queue.published += 1;
        // Restore the interrupted SVC for owner-side async registration.
        lane.resume();
        Park::Handoff {
            ticket: id,
            created: queue.published == 1,
        }
    }

    pub(crate) fn park(&self, key: Key, mask: u32, epoch: u64, lane: &LaneStatus) -> Option<Park> {
        let id = self.reserve_lane(key, mask, epoch, lane)?;
        // No bucket lock, host blocking operation or unbounded wait. A peer
        // may already have yielded or may need this very lane to run.
        for _ in 0..64 {
            if lane.is_running() {
                return Some(Park::Resumed);
            }
            std::hint::spin_loop();
        }
        Some(self.handoff(key, id))
    }

    // Return total selected and number needing owner delivery separately.
    pub(crate) fn wake_parallel(&self, key: Key, mask: u32, count: i32) -> Option<(i32, i32)> {
        let mut s = self.bucket(key).write().unwrap();
        if s.queues.get(&key).is_some_and(|q| q.owner_only != 0) {
            return None;
        }
        let mut pending = 0;
        let n = s.wake(key, mask, count, |state, c| {
            state.ready.push_back(c);
            // Keep the completion even if an admitted lane starts executing
            // the waiter. Only the owner can retire its async registrations.
            #[cfg(not(target_arch = "wasm32"))]
            if let Some(lanes) = self.lanes.get() {
                lanes.publish(c.ticket);
            }
            pending += 1;
        });
        Some((n, pending))
    }
}

#[no_mangle]
pub extern "C" fn fk_futex_wake_parallel(table: &Table, key: Key, mask: u32, count: i32) -> i32 {
    table.wake_parallel(key, mask, count).map_or(-1, |(n, _)| n)
}

/// # Safety
/// out must hold capacity exclusively writable completion records.
#[no_mangle]
pub unsafe extern "C" fn fk_futex_drain(
    table: &Table,
    key: Key,
    out: *mut Completion,
    capacity: i32,
) -> i32 {
    if out.is_null() || capacity <= 0 {
        return 0;
    }
    let mut s = table.bucket(key).write().unwrap();
    let n = s.ready.len().min(capacity as usize);
    for (i, item) in s.ready.drain(..n).enumerate() {
        unsafe {
            out.add(i).write(item);
        }
    }
    n as i32
}

#[no_mangle]
pub extern "C" fn fk_futex_remove(table: &Table, key: Key, id: Ticket) -> i32 {
    table
        .bucket(key)
        .write()
        .unwrap()
        .remove(key, id)
        .map_or(-1, i32::from)
}

#[no_mangle]
pub extern "C" fn fk_futex_has_match(table: &Table, key: Key, mask: u32) -> i32 {
    let state = table.bucket(key).read().unwrap();
    let found = state.iter(key).any(|id| state.nodes[&id].mask & mask != 0);
    found as i32
}

#[no_mangle]
pub extern "C" fn fk_futex_count(table: &Table, key: Key) -> i32 {
    table.bucket(key).read().unwrap().count(key)
}

#[no_mangle]
pub extern "C" fn fk_futex_ordinal(table: &Table, key: Key, id: Ticket) -> i32 {
    table
        .bucket(key)
        .read()
        .unwrap()
        .iter(key)
        .position(|t| t == id)
        .map_or(-1, |i| i as i32)
}

// Used only by the scheduler for PI selection and donation, where priorities
// may have changed since registration. No writers race that traversal.
#[no_mangle]
pub extern "C" fn fk_futex_next(table: &Table, key: Key, id: Ticket) -> Ticket {
    let state = table.bucket(key).read().unwrap();
    if id == 0 {
        state.first(key)
    } else {
        state
            .nodes
            .get(&id)
            .filter(|n| n.key == key)
            .map_or(0, |n| n.next)
    }
}

/// # Safety
/// The caller supplies capacity exclusively writable tickets.
#[no_mangle]
pub unsafe extern "C" fn fk_futex_select(
    table: &Table,
    request: Request,
    out: *mut Ticket,
    capacity: i32,
) -> Batch {
    if out.is_null() || capacity <= 0 || request.wake < 0 || request.second < 0 {
        return Batch::default();
    }
    let ids = unsafe { std::slice::from_raw_parts_mut(out, capacity as usize) };
    table.select(request, ids)
}

enum WakeComparison {
    Eq,
    Ne,
    Lt,
    Le,
    Gt,
    Ge,
}

enum WakeTransform {
    Set,
    Add,
    Or,
    AndNot,
    Xor,
}

pub(crate) struct WakeOp {
    cmp: i32,
    arg: i32,
    comparison: WakeComparison,
    transform: WakeTransform,
}

impl WakeOp {
    pub(crate) fn decode(encoded: u32) -> Option<Self> {
        let cmp = ((encoded << 20) as i32) >> 20;
        let arg = ((encoded << 8) as i32) >> 20;
        let arg = if encoded >> 31 != 0 {
            // Signed oparg shifted by the flag; valid shifts are 0..=31.
            1i32.checked_shl(u32::try_from(arg).ok()?)?
        } else {
            arg
        };
        let comparison = match (encoded >> 24) & 15 {
            0 => WakeComparison::Eq,
            1 => WakeComparison::Ne,
            2 => WakeComparison::Lt,
            3 => WakeComparison::Le,
            4 => WakeComparison::Gt,
            5 => WakeComparison::Ge,
            _ => return None,
        };
        let transform = match (encoded >> 28) & 7 {
            0 => WakeTransform::Set,
            1 => WakeTransform::Add,
            2 => WakeTransform::Or,
            3 => WakeTransform::AndNot,
            4 => WakeTransform::Xor,
            _ => return None,
        };
        Some(Self {
            cmp,
            arg,
            comparison,
            transform,
        })
    }

    fn matches(&self, old: i32) -> bool {
        match self.comparison {
            WakeComparison::Eq => old == self.cmp,
            WakeComparison::Ne => old != self.cmp,
            WakeComparison::Lt => old < self.cmp,
            WakeComparison::Le => old <= self.cmp,
            WakeComparison::Gt => old > self.cmp,
            WakeComparison::Ge => old >= self.cmp,
        }
    }

    fn transform(&self, old: i32) -> u32 {
        match self.transform {
            WakeTransform::Set => self.arg as u32,
            WakeTransform::Add => old.wrapping_add(self.arg) as u32,
            WakeTransform::Or => (old | self.arg) as u32,
            WakeTransform::AndNot => (old & !self.arg) as u32,
            WakeTransform::Xor => (old ^ self.arg) as u32,
        }
    }

    pub(crate) fn apply_atomic(&self, word: &AtomicU32) -> bool {
        let old = match self.transform {
            WakeTransform::Set => word.swap(self.arg as u32, Ordering::SeqCst),
            WakeTransform::Add => word.fetch_add(self.arg as u32, Ordering::SeqCst),
            WakeTransform::Or => word.fetch_or(self.arg as u32, Ordering::SeqCst),
            WakeTransform::AndNot => word.fetch_and(!(self.arg as u32), Ordering::SeqCst),
            WakeTransform::Xor => word.fetch_xor(self.arg as u32, Ordering::SeqCst),
        };
        self.matches(old as i32)
    }
}

// FUTEX_WAKE_OP compares the pre-update value as a signed 32-bit integer.
// The caller handles guest memory faults and commits the returned word before
// dispatching either wake. Invalid encodings leave the guest word untouched.
#[no_mangle]
pub extern "C" fn fk_futex_wake_op(encoded: u32, old: u32, result: &mut u32) -> i32 {
    *result = old;
    let Some(op) = WakeOp::decode(encoded) else {
        return -1;
    };
    let old = old as i32;
    *result = op.transform(old);
    i32::from(op.matches(old))
}

#[cfg(test)]
mod tests {
    use super::*;

    const A: Key = Key {
        owner: 1,
        page: 1 << 40,
        offset: 32,
        kind: 0,
    };
    const B: Key = Key { owner: 2, ..A };

    #[test]
    fn early_wake_resumes_reserved_lane_without_owner_completion() {
        let table = Table::default();
        let lane = LaneStatus::running();
        let id = table.reserve_lane(A, 2, 0, &lane).unwrap();
        assert!(!lane.is_running());
        assert!(table.reserve_lane(A, 2, 0, &lane).is_none());
        assert_eq!(table.wake_parallel(A, 1, 1), Some((0, 0)));
        assert!(!lane.is_running());
        assert_eq!(table.wake_parallel(A, 2, 1), Some((1, 0)));
        assert!(lane.is_running());
        assert!(matches!(table.handoff(A, id), Park::Resumed));
        assert_eq!(fk_futex_count(&table, A), 0);
        assert!(table.bucket(A).read().unwrap().ready.is_empty());
        // The previous epoch cannot arm another wait, even on a reused lane.
        assert!(table.reserve_lane(A, 2, 0, &lane).is_none());
        assert!(lane.is_running());
    }

    #[test]
    fn mixed_wake_counts_every_ticket_but_only_drains_published_refs() {
        let table = Table::default();
        let first = LaneStatus::running();
        let last = LaneStatus::running();
        let mut owner = 0;
        table.reserve_lane(A, 1, 0, &first).unwrap();
        assert_eq!(fk_futex_register(&table, A, 1, 0, 0, &mut owner), 1);
        let last_id = table.reserve_lane(A, 1, 0, &last).unwrap();
        assert_eq!(table.wake_parallel(A, 1, 2), Some((2, 1)));
        assert!(first.is_running());
        assert!(!last.is_running());
        let mut out = [Completion::default(); 2];
        assert_eq!(unsafe { fk_futex_drain(&table, A, out.as_mut_ptr(), 2) }, 1);
        assert_eq!((out[0].ticket, out[0].drained), (owner, 1));
        assert!(matches!(
            table.handoff(A, last_id),
            Park::Handoff { created: true, .. }
        ));
        assert!(last.is_running());
        assert_eq!(table.wake_parallel(A, 1, 1), Some((1, 1)));
        assert_eq!(unsafe { fk_futex_drain(&table, A, out.as_mut_ptr(), 2) }, 1);
        assert_eq!((out[0].ticket, out[0].drained), (last_id, 1));
    }

    #[test]
    fn racing_handoff_and_wake_have_exactly_one_delivery_path() {
        let table = Table::default();
        let lane = LaneStatus::running();
        std::thread::scope(|scope| {
            // Dropping either endpoint also stops the peer on assertion failure.
            let (start, ready) = std::sync::mpsc::sync_channel(0);
            let (done, result) = std::sync::mpsc::sync_channel(0);
            let peer = &table;
            scope.spawn(move || {
                while ready.recv().is_ok() {
                    done.send(fk_futex_wake_parallel(peer, A, 1, 1)).unwrap();
                }
            });
            for _ in 0..1000 {
                let id = table
                    .reserve_lane(A, 1, fk_futex_epoch(&table, A), &lane)
                    .unwrap();
                start.send(()).unwrap();
                let outcome = table.handoff(A, id);
                assert_eq!(result.recv().unwrap(), 1);
                assert!(lane.is_running());
                let mut out = Completion::default();
                let n = unsafe { fk_futex_drain(&table, A, &mut out, 1) };
                match outcome {
                    Park::Resumed => assert_eq!(n, 0),
                    Park::Handoff { ticket, created } => {
                        assert!(created);
                        assert_eq!(ticket, id);
                        assert_eq!((n, out.ticket, out.drained), (1, id, 1));
                    }
                }
                assert_eq!(fk_futex_count(&table, A), 0);
            }
        });
    }

    fn request(source: Key, target: Key, mask: u32, wake: i32, second: i32) -> Request {
        Request {
            source,
            target,
            mask,
            wake,
            second,
            requeue: 1,
        }
    }

    #[test]
    fn masked_wake_then_requeue_append_and_cancel() {
        let mut s = State::default();
        s.enqueue(B, 5, 1, false);
        for i in 1..=4 {
            s.enqueue(A, i, 1 << (i % 2), false);
        }
        let mut out = [0; 2];
        let batch = s.select(None, request(A, B, 1, 2, 0), &mut out);
        assert_eq!(out, [2, 4]);
        assert_eq!((batch.first, batch.drained), (2, 0));
        let batch = s.select(None, request(A, B, 0, 0, 2), &mut out);
        assert_eq!(
            (batch.second, batch.drained, batch.target_created),
            (2, 1, 0)
        );
        assert_eq!(s.remove(A, 1), None);
        assert_eq!(s.iter(B).collect::<Vec<_>>(), [5, 1, 3]);
        assert_eq!(s.remove(B, 1), Some(false));
        assert_eq!(s.remove(B, 1), None);
        assert_eq!(s.select(None, request(B, A, 2, 2, 0), &mut out).first, 1);
        assert_eq!(out[0], 3);
        assert_eq!(s.remove(B, 5), Some(true));
        assert!(s.queues.is_empty() && s.nodes.is_empty());
    }

    #[test]
    fn wake_op_signed_operands_and_invalid_shift() {
        let mut word = 0;
        assert_eq!(fk_futex_wake_op(0x1200_1fff, (-2i32) as u32, &mut word), 1);
        assert_eq!(word, u32::MAX);
        assert_eq!(fk_futex_wake_op(0x1000_1000, i32::MAX as u32, &mut word), 0);
        assert_eq!(word, i32::MIN as u32);
        assert_eq!(fk_futex_wake_op(0x8001_f000, 0, &mut word), 1);
        assert_eq!(word, 1 << 31);
        assert_eq!(fk_futex_wake_op(0x8002_0000, 55, &mut word), -1);
        assert_eq!(word, 55);
        assert_eq!(fk_futex_wake_op(0x00ff_f000, 0, &mut word), 1);
        assert_eq!(word, u32::MAX);
    }

    #[test]
    fn wake_cancel_have_one_winner() {
        let table = Table::default();
        for i in 1..=1024 {
            assert_eq!(fk_futex_wait(&table, A, i, 1, 0, 0), i32::from(i == 1));
        }
        std::thread::scope(|scope| {
            let cancel = scope.spawn(|| {
                (1..=1024)
                    .filter(|&i| fk_futex_remove(&table, A, i) >= 0)
                    .count()
            });
            let mut woken = 0;
            while fk_futex_has_match(&table, A, 1) != 0 {
                woken += table.select(request(A, B, 1, 16, 0), &mut [0; 16]).first;
            }
            assert_eq!(cancel.join().unwrap() + woken as usize, 1024);
        });
        assert_eq!(fk_futex_count(&table, A), 0);
    }
    fn other_key(table: &Table, collide: bool) -> Key {
        (2..)
            .map(|owner| Key { owner, ..A })
            .find(|&k| (table.index(A) == table.index(k)) == collide)
            .unwrap()
    }

    #[test]
    fn opposite_requeues_preserve_every_ticket_including_bucket_collisions() {
        for collide in [true, false] {
            let table = Table::default();
            let b = other_key(&table, collide);
            for id in 1..=128 {
                assert!(fk_futex_wait(&table, A, id, 1, 0, 0) >= 0);
            }
            std::thread::scope(|s| {
                for (source, dest) in [(A, b), (b, A)] {
                    let t = &table;
                    s.spawn(move || {
                        for _ in 0..2000 {
                            t.select(request(source, dest, 0, 0, 7), &mut [0; 7]);
                        }
                    });
                }
            });
            let mut ids = [0; 128];
            let mut both = request(A, b, 1, i32::MAX, i32::MAX);
            both.requeue = 0;
            let batch = table.select(both, &mut ids);
            assert_eq!(batch.first + batch.second, 128);
            ids.sort_unstable();
            assert!(ids.into_iter().eq(1..=128));
        }
    }

    #[test]
    fn retry_has_no_side_effects_and_same_key_wakes_never_count_twice() {
        let t = Table::default();
        for i in 1..=130 {
            assert!(fk_futex_wait(&t, A, i, 1, 0, 0) >= 0);
        }
        let r = request(A, B, 1, 65, i32::MAX);
        let small = t.select(r, &mut [0; 64]);
        assert_eq!(small.required, 130);
        assert_eq!(fk_futex_count(&t, A), 130);
        assert_eq!(fk_futex_epoch(&t, A), 0);
        let mut ids = [0; 130];
        let b = t.select(r, &mut ids);
        assert_eq!(
            (b.first, b.second, b.drained, b.target_created),
            (65, 65, 1, 1)
        );
        assert!(ids.into_iter().eq(1..=130));
        let mut same = request(B, B, 1, 50, 50);
        same.requeue = 0;
        let b = t.select(same, &mut ids);
        assert_eq!(
            (b.first, b.second, b.drained, b.target_drained),
            (50, 15, 0, 1)
        );
        assert!(ids[..65].iter().copied().eq(66..=130));
    }

    #[test]
    fn empty_wake_invalidates_compare_and_pi_queue_defers_to_owner() {
        let t = Table::default();
        let epoch = fk_futex_epoch(&t, A);
        assert_eq!(fk_futex_wake_parallel(&t, A, 1, 1), 0);
        assert_eq!(fk_futex_wait(&t, A, 1, 1, 0, epoch), -2);
        let epoch = fk_futex_epoch(&t, A);
        assert_eq!(fk_futex_wait(&t, A, 1, 1, 0, epoch), 1);
        assert_eq!(fk_futex_wait(&t, A, 2, 1, 1, epoch), 0);
        assert_eq!(fk_futex_wake_parallel(&t, A, 1, 1), -1);
        assert_eq!(fk_futex_remove(&t, A, 2), 0);
        assert_eq!(fk_futex_wake_parallel(&t, A, 1, 1), 1);
        assert_eq!(fk_futex_remove(&t, A, 1), -1);
        let mut c = Completion::default();
        assert_eq!(unsafe { fk_futex_drain(&t, A, &mut c, 1) }, 1);
        assert_eq!((c.ticket, c.drained), (1, 1));
    }

    #[test]
    fn pi_queue_isolates_private_keys_with_colliding_low_bits() {
        let mut q: PiQueue<&'static str> = PiQueue::default();
        let low = Key::private(1, 0x20);
        let high = Key::private(1, 0x1_0000_0020);
        assert_eq!((high.page, high.offset), (1u64 << 32, 0x20));
        assert_eq!(
            (low.page as u32, low.offset),
            (high.page as u32, high.offset)
        );
        assert!(q.insert(low, 20, "low"));
        assert!(q.insert(high, 10, "high"));
        assert!(q.insert(B, 30, "owner"));
        assert_eq!(q.len(low), 1);
        assert_eq!(q.len(high), 1);
        assert_eq!(q.len(B), 1);
        assert_eq!(
            q.iter(low).map(|(op, v)| (op, *v)).collect::<Vec<_>>(),
            [(20, "low")]
        );
        assert_eq!(
            q.iter(high).map(|(op, v)| (op, *v)).collect::<Vec<_>>(),
            [(10, "high")]
        );
        assert_eq!(
            q.iter(B).map(|(op, v)| (op, *v)).collect::<Vec<_>>(),
            [(30, "owner")]
        );
    }

    #[test]
    fn pi_queue_rejects_invalid_duplicate_and_exhausted_operations() {
        let mut q: PiQueue<&'static str> = PiQueue::default();
        assert!(!q.insert(A, 0, "zero"));
        assert!(!q.insert(A, -1, "negative"));
        assert!(q.insert(A, 5, "one"));
        assert!(!q.insert(A, 5, "duplicate"));
        assert!(!q.insert(B, 5, "cross-key"));
        assert_eq!(q.remove(B, 5), None);
        assert_eq!(q.remove(A, 6), None);
        assert_eq!(q.remove(A, 0), None);
        assert_eq!(q.remove(A, -5), None);
        assert_eq!(q.len(A), 1);
        assert_eq!(q.len(B), 0);
        assert_eq!(
            q.iter(A).map(|(op, v)| (op, *v)).collect::<Vec<_>>(),
            [(5, "one")]
        );
        assert_eq!(q.remove(A, 5), Some("one"));
        assert!(q.insert(B, 5, "reused"));
        assert_eq!(q.remove(B, 5), Some("reused"));

        let mut full: PiQueue<u8> = PiQueue::default();
        full.state.queues.insert(
            A,
            Queue {
                count: i32::MAX,
                ..Queue::default()
            },
        );
        assert!(!full.insert(A, 1, 7));
        assert_eq!(full.len(A), i32::MAX as usize);
        assert!(full.values.is_empty() && full.state.nodes.is_empty());
    }

    #[test]
    fn pi_queue_highest_breaks_fifo_ties_and_reevaluates() {
        let mut ranks = [Some(9), Some(9), None, Some(2)];
        let mut q: PiQueue<usize> = PiQueue::default();
        for (op, meta) in [(30, 0), (10, 1), (50, 2), (20, 3)] {
            assert!(q.insert(A, op, meta));
        }
        assert_eq!(
            q.iter(A).map(|(op, _)| op).collect::<Vec<_>>(),
            [30, 10, 50, 20]
        );
        assert_eq!(q.highest(A, |&m| ranks[m]).map(|(op, _)| op), Some(30));
        ranks = [Some(i32::MIN), Some(i32::MIN), None, Some(i32::MIN)];
        assert_eq!(q.highest(A, |&m| ranks[m]).map(|(op, _)| op), Some(30));
        ranks = [Some(5), Some(10), None, Some(7)];
        assert_eq!(q.highest(A, |&m| ranks[m]).map(|(op, _)| op), Some(10));
        assert_eq!(q.remove(A, 30), Some(0));
        assert!(q.insert(A, 30, 0));
        ranks = [Some(9), Some(9), None, None];
        assert_eq!(q.highest(A, |&m| ranks[m]).map(|(op, _)| op), Some(10));
        ranks[1] = None;
        assert_eq!(q.highest(A, |&m| ranks[m]).map(|(op, _)| op), Some(30));
        ranks = [None; 4];
        assert!(q.highest(A, |&m| ranks[m]).is_none());
    }

    #[test]
    fn pi_queue_removes_arbitrary_entries_and_cleans_key() {
        struct NoDefault(u8);
        let mut q: PiQueue<NoDefault> = PiQueue::default();
        assert!(q.insert(A, 30, NoDefault(1)));
        assert!(q.insert(A, 10, NoDefault(2)));
        assert!(q.insert(A, 50, NoDefault(3)));
        assert!(q.insert(B, 70, NoDefault(4)));
        let state = &q.state.queues[&A];
        assert_eq!((state.count, state.owner_only), (3, 3));
        assert_eq!(q.remove(A, 10).map(|v| v.0), Some(2));
        assert_eq!(
            q.iter(A).map(|(op, v)| (op, v.0)).collect::<Vec<_>>(),
            [(30, 1), (50, 3)]
        );
        assert!(q.insert(A, 10, NoDefault(5)));
        assert_eq!(
            q.iter(A).map(|(op, _)| op).collect::<Vec<_>>(),
            [30, 50, 10]
        );
        assert_eq!(q.remove(A, 30).map(|v| v.0), Some(1));
        assert_eq!(q.remove(A, 50).map(|v| v.0), Some(3));
        assert_eq!(q.remove(A, 10).map(|v| v.0), Some(5));
        assert_eq!(q.len(A), 0);
        assert!(!q.state.queues.contains_key(&A));
        assert_eq!(q.state.nodes.keys().copied().collect::<Vec<_>>(), [70]);
        assert_eq!(q.state.nodes[&70].key, B);
        assert_eq!(q.remove(B, 70).map(|v| v.0), Some(4));
        assert!(q.state.queues.is_empty() && q.state.nodes.is_empty() && q.values.is_empty());
    }

    #[test]
    fn wait_queue_masked_defaults_without_value_default_and_rejects_invalid_operations() {
        struct NoDefault(u8);
        let mut q: WaitQueue<NoDefault> = WaitQueue::default();
        assert!(!q.insert_masked(A, 0, 1, NoDefault(1)));
        assert!(!q.insert_masked(A, -1, 1, NoDefault(2)));
        assert!(!q.insert_masked(A, 5, 0, NoDefault(3)));
        assert_eq!(
            (
                q.len(A),
                q.is_empty(),
                q.state.queues.len(),
                q.state.nodes.len(),
                q.values.len()
            ),
            (0, true, 0, 0, 0)
        );
        assert!(q.insert_masked(A, 5, 1, NoDefault(4)));
        assert!(!q.insert_masked(A, 5, 2, NoDefault(5)));
        assert!(!q.insert_masked(B, 5, 2, NoDefault(6)));
        assert_eq!(q.len(A), 1);
        assert_eq!(q.len(B), 0);
        assert!(!q.state.queues.contains_key(&B));
        assert_eq!(q.state.queues.len(), 1);
        assert_eq!(q.state.nodes.len(), 1);
        assert_eq!(q.values.len(), 1);
        let node = &q.state.nodes[&5];
        assert_eq!(
            (node.key, node.mask, node.owner_only, node.lane.is_none()),
            (A, 1, false, true)
        );
        assert_eq!(q.state.queues[&A].owner_only, 0);
        assert!(q.remove(A, 0).is_none());
        assert!(q.remove(A, -5).is_none());
        assert!(q.remove(B, 5).is_none());
        assert!(q.remove(A, 6).is_none());
        assert_eq!(
            (
                q.len(A),
                q.state.queues.len(),
                q.state.nodes.len(),
                q.values.len()
            ),
            (1, 1, 1, 1)
        );
        assert_eq!(q.remove(A, 5).map(|v| v.0), Some(4));
        assert!(q.state.queues.is_empty() && q.state.nodes.is_empty() && q.values.is_empty());
        assert!(q.is_empty());

        let mut full: WaitQueue<u8> = WaitQueue::default();
        full.state.queues.insert(
            A,
            Queue {
                count: i32::MAX,
                ..Queue::default()
            },
        );
        assert!(!full.insert_masked(A, 1, 1, 7));
        assert_eq!(full.len(A), i32::MAX as usize);
        assert!(full.values.is_empty() && full.state.nodes.is_empty());
    }

    #[test]
    fn wait_queue_masked_isolates_full_address_owner_and_operations() {
        let mut q: WaitQueue<u8> = WaitQueue::default();
        let low = Key::private(1, 0x20);
        let high = Key::private(1, 0x1_0000_0020);
        assert_eq!((high.page, high.offset), (1u64 << 32, 0x20));
        assert_eq!(low.offset, high.offset);
        assert_eq!(low.page as u32, high.page as u32);
        assert!(q.insert_masked(low, 10, 1, 10));
        assert!(q.insert_masked(high, 20, 2, 20));
        assert!(q.insert_masked(B, 30, 4, 30));
        assert_eq!((q.len(low), q.len(high), q.len(B)), (1, 1, 1));
        assert!(!q.insert_masked(B, 10, 8, 40));
        assert_eq!(q.values.len(), 3);
        assert_eq!(q.remove(B, 10), None);
        assert_eq!(q.remove(high, 10), None);
        assert_eq!((q.len(low), q.len(B)), (1, 1));
        assert_eq!(q.wake(B, 1, 1), Vec::new());
        assert_eq!(q.wake(low, 4, 1), Vec::new());
        assert_eq!(q.wake(A, 1, 1), Vec::new());
        assert_eq!((q.len(low), q.len(high), q.len(B)), (1, 1, 1));
        assert_eq!(q.wake(low, 1, 1), vec![(10, 10)]);
        assert_eq!((q.len(low), q.len(high), q.len(B)), (0, 1, 1));
        assert_eq!(q.wake(high, 2, 1), vec![(20, 20)]);
        assert_eq!((q.len(high), q.len(B)), (0, 1));
        assert_eq!(q.wake(B, 4, 1), vec![(30, 30)]);
        assert!(q.is_empty() && q.state.queues.is_empty() && q.state.nodes.is_empty());
    }

    #[test]
    fn wait_queue_masked_wake_oldest_match_skips_nonmatching_and_allows_cancel() {
        let mut q: WaitQueue<u8> = WaitQueue::default();
        for (operation, mask, value) in [
            (30, 0b001, 1),
            (10, 0b010, 2),
            (20, 0b011, 3),
            (50, 0b110, 4),
            (40, 0b010, 5),
        ] {
            assert!(q.insert_masked(A, operation, mask, value));
        }
        assert_eq!(q.wake(A, 0b010, 1), vec![(10, 2)]);
        assert_eq!(q.len(A), 4);
        assert_eq!(q.remove(A, 30), Some(1));
        assert_eq!(q.remove(A, 50), Some(4));
        assert_eq!(q.remove(A, 30), None);
        assert_eq!(q.remove(A, 50), None);
        assert_eq!(q.len(A), 2);
        assert_eq!(q.wake(A, 0b010, i32::MAX), vec![(20, 3), (40, 5)]);
        assert_eq!(q.len(A), 0);
        assert!(!q.state.queues.contains_key(&A));
        assert!(q.is_empty() && q.state.queues.is_empty() && q.state.nodes.is_empty());
    }

    #[test]
    fn wait_queue_masked_epoch_advances_only_on_valid_positive_wake() {
        let mut q: WaitQueue<u8> = WaitQueue::default();
        let initial = q.epoch();
        assert!(q.wake(A, 0, 1).is_empty());
        assert!(q.wake(A, 1, 0).is_empty());
        assert!(q.wake(A, 1, -3).is_empty());
        assert_eq!(q.epoch(), initial);
        assert!(q.wake(A, 1, 1).is_empty());
        let after_empty = q.epoch();
        assert_ne!(after_empty, initial);
        assert!(q.wake(A, 1, i32::MAX).is_empty());
        let after_huge_empty = q.epoch();
        assert_ne!(after_huge_empty, after_empty);
        assert!(q.insert_masked(A, 9, 1, 9));
        assert_eq!(q.wake(A, 2, 1), Vec::new());
        let after_no_match = q.epoch();
        assert_ne!(after_no_match, after_huge_empty);
        assert_eq!(q.len(A), 1);
        assert_eq!(q.wake(A, 1, 1), vec![(9, 9)]);
        assert_ne!(q.epoch(), after_no_match);
        assert!(q.is_empty() && q.state.queues.is_empty() && q.state.nodes.is_empty());
    }

    #[test]
    fn pi_queue_flags_and_iteration_remain_intact() {
        let mut q: PiQueue<u8> = PiQueue::default();
        assert!(q.insert(A, 12, 1));
        let node = &q.state.nodes[&12];
        assert_eq!(
            (node.key, node.mask, node.owner_only, node.lane.is_none()),
            (A, u32::MAX, true, true)
        );
        assert_eq!(q.state.queues[&A].owner_only, 1);
        assert_eq!(q.state.queues[&A].count, 1);
        assert_eq!(
            q.iter(A).map(|(op, v)| (op, *v)).collect::<Vec<_>>(),
            [(12, 1)]
        );
        assert_eq!(
            q.highest(A, |v| Some(*v as i32)).map(|(op, _)| op),
            Some(12)
        );
        assert_eq!(q.len(A), 1);
        assert!(!q.is_empty());
        assert_eq!(q.remove(A, 12), Some(1));
        assert!(q.is_empty() && q.state.queues.is_empty() && q.state.nodes.is_empty());
    }

    fn insert_masked_three(q: &mut WaitQueue<u8>) {
        for (operation, value) in [(10, 1), (20, 2), (30, 3)] {
            assert!(q.insert_masked(A, operation, 1, value));
        }
    }

    #[test]
    fn wait_queue_requeue_preserves_masks_order_values_and_target_prefix() {
        #[derive(Debug, PartialEq)]
        struct NoDefault(u8);
        let mut q: WaitQueue<NoDefault> = WaitQueue::default();
        for (operation, mask, value) in [(10, 1, 10), (20, 2, 20), (30, 4, 30), (40, 8, 40)] {
            assert!(q.insert_masked(A, operation, mask, NoDefault(value)));
        }
        assert!(q.insert_masked(B, 5, 16, NoDefault(50)));
        let epoch = q.epoch();
        let batch = q.requeue(A, B, 1, 2).unwrap();
        assert_eq!(batch.woken, [(10, NoDefault(10))]);
        assert_eq!(batch.moved, 2);
        assert_eq!(q.epoch(), epoch.wrapping_add(1));
        assert_eq!(q.state.iter(A).collect::<Vec<_>>(), [40]);
        assert_eq!(q.state.iter(B).collect::<Vec<_>>(), [5, 20, 30]);
        assert_eq!(q.state.nodes[&20].key, B);
        assert_eq!(q.state.nodes[&20].mask, 2);
        assert_eq!(q.state.nodes[&30].key, B);
        assert_eq!(q.state.nodes[&30].mask, 4);
        assert_eq!(q.state.nodes[&40].key, A);
        assert_eq!(q.state.nodes[&40].mask, 8);
        assert_eq!(q.state.nodes[&5].mask, 16);
        assert_eq!(q.values.len(), 4);
        assert!(!q.values.contains_key(&10));
        assert_eq!(q.values[&20], NoDefault(20));
        assert_eq!(q.values[&40], NoDefault(40));
        assert_eq!(q.wake(B, 4, 1), [(30, NoDefault(30))]);
        assert_eq!(q.state.iter(B).collect::<Vec<_>>(), [5, 20]);
    }

    #[test]
    fn wait_queue_requeue_repeats_moves_and_remove_operation_uses_current_key() {
        let mut q: WaitQueue<u16> = WaitQueue::default();
        assert!(q.insert_masked(A, 10, 1, 100));
        assert!(q.insert_masked(A, 20, 2, 200));
        assert!(q.insert_masked(A, 30, 4, 300));
        let first = q.requeue(A, B, 0, 2).unwrap();
        assert_eq!((first.woken.len(), first.moved), (0, 2));
        assert_eq!(q.state.iter(B).collect::<Vec<_>>(), [10, 20]);
        assert_eq!(q.state.iter(A).collect::<Vec<_>>(), [30]);
        assert_eq!(q.remove_operation(10), Some(100));
        assert_eq!(q.remove_operation(10), None);
        let second = q.requeue(B, A, 0, 1).unwrap();
        assert_eq!((second.woken.len(), second.moved), (0, 1));
        assert_eq!(q.state.iter(A).collect::<Vec<_>>(), [30, 20]);
        assert_eq!(q.state.iter(B).count(), 0);
        assert!(!q.state.queues.contains_key(&B));
        assert_eq!(q.remove_operation(20), Some(200));
        assert_eq!(q.remove_operation(30), Some(300));
        assert_eq!(
            (
                q.remove_operation(0),
                q.remove_operation(-1),
                q.remove_operation(999)
            ),
            (None, None, None)
        );
        assert!(
            q.state.queues.is_empty()
                && q.state.nodes.is_empty()
                && q.values.is_empty()
                && q.is_empty()
        );
    }

    #[test]
    fn wait_queue_requeue_rejects_negative_counts_before_mutation() {
        let mut q: WaitQueue<u8> = WaitQueue::default();
        assert!(q.insert_masked(A, 10, 1, 7));
        let epoch = q.epoch();
        for (source, target, wake, moves) in [
            (A, B, -1, 1),
            (A, B, 1, -1),
            (A, B, i32::MIN, i32::MIN),
            (A, A, -1, 0),
            (A, A, 0, -1),
        ] {
            assert!(q.requeue(source, target, wake, moves).is_none());
        }
        assert_eq!(q.epoch(), epoch);
        assert_eq!(q.state.iter(A).collect::<Vec<_>>(), [10]);
        assert_eq!(q.values.len(), 1);
        assert!(!q.state.queues.contains_key(&B));
    }

    #[test]
    fn wait_queue_requeue_same_key_wakes_only_and_move_only_is_inert() {
        let mut q: WaitQueue<u8> = WaitQueue::default();
        insert_masked_three(&mut q);
        let epoch = q.epoch();
        let inert = q.requeue(A, A, 0, 5).unwrap();
        assert!(inert.woken.is_empty());
        assert_eq!(inert.moved, 0);
        assert_eq!(q.epoch(), epoch);
        assert_eq!(q.state.iter(A).collect::<Vec<_>>(), [10, 20, 30]);
        let batch = q.requeue(A, A, 1, 5).unwrap();
        assert_eq!(batch.woken, vec![(10, 1)]);
        assert_eq!(batch.moved, 0);
        assert_eq!(q.epoch(), epoch.wrapping_add(1));
        assert_eq!(q.state.iter(A).collect::<Vec<_>>(), [20, 30]);
        assert_eq!(q.len(A), 2);
        assert_eq!(q.state.queues.len(), 1);
    }

    #[test]
    fn wait_queue_requeue_respects_i32_max_limits() {
        let mut q: WaitQueue<u8> = WaitQueue::default();
        insert_masked_three(&mut q);
        let batch = q.requeue(A, B, i32::MAX, i32::MAX).unwrap();
        assert_eq!(batch.woken, [(10, 1), (20, 2), (30, 3)]);
        assert_eq!(batch.moved, 0);
        assert!(q.state.queues.is_empty() && q.state.nodes.is_empty() && q.values.is_empty());
        insert_masked_three(&mut q);
        let batch = q.requeue(A, B, 0, i32::MAX).unwrap();
        assert!(batch.woken.is_empty());
        assert_eq!(batch.moved, 3);
        assert_eq!(q.state.iter(B).collect::<Vec<_>>(), [10, 20, 30]);
        assert!(!q.state.queues.contains_key(&A));
        assert_eq!(q.values.len(), 3);
    }

    #[test]
    fn wait_queue_requeue_rejects_capacity_overflow_before_any_mutation() {
        let mut q: WaitQueue<u8> = WaitQueue::default();
        insert_masked_three(&mut q);
        q.state.queues.insert(
            B,
            Queue {
                count: i32::MAX,
                ..Queue::default()
            },
        );
        let epoch = q.epoch();
        assert!(q.requeue(A, B, 1, 1).is_none());
        assert_eq!(q.epoch(), epoch);
        assert_eq!(q.state.iter(A).collect::<Vec<_>>(), [10, 20, 30]);
        assert_eq!(
            (q.len(A), q.len(B), q.values.len()),
            (3, i32::MAX as usize, 3)
        );
        q.state.queues.get_mut(&B).unwrap().count = i32::MAX - 1;
        let batch = q.requeue(A, B, 1, 1).unwrap();
        assert_eq!(batch.woken, [(10, 1)]);
        assert_eq!(batch.moved, 1);
        assert_eq!(q.epoch(), epoch.wrapping_add(1));
        assert_eq!(q.state.queues[&B].count, i32::MAX);
        assert_eq!(q.state.iter(B).collect::<Vec<_>>(), [20]);
        assert_eq!(q.state.iter(A).collect::<Vec<_>>(), [30]);
        assert_eq!(q.values.len(), 2);
        let epoch = q.epoch();
        let batch = q.requeue(A, B, 1, 1).unwrap();
        assert_eq!(batch.woken, [(30, 3)]);
        assert_eq!(batch.moved, 0);
        assert_eq!(q.epoch(), epoch.wrapping_add(1));
        assert_eq!(q.state.iter(B).collect::<Vec<_>>(), [20]);
        assert!(!q.state.queues.contains_key(&A));
        assert_eq!(q.values.len(), 1);
    }

    #[test]
    fn wait_queue_requeue_invalidates_epoch_once_for_positive_activity_only() {
        let mut q: WaitQueue<u8> = WaitQueue::default();
        let initial = q.epoch();
        for (source, target, wake, moves) in [(A, B, 0, 0), (A, A, 0, 5), (A, A, 0, 0)] {
            let batch = q.requeue(source, target, wake, moves).unwrap();
            assert!(batch.woken.is_empty());
            assert_eq!(batch.moved, 0);
        }
        assert_eq!(q.epoch(), initial);
        let cases = [(A, B, 0, 1), (A, B, 1, 0), (A, A, 1, 5), (A, B, 1, 1)];
        for (index, (source, target, wake, moves)) in cases.into_iter().enumerate() {
            let batch = q.requeue(source, target, wake, moves).unwrap();
            assert!(batch.woken.is_empty());
            assert_eq!(batch.moved, 0);
            assert_eq!(q.epoch(), initial.wrapping_add(index as u64 + 1));
        }
        assert!(q.state.queues.is_empty() && q.state.nodes.is_empty() && q.values.is_empty());
    }

    #[test]
    fn select_mixed_wake_and_move_preserves_owner_only_across_states() {
        let mut source = State::default();
        let mut target = State::default();
        source.enqueue(A, 10, 1, false);
        source.enqueue(A, 20, 2, true);
        source.enqueue(A, 30, 4, false);
        let mut ids = [0; 3];
        let batch = source.select(Some(&mut target), request(A, B, 1, 1, 2), &mut ids);
        assert_eq!(ids, [10, 20, 30]);
        assert_eq!(
            (
                batch.first,
                batch.second,
                batch.drained,
                batch.target_created
            ),
            (1, 2, 1, 1)
        );
        assert_eq!((source.epoch, target.epoch), (1, 1));
        assert!(source.queues.is_empty() && source.nodes.is_empty());
        assert_eq!(target.iter(B).collect::<Vec<_>>(), [20, 30]);
        assert_eq!(target.nodes[&20].key, B);
        assert_eq!(target.nodes[&20].mask, 2);
        assert!(target.nodes[&20].owner_only);
        assert_eq!(target.nodes[&30].key, B);
        assert_eq!(target.nodes[&30].mask, 4);
        assert!(!target.nodes[&30].owner_only);
        assert_eq!(
            (target.queues[&B].count, target.queues[&B].owner_only),
            (2, 1)
        );
        assert_eq!(target.remove(B, 20), Some(false));
        assert_eq!(target.remove(B, 30), Some(true));
        assert!(target.queues.is_empty() && target.nodes.is_empty());
    }

    fn encode_wake_op(transform: u32, comparison: u32, arg: i32, cmp: i32, shift: bool) -> u32 {
        (u32::from(shift) << 31)
            | ((transform & 7) << 28)
            | ((comparison & 15) << 24)
            | (((arg as u32) & 0x0fff) << 12)
            | ((cmp as u32) & 0x0fff)
    }

    fn check_wake_op(encoded: u32, old: u32, expected: u32, expected_wake: bool) {
        let mut result = old;
        assert_eq!(
            fk_futex_wake_op(encoded, old, &mut result),
            i32::from(expected_wake)
        );
        assert_eq!(result, expected);
        let word = AtomicU32::new(old);
        let op = WakeOp::decode(encoded).expect("valid encoding");
        assert_eq!(op.apply_atomic(&word), expected_wake);
        assert_eq!(word.load(Ordering::SeqCst), expected);
    }

    #[test]
    fn wake_op_transform_table_matches_ffi_and_atomic() {
        // (transform opcode, old, signed arg, expected word)
        let cases = [
            (0u32, 0x1234_5678u32, -5i32, 0xffff_fffb_u32),
            (0, 0, -2048, 0xffff_f800),
            (1, i32::MAX as u32, 1, i32::MIN as u32),
            (1, u32::MAX, -1, u32::MAX - 1),
            (2, 0x1234_5000, 0x0f0, 0x1234_50f0),
            (2, 0x10, -2048, 0xffff_f810),
            (3, u32::MAX, 0x0f0, 0xffff_ff0f),
            (3, u32::MAX, -1, 0),
            (4, 0xaaaa_aaaa, 0x555, 0xaaaa_afff),
            (4, 0x0000_ffff, -1, 0xffff_0000),
        ];
        for (transform, old, arg, expected) in cases {
            let encoded = encode_wake_op(transform, 0, arg, 0, false);
            check_wake_op(encoded, old, expected, old as i32 == 0);
        }
    }

    #[test]
    fn wake_op_comparisons_use_signed_old_word() {
        // (comparison, old as i32, cmp, expected wake). SET arg 0 makes the new word 0.
        let cases = [
            (0u32, 5i32, 5i32, true),
            (0, 5, 6, false),
            (0, -5, -5, true),
            (0, 2047, 2047, true),
            (0, -2048, -2048, true),
            (0, -2048, 2047, false),
            (1, 5, 6, true),
            (1, -5, -5, false),
            (1, -2048, 2047, true),
            (1, 2047, -2048, true),
            (2, -5, 5, true),
            (2, 5, -5, false),
            (2, 5, 5, false),
            (2, -2048, 2047, true),
            (2, 2047, -2048, false),
            (3, 5, 5, true),
            (3, -5, -5, true),
            (3, 5, 4, false),
            (3, -2048, -2047, true),
            (4, 5, -5, true),
            (4, 5, 5, false),
            (4, -5, -5, false),
            (4, 2047, -2048, true),
            (4, -2048, 2047, false),
            (5, 5, 5, true),
            (5, -5, -5, true),
            (5, -5, 5, false),
            (5, 2047, 2047, true),
            (5, -2048, -2047, false),
        ];
        for (comparison, old_signed, cmp, expected_wake) in cases {
            let encoded = encode_wake_op(0, comparison, 0, cmp, false);
            check_wake_op(encoded, old_signed as u32, 0, expected_wake);
        }

        // The comparison sees the pre-update word, never the transformed one.
        check_wake_op(encode_wake_op(0, 0, 1, 1, false), 5, 1, false);
        check_wake_op(encode_wake_op(0, 0, 5, 1, false), 1, 5, true);
        check_wake_op(
            encode_wake_op(1, 2, 1, 0, false),
            i32::MAX as u32,
            i32::MIN as u32,
            false,
        );
        check_wake_op(
            encode_wake_op(1, 4, 1, 0, false),
            i32::MAX as u32,
            i32::MIN as u32,
            true,
        );
    }

    #[test]
    fn wake_op_shift_words_match_ffi_and_atomic() {
        // (transform, shift operand, expected word for old 7)
        let cases = [
            (0u32, 0i32, 1u32),
            (0, 1, 2),
            (0, 30, 0x4000_0000),
            (0, 31, 0x8000_0000),
            (1, 31, 0x8000_0007),
            (2, 31, 0x8000_0007),
            (3, 31, 0x0000_0007),
            (4, 31, 0x8000_0007),
        ];
        for (transform, shift, expected) in cases {
            let encoded = encode_wake_op(transform, 0, shift, 7, true);
            check_wake_op(encoded, 7, expected, true);
        }
    }

    #[test]
    fn wake_op_invalid_encodings_leave_ffi_word_untouched() {
        let old = 0xa5a5_5a5a;
        let mut invalid = Vec::new();
        for &transform in &[5u32, 6, 7] {
            invalid.push(encode_wake_op(transform, 0, 1, 1, false));
            invalid.push(encode_wake_op(transform, 3, 1, 1, true));
        }
        for &comparison in &[6u32, 7, 15] {
            invalid.push(encode_wake_op(2, comparison, 1, 1, false));
        }
        for &transform in &[0u32, 1, 2, 3, 4] {
            for &arg in &[32i32, -1, -2048] {
                invalid.push(encode_wake_op(transform, 0, arg, 1, true));
            }
        }
        for encoded in invalid {
            assert!(WakeOp::decode(encoded).is_none());
            let mut result = 0xdead_beef;
            assert_eq!(fk_futex_wake_op(encoded, old, &mut result), -1);
            assert_eq!(result, old);
        }
    }

    fn queue_items(q: &WaitQueue<u8>, key: Key) -> Vec<(i64, u8)> {
        q.state
            .iter(key)
            .map(|ticket| (ticket as i64, q.values[&ticket]))
            .collect()
    }

    #[test]
    fn wake_pair_wakes_source_then_target_ignoring_masks() {
        let mut q: WaitQueue<u8> = WaitQueue::default();
        for (operation, mask, value) in [(10, 0b001, 10), (20, 0b010, 20), (30, 0b100, 30)] {
            assert!(q.insert_masked(A, operation, mask, value));
        }
        for (operation, mask, value) in [(40, 0b1000, 40), (50, 0b0010, 50)] {
            assert!(q.insert_masked(B, operation, mask, value));
        }
        let epoch = q.epoch();
        assert_eq!(q.wake_pair(A, B, 2, 1), vec![(10, 10), (20, 20), (40, 40)]);
        assert_eq!(q.epoch(), epoch.wrapping_add(1));
        assert_eq!(queue_items(&q, A), vec![(30, 30)]);
        assert_eq!(queue_items(&q, B), vec![(50, 50)]);
        assert_eq!(q.wake_pair(A, B, 5, 5), vec![(30, 30), (50, 50)]);
        assert_eq!(q.epoch(), epoch.wrapping_add(2));
        assert!(q.is_empty() && q.state.queues.is_empty() && q.state.nodes.is_empty());
    }

    #[test]
    fn wake_pair_same_key_wakes_consecutive_remaining_entries() {
        let mut q: WaitQueue<u8> = WaitQueue::default();
        for (operation, mask, value) in [
            (10, 0b001, 10),
            (20, 0b100, 20),
            (30, 0b010, 30),
            (40, 0b1000, 40),
            (50, 0b0001, 50),
        ] {
            assert!(q.insert_masked(A, operation, mask, value));
        }
        let epoch = q.epoch();
        assert_eq!(q.wake_pair(A, A, 2, 1), vec![(10, 10), (20, 20), (30, 30)]);
        assert_eq!(q.epoch(), epoch.wrapping_add(1));
        assert_eq!(queue_items(&q, A), vec![(40, 40), (50, 50)]);
        assert_eq!(q.wake_pair(A, A, 1, 5), vec![(40, 40), (50, 50)]);
        assert_eq!(q.epoch(), epoch.wrapping_add(2));
        assert!(q.is_empty() && q.state.queues.is_empty() && q.state.nodes.is_empty());
    }

    #[test]
    fn wake_pair_after_moves_uses_actual_remaining_entries() {
        let mut q: WaitQueue<u8> = WaitQueue::default();
        assert!(q.insert_masked(A, 10, 1, 10));
        assert!(q.insert_masked(A, 20, 2, 20));
        assert!(q.insert_masked(A, 30, 4, 30));
        assert!(q.insert_masked(B, 40, 8, 40));
        let batch = q.requeue(A, B, 0, 2).unwrap();
        assert_eq!((batch.woken.len(), batch.moved), (0, 2));
        assert_eq!(queue_items(&q, A), vec![(30, 30)]);
        assert_eq!(queue_items(&q, B), vec![(40, 40), (10, 10), (20, 20)]);
        let epoch = q.epoch();
        assert_eq!(q.wake_pair(A, B, 1, 2), vec![(30, 30), (40, 40), (10, 10)]);
        assert_eq!(q.epoch(), epoch.wrapping_add(1));
        assert_eq!(queue_items(&q, B), vec![(20, 20)]);
        assert_eq!(q.wake_pair(B, A, 5, 5), vec![(20, 20)]);
        assert!(q.is_empty() && q.state.queues.is_empty() && q.state.nodes.is_empty());
    }

    #[test]
    fn wake_pair_count_bounds_negative_pair_inert_and_epoch_once() {
        let mut q: WaitQueue<u8> = WaitQueue::default();
        let initial = q.epoch();
        assert!(q.wake_pair(A, B, 0, 0).is_empty());
        assert_eq!(q.epoch(), initial.wrapping_add(1));
        assert!(q.wake_pair(A, B, i32::MAX, i32::MAX).is_empty());
        assert_eq!(q.epoch(), initial.wrapping_add(2));

        assert!(q.insert_masked(A, 10, 1, 10));
        assert!(q.insert_masked(A, 20, 2, 20));
        assert!(q.insert_masked(B, 30, 4, 30));
        assert!(q.insert_masked(B, 40, 8, 40));
        for (first, second) in [
            (-1, 1),
            (1, -1),
            (0, -1),
            (-1, 0),
            (i32::MIN, i32::MAX),
            (i32::MAX, i32::MIN),
            (-1, -1),
            (i32::MIN, i32::MIN),
        ] {
            let epoch = q.epoch();
            assert!(q.wake_pair(A, B, first, second).is_empty());
            assert_eq!(q.epoch(), epoch);
            assert_eq!(queue_items(&q, A), vec![(10, 10), (20, 20)]);
            assert_eq!(queue_items(&q, B), vec![(30, 30), (40, 40)]);
        }

        let epoch = q.epoch();
        assert!(q.wake_pair(A, B, 0, 0).is_empty());
        assert_eq!(q.epoch(), epoch.wrapping_add(1));
        assert_eq!(queue_items(&q, A), vec![(10, 10), (20, 20)]);
        assert_eq!(queue_items(&q, B), vec![(30, 30), (40, 40)]);

        assert_eq!(q.wake_pair(A, B, 0, 1), vec![(30, 30)]);
        assert_eq!(q.epoch(), epoch.wrapping_add(2));
        assert_eq!(queue_items(&q, A), vec![(10, 10), (20, 20)]);
        assert_eq!(queue_items(&q, B), vec![(40, 40)]);

        let epoch = q.epoch();
        assert_eq!(
            q.wake_pair(A, B, i32::MAX, 1),
            vec![(10, 10), (20, 20), (40, 40)]
        );
        assert_eq!(q.epoch(), epoch.wrapping_add(1));
        assert!(q.is_empty() && q.state.queues.is_empty() && q.state.nodes.is_empty());
    }
}
