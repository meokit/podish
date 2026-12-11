"""Structural checks independent of an assembler or linker."""
import hashlib
import json
import pathlib
import subprocess
import sys
import re
import struct
import tempfile
import unittest
from unittest.mock import patch

from abi import VULKAN_FULL, VULKAN_ANDROID, VULKAN_FULL_HAL, VULKAN_HAL_SONAME, VULKAN_REGISTRY, vulkan_entry, vulkan_argument_locations, vulkan_frame_words
from generate import PAGE, SONAME, elf, thunks, write_if_changed, emit_vulkan_arguments
from elf import Code
from abi import VULKAN_INVENTORY


class GeneratedElfTests(unittest.TestCase):
    def test_registry_signatures(self):
        self.assertGreater(len(VULKAN_REGISTRY), 234)
        self.assertEqual(len(VULKAN_ANDROID), 4)
        self.assertEqual(VULKAN_FULL_HAL, VULKAN_FULL + VULKAN_ANDROID)
        self.assertEqual(vulkan_argument_locations("vkAcquireImageANDROID"), [("x", i) for i in range(5)])
        self.assertEqual(vulkan_argument_locations("vkGetSwapchainGrallocUsage2ANDROID"), [("x", i) for i in range(6)])
        self.assertIn(b"vkAcquireImageANDROID\0", thunks(hal=True))
        self.assertNotIn(b"vkAcquireImageANDROID\0", thunks()[0])
        self.assertTrue(({e[0] for e in VULKAN_FULL} | {"vkGetInstanceProcAddr", "vkGetDeviceProcAddr"}).issubset(VULKAN_REGISTRY))
        self.assertEqual(VULKAN_REGISTRY["vkWaitForFences"][1][-1], ["uint64_t timeout", "uint64_t"])
        self.assertEqual(len(VULKAN_REGISTRY["vkCmdWaitEvents"][1]), 11)
        self.assertEqual(vulkan_argument_locations("vkCmdSetLineWidth"), [("x", 0), ("s", 0)])
        self.assertEqual(vulkan_argument_locations("vkCmdSetDepthBias"), [("x", 0), ("s", 0), ("s", 1), ("s", 2)])
        self.assertEqual(vulkan_argument_locations("vkCmdSetBlendConstants"), [("x", 0), ("x", 1)])
        self.assertEqual(vulkan_frame_words(vulkan_entry(("vkCmdWaitEvents", 1001, "borrow", "device"))[2]), 14)

    def test_promoted_inventory(self):
        self.assertEqual({k: len(v["commands"]) for k, v in VULKAN_INVENTORY["core"].items()},
                         {"1.0": 137, "1.1": 28, "1.2": 13, "1.3": 37, "1.4": 19})
        self.assertEqual(len(VULKAN_INVENTORY["aliases"]), 97)
        self.assertEqual(len(VULKAN_INVENTORY["promoted"]), 92)
        self.assertEqual(VULKAN_INVENTORY["promoted"]["VK_EXT_line_rasterization"]["promotionPath"],
                         ["VK_KHR_line_rasterization", "VK_VERSION_1_4"])
        self.assertTrue(any(f["name"] == "fullDrawIndexUint32"
                            for req in VULKAN_INVENTORY["core"]["1.4"]["featureRequirements"]
                            for f in req["features"]))
        entries = {e[0]: e for e in VULKAN_FULL}
        for name, canonical in VULKAN_INVENTORY["aliases"].items():
            if name not in entries or canonical not in entries:
                continue  # Registry includes excluded extensions for ABI audit.
            self.assertNotEqual(entries[canonical][1], entries[name][1])
            self.assertEqual(vulkan_argument_locations(name), vulkan_argument_locations(canonical))
            self.assertEqual(entries[name][-1], entries[canonical][-1])
        # Representative frozen wire identities, including HAL-only commands.
        for name, op in {"vkCreateInstance": 1, "vkWaitForFences": 70,
                         "vkGetPhysicalDeviceFeatures2KHR": 141, "vkQueueSubmit2KHR": 167,
                         "vkGetPhysicalDeviceExternalSemaphorePropertiesKHR": 187}.items():
            self.assertEqual(entries[name][1], op)
        self.assertEqual([e[1] for e in VULKAN_ANDROID], [137, 138, 139, 140])

    def test_mixed_fp_and_long_frames(self):
        code = Code()
        self.assertEqual(emit_vulkan_arguments(code, "vkCmdSetDepthBias"), (64, 80))
        words = struct.unpack("<10I", code.finish())
        self.assertEqual(words[:8], (0xD10143FF, 0xF90007E0, 0x1E26000A, 0xF9000BEA,
                                      0x1E26002A, 0xF9000FEA, 0x1E26004A, 0xF90013EA))
        code = Code()
        self.assertEqual(emit_vulkan_arguments(code, "vkCmdWaitEvents"), (112, 128))
        words = struct.unpack("<16I", code.finish())
        self.assertEqual(words[0], 0xD10203FF)
        self.assertEqual(words[7:9], (0xF90023E6, 0xF90027E7))
        self.assertEqual(words[9:15], (0xF94043EA, 0xF9002BEA, 0xF94047EA, 0xF9002FEA, 0xF9404BEA, 0xF90033EA))
        self.assertEqual(words[15], 0xF90037FF)

    def test_determinism_and_rebuild(self):
        first = elf(SONAME, *thunks())
        self.assertEqual(first, elf(SONAME, *thunks()))
        with tempfile.TemporaryDirectory() as directory:
            path = pathlib.Path(directory) / SONAME
            write_if_changed(path, first)
            stamp = path.stat().st_mtime_ns
            write_if_changed(path, first)
            self.assertEqual(stamp, path.stat().st_mtime_ns)

    def test_extended_argument_frame(self):
        code, symbols = thunks()
        offsets = {name: offset for name, offset, _ in symbols}
        for name, _, argc, *_ in VULKAN_FULL:
            if not 6 < argc <= 10:
                continue
            at = offsets[name]
            words = struct.unpack_from("<" + "I" * 13, code, at)
            self.assertEqual(words[0], 0xD101C3FF)  # 112-byte stack frame
            self.assertEqual(words[7], 0xF90023E6)  # x6 -> wire word 8
            if argc == 10:
                self.assertEqual(words[8], 0xF90027E7)  # x7 -> word 9
                self.assertEqual(words[9], 0xF9403BEA)  # caller stack arg 9
                self.assertEqual(words[10], 0xF9002BEA)
                self.assertEqual(words[11], 0xF9403FEA)  # caller stack arg 10
                self.assertEqual(words[12], 0xF9002FEA)
            elif argc == 8:
                self.assertEqual(words[8:11], (0xF90027E7, 0xF9002BFF, 0xF9002FFF))
            elif argc == 7:
                self.assertEqual(words[8:11], (0xF90027FF, 0xF9002BFF, 0xF9002FFF))

    def test_hal_data_symbol_and_relative_relocations(self):
        image = thunks(hal=True)
        self.assertEqual(image, thunks(hal=True))
        _, machine, _, _, phoff, _, _, _, phsize, phnum, *_ = struct.unpack_from("<HHIQQQIHHHHHH", image, 16)
        self.assertEqual(machine, 183)
        ph = [struct.unpack_from("<IIQQQQQQ", image, phoff + i * phsize) for i in range(phnum)]
        rx, rw = [p for p in ph if p[0] == 1]
        self.assertEqual((rx[1], rw[1]), (5, 6))
        dynamic = next(p for p in ph if p[0] == 2)
        tags = dict(struct.iter_unpack("<qQ", image[dynamic[2]:dynamic[2]+dynamic[5]]))
        self.assertEqual(set(tags), {0, 4, 5, 6, 7, 8, 9, 10, 11, 14})
        strings = image[tags[5]:tags[5]+tags[10]]
        self.assertEqual(strings[tags[14]:].split(b"\0",1)[0], VULKAN_HAL_SONAME.encode())
        self.assertEqual(struct.unpack_from("<II", image, tags[4]), (1, 2))  # HMI only
        name, info, _, section, address, size = struct.unpack_from("<IBBHQQ", image, tags[6]+24)
        self.assertEqual(strings[name:].split(b"\0",1)[0], b"HMI")
        self.assertEqual((info, address, size), (0x11, rw[3], 248))
        self.assertGreater(section, 1)
        self.assertEqual(struct.unpack_from("<IHH", image, address), (0x48574d54, 1, 0x100))
        self.assertEqual((tags[8], tags[9]), (120, 24))
        relas = list(struct.iter_unpack("<QQq", image[tags[7]:tags[7]+tags[8]]))
        self.assertEqual([offset-address for offset, _, _ in relas], [8, 16, 24, 32, 248])
        for offset, typ, addend in relas:
            self.assertEqual(typ, 1027)  # symbol zero, R_AARCH64_RELATIVE
            self.assertLess(offset+7, rw[3]+rw[5])
            self.assertTrue(rx[3] <= addend < rx[3]+rx[5] or rw[3] <= addend < rw[3]+rw[5])
        self.assertEqual(image[relas[0][2]:].split(b"\0",1)[0], b"vulkan")
        self.assertEqual(relas[3][2], address + 248)

    def test_shader_fixture_headers(self):
        root = pathlib.Path(__file__).resolve().parents[2]
        fixtures = []
        for filename in ("triangle-spirv.h", "validation-spirv.h", "compute-spirv.h", "depth-spirv.h"):
            fixture = (root / "tests/vulkan/shaders" / filename).read_text()
            for body in re.findall(r"\[\] = \{(.*?)\};", fixture, re.S):
                words = [int(word, 16) for word in re.findall(r"0x[0-9a-fA-F]+", body)]
                self.assertEqual(words[:2], [0x07230203, 0x00010000])
                self.assertLessEqual(len(words) * 4, 64 * 1024)
                fixtures.append(tuple(words))
        self.assertEqual(len(fixtures), 19)
        self.assertEqual(len(set(fixtures)), 19)

    def test_loader_contract(self):
        image = elf(SONAME, *thunks())
        self.assertEqual(image[:7], b"\x7fELF\x02\x01\x01")
        _, machine, version, entry, phoff, shoff, _, ehsize, phsize, phnum, shsize, shnum, shstr = (
            struct.unpack_from("<HHIQQQIHHHHHH", image, 16))
        self.assertEqual((machine, version, entry, ehsize, phsize, shsize), (183, 1, 0, 64, 56, 64))
        ph = [struct.unpack_from("<IIQQQQQQ", image, phoff + i * phsize) for i in range(phnum)]
        loads = [p for p in ph if p[0] == 1]
        self.assertEqual([p[1] for p in loads], [5, 6])
        for _, _, offset, va, _, filesz, memsz, alignment in loads:
            self.assertEqual(alignment, PAGE)
            self.assertEqual(offset % PAGE, va % PAGE)
            self.assertEqual(filesz, memsz)
            self.assertLessEqual(offset + filesz, len(image))
        self.assertLessEqual(loads[0][2] + loads[0][5], loads[1][2])
        dynamic = next(p for p in ph if p[0] == 2)
        tags = dict(struct.iter_unpack("<qQ", image[dynamic[2]:dynamic[2] + dynamic[5]]))
        self.assertEqual(set(tags), {0, 4, 5, 6, 10, 11, 14})  # no DT_NEEDED or relocations
        strings = image[tags[5]:tags[5] + tags[10]]
        def string(offset):
            return strings[offset:].split(b"\0", 1)[0].decode()
        self.assertEqual(string(tags[14]), SONAME)
        expected = [name for name, *_ in VULKAN_FULL] + ["vkGetInstanceProcAddr", "vkGetDeviceProcAddr"]
        buckets, chains = struct.unpack_from("<II", image, tags[4])
        self.assertEqual((buckets, chains), (1, len(expected) + 1))
        table = struct.unpack_from("<" + "I" * (buckets + chains), image, tags[4] + 8)
        index = table[0]
        for name in expected:
            st_name, info, visibility, section, address, size = struct.unpack_from(
                "<IBBHQQ", image, tags[6] + index * tags[11])
            self.assertEqual((string(st_name), info, visibility, section), (name, 0x12, 0, 1))
            self.assertEqual(address % 4, 0)
            self.assertGreater(size, 0)
            self.assertLessEqual(address + size, loads[0][2] + loads[0][5])
            index = table[buckets + index]
        self.assertEqual(index, 0)
        self.assertEqual(shoff + shsize * shnum, len(image))
        self.assertLess(shstr, shnum)



