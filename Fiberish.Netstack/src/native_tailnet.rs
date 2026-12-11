//! Native-only, embedded tailscale-rs socket transport. No TUN, host daemon,
//! listener, subnet router or exit-node configuration. The caller owns each
//! handle on the guest scheduler; Tokio tasks only see owned buffers.
#[cfg(all(
    feature = "native-tailnet",
    any(target_os = "macos", target_os = "linux")
))]
mod implementation {
    use std::{
        net::{IpAddr, Ipv4Addr, SocketAddr},
        sync::{
            atomic::{AtomicI32, AtomicUsize, Ordering},
            Arc, Mutex,
        },
        time::Duration,
    };
    use tailscale::{AuthState, Config, Device};
    use tokio::{runtime::Runtime, sync::mpsc, task::JoinHandle};

    const PENDING: i32 = 0;
    const READY: i32 = 1;
    const AUTH_NEEDED: i32 = 2;
    const EAGAIN: i32 = -11;
    const ENETUNREACH: i32 = -101;
    const ECONNRESET: i32 = -104;
    const ETIMEDOUT: i32 = -110;
    const EINVAL: i32 = -22;
    const MAX_FLOWS: usize = 128;
    const MAX_DATAGRAM: usize = 65507;

    enum Login {
        Pending,
        Auth(String),
        Ready(Arc<Device>),
        Failed,
    }

    struct Session {
        runtime: Runtime,
        login: Arc<Mutex<Login>>,
        task: JoinHandle<()>,
        flows: Arc<AtomicUsize>,
        next_port: u16,
    }

    struct Flow {
        status: Arc<AtomicI32>,
        tx: mpsc::Sender<Vec<u8>>,
        rx: mpsc::Receiver<Vec<u8>>,
        pending: Option<(Vec<u8>, usize)>,
        eof: bool,
        udp: bool,
        task: JoinHandle<()>,
    }

    // Keep the slot until the async socket is actually released, including
    // queued writes being drained after a guest closes its descriptor.
    struct FlowPermit(Arc<AtomicUsize>);
    impl Drop for FlowPermit {
        fn drop(&mut self) {
            self.0.fetch_sub(1, Ordering::Relaxed);
        }
    }

    impl Drop for Flow {
        fn drop(&mut self) {
            if self.status.load(Ordering::Acquire) != READY {
                self.task.abort();
            }
            // For an established socket, dropping tx closes the async
            // sender; its receiver drains the already-accepted writes.
            // The task remains bounded by the send timeouts and flow permit.
        }
    }

    impl Flow {
        fn fill(&mut self) {
            if self.pending.is_none() && !self.eof {
                match self.rx.try_recv() {
                    Ok(data) => self.pending = Some((data, 0)),
                    Err(mpsc::error::TryRecvError::Disconnected) => self.eof = true,
                    Err(mpsc::error::TryRecvError::Empty) => {}
                }
            }
        }
    }

    fn tailnet_ip(ip: u32) -> bool {
        ip & 0xffc0_0000 == 0x6440_0000
    }

    async fn authorize(login: Arc<Mutex<Login>>) -> Result<(), ()> {
        let config = Config {
            requested_hostname: Some("podish-native".into()),
            ephemeral: true,
            ..Default::default()
        };
        // Never read TS_AUTH_KEY, host state files or environment control URLs.
        let dev = Device::new(&config, None).await.map_err(|_| ())?;
        loop {
            match dev.is_authorized().await.map_err(|_| ())? {
                AuthState::Authorized => {
                    // Wait for the authenticated netmap to assign an address.
                    let ip = dev.ipv4_addr().await.map_err(|_| ())?;
                    if !tailnet_ip(u32::from(ip)) {
                        return Err(());
                    }
                    *login.lock().unwrap() = Login::Ready(Arc::new(dev));
                    return Ok(());
                }
                AuthState::NotAuthorized(url) => {
                    if url.scheme() != "https"
                        || !matches!(
                            url.host_str(),
                            Some("login.tailscale.com" | "controlplane.tailscale.com")
                        )
                        || !url.username().is_empty()
                        || url.password().is_some()
                        || url.port().is_some()
                        || url.fragment().is_some()
                    {
                        return Err(());
                    }
                    *login.lock().unwrap() = Login::Auth(url.to_string());
                    // tailscale-rs follows up registration on this same device.
                    tokio::time::sleep(Duration::from_secs(1)).await;
                }
            }
        }
    }

