using System.Runtime.InteropServices;

namespace Fiberish.X86.Native;

public unsafe partial class X86Native
{
    private const string NetstackLibName = "fiberish_netstack";

    [LibraryImport(LibName, EntryPoint = "X86_Create")]
    private static partial IntPtr CreateRaw();

    [LibraryImport(LibName, EntryPoint = "X86_Clone")]
    private static partial IntPtr CloneRaw(IntPtr parent, int shareMem);

    [LibraryImport(LibName, EntryPoint = "X86_CreateWithOptions")]
    private static partial IntPtr CreateWithOptionsRaw(uint options);

    [LibraryImport(LibName, EntryPoint = "X86_CreateForRun")]
    private static partial IntPtr CreateForRunRaw(IntPtr run);

    [LibraryImport(LibName, EntryPoint = "X86_MmuCreateEmpty")]
    private static partial IntPtr MmuCreateEmptyRaw();

    [LibraryImport(LibName, EntryPoint = "X86_SetTlbApiV1")]
    private static partial int SetTlbApiV1(nint api);

    [LibraryImport(LibName, EntryPoint = "X86_TlbApiInstalled")]
    internal static partial int TlbApiInstalled();

    [LibraryImport(NetstackLibName, EntryPoint = "fk_tlb_api_v1")]
    private static partial nint FetchTlbApiV1(nuint size);

    public static IntPtr Create()
    {
        TlbApiBootstrap.EnsureInstalled();
        return CreateRaw();
    }

    public static IntPtr Clone(IntPtr parent, int shareMem)
    {
        TlbApiBootstrap.EnsureInstalled();
        return CloneRaw(parent, shareMem);
    }

    /// <summary>Creates an engine without process-wide signal handlers when options bit 0 is set.</summary>
    public static IntPtr CreateWithOptions(uint options)
    {
        TlbApiBootstrap.EnsureInstalled();
        return CreateWithOptionsRaw(options);
    }

    public static IntPtr CreateForRun(IntPtr run)
    {
        TlbApiBootstrap.EnsureInstalled();
        return CreateForRunRaw(run);
    }

    public static IntPtr MmuCreateEmpty()
    {
        TlbApiBootstrap.EnsureInstalled();
        return MmuCreateEmptyRaw();
    }

    // Explicit static constructor (no beforefieldinit) runs once on the first
    // creation wrapper call, before any native object can construct a TLB log.
    private static class TlbApiBootstrap
    {
        static TlbApiBootstrap()
        {
            nuint size = checked((nuint)(8 + 6 * IntPtr.Size));
            nint api = FetchTlbApiV1(size);
            if (api == 0)
                throw new InvalidOperationException(
                    $"Rust TLB API v1 is unavailable from '{NetstackLibName}' (size {size}).");

            int installed = SetTlbApiV1(api);
            if (installed != 1)
                throw new InvalidOperationException(
                    $"libfibercpu rejected Rust TLB API v1 table (size {size}, result {installed}).");

            if (TlbApiInstalled() != 1)
                throw new InvalidOperationException(
                    "libfibercpu did not report the Rust TLB API v1 table installed.");
        }

        internal static void EnsureInstalled()
        {
        }
    }
}
