//! Superblock lifetime and inode membership. Driver callbacks run after
//! native transitions have returned and do not hold this mutex.
use std::collections::HashSet;
use std::sync::Mutex;
#[derive(Default)]
struct State {
    refs: i32,
    shutdown: bool,
    inodes: HashSet<u64>,
}
#[derive(Default)]
pub struct SuperBlock(Mutex<State>);
#[no_mangle]
pub extern "C" fn fk_superblock_new() -> *mut SuperBlock {
    Box::into_raw(Box::new(SuperBlock::default()))
}
/// # Safety
/// State must be live and no longer used after this call.
#[no_mangle]
pub unsafe extern "C" fn fk_superblock_drop(sb: *mut SuperBlock) {
    if !sb.is_null() {
        drop(unsafe { Box::from_raw(sb) });
    }
}
/// # Safety
/// State must remain live throughout the call.
#[no_mangle]
pub unsafe extern "C" fn fk_superblock_refs(sb: *const SuperBlock) -> i32 {
    unsafe { &*sb }.0.lock().unwrap().refs
}
/// # Safety
/// State must remain live throughout the call.
#[no_mangle]
pub unsafe extern "C" fn fk_superblock_set_refs(sb: *const SuperBlock, refs: i32) {
    unsafe { &*sb }.0.lock().unwrap().refs = refs;
}
/// Returns 1 for final release, 0 for ordinary release/get, -1 for invalid transition.
/// # Safety
/// State must remain live throughout the call.
#[no_mangle]
pub unsafe extern "C" fn fk_superblock_ref(sb: *const SuperBlock, delta: i32) -> i32 {
    let mut s = unsafe { &*sb }.0.lock().unwrap();
    if delta == 1 {
        let Some(next) = s.refs.checked_add(1) else {
            return -1;
        };
        s.refs = next;
        s.shutdown = false;
        0
    } else if delta == -1 {
        if s.shutdown {
            return -1;
        }
        s.refs = s.refs.saturating_sub(1);
        if s.refs <= 0 {
            s.shutdown = true;
            1
        } else {
            0
        }
    } else {
        -1
    }
}
/// # Safety
/// State must remain live throughout the call.
#[no_mangle]
pub unsafe extern "C" fn fk_superblock_inode(sb: *const SuperBlock, id: u64, add: i32) -> i32 {
    let mut s = unsafe { &*sb }.0.lock().unwrap();
    if add != 0 {
        i32::from(s.inodes.insert(id))
    } else {
        i32::from(s.inodes.remove(&id))
    }
}
/// # Safety
/// State must remain live throughout the call.
#[no_mangle]
pub unsafe extern "C" fn fk_superblock_clear(sb: *const SuperBlock) {
    unsafe { &*sb }.0.lock().unwrap().inodes.clear();
}
#[derive(Default)]
struct SubtreeNode {
    mounted: bool,
    root: bool,
    children: Vec<i64>,
}
#[derive(Default)]
pub struct SubtreePlan {
    blocked: HashSet<i64>,
    pending: Vec<i64>,
    discovered: HashSet<i64>,
    nodes: std::collections::HashMap<i64, SubtreeNode>,
}
#[repr(C)]
#[derive(Clone, Copy)]
pub struct SubtreeStep {
    id: i64,
    protected: i32,
    _reserved: i32,
}
#[no_mangle]
pub extern "C" fn fk_subtree_plan_new() -> *mut SubtreePlan {
    Box::into_raw(Box::new(SubtreePlan::default()))
}
/// # Safety
/// Plan must be live and not used after this call.
#[no_mangle]
pub unsafe extern "C" fn fk_subtree_plan_drop(plan: *mut SubtreePlan) {
    if !plan.is_null() {
        drop(unsafe { Box::from_raw(plan) });
    }
}
/// # Safety
/// Plan must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_subtree_plan_node(
    plan: *mut SubtreePlan,
    id: i64,
    mounted: i32,
    root: i32,
) {
    let node = unsafe { &mut *plan }.nodes.entry(id).or_default();
    node.mounted = mounted != 0;
    node.root = root != 0;
}
/// # Safety
/// Plan must be live and exclusively accessed.
#[no_mangle]
pub unsafe extern "C" fn fk_subtree_plan_edge(plan: *mut SubtreePlan, parent: i64, child: i64) {
    unsafe { &mut *plan }
        .nodes
        .entry(parent)
        .or_default()
        .children
        .push(child);
}
// The adapter retains the roots. Graph discovery and dynamic protection of
// mounted descendants stay with the plan, including children added after
// the snapshot and mounts established during the reclaim pass.
#[no_mangle]
pub extern "C" fn fk_subtree_discover(plan: &mut SubtreePlan, id: i64) -> i32 {
    if !plan.discovered.insert(id) {
        return 0;
    }
    plan.pending.push(id);
    1
}
#[no_mangle]
pub extern "C" fn fk_subtree_next(plan: &mut SubtreePlan) -> i64 {
    plan.pending.pop().unwrap_or(0)
}
#[no_mangle]
pub extern "C" fn fk_subtree_recheck(
    plan: &mut SubtreePlan,
    id: i64,
    blocked: i32,
    child: i64,
    mounted: i32,
) -> i32 {
    if blocked != 0
        || mounted != 0
        || (child != 0 && (!plan.nodes.contains_key(&child) || plan.blocked.contains(&child)))
    {
        plan.blocked.insert(id);
    }
    i32::from(!plan.blocked.contains(&id))
}

