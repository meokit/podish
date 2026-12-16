// Probe-only Browser thread lifecycle checks. This module is compiled into
// Fiberish.Netstack only with the opt-in `browser-smp-probe` feature and is
// placed outside production sources so normal builds never carry it.
use std::cell::Cell;
use std::ffi::c_void;
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, AtomicUsize, Ordering};
use std::sync::{Arc, LazyLock, Mutex};
use std::time::{Duration, Instant};

#[path = "binder_probe.rs"]
mod binder_probe;
#[path = "deadline_probe.rs"]
mod deadline_probe;
#[path = "dispatch_probe.rs"]
mod dispatch_probe;
#[cfg(target_arch = "wasm32")]
#[path = "idle_probe.rs"]
mod idle_probe;
#[path = "page_probe.rs"]
mod page_probe;
#[path = "pi_probe.rs"]
mod pi_probe;
#[path = "priority_probe.rs"]
mod priority_probe;
#[path = "private_futex_probe.rs"]
mod private_futex_probe;
#[path = "service_probe.rs"]
mod service_probe;

const PEERS: usize = 3;
const POOL_WORKERS: usize = 4;
const SLOT_PEERS: usize = POOL_WORKERS + 1;
const WAVES: usize = 8;
const ROUNDS: u32 = 4;

// Rust std deliberately leaks thread-local destructors on wasm-family targets
// (thread_local/guard::enable is a no-op). Keep one probe-local TLS value to
// measure whether an automatic exit destructor runs, and a separate lane
// resource that every owning pthread destroys explicitly before returning.
struct TlsAutoProbe {
    id: Cell<u32>,
}

impl Drop for TlsAutoProbe {
    fn drop(&mut self) {
        let id = self.id.get();
        if id != 0 {
            TLS_AUTO_DROPS.fetch_add(1, Ordering::SeqCst);
            TLS_AUTO_SUM.fetch_add(u64::from(id), Ordering::SeqCst);
        }
    }
}

thread_local! {
    static TLS_AUTO: TlsAutoProbe = TlsAutoProbe { id: Cell::new(0) };
}
static TLS_AUTO_DROPS: AtomicU32 = AtomicU32::new(0);
static TLS_AUTO_SUM: AtomicU64 = AtomicU64::new(0);

fn auto_tls_address() -> usize {
    TLS_AUTO.with(|value| value as *const TlsAutoProbe as usize)
}

struct LaneResource {
    shared: Arc<PeerShared>,
    index: usize,
    id: u32,
    owner: usize,
}

impl Drop for LaneResource {
    fn drop(&mut self) {
        let owner_ok = lane_address() == self.owner;
        self.shared
            .owner_ok
            .fetch_add(u32::from(owner_ok), Ordering::SeqCst);
        if !owner_ok {
            self.shared.owner_errors.fetch_add(1, Ordering::SeqCst);
        }
        self.shared.manual_drops.fetch_add(1, Ordering::SeqCst);
        self.shared
            .manual_sum
            .fetch_add(u64::from(self.id), Ordering::SeqCst);
        self.shared
            .cleaned_mask
            .fetch_or(1u32 << self.index, Ordering::SeqCst);
    }
}

thread_local! {
    static TLS_LANE: Cell<Option<LaneResource>> = const { Cell::new(None) };
}

fn lane_address() -> usize {
    TLS_LANE.with(|cell| cell as *const Cell<Option<LaneResource>> as usize)
}

struct PeerShared {
    ready: AtomicU32,
    ack: AtomicU32,
    wake_gen: AtomicU32,
    stop: AtomicBool,
    fail_startup: AtomicBool,
    exited: AtomicU32,
    tls_initialized: AtomicU32,
    checksum: AtomicU64,
    tls_addr: [AtomicUsize; SLOT_PEERS],
    tls_id: [AtomicU32; SLOT_PEERS],
    reuse_clean: AtomicBool,
    manual_drops: AtomicU32,
    manual_sum: AtomicU64,
    owner_ok: AtomicU32,
    owner_errors: AtomicU32,
    cleaned_mask: AtomicU32,
}

impl PeerShared {
    fn new() -> Self {
        Self {
            ready: AtomicU32::new(0),
            ack: AtomicU32::new(0),
            wake_gen: AtomicU32::new(0),
            stop: AtomicBool::new(false),
            fail_startup: AtomicBool::new(false),
            exited: AtomicU32::new(0),
            tls_initialized: AtomicU32::new(0),
            checksum: AtomicU64::new(0),
            tls_addr: std::array::from_fn(|_| AtomicUsize::new(0)),
            tls_id: std::array::from_fn(|_| AtomicU32::new(0)),
            reuse_clean: AtomicBool::new(true),
            manual_drops: AtomicU32::new(0),
            manual_sum: AtomicU64::new(0),
            owner_ok: AtomicU32::new(0),
            owner_errors: AtomicU32::new(0),
            cleaned_mask: AtomicU32::new(0),
        }
    }
}

struct PeerArgs {
    shared: Arc<PeerShared>,
    index: usize,
    id: u32,
    fail_startup: bool,
}

fn destroy_lane(shared: &Arc<PeerShared>, index: usize, id: u32) -> Result<(), String> {
    let taken = TLS_LANE.with(|cell| cell.take());
    match taken {
        Some(resource)
            if resource.shared.as_ref() as *const PeerShared
                == shared.as_ref() as *const PeerShared
                && resource.index == index
                && resource.id == id =>
        {
            drop(resource);
            Ok(())
        }
        Some(_) => Err(format!(
            "lane {index}/{id} destroyed with mismatched ownership"
        )),
        None => Err(format!(
            "lane {index}/{id} had no owned resource to destroy"
        )),
    }
}

