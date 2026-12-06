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

### Implemented second slice: native allocation ledger

The memory ledger is independent of the physical profile. Existing
64 MiB per-device and 256 MiB per-container byte budgets remain. Every
successful native VkDeviceMemory (ordinary guest, PGR1 imported backing,
or private optimal render backing) consumes a reservation. Native
count includes the internal objects (up to 16 per device, corresponding
to the existing eight imported image slots); device native count is
clipped to the actual host maxMemoryAllocationCount. A separate
1024-object container allocation budget bounds metadata even when
many devices allocate tiny resources. Guest allocation count still
uses the advertised 64 maximum. Per-device heap totals are bounded by
actual native heap size; native allocation errors remain authoritative
when other devices or the host consume physical memory.

The exact reservation precedes each native allocation, rolls back on
failed native create/bind/guest output publication, and is released
only after the associated native allocation is actually freed.
Pending/quarantined work keeps its charges; no change to the PGR1
exclusive import and write/consumer epoch lifetimes. The native import
and private optimal allocations have independent charges, so a failure
after the first import rolls back both the native object and lease.
No raw host heap or pointer is virtualized. Guest memory properties
report each heap's accessible size clipped to the device byte budget,
not a promise that each heap can simultaneously use that full amount.

This is allocation-object accounting; non-memory object quotas
(buffers/images/pools/commands/descriptor objects) retain their
existing limits and will be audited separately before increasing
cardinality. Unit tests cover device/physical heap/container quotas,
native vs guest object cardinality, internal charges and repeated
cleanup. Real Native token, SMP HAL, and PGR1 three-frame presentation
exercise native allocations, cleanup and the existing retirement path.

### Implemented third slice: bounded staging

Native mapped memory is still accessed only using the pointer returned
for the exact owned allocation and mapping. The bridge checks the
guest Process, exact private anonymous DONTFORK staging VMA, area and
mapping identity, required access permission, checked guest interval
and checked native offset/length before a transfer. Guest user pages
are preflighted for the full requested interval using the engine's
ordinary permission/fault machinery before the first mutation. The
synchronous scheduler owns mapping metadata for this operation; there
is no retained cross-await guest pointer or pin. Every chunk rechecks
identity and bounds, and upload snapshots that chunk before native
mutation. The transient upload array is at most 256 KiB; download
writes only bounded chunks of the proven mapped range. This is not an
atomic whole-memory snapshot of concurrent guest writes (Vulkan host
access still requires application synchronization).

Synchronous submit preflights all mapped read/write intervals before
the first upload or queue submission. Coherent readback refreshes
only GPU-written intervals. Explicit noncoherent flush/invalidate
keeps the original atom-size and allocation-tail legality checks.
Pending unmapped transfers retain their existing resource/retirement
contract and never retain a guest staging pointer. Map alignment and
absolute resource range arithmetic use checked bounds; no arbitrary
guest address is used as a driver pointer. The PGR1 GPU-only copy and
consumer epochs are unchanged.

Pure tests cover unaligned offsets, fourth partial chunk, area/range
bounds and overflow; an engine test confirms full-page permission
preflight does not alter existing bytes. Normal native/SMP GPU
regressions exercise the changed synchronous map/submit paths.

### Implemented fourth slice: bounded real cardinality/size verification

The shared Bionic token/stock-loader probe is explicitly selected by
`PODISH_VK_LIMITS_PROBE=1`. It does not change the runtime limits.
On KosmicKrisp it allocates 64 actual native allocations of 16 KiB
(total 1 MiB), frees/reallocates alternating entries and frees all.
It allocates an actual 32 MiB native allocation, maps two nonzero-offset
head/tail windows of 516 KiB each, writes/flushes/unmaps and remaps to
verify every word. Two actual 32 MiB allocations fill the existing
64 MiB device budget; another otherwise legal 16 KiB request returns
OUT_OF_DEVICE_MEMORY, and succeeds after one allocation is released.

The GPU transfer test copies 768 KiB + 24 bytes between two actual
mapped native buffers with unequal 12/20-byte source/destination
offsets. This crosses four 256 KiB staging chunks. Every output
word and both untouched destination guards are checked. All memory
is released before the existing promoted GPU tests. The measured
host has 64 GiB RAM and sufficient free pages for this bounded
opt-in run. No 1 GiB allocation, high-pressure stress, or new
advertised limit is attempted. The current native memory type is
host-visible/coherent (flags 0xf); explicit coherent flush is tested,
but noncoherent native memory cannot be tested on this host. The
existing noncoherent atom/range semantics remain in place.

Actual native in-flight retirement is also verified by the existing
opt-in HAL close probe. For each of four concurrent devices the driver
reported a genuine NOT_READY fence at owner fd close, with three native
allocation charges totaling 33,570,816 bytes. Only after actual native
retirement/destruction did the same device log zero objects and zero
bytes. The runner matches device identities and both counter states;
it cannot pass merely because another device happened to retire.

### Allocation ownership scaling

The per-device dedicated resource index maps resource token to exact
allocation identity, eliminating the prior scan of every allocation
on a dedicated create. Each allocation owns a reverse buffer-binding
set and optional exclusive image-binding token. Bind and BindMemory2
reserve set capacity before the native call, commit only after native
success, and validate overlaps only within that allocation. Explicit
free checks the reverse ownership state without scanning all buffers
or images. Native destruction removes the reverse binding; native
batch failure still quarantines uncertain binding state until ordered
device teardown. Teardown traverses the allocation dictionary once
(.NET Core permits removal during enumeration), without allocating
a snapshot or repeatedly scanning deleted entries.

Pending-memory validation still scans only the fixed 16-entry deferred
FIFO and bounded command resource snapshots, not live allocation
cardinality. Retained native work and PGR1 are not released early.
The actual limits probe now also uses two non-overlapping buffers on
one native allocation, batch bind, GPU copy/readback, and replacement
binding into the exact range released by native buffer destruction.

The actual native capability re-query on KosmicKrisp reports
maxMemoryAllocationCount=4096 (native limits: max 2D extent 32768,
array layers 2048, framebuffer width 16384). The first cardinality
step raises only the guest allocation-count cap from 64 to 128.
Both Bionic token and stock-loader probes allocate all 128 distinct
native 16 KiB allocations (2 MiB total), release/reallocate half,
and release all. They also exercise shared-allocation binding/transfer
and the previous 32/64 MiB size/budget checks. Actual host memory
count and global quota remain independently enforced; no byte budget,
per-allocation size, image, descriptor or PGR1 limit is raised.

The second cardinality step raises the cap to 256 with the byte
budgets unchanged. Actual Bionic token and stock SMP loader probes
allocate all 256 distinct 16 KiB native allocations (4 MiB),
release/reallocate half, and release all. The separate 1024-object
container quota, 16 internal backing slots and actual host count
remain enforced. The opt-in `PODISH_VK_CARDINALITY_CLOSE=1` in-flight
HAL fixture also abandons 256 live allocations per device after
submitting actual GPU work. In the four-concurrent-device SMP run,
each actual NOT_READY close reports exactly 256 native objects and
37,715,968 bytes; the corresponding actual retirement reports zero
objects/bytes. The original 16 MiB buffer, 32 MiB per-allocation,
64/256 MiB byte budgets are unchanged. No large-host-pressure test
or core version promotion was needed.

### Ordinary image extent

The ordinary 2D image/viewport/framebuffer cap is now 2048 (clamped
to actual native limits). The opt-in `PODISH_VK_IMAGE_LIMITS_PROBE=1`
draw probe creates a native 2048×2048 RGBA8 optimal image and framebuffer,
renders the original SPIR-V triangle over the full extent, and transfers
all 16 MiB of pixels into a native readback buffer. The probe checks
1,179,648 red and 3,014,656 blue pixels, including positional checks.
It remains within the unchanged 64 MiB device budget and the existing
16 MiB buffer/32 MiB allocation caps. Extent does not imply that every
combination of extent, layers, format and sample count fits the allocation
or runtime budget. PGR1 import retains its independent 1024-side cap;
the shared allocation ABI and presentation epochs are unchanged.

### Ordinary image array layers

The ordinary optimal 2D array cap advances from six to sixteen,
still clamped to the actual native format/device limits. Linear
images remain single-layer. The existing whole-array view, layout
and transfer policy remains conservative. Multiview stays at six
views and framebuffer layers stay at one; correlation-mask capacity
is now explicitly independent of the ordinary array cap. Full
view-mask coverage cannot wrap at 32 or larger layer counts.

The actual promoted Bionic probe retains its six-layer case and adds
sixteen native 32×32 layers. Each receives its own GPU-generated
color; whole-array upload, copy, blit and deferred timeline submit
are followed by every-pixel readback of all sixteen distinct colors.
A separate native 4× MSAA image clear/resolve/readback checks every
layer. The fills use their own bounded command buffer; no recording
quota or memory budget is increased. This is not a claim of 256 layers
or arbitrary per-subresource layout support.

### Descriptor sets: four native sets

The profile now clamps maxBoundDescriptorSets to four. Pipeline layouts
retain ordered descriptor-layout identities, validate aggregate native
per-stage and per-layout descriptor counts, and own references to every
definition. Command buffers keep separate four-entry graphics and compute
binding tables. Partial bind ranges on the same layout preserve the
other entries; changing layout identity conservatively requires fresh
bindings. Every historically bound set stays retained for recording
invalidation. Descriptor work is still synchronous; deferred transfer
submission excludes commands using descriptor sets, and the owner gate
does not permit descriptor mutations during native pending work.

The validator reflects every supported resource by (set,binding,element).
This slice permits up to eight independent plain buffer block variables
with static member accesses, element zero (no shader descriptor arrays
yet). Fragment uniform and compute uniform/storage resources are recorded
as exact validated resource ranges. Compute requires at least one actual
storage write; read-only storage inputs are supported, and overlapping
interface write ranges are rejected. All ranges and the unchanged
16-transfer command budget are validated before native dispatch.
The actual Bionic probe binds four native sets in nonzero suffix/prefix
batches and rebinds one middle set, then dispatches a Vulkan 1.0 shader
using two uniforms at binding 3, storage input/output at binding 7 in
different sets. It verifies four computed floats and unchanged inputs
and guard words. The same SPIR-V is checked by the pinned-validator
reflection test. This does not enable asynchronous descriptor work,
shader descriptor arrays, sampling, or descriptor indexing.

### Descriptor slots: bounded transactions and static descriptor arrays

The per-binding/type count is now bounded by the profile's total slot
limit instead of an independent four-slot cap. Pool declarations are
bounded to maxSets × profile slots with existing eight-set/pool,
eight-pool and 32-live-set quotas. Native layout support is queried
on the same validated layout at creation whenever available.

Large updates translate bounded outer arrays first, calculate payload
size only after checking counts/types against the profile, and allocate
exact heap scratch. Per-destination copy-on-write slot snapshots give
constant-time staged access; copies see preceding writes/copies, no
native mutation occurs before complete validation, and snapshots are
committed with command invalidation once per affected command. Template
payloads are bounded heap scratch; touched slots use a per-layout
boolean table rather than a 32-bit mask. Template offset/stride bounds
remain 64 KiB. No new pending descriptor mutation or async graphics
path is enabled.

The shader profile additionally permits one-dimensional descriptor
arrays of supported plain buffer blocks with constant element and
member indices only. It reflects the declared count and only actual
accessed elements; the pipeline must provide the full declared count
and all elements must be initialized. At most eight accessed elements
and existing transfer/resource quotas still apply. Dynamic/nonuniform
indices, arrays of struct members and descriptor indexing remain
unsupported. Actual 16-slot native layout support, allocation, bulk
write+copy in one call, two-entry sparse template update and separate
GPU dispatches read first/middle/last elements (47/54/61/68 then
87/94/101/108); all input and guard values remain unchanged.

The first larger-slot step raises 16 → 64. Actual native layout
support and create/allocate, full 64-entry write, copy and sparse
template (crossing slot 32) plus first/middle/last shader GPU
readback passed on KosmicKrisp. Existing 16-entry and four-set
tests remain in the promoted probe.

The second step raises 64 → 256. The same real native allocation,
full-slot batch update/copy/template and first/middle/last GPU
readback passed at 256. The physical profile, maintenance3 query,
layout support and creation cap remain one value.

The third step raises 256 → 1024. The real native layout with
1024 storage-buffer descriptors is supported and allocated. The
probe performs a full 1024-entry write and copy in one batch, then
a 1024-entry two-range sparse template update (32 KiB guest
payload, 24 KiB native payload). The native shader accesses entries
0, 512 and 1023 and produces the expected separate results before
and after the template update. All four cardinality probes remain
in the regression suite. The 1024-slot mandatory numerical minimum
is exercised, not a claim of full Vulkan 1.1 descriptor semantics:
the binding count, supported descriptor types, stages, resource
interfaces, indexing and mutation domain remain restricted.

### Sampled texture consumption: first native slice

Fragment shaders may use ordinary float, non-depth, non-arrayed,
single-sample 2D sampled images. After official Vulkan SPIRV-Tools
validation, the profile checks the direct UniformConstant descriptor
load, optional `OpSampledImage` pairing, and `OpImageSampleImplicitLod`
with a float2 coordinate. Opaque values cannot escape the bounded
SSA chain. Combined samplers and separate image/sampler descriptors
are reflected by exact set/binding identities; no descriptor array
or other image operation is accepted in this slice.

