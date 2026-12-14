//! Per-lane values borrowed from the scheduler for one synchronous Wasm round.
//! No managed references or persistent guest pointers cross the worker boundary.
#[repr(C)]
#[derive(Default)]
pub struct BrowserKernel {
    pub enabled: u32,
    pub tgid: i32,
    pub ppid: i32,
    pub uid: i32,
    pub euid: i32,
    pub gid: i32,
    pub egid: i32,
    pub tid: i32,
    pub last_pc: u64,
    pub identities: u32,
    pub fallbacks: u32,
}

#[cfg(test)]
mod layout {
    use super::BrowserKernel;
    #[test]
    fn borrowed_round() {
        assert_eq!(std::mem::offset_of!(BrowserKernel, last_pc), 32);
        assert_eq!(std::mem::size_of::<BrowserKernel>(), 48);
    }
}
