#!/usr/bin/env python3
"""Apply the repository's committed redroid input-preservation rc patch to
an immutable prepared Browser image, using the actual indexed file bytes.
No kernel/device permission change, no synthetic replacement device.
"""
import argparse
import hashlib
import io
import json
from pathlib import Path
import subprocess
import sys
import tarfile

REPO=Path(__file__).resolve().parents[2]
TARGET="/vendor/etc/init/redroid.common.rc"
PATCH=REPO/"android/patches/vendor/redroid/0007-preserve-podish-input-devices.patch"


def sha(data):
    return hashlib.sha256(data).hexdigest()


def read_indexed_rc(image):
    base=image.parent
    manifest=json.loads(image.read_text())
    match=None
    for layer in manifest["Layers"]:
        # Prepared images legitimately link immutable OCI blobs from
        # their source stores. Require relative metadata paths and follow
        # only those explicit trusted fixture references, as the normal
        # streamed image loader does.
        index_path,blob_path=Path(layer["IndexPath"]),Path(layer["BlobPath"])
        if any(p.is_absolute() or ".." in p.parts for p in (index_path,blob_path)):
            raise ValueError("Expected relative prepared image paths")
        index,blob=base/index_path,base/blob_path
        for entry in json.loads(index.read_text()):
            if entry["Path"]==TARGET:
                match=(entry,blob,layer["Digest"])
    if match is None:
        raise ValueError("Actual redroid init file not present in supplied image")
    entry,blob,layer_digest=match
    if entry["Type"]!=32768 or entry["InlineData"] is not None or not 0<entry["Size"]<65536:
        raise ValueError("Unexpected indexed redroid init metadata")
    if entry["BlobDigest"]!=layer_digest:
        raise ValueError("Mismatched indexed blob metadata")
    with blob.open("rb") as f:
        f.seek(entry["DataOffset"])
        data=f.read(entry["Size"])
    if len(data)!=entry["Size"]:
        raise ValueError("Truncated indexed redroid init file")
    return data,entry,layer_digest


def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("--base-image",type=lambda s:Path(s).resolve(),required=True)
    p.add_argument("--out",type=lambda s:Path(s).resolve(),required=True)
    a=p.parse_args()
    if a.out.is_relative_to(REPO) or a.out.is_relative_to(a.base_image.parent):
        p.error("Use a new separate external artifact directory")
    a.out.mkdir(parents=True)
    original,entry,blob=read_indexed_rc(a.base_image)
    target=a.out/"redroid.common.rc"
    target.write_bytes(original)
    # Apply the exact versioned source patch using the standard patch tool.
    cmd=["patch","--batch","--forward","-p1","-i",str(PATCH)]
    dry=subprocess.run([*cmd,"--dry-run"],cwd=a.out,text=True,capture_output=True)
    if dry.returncode==0:
        subprocess.run(cmd,cwd=a.out,check=True,timeout=10)
        status="applied"
    else:
        reverse=subprocess.run(["patch","--batch","-R","-p1","-i",str(PATCH),"--dry-run"],
                               cwd=a.out,capture_output=True,timeout=10)
        if reverse.returncode:
            raise ValueError("Indexed init file does not match the committed input patch")
        status="already_applied"
    patched=target.read_bytes()
    if b"rm -rf /dev/input" in patched or b"mkdir /dev/input" not in patched:
        raise ValueError("Unexpected input-preservation result")
    archive=a.out/"input-preservation.tar"
    with tarfile.open(archive,"w",format=tarfile.USTAR_FORMAT) as tar:
        info=tarfile.TarInfo(TARGET.lstrip("/"))
        info.size=len(patched);info.mode=entry["Mode"];info.uid=entry["Uid"];info.gid=entry["Gid"];info.mtime=0
        tar.addfile(info,io.BytesIO(patched))
    image=a.out/"image"
    subprocess.run([sys.executable,str(REPO/"android/append-framework-overlay.py"),str(a.base_image),str(archive),str(image)],check=True,timeout=120)
    report={"status":status,"base_image":str(a.base_image),"base_image_sha256":sha(a.base_image.read_bytes()),
            "source_blob_digest":blob,"path":TARGET,"before_sha256":sha(original),
            "after_sha256":sha(patched),"source_patch":str(PATCH.relative_to(REPO)),
            "source_patch_sha256":sha(PATCH.read_bytes()),"prepared_image":str(image/"image.json"),
            "prepared_image_sha256":sha((image/"image.json").read_bytes())}
    (a.out/"manifest.json").write_text(json.dumps(report,indent=2)+"\n")
    print(json.dumps(report,indent=2))


if __name__=="__main__":
    main()
