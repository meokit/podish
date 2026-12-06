using System.Runtime.InteropServices;
using Fiberish.Native;

namespace Fiberish.VFS;

/// <summary>
///     Capacity of the backing actually used by a mounted filesystem, in
///     guest page-sized units. Unknown capacity is conservatively zero;
///     do not invent a filesystem quota or inode limit.
/// </summary>
public readonly record struct FileSystemCapacity(ulong Blocks, ulong FreeBlocks, ulong AvailableBlocks)
{
    public static FileSystemCapacity FromBytes(ulong total, ulong free, ulong available)
    {
        free = Math.Min(total, free);
        available = Math.Min(free, available);
        const ulong blockSize = LinuxConstants.PageSize;
        return new(total / blockSize, free / blockSize, available / blockSize);
    }

    internal static FileSystemCapacity ForHostPath(string path)
    {
        // No platform-wide fallback: a different volume can have a very
        // different quota/free-space value. Query the actual backing path.
        if (OperatingSystem.IsBrowser()) return default;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var directory = Directory.Exists(path) ? path : File.Exists(path) ? Path.GetDirectoryName(path) : null;
                if (directory == null || !GetDiskFreeSpaceEx(directory, out var available, out var total, out var free))
                    return default;
                return FromBytes(total, free, available);
            }

            // The Unix .NET implementation queries statvfs for this actual
            // path, not merely the filesystem root (including APFS volumes).
            var drive = new DriveInfo(path);
            return FromBytes((ulong)Math.Max(0, drive.TotalSize), (ulong)Math.Max(0, drive.TotalFreeSpace),
                (ulong)Math.Max(0, drive.AvailableFreeSpace));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                                      PlatformNotSupportedException)
        {
            return default;
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out ulong available, out ulong total,
        out ulong free);
}
