//! smoltcp loopback with a non-destructive freshness witness. Packet behaviour
//! and capabilities match smoltcp's `phy::Loopback`.
use std::collections::VecDeque;
use smoltcp::phy::{self, ChecksumCapabilities, Device, DeviceCapabilities, Medium};
use smoltcp::time::Instant;

pub struct CheckpointLoopback {
    queue: VecDeque<Vec<u8>>,
    transmitted: bool,
}
impl CheckpointLoopback {
    pub fn new() -> Self { Self { queue: VecDeque::new(), transmitted: false } }
    pub fn never_transmitted_and_empty(&self) -> bool { !self.transmitted && self.queue.is_empty() }
}
impl Device for CheckpointLoopback {
    type RxToken<'a> = RxToken;
    type TxToken<'a> = TxToken<'a>;
    fn capabilities(&self) -> DeviceCapabilities {
        let mut caps = DeviceCapabilities::default();
        caps.max_transmission_unit = 65535;
        caps.medium = Medium::Ip;
        caps.checksum = ChecksumCapabilities::ignored();
        caps
    }
    fn receive(&mut self, _timestamp: Instant) -> Option<(Self::RxToken<'_>, Self::TxToken<'_>)> {
        self.queue.pop_front().map(|data| (RxToken(data), TxToken { queue: &mut self.queue, transmitted: &mut self.transmitted }))
    }
    fn transmit(&mut self, _timestamp: Instant) -> Option<Self::TxToken<'_>> {
        Some(TxToken { queue: &mut self.queue, transmitted: &mut self.transmitted })
    }
}
pub struct RxToken(Vec<u8>);
impl phy::RxToken for RxToken {
    fn consume<R, F>(self, f: F) -> R where F: FnOnce(&[u8]) -> R { f(&self.0) }
}
pub struct TxToken<'a> { queue: &'a mut VecDeque<Vec<u8>>, transmitted: &'a mut bool }
impl phy::TxToken for TxToken<'_> {
    fn consume<R, F>(self, len: usize, f: F) -> R where F: FnOnce(&mut [u8]) -> R {
        let mut packet = vec![0; len];
        let result = f(&mut packet);
        *self.transmitted = true;
        self.queue.push_back(packet);
        result
    }
}
