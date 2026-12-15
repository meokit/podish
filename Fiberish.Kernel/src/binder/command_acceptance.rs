//! B36b write-command acceptance over the public `crate::binder` API.

use crate::binder::BinderCommand::{
    Acquire, AcquireDone, ClearDeath, DeadBinderDone, DecRefs, EnterLooper, ExitLooper, FreeBuffer,
    IncRefs, IncRefsDone, RegisterLooper, Release, Reply, RequestDeath, Transaction,
};
use crate::binder::{consume_commands, BinderCommand, BinderTransaction};

type Reads = Vec<(u64, usize)>;
type ReadLog = [(u64, usize)];
type Outcome = (Result<(), i32>, u64, Vec<BinderCommand>, Reads);

fn assert_traits<T: Copy + std::fmt::Debug + PartialEq + Eq>() {}
const _: fn() = assert_traits::<(BinderCommand, BinderTransaction)>;

const EFAULT: i32 = -14;
const EINVAL: i32 = -22;
const EOPNOTSUPP: i32 = -95;

const BC_TRANSACTION: u32 = 0x4040_6300;
const BC_REPLY: u32 = 0x4040_6301;
const BC_FREE_BUFFER: u32 = 0x4008_6303;
const BC_INCREFS: u32 = 0x4004_6304;
const BC_ACQUIRE: u32 = 0x4004_6305;
const BC_RELEASE: u32 = 0x4004_6306;
const BC_DECREFS: u32 = 0x4004_6307;
const BC_INCREFS_DONE: u32 = 0x4010_6308;
const BC_ACQUIRE_DONE: u32 = 0x4010_6309;
const BC_REQUEST_DEATH_NOTIFICATION: u32 = 0x400c_630e;
const BC_CLEAR_DEATH_NOTIFICATION: u32 = 0x400c_630f;
const BC_DEAD_BINDER_DONE: u32 = 0x4008_6310;
const BC_REGISTER_LOOPER: u32 = 0x0000_630b;
const BC_ENTER_LOOPER: u32 = 0x0000_630c;
const BC_EXIT_LOOPER: u32 = 0x0000_630d;
const BC_TRANSACTION_SG: u32 = 0x4048_6311;
const BC_REPLY_SG: u32 = 0x4048_6312;

fn u32_body(value: u32) -> Vec<u8> {
    value.to_le_bytes().to_vec()
}
fn u64_body(value: u64) -> Vec<u8> {
    value.to_le_bytes().to_vec()
}
fn done_body(pointer: u64, cookie: u64) -> Vec<u8> {
    let mut body = pointer.to_le_bytes().to_vec();
    body.extend_from_slice(&cookie.to_le_bytes());
    body
}
fn death_body(handle: u32, cookie: u64) -> Vec<u8> {
    let mut body = handle.to_le_bytes().to_vec();
    body.extend_from_slice(&cookie.to_le_bytes());
    body
}
fn tx(h: u32, c: u32, f: u32, d: [u64; 4], b: Option<u64>) -> BinderTransaction {
    BinderTransaction {
        handle: h,
        code: c,
        flags: f,
        data_size: d[0],
        offsets_size: d[1],
        data_address: d[2],
        offsets_address: d[3],
        buffers_size: b,
    }
}

fn tx_body(tx: BinderTransaction) -> Vec<u8> {
    let mut body = Vec::with_capacity(72);
    body.extend_from_slice(&tx.handle.to_le_bytes());
    body.extend_from_slice(&[0xA5; 4]); // Ignored target high half.
    body.extend_from_slice(&0x1122_3344_5566_7788u64.to_le_bytes()); // Ignored cookie.
    body.extend_from_slice(&tx.code.to_le_bytes());
    body.extend_from_slice(&tx.flags.to_le_bytes());
    body.extend_from_slice(&[0x77; 8]); // Ignored sender pid/euid.
    body.extend_from_slice(&tx.data_size.to_le_bytes());
    body.extend_from_slice(&tx.offsets_size.to_le_bytes());
    body.extend_from_slice(&tx.data_address.to_le_bytes());
    body.extend_from_slice(&tx.offsets_address.to_le_bytes());
    if let Some(buffers_size) = tx.buffers_size {
        body.extend_from_slice(&buffers_size.to_le_bytes());
    }
    body
}
fn wire(prefix: &[u8], commands: &[(u32, &[u8])]) -> (Vec<u8>, Reads) {
    let mut bytes = prefix.to_vec();
    let mut reads = Vec::new();
    for &(code, body) in commands {
        let offset = bytes.len() as u64;
        bytes.extend_from_slice(&code.to_le_bytes());
        reads.push((offset, 4));
        if !body.is_empty() {
            let start = bytes.len() as u64;
            bytes.extend_from_slice(body);
            reads.push((start, body.len()));
        }
    }
    (bytes, reads)
}

fn slice(bytes: &[u8], offset: u64, len: usize) -> Option<&[u8]> {
    let start = usize::try_from(offset).ok()?;
    bytes.get(start..start.checked_add(len)?)
}

