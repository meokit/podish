//! Scheduler-owned priority inheritance for controlled dispatch.
//!
//! Edges are directed from donor to owner. A task's effective rank is the max
//! of its base `ReadySpec.rank` and every transitively contributing live
//! donor's base rank, without aging. Nodes are created only for donation
//! endpoints and removed when their last incident edge disappears. The graph
//! lives under the existing coordinator mutex alongside `DispatchState`.

use super::Phase;
use crate::exit::{ExitCoordinator, TaskKey};
use crate::scheduler::ReadySpec;
use std::cmp::Reverse;
use std::collections::{HashMap, HashSet};
use std::sync::{Arc, Weak};

struct Node {
    base: i32,
    effective: i32,
    // Exact edge token -> donor key.
    incoming: HashMap<u64, TaskKey>,
    // Exact edge token -> owner key.
    outgoing: HashMap<u64, TaskKey>,
}

#[derive(Default)]
pub(super) struct PriorityState {
    // Never reused for the lifetime of this session's dispatch state.
    next_edge: u64,
    nodes: HashMap<TaskKey, Node>,
}

impl PriorityState {
    /// Overlay the cached inherited rank onto a ready spec for selection.
    /// Uninvolved tasks pay only an empty check or one cached lookup.
    pub(super) fn overlay(&self, key: TaskKey, spec: ReadySpec) -> ReadySpec {
        if self.nodes.is_empty() {
            return spec;
        }
        let Some(node) = self.nodes.get(&key) else {
            return spec;
        };
        ReadySpec {
            rank: node.effective,
            ..spec
        }
    }

    pub(super) fn effective(&self, key: TaskKey) -> Option<i32> {
        self.nodes.get(&key).map(|node| node.effective)
    }

    fn add_edge_checked(
        &mut self,
        donor: TaskKey,
        owner: TaskKey,
        donor_base: i32,
        owner_base: i32,
    ) -> Result<Option<u64>, EdgeTokenExhausted> {
        if donor == owner {
            return Ok(None);
        }
        // Allocate the checked per-session token before mutating the graph.
        let Some(edge) = self.take_edge_token() else {
            return Err(EdgeTokenExhausted);
        };
        self.insert_edge(edge, donor, owner, donor_base, owner_base);
        Ok(Some(edge))
    }

    #[cfg(test)]
    pub(super) fn add_edge(
        &mut self,
        donor: TaskKey,
        owner: TaskKey,
        donor_base: i32,
        owner_base: i32,
    ) -> Option<u64> {
        self.add_edge_checked(donor, owner, donor_base, owner_base)
            .ok()
            .flatten()
    }

    fn take_edge_token(&mut self) -> Option<u64> {
        let edge = self.next_edge.checked_add(1)?;
        self.next_edge = edge;
        Some(edge)
    }

    fn insert_edge(
        &mut self,
        edge: u64,
        donor: TaskKey,
        owner: TaskKey,
        donor_base: i32,
        owner_base: i32,
    ) {
        self.ensure_node(donor, donor_base);
        self.ensure_node(owner, owner_base);
        let donor_node = self.nodes.get_mut(&donor).expect("donor priority node");
        let previous = donor_node.outgoing.insert(edge, owner);
        debug_assert!(previous.is_none(), "priority edge token is unique");
        let owner_node = self.nodes.get_mut(&owner).expect("owner priority node");
        let previous = owner_node.incoming.insert(edge, donor);
        debug_assert!(previous.is_none(), "priority edge token is unique");
        self.recompute_from([owner]);
    }

    pub(super) fn remove_edge(&mut self, donor: TaskKey, owner: TaskKey, edge: u64) {
        let donor_removed = self
            .nodes
            .get_mut(&donor)
            .is_some_and(|node| node.outgoing.remove(&edge).is_some());
        let owner_removed = self
            .nodes
            .get_mut(&owner)
            .is_some_and(|node| node.incoming.remove(&edge).is_some());
        if !donor_removed && !owner_removed {
            return;
        }
        debug_assert_eq!(
            donor_removed, owner_removed,
            "priority edge endpoints stay consistent"
        );
        self.prune_isolated(donor);
        let owner_node = self.nodes.get(&owner).expect("priority edge owner");
        if Self::isolated(owner_node) {
            self.nodes.remove(&owner);
        } else {
            self.recompute_from([owner]);
        }
    }

