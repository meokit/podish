//! Virtual tailnet DNS (MagicDNS) responder for a tunnel namespace.
//!
//! The resolver is packet-level: the guest's UDP query to `100.100.100.100:53`
//! leaves the smoltcp interface like any other packet, and the namespace
//! intercepts it at the tunnel boundary. Local names are answered by injecting a
//! reply into the namespace ingress (so smoltcp delivers it to the guest socket);
//! public names are rewritten to the netmap resolver and follow the normal exit
//! route. No host socket is opened and no extra loop is added: `fiber_netns_poll`
//! drains timers and both tunnel directions are already driven by the owner.
use serde_json::Value;
use std::collections::HashMap;
use std::net::Ipv4Addr;

/// Tailscale's MagicDNS service address.
pub(crate) const MAGIC_IPV4: [u8; 4] = [100, 100, 100, 100];
pub(crate) const DNS_PORT: u16 = 53;
/// Public fallback required by the qualification when the netmap has no resolver.
pub(crate) const FALLBACK_NAMESERVER: Ipv4Addr = Ipv4Addr::new(8, 8, 8, 8);
const MAX_DNS: usize = 1232;
const MAX_FORWARDS: usize = 8;
const UPSTREAM_TIMEOUT_MS: i64 = 2000;
const MAX_ATTEMPTS: u8 = 2;

#[derive(Clone, Debug, PartialEq, Eq)]
pub(crate) enum Lookup {
    Address(u32),
    /// The name belongs to the tailnet but is not in the snapshot.
    NxDomain,
    /// Resolve through the netmap resolver list.
    Forward,
}

#[derive(Clone, Debug)]
pub(crate) struct DnsConfig {
    magic: bool,
    base: String,
    nameservers: Vec<Ipv4Addr>,
    fallback: bool,
    names: HashMap<String, u32>,
}

impl DnsConfig {
    /// Parses the snapshot produced by `tailnet::dns_snapshot`. Missing fields are
    /// empty, not an error: a netmap without `DNSConfig` still yields a
    /// forwarding-only resolver.
    pub(crate) fn parse(bytes: &[u8]) -> Option<Self> {
        if bytes.len() > 1 << 20 {
            return None;
        }
        let json: Value = serde_json::from_slice(bytes).ok()?;
        let dns = if json.get("DNS").is_some() {
            &json["DNS"]
        } else {
            &json
        };
        let base = dns["BaseDomain"]
            .as_str()
            .unwrap_or("")
            .to_ascii_lowercase();
        let base = base.trim_end_matches('.').to_owned();
        let magic =
            dns["MagicDNS"].as_bool().unwrap_or(false) || dns["Proxied"].as_bool().unwrap_or(false);
        let mut nameservers = Vec::new();
        for key in ["Nameservers", "Resolvers", "FallbackResolvers"] {
            for value in dns[key].as_array().into_iter().flatten() {
                if let Some(ip) = value.as_str().and_then(parse_nameserver) {
                    if !nameservers.contains(&ip) {
                        nameservers.push(ip);
                    }
                }
            }
        }
        let mut names = HashMap::new();
        let mut add = |raw: &str, ip: u32| {
            for alias in aliases(raw, &base) {
                names.entry(alias).or_insert(ip);
            }
        };
        for entry in json["Peers"].as_array().into_iter().flatten() {
            let Some(ip) = entry["IPv4"]
                .as_str()
                .and_then(|s| s.parse::<Ipv4Addr>().ok())
            else {
                continue;
            };
            let ip = u32::from_be_bytes(ip.octets());
            for name in entry["Names"].as_array().into_iter().flatten() {
                if let Some(name) = name.as_str() {
                    add(name, ip);
                }
            }
        }
        if let Some(ip) = json["Self"]["IPv4"]
            .as_str()
            .and_then(|s| s.parse::<Ipv4Addr>().ok())
        {
            let ip = u32::from_be_bytes(ip.octets());
            if let Some(name) = json["Self"]["Name"].as_str() {
                add(name, ip);
            }
        }
        Some(Self {
            magic,
            base,
            nameservers,
            fallback: json["Strict"] != true,
            names,
        })
    }

    pub(crate) fn magic_enabled(&self) -> bool {
        self.magic
    }

    fn nameservers(&self) -> impl Iterator<Item = Ipv4Addr> + '_ {
        self.nameservers
            .iter()
            .copied()
            .chain(self.fallback.then_some(FALLBACK_NAMESERVER))
    }

    pub(crate) fn lookup(&self, name: &str) -> Lookup {
        let name = normalize(name);
        if let Some(ip) = self.names.get(&name) {
            return Lookup::Address(*ip);
        }
        if self.magic && self.in_local_zone(&name) {
            Lookup::NxDomain
        } else {
            Lookup::Forward
        }
    }

    fn in_local_zone(&self, name: &str) -> bool {
        !self.base.is_empty() && (name == self.base || name.ends_with(&format!(".{}", self.base)))
    }
}

fn normalize(name: &str) -> String {
    name.trim_end_matches('.').to_ascii_lowercase()
}

/// Every alias a peer may be addressed by: the FQDN from the netmap, its
/// hostname, and the short label in front of the MagicDNS base domain.
fn aliases(raw: &str, base: &str) -> Vec<String> {
    let full = normalize(raw);
    if full.is_empty() || full.len() > 253 {
        return Vec::new();
    }
    let mut out = vec![full.clone()];
    if let Some(label) = full.split('.').next() {
        if !label.is_empty() && label != full {
            out.push(label.to_owned());
        }
    }
    if !base.is_empty() && !full.ends_with(&format!(".{base}")) && !full.contains('.') {
        out.push(format!("{full}.{base}"));
    }
    out
}

