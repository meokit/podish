//! Local fixture integration test. TLS and WebSocket I/O are test-only.
use super::{h2::H2Client, noise::NoiseClient, *};
use base64::{engine::general_purpose::STANDARD, Engine};
use std::{
    fs,
    net::{TcpStream, ToSocketAddrs},
    path::Path,
    time::{Duration, Instant},
};
use tungstenite::{
    client::IntoClientRequest,
    http::{
        header::{ORIGIN, SEC_WEBSOCKET_PROTOCOL},
        HeaderValue,
    },
    stream::MaybeTlsStream,
    Connector, Message, WebSocket,
};

type Socket = WebSocket<MaybeTlsStream<TcpStream>>;
fn parse_public_key(s: &str) -> Result<[u8; 32]> {
    let s = s.strip_prefix("mkey:").ok_or("machine key prefix")?;
    if s.len() != 64 || !s.is_ascii() {
        return Err("machine key length".into());
    }
    let mut key = [0; 32];
    for (i, b) in key.iter_mut().enumerate() {
        *b = u8::from_str_radix(&s[i * 2..i * 2 + 2], 16).map_err(|_| "machine key hex")?;
    }
    Ok(key)
}
fn connect(root: &Path, machine: &[u8; 32], remote: &[u8; 32]) -> Result<(Socket, NoiseClient)> {
    let (client, init) = NoiseClient::start(machine, remote)?;
    let handshake = STANDARD
        .encode(init)
        .replace('+', "%2B")
        .replace('/', "%2F")
        .replace('=', "%3D");
    let mut req = format!("wss://localhost:18443/ts2021?X-Tailscale-Handshake={handshake}")
        .into_client_request()
        .map_err(|_| "WS request")?;
    req.headers_mut().insert(
        SEC_WEBSOCKET_PROTOCOL,
        HeaderValue::from_static("tailscale-control-protocol"),
    );
    let cert = native_tls::Certificate::from_pem(
        &fs::read(root.join("cert.pem")).map_err(|_| "read fixture cert")?,
    )
    .map_err(|_| "parse fixture cert")?;
    let tls = native_tls::TlsConnector::builder()
        .add_root_certificate(cert)
        .build()
        .map_err(|_| "TLS config")?;
    let tcp =
        TcpStream::connect_timeout(&"127.0.0.1:18443".parse().unwrap(), Duration::from_secs(5))
            .map_err(|e| format!("fixture TCP: {e}"))?;
    tcp.set_read_timeout(Some(Duration::from_secs(5)))
        .map_err(|_| "TCP read timeout")?;
    tcp.set_write_timeout(Some(Duration::from_secs(5)))
        .map_err(|_| "TCP write timeout")?;
    let (ws, response) =
        tungstenite::client_tls_with_config(req, tcp, None, Some(Connector::NativeTls(tls)))
            .map_err(|e| match e {
                tungstenite::HandshakeError::Failure(tungstenite::Error::Http(r)) => {
                    format!("WS HTTP {}", r.status())
                }
                _ => format!("WS connect: {e}"),
            })?;
    if response
        .headers()
        .get(SEC_WEBSOCKET_PROTOCOL)
        .and_then(|v| v.to_str().ok())
        != Some("tailscale-control-protocol")
    {
        return Err("WS subprotocol not accepted".into());
    }
    println!("WS HTTP {} subprotocol accepted", response.status());
    Ok((ws, client))
}
fn recv(ws: &mut Socket, noise: &mut NoiseClient, deadline: Instant) -> Result<Vec<u8>> {
    while Instant::now() < deadline {
        match ws.read().map_err(|e| format!("WS read: {e}"))? {
            Message::Binary(data) => return noise.receive(&data),
            Message::Close(_) => return Err("WS closed".into()),
            Message::Ping(_) => ws.flush().map_err(|e| format!("WS flush: {e}"))?,
            Message::Pong(_) => {}
            _ => return Err("unexpected WS message".into()),
        }
    }
    Err("fixture deadline".into())
}
fn flush(ws: &mut Socket, noise: &mut NoiseClient, h2: &mut H2Client) -> Result<()> {
    let output = h2.take_output();
    if !output.is_empty() {
        ws.send(Message::Binary(noise.encode(&output)?.into()))
            .map_err(|e| format!("WS send: {e}"))?;
    }
    Ok(())
}
fn pump(
    ws: &mut Socket,
    noise: &mut NoiseClient,
    h2: &mut H2Client,
    deadline: Instant,
) -> Result<()> {
    h2.feed(&recv(ws, noise, deadline)?)?;
    flush(ws, noise, h2)
}
fn run(root: &Path, remote: &[u8; 32], auth: &str, expected: bool) -> Result<()> {
    let started = Instant::now();
    let deadline = started + Duration::from_secs(30);
    let machine = fresh_key()?;
    let node = public_from_private(&*fresh_key()?);
    let disco = public_from_private(&*fresh_key()?);
    let (mut ws, mut noise) = connect(root, &machine, remote)?;
    let mut h2 = H2Client::new();
    while !noise.ready() {
        h2.feed(&recv(&mut ws, &mut noise, deadline)?)?;
    }
    println!("Noise IK accepted in {} ms", started.elapsed().as_millis());
    flush(&mut ws, &mut noise, &mut h2)?;
    while !h2.settings_received() {
        pump(&mut ws, &mut noise, &mut h2, deadline)?;
    }
    println!("HTTP/2 SETTINGS received/ACK sent");
    let hostname = if expected {
        "podish-rust-native"
    } else {
        "podish-rust-invalid"
    };
    let req = Zeroizing::new(register_request(&node, Some(auth), hostname));
    h2.request("/machine/register", &req)?;
    flush(&mut ws, &mut noise, &mut h2)?;
    while !h2.response().is_some_and(|r| r.ended) {
        pump(&mut ws, &mut noise, &mut h2, deadline)?;
    }
    let r = h2.response().ok_or("register response missing")?;
    let json: serde_json::Value = serde_json::from_slice(&r.body).map_err(|_| {
        format!(
            "register response not JSON HTTP {} bytes={}",
            r.status,
            r.body.len()
        )
    })?;
    let authorized = json["MachineAuthorized"]
        .as_bool()
        .ok_or("MachineAuthorized missing")?;
    let auth_url_present = json["AuthURL"].as_str().is_some_and(|s| !s.is_empty());
    // Never print a credential or login URL. Report only recognized server errors.
    let error = json["Error"].as_str().unwrap_or("");
    let safe_error = if error.is_empty() {
        ""
    } else if error.contains(auth) {
        "[redacted]"
    } else {
        error
    };
    println!(
        "RegisterResponse HTTP {} bytes={} machineAuthorized={} authURLPresent={} error={:?}",
        r.status,
        r.body.len(),
        authorized,
        auth_url_present,
        safe_error
    );
    if authorized != expected {
        return Err("unexpected authorization result".into());
    }
    if !expected {
        return Ok(());
    }
    if r.status != 200 {
        return Err("register HTTP status".into());
    }
    h2.request("/machine/map", &map_request(&node, &disco, hostname))?;
    flush(&mut ws, &mut noise, &mut h2)?;
    let (len, map) = loop {
        if let Some(r) = h2.response() {
            if r.status != 0 && r.status != 200 {
                return Err(format!("map HTTP {}", r.status));
            }
            if r.body.len() >= 4 {
                let len = u32::from_le_bytes(r.body[..4].try_into().unwrap()) as usize;
                if len == 0 || len > (8 << 20) - 4 {
                    return Err("map length".into());
                }
                if r.body.len() >= 4 + len {
                    let map: serde_json::Value =
                        serde_json::from_slice(&r.body[4..4 + len]).map_err(|_| "map JSON")?;
                    break (len, map);
                }
            }
            if r.ended {
                return Err("map stream ended before first message".into());
            }
        }
        pump(&mut ws, &mut noise, &mut h2, deadline)?;
    };
    let own = &map["Node"];
    let peers: Vec<_> = map["Peers"].as_array().into_iter().flatten().map(|p| serde_json::json!({"Key":p["Key"],"StableID":p["StableID"],"Addresses":p["Addresses"]})).collect();
    let regions = &map["DERPMap"]["Regions"];
    let region = &regions["999"];
    println!("MapResponse HTTP 200 bytes={} (plus 4-byte LE length) NodeKey={} StableID={} Addresses={} DERPRegion={} Peers={}",len,own["Key"],own["StableID"],own["Addresses"],region,serde_json::json!(peers));
    if own["Key"].as_str() != Some(&key_text("nodekey", &node))
        || own["Addresses"].as_array().is_none_or(Vec::is_empty)
        || region.is_null()
        || peers.is_empty()
    {
        return Err("map missing expected fixture fields".into());
    }
    println!(
        "PASS Rust Headscale control in {} ms",
        started.elapsed().as_millis()
    );
    Ok(())
}