class PassthroughTests(unittest.TestCase):
    def test_full_inventory_policy(self):
        from abi import VULKAN_FULL, VULKAN_FULL_HAL
        from vulkan_codegen import MANUAL_OVERRIDE_COMMANDS, REGISTRY
        names = {n for n, *_ in VULKAN_FULL}
        core = {n for version in REGISTRY["core"].values() for n in version["commands"]}
        self.assertTrue(core - {"vkGetInstanceProcAddr", "vkGetDeviceProcAddr"} <= names)
        self.assertEqual(len(names), len(VULKAN_FULL))
        self.assertEqual(len({op for _, op, *_ in VULKAN_FULL_HAL}), len(VULKAN_FULL_HAL))
        self.assertTrue(set(REGISTRY["blacklist"]).isdisjoint(REGISTRY["extensions"]))
        self.assertFalse(any("Surface" in n or "Swapchain" in n or "Present" in n for n in names))
        self.assertNotIn("vkCmdSetDescriptorBufferOffsets2EXT", names)
        self.assertGreater(sum(REGISTRY["aliases"].get(n, n) not in MANUAL_OVERRIDE_COMMANDS
                               for n, *_ in VULKAN_FULL_HAL), 300)
        for n, *_ in VULKAN_ANDROID:
            self.assertNotIn(n, names)

    def test_binary_search_table(self):
        from abi import VULKAN_FULL
        from generate import resolver_rows
        code, symbols = thunks()
        entries = VULKAN_FULL
        expected = resolver_rows(entries)
        offsets = {n: (o, size) for n, o, size in symbols}
        # Decode ADR at resolver +4: table base is PC-relative.
        at, size = offsets["vkGetInstanceProcAddr"]
        self.assertLess(size, 256)
        word, = struct.unpack_from("<I", code, at + 4)
        delta = ((word >> 5) & 0x7ffff) << 2 | ((word >> 29) & 3)
        if delta & (1 << 20):
            delta -= 1 << 21
        base = at + 4 + delta
        rows = []
        for i in range(len(expected)):
            string, function, op, flags = struct.unpack_from("<iiII", code, base + 16 * i)
            n = code[base + string:].split(b"\0", 1)[0].decode()
            self.assertEqual(base + function, offsets[n][0])
            rows.append((n, op, flags))
        self.assertEqual(rows, expected)
        # Check every key and near misses against the actual emitted table,
        # including unsigned byte ordering and logarithmic iteration count.
        def search(key):
            low, high, steps = 0, len(rows), 0
            while low < high:
                steps += 1
                mid = (low + high) // 2
                if key < rows[mid][0]:
                    high = mid
                elif key > rows[mid][0]:
                    low = mid + 1
                else:
                    return rows[mid], steps
            return None, steps
        for row in rows:
            found, steps = search(row[0])
            self.assertEqual(found, row)
            self.assertLessEqual(steps, len(rows).bit_length())
            if row[1] and not row[2] & 1:
                self.assertTrue(row[2] & 4)
        for name in ("", "vk", "zzzz", "vkCreateInstanceX", "vkNotAVulkanCommand"):
            self.assertIsNone(search(name)[0])

    def test_more_than_twelve_arguments(self):
        locations = [("x", i) for i in range(8)] + [("s", 0), ("d", 1)] + [("stack", i * 8) for i in range(5)]
        code = Code()
        with patch("generate.vulkan_argument_locations", return_value=locations):
            self.assertEqual(emit_vulkan_arguments(code, "synthetic"), (144, 160))
        words = list(struct.iter_unpack("<I", code.finish()))
        words = [w[0] for w in words]
        self.assertEqual(words[0], 0xD10283FF)
        self.assertIn(0x1E26000A, words)
        self.assertIn(0x9E66002A, words)
        self.assertIn(0xF94063EA, words)  # last spilled argument at sp+192
        self.assertEqual(words[-1], 0xF90047FF)  # padding after argument 15

    def test_layout_and_generated_host_determinism(self):
        from vulkan_codegen import GUEST, HOST, STRUCTURES, layout, stype, generate_host
        self.assertGreater(len(STRUCTURES), 600)
        for name in STRUCTURES:
            self.assertEqual(layout(name, GUEST), layout(name, HOST))
        self.assertEqual(layout("VkPhysicalDeviceProperties2").size, 840)
        self.assertEqual(layout("VkClearValue").size, 16)
        self.assertEqual(layout("VkClearColorValue").align, 4)
        self.assertEqual(layout("VkNativeBufferANDROID").size, 56)
        self.assertEqual(stype("VkRenderingInfoKHR"), 1000044000)
        a = generate_host()
        self.assertEqual(a, generate_host())
        self.assertIn("depth == 64 || !seen.Add(head)", a)
        self.assertIn("else if (!output) throw new NotSupportedException", a)
        self.assertIn("translateChain: false", a)
        self.assertIn("Math.Min(pair.Capacity", a)
        self.assertIn("delegate* unmanaged<nint, float, void>", a)
        self.assertEqual(thunks(), thunks())
        self.assertEqual(thunks(hal=True), thunks(hal=True))


