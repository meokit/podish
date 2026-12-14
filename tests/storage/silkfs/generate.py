"""Regenerate the checked-in metadata fixtures with python3 generate.py.

The tests unpack these databases directly. They need neither an SQL execution
API in the managed bridge nor a Python installation on the test machine.
"""
from contextlib import closing
import gzip
from pathlib import Path
import sqlite3
import tempfile


# Freeze the old layout independently of future changes to the Rust store.
SCHEMA_V3 = """
CREATE TABLE inodes (
    ino INTEGER PRIMARY KEY AUTOINCREMENT,
    kind INTEGER NOT NULL, mode INTEGER NOT NULL,
    uid INTEGER NOT NULL, gid INTEGER NOT NULL, nlink INTEGER NOT NULL,
    rdev INTEGER NOT NULL, size INTEGER NOT NULL,
    atime_ns INTEGER NOT NULL, mtime_ns INTEGER NOT NULL, ctime_ns INTEGER NOT NULL
);
CREATE TABLE dentries (
    parent_ino INTEGER NOT NULL, name BLOB NOT NULL,
    ino INTEGER NOT NULL REFERENCES inodes(ino) ON DELETE CASCADE,
    PRIMARY KEY (parent_ino, name)
);
CREATE TABLE xattrs (
    ino INTEGER NOT NULL REFERENCES inodes(ino) ON DELETE CASCADE,
    key BLOB NOT NULL, value BLOB NOT NULL, PRIMARY KEY (ino, key)
);
CREATE TABLE whiteouts (
    parent_ino INTEGER NOT NULL, name BLOB NOT NULL, opaque INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (parent_ino, name)
);
INSERT INTO inodes VALUES (1, 2, 511, 0, 0, 2, 0, 0, 1, 1, 1);
"""

FAILURES_V4 = """
CREATE TABLE inode_inline (
    ino INTEGER PRIMARY KEY REFERENCES inodes(ino) ON DELETE CASCADE,
    data BLOB NOT NULL
);
CREATE TRIGGER fail_count BEFORE UPDATE OF nlink ON inodes
WHEN EXISTS (SELECT 1 FROM xattrs WHERE ino = 1 AND key = CAST('user.fail_count' AS BLOB))
BEGIN SELECT RAISE(ABORT, 'reject link count'); END;
CREATE TRIGGER fail_create BEFORE INSERT ON dentries
WHEN EXISTS (SELECT 1 FROM xattrs WHERE ino = 1 AND key = CAST('user.fail_create' AS BLOB))
BEGIN SELECT RAISE(ABORT, 'reject create'); END;
"""


def build(version):
    with tempfile.TemporaryDirectory() as tmp:
        path = Path(tmp) / "metadata.sqlite3"
        with closing(sqlite3.connect(path)) as db:
            db.execute("CREATE TABLE meta (k TEXT PRIMARY KEY, v TEXT NOT NULL)")
            db.execute("INSERT INTO meta VALUES ('schema_version', ?)", (str(version),))
            if version >= 3:
                db.executescript(SCHEMA_V3)
            if version == 3:
                db.execute("INSERT INTO inodes VALUES (2, 1, 420, 0, 0, 1, 0, 3, 2, 2, 2)")
                db.execute("INSERT INTO dentries VALUES (1, ?, 2)", (b"external",))
            if version == 4:
                db.executescript(FAILURES_V4)
            db.commit()
            assert db.execute("PRAGMA integrity_check").fetchone() == ("ok",)
            assert not db.execute("PRAGMA foreign_key_check").fetchall()
        target = Path(__file__).with_name(f"v{version}.db.gz")
        target.write_bytes(gzip.compress(path.read_bytes(), compresslevel=9, mtime=0))


if __name__ == "__main__":
    for schema in (2, 3, 4):
        build(schema)