fn peer_main(args: PeerArgs) {
    let id = args.id;
    let address = TLS_LANE.with(|cell| {
        if cell.take().is_some() {
            args.shared.reuse_clean.store(false, Ordering::SeqCst);
        }
        cell.set(Some(LaneResource {
            shared: Arc::clone(&args.shared),
            index: args.index,
            id,
            owner: lane_address(),
        }));
        cell as *const Cell<Option<LaneResource>> as usize
    });
    let auto_address = TLS_AUTO.with(|value| {
        value.id.set(id);
        value as *const TlsAutoProbe as usize
    });
    if auto_address == 0 {
        args.shared.fail_startup.store(true, Ordering::Release);
    }
    args.shared.tls_addr[args.index].store(address, Ordering::Release);
    args.shared.tls_id[args.index].store(id, Ordering::Release);
    args.shared.tls_initialized.fetch_add(1, Ordering::Release);
    let expected_name = format!("fk-peer-{id}");
    let name_ok = std::thread::current().name() == Some(expected_name.as_str());
    let body_ok = !(args.fail_startup || !name_ok);
    if !body_ok {
        args.shared.fail_startup.store(true, Ordering::Release);
    } else {
        args.shared.ready.fetch_add(1, Ordering::Release);
        let mut seen = 0u32;
        loop {
            if args.shared.stop.load(Ordering::Acquire) {
                break;
            }
            let current = args.shared.wake_gen.load(Ordering::Acquire);
            if current != seen {
                seen = current;
                args.shared
                    .checksum
                    .fetch_add(u64::from(current) * u64::from(id), Ordering::Relaxed);
                args.shared.ack.fetch_add(1, Ordering::Release);
                continue;
            }
            std::thread::park();
        }
    }
    if destroy_lane(&args.shared, args.index, id).is_err() {
        args.shared.fail_startup.store(true, Ordering::Release);
        args.shared.owner_errors.fetch_add(1, Ordering::SeqCst);
    }
    args.shared.exited.fetch_add(1, Ordering::Release);
}

fn spawn_peer(
    shared: &Arc<PeerShared>,
    index: usize,
    id: u32,
    fail_startup: bool,
) -> Result<std::thread::JoinHandle<()>, String> {
    let args = PeerArgs {
        shared: Arc::clone(shared),
        index,
        id,
        fail_startup,
    };
    std::thread::Builder::new()
        .name(format!("fk-peer-{id}"))
        .spawn(move || peer_main(args))
        .map_err(|error| format!("std::thread::Builder::spawn peer {id} failed: {error}"))
}

fn wait_until<F: FnMut() -> bool>(
    mut condition: F,
    timeout_ms: u64,
    what: &str,
) -> Result<(), String> {
    let start = Instant::now();
    let limit = Duration::from_millis(timeout_ms);
    let mut spins = 0u32;
    loop {
        if condition() {
            return Ok(());
        }
        if start.elapsed() >= limit {
            return Err(format!("timeout waiting for {what}"));
        }
        if spins < 128 {
            spins += 1;
            std::thread::yield_now();
        } else {
            std::thread::sleep(Duration::from_millis(1));
        }
    }
}

fn stop_and_join(
    shared: &Arc<PeerShared>,
    handles: Vec<std::thread::JoinHandle<()>>,
) -> Result<(), String> {
    let expected = handles.len() as u32;
    shared.stop.store(true, Ordering::Release);
    for handle in &handles {
        handle.thread().unpark();
    }
    let exited = wait_until(
        || shared.exited.load(Ordering::Acquire) >= expected,
        5000,
        "peer exit",
    );
    let mut join_error = None;
    for handle in handles {
        if handle.join().is_err() {
            join_error = Some("peer thread panicked".to_string());
        }
    }
    exited?;
    join_error.map_or(Ok(()), Err)
}

fn check_lane_cleanup(
    shared: &PeerShared,
    expected_mask: u32,
    expected_ids: &[u32],
) -> Result<(), String> {
    let expected_sum: u64 = expected_ids.iter().map(|&id| u64::from(id)).sum();
    let count = expected_ids.len() as u32;
    if !shared.reuse_clean.load(Ordering::SeqCst) {
        return Err("reused worker had an undestroyed thread-local lane".to_string());
    }
    if shared.owner_errors.load(Ordering::SeqCst) != 0
        || shared.owner_ok.load(Ordering::SeqCst) != count
        || shared.manual_drops.load(Ordering::SeqCst) != count
        || shared.manual_sum.load(Ordering::SeqCst) != expected_sum
        || shared.cleaned_mask.load(Ordering::SeqCst) != expected_mask
    {
        return Err(format!(
            "lane cleanup mismatch: mask={:#x}/{expected_mask:#x} drops={}/{} sum={}/{} owner_ok={} owner_errors={}",
            shared.cleaned_mask.load(Ordering::SeqCst),
            shared.manual_drops.load(Ordering::SeqCst),
            count,
            shared.manual_sum.load(Ordering::SeqCst),
            expected_sum,
            shared.owner_ok.load(Ordering::SeqCst),
            shared.owner_errors.load(Ordering::SeqCst),
        ));
    }
    Ok(())
}

