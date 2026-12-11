use std::collections::VecDeque;

use smoltcp::phy::{Device, DeviceCapabilities, Medium, RxToken, TxToken};
use smoltcp::time::Instant;
use smoltcp::wire::Ipv4Packet;

use crate::{ERR_MSG_SIZE, ERR_PROTOCOL, ERR_WOULD_BLOCK};

pub(crate) const QUEUE_CAPACITY: usize = 64;
pub(crate) const MIN_MTU: u16 = 576;

/// A bounded, packet-oriented IPv4 device. The host supplies ingress and drains
/// egress; unlike Loopback, transmitted packets never become local ingress.
pub(crate) struct TunnelDevice {
    mtu: usize,
    rx: VecDeque<Vec<u8>>,
    tx: VecDeque<Vec<u8>>,
}

impl TunnelDevice {
    pub(crate) fn clear_queued_packets(&mut self) {
        self.rx.clear();
        self.tx.clear();
    }

    pub(crate) fn new(mtu: u16) -> Self {
        Self {
            mtu: usize::from(mtu),
            rx: VecDeque::with_capacity(QUEUE_CAPACITY),
            tx: VecDeque::with_capacity(QUEUE_CAPACITY),
        }
    }

    pub(crate) fn check_rx_len(&self, len: usize) -> Result<(), i32> {
        if len < 20 || len > self.mtu {
            return Err(ERR_MSG_SIZE);
        }
        if self.rx.len() >= QUEUE_CAPACITY {
            return Err(ERR_WOULD_BLOCK);
        }
        Ok(())
    }

    pub(crate) fn enqueue_rx(&mut self, packet: &[u8]) -> Result<(), i32> {
        self.check_rx_len(packet.len())?;
        let ipv4 = Ipv4Packet::new_checked(packet).map_err(|_| ERR_MSG_SIZE)?;
        if ipv4.version() != 4 || ipv4.header_len() < 20 {
            return Err(ERR_PROTOCOL);
        }
        if usize::from(ipv4.total_len()) != packet.len() {
            return Err(ERR_MSG_SIZE);
        }
        // The stack verifies the IP/transport checksums on poll.
        self.rx.push_back(packet.to_vec());
        Ok(())
    }

    pub(crate) fn tx_front(&self) -> Option<&[u8]> {
        self.tx.front().map(Vec::as_slice)
    }

    /// Queue a complete IPv4 packet for the host. Used only by the virtual
    /// resolver's bounded retransmissions; the queue cap is the existing one.
    pub(crate) fn enqueue_tx(&mut self, packet: &[u8]) -> Result<(), i32> {
        if packet.len() < 20 || packet.len() > self.mtu || self.tx.len() >= QUEUE_CAPACITY {
            return Err(ERR_WOULD_BLOCK);
        }
        self.tx.push_back(packet.to_vec());
        Ok(())
    }

    /// Replace the front egress packet after a resolver rewrite.
    pub(crate) fn replace_front(&mut self, packet: Vec<u8>) {
        if let Some(front) = self.tx.front_mut() {
            *front = packet;
        }
    }

    /// Returns whether draining this packet released TX backpressure.
    pub(crate) fn drain_tx(&mut self) -> bool {
        let was_full = self.tx.len() >= QUEUE_CAPACITY;
        self.tx.pop_front();
        was_full
    }
}

pub(crate) struct TunnelRxToken(Vec<u8>);

impl RxToken for TunnelRxToken {
    fn consume<R, F: FnOnce(&[u8]) -> R>(self, f: F) -> R {
        f(&self.0)
    }
}

pub(crate) struct TunnelTxToken<'a>(&'a mut VecDeque<Vec<u8>>);

impl TxToken for TunnelTxToken<'_> {
    fn consume<R, F: FnOnce(&mut [u8]) -> R>(self, len: usize, f: F) -> R {
        // smoltcp dispatch limits len to capabilities().max_transmission_unit.
        // Holding an exclusive queue borrow reserves the available packet slot.
        let mut packet = vec![0; len];
        let result = f(&mut packet);
        self.0.push_back(packet);
        result
    }
}

impl Device for TunnelDevice {
    type RxToken<'a> = TunnelRxToken;
    type TxToken<'a> = TunnelTxToken<'a>;

    fn capabilities(&self) -> DeviceCapabilities {
        let mut caps = DeviceCapabilities::default();
        caps.medium = Medium::Ip;
        caps.max_transmission_unit = self.mtu;
        // Default checksum capabilities compute and verify in software.
        caps
    }