    /// Remove one node and all incident edges immediately. Owners that lost a
    /// live donor are recomputed before returning.
    pub(super) fn remove_node(&mut self, key: TaskKey) {
        let Some(node) = self.nodes.remove(&key) else {
            return;
        };
        let mut owners = Vec::with_capacity(node.outgoing.len());
        for (edge, owner) in node.outgoing {
            let owner_node = self.nodes.get_mut(&owner).expect("priority edge owner");
            let removed = owner_node.incoming.remove(&edge);
            debug_assert!(removed.is_some(), "owner adjacency stays consistent");
            owners.push(owner);
        }
        let mut donors = Vec::with_capacity(node.incoming.len());
        for (edge, donor) in node.incoming {
            let donor_node = self.nodes.get_mut(&donor).expect("priority edge donor");
            let removed = donor_node.outgoing.remove(&edge);
            debug_assert!(removed.is_some(), "donor adjacency stays consistent");
            donors.push(donor);
        }
        let mut affected = Vec::new();
        for owner in owners.into_iter().collect::<HashSet<_>>() {
            let owner_node = self.nodes.get(&owner).expect("priority edge owner");
            if Self::isolated(owner_node) {
                self.nodes.remove(&owner);
            } else {
                affected.push(owner);
            }
        }
        for donor in donors.into_iter().collect::<HashSet<_>>() {
            self.prune_isolated(donor);
        }
        if !affected.is_empty() {
            self.recompute_from(affected);
        }
    }

    fn ensure_node(&mut self, key: TaskKey, base: i32) {
        if let Some(node) = self.nodes.get(&key) {
            debug_assert_eq!(node.base, base, "priority base rank is immutable");
            return;
        }
        self.nodes.insert(
            key,
            Node {
                base,
                effective: base,
                incoming: HashMap::new(),
                outgoing: HashMap::new(),
            },
        );
    }

    fn isolated(node: &Node) -> bool {
        node.incoming.is_empty() && node.outgoing.is_empty()
    }

    fn prune_isolated(&mut self, key: TaskKey) {
        if self.nodes.get(&key).is_some_and(Self::isolated) {
            self.nodes.remove(&key);
        }
    }

    /// Recompute effective ranks for the downstream closure of `seeds`.
    ///
    /// Edges flow donor -> owner, so a topology change can only affect nodes
    /// reachable from an affected owner through outgoing edges. That set is
    /// closed under outgoing edges, letting outside donors contribute their
    /// already-cached effective rank. Seeding each affected node from its base
    /// and outside donors, then flooding in descending seed order, finalizes
    /// each node once even across cycles.
    fn recompute_from(&mut self, seeds: impl IntoIterator<Item = TaskKey>) {
        let mut affected: HashSet<TaskKey> = HashSet::new();
        let mut stack: Vec<TaskKey> = seeds.into_iter().collect();
        while let Some(key) = stack.pop() {
            if !affected.insert(key) {
                continue;
            }
            for &owner in self.nodes[&key].outgoing.values() {
                if !affected.contains(&owner) {
                    stack.push(owner);
                }
            }
        }
        if affected.is_empty() {
            return;
        }
        let mut seeds: Vec<(i32, TaskKey)> = Vec::with_capacity(affected.len());
        for &key in &affected {
            let node = &self.nodes[&key];
            let mut rank = node.base;
            for &donor in node.incoming.values() {
                if !affected.contains(&donor) {
                    rank = rank.max(self.nodes[&donor].effective);
                }
            }
            seeds.push((rank, key));
        }
        seeds.sort_unstable_by_key(|seed| Reverse(seed.0));
        let mut unassigned = affected;
        for (rank, start) in seeds {
            if !unassigned.contains(&start) {
                continue;
            }
            let mut flood = vec![start];
            while let Some(key) = flood.pop() {
                if !unassigned.remove(&key) {
                    continue;
                }
                self.nodes
                    .get_mut(&key)
                    .expect("affected priority node")
                    .effective = rank;
                for &owner in self.nodes[&key].outgoing.values() {
                    if unassigned.contains(&owner) {
                        flood.push(owner);
                    }
                }
            }
        }
    }
}

/// Returned when an eligible priority edge cannot allocate a checked token.
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub(crate) struct EdgeTokenExhausted;