The graphics pipeline validates all reflected bindings and actual
native sampled-format capability. Draw recording checks a bound
owned optimal RGBA8 image, 2D single-layer view, initialized content
and SHADER_READ_ONLY layout. It resolves the actual descriptor
sampler and requires normalized noncomparison nearest sampling.
The image is tracked in the same ImageUse list as uploads and
attachment writes, and view/sampler graphics references are retained.
An active attachment cannot satisfy the sampled-image layout contract.
Recording invalidation on descriptor updates and existing synchronous
GPU completion/owner-gate rules remain authoritative; descriptor
graphics are not admitted to deferred transfer submission.

Two real Bionic Vulkan 1.0 modules sample an uploaded 2×2 RGBA8
texture by fragment coordinate. The GPU performs buffer update,
buffer-to-image copy, transfer-to-fragment transition, and draw.
Each readback checks all four quadrant colors at their exact pixel
positions, 288 covered pixels and 736 untouched blue pixels; one
uses a combined sampler and one separate bindings. Linear filtering,
mip/layer subresources, depth sampling, imported PGR1 and other
formats are not part of this first slice.

The second sampler slice allows normalized noncomparison min/mag
linear filters only when the actual optimal RGBA8 format advertises
SAMPLED_IMAGE_FILTER_LINEAR. The public format query exposes that
native intersection. The same four-texel image is sampled with
linear filtering and every covered pixel is compared against
the clamp-to-edge bilinear reference (UNORM rounding tolerance);
over 100 covered pixels must differ from every input texel.

### Bounded texture mip and layer subresource state

Independent native capability query (`native-texture-capability-probe.c`)
on driver ID 28 reports RGBA8 optimal maxMipLevels=16, maxArrayLayers=2048;
linear (transfer-only) reports maxMipLevels=1, maxArrayLayers=1. The
guest raises only ordinary sampled-only optimal RGBA8 texture images
to four mips (and the existing sixteen layers), intersected with
the native image-format query, actual extent and allocation bounds.
Linear, attachments and PGR1 retain their previous single-mip
domain; native linear subresource layout is still level0/layer0 only.

Each multi-subresource texture owns bounded (mip,layer) layout and
definition cells. All previous attachment/linear/PGR1 objects retain
the whole-image identity; the two domains cannot be mixed on one image.
Both barrier ABIs normalize checked ranges including REMAINING counts;
full-subresource clear, buffer/image transfer, copy and nearest blit
validate exact mip dimensions, layer ranges and buffer byte lengths.
ImageUse identities and FIFO projected/retired state include each cell;
native allocation and pending destruction still protect the whole
owned resource. A 2D single-level/layer view carries its exact cell
identity and dimensions. The shader accesses that view only, without
adding explicit LOD, texture arrays, partial uploads or mip-chain
views. Same-image copy/blit remains unsupported.

Actual stock/token fixture creates 16×16, four mips × sixteen layers
(64 cells). A whole-range GPU clear is deferred on a future timeline;
a second command uses the projected cell at mip3/layer15, uploads
four distinct texels and transitions only that cell to shader read.
After actual retirement, mip0/layer0 remains white; mip2/layer14 is
cleared separately and sync2-transferred to verify sixteen magenta
texels. Nonzero mip/layer GPU copy and nearest blit into a distinct
owned texture verify 2×2 and expanded 4×4 pixels. The selected source
cell returns to shader layout and its view is actually sampled,
checking 288 correct pixels and 736 background pixels. No resource,
memory, command quota or PGR1 layout is enlarged.

A further actual graphics regression uploads an ordinary sampleable
color-attachment image, transitions it from shader-read to attachment
layout, clears it magenta in a render pass, ends that scope, and
transitions it back to shader-read. A different framebuffer in the
same native command samples the earlier attachment, verifying 288
magenta pixels and 736 blue background pixels. This tests the valid
attachment-to-sampling dependency without permitting simultaneous
attachment feedback.

### Multiple native color attachments: first two-output slice

The immutable profile clamps maxColorAttachments and
maxFragmentOutputAttachments to the minimum of the actual native
color/output/combined-output limits and the verified profile cap.
Native KosmicKrisp reports 8 color attachments, 8 fragment outputs,
1,048,576 combined output resources. The first guest cap is two.
Synthetic lower-native-limit tests check all three independent gates;
actual shader creation also checks the device's output limit.

RenderPass and RenderPass2 normalize the same ordered color attachment
metadata array, followed by optional depth/stencil and the existing
single-color optional depth resolve. Framebuffers retain every typed
view identity and reject duplicate underlying color images. Dynamic
Rendering uses the same ActiveColor recording and end-of-scope state
helpers, including color resolve for the prior single-color domain.
Each attachment has independent initial/final layout, load/store and
defined-content state; views and image uses are retained through
synchronous GPU completion. Sampling excludes every active color/resolve
identity, not just attachment zero. Batched CmdClearAttachments validates
each distinct color index, clear value and rectangle before native
recording. Pipeline reflection admits only contiguous float vec4 fragment
outputs at locations 0..N-1 matching the render scope and identical
blend attachment states (independentBlend remains disabled).

Multi-color paths are single-sample, single subpass, non-multiview,
ordinary owned attachments, optional existing depth/stencil, no
PGR1, multiple-color resolves or secondary commands. Old single-color
paths preserve multiview, depth resolve, PGR1 and secondary semantics.
No async graphics support or core version promotion is attempted.

The two-color actual Bionic GPU fixture exercises legacy RenderPass,
RenderPass2 and Dynamic Rendering with distinct per-slot CLEAR vs LOAD,
a native depth/stencil attachment and test, a batch of per-color 4×4
clear rectangles, and a real two-output SPIR-V triangle. Each color
attachment independently verifies 288 correct shader pixels, 16
clear-rectangle pixels and 720 background pixels. Token and stock
SMP loader pass all three scopes. Budgets and per-device object quotas
remain unchanged.

The second attachment step raises the verified cap from two to four
for both physical limits. The same real four-output shader fixture
passes all three render-scope ABIs, with four independent color
images, a depth/stencil image, mixed LOAD/CLEAR and one four-color
clear batch. Every attachment checks all 1024 actual GPU pixels.
This meets the numerical four-output/four-color minimum, not the
remaining broader mandatory rendering semantics.

The third step reaches eight, the actual native color/output limit.
All three scope variants create eight distinct 32×32 RGBA8 images,
render eight shader outputs, clear eight independent rectangles and
verify all 8192 readback pixels. The fixture checks that the summed
actual native image/readback memory requirements are at most 2 MiB,
well below the unchanged 64 MiB device budget. Eight images consume
the current eight-image object quota, so the eight-color fixture has
no depth image; two/four retain actual depth/stencil coverage. This
is not an increase to the image or memory quotas. Multi-attachment
depth beyond available object budget, independent blend, MSAA,
multiview, resolves and secondary recording remain separate work.

### Native mip-chain sampling

Ordinary pure texture images now support 2D single-layer views with
multiple of the already-verified four mip levels, including nonzero base
mip and remaining-level-count normalization. The view retains the exact
checked selection; at draw time every visible level must be bound,
defined and in shader-read layout, and all corresponding ImageUse
cells are retained. The native sampler applies finite min/max LOD
clamps and nearest/linear mipmap selection. Linear format capability
is required for linear texel or mip filtering.

After formal SPIRV-Tools validation the profile accepts the ordinary
float2 implicit LOD operation and explicit LOD with the sole Lod
operand, a finite scalar float constant. Native LOD clamp handles
values beyond the view-relative chain (negative and positive).
At this first mip-chain step dynamic explicit LOD and gradients were
not enabled; see the subsequent sampling slice below. Bias, offsets,
gather, texture arrays and depth comparison remain unsupported.

Three actual Bionic shaders sample a native 16×16 texture with four
distinct GPU-cleared mip levels: explicit fractional nearest LOD
selects different levels in each quadrant; explicit linear mipmap
sampling checks the interpolated colors and clamps -1 to minLod=.5
and 8 to maxLod=3; an implicit derivative LOD uses a view beginning
at mip1 with maxLod=1, proving selection of image mip2. Each case
checks 288 exact covered pixels (UNORM rounding tolerance for
interpolation) and 736 untouched background pixels. No image-format,
memory budget or core-version limit is raised.

### Native independent attachment blending

The reviewed base feature snapshot now includes native independentBlend
alongside robustBufferAccess. Both the legacy feature pointer and the
Features2 root use the same validated request policy; only requested,
actually supported bits enter native VkPhysicalDeviceFeatures, and
all unrelated bits remain zero. The logical device retains its
authoritative enabled state. The prior identical normalized
attachment-state requirement remains when independentBlend is disabled.
When enabled, each attachment's blend factors/operations/write mask
is validated independently; dual-source blending and logic operations
are still excluded.

Actual native driver query reports independentBlend=1. The direct
Bionic probe requests it using pEnabledFeatures and stock Android
uses the Features2 root. All three render-scope APIs exercise a
two-output shader: attachment zero blends black with half its existing
destination using a constant-color factor, while attachment one
disables blending and writes red. Both attachments verify all
1024 pixels including 288 distinct shader/blend results, 16 clear
rectangle pixels and 720 background pixels. The old feature-disabled
HAL data-plane path remains in regression. Pure capability tests
check absent host support, disabled requests and unknown base fields.

### Ordinary layered framebuffer attachments

The physical framebuffer layer limit is independently intersected with
the native limit and the verified image-array cap. Ordinary framebuffer
and dynamic rendering scopes support one-mip 2D-array attachment views
with an exact selected layer range; 2D views can select an individual
nonzero layer. Per-mip/layer layout, defined-content and render-use
state now also applies to color and depth/stencil attachments. Legacy,
RenderPass2 and dynamic rendering share the same attachment-use
selection. Ordinary layered clears address the scope-relative range.
The existing multiview path remains limited to its separately verified
six views and exact view mask. Ordinary multi-layer MSAA, resolves,
secondary recording and shader Layer output are not enabled here.

The real Bionic fixture uses two 32×32 color attachments and depth,
with sixteen layers, mixed LOAD/CLEAR, native triangle draw to default
layer zero and a partial four-layer clear. A second scope selects only
the last layer with a 2D view and uses the independent depth state.
Readback checks every pixel in both attachments across every layer.
Memory and object budgets are unchanged.

The next verified step raises the ordinary image-array and framebuffer
limits from sixteen to thirty-two, still intersected with both native
limits. The real two-color/depth fixture repeats all three render-scope
variants for 32 layers, including last-layer independent draw and full
readback, with summed native allocation requirements no greater than
2 MiB. Multiview and memory budgets remain unchanged.

The subsequent 64-layer step repeats the same ordinary array and
layered framebuffer GPU tests, for all 64 layers of the two color
images and independent depth attachment. The fixture remains within
2 MiB of actual native allocation requirements; the default device
and session memory budgets remain unchanged. This is a numerical
increase only, not support for arbitrary layered shader stages or
the full 256-layer core minimum.

### Standard vertex Layer and ViewportIndex output

KosmicKrisp reports native `VK_EXT_shader_viewport_index_layer` spec
version 1 (and both promoted Vulkan 1.2 output features). The guest
advertises the standardized extension only when that actual native
extension is enumerated and the trusted validator is available.
It is enabled on the native logical device only when requested by
the guest. The Vulkan 1.0 guest shader environment accepts the
corresponding standard SPIR-V capability/extension only for the
enabled device; the core 1.2 feature chain is not advertised.

The bounded vertex profile accepts direct scalar constant Layer
writes within the verified framebuffer limit, and ViewportIndex=0
(the existing single viewport). The official validator establishes
valid SPIR-V; the profile additionally requires an unconditional
single-block store, no output pointer escape, and a single entry
function. The reflected layer index remains with the native pipeline;
pipeline creation rejects multiview and multisample Layer pipelines,
and binding checks the selected framebuffer/rendering layer count.
Geometry/tessellation, dynamic Layer, multiple viewports, and their
broader shader interfaces remain unsupported in this profile.

An actual SPIR-V vertex shader writes Layer=3 and ViewportIndex=0.
All three real GPU render-scope APIs draw into that nonzero layer of
a 16-layer two-color/depth image set; every other layer retains
its independently initialized background/clear content. The normal
64-layer default/last-layer draw test remains separate. The formal
validator test checks that the extension-disabled shader is rejected
and that the enabled shader reflects its actual Layer/ViewportIndex.
No private ABI, core version change, backing ABI or memory budget
change is involved.

### Dynamically computed LOD and texture gradients

The same officially validated fragment-only normalized 2D sampling
profile now accepts an explicit Lod operand whose reflected type is
float32 (including GPU-computed values), or the sole Grad operand pair
with two float2 values. Finite literal LODs remain checked. Runtime
floating-point values are evaluated by the native shader/sampler,
not interpreted as addresses or integer resource indices; the existing
finite native sampler clamp and image-view level bounds apply. Every
visible image level must still be bound, defined, shader-readable and
retained for the draw, regardless of the selected level. This does
not promise defined pixel values for nonfinite texture coordinates or
gradients. The SPIR-V instruction mask remains strict: no offsets,
bias, sparse, gather, comparison, arrays or other image operand forms.

Two additional actual Bionic shaders compute the quadrant level from
FragCoord at runtime and issue a single textureLod or textureGrad.
The latter derives the explicit gradient vectors from exp2 of the
computed level. Both select the four distinct native GPU-cleared
mip colors, checking all 288 triangle and 736 background pixels.
The existing constant LOD, interpolation/clamp and implicit derivative
cases remain in the same regression. A formally validated
textureLodOffset fixture is still rejected by the profile. No new
extension, feature, version, resource limit or memory budget is exposed.

### Ordinary array/framebuffer minimum, first step

The ordinary caps rise from 64 to 128 after actual native
RenderPass, RenderPass2 and dynamic-rendering draw, layer-relative
four-layer clear and final-layer 2D view/depth tests. Both color
images are read back and every pixel of every layer is checked.
The fixture prechecks each native allocation requirement against
a combined 4 MiB test budget before allocation. This is below the
unchanged 64 MiB device limit. Multiview remains six views.