fn test_lifecycle() -> Result<(), String> {
    let main_address = lane_address();
    let main_auto = auto_tls_address();
    let mut total_spawns = 0u32;
    let mut auto_supported: Option<bool> = None;
    for wave in 0..WAVES {
        let auto_drops_before = TLS_AUTO_DROPS.load(Ordering::SeqCst);
        let auto_sum_before = TLS_AUTO_SUM.load(Ordering::SeqCst);
        let shared = Arc::new(PeerShared::new());
        let mut handles = Vec::with_capacity(PEERS);
        let mut ids = Vec::with_capacity(PEERS);
        for index in 0..PEERS {
            let id = u32::try_from(wave * PEERS + index + 1).unwrap();
            ids.push(id);
            total_spawns += 1;
            match spawn_peer(&shared, index, id, false) {
                Ok(handle) => handles.push(handle),
                Err(error) => {
                    let _ = stop_and_join(&shared, handles);
                    return Err(error);
                }
            }
        }
        wait_until(
            || shared.ready.load(Ordering::Acquire) >= PEERS as u32,
            5000,
            "peer startup",
        )?;
        let mut addresses = Vec::with_capacity(PEERS);
        for index in 0..PEERS {
            let address = shared.tls_addr[index].load(Ordering::Acquire);
            if address == 0
                || address == main_address
                || addresses.contains(&address)
                || address == main_auto
            {
                let _ = stop_and_join(&shared, handles);
                return Err(format!(
                    "TLS addresses are not distinct for wave {wave} peer {index}: {address:#x} vs {addresses:?} / main {main_address:#x}"
                ));
            }
            addresses.push(address);
        }
        for round in 1..=ROUNDS {
            shared.wake_gen.store(round, Ordering::Release);
            for handle in &handles {
                handle.thread().unpark();
            }
            let target = round * PEERS as u32;
            wait_until(
                || shared.ack.load(Ordering::Acquire) >= target,
                5000,
                "peer wake acknowledgement",
            )?;
        }
        let round_sum: u64 = (1..=u64::from(ROUNDS)).sum();
        let id_sum: u64 = ids.iter().map(|&id| u64::from(id)).sum();
        let expected = round_sum * id_sum;
        if shared.checksum.load(Ordering::Acquire) != expected {
            let _ = stop_and_join(&shared, handles);
            return Err(format!(
                "peer checksum mismatch wave {wave}: {} != {expected}",
                shared.checksum.load(Ordering::Acquire)
            ));
        }
        stop_and_join(&shared, handles)?;
        check_lane_cleanup(&shared, 0b111, &ids)?;
        let auto_drops = TLS_AUTO_DROPS.load(Ordering::SeqCst) - auto_drops_before;
        let auto_sum = TLS_AUTO_SUM.load(Ordering::SeqCst) - auto_sum_before;
        let supported = auto_drops == PEERS as u32 && auto_sum == id_sum;
        let unsupported = auto_drops == 0 && auto_sum == 0;
        if !supported && !unsupported {
            return Err(format!(
                "automatic TLS destructor inconsistent wave {wave}: drops={auto_drops} sum={auto_sum}"
            ));
        }
        match auto_supported {
            None => {
                auto_supported = Some(supported);
                println!(
                    "[b23a] rust-tls-capability automatic_exit_drop={} explicit_owner_drop=1",
                    u8::from(supported)
                );
            }
            Some(expected) if expected != supported => {
                return Err(format!(
                    "automatic TLS destructor capability changed in wave {wave}"
                ));
            }
            Some(_) => {}
        }
    }
    let auto = auto_supported.unwrap_or(false);
    println!(
        "[b23a] rust-thread-lifecycle ok peers={PEERS} waves={WAVES} rounds={ROUNDS} spawns={total_spawns} auto_exit_drop={} auto_exit_drops={} explicit_owner_drop=1 reuse_clean=1",
        u8::from(auto),
        TLS_AUTO_DROPS.load(Ordering::SeqCst)
    );
    Ok(())
}

fn stop_after_error(
    shared: &Arc<PeerShared>,
    handles: Vec<std::thread::JoinHandle<()>>,
    error: String,
) -> String {
    match stop_and_join(shared, handles) {
        Ok(()) => error,
        Err(cleanup) => format!("{error}; cleanup failed: {cleanup}"),
    }
}

fn test_partial_startup() -> Result<(), String> {
    // A peer that fails its startup handshake rolls back the peer already
    // started and returns both workers to the Emscripten pool.
    let shared = Arc::new(PeerShared::new());
    let mut handles = vec![spawn_peer(&shared, 0, 0x501, false)?];
    if let Err(error) = wait_until(
        || shared.ready.load(Ordering::Acquire) == 1,
        5000,
        "first peer ready before injected failure",
    ) {
        return Err(stop_after_error(&shared, handles, error));
    }
    match spawn_peer(&shared, 1, 0x502, true) {
        Ok(handle) => handles.push(handle),
        Err(error) => return Err(stop_after_error(&shared, handles, error)),
    }
    if let Err(error) = wait_until(
        || shared.fail_startup.load(Ordering::Acquire),
        3000,
        "injected peer startup failure",
    ) {
        return Err(stop_after_error(&shared, handles, error));
    }
    let partial_started = shared.tls_initialized.load(Ordering::Acquire);
    stop_and_join(&shared, handles)?;
    check_lane_cleanup(&shared, 0b011, &[0x501, 0x502])?;
    if partial_started != 2 {
        return Err(format!(
            "partial startup rollback mismatch: started={partial_started}"
        ));
    }
    let drops = shared.manual_drops.load(Ordering::SeqCst);
    let sum = shared.manual_sum.load(Ordering::SeqCst);

    // Fill the four prewarmed Browser workers, then observe a real
    // pthread_create EAGAIN for a fifth peer. Rollback joins the four live
    // peers and leaves the pool reusable.
    let full = Arc::new(PeerShared::new());
    let mut full_handles = Vec::new();
    for index in 0..POOL_WORKERS {
        full_handles.push(spawn_peer(&full, index, 0x601 + index as u32, false)?);
    }
    wait_until(
        || full.ready.load(Ordering::Acquire) >= POOL_WORKERS as u32,
        5000,
        "full pool peers",
    )?;
    let exhaustion_error = match spawn_peer(&full, POOL_WORKERS, 0x605, false) {
        Ok(handle) => {
            full_handles.push(handle);
            let _ = stop_and_join(&full, full_handles);
            return Err("expected pthread pool exhaustion EAGAIN for fifth peer".to_string());
        }
        Err(error) => error,
    };
    stop_and_join(&full, full_handles)?;
    check_lane_cleanup(&full, 0b1111, &[0x601, 0x602, 0x603, 0x604])?;
    let full_drops = full.manual_drops.load(Ordering::SeqCst);

    let recovered = Arc::new(PeerShared::new());
    let mut recovered_handles = Vec::new();
    for index in 0..POOL_WORKERS {
        recovered_handles.push(spawn_peer(&recovered, index, 0x701 + index as u32, false)?);
    }
    wait_until(
        || recovered.ready.load(Ordering::Acquire) >= POOL_WORKERS as u32,
        5000,
        "recovered peers",
    )?;
    stop_and_join(&recovered, recovered_handles)?;
    check_lane_cleanup(&recovered, 0b1111, &[0x701, 0x702, 0x703, 0x704])?;
    println!(
        "[b23a] rust-thread-rollback ok injected_started={partial_started} injected_drops={drops} injected_sum={sum} eagain={exhaustion_error:?} eagain_drops={full_drops} recovered=1"
    );
    Ok(())
}

