//! Directory cache indexes exact filename bytes to host-owned dentry roots.
//! Bucket slot reuse and within-bucket ordering mirror FsNameMap enumeration.
use std::collections::HashMap;
use std::slice;

struct Bucket {
    hash: i32,
    entries: Vec<(Vec<u8>, u64)>,
}
#[derive(Default)]
pub struct Dcache {
    by_hash: HashMap<i32, usize>,
    buckets: Vec<Option<Bucket>>,
    free: Vec<usize>,
    count: usize,
}
impl Dcache {
    fn lookup(&self, hash: i32, name: &[u8]) -> u64 {
        self.by_hash
            .get(&hash)
            .and_then(|&i| self.buckets[i].as_ref())
            .and_then(|b| b.entries.iter().find(|e| e.0 == name))
            .map_or(0, |e| e.1)
    }
    fn set(&mut self, hash: i32, name: &[u8], root: u64) -> u64 {
        assert_ne!(root, 0);
        let i = match self.by_hash.get(&hash) {
            Some(&i) => i,
            None => {
                let i = self.free.pop().unwrap_or(self.buckets.len());
                if i == self.buckets.len() {
                    self.buckets.push(None);
                }
                self.buckets[i] = Some(Bucket {
                    hash,
                    entries: Vec::new(),
                });
                self.by_hash.insert(hash, i);
                i
            }
        };
        let entries = &mut self.buckets[i].as_mut().unwrap().entries;
        if let Some(entry) = entries.iter_mut().find(|e| e.0 == name) {
            return std::mem::replace(&mut entry.1, root);
        }
        entries.push((name.to_vec(), root));
        self.count += 1;
        0
    }
    fn remove(&mut self, hash: i32, name: &[u8]) -> u64 {
        let Some(&i) = self.by_hash.get(&hash) else {
            return 0;
        };
        let bucket = self.buckets[i].as_mut().unwrap();
        let Some(position) = bucket.entries.iter().position(|e| e.0 == name) else {
            return 0;
        };
        let (_, root) = bucket.entries.remove(position);
        self.count -= 1;
        if bucket.entries.is_empty() {
            self.by_hash.remove(&bucket.hash);
            self.buckets[i] = None;
            self.free.push(i);
        }
        root
    }
}
unsafe fn name<'a>(bytes: *const u8, len: usize) -> &'a [u8] {
    if len == 0 {
        &[]
    } else {
        unsafe { slice::from_raw_parts(bytes, len) }
    }
}
#[no_mangle]
pub extern "C" fn fk_dcache_new() -> *mut Dcache {
    Box::into_raw(Box::default())
}
#[no_mangle]
pub unsafe extern "C" fn fk_dcache_drop(cache: *mut Dcache) {
    drop(unsafe { Box::from_raw(cache) });
}
#[no_mangle]
pub extern "C" fn fk_dcache_count(cache: &Dcache) -> usize {
    cache.count
}
#[no_mangle]
pub unsafe extern "C" fn fk_dcache_lookup(
    cache: &Dcache,
    hash: i32,
    bytes: *const u8,
    len: usize,
) -> u64 {
    cache.lookup(hash, unsafe { name(bytes, len) })
}
#[no_mangle]
pub unsafe extern "C" fn fk_dcache_set(
    cache: &mut Dcache,
    hash: i32,
    bytes: *const u8,
    len: usize,
    root: u64,
) -> u64 {
    cache.set(hash, unsafe { name(bytes, len) }, root)
}
#[no_mangle]
pub unsafe extern "C" fn fk_dcache_remove(
    cache: &mut Dcache,
    hash: i32,
    bytes: *const u8,
    len: usize,
) -> u64 {
    cache.remove(hash, unsafe { name(bytes, len) })
}
#[no_mangle]
pub unsafe extern "C" fn fk_dcache_snapshot(
    cache: &Dcache,
    output: *mut u64,
    capacity: usize,
) -> usize {
    if capacity >= cache.count {
        let mut i = 0;
        for bucket in cache.buckets.iter().flatten() {
            for (_, root) in &bucket.entries {
                unsafe {
                    output.add(i).write(*root);
                }
                i += 1;
            }
        }
    }
    cache.count
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn byte_names_collisions_replacement_and_bucket_reuse() {
        let mut cache = Dcache::default();
        assert_eq!(cache.set(1, &[0xff], 1), 0);
        assert_eq!(cache.set(2, b"b", 2), 0);
        assert_eq!(cache.set(1, b"c", 3), 0);
        assert_eq!(cache.set(1, &[0xff], 4), 1);
        assert_eq!(cache.lookup(1, &[0xff]), 4);
        assert_eq!(cache.remove(2, b"b"), 2);
        assert_eq!(cache.set(3, b"d", 5), 0);
        let mut output = [0; 3];
        assert_eq!(
            unsafe { fk_dcache_snapshot(&cache, output.as_mut_ptr(), 3) },
            3
        );
        assert_eq!(output, [4, 3, 5]);
        assert_eq!(cache.remove(1, &[0xff]), 4);
        assert_eq!(cache.remove(1, &[0xff]), 0);
    }
    #[test]
    fn snapshot_requires_complete_buffer_and_empty_name() {
        let mut cache = Dcache::default();
        unsafe {
            fk_dcache_set(&mut cache, 0, std::ptr::null(), 0, 3);
            fk_dcache_set(&mut cache, 1, b"x".as_ptr(), 1, 4);
            let mut roots = [99; 2];
            assert_eq!(fk_dcache_snapshot(&cache, roots.as_mut_ptr(), 1), 2);
            assert_eq!(roots, [99, 99]);
            assert_eq!(fk_dcache_snapshot(&cache, roots.as_mut_ptr(), 2), 2);
            assert_eq!(roots, [3, 4]);
        }
    }
}

