//! Explicit, caller-driven control session; no sockets, routes, or guest attachment.
use super::{h2::H2Client, noise::NoiseClient, *};
use crate::acl::PacketPolicy;
use serde_json::{json, Value};
use std::{
    collections::{HashMap, VecDeque},
    net::Ipv4Addr,
    sync::{
        atomic::{AtomicUsize, Ordering},
        Mutex, OnceLock,
    },
    time::{Duration, Instant},
};
use zeroize::Zeroize;

const CONNECTING: i32 = 1;
const AUTH_NEEDED: i32 = 2;
const REGISTERED: i32 = 3;
const NETMAP: i32 = 4;
const UNAUTHORIZED: i32 = 5;
const PROTOCOL_ERROR: i32 = 6;
const DISCONNECTED: i32 = 7;
const MAP_CHANGED: i32 = 8;
const MAX_MAP: usize = 8 << 20;
const IO_CAP: usize = 1 << 20;
// A live relay must not outlive authenticated control-stream liveness. The
// owner worker pumps the control channel before sending any relay packets.
const MAP_LEASE: Duration = Duration::from_secs(120);

#[derive(PartialEq)]
enum Phase {
    Handshake,
    Settings,
    Register,
    AwaitingAuthorization,
    Map,
    Ready,
    Ended,
}

struct Session {
    identity: Zeroizing<[u8; 64]>,
    node: [u8; 32],
    disco: [u8; 32],
    auth: Zeroizing<String>,
    // A fresh interactive registration is tab-scoped. Fixture auth-key and
    // explicitly imported identities keep their existing persistent semantics.
    ephemeral: bool,
    hostname: String,
    noise: NoiseClient,
    init: Vec<u8>,
    h2: H2Client,
    phase: Phase,
    events: VecDeque<i32>,
    output: Vec<u8>,
    map: Vec<u8>,
    dns: Vec<u8>,
    map_dirty: bool,
    live_map: Option<(Value, PacketPolicy)>,
    last_map_frame: Option<Instant>,
    error: String,
    auth_url: Zeroizing<String>,
}
impl Session {
    fn create(
        identity: Option<&[u8]>,
        control: &[u8; 32],
        auth: &str,
        authority: &str,
        hostname: &str,
    ) -> Result<Self> {
        if authority.is_empty()
            || authority.len() > 255
            || !authority.bytes().all(|b| b.is_ascii_graphic())
            || hostname.is_empty()
            || hostname.len() > 253
            || auth.len() > 4096
        {
            return Err("invalid configuration".into());
        }
        let mut keys = Zeroizing::new([0u8; 64]);
        if let Some(i) = identity {
            if i.len() != 64 || i[..32] == [0; 32] || i[32..] == [0; 32] {
                return Err("invalid identity".into());
            }
            keys.copy_from_slice(i);
        } else {
            getrandom::getrandom(&mut *keys).map_err(|_| "entropy unavailable")?;
        }
        let machine: &[u8; 32] = keys[..32].try_into().unwrap();
        let node = public_from_private(keys[32..].try_into().unwrap());
        let disco = public_from_private(&*fresh_key()?);
        let (noise, init) = NoiseClient::start(machine, control)?;
        Ok(Self {
            identity: keys,
            node,
            disco,
            auth: Zeroizing::new(auth.to_owned()),
            ephemeral: identity.is_none() && auth.is_empty(),
            hostname: hostname.to_owned(),
            noise,
            init,
            h2: H2Client::with_authority(authority),
            phase: Phase::Handshake,
            events: VecDeque::from([CONNECTING]),
            output: vec![],
            map: vec![],
            dns: serde_json::to_vec(&empty_dns()).unwrap(),
            map_dirty: false,
            live_map: None,
            last_map_frame: None,
            error: String::new(),
            auth_url: Zeroizing::new(String::new()),
        })
    }
    fn finish(&mut self, event: i32, reason: &str) {
        self.phase = Phase::Ended;
        self.auth.zeroize();
        self.auth_url.zeroize();
        self.h2.clear_response_body();
        self.live_map = None;
        self.last_map_frame = None;
        self.output.clear();
        self.error = reason.to_owned();
        self.events.push_back(event);
    }
    fn register(&mut self, followup: bool) -> Result<()> {
        let mut request = json!({"Version":131,"NodeKey":key_text("nodekey",&self.node),
            "Hostinfo":{"Hostname":self.hostname,"OS":"js","IPNVersion":"1.92.5"}});
        if self.ephemeral {
            request["Ephemeral"] = json!(true);
        }
        if followup {
            // The URL is returned by the authenticated coordination server, not
            // supplied by the UI. Followup is a register long poll, not an HTTP
            // request to that URL. It must use the SAME machine and node keys.
            request["Followup"] = json!(self.auth_url.as_str());
        } else if !self.auth.is_empty() {
            request["Auth"] = json!({"AuthKey":self.auth.as_str()});
        }
        let bytes =
            Zeroizing::new(serde_json::to_vec(&request).map_err(|_| "register serialization")?);
        self.auth.zeroize();
        self.h2.request_with_node(
            "/machine/register",
            &bytes,
            Some(&key_text("nodekey", &self.node)),
        )?;
        self.phase = Phase::Register;
        Ok(())
    }
    fn continue_authorization(&mut self) -> i32 {
        // Explicit caller action rather than an unbounded automatic retry loop
        // if the coordination server returns another authorization URL.
        if self.phase != Phase::AwaitingAuthorization || self.auth_url.is_empty() {
            return -1;
        }
        if let Err(e) = self.register(true).and_then(|_| self.flush()) {
            self.finish(PROTOCOL_ERROR, &e);
            return -2;
        }
        self.auth_url.zeroize();
        self.error.clear();
        0
    }
    fn flush(&mut self) -> Result<()> {
        let plain = Zeroizing::new(self.h2.take_output());
        if !plain.is_empty() {
            let wire = self.noise.encode(&plain)?;
            if wire.len() > IO_CAP - self.output.len() {
                return Err("control egress cap".into());
            }
            self.output.extend(wire);
        }
        Ok(())
    }
    fn step(&mut self, transport: i32, input: &[u8]) {
        if self.phase == Phase::Ended {
            return;
        }
        if transport >= 2 || transport < 0 {
            self.finish(DISCONNECTED, "transport closed");
            return;
        }
        if transport == 0 {
            return;
        }
        if let Err(e) = self.advance(input) {
            self.finish(PROTOCOL_ERROR, &e);
        }
    }
    fn advance(&mut self, input: &[u8]) -> Result<()> {
        let plain = Zeroizing::new(self.noise.receive(input)?);
        if self.phase == Phase::Handshake {
            if !self.noise.ready() {
                return Ok(());
            }
            self.phase = Phase::Settings;
        }
        self.h2.feed(&plain)?;
        if self.phase == Phase::Settings && self.h2.settings_received() {
            self.register(false)?;
        }
        if self.phase == Phase::Register && self.h2.response().is_some_and(|r| r.ended) {
            let r = self.h2.response().unwrap();
            if r.status != 200 {
                return Err(format!("register HTTP {}", r.status));
            }
            let data = serde_json::from_slice::<Value>(&r.body);
            // RegisterResponse may contain an authorization URL. Only the
            // pending session retains it; don't keep another copy in H2.
            self.h2.clear_response_body();
            let data = data.map_err(|_| "register response JSON")?;
            let authorized = data["MachineAuthorized"]
                .as_bool()
                .ok_or("MachineAuthorized missing")?;
            let error = optional_string(&data, "Error")?;
            let url = optional_string(&data, "AuthURL")?;
            if !error.is_empty() {
                self.finish(
                    UNAUTHORIZED,
                    if error == "invalid pre auth key" {
                        "invalid pre auth key"
                    } else {
                        "registration unauthorized"
                    },
                );
                return Ok(());
            }
            if data["NodeKeyExpired"] == true {
                self.finish(UNAUTHORIZED, "node key expired; sign in again");
                return Ok(());
            }
            if !matches!(&data["NodeKeySignature"], Value::Null) && data["NodeKeySignature"] != "" {
                self.finish(UNAUTHORIZED, "network lock registration is not supported");
                return Ok(());
            }
            // AuthURL means pending even when MachineAuthorized is already
            // true. Never expose a netmap until both conditions are satisfied.
            if !url.is_empty() {
                if url.len() > 4096
                    || !url.starts_with("https://")
                    || !url.bytes().all(|b| b.is_ascii_graphic())
                {
                    return Err("invalid AuthURL".into());
                }
                self.auth_url.zeroize();
                *self.auth_url = url.to_owned();
                self.phase = Phase::AwaitingAuthorization;
                self.error = "interactive authorization required".into();
                self.events.push_back(AUTH_NEEDED);
                return self.flush();
            }
            if !authorized {
                self.finish(
                    UNAUTHORIZED,
                    "registration unauthorized or awaiting device approval",
                );
                return Ok(());
            }
            self.auth_url.zeroize();
            self.error.clear();
            self.events.push_back(REGISTERED);
            // Headscale sends the initial full map on a streaming request.
            // Later deltas only invalidate the snapshot until a fresh session.
            let body = json!({"Version":131,"NodeKey":key_text("nodekey",&self.node),
                "DiscoKey":key_text("discokey",&self.disco),"Stream":true,
                "Hostinfo":{"Hostname":self.hostname,"OS":"js","IPNVersion":"1.92.5"}});
            self.h2.request_with_node(
                "/machine/map",
                &serde_json::to_vec(&body).map_err(|_| "map serialization")?,
                Some(&key_text("nodekey", &self.node)),
            )?;
            self.phase = Phase::Map;
        }
        if matches!(self.phase, Phase::Map | Phase::Ready) {
            loop {
                let r = self.h2.response().unwrap();
                if r.status != 0 && r.status != 200 {
                    return Err(format!("map HTTP {}", r.status));
                }
                if r.body.len() < 4 {
                    if r.ended {
                        return Err("map stream ended".into());
                    }
                    break;
                }
                let len = u32::from_le_bytes(r.body[..4].try_into().unwrap()) as usize;
                if len == 0 || len > MAX_MAP - 4 {
                    return Err("map length".into());
                }
                if r.body.len() < 4 + len {
                    if r.ended {
                        return Err("truncated map response".into());
                    }
                    break;
                }
                let data: Value =
                    serde_json::from_slice(&r.body[4..4 + len]).map_err(|_| "map JSON")?;
                self.h2.consume_response_bytes(4 + len);
                if self.phase == Phase::Map {
                    let (map, dns) = summarize_map(&data, &self.node, len)?;
                    self.live_map = strict_initial_map(&data, &map).ok();
                    self.last_map_frame = Some(Instant::now());
                    self.map = map;
                    self.dns = dns;
                    self.phase = Phase::Ready;
                    self.events.push_back(NETMAP);
                } else if safe_keepalive(&data) && !self.map_dirty {
                    self.last_map_frame = Some(Instant::now());
                } else if !self.map_dirty {
                    // Later deltas are not folded into the initial snapshot.
                    // Expose invalidation, not an apparently fresh stale map.
                    self.map_dirty = true;
                    self.live_map = None;
                    self.last_map_frame = None;
                    let mut summary: Value =
                        serde_json::from_slice(&self.map).map_err(|_| "map summary")?;
                    summary["Stale"] = json!(true);
                    self.map = serde_json::to_vec(&summary).map_err(|_| "map summary")?;
                    self.error = "netmap changed; reconnect for fresh snapshot".into();
                    self.events.push_back(MAP_CHANGED);
                }
            }
        }
        self.flush()
    }
    fn public(&self) -> [u8; 64] {
        let mut out = [0; 64];
        out[..32].copy_from_slice(&public_from_private(
            self.identity[..32].try_into().unwrap(),
        ));
        out[32..].copy_from_slice(&self.node);
        out
    }
}

