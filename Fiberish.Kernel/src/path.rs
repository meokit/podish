//! Native namei controller. A walk owns all continuation frames, including
//! lookup flags saved across symlinks. Each effect returns to the host without
//! holding locks or retaining a pointer to a managed location or buffer.
use std::slice;

const ENOENT: i32 = -2;
const EXDEV: i32 = -18;
const ENOTDIR: i32 = -20;
const ENAMETOOLONG: i32 = -36;
const ELOOP: i32 = -40;
const FOLLOW: u32 = 1;
const DIRECTORY: u32 = 2;
const NO_FOLLOW: u32 = 4;
const CREATE: u32 = 8;
const PARENT: u32 = 1 << 8;
const NO_XDEV: u32 = 1 << 10;
const NO_MAGIC: u32 = 1 << 11;
const NO_SYMLINKS: u32 = 1 << 12;
// Open-create needs the final missing name after following all symlink frames.
const OPEN_CREATE: u32 = 1 << 13;
const MAX_LINKS: u32 = 40;
const PATH_MAX: usize = 4096;
const NAME_MAX: usize = 255;

fn validate(bytes: &[u8]) -> i32 {
    if bytes.is_empty() {
        return ENOENT;
    }
    if bytes.len() >= PATH_MAX {
        return ENAMETOOLONG;
    }
    let mut len = 0;
    for &b in bytes {
        if b == 0 {
            return ENOENT;
        }
        if b == b'/' {
            len = 0;
        } else {
            len += 1;
            if len > NAME_MAX {
                return ENAMETOOLONG;
            }
        }
    }
    0
}
#[no_mangle]
pub unsafe extern "C" fn fk_path_validate(bytes: *const u8, len: usize) -> i32 {
    if bytes.is_null() {
        return ENOENT;
    }
    validate(slice::from_raw_parts(bytes, len))
}

#[no_mangle]
pub unsafe extern "C" fn fk_path_split(
    bytes: *const u8,
    len: usize,
    slash: &mut i32,
    end: &mut i32,
) -> i32 {
    if bytes.is_null() {
        return ENOENT;
    }
    let path = slice::from_raw_parts(bytes, len);
    let error = validate(path);
    if error != 0 {
        return error;
    }
    let Some(last) = path.iter().rposition(|&b| b != b'/') else {
        return ENOENT;
    };
    *end = (last + 1) as i32;
    *slash = path[..last]
        .iter()
        .rposition(|&b| b == b'/')
        .map_or(-1, |i| i as i32);
    0
}

struct Frame {
    bytes: Vec<u8>,
    pos: usize,
    end: usize,
    flags: u32,
    walked: bool,
}
impl Frame {
    fn new(bytes: &[u8], pos: usize, flags: u32) -> Self {
        let end = bytes.iter().rposition(|&b| b != b'/').map_or(0, |i| i + 1);
        Self {
            bytes: bytes.to_vec(),
            pos,
            end,
            flags,
            walked: false,
        }
    }
}

// Mirrored by NativePathParts.Action. Negative results are Linux errors.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[repr(i32)]
enum Action {
    Done,
    Dot,
    BeginUp,
    CrossUp,
    Parent,
    Stay,
    Refresh,
    Directory,
    Search,
    SaveName,
    Cached,
    Revalidate,
    Evict,
    Lookup,
    Cache,
    Mount,
    CrossDown,
    Inspect,
    Accept,
    AcceptLast,
    Magic,
    ReadLink,
    Finish,
    RefreshFinal,
    CheckFinal,
    Next,
    Missing,
}
use Action::*;

