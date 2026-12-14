//! Validation and deterministic descriptor reconstruction for VFS snapshots.
use std::collections::{BTreeMap, BTreeSet};

#[no_mangle]
pub extern "C" fn fk_restore_table_header(version: i32, descriptions: i64, slots: i64) -> i32 {
    i32::from(version == 1 && (0..=65536).contains(&descriptions) && (0..=65536).contains(&slots))
}

#[no_mangle]
pub extern "C" fn fk_restore_description_fields(
    id: i32,
    path: i32,
    kind: i32,
    position: i64,
    flags: u32,
) -> i32 {
    i32::from(id >= 0 && path != 0 && kind != 0 && position >= 0 && flags & 3 != 3)
}

#[no_mangle]
pub extern "C" fn fk_restore_ghost_budget(id: i32, length: i64, total: i64) -> i32 {
    i32::from(
        id >= 0
            && (0..=16 * 1024 * 1024).contains(&length)
            && total >= 0
            && total
                .checked_add(length)
                .is_some_and(|n| n <= 64 * 1024 * 1024),
    )
}

#[no_mangle]
pub extern "C" fn fk_restore_private_size(length: i64) -> i32 {
    i32::from((0..=16 * 1024 * 1024).contains(&length))
}

pub struct RestoreFiles {
    anonymous: Anonymous,
    descriptions: BTreeSet<i32>,
    used: BTreeSet<i32>,
    slots: BTreeMap<i32, (i32, usize)>,
    roots: BTreeMap<i32, usize>,
    bindings: BTreeMap<i32, (i32, u32)>,
    private_pages: BTreeMap<i32, isize>,
    epoll_nodes: Vec<i32>,
    epoll_edges: Vec<(i32, i32)>,
    opened: BTreeMap<i32, usize>,
    futex_descriptions: BTreeSet<i32>,
    futex_inodes: BTreeMap<u64, usize>,
    futex_group_inode: BTreeMap<usize, u64>,
    futex_groups: usize,
}
#[no_mangle]
pub extern "C" fn fk_restore_files_new() -> *mut RestoreFiles {
    Box::into_raw(Box::new(RestoreFiles {
        anonymous: Anonymous::default(),
        descriptions: BTreeSet::new(),
        used: BTreeSet::new(),
        slots: BTreeMap::new(),
        roots: BTreeMap::new(),
        bindings: BTreeMap::new(),
        private_pages: BTreeMap::new(),
        epoll_nodes: Vec::new(),
        epoll_edges: Vec::new(),
        opened: BTreeMap::new(),
        futex_descriptions: BTreeSet::new(),
        futex_inodes: BTreeMap::new(),
        futex_group_inode: BTreeMap::new(),
        futex_groups: 0,
    }))
}

#[no_mangle]
pub extern "C" fn fk_capture_ids_new() -> *mut BTreeMap<u64, i32> {
    Box::into_raw(Box::default())
}
#[no_mangle]
pub unsafe extern "C" fn fk_capture_ids_drop(ids: *mut BTreeMap<u64, i32>) {
    drop(Box::from_raw(ids));
}
// Lookup returns -1 if absent; values are nonnegative snapshot IDs.
#[no_mangle]
pub extern "C" fn fk_capture_ids_lookup(ids: &BTreeMap<u64, i32>, key: u64) -> i32 {
    ids.get(&key).copied().unwrap_or(-1)
}
#[no_mangle]
pub extern "C" fn fk_capture_ids_count(ids: &BTreeMap<u64, i32>) -> usize {
    ids.len()
}
#[no_mangle]
pub extern "C" fn fk_capture_ids_add(ids: &mut BTreeMap<u64, i32>, key: u64, value: i32) -> i32 {
    if key == 0 || value < 0 || ids.contains_key(&key) {
        return 0;
    }
    ids.insert(key, value);
    1
}

