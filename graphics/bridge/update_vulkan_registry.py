"""Extract reviewed Vulkan 1.0–1.4 core and passthrough extension metadata.

Registry source: Vulkan-Headers/registry/vk.xml, Copyright 2015-2026
The Khronos Group Inc., SPDX-License-Identifier: Apache-2.0 OR MIT.

Manual registry update only; normal guest generation uses checked-in JSON
with Python's standard library, not vk.xml or a compiler.
"""
import hashlib
import json
import pathlib
import re
import sys
import xml.etree.ElementTree as ET

REVISION = "6802bb4733b63ed5efd3adb308a6c885ef180ea1"
SHA256 = "55ec60950cfb18c3575dcf5fd52741b2bb70eb1e466408f803a91049973ee6fb"


def vulkan(element):
    return "vulkan" in element.get("api", "vulkan").split(",")


BLACKLIST = frozenset("""
VK_EXT_metal_surface VK_KHR_surface VK_KHR_swapchain VK_KHR_display
VK_KHR_get_surface_capabilities2 VK_KHR_surface_maintenance1 VK_EXT_surface_maintenance1
VK_EXT_swapchain_colorspace VK_KHR_surface_protected_capabilities VK_KHR_swapchain_maintenance1
VK_EXT_swapchain_maintenance1 VK_EXT_hdr_metadata VK_KHR_swapchain_mutable_format
VK_EXT_external_memory_host VK_EXT_external_memory_metal VK_KHR_external_memory_fd
VK_KHR_external_semaphore_fd VK_KHR_external_fence_fd VK_KHR_external_memory
VK_KHR_external_semaphore VK_KHR_external_fence VK_EXT_debug_utils VK_EXT_debug_report
VK_EXT_debug_marker VK_EXT_device_memory_report VK_EXT_map_memory_placed
VK_KHR_calibrated_timestamps VK_EXT_calibrated_timestamps VK_EXT_host_image_copy
VK_KHR_global_priority VK_EXT_global_priority VK_EXT_global_priority_query
""".split())

# Explicitly reviewed additional extensions; promotion alone does not override
# the platform/foreign-handle exclusion. Runtime support is a separate gate.
ADDITIONAL = frozenset("""
VK_KHR_pipeline_library VK_KHR_maintenance7 VK_KHR_maintenance8 VK_KHR_maintenance9
VK_KHR_maintenance10 VK_KHR_unified_image_layouts VK_KHR_workgroup_memory_explicit_layout
VK_KHR_shader_fma VK_KHR_shader_maximal_reconvergence VK_KHR_shader_non_semantic_info
VK_KHR_shader_relaxed_extended_instruction VK_KHR_shader_subgroup_uniform_control_flow
VK_KHR_shader_untyped_pointers VK_KHR_robustness2
VK_EXT_attachment_feedback_loop_dynamic_state VK_EXT_attachment_feedback_loop_layout
VK_EXT_blend_operation_advanced VK_EXT_conditional_rendering VK_EXT_custom_resolve
VK_EXT_depth_clip_control VK_EXT_depth_clip_enable VK_EXT_color_write_enable
VK_EXT_provoking_vertex VK_EXT_custom_border_color VK_EXT_extended_dynamic_state3
VK_EXT_image_2d_view_of_3d VK_EXT_memory_budget VK_EXT_multi_draw
VK_EXT_mutable_descriptor_type VK_EXT_nested_command_buffer VK_EXT_post_depth_coverage
VK_EXT_primitive_restart_index VK_EXT_primitive_topology_list_restart VK_EXT_robustness2
VK_EXT_sample_locations VK_EXT_shader_atomic_float VK_EXT_shader_replicated_composites
VK_EXT_shader_stencil_export VK_EXT_transform_feedback VK_EXT_vertex_attribute_robustness
""".split())


def dependency_possible(expression, allowed):
    """Evaluate registry AND/OR requirements against the maximum policy set."""
    if not expression:
        return True
    tokens = iter(re.findall(r"[A-Za-z0-9_]+(?:::[A-Za-z0-9_]+)?|[+,()]", expression))
    token = next(tokens, None)

    def consume():
        nonlocal token
        previous = token
        token = next(tokens, None)
        return previous

    def atom():
        if token == "(":
            consume()
            value = either()
            assert consume() == ")"
            return value
        name = consume()
        assert name is not None and name not in "+,)"
        return name.startswith("VK_VERSION_") or name in allowed or "::" in name

    def both():
        value = atom()
        while token == "+":
            consume()
            value &= atom()
        return value

    def either():
        value = both()
        while token == ",":
            consume()
            value |= both()
        return value

    result = either()
    assert token is None
    return result