/// Accepts plain IPv4 resolvers, optionally with `:port`. DoH/DoT URLs and IPv6
/// resolvers are skipped, matching the IPv4-only data plane.
fn parse_nameserver(raw: &str) -> Option<Ipv4Addr> {
    let raw = raw.trim();
    let host = raw.rsplit_once(':').map_or(raw, |(host, port)| {
        if port.parse::<u16>().is_ok() {
            host
        } else {
            raw
        }
    });
    host.parse::<Ipv4Addr>().ok()
}

struct Question {
    name: String,
    qtype: u16,
    end: usize,
}

fn parse_question(msg: &[u8]) -> Option<Question> {
    if msg.len() < 12 {
        return None;
    }
    let qd = u16::from_be_bytes([msg[4], msg[5]]);
    if qd != 1 {
        return None;
    }
    let mut at = 12;
    let mut labels = Vec::new();
    let mut total = 0usize;
    loop {
        let len = *msg.get(at)? as usize;
        at += 1;
        if len == 0 {
            break;
        }
        if len & 0xc0 != 0 || len > 63 {
            return None;
        }
        total += len + 1;
        if total > 255 {
            return None;
        }
        let label = msg.get(at..at + len)?;
        if label.iter().any(|b| *b < 0x21 || *b > 0x7e) {
            return None;
        }
        labels.push(String::from_utf8_lossy(label).to_ascii_lowercase());
        at += len;
    }
    // QTYPE and QCLASS are two 16-bit fields after the name. Both must be in
    // bounds: a query truncated inside QCLASS previously produced an `end` past
    // the input, so any later copy of query[..end] read outside the packet.
    let qtype = u16::from_be_bytes([*msg.get(at)?, *msg.get(at + 1)?]);
    let _qclass = u16::from_be_bytes([*msg.get(at + 2)?, *msg.get(at + 3)?]);
    let end = at + 4;
    if end > msg.len() {
        return None;
    }
    Some(Question {
        name: labels.join("."),
        qtype,
        end,
    })
}

fn reply_header(query: &[u8], out: &mut [u8], rcode: u8, answers: u16, aa: bool) -> usize {
    if query.len() < 12 || out.len() < 12 {
        let n = out.len().min(12);
        out[..n].fill(0);
        return n;
    }
    let q_end = parse_question(query).map_or(12, |q| q.end);
    out[..12].copy_from_slice(&query[..12]);
    let mut flags = u16::from_be_bytes([query[2], query[3]]);
    flags |= 0x8000; // QR
    flags |= 0x0080; // RA
    flags &= !0x0200; // no TC
    flags &= !0x0400; // no AA unless requested
    if aa {
        flags |= 0x0400;
    }
    flags = (flags & !0x000f) | u16::from(rcode);
    out[2..4].copy_from_slice(&flags.to_be_bytes());
    out[6..8].copy_from_slice(&answers.to_be_bytes());
    out[8..10].copy_from_slice(&0u16.to_be_bytes());
    out[10..12].copy_from_slice(&0u16.to_be_bytes());
    // Clamp to the supplied buffer: callers allocate from the query, but a
    // truncated question must never turn into an out-of-bounds write.
    let end = q_end.min(out.len());
    if end > 12 {
        out[12..end].copy_from_slice(&query[12..end]);
    }
    end
}

fn build_a(query: &[u8], ip: u32, out: &mut [u8]) -> Option<usize> {
    let mut at = reply_header(query, out, 0, 1, true);
    for part in [
        &[0xc0, 0x0c][..],
        &[0, 1, 0, 1][..],
        &30u32.to_be_bytes()[..],
        &[0, 4][..],
        &ip.to_be_bytes()[..],
    ] {
        out.get_mut(at..at + part.len())?.copy_from_slice(part);
        at += part.len();
    }
    Some(at)
}

fn build_rcode(query: &[u8], rcode: u8, out: &mut [u8]) -> usize {
    reply_header(query, out, rcode, 0, false)
}

/// SERVFAIL for a query whose upstream timed out, or `None` for a malformed one.
///
/// The buffer is allocated from the parsed question length, not a fixed 64
/// bytes, and the question must parse end-to-end (name, QTYPE and QCLASS in
/// bounds) before it is echoed. A truncated query never reaches `forwards`; if
/// one is presented anyway, dropping it is deliberate: answering it would
/// fabricate a well-formed reply for a packet the guest did not send intact,
/// and there is no safe length to echo.
fn servfail(query: &[u8]) -> Option<Vec<u8>> {
    let parsed = parse_question(query)?;
    let q_end = parsed.end.min(MAX_DNS);
    let mut out = vec![0u8; q_end.max(12)];
    let at = build_rcode(&query[..q_end], 2, &mut out);
    out.truncate(at);
    Some(out)
}

fn build_truncated(query: &[u8], out: &mut [u8]) -> usize {
    let at = reply_header(query, out, 0, 0, false);
    let flags = u16::from_be_bytes([out[2], out[3]]) | 0x0200;
    out[2..4].copy_from_slice(&flags.to_be_bytes());
    at
}

fn checksum(bytes: &[u8]) -> u16 {
    let mut sum = 0u32;
    for pair in bytes.chunks(2) {
        sum += u16::from_be_bytes([pair[0], *pair.get(1).unwrap_or(&0)]) as u32;
    }
    while sum >> 16 != 0 {
        sum = (sum & 0xffff) + (sum >> 16);
    }
    !(sum as u16)
}