// The managed dentry keeps the driver objects alive; this state is the authority
// for its identity and cache/lifetime counters. Each operation is serialized so
// a mount pin and an unhash cannot both succeed.
use std::sync::atomic::{AtomicI64, Ordering};
use std::sync::Mutex;
static NEXT_DENTRY_ID: AtomicI64 = AtomicI64::new(1);

#[derive(Default)]
struct DentryFields {
    refs: i32,
    pins: i32,
    hashed: bool,
    renaming: bool,
    positive: bool,
    binding_token: u64,
    binding_next: u64,
    binding_before: bool,
}
pub struct DentryState {
    id: i64,
    fields: Mutex<DentryFields>,
}
#[no_mangle]
pub extern "C" fn fk_dentry_new() -> *mut DentryState {
    let id = NEXT_DENTRY_ID.fetch_add(1, Ordering::Relaxed);
    assert!(id > 0, "dentry identity exhausted");
    Box::into_raw(Box::new(DentryState {
        id,
        fields: Mutex::new(DentryFields::default()),
    }))
}
#[no_mangle]
pub unsafe extern "C" fn fk_dentry_drop(state: *mut DentryState) {
    drop(unsafe { Box::from_raw(state) });
}
#[no_mangle]
pub extern "C" fn fk_dentry_id(state: &DentryState) -> i64 {
    state.id
}
#[no_mangle]
pub extern "C" fn fk_dentry_refs(state: &DentryState) -> i32 {
    state.fields.lock().unwrap().refs
}
#[no_mangle]
pub extern "C" fn fk_dentry_hashed(state: &DentryState) -> i32 {
    state.fields.lock().unwrap().hashed as i32
}
#[no_mangle]
pub extern "C" fn fk_dentry_mounted(state: &DentryState) -> i32 {
    (state.fields.lock().unwrap().pins != 0) as i32
}
#[no_mangle]
pub extern "C" fn fk_dentry_positive(state: &DentryState) -> i32 {
    state.fields.lock().unwrap().positive as i32
}
#[no_mangle]
pub extern "C" fn fk_dentry_set_positive(state: &DentryState, positive: i32) {
    state.fields.lock().unwrap().positive = positive != 0;
}
// Stage positive/negative ownership while the host superblock gate excludes
// competing cache mutations. The token allows rollback if host attachment fails.
#[no_mangle]
pub extern "C" fn fk_dentry_binding_begin(state: &DentryState, positive: i32) -> u64 {
    let mut fields = state.fields.lock().unwrap();
    let target = positive != 0;
    if fields.binding_token != 0 || fields.positive == target {
        return 0;
    }
    fields.binding_next = fields.binding_next.wrapping_add(1).max(1);
    fields.binding_token = fields.binding_next;
    fields.binding_before = fields.positive;
    fields.positive = target;
    fields.binding_token
}
#[no_mangle]
pub extern "C" fn fk_dentry_binding_finish(state: &DentryState, token: u64, commit: i32) -> i32 {
    let mut fields = state.fields.lock().unwrap();
    if token == 0 || fields.binding_token != token {
        return 0;
    }
    if commit == 0 {
        fields.positive = fields.binding_before;
    }
    fields.binding_token = 0;
    1
}
// Evaluate eviction eligibility using native ref/pin state plus host topology.
#[no_mangle]
pub extern "C" fn fk_dentry_reclaimable(
    state: &DentryState,
    tracked: i32,
    root: i32,
    protected: i32,
) -> i32 {
    let fields = state.fields.lock().unwrap();
    (tracked != 0 && root == 0 && protected == 0 && fields.refs == 0 && fields.pins == 0) as i32
}
// Returns the previous count, or -1 on underflow/overflow.
#[no_mangle]
pub extern "C" fn fk_dentry_ref(state: &DentryState, delta: i32) -> i32 {
    let mut fields = state.fields.lock().unwrap();
    let before = fields.refs;
    let Some(after) = before.checked_add(delta) else {
        return -1;
    };
    if after < 0 || (delta != 1 && delta != -1) {
        return -1;
    }
    fields.refs = after;
    before
}
// Returns zero when a transition would violate the mounted cache invariant.
#[no_mangle]
pub extern "C" fn fk_dentry_hash(state: &DentryState, hashed: i32) -> i32 {
    let mut fields = state.fields.lock().unwrap();
    if hashed == 0 && fields.pins != 0 {
        return 0;
    }
    fields.hashed = hashed != 0;
    1
}
#[no_mangle]
pub extern "C" fn fk_dentry_pin(state: &DentryState, delta: i32) -> i32 {
    let mut fields = state.fields.lock().unwrap();
    let Some(after) = fields.pins.checked_add(delta) else {
        return 0;
    };
    if after < 0
        || (delta != 1 && delta != -1)
        || (delta == 1 && (!fields.hashed || fields.renaming))
    {
        return 0;
    }
    fields.pins = after;
    1
}