    fn receive(&mut self, _timestamp: Instant) -> Option<(Self::RxToken<'_>, Self::TxToken<'_>)> {
        // Every RX token must have a corresponding TX token available for an
        // immediate response. Leave RX queued when egress is full.
        if self.tx.len() >= QUEUE_CAPACITY {
            return None;
        }
        let packet = self.rx.pop_front()?;
        Some((TunnelRxToken(packet), TunnelTxToken(&mut self.tx)))
    }

    fn transmit(&mut self, _timestamp: Instant) -> Option<Self::TxToken<'_>> {
        if self.tx.len() >= QUEUE_CAPACITY {
            return None;
        }
        Some(TunnelTxToken(&mut self.tx))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{
        fiber_netns_create_loopback, fiber_netns_create_tunnel, fiber_netns_destroy,
        fiber_netns_poll, fiber_netns_tunnel_rx, fiber_netns_tunnel_tx, fiber_tcp_stream_connect,
        fiber_tcp_stream_create, fiber_tcp_stream_state, ERR_INVALID_ARG, ERR_INVALID_STATE,
        ERR_NOT_FOUND,
    };
    use smoltcp::wire::{
        Icmpv4Message, Icmpv4Packet, IpAddress, IpProtocol, Ipv4Address, TcpPacket,
    };
    use std::ptr;

    const LOCAL: u32 = 0x64400002;
    const REMOTE: u32 = 0x64400001;
    const MTU: u16 = 1280;
    const IDENT: u16 = 0x1234;
    const PAYLOAD: &[u8] = b"tunnel echo";

    struct Namespace(u64);

    impl Namespace {
        fn new() -> Self {
            let handle = fiber_netns_create_tunnel(LOCAL, 24, MTU);
            assert_ne!(handle, 0);
            Self(handle)
        }

        fn rx(&self, packet: &[u8]) -> i32 {
            unsafe { fiber_netns_tunnel_rx(self.0, packet.as_ptr(), packet.len()) }
        }

        fn poll(&self, now: i64) {
            let mut delay = 0;
            assert_eq!(fiber_netns_poll(self.0, now, &mut delay), 0);
        }

        fn tx(&self, out: &mut [u8]) -> (i32, usize) {
            let mut len = usize::MAX;
            let rc =
                unsafe { fiber_netns_tunnel_tx(self.0, out.as_mut_ptr(), out.len(), &mut len) };
            (rc, len)
        }
    }

    impl Drop for Namespace {
        fn drop(&mut self) {
            fiber_netns_destroy(self.0);
        }
    }

    // Construct the request wire bytes independently of the device under test.
    fn checksum(data: &[u8]) -> u16 {
        let mut sum = 0u32;
        for chunk in data.chunks(2) {
            sum += u32::from(u16::from_be_bytes([chunk[0], *chunk.get(1).unwrap_or(&0)]));
        }
        while sum > u32::from(u16::MAX) {
            sum = (sum & 0xffff) + (sum >> 16);
        }
        !(sum as u16)
    }

    fn echo_request(seq: u16) -> Vec<u8> {
        let mut bytes = vec![0; 28 + PAYLOAD.len()];
        let length = bytes.len() as u16;
        bytes[0] = 0x45;
        bytes[2..4].copy_from_slice(&length.to_be_bytes());
        bytes[8] = 64;
        bytes[9] = 1;
        bytes[12..16].copy_from_slice(&REMOTE.to_be_bytes());
        bytes[16..20].copy_from_slice(&LOCAL.to_be_bytes());
        let ip_checksum = checksum(&bytes[..20]);
        bytes[10..12].copy_from_slice(&ip_checksum.to_be_bytes());
        bytes[20] = 8; // Echo request
        bytes[24..26].copy_from_slice(&IDENT.to_be_bytes());
        bytes[26..28].copy_from_slice(&seq.to_be_bytes());
        bytes[28..].copy_from_slice(PAYLOAD);
        let icmp_checksum = checksum(&bytes[20..]);
        bytes[22..24].copy_from_slice(&icmp_checksum.to_be_bytes());
        bytes
    }

    fn assert_reply(bytes: &[u8], seq: u16) {
        let ip = Ipv4Packet::new_checked(bytes).unwrap();
        assert_eq!(ip.src_addr(), Ipv4Address::from(LOCAL.to_be_bytes()));
        assert_eq!(ip.dst_addr(), Ipv4Address::from(REMOTE.to_be_bytes()));
        assert_eq!(usize::from(ip.total_len()), bytes.len());
        assert!(ip.verify_checksum());
        assert_eq!(checksum(&bytes[..usize::from(ip.header_len())]), 0);
        let icmp = Icmpv4Packet::new_checked(ip.payload()).unwrap();
        assert_eq!(icmp.msg_type(), Icmpv4Message::EchoReply);
        assert_eq!(icmp.msg_code(), 0);
        assert_eq!(icmp.echo_ident(), IDENT);
        assert_eq!(icmp.echo_seq_no(), seq);
        assert_eq!(icmp.data(), PAYLOAD);
        assert!(icmp.verify_checksum());
        assert_eq!(checksum(ip.payload()), 0);
    }