#[no_mangle]
pub extern "C" fn fk_restore_futex_begin(plan: &mut RestoreFiles, groups: i32) -> i32 {
    if !(0..=65536).contains(&groups) {
        return 0;
    }
    plan.futex_descriptions.clear();
    plan.futex_inodes.clear();
    plan.futex_group_inode.clear();
    plan.futex_groups = groups as usize;
    1
}
#[no_mangle]
pub extern "C" fn fk_restore_futex_group(plan: &RestoreFiles, index: usize, count: i32) -> i32 {
    (index < plan.futex_groups && (1..=65536).contains(&count)) as i32
}
#[no_mangle]
pub extern "C" fn fk_restore_futex_item(
    plan: &mut RestoreFiles,
    group: usize,
    description: i32,
    inode: u64,
) -> i32 {
    if group >= plan.futex_groups
        || description < 0
        || inode == 0
        || plan.futex_descriptions.contains(&description)
        || plan
            .futex_group_inode
            .get(&group)
            .is_some_and(|&existing| existing != inode)
        || plan
            .futex_inodes
            .get(&inode)
            .is_some_and(|&existing| existing != group)
    {
        return 0;
    }
    plan.futex_descriptions.insert(description);
    plan.futex_group_inode.insert(group, inode);
    plan.futex_inodes.insert(inode, group);
    1
}
#[no_mangle]
pub extern "C" fn fk_restore_futex_covered(plan: &RestoreFiles, description: i32) -> i32 {
    plan.futex_descriptions.contains(&description) as i32
}
#[no_mangle]
pub unsafe extern "C" fn fk_restore_files_drop(plan: *mut RestoreFiles) {
    if !plan.is_null() {
        drop(Box::from_raw(plan));
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_restore_description(plan: *mut RestoreFiles, id: i32) -> i32 {
    plan.as_mut()
        .map_or(0, |p| (id >= 0 && p.descriptions.insert(id)) as i32)
}
#[no_mangle]
pub unsafe extern "C" fn fk_restore_slot(
    plan: *mut RestoreFiles,
    number: i32,
    description: i32,
    index: usize,
    require_description: i32,
) -> i32 {
    let Some(p) = plan.as_mut() else {
        return 0;
    };
    if number < 0
        || p.slots.contains_key(&number)
        || (require_description != 0 && !p.descriptions.contains(&description))
    {
        return 0;
    }
    p.slots.insert(number, (description, index));
    p.used.insert(description);
    1
}
#[no_mangle]
pub unsafe extern "C" fn fk_restore_descriptions_used(plan: *const RestoreFiles) -> i32 {
    plan.as_ref()
        .map_or(0, |p| (p.used.len() == p.descriptions.len()) as i32)
}
#[no_mangle]
pub unsafe extern "C" fn fk_restore_slot_order(
    plan: *const RestoreFiles,
    out: *mut usize,
    cap: usize,
) -> usize {
    let Some(p) = plan.as_ref() else {
        return 0;
    };
    let n = p.slots.len();
    if !out.is_null() && cap >= n {
        for (i, (_, &(_, index))) in p.slots.iter().enumerate() {
            *out.add(i) = index;
        }
    }
    n
}

/// Return 0 for invalid id, 1 for existing slot and 2 for newly registered root.
#[no_mangle]
pub unsafe extern "C" fn fk_restore_root(
    plan: *mut RestoreFiles,
    id: i32,
    next: usize,
    slot: *mut usize,
) -> i32 {
    let (Some(plan), Some(slot)) = (plan.as_mut(), slot.as_mut()) else {
        return 0;
    };
    if id <= 0 {
        return 0;
    }
    if let Some(existing) = plan.roots.get(&id) {
        *slot = *existing;
        1
    } else {
        plan.roots.insert(id, next);
        *slot = next;
        2
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_restore_root_cancel(plan: *mut RestoreFiles, id: i32) {
    if let Some(plan) = plan.as_mut() {
        plan.roots.remove(&id);
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_restore_binding(
    plan: *mut RestoreFiles,
    id: i32,
    root: i32,
    index: u32,
) -> i32 {
    let Some(plan) = plan.as_mut() else {
        return 0;
    };
    match plan.bindings.entry(id) {
        std::collections::btree_map::Entry::Vacant(e) => {
            e.insert((root, index));
            1
        }
        std::collections::btree_map::Entry::Occupied(e) => (*e.get() == (root, index)) as i32,
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_restore_page(
    plan: *mut RestoreFiles,
    id: i32,
    ptr: *mut isize,
    insert: i32,
) -> i32 {
    let (Some(plan), Some(ptr)) = (plan.as_mut(), ptr.as_mut()) else {
        return 0;
    };
    if insert != 0 {
        if id <= 0 || plan.private_pages.contains_key(&id) {
            return 0;
        }
        plan.private_pages.insert(id, *ptr);
        1
    } else {
        match plan.private_pages.get(&id) {
            Some(value) => {
                *ptr = *value;
                1
            }
            None => 0,
        }
    }
}
#[no_mangle]
pub extern "C" fn fk_restore_page_data(id: i32, count: usize, length: i32) -> i32 {
    (id > 0 && (id as usize) <= count && length == 4096) as i32
}

#[no_mangle]
pub unsafe extern "C" fn fk_restore_opened(
    plan: *mut RestoreFiles,
    id: i32,
    index: *mut usize,
    action: i32,
) -> i32 {
    let (Some(plan), Some(index)) = (plan.as_mut(), index.as_mut()) else {
        return 0;
    };
    if action == 1 {
        if let std::collections::btree_map::Entry::Vacant(entry) = plan.opened.entry(id) {
            entry.insert(*index);
            1
        } else {
            0
        }
    } else if action == 2 {
        plan.opened.clear();
        1
    } else {
        match plan.opened.get(&id) {
            Some(found) => {
                *index = *found;
                1
            }
            None => 0,
        }
    }
}

#[no_mangle]
pub unsafe extern "C" fn fk_restore_epoll_node(plan: *mut RestoreFiles, id: i32) {
    if let Some(plan) = plan.as_mut() {
        plan.epoll_nodes.push(id);
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_restore_epoll_edge(plan: *mut RestoreFiles, parent: i32, child: i32) {
    if let Some(plan) = plan.as_mut() {
        plan.epoll_edges.push((parent, child));
    }
}
/// Leaves first, preserving checkpoint iteration order among ready nodes.
#[no_mangle]
pub unsafe extern "C" fn fk_restore_epoll_order(
    plan: *const RestoreFiles,
    output: *mut i32,
    cap: usize,
) -> i32 {
    let Some(plan) = plan.as_ref() else {
        return -1;
    };
    let mut deps = BTreeMap::<i32, usize>::new();
    let mut parents = BTreeMap::<i32, Vec<i32>>::new();
    let mut unique = BTreeSet::new();
    for &id in &plan.epoll_nodes {
        deps.insert(id, 0);
    }
    for &(parent, child) in &plan.epoll_edges {
        if unique.insert((parent, child)) {
            *deps.get_mut(&parent).unwrap() += 1;
            parents.entry(child).or_default().push(parent);
        }
    }
    let mut queue = std::collections::VecDeque::new();
    for &id in &plan.epoll_nodes {
        if deps[&id] == 0 {
            queue.push_back(id);
        }
    }
    let mut order = Vec::new();
    while let Some(id) = queue.pop_front() {
        order.push(id);
        if let Some(list) = parents.get(&id) {
            for parent in list {
                let d = deps.get_mut(parent).unwrap();
                *d -= 1;
                if *d == 0 {
                    queue.push_back(*parent);
                }
            }
        }
    }
    if order.len() != plan.epoll_nodes.len() {
        return -1;
    }
    if !output.is_null() && cap >= order.len() {
        std::ptr::copy_nonoverlapping(order.as_ptr(), output, order.len());
    }
    order.len() as i32
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn table_and_data_limits_validate_boundaries() {
        assert_eq!(fk_restore_table_header(1, 65536, 0), 1);
        assert_eq!(fk_restore_table_header(1, 65537, 0), 0);
        assert_eq!(fk_restore_table_header(2, 0, 0), 0);
        assert_eq!(fk_restore_description_fields(0, 1, 1, 0, 3), 0);
        assert_eq!(fk_restore_description_fields(0, 1, 1, 0, 2), 1);
        assert_eq!(fk_restore_ghost_budget(0, 1, 64 * 1024 * 1024 - 1), 1);
        assert_eq!(fk_restore_ghost_budget(0, 1, 64 * 1024 * 1024), 0);
        assert_eq!(fk_restore_private_size(-1), 0);
        assert_eq!(fk_restore_private_size(16 * 1024 * 1024), 1);
    }

    #[test]
    fn capture_ids_and_futex_partition_reject_alias_collisions() {
        let mut ids = BTreeMap::new();
        assert_eq!(fk_capture_ids_lookup(&ids, 5), -1);
        assert_eq!(fk_capture_ids_add(&mut ids, 5, 0), 1);
        assert_eq!(fk_capture_ids_add(&mut ids, 5, 1), 0);
        assert_eq!(fk_capture_ids_lookup(&ids, 5), 0);
        assert_eq!(fk_capture_ids_count(&ids), 1);
        let mut plan = unsafe { Box::from_raw(fk_restore_files_new()) };
        assert_eq!(fk_restore_futex_begin(&mut plan, 2), 1);
        assert_eq!(fk_restore_futex_group(&plan, 0, 0), 0);
        assert_eq!(fk_restore_futex_group(&plan, 0, 2), 1);
        assert_eq!(fk_restore_futex_item(&mut plan, 0, 10, 100), 1);
        assert_eq!(fk_restore_futex_item(&mut plan, 0, 11, 101), 0);
        assert_eq!(fk_restore_futex_item(&mut plan, 1, 12, 100), 0);
        assert_eq!(fk_restore_futex_item(&mut plan, 1, 10, 101), 0);
        assert_eq!(fk_restore_futex_item(&mut plan, 1, 12, 101), 1);
        assert_eq!(fk_restore_futex_covered(&plan, 10), 1);
        assert_eq!(fk_restore_futex_covered(&plan, 11), 0);
    }
    #[test]
    fn opened_and_epoll_graph() {
        unsafe {
            let plan = fk_restore_files_new();
            let mut slot = 7;
            assert_eq!(fk_restore_opened(plan, 1, &mut slot, 1), 1);
            assert_eq!(fk_restore_opened(plan, 1, &mut slot, 1), 0);
            slot = 0;
            assert_eq!(fk_restore_opened(plan, 1, &mut slot, 0), 1);
            assert_eq!(slot, 7);
            fk_restore_epoll_node(plan, 5);
            fk_restore_epoll_node(plan, 6);
            fk_restore_epoll_node(plan, 7);
            fk_restore_epoll_edge(plan, 5, 6);
            fk_restore_epoll_edge(plan, 5, 6);
            fk_restore_epoll_edge(plan, 6, 7);
            let mut order = [0; 3];
            assert_eq!(fk_restore_epoll_order(plan, order.as_mut_ptr(), 3), 3);
            assert_eq!(order, [7, 6, 5]);
            fk_restore_epoll_edge(plan, 7, 5);
            assert_eq!(fk_restore_epoll_order(plan, order.as_mut_ptr(), 3), -1);
            fk_restore_opened(plan, 0, &mut slot, 2);
            assert_eq!(fk_restore_opened(plan, 1, &mut slot, 0), 0);
            fk_restore_files_drop(plan);
        }
    }
    #[test]
    fn private_page_identity() {
        unsafe {
            let plan = fk_restore_files_new();
            let mut slot = 0;
            assert_eq!(fk_restore_root(plan, 0, 0, &mut slot), 0);
            assert_eq!(fk_restore_root(plan, 2, 0, &mut slot), 2);
            assert_eq!(fk_restore_root(plan, 2, 1, &mut slot), 1);
            assert_eq!(slot, 0);
            assert_eq!(fk_restore_binding(plan, 4, 2, 3), 1);
            assert_eq!(fk_restore_binding(plan, 4, 2, 3), 1);
            assert_eq!(fk_restore_binding(plan, 4, 3, 3), 0);
            let mut ptr = 42;
            assert_eq!(fk_restore_page(plan, 4, &mut ptr, 1), 1);
            assert_eq!(fk_restore_page(plan, 4, &mut ptr, 1), 0);
            ptr = 0;
            assert_eq!(fk_restore_page(plan, 4, &mut ptr, 0), 1);
            assert_eq!(ptr, 42);
            assert_eq!(fk_restore_page_data(1, 1, 4096), 1);
            assert_eq!(fk_restore_page_data(2, 1, 4096), 0);
            fk_restore_files_drop(plan);
        }
    }
    #[test]
    fn ordering_and_aliases() {
        unsafe {
            let p = fk_restore_files_new();
            assert_eq!(fk_restore_description(p, 5), 1);
            assert_eq!(fk_restore_description(p, 5), 0);
            assert_eq!(fk_restore_description(p, 6), 1);
            assert_eq!(fk_restore_slot(p, 9, 5, 0, 1), 1);
            assert_eq!(fk_restore_slot(p, 1, 5, 1, 1), 1);
            assert_eq!(fk_restore_slot(p, 1, 6, 2, 1), 0);
            assert_eq!(fk_restore_descriptions_used(p), 0);
            assert_eq!(fk_restore_slot(p, 2, 6, 2, 1), 1);
            assert_eq!(fk_restore_descriptions_used(p), 1);
            let mut order = [0; 3];
            assert_eq!(fk_restore_slot_order(p, order.as_mut_ptr(), 3), 3);
            assert_eq!(order, [1, 2, 0]);
            fk_restore_files_drop(p);
        }
    }
}

#[derive(Default, Clone)]
struct Endpoints {
    descriptions: i32,
    readers: i32,
    writers: i32,
}
#[derive(Default)]
struct Anonymous {
    endpoints: Vec<Endpoints>,
    pipe_bytes: i64,
    memfd_bytes: i64,
    next: usize,
}

#[no_mangle]
pub extern "C" fn fk_restore_anon_begin(
    plan: &mut RestoreFiles,
    count: i32,
    descriptions: i32,
) -> i32 {
    if count < 0 || count > descriptions {
        return 0;
    }
    plan.anonymous = Anonymous {
        endpoints: vec![Endpoints::default(); count as usize],
        ..Default::default()
    };
    1
}

#[no_mangle]
pub extern "C" fn fk_restore_anon_fd(
    plan: &mut RestoreFiles,
    anonymous: i32,
    has_id: i32,
    id: i32,
    flags: i32,
    foreign: i32,
) -> i32 {
    if anonymous == 0 {
        return i32::from(has_id == 0);
    }
    if has_id == 0 || foreign != 0 || flags & 0x200000 != 0 {
        return 0;
    }
    let Some(count) = plan.anonymous.endpoints.get_mut(id as usize) else {
        return 0;
    };
    count.descriptions += 1;
    let mode = flags & 3;
    count.readers += i32::from(mode == 0 || mode == 2);
    count.writers += i32::from(mode == 1 || mode == 2);
    1
}

// Validate in snapshot order. A missing live pipe endpoint is unsupported
// during capture but corrupt on restore. Budget arithmetic must never wrap.
#[no_mangle]
pub extern "C" fn fk_restore_anon_object(
    plan: &mut RestoreFiles,
    kind: i32,
    bytes: i64,
    readers: i32,
    writers: i32,
    limit: i64,
) -> i32 {
    let state = &mut plan.anonymous;
    let Some(count) = state.endpoints.get(state.next) else {
        return 0;
    };
    match kind {
        1 | 2 => {
            let total = if kind == 1 {
                &mut state.memfd_bytes
            } else {
                &mut state.pipe_bytes
            };
            let Some(sum) = total
                .checked_add(bytes)
                .filter(|&v| bytes >= 0 && v <= limit)
            else {
                return 0;
            };
            if kind == 1 && count.descriptions == 0 {
                return 0;
            }
            if kind == 2 && (readers != count.readers || writers != count.writers) {
                return -1;
            }
            *total = sum;
        }
        0 if count.descriptions == 1 && count.readers == 1 && count.writers == 1 => (),
        _ => return 0,
    }
    state.next += 1;
    1
}

#[cfg(test)]
mod anonymous_tests {
    use super::*;
    #[test]
    fn coverage_mode_and_distinct_budgets() {
        let mut plan = unsafe { Box::from_raw(fk_restore_files_new()) };
        assert_eq!(fk_restore_anon_begin(&mut plan, 4, 3), 0);
        assert_eq!(fk_restore_anon_begin(&mut plan, 3, 4), 1);
        assert_eq!(fk_restore_anon_fd(&mut plan, 0, 1, 0, 0, 0), 0);
        assert_eq!(fk_restore_anon_fd(&mut plan, 1, 1, 0, 0x200000, 0), 0);
        for (id, flags) in [(0, 0), (0, 1), (1, 2), (2, 2)] {
            assert_eq!(fk_restore_anon_fd(&mut plan, 1, 1, id, flags, 0), 1);
        }
        assert_eq!(fk_restore_anon_object(&mut plan, 2, 64, 2, 1, 64), -1);
        assert_eq!(fk_restore_anon_object(&mut plan, 2, 64, 1, 1, 64), 1);
        assert_eq!(fk_restore_anon_object(&mut plan, 1, 65, 0, 0, 64), 0);
        assert_eq!(fk_restore_anon_object(&mut plan, 1, 64, 0, 0, 64), 1);
        assert_eq!(fk_restore_anon_object(&mut plan, 0, 0, 0, 0, 0), 1);
        assert_eq!(fk_restore_anon_object(&mut plan, 0, 0, 0, 0, 0), 0);
    }
}
