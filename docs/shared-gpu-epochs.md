# Shared GPU backing: import, publication and consumption

This protocol arbitrates participating GPU producers and display consumers
of one emulator-owned LINEAR PRIME allocation. It does not rely on the
guest's retire fence or on a guest receiving `wl_buffer.release`.

## API and ownership (Host GL integration)

* `SharedGpuPrime.AcquireDirect(file, size, alignment)`
  obtains a validated exclusive native import lease for the allocation.
  Keep it for the lifetime of the native import; never pass its pointer
  to another device unless the driver supports the actual mapped range.
* `lease.ReserveWrite(scheduler)` atomically reserves one write epoch and
  returns an epoch with an emulator-owned `Ready` completion. Duplicate
  reservations fail. A reservation closes admission of new consumers.
  Wait for Ready **outside** the device/owner or display locks, together
  with any legitimate guest acquire fence. The ready fast path is
  synchronous. After revalidating the owner/native import, `TryBegin()`
  atomically checks there are no consumers and begins the epoch. Never
  submit GPU writes to the backing without a successful begin.
* `write.Publish()` is permitted only after actual native GPU completion
  (including required memory dependencies). It opens admission of readers
  for a fresh monotonically increasing publication number. A no-reader
  publication does not require an eventual display commit; headless
  acquire/release/reacquire is supported.
* `write.Dispose()` cancels a pending reservation or abandons a started
  write. A canceled reservation preserves the previous publication; an
  abandoned started write invalidates it. Only abandon an active write
  after GPU retirement; quarantine on uncertain native completion. Disposing
  the import also cancels its epoch after native retirement. No stale
  epoch can begin, publish, or cancel a newer reservation.
* Consumers sample the backing's `SnapshotPublished()` before waiting
  on external readiness and atomically `TryRead(ticket, out reader)`
  before handing the frame to a presenter. A missing/stale publication
  or active/reserved writer rejects the attachment. A concurrent writer
  cannot pass `TryBegin` while any read is held. The ticket is a host
  sequence for that backing, not an untrusted guest fence sequence.
  A neutral guest fence alone cannot grant access to an active write.
  A late attachment sent only after a newer publication is already
  present can select that *current* publication, not resurrect old pixels.
* A reader has independently disposable references (`Fork` / `Release`).
  A queued frame can fork its already accepted read even while a writer
  is reserved. Multiple surfaces may read the same published epoch.
  Each actual native texture import holds a separate reader reference
  and backing ref until it cannot be reused for another draw and the
  final GPU read completes. Merely destroying a guest buffer or signaling
  a guest fence cannot release this reference.

State transitions (all under a small per-backing monitor):

```
unpublished/published -- reserve --> reserved -- readers=0, begin --> writing
reserved -- cancel --> previous publication
writing -- GPU complete, publish --> published(new sequence)
writing -- retired, cancel --> unpublished
published -- read(ticket) --> published + N readers
reader retirement -- last reference --> signal reserved writer Ready
```

Signals occur outside the backing monitor. Cancellation and late retirement
signal only the exact reserved epoch's completion object. An active native
import still independently pins the allocation; accepted presentation
commands and native texture imports also pin the allocation. The state is
on the backing, not the fd alias, WlBuffer, device, or surface.

## Wiring

Direct Vulkan consumes and validates the guest dependency under its
owner gate. If that dependency is pending, the device-level pending
reservation pins the image and native sync object identities, but does
**not** close backing reader admission yet: a real HWC retire fence can
refer to a preceding Wayland commit that has not reached the server.
The scheduler waits for the guest dependency, revalidates, and only then
reserves the backing write. For absent or already-completed guest fences,
backing reservation is immediate. In both cases actual consumer
retirement is a separate wait and must complete before `TryBegin`.
Each pending stage is bounded to 10 s and holds neither the device gate
nor display gate. Cancellation removes only the exact pending reservation
and is safe against late signals. Final revalidation of the original
session/device/image/fence occurs before native acquire. A malicious early
guest signal cannot authorize a concurrent GPU write.

Native image release publishes after real GPU copy/queue completion.
Failed release retains the exclusive write; safe teardown cancels it
without publication. The conservative epoch covers the full Vulkan
acquisition, even if its optimal image does not write the backing until
release-copy.

Wayland accepts a read only after explicit-sync readiness and publication
validation. Each command queue and native compositor import forks its own
lease. Command rejection/drop/queue shutdown releases only its own hold.
Desktop Vulkan import failure releases the queue hold; success transfers
a separate hold to the native texture. Replacing/detaching an imported
texture queues its hold against the last submission serial, and releases it
only after the native compositor completed serial reaches it. Failed end
submission is conservatively quarantined until renderer destruction,
whose native destructor flushes and idles GPU reads before release.
Guest release events are still sent for ordinary Wayland compatibility but
are no longer the write arbitration authority.

## Scope

This is GPU producer/consumer arbitration, not a revocation mechanism for
arbitrary guest CPU mmap writes. CPU mapper accesses still require the
ordinary gralloc usage/synchronization contract; no protection against
concurrent raw writable CPU mappings is claimed. All emulator-owned native GPU producer imports use this epoch contract.
The independent native import is the only producer API. Host GL must
reserve/begin before writing, publish only after native queue retirement,
and keep the import lease until native teardown. It must not invent an
independent allocator or bypass backing epochs.
