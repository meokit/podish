//! SilkFS stores raw component bytes in SQLite. The superblock lock protects
//! the name index and its managed roots, the session gate serializes mutations.
use std::collections::HashMap;

#[derive(Default)]
pub struct Metadata {
    high: i64,
    names: HashMap<u64, HashMap<Vec<u8>, i64>>,
}

#[repr(C)]
#[derive(Clone, Copy)]
pub struct Row {
    ino: i64,
    links: i64,
    size: i64,
    kind: i64,
}

#[repr(C)]
#[derive(Clone, Copy)]
pub struct Edge {
    parent: i64,
    ino: i64,
    length: i64,
}

const ROOT: i64 = 1;
const DIR: i64 = 2;
const FILE: i64 = 1;

struct Mount {
    high: i64,
    used: i64,
    orphans: Vec<i64>,
    order: Vec<i32>,
}

fn plan(rows: &[Row], edges: &[Edge], high: i64) -> Option<Mount> {
    let mut mount = Mount {
        high,
        used: 0,
        orphans: vec![],
        order: vec![],
    };
    let mut by_ino = HashMap::with_capacity(rows.len());
    for row in rows {
        if row.ino < 1
            || !(1..=7).contains(&row.kind)
            || row.size < 0
            || by_ino.insert(row.ino, row).is_some()
        {
            return None;
        }
        mount.high = mount.high.max(row.ino);
        if row.links <= 0 {
            mount.orphans.push(row.ino);
        } else if row.kind == FILE {
            mount.used = mount.used.checked_add(row.size)?;
        }
    }
    let root = by_ino.get(&ROOT)?;
    if root.kind != DIR || root.links <= 0 {
        return None;
    }
    let mut children = HashMap::<i64, Vec<i32>>::new();
    let mut directories = std::collections::HashSet::new();
    let mut count = 0;
    for (index, edge) in edges.iter().enumerate().rev() {
        let child = by_ino.get(&edge.ino)?;
        if child.links <= 0 || (edge.ino == ROOT && edge.length == 0) {
            continue;
        }
        let parent = by_ino.get(&edge.parent)?;
        if edge.length <= 0
            || edge.ino == ROOT
            || parent.kind != DIR
            || parent.links <= 0
            || (child.kind == DIR && !directories.insert(edge.ino))
        {
            return None;
        }
        children
            .entry(edge.parent)
            .or_default()
            .push(index.try_into().ok()?);
        count += 1;
    }
    // Publish parents before their children even for a reverse-ordered import.
    let mut pending = vec![ROOT];
    while let Some(parent) = pending.pop() {
        if let Some(entries) = children.remove(&parent) {
            for index in entries {
                let ino = edges[index as usize].ino;
                if directories.contains(&ino) {
                    pending.push(ino);
                }
                mount.order.push(index);
            }
        }
    }
    (mount.order.len() == count).then_some(mount)
}

#[no_mangle]
pub extern "C" fn fk_silk_metadata_new() -> *mut Metadata {
    Box::into_raw(Box::default())
}

/// # Safety
/// Release the superblock's unique handle after the last use.
#[no_mangle]
pub unsafe extern "C" fn fk_silk_metadata_free(state: *mut Metadata) {
    drop(Box::from_raw(state));
}

/// # Safety
/// Exclusive state, pinned input arrays and disjoint output arrays of
/// row_count and edge_count respectively. Called once before publication.
#[no_mangle]
pub unsafe extern "C" fn fk_silk_mount(
    state: &mut Metadata,
    high: i64,
    rows: *const Row,
    row_count: usize,
    edges: *const Edge,
    edge_count: usize,
    orphans: *mut i64,
    order: *mut i32,
    orphan_count: &mut i32,
    used: &mut i64,
) -> i32 {
    if row_count == 0 {
        return -1;
    }
    let rows = std::slice::from_raw_parts(rows, row_count);
    let edges = if edge_count == 0 {
        &[]
    } else {
        std::slice::from_raw_parts(edges, edge_count)
    };
    let Some(mount) = plan(rows, edges, high) else {
        return -1;
    };
    if !mount.orphans.is_empty() {
        std::ptr::copy_nonoverlapping(mount.orphans.as_ptr(), orphans, mount.orphans.len());
    }
    if !mount.order.is_empty() {
        std::ptr::copy_nonoverlapping(mount.order.as_ptr(), order, mount.order.len());
    }
    state.high = mount.high;
    *used = mount.used;
    *orphan_count = mount.orphans.len() as i32;
    mount.order.len() as i32
}

