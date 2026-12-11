using System.Runtime.InteropServices;
using System.Runtime.InteropServices.JavaScript;

public static partial class Probe
{
    public static int Main() => 0;

    [JSImport("consumeOwned", "shared-probe")]
    private static partial int ConsumeOwned(nint pointer, int length, int seed);

    [JSExport]
    public static unsafe int Run(int seed)
    {
        // Only fixture-owned unmanaged memory, consumed synchronously
        // while the owner retains the allocation.
        const int length = 65536;
        var p = (byte*)NativeMemory.Alloc((nuint)length);
        if (p == null) throw new OutOfMemoryException();
        bool released = false;
        try
        {
            var bytes = new Span<byte>(p, length);
            for (int i = 0; i < length; i++) bytes[i] = (byte)((i * 17 + seed) & 255);
            var keep = new int[1024];
            keep[100] = seed;
            GC.Collect();
            if (keep[100] != seed) throw new InvalidOperationException("managed GC check");
            int result = ConsumeOwned((nint)p, length, seed);
            released = result == length;
            if (!released) throw new InvalidOperationException("fixture mismatch");
            return result;
        }
        finally
        {
            // Both workers are terminated on missing acknowledgement.
            if (released) NativeMemory.Free(p);
        }
    }
}
