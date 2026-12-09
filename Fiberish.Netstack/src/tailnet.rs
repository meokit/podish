//! Explicit snapshot-scoped IPv4 guest transport. No exit node, host sockets,
//! routing-table mutation, or fallback outside the authenticated peer map.
use crate::{
    control::relay_snapshot,
    derp::{decode, HEADER_LEN, MAX_PAYLOAD},
    derp_session::{Event, Session},
    fiber_netns_get_ipv4, fiber_netns_poll, fiber_netns_tunnel_rx, fiber_netns_tunnel_tx,
    wg::Peer,
};
use serde_json::{json, Value};
use std::{collections::VecDeque, net::Ipv4Addr};

const MTU: usize = 1280;
const WIRE: usize = 1312;
const QUEUE: usize = 64;
const EGRESS_CAP: usize = 1 << 20;
const TIMEOUT_MS: i64 = 15000;
const TICK_MS: i64 = 1000;

#[derive(Clone, Copy, Debug)]
struct Prefix {
    network: u32,
    bits: u8,
}
impl Prefix {
    fn parse(s: &str) -> Option<Self> {
        let (ip, bits) = s.split_once('/')?;
        let ip = u32::from(ip.parse::<Ipv4Addr>().ok()?);
        let bits = bits.parse::<u8>().ok()?;
        // Never import a default/exit route.
        if !(1..=32).contains(&bits) {
            return None;
        }
        let mask = u32::MAX << (32 - bits);
        Some(Self {
            network: ip & mask,
            bits,
        })
    }
    fn contains(self, ip: u32) -> bool {
        ip & (u32::MAX << (32 - self.bits)) == self.network
    }
}
fn parse_key(s: &str) -> Option<[u8; 32]> {
    let s = s.strip_prefix("nodekey:")?;
    if s.len() != 64 || !s.is_ascii() {
        return None;
    }
    let mut out = [0; 32];
    for (i, b) in out.iter_mut().enumerate() {
        *b = u8::from_str_radix(&s[i * 2..i * 2 + 2], 16).ok()?;
    }
    Some(out)
}

