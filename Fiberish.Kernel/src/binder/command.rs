//! Binder write-command stream decoder (B36b, first slice).
//!
//! Implements the `BinderDeviceInode.ConsumeCommands` loop and command layouts
//! from `Fiberish.Core/VFS/BinderDeviceInode.cs` and `.Objects.cs`. Device
//! command handling is out of scope.

/// Largest accepted write buffer, `MaxCommandBytes` in `BinderDeviceInode.cs`.
const MAX_COMMAND_BYTES: u64 = 1024 * 1024;

/// Linux errno values returned by the command reader.
const EFAULT: i32 = -14;
const EINVAL: i32 = -22;
const EOPNOTSUPP: i32 = -95;

/// `BinderDeviceInode` command opcodes (64-bit protocol v8).
const BC_TRANSACTION: u32 = 0x4040_6300;
const BC_REPLY: u32 = 0x4040_6301;
const BC_FREE_BUFFER: u32 = 0x4008_6303;
const BC_INCREFS: u32 = 0x4004_6304;
const BC_ACQUIRE: u32 = 0x4004_6305;
const BC_RELEASE: u32 = 0x4004_6306;
const BC_DECREFS: u32 = 0x4004_6307;
const BC_INCREFS_DONE: u32 = 0x4010_6308;
const BC_ACQUIRE_DONE: u32 = 0x4010_6309;
const BC_REGISTER_LOOPER: u32 = 0x630b;
const BC_ENTER_LOOPER: u32 = 0x630c;
const BC_EXIT_LOOPER: u32 = 0x630d;
const BC_REQUEST_DEATH_NOTIFICATION: u32 = 0x400c_630e;
const BC_CLEAR_DEATH_NOTIFICATION: u32 = 0x400c_630f;
const BC_DEAD_BINDER_DONE: u32 = 0x4008_6310;
const BC_TRANSACTION_SG: u32 = 0x4048_6311;
const BC_REPLY_SG: u32 = 0x4048_6312;

/// `TransactionSize` and `ScatterGatherSize` from `BinderDeviceInode.cs`.
const TRANSACTION_BODY: usize = 64;
const SCATTER_GATHER_BODY: usize = 72;

/// One decoded write-stream command. Payload layouts match the 64-bit
/// `binder_transaction_data` family in the managed device.
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum BinderCommand {
    /// `BC_TRANSACTION`: one-way or synchronous outgoing transaction.
    Transaction(BinderTransaction),
    /// `BC_REPLY`: reply to the thread's active incoming transaction.
    Reply(BinderTransaction),
    /// `BC_FREE_BUFFER`: guest address of a delivered target buffer.
    FreeBuffer(u64),
    /// `BC_INCREFS`: handle number.
    IncRefs(u32),
    /// `BC_ACQUIRE`: handle number.
    Acquire(u32),
    /// `BC_RELEASE`: handle number.
    Release(u32),
    /// `BC_DECREFS`: handle number.
    DecRefs(u32),
    /// `BC_INCREFS_DONE`: node pointer and cookie acknowledging `IncRefs`.
    IncRefsDone { pointer: u64, cookie: u64 },
    /// `BC_ACQUIRE_DONE`: node pointer and cookie acknowledging `Acquire`.
    AcquireDone { pointer: u64, cookie: u64 },
    /// `BC_REQUEST_DEATH_NOTIFICATION`: handle (0 for the context manager) and
    /// guest cookie.
    RequestDeath { handle: u32, cookie: u64 },
    /// `BC_CLEAR_DEATH_NOTIFICATION`: handle and guest cookie.
    ClearDeath { handle: u32, cookie: u64 },
    /// `BC_DEAD_BINDER_DONE`: guest cookie of a consumed death notification.
    DeadBinderDone(u64),
    /// `BC_REGISTER_LOOPER`.
    RegisterLooper,
    /// `BC_ENTER_LOOPER`.
    EnterLooper,
    /// `BC_EXIT_LOOPER`.
    ExitLooper,
}

/// Payload of `BC_TRANSACTION`/`BC_REPLY` and their scatter-gather variants.
///
/// Offsets follow `SendTransaction` in `BinderDeviceInode.cs`: the low 32 bits
/// of the 8-byte target at 0 (`handle`), `code` at 16, `flags` at 20,
/// `data_size` at 32, `offsets_size` at 40, `data_address` at 48,
/// `offsets_address` at 56, and `buffers_size` at 64 for scatter-gather bodies
/// only. Sender PID/EUID and padding are intentionally not represented.
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub struct BinderTransaction {
    pub handle: u32,
    pub code: u32,
    pub flags: u32,
    pub data_size: u64,
    pub offsets_size: u64,
    pub data_address: u64,
    pub offsets_address: u64,
    /// `None` for the plain 64-byte body; `Some` for the 72-byte
    /// scatter-gather body, including when the buffer size is zero.
    pub buffers_size: Option<u64>,
}