    #[test]
    fn icmp_echo_round_trip_with_software_checksums() {
        let ns = Namespace::new();
        let request = echo_request(7);
        assert_eq!(ns.rx(&request), 0);
        ns.poll(1);
        let mut out = [0; MTU as usize];
        let (rc, len) = ns.tx(&mut out);
        assert_eq!(rc, 1);
        assert_reply(&out[..len], 7);
        assert_eq!(ns.tx(&mut out), (0, 0));
    }

    #[test]
    fn tunnel_connect_without_listener_emits_external_tcp_syn() {
        let ns = Namespace::new();
        // This namespace has only 100.64.0.2/24 and no local listener.
        // Raw-IP dispatch must work even for a destination outside that subnet.
        let external: u32 = 0x01010101;
        let stream = fiber_tcp_stream_create(ns.0);
        assert_ne!(stream, 0);
        assert_eq!(fiber_tcp_stream_connect(ns.0, stream, external, 80), 0);

        ns.poll(1);
        let mut out = [0; MTU as usize];
        let (rc, len) = ns.tx(&mut out);
        assert_eq!(rc, 1);
        let ip = Ipv4Packet::new_checked(&out[..len]).unwrap();
        assert_eq!(ip.src_addr(), Ipv4Address::from(LOCAL.to_be_bytes()));
        assert_eq!(ip.dst_addr(), Ipv4Address::from(external.to_be_bytes()));
        assert_eq!(usize::from(ip.total_len()), len);
        assert_eq!(ip.next_header(), IpProtocol::Tcp);
        assert!(ip.verify_checksum());
        let tcp = TcpPacket::new_checked(ip.payload()).unwrap();
        assert_ne!(tcp.src_port(), 0);
        assert_eq!(tcp.dst_port(), 80);
        assert!(tcp.syn());
        assert!(!tcp.ack());
        assert!(tcp.payload().is_empty());
        assert!(tcp.verify_checksum(
            &IpAddress::Ipv4(ip.src_addr()),
            &IpAddress::Ipv4(ip.dst_addr())
        ));
        println!(
            "tunnel_tx: IPv4 TCP SYN {}:{} -> {}:{}, {} bytes",
            ip.src_addr(),
            tcp.src_port(),
            ip.dst_addr(),
            tcp.dst_port(),
            len
        );
        assert_eq!(ns.tx(&mut out), (0, 0));
    }

    #[test]
    fn loopback_connect_without_listener_retains_protocol_error() {
        let ns = Namespace(fiber_netns_create_loopback(0x0a580002, 24));
        assert_ne!(ns.0, 0);
        let stream = fiber_tcp_stream_create(ns.0);
        assert_ne!(stream, 0);
        assert_eq!(
            fiber_tcp_stream_connect(ns.0, stream, 0x7f000001, 80),
            ERR_PROTOCOL
        );
        assert_eq!(fiber_tcp_stream_state(ns.0, stream), 0); // Closed, no SYN.
        ns.poll(1);
        assert_eq!(fiber_tcp_stream_state(ns.0, stream), 0);
    }

    #[test]
    fn rx_rejects_invalid_size_and_ipv4_header() {
        let ns = Namespace::new();
        assert_eq!(ns.rx(&vec![0; MTU as usize + 1]), ERR_MSG_SIZE);
        assert_eq!(ns.rx(&[0; 19]), ERR_MSG_SIZE);
        let mut bad = echo_request(1);
        bad[0] = 0x65;
        assert_eq!(ns.rx(&bad), ERR_PROTOCOL);
        bad[0] = 0x44;
        assert_eq!(ns.rx(&bad), ERR_PROTOCOL);
        let mut trailing = echo_request(1);
        trailing.push(0);
        assert_eq!(ns.rx(&trailing), ERR_MSG_SIZE);
        assert_eq!(ns.rx(&echo_request(2)), 0);
        ns.poll(1);
        let mut out = [0; MTU as usize];
        let (rc, len) = ns.tx(&mut out);
        assert_eq!(rc, 1);
        assert_reply(&out[..len], 2);
    }

