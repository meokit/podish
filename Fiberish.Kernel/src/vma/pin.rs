//! Guest mlock accounting, page iteration and pin directory. Drivers supply
//! host pin handles. An operation publishes the VMA flags only after acquiring
//! every required pin, and returns newly acquired pages for rollback on error.
use super::*;
use std::collections::BTreeMap;

#[derive(Default)]
pub(super) struct Pins {
    slots: BTreeMap<u64, usize>,
    pages: Vec<u64>,
}
impl Pins {
    fn assign(&mut self, page: u64) -> usize {
        if let Some(&slot) = self.slots.get(&page) {
            return slot;
        }
        let slot = self.pages.len();
        self.slots.insert(page, slot);
        self.pages.push(page);
        slot
    }
    fn remove(&mut self, page: u64) -> Option<usize> {
        let slot = self.slots.remove(&page)?;
        self.pages.swap_remove(slot);
        if let Some(&moved) = self.pages.get(slot) {
            self.slots.insert(moved, slot);
        }
        Some(slot)
    }
}

#[no_mangle]
pub extern "C" fn fk_vm_pin_slot(index: &Index, page: u64, action: i32) -> i32 {
    let mut pins = index.pins.lock().unwrap();
    let slot = match action {
        0 => pins.slots.get(&page).copied(),
        1 => Some(pins.assign(page)),
        2 => pins.remove(page),
        _ => None,
    };
    slot.map_or(-1, |n| n as i32)
}
#[no_mangle]
pub extern "C" fn fk_vm_pin_first(index: &Index, start: u64, end: u64, page: &mut u64) -> i32 {
    if start >= end {
        return 0;
    }
    let pins = index.pins.lock().unwrap();
    if let Some((&p, _)) = pins.slots.range((start & !(PAGE - 1))..end).next() {
        *page = p;
        return 1;
    }
    0
}
#[no_mangle]
pub extern "C" fn fk_vm_pin_future(index: &Index, bit: u64, set: i32) -> i32 {
    let v = match set {
        1 => index.future.fetch_or(bit, Ordering::AcqRel),
        0 => index.future.fetch_and(!bit, Ordering::AcqRel),
        _ => index.future.load(Ordering::Acquire),
    };
    (v & bit != 0) as i32
}

#[no_mangle]
pub extern "C" fn fk_vm_bytes(index: &Index, start: u64, end: u64, kind: i32) -> i64 {
    let entries = index.entries.read().unwrap();
    let first = entries.partition_point(|v| v.end() <= start);
    let total = entries
        .iter()
        .skip(first)
        .take_while(|v| v.start() < end)
        .filter(|v| match kind {
            1 => v.field(FLAGS) & LOCKED != 0,
            2 => v.field(FLAGS) & LOCKED == 0,
            _ => true,
        })
        .fold(0u64, |n, v| {
            n.saturating_add(v.end().min(end).saturating_sub(v.start().max(start)))
        });
    total.min(i64::MAX as u64) as i64
}

#[repr(C)]
#[derive(Default, Copy, Clone)]
pub struct PageRequest {
    page: u64,
    slot: i32,
}
struct Span {
    slot: i32,
    start: u64,
    end: u64,
}
pub struct PinPlan {
    owner: Weak<AtomicU64>,
    generation: u64,
    spans: Vec<Span>,
    current: usize,
    page: u64,
    all: bool,
    on_fault: bool,
    future: bool,
    state: i32,
    acquired: Vec<u64>,
}
const FINISHED: i32 = 0;
const FAULT: i32 = 1;
const RESIDENT: i32 = 2;
const PIN: i32 = 3;
const ABORT: i32 = -12;
const RETRY: i32 = -11;