/// Validate both live task endpoints for a priority edge and read their
/// immutable base ranks. Does not mutate the graph.
fn edge_bases(state: &crate::exit::State, donor: TaskKey, owner: TaskKey) -> Option<(i32, i32)> {
    if donor == owner || !state.is_live(donor) || !state.is_live(owner) {
        return None;
    }
    let dispatch = state.dispatch.as_deref()?;
    let donor_entry = dispatch.entries.get(&donor)?;
    if matches!(donor_entry.phase, Phase::Closing) {
        return None;
    }
    let owner_entry = dispatch.entries.get(&owner)?;
    if matches!(owner_entry.phase, Phase::Closing) {
        return None;
    }
    Some((donor_entry.spec.rank, owner_entry.spec.rank))
}

/// Bind one exact edge under an already-held coordinator lock. Same endpoints
/// or non-live/closing endpoints return `Ok(None)`; exhausted checked tokens
/// return `Err` before any graph mutation. On success the returned guard owns
/// exactly that edge.
fn bind_edge_locked(
    coordinator: &Arc<ExitCoordinator>,
    state: &mut crate::exit::State,
    donor: TaskKey,
    owner: TaskKey,
) -> Result<Option<PriorityDonation>, EdgeTokenExhausted> {
    let Some((donor_base, owner_base)) = edge_bases(state, donor, owner) else {
        return Ok(None);
    };
    let Some(dispatch) = state.dispatch.as_deref_mut() else {
        return Ok(None);
    };
    let Some(edge) = dispatch
        .priority
        .add_edge_checked(donor, owner, donor_base, owner_base)?
    else {
        return Ok(None);
    };
    Ok(Some(PriorityDonation {
        coordinator: Arc::downgrade(coordinator),
        donor,
        owner,
        edge,
    }))
}

/// Locked request context for one controlled Binder delivery. The caller
/// already holds the coordinator mutex and passes this through the Binder take
/// while taking the device mutex, so coordinator -> Binder is the only order.
pub(crate) struct BinderDonation<'a> {
    coordinator: &'a Arc<ExitCoordinator>,
    state: &'a mut crate::exit::State,
}

impl<'a> BinderDonation<'a> {
    pub(super) fn new(
        coordinator: &'a Arc<ExitCoordinator>,
        state: &'a mut crate::exit::State,
    ) -> Self {
        Self { coordinator, state }
    }

    pub(crate) fn donate(
        &mut self,
        donor: TaskKey,
        owner: TaskKey,
    ) -> Result<Option<PriorityDonation>, EdgeTokenExhausted> {
        bind_edge_locked(self.coordinator, self.state, donor, owner)
    }
}

/// RAII edge from the donating task to the owner. Dropping it removes exactly
/// this edge once; it retains neither endpoint task nor the coordinator.
#[must_use = "dropping the donation immediately removes the priority edge"]
pub struct PriorityDonation {
    coordinator: Weak<ExitCoordinator>,
    donor: TaskKey,
    owner: TaskKey,
    edge: u64,
}

impl Drop for PriorityDonation {
    fn drop(&mut self) {
        let Some(coordinator) = self.coordinator.upgrade() else {
            return;
        };
        let mut state = coordinator.lock();
        if let Some(dispatch) = state.dispatch.as_deref_mut() {
            dispatch
                .priority
                .remove_edge(self.donor, self.owner, self.edge);
        }
    }
}

pub(crate) fn donate(
    coordinator: &Arc<ExitCoordinator>,
    donor: TaskKey,
    owner: TaskKey,
) -> Option<PriorityDonation> {
    let mut state = coordinator.lock();
    bind_edge_locked(coordinator, &mut state, donor, owner)
        .ok()
        .flatten()
}

pub(crate) fn effective_rank(coordinator: &ExitCoordinator, key: TaskKey) -> Option<i32> {
    coordinator.effective_priority_rank(key)
}

impl ExitCoordinator {
    fn effective_priority_rank(&self, key: TaskKey) -> Option<i32> {
        let state = self.lock();
        if !state.is_live(key) {
            return None;
        }
        let dispatch = state.dispatch.as_deref()?;
        let entry = dispatch.entries.get(&key)?;
        if matches!(entry.phase, Phase::Closing) {
            return None;
        }
        Some(dispatch.priority.effective(key).unwrap_or(entry.spec.rank))
    }
}

