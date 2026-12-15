//! Reference accounting for Binder device nodes and handles.
//!
//! The device layer stores [`HandleReference`] inside each handle and [`NodeState`]
//! inside each node under the same device mutex. The device layer computes a
//! batch on copies, checks sequence capacity, then commits both counters and
//! queues the notifications under that lock. Callers handle delivery outside
//! the device lock.

/// Failure applying a reference operation.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) enum ReferenceError {
    /// Invalid guest delta or count boundary (including `INT_MAX`).
    Invalid,
    /// Aggregate node counter overflow.
    Overflow,
}

/// Node notification produced by a reference transition.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) enum NodeNotification {
    IncRefs,
    Acquire,
    Release,
    DecRefs,
}

/// Ordered notification batch with at most two entries.
#[derive(Clone, Copy)]
pub(super) struct NotificationBatch {
    items: [NodeNotification; 2],
    len: u8,
}

impl Default for NotificationBatch {
    fn default() -> Self {
        Self {
            items: [NodeNotification::IncRefs; 2],
            len: 0,
        }
    }
}

impl PartialEq for NotificationBatch {
    fn eq(&self, other: &Self) -> bool {
        self.as_slice() == other.as_slice()
    }
}

impl Eq for NotificationBatch {}

impl core::fmt::Debug for NotificationBatch {
    fn fmt(&self, formatter: &mut core::fmt::Formatter<'_>) -> core::fmt::Result {
        formatter.debug_list().entries(self.as_slice()).finish()
    }
}

impl NotificationBatch {
    pub(super) fn as_slice(&self) -> &[NodeNotification] {
        &self.items[..self.len as usize]
    }

    #[cfg(test)]
    pub(super) fn len(&self) -> usize {
        self.len as usize
    }

    #[cfg(test)]
    pub(super) fn is_empty(&self) -> bool {
        self.len == 0
    }

    fn push(&mut self, notification: NodeNotification) {
        self.items[self.len as usize] = notification;
        self.len += 1;
    }
}

/// Per-handle reference counts.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub(super) struct HandleReference {
    strong_count: i32,
    weak_count: i32,
    transfer_strong: i32,
    transfer_weak: i32,
}

/// Per-node aggregate reference and notification state.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub(super) struct NodeState {
    strong_count: i64,
    weak_count: i64,
    target_buffers: i32,
    strong_notified: bool,
    weak_notified: bool,
    strong_awaiting_ack: bool,
    weak_awaiting_ack: bool,
}

impl HandleReference {
    pub(super) fn strong_count(&self) -> i32 {
        self.strong_count
    }

    pub(super) fn weak_count(&self) -> i32 {
        self.weak_count
    }

    pub(super) fn transfer_strong(&self) -> i32 {
        self.transfer_strong
    }

    pub(super) fn transfer_weak(&self) -> i32 {
        self.transfer_weak
    }

    pub(super) fn has_strong(&self) -> bool {
        self.strong_count != 0 || self.transfer_strong != 0
    }

    pub(super) fn has_reference(&self) -> bool {
        self.has_strong() || self.weak_count != 0 || self.transfer_weak != 0
    }

    /// Applies a permanent (acquire/inc-refs or release/dec-refs) handle delta.
    pub(super) fn update_handle_reference(
        &mut self,
        node: &mut NodeState,
        strong: bool,
        delta: i32,
        suppress_notifications: bool,
    ) -> Result<NotificationBatch, ReferenceError> {
        if strong {
            apply_count_delta(&mut self.strong_count, &mut node.strong_count, delta)?;
        } else {
            apply_count_delta(&mut self.weak_count, &mut node.weak_count, delta)?;
        }
        Ok(node.refresh(suppress_notifications))
    }

    /// Applies a temporary (buffer-owned) transfer delta.
    pub(super) fn change_buffer_reference(
        &mut self,
        node: &mut NodeState,
        strong: bool,
        delta: i32,
        suppress_notifications: bool,
    ) -> Result<NotificationBatch, ReferenceError> {
        if strong {
            apply_count_delta(&mut self.transfer_strong, &mut node.strong_count, delta)?;
        } else {
            apply_count_delta(&mut self.transfer_weak, &mut node.weak_count, delta)?;
        }
        Ok(node.refresh(suppress_notifications))
    }

