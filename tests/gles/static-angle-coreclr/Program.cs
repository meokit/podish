using System.Runtime.InteropServices;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;

[assembly: SupportedOSPlatform("browser")]

Console.WriteLine("Static ANGLE CoreCLR probe started");
await Task.Delay(-1);

// Only a private test allocation is exposed, never arbitrary guest or host
// addresses. JS owns each invocation until it has fully completed.
public static partial class Probe
{
    private static unsafe byte* _pixels;

    [JSExport]
    public static unsafe int AllocatePixels()
    {
        if (_pixels != null) throw new InvalidOperationException("Probe already owns its allocation");
        _pixels = (byte*)NativeMemory.AllocZeroed(8);
        return (int)_pixels;
    }

    [JSExport]
    public static unsafe bool VerifyPixels(int pattern)
    {
        if (_pixels == null) throw new InvalidOperationException("No probe allocation");
        ReadOnlySpan<byte> expected = pattern switch
        {
            0 => [255, 0, 0, 255, 0, 0, 255, 255],
            1 => [12, 168, 64, 255, 219, 32, 112, 255],
            _ => throw new ArgumentOutOfRangeException(nameof(pattern))
        };
        return new ReadOnlySpan<byte>(_pixels, 8).SequenceEqual(expected);
    }

    [JSExport]
    public static unsafe void ReleasePixels()
    {
        NativeMemory.Free(_pixels);
        _pixels = null;
    }
}
