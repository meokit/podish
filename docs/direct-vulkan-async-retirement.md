# Direct Vulkan asynchronous retirement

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
* Current admission domain: timeline-only commandless or ordinary owned
  buffer/image transfer command buffers, including supported legacy/Sync2
  barriers. Snapshot validated ranges, typed stage/handle identities and
  projected image state; never retain guest pointers. Reservation is per
  referenced buffer/image/allocation, command/pool, and sync object; map and
  management of unrelated allocations may proceed. Max 16 submissions per
  device; max 8 typed waits/signals per submission. Pending commands are
  immutable. An explicit guest fence is reserved until native retirement.
  Referenced allocations must be unmapped; admission still excludes any
  imported PGR1 image on that device. Ordinary ready transfer work on an
  otherwise idle device retains the synchronous path. A restricted ready
  graphics domain is now available (below); event/query, imported-image
  epochs, mapped staging, general graphics/compute, binary semaphore
  projections and independent queues remain outside the async domain.
* Fence/idle waits suspend the guest scheduler outside the owner gate. Task
  cancellation cancels only the waiter, not accepted GPU work. Owner close
  discards not-yet-dispatched work; submitted native work must retire before
  native objects are destroyed. An owner-close with a native fence in flight
  retains the device, session, instance and driver until the actual fence
  retires (or quarantines if completion is unprovable). The explicit
  DestroyDevice API requires idle, as before. A bounded native-only one-shot
  timer, allocated before admission, polls the actual fence every millisecond (16ms after close)
  only while submitted work is outstanding. Timer generation and the owner
  gate prevent stale callbacks from touching retired objects. No polling
  timer runs for an unsatisfied future dependency; host signal pumps it.
  Zero timeout returns timeout while reserved; wait-any/all applies to
  already-signaled or reserved fences (unsignaled unrelated fences are not
  supported in this restricted pending-wait domain).
* Further expansion requires projected query/event/binary state, staging
  leases and epoch retirement tied to GPU completion before complex
  graphics/compute or mixed binary work is admitted.

## Next capability gates

Maintenance1 and maintenance2 have since been implemented within the
restricted profile. See [maintenance/rendering gates](direct-vulkan-maintenance-rendering.md)
for actual native results and the required multiview, RenderPass2,
depth/stencil resolve dependency topology. Dynamic rendering is still not
advertised; neither host native support nor a test probe bypasses guest
dependencies.

## Actual acceptance

* Native KosmicKrisp probe: submit returned before host signal, real fence
  VK_NOT_READY, GPU buffer fill and counter/fence retirement passed.
* Bionic token, direct HAL, and stock Android libvulkan: future wait 12,
  actual legacy fill signals 13; queued Submit2 copy waits 13 and signals 14.
  Before host signal both fences are not ready, zero/finite waits time out,
  and the cross-thread fence wait remains suspended. After signal 12,
  both native fences retire, counter is 14 and all 4096 bytes match the fill.
  Separate commandless submissions with private fences validate suspended
  queue/device idle calls, then actual counters 16 and 18. Direct path also interrupts
  a pending fence waiter without removing GPU work and validates pending
  fence/reset, mapping and monotonic signal checks.
* Native SMP: four concurrent independent token/HAL device and GPU lifetimes;
  stock SMP loader; actual lower native API ceiling 1.1 KHR negotiation.
  Actual HAL descriptor close cancels not-dispatched future work and wakes
  both timeline and queue-idle waits. Real in-flight native close is tested
  separately below.
* Native Core 2518 passed, 1 skipped; Wayland 49 passed; generator 10/10.
  Native/SMP CLI built. Existing HAL full draw/compute/event/query/transfer
  and the stock PGR1 Sync2 three-frame compositor/reacquire regression passed.

This is a restricted async domain, not arbitrary Vulkan command-buffer
submission. No guest version or extension additions in this batch.

### Owner close with actually running GPU work