    /// Releases every permanent and transfer count this handle owns.
    pub(super) fn close_holder(
        &mut self,
        node: &mut NodeState,
        suppress_notifications: bool,
    ) -> Result<NotificationBatch, ReferenceError> {
        let strong = i64::from(self.strong_count) + i64::from(self.transfer_strong);
        let weak = i64::from(self.weak_count) + i64::from(self.transfer_weak);
        let next_strong = subtract_node_count(node.strong_count, strong)?;
        let next_weak = subtract_node_count(node.weak_count, weak)?;
        self.strong_count = 0;
        self.weak_count = 0;
        self.transfer_strong = 0;
        self.transfer_weak = 0;
        node.strong_count = next_strong;
        node.weak_count = next_weak;
        Ok(node.refresh(suppress_notifications))
    }
}

impl NodeState {
    pub(super) fn strong_count(&self) -> i64 {
        self.strong_count
    }

    pub(super) fn weak_count(&self) -> i64 {
        self.weak_count
    }

    pub(super) fn target_buffers(&self) -> i32 {
        self.target_buffers
    }

    pub(super) fn strong_notified(&self) -> bool {
        self.strong_notified
    }

    pub(super) fn weak_notified(&self) -> bool {
        self.weak_notified
    }

    pub(super) fn strong_awaiting_ack(&self) -> bool {
        self.strong_awaiting_ack
    }

    pub(super) fn weak_awaiting_ack(&self) -> bool {
        self.weak_awaiting_ack
    }

    pub(super) fn has_strong(&self) -> bool {
        self.strong_count != 0 || self.target_buffers != 0
    }

    pub(super) fn has_weak(&self) -> bool {
        self.has_strong() || self.weak_count != 0
    }

    /// Increments the target buffer count without publishing notifications.
    ///
    /// The device layer validates a live strong handle and skips pointer zero before
    /// pinning; a pin only extends an already acquired lifetime. Restore can rebuild
    /// target counts by pinning without generating notification state.
    pub(super) fn pin_target_buffer(&mut self) -> Result<(), ReferenceError> {
        self.target_buffers = self
            .target_buffers
            .checked_add(1)
            .ok_or(ReferenceError::Overflow)?;
        Ok(())
    }

    /// Unpins one target buffer and refreshes only when the final pin is released.
    pub(super) fn unpin_target_buffer(
        &mut self,
        suppress_notifications: bool,
    ) -> Result<NotificationBatch, ReferenceError> {
        if self.target_buffers == 0 {
            return Err(ReferenceError::Invalid);
        }
        self.target_buffers -= 1;
        if self.target_buffers != 0 {
            return Ok(NotificationBatch::default());
        }
        Ok(self.refresh(suppress_notifications))
    }

    /// Acknowledges a pending strong or weak node notification.
    pub(super) fn acknowledge(
        &mut self,
        strong: bool,
        suppress_notifications: bool,
    ) -> Result<NotificationBatch, ReferenceError> {
        let pending = if strong {
            &mut self.strong_awaiting_ack
        } else {
            &mut self.weak_awaiting_ack
        };
        if !*pending {
            return Err(ReferenceError::Invalid);
        }
        *pending = false;
        Ok(self.refresh(suppress_notifications))
    }

    fn refresh(&mut self, suppress_notifications: bool) -> NotificationBatch {
        let mut batch = NotificationBatch::default();
        if suppress_notifications {
            return batch;
        }
        let has_strong = self.has_strong();
        let has_weak = self.has_weak();
        if has_weak && !self.weak_notified {
            self.weak_notified = true;
            self.weak_awaiting_ack = true;
            batch.push(NodeNotification::IncRefs);
        }
        if has_strong && !self.strong_notified {
            self.strong_notified = true;
            self.strong_awaiting_ack = true;
            batch.push(NodeNotification::Acquire);
        }
        if !has_strong && self.strong_notified && !self.strong_awaiting_ack {
            self.strong_notified = false;
            batch.push(NodeNotification::Release);
        }
        if !has_weak && self.weak_notified && !self.weak_awaiting_ack && !self.strong_notified {
            self.weak_notified = false;
            batch.push(NodeNotification::DecRefs);
        }
        batch
    }
}

fn apply_count_delta(handle: &mut i32, node: &mut i64, delta: i32) -> Result<(), ReferenceError> {
    let next_handle = next_handle_count(*handle, delta)?;
    let next_node = next_node_count(*node, delta)?;
    *handle = next_handle;
    *node = next_node;
    Ok(())
}