#[no_mangle]
pub extern "C" fn fk_silk_alloc_ino(state: &mut Metadata) -> i64 {
    let Some(next) = state.high.checked_add(1) else {
        return 0;
    };
    state.high = next;
    next
}

/// # Safety
/// Exclusive superblock access and a readable component for this call.
/// Positive ids replace, zero looks up and -1 removes. Return the old id.
#[no_mangle]
pub unsafe extern "C" fn fk_silk_dentry(
    state: &mut Metadata,
    parent: u64,
    name: *const u8,
    len: usize,
    id: i64,
) -> i64 {
    let key = if len == 0 {
        &[]
    } else {
        std::slice::from_raw_parts(name, len)
    };
    if id > 0 {
        return state
            .names
            .entry(parent)
            .or_default()
            .insert(key.to_vec(), id)
            .unwrap_or_default();
    }
    let Some(entries) = state.names.get_mut(&parent) else {
        return 0;
    };
    if id == 0 {
        return entries.get(key).copied().unwrap_or_default();
    }
    let old = entries.remove(key);
    if entries.is_empty() {
        state.names.remove(&parent);
    }
    old.unwrap_or_default()
}

// The journal stores counts only. Never publish an unrelated dirty size
// or discard a zero-link recovery record while the payload is still open.
#[repr(C)]
pub struct Counts {
    from: i64,
    to: i64,
    victim: i64,
}

#[no_mangle]
pub extern "C" fn fk_silk_detach(
    counts: &mut Counts,
    moving_dir: i32,
    cross: i32,
    victim_dir: i32,
) {
    let moved = i64::from(moving_dir != 0 && cross != 0);
    let removed = i64::from(victim_dir != 0);
    counts.from = (counts.from - moved - if cross == 0 { removed } else { 0 }).max(0);
    counts.to = if cross == 0 {
        counts.from
    } else {
        (counts.to + moved - removed).max(0)
    };
    counts.victim = if victim_dir != 0 {
        0
    } else {
        (counts.victim - 1).max(0)
    };
}

#[cfg(test)]
mod tests {
    use super::*;
    fn row(ino: i64, kind: i64) -> Row {
        Row {
            ino,
            kind,
            size: 9,
            links: 2,
        }
    }
    fn edge(parent: i64, ino: i64) -> Edge {
        Edge {
            parent,
            ino,
            length: 1,
        }
    }

    #[test]
    fn mount_orders_aliases_and_counts_once() {
        let rows = [
            row(1, DIR),
            row(2, DIR),
            row(3, FILE),
            Row {
                links: 0,
                ..row(4, FILE)
            },
        ];
        let mount = plan(&rows, &[edge(2, 3), edge(1, 3), edge(1, 2), edge(1, 4)], 17).unwrap();
        assert_eq!(mount.order, [2, 1, 0]);
        assert_eq!(mount.orphans, [4]);
        assert_eq!((mount.high, mount.used), (17, 9));
        assert!(plan(&rows, &[edge(2, 2)], 0).is_none());
        assert!(plan(&rows, &[edge(3, 2)], 0).is_none());
        assert!(plan(&rows, &[edge(1, 2), edge(1, 2)], 0).is_none());
        let mut state = Metadata {
            high: i64::MAX,
            ..Default::default()
        };
        assert_eq!(fk_silk_alloc_ino(&mut state), 0);
    }
    #[test]
    fn directory_replacement_counts_both_parents() {
        let mut counts = Counts {
            from: 3,
            to: 3,
            victim: 2,
        };
        fk_silk_detach(&mut counts, 1, 1, 1);
        assert_eq!((counts.from, counts.to, counts.victim), (2, 3, 0));
        counts = Counts {
            from: 4,
            to: 4,
            victim: 2,
        };
        fk_silk_detach(&mut counts, 1, 0, 1);
        assert_eq!((counts.from, counts.to, counts.victim), (3, 3, 0));
    }
}