// Even an authenticated map must have supported semantics before it can be
// used for the strict live path. This deliberately leaves the existing
// snapshot-only fixture path separate.
fn safe_keepalive(data: &Value) -> bool {
    data["KeepAlive"] == true
        && data.as_object().is_some_and(|o| {
            o.keys()
                .all(|k| matches!(k.as_str(), "KeepAlive" | "ControlTime"))
        })
}

fn no_expiry(value: &Value) -> bool {
    value.is_null() || value.as_str().is_some_and(|s| s == "0001-01-01T00:00:00Z")
}

fn no_text(value: &Value) -> bool {
    value.is_null() || value.as_str() == Some("")
}
fn false_or_absent(value: &Value) -> bool {
    value.is_null() || value == false
}

fn strict_node(node: &Value) -> bool {
    node["MachineAuthorized"] == true
        && false_or_absent(&node["Expired"])
        && no_expiry(&node["KeyExpiry"])
        && false_or_absent(&node["UnsignedPeerAPIOnly"])
        && false_or_absent(&node["IsWireGuardOnly"])
        && node["SelfNodeV4MasqAddrForThisPeer"].is_null()
        && node["SelfNodeV6MasqAddrForThisPeer"].is_null()
        && no_text(&node["KeySignature"])
        && no_text(&node["DataPlaneAuditLogID"])
}

