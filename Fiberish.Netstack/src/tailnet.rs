//! Explicit snapshot-scoped IPv4 guest transport. Optional approved exit node;
//! no host sockets, routing-table mutation, or fallback outside the peer map.
use crate::{
    acl::PacketPolicy,
    control::{live_relay_snapshot, live_relay_valid, relay_snapshot},
    derp::{decode, HEADER_LEN, MAX_PAYLOAD},
    derp_session::{Event, Session},
    fiber_netns_dns_configure, fiber_netns_get_ipv4, fiber_netns_poll, fiber_netns_tunnel_rx,
    fiber_netns_tunnel_tx,
    wg::Peer,
};
use serde_json::{json, Value};
use std::{
    collections::{HashMap, VecDeque},
    net::Ipv4Addr,
};

const MTU: usize = 1280;
const WIRE: usize = 1312;
const QUEUE: usize = 64;
const EGRESS_CAP: usize = 1 << 20;
const TIMEOUT_MS: i64 = 15000;
const TICK_MS: i64 = 1000;
const EXIT_FLOW_CAP: usize = 256;
const EXIT_FLOW_IDLE_MS: i64 = 120000;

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
        // Default is installed only by explicit validated exit selection.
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
        self.bits == 0 || ip & (u32::MAX << (32 - self.bits)) == self.network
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
    exit: bool,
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
    no_route_first: Option<u32>,
    invalid: u64,
    non_wg: u64,
    expired: u64,
    queue_rejected: u64,
    rx_backpressure: u64,
    engine_errors: u64,
    peak_queue: usize,
    exit_ip_tx: u64,
    exit_ip_rx: u64,
    exit_flow_rejected: u64,
    policy_rejected: u64,
}
struct LivePolicy {
    control: usize,
    filter: PacketPolicy,
    // Reply-only state for ALL allowed destinations (not just exit traffic).
    flows: HashMap<(usize, ExitFlow), i64>,
}

