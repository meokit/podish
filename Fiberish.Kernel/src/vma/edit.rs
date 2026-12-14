//! One address-space edit can affect several adjacent VMAs. Construct every
//! resulting fragment before calling host writeback or touching the index.
//! Retain the original identity for the first surviving piece of each VMA.
use super::*;

const REMOVE: u32 = 0;
const PROTECT: u32 = 1;
const DONTFORK: u32 = 2;
const WIPE: u32 = 3;
const UNLOCK: u32 = 4;
const SPLIT: u32 = 5;
const REMAP: u32 = 6;

#[repr(C)]
pub struct Request {
    start: u64,
    end: u64,
    offset: i64,
    pgoff: u64,
    first: i32,
    after: i32,
    limit: i32,
    kind: u32,
    value: u32,
    file_edges: u32,
}
#[repr(C)]
#[derive(Default, Clone, Copy)]
pub struct Summary {
    count: i32,
    output: i32,
    reset: i32,
}
#[repr(C)]
#[derive(Default, Clone, Copy)]
pub struct Step {
    start: u64,
    end: u64,
    old_end: u64,
    old_perms: u32,
    perms: u32,
    output: i32,
    pieces: i32,
    middle: i32,
    right: i32,
}
struct Fragment {
    range: Arc<Range>,
    // Only an existing identity needs to be updated in place at commit.
    update: Option<Box<Snapshot>>,
}
struct Snapshot {
    start: u64,
    end: u64,
    fields: [u64; METADATA_COUNT],
    labels: Labels,
}
impl Snapshot {
    fn slice(source: &Range, start: u64, end: u64, file: bool) -> Option<Self> {
        if start >= end || end > source.end() {
            return None;
        }
        let mut fields = std::array::from_fn(|i| source.field(i));
        let delta = start.checked_sub(source.start())?;
        fields[PGOFF] = fields[PGOFF].checked_add(delta / PAGE)?;
        if fields[PGOFF] > u32::MAX as u64 {
            return None;
        }
        if delta != 0 {
            fields[OFFSET] = if file {
                (fields[OFFSET] as i64).checked_add(i64::try_from(delta).ok()?)? as u64
            } else {
                0
            };
        }
        fields[ZERO_START] = fields[ZERO_START].max(start);
        fields[ZERO_END] = fields[ZERO_END].min(end);
        if fields[ZERO_START] >= fields[ZERO_END] {
            fields[ZERO_START] = 0;
            fields[ZERO_END] = 0;
        }
        Some(Self {
            start,
            end,
            fields,
            labels: source.labels.lock().unwrap().clone(),
        })
    }
    fn apply(&mut self, r: &Request) -> Option<()> {
        match r.kind {
            PROTECT => self.fields[PERMS] = r.value as u64,
            DONTFORK => self.fields[DONT_FORK] = u64::from(r.value != 0),
            WIPE => self.fields[WIPE_ON_FORK] = u64::from(r.value != 0),
            UNLOCK => {
                self.fields[FLAGS] &= !LOCKED;
                self.fields[LOCK_ON_FAULT] = 0;
            }
            SPLIT => {}
            REMAP => {
                let delta = self.start - r.start;
                self.fields[OFFSET] = r.offset.checked_add(i64::try_from(delta).ok()?)? as u64;
                let page = r.pgoff.checked_add(delta / PAGE)?;
                if page.checked_add((self.end - self.start).div_ceil(PAGE))? > u32::MAX as u64 {
                    return None;
                }
                self.fields[PGOFF] = page;
            }
            _ => return None,
        }
        Some(())
    }
    fn write(&self, area: &Range) {
        *area.labels.lock().unwrap() = self.labels.clone();
        area.start.store(self.start, Ordering::Release);
        area.end.store(self.end, Ordering::Release);
        for (slot, &v) in area.metadata.iter().zip(&self.fields) {
            slot.store(v, Ordering::Release);
        }
    }
}