fn direct_ipv4(s: &str) -> Option<u32> {
    let (ip, bits) = s.split_once('/')?;
    if bits != "32" {
        return None;
    }
    ip.parse::<Ipv4Addr>().ok().map(u32::from)
}

fn simple_dns_config(dns: &Value) -> bool {
    if dns.is_null() {
        return true;
    }
    let Some(obj) = dns.as_object() else {
        return false;
    };
    // Reject DNS proxy/policy semantics we cannot honor (split routes, record
    // overlays, exit-filtered domains, bootstrap resolvers and DoH URLs).
    if !obj.keys().all(|k| {
        matches!(
            k.as_str(),
            "Resolvers"
                | "Nameservers"
                | "Domains"
                | "Proxied"
                | "Routes"
                | "FallbackResolvers"
                | "ExtraRecords"
                | "CertDomains"
                | "ExitNodeFilteredSet"
                | "TempCorpIssue13969"
        )
    }) {
        return false;
    }
    for field in ["FallbackResolvers", "ExtraRecords", "ExitNodeFilteredSet"] {
        if !dns[field].is_null() && !dns[field].as_array().is_some_and(Vec::is_empty) {
            return false;
        }
    }
    if !dns["Routes"].is_null()
        && !dns["Routes"]
            .as_object()
            .is_some_and(serde_json::Map::is_empty)
    {
        return false;
    }
    if !no_text(&dns["TempCorpIssue13969"]) {
        return false;
    }
    for field in ["Resolvers", "Nameservers"] {
        if dns[field].is_null() {
            continue;
        }
        let Some(values) = dns[field].as_array() else {
            return false;
        };
        if values.len() > 3 {
            return false;
        }
        for value in values {
            let address = if field == "Resolvers" {
                let Some(o) = value.as_object() else {
                    return false;
                };
                if !o.keys().all(|k| k == "Addr") {
                    return false;
                }
                value["Addr"].as_str()
            } else {
                value.as_str()
            };
            if address.is_none_or(|addr| {
                addr.strip_suffix(":53")
                    .unwrap_or(addr)
                    .parse::<Ipv4Addr>()
                    .is_err()
            }) {
                return false;
            }
        }
    }
    true
}

fn strict_initial_map(raw: &Value, summary: &[u8]) -> Result<(Value, PacketPolicy)> {
    // Subset: no finite node expiry (until control-clock expiry is supported),
    // Tailnet Lock, per-node audit logging, or special address masquerading.
    if !strict_node(&raw["Node"])
        || !raw["TKAInfo"].is_null()
        || !no_text(&raw["DomainDataPlaneAuditLogID"])
        || !simple_dns_config(&raw["DNSConfig"])
    {
        return Err("unsupported live netmap policy".into());
    }
    let policy = PacketPolicy::from_map(raw)?;
    let mut map: Value = serde_json::from_slice(summary).map_err(|_| "map summary")?;
    let mut own_ips = map["Node"]["Addresses"]
        .as_array()
        .ok_or("self addresses")?
        .iter()
        .filter_map(|v| direct_ipv4(v.as_str()?));
    let own_ip = own_ips.next().ok_or("missing IPv4 identity")?;
    if own_ips.next().is_some() || !policy.usable_for(own_ip) {
        return Err("no supported outbound policy".into());
    }
    let raw_peers = raw["Peers"].as_array().ok_or("missing peer list")?;
    let summary_peers = map["Peers"]
        .as_array_mut()
        .ok_or("missing summary peer list")?;
    if raw_peers.len() != summary_peers.len() {
        return Err("peer list mismatch".into());
    }
    let mut peers = Vec::new();
    for (p, original) in summary_peers.iter().zip(raw_peers) {
        if !strict_node(original) {
            continue;
        }
        let Some(addresses) = p["Addresses"].as_array() else {
            continue;
        };
        let direct: Vec<_> = addresses
            .iter()
            .filter_map(|v| direct_ipv4(v.as_str()?))
            .collect();
        let Some(allowed) = p["AllowedIPs"].as_array() else {
            continue;
        };
        // No subnet route admission. Keep just the peer's own explicitly
        // authorized /32(s), plus the explicit, online IPv4 exit candidate.
        let allowed: Vec<_> = allowed
            .iter()
            .filter(|v| {
                v.as_str().is_some_and(|s| {
                    (s == "0.0.0.0/0" && p["Online"] == true)
                        || direct_ipv4(s).is_some_and(|ip| direct.contains(&ip))
                })
            })
            .cloned()
            .collect();
        if allowed.is_empty() {
            continue;
        }
        let mut peer = p.clone();
        peer["AllowedIPs"] = json!(allowed);
        peers.push(peer);
    }
    if peers.is_empty() {
        return Err("no supported authorized peers".into());
    }
    *summary_peers = peers;
    Ok((map, policy))
}

fn optional_string<'a>(data: &'a Value, field: &str) -> Result<&'a str> {
    match &data[field] {
        Value::Null => Ok(""),
        Value::String(s) => Ok(s.as_str()),
        _ => Err(format!("invalid {field}")),
    }
}

/// A netmap without `DNSConfig` still has a defined answer: forwarding-only with no
/// MagicDNS. The shape is stable so callers never branch on a missing key.
fn empty_dns() -> Value {
    json!({"Present":false,"MagicDNS":false,"BaseDomain":"","Domains":[],"Nameservers":[],
        "Resolvers":[],"FallbackResolvers":[],"Routes":{},"ExtraRecords":[],
        "CertDomains":[],"ExitNodeFilteredSet":[],"Proxied":false})
}

fn resolver_addrs(raw: &Value) -> Vec<String> {
    raw.as_array()
        .into_iter()
        .flatten()
        .filter_map(|v| v.as_str().or_else(|| v["Addr"].as_str()).map(str::to_owned))
        .collect()
}

