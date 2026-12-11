//! Minimal bounded single-active-stream HTTP/2 diagnostic client.
//! HPACK/Huffman are delegated to httlib-hpack.
use super::Result;
use httlib_hpack::{Decoder, Encoder};
use zeroize::Zeroize;

const MAX_FRAME: usize = 16384;
const MAX_HEADER: usize = 64 * 1024;
const MAX_BODY: usize = 8 << 20;
const EARLY_MAGIC: &[u8] = b"\xff\xff\xffTS";

pub(super) fn frame(kind: u8, flags: u8, stream: u32, payload: &[u8]) -> Vec<u8> {
    let len = (payload.len() as u32).to_be_bytes();
    let mut out = Vec::with_capacity(9 + payload.len());
    out.extend_from_slice(&len[1..]);
    out.push(kind);
    out.push(flags);
    out.extend_from_slice(&stream.to_be_bytes());
    out.extend_from_slice(payload);
    out
}
#[derive(Default)]
pub(super) struct Response {
    pub status: u16,
    pub body: Vec<u8>,
    pub ended: bool,
}
pub(super) struct H2Client {
    authority: String,
    incoming: Vec<u8>,
    outgoing: Vec<u8>,
    early_checked: bool,
    settings: bool,
    decoder: Decoder<'static>,
    encoder: Encoder<'static>,
    stream: u32,
    response: Option<Response>,
    header_block: Vec<u8>,
    continuation: bool,
    header_end_stream: bool,
    conn_window: i64,
    stream_window: i64,
    initial_window: i64,
}
impl H2Client {
    pub fn new() -> Self {
        Self::with_authority("localhost:18443")
    }
    pub fn with_authority(authority: &str) -> Self {
        let mut outgoing = b"PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n".to_vec();
        // SETTINGS_ENABLE_PUSH=0. Default max frame 16KiB, header table 4096.
        outgoing.extend(frame(4, 0, 0, &[0, 2, 0, 0, 0, 0]));
        Self {
            authority: authority.to_owned(),
            incoming: vec![],
            outgoing,
            early_checked: false,
            settings: false,
            decoder: Decoder::with_dynamic_size(4096),
            encoder: Encoder::with_dynamic_size(0),
            stream: 0,
            response: None,
            header_block: vec![],
            continuation: false,
            header_end_stream: false,
            conn_window: 65535,
            stream_window: 65535,
            initial_window: 65535,
        }
    }
    pub fn take_output(&mut self) -> Vec<u8> {
        std::mem::take(&mut self.outgoing)
    }
    pub fn settings_received(&self) -> bool {
        self.settings
    }
    pub fn response(&self) -> Option<&Response> {
        self.response.as_ref()
    }
    pub fn has_pending_input(&self) -> bool {
        !self.incoming.is_empty() || self.continuation
            || self.response.as_ref().is_some_and(|r| !r.body.is_empty())
    }
    pub fn consume_response_bytes(&mut self, count: usize) {
        if let Some(r) = self.response.as_mut() {
            r.body.drain(..count);
        }
    }
    pub fn clear_response_body(&mut self) {
        if let Some(r) = self.response.as_mut() {
            r.body.zeroize();
        }
    }
    pub fn request(&mut self, path: &str, body: &[u8]) -> Result<()> {
        self.request_with_node(path, body, None)
    }

