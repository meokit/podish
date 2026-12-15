use std::collections::{HashMap, HashSet, VecDeque};
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::ptr;
use std::sync::atomic::{AtomicU64, AtomicBool, Ordering};
use std::sync::{Mutex, OnceLock};

use smoltcp::iface::{Config, Interface, SocketHandle, SocketSet};
use smoltcp::phy::Device;
use smoltcp::socket::icmp::{self, Socket as IcmpSocket};
use smoltcp::socket::tcp::{self, Socket as TcpSocket, SocketBuffer as TcpSocketBuffer, State as TcpState};
use smoltcp::socket::udp::{
    PacketBuffer as UdpPacketBuffer, PacketMetadata as UdpPacketMetadata, Socket as UdpSocket,
};
use smoltcp::time::{Duration, Instant};
use smoltcp::wire::{HardwareAddress, IpAddress, IpCidr, IpEndpoint, IpListenEndpoint, Ipv4Address};

mod checkpoint_loopback;
use checkpoint_loopback::CheckpointLoopback;

mod acl;
mod control;
mod derp;
mod dns;
mod derp_session;
mod tailnet;
mod native_tailnet;
mod tunnel;
mod wg;
use tunnel::TunnelDevice;

type NotifyCallback = extern "C" fn(usize);

const TCP_BUFFER_SIZE: usize = 16 * 1024;
pub(crate) const UDP_BUFFER_SIZE: usize = 16 * 1024;
const UDP_METADATA_COUNT: usize = 16;
const MIN_SOCKET_BUFFER_SIZE: usize = 1024;
const MAX_SOCKET_BUFFER_SIZE: usize = 16 * 1024 * 1024;
pub(crate) const ERR_INVALID_ARG: i32 = -1;
const ERR_NOT_FOUND: i32 = -2;
const ERR_INVALID_STATE: i32 = -3;
pub(crate) const ERR_WOULD_BLOCK: i32 = -4;
const ERR_PROTOCOL: i32 = -5;
pub(crate) const ERR_ADDR_IN_USE: i32 = -6;
pub(crate) const ERR_MSG_SIZE: i32 = -7;
pub(crate) const ERR_NOT_SUPPORTED: i32 = -95;

#[derive(Clone)]
enum SocketObject {
    TcpStream(TcpStreamObject),
    TcpListener(TcpListenerObject),
    UdpSocket(UdpSocketObject),
    IcmpSocket(IcmpSocketObject),
}

#[derive(Clone, Copy)]
struct TcpStreamObject {
    handle: SocketHandle,
    local_port: Option<u16>,
    is_accepted: bool,
}

#[derive(Clone)]
struct TcpListenerObject {
    handle: SocketHandle,
    local_port: Option<u16>,
    backlog: usize,
    pending_accepts: VecDeque<u64>,
}

#[derive(Clone, Copy)]
struct UdpSocketObject {
    handle: SocketHandle,
    local_port: Option<u16>,
    checkpoint_sent_native: bool,
}

#[derive(Clone, Copy)]
struct IcmpSocketObject {
    handle: SocketHandle,
    ident: Option<u16>,
}

struct ClosingStreamEntry {
    handle: SocketHandle,
    local_port: Option<u16>,
    is_accepted: bool,
    closed_at_ms: Option<i64>,
    last_send_queue: usize,
    last_progress_ms: Option<i64>,
}

enum NamespaceDevice {
    Loopback(CheckpointLoopback),
    Tunnel(TunnelDevice),
}

pub(crate) struct NamespaceState {
    pub(crate) iface: Interface,
    device: NamespaceDevice,
    pub(crate) sockets: SocketSet<'static>,
    ipv4_be: u32,
    prefix_len: u8,
    next_ephemeral_port: u16,
    last_poll_ms: Option<i64>,
    reserved_tcp_ports: HashSet<u16>,
    tcp_listener_ports: HashMap<u16, u32>,
    tcp_outbound_ports: HashMap<u16, u32>,
    tcp_accepted_ports: HashMap<u16, u32>,
    udp_ports: HashMap<u16, u32>,
    icmp_idents: HashSet<u16>,
    pub(crate) all_ports: HashMap<u16, u32>,
    pub(crate) dns: Option<Box<dns::DnsService>>,
    closing_streams: Vec<ClosingStreamEntry>,
    multicast_refs: HashMap<u32, u32>,
    objects: HashMap<u64, SocketObject>,
    notify_cb: Option<NotifyCallback>,
    notify_userdata: usize,
    notify_pending: AtomicBool,
}


impl NamespaceState {
    fn notify(&self) {
        if let Some(cb) = self.notify_cb {
            if !self.notify_pending.swap(true, Ordering::AcqRel) {
                cb(self.notify_userdata);
            }
        }
    }
}

static NEXT_HANDLE: AtomicU64 = AtomicU64::new(1);

static NAMESPACES: OnceLock<Mutex<HashMap<u64, NamespaceState>>> = OnceLock::new();

fn namespaces() -> &'static Mutex<HashMap<u64, NamespaceState>> {
    NAMESPACES.get_or_init(|| Mutex::new(HashMap::new()))
}

fn alloc_handle() -> u64 {
    NEXT_HANDLE.fetch_add(1, Ordering::Relaxed)
}

fn build_namespace(ipv4_be: u32, prefix_len: u8) -> NamespaceState {
    let mut device = CheckpointLoopback::new();
    let config = Config::new(HardwareAddress::Ip);
    let mut iface = Interface::new(config, &mut device, Instant::ZERO);
    let [a, b, c, d] = ipv4_be.to_be_bytes();
    let ipv4 = Ipv4Address::new(a, b, c, d);
    iface.update_ip_addrs(|addrs| {
        addrs
            .push(IpCidr::new(IpAddress::Ipv4(Ipv4Address::new(127, 0, 0, 1)), 8))
            .expect("loopback netns should have capacity for loopback IPv4 CIDR");
        addrs
            .push(IpCidr::new(IpAddress::Ipv4(ipv4), prefix_len))
            .expect("loopback netns should have capacity for private IPv4 CIDR");
    });

    new_namespace(iface, NamespaceDevice::Loopback(device), ipv4_be, prefix_len)
}

fn new_namespace(iface: Interface, device: NamespaceDevice, ipv4_be: u32, prefix_len: u8) -> NamespaceState {
    NamespaceState {
        iface,
        device,
        sockets: SocketSet::new(Vec::new()),
        ipv4_be,
        prefix_len,
        next_ephemeral_port: 49152,
        last_poll_ms: None,
        reserved_tcp_ports: HashSet::new(),
        tcp_listener_ports: HashMap::new(),
        tcp_outbound_ports: HashMap::new(),
        tcp_accepted_ports: HashMap::new(),
        udp_ports: HashMap::new(),
        icmp_idents: HashSet::new(),
        all_ports: HashMap::new(),
        dns: None,
        closing_streams: Vec::new(),
        multicast_refs: HashMap::new(),
        objects: HashMap::new(),
        notify_cb: None,
        notify_userdata: 0,
        notify_pending: AtomicBool::new(false),
    }
}

fn add_tcp_socket_sized(state: &mut NamespaceState, send_bytes: usize, recv_bytes: usize) -> SocketHandle {
    let rx = TcpSocketBuffer::new(vec![0; recv_bytes]);
    let tx = TcpSocketBuffer::new(vec![0; send_bytes]);
    let socket = TcpSocket::new(rx, tx);
    state.sockets.add(socket)
}

fn add_udp_socket_sized(state: &mut NamespaceState, send_bytes: usize, recv_bytes: usize) -> SocketHandle {
    let rx = UdpPacketBuffer::new(
        vec![UdpPacketMetadata::EMPTY; UDP_METADATA_COUNT],
        vec![0; recv_bytes],
    );
    let tx = UdpPacketBuffer::new(
        vec![UdpPacketMetadata::EMPTY; UDP_METADATA_COUNT],
        vec![0; send_bytes],
    );
    let socket = UdpSocket::new(rx, tx);
    state.sockets.add(socket)
}

fn add_icmp_socket_sized(state: &mut NamespaceState, send_bytes: usize, recv_bytes: usize) -> SocketHandle {
    let rx = icmp::PacketBuffer::new(vec![icmp::PacketMetadata::EMPTY; UDP_METADATA_COUNT], vec![0; recv_bytes]);
    let tx = icmp::PacketBuffer::new(vec![icmp::PacketMetadata::EMPTY; UDP_METADATA_COUNT], vec![0; send_bytes]);
    state.sockets.add(IcmpSocket::new(rx, tx))
}

fn tcp_stream_create_sized_internal(state: &mut NamespaceState, send_bytes: usize, recv_bytes: usize) -> u64 {
    let handle = add_tcp_socket_sized(state, send_bytes, recv_bytes);
    let object_handle = alloc_handle();
    state.objects.insert(
        object_handle,
        SocketObject::TcpStream(TcpStreamObject {
            handle,
            local_port: None,
            is_accepted: false,
        }),
    );
    object_handle
}

fn tcp_listener_create_sized_internal(state: &mut NamespaceState, send_bytes: usize, recv_bytes: usize) -> u64 {
    let handle = add_tcp_socket_sized(state, send_bytes, recv_bytes);
    let object_handle = alloc_handle();
    state.objects.insert(
        object_handle,
        SocketObject::TcpListener(TcpListenerObject {
            handle,
            local_port: None,
            backlog: 0,
            pending_accepts: VecDeque::new(),
        }),
    );
    object_handle
}

fn udp_socket_create_sized_internal(state: &mut NamespaceState, send_bytes: usize, recv_bytes: usize) -> u64 {
    let handle = add_udp_socket_sized(state, send_bytes, recv_bytes);
    let object_handle = alloc_handle();
    state.objects.insert(
        object_handle,
        SocketObject::UdpSocket(UdpSocketObject {
            handle,
            local_port: None,
            checkpoint_sent_native: false,
        }),
    );
    object_handle
}

fn inc_port(map: &mut HashMap<u16, u32>, port: u16) {
    *map.entry(port).or_insert(0) += 1;
}

fn dec_port(map: &mut HashMap<u16, u32>, port: u16) {
    if let Some(count) = map.get_mut(&port) {
        if *count <= 1 {
            map.remove(&port);
        } else {
            *count -= 1;
        }
    }
}

fn release_stream_port(state: &mut NamespaceState, local_port: Option<u16>, is_accepted: bool) {
    if let Some(port) = local_port {
        if is_accepted {
            dec_port(&mut state.tcp_accepted_ports, port);
        } else {
            dec_port(&mut state.tcp_outbound_ports, port);
        }
        dec_port(&mut state.all_ports, port);
    }
}

fn normalize_buffer_sizes(send_bytes: usize, recv_bytes: usize) -> (usize, usize) {
    (
        send_bytes.clamp(MIN_SOCKET_BUFFER_SIZE, MAX_SOCKET_BUFFER_SIZE),
        recv_bytes.clamp(MIN_SOCKET_BUFFER_SIZE, MAX_SOCKET_BUFFER_SIZE),
    )
}

