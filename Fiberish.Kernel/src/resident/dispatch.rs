//! Native-only local futex dispatch. Kept separate from the shared worker
//! state machine so Browser never compiles the futex table or lane queues.
use crate::futex::Table;

/// # Safety
/// The callback and context must be valid for the duration of this call.
#[no_mangle]
pub unsafe extern "C" fn fk_worker_dispatch(
    table: &Table,
    cpu: u32,
    limit: u32,
    callback: unsafe extern "C" fn(usize, i32) -> i32,
    context: usize,
) -> u32 {
    let mut count = 0;
    while count < limit {
        let slot = crate::lanes::take(table, cpu);
        if slot < 0 {
            break;
        }
        count += 1;
        if unsafe { callback(context, slot) } == 0 {
            break;
        }
    }
    count
}

#[cfg(test)]
mod tests {
    use super::*;

    #[repr(C)]
    struct TestRoute {
        ticket: u64,
        allowed: u64,
        preferred: i32,
        rank: i32,
    }

    unsafe extern "C" fn collect(context: usize, slot: i32) -> i32 {
        let slots = unsafe { &mut *(context as *mut Vec<i32>) };
        slots.push(slot);
        (slots.len() < 2) as i32
    }

    #[test]
    fn dispatch_respects_budget_stop_and_stealing() {
        let table = Table::default();
        let routes: Vec<_> = (1..=3)
            .map(|ticket| TestRoute {
                ticket,
                allowed: 3,
                preferred: 0,
                rank: 0,
            })
            .collect();
        assert_eq!(
            unsafe {
                crate::lanes::fk_lanes_begin(&table, routes.as_ptr().cast(), routes.len(), 2)
            },
            1
        );
        let lanes = table.lanes.get().unwrap();
        for ticket in 1..=3 {
            lanes.publish(ticket);
        }
        let mut slots = Vec::new();
        let context = &mut slots as *mut Vec<i32> as usize;
        assert_eq!(
            unsafe { fk_worker_dispatch(&table, 1, 0, collect, context) },
            0
        );
        assert_eq!(
            unsafe { fk_worker_dispatch(&table, 1, 1, collect, context) },
            1
        );
        assert_eq!(
            unsafe { fk_worker_dispatch(&table, 1, 10, collect, context) },
            1
        );
        assert_eq!(slots, [0, 1]);
        slots.clear();
        let context = &mut slots as *mut Vec<i32> as usize;
        assert_eq!(
            unsafe { fk_worker_dispatch(&table, 0, 10, collect, context) },
            1
        );
        assert_eq!(slots, [2]);
        crate::lanes::fk_lanes_end(&table);
    }
}