/// Builds one IPv4/UDP packet with software checksums.
fn udp_packet(src: [u8; 4], dst: [u8; 4], sport: u16, dport: u16, payload: &[u8]) -> Vec<u8> {
    let mut p = vec![0u8; 28 + payload.len()];
    p[0] = 0x45;
    let total = p.len() as u16;
    p[2..4].copy_from_slice(&total.to_be_bytes());
    p[8] = 64;
    p[9] = 17;
    p[12..16].copy_from_slice(&src);
    p[16..20].copy_from_slice(&dst);
    let ip = checksum(&p[..20]);
    p[10..12].copy_from_slice(&ip.to_be_bytes());
    p[20..22].copy_from_slice(&sport.to_be_bytes());
    p[22..24].copy_from_slice(&dport.to_be_bytes());
    let len = (payload.len() + 8) as u16;
    p[24..26].copy_from_slice(&len.to_be_bytes());
    p[28..].copy_from_slice(payload);
    let mut pseudo = Vec::with_capacity(12 + payload.len() + 8);
    pseudo.extend_from_slice(&src);
    pseudo.extend_from_slice(&dst);
    pseudo.extend_from_slice(&[0, 17]);
    pseudo.extend_from_slice(&len.to_be_bytes());
    pseudo.extend_from_slice(&p[20..]);
    let c = checksum(&pseudo);
    p[26..28].copy_from_slice(&(if c == 0 { 0xffff } else { c }).to_be_bytes());
    p
}

fn ipv4_udp(p: &[u8]) -> Option<(u32, u32, u16, u16, &[u8])> {
    if p.len() < 28 || p[0] >> 4 != 4 || p[9] != 17 {
        return None;
    }
    let h = (p[0] & 15) as usize * 4;
    if h < 20 || h + 8 > p.len() {
        return None;
    }
    let total = u16::from_be_bytes([p[2], p[3]]) as usize;
    if total != p.len() {
        return None;
    }
    let src = u32::from_be_bytes(p[12..16].try_into().ok()?);
    let dst = u32::from_be_bytes(p[16..20].try_into().ok()?);
    let udp_len = u16::from_be_bytes([p[h + 4], p[h + 5]]) as usize;
    if udp_len < 8 || h + udp_len != p.len() {
        return None;
    }
    Some((
        src,
        dst,
        u16::from_be_bytes([p[h], p[h + 1]]),
        u16::from_be_bytes([p[h + 2], p[h + 3]]),
        &p[h + 8..],
    ))
}

fn rewrite_destination(packet: &mut [u8], dst: [u8; 4], dport: u16) {
    let h = (packet[0] & 15) as usize * 4;
    packet[16..20].copy_from_slice(&dst);
    packet[h + 2..h + 4].copy_from_slice(&dport.to_be_bytes());
    packet[10..12].fill(0);
    let c = checksum(&packet[..h]);
    packet[10..12].copy_from_slice(&c.to_be_bytes());
    packet[h + 6..h + 8].fill(0);
    let mut pseudo = Vec::with_capacity(packet.len() - h + 12);
    pseudo.extend_from_slice(&packet[12..20]);
    pseudo.extend_from_slice(&[0, 17]);
    let len = (packet.len() - h) as u16;
    pseudo.extend_from_slice(&len.to_be_bytes());
    pseudo.extend_from_slice(&packet[h..]);
    let c = checksum(&pseudo);
    packet[h + 6..h + 8].copy_from_slice(&(if c == 0 { 0xffff } else { c }).to_be_bytes());
}

struct Forward {
    client_ip: u32,
    client_port: u16,
    // Current upstream destination; retries rotate through the resolver list.
    nameserver: Ipv4Addr,
    nameserver_index: usize,
    dns_id: u16,
    // Original guest query packet, already addressed to the first resolver.
    packet: Vec<u8>,
    // Offset of the DNS payload inside `packet` (IPv4 IHL + 8), so the timeout
    // path parses the same bytes the ingress path did even with IPv4 options.
    payload_offset: usize,
    sent_ms: i64,
    attempts: u8,
}

pub(crate) enum TxAction {
    /// The packet is not a MagicDNS query or is a forwarding query that must
    /// continue to the exit; send it to the host.
    Pass(Vec<u8>),
    /// Answer locally: inject this reply into the namespace ingress.
    Local(Vec<u8>),
}

pub(crate) struct DnsService {
    config: DnsConfig,
    forwards: Vec<Forward>,
    next_id: u16,
    pub queries: u64,
    pub answered: u64,
    pub nxdomain: u64,
    pub forwarded: u64,
    pub upstream_answers: u64,
    pub timeouts: u64,
    pub truncated: u64,
    pub errors: u64,
}

impl DnsService {
    pub(crate) fn new(config: DnsConfig) -> Self {
        Self {
            config,
            forwards: Vec::new(),
            next_id: 0x4000,
            queries: 0,
            answered: 0,
            nxdomain: 0,
            forwarded: 0,
            upstream_answers: 0,
            timeouts: 0,
            truncated: 0,
            errors: 0,
        }
    }