The separate `PODISH_VK_PROMOTED=1 PODISH_VK_HAL_WRAPPERS=1
PODISH_VK_INFLIGHT_CLOSE=1` mode of `tests/vulkan/run-direct-bridge.sh`
records a real 16MiB native fill followed by fifteen 16MiB alternating buffer
copies (256MiB of bounded transfer commands, 32MiB allocated). The future
timeline dependency is satisfied by a real native host signal and the instance
fd is immediately closed. Close polls the **actual** native fence under the
owner gate: a completed fence takes ordinary immediate teardown; a NOT_READY
fence retains the session/device/library and polls without blocking. The test
requires host log evidence of actual NOT_READY at close and destruction of
the same opaque device after retirement; a guest 'PASS' alone is insufficient.

Native results: one actual NOT_READY fd close and deferred destroy (19ms).
SMP results: four independent devices all observed NOT_READY on fd close,
and four matching deferred destroys 16–18ms later. No synthetic delay/fence,
mock driver, or CPU copy. The workload is within existing native quotas.

### Per-resource buffer retirement

The blanket device freeze is replaced for buffer resources by bounded
immutable snapshots of each admitted command's read/write and explicit
buffer-barrier ranges. Queue entries own command/pool and typed semaphore/
fence identities; pending queries scan the bounded FIFO under the same gate
(no independent refcounts). Buffer destruction, allocation map/free/bind,
pool reset/destroy, individual command reset/free, and sync reset/destroy
consult exact pending identities. An allocation is protected as a whole
while any referenced range is pending; unrelated allocations may be mapped.
The guard is removed by actual fence retirement, even if a later item in the
same FIFO remains blocked. No pending command can be changed in place.
Ordinary unrelated buffer creation/binding, memory management and recording
may proceed while the device has future work. Legacy explicit memory/buffer
barriers and Synchronization2 memory/buffer barriers use validated native
ranges; both transfer and barrier-only bounds are snapshotted. Unsupported
recording while the queue is active invalidates that recording, never
silently omits a void command.

The actual stock/direct probe admits a fill, creates and maps an unrelated
allocation and creates its own command pool while the first wait is unresolved;
records fill/update, real legacy and Sync2 buffer barriers, and copy2;
admits a second future wait. The first fence retires independently while
the second is still NOT_READY. Its allocation maps and reads 4096 correct
bytes, fence resets and command is freed. Its mapping stays active through
the second native submission, whose readback verifies all 4096 bytes
including the updated first word. Actual Native token, four-way SMP HAL and
stock SMP all passed. The fd-close probe also keeps an unrelated staging
mapping active; the close thread detaches it before handing native-only
teardown to the timer.

Imported images, graphics/compute/descriptor state and binary projected
semaphores retain their prior conservative async boundary.


### Projected ordinary image transfer

A queued command records each whole-image initial and final layout and defined
state. Recording consults the last admitted FIFO state (or the last actually
retired state if no such entry). Admission checks that each non-UNDEFINED
initial layout and definition still agrees with that projection. An UNDEFINED
initial layout discards contents as before. Immutable image snapshots retain
the typed image and allocation identity; at native fence success their final
state becomes actual state, before waking guest waiters. Cancellation of
unsubmitted work drops only its projections; no state is falsely committed.
The current profile has single whole-image subresources, so no per-mip/layer
projection is implied. Commands recorded for an as-yet unadmitted predecessor
may still be rejected by the deliberate recording-time layout restriction.

The real probe records two separate future submissions: first transitions
and clears an optimal image red, second (recorded while the first is still
unsubmitted) transitions its projected DST layout to SRC, copies to a
new unrelated image, transitions and copies into a buffer. A stale recording
with an older initial layout is rejected before native dispatch. Actual
first fence retires while second remains NOT_READY; after the second host
signal native GPU readback verifies 1024 red pixels. A later ordinary ready
submission transitions the now-actual layout, clears green and verifies
1024 green pixels. All existing Copy2 buffer/image upload/copy/blit and 4x
MSAA resolve2 tests also run through the actual future native admission
path, verifying the complete currently implemented promoted transfer group.

The timer teardown audit removes allocating pending-wait list snapshots
and reserves session-retirement capacity before submission. Close takes a
bounded stack snapshot of device tokens; retirement callbacks use the
retained opaque device token. Pending resource scans do not allocate
closures on ordinary synchronous API calls. Native/SMP token and HAL,
stock SMP, actual host API ceiling 1.1 KHR, old graphics/data plane and
stock three-frame PGR1 Sync2 Wayland release/retire/reacquire all passed.


