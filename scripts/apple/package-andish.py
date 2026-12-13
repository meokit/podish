#!/usr/bin/env python3
"""Package the native Android CLI, host graphics, device image and Finder launcher."""
from __future__ import annotations

import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import plistlib
import re
import shutil
import subprocess
import sys
import tarfile
import tempfile
import urllib.request

HERE = Path(__file__).resolve().parent
REPO = HERE.parent.parent
ANGLE_URL = 'https://github.com/kivy/angle-builder/releases/download/chromium-7151_rev1/angle-macos-arm64.tar.gz'
ANGLE_SHA256 = 'fea89ee72ebb3426ef8fd5ec90db463f9b06beb74ea858a1091bcef5a2e99b73'
HOST_LIBS = {'libpodish_display.dylib', 'libSDL2-2.0.dylib', 'libSkiaSharp.dylib', 'libHarfBuzzSharp.dylib'}
ANGLE_LIBS = {'libEGL.dylib', 'libGLESv2.dylib'}
NATIVE_LIBS = HOST_LIBS | ANGLE_LIBS


def require(condition, message):
    if not condition:
        raise ValueError(message)


def run(command, **kwargs):
    return subprocess.run([str(x) for x in command], check=True, **kwargs)


def output(command, **kwargs):
    return run(command, stdout=subprocess.PIPE, text=True, **kwargs).stdout