    /// Intercepts one egress packet. `Pass` carries the (possibly rewritten)
    /// packet for the host; `Local` is a complete reply for namespace ingress.
    pub(crate) fn handle_tx(&mut self, packet: &[u8], now_ms: i64) -> TxAction {
        let Some((src, dst, sport, dport, payload)) = ipv4_udp(packet) else {
            return TxAction::Pass(packet.to_vec());
        };
        if dst != u32::from_be_bytes(MAGIC_IPV4) || dport != DNS_PORT {
            return TxAction::Pass(packet.to_vec());
        }
        self.queries += 1;
        let Some(question) = parse_question(payload) else {
            let mut out = [0u8; 64];
            let at = build_rcode(payload, 1, &mut out); // FORMERR
            self.errors += 1;
            return TxAction::Local(udp_packet(
                MAGIC_IPV4,
                src.to_be_bytes(),
                DNS_PORT,
                sport,
                &out[..at],
            ));
        };
        let mut out = [0u8; MAX_DNS];
        match self.config.lookup(&question.name) {
            Lookup::Address(ip) if question.qtype == 1 => {
                if let Some(at) = build_a(payload, ip, &mut out) {
                    self.answered += 1;
                    return TxAction::Local(udp_packet(
                        MAGIC_IPV4,
                        src.to_be_bytes(),
                        DNS_PORT,
                        sport,
                        &out[..at],
                    ));
                }
                self.errors += 1;
                TxAction::Local(packet.to_vec())
            }
            Lookup::Address(_) => {
                let at = build_rcode(payload, 0, &mut out); // NODATA
                self.answered += 1;
                TxAction::Local(udp_packet(
                    MAGIC_IPV4,
                    src.to_be_bytes(),
                    DNS_PORT,
                    sport,
                    &out[..at],
                ))
            }
            Lookup::NxDomain => {
                let at = build_rcode(payload, 3, &mut out);
                self.nxdomain += 1;
                TxAction::Local(udp_packet(
                    MAGIC_IPV4,
                    src.to_be_bytes(),
                    DNS_PORT,
                    sport,
                    &out[..at],
                ))
            }
            Lookup::Forward => {
                if self.forwards.len() >= MAX_FORWARDS {
                    let at = build_rcode(payload, 2, &mut out); // SERVFAIL
                    self.errors += 1;
                    return TxAction::Local(udp_packet(
                        MAGIC_IPV4,
                        src.to_be_bytes(),
                        DNS_PORT,
                        sport,
                        &out[..at],
                    ));
                }
                let Some(nameserver) = self.config.nameservers().next() else {
                    self.errors += 1;
                    let at = build_rcode(payload, 2, &mut out); // SERVFAIL, never fall back
                    return TxAction::Local(udp_packet(
                        MAGIC_IPV4,
                        src.to_be_bytes(),
                        DNS_PORT,
                        sport,
                        &out[..at],
                    ));
                };
                let mut forwarded = packet.to_vec();
                let payload_offset = payload.as_ptr() as usize - packet.as_ptr() as usize;
                self.forwarded += 1;
                let id = self.next_id;
                self.next_id = self.next_id.wrapping_add(1).max(0x4000);
                let _ = id;
                self.forwards.push(Forward {
                    client_ip: src,
                    client_port: sport,
                    nameserver,
                    nameserver_index: 0,
                    dns_id: u16::from_be_bytes([payload[0], payload[1]]),
                    packet: forwarded.clone(),
                    payload_offset,
                    sent_ms: now_ms,
                    attempts: 1,
                });
                rewrite_destination(&mut forwarded, nameserver.octets(), DNS_PORT);
                TxAction::Pass(forwarded)
            }
        }
    }

    /// Intercepts one ingress packet from the host/exit. A matching upstream
    /// answer is rewritten to `100.100.100.100:53` and returned for ingress;
    /// everything else continues unchanged.
    pub(crate) fn handle_rx(&mut self, packet: &[u8]) -> Option<Vec<u8>> {
        let (src, dst, sport, dport, payload) = ipv4_udp(packet)?;
        if sport != DNS_PORT || payload.len() < 12 {
            return None;
        }
        let nameserver = Ipv4Addr::from(src.to_be_bytes());
        if !self.config.nameservers().any(|n| n == nameserver) {
            return None;
        }
        let id = u16::from_be_bytes([payload[0], payload[1]]);
        let index = self
            .forwards
            .iter()
            .position(|f| f.client_port == dport && f.dns_id == id)?;
        let forward = self.forwards.remove(index);
        self.upstream_answers += 1;
        let mut out = if payload.len() > MAX_DNS {
            self.truncated += 1;
            let mut truncated = [0u8; MAX_DNS];
            let at = build_truncated(payload, &mut truncated);
            truncated[..at].to_vec()
        } else {
            payload.to_vec()
        };
        out[0..2].copy_from_slice(&forward.dns_id.to_be_bytes());
        Some(udp_packet(
            MAGIC_IPV4,
            dst.to_be_bytes(),
            DNS_PORT,
            forward.client_port,
            &out,
        ))
    }

    /// Advances retransmission and timeout state. Returns `(ingress, egress)`
    /// packets; both are bounded by the retry policy and never grow per call.
    pub(crate) fn step(&mut self, now_ms: i64) -> (Vec<Vec<u8>>, Vec<Vec<u8>>) {
        let mut ingress = Vec::new();
        let mut egress = Vec::new();
        let mut index = 0;
        while index < self.forwards.len() {
            if now_ms - self.forwards[index].sent_ms < UPSTREAM_TIMEOUT_MS {
                index += 1;
                continue;
            }
            if self.forwards[index].attempts < MAX_ATTEMPTS {
                let servers: Vec<_> = self.config.nameservers().collect();
                let forward = &mut self.forwards[index];
                forward.attempts += 1;
                forward.sent_ms = now_ms;
                forward.nameserver_index = (forward.nameserver_index + 1) % servers.len();
                forward.nameserver = servers[forward.nameserver_index];
                let mut retry = forward.packet.clone();
                rewrite_destination(&mut retry, forward.nameserver.octets(), DNS_PORT);
                egress.push(retry);
                index += 1;
            } else {
                let forward = self.forwards.remove(index);
                self.timeouts += 1;
                match servfail(&forward.packet[forward.payload_offset..]) {
                    Some(out) => ingress.push(udp_packet(
                        MAGIC_IPV4,
                        forward.client_ip.to_be_bytes(),
                        DNS_PORT,
                        forward.client_port,
                        &out,
                    )),
                    None => self.errors += 1,
                }
            }
        }
        (ingress, egress)
    }

