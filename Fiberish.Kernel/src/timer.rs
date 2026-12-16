//! Millisecond deadline wheel. Registration, advancement and checkpointing have
//! one scheduler owner. Cancellation may race these, so the lock is released
//! before the scheduler dispatches a callback (which can itself edit the wheel).
use std::collections::hash_map::Entry;
use std::collections::HashMap;
use std::sync::Mutex;

type Id = u64;
const SHIFTS: [u32; 5] = [0, 8, 14, 20, 26];
const SLOTS: usize = 256 + 4 * 64;

fn slot(level: usize, tick: i64) -> usize {
    if level == 0 {
        tick as usize & 255
    } else {
        256 + (level - 1) * 64 + ((tick >> SHIFTS[level]) as usize & 63)
    }
}

struct Timer {
    deadline: i64,
    next: Id,
    canceled: bool,
}

#[derive(Clone, Copy, Default)]
struct Deadlines {
    live: Option<i64>,
    canceled: Option<i64>,
}

struct Wheel {
    tick: i64,
    heads: [Id; SLOTS],
    nodes: HashMap<Id, Timer>,
    // Some(0) means the final callback of this tick has not returned yet.
    firing: Option<Id>,
    cache: Option<Deadlines>,
}

impl Wheel {
    fn new(tick: i64) -> Self {
        Self {
            tick,
            heads: [0; SLOTS],
            nodes: HashMap::new(),
            firing: None,
            cache: None,
        }
    }

    fn link(&mut self, id: Id) {
        // A callback or racing reschedule can run after the current tick's
        // bucket was detached. Place such a timer into the next tick instead
        // of an already-drained slot that would wait for a 256-tick wrap.
        let base = if self.firing.is_some() {
            self.tick.saturating_add(1)
        } else {
            self.tick
        };
        let expires = self.nodes[&id].deadline.max(base);
        let delta = expires.abs_diff(self.tick);
        let level = SHIFTS
            .partition_point(|&n| (1u64 << n) <= delta)
            .saturating_sub(1);
        let head = std::mem::replace(&mut self.heads[slot(level, expires)], id);
        self.nodes.get_mut(&id).unwrap().next = head;
    }

    fn schedule(&mut self, id: Id, deadline: i64, canceled: bool) {
        self.cache = None;
        self.nodes.insert(
            id,
            Timer {
                deadline,
                next: 0,
                canceled,
            },
        );
        self.link(id);
    }

    fn cascade(&mut self) {
        // Take each entire chain before relinking: deadlines more than one
        // 32-bit wheel rotation away can be placed back into the same slot.
        for level in 1..SHIFTS.len() {
            let index = slot(level, self.tick);
            let mut id = std::mem::take(&mut self.heads[index]);
            while id != 0 {
                let next = self.nodes[&id].next;
                self.link(id);
                id = next;
            }
            if index & 63 != 0 {
                break;
            }
        }
    }

    fn advance(&mut self, target: i64) -> Id {
        self.advance_record(target).map_or(0, |(id, _)| id)
    }

    fn advance_record(&mut self, target: i64) -> Option<(Id, i64)> {
        while self.tick < target {
            if let Some(id) = self.firing {
                if id == 0 {
                    self.firing = None;
                    self.tick += 1;
                    continue;
                }
                let timer = self.nodes.remove(&id).unwrap();
                self.firing = Some(timer.next);
                self.cache = None;
                // Canceled IDs must also be retired by the callback registry.
                return Some((id, timer.deadline));
            }
            if self.nodes.is_empty() {
                self.tick = target;
                break;
            }
            let index = slot(0, self.tick);
            if index == 0 && self.tick != 0 {
                self.cascade();
            }
            // An empty run cannot contain a cascade until the next 256 boundary.
            let length = (256 - index).min(self.tick.abs_diff(target).min(256) as usize);
            if let Some(n) = self.heads[index..index + length]
                .iter()
                .position(|&id| id != 0)
            {
                self.tick += n as i64;
                self.firing = Some(std::mem::take(&mut self.heads[index + n]));
            } else {
                self.tick += length as i64;
            }
        }
        None
    }

