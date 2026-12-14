//! Scalar inode lifetime authority. Driver objects and callbacks stay in the host.
use std::sync::Mutex;

#[derive(Default)]
struct Fields {
    refs: i32,
    mappings: Vec<(usize, usize)>,
    kinds: [i32; 4],
    links: i32,
    explicit: bool,
    evicted: bool,
    finalized: bool,
    finalize_done: bool,
    writable_opens: i32,
}
#[derive(Default)]
pub struct InodeState(Mutex<Fields>);
#[no_mangle]
pub extern "C" fn fk_inode_new() -> *mut InodeState {
    Box::into_raw(Box::default())
}
#[no_mangle]
pub unsafe extern "C" fn fk_inode_drop(state: *mut InodeState) {
    drop(unsafe { Box::from_raw(state) });
}
// Fields: refs, four kinds, links, explicit, evicted, finalized.
#[no_mangle]
pub extern "C" fn fk_inode_get(state: &InodeState, field: u32) -> i32 {
    let f = state.0.lock().unwrap();
    match field {
        0 => f.refs,
        1..=4 => f.kinds[(field - 1) as usize],
        5 => f.links,
        6 => f.explicit as i32,
        7 => f.evicted as i32,
        8 => f.finalized as i32,
        9 => f.writable_opens,
        _ => -1,
    }
}
#[no_mangle]
pub extern "C" fn fk_inode_writable(state: &InodeState, delta: i32) -> i32 {
    let mut f = state.0.lock().unwrap();
    if delta != 1 && delta != -1 {
        return -1;
    }
    let Some(next) = f.writable_opens.checked_add(delta) else {
        return -1;
    };
    if next < 0 {
        return -1;
    }
    f.writable_opens = next;
    next
}

