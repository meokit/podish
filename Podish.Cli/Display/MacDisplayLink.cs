using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.VFS;

namespace Podish.Cli.Display;

internal sealed unsafe class MacDisplayLink : IDisposable
{
    [DllImport("podish_display", EntryPoint = "podish_display_start")]
    private static extern nint Start(nint view, delegate* unmanaged<nint, ulong, void> tick, nint context);

    [DllImport("podish_display", EntryPoint = "podish_display_stop")]
    private static extern void Stop(nint handle);

    private GCHandle _context;
    private nint _handle;

    internal MacDisplayLink(nint view, VirtualDisplayClock clock)
    {
        _context = GCHandle.Alloc(clock);
        try
        {
            _handle = Start(view, &Tick, GCHandle.ToIntPtr(_context));
        }
        finally
        {
            if (_handle == 0) _context.Free();
        }
    }

    [UnmanagedCallersOnly]
    private static void Tick(nint context, ulong timestamp) =>
        ((VirtualDisplayClock)GCHandle.FromIntPtr(context).Target!).Publish(
            (long)MonotonicClock.FromHostNanoseconds(timestamp));

    public void Dispose()
    {
        if (_handle == 0) return;
        Stop(_handle);
        _handle = 0;
        _context.Free();
    }
}