struct Pending {
    packet: Vec<u8>,
    since: i64,
}
struct RoutePeer {
    key: [u8; 32],
    prefixes: Vec<Prefix>,
    engine: Peer,
    active: bool,
    queue: VecDeque<Pending>,
}
#[derive(Default)]
struct Counters {
    derp_send: u64,
    derp_recv: u64,
    preferred: u64,
    handshake_tx: u64,
    handshake_rx: u64,
    ip_tx: u64,
    ip_rx: u64,
    peer_gone: u64,
    peer_not_here: u64,
    no_route: u64,
    invalid: u64,
    non_wg: u64,
    expired: u64,
    queue_rejected: u64,
    rx_backpressure: u64,
    engine_errors: u64,
    peak_queue: usize,
}
struct Tailnet {
    relay: Session,
    ready: bool,
    failed: Option<&'static str>,
    peer_gone_key: Option<[u8; 32]>,
    peer_gone_reason: u8,
    self_ip: u32,
    guest: Option<(u64, u32)>,
    peers: Vec<RoutePeer>,
    ingress: Vec<u8>,
    egress: Vec<u8>,
    incoming: VecDeque<Vec<u8>>,
    next_tick: i64,
    counters: Counters,
}
impl Tailnet {
    fn create(node: &[u8; 32], map: &Value, region: u64) -> Option<Self> {
        if map["Stale"] != false
            || !map["DERPMap"]
                .as_array()?
                .iter()
                .any(|r| r["RegionID"].as_u64() == Some(region))
        {
            return None;
        }
        let self_ip = map["Node"]["Addresses"]
            .as_array()?
            .iter()
            .filter_map(|p| Prefix::parse(p.as_str()?))
            .find(|p| p.bits == 32)?
            .network;
        let peers = map["Peers"].as_array()?;
        if peers.len() > 256 {
            return None;
        }
        let mut routes = Vec::new();
        for p in peers {
            // This explicit session connects one DERP region. Unknown home
            // region may be reached there; known different regions are not
            // assumed reachable. No exit-node/default routes.
            let home = p["HomeDERP"].as_u64().unwrap_or(0);
            if home != 0 && home != region {
                continue;
            }
            let key = parse_key(p["Key"].as_str()?)?;
            let prefixes: Vec<_> = p["AllowedIPs"]
                .as_array()?
                .iter()
                .filter_map(|x| Prefix::parse(x.as_str()?))
                .collect();
            if prefixes.is_empty() {
                continue;
            }
            if prefixes.len() > 256 || routes.iter().any(|r: &RoutePeer| r.key == key) {
                return None;
            }
            let engine = Peer::new(*node, key, None, 25, (routes.len() + 1) as u32)?;
            routes.push(RoutePeer {
                key,
                prefixes,
                engine,
                active: false,
                queue: VecDeque::new(),
            });
        }
        Some(Self {
            relay: Session::new_relay(node),
            ready: false,
            failed: None,
            peer_gone_key: None,
            peer_gone_reason: 0,
            self_ip,
            guest: None,
            peers: routes,
            ingress: vec![],
            egress: vec![],
            incoming: VecDeque::new(),
            next_tick: 0,
            counters: Counters::default(),
        })
    }
    fn route(&self, ip: u32) -> Option<usize> {
        let mut best: Option<(usize, u8)> = None;
        let mut ambiguous = false;
        for (i, p) in self.peers.iter().enumerate() {
            for prefix in &p.prefixes {
                if !prefix.contains(ip) {
                    continue;
                }
                match best {
                    None => {
                        best = Some((i, prefix.bits));
                        ambiguous = false;
                    }
                    Some((_, bits)) if prefix.bits > bits => {
                        best = Some((i, prefix.bits));
                        ambiguous = false;
                    }
                    Some((other, bits)) if prefix.bits == bits && other != i => ambiguous = true,
                    _ => {}
                }
            }
        }
        if ambiguous {
            None
        } else {
            best.map(|x| x.0)
        }
    }
    fn queued(&self) -> usize {
        self.peers.iter().map(|p| p.queue.len()).sum()
    }
    fn push_wire(&mut self, bytes: &[u8]) -> Result<(), &'static str> {
        if bytes.len() > EGRESS_CAP - self.egress.len() {
            return Err("DERP output capacity");
        }
        self.egress.extend_from_slice(bytes);
        Ok(())
    }
    fn wire(&mut self, idx: usize, packet: &[u8]) -> Result<(), &'static str> {
        let mut out = [0; WIRE + 32 + HEADER_LEN];
        let n = self
            .relay
            .send_packet(&self.peers[idx].key, packet, &mut out)
            .map_err(|_| "DERP SendPacket")?;
        self.push_wire(&out[..n])?;
        self.counters.derp_send += 1;
        if packet.first() == Some(&1) || packet.first() == Some(&2) {
            self.counters.handshake_tx += 1;
        }
        Ok(())
    }
    fn receive(&mut self, input: &[u8]) -> Result<bool, &'static str> {
        if input.len() > MAX_PAYLOAD + HEADER_LEN - self.ingress.len() {
            return Err("DERP input cap");
        }
        self.ingress.extend_from_slice(input);
        let mut progress = false;
        for _ in 0..64 {
            let Some((_, n)) = decode(&self.ingress).map_err(|_| "DERP frame")? else {
                break;
            };
            let frame: Vec<_> = self.ingress.drain(..n).collect();
            let mut out = vec![0; frame.len().max(4096)];
            let (event, len) = self
                .relay
                .receive(&frame, &mut out)
                .map_err(|_| "DERP session protocol/authentication")?;
            match event {
                Event::ClientInfo | Event::SendPong => self.push_wire(&out[..len])?,
                Event::ServerInfo => {
                    self.relay.ready().map_err(|_| "DERP Ready")?;
                    let mut prefer = [0; 6];
                    let n = self
                        .relay
                        .preferred(&mut prefer)
                        .map_err(|_| "DERP NotePreferred")?;
                    self.push_wire(&prefer[..n])?;
                    self.ready = true;
                    self.counters.preferred += 1;
                }
                Event::RecvPacket => {
                    self.counters.derp_recv += 1;
                    let peer: [u8; 32] = out[..32].try_into().unwrap();
                    let Some(idx) = self.peers.iter().position(|p| p.key == peer) else {
                        self.counters.invalid += 1;
                        continue;
                    };
                    let packet = &out[32..len];
                    if packet.len() < 4
                        || packet[1..4] != [0, 0, 0]
                        || !(1..=4).contains(&packet[0])
                    {
                        self.counters.non_wg += 1;
                        continue;
                    }
                    if packet[0] == 1 || packet[0] == 2 {
                        self.counters.handshake_rx += 1;
                    }
                    self.peers[idx].active = true;
                    let mut ip = [0; WIRE];
                    let (rc, n) = self.peers[idx].engine.decapsulate(packet, &mut ip);
                    match rc {
                        0 => {}
                        1 => self.wire(idx, &ip[..n])?,
                        2 => {
                            if let Some((_, guest)) = self.guest {
                                if let Some((src, dst)) = addresses(&ip[..n]) {
                                    if dst == self.self_ip
                                        && self.route(src) == Some(idx)
                                        && rewrite(&mut ip[..n], false, self.self_ip, guest)
                                    {
                                        if self.incoming.len() < QUEUE {
                                            self.incoming.push_back(ip[..n].to_vec());
                                        } else {
                                            self.counters.queue_rejected += 1;
                                        }
                                    } else {
                                        self.counters.invalid += 1;
                                    }
                                } else {
                                    self.counters.invalid += 1;
                                }
                            }
                        }
                        _ => self.counters.engine_errors += 1,
                    }
                }
                Event::PeerGone => {
                    self.counters.peer_gone += 1;
                    let peer: [u8; 32] = out[..32].try_into().unwrap();
                    self.peer_gone_key = Some(peer);
                    self.peer_gone_reason = out[32];
                    if out[32] == 1 {
                        self.counters.peer_not_here += 1;
                    }
                    // Keep owner queue until bounded deadline; transport may
                    // recover. PeerGone does not grant or revoke route scope.
                }
                _ => {}
            }
            progress = true;
        }
        Ok(progress)
    }
    fn step(&mut self, ns: u64, status: i32, input: &[u8], now: i64) -> Result<bool, &'static str> {
        if status >= 2 || status < 0 {
            return Err("DERP transport disconnected or rejected");
        }
        if status == 0 {
            return Ok(false);
        }
        if ns != 0 {
            let mut ip = 0;
            let mut prefix = 0;
            if let Some((h, _)) = self.guest {
                if h != ns {
                    return Err("guest namespace changed");
                }
            } else {
                if fiber_netns_get_ipv4(ns, &mut ip, &mut prefix) != 0 {
                    return Err("guest namespace");
                }
                self.guest = Some((ns, ip));
            }
        }
        let mut progress = self.receive(input)?;
        if !self.ready || ns == 0 {
            return Ok(progress);
        }
        while let Some(packet) = self.incoming.front() {
            let rc = unsafe { fiber_netns_tunnel_rx(ns, packet.as_ptr(), packet.len()) };
            match rc {
                0 => {
                    self.incoming.pop_front();
                    self.counters.ip_rx += 1;
                    progress = true;
                }
                -4 => {
                    self.counters.rx_backpressure += 1;
                    break;
                }
                _ => return Err("tunnel ingress"),
            }
        }
        if fiber_netns_poll(ns, now, std::ptr::null_mut()) != 0 {
            return Err("tunnel poll");
        }
        let guest = self.guest.unwrap().1;
        for _ in 0..16 {
            if self.queued() >= QUEUE {
                break;
            }
            let mut packet = [0; MTU];
            let mut n = 0;
            let rc = unsafe { fiber_netns_tunnel_tx(ns, packet.as_mut_ptr(), MTU, &mut n) };
            if rc == 0 {
                break;
            }
            if rc != 1 {
                return Err("tunnel egress");
            }
            progress = true;
            let Some((src, dst)) = addresses(&packet[..n]) else {
                self.counters.invalid += 1;
                continue;
            };
            if src != guest {
                self.counters.invalid += 1;
                continue;
            }
            let Some(idx) = self.route(dst) else {
                self.counters.no_route += 1;
                continue;
            };
            if !rewrite(&mut packet[..n], true, guest, self.self_ip) {
                self.counters.invalid += 1;
                continue;
            }
            self.peers[idx].active = true;
            self.peers[idx].queue.push_back(Pending {
                packet: packet[..n].to_vec(),
                since: now,
            });
            self.counters.peak_queue = self.counters.peak_queue.max(self.queued());
        }
        let tick = now >= self.next_tick;
        if tick {
            self.next_tick = now.saturating_add(TICK_MS);
        }
        for i in 0..self.peers.len() {
            let mut out = [0; WIRE];
            if tick && self.peers[i].active {
                let (rc, n) = self.peers[i].engine.tick(&mut out);
                if rc == 1 {
                    self.wire(i, &out[..n])?;
                    progress = true;
                } else if rc < 0 {
                    self.counters.engine_errors += 1;
                }
            }
            for _ in 0..4 {
                let Some(p) = self.peers[i].queue.front() else {
                    break;
                };
                if now.saturating_sub(p.since) >= TIMEOUT_MS {
                    self.peers[i].queue.pop_front();
                    self.counters.expired += 1;
                    progress = true;
                    continue;
                }
                let p = self.peers[i].queue.front().unwrap().packet.clone();
                let (rc, n) = self.peers[i].engine.encapsulate(&p, &mut out);
                if rc == 1 || rc == 4 {
                    self.wire(i, &out[..n])?;
                    progress = true;
                    if rc == 1 {
                        self.peers[i].queue.pop_front();
                        self.counters.ip_tx += 1;
                    } else {
                        break;
                    }
                } else if rc == 5 {
                    break;
                } else {
                    self.peers[i].queue.pop_front();
                    self.counters.engine_errors += 1;
                    progress = true;
                }
            }
        }
        Ok(progress)
    }
    fn stats(&self) -> Vec<u8> {
        let c = &self.counters;
        json!({"ready":self.ready,"error":self.failed,"selfIpv4":Ipv4Addr::from(self.self_ip).to_string(),
            "peers":self.peers.len(),"queued":self.queued(),"peakQueue":c.peak_queue,"pendingRx":self.incoming.len(),
            "derpSend":c.derp_send,"derpRecv":c.derp_recv,"notePreferred":c.preferred,
            "handshakeTx":c.handshake_tx,"handshakeRx":c.handshake_rx,"ipTx":c.ip_tx,"ipRx":c.ip_rx,
            "peerGone":c.peer_gone,"peerNotHere":c.peer_not_here,
            "lastPeerGoneKey":self.peer_gone_key.map(|k|format!("nodekey:{}",k.iter().map(|b|format!("{b:02x}")).collect::<String>())),
            "lastPeerGoneReason":self.peer_gone_reason,"noRoute":c.no_route,"invalid":c.invalid,
            "nonWg":c.non_wg,"expired":c.expired,"queueRejected":c.queue_rejected,
            "rxBackpressure":c.rx_backpressure,"engineErrors":c.engine_errors}).to_string().into_bytes()
    }
}

