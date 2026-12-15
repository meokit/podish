//! B34f-h public acceptance for controlled synchronous Binder priority donation.
use crate::binder::{
    BinderCommand, BinderDevice, BinderError, BinderTransaction, CallDelivery, CallEvent, CallId,
    ConnectionHandle, ThreadHandle, ThreadIdentity,
};
use crate::resident::{
    DispatchBinder, DispatchGroup, DispatchSession, DispatchTask, Disposition, ReadySpec, RunTicket,
};
use std::sync::atomic::AtomicI64;
use std::sync::Arc;

const NOW: i64 = 0;
const PLAIN: BinderTransaction = BinderTransaction {
    handle: 0,
    code: 0,
    flags: 0,
    data_size: 0,
    offsets_size: 0,
    data_address: 0,
    offsets_address: 0,
    buffers_size: None,
};

fn txn(handle: u32, code: u32) -> BinderTransaction {
    BinderTransaction {
        handle,
        code,
        ..PLAIN
    }
}

fn setup(minor: u32) -> (DispatchSession, DispatchBinder) {
    let session = DispatchSession::default();
    let clock = Arc::new(AtomicI64::new(NOW));
    let binder = session.create_binder(minor, clock).unwrap();
    (session, binder)
}

fn open(device: &BinderDevice, group: &DispatchGroup) -> ConnectionHandle {
    device.open_connection(group.binder_identity()).unwrap()
}

fn manager(device: &BinderDevice, group: &DispatchGroup, connection: ConnectionHandle) {
    device
        .register_context_manager(connection, group.binder_identity(), 42)
        .unwrap();
}

fn task(group: &DispatchGroup, tid: i32, rank: i32, lane: u32) -> DispatchTask {
    let spec = ReadySpec {
        allowed: 1 << lane,
        rank,
        since: NOW,
        order: tid as i64,
    };
    group.admit(tid, tid as u64, spec).unwrap()
}

fn bind(
    device: &BinderDevice,
    group: &DispatchGroup,
    connection: ConnectionHandle,
    run: RunTicket,
) -> ThreadHandle {
    let identity = ThreadIdentity::new(run.tid(), run.epoch(), group.binder_identity()).unwrap();
    device.bind_thread(connection, identity).unwrap()
}

fn once(session: &DispatchSession, lane: u32, mut execute: impl FnMut(RunTicket) -> Disposition) {
    let mut called = 0u32;
    let ran = session.run_ready(
        lane,
        1,
        || NOW,
        |run| {
            assert_eq!(run.lane(), lane);
            called += 1;
            execute(run)
        },
    );
    assert_eq!(ran, 1);
    assert_eq!(called, 1);
}

fn hint(binder: &DispatchBinder, run: RunTicket, thread: ThreadHandle) {
    assert_eq!(binder.take_call_wake(run), Some(thread));
    assert_eq!(binder.take_call_wake(run), None);
}

fn reply(device: &BinderDevice, thread: ThreadHandle, code: u32) {
    device
        .apply_command(thread, BinderCommand::Reply(txn(0, code)))
        .unwrap();
}

fn take_delivery(
    binder: &DispatchBinder,
    run: RunTicket,
    thread: ThreadHandle,
) -> Option<CallDelivery> {
    binder.take_call_delivery(run, thread, false).unwrap()
}

fn take_event(binder: &DispatchBinder, run: RunTicket, thread: ThreadHandle, event: CallEvent) {
    let got = take_delivery(binder, run, thread).map(|d| d.event);
    assert_eq!(got, Some(event));
}

fn take_transaction(
    binder: &DispatchBinder,
    run: RunTicket,
    thread: ThreadHandle,
) -> (CallId, ThreadHandle, u32) {
    let delivery = take_delivery(binder, run, thread).expect("transaction");
    match delivery.event {
        CallEvent::Transaction { call, sender, code } => (call, sender, code),
        other => panic!("expected transaction: {other:?}"),
    }
}

fn take_reply(binder: &DispatchBinder, run: RunTicket, thread: ThreadHandle) -> (CallId, u32) {
    let delivery = take_delivery(binder, run, thread).expect("reply");
    match delivery.event {
        CallEvent::Reply { call, code } => (call, code),
        other => panic!("expected reply: {other:?}"),
    }
}

