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

    // /tmp is sticky and world-writable; other generic tmpfs mounts start at 0755.
    internal static ContainerFileSystemMount Tmpfs(string path) => Tmpfs(path, path == "/tmp" ? 0x3ff : 0x1ed, 0, 0);

    internal static ContainerFileSystemMount Tmpfs(string path, int mode, int uid, int gid) => new(path, "tmpfs", runtime =>
    {
        var type = FileSystemRegistry.Get("tmpfs") ?? throw new InvalidOperationException("tmpfs not registered.");
        var sb = type.CreateFileSystem(runtime.DeviceNumbers, runtime.MemoryContext).ReadSuper(type, 0, "tmpfs", null);
        sb.Root.Inode!.Mode = mode;
        sb.Root.Inode.Uid = uid;
        sb.Root.Inode.Gid = gid;
        return sb;
    });

    internal static ContainerFileSystemMount SilkFs(NativeDataVolume volume, long quotaBytes, bool androidBinder) =>
        new(volume.GuestPath, "data-volume", runtime =>
        {
            var type = FileSystemRegistry.Get("silkfs") ?? throw new InvalidOperationException("silkfs not registered.");
            var options = SelectNativeVolumeOptions(volume, androidBinder,
                SilkFsOptions.FromSource(volume.StorePath, quotaBytes));
            return type.CreateFileSystem(runtime.DeviceNumbers, runtime.MemoryContext)
                .ReadSuper(type, 0, volume.StorePath, options);
        });

    internal static SilkFsOptions SelectNativeVolumeOptions(NativeDataVolume volume, bool androidBinder, SilkFsOptions options)
    {
        // The Android persistent data profile uses the same software page
        // cache as OPFS. Native host-mapped writeback can fail on Android's
        // database workloads; keep this selection confined to Android /data.
        // Generic volumes retain the environment-selected SilkFS cache mode.
        return androidBinder && volume.GuestPath == "/data"
            ? options with { PageCacheMode = SilkFsPageCacheMode.Software }
            : options;
    }

    internal static long ResolveNativeDataQuotaBytes(NativeDataVolume? volume, bool androidBinder, long? requestedQuota)
    {
        var androidData = androidBinder && volume?.GuestPath == "/data";
        if (requestedQuota is < 0 ||
            (requestedQuota.HasValue && volume == null) ||
            (requestedQuota == 0 && !androidData))
            throw new ContainerConfigurationException(
                "A data quota requires a data volume and must be positive (zero is allowed for legacy unlimited Android /data).");

        // Keep generic SilkFS volume behavior unchanged. The finite product
        // default applies only to independent Android /data, including
        // native callers using run directly rather than android-run.
        return requestedQuota ?? (androidData ? AndroidDeviceConfig.DefaultPersistentDataQuotaBytes : 0);
    }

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
    internal static FileStream AcquireVolumeLease(string storePath, bool mustExist = false)
    {
        if (OperatingSystem.IsBrowser())
            throw new PlatformNotSupportedException("Native volume paths are not available in browsers.");

        const string marker = "metadata.sqlite3";
        if (mustExist && !File.Exists(Path.Combine(storePath, marker)))
            throw new DirectoryNotFoundException("Existing data volume required.");

        Directory.CreateDirectory(storePath);
        var stream = new FileStream(Path.Combine(storePath, ".podish-volume.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        try
        {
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