def digest(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def clean_environment():
    # No SDK/Homebrew/dyld path needed to run a correctly packaged NativeAOT app.
    return {'PATH': '/usr/bin:/bin', 'HOME': os.environ.get('HOME', str(Path.home()))}


def write_json(path, data):
    path.write_text(json.dumps(data, indent=2, sort_keys=True) + '\n')


def verify_images(images, allow_fixture):
    command = [sys.executable, REPO / 'android/prepare-release-images.py', 'verify', images]
    if allow_fixture:
        command.append('--allow-fixture')
    return json.loads(output(command))


def native_version(runtime):
    version = output([runtime, '--version'], env=clean_environment()).strip()
    require(re.fullmatch(r'\d+\.\d+\.\d+\+[0-9a-f]{40}', version) is not None,
            f'Unexpected NativeAOT runtime version: {version}')
    return version


def verify_macho(path, available_libraries, dylib=False):
    # -verify_arch accepts a variadic architecture list. Xcode 26.6's lipo
    # treats a trailing file argument as another architecture; put the
    # input file first, as documented, without weakening the arm64 check.
    run(['lipo', path, '-verify_arch', 'arm64'])
    # The first dylib line is the library's install ID rather than a dependency.
    lines = output(['otool', '-arch', 'arm64', '-L', path]).splitlines()[1:]
    for line in lines[1:] if dylib else lines:
        link = line.strip().split(' (', 1)[0]
        if link.startswith(('/usr/lib/', '/System/Library/')):
            continue
        require(link.startswith(('@loader_path/', '@executable_path/', '@rpath/')) and
                link.split('/', 1)[1] in available_libraries,
                f'External native dependency in {path.name}: {link}')


def read_min_os(path):
    text = output(['vtool', '-arch', 'arm64', '-show-build', path])
    match = re.search(r'\b(?:minos|version) (\d+(?:\.\d+){1,2})', text)
    require(match is not None, f'Cannot determine macOS deployment target of {path}')
    return match.group(1)


def obtain_angle(archive, destination, notices):
    if archive is None:
        # Keep the downloaded archive outside the app's Contents directory.
        # codesign treats unexpected files there as nested code and rejects
        # the unsigned archive. Only the verified dylibs and license belong
        # in the package; the temporary download is discarded on both paths.
        with tempfile.TemporaryDirectory(prefix='andish-angle-') as scratch:
            downloaded = Path(scratch) / 'angle-macos-arm64.tar.gz'
            request = urllib.request.Request(ANGLE_URL, headers={'User-Agent': 'andish-macos-packager'})
            with urllib.request.urlopen(request, timeout=180) as response, downloaded.open('wb') as stream:
                shutil.copyfileobj(response, stream)
            return obtain_angle(downloaded, destination, notices)
    require(archive.is_file() and not archive.is_symlink() and digest(archive) == ANGLE_SHA256,
            'Pinned macOS ANGLE archive SHA-256 mismatch')
    expected = {name: destination / name for name in ANGLE_LIBS}
    expected['LICENSE'] = notices / 'LICENSE.ANGLE'
    with tarfile.open(archive, 'r:gz') as tar:
        found = set()
        for member in tar:
            name = member.name.removeprefix('./')
            if name not in expected:
                continue
            require(name not in found and member.isfile() and 0 < member.size <= (64 << 20),
                    f'Unexpected ANGLE archive member: {member.name}')
            with tar.extractfile(member) as source, expected[name].open('wb') as dest:
                shutil.copyfileobj(source, dest)
            expected[name].chmod(0o755 if name in ANGLE_LIBS else 0o644)
            found.add(name)
        require(found == set(expected), 'Missing pinned macOS ANGLE distribution files')


def copy_runtime(publish, bin_dir):
    runtime = publish / 'Podish.Cli'
    require(runtime.is_file() and not runtime.is_symlink() and runtime.stat().st_size > (1 << 20)
            and not (publish / 'Podish.Cli.dll').exists() and not (publish / 'Podish.Cli.runtimeconfig.json').exists(),
            'Expected a self-contained NativeAOT publish, not a managed .NET apphost')
    source_libs = {path.name for path in publish.glob('*.dylib')}
    require(HOST_LIBS.issubset(source_libs), f'NativeAOT publish missing host dylibs: {HOST_LIBS - source_libs}')
    require(source_libs.isdisjoint(ANGLE_LIBS), 'Use the independently pinned ANGLE bundle')
    # Include all additional RID-published dylibs, not debugger symbols or
    # managed build intermediates. Verify dependencies separately below.
    for name in sorted(source_libs | {'Podish.Cli'}):
        source = publish / name
        require(source.is_file() and not source.is_symlink(), f'Unexpected native runtime file: {source}')
        shutil.copy2(source, bin_dir / name)
        (bin_dir / name).chmod(0o755)
    return source_libs


def sign_app(app, identity, bin_dir, libs):
    flags = ['codesign', '--force', '--sign', identity]
    if identity != '-':
        flags.extend(['--timestamp', '--options', 'runtime'])
    for library in sorted(libs):
        run([*flags, bin_dir / library])
    # libfibercpu uses MAP_JIT and pthread_jit_write_protect_np on macOS.
    run([*flags, '--entitlements', HERE / 'andish/jit.entitlements.plist', bin_dir / 'Podish.Cli'])
    run([*flags, app])
    run(['codesign', '--verify', '--deep', '--strict', app])


def validate_app(app, expected_version):
    launcher = app / 'Contents/MacOS/Andish'
    require(output([launcher, '--version'], env=clean_environment()).strip() == expected_version,
            'Packaged launcher reported an unexpected runtime version')
    args = json.loads(output([launcher, '--preflight'], env=clean_environment()))
    require(args and args[0] == 'run' and '--android-binder' in args and '--wayland-server' in args,
            'Packaged native Android display flags are missing')
    for flag, value in (('--vcpus', '4'), ('--network', 'private'), ('--data-volume-format', 'silkfs'), ('--fs-backend', 'layerfs')):
        require(flag in args and args[args.index(flag) + 1] == value, f'Invalid launcher {flag} argument')
    require(str(app / 'Contents/Resources/native') in args,
            'Packaged launcher does not use its bundled image')
    volume = args[args.index('--data-volume') + 1]
    require(volume.endswith(':/data') and 'Library/Application Support/Andish' in volume,
            'Packaged launcher data volume is not in Application Support')
    return args


def package(images, publish, out, angle, dotnet_root, allow_fixture, identity, expected_commit):
    require(platform.system() == 'Darwin' and platform.machine() == 'arm64',
            'Andish packages must be assembled on an Apple silicon Mac')
    require(not out.exists() and not out.is_symlink(), f'Output already exists: {out}')
    manifest = verify_images(images, allow_fixture)
    fixture = manifest['qualification'] == 'fixture'
    require(not fixture or identity == '-', 'Fixture app cannot receive a distribution signature')
    name = 'Andish Fixture' if fixture else 'Andish'
    filename = 'Andish-Fixture-arm64.dmg' if fixture else 'Andish-arm64.dmg'
    out.parent.mkdir(parents=True, exist_ok=True)

    lock = out.parent / ('.' + out.name + '.lock')
    lock.mkdir()
    try:
        with tempfile.TemporaryDirectory(prefix=f'.{out.name}.partial-', dir=out.parent) as scratch:
            scratch = Path(scratch)
            staged = scratch / 'output'
            staged.mkdir()
            volume = scratch / 'volume'
            volume.mkdir()
            app = volume / (name + '.app')
            bin_dir = app / 'Contents/MacOS'
            resources = app / 'Contents/Resources'
            notices = resources / 'licenses'
            bin_dir.mkdir(parents=True)
            notices.mkdir(parents=True)
            source_libs = copy_runtime(publish, bin_dir)
            runtime = bin_dir / 'Podish.Cli'
            version = native_version(runtime)
            commit = version.split('+', 1)[1]
            if expected_commit:
                require(commit == expected_commit, f'Wrong NativeAOT runtime build commit: {commit}')
            obtain_angle(angle, bin_dir, notices)
            all_libs = source_libs | ANGLE_LIBS
            require(NATIVE_LIBS.issubset(all_libs), 'Incomplete native runtime')
            for native in sorted(all_libs | {'Podish.Cli'}):
                verify_macho(bin_dir / native, all_libs, dylib=native in all_libs)
            # Copy only the Native store; keep the root image manifest and
            # verification receipt for audit. Do not duplicate the Browser tar.
            shutil.copytree(images / 'native', resources / 'native')
            receipts = resources / 'image-bundle-receipts'
            receipts.mkdir()
            for audit in ('manifest.json', 'sha256.txt', 'rootfs-verification.json',
                          'source-provenance.txt', 'source-sha256.txt'):
                if (images / audit).is_file():
                    shutil.copy2(images / audit, receipts / audit)
            record = manifest['images']['native']
            for path, sha in ((record['imagePath'], record['imageSha256']),
                              (record['blobPath'], record['blobSha256']),
                              (record['indexPath'], record['indexSha256'])):
                require(digest(resources / path) == sha, f'Packaged image checksum mismatch: {path}')
            profile = dict(json.loads((REPO / 'spec/android/device-v1.json').read_text())['defaults'])
            profile['name'] = name
            write_json(resources / 'device.json', profile)
            for notice in ('LICENSE.md', 'THIRD_PARTY_NOTICES.md'):
                shutil.copy2(REPO / notice, notices / notice)
            for license_path in sorted((REPO / 'licenses').glob('*.txt')):
                shutil.copy2(license_path, notices / license_path.name)
            for notice in ('LICENSE.txt', 'ThirdPartyNotices.txt'):
                require((dotnet_root / notice).is_file(), f'Missing .NET notice: {notice}')
                shutil.copy2(dotnet_root / notice, notices / ('dotnet-' + notice))
            # AOSP notices remain in the image itself; also expose them without
            # requiring the user to start Android or extract its large tar.
            with tarfile.open(resources / record['blobPath'], 'r:') as archive:
                wanted = {'system/etc/NOTICE.xml.gz': 'Android-system-NOTICE.xml.gz',
                          'vendor/etc/NOTICE.xml.gz': 'Android-vendor-NOTICE.xml.gz'}
                for member in archive:
                    key = member.name.removeprefix('./')
                    if key not in wanted:
                        continue
                    require(member.isfile(), f'Invalid Android notice: {key}')
                    with archive.extractfile(member) as src, (notices / wanted.pop(key)).open('wb') as dest:
                        shutil.copyfileobj(src, dest)
                require(not wanted, f'Android distribution notices missing: {list(wanted)}')

            launcher = bin_dir / 'Andish'
            run(['xcrun', 'clang', '-arch', 'arm64', '-mmacosx-version-min=14.0',
                 '-fobjc-arc', '-fmodules', '-Wall', '-Wextra', '-Werror', '-framework', 'AppKit',
                 '-framework', 'Foundation', HERE / 'andish/launcher.m', '-o', launcher])
            verify_macho(launcher, all_libs)
            minimum = max((read_min_os(path) for path in [runtime, launcher, *(bin_dir / name for name in all_libs)]),
                          key=lambda v: tuple(int(i) for i in v.split('.')))
            short_version = version.split('+', 1)[0]
            plist = {
                'CFBundleDevelopmentRegion': 'en',
                'CFBundleExecutable': 'Andish',
                'CFBundleIdentifier': 'com.meokit.andish.fixture' if fixture else 'com.meokit.andish',
                'CFBundleInfoDictionaryVersion': '6.0',
                'CFBundleName': name,
                'CFBundleDisplayName': name,
                'CFBundlePackageType': 'APPL',
                'CFBundleShortVersionString': short_version,
                'CFBundleVersion': short_version,
                'LSMinimumSystemVersion': minimum,
                'LSApplicationCategoryType': 'public.app-category.developer-tools',
                'NSHighResolutionCapable': True,
                'AndishFixture': fixture,
                'AndishRuntimeVersion': version,
                'AndishAndroidImageSHA256': record['blobSha256'],
            }
            with (app / 'Contents/Info.plist').open('wb') as stream:
                plistlib.dump(plist, stream)
            build_receipt = {
                'name': name,
                'architecture': 'arm64',
                'qualification': manifest['qualification'],
                'runtimeVersion': version,
                'minimumMacOS': minimum,
                'runtimeImage': record,
                'source': manifest['source'],
                'angleArchiveSha256': ANGLE_SHA256,
                'nativeLibraries': sorted(all_libs),
                'signing': 'ad-hoc' if identity == '-' else 'developer-id',
                'notarized': False,
            }
            write_json(resources / 'package-manifest.json', build_receipt)
            sign_app(app, identity, bin_dir, all_libs)
            validate_app(app, version)

            # Finder drag-install layout. The image is a complete disposable
            # staging volume; no files in an existing app are overwritten.
            (volume / 'Applications').symlink_to('/Applications')
            dmg = staged / filename
            run(['hdiutil', 'create', '-fs', 'HFS+', '-format', 'UDZO', '-volname', name,
                 '-srcfolder', volume, dmg])
            run(['hdiutil', 'verify', dmg])
            mount = scratch / 'mount'
            mount.mkdir()
            run(['hdiutil', 'attach', '-readonly', '-nobrowse', '-mountpoint', mount, dmg])
            try:
                mounted_app = mount / app.name
                require((mount / 'Applications').is_symlink() and
                        os.readlink(mount / 'Applications') == '/Applications', 'DMG install alias missing')
                run(['codesign', '--verify', '--deep', '--strict', mounted_app])
                validate_app(mounted_app, version)
            finally:
                run(['hdiutil', 'detach', mount])
            if identity != '-':
                run(['codesign', '--force', '--sign', identity, '--timestamp', dmg])
                run(['codesign', '--verify', dmg])
            # Keep an uncompressed .app for developer testing as well as the
            # self-contained installer disk image.
            app.rename(staged / app.name)
            write_json(staged / 'package-manifest.json', build_receipt)
            (staged / 'sha256.txt').write_text(f'{digest(dmg)}  {filename}\n')
            require(not out.exists(), f'Output appeared during packaging: {out}')
            staged.rename(out)
    finally:
        lock.rmdir()
    print(f'Packaged {out / filename}')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--images', type=Path, required=True, help='Complete verified Android image artifact')
    parser.add_argument('--publish-dir', type=Path, required=True, help='NativeAOT osx-arm64 publish')
    parser.add_argument('--out', type=Path, required=True, help='New package directory')
    parser.add_argument('--angle-tar', type=Path, help='Reuse the exact pinned macOS ARM64 ANGLE archive')
    parser.add_argument('--dotnet-root', type=Path, help='Build SDK directory containing .NET license notices')
    parser.add_argument('--expected-runtime-commit', help='Require runtime version from exact Git commit')
    parser.add_argument('--allow-fixture', action='store_true', help='Only for a separately identified local test app')
    parser.add_argument('--sign-identity', default='-', help='Developer ID identity, or ad-hoc (-, default)')
    args = parser.parse_args()
    runtime_sdk = args.dotnet_root or (Path(shutil.which('dotnet')).resolve().parent if shutil.which('dotnet') else None)
    if runtime_sdk is None:
        parser.error('Pass --dotnet-root to package the build SDK license notices')
    try:
        package(args.images.resolve(), args.publish_dir.resolve(), args.out.absolute(),
                args.angle_tar.resolve() if args.angle_tar else None, runtime_sdk.resolve(),
                args.allow_fixture, args.sign_identity, args.expected_runtime_commit)
    except (ValueError, OSError, subprocess.CalledProcessError, tarfile.TarError) as error:
        parser.exit(1, f'{error}\n')


if __name__ == '__main__':
    main()