pub struct Edit {
    generation: u64,
    owner: Weak<AtomicU64>,
    first: usize,
    steps: Vec<Step>,
    output: Vec<Fragment>,
    committed: bool,
}
impl Edit {
    fn prepare(index: &Index, r: &Request) -> Option<(Self, Summary)> {
        let entries = index.entries.read().unwrap();
        let (first, after) = (
            usize::try_from(r.first).ok()?,
            usize::try_from(r.after).ok()?,
        );
        if first >= after
            || after > entries.len()
            || r.start >= r.end
            || r.kind > REMAP
            || first > 0 && entries[first - 1].end() > r.start
            || after < entries.len() && entries[after].start() < r.end
        {
            return None;
        }
        let mut plan = Self {
            generation: fk_vm_generation(index),
            owner: Arc::downgrade(&index.generation),
            first,
            steps: Vec::with_capacity(after - first),
            output: Vec::with_capacity(after - first + 2),
            committed: false,
        };
        let mut reset = false;
        let mut cursor = r.start;
        let mut extra = 0;
        for i in first..after {
            let area = &entries[i];
            let file =
                (i == first && r.file_edges & 1 != 0) || (i + 1 == after && r.file_edges & 2 != 0);
            let removing = r.kind == REMOVE;
            let add = plan_edit(area, r.start, r.end, file as i32, PAGE, (!removing) as u32);
            if add < 0 || !removing && area.start() > cursor {
                return None;
            }
            extra += add as usize;
            let start = area.start().max(r.start);
            let end = area.end().min(r.end);
            cursor = end;
            let mut step = Step {
                start,
                end,
                old_end: area.end(),
                old_perms: area.field(PERMS) as u32,
                perms: area.field(PERMS) as u32,
                output: plan.output.len() as i32,
                pieces: 0,
                middle: -1,
                right: -1,
            };
            for (part, lo, hi) in [
                (0, area.start(), start),
                (1, start, end),
                (2, end, area.end()),
            ] {
                if lo >= hi || removing && part == 1 {
                    continue;
                }
                let mut state = Snapshot::slice(area, lo, hi, file)?;
                if part == 1 {
                    state.apply(r)?;
                    step.middle = plan.output.len() as i32;
                    step.perms = state.fields[PERMS] as u32;
                    reset |= (step.old_perms ^ step.perms) & EXEC as u32 != 0;
                } else if part == 2 {
                    step.right = plan.output.len() as i32;
                }
                let fragment = if step.pieces == 0 {
                    Fragment {
                        range: area.clone(),
                        update: Some(Box::new(state)),
                    }
                } else {
                    let range = Arc::new(Range::default());
                    state.write(&range);
                    Fragment {
                        range,
                        update: None,
                    }
                };
                plan.output.push(fragment);
                step.pieces += 1;
            }
            plan.steps.push(step);
        }
        if (r.kind != REMOVE && cursor != r.end)
            || (extra > 0 && entries.len() + extra > r.limit.max(0) as usize)
        {
            return None;
        }
        let summary = Summary {
            count: plan.steps.len() as i32,
            output: plan.output.len() as i32,
            reset: reset as i32,
        };
        Some((plan, summary))
    }
    fn commit(&mut self, index: &Index) -> bool {
        let mut entries = index.entries.write().unwrap();
        if self.committed
            || !self.owner.ptr_eq(&Arc::downgrade(&index.generation))
            || self.generation != fk_vm_generation(index)
        {
            return false;
        }
        let old_len = self.steps.len();
        let new_len = self.output.len();
        entries.reserve(new_len.saturating_sub(old_len));
        for (n, step) in self.steps.iter().enumerate() {
            if step.pieces == 0 {
                entries[self.first + n].unregister(&index.generation);
            }
        }
        for (n, fragment) in self.output.iter().enumerate() {
            if let Some(update) = &fragment.update {
                update.write(&fragment.range);
                fragment.range.changed_except(Some(&index.generation));
            } else {
                fragment.range.register(&index.generation);
            }
            if n < old_len {
                entries[self.first + n] = fragment.range.clone();
            } else {
                entries.insert(self.first + n, fragment.range.clone());
            }
        }
        if old_len > new_len {
            entries.drain(self.first + new_len..self.first + old_len);
        }
        index.generation.fetch_add(1, Ordering::Release);
        self.committed = true;
        true
    }
}

