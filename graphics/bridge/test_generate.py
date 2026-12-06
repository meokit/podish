"""Structural checks independent of an assembler or linker."""
import pathlib
import re
import struct
import tempfile
import unittest

from abi import VULKAN, VULKAN_ANDROID, VULKAN_HAL, VULKAN_HAL_SONAME, VULKAN_REGISTRY, vulkan_entry, vulkan_argument_locations, vulkan_frame_words
from generate import PAGE, SONAME, elf, thunks, write_if_changed, emit_vulkan_arguments
from elf import Code
from abi import VULKAN_INVENTORY, VULKAN_PROMOTED_POLICY, VULKAN_PROMOTED_STRUCTURES, vulkan_canonical_name


class GeneratedElfTests(unittest.TestCase):
    def test_registry_signatures(self):
        self.assertGreater(len(VULKAN_REGISTRY), 234)
        self.assertEqual(len(VULKAN_ANDROID), 4)
        self.assertEqual(VULKAN_HAL, VULKAN + VULKAN_ANDROID)
        self.assertEqual(vulkan_argument_locations("vkAcquireImageANDROID"), [("x", i) for i in range(5)])
        self.assertEqual(vulkan_argument_locations("vkGetSwapchainGrallocUsage2ANDROID"), [("x", i) for i in range(6)])
        self.assertIn(b"vkAcquireImageANDROID\0", thunks(hal=True))
        self.assertNotIn(b"vkAcquireImageANDROID\0", thunks()[0])
        self.assertTrue(({e[0] for e in VULKAN} | {"vkGetInstanceProcAddr", "vkGetDeviceProcAddr"}).issubset(VULKAN_REGISTRY))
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
        entries = {e[0]: e for e in VULKAN}
        for name, op, bit, scope in VULKAN_PROMOTED_POLICY:
            canonical = vulkan_canonical_name(name)
            self.assertIn(name, entries)
            self.assertNotIn(canonical, entries)  # no core 1.1+ exposure
            self.assertEqual(entries[name][1], op)
            self.assertEqual(vulkan_argument_locations(name), vulkan_argument_locations(canonical))
            self.assertIn(bit, (1, 2, 4, 8, 64, 128, 256))
            self.assertEqual(entries[name][-1], scope)
        self.assertEqual(len({s for _, s, _ in VULKAN_PROMOTED_STRUCTURES}), len(VULKAN_PROMOTED_STRUCTURES))
        for name, _, size in VULKAN_PROMOTED_STRUCTURES:
            self.assertIn(name, VULKAN_INVENTORY["structures"])
            self.assertEqual(size % 8, 0)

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
        for name, _, argc, *_ in VULKAN:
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

    def test_shader_fixture_headers_and_validator_pin(self):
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
        host = (root / "Podish.Core/Graphics/DirectVulkanShaderValidator.cs").read_text()
        script = (root / "scripts/apple/prepare-kosmickrisp.sh").read_text()
        revision = re.search(r'Revision = "([0-9a-f]{40})"', host).group(1)
        self.assertIn("SPIRV_TOOLS_REV=" + revision, script)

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
        expected = [name for name, *_ in VULKAN] + ["vkGetInstanceProcAddr", "vkGetDeviceProcAddr"]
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


class GeneratedGlesTests(unittest.TestCase):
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