fn resize_object_buffers(
    state: &mut NamespaceState,
    object_handle: u64,
    send_bytes: usize,
    recv_bytes: usize,
) -> i32 {
    enum Kind {
        Stream,
        Listener,
        Udp,
        Icmp,
    }

    let (kind, socket_handle) = match state.objects.get(&object_handle) {
        Some(SocketObject::TcpStream(stream)) => (Kind::Stream, stream.handle),
        Some(SocketObject::TcpListener(listener)) => {
            if listener.local_port.is_some() || !listener.pending_accepts.is_empty() {
                return ERR_INVALID_STATE;
            }
            (Kind::Listener, listener.handle)
        }
        Some(SocketObject::UdpSocket(udp)) => {
            if udp.local_port.is_some() {
                return ERR_INVALID_STATE;
            }
            (Kind::Udp, udp.handle)
        }
        Some(SocketObject::IcmpSocket(icmp)) => {
            if icmp.ident.is_some() {
                return ERR_INVALID_STATE;
            }
            (Kind::Icmp, icmp.handle)
        }
        None => return ERR_NOT_FOUND,
    };

    match kind {
        Kind::Stream | Kind::Listener => {
            let socket = state.sockets.get::<TcpSocket>(socket_handle);
            if socket.state() != TcpState::Closed {
                return ERR_INVALID_STATE;
            }
            let old = state.sockets.remove(socket_handle);
            let new_handle = add_tcp_socket_sized(state, send_bytes, recv_bytes);
            drop(old);
            match state.objects.get_mut(&object_handle) {
                Some(SocketObject::TcpStream(stream)) => stream.handle = new_handle,
                Some(SocketObject::TcpListener(listener)) => listener.handle = new_handle,
                _ => return ERR_NOT_FOUND,
            }
        }
        Kind::Udp => {
            let socket = state.sockets.get::<UdpSocket>(socket_handle);
            if socket.is_open() {
                return ERR_INVALID_STATE;
            }
            let old = state.sockets.remove(socket_handle);
            let new_handle = add_udp_socket_sized(state, send_bytes, recv_bytes);
            drop(old);
            match state.objects.get_mut(&object_handle) {
                Some(SocketObject::UdpSocket(udp)) => udp.handle = new_handle,
                _ => return ERR_NOT_FOUND,
            }
        }
        Kind::Icmp => {
            let old = state.sockets.remove(socket_handle);
            let new_handle = add_icmp_socket_sized(state, send_bytes, recv_bytes);
            drop(old);
            match state.objects.get_mut(&object_handle) {
                Some(SocketObject::IcmpSocket(icmp)) => icmp.handle = new_handle,
                _ => return ERR_NOT_FOUND,
            }
        }
    }

    0
}

fn with_namespace<R>(ns_handle: u64, f: impl FnOnce(&mut NamespaceState) -> R) -> Result<R, i32> {
    let mut guard = namespaces().lock().unwrap();
    let Some(state) = guard.get_mut(&ns_handle) else {
        return Err(ERR_NOT_FOUND);
    };

    Ok(f(state))
}

fn poll_namespace(state: &mut NamespaceState, now: Instant) {
    let now_ms = now.total_millis();
    state.last_poll_ms = Some(now_ms);
    // Resolver timers run before the interface poll so a retry leaves in this
    // cycle and a timeout reply is delivered by it. No DNS socket or address is
    // involved; both directions are packet-level.
    let mut dns_progress = false;
    if let Some(dns) = state.dns.as_mut() {
        let (ingress, egress) = dns.step(now_ms);
        dns_progress = !ingress.is_empty() || !egress.is_empty();
        if let NamespaceDevice::Tunnel(device) = &mut state.device {
            for packet in ingress {
                dns_progress |= device.enqueue_rx(&packet).is_ok();
            }
            for packet in egress {
                let _ = device.enqueue_tx(&packet);
            }
        }
    }
    let poll_res = match &mut state.device {
        NamespaceDevice::Loopback(device) => state.iface.poll(now, device, &mut state.sockets),
        NamespaceDevice::Tunnel(device) => state.iface.poll(now, device, &mut state.sockets),
    };
    let mut changed = dns_progress || !matches!(poll_res, smoltcp::iface::PollResult::None);

    let listener_handles: Vec<u64> = state
        .objects
        .iter()
        .filter_map(|(key, value)| match value {
            SocketObject::TcpListener(_) => Some(*key),
            _ => None,
        })
        .collect();

    for listener_handle in listener_handles {
        changed |= promote_pending_accept(state, listener_handle);
    }

    if !state.closing_streams.is_empty() {
        const FIN_LINGER_MS: i64 = 5_000;
        const NO_PROGRESS_CLOSE_MS: i64 = 30_000;
        const MAX_CLOSING_LINGER_MS: i64 = 120_000;

        let mut idx = 0;
        while idx < state.closing_streams.len() {
            let should_remove = {
                let entry = &mut state.closing_streams[idx];
                let closed_at_ms = *entry.closed_at_ms.get_or_insert(now_ms);
                let socket = state.sockets.get_mut::<TcpSocket>(entry.handle);
                let cur_send_queue = socket.send_queue();
                let last_progress_ms = match entry.last_progress_ms {
                    Some(ts) => {
                        if cur_send_queue < entry.last_send_queue {
                            entry.last_send_queue = cur_send_queue;
                            entry.last_progress_ms = Some(now_ms);
                            now_ms
                        } else {
                            ts
                        }
                    }
                    None => {
                        entry.last_send_queue = cur_send_queue;
                        entry.last_progress_ms = Some(now_ms);
                        now_ms
                    }
                };

                let remove = match socket.state() {
                    TcpState::Closed => true,
                    TcpState::FinWait2 | TcpState::TimeWait
                        if cur_send_queue == 0 && now_ms.saturating_sub(closed_at_ms) >= FIN_LINGER_MS =>
                    {
                        true
                    }
                    _ if cur_send_queue == 0 && now_ms.saturating_sub(closed_at_ms) >= NO_PROGRESS_CLOSE_MS => true,
                    _ if now_ms.saturating_sub(last_progress_ms) >= NO_PROGRESS_CLOSE_MS => true,
                    _ if now_ms.saturating_sub(closed_at_ms) >= MAX_CLOSING_LINGER_MS => true,
                    _ => false,
                };
                if remove && socket.state() != TcpState::Closed {
                    socket.abort();
                }
                remove
            };

            if should_remove {
                let entry = state.closing_streams.swap_remove(idx);
                state.sockets.remove(entry.handle);
                release_stream_port(state, entry.local_port, entry.is_accepted);
                changed = true;
            } else {
                idx += 1;
            }
        }
    }

    if changed {
        state.notify();
    }
}

fn promote_pending_accept(state: &mut NamespaceState, listener_handle: u64) -> bool {
    let Some(SocketObject::TcpListener(listener)) = state.objects.get(&listener_handle).cloned() else {
        return false;
    };

    let socket = state.sockets.get::<TcpSocket>(listener.handle);
    if socket.is_listening() || !socket.is_active() {
        return false;
    }

    let Some(local_port) = listener.local_port else {
        return false;
    };

    let (send_capacity, recv_capacity, nagle_enabled, keep_alive) = {
        let socket = state.sockets.get::<TcpSocket>(listener.handle);
        (socket.send_capacity(), socket.recv_capacity(), socket.nagle_enabled(), socket.keep_alive())
    };

    let accepted_handle = alloc_handle();
    state.objects.insert(
        accepted_handle,
        SocketObject::TcpStream(TcpStreamObject {
            handle: listener.handle,
            local_port: Some(local_port),
            is_accepted: true,
        }),
    );

    // The accepted stream keeps the established TCP buffers; the replacement listener
    // preserves the capacities the user configured for this listening socket.
    let replacement_socket_handle = add_tcp_socket_sized(state, send_capacity, recv_capacity);
    {
        let replacement = state.sockets.get_mut::<TcpSocket>(replacement_socket_handle);
        replacement.set_nagle_enabled(nagle_enabled);
        replacement.set_keep_alive(keep_alive);
        if replacement.listen(local_port).is_err() {
            let _ = state.objects.remove(&accepted_handle);
            state.sockets.remove(replacement_socket_handle);
            return false;
        }
    }

    inc_port(&mut state.tcp_accepted_ports, local_port);
    inc_port(&mut state.all_ports, local_port);

    if let Some(SocketObject::TcpListener(listener_mut)) = state.objects.get_mut(&listener_handle) {
        listener_mut.handle = replacement_socket_handle;
        listener_mut.pending_accepts.push_back(accepted_handle);
        true
    } else {
        false
    }
}

fn is_tcp_listener_port_in_use(
    state: &NamespaceState,
    port: u16,
    ignore_socket_handle: Option<u64>,
) -> bool {
    let count = state.tcp_listener_ports.get(&port).copied().unwrap_or(0);
    if count == 0 {
        return false;
    }
    if let Some(handle) = ignore_socket_handle {
        if let Some(SocketObject::TcpListener(listener)) = state.objects.get(&handle) {
            if listener.local_port == Some(port) {
                return count > 1;
            }
        }
    }
    true
}

fn is_outbound_tcp_port_in_use(state: &NamespaceState, port: u16) -> bool {
    state.tcp_outbound_ports.contains_key(&port)
}

fn is_udp_port_in_use(
    state: &NamespaceState,
    port: u16,
    ignore_socket_handle: Option<u64>,
) -> bool {
    let count = state.udp_ports.get(&port).copied().unwrap_or(0);
    if count == 0 {
        return false;
    }
    if let Some(handle) = ignore_socket_handle {
        if let Some(SocketObject::UdpSocket(udp)) = state.objects.get(&handle) {
            if udp.local_port == Some(port) {
                return count > 1;
            }
        }
    }
    true
}

fn is_port_in_use(state: &NamespaceState, port: u16) -> bool {
    state.all_ports.contains_key(&port)
}

fn allocate_local_port(state: &mut NamespaceState) -> Option<u16> {
    let mut candidate = state.next_ephemeral_port.max(49152);
    for _ in 0..=(u16::MAX - 49152) {
        let next = if candidate == u16::MAX { 49152 } else { candidate + 1 };
        if !is_port_in_use(state, candidate) {
            state.next_ephemeral_port = next;
            return Some(candidate);
        }
        candidate = next;
    }
    None
}

fn next_poll_delay(state: &mut NamespaceState, now: Instant) -> i64 {
    state
        .iface
        .poll_at(now, &state.sockets)
        .map(|deadline| (deadline.total_millis() - now.total_millis()).max(0))
        .unwrap_or(50)
}

fn encode_ipv4_be(addr: Ipv4Address) -> u32 {
    u32::from_be_bytes(addr.octets())
}

fn write_endpoint(endpoint: IpEndpoint, out_ipv4_be: *mut u32, out_port: *mut u16) -> i32 {
    let IpAddress::Ipv4(ipv4) = endpoint.addr;

    if !out_ipv4_be.is_null() {
        unsafe { ptr::write(out_ipv4_be, encode_ipv4_be(ipv4)) };
    }
    if !out_port.is_null() {
        unsafe { ptr::write(out_port, endpoint.port) };
    }
    0
}


