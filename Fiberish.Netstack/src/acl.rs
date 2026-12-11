//! Conservative IPv4, outbound TCP/UDP subset of the authenticated tailcfg
//! packet filter. Lack of a supported policy is not permission. No CapGrant,
//! source capability, legacy bitmask or inbound connection semantics here.
use serde_json::Value;
use std::{collections::BTreeMap, net::IpAddr};

const MAX_RULES: usize = 1024;
const MAX_TERMS: usize = 512;
const MAX_TOTAL_TERMS: usize = 4096;

#[derive(Clone, Copy)]
struct Network {
    ip: u32,
    mask: u32,
}

impl Network {
    fn parse(s: &str) -> Result<Option<Self>, &'static str> {
        if s == "*" {
            return Ok(Some(Self { ip: 0, mask: 0 }));
        }
        let (address, bits) = s.split_once('/').map_or((s, None), |(a, b)| (a, Some(b)));
        let ip = address
            .parse::<IpAddr>()
            .map_err(|_| "unsupported ACL address")?;
        let bits: u8 = match bits {
            Some(v) => v.parse().map_err(|_| "invalid ACL CIDR")?,
            None => {
                if ip.is_ipv4() {
                    32
                } else {
                    128
                }
            }
        };
        match ip {
            IpAddr::V4(ip) if bits <= 32 => {
                let mask = if bits == 0 {
                    0
                } else {
                    u32::MAX << (32 - bits)
                };
                Ok(Some(Self {
                    ip: u32::from(ip) & mask,
                    mask,
                }))
            }
            // IPv6 terms cannot match an IPv4 packet. Validate, then ignore.
            IpAddr::V6(_) if bits <= 128 => Ok(None),
            _ => Err("invalid ACL CIDR"),
        }
    }
    fn matches(self, ip: u32) -> bool {
        ip & self.mask == self.ip
    }
}

#[derive(Clone)]
struct Destination {
    net: Network,
    first: u16,
    last: u16,
}

#[derive(Clone)]
struct Rule {
    sources: Vec<Network>,
    destinations: Vec<Destination>,
    tcp: bool,
    udp: bool,
}

#[derive(Clone)]
pub(crate) struct PacketPolicy {
    rules: Vec<Rule>,
}

fn array_or_empty(value: &Value) -> Result<&[Value], &'static str> {
    if value.is_null() {
        Ok(&[])
    } else {
        value.as_array().map(Vec::as_slice).ok_or("malformed ACL")
    }
}

fn only_fields(value: &Value, names: &[&str]) -> bool {
    value
        .as_object()
        .is_some_and(|obj| obj.keys().all(|k| names.contains(&k.as_str())))
}

