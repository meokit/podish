//! Explicit, caller-driven control session; no sockets, routes, or guest attachment.
use super::{h2::H2Client, noise::NoiseClient, *};
use serde_json::{json, Value};
use std::{
    collections::{HashMap, VecDeque},
    sync::{
        atomic::{AtomicUsize, Ordering},
        Mutex, OnceLock,
    },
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

#[derive(PartialEq)]
enum Phase {
    Handshake,
    Settings,
    Register,
    Map,
    Ready,
    Ended,
}

struct Session {
    identity: Zeroizing<[u8; 64]>,
    node: [u8; 32],
    disco: [u8; 32],
    auth: Zeroizing<String>,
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
    error: String,
    auth_url: String,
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
            error: String::new(),
            auth_url: String::new(),
        })
    }
    fn finish(&mut self, event: i32, reason: &str) {
        self.phase = Phase::Ended;
        self.auth.zeroize();
        self.output.clear();
        self.error = reason.to_owned();
        self.events.push_back(event);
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
        let plain = self.noise.receive(input)?;
        if self.phase == Phase::Handshake {
            if !self.noise.ready() {
                return Ok(());
            }
            self.phase = Phase::Settings;
        }
        self.h2.feed(&plain)?;
        if self.phase == Phase::Settings && self.h2.settings_received() {
            let mut request = json!({"Version":131,"NodeKey":key_text("nodekey",&self.node),
                "Hostinfo":{"Hostname":self.hostname,"OS":"js","IPNVersion":"1.92.5"}});
            if !self.auth.is_empty() {
                request["Auth"] = json!({"AuthKey":self.auth.as_str()});
            }
            let bytes =
                Zeroizing::new(serde_json::to_vec(&request).map_err(|_| "register serialization")?);
            self.auth.zeroize();
            self.h2.request("/machine/register", &bytes)?;
            self.phase = Phase::Register;
        }
        if self.phase == Phase::Register && self.h2.response().is_some_and(|r| r.ended) {
            let r = self.h2.response().unwrap();
            let data: Value =
                serde_json::from_slice(&r.body).map_err(|_| "register response JSON")?;
            let authorized = data["MachineAuthorized"]
                .as_bool()
                .ok_or("MachineAuthorized missing")?;
            let error = data["Error"].as_str().unwrap_or("");
            let url = data["AuthURL"].as_str().unwrap_or("");
            if !error.is_empty() || !authorized {
                if error.is_empty() && !url.is_empty() {
                    if url.len() > 4096 {
                        return Err("AuthURL length".into());
                    }
                    self.auth_url = url.to_owned();
                    self.finish(AUTH_NEEDED, "interactive authorization required");
                } else {
                    self.finish(
                        UNAUTHORIZED,
                        if error == "invalid pre auth key" {
                            "invalid pre auth key"
                        } else {
                            "registration unauthorized"
                        },
                    );
                }
                return Ok(());
            }
            if r.status != 200 {
                return Err(format!("register HTTP {}", r.status));
            }
            self.events.push_back(REGISTERED);
            // Headscale sends the initial full map on a streaming request.
            // Later deltas only invalidate the snapshot until a fresh session.
            let body = json!({"Version":131,"NodeKey":key_text("nodekey",&self.node),
                "DiscoKey":key_text("discokey",&self.disco),"Stream":true,
                "Hostinfo":{"Hostname":self.hostname,"OS":"js","IPNVersion":"1.92.5"}});
            self.h2.request(
                "/machine/map",
                &serde_json::to_vec(&body).map_err(|_| "map serialization")?,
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
                    self.map = map;
                    self.dns = dns;
                    self.phase = Phase::Ready;
                    self.events.push_back(NETMAP);
                } else if data["KeepAlive"] != true && !self.map_dirty {
                    // Later deltas are not folded into the initial snapshot.
                    // Expose invalidation, not an apparently fresh stale map.
                    self.map_dirty = true;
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
        routes.insert(suffix.trim_end_matches('.').to_owned(), json!(resolver_addrs(list)));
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
        let sk = [7; 32];
        let public = public_from_private(&sk);
        let mut session =
            Session::create(None, &public, "fixture-auth", "localhost:18443", "test").unwrap();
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
        assert!(!server.receive(&wire).unwrap().is_empty());
        (session, server)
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

        for absent in [json!({}), json!({"DNSConfig":{}}), json!({"DNSConfig":null})] {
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