// A rename may await a filesystem driver. Keep the exclusion bit set while
// it runs, without keeping a mutex guard or a pointer into the managed heap.
#[no_mangle]
pub extern "C" fn fk_dentry_begin_rename(state: &DentryState) -> i32 {
    let mut fields = state.fields.lock().unwrap();
    if fields.pins != 0 || fields.renaming {
        return 0;
    }
    fields.renaming = true;
    1
}

#[no_mangle]
pub extern "C" fn fk_dentry_end_rename(state: &DentryState) {
    state.fields.lock().unwrap().renaming = false;
}

#[no_mangle]
pub extern "C" fn fk_dentry_renaming(state: &DentryState) -> i32 {
    state.fields.lock().unwrap().renaming as i32
}

#[cfg(test)]
mod dentry_state_tests {
    use super::*;
    #[test]
    fn binding_tokens_reject_conflicts_and_roll_back() {
        let state = DentryState {
            id: 1,
            fields: Mutex::new(DentryFields::default()),
        };
        let token = fk_dentry_binding_begin(&state, 1);
        assert_ne!(token, 0);
        assert_eq!(fk_dentry_binding_begin(&state, 0), 0);
        assert_eq!(fk_dentry_binding_finish(&state, token + 1, 1), 0);
        assert_eq!(fk_dentry_binding_finish(&state, token, 0), 1);
        assert_eq!(fk_dentry_positive(&state), 0);
        let token = fk_dentry_binding_begin(&state, 1);
        assert_eq!(fk_dentry_binding_finish(&state, token, 1), 1);
        assert_eq!(fk_dentry_positive(&state), 1);
        let token = fk_dentry_binding_begin(&state, 0);
        assert_eq!(fk_dentry_binding_finish(&state, token, 1), 1);
        assert_eq!(fk_dentry_positive(&state), 0);
    }