    #[no_mangle]
    pub extern "C" fn fiber_native_tailnet_supported() -> i32 {
        1
    }

    #[no_mangle]
    pub extern "C" fn fiber_native_tailnet_start() -> usize {
        let Ok(runtime) = tokio::runtime::Builder::new_multi_thread()
            .worker_threads(2)
            .enable_all()
            .build()
        else {
            return 0;
        };
        let login = Arc::new(Mutex::new(Login::Pending));
        let state = login.clone();
        let task = runtime.spawn(async move {
            if !matches!(
                tokio::time::timeout(Duration::from_secs(600), authorize(state.clone())).await,
                Ok(Ok(()))
            ) {
                *state.lock().unwrap() = Login::Failed;
            }
        });
        Box::into_raw(Box::new(Session {
            runtime,
            login,
            task,
            flows: Arc::new(AtomicUsize::new(0)),
            next_port: 49152,
        })) as usize
    }

    // All pointers and handles here are borrowed for the duration of the FFI
    // call only. Status copies expose no keys, logs or netmap.
    #[no_mangle]
    pub unsafe extern "C" fn fiber_native_tailnet_status(
        handle: usize,
        out: *mut u8,
        cap: usize,
    ) -> i32 {
        if handle == 0 || out.is_null() {
            return EINVAL;
        }
        let s = &*(handle as *const Session);
        match &*s.login.lock().unwrap() {
            Login::Pending => PENDING,
            Login::Ready(_) => READY,
            Login::Failed => ENETUNREACH,
            Login::Auth(url) => {
                if url.len() >= cap {
                    return EINVAL;
                }
                std::ptr::copy_nonoverlapping(url.as_ptr(), out, url.len());
                *out.add(url.len()) = 0;
                AUTH_NEEDED
            }
        }
    }

    #[no_mangle]
    pub unsafe extern "C" fn fiber_native_tailnet_stop(handle: usize) {
        if handle == 0 {
            return;
        }
        let s = Box::from_raw(handle as *mut Session);
        s.task.abort();
        let login = std::mem::replace(&mut *s.login.lock().unwrap(), Login::Failed);
        if let Login::Ready(dev) = login {
            if let Ok(dev) = Arc::try_unwrap(dev) {
                s.runtime
                    .block_on(dev.shutdown(Some(Duration::from_secs(2))));
            }
        }
        // The runtime owns all background socket tasks, including pending login.
        s.runtime.shutdown_timeout(Duration::from_secs(2));
    }

    async fn serve_tcp(
        dev: Arc<Device>,
        remote: SocketAddr,
        status: Arc<AtomicI32>,
        mut from_guest: mpsc::Receiver<Vec<u8>>,
        to_guest: mpsc::Sender<Vec<u8>>,
    ) -> Result<(), i32> {
        let socket = tokio::time::timeout(Duration::from_secs(30), dev.tcp_connect(remote))
            .await
            .map_err(|_| ETIMEDOUT)?
            .map_err(|_| -111)?;
        status.store(READY, Ordering::Release);
        let send = async {
            while let Some(data) = from_guest.recv().await {
                let mut sent = 0;
                while sent < data.len() {
                    let n =
                        tokio::time::timeout(Duration::from_secs(30), socket.send(&data[sent..]))
                            .await
                            .map_err(|_| ETIMEDOUT)?
                            .map_err(|_| ECONNRESET)?;
                    if n == 0 {
                        return Err(ECONNRESET);
                    }
                    sent += n;
                }
            }
            Ok::<(), i32>(())
        };
        let recv = async {
            let mut buf = vec![0; 16384];
            loop {
                let n = socket.recv(&mut buf).await.map_err(|_| ECONNRESET)?;
                if n == 0 {
                    break;
                }
                if to_guest.send(buf[..n].to_vec()).await.is_err() {
                    break;
                }
            }
            drop(to_guest);
            Ok::<(), i32>(())
        };
        // Once the guest closes its send queue, finish the accepted writes
        // and release the socket without waiting indefinitely for peer EOF.
        // EOF from the peer does not prevent the guest sending its last bytes.
        tokio::pin!(send, recv);
        tokio::select! {
            result = &mut send => result,
            result = &mut recv => { result?; send.await }
        }
    }

