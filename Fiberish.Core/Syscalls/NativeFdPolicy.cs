#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;

namespace Fiberish.Syscalls;

internal static class NativeFdPolicy
{
    private const string Lib = NativeKernel.Library;
    private static int B(bool value) => value ? 1 : 0;
    internal static int Dup3(int source, int target, uint flags) => fk_fd_dup3_policy(source, target, flags);
    internal static int DupTarget(int source, int target, bool hasLimit, ulong limit) => fk_fd_dup_target(source, target, B(hasLimit), limit);
    internal static int EpollCreate(int value, bool create1) => fk_epoll_create_validate(value, B(create1));
    internal static bool Wait(int ready, int timeout) => fk_poll_wait_action(ready, timeout) != 0;
    internal static int FcntlAccess(bool path, uint cmd) => fk_fd_fcntl_access(B(path), cmd);
    internal static uint GetStatus(uint flags, bool arm) => fk_fd_status_get(flags, B(arm));
    internal static uint SetStatus(uint current, uint value, bool arm) => fk_fd_status_set(current, value, B(arm));
    internal static int LockRange(short kind, short whence, long start, long len, int pid, bool get, bool ofd,
        bool wide, long position, ulong size, out long rangeStart, out long rangeEnd) =>
        fk_lock_range(kind, whence, start, len, pid, B(get), B(ofd), B(wide), position, size, out rangeStart, out rangeEnd);
    internal static int FlockOp(int operation) => fk_lock_flock_op(operation);
    internal static int LockAccess(short kind, uint flags) => fk_lock_access(kind, flags);
    internal static uint LockPlan(uint command, bool arm) => fk_fd_lock_plan(command, B(arm));
    internal static int OwnerFromPid(int pid, out int type, out int id) => fk_fd_owner_from_pid(pid, out type, out id);
    internal static int OwnerToPid(int type, int id) => fk_fd_owner_to_pid(type, id);
    internal static int Signal(int signal) => fk_fd_signal_valid(signal);
    internal static int Owner(int type, int id) => fk_fd_owner_valid(type, id);
    internal static int Timeout(long sec, long nsec, out int timeout) => fk_poll_timeout(sec, nsec, out timeout);
    internal static short Poll(int fd, bool exists, short requested, short observed) =>
        unchecked((short)fk_poll_result(fd, B(exists), (ushort)requested, (ushort)observed));
    internal static unsafe int SelectNext(uint[] input, uint[] output, uint[] except, int start, int limit, out uint requested)
    {
        fixed (uint* read = input, write = output, exceptional = except)
            return fk_select_next(read, write, exceptional, (nuint)input.Length, start, limit, out requested);
    }
    internal static unsafe int SelectStore(uint[] input, uint[] output, uint[] except, int fd, uint selected)
    {
        fixed (uint* read = input, write = output, exceptional = except)
            return fk_select_store(read, write, exceptional, (nuint)input.Length, fd, selected);
    }
    internal static uint Select(uint requested, short observed) => fk_select_result(requested, (ushort)observed);
    internal static short Interest(uint requested) => (short)fk_select_interest(requested);
    internal static int PollCount(uint count, ulong limit) => fk_poll_validate_count(count, limit);
    internal static int SelectWords(int count, bool arm) => fk_select_word_count(count, B(arm));
    internal static int SelectCount(int count) => fk_select_validate_count(count);
    internal static int EpollEvents(ref uint events) => fk_epoll_events(ref events);
    internal static int EpollCtl(bool ep, bool epoll, bool target, bool same, bool forbidden, bool supported) =>
        fk_epoll_ctl_validate(B(ep), B(epoll), B(target), B(same), B(forbidden), B(supported));
    internal static int EpollWait(int count, int size) => fk_epoll_wait_validate(count, size);
    [DllImport(Lib)] private static extern int fk_fd_dup3_policy(int source, int target, uint flags);
    [DllImport(Lib)] private static extern int fk_fd_dup_target(int source, int target, int hasLimit, ulong limit);
    [DllImport(Lib)] private static extern int fk_epoll_create_validate(int value, int create1);
    [DllImport(Lib)] private static extern int fk_poll_wait_action(int ready, int timeout);
    [DllImport(Lib)] private static extern int fk_fd_fcntl_access(int path, uint cmd);
    [DllImport(Lib)] private static extern uint fk_fd_status_get(uint flags, int arm);
    [DllImport(Lib)] private static extern uint fk_fd_status_set(uint current, uint value, int arm);
    [DllImport(Lib)] private static extern int fk_lock_range(int kind, int whence, long start, long len, int pid,
        int get, int ofd, int wide, long position, ulong size, out long rangeStart, out long rangeEnd);
    [DllImport(Lib)] private static extern int fk_lock_flock_op(int operation);
    [DllImport(Lib)] private static extern int fk_lock_access(int kind, uint flags);
    [DllImport(Lib)] private static extern uint fk_fd_lock_plan(uint command, int arm);
    [DllImport(Lib)] private static extern int fk_fd_owner_from_pid(int pid, out int type, out int id);
    [DllImport(Lib)] private static extern int fk_fd_owner_to_pid(int type, int id);
    [DllImport(Lib)] private static extern int fk_fd_signal_valid(int signal);
    [DllImport(Lib)] private static extern int fk_fd_owner_valid(int type, int id);
    [DllImport(Lib)] private static extern int fk_poll_timeout(long sec, long nsec, out int timeout);
    [DllImport(Lib)] private static extern ushort fk_poll_result(int fd, int exists, ushort requested, ushort observed);
    [DllImport(Lib)] private static extern unsafe int fk_select_next(uint* input, uint* output, uint* except,
        nuint words, int start, int limit, out uint requested);
    [DllImport(Lib)] private static extern unsafe int fk_select_store(uint* input, uint* output, uint* except,
        nuint words, int fd, uint selected);
    [DllImport(Lib)] private static extern uint fk_select_result(uint requested, ushort observed);
    [DllImport(Lib)] private static extern ushort fk_select_interest(uint requested);
    [DllImport(Lib)] private static extern int fk_poll_validate_count(uint count, ulong limit);
    [DllImport(Lib)] private static extern int fk_select_word_count(int count, int arm);
    [DllImport(Lib)] private static extern int fk_select_validate_count(int count);
    [DllImport(Lib)] private static extern int fk_epoll_events(ref uint events);
    [DllImport(Lib)] private static extern int fk_epoll_ctl_validate(int ep, int epoll, int target, int same, int forbidden, int supported);
    [DllImport(Lib)] private static extern int fk_epoll_wait_validate(int count, int eventSize);
}
#endif
