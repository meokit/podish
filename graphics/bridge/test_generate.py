"""Structural checks independent of an assembler or linker."""
import pathlib
import struct
import tempfile
import unittest

from abi import VULKAN
from generate import PAGE, SONAME, elf, thunks, write_if_changed


class GeneratedElfTests(unittest.TestCase):
    def test_determinism_and_rebuild(self):
        first = elf(SONAME, *thunks())
        self.assertEqual(first, elf(SONAME, *thunks()))
        with tempfile.TemporaryDirectory() as directory:
            path = pathlib.Path(directory) / SONAME
            write_if_changed(path, first)
            stamp = path.stat().st_mtime_ns
            write_if_changed(path, first)
            self.assertEqual(stamp, path.stat().st_mtime_ns)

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


if __name__ == "__main__":
    unittest.main()