// IPv4-only one-to-one boundary address translation. No port rewrite, no
// fragments or arbitrary encapsulated protocols. Recompute IPv4 and TCP/UDP
// pseudo-header checksums including odd-length payloads.
fn addresses(p: &[u8]) -> Option<(u32, u32)> {
    if p.len() < 20 || p[0] >> 4 != 4 {
        return None;
    }
    let h = (p[0] & 15) as usize * 4;
    if h < 20
        || h > p.len()
        || u16::from_be_bytes([p[2], p[3]]) as usize != p.len()
        || u16::from_be_bytes([p[6], p[7]]) & 0x3fff != 0
    {
        return None;
    }
    Some((
        u32::from_be_bytes(p[12..16].try_into().unwrap()),
        u32::from_be_bytes(p[16..20].try_into().unwrap()),
    ))
}
fn sum(bytes: &[u8]) -> u32 {
    bytes
        .chunks(2)
        .map(|b| u16::from_be_bytes([b[0], *b.get(1).unwrap_or(&0)]) as u32)
        .sum()
}
fn fold(mut n: u32) -> u16 {
    while n >> 16 != 0 {
        n = (n & 65535) + (n >> 16);
    }
    !(n as u16)
}
fn rewrite(p: &mut [u8], source: bool, from: u32, to: u32) -> bool {
    let Some((src, dst)) = addresses(p) else {
        return false;
    };
    if (if source { src } else { dst }) != from {
        return false;
    }
    let h = (p[0] & 15) as usize * 4;
    let proto = p[9];
    let check = match proto {
        6 if p.len() >= h + 20 => Some(h + 16),
        17 if p.len() >= h + 8 => Some(h + 6),
        1 if p.len() >= h + 8 => None,
        _ => return false,
    };
    let at = if source { 12 } else { 16 };
    p[at..at + 4].copy_from_slice(&to.to_be_bytes());
    p[10..12].fill(0);
    let c = fold(sum(&p[..h]));
    p[10..12].copy_from_slice(&c.to_be_bytes());
    if let Some(i) = check {
        if proto == 17 && p[i..i + 2] == [0, 0] {
            return true;
        }
        p[i..i + 2].fill(0);
        let mut c = fold(sum(&p[12..20]) + (proto as u32) + (p.len() - h) as u32 + sum(&p[h..]));
        if proto == 17 && c == 0 {
            c = 0xffff;
        }
        p[i..i + 2].copy_from_slice(&c.to_be_bytes());
    }
    true
}

