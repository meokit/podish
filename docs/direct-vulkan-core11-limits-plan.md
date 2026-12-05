# Core 1.1 resource-limit promotion plan

This is a proposed implementation sequence, not a change to advertised
limits or core version. See the generated [coverage matrix](direct-vulkan-core11-coverage.md)
for the pinned registry minima and measured KosmicKrisp properties. The
measured host exceeds the listed 1.1 minima, but quoting its properties
does not establish guest semantics. Keep standard extension capability
gates, guest core 1.0, and the PGR1 ABI unchanged during these slices.

## 0. Single authoritative limits/profile and resource accounting

- Move duplicated guest clamps/creation limits into a capability profile
  computed for the actual physical device. Keep the current profile as
  the first tested default; separate per-resource limits from total
  emulator/container native-memory budgets.
- Audit every size/product/offset that reaches native ABI or staging.
  Large mappings currently rent an entire range from ArrayPool and
  copy it across the boundary; chunk bounded transfers with validation
  before mutation, use checked 64-bit lengths/offsets, and never expose
  arbitrary native addresses. Confirm noncoherent atom rounding,
  pending resource ownership and retirement when chunked. Do not change
  shared GPU allocator pitch/page layout.
- Report conservative implemented properties, not unexplained native
  maxima. Keep the generated matrix's UNVERIFIED rows visible. Add
  table-driven consistency tests covering core and *2 queries versus
  resource creation and native requirements on several host limits.
- All quota exhaustion must return the appropriate allocation/limit
  error and roll back native/accounting state; quota limits must not
  strand asynchronous retirement or sharing epochs.

## 1. Allocation cardinality and largest supported allocation

Current 32 MiB max allocation, 64 MiB per-device, 256 MiB container,
64 simultaneous allocations. Actual host max allocation ~41.7 GB and
4096 allocation count. Vulkan 1.1 target max allocation size ≥1 GiB;
inherited allocation count ≥4096.

First implement explicit byte and object quotas independent of the
allocation-size and count properties, including native internal optimal
images and PGR1 imports charged to their correct owners. Audit
Dictionary/list scanning (binding checks, pending refs, deferred
destruction) for large cardinality; use reverse resource ownership where
necessary. Replace large temporary staging allocations with bounded
segments as above.

Advance in independent verified steps (128 MiB, 256 MiB, then ≤ actual
host cap with ≥1 GiB capability only after the accounting domain can
really allocate it). Test 4096 small live allocations at bounded total
bytes, rollback on quota exhaustion, real native 1 GiB allocation with
bounded first/last mapped readback, and repeated allocation/free under
SMP/pending submission. Host memory pressure can legitimately cause
allocation failure; do not advertise a cap that the bridge always
rejects before trying the driver. Preserve configured container budget
and avoid stressing the host without explicit test opt-in.

## 2. Graphics extent and layers (after accounting)

Current 1024 2D/framebuffer side, 6 image layers, one framebuffer layer.
Native 32768 max 2D, 16384 framebuffer side, 2048 layers; mandatory
4096 side / 256 layers. A single 4096x4096 RGBA8 image already needs
64 MiB before native alignment and MSAA; adjust quotas/accounting first.

- Bring whole-image format/requirements/create/view/copy/barrier/viewport
  consistency from 1024 to 2048 to 4096. Test allocation/draw/clear/copy
  at advertised max with both optimal and actual supported linear
  domains, native limits clipped per format/sample/usage.
- Split ordinary array-layer count from multiview count/masks:
  256 ordinary layers must not become 256 multiview mask bits. Old
  six-view perf and minimum multiview properties remain. Audit layer
  count arithmetic, subresource range, per-layer layout/defined state,
  framebuffer layered rendering, depth and MSAA. Progress 16,64,256
  small layers with independent layer-range GPU readback and exact
  owner/pending refs. A 4096x4096x256 allocation is not a required
  simultaneous combination; imageFormatProperties/maxResourceSize and
  allocation constraints remain coherent.
