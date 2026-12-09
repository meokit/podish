//! DERP v2 session handshake; probe and authenticated relay modes are separate.
//! The browser transport remains separate; these functions perform no I/O
//! except obtaining entropy from the operating system CSPRNG.
use crate::derp::{decode, encode, FrameType, HEADER_LEN, MAX_PAYLOAD};
use crypto_box::{aead::Aead, PublicKey, SalsaBox, SecretKey};
use curve25519_dalek::montgomery::MontgomeryPoint;
use zeroize::Zeroizing;

// No privileged mesh key or special admission-control flags.
const CLIENT_INFO: &[u8] = b"{\"version\":2,\"CanAckPings\":true,\"AppName\":\"podish\"}";

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(i32)]
pub(crate) enum SessionError {
    InvalidArgument = -1,
    State = -10,
    InvalidFrame = -11,
    Entropy = -12,
    InvalidServerKey = -13,
    Seal = -14,
    Open = -15,
    OutputTooSmall = -16,
    PongMismatch = -17,
    Restarting = -18,
}

#[derive(Debug, PartialEq, Eq)]
#[repr(i32)]
pub(crate) enum Event {
    ClientInfo = 1,
    ServerInfo = 2,
    KeepAlive = 3,
    SendPong = 4,
    Pong = 5,
    Ignored = 6,
    Health = 7,
    RecvPacket = 8,
    PeerGone = 9,
}

enum State {
    Connecting,
    SentClientInfo(SalsaBox),
    ReceivedServerInfo,
    Ready { pending_ping: Option<[u8; 8]> },
    Failed,
}

pub(crate) struct Session {
    state: State,
    relay_key: Option<Zeroizing<[u8; 32]>>,
    relay: bool,
}

impl Session {
    fn new() -> Self {
        Self {
            state: State::Connecting,
            relay_key: None,
            relay: false,
        }
    }

    pub(crate) fn new_relay(node: &[u8; 32]) -> Self {
        Self {
            state: State::Connecting,
            relay_key: Some(Zeroizing::new(*node)),
            relay: true,
        }
    }

    pub(crate) fn receive(
        &mut self,
        bytes: &[u8],
        output: &mut [u8],
    ) -> Result<(Event, usize), SessionError> {
        let result = self.receive_inner(bytes, output);
        if result.is_err() {
            self.state = State::Failed; // drops any pending handshake box
        }
        result
    }

    fn receive_inner(
        &mut self,
        bytes: &[u8],
        output: &mut [u8],
    ) -> Result<(Event, usize), SessionError> {
        let (header, consumed) = decode(bytes)
            .map_err(|_| SessionError::InvalidFrame)?
            .ok_or(SessionError::InvalidFrame)?;
        if consumed != bytes.len() {
            return Err(SessionError::InvalidFrame);
        }
        let payload = &bytes[HEADER_LEN..];
        match (&mut self.state, header.kind) {
            (State::Connecting, FrameType::ServerKey) => {
                let raw_key = if self.relay {
                    self.relay_key.take().ok_or(SessionError::State)?
                } else {
                    let mut key = Zeroizing::new([0u8; 32]);
                    getrandom::getrandom(&mut *key).map_err(|_| SessionError::Entropy)?;
                    key
                };
                let mut nonce = [0u8; 24];
                getrandom::getrandom(&mut nonce).map_err(|_| SessionError::Entropy)?;
                let server: [u8; 32] = payload[8..40].try_into().unwrap();
                let (client_public, cipher) = make_box(&raw_key, server)?;
                let sealed = cipher
                    .encrypt(
                        (&nonce).into(),
                        if self.relay {
                            br#"{"version":2,"CanAckPings":true}"#.as_slice()
                        } else {
                            CLIENT_INFO
                        },
                    )
                    .map_err(|_| SessionError::Seal)?;
                let mut info = Vec::with_capacity(32 + 24 + sealed.len());
                info.extend_from_slice(&client_public);
                info.extend_from_slice(&nonce);
                info.extend_from_slice(&sealed);
                let n = encode(2, &info, output).map_err(|_| SessionError::OutputTooSmall)?;
                self.state = State::SentClientInfo(cipher);
                Ok((Event::ClientInfo, n))
            }
            (State::SentClientInfo(cipher), FrameType::ServerInfo) => {
                let nonce: &[u8; 24] = payload[..24].try_into().unwrap();
                let plain = cipher
                    .decrypt(nonce.into(), &payload[24..])
                    .map_err(|_| SessionError::Open)?;
                if plain.len() > output.len() {
                    return Err(SessionError::OutputTooSmall);
                }
                output[..plain.len()].copy_from_slice(&plain);
                self.state = State::ReceivedServerInfo;
                Ok((Event::ServerInfo, plain.len()))
            }
            (State::Ready { .. }, FrameType::KeepAlive) => Ok((Event::KeepAlive, 0)),
            (State::Ready { .. }, FrameType::Ping) => {
                let n = encode(0x13, payload, output).map_err(|_| SessionError::OutputTooSmall)?;
                Ok((Event::SendPong, n))
            }
            (State::Ready { pending_ping }, FrameType::Pong) => {
                if pending_ping.as_ref().map(|p| p.as_slice()) != Some(payload) {
                    return Err(SessionError::PongMismatch);
                }
                *pending_ping = None;
                Ok((Event::Pong, 0))
            }
            (State::Ready { .. }, FrameType::RecvPacket) if self.relay => {
                if payload.len() < 32 || payload.len() > output.len() {
                    return Err(SessionError::InvalidFrame);
                }
                output[..payload.len()].copy_from_slice(payload);
                Ok((Event::RecvPacket, payload.len()))
            }
            (State::Ready { .. }, FrameType::Unknown(0x08)) if self.relay => {
                if !(32..=33).contains(&payload.len()) || output.len() < 33 {
                    return Err(SessionError::InvalidFrame);
                }
                output[..32].copy_from_slice(&payload[..32]);
                output[32] = payload.get(32).copied().unwrap_or(0);
                Ok((Event::PeerGone, 33))
            }
            // Probe does not receive or relay packets. Peer notices, preferred
            // (client-to-server normally), and other extension frames are
            // consumed but not interpreted. A restart is a distinct failure.
            (State::Ready { .. }, FrameType::Unknown(0x14)) => Ok((Event::Health, 0)),
            (State::Ready { .. }, FrameType::Unknown(0x15)) => Err(SessionError::Restarting),
            (State::Ready { .. }, FrameType::RecvPacket | FrameType::Unknown(_)) => {
                Ok((Event::Ignored, 0))
            }
            _ => Err(SessionError::State),
        }
    }

