//! Per-scheduler PID/TID directory. The CLR holds strong references in the
//! returned slots, never inside Rust. The caller serializes slot changes with
//! managed publication. A numeric ID does not authorize retaining a slot.
use std::collections::HashMap;
#[derive(Default)]
pub struct Registry {
    slots: HashMap<i32, i32>,
    vacant: Vec<i32>,
    last_id: i32,
}
#[no_mangle]
pub extern "C" fn fk_registry_new() -> *mut Registry {
    Box::into_raw(Box::default())
}
#[no_mangle]
pub unsafe extern "C" fn fk_registry_drop(ptr: *mut Registry) {
    drop(Box::from_raw(ptr));
}
#[no_mangle]
pub extern "C" fn fk_registry_register(dir: &mut Registry, id: i32) -> i32 {
    if let Some(slot) = dir.slots.get(&id) {
        return *slot;
    }
    let index = dir.vacant.pop().unwrap_or(dir.slots.len() as i32);
    dir.slots.insert(id, index);
    index
}
#[no_mangle]
pub extern "C" fn fk_registry_remove(dir: &mut Registry, id: i32) -> i32 {
    let Some(slot) = dir.slots.remove(&id) else {
        return -1;
    };
    dir.vacant.push(slot);
    slot
}
#[no_mangle]
pub extern "C" fn fk_registry_lookup(dir: &Registry, id: i32) -> i32 {
    dir.slots.get(&id).copied().unwrap_or(-1)
}
#[no_mangle]
pub extern "C" fn fk_registry_allocate(dir: &mut Registry) -> i32 {
    dir.last_id = dir.last_id.wrapping_add(1);
    dir.last_id
}
#[no_mangle]
pub extern "C" fn fk_registry_restore(dir: &mut Registry, high: i32) {
    dir.last_id = high;
}
#[no_mangle]
pub extern "C" fn fk_registry_last(dir: &Registry) -> i32 {
    dir.last_id
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn sparse_ids_reuse_only_vacant_slots() {
        let mut r = Registry::default();
        assert_eq!(fk_registry_register(&mut r, 1), 0);
        assert_eq!(fk_registry_register(&mut r, i32::MAX), 1);
        assert_eq!(fk_registry_register(&mut r, 1), 0);
        assert_eq!(fk_registry_remove(&mut r, 1), 0);
        assert_eq!(fk_registry_register(&mut r, 42), 0);
        assert_eq!(fk_registry_lookup(&r, 1), -1);
        assert_eq!(fk_registry_lookup(&r, i32::MAX), 1);
        fk_registry_restore(&mut r, 42);
        assert_eq!(fk_registry_allocate(&mut r), 43);
    }
}
