using System.Runtime.InteropServices;
using System.Runtime.InteropServices.JavaScript;

public static partial class GpuProbe
{
    [JSImport("consumeTexture", "shared-gpu-probe")]
    private static partial int ConsumeTexture(nint pointer, int length, int width, int height, int seed);

    [JSExport]
    public static unsafe int Run(int width, int height, int seed, bool grow)
    {
        if ((width, height) is not ((2160, 2400) or (4096, 4096)))
            throw new ArgumentOutOfRangeException(nameof(width));
        int length = checked(width * height * 4);
        // Keep a native allocation larger than the initial heap alive
        // while uploading, so malloc must really grow the Emscripten heap.
        byte* growth = grow ? (byte*)NativeMemory.Alloc(160u * 1024 * 1024) : null;
        if (grow && growth == null) throw new OutOfMemoryException();
        uint* p = (uint*)NativeMemory.Alloc((nuint)length);
        if (p == null)
        {
            NativeMemory.Free(growth);
            throw new OutOfMemoryException();
        }
        bool released = false;
        try
        {
            if (growth != null) growth[160 * 1024 * 1024 - 1] = 42;
            for (uint i = 0; i < (uint)(length / 4); i++)
                p[i] = 0xff000000u | ((unchecked(i * 0x9e3779b9u) ^ (uint)seed) & 0xffffffu);
            // The consumer explicitly acknowledges that it no longer
            // reads the allocation, before the owner frees it.
            int result = ConsumeTexture((nint)p, length, width, height, seed);
            released = result == length;
            if (!released) throw new InvalidOperationException("texture consumption failed");
            p[0] ^= 0xffffffu;
            if (growth != null && growth[160 * 1024 * 1024 - 1] != 42)
                throw new InvalidOperationException("growth guard");
            return result;
        }
        finally
        {
            // On missing acknowledgement retain the test allocation until
            // the harness terminates both isolated workers; no early free.
            if (released) NativeMemory.Free(p);
            NativeMemory.Free(growth);
        }
    }
}
