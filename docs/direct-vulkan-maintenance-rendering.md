# Maintenance and dynamic rendering promotion gates

The guest still advertises a restricted Vulkan 1.0 profile. Native
KosmicKrisp reports instance 1.3.354 and physical 1.4.354; its advertised
extensions and optional features are not automatically guest features.

## Maintenance1

The fixed registry identifies `VK_KHR_maintenance1` v2, one command
`vkTrimCommandPoolKHR`, no external dependency and promotion to core 1.1.
Native core 1.1 or actual KHR advertisement is required; additionally no
exposed transfer-only queue family is allowed until that family can record
the supported transfer commands. The current KosmicKrisp queue is graphics,
compute, transfer. Native trim entrypoint is required at device creation;
the generated KHR alias is resolved only with the guest extension enabled.
Trim passes the exact owned native pool and flags zero, and does not clear
command recordings or pending references. The native call can release unused
pool memory while admitted command buffers remain valid.

Finite in-bounds integer negative-height viewports are accepted only when
maintenance1 is enabled. Bounds use min/max of the two Y endpoints, including
static full-target viewport compatibility and dynamic bounds. The native
driver receives the actual negative height. Depth range remains [0, 1].
Format feature transfer bits are exposed only for the implemented format
domain and actual native capability. RGBA8 linear/optimal transfer SRC/DST
queries reflect native bits, depth is destination-only. Pool capacity/maxSets
exhaustion returns VK_ERROR_OUT_OF_POOL_MEMORY when maintenance1 is enabled;
global emulator quota stays OUT_OF_DEVICE_MEMORY.

The restricted profile does not claim support for 3D-to-2D-array compatible
images, block compressed formats, arbitrary mip/layer/format combinations
or transfer-only native queues. No version bump.

Actual Bionic token, direct HAL SMP four instances, stock Android loader:
native static and dynamic negative viewport invert the asymmetric SPIR-V
triangle, each retaining 288 red and 736 blue pixels with red distribution
in the opposite half; original positive viewport still passes. Descriptor
pool exhaustion returns OUT_OF_POOL_MEMORY. Real trim is exercised while
future transfer commands are admitted, then actual copy/blit/resolve and
readback complete. Core/extension resolver disabled when not enabled.

## Maintenance2

`VK_KHR_maintenance2` has no new commands and no dependency in the fixed
registry. Advertise only actual native core 1.1 or real KHR driver extension.
`VkPhysicalDevicePointClippingProperties` uses a bounded Properties2 node
and the real native enumerated property (KosmicKrisp USER_CLIP_PLANES_ONLY).
`VkImageViewUsageCreateInfo` accepts a single reviewed pNext node on an
enabled device, exact nonzero view-capable usage subset of the owned image,
and propagates it to actual vkCreateImageView. The authoritative view usage
also gates framebuffer attachments and descriptor image binding. Arbitrary
pNext, usage expansion and wrong type are rejected.

Both mixed depth/stencil layouts are enabled for actual owned D32S8
attachments, with whole-image legacy and Sync2 transitions. A render pass
keeps its exact mixed layout in native depth attachment and reference.
Read-only depth forbids depth writes; read-only stencil requires KEEP
operations even when dynamic write masks are used. ClearAttachments rejects
writes to a read-only aspect. The existing bound full-image preclear/LOAD/
STORE and depth synchronization rules are retained. No input attachments,
tessellation, sampled depth or per-aspect subresource projection added.

Native GPU tests use two passes on each mixed layout:
* Read-only depth / writable stencil: clear depth .5/stencil 3, first draw
  writes stencil 5 but not depth, second uses EQUAL stencil 5 and LESS depth;
  288 red pixels in each pass, verifying actual stencil persistence and
  unchanged depth.
* Writable depth / read-only stencil: initial stencil 3 permits the first
  LESS depth test and writes depth; second pass has zero red because the
  depth is now equal, proving writable depth persisted.
* Actual color-only and sampled-only image views restrict host usage;
  direct probe rejects a sampled-only view as framebuffer, as well as
  an out-of-subset usage or pipeline writes to read-only aspect. Stock
  loader renders the valid restricted view and mixed layouts.
* Both native legacy and Sync2 barrier paths are used. No asynchronous
  graphics, no PGR1 behavior or version changes.