#[no_mangle]
pub extern "C" fn fk_vm_edit_new(index: &Index, r: &Request, out: &mut Summary) -> *mut Edit {
    let Some((edit, summary)) = Edit::prepare(index, r) else {
        return std::ptr::null_mut();
    };
    *out = summary;
    Box::into_raw(Box::new(edit))
}
// Validate the entire window before splitting it, including no-op name
// changes that must succeed at max_map_count. The host only supplies whether
// any of the attached driver roots represents a file.
#[no_mangle]
pub unsafe extern "C" fn fk_vm_edit_metadata(
    index: &Index,
    r: &Request,
    any_file: i32,
    data: *const u16,
    len: i32,
    out: &mut Summary,
    result: &mut i32,
) -> *mut Edit {
    let failed = std::ptr::null_mut();
    *result = -12;
    let (mut first, mut after) = (0, 0);
    if fk_vm_contiguous_window(index, r.start, r.end, &mut first, &mut after) == 0
        || first != r.first
        || after != r.after
    {
        return failed;
    }
    let name = label_slice(data, len);
    *result = -22;
    if any_file != 0 {
        return failed;
    }
    {
        let entries = index.entries.read().unwrap();
        if after as usize > entries.len() {
            return failed;
        }
        let window = || entries.range(first as usize..after as usize);
        match r.kind {
            WIPE if window().all(|a| a.field(FLAGS) & (PRIVATE | SHARED) == PRIVATE) => {}
            SPLIT if window().all(|a| a.field(FLAGS) & 0x20 != 0) => {
                if window().all(|a| a.labels.lock().unwrap()[1].as_deref() == name) {
                    *result = 0;
                    return failed;
                }
            }
            _ => return failed,
        }
    }
    *result = -12;
    let Some((mut edit, summary)) = Edit::prepare(index, r) else {
        return failed;
    };
    if r.kind == SPLIT {
        let label = name.map(Arc::<[u16]>::from);
        for step in &edit.steps {
            let mid = &mut edit.output[step.middle as usize];
            if let Some(update) = &mut mid.update {
                update.labels[1] = label.clone();
            } else {
                mid.range.labels.lock().unwrap()[1] = label.clone();
            }
        }
    }
    *result = 0;
    *out = summary;
    Box::into_raw(Box::new(edit))
}
#[no_mangle]
pub unsafe extern "C" fn fk_vm_edit_drop(edit: *mut Edit) {
    drop(Box::from_raw(edit));
}
#[no_mangle]
pub extern "C" fn fk_vm_edit_step(edit: &Edit, n: i32, out: &mut Step) -> i32 {
    let Some(step) = edit.steps.get(n as usize) else {
        return 0;
    };
    *out = *step;
    1
}
#[no_mangle]
pub extern "C" fn fk_vm_edit_sibling(edit: &Edit, n: i32) -> *const Range {
    edit.output
        .get(n as usize)
        .filter(|f| f.update.is_none())
        .map_or(std::ptr::null(), |f| Arc::into_raw(f.range.clone()))
}
#[no_mangle]
pub extern "C" fn fk_vm_edit_commit(edit: &mut Edit, index: &Index) -> i32 {
    edit.commit(index) as i32
}

