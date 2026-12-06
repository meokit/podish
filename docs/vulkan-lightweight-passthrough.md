# Vulkan lightweight passthrough — Milestone 1

The new wire personality is **generated but not embedded as the active guest
driver** in this milestone. The legacy DirectVulkanDevice still handles the
existing embedded token/HAL resources. Milestone 2 can switch the resources
and dispatcher together; exposing the full symbols before that would advertise
commands the legacy host cannot execute.

## Generation

The pinned Vulkan-Headers registry is updated explicitly, with the source
SHA256 enforced by `update_vulkan_registry.py`. Normal builds consume only the
checked-in JSON and Python standard library.

```sh
python3 graphics/bridge/generate.py .tmp/libvulkan-podish.so --full \
  --passthrough-host .tmp/PassthroughVulkanGenerated.g.cs
python3 graphics/bridge/generate.py .tmp/vulkan.podish-direct.so --full --hal
```

Native AArch64 MSBuild generates the new ELFs under
`$(IntermediateOutputPath)graphics/passthrough/` and compiles
`PassthroughVulkanGenerated.g.cs` alongside the old dispatcher. Browser and
GLES generation are unchanged.

- The registry retains the complete core and promoted metadata for ABI audits,
  separately from the extension eligibility list. The explicit whitelist
  excludes the blacklist and unreachable conditional requirements (e.g.
  presentation commands in VK_KHR_device_group). Membership is an upper
  bound, not a claim that the host supports an extension.
- Existing opcodes are retained. New symbol spellings use IDs starting at
  0x200, including distinct IDs for core/extension aliases. ProcAddr functions
  are entirely guest-local. Their shared sorted table contains relative
  offsets (no host or absolute virtual addresses), opcode and scope/check
  flags. The binary search uses unsigned ASCII byte comparisons.
- The ioctl frame retains operation/result at word 0, descriptor at word 7,
  and initial arguments at words 1–6. Remaining arguments occupy words 8
  onward, rounded to an even word count. Existing 8/12/14-word requests are
  unchanged. The full HAL still exports only HMI with five RELATIVE
  relocations, and the existing loader-owned wrapper layout is unchanged.

## Host integration boundary

Mode A: `PassthroughVulkanGenerated` provides command/parameter/extension
and aggregate metadata, dependency evaluation, typed unmanaged calls, frame
decoding, recursive field marshalling, and pNext traversal. The generated
dispatcher selects a manual operation or native call; it does not implement
guest memory access, driver loading, handle lifetime, capacity/feature
policy, or asynchronous scheduler integration. Those belong to the small
Milestone 2 runtime.

`ICallContext` is responsible for resolution and translating the outer call
arguments, as well as completing output and handle lifetime changes.
`IFieldTranslator` supplies bounded memory access/allocation, handle mapping,
input/output and selector decisions, and bookkeeping for original guest
pointers. The generated field code handles POD copies, handle arrays, nested
aggregates, local count expressions, multi-level pointers and bounded
NUL-terminated strings. It never writes a native pointer into a guest
structure. Output pointer arrays use their original guest addresses and
capacity. Context-specific opaque buffers without a registry length
(e.g. descriptor update template data or Android native buffer handles)
require explicit handling; the generated code does not guess sizes.

A pNext walk checks both depth and cycles. Unknown or unavailable input nodes
fail closed; unknown or unavailable output nodes are skipped. Output copying
uses the original guest addresses and does not overwrite guest pNext links.
The runtime must use the generated availability data with real host/guest
capability gates, including core-promoted features that cannot safely cross
address spaces. Metadata for these core structures is not permission to expose
their functionality.

Mode B remains a design-only alternative. This milestone implements and
validates only the mode A generator; no mode B runtime is introduced.

## Gate 1 checks

```sh
(cd graphics/bridge && python3 -m unittest discover -p 'test_*.py' -v)
python3 tests/vulkan/verify-passthrough-abi.py /path/to/pinned/Vulkan-Headers/include
python3 tests/vulkan/verify-passthrough-generated.py --dotnet ./.tmp/dotnet12-sdk/dotnet
python3 graphics/generate.py --check
./.tmp/dotnet12-sdk/dotnet build Podish.Cli -c Release -p:FiberishSkipNativeBuild=true
```

The ABI check compiles static assertions with both ARM64 Darwin clang and
AArch64 Android NDK clang. The four private Android native-buffer declarations
are separately spelled out because Khronos intentionally omits them from the
public headers. The smoke test exercises the generated C# code directly,
without loading a Vulkan driver.