    #[test]
    fn pins_guard_hash_and_refs_reject_underflow() {
        let state = DentryState {
            id: 1,
            fields: Mutex::new(DentryFields::default()),
        };
        assert_eq!(fk_dentry_positive(&state), 0);
        fk_dentry_set_positive(&state, 1);
        assert_eq!(fk_dentry_positive(&state), 1);
        assert_eq!(fk_dentry_reclaimable(&state, 1, 0, 0), 1);
        assert_eq!(fk_dentry_reclaimable(&state, 1, 1, 0), 0);
        assert_eq!(fk_dentry_reclaimable(&state, 1, 0, 1), 0);
        assert_eq!(fk_dentry_pin(&state, 1), 0);
        assert_eq!(fk_dentry_hash(&state, 1), 1);
        assert_eq!(fk_dentry_begin_rename(&state), 1);
        assert_eq!(fk_dentry_begin_rename(&state), 0);
        assert_eq!(fk_dentry_pin(&state, 1), 0);
        fk_dentry_end_rename(&state);
        assert_eq!(fk_dentry_pin(&state, 1), 1);
        assert_eq!(fk_dentry_reclaimable(&state, 1, 0, 0), 0);
        assert_eq!(fk_dentry_begin_rename(&state), 0);
        assert_eq!(fk_dentry_hash(&state, 0), 0);
        assert_eq!(fk_dentry_ref(&state, -1), -1);
        assert_eq!(fk_dentry_ref(&state, 1), 0);
        assert_eq!(fk_dentry_ref(&state, -1), 1);
        assert_eq!(fk_dentry_pin(&state, -1), 1);
        assert_eq!(fk_dentry_pin(&state, -1), 0);
        assert_eq!(fk_dentry_hash(&state, 0), 1);
    }
    #[test]
    fn concurrent_pins_and_hash_transitions_preserve_invariant() {
        let state = std::sync::Arc::new(DentryState {
            id: 1,
            fields: Mutex::new(DentryFields::default()),
        });
        fk_dentry_hash(&state, 1);
        std::thread::scope(|scope| {
            for _ in 0..8 {
                let state = state.clone();
                scope.spawn(move || {
                    for _ in 0..1000 {
                        if fk_dentry_pin(&state, 1) != 0 {
                            assert_eq!(fk_dentry_hash(&state, 0), 0);
                            assert_eq!(fk_dentry_pin(&state, -1), 1);
                        }
                        fk_dentry_hash(&state, 1);
                    }
                });
            }
        });
        assert_eq!(fk_dentry_mounted(&state), 0);
    }
}