    // Tailscale's coordination server uses Ts-Lb for node-affine routing.
    // Only send our public node key, never the authorization URL or key.
    pub fn request_with_node(
        &mut self,
        path: &str,
        body: &[u8],
        node_key: Option<&str>,
    ) -> Result<()> {
        if !self.settings || self.response.as_ref().is_some_and(|r| !r.ended) {
            return Err("H2 not ready or stream active".into());
        }
        if body.len() > MAX_FRAME
            || body.len() as i64 > self.conn_window
            || body.len() as i64 > self.initial_window
        {
            return Err("H2 request exceeds send window".into());
        }
        self.stream = self
            .stream
            .checked_add(if self.stream == 0 { 1 } else { 2 })
            .filter(|s| *s < 0x80000000)
            .ok_or("stream ID")?;
        self.response = Some(Response::default());
        self.stream_window = self.initial_window;
        let length = body.len().to_string();
        let mut block = Vec::new();
        for (n, v) in [
            (":method", "POST"),
            (":scheme", "https"),
            (":authority", &self.authority),
            (":path", path),
            ("content-type", "application/json"),
            ("content-length", &length),
        ] {
            self.encoder
                .encode(
                    (
                        n.as_bytes().to_vec(),
                        v.as_bytes().to_vec(),
                        Encoder::NEVER_INDEXED,
                    ),
                    &mut block,
                )
                .map_err(|e| format!("HPACK encode {e:?}"))?;
        }
        if let Some(key) = node_key {
            self.encoder
                .encode(
                    (
                        b"ts-lb".to_vec(),
                        key.as_bytes().to_vec(),
                        Encoder::NEVER_INDEXED,
                    ),
                    &mut block,
                )
                .map_err(|e| format!("HPACK encode {e:?}"))?;
        }
        self.outgoing.extend(frame(1, 4, self.stream, &block));
        self.outgoing.extend(frame(0, 1, self.stream, body));
        self.conn_window -= body.len() as i64;
        self.stream_window -= body.len() as i64;
        Ok(())
    }
    pub fn feed(&mut self, data: &[u8]) -> Result<()> {
        if data.len() > MAX_BODY - self.incoming.len() {
            return Err("H2 input cap".into());
        }
        self.incoming.extend_from_slice(data);
        if !self.early_checked {
            if self.incoming.len() < 9 {
                return Ok(());
            }
            if self.incoming.starts_with(EARLY_MAGIC) {
                let len = u32::from_be_bytes(self.incoming[5..9].try_into().unwrap()) as usize;
                if len > MAX_HEADER {
                    return Err("TS2021 early payload cap".into());
                }
                if self.incoming.len() < 9 + len {
                    return Ok(());
                }
                // EarlyNoise includes a challenge; no use for this qualification.
                self.incoming.drain(..9 + len);
            }
            self.early_checked = true;
        }
        while self.incoming.len() >= 9 {
            let len = u32::from_be_bytes([0, self.incoming[0], self.incoming[1], self.incoming[2]])
                as usize;
            if len > MAX_FRAME {
                return Err("H2 frame size".into());
            }
            if self.incoming.len() < 9 + len {
                break;
            }
            let kind = self.incoming[3];
            let flags = self.incoming[4];
            let stream = u32::from_be_bytes(self.incoming[5..9].try_into().unwrap()) & 0x7fff_ffff;
            let payload = self.incoming[9..9 + len].to_vec();
            self.incoming.drain(..9 + len);
            if self.continuation && (kind != 9 || stream != self.stream) {
                return Err("H2 expected CONTINUATION".into());
            }
            self.handle(kind, flags, stream, &payload)?;
        }
        Ok(())
    }
    fn handle(&mut self, kind: u8, flags: u8, stream: u32, p: &[u8]) -> Result<()> {
        match kind {
            4 => {
                if stream != 0 || (flags & 1 != 0 && !p.is_empty()) || p.len() % 6 != 0 {
                    return Err("H2 invalid SETTINGS".into());
                }
                if flags & 1 != 0 {
                    return Ok(());
                }
                for item in p.chunks_exact(6) {
                    let key = u16::from_be_bytes([item[0], item[1]]);
                    let val = u32::from_be_bytes(item[2..6].try_into().unwrap());
                    if key == 4 {
                        if val > 0x7fff_ffff {
                            return Err("H2 initial window".into());
                        }
                        self.stream_window += val as i64 - self.initial_window;
                        self.initial_window = val as i64;
                    }
                }
                self.settings = true;
                self.outgoing.extend(frame(4, 1, 0, &[]));
            }
            8 => {
                if p.len() != 4 {
                    return Err("H2 invalid WINDOW_UPDATE".into());
                }
                let n = u32::from_be_bytes(p.try_into().unwrap()) & 0x7fff_ffff;
                if n == 0 {
                    return Err("H2 zero WINDOW_UPDATE".into());
                }
                let target = if stream == 0 {
                    &mut self.conn_window
                } else if stream == self.stream {
                    &mut self.stream_window
                } else {
                    return Ok(());
                };
                *target += n as i64;
                if *target > 0x7fff_ffff {
                    return Err("H2 window overflow".into());
                }
            }
            6 => {
                if stream != 0 || p.len() != 8 {
                    return Err("H2 invalid PING".into());
                }
                if flags & 1 == 0 {
                    self.outgoing.extend(frame(6, 1, 0, p));
                }
            }
            1 | 9 => {
                if stream != self.stream || self.response.is_none() {
                    return Err("H2 unexpected HEADERS".into());
                }
                if kind == 9 && !self.continuation {
                    return Err("H2 unsolicited CONTINUATION".into());
                }
                let mut part = p;
                if kind == 1 {
                    self.header_end_stream = flags & 1 != 0;
                    part = unpad(p, flags)?;
                    if flags & 0x20 != 0 {
                        part = part.get(5..).ok_or("H2 HEADERS priority")?;
                    }
                }
                if part.len() > MAX_HEADER - self.header_block.len() {
                    return Err("H2 header cap".into());
                }
                self.header_block.extend_from_slice(part);
                self.continuation = flags & 4 == 0;
                if !self.continuation {
                    let mut decoded = Vec::new();
                    self.decoder
                        .decode(&mut self.header_block, &mut decoded)
                        .map_err(|e| format!("HPACK decode {e:?}"))?;
                    let r = self.response.as_mut().unwrap();
                    for (name, value, _) in decoded {
                        if name == b":status" {
                            if r.status != 0 {
                                return Err("H2 duplicate status".into());
                            }
                            r.status = std::str::from_utf8(&value)
                                .map_err(|_| "H2 status utf8")?
                                .parse()
                                .map_err(|_| "H2 status value")?;
                        }
                    }
                    if r.status == 0 {
                        return Err("H2 missing status".into());
                    }
                    if self.header_end_stream {
                        r.ended = true;
                    }
                }
            }
            0 => {
                if stream != self.stream {
                    return Err("H2 unexpected DATA".into());
                }
                let r = self.response.as_mut().ok_or("H2 no response")?;
                if r.status == 0 || r.ended {
                    return Err("H2 DATA before headers/after end".into());
                }
                let data = unpad(p, flags)?;
                if data.len() > MAX_BODY - r.body.len() {
                    return Err("H2 response cap".into());
                }
                r.body.extend_from_slice(data);
                if flags & 1 != 0 {
                    r.ended = true;
                }
                if !p.is_empty() {
                    let delta = (p.len() as u32).to_be_bytes();
                    self.outgoing.extend(frame(8, 0, 0, &delta));
                    if !r.ended {
                        self.outgoing.extend(frame(8, 0, stream, &delta));
                    }
                }
            }
            3 | 7 => return Err(format!("H2 peer terminated frame type={kind}")),
            5 => return Err("H2 unexpected PUSH_PROMISE".into()),
            _ => {} // PRIORITY and extension frames have no action for this probe.
        }
        Ok(())
    }
}
fn unpad(p: &[u8], flags: u8) -> Result<&[u8]> {
    if flags & 8 == 0 {
        return Ok(p);
    }
    let n = *p.first().ok_or("H2 pad length")? as usize;
    if n >= p.len() {
        return Err("H2 invalid padding".into());
    }
    Ok(&p[1..p.len() - n])
}
pub(super) fn fixture_response(body: &[u8]) -> Result<Vec<u8>> {
    let mut enc = Encoder::default();
    let mut h = Vec::new();
    enc.encode(
        (b":status".to_vec(), b"200".to_vec(), Encoder::BEST_FORMAT),
        &mut h,
    )
    .map_err(|e| format!("{e:?}"))?;
    enc.encode(
        (
            b"content-type".to_vec(),
            b"application/json".to_vec(),
            Encoder::HUFFMAN_VALUE,
        ),
        &mut h,
    )
    .map_err(|e| format!("{e:?}"))?;
    let mut out = frame(1, 4, 1, &h);
    out.extend(frame(0, 1, 1, body));
    Ok(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn split_early_payload_settings_and_hpack_response() {
        let mut h = H2Client::new();
        assert!(h.take_output().starts_with(b"PRI * HTTP/2.0"));
        let mut initial = EARLY_MAGIC.to_vec();
        initial.extend(3u32.to_be_bytes());
        initial.extend(b"abc");
        initial.extend(frame(4, 0, 0, &[]));
        for byte in initial {
            h.feed(&[byte]).unwrap();
        }
        assert!(h.settings_received());
        assert_eq!(h.take_output(), frame(4, 1, 0, &[]));
        h.request("/machine/register", b"{}").unwrap();
        assert!(h.request("/machine/map", b"{}").is_err());
        h.take_output();
        let reply = fixture_response(br#"{"MachineAuthorized":true}"#).unwrap();
        for chunk in reply.chunks(3) {
            h.feed(chunk).unwrap();
        }
        let r = h.response().unwrap();
        assert_eq!(r.status, 200);
        assert!(r.ended);
        assert_eq!(r.body, br#"{"MachineAuthorized":true}"#);
        let body_len = r.body.len() as u32;
        assert_eq!(h.take_output(), frame(8, 0, 0, &body_len.to_be_bytes()));
        h.request("/machine/map", b"{}").unwrap();
        assert!(h.feed(&frame(9, 4, 3, b"bad")).is_err());
    }
}
