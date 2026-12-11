use super::Result;
use snow::{Builder, HandshakeState, StatelessTransportState};

const PATTERN: &str = "Noise_IK_25519_ChaChaPoly_BLAKE2s";
const PROLOGUE: &[u8] = b"Tailscale Control Protocol v131";
const RECORD_MAX: usize = 4096;
const PLAIN_MAX: usize = RECORD_MAX - 3 - 16;
const INPUT_MAX: usize = 1 << 20;

pub(super) struct NoiseClient {
    handshake: Option<HandshakeState>,
    transport: Option<StatelessTransportState>,
    rx: Vec<u8>,
    tx_nonce: u64,
    rx_nonce: u64,
    failed: bool,
}

fn error(e: snow::Error) -> String {
    format!("Noise: {e}")
}
fn builder() -> Result<Builder<'static>> {
    let params = PATTERN.parse().map_err(error)?;
    Builder::new(params).prologue(PROLOGUE).map_err(error)
}

impl NoiseClient {
    pub fn start(local: &[u8; 32], remote: &[u8; 32]) -> Result<(Self, Vec<u8>)> {
        let mut handshake = builder()?
            .local_private_key(local)
            .map_err(error)?
            .remote_public_key(remote)
            .map_err(error)?
            .build_initiator()
            .map_err(error)?;
        let mut init = vec![0, 131, 1, 0, 96];
        let mut body = [0; 96];
        let n = handshake.write_message(&[], &mut body).map_err(error)?;
        if n != 96 {
            return Err("wrong initiation size".into());
        }
        init.extend_from_slice(&body);
        Ok((Self::new(Some(handshake), None), init))
    }
    fn new(handshake: Option<HandshakeState>, transport: Option<StatelessTransportState>) -> Self {
        Self {
            handshake,
            transport,
            rx: Vec::new(),
            tx_nonce: 0,
            rx_nonce: 0,
            failed: false,
        }
    }
    // Responder exists for codec self-test only; same library, not a substitute
    // for the actual Native Headscale qualification.
    pub fn test_responder(local: &[u8; 32], init: &[u8]) -> Result<(Vec<u8>, Self)> {
        if init.len() != 101 || init[..5] != [0, 131, 1, 0, 96] {
            return Err("bad init".into());
        }
        let mut state = builder()?
            .local_private_key(local)
            .map_err(error)?
            .build_responder()
            .map_err(error)?;
        if state.read_message(&init[5..], &mut []).map_err(error)? != 0 {
            return Err("init payload".into());
        }
        let mut body = [0; 48];
        if state.write_message(&[], &mut body).map_err(error)? != 48 {
            return Err("response length".into());
        }
        let mut reply = vec![2, 0, 48];
        reply.extend_from_slice(&body);
        Ok((
            reply,
            Self::new(
                None,
                Some(state.into_stateless_transport_mode().map_err(error)?),
            ),
        ))
    }
    pub fn ready(&self) -> bool {
        self.transport.is_some() && !self.failed
    }
    pub fn has_pending_input(&self) -> bool {
        !self.rx.is_empty()
    }
    fn fail(&mut self) {
        self.failed = true;
        self.handshake = None;
        self.transport = None;
        self.rx.clear();
    }
    pub fn receive(&mut self, data: &[u8]) -> Result<Vec<u8>> {
        let r = self.receive_inner(data);
        if r.is_err() {
            self.fail();
        }
        r
    }
    fn receive_inner(&mut self, data: &[u8]) -> Result<Vec<u8>> {
        if self.failed {
            return Err("Noise session failed".into());
        }
        if data.len() > INPUT_MAX - self.rx.len() {
            return Err("Noise input bound".into());
        }
        self.rx.extend_from_slice(data);
        let mut output = Vec::new();
        while self.rx.len() >= 3 {
            let kind = self.rx[0];
            let len = u16::from_be_bytes([self.rx[1], self.rx[2]]) as usize;
            if len > RECORD_MAX - 3 {
                return Err("Noise record too long".into());
            }
            if self.rx.len() < 3 + len {
                break;
            }
            let payload = &self.rx[3..3 + len];
            if let Some(mut handshake) = self.handshake.take() {
                if kind != 2 || len != 48 {
                    return Err(format!("Noise response type={kind} length={len}"));
                }
                if handshake.read_message(payload, &mut []).map_err(error)? != 0 {
                    return Err("unexpected handshake payload".into());
                }
                self.transport = Some(handshake.into_stateless_transport_mode().map_err(error)?);
            } else {
                if kind != 4 || len < 16 || self.rx_nonce == u64::MAX {
                    return Err("invalid Noise data record".into());
                }
                let mut plain = vec![0; len - 16];
                // TS2021 encodes the transport counter big-endian. Snow's
                // ChaChaPoly uses little-endian; swap the numeric nonce only.
                let n = self
                    .transport
                    .as_ref()
                    .ok_or("no transport")?
                    .read_message(self.rx_nonce.swap_bytes(), payload, &mut plain)
                    .map_err(error)?;
                self.rx_nonce += 1;
                output.extend_from_slice(&plain[..n]);
            }
            self.rx.drain(..3 + len);
        }
        Ok(output)
    }
    pub fn encode(&mut self, plain: &[u8]) -> Result<Vec<u8>> {
        let r = self.encode_inner(plain);
        if r.is_err() {
            self.fail();
        }
        r
    }
    fn encode_inner(&mut self, plain: &[u8]) -> Result<Vec<u8>> {
        if !self.ready() || plain.len() > INPUT_MAX {
            return Err("Noise not ready or input bound".into());
        }
        let mut wire = Vec::new();
        for chunk in plain.chunks(PLAIN_MAX) {
            if self.tx_nonce == u64::MAX {
                return Err("Noise counter exhausted".into());
            }
            let mut cipher = vec![0; chunk.len() + 16];
            let n = self
                .transport
                .as_ref()
                .unwrap()
                .write_message(self.tx_nonce.swap_bytes(), chunk, &mut cipher)
                .map_err(error)?;
            self.tx_nonce += 1;
            wire.push(4);
            wire.extend_from_slice(&(n as u16).to_be_bytes());
            wire.extend_from_slice(&cipher[..n]);
        }
        Ok(wire)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn fragmented_records_and_authentication_failure_are_terminal() {
        let key_a = [9; 32];
        let key_b = [7; 32];
        let (mut a, init) =
            NoiseClient::start(&key_a, &super::super::public_from_private(&key_b)).unwrap();
        let (reply, mut b) = NoiseClient::test_responder(&key_b, &init).unwrap();
        for byte in reply {
            assert!(a.receive(&[byte]).unwrap().is_empty());
        }
        assert!(a.ready());
        let input = vec![42; PLAIN_MAX * 2 + 1];
        let wire = a.encode(&input).unwrap();
        let mut output = Vec::new();
        for chunk in wire.chunks(19) {
            output.extend(b.receive(chunk).unwrap());
        }
        assert_eq!(output, input);
        let mut bad = a.encode(b"test").unwrap();
        *bad.last_mut().unwrap() ^= 1;
        assert!(b.receive(&bad).is_err());
        assert!(!b.ready());
        assert!(b.receive(&[]).is_err());
    }
}
