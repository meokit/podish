//! Browser vCPU pool adapter for the shared resident worker state machine.
//!
//! Rust owns the pool, pthread creation/join, job submission, claim/finish,
//! parking, stop and the generation-checked JS resume bindings. C++ keeps the
//! per-lane CPU/JIT callbacks, templates, pair pages and module channels.
use super::pool::{Pool, PoolFinish, PoolToken};
use super::worker::{StepContext, StepOutcome, WorkerPhase, WorkerStep};
use std::collections::HashMap;
use std::ffi::c_void;
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::ptr;
use std::sync::atomic::{AtomicBool, AtomicI32, AtomicU32, Ordering};
use std::sync::{Arc, Condvar, LazyLock, Mutex, MutexGuard};

const MAX_LANES: u32 = 4;
const BROWSER_SPIN_US: u32 = 50;
const CREATE_OK: i32 = 1;
const CREATE_CLEAN_FAILURE: i32 = 0;
const CREATE_LIVE_PEER: i32 = 2;

type BindHook = unsafe extern "C" fn(*mut c_void, u32) -> i32;
type PumpHook = unsafe extern "C" fn(*mut c_void, u32, u32) -> i32;
type ExecuteHook = unsafe extern "C" fn(*mut c_void, u32, usize) -> i32;
type CloseHook = unsafe extern "C" fn(*mut c_void, u32);
type RetireHook = unsafe extern "C" fn(*mut c_void, u32);
type PendingHook = unsafe extern "C" fn(*mut c_void, u32) -> i32;

/// Mirrors `BrowserPoolHooks` in `libfibercpu/src/browser_smp.cpp`.
#[repr(C)]
#[derive(Clone, Copy)]
pub struct BrowserPoolHooks {
    pub context: *mut c_void,
    pub bind: Option<BindHook>,
    pub pump: Option<PumpHook>,
    pub execute: Option<ExecuteHook>,
    pub close: Option<CloseHook>,
    pub retire: Option<RetireHook>,
    pub pending: Option<PendingHook>,
}

// SAFETY: the hook table and its context are owned by the C++ pool wrapper for
// the lifetime of the Rust pool and are explicitly designed for lane access.
unsafe impl Send for BrowserPoolHooks {}
unsafe impl Sync for BrowserPoolHooks {}

struct Startup {
    expected_peers: usize,
    ready: usize,
    failed: bool,
}

struct BrowserPoolCore {
    pool: Arc<Pool>,
    hooks: BrowserPoolHooks,
    lanes: usize,
    generation: u64,
    startup: Mutex<Startup>,
    startup_cv: Condvar,
    failed_lane: AtomicI32,
    closing: AtomicBool,
    closed_mask: AtomicU32,
}

impl BrowserPoolCore {
    fn record_failure(&self, lane: u32) {
        let _ =
            self.failed_lane
                .compare_exchange(-1, lane as i32, Ordering::AcqRel, Ordering::Acquire);
    }

    fn bind(&self, lane: u32) -> bool {
        match self.hooks.bind {
            Some(hook) => unsafe { hook(self.hooks.context, lane) != 0 },
            None => false,
        }
    }

    fn pending(&self, lane: u32) -> bool {
        match self.hooks.pending {
            Some(hook) => unsafe { hook(self.hooks.context, lane) != 0 },
            None => false,
        }
    }

    fn pump(&self, lane: u32, resume_id: u32) -> i32 {
        match self.hooks.pump {
            Some(hook) => unsafe { hook(self.hooks.context, lane, resume_id) },
            None => -1,
        }
    }

    fn execute(&self, lane: u32, payload: usize) -> bool {
        match self.hooks.execute {
            Some(hook) => unsafe { hook(self.hooks.context, lane, payload) != 0 },
            None => false,
        }
    }

    fn close(&self, lane: u32) {
        if let Some(hook) = self.hooks.close {
            unsafe { hook(self.hooks.context, lane) };
        }
    }

    fn cleanup_lane(&self, lane: u32) {
        if lane == 0 || lane >= self.lanes as u32 {
            return;
        }
        let bit = 1u32 << lane;
        if self.closed_mask.fetch_or(bit, Ordering::AcqRel) & bit == 0 {
            self.close(lane);
        }
    }

    fn retire(&self, lane: u32) {
        if let Some(hook) = self.hooks.retire {
            unsafe { hook(self.hooks.context, lane) };
        }
    }
}

struct ResumeBinding {
    core: Arc<BrowserPoolCore>,
    lane: u32,
    token: Option<PoolToken>,
    generation: u64,
}

