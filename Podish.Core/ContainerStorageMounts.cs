using Fiberish.Core;
using Fiberish.Native;
using Fiberish.SilkFS;
using Fiberish.Syscalls;
using Fiberish.VFS;

namespace Podish.Core;

/// <summary>A host adapter supplies a filesystem, not a guest path or shell command.</summary>
public sealed record ContainerFileSystemMount(string GuestPath, string Source,
    Func<KernelRuntime, SuperBlock> CreateSuperBlock, bool ReadOnly = false);

internal readonly record struct NativeDataVolume(string StorePath, string GuestPath)
{
    internal static NativeDataVolume Parse(string value, string containerDir)
    {
        var separator = value.LastIndexOf(':');
        if (separator <= 0 || separator == value.Length - 1)
            throw new ArgumentException("Data volume must be HOST_DIRECTORY:GUEST_DIRECTORY.");

        var hostPath = value[..separator];
        var guestPath = value[(separator + 1)..];
        if (!Path.IsPathFullyQualified(hostPath))
            throw new ArgumentException("Data volume host directory must be an absolute path.");

        var storePath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(hostPath));
        // Session removal must never remove device storage.
        var managedContainersPath = Path.GetDirectoryName(Path.GetFullPath(containerDir))!;
        var relative = Path.GetRelativePath(managedContainersPath, storePath);
        if (relative == "." || (!Path.IsPathRooted(relative) &&
            relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
            throw new ArgumentException("Data volumes must be outside the managed container session directory tree.");

        return new NativeDataVolume(storePath, ContainerStorageMounts.ValidateGuestPath(guestPath));
    }
}

internal static class ContainerStorageMounts
{
    internal static string ValidateGuestPath(string path)
    {
        if (string.IsNullOrEmpty(path) || !path.StartsWith('/') || path.Length < 2 ||
            path.Split('/').Skip(1).Any(segment => segment.Length == 0 || segment is "." or ".." ||
                segment.Contains('\0')))
            throw new ArgumentException("Mount target must be a canonical absolute guest directory, other than root.");

        if (path is "/dev" or "/proc" || path.StartsWith("/dev/", StringComparison.Ordinal) ||
            path.StartsWith("/proc/", StringComparison.Ordinal))
            throw new ArgumentException("Mount target conflicts with standard runtime mounts.");

        return path;
    }

    // Called before guest execution. Unlike hostfs convenience mounts, this
    // never creates paths in the base image or follows a mountpoint symlink.
    internal static void Mount(KernelRuntime runtime, ContainerFileSystemMount spec)
    {
        var target = ValidateGuestPath(spec.GuestPath);
        var sm = runtime.Syscalls;
        var location = ResolveMountTarget(runtime, target);

        var superBlock = spec.CreateSuperBlock(runtime);
        var mount = sm.CreateDetachedMount(superBlock, spec.Source, superBlock.Type.Name,
            LinuxConstants.MS_NOSUID | LinuxConstants.MS_NODEV | (spec.ReadOnly ? LinuxConstants.MS_RDONLY : 0u));
        mount.Get();
        try
        {
            var rc = sm.AttachDetachedMount(mount, location);
            if (rc != 0)
                throw new IOException($"Failed to mount {target}: errno {-rc}.");
        }
        finally
        {
            mount.Put();
        }
    }

    internal static PathLocation ResolveMountTarget(KernelRuntime runtime, string target)
    {
        var location = runtime.Syscalls.PathWalkWithFlags(target, LookupFlags.NoSymlinks | LookupFlags.NoFollow);
        if (!location.IsValid || location.Dentry?.Inode?.Type != InodeType.Directory ||
            location.Mount == null || ReferenceEquals(location.Mount.Root, location.Dentry))
            throw new ContainerConfigurationException($"Mountpoint {target} must be an existing, unmounted directory.");
        return location;
    }

    internal static bool TargetsOverlap(string a, string b) =>
        a == b || a.StartsWith(b + "/", StringComparison.Ordinal) || b.StartsWith(a + "/", StringComparison.Ordinal);

    internal static ContainerFileSystemMount Tmpfs(string path) => new(path, "tmpfs", runtime =>
    {
        var type = FileSystemRegistry.Get("tmpfs") ?? throw new InvalidOperationException("tmpfs not registered.");
        var sb = type.CreateFileSystem(runtime.DeviceNumbers, runtime.MemoryContext).ReadSuper(type, 0, "tmpfs", null);
        if (path == "/tmp")
            sb.Root.Inode!.Mode = 0x3ff; // 01777 sticky writable temporary directory
        else
            sb.Root.Inode!.Mode = 0x1ed; // 0755
        return sb;
    });

    internal static ContainerFileSystemMount SilkFs(NativeDataVolume volume, long quotaBytes) =>
        new(volume.GuestPath, "data-volume", runtime =>
        {
            var type = FileSystemRegistry.Get("silkfs") ?? throw new InvalidOperationException("silkfs not registered.");
            return type.CreateFileSystem(runtime.DeviceNumbers, runtime.MemoryContext)
                .ReadSuper(type, 0, volume.StorePath, SilkFsOptions.FromSource(volume.StorePath, quotaBytes));
        });

    internal static ContainerFileSystemMount PersistentFs(NativeDataVolume volume, long quotaBytes) =>
        new(volume.GuestPath, "data-volume", runtime =>
            PersistentIndexedSuperBlock.Open(runtime.DeviceNumbers, runtime.MemoryContext,
                new NativePersistentVolumeStorage(Path.Combine(volume.StorePath, NativePersistentVolumeStorage.FileName)),
                quotaBytes));

    internal static void ValidateTargets(IEnumerable<string> targets)
    {
        var seen = new List<string>();
        foreach (var target in targets.Select(ValidateGuestPath))
        {
            if (seen.Any(other => TargetsOverlap(target, other)))
                throw new ArgumentException($"Duplicate or overlapping managed mount: {target}.");
            seen.Add(target);
        }
    }

    /// <summary>Exclusively lease an explicit native volume for a whole session or stopped-volume export.</summary>
    internal static FileStream AcquireVolumeLease(string storePath, bool mustExist = false, string format = "silkfs")
    {
        if (OperatingSystem.IsBrowser())
            throw new PlatformNotSupportedException("Native volume paths are not available in browsers.");

        var marker = format switch
        {
            "silkfs" => "metadata.sqlite3",
            "persistentfs" => NativePersistentVolumeStorage.FileName,
            _ => throw new ArgumentException("Unknown data volume format.")
        };
        var otherMarker = format == "silkfs" ? NativePersistentVolumeStorage.FileName : "metadata.sqlite3";
        if (mustExist && !File.Exists(Path.Combine(storePath, marker)))
            throw new DirectoryNotFoundException("Existing data volume required.");

        Directory.CreateDirectory(storePath);
        var stream = new FileStream(Path.Combine(storePath, ".podish-volume.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (File.Exists(Path.Combine(storePath, otherMarker)))
                throw new IOException("Data volume exists in a different storage format.");
            if (!File.Exists(Path.Combine(storePath, marker)) &&
                Directory.EnumerateFileSystemEntries(storePath).Any(entry =>
                    Path.GetFileName(entry) != ".podish-volume.lock"))
                throw new IOException("A new data volume directory must be empty.");
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }
}
