using Fiberish.Core;
using Fiberish.VFS;

namespace Podish.Core;

/// <summary>Mountpoints for the writable parts of a prepared immutable Android image.</summary>
public static class AndroidBootStorage
{
    private static readonly string[] BootPaths =
    [
        "/acct", "/apex", "/cache", "/config", "/data_mirror", "/debug_ramdisk",
        "/linkerconfig", "/metadata", "/mnt", "/storage", "/tmp", "/run", "/ipc",
        "/second_stage_resources"
    ];

    public static void PrepareIndex(LayerIndex index)
    {
        foreach (var path in BootPaths.Append("/data"))
        {
            if (!index.TryGetEntry(path, out var entry))
            {
                index.AddEntry(new LayerIndexEntry(path, InodeType.Directory, path == "/tmp" ? 0x3ff : 0x1ed));
                continue;
            }

            if (entry.Type != InodeType.Directory || index.GetChildren(path).Count != 0)
                throw new ContainerConfigurationException(
                    $"Android separated storage requires an empty directory at {path}; refusing to hide image contents.");
        }
    }

    internal static IEnumerable<ContainerFileSystemMount> Mounts(KernelRuntime runtime)
    {
        foreach (var path in BootPaths)
        {
            var inode = ContainerStorageMounts.ResolveMountTarget(runtime, path).Dentry!.Inode!;
            yield return ContainerStorageMounts.Tmpfs(path, inode.Mode, inode.Uid, inode.Gid);
        }
    }
}
