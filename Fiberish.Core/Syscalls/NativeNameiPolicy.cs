#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

internal static class NativeNameiPolicy
{
    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct OpenPlan
    {
        internal readonly uint Flags;
        internal readonly uint Bits;
        internal readonly uint Access;
        internal bool PathOnly => (Bits & 1) != 0;
        internal bool Directory => (Bits & 2) != 0;
        internal bool Create => (Bits & 4) != 0;
        internal bool Exclusive => (Bits & 8) != 0;
        internal bool Truncate => (Bits & 16) != 0;
        internal bool NoFollow => (Bits & 32) != 0;
    }
    private static int B(bool value) => value ? 1 : 0;
    internal static int TimeAction(bool current, int nanoseconds) => fk_namei_time_action(B(current), nanoseconds);
    internal static int TimePermission(bool process, bool owner, bool current, int atime, int mtime) =>
        fk_namei_time_permission(B(process), B(owner), B(current), atime, mtime);
    internal static bool TimevalValid(int atime, int mtime) => fk_namei_timeval_valid(atime, mtime) != 0;
    internal static int UtimensPreflight(uint flags, int fd, bool nullPath) => fk_namei_utimens_preflight(flags, fd, B(nullPath));
    internal static int UtimensPath(uint flags, int fd, bool nullPath, bool empty, bool absolute, bool exists) =>
        fk_namei_utimens_path(flags, fd, B(nullPath), B(empty), B(absolute), B(exists));
    internal static int FallocateArgs(int mode, long offset, long length) => fk_namei_fallocate_args(mode, offset, length);
    internal static int Fallocate(int mode, long offset, long length, bool exists, bool directory, bool writable, bool blocked, ulong size) =>
        fk_namei_fallocate(mode, offset, length, B(exists), B(directory), B(writable), B(blocked), size);
    internal static OpenPlan Open(uint flags) => fk_namei_open_plan(flags);
    internal static int OpenTarget(uint flags, bool exists, InodeType type) => fk_namei_open_target(flags, B(exists), (uint)type);
    internal static int OpenReadOnly(uint flags, InodeType type, bool readOnly) => fk_namei_open_readonly(flags, (uint)type, B(readOnly));
    internal static int DirFd(int fd, bool absolute, bool exists, bool directory, bool requireDirectory, bool absoluteBypassesFd = true) =>
        fk_namei_dirfd(fd, B(absolute), B(exists), B(directory), B(requireDirectory), B(absoluteBypassesFd));
    internal static unsafe int OpenAt2(ulong flags, ulong mode, ulong resolve, out LookupFlags lookup)
    {
        uint result = 0;
        var error = fk_namei_openat2(flags, mode, resolve, &result);
        lookup = (LookupFlags)result;
        return error;
    }
    internal static int NoAtime(uint flags, bool inode, bool process, int euid, int fsuid, int owner) =>
        fk_namei_noatime(flags, B(inode), B(process), euid, fsuid, owner);
    internal static int UnlinkAt(uint flags) => fk_namei_unlinkat(flags);
    internal static int RenameDescendant(bool directory, bool descendant) => fk_namei_rename_descendant(B(directory), B(descendant));
    internal static int RenameNoReplace(uint flags, bool exists) => fk_namei_rename_noreplace(flags, B(exists));
    internal static int OpenAt2Size(uint size) => fk_namei_openat2_size(size);
    internal static int Flags(uint flags, uint allowed) => fk_namei_flags(flags, allowed);
    internal static unsafe bool SpecialPath(ReadOnlySpan<byte> path, bool root)
    {
        fixed (byte* ptr = path) return fk_namei_special_path(ptr, (nuint)path.Length, B(root)) != 0;
    }
    internal static int RenameFlags(uint flags) => fk_namei_rename_flags(flags);
    internal static int Remove(bool directory, bool isDir, bool sameMount, bool readOnly, bool dot) =>
        fk_namei_remove(B(directory), B(isDir), B(sameMount), B(readOnly), B(dot));
    internal static int Link(bool sourceDir, bool destinationExists, bool sameMount, bool readOnly) =>
        fk_namei_link(B(sourceDir), B(destinationExists), B(sameMount), B(readOnly));
    internal static int RenameTopology(bool sameMount, bool readOnly, bool sourceMount) =>
        fk_namei_rename_topology(B(sameMount), B(readOnly), B(sourceMount));
    internal static int RenameTarget(bool exists, bool sameMount, bool sameInode) =>
        fk_namei_rename_target(B(exists), B(sameMount), B(sameInode));
    internal static int ReadOnly(bool readOnly, bool exists = false, bool distinguishExists = false) =>
        fk_namei_readonly(B(readOnly), B(exists), B(distinguishExists));
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern int fk_namei_time_action(int current, int nanoseconds);
    [DllImport(Lib)] private static extern int fk_namei_time_permission(int process, int owner, int current, int atime, int mtime);
    [DllImport(Lib)] private static extern int fk_namei_timeval_valid(int atime, int mtime);
    [DllImport(Lib)] private static extern int fk_namei_utimens_preflight(uint flags, int fd, int nullPath);
    [DllImport(Lib)] private static extern int fk_namei_utimens_path(uint flags, int fd, int nullPath, int empty, int absolute, int exists);
    [DllImport(Lib)] private static extern int fk_namei_fallocate_args(int mode, long offset, long length);
    [DllImport(Lib)] private static extern int fk_namei_fallocate(int mode, long offset, long length, int exists, int directory, int writable, int blocked, ulong size);
    [DllImport(Lib)] private static extern OpenPlan fk_namei_open_plan(uint flags);
    [DllImport(Lib)] private static extern int fk_namei_open_target(uint flags, int exists, uint type);
    [DllImport(Lib)] private static extern int fk_namei_open_readonly(uint flags, uint type, int readOnly);
    [DllImport(Lib)] private static extern int fk_namei_dirfd(int fd, int absolute, int exists, int directory, int requireDirectory, int absoluteBypassesFd);
    [DllImport(Lib)] private static extern unsafe int fk_namei_openat2(ulong flags, ulong mode, ulong resolve, uint* lookup);
    [DllImport(Lib)] private static extern int fk_namei_noatime(uint flags, int inode, int process, int euid, int fsuid, int owner);
    [DllImport(Lib)] private static extern int fk_namei_unlinkat(uint flags);
    [DllImport(Lib)] private static extern int fk_namei_rename_descendant(int directory, int descendant);
    [DllImport(Lib)] private static extern int fk_namei_rename_noreplace(uint flags, int exists);
    [DllImport(Lib)] private static extern int fk_namei_openat2_size(uint size);
    [DllImport(Lib)] private static extern int fk_namei_flags(uint flags, uint allowed);
    [DllImport(Lib)] private static extern unsafe int fk_namei_special_path(byte* path, nuint length, int root);
    [DllImport(Lib)] private static extern int fk_namei_rename_flags(uint flags);
    [DllImport(Lib)] private static extern int fk_namei_remove(int directory, int isDir, int sameMount, int readOnly, int dot);
    [DllImport(Lib)] private static extern int fk_namei_link(int sourceDir, int destinationExists, int sameMount, int readOnly);
    [DllImport(Lib)] private static extern int fk_namei_rename_topology(int sameMount, int readOnly, int sourceMount);
    [DllImport(Lib)] private static extern int fk_namei_rename_target(int exists, int sameMount, int sameInode);
    [DllImport(Lib)] private static extern int fk_namei_readonly(int readOnly, int exists, int distinguishExists);
}
#endif