## Ready offscreen graphics (first slice)

Admission now also selects a real ready graphics submission with a guest
fence, no wait/signal semaphores or explicit device-group chain, on the
ordinary owned-image device. It requires one primary inline legacy render
pass, one subpass, one RGBA8 single-sample nonlayered color attachment,
static pipeline state, direct procedural draw and optional UBOs. The
ordinary translation and recording validations remain authoritative.
Mapped allocations, imported images (even unrelated imports on this
device), vertex/index/indirect snapshots, texture sampling, graphics
storage reads, push/dynamic state, compute, depth, multiview, MSAA,
secondary, query/event and RP2/dynamic scopes remain outside this first
async slice.

Both vkQueueSubmit and vkQueueSubmit2 use the existing native fence FIFO.
No host queue idle is taken for an admitted ready graphics item; native
VK_NOT_READY schedules retirement. A second independently recorded ready
frame may enter the FIFO while the first is pending. One native item is
in flight at a time; this is guest/GPU overlap, not simultaneous native
queue execution or independent queues. The ready legacy path does not
attach a timeline submit structure when no timeline semaphore is present,
including a Vulkan 1.0 device with no enabled timeline extension.

The existing image-use projection and validated transfer/range records
are shared, including the recorded UBO intervals. The new reservation
adds immutable arrays of graphics tokens and exact descriptor-set object
identities. A descriptor set's native contents remain immutable from
admission through actual retirement. Pending set writes, copies, template
writes, free/reset/destroy of its pool, graphics object destruction,
map/free of referenced allocations, and command/fence reset are guarded
before any native mutation. Parent graphics dependencies and descriptor
references retain views, samplers, layout, render pass, memory and buffers.
Unrelated object creation, descriptor changes, recording and mapping
may proceed through the same owner gate. FIFO removal releases only that
item's refs and commits its actual final image states; the close/cancel/
quarantine mechanism remains the existing native retirement path. No
guest pointer or staging map is retained in the async record.

Unsupported submits on an idle device still use the old synchronous
submit path. While the restricted FIFO is active, incompatible
submissions remain rejected rather than block the owner gate on a
possible future guest dependency; wait for retirement first.

### Native graphics acceptance

`tests/vulkan/async-graphics-probe.h` renders two independent 512x512
offscreen frames (red/green UBOs, blue background, eight native draws
each), records the second after submitting the first, and checks every
pixel after actual fence waits. A separate pass reserves both ready
frames behind an earlier actual timeline dependency for deterministic
pending-identity tests: pending set/pool/fence/command/map and invalid
pipeline/framebuffer destruction are blocked, an unrelated UBO and
descriptor set can be updated, and the original red/green GPU pixels
prove the pending descriptor was not changed. After real host signal
the two native fences retire and the sets can be freed individually,
commands reset, and images/readback allocations released. Invalid
pending API calls are tested only in the direct fixture; the stock loader
runs the legal path. The legacy-only stock loader variant executes both
ready frames on an actual 1.0 device without timeline enabled.

Set `PODISH_VK_READY_GRAPHICS_LOG=/tmp/unique-engine.log` when running
the stock or direct bridge scripts to independently require a native
NOT_READY observation and matched native fence retirement for the same
opaque queue token. No mock delay or CPU pixel generation.

### Ready textured non-indexed mesh

The ready domain now also admits validated ordinary unmapped vertex
streams and fragment RGBA8 2D noncompare sampling with one visible
mip/layer per view. Reflected vertex/UBO reads remain the exact validated
ranges. A separate full-buffer lifetime record for each bound vertex
buffer (including rebound or unused streams) protects the original native
binding and allocation until actual fence retirement. It does not pretend
that the entire buffer was read. The existing exact typed descriptor-set,
view, sampler, and independently projected image-cell checks are reused.
Indexed/indirect staging snapshots, mapped allocations, shadow/array
sampling, storage, push/dynamic state and complex scopes still use the
restricted synchronous path.