static RESUME_BINDINGS: LazyLock<Mutex<HashMap<u32, ResumeBinding>>> =
    LazyLock::new(|| Mutex::new(HashMap::new()));
static NEXT_RESUME_ID: AtomicU32 = AtomicU32::new(0x4000_0000);
static ORPHANED_CORES: LazyLock<Mutex<Vec<Arc<BrowserPoolCore>>>> =
    LazyLock::new(|| Mutex::new(Vec::new()));
static ORPHANED_HANDLES: LazyLock<Mutex<Vec<BrowserPoolHandle>>> =
    LazyLock::new(|| Mutex::new(Vec::new()));

fn lock<T>(mutex: &Mutex<T>) -> MutexGuard<'_, T> {
    mutex.lock().unwrap_or_else(|error| error.into_inner())
}

fn reserve_binding(core: &Arc<BrowserPoolCore>, lane: u32) -> u32 {
    let mut bindings = lock(&RESUME_BINDINGS);
    loop {
        let id = NEXT_RESUME_ID.fetch_add(1, Ordering::Relaxed);
        if id == 0 || bindings.contains_key(&id) {
            continue;
        }
        bindings.insert(
            id,
            ResumeBinding {
                core: Arc::clone(core),
                lane,
                token: None,
                generation: core.generation,
            },
        );
        return id;
    }
}

fn activate_binding(id: u32, core: &Arc<BrowserPoolCore>, lane: u32, token: PoolToken) -> bool {
    let mut bindings = lock(&RESUME_BINDINGS);
    match bindings.get_mut(&id) {
        Some(binding)
            if binding.generation == core.generation
                && binding.lane == lane
                && binding.token.is_none() =>
        {
            binding.token = Some(token);
            true
        }
        _ => false,
    }
}

fn cancel_binding(id: u32) {
    lock(&RESUME_BINDINGS).remove(&id);
}