#[no_mangle]
pub extern "C" fn fiber_netns_set_notify_callback(
    handle: u64,
    cb: Option<NotifyCallback>,
    userdata: usize,
) -> i32 {
    with_namespace(handle, |state| {
        state.notify_cb = cb;
        state.notify_userdata = userdata;
        0
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_netns_clear_notify(handle: u64) -> i32 {
    with_namespace(handle, |state| {
        state.notify_pending.store(false, Ordering::Release);
        0
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_netns_create_loopback(ipv4_be: u32, prefix_len: u8) -> u64 {
    let state = build_namespace(ipv4_be, prefix_len);
    let handle = alloc_handle();
    namespaces().lock().unwrap().insert(handle, state);
    handle
}

/// Create a raw IPv4 tunnel namespace with a fixed address and MTU.
#[no_mangle]
pub extern "C" fn fiber_netns_create_tunnel(ipv4_be: u32, prefix_len: u8, mtu: u16) -> u64 {
    catch_unwind(AssertUnwindSafe(|| {
        let ip = IpAddress::Ipv4(Ipv4Address::from(ipv4_be.to_be_bytes()));
        if prefix_len > 32 || mtu < tunnel::MIN_MTU || !ip.is_unicast() {
            return 0;
        }
        let mut device = TunnelDevice::new(mtu);
        let config = Config::new(HardwareAddress::Ip);
        let mut iface = Interface::new(config, &mut device, Instant::ZERO);
        let mut configured = false;
        iface.update_ip_addrs(|addrs| {
            configured = addrs.push(IpCidr::new(ip, prefix_len)).is_ok();
        });
        if !configured {
            return 0;
        }
        let state = new_namespace(iface, NamespaceDevice::Tunnel(device), ipv4_be, prefix_len);
        let Ok(mut guard) = namespaces().lock() else {
            return 0;
        };
        let handle = alloc_handle();
        if handle == 0 || guard.contains_key(&handle) {
            return 0;
        }
        guard.insert(handle, state);
        handle
    }))
    .unwrap_or(0)
}

// Contain unexpected Rust panics without poisoning the shared namespace mutex.
// These new APIs do not change the existing Loopback FFI paths.
fn with_tunnel(handle: u64, f: impl FnOnce(&mut NamespaceState) -> i32) -> i32 {
    let Ok(mut guard) = namespaces().lock() else {
        return ERR_INVALID_STATE;
    };
    let Some(state) = guard.get_mut(&handle) else {
        return ERR_NOT_FOUND;
    };
    if !matches!(state.device, NamespaceDevice::Tunnel(_)) {
        return ERR_INVALID_STATE;
    }
    catch_unwind(AssertUnwindSafe(|| f(state))).unwrap_or(ERR_INVALID_STATE)
}

// Revoke queued packets, resolver state and routed TCP connections while
// keeping the namespace and guest-local connections alive.
pub(crate) fn revoke_tailnet_namespace(handle: u64) {
    let _ = with_tunnel(handle, |state| {
        state.dns = None;
        let local_ip = Ipv4Address::from(state.ipv4_be.to_be_bytes());
        for (_, socket) in state.sockets.iter_mut() {
            if let smoltcp::socket::Socket::Tcp(stream) = socket {
                if stream.remote_endpoint().is_some_and(|remote| {
                    let IpAddress::Ipv4(addr) = remote.addr;
                    addr != local_ip && !addr.is_loopback()
                }) {
                    stream.abort();
                }
            }
        }
        if let NamespaceDevice::Tunnel(device) = &mut state.device {
            device.clear_queued_packets();
        }
        state.notify();
        0
    });
}

/// Copy one complete IPv4 packet into the bounded ingress queue.
///
/// # Safety
/// For a non-null packet pointer and a length within the accepted MTU, the caller
/// must provide len readable bytes for the duration of the call.
#[no_mangle]
pub unsafe extern "C" fn fiber_netns_tunnel_rx(handle: u64, packet: *const u8, len: usize) -> i32 {
    if packet.is_null() {
        return ERR_INVALID_ARG;
    }
    with_tunnel(handle, |state| {
        if let NamespaceDevice::Tunnel(device) = &state.device {
            if let Err(rc) = device.check_rx_len(len) {
                return rc;
            }
        } else {
            return ERR_INVALID_STATE;
        }
        let bytes = unsafe { std::slice::from_raw_parts(packet, len) };
        // An upstream answer for a tracked forward is rewritten to the MagicDNS
        // endpoint and delivered through ingress; the original is dropped.
        let rewritten = state.dns.as_mut().and_then(|dns| dns.handle_rx(bytes));
        let result = {
            let NamespaceDevice::Tunnel(device) = &mut state.device else {
                return ERR_INVALID_STATE;
            };
            match rewritten {
                Some(reply) => device.enqueue_rx(&reply),
                None => device.enqueue_rx(bytes),
            }
        };
        match result {
            Ok(()) => {
                state.notify();
                0
            }
            Err(rc) => rc,
        }
    })
}

/// Copy and remove one complete egress packet (1), or return 0 if empty.
/// A short destination returns ERR_MSG_SIZE without removing the packet and
/// reports the required capacity in out_len.
///
/// # Safety
/// Non-null out must be writable for cap bytes and out_len must be a writable,
/// aligned usize pointer. The two output regions must not overlap.
#[no_mangle]
pub unsafe extern "C" fn fiber_netns_tunnel_tx(
    handle: u64,
    out: *mut u8,
    cap: usize,
    out_len: *mut usize,
) -> i32 {
    if out.is_null() || out_len.is_null() || !out_len.is_aligned() || cap > isize::MAX as usize {
        return ERR_INVALID_ARG;
    }
    unsafe { ptr::write(out_len, 0) };
    with_tunnel(handle, |state| {
        // Consume bounded local DNS answers, then hand one packet to the host.
        // A local answer is smaller than the query budget and cannot loop.
        for _ in 0..8 {
            let front = {
                let NamespaceDevice::Tunnel(device) = &state.device else {
                    return ERR_INVALID_STATE;
                };
                device.tx_front().map(<[u8]>::to_vec)
            };
            let Some(packet) = front else {
                return 0;
            };
            let now = state.last_poll_ms.unwrap_or(0);
            let action = state.dns.as_mut().map(|dns| dns.handle_tx(&packet, now));
            match action {
                Some(dns::TxAction::Local(reply)) => {
                    let NamespaceDevice::Tunnel(device) = &mut state.device else {
                        return ERR_INVALID_STATE;
                    };
                    device.drain_tx();
                    if device.enqueue_rx(&reply).is_err() {
                        return ERR_WOULD_BLOCK;
                    }
                    state.notify();
                    continue;
                }
                Some(dns::TxAction::Pass(rewritten)) => {
                    let NamespaceDevice::Tunnel(device) = &mut state.device else {
                        return ERR_INVALID_STATE;
                    };
                    if rewritten != packet {
                        device.replace_front(rewritten);
                    }
                }
                None => {}
            }
            let NamespaceDevice::Tunnel(device) = &mut state.device else {
                return ERR_INVALID_STATE;
            };
            let Some(packet) = device.tx_front() else {
                return 0;
            };
            let len = packet.len();
            unsafe { ptr::write(out_len, len) };
            if cap < len {
                return ERR_MSG_SIZE;
            }
            unsafe { ptr::copy_nonoverlapping(packet.as_ptr(), out, len) };
            if device.drain_tx() {
                state.notify();
            }
            return 1;
        }
        0
    })
}

#[no_mangle]
pub extern "C" fn fiber_netns_destroy(handle: u64) -> i32 {
    let removed = namespaces().lock().unwrap().remove(&handle);
    if removed.is_some() { 0 } else { ERR_NOT_FOUND }
}

#[no_mangle]
pub extern "C" fn fiber_netns_get_ipv4(handle: u64, out_ipv4_be: *mut u32, out_prefix_len: *mut u8) -> i32 {
    if out_ipv4_be.is_null() || out_prefix_len.is_null() {
        return ERR_INVALID_ARG;
    }

    let guard = namespaces().lock().unwrap();
    let Some(ns) = guard.get(&handle) else {
        return ERR_NOT_FOUND;
    };

    unsafe {
        ptr::write(out_ipv4_be, ns.ipv4_be);
        ptr::write(out_prefix_len, ns.prefix_len);
    }

    0
}

#[no_mangle]
pub extern "C" fn fiber_netns_poll(handle: u64, now_millis: i64, out_next_poll_millis: *mut i64) -> i32 {
    with_namespace(handle, |state| {
        let now = Instant::from_millis(now_millis);
        poll_namespace(state, now);
        let next = next_poll_delay(state, now);

        if !out_next_poll_millis.is_null() {
            unsafe { ptr::write(out_next_poll_millis, next) };
        }

        0
    })
    .unwrap_or_else(|rc| rc)
}

/// Install the virtual tailnet resolver on a tunnel namespace. The JSON snapshot is
/// the control summary extended with peer aliases; it never contains credentials.
///
/// # Safety
/// For a non-null `config` and a nonzero length, the caller must provide `len`
/// readable bytes for the duration of the call.
#[cfg(feature = "browser-tailnet")]
#[no_mangle]
pub unsafe extern "C" fn fiber_netns_dns_configure(
    handle: u64,
    config: *const u8,
    len: usize,
) -> i32 {
    if config.is_null() || len == 0 || len > 1 << 20 {
        return ERR_INVALID_ARG;
    }
    let bytes = unsafe { std::slice::from_raw_parts(config, len) };
    with_tunnel(handle, |state| match dns::configure(state, bytes) {
        Ok(()) => 0,
        Err(rc) => rc,
    })
}

/// Copy bounded resolver counters as JSON. Returns `-2` when the caller's buffer is
/// too small and reports the required length through `written`.
///
/// # Safety
/// `out`/`written` follow the same copy contract as the other `*_copy` exports.
#[cfg(feature = "browser-tailnet")]
#[no_mangle]
pub unsafe extern "C" fn fiber_netns_dns_stats(
    handle: u64,
    out: *mut u8,
    cap: usize,
    written: *mut usize,
) -> i32 {
    if written.is_null() || (cap > 0 && out.is_null()) {
        return ERR_INVALID_ARG;
    }
    with_namespace(handle, |state| {
        let data = state
            .dns
            .as_ref()
            .map(|d| d.stats().to_string())
            .unwrap_or_else(|| "{\"enabled\":false}".to_owned());
        unsafe { ptr::write(written, data.len()) };
        if data.len() > cap {
            return -2;
        }
        if !data.is_empty() {
            unsafe { ptr::copy_nonoverlapping(data.as_ptr(), out, data.len()) };
        }
        0
    })
    .unwrap_or_else(|rc| rc)
}

#[cfg(not(feature = "browser-tailnet"))]
#[no_mangle]
pub unsafe extern "C" fn fiber_netns_dns_configure(
    _handle: u64,
    _config: *const u8,
    _len: usize,
) -> i32 {
    // Release/netstack builds refuse the qualification-only tailnet resolver.
    ERR_NOT_SUPPORTED
}

#[cfg(not(feature = "browser-tailnet"))]
#[no_mangle]
pub unsafe extern "C" fn fiber_netns_dns_stats(
    _handle: u64,
    _out: *mut u8,
    _cap: usize,
    _written: *mut usize,
) -> i32 {
    ERR_NOT_SUPPORTED
}

#[no_mangle]
pub extern "C" fn fiber_tcp_stream_create(ns_handle: u64) -> u64 {
    fiber_tcp_stream_create_sized(ns_handle, TCP_BUFFER_SIZE, TCP_BUFFER_SIZE)
}

#[no_mangle]
pub extern "C" fn fiber_tcp_stream_create_sized(ns_handle: u64, send_bytes: usize, recv_bytes: usize) -> u64 {
    let (send_bytes, recv_bytes) = normalize_buffer_sizes(send_bytes, recv_bytes);
    with_namespace(ns_handle, |state| {
        tcp_stream_create_sized_internal(state, send_bytes, recv_bytes)
    })
    .unwrap_or(0)
}

#[no_mangle]
pub extern "C" fn fiber_tcp_listener_create(ns_handle: u64) -> u64 {
    fiber_tcp_listener_create_sized(ns_handle, TCP_BUFFER_SIZE, TCP_BUFFER_SIZE)
}

#[no_mangle]
pub extern "C" fn fiber_tcp_listener_create_sized(ns_handle: u64, send_bytes: usize, recv_bytes: usize) -> u64 {
    let (send_bytes, recv_bytes) = normalize_buffer_sizes(send_bytes, recv_bytes);
    with_namespace(ns_handle, |state| {
        tcp_listener_create_sized_internal(state, send_bytes, recv_bytes)
    })
    .unwrap_or(0)
}

#[no_mangle]
pub extern "C" fn fiber_udp_socket_create(ns_handle: u64) -> u64 {
    fiber_udp_socket_create_sized(ns_handle, UDP_BUFFER_SIZE, UDP_BUFFER_SIZE)
}

#[no_mangle]
pub extern "C" fn fiber_udp_socket_create_sized(ns_handle: u64, send_bytes: usize, recv_bytes: usize) -> u64 {
    let (send_bytes, recv_bytes) = normalize_buffer_sizes(send_bytes, recv_bytes);
    with_namespace(ns_handle, |state| {
        udp_socket_create_sized_internal(state, send_bytes, recv_bytes)
    })
    .unwrap_or(0)
}

#[no_mangle]
pub extern "C" fn fiber_socket_set_buffers(
    ns_handle: u64,
    socket_handle: u64,
    send_bytes: usize,
    recv_bytes: usize,
) -> i32 {
    let (send_bytes, recv_bytes) = normalize_buffer_sizes(send_bytes, recv_bytes);
    with_namespace(ns_handle, |state| {
        resize_object_buffers(state, socket_handle, send_bytes, recv_bytes)
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_socket_get_buffers(
    ns_handle: u64,
    socket_handle: u64,
    out_send_bytes: *mut usize,
    out_recv_bytes: *mut usize,
) -> i32 {
    if out_send_bytes.is_null() || out_recv_bytes.is_null() {
        return ERR_INVALID_ARG;
    }

    with_namespace(ns_handle, |state| {
        let (send, recv) = match state.objects.get(&socket_handle) {
            Some(SocketObject::TcpStream(stream)) => {
                let socket = state.sockets.get::<TcpSocket>(stream.handle);
                (socket.send_capacity(), socket.recv_capacity())
            }
            Some(SocketObject::TcpListener(listener)) => {
                let socket = state.sockets.get::<TcpSocket>(listener.handle);
                (socket.send_capacity(), socket.recv_capacity())
            }
            Some(SocketObject::UdpSocket(udp)) => {
                let socket = state.sockets.get::<UdpSocket>(udp.handle);
                (socket.payload_send_capacity(), socket.payload_recv_capacity())
            }
            Some(SocketObject::IcmpSocket(icmp)) => {
                let socket = state.sockets.get::<IcmpSocket>(icmp.handle);
                (socket.payload_send_capacity(), socket.payload_recv_capacity())
            }
            None => return ERR_NOT_FOUND,
        };
        unsafe {
            ptr::write(out_send_bytes, send);
            ptr::write(out_recv_bytes, recv);
        }
        0
    })
    .unwrap_or_else(|rc| rc)
}

// TCP options also apply to listening sockets; smoltcp promotes that very socket to an
// accepted stream, so applying them here preserves the handshake-time option snapshot.
fn tcp_socket_handle(state: &NamespaceState, object_handle: u64) -> Option<SocketHandle> {
    match state.objects.get(&object_handle) {
        Some(SocketObject::TcpStream(stream)) => Some(stream.handle),
        Some(SocketObject::TcpListener(listener)) => Some(listener.handle),
        _ => None,
    }
}

#[no_mangle]
pub extern "C" fn fiber_tcp_stream_set_nodelay(ns_handle: u64, socket_handle: u64, enabled: i32) -> i32 {
    with_namespace(ns_handle, |state| {
        let Some(handle) = tcp_socket_handle(state, socket_handle) else {
            return ERR_NOT_FOUND;
        };
        let socket = state.sockets.get_mut::<TcpSocket>(handle);
        socket.set_nagle_enabled(enabled == 0);
        0
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_tcp_stream_get_nodelay(ns_handle: u64, socket_handle: u64) -> i32 {
    with_namespace(ns_handle, |state| {
        let Some(handle) = tcp_socket_handle(state, socket_handle) else {
            return ERR_NOT_FOUND;
        };
        let socket = state.sockets.get::<TcpSocket>(handle);
        if socket.nagle_enabled() { 0 } else { 1 }
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_tcp_stream_set_keepalive(
    ns_handle: u64,
    socket_handle: u64,
    interval_millis: i64,
) -> i32 {
    if interval_millis < 0 {
        return ERR_INVALID_ARG;
    }

    with_namespace(ns_handle, |state| {
        let Some(handle) = tcp_socket_handle(state, socket_handle) else {
            return ERR_NOT_FOUND;
        };
        let socket = state.sockets.get_mut::<TcpSocket>(handle);
        socket.set_keep_alive(if interval_millis == 0 {
            None
        } else {
            Some(Duration::from_millis(interval_millis as u64))
        });
        0
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_tcp_stream_get_keepalive(
    ns_handle: u64,
    socket_handle: u64,
    out_interval_millis: *mut i64,
) -> i32 {
    if out_interval_millis.is_null() {
        return ERR_INVALID_ARG;
    }

    with_namespace(ns_handle, |state| {
        let Some(handle) = tcp_socket_handle(state, socket_handle) else {
            return ERR_NOT_FOUND;
        };
        let socket = state.sockets.get::<TcpSocket>(handle);
        let millis = socket.keep_alive().map(|d| d.total_millis() as i64).unwrap_or(0);
        unsafe { ptr::write(out_interval_millis, millis) };
        0
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_tcp_stream_abort(ns_handle: u64, socket_handle: u64) -> i32 {
    with_namespace(ns_handle, |state| {
        let Some(SocketObject::TcpStream(stream)) = state.objects.get(&socket_handle).cloned() else {
            return ERR_NOT_FOUND;
        };
        let socket = state.sockets.get_mut::<TcpSocket>(stream.handle);
        socket.abort();
        state.notify();
        0
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_netns_join_multicast(ns_handle: u64, group_ipv4_be: u32) -> i32 {
    with_namespace(ns_handle, |state| {
        let [a, b, c, d] = group_ipv4_be.to_be_bytes();
        let group = Ipv4Address::new(a, b, c, d);
        if !group.is_multicast() {
            return ERR_INVALID_ARG;
        }

        let count = state.multicast_refs.get(&group_ipv4_be).copied().unwrap_or(0);
        if count == 0 && state.iface.join_multicast_group(IpAddress::Ipv4(group)).is_err() {
            return ERR_INVALID_ARG;
        }
        state.multicast_refs.insert(group_ipv4_be, count.saturating_add(1));
        0
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_netns_leave_multicast(ns_handle: u64, group_ipv4_be: u32) -> i32 {
    with_namespace(ns_handle, |state| {
        let [a, b, c, d] = group_ipv4_be.to_be_bytes();
        let group = Ipv4Address::new(a, b, c, d);
        if !group.is_multicast() {
            return ERR_INVALID_ARG;
        }

        let count = state.multicast_refs.get(&group_ipv4_be).copied().unwrap_or(0);
        if count == 0 {
            return ERR_INVALID_STATE;
        }
        if count == 1 {
            let _ = state.iface.leave_multicast_group(IpAddress::Ipv4(group));
            state.multicast_refs.remove(&group_ipv4_be);
        } else {
            state.multicast_refs.insert(group_ipv4_be, count - 1);
        }
        0
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_netns_allocate_ephemeral_port(ns_handle: u64, out_port: *mut u16) -> i32 {
    if out_port.is_null() {
        return ERR_INVALID_ARG;
    }

    with_namespace(ns_handle, |state| {
        let Some(port) = allocate_local_port(state) else {
            return ERR_ADDR_IN_USE;
        };
        if state.reserved_tcp_ports.insert(port) {
            inc_port(&mut state.all_ports, port);
        }
        unsafe { ptr::write(out_port, port) };
        0
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_netns_reserve_tcp_port(ns_handle: u64, port: u16) -> i32 {
    if port == 0 {
        return ERR_INVALID_ARG;
    }

    with_namespace(ns_handle, |state| {
        if state.reserved_tcp_ports.contains(&port)
            || is_tcp_listener_port_in_use(state, port, None)
            || is_outbound_tcp_port_in_use(state, port)
        {
            return ERR_ADDR_IN_USE;
        }
        if state.reserved_tcp_ports.insert(port) {
            inc_port(&mut state.all_ports, port);
        }
        0
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_netns_release_tcp_port(ns_handle: u64, port: u16) -> i32 {
    if port == 0 {
        return 0;
    }

    with_namespace(ns_handle, |state| {
        if state.reserved_tcp_ports.remove(&port) {
            dec_port(&mut state.all_ports, port);
        }
        0
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_tcp_listener_listen(ns_handle: u64, socket_handle: u64, local_port: u16, backlog: u32) -> i32 {
    with_namespace(ns_handle, |state| {
        let Some(SocketObject::TcpListener(listener)) = state.objects.get(&socket_handle).cloned() else {
            return ERR_NOT_FOUND;
        };

        let listen_port = if local_port == 0 {
            let Some(port) = allocate_local_port(state) else {
                return ERR_ADDR_IN_USE;
            };
            port
        } else if is_tcp_listener_port_in_use(state, local_port, Some(socket_handle)) {
            return ERR_ADDR_IN_USE;
        } else {
            local_port
        };

        let socket = state.sockets.get_mut::<TcpSocket>(listener.handle);
        if socket.listen(listen_port).is_err() {
            return ERR_PROTOCOL;
        }

        if listener.local_port != Some(listen_port) {
            if let Some(old_port) = listener.local_port {
                dec_port(&mut state.tcp_listener_ports, old_port);
                dec_port(&mut state.all_ports, old_port);
            }
            inc_port(&mut state.tcp_listener_ports, listen_port);
            inc_port(&mut state.all_ports, listen_port);
        }

        if let Some(SocketObject::TcpListener(listener_mut)) = state.objects.get_mut(&socket_handle) {
            listener_mut.local_port = Some(listen_port);
            listener_mut.backlog = backlog as usize;
        }

        state.notify();
        0
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_tcp_listener_get_local_port(ns_handle: u64, socket_handle: u64, out_port: *mut u16) -> i32 {
    if out_port.is_null() {
        return ERR_INVALID_ARG;
    }

    with_namespace(ns_handle, |state| {
        let Some(SocketObject::TcpListener(listener)) = state.objects.get(&socket_handle) else {
            return ERR_NOT_FOUND;
        };
        let Some(port) = listener.local_port else {
            return ERR_INVALID_STATE;
        };
        unsafe { ptr::write(out_port, port) };
        0
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_tcp_stream_connect(
    ns_handle: u64,
    socket_handle: u64,
    remote_ipv4_be: u32,
    remote_port: u16,
) -> i32 {
    with_namespace(ns_handle, |state| {
        let Some(SocketObject::TcpStream(stream)) = state.objects.get(&socket_handle).cloned() else {
            return ERR_NOT_FOUND;
        };

        let Some(local_port) = allocate_local_port(state) else {
            return ERR_ADDR_IN_USE;
        };
        let [a, b, c, d] = remote_ipv4_be.to_be_bytes();
        let remote_ip = Ipv4Address::new(a, b, c, d);

        // Linux loopback semantics: connecting to a port with no listener fails
        // immediately with ECONNREFUSED instead of retransmitting SYNs.
        if matches!(state.device, NamespaceDevice::Loopback(_))
            && !is_tcp_listener_port_in_use(state, remote_port, None)
        {
            return ERR_PROTOCOL;
        }

        let cx = state.iface.context();
        let socket = state.sockets.get_mut::<TcpSocket>(stream.handle);
        if socket
            .connect(cx, (IpAddress::Ipv4(remote_ip), remote_port), local_port)
            .is_err()
        {
            return ERR_PROTOCOL;
        }

        if stream.local_port != Some(local_port) {
            release_stream_port(state, stream.local_port, stream.is_accepted);
            inc_port(&mut state.tcp_outbound_ports, local_port);
            inc_port(&mut state.all_ports, local_port);
        }
        if let Some(SocketObject::TcpStream(stream_mut)) = state.objects.get_mut(&socket_handle) {
            stream_mut.local_port = Some(local_port);
        }

        state.notify();
        0
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_tcp_listener_accept(ns_handle: u64, socket_handle: u64, out_socket_handle: *mut u64) -> i32 {
    if out_socket_handle.is_null() {
        return ERR_INVALID_ARG;
    }

    with_namespace(ns_handle, |state| {
        let Some(SocketObject::TcpListener(listener)) = state.objects.get_mut(&socket_handle) else {
            return ERR_NOT_FOUND;
        };

        let Some(accepted) = listener.pending_accepts.pop_front() else {
            return ERR_WOULD_BLOCK;
        };

        unsafe { ptr::write(out_socket_handle, accepted) };
        state.notify();
        0
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_tcp_stream_send(
    ns_handle: u64,
    socket_handle: u64,
    data: *const u8,
    len: usize,
    out_written: *mut usize,
) -> i32 {
    if data.is_null() || (len > 0 && out_written.is_null()) {
        return ERR_INVALID_ARG;
    }

    with_namespace(ns_handle, |state| {
        let Some(SocketObject::TcpStream(stream)) = state.objects.get(&socket_handle).cloned() else {
            return ERR_NOT_FOUND;
        };

        let socket = state.sockets.get_mut::<TcpSocket>(stream.handle);
        if !socket.may_send() {
            return ERR_INVALID_STATE;
        }

        let slice = unsafe { std::slice::from_raw_parts(data, len) };
        match socket.send_slice(slice) {
            Ok(written) => {
                unsafe { ptr::write(out_written, written) };
                state.notify();
                0
            }
            Err(tcp::SendError::InvalidState) => ERR_INVALID_STATE,
        }
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_tcp_stream_recv(
    ns_handle: u64,
    socket_handle: u64,
    buffer: *mut u8,
    len: usize,
    out_read: *mut usize,
) -> i32 {
    read_tcp_stream(ns_handle, socket_handle, buffer, len, out_read, false)
}

/// Read without advancing the smoltcp receive queue or opening its TCP
/// receive window. Linux MSG_PEEK is not a consuming receive.
#[no_mangle]
pub extern "C" fn fiber_tcp_stream_peek(
    ns_handle: u64,
    socket_handle: u64,
    buffer: *mut u8,
    len: usize,
    out_read: *mut usize,
) -> i32 {
    read_tcp_stream(ns_handle, socket_handle, buffer, len, out_read, true)
}

fn read_tcp_stream(
    ns_handle: u64,
    socket_handle: u64,
    buffer: *mut u8,
    len: usize,
    out_read: *mut usize,
    peek: bool,
) -> i32 {
    if buffer.is_null() || out_read.is_null() {
        return ERR_INVALID_ARG;
    }

    with_namespace(ns_handle, |state| {
        let Some(SocketObject::TcpStream(stream)) = state.objects.get(&socket_handle).cloned() else {
            return ERR_NOT_FOUND;
        };

        let socket = state.sockets.get_mut::<TcpSocket>(stream.handle);
        if !socket.can_recv() {
            if socket.may_recv() {
                return ERR_WOULD_BLOCK;
            }

            unsafe { ptr::write(out_read, 0) };
            return 0;
        }

        let slice = unsafe { std::slice::from_raw_parts_mut(buffer, len) };
        let result = if peek {
            socket.peek_slice(slice)
        } else {
            socket.recv_slice(slice)
        };
        match result {
            Ok(read) => {
                unsafe { ptr::write(out_read, read) };
                if !peek {
                    state.notify();
                }
                0
            }
            Err(tcp::RecvError::InvalidState) => ERR_INVALID_STATE,
            Err(tcp::RecvError::Finished) => {
                unsafe { ptr::write(out_read, 0) };
                0
            }
        }
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_tcp_stream_can_read(ns_handle: u64, socket_handle: u64) -> i32 {
    with_namespace(ns_handle, |state| {
        let Some(SocketObject::TcpStream(stream)) = state.objects.get(&socket_handle).cloned() else {
            return ERR_NOT_FOUND;
        };

        let socket = state.sockets.get::<TcpSocket>(stream.handle);
        if socket.can_recv() { 1 } else { 0 }
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_tcp_stream_can_write(ns_handle: u64, socket_handle: u64) -> i32 {
    with_namespace(ns_handle, |state| {
        let Some(SocketObject::TcpStream(stream)) = state.objects.get(&socket_handle).cloned() else {
            return ERR_NOT_FOUND;
        };

        let socket = state.sockets.get::<TcpSocket>(stream.handle);
        if socket.can_send() { 1 } else { 0 }
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_tcp_stream_send_available(ns_handle: u64, socket_handle: u64) -> i32 {
    with_namespace(ns_handle, |state| {
        let Some(SocketObject::TcpStream(stream)) = state.objects.get(&socket_handle).cloned() else {
            return ERR_NOT_FOUND;
        };

        let socket = state.sockets.get::<TcpSocket>(stream.handle);
        if !socket.may_send() {
            return 0;
        }
        socket.send_capacity().saturating_sub(socket.send_queue()) as i32
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_tcp_stream_may_read(ns_handle: u64, socket_handle: u64) -> i32 {
    with_namespace(ns_handle, |state| {
        let Some(SocketObject::TcpStream(stream)) = state.objects.get(&socket_handle).cloned() else {
            return ERR_NOT_FOUND;
        };

        let socket = state.sockets.get::<TcpSocket>(stream.handle);
        if socket.may_recv() { 1 } else { 0 }
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_tcp_stream_may_write(ns_handle: u64, socket_handle: u64) -> i32 {
    with_namespace(ns_handle, |state| {
        let Some(SocketObject::TcpStream(stream)) = state.objects.get(&socket_handle).cloned() else {
            return ERR_NOT_FOUND;
        };

        let socket = state.sockets.get::<TcpSocket>(stream.handle);
        if socket.may_send() { 1 } else { 0 }
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_tcp_stream_close(ns_handle: u64, socket_handle: u64) -> i32 {
    with_namespace(ns_handle, |state| {
        let Some(SocketObject::TcpStream(stream)) = state.objects.get(&socket_handle).cloned() else {
            return ERR_NOT_FOUND;
        };

        let socket = state.sockets.get_mut::<TcpSocket>(stream.handle);
        socket.close();
        state.notify();
        0
    })
    .unwrap_or_else(|rc| rc)
}

// Strict read-only witness for the initial checkpoint tier. No polling,
// draining or mutation occurs. The caller separately excludes external host
// producers and published-port bridges.
fn checkpoint_namespace_fresh(state: &NamespaceState) -> bool {
    matches!(&state.device, NamespaceDevice::Loopback(device) if device.never_transmitted_and_empty()) &&
        state.dns.is_none() && state.closing_streams.is_empty() && state.multicast_refs.is_empty() &&
        state.next_ephemeral_port == 49152 && !state.notify_pending.load(Ordering::Acquire) &&
        state.tcp_outbound_ports.is_empty() && state.tcp_accepted_ports.is_empty() &&
        state.udp_ports.is_empty() && state.icmp_idents.is_empty()
}

// Aggregate read-only witness. Host TCP sockets are not native objects here;
// their reservations must still appear explicitly in `reserved_ports`.
#[repr(i32)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum CheckpointAggregateReason { Ok = 0, LoopbackTraffic = 1, OtherNativeState = 2, SocketCoverage = 3,
    PortMismatch = 4, SocketType = 5, Readiness = 6 }

fn checkpoint_namespace_aggregate_reason(state: &NamespaceState, listeners: &[u64], udp: &[u64], reserved_ports: &[u16]) -> CheckpointAggregateReason {
    use CheckpointAggregateReason::*;
    if !matches!(&state.device, NamespaceDevice::Loopback(device) if device.never_transmitted_and_empty()) { return LoopbackTraffic; }
    if state.dns.is_some() || !state.closing_streams.is_empty() || !state.multicast_refs.is_empty() ||
        state.next_ephemeral_port < 49152 || state.notify_pending.load(Ordering::Acquire) ||
        !state.tcp_outbound_ports.is_empty() || !state.tcp_accepted_ports.is_empty() || !state.icmp_idents.is_empty() { return OtherNativeState; }
    if state.objects.len() != listeners.len() + udp.len() || state.sockets.iter().count() != state.objects.len() { return SocketCoverage; }
    let handles: HashSet<u64> = listeners.iter().chain(udp).copied().collect();
    let ports: HashSet<u16> = reserved_ports.iter().copied().collect();
    if handles.len() != listeners.len() + udp.len() || handles.contains(&0) { return SocketCoverage; }
    if ports.len() != reserved_ports.len() || ports.contains(&0) || ports != state.reserved_tcp_ports { return PortMismatch; }
    let mut listener_ports = HashMap::new();
    let mut udp_ports = HashMap::new();
    let mut all_ports = HashMap::new();
    for &port in reserved_ports { inc_port(&mut all_ports, port); }
    for handle in listeners {
        let Some(SocketObject::TcpListener(listener)) = state.objects.get(handle) else { return SocketType; };
        let Some(port) = listener.local_port else { return Readiness; };
        if !ports.contains(&port) { return PortMismatch; }
        if !listener.pending_accepts.is_empty() ||
            state.sockets.get::<TcpSocket>(listener.handle).state() != TcpState::Listen { return Readiness; }
        inc_port(&mut listener_ports, port);
        inc_port(&mut all_ports, port);
    }
    for handle in udp {
        let Some(SocketObject::UdpSocket(socket)) = state.objects.get(handle) else { return SocketType; };
        let Some(port) = socket.local_port else { return Readiness; };
        if socket.checkpoint_sent_native || state.sockets.get::<UdpSocket>(socket.handle).can_recv() { return Readiness; }
        inc_port(&mut udp_ports, port);
        inc_port(&mut all_ports, port);
    }
    if listener_ports != state.tcp_listener_ports || udp_ports != state.udp_ports || all_ports != state.all_ports { return PortMismatch; }
    Ok
}

fn checkpoint_namespace_aggregate(state: &NamespaceState, listeners: &[u64], udp: &[u64], reserved_ports: &[u16]) -> bool {
    checkpoint_namespace_aggregate_reason(state, listeners, udp, reserved_ports) == CheckpointAggregateReason::Ok
}

// Pointer arrays are validated at the FFI boundary; failures never mutate the namespace.
unsafe fn checkpoint_aggregate_inputs<'a>(listeners: *const u64, listener_count: usize, udp: *const u64,
    udp_count: usize, ports: *const u16, port_count: usize) -> Option<(&'a [u64], &'a [u64], &'a [u16])> {
    if listener_count > 65536 || udp_count > 65536 || port_count > 65536 ||
        (listener_count != 0 && listeners.is_null()) || (udp_count != 0 && udp.is_null()) ||
        (port_count != 0 && ports.is_null()) { return None; }
    Some((if listener_count == 0 { &[] } else { std::slice::from_raw_parts(listeners, listener_count) },
        if udp_count == 0 { &[] } else { std::slice::from_raw_parts(udp, udp_count) },
        if port_count == 0 { &[] } else { std::slice::from_raw_parts(ports, port_count) }))
}

#[no_mangle]
pub unsafe extern "C" fn fiber_netns_checkpoint_aggregate(ns: u64, listeners: *const u64, listener_count: usize,
    udp: *const u64, udp_count: usize, ports: *const u16, port_count: usize, out_cursor: *mut u16) -> i32 {
    if out_cursor.is_null() { return ERR_INVALID_ARG; }
    let Some((listeners, udp, ports)) = checkpoint_aggregate_inputs(listeners, listener_count, udp, udp_count, ports, port_count)
        else { return ERR_INVALID_ARG; };
    with_namespace(ns, |state| {
        if !checkpoint_namespace_aggregate(state, listeners, udp, ports) { return 0; }
        ptr::write(out_cursor, state.next_ephemeral_port);
        1
    }).unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub unsafe extern "C" fn fiber_netns_checkpoint_aggregate_reason(ns: u64, listeners: *const u64, listener_count: usize,
    udp: *const u64, udp_count: usize, ports: *const u16, port_count: usize) -> i32 {
    let Some((listeners, udp, ports)) = checkpoint_aggregate_inputs(listeners, listener_count, udp, udp_count, ports, port_count)
        else { return ERR_INVALID_ARG; };
    with_namespace(ns, |state| checkpoint_namespace_aggregate_reason(state, listeners, udp, ports) as i32)
        .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub unsafe extern "C" fn fiber_netns_checkpoint_install_cursor(ns: u64, listeners: *const u64, listener_count: usize,
    udp: *const u64, udp_count: usize, ports: *const u16, port_count: usize, cursor: u16) -> i32 {
    if cursor < 49152 { return ERR_INVALID_ARG; }
    let Some((listeners, udp, ports)) = checkpoint_aggregate_inputs(listeners, listener_count, udp, udp_count, ports, port_count)
        else { return ERR_INVALID_ARG; };
    with_namespace(ns, |state| {
        if state.next_ephemeral_port != 49152 || !checkpoint_namespace_aggregate(state, listeners, udp, ports) {
            return ERR_INVALID_STATE;
        }
        state.next_ephemeral_port = cursor;
        0
    }).unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_netns_checkpoint_fresh_empty(ns_handle: u64) -> i32 {
    with_namespace(ns_handle, |state| {
        if checkpoint_namespace_fresh(state) && state.objects.is_empty() && state.reserved_tcp_ports.is_empty() &&
            state.tcp_listener_ports.is_empty() && state.all_ports.is_empty() { 1 } else { 0 }
    }).unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_tcp_listener_checkpoint_fresh(ns_handle: u64, socket_handle: u64) -> i32 {
    with_namespace(ns_handle, |state| {
        if !checkpoint_namespace_fresh(state) || state.objects.len() != 1 { return 0; }
        let Some(SocketObject::TcpListener(listener)) = state.objects.get(&socket_handle) else { return ERR_NOT_FOUND; };
        let Some(port) = listener.local_port else { return 0; };
        let clean_ports = state.reserved_tcp_ports.len() == 1 && state.reserved_tcp_ports.contains(&port) &&
            state.tcp_listener_ports.len() == 1 && state.tcp_listener_ports.get(&port) == Some(&1) &&
            state.all_ports.len() == 1 && state.all_ports.get(&port) == Some(&2);
        if clean_ports && listener.pending_accepts.is_empty() && state.sockets.get::<TcpSocket>(listener.handle).state() == TcpState::Listen { 1 } else { 0 }
    }).unwrap_or_else(|rc| rc)
}

// Only a per-listener predicate; the coordinator must separately verify the
// aggregate namespace witness before and after using this result.
#[no_mangle]
pub extern "C" fn fiber_tcp_listener_checkpoint_empty(ns_handle: u64, socket_handle: u64) -> i32 {
    with_namespace(ns_handle, |state| {
        let Some(SocketObject::TcpListener(listener)) = state.objects.get(&socket_handle) else { return ERR_NOT_FOUND; };
        if listener.local_port.is_some() && listener.pending_accepts.is_empty() &&
            state.sockets.get::<TcpSocket>(listener.handle).state() == TcpState::Listen { 1 } else { 0 }
    }).unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_tcp_listener_accept_pending(ns_handle: u64, socket_handle: u64) -> i32 {
    with_namespace(ns_handle, |state| {
        let Some(SocketObject::TcpListener(listener)) = state.objects.get(&socket_handle) else {
            return ERR_NOT_FOUND;
        };

        if listener.pending_accepts.is_empty() { 0 } else { 1 }
    })
    .unwrap_or_else(|rc| rc)
}

fn close_or_linger_tcp_stream(state: &mut NamespaceState, stream: TcpStreamObject) {
    let (should_remove_immediately, send_queue) = {
        let socket = state.sockets.get_mut::<TcpSocket>(stream.handle);
        let remove = match socket.state() {
            TcpState::Closed | TcpState::Listen => true,
            _ => {
                socket.close();
                socket.state() == TcpState::Closed
            }
        };
        (remove, socket.send_queue())
    };

    if should_remove_immediately {
        state.sockets.remove(stream.handle);
        release_stream_port(state, stream.local_port, stream.is_accepted);
    } else {
        let ts = state.last_poll_ms;
        state.closing_streams.push(ClosingStreamEntry {
            handle: stream.handle,
            local_port: stream.local_port,
            is_accepted: stream.is_accepted,
            closed_at_ms: ts,
            last_send_queue: send_queue,
            last_progress_ms: ts,
        });
    }
}

#[no_mangle]
pub extern "C" fn fiber_socket_close(ns_handle: u64, socket_handle: u64) -> i32 {
    with_namespace(ns_handle, |state| {
        let Some(object) = state.objects.remove(&socket_handle) else {
            return ERR_NOT_FOUND;
        };

        match object {
            SocketObject::TcpStream(stream) => {
                close_or_linger_tcp_stream(state, stream);
            }
            SocketObject::TcpListener(listener) => {
                state.sockets.remove(listener.handle);
                if let Some(port) = listener.local_port {
                    dec_port(&mut state.tcp_listener_ports, port);
                    dec_port(&mut state.all_ports, port);
                }
                for pending in listener.pending_accepts {
                    if let Some(SocketObject::TcpStream(stream)) = state.objects.remove(&pending) {
                        close_or_linger_tcp_stream(state, stream);
                    }
                }
            }
            SocketObject::IcmpSocket(icmp) => {
                state.sockets.remove(icmp.handle);
                if let Some(ident) = icmp.ident {
                    state.icmp_idents.remove(&ident);
                }
            }
            SocketObject::UdpSocket(udp) => {
                state.sockets.remove(udp.handle);
                if let Some(port) = udp.local_port {
                    dec_port(&mut state.udp_ports, port);
                    dec_port(&mut state.all_ports, port);
                }
            }
        }

        state.notify();
        0
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_tcp_stream_state(ns_handle: u64, socket_handle: u64) -> i32 {
    with_namespace(ns_handle, |state| {
        let Some(SocketObject::TcpStream(stream)) = state.objects.get(&socket_handle).cloned() else {
            return ERR_NOT_FOUND;
        };

        let socket = state.sockets.get::<TcpSocket>(stream.handle);
        match socket.state() {
            TcpState::Closed => 0,
            TcpState::Listen => 1,
            TcpState::SynSent => 2,
            TcpState::SynReceived => 3,
            TcpState::Established => 4,
            TcpState::FinWait1 => 5,
            TcpState::FinWait2 => 6,
            TcpState::CloseWait => 7,
            TcpState::Closing => 8,
            TcpState::LastAck => 9,
            TcpState::TimeWait => 10,
        }
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_tcp_stream_get_local_endpoint(
    ns_handle: u64,
    socket_handle: u64,
    out_ipv4_be: *mut u32,
    out_port: *mut u16,
) -> i32 {
    with_namespace(ns_handle, |state| {
        let Some(SocketObject::TcpStream(stream)) = state.objects.get(&socket_handle).cloned() else {
            return ERR_NOT_FOUND;
        };

        let socket = state.sockets.get::<TcpSocket>(stream.handle);
        match socket.local_endpoint() {
            Some(endpoint) => write_endpoint(endpoint, out_ipv4_be, out_port),
            None => ERR_INVALID_STATE,
        }
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_tcp_stream_get_remote_endpoint(
    ns_handle: u64,
    socket_handle: u64,
    out_ipv4_be: *mut u32,
    out_port: *mut u16,
) -> i32 {
    with_namespace(ns_handle, |state| {
        let Some(SocketObject::TcpStream(stream)) = state.objects.get(&socket_handle).cloned() else {
            return ERR_NOT_FOUND;
        };

        let socket = state.sockets.get::<TcpSocket>(stream.handle);
        match socket.remote_endpoint() {
            Some(endpoint) => write_endpoint(endpoint, out_ipv4_be, out_port),
            None => ERR_INVALID_STATE,
        }
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_udp_socket_bind(ns_handle: u64, socket_handle: u64, local_port: u16) -> i32 {
    with_namespace(ns_handle, |state| {
        let Some(SocketObject::UdpSocket(udp)) = state.objects.get(&socket_handle).cloned() else {
            return ERR_NOT_FOUND;
        };

        let bind_port = if local_port == 0 {
            let Some(port) = allocate_local_port(state) else {
                return ERR_ADDR_IN_USE;
            };
            port
        } else if is_udp_port_in_use(state, local_port, Some(socket_handle)) {
            return ERR_ADDR_IN_USE;
        } else {
            local_port
        };

        let socket = state.sockets.get_mut::<UdpSocket>(udp.handle);
        if socket.bind(bind_port).is_err() {
            return ERR_PROTOCOL;
        }

        if udp.local_port != Some(bind_port) {
            if let Some(old_port) = udp.local_port {
                dec_port(&mut state.udp_ports, old_port);
                dec_port(&mut state.all_ports, old_port);
            }
            inc_port(&mut state.udp_ports, bind_port);
            inc_port(&mut state.all_ports, bind_port);
        }

        if let Some(SocketObject::UdpSocket(udp_mut)) = state.objects.get_mut(&socket_handle) {
            udp_mut.local_port = Some(bind_port);
        }

        state.notify();
        0
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_udp_socket_send_to(
    ns_handle: u64,
    socket_handle: u64,
    remote_ipv4_be: u32,
    remote_port: u16,
    data: *const u8,
    len: usize,
    out_written: *mut usize,
) -> i32 {
    if data.is_null() || out_written.is_null() {
        return ERR_INVALID_ARG;
    }

    // Maximum IPv4 UDP payload; larger datagrams fail with EMSGSIZE.
    if len > 65507 {
        return ERR_MSG_SIZE;
    }

    with_namespace(ns_handle, |state| {
        let Some(SocketObject::UdpSocket(udp)) = state.objects.get(&socket_handle).cloned() else {
            return ERR_NOT_FOUND;
        };

        let [a, b, c, d] = remote_ipv4_be.to_be_bytes();
        let remote_ip = Ipv4Address::new(a, b, c, d);
        let endpoint = IpEndpoint::new(IpAddress::Ipv4(remote_ip), remote_port);
        let socket = state.sockets.get_mut::<UdpSocket>(udp.handle);
        let slice = unsafe { std::slice::from_raw_parts(data, len) };

        match socket.send_slice(slice, endpoint) {
            Ok(()) => {
                if let Some(SocketObject::UdpSocket(current)) = state.objects.get_mut(&socket_handle) {
                    current.checkpoint_sent_native = true;
                }
                unsafe { ptr::write(out_written, len) };
                0
            }
            Err(_) => ERR_WOULD_BLOCK,
        }
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_udp_socket_recv_from(
    ns_handle: u64,
    socket_handle: u64,
    buffer: *mut u8,
    len: usize,
    out_read: *mut usize,
    out_ipv4_be: *mut u32,
    out_port: *mut u16,
) -> i32 {
    if buffer.is_null() || out_read.is_null() {
        return ERR_INVALID_ARG;
    }

    with_namespace(ns_handle, |state| {
        let Some(SocketObject::UdpSocket(udp)) = state.objects.get(&socket_handle).cloned() else {
            return ERR_NOT_FOUND;
        };

        let socket = state.sockets.get_mut::<UdpSocket>(udp.handle);
        if !socket.can_recv() {
            return ERR_WOULD_BLOCK;
        }

        let slice = unsafe { std::slice::from_raw_parts_mut(buffer, len) };
        match socket.recv_slice(slice) {
            Ok((read, metadata)) => {
                unsafe { ptr::write(out_read, read) };
                write_endpoint(metadata.endpoint, out_ipv4_be, out_port)
            }
            Err(_) => ERR_WOULD_BLOCK,
        }
    })
    .unwrap_or_else(|rc| rc)
}

// Read-only conservative witness: no native sends (including empty datagrams),
// no loopback packet has ever been emitted, and the receive queue is empty.
// The coordinator must independently exclude external producers and mutations.
#[no_mangle]
pub extern "C" fn fiber_udp_socket_checkpoint_empty(ns_handle: u64, socket_handle: u64) -> i32 {
    with_namespace(ns_handle, |state| {
        let Some(SocketObject::UdpSocket(udp)) = state.objects.get(&socket_handle) else { return ERR_NOT_FOUND; };
        let socket = state.sockets.get::<UdpSocket>(udp.handle);
        if udp.local_port.is_some() && !udp.checkpoint_sent_native && !socket.can_recv() &&
            matches!(&state.device, NamespaceDevice::Loopback(device) if device.never_transmitted_and_empty()) { 1 } else { 0 }
    }).unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_udp_socket_can_read(ns_handle: u64, socket_handle: u64) -> i32 {
    with_namespace(ns_handle, |state| {
        let Some(SocketObject::UdpSocket(udp)) = state.objects.get(&socket_handle).cloned() else {
            return ERR_NOT_FOUND;
        };

        let socket = state.sockets.get::<UdpSocket>(udp.handle);
        if socket.can_recv() { 1 } else { 0 }
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_udp_socket_can_write(ns_handle: u64, socket_handle: u64) -> i32 {
    with_namespace(ns_handle, |state| {
        let Some(SocketObject::UdpSocket(udp)) = state.objects.get(&socket_handle).cloned() else {
            return ERR_NOT_FOUND;
        };

        let socket = state.sockets.get::<UdpSocket>(udp.handle);
        if socket.can_send() { 1 } else { 0 }
    })
    .unwrap_or_else(|rc| rc)
}

#[no_mangle]
pub extern "C" fn fiber_udp_socket_get_local_endpoint(
    ns_handle: u64,
    socket_handle: u64,
    out_ipv4_be: *mut u32,
    out_port: *mut u16,
) -> i32 {
    with_namespace(ns_handle, |state| {
        let Some(SocketObject::UdpSocket(udp)) = state.objects.get(&socket_handle).cloned() else {
            return ERR_NOT_FOUND;
        };

        let socket = state.sockets.get::<UdpSocket>(udp.handle);
        match socket.endpoint() {
            IpListenEndpoint { addr: Some(IpAddress::Ipv4(ipv4)), port } => {
                if !out_ipv4_be.is_null() {
                    unsafe { ptr::write(out_ipv4_be, encode_ipv4_be(ipv4)) };
                }
                if !out_port.is_null() {
                    unsafe { ptr::write(out_port, port) };
                }
                0
            }
            IpListenEndpoint { addr: None, port } => {
                if !out_ipv4_be.is_null() {
                    unsafe { ptr::write(out_ipv4_be, 0) };
                }
                if !out_port.is_null() {
                    unsafe { ptr::write(out_port, port) };
                }
                0
            }
        }
    })
    .unwrap_or_else(|rc| rc)
}

/// Explicit owner-installed IPv4 default route for the raw-IP device.
#[no_mangle]
pub extern "C" fn fiber_netns_tunnel_set_default_gateway(handle: u64, gateway_be: u32) -> i32 {
    with_tunnel(handle, |state| {
        if gateway_be == 0 {
            state.iface.routes_mut().remove_default_ipv4_route();
            state.notify();
            return 0;
        }
        let gateway = Ipv4Address::from(gateway_be.to_be_bytes());
        if !IpAddress::Ipv4(gateway).is_unicast() { return ERR_INVALID_ARG; }
        if state.iface.routes_mut().add_default_ipv4_route(gateway).is_err() { return ERR_INVALID_STATE; }
        state.notify();
        0
    })
}

/// Linux ping datagrams, restricted to tunnel namespaces and Echo Request/Reply.
#[no_mangle]
pub extern "C" fn fiber_icmp_socket_create_sized(ns_handle: u64, send_bytes: usize, recv_bytes: usize) -> u64 {
    let mut result = 0;
    let rc = with_tunnel(ns_handle, |state| {
        let (send, recv) = normalize_buffer_sizes(send_bytes, recv_bytes);
        let handle = add_icmp_socket_sized(state, send, recv);
        result = alloc_handle();
        state.objects.insert(result, SocketObject::IcmpSocket(IcmpSocketObject { handle, ident: None }));
        0
    });
    if rc == 0 { result } else { 0 }
}

#[no_mangle]
pub extern "C" fn fiber_icmp_socket_bind(ns_handle: u64, socket_handle: u64, ident: u16) -> i32 {
    with_tunnel(ns_handle, |state| {
        let Some(SocketObject::IcmpSocket(obj)) = state.objects.get(&socket_handle).cloned() else { return ERR_NOT_FOUND; };
        if obj.ident.is_some() { return ERR_INVALID_STATE; }
        let ident = if ident == 0 {
            let Some(id) = (1..=u16::MAX).find(|id| !state.icmp_idents.contains(id)) else { return ERR_ADDR_IN_USE; };
            id
        } else { ident };
        if state.icmp_idents.contains(&ident) { return ERR_ADDR_IN_USE; }
        if state.sockets.get_mut::<IcmpSocket>(obj.handle).bind(icmp::Endpoint::Ident(ident)).is_err() {
            return ERR_INVALID_STATE;
        }
        state.icmp_idents.insert(ident);
        if let Some(SocketObject::IcmpSocket(obj)) = state.objects.get_mut(&socket_handle) { obj.ident = Some(ident); }
        state.notify();
        0
    })
}

#[no_mangle]
pub unsafe extern "C" fn fiber_icmp_socket_send_to(ns_handle: u64, socket_handle: u64, remote_ipv4_be: u32,
    data: *const u8, len: usize, out_written: *mut usize) -> i32 {
    if data.is_null() || out_written.is_null() { return ERR_INVALID_ARG; }
    with_tunnel(ns_handle, |state| {
        let Some(SocketObject::IcmpSocket(obj)) = state.objects.get(&socket_handle).cloned() else { return ERR_NOT_FOUND; };
        let Some(ident) = obj.ident else { return ERR_INVALID_STATE; };
        let NamespaceDevice::Tunnel(device) = &state.device else { return ERR_INVALID_STATE; };
        if len < 8 || len > device.capabilities().max_transmission_unit.saturating_sub(20) { return ERR_MSG_SIZE; }
        let input = unsafe { std::slice::from_raw_parts(data, len) };
        // SOCK_DGRAM/IPPROTO_ICMP is the Linux ping socket, not arbitrary raw IP.
        if input[0] != 8 || input[1] != 0 { return ERR_PROTOCOL; }
        let remote = IpAddress::Ipv4(Ipv4Address::from(remote_ipv4_be.to_be_bytes()));
        let sock = state.sockets.get_mut::<IcmpSocket>(obj.handle);
        match sock.send(len, remote) {
            Ok(packet) => {
                packet.copy_from_slice(input);
                packet[4..6].copy_from_slice(&ident.to_be_bytes());
                let mut icmp = smoltcp::wire::Icmpv4Packet::new_unchecked(packet);
                icmp.fill_checksum();
                unsafe { ptr::write(out_written, len) };
                state.notify();
                0
            }
            Err(icmp::SendError::BufferFull) => ERR_WOULD_BLOCK,
            Err(_) => ERR_PROTOCOL,
        }
    })
}

#[no_mangle]
pub unsafe extern "C" fn fiber_icmp_socket_recv_from(ns_handle: u64, socket_handle: u64,
    out: *mut u8, cap: usize, out_read: *mut usize, out_ipv4: *mut u32) -> i32 {
    if out.is_null() || out_read.is_null() || out_ipv4.is_null() { return ERR_INVALID_ARG; }
    with_tunnel(ns_handle, |state| {
        let Some(SocketObject::IcmpSocket(obj)) = state.objects.get(&socket_handle).cloned() else { return ERR_NOT_FOUND; };
        let sock = state.sockets.get_mut::<IcmpSocket>(obj.handle);
        while let Ok((bytes, IpAddress::Ipv4(addr))) = sock.recv() {
            if bytes.len() < 8 || bytes[0] != 0 || bytes[1] != 0 { continue; }
            let len = cap.min(bytes.len());
            unsafe {
                ptr::copy_nonoverlapping(bytes.as_ptr(), out, len);
                ptr::write(out_read, len);
                ptr::write(out_ipv4, encode_ipv4_be(addr));
            }
            return 0;
        }
        ERR_WOULD_BLOCK
    })
}

#[no_mangle]
pub extern "C" fn fiber_icmp_socket_can_read(ns_handle: u64, socket_handle: u64) -> i32 {
    with_tunnel(ns_handle, |state| {
        let Some(SocketObject::IcmpSocket(obj)) = state.objects.get(&socket_handle) else { return ERR_NOT_FOUND; };
        state.sockets.get::<IcmpSocket>(obj.handle).can_recv() as i32
    })
}

#[no_mangle]
pub extern "C" fn fiber_icmp_socket_can_write(ns_handle: u64, socket_handle: u64) -> i32 {
    with_tunnel(ns_handle, |state| {
        let Some(SocketObject::IcmpSocket(obj)) = state.objects.get(&socket_handle) else { return ERR_NOT_FOUND; };
        state.sockets.get::<IcmpSocket>(obj.handle).can_send() as i32
    })
}

#[no_mangle]
pub extern "C" fn fiber_icmp_socket_get_local_endpoint(ns_handle: u64, socket_handle: u64,
    out_ipv4: *mut u32, out_ident: *mut u16) -> i32 {
    if out_ipv4.is_null() || out_ident.is_null() { return ERR_INVALID_ARG; }
    with_tunnel(ns_handle, |state| {
        let Some(SocketObject::IcmpSocket(obj)) = state.objects.get(&socket_handle) else { return ERR_NOT_FOUND; };
        unsafe { ptr::write(out_ipv4, state.ipv4_be); ptr::write(out_ident, obj.ident.unwrap_or(0)); }
        0
    })
}

#[cfg(test)]
mod checkpoint_aggregate_tests {
    use super::*;

    unsafe fn witness(ns: u64, listeners: &[u64], udp: &[u64], ports: &[u16]) -> (i32, u16) {
        let mut cursor = 0;
        let rc = fiber_netns_checkpoint_aggregate(ns, listeners.as_ptr(), listeners.len(), udp.as_ptr(), udp.len(),
            ports.as_ptr(), ports.len(), &mut cursor);
        (rc, cursor)
    }

    unsafe fn reason(ns: u64, listeners: &[u64], udp: &[u64], ports: &[u16]) -> i32 {
        fiber_netns_checkpoint_aggregate_reason(ns, listeners.as_ptr(), listeners.len(), udp.as_ptr(), udp.len(),
            ports.as_ptr(), ports.len())
    }

    #[test]
    fn exact_inventory_and_cursor_restore_are_read_only_and_fail_closed() {
        let source = fiber_netns_create_loopback(0x0a590002, 24);
        let listener = fiber_tcp_listener_create(source);
        let datagram = fiber_udp_socket_create(source);
        assert_eq!(fiber_netns_reserve_tcp_port(source, 5555), 0);
        assert_eq!(fiber_tcp_listener_listen(source, listener, 5555, 4), 0);
        assert_eq!(fiber_udp_socket_bind(source, datagram, 5353), 0);
        let mut host_port = 0;
        assert_eq!(fiber_netns_allocate_ephemeral_port(source, &mut host_port), 0);
        assert_eq!(host_port, 49152);
        let listeners = [listener]; let udp = [datagram]; let ports = [5555, host_port];
        assert_eq!(unsafe { witness(source, &listeners, &udp, &ports) }, (1, 49153));
        assert_eq!(unsafe { reason(source, &listeners, &udp, &ports) }, CheckpointAggregateReason::Ok as i32);
        assert_eq!(unsafe { reason(source, &listeners, &[], &ports) }, CheckpointAggregateReason::SocketCoverage as i32);
        assert_eq!(unsafe { reason(source, &listeners, &udp, &[5555]) }, CheckpointAggregateReason::PortMismatch as i32);
        assert_eq!(unsafe { reason(source, &udp, &listeners, &ports) }, CheckpointAggregateReason::SocketType as i32);
        assert_eq!(unsafe { witness(source, &listeners, &[], &ports) }.0, 0);
        assert_eq!(unsafe { witness(source, &listeners, &udp, &[5555]) }.0, 0);
        assert_eq!(unsafe { witness(source, &[listener, listener], &udp, &ports) }.0, 0);
        assert_eq!(unsafe { witness(source, &listeners, &udp, &ports) }, (1, 49153));

        let target = fiber_netns_create_loopback(0x0a590002, 24);
        let target_listener = fiber_tcp_listener_create(target);
        let target_udp = fiber_udp_socket_create(target);
        assert_eq!(fiber_netns_reserve_tcp_port(target, 5555), 0);
        assert_eq!(fiber_tcp_listener_listen(target, target_listener, 5555, 4), 0);
        assert_eq!(fiber_udp_socket_bind(target, target_udp, 5353), 0);
        assert_eq!(fiber_netns_reserve_tcp_port(target, host_port), 0);
        let tl = [target_listener]; let tu = [target_udp];
        assert_eq!(unsafe { witness(target, &tl, &tu, &ports) }, (1, 49152));
        assert_eq!(unsafe { fiber_netns_checkpoint_install_cursor(target, tl.as_ptr(), 1, tu.as_ptr(), 1,
            ports.as_ptr(), 1, 49153) }, ERR_INVALID_STATE);
        assert_eq!(unsafe { witness(target, &tl, &tu, &ports) }, (1, 49152));
        assert_eq!(unsafe { fiber_netns_checkpoint_install_cursor(target, tl.as_ptr(), 1, tu.as_ptr(), 1,
            ports.as_ptr(), 2, 49153) }, 0);
        assert_eq!(unsafe { witness(target, &tl, &tu, &ports) }, (1, 49153));
        let unknown = fiber_udp_socket_create(source);
        assert_eq!(unsafe { witness(source, &listeners, &udp, &ports) }.0, 0);
        assert_eq!(unsafe { reason(source, &listeners, &[datagram, unknown], &ports) }, CheckpointAggregateReason::Readiness as i32);
        assert_eq!(fiber_socket_close(source, unknown), 0);
        let payload = [42u8]; let mut written = 0;
        assert_eq!(unsafe { fiber_udp_socket_send_to(source, datagram, 0x0a590002, 5353,
            payload.as_ptr(), payload.len(), &mut written) }, 0);
        assert_eq!(unsafe { witness(source, &listeners, &udp, &ports) }.0, 0);
        assert_eq!(fiber_netns_destroy(source), 0);
        assert_eq!(fiber_netns_destroy(target), 0);
    }
}

#[cfg(test)]
mod tunnel_ping_tests {
    use super::*;

    #[test]
    fn tunnel_ping_socket_routes_and_receives_echo_reply() {
        let ns = fiber_netns_create_tunnel(0x0a580002, 24, 1280);
        assert_ne!(ns, 0);
        assert_eq!(fiber_netns_tunnel_set_default_gateway(ns, 0x0a580001), 0);
        assert_eq!(with_tunnel(ns, |state| {
            state.iface.routes_mut().update(|routes| {
                assert_eq!(routes.len(), 1);
                assert_eq!(routes[0].via_router, IpAddress::Ipv4(Ipv4Address::new(10,88,0,1)));
                assert_eq!(routes[0].cidr.prefix_len(),0);
            });
            0
        }), 0);
        let socket = fiber_icmp_socket_create_sized(ns, 4096, 4096);
        assert_ne!(socket, 0);
        assert_eq!(fiber_icmp_socket_bind(ns, socket, 0x1234), 0);
        let data = [8, 0, 0, 0, 0, 0, 0, 1, 0xab, 0xcd];
        let mut written = 0;
        // Off-subnet destination proves the actual smoltcp route is installed.
        assert_eq!(unsafe { fiber_icmp_socket_send_to(ns, socket, 0xc0000201, data.as_ptr(), data.len(), &mut written) }, 0);
        assert_eq!(written, data.len());
        assert_eq!(fiber_netns_poll(ns, 1, ptr::null_mut()), 0);
        let mut packet = [0u8; 1280];
        let mut length = 0;
        assert_eq!(unsafe { fiber_netns_tunnel_tx(ns, packet.as_mut_ptr(), packet.len(), &mut length) }, 1);
        assert_eq!(length, 30);
        assert_eq!(&packet[12..20], &[10,88,0,2,192,0,2,1]);
        assert_eq!(&packet[24..28], &[0x12,0x34,0,1]);
        // Simulate the test peer's normal echo reply; no external network.
        let source: [u8;4] = packet[12..16].try_into().unwrap();
        packet.copy_within(16..20,12);
        packet[16..20].copy_from_slice(&source);
        packet[20] = 0;
        smoltcp::wire::Ipv4Packet::new_unchecked(&mut packet[..20]).fill_checksum();
        smoltcp::wire::Icmpv4Packet::new_unchecked(&mut packet[20..length]).fill_checksum();
        assert_eq!(unsafe { fiber_netns_tunnel_rx(ns, packet.as_ptr(), length) }, 0);
        assert_eq!(fiber_netns_poll(ns, 2, ptr::null_mut()), 0);
        let mut reply = [0u8;32];
        let mut read = 0;
        let mut remote = 0;
        assert_eq!(unsafe { fiber_icmp_socket_recv_from(ns, socket, reply.as_mut_ptr(), reply.len(), &mut read, &mut remote) }, 0);
        assert_eq!(read, data.len());
        assert_eq!(remote, 0xc0000201);
        assert_eq!(&reply[4..10], &[0x12,0x34,0,1,0xab,0xcd]);
        assert_eq!(fiber_netns_tunnel_set_default_gateway(ns, 0), 0);
        assert_eq!(with_tunnel(ns, |state| {
            state.iface.routes_mut().update(|routes| assert!(routes.is_empty()));
            0
        }), 0);
        assert_eq!(fiber_socket_close(ns, socket), 0);
        assert_eq!(fiber_netns_destroy(ns), 0);
        let nat = fiber_netns_create_loopback(0x0a580002,24);
        assert_eq!(fiber_icmp_socket_create_sized(nat,4096,4096),0);
        assert_eq!(fiber_netns_tunnel_set_default_gateway(nat,0x0a580001),ERR_INVALID_STATE);
        assert_eq!(fiber_netns_destroy(nat),0);
    }
}

#[cfg(feature = "browser-smp-probe")]
#[path = "../../tests/browser/smp/thread_probe.rs"]
mod browser_smp_probe;

pub use fiberish_kernel as kernel;
