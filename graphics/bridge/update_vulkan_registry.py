"""Extract Vulkan core 1.0 + EnumerateInstanceVersion from the pinned registry.

Registry source: Vulkan-Headers/registry/vk.xml, Copyright 2015-2026
The Khronos Group Inc., SPDX-License-Identifier: Apache-2.0 OR MIT.

Run manually when reviewing a Vulkan-Headers update; normal builds consume
the checked-in JSON and need neither the source XML nor any compiler.
"""
import hashlib
import json
import pathlib
import sys
import xml.etree.ElementTree as ET

REVISION = "6802bb4733b63ed5efd3adb308a6c885ef180ea1"
SHA256 = "55ec60950cfb18c3575dcf5fd52741b2bb70eb1e466408f803a91049973ee6fb"


def extract(data):
    if hashlib.sha256(data).hexdigest() != SHA256:
        raise ValueError("vk.xml does not match reviewed Vulkan-Headers revision " + REVISION)
    root = ET.fromstring(data)
    names = {c.get("name") for feature in root.findall("feature")
             if feature.get("number") == "1.0" and "vulkan" in feature.get("api").split(",")
             for req in feature.findall("require")
             if "vulkan" in req.get("api", "vulkan").split(",")
             for c in req.findall("command")}
    assert len(names) == 137
    names.add("vkEnumerateInstanceVersion")
    commands = {}
    for cmd in root.findall("commands/command"):
        name = cmd.findtext("proto/name")
        if name not in names or "vulkan" not in cmd.get("api", "vulkan").split(","):
            continue
        params = [p for p in cmd.findall("param") if "vulkan" in p.get("api", "vulkan").split(",")]
        commands[name] = [cmd.findtext("proto/type"),
                          [["".join(p.itertext()), p.findtext("type")] for p in params]]
    assert set(commands) == names
    return {"revision": REVISION, "sha256": SHA256, "commands": commands}


if __name__ == "__main__":
    target = pathlib.Path(__file__).with_name("vulkan_registry.json")
    registry = extract(pathlib.Path(sys.argv[1]).read_bytes())
    lines = [f'  "{name}": {json.dumps(signature)}'
             for name, signature in sorted(registry["commands"].items())]
    target.write_text('{"revision": "' + REVISION + '", "sha256": "' + SHA256 +
                      '", "commands": {\n' + ",\n".join(lines) + "\n}}\n")