#[cfg(target_arch = "wasm32")]
#[repr(C)]
struct BlockWords {
    pthread: AtomicU32,
    ready: AtomicU32,
    release: AtomicU32,
    result: AtomicU32,
    done: AtomicU32,
}

#[cfg(target_arch = "wasm32")]
impl BlockWords {
    fn new() -> Self {
        Self {
            pthread: AtomicU32::new(0),
            ready: AtomicU32::new(0),
            release: AtomicU32::new(0),
            result: AtomicU32::new(0),
            done: AtomicU32::new(0),
        }
    }
}

#[cfg(target_arch = "wasm32")]
mod wasm_ffi {
    use super::ResumeWords;
    use std::ffi::c_void;

    extern "C" {
        pub fn pthread_self() -> u32;
        pub fn pthread_create(
            thread: *mut u32,
            attr: *const c_void,
            start: unsafe extern "C" fn(*mut c_void) -> *mut c_void,
            arg: *mut c_void,
        ) -> i32;
        pub fn pthread_join(thread: u32, retval: *mut *mut c_void) -> i32;
        pub fn SmpProbeInstallBlockListener(token: u32, words: *mut u32);
        pub fn SmpProbePostBlockModule(thread: u32, token: u32) -> i32;
        pub fn SmpProbeRetireBlockListener(token: u32) -> i32;
        pub fn SmpProbeCacheWorker(thread: u32, token: u32);
        pub fn SmpProbeForgetWorker(token: u32);
        pub fn SmpProbePostResumeModule(thread: u32, token: u32) -> i32;
        pub fn SmpProbePostResumeStop(thread: u32, token: u32) -> i32;
        pub fn SmpProbePostLateModule(token: u32) -> i32;
        pub fn SmpProbeResumeArm(token: u32, timeout_ms: i32, words: *mut u32, handle: u32) -> i32;
    }

    pub fn words_ptr(words: &ResumeWords) -> *mut u32 {
        words as *const ResumeWords as *mut u32
    }
}

#[cfg(target_arch = "wasm32")]
static BLOCK_QUARANTINE: LazyLock<Mutex<Vec<Arc<BlockWords>>>> =
    LazyLock::new(|| Mutex::new(Vec::new()));

#[cfg(target_arch = "wasm32")]
fn spawn_block_thread(
    words: Arc<BlockWords>,
    token: u32,
) -> Result<std::thread::JoinHandle<()>, String> {
    let address = Arc::as_ptr(&words) as usize;
    std::thread::Builder::new()
        .name("fk-block-probe".to_string())
        .spawn(move || {
            let raw = unsafe { &*(address as *const BlockWords) };
            let thread = unsafe { wasm_ffi::pthread_self() };
            raw.pthread.store(thread, Ordering::Release);
            unsafe { wasm_ffi::SmpProbeInstallBlockListener(token, address as *mut u32) };
            raw.ready.store(1, Ordering::Release);
            while raw.release.load(Ordering::Acquire) == 0 {
                std::thread::park();
            }
            drop(words);
        })
        .map_err(|error| format!("blocking channel peer spawn failed: {error}"))
}

// The block listener stores into raw shared words. Cleanup retires or observes
// the JS handler before dropping the Arc; if retirement cannot be confirmed,
// the allocation is quarantined instead of handed back to the allocator.
#[cfg(target_arch = "wasm32")]
fn cleanup_block_thread(
    words: &Arc<BlockWords>,
    token: u32,
    mut handle: Option<std::thread::JoinHandle<()>>,
) {
    if let Some(handle) = handle.take() {
        let thread = words.pthread.load(Ordering::Acquire);
        if thread != 0 {
            unsafe { wasm_ffi::SmpProbeCacheWorker(thread, token) };
        }
        words.release.store(1, Ordering::Release);
        handle.thread().unpark();
        let _ = handle.join();
    }
    if words.done.load(Ordering::Acquire) == 0 {
        if unsafe { wasm_ffi::SmpProbeRetireBlockListener(token) } == 1 {
            let _ = wait_until(
                || words.done.load(Ordering::Acquire) != 0,
                1000,
                "block listener retire",
            );
        }
    }
    let unconfirmed = words.done.load(Ordering::Acquire) == 0;
    unsafe { wasm_ffi::SmpProbeForgetWorker(token) };
    if unconfirmed {
        if let Ok(mut quarantine) = BLOCK_QUARANTINE.lock() {
            quarantine.push(Arc::clone(words));
        }
    }
}

