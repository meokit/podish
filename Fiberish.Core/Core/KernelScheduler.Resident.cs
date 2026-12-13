#if FIBER_NATIVE_KERNEL && FIBER_AARCH64_SMP && !PODISH_BROWSER_SYNC
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Core;

public partial class KernelScheduler
{
    // Keep the OS thread managed so it has the normal runtime attachment,
    // name and shutdown semantics. It enters Rust once, until Stop + Join.
    private sealed unsafe class ResidentVirtualCpu : IVirtualCpu
    {
        public static readonly bool Enabled =
            Environment.GetEnvironmentVariable("FIBERISH_DISABLE_RESIDENT_VCPU") != "1";

        private sealed class Worker : SafeHandleZeroOrMinusOneIsInvalid
        {
            internal Worker(uint spinUs) : base(true) => SetHandle(fk_worker_new(spinUs));
            protected override bool ReleaseHandle() { fk_worker_free(handle); return true; }
        }

        [DllImport(NativeKernel.Library)] private static extern nint fk_worker_new(uint spinUs);
        [DllImport(NativeKernel.Library)] private static extern void fk_worker_free(nint worker);
        [DllImport(NativeKernel.Library)] private static extern void fk_worker_start(Worker worker);
        [DllImport(NativeKernel.Library)] private static extern void fk_worker_wait(Worker worker);
        [DllImport(NativeKernel.Library)] private static extern void fk_worker_stop(Worker worker);
        [DllImport(NativeKernel.Library)]
        private static extern void fk_worker_loop(Worker worker, delegate* unmanaged<nuint, void> execute, nuint context);

        private readonly Worker _worker;
        private readonly Thread _thread;

        public ResidentVirtualCpu(int index, GuestSlice slice, bool allowSpinning)
        {
            _worker = new Worker(allowSpinning ? (OperatingSystem.IsMacOS() ? 8u : 4u) : 0u);
            _thread = new Thread(() => fk_worker_loop(_worker, &Execute, slice.Context))
            {
                IsBackground = true,
                Name = $"Podish vCPU {index}"
            };
            try { _thread.Start(); }
            catch
            {
                _worker.Dispose();
                throw;
            }
        }

        // Execute captures exceptions on the slice for rethrow after join.
        [UnmanagedCallersOnly]
        private static void Execute(nuint context) => GuestSlice.FromContext(context).Execute();

        public void StartSlice() => fk_worker_start(_worker);
        public void WaitForSlice() => fk_worker_wait(_worker);

        public void Dispose()
        {
            fk_worker_stop(_worker);
            _thread.Join();
            _worker.Dispose();
        }
    }
}
#endif