fn clear_pool_bindings(generation: u64) {
    lock(&RESUME_BINDINGS).retain(|_, binding| binding.generation != generation);
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum DriverExit {
    Yielded,
    Exited,
}

enum StepAction {
    Continue,
    Yielded,
    Exited,
}

fn fail_step(core: &Arc<BrowserPoolCore>, lane: u32, step: StepContext) -> StepAction {
    core.record_failure(lane);
    let _ = core
        .pool
        .finish_step(lane as usize, step, StepOutcome::Failed);
    StepAction::Exited
}

fn step_action(core: &Arc<BrowserPoolCore>, lane: u32, step: StepContext) -> StepAction {
    if lane != 0 && step.resume.is_none() && core.pending(lane) {
        let id = reserve_binding(core, lane);
        let armed = core.pump(lane, id);
        if armed < 0 {
            cancel_binding(id);
            return fail_step(core, lane, step);
        }
        if armed > 0 {
            return match core
                .pool
                .finish_step(lane as usize, step, StepOutcome::Yield)
            {
                Ok(PoolFinish::Yielded(token))
                    if token.pool_generation() == core.generation && token.lane() == lane =>
                {
                    if activate_binding(id, core, lane, token) {
                        StepAction::Yielded
                    } else {
                        cancel_binding(id);
                        core.record_failure(lane);
                        core.pool.stop();
                        StepAction::Exited
                    }
                }
                Ok(PoolFinish::Yielded(_)) => {
                    cancel_binding(id);
                    core.record_failure(lane);
                    core.pool.stop();
                    StepAction::Exited
                }
                Ok(PoolFinish::Failed) => {
                    cancel_binding(id);
                    core.record_failure(lane);
                    StepAction::Exited
                }
                Ok(PoolFinish::Completed) | Ok(PoolFinish::Stopped) => {
                    cancel_binding(id);
                    StepAction::Exited
                }
                Err(_) => {
                    cancel_binding(id);
                    core.record_failure(lane);
                    core.pool.stop();
                    StepAction::Exited
                }
            };
        }
        cancel_binding(id);
    }
    let outcome = if core.execute(lane, step.payload) {
        StepOutcome::Complete
    } else {
        StepOutcome::Failed
    };
    if outcome == StepOutcome::Failed {
        // Publish the failing lane before finish_step closes pool admission,
        // so another lane observing the failed pool cannot claim lane 0 first.
        core.record_failure(lane);
    }
    match core.pool.finish_step(lane as usize, step, outcome) {
        Ok(PoolFinish::Completed) => StepAction::Continue,
        Ok(PoolFinish::Stopped) => StepAction::Exited,
        Ok(PoolFinish::Failed) => {
            core.record_failure(lane);
            StepAction::Exited
        }
        Ok(PoolFinish::Yielded(_)) => {
            core.record_failure(lane);
            core.pool.stop();
            StepAction::Exited
        }
        Err(_) => {
            core.record_failure(lane);
            core.pool.stop();
            StepAction::Exited
        }
    }
}

fn drive_lane(core: &Arc<BrowserPoolCore>, lane: u32) -> DriverExit {
    loop {
        match core.pool.claim_step(lane as usize) {
            Ok(WorkerStep::Park) => {
                if core.pool.wait_for_step(lane as usize).is_err() {
                    return DriverExit::Exited;
                }
            }
            Ok(WorkerStep::Exit) => return DriverExit::Exited,
            Ok(WorkerStep::Run(step)) => match step_action(core, lane, step) {
                StepAction::Continue => {}
                StepAction::Yielded => return DriverExit::Yielded,
                StepAction::Exited => return DriverExit::Exited,
            },
            Err(_) => {
                core.record_failure(lane);
                return DriverExit::Exited;
            }
        }
    }
}

struct PeerLaunch {
    core: Arc<BrowserPoolCore>,
    lane: u32,
}

unsafe extern "C" fn peer_entry(arg: *mut c_void) -> *mut c_void {
    if arg.is_null() {
        return ptr::null_mut();
    }
    let launch = unsafe { Box::from_raw(arg.cast::<PeerLaunch>()) };
    let core = launch.core;
    let lane = launch.lane;
    let result = catch_unwind(AssertUnwindSafe(|| {
        if !core.bind(lane) {
            {
                let mut startup = lock(&core.startup);
                startup.failed = true;
                core.startup_cv.notify_all();
            }
            core.record_failure(lane);
            core.cleanup_lane(lane);
            return;
        }
        {
            let mut startup = lock(&core.startup);
            startup.ready += 1;
            core.startup_cv.notify_all();
        }
        if drive_lane(&core, lane) == DriverExit::Exited {
            core.cleanup_lane(lane);
        }
    }));
    if result.is_err() {
        {
            let mut startup = lock(&core.startup);
            startup.failed = true;
            core.startup_cv.notify_all();
        }
        core.record_failure(lane);
        core.cleanup_lane(lane);
    }
    ptr::null_mut()
}

/// Resume one yielded Browser peer lane from the JS event loop.
#[no_mangle]
pub extern "C" fn fk_browser_pool_resume(resume_id: u32) {
    if resume_id == 0 {
        return;
    }
    let binding = lock(&RESUME_BINDINGS).remove(&resume_id);
    let Some(binding) = binding else {
        return;
    };
    let core = Arc::clone(&binding.core);
    let lane = binding.lane;
    let result = catch_unwind(AssertUnwindSafe(|| {
        let Some(token) = binding.token else {
            core.cleanup_lane(lane);
            return;
        };
        if core.closing.load(Ordering::Acquire) || core.pool.resume(token).is_err() {
            // The owning pthread still must close its JS channel and flush
            // its boot-profile cache trace before returning to JS exit.
            core.cleanup_lane(lane);
            return;
        }
        if drive_lane(&core, lane) == DriverExit::Exited {
            core.cleanup_lane(lane);
        }
    }));
    if result.is_err() {
        core.record_failure(lane);
        core.pool.stop();
        core.cleanup_lane(lane);
    }
}

struct BrowserPoolHandle {
    core: Arc<BrowserPoolCore>,
    threads: Vec<u32>,
    busy: AtomicBool,
}

struct BusyGuard<'a>(&'a AtomicBool);

impl Drop for BusyGuard<'_> {
    fn drop(&mut self) {
        self.0.store(false, Ordering::Release);
    }
}

fn rollback_startup(core: &Arc<BrowserPoolCore>, launched: &[(u32, u32)]) -> bool {
    core.closing.store(true, Ordering::Release);
    core.pool.stop();
    let mut joined = true;
    for &(lane, thread) in launched {
        let mut retval = ptr::null_mut();
        let rc = unsafe { pthread_join(thread, &mut retval) };
        if rc != 0 {
            core.record_failure(lane);
            joined = false;
        }
    }
    if joined {
        clear_pool_bindings(core.generation);
        core.retire(0);
        for &(lane, _) in launched {
            core.retire(lane);
        }
    } else {
        lock(&ORPHANED_CORES).push(Arc::clone(core));
    }
    joined
}