fn next_handle_count(current: i32, delta: i32) -> Result<i32, ReferenceError> {
    if !matches!(delta, 1 | -1) {
        return Err(ReferenceError::Invalid);
    }
    if delta > 0 {
        if current == i32::MAX {
            return Err(ReferenceError::Invalid);
        }
        Ok(current + 1)
    } else {
        if current == 0 {
            return Err(ReferenceError::Invalid);
        }
        Ok(current - 1)
    }
}

fn next_node_count(current: i64, delta: i32) -> Result<i64, ReferenceError> {
    let next = current
        .checked_add(i64::from(delta))
        .ok_or(ReferenceError::Overflow)?;
    if next < 0 {
        return Err(ReferenceError::Invalid);
    }
    Ok(next)
}

fn subtract_node_count(current: i64, released: i64) -> Result<i64, ReferenceError> {
    let next = current
        .checked_sub(released)
        .ok_or(ReferenceError::Invalid)?;
    if next < 0 {
        return Err(ReferenceError::Invalid);
    }
    Ok(next)
}

#[cfg(test)]
mod tests {
    use super::*;

    use NodeNotification::{Acquire, DecRefs, IncRefs, Release};

    fn ok(result: Result<NotificationBatch, ReferenceError>) -> NotificationBatch {
        result.unwrap()
    }

    fn expect(result: Result<NotificationBatch, ReferenceError>, expected: &[NodeNotification]) {
        assert_eq!(ok(result).as_slice(), expected);
    }

    fn strong(
        handle: &mut HandleReference,
        node: &mut NodeState,
        delta: i32,
    ) -> Result<NotificationBatch, ReferenceError> {
        handle.update_handle_reference(node, true, delta, false)
    }

    fn weak(
        handle: &mut HandleReference,
        node: &mut NodeState,
        delta: i32,
    ) -> Result<NotificationBatch, ReferenceError> {
        handle.update_handle_reference(node, false, delta, false)
    }

    fn transfer_strong(
        handle: &mut HandleReference,
        node: &mut NodeState,
        delta: i32,
    ) -> Result<NotificationBatch, ReferenceError> {
        handle.change_buffer_reference(node, true, delta, false)
    }

    fn transfer_weak(
        handle: &mut HandleReference,
        node: &mut NodeState,
        delta: i32,
    ) -> Result<NotificationBatch, ReferenceError> {
        handle.change_buffer_reference(node, false, delta, false)
    }

    fn acknowledged_strong() -> (NodeState, HandleReference) {
        let mut node = NodeState::default();
        let mut handle = HandleReference::default();
        expect(strong(&mut handle, &mut node, 1), &[IncRefs, Acquire]);
        expect(node.acknowledge(false, false), &[]);
        expect(node.acknowledge(true, false), &[]);
        (node, handle)
    }

    fn strong_established() -> (NodeState, HandleReference) {
        let mut node = NodeState::default();
        let mut handle = HandleReference::default();
        expect(strong(&mut handle, &mut node, 1), &[IncRefs, Acquire]);
        (node, handle)
    }

    #[test]
    fn exact_notification_order() {
        let mut node = NodeState::default();
        let mut handle = HandleReference::default();

        let batch = ok(strong(&mut handle, &mut node, 1));
        assert_eq!(batch.as_slice(), &[IncRefs, Acquire][..]);
        assert_eq!(batch.len(), 2);
        assert!(!batch.is_empty());
        assert_eq!(handle.strong_count(), 1);
        assert_eq!(node.strong_count(), 1);
        assert_eq!(node.weak_count(), 0);
        assert!(handle.has_strong());
        assert!(handle.has_reference());
        assert!(node.has_strong());
        assert!(node.has_weak());
        assert!(node.strong_notified());
        assert!(node.weak_notified());
        assert!(node.strong_awaiting_ack());
        assert!(node.weak_awaiting_ack());

        expect(node.acknowledge(false, false), &[]);
        expect(node.acknowledge(true, false), &[]);
        expect(strong(&mut handle, &mut node, -1), &[Release, DecRefs]);
        assert_eq!(handle.strong_count(), 0);
        assert_eq!(node.strong_count(), 0);
        assert_eq!(node.weak_count(), 0);
        assert!(!node.strong_notified());
        assert!(!node.weak_notified());
        assert!(!handle.has_strong());
        assert!(!handle.has_reference());
    }

