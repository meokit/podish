# Direct Vulkan asynchronous retirement (first slice)

The restricted guest Vulkan profile currently exposes one native queue. It is
not a Vulkan 1.4 conformance claim. All ordinary ready submissions have historically
been synchronously retired, including staging and image/epoch bookkeeping.

## Native observation

On the current KosmicKrisp ICD, the native probe
`tests/vulkan/native-future-submit-probe.c` submitted an actual 4096-byte buffer
fill with timeline wait 1 and signal 2 from a native thread, with initial value
0. QueueSubmit returned before the host signal, fence status was VK_NOT_READY,
and host signal 1 allowed the GPU fill, fence and counter 2 to complete.
Build: `cc -std=c11 -D_DARWIN_C_SOURCE -I/path/to/Vulkan-Headers/include tests/vulkan/native-future-submit-probe.c -o /tmp/future-submit`; run with
the trusted KosmicKrisp framework binary as the only argument.

This behavior alone doesn't solve lifetime: an unsatisfied native queue wait
cannot safely be canceled on guest process exit, and waiting for it under the
owner gate would prevent the host signal itself.

## Admission/retirement design

* Snapshot bounded typed timeline semaphore waits/signals and native command
  identity under the owner gate. FIFO order is authoritative; never forward an
  unsatisfied dependency to the single native queue. Host signal and retirement
  pump the front of the FIFO. Only real native counter values satisfy waits.
* Signal values must also be ordered relative to already admitted signals.
  A host signal must not overtake any outstanding queue signal on that semaphore.
* Native dispatch uses a real fence (private fence if the guest did not supply
  one); completion means actual fence success, not submit return or a timer.
  Never call a blocking native idle/wait on a future dependency.
* First admission domain: timeline-only commandless or simple unmapped buffer
  transfer command buffers. Snapshot validated stage masks and typed resource
  identities; never retain guest pointers. Freeze resource-changing operations
  while this domain has queued work. Ordinary ready submissions retain the
  previous path. Graphics, imported-image epochs, mapped staging, binary
  semaphore projections and independent queues require a separate retirement
  policy before admission.
* Fence/idle waits suspend the guest scheduler outside the owner gate. Task
  cancellation cancels only the waiter, not accepted GPU work. Owner close
  discards not-yet-dispatched work; submitted native work must retire before
  native objects are destroyed (quarantine if completion is unprovable).
* The eventual broader design replaces the conservative device freeze with
  per-resource pending references, projected layout/query/event/binary state,
  staging leases, and epoch retirement tied to GPU completion.

## Next capability gates

Maintenance1 includes negative viewport height, command pool trimming and
transfer-only queue/image transfer/format semantics; the current restricted
viewport/queue profile cannot advertise it merely by adding TrimCommandPool.
Dynamic rendering requires native feature negotiation, rendering attachment
and resolve/depth/stencil marshalling, pipeline rendering compatibility (no
render pass), and command begin/end state/epoch tracking. Neither extension
should be advertised until its supported domain and actual GPU regression
are established. Other promoted groups remain independent of the guest core
version.