## Dynamic rendering dependency topology (next gates)

Exact entries in the pinned registry:
- Dynamic rendering requires ((Properties2 or Vulkan 1.1) +
  depth_stencil_resolve) OR Vulkan 1.2.
- Depth/stencil resolve requires create_renderpass2 OR Vulkan 1.2.
- Create_renderpass2 requires (multiview + maintenance2) OR Vulkan 1.1.
- Multiview requires Properties2 OR Vulkan 1.1 and **requires** the
  multiview feature. It must not be advertised as a false optional bit.

For the current Vulkan 1.0 guest the shortest path is therefore **actual
maintenance2, multiview, RenderPass2, depth/stencil resolve, dynamic
rendering**, enabling each chain in the guest device. Properties2 already
exists. Native capability snapshot: KosmicKrisp advertises all five KHR
device extensions, multiview=1 (geometry/tessellation multiview feature
bits false), maxMultiviewViewCount=32; supported native depth resolve
modes=47 and stencil=45. Native core13 dynamicRendering=1. Native 1.3 path
uses core negotiation; a native ceiling 1.1 KHR path will have to enable
the actual native RenderPass2 + depth/stencil resolve dependencies as well.

Do **not** bump the guest core to bypass this. The registry has 28 new 1.1
commands; 15 have an implemented spelling (including version enumeration
and KHR aliases), 13 remain: DispatchBase, SetDeviceMask, descriptor update
template create/destroy/update, sampler YCbCr conversion create/destroy,
physical device groups enumeration, device group peer memory features,
GetDeviceQueue2, external buffer/fence/semaphore properties. Coverage of
commands alone does not prove 1.1: required multiview and relevant shader
draw parameters, storage/capability/limit semantics are not present.
Vulkan 1.2 would add significantly more. Keep the core at 1.0.

Multiview gate (implemented below): real bounded array-layer images/views
and whole-array transfer/layout tracking are required; the original
maxImageArrayLayers=1 profile could not support multiview. Enable actual
host multiview feature only when requested; verify the Vulkan minimum
view-count domain, native properties, render-pass view masks, layered
attachments, actual shader ViewIndex and two distinct layer color patterns
via GPU readback. Keep optional geometry/tessellation false. Only then
advertise multiview. Next, real registry-backed RenderPass2 marshalling and
begin/subpass/end commands, reusing existing render-pass semantics, followed
by real depth/stencil resolve and its native mode/property validation.

Dynamic backend design: pipeline with renderPass=NULL and owned native
PipelineRenderingCreateInfo formats/view mask; separate typed active
rendering scope instead of invented framebuffer handles; validate color/
depth/stencil attachment views/usage/layout/ownership, extent/samples,
load/store/resolve and pipeline compatibility. Native feature negotiation
must enable only requested supported feature. Use ordinary synchronous
graphics completion initially (existing PGR1 epochs and pending refs remain
authoritative). Host native availability alone does not advertise the KHR
extension; no private guest API/extension, no synthetic dependency support.

### Actual native dynamic-rendering capability diagnostic

`tests/vulkan/native-dynamic-rendering-probe.c` loads the trusted native
ICD, queries the native feature, enables it explicitly, creates an actual
pipeline with null renderPass and PipelineRenderingCreateInfo, begins/ends
native rendering to an RGBA attachment, transitions and copies into a native
readback buffer. Both the native core 1.3 path and the actual native 1.1
instance KHR chain (explicit create_renderpass2, depth_stencil_resolve and
dynamic_rendering extensions) rendered 288 red + 736 blue pixels. Run:
`cc -std=c11 -Wall -Wextra -Werror -I/path/to/Vulkan-Headers/include tests/vulkan/native-dynamic-rendering-probe.c -o /tmp/dynamic-probe`,
then `/tmp/dynamic-probe /path/to/PodishKosmicKrisp [--khr]`.
This is native-only evidence, **not** guest dynamic rendering or a private
extension. Direct and stock Bionic enumeration verifies that the standard
dynamic rendering extension is not advertised yet.

## Multiview prerequisite: bounded owned array images

