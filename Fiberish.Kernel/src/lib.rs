#[cfg(any(test, target_arch = "wasm32"))]
mod browser;

// Browser workers borrow a round snapshot and stable futex and descriptor tables.
// Tasks and ready queues are shared. The resident worker state machine is
// shared with Browser; local futex dispatch remains Native-only.
#[cfg(not(target_arch = "wasm32"))]
mod coherence;
#[cfg(not(target_arch = "wasm32"))]
mod dac;
mod dcache;
mod directory;
#[cfg(not(target_arch = "wasm32"))]
mod epoll;
#[cfg(not(target_arch = "wasm32"))]
mod event;
mod fd;
mod file;
#[cfg(not(target_arch = "wasm32"))]
mod file_lock;
mod futex;
mod inode;
mod io_commit;
mod io_queue;
mod lane_status;
#[cfg(not(target_arch = "wasm32"))]
mod lanes;
mod layer_cache;
mod layer_index;
#[cfg(not(target_arch = "wasm32"))]
mod leases;
mod mapped_io;
#[cfg(not(target_arch = "wasm32"))]
mod mm_object;
#[cfg(not(target_arch = "wasm32"))]
mod mm_syscall;
mod mount;
mod namei;
#[cfg(not(target_arch = "wasm32"))]
mod notifier;
mod overlay_copy;
mod overlay_rename;
mod overlay_whiteouts;
#[cfg(not(target_arch = "wasm32"))]
mod owner_pages;
mod page_cache;
#[cfg(not(target_arch = "wasm32"))]
mod page_index;
mod page_read;
#[cfg(not(target_arch = "wasm32"))]
mod pages;
mod path;
mod path_bytes;
#[cfg(not(target_arch = "wasm32"))]
mod pipe;
#[cfg(not(target_arch = "wasm32"))]
mod pressure;
mod registry;
pub mod resident;
#[cfg(not(target_arch = "wasm32"))]
mod restore_mm;
#[cfg(not(target_arch = "wasm32"))]
mod restore_vfs;
#[cfg(not(target_arch = "wasm32"))]
mod rmap;
mod scheduler;
mod shmem;
#[cfg(not(target_arch = "wasm32"))]
mod signal;
mod silk_db;
mod silk_metadata;
mod silk_payload;
mod silk_sync;
mod superblock;
#[cfg(not(target_arch = "wasm32"))]
mod sysv_shm;
mod task;
#[cfg(not(target_arch = "wasm32"))]
mod timer;
mod vcpu;
#[cfg(not(target_arch = "wasm32"))]
mod vma;
#[cfg(not(target_arch = "wasm32"))]
mod window_cache;
