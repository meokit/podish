#!/usr/bin/env python3
from __future__ import annotations

import argparse
import hashlib
import json
import mimetypes
import os
import shutil
import subprocess
import sys
import tempfile
from datetime import datetime, timezone
from pathlib import Path


DEFAULT_PUBLISH_DIR = Path("artifacts/browser-publish/wwwroot")
DEFAULT_CLOUDFLARE_DIR = Path("Podish.Browser/cloudflare-pages")
DEFAULT_ROOTFS_DIR = Path("Podish.Browser/frontend/public/rootfs")
# Development-only entry points that must never appear in a public Pages
# deployment. Names come from the audit and qualification tooling: a control
# probe, the DNS release gate harness and the netstack DNS self-test.
FORBIDDEN_STAGING_NAMES = (
    "Podish.ControlProbe",
    "release-dns-gate.py",
    "netstack-dns-self-test.py",
)
STATIC_IMMUTABLE_CACHE = "public, max-age=31536000, immutable"
IMAGE_CACHE = "public, max-age=60, s-maxage=300"
DOTNET_LOADER_IMPORT = "'./_framework/dotnet.js'"


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Deploy Podish.Browser publish output to Cloudflare Pages and upload rootfs assets to R2.",
    )
    parser.add_argument("--project-name", required=True, help="Cloudflare Pages project name.")
    parser.add_argument("--r2-bucket", required=True, help="R2 bucket name for rootfs assets.")
    parser.add_argument("--publish-dir", default=str(DEFAULT_PUBLISH_DIR), help="Path to the publish wwwroot directory.")
    parser.add_argument(
        "--rootfs-dir",
        default=str(DEFAULT_ROOTFS_DIR),
        help="Path to the build-rootfs output directory to upload to R2.",
    )
    parser.add_argument(
        "--cloudflare-dir",
        default=str(DEFAULT_CLOUDFLARE_DIR),
        help="Directory that contains the Pages Function source.",
    )
    parser.add_argument("--r2-prefix", default="rootfs", help="Object prefix inside the R2 bucket.")
    parser.add_argument("--android-release-dir", type=Path,
                        help="Verified Android release bundle (native/ and browser/ stores). "
                             "Deploy the Android-only entry instead of the Linux console/rootfs.")
    parser.add_argument("--android-bundle-out", type=Path,
                        help="Optional new local Browser bundle with image, runtime and server.")
    parser.add_argument("--startup-snapshot-dir", type=Path, help="Qualified startup snapshot artifact (opt-in).")
    parser.add_argument("--browser-run-id", help="Expected Browser producer run ID for snapshot provenance.")
    parser.add_argument("--android-gzip-pack", action="store_true",
                        help="Generate and publish independently compressed Android image blocks.")
    parser.add_argument("--android-r2-prefix", default="andish/android",
                        help="Immutable Android image prefix inside the R2 bucket.")
    parser.add_argument("--branch", help="Optional Pages branch name for preview deployments.")
    parser.add_argument("--commit-hash", help="Optional commit hash to pass through to wrangler.")
    parser.add_argument(
        "--compatibility-date",
        help="Wrangler compatibility date. Defaults to the existing wrangler.jsonc value when present, otherwise the current UTC date.",
    )
    parser.add_argument("--wrangler-bin", default="wrangler", help="Wrangler executable to invoke.")
    parser.add_argument("--skip-upload", action="store_true", help="Skip uploading rootfs objects to R2.")
    parser.add_argument("--skip-deploy", action="store_true", help="Skip running wrangler pages deploy.")
    parser.add_argument(
        "--force-rootfs-upload",
        action="store_true",
        help="Upload all rootfs objects even if they already exist remotely.",
    )
    parser.add_argument("--keep-staging", action="store_true", help="Keep the generated .dist directory after deploy.")
    return parser.parse_args()