pub struct PathWalk {
    frames: Vec<Frame>,
    state: Action,
    last: bool,
    name_start: usize,
    depth: u32,
    links: u32,
    single: bool,
}
impl PathWalk {
    fn new(bytes: &[u8], pos: usize, flags: u32, depth: u32, links: u32, mode: u32) -> Self {
        let mut root = Frame::new(bytes, pos, flags);
        if mode == 1 || mode == 2 {
            root.pos = bytes.len();
        }
        let state = match mode {
            1 | 2 => Directory,
            3 => BeginUp,
            4 | 5 => ReadLink,
            _ => Next,
        };
        Self {
            frames: vec![root],
            state,
            last: mode != 2 && mode != 5,
            name_start: 0,
            depth,
            links,
            single: mode != 0,
        }
    }
    fn check_link(&self) -> Result<(), i32> {
        if self.links >= MAX_LINKS || self.depth as usize + self.frames.len() > MAX_LINKS as usize {
            Err(ELOOP)
        } else {
            Ok(())
        }
    }
    fn push(&mut self, bytes: &[u8]) -> Result<bool, i32> {
        self.check_link()?;
        if bytes.is_empty() {
            return Err(ENOENT);
        }
        let absolute = bytes[0] == b'/';
        let mut flags = self.frames.last().unwrap().flags;
        if !self.last {
            flags = (flags | FOLLOW) & !NO_FOLLOW;
        }
        self.frames
            .push(Frame::new(bytes, absolute as usize, flags));
        self.links += 1;
        self.state = Next;
        Ok(absolute)
    }
    fn next(&mut self) -> Action {
        if self.single && self.frames.len() == 1 {
            return Done;
        }
        let f = self.frames.last_mut().unwrap();
        if f.pos >= f.end {
            return Finish;
        }
        while f.pos < f.end && f.bytes[f.pos] == b'/' {
            f.pos += 1;
        }
        self.name_start = f.pos;
        while f.pos < f.end && f.bytes[f.pos] != b'/' {
            f.pos += 1;
        }
        self.last = f.pos == f.end;
        let walked = f.walked;
        f.walked = false;
        match &f.bytes[self.name_start..f.pos] {
            b"." => Dot,
            b".." => BeginUp,
            _ => {
                f.walked = true;
                if walked {
                    Directory
                } else {
                    Refresh
                }
            }
        }
    }
    fn finish(&mut self) -> Action {
        if self.frames.len() == 1 {
            return Done;
        }
        self.frames.pop();
        self.next()
    }
    fn final_check(&mut self) -> Action {
        let f = self.frames.last().unwrap();
        if f.flags & DIRECTORY != 0 || f.bytes.last() == Some(&b'/') {
            CheckFinal
        } else {
            self.finish()
        }
    }
    fn advance(&mut self, reply: i32) -> Result<Action, i32> {
        let f = self.frames.last().unwrap();
        let flags = f.flags;
        if reply < 0 {
            if self.state == Lookup
                && reply == ENOENT
                && self.last
                && flags & OPEN_CREATE != 0
                && self.frames[..self.frames.len() - 1]
                    .iter()
                    .all(|frame| frame.pos >= frame.end)
            {
                return Ok(Missing);
            }
            if self.state == Lookup && reply == ENOENT && self.last && flags & CREATE != 0 {
                return Ok(SaveName);
            }
            return Err(reply);
        }
        Ok(match self.state {
            Done => Done,
            Next | Dot | Parent | Stay | SaveName | Missing | Accept | AcceptLast => self.next(),
            BeginUp | CrossUp => match reply {
                1 => Stay, // process root, including a root reached through a mount
                2 if flags & NO_XDEV != 0 => return Err(EXDEV),
                2 => CrossUp,
                _ => Parent,
            },
            Refresh => Directory,
            Directory if reply == 0 => return Err(ENOTDIR),
            Directory => Search,
            Search if self.last && flags & PARENT != 0 => SaveName,
            Search => Cached,
            Cached => match reply {
                0 => Lookup,
                1 => Revalidate,
                _ => Mount,
            },
            Revalidate if reply == 0 => Evict,
            Revalidate | Cache | CrossDown => Mount,
            Evict => Lookup,
            Lookup => Cache,
            Mount if reply == 0 => Inspect,
            Mount if flags & NO_XDEV != 0 => return Err(EXDEV),
            Mount => CrossDown,
            Inspect => {
                let magic = reply == 2;
                if reply != 0 && flags & NO_SYMLINKS != 0 && (!self.last || flags & NO_FOLLOW == 0)
                {
                    return Err(ELOOP);
                }
                if magic && flags & NO_MAGIC != 0 && (!self.last || flags & NO_FOLLOW == 0) {
                    return Err(ELOOP);
                }
                let follow = !self.last || (flags & (FOLLOW | NO_FOLLOW | NO_SYMLINKS) == FOLLOW);
                if magic && flags & NO_MAGIC != 0 && !self.last {
                    return Err(ELOOP);
                }
                if reply != 0 && follow && !(magic && flags & NO_MAGIC != 0) {
                    if magic {
                        Magic
                    } else {
                        ReadLink
                    }
                } else if self.last {
                    AcceptLast
                } else {
                    Accept
                }
            }
            Magic if reply != 0 => self.next(),
            Magic => ReadLink,
            ReadLink => return Err(ENOENT), // success replaces the state via push
            Finish if !f.walked => RefreshFinal,
            Finish | RefreshFinal => self.final_check(),
            CheckFinal if reply == 0 => return Err(ENOTDIR),
            CheckFinal => self.finish(),
        })
    }
    fn step(&mut self, reply: i32) -> Result<Action, i32> {
        self.state = if self.state == Next {
            self.next()
        } else {
            self.advance(reply)?
        };
        if self.state == ReadLink {
            self.check_link()?;
        }
        Ok(self.state)
    }
}

