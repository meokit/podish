#!/usr/bin/env python3
"""Prepare an Android-only Pages release and upload its immutable image assets.

Pages serves the manifest from the same deployment as the runtime. The large
TAR/index objects are content-addressed in R2, so an older running worker can
continue streaming the exact image it opened after a newer Pages deployment.
"""
from __future__ import annotations

import hashlib
import json
import os
from pathlib import Path
import re
import shutil

from build_image_cache_manifest import BLOCK_SIZE, describe, make_gzip_pack, safe_path

PAGE_ASSET_LIMIT = 25 * 1024 * 1024


def prepare_image(image_dir: Path, *, pack_store: Path | None = None) -> tuple[bytes, bytes, dict[str, tuple[Path, dict]]]:
    """Return served manifest, cache sidecar, and content-addressed uploads.

    The caller must first verify the complete Android release bundle with the
    image pipeline's release verifier. Never upload diagnostic fixture files.
    If provided, pack_store receives the generated packs outside that bundle.
    """
    image_dir = image_dir.resolve(strict=True)
    image_path = safe_path(image_dir, "image.json")
    image = json.loads(image_path.read_bytes())
    if image.get("Architecture") != "arm64" or not image.get("Layers"):
        raise ValueError("Expected a prepared Android ARM64 image store")
    objects = {}
    packs = {}
    layers = []
    for layer in image["Layers"]:
        blob_path = safe_path(image_dir, layer["BlobPath"])
        index_path = safe_path(image_dir, layer["IndexPath"])
        blob = describe(blob_path, blocks=True)
        index = describe(index_path)
        if layer.get("Digest") != "sha256:" + blob["sha256"] or layer.get("Size") != blob["size"]:
            raise ValueError(f"Layer digest/size mismatch: {blob_path}")
        # Index hashes are independent of layer hashes (the same TAR can be
        # indexed by a different version of the indexer).
        blob_key = f"blobs/{blob['sha256']}.tar"
        index_key = f"indexes/{index['sha256']}.index.json"
        layer["BlobPath"], layer["IndexPath"] = blob_key, index_key
        objects[blob_key] = (blob_path, blob)
        objects[index_key] = (index_path, index)
        if pack_store is not None:
            if blob_key not in packs:
                pack = make_gzip_pack(blob_path, pack_store, blob["blocks"])
                packs[blob_key] = pack
                objects[pack["path"]] = (pack_store / pack["path"], pack)
            blob = {**blob, "pack": packs[blob_key]}
        layers.append({"blob": {"path": blob_key, **blob}, "index": {"path": index_key, **index}})
    manifest = (json.dumps(image, indent=2) + "\n").encode()
    sidecar = (json.dumps({
        "version": 1, "blockSize": BLOCK_SIZE,
        "image": {"sha256": hashlib.sha256(manifest).hexdigest(), "size": len(manifest)},
        "layers": layers,
    }, separators=(",", ":")) + "\n").encode()
    return manifest, sidecar, objects


def stage_entry(staging_dir: Path, manifest: bytes, sidecar: bytes) -> None:
    index = staging_dir / "index.html"
    html = index.read_text(encoding="utf-8")
    if "</head>" not in html:
        raise ValueError("Pages publish is missing an HTML head")
    marker = '<meta name="podish-product" content="android">'
    if marker not in html:
        html = html.replace("</head>", marker + "\n</head>", 1)
    index.write_text(html, encoding="utf-8")
    image = staging_dir / "android"
    image.mkdir(exist_ok=True)
    (image / "image.json").write_bytes(manifest)
    (image / "image-cache.json").write_bytes(sidecar)
    repo = Path(__file__).resolve().parents[2]
    for name in ("LICENSE.md", "THIRD_PARTY_NOTICES.md"):
        shutil.copyfile(repo / name, staging_dir / name)
    with (staging_dir / "_headers").open("a", encoding="utf-8") as headers:
        headers.write("\n/android/image.json\n  Cache-Control: no-cache, must-revalidate\n"
                      "\n/android/image-cache.json\n  Cache-Control: no-cache, must-revalidate\n")
    validate_asset_sizes(staging_dir)


