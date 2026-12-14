//! SysV shared-memory namespace policy; host retains backing files and VMAs.
use std::collections::HashMap;
#[derive(Clone, Copy)]
struct Segment {
    key: i32,
    size: u64,
    mapped: u64,
    mode: i32,
    uid: i32,
    gid: i32,
    cuid: i32,
    cgid: i32,
    attached: i32,
    removed: bool,
}
struct Attachment {
    mm: u64,
    address: u64,
    id: i32,
}
pub struct Shm {
    next: i32,
    by_id: HashMap<i32, Segment>,
    by_key: HashMap<i32, i32>,
    attaches: Vec<Attachment>,
}
impl Shm {
    fn permitted(s: Segment, uid: i32, gid: i32, flags: i32) -> bool {
        if uid == 0 {
            return true;
        }
        let shift = if s.uid == uid || s.cuid == uid {
            6
        } else if s.gid == gid || s.cgid == gid {
            3
        } else {
            0
        };
        let requested = (flags | (flags << 3) | (flags << 6)) & 0x1c0;
        requested & !(s.mode << (6 - shift)) == 0
    }
}
#[no_mangle]
pub extern "C" fn fk_shm_new() -> *mut Shm {
    Box::into_raw(Box::new(Shm {
        next: 1,
        by_id: HashMap::new(),
        by_key: HashMap::new(),
        attaches: Vec::new(),
    }))
}
/// # Safety
/// State must be live and not used after this call.
#[no_mangle]
pub unsafe extern "C" fn fk_shm_drop(state: *mut Shm) {
    if !state.is_null() {
        drop(unsafe { Box::from_raw(state) });
    }
}
/// Returns negative errno, 1 for an existing segment, or 0 for a newly reserved ID.
/// # Safety
/// State and outputs must be live and exclusively accessed by scheduler.
#[no_mangle]
pub unsafe extern "C" fn fk_shm_get_plan(
    state: *mut Shm,
    key: i32,
    size: u64,
    flags: i32,
    uid: i32,
    gid: i32,
    max: u64,
    id: *mut i32,
    mapped: *mut u64,
) -> i32 {
    let s = unsafe { &mut *state };
    if key != 0 {
        if let Some(existing) = s.by_key.get(&key).and_then(|id| s.by_id.get(id)) {
            if flags & 0x200 != 0 && flags & 0x400 != 0 {
                return -17;
            }
            if size > existing.size {
                return -22;
            }
            if !Shm::permitted(*existing, uid, gid, flags) {
                return -13;
            }
            unsafe {
                *id = s.by_key[&key];
                *mapped = existing.mapped;
            }
            return 1;
        }
    }
    if key != 0 && flags & 0x200 == 0 {
        return -2;
    }
    if size == 0 || size > max {
        return -22;
    }
    let Some(aligned) = size.checked_add(4095).map(|v| v & !4095) else {
        return -22;
    };
    if aligned > max {
        return -22;
    }
    let next = s.next;
    s.next = s.next.wrapping_add(1);
    unsafe {
        *id = next;
        *mapped = aligned;
    }
    0
}
/// # Safety
/// State must be live and exclusively accessed by scheduler.
#[no_mangle]
pub unsafe extern "C" fn fk_shm_commit(
    state: *mut Shm,
    id: i32,
    key: i32,
    size: u64,
    mapped: u64,
    mode: i32,
    uid: i32,
    gid: i32,
) -> i32 {
    let s = unsafe { &mut *state };
    if s.by_id.contains_key(&id) || (key != 0 && s.by_key.contains_key(&key)) {
        return 0;
    }
    s.by_id.insert(
        id,
        Segment {
            key,
            size,
            mapped,
            mode,
            uid,
            gid,
            cuid: uid,
            cgid: gid,
            attached: 0,
            removed: false,
        },
    );
    if key != 0 {
        s.by_key.insert(key, id);
    }
    1
}
/// # Safety
/// State must be live and exclusively accessed by scheduler.
#[no_mangle]
pub unsafe extern "C" fn fk_shm_permission(
    state: *const Shm,
    id: i32,
    uid: i32,
    gid: i32,
    flags: i32,
) -> i32 {
    unsafe { &*state }
        .by_id
        .get(&id)
        .map_or(0, |s| i32::from(Shm::permitted(*s, uid, gid, flags)))
}
/// # Safety
/// State must be live and exclusively accessed by scheduler.
#[no_mangle]
pub unsafe extern "C" fn fk_shm_attributes(
    state: *mut Shm,
    id: i32,
    uid: i32,
    gid: i32,
    mode: i32,
) {
    if let Some(s) = unsafe { &mut *state }.by_id.get_mut(&id) {
        s.uid = uid;
        s.gid = gid;
        s.mode = mode;
    }
}
/// # Safety
/// State must be live and exclusively accessed by scheduler.
#[no_mangle]
pub unsafe extern "C" fn fk_shm_attach(state: *mut Shm, mm: u64, address: u64, id: i32) -> i32 {
    let s = unsafe { &mut *state };
    let Some(segment) = s.by_id.get_mut(&id) else {
        return 0;
    };
    segment.attached += 1;
    s.attaches.push(Attachment { mm, address, id });
    1
}
/// # Safety
/// State must be live and exclusively accessed by scheduler.
#[no_mangle]
pub unsafe extern "C" fn fk_shm_find(state: *const Shm, mm: u64, address: u64) -> i32 {
    unsafe { &*state }
        .attaches
        .iter()
        .position(|a| a.mm == mm && a.address == address)
        .map_or(-1, |i| i as i32)
}
/// Return last attachment for an MM, or last one overlapping a range.
/// # Safety
/// State must be live and exclusively accessed by scheduler.
#[no_mangle]
pub unsafe extern "C" fn fk_shm_find_last(
    state: *const Shm,
    mm: u64,
    start: u64,
    end: u64,
    task_size: u64,
    range: i32,
) -> i32 {
    let s = unsafe { &*state };
    s.attaches
        .iter()
        .rposition(|a| {
            if a.mm != mm {
                return false;
            }
            if range == 0 {
                return true;
            }
            let Some(seg) = s.by_id.get(&a.id) else {
                return false;
            };
            a.address < task_size
                && seg.mapped <= task_size - a.address
                && a.address < end
                && a.address + seg.mapped > start
        })
        .map_or(-1, |i| i as i32)
}
/// Detach the indexed entry; returns 2 if the removed segment must be destroyed,
/// 1 otherwise, or 0 on stale index. The managed VMA/driver work is separate.
/// # Safety
/// State and output must be live and exclusively accessed by scheduler.
#[no_mangle]
pub unsafe extern "C" fn fk_shm_detach(state: *mut Shm, index: usize, id: *mut i32) -> i32 {
    let s = unsafe { &mut *state };
    if index >= s.attaches.len() {
        return 0;
    }
    let attach = s.attaches.remove(index);
    unsafe {
        *id = attach.id;
    }
    if let Some(seg) = s.by_id.get_mut(&attach.id) {
        seg.attached -= 1;
        if seg.removed && seg.attached == 0 {
            return 2;
        }
    }
    1
}
/// Mark segment for removal and unlink its key. Returns 2 if immediately dead.
/// # Safety
/// State must be live and exclusively accessed by scheduler.
#[no_mangle]
pub unsafe extern "C" fn fk_shm_mark_removed(state: *mut Shm, id: i32) -> i32 {
    let s = unsafe { &mut *state };
    let Some(seg) = s.by_id.get_mut(&id) else {
        return 0;
    };
    seg.removed = true;
    if seg.key != 0 {
        s.by_key.remove(&seg.key);
        seg.key = 0;
    }
    if seg.attached == 0 {
        2
    } else {
        1
    }
}
/// # Safety
/// State must be live and exclusively accessed by scheduler.
#[no_mangle]
pub unsafe extern "C" fn fk_shm_destroy(state: *mut Shm, id: i32) {
    let s = unsafe { &mut *state };
    if let Some(seg) = s.by_id.remove(&id) {
        if seg.key != 0 {
            s.by_key.remove(&seg.key);
        }
    }
}
/// # Safety
/// State must be live and exclusively accessed by scheduler.
#[no_mangle]
pub unsafe extern "C" fn fk_shm_empty(state: *const Shm) -> i32 {
    let s = unsafe { &*state };
    i32::from(s.next == 1 && s.by_id.is_empty() && s.attaches.is_empty())
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn namespace_permissions_key_removal_and_deferred_destroy() {
        unsafe {
            let state = fk_shm_new();
            let mut id = 0;
            let mut mapped = 0;
            assert_eq!(
                fk_shm_get_plan(
                    state,
                    7,
                    1,
                    0x200 | 0x180,
                    11,
                    12,
                    8192,
                    &mut id,
                    &mut mapped
                ),
                0
            );
            assert_eq!((id, mapped), (1, 4096));
            assert_eq!(fk_shm_commit(state, id, 7, 1, mapped, 0x180, 11, 12), 1);
            let mut existing = 0;
            assert_eq!(
                fk_shm_get_plan(
                    state,
                    7,
                    1,
                    0x200 | 0x400,
                    11,
                    12,
                    8192,
                    &mut existing,
                    &mut mapped
                ),
                -17
            );
            assert_eq!(
                fk_shm_get_plan(state, 7, 1, 0x100, 99, 99, 8192, &mut existing, &mut mapped),
                -13
            );
            assert_eq!(
                fk_shm_get_plan(state, 7, 1, 0x100, 11, 12, 8192, &mut existing, &mut mapped),
                1
            );
            assert_eq!(existing, id);
            assert_eq!(fk_shm_attach(state, 9, 0x1000, id), 1);
            assert_eq!(fk_shm_attach(state, 9, 0x5000, id), 1);
            assert_eq!(fk_shm_mark_removed(state, id), 1);
            assert_eq!(
                fk_shm_get_plan(state, 7, 1, 0, 11, 12, 8192, &mut existing, &mut mapped),
                -2
            );
            assert_eq!(fk_shm_find_last(state, 9, 0x4000, 0x6000, 0x10000, 1), 1);
            assert_eq!(fk_shm_detach(state, 1, &mut existing), 1);
            assert_eq!(fk_shm_find(state, 9, 0x1000), 0);
            assert_eq!(fk_shm_detach(state, 0, &mut existing), 2);
            fk_shm_destroy(state, id);
            fk_shm_drop(state);
        }
    }
}
