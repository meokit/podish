//! A Native session has exactly one owner. The connection, statements and
//! transaction guards never leave that thread. Both synchronous calls and
//! asynchronous batches share its FIFO, including reads following an edit.
use super::{input, open_connection, wire, Reply};
use std::sync::atomic::{AtomicI32, Ordering};
use std::sync::mpsc::{sync_channel, SyncSender};
use std::sync::Arc;
use std::thread::{self, JoinHandle};

const DEPTH: usize = 32;
const STOPPED: &str = "SilkFS storage executor stopped";
const QUEUED: i32 = 1;
const RUNNING: i32 = 2;
const CANCELLED: i32 = -4;
const IO_ERROR: i32 = -5;

pub struct Ticket(AtomicI32);

enum Command {
    Call {
        op: i32,
        arg: i64,
        data: Vec<u8>,
        reply: SyncSender<Result<Reply, String>>,
    },
    Apply {
        data: Vec<u8>,
        ticket: Arc<Ticket>,
        callback: extern "C" fn(usize),
        context: usize,
    },
}

pub struct Session {
    sender: Option<SyncSender<Command>>,
    owner: Option<JoinHandle<()>>,
}

impl Session {
    pub(super) fn open(path: &[u8], vfs: &[u8], initialize: bool) -> Result<Self, String> {
        let (path, vfs) = (path.to_vec(), vfs.to_vec());
        let (sender, jobs) = sync_channel(DEPTH);
        let (ready, opened) = sync_channel(1);
        let owner = thread::Builder::new()
            .name("SilkFS SQLite".into())
            .spawn(move || {
                let mut db = match open_connection(&path, &vfs, initialize) {
                    Ok(db) => db,
                    Err(error) => {
                        let _ = ready.send(Err(error));
                        return;
                    }
                };
                if ready.send(Ok(())).is_err() {
                    return;
                }
                for command in jobs {
                    match command {
                        Command::Call {
                            op,
                            arg,
                            data,
                            reply,
                        } => {
                            let _ = reply.send(wire::execute(&mut db, op, arg, &data));
                        }
                        Command::Apply {
                            data,
                            ticket,
                            callback,
                            context,
                        } => {
                            // Claim once before beginning the transaction.
                            // Retirement can cancel a queued batch, but cannot
                            // discard, interrupt or retry an issued mutation.
                            if ticket
                                .0
                                .compare_exchange(
                                    QUEUED,
                                    RUNNING,
                                    Ordering::AcqRel,
                                    Ordering::Acquire,
                                )
                                .is_ok()
                            {
                                let status = match wire::execute(&mut db, 0, 0, &data) {
                                    Ok(_) => 0,
                                    Err(_) => IO_ERROR,
                                };
                                ticket.0.store(status, Ordering::Release);
                            }
                            callback(context);
                        }
                    }
                }
            })
            .map_err(|e| e.to_string())?;
        let session = Self {
            sender: Some(sender),
            owner: Some(owner),
        };
        opened.recv().map_err(|_| STOPPED)??;
        Ok(session)
    }

    pub(super) fn call(&self, op: i32, arg: i64, data: &[u8]) -> Result<Reply, String> {
        let (reply, response) = sync_channel(1);
        self.sender
            .as_ref()
            .unwrap()
            .send(Command::Call {
                op,
                arg,
                data: data.to_vec(),
                reply,
            })
            .map_err(|_| STOPPED)?;
        response.recv().map_err(|_| STOPPED)?
    }
}

impl Drop for Session {
    fn drop(&mut self) {
        // Disconnect only the producer. The consumer drains every accepted
        // command, then drops its own connection before close returns.
        self.sender.take();
        if let Some(owner) = self.owner.take() {
            let _ = owner.join();
        }
    }
}

/// # Safety
/// Hold a live session and pin the input through this call. Null indicates
/// no admission and no callback. Otherwise release the returned ticket once
/// with fk_silk_db_cancel. The owner invokes callback(context) once, even on
/// cancellation, possibly before this call returns. It must stay valid until
/// invoked and must not wait on, call or close the session.
#[no_mangle]
pub unsafe extern "C" fn fk_silk_db_submit(
    session: &Session,
    ptr: *const u8,
    length: usize,
    callback: extern "C" fn(usize),
    context: usize,
) -> *mut Ticket {
    let ticket = Arc::new(Ticket(AtomicI32::new(QUEUED)));
    let job = Command::Apply {
        data: input(ptr, length).to_vec(),
        ticket: ticket.clone(),
        callback,
        context,
    };
    match session.sender.as_ref().unwrap().try_send(job) {
        Ok(()) => Arc::into_raw(ticket).cast_mut(),
        Err(_) => std::ptr::null_mut(),
    }
}

#[no_mangle]
pub extern "C" fn fk_silk_db_poll(ticket: &Ticket) -> i32 {
    match ticket.0.load(Ordering::Acquire) {
        RUNNING => QUEUED,
        state => state,
    }
}