// Owner-worker handles, same ownership contract as existing WG/DERP handles.
#[no_mangle]
pub extern "C" fn fiber_tailnet_create(control: usize, region: u32) -> usize {
    let Ok((key, map)) = relay_snapshot(control) else {
        return 0;
    };
    Tailnet::create(&*key, &map, region as u64)
        .map(|p| Box::into_raw(Box::new(p)) as usize)
        .unwrap_or(0)
}
#[no_mangle]
pub unsafe extern "C" fn fiber_tailnet_destroy(h: usize) {
    if h != 0 {
        drop(Box::from_raw(h as *mut Tailnet));
    }
}
#[no_mangle]
pub unsafe extern "C" fn fiber_tailnet_step(
    h: usize,
    ns: u64,
    status: i32,
    input: *const u8,
    len: usize,
    now: i64,
    out: *mut u8,
    cap: usize,
    written: *mut usize,
) -> i32 {
    if h == 0
        || written.is_null()
        || (len > 0 && input.is_null())
        || (cap > 0 && out.is_null())
        || len > 65536
    {
        return -1;
    }
    *written = 0;
    let p = &mut *(h as *mut Tailnet);
    if p.failed.is_some() {
        return -2;
    }
    let data = if len == 0 {
        &[]
    } else {
        std::slice::from_raw_parts(input, len)
    };
    match p.step(ns, status, data, now) {
        Ok(progress) => {
            let n = cap.min(p.egress.len());
            if n > 0 {
                std::ptr::copy_nonoverlapping(p.egress.as_ptr(), out, n);
                p.egress.drain(..n);
            }
            *written = n;
            if progress || n > 0 {
                1
            } else {
                0
            }
        }
        Err(e) => {
            p.failed = Some(e);
            p.ready = false;
            p.egress.clear();
            -2
        }
    }
}
#[no_mangle]
pub unsafe extern "C" fn fiber_tailnet_stats(
    h: usize,
    out: *mut u8,
    cap: usize,
    written: *mut usize,
) -> i32 {
    if h == 0 || written.is_null() {
        return -1;
    }
    let data = (*(h as *mut Tailnet)).stats();
    *written = data.len();
    if data.len() > cap {
        return -2;
    }
    if out.is_null() {
        return -1;
    }
    std::ptr::copy_nonoverlapping(data.as_ptr(), out, data.len());
    0
}

