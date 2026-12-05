using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Core.Net;
using Fiberish.Native;
using Fiberish.VFS;
using Microsoft.Extensions.Logging.Abstractions;
using Podish.Core;
using Podish.Core.Graphics;

if (args.Length != 2)
{
    Console.Error.WriteLine("Usage: GeneratedGlesWireHost ROOTFS RUNTIME_DIR");
    return 2;
}

var root = Path.GetFullPath(args[0]);
var runtimeDir = Path.GetFullPath(args[1]);
Directory.CreateDirectory(runtimeDir);
var observed = new WireState();
var service = new ContainerRuntimeService(NullLogger.Instance, NullLoggerFactory.Instance);
int result = await service.RunAsync(new ContainerRunRequest
{
    RootfsPath = root,
    RootfsMode = true,
    Exe = "/probe",
    ContainerId = "generated-gles-wire-oracle",
    Image = "test:generated-gles",
    ContainerDir = runtimeDir,
    LogDriver = ContainerLogDriver.None,
    EventStore = new ContainerEventStore(Path.Combine(runtimeDir, "events.jsonl")),
    NetworkMode = NetworkMode.Host,
    EnableHostConsoleInput = false,
    EnableWaylandServer = true,
    ConfigureVirtualDaemons = (runtime, _, _, _) =>
    {
        GeneratedGlesLibraries.MountAarch64(runtime.Syscalls, exposeVendorDependency: true);
        runtime.Syscalls.RegisterVirtualCharacterDevice("podish-gles", sb => new WireInode(sb, observed));
    }
});
if (result != 0) return result;
if (observed.Failed || observed.Calls != 15 || observed.Opened != 2 || observed.Released != 2)
{
    Console.Error.WriteLine($"Wire oracle failed: calls={observed.Calls} opened={observed.Opened} released={observed.Released}");
    return 1;
}
Console.WriteLine("PASS: actual Bionic linker, 15 AAPCS64 GLES wire calls, fork-safe descriptor lifetimes");
return 0;

sealed class WireState
{
    internal int Calls, Opened, Released;
    internal bool Failed;
}

sealed class WireInode : Inode
{
    private readonly WireState _state;
    private sealed class Session
    {
        internal readonly GuestGraphicsStringCache Strings = new();
        internal ulong Mapped;
        internal Process? Owner;
    }
    private Session? _parent;

    internal WireInode(SuperBlock sb, WireState state)
    {
        _state = state;
        SuperBlock = sb;
        Type = InodeType.CharDev;
        Ino = 0x5047;
        Mode = 0x1b6;
        Rdev = 0xf000;
        SetInitialLinkCount(1, "GLES test wire oracle");
    }

    public override void Open(LinuxFile file)
    {
        base.Open(file);
        _state.Opened++;
        file.PrivateData = new Session();
    }

    public override void Release(LinuxFile file)
    {
        _state.Released++;
        if (file.PrivateData is Session session) session.Strings.Dispose();
        base.Release(file);
    }