def create_local_bundle(bundle: Path, staging_dir: Path, objects: dict, release: Path) -> None:
    """Include all bytes needed to run on loopback, without Cloudflare."""
    bundle.mkdir(parents=True, exist_ok=False)
    try:
        wwwroot = bundle / "wwwroot"
        shutil.copytree(staging_dir, wwwroot)
        for relative, (source, _) in objects.items():
            target = wwwroot / "android" / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(source, target)
        shutil.copyfile(Path(__file__).resolve().parents[2] / "scripts" / "serve_browserwasm.py",
                        bundle / "serve.py")
        release_manifest = release / "manifest.json"
        shutil.copyfile(release_manifest, bundle / "image-release-manifest.json")
        is_release_image = json.loads(release_manifest.read_text()).get("qualification") == "release"
        image_notice = ("Image: verified source release candidate.\n" if is_release_image else
                        "Image: LOCAL TEST FIXTURE — not eligible for public release.\n")
        (bundle / "README.txt").write_text(
            "Andish Browser — Android 13\n\n"
            "Run with Python 3: python3 serve.py --dir wwwroot\n"
            "Open http://127.0.0.1:8081 in a supported browser.\n"
            "The server defaults to loopback; do not expose this local server publicly.\n"
            "All Android image bytes are bundled; no Cloudflare credentials are required.\n"
            + image_notice + "Check downloaded files with: shasum -a 256 -c sha256.txt\n",
            encoding="utf-8")
        files = sorted(path for path in bundle.rglob("*") if path.is_file())
        with (bundle / "sha256.txt").open("w", encoding="utf-8") as listing:
            for path in files:
                with path.open("rb") as stream:
                    digest = hashlib.file_digest(stream, "sha256").hexdigest()
                listing.write(f"{digest}  {path.relative_to(bundle).as_posix()}\n")
    except Exception:
        shutil.rmtree(bundle)
        raise


def validate_asset_sizes(staging_dir: Path) -> None:
    for path in staging_dir.rglob("*"):
        if path.is_file() and path.stat().st_size > PAGE_ASSET_LIMIT:
            raise ValueError(f"Pages asset exceeds 25 MiB: {path.relative_to(staging_dir)}")


def upload_objects(*, bucket: str, prefix: str, objects: dict,
                   skip_existing: bool, verify_only: bool = False) -> None:
    # Optional dependency for Android releases only; Wrangler keeps the legacy
    # Linux rootfs workflow unchanged. The S3 API supports multipart uploads.
    import boto3
    from boto3.s3.transfer import TransferConfig
    from botocore.exceptions import ClientError
    from botocore.config import Config

    account = os.environ.get("CLOUDFLARE_ACCOUNT_ID", "")
    if not re.fullmatch(r"[0-9a-fA-F]{32}", account):
        raise ValueError("CLOUDFLARE_ACCOUNT_ID must be a Cloudflare account ID")
    if not all(os.environ.get(key) for key in ("AWS_ACCESS_KEY_ID", "AWS_SECRET_ACCESS_KEY")):
        raise ValueError("Set R2 S3 credentials (AWS_ACCESS_KEY_ID and AWS_SECRET_ACCESS_KEY)")
    client = boto3.client("s3", endpoint_url=f"https://{account}.r2.cloudflarestorage.com",
                          region_name="auto", config=Config(
                              request_checksum_calculation="when_required",
                              response_checksum_validation="when_required",
                              s3={"addressing_style": "path"}))
    config = TransferConfig(multipart_threshold=64 * 1024 ** 2,
                            multipart_chunksize=32 * 1024 ** 2, max_concurrency=4)
    for relative, (path, record) in sorted(objects.items()):
        key = f"{prefix}/{relative}"

        def matches(head):
            return (head["ContentLength"] == record["size"]
                    and head.get("Metadata", {}).get("sha256") == record["sha256"])

        try:
            head = client.head_object(Bucket=bucket, Key=key)
        except ClientError as error:
            if str(error.response.get("Error", {}).get("Code")) not in ("404", "NoSuchKey", "NotFound"):
                raise
            head = None
        if head is not None and not matches(head):
            raise ValueError(f"Immutable object exists with different size/digest metadata: {key}")
        if head is not None and (skip_existing or verify_only):
            print(f"= Verified existing Android image object: {key}")
            continue
        if verify_only:
            raise ValueError(f"Missing Android image object: {key}")
        print(f"+ Upload Android image object: {key} ({record['size']} bytes)")
        cache_control = "public, max-age=31536000, immutable"
        if key.endswith((".gzpack", ".podish-snapshot")):
            cache_control += ", no-transform"
        client.upload_file(str(path), bucket, key, ExtraArgs={
            "ContentType": "application/json" if key.endswith(".json") else "application/octet-stream",
            "CacheControl": cache_control,
            "Metadata": {"sha256": record["sha256"]},
        }, Config=config)
        if not matches(client.head_object(Bucket=bucket, Key=key)):
            raise ValueError(f"Uploaded Android image object did not verify: {key}")