#[cfg(test)]
mod tests {
    use super::*;
    fn request(kind: u32) -> Request {
        Request {
            start: PAGE * 2,
            end: PAGE * 5,
            offset: 0,
            pgoff: 0,
            first: 0,
            after: 2,
            limit: 4,
            kind,
            value: 5,
            file_edges: 3,
        }
    }
    fn setup() -> Index {
        let index = Index::default();
        for i in 0..2 {
            let area = Arc::new(Range::default());
            fk_area_set_start(&area, (1 + i * 3) * PAGE);
            fk_area_set_end(&area, (4 + i * 3) * PAGE);
            fk_area_set(&area, OFFSET as u32, PAGE);
            fk_area_set(&area, PERMS as u32, READ);
            unsafe { fk_vm_put(&index, i as usize, Arc::as_ptr(&area), 0) };
        }
        index
    }
    #[test]
    fn metadata_edits_validate_before_publication_and_copy_labels_on_fork() {
        let index = setup();
        let name = [0x4e2d, 0, 0xd800];
        let mut r = request(SPLIT);
        r.file_edges = 0;
        let prepare = |r: &Request, file| {
            let mut status = -1;
            let plan = unsafe {
                fk_vm_edit_metadata(
                    &index,
                    r,
                    file,
                    name.as_ptr(),
                    3,
                    &mut Summary::default(),
                    &mut status,
                )
            };
            (status, plan)
        };
        assert_eq!(prepare(&r, 0).0, -22);
        for area in index.entries.read().unwrap().iter() {
            fk_area_set(area, FLAGS as u32, PRIVATE | 0x20);
        }
        assert_eq!(prepare(&r, 1).0, -22);
        let (status, plan) = prepare(&r, 0);
        assert_eq!(status, 0);
        assert!(!plan.is_null());
        let mut plan = unsafe { Box::from_raw(plan) };
        assert!(index.entries.read().unwrap()[1].labels.lock().unwrap()[1].is_none());
        assert!(plan.commit(&index));
        let child = Range::default();
        {
            let entries = index.entries.read().unwrap();
            for (i, area) in entries.iter().enumerate() {
                assert_eq!(area.labels.lock().unwrap()[1].is_some(), i == 1 || i == 2);
            }
            assert_eq!(mapping::fk_area_copy(&entries[1], &child, 1), 1);
        }
        let mut buf = [0u16; 3];
        assert_eq!(unsafe { fk_area_label(&child, 1, buf.as_mut_ptr(), 3) }, 3);
        assert_eq!(buf, name);
        r.first = 1;
        r.after = 3;
        r.limit = 0;
        assert_eq!(prepare(&r, 0), (0, std::ptr::null_mut()));
        r.kind = WIPE;
        fk_area_set(
            &index.entries.read().unwrap()[2],
            FLAGS as u32,
            SHARED | 0x20,
        );
        assert_eq!(prepare(&r, 0).0, -22);
    }
    #[test]
    fn multiple_splits_publish_once_and_invalidate_another_prepared_edit() {
        let index = setup();
        let before = fk_vm_generation(&index);
        let (mut plan, summary) = Edit::prepare(&index, &request(PROTECT)).unwrap();
        let (mut stale, _) = Edit::prepare(&index, &request(REMOVE)).unwrap();
        assert_eq!((summary.count, summary.output, summary.reset), (2, 4, 1));
        assert_eq!(fk_vm_generation(&index), before);
        assert!(plan.commit(&index));
        assert!(!plan.commit(&index));
        assert!(!stale.commit(&index));
        assert_eq!(fk_vm_generation(&index), before + 1);
        let entries = index.entries.read().unwrap();
        assert_eq!(entries.len(), 4);
        assert_eq!(entries[1].field(OFFSET), 2 * PAGE);
        assert_eq!(entries[3].field(OFFSET), 2 * PAGE);
        assert_eq!(entries[2].field(PERMS), 5);
        assert_eq!(entries[3].field(PERMS), 1);
    }
    #[test]
    fn overflow_limit_and_unmap_do_not_partially_mutate() {
        let index = setup();
        let before = fk_vm_generation(&index);
        let mut r = request(REMAP);
        r.offset = i64::MAX;
        assert!(Edit::prepare(&index, &r).is_none());
        r.offset = 0;
        r.limit = 3;
        assert!(Edit::prepare(&index, &r).is_none());
        assert_eq!(fk_vm_generation(&index), before);
        let (mut plan, _) = Edit::prepare(&index, &request(REMOVE)).unwrap();
        assert!(plan.commit(&index));
        assert_eq!(fk_vm_find(&index, PAGE * 3), -1);
        assert_eq!(fk_vm_find(&index, PAGE * 5), 1);
        assert_eq!(index.entries.read().unwrap()[1].field(PGOFF), 1);
    }