    fn fast_forward(&mut self, target: i64, detached: &mut Vec<(Id, i64)>) {
        let old = std::mem::take(&mut self.nodes);
        self.heads = [0; SLOTS];
        self.firing = None;
        self.cache = None;
        self.tick = target;
        self.nodes.reserve(old.len());
        for (id, timer) in old {
            if timer.deadline < target {
                detached.push((id, timer.deadline));
            } else {
                self.nodes.insert(id, timer);
                self.link(id);
            }
        }
    }

    fn deadlines(&mut self) -> Deadlines {
        *self.cache.get_or_insert_with(|| {
            let mut result = Deadlines::default();
            for timer in self.nodes.values() {
                let min = if timer.canceled {
                    &mut result.canceled
                } else {
                    &mut result.live
                };
                *min = Some(min.unwrap_or(i64::MAX).min(timer.deadline));
            }
            result
        })
    }

    fn unlink(&mut self, id: Id) -> Option<Timer> {
        if !self.nodes.contains_key(&id) {
            return None;
        }
        // A timer whose tick was detached into `firing` is still registered
        // until advance returns it. Remove and reschedule must see that chain.
        if let Some(mut current) = self.firing {
            if current == id {
                let next = self.nodes[&id].next;
                self.firing = Some(next);
                let timer = self.nodes.remove(&id).unwrap();
                self.cache = None;
                return Some(timer);
            }
            while current != 0 {
                let next = self.nodes[&current].next;
                if next == id {
                    let after = self.nodes[&id].next;
                    self.nodes.get_mut(&current).unwrap().next = after;
                    let timer = self.nodes.remove(&id).unwrap();
                    self.cache = None;
                    return Some(timer);
                }
                current = next;
            }
        }
        for head in &mut self.heads {
            let mut current = *head;
            let mut prev = 0;
            while current != 0 {
                if current == id {
                    let timer = self.nodes.remove(&id).unwrap();
                    if prev == 0 {
                        *head = timer.next;
                    } else {
                        self.nodes.get_mut(&prev).unwrap().next = timer.next;
                    }
                    self.cache = None;
                    return Some(timer);
                }
                prev = current;
                current = self.nodes[&current].next;
            }
        }
        None
    }

    fn capture(&self, output: &mut [Id]) -> usize {
        let firing_slot = self
            .firing
            .filter(|&id| id != 0)
            .map(|_| slot(0, self.tick));
        let mut count = 0;
        for (index, &head) in self.heads.iter().enumerate() {
            let begin = count;
            // While a tick is firing its bucket is detached into `firing`.
            let mut id = if firing_slot == Some(index) {
                self.firing.unwrap()
            } else {
                head
            };
            while id != 0 {
                let timer = &self.nodes[&id];
                if !timer.canceled {
                    output[count] = id;
                    count += 1;
                }
                id = timer.next;
            }
            // The restore path inserts at the head of each bucket.
            output[begin..count].reverse();
        }
        count
    }
}

// The caller owns this inside its single coordinator mutex; there is no
// internal lock. With a fresh watermark of 0, deadlines in 1..=i64::MAX are
// encoded as deadline - 1 so Wheel::advance(now) expires them inclusively at
// now >= deadline. Every public method leaves the wheel fully settled at
// `self.now` with no firing chain in progress, so callers never observe a
// partial chain. Wheel is the only timer store; values holds only generic
// operation metadata.
pub(crate) struct DeadlineQueue<T> {
    now: i64,
    wheel: Option<Box<Wheel>>,
    values: HashMap<Id, T>,
}

const FAST_FORWARD_MS: i64 = 1 << 16;

impl<T> Default for DeadlineQueue<T> {
    fn default() -> Self {
        Self {
            now: 0,
            wheel: None,
            values: HashMap::new(),
        }
    }
}

impl<T> DeadlineQueue<T> {
    pub(crate) fn insert(&mut self, operation: i64, deadline: i64, value: T) -> bool {
        if operation <= 0 || deadline <= self.now {
            return false;
        }
        let id = operation as Id;
        match self.values.entry(id) {
            Entry::Occupied(_) => false,
            Entry::Vacant(entry) => {
                let encoded = deadline - 1;
                let wheel = self
                    .wheel
                    .get_or_insert_with(|| Box::new(Wheel::new(self.now)));
                let cache = wheel.cache;
                let was_empty = wheel.nodes.is_empty();
                wheel.schedule(id, encoded, false);
                wheel.cache = match cache {
                    Some(mut cache) => {
                        cache.live = Some(cache.live.map_or(encoded, |live| live.min(encoded)));
                        Some(cache)
                    }
                    None if was_empty => Some(Deadlines {
                        live: Some(encoded),
                        canceled: None,
                    }),
                    None => None,
                };
                entry.insert(value);
                true
            }
        }
    }

