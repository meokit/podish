using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;
using Microsoft.Extensions.Logging;
using Timer = Fiberish.Core.Timer;
#if FIBER_AARCH64_SMP || FIBER_NATIVE_KERNEL
using DescriptorView = System.Collections.Generic.IReadOnlyDictionary<int, Fiberish.VFS.LinuxFile>;
#else
using DescriptorView = System.Collections.Generic.Dictionary<int, Fiberish.VFS.LinuxFile>;
#endif

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    // --- Helpers ---
    private const int NFDBITS = 32;
#if !FIBER_NATIVE_KERNEL
    private const int FD_SETSIZE = 1024;
#endif
    private const uint NSEC_PER_SEC = 1_000_000_000;

    private ValueTask<int> SysPoll(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6) =>
        DoPoll(this, engine, a1, a2, (int)a3);

    private async ValueTask<int> SysSelect(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        // old_select(struct sel_arg_struct *)
        var argsAddr = a1;
        if (argsAddr == 0) return -(int)Errno.EFAULT;

        var args = new byte[20];
        if (!engine.CopyFromUser(argsAddr, args)) return -(int)Errno.EFAULT;
        var n = BitConverter.ToInt32(args, 0);
        var inp = BitConverter.ToUInt32(args, 4);
        var outp = BitConverter.ToUInt32(args, 8);
        var exp = BitConverter.ToUInt32(args, 12);
        var tvp = BitConverter.ToUInt32(args, 16);

        return await DoSelect(this, engine, n, inp, outp, exp, tvp);
    }

    private async ValueTask<int> SysNewSelect(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        return await DoSelect(this, engine, (int)a1, a2, a3, a4, a5);
    }

    private async ValueTask<int> SysPselect6(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        if (engine.Owner is not FiberTask task) return -(int)Errno.EPERM;

        if (!TryReadTimespec32TimeoutMs(engine, a5, out var timeoutMs, out var tsErr)) return tsErr;
        if (!TryReadPselectSigmask(engine, a6, out var hasMask, out var newMask, out var maskErr)) return maskErr;

        var oldMask = task.SignalMask;
        if (hasMask) task.SignalMask = newMask;
        var result = await DoSelectWithTimeout(this, engine, (int)a1, a2, a3, a4, timeoutMs);
        if (hasMask)
            if (result == -(int)Errno.ERESTARTSYS)
                task.DeferSignalMaskRestore(oldMask);
            else
                task.SignalMask = oldMask;
        return result;
    }

    private ValueTask<int> SysPpoll(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        if (engine.Owner is not FiberTask task) return new ValueTask<int>(-(int)Errno.EPERM);
        if (!TryReadTimespec32TimeoutMs(engine, a3, out var timeout, out var error)) return new ValueTask<int>(error);
        if (!TryReadDirectSigmask(engine, a4, a5, out var hasMask, out var mask, out error)) return new ValueTask<int>(error);
        return BeginPoll(task, engine, a1, a2, timeout, hasMask ? mask : null);
    }

    private async ValueTask<int> SysPselect6Time64(Engine engine, uint a1, ulong a2, ulong a3, ulong a4, ulong a5,
        ulong a6)
    {
        if (engine.Owner is not FiberTask task) return -(int)Errno.EPERM;

        if (!TryReadTimespec64TimeoutMs(engine, a5, out var timeoutMs, out var tsErr)) return tsErr;
        if (!TryReadPselectSigmask(engine, a6, out var hasMask, out var newMask, out var maskErr)) return maskErr;

        var oldMask = task.SignalMask;
        if (hasMask) task.SignalMask = newMask;
        var result = await DoSelectWithTimeout(this, engine, (int)a1, a2, a3, a4, timeoutMs);
        if (hasMask)
            if (result == -(int)Errno.ERESTARTSYS)
                task.DeferSignalMaskRestore(oldMask);
            else
                task.SignalMask = oldMask;
        return result;
    }

    private ValueTask<int> SysPpollTime64(Engine engine, ulong a1, uint a2, ulong a3, ulong a4, uint a5,
        uint a6)
    {
        if (engine.Owner is not FiberTask task) return new ValueTask<int>(-(int)Errno.EPERM);
        if (!TryReadTimespec64TimeoutMs(engine, a3, out var timeout, out var error)) return new ValueTask<int>(error);
        if (!TryReadDirectSigmask(engine, a4, a5, out var hasMask, out var mask, out error)) return new ValueTask<int>(error);
        return BeginPoll(task, engine, a1, a2, timeout, hasMask ? mask : null);
    }

    private static async ValueTask<int> DoSelect(SyscallManager sm, Engine engine, int n, ulong inp, ulong outp,
        ulong exp, uint tvp)
    {
#if FIBER_NATIVE_KERNEL
        var countError = NativeFdPolicy.SelectCount(n);
        if (countError != 0) return countError;
#else
        if (n < 0 || n > 1024) return -(int)Errno.EINVAL;
#endif

        long timeoutMs = -1;
        if (tvp != 0)
        {
            var tv = ReadStruct<Timeval>(engine, tvp);
            if (tv.TvSec < 0 || tv.TvUsec < 0 || tv.TvUsec >= 1_000_000)
                return -(int)Errno.EINVAL;
            timeoutMs = tv.TvSec * 1000 + tv.TvUsec / 1000;
        }

        return await DoSelectWithTimeout(sm, engine, n, inp, outp, exp, timeoutMs);
    }

    private static async ValueTask<int> DoSelectWithTimeout(SyscallManager sm, Engine engine, int n, ulong inp,
        ulong outp, ulong exp, long timeoutMs)
    {
#if FIBER_NATIVE_KERNEL
        var countError = NativeFdPolicy.SelectCount(n);
        if (countError != 0) return countError;
#else
        if (n < 0 || n > 1024) return -(int)Errno.EINVAL;
#endif

        // 1. Scan
        var ready = ScanSelect(sm, engine, n, inp, outp, exp, engine.Owner as FiberTask, out var resIn,
            out var resOut,
            out var resEx);
        if (ready < 0) return ready; // EBADF for a closed descriptor in a set
        if (ready > 0)
        {
            WriteSelectResults(engine, inp, outp, exp, resIn, resOut, resEx);
            return ready;
        }

        if (timeoutMs == 0)
        {
            WriteSelectResults(engine, inp, outp, exp, resIn, resOut, resEx);
            return 0;
        }

        // 2. Await
        var task = engine.Owner as FiberTask;
        if (task == null) return -(int)Errno.EPERM;

        try
        {
            // The awaiter copies the masks from its successful scan. A second scan here would
            // consume procfs poll notifications twice and return a count inconsistent with the sets.
            return await new SelectAwaitable(task, sm.FDs, n, inp, outp, exp, timeoutMs);
        }
        catch (Exception)
        {
            return -(int)Errno.EINTR;
        }
    }

    private ValueTask<int> BeginPoll(FiberTask task, Engine engine, ulong address, uint count, int timeout, ulong? mask)
    {
        if (mask == null) return DoPoll(this, engine, address, count, timeout);
        var oldMask = task.SignalMask;
        task.SignalMask = mask.Value;
        try
        {
            var context = new EpollMaskContext(oldMask);
            var result = DoPoll(this, engine, address, count, timeout, context);
            if (context.HandledByWait || !result.IsCompletedSuccessfully) return result;
            var value = result.Result;
            RestoreEpollSignalMask(task, oldMask, value);
            return new ValueTask<int>(value);
        }
        catch { task.SignalMask = oldMask; throw; }
    }

    private static ValueTask<int> DoPoll(SyscallManager sm, Engine engine, ulong fdsAddr, uint nfds,
        int timeoutMs, EpollMaskContext? maskContext = null)
    {
        var task = engine.Owner as FiberTask;
        var maxNfds = task != null && task.Process.TryGetResourceLimit(LinuxConstants.RLIMIT_NOFILE, out var limit)
            ? limit.Soft : 1024UL;
#if FIBER_NATIVE_KERNEL
        var countError = NativeFdPolicy.PollCount(nfds, maxNfds);
        if (countError != 0) return new ValueTask<int>(countError);
#else
        if (nfds > maxNfds) return new ValueTask<int>(-(int)Errno.EINVAL);
#endif
        if (nfds != 0 && !engine.IsUserRange(fdsAddr, (ulong)nfds * (uint)Marshal.SizeOf<Pollfd>()))
            return new ValueTask<int>(-(int)Errno.EFAULT);
        var ready = ScanPoll(sm, engine, fdsAddr, nfds, task);
#if FIBER_NATIVE_KERNEL
        if (!NativeFdPolicy.Wait(ready, timeoutMs)) return new ValueTask<int>(ready);
#else
        if (ready > 0 || timeoutMs == 0) return new ValueTask<int>(ready);
#endif
        if (task == null) return new ValueTask<int>(-(int)Errno.EPERM);
        if (maskContext != null) maskContext.HandledByWait = true;
        if (nfds <= 65536)
        {
            var fileWait = new CheckpointPollWait(task, sm, fdsAddr, nfds, maskContext?.OldMask, timeoutMs > 0);
            if (task.TryWaitFile(fileWait, out var pending, timeoutMs > 0 ? timeoutMs : null)) return pending;
        }
        return AwaitPollLegacy(task, sm.FDs, fdsAddr, nfds, timeoutMs, maskContext?.OldMask);
    }

    private static async ValueTask<int> AwaitPollLegacy(FiberTask task, DescriptorView fds, ulong address,
        uint count, int timeout, ulong? oldMask)
    {
        var result = await new PollAwaitable(task, fds, address, count, timeout);
        if (oldMask is ulong mask) RestoreEpollSignalMask(task, mask, result);
        return result;
    }

    private static bool TryReadPselectSigmask(Engine engine, ulong sigArgPtr, out bool hasMask, out ulong mask,
        out int err)
    {
        hasMask = false;
        mask = 0;
        err = 0;
        if (sigArgPtr == 0) return true;

        var wordSize = GuestWordSize(engine);
        Span<byte> argBuf = stackalloc byte[wordSize * 2];
        if (!engine.CopyFromUser(sigArgPtr, argBuf))
        {
            err = -(int)Errno.EFAULT;
            return false;
        }

        var sigmaskPtr = ReadGuestWord(argBuf, wordSize);
        var sigsetsize = ReadGuestWord(argBuf[wordSize..], wordSize);
        return TryReadDirectSigmask(engine, sigmaskPtr, sigsetsize, out hasMask, out mask, out err);
    }

    private static bool TryReadDirectSigmask(Engine engine, ulong sigmaskPtr, ulong sigsetsize, out bool hasMask,
        out ulong mask, out int err)
    {
        hasMask = false;
        mask = 0;
        err = 0;
        if (sigmaskPtr == 0) return true;
        if (sigsetsize != 8)
        {
            err = -(int)Errno.EINVAL;
            return false;
        }

        var maskBuf = new byte[8];
        if (!engine.CopyFromUser(sigmaskPtr, maskBuf))
        {
            err = -(int)Errno.EFAULT;
            return false;
        }

        mask = BinaryPrimitives.ReadUInt64LittleEndian(maskBuf);
        mask &= ~(1UL << ((int)Signal.SIGKILL - 1));
        mask &= ~(1UL << ((int)Signal.SIGSTOP - 1));
        hasMask = true;
        return true;
    }

    private static bool TryReadTimespec32TimeoutMs(Engine engine, ulong timespecPtr, out int timeoutMs, out int err)
    {
        timeoutMs = -1;
        err = 0;
        if (timespecPtr == 0) return true;

        Span<byte> buf = stackalloc byte[8];
        if (!engine.CopyFromUser(timespecPtr, buf))
        {
            err = -(int)Errno.EFAULT;
            return false;
        }

        var sec = BinaryPrimitives.ReadInt32LittleEndian(buf[..4]);
        var nsec = BinaryPrimitives.ReadInt32LittleEndian(buf[4..]);
        return TryConvertTimespecToTimeoutMs(sec, nsec, out timeoutMs, out err);
    }

    private static bool TryReadTimespec64TimeoutMs(Engine engine, ulong timespecPtr, out int timeoutMs, out int err)
    {
        timeoutMs = -1;
        err = 0;
        if (timespecPtr == 0) return true;

        Span<byte> buf = stackalloc byte[16];
        if (!engine.CopyFromUser(timespecPtr, buf))
        {
            err = -(int)Errno.EFAULT;
            return false;
        }

        var sec = BinaryPrimitives.ReadInt64LittleEndian(buf[..8]);
        var nsec = BinaryPrimitives.ReadInt64LittleEndian(buf[8..]);
        return TryConvertTimespecToTimeoutMs(sec, nsec, out timeoutMs, out err);
    }

    private static bool TryConvertTimespecToTimeoutMs(long sec, long nsec, out int timeoutMs, out int err)
    {
#if FIBER_NATIVE_KERNEL
        err = NativeFdPolicy.Timeout(sec, nsec, out timeoutMs);
        return err == 0;
#else
        timeoutMs = -1;
        err = 0;
        if (sec < 0 || nsec < 0 || nsec >= NSEC_PER_SEC)
        {
            err = -(int)Errno.EINVAL;
            return false;
        }

        if (sec == 0 && nsec == 0)
        {
            timeoutMs = 0;
            return true;
        }

        if (sec >= int.MaxValue / 1000)
        {
            timeoutMs = int.MaxValue;
            return true;
        }

        var msFromSec = sec * 1000;
        var msFromNsec = (nsec + 999_999) / 1_000_000; // ceil to avoid busy-looping on sub-ms timeout
        var totalMs = msFromSec + msFromNsec;
        timeoutMs = totalMs >= int.MaxValue ? int.MaxValue : (int)totalMs;
        return true;
#endif
    }

    private static int SelectIntCount(Engine engine, int fdCount)
    {
#if FIBER_NATIVE_KERNEL
        return NativeFdPolicy.SelectWords(fdCount, engine.IsAArch64);
#else
        var wordSize = engine.IsAArch64 ? 64 : 32;
        var alignedFdCount = (fdCount + wordSize - 1) & ~(wordSize - 1);
        return Math.Min(alignedFdCount, FD_SETSIZE) / NFDBITS;
#endif
    }

    private static int ScanSelect(SyscallManager sm, Engine engine, int n, ulong inp, ulong outp, ulong exp,
        FiberTask? task,
        out uint[] resIn, out uint[] resOut, out uint[] resEx)
    {
        return ScanSelect(engine, sm.FDs, n, inp, outp, exp, task, out resIn, out resOut, out resEx);
    }

    private static int ScanSelect(Engine engine, DescriptorView fds, int n, ulong inp, ulong outp, ulong exp,
        FiberTask? task, out uint[] resIn, out uint[] resOut, out uint[] resEx)
    {
        var ready = 0;
        var intCount = SelectIntCount(engine, n);

        resIn = new uint[intCount];
        resOut = new uint[intCount];
        resEx = new uint[intCount];

        var inSets = new uint[intCount];
        var outSets = new uint[intCount];
        var exSets = new uint[intCount];

        if (inp != 0) ReadSpan(engine, inp, inSets);
        if (outp != 0) ReadSpan(engine, outp, outSets);
        if (exp != 0) ReadSpan(engine, exp, exSets);

#if FIBER_NATIVE_KERNEL
        for (var next = 0; ; )
        {
            var i = NativeFdPolicy.SelectNext(inSets, outSets, exSets, next, n, out var requested);
            if (i < 0) break;
            next = i + 1;
#else
        for (var i = 0; i < n; i++)
        {
            var wordIndex = i / NFDBITS;
            var bitIndex = i % NFDBITS;
            var mask = 1u << bitIndex;

            var checkRead = (inSets[wordIndex] & mask) != 0;
            var checkWrite = (outSets[wordIndex] & mask) != 0;
            var checkEx = (exSets[wordIndex] & mask) != 0;

            if (!checkRead && !checkWrite && !checkEx) continue;

#endif
#if FIBER_NATIVE_KERNEL
            var file = SharedFdTable.PinView(fds, i);
            if (file == null) return -(int)Errno.EBADF;
            try
            {
#else
            if (!fds.TryGetValue(i, out var file)) return -(int)Errno.EBADF;
#endif

#if FIBER_NATIVE_KERNEL
            var pollEvents = NativeFdPolicy.Interest(requested);
#else
            short pollEvents = 0;
            if (checkRead) pollEvents |= PollEvents.POLLIN;
            if (checkWrite) pollEvents |= PollEvents.POLLOUT;
            if (checkEx) pollEvents |= PollEvents.POLLPRI;
#endif

            var revents = file.IoInode switch
            {
                SignalFdInode signalfd when task != null => signalfd.Poll(task, pollEvents),
                ITaskPollSource taskPollSource when task != null => taskPollSource.Poll(file, task, pollEvents),
                _ => file.IoInode!.Poll(file, pollEvents)
            };

#if FIBER_NATIVE_KERNEL
            var selected = NativeFdPolicy.Select(requested, revents);
            ready += NativeFdPolicy.SelectStore(resIn, resOut, resEx, i, selected);
#else
            if ((revents & (PollEvents.POLLIN | PollEvents.POLLHUP | PollEvents.POLLERR)) != 0 && checkRead)
            {
                resIn[wordIndex] |= mask;
                ready++;
            }

            if ((revents & (PollEvents.POLLOUT | PollEvents.POLLERR)) != 0 && checkWrite)
            {
                resOut[wordIndex] |= mask;
                ready++;
            }

            if ((revents & PollEvents.POLLPRI) != 0 && checkEx)
            {
                resEx[wordIndex] |= mask;
                ready++;
            }
#endif
#if FIBER_NATIVE_KERNEL
            }
            finally { file.Close(); }
#endif
        }

        return ready;
    }

    private static void WriteSelectResults(Engine engine, ulong inp, ulong outp, ulong exp,
        uint[] resIn, uint[] resOut, uint[] resEx)
    {
        if (inp != 0) WriteSpan(engine, inp, resIn);
        if (outp != 0) WriteSpan(engine, outp, resOut);
        if (exp != 0) WriteSpan(engine, exp, resEx);
    }

    private static int ScanPoll(SyscallManager sm, Engine engine, ulong fdsAddr, uint nfds, FiberTask? task)
    {
        return ScanPoll(engine, sm.FDs, fdsAddr, nfds, task);
    }

    private static int ScanPoll(Engine engine, DescriptorView fds, ulong fdsAddr, uint nfds,
        FiberTask? task)
    {
        var readyCount = 0;
        var sizeOfPollfd = Marshal.SizeOf<Pollfd>();

        for (uint i = 0; i < nfds; i++)
        {
            var itemAddr = fdsAddr + (ulong)i * (uint)sizeOfPollfd;
            Pollfd pfd;
            pfd = ReadStruct<Pollfd>(engine, itemAddr);
            pfd.Revents = 0;

            if (pfd.Fd >= 0)
            {
#if FIBER_NATIVE_KERNEL
                var file = SharedFdTable.PinView(fds, pfd.Fd);
                if (file != null)
                {
                    try
                    {
#else
                if (fds.TryGetValue(pfd.Fd, out var file))
                {
#endif
                    var revents = file.IoInode switch
                    {
                        SignalFdInode signalfd when task != null => signalfd.Poll(task, pfd.Events),
                        ITaskPollSource taskPollSource when task != null => taskPollSource.Poll(file, task, pfd.Events),
                        _ => file.IoInode!.Poll(file, pfd.Events)
                    };
#if FIBER_NATIVE_KERNEL
                    revents = NativeFdPolicy.Poll(pfd.Fd, true, pfd.Events, revents);
#else
                    revents &= (short)(pfd.Events | PollEvents.POLLERR | PollEvents.POLLHUP | PollEvents.POLLNVAL);
#endif
                    Logger.LogTraceDeferred("[ScanPoll] FD={Fd} Events={Events} Revents={Revents} Type={Type}", $"{pfd.Fd}{pfd.Events}{revents}{file.OpenedInode!.GetType().Name}");

                    if (revents != 0)
                    {
                        pfd.Revents = revents;
                        readyCount++;
                    }
#if FIBER_NATIVE_KERNEL
                    }
                    finally { file.Close(); }
#endif
                }
                else
                {
                    Logger.LogTraceDeferred("[ScanPoll] FD={Fd} (INVALID)", $"{pfd.Fd}");
#if FIBER_NATIVE_KERNEL
                    pfd.Revents = NativeFdPolicy.Poll(pfd.Fd, false, pfd.Events, 0);
#else
                    pfd.Revents = PollEvents.POLLNVAL;
#endif
                    readyCount++;
                }
            }
            else
            {
                Logger.LogTraceDeferred("[ScanPoll] FD={Fd} (IGNORED)", $"{pfd.Fd}");
            }

            WriteStruct(engine, itemAddr, pfd);
        }

        return readyCount;
    }

    // --- Memory Helpers ---
    private static unsafe T ReadStruct<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors |
                                    DynamicallyAccessedMemberTypes.NonPublicConstructors)]
        T>(Engine engine, ulong addr) where T : struct
    {
        var size = Marshal.SizeOf<T>();
        var buf = new byte[size];
        if (!engine.CopyFromUser(addr, buf))
            throw new InvalidOperationException($"EFAULT: Failed to read struct {typeof(T).Name} from 0x{addr:x}");

        fixed (byte* pBuf = buf)
        {
            return Marshal.PtrToStructure<T>((IntPtr)pBuf);
        }
    }

    private static unsafe void WriteStruct<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors |
                                    DynamicallyAccessedMemberTypes.NonPublicConstructors)]
        T>(Engine engine, ulong addr, T val) where T : struct
    {
        var size = Marshal.SizeOf<T>();
        var buf = new byte[size];
        fixed (byte* pBuf = buf)
        {
            Marshal.StructureToPtr(val, (IntPtr)pBuf, false);
        }

        if (!engine.CopyToUser(addr, buf))
            throw new InvalidOperationException($"EFAULT: Failed to write struct {typeof(T).Name} to 0x{addr:x}");
    }

    private static void ReadSpan(Engine engine, ulong addr, uint[] dest)
    {
        var bytes = dest.Length * 4;
        var buf = new byte[bytes];
        if (!engine.CopyFromUser(addr, buf))
            throw new InvalidOperationException($"EFAULT: Failed to read span from 0x{addr:x}");
        Buffer.BlockCopy(buf, 0, dest, 0, bytes);
    }

    private static void WriteSpan(Engine engine, ulong addr, uint[] src)
    {
        var bytes = src.Length * 4;
        var buf = new byte[bytes];
        Buffer.BlockCopy(src, 0, buf, 0, bytes);
        if (!engine.CopyToUser(addr, buf))
            throw new InvalidOperationException($"EFAULT: Failed to write span to 0x{addr:x}");
    }

