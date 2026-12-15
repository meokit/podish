//! SQLite storage for SilkFS. SQL, schema migration, statement caching and
//! transaction boundaries stay on the connection owner, including on OPFS.
use super::{Inode, Mutation, Query, Reply};
use rusqlite::{params, Connection, OpenFlags, OptionalExtension, Result, Row};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

const VERSION: i32 = 4;
const OPAQUE: &[u8] = b".wh..wh..opq";

const SCHEMA: &str = "
    CREATE TABLE IF NOT EXISTS inodes (
        ino INTEGER PRIMARY KEY AUTOINCREMENT,
        kind INTEGER NOT NULL,
        mode INTEGER NOT NULL,
        uid INTEGER NOT NULL,
        gid INTEGER NOT NULL,
        nlink INTEGER NOT NULL,
        rdev INTEGER NOT NULL,
        size INTEGER NOT NULL,
        atime_ns INTEGER NOT NULL,
        mtime_ns INTEGER NOT NULL,
        ctime_ns INTEGER NOT NULL
    );
    CREATE TABLE IF NOT EXISTS dentries (
        parent_ino INTEGER NOT NULL,
        name BLOB NOT NULL,
        ino INTEGER NOT NULL,
        PRIMARY KEY (parent_ino, name),
        FOREIGN KEY (ino) REFERENCES inodes(ino) ON DELETE CASCADE
    );
    CREATE TABLE IF NOT EXISTS inode_inline (
        ino INTEGER PRIMARY KEY REFERENCES inodes(ino) ON DELETE CASCADE,
        data BLOB NOT NULL
    );
    CREATE TABLE IF NOT EXISTS xattrs (
        ino INTEGER NOT NULL,
        key BLOB NOT NULL,
        value BLOB NOT NULL,
        PRIMARY KEY (ino, key),
        FOREIGN KEY (ino) REFERENCES inodes(ino) ON DELETE CASCADE
    );
    CREATE TABLE IF NOT EXISTS whiteouts (
        parent_ino INTEGER NOT NULL,
        name BLOB NOT NULL,
        opaque INTEGER NOT NULL DEFAULT 0,
        PRIMARY KEY (parent_ino, name)
    );
    DROP TABLE IF EXISTS inode_objects;
    DROP TABLE IF EXISTS objects;
";

pub(super) fn open(path: &str, vfs: Option<&str>) -> Result<Connection, String> {
    // Paths are filenames even if they begin with "file:". The OPFS VFS has
    // no xShm methods and needs exclusive locking before any schema access.
    let flags = OpenFlags::SQLITE_OPEN_READ_WRITE | OpenFlags::SQLITE_OPEN_CREATE;
    let conn = match vfs {
        Some(name) => Connection::open_with_flags_and_vfs(path, flags, name),
        None => Connection::open_with_flags(path, flags),
    }
    .map_err(|e| format!("Failed to open SilkFS metadata db '{path}': {e}"))?;

    // Avoid rusqlite's default 5 second sleep on contention.
    conn.busy_timeout(Duration::ZERO)
        .map_err(|e| e.to_string())?;
    if vfs.is_some() {
        conn.execute_batch("PRAGMA locking_mode=EXCLUSIVE")
            .map_err(|e| e.to_string())?;
    }
    conn.execute_batch("PRAGMA foreign_keys=ON; PRAGMA synchronous=FULL;")
        .map_err(|e| e.to_string())?;
    conn.set_prepared_statement_cache_capacity(32);
    Ok(conn)
}

pub(super) fn initialize(conn: &mut Connection) -> Result<(), String> {
    initialize_schema(conn).map_err(|e| e.to_string())
}