/// Decodes and applies Binder write commands from a guest write buffer.
///
/// Requires `consumed <= write_size <= 1 MiB`; otherwise returns `-EINVAL`
/// before any callback. While `*consumed < write_size` it copies the 4-byte
/// little-endian opcode from relative offset `*consumed`, then the exact
/// nonzero body from `*consumed + 4`, decodes it and calls `apply`. Zero-body
/// looper commands copy only the opcode. Bodies are never prefetched, padded,
/// aligned or read beyond their exact length, and the skipped prefix before
/// `consumed` is never read.
///
/// `copy(offset, dst)` receives an offset relative to the write base and must
/// fill exactly `dst.len()` bytes, returning `false` if the range is
/// inaccessible (`-EFAULT`). This function does not validate guest addresses.
///
/// Returns `-EINVAL` for truncated opcodes (nothing copied) and truncated
/// bodies (opcode copied, body not copied), `-EOPNOTSUPP` for an unknown
/// opcode even with no body, `-EFAULT` when `copy` fails, and `apply`'s error
/// unchanged. `*consumed` advances by opcode plus body length only after
/// `apply` returns `Ok(())`; on failure it stays at the failed command, so
/// resuming with the same `consumed` retries it.
///
/// Guest identity fields and padding are never decoded. Transaction flags,
/// geometry, handle resolution and address validity belong to the caller.
pub fn consume_commands(
    write_size: u64,
    consumed: &mut u64,
    mut copy: impl FnMut(u64, &mut [u8]) -> bool,
    mut apply: impl FnMut(BinderCommand) -> Result<(), i32>,
) -> Result<(), i32> {
    if *consumed > write_size || write_size > MAX_COMMAND_BYTES {
        return Err(EINVAL);
    }
    while *consumed < write_size {
        let remaining = write_size - *consumed;
        if remaining < 4 {
            return Err(EINVAL);
        }
        let mut opcode_bytes = [0u8; 4];
        if !copy(*consumed, &mut opcode_bytes) {
            return Err(EFAULT);
        }
        let opcode = u32::from_le_bytes(opcode_bytes);
        let body_size = body_size(opcode).ok_or(EOPNOTSUPP)?;
        if remaining - 4 < body_size as u64 {
            return Err(EINVAL);
        }
        let mut body = [0u8; SCATTER_GATHER_BODY];
        let body = &mut body[..body_size];
        if body_size != 0 && !copy(*consumed + 4, body) {
            return Err(EFAULT);
        }
        apply(decode(opcode, body)?)?;
        *consumed += 4 + body_size as u64;
    }
    Ok(())
}

fn body_size(opcode: u32) -> Option<usize> {
    Some(match opcode {
        BC_TRANSACTION | BC_REPLY => TRANSACTION_BODY,
        BC_TRANSACTION_SG | BC_REPLY_SG => SCATTER_GATHER_BODY,
        BC_FREE_BUFFER | BC_DEAD_BINDER_DONE => 8,
        BC_INCREFS | BC_ACQUIRE | BC_RELEASE | BC_DECREFS => 4,
        BC_INCREFS_DONE | BC_ACQUIRE_DONE => 16,
        BC_REQUEST_DEATH_NOTIFICATION | BC_CLEAR_DEATH_NOTIFICATION => 12,
        BC_REGISTER_LOOPER | BC_ENTER_LOOPER | BC_EXIT_LOOPER => 0,
        _ => return None,
    })
}

