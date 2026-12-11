//! Timeboxed TS2021 diagnostic core. No host I/O, routes or guest attachment.
//! Trusted protocol oracle: tailscale.com v1.92.5 control/controlbase + ts2021.
mod h2;
#[cfg(all(test, not(target_arch = "wasm32")))]
mod native_probe;
mod noise;
mod session;
pub(crate) use session::{live_relay_snapshot, live_relay_valid, relay_snapshot};

use zeroize::Zeroizing;

pub(super) type Result<T> = std::result::Result<T, String>;

fn key_text(prefix: &str, key: &[u8; 32]) -> String {
    let hex = key.iter().map(|b| format!("{b:02x}")).collect::<String>();
    format!("{prefix}:{hex}")
}

fn public_from_private(private: &[u8; 32]) -> [u8; 32] {
    curve25519_dalek::montgomery::MontgomeryPoint::mul_base_clamped(*private).to_bytes()
}

fn fresh_key() -> Result<Zeroizing<[u8; 32]>> {
    let mut bytes = Zeroizing::new([0; 32]);
    getrandom::getrandom(&mut *bytes).map_err(|_| "entropy unavailable".to_string())?;
    Ok(bytes)
}

fn register_request(node: &[u8; 32], auth: Option<&str>, hostname: &str) -> Vec<u8> {
    let mut request = serde_json::json!({
        "Version": 131,
        "NodeKey": key_text("nodekey", node),
        "Hostinfo": {"Hostname": hostname, "OS": "darwin", "IPNVersion": "1.92.5"}
    });
    if let Some(auth) = auth {
        request["Auth"] = serde_json::json!({"AuthKey": auth});
    }
    // Serialized auth data is used only inside the Noise transport; never logged.
    serde_json::to_vec(&request).unwrap_or_default()
}

fn map_request(node: &[u8; 32], disco: &[u8; 32], hostname: &str) -> Vec<u8> {
    serde_json::to_vec(&serde_json::json!({
        "Version": 131,
        "NodeKey": key_text("nodekey", node),
        "DiscoKey": key_text("discokey", disco),
        "Stream": true,
        "Hostinfo": {"Hostname": hostname, "OS": "darwin", "IPNVersion": "1.92.5"}
    }))
    .unwrap_or_default()
}

// Link and exercise the exact sans-I/O core in Browser, without a server,
// WebSocket, credential or production connection. Native ignored tests below
// independently exercise the real fixture.
#[no_mangle]
pub extern "C" fn fiber_control_codec_self_test() -> i32 {
    match std::panic::catch_unwind(|| {
        let client_key = fresh_key()?;
        let server_key = fresh_key()?;
        let node = public_from_private(&client_key);
        let disco = public_from_private(&server_key);
        let server_public = public_from_private(&server_key);
        let (mut client, init) = noise::NoiseClient::start(&client_key, &server_public)?;
        let server = noise::NoiseClient::test_responder(&server_key, &init)?;
        let reply = server.0;
        client.receive(&reply[..7])?;
        client.receive(&reply[7..])?;
        let mut peer = server.1;
        let mut h = h2::H2Client::new();
        let preface = h.take_output();
        let wire = client.encode(&preface)?;
        if peer.receive(&wire)? != preface {
            return Err("preface mismatch".into());
        }
        let settings = h2::frame(4, 0, 0, &[]);
        // First server record and later records test independent BE counters.
        let pre = peer.encode(&settings)?;
        h.feed(&client.receive(&pre)?)?;
        let body = register_request(&node, None, "codec-selftest");
        h.request("/machine/register", &body)?;
        let request = client.encode(&h.take_output())?;
        if peer.receive(&request)?.is_empty() {
            return Err("request empty".into());
        }
        let reply = h2::fixture_response(b"{\"MachineAuthorized\":true}")?;
        h.feed(&client.receive(&peer.encode(&reply)?)?)?;
        if h.response().map(|r| r.status) != Some(200) {
            return Err("response status".into());
        }
        if map_request(&node, &disco, "codec-selftest").is_empty() {
            return Err("map request empty".into());
        }
        Ok::<_, String>(())
    }) {
        Ok(Ok(())) => 0,
        Ok(Err(_)) => -1,
        Err(_) => -2,
    }
}

#[cfg(test)]
mod tests {
    #[test]
    fn control_codec_round_trip() {
        assert_eq!(super::fiber_control_codec_self_test(), 0);
    }
}