Ordinary emulator-owned optimal 2D images now allow up to six layers, bounded
by actual native image-format query, allocation quotas and supported sample/
format/usage. Linear images and imported PGR1 stay one layer. Array views
are native 2D_ARRAY views spanning the full image; no multiple mip levels
or partial-range views. Whole-array transitions, clear color/depth,
buffer↔image, copy, blit and resolve require exact layer coverage and equal
source/destination layer counts where applicable; guest remaining-layer
sentinels are normalized only for legal whole-range structures. Buffer
range validation multiplies by layer count before native conversion.
The existing whole-image layout/definition and typed pending-allocation
references therefore remain authoritative. Ordinary legacy framebuffers
still reject multi-layer images until the multiview render-pass contract.

Actual Native/SMP token/HAL and stock Android loader allocated six-layer
native array images/views and used six GPU-filled buffer intervals (six
distinct colors) through whole-array Copy2 upload/copy/blit/readback on the
future timeline FIFO. Actual 4x multi-layer clear/resolve returned all
6144 green pixels. The direct probe rejects a partial array barrier. No
multiview extension/feature is advertised by this prerequisite alone.

## Genuine standard VK_KHR_multiview

The guest enables the actual standard extension only with Properties2
available, trusted shader validator loaded, real native core 1.1 or KHR
extension and native multiview feature, native view-count/instance-index
and owned color/depth array capacity meeting the required minimum.
The pinned registry LP64 feature/property/render-pass structures are
validated. The guest advertises the implemented six views and
maxMultiviewInstanceIndex = 134217727 (the standard minimum), not the host's
32 / UINT32_MAX. Geometry and tessellation optional features remain false.
Guest feature request pNext is typed and bounded; only requested supported
multiview is enabled in the actual native device create chain. Enabling
the extension without the feature does not permit ViewIndex modules or
multiview rendering.

Actual legacy RenderPassMultiviewCreateInfo view masks, dependency offsets
and correlation arrays are copied into bounded host memory. Masks are
limited to bits 0..5; noncontiguous masks are legal; correlation masks are
disjoint subsets of the actual view union. Current supported one/two
subpass profile uses zero view offset and native same-view dependencies.
Framebuffer layers remain 1 with native array attachment views covering
the highest view bit. Depth/stencil is precleared for the whole array and
uses existing load/store and synchronization rules. Imported PGR1 cannot
be multiview. If color initial layout is UNDEFINED, full layer coverage
is required so the whole-image layout remains authoritative. Partial
masks with explicit uniform initial/final layout preserve unselected
layers; the whole image is marked defined only if already defined or all
layers were rendered and stored. No partial-layer transfer or mip layout
projection, asynchronous graphics, or multiview secondary recording.

Official pinned SPIRV-Tools still validates the original Vulkan 1.0
module. The reviewed metadata policy accepts only actual SPV_KHR_multiview
extension + MultiView capability and ViewIndex builtin in vertex/fragment
on a feature-enabled device. Direct ViewIndex loads have proven bound
0..5 for aggregate indexing. There are no fixture hashes or shader rewriting.
The supported direct nonindexed/indexed draw domain admits up to 16
instances and firstInstance+count-1 <= the advertised minimum index on
actual multiview pipelines. An InstanceIndex direct-access bound of zero
is tracked in shader/pipeline metadata and requires a one-instance,
firstInstance-zero draw; other arithmetic uses can receive the actual
large index. Existing vertex-buffer and indirect snapshot restrictions
remain, and ordinary nonmultiview draws keep their original constraints.

Real guest probe: one native draw (not six host repeated draws) into six
RGBA and six depth/stencil layers, with standard view mask 0x3f and
correlation mask. Actual vertex shader checks InstanceIndex equality at
134217727 and uses ViewIndex to shift geometry; fragment shader produces
six distinct colors from native ViewIndex. Each layer has 288 colored
and 736 background pixels, and centroid verifies the corresponding
geometry shift. A second pass with noncontiguous mask 0x21 and a different
legal fragment shader using bounded ViewIndex table indexing changes only
layers 0 and 5; all other layers retain their original color and geometry.
Actual depth/stencil clear and testing across all views are included.
Direct tests reject mask bit 6, disabled-feature shader module, unsupported
geometry multiview feature and partial-array barrier before native use.
Native Bionic token, SMP HAL four independent instances, native API
ceiling 1.1 (actual core multiview; other promoted KHR paths), stock SMP
Android libvulkan, old graphics/data plane and stock PGR1 three-frame
Wayland presentation all pass. This is an actual restricted multiview
extension domain, not a claim of full Vulkan 1.1 conformance.
Next prerequisite is real RenderPass2, then depth/stencil resolve and
dynamic rendering. No private extension or guest version change.

