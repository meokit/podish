//! Directory record packing and mutation coordination. Host performs filesystem effects.
use std::collections::BTreeMap;
use std::sync::Mutex;
#[no_mangle]
pub extern "C" fn fk_dirent_size(name_len: usize, abi64: i32) -> i32 {
    let (base, align) = if abi64 != 0 {
        (20usize, 8usize)
    } else {
        (12, 4)
    };
    match name_len
        .checked_add(base)
        .and_then(|x| x.checked_add(align - 1))
    {
        Some(n) if n <= i32::MAX as usize => (n & !(align - 1)) as i32,
        _ => -1,
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_dirent_pack(
    abi64: i32,
    ino: u64,
    next: i64,
    kind: u8,
    name: *const u8,
    len: usize,
    out: *mut u8,
    capacity: usize,
) -> i32 {
    let size = fk_dirent_size(len, abi64);
    if size < 0 || capacity < size as usize || out.is_null() || (len != 0 && name.is_null()) {
        return 0;
    }
    let name = if len == 0 {
        &[]
    } else {
        std::slice::from_raw_parts(name, len)
    };
    let b = std::slice::from_raw_parts_mut(out, size as usize);
    b.fill(0);
    if abi64 != 0 {
        b[..8].copy_from_slice(&ino.to_le_bytes());
        b[8..16].copy_from_slice(&next.to_le_bytes());
        b[16..18].copy_from_slice(&(size as u16).to_le_bytes());
        b[18] = kind;
        b[19..19 + len].copy_from_slice(name);
    } else {
        b[..4].copy_from_slice(&(ino as u32).to_le_bytes());
        b[4..8].copy_from_slice(&(next as u32).to_le_bytes());
        b[8..10].copy_from_slice(&(size as u16).to_le_bytes());
        b[10..10 + len].copy_from_slice(name);
        b[size as usize - 1] = kind;
    }
    size
}
#[repr(C)]
pub struct FuseDirent {
    pub ino: u64,
    pub next: u64,
    pub name_offset: usize,
    pub name_len: usize,
    pub kind: u32,
    pub record_len: i32,
    pub advance: usize,
}
/// 1 is a valid entry, 0 is buffer full, -1 is malformed input.
#[no_mangle]
pub unsafe extern "C" fn fk_fuse_dirent(
    data: *const u8,
    len: usize,
    pos: usize,
    remaining: i32,
    out: *mut FuseDirent,
) -> i32 {
    let Some(out) = out.as_mut() else {
        return -1;
    };
    if data.is_null() || pos > len || len - pos < 24 {
        return -1;
    }
    let bytes = std::slice::from_raw_parts(data, len);
    let ino = u64::from_le_bytes(bytes[pos..pos + 8].try_into().unwrap());
    let next = u64::from_le_bytes(bytes[pos + 8..pos + 16].try_into().unwrap());
    let name_len = u32::from_le_bytes(bytes[pos + 16..pos + 20].try_into().unwrap()) as usize;
    let kind = u32::from_le_bytes(bytes[pos + 20..pos + 24].try_into().unwrap());
    if name_len == 0 || name_len > 255 || name_len > len - pos - 24 || next > i64::MAX as u64 {
        return -1;
    }
    let start = pos + 24;
    if bytes[start..start + name_len]
        .iter()
        .any(|&b| b == 0 || b == b'/')
    {
        return -1;
    }
    let record_len = fk_dirent_size(name_len, 1);
    if record_len > remaining {
        return 0;
    }
    *out = FuseDirent {
        ino,
        next,
        name_offset: start,
        name_len,
        kind,
        record_len,
        advance: (24 + name_len + 7) & !7,
    };
    1
}

type ReservationMap = BTreeMap<(u64, Vec<u8>), u64>;
#[derive(Default)]
pub struct Names(Mutex<(u64, ReservationMap)>);
#[no_mangle]
pub extern "C" fn fk_name_reservations_new() -> *mut Names {
    Box::into_raw(Box::new(Names::default()))
}
#[no_mangle]
pub unsafe extern "C" fn fk_name_reservations_drop(p: *mut Names) {
    if !p.is_null() {
        drop(Box::from_raw(p));
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_name_reserve(
    p: *mut Names,
    parent: u64,
    name: *const u8,
    len: usize,
) -> u64 {
    let Some(p) = p.as_ref() else {
        return 0;
    };
    if name.is_null() && len != 0 {
        return 0;
    }
    let bytes = if len == 0 {
        &[]
    } else {
        std::slice::from_raw_parts(name, len)
    };
    let mut s = p.0.lock().unwrap();
    let key = (parent, bytes.to_vec());
    if s.1.contains_key(&key) {
        return 0;
    }
    s.0 = s.0.wrapping_add(1);
    if s.0 == 0 {
        s.0 = 1;
    }
    let token = s.0;
    s.1.insert(key, token);
    token
}
#[no_mangle]
pub unsafe extern "C" fn fk_name_release(p: *mut Names, token: u64) {
    if let Some(p) = p.as_ref() {
        p.0.lock().unwrap().1.retain(|_, value| *value != token);
    }
}
/// Exchange controller: steps 1..3 apply, 4..6 roll back. Negative result is final errno.
pub struct Exchange {
    step: i32,
    error: i32,
}
#[no_mangle]
pub extern "C" fn fk_exchange_new() -> *mut Exchange {
    Box::into_raw(Box::new(Exchange { step: 0, error: 0 }))
}
#[no_mangle]
pub unsafe extern "C" fn fk_exchange_drop(p: *mut Exchange) {
    if !p.is_null() {
        drop(Box::from_raw(p));
    }
}
#[no_mangle]
pub unsafe extern "C" fn fk_exchange_next(p: *mut Exchange, result: i32) -> i32 {
    let Some(p) = p.as_mut() else {
        return -22;
    };
    match p.step {
        0 => {
            p.step = 1;
            1
        }
        1 => {
            if result < 0 {
                p.step = 7;
                result
            } else {
                p.step = 2;
                2
            }
        }
        2 => {
            if result < 0 {
                p.error = result;
                p.step = 4;
                4
            } else {
                p.step = 3;
                3
            }
        }
        3 => {
            if result < 0 {
                p.error = result;
                p.step = 5;
                5
            } else {
                p.step = 7;
                0
            }
        }
        4 => {
            p.step = 7;
            p.error
        }
        5 => {
            p.step = 6;
            6
        }
        6 => {
            p.step = 7;
            p.error
        }
        _ => 0,
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn fuse_record_validation_and_buffer_limits() {
        unsafe {
            let mut bytes = [0u8; 32];
            bytes[..8].copy_from_slice(&7u64.to_le_bytes());
            bytes[8..16].copy_from_slice(&9u64.to_le_bytes());
            bytes[16..20].copy_from_slice(&2u32.to_le_bytes());
            bytes[20..24].copy_from_slice(&8u32.to_le_bytes());
            bytes[24] = b'x';
            bytes[25] = 0xff;
            let mut entry = FuseDirent {
                ino: 0,
                next: 0,
                name_offset: 0,
                name_len: 0,
                kind: 0,
                record_len: 0,
                advance: 0,
            };
            assert_eq!(
                fk_fuse_dirent(bytes.as_ptr(), bytes.len(), 0, 23, &mut entry),
                0
            );
            assert_eq!(
                fk_fuse_dirent(bytes.as_ptr(), bytes.len(), 0, 24, &mut entry),
                1
            );
            assert_eq!(
                (entry.ino, entry.next, entry.name_len, entry.advance),
                (7, 9, 2, 32)
            );
            bytes[25] = b'/';
            assert_eq!(
                fk_fuse_dirent(bytes.as_ptr(), bytes.len(), 0, 24, &mut entry),
                -1
            );
        }
    }
    #[test]
    fn concurrent_name_reservation_allows_one_holder() {
        unsafe {
            let p = fk_name_reservations_new();
            let addr = p as usize;
            let threads: Vec<_> = (0..32)
                .map(|_| {
                    std::thread::spawn(move || {
                        fk_name_reserve(addr as *mut Names, 1, b"name".as_ptr(), 4)
                    })
                })
                .collect();
            let tokens: Vec<_> = threads
                .into_iter()
                .map(|t| t.join().unwrap())
                .filter(|&id| id != 0)
                .collect();
            assert_eq!(tokens.len(), 1);
            fk_name_release(p, tokens[0]);
            assert_ne!(fk_name_reserve(p, 1, b"name".as_ptr(), 4), 0);
            fk_name_reservations_drop(p);
        }
    }
    #[test]
    fn dirent_and_exchange() {
        unsafe {
            let name = b"x\xff";
            let mut b = [0xff; 24];
            assert_eq!(
                fk_dirent_pack(1, 7, 9, 8, name.as_ptr(), 2, b.as_mut_ptr(), 24),
                24
            );
            assert_eq!(&b[19..22], b"x\xff\0");
            let e = fk_exchange_new();
            assert_eq!(fk_exchange_next(e, 0), 1);
            assert_eq!(fk_exchange_next(e, 0), 2);
            assert_eq!(fk_exchange_next(e, 0), 3);
            assert_eq!(fk_exchange_next(e, -5), 5);
            assert_eq!(fk_exchange_next(e, -1), 6);
            assert_eq!(fk_exchange_next(e, -1), -5);
            fk_exchange_drop(e);
        }
    }
    #[test]
    fn names_are_raw_and_reusable() {
        unsafe {
            let p = fk_name_reservations_new();
            let a = b"\xff";
            let b = b"\xfe";
            let token = fk_name_reserve(p, 1, a.as_ptr(), 1);
            assert_ne!(token, 0);
            assert_eq!(fk_name_reserve(p, 1, a.as_ptr(), 1), 0);
            assert_ne!(fk_name_reserve(p, 1, b.as_ptr(), 1), 0);
            fk_name_release(p, token);
            assert_ne!(fk_name_reserve(p, 1, a.as_ptr(), 1), 0);
            fk_name_reservations_drop(p);
        }
    }
}