    public override int Ioctl(LinuxFile file, FiberTask task, uint request, ulong address)
    {
        if (file.PrivateData is not Session session) return Fail("session");
        session.Owner ??= task.Process;
        if (!ReferenceEquals(session.Owner, task.Process)) return Fail("fork reused parent session");
        Span<ulong> frame = stackalloc ulong[12];
        if (request != 0xc0605047 || !task.CPU.CopyFromUser(address, MemoryMarshal.AsBytes(frame)))
            return Fail("request/frame");
        int i = _state.Calls++;
        ReadOnlySpan<ulong> a = frame[1..];
        int result;
        switch (i)
        {
            case 0:
                _parent = session;
                if (frame[0] != 80 || !a[..4].SequenceEqual([0x3e800000UL, 0xbf000000UL, 0x3f400000UL, 0x3f800000UL]))
                    return Fail("four FP register words");
                result = 0;
                break;
            case 1:
                if (frame[0] != 169 || !a[..8].SequenceEqual([0xde1UL, 0UL, 0x1908UL, 1UL, 1UL, 0UL, 0x1908UL, 0x1401UL]))
                    return Fail("TexImage2D scalar words");
                Span<byte> texel = stackalloc byte[4];
                if (!task.CPU.CopyFromUser(a[8], texel) || !texel.SequenceEqual("\x01\x02\x03\x04"u8))
                    return Fail("stack-spilled pointer");
                result = 0;
                break;
            case 2:
                if (frame[0] != 279 || !a[..4].SequenceEqual([0x123456789UL, 1UL, 0x89abcdefUL, 0x01234567UL]))
                    return Fail("wide timeout / opaque argument");
                result = 0x911c; // GL_CONDITION_SATISFIED
                break;
            case 3:
                if (frame[0] != 76 || a[0] != 0x8892 || a[1] != 0x100000008UL || a[2] != 0 || a[3] != 0x88e4)
                    return Fail("64-bit size");
                result = 0;
                break;
            case 4:
                if (frame[0] != 232 || !a[..4].SequenceEqual([0x8892UL, 0x100000002UL, 4UL, 2UL]))
                    return Fail("map buffer ABI");
                // The mapping itself is supplied by the test driver, never a host pointer.
                session.Mapped = session.Strings.Store(task, 2, 0, 0, false, "m\0"u8);
                if (session.Mapped == 0 || !task.CPU.CopyToUser(a[4], MemoryMarshal.AsBytes(new ReadOnlySpan<ulong>(in session.Mapped))))
                    return Fail("map result");
                result = 0;
                break;
            case 5:
                if (frame[0] != 221 || a[0] != 0x8892 || a[1] != 0x88bd ||
                    !task.CPU.CopyToUser(a[2], MemoryMarshal.AsBytes(new ReadOnlySpan<ulong>(in session.Mapped))))
                    return Fail("buffer pointer query");
                result = 0;
                break;
            case 6:
                if (frame[0] != 233 || !a[..3].SequenceEqual([0x8892UL, 0UL, 4UL]))
                    return Fail("flush ABI");
                result = 0;
                break;
            case 7:
                if (frame[0] != 220 || a[0] != 0x8892) return Fail("unmap ABI");
                result = 1;
                break;
            case 8:
                if (frame[0] != 145 || a[0] != 77) return Fail("boolean ABI");
                result = -(int)Errno.EINVAL;
                break;
            case 9:
            case 10:
            case 14:
                if (!ReferenceEquals(session, _parent)) return Fail("parent string session");
                if (frame[0] != GeneratedGlesAbi.StringAddress || a[0] != 0x1f00 || a[1] != 0) return Fail("string ABI");
                if (!session.Strings.TryGet(task, 1, (uint)a[0], 0, false, out ulong pointer))
                    pointer = session.Strings.Store(task, 1, (uint)a[0], 0, false, "Podish oracle\0"u8);
                if (pointer == 0 || !task.CPU.CopyToUser(a[2], MemoryMarshal.AsBytes(new ReadOnlySpan<ulong>(in pointer))))
                    return Fail("string result");
                result = 0;
                break;
            case 11:
                if (frame[0] != GeneratedGlesAbi.StringIndexAddress || a[0] != 0x1f03 || a[1] != 9)
                    return Fail("indexed string ABI");
                result = -(int)Errno.EINVAL;
                break;
            case 12: // Child must reopen, not use the inherited parent descriptor.
                if (ReferenceEquals(session, _parent) || frame[0] != 80 || a[0] != 0x3f000000)
                    return Fail("child reopened descriptor");
                result = 0;
                break;
            case 13: // Parent retains its original open file and returned strings.
                if (!ReferenceEquals(session, _parent) || frame[0] != 80 || a[0] != 0x3f400000)
                    return Fail("parent retained descriptor");
                result = 0;
                break;
            default:
                return Fail("unexpected operation");
        }
        frame[1] = unchecked((ulong)(long)result);
        return task.CPU.CopyToUser(address + 8, MemoryMarshal.AsBytes(frame.Slice(1, 1))) ? 0 : Fail("result write");
    }

    private int Fail(string message)
    {
        _state.Failed = true;
        Console.Error.WriteLine("Wire mismatch: " + message);
        return -(int)Errno.EINVAL;
    }
}