    pub(crate) fn ready(&mut self) -> Result<(), SessionError> {
        if !matches!(self.state, State::ReceivedServerInfo) {
            return Err(SessionError::State);
        }
        self.state = State::Ready { pending_ping: None };
        Ok(())
    }

    pub(crate) fn preferred(&self, output: &mut [u8]) -> Result<usize, SessionError> {
        if !self.relay || !matches!(self.state, State::Ready { .. }) {
            return Err(SessionError::State);
        }
        encode(7, &[1], output).map_err(|_| SessionError::OutputTooSmall)
    }
    pub(crate) fn send_packet(
        &self,
        peer: &[u8; 32],
        packet: &[u8],
        output: &mut [u8],
    ) -> Result<usize, SessionError> {
        if !self.relay || !matches!(self.state, State::Ready { .. }) {
            return Err(SessionError::State);
        }
        if packet.is_empty() || packet.len() > 64 * 1024 {
            return Err(SessionError::InvalidArgument);
        }
        let mut body = Vec::with_capacity(32 + packet.len());
        body.extend_from_slice(peer);
        body.extend_from_slice(packet);
        encode(4, &body, output).map_err(|_| SessionError::OutputTooSmall)
    }
    fn ping(&mut self, output: &mut [u8]) -> Result<usize, SessionError> {
        let State::Ready { pending_ping } = &mut self.state else {
            return Err(SessionError::State);
        };
        if pending_ping.is_some() {
            return Err(SessionError::State);
        }
        let mut token = [0; 8];
        getrandom::getrandom(&mut token).map_err(|_| SessionError::Entropy)?;
        let n = encode(0x12, &token, output).map_err(|_| SessionError::OutputTooSmall)?;
        *pending_ping = Some(token);
        Ok(n)
    }
}

// crypto_box v0.9.1 does not reject low-order public keys itself.
// Validate contributory X25519 before constructing the NaCl box.
fn make_box(raw_key: &[u8; 32], server: [u8; 32]) -> Result<([u8; 32], SalsaBox), SessionError> {
    let shared = Zeroizing::new(MontgomeryPoint(server).mul_clamped(*raw_key).to_bytes());
    if *shared == [0; 32] {
        return Err(SessionError::InvalidServerKey);
    }
    let private = SecretKey::from_bytes(*raw_key);
    let client_public = *private.public_key().as_bytes();
    let cipher = SalsaBox::new(&PublicKey::from(server), &private);
    Ok((client_public, cipher))
}

// Opaque handle owned by one worker, never shared with JS or other threads.
#[no_mangle]
pub extern "C" fn fiber_derp_session_create() -> usize {
    Box::into_raw(Box::new(Session::new())) as usize
}
#[no_mangle]
pub unsafe extern "C" fn fiber_derp_session_destroy(handle: usize) {
    if handle != 0 {
        drop(Box::from_raw(handle as *mut Session));
    }
}