#[no_mangle]
pub extern "C" fn fk_inode_alias_cleanup_eligible(state: &InodeState) -> i32 {
    let f = state.0.lock().unwrap();
    i32::from(f.links == 0 && f.kinds[1..].iter().all(|count| *count == 0))
}
// Preserve the legacy public RefCount setter, used by existing cache tests.
#[no_mangle]
pub extern "C" fn fk_inode_set_refs(state: &InodeState, refs: i32) {
    state.0.lock().unwrap().refs = refs;
}
// Returns previous total, or -1 if invalid, underflow, overflow or dead.
#[no_mangle]
pub extern "C" fn fk_inode_ref(state: &InodeState, kind: u32, delta: i32) -> i32 {
    let mut f = state.0.lock().unwrap();
    if kind >= 4
        || (delta != 1 && delta != -1)
        || f.refs < 0
        || (delta == 1 && (f.evicted || f.finalized))
    {
        return -1;
    }
    let before = f.refs;
    let Some(total) = f.refs.checked_add(delta) else {
        return -1;
    };
    let Some(typed) = f.kinds[kind as usize].checked_add(delta) else {
        return -1;
    };
    if total < 0 || typed < 0 {
        return -1;
    }
    f.refs = total;
    f.kinds[kind as usize] = typed;
    before
}
#[no_mangle]
pub extern "C" fn fk_inode_set_links(state: &InodeState, count: i32) -> i32 {
    if count < 0 {
        return -1;
    }
    let mut f = state.0.lock().unwrap();
    let before = f.links;
    f.links = count;
    f.explicit = true;
    before
}
// Atomic default initialization plus delta. Return previous link count, and set
// initialized when this operation supplied the default.
#[no_mangle]
pub unsafe extern "C" fn fk_inode_link(
    state: &InodeState,
    default_count: i32,
    delta: i32,
    initialized: *mut i32,
) -> i32 {
    let mut f = state.0.lock().unwrap();
    if delta != 1 && delta != -1 {
        return -1;
    }
    let init = !f.explicit;
    let before = if init { default_count } else { f.links };
    let Some(after) = before.checked_add(delta) else {
        return -1;
    };
    if after < 0 {
        return -1;
    }
    f.links = after;
    f.explicit = true;
    unsafe {
        *initialized = init as i32;
    }
    before
}
#[no_mangle]
pub extern "C" fn fk_inode_candidate(state: &InodeState, root: i32) -> i32 {
    let f = state.0.lock().unwrap();
    i32::from(root == 0 && !f.evicted && f.refs == 0)
}
#[no_mangle]
pub extern "C" fn fk_inode_evict(state: &InodeState) -> i32 {
    let mut f = state.0.lock().unwrap();
    if f.evicted
        || f.refs != 0
        || (f.explicit && f.links == 0 && !f.finalized)
        || (f.finalized && !f.finalize_done)
    {
        return 0;
    }
    f.evicted = true;
    1
}
#[no_mangle]
pub extern "C" fn fk_inode_finalize(state: &InodeState) -> i32 {
    let mut f = state.0.lock().unwrap();
    if f.finalized || !f.explicit || f.refs != 0 || f.links != 0 {
        return 0;
    }
    f.finalized = true;
    1
}
// Eviction cannot run until the host finalization callback has returned.
#[no_mangle]
pub extern "C" fn fk_inode_finalize_done(state: &InodeState) {
    let mut f = state.0.lock().unwrap();
    if f.finalized {
        f.finalize_done = true;
    }
}
// The managed root array keeps the Index allocation alive until its last
// mapping disappears. Object identity is local to this inode and lifetime.
// Return the root position to insert or remove, or -1 for a count-only change.
#[no_mangle]
pub extern "C" fn fk_inode_mapping(state: &InodeState, index: &crate::vma::Index, add: i32) -> i32 {
    let key = std::ptr::from_ref(index).addr();
    let mut fields = state.0.lock().unwrap();
    let entries = &mut fields.mappings;
    if let Some(slot) = entries.iter().position(|&(id, _)| id == key) {
        if add != 0 {
            entries[slot].1 += 1;
        } else if entries[slot].1 > 1 {
            entries[slot].1 -= 1;
        } else {
            entries.remove(slot);
            return slot as i32;
        }
    } else if add != 0 {
        entries.push((key, 1));
        return (entries.len() - 1) as i32;
    }
    -1
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn writer_count_and_alias_eligibility_are_atomic() {
        let s = InodeState::default();
        assert_eq!(fk_inode_writable(&s, -1), -1);
        assert_eq!(fk_inode_writable(&s, 1), 1);
        assert_eq!(fk_inode_get(&s, 9), 1);
        assert_eq!(fk_inode_writable(&s, -1), 0);
        assert_eq!(fk_inode_ref(&s, 0, 1), 0);
        assert_eq!(fk_inode_alias_cleanup_eligible(&s), 1);
        assert_eq!(fk_inode_ref(&s, 1, 1), 1);
        assert_eq!(fk_inode_alias_cleanup_eligible(&s), 0);
        assert_eq!(fk_inode_ref(&s, 1, -1), 2);
        assert_eq!(fk_inode_set_links(&s, 1), 0);
        assert_eq!(fk_inode_alias_cleanup_eligible(&s), 0);
    }
    #[test]
    fn multiple_fragments_share_one_mapping_root() {
        let inode = InodeState::default();
        let a = crate::vma::Index::default();
        let b = crate::vma::Index::default();
        assert_eq!(fk_inode_mapping(&inode, &a, 1), 0);
        assert_eq!(fk_inode_mapping(&inode, &a, 1), -1);
        assert_eq!(fk_inode_mapping(&inode, &b, 1), 1);
        assert_eq!(fk_inode_mapping(&inode, &a, 0), -1);
        assert_eq!(fk_inode_mapping(&inode, &a, 0), 0);
        assert_eq!(fk_inode_mapping(&inode, &b, 0), 0);
    }
    #[test]
    fn references_links_and_terminal_states() {
        let s = InodeState::default();
        assert_eq!(fk_inode_ref(&s, 1, 1), 0);
        assert_eq!(fk_inode_ref(&s, 2, -1), -1);
        assert_eq!(fk_inode_set_links(&s, 0), 0);
        assert_eq!(fk_inode_finalize(&s), 0);
        assert_eq!(fk_inode_ref(&s, 1, -1), 1);
        assert_eq!(fk_inode_evict(&s), 0);
        assert_eq!(fk_inode_finalize(&s), 1);
        assert_eq!(fk_inode_finalize(&s), 0);
        assert_eq!(fk_inode_ref(&s, 1, 1), -1);
        assert_eq!(fk_inode_evict(&s), 0);
        fk_inode_finalize_done(&s);
        assert_eq!(fk_inode_evict(&s), 1);
        assert_eq!(fk_inode_evict(&s), 0);
    }
    #[test]
    fn concurrent_typed_refs_are_not_lost() {
        let s = std::sync::Arc::new(InodeState::default());
        std::thread::scope(|scope| {
            for kind in 0..4 {
                let s = s.clone();
                scope.spawn(move || {
                    for _ in 0..1000 {
                        assert!(fk_inode_ref(&s, kind, 1) >= 0);
                        assert!(fk_inode_ref(&s, kind, -1) > 0);
                    }
                });
            }
        });
        assert_eq!(fk_inode_get(&s, 0), 0);
        for field in 1..=4 {
            assert_eq!(fk_inode_get(&s, field), 0);
        }
    }
}