    #[test]
    fn early_release_with_both_ack_orders() {
        let mut node;
        let mut handle;

        // Weak acknowledgement first delays the decrements until strong is acknowledged.
        (node, handle) = strong_established();
        expect(strong(&mut handle, &mut node, -1), &[]);
        assert_eq!(node.strong_count(), 0);
        expect(node.acknowledge(false, false), &[]);
        assert!(node.strong_awaiting_ack());
        assert!(node.weak_notified());
        assert!(node.strong_notified());
        expect(node.acknowledge(true, false), &[Release, DecRefs]);
        assert!(!node.strong_notified());
        assert!(!node.weak_notified());
        assert!(!node.strong_awaiting_ack());
        assert!(!node.weak_awaiting_ack());

        // Strong acknowledgement first releases strong immediately and delays DecRefs.
        (node, handle) = strong_established();
        expect(strong(&mut handle, &mut node, -1), &[]);
        expect(node.acknowledge(true, false), &[Release]);
        assert!(node.weak_awaiting_ack());
        assert!(!node.strong_notified());
        assert!(node.weak_notified());
        expect(node.acknowledge(false, false), &[DecRefs]);
        assert!(!node.weak_notified());
    }

    #[test]
    fn reacquire_during_outstanding_ack() {
        let (mut node, mut handle) = strong_established();
        expect(strong(&mut handle, &mut node, -1), &[]);
        expect(strong(&mut handle, &mut node, 1), &[]);
        assert_eq!(handle.strong_count(), 1);
        assert_eq!(node.strong_count(), 1);
        expect(node.acknowledge(false, false), &[]);
        expect(node.acknowledge(true, false), &[]);
        assert!(node.strong_notified());
        assert!(!node.strong_awaiting_ack());
        assert!(node.weak_notified());
        assert!(!node.weak_awaiting_ack());
        expect(strong(&mut handle, &mut node, -1), &[Release, DecRefs]);

        let mut node = NodeState::default();
        let mut handle = HandleReference::default();
        expect(weak(&mut handle, &mut node, 1), &[IncRefs]);
        expect(weak(&mut handle, &mut node, -1), &[]);
        expect(weak(&mut handle, &mut node, 1), &[]);
        expect(node.acknowledge(false, false), &[]);
        assert!(node.weak_notified());
        assert!(!node.weak_awaiting_ack());
        expect(weak(&mut handle, &mut node, -1), &[DecRefs]);
        assert!(!node.weak_notified());
    }

    #[test]
    fn temporary_and_permanent_counts_are_separate() {
        let (mut node, mut handle) = acknowledged_strong();
        expect(transfer_strong(&mut handle, &mut node, 1), &[]);
        assert_eq!(handle.strong_count(), 1);
        assert_eq!(handle.transfer_strong(), 1);
        assert_eq!(node.strong_count(), 2);
        expect(strong(&mut handle, &mut node, -1), &[]);
        assert_eq!(handle.strong_count(), 0);
        assert_eq!(handle.transfer_strong(), 1);
        assert!(handle.has_strong());
        assert!(handle.has_reference());
        assert_eq!(node.strong_count(), 1);
        expect(
            transfer_strong(&mut handle, &mut node, -1),
            &[Release, DecRefs],
        );
        assert_eq!(handle.transfer_strong(), 0);
        assert_eq!(node.strong_count(), 0);
        assert!(!handle.has_reference());

        let mut handle = HandleReference::default();
        expect(weak(&mut handle, &mut node, 1), &[IncRefs]);
        expect(node.acknowledge(false, false), &[]);
        expect(transfer_weak(&mut handle, &mut node, 1), &[]);
        assert_eq!(handle.weak_count(), 1);
        assert_eq!(handle.transfer_weak(), 1);
        assert_eq!(node.weak_count(), 2);
        expect(weak(&mut handle, &mut node, -1), &[]);
        assert_eq!(node.weak_count(), 1);
        expect(transfer_weak(&mut handle, &mut node, -1), &[DecRefs]);
        assert_eq!(handle.weak_count(), 0);
        assert_eq!(handle.transfer_weak(), 0);
        assert_eq!(node.weak_count(), 0);
        assert!(!handle.has_reference());
    }

