//! Address-space and anon-vma lifecycle and attachment index.
use std::collections::HashMap;
use std::sync::atomic::{AtomicI32, AtomicU64, Ordering};
use std::sync::Mutex;

static NEXT_ID: AtomicU64 = AtomicU64::new(1);
pub struct MemoryObject {
    id: u64,
    root: u64,
    origin: AtomicU64,
    refs: AtomicI32,
    attachments: Mutex<HashMap<u64, (usize, u32, u32)>>,
}
#[no_mangle]
pub extern "C" fn fk_mm_object_new() -> *mut MemoryObject {
    let id = NEXT_ID.fetch_add(1, Ordering::Relaxed);
    Box::into_raw(Box::new(MemoryObject {
        id,
        root: id,
        origin: AtomicU64::new(id),
        refs: AtomicI32::new(1),
        attachments: Mutex::new(HashMap::new()),
    }))
}
#[no_mangle]
pub unsafe extern "C" fn fk_mm_object_child(parent: *const MemoryObject) -> *mut MemoryObject {
    let Some(parent) = parent.as_ref() else {
        return fk_mm_object_new();
    };
    let id = NEXT_ID.fetch_add(1, Ordering::Relaxed);
    Box::into_raw(Box::new(MemoryObject {
        id,
        root: parent.root,
        origin: AtomicU64::new(id),
        refs: AtomicI32::new(1),
        attachments: Mutex::new(HashMap::new()),
    }))
}
#[no_mangle]
pub unsafe extern "C" fn fk_mm_object_fork_origin(
    child: *mut MemoryObject,
    parent: *const MemoryObject,
) {
    if let (Some(child), Some(parent)) = (child.as_ref(), parent.as_ref()) {
        child
            .origin
            .store(parent.origin.load(Ordering::Relaxed), Ordering::Relaxed);
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_mm_object_identity(object: *const MemoryObject, which: i32) -> u64 {
    object.as_ref().map_or(0, |o| match which {
        1 => o.root,
        2 => o.origin.load(Ordering::Relaxed),
        _ => o.id,
    })
}
#[no_mangle]
pub unsafe extern "C" fn fk_mm_object_drop(object: *mut MemoryObject) {
    if !object.is_null() {
        drop(Box::from_raw(object));
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_mm_object_addref(object: *mut MemoryObject) -> i32 {
    let Some(object) = object.as_ref() else {
        return 0;
    };
    let mut n = object.refs.load(Ordering::SeqCst);
    loop {
        if n <= 0 || n == i32::MAX {
            return 0;
        }
        match object
            .refs
            .compare_exchange_weak(n, n + 1, Ordering::SeqCst, Ordering::SeqCst)
        {
            Ok(_) => return 1,
            Err(actual) => n = actual,
        }
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_mm_object_release(object: *mut MemoryObject) -> i32 {
    let Some(object) = object.as_ref() else {
        return 0;
    };
    let mut n = object.refs.load(Ordering::SeqCst);
    loop {
        if n <= 0 {
            return 0;
        }
        match object
            .refs
            .compare_exchange_weak(n, n - 1, Ordering::SeqCst, Ordering::SeqCst)
        {
            Ok(_) => return (n == 1) as i32,
            Err(actual) => n = actual,
        }
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_mm_object_get(
    object: *mut MemoryObject,
    id: u64,
    index: *mut usize,
) -> i32 {
    let (Some(object), Some(index)) = (object.as_ref(), index.as_mut()) else {
        return 0;
    };
    match object.attachments.lock().unwrap().get(&id) {
        Some(value) => {
            *index = value.0;
            1
        }
        None => 0,
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_mm_object_set(object: *mut MemoryObject, id: u64, index: usize) {
    if let Some(object) = object.as_ref() {
        object.attachments.lock().unwrap().insert(id, (index, 0, 0));
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_mm_object_remove(
    object: *mut MemoryObject,
    id: u64,
    index: *mut usize,
) -> i32 {
    let (Some(object), Some(index)) = (object.as_ref(), index.as_mut()) else {
        return 0;
    };
    match object.attachments.lock().unwrap().remove(&id) {
        Some(value) => {
            *index = value.0;
            1
        }
        None => 0,
    }
}
/// Insert at the supplied managed-list length or return an existing slot.
#[no_mangle]
pub unsafe extern "C" fn fk_mm_object_attach(
    object: *mut MemoryObject,
    id: u64,
    count: usize,
    start: u32,
    end: u32,
    index: *mut usize,
) -> i32 {
    let (Some(object), Some(index)) = (object.as_ref(), index.as_mut()) else {
        return -1;
    };
    let mut entries = object.attachments.lock().unwrap();
    if let Some(existing) = entries.get_mut(&id) {
        *index = existing.0;
        1
    } else {
        entries.insert(id, (count, start, end));
        *index = count;
        0
    }
}
/// Remove the old slot and atomically move the last indexed attachment into
/// its place. If the host's last ID is stale, restore the removed entry.
#[no_mangle]
pub unsafe extern "C" fn fk_mm_object_detach(
    object: *mut MemoryObject,
    id: u64,
    last_id: u64,
    index: *mut usize,
) -> i32 {
    let (Some(object), Some(index)) = (object.as_ref(), index.as_mut()) else {
        return 0;
    };
    let mut entries = object.attachments.lock().unwrap();
    let Some(removed) = entries.remove(&id) else {
        return 0;
    };
    let expected_last = entries.len();
    if last_id == id {
        if removed.0 != expected_last {
            entries.insert(id, removed);
            return 0;
        }
    } else if entries
        .get(&last_id)
        .is_some_and(|last| last.0 == expected_last)
    {
        entries.get_mut(&last_id).unwrap().0 = removed.0;
    } else {
        entries.insert(id, removed);
        return 0;
    }
    *index = removed.0;
    1
}

#[no_mangle]
pub unsafe extern "C" fn fk_mm_object_update_range(
    object: *mut MemoryObject,
    id: u64,
    start: u32,
    end: u32,
) {
    if let Some(object) = object.as_ref() {
        if let Some(entry) = object.attachments.lock().unwrap().get_mut(&id) {
            entry.1 = start;
            entry.2 = end;
        }
    }
}

#[no_mangle]
pub unsafe extern "C" fn fk_mm_object_move(object: *mut MemoryObject, id: u64, index: usize) {
    if let Some(object) = object.as_ref() {
        if let Some(entry) = object.attachments.lock().unwrap().get_mut(&id) {
            entry.0 = index;
        }
    }
}

/// Return matching list slots in stable list order while the host holds its rmap lock.
#[no_mangle]
pub unsafe extern "C" fn fk_mm_object_select(
    object: *const MemoryObject,
    page: u32,
    output: *mut usize,
    capacity: usize,
) -> usize {
    let Some(object) = object.as_ref() else {
        return 0;
    };
    let entries = object.attachments.lock().unwrap();
    let count = entries
        .values()
        .filter(|entry| page >= entry.1 && page < entry.2)
        .count();
    if !output.is_null() && capacity >= count {
        let slots = std::slice::from_raw_parts_mut(output, count);
        for (written, entry) in entries
            .values()
            .filter(|entry| page >= entry.1 && page < entry.2)
            .enumerate()
        {
            let mut at = written;
            while at > 0 && slots[at - 1] > entry.0 {
                slots[at] = slots[at - 1];
                at -= 1;
            }
            slots[at] = entry.0;
        }
    }
    count
}

#[no_mangle]
pub unsafe extern "C" fn fk_mm_object_clear(object: *mut MemoryObject) {
    if let Some(object) = object.as_ref() {
        object.attachments.lock().unwrap().clear();
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_mm_object_exclusive(object: *mut MemoryObject, id: u64) -> i32 {
    let Some(object) = object.as_ref() else {
        return 0;
    };
    let attachments = object.attachments.lock().unwrap();
    (attachments.len() == 1 && attachments.contains_key(&id)) as i32
}

#[no_mangle]
pub unsafe extern "C" fn fk_mm_object_range(start: u32, length: u64, end: *mut u32) -> i32 {
    let Some(end) = end.as_mut() else {
        return 0;
    };
    let Ok(pages) = u32::try_from(length / 4096) else {
        return 0;
    };
    match start.checked_add(pages) {
        Some(value) => {
            *end = value;
            1
        }
        None => 0,
    }
}

/// Attachment and direct reverse-map eligibility; host supplies live driver facts.
#[no_mangle]
pub extern "C" fn fk_mm_object_rmap_policy(
    action: i32,
    start: u32,
    end: u32,
    page: u32,
    same_owner: i32,
    private_map: i32,
    shadowed: i32,
    zero: i32,
) -> i32 {
    match action {
        0 => (start < end) as i32,
        1 => (page >= start && page < end) as i32,
        2 => (same_owner != 0 && !(private_map != 0 && shadowed != 0)) as i32,
        3 => (same_owner != 0 && zero == 0) as i32,
        _ => 0,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn fork_identity() {
        unsafe {
            let root = fk_mm_object_new();
            let child = fk_mm_object_child(root);
            let grandchild = fk_mm_object_child(child);
            assert_eq!(
                fk_mm_object_identity(root, 0),
                fk_mm_object_identity(grandchild, 1)
            );
            assert_ne!(
                fk_mm_object_identity(child, 2),
                fk_mm_object_identity(root, 2)
            );
            fk_mm_object_fork_origin(child, root);
            fk_mm_object_fork_origin(grandchild, child);
            assert_eq!(
                fk_mm_object_identity(root, 2),
                fk_mm_object_identity(grandchild, 2)
            );
            fk_mm_object_drop(grandchild);
            fk_mm_object_drop(child);
            fk_mm_object_drop(root);
        }
    }
    #[test]
    fn concurrent_releases_finalize_once() {
        unsafe {
            let object = fk_mm_object_new();
            for _ in 0..31 {
                assert_eq!(fk_mm_object_addref(object), 1);
            }
            let address = object as usize;
            let threads: Vec<_> = (0..32)
                .map(|_| {
                    std::thread::spawn(move || fk_mm_object_release(address as *mut MemoryObject))
                })
                .collect();
            assert_eq!(
                threads.into_iter().map(|t| t.join().unwrap()).sum::<i32>(),
                1
            );
            assert_eq!(fk_mm_object_addref(object), 0);
            assert_eq!(fk_mm_object_release(object), 0);
            fk_mm_object_drop(object);
        }
    }
    #[test]
    fn range_and_selection() {
        unsafe {
            let mut end = 0;
            assert_eq!(fk_mm_object_range(10, 8192, &mut end), 1);
            assert_eq!(end, 12);
            assert_eq!(fk_mm_object_range(u32::MAX, 4096, &mut end), 0);
            let object = fk_mm_object_new();
            let mut slot = 0;
            fk_mm_object_attach(object, 1, 0, 10, 20, &mut slot);
            fk_mm_object_attach(object, 2, 1, 15, 25, &mut slot);
            let mut selected = [99; 2];
            assert_eq!(fk_mm_object_select(object, 15, selected.as_mut_ptr(), 1), 2);
            assert_eq!(selected, [99, 99]);
            assert_eq!(fk_mm_object_select(object, 15, selected.as_mut_ptr(), 2), 2);
            assert_eq!(selected, [0, 1]);
            assert_eq!(fk_mm_object_select(object, 21, selected.as_mut_ptr(), 2), 1);
            assert_eq!(selected[0], 1);
            fk_mm_object_drop(object);
        }
    }
    #[test]
    fn attachment_swap_and_replacement() {
        unsafe {
            let object = fk_mm_object_new();
            let mut index = 99;
            assert_eq!(fk_mm_object_attach(object, 10, 0, 1, 5, &mut index), 0);
            assert_eq!(fk_mm_object_attach(object, 20, 1, 1, 5, &mut index), 0);
            assert_eq!(fk_mm_object_attach(object, 10, 2, 1, 5, &mut index), 1);
            assert_eq!(index, 0);
            assert_eq!(fk_mm_object_detach(object, 10, 99, &mut index), 0);
            assert_eq!(fk_mm_object_get(object, 10, &mut index), 1);
            assert_eq!(fk_mm_object_detach(object, 10, 20, &mut index), 1);
            assert_eq!(index, 0);
            assert_eq!(fk_mm_object_get(object, 20, &mut index), 1);
            assert_eq!(index, 0);
            fk_mm_object_move(object, 20, 0);
            assert_eq!(fk_mm_object_get(object, 20, &mut index), 1);
            assert_eq!(index, 0);
            assert_eq!(fk_mm_object_detach(object, 10, 20, &mut index), 0);
            assert_eq!(fk_mm_object_exclusive(object, 20), 1);
            fk_mm_object_drop(object);
        }
    }
    #[test]
    fn lifecycle_and_index() {
        unsafe {
            let o = fk_mm_object_new();
            let mut i = 0;
            fk_mm_object_addref(o);
            assert_eq!(fk_mm_object_release(o), 0);
            fk_mm_object_set(o, 100, 0);
            fk_mm_object_set(o, 200, 1);
            assert_eq!(fk_mm_object_get(o, 200, &mut i), 1);
            assert_eq!(i, 1);
            assert_eq!(fk_mm_object_remove(o, 100, &mut i), 1);
            assert_eq!(i, 0);
            fk_mm_object_set(o, 200, 0);
            assert_eq!(fk_mm_object_exclusive(o, 200), 1);
            fk_mm_object_clear(o);
            assert_eq!(fk_mm_object_get(o, 200, &mut i), 0);
            assert_eq!(fk_mm_object_release(o), 1);
            assert_eq!(fk_mm_object_release(o), 0);
            assert_eq!(fk_mm_object_addref(o), 0);
            fk_mm_object_drop(o);
        }
    }
}