    fn copy(source: &Range, sibling: &Range, start: u64, end: u64, file: i32) -> i32 {
        if end > source.end() {
            return -1;
        }
        let Some(snapshot) = Snapshot::slice(source, start, end, file != 0) else {
            return -2;
        };
        snapshot.write(sibling);
        0
    }
    fn remove(
        area: &Arc<Range>,
        sibling: &Arc<Range>,
        start: u64,
        end: u64,
        file_edges: u32,
    ) -> i32 {
        let index = Index::default();
        unsafe { fk_vm_put(&index, 0, Arc::as_ptr(area), 0) };
        let r = Request {
            start,
            end,
            first: 0,
            after: 1,
            file_edges,
            ..request(REMOVE)
        };
        let Some((mut edit, _)) = Edit::prepare(&index, &r) else {
            return -2;
        };
        assert!(edit.commit(&index));
        let entries = index.entries.read().unwrap();
        if let Some(extra) = entries.get(1) {
            Snapshot::slice(extra, extra.start(), extra.end(), file_edges != 0)
                .unwrap()
                .write(sibling);
        }
        0
    }
    #[test]
    fn edit_window_validates_both_edges_and_map_limit() {
        let index = Index::default();
        let mut areas = Vec::new();
        for i in 0..3 {
            let area = Arc::new(Range::default());
            fk_area_set_start(&area, i * 8192);
            fk_area_set_end(&area, (i + 1) * 8192);
            unsafe { fk_vm_put(&index, i as usize, Arc::as_ptr(&area), 0) };
            areas.push(area);
        }
        let plan = |after, limit, files| {
            i32::from(
                Edit::prepare(
                    &index,
                    &Request {
                        start: 4096,
                        end: 20480,
                        first: 0,
                        after,
                        limit,
                        file_edges: files,
                        ..request(PROTECT)
                    },
                )
                .is_some(),
            )
        };
        let (mut first, mut last) = (0, 0);
        assert_eq!(
            fk_vm_contiguous_window(&index, 4096, 20480, &mut first, &mut last),
            1
        );
        assert_eq!((first, last), (0, 3));
        assert_eq!(plan(3, 5, 3), 1);
        assert_eq!(plan(2, 5, 3), 0);
        assert_eq!(plan(3, 4, 3), 0);
        fk_area_set(&areas[2], OFFSET as u32, i64::MAX as u64);
        assert_eq!(plan(3, 5, 2), 0);
        assert_eq!(plan(3, 5, 1), 1);
        fk_area_set(&areas[1], PGOFF as u32, u32::MAX as u64);
        assert_eq!(plan(3, 5, 1), 0);
    }

    #[test]
    fn edit_planning_counts_splits_and_rejects_overflow_without_mutation() {
        let area = Range::default();
        fk_area_set_start(&area, 4096);
        fk_area_set_end(&area, 5 * 4096);
        fk_area_set(&area, PGOFF as u32, 7);
        assert_eq!(plan_edit(&area, 2 * 4096, 3 * 4096, 1, 4096, 0), 1);
        assert_eq!(plan_edit(&area, 2 * 4096, 3 * 4096, 1, 4096, 1), 2);
        assert_eq!(plan_edit(&area, 0, 2 * 4096, 1, 4096, 1), 1);
        fk_area_set(&area, PGOFF as u32, u32::MAX as u64 - 2);
        assert_eq!(plan_edit(&area, 2 * 4096, 3 * 4096, 1, 4096, 0), -2);
        assert_eq!(plan_edit(&area, 0, 5 * 4096, 1, 4096, 0), -2);
        assert_eq!(plan_edit(&area, 2 * 4096, 5 * 4096, 1, 4096, 0), -2);
        fk_area_set(&area, PGOFF as u32, 0);
        fk_area_set(&area, OFFSET as u32, i64::MAX as u64 - 100);
        assert_eq!(plan_edit(&area, 0, 2 * 4096, 1, 4096, 0), -2);
        assert_eq!(plan_edit(&area, 0, 2 * 4096, 0, 4096, 0), 0);
        assert_eq!((area.start(), area.end()), (4096, 5 * 4096));
    }