/// Normalizes `tailcfg.DNSConfig` (Headscale/Tailscale `MapResponse`) into the fields
/// this client consumes. Unknown fields are ignored; an absent or empty object
/// reports `Present:false` instead of failing the map.
fn normalize_dns(map: &Value) -> Value {
    let cfg = &map["DNSConfig"];
    if !cfg.is_object() {
        return empty_dns();
    }
    let mut resolvers = resolver_addrs(&cfg["Resolvers"]);
    let fallback = resolver_addrs(&cfg["FallbackResolvers"]);
    let deprecated: Vec<String> = cfg["Nameservers"]
        .as_array()
        .into_iter()
        .flatten()
        .filter_map(|v| v.as_str().map(str::to_owned))
        .collect();
    let mut nameservers = resolvers.clone();
    for addr in deprecated.iter().chain(fallback.iter()) {
        if !nameservers.contains(addr) {
            nameservers.push(addr.clone());
        }
    }
    resolvers.retain(|a| !a.is_empty());
    let domains: Vec<String> = cfg["Domains"]
        .as_array()
        .into_iter()
        .flatten()
        .filter_map(|v| {
            v.as_str()
                .filter(|s| !s.is_empty())
                .map(|s| s.trim_end_matches('.').to_owned())
        })
        .collect();
    let mut routes = serde_json::Map::new();
    for (suffix, list) in cfg["Routes"].as_object().into_iter().flat_map(|r| r.iter()) {
        routes.insert(
            suffix.trim_end_matches('.').to_owned(),
            json!(resolver_addrs(list)),
        );
    }
    let extra: Vec<Value> = cfg["ExtraRecords"]
        .as_array()
        .into_iter()
        .flatten()
        .map(|r| json!({"Name":r["Name"],"Type":r["Type"],"Value":r["Value"]}))
        .collect();
    let cert: Vec<&str> = cfg["CertDomains"]
        .as_array()
        .into_iter()
        .flatten()
        .filter_map(|v| v.as_str())
        .collect();
    let filtered: Vec<&str> = cfg["ExitNodeFilteredSet"]
        .as_array()
        .into_iter()
        .flatten()
        .filter_map(|v| v.as_str())
        .collect();
    let proxied = cfg["Proxied"].as_bool().unwrap_or(false);
    let present = proxied
        || !nameservers.is_empty()
        || !domains.is_empty()
        || !routes.is_empty()
        || !extra.is_empty();
    json!({
        "Present":present,
        // `Proxied` is Tailscale's on-the-wire switch for MagicDNS, not an
        // indication that arbitrary queries are proxied.
        "MagicDNS":proxied,
        "BaseDomain":domains.first().map(String::as_str).unwrap_or(""),
        "Domains":domains,
        "SearchDomains":domains,
        "Nameservers":nameservers,
        "Resolvers":resolvers,
        "FallbackResolvers":fallback,
        "Routes":routes,
        "ExtraRecords":extra,
        "CertDomains":cert,
        "ExitNodeFilteredSet":filtered,
        "Proxied":proxied
    })
}

fn summarize_map(map: &Value, node: &[u8; 32], len: usize) -> Result<(Vec<u8>, Vec<u8>)> {
    let own = &map["Node"];
    if own["Key"].as_str() != Some(&key_text("nodekey", node))
        || own["StableID"].as_str().is_none_or(str::is_empty)
        || own["Addresses"].as_array().is_none_or(Vec::is_empty)
    {
        return Err("map self mismatch".into());
    }
    let fields = |p: &Value| {
        let allowed = if p["AllowedIPs"].is_null() {
            &p["Addresses"]
        } else {
            &p["AllowedIPs"]
        };
        let exit = allowed.as_array().is_some_and(|ips| {
            ips.iter()
                .any(|ip| ip.as_str().is_some_and(|s| s.ends_with("/0")))
        });
        json!({"Key":p["Key"],"StableID":p["StableID"],"Name":p["Name"],
            "Hostname":p["Hostinfo"]["Hostname"],"Addresses":p["Addresses"],
            "AllowedIPs":allowed,"HomeDERP":p["HomeDERP"],"Online":p["Online"],"ExitNode":exit,
            "ExitNodeOption":allowed.as_array().is_some_and(|ips|ips.iter().any(|ip|ip.as_str()==Some("0.0.0.0/0")))})
    };
    let peers: Vec<_> = map["Peers"]
        .as_array()
        .into_iter()
        .flatten()
        .map(fields)
        .collect();
    let regions: Vec<_> = map["DERPMap"]["Regions"].as_object().into_iter().flat_map(|r|r.values()).map(|r| {
        let nodes: Vec<_> = r["Nodes"].as_array().into_iter().flatten().map(|n|json!({
            "HostName":n["HostName"],"IPv4":n["IPv4"],"DERPPort":n["DERPPort"],"STUNPort":n["STUNPort"]
        })).collect();
        json!({"RegionID":r["RegionID"],"RegionCode":r["RegionCode"],"RegionName":r["RegionName"],"Nodes":nodes})
    }).collect();
    let dns = normalize_dns(map);
    let summary = json!({"Node":fields(own),"DERPMap":regions,"Peers":peers,
        "DNS":dns,"MapBytes":len,"Stale":false});
    let map = serde_json::to_vec(&summary).map_err(|_| "map summary serialization")?;
    let dns = serde_json::to_vec(&dns).map_err(|_| "dns summary serialization")?;
    Ok((map, dns))
}

pub(crate) fn relay_snapshot(h: usize) -> Result<(Zeroizing<[u8; 32]>, Value)> {
    let store = sessions().lock().map_err(|_| "control handle store")?;
    let session = store.get(&h).ok_or("control handle")?;
    if session.phase != Phase::Ready || session.map_dirty || session.map.is_empty() {
        return Err("control map is not ready/fresh".into());
    }
    let mut node = Zeroizing::new([0; 32]);
    node.copy_from_slice(&session.identity[32..]);
    let data = serde_json::from_slice(&session.map).map_err(|_| "control map summary")?;
    Ok((node, data))
}

fn live_fresh(s: &Session) -> bool {
    s.phase == Phase::Ready
        && !s.map_dirty
        && s.live_map.is_some()
        && s.last_map_frame.is_some_and(|t| t.elapsed() < MAP_LEASE)
}
fn live_status(s: &Session) -> i32 {
    if !live_fresh(s) { return -1; }
    // Pause forwarding until a partial authenticated map message is completed.
    // It may be a withdrawal. Do not expose prior state while parsing it.
    if s.noise.has_pending_input() || s.h2.has_pending_input() { 0 } else { 1 }
}

pub(crate) fn live_relay_snapshot(h: usize) -> Result<(Zeroizing<[u8; 32]>, Value, PacketPolicy)> {
    let store = sessions().lock().map_err(|_| "control handle store")?;
    let session = store.get(&h).ok_or("control handle")?;
    if live_status(session) != 1 {
        return Err("live control policy unavailable or stale".into());
    }
    let (map, policy) = session.live_map.as_ref().ok_or("live map policy")?;
    let mut node = Zeroizing::new([0; 32]);
    node.copy_from_slice(&session.identity[32..]);
    Ok((node, map.clone(), policy.clone()))
}

pub(crate) fn live_relay_valid(h: usize) -> bool {
    sessions()
        .lock()
        .ok()
        .and_then(|s| s.get(&h).map(|s| live_status(s) == 1))
        .unwrap_or(false)
}

#[cfg(feature = "browser-tailnet")]
#[no_mangle]
pub extern "C" fn fiber_ctl_live_status(h: usize) -> i32 {
    with_session(h, |s| live_status(s))
}