## Standard RenderPass2 prerequisite

`VK_KHR_create_renderpass2` is advertised only with actual native
core 1.2 or KHR support plus available guest multiview+maintenance2.
Device creation requires both prerequisite extensions enabled even when
multiview feature itself is disabled. A native effective 1.1 session enables
the actual native KHR extension. All four native Create/Begin/Next/End
RenderPass2 entrypoints must resolve; no lowered no-op thunks.

The legacy and new APIs share attachment/layout/format/dependency
validation and the same typed render-pass/framebuffer/pipeline/recording
lifecycle. Reviewed LP64 AttachmentDescription2, AttachmentReference2,
SubpassDescription2, SubpassDependency2, RenderPassCreateInfo2,
SubpassBegin/EndInfo are bounded snapshots. Nested pNext not implemented
by this slice fails closed; native arrays contain only host-owned pointers.
View masks, correlation masks and zero view offsets reuse the multiview
validator. Retains one color + optional depth, one/two subpass profile;
no input/resolve/preserve attachments yet. Actual native v2 command
begin/next/end shares legacy state validation; API family stays consistent
per render-pass recording. No asynchronous graphics change.

Actual stock and direct Bionic probe renders full legacy six views first,
then native RenderPass2 color+depth with mask 0x21, then two native
RenderPass2 subpasses with distinct masks 0x02 and 0x10 and real native
NextSubpass2. Per-layer ViewIndex colors and vertex shift verify exactly
the selected layers changed; unselected layers retained previous pixels.
All four KHR commands execute; direct missing dependencies, disabled
resolver and malformed nested pNext are rejected. Native token, SMP HAL
four concurrent lifetimes, actual API ceiling1.1 native KHR path and stock
SMP all pass. Depth/stencil resolve is a separate next gate.

## Standard depth/stencil resolve prerequisite

The standard `VK_KHR_depth_stencil_resolve` is offered only when RenderPass2
is actually available, with guest enablement contingent on RenderPass2
(and transitively maintenance2/multiview). On the host, core 1.2 or the actual
KHR extension is required. PhysicalProperties2 is queried on the real
driver. The restricted profile intersects resolve modes with the standard
depth (SAMPLE_ZERO/AVERAGE/MIN/MAX) and stencil (SAMPLE_ZERO/MIN/MAX)
domain, checks SAMPLE_ZERO on both aspects, and checks native 4x
RGBA8 and D32S8 attachment support. Independence flags are actual native
values. The native KHR dependency is enabled on the native 1.1 path.

Supported domain: one inline subpass, one 4x RGBA8 color attachment,
one 4x D32_SFLOAT_S8_UINT depth/stencil attachment and one single-sample
D32S8 resolve attachment, both depth/stencil images pre-cleared and
explicitly transitioned to DEPTH_STENCIL_ATTACHMENT_OPTIMAL, LOAD/STORE.
Only one-bit supported resolve modes, not both NONE; differing modes
must satisfy native independence properties. Whole-array multiview resolve,
depth-only formats, arbitrary layouts, and other sample counts remain
outside this slice. The target is independently typed, retained by the
framebuffer and command's used-image/view lists, and must not alias the
source. Both source and target state commit only after native completion.
No software resolve and no guest pointer passed to native.

Real Bionic test uses the generated token, HAL wrapper (four concurrent
SMP owners), host native 1.1 KHR path and stock Android loader. A 4x
source is precleared depth .5/stencil 3, the different single-sample
target .1/stencil 7. Native RenderPass2 performs depth/stencil resolve,
then another pass renders a triangle with fixed-function depth EQUAL .5
and stencil EQUAL. Readback shows 288 red and 736 blue pixels for
SAMPLE_ZERO both, SAMPLE_ZERO depth + NONE stencil (reference 7),
and MIN depth/MAX stencil (uniform source samples). This verifies both
aspects and NONE preservation, not differences between individual samples
for MIN/MAX. Direct probes reject unsupported stencil AVERAGE and wrong
attachment reference. The 58 generated LP64 structure ABI checks and
10 Python generation tests pass. No version number change.

