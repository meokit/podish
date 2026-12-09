//! Packet-only WireGuard boundary. No sockets, routes, DERP or guest attachment.
use boringtun::{
    noise::{Tunn, TunnResult},
    x25519::{PublicKey, StaticSecret},
};
use std::time::Duration;
use zeroize::Zeroizing;

const MTU: usize = 1280;
const WIRE_CAP: usize = MTU + 32;
const ERR_ARG: i32 = -1;
const ERR_PACKET: i32 = -5;
const ERR_SIZE: i32 = -7;
const ERR_ENGINE: i32 = -20;
const DONE: i32 = 0;
const NETWORK: i32 = 1;
const IPV4: i32 = 2;
const IPV6: i32 = 3;
// Encapsulation did not consume the IP input; caller retains it.
const HANDSHAKE: i32 = 4;
const RETRY: i32 = 5;

pub(crate) struct Peer {
    tunn: Tunn,
}

fn valid_ip(packet: &[u8]) -> bool {
    match packet.first().map(|b| b >> 4) {
        Some(4) if packet.len() >= 20 => {
            let header = ((packet[0] & 15) as usize) * 4;
            header >= 20
                && header <= packet.len()
                && u16::from_be_bytes([packet[2], packet[3]]) as usize == packet.len()
        }
        Some(6) if packet.len() >= 40 => {
            40 + u16::from_be_bytes([packet[4], packet[5]]) as usize == packet.len()
        }
        _ => false,
    }
}

impl Peer {
    pub(crate) fn new(
        local: [u8; 32],
        remote: [u8; 32],
        psk: Option<[u8; 32]>,
        keepalive: u16,
        index: u32,
    ) -> Option<Self> {
        let local = Zeroizing::new(local);
        if index == 0 || index > 0x00ff_ffff || *local == [0; 32] {
            return None;
        }
        let secret = StaticSecret::from(*local);
        let remote = PublicKey::from(remote);
        // Reject non-contributory keys before handing them to the engine.
        if !secret.diffie_hellman(&remote).was_contributory() || PublicKey::from(&secret) == remote
        {
            return None;
        }
        Some(Self {
            tunn: Tunn::new(
                secret,
                remote,
                psk,
                (keepalive != 0).then_some(keepalive),
                index,
                None,
            ),
        })
    }

    pub(crate) fn encapsulate(&mut self, ip: &[u8], out: &mut [u8]) -> (i32, usize) {
        if ip.len() > MTU || out.len() < WIRE_CAP {
            return (ERR_SIZE, 0);
        }
        if !valid_ip(ip) {
            return (ERR_PACKET, 0);
        }
        // Do not use BoringTun's internal lossy pending-IP queue. If a session
        // is unavailable, emit a handshake and let the owner retain/retry IP.
        if !self
            .tunn
            .time_since_last_handshake()
            .is_some_and(|age| age < Duration::from_secs(180))
        {
            return match self.tunn.format_handshake_initiation(out, false) {
                TunnResult::WriteToNetwork(bytes) => (HANDSHAKE, bytes.len()),
                TunnResult::Done => (RETRY, 0),
                _ => (ERR_ENGINE, 0),
            };
        }
        // BoringTun 0.7.1 leaves padding to the user; follow protocol rounding.
        let mut padded = [0u8; MTU];
        let length = (ip.len() + 15) & !15;
        padded[..ip.len()].copy_from_slice(ip);
        let (kind, n) = map(self.tunn.encapsulate(&padded[..length], out));
        if kind == NETWORK && n >= 4 && out[0] == 4 {
            (kind, n)
        } else {
            (ERR_ENGINE, 0)
        }
    }

    pub(crate) fn decapsulate(&mut self, wire: &[u8], out: &mut [u8]) -> (i32, usize) {
        if wire.len() > WIRE_CAP || out.len() < WIRE_CAP {
            return (ERR_SIZE, 0);
        }
        if wire.is_empty() {
            return (ERR_PACKET, 0);
        }
        map(self.tunn.decapsulate(None, wire, out))
    }

    pub(crate) fn tick(&mut self, out: &mut [u8]) -> (i32, usize) {
        if out.len() < WIRE_CAP {
            return (ERR_SIZE, 0);
        }
        map(self.tunn.update_timers(out))
    }
}