fn drive(
    bytes: &[u8],
    size: u64,
    start: u64,
    fail_at: Option<usize>,
    mut apply: impl FnMut(BinderCommand) -> Result<(), i32>,
) -> Outcome {
    let mut consumed = start;
    let mut commands = Vec::new();
    let mut reads = Vec::new();
    let result = consume_commands(
        size,
        &mut consumed,
        |offset, dst| {
            let call = reads.len();
            reads.push((offset, dst.len()));
            if fail_at != Some(call) {
                if let Some(src) = slice(bytes, offset, dst.len()) {
                    dst.copy_from_slice(src);
                    return true;
                }
            }
            false
        },
        |command| {
            commands.push(command);
            apply(command)
        },
    );
    (result, consumed, commands, reads)
}

fn check(o: &Outcome, rc: (Result<(), i32>, u64), e: &[BinderCommand], r: &ReadLog) {
    assert_eq!((o.0, o.1), rc);
    assert_eq!(o.2.as_slice(), e);
    assert_eq!(o.3.as_slice(), r);
}

fn expect(b: &[u8], s: u64, e: &[BinderCommand], r: &ReadLog) {
    let n = b.len() as u64;
    let out = drive(b, n, s, None, |_| Ok(()));
    check(&out, (Ok(()), n), e, r);
}

fn fail(b: &[u8], n: u64, s: u64, err: i32, c: u64, e: &[BinderCommand], r: &ReadLog) {
    let out = drive(b, n, s, None, |_| Ok(()));
    check(&out, (Err(err), c), e, r);
}

#[test]
fn all_opcodes_decode_in_order_with_exact_reads_and_body_sizes() {
    let plain = tx(7, 0x1357_9BDF, 0x11, [0x11, 0x22, 0x33, 0x44], None);
    let reply = tx(8, 0x2468_ACE0, 0x22, [0x55, 0x66, 0x77, 0x88], None);
    let sg = tx(9, 0xABCD_EF01, 0x33, [0x99, 0xAA, 0xBB, 0xCC], Some(0xDDD));
    let sg_reply = tx(10, 0x10FE_DCBA, 0x44, [0xEE, 0xFF, 0x123, 0x456], Some(0));
    let (handle, cookie) = (0xA1B2_C3D4, 0xFEDC_BA98_7654_3210);
    let body = death_body(handle, cookie);
    let req_cmd = RequestDeath { handle, cookie };
    let clr_cmd = ClearDeath { handle, cookie };
    let (pointer, cookie) = (11, 22);
    let refs_done = IncRefsDone { pointer, cookie };
    let (pointer, cookie) = (33, 44);
    let acq_done = AcquireDone { pointer, cookie };
    let max = u64::MAX;
    let cases = [
        (BC_TRANSACTION, tx_body(plain), Transaction(plain)),
        (BC_REPLY, tx_body(reply), Reply(reply)),
        (BC_FREE_BUFFER, u64_body(0x1111), FreeBuffer(0x1111)),
        (BC_INCREFS, u32_body(0x1111), IncRefs(0x1111)),
        (BC_ACQUIRE, u32_body(0x2222), Acquire(0x2222)),
        (BC_RELEASE, u32_body(0x3333), Release(0x3333)),
        (BC_DECREFS, u32_body(0x4444), DecRefs(0x4444)),
        (BC_INCREFS_DONE, done_body(11, 22), refs_done),
        (BC_ACQUIRE_DONE, done_body(33, 44), acq_done),
        (BC_DEAD_BINDER_DONE, u64_body(max), DeadBinderDone(max)),
        (BC_REGISTER_LOOPER, vec![], RegisterLooper),
        (BC_ENTER_LOOPER, vec![], EnterLooper),
        (BC_EXIT_LOOPER, vec![], ExitLooper),
        (BC_TRANSACTION_SG, tx_body(sg), Transaction(sg)),
        (BC_REPLY_SG, tx_body(sg_reply), Reply(sg_reply)),
        (BC_REQUEST_DEATH_NOTIFICATION, body.clone(), req_cmd),
        (BC_CLEAR_DEATH_NOTIFICATION, body, clr_cmd),
    ];
    let specs: Vec<(u32, &[u8])> = cases.iter().map(|(c, b, _)| (*c, &b[..])).collect();
    let (bytes, reads) = wire(&[], &specs);
    let expected: Vec<_> = cases.into_iter().map(|(_, _, c)| c).collect();
    expect(&bytes, 0, &expected, &reads);
}

#[test]
fn transaction_fields_ignore_sentinels_validate_nothing_and_distinguish_sg() {
    let data = [u64::MAX, 3, 0, 0xFEDC_BA98_7654_3210];
    let fields = tx(0xA1B2_C3D4, 0xFFFF_FFFE, 0xFFFF_FFFF, data, None);
    let body = tx_body(fields);
    let mut altered = body.clone();
    altered[4..8].fill(0x11);
    altered[8..16].fill(0x22);
    altered[24..32].fill(0x33);
    let plain = tx(1, 2, 3, [4, 5, 6, 7], None);
    let sg_zero = tx(8, 9, 10, [11, 12, 13, 14], Some(0));
    let (bytes, reads) = wire(
        &[],
        &[
            (BC_TRANSACTION, &body),
            (BC_TRANSACTION, &altered),
            (BC_TRANSACTION, &tx_body(plain)),
            (BC_REGISTER_LOOPER, &[]),
            (BC_TRANSACTION_SG, &tx_body(sg_zero)),
        ],
    );
    let expected = [
        Transaction(fields),
        Transaction(fields),
        Transaction(plain),
        RegisterLooper,
        Transaction(sg_zero),
    ];
    expect(&bytes, 0, &expected, &reads);
}

