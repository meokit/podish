//! One rename under the overlay namespace gate. Backing filesystem calls
//! stay in the driver. Never expose the publication actions before a
//! successful upper rename.
const EXDEV: i32 = -18;
const EINVAL: i32 = -22;
const ENOENT: i32 = -2;
const ENOTDIR: i32 = -20;
const EISDIR: i32 = -21;
const ENOTEMPTY: i32 = -39;
const EAGAIN: i32 = -11;

/// # Safety
/// The two byte slices are borrowed only for this call.
#[no_mangle]
pub unsafe extern "C" fn fk_overlay_rename_names(
    old: *const u8,
    old_len: usize,
    new: *const u8,
    new_len: usize,
    same_mount: i32,
    same_parent: i32,
) -> i32 {
    if same_mount == 0 {
        return EXDEV;
    }
    if old.is_null() || new.is_null() || old_len == 0 || new_len == 0 {
        return EINVAL;
    }
    let old = unsafe { std::slice::from_raw_parts(old, old_len) };
    let new = unsafe { std::slice::from_raw_parts(new, new_len) };
    for name in [old, new] {
        if matches!(name, b"." | b"..") || name.contains(&0) || name.contains(&b'/') {
            return EINVAL;
        }
    }
    i32::from(same_parent == 0 || old != new)
}

const SOURCE_DIR: i32 = 1;
const SOURCE_UPPER: i32 = 2;
const SOURCE_LOWER: i32 = 4;
const TARGET_EXISTS: i32 = 8;
const TARGET_DIR: i32 = 16;
const TARGET_NONEMPTY: i32 = 32;
const TARGET_LOWER_DIR: i32 = 64;
const TARGET_UPPER_DIR: i32 = 128;
const TARGET_WHITEOUT: i32 = 256;
const SAME_INODE: i32 = 512;
const OLD_PARENT_UPPER: i32 = 1024;
const NEW_PARENT_UPPER: i32 = 2048;
const SAME_PARENT: i32 = 4096;
const DESCENDANT: i32 = 8192;

const MOVE: i32 = 1;
const COPY_OLD_PARENT: i32 = 2;
const COPY_NEW_PARENT: i32 = 4;
const COPY_SOURCE: i32 = 8;
const PARK_TARGET: i32 = 16;
const HIDE_OLD: i32 = 32;
const MAKE_OPAQUE: i32 = 64;
const REFRESH_DIRS: i32 = 128;
const CROSS_PARENT: i32 = 256;

#[no_mangle]
pub extern "C" fn fk_overlay_rename_plan(facts: i32) -> i32 {
    let has = |bit| facts & bit != 0;
    if !has(SOURCE_UPPER | SOURCE_LOWER) {
        return ENOENT;
    }
    if has(SAME_INODE) {
        return 0;
    }
    if has(TARGET_EXISTS) {
        match (has(SOURCE_DIR), has(TARGET_DIR)) {
            (true, false) => return ENOTDIR,
            (false, true) => return EISDIR,
            (true, true) if has(TARGET_NONEMPTY) => return ENOTEMPTY,
            _ => {}
        }
    }
    if has(SOURCE_DIR) && has(DESCENDANT) {
        return EINVAL;
    }

    let mut plan = MOVE;
    if !has(OLD_PARENT_UPPER) {
        plan |= COPY_OLD_PARENT;
    }
    if !has(SAME_PARENT) {
        plan |= CROSS_PARENT;
        if !has(NEW_PARENT_UPPER) {
            plan |= COPY_NEW_PARENT;
        }
    }
    if !has(SOURCE_UPPER) {
        plan |= COPY_SOURCE;
    }
    if has(SOURCE_LOWER) {
        plan |= HIDE_OLD;
    }
    if has(SOURCE_DIR) {
        plan |= REFRESH_DIRS;
        // A logically empty directory may contain physical markers. A
        // character whiteout cannot be overwritten by a directory either.
        if has(TARGET_UPPER_DIR | TARGET_WHITEOUT) {
            plan |= PARK_TARGET;
        }
        if has(TARGET_LOWER_DIR) && !has(SOURCE_LOWER) {
            plan |= MAKE_OPAQUE;
        }
    }
    plan
}