#[test]
#[ignore = "requires running isolated Headscale fixture and private preauth file"]
fn control_native_headscale() -> Result<()> {
    let root = Path::new("/tmp/podish-tailnet");
    let public: serde_json::Value = serde_json::from_slice(
        &fs::read(root.join("control-key-public.json")).map_err(|_| "fixture public key read")?,
    )
    .map_err(|_| "fixture public key JSON")?;
    let remote = parse_public_key(public["publicKey"].as_str().ok_or("publicKey absent")?)?;
    let auth = Zeroizing::new(
        fs::read_to_string(root.join("preauth-key")).map_err(|_| "fixture preauth file read")?,
    );
    run(root, &remote, auth.trim(), true)?;
    run(root, &remote, "invalid-podish-rust-fixture", false)?;
    Ok(())
}

/// Opt-in public transport preflight. No /machine/register or /machine/map
/// request, user account, auth key, or device enrollment is performed.
#[test]
#[ignore = "public Tailscale control transport only; requires current TLS-fetched public key in TS_OFFICIAL_CONTROL_PUBLIC"]
fn control_native_official_transport_only() -> Result<()> {
    let remote = parse_public_key(
        &std::env::var("TS_OFFICIAL_CONTROL_PUBLIC").map_err(|_| "public key required")?,
    )?;
    let machine = fresh_key()?;
    let (mut noise, init) = NoiseClient::start(&machine, &remote)?;
    let handshake = STANDARD
        .encode(init)
        .replace('+', "%2B")
        .replace('/', "%2F")
        .replace('=', "%3D");
    let mut req =
        format!("wss://controlplane.tailscale.com/ts2021?X-Tailscale-Handshake={handshake}")
            .into_client_request()
            .map_err(|_| "WS request")?;
    req.headers_mut().insert(
        SEC_WEBSOCKET_PROTOCOL,
        HeaderValue::from_static("tailscale-control-protocol"),
    );
    req.headers_mut().insert(
        ORIGIN,
        HeaderValue::from_static("https://andish.meokit.com"),
    );
    let deadline = Instant::now() + Duration::from_secs(20);
    let tcp = ("controlplane.tailscale.com", 443)
        .to_socket_addrs()
        .map_err(|_| "DNS")?
        .filter(|a| a.is_ipv4())
        .take(3)
        .find_map(|a| TcpStream::connect_timeout(&a, Duration::from_secs(4)).ok())
        .ok_or("control TCP connect")?;
    tcp.set_read_timeout(Some(Duration::from_secs(5)))
        .map_err(|_| "TCP read timeout")?;
    tcp.set_write_timeout(Some(Duration::from_secs(5)))
        .map_err(|_| "TCP write timeout")?;
    let tls = native_tls::TlsConnector::new().map_err(|_| "TLS config")?;
    let (mut ws, response) =
        tungstenite::client_tls_with_config(req, tcp, None, Some(Connector::NativeTls(tls)))
            .map_err(|e| match e {
                tungstenite::HandshakeError::Failure(tungstenite::Error::Http(r)) => {
                    format!("WS HTTP {}", r.status())
                }
                _ => "WS/TLS connect failed".into(),
            })?;
    if response
        .headers()
        .get(SEC_WEBSOCKET_PROTOCOL)
        .and_then(|v| v.to_str().ok())
        != Some("tailscale-control-protocol")
    {
        return Err("WS subprotocol not accepted".into());
    }
    println!(
        "TLS verified, WS HTTP {} and control subprotocol accepted",
        response.status()
    );
    let mut h2 = H2Client::with_authority("controlplane.tailscale.com");
    while !noise.ready() {
        h2.feed(&recv(&mut ws, &mut noise, deadline)?)?;
    }
    println!("Noise IK control transport accepted");
    flush(&mut ws, &mut noise, &mut h2)?;
    while !h2.settings_received() {
        pump(&mut ws, &mut noise, &mut h2, deadline)?;
    }
    println!("HTTP/2 SETTINGS accepted; stopped before device registration");
    ws.close(None).map_err(|_| "WS close failed")?;
    Ok(())
}