#[cfg(target_arch = "wasm32")]
fn test_blocking_std_thread_channel() -> Result<(), String> {
    assert_eq!(std::mem::size_of::<BlockWords>(), 20);
    let words = Arc::new(BlockWords::new());
    let token = 0x6201u32;
    let mut handle = Some(spawn_block_thread(Arc::clone(&words), token)?);
    let result: Result<(u32, u32), String> = (|| {
        wait_until(
            || words.ready.load(Ordering::Acquire) == 1,
            3000,
            "blocking channel peer ready",
        )?;
        let thread = words.pthread.load(Ordering::Acquire);
        let posted = unsafe { wasm_ffi::SmpProbePostBlockModule(thread, token) };
        if posted != 1 {
            return Err("could not post module to blocking pthread".to_string());
        }
        std::thread::sleep(Duration::from_millis(60));
        let observed_while_live = words.result.load(Ordering::Acquire);
        words.release.store(1, Ordering::Release);
        let handle = handle.take().ok_or("missing blocking peer handle")?;
        handle.thread().unpark();
        handle
            .join()
            .map_err(|_| "blocking channel peer panicked".to_string())?;
        wait_until(
            || {
                words.result.load(Ordering::Acquire) == 42
                    && words.done.load(Ordering::Acquire) == 2
            },
            3000,
            "module delivery after worker returned to its event loop",
        )?;
        Ok((observed_while_live, words.result.load(Ordering::Acquire)))
    })();
    cleanup_block_thread(&words, token, handle.take());
    let (observed_while_live, after_exit) = result?;
    if observed_while_live != 0 {
        return Err(format!(
            "blocking std thread serviced peer channel while live: {observed_while_live}"
        ));
    }

    // Owner gives up before waiting for module delivery. Cleanup must release
    // the thread and retire or observe the listener without freeing the words.
    let give_up_words = Arc::new(BlockWords::new());
    let give_up_token = 0x6202u32;
    let mut give_up_handle = Some(spawn_block_thread(
        Arc::clone(&give_up_words),
        give_up_token,
    )?);
    let give_up = (|| -> Result<(), String> {
        wait_until(
            || give_up_words.ready.load(Ordering::Acquire) == 1,
            3000,
            "give-up blocking peer ready",
        )?;
        let thread = give_up_words.pthread.load(Ordering::Acquire);
        if unsafe { wasm_ffi::SmpProbePostBlockModule(thread, give_up_token) } != 1 {
            return Err("could not post module for give-up path".to_string());
        }
        Ok(())
    })();
    cleanup_block_thread(&give_up_words, give_up_token, give_up_handle.take());
    give_up?;
    wait_until(
        || give_up_words.done.load(Ordering::Acquire) != 0,
        1000,
        "give-up listener retirement",
    )?;
    println!(
        "[b23a] rust-thread-blocking-live ok live_result={observed_while_live} after_exit={after_exit} give_up_done={} valid_allocation=1",
        give_up_words.done.load(Ordering::Acquire)
    );
    Ok(())
}

#[cfg(target_arch = "wasm32")]
#[repr(C)]
struct ResumeWords {
    pthread: AtomicU32,
    armed: AtomicU32,
    reason: AtomicU32,
    module: AtomicU32,
    resumes: AtomicU32,
    tls_match: AtomicU32,
    tls_addr: AtomicU32,
    tls_id: AtomicU32,
    last_reason: AtomicU32,
    last_module: AtomicU32,
}

#[cfg(target_arch = "wasm32")]
impl ResumeWords {
    fn new() -> Self {
        Self {
            pthread: AtomicU32::new(0),
            armed: AtomicU32::new(0),
            reason: AtomicU32::new(0),
            module: AtomicU32::new(0),
            resumes: AtomicU32::new(0),
            tls_match: AtomicU32::new(0),
            tls_addr: AtomicU32::new(0),
            tls_id: AtomicU32::new(0),
            last_reason: AtomicU32::new(0),
            last_module: AtomicU32::new(0),
        }
    }
}

#[cfg(target_arch = "wasm32")]
struct ResumeLane {
    id: u32,
    owner: usize,
}

#[cfg(target_arch = "wasm32")]
impl Drop for ResumeLane {
    fn drop(&mut self) {
        RESUME_TLS_DROPS.fetch_add(1, Ordering::SeqCst);
        if self.owner == resume_lane_address() {
            RESUME_TLS_OWNER_OK.fetch_add(1, Ordering::SeqCst);
        } else {
            RESUME_TLS_OWNER_ERRORS.fetch_add(1, Ordering::SeqCst);
        }
    }
}

#[cfg(target_arch = "wasm32")]
thread_local! {
    static RESUME_TLS: std::cell::RefCell<Option<ResumeLane>> = const { std::cell::RefCell::new(None) };
}

#[cfg(target_arch = "wasm32")]
static RESUME_TLS_DROPS: AtomicU32 = AtomicU32::new(0);
#[cfg(target_arch = "wasm32")]
static RESUME_TLS_OWNER_OK: AtomicU32 = AtomicU32::new(0);
#[cfg(target_arch = "wasm32")]
static RESUME_TLS_OWNER_ERRORS: AtomicU32 = AtomicU32::new(0);
#[cfg(target_arch = "wasm32")]
static RESUME_TLS_REUSE_ERRORS: AtomicU32 = AtomicU32::new(0);

#[cfg(target_arch = "wasm32")]
fn resume_lane_address() -> usize {
    RESUME_TLS.with(|cell| cell as *const std::cell::RefCell<Option<ResumeLane>> as usize)
}

#[cfg(target_arch = "wasm32")]
fn destroy_resume_lane() {
    let lane = RESUME_TLS.with(|cell| cell.borrow_mut().take());
    drop(lane);
}

#[cfg(target_arch = "wasm32")]
struct ResumeSlot {
    generation: u32,
    lane: u32,
    active: bool,
    handle: u32,
    token: u32,
    timeout_ms: u32,
    target: u32,
    words: Arc<ResumeWords>,
    probe: Option<idle_probe::ProbeHandle>,
}