#[test]
fn controlled_sync_call_boost_withdraws_on_reply_pop() {
    let (session, binder) = setup(0x3f);
    let device = binder.device();
    let ga = session.create_group(100).unwrap();
    let gb = session.create_group(200).unwrap();
    let (ac, bc) = (open(device, &ga), open(device, &gb));
    manager(device, &gb, bc);
    let (task_a, task_b) = (task(&ga, 1, 200, 0), task(&gb, 2, 10, 1));
    let (mut at, mut bt, mut outer) = (None, None, None);
    once(&session, 0, |run| {
        let thread = bind(device, &ga, ac, run);
        at = Some(thread);
        assert_eq!(binder.send_call(run, thread, txn(0, 0x101)), Ok(()));
        assert_eq!(task_a.effective_rank(), Some(200));
        assert_eq!(task_b.effective_rank(), Some(10));
        take_event(&binder, run, thread, CallEvent::TransactionComplete);
        assert_eq!(task_b.effective_rank(), Some(10));
        assert_eq!(binder.wait_call(run, thread), Ok(false));
        Disposition::Requeue
    });
    let ran = session.run_ready(0, 1, || NOW, |_| panic!("parked caller ran"));
    assert_eq!(ran, 0);
    once(&session, 1, |run| {
        assert_eq!(run.tid(), 2);
        let thread = bind(device, &gb, bc, run);
        bt = Some(thread);
        device.enter_looper(thread).unwrap();
        let (call, sender, code) = take_transaction(&binder, run, thread);
        assert_eq!(call.device(), device.id());
        assert_eq!((sender, code), (at.unwrap(), 0x101));
        outer = Some(call);
        assert_eq!(task_b.effective_rank(), Some(200));
        Disposition::Requeue
    });
    let task_medium = task(&gb, 3, 50, 1);
    once(&session, 1, |run| {
        assert_eq!(run.tid(), 2);
        let thread = bt.unwrap();
        assert_eq!(task_medium.effective_rank(), Some(50));
        let mut bad = PLAIN;
        bad.flags = 1;
        bad.code = 0x999;
        assert_eq!(
            device.apply_command(thread, BinderCommand::Reply(bad)),
            Err(BinderError::Unsupported)
        );
        assert_eq!(task_b.effective_rank(), Some(200));
        reply(device, thread, 0x202);
        assert_eq!(task_b.effective_rank(), Some(10));
        take_event(&binder, run, thread, CallEvent::TransactionComplete);
        assert_eq!(take_delivery(&binder, run, thread), None);
        Disposition::Requeue
    });
    once(&session, 1, |run| {
        assert_eq!(run.tid(), 3);
        Disposition::Exit
    });
    once(&session, 0, |run| {
        let thread = at.unwrap();
        hint(&binder, run, thread);
        assert_eq!(take_reply(&binder, run, thread), (outer.unwrap(), 0x202));
        assert_eq!(take_delivery(&binder, run, thread), None);
        Disposition::Exit
    });
    once(&session, 1, |run| {
        assert_eq!(run.tid(), 2);
        assert_eq!(take_delivery(&binder, run, bt.unwrap()), None);
        Disposition::Exit
    });
    let ran = session.run_ready(1, 1, || NOW, |_| panic!("unexpected lane 1 work"));
    assert_eq!(ran, 0);
}

#[test]
fn transitive_chain_boosts_descendant_until_each_reply_pop() {
    let (session, binder) = setup(0x3f);
    let device = binder.device();
    let ga = session.create_group(100).unwrap();
    let gb = session.create_group(200).unwrap();
    let gc = session.create_group(300).unwrap();
    let (ac, bc, cc) = (open(device, &ga), open(device, &gb), open(device, &gc));
    manager(device, &gb, bc);
    let node = device.export_node(cc, 0xC000, 0xC055, 0).unwrap();
    let to_c = device.acquire_handle(bc, node, true).unwrap();
    let task_a = task(&ga, 1, 200, 0);
    let task_b = task(&gb, 2, 10, 1);
    let task_c = task(&gc, 3, 5, 2);
    let (mut at, mut bt) = (None, None);
    let (mut outer, mut inner) = (None, None);
    once(&session, 0, |run| {
        let thread = bind(device, &ga, ac, run);
        at = Some(thread);
        assert_eq!(binder.send_call(run, thread, txn(0, 0x11)), Ok(()));
        take_event(&binder, run, thread, CallEvent::TransactionComplete);
        assert_eq!(binder.wait_call(run, thread), Ok(false));
        Disposition::Requeue
    });
    once(&session, 1, |run| {
        let thread = bind(device, &gb, bc, run);
        bt = Some(thread);
        device.enter_looper(thread).unwrap();
        let (call, sender, code) = take_transaction(&binder, run, thread);
        assert_eq!(call.device(), device.id());
        assert_eq!((sender, code), (at.unwrap(), 0x11));
        outer = Some(call);
        assert_eq!(task_a.effective_rank(), Some(200));
        assert_eq!(task_b.effective_rank(), Some(200));
        assert_eq!(binder.send_call(run, thread, txn(to_c, 0x22)), Ok(()));
        take_event(&binder, run, thread, CallEvent::TransactionComplete);
        assert_eq!(task_c.effective_rank(), Some(5));
        assert_eq!(binder.wait_call(run, thread), Ok(false));
        Disposition::Requeue
    });
    once(&session, 2, |run| {
        let thread = bind(device, &gc, cc, run);
        device.enter_looper(thread).unwrap();
        let (call, sender, code) = take_transaction(&binder, run, thread);
        assert_eq!(call.device(), device.id());
        assert_eq!((sender, code), (bt.unwrap(), 0x22));
        assert_ne!(Some(call), outer);
        inner = Some(call);
        assert_eq!(task_a.effective_rank(), Some(200));
        assert_eq!(task_b.effective_rank(), Some(200));
        assert_eq!(task_c.effective_rank(), Some(200));
        reply(device, thread, 0x33);
        assert_eq!(task_b.effective_rank(), Some(200));
        assert_eq!(task_c.effective_rank(), Some(5));
        take_event(&binder, run, thread, CallEvent::TransactionComplete);
        Disposition::Exit
    });
    once(&session, 1, |run| {
        let thread = bt.unwrap();
        hint(&binder, run, thread);
        assert_eq!(take_reply(&binder, run, thread), (inner.unwrap(), 0x33));
        reply(device, thread, 0x44);
        assert_eq!(task_b.effective_rank(), Some(10));
        take_event(&binder, run, thread, CallEvent::TransactionComplete);
        Disposition::Exit
    });
    once(&session, 0, |run| {
        let thread = at.unwrap();
        hint(&binder, run, thread);
        assert_eq!(take_reply(&binder, run, thread), (outer.unwrap(), 0x44));
        assert_eq!(take_delivery(&binder, run, thread), None);
        Disposition::Exit
    });
}