def main() -> None:
    args = parse_args()

    publish_dir = Path(args.publish_dir).resolve()
    rootfs_dir = Path(args.rootfs_dir).resolve()
    cloudflare_dir = Path(args.cloudflare_dir).resolve()
    r2_prefix = args.r2_prefix.strip("/")

    if not r2_prefix:
        raise SystemExit("--r2-prefix must not be empty")

    # Only Release output may be published: qualification builds export relay and
    # probe entry points that must not be reachable from a public deployment.
    # Validate first, so a dry run exercises the same gate a real deployment passes
    # and a bad tree never leaves the runner.
    validate_publish_dir(publish_dir)

    # Android is a separate product entry. A release verifier must approve the
    # *whole* image bundle before its Browser projection can leave the runner.
    if args.startup_snapshot_dir and (not args.android_release_dir or not args.browser_run_id):
        raise SystemExit("--startup-snapshot-dir requires --android-release-dir and --browser-run-id")
    if args.android_release_dir is None and (args.android_bundle_out or args.android_gzip_pack):
        option = "--android-gzip-pack" if args.android_gzip_pack else "--android-bundle-out"
        raise SystemExit(f"{option} requires --android-release-dir")
    if args.android_release_dir is not None:
        deploy_android(args, publish_dir, cloudflare_dir)
        return

    if args.skip_upload and args.skip_deploy:
        print(f"Validated {publish_dir}: no qualification exports, no development files")
        return

    if not args.skip_upload:
        if not rootfs_dir.is_dir():
            raise SystemExit(f"rootfs directory not found: {rootfs_dir}")
        print(f"Uploading rootfs objects from {rootfs_dir} to R2 bucket {args.r2_bucket}")
        upload_rootfs(
            wrangler_bin=args.wrangler_bin,
            bucket_name=args.r2_bucket,
            rootfs_dir=rootfs_dir,
            r2_prefix=r2_prefix,
            cwd=rootfs_dir,
            skip_existing=not args.force_rootfs_upload,
        )

    if not args.skip_deploy:
        if not publish_dir.is_dir():
            raise SystemExit(f"Publish directory not found: {publish_dir}")
        if not cloudflare_dir.is_dir():
            raise SystemExit(f"Cloudflare directory not found: {cloudflare_dir}")
        staging_dir = cloudflare_dir / ".dist"
        compatibility_date = resolve_compatibility_date(
            cloudflare_dir=cloudflare_dir,
            requested_compatibility_date=args.compatibility_date,
        )

        print(f"Staging static Pages assets from {publish_dir}")
        stage_static_assets(publish_dir, staging_dir)

        print(f"Writing wrangler config in {cloudflare_dir}")
        write_wrangler_config(
            cloudflare_dir=cloudflare_dir,
            project_name=args.project_name,
            bucket_name=args.r2_bucket,
            compatibility_date=compatibility_date,
            rootfs_prefix=r2_prefix,
        )

        print(f"Deploying Pages project {args.project_name}")
        deploy_pages(
            wrangler_bin=args.wrangler_bin,
            project_name=args.project_name,
            staging_dir=staging_dir,
            cwd=cloudflare_dir,
            branch=args.branch,
            commit_hash=args.commit_hash,
        )

    if not args.skip_deploy and not args.keep_staging:
        shutil.rmtree(staging_dir, ignore_errors=True)
        print(f"Removed staging directory {staging_dir}")