    #[test]
    fn target_buffers_are_count_only_and_release_once_at_zero() {
        // Count-only reconstruction: no notifications and no ack state.
        let mut node = NodeState::default();
        assert_eq!(node.pin_target_buffer(), Ok(()));
        assert_eq!(node.pin_target_buffer(), Ok(()));
        assert_eq!(node.target_buffers(), 2);
        assert!(node.has_strong());
        assert!(node.has_weak());
        assert!(!node.strong_notified());
        assert!(!node.weak_notified());
        assert!(!node.strong_awaiting_ack());
        assert!(!node.weak_awaiting_ack());
        assert_eq!(node.acknowledge(true, false), Err(ReferenceError::Invalid));
        assert_eq!(node.acknowledge(false, false), Err(ReferenceError::Invalid));
        expect(node.unpin_target_buffer(false), &[]);
        assert_eq!(node.target_buffers(), 1);
        assert!(!node.strong_notified());
        expect(node.unpin_target_buffer(false), &[]);
        assert_eq!(node.target_buffers(), 0);
        assert!(!node.strong_notified());

        // Two pins extend an acquired node; dropping its last strong handle keeps it
        // alive until the final unpin emits Release then DecRefs.
        let (mut node, mut handle) = acknowledged_strong();
        assert_eq!(node.pin_target_buffer(), Ok(()));
        assert_eq!(node.pin_target_buffer(), Ok(()));
        expect(strong(&mut handle, &mut node, -1), &[]);
        assert_eq!(node.strong_count(), 0);
        assert_eq!(node.target_buffers(), 2);
        assert!(node.strong_notified());
        expect(node.unpin_target_buffer(false), &[]);
        assert_eq!(node.target_buffers(), 1);
        assert!(node.strong_notified());
        expect(node.unpin_target_buffer(false), &[Release, DecRefs]);
        assert_eq!(node.target_buffers(), 0);
        assert!(!node.strong_notified());
        assert!(!node.weak_notified());

        // Same with outstanding acks: final unpin delays Release/DecRefs until ack.
        let (mut node, mut handle) = strong_established();
        assert_eq!(node.pin_target_buffer(), Ok(()));
        assert_eq!(node.pin_target_buffer(), Ok(()));
        expect(strong(&mut handle, &mut node, -1), &[]);
        expect(node.unpin_target_buffer(false), &[]);
        expect(node.unpin_target_buffer(false), &[]);
        assert!(node.strong_notified());
        assert!(node.strong_awaiting_ack());
        assert!(node.weak_notified());
        assert!(node.weak_awaiting_ack());
        expect(node.acknowledge(false, false), &[]);
        expect(node.acknowledge(true, false), &[Release, DecRefs]);
        assert!(!node.strong_notified());
        assert!(!node.weak_notified());
    }

    #[test]
    fn holder_close_releases_all_handle_counts() {
        let mut node = NodeState::default();
        let mut first = HandleReference::default();
        let mut second = HandleReference::default();

        expect(strong(&mut first, &mut node, 1), &[IncRefs, Acquire]);
        expect(weak(&mut first, &mut node, 1), &[]);
        expect(transfer_strong(&mut first, &mut node, 1), &[]);
        expect(transfer_weak(&mut first, &mut node, 1), &[]);
        expect(node.acknowledge(false, false), &[]);
        expect(node.acknowledge(true, false), &[]);
        expect(strong(&mut second, &mut node, 1), &[]);
        expect(weak(&mut second, &mut node, 1), &[]);
        assert_eq!(node.strong_count(), 3);
        assert_eq!(node.weak_count(), 3);
        assert_eq!(first.strong_count(), 1);
        assert_eq!(first.weak_count(), 1);
        assert_eq!(first.transfer_strong(), 1);
        assert_eq!(first.transfer_weak(), 1);

        expect(first.close_holder(&mut node, false), &[]);
        assert_eq!(first.strong_count(), 0);
        assert_eq!(first.weak_count(), 0);
        assert_eq!(first.transfer_strong(), 0);
        assert_eq!(first.transfer_weak(), 0);
        assert!(!first.has_reference());
        assert_eq!(node.strong_count(), 1);
        assert_eq!(node.weak_count(), 1);
        assert!(second.has_reference());

        expect(second.close_holder(&mut node, false), &[Release, DecRefs]);
        assert_eq!(node.strong_count(), 0);
        assert_eq!(node.weak_count(), 0);
        assert!(!node.strong_notified());
        assert!(!node.weak_notified());
        expect(second.close_holder(&mut node, false), &[]);
        assert_eq!(node.strong_count(), 0);
        assert_eq!(node.weak_count(), 0);
    }