#[test]
fn nested_callback_donates_and_withdraws_without_disturbing_manual_edge() {
    let (session, binder) = setup(0x3f);
    let device = binder.device();
    let ga = session.create_group(100).unwrap();
    let gb = session.create_group(200).unwrap();
    let (ac, bc) = (open(device, &ga), open(device, &gb));
    manager(device, &gb, bc);
    let node = device.export_node(ac, 0xA000, 0xA055, 0).unwrap();
    let callback = device.acquire_handle(bc, node, true).unwrap();
    let (task_a, task_b) = (task(&ga, 1, 200, 0), task(&gb, 2, 10, 1));
    let donor = task(&ga, 4, 260, 3);
    let mut manual = None;
    let (mut at, mut bt) = (None, None);
    let (mut outer, mut inner) = (None, None);
    once(&session, 0, |run| {
        let thread = bind(device, &ga, ac, run);
        at = Some(thread);
        assert_eq!(binder.send_call(run, thread, txn(0, 0x11)), Ok(()));
        take_event(&binder, run, thread, CallEvent::TransactionComplete);
        assert_eq!(task_b.effective_rank(), Some(10));
        assert_eq!(binder.wait_call(run, thread), Ok(false));
        Disposition::Requeue
    });
    once(&session, 1, |run| {
        let thread = bind(device, &gb, bc, run);
        bt = Some(thread);
        device.enter_looper(thread).unwrap();
        let (call, sender, code) = take_transaction(&binder, run, thread);
        assert_eq!(call.device(), device.id());
        assert_eq!((sender, code), (at.unwrap(), 0x11));
        outer = Some(call);
        assert_eq!(task_a.effective_rank(), Some(200));
        assert_eq!(task_b.effective_rank(), Some(200));
        manual = Some(donor.donate_priority_to(&task_b).unwrap());
        assert_eq!(task_b.effective_rank(), Some(260));
        assert_eq!(binder.send_call(run, thread, txn(callback, 0x22)), Ok(()));
        take_event(&binder, run, thread, CallEvent::TransactionComplete);
        assert_eq!(binder.wait_call(run, thread), Ok(false));
        Disposition::Requeue
    });
    once(&session, 0, |run| {
        let thread = at.unwrap();
        hint(&binder, run, thread);
        assert_eq!(task_a.effective_rank(), Some(200));
        let (call, sender, code) = take_transaction(&binder, run, thread);
        assert_eq!(call.device(), device.id());
        assert_eq!((sender, code), (bt.unwrap(), 0x22));
        assert_ne!(Some(call), outer);
        inner = Some(call);
        assert_eq!(task_a.effective_rank(), Some(260));
        reply(device, thread, 0x33);
        assert_eq!(task_a.effective_rank(), Some(200));
        assert_eq!(task_b.effective_rank(), Some(260));
        take_event(&binder, run, thread, CallEvent::TransactionComplete);
        assert_eq!(binder.wait_call(run, thread), Ok(false));
        Disposition::Requeue
    });
    once(&session, 1, |run| {
        let thread = bt.unwrap();
        hint(&binder, run, thread);
        assert_eq!(take_reply(&binder, run, thread), (inner.unwrap(), 0x33));
        reply(device, thread, 0x44);
        assert_eq!(task_b.effective_rank(), Some(260));
        drop(manual.take());
        assert_eq!(task_b.effective_rank(), Some(10));
        take_event(&binder, run, thread, CallEvent::TransactionComplete);
        Disposition::Exit
    });
    once(&session, 0, |run| {
        let thread = at.unwrap();
        hint(&binder, run, thread);
        assert_eq!(take_reply(&binder, run, thread), (outer.unwrap(), 0x44));
        assert_eq!(take_delivery(&binder, run, thread), None);
        Disposition::Exit
    });
}

