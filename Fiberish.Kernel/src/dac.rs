//! Discretionary file access. The host resolves inodes and supplementary
//! group membership, passing only values into this module.
use crate::task::Process;

const DENIED: i32 = -13;
const NOT_PERMITTED: i32 = -1;
const SETGID: i32 = 0o2000;

#[repr(C)]
#[derive(Default)]
pub struct Metadata {
    mode: i32,
    uid: i32,
    gid: i32,
}

#[no_mangle]
pub extern "C" fn fk_create_mode(
    p: &Process,
    parent_mode: i32,
    parent_gid: i32,
    requested: i32,
    directory: i32,
    out: &mut Metadata,
) {
    let c = p.credentials();
    let inherit = parent_mode & SETGID != 0;
    out.uid = c.uid.fs;
    out.gid = if inherit { parent_gid } else { c.gid.fs };
    out.mode = requested & 0o7777 & !c.umask;
    if inherit && directory != 0 {
        out.mode |= SETGID;
    }
}

#[no_mangle]
pub extern "C" fn fk_access(
    p: &Process,
    file: Metadata,
    regular: i32,
    requested: i32,
    effective: i32,
    supplementary: i32,
) -> i32 {
    let c = p.credentials();
    let uid = if effective != 0 { c.uid.fs } else { c.uid.real };
    if uid == 0 {
        if regular != 0 && requested & 1 != 0 && file.mode & 0o111 == 0 {
            return DENIED;
        }
        return 0;
    }
    let in_group =
        c.gid.contains(file.gid) || (effective != 0 && c.gid.fs == file.gid) || supplementary != 0;
    let shift = if uid == file.uid {
        6
    } else if in_group {
        3
    } else {
        0
    };
    if requested & 7 & !(file.mode >> shift) == 0 {
        0
    } else {
        DENIED
    }
}
#[no_mangle]
pub extern "C" fn fk_chown(p: &Process, owner: i32, uid: i32, gid: i32, supplementary: i32) -> i32 {
    let c = p.credentials();
    if c.uid.effective == 0 || (uid == -1 && gid == -1) {
        return 0;
    }
    if (uid != -1 && uid != owner) || c.uid.fs != owner {
        return NOT_PERMITTED;
    }
    if gid != -1 && !(c.gid.contains(gid) || c.gid.fs == gid || supplementary != 0) {
        return NOT_PERMITTED;
    }
    0
}
#[no_mangle]
pub extern "C" fn fk_chmod_mode(
    p: &Process,
    group: i32,
    requested: i32,
    supplementary: i32,
) -> i32 {
    let c = p.credentials();
    let mode = requested & 0o7777;
    if c.uid.fs == 0 || c.gid.contains(group) || c.gid.fs == group || supplementary != 0 {
        mode
    } else {
        mode & !SETGID
    }
}
#[no_mangle]
pub extern "C" fn fk_sticky_check(
    p: &Process,
    parent_mode: i32,
    parent_uid: i32,
    victim_uid: i32,
) -> i32 {
    let uid = p.credentials().uid.fs;
    if uid == 0 || parent_mode & 0o1000 == 0 || uid == parent_uid || uid == victim_uid {
        0
    } else {
        NOT_PERMITTED
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::task::fk_process_write;
    #[test]
    fn root_execution_and_fs_group_selection() {
        let p = Process::default();
        let file = || Metadata {
            mode: 0o640,
            uid: 51,
            gid: 72,
        };
        assert_eq!(fk_access(&p, file(), 1, 1, 0, 0), DENIED);
        fk_process_write(&p, 5, 55);
        fk_process_write(&p, 8, 55);
        fk_process_write(&p, 12, 72);
        assert_eq!(fk_access(&p, file(), 1, 4, 0, 0), DENIED);
        assert_eq!(fk_access(&p, file(), 1, 4, 1, 0), 0);
        assert_eq!(fk_access(&p, file(), 1, 2, 1, 0), DENIED);
        assert_eq!(fk_sticky_check(&p, 0o1777, 12, 51), NOT_PERMITTED);
        assert_eq!(fk_sticky_check(&p, 0o1777, 12, 55), 0);
    }
}
