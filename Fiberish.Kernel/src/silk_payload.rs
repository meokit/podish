//! SilkFS logical quota and payload selection. Mutations are serialized by
//! the metadata session gate. Statfs readers may sample usage independently.
use std::sync::atomic::{AtomicI64, Ordering};

const MAX_SIZE: i64 = (u32::MAX as i64 + 1) * 4096;
const INVALID: i32 = -22;
const TOO_BIG: i32 = -27;
const NO_SPACE: i32 = -28;
const EXTERNAL: i32 = 0;
const INLINE: i32 = 1;
const PROMOTE: i32 = 2;

pub struct Payload {
    quota: i64,
    threshold: i64,
    used: AtomicI64,
}

impl Payload {
    fn available(&self) -> i64 {
        let limit = if self.quota == 0 {
            i64::MAX
        } else {
            self.quota
        };
        (limit - self.used.load(Ordering::Acquire)).max(0)
    }

    fn limit(&self, size: i64) -> i64 {
        size.saturating_add(self.available()).min(MAX_SIZE)
    }

    fn storage(&self, inline: bool, size: i64) -> i32 {
        if !inline {
            EXTERNAL
        } else if size > self.threshold {
            PROMOTE
        } else {
            INLINE
        }
    }
}

#[no_mangle]
pub extern "C" fn fk_silk_payload_new(quota: i64, threshold: i32) -> *mut Payload {
    Box::into_raw(Box::new(Payload {
        quota,
        threshold: i64::from(threshold),
        used: AtomicI64::new(0),
    }))
}

/// # Safety
/// Release the owning handle exactly once after the last borrow.
#[no_mangle]
pub unsafe extern "C" fn fk_silk_payload_free(state: *mut Payload) {
    drop(unsafe { Box::from_raw(state) });
}

#[no_mangle]
pub extern "C" fn fk_silk_payload_used(state: &Payload) -> i64 {
    state.used.load(Ordering::Acquire)
}

#[no_mangle]
pub extern "C" fn fk_silk_payload_free_bytes(state: &Payload) -> i64 {
    state.available()
}

#[no_mangle]
pub extern "C" fn fk_silk_payload_reset(state: &Payload, used: i64) -> i32 {
    if used < 0 {
        return INVALID;
    }
    state.used.store(used, Ordering::Release);
    0
}

#[no_mangle]
pub extern "C" fn fk_silk_payload_account(state: &Payload, previous: u64, size: u64) -> i32 {
    let (Ok(previous), Ok(size)) = (i64::try_from(previous), i64::try_from(size)) else {
        return INVALID;
    };
    let delta = size - previous;
    match state
        .used
        .try_update(Ordering::AcqRel, Ordering::Acquire, |n| {
            n.checked_add(delta).filter(|&next| next >= 0)
        }) {
        Ok(_) => 0,
        Err(_) => INVALID,
    }
}

#[no_mangle]
pub extern "C" fn fk_silk_payload_create_inline(state: &Payload) -> i32 {
    i32::from(state.threshold > 0)
}

// Scalar writes can accept a prefix. An overwrite in the existing logical
// extent remains legal even after reopening with a smaller quota.
#[no_mangle]
pub extern "C" fn fk_silk_payload_limit(
    state: &Payload,
    size: i64,
    offset: i64,
    count: i32,
) -> i32 {
    if size < 0 || offset < 0 || count < 0 {
        return INVALID;
    }
    if count == 0 {
        return 0;
    }
    if offset.checked_add(i64::from(count)).is_none() {
        return TOO_BIG;
    }
    let remaining = state.limit(size) - offset;
    if remaining <= 0 {
        NO_SPACE
    } else {
        remaining.min(i64::from(count)) as i32
    }
}