    #[test]
    fn rx_and_tx_backpressure_drain_and_resume_in_order() {
        let ns = Namespace::new();
        for seq in 0..QUEUE_CAPACITY {
            assert_eq!(ns.rx(&echo_request(seq as u16)), 0);
        }
        assert_eq!(ns.rx(&echo_request(1000)), ERR_WOULD_BLOCK);
        ns.poll(1); // RX drained, TX full.
        for seq in QUEUE_CAPACITY..2 * QUEUE_CAPACITY {
            assert_eq!(ns.rx(&echo_request(seq as u16)), 0);
        }
        ns.poll(2); // TX full: RX must remain queued.
        assert_eq!(ns.rx(&echo_request(1000)), ERR_WOULD_BLOCK);

        let mut out = [0; MTU as usize];
        for seq in 0..QUEUE_CAPACITY {
            let (rc, len) = ns.tx(&mut out);
            assert_eq!(rc, 1);
            assert_reply(&out[..len], seq as u16);
        }
        assert_eq!(ns.tx(&mut out), (0, 0));
        ns.poll(3);
        assert_eq!(ns.rx(&echo_request(1000)), 0); // RX slots available again.
        for seq in QUEUE_CAPACITY..2 * QUEUE_CAPACITY {
            let (rc, len) = ns.tx(&mut out);
            assert_eq!(rc, 1);
            assert_reply(&out[..len], seq as u16);
        }
        ns.poll(4);
        let (rc, len) = ns.tx(&mut out);
        assert_eq!(rc, 1);
        assert_reply(&out[..len], 1000);
        assert_eq!(ns.tx(&mut out), (0, 0));
    }

    #[test]
    fn tx_small_buffer_does_not_consume_packet() {
        let ns = Namespace::new();
        assert_eq!(ns.rx(&echo_request(8)), 0);
        ns.poll(1);
        let mut small = [0xa5; 8];
        let (rc, length) = ns.tx(&mut small);
        assert_eq!(rc, ERR_MSG_SIZE);
        assert_eq!(length, 28 + PAYLOAD.len());
        assert_eq!(small, [0xa5; 8]);
        let mut out = [0; MTU as usize];
        let (rc, len) = ns.tx(&mut out);
        assert_eq!(rc, 1);
        assert_eq!(len, length);
        assert_reply(&out[..len], 8);
        assert_eq!(ns.tx(&mut out), (0, 0));
    }

    #[test]
    fn invalid_ffi_arguments_and_wrong_device_are_errors() {
        let ns = Namespace::new();
        let loopback = Namespace(fiber_netns_create_loopback(0x0a580002, 24));
        assert_ne!(loopback.0, 0);
        let packet = echo_request(1);
        let mut out = [0; MTU as usize];
        let mut len = 0;
        unsafe {
            assert_eq!(
                fiber_netns_tunnel_rx(0, packet.as_ptr(), packet.len()),
                ERR_NOT_FOUND
            );
            assert_eq!(
                fiber_netns_tunnel_rx(loopback.0, packet.as_ptr(), packet.len()),
                ERR_INVALID_STATE
            );
            assert_eq!(
                fiber_netns_tunnel_rx(ns.0, ptr::null(), packet.len()),
                ERR_INVALID_ARG
            );
            // Oversized lengths must be rejected before creating a foreign slice.
            assert_eq!(
                fiber_netns_tunnel_rx(ns.0, packet.as_ptr(), usize::MAX),
                ERR_MSG_SIZE
            );
            assert_eq!(
                fiber_netns_tunnel_tx(0, out.as_mut_ptr(), out.len(), &mut len),
                ERR_NOT_FOUND
            );
            assert_eq!(
                fiber_netns_tunnel_tx(loopback.0, out.as_mut_ptr(), out.len(), &mut len),
                ERR_INVALID_STATE
            );
            assert_eq!(
                fiber_netns_tunnel_tx(ns.0, ptr::null_mut(), out.len(), &mut len),
                ERR_INVALID_ARG
            );
            assert_eq!(
                fiber_netns_tunnel_tx(ns.0, out.as_mut_ptr(), out.len(), ptr::null_mut()),
                ERR_INVALID_ARG
            );
            assert_eq!(
                fiber_netns_tunnel_tx(ns.0, out.as_mut_ptr(), usize::MAX, &mut len),
                ERR_INVALID_ARG
            );
        }
        assert_eq!(ns.tx(&mut out), (0, 0));
    }

    #[test]
    fn invalid_tunnel_config_is_rejected() {
        assert_eq!(fiber_netns_create_tunnel(LOCAL, 33, MTU), 0);
        assert_eq!(fiber_netns_create_tunnel(LOCAL, 24, MIN_MTU - 1), 0);
        assert_eq!(fiber_netns_create_tunnel(0, 24, MTU), 0);
        assert_eq!(fiber_netns_create_tunnel(0xe0000001, 24, MTU), 0);
        assert_eq!(fiber_netns_create_tunnel(u32::MAX, 24, MTU), 0);
    }
}