// Host retains strong roots for these IDs; Rust owns membership and order.
#[derive(Default)]
pub struct InodeAliases(Vec<i64>);
#[no_mangle]
pub extern "C" fn fk_inode_aliases_new() -> *mut InodeAliases {
    Box::into_raw(Box::default())
}
#[no_mangle]
pub unsafe extern "C" fn fk_inode_aliases_drop(aliases: *mut InodeAliases) {
    drop(unsafe { Box::from_raw(aliases) });
}
#[no_mangle]
pub extern "C" fn fk_inode_aliases_count(aliases: &InodeAliases) -> usize {
    aliases.0.len()
}
#[no_mangle]
pub extern "C" fn fk_inode_aliases_contains(aliases: &InodeAliases, id: i64) -> i32 {
    aliases.0.contains(&id) as i32
}
#[no_mangle]
pub extern "C" fn fk_inode_aliases_at(aliases: &InodeAliases, index: usize) -> i64 {
    aliases.0.get(index).copied().unwrap_or(0)
}
#[no_mangle]
pub extern "C" fn fk_inode_aliases_add(aliases: &mut InodeAliases, id: i64) {
    aliases.0.push(id);
}
#[no_mangle]
pub extern "C" fn fk_inode_aliases_remove(aliases: &mut InodeAliases, id: i64) -> i32 {
    if let Some(i) = aliases.0.iter().position(|&item| item == id) {
        aliases.0.remove(i);
        1
    } else {
        0
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_inode_aliases_snapshot(
    aliases: &InodeAliases,
    output: *mut i64,
    capacity: usize,
) -> usize {
    if capacity >= aliases.0.len() && !aliases.0.is_empty() {
        unsafe {
            std::ptr::copy_nonoverlapping(aliases.0.as_ptr(), output, aliases.0.len());
        }
    }
    aliases.0.len()
}
#[cfg(test)]
mod alias_tests {
    use super::*;
    #[test]
    fn aliases_preserve_order_and_remove_first_occurrence() {
        let mut a = InodeAliases::default();
        fk_inode_aliases_add(&mut a, 7);
        fk_inode_aliases_add(&mut a, 9);
        fk_inode_aliases_add(&mut a, 7);
        assert_eq!(fk_inode_aliases_remove(&mut a, 7), 1);
        assert_eq!(fk_inode_aliases_remove(&mut a, 8), 0);
        let mut values = [0; 2];
        assert_eq!(
            unsafe { fk_inode_aliases_snapshot(&a, values.as_mut_ptr(), values.len()) },
            2
        );
        assert_eq!(values, [9, 7]);
    }
}
