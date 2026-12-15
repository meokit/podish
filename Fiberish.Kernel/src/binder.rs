//! Binder device object graph (B36a) and write-command decoder (B36b).
//!
//! Per-device connection, context-manager and member-thread state behind one
//! short device mutex, shared by Native and Browser. No managed objects, raw
//! pointers or locks into other kernel subsystems; waker callbacks and their
//! destruction run only after the device lock is released.
//!
//! Source contract (`Fiberish.Core/VFS/BinderDeviceInode.cs`):
//! - `BindTaskContext` creates one `Connection` per non-path-only open; copied
//!   descriptions share it, and `TryGetConnection` requires the same live
//!   `Process` object, so fork children cannot use it.
//! - `RegisterManager` checks no existing `_contextNode` (`EBUSY`), then sticky
//!   `_managerUid` (`EPERM`), then stores UID and context node. `Release` clears
//!   `_contextNode` only for the owning connection and retains `_managerUid`, so
//!   a restarted manager must keep the same UID. `RegisterManagerExt` parses a
//!   `flat_binder_object` and rejects unknown flags or nonzero pointer/cookie
//!   with `EOPNOTSUPP` before `EBUSY`/`EPERM`.
//! - `Connection.GetThread` keys threads by TID and subscribes `task.Retiring`;
//!   `DropThread` / the `BINDER_THREAD_EXIT` ioctl removes a membership.
//!   `Release` closes the connection, clears its manager and member threads.
//! - Device metadata: `Rdev = Ino = 0x0a00 + minor`, mode `0666`.
//!
//! Equivalent Rust model:
//! - Process/thread identities are caller-supplied `tgid`/`tid` plus nonzero
//!   lifetime epochs. `ThreadIdentity` carries its owner process; operations
//!   check it against the connection owner, so PID/TID reuse cannot alias.
//! - Connection and manager handles carry a device-unique never-reused
//!   generation; exhaustion returns `EOVERFLOW`. Each thread membership also
//!   gets a checked never-reused membership generation. `BINDER_THREAD_EXIT`
//!   removes a live task's membership while the Linux task still exists, and a
//!   later `GetThread` recreates it on the same `(connection, tid, epoch)`. The
//!   old `ThreadHandle` must stay stale, so handle resolution requires the
//!   exact membership generation.
//! - `exit_thread(connection, ThreadIdentity)` is only the synchronous
//!   `BINDER_THREAD_EXIT` path from the current task. Asynchronous late
//!   retirement must use `retire_thread(ThreadHandle)`, which removes only the
//!   exact membership and rejects stale handles, so a delayed retirement cannot
//!   delete a recreated membership for the same task identity.
//! - Connection lookup failure (closed/stale/foreign handle or changed owner
//!   process) returns `EPERM`, matching `TryGetConnection`. The managed fd table
//!   would reject an invalid fd with `EBADF` before the inode; this API starts
//!   at the device boundary. Binding a second live epoch for an occupied TID
//!   returns `EBUSY`; manager UID is `u32` rather than managed `int` EUID.
//!
//! `binder/device/death.rs` implements typed death watches for context manager
//! generations (`request_death_notification`) and ordinary nonzero handles
//! (`request_handle_death_notification`): `DeathTarget`/`DeathWatchId`,
//! deferred clear, single per-holder FIFO events and exact-generation
//! acknowledgement. Ordinary watches retain the exact holder handle while they
//! exist without changing reference or pin counts, and owner close notifies
//! each live watching holder once.
//!
//! Non-context nodes, handles, strong/weak and buffer-transfer references,
//! target-buffer pins, ordered owner notifications and acknowledgement tokens
//! are implemented in `binder/device/object.rs` over `binder/device/reference.rs`.
//! `binder/command.rs` decodes the B36b write-command stream
//! (`BinderDeviceInode.ConsumeCommands`): `consume_commands` validates the
//! write cursor, copies the opcode and exact nonzero body separately through
//! caller closures, decodes the 64-bit protocol into `BinderCommand` and
//! advances the cursor only after the command handler succeeds. It performs no
//! guest address validation, transaction validation, object work or FFI.
//!
//! `binder/device/call.rs` implements controlled synchronous transaction and
//! reply routing over the same device mutex. `binder/device/call_wait.rs` adds
//! one-shot readiness waits (`arm_call_wait`/`CallWait`) and looper spawn
//! requests (`take_call_delivery`/`CallDelivery`) for the same call queues,
//! keeping waker callbacks outside the device lock. `binder/device/call_poll.rs`
//! adds non-consuming poll checks (`poll_calls`) and independent one-shot
//! readiness subscriptions (`arm_call_poll`/`CallPollWait`) for member or
//! connection call queues. `binder/device/oneway.rs`
//! implements the typed safe one-way API (`bind_arena`, `send_one_way`,
//! `read_buffer`, `free_buffer`, `CallEvent::OneWay`): per-connection logical
//! arena, bounded payload snapshots, per-target in-flight/deferred ordering,
//! target-buffer pins and owner-close cleanup. Guest wire commands are
//! unchanged: `BC_FREE_BUFFER`, nonzero flags, nonempty bodies and
//! scatter/gather still return `EOPNOTSUPP` through `apply_command`. Controlled
//! synchronous calls can additionally authorize one priority donation edge on
//! delivery (B34f-h): only the `DispatchBinder` adapter marks a call record
//! authorized and creates donations, while raw sends and takes create none.
//! Raw committed replies, thread exits/retirement and connection closes still
//! revoke installed donations. Later stages cover arena and FD transfer (B36c),
//! the managed switch and checkpoint restore (B36d), and guest ioctl entry.