static SESSIONS: OnceLock<Mutex<HashMap<usize, Session>>> = OnceLock::new();
static NEXT: AtomicUsize = AtomicUsize::new(1);
fn sessions() -> &'static Mutex<HashMap<usize, Session>> {
    SESSIONS.get_or_init(|| Mutex::new(HashMap::new()))
}
fn with_session(handle: usize, f: impl FnOnce(&mut Session) -> i32) -> i32 {
    let Ok(mut sessions) = sessions().lock() else {
        return -1;
    };
    sessions.get_mut(&handle).map_or(-1, f)
}
unsafe fn bytes<'a>(p: *const u8, n: usize, cap: usize) -> Option<&'a [u8]> {
    if n > cap || (n > 0 && p.is_null()) {
        return None;
    }
    Some(if n == 0 {
        &[]
    } else {
        std::slice::from_raw_parts(p, n)
    })
}
unsafe fn output(data: &[u8], out: *mut u8, cap: usize, written: *mut usize) -> i32 {
    if written.is_null() {
        return -1;
    }
    *written = data.len();
    if data.len() > cap {
        return -2;
    }
    if !data.is_empty() {
        if out.is_null() {
            return -1;
        }
        std::ptr::copy_nonoverlapping(data.as_ptr(), out, data.len());
    }
    0
}