fn validate_hooks(hooks: &BrowserPoolHooks) -> bool {
    hooks.bind.is_some()
        && hooks.pump.is_some()
        && hooks.execute.is_some()
        && hooks.close.is_some()
        && hooks.retire.is_some()
        && hooks.pending.is_some()
}

fn write_status(status_out: *mut i32, status: i32) {
    if !status_out.is_null() {
        unsafe {
            *status_out = status;
        }
    }
}

/// Create a Browser pool owned by Rust and start the prewarmed peers.
///
/// `status_out` receives 1 on success, 0 after a cleaned startup failure, and
/// 2 when a peer could not be joined and its C++ context must stay alive.
///
/// # Safety
/// `hooks` must point to a live hook table for the pool lifetime and
/// `threads_out` to at least `lanes` writable `u32` pthread handles.
#[no_mangle]
pub unsafe extern "C" fn fk_browser_pool_create(
    lanes: u32,
    hooks: *const BrowserPoolHooks,
    threads_out: *mut u32,
    status_out: *mut i32,
) -> *mut c_void {
    write_status(status_out, CREATE_CLEAN_FAILURE);
    if !(2..=MAX_LANES).contains(&lanes) || hooks.is_null() || threads_out.is_null() {
        return ptr::null_mut();
    }
    let Some(hooks) = (unsafe { hooks.as_ref() }).copied() else {
        return ptr::null_mut();
    };
    if !validate_hooks(&hooks) {
        return ptr::null_mut();
    }
    let pool = match Pool::new(lanes as usize, BROWSER_SPIN_US) {
        Ok(pool) => Arc::new(pool),
        Err(_) => return ptr::null_mut(),
    };
    let core = Arc::new(BrowserPoolCore {
        generation: pool.generation(),
        pool,
        hooks,
        lanes: lanes as usize,
        startup: Mutex::new(Startup {
            expected_peers: lanes as usize - 1,
            ready: 0,
            failed: false,
        }),
        startup_cv: Condvar::new(),
        failed_lane: AtomicI32::new(-1),
        closing: AtomicBool::new(false),
        closed_mask: AtomicU32::new(0),
    });

    if !core.bind(0) {
        core.record_failure(0);
        core.retire(0);
        return ptr::null_mut();
    }

    let mut threads = vec![0u32; lanes as usize];
    let mut launched: Vec<(u32, u32)> = Vec::with_capacity(lanes as usize - 1);
    let mut spawn_failed = false;
    for lane in 1..lanes {
        let launch = Box::new(PeerLaunch {
            core: Arc::clone(&core),
            lane,
        });
        let raw = Box::into_raw(launch);
        let mut thread = 0u32;
        let rc =
            unsafe { pthread_create(&mut thread, ptr::null(), peer_entry, raw.cast::<c_void>()) };
        if rc != 0 {
            unsafe {
                drop(Box::from_raw(raw));
            }
            spawn_failed = true;
            break;
        }
        threads[lane as usize] = thread;
        launched.push((lane, thread));
    }

    if !spawn_failed {
        let mut startup = lock(&core.startup);
        while startup.ready < startup.expected_peers && !startup.failed {
            startup = core
                .startup_cv
                .wait(startup)
                .unwrap_or_else(|error| error.into_inner());
        }
        if startup.failed || startup.ready != startup.expected_peers {
            spawn_failed = true;
        }
    }
    if spawn_failed || !core.pool.activate() {
        let joined = rollback_startup(&core, &launched);
        write_status(
            status_out,
            if joined {
                CREATE_CLEAN_FAILURE
            } else {
                CREATE_LIVE_PEER
            },
        );
        return ptr::null_mut();
    }

    for (lane, thread) in launched {
        unsafe {
            *threads_out.add(lane as usize) = thread;
        }
    }
    unsafe {
        *threads_out = 0;
    }
    let handle = Box::new(BrowserPoolHandle {
        core,
        threads,
        busy: AtomicBool::new(false),
    });
    write_status(status_out, CREATE_OK);
    Box::into_raw(handle).cast::<c_void>()
}

