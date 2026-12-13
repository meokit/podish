#!/usr/bin/env python3
"""Build/verify the pinned browser-only shared CoreCLR toolchain in an external root.

Inputs are official public artifacts with checked SHA-256, plus a pinned VMR
commit and reviewable source patch. Never change the installed stock SDK or
NuGet cache. A manifest is written only after successful source builds.
"""
import argparse
import gzip
import hashlib
import json
import os
import platform
import shutil
import subprocess
import sys
import tempfile
import zipfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
LOCK = HERE / "shared-toolchain.lock.json"
ANDROID_BOOT_CACHE_MANIFEST = REPO / "android/profiles/browser/manifest.json"


def digest(path):
    with path.open("rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest()


def run(*args, cwd=None, env=None):
    print("+", " ".join(map(str, args)), flush=True)
    subprocess.run(list(map(str, args)), cwd=cwd, env=env, check=True)


def capture(*args, cwd=None, env=None):
    return subprocess.check_output(list(map(str, args)), cwd=cwd, env=env, text=True).strip()


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def verify_profile_artifact(path, expected):
    require(path.stat().st_size == expected["bytes"] and digest(path) == expected["sha256"],
            f"Android boot block cache size or SHA-256 mismatch: {path.name}")


def prepare_android_boot_block_cache(jobs):
    manifest = json.loads(ANDROID_BOOT_CACHE_MANIFEST.read_text())
    profile = manifest["release_profile"]
    expected_cpp = manifest["expected_generated_cpp"]
    require(manifest["architecture"] == "aarch64" and manifest["top"] == profile["recipes"],
            "Invalid Android boot block cache manifest")
    compressed = ANDROID_BOOT_CACHE_MANIFEST.with_name(profile["file"])
    verify_profile_artifact(compressed, profile["compressed"])

    work = REPO / "Podish.Browser/obj/android-boot-block-cache"
    host_build = work / "host"
    run("cmake", "-S", REPO / "libfibercpu", "-B", host_build, "-G", "Ninja",
        "-DCMAKE_BUILD_TYPE=Release", "-DCMAKE_C_COMPILER=/usr/bin/clang",
        "-DCMAKE_CXX_COMPILER=/usr/bin/clang++", "-DFIBERCPU_GUEST_I386=ON")
    run("cmake", "--build", host_build, "--parallel", jobs, "--target", "fibercpu_block_cache")

    linked = work / f"{expected_cpp['sha256']}.inc"
    with tempfile.TemporaryDirectory(prefix="generate-", dir=work) as tmp:
        raw = Path(tmp) / compressed.stem
        with gzip.open(compressed, "rb") as source, raw.open("wb") as out:
            shutil.copyfileobj(source, out)
        verify_profile_artifact(raw, profile["uncompressed"])
        generated = Path(tmp) / "linked_block_cache.inc"
        run(host_build / "fibercpu_block_cache", raw, generated, "--top", manifest["top"])
        verify_profile_artifact(generated, expected_cpp)
        if not linked.is_file() or digest(linked) != expected_cpp["sha256"]:
            generated.replace(linked)
    return linked


def guest_build_options(guest_arch, key, hot_profile=False):
    require(guest_arch in ("dual", "aarch64", "i386"), f"Invalid guest architecture: {guest_arch}")
    return [
        f"-p:FiberGuestI386={'true' if guest_arch != 'aarch64' else 'false'}",
        f"-p:FiberGuestAArch64={'true' if guest_arch != 'i386' else 'false'}",
        f"-p:FibercpuWasmNativeBuildDir=build_native/browser-shared/{key}/1.5m/{guest_arch}{'-hot-profile' if hot_profile else ''}",
    ]


class Toolchain:
    def __init__(self, root):
        self.root = root.resolve()
        require(self.root != REPO and REPO not in self.root.parents and self.root not in REPO.parents,
                "Toolchain root must be external to the repository")
        self.lock = json.loads(LOCK.read_text())
        require(self.lock["platform"] == f"{platform.system().lower()}-{platform.machine()}",
                "The currently qualified builder supports macOS arm64 only")
        self.lock_hash = digest(LOCK)
        self.sdk = self.root / "sdk"
        self.dotnet = self.sdk / "dotnet"
        self.downloads = self.root / "downloads"
        self.source = self.root / "source"
        self.manifest = self.root / "toolchain-manifest.json"
        self.rv = self.lock["runtime_version"]
        self.ev = self.lock["emscripten_pack_version"]
        self.rid = "osx-arm64"
        self.pack = self.sdk / "packs" / "Microsoft.NETCore.App.Runtime.browser-wasm" / self.rv
        self.native = self.pack / "runtimes/browser-wasm/native"
        self.wasm_sdk = self.sdk / "packs/Microsoft.NET.Runtime.WebAssembly.Sdk" / self.rv
        self.emsdk = self.ems("Sdk")
        self.node = self.ems("Node") / "bin/node"
        self.python = self.ems("Python") / "bin"
        self.cache = self.root / "em-cache"
        self.crossgen = self.root / "crossgen-pack/tools"
        self.pack_tasks = self.root / "pack-tasks"
        self.env = dict(os.environ)
        self.env.pop("EM_CONFIG", None)
        self.env.update(DOTNET_ROOT=str(self.sdk), DOTNET_ROOT_ARM64=str(self.sdk),
                        DOTNET_CLI_HOME=str(self.root / "dotnet-home"),
                        DOTNET_NOLOGO="1", DOTNET_CLI_TELEMETRY_OPTOUT="1",
                        DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1",
                        DOTNET_MULTILEVEL_LOOKUP="0",
                        NUGET_PACKAGES=str(self.root / "nuget"),
                        EMSDK_PATH=str(self.emsdk),
                        DOTNET_EMSCRIPTEN_LLVM_ROOT=str(self.emsdk / "bin"),
                        DOTNET_EMSCRIPTEN_BINARYEN_ROOT=str(self.emsdk),
                        DOTNET_EMSCRIPTEN_NODE_JS=str(self.node),
                        EM_CACHE=str(self.cache), FROZEN_CACHE="",
                        PATH=os.pathsep.join(map(str, (self.sdk, self.python, self.emsdk / "emscripten",
                                                      os.environ.get("PATH", "")))))

    def ems(self, kind):
        return self.sdk / f"packs/Microsoft.NET.Runtime.Emscripten.{self.lock['emscripten_version']}.{kind}.{self.rid}" / self.ev / "tools"

    def input(self, role):
        matches = [x for x in self.lock["inputs"] if x["role"] == role]
        require(len(matches) == 1, f"Expected one {role} input")
        return self.downloads / matches[0]["file"]

    def inputs(self):
        self.downloads.mkdir(parents=True, exist_ok=True)
        for item in self.lock["inputs"]:
            path = self.downloads / item["file"]
            if not path.exists():
                tmp = path.with_suffix(path.suffix + ".part")
                run("curl", "--fail", "--location", "--silent", "--show-error",
                    "--retry", "3", "--output", tmp, item["url"])
                require(tmp.stat().st_size == item["size"] and digest(tmp) == item["sha256"],
                        f"Input SHA/size mismatch: {path.name}")
                tmp.rename(path)
            require(path.is_file() and not path.is_symlink() and path.stat().st_size == item["size"]
                    and digest(path) == item["sha256"], f"Input SHA/size mismatch: {path.name}")

    def extract(self, role, dest):
        dest.mkdir(parents=True, exist_ok=True)
        with zipfile.ZipFile(self.input(role)) as z:
            for name in z.namelist():
                p = (dest / name).resolve()
                require(p == dest or dest in p.parents, "Invalid archive member")
            z.extractall(dest)

    def install_sdk(self):
        # Fresh install only; if interrupted, choose a fresh root.
        require(not self.sdk.exists(), "Incomplete SDK root. Use a new external root (download cache can be copied).")
        self.sdk.mkdir()
        run("tar", "-xzf", self.input("sdk"), "-C", self.sdk)
        version = (self.sdk / "sdk" / self.lock["sdk_version"] / ".version").read_text().splitlines()
        require(version[0] == self.lock["source"]["commit"] and version[1] == self.lock["sdk_version"],
                "SDK source version does not match lock")
        run(self.dotnet, "workload", "install", "wasm-tools", "--skip-manifest-update",
            "--source", self.downloads, "--no-http-cache", cwd=REPO, env=self.env)
        for kind, prefix in (("Node", "node"), ("Python", "python"), ("Sdk", "binaryen")):
            marker = (self.ems(kind) / ".emsdk_version").read_text().strip()
            require(marker == f"{prefix}-12.0.0-dotnet", f"Wrong installed Emscripten {kind}: {marker}")
        shutil.copytree(self.ems("Cache") / "emscripten/cache", self.cache, symlinks=True)

    def checkout(self):
        s = self.lock["source"]
        if not self.source.exists():
            self.source.mkdir()
            run("git", "init", "-q", self.source)
            run("git", "-C", self.source, "remote", "add", "origin", s["url"])
            run("git", "-C", self.source, "sparse-checkout", "set", "src/runtime")
            run("git", "-C", self.source, "fetch", "--depth=1", "--filter=blob:none", "origin", s["commit"])
            run("git", "-C", self.source, "checkout", "--detach", "FETCH_HEAD")
        require(capture("git", "-C", self.source, "rev-parse", "HEAD") == s["commit"],
                "VMR commit differs from lock")
        require(not capture("git", "-C", self.source, "status", "--porcelain"),
                "VMR source must be clean before applying the locked patch")
        patch = REPO / s["patch"]
        require(digest(patch) == s["patch_sha256"], "CoreCLR patch does not match lock")
        run("git", "-C", self.source, "apply", "--check", "--unidiff-zero", patch)
        run("git", "-C", self.source, "apply", "--unidiff-zero", patch)

    def build(self, jobs):
        self.root.mkdir(parents=True, exist_ok=True)
        if self.manifest.exists():
            self.verify()
            return
        self.inputs()
        self.install_sdk()
        self.checkout()
        runtime = self.source / "src/runtime"
        self.extract("icu", self.root / "icu")
        self.extract("timezone", self.root / "timezone")
        self.extract("crossgen", self.root / "stock-crossgen")
        self.extract("pack-task", self.root / "stock-pack-task")
        icu = self.root / "icu/runtimes/browser-wasm-threads/native"
        tz = self.root / "timezone/contentFiles/any/any/data"
        stock_crossgen = self.root / "stock-crossgen/tools"
        cmake = self.emsdk / "emscripten/cmake/Modules/Platform/Emscripten.cmake"
        common = ["-DCMAKE_C_FLAGS=-pthread", "-DCMAKE_CXX_FLAGS=-pthread",
                  "-DCLR_CMAKE_RUNTIME_CORECLR=1", "-DCMAKE_BUILD_RUNTIME_FLAVOR=CoreCLR",
                  f"-DCMAKE_CROSSCOMPILING_EMULATOR={self.node}",
                  f"-DCMAKE_PRODUCT_VERSION={self.rv}",
                  "-DCMAKE_NET_CORE_APP_CURRENT_VERSION=12.0",
                  f"-DCLI_CMAKE_COMMIT_HASH={self.lock['source']['commit']}"]
        deps = [f"-DCMAKE_ICU_DIR={icu}", f"-DCMAKE_TZD_DIR={tz}", "-DGEN_PINVOKE=1"]
        run(self.dotnet, "build", runtime / "src/coreclr/tools/cdac-build-tool/cdac-build-tool.csproj",
            "-c", "Release", "-o", self.root / "cdac", cwd=runtime, env=self.env)
        clr_flags = common + deps + ["-DFEATURE_MULTITHREADING=0", "-DFEATURE_INTERPRETER=1",
            "-DFEATURE_PERFTRACING_DISABLE_THREADS=1", "-DFEATURE_PERFTRACING_PAL_WS=1",
            "-DFEATURE_PERFTRACING_DISABLE_DEFAULT_LISTEN_PORT=1",
            "-DFEATURE_PERFTRACING_DISABLE_PERFTRACING_LISTEN_PORTS=1",
            f"-DCDAC_BUILD_TOOL_BINARY_PATH={self.root / 'cdac/cdac-build-tool.dll'}",
            f"-DCLR_DOTNET_HOST_PATH={self.dotnet}", "-DCLR_DOTNET_RID=browser-wasm"]
        run("bash", runtime / "src/coreclr/build-runtime.sh", "-os", "browser", "-wasm",
            "-release", "-numproc", jobs, "-subdir", "shared-native", "-configureonly",
            *[a for flag in clr_flags for a in ("-cmakeargs", flag)], cwd=runtime, env=self.env)
        clr = runtime / "artifacts/obj/coreclr/browser.wasm.Release/shared-native"
        run("cmake", "--build", clr, "--target", "coreclr_static", "coreclrpal", "coreclrminipal",
            "gcinfo_unix_wasm", "nativeresourcestring", "minipal", "System.Globalization.Native-Static",
            "-j", jobs, env=self.env)
        libs = self.root / "libs"
        run("cmake", "-S", runtime / "src/native/libs", "-B", libs, "-G", "Ninja",
            "-DCMAKE_BUILD_TYPE=Release", f"-DCMAKE_TOOLCHAIN_FILE={cmake}",
            "-C", runtime / "eng/native/tryrun.browser.cmake", *common, *deps,
            "-DCLR_CMAKE_WASM_ENABLE_THREADS=ON", "-DCMAKE_CONTINUOUS_INTEGRATION_BUILD=false", env=self.env)
        run("cmake", "--build", libs, "--target", "System.Native-Static",
            "System.Native.Browser-Static", "System.Runtime.InteropServices.JavaScript.Native-Static",
            "System.IO.Compression.Native-Static", "System.Native.TimeZoneData.Invariant",
            "System.Native.TimeZoneData", "System.Native.Browser-Rollup", "zlib", "libzstd_static",
            "-j", jobs, env=self.env)
        host = self.root / "host"
        run("cmake", "-S", runtime / "src/native/corehost", "-B", host, "-G", "Ninja",
            "-DCMAKE_BUILD_TYPE=Release", f"-DCMAKE_TOOLCHAIN_FILE={cmake}",
            *common, "-DCLI_CMAKE_FALLBACK_OS=browser", env=self.env)
        run("cmake", "--build", host, "--target", "BrowserHost-Static", "-j", jobs, env=self.env)
        # Explicit source-built replacement set; do not pick arbitrary files
        # from a previous build or mutate any final Wasm binary.
        for base, files in (
            (clr, ["dlls/mscoree/coreclr/libcoreclr_static.a", "pal/src/libcoreclrpal.a",
                   "minipal/Unix/libcoreclrminipal.a", "gcinfo/libgcinfo_unix_wasm.a",
                   "nativeresources/libnativeresourcestring.a", "shared_minipal/libminipal.a",
                   "libs-native/System.Globalization.Native/libSystem.Globalization.Native.a"]),
            (libs, ["System.Native/libSystem.Native.a", "System.Native.Browser/libSystem.Native.Browser.a",
                    "System.Runtime.InteropServices.JavaScript.Native/libSystem.Runtime.InteropServices.JavaScript.Native.a",
                    "System.IO.Compression.Native/libSystem.IO.Compression.Native.a",
                    "System.Native/libSystem.Native.TimeZoneData.Invariant.a",
                    "System.Native/libSystem.Native.TimeZoneData.a", "_deps/fetchzlibng-build/libz.a",
                    "_deps/zstd-build/lib/libzstd.a", "dotnet.js", "libBrowserHost.js",
                    "libSystem.Native.Browser.js", "libSystem.Native.Browser.Utils.js",
                    "libSystem.Runtime.InteropServices.JavaScript.Native.js"]),
            (host, ["browserhost/libBrowserHost.a"])):
            for f in files:
                shutil.copy2(base / f, self.native / Path(f).name)
        run(self.dotnet, "build", runtime / "src/coreclr/tools/aot/crossgen2/crossgen2.csproj",
            "-c", "Release", "-o", self.crossgen, "-p:ClrRuntimeBuildSubsets=",
            "-p:CopyAllJitLibrariesToAotCompilerOutput=true",
            f"-p:CoreCLRArtifactsPath={stock_crossgen}/", "-p:TargetArchitecture=arm64",
            "-p:BuildArchitecture=arm64", cwd=runtime, env=self.env)
        run(self.dotnet, "build", runtime / "src/tasks/Microsoft.NET.WebAssembly.Webcil/Microsoft.NET.WebAssembly.Webcil.csproj",
            "-c", "Release", "-f", "net12.0", "-o", self.root / "webcil", cwd=runtime, env=self.env)
        webcil = self.root / "webcil/Microsoft.NET.WebAssembly.Webcil.dll"
        shutil.copy2(webcil, self.wasm_sdk / "tasks/net/Microsoft.NET.WebAssembly.Webcil.dll")
        shutil.copytree(self.root / "stock-pack-task/tools/net", self.pack_tasks)
        shutil.copy2(webcil, self.pack_tasks / webcil.name)
        self.write_manifest()
        self.verify()

    def tracked_outputs(self):
        # Hash every static SDK/pack/tool file plus the pristine generated
        # Emscripten cache. Python bytecode caches are incidental local
        # products, not inputs to compilation; publish clones em-cache.
        paths = {self.dotnet}
        for p in (self.dotnet, self.crossgen / "crossgen2",
                  self.crossgen / "crossgen2.dll",
                  self.native / "libcoreclr_static.a",
                  self.native / "libBrowserHost.a",
                  self.wasm_sdk / "tasks/net/Microsoft.NET.WebAssembly.Webcil.dll",
                  self.pack_tasks / "Microsoft.NET.Sdk.WebAssembly.Pack.Tasks.dll",
                  self.pack_tasks / "Microsoft.NET.WebAssembly.Webcil.dll",
                  self.emsdk / "bin/clang", self.node):
            require(p.is_file(), f"Missing required toolchain output: {p.name}")
        for d in (self.sdk / "sdk", self.sdk / "host", self.sdk / "shared",
                  self.sdk / "packs", self.sdk / "sdk-manifests", self.cache,
                  self.crossgen, self.pack_tasks):
            require(d.is_dir(), f"Missing toolchain directory: {d.name}")
            paths.update(p for p in d.rglob("*") if p.is_file()
                         and "__pycache__" not in p.parts and p.suffix != ".pyc")
        return sorted(paths)

    def write_manifest(self):
        files = {str(p.relative_to(self.root)): digest(p) for p in self.tracked_outputs()}
        report = dict(schema=1, lock_sha256=self.lock_hash, source_commit=self.lock["source"]["commit"],
                      platform=self.lock["platform"], outputs=files,
                      build_tools={x: capture(x, "--version").splitlines()[0] for x in ("cmake", "ninja", "node", "npm")})
        tmp = self.manifest.with_suffix(".tmp")
        tmp.write_text(json.dumps(report, indent=2, sort_keys=True) + "\n")
        tmp.replace(self.manifest)

    def verify(self):
        require(self.manifest.is_file(), "No completed shared toolchain manifest (run bootstrap)")
        data = json.loads(self.manifest.read_text())
        require(data["schema"] == 1 and data["lock_sha256"] == self.lock_hash and
                data["platform"] == self.lock["platform"] and
                data["source_commit"] == self.lock["source"]["commit"], "Toolchain manifest/lock mismatch")
        version = (self.sdk / "sdk" / self.lock["sdk_version"] / ".version").read_text().splitlines()
        require(version[:2] == [self.lock["source"]["commit"], self.lock["sdk_version"]],
                "SDK source version differs from lock")
        expected = {str(p.relative_to(self.root)) for p in self.tracked_outputs()}
        require(set(data["outputs"]) == expected, "Missing or extra toolchain outputs")
        for name, value in data["outputs"].items():
            p = self.root / name
            require(p.is_file() and digest(p) == value, f"Toolchain output SHA mismatch: {name}")
        require(digest(REPO / self.lock["source"]["patch"]) == self.lock["source"]["patch_sha256"],
                "CoreCLR source patch differs from lock")
        for k, prefix in (("Node", "node"), ("Python", "python"), ("Sdk", "binaryen")):
            require((self.ems(k) / ".emsdk_version").read_text().strip() == prefix + "-12.0.0-dotnet",
                    f"Wrong Emscripten {k} pack")
        print(f"Verified {len(expected)} shared toolchain files against {self.lock_hash}", flush=True)

    def verify_msbuild(self, sdks, crossgen_pack, crossgen, tasks, emscripten_sdk,
                       emscripten_node, emscripten_python, runtime_pack, targeting_packs):
        self.verify()
        paths = ((sdks, self.sdk / "sdk" / self.lock["sdk_version"] / "Sdks"),
                 (crossgen_pack, self.crossgen.parent),
                 (crossgen, self.crossgen / "crossgen2"),
                 (tasks, self.pack_tasks / "Microsoft.NET.Sdk.WebAssembly.Pack.Tasks.dll"),
                 (emscripten_sdk, self.emsdk), (emscripten_node, self.ems("Node")),
                 (emscripten_python, self.ems("Python")), (runtime_pack, self.pack),
                 (targeting_packs, self.sdk / "packs"))
        for actual, expected in paths:
            require(actual is not None and actual.resolve() == expected.resolve(),
                    f"MSBuild shared toolchain path mismatch: expected {expected.name}")

    def publish(self, output, jobs, boot_profile=False, qualification=False, guest_arch="dual", hot_profile=False,
                webgpu_hal_dir=None, linked_block_cache_file=None, android_boot_block_cache=False, smp=None,
                guarded_dispatch=True):
        require(not hot_profile or (boot_profile and guest_arch != "i386"),
                "Hot profiling requires --boot-profile and an AArch64 guest")
        require(guest_arch != "i386" or not (android_boot_block_cache or linked_block_cache_file is not None),
                "The linked block cache requires an AArch64 guest")
        if webgpu_hal_dir is not None:
            webgpu_hal_dir = webgpu_hal_dir.resolve()
            require(guest_arch != "i386", "The WebGPU HAL bundle requires an AArch64 guest")
            for name in ("egl/libGLES_podish_webgpu.so", "hw/gralloc.podish_webgpu.so"):
                require((webgpu_hal_dir / name).is_file(), f"Missing WebGPU HAL file: {name}")
        supports_smp = guest_arch != "i386" and not hot_profile
        if smp is None:
            smp = supports_smp
        require(not smp or supports_smp,
                "Browser SMP requires an AArch64 guest without hot profiling")
        key = self.lock_hash[:16] + ("-smp" if smp else "")
        guest_options = guest_build_options(guest_arch, key, hot_profile)
        if smp:
            guest_options.append("-p:FiberBrowserSmp=true")
            if not guarded_dispatch:
                guest_options.append("-p:BrowserGuardedDispatch=false")
        output = output.resolve()
        require(output != self.root and output not in self.root.parents and self.root not in output.parents
                and output != REPO and output not in REPO.parents,
                "Invalid publish directory")
        require(not output.exists(), "Publish directory must be new")
        self.verify()
        if android_boot_block_cache:
            linked_block_cache_file = prepare_android_boot_block_cache(jobs)
        if linked_block_cache_file is not None:
            linked_block_cache_file = linked_block_cache_file.resolve()
            require(linked_block_cache_file.is_file(), f"Missing block cache file: {linked_block_cache_file}")
            guest_options.append(f"-p:LinkedBlockCacheFile={linked_block_cache_file}")
        output.parent.mkdir(parents=True, exist_ok=True)
        # Don't overwrite either source or a successful prior output. Native
        # build directories are keyed by the lock and guest architecture,
        # not shared with stock wasm or another guest configuration.
        stage = Path(tempfile.mkdtemp(prefix=output.name + ".pending-", dir=output.parent))
        with tempfile.TemporaryDirectory(prefix="publish-cache-", dir=self.root) as tmp:
            cache = Path(tmp) / "cache"
            shutil.copytree(self.cache, cache, symlinks=True)
            env = dict(self.env, EM_CACHE=str(cache), CMAKE_BUILD_PARALLEL_LEVEL=str(jobs))
            key = self.lock_hash[:16]
            sqlite_dir = REPO / "Podish.Browser/obj" / f"sqlite-opfs-{key}"
            run(self.dotnet, "publish", REPO / "Podish.Browser/Podish.Browser.csproj",
                "-c", "Release", "-o", stage, "-m:1",
                *guest_options, "-p:FibercpuBakingPreset=1.5m", "-p:WasmBlockJit=ON",
                "-p:PublishReadyToRun=true", "-p:PublishReadyToRunComposite=true",
                "-p:WasmEnableWebcil=true", "-p:InvariantTimezone=true",
                f"-p:PodishSharedToolchainRoot={self.root}",
                f"-p:SqliteNativeDir={sqlite_dir}",
                f"-p:SharedCrossgen2Pack={self.crossgen.parent}", f"-p:Crossgen2Path={self.crossgen / 'crossgen2'}",
                f"-p:MicrosoftNetCoreAppRuntimePackDir={self.pack}",
                f"-p:_WebAssemblySdkTasksAssembly={self.pack_tasks / 'Microsoft.NET.Sdk.WebAssembly.Pack.Tasks.dll'}",
                f"-p:WasmCachePath={cache}",
                *(["-p:PodishBootProfile=true"] if boot_profile else []),
                *(["-p:PodishAArch64HotProfile=true"] if hot_profile else []),
                *(["-p:PodishQualificationTools=true"] if qualification else []),
                *([f"-p:PodishBrowserWebGpuHalDir={webgpu_hal_dir}"] if webgpu_hal_dir is not None else []), cwd=REPO, env=env)
        run(sys.executable, HERE / "audit_shared_browser.py", stage / "wwwroot",
            "--out", stage / "browser-abi-manifest.json", *(["--smp"] if smp else []))
        if not qualification:
            # A Release publish must not carry the probes or the relay data plane.
            run(sys.executable, HERE / "check_release_exports.py", stage / "wwwroot")
        shutil.copy2(self.manifest, stage / "toolchain-manifest.json")
        if android_boot_block_cache:
            shutil.copy2(ANDROID_BOOT_CACHE_MANIFEST, stage / "android-boot-block-cache-manifest.json")
        stage.rename(output)
        print(f"Qualified browser publish: {output}", flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, required=True)
    parser.add_argument("--jobs", type=int, default=4)
    sub = parser.add_subparsers(dest="command", required=True)
    sub.add_parser("bootstrap")
    sub.add_parser("verify")
    m = sub.add_parser("verify-msbuild")
    for name in ("sdks", "crossgen-pack", "crossgen", "tasks", "emscripten-sdk",
                 "emscripten-node", "emscripten-python", "runtime-pack", "targeting-packs"):
        m.add_argument("--" + name, type=Path, required=True)
    p = sub.add_parser("publish")
    p.add_argument("--out", type=Path, required=True)
    p.add_argument("--guest-arch", choices=("dual", "aarch64", "i386"), default="dual",
                   help="Guest CPU architecture (default: both Linux i386 and Android AArch64)")
    p.add_argument("--guarded-dispatch", action=argparse.BooleanOptionalAction, default=True,
                   help="Use the profile-guided AArch64 dispatch loop on SMP publishes (default on)")
    p.add_argument("--smp", action=argparse.BooleanOptionalAction, default=None,
                   help="Build AArch64 pthread support (default except i386 and hot profiling)")
    p.add_argument("--boot-profile", action="store_true", help="Enable existing diagnostic guest boot profiling")
    p.add_argument("--hot-profile", action="store_true", help="Enable bounded AArch64 hot-thread/JIT diagnostics (requires --boot-profile)")
    p.add_argument("--webgpu-hal-dir", type=Path,
                   help="Bundle Android WebGPU EGL and gralloc for read-only bind mounts at boot")
    cache = p.add_mutually_exclusive_group()
    cache.add_argument("--linked-block-cache-file", type=Path, help="Link C++ recipes generated by fibercpu_block_cache")
    cache.add_argument("--android-boot-block-cache", action="store_true",
                       help="Generate and link the versioned Android boot profile for AArch64")
    p.add_argument("--qualification", action="store_true",
                   help="include test probes and the tailnet data plane (not for Release)")
    a = parser.parse_args()
    require(1 <= a.jobs <= 16, "Invalid jobs")
    toolchain = Toolchain(a.root)
    if a.command == "bootstrap":
        toolchain.build(a.jobs)
    elif a.command == "verify":
        toolchain.verify()
    elif a.command == "verify-msbuild":
        toolchain.verify_msbuild(a.sdks, a.crossgen_pack, a.crossgen, a.tasks,
                                 a.emscripten_sdk, a.emscripten_node, a.emscripten_python,
                                 a.runtime_pack, a.targeting_packs)
    else:
        toolchain.publish(a.out, a.jobs, a.boot_profile, a.qualification, a.guest_arch, a.hot_profile,
                          webgpu_hal_dir=a.webgpu_hal_dir, linked_block_cache_file=a.linked_block_cache_file,
                          android_boot_block_cache=a.android_boot_block_cache, smp=a.smp,
                          guarded_dispatch=a.guarded_dispatch)


if __name__ == "__main__":
    try:
        main()
    except (RuntimeError, OSError, subprocess.CalledProcessError, ValueError, KeyError) as error:
        print(f"Shared browser toolchain failed: {error}", file=sys.stderr)
        sys.exit(1)