// Snapshot checks use backing identities, not ephemeral overlay inode aliases.
// Do not execute any destination mutation for a stale plan.
#[no_mangle]
pub extern "C" fn fk_overlay_rename_validate(
    plan: i32,
    old_parent: i32,
    new_parent: i32,
    source: i32,
    target: i32,
) -> i32 {
    if plan <= 0 || plan & MOVE == 0 {
        return EINVAL;
    }
    if old_parent == 0 || new_parent == 0 || source == 0 || target == 0 {
        return EAGAIN;
    }
    plan & (MOVE | PARK_TARGET)
}

#[no_mangle]
pub extern "C" fn fk_overlay_rename_publish(plan: i32, result: i32) -> i32 {
    if result < 0 {
        return result;
    }
    if plan <= 0 || plan & MOVE == 0 {
        return EINVAL;
    }
    plan & (MOVE | HIDE_OLD | MAKE_OPAQUE | REFRESH_DIRS | CROSS_PARENT)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn raw_names_and_mount_boundaries() {
        let check = |a: &[u8], b: &[u8], mount| unsafe {
            fk_overlay_rename_names(a.as_ptr(), a.len(), b.as_ptr(), b.len(), mount, 1)
        };
        assert_eq!(check(b"x", b"x", 0), EXDEV);
        assert_eq!(check(b"x", b"x", 1), 0);
        assert_eq!(check(b".", b"ab", 1), EINVAL);
        assert_eq!(check(b"a", b"..", 1), EINVAL);
        assert_eq!(check(b"\xff", b"\xfe", 1), 1);
    }

    #[test]
    fn reject_invalid_replacements_before_any_copy() {
        let dir = SOURCE_DIR | SOURCE_LOWER;
        let dest = TARGET_EXISTS | TARGET_DIR;
        assert_eq!(fk_overlay_rename_plan(0), ENOENT);
        assert_eq!(fk_overlay_rename_plan(dir | TARGET_EXISTS), ENOTDIR);
        assert_eq!(fk_overlay_rename_plan(SOURCE_UPPER | dest), EISDIR);
        assert_eq!(
            fk_overlay_rename_plan(dir | dest | TARGET_NONEMPTY),
            ENOTEMPTY
        );
        assert_eq!(fk_overlay_rename_plan(dir | DESCENDANT), EINVAL);
        assert_eq!(fk_overlay_rename_plan(SOURCE_UPPER | SAME_INODE), 0);
    }

    #[test]
    fn stale_or_failed_rename_cannot_publish_whiteouts() {
        let p = fk_overlay_rename_plan(SOURCE_LOWER | SOURCE_DIR | TARGET_WHITEOUT);
        assert_eq!(
            p & 15,
            MOVE | COPY_OLD_PARENT | COPY_NEW_PARENT | COPY_SOURCE
        );
        for i in 0..4 {
            let mut ok = [1; 4];
            ok[i] = 0;
            assert_eq!(
                fk_overlay_rename_validate(p, ok[0], ok[1], ok[2], ok[3]),
                EAGAIN
            );
        }
        assert_eq!(
            fk_overlay_rename_validate(p, 1, 1, 1, 1),
            MOVE | PARK_TARGET
        );
        assert_eq!(fk_overlay_rename_publish(p, -5), -5);
        assert_eq!(
            fk_overlay_rename_publish(p, 0),
            MOVE | HIDE_OLD | REFRESH_DIRS | CROSS_PARENT
        );
        let upper_dir = SOURCE_UPPER | SOURCE_DIR | SAME_PARENT | OLD_PARENT_UPPER;
        let p = fk_overlay_rename_plan(upper_dir | TARGET_UPPER_DIR | TARGET_LOWER_DIR);
        assert_eq!(p, MOVE | PARK_TARGET | REFRESH_DIRS | MAKE_OPAQUE);
        assert_eq!(
            fk_overlay_rename_publish(p, 0),
            MOVE | REFRESH_DIRS | MAKE_OPAQUE
        );
    }
}