def deploy_android(args, publish_dir: Path, cloudflare_dir: Path) -> None:
    import re
    from android_pages import create_local_bundle, prepare_image, stage_entry, upload_objects

    prefix = args.android_r2_prefix.strip("/")
    if not re.fullmatch(r"[A-Za-z0-9_-]+(?:/[A-Za-z0-9_-]+)*", prefix):
        raise SystemExit("Invalid --android-r2-prefix")
    release = args.android_release_dir.resolve(strict=True)
    verifier = Path(__file__).resolve().parents[2] / "android" / "prepare-release-images.py"
    run([sys.executable, str(verifier), "verify", str(release)], cwd=release)
    if not cloudflare_dir.is_dir():
        raise SystemExit(f"Cloudflare directory not found: {cloudflare_dir}")

    # Separate the generated R2 objects from both the verified release input
    # and the Pages static assets. Keep them alive through upload or bundling.
    with tempfile.TemporaryDirectory(prefix="andish-deploy-") as scratch:
        pack_store = Path(scratch) if args.android_gzip_pack else None
        manifest, sidecar, objects = prepare_image(release / "browser", pack_store=pack_store)
        if args.startup_snapshot_dir:
            from startup_snapshot import verify
            identity_manifest, identity_sidecar, _ = prepare_image(release / "browser")
            entry, package = verify(args.startup_snapshot_dir, publish_dir, identity_manifest, identity_sidecar, args.browser_run_id)
            objects["snapshots/" + entry["sha256"] + ".podish-snapshot"] = (package, {"size": entry["byteLength"], "sha256": entry["sha256"]})
        staging_dir = (Path(scratch) if args.skip_deploy else cloudflare_dir) / ".dist"
        try:
            stage_static_assets(publish_dir, staging_dir, android=True)
            stage_entry(staging_dir, manifest, sidecar)
            if args.startup_snapshot_dir:
                (staging_dir / "android" / "startup-snapshots.json").write_text(
                    json.dumps({"formatVersion": 1, "snapshots": [entry]}, separators=(",", ":")) + "\n")
                with (staging_dir / "_headers").open("a") as headers:
                    headers.write("\n/android/startup-snapshots.json\n  Cache-Control: no-cache, must-revalidate\n")
            if args.android_bundle_out:
                create_local_bundle(args.android_bundle_out.resolve(), staging_dir, objects, release)
            if args.skip_deploy:
                print(f"Validated Android release {release} and Pages stage")
                if args.skip_upload:
                    return
            # Upload or verify all immutable objects before publishing manifests.
            upload_objects(bucket=args.r2_bucket, prefix=prefix, objects=objects,
                           skip_existing=not args.force_rootfs_upload, verify_only=args.skip_upload)
            if args.skip_deploy:
                return
            write_wrangler_config(cloudflare_dir=cloudflare_dir, project_name=args.project_name,
                                  bucket_name=args.r2_bucket,
                                  compatibility_date=resolve_compatibility_date(
                                      cloudflare_dir=cloudflare_dir,
                                      requested_compatibility_date=args.compatibility_date),
                                  rootfs_prefix=args.r2_prefix.strip("/"),
                                  android_prefix=prefix)
            deploy_pages(wrangler_bin=args.wrangler_bin, project_name=args.project_name,
                         staging_dir=staging_dir, cwd=cloudflare_dir,
                         branch=args.branch, commit_hash=args.commit_hash)
        finally:
            if not args.skip_deploy and not args.keep_staging and staging_dir.exists():
                shutil.rmtree(staging_dir)


def validate_publish_dir(publish_dir: Path) -> None:
    """Refuse qualification builds and development-only files."""
    if not publish_dir.is_dir():
        raise SystemExit(f"Publish directory not found: {publish_dir}")
    checker = Path(__file__).with_name("check_release_exports.py")
    result = subprocess.run(
        [sys.executable, str(checker), str(publish_dir)],
        capture_output=True, text=True, check=False,
    )
    if result.returncode != 0:
        raise SystemExit(
            "Refusing to deploy: this publish contains qualification exports or is not a "
            "Release build. Publish without --qualification (snapshot relay and diagnostic "
            "entry points must stay out of public deployments).\n"
            + (result.stdout or "") + (result.stderr or ""))
    offenders = []
    for source in publish_dir.rglob("*"):
        relative = source.relative_to(publish_dir).as_posix()
        if any(part.startswith(name) or part == name
               for part in relative.split("/") for name in FORBIDDEN_STAGING_NAMES):
            offenders.append(relative)
    if offenders:
        raise SystemExit(
            "Refusing to deploy: development-only files are present in the publish tree: "
            + ", ".join(sorted(offenders)[:10]))


def stage_static_assets(publish_dir: Path, staging_dir: Path, *, android: bool = False) -> None:
    if staging_dir.exists():
        shutil.rmtree(staging_dir)
    staging_dir.mkdir(parents=True, exist_ok=True)

    for source in publish_dir.rglob("*"):
        relative_path = source.relative_to(publish_dir)
        if (android and relative_path.parts[0] == "android") or should_skip_publish_path(source, relative_path):
            continue
        destination = staging_dir / relative_path
        if source.is_dir():
            destination.mkdir(parents=True, exist_ok=True)
            continue
        destination.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(source, destination)

    fingerprint_dotnet_loader(staging_dir)
    write_headers_file(staging_dir / "_headers")