// A backend write or truncate is indivisible. Return the storage action
// only after validating the entire logical extent, including a sparse gap.
#[no_mangle]
pub extern "C" fn fk_silk_payload_write(
    state: &Payload,
    size: i64,
    offset: i64,
    count: i64,
    inline: i32,
    end: &mut i64,
) -> i32 {
    *end = 0;
    if size < 0 || offset < 0 || count < 0 {
        return INVALID;
    }
    let Some(stop) = offset.checked_add(count) else {
        return TOO_BIG;
    };
    if stop > MAX_SIZE {
        return TOO_BIG;
    }
    if stop > state.limit(size) {
        return NO_SPACE;
    }
    *end = stop;
    state.storage(inline != 0, size.max(stop))
}

#[no_mangle]
pub extern "C" fn fk_silk_payload_resize(
    state: &Payload,
    previous: i64,
    size: i64,
    inline: i32,
) -> i32 {
    if size < 0 || previous < 0 {
        return INVALID;
    }
    if size > MAX_SIZE {
        return TOO_BIG;
    }
    if size > state.limit(previous) {
        return NO_SPACE;
    }
    state.storage(inline != 0, size)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn volume(quota: i64) -> Payload {
        Payload {
            quota,
            threshold: 16,
            used: AtomicI64::new(0),
        }
    }

    #[test]
    fn sparse_short_write_and_quota_shrink() {
        let v = volume(80);
        assert_eq!(fk_silk_payload_reset(&v, 76), 0);
        assert_eq!(fk_silk_payload_limit(&v, 32, 34, 8), 2);
        assert_eq!(fk_silk_payload_limit(&v, 32, 36, 1), NO_SPACE);
        assert_eq!(fk_silk_payload_write(&v, 32, 34, 8, 0, &mut 0), NO_SPACE);
        assert_eq!(fk_silk_payload_resize(&v, 32, 37, 0), NO_SPACE);
        assert_eq!(fk_silk_payload_reset(&v, 96), 0);
        assert_eq!(v.available(), 0);
        assert_eq!(fk_silk_payload_limit(&v, 32, 24, 16), 8);
        assert_eq!(fk_silk_payload_resize(&v, 32, 0, 0), EXTERNAL);
        assert_eq!(fk_silk_payload_account(&v, 32, 0), 0);
        assert_eq!(v.available(), 16);
        assert_eq!(fk_silk_payload_account(&v, 66, 1), INVALID);
        assert_eq!(fk_silk_payload_used(&v), 64);
    }

    #[test]
    fn threshold_promotion_is_one_way() {
        let mut v = volume(0);
        assert_eq!(fk_silk_payload_create_inline(&v), 1);
        assert_eq!(fk_silk_payload_resize(&v, 0, 16, 1), INLINE);
        assert_eq!(fk_silk_payload_resize(&v, 16, 17, 1), PROMOTE);
        assert_eq!(fk_silk_payload_resize(&v, 17, 1, 0), EXTERNAL);
        let mut end = 0;
        assert_eq!(fk_silk_payload_write(&v, 16, 14, 3, 1, &mut end), PROMOTE);
        assert_eq!(end, 17);
        v.threshold = 0;
        assert_eq!(fk_silk_payload_create_inline(&v), 0);
        assert_eq!(fk_silk_payload_write(&v, 16, 1, 1, 1, &mut end), PROMOTE);
    }

    #[test]
    fn arithmetic_never_wraps_or_changes_usage_on_error() {
        let v = volume(0);
        assert_eq!(fk_silk_payload_limit(&v, 0, -1, 2), INVALID);
        assert_eq!(fk_silk_payload_limit(&v, 0, i64::MAX, 0), 0);
        assert_eq!(fk_silk_payload_limit(&v, 0, i64::MAX, 1), TOO_BIG);
        assert_eq!(fk_silk_payload_limit(&v, 0, MAX_SIZE - 1, 2), 1);
        assert_eq!(
            fk_silk_payload_write(&v, 0, MAX_SIZE, 1, 0, &mut 0),
            TOO_BIG
        );
        assert_eq!(fk_silk_payload_resize(&v, 0, MAX_SIZE + 1, 0), TOO_BIG);
        assert_eq!(fk_silk_payload_account(&v, 0, i64::MAX as u64), 0);
        assert_eq!(fk_silk_payload_account(&v, 1, 2), INVALID);
        assert_eq!(fk_silk_payload_used(&v), i64::MAX);
    }
}
