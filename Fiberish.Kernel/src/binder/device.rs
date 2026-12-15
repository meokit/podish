//! Per-device Binder connection, context manager and member-thread state.
//!
//! Mirrors `BinderDeviceInode.BindTaskContext`, `TryGetConnection`,
//! `RegisterManager(Ext)`, `SetThreadLimit`, `Connection.GetThread`,
//! `BC_ENTER_LOOPER`/`BC_REGISTER_LOOPER`/`BC_EXIT_LOOPER`, `ExitLooper`,
//! `DropThread` and `Release` in `Fiberish.Core/VFS/BinderDeviceInode.cs`.
//! All mutable fields live under
//! one `Mutex<State>`; the lock is never held across a callback, wait, other
//! subsystem lock or destruction of a detached connection's thread map.
//! Armed call waits and per-connection eligible waiter indexes share that lock;
//! wakers are moved to a local batch and called or dropped only after unlock.

use std::collections::{HashMap, HashSet, VecDeque};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::Mutex;

use self::object::NodeNotificationKind;
use super::command::BinderCommand;

mod call;
mod call_poll;
mod call_wait;
mod death;
pub(super) mod object;
mod oneway;
mod reference;

pub use self::call::{CallEvent, CallId};
pub use self::call_poll::{CallPollTarget, CallPollWait};
pub use self::call_wait::{CallDelivery, CallWait};
pub use self::death::{DeathEvent, DeathEventKind, DeathTarget, DeathWatchId};
pub use self::oneway::{BufferId, OneWayTarget};

/// `FLAT_BINDER_FLAG_ACCEPTS_FDS` from `BinderDeviceInode.Objects.cs`.
pub const FLAT_BINDER_FLAG_ACCEPTS_FDS: u32 = 0x100;

const BINDER_DEVICE_BASE: u32 = 0x0a00;
const BINDER_DEVICE_MODE: u16 = 0o666;

/// Negative Linux errno, matching the managed inode's `-(int)Errno.*` results.
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
#[repr(i32)]
pub enum BinderError {
    /// `-EPERM`: closed/stale/foreign connection, owner mismatch, or sticky
    /// manager UID mismatch.
    PermissionDenied = -1,
    /// `-EAGAIN`: issuing thread's call event queue is full; no state changed.
    Again = -11,
    /// `-EBUSY`: context manager already installed, or a TID slot occupied by
    /// another live lifetime epoch.
    Busy = -16,
    /// `-EINVAL`: stale thread handle/identity no longer matches a live member.
    Invalid = -22,
    /// `-EOVERFLOW`: a device-local generation counter is exhausted; handles
    /// never wrap or recycle.
    Overflow = -75,
    /// `-EOPNOTSUPP`: unsupported `flat_binder_object` flags or nonzero
    /// pointer/cookie in `BINDER_SET_CONTEXT_MGR_EXT`.
    Unsupported = -95,
}

impl BinderError {
    /// The Linux errno value, already negated for guest syscall returns.
    pub const fn errno(self) -> i32 {
        self as i32
    }
}

pub type BinderResult<T> = Result<T, BinderError>;

/// Process identity: TGID plus a nonzero lifetime epoch; replaces the managed
/// `Process` object identity check in `TryGetConnection`.
#[derive(Clone, Copy, Debug, Eq, Hash, PartialEq)]
pub struct ProcessIdentity {
    tgid: i32,
    epoch: u64,
}

impl ProcessIdentity {
    pub fn new(tgid: i32, epoch: u64) -> Option<Self> {
        (tgid > 0 && epoch != 0).then_some(Self { tgid, epoch })
    }

    pub fn tgid(self) -> i32 {
        self.tgid
    }

    pub fn epoch(self) -> u64 {
        self.epoch
    }
}

/// Thread identity: TID, nonzero lifecycle epoch and owning process identity.
#[derive(Clone, Copy, Debug, Eq, Hash, PartialEq)]
pub struct ThreadIdentity {
    tid: i32,
    epoch: u64,
    owner: ProcessIdentity,
}

impl ThreadIdentity {
    pub fn new(tid: i32, epoch: u64, owner: ProcessIdentity) -> Option<Self> {
        (tid > 0 && epoch != 0).then_some(Self { tid, epoch, owner })
    }

    pub fn tid(self) -> i32 {
        self.tid
    }

    pub fn epoch(self) -> u64 {
        self.epoch
    }

    pub fn owner(self) -> ProcessIdentity {
        self.owner
    }
}

/// Unique device instance identity, independent of minor/rdev.
#[derive(Clone, Copy, Debug, Eq, Hash, PartialEq)]
pub struct DeviceId(u64);

impl DeviceId {
    pub fn get(self) -> u64 {
        self.0
    }
}

/// Binder character-device metadata from the managed constructor.
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub struct DeviceMetadata {
    pub minor: u32,
    pub rdev: u32,
    pub inode: u64,
    pub mode: u16,
}

/// One open description's connection: device id plus never-reused generation.
#[derive(Clone, Copy, Debug, Eq, Hash, PartialEq)]
pub struct ConnectionHandle {
    device: DeviceId,
    generation: u64,
}

impl ConnectionHandle {
    pub fn device(self) -> DeviceId {
        self.device
    }

    pub fn generation(self) -> u64 {
        self.generation
    }
}

/// Live connection snapshot; closed connections fail lookup.
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub struct ConnectionInfo {
    pub handle: ConnectionHandle,
    pub owner: ProcessIdentity,
    pub thread_count: usize,
    pub is_manager: bool,
    pub max_registered_loopers: u32,
    pub registered_loopers: u32,
    pub looper_requested: bool,
}

/// Member-thread handle bound to one connection generation, TID epoch and
/// membership generation. A recreated membership for the same task identity
/// gets a new membership generation, keeping old handles stale.
#[derive(Clone, Copy, Debug, Eq, Hash, PartialEq)]
pub struct ThreadHandle {
    connection: ConnectionHandle,
    tid: i32,
    epoch: u64,
    membership: u64,
}

impl ThreadHandle {
    pub fn connection(self) -> ConnectionHandle {
        self.connection
    }

    pub fn tid(self) -> i32 {
        self.tid
    }

    pub fn epoch(self) -> u64 {
        self.epoch
    }

    pub fn membership_generation(self) -> u64 {
        self.membership
    }
}

/// Live member-thread snapshot.
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub struct ThreadInfo {
    pub handle: ThreadHandle,
    pub connection: ConnectionHandle,
    pub owner: ProcessIdentity,
    pub tid: i32,
    pub epoch: u64,
    pub membership_generation: u64,
    pub looper: bool,
    pub registered: bool,
    pub frame_depth: usize,
    pub waiting_for_reply: bool,
}

/// Context manager generation, never reused after close/restart.
#[derive(Clone, Copy, Debug, Eq, Hash, PartialEq)]
pub struct ManagerId {
    device: DeviceId,
    generation: u64,
}

impl ManagerId {
    pub fn device(self) -> DeviceId {
        self.device
    }

    pub fn generation(self) -> u64 {
        self.generation
    }
}

/// Parsed `flat_binder_object` payload of `BINDER_SET_CONTEXT_MGR_EXT`.
/// Guard rejects flags outside `FLAT_BINDER_FLAG_ACCEPTS_FDS` or a nonzero
/// pointer/cookie, matching `RegisterManagerExt`.
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub struct ManagerExt {
    pub flags: u32,
    pub pointer: u64,
    pub cookie: u64,
}

