//! Counter descriptors. Rust owns all mutable counter/deadline state. The host
//! owns the clock source, scheduler, registrations and serializes callback
//! installation with cancellation; callbacks never cross this ABI.
use std::sync::Mutex;

const IN: i16 = 1;
const OUT: i16 = 4;
const EAGAIN: i32 = -11;
const EINVAL: i32 = -22;
const EPIPE: i32 = -32;
const LIMIT: u64 = u64::MAX - 1;

struct Counter {
    value: u64,
    semaphore: bool,
    closed: bool,
}
type Event = Mutex<Counter>;

#[no_mangle]
extern "C" fn fk_event_new(value: u64, semaphore: i32) -> *mut Event {
    Box::into_raw(Box::new(Mutex::new(Counter {
        value,
        semaphore: semaphore != 0,
        closed: false,
    })))
}

#[no_mangle]
unsafe extern "C" fn fk_event_free(ptr: *mut Event) {
    drop(Box::from_raw(ptr));
}

#[no_mangle]
extern "C" fn fk_event_close(event: &Event) -> i32 {
    let mut c = event.lock().unwrap();
    c.value = 0;
    (!std::mem::replace(&mut c.closed, true)) as i32
}

#[no_mangle]
extern "C" fn fk_event_snapshot(event: &Event, value: &mut u64) -> i32 {
    let c = event.lock().unwrap();
    *value = c.value;
    if c.closed {
        -1
    } else {
        c.semaphore as i32
    }
}

// Negative sentinel carries close to the wait-registration layer.
#[no_mangle]
extern "C" fn fk_event_poll(event: &Event) -> i16 {
    let c = event.lock().unwrap();
    if c.closed {
        return -1;
    }
    let mut flags = 0;
    if c.value > 0 {
        flags |= IN;
    }
    if c.value < LIMIT {
        flags |= OUT;
    }
    flags
}

#[no_mangle]
extern "C" fn fk_event_read(event: &Event, value: &mut u64) -> i32 {
    let mut c = event.lock().unwrap();
    if c.closed {
        return 0;
    }
    if c.value == 0 {
        return EAGAIN;
    }
    *value = if c.semaphore { 1 } else { c.value };
    c.value -= *value;
    8
}

#[no_mangle]
extern "C" fn fk_event_write(event: &Event, add: u64) -> i32 {
    if add == u64::MAX {
        return EINVAL;
    }
    let mut c = event.lock().unwrap();
    if c.closed {
        return EPIPE;
    }
    if add > LIMIT.saturating_sub(c.value) {
        return EAGAIN;
    }
    c.value += add;
    8
}

#[repr(C)]
#[derive(Default, Clone, Copy)]
struct Timer {
    generation: i64,
    interval: i64,
    deadline: i64,
    absolute: i64,
    expirations: u64,
    owner: i32,
    cancel_on_set: i32,
}
type TimerFd = Mutex<Timer>;

#[no_mangle]
extern "C" fn fk_timerfd_new() -> *mut TimerFd {
    Box::into_raw(Box::new(TimerFd::default()))
}

#[no_mangle]
unsafe extern "C" fn fk_timerfd_free(ptr: *mut TimerFd) {
    drop(Box::from_raw(ptr));
}

#[no_mangle]
extern "C" fn fk_timerfd_snapshot(timer: &TimerFd, out: &mut Timer) {
    *out = *timer.lock().unwrap();
}

#[no_mangle]
extern "C" fn fk_timerfd_restore(timer: &TimerFd, snapshot: &Timer) {
    *timer.lock().unwrap() = *snapshot;
}

#[no_mangle]
extern "C" fn fk_timerfd_set(
    timer: &TimerFd,
    interval: i64,
    value: i64,
    absolute_now: i64,
    now: i64,
    owner: i32,
    cancel: i32,
    generation: &mut i64,
) -> i64 {
    let mut t = timer.lock().unwrap();
    t.generation = t.generation.wrapping_add(1);
    *generation = t.generation;
    t.interval = interval;
    t.owner = owner;
    t.cancel_on_set = cancel;
    // Fiberish checkpoint semantics retain unread expirations on rearm.
    t.absolute = if absolute_now >= 0 { value.max(0) } else { 0 };
    if value <= 0 {
        t.deadline = 0;
        return -1;
    }
    let delay = value.saturating_sub(absolute_now.max(0)).max(0);
    t.deadline = now.saturating_add(delay);
    delay
}

