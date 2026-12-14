//! In-process metadata ABI. Numbers in variable-length messages are little
//! endian. Components, xattrs and payloads are byte strings, never UTF-8.
use super::{store, Connection, Inode, Mutation, Query, Reply};

#[derive(Default)]
#[repr(C)]
pub struct Output {
    number: i64,
    data: *mut u8,
    length: usize,
}

fn blob(out: &mut Vec<u8>, value: &[u8]) {
    out.extend_from_slice(&(value.len() as u32).to_le_bytes());
    out.extend_from_slice(value);
}

fn inode(out: &mut Vec<u8>, i: Inode) {
    for v in [
        i.ino, i.kind, i.mode, i.uid, i.gid, i.nlink, i.rdev, i.size, i.atime, i.mtime, i.ctime,
    ] {
        out.extend_from_slice(&v.to_le_bytes());
    }
}

impl Output {
    pub(super) fn bytes(bytes: Vec<u8>) -> Self {
        if bytes.is_empty() {
            return Self::default();
        }
        Self {
            number: 0,
            length: bytes.len(),
            data: Box::into_raw(bytes.into_boxed_slice()).cast(),
        }
    }

    pub(super) fn encode(reply: Reply) -> Self {
        let mut out = Vec::new();
        match reply {
            Reply::None => return Self::default(),
            Reply::Number(number) => {
                return Self {
                    number,
                    ..Self::default()
                }
            }
            Reply::Bytes(bytes) => return Self::bytes(bytes),
            Reply::Inode(row) => inode(&mut out, row),
            Reply::Inodes(rows) => {
                out.reserve(rows.len() * 88);
                for row in rows {
                    inode(&mut out, row);
                }
            }
            Reply::Orphans(rows) => {
                for ino in rows {
                    out.extend_from_slice(&ino.to_le_bytes());
                }
            }
            Reply::Dentries(rows) => {
                for (parent, name, ino) in rows {
                    out.extend_from_slice(&parent.to_le_bytes());
                    blob(&mut out, &name);
                    out.extend_from_slice(&ino.to_le_bytes());
                }
            }
            Reply::XAttrs(rows) => {
                for (name, value) in rows {
                    blob(&mut out, &name);
                    blob(&mut out, &value);
                }
            }
        }
        Self::bytes(out)
    }
}

struct Reader<'a>(&'a [u8]);
type Decode<T> = Result<T, &'static str>;
const INVALID: &str = "Invalid SilkFS metadata request";

impl<'a> Reader<'a> {
    fn take<const N: usize>(&mut self) -> Decode<[u8; N]> {
        let (head, tail) = self.0.split_first_chunk().ok_or(INVALID)?;
        self.0 = tail;
        Ok(*head)
    }

    fn int(&mut self) -> Decode<i64> {
        Ok(i64::from_le_bytes(self.take()?))
    }

    fn blob(&mut self) -> Decode<&'a [u8]> {
        let length = u32::from_le_bytes(self.take()?) as usize;
        let (data, tail) = self.0.split_at_checked(length).ok_or(INVALID)?;
        self.0 = tail;
        Ok(data)
    }

    fn mutation(&mut self) -> Decode<Mutation<'a>> {
        use Mutation::*;
        let [op] = self.take()?;
        let ino = self.int()?;
        Ok(match op {
            1 => UpsertInode(Inode {
                ino,
                kind: self.int()?,
                mode: self.int()?,
                uid: self.int()?,
                gid: self.int()?,
                nlink: self.int()?,
                rdev: self.int()?,
                size: self.int()?,
                atime: self.int()?,
                mtime: self.int()?,
                ctime: self.int()?,
            }),
            2 => SetInline(ino, self.blob()?),
            3 => UpsertDentry(ino, self.blob()?, self.int()?),
            4 => SetLinkCount(ino, self.int()?),
            5 => RemoveDentry(ino, self.blob()?),
            6 => DeleteInode(ino),
            7 => MarkWhiteout(ino, self.blob()?),
            8 => ClearWhiteout(ino, self.blob()?),
            9 => MarkOpaque(ino),
            10 => ClearOpaque(ino),
            11 => {
                let data = self.blob()?;
                UpdatePayload(ino, Some(data), data.len() as i64)
            }
            12 => {
                let size = self.int()?;
                if size < 0 {
                    return Err(INVALID);
                }
                UpdatePayload(ino, None, size)
            }
            13 => SetXAttr(ino, self.blob()?, self.blob()?),
            14 => RemoveXAttr(ino, self.blob()?),
            _ => return Err(INVALID),
        })
    }
}

pub(super) fn execute(
    db: &mut Connection,
    op: i32,
    arg: i64,
    data: &[u8],
) -> Result<Reply, String> {
    use Query::*;
    let mut r = Reader(data);
    let query = match op {
        0 => {
            // Reject incomplete commands before starting a transaction.
            let mut operations = Vec::new();
            while !r.0.is_empty() {
                operations.push(r.mutation()?);
            }
            store::apply(db, &operations).map_err(|e| e.to_string())?;
            return Ok(Reply::None);
        }
        1 if data.len() == 32 => CreateInode {
            kind: arg,
            mode: r.int()?,
            uid: r.int()?,
            gid: r.int()?,
            rdev: r.int()?,
        },
        2 => InodeExists(arg),
        3 => GetInode(arg),
        4 => HighWater,
        5 => ListInodes,
        6 => ListOrphans,
        7 => Lookup(arg, data),
        8 => ListDentries(None),
        9 => ListDentries(Some(arg)),
        10 => HasDentries(arg),
        11 => GetInline(arg),
        12 => GetXAttr(arg, data),
        13 => ListXAttrs(arg),
        14 => HasWhiteout(arg, data),
        15 => IsOpaque(arg),
        _ => return Err(INVALID.to_owned()),
    };
    store::query(db, query).map_err(|e| e.to_string())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn partial_message_cannot_commit_a_prefix() {
        let mut db = Connection::open_in_memory().unwrap();
        store::initialize(&mut db).unwrap();
        let mut bytes = vec![9];
        bytes.extend_from_slice(&1i64.to_le_bytes());
        bytes.push(7);
        bytes.extend_from_slice(&1i64.to_le_bytes());
        bytes.extend_from_slice(&u32::MAX.to_le_bytes());
        assert_eq!(execute(&mut db, 0, 0, &bytes).unwrap_err(), INVALID);
        assert_eq!(execute(&mut db, 15, 1, &[]).unwrap(), Reply::Number(0));
    }
}