/// Computes postorder and mount-protected paths. The caller revalidates every
/// planned transition under the host gate before changing driver objects.
/// # Safety
/// Plan and output must be live; output has capacity SubtreeStep entries.
#[no_mangle]
pub unsafe extern "C" fn fk_subtree_plan_snapshot(
    plan: *const SubtreePlan,
    root: i64,
    output: *mut SubtreeStep,
    capacity: usize,
) -> usize {
    let plan = unsafe { &*plan };
    let mut visited = HashSet::new();
    let mut traversal = Vec::new();
    let mut stack = vec![root];
    while let Some(id) = stack.pop() {
        if !visited.insert(id) {
            continue;
        }
        let Some(node) = plan.nodes.get(&id) else {
            continue;
        };
        if node.mounted || node.root {
            continue;
        }
        traversal.push(id);
        stack.extend(node.children.iter().copied());
    }
    let mut protected = HashSet::new();
    let mut steps = Vec::with_capacity(traversal.len());
    for id in traversal.into_iter().rev() {
        let node = &plan.nodes[&id];
        let blocked = node.children.iter().any(|child| {
            protected.contains(child) || plan.nodes.get(child).is_some_and(|n| n.mounted)
        });
        if blocked {
            protected.insert(id);
        }
        steps.push(SubtreeStep {
            id,
            protected: i32::from(blocked),
            _reserved: 0,
        });
    }
    if capacity >= steps.len() && !steps.is_empty() {
        unsafe { std::ptr::copy_nonoverlapping(steps.as_ptr(), output, steps.len()) };
    }
    steps.len()
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn subtree_postorder_preserves_paths_to_mounts() {
        unsafe {
            let plan = fk_subtree_plan_new();
            for id in 1..=4 {
                fk_subtree_plan_node(plan, id, i32::from(id == 4), 0);
            }
            fk_subtree_plan_edge(plan, 1, 2);
            fk_subtree_plan_edge(plan, 2, 4);
            fk_subtree_plan_edge(plan, 1, 3);
            let mut steps = [SubtreeStep {
                id: 0,
                protected: 0,
                _reserved: 0,
            }; 3];
            assert_eq!(fk_subtree_plan_snapshot(plan, 1, steps.as_mut_ptr(), 3), 3);
            let blocked = |id| steps.iter().find(|step| step.id == id).unwrap().protected;
            assert_eq!(blocked(1), 1);
            assert_eq!(blocked(2), 1);
            assert_eq!(blocked(3), 0);
            assert_eq!(steps[2].id, 1);
            assert_eq!(fk_subtree_recheck(&mut *plan, 3, 0, 0, 0), 1);
            assert_eq!(fk_subtree_recheck(&mut *plan, 3, 0, 5, 0), 0);
            assert_eq!(fk_subtree_recheck(&mut *plan, 1, 0, 3, 0), 0);
            fk_subtree_plan_drop(plan);
        }
    }

    #[test]
    fn lifetime_and_inode_membership() {
        unsafe {
            let sb = fk_superblock_new();
            assert_eq!(fk_superblock_ref(sb, 1), 0);
            assert_eq!(fk_superblock_ref(sb, 1), 0);
            assert_eq!(fk_superblock_inode(sb, 1, 1), 1);
            assert_eq!(fk_superblock_inode(sb, 1, 1), 0);
            assert_eq!(fk_superblock_inode(sb, 1, 0), 1);
            assert_eq!(fk_superblock_ref(sb, -1), 0);
            assert_eq!(fk_superblock_ref(sb, -1), 1);
            assert_eq!(fk_superblock_ref(sb, -1), -1);
            assert_eq!(fk_superblock_ref(sb, 1), 0);
            assert_eq!(fk_superblock_ref(sb, -1), 1);
            fk_superblock_drop(sb);
        }
    }
}
