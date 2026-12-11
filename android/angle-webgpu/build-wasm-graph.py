import argparse
import re
import shlex
import subprocess
from pathlib import Path


NATIVE_ANGLE_SOURCES = {
    "src/common/system_utils_apple.cpp",
    "src/common/system_utils_ios.cpp",
    "src/common/system_utils_mac.cpp",
    "src/gpu_info_util/SystemInfo_libpci.cpp",
    "src/gpu_info_util/SystemInfo_vulkan.cpp",
    "src/gpu_info_util/SystemInfo_x11.cpp",
    "src/image_util/AstcDecompressor.cpp",
    "src/libANGLE/renderer/wgpu/wgpu_proc_utils.cpp",
    "src/libEGL/egl_loader_autogen.cpp",
}

HOST_DEFINES = (
    "-DABSL_", "-DANGLE_HAS_ASTCENC", "-DANGLE_HAS_LIBVULKAN", "-DANGLE_HAS_ZSTD",
    "-DANGLE_USE_ABSEIL", "-DANGLE_USE_CUSTOM_LIBVULKAN", "-DANGLE_USE_EGL_LOADER",
    "-DANGLE_USE_PERFETTO", "-DANGLE_USE_VULKAN_SYSTEM_INFO", "-DCR_CLANG", "-DCR_XCODE",
    "-DDYNAMIC_ANNOTATIONS", "-DPROTOBUF", "-DVK_USE_PLATFORM", "-DUNSAFE_BUFFERS_BUILD",
    "-D_FORTIFY_SOURCE", "-D_LIBCPP", "-D__ARM_NEON", "-D__DATE__", "-D__TIME__", "-D__TIMESTAMP__",
)


def write_if_changed(path, content):
    path.parent.mkdir(parents=True, exist_ok=True)
    if not path.exists() or path.read_text() != content:
        path.write_text(content)


def read_angle_sources(angle, native_out):
    # GN supplies the source and per-target define list. Dawn's native libraries,
    # Chromium's tracing, and the system EGL loader are outside the Wasm build.
    commands = subprocess.check_output(
        ["ninja", "-t", "commands", "libEGL", "libGLESv2"], cwd=native_out, text=True
    )
    sources = {}
    for command in commands.splitlines():
        if " -c " not in command:
            continue
        tokens = shlex.split(command)
        index = tokens.index("-c")
        path = (native_out / tokens[index + 1]).resolve()
        if path.suffix not in (".c", ".cc", ".cpp") or not path.is_relative_to(angle / "src"):
            continue
        source = path.relative_to(angle).as_posix()
        if source in NATIVE_ANGLE_SOURCES or source.startswith(("src/common/gl/", "src/common/vulkan/")):
            continue
        defines = [arg for arg in tokens[:index] if arg.startswith("-D") and not arg.startswith(HOST_DEFINES)]
        sources.setdefault(path, defines)

    sources[angle / "src/common/system_utils_linux.cpp"] = []
    sources[angle / "src/gpu_info_util/SystemInfo_linux.cpp"] = []
    sources[angle / "src/image_util/AstcDecompressorNoOp.cpp"] = []
    sources[angle / "third_party/zlib/google/compression_utils_portable.cc"] = ["-DUSE_SYSTEM_ZLIB"]
    return sources


