using System.Text;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Core.Net;
using Podish.Core.Graphics;

namespace Podish.Core;

// Host configuration belongs to the checkpoint, not the guest address space.
// The payload is written by the kernel checkpoint codec immediately afterward.
internal static class ContainerCheckpointFile
{
    internal const long MaximumFileBytes = 512L * 1024 * 1024;
    internal const long MaximumUncompressedBytes = 3L * 1024 * 1024 * 1024;
    private static readonly byte[] LegacyMagic = "PODISHCP\u0001"u8.ToArray();
    private static readonly byte[] Magic = "PODISHCP\u0002"u8.ToArray();
    private static readonly byte[] ProcessGraphMagic = "PODISHCP\u0003"u8.ToArray();
    private static readonly byte[] PrivateAndroidGraphMagic = "PODISHCP\u0004"u8.ToArray();
    private static readonly byte[] CompressedPrivateAndroidGraphMagic = "PODISHCP\u0005"u8.ToArray();
    private static readonly byte[] CompressedWaylandGraphMagic = "PODISHCP\u0006"u8.ToArray();
    private static readonly byte[] SmpMagic = "PODISHCP\u0007"u8.ToArray();
    internal sealed record WaylandConfiguration(int Width, int Height, uint Scale120, bool KmsDrm,
        bool UseGuestKmsLibraries, bool SharedGpuBacking, string Compositor);
    internal sealed record Configuration(string Rootfs, bool Gles, string GlLocation, string GlDriver,
        string VulkanLibrary, string VulkanHal, string GraphicsSettings, long? MemoryQuota,
        string? HostnameContent = null, string? HostsContent = null, string? ResolvContent = null,
        bool AndroidBinder = false, bool AndroidStrictIdentityCapabilities = false, bool PrivateAndroidNetwork = false,
        WaylandConfiguration? Wayland = null, int VirtualCpuCount = 1);

    internal static Configuration Current(ContainerRunRequest request)
    {
        var selection = request.EnableGles ? HostGlLibrary.ResolveSelection(request.AngleLibraryDirectory) : null;
        return new(Path.GetFullPath(request.RootfsPath), request.EnableGles, selection?.Location ?? "",
            selection?.KosmicKrispLibrary ?? "", Environment.GetEnvironmentVariable("PODISH_KOSMICKRISP_LIBRARY") ?? "",
            Environment.GetEnvironmentVariable("PODISH_DIRECT_VULKAN_HAL") ?? "",
            string.Join("\0", new[] { request.GlesGuestLibraryDirectory ?? "", "PODISH_GENERATED_GLES", "PODISH_GLES_GUEST_DIR",
                "PODISH_KOSMICKRISP_API_CEILING", "PODISH_DIRECT_VULKAN_NATIVE_BUFFER", "PODISH_VULKAN_VALIDATION",
                "PODISH_VULKAN_LOADER_LIBRARY", "PODISH_VULKAN_LAYER_PATH" }.Select((value, index) =>
                    index == 0 ? value : Environment.GetEnvironmentVariable(value) ?? "")), request.MemoryQuotaBytes,
            AndroidBinder: request.EnableAndroidBinder,
            AndroidStrictIdentityCapabilities: ContainerRuntimeService.StrictIdentityCapabilitiesFor(request.EnableAndroidBinder),
            PrivateAndroidNetwork: request.EnableAndroidBinder && request.NetworkMode == NetworkMode.Private,
            Wayland: request.EnableWaylandServer ? new WaylandConfiguration(request.WaylandDesktopWidth,
                request.WaylandDesktopHeight, request.WaylandScale120, request.EnableKmsDrm,
                request.UseGuestKmsLibraries, request.EnableSharedGpuBacking, request.WaylandCompositorLibrary ?? "") : null,
            VirtualCpuCount: request.AArch64VirtualCpuCount);
    }