    pub(crate) fn stats(&self) -> Value {
        serde_json::json!({
            "enabled": true,
            "magicDns": self.config.magic_enabled(),
            "baseDomain": self.config.base,
            "nameservers": self.config.nameservers.iter().map(|n| n.to_string()).collect::<Vec<_>>(),
            "names": self.config.names.len(),
            "queries": self.queries,
            "answered": self.answered,
            "nxdomain": self.nxdomain,
            "forwarded": self.forwarded,
            "upstreamAnswers": self.upstream_answers,
            "timeouts": self.timeouts,
            "truncated": self.truncated,
            "errors": self.errors,
            "pending": self.forwards.len(),
        })
    }
}

/// Installs the resolver in a tunnel namespace. No socket is created and no
/// address is added to the interface: interception happens at the tunnel
/// boundary, matching how Tailscale steers its own DNS address.
pub(crate) fn configure(state: &mut crate::NamespaceState, bytes: &[u8]) -> Result<(), i32> {
    let config = DnsConfig::parse(bytes).ok_or(crate::ERR_INVALID_ARG)?;
    state.dns = Some(Box::new(DnsService::new(config)));
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn snapshot() -> Vec<u8> {
        br#"{
            "MagicDNS": true,
            "BaseDomain": "podish.test",
            "Nameservers": ["8.8.8.8", "1.1.1.1:53"],
            "Self": {"Name": "browser.podish.test.", "IPv4": "100.64.0.2"},
            "Peers": [
                {"Names": ["exit.podish.test.", "podish-official-exit"], "IPv4": "100.64.0.21"}
            ]
        }"#
        .to_vec()
    }

    #[test]
    fn servfail_copies_a_long_question_without_panicking() {
        // Five 55-byte labels: the question is far longer than the old fixed
        // 64-byte buffer, and the timeout path must still answer with SERVFAIL.
        let name = [
            "a".repeat(50),
            "b".repeat(50),
            "c".repeat(50),
            "d".repeat(50),
        ]
        .join(".");
        let request = query(0x1234, &name, 1);
        assert!(request.len() > 64, "test query must exceed the old buffer");
        let reply = servfail(&request).expect("valid question");
        assert!(reply.len() > 64);
        assert_eq!(&reply[0..2], &0x1234u16.to_be_bytes());
        assert_eq!(u16::from_be_bytes([reply[2], reply[3]]) & 0x000f, 2);
        assert_eq!(&reply[12..], &request[12..]);
    }

    #[test]
    fn servfail_is_identical_to_a_direct_rcode_reply_for_normal_queries() {
        let request = query(7, "example.com", 1);
        let direct = {
            let mut out = [0u8; MAX_DNS];
            let at = build_rcode(&request, 2, &mut out);
            out[..at].to_vec()
        };
        assert_eq!(servfail(&request).expect("valid question"), direct);
    }

    #[test]
    fn truncated_qclass_is_rejected_without_panicking_or_replying() {
        let full = query(9, "example.com", 1);
        // Drop QCLASS entirely, then keep only its first byte.
        for cut in [2, 1] {
            let truncated = &full[..full.len() - cut];
            assert!(parse_question(truncated).is_none(), "cut={cut}");
            assert!(servfail(truncated).is_none(), "cut={cut}");
        }
    }

    #[test]
    fn question_ending_exactly_at_the_packet_end_is_valid() {
        let exact = query(11, "example.com", 1);
        let parsed = parse_question(&exact).expect("exact question");
        assert_eq!(parsed.end, exact.len());
        let reply = servfail(&exact).expect("exact question replies");
        assert_eq!(reply.len(), exact.len());
    }

    #[test]
    fn ipv4_options_query_times_out_with_servfail_instead_of_an_error() {
        let mut service = DnsService::new(DnsConfig::parse(&snapshot()).unwrap());
        let packet = guest_query_with_options("opt.example", 0x5151);
        // The ingress parser must accept the option-bearing header.
        let TxAction::Pass(_) = service.handle_tx(&packet, 0) else {
            panic!("expected forward with IPv4 options");
        };
        let (_, egress) = service.step(UPSTREAM_TIMEOUT_MS);
        assert_eq!(egress.len(), 1);
        let (ingress, _) = service.step(2 * UPSTREAM_TIMEOUT_MS);
        assert_eq!(1, ingress.len());
        assert_eq!(0, service.errors);
        assert_eq!(1, service.timeouts);
        let (_, _, _, _, payload) = ipv4_udp(&ingress[0]).unwrap();
        assert_eq!(&payload[0..2], &[0x51, 0x51]);
        assert_eq!(payload[3] & 0x0f, 2);
    }

    #[test]
    fn magic_names_resolve_short_and_full() {
        let config = DnsConfig::parse(&snapshot()).unwrap();
        assert_eq!(config.lookup("exit"), Lookup::Address(0x6440_0015));
        assert_eq!(
            config.lookup("EXIT.podish.test."),
            Lookup::Address(0x6440_0015)
        );
        assert_eq!(
            config.lookup("podish-official-exit"),
            Lookup::Address(0x6440_0015)
        );
        assert_eq!(
            config.lookup("browser.podish.test"),
            Lookup::Address(0x6440_0002)
        );
        assert_eq!(config.lookup("browser"), Lookup::Address(0x6440_0002));
        assert_eq!(config.lookup("www.example.com"), Lookup::Forward);
        assert_eq!(config.lookup("missing.podish.test"), Lookup::NxDomain);
        assert_eq!(
            config.nameservers().collect::<Vec<_>>(),
            vec![
                Ipv4Addr::new(8, 8, 8, 8),
                Ipv4Addr::new(1, 1, 1, 1),
                FALLBACK_NAMESERVER,
            ]
        );
    }

    #[test]
    fn empty_or_missing_config_forwards_instead_of_failing() {
        for bytes in [
            br#"{}"#.as_slice(),
            br#"{"DNS":{"Present":false}}"#.as_slice(),
            b"null",
        ] {
            let config = DnsConfig::parse(bytes).unwrap();
            assert!(!config.magic_enabled());
            assert_eq!(config.lookup("anything.example.com"), Lookup::Forward);
            assert_eq!(
                config.nameservers().collect::<Vec<_>>(),
                vec![FALLBACK_NAMESERVER]
            );
        }
        assert!(DnsConfig::parse(b"not json").is_none());
    }

    #[test]
    fn strict_resolver_never_adds_public_fallback() {
        let no_resolvers = DnsConfig::parse(br#"{"Strict":true,"MagicDNS":true}"#).unwrap();
        assert_eq!(no_resolvers.nameservers().count(),0);
        let explicit = DnsConfig::parse(br#"{"Strict":true,"Nameservers":["1.1.1.1"]}"#).unwrap();
        assert_eq!(explicit.nameservers().collect::<Vec<_>>(), vec![Ipv4Addr::new(1,1,1,1)]);
    }

    fn query(id: u16, name: &str, qtype: u16) -> Vec<u8> {
        let mut q = vec![
            (id >> 8) as u8,
            id as u8,
            0x01,
            0x00,
            0,
            1,
            0,
            0,
            0,
            0,
            0,
            0,
        ];
        for label in name.split('.') {
            q.push(label.len() as u8);
            q.extend_from_slice(label.as_bytes());
        }
        q.push(0);
        q.extend_from_slice(&qtype.to_be_bytes());
        q.extend_from_slice(&[0, 1]);
        q
    }

    fn guest_query_with_options(name: &str, id: u16) -> Vec<u8> {
        let base = udp_packet(
            [10, 88, 0, 2],
            MAGIC_IPV4,
            40000,
            DNS_PORT,
            &query(id, name, 1),
        );
        // IHL=6 with four NOP option bytes. The UDP pseudo-header (addresses,
        // protocol, length) is unchanged, so its checksum stays valid; only the
        // IPv4 total length and header checksum need updating.
        let mut packet = Vec::with_capacity(base.len() + 4);
        packet.extend_from_slice(&base[..20]);
        packet.extend_from_slice(&[1, 1, 1, 1]);
        packet.extend_from_slice(&base[20..]);
        packet[0] = 0x46;
        let total = packet.len() as u16;
        packet[2..4].copy_from_slice(&total.to_be_bytes());
        packet[10..12].fill(0);
        let header = checksum(&packet[..24]);
        packet[10..12].copy_from_slice(&header.to_be_bytes());
        packet
    }

    fn guest_query(name: &str, id: u16) -> Vec<u8> {
        udp_packet(
            [10, 88, 0, 2],
            MAGIC_IPV4,
            40000,
            DNS_PORT,
            &query(id, name, 1),
        )
    }

    fn recv_guest(ns: u64, socket: u64) -> Option<(Vec<u8>, u32, u16)> {
        let mut buf = [0u8; 1500];
        let mut read = 0;
        let mut remote = 0;
        let mut port = 0;
        let rc = crate::fiber_udp_socket_recv_from(
            ns,
            socket,
            buf.as_mut_ptr(),
            buf.len(),
            &mut read,
            &mut remote,
            &mut port,
        );
        (rc == 0).then(|| (buf[..read].to_vec(), remote, port))
    }

    #[cfg(feature = "browser-tailnet")]
    #[test]
    fn namespace_delivers_magic_answers_to_the_guest_socket() {
        let cfg = snapshot();
        let ns = crate::fiber_netns_create_tunnel(0x0a580002, 24, 1280);
        assert_ne!(ns, 0);
        assert_eq!(
            crate::fiber_netns_tunnel_set_default_gateway(ns, 0x0a580001),
            0
        );
        assert_eq!(
            unsafe { crate::fiber_netns_dns_configure(ns, cfg.as_ptr(), cfg.len()) },
            0
        );
        let socket = crate::fiber_udp_socket_create_sized(ns, 4096, 4096);
        assert_ne!(socket, 0);
        assert_eq!(crate::fiber_udp_socket_bind(ns, socket, 0), 0);
        let dns_query = query(0x1234, "exit.podish.test", 1);
        let mut written = 0;
        assert_eq!(
            unsafe {
                crate::fiber_udp_socket_send_to(
                    ns,
                    socket,
                    u32::from_be_bytes(MAGIC_IPV4),
                    DNS_PORT,
                    dns_query.as_ptr(),
                    dns_query.len(),
                    &mut written,
                )
            },
            0
        );
        // Egress is intercepted at the tunnel boundary, not by a socket.
        crate::fiber_netns_poll(ns, 10, std::ptr::null_mut());
        let mut out = [0u8; 1280];
        let mut len = 0;
        let rc = unsafe { crate::fiber_netns_tunnel_tx(ns, out.as_mut_ptr(), out.len(), &mut len) };
        assert_eq!(rc, 0, "local answer must not leave the namespace");
        crate::fiber_netns_poll(ns, 11, std::ptr::null_mut());
        let (reply, remote, port) = recv_guest(ns, socket).expect("guest answer");
        assert_eq!((remote, port), (u32::from_be_bytes(MAGIC_IPV4), DNS_PORT));
        assert_eq!(&reply[0..2], &[0x12, 0x34]);
        assert_eq!(u16::from_be_bytes([reply[6], reply[7]]), 1);
        assert_eq!(&reply[reply.len() - 4..], &[100, 64, 0, 21]);

        let mut stats = [0u8; 512];
        let mut n = 0;
        assert_eq!(
            unsafe { crate::fiber_netns_dns_stats(ns, stats.as_mut_ptr(), stats.len(), &mut n) },
            0
        );
        let stats: Value = serde_json::from_slice(&stats[..n]).unwrap();
        assert_eq!(stats["answered"], 1);
        assert_eq!(stats["queries"], 1);
        assert_eq!(crate::fiber_socket_close(ns, socket), 0);
        assert_eq!(crate::fiber_netns_destroy(ns), 0);
    }

    #[cfg(feature = "browser-tailnet")]
    #[test]
    fn namespace_forwards_and_rewrites_the_upstream_answer() {
        let cfg = snapshot();
        let ns = crate::fiber_netns_create_tunnel(0x0a580002, 24, 1280);
        assert_ne!(ns, 0);
        assert_eq!(
            crate::fiber_netns_tunnel_set_default_gateway(ns, 0x0a580001),
            0
        );
        assert_eq!(
            unsafe { crate::fiber_netns_dns_configure(ns, cfg.as_ptr(), cfg.len()) },
            0
        );
        let socket = crate::fiber_udp_socket_create_sized(ns, 4096, 4096);
        assert_eq!(crate::fiber_udp_socket_bind(ns, socket, 0), 0);
        let dns_query = query(0x2222, "example.com", 1);
        let mut written = 0;
        assert_eq!(
            unsafe {
                crate::fiber_udp_socket_send_to(
                    ns,
                    socket,
                    u32::from_be_bytes(MAGIC_IPV4),
                    DNS_PORT,
                    dns_query.as_ptr(),
                    dns_query.len(),
                    &mut written,
                )
            },
            0
        );
        let mut local_ip = 0;
        let mut local_port = 0;
        assert_eq!(
            crate::fiber_udp_socket_get_local_endpoint(ns, socket, &mut local_ip, &mut local_port),
            0
        );
        crate::fiber_netns_poll(ns, 100, std::ptr::null_mut());
        let mut out = [0u8; 1280];
        let mut len = 0;
        assert_eq!(
            unsafe { crate::fiber_netns_tunnel_tx(ns, out.as_mut_ptr(), out.len(), &mut len) },
            1
        );
        let (src, dst, sport, dport, payload) = ipv4_udp(&out[..len]).unwrap();
        assert_eq!(
            (src, dst, sport, dport),
            (0x0a58_0002, 0x0808_0808, local_port, 53)
        );
        assert_eq!(&payload[0..2], &[0x22, 0x22]);

        let mut answer = query(0x2222, "example.com", 1);
        answer[2] = 0x81;
        answer[3] = 0x80;
        answer[6..8].copy_from_slice(&1u16.to_be_bytes());
        answer.extend_from_slice(&[0xc0, 0x0c, 0, 1, 0, 1, 0, 0, 0, 30, 0, 4, 93, 184, 216, 34]);
        let upstream = udp_packet([8, 8, 8, 8], [10, 88, 0, 2], 53, local_port, &answer);
        assert_eq!(
            unsafe { crate::fiber_netns_tunnel_rx(ns, upstream.as_ptr(), upstream.len()) },
            0
        );
        crate::fiber_netns_poll(ns, 101, std::ptr::null_mut());
        let (reply, remote, port) = recv_guest(ns, socket).expect("relayed answer");
        assert_eq!((remote, port), (u32::from_be_bytes(MAGIC_IPV4), DNS_PORT));
        assert_eq!(&reply[0..2], &[0x22, 0x22]);
        assert_eq!(&reply[reply.len() - 4..], &[93, 184, 216, 34]);
        assert_eq!(crate::fiber_socket_close(ns, socket), 0);
        assert_eq!(crate::fiber_netns_destroy(ns), 0);
    }

    #[cfg(not(feature = "browser-tailnet"))]
    #[test]
    fn release_build_rejects_tailnet_dns_entry_points() {
        let cfg = snapshot();
        let ns = crate::fiber_netns_create_tunnel(0x0a580002, 24, 1280);
        assert_ne!(ns, 0);
        assert_eq!(
            unsafe { crate::fiber_netns_dns_configure(ns, cfg.as_ptr(), cfg.len()) },
            crate::ERR_NOT_SUPPORTED
        );
        let mut out = [0u8; 8];
        let mut written = 0;
        assert_eq!(
            unsafe { crate::fiber_netns_dns_stats(ns, out.as_mut_ptr(), out.len(), &mut written) },
            crate::ERR_NOT_SUPPORTED
        );
        assert_eq!(
            unsafe {
                crate::tailnet::fiber_tailnet_dns_copy(1, out.as_mut_ptr(), out.len(), &mut written)
            },
            crate::ERR_NOT_SUPPORTED
        );
        assert_eq!(crate::fiber_netns_destroy(ns), 0);
    }

    #[test]
    fn answers_a_nxdomain_and_nodata_locally() {
        let mut service = DnsService::new(DnsConfig::parse(&snapshot()).unwrap());
        let TxAction::Local(reply) = service.handle_tx(&guest_query("exit.podish.test", 0x1234), 1)
        else {
            panic!("expected local answer");
        };
        let (src, dst, sport, dport, payload) = ipv4_udp(&reply).unwrap();
        assert_eq!(
            (src, sport, dport),
            (u32::from_be_bytes(MAGIC_IPV4), 53, 40000)
        );
        assert_eq!(dst, 0x0a58_0002);
        assert_eq!(&payload[0..2], &[0x12, 0x34]);
        assert_eq!(u16::from_be_bytes([payload[6], payload[7]]), 1);
        assert_eq!(&payload[payload.len() - 4..], &[100, 64, 0, 21]);

        let TxAction::Local(reply) = service.handle_tx(&guest_query("missing.podish.test", 7), 2)
        else {
            panic!("expected nxdomain");
        };
        let (_, _, _, _, payload) = ipv4_udp(&reply).unwrap();
        assert_eq!(payload[3] & 0x0f, 3);

        // AAAA for a known name is NODATA, not NXDOMAIN.
        let aaaa = udp_packet(
            [10, 88, 0, 2],
            MAGIC_IPV4,
            40001,
            DNS_PORT,
            &query(9, "exit.podish.test", 28),
        );
        let TxAction::Local(reply) = service.handle_tx(&aaaa, 3) else {
            panic!("expected nodata");
        };
        let (_, _, _, _, payload) = ipv4_udp(&reply).unwrap();
        assert_eq!(payload[3] & 0x0f, 0);
        assert_eq!(u16::from_be_bytes([payload[6], payload[7]]), 0);
    }

    #[test]
    fn forwards_rewrites_and_truncates() {
        let mut service = DnsService::new(DnsConfig::parse(&snapshot()).unwrap());
        let TxAction::Pass(forwarded) = service.handle_tx(&guest_query("example.com", 0x2222), 100)
        else {
            panic!("expected forward");
        };
        let (src, dst, sport, dport, payload) = ipv4_udp(&forwarded).unwrap();
        assert_eq!(
            (src, dst, sport, dport),
            (0x0a58_0002, 0x0808_0808, 40000, 53)
        );
        assert_eq!(&payload[0..2], &[0x22, 0x22]);

        let mut answer = query(0x2222, "example.com", 1);
        answer[2] = 0x81;
        answer[3] = 0x80;
        answer[6..8].copy_from_slice(&1u16.to_be_bytes());
        answer.extend_from_slice(&[0xc0, 0x0c, 0, 1, 0, 1, 0, 0, 0, 30, 0, 4, 93, 184, 216, 34]);
        let upstream = udp_packet([8, 8, 8, 8], [10, 88, 0, 2], 53, 40000, &answer);
        let reply = service.handle_rx(&upstream).expect("relayed answer");
        let (src, dst, sport, dport, payload) = ipv4_udp(&reply).unwrap();
        assert_eq!(
            (src, sport, dport),
            (u32::from_be_bytes(MAGIC_IPV4), 53, 40000)
        );
        assert_eq!(dst, 0x0a58_0002);
        assert_eq!(&payload[payload.len() - 4..], &[93, 184, 216, 34]);

        // No answer: one retry, then SERVFAIL.
        let TxAction::Pass(_) = service.handle_tx(&guest_query("slow.example", 0x3333), 1000)
        else {
            panic!("expected forward");
        };
        let (_, egress) = service.step(1000 + UPSTREAM_TIMEOUT_MS);
        assert_eq!(egress.len(), 1);
        let (_, _, _, _, payload) = ipv4_udp(&egress[0]).unwrap();
        assert_eq!(&payload[0..2], &[0x33, 0x33]);
        let (ingress, _) = service.step(1000 + 2 * UPSTREAM_TIMEOUT_MS);
        assert_eq!(ingress.len(), 1);
        let (_, _, _, _, payload) = ipv4_udp(&ingress[0]).unwrap();
        assert_eq!(payload[3] & 0x0f, 2);

        // Oversized upstream answers are truncated, not dropped.
        let TxAction::Pass(_) = service.handle_tx(&guest_query("big.example", 0x4444), 10_000)
        else {
            panic!("expected forward");
        };
        let mut big = query(0x4444, "big.example", 1);
        big[2] = 0x81;
        big[3] = 0x80;
        big[6..8].copy_from_slice(&1u16.to_be_bytes());
        big.extend_from_slice(&[0xc0, 0x0c, 0, 16, 0, 1, 0, 0, 0, 30, 0x04, 0xb0]);
        big.extend_from_slice(&[1u8; 1200]);
        let upstream = udp_packet([8, 8, 8, 8], [10, 88, 0, 2], 53, 40000, &big);
        let reply = service.handle_rx(&upstream).expect("truncated answer");
        let (_, _, _, _, payload) = ipv4_udp(&reply).unwrap();
        assert_eq!(payload[2] & 0x02, 0x02, "TC bit");
        assert_eq!(u16::from_be_bytes([payload[6], payload[7]]), 0);
        assert!(payload.len() < 100);
    }
}