/// Live context-manager identity, owner metadata and registration flags.
/// `node_pointer`/`node_cookie` are the context node's fixed `0`/`0`.
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub struct ContextManagerInfo {
    pub id: ManagerId,
    pub connection: ConnectionHandle,
    pub owner: ProcessIdentity,
    pub uid: u32,
    pub accepts_fds: bool,
    pub node_pointer: u64,
    pub node_cookie: u64,
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
enum LooperState {
    None,
    Entered,
    Registered,
}

struct ThreadRecord {
    epoch: u64,
    membership: u64,
    looper: LooperState,
    events: VecDeque<call::QueuedEvent>,
    frames: Vec<call::TransactionFrame>,
    wait: Option<call_wait::PendingWait>,
}

impl ThreadRecord {
    fn matches(&self, thread: ThreadHandle) -> bool {
        self.epoch == thread.epoch && self.membership == thread.membership
    }
}

fn process_eligible(member: &ThreadRecord) -> bool {
    member.looper != LooperState::None && member.frames.is_empty()
}

fn call_readable_parts(member: &ThreadRecord, incoming_empty: bool) -> bool {
    !member.events.is_empty() || (process_eligible(member) && !incoming_empty)
}

fn call_readable_member(connection: &ConnectionRecord, member: &ThreadRecord) -> bool {
    call_readable_parts(member, connection.incoming.is_empty())
}

fn connection_readable(threads: &HashMap<i32, ThreadRecord>, incoming_empty: bool) -> bool {
    threads
        .values()
        .any(|member| call_readable_parts(member, incoming_empty))
}

struct ConnectionRecord {
    owner: ProcessIdentity,
    threads: HashMap<i32, ThreadRecord>,
    incoming: VecDeque<call::QueuedEvent>,
    max_registered_loopers: u32,
    registered_loopers: u32,
    looper_requested: bool,
    eligible_waiters: HashSet<ThreadHandle>,
    call_polls: call_poll::Polls,
    arena: Option<oneway::ArenaState>,
    one_way_targets: HashMap<oneway::OneWayTarget, oneway::OneWayOrder>,
}

impl ConnectionRecord {
    fn exact_member(&self, thread: ThreadHandle) -> BinderResult<&ThreadRecord> {
        self.threads
            .get(&thread.tid)
            .filter(|member| member.matches(thread))
            .ok_or(BinderError::Invalid)
    }

    fn exact_member_mut(&mut self, thread: ThreadHandle) -> BinderResult<&mut ThreadRecord> {
        self.threads
            .get_mut(&thread.tid)
            .filter(|member| member.matches(thread))
            .ok_or(BinderError::Invalid)
    }

    /// Removes one membership and releases its registered-looper slot if held.
    fn remove_member(&mut self, tid: i32) -> Option<ThreadRecord> {
        let member = self.threads.remove(&tid)?;
        if member.looper == LooperState::Registered {
            self.registered_loopers -= 1;
        }
        Some(member)
    }
}

#[derive(Default)]
struct State {
    next_connection_generation: u64,
    next_thread_membership: u64,
    next_manager_generation: u64,
    next_wait_generation: u64,
    next_poll_generation: u64,
    next_buffer_generation: u64,
    connections: HashMap<u64, ConnectionRecord>,
    /// Sticky `_managerUid`: set by the first successful installation and
    /// retained across connection close/manager restart for the device lifetime.
    manager_uid: Option<u32>,
    manager: Option<ContextManagerInfo>,
    death: death::DeathState,
    objects: object::Objects,
    calls: call::CallState,
}

impl State {
    fn connection(&self, generation: u64) -> BinderResult<&ConnectionRecord> {
        self.connections
            .get(&generation)
            .ok_or(BinderError::PermissionDenied)
    }

    fn connection_mut(&mut self, generation: u64) -> BinderResult<&mut ConnectionRecord> {
        self.connections
            .get_mut(&generation)
            .ok_or(BinderError::PermissionDenied)
    }

    fn apply_reference_command(
        &mut self,
        connection: ConnectionHandle,
        handle: u32,
        strong: bool,
        delta: i32,
    ) -> BinderResult<()> {
        if handle == 0 {
            return Ok(());
        }
        let State { objects, death, .. } = self;
        objects.apply_handle_reference(connection, handle, strong, delta, false, death)
    }
}

static NEXT_DEVICE_ID: AtomicU64 = AtomicU64::new(0);

fn allocate_device_id(counter: &AtomicU64) -> Option<DeviceId> {
    counter
        .try_update(Ordering::Relaxed, Ordering::Relaxed, |current| {
            current.checked_add(1)
        })
        .ok()
        .map(|previous| DeviceId(previous + 1))
}

/// One Binder device's object graph behind a short mutex.
pub struct BinderDevice {
    id: DeviceId,
    metadata: DeviceMetadata,
    state: Mutex<State>,
}

impl BinderDevice {
    /// Creates a device with managed `Rdev`/`Ino`/`Mode` metadata.
    pub fn new(minor: u32) -> BinderResult<Self> {
        let device_number = BINDER_DEVICE_BASE
            .checked_add(minor)
            .ok_or(BinderError::Overflow)?;
        let id = allocate_device_id(&NEXT_DEVICE_ID).ok_or(BinderError::Overflow)?;
        Ok(Self {
            id,
            metadata: DeviceMetadata {
                minor,
                rdev: device_number,
                inode: u64::from(device_number),
                mode: BINDER_DEVICE_MODE,
            },
            state: Mutex::new(State::default()),
        })
    }

    pub fn id(&self) -> DeviceId {
        self.id
    }

    pub fn metadata(&self) -> DeviceMetadata {
        self.metadata
    }

    fn with_wakes<T>(
        &self,
        f: impl FnOnce(&mut State, &mut call_wait::WakeBatch) -> BinderResult<T>,
    ) -> BinderResult<T> {
        let mut wakes = call_wait::WakeBatch::new();
        let result = {
            let mut state = self.state.lock().unwrap();
            f(&mut state, &mut wakes)
        };
        wakes.wake();
        result
    }

    /// `BindTaskContext` equivalent for a non-path-only open: every call gets a
    /// distinct connection, including repeated opens by one process.
    pub fn open_connection(&self, owner: ProcessIdentity) -> BinderResult<ConnectionHandle> {
        let mut state = self.state.lock().unwrap();
        let generation = state
            .next_connection_generation
            .checked_add(1)
            .ok_or(BinderError::Overflow)?;
        state.next_connection_generation = generation;
        state.connections.insert(
            generation,
            ConnectionRecord {
                owner,
                threads: HashMap::new(),
                incoming: VecDeque::new(),
                max_registered_loopers: 0,
                registered_loopers: 0,
                looper_requested: false,
                eligible_waiters: HashSet::new(),
                call_polls: call_poll::Polls::default(),
                arena: None,
                one_way_targets: HashMap::new(),
            },
        );
        Ok(ConnectionHandle {
            device: self.id,
            generation,
        })
    }

    /// Live connection metadata; closed, stale, foreign or unknown handles
    /// fail with `EPERM`, matching `TryGetConnection`.
    pub fn connection_info(&self, connection: ConnectionHandle) -> BinderResult<ConnectionInfo> {
        if connection.device != self.id {
            return Err(BinderError::PermissionDenied);
        }
        let state = self.state.lock().unwrap();
        let record = state.connection(connection.generation)?;
        Ok(ConnectionInfo {
            handle: connection,
            owner: record.owner,
            thread_count: record.threads.len(),
            is_manager: state
                .manager
                .is_some_and(|manager| manager.connection == connection),
            max_registered_loopers: record.max_registered_loopers,
            registered_loopers: record.registered_loopers,
            looper_requested: record.looper_requested,
        })
    }

    /// `LinuxFile.Release` equivalent: invalidates the connection, member
    /// threads and, only if owned by this connection, the context manager.
    /// The manager UID stays reserved. Closing can queue reference and
    /// manager/handle death notifications for other connections on this device.
    /// Reference notification capacity is checked before any permanent object
    /// or death-state change; exhaustion returns `EOVERFLOW` with the
    /// connection, manager and all live watches intact. Closing an already
    /// closed or foreign handle fails with `EPERM`.
    pub fn close_connection(&self, connection: ConnectionHandle) -> BinderResult<()> {
        if connection.device != self.id {
            return Err(BinderError::PermissionDenied);
        }
        let detached = self.with_wakes(|state, wakes| {
            if !state.connections.contains_key(&connection.generation) {
                return Err(BinderError::PermissionDenied);
            }
            state.objects.close_connection(connection)?;
            state.release_connection_one_way_pins(connection);
            let mut record = state
                .connections
                .remove(&connection.generation)
                .ok_or(BinderError::PermissionDenied)?;
            let closed_manager = if state
                .manager
                .is_some_and(|manager| manager.connection == connection)
            {
                state.manager.take().map(|manager| manager.id)
            } else {
                None
            };
            if let Some(manager) = closed_manager {
                state.on_manager_closed(manager, connection);
            }
            state.on_owner_closed(connection);
            state.on_connection_closed(connection);
            record.take_all_waits(wakes);
            state.cleanup_connection_calls(&mut record, wakes);
            Ok(record)
        })?;
        // Detached thread state stays outside the state lock.
        drop(detached);
        Ok(())
    }

    /// `BINDER_SET_CONTEXT_MGR` equivalent. Order: connection/owner (`EPERM`),
    /// existing manager (`EBUSY`), sticky UID (`EPERM`), generation (`EOVERFLOW`).
    pub fn register_context_manager(
        &self,
        connection: ConnectionHandle,
        owner: ProcessIdentity,
        uid: u32,
    ) -> BinderResult<ManagerId> {
        self.register_manager(connection, owner, uid, None)
    }

    /// `BINDER_SET_CONTEXT_MGR_EXT` equivalent with a parsed
    /// `flat_binder_object`. Order: connection/owner (`EPERM`), object fields
    /// (`EOPNOTSUPP`), existing manager (`EBUSY`), sticky UID (`EPERM`).
    pub fn register_context_manager_ext(
        &self,
        connection: ConnectionHandle,
        owner: ProcessIdentity,
        uid: u32,
        ext: ManagerExt,
    ) -> BinderResult<ManagerId> {
        self.register_manager(connection, owner, uid, Some(ext))
    }

    fn register_manager(
        &self,
        connection: ConnectionHandle,
        owner: ProcessIdentity,
        uid: u32,
        ext: Option<ManagerExt>,
    ) -> BinderResult<ManagerId> {
        if connection.device != self.id {
            return Err(BinderError::PermissionDenied);
        }
        let mut state = self.state.lock().unwrap();
        let connection_owner = state.connection(connection.generation)?.owner;
        if connection_owner != owner {
            return Err(BinderError::PermissionDenied);
        }
        let accepts_fds = match ext {
            Some(ext) => {
                if ext.flags & !FLAT_BINDER_FLAG_ACCEPTS_FDS != 0
                    || ext.pointer != 0
                    || ext.cookie != 0
                {
                    return Err(BinderError::Unsupported);
                }
                ext.flags & FLAT_BINDER_FLAG_ACCEPTS_FDS != 0
            }
            None => false,
        };
        if state.manager.is_some() {
            return Err(BinderError::Busy);
        }
        if let Some(previous) = state.manager_uid {
            if previous != uid {
                return Err(BinderError::PermissionDenied);
            }
        }
        let generation = state
            .next_manager_generation
            .checked_add(1)
            .ok_or(BinderError::Overflow)?;
        state.next_manager_generation = generation;
        state.manager_uid = Some(uid);
        let id = ManagerId {
            device: self.id,
            generation,
        };
        state.manager = Some(ContextManagerInfo {
            id,
            connection,
            owner: connection_owner,
            uid,
            accepts_fds,
            node_pointer: 0,
            node_cookie: 0,
        });
        Ok(id)
    }

    /// Current context manager, if installed.
    pub fn context_manager(&self) -> Option<ContextManagerInfo> {
        self.state.lock().unwrap().manager
    }

    /// Resolves a manager generation to the current context node. Closed,
    /// restarted and foreign-device manager ids fail with `EINVAL`.
    pub fn resolve_context_manager(&self, id: ManagerId) -> BinderResult<ContextManagerInfo> {
        if id.device != self.id {
            return Err(BinderError::Invalid);
        }
        self.state
            .lock()
            .unwrap()
            .manager
            .filter(|manager| manager.id == id)
            .ok_or(BinderError::Invalid)
    }

    /// Sticky manager UID (`_managerUid`), retained across manager restart.
    pub fn manager_uid(&self) -> Option<u32> {
        self.state.lock().unwrap().manager_uid
    }

    /// `Connection.GetThread` equivalent. Repeated bind of a live identity is
    /// idempotent and consumes no generation. A different live epoch in the
    /// same TID returns `EBUSY`; owner mismatch returns `EPERM`. A new membership
    /// takes the next checked device-local generation or `EOVERFLOW` with no
    /// state mutation.
    pub fn bind_thread(
        &self,
        connection: ConnectionHandle,
        thread: ThreadIdentity,
    ) -> BinderResult<ThreadHandle> {
        if connection.device != self.id {
            return Err(BinderError::PermissionDenied);
        }
        let mut state = self.state.lock().unwrap();
        let connection_owner = state.connection(connection.generation)?.owner;
        if thread.owner != connection_owner {
            return Err(BinderError::PermissionDenied);
        }
        let existing = state
            .connection(connection.generation)?
            .threads
            .get(&thread.tid)
            .map(|member| (member.epoch, member.membership));
        let membership = match existing {
            Some((epoch, membership)) if epoch == thread.epoch => membership,
            Some(_) => return Err(BinderError::Busy),
            None => {
                let membership = state
                    .next_thread_membership
                    .checked_add(1)
                    .ok_or(BinderError::Overflow)?;
                state.next_thread_membership = membership;
                state.connection_mut(connection.generation)?.threads.insert(
                    thread.tid,
                    ThreadRecord {
                        epoch: thread.epoch,
                        membership,
                        looper: LooperState::None,
                        events: VecDeque::new(),
                        frames: Vec::new(),
                        wait: None,
                    },
                );
                membership
            }
        };
        Ok(ThreadHandle {
            connection,
            tid: thread.tid,
            epoch: thread.epoch,
            membership,
        })
    }

    /// Resolves a live member only when connection generation, TID epoch and
    /// membership generation all match. Closed connections fail with `EPERM`;
    /// removed or recreated memberships fail with `EINVAL`.
    pub fn thread_info(&self, thread: ThreadHandle) -> BinderResult<ThreadInfo> {
        if thread.connection.device != self.id {
            return Err(BinderError::PermissionDenied);
        }
        let state = self.state.lock().unwrap();
        let record = state.connection(thread.connection.generation)?;
        let member = record.exact_member(thread)?;
        Ok(ThreadInfo {
            handle: thread,
            connection: thread.connection,
            owner: record.owner,
            tid: thread.tid,
            epoch: member.epoch,
            membership_generation: member.membership,
            looper: member.looper != LooperState::None,
            registered: member.looper == LooperState::Registered,
            frame_depth: member.frames.len(),
            waiting_for_reply: member.frames.last().is_some_and(|frame| frame.outgoing()),
        })
    }

    /// `BINDER_SET_MAX_THREADS` equivalent: per-connection registered-looper
    /// quota. A value below the current count is valid, evicts nothing and
    /// still bounds future registrations.
    pub fn set_max_threads(&self, connection: ConnectionHandle, max: u32) -> BinderResult<()> {
        if connection.device != self.id {
            return Err(BinderError::PermissionDenied);
        }
        let mut state = self.state.lock().unwrap();
        state
            .connection_mut(connection.generation)?
            .max_registered_loopers = max;
        Ok(())
    }

    fn set_looper_state(&self, thread: ThreadHandle, target: LooperState) -> BinderResult<()> {
        if thread.connection.device != self.id {
            return Err(BinderError::PermissionDenied);
        }
        self.with_wakes(|state, wakes| {
            let record = state.connection_mut(thread.connection.generation)?;
            let at_limit = record.registered_loopers >= record.max_registered_loopers;
            let member = record.exact_member_mut(thread)?;
            if member.looper != LooperState::None || (target == LooperState::Registered && at_limit)
            {
                return Err(BinderError::Invalid);
            }
            member.looper = target;
            if target == LooperState::Registered {
                record.registered_loopers += 1;
                record.looper_requested = false;
            }
            record.looper_changed(thread, wakes);
            Ok(())
        })
    }

    /// `BC_ENTER_LOOPER`: marks a live idle member entered without consuming
    /// registered-looper quota. Already entered or registered members fail
    /// with `EINVAL` and no state change.
    pub fn enter_looper(&self, thread: ThreadHandle) -> BinderResult<()> {
        self.set_looper_state(thread, LooperState::Entered)
    }

    /// `BC_REGISTER_LOOPER`: marks a live idle member registered and consumes
    /// one registered-looper slot. Rejected with `EINVAL` when already entered
    /// or registered, or when the connection quota is full.
    pub fn register_looper(&self, thread: ThreadHandle) -> BinderResult<()> {
        self.set_looper_state(thread, LooperState::Registered)
    }

    /// `BC_EXIT_LOOPER`: clears looper membership on a live member, including
    /// an idle one, and releases a registered slot exactly once. The connection
    /// membership itself is kept.
    pub fn exit_looper(&self, thread: ThreadHandle) -> BinderResult<()> {
        if thread.connection.device != self.id {
            return Err(BinderError::PermissionDenied);
        }
        self.with_wakes(|state, wakes| {
            let record = state.connection_mut(thread.connection.generation)?;
            let previous = std::mem::replace(
                &mut record.exact_member_mut(thread)?.looper,
                LooperState::None,
            );
            if previous == LooperState::Registered {
                record.registered_loopers -= 1;
            }
            record.looper_changed(thread, wakes);
            Ok(())
        })
    }

    /// Applies one decoded write-stream command to live device state under the
    /// existing device mutex. Waker callbacks and their destruction run only
    /// after that mutex is released; no guest copy or second lock is used.
    ///
    /// `EnterLooper`, `RegisterLooper` and `ExitLooper` use the existing
    /// single-lock looper transitions and are supported here. Every other
    /// command validates the local device and live connection (`EPERM` for a
    /// foreign device, closed/unknown connection) and the exact member thread
    /// epoch and membership generation (`EINVAL` for a stale or recreated
    /// membership), including zero-handle reference commands and unsupported
    /// commands.
    ///
    /// `IncRefs`/`Acquire`/`Release`/`DecRefs` change only the caller
    /// connection's permanent handle counts, never transfer counts. Handle zero
    /// succeeds as a no-op even without a context manager. `IncRefsDone` and
    /// `AcquireDone` resolve the owner connection's indexed nonzero pointer
    /// with the exact cookie and matching delivered pending notification, then
    /// feed that exact `NotificationId` into the existing ACK logic. Because
    /// the guest wire carries only pointer, cookie and kind, a replay of an
    /// identical done command after a new delivery for the same
    /// pointer/cookie/kind is indistinguishable from acknowledging the new
    /// delivery.
    ///
    /// `RequestDeath`, `ClearDeath` and `DeadBinderDone` resolve guest
    /// handle/cookie fields against the caller connection's exact live member
    /// and the per-holder death indexes while holding the same device lock.
    /// `RequestDeath` handle 0 targets the current context manager (absent
    /// `EINVAL`) and a nonzero handle targets that live holder handle; a
    /// duplicate active target returns `EBUSY`, and an already closed owner
    /// queues one `DeadBinder` immediately. `ClearDeath` nonzero selects the
    /// exact holder handle watch with that cookie; handle 0 selects the oldest
    /// still-active manager watch generation of this holder with that cookie
    /// (including generations that survived a manager restart) and rejects a
    /// duplicate deferred clear on that oldest watch with `EINVAL` instead of
    /// skipping to a newer one. `DeadBinderDone(cookie)` selects the oldest
    /// delivered, not yet acknowledged `DeadBinder` of this holder and cookie,
    /// regardless of registration order or target, and never matches queued or
    /// acknowledged watches. Because the wire carries only a cookie, a repeat
    /// cannot be distinguished from the next eligible delivered watch or
    /// handle-0 clear once the prior one has finished.
    ///
    /// Synchronous `Transaction` and `Reply` support only plain zero-length
    /// bodies with zero flags and no scatter/gather (`buffers_size == None`);
    /// guest addresses are ignored for zero sizes. They share the existing
    /// device lock for call frames, exact call IDs, queue capacity and routing;
    /// `FreeBuffer`, nonzero flags/sizes and scatter/gather return
    /// `EOPNOTSUPP` without changing state.
    pub fn apply_command(&self, thread: ThreadHandle, command: BinderCommand) -> BinderResult<()> {
        match command {
            BinderCommand::EnterLooper => return self.enter_looper(thread),
            BinderCommand::RegisterLooper => return self.register_looper(thread),
            BinderCommand::ExitLooper => return self.exit_looper(thread),
            _ => {}
        }
        if thread.connection.device != self.id {
            return Err(BinderError::PermissionDenied);
        }
        self.with_wakes(|state, wakes| {
            state
                .connection(thread.connection.generation)?
                .exact_member(thread)?;
            match command {
                BinderCommand::IncRefs(handle) => {
                    state.apply_reference_command(thread.connection, handle, false, 1)
                }
                BinderCommand::Acquire(handle) => {
                    state.apply_reference_command(thread.connection, handle, true, 1)
                }
                BinderCommand::Release(handle) => {
                    state.apply_reference_command(thread.connection, handle, true, -1)
                }
                BinderCommand::DecRefs(handle) => {
                    state.apply_reference_command(thread.connection, handle, false, -1)
                }
                BinderCommand::IncRefsDone { pointer, cookie } => {
                    state.objects.acknowledge_node_command(
                        thread.connection,
                        pointer,
                        cookie,
                        NodeNotificationKind::IncRefs,
                    )
                }
                BinderCommand::AcquireDone { pointer, cookie } => {
                    state.objects.acknowledge_node_command(
                        thread.connection,
                        pointer,
                        cookie,
                        NodeNotificationKind::Acquire,
                    )
                }
                BinderCommand::RequestDeath { handle, cookie } => {
                    if handle == 0 {
                        state.request_manager_death_watch(
                            self.id,
                            thread.connection,
                            None,
                            cookie,
                        )?;
                    } else {
                        state.request_handle_death_watch(
                            self.id,
                            thread.connection,
                            handle,
                            cookie,
                        )?;
                    }
                    Ok(())
                }
                BinderCommand::ClearDeath { handle, cookie } => {
                    state.clear_death_command(thread.connection, handle, cookie)
                }
                BinderCommand::DeadBinderDone(cookie) => {
                    state.dead_binder_done_command(thread.connection, cookie)
                }
                BinderCommand::EnterLooper
                | BinderCommand::RegisterLooper
                | BinderCommand::ExitLooper => {
                    unreachable!("looper commands handled before locking")
                }
                BinderCommand::Transaction(transaction) => {
                    state.apply_transaction_command(self.id, thread, transaction, false, wakes)
                }
                BinderCommand::Reply(transaction) => {
                    state.apply_reply_command(thread, transaction, wakes)
                }
                BinderCommand::FreeBuffer(_) => Err(BinderError::Unsupported),
            }
        })
    }

    /// Synchronous `BINDER_THREAD_EXIT` ioctl from the current task. Validates
    /// connection and owner linkage (`EPERM`), removes the member whose TID
    /// epoch matches, and treats an absent member as a success no-op like
    /// `DropThread`. A different live epoch returns `EINVAL`. Because the Linux
    /// task stays alive, a later bind for the same identity creates a fresh
    /// membership generation; old handles remain stale. Asynchronous late
    /// retirement must use `retire_thread` instead.
    pub fn exit_thread(
        &self,
        connection: ConnectionHandle,
        thread: ThreadIdentity,
    ) -> BinderResult<()> {
        if connection.device != self.id {
            return Err(BinderError::PermissionDenied);
        }
        self.with_wakes(|state, wakes| {
            let removed = {
                let record = state.connection_mut(connection.generation)?;
                if thread.owner != record.owner {
                    return Err(BinderError::PermissionDenied);
                }
                match record
                    .threads
                    .get(&thread.tid)
                    .map(|member| (member.epoch, member.membership))
                {
                    Some((epoch, membership)) if epoch == thread.epoch => {
                        let handle = ThreadHandle {
                            connection,
                            tid: thread.tid,
                            epoch,
                            membership,
                        };
                        record.take_member_wait(handle, wakes);
                        record.remove_member(thread.tid)
                    }
                    Some(_) => return Err(BinderError::Invalid),
                    None => None,
                }
            };
            if let Some(member) = removed {
                state.cleanup_thread_member(member, wakes);
            }
            Ok(())
        })
    }

    /// Exact handle-based removal for asynchronous task retirement. Removes
    /// only the membership whose connection generation, TID epoch and
    /// membership generation all match; a stale handle against a recreated
    /// membership is rejected with `EINVAL` and leaves it intact. Closed or
    /// foreign connections fail with `EPERM`.
    pub fn retire_thread(&self, thread: ThreadHandle) -> BinderResult<()> {
        if thread.connection.device != self.id {
            return Err(BinderError::PermissionDenied);
        }
        self.with_wakes(|state, wakes| {
            let member = {
                let record = state.connection_mut(thread.connection.generation)?;
                record.exact_member(thread)?;
                record.take_member_wait(thread, wakes);
                record.remove_member(thread.tid)
            };
            if let Some(member) = member {
                state.cleanup_thread_member(member, wakes);
            }
            Ok(())
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn process(tgid: i32, epoch: u64) -> ProcessIdentity {
        ProcessIdentity::new(tgid, epoch).unwrap()
    }

    fn thread(tid: i32, epoch: u64, owner: ProcessIdentity) -> ThreadIdentity {
        ThreadIdentity::new(tid, epoch, owner).unwrap()
    }

    #[test]
    fn metadata_and_distinct_opens_from_one_process() {
        let device = BinderDevice::new(0x3f).unwrap();
        assert_eq!(
            device.metadata(),
            DeviceMetadata {
                minor: 0x3f,
                rdev: 0x0a3f,
                inode: 0x0a3f,
                mode: 0o666,
            }
        );
        assert!(matches!(
            BinderDevice::new(u32::MAX),
            Err(BinderError::Overflow)
        ));
        let twin = BinderDevice::new(0x3f).unwrap();
        assert_ne!(device.id(), twin.id());

        let owner = process(100, 1);
        let first = device.open_connection(owner).unwrap();
        let second = device.open_connection(owner).unwrap();
        assert_ne!(first, second);
        assert_eq!(first.device(), device.id());
        assert_eq!(second.device(), device.id());
        assert!(first.generation() != 0 && second.generation() != 0);

        let info = device.connection_info(first).unwrap();
        assert_eq!(info.owner, owner);
        assert_eq!(info.thread_count, 0);
        assert!(!info.is_manager);

        device.close_connection(first).unwrap();
        assert_eq!(
            device.connection_info(first),
            Err(BinderError::PermissionDenied)
        );
        assert_eq!(
            device.close_connection(first),
            Err(BinderError::PermissionDenied)
        );
        assert_eq!(device.connection_info(second).unwrap().owner, owner);
        device.close_connection(second).unwrap();
    }

    #[test]
    fn device_id_exhaustion_never_wraps() {
        let counter = AtomicU64::new(u64::MAX - 1);
        assert_eq!(allocate_device_id(&counter).unwrap().get(), u64::MAX);
        assert_eq!(allocate_device_id(&counter), None);
        assert_eq!(counter.load(Ordering::Relaxed), u64::MAX);
        let exhausted = AtomicU64::new(u64::MAX);
        assert_eq!(allocate_device_id(&exhausted), None);
        assert_eq!(exhausted.load(Ordering::Relaxed), u64::MAX);
        let fresh = AtomicU64::new(0);
        assert_eq!(allocate_device_id(&fresh).unwrap().get(), 1);
    }

    #[test]
    fn identities_require_nonzero_epochs_and_owner_linkage() {
        assert_eq!(ProcessIdentity::new(0, 1), None);
        assert_eq!(ProcessIdentity::new(-1, 1), None);
        assert_eq!(ProcessIdentity::new(10, 0), None);
        let owner = process(10, 1);
        assert_eq!(ThreadIdentity::new(0, 1, owner), None);
        assert_eq!(ThreadIdentity::new(-3, 1, owner), None);
        assert_eq!(ThreadIdentity::new(7, 0, owner), None);

        let device = BinderDevice::new(0x3f).unwrap();
        let connection = device.open_connection(owner).unwrap();
        let reused_pid = process(10, 2);
        let forked = process(11, 1);
        assert_eq!(
            device.register_context_manager(connection, reused_pid, 1000),
            Err(BinderError::PermissionDenied)
        );
        assert_eq!(
            device.register_context_manager(connection, forked, 1000),
            Err(BinderError::PermissionDenied)
        );
        let foreign_thread = thread(7, 1, reused_pid);
        assert_eq!(
            device.bind_thread(connection, foreign_thread),
            Err(BinderError::PermissionDenied)
        );
        let member = thread(7, 1, owner);
        let handle = device.bind_thread(connection, member).unwrap();
        assert_eq!(device.thread_info(handle).unwrap().owner, owner);
        assert_eq!(
            device.exit_thread(connection, foreign_thread),
            Err(BinderError::PermissionDenied)
        );
        assert_eq!(device.connection_info(connection).unwrap().thread_count, 1);
        assert_eq!(
            device
                .register_context_manager(connection, owner, 1000)
                .unwrap()
                .device(),
            device.id()
        );
    }

    #[test]
    fn competing_manager_installs_and_error_order() {
        let device = BinderDevice::new(0x3f).unwrap();
        let owner = process(100, 1);
        let first = device.open_connection(owner).unwrap();
        let second = device.open_connection(owner).unwrap();
        let manager = device.register_context_manager(first, owner, 1000).unwrap();
        let info = device.context_manager().unwrap();
        assert_eq!(info.id, manager);
        assert_eq!(info.connection, first);
        assert_eq!(info.owner, owner);
        assert_eq!(info.uid, 1000);
        assert!(!info.accepts_fds);
        assert_eq!((info.node_pointer, info.node_cookie), (0, 0));

        assert_eq!(
            device.register_context_manager(second, owner, 1000),
            Err(BinderError::Busy)
        );
        assert_eq!(
            device.register_context_manager(second, owner, 2000),
            Err(BinderError::Busy)
        );
        assert_eq!(
            device.register_context_manager(first, owner, 1000),
            Err(BinderError::Busy)
        );
        // Ext fields are checked before the existing-manager check.
        for ext in [
            ManagerExt {
                flags: 0x1000,
                pointer: 0,
                cookie: 0,
            },
            ManagerExt {
                flags: FLAT_BINDER_FLAG_ACCEPTS_FDS,
                pointer: 1,
                cookie: 0,
            },
            ManagerExt {
                flags: FLAT_BINDER_FLAG_ACCEPTS_FDS,
                pointer: 0,
                cookie: 1,
            },
        ] {
            assert_eq!(
                device.register_context_manager_ext(second, owner, 1000, ext),
                Err(BinderError::Unsupported)
            );
        }
        assert_eq!(
            device.register_context_manager_ext(
                second,
                owner,
                1000,
                ManagerExt {
                    flags: FLAT_BINDER_FLAG_ACCEPTS_FDS,
                    pointer: 0,
                    cookie: 0,
                },
            ),
            Err(BinderError::Busy)
        );
        // Connection validation still precedes ext validation.
        let other = process(200, 1);
        assert_eq!(
            device.register_context_manager_ext(
                second,
                other,
                1000,
                ManagerExt {
                    flags: 0x1000,
                    pointer: 0,
                    cookie: 0,
                },
            ),
            Err(BinderError::PermissionDenied)
        );
        assert_eq!(device.context_manager().unwrap().id, manager);
        assert_eq!(device.manager_uid(), Some(1000));
    }

    #[cfg(not(target_arch = "wasm32"))]
    #[test]
    fn threaded_competing_installs_have_one_winner() {
        use std::sync::mpsc::sync_channel;
        use std::sync::Arc;

        let device = Arc::new(BinderDevice::new(0x3f).unwrap());
        let owner = process(100, 1);
        let first = device.open_connection(owner).unwrap();
        let second = device.open_connection(owner).unwrap();
        let results = std::thread::scope(|scope| {
            let (first_tx, first_rx) = sync_channel::<()>(1);
            let (second_tx, second_rx) = sync_channel::<()>(1);
            let first_device = Arc::clone(&device);
            let first_join = scope.spawn(move || {
                first_rx
                    .recv()
                    .ok()
                    .map(|()| first_device.register_context_manager(first, owner, 1000))
            });
            let second_device = Arc::clone(&device);
            let second_join = scope.spawn(move || {
                second_rx
                    .recv()
                    .ok()
                    .map(|()| second_device.register_context_manager(second, owner, 1000))
            });
            // Bounded release after both spawns; a spawn failure unwinds and
            // drops both senders so a started worker returns instead of waiting.
            let _ = first_tx.try_send(());
            let _ = second_tx.try_send(());
            [first_join.join().unwrap(), second_join.join().unwrap()]
        });
        let mut winners = 0;
        let mut busy = 0;
        for result in results {
            match result {
                Some(Ok(_)) => winners += 1,
                Some(Err(BinderError::Busy)) => busy += 1,
                Some(Err(other)) => panic!("unexpected manager result: {other:?}"),
                None => panic!("worker was not released"),
            }
        }
        assert_eq!((winners, busy), (1, 1));
        assert!(device.context_manager().is_some());
    }

    #[test]
    fn manager_uid_is_sticky_across_close_restart_and_flags() {
        let device = BinderDevice::new(0x3f).unwrap();
        let owner = process(100, 1);
        let first = device.open_connection(owner).unwrap();
        assert_eq!(
            device.register_context_manager_ext(
                first,
                owner,
                1000,
                ManagerExt {
                    flags: 0x1000,
                    pointer: 0,
                    cookie: 0,
                },
            ),
            Err(BinderError::Unsupported)
        );
        assert_eq!(device.manager_uid(), None);
        assert!(device.context_manager().is_none());

        let old_manager = device
            .register_context_manager_ext(
                first,
                owner,
                1000,
                ManagerExt {
                    flags: FLAT_BINDER_FLAG_ACCEPTS_FDS,
                    pointer: 0,
                    cookie: 0,
                },
            )
            .unwrap();
        assert!(
            device
                .resolve_context_manager(old_manager)
                .unwrap()
                .accepts_fds
        );
        let member = device.bind_thread(first, thread(10, 1, owner)).unwrap();
        device.close_connection(first).unwrap();

        assert!(device.context_manager().is_none());
        assert_eq!(device.manager_uid(), Some(1000));
        assert_eq!(
            device.resolve_context_manager(old_manager),
            Err(BinderError::Invalid)
        );
        assert_eq!(
            device.thread_info(member),
            Err(BinderError::PermissionDenied)
        );
        let replacement = device.open_connection(owner).unwrap();
        assert_eq!(
            device.close_connection(first),
            Err(BinderError::PermissionDenied)
        );
        let new_manager = device
            .register_context_manager(replacement, owner, 1000)
            .unwrap();
        assert_ne!(new_manager, old_manager);
        assert_eq!(
            device.resolve_context_manager(old_manager),
            Err(BinderError::Invalid)
        );
        assert!(
            !device
                .resolve_context_manager(new_manager)
                .unwrap()
                .accepts_fds
        );
        assert_eq!(
            device.close_connection(first),
            Err(BinderError::PermissionDenied)
        );
        assert_eq!(
            device
                .resolve_context_manager(new_manager)
                .unwrap()
                .connection,
            replacement
        );

        device.close_connection(replacement).unwrap();
        let next = device.open_connection(owner).unwrap();
        assert_eq!(
            device.register_context_manager(next, owner, 2000),
            Err(BinderError::PermissionDenied)
        );
        assert!(device.context_manager().is_none());
        assert_eq!(device.manager_uid(), Some(1000));

        // A different process with the sticky UID may restart the manager,
        // matching RegisterManager's UID-only comparison.
        let other_owner = process(200, 1);
        let other = device.open_connection(other_owner).unwrap();
        let latest = device
            .register_context_manager(other, other_owner, 1000)
            .unwrap();
        assert_ne!(latest, old_manager);
        assert_ne!(latest, new_manager);
        assert_eq!(
            device.resolve_context_manager(latest).unwrap().owner,
            other_owner
        );
    }

    #[test]
    fn tid_reuse_never_aliases_stale_thread_handles() {
        let device = BinderDevice::new(0x3f).unwrap();
        let owner = process(100, 1);
        let connection = device.open_connection(owner).unwrap();
        let old_identity = thread(42, 1, owner);
        let old_handle = device.bind_thread(connection, old_identity).unwrap();
        assert_eq!(
            device.bind_thread(connection, old_identity).unwrap(),
            old_handle
        );
        assert_eq!(device.connection_info(connection).unwrap().thread_count, 1);

        let next_identity = thread(42, 2, owner);
        assert_eq!(
            device.bind_thread(connection, next_identity),
            Err(BinderError::Busy)
        );
        assert_eq!(device.thread_info(old_handle).unwrap().tid, 42);

        device.retire_thread(old_handle).unwrap();
        assert_eq!(device.thread_info(old_handle), Err(BinderError::Invalid));
        assert_eq!(device.retire_thread(old_handle), Err(BinderError::Invalid));
        assert_eq!(device.connection_info(connection).unwrap().thread_count, 0);

        let new_handle = device.bind_thread(connection, next_identity).unwrap();
        assert_ne!(new_handle, old_handle);
        assert!(new_handle.membership_generation() > old_handle.membership_generation());
        assert_eq!(device.thread_info(old_handle), Err(BinderError::Invalid));
        assert_eq!(device.thread_info(new_handle).unwrap().epoch, 2);
        assert_eq!(device.retire_thread(old_handle), Err(BinderError::Invalid));
        assert_eq!(
            device.exit_thread(connection, old_identity),
            Err(BinderError::Invalid)
        );
        assert_eq!(device.connection_info(connection).unwrap().thread_count, 1);
        assert_eq!(device.thread_info(new_handle).unwrap().epoch, 2);

        device.exit_thread(connection, next_identity).unwrap();
        assert_eq!(device.thread_info(new_handle), Err(BinderError::Invalid));
        let rebound = device.bind_thread(connection, next_identity).unwrap();
        assert_ne!(rebound, new_handle);
        assert_eq!(device.retire_thread(new_handle), Err(BinderError::Invalid));
        assert_eq!(device.thread_info(rebound).unwrap().epoch, 2);

        device.close_connection(connection).unwrap();
        assert_eq!(
            device.thread_info(rebound),
            Err(BinderError::PermissionDenied)
        );
        assert_eq!(
            device.retire_thread(rebound),
            Err(BinderError::PermissionDenied)
        );
        assert_eq!(
            device.bind_thread(connection, thread(43, 1, owner)),
            Err(BinderError::PermissionDenied)
        );
        assert_eq!(
            device.exit_thread(connection, next_identity),
            Err(BinderError::PermissionDenied)
        );
    }

    #[test]
    fn same_task_exit_and_rebind_rejects_stale_handles() {
        let device = BinderDevice::new(0x3f).unwrap();
        let owner = process(100, 1);
        let connection = device.open_connection(owner).unwrap();
        let identity = thread(42, 1, owner);
        let first = device.bind_thread(connection, identity).unwrap();
        assert_eq!(first.membership_generation(), 1);

        // BINDER_THREAD_EXIT removes the membership while the Linux task lives.
        device.exit_thread(connection, identity).unwrap();
        assert_eq!(device.thread_info(first), Err(BinderError::Invalid));

        // GetThread recreates the same (connection, tid, epoch) with a new
        // membership generation; the old handle must stay stale.
        let second = device.bind_thread(connection, identity).unwrap();
        assert_ne!(second, first);
        assert_eq!(second.membership_generation(), 2);
        assert_eq!(device.thread_info(first), Err(BinderError::Invalid));
        assert_eq!(device.thread_info(second).unwrap().membership_generation, 2);

        // A delayed asynchronous retirement for the old handle is rejected and
        // cannot remove the fresh membership.
        assert_eq!(device.retire_thread(first), Err(BinderError::Invalid));
        assert_eq!(device.thread_info(second).unwrap().tid, 42);

        // Exact handle retirement removes only its own membership.
        device.retire_thread(second).unwrap();
        assert_eq!(device.thread_info(second), Err(BinderError::Invalid));
        assert_eq!(device.retire_thread(second), Err(BinderError::Invalid));

        let third = device.bind_thread(connection, identity).unwrap();
        assert_eq!(third.membership_generation(), 3);
        assert_eq!(device.retire_thread(first), Err(BinderError::Invalid));
        assert_eq!(device.retire_thread(second), Err(BinderError::Invalid));
        assert_eq!(device.thread_info(third).unwrap().tid, 42);

        // A later synchronous BINDER_THREAD_EXIT from the same task removes the
        // current membership by identity, and the next bind is fresh again.
        device.exit_thread(connection, identity).unwrap();
        assert_eq!(device.thread_info(third), Err(BinderError::Invalid));
        let fourth = device.bind_thread(connection, identity).unwrap();
        assert_eq!(fourth.membership_generation(), 4);
        assert_eq!(device.retire_thread(third), Err(BinderError::Invalid));
        assert_eq!(device.thread_info(fourth).unwrap().tid, 42);

        device.close_connection(connection).unwrap();
        assert_eq!(
            device.retire_thread(fourth),
            Err(BinderError::PermissionDenied)
        );
    }

    #[test]
    fn membership_generation_is_not_consumed_by_failure_or_duplicate() {
        let device = BinderDevice::new(0x3f).unwrap();
        let owner = process(100, 1);
        let connection = device.open_connection(owner).unwrap();
        let identity = thread(7, 1, owner);
        let first = device.bind_thread(connection, identity).unwrap();
        assert_eq!(first.membership_generation(), 1);
        assert_eq!(device.bind_thread(connection, identity).unwrap(), first);
        assert_eq!(
            device.bind_thread(connection, thread(7, 2, owner)),
            Err(BinderError::Busy)
        );
        assert_eq!(
            device.bind_thread(connection, thread(8, 1, process(101, 1))),
            Err(BinderError::PermissionDenied)
        );
        let second = device.bind_thread(connection, thread(8, 1, owner)).unwrap();
        assert_eq!(second.membership_generation(), 2);
        assert_eq!(device.connection_info(connection).unwrap().thread_count, 2);
    }

    #[test]
    fn membership_generation_exhaustion_does_not_mutate() {
        let device = BinderDevice::new(0x3f).unwrap();
        let owner = process(100, 1);
        let connection = device.open_connection(owner).unwrap();
        device.state.lock().unwrap().next_thread_membership = u64::MAX - 1;
        let identity = thread(9, 1, owner);
        let first = device.bind_thread(connection, identity).unwrap();
        assert_eq!(first.membership_generation(), u64::MAX);

        // Idempotent live bind still works after exhaustion.
        assert_eq!(device.bind_thread(connection, identity).unwrap(), first);
        assert_eq!(
            device.bind_thread(connection, thread(10, 1, owner)),
            Err(BinderError::Overflow)
        );
        assert_eq!(
            device.bind_thread(connection, thread(9, 2, owner)),
            Err(BinderError::Busy)
        );
        {
            let state = device.state.lock().unwrap();
            assert_eq!(state.next_thread_membership, u64::MAX);
            assert_eq!(state.connections[&connection.generation].threads.len(), 1);
        }
        assert_eq!(
            device.thread_info(first).unwrap().membership_generation,
            u64::MAX
        );

        device.retire_thread(first).unwrap();
        assert_eq!(
            device.bind_thread(connection, thread(10, 1, owner)),
            Err(BinderError::Overflow)
        );
        assert_eq!(device.connection_info(connection).unwrap().thread_count, 0);
        assert!(device
            .state
            .lock()
            .unwrap()
            .connections
            .values()
            .all(|record| record.threads.values().all(|member| member.membership != 0)));
    }

    #[test]
    fn cross_device_handles_never_alias() {
        let binder = BinderDevice::new(0x3f).unwrap();
        let hwbinder = BinderDevice::new(0x3e).unwrap();
        assert_ne!(binder.id(), hwbinder.id());
        let owner = process(100, 1);
        let binder_connection = binder.open_connection(owner).unwrap();
        let hw_connection = hwbinder.open_connection(owner).unwrap();
        assert_eq!(binder_connection.generation(), 1);
        assert_eq!(hw_connection.generation(), 1);
        assert_ne!(binder_connection, hw_connection);

        let binder_manager = binder
            .register_context_manager(binder_connection, owner, 1000)
            .unwrap();
        let hw_manager = hwbinder
            .register_context_manager(hw_connection, owner, 2000)
            .unwrap();
        assert_eq!(binder.manager_uid(), Some(1000));
        assert_eq!(hwbinder.manager_uid(), Some(2000));
        assert_eq!(
            binder.resolve_context_manager(hw_manager),
            Err(BinderError::Invalid)
        );
        assert_eq!(
            hwbinder.resolve_context_manager(binder_manager),
            Err(BinderError::Invalid)
        );

        let binder_thread = binder
            .bind_thread(binder_connection, thread(7, 1, owner))
            .unwrap();
        let hw_thread = hwbinder
            .bind_thread(hw_connection, thread(7, 1, owner))
            .unwrap();
        assert_eq!(
            hwbinder.thread_info(binder_thread),
            Err(BinderError::PermissionDenied)
        );
        assert_eq!(
            binder.thread_info(hw_thread),
            Err(BinderError::PermissionDenied)
        );
        assert_eq!(
            hwbinder.retire_thread(binder_thread),
            Err(BinderError::PermissionDenied)
        );
        assert_eq!(
            hwbinder.close_connection(binder_connection),
            Err(BinderError::PermissionDenied)
        );
        assert_eq!(
            hwbinder.exit_thread(binder_connection, thread(7, 1, owner)),
            Err(BinderError::PermissionDenied)
        );
        assert_eq!(
            hwbinder.register_context_manager(binder_connection, owner, 1000),
            Err(BinderError::PermissionDenied)
        );
        assert_eq!(
            hwbinder.connection_info(binder_connection),
            Err(BinderError::PermissionDenied)
        );

        binder.close_connection(binder_connection).unwrap();
        assert!(binder.context_manager().is_none());
        assert_eq!(
            hwbinder.resolve_context_manager(hw_manager).unwrap().uid,
            2000
        );
        assert_eq!(hwbinder.thread_info(hw_thread).unwrap().tid, 7);
        assert_eq!(
            hwbinder
                .connection_info(hw_connection)
                .unwrap()
                .thread_count,
            1
        );

        let ordinary = binder.open_connection(owner).unwrap();
        binder.close_connection(ordinary).unwrap();
        assert_eq!(
            hwbinder
                .resolve_context_manager(hw_manager)
                .unwrap()
                .connection,
            hw_connection
        );
    }

    #[test]
    fn closing_other_connection_leaves_manager_and_threads_intact() {
        let device = BinderDevice::new(0x3f).unwrap();
        let owner = process(100, 1);
        let manager_connection = device.open_connection(owner).unwrap();
        let client_connection = device.open_connection(owner).unwrap();
        let manager = device
            .register_context_manager(manager_connection, owner, 1000)
            .unwrap();
        let manager_thread = device
            .bind_thread(manager_connection, thread(1, 1, owner))
            .unwrap();
        let client_thread = device
            .bind_thread(client_connection, thread(2, 1, owner))
            .unwrap();

        device.close_connection(client_connection).unwrap();
        assert_eq!(
            device.thread_info(client_thread),
            Err(BinderError::PermissionDenied)
        );
        assert_eq!(device.resolve_context_manager(manager).unwrap().id, manager);
        assert_eq!(device.thread_info(manager_thread).unwrap().tid, 1);
        assert_eq!(
            device
                .connection_info(manager_connection)
                .unwrap()
                .thread_count,
            1
        );
        assert_eq!(device.manager_uid(), Some(1000));

        device.close_connection(manager_connection).unwrap();
        assert!(device.context_manager().is_none());
        assert_eq!(
            device.thread_info(manager_thread),
            Err(BinderError::PermissionDenied)
        );
        assert_eq!(
            device.resolve_context_manager(manager),
            Err(BinderError::Invalid)
        );
    }

    #[test]
    fn connection_and_manager_generation_exhaustion_returns_overflow() {
        let device = BinderDevice::new(0x3f).unwrap();
        let owner = process(100, 1);
        let first = device.open_connection(owner).unwrap();
        device.state.lock().unwrap().next_connection_generation = u64::MAX - 1;
        let last = device.open_connection(owner).unwrap();
        assert_eq!(last.generation(), u64::MAX);
        assert_eq!(device.open_connection(owner), Err(BinderError::Overflow));
        assert_eq!(device.connection_info(last).unwrap().handle, last);
        assert!(device.connection_info(first).is_ok());
        assert!(device
            .state
            .lock()
            .unwrap()
            .connections
            .keys()
            .all(|&generation| generation != 0));
        device.close_connection(last).unwrap();

        let device = BinderDevice::new(0x3e).unwrap();
        let connection = device.open_connection(owner).unwrap();
        device.state.lock().unwrap().next_manager_generation = u64::MAX;
        assert_eq!(
            device.register_context_manager(connection, owner, 1000),
            Err(BinderError::Overflow)
        );
        assert_eq!(device.manager_uid(), None);
        assert!(device.context_manager().is_none());
        assert_eq!(
            device.register_context_manager(connection, owner, 1000),
            Err(BinderError::Overflow)
        );

        device.state.lock().unwrap().next_manager_generation = u64::MAX - 1;
        let manager = device
            .register_context_manager(connection, owner, 1000)
            .unwrap();
        assert_eq!(manager.generation(), u64::MAX);
        device.close_connection(connection).unwrap();
        let replacement = device.open_connection(owner).unwrap();
        assert_eq!(
            device.register_context_manager(replacement, owner, 1000),
            Err(BinderError::Overflow)
        );
        assert!(device.context_manager().is_none());
        assert_eq!(device.manager_uid(), Some(1000));
        assert_eq!(
            device.resolve_context_manager(manager),
            Err(BinderError::Invalid)
        );

        let mut errno_values = [
            BinderError::PermissionDenied,
            BinderError::Again,
            BinderError::Busy,
            BinderError::Invalid,
            BinderError::Overflow,
            BinderError::Unsupported,
        ]
        .map(BinderError::errno);
        errno_values.sort_unstable();
        assert_eq!(errno_values, [-95, -75, -22, -16, -11, -1]);
    }

    fn looper_flags(device: &BinderDevice, thread: ThreadHandle) -> (bool, bool) {
        let info = device.thread_info(thread).unwrap();
        (info.looper, info.registered)
    }

    fn looper_quota(device: &BinderDevice, connection: ConnectionHandle) -> (u32, u32) {
        let info = device.connection_info(connection).unwrap();
        (info.max_registered_loopers, info.registered_loopers)
    }

    #[test]
    fn looper_state_transitions_and_quota() {
        let device = BinderDevice::new(0x3f).unwrap();
        let other = BinderDevice::new(0x3e).unwrap();
        let owner = process(100, 1);
        let connection = device.open_connection(owner).unwrap();
        let identities = [thread(1, 1, owner), thread(2, 1, owner)];
        let [first, second] = identities.map(|id| device.bind_thread(connection, id).unwrap());

        assert_eq!(looper_quota(&device, connection), (0, 0));
        assert_eq!(looper_flags(&device, first), (false, false));
        assert_eq!(device.register_looper(first), Err(BinderError::Invalid));
        device.enter_looper(first).unwrap();
        assert_eq!(looper_flags(&device, first), (true, false));
        assert_eq!(device.enter_looper(first), Err(BinderError::Invalid));
        assert_eq!(device.register_looper(first), Err(BinderError::Invalid));
        device.exit_looper(first).unwrap();
        device.exit_looper(first).unwrap();
        assert_eq!(looper_flags(&device, first), (false, false));

        device.set_max_threads(connection, 2).unwrap();
        assert_eq!(looper_quota(&device, connection), (2, 0));
        device.enter_looper(second).unwrap();
        assert_eq!(device.register_looper(second), Err(BinderError::Invalid));
        assert_eq!(looper_flags(&device, second), (true, false));
        assert_eq!(looper_quota(&device, connection), (2, 0));
        device.register_looper(first).unwrap();
        assert_eq!(looper_flags(&device, first), (true, true));
        assert_eq!(looper_quota(&device, connection), (2, 1));

        // Spare quota still rejects duplicate registration and enter.
        assert_eq!(device.register_looper(first), Err(BinderError::Invalid));
        assert_eq!(device.enter_looper(first), Err(BinderError::Invalid));
        assert_eq!(looper_flags(&device, first), (true, true));
        assert_eq!(looper_quota(&device, connection), (2, 1));
        device.exit_looper(second).unwrap();
        device.register_looper(second).unwrap();
        assert_eq!(looper_quota(&device, connection), (2, 2));
        device.exit_looper(first).unwrap();
        assert_eq!(looper_quota(&device, connection), (2, 1));

        assert_eq!(
            device.bind_thread(connection, identities[1]).unwrap(),
            second
        );
        assert_eq!(looper_flags(&device, second), (true, true));

        assert_eq!(
            other.register_looper(first),
            Err(BinderError::PermissionDenied)
        );
        assert_eq!(
            other.set_max_threads(connection, 4),
            Err(BinderError::PermissionDenied)
        );
        assert_eq!(other.exit_looper(first), Err(BinderError::PermissionDenied));
        device.close_connection(connection).unwrap();
        for result in [
            device.enter_looper(first),
            device.register_looper(first),
            device.exit_looper(first),
            device.set_max_threads(connection, 4),
        ] {
            assert_eq!(result, Err(BinderError::PermissionDenied));
        }
    }

    #[test]
    fn looper_downsize_and_drop_paths() {
        let device = BinderDevice::new(0x3f).unwrap();
        let owner = process(100, 1);
        let connection = device.open_connection(owner).unwrap();
        device.set_max_threads(connection, 2).unwrap();
        let identities = [
            thread(1, 1, owner),
            thread(2, 1, owner),
            thread(3, 1, owner),
        ];
        let handles = identities.map(|id| device.bind_thread(connection, id).unwrap());
        device.register_looper(handles[0]).unwrap();
        device.register_looper(handles[1]).unwrap();
        assert_eq!(looper_quota(&device, connection), (2, 2));

        device.set_max_threads(connection, 1).unwrap();
        assert_eq!(looper_quota(&device, connection), (1, 2));
        assert_eq!(looper_flags(&device, handles[0]), (true, true));
        assert_eq!(looper_flags(&device, handles[1]), (true, true));
        assert_eq!(
            device.register_looper(handles[2]),
            Err(BinderError::Invalid)
        );
        device.exit_looper(handles[0]).unwrap();
        assert_eq!(looper_quota(&device, connection), (1, 1));
        assert_eq!(
            device.register_looper(handles[2]),
            Err(BinderError::Invalid)
        );
        device.exit_looper(handles[1]).unwrap();
        device.register_looper(handles[2]).unwrap();

        // Synchronous exit releases the slot once and removes membership.
        device.exit_thread(connection, identities[2]).unwrap();
        assert_eq!(looper_quota(&device, connection), (1, 0));
        assert_eq!(device.thread_info(handles[2]), Err(BinderError::Invalid));
        device.exit_thread(connection, identities[2]).unwrap();
        assert_eq!(looper_quota(&device, connection), (1, 0));
        assert_eq!(device.connection_info(connection).unwrap().thread_count, 2);

        // Recreated membership starts idle; old exact handles are stale.
        let rebound = device.bind_thread(connection, identities[2]).unwrap();
        assert_eq!(looper_flags(&device, rebound), (false, false));
        assert_eq!(
            device.register_looper(handles[2]),
            Err(BinderError::Invalid)
        );
        assert_eq!(device.retire_thread(handles[2]), Err(BinderError::Invalid));
        device.register_looper(rebound).unwrap();
        device.retire_thread(rebound).unwrap();
        assert_eq!(looper_quota(&device, connection), (1, 0));
        assert_eq!(device.connection_info(connection).unwrap().thread_count, 2);
        assert_eq!(device.retire_thread(rebound), Err(BinderError::Invalid));
        assert_eq!(looper_quota(&device, connection), (1, 0));
    }

    fn set_notification_sequence(device: &BinderDevice, value: u64) {
        device
            .state
            .lock()
            .unwrap()
            .objects
            .set_notification_sequence(value);
    }

    fn notification_sequence(device: &BinderDevice) -> u64 {
        device.state.lock().unwrap().objects.notification_sequence()
    }

    struct AckFixture {
        device: BinderDevice,
        owner: ConnectionHandle,
        holder: ConnectionHandle,
        owner_member: ThreadHandle,
        node: crate::binder::NodeId,
        handle: u32,
        acquire: BinderCommand,
        inc_refs: BinderCommand,
    }

    impl AckFixture {
        fn new(pointer: u64, cookie: u64) -> Self {
            let device = BinderDevice::new(0x3f).unwrap();
            let owner = device.open_connection(process(100, 1)).unwrap();
            let holder = device.open_connection(process(200, 1)).unwrap();
            let owner_member = device
                .bind_thread(owner, thread(11, 1, process(100, 1)))
                .unwrap();
            let node = device.export_node(owner, pointer, cookie, 0).unwrap();
            let handle = device.acquire_handle(holder, node, true).unwrap();
            Self {
                device,
                owner,
                holder,
                owner_member,
                node,
                handle,
                acquire: BinderCommand::AcquireDone { pointer, cookie },
                inc_refs: BinderCommand::IncRefsDone { pointer, cookie },
            }
        }

        fn apply(&self, command: BinderCommand) -> BinderResult<()> {
            self.device.apply_command(self.owner_member, command)
        }

        fn change(&self, strong: bool, delta: i32) -> BinderResult<()> {
            self.device
                .change_buffer_reference(self.holder, self.handle, strong, delta)
        }

        fn reacquire(&self) -> BinderResult<u32> {
            self.device.acquire_handle(self.holder, self.node, true)
        }

        fn take_kinds(&self) -> Vec<NodeNotificationKind> {
            let notifications = self.device.take_owner_notifications(self.owner).unwrap();
            notifications.iter().map(|entry| entry.kind).collect()
        }
    }

    #[test]
    fn command_done_replay_matches_new_delivery_with_same_wire_fields() {
        let fixture = AckFixture::new(0x5000, 7);
        assert_eq!(
            fixture.take_kinds(),
            [NodeNotificationKind::IncRefs, NodeNotificationKind::Acquire]
        );
        fixture.apply(fixture.acquire).unwrap();
        fixture.apply(fixture.inc_refs).unwrap();
        fixture.change(true, -1).unwrap();
        fixture.reacquire().unwrap();
        assert_eq!(
            fixture.take_kinds(),
            [
                NodeNotificationKind::Release,
                NodeNotificationKind::DecRefs,
                NodeNotificationKind::IncRefs,
                NodeNotificationKind::Acquire
            ]
        );
        let info = fixture.device.node_info(fixture.node).unwrap();
        assert!(info.strong_awaiting_ack && info.weak_awaiting_ack);
        fixture.apply(fixture.acquire).unwrap();
        fixture.apply(fixture.inc_refs).unwrap();
        let info = fixture.device.node_info(fixture.node).unwrap();
        assert!(!info.strong_awaiting_ack && !info.weak_awaiting_ack);
    }

    #[test]
    fn command_ack_sequence_exhaustion_keeps_slot_and_recovers() {
        let fixture = AckFixture::new(0x4000, 9);
        assert_eq!(
            fixture.take_kinds(),
            [NodeNotificationKind::IncRefs, NodeNotificationKind::Acquire]
        );
        fixture.change(true, -1).unwrap();
        let saved = notification_sequence(&fixture.device);
        set_notification_sequence(&fixture.device, u64::MAX);
        assert_eq!(fixture.apply(fixture.acquire), Err(BinderError::Overflow));
        let info = fixture.device.node_info(fixture.node).unwrap();
        assert!(info.strong_notified && info.strong_awaiting_ack);
        assert!(info.weak_notified && info.weak_awaiting_ack);
        assert_eq!(notification_sequence(&fixture.device), u64::MAX);
        assert!(fixture.take_kinds().is_empty());
        set_notification_sequence(&fixture.device, saved);
        fixture.apply(fixture.acquire).unwrap();
        assert_eq!(fixture.take_kinds(), [NodeNotificationKind::Release]);
        assert_eq!(notification_sequence(&fixture.device), saved + 1);
        fixture.apply(fixture.inc_refs).unwrap();
        assert_eq!(fixture.take_kinds(), [NodeNotificationKind::DecRefs]);
        assert_eq!(notification_sequence(&fixture.device), saved + 2);
        assert_eq!(
            fixture.device.node_info(fixture.node),
            Err(BinderError::Invalid)
        );
    }
}