/// # Safety
/// Consume the owning pointer returned by fk_silk_db_submit exactly once.
/// No poll on this pointer may remain in flight. The job retains its own
/// reference through callback delivery, independent of the session handle.
#[no_mangle]
pub unsafe extern "C" fn fk_silk_db_cancel(ticket: *mut Ticket) {
    if !ticket.is_null() {
        let ticket = Arc::from_raw(ticket);
        let _ = ticket
            .0
            .compare_exchange(QUEUED, CANCELLED, Ordering::AcqRel, Ordering::Acquire);
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::mpsc::{channel, Receiver, Sender};
    use std::thread::ThreadId;
    use std::time::Duration;

    const MARK: [u8; 9] = [9, 1, 0, 0, 0, 0, 0, 0, 0];
    const CLEAR: [u8; 9] = [10, 1, 0, 0, 0, 0, 0, 0, 0];
    const TIMEOUT: Duration = Duration::from_secs(5);

    struct Notification {
        events: Sender<(usize, ThreadId)>,
        sequence: usize,
        resume: Option<Receiver<()>>,
    }

    extern "C" fn notify(context: usize) {
        let event = unsafe { Box::from_raw(context as *mut Notification) };
        let _ = event.events.send((event.sequence, thread::current().id()));
        if let Some(resume) = event.resume {
            let _ = resume.recv_timeout(TIMEOUT);
        }
    }

    fn submit(
        session: &Session,
        data: &[u8],
        events: &Sender<(usize, ThreadId)>,
        sequence: usize,
        resume: Option<Receiver<()>>,
    ) -> *mut Ticket {
        let context = Box::into_raw(Box::new(Notification {
            events: events.clone(),
            sequence,
            resume,
        }));
        unsafe {
            let ticket =
                fk_silk_db_submit(session, data.as_ptr(), data.len(), notify, context as usize);
            if ticket.is_null() {
                drop(Box::from_raw(context));
            }
            ticket
        }
    }

    #[test]
    fn queued_cancel_skips_mutation_and_close_drains_callbacks_on_owner() {
        let dir = std::env::temp_dir().join(format!(
            "silk-thread-{}-{:?}",
            std::process::id(),
            thread::current().id()
        ));
        std::fs::create_dir(&dir).unwrap();
        let file = dir.join("metadata.sqlite3");
        let path = file.to_str().unwrap().as_bytes();
        let session = Session::open(path, b"", true).unwrap();
        let owner = session.owner.as_ref().unwrap().thread().id();
        assert_ne!(owner, thread::current().id());
        let (events, received) = channel();
        let (release, gate) = channel();
        let committed = submit(&session, &MARK, &events, 0, Some(gate));
        assert!(!committed.is_null());
        assert_eq!(received.recv_timeout(TIMEOUT).unwrap(), (0, owner));
        let pending = submit(&session, &CLEAR, &events, 1, None);
        assert!(!pending.is_null());
        unsafe {
            assert_eq!(fk_silk_db_poll(&*committed), 0);
            fk_silk_db_cancel(committed);
            assert_eq!(fk_silk_db_poll(&*pending), QUEUED);
            // Retain an independent observer to inspect state after retirement.
            Arc::increment_strong_count(pending);
            let observer = Arc::from_raw(pending);
            fk_silk_db_cancel(pending);
            assert_eq!(fk_silk_db_poll(&observer), CANCELLED);
        }
        // A busy session cannot stall another volume.
        let other = Session::open(b":memory:", b"", true).unwrap();
        assert_eq!(other.call(15, 1, &[]).unwrap(), Reply::Number(0));
        release.send(()).unwrap();
        drop(session);
        assert_eq!(received.try_iter().collect::<Vec<_>>(), [(1, owner)]);
        let reopened = Session::open(path, b"", false).unwrap();
        assert_eq!(reopened.call(15, 1, &[]).unwrap(), Reply::Number(1));
        drop(reopened);
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn bounded_fifo_owns_inputs_and_rolls_back_entire_failed_batch_before_next_read() {
        let session = Session::open(b":memory:", b"", true).unwrap();
        let (events, received) = channel();
        let (release, gate) = channel();
        let first = submit(&session, &CLEAR, &events, 0, Some(gate));
        assert!(!first.is_null());
        let (_, owner) = received.recv_timeout(TIMEOUT).unwrap();
        unsafe { fk_silk_db_cancel(first) };
        let mut data = MARK;
        let mut tickets = Vec::new();
        for i in 1..=DEPTH {
            let ticket = submit(&session, &data, &events, i, None);
            assert!(!ticket.is_null());
            tickets.push(ticket);
        }
        data.copy_from_slice(&CLEAR);
        assert!(submit(&session, &data, &events, DEPTH + 1, None).is_null());
        release.send(()).unwrap();
        assert_eq!(session.call(15, 1, &[]).unwrap(), Reply::Number(1));
        for (i, ticket) in tickets.into_iter().enumerate() {
            assert_eq!(received.try_recv().unwrap(), (i + 1, owner));
            unsafe {
                assert_eq!(fk_silk_db_poll(&*ticket), 0);
                fk_silk_db_cancel(ticket);
            }
        }
        let mut batch = CLEAR.to_vec();
        batch.push(2); // SetInline on a missing inode violates the foreign key.
        batch.extend_from_slice(&9999i64.to_le_bytes());
        batch.extend_from_slice(&0u32.to_le_bytes());
        let failed = submit(&session, &batch, &events, 42, None);
        assert!(!failed.is_null());
        assert_eq!(session.call(15, 1, &[]).unwrap(), Reply::Number(1));
        assert_eq!(received.try_recv().unwrap(), (42, owner));
        unsafe {
            assert_eq!(fk_silk_db_poll(&*failed), IO_ERROR);
            fk_silk_db_cancel(failed);
        }
        assert!(received.try_recv().is_err());
    }
}