mod command;
mod device;

pub use command::{consume_commands, BinderCommand, BinderTransaction};
pub use device::object::{
    BufferPin, HandleInfo, NodeId, NodeInfo, NodeNotificationKind, NotificationId,
    OwnerNotification, FLAT_BINDER_FLAG_SECURITY_CONTEXT, MAX_REFERENCES,
};
pub use device::{
    BinderDevice, BinderError, BinderResult, BufferId, CallDelivery, CallEvent, CallId,
    CallPollTarget, CallPollWait, CallWait, ConnectionHandle, ConnectionInfo, ContextManagerInfo,
    DeathEvent, DeathEventKind, DeathTarget, DeathWatchId, DeviceId, DeviceMetadata, ManagerExt,
    ManagerId, OneWayTarget, ProcessIdentity, ThreadHandle, ThreadIdentity, ThreadInfo,
    FLAT_BINDER_FLAG_ACCEPTS_FDS,
};

#[cfg(all(test, not(target_arch = "wasm32")))]
mod acceptance;

#[cfg(all(test, not(target_arch = "wasm32")))]
mod watch_acceptance;

#[cfg(all(test, not(target_arch = "wasm32")))]
mod looper_acceptance;

#[cfg(test)]
mod command_acceptance;

#[cfg(test)]
mod apply_acceptance;

#[cfg(test)]
mod death_command_acceptance;

#[cfg(test)]
mod call_acceptance;

#[cfg(all(test, not(target_arch = "wasm32")))]
mod call_exit_acceptance;

#[cfg(all(test, not(target_arch = "wasm32")))]
mod call_wait_acceptance;

#[cfg(all(test, not(target_arch = "wasm32")))]
mod spawn_acceptance;

#[cfg(all(test, not(target_arch = "wasm32")))]
mod oneway_races;

#[cfg(all(test, not(target_arch = "wasm32")))]
mod oneway_acceptance;

#[cfg(all(test, not(target_arch = "wasm32")))]
mod poll_races;

#[cfg(all(test, not(target_arch = "wasm32")))]
mod poll_acceptance;
