"""Extract reviewed Vulkan 1.0–1.4 commands and promoted aliases/structures.

Registry source: Vulkan-Headers/registry/vk.xml, Copyright 2015-2026
The Khronos Group Inc., SPDX-License-Identifier: Apache-2.0 OR MIT.

Manual registry update only; normal guest generation uses checked-in JSON
with Python's standard library, not vk.xml or a compiler.
"""
import hashlib
import json
import pathlib
import sys
import xml.etree.ElementTree as ET

REVISION = "6802bb4733b63ed5efd3adb308a6c885ef180ea1"
SHA256 = "55ec60950cfb18c3575dcf5fd52741b2bb70eb1e466408f803a91049973ee6fb"


def vulkan(element):
    return "vulkan" in element.get("api", "vulkan").split(",")


def extract(data):
    if hashlib.sha256(data).hexdigest() != SHA256:
        raise ValueError("vk.xml does not match reviewed Vulkan-Headers revision " + REVISION)
    root = ET.fromstring(data)
    versions = {}
    promoted = {}
    types = set()
    names = set()
    for feature in root.findall("feature"):
        number = feature.get("number")
        if not vulkan(feature) or number not in ("1.0", "1.1", "1.2", "1.3", "1.4"):
            continue
        version = versions.setdefault(number, {"commands": set(), "types": set(), "featureRequirements": []})
        for req in feature.findall("require"):
            if not vulkan(req):
                continue
            version["commands"].update(c.get("name") for c in req.findall("command"))
            version["types"].update(t.get("name") for t in req.findall("type"))
            required = [dict(c.attrib) for c in req.findall("feature") if vulkan(c)]
            if required:
                version["featureRequirements"].append({"depends": req.get("depends", ""),
                    "source": feature.get("name"), "features": required})
    for version in versions.values():
        names.update(version["commands"])
        types.update(version["types"])
    assert len(versions["1.0"]["commands"]) == 137
    extensions = {e.get("name"): e for e in root.findall("extensions/extension")
                  if "vulkan" in e.get("supported", "").split(",")}
    for name, extension in extensions.items():
        if not name.startswith(("VK_KHR_", "VK_EXT_")):
            continue
        target = extension.get("promotedto", "")
        path = [target]
        while target in extensions and target:
            target = extensions[target].get("promotedto", "")
            if target in path:
                raise ValueError("cyclic extension promotion")
            path.append(target)
        if target not in ("VK_VERSION_1_1", "VK_VERSION_1_2", "VK_VERSION_1_3", "VK_VERSION_1_4"):
            continue
        cmd, typ = set(), set()
        for req in extension.findall("require"):
            if not vulkan(req):
                continue
            cmd.update(c.get("name") for c in req.findall("command"))
            typ.update(t.get("name") for t in req.findall("type"))
        names.update(cmd)
        types.update(typ)
        promoted[extension.get("name")] = {
            "version": target.removeprefix("VK_VERSION_").replace("_", "."),
            "type": extension.get("type"), "commands": sorted(cmd), "types": sorted(typ),
            "promotionPath": path, "depends": extension.get("depends", ""),
            "featureRequirements": [{"depends": req.get("depends", ""),
                "features": [dict(c.attrib) for c in req.findall("feature") if vulkan(c)]}
                for req in extension.findall("require") if vulkan(req) and req.findall("feature")]
        }
    registry_commands = {}
    for cmd in root.findall("commands/command"):
        if not vulkan(cmd):
            continue
        if cmd.get("alias"):
            registry_commands[cmd.get("name")] = cmd.get("alias")
        else:
            name = cmd.findtext("proto/name")
            params = [p for p in cmd.findall("param") if vulkan(p)]
            registry_commands[name] = [cmd.findtext("proto/type"),
                                       [["".join(p.itertext()), p.findtext("type")] for p in params]]
    commands, aliases = {}, {}
    for name in sorted(names):
        canonical = name
        while isinstance(registry_commands[canonical], str):
            canonical = registry_commands[canonical]
        commands[name] = registry_commands[canonical]
        if canonical != name:
            aliases[name] = canonical
    structures = {}
    # Record feature/property nodes (including promoted aliases) and all
    # core/promoted extension structures for reviewed pNext/marshalling.
    for struct in root.findall("types/type"):
        name = struct.get("name")
        if name not in types or struct.get("category") != "struct" or not vulkan(struct):
            continue
        if struct.get("alias"):
            structures[name] = {"alias": struct.get("alias")}
            continue
        members = []
        for member in struct.findall("member"):
            if not vulkan(member):
                continue
            members.append({"name": member.findtext("name"), "type": member.findtext("type"),
                            "declaration": "".join(member.itertext()), **({"values": member.get("values")} if member.get("values") else {}),
                            **({"len": member.get("len")} if member.get("len") else {})})
        structures[name] = {"extends": struct.get("structextends", "").split(",") if struct.get("structextends") else [],
                            "members": members}
    return {"revision": REVISION, "sha256": SHA256,
            "core": {k: {n: sorted(v) if isinstance(v, set) else v for n, v in value.items()} for k, value in versions.items()},
            "promoted": promoted, "commands": commands, "aliases": aliases,
            "structures": structures}


if __name__ == "__main__":
    target = pathlib.Path(__file__).with_name("vulkan_registry.json")
    registry = extract(pathlib.Path(sys.argv[1]).read_bytes())
    # One deterministic line per command/structure makes registry upgrades diffable.
    sections = []
    for key, value in registry.items():
        if isinstance(value, dict):
            lines = [f"  {json.dumps(name)}: {json.dumps(entry, separators=(',', ':'))}"
                     for name, entry in sorted(value.items())]
            sections.append(json.dumps(key) + ": {\n" + ",\n".join(lines) + "\n}")
        else:
            sections.append(json.dumps(key) + ": " + json.dumps(value))
    target.write_text("{\n" + ",\n".join(sections) + "\n}\n")
