//! Namespace-local mount topology. IDs identify host-owned objects, never pointers.
use std::collections::HashMap;

pub struct MountIndex {
    locations: HashMap<(u64, u64), u64>,
    mounts: HashMap<u64, (u64, u64)>,
    order: Vec<u64>,
    refs: i32,
    root: u64,
    event: i64,
}
impl Default for MountIndex {
    fn default() -> Self {
        Self {
            locations: HashMap::new(),
            mounts: HashMap::new(),
            order: Vec::new(),
            refs: 1,
            root: 0,
            event: 0,
        }
    }
}

impl MountIndex {
    fn insert(&mut self, id: u64, parent: u64, dentry: u64) -> bool {
        if id == 0
            || dentry == 0
            || self.mounts.contains_key(&id)
            || self.locations.contains_key(&(parent, dentry))
        {
            return false;
        }
        self.locations.insert((parent, dentry), id);
        self.mounts.insert(id, (parent, dentry));
        self.order.push(id);
        true
    }
    fn remove(&mut self, id: u64) -> bool {
        let Some(location) = self.mounts.remove(&id) else {
            return false;
        };
        self.locations.remove(&location);
        self.order.retain(|&entry| entry != id);
        true
    }
}

#[no_mangle]
pub extern "C" fn fk_mount_new() -> *mut MountIndex {
    Box::into_raw(Box::default())
}
#[no_mangle]
pub unsafe extern "C" fn fk_mount_drop(index: *mut MountIndex) {
    drop(unsafe { Box::from_raw(index) });
}
#[no_mangle]
pub extern "C" fn fk_mount_refs(index: &MountIndex) -> i32 {
    index.refs
}
#[no_mangle]
pub extern "C" fn fk_mount_ref(index: &mut MountIndex, delta: i32) -> i32 {
    if index.refs <= 0 || !matches!(delta, -1 | 1) {
        return -1;
    }
    let Some(next) = index.refs.checked_add(delta) else {
        return -1;
    };
    index.refs = next;
    index.refs
}
#[no_mangle]
pub extern "C" fn fk_mount_root(index: &MountIndex) -> u64 {
    index.root
}
#[no_mangle]
pub extern "C" fn fk_mount_set_root(index: &mut MountIndex, root: u64) {
    index.root = root;
}
#[no_mangle]
pub extern "C" fn fk_mount_event(index: &MountIndex) -> i64 {
    index.event
}
#[no_mangle]
pub extern "C" fn fk_mount_notify(index: &mut MountIndex) {
    index.event = index.event.wrapping_add(1);
}
#[no_mangle]
pub extern "C" fn fk_mount_contains(index: &MountIndex, id: u64) -> i32 {
    index.mounts.contains_key(&id) as i32
}
#[no_mangle]
pub extern "C" fn fk_mount_lookup(index: &MountIndex, parent: u64, dentry: u64) -> u64 {
    index.locations.get(&(parent, dentry)).copied().unwrap_or(0)
}
#[no_mangle]
pub extern "C" fn fk_mount_insert(
    index: &mut MountIndex,
    id: u64,
    parent: u64,
    dentry: u64,
) -> i32 {
    index.insert(id, parent, dentry) as i32
}
#[no_mangle]
pub extern "C" fn fk_mount_remove(index: &mut MountIndex, id: u64) -> i32 {
    index.remove(id) as i32
}
#[no_mangle]
pub extern "C" fn fk_mount_count(index: &MountIndex) -> usize {
    index.order.len()
}
#[no_mangle]
pub unsafe extern "C" fn fk_mount_snapshot(
    index: &MountIndex,
    output: *mut u64,
    capacity: usize,
) -> usize {
    let count = index.order.len();
    if capacity >= count && count != 0 {
        unsafe {
            std::ptr::copy_nonoverlapping(index.order.as_ptr(), output, count);
        }
    }
    count
}