#[test]
fn raw_send_or_raw_take_with_matching_identities_never_donates() {
    for raw_take in [false, true] {
        let (session, binder) = setup(0x3f);
        let device = binder.device();
        let ga = session.create_group(100).unwrap();
        let gb = session.create_group(200).unwrap();
        let (ac, bc) = (open(device, &ga), open(device, &gb));
        manager(device, &gb, bc);
        let (task_a, task_b) = (task(&ga, 1, 200, 0), task(&gb, 2, 10, 1));
        let (mut at, mut bt, mut call) = (None, None, None);
        once(&session, 0, |run| {
            let thread = bind(device, &ga, ac, run);
            at = Some(thread);
            if raw_take {
                assert_eq!(binder.send_call(run, thread, txn(0, 0x101)), Ok(()));
                take_event(&binder, run, thread, CallEvent::TransactionComplete);
            } else {
                device
                    .apply_command(thread, BinderCommand::Transaction(txn(0, 0x101)))
                    .unwrap();
                let event = device.take_call_event(thread).unwrap();
                assert_eq!(event, Some(CallEvent::TransactionComplete));
            }
            assert_eq!(binder.wait_call(run, thread), Ok(false));
            Disposition::Requeue
        });
        once(&session, 1, |run| {
            let thread = bind(device, &gb, bc, run);
            bt = Some(thread);
            device.enter_looper(thread).unwrap();
            let (event, sender, code) = if raw_take {
                let delivery = device.take_call_delivery(thread, false).unwrap().unwrap();
                match delivery.event {
                    CallEvent::Transaction { call, sender, code } => (call, sender, code),
                    other => panic!("expected raw transaction: {other:?}"),
                }
            } else {
                take_transaction(&binder, run, thread)
            };
            assert_eq!(event.device(), device.id());
            assert_eq!((sender, code), (at.unwrap(), 0x101));
            call = Some(event);
            assert_eq!(task_a.effective_rank(), Some(200));
            assert_eq!(task_b.effective_rank(), Some(10));
            Disposition::Requeue
        });
        task(&gb, 3, 50, 1);
        once(&session, 1, |run| {
            assert_eq!(run.tid(), 3);
            Disposition::Park
        });
        once(&session, 1, |run| {
            let thread = bt.unwrap();
            reply(device, thread, 0x202);
            take_event(&binder, run, thread, CallEvent::TransactionComplete);
            Disposition::Exit
        });
        once(&session, 0, |run| {
            let thread = at.unwrap();
            hint(&binder, run, thread);
            assert_eq!(take_reply(&binder, run, thread), (call.unwrap(), 0x202));
            Disposition::Exit
        });
    }
}

#[test]
fn typed_one_way_delivery_never_donates() {
    let (session, binder) = setup(0x3f);
    let device = binder.device();
    let ga = session.create_group(100).unwrap();
    let gb = session.create_group(200).unwrap();
    let (ac, bc) = (open(device, &ga), open(device, &gb));
    device.bind_arena(bc, 4096).unwrap();
    let node = device.export_node(bc, 0xB000, 0xB055, 0).unwrap();
    let handle = device.acquire_handle(ac, node, true).unwrap();
    let (task_a, task_b) = (task(&ga, 1, 200, 0), task(&gb, 2, 10, 1));
    once(&session, 0, |run| {
        let thread = bind(device, &ga, ac, run);
        device
            .send_one_way(thread, handle, 0x55, b"oneway")
            .unwrap();
        let event = device.take_call_event(thread).unwrap();
        assert_eq!(event, Some(CallEvent::TransactionComplete));
        Disposition::Park
    });
    once(&session, 1, |run| {
        let thread = bind(device, &gb, bc, run);
        device.enter_looper(thread).unwrap();
        let delivery = take_delivery(&binder, run, thread).unwrap();
        match delivery.event {
            CallEvent::OneWay {
                buffer, code, size, ..
            } => {
                assert_eq!((code, size), (0x55, 6));
                assert_eq!(task_a.effective_rank(), Some(200));
                assert_eq!(task_b.effective_rank(), Some(10));
                device.free_buffer(thread, buffer).unwrap();
            }
            other => panic!("expected one-way: {other:?}"),
        }
        Disposition::Exit
    });
}