#[no_mangle]
extern "C" fn fk_timerfd_retire(timer: &TimerFd) {
    let mut t = timer.lock().unwrap();
    t.generation = t.generation.wrapping_add(1);
    t.interval = 0;
    t.deadline = 0;
    t.absolute = 0;
    t.cancel_on_set = 0;
}

// -2: stale callback, -1: delivered once, >=0: schedule next in N ticks.
#[no_mangle]
extern "C" fn fk_timerfd_fire(timer: &TimerFd, generation: i64, now: i64) -> i64 {
    let mut t = timer.lock().unwrap();
    if t.generation != generation {
        return -2;
    }
    t.expirations = t.expirations.saturating_add(1);
    if t.interval <= 0 {
        t.deadline = 0;
        t.absolute = 0;
        return -1;
    }
    // Anchor periodic deadlines to their original phase, not callback time.
    t.deadline = t.deadline.saturating_add(t.interval);
    if t.absolute != 0 {
        t.absolute = t.absolute.saturating_add(t.interval);
    }
    t.deadline.saturating_sub(now).max(0)
}

#[no_mangle]
extern "C" fn fk_timerfd_read(timer: &TimerFd) -> u64 {
    std::mem::take(&mut timer.lock().unwrap().expirations)
}

#[no_mangle]
extern "C" fn fk_timerfd_poll(timer: &TimerFd) -> i16 {
    if timer.lock().unwrap().expirations > 0 {
        IN
    } else {
        0
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn counter_backpressure_close_and_invalid_write() {
        let c = Mutex::new(Counter {
            value: LIMIT,
            semaphore: false,
            closed: false,
        });
        assert_eq!(fk_event_poll(&c), IN);
        assert_eq!(fk_event_write(&c, 1), EAGAIN);
        assert_eq!(fk_event_write(&c, u64::MAX), EINVAL);
        let mut value = 0;
        assert_eq!(fk_event_read(&c, &mut value), 8);
        assert_eq!(value, LIMIT);
        assert_eq!(fk_event_poll(&c), OUT);
        assert_eq!(fk_event_close(&c), 1);
        assert_eq!(fk_event_close(&c), 0);
        assert_eq!(fk_event_read(&c, &mut value), 0);
        assert_eq!(fk_event_write(&c, 1), EPIPE);
    }

    #[test]
    fn concurrent_semaphore_decrements_are_not_lost() {
        let c = Mutex::new(Counter {
            value: 4000,
            semaphore: true,
            closed: false,
        });
        std::thread::scope(|scope| {
            for _ in 0..4 {
                scope.spawn(|| {
                    let mut v = 0;
                    for _ in 0..1000 {
                        assert_eq!(fk_event_read(&c, &mut v), 8);
                        assert_eq!(v, 1);
                    }
                });
            }
        });
        assert_eq!(fk_event_read(&c, &mut 0), EAGAIN);
    }

    #[test]
    fn periodic_timer_keeps_phase_and_ignores_retired_generations() {
        let t = TimerFd::default();
        let mut gen = 0;
        assert_eq!(fk_timerfd_set(&t, 10, 150, 100, 80, 4, 0, &mut gen), 50);
        assert_eq!(fk_timerfd_fire(&t, gen, 131), 9);
        assert_eq!(fk_timerfd_poll(&t), IN);
        assert_eq!(fk_timerfd_fire(&t, gen, 153), 0);
        assert_eq!(t.lock().unwrap().absolute, 170);
        assert_eq!(fk_timerfd_read(&t), 2);
        assert_eq!(fk_timerfd_poll(&t), 0);
        fk_timerfd_retire(&t);
        assert_eq!(fk_timerfd_fire(&t, gen, 200), -2);
        assert_eq!(fk_timerfd_read(&t), 0);
    }
}