#[cfg(target_arch = "wasm32")]
static RESUME_SLOTS: LazyLock<Mutex<Vec<Option<ResumeSlot>>>> =
    LazyLock::new(|| Mutex::new((0..4).map(|_| None).collect()));
#[cfg(target_arch = "wasm32")]
static RESUME_GENERATION: AtomicU32 = AtomicU32::new(0);
#[cfg(target_arch = "wasm32")]
static RESUME_STALE: AtomicU32 = AtomicU32::new(0);

#[cfg(target_arch = "wasm32")]
struct ResumeStartConfig {
    words: *const ResumeWords,
    token: u32,
    timeout_ms: u32,
    handle: u32,
}

#[cfg(target_arch = "wasm32")]
unsafe extern "C" fn resume_start(arg: *mut c_void) -> *mut c_void {
    let config = *Box::from_raw(arg as *mut ResumeStartConfig);
    let words = &*config.words;
    let thread = wasm_ffi::pthread_self();
    words.pthread.store(thread, Ordering::Release);
    let address = RESUME_TLS.with(|cell| {
        if cell.borrow_mut().take().is_some() {
            RESUME_TLS_REUSE_ERRORS.fetch_add(1, Ordering::SeqCst);
        }
        cell.borrow_mut().replace(ResumeLane {
            id: config.handle,
            owner: resume_lane_address(),
        });
        resume_lane_address() as u32
    });
    words.tls_addr.store(address, Ordering::Release);
    words.tls_id.store(config.handle, Ordering::Release);
    let armed = wasm_ffi::SmpProbeResumeArm(
        config.token,
        config.timeout_ms as i32,
        wasm_ffi::words_ptr(words),
        config.handle,
    );
    if armed != 0 {
        words.armed.fetch_add(1, Ordering::Release);
    } else {
        destroy_resume_lane();
    }
    std::ptr::null_mut()
}

#[cfg(target_arch = "wasm32")]
#[no_mangle]
pub extern "C" fn fiber_smp_probe_resume(handle: u32) {
    let lane = (handle & 3) as usize;
    let generation = handle >> 2;
    let prepared = {
        let mut slots = match RESUME_SLOTS.lock() {
            Ok(slots) => slots,
            Err(_) => {
                RESUME_STALE.fetch_add(1, Ordering::Relaxed);
                return;
            }
        };
        let slot = match slots.get_mut(lane).and_then(|slot| slot.as_mut()) {
            Some(slot)
                if slot.active
                    && slot.generation == generation
                    && slot.lane == lane as u32
                    && slot.handle == handle =>
            {
                slot
            }
            _ => {
                RESUME_STALE.fetch_add(1, Ordering::Relaxed);
                return;
            }
        };
        let words = Arc::clone(&slot.words);
        let reason = words.reason.load(Ordering::Acquire);
        let module = words.module.load(Ordering::Acquire);
        let round = words.resumes.load(Ordering::Acquire).wrapping_add(1);
        (
            words,
            slot.token,
            slot.timeout_ms,
            slot.target,
            reason,
            module,
            round,
            slot.probe.clone(),
        )
    };
    let (words, token, timeout_ms, target, reason, module, round, probe) = prepared;
    let tls_ok = RESUME_TLS.with(|cell| {
        let lane = cell.borrow();
        match lane.as_ref() {
            Some(value) => u32::from(
                value.id == handle
                    && value.owner == resume_lane_address()
                    && value.owner as u32 == words.tls_addr.load(Ordering::Acquire)
                    && value.id == words.tls_id.load(Ordering::Acquire),
            ),
            None => 0,
        }
    });
    if let (1, Some(probe)) = (reason, probe) {
        idle_probe::on_resume(&probe, round);
    }
    let keep = tls_ok == 1 && reason == 1 && round < target;
    if !keep {
        if let Ok(mut slots) = RESUME_SLOTS.lock() {
            if let Some(slot) = slots.get_mut(lane).and_then(|slot| slot.as_mut()) {
                if slot.handle == handle {
                    slot.active = false;
                }
            }
        }
    }
    if keep {
        words.reason.store(0, Ordering::Release);
        words.module.store(0, Ordering::Release);
    }
    words.last_reason.store(reason, Ordering::Release);
    words.last_module.store(module, Ordering::Release);
    words.tls_match.store(tls_ok, Ordering::Release);
    words.resumes.fetch_add(1, Ordering::AcqRel);
    if keep {
        let word_ptr = words.as_ref() as *const ResumeWords as *mut u32;
        let armed =
            unsafe { wasm_ffi::SmpProbeResumeArm(token, timeout_ms as i32, word_ptr, handle) };
        if armed != 0 {
            words.armed.fetch_add(1, Ordering::Release);
        } else if let Ok(mut slots) = RESUME_SLOTS.lock() {
            if let Some(slot) = slots.get_mut(lane).and_then(|slot| slot.as_mut()) {
                if slot.handle == handle {
                    slot.active = false;
                }
            }
        }
    } else {
        destroy_resume_lane();
    }
}

#[cfg(target_arch = "wasm32")]
struct ResumeRun {
    thread: u32,
    lane: u32,
    handle: u32,
    words: Arc<ResumeWords>,
}