- PGR1 still uses its stable 256-byte row/16 KiB allocation alignment;
  native-buffer extent follows its own measured format/usage/backing
  quotas, not the new ordinary texture extent automatically.

## 3. Descriptor cardinality, multiple sets and general static reflection

Current maxBoundDescriptorSets 1, MaxBindings 8, MaxSlots 16. Native
32 sets / maintenance3 maxPerSetDescriptors UINT32_MAX; mandatory
4 sets / 1024 descriptors. Raising MaxSlots alone is insufficient.

Refactor pipeline-layout identity, binding tables, slot ownership,
template updates/copies and recorded set snapshots to index by
(set,binding,array element). Preserve immutable native descriptor
sets used by pending submissions. Replace guest-count-sized stack
scratch with bounded pooled snapshots and safe batch limits, including
large template strides and typed descriptor payload sizes. First
support 4 layouts and multiple statically accessed descriptors; then
16→64→1024 slots with actual native layout-support query and allocation
tests. Test distinct uniforms/storage resources across sets and command
submission, copy/template atomic failure, lifetime and exact output
intervals. Add legitimate sampler/image consumption and static bounded
arrays/strides before advertising their limits. General shader
arithmetic/indices require proof or genuine robustness within owned
resources, not trusting arbitrary coordinates or addresses.

## 4. Framebuffer/pipeline and command/resource breadth

Current one color attachment, framebuffer layer one, fixed vertex/draw
and compute invocation profiles. Implement multiple compatible
attachments (minimum 4) and per-attachment image lifetimes, render
pass2/dynamic rendering, layer ranges and multisample resolve, with
distinct GPU pixel outputs. Then expand vertex formats, binding count,
varyings, compute workgroup/dispatch shape, subgroup basic supported
stages and memory ordering. Review command metadata caps (currently
16 transfers, 32 command buffers, 32 graphics objects) with bounded
storage and exact retirement, not arbitrary guest count allocation.
Audit all remaining core 1.0 mandatory formats, image dimensions,
synchronization and shader semantics in the generated matrix.

## 5. Actual core-version gate

Only after the limits, mandatory semantics and all core1.1 spellings
and structures are implemented should the guest instance/device
version intersection be raised. Validate stock Android loader core
1.1 enumeration, feature/property chains, proc tables and actual
GPU operations; keep unsupported optional bits zero and legal query
domains explicit. Run generator/LP64 audit, Native Core/SMP, real
KosmicKrisp token/HAL/stock loader, Wayland/PGR1 and Wasm/ANGLE build
regression at each step. CTS is the eventual conformance evidence;
the bounded probes are integration evidence and do not substitute
for it.

### Implemented first slice: shared physical profile

A session snapshots actual native core Properties2, Maintenance3
properties and native memory properties once for each enumerated
physical device; the device stores the exact profile of its selected
physical handle. The snapshot is independent of the guest and has no
writable aliases. Core and KHR Properties2 queries use the same clipped
properties. Image-format limits and ordinary/imported image creation,
buffer creation/requirements, viewport/scissor/framebuffer/dynamic
render extent, push ranges, descriptor-layout slots and memory
allocation limits use that same profile. Max storage/uniform buffer
ranges and texel-buffer elements cannot exceed the existing buffer
resource cap. Native format-specific queries remain authoritative.

Default maxima have not been raised: 1024 side, six layers, 64 guest
allocations, 32 MiB allocation, 16 MiB buffer, 16 descriptor slots,
128 push bytes. Smaller actual host values further constrain the profile.
Only reviewed limits are clamped; unimplemented general Vulkan
semantics and other limits remain explicitly unverified in the matrix.
Memory heap size is a measured physical property, not a reservation
or a promise of available memory. Device/container budget accounting
is separate from the physical snapshot.
