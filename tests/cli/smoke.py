#!/usr/bin/env python3
"""Exercise the native CLI entry point without a registry or cross-compiler."""

import io
import json
import os
from pathlib import Path
import struct
import subprocess
import sys
import tarfile
import tempfile


def write_rootfs(rootfs):
    # Static ELF32/i386 executable whose _start exits with status 37.
    code = bytes.fromhex("b801000000 bb25000000 cd80")
    base, offset = 0x08048000, 0x1000
    ident = b"\x7fELF\x01\x01\x01" + bytes(9)
    header = struct.pack("<16sHHIIIIIHHHHHH", ident, 2, 3, 1,
                         base + offset, 52, 0, 0, 52, 32, 1, 0, 0, 0)
    size = offset + len(code)
    load = struct.pack("<IIIIIIII", 1, 0, base, base, size, size, 5, 0x1000)
    (rootfs / "bin").mkdir(parents=True)
    executable = rootfs / "bin/probe"
    executable.write_bytes((header + load).ljust(offset, b"\0") + code)
    executable.chmod(0o755)


def smoke(cli, tmp):
    home = tmp / "home"
    home.mkdir()
    cwd = tmp / "working directory"
    cwd.mkdir()
    elsewhere = tmp / "elsewhere"
    elsewhere.mkdir()
    env_root = tmp / "env store"
    env = dict(os.environ, HOME=str(home))
    env.pop("PODISH_PREFIX", None)

    def invoke(*args, status=0, stdin=None, directory=cwd):
        result = subprocess.run(["dotnet", str(cli), *args], cwd=directory, env=env, input=stdin,
                                capture_output=True, timeout=40, check=False)
        assert result.returncode == status, (args, result.returncode, result.stdout, result.stderr)
        return result.stdout

    assert b"--hostname" in invoke("container", "run", "-h")
    assert b"--config" in invoke("android", "run", "-h")
    assert b"--output" in invoke("volume", "export", "-h")
    contract = Path(__file__).resolve().parents[2] / "spec/android/device-v1.json"
    profile = tmp / "device.json"
    profile.write_text(json.dumps(json.loads(contract.read_text())["defaults"]))
    device_args = ["--config", str(profile), "--image", "localhost/android:smoke", "--dry-run"]
    run_args = json.loads(invoke("android", "run", *device_args))
    assert run_args[0] == "run" and "--android-binder" in run_args
    assert json.loads(invoke("android-run", *device_args)) == run_args
    assert invoke("events") == b""
    assert not (home / ".podish").exists()
    invoke("run", "--typo", "example", status=125)

    rootfs = cwd / "rootfs"
    write_rootfs(rootfs)
    invoke("run", "--rootfs", "--rm", "-it", "rootfs", "/bin/probe", status=37)
    invoke("run", "--rootfs=rootfs", "--name", "test-rootfs", "--log-level=debug", "/bin/probe", status=37)
    assert list((home / ".podish/logs").glob("engine_*.log"))
    invoke("container", "start", "test-rootfs", directory=elsewhere, status=37)
    invoke("start", "test-rootfs", "--strace", "--", "/bin/probe", "--help", directory=elsewhere, status=37)
    containers = json.loads(invoke("ps", "-a", "--format=json", directory=elsewhere))
    assert [item["Name"] for item in containers] == ["test-rootfs"], containers
    assert not (cwd / ".fiberpod").exists()

    fixture = tmp / "root.tar"
    with tarfile.open(fixture, "w", format=tarfile.USTAR_FORMAT) as tar:
        tar.add(rootfs / "bin", arcname="bin")
    ref = "localhost/podish-cli-smoke:latest"
    env["PODISH_PREFIX"] = str(env_root)
    invoke("image", "import", str(fixture), ref)
    assert (env_root / "oci/images/localhost_podish-cli-smoke_latest/image.json").is_file()
    assert b"podish-cli-smoke" in invoke("images", directory=elsewhere)
    assert json.loads(invoke("container", "ls", "-a", "--format=json")) == []

    archive = invoke("image", "save", ref)
    with tarfile.open(fileobj=io.BytesIO(archive)) as tar:
        assert "oci-layout" in tar.getnames()
    invoke("--prefix", "flag store", "image", "load", stdin=archive)
    assert (cwd / "flag store/oci/images/localhost_podish-cli-smoke_latest/image.json").is_file()

    guest_args = ["--help", "--root", "guest-value", "--", "-XX:JitMode=guest", ""]
    invoke("--root=flag store", "container", "run", "--name=from-image",
           "-e", "FIRST=1", "--env=SECOND=2", ref, "--", "/bin/probe", *guest_args, status=37)
    rows = json.loads(invoke("container", "list", "-a", "--format=json", "--root", "flag store"))
    assert rows[0]["Spec"]["ExeArgs"] == guest_args, rows
    assert rows[0]["Spec"]["Env"][-2:] == ["FIRST=1", "SECOND=2"], rows
    assert json.loads(invoke("ps", "-a", "--format=json")) == []
    assert b"container-create" in invoke("--root", "flag store", "events", "--format=json")
    invoke("--root", "flag store", "container", "logs", "from-image")
    invoke("--root", "flag store", "container", "rename", "from-image", "renamed")
    exported = invoke("--root", "flag store", "container", "export", "renamed")
    with tarfile.open(fileobj=io.BytesIO(exported)) as tar:
        assert any(name.endswith("bin/probe") for name in tar.getnames())
    invoke("--root", "flag store", "container", "rm", "renamed")
    invoke("--root", "flag store", "rmi", ref)
    assert b"podish-cli-smoke" not in invoke("--root", "flag store", "image", "ls")
    assert b"podish-cli-smoke" in invoke("images")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(prefix="podish-cli-") as directory:
        smoke(Path(sys.argv[1]).resolve(), Path(directory))
    print("Podish CLI smoke passed")
