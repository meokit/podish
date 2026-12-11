#!/usr/bin/env python3
"""Build and verify self-contained Native and Browser Android release image stores."""
import argparse
import hashlib
import io
import json
import os
from pathlib import Path, PurePosixPath
import re
import shutil
import stat
import sys
import tarfile
from tempfile import TemporaryDirectory

# Import the existing producers/checkers without changing their CLI or imports.
import importlib.util


def load_script(name):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name(name + '.py'))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


rootfs = load_script('verify-stage2-rootfs')
indexer = load_script('prepare-stage2-browser-image')
patches = load_script('apply-patches')
HWC = 'vendor/lib64/hw/hwcomposer.podish.so'
SCHEMA_VERSION = 1
PRODUCT = 'redroid_arm64_only-userdebug'
PROFILES = ('native', 'browser')
RELEASE_INPUTS = {
    'native-rootfs.tar', 'browser-rootfs.tar', 'system.img', 'vendor.img', 'rootfs-verification.json',
}
HEX_SHA256 = re.compile(r'[0-9a-f]{64}')
HEX_COMMIT = re.compile(r'[0-9a-f]{40}')


def require(condition, message):
    if not condition:
        raise ValueError(message)


def digest(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def regular_file(path):
    require(path.is_file() and not path.is_symlink(), f'Expected a regular file: {path}')
    return path


def relative_file(root, name):
    """Checksum and image references must remain inside their artifact root."""
    require(isinstance(name, str) and name and '\\' not in name,
            f'Invalid relative path: {name!r}')
    path = PurePosixPath(name)
    require(not path.is_absolute() and path.as_posix() == name and
            path.name not in ('', '.', '..') and '..' not in path.parts and
            not any(ord(c) < 32 for c in name), f'Invalid relative path: {name!r}')
    target = root
    for part in path.parts:
        target = target / part
        require(not target.is_symlink(), f'Symlink artifact path: {name}')
    return regular_file(target)


def parse_checksums(path):
    result = {}
    for line in regular_file(path).read_text().splitlines():
        match = re.fullmatch(r'([0-9a-f]{64}) [ *](.+)', line)
        require(match is not None, f'Malformed checksum row: {line!r}')
        sha, name = match.groups()
        require(name not in result, f'Duplicate checksum row: {name}')
        # Validate path syntax separately; the full verification mode also
        # checks that each path exists without traversing symlinks.
        relative = PurePosixPath(name)
        require(name and '\\' not in name and not relative.is_absolute() and
                relative.as_posix() == name and '..' not in relative.parts and
                relative.name not in ('', '.', '..') and
                not any(ord(c) < 32 for c in name), f'Unsafe checksum path: {name!r}')
        result[name] = sha
    require(bool(result), f'Empty checksum file: {path}')
    return result


def check_files(root, sums):
    for name, sha in sums.items():
        require(digest(relative_file(root, name)) == sha, f'SHA-256 mismatch: {name}')


def tree_files(root):
    names = []
    for path in root.rglob('*'):
        require(not path.is_symlink(), f'Symlink in artifact tree: {path}')
        if path.is_dir():
            continue
        require(stat.S_ISREG(path.stat().st_mode), f'Not a regular file: {path}')
        names.append(path.relative_to(root).as_posix())
    return sorted(names)


def write_json(path, payload):
    path.write_text(json.dumps(payload, indent=2, sort_keys=True) + '\n')


def read_provenance(path):
    values = {}
    for line in regular_file(path).read_text().splitlines():
        key, sep, value = line.partition('=')
        require(sep and key and value and key not in values, f'Invalid source provenance row: {line!r}')
        values[key] = value
    require(HEX_COMMIT.fullmatch(values.get('podish_commit', '')) is not None,
            'Missing exact Podish build revision')
    require(values.get('aosp_manifest') == patches.AOSP_MANIFEST_COMMIT,
            'Unexpected AOSP source manifest revision')
    require(values.get('redroid_patches') == patches.REDROID_PATCHES_COMMIT,
            'Unexpected ReDroid patches revision')
    require(values.get('product') == PRODUCT and values.get('modules') == 'systemimage vendorimage',
            'Incorrect Stage 2 build product or modules')
    require(values.get('WITH_DEXPREOPT') == 'true', 'Release image requires dexpreopt')
    return values


def read_hwc(path):
    # ET_DYN, ELF64 little-endian and EM_AARCH64; the host-specific HAL must
    # never enter an Android ARM64 image. Require a bounded regular payload.
    require(64 <= regular_file(path).stat().st_size <= (64 << 20),
            'Unexpected HWC library size')
    payload = path.read_bytes()
    require(payload[:6] == b'\x7fELF\x02\x01' and
            payload[16:18] == b'\x03\x00' and payload[18:20] == b'\xb7\x00',
            'HWC is not an AArch64 ELF shared object')
    return payload


def integrate_hwc(source, destination, hwc):
    """Copy the verified physical tar and add the production HWC before indexing.

    A real file in both resulting images avoids relying on diagnostic bind
    mounts or overlay layers. Preserve source tar payloads and reject an
    unexpected pre-existing HAL rather than silently replacing it.
    """
    payload_sha = hashlib.sha256(hwc).hexdigest()
    with tarfile.open(source, 'r:') as archive:
        entries = rootfs.members(archive)
        for directory in ('vendor', 'vendor/lib64', 'vendor/lib64/hw'):
            require(directory in entries and entries[directory].isdir(),
                    f'Invalid HWC destination directory in source tar: {directory}')
        existing = entries.get(HWC)
        if existing is not None:
            require(existing.isfile() and existing.uid == existing.gid == 0 and existing.mode == 0o644 and
                    rootfs.member_digest(archive, entries, HWC) == payload_sha,
                    'Source tar contains an unexpected HWC; use a matched source export')
    shutil.copyfile(source, destination)
    if existing is None:
        with tarfile.open(destination, 'a:', format=tarfile.PAX_FORMAT) as archive:
            member = tarfile.TarInfo(HWC)
            member.mode = 0o644
            member.uid = member.gid = member.mtime = 0
            member.size = len(hwc)
            archive.addfile(member, io.BytesIO(hwc))


def verify_software_hwc(blob, expected_sha):
    with tarfile.open(blob, 'r:') as archive:
        entries = rootfs.members(archive)
        library = entries.get(HWC)
        require(library is not None and library.isfile() and library.uid == library.gid == 0
                and library.mode == 0o644 and library.size >= 64,
                f'Missing or invalid physical software HWC: {HWC}')
        require(rootfs.member_digest(archive, entries, HWC) == expected_sha,
                'Software HWC payload differs from the declared build input')
        # The boot profile chooses this HAL only via the source gpu_config
        # path. Check that the paired gralloc/guest software EGL and the
        # source Wayland selection logic remain present.
        gpu_config = rootfs.read(archive, entries, 'vendor/bin/gpu_config.sh')
        require(b'ro.boot.podish_wayland' in gpu_config and
                b'/vendor/lib64/hw/hwcomposer.podish.so' in gpu_config and
                b'ro.hardware.hwcomposer podish' in gpu_config,
                'Source gpu_config lacks the software Wayland HWC selection')
        rootfs.member_digest(archive, entries, 'vendor/lib64/hw/gralloc.podish.so')
        require(any(name.endswith(('/libEGL_angle.so', '/libEGL_swiftshader.so')) and
                    name.startswith(('vendor/lib64/', 'system/lib64/')) and
                    member.isfile() and member.size > 0 for name, member in entries.items()),
                'Source guest software EGL driver is missing')
        elf = archive.extractfile(library).read(64)
        require(elf[:6] == b'\x7fELF\x02\x01' and elf[16:20] == b'\x03\x00\xb7\x00',
                'Physical HWC is not an AArch64 ELF shared object')


def prepare_store(blob, out, profile):
    # The existing indexer verifies all paths, metadata and byte offsets.
    indexer.prepare(blob, out)
    image = out / 'image.json'
    metadata = json.loads(image.read_text())
    layer = metadata['Layers'][0]
    blob_name = 'blobs/' + layer['Digest'].removeprefix('sha256:') + '.tar'
    index_name = 'indexes/' + digest(out / layer['IndexPath']) + '.index.json'
    (out / layer['BlobPath']).rename(out / blob_name)
    (out / layer['IndexPath']).rename(out / index_name)
    layer['BlobPath'], layer['IndexPath'] = blob_name, index_name
    metadata.update(ImageReference=f'localhost/andish:{profile}', Repository='andish', Tag=profile)
    write_json(image, metadata)
    verification = indexer.verify_index(out / blob_name, image)
    write_json(out / 'index-verification.json', verification)
    return {
        'imagePath': f'{profile}/image.json',
        'blobPath': f'{profile}/{blob_name}',
        'indexPath': f'{profile}/{index_name}',
        'blobSha256': verification['blob_sha256'],
        'indexSha256': verification['index_sha256'],
        'imageSha256': verification['image_sha256'],
        'blobBytes': layer['Size'],
    }


def verify_store(root, profile, record, hwc_sha):
    store = root / profile
    require(record.get('imagePath') == f'{profile}/image.json', 'Incorrect image path')
    image = relative_file(root, record['imagePath'])
    metadata = json.loads(image.read_text())
    require(metadata.get('StoreDirectory') == '.' and metadata.get('Architecture') == 'arm64'
            and metadata.get('ImageReference') == f'localhost/andish:{profile}'
            and metadata.get('Repository') == 'andish' and metadata.get('Tag') == profile
            and len(metadata.get('Layers', [])) == 1
            and all(metadata.get(key) is None for key in ('ConfigUser', 'ConfigEntrypoint', 'ConfigCmd', 'ConfigEnv', 'ConfigWorkingDir')),
            f'Unexpected runtime image metadata: {profile}')
    layer = metadata['Layers'][0]
    for kind, ext in (('blob', '.tar'), ('index', '.index.json')):
        key = kind + 'Sha256'
        sha = record.get(key)
        require(isinstance(sha, str) and HEX_SHA256.fullmatch(sha), f'Invalid {kind} digest')
        relative = f'{kind}s/{sha}{ext}'
        if kind == 'index':
            relative = f'indexes/{sha}{ext}'
        require(layer.get(kind.title() + 'Path') == relative and
                record.get(kind + 'Path') == f'{profile}/{relative}',
                f'Non-content-addressed {kind} path: {profile}')
        relative_file(store, relative)
    blob = relative_file(root, record['blobPath'])
    require(layer.get('Digest') == metadata.get('ManifestDigest') == 'sha256:' + record['blobSha256']
            and layer.get('Size') == record.get('blobBytes') == blob.stat().st_size
            and layer.get('MediaType') == 'application/vnd.oci.image.layer.v1.tar',
            f'Layer digest/size/type mismatch: {profile}')
    report = indexer.verify_index(blob, image)
    require(report == json.loads(relative_file(store, 'index-verification.json').read_text()),
            f'Index verification receipt mismatch: {profile}')
    require(report['image_sha256'] == record.get('imageSha256') and
            report['blob_sha256'] == record['blobSha256'] and report['index_sha256'] == record['indexSha256'],
            f'Image verification digest mismatch: {profile}')
    verify_software_hwc(blob, hwc_sha)
    return blob


def verify_release(root, *, allow_fixture=False, expected_podish_commit=None):
    root = root.resolve()
    sums = parse_checksums(root / 'sha256.txt')
    require(set(sums) | {'sha256.txt'} == set(tree_files(root)), 'Unlisted or missing artifact file')
    check_files(root, sums)
    manifest = json.loads(relative_file(root, 'manifest.json').read_text())
    require(manifest.get('schemaVersion') == SCHEMA_VERSION and
            manifest.get('product') == PRODUCT and manifest.get('architecture') == 'arm64'
            and manifest.get('browserProfile') == 'webview', 'Unknown image artifact contract')
    qualification = manifest.get('qualification')
    require(qualification == 'release' or (allow_fixture and qualification == 'fixture'),
            'Fixture image bundle is not eligible for release; use --allow-fixture only for local tests')
    source = manifest['source']
    for name in ('nativeTarSha256', 'hwcSha256'):
        require(isinstance(source.get(name), str) and HEX_SHA256.fullmatch(source[name]), f'Invalid source digest: {name}')
    if qualification == 'release':
        require(source.get('provenance') == read_provenance(root / 'source-provenance.txt'),
                'Source provenance receipt mismatch')
        if expected_podish_commit is not None:
            require(source['provenance']['podish_commit'] == expected_podish_commit,
                    'Unexpected Podish image build commit')
        export_sums = parse_checksums(root / 'source-sha256.txt')
        require(RELEASE_INPUTS.issubset(export_sums) and
                export_sums['native-rootfs.tar'] == source['nativeTarSha256'],
                'Missing or mismatched Stage 2 export receipt')
    else:
        require(expected_podish_commit is None, 'A fixture has no verified Podish build commit')
    require(set(manifest['images']) == set(PROFILES), 'Need both Native and Browser image stores')
    expected = {'manifest.json', 'rootfs-verification.json'}
    if qualification == 'release':
        expected.update(('source-provenance.txt', 'source-sha256.txt'))
    for profile in PROFILES:
        record = manifest['images'][profile]
        expected.update((record['imagePath'], record['blobPath'], record['indexPath'],
                         f'{profile}/index-verification.json'))
    require(set(sums) == expected, 'Unexpected artifact file in image bundle')
    native, browser = (verify_store(root, profile, manifest['images'][profile], source['hwcSha256'])
                       for profile in PROFILES)
    report = rootfs.verify(native, browser, round2_nfc=True, browser_profile='webview')
    require(report == json.loads(relative_file(root, 'rootfs-verification.json').read_text()),
            'Rootfs verification receipt mismatch')
    return manifest


def prepare_bundle(native, hwc_path, output, qualification, source, source_provenance=None, source_checksums=None):
    native = regular_file(native)
    require(digest(native) == source['nativeTarSha256'], 'Native input SHA-256 mismatch')
    hwc = read_hwc(hwc_path)
    require(hashlib.sha256(hwc).hexdigest() == source['hwcSha256'], 'HWC input SHA-256 mismatch')
    output = output.absolute()
    output.parent.mkdir(parents=True, exist_ok=True)
    require(not output.exists() and not output.is_symlink(), f'Output already exists: {output}')
    # One writer per output name; all assembly and verification happens in
    # private sibling staging on the same filesystem.
    lock = output.parent / f'.{output.name}.lock'
    lock.mkdir()
    try:
        require(not output.exists() and not output.is_symlink(), f'Output already exists: {output}')
        with TemporaryDirectory(dir=output.parent, prefix=f'.{output.name}.partial-') as tmp:
            scratch = Path(tmp)
            staging = scratch / 'bundle'
            staging.mkdir()
            full = scratch / 'native-rootfs.tar'
            trimmed = scratch / 'browser-rootfs.tar'
            integrate_hwc(native, full, hwc)
            rootfs.trim.trim_rootfs(full, trimmed, profile='webview')
            write_json(staging / 'rootfs-verification.json',
                       rootfs.verify(full, trimmed, round2_nfc=True, browser_profile='webview'))
            images = {}
            for profile, blob in (('native', full), ('browser', trimmed)):
                images[profile] = prepare_store(blob, staging / profile, profile)
                blob.unlink()
            if qualification == 'release':
                shutil.copyfile(source_provenance, staging / 'source-provenance.txt')
                shutil.copyfile(source_checksums, staging / 'source-sha256.txt')
            manifest = {
                'schemaVersion': SCHEMA_VERSION,
                'product': PRODUCT,
                'architecture': 'arm64',
                'browserProfile': 'webview',
                'qualification': qualification,
                'source': source,
                'images': images,
            }
            write_json(staging / 'manifest.json', manifest)
            (staging / 'sha256.txt').write_text(''.join(
                f'{digest(staging / name)}  {name}\n' for name in tree_files(staging)))
            verify_release(staging, allow_fixture=qualification == 'fixture')
            require(not output.exists() and not output.is_symlink(), f'Output appeared during preparation: {output}')
            staging.rename(output)
            return manifest
    finally:
        lock.rmdir()


def prepare_release(stage2, hwc, source_provenance, out, expected_podish_commit=None):
    # Require a verified, matched export from the pinned full Stage 2 build.
    sums = parse_checksums(stage2 / 'sha256.txt')
    require(RELEASE_INPUTS.issubset(sums), 'Missing Stage 2 export checksums')
    check_files(stage2, sums)
    provenance = read_provenance(source_provenance)
    if expected_podish_commit is not None:
        require(provenance['podish_commit'] == expected_podish_commit,
                'Unexpected Podish image build commit')
    static_report = rootfs.verify(stage2 / 'native-rootfs.tar', stage2 / 'browser-rootfs.tar', round2_nfc=True)
    require(static_report == json.loads((stage2 / 'rootfs-verification.json').read_text()),
            'Stage 2 export does not match its verification receipt')
    return prepare_bundle(stage2 / 'native-rootfs.tar', hwc, out, 'release', {
        'nativeTarSha256': sums['native-rootfs.tar'],
        'hwcSha256': digest(regular_file(hwc)),
        'provenance': provenance,
    }, source_provenance, stage2 / 'sha256.txt')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest='command', required=True)
    prepare = sub.add_parser('prepare', help='Create a release-candidate bundle from a verified source export')
    prepare.add_argument('--stage2-dir', type=Path, required=True)
    prepare.add_argument('--hwc-so', type=Path, required=True)
    prepare.add_argument('--source-provenance', type=Path, required=True)
    prepare.add_argument('--out', type=Path, required=True)
    prepare.add_argument('--expected-podish-commit', help='Reject a build receipt from a different commit')
    fixture = sub.add_parser('prepare-fixture', help='Local test only; explicitly pin a historical native tar and HAL')
    fixture.add_argument('--native-tar', type=Path, required=True)
    fixture.add_argument('--native-sha256', required=True)
    fixture.add_argument('--hwc-so', type=Path, required=True)
    fixture.add_argument('--hwc-sha256', required=True)
    fixture.add_argument('--out', type=Path, required=True)
    verify = sub.add_parser('verify', help='Verify the complete artifact bundle and its static image gates')
    verify.add_argument('bundle', type=Path)
    verify.add_argument('--allow-fixture', action='store_true', help='Permit a non-release bundle for local testing only')
    verify.add_argument('--expected-podish-commit', help='Reject a build receipt from a different commit')
    args = parser.parse_args()
    try:
        if args.command == 'prepare':
            result = prepare_release(args.stage2_dir, args.hwc_so, args.source_provenance, args.out,
                                     args.expected_podish_commit)
        elif args.command == 'prepare-fixture':
            result = prepare_bundle(args.native_tar, args.hwc_so, args.out, 'fixture', {
                'nativeTarSha256': args.native_sha256,
                'hwcSha256': args.hwc_sha256,
            })
        else:
            result = verify_release(args.bundle, allow_fixture=args.allow_fixture,
                                    expected_podish_commit=args.expected_podish_commit)
    except (OSError, ValueError, KeyError, TypeError, tarfile.TarError) as error:
        parser.exit(1, f'{error}\n')
    print(json.dumps(result, indent=2, sort_keys=True))


if __name__ == '__main__':
    main()