fn map(value: TunnResult<'_>) -> (i32, usize) {
    match value {
        TunnResult::Done => (DONE, 0),
        TunnResult::WriteToNetwork(data) => (NETWORK, data.len()),
        TunnResult::WriteToTunnelV4(data, _) if data.len() <= MTU && valid_ip(data) => {
            (IPV4, data.len())
        }
        TunnResult::WriteToTunnelV6(data, _) if data.len() <= MTU && valid_ip(data) => {
            (IPV6, data.len())
        }
        TunnResult::WriteToTunnelV4(..) | TunnResult::WriteToTunnelV6(..) => (ERR_PACKET, 0),
        TunnResult::Err(_) => (ERR_ENGINE, 0), // never format secret-bearing internals
    }
}

// All pointers are owner-thread only, non-overlapping, with fixed 32-byte keys.
// Local key is supplied by the trusted identity owner, never a JS argument.
#[no_mangle]
pub unsafe extern "C" fn fiber_wg_public_key(local: *const u8, output: *mut u8) -> i32 {
    if local.is_null() || output.is_null() {
        return ERR_ARG;
    }
    let key = Zeroizing::new(*(local as *const [u8; 32]));
    if *key == [0; 32] {
        return ERR_ARG;
    }
    let secret = StaticSecret::from(*key);
    let public = PublicKey::from(&secret);
    std::ptr::copy_nonoverlapping(public.as_bytes().as_ptr(), output, 32);
    0
}
#[no_mangle]
pub unsafe extern "C" fn fiber_wg_peer_add(
    local: *const u8,
    remote: *const u8,
    psk: *const u8,
    keepalive: u16,
    index: u32,
) -> usize {
    if local.is_null() || remote.is_null() {
        return 0;
    }
    let local = *(local as *const [u8; 32]);
    let remote = *(remote as *const [u8; 32]);
    let psk = (!psk.is_null()).then(|| *(psk as *const [u8; 32]));
    Peer::new(local, remote, psk, keepalive, index)
        .map(|p| Box::into_raw(Box::new(p)) as usize)
        .unwrap_or(0)
}
#[no_mangle]
pub unsafe extern "C" fn fiber_wg_peer_destroy(handle: usize) {
    if handle != 0 {
        drop(Box::from_raw(handle as *mut Peer));
    }
}
unsafe fn with_io(
    handle: usize,
    input: *const u8,
    length: usize,
    output: *mut u8,
    cap: usize,
    written: *mut usize,
    op: impl FnOnce(&mut Peer, &[u8], &mut [u8]) -> (i32, usize),
) -> i32 {
    if handle == 0 || input.is_null() || output.is_null() || written.is_null() {
        return ERR_ARG;
    }
    *written = 0;
    if length > WIRE_CAP || cap < WIRE_CAP {
        return ERR_SIZE;
    }
    let (rc, n) = op(
        &mut *(handle as *mut Peer),
        std::slice::from_raw_parts(input, length),
        std::slice::from_raw_parts_mut(output, WIRE_CAP),
    );
    *written = n;
    rc
}
#[no_mangle]
pub unsafe extern "C" fn fiber_wg_encapsulate(
    handle: usize,
    input: *const u8,
    length: usize,
    output: *mut u8,
    cap: usize,
    written: *mut usize,
) -> i32 {
    with_io(
        handle,
        input,
        length,
        output,
        cap,
        written,
        Peer::encapsulate,
    )
}
#[no_mangle]
pub unsafe extern "C" fn fiber_wg_decapsulate(
    handle: usize,
    input: *const u8,
    length: usize,
    output: *mut u8,
    cap: usize,
    written: *mut usize,
) -> i32 {
    with_io(
        handle,
        input,
        length,
        output,
        cap,
        written,
        Peer::decapsulate,
    )
}
#[no_mangle]
pub unsafe extern "C" fn fiber_wg_tick(
    handle: usize,
    output: *mut u8,
    cap: usize,
    written: *mut usize,
) -> i32 {
    if handle == 0 || output.is_null() || written.is_null() {
        return ERR_ARG;
    }
    *written = 0;
    if cap < WIRE_CAP {
        return ERR_SIZE;
    }
    let (rc, n) = (*(handle as *mut Peer)).tick(std::slice::from_raw_parts_mut(output, WIRE_CAP));
    *written = n;
    rc
}