The second step repeats all three real GPU render-scope variants
at 256 layers, including clear rect layers 128..131 and draw to
native 2D view of layer 255, with independently initialized depth.
The total actual native allocation requirements are prechecked
against 8 MiB. Token and stock SMP loader both validate every
color pixel (two 32×32 attachments × 256 layers). The numerical
ordinary image-array and framebuffer layer limits now reach 256;
this does not establish broader layered-MSAA or shader-stage
semantics, nor overall core 1.1 support.

### Native allocation cardinality with independent backing headroom

A native allocation count includes both guest allocations and the
bridge's own Vulkan backing allocations. The physical profile reserves
up to sixteen native slots (at least one guest slot remains on a
synthetically small host count); its advertised guest count is
clamped to the remaining native headroom. The ledger independently
bounds guest and backing counts and their combined native count.
A host with fewer than two backing slots cannot advertise the
native-buffer import path, which needs two native allocations. None
of these changes modify the PGR1 layout, epoch or byte budget.

KosmicKrisp driver ID 28 (Mesa 26.2.7, Apple M5 Max, Vulkan 1.4.354)
again reports 4096 native device allocation slots. The 512-slot
step leaves the 1024-object container quota and 64/256 MiB byte
budgets unchanged. A fresh device can reserve all 512 guest slots
and sixteen backing slots within that independent quota.

The opt-in limits fixture allocates all 512 separate 16 KiB native
allocations (8 MiB), releases and reallocates half with distinct live
handles, then while all 512 are live binds three native buffers to
the first, middle and last allocations (including replacements).
Three actual GPU fills, synchronization and mapping verify 3072
distinct output words, and all buffers/allocations are destroyed.
Token and stock SMP loader pass. Pure ledger tests fill backing
reservations before the entire advertised guest count, including
synthetic lower native counts; separate-device and byte quotas
remain enforced. The existing in-flight close fixture remains
bounded at 256 live allocations, independent of the advertised cap.

The next tested count is 1024 separate 16 KiB allocations (16 MiB).
The container object quota is now 2080, sufficient for two full
1024-guest/16-backing device profiles while still bounding aggregate
objects; this is independent of the unchanged byte budgets.
The synthetic ledger fills both complete profiles, observes the
aggregate limit on a third, releases one slot and retries. This
is a policy test, not concurrent native stress. Single-device
native token and stock SMP runs fill the actual advertised count,
recycle half, bind and fill/read back first/middle/last, and free
every allocation. The existing maximum-size and byte-exhaustion
test still runs separately at its established 64 MiB peak.

The 2048-guest-slot step was verified only after rechecking actual
native 4096-slot capability and available host memory (64 GiB RAM,
more than 17 GiB free pages at 16 KiB/page). Its single-device
fixture holds 2048 × 16 KiB = 32 MiB of actual native allocations,
with the same replacement/first-middle-last GPU lifecycle checks.
The token and stock SMP loader runs both complete. The independent
container object quota is 4128 (two full 2048+16 profiles), with
the same simulated quota and release/retry test. No four-device
full-count stress or larger per-resource allocation is performed.

4096 remains a numeric blocker: the actual native limit counts
bridge-owned allocations as well. Reserving the sixteen internal
slots on this driver would cap the guest at 4080 even if that
many were verified; 4096 × 16 KiB would also consume the entire
existing device byte budget before backing allocations. Neither
4080 nor 4096 is advertised or exercised here. Vulkan core version,
32 MiB per-allocation cap, 64/256 MiB byte budgets and shared backing
ABI remain unchanged.

### Typed multiple vertex attributes and bindings

The vertex stage now reflects explicit location and component count
for ordinary float32 vec2/vec3/vec4 attributes, with no input pointer
aliasing. Pipeline creation snapshots bounded native binding and
attribute descriptions, requires a matching type/location for each
shader input, checks native VERTEX_BUFFER format support, unique
locations/bindings, per-vertex rate, alignment and byte extent inside
stride. At this first step the native device limits were intersected
with four attributes, four bindings, stride 256 and aligned attribute
offset 248 (superseded by the vertex minima slice below). The three
initial reviewed native formats were also queried through the guest format APIs.

Per-binding host state retains typed buffer tokens and checked offsets;
partial and batched vkCmdBindVertexBuffers calls snapshot all arrays
before native recording. Each draw tracks the byte envelope of all
attributes fetched from each binding and retains the exact allocation.
Reset and secondary execution invalidate all binding state. Indexed
draw continues validating the coherent index snapshot before upload.
No arbitrary guest pointer enters native code, no instancing rate,
integer/packed format or additional vertex stage feature is enabled.

An actual Bionic shader consumes four float vector inputs (vec2/vec3/
vec4/vec2). One fixture binds four separate buffers in one call;
the indexed fixture uses two unordered sparse bindings, interleaved
attributes, nonzero binding and attribute offsets, separate partial
bind calls and nonzero uint16 firstIndex. Both render the expected
288 foreground and 736 background pixels. Token, stock SMP and
native 1.1-ceiling HAL paths pass, using the same native shader
compiler and official SPIRV-Tools validation.

The next vertex slice supports bounded ordinary triangle lists in
attribute-driven pipelines (up to 1024 vertex elements, 3072 indices,
one indexed draw per command), with nonzero firstVertex/firstIndex
and signed base vertex. Procedural shaders that index a built-in
three-element array retain the original 3/0 draw restriction.
Indirect commands keep their earlier fixed three-element argument
profile. maxDrawIndexedIndexValue is clipped to 1023.

Recording computes the common available vertex capacity of every
bound stream from its actual buffer size, binding offset, stride
and attribute byte extent. It retains conservative resource envelopes
for lifetime/GPU-write overlap protection. On submit the coherent
index snapshot is checked as uint16/uint32, including signed
base-vertex arithmetic and each effective index against that
capacity. Only the actual min..max fetched interval of each stream
is uploaded; the identical index snapshot is uploaded last.
GPU-produced or noncoherent/unmapped index buffers remain outside
this profile; no guest-controlled native address is accepted.

The four-buffer test now actually uses firstVertex=2. The sparse
interleaved binding fixture uses raw indices 5,3,4, baseVertex=-1,
and actual vertex slots 4,2,3. Both real native pixel oracles pass
under token, stock SMP and 1.1-ceiling KHR/HAL. The previous uint16,
uint32, indirect and conditional invalid-domain direct probes still
pass. Pure range tests cover signed base, sparse/reordered indices
and per-stream/truncated-range rejection.

### Smooth typed varying interfaces and textured indexed mesh

The officially validated shader metadata now reflects standalone
ordinary float32 scalar/vec2/vec3/vec4 user interfaces by location.
At this first step vertex outputs and fragment inputs were limited to
four locations and the lesser of the 16-component profile / actual
host component limits (superseded by the vertex minima slice below). Pipeline creation checks exact type/location for
every consumed fragment input; unused vertex outputs are legal.
Default smooth interpolation is performed by the actual Vulkan
rasterizer. At this first smooth-only step Flat and NoPerspective were not
exposed (see the subsequent interpolation slice). Centroid/sample,
component-packed, integer/matrix/array and interface block varyings
remain excluded.
The previously reviewed Flat decorations on multiview/device-index
builtins remain separate and cannot activate user flat varyings.

The shader policy permits direct typed loads/stores and validated
constant scalar-component access chains on these user interfaces,
with no pointer alias/escape. Each declared vertex varying must have
all components written in the module. The normal checked shader
and resource profile still applies; no vertex-stage descriptor or
additional unbounded memory-access domain is added.

An actual indexed mesh uses four vertices in two independent sparse
interleaved bindings at nonzero offsets, six uint16 indices and
negative base vertex. Its vertex shader emits four smooth varying
locations (scalar, vec3, vec2, vec4); the color fragment consumes all
four and every covered pixel is compared against its analytic
interpolated RGB value (576 pixels, UNORM rounding tolerance).
A separate fragment samples the uploaded nonuniform native 2×2
texture from interpolated mirrored UV, verifying four distinct
144-pixel quadrants, not a FragCoord-generated texture coordinate.
Both fixtures verify every other pixel remains the 448-pixel
background. Token, stock Android SMP and native 1.1-ceiling HAL
all pass with real KosmicKrisp GPU rendering. An individually
valid incompatible fragment vec3/vertex vec2 interface is rejected
at graphics pipeline creation before native pipeline dispatch;
the reflection tests also check missing/extra locations and host
component limits. The guest core version and PGR1 stay unchanged.

### Multiple independently recorded indexed draws

A bounded command now records up to four indexed draws as separate
typed index/fetch records, subject also to the existing transfer and
recording-operation quotas. The pipeline/buffer bindings at each
draw are captured, not re-read from the last binding state at submit.

The submit path snapshots and validates every index range before
uploading its actual fetched vertex envelope. Two draws can share
or overlap the same allocation's index bytes: all overlapping
snapshots must agree, and every checked index payload is published
after the vertex uploads. Indirect argument ranges remain disjoint
from every index snapshot. Command reset clears all records; the
existing synchronous graphics submission and native resource
retirement constraints remain unchanged.

Real Bionic two-draw fixtures use two independent pairs of vertex
buffers and either distinct index ranges/base vertices or shared
indices. A four-draw fixture uses the same two buffer pairs with
independently rebound offsets, one shared index range and four
distinctly colored quadrants. All 576 rendered and 448 background
pixels are checked by token, stock SMP and 1.1-ceiling native HAL.
Pure overlap tests cover identical, partial, disjoint and inconsistent
snapshot bytes. No memory or transfer budget is increased.

### Native normalized packed vertex fetch

The vertex format table now separates SPIR-V float vector width from
native buffer byte extent and component alignment. In addition to
the three reviewed SFLOAT formats, it supports R8G8B8A8_UNORM,
R8G8B8A8_SNORM and R16G16_UNORM when the actual physical device
reports VERTEX_BUFFER support for that exact format. RGBA8 retains
its previous image and texel capabilities and now also advertises
the independently verified native vertex feature. Other formats
remain excluded; no integer shader attribute support is implied.

Binding/attribute/stride validation uses the actual format extent and
alignment. Native binding offsets are captured without imposing a
float-only alignment; each draw checks the corresponding pipeline
binding's required maximum component alignment. The fetched interval
therefore accounts for packed bytes rather than the expanded float
values. The native driver performs normalization, with no CPU shader
or vertex conversion.

KosmicKrisp reports bufferFeatures=0x58 for all three normalized
formats. The actual indexed quad uses float positions mixed with
16-bit normalized UVs, plus a distinct byte-aligned RGBA8 UNORM/SNORM
stream with odd 11-byte stride and binding offset 3. The native
shader consumes these as float vectors and computes normalized
RGBA values (including a negative SNORM component). Every one of
576 covered pixels and 448 untouched background pixels is checked.
Token, stock SMP and 1.1-ceiling native HAL pass. The direct test
also rejects an aligned, standalone-supported vec2 format paired
with the vec4 interface. Pure tests distinguish format feature bits
even when their SPIR-V vector widths match.

### Native instance-rate vertex bindings

The core INSTANCE input rate (divisor one) is now supported on
ordinary attribute-driven pipelines. Native binding descriptions
retain the validated per-vertex/per-instance rate. Direct draws
compute separate checked fetch envelopes from firstVertex/vertexCount
and firstInstance/instanceCount; indexed draws calculate common
vertex capacity only across vertex-rate streams and stage the exact
instance-rate intervals independently of each draw's validated index
snapshot. Packed format alignment and allocation/lifetime checks
apply to both rates.

The ordinary draw profile permits up to sixteen instances per draw,
with firstInstance and the final instance element bounded to the
1024-element domain. Attribute shaders may consume the genuine
native InstanceIndex as a scalar value. If an aggregate access
uses the previous zero-index proof, its reflected RequiresInstanceZero
still requires firstInstance=0/count=1. VertexIndex procedural proofs,
multiview (six views), indirect argument profile and synchronous
graphics submission are unchanged. No instance-rate multiview
pipeline, adjustable vertex divisor, indirect firstInstance
feature, arbitrary count or new extension is advertised.

Real indexed and non-indexed meshes both bind an independent
INSTANCE stream with float2 translation and packed RGBA8 color,
draw three instances from firstInstance=2, and render three
distinct 128-pixel quads with 640 untouched background pixels.
The fragment alpha checks the actual native InstanceIndex (2,3,4),
not just the fetched vertex data. The non-indexed variant also uses
firstVertex=2. Token, stock Android SMP and native 1.1-ceiling HAL
pass. Official validation tests reflect the ordinary instance
shader and a legal attribute shader using an aggregate InstanceIndex
zero proof; the bounded draw policy tests preserve that restriction.

### Core triangle strip and fan topology

Native graphics pipeline metadata now retains the requested core
triangle topology. Triangle list keeps its complete three-element
count rule; strip and fan accept bounded counts of at least three.
Ordinary attribute-driven indexed and non-indexed draws share the
existing exact fetch/instance and checked coherent snapshot rules.
Procedural three-element shaders and indirect commands retain their
previous triangle-list restriction. Primitive restart remains off
in this slice. Adjacency/patch topologies are not enabled.

Triangle strips are core; triangle fans are accepted only after a
successful native extension enumeration establishes that the host
is not a portability-subset implementation (which may omit fans).
The measured KosmicKrisp has no VK_KHR_portability_subset. Real
non-indexed triangle strip and indexed fan fixtures each render the
same four-vertex quad, validating all 576 interpolated foreground
and 448 background pixels on native token, stock Android SMP, and
1.1-ceiling HAL. No new guest feature/version or budget is exposed.