    async fn serve_udp(
        dev: Arc<Device>,
        remote: SocketAddr,
        local_port: u16,
        status: Arc<AtomicI32>,
        mut from_guest: mpsc::Receiver<Vec<u8>>,
        to_guest: mpsc::Sender<Vec<u8>>,
    ) -> Result<(), i32> {
        let ip = tokio::time::timeout(Duration::from_secs(10), dev.ipv4_addr())
            .await
            .map_err(|_| ETIMEDOUT)?
            .map_err(|_| ENETUNREACH)?;
        let socket = tokio::time::timeout(
            Duration::from_secs(10),
            dev.udp_bind((ip, local_port).into()),
        )
        .await
        .map_err(|_| ETIMEDOUT)?
        .map_err(|_| -98)?;
        status.store(READY, Ordering::Release);
        let send = async {
            while let Some(data) = from_guest.recv().await {
                tokio::time::timeout(Duration::from_secs(30), socket.send_to(remote, &data))
                    .await
                    .map_err(|_| ETIMEDOUT)?
                    .map_err(|_| ECONNRESET)?;
            }
            Ok::<(), i32>(())
        };
        let recv = async {
            let mut buf = vec![0; MAX_DATAGRAM];
            loop {
                let (source, n) = socket.recv_from(&mut buf).await.map_err(|_| ECONNRESET)?;
                // A guest NAT datagram flow is connected to one exact peer/port.
                if source == remote && to_guest.send(buf[..n].to_vec()).await.is_err() {
                    break;
                }
            }
            Ok::<(), i32>(())
        };
        // Once the guest closes its send queue, finish the accepted writes
        // and release the socket without waiting indefinitely for peer EOF.
        // EOF from the peer does not prevent the guest sending its last bytes.
        tokio::pin!(send, recv);
        tokio::select! {
            result = &mut send => result,
            result = &mut recv => { result?; send.await }
        }
    }

    #[no_mangle]
    pub unsafe extern "C" fn fiber_native_tailnet_open(
        handle: usize,
        ip: u32,
        port: u16,
        udp: i32,
    ) -> usize {
        if handle == 0 || !tailnet_ip(ip) || port == 0 || !matches!(udp, 0 | 1) {
            return 0;
        }
        let session = &mut *(handle as *mut Session);
        let dev = match &*session.login.lock().unwrap() {
            Login::Ready(dev) => dev.clone(),
            _ => return 0,
        };
        if session.flows.load(Ordering::Relaxed) >= MAX_FLOWS {
            return 0;
        }
        session.flows.fetch_add(1, Ordering::Relaxed);
        let permit = FlowPermit(session.flows.clone());
        let remote = SocketAddr::new(IpAddr::V4(Ipv4Addr::from(ip)), port);
        let local_port = session.next_port;
        session.next_port = if local_port == u16::MAX {
            49152
        } else {
            local_port + 1
        };
        let status = Arc::new(AtomicI32::new(PENDING));
        let task_status = status.clone();
        let (tx, from_guest) = mpsc::channel(8);
        let (to_guest, rx) = mpsc::channel(8);
        let task = session.runtime.spawn(async move {
            let _permit = permit;
            let result = async {
                // A CGNAT address alone is not a peer or a route. Do not
                // select an exit/subnet router or use the host IP stack.
                match tokio::time::timeout(
                    Duration::from_secs(10),
                    dev.peer_by_tailnet_ip(remote.ip()),
                )
                .await
                {
                    Ok(Ok(Some(_))) => {}
                    _ => return Err(ENETUNREACH),
                }
                if udp == 1 {
                    serve_udp(
                        dev,
                        remote,
                        local_port,
                        task_status.clone(),
                        from_guest,
                        to_guest,
                    )
                    .await
                } else {
                    serve_tcp(dev, remote, task_status.clone(), from_guest, to_guest).await
                }
            }
            .await;
            if let Err(errno) = result {
                task_status.store(errno, Ordering::Release);
            }
        });
        Box::into_raw(Box::new(Flow {
            status,
            tx,
            rx,
            pending: None,
            eof: false,
            udp: udp == 1,
            task,
        })) as usize
    }