/// Stop, cancel resume bindings, join all started peers and retire every lane.
/// Returns 1 only after every peer joined and the handle was released.
///
/// # Safety
/// `handle` must be null or a pointer returned by `fk_browser_pool_create`.
#[no_mangle]
pub unsafe extern "C" fn fk_browser_pool_destroy(handle: *mut c_void) -> i32 {
    if handle.is_null() {
        return 0;
    }
    let handle = unsafe { Box::from_raw(handle.cast::<BrowserPoolHandle>()) };
    let core = Arc::clone(&handle.core);
    core.closing.store(true, Ordering::Release);
    core.pool.stop();
    let mut joined = true;
    for lane in 1..core.lanes {
        let thread = handle.threads[lane];
        if thread == 0 {
            core.record_failure(lane as u32);
            joined = false;
            continue;
        }
        let mut retval = ptr::null_mut();
        let rc = unsafe { pthread_join(thread, &mut retval) };
        if rc != 0 {
            core.record_failure(lane as u32);
            joined = false;
        }
    }
    if !joined {
        lock(&ORPHANED_HANDLES).push(*handle);
        return 0;
    }
    clear_pool_bindings(core.generation);
    for lane in 0..core.lanes {
        core.retire(lane as u32);
    }
    drop(handle);
    1
}

/// Execute one synchronous round barrier through the shared claim/finish
/// protocol. Lane zero runs inline on the caller; peers run on Rust-hosted
/// pthreads. Every submitted peer is awaited before returning on success or
/// failure.
///
/// # Safety
/// `handle` must be a live pool handle and `payload` must remain valid while
/// any lane step is running or yielded.
#[no_mangle]
pub unsafe extern "C" fn fk_browser_pool_run(
    handle: *mut c_void,
    active_mask: u32,
    count: u32,
    payload: usize,
) -> i32 {
    if handle.is_null() || count == 0 || count > MAX_LANES {
        return 0;
    }
    let handle = unsafe { &*handle.cast::<BrowserPoolHandle>() };
    let core = &handle.core;
    if count as usize > core.lanes {
        return 0;
    }
    let count_mask = (1u32 << count) - 1;
    if active_mask & !count_mask != 0 {
        return 0;
    }
    if handle
        .busy
        .compare_exchange(false, true, Ordering::AcqRel, Ordering::Acquire)
        .is_err()
    {
        return 0;
    }
    let _busy = BusyGuard(&handle.busy);
    if core.closing.load(Ordering::Acquire) || !core.pool.is_running() {
        return 0;
    }

    let mut failed = false;
    let mut submitted = 0u32;
    for lane in 1..count {
        if active_mask & (1u32 << lane) == 0 {
            continue;
        }
        if core.pool.submit(lane as usize, payload) {
            submitted |= 1u32 << lane;
        } else {
            core.record_failure(lane);
            failed = true;
        }
    }

    if active_mask & 1 != 0 {
        if core.pool.submit(0, payload) {
            match core.pool.claim_step(0) {
                Ok(WorkerStep::Run(step)) => match step_action(core, 0, step) {
                    StepAction::Continue => {}
                    StepAction::Yielded | StepAction::Exited => {
                        core.record_failure(0);
                        failed = true;
                    }
                },
                Ok(WorkerStep::Park) | Ok(WorkerStep::Exit) => {
                    core.record_failure(0);
                    failed = true;
                }
                Err(_) => {
                    core.record_failure(0);
                    failed = true;
                }
            }
        } else {
            core.record_failure(0);
            failed = true;
        }
    }

    for lane in 1..count {
        if submitted & (1u32 << lane) == 0 {
            continue;
        }
        match core.pool.wait_job(lane as usize) {
            Ok(WorkerPhase::Done) => {}
            Ok(_) | Err(_) => failed = true,
        }
    }

    if failed || !core.pool.is_running() {
        return 0;
    }
    1
}

/// First failed lane of the pool (sticky, -1 when none).
#[no_mangle]
pub unsafe extern "C" fn fk_browser_pool_failed_lane(handle: *mut c_void) -> i32 {
    if handle.is_null() {
        return -1;
    }
    let handle = unsafe { &*handle.cast::<BrowserPoolHandle>() };
    handle.core.failed_lane.load(Ordering::Acquire)
}

/// Configured lane count of the pool.
#[no_mangle]
pub unsafe extern "C" fn fk_browser_pool_lanes(handle: *mut c_void) -> u32 {
    if handle.is_null() {
        return 0;
    }
    let handle = unsafe { &*handle.cast::<BrowserPoolHandle>() };
    handle.core.lanes as u32
}

extern "C" {
    fn pthread_create(
        thread: *mut u32,
        attr: *const c_void,
        start: unsafe extern "C" fn(*mut c_void) -> *mut c_void,
        arg: *mut c_void,
    ) -> i32;
    fn pthread_join(thread: u32, retval: *mut *mut c_void) -> i32;
}
