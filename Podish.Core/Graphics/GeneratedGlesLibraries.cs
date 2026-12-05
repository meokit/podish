using Fiberish.Syscalls;
using Fiberish.VFS;

namespace Podish.Core.Graphics;

/// <summary>Build-generated GLES core ELF libraries, separate from guest platform glue.</summary>
public static class GeneratedGlesLibraries
{
    public const string I386Soname = GeneratedGlesAbi.I386Soname;
    public const string Aarch64Soname = GeneratedGlesAbi.Aarch64Soname;
    public const string Aarch64GuestPath = "/run/podish-gles-generated";
    public const string Aarch64VendorPath = "/vendor/lib64/egl/" + Aarch64Soname;

    private static byte[] Read(string arch, string soname)
    {
        using var stream = typeof(GeneratedGlesLibraries).Assembly.GetManifestResourceStream(
            $"Podish.Graphics.{arch}.{soname}") ??
            throw new InvalidOperationException($"Generated GLES resource for {arch} is not included in this build.");
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return bytes.ToArray();
    }

    internal static byte[] ReadI386() => Read("i386", I386Soname);

    public static void MountAarch64(SyscallManager syscalls, bool exposeVendorDependency = false)
    {
        var image = Read("aarch64", Aarch64Soname);
        using var tmpfs = new MountFile(syscalls.CreateDetachedTmpfsMount("podish-gles-generated"));
        syscalls.WriteFileInDetachedMount(tmpfs.Mount!, Aarch64Soname, image);
        syscalls.BindMountSubtree(tmpfs.Mount!, "", Aarch64GuestPath, readOnly: true);
        // New split Android HALs carry a DT_NEEDED on this distinct SONAME.
        // Existing monolithic HALs never load it and are not replaced.
        if (exposeVendorDependency)
            syscalls.BindMountSubtree(tmpfs.Mount!, Aarch64Soname, Aarch64VendorPath, readOnly: true);
    }
}