    pub(crate) fn remove(&mut self, operation: i64) -> Option<T> {
        if operation <= 0 {
            return None;
        }
        let id = operation as Id;
        let value = self.values.remove(&id)?;
        let wheel = self.wheel.as_mut().expect("deadline wheel");
        let cache = wheel.cache;
        let removed = wheel.unlink(id).expect("deadline timer");
        if let Some(cache) = cache {
            if cache
                .live
                .is_some_and(|minimum| minimum != removed.deadline)
            {
                wheel.cache = Some(cache);
            }
        }
        Some(value)
    }

    pub(crate) fn next_deadline(&mut self) -> Option<i64> {
        self.wheel
            .as_mut()?
            .deadlines()
            .live
            .map(|encoded| encoded + 1)
    }

    pub(crate) fn now(&self) -> i64 {
        self.now
    }

    pub(crate) fn advance(&mut self, now: i64) -> Vec<(i64, T)> {
        if now <= self.now {
            return Vec::new();
        }
        let Some(wheel) = self.wheel.as_mut() else {
            self.now = now;
            return Vec::new();
        };
        self.now = now;
        if wheel.nodes.is_empty() {
            wheel.tick = now;
            return Vec::new();
        }
        let mut detached: Vec<(Id, i64)> = Vec::new();
        if now - wheel.tick > FAST_FORWARD_MS {
            wheel.fast_forward(now, &mut detached);
        } else {
            while let Some(record) = wheel.advance_record(now) {
                detached.push(record);
            }
        }
        debug_assert_eq!(wheel.tick, now);
        if detached.is_empty() {
            return Vec::new();
        }
        detached.sort_unstable_by_key(|&(id, encoded)| (encoded, id));
        detached
            .into_iter()
            .map(|(id, _)| {
                let value = self.values.remove(&id).expect("deadline value");
                (id as i64, value)
            })
            .collect()
    }
}

pub struct Timers(Mutex<Wheel>);

#[no_mangle]
pub extern "C" fn fk_timer_new(start: i64) -> *mut Timers {
    Box::into_raw(Box::new(Timers(Mutex::new(Wheel::new(start)))))
}

/// # Safety
/// The scheduler SafeHandle releases its own allocation exactly once.
#[no_mangle]
pub unsafe extern "C" fn fk_timer_free(timers: *mut Timers) {
    unsafe { drop(Box::from_raw(timers)) };
}

#[no_mangle]
pub extern "C" fn fk_timer_add(timers: &Timers, id: Id, deadline: i64) {
    timers.0.lock().unwrap().schedule(id, deadline, false);
}

#[no_mangle]
pub extern "C" fn fk_timer_cancel(timers: &Timers, id: Id, canceled: i32) {
    let mut w = timers.0.lock().unwrap();
    if let Some(node) = w.nodes.get_mut(&id) {
        node.canceled = canceled != 0;
        w.cache = None;
    }
}

#[no_mangle]
pub extern "C" fn fk_timer_remove(timers: &Timers, id: Id) -> i32 {
    timers.0.lock().unwrap().unlink(id).is_some() as i32
}

#[no_mangle]
pub extern "C" fn fk_timer_reschedule(timers: &Timers, id: Id, deadline: i64) {
    let mut w = timers.0.lock().unwrap();
    if let Some(node) = w.unlink(id) {
        w.schedule(id, deadline, node.canceled);
    }
}

#[no_mangle]
pub extern "C" fn fk_timer_advance(timers: &Timers, target: i64, tick: &mut i64) -> Id {
    let mut w = timers.0.lock().unwrap();
    let id = w.advance(target);
    *tick = w.tick;
    id
}

#[no_mangle]
pub extern "C" fn fk_timer_deadline(timers: &Timers, idle: i32, deadline: &mut i64) -> i32 {
    let next = timers.0.lock().unwrap().deadlines();
    if let Some(tick) = next.live.or(if idle != 0 { next.canceled } else { None }) {
        *deadline = tick;
        1
    } else {
        0
    }
}

