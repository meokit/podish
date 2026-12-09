//! Sans-I/O DERP v2 framing. Login and cryptography are deliberately separate.
//! Wire format: https://github.com/tailscale/tailscale/blob/main/derp/derp.go

pub(super) const HEADER_LEN: usize = 5;
pub(super) const MAX_PAYLOAD: usize = 1 << 20;
const MAX_PACKET: usize = 64 << 10;
const KEY_LEN: usize = 32;
const SERVER_MAGIC: &[u8] = b"DERP\xf0\x9f\x94\x91";

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum FrameType {
    ServerKey,
    ClientInfo,
    ServerInfo,
    SendPacket,
    RecvPacket,
    KeepAlive,
    Ping,
    Pong,
    Unknown(u8),
}

impl From<u8> for FrameType {
    fn from(value: u8) -> Self {
        match value {
            1 => Self::ServerKey,
            2 => Self::ClientInfo,
            3 => Self::ServerInfo,
            4 => Self::SendPacket,
            5 => Self::RecvPacket,
            6 => Self::KeepAlive,
            0x12 => Self::Ping,
            0x13 => Self::Pong,
            other => Self::Unknown(other),
        }
    }
}

#[derive(Debug, PartialEq, Eq)]
pub(super) struct FrameHeader {
    pub(super) kind: FrameType,
    length: usize,
}

#[derive(Debug, PartialEq, Eq)]
pub(super) enum Error {
    Length,
    Magic,
}

impl FrameHeader {
    fn new(kind: u8, length: usize) -> Result<Self, Error> {
        let kind = FrameType::from(kind);
        let valid = length <= MAX_PAYLOAD
            && match kind {
                FrameType::ServerKey | FrameType::ServerInfo => length >= 40,
                FrameType::ClientInfo => length >= 72,
                FrameType::SendPacket | FrameType::RecvPacket => {
                    (KEY_LEN..=KEY_LEN + MAX_PACKET).contains(&length)
                }
                FrameType::KeepAlive => length == 0,
                FrameType::Ping | FrameType::Pong => length == 8,
                FrameType::Unknown(_) => true,
            };
        if !valid {
            return Err(Error::Length);
        }
        Ok(Self { kind, length })
    }

    fn validate_payload(&self, payload: &[u8]) -> Result<(), Error> {
        if self.kind == FrameType::ServerKey && !payload.starts_with(SERVER_MAGIC) {
            return Err(Error::Magic);
        }
        Ok(())
    }
}

// Incomplete input consumes nothing; caller keeps the prefix and appends bytes.
// Unknown payloads are skipped, never copied out or interpreted.
pub(super) fn decode(bytes: &[u8]) -> Result<Option<(FrameHeader, usize)>, Error> {
    if bytes.len() < HEADER_LEN {
        return Ok(None);
    }
    let header = FrameHeader::new(
        bytes[0],
        u32::from_be_bytes(bytes[1..5].try_into().unwrap()) as usize,
    )?;
    let consumed = HEADER_LEN + header.length;
    if bytes.len() < consumed {
        return Ok(None);
    }
    header.validate_payload(&bytes[HEADER_LEN..consumed])?;
    Ok(Some((header, consumed)))
}

pub(super) fn encode(kind: u8, payload: &[u8], output: &mut [u8]) -> Result<usize, Error> {
    let header = FrameHeader::new(kind, payload.len())?;
    header.validate_payload(payload)?;
    let length = HEADER_LEN + payload.len();
    if output.len() < length {
        return Err(Error::Length);
    }
    output[0] = kind;
    output[1..5].copy_from_slice(&(payload.len() as u32).to_be_bytes());
    output[HEADER_LEN..length].copy_from_slice(payload);
    Ok(length)
}