The Bionic fixture now also uploads a genuine nonuniform 2x2 RGBA8
texture and interleaved position/UV stream for each offscreen frame.
The upload allocation is unmapped before ready submission; each
512x512 native triangle is checked against its independent UV/color
quadrant oracle. A second unused vertex binding is reserved too.
Pending texture descriptors, view/sampler lifetime, vertex buffer and
even unused-bound allocation mutation are checked before actual FIFO
retirement. The host fence observation audit distinguishes the original
procedural domain (0) from the textured mesh domain (1).

### Single-color dynamic rendering

The same ready graphics domain accepts a single nonlayered RGBA8 owned
attachment, sample count one, without view masks, depth/stencil or resolve.
The native dynamic rendering attachment view itself is retained, with
the exact image subresource layout and defined state committed only at
retirement. The textured mesh oracle runs also with KHR begin/end rendering
and explicit initial layout barrier; the direct pending-view destruction
attempt must not change the actual native image. Native observation
domain 3 distinguishes this path from legacy textured rendering.

### Fence-less ready submissions

A ready graphics submit may omit its guest fence. The same native
retirement record then owns a private, unsignaled native fence, created
before native submission, destroyed after actual retirement (or failed
native submission), and never exposed to the guest. Queue/device-idle
waits use the existing scheduler path, with no native blocking wait in the
owner gate. Pending resources remain reserved even without a guest fence.
The textured fixture exercises both idle APIs and the future timeline
reservation. Audit domains have bit 2 set for private fences.

### Two independent native submissions

The FIFO now permits at most two native in-flight ready graphics entries
on the single native queue. Only the immediate next entry can dispatch
before the head's retirement, and only if both are ready graphics with
no shared allocation identity across their immutable buffer/image
snapshots. This conservatively excludes even disjoint ranges of an
aliased allocation. Immutable pipelines/layouts may be shared; all
pending typed objects and descriptor sets remain reserved independently.
Transfers, future dependencies, overlapping allocations and other scopes
remain serialized. No independent queue or simultaneous GPU execution
guarantee is implied.

Actual native fence success retires each entry in FIFO order and commits
only its projected image cells. Owner close and device loss cancel only
the unsubmitted suffix; every genuinely submitted entry retains its
native resources until retirement or quarantine. A private fence is
owned by its own record. The bounded one-shot polling path and guest
scheduler waits are unchanged: no blocking native wait under the gate.

For acceptance set `PODISH_VK_REQUIRE_TWO_INFLIGHT=1` along with
`PODISH_VK_READY_GRAPHICS_LOG`. The native second fence is queried
before the first; two NOT_READY results in that order establish
simultaneous native flight (neither can be reset while reserved). The
scripts then require both distinct submission serials to be successfully
retired by their native fences. The existing small two-frame GPU oracle
reserves both frames behind an actual timeline signal; no increased
GPU load or synthetic delay is needed.

#### Actual KosmicKrisp acceptance (ready mesh/private fence/pair)

Native token and stock Android SMP libvulkan each proved paired native
NOT_READY observations and individually successful retirements in domains
0 (procedural), 1 (textured), 3 (textured dynamic rendering), and 7
(textured dynamic rendering with private fence). Four independent SMP
HAL devices at native API ceiling 1.1 also each proved all four
pairs (16 pairs / 32 actual retirements), with exact two-frame pixel
oracles. Stock Vulkan 1.0 without timeline and the old direct draw/
compute/transfer/fence tests passed. Stock allocator/PGR1 three Wayland
frames, retire/reacquire and 1024 magenta pixel oracle passed unchanged.
The latter remains outside the ready async admission domain.

Native/SMP CLI builds, Native and Wasm publish, generator 10/10,
84 promoted LP64 layouts, core 1.1 matrix and 38 compressed fixture
audits passed. Wayland tests 49/49. The combined core test process
stalled after 2556 passes, with no failure reported, and was stopped;
all eight namespaces independently passed (2757 passes, one skip).
No increased load/pressure fixture, and no new claim of native
two-in-flight owner-close acceptance; the submitted-prefix retention
logic preserves the earlier close/quarantine contract.