#[cfg(test)]
mod tests {
    use super::*;
    use curve25519_dalek::montgomery::MontgomeryPoint;

    fn key_text(k: u8) -> String {
        let public = MontgomeryPoint::mul_base_clamped([k; 32]).to_bytes();
        format!(
            "nodekey:{}",
            public
                .iter()
                .map(|b| format!("{b:02x}"))
                .collect::<String>()
        )
    }

    #[test]
    fn longest_prefix_and_no_exit_route() {
        let map = json!({"Stale":false,"Node":{"Addresses":["100.64.0.1/32"]},
        "DERPMap":[{"RegionID":999}],"Peers":[
            {"Key":key_text(8),"AllowedIPs":["100.64.0.0/10","0.0.0.0/0"],"HomeDERP":999},
            {"Key":key_text(9),"AllowedIPs":["100.64.0.9/32"],"HomeDERP":999},
            {"Key":key_text(10),"AllowedIPs":["100.64.0.10/32"],"HomeDERP":998}
        ]});
        let p = Tailnet::create(&[7; 32], &map, 999).unwrap();
        assert_eq!(p.route(u32::from(Ipv4Addr::new(100, 64, 0, 9))), Some(1));
        assert_eq!(p.route(u32::from(Ipv4Addr::new(100, 64, 0, 11))), Some(0));
        assert_eq!(p.route(u32::from(Ipv4Addr::new(8, 8, 8, 8))), None);
        assert_eq!(p.peers.len(), 2);
    }