#[no_mangle]
pub extern "C" fn fk_vm_pin_begin(
    index: &Index,
    start: u64,
    end: u64,
    all: i32,
    on_fault: i32,
    future: i32,
) -> *mut PinPlan {
    let entries = index.entries.read().unwrap();
    let mut spans = Vec::new();
    for (n, area) in entries.iter().enumerate() {
        if area.start() >= end {
            break;
        }
        if area.end() <= start || all != 0 && area.field(PERMS) == 0 {
            continue;
        }
        spans.push(Span {
            slot: n as i32,
            start: area.start().max(start),
            end: area.end().min(end),
        });
    }
    let page = spans.first().map_or(0, |s| s.start);
    Box::into_raw(Box::new(PinPlan {
        owner: Arc::downgrade(&index.generation),
        generation: fk_vm_generation(index),
        spans,
        current: 0,
        page,
        all: all != 0,
        on_fault: on_fault != 0,
        future: future != 0,
        state: FINISHED,
        acquired: Vec::new(),
    }))
}

#[no_mangle]
pub unsafe extern "C" fn fk_vm_pin_drop(plan: *mut PinPlan) {
    drop(Box::from_raw(plan));
}

impl PinPlan {
    fn advance(&mut self, reply: i32) -> i32 {
        match self.state {
            FAULT if reply == 0 => return PIN,
            FAULT if !self.all || reply == 3 => return ABORT,
            RESIDENT if reply != 0 => return PIN,
            PIN if reply < 0 => return ABORT,
            PIN if reply > 0 => self.acquired.push(self.page),
            ABORT | RETRY => return self.state,
            _ => {}
        }
        if self.state != FINISHED {
            self.page = self.page.saturating_add(PAGE);
        }
        while let Some(span) = self.spans.get(self.current) {
            if self.page < span.end {
                return if self.on_fault { RESIDENT } else { FAULT };
            }
            self.current += 1;
            if let Some(next) = self.spans.get(self.current) {
                self.page = next.start;
            }
        }
        FINISHED
    }
}
#[no_mangle]
pub extern "C" fn fk_vm_pin_step(
    plan: &mut PinPlan,
    index: &Index,
    reply: i32,
    out: &mut PageRequest,
) -> i32 {
    plan.state = plan.advance(reply);
    if plan.state < 0 {
        return plan.state;
    }
    if !plan.owner.ptr_eq(&Arc::downgrade(&index.generation))
        || plan.generation != fk_vm_generation(index)
    {
        plan.state = RETRY;
        return RETRY;
    }
    if plan.state != FINISHED {
        *out = PageRequest {
            page: plan.page,
            slot: plan.spans[plan.current].slot,
        };
        return plan.state;
    }
    let entries = index.entries.read().unwrap();
    if plan.generation != fk_vm_generation(index) {
        return RETRY;
    }
    for span in &plan.spans {
        let area = &entries[span.slot as usize];
        area.metadata[FLAGS].fetch_or(LOCKED, Ordering::Release);
        area.metadata[LOCK_ON_FAULT].store(plan.on_fault as u64, Ordering::Release);
        area.changed_except(Some(&index.generation));
    }
    if !plan.spans.is_empty() {
        index.generation.fetch_add(1, Ordering::Release);
    }
    if plan.all {
        set_future(index, plan.future, plan.on_fault);
    }
    plan.acquired.clear();
    FINISHED
}
fn set_future(index: &Index, future: bool, on_fault: bool) {
    index.future.store(
        if future {
            1 | ((on_fault as u64) << 1)
        } else {
            0
        },
        Ordering::Release,
    );
}
#[no_mangle]
pub extern "C" fn fk_vm_pin_rollback(plan: &mut PinPlan, page: &mut u64) -> i32 {
    if let Some(p) = plan.acquired.pop() {
        *page = p;
        1
    } else {
        0
    }
}
#[no_mangle]
pub extern "C" fn fk_vm_pin_mode(index: &Index, unlock: i32, future: i32, on_fault: i32) {
    set_future(index, future != 0, on_fault != 0);
    if unlock == 0 {
        return;
    }
    let mut changed = false;
    for area in index.entries.read().unwrap().iter() {
        let flags = area.metadata[FLAGS].fetch_and(!LOCKED, Ordering::Release);
        let mode = area.metadata[LOCK_ON_FAULT].swap(0, Ordering::AcqRel);
        if flags & LOCKED != 0 || mode != 0 {
            changed = true;
            area.changed_except(Some(&index.generation));
        }
    }
    if changed {
        index.generation.fetch_add(1, Ordering::Release);
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn rollback_only_releases_new_pins_and_flags_are_deferred() {
        let index = Index::default();
        let area = Arc::new(Range::default());
        fk_area_set_end(&area, 3 * PAGE);
        fk_area_set(&area, PERMS as u32, READ);
        unsafe { fk_vm_put(&index, 0, Arc::as_ptr(&area), 0) };
        let mut plan = unsafe { Box::from_raw(fk_vm_pin_begin(&index, 0, 3 * PAGE, 0, 0, 0)) };
        let mut req = PageRequest::default();
        for (reply, expected) in [
            (0, FAULT),
            (0, PIN),
            (1, FAULT),
            (0, PIN),
            (0, FAULT),
            (3, ABORT),
        ] {
            assert_eq!(fk_vm_pin_step(&mut plan, &index, reply, &mut req), expected);
        }
        assert_eq!(plan.acquired, [0]);
        assert_eq!(fk_vm_bytes(&index, 0, 3 * PAGE, 1), 0);
        let mut plan = unsafe { Box::from_raw(fk_vm_pin_begin(&index, 0, 3 * PAGE, 1, 1, 1)) };
        for result in [RESIDENT, RESIDENT, RESIDENT, FINISHED] {
            assert_eq!(fk_vm_pin_step(&mut plan, &index, 0, &mut req), result);
        }
        assert_eq!(fk_vm_bytes(&index, 0, 3 * PAGE, 1), 3 * PAGE as i64);
        assert_eq!(fk_vm_pin_future(&index, 2, -1), 1);
        fk_vm_pin_mode(&index, 1, 0, 0);
        assert_eq!(fk_vm_bytes(&index, 0, PAGE, 2), PAGE as i64);
    }
    #[test]
    fn removal_reuses_the_last_host_slot() {
        let mut pins = Pins::default();
        assert_eq!(pins.assign(PAGE), 0);
        assert_eq!(pins.assign(3 * PAGE), 1);
        assert_eq!(pins.remove(PAGE), Some(0));
        assert_eq!(pins.assign(3 * PAGE), 0);
        assert_eq!(pins.pages.len(), 1);
    }
}

// mlock prefers private COW slots over file windows. A file window needs
// its driver's lock operation even when there is also an installed PTE.
#[no_mangle]
pub extern "C" fn fk_vm_pin_source(
    file: i32,
    private: usize,
    window: usize,
    shared: usize,
    installed: usize,
) -> i32 {
    if private != 0 {
        1
    } else if file != 0 && window != 0 {
        2
    } else if file != 0 && shared != 0 {
        3
    } else if installed != 0 {
        4
    } else if shared != 0 {
        3
    } else {
        0
    }
}

#[no_mangle]
pub extern "C" fn fk_vm_resident(
    file: i32,
    private: usize,
    shared: usize,
    installed: usize,
) -> i32 {
    i32::from(installed != 0 || private != 0 || (file != 0 && shared != 0))
}

#[cfg(test)]
mod selection {
    use super::*;
    #[test]
    fn windows_use_driver_locks_and_anonymous_shared_slots_need_a_translation() {
        assert_eq!(fk_vm_pin_source(1, 1, 2, 3, 4), 1);
        assert_eq!(fk_vm_pin_source(1, 0, 2, 3, 4), 2);
        assert_eq!(fk_vm_pin_source(1, 0, 0, 3, 4), 3);
        assert_eq!(fk_vm_pin_source(0, 0, 0, 3, 4), 4);
        assert_eq!(fk_vm_resident(0, 0, 3, 0), 0);
        assert_eq!(fk_vm_resident(1, 0, 3, 0), 1);
    }
}