#[cfg(target_arch = "wasm32")]
fn register_resume(
    lane: u32,
    token: u32,
    timeout_ms: u32,
    target: u32,
) -> Result<(u32, Arc<ResumeWords>), String> {
    if lane > 3 {
        return Err(format!("invalid resume lane {lane}"));
    }
    let mut slots = RESUME_SLOTS
        .lock()
        .map_err(|_| "resume slot lock poisoned".to_string())?;
    if slots[lane as usize].is_some() {
        return Err(format!("resume lane {lane} already active"));
    }
    let generation = RESUME_GENERATION.fetch_add(1, Ordering::AcqRel) + 1;
    if generation == 0 || generation >> 30 != 0 {
        return Err("resume generation exhausted".to_string());
    }
    let handle = (generation << 2) | lane;
    let words = Arc::new(ResumeWords::new());
    slots[lane as usize] = Some(ResumeSlot {
        generation,
        lane,
        active: true,
        handle,
        token,
        timeout_ms,
        target,
        words: Arc::clone(&words),
        probe: None,
    });
    Ok((handle, words))
}

#[cfg(target_arch = "wasm32")]
fn unregister_resume(lane: u32) {
    if let Ok(mut slots) = RESUME_SLOTS.lock() {
        if let Some(slot) = slots.get_mut(lane as usize) {
            *slot = None;
        }
    }
}

#[cfg(target_arch = "wasm32")]
fn attach_resume_probe(
    lane: u32,
    handle: u32,
    probe: idle_probe::ProbeHandle,
) -> Result<(), String> {
    let mut slots = RESUME_SLOTS
        .lock()
        .map_err(|_| "resume slot lock poisoned".to_string())?;
    let Some(slot) = slots.get_mut(lane as usize).and_then(|slot| slot.as_mut()) else {
        return Err(format!("resume lane {lane} unavailable for idle probe"));
    };
    if !slot.active || slot.handle != handle {
        return Err(format!(
            "resume lane {lane} handle {handle:#x} mismatch for idle probe"
        ));
    }
    if slot.probe.is_some() {
        return Err(format!("resume lane {lane} already has an idle probe"));
    }
    slot.probe = Some(probe);
    Ok(())
}

#[cfg(target_arch = "wasm32")]
fn spawn_resume(lane: u32, token: u32, timeout_ms: u32, target: u32) -> Result<ResumeRun, String> {
    let (handle, words) = register_resume(lane, token, timeout_ms, target)?;
    let config = Box::into_raw(Box::new(ResumeStartConfig {
        words: Arc::as_ptr(&words),
        token,
        timeout_ms,
        handle,
    }));
    let mut thread = 0u32;
    let rc = unsafe {
        wasm_ffi::pthread_create(
            &mut thread,
            std::ptr::null(),
            resume_start,
            config as *mut c_void,
        )
    };
    if rc != 0 {
        unsafe { drop(Box::from_raw(config)) };
        unregister_resume(lane);
        return Err(format!("pthread_create resume lane {lane} failed: {rc}"));
    }
    if let Err(error) = wait_until(
        || words.armed.load(Ordering::Acquire) >= 1,
        3000,
        "resume arm",
    ) {
        unsafe {
            let mut retval = std::ptr::null_mut();
            wasm_ffi::pthread_join(thread, &mut retval);
        }
        unregister_resume(lane);
        return Err(error);
    }
    Ok(ResumeRun {
        thread,
        lane,
        handle,
        words,
    })
}

#[cfg(target_arch = "wasm32")]
fn join_resume(run: &ResumeRun) -> Result<(), String> {
    let mut retval = std::ptr::null_mut();
    let rc = unsafe { wasm_ffi::pthread_join(run.thread, &mut retval) };
    if rc != 0 {
        return Err(format!(
            "pthread_join resume lane {} failed: {rc}",
            run.lane
        ));
    }
    Ok(())
}