    #[test]
    fn ipv4_tcp_translation_checksum_and_reverse() {
        let src = u32::from(Ipv4Addr::new(10, 88, 0, 2));
        let dst = u32::from(Ipv4Addr::new(100, 64, 0, 10));
        let mapped = u32::from(Ipv4Addr::new(100, 64, 0, 11));
        let mut p = vec![0; 41];
        p[0] = 0x45;
        p[2..4].copy_from_slice(&41u16.to_be_bytes());
        p[8] = 64;
        p[9] = 6;
        p[12..16].copy_from_slice(&src.to_be_bytes());
        p[16..20].copy_from_slice(&dst.to_be_bytes());
        p[32] = 0x50;
        p[33] = 2;
        p[40] = 0x42;
        assert!(rewrite(&mut p, true, src, mapped));
        assert_eq!(addresses(&p), Some((mapped, dst)));
        assert_eq!(fold(sum(&p[..20])), 0);
        assert_eq!(fold(sum(&p[12..20]) + 6 + 21 + sum(&p[20..])), 0);
        // Reverse address translation changes destination on the inbound packet.
        p[12..16].copy_from_slice(&dst.to_be_bytes());
        p[16..20].copy_from_slice(&mapped.to_be_bytes());
        assert!(rewrite(&mut p, false, mapped, src));
        assert_eq!(addresses(&p), Some((dst, src)));
        assert_eq!(fold(sum(&p[12..20]) + 6 + 21 + sum(&p[20..])), 0);
        p[6] = 0x20;
        assert!(!rewrite(&mut p, false, src, mapped)); // no fragments
    }
}