impl LivePolicy {
    fn outbound(&self, own_ip: u32, peer: usize, packet: &[u8]) -> bool {
        let Some(flow) = exit_flow(packet, true) else {
            return false;
        };
        if !self
            .filter
            .allows(own_ip, flow.remote, flow.protocol, flow.remote_port)
        {
            return false;
        }
        // A TCP flow starts with a SYN; a random ACK or response packet does
        // not open a receive permission. UDP is tracked by the exact tuple.
        if self.flows.contains_key(&(peer, flow)) {
            return true;
        }
        self.flows.len() < EXIT_FLOW_CAP
            && match flow.protocol {
                6 => tcp_starts_flow(packet),
                17 => true,
                _ => false,
            }
    }
    fn record_sent(&mut self, peer: usize, packet: &[u8], now: i64) -> bool {
        let Some(flow) = exit_flow(packet, true) else {
            return false;
        };
        if self.flows.len() >= EXIT_FLOW_CAP && !self.flows.contains_key(&(peer, flow)) {
            return false;
        }
        self.flows.insert((peer, flow), now);
        true
    }
    fn reply(&mut self, own_ip: u32, peer: usize, packet: &[u8], now: i64) -> bool {
        let Some(flow) = exit_flow(packet, false) else {
            return false;
        };
        if !self
            .filter
            .allows(own_ip, flow.remote, flow.protocol, flow.remote_port)
            || (flow.protocol == 6 && tcp_starts_flow(packet))
        {
            return false;
        }
        self.flows.get_mut(&(peer, flow)).is_some_and(|last| {
            if now.saturating_sub(*last) >= EXIT_FLOW_IDLE_MS {
                return false;
            }
            *last = now;
            true
        })
    }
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
    exit_peer: Option<usize>,
    exit_flows: HashMap<ExitFlow, i64>,
    ingress: Vec<u8>,
    egress: Vec<u8>,
    incoming: VecDeque<(Vec<u8>, bool)>,
    dns: Vec<u8>,
    dns_installed: bool,
    next_tick: i64,
    counters: Counters,
    live: Option<LivePolicy>,
}
impl Tailnet {
    fn create(node: &[u8; 32], map: &Value, region: u64) -> Option<Self> {
        Self::create_with_exit(node, map, region, None)
    }
    fn create_with_exit(
        node: &[u8; 32],
        map: &Value,
        region: u64,
        selected: Option<[u8; 32]>,
    ) -> Option<Self> {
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
        let mut exit_peer = None;
        for p in peers {
            // This explicit session connects one DERP region. Unknown home
            // region may be reached there; known different regions are not
            // assumed reachable. Only the exact selected approved node gets /0.
            let home = p["HomeDERP"].as_u64().unwrap_or(0);
            if home != 0 && home != region {
                continue;
            }
            let key = parse_key(p["Key"].as_str()?)?;
            let mut prefixes: Vec<_> = p["AllowedIPs"]
                .as_array()?
                .iter()
                .filter_map(|x| Prefix::parse(x.as_str()?))
                .collect();
            if selected == Some(key) {
                if p["Online"] != true
                    || !p["AllowedIPs"]
                        .as_array()?
                        .iter()
                        .any(|ip| ip.as_str() == Some("0.0.0.0/0"))
                {
                    return None;
                }
                prefixes.push(Prefix {
                    network: 0,
                    bits: 0,
                });
                exit_peer = Some(routes.len());
            }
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
        if selected.is_some() && exit_peer.is_none() {
            return None;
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
            exit_peer,
            exit_flows: HashMap::new(),
            ingress: vec![],
            egress: vec![],
            incoming: VecDeque::new(),
            dns: dns_snapshot(map, self_ip),
            dns_installed: false,
            next_tick: 0,
            counters: Counters::default(),
            live: None,
        })
    }
    fn create_live(control: usize, region: u64, selected: Option<[u8; 32]>) -> Option<Self> {
        let (node, map, filter) = live_relay_snapshot(control).ok()?;
        let mut relay = Self::create_with_exit(&*node, &map, region, selected)?;
        if relay.peers.is_empty() || !filter.usable_for(relay.self_ip) {
            return None;
        }
        // Strict DNS must not introduce a non-authoritative public fallback.
        let mut dns: Value = serde_json::from_slice(&relay.dns).ok()?;
        dns["Strict"] = json!(true);
        relay.dns = if dns["Present"] == true {
            serde_json::to_vec(&dns).ok()?
        } else {
            vec![]
        };
        relay.live = Some(LivePolicy {
            control,
            filter,
            flows: HashMap::new(),
        });
        Some(relay)
    }

