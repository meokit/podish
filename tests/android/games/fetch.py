#!/usr/bin/env python3
"""Explicitly fetch a manifest-pinned public APK; never use arbitrary APK sites."""
import argparse
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory
from run import CATALOG, inspect_apk, digest

def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("--game",choices=[g["id"] for g in CATALOG["games"]],required=True)
    p.add_argument("--cache",type=Path,required=True)
    p.add_argument("--build-tools",type=Path,required=True)
    a=p.parse_args()
    game=next(g for g in CATALOG["games"] if g["id"]==a.game)
    if not all(game.get(k) for k in ("download","asset","sha256","signer_sha256")):
        p.error("Game does not have a reviewed pinned APK source")
    cache=a.cache.resolve()
    from run import REPO
    if cache.is_relative_to(REPO):
        p.error("Cache must be outside repository")
    cache.mkdir(parents=True,exist_ok=True)
    target=cache/game["asset"]
    with TemporaryDirectory(prefix="apk-fetch-",dir=cache) as tmp:
        out=Path(tmp)
        if target.exists():
            inspect_apk(target,game,a.build_tools.resolve(),out)
        else:
            apk=out/game["asset"]
            subprocess.run(["curl","--fail","--location","--silent","--show-error",
                            "--proto","=https","--proto-redir","=https","--max-time","300",
                            "--retry","1","--output",str(apk),game["download"]],check=True,timeout=620)
            inspect_apk(apk,game,a.build_tools.resolve(),out)
            # Exclusive create rather than overwrite an existing cache artifact.
            with target.open("xb") as dest, apk.open("rb") as src:
                import shutil
                shutil.copyfileobj(src,dest)
        print(f"{digest(target)}  {target}")

if __name__=="__main__":
    main()