    #[test]
    fn subrange_copy_offsets_and_page_limit() {
        let source = Range::default();
        let sibling = Range::default();
        fk_area_set_start(&source, 4096);
        fk_area_set_end(&source, 4 * 4096);
        assert_eq!(copy(&source, &sibling, 4096, 5 * 4096, 1), -1);
        assert_eq!(sibling.end(), 0);
        fk_area_set(&source, OFFSET as u32, 8192);
        fk_area_set(&source, PGOFF as u32, u32::MAX as u64 - 1);
        fk_area_set(&source, ZERO_START as u32, 4096);
        fk_area_set(&source, ZERO_END as u32, 4 * 4096);
        assert_eq!(copy(&source, &sibling, 2 * 4096, 3 * 4096, 1), 0);
        assert_eq!(fk_area_get(&sibling, OFFSET as u32), 3 * 4096);
        assert_eq!(fk_area_get(&sibling, PGOFF as u32), u32::MAX as u64);
        assert_eq!(
            (
                fk_area_get(&sibling, ZERO_START as u32),
                fk_area_get(&sibling, ZERO_END as u32)
            ),
            (2 * 4096, 3 * 4096)
        );
        assert_eq!(copy(&source, &sibling, 3 * 4096, 4 * 4096, 0), -2);
        assert_eq!((sibling.start(), sibling.end()), (2 * 4096, 3 * 4096));
        fk_area_set(&source, PGOFF as u32, 0);
        assert_eq!(copy(&source, &sibling, 3 * 4096, 4 * 4096, 0), 0);
        assert_eq!(
            (
                fk_area_get(&sibling, OFFSET as u32),
                fk_area_get(&sibling, PGOFF as u32)
            ),
            (0, 2)
        );
    }
    #[test]
    fn unmap_split_and_trims_preserve_metadata() {
        let area = Arc::new(Range::default());
        let sibling = Arc::new(Range::default());
        fk_area_set_start(&area, 4096);
        fk_area_set_end(&area, 8 * 4096);
        for (field, value) in [
            (0, 7),
            (1, 2),
            (2, 8192),
            (3, 9),
            (4, 1),
            (8, 99),
            (10, 5000),
            (11, 7 * 4096),
        ] {
            fk_area_set(&area, field, value);
        }
        assert_eq!(remove(&area, &sibling, 3 * 4096, 4 * 4096, 1), 0);
        assert_eq!((area.start(), area.end()), (4096, 3 * 4096));
        assert_eq!((sibling.start(), sibling.end()), (4 * 4096, 8 * 4096));
        assert_eq!(
            (fk_area_get(&sibling, 2), fk_area_get(&sibling, 3)),
            (5 * 4096, 12)
        );
        assert_eq!(
            (
                fk_area_get(&sibling, 0),
                fk_area_get(&sibling, 4),
                fk_area_get(&sibling, 8)
            ),
            (7, 1, 99)
        );
        assert_eq!(
            (fk_area_get(&area, 10), fk_area_get(&area, 11)),
            (5000, 3 * 4096)
        );
        assert_eq!(
            (fk_area_get(&sibling, 10), fk_area_get(&sibling, 11)),
            (4 * 4096, 7 * 4096)
        );
        assert_eq!(remove(&sibling, &sibling, 4 * 4096, 5 * 4096, 1), 0);
        assert_eq!(
            (
                sibling.start(),
                fk_area_get(&sibling, 2),
                fk_area_get(&sibling, 3)
            ),
            (5 * 4096, 6 * 4096, 13)
        );
        assert_eq!(remove(&sibling, &sibling, 6 * 4096, 9 * 4096, 1), 0);
        assert_eq!(
            (sibling.end(), fk_area_get(&sibling, 11)),
            (6 * 4096, 6 * 4096)
        );
    }

    #[test]
    fn unmap_anonymous_and_page_index_overflow() {
        let area = Arc::new(Range::default());
        let sibling = Arc::new(Range::default());
        fk_area_set_start(&area, 0);
        fk_area_set_end(&area, 4 * 4096);
        fk_area_set(&area, 2, 777);
        fk_area_set(&area, 3, u32::MAX as u64);
        assert_eq!(remove(&area, &sibling, 4096, 2 * 4096, 0), -2);
        assert_eq!((area.start(), area.end(), sibling.end()), (0, 4 * 4096, 0));
        fk_area_set(&area, 3, 0);
        assert_eq!(remove(&area, &sibling, 4096, 2 * 4096, 0), 0);
        assert_eq!(fk_area_get(&sibling, 2), 0);
        assert_eq!(fk_area_get(&area, 2), 777);
        assert_eq!(remove(&sibling, &sibling, 2 * 4096, 3 * 4096, 0), 0);
        assert_eq!(fk_area_get(&sibling, 2), 0);
    }
}