def fingerprint_dotnet_loader(staging_dir: Path) -> None:
    """Bind the worker to the exact loader/boot manifest in this release.

    The custom domain's minimum browser TTL may override no-cache for
    static JS. A content-addressed URL makes that irrelevant and leaves
    unchanged native/runtime Wasm asset URLs (and their caches) intact.
    """
    loader = staging_dir / "_framework/dotnet.js"
    worker = staging_dir / "podish-worker.mjs"
    if not loader.is_file() or not worker.is_file():
        raise ValueError("Pages publish is missing dotnet.js or podish-worker.mjs")
    content = loader.read_bytes()
    name = f"dotnet.loader.{hashlib.sha256(content).hexdigest()}.js"
    text = worker.read_text(encoding="utf-8")
    if text.count(DOTNET_LOADER_IMPORT) != 1:
        raise ValueError("Expected exactly one stable dotnet.js import in podish-worker.mjs")
    loader.with_name(name).write_bytes(content)
    worker.write_text(text.replace(DOTNET_LOADER_IMPORT, f"'./_framework/{name}'"), encoding="utf-8")


def should_skip_publish_path(source_path: Path, relative_path: Path) -> bool:
    parts = relative_path.parts
    if not parts:
        return False
    if parts[0] == "rootfs":
        return True
    # Only the framework loader resolves .wasm.br. Emscripten workers fetch
    # their own .wasm file directly, even when publish compressed it too.
    if parts[0] == "_framework" and relative_path.suffix == ".wasm":
        compressed_path = source_path.with_name(f"{source_path.name}.br")
        if compressed_path.exists():
            return True
    if relative_path.suffix in {".br", ".gz"}:
        if parts[0] == "_framework" and relative_path.name.endswith(".wasm.br"):
            return False
        return True
    return any(part == ".DS_Store" for part in parts)


def write_headers_file(headers_path: Path) -> None:
    headers_path.write_text(
        """/*
  Cross-Origin-Opener-Policy: same-origin
  Cross-Origin-Embedder-Policy: require-corp
  Cross-Origin-Resource-Policy: same-origin

/index.html
  Cache-Control: no-cache, must-revalidate

/_framework/dotnet.js
  Cache-Control: no-store, max-age=0, must-revalidate

/_framework/dotnet.loader.*.js
  Cache-Control: public, max-age=31536000, immutable

/_framework/dotnet.native*.js
  Cache-Control: public, max-age=31536000, immutable

/_framework/dotnet.runtime*.js
  Cache-Control: public, max-age=31536000, immutable

/_framework/*.wasm
  Cache-Control: public, max-age=31536000, immutable

/_framework/*.wasm.br
  Content-Type: application/wasm
  Content-Encoding: br
  Cache-Control: public, max-age=31536000, immutable

/assets/*
  Cache-Control: public, max-age=31536000, immutable

/*.mjs
  Cache-Control: no-cache, must-revalidate

/podish-silk-db.wasm
  Cache-Control: no-cache, must-revalidate

/*.css
  Cache-Control: public, max-age=31536000, immutable
""",
        encoding="utf-8",
    )


def resolve_compatibility_date(*, cloudflare_dir: Path, requested_compatibility_date: str | None) -> str:
    if requested_compatibility_date:
        return requested_compatibility_date

    config_path = cloudflare_dir / "wrangler.jsonc"
    if config_path.is_file():
        try:
            existing_config = json.loads(config_path.read_text(encoding="utf-8"))
        except json.JSONDecodeError:
            existing_config = None
        if isinstance(existing_config, dict):
            existing_date = existing_config.get("compatibility_date")
            if isinstance(existing_date, str) and existing_date:
                return existing_date

    return datetime.now(timezone.utc).date().isoformat()