fn initialize_schema(conn: &mut Connection) -> Result<(), Box<dyn std::error::Error>> {
    conn.execute_batch("PRAGMA journal_mode=WAL")?;
    let tx = conn.transaction()?;
    tx.execute_batch("CREATE TABLE IF NOT EXISTS meta (k TEXT PRIMARY KEY, v TEXT NOT NULL)")?;
    let version: Option<Vec<u8>> = tx
        .query_row(
            "SELECT CAST(v AS BLOB) FROM meta WHERE k='schema_version'",
            [],
            |row| row.get(0),
        )
        .optional()?;
    let version = version
        .filter(|v| !v.is_empty())
        .map(|v| {
            std::str::from_utf8(&v)
                .ok()
                .and_then(|s| s.trim().parse::<i32>().ok())
                .ok_or("SilkFS metadata schema version is invalid.")
        })
        .transpose()?;
    if let Some(v) = version {
        if !matches!(v, 3 | VERSION) {
            return Err(format!("SilkFS metadata schema v{v} is unsupported; expected v{VERSION}. Rebuild or migrate the repo.").into());
        }
    }

    // v3 files have external payloads. Absence of an inode_inline row
    // preserves that representation without touching any payload file.
    tx.execute_batch(SCHEMA)?;
    if version != Some(VERSION) {
        tx.execute(
            "INSERT INTO meta(k,v) VALUES ('schema_version',?1)
             ON CONFLICT(k) DO UPDATE SET v=excluded.v",
            [VERSION.to_string()],
        )?;
    }
    if !tx.prepare("SELECT 1 FROM inodes WHERE ino=1")?.exists([])? {
        tx.execute(
            "INSERT INTO inodes(ino,kind,mode,uid,gid,nlink,rdev,size,atime_ns,mtime_ns,ctime_ns)
             VALUES (1,2,511,0,0,2,0,0,?1,?1,?1)",
            [now_ns()],
        )?;
    }
    tx.commit()?;
    Ok(())
}

fn now_ns() -> i64 {
    let elapsed = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default();
    (elapsed.as_millis() * 1_000_000) as i64
}

fn inode(row: &Row<'_>) -> Result<Inode> {
    Ok(Inode {
        ino: row.get(0)?,
        kind: row.get(1)?,
        mode: row.get(2)?,
        uid: row.get(3)?,
        gid: row.get(4)?,
        nlink: row.get(5)?,
        rdev: row.get(6)?,
        size: row.get(7)?,
        atime: row.get(8)?,
        mtime: row.get(9)?,
        ctime: row.get(10)?,
    })
}