/// Path component buffer stores UTF-16 so managed display strings are unchanged.
#[derive(Default)]
pub struct MountPath {
    parts: Vec<Vec<u16>>,
}
#[no_mangle]
pub extern "C" fn fk_mount_path_new() -> *mut MountPath {
    Box::into_raw(Box::default())
}
#[no_mangle]
pub unsafe extern "C" fn fk_mount_path_drop(path: *mut MountPath) {
    if !path.is_null() {
        drop(Box::from_raw(path));
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_mount_path_push(path: *mut MountPath, chars: *const u16, len: usize) {
    if let Some(path) = path.as_mut() {
        let part = if len == 0 {
            vec![]
        } else if chars.is_null() {
            return;
        } else {
            std::slice::from_raw_parts(chars, len).to_vec()
        };
        path.parts.push(part);
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_mount_path_result(
    path: *const MountPath,
    out: *mut u16,
    cap: usize,
) -> usize {
    let Some(path) = path.as_ref() else {
        return 0;
    };
    let len =
        1 + path.parts.iter().map(Vec::len).sum::<usize>() + path.parts.len().saturating_sub(1);
    if !out.is_null() && cap >= len {
        let mut i = 0;
        *out.add(i) = b'/' as u16;
        i += 1;
        for (index, part) in path.parts.iter().rev().enumerate() {
            if index != 0 {
                *out.add(i) = b'/' as u16;
                i += 1;
            }
            std::ptr::copy_nonoverlapping(part.as_ptr(), out.add(i), part.len());
            i += part.len();
        }
    }
    len
}
/// 0 complete, 1 append component and go up, 2 cross mount, -1 outside root.
#[no_mangle]
pub extern "C" fn fk_mount_path_step(
    mode: i32,
    exists: i32,
    at_root: i32,
    at_mount_root: i32,
    mount_parent: i32,
    parent: i32,
    self_parent: i32,
) -> i32 {
    if exists == 0 {
        return if mode == 1 { -1 } else { 0 };
    }
    if at_root != 0 {
        return 0;
    }
    if mode == 1 && at_mount_root != 0 && mount_parent != 0 {
        return 2;
    }
    if parent == 0 || self_parent != 0 {
        return if mode == 1 { -1 } else { 0 };
    }
    1
}

#[no_mangle]
pub unsafe extern "C" fn fk_mount_remount_plan(
    requested: u32,
    current: u32,
    fuse: i32,
    layer: i32,
    privileged: i32,
    result: *mut u32,
) -> i32 {
    let Some(result) = result.as_mut() else {
        return -22;
    };
    let mut flags = requested;
    if fuse != 0 {
        if privileged == 0 {
            return -1;
        }
        flags |= 2 | 4;
    }
    if layer != 0 && flags & 1 == 0 {
        return -30;
    }
    *result = (current & !15) | (flags & 15);
    0
}

#[no_mangle]
pub unsafe extern "C" fn fk_mount_bind_plan(
    requested: u32,
    source_flags: u32,
    source_fuse: i32,
    target_fuse: i32,
    privileged: i32,
    result: *mut u32,
) -> i32 {
    let Some(result) = result.as_mut() else {
        return -22;
    };
    if (source_fuse != 0 || target_fuse != 0) && privileged == 0 {
        return -1;
    }
    *result = (requested | source_flags) & 15;
    0
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn namespace_refs_reject_overflow_underflow_and_resurrection() {
        let mut index = MountIndex::default();
        assert_eq!(fk_mount_ref(&mut index, 1), 2);
        assert_eq!(fk_mount_ref(&mut index, -1), 1);
        index.refs = i32::MAX;
        assert_eq!(fk_mount_ref(&mut index, 1), -1);
        assert_eq!(index.refs, i32::MAX);
        index.refs = 1;
        assert_eq!(fk_mount_ref(&mut index, -1), 0);
        assert_eq!(fk_mount_ref(&mut index, -1), -1);
        assert_eq!(fk_mount_ref(&mut index, 1), -1);
        assert_eq!(index.refs, 0);
    }

    #[test]
    fn mount_final_reference_is_single_winner() {
        use std::sync::{atomic::Ordering, Arc, Barrier};
        let state = Arc::new(MountState::default());
        let unused = MountState::default();
        assert_eq!(fk_mount_state_ref(&unused, -1), 0);
        assert_eq!(fk_mount_state_ref(&unused, -1), -1);
        assert_eq!(fk_mount_state_ref(&unused, 1), -1);
        assert_eq!(fk_mount_state_ref(&state, 1), 1);
        let barrier = Arc::new(Barrier::new(2));
        let workers: Vec<_> = (0..2)
            .map(|_| {
                let state = state.clone();
                let barrier = barrier.clone();
                std::thread::spawn(move || {
                    barrier.wait();
                    fk_mount_state_ref(&state, -1)
                })
            })
            .collect();
        let mut results: Vec<_> = workers
            .into_iter()
            .map(|worker| worker.join().unwrap())
            .collect();
        results.sort();
        assert_eq!(results, [-1, 0]);
        assert_eq!(fk_mount_state_ref(&state, 1), -1);
        assert_eq!(fk_mount_state_refs(&state), 0);
        let fresh = MountState::default();
        fresh.refs.store(i32::MAX as i64, Ordering::SeqCst);
        assert_eq!(fk_mount_state_ref(&fresh, 1), -1);
        assert_eq!(fk_mount_state_refs(&fresh), i32::MAX);
        let implicit = MountState::default();
        assert_eq!(fk_mount_state_file_ref(&implicit, 1), 1);
        assert_eq!(fk_mount_state_file_ref(&implicit, -1), 1);
        assert_eq!(fk_mount_state_refs(&implicit), 0);
        assert_eq!(fk_mount_state_file_ref(&implicit, 1), 1);
        assert_eq!(fk_mount_state_ref(&implicit, -1), 1);
        assert_eq!(fk_mount_state_file_ref(&implicit, -1), 0);
        assert_eq!(fk_mount_state_ref(&implicit, 1), -1);
    }
    #[test]
    fn registration_transaction_keeps_event_and_identity() {
        let mut index = MountIndex::default();
        assert_eq!(fk_mount_register_prepare(&index, 1, 0, 10, 0, 0, 0), 2);
        assert_eq!(fk_mount_register_commit(&mut index, 1, 0, 10), 1);
        assert_eq!(index.event, 1);
        assert_eq!(fk_mount_register_prepare(&index, 2, 0, 10, 0, 0, 0), 0);
        assert_eq!(fk_mount_unregister_commit(&mut index, 1), 1);
        assert_eq!(index.event, 1); // host drops the mount reference before publishing
        fk_mount_notify(&mut index);
        assert_eq!(index.event, 2);
        assert_eq!(fk_mount_unregister_commit(&mut index, 1), 0);
    }

    #[test]
    fn proc_path_uses_utf16_and_preserves_order() {
        unsafe {
            let path = fk_mount_path_new();
            let leaf: Vec<_> = "leaf".encode_utf16().collect();
            let parent: Vec<_> = "目录".encode_utf16().collect();
            fk_mount_path_push(path, leaf.as_ptr(), leaf.len());
            fk_mount_path_push(path, parent.as_ptr(), parent.len());
            let len = fk_mount_path_result(path, std::ptr::null_mut(), 0);
            let mut result = vec![0; len];
            assert_eq!(
                fk_mount_path_result(path, result.as_mut_ptr(), result.len()),
                len
            );
            assert_eq!(String::from_utf16(&result).unwrap(), "/目录/leaf");
            assert_eq!(fk_mount_path_step(1, 1, 0, 1, 1, 1, 0), 2);
            assert_eq!(fk_mount_path_step(1, 1, 0, 0, 0, 0, 0), -1);
            fk_mount_path_drop(path);
        }
    }

    #[test]
    fn remount_and_bind_preserve_restrictions() {
        unsafe {
            let mut result = 0;
            assert_eq!(fk_mount_remount_plan(0, 0, 1, 0, 0, &mut result), -1);
            assert_eq!(fk_mount_remount_plan(0, 1, 0, 1, 1, &mut result), -30);
            assert_eq!(fk_mount_remount_plan(1, 0x100, 1, 0, 1, &mut result), 0);
            assert_eq!(result, 0x107);
            assert_eq!(fk_mount_bind_plan(1, 4, 1, 0, 0, &mut result), -1);
            assert_eq!(fk_mount_bind_plan(1, 4, 1, 0, 1, &mut result), 0);
            assert_eq!(result, 5);
        }
    }
    #[test]
    fn identity_duplicates_and_reinsertion() {
        let mut i = MountIndex::default();
        assert!(i.insert(1, 0, 10));
        assert!(i.insert(2, 1, 10)); // same dentry in a different mount
        assert!(!i.insert(3, 1, 10));
        assert!(!i.insert(2, 0, 11));
        assert!(i.remove(1));
        assert!(!i.remove(1));
        assert!(i.insert(1, 0, 10));
        assert_eq!(i.order, [2, 1]);
        assert_eq!(fk_mount_lookup(&i, 1, 10), 2);
    }
    #[test]
    fn snapshot_requires_complete_buffer() {
        let mut i = MountIndex::default();
        i.insert(1, 0, 1);
        i.insert(2, 1, 2);
        let mut a = [99; 2];
        assert_eq!(unsafe { fk_mount_snapshot(&i, a.as_mut_ptr(), 1) }, 2);
        assert_eq!(a, [99, 99]);
        assert_eq!(unsafe { fk_mount_snapshot(&i, a.as_mut_ptr(), 2) }, 2);
        assert_eq!(a, [1, 2]);
    }
}

// Per-mount attachment reservations protect managed pin callbacks without holding
// a Rust lock across the filesystem boundary. 0 detached, 1 attaching, 2
// attached, 3 detaching.
pub struct MountState {
    attachment: std::sync::atomic::AtomicU8,
    refs: std::sync::atomic::AtomicI64,
    flags: std::sync::atomic::AtomicU32,
    id: i64,
}
static NEXT_MOUNT_ID: std::sync::atomic::AtomicI64 = std::sync::atomic::AtomicI64::new(1);
impl Default for MountState {
    fn default() -> Self {
        let id = NEXT_MOUNT_ID.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
        assert!(id > 0, "mount identity exhausted");
        Self {
            attachment: std::sync::atomic::AtomicU8::new(0),
            refs: std::sync::atomic::AtomicI64::new(1_i64 << 32),
            flags: std::sync::atomic::AtomicU32::new(0),
            id,
        }
    }
}
#[no_mangle]
pub extern "C" fn fk_mount_state_new() -> *mut MountState {
    Box::into_raw(Box::default())
}
#[no_mangle]
pub unsafe extern "C" fn fk_mount_state_drop(state: *mut MountState) {
    drop(unsafe { Box::from_raw(state) });
}
#[no_mangle]
pub extern "C" fn fk_mount_state_id(state: &MountState) -> i64 {
    state.id
}
#[no_mangle]
pub extern "C" fn fk_mount_state_refs(state: &MountState) -> i32 {
    let raw = state.refs.load(std::sync::atomic::Ordering::SeqCst);
    if raw < 0 {
        0
    } else {
        (raw & i32::MAX as i64) as i32
    }
}
#[no_mangle]
pub extern "C" fn fk_mount_state_ref(state: &MountState, delta: i32) -> i32 {
    mount_ref(state, delta, false)
}
#[no_mangle]
pub extern "C" fn fk_mount_state_file_ref(state: &MountState, delta: i32) -> i32 {
    mount_ref(state, delta, true)
}
fn mount_ref(state: &MountState, delta: i32, file: bool) -> i32 {
    use std::sync::atomic::Ordering;
    const INITIAL: i64 = 1_i64 << 32;
    let mut old = state.refs.load(Ordering::SeqCst);
    loop {
        if old < 0 {
            return -1;
        }
        let count = old & i32::MAX as i64;
        let initial = old & INITIAL != 0;
        let next = match (delta, file, initial, count) {
            (1, true, _, n) if n < i32::MAX as i64 => old + 1,
            (1, false, _, n) if n < i32::MAX as i64 => n + 1,
            (-1, true, _, n) if n > 0 => {
                if n == 1 && !initial {
                    -1
                } else {
                    old - 1
                }
            }
            (-1, false, true, 0) => -1,
            (-1, false, true, n) => n,
            (-1, false, false, n) if n > 1 => n - 1,
            (-1, false, false, 1) => -1,
            _ => return -1,
        };
        match state
            .refs
            .compare_exchange_weak(old, next, Ordering::SeqCst, Ordering::SeqCst)
        {
            Ok(_) => {
                return if next < 0 {
                    0
                } else {
                    ((next & i32::MAX as i64) as i32).max(1)
                }
            }
            Err(observed) => old = observed,
        }
    }
}
#[no_mangle]
pub extern "C" fn fk_mount_state_flags(state: &MountState) -> u32 {
    state.flags.load(std::sync::atomic::Ordering::SeqCst)
}
#[no_mangle]
pub extern "C" fn fk_mount_state_set_flags(state: &MountState, flags: u32) {
    state
        .flags
        .store(flags, std::sync::atomic::Ordering::SeqCst);
}
#[no_mangle]
pub extern "C" fn fk_mount_begin_attach(state: &MountState) -> i32 {
    state
        .attachment
        .compare_exchange(
            0,
            1,
            std::sync::atomic::Ordering::SeqCst,
            std::sync::atomic::Ordering::SeqCst,
        )
        .is_ok() as i32
}
#[no_mangle]
pub extern "C" fn fk_mount_finish_attach(state: &MountState, success: i32) {
    state.attachment.store(
        if success != 0 { 2 } else { 0 },
        std::sync::atomic::Ordering::SeqCst,
    );
}
#[no_mangle]
pub extern "C" fn fk_mount_begin_detach(state: &MountState) -> i32 {
    state
        .attachment
        .compare_exchange(
            2,
            3,
            std::sync::atomic::Ordering::SeqCst,
            std::sync::atomic::Ordering::SeqCst,
        )
        .is_ok() as i32
}
#[no_mangle]
pub extern "C" fn fk_mount_finish_detach(state: &MountState) {
    state
        .attachment
        .store(0, std::sync::atomic::Ordering::SeqCst);
}
#[no_mangle]
pub extern "C" fn fk_mount_is_attached(state: &MountState) -> i32 {
    (state.attachment.load(std::sync::atomic::Ordering::SeqCst) == 2) as i32
}

// Preflight uses a snapshot; insertion is still validated under the host gate.
#[no_mangle]
pub extern "C" fn fk_mount_can_register(
    index: &MountIndex,
    id: u64,
    parent: u64,
    dentry: u64,
    attached: i32,
    attached_parent: u64,
    attached_dentry: u64,
) -> i32 {
    (id != 0
        && dentry != 0
        && !index.mounts.contains_key(&id)
        && !index.locations.contains_key(&(parent, dentry))
        && (attached == 0 || (parent == attached_parent && dentry == attached_dentry))) as i32
}

// 0 rejects; 1 uses an already-attached mount; 2 requests an attach effect.
#[no_mangle]
pub extern "C" fn fk_mount_register_prepare(
    index: &MountIndex,
    id: u64,
    parent: u64,
    dentry: u64,
    attached: i32,
    attached_parent: u64,
    attached_dentry: u64,
) -> i32 {
    if fk_mount_can_register(
        index,
        id,
        parent,
        dentry,
        attached,
        attached_parent,
        attached_dentry,
    ) == 0
    {
        0
    } else if attached != 0 {
        1
    } else {
        2
    }
}

#[no_mangle]
pub extern "C" fn fk_mount_register_commit(
    index: &mut MountIndex,
    id: u64,
    parent: u64,
    dentry: u64,
) -> i32 {
    if !index.insert(id, parent, dentry) {
        return 0;
    }
    index.event = index.event.wrapping_add(1);
    1
}

#[no_mangle]
pub extern "C" fn fk_mount_unregister_commit(index: &mut MountIndex, id: u64) -> i32 {
    if !index.remove(id) {
        return 0;
    }
    1
}

// Linux errno values follow the host's existing mount API validation order.
#[no_mangle]
pub extern "C" fn fk_mount_attach_policy(
    valid: i32,
    root: i32,
    attached: i32,
    occupied: i32,
    target_dir: i32,
    source_dir: i32,
) -> i32 {
    if valid == 0 {
        -2
    } else if root != 0 || attached != 0 || occupied != 0 {
        -16
    } else if target_dir != source_dir {
        -20
    } else {
        0
    }
}
#[no_mangle]
pub extern "C" fn fk_mount_unmount_location(valid: i32, at_root: i32, namespace_root: i32) -> i32 {
    if valid == 0 || at_root == 0 || namespace_root != 0 {
        -22
    } else {
        0
    }
}
#[no_mangle]
pub extern "C" fn fk_mount_unmount_busy(flags: u32, active: i32) -> i32 {
    if flags & 3 == 0 && active != 0 {
        -16
    } else {
        0
    }
}
#[no_mangle]
pub extern "C" fn fk_mount_flag_update(current: u32, set: u32, clear: u32) -> u32 {
    (current & !clear) | set
}
#[no_mangle]
pub extern "C" fn fk_mount_map_attrs(attrs: u64) -> u32 {
    (attrs & 15) as u32
}
#[no_mangle]
pub extern "C" fn fk_mount_open_flags(flags: u32) -> i32 {
    if flags & !1 == 0 {
        0
    } else {
        -22
    }
}
#[no_mangle]
pub extern "C" fn fk_mount_fsconfig(created: i32, command: u32) -> i32 {
    if created != 0 {
        -16
    } else if command == 0 || command == 1 || command == 6 {
        0
    } else {
        -22
    }
}

#[cfg(test)]
mod migration_tests {
    use super::*;
    #[test]
    fn attach_reservations_and_rollback() {
        let state = MountState::default();
        assert_eq!(fk_mount_begin_attach(&state), 1);
        assert_eq!(fk_mount_begin_attach(&state), 0);
        assert_eq!(fk_mount_begin_detach(&state), 0);
        fk_mount_finish_attach(&state, 0);
        assert_eq!(fk_mount_begin_attach(&state), 1);
        fk_mount_finish_attach(&state, 1);
        assert_eq!(fk_mount_is_attached(&state), 1);
        assert_eq!(fk_mount_begin_detach(&state), 1);
        assert_eq!(fk_mount_begin_detach(&state), 0);
        fk_mount_finish_detach(&state);
        assert_eq!(fk_mount_is_attached(&state), 0);
    }
    #[test]
    fn concurrent_attach_has_one_winner() {
        let state = std::sync::Arc::new(MountState::default());
        let wins = std::sync::atomic::AtomicUsize::new(0);
        std::thread::scope(|scope| {
            for _ in 0..8 {
                let state = state.clone();
                let wins = &wins;
                scope.spawn(move || {
                    if fk_mount_begin_attach(&state) != 0 {
                        wins.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
                    }
                });
            }
        });
        assert_eq!(wins.load(std::sync::atomic::Ordering::SeqCst), 1);
        fk_mount_finish_attach(&state, 0);
    }
    #[test]
    fn attach_and_syscall_policy_order() {
        let mut index = MountIndex::default();
        assert_eq!(fk_mount_can_register(&index, 1, 0, 9, 1, 0, 8), 0);
        assert_eq!(fk_mount_can_register(&index, 1, 0, 9, 1, 0, 9), 1);
        assert!(index.insert(1, 0, 9));
        assert_eq!(fk_mount_can_register(&index, 2, 0, 9, 0, 0, 0), 0);
        assert_eq!(fk_mount_attach_policy(0, 1, 1, 1, 1, 0), -2);
        assert_eq!(fk_mount_attach_policy(1, 1, 0, 0, 1, 0), -16);
        assert_eq!(fk_mount_attach_policy(1, 0, 0, 0, 1, 0), -20);
        assert_eq!(fk_mount_unmount_busy(0, 1), -16);
        assert_eq!(fk_mount_unmount_busy(1, 1), 0);
        assert_eq!(fk_mount_parent_facts(7, 2, 7, 2, 7, 1), 1);
        assert_eq!(fk_mount_parent_facts(7, 2, 7, 1, 7, 1), 2);
        assert_eq!(fk_mount_parent_facts(7, 2, 7, 1, 8, 1), 0);
        assert_eq!(fk_mount_fsconfig(1, 6), -16);
        assert_eq!(fk_mount_open_flags(2), -22);
        assert_eq!(fk_mount_legacy_action(32 | 4096), 1);
        assert_eq!(fk_mount_legacy_action(4096), 2);
        assert_eq!(fk_mount_open_tree_plan(0x81001, 1), 15);
        assert_eq!(fk_mount_open_tree_plan(0x100, 0), 0);
        assert_eq!(fk_mount_use_fd(0x40, 0x40, 1), 1);
        assert_eq!(fk_mount_use_fd(0x40, 0x40, 0), 0);
        assert_eq!(fk_namespace_link_plan(1, 1, 0, 0, 0, 0), -1);
        assert_eq!(fk_namespace_link_plan(1, 1, 1, 0, 0, 0), 2);
        assert_eq!(fk_namespace_link_plan(4, 0, 1, 1, 1, 0), 0);
        assert_eq!(fk_namespace_link_plan(4, 0, 1, 1, 0, 0), 5);
        assert_eq!(fk_namespace_link_plan(5, 1, 0, 1, 0, 1), 0);
        assert_eq!(fk_namespace_link_plan(5, 1, 0, 1, 0, 0), 6);
        assert_eq!(fk_mount_map_attrs(15), 15);
        assert_eq!(fk_mount_flag_update(7, 8, 3), 12);
        assert_eq!(fk_mount_ref(&mut index, 1), 2);
        fk_mount_set_root(&mut index, 1);
        fk_mount_notify(&mut index);
        assert_eq!(fk_mount_root(&index), 1);
        assert_eq!(fk_mount_event(&index), 1);
        assert_eq!(fk_mount_ref(&mut index, -1), 1);
    }
}

// Link operation plans are executed by the host after the native call returns.
#[no_mangle]
pub extern "C" fn fk_namespace_link_plan(
    kind: i32,
    inode: i32,
    parent: i32,
    secondary: i32,
    same_parents: i32,
    same_inodes: i32,
) -> i32 {
    match kind {
        0 if inode != 0 => 1,
        0 => 0,
        1 if inode != 0 && parent != 0 => 2,
        1 => -1,
        2 if inode != 0 => 3,
        2 => 0,
        3 if inode != 0 && parent != 0 => 4,
        3 => -1,
        4 if parent == 0 || secondary == 0 => -1,
        4 if same_parents != 0 => 0,
        4 => 5,
        5 if secondary == 0 || same_inodes != 0 => 0,
        5 => 6,
        _ => -2,
    }
}

// Classify upward traversal using identity, with process-root taking precedence.
#[no_mangle]
pub extern "C" fn fk_mount_parent_facts(
    node: u64,
    mount: u64,
    process_node: u64,
    process_mount: u64,
    mount_root: u64,
    parent: u64,
) -> i32 {
    if node == process_node && mount == process_mount {
        1
    } else if parent != 0 && node == mount_root {
        2
    } else {
        0
    }
}

#[no_mangle]
pub extern "C" fn fk_mount_legacy_action(flags: u32) -> i32 {
    if flags & 32 != 0 {
        1
    } else if flags & 4096 != 0 {
        2
    } else {
        0
    }
}
// Bits: use fd, follow symlinks, clone, close-on-exec.
#[no_mangle]
pub extern "C" fn fk_mount_open_tree_plan(flags: u32, null_path: i32) -> u32 {
    ((flags & 0x1000 != 0 && null_path != 0) as u32)
        | (((flags & 0x100 == 0) as u32) << 1)
        | (((flags & 1 != 0) as u32) << 2)
        | (((flags & 0x80000 != 0) as u32) << 3)
}
#[no_mangle]
pub extern "C" fn fk_mount_use_fd(flags: u32, empty_flag: u32, null_path: i32) -> i32 {
    (flags & empty_flag != 0 && null_path != 0) as i32
}