    #[test]
    fn closed_or_context_owner_suppresses_notifications() {
        let mut node = NodeState::default();
        let mut handle = HandleReference::default();

        expect(
            handle.update_handle_reference(&mut node, true, 1, true),
            &[],
        );
        assert_eq!(handle.strong_count(), 1);
        assert_eq!(node.strong_count(), 1);
        assert!(!node.strong_notified());
        assert!(!node.weak_notified());
        assert!(!node.strong_awaiting_ack());
        assert!(!node.weak_awaiting_ack());
        assert_eq!(node.acknowledge(true, true), Err(ReferenceError::Invalid));
        assert_eq!(node.pin_target_buffer(), Ok(()));
        assert_eq!(node.target_buffers(), 1);
        assert!(!node.strong_notified());
        expect(node.unpin_target_buffer(true), &[]);
        assert_eq!(node.target_buffers(), 0);
        expect(
            handle.change_buffer_reference(&mut node, false, 1, true),
            &[],
        );
        assert_eq!(handle.transfer_weak(), 1);
        assert_eq!(node.weak_count(), 1);
        assert!(!node.weak_notified());
        expect(
            handle.update_handle_reference(&mut node, true, -1, true),
            &[],
        );
        assert_eq!(node.strong_count(), 0);
        expect(
            handle.change_buffer_reference(&mut node, false, -1, true),
            &[],
        );
        assert_eq!(node.weak_count(), 0);
        assert!(!handle.has_reference());
        assert!(!node.strong_notified());
        assert!(!node.weak_notified());

        // Established flags stay pending while suppressed; ack clears them without
        // emitting the delayed decrements. Final unpin suppress still clears counts.
        let (mut node, mut handle) = strong_established();
        expect(strong(&mut handle, &mut node, -1), &[]);
        assert!(node.strong_notified());
        assert!(node.strong_awaiting_ack());
        assert!(node.weak_notified());
        assert!(node.weak_awaiting_ack());
        expect(node.acknowledge(true, true), &[]);
        assert!(!node.strong_awaiting_ack());
        assert!(node.strong_notified());
        expect(node.acknowledge(false, true), &[]);
        assert!(!node.weak_awaiting_ack());
        assert!(node.weak_notified());
        assert_eq!(node.strong_count(), 0);
        assert_eq!(node.weak_count(), 0);

        let (mut node, mut handle) = acknowledged_strong();
        assert_eq!(node.pin_target_buffer(), Ok(()));
        expect(
            handle.update_handle_reference(&mut node, true, -1, true),
            &[],
        );
        expect(node.unpin_target_buffer(true), &[]);
        assert_eq!(node.target_buffers(), 0);
        assert!(node.strong_notified());
        assert!(node.weak_notified());
    }