fn packet(ipv6: bool, length: usize, marker: u8) -> Vec<u8> {
    let mut p = vec![0; length];
    if ipv6 {
        p[0] = 0x60;
        p[4..6].copy_from_slice(&((length - 40) as u16).to_be_bytes());
        p[6] = 59;
        p[7] = 64;
        p[8] = 0xfd;
        p[23] = 1;
        p[24] = 0xfd;
        p[39] = 2;
        p[40..].fill(marker);
    } else {
        p[0] = 0x45;
        p[2..4].copy_from_slice(&(length as u16).to_be_bytes());
        p[8] = 64;
        p[9] = 253;
        p[12..16].copy_from_slice(&[10, 0, 0, 1]);
        p[16..20].copy_from_slice(&[10, 0, 0, 2]);
        p[20..].fill(marker);
    }
    p
}
fn peers() -> Option<(Peer, Peer)> {
    let mut a = Zeroizing::new([0; 32]);
    let mut b = Zeroizing::new([0; 32]);
    getrandom::getrandom(&mut *a).ok()?;
    getrandom::getrandom(&mut *b).ok()?;
    let pa = PublicKey::from(&StaticSecret::from(*a));
    let pb = PublicKey::from(&StaticSecret::from(*b));
    Some((
        Peer::new(*a, *pb.as_bytes(), None, 0, 1)?,
        Peer::new(*b, *pa.as_bytes(), None, 0, 2)?,
    ))
}
fn handshake(a: &mut Peer, b: &mut Peer, ip: &[u8]) -> bool {
    let mut x = [0; WIRE_CAP];
    let mut y = [0; WIRE_CAP];
    let (rc, n) = a.encapsulate(ip, &mut x);
    if (rc, n) != (HANDSHAKE, 148) {
        return false;
    }
    let (rc, n) = b.decapsulate(&x[..n], &mut y);
    if (rc, n) != (NETWORK, 92) {
        return false;
    }
    let (rc, n) = a.decapsulate(&y[..n], &mut x);
    if (rc, n) != (NETWORK, 32) {
        return false;
    }
    b.decapsulate(&x[..n], &mut y) == (DONE, 0)
}
fn check_exchange(a: &mut Peer, b: &mut Peer, ip: &[u8]) -> Option<usize> {
    let mut x = [0; WIRE_CAP];
    let mut y = [0; WIRE_CAP];
    let (rc, n) = a.encapsulate(ip, &mut x);
    if rc != NETWORK || n != ((ip.len() + 15) & !15) + 32 {
        return None;
    }
    let expected = if ip[0] >> 4 == 4 { IPV4 } else { IPV6 };
    let (rc, len) = b.decapsulate(&x[..n], &mut y);
    if (rc, len) != (expected, ip.len()) || &y[..len] != ip {
        return None;
    }
    Some(n)
}

// Runtime self-test deliberately confined to two in-process peers.
// Return 0 = success, no key material returned or logged.
#[no_mangle]
pub extern "C" fn fiber_wg_self_test() -> i32 {
    let Some((mut a, mut b)) = peers() else {
        return -101;
    };
    let min = packet(false, 20, 1);
    if !handshake(&mut a, &mut b, &min) {
        return -102;
    }
    if check_exchange(&mut a, &mut b, &min) != Some(64) {
        return -103;
    }
    if check_exchange(&mut b, &mut a, &packet(true, 40, 2)) != Some(80) {
        return -104;
    }
    if check_exchange(&mut a, &mut b, &packet(false, MTU, 3)) != Some(WIRE_CAP) {
        return -105;
    }
    if check_exchange(&mut b, &mut a, &packet(true, MTU, 4)) != Some(WIRE_CAP) {
        return -106;
    }
    if a.encapsulate(&packet(false, MTU + 1, 5), &mut [0; WIRE_CAP]) != (ERR_SIZE, 0) {
        return -107;
    }
    if a.tick(&mut [0; WIRE_CAP]).0 < 0 {
        return -108;
    }
    0
}

