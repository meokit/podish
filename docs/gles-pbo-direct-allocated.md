# Matching PBO Image: direct copy into allocated sampled texture

> Historical qualification at `f7a985b2`. Mode selectors and build
> commands below describe that archived stage. Current Browser builds
> use [the single Shared Sync transport](gles-browser-sync-only.md).

0049 extends the GPU-only [snapshot route](gles-pbo-gpu-snapshot.md).
No CPU readback is used by either selected path.

Immediate source-to-texture transfer is allowed only for the existing
compatible owned 2D allocated mip, native logical/actual format identity,
single layer/sample, valid CopyDst usage, matching exact row/block
layout and bounded source/destination ranges. No pending target
staged updates or pending redefined texture levels are present. For
ordering conservatism the texture must **never have been a framebuffer
attachment** (existing TextureState flag), so deferred framebuffer
clear ownership is not bypassed. EGLImage/shared ownership, lazy mip
allocation, pending staged/redefinition state and nonmatching layouts
retain the previously qualified GPU snapshot or checked CPU fallback.

The actual PBO is unmapped before recording the ordered
copyBufferToTexture. The command is submitted before returning from
the GLES entry; a subsequent PBO write/map/delete cannot affect
the already-queued texture content. Earlier active render passes are
closed by the existing command encoder mechanism; the texture observer
notification is the same as for a staged update.

| Selected target state | CPU copies | GPU copies |
| --- | ---: | ---: |
| allocated compatible sampled level, clear target queue | 0 | 1 |
| lazy or ineligible level, matching layout | 0 | 2 |
| nonmatching layout | existing checked fallback | existing |

The new strict RGBA8 fixture first tests the unchanged FBO/snapshot
route, then creates a different texture that has never been attached,
materializes its storage by sampling, performs matching PBO subimage
and image redefinition, overwrites the source immediately and reads
the exact original sampled colors. The prior aligned ASTC snapshot
fixture also samples before the subsequent PBO subimage. Private
diagnostic JS instrumentation records the actual GPU source usage
of copyBufferToTexture separately from GPU snapshot copyBufferToBuffer.
No diagnostic timing is mixed with performance samples.

No Guest ABI, memory or scheduler changes; this is a narrow ANGLE
WebGPU backend implementation. Full Android HOME/P02/game gates are
not implied by the standalone/wire qualification.

## Actual wire qualification

On the combined noninstrumented module (hashes in
[Buffer one-copy report](gles-buffer-one-copy.md)), the actual AArch64
RGBA8 fixture exited zero on both the controlled staged site and
fresh published site. The two eligible allocated operations took
276/240 us on the controlled site, 269/214 us on the fresh site
(SubImage/Image respectively, 4 MiB each). These are single ioctl
samples, not GPU completion and not a paired speedup claim.

In a separate instrumented module with identical Wasm, the RGBA8
fixture exited zero and recorded exactly four 4 MiB GPU snapshot copies
and two direct 1024x1024 PBO-to-texture copies. The all-28-format ASTC
fixture also exited zero; the diagnostic recorded one 768-byte GPU
snapshot and one direct 64x12 ASTC PBO-to-texture copy. No diagnostic
measurements enter the performance table. Both sampled overwrite
checks preserve the data present at the earlier GLES call. The
noninstrumented ASTC run also passed the 4K and independent-reference
checks. Diagnostic traces: `diagnostic-pbo-image/console.log` and
`fresh-astc-module-diagnostic/console.log` in the same evidence directory.

The combined module additionally passed all seven standalone runners
(Godot ES3, Godot WGSL, legacy luminance, NPOT, sampler arrays, triangle
fan and vertex attributes). The fresh ordinary Worker PBO/Buffer/ES3
controls passed. Both formatted C fixtures were compiled again with
`-Wall -Wextra -Werror` after the commit hook. The patches pass forward
application checks against their respective predecessor source trees.