#[cfg(target_arch = "wasm32")]
fn test_resume_boundary() -> Result<(), String> {
    assert_eq!(std::mem::size_of::<ResumeWords>(), 40);
    let module_token = 0x7001u32;
    let mut idle = idle_probe::Owner::start()?;
    let run = spawn_resume(1, module_token, 2000, 3)?;
    let exchange = (|| -> Result<(), String> {
        attach_resume_probe(run.lane, run.handle, idle.probe())?;
        for round in 1..=3u32 {
            if round > 1 {
                wait_until(
                    || run.words.armed.load(Ordering::Acquire) >= round,
                    2000,
                    "resume rearm",
                )?;
            }
            let thread = run.words.pthread.load(Ordering::Acquire);
            let posted = unsafe { wasm_ffi::SmpProbePostResumeModule(thread, module_token) };
            if posted != 1 {
                return Err(format!(
                    "could not post module round {round} to resume worker"
                ));
            }
            wait_until(
                || run.words.resumes.load(Ordering::Acquire) >= round,
                3000,
                "resume message delivery",
            )?;
            if run.words.last_reason.load(Ordering::Acquire) != 1
                || run.words.last_module.load(Ordering::Acquire) != 42
            {
                return Err(format!(
                    "resume round {round} wrong result: reason={} module={}",
                    run.words.last_reason.load(Ordering::Acquire),
                    run.words.last_module.load(Ordering::Acquire)
                ));
            }
            idle.after_round(round)?;
        }
        Ok(())
    })();
    if exchange.is_err() {
        let thread = run.words.pthread.load(Ordering::Acquire);
        if thread != 0 {
            let _ = unsafe { wasm_ffi::SmpProbePostResumeStop(thread, module_token) };
        }
    }
    if let Err(join_error) = join_resume(&run) {
        std::mem::forget(idle);
        return Err(match exchange {
            Ok(()) => join_error,
            Err(error) => format!("{error}; {join_error}"),
        });
    }
    let validation = (|| -> Result<(), String> {
        exchange?;
        if run.words.tls_match.load(Ordering::Acquire) != 1 {
            return Err("resume boundary did not preserve thread-local ownership".to_string());
        }
        if run.words.resumes.load(Ordering::Acquire) != 3 {
            return Err("resume boundary delivered duplicate callbacks".to_string());
        }
        let stale_before = RESUME_STALE.load(Ordering::Acquire);
        fiber_smp_probe_resume(run.handle);
        fiber_smp_probe_resume((run.handle & !3) | 2);
        if RESUME_STALE.load(Ordering::Acquire) < stale_before + 2 {
            return Err("stale or wrong-lane resume callbacks were accepted".to_string());
        }
        if run.words.resumes.load(Ordering::Acquire) != 3 {
            return Err("stale resume callback changed live state".to_string());
        }
        Ok(())
    })();
    unregister_resume(run.lane);
    let finished = idle.finish();
    validation?;
    finished?;
    println!(
        "[b31] browser idle ok lanes=0,1 unrelated=unnotified park=wake_once exit=wake_rejected calls=2 recheck=release"
    );

    let timeout_token = 0x7002u32;
    let started = Instant::now();
    let timeout_run = spawn_resume(1, timeout_token, 20, 0)?;
    wait_until(
        || timeout_run.words.resumes.load(Ordering::Acquire) >= 1,
        2000,
        "resume timeout delivery",
    )?;
    let timeout_elapsed = started.elapsed();
    if timeout_run.words.last_reason.load(Ordering::Acquire) != 2
        || timeout_run.words.last_module.load(Ordering::Acquire) != 0
    {
        return Err("resume timeout used wrong reason or module result".to_string());
    }
    if timeout_elapsed < Duration::from_millis(10) {
        return Err(format!(
            "resume timeout fired too early: {} ms",
            timeout_elapsed.as_millis()
        ));
    }
    join_resume(&timeout_run)?;
    unregister_resume(timeout_run.lane);

    let stop_token = 0x7003u32;
    let stop_run = spawn_resume(1, stop_token, 5000, 100)?;
    let thread = stop_run.words.pthread.load(Ordering::Acquire);
    let stop_started = Instant::now();
    let posted = unsafe { wasm_ffi::SmpProbePostResumeStop(thread, stop_token) };
    if posted != 1 {
        return Err("could not post stop to pending resume channel".to_string());
    }
    wait_until(
        || stop_run.words.resumes.load(Ordering::Acquire) >= 1,
        1500,
        "pending resume stop",
    )?;
    let stop_latency = stop_started.elapsed();
    if stop_run.words.last_reason.load(Ordering::Acquire) != 3 {
        return Err("pending resume stop used wrong reason".to_string());
    }
    join_resume(&stop_run)?;
    if stop_latency >= Duration::from_millis(1500) {
        return Err(format!(
            "pending resume stop did not cancel timeout: {} ms",
            stop_latency.as_millis()
        ));
    }
    // Release the slot before posting a late JS module and a stale resume
    // callback. The JS callback must reject removed entries before touching
    // HEAPU32, and Rust must reject the retired generation/lane handle.
    unregister_resume(stop_run.lane);
    let late = unsafe { wasm_ffi::SmpProbePostLateModule(stop_token) };
    if late != 1 {
        return Err("could not post late module to stopped resume worker".to_string());
    }
    std::thread::sleep(Duration::from_millis(25));
    if stop_run.words.resumes.load(Ordering::Acquire) != 1
        || stop_run.words.last_reason.load(Ordering::Acquire) != 3
    {
        return Err("stale JS callback wrote to stopped resume channel".to_string());
    }
    let stop_stale = RESUME_STALE.load(Ordering::Acquire);
    fiber_smp_probe_resume(stop_run.handle);
    if RESUME_STALE.load(Ordering::Acquire) < stop_stale + 1 {
        return Err("stopped resume callback was accepted as stale".to_string());
    }
    if RESUME_TLS_DROPS.load(Ordering::SeqCst) != 3
        || RESUME_TLS_OWNER_OK.load(Ordering::SeqCst) != 3
        || RESUME_TLS_OWNER_ERRORS.load(Ordering::SeqCst) != 0
        || RESUME_TLS_REUSE_ERRORS.load(Ordering::SeqCst) != 0
    {
        return Err(format!(
            "resume lane cleanup mismatch: drops={} owner_ok={} owner_errors={} reuse_errors={}",
            RESUME_TLS_DROPS.load(Ordering::SeqCst),
            RESUME_TLS_OWNER_OK.load(Ordering::SeqCst),
            RESUME_TLS_OWNER_ERRORS.load(Ordering::SeqCst),
            RESUME_TLS_REUSE_ERRORS.load(Ordering::SeqCst)
        ));
    }
    println!(
        "[b23a] rust-resume-boundary ok messages=3 module=42 tls=1 timeout_ms={} timeout_reason=2 stop_pending_ms={} stop_reason=3 late_js=ignored stale_rejected={} explicit_tls_drops={}",
        timeout_elapsed.as_millis(),
        stop_latency.as_millis(),
        RESUME_STALE.load(Ordering::Acquire),
        RESUME_TLS_DROPS.load(Ordering::SeqCst)
    );
    Ok(())
}

fn run_all() -> Result<(), String> {
    test_lifecycle()?;
    test_partial_startup()?;
    #[cfg(target_arch = "wasm32")]
    {
        test_blocking_std_thread_channel()?;
        test_resume_boundary()?;
    }
    dispatch_probe::run()?;
    service_probe::run()?;
    page_probe::run()?;
    binder_probe::run()?;
    priority_probe::run()?;
    pi_probe::run()?;
    deadline_probe::run()?;
    private_futex_probe::run()?;
    Ok(())
}

#[no_mangle]
pub extern "C" fn fiber_smp_probe_run() -> i32 {
    match catch_unwind(AssertUnwindSafe(run_all)) {
        Ok(Ok(())) => 0,
        Ok(Err(error)) => {
            eprintln!("[b23a] rust-thread-probe failed: {error}");
            1
        }
        Err(_) => {
            eprintln!("[b23a] rust-thread-probe panicked");
            2
        }
    }
}