def generate_proc_table(angle, native_out, emdawn_gen, wasm_out):
    # Use the native table's field names and Emdawn's own types and ABI. The
    # renderer's shared helpers take the table, while the browser creates its
    # own device and skips native handle import extensions.
    native_table = (native_out / "gen/third_party/dawn/include/dawn/dawn_proc_table.h").read_text()
    emdawn_header = (emdawn_gen / "include/webgpu/webgpu.h").read_text()
    functions = set(re.findall(r"\b(wgpu\w+)\(", emdawn_header))
    upstream_backend = angle / "src/libANGLE/renderer/wgpu"
    backend = "\n".join(path.read_text() for path in upstream_backend.iterdir() if path.suffix in (".cpp", ".h"))
    names = set(re.findall(r"\b\w+\b", backend))
    fields = []
    assignments = []
    for proc, member in re.findall(r"\b(WGPUProc\w+) (\w+) = nullptr;", native_table):
        function = "wgpu" + proc.removeprefix("WGPUProc")
        if function in functions and (member in names or member.endswith(("AddRef", "Release"))):
            fields.append(f"    {proc} {member} = nullptr;\n")
            assignments.append(f"        .{member} = {function},\n")

    headers = wasm_out / "include/dawn"
    write_if_changed(headers / "webgpu.h", "#pragma once\n#include <webgpu/webgpu.h>\n")
    write_if_changed(
        headers / "dawn_proc_table.h",
        "#pragma once\n#include <webgpu/webgpu.h>\nstruct DawnProcTable {\n" + "".join(fields) + "};\n",
    )
    proc_source = wasm_out / "webgpu-procs.cpp"
    write_if_changed(
        proc_source,
        '#include <dawn/dawn_proc_table.h>\n'
        '#include "libANGLE/renderer/wgpu/wgpu_proc_utils.h"\n\n'
        'namespace rx::webgpu {\n'
        'const DawnProcTable &GetDefaultProcTable() {\n'
        '    static const DawnProcTable procs{\n' + "".join(assignments) +
        '    };\n    return procs;\n}\n}\n',
    )
    return proc_source


def ninja_path(path):
    return str(path).replace("$", "$$").replace(" ", "$ ").replace(":", "$:")


def generate_ninja(sources, angle, native_out, emdawn_gen, wasm_out):
    includes = [
        wasm_out / "include", emdawn_gen / "include", angle / "include", angle / "src",
        angle / "src/common/base", angle / "src/common/third_party/xxhash/src",
        angle / "third_party/dawn/include", angle / "third_party/zlib/google", native_out / "gen/angle",
    ]
    base_flags = ["-O1", "-DEMSCRIPTEN", "-DEGL_NO_X11", "-DANGLE_STD_ASYNC_WORKERS=0", "-DNDEBUG", "-sUSE_ZLIB=1"]
    base_flags += [f"-I{path}" for path in includes]
    rules = ["rule cc\n  command = $compiler $flags -MMD -MF $out.d -c $in -o $out\n  depfile = $out.d"]
    objects = []
    for source, defines in sources.items():
        relative = source.relative_to(angle) if source.is_relative_to(angle) else Path(source.name)
        obj = f"obj/{relative}.o"
        compiler = "emcc" if source.suffix == ".c" else "em++"
        flags = base_flags + defines
        if compiler == "em++":
            flags = ["-std=c++20", *flags]
        rules += [f"build {obj}: cc {ninja_path(source)}", f"  compiler = {compiler}",
                  f"  flags = {shlex.join(flags).replace('$', '$$')}"]
        objects.append(obj)

    rules += ["build all: phony " + " ".join(objects), "default all"]
    write_if_changed(wasm_out / "build.ninja", "\n".join(rules) + "\n")
    write_if_changed(wasm_out / "angle-objects.rsp", "\n".join(objects) + "\n")


def main():
    parser = argparse.ArgumentParser(description="Generate the offscreen ANGLE Emscripten build graph")
    for name in ("angle", "native_out", "emdawn_gen", "wasm_out"):
        parser.add_argument(name, type=lambda path: Path(path).resolve())
    args = parser.parse_args()
    sources = read_angle_sources(args.angle, args.native_out)
    # Compile the internal index-range helper with the same ANGLE context ABI.
    sources[Path(__file__).resolve().with_name("host-client-index.cpp")] = sources[args.angle / "src/libANGLE/Context.cpp"]
    sources[Path(__file__).resolve().with_name("host-upload.cpp")] = sources[args.angle / "src/libANGLE/Context.cpp"]
    sources[generate_proc_table(args.angle, args.native_out, args.emdawn_gen, args.wasm_out)] = []
    generate_ninja(sources, args.angle, args.native_out, args.emdawn_gen, args.wasm_out)


if __name__ == "__main__":
    main()