## Standard dynamic rendering

`VK_KHR_dynamic_rendering` is now an actual negotiated extension in the
restricted guest profile, not a private opcode exposed as a guest API.
Guest availability and device enablement require the entire standard
Vulkan 1.0 dependency chain: Properties2, maintenance2, multiview,
RenderPass2, depth/stencil resolve. Native effective API 1.3 uses the core
commands; lower native API requires the actual KHR extension and native
prerequisite extensions when not promoted. The real
`VkPhysicalDeviceDynamicRenderingFeatures` is queried and only the
requested, supported feature bit is chained into native device creation.
Both KHR command thunks are generated from the pinned registry, with
no core 1.3 symbol advertisement and no version bump.

`VkPipelineRenderingCreateInfo`, `VkRenderingInfo` and each
`VkRenderingAttachmentInfo` are independent checked snapshots. Pipeline
creation shares actual vertex/fragment shader, descriptor, push,
multisampling, dynamic state, blend and depth/stencil validation with
render-pass pipelines. There is no synthetic native render pass or
framebuffer: the command buffer holds an explicit dynamic render scope
(width/height, samples, view mask, depth presence and attachment state).
Bind/draw verify pipeline/scope compatibility, and an active scope prevents
transfer/compute, nesting, secondary execution and command-buffer completion.
All views and source/resolve images use the existing owner and used-resource
lists. Destruction invalidates recorded uses; image layout/definition
commits after native synchronous graphics completion as before.

Bounded domain: one whole-image RGBA8 color attachment, explicit
COLOR_ATTACHMENT_OPTIMAL, CLEAR or LOAD / STORE or DONT_CARE, 1x or
actual native 4x samples; optional D32S8 depth+stencil in one combined
attachment (both LOAD/STORE, preclear and explicit depth layout).
Optional 4x color AVERAGE resolve to distinct 1x RGBA8, or actual
depth/stencil resolve modes to a distinct precleared 1x D32S8 target, with
native independent-mode properties respected. Native view mask support
uses the existing six-view whole-array policy, with exact pipeline/scope
view mask matching. Outside domain: multiple color attachments, arbitrary
renderArea, depth-only/stencil-only attachment formats, independent
depth/stencil layouts, suspend/resume flags, dynamic secondary inheritance,
imported PGR1 images in the dynamic scope, local read and unrestricted
sample counts. Multiview occlusion is rejected (native multiview queries
consume multiple slots, whereas the existing state machine tracks one).
Transfer/barrier operations still use the bounded existing API.

For synchronization, fixed-function depth/stencil attachment resolve uses
the color-output stage and color-attachment access bits even for depth
formats. The checked legacy and sync2 barrier path now accepts the
combined depth/color stage/access scope on depth attachment layout when
the depth-resolve capability is enabled and widens the reviewed native
depth barriers conservatively. Color barriers accept and cover attachment
read+write for LOAD and resolve operations. See Khronos Vulkan
[Render Pass synchronization](https://docs.vulkan.org/spec/latest/chapters/renderpass.html).
The tests explicitly use the combined scope for depth resolve.

Real Bionic GPU tests: RenderPass2 depth/stencil resolve followed by
dynamic-rendering pipeline and EQUAL tests (288 red/736 blue in each
of three modes); two further dynamic-rendering passes with actual native
4x color AVERAGE resolve (1024 blue pixels), depth/stencil SAMPLE_ZERO
both and depth SAMPLE_ZERO/stencil NONE, then dynamic depth/stencil
validation draws (288/736). Six-view multiview test adds a native dynamic
rendering mask 0x0c and validates untouched layers, then LOAD/STORE with
all views preserves all pixels. Direct tests reject feature requests
without the enabled extension, missing dependencies, invalid feature bool,
commands with the extension enabled but feature disabled, and unsupported
rendering flags. Native core route and native API-ceiling 1.1 KHR route
run against KosmicKrisp; stock Android 13 loader uses the actual standard
KHR commands. No other host driver or software pixels.