fn list<T>(
    conn: &Connection,
    sql: &str,
    args: impl rusqlite::Params,
    decode: impl FnMut(&Row<'_>) -> Result<T>,
) -> Result<Vec<T>> {
    let mut statement = conn.prepare_cached(sql)?;
    let rows = statement.query_map(args, decode)?;
    rows.collect()
}

fn optional(
    conn: &Connection,
    sql: &str,
    args: impl rusqlite::Params,
    decode: impl FnOnce(&Row<'_>) -> Result<Reply>,
) -> Result<Reply> {
    Ok(conn
        .prepare_cached(sql)?
        .query_row(args, decode)
        .optional()?
        .unwrap_or(Reply::None))
}

fn exists(conn: &Connection, sql: &str, args: impl rusqlite::Params) -> Result<Reply> {
    let found = conn.prepare_cached(sql)?.exists(args)?;
    Ok(Reply::Number(i64::from(found)))
}

pub(super) fn query(conn: &Connection, q: Query<'_>) -> Result<Reply> {
    match q {
        Query::CreateInode {
            kind,
            mode,
            uid,
            gid,
            rdev,
        } => {
            let ino = conn.prepare_cached(
                "INSERT INTO inodes(kind,mode,uid,gid,nlink,rdev,size,atime_ns,mtime_ns,ctime_ns)
                 VALUES (?1,?2,?3,?4,1,?5,0,?6,?6,?6)",
            )?.insert([kind, mode, uid, gid, rdev, now_ns()])?;
            Ok(Reply::Number(ino))
        }
        Query::InodeExists(ino) => exists(conn, "SELECT 1 FROM inodes WHERE ino=?1", [ino]),
        Query::GetInode(ino) => optional(
            conn,
            "SELECT ino,kind,mode,uid,gid,nlink,rdev,size,atime_ns,mtime_ns,ctime_ns
             FROM inodes WHERE ino=?1",
            [ino],
            |r| inode(r).map(Reply::Inode),
        ),
        Query::HighWater => conn
            .prepare_cached("SELECT COALESCE(MAX(seq),0) FROM sqlite_sequence WHERE name='inodes'")?
            .query_row([], |r| r.get(0).map(Reply::Number)),
        Query::ListInodes => list(
            conn,
            "SELECT ino,kind,mode,uid,gid,nlink,rdev,size,atime_ns,mtime_ns,ctime_ns
             FROM inodes ORDER BY ino",
            [],
            inode,
        )
        .map(Reply::Inodes),
        Query::ListOrphans => list(
            conn,
            "SELECT ino FROM inodes WHERE ino<>1 AND nlink<=0 ORDER BY ino",
            [],
            |r| r.get(0),
        )
        .map(Reply::Orphans),
        Query::Lookup(parent, name) => optional(
            conn,
            "SELECT ino FROM dentries WHERE parent_ino=?1 AND name=?2",
            params![parent, name],
            |r| r.get(0).map(Reply::Number),
        ),
        Query::ListDentries(parent) => {
            let decode = |r: &Row<'_>| Ok((r.get(0)?, r.get(1)?, r.get(2)?));
            match parent {
                Some(p) => list(
                    conn,
                    "SELECT parent_ino,name,ino FROM dentries WHERE parent_ino=?1 ORDER BY name",
                    [p],
                    decode,
                ),
                None => list(
                    conn,
                    "SELECT parent_ino,name,ino FROM dentries ORDER BY parent_ino,name",
                    [],
                    decode,
                ),
            }
            .map(Reply::Dentries)
        }
        Query::HasDentries(parent) => exists(
            conn,
            "SELECT 1 FROM dentries WHERE parent_ino=?1 LIMIT 1",
            [parent],
        ),
        Query::GetInline(ino) => optional(
            conn,
            "SELECT data FROM inode_inline WHERE ino=?1",
            [ino],
            |r| r.get(0).map(Reply::Bytes),
        ),
        Query::GetXAttr(ino, key) => optional(
            conn,
            "SELECT value FROM xattrs WHERE ino=?1 AND key=?2",
            params![ino, key],
            |r| r.get(0).map(Reply::Bytes),
        ),
        Query::ListXAttrs(ino) => list(
            conn,
            "SELECT key,value FROM xattrs WHERE ino=?1 ORDER BY key",
            [ino],
            |r| Ok((r.get(0)?, r.get(1)?)),
        )
        .map(Reply::XAttrs),
        Query::HasWhiteout(parent, name) => exists(
            conn,
            "SELECT 1 FROM whiteouts WHERE parent_ino=?1 AND name=?2 AND opaque=0",
            params![parent, name],
        ),
        Query::IsOpaque(parent) => exists(
            conn,
            "SELECT 1 FROM whiteouts WHERE parent_ino=?1 AND name=?2 AND opaque=1",
            params![parent, OPAQUE],
        ),
    }
}

const UPSERT_INODE: &str =
    "INSERT INTO inodes(ino,kind,mode,uid,gid,nlink,rdev,size,atime_ns,mtime_ns,ctime_ns)
    VALUES (?1,?2,?3,?4,?5,?6,?7,?8,?9,?10,?11)
    ON CONFLICT(ino) DO UPDATE SET
       kind=excluded.kind, mode=excluded.mode, uid=excluded.uid, gid=excluded.gid,
       nlink=excluded.nlink, rdev=excluded.rdev, size=excluded.size,
       atime_ns=excluded.atime_ns, mtime_ns=excluded.mtime_ns, ctime_ns=excluded.ctime_ns";
const SET_INLINE: &str = "INSERT INTO inode_inline(ino,data) VALUES (?1,?2)
                          ON CONFLICT(ino) DO UPDATE SET data=excluded.data";
const MARK: &str = "INSERT INTO whiteouts(parent_ino,name,opaque) VALUES (?1,?2,?3)
                    ON CONFLICT(parent_ino,name) DO UPDATE SET opaque=excluded.opaque";

fn execute(conn: &Connection, sql: &str, args: impl rusqlite::Params) -> Result<()> {
    conn.prepare_cached(sql)?.execute(args)?;
    Ok(())
}

pub(super) fn apply(conn: &mut Connection, ops: &[Mutation<'_>]) -> Result<()> {
    let tx = conn.transaction()?;
    for op in ops {
        match *op {
            Mutation::UpsertInode(i) => execute(
                &tx,
                UPSERT_INODE,
                [
                    i.ino, i.kind, i.mode, i.uid, i.gid, i.nlink, i.rdev, i.size, i.atime, i.mtime,
                    i.ctime,
                ],
            )?,
            Mutation::SetInline(ino, data) => execute(&tx, SET_INLINE, params![ino, data])?,
            Mutation::UpsertDentry(parent, name, ino) => execute(
                &tx,
                "INSERT INTO dentries(parent_ino,name,ino) VALUES (?1,?2,?3)
                 ON CONFLICT(parent_ino,name) DO UPDATE SET ino=excluded.ino",
                params![parent, name, ino],
            )?,
            Mutation::SetLinkCount(ino, links) => {
                execute(&tx, "UPDATE inodes SET nlink=?2 WHERE ino=?1", [ino, links])?
            }
            Mutation::RemoveDentry(parent, name) => execute(
                &tx,
                "DELETE FROM dentries WHERE parent_ino=?1 AND name=?2",
                params![parent, name],
            )?,
            Mutation::DeleteInode(ino) => {
                execute(&tx, "DELETE FROM inodes WHERE ino=?1 AND ino<>1", [ino])?
            }
            Mutation::MarkWhiteout(parent, name) => execute(&tx, MARK, params![parent, name, 0])?,
            Mutation::ClearWhiteout(parent, name) => execute(
                &tx,
                "DELETE FROM whiteouts WHERE parent_ino=?1 AND name=?2",
                params![parent, name],
            )?,
            Mutation::MarkOpaque(parent) => execute(&tx, MARK, params![parent, OPAQUE, 1])?,
            Mutation::ClearOpaque(parent) => execute(
                &tx,
                "DELETE FROM whiteouts WHERE parent_ino=?1 AND name=?2 AND opaque=1",
                params![parent, OPAQUE],
            )?,
            Mutation::UpdatePayload(ino, data, size) => {
                if let Some(bytes) = data {
                    execute(&tx, SET_INLINE, params![ino, bytes])?;
                } else {
                    execute(&tx, "DELETE FROM inode_inline WHERE ino=?1", [ino])?;
                }
                execute(&tx, "UPDATE inodes SET size=?2 WHERE ino=?1", [ino, size])?;
            }
            Mutation::SetXAttr(ino, key, value) => execute(
                &tx,
                "INSERT INTO xattrs(ino,key,value) VALUES (?1,?2,?3)
                 ON CONFLICT(ino,key) DO UPDATE SET value=excluded.value",
                params![ino, key, value],
            )?,
            Mutation::RemoveXAttr(ino, key) => execute(
                &tx,
                "DELETE FROM xattrs WHERE ino=?1 AND key=?2",
                params![ino, key],
            )?,
        }
    }
    tx.commit()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn create(conn: &Connection) -> i64 {
        let Reply::Number(ino) = query(
            conn,
            Query::CreateInode {
                kind: 1,
                mode: 0o644,
                uid: 1000,
                gid: 1001,
                rdev: 0,
            },
        )
        .unwrap() else {
            panic!("missing inode number")
        };
        ino
    }

    #[test]
    fn failed_batch_keeps_original_name_data_and_size() {
        let mut conn = open(":memory:", None).unwrap();
        initialize(&mut conn).unwrap();
        let ino = create(&conn);
        let name = &[0xff, 0x80];
        apply(
            &mut conn,
            &[
                Mutation::UpsertDentry(1, name, ino),
                Mutation::UpdatePayload(ino, Some(b"data"), 4),
                Mutation::SetXAttr(ino, name, b""),
            ],
        )
        .unwrap();
        let before = query(&conn, Query::GetInode(ino)).unwrap();
        let failed = apply(
            &mut conn,
            &[
                Mutation::RemoveDentry(1, name),
                Mutation::UpdatePayload(ino, None, 4097),
                Mutation::SetLinkCount(ino, 0),
                Mutation::UpsertDentry(1, b"new", ino + 1),
            ],
        )
        .unwrap_err();
        assert_eq!(
            failed.sqlite_error_code(),
            Some(rusqlite::ErrorCode::ConstraintViolation)
        );
        assert!(conn.is_autocommit());
        assert_eq!(query(&conn, Query::GetInode(ino)).unwrap(), before);
        assert_eq!(
            query(&conn, Query::Lookup(1, name)).unwrap(),
            Reply::Number(ino)
        );
        assert_eq!(
            query(&conn, Query::GetInline(ino)).unwrap(),
            Reply::Bytes(b"data".to_vec())
        );
        assert_eq!(
            query(&conn, Query::GetXAttr(ino, name)).unwrap(),
            Reply::Bytes(vec![])
        );
        apply(&mut conn, &[Mutation::DeleteInode(ino)]).unwrap();
        assert_eq!(query(&conn, Query::Lookup(1, name)).unwrap(), Reply::None);
        assert_eq!(query(&conn, Query::GetInline(ino)).unwrap(), Reply::None);
        assert_eq!(
            query(&conn, Query::GetXAttr(ino, name)).unwrap(),
            Reply::None
        );
        assert!(create(&conn) > ino);
    }

    #[test]
    fn wal_writer_contention_fails_without_sleep_and_retries_after_rollback() {
        let dir =
            std::env::temp_dir().join(format!("silk-wal-{}-{}", std::process::id(), now_ns()));
        std::fs::create_dir(&dir).unwrap();
        let file = dir.join("metadata.sqlite3");
        let path = file.to_str().unwrap();
        {
            let mut writer = open(path, None).unwrap();
            initialize(&mut writer).unwrap();
            let mut peer = open(path, None).unwrap();
            let mode: String = peer
                .query_row("PRAGMA journal_mode", [], |r| r.get(0))
                .unwrap();
            assert_eq!(mode, "wal");
            let timeout: i64 = peer
                .query_row("PRAGMA busy_timeout", [], |r| r.get(0))
                .unwrap();
            assert_eq!(timeout, 0);
            let synchronous: i64 = peer
                .query_row("PRAGMA synchronous", [], |r| r.get(0))
                .unwrap();
            assert_eq!(synchronous, 2);

            let pending = writer.transaction().unwrap();
            pending
                .execute("UPDATE inodes SET nlink=3 WHERE ino=1", [])
                .unwrap();
            assert_eq!(
                query(&peer, Query::InodeExists(1)).unwrap(),
                Reply::Number(1)
            );
            let ops = [Mutation::MarkOpaque(1)];
            let err = apply(&mut peer, &ops).unwrap_err();
            assert_eq!(
                err.sqlite_error_code(),
                Some(rusqlite::ErrorCode::DatabaseBusy)
            );
            assert!(peer.is_autocommit());
            drop(pending);
            apply(&mut peer, &ops).unwrap();
            assert_eq!(
                query(&writer, Query::IsOpaque(1)).unwrap(),
                Reply::Number(1)
            );
        }
        let reopened = open(path, None).unwrap();
        assert_eq!(
            query(&reopened, Query::IsOpaque(1)).unwrap(),
            Reply::Number(1)
        );
        drop(reopened);
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    #[cfg(not(target_arch = "wasm32"))]
    fn interrupted_wal_recovers_last_commit_and_ignores_spilled_tail() {
        use std::fs;

        let dir =
            std::env::temp_dir().join(format!("silk-recover-{}-{}", std::process::id(), now_ns()));
        fs::create_dir(&dir).unwrap();
        let db = dir.join("live.db");
        let wal = dir.join("live.db-wal");
        let image = dir.join("interrupted.db");
        let mut writer = open(db.to_str().unwrap(), None).unwrap();
        initialize(&mut writer).unwrap();
        let ino = create(&writer);
        // Only the WAL will contain the committed payload.
        writer
            .execute_batch("PRAGMA wal_autocheckpoint=0; PRAGMA wal_checkpoint(TRUNCATE)")
            .unwrap();
        assert_eq!(fs::metadata(&wal).unwrap().len(), 0);
        apply(
            &mut writer,
            &[Mutation::UpdatePayload(ino, Some(b"saved"), 5)],
        )
        .unwrap();
        let committed_len = fs::metadata(&wal).unwrap().len();
        assert!(committed_len > 0);

        let pending = writer.transaction().unwrap();
        pending
            .execute(
                "UPDATE inode_inline SET data=?1 WHERE ino=?2",
                params![b"uncommitted", ino],
            )
            .unwrap();
        pending.cache_flush().unwrap();
        assert!(!pending.is_autocommit());
        // Capture the files before rollback or close. Omit the volatile WAL
        // index so SQLite must reconstruct it from the committed frames.
        fs::copy(&db, &image).unwrap();
        let copied = fs::copy(&wal, dir.join("interrupted.db-wal")).unwrap();
        assert!(copied > committed_len, "expected uncommitted WAL frames");
        drop(pending);
        drop(writer);

        let recovered = open(image.to_str().unwrap(), None).unwrap();
        assert_eq!(
            query(&recovered, Query::GetInline(ino)).unwrap(),
            Reply::Bytes(b"saved".to_vec())
        );
        drop(recovered);
        fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn schema_rejects_unsupported_version_then_migrates_external_inode() {
        let mut conn = open(":memory:", None).unwrap();
        conn.execute_batch(
            "CREATE TABLE meta(k TEXT PRIMARY KEY, v TEXT NOT NULL);
                            INSERT INTO meta VALUES ('schema_version','2');",
        )
        .unwrap();
        let err = initialize(&mut conn).unwrap_err();
        assert!(err.contains("schema v2") && err.contains("expected v4"));
        assert!(conn.is_autocommit());
        assert!(!conn
            .prepare("SELECT 1 FROM sqlite_master WHERE name='inodes'")
            .unwrap()
            .exists([])
            .unwrap());
        conn.execute_batch("UPDATE meta SET v='3';
            CREATE TABLE inodes(ino INTEGER PRIMARY KEY AUTOINCREMENT,kind,mode,uid,gid,nlink,rdev,size,atime_ns,mtime_ns,ctime_ns);
            INSERT INTO inodes VALUES(42,1,420,1,2,1,0,4097,31,32,33);").unwrap();
        initialize(&mut conn).unwrap();
        initialize(&mut conn).unwrap();
        let version: String = conn
            .query_row("SELECT v FROM meta WHERE k='schema_version'", [], |r| {
                r.get(0)
            })
            .unwrap();
        assert_eq!(version, "4");
        assert_eq!(query(&conn, Query::GetInline(42)).unwrap(), Reply::None);
        assert_eq!(
            query(&conn, Query::GetInode(42)).unwrap(),
            Reply::Inode(Inode {
                ino: 42,
                kind: 1,
                mode: 420,
                uid: 1,
                gid: 2,
                nlink: 1,
                rdev: 0,
                size: 4097,
                atime: 31,
                mtime: 32,
                ctime: 33,
            })
        );
        assert_eq!(query(&conn, Query::HighWater).unwrap(), Reply::Number(42));
    }
}