#[cfg(test)]
pub(in crate::exit) fn set_next_edge_for_test(coordinator: &ExitCoordinator, next: u64) -> bool {
    let mut state = coordinator.lock();
    let Some(dispatch) = state.dispatch.as_deref_mut() else {
        return false;
    };
    dispatch.priority.next_edge = next;
    true
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::exit::dispatch::DispatchState;

    fn key(tid: i32) -> TaskKey {
        TaskKey {
            tid,
            epoch: tid as u64,
        }
    }

    fn connect(
        priority: &mut PriorityState,
        donor: TaskKey,
        donor_base: i32,
        owner: TaskKey,
        owner_base: i32,
    ) -> u64 {
        priority
            .add_edge(donor, owner, donor_base, owner_base)
            .expect("edge token")
    }

    #[test]
    fn edge_token_exhaustion_preserves_live_edge() {
        let mut priority = PriorityState::default();
        let a = key(1);
        let b = key(2);
        let c = key(3);
        let live = connect(&mut priority, a, 100, b, 5);
        assert_eq!(priority.effective(b), Some(100));
        assert_eq!(priority.nodes.len(), 2);

        priority.next_edge = u64::MAX;
        assert_eq!(priority.add_edge(b, c, 5, 80), None);
        assert_eq!(priority.effective(b), Some(100));
        assert_eq!(priority.effective(c), None);
        assert_eq!(priority.nodes.len(), 2);

        priority.next_edge = u64::MAX - 1;
        let final_edge = connect(&mut priority, b, 5, c, 80);
        assert_eq!(final_edge, u64::MAX);
        assert_eq!(priority.effective(c), Some(100));
        assert_eq!(priority.add_edge(a, b, 100, 5), None);
        assert_eq!(priority.effective(c), Some(100));
        assert_eq!(priority.nodes.len(), 3);

        priority.remove_edge(a, b, live);
        assert_eq!(priority.effective(b), Some(5));
        assert_eq!(priority.effective(c), Some(80));
        priority.remove_edge(b, c, final_edge);
        assert!(priority.nodes.is_empty());

        fn assert_send<T: Send>() {}
        assert_send::<PriorityDonation>();
    }

    #[test]
    fn sparse_cleanup_with_duplicate_edges_and_closure() {
        let mut priority = PriorityState::default();
        let a = key(1);
        let b = key(2);
        let c = key(3);
        let d = key(4);
        let mut duplicates = Vec::new();
        for _ in 0..128 {
            duplicates.push(connect(&mut priority, a, 90, b, 10));
        }
        let b_to_c = connect(&mut priority, b, 10, c, 20);
        let c_to_d = connect(&mut priority, c, 20, d, 30);
        assert_eq!(priority.nodes.len(), 4);
        assert_eq!(priority.effective(b), Some(90));
        assert_eq!(priority.effective(c), Some(90));
        assert_eq!(priority.effective(d), Some(90));

        let last = duplicates.pop().expect("one duplicate");
        for token in duplicates {
            priority.remove_edge(a, b, token);
            assert_eq!(priority.effective(b), Some(90));
            assert_eq!(priority.effective(d), Some(90));
        }
        priority.remove_edge(a, b, last);
        assert_eq!(priority.effective(a), None);
        assert_eq!(priority.effective(b), Some(10));
        assert_eq!(priority.effective(c), Some(20));
        assert_eq!(priority.effective(d), Some(30));
        assert_eq!(priority.nodes.len(), 3);

        priority.remove_edge(c, d, c_to_d);
        assert_eq!(priority.effective(d), None);
        assert_eq!(priority.effective(c), Some(20));
        priority.remove_edge(b, c, b_to_c);
        assert!(priority.nodes.is_empty());
    }

    #[test]
    fn guard_drop_removes_edge_and_stale_token_is_inert() {
        let coordinator = Arc::new(ExitCoordinator::default());
        let a = key(1);
        let b = key(2);
        let c = key(3);
        let edge = {
            let mut state = coordinator.lock();
            state.dispatch = Some(Box::new(DispatchState::default()));
            let dispatch = state.dispatch.as_deref_mut().expect("dispatch");
            let edge = connect(&mut dispatch.priority, a, 120, b, 5);
            assert_eq!(dispatch.priority.effective(b), Some(120));
            edge
        };
        drop(PriorityDonation {
            coordinator: Arc::downgrade(&coordinator),
            donor: a,
            owner: b,
            edge,
        });
        {
            let state = coordinator.lock();
            let dispatch = state.dispatch.as_deref().expect("dispatch");
            assert_eq!(dispatch.priority.effective(a), None);
            assert_eq!(dispatch.priority.effective(b), None);
            assert!(dispatch.priority.nodes.is_empty());
        }
        let live = {
            let mut state = coordinator.lock();
            let dispatch = state.dispatch.as_deref_mut().expect("dispatch");
            connect(&mut dispatch.priority, b, 5, c, 80)
        };
        assert_ne!(live, edge);
        drop(PriorityDonation {
            coordinator: Arc::downgrade(&coordinator),
            donor: a,
            owner: b,
            edge,
        });
        {
            let state = coordinator.lock();
            let dispatch = state.dispatch.as_deref().expect("dispatch");
            assert_eq!(dispatch.priority.effective(c), Some(80));
            assert_eq!(dispatch.priority.nodes.len(), 2);
        }
        drop(PriorityDonation {
            coordinator: Arc::downgrade(&coordinator),
            donor: b,
            owner: c,
            edge: live,
        });
        {
            let state = coordinator.lock();
            let dispatch = state.dispatch.as_deref().expect("dispatch");
            assert!(dispatch.priority.nodes.is_empty());
        }
    }

    #[test]
    fn cycle_recomputes_after_outside_contributor_withdrawal() {
        let mut priority = PriorityState::default();
        let a = key(1);
        let b = key(2);
        let c = key(3);
        let d = key(4);
        let e = key(5);
        let _a_to_b = connect(&mut priority, a, 10, b, 20);
        let _b_to_c = connect(&mut priority, b, 20, c, 30);
        let c_to_a = connect(&mut priority, c, 30, a, 10);
        let _c_to_e = connect(&mut priority, c, 30, e, 5);
        let d_to_b = connect(&mut priority, d, 90, b, 20);
        assert_eq!(priority.effective(a), Some(90));
        assert_eq!(priority.effective(b), Some(90));
        assert_eq!(priority.effective(c), Some(90));
        assert_eq!(priority.effective(d), Some(90));
        assert_eq!(priority.effective(e), Some(90));

        priority.remove_edge(d, b, d_to_b);
        assert_eq!(priority.effective(d), None);
        assert_eq!(priority.effective(a), Some(30));
        assert_eq!(priority.effective(b), Some(30));
        assert_eq!(priority.effective(c), Some(30));
        assert_eq!(priority.effective(e), Some(30));
        assert_eq!(priority.nodes.len(), 4);

        priority.remove_edge(c, a, c_to_a);
        assert_eq!(priority.effective(a), Some(10));
        assert_eq!(priority.effective(b), Some(20));
        assert_eq!(priority.effective(c), Some(30));
        assert_eq!(priority.effective(e), Some(30));
    }

    #[test]
    fn node_removal_and_overlay_fallback_preserve_base_inputs() {
        let mut priority = PriorityState::default();
        let a = key(1);
        let b = key(2);
        let c = key(3);
        let _a_to_b = connect(&mut priority, a, 50, b, 10);
        let _b_to_c = connect(&mut priority, b, 10, c, 20);
        let spec = ReadySpec {
            allowed: 0b101,
            rank: 10,
            since: -5,
            order: 7,
        };
        let overlaid = priority.overlay(b, spec);
        assert_eq!(overlaid.rank, 50);
        assert_eq!(overlaid.allowed, spec.allowed);
        assert_eq!(overlaid.since, spec.since);
        assert_eq!(overlaid.order, spec.order);

        priority.remove_node(b);
        assert_eq!(priority.effective(a), None);
        assert_eq!(priority.effective(b), None);
        assert_eq!(priority.effective(c), None);
        assert!(priority.nodes.is_empty());
        let fallback = priority.overlay(b, spec);
        assert_eq!(fallback.rank, 10);
        assert_eq!(fallback.allowed, spec.allowed);
        assert_eq!(fallback.since, spec.since);
        assert_eq!(fallback.order, spec.order);

        let live = connect(&mut priority, a, 50, b, 10);
        assert_eq!(priority.nodes.len(), 2);
        assert_eq!(priority.effective(b), Some(50));
        priority.remove_node(b);
        assert_eq!(priority.nodes.len(), 0);
        priority.remove_edge(a, b, live);
    }
}