### Core unit-width lines and unit-size points

The ordinary attribute pipeline now supports core line list/strip
and point list with native unit line/point capability (the actual
limit ranges must contain one). The guest advertises only range
[1,1] for these operations; wideLines and largePoints remain
disabled. Line rasterization retains the native default/non-strict
behavior. Point-list pipelines require reflected explicit PointSize=1
from the validated vertex module. Both standalone and gl_PerVertex
member forms are constrained to a direct constant-one store with
a single entry block; no larger or dynamic point size, pointer
escape, geometry feature, point coordinate, MSAA or multiview
small-primitive pipeline is introduced.

Real Bionic line list draws two horizontal unit-width segments;
indexed line strip draws a connected horizontal/vertical shape.
Every interior pixel and the complete outside region are checked,
allowing only the native non-strict endpoint convention. A real
point-list fixture draws four exact single-pixel points and
verifies the remaining 1020 pixels. Stock SMP, token and native
1.1-ceiling HAL pass. The previous rejected point-size fixture
now explicitly requests unsupported size two.

### Core indexed primitive restart

Pipeline metadata preserves the requested actual primitiveRestartEnable,
only for native line strip, triangle strip and triangle fan. List,
adjacency, patch, custom restart values and indirect changes are not
enabled. Non-indexed draws retain their topology count rules.

Each indexed draw snapshots its own restart state. The fixed uint16
0xffff or uint32 0xffffffff marker is recognized before signed base
vertex and max-index arithmetic. Every other index still passes the
existing per-stream capacity proof. Empty/repeated/incomplete segments
are legal; if all values are restart markers, no vertex payload is
uploaded and the actual native indexed draw still executes. Shared
coherent index snapshots must still agree, independently of how each
draw interprets its index width/restart state.

Actual Bionic native uint16 triangle strip and uint32 fan draw two
disjoint quads with leading, repeated, trailing markers and an
incomplete one-vertex segment. Each case verifies 384 foreground
pixels, the central gap and 640 total background pixels. Native
uint16 line-strip restart verifies two separate scanlines; an
all-marker strip verifies 1024 untouched background pixels.
Token, stock SMP and 1.1-ceiling HAL pass all four variants.

### Flat and NoPerspective float varyings

The reviewed float32 scalar/vector user interface now reflects the
standard Flat and NoPerspective decorations in addition to default
smooth interpolation. A decoration must apply to a standalone
vertex output or fragment input; the previous reviewed builtin
Flat domains remain separate. Invalid/conflicting decorations
and unsupported centroid/sample, integer, block/array/matrix or
component-packed interfaces remain excluded.

