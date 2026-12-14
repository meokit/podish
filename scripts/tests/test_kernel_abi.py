import subprocess
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import gen_kernel_abi as abi


class KernelAbiTests(unittest.TestCase):
    def test_checked_in_bindings(self):
        subprocess.run([sys.executable, abi.__file__, '--check'], check=True)

    def test_detects_missing_and_incompatible_imports(self):
        exports = {'fk_test': ('sample', [('task', '&Task'), ('tid', 'i32')], 'u64')}
        for bad in [('fk_missing', [], 'void'), ('fk_test', [], 'ulong'),
                    ('fk_test', ['NativeTask', 'long'], 'ulong'),
                    ('fk_test', ['int', 'int'], 'ulong'),
                    ('fk_test', ['NativeTask', 'int'], 'uint')]:
            with self.subTest(bad=bad):
                self.assertTrue(abi.audit(exports, [bad]))
        self.assertFalse(abi.audit(exports, [('fk_test', ['NativeTask', 'int'], 'ulong')]))

    def test_callbacks_and_borrowed_handles(self):
        self.assertEqual(list(abi.split_args('ptr: unsafe extern "C" fn(usize, i32) -> i32, id: u32,')),
                         ['ptr: unsafe extern "C" fn(usize, i32) -> i32', 'id: u32'])
        self.assertEqual(abi.projection('fk_task_status', 'task', '&Task'), 'NativeTask')
        self.assertEqual(abi.projection('fk_task_drop', 'ptr', '*mut Task'), 'nint')
        with self.assertRaises(KeyError):
            abi.projection('fk_task_status', 'task', '&Unrecognized')