impl PacketPolicy {
    pub(crate) fn from_map(map: &Value) -> Result<Self, &'static str> {
        // PacketFilter is the implicit "base" named policy, PacketFilters can
        // replace/delete it. "*" with null clears all previous named filters.
        // Initial omission is not a usable authoritative rule set.
        let mut sets = BTreeMap::new();
        let mut present = false;
        if !map["PacketFilter"].is_null() {
            present = true;
            sets.insert("base", array_or_empty(&map["PacketFilter"])?);
        }
        if !map["PacketFilters"].is_null() {
            let object = map["PacketFilters"]
                .as_object()
                .ok_or("malformed named ACL")?;
            if object.len() > MAX_RULES {
                return Err("too many named ACLs");
            }
            present = true;
            if let Some(clear) = object.get("*") {
                if !clear.is_null() {
                    return Err("unsupported named ACL reset");
                }
                sets.clear();
            }
            for (name, rules) in object {
                if name == "*" {
                    continue;
                }
                if rules.is_null() {
                    sets.remove(name.as_str());
                } else {
                    sets.insert(name.as_str(), array_or_empty(rules)?);
                }
            }
        }
        if !present {
            return Err("no authenticated packet filter");
        }
        let mut rules = Vec::new();
        let mut term_count = 0;
        for set in sets.values() {
            if set.len() > MAX_RULES - rules.len() {
                return Err("too many ACL rules");
            }
            for r in *set {
                if !only_fields(r, &["SrcIPs", "SrcBits", "DstPorts", "IPProto", "CapGrant"])
                    || !array_or_empty(&r["SrcBits"])?.is_empty()
                    || !array_or_empty(&r["CapGrant"])?.is_empty()
                {
                    return Err("unsupported ACL rule");
                }
                let src = array_or_empty(&r["SrcIPs"])?;
                let dst = array_or_empty(&r["DstPorts"])?;
                let protocols = array_or_empty(&r["IPProto"])?;
                if src.len() > MAX_TERMS || dst.len() > MAX_TERMS || protocols.len() > 4 {
                    return Err("too many ACL terms");
                }
                term_count += src.len() + dst.len();
                if term_count > MAX_TOTAL_TERMS { return Err("too many ACL terms"); }
                let mut sources = Vec::new();
                let mut destinations = Vec::new();
                for value in src {
                    if let Some(net) = Network::parse(value.as_str().ok_or("ACL source type")?)? {
                        sources.push(net);
                    }
                }
                for value in dst {
                    let ports = &value["Ports"];
                    if !only_fields(value, &["IP", "Bits", "Ports"])
                        || !value["Bits"].is_null()
                        || !only_fields(ports, &["First", "Last"])
                    {
                        return Err("unsupported ACL destination");
                    }
                    let first = ports["First"]
                        .as_u64()
                        .and_then(|p| u16::try_from(p).ok())
                        .ok_or("ACL port")?;
                    let last = ports["Last"]
                        .as_u64()
                        .and_then(|p| u16::try_from(p).ok())
                        .ok_or("ACL port")?;
                    if first > last {
                        return Err("ACL port range");
                    }
                    if let Some(net) =
                        Network::parse(value["IP"].as_str().ok_or("ACL destination type")?)?
                    {
                        destinations.push(Destination { net, first, last });
                    }
                }
                let mut tcp = protocols.is_empty();
                let mut udp = protocols.is_empty();
                for protocol in protocols {
                    match protocol.as_u64() {
                        Some(6) => tcp = true,
                        Some(17) => udp = true,
                        // ICMP is known but unsupported by the strict reply-only subset.
                        Some(1 | 58) => {}
                        _ => return Err("unsupported ACL protocol"),
                    }
                }
                rules.push(Rule {
                    sources,
                    destinations,
                    tcp,
                    udp,
                });
            }
        }
        Ok(Self { rules })
    }

    pub(crate) fn allows(&self, src: u32, dst: u32, protocol: u8, port: u16) -> bool {
        self.rules.iter().any(|rule| {
            (match protocol {
                6 => rule.tcp,
                17 => rule.udp,
                _ => false,
            }) && rule.sources.iter().any(|net| net.matches(src))
                && rule
                    .destinations
                    .iter()
                    .any(|d| d.net.matches(dst) && (d.first..=d.last).contains(&port))
        })
    }

    pub(crate) fn usable_for(&self, src: u32) -> bool {
        self.rules.iter().any(|r| {
            (r.tcp || r.udp)
                && !r.destinations.is_empty()
                && r.sources.iter().any(|net| net.matches(src))
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    use std::net::Ipv4Addr;

    fn addr(s: &str) -> u32 {
        u32::from(s.parse::<Ipv4Addr>().unwrap())
    }
    fn rule(src: &str, dst: &str, proto: u64, first: u16, last: u16) -> Value {
        json!({"SrcIPs":[src],"DstPorts":[{"IP":dst,"Ports":{"First":first,"Last":last}}],"IPProto":[proto]})
    }

    #[test]
    fn exact_source_destination_ports_and_protocol_or_deny() {
        let policy = PacketPolicy::from_map(&json!({"PacketFilter":[
            rule("100.64.0.2", "100.64.0.9/32", 6, 443, 443),
            rule("100.64.0.0/24", "8.8.8.8", 17, 53, 53)
        ]}))
        .unwrap();
        let src = addr("100.64.0.2");
        let peer = addr("100.64.0.9");
        assert!(policy.usable_for(src));
        assert!(policy.allows(src, peer, 6, 443));
        assert!(!policy.allows(src, peer, 6, 444));
        assert!(!policy.allows(src, peer, 17, 443));
        assert!(!policy.allows(addr("100.64.0.3"), peer, 6, 443));
        assert!(!policy.allows(src, addr("100.64.0.10"), 6, 443));
        assert!(policy.allows(src, addr("8.8.8.8"), 17, 53));
        assert!(!policy.allows(src, addr("8.8.8.8"), 6, 53));
        assert!(!policy.allows(src, peer, 1, 0));
    }

    #[test]
    fn named_reset_and_empty_policy_remove_permission() {
        let src = addr("100.64.0.2");
        let dst = addr("100.64.0.9");
        let r = rule("*", "*", 6, 0, 65535);
        assert!(PacketPolicy::from_map(&json!({"PacketFilter":[r.clone()]}))
            .unwrap()
            .allows(src, dst, 6, 443));
        for map in [
            json!({"PacketFilter":[]}),
            json!({"PacketFilter":[r.clone()],"PacketFilters":{"base":null}}),
            json!({"PacketFilter":[r.clone()],"PacketFilters":{"*":null}}),
            json!({"PacketFilters":{"base":[]}}),
        ] {
            let p = PacketPolicy::from_map(&map).unwrap();
            assert!(!p.usable_for(src));
            assert!(!p.allows(src, dst, 6, 443));
        }
        assert!(
            PacketPolicy::from_map(&json!({"PacketFilters":{"new":[r]}}))
                .unwrap()
                .allows(src, dst, 6, 443)
        );
        assert!(PacketPolicy::from_map(&json!({})).is_err());
    }

    #[test]
    fn unsupported_or_malformed_rules_reject_whole_policy() {
        let allow = rule("*", "*", 6, 0, 65535);
        for invalid in [
            rule("cap:unknown", "*", 6, 0, 65535),
            rule("100.64.0.1-100.64.0.9", "*", 6, 0, 65535),
            rule("100.64.0.2/33", "*", 6, 0, 65535),
            rule("*", "*", 99, 0, 65535),
            rule("*", "*", 6, 10, 9),
            json!({"SrcIPs":["*"],"DstPorts":[{"IP":"*","Bits":8,"Ports":{"First":0,"Last":65535}}]}),
            json!({"SrcIPs":["*"],"CapGrant":[{"Dsts":["0.0.0.0/0"]}]}),
            json!({"SrcIPs":["*"],"SrcBits":[0]}),
            json!({"UnknownCapability":true}),
        ] {
            assert!(
                PacketPolicy::from_map(&json!({"PacketFilter":[allow.clone(),invalid]})).is_err()
            );
        }
    }
}