def member_record(member):
    declaration = (member.text or "") + "".join(("".join(c.itertext()) if c.tag != "comment" else "") + (c.tail or "") for c in member)
    declaration = declaration.strip()
    name = member.findtext("name")
    return {"name": name, "type": member.findtext("type"), "declaration": declaration,
            "values": member.get("values"), "len": member.get("len"),
            "altlen": member.get("altlen"), "array": re.findall(r"\[([^]]+)\]", declaration),
            "pointer": declaration[:declaration.rfind(name)].count("*"),
            "const": bool(re.search(r"\bconst\b", declaration[:declaration.rfind(name)])),
            "bitwidth": int(m.group(1)) if (m := re.search(r":\s*(\d+)", declaration)) else None,
            "optional": member.get("optional"), "selector": member.get("selector"),
            "selection": member.get("selection"), "externsync": member.get("externsync")}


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
    all_extensions = {e.get("name"): e for e in root.findall("extensions/extension")}
    blacklist = BLACKLIST | {n for n in all_extensions if n.startswith(("VK_KHR_video_", "VK_EXT_global_priority"))}
    whitelist = (set(promoted) | ADDITIONAL) - blacklist
    whitelist &= extensions.keys()
    whitelist.add("VK_ANDROID_native_buffer")
    extension_records = {}
    for name in sorted(whitelist):
        ext = all_extensions[name]
        reqs = [r for r in ext.findall("require") if vulkan(r) and dependency_possible(r.get("depends", ""), whitelist)]
        cmd = {c.get("name") for r in reqs for c in r.findall("command") if vulkan(c)}
        typ = {t.get("name") for r in reqs for t in r.findall("type") if vulkan(t)}
        names.update(cmd)
        types.update(typ)
        version = next(int(e.get("value")) for r in reqs for e in r.findall("enum")
                       if e.get("name").endswith("_SPEC_VERSION") and e.get("value"))
        extension_records[name] = {
            "specVersion": version, "type": ext.get("type"), "depends": ext.get("depends", ""),
            "promotedto": ext.get("promotedto"), "commands": sorted(cmd), "types": sorted(typ),
            "requirements": [{"depends": r.get("depends", ""), "commands": sorted(c.get("name") for c in r.findall("command")),
                              "types": sorted(t.get("name") for t in r.findall("type"))} for r in reqs],
            "private": name == "VK_ANDROID_native_buffer"}
    registry_commands = {}
    parameters = {}
    for cmd in root.findall("commands/command"):
        if not vulkan(cmd):
            continue
        if cmd.get("alias"):
            registry_commands[cmd.get("name")] = cmd.get("alias")
        else:
            name = cmd.findtext("proto/name")
            params = [p for p in cmd.findall("param") if vulkan(p)]
            parameters[name] = [member_record(p) for p in params]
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
    # Include transitive type dependencies, aliases, unions, and handles.
    definitions = {t.get("name") or t.findtext("name") or t.findtext("proto/name"): t
                   for t in root.findall("types/type") if vulkan(t)}
    for name in names:
        canonical = aliases.get(name, name)
        types.add(commands[name][0])
        types.update(p["type"] for p in parameters[canonical])
    pending = list(types)
    while pending:
        name = pending.pop()
        t = definitions.get(name)
        if t is None:
            continue
        deps = [t.get("alias"), t.findtext("type")]
        deps.extend(m.findtext("type") for m in t.findall("member") if vulkan(m))
        for dep in deps:
            if dep and dep not in types:
                types.add(dep)
                pending.append(dep)
    structures, type_records = {}, {}
    for name in sorted(types):
        t = definitions.get(name)
        if t is None:
            continue
        category = t.get("category")
        record = {"category": category, "alias": t.get("alias"), "base": t.findtext("type"),
                  "bitwidth": next((int(e.get("bitwidth")) for e in root.findall("enums") if e.get("name") == name and e.get("bitwidth")), None),
                  "declaration": "".join(t.itertext()).strip()}
        if category == "handle":
            handle = t
            while handle.get("alias"):
                handle = definitions[handle.get("alias")]
            record["dispatchable"] = handle.findtext("type") == "VK_DEFINE_HANDLE"
            record["parent"] = handle.get("parent")
        type_records[name] = record
        if category not in ("struct", "union"):
            continue
        if t.get("alias"):
            structures[name] = {"alias": t.get("alias"), "category": category}
            continue
        structures[name] = {"category": category, "extends": t.get("structextends", "").split(",") if t.get("structextends") else [],
                            "structextends": t.get("structextends", "").split(",") if t.get("structextends") else [],
                            "returnedonly": t.get("returnedonly") == "true",
                            "members": [member_record(m) for m in t.findall("member") if vulkan(m)]}
    enum_values, constants = {}, {}
    def add_enum(e, group=None, number=None):
        if not vulkan(e):
            return
        group = e.get("extends", group)
        name = e.get("name")
        if e.get("alias"):
            value = {"alias": e.get("alias")}
        elif e.get("bitpos"):
            value = 1 << int(e.get("bitpos"))
        elif e.get("offset"):
            value = 1000000000 + (int(e.get("extnumber", number)) - 1) * 1000 + int(e.get("offset"))
            if e.get("dir") == "-":
                value = -value
        elif e.get("value") is not None:
            raw = e.get("value")
            try:
                value = int(raw, 0)
            except ValueError:
                if (m := re.fullmatch(r"\(~(\d+)U(LL)?\)", raw)):
                    value = ((1 << (64 if m.group(2) else 32)) - 1) ^ int(m.group(1))
                elif re.fullmatch(r"\d+\.\d+[fF]", raw):
                    value = float(raw[:-1])
                else:
                    value = raw
        else:
            return
        if group and group != "API Constants":
            enum_values.setdefault(group, {})[name] = value
        else:
            constants[name] = value
    for group in root.findall("enums"):
        if group.get("name") == "API Constants" or group.get("name") in types:
            for e in group.findall("enum"):
                add_enum(e, group.get("name"))
    for feature in root.findall("feature"):
        if vulkan(feature) and feature.get("number") in versions:
            for req in feature.findall("require"):
                if vulkan(req):
                    for e in req.findall("enum"):
                        add_enum(e)
    for name in set(extension_records) | set(promoted):
        ext = all_extensions[name]
        for req in ext.findall("require"):
            if vulkan(req):
                for e in req.findall("enum"):
                    add_enum(e, number=ext.get("number"))
    all_enum_sources = {}
    for group in root.findall("enums"):
        for e in group.findall("enum"):
            all_enum_sources[e.get("name")] = (e, group.get("name"), None)
    for ext in all_extensions.values():
        for req in ext.findall("require"):
            for e in req.findall("enum"):
                if any(e.get(a) is not None for a in ("value", "bitpos", "offset", "alias")):
                    all_enum_sources[e.get("name")] = (e, e.get("extends"), ext.get("number"))
    for table in [constants, *enum_values.values()]:
        missing = {v["alias"] for v in table.values() if isinstance(v, dict) and v["alias"] not in table}
        while missing:
            target = missing.pop()
            e, group, number = all_enum_sources[target]
            add_enum(e, group, number)
            if isinstance(table[target], dict) and table[target]["alias"] not in table:
                missing.add(table[target]["alias"])
    return {"revision": REVISION, "sha256": SHA256,
            "core": {k: {n: sorted(v) if isinstance(v, set) else v for n, v in value.items()} for k, value in versions.items()},
            "promoted": promoted, "commands": commands, "aliases": aliases,
            "structures": structures, "types": type_records,
            "parameters": {n: parameters[aliases.get(n, n)] for n in sorted(names)},
            "extensions": extension_records, "blacklist": sorted(blacklist),
            "enums": enum_values, "constants": constants}


if __name__ == "__main__":
    target = pathlib.Path(__file__).with_name("vulkan_registry.json")
    registry = extract(pathlib.Path(sys.argv[1]).read_bytes())
    # One deterministic line per command/structure makes registry upgrades diffable.
    sections = []
    for key, value in registry.items():
        if isinstance(value, dict):
            lines = [f"  {json.dumps(name)}: {json.dumps(entry, sort_keys=True, separators=(',', ':'))}"
                     for name, entry in sorted(value.items())]
            sections.append(json.dumps(key) + ": {\n" + ",\n".join(lines) + "\n}")
        else:
            sections.append(json.dumps(key) + ": " + json.dumps(value))
    target.write_text("{\n" + ",\n".join(sections) + "\n}\n")