/// Identity is either empty (generate) or 64 bytes machine private||node private.
/// Control public is exactly 32 bytes; authority/hostname/auth are UTF-8 slices.
#[no_mangle]
pub unsafe extern "C" fn fiber_ctl_start(
    identity: *const u8,
    identity_len: usize,
    control: *const u8,
    auth: *const u8,
    auth_len: usize,
    authority: *const u8,
    authority_len: usize,
    hostname: *const u8,
    hostname_len: usize,
) -> usize {
    let Some(i) = bytes(identity, identity_len, 64) else {
        return 0;
    };
    let Some(c) = bytes(control, 32, 32) else {
        return 0;
    };
    let Some(a) = bytes(auth, auth_len, 4096).and_then(|v| std::str::from_utf8(v).ok()) else {
        return 0;
    };
    let Some(h) = bytes(authority, authority_len, 255).and_then(|v| std::str::from_utf8(v).ok())
    else {
        return 0;
    };
    let Some(n) = bytes(hostname, hostname_len, 253).and_then(|v| std::str::from_utf8(v).ok())
    else {
        return 0;
    };
    let Ok(session) = Session::create((!i.is_empty()).then_some(i), c.try_into().unwrap(), a, h, n)
    else {
        return 0;
    };
    let Ok(mut store) = sessions().lock() else {
        return 0;
    };
    if store.len() >= 16 {
        return 0;
    }
    let id = NEXT.fetch_add(1, Ordering::Relaxed);
    if id == 0 || store.contains_key(&id) {
        return 0;
    }
    store.insert(id, session);
    id
}
/// Copies initiation for the WS query. Never contains an auth key or raw private key.
#[no_mangle]
pub unsafe extern "C" fn fiber_ctl_init_copy(
    h: usize,
    out: *mut u8,
    cap: usize,
    written: *mut usize,
) -> i32 {
    with_session(h, |s| output(&s.init, out, cap, written))
}
#[no_mangle]
pub unsafe extern "C" fn fiber_ctl_public_copy(
    h: usize,
    out: *mut u8,
    cap: usize,
    written: *mut usize,
) -> i32 {
    with_session(h, |s| output(&s.public(), out, cap, written))
}
/// Explicit sensitive export only. Caller owns confidentiality and storage.
#[no_mangle]
pub unsafe extern "C" fn fiber_ctl_private_copy(
    h: usize,
    out: *mut u8,
    cap: usize,
    written: *mut usize,
) -> i32 {
    with_session(h, |s| output(&*s.identity, out, cap, written))
}
/// Drive with transport status (0 pending, 1 open, >=2 closed/error), input
/// bytes and caller output capacity. Returns one event or 0; all input consumed
/// unless argument error. Partial wire output is retained by the session.
#[no_mangle]
pub unsafe extern "C" fn fiber_ctl_poll(
    h: usize,
    transport: i32,
    input: *const u8,
    input_len: usize,
    out: *mut u8,
    cap: usize,
    written: *mut usize,
) -> i32 {
    let Some(input) = bytes(input, input_len, IO_CAP) else {
        return -1;
    };
    if written.is_null() || (cap > 0 && out.is_null()) {
        return -1;
    }
    with_session(h, |s| {
        s.step(transport, input);
        let n = cap.min(s.output.len());
        let rc = output(&s.output[..n], out, cap, written);
        if rc != 0 {
            return rc;
        }
        s.output.drain(..n);
        s.events.pop_front().unwrap_or(0)
    })
}
#[no_mangle]
pub unsafe extern "C" fn fiber_ctl_netmap_copy(
    h: usize,
    out: *mut u8,
    cap: usize,
    written: *mut usize,
) -> i32 {
    with_session(h, |s| output(&s.map, out, cap, written))
}
#[no_mangle]
pub unsafe extern "C" fn fiber_ctl_dns_copy(
    h: usize,
    out: *mut u8,
    cap: usize,
    written: *mut usize,
) -> i32 {
    with_session(h, |s| output(&s.dns, out, cap, written))
}
#[no_mangle]
pub unsafe extern "C" fn fiber_ctl_error_copy(
    h: usize,
    out: *mut u8,
    cap: usize,
    written: *mut usize,
) -> i32 {
    with_session(h, |s| output(s.error.as_bytes(), out, cap, written))
}
/// Login URLs may contain transient credentials; return only by explicit call.
#[no_mangle]
pub unsafe extern "C" fn fiber_ctl_auth_url_copy(
    h: usize,
    out: *mut u8,
    cap: usize,
    written: *mut usize,
) -> i32 {
    with_session(h, |s| output(s.auth_url.as_bytes(), out, cap, written))
}
/// Resume only an authenticated session waiting for user authorization.
#[no_mangle]
pub extern "C" fn fiber_ctl_auth_followup(h: usize) -> i32 {
    with_session(h, Session::continue_authorization)
}
#[no_mangle]
pub extern "C" fn fiber_ctl_stop(h: usize) -> i32 {
    match sessions().lock() {
        Ok(mut s) if s.contains_key(&h) => {
            s.remove(&h);
            0
        }
        _ => -1,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn generated_identity_roundtrip_and_transport_events() {
        let remote = public_from_private(&[7; 32]);
        let mut a = Session::create(None, &remote, "", "localhost:18443", "test").unwrap();
        let mut b =
            Session::create(Some(&*a.identity), &remote, "", "localhost:18443", "test").unwrap();
        assert_eq!(a.public(), b.public());
        assert_ne!(a.init, b.init);
        assert_eq!(a.events.pop_front(), Some(CONNECTING));
        a.step(2, &[]);
        assert_eq!(a.events.pop_front(), Some(DISCONNECTED));
        a.step(2, &[]);
        assert!(a.events.is_empty());
        b.step(1, &[2, 0, 48]);
        assert!(b.events.len() == 1);
        b.step(1, &[0; 48]);
        assert_eq!(b.events.pop_back(), Some(PROTOCOL_ERROR));
    }
    fn paired() -> (Session, NoiseClient) {
        let (session, server, _) = paired_with_auth("fixture-auth");
        (session, server)
    }

    fn paired_with_auth(auth: &str) -> (Session, NoiseClient, Value) {
        let sk = [7; 32];
        let public = public_from_private(&sk);
        let mut session = Session::create(None, &public, auth, "localhost:18443", "test").unwrap();
        let (reply, mut server) = NoiseClient::test_responder(&sk, &session.init).unwrap();
        assert_eq!(session.events.pop_front(), Some(CONNECTING));
        session.step(1, &reply);
        assert!(server
            .receive(&std::mem::take(&mut session.output))
            .unwrap()
            .starts_with(b"PRI * HTTP/2.0"));
        let settings = server.encode(&h2::frame(4, 0, 0, &[])).unwrap();
        session.step(1, &settings);
        let wire = std::mem::take(&mut session.output);
        let request = request_body(&server.receive(&wire).unwrap(), 1);
        (session, server, request)
    }

    fn request_body(mut frames: &[u8], stream_id: u32) -> Value {
        while frames.len() >= 9 {
            let size = u32::from_be_bytes([0, frames[0], frames[1], frames[2]]) as usize;
            assert!(frames.len() >= 9 + size);
            let stream = u32::from_be_bytes(frames[5..9].try_into().unwrap());
            if frames[3] == 0 && stream == stream_id {
                return serde_json::from_slice(&frames[9..9 + size]).unwrap();
            }
            frames = &frames[9 + size..];
        }
        panic!("missing H2 request DATA");
    }

    fn register_response(server: &mut NoiseClient, stream: u32, body: Value) -> Vec<u8> {
        let mut response = h2::frame(1, 4, stream, &[0x88]); // :status 200
        response.extend(h2::frame(0, 1, stream, &serde_json::to_vec(&body).unwrap()));
        server.encode(&response).unwrap()
    }

    fn map_frame(stream: u32, data: &Value) -> Vec<u8> {
        let bytes = serde_json::to_vec(data).unwrap();
        let mut payload = (bytes.len() as u32).to_le_bytes().to_vec();
        payload.extend(bytes);
        h2::frame(0, 0, stream, &payload)
    }
    fn authorized_map(s: &Session) -> Value {
        json!({"Node":{"Key":key_text("nodekey",&s.node),"StableID":"fixture",
            "MachineAuthorized":true,"Addresses":["100.64.0.1/32"]},
            "Peers":[{"Key":key_text("nodekey",&public_from_private(&[9;32])),
                "StableID":"peer","MachineAuthorized":true,
                "Addresses":["100.64.0.9/32"],"AllowedIPs":["100.64.0.9/32","10.1.0.0/16","0.0.0.0/0"],
                "Online":true,"HomeDERP":999},
                {"Key":key_text("nodekey",&public_from_private(&[10;32])),
                "StableID":"unauthorized","MachineAuthorized":false,
                "Addresses":["100.64.0.10/32"],"AllowedIPs":["100.64.0.10/32"],
                "Online":true,"HomeDERP":999}],
            "DERPMap":{"Regions":{"999":{"RegionID":999,"Nodes":[]}}},
            "PacketFilter":[{"SrcIPs":["100.64.0.1/32"],
                "DstPorts":[{"IP":"100.64.0.9/32","Ports":{"First":443,"Last":443}}],"IPProto":[6]}]})
    }
    fn ready_live_fixture() -> (Session, NoiseClient) {
        let (mut s, mut server) = paired();
        let response = register_response(&mut server, 1, json!({"MachineAuthorized": true}));
        s.step(1, &response);
        assert_eq!(s.events.pop_front(), Some(REGISTERED));
        server.receive(&std::mem::take(&mut s.output)).unwrap();
        let map = authorized_map(&s);
        let mut response = h2::frame(1, 4, 3, &[0x88]);
        response.extend(map_frame(3, &map));
        s.step(1, &server.encode(&response).unwrap());
        assert_eq!(s.events.pop_front(), Some(NETMAP));
        assert!(live_fresh(&s));
        (s, server)
    }

    #[test]
    fn strict_initial_map_does_not_turn_visibility_into_permission() {
        let (s, _) = paired();
        let raw = authorized_map(&s);
        let summarize = |map: &Value| summarize_map(map,&s.node, 64).unwrap().0;
        let (map, policy) = strict_initial_map(&raw, &summarize(&raw)).unwrap();
        assert_eq!(map["Peers"].as_array().unwrap().len(), 1);
        assert_eq!(map["Peers"][0]["AllowedIPs"], json!(["100.64.0.9/32","0.0.0.0/0"]));
        assert!(policy.allows(0x6440_0001,0x6440_0009,6,443));
        assert!(!policy.allows(0x6440_0001,0x0101_0101,6,443));
        for (field, value) in [
            ("PacketFilter", Value::Null),
            ("PacketFilter", json!([])),
            ("TKAInfo", json!({"Head":"fixture"})),
            ("DNSConfig", json!({"ExitNodeFilteredSet":["fixture.test"]})),
            ("DNSConfig", json!({"Resolvers":[{"Addr":"https://fixture.test/dns-query"}]})),
            ("DomainDataPlaneAuditLogID", json!("fixture-id")),
        ] {
            let mut changed = raw.clone();
            changed[field] = value;
            assert!(strict_initial_map(&changed, &summarize(&changed)).is_err(), "{field}");
        }
        let mut changed = raw.clone();
        changed["Node"]["KeyExpiry"] = json!("2027-01-01T00:00:00Z");
        assert!(strict_initial_map(&changed,&summarize(&changed)).is_err());
        changed["Node"]["KeyExpiry"] = Value::Null;
        changed["Node"]["MachineAuthorized"] = json!(false);
        assert!(strict_initial_map(&changed,&summarize(&changed)).is_err());
    }

    #[test]
    fn partial_frames_defer_and_any_policy_update_or_disconnect_revokes() {
        let (mut s, mut server) = ready_live_fixture();
        let keepalive = server.encode(&map_frame(3,&json!({"KeepAlive":true}))).unwrap();
        s.step(1,&keepalive[..2]);
        assert_eq!(live_status(&s),0);
        s.step(1,&keepalive[2..]);
        assert_eq!(live_status(&s),1);
        assert!(s.events.is_empty());
        // Never ignore a security-relevant update hidden inside a keepalive.
        let withdrawal = server.encode(&map_frame(3,&json!({"KeepAlive":true,"PacketFilter":[]}))).unwrap();
        s.step(1,&withdrawal);
        assert_eq!(s.events.pop_front(),Some(MAP_CHANGED));
        assert_eq!(live_status(&s),-1);
        assert!(s.live_map.is_none());
        let (mut s, _) = ready_live_fixture();
        s.step(2,&[]);
        assert_eq!(live_status(&s), -1);
        let (mut s, _) = ready_live_fixture();
        s.last_map_frame = Instant::now().checked_sub(MAP_LEASE + Duration::from_secs(1));
        assert_eq!(live_status(&s), -1);
    }

    #[cfg(feature = "browser-tailnet")]
    #[test]
    fn live_relay_ffi_checks_same_control_handle_and_refuses_after_withdrawal() {
        let (s,mut server) = ready_live_fixture();
        let h = NEXT.fetch_add(1,Ordering::Relaxed);
        sessions().lock().unwrap().insert(h,s);
        assert_eq!(fiber_ctl_live_status(h),1);
        let relay = unsafe { crate::tailnet::fiber_tailnet_create_live(h,999,std::ptr::null()) };
        assert_ne!(relay,0);
        let mut out = [0u8;4096];
        let mut written = 99;
        // No DERP yet, but the authorized control lease exists.
        assert_eq!(unsafe { crate::tailnet::fiber_tailnet_step(relay,0,0,std::ptr::null(),0,0,
            out.as_mut_ptr(),out.len(),&mut written) },0);
        let update = server.encode(&map_frame(3,&json!({"PeersRemoved":[9]}))).unwrap();
        assert_eq!(unsafe { fiber_ctl_poll(h,1,update.as_ptr(),update.len(),out.as_mut_ptr(),
            out.len(),&mut written) },MAP_CHANGED);
        assert_eq!(fiber_ctl_live_status(h),-1);
        assert_eq!(unsafe { crate::tailnet::fiber_tailnet_create_live(h,999,std::ptr::null()) },0);
        assert_eq!(unsafe { crate::tailnet::fiber_tailnet_step(relay,0,1,std::ptr::null(),0,0,
            out.as_mut_ptr(),out.len(),&mut written) },-2);
        assert_eq!(written,0);
        assert_eq!(unsafe { crate::tailnet::fiber_tailnet_stats(relay,out.as_mut_ptr(),out.len(),&mut written) },0);
        let stats: Value = serde_json::from_slice(&out[..written]).unwrap();
        assert_eq!(stats["ready"],false);
        assert_eq!(stats["livePolicy"],true);
        assert_eq!(stats["peers"],0);
        assert_eq!(stats["liveFlows"],0);
        assert!(!stats["error"].is_null());
        unsafe { crate::tailnet::fiber_tailnet_destroy(relay); }
        assert_eq!(fiber_ctl_stop(h),0);
    }

    #[test]
    fn interactive_authorization_follows_up_on_same_identity_without_credentials() {
        let (mut s, mut server, initial) = paired_with_auth("");
        let public = s.public();
        assert_eq!(initial["Ephemeral"], true);
        assert!(initial.get("Auth").is_none());
        assert!(initial.get("Followup").is_none());
        assert_eq!(s.continue_authorization(), -1);
        let url = "https://login.tailscale.com/a/fixture";
        let response = register_response(
            &mut server,
            1,
            json!({
                "MachineAuthorized": true, "AuthURL": url
            }),
        );
        s.step(1, &response);
        assert_eq!(s.events.pop_front(), Some(AUTH_NEEDED));
        assert_eq!(s.auth_url.as_str(), url);
        // Polling the pending session never automatically resends a request.
        server.receive(&std::mem::take(&mut s.output)).unwrap();
        for _ in 0..5 {
            s.step(1, &[]);
            assert!(s.output.is_empty());
            assert!(s.events.is_empty());
        }
        assert_eq!(s.continue_authorization(), 0);
        assert_eq!(s.continue_authorization(), -1);
        assert!(s.auth_url.is_empty());
        let followup = request_body(&server.receive(&std::mem::take(&mut s.output)).unwrap(), 3);
        assert_eq!(followup["NodeKey"], initial["NodeKey"]);
        assert_eq!(followup["Hostinfo"], initial["Hostinfo"]);
        assert_eq!(followup["Followup"], url);
        assert_eq!(followup["Ephemeral"], true);
        assert!(followup.get("Auth").is_none());
        assert_eq!(s.public(), public);
        assert!(s.map.is_empty());
        let response = register_response(&mut server, 3, json!({"MachineAuthorized": true}));
        s.step(1, &response);
        assert_eq!(s.events.pop_front(), Some(REGISTERED));
        let request = request_body(&server.receive(&std::mem::take(&mut s.output)).unwrap(), 5);
        assert_eq!(request["NodeKey"], initial["NodeKey"]);
        assert_eq!(request["Stream"], true);
        let map = json!({"Node":{"Key":initial["NodeKey"],"StableID":"fixture",
            "Addresses":["100.64.0.1/32"]},"Peers":[],"DERPMap":{"Regions":{}}});
        let bytes = serde_json::to_vec(&map).unwrap();
        let mut payload = (bytes.len() as u32).to_le_bytes().to_vec();
        payload.extend(bytes);
        let mut response = h2::frame(1, 4, 5, &[0x88]);
        response.extend(h2::frame(0, 0, 5, &payload));
        s.step(1, &server.encode(&response).unwrap());
        assert_eq!(s.events.pop_front(), Some(NETMAP));
        assert!(s.auth_url.is_empty());
    }

    #[test]
    fn authorization_pending_retry_and_disconnect_are_fail_closed() {
        let (mut s, mut server, initial) = paired_with_auth("");
        let response = register_response(
            &mut server,
            1,
            json!({
                "MachineAuthorized": false, "AuthURL":"https://login.tailscale.com/a/first"
            }),
        );
        s.step(1, &response);
        assert_eq!(s.events.pop_front(), Some(AUTH_NEEDED));
        assert_eq!(s.continue_authorization(), 0);
        assert_eq!(
            request_body(&server.receive(&std::mem::take(&mut s.output)).unwrap(), 3)["NodeKey"],
            initial["NodeKey"]
        );
        let response = register_response(
            &mut server,
            3,
            json!({
                "MachineAuthorized": false, "AuthURL":"https://login.tailscale.com/a/second"
            }),
        );
        s.step(1, &response);
        assert_eq!(s.events.pop_front(), Some(AUTH_NEEDED));
        assert_eq!(s.auth_url.as_str(), "https://login.tailscale.com/a/second");
        s.step(2, &[]);
        assert_eq!(s.events.pop_front(), Some(DISCONNECTED));
        assert!(s.auth_url.is_empty());
        assert!(s.map.is_empty());
        assert_eq!(s.continue_authorization(), -1);
    }

    #[test]
    fn invalid_authorization_and_unsupported_node_key_states_are_rejected() {
        for (body, event) in [
            (json!({"MachineAuthorized":false}), UNAUTHORIZED),
            (
                json!({"MachineAuthorized":true,"NodeKeyExpired":true}),
                UNAUTHORIZED,
            ),
            (
                json!({"MachineAuthorized":true,"NodeKeySignature":"fixture"}),
                UNAUTHORIZED,
            ),
            (
                json!({"MachineAuthorized":false,"AuthURL":"javascript:alert(1)"}),
                PROTOCOL_ERROR,
            ),
            (
                json!({"MachineAuthorized":false,"AuthURL":"https://login.tailscale.com/\nfixture"}),
                PROTOCOL_ERROR,
            ),
        ] {
            let (mut s, mut server, _) = paired_with_auth("");
            s.step(1, &register_response(&mut server, 1, body));
            assert_eq!(s.events.pop_front(), Some(event));
            assert!(s.auth_url.is_empty());
            assert!(s.map.is_empty());
            assert_eq!(s.continue_authorization(), -1);
        }
    }

    #[test]
    fn register_snapshot_keepalive_and_delta_invalidation() {
        let (mut s, mut server) = paired();
        let response = h2::fixture_response(br#"{"MachineAuthorized":true}"#).unwrap();
        s.step(1, &server.encode(&response).unwrap());
        assert_eq!(s.events.pop_front(), Some(REGISTERED));
        let wire = std::mem::take(&mut s.output);
        assert!(!server.receive(&wire).unwrap().is_empty());
        let map = json!({"Node":{"Key":key_text("nodekey",&s.node),"StableID":"fixture",
            "Addresses":["100.64.0.1/32"]},"Peers":[],"DERPMap":{"Regions":{}}});
        fn framed(v: &Value) -> Vec<u8> {
            let bytes = serde_json::to_vec(v).unwrap();
            let mut p = (bytes.len() as u32).to_le_bytes().to_vec();
            p.extend(bytes);
            h2::frame(0, 0, 3, &p)
        }
        let mut response = h2::frame(1, 4, 3, &[0x88]); // indexed :status 200
        response.extend(framed(&map));
        let wire = server.encode(&response).unwrap();
        for chunk in wire.chunks(7) {
            s.step(1, chunk);
        }
        assert_eq!(s.events.pop_front(), Some(NETMAP));
        let snapshot: Value = serde_json::from_slice(&s.map).unwrap();
        assert_eq!(snapshot["Stale"], false);
        s.step(
            1,
            &server.encode(&framed(&json!({"KeepAlive":true}))).unwrap(),
        );
        assert!(s.events.is_empty());
        s.step(
            1,
            &server.encode(&framed(&json!({"PeersChanged":[]}))).unwrap(),
        );
        assert_eq!(s.events.pop_front(), Some(MAP_CHANGED));
        let snapshot: Value = serde_json::from_slice(&s.map).unwrap();
        assert_eq!(snapshot["Stale"], true);
        assert_eq!(snapshot["Node"]["StableID"], "fixture");
        s.step(2, &[]);
        assert_eq!(s.events.pop_front(), Some(DISCONNECTED));
    }

    #[test]
    fn netmap_dns_config_is_normalized() {
        let map = json!({"DNSConfig":{
            "Resolvers":[{"Addr":"8.8.8.8"}],
            "FallbackResolvers":[{"Addr":"1.1.1.1"}],
            "Domains":["podish.test."],
            "Proxied":true,
            "Routes":{"corp.example.com.":[{"Addr":"10.0.0.53"}]},
            "ExtraRecords":[{"Name":"extra.podish.test","Type":"A","Value":"100.64.0.9"}],
            "CertDomains":["browser.podish.test"],
            "ExitNodeFilteredSet":["blocked.test"]}});
        let dns = normalize_dns(&map);
        assert_eq!(dns["Present"], true);
        assert_eq!(dns["MagicDNS"], true);
        assert_eq!(dns["BaseDomain"], "podish.test");
        assert_eq!(dns["Nameservers"], json!(["8.8.8.8", "1.1.1.1"]));
        assert_eq!(dns["SearchDomains"], json!(["podish.test"]));
        assert_eq!(dns["Routes"]["corp.example.com"], json!(["10.0.0.53"]));
        assert_eq!(dns["ExtraRecords"][0]["Value"], "100.64.0.9");
        assert_eq!(dns["CertDomains"][0], "browser.podish.test");
        assert_eq!(dns["ExitNodeFilteredSet"][0], "blocked.test");

        // Deprecated MapRequest <14 form still parses.
        let legacy = json!({"DNSConfig":{"Nameservers":["9.9.9.9"],"Domains":["tail.example"]}});
        let dns = normalize_dns(&legacy);
        assert_eq!(dns["Present"], true);
        assert_eq!(dns["MagicDNS"], false);
        assert_eq!(dns["Nameservers"], json!(["9.9.9.9"]));

        for absent in [
            json!({}),
            json!({"DNSConfig":{}}),
            json!({"DNSConfig":null}),
        ] {
            let dns = normalize_dns(&absent);
            assert_eq!(dns["Present"], false, "{absent}");
            assert_eq!(dns["MagicDNS"], false);
            assert_eq!(dns["Nameservers"], json!([]));
            assert_eq!(dns["BaseDomain"], "");
        }
    }

    #[test]
    fn authorization_errors_are_distinct() {
        for (response, event) in [
            (
                br#"{"MachineAuthorized":false,"Error":"invalid pre auth key"}"#.as_slice(),
                UNAUTHORIZED,
            ),
            (
                br#"{"MachineAuthorized":false,"AuthURL":"https://localhost/fixture"}"#.as_slice(),
                AUTH_NEEDED,
            ),
        ] {
            let (mut s, mut server) = paired();
            s.step(
                1,
                &server
                    .encode(&h2::fixture_response(response).unwrap())
                    .unwrap(),
            );
            assert_eq!(s.events.pop_front(), Some(event));
            assert!(s.auth.is_empty());
            assert_eq!(s.auth_url.is_empty(), event != AUTH_NEEDED);
        }
    }
}