    #[test]
    fn rejection_is_atomic_at_all_boundaries() {
        let mut node = NodeState::default();
        let mut handle = HandleReference::default();

        assert_eq!(
            handle.update_handle_reference(&mut node, true, -1, false),
            Err(ReferenceError::Invalid)
        );
        assert_eq!(
            handle.update_handle_reference(&mut node, false, -1, false),
            Err(ReferenceError::Invalid)
        );
        assert_eq!(
            handle.change_buffer_reference(&mut node, true, -1, false),
            Err(ReferenceError::Invalid)
        );
        assert_eq!(
            handle.change_buffer_reference(&mut node, false, -1, false),
            Err(ReferenceError::Invalid)
        );
        assert_eq!(
            node.unpin_target_buffer(false),
            Err(ReferenceError::Invalid)
        );
        assert_eq!(node.acknowledge(true, false), Err(ReferenceError::Invalid));
        assert_eq!(node.acknowledge(false, false), Err(ReferenceError::Invalid));
        for delta in [0, 2, -2, i32::MAX, i32::MIN] {
            assert_eq!(
                handle.update_handle_reference(&mut node, true, delta, false),
                Err(ReferenceError::Invalid)
            );
            assert_eq!(
                handle.change_buffer_reference(&mut node, false, delta, false),
                Err(ReferenceError::Invalid)
            );
        }
        assert_eq!(handle, HandleReference::default());
        assert_eq!(node, NodeState::default());

        let mut max_handle = HandleReference {
            strong_count: i32::MAX,
            weak_count: i32::MAX,
            transfer_strong: i32::MAX,
            transfer_weak: i32::MAX,
        };
        let mut node = NodeState::default();
        assert_eq!(
            max_handle.update_handle_reference(&mut node, true, 1, false),
            Err(ReferenceError::Invalid)
        );
        assert_eq!(
            max_handle.update_handle_reference(&mut node, false, 1, false),
            Err(ReferenceError::Invalid)
        );
        assert_eq!(
            max_handle.change_buffer_reference(&mut node, true, 1, false),
            Err(ReferenceError::Invalid)
        );
        assert_eq!(
            max_handle.change_buffer_reference(&mut node, false, 1, false),
            Err(ReferenceError::Invalid)
        );
        assert_eq!(max_handle.strong_count(), i32::MAX);
        assert_eq!(max_handle.weak_count(), i32::MAX);
        assert_eq!(max_handle.transfer_strong(), i32::MAX);
        assert_eq!(max_handle.transfer_weak(), i32::MAX);
        assert_eq!(node, NodeState::default());

        // Aggregate overflow leaves both handle and node untouched.
        let mut handle = HandleReference::default();
        let mut node = NodeState {
            strong_count: i64::MAX,
            weak_count: i64::MAX,
            ..NodeState::default()
        };
        assert_eq!(
            handle.update_handle_reference(&mut node, true, 1, false),
            Err(ReferenceError::Overflow)
        );
        assert_eq!(
            handle.update_handle_reference(&mut node, false, 1, false),
            Err(ReferenceError::Overflow)
        );
        assert_eq!(
            handle.change_buffer_reference(&mut node, true, 1, false),
            Err(ReferenceError::Overflow)
        );
        assert_eq!(
            handle.change_buffer_reference(&mut node, false, 1, false),
            Err(ReferenceError::Overflow)
        );
        assert_eq!(handle, HandleReference::default());
        assert_eq!(node.strong_count(), i64::MAX);
        assert_eq!(node.weak_count(), i64::MAX);
        assert!(!node.strong_notified());
        assert!(!node.weak_notified());

        // Aggregate underflow and target buffer overflow also reject without mutation.
        let mut handle = HandleReference {
            strong_count: 1,
            weak_count: 1,
            ..HandleReference::default()
        };
        let mut node = NodeState::default();
        assert_eq!(
            handle.update_handle_reference(&mut node, true, -1, false),
            Err(ReferenceError::Invalid)
        );
        assert_eq!(
            handle.update_handle_reference(&mut node, false, -1, false),
            Err(ReferenceError::Invalid)
        );
        assert_eq!(handle.strong_count(), 1);
        assert_eq!(handle.weak_count(), 1);
        assert_eq!(node.strong_count(), 0);
        assert_eq!(node.weak_count(), 0);

        let mut node = NodeState {
            target_buffers: i32::MAX,
            ..NodeState::default()
        };
        assert_eq!(node.pin_target_buffer(), Err(ReferenceError::Overflow));
        assert_eq!(node.target_buffers(), i32::MAX);
        assert!(!node.strong_notified());
        assert!(!node.weak_notified());

        // Closing a holder larger than the node aggregate rejects atomically.
        let mut handle = HandleReference {
            strong_count: 2,
            weak_count: 1,
            transfer_strong: 1,
            transfer_weak: 1,
        };
        let mut node = NodeState {
            strong_count: 2,
            weak_count: 2,
            ..NodeState::default()
        };
        assert_eq!(
            handle.close_holder(&mut node, false),
            Err(ReferenceError::Invalid)
        );
        assert_eq!(handle.strong_count(), 2);
        assert_eq!(handle.weak_count(), 1);
        assert_eq!(handle.transfer_strong(), 1);
        assert_eq!(handle.transfer_weak(), 1);
        assert_eq!(node.strong_count(), 2);
        assert_eq!(node.weak_count(), 2);

        let mut handle = HandleReference {
            strong_count: 1,
            weak_count: 2,
            transfer_strong: 1,
            transfer_weak: 1,
        };
        let mut node = NodeState {
            strong_count: 2,
            weak_count: 2,
            ..NodeState::default()
        };
        assert_eq!(
            handle.close_holder(&mut node, false),
            Err(ReferenceError::Invalid)
        );
        assert_eq!(handle.strong_count(), 1);
        assert_eq!(handle.weak_count(), 2);
        assert_eq!(handle.transfer_strong(), 1);
        assert_eq!(handle.transfer_weak(), 1);
        assert_eq!(node.strong_count(), 2);
        assert_eq!(node.weak_count(), 2);
    }
}