    fn revoke(&mut self, reason: &'static str) {
        self.failed = Some(reason);
        self.ready = false;
        self.egress.clear();
        if let Some(live) = self.live.as_mut() {
            live.flows.clear();
            self.incoming.clear();
            self.ingress.clear();
            self.exit_flows.clear();
            self.peers.clear(); // releases WG keys and pending per-peer packets
            self.exit_peer = None;
            self.dns.clear();
            if let Some((ns, _)) = self.guest {
                crate::revoke_tailnet_namespace(ns);
            }
            self.dns_installed = false;
        }
    }
    fn route_match(&self, ip: u32) -> Option<(usize, u8)> {
        let mut best: Option<(usize, u8)> = None;
        let mut ambiguous = false;
        for (i, p) in self.peers.iter().enumerate() {
            for prefix in &p.prefixes {
                if !prefix.contains(ip) || (prefix.bits == 0 && !public_exit_ip(ip)) {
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
            best
        }
    }
    #[cfg(test)]
    fn route(&self, ip: u32) -> Option<usize> {
        self.route_match(ip).map(|x| x.0)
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
    fn receive(&mut self, input: &[u8], now: i64) -> Result<bool, &'static str> {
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
                                let Some((src, dst)) = addresses(&ip[..n]) else {
                                    self.counters.invalid += 1;
                                    continue;
                                };
                                let Some((owner, bits)) = self.route_match(src) else {
                                    self.counters.invalid += 1;
                                    continue;
                                };
                                if dst != self.self_ip || owner != idx {
                                    self.counters.invalid += 1;
                                    continue;
                                }
                                let exit = bits == 0;
                                if let Some(live) = self.live.as_mut() {
                                    if !live.reply(self.self_ip, idx, &ip[..n], now) {
                                        self.counters.policy_rejected += 1;
                                        continue;
                                    }
                                }
                                if exit {
                                    let allowed = exit_flow(&ip[..n], false)
                                        .and_then(|flow| self.exit_flows.get_mut(&flow))
                                        .is_some_and(|last| {
                                            if now.saturating_sub(*last) >= EXIT_FLOW_IDLE_MS {
                                                return false;
                                            }
                                            *last = now;
                                            true
                                        });
                                    if !allowed {
                                        self.counters.exit_flow_rejected += 1;
                                        continue;
                                    }
                                }
                                if !rewrite(&mut ip[..n], false, self.self_ip, guest) {
                                    self.counters.invalid += 1;
                                    continue;
                                }
                                if self.incoming.len() < QUEUE {
                                    self.incoming.push_back((ip[..n].to_vec(), exit));
                                } else {
                                    self.counters.queue_rejected += 1;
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
        if self
            .live
            .as_ref()
            .is_some_and(|live| !live_relay_valid(live.control))
        {
            return Err("live control policy unavailable or stale");
        }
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
            if !self.dns_installed && !self.dns.is_empty() {
                // MagicDNS is local to the namespace; public names still follow
                // the same exit route as any other guest UDP flow.
                let rc =
                    unsafe { fiber_netns_dns_configure(ns, self.dns.as_ptr(), self.dns.len()) };
                if rc != 0 {
                    return Err("virtual DNS install");
                }
                self.dns_installed = true;
            }
        }
        self.exit_flows
            .retain(|_, last| now.saturating_sub(*last) < EXIT_FLOW_IDLE_MS);
        if let Some(live) = self.live.as_mut() {
            live.flows
                .retain(|_, last| now.saturating_sub(*last) < EXIT_FLOW_IDLE_MS);
        }
        let mut progress = self.receive(input, now)?;
        if !self.ready || ns == 0 {
            return Ok(progress);
        }
        while let Some((packet, exit)) = self.incoming.front() {
            let exit = *exit;
            let rc = unsafe { fiber_netns_tunnel_rx(ns, packet.as_ptr(), packet.len()) };
            match rc {
                0 => {
                    self.incoming.pop_front();
                    self.counters.ip_rx += 1;
                    if exit {
                        self.counters.exit_ip_rx += 1;
                    }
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
            let Some((idx, bits)) = self.route_match(dst) else {
                self.counters.no_route += 1;
                self.counters.no_route_first.get_or_insert(dst);
                continue;
            };
            let exit = bits == 0;
            if self
                .live
                .as_ref()
                .is_some_and(|live| !live.outbound(self.self_ip, idx, &packet[..n]))
            {
                self.counters.policy_rejected += 1;
                continue;
            }
            if exit && exit_flow(&packet[..n], true).is_none() {
                self.counters.exit_flow_rejected += 1;
                continue;
            }
            if !rewrite(&mut packet[..n], true, guest, self.self_ip) {
                self.counters.invalid += 1;
                continue;
            }
            self.peers[idx].active = true;
            self.peers[idx].queue.push_back(Pending {
                packet: packet[..n].to_vec(),
                since: now,
                exit,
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
                let exit = p.exit;
                let p = p.packet.clone();
                if self
                    .live
                    .as_ref()
                    .is_some_and(|live| !live.outbound(self.self_ip, i, &p))
                {
                    self.peers[i].queue.pop_front();
                    self.counters.policy_rejected += 1;
                    progress = true;
                    continue;
                }
                let (rc, n) = self.peers[i].engine.encapsulate(&p, &mut out);
                if rc == 1 || rc == 4 {
                    if rc == 1 && exit {
                        let Some(flow) = exit_flow(&p, true) else {
                            return Err("exit flow packet");
                        };
                        if self.exit_flows.len() >= EXIT_FLOW_CAP
                            && !self.exit_flows.contains_key(&flow)
                        {
                            self.peers[i].queue.pop_front();
                            self.counters.exit_flow_rejected += 1;
                            progress = true;
                            continue;
                        }
                        self.exit_flows.insert(flow, now);
                        self.counters.exit_ip_tx += 1;
                    }
                    self.wire(i, &out[..n])?;
                    if rc == 1 {
                        if let Some(live) = self.live.as_mut() {
                            if !live.record_sent(i, &p, now) {
                                return Err("live flow tracking");
                            }
                        }
                    }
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
        let mut dns_buf = [0u8; 1024];
        let mut dns_written = 0;
        let dns = self
            .guest
            .filter(|_| self.dns_installed)
            .and_then(|(ns, _)| {
                let rc = unsafe {
                    crate::fiber_netns_dns_stats(
                        ns,
                        dns_buf.as_mut_ptr(),
                        dns_buf.len(),
                        &mut dns_written,
                    )
                };
                (rc == 0)
                    .then(|| serde_json::from_slice::<Value>(&dns_buf[..dns_written]).ok())
                    .flatten()
            })
            .unwrap_or_else(|| json!({"enabled":false}));
        json!({"ready":self.ready,"error":self.failed,"selfIpv4":Ipv4Addr::from(self.self_ip).to_string(),
            "peers":self.peers.len(),"queued":self.queued(),"peakQueue":c.peak_queue,"pendingRx":self.incoming.len(),
            "derpSend":c.derp_send,"derpRecv":c.derp_recv,"notePreferred":c.preferred,
            "handshakeTx":c.handshake_tx,"handshakeRx":c.handshake_rx,"ipTx":c.ip_tx,"ipRx":c.ip_rx,
            "peerGone":c.peer_gone,"peerNotHere":c.peer_not_here,
            "lastPeerGoneKey":self.peer_gone_key.map(|k|format!("nodekey:{}",k.iter().map(|b|format!("{b:02x}")).collect::<String>())),
            "lastPeerGoneReason":self.peer_gone_reason,"noRoute":c.no_route,"invalid":c.invalid,
            "nonWg":c.non_wg,"noRouteFirst":c.no_route_first.map(|ip|Ipv4Addr::from(ip).to_string()),
            "expired":c.expired,"queueRejected":c.queue_rejected,
            "rxBackpressure":c.rx_backpressure,"engineErrors":c.engine_errors,
            "exitNodeKey":self.exit_peer.map(|i|format!("nodekey:{}",self.peers[i].key.iter().map(|b|format!("{b:02x}")).collect::<String>())),
            "exitIpTx":c.exit_ip_tx,"exitIpRx":c.exit_ip_rx,"exitFlowRejected":c.exit_flow_rejected,"exitFlows":self.exit_flows.len(),
            "livePolicy":self.live.is_some(),"policyRejected":c.policy_rejected,
            "liveFlows":self.live.as_ref().map_or(0, |l| l.flows.len()),
            "dnsInstalled":self.dns_installed,"dnsBytes":self.dns.len(),"dns":dns}).to_string().into_bytes()
    }
}

/// Builds the snapshot consumed by the namespace resolver: netmap DNS fields plus
/// every peer alias and its primary IPv4. Peers from other DERP regions are included:
/// MagicDNS is name resolution, not a route grant.
fn dns_snapshot(map: &Value, self_ip: u32) -> Vec<u8> {
    let dns = &map["DNS"];
    let nameservers: Vec<&str> = dns["Nameservers"]
        .as_array()
        .into_iter()
        .flatten()
        .filter_map(|v| v.as_str())
        .collect();
    let mut peers = Vec::new();
    for peer in map["Peers"].as_array().into_iter().flatten() {
        let ipv4 = peer["Addresses"]
            .as_array()
            .into_iter()
            .flatten()
            .filter_map(|a| a.as_str())
            .filter_map(Prefix::parse)
            .find(|p| p.bits == 32)
            .map(|p| Ipv4Addr::from(p.network).to_string());
        let Some(ipv4) = ipv4 else {
            continue;
        };
        let mut names = Vec::new();
        for key in ["Name", "Hostname", "DNSName"] {
            if let Some(name) = peer[key].as_str().filter(|n| !n.is_empty()) {
                names.push(name);
            }
        }
        if !names.is_empty() {
            peers.push(json!({"Names":names,"IPv4":ipv4}));
        }
    }
    let self_name = map["Node"]["Name"]
        .as_str()
        .or_else(|| map["Node"]["Hostname"].as_str())
        .unwrap_or("");
    json!({
        "Present":dns["MagicDNS"].as_bool().unwrap_or(false) || !nameservers.is_empty(),
        "MagicDNS":dns["MagicDNS"].as_bool().unwrap_or(false),
        "Proxied":dns["Proxied"].as_bool().unwrap_or(false),
        "BaseDomain":dns["BaseDomain"].as_str().unwrap_or(""),
        "Domains":dns["Domains"],
        "Nameservers":nameservers,
        "Self":{"Name":self_name,"IPv4":Ipv4Addr::from(self_ip).to_string()},
        "Peers":peers,
    })
    .to_string()
    .into_bytes()
}

// Default exit scope is public IPv4 only. Explicit authorized non-default
// prefixes still take precedence; unknown tailnet/local/special IPs do not
// leak through an exit route.
fn public_exit_ip(ip: u32) -> bool {
    let a = Ipv4Addr::from(ip);
    let o = a.octets();
    !a.is_private()
        && !a.is_loopback()
        && !a.is_link_local()
        && !a.is_multicast()
        && !a.is_unspecified()
        && !a.is_broadcast()
        && !a.is_documentation()
        && o[0] != 0
        && o[0] < 224
        && !(o[0] == 100 && (64..=127).contains(&o[1]))
        && !(o[0] == 198 && (18..=19).contains(&o[1]))
        && !(o[0] == 192 && o[1] == 0 && o[2] == 0)
}

#[derive(Clone, Copy, Hash, PartialEq, Eq, Debug)]
struct ExitFlow {
    protocol: u8,
    remote: u32,
    local_port: u16,
    remote_port: u16,
}
// The new broad /0 is reply-only for this outbound guest qualification.
// This is not the Tailscale ACL/packet-filter policy implementation.
fn exit_flow(p: &[u8], outbound: bool) -> Option<ExitFlow> {
    let (src, dst) = addresses(p)?;
    let h = (p[0] & 15) as usize * 4;
    let l4 = &p[h..];
    let (local_port, remote_port) = match p[9] {
        6 if l4.len() >= 20 && (l4[12] >> 4) >= 5 && ((l4[12] >> 4) as usize) * 4 <= l4.len() => {
            let a = u16::from_be_bytes([l4[0], l4[1]]);
            let b = u16::from_be_bytes([l4[2], l4[3]]);
            if outbound {
                (a, b)
            } else {
                (b, a)
            }
        }
        17 if l4.len() >= 8 && u16::from_be_bytes([l4[4], l4[5]]) as usize == l4.len() => {
            let a = u16::from_be_bytes([l4[0], l4[1]]);
            let b = u16::from_be_bytes([l4[2], l4[3]]);
            if outbound {
                (a, b)
            } else {
                (b, a)
            }
        }
        1 if l4.len() >= 8 && l4[1] == 0 && l4[0] == if outbound { 8 } else { 0 } => {
            (u16::from_be_bytes([l4[4], l4[5]]), 0)
        }
        _ => return None,
    };
    Some(ExitFlow {
        protocol: p[9],
        remote: if outbound { dst } else { src },
        local_port,
        remote_port,
    })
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
fn tcp_starts_flow(p: &[u8]) -> bool {
    if addresses(p).is_none() || p[9] != 6 {
        return false;
    }
    let h = (p[0] & 15) as usize * 4;
    p.get(h + 13).is_some_and(|flags| *flags & 0x17 == 0x02)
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
#[cfg(feature = "qualification")]
#[no_mangle]
pub extern "C" fn fiber_tailnet_create(control: usize, region: u32) -> usize {
    let Ok((key, map)) = relay_snapshot(control) else {
        return 0;
    };
    Tailnet::create(&*key, &map, region as u64)
        .map(|p| Box::into_raw(Box::new(p)) as usize)
        .unwrap_or(0)
}
/// Explicit IPv4 exit selection. Existing create() remains tailnet-only.
#[cfg(feature = "qualification")]
#[no_mangle]
pub unsafe extern "C" fn fiber_tailnet_create_exit(
    control: usize,
    region: u32,
    exit_public: *const u8,
) -> usize {
    if exit_public.is_null() {
        return 0;
    }
    let Ok((key, map)) = relay_snapshot(control) else {
        return 0;
    };
    let selected = *(exit_public as *const [u8; 32]);
    Tailnet::create_with_exit(&*key, &map, region as u64, Some(selected))
        .map(|p| Box::into_raw(Box::new(p)) as usize)
        .unwrap_or(0)
}
/// Unlike the fixture snapshot-only interface, this relay continuously
/// depends on the same authenticated control handle and its policy lease.
#[cfg(feature = "browser-tailnet")]
#[no_mangle]
pub unsafe extern "C" fn fiber_tailnet_create_live(
    control: usize,
    region: u32,
    exit_public: *const u8,
) -> usize {
    let selected = if exit_public.is_null() {
        None
    } else {
        Some(*(exit_public as *const [u8; 32]))
    };
    Tailnet::create_live(control, region as u64, selected)
        .map(|p| Box::into_raw(Box::new(p)) as usize)
        .unwrap_or(0)
}
#[cfg(feature = "browser-tailnet")]
#[no_mangle]
pub unsafe extern "C" fn fiber_tailnet_revoke(h: usize) {
    if h != 0 {
        (*(h as *mut Tailnet)).revoke("live control transport failed");
    }
}
/// Copy the resolver snapshot built from this netmap (MagicDNS name table and
/// forwarding resolvers). It contains no credentials and no packet data.
#[cfg(feature = "browser-tailnet")]
#[no_mangle]
pub unsafe extern "C" fn fiber_tailnet_dns_copy(
    h: usize,
    out: *mut u8,
    cap: usize,
    written: *mut usize,
) -> i32 {
    if h == 0 || written.is_null() || (cap > 0 && out.is_null()) {
        return -1;
    }
    let tailnet = &*(h as *const Tailnet);
    *written = tailnet.dns.len();
    if tailnet.dns.len() > cap {
        return -2;
    }
    if !tailnet.dns.is_empty() {
        std::ptr::copy_nonoverlapping(tailnet.dns.as_ptr(), out, tailnet.dns.len());
    }
    0
}

#[cfg(not(feature = "browser-tailnet"))]
#[no_mangle]
pub unsafe extern "C" fn fiber_tailnet_dns_copy(
    _h: usize,
    _out: *mut u8,
    _cap: usize,
    _written: *mut usize,
) -> i32 {
    // The relay snapshot is qualification-only; Release refuses to expose it.
    crate::ERR_NOT_SUPPORTED
}

#[no_mangle]
pub unsafe extern "C" fn fiber_tailnet_destroy(h: usize) {
    if h != 0 {
        let mut relay = Box::from_raw(h as *mut Tailnet);
        if relay.live.is_some() {
            relay.revoke("live relay stopped");
        }
        drop(relay);
    }
}
#[cfg(feature = "browser-tailnet")]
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
            p.revoke(e);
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
    fn dns_snapshot_carries_netmap_aliases_and_resolvers() {
        let map = serde_json::json!({
            "Node":{"Name":"guest.podish.test.","Hostname":"guest",
                "Addresses":["100.64.0.2/32"]},
            "DNS":{"Present":true,"MagicDNS":true,"Proxied":true,"BaseDomain":"podish.test",
                "Domains":["podish.test"],"Nameservers":["8.8.8.8"]},
            "Peers":[{"Name":"podish-official-echo.podish.test.","Hostname":"podish-official-echo",
                "Addresses":["100.64.0.9/32","fd7a:115c:a1e0::9/128"]},
                {"Name":"no-ipv4.podish.test.","Addresses":["fd7a:115c:a1e0::a/128"]}]
        });
        let dns = dns_snapshot(&map, 0x6440_0002);
        let dns: Value = serde_json::from_slice(&dns).unwrap();
        assert_eq!(dns["Present"], true);
        assert_eq!(dns["BaseDomain"], "podish.test");
        assert_eq!(dns["Nameservers"], serde_json::json!(["8.8.8.8"]));
        assert_eq!(dns["Self"]["IPv4"], "100.64.0.2");
        assert_eq!(dns["Self"]["Name"], "guest.podish.test.");
        assert_eq!(dns["Peers"].as_array().unwrap().len(), 1);
        assert_eq!(dns["Peers"][0]["IPv4"], "100.64.0.9");
        assert_eq!(
            dns["Peers"][0]["Names"][0],
            "podish-official-echo.podish.test."
        );
        // The snapshot is directly consumable by the namespace resolver.
        let parsed = crate::dns::DnsConfig::parse(dns.to_string().as_bytes()).unwrap();
        assert_eq!(
            parsed.lookup("podish-official-echo"),
            crate::dns::Lookup::Address(0x6440_0009)
        );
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
    #[test]
    fn only_selected_approved_online_exit_can_supply_public_default() {
        let mut map = json!({"Stale":false,"Node":{"Addresses":["100.64.0.1/32"]},
            "DERPMap":[{"RegionID":999}],"Peers":[
            {"Key":key_text(8),"AllowedIPs":["100.64.0.8/32","0.0.0.0/0"],"HomeDERP":999,"Online":true},
            {"Key":key_text(9),"AllowedIPs":["100.64.0.9/32","0.0.0.0/0"],"HomeDERP":999,"Online":true},
            {"Key":key_text(10),"AllowedIPs":["100.64.0.10/32"],"HomeDERP":999,"Online":true}
        ]});
        let key = parse_key(&key_text(8)).unwrap();
        let public = u32::from(Ipv4Addr::new(1, 1, 1, 1));
        let dns = u32::from(Ipv4Addr::new(8, 8, 8, 8));
        assert_eq!(
            Tailnet::create(&[7; 32], &map, 999).unwrap().route(public),
            None
        );
        let relay = Tailnet::create_with_exit(&[7; 32], &map, 999, Some(key)).unwrap();
        assert_eq!(relay.exit_peer, Some(0));
        assert_eq!(relay.route_match(public), Some((0, 0)));
        assert_eq!(relay.route_match(dns), Some((0, 0)));
        assert_eq!(
            relay.route_match(u32::from(Ipv4Addr::new(100, 64, 0, 9))),
            Some((1, 32))
        );
        assert_eq!(relay.route(u32::from(Ipv4Addr::new(100, 64, 0, 99))), None);
        assert_eq!(relay.route(u32::from(Ipv4Addr::new(192, 168, 1, 1))), None);
        assert_eq!(relay.route(u32::from(Ipv4Addr::new(127, 0, 0, 1))), None);
        assert!(Tailnet::create_with_exit(
            &[7; 32],
            &map,
            999,
            Some(parse_key(&key_text(10)).unwrap())
        )
        .is_none());
        map["Peers"][0]["Online"] = json!(false);
        assert!(Tailnet::create_with_exit(&[7; 32], &map, 999, Some(key)).is_none());
        map["Peers"][0]["Online"] = json!(true);
        map["Peers"][0]["HomeDERP"] = json!(998);
        assert!(Tailnet::create_with_exit(&[7; 32], &map, 999, Some(key)).is_none());
    }

    #[test]
    fn exit_udp_reply_tuple_is_directional() {
        let mut packet = vec![0; 28];
        packet[0] = 0x45;
        packet[2..4].copy_from_slice(&28u16.to_be_bytes());
        packet[9] = 17;
        packet[12..16].copy_from_slice(&[100, 64, 0, 8]);
        packet[16..20].copy_from_slice(&[8, 8, 8, 8]);
        packet[20..22].copy_from_slice(&49152u16.to_be_bytes());
        packet[22..24].copy_from_slice(&53u16.to_be_bytes());
        packet[24..26].copy_from_slice(&8u16.to_be_bytes());
        let flow = exit_flow(&packet, true).unwrap();
        assert_eq!(flow.remote_port, 53);
        packet[12..16].copy_from_slice(&[8, 8, 8, 8]);
        packet[16..20].copy_from_slice(&[100, 64, 0, 8]);
        packet[20..22].copy_from_slice(&53u16.to_be_bytes());
        packet[22..24].copy_from_slice(&49152u16.to_be_bytes());
        assert_eq!(exit_flow(&packet, false), Some(flow));
        packet[22..24].copy_from_slice(&49153u16.to_be_bytes());
        assert_ne!(exit_flow(&packet, false), Some(flow));
        packet[24..26].copy_from_slice(&99u16.to_be_bytes());
        assert!(exit_flow(&packet, false).is_none());
    }

    #[test]
    fn live_policy_allows_only_exact_outgoing_flows_and_their_replies() {
        let self_ip = 0x6440_0001;
        let remote = 0x6440_0009;
        let filter = PacketPolicy::from_map(&json!({"PacketFilter":[
            {"SrcIPs":["100.64.0.1"],"DstPorts":[{"IP":"100.64.0.9","Ports":{"First":443,"Last":443}}],
                "IPProto":[6,17]}
        ]})).unwrap();
        let mut live = LivePolicy { control: 0, filter, flows: HashMap::new() };
        let tcp = |src: u32, dst: u32, sport: u16, dport: u16, flags: u8| {
            let mut p = vec![0u8;40];
            p[0] = 0x45; p[2..4].copy_from_slice(&40u16.to_be_bytes());
            p[9] = 6;
            p[12..16].copy_from_slice(&src.to_be_bytes());
            p[16..20].copy_from_slice(&dst.to_be_bytes());
            p[20..22].copy_from_slice(&sport.to_be_bytes());
            p[22..24].copy_from_slice(&dport.to_be_bytes());
            p[32] = 0x50; p[33] = flags;
            p
        };
        let syn = tcp(self_ip,remote,49152,443,2);
        let response = tcp(remote,self_ip,443,49152,0x12);
        assert!(live.outbound(self_ip,1,&syn));
        assert!(!live.outbound(self_ip,1,&tcp(self_ip,remote,49152,443,0x10)));
        assert!(!live.outbound(self_ip,1,&tcp(self_ip,remote,49152,444,2)));
        assert!(!live.reply(self_ip,1,&response,0));
        assert!(live.record_sent(1,&syn,0));
        assert!(live.reply(self_ip,1,&response,1));
        assert!(!live.reply(self_ip,2,&response,2));
        assert!(!live.reply(self_ip,1,&tcp(remote,self_ip,443,49153,0x10),2));
        assert!(!live.reply(self_ip,1,&tcp(remote,self_ip,443,49152,2),2));
        assert!(!live.reply(self_ip,1,&response,EXIT_FLOW_IDLE_MS+2));
        live.flows.clear();
        assert!(!live.reply(self_ip,1,&response,1));
    }

    #[cfg(feature = "browser-tailnet")]
    #[test]
    fn live_revocation_drops_queued_packets_and_installed_resolver() {
        let map = json!({"Stale":false,"Node":{"Addresses":["100.64.0.1/32"]},
            "DERPMap":[{"RegionID":999}],"Peers":[{"Key":key_text(9),
            "AllowedIPs":["100.64.0.9/32"],"HomeDERP":999}]});
        let mut relay = Tailnet::create(&[7;32],&map,999).unwrap();
        relay.live = Some(LivePolicy {
            control: 0, filter: PacketPolicy::from_map(&json!({"PacketFilter":[]})).unwrap(),
            flows: HashMap::new(),
        });
        relay.peers[0].queue.push_back(Pending{packet:vec![0;20],since:0,exit:false});
        relay.incoming.push_back((vec![0;20],false));
        relay.ingress.extend_from_slice(&[1,2,3]);
        relay.egress.extend_from_slice(&[4,5,6]);
        let ns = crate::fiber_netns_create_tunnel(0x0a580002,24,1280);
        assert_ne!(ns,0);
        relay.guest = Some((ns,0x0a580002));
        let dns = b"{\"MagicDNS\":true,\"Nameservers\":[\"8.8.8.8\"]}";
        assert_eq!(unsafe { fiber_netns_dns_configure(ns,dns.as_ptr(),dns.len()) },0);
        relay.dns_installed = true;
        relay.ready = true;
        relay.revoke("fixture withdrawal");
        assert!(relay.peers.is_empty());
        assert!(relay.incoming.is_empty());
        assert!(relay.ingress.is_empty());
        assert!(relay.egress.is_empty());
        assert!(!relay.ready);
        assert!(!relay.dns_installed);
        assert_eq!(relay.failed,Some("fixture withdrawal"));
        assert!(crate::with_namespace(ns, |state| { assert!(state.dns.is_none()); 0 }).is_ok());
        assert_eq!(crate::fiber_netns_destroy(ns),0);
    }
}
