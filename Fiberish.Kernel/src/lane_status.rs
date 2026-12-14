use std::sync::{
    atomic::{AtomicI32, Ordering},
    Arc,
};

// Values shared with FiberTaskStatus. A short private futex wait keeps its
// execution lane reserved. No scheduler can dispatch this task a second time.
// A ticket owns only the state cell, never a borrowed task pointer.
#[derive(Default, Clone)]
pub(crate) struct LaneStatus(pub(crate) Arc<AtomicI32>);

impl LaneStatus {
    const RUNNING: i32 = 1;
    const WAITING: i32 = 2;

    pub(crate) fn park(&self) -> bool {
        self.0
            .compare_exchange(
                Self::RUNNING,
                Self::WAITING,
                Ordering::AcqRel,
                Ordering::Acquire,
            )
            .is_ok()
    }

    pub(crate) fn is_running(&self) -> bool {
        self.0.load(Ordering::Acquire) == Self::RUNNING
    }

    #[cfg(test)]
    pub(crate) fn running() -> Self {
        Self(Arc::new(AtomicI32::new(Self::RUNNING)))
    }

    pub(crate) fn resume(&self) {
        // Never overwrite a terminal state. The scheduler owns any other
        // transition and cannot run until the lane joins.
        let _ = self.0.compare_exchange(
            Self::WAITING,
            Self::RUNNING,
            Ordering::Release,
            Ordering::Relaxed,
        );
    }
}
