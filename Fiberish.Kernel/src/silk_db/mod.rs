mod store;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
struct Inode {
    ino: i64,
    kind: i64,
    mode: i64,
    uid: i64,
    gid: i64,
    nlink: i64,
    rdev: i64,
    size: i64,
    atime: i64,
    mtime: i64,
    ctime: i64,
}

enum Query<'a> {
    CreateInode {
        kind: i64,
        mode: i64,
        uid: i64,
        gid: i64,
        rdev: i64,
    },
    InodeExists(i64),
    GetInode(i64),
    HighWater,
    ListInodes,
    ListOrphans,
    Lookup(i64, &'a [u8]),
    ListDentries(Option<i64>),
    HasDentries(i64),
    GetInline(i64),
    GetXAttr(i64, &'a [u8]),
    ListXAttrs(i64),
    HasWhiteout(i64, &'a [u8]),
    IsOpaque(i64),
}

#[derive(Debug, PartialEq, Eq)]
enum Reply {
    None,
    Number(i64),
    Bytes(Vec<u8>),
    Inode(Inode),
    Inodes(Vec<Inode>),
    Orphans(Vec<i64>),
    Dentries(Vec<(i64, Vec<u8>, i64)>),
    XAttrs(Vec<(Vec<u8>, Vec<u8>)>),
}

enum Mutation<'a> {
    UpsertInode(Inode),
    SetInline(i64, &'a [u8]),
    UpsertDentry(i64, &'a [u8], i64),
    SetLinkCount(i64, i64),
    RemoveDentry(i64, &'a [u8]),
    DeleteInode(i64),
    MarkWhiteout(i64, &'a [u8]),
    ClearWhiteout(i64, &'a [u8]),
    MarkOpaque(i64),
    ClearOpaque(i64),
    UpdatePayload(i64, Option<&'a [u8]>, i64),
    SetXAttr(i64, &'a [u8], &'a [u8]),
    RemoveXAttr(i64, &'a [u8]),
}

#[cfg(not(target_arch = "wasm32"))]
mod executor;
mod wire;
#[cfg(not(target_arch = "wasm32"))]
use executor::Session;
use rusqlite::Connection;
use wire::Output;

// On Wasm the dedicated worker owns the SQLite instance and OPFS handles.
#[cfg(target_arch = "wasm32")]
pub struct Session(std::sync::Mutex<Connection>);

#[cfg(target_arch = "wasm32")]
impl Session {
    fn open(path: &[u8], vfs: &[u8], initialize: bool) -> Result<Self, String> {
        Ok(Self(std::sync::Mutex::new(open_connection(
            path, vfs, initialize,
        )?)))
    }

    fn call(&self, op: i32, arg: i64, data: &[u8]) -> Result<Reply, String> {
        let mut db = self
            .0
            .lock()
            .map_err(|_| "SilkFS session poisoned".to_owned())?;
        wire::execute(&mut db, op, arg, data)
    }
}

fn open_connection(path: &[u8], vfs: &[u8], initialize: bool) -> Result<Connection, String> {
    let path = std::str::from_utf8(path).map_err(|e| e.to_string())?;
    let vfs = std::str::from_utf8(vfs).map_err(|e| e.to_string())?;
    #[cfg(target_os = "emscripten")]
    if vfs == "podish-opfs" {
        extern "C" {
            fn podish_sqlite_register_opfs() -> i32;
        }
        let rc = unsafe { podish_sqlite_register_opfs() };
        if rc != 0 {
            return Err(format!("Cannot register OPFS VFS ({rc})"));
        }
    }
    let mut db = store::open(path, (!vfs.is_empty()).then_some(vfs))?;
    if initialize {
        store::initialize(&mut db)?;
    }
    Ok(db)
}

unsafe fn input<'a>(p: *const u8, len: usize) -> &'a [u8] {
    if len == 0 {
        &[]
    } else {
        std::slice::from_raw_parts(p, len)
    }
}

/// # Safety
/// Both byte spans are pinned for this call. Release a returned session
/// exactly once, and release nonempty output via fk_silk_db_release.
#[no_mangle]
pub unsafe extern "C" fn fk_silk_db_open(
    path: *const u8,
    path_len: usize,
    vfs: *const u8,
    vfs_len: usize,
    initialize: i32,
    out: &mut Output,
) -> *mut Session {
    match Session::open(input(path, path_len), input(vfs, vfs_len), initialize != 0) {
        Ok(session) => {
            *out = Output::default();
            Box::into_raw(Box::new(session))
        }
        Err(error) => {
            *out = Output::bytes(error.into_bytes());
            std::ptr::null_mut()
        }
    }
}

/// # Safety
/// Drop the owning handle once, after all calls have returned.
#[no_mangle]
pub unsafe extern "C" fn fk_silk_db_close(session: *mut Session) {
    drop(Box::from_raw(session));
}

/// # Safety
/// Use only the exact pointer and length returned by one database operation.
/// Each nonempty output has its own allocation, independent of the connection.
#[no_mangle]
pub unsafe extern "C" fn fk_silk_db_release(data: *mut u8, length: usize) {
    if !data.is_null() {
        drop(Box::from_raw(std::ptr::slice_from_raw_parts_mut(
            data, length,
        )));
    }
}

/// # Safety
/// Hold a live session and pin the input span until return. No SQLite
/// cursor, borrowed row or pointer into the input escapes the call.
#[no_mangle]
pub unsafe extern "C" fn fk_silk_db_call(
    session: &Session,
    op: i32,
    arg: i64,
    ptr: *const u8,
    length: usize,
    out: &mut Output,
) -> i32 {
    match session.call(op, arg, input(ptr, length)) {
        Ok(reply) => {
            let found = !matches!(reply, Reply::None);
            *out = Output::encode(reply);
            i32::from(found)
        }
        Err(error) => {
            *out = Output::bytes(error.into_bytes());
            -1
        }
    }
}