// Superblock tracks roots in the host; this state decides membership and LRU order.
#[derive(Default)]
pub struct DentryLru {
    tracked: std::collections::HashSet<i64>,
    nodes: HashMap<i64, (Option<i64>, Option<i64>)>,
    first: Option<i64>,
    last: Option<i64>,
}
impl DentryLru {
    fn remove(&mut self, id: i64) {
        let Some((prev, next)) = self.nodes.remove(&id) else {
            return;
        };
        if let Some(prev) = prev {
            self.nodes.get_mut(&prev).unwrap().1 = next;
        } else {
            self.first = next;
        }
        if let Some(next) = next {
            self.nodes.get_mut(&next).unwrap().0 = prev;
        } else {
            self.last = prev;
        }
    }
    fn idle(&mut self, id: i64) {
        if self.nodes.contains_key(&id) {
            return;
        }
        if let Some(last) = self.last {
            self.nodes.get_mut(&last).unwrap().1 = Some(id);
        } else {
            self.first = Some(id);
        }
        self.nodes.insert(id, (self.last, None));
        self.last = Some(id);
    }
}
#[no_mangle]
pub extern "C" fn fk_dentry_lru_new() -> *mut DentryLru {
    Box::into_raw(Box::default())
}
#[no_mangle]
pub unsafe extern "C" fn fk_dentry_lru_drop(lru: *mut DentryLru) {
    drop(unsafe { Box::from_raw(lru) });
}
#[no_mangle]
pub extern "C" fn fk_dentry_lru_register(lru: &mut DentryLru, id: i64, idle: i32) -> i32 {
    if !lru.tracked.insert(id) {
        return 0;
    }
    if idle != 0 {
        lru.idle(id);
    }
    1
}
#[no_mangle]
pub extern "C" fn fk_dentry_lru_unregister(lru: &mut DentryLru, id: i64) -> i32 {
    if !lru.tracked.remove(&id) {
        return 0;
    }
    lru.remove(id);
    1
}
#[no_mangle]
pub extern "C" fn fk_dentry_lru_acquire(lru: &mut DentryLru, id: i64) {
    lru.remove(id);
}
#[no_mangle]
pub extern "C" fn fk_dentry_lru_idle(lru: &mut DentryLru, id: i64) -> i32 {
    if !lru.tracked.contains(&id) {
        return 0;
    }
    lru.idle(id);
    1
}
#[no_mangle]
pub extern "C" fn fk_dentry_lru_clear(lru: &mut DentryLru) {
    *lru = DentryLru::default();
}
#[no_mangle]
pub unsafe extern "C" fn fk_dentry_lru_snapshot(
    lru: &DentryLru,
    output: *mut i64,
    capacity: usize,
) -> usize {
    if capacity >= lru.nodes.len() {
        let mut cursor = lru.first;
        let mut i = 0;
        while let Some(id) = cursor {
            unsafe {
                output.add(i).write(id);
            }
            cursor = lru.nodes[&id].1;
            i += 1;
        }
    }
    lru.nodes.len()
}
#[cfg(test)]
mod lru_tests {
    use super::*;
    #[test]
    fn tracking_acquire_idle_and_unregister() {
        let mut lru = DentryLru::default();
        assert_eq!(fk_dentry_lru_idle(&mut lru, 1), 0);
        assert_eq!(fk_dentry_lru_register(&mut lru, 1, 1), 1);
        assert_eq!(fk_dentry_lru_register(&mut lru, 2, 1), 1);
        assert_eq!(fk_dentry_lru_register(&mut lru, 1, 1), 0);
        fk_dentry_lru_acquire(&mut lru, 1);
        assert_eq!(fk_dentry_lru_idle(&mut lru, 1), 1);
        assert_eq!(fk_dentry_lru_idle(&mut lru, 1), 1);
        let mut ids = [0; 2];
        assert_eq!(
            unsafe { fk_dentry_lru_snapshot(&lru, ids.as_mut_ptr(), 2) },
            2
        );
        assert_eq!(ids, [2, 1]);
        assert_eq!(fk_dentry_lru_unregister(&mut lru, 2), 1);
        assert_eq!(fk_dentry_lru_unregister(&mut lru, 2), 0);
    }
}
// The directory adapter stages the new CLR root before committing, then retires
// the previous root. No managed calls occur between pin validation, hash state
// changes and publication. Concurrent exchanges acquire state locks by identity.
#[no_mangle]
pub unsafe extern "C" fn fk_dcache_publish(
    cache: &mut Dcache,
    hash: i32,
    bytes: *const u8,
    len: usize,
    old: u64,
    next: u64,
    before: &DentryState,
    after: &DentryState,
) -> i32 {
    let key = unsafe { name(bytes, len) };
    if cache.lookup(hash, key) != old || (old == 0 && next == 0) {
        return 0;
    }
    if old != 0 && (next == 0 || before.id != after.id) {
        let mut new = if next != 0 && after.id < before.id {
            Some(after.fields.lock().unwrap())
        } else {
            None
        };
        let mut previous = before.fields.lock().unwrap();
        if previous.pins != 0 {
            return 0;
        }
        if next == 0 {
            cache.remove(hash, key);
        } else {
            let replacement = new.get_or_insert_with(|| after.fields.lock().unwrap());
            cache.set(hash, key, next);
            replacement.hashed = true;
        }
        previous.hashed = false;
    } else {
        let mut current = after.fields.lock().unwrap();
        cache.set(hash, key, next);
        current.hashed = true;
    }
    1
}

#[cfg(test)]
mod publication_tests {
    use super::*;
    #[test]
    fn pin_and_stale_slot_cannot_be_overwritten() {
        let a = unsafe { Box::from_raw(fk_dentry_new()) };
        let b = unsafe { Box::from_raw(fk_dentry_new()) };
        let mut cache = Dcache::default();
        let change = |c: &mut Dcache, old, new, x: &DentryState, y: &DentryState| unsafe {
            fk_dcache_publish(c, 1, b"name".as_ptr(), 4, old, new, x, y)
        };
        assert_eq!(change(&mut cache, 0, 1, &a, &a), 1);
        assert_eq!(fk_dentry_pin(&a, 1), 1);
        assert_eq!(change(&mut cache, 1, 2, &a, &b), 0);
        assert_eq!(change(&mut cache, 1, 0, &a, &a), 0);
        assert_eq!(cache.lookup(1, b"name"), 1);
        assert_eq!(fk_dentry_pin(&a, -1), 1);
        assert_eq!(change(&mut cache, 1, 2, &a, &b), 1);
        assert_eq!(fk_dentry_hashed(&a), 0);
        assert_eq!(fk_dentry_hashed(&b), 1);
        assert_eq!(change(&mut cache, 1, 0, &a, &a), 0);
        assert_eq!(change(&mut cache, 2, 0, &b, &b), 1);
        assert_eq!(fk_dentry_hashed(&b), 0);
    }
}