fn decode(opcode: u32, body: &[u8]) -> Result<BinderCommand, i32> {
    Ok(match opcode {
        BC_TRANSACTION => BinderCommand::Transaction(decode_transaction(body, false)?),
        BC_REPLY => BinderCommand::Reply(decode_transaction(body, false)?),
        BC_TRANSACTION_SG => BinderCommand::Transaction(decode_transaction(body, true)?),
        BC_REPLY_SG => BinderCommand::Reply(decode_transaction(body, true)?),
        BC_FREE_BUFFER => BinderCommand::FreeBuffer(read_u64(body, 0)?),
        BC_INCREFS => BinderCommand::IncRefs(read_u32(body, 0)?),
        BC_ACQUIRE => BinderCommand::Acquire(read_u32(body, 0)?),
        BC_RELEASE => BinderCommand::Release(read_u32(body, 0)?),
        BC_DECREFS => BinderCommand::DecRefs(read_u32(body, 0)?),
        BC_INCREFS_DONE => BinderCommand::IncRefsDone {
            pointer: read_u64(body, 0)?,
            cookie: read_u64(body, 8)?,
        },
        BC_ACQUIRE_DONE => BinderCommand::AcquireDone {
            pointer: read_u64(body, 0)?,
            cookie: read_u64(body, 8)?,
        },
        BC_REQUEST_DEATH_NOTIFICATION => BinderCommand::RequestDeath {
            handle: read_u32(body, 0)?,
            cookie: read_u64(body, 4)?,
        },
        BC_CLEAR_DEATH_NOTIFICATION => BinderCommand::ClearDeath {
            handle: read_u32(body, 0)?,
            cookie: read_u64(body, 4)?,
        },
        BC_DEAD_BINDER_DONE => BinderCommand::DeadBinderDone(read_u64(body, 0)?),
        BC_REGISTER_LOOPER => BinderCommand::RegisterLooper,
        BC_ENTER_LOOPER => BinderCommand::EnterLooper,
        BC_EXIT_LOOPER => BinderCommand::ExitLooper,
        _ => return Err(EOPNOTSUPP),
    })
}

fn decode_transaction(body: &[u8], scatter_gather: bool) -> Result<BinderTransaction, i32> {
    Ok(BinderTransaction {
        handle: read_u32(body, 0)?,
        code: read_u32(body, 16)?,
        flags: read_u32(body, 20)?,
        data_size: read_u64(body, 32)?,
        offsets_size: read_u64(body, 40)?,
        data_address: read_u64(body, 48)?,
        offsets_address: read_u64(body, 56)?,
        buffers_size: if scatter_gather {
            Some(read_u64(body, 64)?)
        } else {
            None
        },
    })
}

fn read_u32(body: &[u8], offset: usize) -> Result<u32, i32> {
    let bytes: [u8; 4] = body
        .get(offset..offset + 4)
        .and_then(|slice| slice.try_into().ok())
        .ok_or(EINVAL)?;
    Ok(u32::from_le_bytes(bytes))
}

fn read_u64(body: &[u8], offset: usize) -> Result<u64, i32> {
    let bytes: [u8; 8] = body
        .get(offset..offset + 8)
        .and_then(|slice| slice.try_into().ok())
        .ok_or(EINVAL)?;
    Ok(u64::from_le_bytes(bytes))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::cell::RefCell;

    #[test]
    fn no_prefetch_sees_apply_mutation_of_next_command() {
        let mut stream = Vec::new();
        stream.extend_from_slice(&BC_ENTER_LOOPER.to_le_bytes());
        stream.extend_from_slice(&BC_ACQUIRE.to_le_bytes());
        stream.extend_from_slice(&1u32.to_le_bytes());
        let source = RefCell::new(stream);
        let mut consumed = 0;
        let mut seen = Vec::new();
        let result = consume_commands(
            12,
            &mut consumed,
            |offset, dst| {
                let source = source.borrow();
                let start = offset as usize;
                dst.copy_from_slice(&source[start..start + dst.len()]);
                true
            },
            |command| {
                seen.push(command);
                if command == BinderCommand::EnterLooper {
                    source.borrow_mut()[8..12].copy_from_slice(&7u32.to_le_bytes());
                }
                Ok(())
            },
        );
        assert_eq!(result, Ok(()));
        assert_eq!(consumed, 12);
        assert_eq!(
            seen,
            [BinderCommand::EnterLooper, BinderCommand::Acquire(7)]
        );
    }

    #[test]
    fn failed_partial_body_copy_does_not_apply_or_advance() {
        let mut stream = Vec::new();
        stream.extend_from_slice(&BC_ACQUIRE.to_le_bytes());
        stream.extend_from_slice(&9u32.to_le_bytes());
        let mut consumed = 0;
        let mut calls = 0;
        let mut applied = 0;
        let result = consume_commands(
            8,
            &mut consumed,
            |offset, dst| {
                calls += 1;
                if calls == 1 {
                    let start = offset as usize;
                    dst.copy_from_slice(&stream[start..start + dst.len()]);
                    true
                } else {
                    dst[0] = 0xff;
                    false
                }
            },
            |_| {
                applied += 1;
                Ok(())
            },
        );
        assert_eq!(result, Err(-14));
        assert_eq!(consumed, 0);
        assert_eq!(calls, 2);
        assert_eq!(applied, 0);
    }
}