/// Decode one frame. Returns bytes consumed, 0 for incomplete or -5 on
/// malformed input. A complete unknown frame returns type 0 (skip).
/// The caller owns the input buffer; no payload allocation or retained pointer.
#[no_mangle]
pub unsafe extern "C" fn fiber_derp_frame_decode(
    input: *const u8,
    len: usize,
    kind: *mut u8,
) -> i32 {
    if input.is_null() || kind.is_null() || len > MAX_PAYLOAD + HEADER_LEN {
        return -1;
    }
    let bytes = std::slice::from_raw_parts(input, len);
    match decode(bytes) {
        Ok(Some((header, consumed))) => {
            *kind = if matches!(header.kind, FrameType::Unknown(_)) {
                0
            } else {
                bytes[0]
            };
            consumed as i32
        }
        Ok(None) => 0,
        Err(_) => -5,
    }
}

/// Encode one frame into caller-owned, non-overlapping output storage.
#[no_mangle]
pub unsafe extern "C" fn fiber_derp_frame_encode(
    kind: u8,
    payload: *const u8,
    len: usize,
    output: *mut u8,
    capacity: usize,
) -> i32 {
    if len > MAX_PAYLOAD
        || (len != 0 && payload.is_null())
        || output.is_null()
        || capacity > MAX_PAYLOAD + HEADER_LEN
    {
        return -1;
    }
    let payload = if len == 0 {
        &[]
    } else {
        std::slice::from_raw_parts(payload, len)
    };
    let output = std::slice::from_raw_parts_mut(output, capacity);
    encode(kind, payload, output)
        .map(|n| n as i32)
        .unwrap_or(-5)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn wire(kind: u8, payload: &[u8]) -> Vec<u8> {
        let mut out = vec![0; HEADER_LEN + payload.len()];
        assert_eq!(encode(kind, payload, &mut out), Ok(out.len()));
        out
    }

    #[test]
    fn round_trip_all_and_big_endian_header() {
        let server_key = [SERVER_MAGIC, &[7; 32]].concat();
        for (kind, payload) in [
            (1, server_key),
            (2, vec![3; 72]),
            (3, vec![4; 40]),
            (4, vec![1; 300]),
            (5, vec![2; 64]),
            (6, vec![]),
            (0x12, vec![5; 8]),
            (0x13, vec![6; 8]),
        ] {
            let bytes = wire(kind, &payload);
            assert_eq!(&bytes[1..5], &(payload.len() as u32).to_be_bytes());
            assert_eq!(
                decode(&bytes),
                Ok(Some((
                    FrameHeader {
                        kind: kind.into(),
                        length: payload.len()
                    },
                    bytes.len()
                )))
            );
            assert_eq!(&bytes[HEADER_LEN..], payload.as_slice());
            for n in 0..bytes.len() {
                assert_eq!(decode(&bytes[..n]), Ok(None));
            }
        }
    }

    #[test]
    fn invalid_lengths_and_magic_rejected_before_allocation() {
        for (kind, len) in [
            (1, 39),
            (2, 71),
            (3, 39),
            (4, 31),
            (5, 65569),
            (6, 1),
            (0x12, 7),
            (0x13, 9),
            (0xfe, 1048577),
        ] {
            let mut hdr = [kind, 0, 0, 0, 0];
            hdr[1..].copy_from_slice(&(len as u32).to_be_bytes());
            assert_eq!(decode(&hdr), Err(Error::Length));
        }
        let mut out = [0; 45];
        assert_eq!(encode(1, &[0; 40], &mut out), Err(Error::Magic));
        assert_eq!(encode(0x12, &[0; 8], &mut out[..12]), Err(Error::Length));
    }

    #[test]
    fn unknown_then_known_stream_resynchronizes() {
        let mut bytes = wire(0x99, &[8; 17]);
        let split = bytes.len();
        bytes.extend(wire(0x13, b"12345678"));
        let (header, consumed) = decode(&bytes).unwrap().unwrap();
        assert_eq!(header.kind, FrameType::Unknown(0x99));
        assert_eq!(consumed, split);
        assert_eq!(
            decode(&bytes[consumed..]).unwrap().unwrap().0.kind,
            FrameType::Pong
        );
        let mut kind = 42;
        assert_eq!(
            unsafe { fiber_derp_frame_decode(bytes.as_ptr(), bytes.len(), &mut kind) },
            split as i32
        );
        assert_eq!(kind, 0);
    }
}