#[test]
fn truncated_and_unknown_commands_fail_before_copying_missing_parts() {
    fail(&[1, 2, 3], 3, 0, EINVAL, 0, &[], &[]);
    let (mut bytes, reads) = wire(&[], &[(BC_REQUEST_DEATH_NOTIFICATION, &death_body(1, 2))]);
    bytes.pop();
    let truncated_size = bytes.len() as u64;
    bytes.extend_from_slice(&BC_REGISTER_LOOPER.to_le_bytes());
    fail(&bytes, truncated_size, 0, EINVAL, 0, &[], &reads[..1]);
    let (mut bytes, reads) = wire(&[], &[(BC_INCREFS, &u32_body(0x1111))]);
    bytes.extend_from_slice(&[0x0b, 0x63, 0x00]);
    fail(&bytes, 11, 0, EINVAL, 8, &[IncRefs(0x1111)], &reads);
    let unknown = 0x4040_6302u32.to_le_bytes();
    fail(&unknown, 4, 0, EOPNOTSUPP, 0, &[], &[(0, 4)]);
    let (tail, _) = wire(&unknown, &[(BC_INCREFS, &u32_body(1))]);
    fail(&tail, 12, 0, EOPNOTSUPP, 0, &[], &[(0, 4)]);
}

#[test]
fn copy_failure_and_apply_error_stop_reads_and_retry_from_cursor() {
    let (inc, free) = (0x1111_2222u32, 0x3333_4444_5555_6666u64);
    let (bytes, reads) = wire(
        &[],
        &[
            (BC_INCREFS, &u32_body(inc)),
            (BC_FREE_BUFFER, &u64_body(free)),
            (BC_REGISTER_LOOPER, &[]),
        ],
    );
    let expected = [IncRefs(inc), FreeBuffer(free), RegisterLooper];
    let size = bytes.len() as u64;
    let outcomes = [
        (0u64, 0usize, 1usize, 0usize),
        (0, 0, 2, 0),
        (8, 1, 3, 2),
        (8, 1, 4, 2),
        (20, 2, 5, 4),
    ];
    for (fail_at, (start, applied, read_count, retry_read)) in outcomes.into_iter().enumerate() {
        let out = drive(&bytes, size, 0, Some(fail_at), |_| Ok(()));
        check(
            &out,
            (Err(EFAULT), start),
            &expected[..applied],
            &reads[..read_count],
        );
        let retry = drive(&bytes, size, out.1, None, |_| Ok(()));
        check(
            &retry,
            (Ok(()), size),
            &expected[applied..],
            &reads[retry_read..],
        );
    }
    let apply_error = -123_456;
    let out = drive(&bytes, size, 0, None, |command| match command {
        FreeBuffer(_) => Err(apply_error),
        _ => Ok(()),
    });
    check(&out, (Err(apply_error), 8), &expected[..2], &reads[..4]);
    let out = drive(&bytes, size, out.1, None, |_| Ok(()));
    check(&out, (Ok(()), size), &expected[1..], &reads[2..]);
}

#[test]
fn nonzero_unaligned_consumed_skips_prefix_and_never_reads_padding() {
    let (handle, cookie) = (0x1234_5678, 0xFEDC_BA98_7654_3210);
    let death = death_body(handle, cookie);
    let (bytes, reads) = wire(
        &[0xFF; 3],
        &[
            (BC_INCREFS, &u32_body(0x0BAD_F00D)),
            (BC_REQUEST_DEATH_NOTIFICATION, &death),
            (BC_REGISTER_LOOPER, &[]),
        ],
    );
    let expected = [
        IncRefs(0x0BAD_F00D),
        RequestDeath { handle, cookie },
        RegisterLooper,
    ];
    expect(&bytes, 3, &expected, &reads);
}

#[test]
fn size_and_limit_guards_reject_before_copy_including_u64_max() {
    const LIMIT: u64 = 1024 * 1024;
    for (start, size) in [
        (0u64, LIMIT + 1),
        (0, u64::MAX),
        (u64::MAX, u64::MAX),
        (11, 10),
        (u64::MAX, 0),
    ] {
        fail(&[0xFFu8; 64], size, start, EINVAL, start, &[], &[]);
    }
    expect(&[], 0, &[], &[]);
    let mut bytes = vec![0u8; LIMIT as usize];
    bytes[LIMIT as usize - 4..].copy_from_slice(&BC_ENTER_LOOPER.to_le_bytes());
    expect(&bytes, LIMIT - 4, &[EnterLooper], &[(LIMIT - 4, 4)]);
}