    internal static void Publish(string path, Configuration configuration, Action<Stream> writePayload, bool processGraph = false)
    {
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Checkpoint publication requires a native POSIX host.");
        string destination = Path.GetFullPath(path);
        string directory = Path.GetDirectoryName(destination) ?? throw new IOException("Checkpoint has no parent directory.");
        string temporary = Path.Combine(directory, ".podish-checkpoint-" + Guid.NewGuid().ToString("N") + ".tmp");
        bool published = false;
        try
        {
            using (var file = new FileStream(temporary, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite }))
            {
                Write(file, configuration, writePayload, processGraph);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, destination, overwrite: false);
            published = true;
            SyncDirectory(directory);
        }
        catch
        {
            if (published) File.Delete(destination);
            throw;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    // The caller owns the stream and its publication transaction. This is also used by
    // Browser staging streams, which do not have a POSIX path or rename operation.
    internal static void Write(Stream destination, Configuration configuration, Action<Stream> writePayload, bool processGraph = false)
    {
        bool compress = configuration.PrivateAndroidNetwork || configuration.Wayland != null;
        bool smp = configuration.VirtualCpuCount > 1;
        if (compress && !processGraph)
            throw new InvalidOperationException("Private Android and Wayland checkpoints require a process graph.");
        using (var writer = new BinaryWriter(destination, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(smp ? SmpMagic :
                configuration.Wayland != null ? CompressedWaylandGraphMagic :
                configuration.PrivateAndroidNetwork ? CompressedPrivateAndroidGraphMagic :
                processGraph ? ProcessGraphMagic : Magic);
            if (smp)
            {
                writer.Write(configuration.VirtualCpuCount);
                writer.Write(processGraph);
                writer.Write(configuration.PrivateAndroidNetwork);
                writer.Write(configuration.Wayland != null);
            }
            WriteString(writer, configuration.Rootfs);
            writer.Write(configuration.Gles);
            WriteString(writer, configuration.GlLocation);
            WriteString(writer, configuration.GlDriver);
            WriteString(writer, configuration.VulkanLibrary);
            WriteString(writer, configuration.VulkanHal);
            WriteString(writer, configuration.GraphicsSettings);
            writer.Write(configuration.MemoryQuota.HasValue);
            if (configuration.MemoryQuota.HasValue) writer.Write(configuration.MemoryQuota.Value);
            WriteOptionalString(writer, configuration.HostnameContent);
            WriteOptionalString(writer, configuration.HostsContent);
            WriteOptionalString(writer, configuration.ResolvContent);
            writer.Write(configuration.AndroidBinder);
            writer.Write(configuration.AndroidStrictIdentityCapabilities);
            if (configuration.Wayland is { } wayland)
            {
                writer.Write(configuration.PrivateAndroidNetwork);
                writer.Write(wayland.Width);
                writer.Write(wayland.Height);
                writer.Write(wayland.Scale120);
                writer.Write(wayland.KmsDrm);
                writer.Write(wayland.UseGuestKmsLibraries);
                writer.Write(wayland.SharedGpuBacking);
                WriteString(writer, wayland.Compositor);
            }
        }
        if (compress)
            CompressedCheckpointPayload.Write(destination, writePayload, MaximumFileBytes, MaximumUncompressedBytes);
        else
            writePayload(destination);
        if (destination.Length > MaximumFileBytes) throw new InvalidDataException("Checkpoint file exceeds the size limit.");
    }

    internal static Configuration VerifyHeader(Stream source, Configuration expected, out bool processGraph) =>
        VerifyHeader(source, expected, out processGraph, out _);

    internal static Configuration VerifyHeader(Stream source, Configuration expected, out bool processGraph, out bool compressed)
    {
        using var reader = new BinaryReader(source, Encoding.UTF8, leaveOpen: true);
        var magic = reader.ReadBytes(Magic.Length);
        bool legacy = magic.AsSpan().SequenceEqual(LegacyMagic);
        bool smp = magic.AsSpan().SequenceEqual(SmpMagic);
        int cpuCount = smp ? reader.ReadInt32() : 1;
        bool smpGraph = smp && reader.ReadBoolean();
        bool smpPrivate = smp && reader.ReadBoolean();
        bool smpWayland = smp && reader.ReadBoolean();
        if (smp && (cpuCount < 2 || cpuCount > KernelScheduler.CheckpointMaximumVirtualCpuCount || ((smpPrivate || smpWayland) && !smpGraph)))
            throw new InvalidDataException("Invalid checkpoint CPU topology or payload flags.");
        bool waylandGraph = smpWayland || magic.AsSpan().SequenceEqual(CompressedWaylandGraphMagic);
        bool compressedAndroidGraph = magic.AsSpan().SequenceEqual(CompressedPrivateAndroidGraphMagic);
        compressed = waylandGraph || compressedAndroidGraph || smpPrivate;
        bool privateAndroidNetwork = smpPrivate || compressedAndroidGraph || magic.AsSpan().SequenceEqual(PrivateAndroidGraphMagic);
        processGraph = smpGraph || waylandGraph || privateAndroidNetwork || magic.AsSpan().SequenceEqual(ProcessGraphMagic);
        if (!legacy && !smp && !processGraph && !magic.AsSpan().SequenceEqual(Magic))
            throw new InvalidDataException("Unsupported checkpoint file format.");
        string rootfs = ReadString(reader);
        bool gles = reader.ReadBoolean();
        string location = ReadString(reader), driver = ReadString(reader), vulkan = ReadString(reader), hal = ReadString(reader), settings = ReadString(reader);
        long? quota = reader.ReadBoolean() ? reader.ReadInt64() : null;
        var actual = new Configuration(rootfs, gles, location, driver, vulkan, hal, settings, quota,
            ReadOptionalString(reader), ReadOptionalString(reader), ReadOptionalString(reader),
            AndroidBinder: !legacy && reader.ReadBoolean(), AndroidStrictIdentityCapabilities: !legacy && reader.ReadBoolean(),
            PrivateAndroidNetwork: privateAndroidNetwork, VirtualCpuCount: cpuCount);
        if (waylandGraph)
            actual = actual with
            {
                PrivateAndroidNetwork = reader.ReadBoolean(),
                Wayland = new WaylandConfiguration(reader.ReadInt32(), reader.ReadInt32(), reader.ReadUInt32(),
                    reader.ReadBoolean(), reader.ReadBoolean(), reader.ReadBoolean(), ReadString(reader))
            };
        if (smp && waylandGraph && actual.PrivateAndroidNetwork != smpPrivate)
            throw new InvalidDataException("Inconsistent checkpoint network flags.");
        if ((actual with { HostnameContent = null, HostsContent = null, ResolvContent = null,
                VirtualCpuCount = expected.VirtualCpuCount }) != expected)
            throw new InvalidDataException("Checkpoint rootfs, graphics or Android configuration differs from the current run.");
        if ((actual.HostnameContent == null) != (actual.HostsContent == null) || actual.ResolvContent == null)
            throw new InvalidDataException("Checkpoint network configuration is incomplete.");
        return actual;
    }

    [DllImport("libc", SetLastError = true, EntryPoint = "open")]
    private static extern int OpenDirectory(string path, int flags);
    [DllImport("libc", SetLastError = true, EntryPoint = "fsync")]
    private static extern int SyncFile(int fd);
    [DllImport("libc", EntryPoint = "close")]
    private static extern int CloseFile(int fd);

    private static void SyncDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Durable checkpoint publication requires POSIX directory sync.");
        int fd = OpenDirectory(path, 0);
        if (fd < 0) throw new IOException("Cannot open checkpoint directory for synchronization.",
            new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
        try
        {
            if (SyncFile(fd) != 0) throw new IOException("Cannot synchronize checkpoint directory.",
                new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
        }
        finally { CloseFile(fd); }
    }

    private static void WriteOptionalString(BinaryWriter writer, string? value)
    {
        writer.Write(value != null);
        if (value != null) WriteString(writer, value);
    }
    private static string? ReadOptionalString(BinaryReader reader) => reader.ReadBoolean() ? ReadString(reader) : null;

    private static void WriteString(BinaryWriter writer, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length > 16384) throw new InvalidDataException("Checkpoint configuration value is too long.");
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    private static string ReadString(BinaryReader reader)
    {
        int count = reader.ReadInt32();
        if (count < 0 || count > 16384) throw new InvalidDataException("Invalid checkpoint configuration length.");
        byte[] data = reader.ReadBytes(count);
        if (data.Length != count) throw new InvalidDataException("Truncated checkpoint configuration.");
        return new UTF8Encoding(false, true).GetString(data);
    }
}