    // Pending=0; connected bit 1; readable 2; writable 4; EOF 8; or -errno.
    #[no_mangle]
    pub unsafe extern "C" fn fiber_native_tailnet_poll(handle: usize) -> i32 {
        if handle == 0 {
            return EINVAL;
        }
        let flow = &mut *(handle as *mut Flow);
        let status = flow.status.load(Ordering::Acquire);
        if status != READY {
            return status;
        }
        flow.fill();
        READY
            | (if flow.pending.is_some() || flow.eof {
                2
            } else {
                0
            })
            | (if flow.tx.capacity() > 0 && !flow.tx.is_closed() {
                4
            } else {
                0
            })
            | (if flow.eof { 8 } else { 0 })
    }

    #[no_mangle]
    pub unsafe extern "C" fn fiber_native_tailnet_send(
        handle: usize,
        input: *const u8,
        len: usize,
    ) -> i32 {
        if handle == 0 || (len > 0 && input.is_null()) {
            return EINVAL;
        }
        let flow = &mut *(handle as *mut Flow);
        let status = flow.status.load(Ordering::Acquire);
        if status != READY {
            return if status == PENDING { EAGAIN } else { status };
        }
        if flow.udp && len > MAX_DATAGRAM {
            return -90;
        }
        let n = if flow.udp { len } else { len.min(16384) };
        let data = if n == 0 {
            Vec::new()
        } else {
            std::slice::from_raw_parts(input, n).to_vec()
        };
        match flow.tx.try_send(data) {
            Ok(()) => n as i32,
            Err(mpsc::error::TrySendError::Full(_)) => EAGAIN,
            Err(mpsc::error::TrySendError::Closed(_)) => ECONNRESET,
        }
    }

    #[no_mangle]
    pub unsafe extern "C" fn fiber_native_tailnet_recv(
        handle: usize,
        out: *mut u8,
        cap: usize,
    ) -> i32 {
        if handle == 0 || (cap > 0 && out.is_null()) {
            return EINVAL;
        }
        let flow = &mut *(handle as *mut Flow);
        let status = flow.status.load(Ordering::Acquire);
        if status != READY {
            return if status == PENDING { EAGAIN } else { status };
        }
        flow.fill();
        if let Some((data, pos)) = flow.pending.as_mut() {
            let n = (data.len() - *pos).min(cap);
            if n > 0 {
                std::ptr::copy_nonoverlapping(data[*pos..].as_ptr(), out, n);
            }
            *pos += n;
            // TCP preserves unread bytes; a truncated UDP datagram is consumed.
            if flow.udp || *pos == data.len() {
                flow.pending = None;
            }
            n as i32
        } else if flow.eof && !flow.udp {
            0
        } else if flow.eof {
            ECONNRESET
        } else {
            EAGAIN
        }
    }

    #[no_mangle]
    pub unsafe extern "C" fn fiber_native_tailnet_close(handle: usize) {
        if handle != 0 {
            drop(Box::from_raw(handle as *mut Flow));
        }
    }

    #[cfg(test)]
    mod tests {
        use super::*;
        #[test]
        fn only_tailnet_cgnat() {
            assert!(tailnet_ip(0x6440_0000));
            assert!(tailnet_ip(0x647f_ffff));
            assert!(!tailnet_ip(0x643f_ffff));
            assert!(!tailnet_ip(0x6480_0000));
            assert!(!tailnet_ip(0x7f00_0001));
        }