#[no_mangle]
pub unsafe extern "C" fn fiber_derp_session_receive(
    handle: usize,
    input: *const u8,
    length: usize,
    output: *mut u8,
    capacity: usize,
    out_length: *mut usize,
) -> i32 {
    if handle == 0
        || input.is_null()
        || output.is_null()
        || out_length.is_null()
        || length > MAX_PAYLOAD + HEADER_LEN
        || capacity > MAX_PAYLOAD + HEADER_LEN
    {
        return SessionError::InvalidArgument as i32;
    }
    *out_length = 0;
    match (*(handle as *mut Session)).receive(
        std::slice::from_raw_parts(input, length),
        std::slice::from_raw_parts_mut(output, capacity),
    ) {
        Ok((event, len)) => {
            *out_length = len;
            event as i32
        }
        Err(error) => error as i32,
    }
}
#[no_mangle]
pub unsafe extern "C" fn fiber_derp_session_ready(handle: usize) -> i32 {
    if handle == 0 {
        return SessionError::InvalidArgument as i32;
    }
    (*(handle as *mut Session))
        .ready()
        .map(|_| 0)
        .unwrap_or_else(|e| e as i32)
}
#[no_mangle]
pub unsafe extern "C" fn fiber_derp_session_ping(
    handle: usize,
    output: *mut u8,
    capacity: usize,
) -> i32 {
    if handle == 0 || output.is_null() || capacity > MAX_PAYLOAD + HEADER_LEN {
        return SessionError::InvalidArgument as i32;
    }
    (*(handle as *mut Session))
        .ping(std::slice::from_raw_parts_mut(output, capacity))
        .map(|len| len as i32)
        .unwrap_or_else(|e| e as i32)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn frame(kind: u8, payload: &[u8]) -> Vec<u8> {
        let mut wire = vec![0; HEADER_LEN + payload.len()];
        encode(kind, payload, &mut wire).unwrap();
        wire
    }
    fn hex(s: &str) -> Vec<u8> {
        s.as_bytes()
            .chunks_exact(2)
            .map(|pair| u8::from_str_radix(std::str::from_utf8(pair).unwrap(), 16).unwrap())
            .collect()
    }
    #[test]
    fn libsodium_known_vector_and_wrong_key() {
        let alice = std::array::from_fn(|i| i as u8);
        let bob = SecretKey::from_bytes(std::array::from_fn(|i| i as u8 + 32));
        let (public, box_a) = make_box(&alice, *bob.public_key().as_bytes()).unwrap();
        assert_eq!(
            public.as_slice(),
            hex("8f40c5adb68f25624ae5b214ea767a6ec94d829d3d7b5e1ad1ba6f3e2138285f")
        );
        let nonce = std::array::from_fn::<_, 24, _>(|i| i as u8);
        let msg = b"DERP test vector";
        let encrypted = box_a.encrypt((&nonce).into(), msg.as_slice()).unwrap();
        assert_eq!(
            encrypted,
            hex("18c6a18ade5060d111db44b6b526a1b92797ed605c0c2ddc3553c09447de98e4")
        );
        let box_b = SalsaBox::new(&PublicKey::from(public), &bob);
        assert_eq!(
            box_b
                .decrypt((&nonce).into(), encrypted.as_slice())
                .unwrap(),
            msg
        );
        let wrong = SalsaBox::new(&PublicKey::from(public), &SecretKey::from_bytes([99; 32]));
        assert!(wrong
            .decrypt((&nonce).into(), encrypted.as_slice())
            .is_err());
        assert!(matches!(
            make_box(&alice, [0; 32]),
            Err(SessionError::InvalidServerKey)
        ));
        let mut low_order = [0; 32];
        low_order[0] = 1;
        assert!(matches!(
            make_box(&alice, low_order),
            Err(SessionError::InvalidServerKey)
        ));
    }

    #[test]
    fn handshake_state_stream_fragments_and_ping() {
        let server = SecretKey::from_bytes([42; 32]);
        let greeting = frame(
            1,
            &[
                b"DERP\xf0\x9f\x94\x91".as_slice(),
                server.public_key().as_bytes(),
            ]
            .concat(),
        );
        let mut session = Session::new();
        let mut output = [0; 1024];
        assert_eq!(session.ping(&mut output), Err(SessionError::State));
        for end in 0..greeting.len() {
            assert!(decode(&greeting[..end]).unwrap().is_none());
        }
        let (event, n) = session.receive(&greeting, &mut output).unwrap();
        assert_eq!(event, Event::ClientInfo);
        let client: [u8; 32] = output[5..37].try_into().unwrap();
        let server_box = SalsaBox::new(&PublicKey::from(client), &server);
        let nonce: &[u8; 24] = output[37..61].try_into().unwrap();
        assert_eq!(
            server_box.decrypt(nonce.into(), &output[61..n]).unwrap(),
            CLIENT_INFO
        );
        let response_nonce = [6; 24];
        let response = server_box
            .encrypt((&response_nonce).into(), b"{\"version\":2}".as_slice())
            .unwrap();
        let info = frame(
            3,
            &[response_nonce.as_slice(), response.as_slice()].concat(),
        );
        for end in 0..info.len() {
            assert!(decode(&info[..end]).unwrap().is_none());
        }
        let (event, n) = session.receive(&info, &mut output).unwrap();
        assert_eq!(event, Event::ServerInfo);
        assert_eq!(&output[..n], b"{\"version\":2}");
        assert_eq!(session.ping(&mut output), Err(SessionError::State));
        session.ready().unwrap();
        assert_eq!(
            session.receive(&frame(6, &[]), &mut output),
            Ok((Event::KeepAlive, 0))
        );
        assert_eq!(
            session.receive(&frame(0x09, &[0; 32]), &mut output),
            Ok((Event::Ignored, 0))
        );
        let n = session.ping(&mut output).unwrap();
        let pong = frame(0x13, &output[5..n]);
        assert_eq!(session.receive(&pong, &mut output), Ok((Event::Pong, 0)));
        assert_eq!(
            session.receive(&frame(0x12, b"12345678"), &mut output),
            Ok((Event::SendPong, 13))
        );
        assert_eq!(&output[..13], frame(0x13, b"12345678"));
        assert_eq!(
            session.receive(&greeting, &mut output),
            Err(SessionError::State)
        );
        assert!(matches!(session.state, State::Failed));
    }

    #[test]
    fn illegal_state_and_invalid_server_info_fail_closed() {
        let mut session = Session::new();
        let mut output = [0; 1024];
        assert_eq!(
            session.receive(&frame(6, &[]), &mut output),
            Err(SessionError::State)
        );
        assert!(matches!(session.state, State::Failed));
        let server = SecretKey::from_bytes([7; 32]);
        let mut session = Session::new();
        let greeting = frame(
            1,
            &[
                b"DERP\xf0\x9f\x94\x91".as_slice(),
                server.public_key().as_bytes(),
            ]
            .concat(),
        );
        session.receive(&greeting, &mut output).unwrap();
        assert_eq!(
            session.receive(&frame(3, &[0; 40]), &mut output),
            Err(SessionError::Open)
        );
        assert!(matches!(session.state, State::Failed));
    }
    #[test]
    fn relay_uses_registered_node_key_and_distinct_packet_events() {
        let sk = [7; 32];
        let server = SecretKey::from_bytes([42; 32]);
        let greeting = frame(
            1,
            &[
                b"DERP\xf0\x9f\x94\x91".as_slice(),
                server.public_key().as_bytes(),
            ]
            .concat(),
        );
        let mut relay = Session::new_relay(&sk);
        let mut out = [0; 4096];
        let (event, n) = relay.receive(&greeting, &mut out).unwrap();
        assert_eq!(event, Event::ClientInfo);
        let public = SecretKey::from_bytes(sk).public_key();
        assert_eq!(&out[HEADER_LEN..HEADER_LEN + 32], public.as_bytes());
        let nonce: &[u8; 24] = out[HEADER_LEN + 32..HEADER_LEN + 56].try_into().unwrap();
        let cipher = SalsaBox::new(&public, &server);
        let plain = cipher
            .decrypt(nonce.into(), &out[HEADER_LEN + 56..n])
            .unwrap();
        assert_eq!(plain, br#"{"version":2,"CanAckPings":true}"#);
        let nonce = [0; 24]; // fixed only for this synthetic fixture
        let body = cipher
            .encrypt((&nonce).into(), br#"{"version":2}"#.as_slice())
            .unwrap();
        let info = frame(3, &[nonce.as_slice(), body.as_slice()].concat());
        assert_eq!(relay.receive(&info, &mut out).unwrap().0, Event::ServerInfo);
        relay.ready().unwrap();
        assert_eq!(relay.preferred(&mut out).unwrap(), 6);
        assert_eq!(&out[..6], &frame(7, &[1]));
        let peer = [9; 32];
        let n = relay.send_packet(&peer, &[1; 148], &mut out).unwrap();
        assert_eq!(&out[..n], &frame(4, &[peer.as_slice(), &[1; 148]].concat()));
        let incoming = [peer.as_slice(), &[2; 92]].concat();
        assert_eq!(
            relay.receive(&frame(5, &incoming), &mut out).unwrap(),
            (Event::RecvPacket, incoming.len())
        );
        assert_eq!(&out[..incoming.len()], incoming.as_slice());
        let gone = [peer.as_slice(), &[1]].concat();
        assert_eq!(
            relay.receive(&frame(8, &gone), &mut out).unwrap(),
            (Event::PeerGone, 33)
        );
        assert_eq!(&out[..33], gone.as_slice());
    }
}
