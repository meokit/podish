import subprocess
import sys
import unittest
from tempfile import TemporaryDirectory
from unittest.mock import patch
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

    def test_browser_task_and_registry_imports_are_shared(self):
        cs = abi.bindings(abi.exports())
        # Read the Browser half of the generated file, omitting native devices.
        browser = []
        native = False
        for line in cs.splitlines():
            if line == '#if FIBER_NATIVE_KERNEL':
                native = True
            elif line == '#endif':
                native = False
            elif not native:
                browser.append(line)
        shared = '\n'.join(browser)
        for name in ('fk_task_ready_slot', 'fk_task_claim_ready', 'fk_task_make_ready',
                     'fk_wait_set', 'fk_process_read', 'fk_registry_register'):
            self.assertIn(name + '(', shared)
        self.assertIn('in ResourceLimit @limit', shared)
        self.assertNotIn('fk_pipe_', shared)
        self.assertNotIn('fk_event_', shared)

    def test_unparsed_import_does_not_disappear_from_audit(self):
        with TemporaryDirectory() as tmp, patch.object(abi, "ROOT", Path(tmp)):
            folder = Path(tmp) / "Fiberish.Core"
            folder.mkdir()
            (folder / "Bindings.cs").write_text(
                '[LibraryImport(Lib, EntryPoint = "fk_example")] [Unknown] static partial int Read();',
                encoding="utf8")
            with self.assertRaisesRegex(ValueError, "unparsed kernel import"):
                list(abi.imports())

    def test_futex_and_browser_ownership(self):
        cs = abi.futex_bindings(abi.exports())
        self.assertIn('private static partial void Free(nint table)', cs)
        self.assertIn('Enqueue(NativeFutex table, Key key', cs)
        self.assertIn('out ulong ticket', cs)
        self.assertIn('const uint64_t* x, uint64_t* result', abi.browser_declarations())

    def test_service_profile_layout(self):
        sample = 'const PROFILE_SLOTS: usize = 64;\n#[repr(u32)] enum DeferredReason { A = 1, B = 9, }'
        cs = abi.service_profile_layout(sample)
        self.assertIn('BrowserProfileSlots = 64;', cs)
        self.assertIn('B = 9,', cs)
        for bad in ('0', '1', 'other'):
            with self.assertRaises(ValueError):
                abi.service_profile_layout(sample.replace('B = 9', 'B = ' + bad))

    def test_descriptor_bindings_keep_round_limits_and_handles_in_sync(self):
        cs = abi.descriptor_bindings(abi.exports())
        shared, browser = cs.split('#if FIBER_AARCH64_SMP && !FIBER_NATIVE_KERNEL')
        self.assertIn('fk_fd_dup(TableHandle @t', shared)
        self.assertIn('private static extern void fk_fd_drop(nint @t)', shared)
        self.assertNotIn('fk_fd_browser_', shared)
        self.assertIn('fk_fd_browser_finish(TableHandle @t, BrowserBinding* @out, int @capacity)', browser)
        self.assertIn('internal int SourceRoot;', browser)
        self.assertIn('internal int TargetRoot;', browser)
        self.assertIn('internal int Fd;', browser)
        self.assertIn('ulong @page0, ulong @page1, ulong @page2, ulong @page3, ulong @bytes, int @close_ok', browser)
        self.assertIn('const int BrowserGrantLimit = ', browser)
        self.assertIn('const int BrowserDuplicateLimit = ', browser)
