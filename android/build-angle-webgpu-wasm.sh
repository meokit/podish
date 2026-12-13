#!/usr/bin/env bash
set -euo pipefail

if [[ $# != 2 ]]; then
    echo "Usage: $0 BUILD_ROOT OUTPUT_DIRECTORY" >&2
    exit 2
fi

android_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
mkdir -p -- "$1" "$2"
build_root="$(cd -- "$1" && pwd -P)"
output="$(cd -- "$2" && pwd -P)"
angle="$build_root/angle"
emsdk="$build_root/emsdk"
emsdk_revision=948c31acd3f369a5da276e33ab2ed57108c165e5
emscripten_version=5.0.6

bash "$android_dir/build-angle-webgpu.sh" --prepare-only "$build_root"

# 0029 supersedes parts of 0010, 0017 and 0027; 0030 touches adjacent
# translator context; 0031 extends 0013 and 0034 extends texture storage/view
# handling in 0013/0028/0031. 0036 and 0037 specialize the binding layouts
# from earlier sampler patches; 0038 extends WGSL emission, and 0039
# specializes read-only draw passes. 0040 separates logical uniform-block size
# from WGSL trailing storage alignment; 0041 applies the computed CPU texture
# unpack skip. For an incremental rebuild,
# briefly restore the previous patch level so every prerequisite can still be
# checked/applied in order. Never treat a failed old reverse-check as evidence
# that those overwritten hunks need to be applied over the final source.
packed_vertex_patch="$android_dir/angle-webgpu/0029-pack-webgpu-vertex-buffer-slots.patch"
flat_varying_patch="$android_dir/angle-webgpu/0030-preserve-wgsl-flat-varyings-and-boolean-mix.patch"
legacy_luminance_patch="$android_dir/angle-webgpu/0031-preserve-legacy-luminance-sampling.patch"
triangle_fan_patch="$android_dir/angle-webgpu/0032-emulate-webgpu-triangle-fans.patch"
framebuffer_winding_patch="$android_dir/angle-webgpu/0033-correct-webgpu-framebuffer-winding.patch"
texture_mip_contents_patch="$android_dir/angle-webgpu/0034-preserve-webgpu-texture-mip-contents.patch"
npot_texture_patch="$android_dir/angle-webgpu/0035-enable-webgpu-oes-texture-npot.patch"
texture_binding_patch="$android_dir/angle-webgpu/0036-select-webgpu-texture-binding-layouts.patch"
depth_sampling_patch="$android_dir/angle-webgpu/0037-sample-webgpu-depth-without-comparison.patch"
switch_default_patch="$android_dir/angle-webgpu/0038-complete-wgsl-switch-default.patch"
readonly_depth_patch="$android_dir/angle-webgpu/0039-preserve-readonly-depth-stencil-passes.patch"
uniform_tail_patch="$android_dir/angle-webgpu/0040-preserve-logical-uniform-block-size.patch"
unpack_skip_patch="$android_dir/angle-webgpu/0041-preserve-webgpu-unpack-skip.patch"
astc_patch="$android_dir/angle-webgpu/0042-enable-native-webgpu-astc-ldr.patch"
mapped_write_patch="$android_dir/angle-webgpu/0043-write-tight-rgba8-to-webgpu-mapped-range.patch"
mapped_rows_patch="$android_dir/angle-webgpu/0044-write-pitched-rgba8-to-webgpu-mapped-range.patch"
external_upload_patch="$android_dir/angle-webgpu/0045-use-bounded-external-texture-upload-source.patch"
buffer_mapped_write_patch="$android_dir/angle-webgpu/0046-write-buffer-mapped-range-directly.patch"
pbo_snapshot_patch="$android_dir/angle-webgpu/0047-snapshot-aligned-pbo-uploads-on-gpu.patch"
external_buffer_patch="$android_dir/angle-webgpu/0048-consume-retained-buffer-sources-directly.patch"
pbo_direct_patch="$android_dir/angle-webgpu/0049-copy-pbo-directly-to-allocated-textures.patch"
readback_direct_patch="$android_dir/angle-webgpu/0050-read-mapped-pixels-into-transport-output.patch"
readback_buffer_patch="$android_dir/angle-webgpu/0051-read-only-buffer-mapped-output.patch"
readback_seed_patch="$android_dir/angle-webgpu/0052-seed-pixel-output-only-on-native-fallback.patch"
vertex_fetch_patch="$android_dir/angle-webgpu/0053-fetch-uscaled-short2-without-readback.patch"
for patch in "$vertex_fetch_patch" "$readback_seed_patch" "$readback_buffer_patch" "$readback_direct_patch" "$pbo_direct_patch" "$external_buffer_patch" "$pbo_snapshot_patch" "$buffer_mapped_write_patch" "$external_upload_patch" "$mapped_rows_patch" "$mapped_write_patch" "$astc_patch" "$unpack_skip_patch" "$uniform_tail_patch" "$readonly_depth_patch" "$switch_default_patch" "$depth_sampling_patch" "$texture_binding_patch" "$npot_texture_patch" "$texture_mip_contents_patch" "$framebuffer_winding_patch" "$triangle_fan_patch" "$legacy_luminance_patch" "$flat_varying_patch" "$packed_vertex_patch"; do
    if git -C "$angle" apply --reverse --check "$patch" 2>/dev/null; then
        git -C "$angle" apply --reverse "$patch"
    fi
done

for patch in "$android_dir/angle-webgpu/0002-adapt-webgpu-backend-to-emdawn.patch" \
             "$android_dir/angle-webgpu/0003-render-to-webgpu-texture-surfaces.patch" \
             "$android_dir/angle-webgpu/0004-fix-wgsl-fragcoord-reference.patch" \
             "$android_dir/angle-webgpu/0005-lower-wgsl-float-classification.patch" \
             "$android_dir/angle-webgpu/0006-uniquify-wgsl-hoisted-variables.patch" \
             "$android_dir/angle-webgpu/0007-resolve-multisampled-color-blits.patch" \
             "$android_dir/angle-webgpu/0008-splat-scalar-wgsl-math-builtin-arguments.patch" \
             "$android_dir/angle-webgpu/0009-match-render-pipeline-sample-count.patch" \
             "$android_dir/angle-webgpu/0010-fix-wgpu-index-staging-readback.patch" \
             "$android_dir/angle-webgpu/0011-flush-shared-eglimage-uploads.patch" \
             "$android_dir/angle-webgpu/0012-use-window-origin-for-webgpu-surfaces.patch" \
             "$android_dir/angle-webgpu/0013-preserve-texture-alpha-swizzles.patch" \
             "$android_dir/angle-webgpu/0014-correct-webgpu-fragment-coordinates.patch" \
             "$android_dir/angle-webgpu/0015-map-webgpu-gles-buffers.patch" \
             "$android_dir/angle-webgpu/0016-lower-wgsl-unsigned-shift-counts.patch" \
             "$android_dir/angle-webgpu/0017-rebind-new-active-vertex-slots.patch" \
             "$android_dir/angle-webgpu/0018-preserve-deferred-index-binding.patch" \
             "$android_dir/angle-webgpu/0019-flatten-wgsl-sampler-array-bindings.patch" \
             "$android_dir/angle-webgpu/0020-complete-wgsl-function-returns.patch" \
             "$android_dir/angle-webgpu/0021-bind-wgsl-user-uniform-blocks.patch" \
             "$android_dir/angle-webgpu/0022-lower-wgsl-matrix-inverse.patch" \
             "$android_dir/angle-webgpu/0023-lower-wgsl-shadow-sampler-parameters.patch" \
             "$android_dir/angle-webgpu/0024-fix-wgsl-point-size-symbol.patch" \
             "$android_dir/angle-webgpu/0025-lower-wgsl-array-texel-fetch.patch" \
             "$android_dir/angle-webgpu/0026-preserve-wgsl-integer-clear-values.patch" \
             "$android_dir/angle-webgpu/0027-preserve-wgsl-sparse-vertex-buffer-slots.patch" \
             "$android_dir/angle-webgpu/0028-correct-wgpu-layered-mipmap-views.patch" \
             "$packed_vertex_patch" \
             "$flat_varying_patch" \
             "$legacy_luminance_patch" \
             "$triangle_fan_patch" \
             "$framebuffer_winding_patch" \
             "$texture_mip_contents_patch" \
             "$npot_texture_patch" \
             "$texture_binding_patch" \
             "$depth_sampling_patch" \
             "$switch_default_patch" \
             "$readonly_depth_patch" \
             "$uniform_tail_patch" \
             "$unpack_skip_patch" \
             "$astc_patch" \
             "$mapped_write_patch" \
             "$mapped_rows_patch" \
             "$external_upload_patch" \
             "$buffer_mapped_write_patch" \
             "$pbo_snapshot_patch" \
             "$external_buffer_patch" \
             "$pbo_direct_patch" \
             "$readback_direct_patch" \
             "$readback_buffer_patch" \
             "$readback_seed_patch" \
             "$vertex_fetch_patch"; do
    if ! git -C "$angle" apply --reverse --check "$patch" 2>/dev/null; then
        git -C "$angle" apply "$patch"
    fi
done

if [[ ! -d "$emsdk" ]]; then
    git init --quiet "$emsdk"
    git -C "$emsdk" fetch --depth=1 https://github.com/emscripten-core/emsdk.git "$emsdk_revision"
    git -C "$emsdk" checkout --detach FETCH_HEAD
fi
if [[ "$(git -C "$emsdk" rev-parse HEAD)" != "$emsdk_revision" ]]; then
    echo "Expected emsdk revision $emsdk_revision in $emsdk" >&2
    exit 1
fi

if [[ ! -x "$emsdk/upstream/emscripten/emcc" ]]; then
    "$emsdk/emsdk" install "$emscripten_version"
fi
"$emsdk/emsdk" activate "$emscripten_version"
# emsdk's env script probes unset variables.
set +u
source "$emsdk/emsdk_env.sh"
set -u

native_out="$angle/out/podish-webgpu"
ninja -C "$native_out" gen/angle/ANGLEShaderProgramVersion.h gen/angle/angle_commit.h \
    gen/third_party/dawn/include/dawn/dawn_proc_table.h

emdawn_out="$build_root/emdawn-build"
emcmake cmake -S "$angle/third_party/dawn" -B "$emdawn_out" -G Ninja \
    -DCMAKE_BUILD_TYPE=Release -DDAWN_ENABLE_INSTALL=OFF \
    -DDAWN_BUILD_TESTS=OFF -DDAWN_BUILD_SAMPLES=OFF -DDAWN_USE_GLFW=OFF \
    -DTINT_BUILD_TESTS=OFF -DTINT_BUILD_CMD_TOOLS=OFF -DDAWN_BUILD_PROTOBUF=OFF \
    "-DDAWN_ABSEIL_DIR=$angle/third_party/abseil-cpp" "-DDAWN_JINJA2_DIR=$angle/third_party/jinja2" \
    "-DDAWN_MARKUPSAFE_DIR=$angle/third_party/markupsafe"
cmake --build "$emdawn_out" --target emdawnwebgpu_c

wasm_out="$build_root/wasm-angle"
emdawn_gen="$emdawn_out/gen/src/emdawnwebgpu"
"${EMSDK_PYTHON:-python3}" "$android_dir/angle-webgpu/build-wasm-graph.py" \
    "$angle" "$native_out" "$emdawn_gen" "$wasm_out"
ninja -C "$wasm_out"

cd -- "$wasm_out"
emcc -std=c11 -O1 -I "$angle/include" -DEGL_NO_X11 -c "$android_dir/angle-webgpu/host-probe.c" -o host-probe.o
gl_exports="$("${EMSDK_PYTHON:-python3}" "$android_dir/angle-webgpu/gles-exports.py" \
    "$android_dir/../graphics/guest/include/GLES3/gl3.h" "$output/gles-commands.mjs")"
egl_exports='["_main","_podish_angle_webgpu_draw","_podish_angle_webgpu_device","_podish_angle_webgpu_surface","_podish_angle_webgpu_render_surface","_podish_angle_webgpu_release_surface","_podish_angle_webgpu_create_context","_podish_angle_webgpu_destroy_context","_podish_angle_webgpu_current","_podish_angle_webgpu_image","_podish_angle_webgpu_destroy_image","_podish_angle_webgpu_target_image","_podish_angle_webgpu_index_range","_podish_angle_webgpu_upload_2d","_podish_angle_webgpu_upload_buffer","_wgpuTextureRelease","_malloc","_free"]'
exports="$("${EMSDK_PYTHON:-python3}" -c 'import json,sys; print(json.dumps(json.loads(sys.argv[1]) + ["_" + n for n in json.loads(sys.argv[2])]))' "$egl_exports" "$gl_exports")"
async_exports="$("${EMSDK_PYTHON:-python3}" -c 'import json,sys; print(json.dumps(["main","podish_angle_webgpu_draw","podish_angle_webgpu_device","podish_angle_webgpu_render_surface","podish_angle_webgpu_index_range","podish_angle_webgpu_upload_2d","podish_angle_webgpu_upload_buffer"] + json.loads(sys.argv[1])))' "$gl_exports")"
em++ -O1 -sJSPI=1 -sMODULARIZE=1 -sINVOKE_RUN=0 -sENVIRONMENT=web,worker -sUSE_ZLIB=1 \
    -sSTACK_SIZE=1MB -sALLOW_MEMORY_GROWTH=1 \
    "-sJSPI_EXPORTS=$async_exports" "-sEXPORTED_FUNCTIONS=$exports" \
    '-sEXPORTED_RUNTIME_METHODS=["HEAPU8","WebGPU","UTF8ToString"]' \
    host-probe.o @angle-objects.rsp "$emdawn_out/src/emdawnwebgpu/libemdawnwebgpu_c.a" \
    --js-library="$emdawn_gen/library_webgpu_enum_tables.js" \
    --js-library="$emdawn_gen/library_webgpu_generated_sig_info.js" \
    --js-library="$emdawn_gen/library_webgpu_generated_struct_info.js" \
    --js-library="$angle/third_party/dawn/third_party/emdawnwebgpu/pkg/webgpu/src/library_webgpu.js" \
    --js-library="$android_dir/angle-webgpu/mapped-rows-library.js" \
    --js-library="$android_dir/angle-webgpu/external-upload-library.js" \
    -o "$output/angle-webgpu.mjs"
cp -- "$android_dir/angle-webgpu/probe.html" "$output/probe.html"
