//! Millisecond deadline wheel. Registration, advancement and checkpointing have
//! one scheduler owner. Cancellation may race these, so the lock is released
//! before the scheduler dispatches a callback (which can itself edit the wheel).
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
        let timer = self.nodes.get_mut(&id).unwrap();
        let expires = timer.deadline.max(self.tick);
        let delta = expires.abs_diff(self.tick);
        let level = SHIFTS
            .partition_point(|&n| (1u64 << n) <= delta)
            .saturating_sub(1);
        timer.next = std::mem::replace(&mut self.heads[slot(level, expires)], id);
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
        while self.tick < target {
            if let Some(id) = self.firing {
                if id == 0 {
                    self.firing = None;
                    self.tick += 1;
                    continue;
                }
                self.firing = Some(self.nodes.remove(&id).unwrap().next);
                self.cache = None;
                // Canceled IDs must also be retired by the callback registry.
                return id;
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
        0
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
        let mut count = 0;
        for &head in &self.heads {
            let begin = count;
            let mut id = head;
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
}