#[repr(C)]
pub struct Step {
    bytes: *const u8,
    len: usize,
    position: usize,
    depth: u32,
    links: u32,
}

#[no_mangle]
pub unsafe extern "C" fn fk_path_start(
    bytes: *const u8,
    len: usize,
    pos: usize,
    flags: u32,
    depth: u32,
    links: u32,
    mode: u32,
) -> *mut PathWalk {
    let bytes = if len == 0 {
        &[]
    } else {
        slice::from_raw_parts(bytes, len)
    };
    Box::into_raw(Box::new(PathWalk::new(
        bytes, pos, flags, depth, links, mode,
    )))
}
#[no_mangle]
pub unsafe extern "C" fn fk_path_drop(walk: *mut PathWalk) {
    drop(Box::from_raw(walk));
}
#[no_mangle]
pub unsafe extern "C" fn fk_path_push_link(
    walk: &mut PathWalk,
    bytes: *const u8,
    len: usize,
) -> i32 {
    if bytes.is_null() || len == 0 {
        return ENOENT;
    }
    walk.push(slice::from_raw_parts(bytes, len))
        .map_or_else(|rc| rc, |absolute| absolute as i32)
}
#[no_mangle]
pub extern "C" fn fk_path_step(walk: &mut PathWalk, reply: i32, out: &mut Step) -> i32 {
    // Staged entry points may start directly at a host effect.
    let action = if reply == i32::MAX && walk.state != Next {
        if walk.state == ReadLink && walk.check_link().is_err() {
            return ELOOP;
        }
        walk.state
    } else {
        match walk.step(reply) {
            Ok(a) => a,
            Err(rc) => return rc,
        }
    };
    let f = walk.frames.last().unwrap();
    let name = if matches!(
        action,
        Cached | Revalidate | Evict | Lookup | SaveName | Missing | AcceptLast
    ) {
        &f.bytes[walk.name_start..f.pos]
    } else {
        &[]
    };
    *out = Step {
        bytes: name.as_ptr(),
        len: name.len(),
        position: walk.frames[0].pos,
        depth: (walk.frames.len() - 1) as u32,
        links: walk.links,
    };
    action as i32
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn component_validation_and_create_split_preserve_bytes() {
        assert_eq!(validate(b"a/\xff"), 0);
        assert_eq!(validate(b"a\0b"), ENOENT);
        let mut long = vec![b'a'; 257];
        long[256] = 0;
        assert_eq!(validate(&long), ENAMETOOLONG);
        let mut slash = 0;
        let mut end = 0;
        let bytes = b"a/\xff///";
        assert_eq!(
            unsafe { fk_path_split(bytes.as_ptr(), bytes.len(), &mut slash, &mut end) },
            0
        );
        assert_eq!((slash, end), (1, 3));
    }

    #[test]
    fn mount_hints_and_real_crossings() {
        let mut walk = PathWalk::new(b"../file", 0, NO_XDEV, 0, 0, 0);
        assert_eq!(walk.step(0), Ok(BeginUp));
        assert_eq!(walk.advance(2), Err(EXDEV));
        assert_eq!(walk.step(1), Ok(Stay));
        assert_eq!(walk.step(0), Ok(Refresh));
        assert_eq!(walk.step(0), Ok(Directory));
        assert_eq!(walk.step(1), Ok(Search));
        assert_eq!(walk.step(0), Ok(Cached));
        assert_eq!(walk.step(1), Ok(Revalidate));
        assert_eq!(walk.step(1), Ok(Mount));
        assert_eq!(walk.advance(1), Err(EXDEV));
        assert_eq!(walk.step(0), Ok(Inspect));
        assert_eq!(walk.step(0), Ok(AcceptLast));
    }

    #[test]
    fn resolve_rejects_intermediate_and_followed_final_symlinks() {
        let mut walk = PathWalk::new(b"a/b", 0, NO_SYMLINKS | FOLLOW, 0, 0, 0);
        walk.state = Inspect;
        walk.last = false;
        assert_eq!(walk.advance(1), Err(ELOOP));
        walk.last = true;
        assert_eq!(walk.advance(1), Err(ELOOP));
        walk.frames[0].flags |= NO_FOLLOW;
        assert_eq!(walk.advance(1), Ok(AcceptLast));
        walk.frames[0].flags = FOLLOW | NO_MAGIC;
        assert_eq!(walk.advance(2), Err(ELOOP));
        walk.frames[0].flags = NO_MAGIC | NO_FOLLOW;
        assert_eq!(walk.advance(2), Ok(AcceptLast));
    }

    #[test]
    fn nested_absolute_link_and_restored_outer_flags() {
        let mut walk = PathWalk::new(b"link/\xff", 0, NO_FOLLOW, 0, 0, 0);
        assert_eq!(walk.step(0), Ok(Refresh));
        assert_eq!(walk.push(b"/"), Ok(true));
        assert_eq!(walk.frames[1].flags, FOLLOW);
        assert_eq!(walk.step(0), Ok(Finish));
        assert_eq!(walk.step(0), Ok(RefreshFinal));
        assert_eq!(walk.step(0), Ok(CheckFinal));
        assert_eq!(walk.advance(0), Err(ENOTDIR));
        assert_eq!(walk.step(1), Ok(Directory));
        assert_eq!(walk.frames[0].flags, NO_FOLLOW);
        assert_eq!(&walk.frames[0].bytes[walk.name_start..], b"\xff");
        assert_eq!(walk.links, 1);
    }

    #[test]
    fn links_count_across_completed_frames_and_creates_only_mask_enoent() {
        let mut walk = PathWalk::new(b"leaf", 0, CREATE, 0, 39, 0);
        walk.last = true;
        walk.state = Lookup;
        assert_eq!(walk.advance(-13), Err(-13));
        assert_eq!(walk.advance(ENOENT), Ok(SaveName));
        assert_eq!(walk.push(b"link"), Ok(false));
        assert_eq!(walk.push(b"loop"), Err(ELOOP));
        walk.frames.pop();
        assert_eq!(walk.push(b"loop"), Err(ELOOP));
    }

    #[test]
    fn open_create_only_accepts_missing_terminal_target() {
        let mut terminal = PathWalk::new(b"link", 0, FOLLOW | OPEN_CREATE, 0, 0, 0);
        terminal.frames[0].pos = terminal.frames[0].end;
        terminal.last = true;
        assert_eq!(terminal.push(b"\xff"), Ok(false));
        terminal.last = true;
        terminal.state = Lookup;
        assert_eq!(terminal.advance(ENOENT), Ok(Missing));
        assert_eq!(terminal.advance(-13), Err(-13));

        let mut intermediate = PathWalk::new(b"link/child", 0, FOLLOW | OPEN_CREATE, 0, 0, 0);
        intermediate.frames[0].pos = 4;
        intermediate.last = false;
        assert_eq!(intermediate.push(b"missing"), Ok(false));
        intermediate.last = true;
        intermediate.state = Lookup;
        assert_eq!(intermediate.advance(ENOENT), Err(ENOENT));
    }
}