In monolithic graphics pipelines Vulkan stage interface matching
does not require interpolation decorations to match. The fragment
input controls actual interpolation, while type and location still
match exactly. See the official [shader interface matching rules](https://docs.vulkan.org/spec/latest/chapters/interfaces.html)
and [fragment interpolation rules](https://docs.vulkan.org/spec/latest/chapters/shaders.html).
The native shader binary retains its original decorations; no
guest-side or C# interpolation is substituted.

Actual GPU fixtures use a triangle with clip W values 1, 2, 4
and three scalar outputs consumed as Flat, NoPerspective and smooth.
The foreground oracle compares the provoking first vertex value,
affine barycentric interpolation, and independently computed
perspective-correct interpolation in three different color channels
for all 288 triangle pixels; all 736 background pixels are checked.
One producer omits interpolation decorations, the other declares
Flat/NoPerspective and uses an indexed draw. Both actual native
token, stock Android SMP and native 1.1-ceiling HAL pass.
No optional feature, extension, core version or quota is raised.

### Native 2D-array texture sampling

The validated Shader capability now accepts floating, non-depth, normalized,
single-sample 2D array textures as well as ordinary 2D textures. Reflection
retains the image dimensionality as the required Vulkan view type for each
combined or separate image/sampler descriptor. An array view can expose
multiple mip levels and a nonzero base layer. The resource gate requires an
owned bound RGBA8 optimal image with native sampled-image format support,
native filtering support where requested, and every selected mip/layer cell
defined and in shader-read layout. The cells are individually retained by
command tracking; cells outside the view do not need to be defined. Array
indices and LOD are native floating sample coordinates, not guest memory
offsets. No descriptor-indexing capability is enabled.

The combined and separate native GPU probes allocate four layers and four
mips, clear only layers 1–2 and mips 1–2 to four unique colors, then sample
a view starting at layer 1 / mip 1 with runtime layer and LOD selection.
Both verify all 288 foreground pixels against the view-relative four-color
oracle, plus 736 background pixels. Direct token, stock Android SMP and
four concurrent HAL lifetimes with native 1.1 ceiling all pass. The existing
resource caps and Guest core version are unchanged.

### Native cube texture sampling

A cube-compatible image is an owned, optimal, square RGBA8 sampled texture
with at least six layers, one sample and the actual cube-compatible native
image creation flag. Both legacy and Properties2/KHR image format queries
forward that flag and intersect the native result with the verified guest
profile (512-pixel cube side, up to four mip levels, existing allocation and
layer bounds). Image creation repeats the same query, checks native memory
requirements, and retains the flag on the typed object. Cube views select
exactly six layers of this image and can select multiple levels. They cannot
be render attachments; ordinary 2D/array views retain their existing
attachment rules. Cube arrays, depth/compare sampling, imported resources,
and cube-compatible color-attachment allocation remain outside this slice.

SPIRV-Tools legality remains authoritative. Reflection accepts a non-array
Cube dimension, three-component direction, ordinary implicit/explicit LOD,
and three-component Grad operands; the exact descriptor-view identity and
all six faces of every visible mip are checked and retained at draw time.
The native GPU decides major-axis face selection and filtering. No
imageCubeArray or other new optional feature is enabled.

The GPU fixture uses a 512x512 six-face, four-mip image, initializes only
view-relative levels 0/1 (physical levels 1/2) with twelve distinct native
clear colors, then samples positive and negative X/Y/Z directions with
runtime LOD selected per pixel. Each face/level pair is represented in
the 288 foreground pixels; all 736 background pixels remain blue.
Direct token, Android stock SMP and four concurrent HAL lifetimes at the
native 1.1 ceiling pass, including the actual promoted image format query.
The 512 cube-side cap is now explicit (previously inherited an unverified
native property) and remains below the core minimum. No budget or core
version increase is claimed.

### Native normalized sampler address modes

The pre-existing native sampler create path already accepts the four core
address modes for normalized coordinates (repeat, mirrored repeat, clamp
to edge, clamp to border). The sampled-float profile still requires
noncomparison sampling and a compatible floating-point border color when
a border mode is used. No shader-side coordinate rewriting or fake native
sampler is needed. Unnormalized coordinates, optional mirror-clamp-to-edge,
anisotropy and integer/compare texture consumption remain outside the
profile.

The new real GPU probes upload the same four distinct RGBA8 texels and
sample negative (U=-.25), in-range (U=.75 / V=.25), and greater-than-one
(V=1.75) normalized coordinates. For each mode a separate native sampler
and draw verifies every one of the 288 covered pixels against the
address-specific texel oracle (opaque white border plus a non-border
control for clamp-to-border); all 736 background pixels remain unchanged.
Direct token, stock Android SMP and four concurrent 1.1-ceiling HAL paths
pass. This is verification of existing native semantics, not a new
optional feature advertisement.

### Owned RGBA8 sRGB textures (format inventory)

An independent native diagnostic (driver ID 28) queries format features and
image properties for RGBA8 UNORM/sRGB, BGRA8 UNORM/sRGB and ETC2/ASTC/BC.
On the tested KosmicKrisp driver the four ordinary formats report optimal
feature mask 0x1dd83 and sampled+transfer+color-attachment image queries
succeed. Native ETC2, ASTC LDR and BC feature bits are all true, but the
bridge does not advertise the compression families. Representative native
compressed formats (147, 151, 157, 133, 137) give optimal mask 0x1d401
and single-sample sampled+transfer images; attachment queries fail as
expected. This is host inventory, not guest capability exposure.

The first additional ordinary texture is VK_FORMAT_R8G8B8A8_SRGB:
the bridge caches actual optimal features by reviewed format rather than
using RGBA8 UNORM feature bits across formats. Format and image-format
queries, image allocation, typed view identity, sampling and full-cell
buffer copies use the actual selected format. The currently supported
extra-format domain is owned optimal sampled/transfer with one sample;
linear tiling, cube flag, color attachments and blits remain gated off.
Native sRGB decoding performs RGB conversion; alpha remains linear.

The Bionic fixture uploads four distinct encoded RGBA texels (including
32/64/128/192/224 values and varying alpha), copies all bytes back
unchanged through a native buffer, then samples the texture in a normal
fragment shader. All 288 foreground pixels match the sRGB-to-linear
oracle within one byte; all 736 background pixels remain unchanged.
Both legacy and promoted image-format queries and token, stock SMP,
1.1 ceiling four-concurrent HAL paths pass.

### Owned BGRA8 UNORM and sRGB textures

The same immutable per-device actual format capability table now covers
VK_FORMAT_B8G8R8A8_UNORM and VK_FORMAT_B8G8R8A8_SRGB. Byte layout is not
rewritten: native image upload, raw transfer readback and native sampling
all use the original format; the shader receives native RGBA values from
the stored BGRA bytes. The sampled format profile does not change PGR1
or imported image support. The extended fixture validates both channel
order (unequal B/R values) and sRGB conversion / unchanged alpha with
288 foreground pixels and byte-exact raw roundtrip for each additional
format. Both legacy/promoted queries, stock SMP and the concurrent
native 1.1-ceiling HAL fixture pass.

### First individual compressed sampled format: ETC2 RGB8 UNORM

The real driver supports all three compression family feature queries, but
the guest still reports all three bits false and rejects a request to
enable them. Vulkan explicitly permits querying individual format
properties even without enabling the corresponding family feature
([VkPhysicalDeviceFeatures](https://docs.vulkan.org/refpages/latest/refpages/source/VkPhysicalDeviceFeatures.html)).
The bridge exposes only VK_FORMAT_ETC2_R8G8B8_UNORM_BLOCK in the compressed
domain, and only to the extent supported by the actual native format and
image-format queries. No ASTC, BC, ETC2 alpha/EAC family coverage, render
attachments, clears, blits, linear tiling or cube-compatible compressed
images are claimed.

Copy footprint validation shares one reviewed format table. ETC2 RGB8 uses
4x4 blocks of 8 bytes; full mip edge extents round up to a block. Offsets
must be block-byte aligned; nonzero upload row length/image height are
checked against extent and block alignment. Checked row/slice/last-byte
arithmetic rejects overflow and row-byte pitch above INT32_MAX, followed
by existing buffer/allocation range validation. Upload staging covers the
exact enclosing footprint; readback stays tight so untouched padding is
not overwritten by staging. Both legacy and Copy2 use the same helper.
Image definition, layouts, and retirement remain per mip/layer cell.

The Bionic probe uploads native ETC2 constant-color blocks to a 7x5 base
mip using byte offset 8 and a 12-texel padded row, and to its 3x2 edge mip
at offset 56. It copies both mips back tight, checks all five original
compressed words, and samples five distinct decoded colors (every base
quadrant and the small mip), 288 foreground/736 background pixels.
Token, stock SMP and four concurrent HAL paths under a native 1.1
ceiling pass. The format queries succeed while the three guest
compression feature bits remain false. No budget or version increase.

### Ordinary owned sRGB and BGRA color attachments

The additional three ordinary color formats now also support optimal
single-sample color attachments. The native image-format query and actual
per-format COLOR_ATTACHMENT bit gate creation and render-pass/pipeline
validation; blend state is checked using each slot's actual
COLOR_ATTACHMENT_BLEND bit, not the RGBA8 UNORM property. Only the
existing RGBA8/native-buffer presentation domain permits PRESENT layout.
Compressed formats are excluded, and extra-format MSAA, blits, cube and
linear tiling are not added.

Legacy RenderPass and RenderPass2 share canonical attachment metadata
that includes the exact format; framebuffer creation checks each typed
image format against its slot before forwarding. A dynamic-rendering
scope records actual format identity per slot from owned views, and
graphics pipeline binding compares those identities to the validated
pipeline's ordered format array. Layout/content ownership, per-cell
tracking, same-image exclusion and retirement remain unchanged.

The native GPU probe pairs RGBA8 UNORM with each additional format in
all three render-scope ABIs. It exercises transfer clear, LOAD/STORE,
fragment outputs with independent intermediate linear values and alpha,
CmdClearAttachments and raw copy to buffer. Per attachment all 1024
pixels match: 288 drawn, 16 rect-clear, 720 background, using independent
linear-to-sRGB encoding and byte-channel order oracles with one-byte
quantization tolerance as needed. Direct fixtures additionally reject
swapped mixed-format framebuffer views before native creation. Legacy
and promoted format queries confirm the new color attachment domain,
while ETC2 color attachment remains rejected. Token, stock Android SMP
and four concurrent native 1.1-ceiling HAL lifetimes pass.

### ETC2 RGB, punchthrough alpha and RGBA8 variants

The independent native diagnostic queries each ETC2/EAC format; actual
KosmicKrisp reports optimal features 0x1d401, single-sample sampled and
transfer image queries succeed, and compressed attachment queries fail.
The production format inventory is now an explicit table of format,
block width/height and bytes rather than a special case for RGB8. The
same checked footprint, typed ownership, native per-format capability
lookup, and per-cell definition/layout/retirement are used for all six
ETC2 RGB, RGB+A1 and RGBA8 UNORM/sRGB formats. Family feature bits remain
false. In particular the guest still does not implement compressed blit
source semantics required for the complete textureCompressionETC2
feature.

The test-only fixture generator uses the published Khronos Data Format
Specification, chapter 22: constant individual/differential subblocks,
opaque/nonopaque punchthrough selectors, and EAC alpha blocks with zero
multiplier. All formats upload padded base mip blocks at nonzero offsets,
use actual KHR Copy2 for the smaller 3x2 edge mip, and read all five blocks
back byte-exact (legacy and KHR paths). Native fragment sampling verifies
all five colors, including transparent alpha=0, varying alpha, and
intermediate nonlinear sRGB channels (one-byte quantization tolerance).
Every format checks 288 foreground and 736 background pixels. Token,
stock SMP and four concurrent 1.1-ceiling HAL lifetimes pass, along with
the pure block-size/alignment tests.

### EAC R11 and R11G11 UNORM/SNORM

Four EAC formats complete the ten-format ETC2/EAC individual-format
sampling inventory. R11 uses 4x4/8-byte blocks; RG11 uses 4x4/16-byte
blocks with the R block preceding G. Both signed and unsigned formats
retain exact native view format and use the same checked block footprint,
upload/readback and authoritative per-cell image state.

The fixture uses base codewords, table 0 and multiplier 1 to produce five
distinct legal 11-bit values per format. Its independently calculated
oracle also checks default G/B/A components for R11 and B/A for RG11.
For SNORM a real validated fragment shader maps signed R/G to [0,1]
before conversion into the UNORM render target, distinguishing negative,
zero-near and positive values rather than losing the sign to clamping.
Each format verifies the five raw compressed blocks and all 288
foreground pixels plus 736 background pixels using legacy base copy
and KHR Copy2 edge mip. Token, stock SMP, native 1.1 ceiling four
concurrent HAL lifetimes pass.

The complete feature bit remains disabled: individual sampled formats
are supported, but compressed blit-source and the whole standard
textureCompressionETC2 requirement have not been implemented/verified.

### ASTC LDR 4x4 and 8x8 individual formats

The native driver inventory confirms separate support for
VK_FORMAT_ASTC_4x4_UNORM_BLOCK, VK_FORMAT_ASTC_4x4_SRGB_BLOCK,
VK_FORMAT_ASTC_8x8_UNORM_BLOCK and VK_FORMAT_ASTC_8x8_SRGB_BLOCK
(optimal features 0x1d401, sample/transfer image queries succeed,
color-attachment queries fail). The explicit layout table adds these
four formats with 16-byte blocks and their distinct 4x4 or 8x8 texel
geometry. The checked footprint and existing resource-range validation
therefore use the correct row/height divisibility, block-byte offset,
slice stride and edge rounding. Nothing assumes adjacent ASTC formats
are supported: other ASTC footprint sizes, HDR, compressed render
attachments, compressed blit, cube and padded readback remain excluded.

The test generator builds legal 2D LDR constant-color void-extent blocks
according to chapter 23 of the
[Khronos Data Format Specification](https://registry.khronos.org/DataFormat/specs/1.4/dataformat.1.4.html).
The native GPU performs the actual ASTC decoding; the bridge never
decodes or substitutes fixture data. For 4x4 the probe uses 7x5 / 3x2
mips, for 8x8 15x9 / 7x4. Each base mip uses a three-block padded row and
nonzero offset; the edge mip is uploaded/read using KHR Copy2. Five
different intermediate RGB and alpha values check both UNORM and sRGB
decoding and exact raw block roundtrip. All 288 foreground and 736
background pixels are verified per format, with one-byte quantization
tolerance. Token, stock Android SMP, four concurrent HAL lifetimes
under a native 1.1 ceiling all pass. The pure tests also verify
8x8-specific alignment and rejection of unreviewed ASTC enum values.

The test-only fixture source is deterministic: run
`python3 tests/vulkan/shaders/compressed-fixtures.py --check`.
All 14 individual compressed formats are covered by the combined
fixture. Neither the complete ETC2/EAC nor ASTC LDR family feature bit
is advertised, and the guest core version, allocation budgets and
PGR1 layout/epoch contract remain unchanged.

### Compressed same-format image copies

The existing full same-format native image copy now also supports
block-aligned subregions of reviewed compressed images. Both source and
destination texel offsets, extent and terminal block exceptions are
validated independently against the selected mip and fixed block geometry.
The command tracks the exact mip/layer cells; source cells must be defined.
A partial destination overwrite requires already-defined content, so it
never marks uninitialized cells as entirely safe for later reads. Same
image, aliased allocation, different format reinterpretation, cross
queue and arbitrary partial image upload remain outside this slice.

Across all current fourteen compressed formats the actual GPU probe
initializes a destination layer with different blocks, overwrites just
the terminal partial block at a nonzero aligned offset, copies a whole
base mip into another layer and uses KHR CopyImage2 for a sub-block edge
mip into a third layer. Tight GPU readback verifies nine compressed
blocks exactly, including preservation of the untouched three blocks.
The same command returns the sampled source to its prior layout before
the existing pixel test. Direct token, stock SMP, 1.1 ceiling four
concurrent HAL probes and deterministic region-alignment tests pass.

### Native compressed source blit and family capability gate

The standard [mandatory format tables](https://docs.vulkan.org/spec/latest/chapters/formats.html)
and [base feature definitions](https://docs.vulkan.org/spec/latest/chapters/features.html)
require sampled image, linear sampling and blit-source capabilities on
every member of a reported ETC2/EAC or ASTC LDR family. Geometry and
block byte sizes are from the fixed Vulkan-Headers format registry
(revision 6802bb4733b63ed5efd3adb308a6c885ef180ea1). The actual native
KosmicKrisp format flags include all three bits on the fourteen formats
reviewed so far. Guest format properties now intersect BLIT_SRC with
the actual native flags; the new command domain forwards genuine
native blit from an owned optimal compressed image into an owned optimal
RGBA8 UNORM target, with nearest or linear filter (linear requires the
source format's actual linear bit). Full mip/layer selections, layout,
definition and owner/alias validation are shared by legacy and KHR
Copy2. No compressed destination or raw PGR1 path is added.

For each reviewed format the GPU probe expands a nonuniform base mip
horizontally into a three-layer RGBA8 image: native nearest, KHR linear
(with actual across-block interpolation), and native linear from a
smaller edge mip. Every output pixel is checked against a decoded and
filtered color oracle, including signed EAC clamping and alpha/sRGB
conversion. All fourteen formats pass in direct token, stock SMP and
four concurrent 1.1-ceiling HAL paths.

Even with all three bits in each ETC2/EAC format query, the complete
family feature remains false: current operation profile still limits
blit to full subresources and RGBA8 UNORM destination, buffer/image
copies to reviewed one-region domains, padded download and partial
definition tracking, cube-compatible compressed images and general
shader stage sampling are not complete. The bridge does not request
the native family bits on behalf of a guest, and direct device-creation
requests for the unadvertised family bits fail with FEATURE_NOT_PRESENT.
No conformance or core version upgrade is claimed.

### ASTC 5x4 through 8x6 footprints

The independent native diagnostic now queries the full required 38-format
ETC2/EAC plus 2D ASTC LDR inventory. On the actual driver each has optimal
features 0x1d401 and successful sampled+transfer image query; attachment
query fails. The format geometry audit
`tests/vulkan/verify-compression-layouts.py` checks the pinned registry SHA,
enum, block width, height and byte count against both the production table
and deterministic GPU fixtures, excluding optional 3D/HDR formats.

This slice adds the twelve UNORM/sRGB members for 5x4, 5x5, 6x5,
6x6, 8x5 and 8x6. Rectangular blocks retain separate width/height
alignment and padding strides throughout upload, image copy and blit.
The native fixtures use a rectangular 2-block-by-2-block edge base mip
and a one-block smaller mip, and sample the actual last texel row.
For all 26 now-reviewed formats the stock Bionic probe validates five
compressed words, five sampled GPU colors, independent mip/layer copies
with partial terminal block overwrite, and nearest/linear native source
blit into RGBA8 with interpolated boundary pixels. Actual token, stock SMP,
four concurrent native 1.1-ceiling HAL and the pure rectangular layout
tests pass. No family bit, limit, resource budget or PGR1 change.

### Remaining ASTC LDR 10x5 through 12x12

The twelve UNORM/sRGB formats for 10x5, 10x6, 10x8, 10x10, 12x10 and
12x12 finish the 2D ASTC LDR format table. The pinned registry audit
`verify-compression-layouts.py vk.xml --complete` confirms all 38
ETC2/EAC plus ASTC LDR enum/geometry/byte tuples and matching test fixtures.
Each actual native format has the required sampled, linear and
blit-source bits and a real sampled/transfer image query.
The GPU test covers rectangular and square edge extents up to 23x13,
with actual padded upload, KHR edge mip, exact raw block roundtrip,
partial and full native image copy across selected mips/layers,
nearest/linear blit with real interpolation and native fragment samples.
All 38 formats pass direct token, stock SMP and four concurrent 1.1
ceiling HAL lifetimes. Large rectangular footprint and alignment tests
also pass; the largest blit readback fits within the existing 4096-byte
fixture buffer. No host resource pressure or budget increase.

### All-format native linear sampler verification and exposure decision

In addition to actual linear blits, a second real GPU draw for each of
the 38 compressed formats creates a native LINEAR sampler and samples
across an adjacent-block boundary at normalized u=.52, alternating
base and edge mip. For the base mip, the independently calculated
interpolation weight is .02 times the texel width; signed EAC is
remapped only after sampling in the validated shader. This verifies
real linear interpolation (not just constant-color filtering), sRGB
and alpha, all 288 foreground and 736 background pixels per draw.
Nearest sampling, same-format image copies and both blit filters remain
in the same full regression matrix.

The mandatory sampled/linear/blit-source *format flags* have thus been
checked for all 38 members on the native driver, and the reviewed
operation subset has real GPU evidence. The base feature policy remains
deliberately fail-closed; these flags alone do not establish complete
legal feature semantics in this restricted guest. Remaining blockers:
single-region API domain and partial definition tracking for arbitrary
copy/upload/readback, full uncompressed destination-format and
subregion/reversed-offset blit domain, compressed cube views and general
(non-fragment) shader consumption, and the deliberately smaller core
resource/mip limits. Both `textureCompressionETC2` and
`textureCompressionASTC_LDR` remain false and explicit requests are
rejected rather than enabling native family bits implicitly. BC,
ASTC HDR/3D and compressed destination blit are not claimed.

### Read-only vertex-stage uniform buffers

The SPIRV-Tools policy now permits the same statically addressed,
read-only uniform block members in vertex shaders as in fragment and
compute shaders; writable/storage resources and vertex texture sampling
are not added. Reflection records the actual stage visibility per uniform
descriptor element. Graphics pipelines merge vertex and fragment
requirements by (set, binding, array element), retaining the union of
stages, maximum declared descriptor count and byte requirement, and
conservative robustness eligibility. A shared element is staged once.
Both pipeline creation and actual bound-set validation require all
reflected stage bits; existing native per-stage descriptor limits,
typed object identity and synchronous read/write hazard tracking apply.

The real indexed UV/color mesh uses a nonidentity vertex transform
(scale .5, translation .25/-.125), texture samples and a fragment tint.
One shader pair reads the same UBO binding with different statically
validated block extents (16 and 32 bytes); the other uses independent
bindings and aligned ranges. Each native draw validates 144 transformed
pixels including texture quadrant, varying color interpolation and tint,
and all 880 background pixels. The direct fixture also rejects a
pipeline layout omitting the vertex stage. Token, stock Android SMP,
four 1.1-ceiling HAL lifetimes and reflected-stage merge tests pass.

### Stage-aware push constants and vertex-stage resources

Push-constant reflection retains a 32-word mask of the statically loaded
members (the full block declaration still undergoes the official SPIR-V
layout validator and reviewed type/offset bounds). Pipeline layouts accept
up to three reviewed ranges for vertex, fragment and compute, with any
aligned offset within the existing 128-byte cap and each stage declared
at most once. The command validates both directions of the Vulkan overlap
rule: every requested stage covers every written word, and every stage
whose range intersects the write must be included in stageFlags.

Command buffers track initialized words and exact layout identity per
stage. Incremental writes preserve other words and unrelated stages;
a change of a stage's layout identity conservatively invalidates only
that stage. Draw/dispatch requires the relevant pipeline's statically
needed words to be initialized. No guest push data is interpreted as
host pointers; native command recording owns the actual values. Command
reset and secondary-scope invalidation clear the state. Different
but specification-compatible layout identities are still conservatively
rejected for push value reuse.

The real indexed UV/color/texture mesh now also uses vertex push
transform and fragment push tint: one layout uses disjoint ranges at
0 and 32, the other overlapping ranges requiring both stage flags for
the shared write. Incremental writes initialize vertex words in two
halves around the fragment update; both GPU draws verify 144 transformed
pixels and 880 background pixels. Direct probes reject duplicate stage
ranges and the missing stage flag on an overlapping write. Pure tests
exercise per-stage coverage, range bounds, incremental validity and
layout identity, plus actual shader reflection for nonzero offsets.
Token, Android stock SMP and four 1.1-ceiling HAL lifetimes pass,
including the old fragment and compute push paths.

### Static column-major mat4 vertex transforms

The reviewed shader profile now accepts whole, statically addressed
float32 mat4 loads from read-only vertex uniform blocks and push constants.
The official SPIR-V validator still validates every module before the
profile check. The latter requires a column-major member with stride 16,
16-byte-aligned offset and full 64-byte extent; uniform requirements
retain that extent (no shortened robust descriptor) and push requirements
include all sixteen words. No matrix arithmetic or guest addresses are
interpreted by the host bridge: the original matrix-times-vector shader
executes on the native driver. Row-major, other matrix strides/shapes and
partial or dynamically indexed matrix resource access are not supported.

A nonidentity rotation, scale and translation transforms the actual
indexed UV/color mesh while sampling a fragment texture and tint.
One draw uses the 64-byte vertex UBO and independent fragment UBO;
another uses a mat4 push member at offset 16, initialized in two parts
around the fragment tint update at offset 80. Each verifies the rotated
texture quadrants, interpolated vertex colors and 144 foreground versus
880 background pixels. Token, stock Android SMP and four concurrent
1.1-ceiling HAL lifetimes pass both draws. Targeted reflection checks the
full extent and rejects legal but unsupported row-major and wide-stride
modules; push coverage verifies missing matrix words cannot satisfy the
draw. Existing limits, capability exposure and shared backing ABI remain
unchanged.

### Dynamic uniform buffer descriptors

Core UNIFORM_BUFFER_DYNAMIC descriptors now use the actual native
dynamic descriptor type in layouts, pools, updates, templates and
copies. Shader reflection remains a uniform-buffer resource, with
pipeline compatibility additionally permitting the dynamic descriptor
type and requiring all actual shader stages. The reviewed aggregate
dynamic uniform limit is four, clamped to the native device limits
and included in the normal descriptor counts; dynamic storage is not
yet enabled at this step.

A bind consumes dynamic offsets in increasing set, binding number and
array-element order (not layout declaration or write order). The bounded
offset snapshot is copied once from guest memory and checked against
native alignment and the full descriptor range in the owned buffer
and allocation before calling the native command. Per-bind-point,
per-set snapshots survive partial binds to the exact same pipeline
layout. Each draw resolves its own effective range from that snapshot,
then records the exact reflected staging intervals and normal immutable
descriptor references. Rebinding cannot change earlier recorded draws.
VK_WHOLE_SIZE is normalized as before, leaving no room for nonzero
dynamic offsets. Reset and secondary execution invalidate bound state.

The real indexed UV/color/texture mesh draws two independently transformed
and tinted quads in one command. One mode shares a vertex/fragment
dynamic UBO; another uses an array element, deliberately unsorted
bindings, a second set and partial rebinds. Each verifies 288 foreground
pixels (144 per draw) and 736 untouched background pixels, including
texture quadrant, interpolated colors, and different tint/alpha.
Direct fixtures reject wrong counts, unaligned offsets and ranges beyond
the buffer. All native token, Android stock SMP and native 1.1-ceiling
HAL paths execute the positive fixtures on KosmicKrisp.

### Dynamic storage buffer descriptors

The same native dynamic-offset path accepts STORAGE_BUFFER_DYNAMIC with
storage-specific alignment, usage, and limits. The aggregate reviewed
storage dynamic count is two (clamped to the native driver); uniform and
storage dynamic descriptors share one ordered offset stream. Compute
resource recording resolves effective offsets before calculating exact
reflected intervals and runs the existing nonaliasing/hazard checks.
The one-dispatch-per-command and synchronous compute restrictions remain.

The four-set typed uniform/storage compute fixture additionally runs
with all four descriptors dynamic and nonzero base offsets. Two
separate genuine native dispatches read different aligned regions and
write opposite destination regions, using a partial rebind. The mapped
readback checks all computed vector components, preserves input
values, and checks every guard word around the ranges. Direct probes
also reject unaligned storage offsets and offsets beyond the buffer.

### Vertex-stage explicit texture LOD

The reviewed shader profile accepts scalar combined-sampler 2D vertex
samples with an explicit finite constant LOD in 0..3. The exact
official-validated module executes unchanged on the real native driver.
Vertex dynamic LOD, implicit derivatives, gradient operands, separate
vertex sampler/image pairs, opaque arrays and other vertex view types
remain outside this slice. The vertex consumer is limited to owned
RGBA8 UNORM optimal images. The actual native sampled-image format
flags (including linear filtering when requested), descriptor counts
per shader stage, initialized descriptor slots and defined view
subresources still gate the draw. Pipeline reflection merges identical
vertex and fragment image/sampler requirements by typed address and
view type, retaining both stage flags. Layout visibility and actual
bound-set validation require that union.

The former fragment-only shader-read image transition now accepts
vertex, fragment or both stages, with legacy and synchronization2
barriers widening the native dependency to both sampled graphics stages.
The same image ownership, layout, active attachment exclusion and
resource lifetime checks remain authoritative.

A single real four-mip GPU texture has distinct red/green/yellow/magenta
levels. The vertex shader samples green at explicit LOD1 to transform
an indexed UV/color mesh; the fragment shader samples magenta at LOD3
through the same combined descriptor and uses interpolated colors.
Legacy and KHR synchronization2 image barriers both exercise this path.
Each draw checks all 144 transformed and 880 background pixels;
direct pipeline tests reject fragment-only visibility for the shared binding.
The independent SPIRV-Tools reflection test checks stage union and
rejects a legal but unsupported dynamic vertex LOD module.

The current four dynamic uniform and two dynamic storage descriptor
limits are still below the required core minima of eight and four
respectively ([Vulkan required limits](https://docs.vulkan.org/refpages/latest/refpages/source/Required_Limits.html)).
The coverage matrix records these blockers; no core version or optional
feature advertisement is raised, and budgets and PGR1 ABI are unchanged.

### Dynamic descriptor minimum counts

The dynamic uniform/storage caps are now eight/four, still clamped to
native counts and total descriptor limits. The indexed mesh test uses
eight dynamic uniform descriptors across two sets in one bind (two
array slots, five bias-array slots and one separate fragment tint).
Its shader uses the last bias array element as well as the transform
and the fragment tint. Both draws use different offset batches and
preserve the expected 288 foreground versus 736 background pixels.
The native compute test binds four dynamic storage descriptors (two
input and two output array elements) in addition to two dynamic UBOs
across four sets. All four storage elements participate in real
dispatches with different effective offsets, and every mapped word
including guards is checked. Native host limits lower than these caps
remain effective. These two counts now meet the inherited core minimum
in the coverage matrix; this is not evidence that other core limits or
mandatory semantics have been satisfied.

### Bounded multi-invocation compute and fixed storage arrays

In addition to the existing 1x1x1 compute profile, the validator now
recognizes native local sizes 8x1x1 and 4x4x1, checked against the actual
device's size/invocation limits. Both the execution mode and any
WorkgroupSize builtin constant must agree. There is no new optional
feature enable or software execution path. The guest local size and
invocation limits are clamped to the reviewed 8,4,1 and 16, respectively,
and still reduced by actual native values. They do not imply arbitrary
combinations of those dimensions.

Official SPIRV-Tools validation precedes the restricted resource proof.
For a single straight-line function, the policy recognizes typed
loads of GlobalInvocationId or LocalInvocationId (component pointer or
vector extraction), direct scalar local copies, and positive affine
integer addition/multiplication by a constant. A resource index must
have the form x or x+y*stride with bounded coefficients and matching
builtin origin. Every access to a particular array member must use the
same index expression. Pointer escapes, arbitrary value-based indices,
constant shared stores, loops, multiple basic blocks, subgroup
operations in the multi profile, and shared workgroup memory are not
accepted. Writable resources must use these injective array indices;
the existing read-only uniform/scalar resource domain is retained.

Fixed scalar float32/int32 storage members require explicit ArrayStride
4, at most 64 elements and the existing 256-byte block extent. No
runtime arrays, arbitrary resource indices, atomics, or unproved writes
are accepted. At each actual vkCmdDispatch the validated local size,
group counts, grid width/height and every accessed array length prove
that the maximum index fits and distinct invocations cannot address
the same element (row stride at least grid width when height exceeds
one). Local indices constrain the dispatch to a single group. Total
invocations are bounded to 64; direct group axes to eight and z to one,
and native group count limits remain checked. Full declared array
extent is required by the typed descriptor range; even a shortened
robust buffer cannot satisfy it. Normal transfer snapshots stage the
bounded array and preserve conditional/unaccessed words and external
guards. Existing overlap rejection applies across resource ranges,
so distinct descriptor views cannot alias an array writer. Multiple
dispatches per command, indirect dispatch and nonzero DispatchBase
are not opened to the multi-invocation profile.

The three native fixtures use ordinary GLSL compiled to SPIR-V and
different real dispatch shapes: 8x1 local, 3x1 group (24 elements);
4x4 local, 1x1 group using LocalInvocationId (16 elements); and 4x4
local, 2x2 groups using global flattened rows (64 elements). Each
writes a nontrivial per-element integer expression from an input
buffer, and checks every word in both buffers including outer guards
and unused array entries. Direct negative probes reject legal SPIR-V
with noninjective row stride, shared scalar array store or mixed
local/global write indexes; they also reject excess/overlapping
dispatch counts, shortened descriptors and aliased input/output.
Pure tests exercise the proof independent of the driver and official
reflection tests verify the range and index metadata.

This proves the restricted compute domain, not the mandatory full
core compute workgroup minima. In particular the native max group
count remains exposed for the earlier singleton DispatchBase domain;
it is not a claim that all such direct dispatch counts are supported.
The coverage matrix records that blocker and the new local size caps.

### Current priority order: game compatibility versus core blockers

After the dynamic descriptor minima and first multi-invocation profile,
the most useful bounded next increments are:
1. Typed storage images and compute-to-sample workflows. These are used
   by ordinary compute post-processing and texture generation; the
   storage image descriptor and per-format mandatory semantics were
   previously missing entirely.
2. Actual workgroup memory and uniform execution barriers for bounded
   local reductions, not merely a larger advertised workgroup count.
   Shared memory size and full legal workgroup shapes remain mandatory
   compute blockers. Control-flow proof and wider dispatch domains are
   subsequent work.
3. More general shader buffer/resource access and structured control
   flow, then the remaining vertex/texture/descriptor/attachment
   minimums by real native capability and achievable usage. Remaining
   core limits (including allocations, image extent, vertex inputs,
   varying components, descriptor and shader domains) still bar a
   core 1.1 version claim even if proc availability is complete.
   Optional compression, sparse and other features remain independently
   gated. No pressure-test-driven budget increase is part of this batch.

### Native typed storage images

The reviewed storage image domain is owned optimal RGBA8 UNORM 2D,
one level/layer/sample, with storage, optional sampled and transfer
usage. Native STORAGE_IMAGE format support is queried and gates actual
creation and shader use; incompatible tiling, formats, cube/multilayer,
MSAA and attachment/storage combinations remain unsupported. The typed
descriptor path accepts native STORAGE_IMAGE with compute visibility,
a single-cell 2D view and GENERAL; descriptor writes, copies,
templates, layout limits and destruction use the existing same-device
metadata. No imported PGR1 image or host pointer can enter this path.

The official SPIRV-Tools policy recognizes explicit Rgba8 ImageRead /
ImageWrite, one access per scalar readonly/writeonly descriptor and
straight-line multi-invocation compute. Integer 2D coordinates must be
the matching x/y invocation pair (direct builtin extraction/shuffle,
value-preserving conversion and non-escaped local copies). Every actual
dispatch proves the grid fits the owned image dimensions; local ID
coordinates require a single workgroup. Input must already be defined;
an undefined output becomes defined only for a full, injective
straight-line write. Partial writes require previously defined content.
Separate images are required for read and write (exclusive allocations
also exclude backing aliases). Multi-dispatch, indirect and nonzero
DispatchBase remain outside this profile. The synchronous command
lifetime is authoritative even for image-only compute, not inferred
from the number of buffer transfers.

Legacy and synchronization2 GENERAL transitions validate compute
stage/access, including storage-read/write sync2 access bits, and use
real native barriers conservatively covering both storage access modes.
The native GPU maps four colors via channel-swizzle ImageLoad/Store
across 64 texels (4x4 local, 2x2 groups), checks every texel by native
image-to-buffer copy, then samples the same output in a real fragment
draw (288 foreground pixels) without CPU staging the image to graphics.
Both barrier spellings run through the stock Android loader. Direct
fixtures reject unproved coordinates, aliased read/write views,
undefined input, incomplete definition, oversized dispatch and a
second dispatch in the same command. No new optional storage-image
feature bits or core version are advertised.

### Native workgroup shared arrays and execution barriers

The reviewed 8x1 and 4x4 compute shapes now additionally admit
Workgroup-class fixed scalar32 arrays, exactly one element per local
invocation, with total shared size capped at 128 bytes and actual
native shared memory limits. No initializers, pointers to arbitrary
shared memory, atomics, runtime arrays or additional shader features
are enabled. A declared shared array is accessed only via a direct
typed scalar pointer. A full store phase requires the bijective local
ID (x, or x+y*localWidth); reads can use that ID or an in-range constant.

A per-array phase proof rejects reads before initialization and any
shared array read/write in the same unsynchronized phase. A barrier
must be the native workgroup execution and memory scope with
AcquireRelease|WorkgroupMemory (ordinary GLSL barrier()), with at most
four barriers and the existing single-basic-block/straight-line
contract. Every invocation therefore reaches each barrier, writes
unique cells, and observes earlier completed full stores. Other
scope/semantics, memory-only barriers as a replacement for execution
synchronization, and conditional/barrier control flow are rejected.
The phase model is validation of the shader, not a replacement for
GPU synchronization; the original SPIR-V's actual native barriers
perform communication.

The native 8x1 workgroup reduction writes eight different values,
executes barrier(), sums all eight shared cells and broadcasts the
result to output lanes of three independent workgroups (24 results).
A separate 4x4 ping-pong example stages 16 values in one array,
barriers, produces a second array, barriers again and reduces all
16 values across four independent groups (64 results). The latter
uses the full reviewed 128 shared bytes. Both verify each group-specific
sum and all input/output guards through the real native execution.
Direct invalid-module probes and deterministic phase tests reject
missing barriers, same-phase races, constant shared stores, memory-only
barriers and unsupported conditional control flow.

The 128-byte cap is reported honestly and remains below the 16384-byte
[Vulkan core required minimum](https://docs.vulkan.org/refpages/latest/refpages/source/Required_Limits.html).
Normal general structured reductions with conditional active lanes,
dynamic partner indexing, arbitrary workgroup shapes and larger shared
memory remain future work; this is a branch-free all-lane reduction
slice rather than full compute conformance. No allocation budget or
PGR1 contract is changed.

### Reviewed multi-invocation structured selection

Multi-invocation buffer shaders now accept a bounded forward-only
structured CFG (up to 24 reachable labels, eight selections, exactly
one return), building on the official SPIRV-Tools structure and
dominance validation. Each forward edge snapshots local invocation
index facts; each join retains only the identical facts established on
all predecessors. An SSA or mutable local whose index cannot be
proved on every incoming edge cannot form a resource pointer.
Resource reflection still requires the same injective array index
for every access to a given member across all paths, and actual
dispatch extent/descriptor validation is unchanged. Per-draw buffer
snapshots preserve previous values even for conditional writes.
Loops, switches and backward edges are not covered by this slice.
Image definition and shared-memory barriers remain restricted to a
single straight-line block, so conditional image writes or potentially
divergent barriers cannot be admitted as full definitions or phases.

The genuine 8x1, three-workgroup shader joins identical index
assignments across branches, executes nested if/else, conditionally
updates existing array values and leaves other lanes unchanged. It
checks all 64 output words (24 potential invocation writes), unchanged
input and outer guards. Direct fixtures reject differing global/local
index facts after a join, different resource write indices along
branches, conditional image writes and conditional shared barriers.

### Canonical constant-bounded compute loop

The control-flow policy additionally accepts one reviewed loop with
a preheader, header, separate condition, straight-line body, continue
and merge. Every edge and predecessor is checked against that shape;
the only backward edge is continue to header. All invocation-index
facts at the header must remain valid on the backedge, so their proof
holds on every iteration, not just at entry. The loop uses a direct
function-local scalar counter set to constant zero in the preheader,
tested with signed/unsigned less-than against a constant 1..16 in the
condition, and incremented by one in the continue block. These are its
only stores; pointer escapes remain rejected. The counter is not an
approved resource index. Selection before/after this loop is allowed,
but nested loops, early exits, arbitrary SSA induction/optimized CFG,
other steps, data-dependent bounds, and divergent barriers remain
outside the reviewed domain. General resource index and dispatch proof
is unchanged.

Two genuine native shaders use this path: five iterations compute
a nontrivial per-element result followed by conditional array writes;
four iterations with a signed counter perform repeated storage
loads/stores. Across three workgroups, all 64 output words (24 active
lanes), old untouched content, input and guards are checked. The
direct and reflection tests reject oversized/data-dependent bounds,
nonunit steps, extra counter mutation and an invocation index that
changes across the backedge.

### Native 16x8 compute and 1 KiB workgroup memory

A distinct reviewed 16x8x1 shape is now gated on actual native workgroup
dimensions and 128 local invocations. Its buffer-only dispatch cap is
256 invocations, and explicit stride-four scalar32 storage arrays may
have at most 256 elements in a 1024-byte reviewed block. The exact
typed array extent, reflected index proof, actual grid and resource
ownership checks still apply. Expanded aggregate bounds are used only
for proven storage/shared access pointers, not arbitrary private
array indexing. The previous smaller shapes keep the 64-invocation,
256-byte block and 128-byte shared domains; storage images still
use the old 64-invocation domain. For 16x8, two fixed 128-cell shared
arrays now fit the reviewed 1024-byte limit. The same native
workgroup barrier and phase proof applies. All native shape and
shared memory limits are intersected with these reviewed caps.

The genuine 16x8 shader uses two workgroups along X, 256 elements,
and a flattened 32-wide global index. A second shader uses two
128-element shared arrays (1 KiB), two uniform barriers, and reads
the first/last lanes of each group's array to produce interdependent
results. All 256 outputs, inputs and guards are checked. Direct
tests reject excess declaration sizes, large arrays on the old
small shape, too much shared memory, truncated descriptors, aliased
writes and a 1x2 grid whose 256 invocations would nevertheless
exceed the 32-stride resource range. No allocation or staging budget
increase; this is a small shader-semantic/resource extent test.

The numeric local-invocation cap reaches the core minimum on this
host, not the complete core compute requirements. Only the reviewed
shapes are supported; maxComputeWorkGroupSize/Count, shared memory,
general control flow, descriptors and other mandatory semantics
remain blockers. Core version and PGR1 ABI remain unchanged.

### Bounded command metadata

The 16-operation and 16 transfer-row ceilings remain separate from the 128 resource interval records per command buffer. A single indexed draw with 16 streams already needs 17 records before descriptors. Interval records are bounded host metadata (not GPU allocation bytes); compute retains its separate 16 resources per dispatch. Reset/retirement clears the corresponding accounting.

The 16-attribute / 16-binding profile now intersects the native counts independently. The Bionic mesh probe consumes 16 separate bound streams and a coherent index buffer in one draw, checks all four textured quadrants (576 interpolated pixels), then repeats with only locations/bindings 0 and 15. Both use typed float inputs and independent exact range snapshots. Direct-path negative cases reject 17 attributes and location/binding 16. Lower native count tests preserve the corresponding independent limits; no increase in allocation byte limits.

The native-clamped stride/offset maxima are now 2048/2047. The exact upper offset is exercised by native R8_UNORM scalar float conversion at byte 2047 of a 2048-byte element, alongside an aligned vec2 SFLOAT at byte 2040. Both six-element streams are bounded to their actual byte extents; index snapshot selects four elements, and the textured oracle validates all 576 pixels. Offset 2048, misaligned SFLOAT offset, over-limit stride and an attribute crossing the stride are rejected before calling native pipeline creation. Other formats still require their own native vertex format feature, alignment and fitting byte extent.

Sixteen vec4 user varyings now span all 64 components, with stage-specific bounded entrypoint metadata and per-location SPIRV-Tools validated types. The actual native indexed mesh writes every output and the fragment shader consumes all 64 components (including texture coordinates and separate weighted color channels). The readback checks 576 independently computed, interpolated textured pixels and 448 untouched background pixels. Interface matching and lower component limit tests reject missing high locations and over-limit location ranges. This is still the reviewed float scalar/vector interface, not unrestricted shader I/O.

Vertex minima verification used KosmicKrisp (native driver 28), the
unmodified Bionic Android Vulkan loader, and the four concurrent HAL
instances under the native 1.1 API ceiling. All four added mesh cases
passed in token, stock SMP and HAL SMP. The full Core run passed 2740
with one skip; 250 DirectVulkan tests passed with the pinned validator,
Wayland 49/49, generator 10/10, 84 promoted LP64 ABI layouts and the
fixed registry matrix/38 compressed formats audits passed. Original
token draw/compute/fence/transfer and stock PGR1 three-frame
presentation/retirement/reacquire also passed. The core version is
unchanged, other numeric/semantic conformance blockers remain.

### Descriptor capacity: declaration versus static consumption

The guest no longer copies raw native million-entry per-stage and
pipeline aggregate descriptor limits. A shared checked ledger validates
executable pipeline layouts, counts combined
samplers in both sampler/image categories, static and dynamic buffers
together with independent dynamic totals, excludes standalone samplers
from stage resources, and charges color attachments when creating a
graphics pipeline. See the pinned LP64 offsets and the Vulkan
[limits rules](https://docs.vulkan.org/refpages/latest/refpages/source/VkPhysicalDeviceLimits.html).
All limits are native-clamped. The existing 1024-element sparse SSBO
layout plus output remains legal (1025 declared storage resources),
but this is not proof of 1025 simultaneous shader reads. Other
unverified descriptor categories are kept at bounded layout caps,
with the coverage audit explicitly marking missing consumption.
The first uniform count slice executes 12 distinct aligned ranges
across three input sets and a fourth storage output, with weighted
native compute and full input/output guard checking. Direct negative per-set size and executable pipeline tests reject excess
counts; the Maintenance3 query remains a standalone descriptor-set
size query, not a pipeline limit query.
Per-stage UBO minimum is exercised in compute; graphics and 72 aggregate
consumption remain subsequent verification targets.

The next uniform slice consumes all 24, then all 72 aligned UBO
ranges in native compute (three sets, each with static array
elements, and separate output), with exact weighted values and
unchanged input/output guards. Graphics also consumes 36 vertex
plus 36 fragment UBOs in the same indexed textured draw (576
pixel oracle plus input guards). The native per-stage and aggregate
uniform caps are now 72; the independently bounded compute
resource record ceiling is 96, overall record ceiling 128, and
transfer/operation ceilings remain 16. The shader validator's
uniform count is independent of the older eight non-uniform
resources. Unrestricted descriptor addressing is not enabled.

The sampled descriptor stage minima are now 16 per sampler/image
category and 32 aggregate. A four-set native draw consumes 16
combined sampler descriptors in the vertex shader (explicit LOD)
and 16 distinct descriptor slots in the fragment shader, with
16 different 2D views of one 16-layer image and four native address
modes. Another draw consumes 16 separate image and 16 separate
sampler descriptors. Both verify 576 pixels including row-dependent
samples and 448 untouched pixels. The resource validator's bounded
opaque and buffer limits are independent. The aggregate minimum
96 is not yet met: the current eight-binding-per-set scalar opaque
path tops out at 32 distinct bindings, so static opaque array
reflection/retirement is the next prerequisite.

Native storage-buffer counts now exercise four and twenty-five
simultaneously consumed descriptors across four sets (three arrays
of 1 or 8 distinct aligned ranges, plus a separate output). Every
read contributes a different weighted value and guard checking
confirms the output is the only range modified. The validator
reflects each typed read/write member separately; graphics-stage
SSBO reads/writes remain outside this shader profile. The
native-clamped 1025 layout count remains for the prior sparse array
regression, not a claim that a shader consumes every declared slot.

The array follow-up supersedes the previous scalar-only aggregate cap
and verifies 96 aggregate combined sampler/image
descriptors (48 real statically indexed array elements consumed in
each graphics stage). The SPIRV-Tools-backed policy reflects the
root binding, statically constant element, declared count, view
type and stages; native layout/recording checks the declared extent
and every bound slot, and actual sampled views retain their exact
subresources. No dynamically indexed or escaping opaque pointer,
runtime array, or separate opaque array path is enabled. The
96-slot mesh uses real GPU-uploaded texels from 16 layers and
three sampler modes, mapping each element to a distinct layer
and texel combination per stage; 576 pixels and background
oracle pass. A dynamically indexed shader and a 47-element layout
for a 48-element shader reject in the direct probe.

A final mixed-resource compute dispatch consumes **128 actual**
resources: 72 uniforms, 55 storage inputs and one storage output
in a four-set layout, with three bounded buffers. Their distinct
weighted integer-exact float outputs and full guards are checked
by GPU readback. Compute resource interval records now use the
same 128 overall record ceiling, not a larger command/transfer or
byte budget. Pure lower-host tests show aggregate stage-resource
count is independently enforced even when both descriptor type
limits permit another element. The documented 1025 layout cap
remains necessary for the existing sparse active-element tests;
it does not imply 1025 active resource records. At this stage input attachments, broader storage image formats/counts,
graphics SSBO access, compute sampled images, separate opaque arrays and
dynamic/nonuniform descriptor indexing remained semantic blockers (see
the following descriptor semantics slices). No core
version or optional descriptor feature bits are raised.


Maintenance3 standalone layout support intentionally does not apply
per-stage or aggregate limits. The standalone 73-UBO query/create
succeeds on the current host (within the 1024 per-set cap), but
using it as a pipeline layout fails the independent ledger. An
oversized 1025-element standalone layout is rejected by both
query and create. This follows the
[vkGetDescriptorSetLayoutSupport contract](https://docs.vulkan.org/refpages/latest/refpages/source/vkGetDescriptorSetLayoutSupport.html),
while preserving the narrower reviewed flags/types/binding profile.

Verification on KosmicKrisp (driver ID 28): original token,
unmodified Bionic stock Android Vulkan loader with SMP and four
parallel HAL instances at native API ceiling 1.1 all pass the
12/24/72 UBO, 36+36 graphics UBO, combined/separate 16, combined
48+48 aggregate, 4/25 SSBO and mixed 128 resource tests, including
the query/creation and invalid indexing/layout rejection probes.
Native Core 2750 passed / 1 skipped, pinned-validator DirectVulkan
260/260, Wayland 49/49, ELF generator 10/10, LP64 ABI (84 promoted
structures), pinned registry matrix and all 38 compression fixture
audits pass. The original token draw/compute/transfer/sync and
stock PGR1 real three-frame GPU presentation/retirement/reacquire
pass. PGR1 ABI, device/container byte budgets and guest core
version are unchanged.

### Native color input attachment

The first standard input-attachment domain is a single scalar
RGBA8, single-sample 2D image, owned and bound by the device. Two
inline subpasses use distinct framebuffer views: attachment 0
has full-scope clear, is written as color in subpass 0, and is read
at input index 0 in subpass 1; attachment 1 is the sole color output
in subpass 1. Both are stored in COLOR_ATTACHMENT_OPTIMAL at end.
The native, BY_REGION color-output/write to fragment/input-read
dependency is checked identically for RenderPass and RenderPass2.
Host projection reserves both physical cells, transitions the
defined source to SHADER_READ_ONLY_OPTIMAL on actual NextSubpass,
and retains both images/views until retirement. Normal sampled
feedback remains excluded; an input descriptor must refer to
the exact framebuffer input view. The SPIRV-Tools policy accepts
only scalar float SubpassData OpImageRead at constant zero
coordinate and index zero. Input descriptors use their own native
clamped stage/aggregate budget (1), participate in stage resources,
and never accept a sampler or arbitrary image pointer.

Real native RenderPass and RenderPass2 probes render the first red
triangle on blue clear then use full-screen subpassLoad and channel
permutation. All 1024 pixels match an independent geometric oracle
(288 green and 736 red). Wrong dependency, wrong attachment reference,
unsupported index, wrong subpass and another view of the same image
are rejected in the direct fixture. Multisample/depth or layered
inputs, input arrays, feedback, arbitrary attachment graphs and
dynamic-rendering local read remain unsupported. The scalar limit
has since been superseded by the four-input G-buffer domain below.

### Compute sampled image

The compute profile now reflects a scalar 2D combined sampler
with explicit constant finite LOD (0..3), independently from
storage-image load/store metadata. It uses the same typed bound
descriptor/view/sampler and per-cell shader-read validation as
graphics, with the compute binding point and stage. The combined
graphics/compute native queue widens image barrier stage scopes
only to stages supported by the queue, for both legacy and sync2.
Aliasing the sampled image with the GENERAL-layout storage output
or sampling undefined/untransitioned cells fails before recording
a native dispatch. The four-workgroup 4x4 native compute fixture
samples the uploaded 8x8 texture at different invocation-dependent
UVs, writes a distinct permuted RGBA8 storage image, checks all 64
GPU output texels, then uses the result as a real fragment texture
(288-pixel rendering oracle). Legacy and high-bit sync2 sampled
barriers are both exercised. The old imageLoad path still passes.
Dynamic compute LOD, separate compute samplers, compute opaque
arrays and wider compute sampling domains remain outside this
slice; descriptor capacity and feature bits are unchanged.

### Read-only graphics storage buffers

Vertex and fragment shaders can now use explicitly NonWritable
flat vec4 float32/int32 storage-block members with static offsets
and statically addressed descriptor arrays (both BufferBlock
and negotiated StorageBuffer class). Stores/atomics and arbitrary
pointer access remain excluded, and graphics descriptors must
cover every reflected byte. Shared vertex/fragment descriptor
addresses merge stage masks, declared counts and exact read
intervals; native pipeline layout and draw-time descriptor
binding/range checks use the storage (including dynamic storage)
type, not uniform metadata. Reads are retained in the existing
staging/retirement ShaderReads path, so conflicting GPU writes
cannot alias these ranges. No graphics store/atomic feature
is enabled. The native textured indexed fixture consumes a
shared two-element storage array in both stages plus a distinct
fragment SSBO, with three different ranges, validates 576
foreground pixels and unchanged buffer guards. Ordinary and
dynamic SSBO modes both pass; direct negative probes reject
a fragment-write shader, omitted vertex stage and an eight-byte
descriptor for a sixteen-byte member before native draw.

Verification on KosmicKrisp driver 28: all three descriptor
semantic probes pass via native token, stock Android loader/SMP
and four concurrent HAL paths with native 1.1 ceiling.
Native Core 2754 pass/1 skip, pinned-validator DirectVulkan
264/264, Wayland 49/49, generator 10/10, fixed-registry
matrix/LP64 ABI/38 compressed format audits pass. Original
token draw/compute/transfer/synchronization and stock three-frame
PGR1 presentation regressions pass with actual retirement/reacquire.
No core version, byte budget or PGR1 ABI changes.


### Four-input native G-buffer

The color-input topology now supports N independent scalar descriptors,
N=1..4, with N RGBA8 single-sample first-subpass outputs and one
independent second-subpass output. The second subpass's input-reference
array is an explicit permutation of the first N attachments, not a
descriptor-binding-order assumption. Both RenderPass spellings retain the
native input index -> framebuffer attachment map; pipeline reflection and
command recording resolve each input to its exact typed framebuffer view,
with separate defined/layout cells. The same native by-region dependency
is required. Limits are intersected with native input, color and fragment
capacities and existing descriptor budgets (numeric input minimum 4 on
KosmicKrisp). No depth, multisampled, layered, arbitrary input graph,
descriptor arrays, feedback-loop or dynamic local-read support is claimed.

The real Bionic direct-token probe renders four distinct first-subpass
outputs then composites four different channels with permuted indices,
attachment references and descriptor binding numbers. RenderPass and
RenderPass2 each check all 1024 output pixels (288 geometry and 736
background); duplicate/output references, wrong dependency, index 4 and
nonidentical views are rejected. Scalar regression also passes. No core
version, allocation budget or shared backing ABI change.

### Separate image/sampler and array sampling in vertex and compute

The existing scalar sampled-image policy is extended to typed separate
image/sampler pairs and 2D-array views in vertex and compute, retaining
constant explicit finite LOD (0..3), RGBA8 single-sample owned optimal
images and all visible subresource layout/definition checks. Stage
reflection merges both descriptors across vertex/fragment use; compute
uses its own binding point. No opaque dynamic indexing, dynamic LOD,
cube sampling in these stages, or additional format support is implied.

Bionic native tests use a view starting at physical mip 1/layer 1,
with distinct colors in all four visible cells. Vertex LOD1/layer0
controls the mesh transform and fragment LOD1/layer1 colors its 144
pixels (880 background). Compute fetches LOD0 and LOD1 on two
invocation-selected layers, writes 64 permuted storage texels and
subsequent fragment sampling checks the rendered pixels. Both legacy
and synchronization2 image scopes pass, with ordinary combined sampler
and scalar input-attachment paths retained. No capacity or version
advertisement changes.

### Four independent native compute storage images

The per-stage and aggregate storage-image count is clamped to four
and the actual host limits; the core per-stage numeric minimum
is now reached on the verified host, but aggregate 24 is still a
blocker. The existing typed descriptor/GENERAL-layout contract
retains each independent source and output, prohibits duplicate
parent image identities, and verifies that the single dispatch
proves complete output initialization. This is still compute-only
RGBA8 UNORM single-cell storage, not general storage image support.

The stock probe dispatches 4x4 local size over 2x2 workgroups.
Two distinct native source textures (quadrant upload and a different
GPU clear) feed two native outputs with different channel mixes.
It verifies 128 raw texels at disjoint buffer offsets, then samples
the first output through the existing fragment draw. Output aliasing
and partial initialization/oversized dispatch are rejected. Both
legacy and sync2 pass on the real KosmicKrisp backend without
changing the memory budget or expanding the shader-coordinate proof.

### Depth-only attachments

D16_UNORM and D32_SFLOAT owned optimal images now use their actual
depth-only aspect and the native format/image-format capability query.
Restrict this initial domain to single-sample, one mip/layer, ordinary
framebuffers (no depth-only resolve, multiview, mixed depth/stencil
layouts, or stencil tests). Legacy RenderPass and RenderPass2 retain
the actual depth format in attachment metadata and verify the exact
framebuffer format. Dynamic rendering additionally distinguishes
depth-only format / null stencil attachment from combined depth/stencil
and matches the pipeline against the actual scope.

Real KosmicKrisp Bionic fixtures preclear depth to 1, then clear a 4x4
in-scope depth patch to 0. The native LESS depth test renders 272
triangle pixels and rejects precisely the 16 pixels in the patch.
Both D16 and D32 pass all three render-scope spellings; combined
depth/stencil, multiview and depth resolve remain unchanged. The
direct fixture rejects a depth+stencil view and a stencil-enabled
pipeline for depth-only images. No guest feature/version or budget
changes.

### Sampled depth and native shadow comparison

The owned D16/D32 domain additionally permits sampled usage when
the actual native format reports SAMPLED_IMAGE. The comparison
path additionally requires the actual depth-comparison format bit
from the native VkFormatProperties3 chain (native 1.3 or supported
KHR format_feature_flags2); absence of that query is fail-closed.
The official SPIRV-Tools policy retains typed Dref metadata
separately from ordinary sampling, accepting fragment-only
scalar 2D implicit comparison. The compare sampler must be
normalized nearest, clamp-to-edge and LOD zero. Ordinary depth
sampling is fragment-only nearest in this single-mip/layer domain.
A compare descriptor cannot consume a color image, nor can an
ordinary sampler be substituted for the compare descriptor.
The same exact depth aspect, defined-state, shader-read layout and
retirement checks apply; no depth/stencil split or sampling feedback is
introduced.

Each real D16/D32 native RenderPass, RP2 and dynamic rendering
produces a depth image with clear=1, actual geometry depth=.25 and
a 16-pixel depth=0 patch. A subsequent full-screen draw samples
the same depth view with two different samplers: raw R and hardware
LESS comparison against .5. It checks all 1024 pixels (288 occluded,
736 lit), including the 16 distinct raw-depth patch values. The
direct fixture rejects a noncompare sampler at the compare binding;
pinned SPIRV-Tools tests reject otherwise legal explicit-Dref
modules outside this domain. No PCF, cube/array shadow, shadow
vertex/compute or broader depth feature is advertised.

### Owned RGBA16F HDR attachment and sampling

VK_FORMAT_R16G16B16A16_SFLOAT is explicitly added to the reviewed
ordinary texture table with an eight-byte texel and native format
feature intersection. The existing checked buffer/image footprint,
typed per-cell state, native image query and actual memory accounting
apply; no new format is accepted through enum adjacency. Color
clear validation is format-specific: RGBA16F permits finite values
in the half-float representable range, while UNORM formats and blend
constants preserve their previous [0,1] restrictions. The normal
render, transfer and fragment sampled-image paths are otherwise
shared; this is not a storage, presentation or MSAA format change.

The native mixed-color fixture renders RGBA8 plus RGBA16F using
RenderPass, RP2 and dynamic rendering. It checks each of 4096 raw
half-float channel words (including negative and above-one clear
and shader results), then samples the same HDR image into RGBA8
using a native fragment shader and checks all 1024 output pixels.
The tests also reject a compare sampler for the ordinary HDR sample.
The actual native per-format sampled/color capability is required.
The native LP64 format-properties3 snapshot for the preceding
shadow slice is additionally audited against the pinned header.

### Native depth-only multisample resolve

D16 and D32 now expose native 4x sample support for the reviewed
optimal depth attachment domain when the actual native image-format
query returns that sample-count bit. Sampled depth remains 1x.
RenderPass2 and dynamic rendering require identical source/resolve
formats, 4x source and 1x target, depth aspect only, and real
native depth resolve modes. A depth-only attachment has no stencil
mode: independence constraints for combined depth/stencil do not
apply. Combined depth/stencil and existing capability/extension
negotiation remain unchanged.

Native Bionic fixtures clear 4x depth to .75 with a 4x4 rectangular
patch at .25, and initialize the 1x target differently (.1).
Real SAMPLE_ZERO resolution is followed by a native LESS draw at
depth .5. All 1024 color pixels are checked: 272 drawn geometry
pixels, 16 depth-rejected geometry pixels, and 736 background.
D16 and D32 pass both RP2 and dynamic rendering on KosmicKrisp.
Host modes are filtered by their actual mode bits. Layered,
multiview and mixed-layout depth-only resolve remain outside the
reviewed domain.

### Explicit depth comparison LOD

The validated fragment shadow domain now accepts native
OpImageSampleDrefExplicitLod with the Lod operand and constant
zero, in addition to implicit comparison. This matches the
currently single-mip depth view and LOD-zero sampler; arbitrary
LOD, offsets and derivatives remain excluded. The real raw-depth
fixture now places independent implicit and explicit nearest
comparison results in G and B. All 1024 pixels match both
comparison and raw depth oracles for D16/D32 across all three
render scopes. The unsupported fixture tests nonzero explicit
LOD instead of rejecting the whole explicit opcode.

### Native PCF

The depth linear-filter bit is now intersected with the actual
native sampled-linear format capability. A linear comparison
sampler still requires the independent native depth-comparison
bit, a valid typed depth view and the existing nearest-mip,
LOD-zero, normalized clamp-to-edge sampler constraints. Ordinary
linear depth samples also use the real format gate.

Both D16 and D32 on KosmicKrisp report linear filtering. The
hardware PCF fixture samples at exact boundaries of four adjacent
texels of the previously rendered depth image, exercising implicit
nearest and explicit LOD0 linear compare, plus ordinary linear
raw depth. Its CPU oracle independently calculates the four
comparison weights and verifies 1024 native output pixels,
including fractional edge values. The format-gated path skips PCF
if the native linear capability is absent, not simulating it.

### Depth array shadow sampling

Owned single-sample D16/D32 sampled images now allow up to four
native-supported array layers. Attachment scopes stay single-layer
and non-multiview; an exact 2D view can target one selected layer.
The fragment policy accepts typed scalar sampler2DArrayShadow
and ordinary sampler2DArray with the existing bounded descriptor,
depth-format comparison capability, LOD and filter constraints.
All view-visible cells must have independently defined data and
the correct shader-read layout. Non-visible cells need not be
initialized. No depth mip chains, array MSAA or layered rendering
are advertised.

Both formats allocate four layers, render actual depth into physical
layer 1 (depth=.25 geometry, depth=0 patch, background=1), and clear
layer 2 to .75. Physical layers 0 and 3 stay undefined. A 2D-array
view with baseArrayLayer=1 and layerCount=2 is consumed by native
raw and shadow samplers; all 1024 pixels check the left/right layer
selection and raw/comparison values (144 occluded on layer 1's
half, all lit on layer 2's half). This passes with source RenderPass,
RP2 and dynamic rendering. The direct fixture rejects a descriptor
view exposing the undefined physical layer 0.