def write_wrangler_config(
    *,
    cloudflare_dir: Path,
    project_name: str,
    bucket_name: str,
    compatibility_date: str,
    rootfs_prefix: str,
    android_prefix: str | None = None,
) -> None:
    config = {
        "$schema": "../frontend/node_modules/wrangler/config-schema.json",
        "name": project_name,
        "compatibility_date": compatibility_date,
        "pages_build_output_dir": "./.dist",
        "vars": {
            "ROOTFS_PREFIX": rootfs_prefix,
        },
        "r2_buckets": [
            {
                "binding": "ROOTFS_BUCKET",
                "bucket_name": bucket_name,
            }
        ],
    }
    if android_prefix is not None:
        config["vars"]["ANDROID_IMAGE_PREFIX"] = android_prefix
    config_path = cloudflare_dir / "wrangler.jsonc"
    config_path.write_text(f"{json.dumps(config, indent=2)}\n", encoding="utf-8")


def upload_rootfs(
    *,
    wrangler_bin: str,
    bucket_name: str,
    rootfs_dir: Path,
    r2_prefix: str,
    cwd: Path,
    skip_existing: bool,
) -> None:
    files = sorted(
        (
            path
            for path in rootfs_dir.rglob("*")
            if path.is_file() and path.name != ".DS_Store" and path.suffix not in {".br", ".gz", ".tmp"}
        ),
        # Publish content first, then the metadata and finally its cache sidecar.
        key=lambda p: (p.name == "image-cache.json", p.name == "image.json", str(p)),
    )
    if not files:
        raise SystemExit(f"No rootfs files found under {rootfs_dir}")

    for path in files:
        relative_path = path.relative_to(rootfs_dir).as_posix()
        object_key = "/".join(part for part in (r2_prefix, relative_path) if part)
        content_type = guess_content_type(path)
        mutable_manifest = path.name in {"image.json", "image-cache.json"}
        cache_control = IMAGE_CACHE if mutable_manifest else STATIC_IMMUTABLE_CACHE
        should_skip_existing = skip_existing and not mutable_manifest

        if should_skip_existing and remote_object_exists(
            wrangler_bin=wrangler_bin,
            bucket_name=bucket_name,
            object_key=object_key,
            cwd=cwd,
        ):
            print(f"= Skipping existing rootfs object: {bucket_name}/{object_key}")
            continue

        command = [
            wrangler_bin,
            "r2",
            "object",
            "put",
            f"{bucket_name}/{object_key}",
            "--file",
            str(path),
            "--content-type",
            content_type,
            "--cache-control",
            cache_control,
            "--remote",
        ]
        run(command, cwd=cwd)


def deploy_pages(
    *,
    wrangler_bin: str,
    project_name: str,
    staging_dir: Path,
    cwd: Path,
    branch: str | None,
    commit_hash: str | None,
) -> None:
    command = [
        wrangler_bin,
        "pages",
        "deploy",
        str(staging_dir),
        "--project-name",
        project_name,
    ]
    if branch:
        command.extend(["--branch", branch])
    if commit_hash:
        command.extend(["--commit-hash", commit_hash])
    run(command, cwd=cwd)


def guess_content_type(path: Path) -> str:
    if path.suffix == ".wasm":
        return "application/wasm"
    if path.suffix == ".mjs":
        return "text/javascript; charset=utf-8"
    if path.suffix == ".json":
        return "application/json; charset=utf-8"
    guessed_type, _ = mimetypes.guess_type(path.name)
    return guessed_type or "application/octet-stream"


def remote_object_exists(*, wrangler_bin: str, bucket_name: str, object_key: str, cwd: Path) -> bool:
    with tempfile.NamedTemporaryFile(prefix="deploy-pages-r2-check-", delete=False) as temporary_file:
        temp_path = Path(temporary_file.name)
    try:
        result = subprocess.run(
            [
                wrangler_bin,
                "r2",
                "object",
                "get",
                f"{bucket_name}/{object_key}",
                "--file",
                str(temp_path),
                "--remote",
            ],
            cwd=cwd,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            check=False,
        )
        return result.returncode == 0
    finally:
        try:
            os.unlink(temp_path)
        except FileNotFoundError:
            pass


def run(command: list[str], *, cwd: Path) -> None:
    print("+", " ".join(command))
    subprocess.run(command, cwd=cwd, check=True)


if __name__ == "__main__":
    main()