        #[tokio::test]
        async fn flow_buffers_are_nonblocking_bounded_and_preserve_socket_semantics() {
            for udp in [false, true] {
                let (tx, mut from_guest) = mpsc::channel(1);
                let (to_guest, rx) = mpsc::channel(1);
                let flow = Box::new(Flow {
                    status: Arc::new(AtomicI32::new(READY)),
                    tx,
                    rx,
                    pending: None,
                    eof: false,
                    udp,
                    task: tokio::spawn(std::future::pending()),
                });
                let handle = Box::into_raw(flow) as usize;
                unsafe {
                    assert_eq!(fiber_native_tailnet_poll(handle), READY | 4);
                    assert_eq!(fiber_native_tailnet_send(handle, b"123".as_ptr(), 3), 3);
                    assert_eq!(
                        fiber_native_tailnet_send(handle, b"456".as_ptr(), 3),
                        EAGAIN
                    );
                    assert_eq!(from_guest.recv().await.unwrap(), b"123");
                    to_guest.send(b"abcdef".to_vec()).await.unwrap();
                    assert_eq!(fiber_native_tailnet_poll(handle), READY | 2 | 4);
                    let mut buf = [0u8; 3];
                    assert_eq!(fiber_native_tailnet_recv(handle, buf.as_mut_ptr(), 3), 3);
                    assert_eq!(&buf, b"abc");
                    if udp {
                        assert_eq!(
                            fiber_native_tailnet_recv(handle, buf.as_mut_ptr(), 3),
                            EAGAIN
                        );
                    } else {
                        assert_eq!(fiber_native_tailnet_recv(handle, buf.as_mut_ptr(), 3), 3);
                        assert_eq!(&buf, b"def");
                    }
                    drop(to_guest);
                    assert_eq!(fiber_native_tailnet_poll(handle), READY | 2 | 4 | 8);
                    assert_eq!(
                        fiber_native_tailnet_recv(handle, buf.as_mut_ptr(), 3),
                        if udp { ECONNRESET } else { 0 }
                    );
                    fiber_native_tailnet_close(handle);
                }
            }
        }

        #[test]
        fn null_handles_fail_closed() {
            assert_eq!(
                unsafe { fiber_native_tailnet_open(0, 0x6440_0001, 80, 0) },
                0
            );
            assert_eq!(unsafe { fiber_native_tailnet_poll(0) }, EINVAL);
        }
    }
}

// Keep the ABI linkable in Browser and unsupported Native builds without
// pulling any tailscale-rs, Tokio or native TLS dependencies into those builds.
#[cfg(not(all(
    feature = "native-tailnet",
    any(target_os = "macos", target_os = "linux")
)))]
mod disabled {
    #[no_mangle]
    pub extern "C" fn fiber_native_tailnet_supported() -> i32 {
        0
    }
    #[no_mangle]
    pub extern "C" fn fiber_native_tailnet_start() -> usize {
        0
    }
    #[no_mangle]
    pub extern "C" fn fiber_native_tailnet_status(_: usize, _: *mut u8, _: usize) -> i32 {
        -95
    }
    #[no_mangle]
    pub extern "C" fn fiber_native_tailnet_stop(_: usize) {}
    #[no_mangle]
    pub extern "C" fn fiber_native_tailnet_open(_: usize, _: u32, _: u16, _: i32) -> usize {
        0
    }
    #[no_mangle]
    pub extern "C" fn fiber_native_tailnet_poll(_: usize) -> i32 {
        -95
    }
    #[no_mangle]
    pub extern "C" fn fiber_native_tailnet_send(_: usize, _: *const u8, _: usize) -> i32 {
        -95
    }
    #[no_mangle]
    pub extern "C" fn fiber_native_tailnet_recv(_: usize, _: *mut u8, _: usize) -> i32 {
        -95
    }
    #[no_mangle]
    pub extern "C" fn fiber_native_tailnet_close(_: usize) {}
}