#[cfg(test)]
mod tests {
    use super::*;
    use mock_instant::MockClock;
    #[test]
    fn pair_mtu_and_replay_tamper_reorder() {
        assert_eq!(fiber_wg_self_test(), 0);
        let (mut a, mut b) = peers().unwrap();
        let p = packet(false, 37, 3);
        assert!(handshake(&mut a, &mut b, &p));
        let mut x = [0; WIRE_CAP];
        let mut y = [0; WIRE_CAP];
        let mut out = [0; WIRE_CAP];
        let (rc, n) = a.encapsulate(&p, &mut x);
        assert_eq!(rc, NETWORK);
        let (rc, m) = a.encapsulate(&packet(true, 53, 8), &mut y);
        assert_eq!(rc, NETWORK);
        // Out of order valid packet followed by older one; replay rejected.
        assert_eq!(b.decapsulate(&y[..m], &mut out), (IPV6, 53));
        assert_eq!(b.decapsulate(&x[..n], &mut out), (IPV4, 37));
        assert!(b.decapsulate(&x[..n], &mut out).0 < 0);
        let (rc, n) = a.encapsulate(&p, &mut x);
        assert_eq!(rc, NETWORK);
        let mut bad = x;
        bad[n - 1] ^= 1;
        assert!(b.decapsulate(&bad[..n], &mut out).0 < 0);
        assert_eq!(b.decapsulate(&x[..n], &mut out), (IPV4, 37));
        assert_eq!(a.encapsulate(&p, &mut [0; 32]), (ERR_SIZE, 0));
        assert_eq!(a.encapsulate(&[0; 20], &mut x), (ERR_PACKET, 0));
    }
    #[test]
    fn handshake_mac_and_persistent_keepalive() {
        let secret_a = StaticSecret::from([11; 32]);
        let secret_b = StaticSecret::from([22; 32]);
        let mut a = Peer::new(
            [11; 32],
            *PublicKey::from(&secret_b).as_bytes(),
            None,
            25,
            1,
        )
        .unwrap();
        let mut b =
            Peer::new([22; 32], *PublicKey::from(&secret_a).as_bytes(), None, 0, 2).unwrap();
        let p = packet(false, 20, 1);
        let mut x = [0; WIRE_CAP];
        let mut y = [0; WIRE_CAP];
        assert_eq!(a.encapsulate(&p, &mut x), (HANDSHAKE, 148));
        let mut bad = x;
        bad[116] ^= 1; // mutate the handshake MAC1
        assert!(b.decapsulate(&bad[..148], &mut y).0 < 0);
        let (rc, n) = b.decapsulate(&x[..148], &mut y);
        assert_eq!((rc, n), (NETWORK, 92));
        let (rc, n) = a.decapsulate(&y[..n], &mut x);
        assert_eq!((rc, n), (NETWORK, 32));
        assert_eq!(b.decapsulate(&x[..n], &mut y), (DONE, 0));
        MockClock::advance(Duration::from_secs(25));
        assert_eq!(a.tick(&mut x), (NETWORK, 32));
        assert_eq!(b.decapsulate(&x[..32], &mut y), (DONE, 0));
        assert_eq!(
            a.encapsulate(&packet(true, MTU + 1, 9), &mut x),
            (ERR_SIZE, 0)
        );
    }

    #[test]
    fn lost_handshake_timer_retry_and_rekey() {
        let (mut a, mut b) = peers().unwrap();
        let p = packet(false, 20, 1);
        let mut x = [0; WIRE_CAP];
        let mut y = [0; WIRE_CAP];
        assert_eq!(a.encapsulate(&p, &mut x), (HANDSHAKE, 148)); // drop
        assert_eq!(a.encapsulate(&p, &mut x), (RETRY, 0));
        MockClock::advance(Duration::from_secs(6));
        let (rc, n) = a.tick(&mut x);
        assert_eq!((rc, n), (NETWORK, 148));
        let (rc, n) = b.decapsulate(&x[..n], &mut y);
        assert_eq!((rc, n), (NETWORK, 92));
        let (rc, n) = a.decapsulate(&y[..n], &mut x);
        assert_eq!((rc, n), (NETWORK, 32));
        assert_eq!(b.decapsulate(&x[..n], &mut y), (DONE, 0));
        MockClock::advance(Duration::from_secs(1));
        assert_eq!(a.tick(&mut x), (DONE, 0));
        assert_eq!(check_exchange(&mut a, &mut b, &p), Some(64));
        MockClock::advance(Duration::from_secs(120));
        let (rc, n) = a.tick(&mut x);
        assert_eq!((rc, n), (NETWORK, 148));
        let (rc, n) = b.decapsulate(&x[..n], &mut y);
        assert_eq!((rc, n), (NETWORK, 92));
        let (rc, n) = a.decapsulate(&y[..n], &mut x);
        assert_eq!((rc, n), (NETWORK, 32));
        assert_eq!(b.decapsulate(&x[..n], &mut y), (DONE, 0));
        assert_eq!(check_exchange(&mut a, &mut b, &p), Some(64));
    }
}
