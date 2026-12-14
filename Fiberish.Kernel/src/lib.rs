#[cfg(any(test, target_arch = "wasm32"))]
mod browser;

// Browser workers borrow a round snapshot and stable futex and descriptor tables.
// Keep native task ownership and scheduling out of the shared Wasm archive.
#[cfg(not(target_arch = "wasm32"))]
mod coherence;
#[cfg(not(target_arch = "wasm32"))]
mod dac;
#[cfg(not(target_arch = "wasm32"))]
mod dcache;
#[cfg(not(target_arch = "wasm32"))]
mod directory;
#[cfg(not(target_arch = "wasm32"))]
mod epoll;
#[cfg(not(target_arch = "wasm32"))]
mod event;
mod fd;
#[cfg(not(target_arch = "wasm32"))]
mod file;
#[cfg(not(target_arch = "wasm32"))]
mod file_lock;
mod futex;
#[cfg(not(target_arch = "wasm32"))]
mod inode;
mod io_queue;
mod lane_status;
#[cfg(not(target_arch = "wasm32"))]
mod lanes;
#[cfg(not(target_arch = "wasm32"))]
mod leases;
#[cfg(not(target_arch = "wasm32"))]
mod mm_object;
#[cfg(not(target_arch = "wasm32"))]
mod mm_syscall;
#[cfg(not(target_arch = "wasm32"))]
mod mount;
#[cfg(not(target_arch = "wasm32"))]
mod namei;
#[cfg(not(target_arch = "wasm32"))]
mod notifier;
#[cfg(not(target_arch = "wasm32"))]
mod owner_pages;
#[cfg(not(target_arch = "wasm32"))]
mod page_cache;
#[cfg(not(target_arch = "wasm32"))]
mod page_index;
mod page_read;
#[cfg(not(target_arch = "wasm32"))]
mod pages;
#[cfg(not(target_arch = "wasm32"))]
mod path;
mod path_bytes;
#[cfg(not(target_arch = "wasm32"))]
mod pipe;
#[cfg(not(target_arch = "wasm32"))]
mod pressure;
#[cfg(not(target_arch = "wasm32"))]
mod registry;
#[cfg(not(target_arch = "wasm32"))]
mod resident;
#[cfg(not(target_arch = "wasm32"))]
mod restore_mm;
#[cfg(not(target_arch = "wasm32"))]
mod restore_vfs;
#[cfg(not(target_arch = "wasm32"))]
mod rmap;
#[cfg(not(target_arch = "wasm32"))]
mod scheduler;
#[cfg(not(target_arch = "wasm32"))]
mod signal;
#[cfg(not(target_arch = "wasm32"))]
mod superblock;
#[cfg(not(target_arch = "wasm32"))]
mod sysv_shm;
#[cfg(not(target_arch = "wasm32"))]
mod task;
#[cfg(not(target_arch = "wasm32"))]
mod timer;
mod vcpu;
#[cfg(not(target_arch = "wasm32"))]
mod vma;
#[cfg(not(target_arch = "wasm32"))]
mod window_cache;