#[no_mangle]
pub extern "C" fn fk_timer_near(timers: &Timers) -> i32 {
    let mut w = timers.0.lock().unwrap();
    w.deadlines()
        .live
        .is_some_and(|d| d <= w.tick.saturating_add(2)) as i32
}

/// # Safety
/// The scheduler supplies an exclusive output buffer with at least capacity
/// aligned, writable entries. No managed references are retained.
#[no_mangle]
pub unsafe extern "C" fn fk_timer_capture(timers: &Timers, out: *mut Id, capacity: usize) -> i32 {
    let w = timers.0.lock().unwrap();
    if w.nodes.is_empty() {
        return 0;
    }
    if out.is_null() || capacity < w.nodes.len() {
        return -1;
    }
    let ids = unsafe { std::slice::from_raw_parts_mut(out, capacity) };
    w.capture(ids) as i32
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn cascade_order_and_checkpoint() {
        let mut w = Wheel::new(0);
        w.schedule(1, 300, false);
        w.schedule(2, 300, false);
        w.schedule(3, 300, true);
        let mut capture = [0; 3];
        assert_eq!(w.capture(&mut capture), 2);
        assert_eq!(capture, [1, 2, 0]);
        assert_eq!(w.advance(300), 0);
        assert_eq!(w.capture(&mut capture), 2);
        assert_eq!(capture, [2, 1, 0]);
        assert_eq!(w.advance(301), 1);
        assert_eq!(w.tick, 300);
        assert_eq!(w.advance(301), 2);
        assert_eq!(w.advance(301), 3);
        assert_eq!(w.advance(301), 0);
        assert!(w.nodes.is_empty());
    }

    #[test]
    fn deadline_cache_and_cancel() {
        let t = Timers(Mutex::new(Wheel::new(i64::MAX - 1)));
        fk_timer_add(&t, 1, i64::MAX);
        assert_eq!(fk_timer_near(&t), 1);
        fk_timer_cancel(&t, 1, 1);
        assert_eq!(fk_timer_near(&t), 0);
        let mut tick = 0;
        assert_eq!(fk_timer_deadline(&t, 0, &mut tick), 0);
        assert_eq!(fk_timer_deadline(&t, 1, &mut tick), 1);
        assert_eq!(tick, i64::MAX);
        assert_eq!(fk_timer_remove(&t, 1), 1);
        assert_eq!(fk_timer_deadline(&t, 1, &mut tick), 0);
    }

    #[test]
    fn reschedule_and_remove_from_the_firing_chain() {
        let t = Timers(Mutex::new(Wheel::new(0)));
        fk_timer_add(&t, 1, 7);
        fk_timer_add(&t, 2, 7);
        let mut tick = 0;
        assert_eq!(fk_timer_advance(&t, 8, &mut tick), 2);
        assert_eq!(tick, 7);
        fk_timer_reschedule(&t, 1, 10);
        assert_eq!(fk_timer_advance(&t, 8, &mut tick), 0);
        assert_eq!(tick, 8);
        assert_eq!(fk_timer_deadline(&t, 0, &mut tick), 1);
        assert_eq!(tick, 10);
        assert_eq!(fk_timer_advance(&t, 11, &mut tick), 1);
        assert_eq!(tick, 10);

        fk_timer_add(&t, 3, 20);
        fk_timer_add(&t, 4, 20);
        assert_eq!(fk_timer_advance(&t, 21, &mut tick), 4);
        assert_eq!(tick, 20);
        assert_eq!(fk_timer_remove(&t, 3), 1);
        assert_eq!(fk_timer_remove(&t, 3), 0);
        assert_eq!(fk_timer_advance(&t, 21, &mut tick), 0);
        assert_eq!(tick, 21);
        assert_eq!(fk_timer_deadline(&t, 1, &mut tick), 0);
    }

    #[test]
    fn scheduling_during_a_firing_tick_targets_the_next_tick() {
        let mut w = Wheel::new(0);
        w.schedule(1, 5, false);
        assert_eq!(w.advance(6), 1);
        assert_eq!(w.tick, 5);
        w.schedule(2, 5, false);
        assert_eq!(w.advance(7), 2);
        assert_eq!(w.tick, 6);
        assert_eq!(w.advance(7), 0);
        assert_eq!(w.tick, 7);
    }

    #[test]
    fn capture_during_firing_preserves_logical_order_and_restore() {
        let mut w = Wheel::new(0);
        w.schedule(1, 5, false);
        w.schedule(2, 5, false);
        w.schedule(3, 6, false);
        w.schedule(4, 5, true);
        assert_eq!(w.advance(7), 4);
        assert_eq!(w.tick, 5);
        let mut ids = [0; 4];
        assert_eq!(w.capture(&mut ids), 3);
        assert_eq!(&ids[..3], [1, 2, 3]);

        let mut restored = Wheel::new(w.tick);
        for (new_id, deadline) in [(10, 5), (11, 5), (12, 6)] {
            restored.schedule(new_id, deadline, false);
        }
        let mut original_ids = Vec::new();
        loop {
            let id = w.advance(7);
            if id == 0 {
                break;
            }
            original_ids.push(id);
        }
        let mut restored_fired = Vec::new();
        loop {
            let id = restored.advance(7);
            if id == 0 {
                break;
            }
            restored_fired.push(match id {
                10 => 1,
                11 => 2,
                12 => 3,
                _ => panic!("unexpected id"),
            });
        }
        assert_eq!(original_ids, [2, 1, 3]);
        assert_eq!(restored_fired, original_ids);
    }

    #[derive(Debug, PartialEq, Eq)]
    struct Metadata(i32);

    #[test]
    fn queue_accepts_non_default_values_and_rejects_invalid_or_duplicate() {
        let mut q = DeadlineQueue::<Metadata>::default();
        assert_eq!(q.now(), 0);
        assert_eq!(q.next_deadline(), None);
        assert!(!q.insert(0, 10, Metadata(0)));
        assert!(!q.insert(-1, 10, Metadata(1)));
        assert!(!q.insert(1, 0, Metadata(2)));
        assert!(!q.insert(1, -5, Metadata(3)));
        assert_eq!(q.next_deadline(), None);
        assert!(q.insert(7, 10, Metadata(7)));
        assert!(!q.insert(7, 11, Metadata(70)));
        assert_eq!(q.next_deadline(), Some(10));
        assert!(q.insert(8, 20, Metadata(80)));
        assert_eq!(q.remove(7), Some(Metadata(7)));
        assert_eq!(q.remove(7), None);
        assert_eq!(q.remove(0), None);
        assert_eq!(q.next_deadline(), Some(20));
        assert!(q.insert(7, 11, Metadata(70)));
        assert_eq!(q.next_deadline(), Some(11));
        assert_eq!(q.advance(11), vec![(7, Metadata(70))]);
        assert_eq!(q.now(), 11);
        assert!(!q.insert(9, 11, Metadata(90)));
        assert!(!q.insert(9, 5, Metadata(91)));
        assert!(q.insert(9, 12, Metadata(92)));
        assert_eq!(q.next_deadline(), Some(12));
        assert_eq!(q.advance(20), vec![(9, Metadata(92)), (8, Metadata(80))]);
        assert_eq!(q.next_deadline(), None);
    }

    #[test]
    fn cache_tracks_minimum_and_empty_wheel_is_reused() {
        let mut q = DeadlineQueue::default();
        assert!(q.insert(1, 100, "a"));
        let wheel = q.wheel.as_ref().expect("lazy wheel");
        assert_eq!(
            wheel.cache.expect("first insert initializes cache").live,
            Some(99)
        );
        assert_eq!(q.next_deadline(), Some(100));
        assert!(q.insert(2, 200, "b"));
        assert_eq!(
            q.wheel
                .as_ref()
                .expect("wheel")
                .cache
                .expect("later enrollment keeps cache")
                .live,
            Some(99)
        );
        assert_eq!(q.next_deadline(), Some(100));
        assert!(q.insert(3, 50, "c"));
        assert_eq!(
            q.wheel
                .as_ref()
                .expect("wheel")
                .cache
                .expect("earlier enrollment updates cache")
                .live,
            Some(49)
        );
        assert_eq!(q.next_deadline(), Some(50));
        assert_eq!(q.remove(2), Some("b"));
        assert_eq!(
            q.wheel
                .as_ref()
                .expect("wheel")
                .cache
                .expect("non-minimum removal keeps cache")
                .live,
            Some(49)
        );
        assert_eq!(q.remove(3), Some("c"));
        assert!(q.wheel.as_ref().expect("wheel").cache.is_none());
        assert_eq!(q.next_deadline(), Some(100));

        let pointer = q.wheel.as_ref().expect("wheel").as_ref() as *const Wheel;
        assert_eq!(q.advance(100), vec![(1, "a")]);
        assert!(q.wheel.is_some());
        assert_eq!(q.next_deadline(), None);
        assert_eq!(q.advance(1_000_000_000), Vec::new());
        assert_eq!(q.now(), 1_000_000_000);
        assert_eq!(
            q.wheel.as_ref().expect("wheel").as_ref() as *const Wheel,
            pointer
        );
        assert!(q.insert(4, 1_000_000_001, "d"));
        assert_eq!(
            q.wheel.as_ref().expect("wheel").as_ref() as *const Wheel,
            pointer
        );
        assert_eq!(q.next_deadline(), Some(1_000_000_001));
        assert_eq!(q.advance(1_000_000_001), vec![(4, "d")]);
        assert!(q.wheel.is_some());
        assert!(q.insert(5, 2_000_000_000, "e"));
        assert_eq!(q.remove(5), Some("e"));
        assert_eq!(
            q.wheel.as_ref().expect("wheel").as_ref() as *const Wheel,
            pointer
        );
    }

    #[test]
    fn removal_unlinks_and_updates_next_deadline() {
        let mut q = DeadlineQueue::default();
        assert!(q.insert(1, 10, "a"));
        assert!(q.insert(2, 20, "b"));
        assert!(q.insert(3, 30, "c"));
        assert_eq!(q.next_deadline(), Some(10));
        assert_eq!(q.remove(1), Some("a"));
        assert_eq!(q.next_deadline(), Some(20));
        assert_eq!(q.remove(3), Some("c"));
        assert_eq!(q.next_deadline(), Some(20));
        assert_eq!(q.advance(20), vec![(2, "b")]);
        assert_eq!(q.next_deadline(), None);
        assert_eq!(q.advance(100), Vec::new());
        assert_eq!(q.now(), 100);
    }

    #[test]
    fn advance_is_monotonic_inclusive_and_idempotent() {
        let mut q = DeadlineQueue::default();
        assert!(q.insert(1, 5, "due"));
        assert!(q.insert(2, 6, "later"));
        assert_eq!(q.advance(0), Vec::new());
        assert_eq!(q.now(), 0);
        assert_eq!(q.advance(4), Vec::new());
        assert_eq!(q.now(), 4);
        assert_eq!(q.next_deadline(), Some(5));
        assert_eq!(q.advance(4), Vec::new());
        assert_eq!(q.now(), 4);
        assert_eq!(q.advance(2), Vec::new());
        assert_eq!(q.now(), 4);
        assert_eq!(q.advance(5), vec![(1, "due")]);
        assert_eq!(q.now(), 5);
        assert_eq!(q.advance(5), Vec::new());
        assert_eq!(q.advance(5), Vec::new());
        assert_eq!(q.next_deadline(), Some(6));
        assert_eq!(q.advance(6), vec![(2, "later")]);
        assert_eq!(q.next_deadline(), None);
    }

    #[test]
    fn crossed_boundaries_sort_equal_deadlines_by_operation() {
        for deadline in [257, 16_385, 16_500] {
            let mut q = DeadlineQueue::default();
            for operation in [50, 30, 10, 40, 20] {
                assert!(q.insert(operation, deadline, operation));
            }
            assert_eq!(q.next_deadline(), Some(deadline));
            let expected: Vec<_> = [10, 20, 30, 40, 50]
                .into_iter()
                .map(|operation| (operation, operation))
                .collect();
            assert_eq!(q.advance(deadline), expected);
            assert_eq!(q.now(), deadline);
        }
    }

    #[test]
    fn huge_jumps_fast_forward_populated_wheel() {
        let mut q = DeadlineQueue::default();
        assert!(q.insert(4, i64::MAX, 4));
        assert!(q.insert(3, i64::MAX - 1, 3));
        assert!(q.insert(2, 1_000_000, 2));
        assert!(q.insert(1, 5, 1));
        assert_eq!(q.advance(10), vec![(1, 1)]);
        assert_eq!(q.next_deadline(), Some(1_000_000));
        let half = i64::MAX / 2;
        assert_eq!(q.advance(half), vec![(2, 2)]);
        assert_eq!(q.now(), half);
        assert_eq!(q.next_deadline(), Some(i64::MAX - 1));
        assert_eq!(q.advance(i64::MAX - 2), Vec::new());
        assert_eq!(q.next_deadline(), Some(i64::MAX - 1));
        assert_eq!(q.advance(i64::MAX - 1), vec![(3, 3)]);
        assert_eq!(q.next_deadline(), Some(i64::MAX));
        assert_eq!(q.advance(i64::MAX), vec![(4, 4)]);
        assert_eq!(q.next_deadline(), None);
        assert_eq!(q.now(), i64::MAX);

        let mut once = DeadlineQueue::default();
        assert!(once.insert(5, i64::MAX, 5));
        assert!(once.insert(3, i64::MAX, 3));
        assert!(once.insert(4, i64::MAX - 1, 4));
        assert_eq!(once.advance(i64::MAX), vec![(4, 4), (3, 3), (5, 5)]);
        assert_eq!(once.now(), i64::MAX);
        assert_eq!(once.next_deadline(), None);
        assert!(!once.insert(1, i64::MAX, 1));
    }

    #[test]
    fn matches_reference_model_across_mixed_operations() {
        use std::collections::BTreeMap;

        let mut queue = DeadlineQueue::<i64>::default();
        let mut model = BTreeMap::<(i64, i64), i64>::new();
        let mut ops = HashMap::<i64, i64>::new();
        let mut watermark = 0i64;
        let mut state = 0x1234_5678_9abc_def0u64;
        let mut rnd = || {
            state = state
                .wrapping_mul(6364136223846793005)
                .wrapping_add(1442695040888963407);
            state >> 33
        };
        for step in 0..2000 {
            let operation = if rnd() % 40 == 0 {
                (rnd() % 5) as i64 - 2
            } else {
                (rnd() % 32) as i64 + 1
            };
            match rnd() % 10 {
                0..=4 => {
                    let deadline = match rnd() % 8 {
                        0 => watermark.saturating_add(1 + (rnd() % 5) as i64),
                        1 => watermark.saturating_add(1 + (rnd() % 300) as i64),
                        2 => watermark.saturating_add(1 + (rnd() % 20_000) as i64),
                        3 => watermark.saturating_add(1 + (rnd() % 90_000) as i64),
                        4 => (rnd() % 50) as i64 - 10,
                        5 => watermark.max(0) - (rnd() % 10) as i64,
                        6 => i64::MAX - (rnd() % 3) as i64,
                        _ => i64::MAX,
                    };
                    let accepted = operation > 0
                        && deadline > 0
                        && deadline > watermark
                        && !ops.contains_key(&operation);
                    assert_eq!(queue.insert(operation, deadline, step), accepted);
                    if accepted {
                        ops.insert(operation, deadline);
                        model.insert((deadline, operation), step);
                    }
                }
                5..=6 => {
                    let removed = ops
                        .remove(&operation)
                        .and_then(|deadline| model.remove(&(deadline, operation)));
                    assert_eq!(queue.remove(operation), removed);
                }
                _ => {
                    let now = if rnd() % 23 == 0 {
                        watermark.saturating_add((1i64 << 44) + (rnd() % 1_000_000) as i64)
                    } else if rnd() % 7 == 0 {
                        watermark.saturating_sub((rnd() % 100) as i64)
                    } else {
                        watermark.saturating_add((rnd() % 70_000) as i64)
                    };
                    let mut expected = Vec::new();
                    if now > watermark {
                        watermark = now;
                        let due: Vec<_> = model
                            .keys()
                            .take_while(|&&(deadline, _)| deadline <= now)
                            .copied()
                            .collect();
                        for key in due {
                            let value = model.remove(&key).unwrap();
                            ops.remove(&key.1);
                            expected.push((key.1, value));
                        }
                    }
                    assert_eq!(queue.advance(now), expected);
                }
            }
            assert_eq!(queue.now(), watermark);
            assert_eq!(
                queue.next_deadline(),
                model.keys().next().map(|&(deadline, _)| deadline),
                "step {step}"
            );
        }
    }
}