#if FIBER_NATIVE_KERNEL
    private sealed class PinnedWaitRegistration(IDisposable inner, LinuxFile file) : IDisposable
    {
        private IDisposable? _inner = inner;
        private LinuxFile? _file = file;
        public void Dispose()
        {
            Interlocked.Exchange(ref _inner, null)?.Dispose();
            Interlocked.Exchange(ref _file, null)?.Close();
        }
    }
#endif

    // --- Awaiters ---

    public readonly struct SelectAwaitable
    {
        private readonly SelectAwaitState _state;

        public SelectAwaitable(FiberTask task, DescriptorView fds, int n, ulong inp, ulong outp, ulong exp,
            long timeoutMs)
        {
            _state = new SelectAwaitState(task, fds, n, inp, outp, exp, timeoutMs);
        }

        public SelectAwaiter GetAwaiter()
        {
            return new SelectAwaiter(_state);
        }
    }

    public readonly struct SelectAwaiter : INotifyCompletion
    {
        private readonly SelectAwaitState _state;

        internal SelectAwaiter(SelectAwaitState engine)
        {
            _state = engine;
        }

        public bool IsCompleted => false;

        public void OnCompleted(Action continuation)
        {
            _state.OnCompleted(continuation);
        }

        public int GetResult()
        {
            return _state.GetResult();
        }
    }

    internal sealed class SelectAwaitState
    {
        private readonly ulong _exp;
        private readonly DescriptorView _fds;
        private readonly ulong _inp;
        private readonly int _n;
        private readonly ulong _outp;
        private readonly FiberTask _task;
        private readonly long _timeoutMs;
        private readonly List<IDisposable> _waitRegistrations = [];
        private bool _completed;
        private Action? _continuation;
        private bool _hasTimedOut;
        private TaskAsyncOperationHandle? _operation;
        private int _reschedulePending;
        private int _result;
        private Timer? _timer;
        private FiberTask.WaitToken? _token;

        public SelectAwaitState(FiberTask task, DescriptorView fds, int n, ulong inp, ulong outp, ulong exp,
            long timeoutMs)
        {
            _task = task;
            _fds = fds;
            _n = n;
            _inp = inp;
            _outp = outp;
            _exp = exp;
            _timeoutMs = timeoutMs;
        }

        public void OnCompleted(Action continuation)
        {
            _continuation = continuation;
            _token = _task.BeginWaitToken();
            if (!_task.TryEnterAsyncOperation(_token, out var operation) || operation == null)
                return;
            _operation = operation;
            _operation.TryInitialize(continuation);
            if (_timeoutMs > 0)
            {
                _timer = _task.CommonKernel.ScheduleTimer(_timeoutMs, OnTimeout);
                _operation.TryAddRegistration(TaskAsyncRegistration.From(_timer));
            }

            DoPoll();

            if (!_completed)
                _task.ArmInterruptingSignalSafetyNet(_token, OnSignal);
        }

        public int GetResult()
        {
            ClearWaitRegistrations();
            if (_token != null) _task.CompleteWaitToken(_token);
            return _result;
        }

        private void ScheduleRePoll()
        {
            if (Interlocked.Exchange(ref _reschedulePending, 1) == 0)
                _task.CommonKernel.ScheduleContinuation(OnRePollScheduled, _task);
        }

        private void OnTimeout()
        {
            _hasTimedOut = true;
            ScheduleRePoll();
        }

        private void OnSignal()
        {
            _result = -(int)Errno.ERESTARTSYS;
            _completed = true;
            _operation?.TryComplete(WakeReason.Signal);
        }

        private void OnRePollScheduled()
        {
            _reschedulePending = 0;
            DoPoll();
        }

        private void DoPoll()
        {
            if (_completed) return;
            ClearWaitRegistrations();

            if (_task.HasInterruptingPendingSignal())
            {
                _timer?.Cancel();
                _result = -(int)Errno.ERESTARTSYS;
                _completed = true;
                _operation?.TryComplete(WakeReason.Signal);
                return;
            }

            var ready = ScanSelect(_task.CPU, _fds, _n, _inp, _outp, _exp, _task,
                out var resIn, out var resOut, out var resEx);
            if (ready != 0)
            {
                _timer?.Cancel();
                if (ready > 0) WriteSelectResults(_task.CPU, _inp, _outp, _exp, resIn, resOut, resEx);
                _result = ready;
                _completed = true;
                _operation?.TryComplete(WakeReason.Event);
                return;
            }

            if (_hasTimedOut)
            {
                WriteSelectResults(_task.CPU, _inp, _outp, _exp, resIn, resOut, resEx);
                _result = 0; // Timeout
                _completed = true;
                _operation?.TryComplete(WakeReason.Timer);
                return;
            }

            RegisterWaits();
        }

        private void RegisterWaits()
        {
            if (_token == null) return;
            var intCount = SelectIntCount(_task.CPU, _n);

            var inSets = new uint[intCount];
            var outSets = new uint[intCount];
            var exSets = new uint[intCount];

            if (_inp != 0) ReadSpan(_task.CPU, _inp, inSets);
            if (_outp != 0) ReadSpan(_task.CPU, _outp, outSets);
            if (_exp != 0) ReadSpan(_task.CPU, _exp, exSets);

#if FIBER_NATIVE_KERNEL
            for (var next = 0; ; )
            {
                var i = NativeFdPolicy.SelectNext(inSets, outSets, exSets, next, _n, out var requested);
                if (i < 0) break;
                next = i + 1;
#else
            for (var i = 0; i < _n; i++)
            {
                var wordIndex = i / NFDBITS;
                var bitIndex = i % NFDBITS;
                var mask = 1u << bitIndex;

                var checkRead = (inSets[wordIndex] & mask) != 0;
                var checkWrite = (outSets[wordIndex] & mask) != 0;
                var checkEx = (exSets[wordIndex] & mask) != 0;

                if (!checkRead && !checkWrite && !checkEx) continue;

#endif
#if FIBER_NATIVE_KERNEL
                var file = SharedFdTable.PinView(_fds, i);
                if (file != null)
                {
                    var pinTransferred = false;
                    try
                    {
#else
                if (_fds.TryGetValue(i, out var file))
                {
#endif
#if FIBER_NATIVE_KERNEL
                    var events = NativeFdPolicy.Interest(requested);
#else
                    short events = 0;
                    if (checkRead) events |= PollEvents.POLLIN;
                    if (checkWrite) events |= PollEvents.POLLOUT;
                    if (checkEx) events |= PollEvents.POLLPRI;
#endif

                    if (events != 0)
                    {
                        var dispatcher = new SchedulerReadyDispatcher(_task.CommonKernel);
                        IDisposable? registration;
                        if (file.OpenedInode is SignalFdInode signalfd)
                            registration = signalfd.RegisterWaitHandle(_task, ScheduleRePoll, events);
                        else if (file.IoInode is ITaskWaitSource taskWaitSource)
                            registration = taskWaitSource.RegisterWaitHandle(file, _task, ScheduleRePoll, events);
                        else if (file.IoInode is IDispatcherWaitSource dispatcherWaitSource)
                            registration =
                                dispatcherWaitSource.RegisterWaitHandle(file, dispatcher, ScheduleRePoll, events);
                        else
                            registration = file.IoInode!.RegisterWaitHandle(file, ScheduleRePoll, events);
                        if (registration != null)
                        {
#if FIBER_NATIVE_KERNEL
                            registration = new PinnedWaitRegistration(registration, file);
                            pinTransferred = true;
#endif
                            _waitRegistrations.Add(registration);
                            _operation?.TryAddRegistration(TaskAsyncRegistration.From(registration));
                        }
                    }
#if FIBER_NATIVE_KERNEL
                    }
                    finally { if (!pinTransferred) file.Close(); }
#endif
                }
            }
        }

        private void ClearWaitRegistrations()
        {
            if (_waitRegistrations.Count == 0) return;
            foreach (var registration in _waitRegistrations) registration.Dispose();
            _waitRegistrations.Clear();
        }
    }

    public readonly struct PollAwaitable
    {
        private readonly PollAwaitState _state;

        public PollAwaitable(FiberTask task, DescriptorView fds, ulong fdsAddr, uint nfds, int timeoutMs)
        {
            _state = new PollAwaitState(task, fds, fdsAddr, nfds, timeoutMs);
        }

        public PollAwaiter GetAwaiter()
        {
            return new PollAwaiter(_state);
        }
    }

    public readonly struct PollAwaiter : INotifyCompletion
    {
        private readonly PollAwaitState _state;

        internal PollAwaiter(PollAwaitState engine)
        {
            _state = engine;
        }

        public bool IsCompleted => false;

        public void OnCompleted(Action continuation)
        {
            _state.OnCompleted(continuation);
        }

        public int GetResult()
        {
            return _state.GetResult();
        }
    }

    internal sealed class PollAwaitState
    {
        private readonly DescriptorView _fds;
        private readonly ulong _fdsAddr;
        private readonly uint _nfds;
        private readonly FiberTask _task;
        private readonly int _timeoutMs;
        private readonly List<IDisposable> _waitRegistrations = [];
        private bool _completed;
        private Action? _continuation;
        private bool _hasTimedOut;
        private TaskAsyncOperationHandle? _operation;
        private int _reschedulePending;
        private int _result;
        private Timer? _timer;
        private FiberTask.WaitToken? _token;

        public PollAwaitState(FiberTask task, DescriptorView fds, ulong fdsAddr, uint nfds, int timeoutMs)
        {
            _task = task;
            _fds = fds;
            _fdsAddr = fdsAddr;
            _nfds = nfds;
            _timeoutMs = timeoutMs;
        }

        public void OnCompleted(Action continuation)
        {
            _continuation = continuation;
            _token = _task.BeginWaitToken();
            if (!_task.TryEnterAsyncOperation(_token, out var operation) || operation == null)
                return;
            _operation = operation;
            _operation.TryInitialize(continuation);
            if (_timeoutMs > 0)
            {
                _timer = _task.CommonKernel.ScheduleTimer(_timeoutMs, OnTimeout);
                _operation.TryAddRegistration(TaskAsyncRegistration.From(_timer));
            }

            DoPoll();

            if (!_completed)
                _task.ArmInterruptingSignalSafetyNet(_token, OnSignal);
        }

        public int GetResult()
        {
            ClearWaitRegistrations();
            if (_token != null) _task.CompleteWaitToken(_token);
            return _result;
        }

        private void ScheduleRePoll()
        {
            if (Interlocked.Exchange(ref _reschedulePending, 1) == 0)
                _task.CommonKernel.ScheduleContinuation(OnRePollScheduled, _task);
        }

        private void OnTimeout()
        {
            _hasTimedOut = true;
            ScheduleRePoll();
        }

        private void OnSignal()
        {
            _result = -(int)Errno.ERESTARTSYS;
            _completed = true;
            _operation?.TryComplete(WakeReason.Signal);
        }

        private void OnRePollScheduled()
        {
            _reschedulePending = 0;
            DoPoll();
        }

        private void DoPoll()
        {
            if (_completed) return;
            ClearWaitRegistrations();

            if (_task.HasInterruptingPendingSignal())
            {
                _timer?.Cancel();
                _result = -(int)Errno.ERESTARTSYS;
                _completed = true;
                _operation?.TryComplete(WakeReason.Signal);
                return;
            }

            var ready = ScanPoll(_task.CPU, _fds, _fdsAddr, _nfds, _task);
            if (ready > 0)
            {
                _timer?.Cancel();
                _result = ready;
                _completed = true;
                _operation?.TryComplete(WakeReason.Event);
                return;
            }

            if (_hasTimedOut)
            {
                _result = 0;
                _completed = true;
                _operation?.TryComplete(WakeReason.Timer);
                return;
            }

            RegisterWaits();
        }

        private void RegisterWaits()
        {
            var sizeOfPollfd = Marshal.SizeOf<Pollfd>();

            for (uint i = 0; i < _nfds; i++)
            {
                var itemAddr = _fdsAddr + (ulong)i * (uint)sizeOfPollfd;
                var pfd = ReadStruct<Pollfd>(_task.CPU, itemAddr);
#if FIBER_NATIVE_KERNEL
                var file = pfd.Fd >= 0 ? SharedFdTable.PinView(_fds, pfd.Fd) : null;
                if (file != null)
                {
                    var pinTransferred = false;
                    try
                    {
#else
                if (pfd.Fd >= 0 && _fds.TryGetValue(pfd.Fd, out var file))
                {
#endif
                    var dispatcher = new SchedulerReadyDispatcher(_task.CommonKernel);
                    IDisposable? registration;
                    if (file.OpenedInode is SignalFdInode signalfd)
                        registration = signalfd.RegisterWaitHandle(_task, ScheduleRePoll, pfd.Events);
                    else if (file.IoInode is ITaskWaitSource taskWaitSource)
                        registration = taskWaitSource.RegisterWaitHandle(file, _task, ScheduleRePoll, pfd.Events);
                    else if (file.IoInode is IDispatcherWaitSource dispatcherWaitSource)
                        registration = dispatcherWaitSource.RegisterWaitHandle(file, dispatcher, ScheduleRePoll,
                            pfd.Events);
                    else
                        registration = file.IoInode!.RegisterWaitHandle(file, ScheduleRePoll, pfd.Events);
                    if (registration != null)
                    {
#if FIBER_NATIVE_KERNEL
                        registration = new PinnedWaitRegistration(registration, file);
                        pinTransferred = true;
#endif
                        _waitRegistrations.Add(registration);
                        _operation?.TryAddRegistration(TaskAsyncRegistration.From(registration));
                    }
#if FIBER_NATIVE_KERNEL
                    }
                    finally { if (!pinTransferred) file.Close(); }
#endif
                }
            }
        }

        private void ClearWaitRegistrations()
        {
            if (_waitRegistrations.Count == 0) return;
            foreach (var registration in _waitRegistrations) registration.Dispose();
            _waitRegistrations.Clear();
        }
    }
}