class GeneratedGlesTests(unittest.TestCase):
    def test_frozen_guest_abi_and_browser_manifest(self):
        # The reviewed dc51bcae ABI: every operation, result, argument type
        # and order, including extension adapters. A deliberate ABI addition
        # must be reviewed separately from symbol-only refactoring.
        from gles import entries, generate_gles
        from abi import gles_opcodes
        inventory, core = entries()
        digest = lambda data: hashlib.sha256(data).hexdigest()
        self.assertEqual(digest(json.dumps(inventory, separators=(",", ":")).encode()),
                         "c077e9ac552c276572b4f366ef6608d10782e03671b40b233fc6d0501fccc004")
        self.assertEqual(digest(generate_gles("i386")),
                         "c48597e0c624c4d8800836bf1c392035730091abe660d424c1545ef5f1c4b628")
        self.assertEqual(digest(generate_gles("aarch64")),
                         "615d1d1a919a00e551dc68e4bc3a512134c7eab9913fa3f99f98eab431f52dbe")
        repo = pathlib.Path(__file__).resolve().parents[2]
        header = repo / "graphics/guest/include/GLES3/gl3.h"
        self.assertEqual(gles_opcodes(header), {"Gl" + name[2:]: op
                                                 for op, _, name, _ in inventory if name in core})
        with tempfile.TemporaryDirectory() as directory:
            manifest = pathlib.Path(directory) / "gles-commands.mjs"
            exports = subprocess.check_output([sys.executable,
                str(repo / "android/angle-webgpu/gles-exports.py"), str(header), str(manifest)])
            # 0042 enables exactly four existing frozen compressed opcodes.
            # The non-ASTC projection must remain byte-for-byte the 0040/0041
            # inventory; no implicit ABI changes or new unrelated exports.
            new_manifest = manifest.read_text()
            commands = json.loads(new_manifest.removeprefix("export default ").removesuffix(";\n"))
            additions = {k: commands.pop(k) for k in ("85", "86", "211", "212")}
            self.assertEqual(additions, {
                "85": ["glCompressedTexImage2D", "iiiiiiii"],
                "86": ["glCompressedTexSubImage2D", "iiiiiiiii"],
                "211": ["glCompressedTexImage3D", "iiiiiiiii"],
                "212": ["glCompressedTexSubImage3D", "iiiiiiiiiii"],
            })
            projected = ("export default " + json.dumps(commands, indent=2) + ";\n").encode()
            self.assertEqual(digest(projected),
                             "25d4cf6e52ffe73ccb672bd24ba55f77b09780fe58591cd3f2953aba08bea2cd")
            previous_exports = (json.dumps(["GL_" + value[0][2:] for value in commands.values()]) + "\n").encode()
            self.assertEqual(digest(previous_exports),
                             "5368577eb26531594dad0f846c01636637aaa766a445a4d8b0dc3bca6a3df53d")
            self.assertEqual(digest(manifest.read_bytes()),
                             "be09ae6848337cc7c35553a8ab91e8e318ea5755e62c2ee7d6fdddc248e07a6c")
            self.assertEqual(json.loads(exports),
                             ["GL_" + value[0][2:] for value in json.loads(new_manifest.removeprefix("export default ").removesuffix(";\n")).values()])
        subprocess.run([sys.executable, str(repo / "graphics/generate.py"), "--check"], check=True)

    def test_egl_fence_opcodes_do_not_alias_generated_gles(self):
        from abi import (GLES_STRING_ADDRESS, GLES_STRING_INDEX_ADDRESS, GLES_CREATE_GPU_FENCE,
                         GLES_VALIDATE_GPU_FENCE, GLES_ASYNC_FENCE_ABI, GLES_FIRST)
        ops = [GLES_STRING_ADDRESS, GLES_STRING_INDEX_ADDRESS, GLES_CREATE_GPU_FENCE, GLES_VALIDATE_GPU_FENCE]
        self.assertEqual(len(set(ops)), len(ops))
        self.assertTrue(all(21 < op < GLES_FIRST for op in ops))
        header = (pathlib.Path(__file__).resolve().parents[1] / "guest/transport.h").read_text()
        self.assertRegex(header, rf"#define PG_ASYNC_FENCE_ABI {GLES_ASYNC_FENCE_ABI}u")
        for name, op in [("PG_CREATE_GPU_FENCE", GLES_CREATE_GPU_FENCE),
                         ("PG_VALIDATE_GPU_FENCE", GLES_VALIDATE_GPU_FENCE)]:
            self.assertRegex(header, rf"\b{name}\s*=\s*{op}\s*,")

    def check_arch(self, arch, bits, machine):
        from gles import generate_gles, entries, SONAMES
        expected = {name for _, _, name, _ in entries()[0]} | {"pg_call", "pg_get_gl_proc"}
        image = generate_gles(arch)
        self.assertEqual(image, generate_gles(arch))
        self.assertEqual(len(expected), 250)
        self.assertEqual(image[:7], b"\x7fELF" + bytes([2 if bits == 64 else 1, 1, 1]))
        fmt = "<HHIQQQIHHHHHH" if bits == 64 else "<HHIIIIIHHHHHH"
        typ, actual_machine, _, _, phoff, shoff, _, _, phsize, phnum, shsize, shnum, _ = (
            struct.unpack_from(fmt, image, 16))
        self.assertEqual((typ, actual_machine), (3, machine))
        loads = []
        dynamic = None
        for i in range(phnum):
            offset = phoff + i * phsize
            if bits == 64:
                ty, flags, start, va, _, size, mem, alignment = struct.unpack_from("<IIQQQQQQ", image, offset)
            else:
                ty, start, va, _, size, mem, flags, alignment = struct.unpack_from("<IIIIIIII", image, offset)
            if ty == 1:
                loads.append((flags, start, size))
                self.assertEqual(start, va)
                self.assertEqual(alignment, PAGE)
                self.assertEqual(size, mem)
            if ty == 2:
                dynamic = image[start:start + size]
        self.assertEqual([x[0] for x in loads], [5, 6])
        self.assertLessEqual(loads[0][1] + loads[0][2], loads[1][1])
        self.assertEqual(image[loads[1][1]:loads[1][1] + 8], bytes(8))  # initial fd cache
        tags = dict(struct.iter_unpack("<qQ" if bits == 64 else "<iI", dynamic))
        self.assertEqual(set(tags), {0, 4, 5, 6, 10, 11, 14})
        strings = image[tags[5]:tags[5] + tags[10]]
        def string(index):
            return strings[index:].split(b"\0", 1)[0].decode()
        self.assertEqual(string(tags[14]), SONAMES[arch])
        buckets, count = struct.unpack_from("<II", image, tags[4])
        self.assertEqual(buckets, 1)
        self.assertEqual(count, len(expected) + 1)
        actual = set()
        for i in range(1, count):
            offset = tags[6] + i * tags[11]
            if bits == 64:
                name, info, vis, section, address, size = struct.unpack_from("<IBBHQQ", image, offset)
            else:
                name, address, size, info, vis, section = struct.unpack_from("<IIIBBH", image, offset)
            self.assertEqual((info, vis, section), (0x12, 0, 1))
            self.assertGreater(size, 0)
            self.assertLessEqual(address + size, loads[0][2])
            actual.add(string(name))
        self.assertEqual(actual, expected)
        self.assertEqual(shoff + shsize * shnum, len(image))

    def test_aarch64_gles(self):
        self.check_arch("aarch64", 64, 183)

    def test_i386_gles(self):
        self.check_arch("i386", 32, 3)


if __name__ == "__main__":
    unittest.main()
