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
    const READY: i32 = 0;
    const RUNNING: i32 = 1;
    const WAITING: i32 = 2;

    // Owner admission can requeue a yielding task or wake a waiter. A
    // concurrent terminal transition must never be undone by a late wake.
    pub(crate) fn make_ready(&self) -> bool {
        let mut status = self.0.load(Ordering::Acquire);
        loop {
            match status {
                Self::READY => return true,
                Self::RUNNING | Self::WAITING => match self.0.compare_exchange_weak(
                    status,
                    Self::READY,
                    Ordering::AcqRel,
                    Ordering::Acquire,
                ) {
                    Ok(_) => return true,
                    Err(current) => status = current,
                },
                _ => return false,
            }
        }
    }

    pub(crate) fn claim_ready(&self) -> bool {
        self.0
            .compare_exchange(
                Self::READY,
                Self::RUNNING,
                Ordering::AcqRel,
                Ordering::Acquire,
            )
            .is_ok()
    }

    #[cfg(not(target_arch = "wasm32"))]
    pub(crate) fn claim_waiting(&self) -> bool {
        self.0
            .compare_exchange(
                Self::WAITING,
                Self::RUNNING,
                Ordering::AcqRel,
                Ordering::Acquire,
            )
            .is_ok()
    }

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
