using Fiberish.Syscalls;

using System.Text.Json;
using System.Text.Json.Serialization;
using Fiberish.Cpu.Native;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.X86.Native;
using Fiberish.VFS;

namespace Fiberish.Core;

/// <summary>A detached CPU and supported private mappings, not a process checkpoint.</summary>
public sealed class EngineSnapshot
{
    public int Version { get; set; } = 1;
    [JsonIgnore] internal int PrivateBackingVersionOffset => Version == 2 ? EngineSnapshotCodec.PrivateBackingVersionOffset : 0;
    public GuestArchitecture Architecture { get; set; }
    public GuestAddressSpaceLayout? Layout { get; set; }
    public ulong[] Registers { get; set; } = [];
    public byte[] FloatingPoint { get; set; } = [];
    public uint[] Segments { get; set; } = [];
    public uint Flags { get; set; }
    public ushort Fcw { get; set; }
    public ushort Fsw { get; set; }
    public ushort Ftw { get; set; }
    public uint Mxcsr { get; set; }
    public List<EngineSnapshotMapping> Mappings { get; set; } = [];
    public List<HostfsFileSnapshot> Files { get; set; } = [];

    public void Write(Stream destination) => JsonSerializer.Serialize(destination, this, EngineSnapshotJsonContext.Default.EngineSnapshot);
    public static EngineSnapshot Read(Stream source) =>
        JsonSerializer.Deserialize(source, EngineSnapshotJsonContext.Default.EngineSnapshot) ?? throw new InvalidDataException("Empty engine snapshot.");
}

public sealed class EngineSnapshotMapping
{
    public ulong Start { get; set; }
    public int? FileId { get; set; }
    public long Offset { get; set; }
    public Protection Protection { get; set; }
    public MapFlags Flags { get; set; }
    public string Name { get; set; } = "";
    public bool DontFork { get; set; }
    public bool WipeOnFork { get; set; }
    public bool LockOnFault { get; set; }
    public ulong GrowDownLimit { get; set; }
    public ulong GrowDownGuardGap { get; set; }
    public ulong Length { get; set; }
    public int? AnonRootId { get; set; }
    public ulong? AnonPageOffset { get; set; }
    public ulong SyntheticZeroStart { get; set; }
    public ulong SyntheticZeroEnd { get; set; }
    public List<ulong> ResidentExecutablePages { get; set; } = [];
    public List<EngineSnapshotPage> Pages { get; set; } = [];
}

public sealed class EngineSnapshotPage
{
    public ulong Offset { get; set; }
    public byte[] Data { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int? BackingId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Zero { get; set; }
}

[JsonSerializable(typeof(EngineSnapshot))]
internal partial class EngineSnapshotJsonContext : JsonSerializerContext;

/// <summary>
/// Snapshot of a detached, quiescent engine and private anonymous or Hostfs mappings.
/// The caller must ensure no thread is running or changing either object. This does
/// not capture tasks, process state, file descriptors, timers, or host resources.
/// </summary>
public static class EngineSnapshotCodec
{
    internal const int PrivateBackingVersionOffset = 8388608;
    private const long MaximumBytes = 256L * 1024 * 1024;
    private static void CheckAbi()
    {
        if (X86Native.SnapshotAbiVersion() != 1) throw new NotSupportedException("Native CPU snapshot ABI mismatch.");
    }

    public static EngineSnapshot Capture(Engine engine, VMAManager memory) => CaptureCore(engine, memory, null, 1);

    internal static EngineSnapshot CaptureForTask(Engine engine, VMAManager memory, FileGraphCaptureContext graph, int attachmentCount = 1)
        => CaptureCore(engine, memory, graph, attachmentCount);

    private static unsafe EngineSnapshot CaptureCore(Engine engine, VMAManager memory, FileGraphCaptureContext? graph, int attachmentCount)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(memory);
        if (graph == null && engine.Owner != null) throw new NotSupportedException("Only detached engines can be captured; process and scheduler state are not supported.");
        if (!ReferenceEquals(engine.MemoryContext, memory.MemoryContext)) throw new ArgumentException("Engine and memory must share a context.");
        if (memory.GetSharedRefCount() != 1 || engine.CurrentMmuAttachmentCount != attachmentCount)
            throw new NotSupportedException("Shared address spaces are not supported.");
        if ((graph == null && memory.Layout != null) || memory.LockFutureMappings || memory.LockFutureOnFault)
            throw new NotSupportedException("Address-space layout and memory locking are not supported.");
        long total = 0;
        foreach (var vma in memory.VMAs)
        {
            if (vma.IsDeviceStaging)
                throw new NotSupportedException("Native GPU device staging mappings cannot be checkpointed.");
            bool shared = (vma.Flags & MapFlags.Shared) != 0;
            if (!shared && (vma.File?.MmapIoFile ?? vma.File)?.OpenedInode is ILostDeviceMappingSnapshot)
                throw new NotSupportedException("Private native GPU mappings cannot be checkpointed.");
            bool sharedBacking = graph != null && shared && vma.FileMapping != null &&
                graph.IsSharedBacking(vma.File) &&
                vma.VmAnonVma == null && !vma.HasSyntheticZeroRange;
            if (sharedBacking && graph!.IsImmutableSharedBacking(vma.File) && (vma.Perms & Protection.Write) != 0)
                throw new NotSupportedException("Writable shared immutable-layer mappings are not checkpointable.");
            if (shared && !sharedBacking)
            {
                var path = vma.File != null && vma.File.TryGetGuestPath(out var name) ? name : vma.Name;
                throw new NotSupportedException($"Unsupported shared mapping in PID {(engine.Owner as FiberTask)?.PID} " +
                    $"at 0x{vma.Start:x} {path} (inode={vma.File?.OpenedInode?.GetType().Name ?? "none"}, " +
                    $"backing={vma.BackingInode?.GetType().Name ?? "none"}, permissions={vma.Perms}).");
            }
            if ((vma.Flags & (MapFlags.Shared | MapFlags.Private)) != (sharedBacking ? MapFlags.Shared : MapFlags.Private) ||
                (vma.FileMapping == null && ((vma.Flags & MapFlags.Anonymous) == 0 || !memory.MemoryContext.IsZeroAddressSpace(vma.VmMapping))) ||
                (vma.FileMapping != null && ((vma.Flags & MapFlags.Anonymous) != 0 || (graph == null && (vma.Perms & Protection.Exec) != 0) || vma.Offset < 0 || (ulong)vma.Offset / 4096 != vma.VmPgoff)) ||
                (vma.Flags & MapFlags.Locked) != 0 || vma.LockOnFault || (graph == null && vma.HasSyntheticZeroRange))
                throw new NotSupportedException($"Unsupported mapping at 0x{vma.Start:x}.");

        }
        CheckAbi();
        var result = new EngineSnapshot { Version = graph == null ? 1 : 2, Architecture = engine.Architecture, Layout = memory.Layout?.Clone() };
        CaptureCpu(engine, result);
        var files = new Dictionary<LinuxFile, int>(ReferenceEqualityComparer.Instance);
        Span<byte> data = stackalloc byte[LinuxConstants.PageSize];
        foreach (var vma in memory.VMAs)
        {
            int? fileId = null;
            if (vma.File is { } mappingFile)
            {
                var file = mappingFile.MmapIoFile ?? mappingFile;
                if (graph != null) fileId = graph.Capture(file);
                else if (!files.TryGetValue(file, out var id))
                {
                    id = result.Files.Count;
                    try { result.Files.Add(HostfsSnapshotCodec.Capture(file)); }
                    catch (ArgumentException e) { throw new NotSupportedException("Only Hostfs file mappings are supported.", e); }
                    files.Add(file, id);
                }
                if (graph == null) fileId = files[file];
            }
            var mapping = new EngineSnapshotMapping { Start = vma.Start, Length = vma.Length, FileId = fileId, Offset = vma.Offset, Protection = vma.Perms, Flags = vma.Flags,
                Name = vma.Name, DontFork = vma.DontFork, WipeOnFork = vma.WipeOnFork, LockOnFault = vma.LockOnFault,
                GrowDownLimit = vma.GrowDownLimit, GrowDownGuardGap = vma.GrowDownGuardGap,
                SyntheticZeroStart = vma.SyntheticZeroStart, SyntheticZeroEnd = vma.SyntheticZeroEnd,
                AnonRootId = graph != null && vma.VmAnonVma != null ? graph.CaptureAnonRoot(vma.VmAnonVma.Root) : null,
                AnonPageOffset = graph != null ? vma.VmPgoff : null };
            var indices = new HashSet<ulong>();
            if (vma.VmAnonVma != null)
                foreach (var page in vma.VmAnonVma.SnapshotPageStates())
                {
                    if (page.PageIndex < vma.VmPgoff) continue;
                    var offset = ((ulong)page.PageIndex - vma.VmPgoff) * 4096;
                    if (offset < vma.Length) indices.Add(vma.Start + offset);
                }
            memory.PageMapping.VisitMappedPages(vma.Start, vma.End, (address, binding) =>
            {
                if (fileId == null || binding.OwnerKind == MappedPageOwnerKind.AnonVma)
                    indices.Add(address);
                else if ((vma.Perms & Protection.Exec) != 0)
                    mapping.ResidentExecutablePages.Add(address - vma.Start);
            });
            foreach (var address in indices.Order())
            {
                if ((vma.Flags & MapFlags.Shared) != 0)
                    throw new NotSupportedException("A restored shared-memory mapping cannot contain private pages.");
                total = checked(total + 4096);
                if (total > MaximumBytes) throw new NotSupportedException("Snapshot exceeds 256 MiB of resident pages.");
                var offset = address - vma.Start;
                var pointer = vma.VmAnonVma?.PeekPage(vma.GetPageIndex(address)) ?? IntPtr.Zero;
                if (graph != null && pointer != IntPtr.Zero)
                {
                    var id = graph.CapturePrivatePage(pointer);
                    mapping.Pages.Add(id == 0 ? new EngineSnapshotPage { Offset = offset, Zero = true } :
                        new EngineSnapshotPage { Offset = offset, BackingId = id });
                }
                else
                {
                    if (!memory.AccessPtraceWord(engine, address, data, false))
                        throw new IOException($"Cannot read page at 0x{address:x}.");
                    // Keep residency and override file contents while sharing one zero backing.
                    mapping.Pages.Add(graph != null && data.IndexOfAnyExcept((byte)0) < 0
                        ? new EngineSnapshotPage { Offset = offset, Zero = true }
                        : new EngineSnapshotPage { Offset = offset, Data = data.ToArray() });
                }
            }
            result.Mappings.Add(mapping);
        }
        return result;
    }

    // CPU state is separate from the address space: sibling tasks can share mappings
    // while retaining independent architectural registers.
    internal static unsafe EngineSnapshot CaptureCpu(Engine engine)
    {
        CheckAbi();
        var result = new EngineSnapshot { Architecture = engine.Architecture };
        CaptureCpu(engine, result);
        return result;
    }

    private static unsafe void CaptureCpu(Engine engine, EngineSnapshot result)
    {
        if (engine.IsAArch64)
        {
            int[] slots = [.. Enumerable.Range(0, 37), .. Enumerable.Range(38, 5), .. Enumerable.Range(64, 64)];
            result.Registers = slots.Select(i => AArch64Native.Read(engine.State, i)).ToArray();
        }
        else
        {
            result.Registers = Enumerable.Range(0, 14).Select(i => (ulong)X86Native.RegRead(engine.State, i)).ToArray();
            result.Flags = engine.Eflags;
            result.Segments = Enumerable.Range(0, 6).Select(i => engine.GetSegBase((Seg)i)).ToArray();
            result.Fcw = X86Native.GetFCW(engine.State); result.Fsw = X86Native.GetFSW(engine.State);
            result.Ftw = X86Native.GetFTW(engine.State); result.Mxcsr = X86Native.GetMXCSR(engine.State);
            result.FloatingPoint = new byte[8 * 10 + 8 * 16];
            fixed (byte* bytes = result.FloatingPoint)
                for (var i = 0; i < 8; i++) { X86Native.ReadFPUReg(engine.State, i, bytes + i * 10); X86Native.ReadXMM(engine.State, i, bytes + 80 + i * 16); }
            // EIP is distinct from the GPRs.
            result.Registers = [.. result.Registers, engine.Eip];
        }
    }

    private static IEnumerable<EngineSnapshotMapping> OrderedMappings(List<EngineSnapshotMapping> mappings, ulong limit)
    {
#if FIBER_NATIVE_KERNEL
        using var plan = new NativeRestoreMm();
        for (var i = 0; i < mappings.Count; i++) plan.Add(mappings[i].Start, mappings[i].Length, i);
        var order = plan.Order(mappings.Count, limit);
        var result = new EngineSnapshotMapping[order.Length];
        for (var i = 0; i < order.Length; i++) result[i] = mappings[order[i]];
        return result;
#else
        return mappings.OrderBy(m => m.Start);
#endif
    }

    /// <summary>Creates a new bare runtime. Dispose it on completion. No process or scheduler is created.
    /// A Hostfs mapping needs a resolver that supplies the restored mount context or a matching path location.</summary>
    public static KernelRuntime Restore(EngineSnapshot snapshot, Func<KernelRuntime, HostfsFileSnapshot, PathLocation>? resolveFile = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Version != 1 || snapshot.Registers == null || snapshot.Mappings == null || snapshot.Files == null || snapshot.Segments == null || snapshot.FloatingPoint == null)
            throw new InvalidDataException("Invalid engine snapshot.");
        if (snapshot.Architecture is not (GuestArchitecture.I386 or GuestArchitecture.AArch64) ||
            (snapshot.Architecture == GuestArchitecture.I386 && (snapshot.Registers.Length != 15 || snapshot.Segments.Length != 6 || snapshot.FloatingPoint.Length != 208 || snapshot.Registers.Any(x => x > uint.MaxValue))) ||
            (snapshot.Architecture == GuestArchitecture.AArch64 && (snapshot.Registers.Length != 106 || snapshot.Segments.Length != 0 || snapshot.FloatingPoint.Length != 0)))
            throw new InvalidDataException("Invalid CPU state.");
        long total = 0; ulong end = 0;
        if (snapshot.Mappings.Any(m => m == null)) throw new InvalidDataException("Null mapping.");
        foreach (var m in OrderedMappings(snapshot.Mappings, snapshot.Architecture == GuestArchitecture.I386
                     ? LinuxConstants.TaskSize32 : LinuxConstants.TaskSizeAArch64))
        {
            if (m == null || m.Pages == null || m.Name == null || m.LockOnFault || m.Length == 0 || (m.Start & 4095) != 0 || (m.Length & 4095) != 0 || m.Start < end ||
                (m.Flags & (MapFlags.Private | MapFlags.Shared | MapFlags.Locked)) != MapFlags.Private ||
                (m.FileId == null ? (m.Flags & MapFlags.Anonymous) == 0 :
                    (m.Flags & MapFlags.Anonymous) != 0 || (m.Protection & Protection.Exec) != 0 || m.FileId < 0 || m.FileId >= snapshot.Files.Count || m.Offset < 0 || (m.Offset & 4095) != 0) ||
                ((int)m.Protection & ~7) != 0)
                throw new InvalidDataException("Invalid mapping.");
            try { end = checked(m.Start + m.Length); }
            catch (OverflowException e) { throw new InvalidDataException("Mapping overflow.", e); }
            var limit = snapshot.Architecture == GuestArchitecture.I386 ? LinuxConstants.TaskSize32 : LinuxConstants.TaskSizeAArch64;
            if (end > limit) throw new InvalidDataException("Mapping outside guest address space.");
#if FIBER_NATIVE_KERNEL
            using var offsets = new NativeRestorePages(m.Length);
#else
            var offsets = new HashSet<ulong>();
#endif
            foreach (var page in m.Pages)
            {
                if (page == null || page.Data == null || page.Data.Length != 4096 || (page.Offset & 4095) != 0 || page.Offset >= m.Length || !offsets.Add(page.Offset))
                    throw new InvalidDataException("Invalid mapping page.");
                total = checked(total + 4096);
                if (total > MaximumBytes) throw new InvalidDataException("Snapshot exceeds memory limit.");
            }
        }
        foreach (var file in snapshot.Files)
            if (file == null || string.IsNullOrWhiteSpace(file.HostPath) || string.IsNullOrWhiteSpace(file.HostRoot) ||
                string.IsNullOrWhiteSpace(file.IdentityScheme) || file.Type != InodeType.File || file.Position < 0)
                throw new InvalidDataException("Invalid Hostfs file record.");
        if (snapshot.Mappings.Any(m => m.FileId != null) && resolveFile == null)
            throw new NotSupportedException("A Hostfs location resolver is required.");
        CheckAbi();
        var runtime = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        try
        {
            var engine = runtime.Engine; engine.SelectArchitecture(snapshot.Architecture);
            var files = new Dictionary<int, LinuxFile>();
            try
            {
            foreach (var m in snapshot.Mappings)
            {
                LinuxFile? file = null;
                if (m.FileId is int id)
                {
                    if (!files.TryGetValue(id, out file))
                    {
                        var state = snapshot.Files[id];
                        file = HostfsSnapshotCodec.Restore(state, resolveFile!(runtime, state));
                        files.Add(id, file);
                    }
                    file.Get(); // Mmap consumes one reference on success.
                }
                try
                {
                    var actual = runtime.Memory.Mmap(m.Start, m.Length, m.Protection, m.Flags | MapFlags.Fixed, file, m.Offset, m.Name, engine);
                    file = null; // The successful mapping owns the additional reference.
                    if (actual != m.Start) throw new InvalidDataException("Mapping address changed during restore.");
                }
                catch { file?.Close(); throw; }
                var vma = runtime.Memory.FindVmArea(m.Start)!;
                vma.DontFork = m.DontFork; vma.WipeOnFork = m.WipeOnFork; vma.LockOnFault = m.LockOnFault;
                vma.GrowDownLimit = m.GrowDownLimit; vma.GrowDownGuardGap = m.GrowDownGuardGap;
                var probe = new byte[1];
                foreach (var page in m.Pages)
                {
                    var address = m.Start + page.Offset;
                    runtime.Memory.RestoreSnapshotPrivatePage(vma, address, page.Data);
                    // Native instruction decoding expects executable resident pages to be
                    // installed before its first fetch. No bytes are changed here.
                    if ((m.Protection & Protection.Exec) != 0)
                    {
                        if (!runtime.Memory.AccessPtraceWord(engine, address, probe, false))
                            throw new IOException("Cannot install executable snapshot page.");
                    }
                }
            }
            }
            finally { foreach (var file in files.Values) file.Close(); }
            RestoreCpu(engine, snapshot);
            runtime.ClearMemoryOnDispose = true;
            return runtime;
        }
        catch { try { runtime.Memory.Clear(runtime.Engine); } finally { runtime.Dispose(); } throw; }
    }

    internal static void RestoreForTask(EngineSnapshot snapshot, KernelRuntime runtime, FileGraphRestoreContext graph)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (runtime.Memory.VMAs.Count != 0 || runtime.Engine.Owner != null)
            throw new InvalidOperationException("Restore requires an empty detached address space.");
        if (snapshot.Version is not (1 or 2) || snapshot.Registers == null || snapshot.Mappings == null || snapshot.Files == null ||
            snapshot.FloatingPoint == null || snapshot.Segments == null || snapshot.Files.Count != 0 ||
            snapshot.Architecture is not (GuestArchitecture.I386 or GuestArchitecture.AArch64) ||
            (snapshot.Architecture == GuestArchitecture.I386 && (snapshot.Registers.Length != 15 || snapshot.Segments.Length != 6 || snapshot.FloatingPoint.Length != 208 || snapshot.Registers.Any(x => x > uint.MaxValue))) ||
            (snapshot.Architecture == GuestArchitecture.AArch64 && (snapshot.Registers.Length != 106 || snapshot.Segments.Length != 0 || snapshot.FloatingPoint.Length != 0)))
            throw new InvalidDataException("Invalid checkpoint CPU state.");
        if (snapshot.Layout == null || snapshot.Layout.AuxRandomBytes == null || snapshot.Layout.AuxRandomBytes.Length != 16 ||
            snapshot.Layout.TaskSize == 0 || snapshot.Layout.TaskSize > (snapshot.Architecture == GuestArchitecture.I386 ? LinuxConstants.TaskSize32 : LinuxConstants.TaskSizeAArch64))
            throw new InvalidDataException("Invalid guest address-space layout.");
        ulong end = 0; long total = 0;
        if (snapshot.Mappings.Any(m => m == null)) throw new InvalidDataException("Null mapping.");
        foreach (var m in OrderedMappings(snapshot.Mappings, snapshot.Layout.TaskSize))
        {
            bool shared = (m.Flags & MapFlags.Shared) != 0;
            if (m.Pages == null || m.ResidentExecutablePages == null || m.Name == null || m.LockOnFault || m.Length == 0 ||
                (m.Start & 4095) != 0 || (m.Length & 4095) != 0 || m.Start < end || m.Length > snapshot.Layout.TaskSize ||
                m.Start > snapshot.Layout.TaskSize - m.Length ||
                (m.Flags & (MapFlags.Private | MapFlags.Shared | MapFlags.Locked)) != (shared ? MapFlags.Shared : MapFlags.Private) ||
                (shared && (m.FileId is not int id || !graph.IsSharedBacking(id) || m.Pages.Count != 0 ||
                    m.SyntheticZeroStart != 0 || m.SyntheticZeroEnd != 0 ||
                    (graph.IsImmutableSharedBacking(id) && (m.Protection & Protection.Write) != 0))) ||
                (m.FileId == null ? (m.Flags & MapFlags.Anonymous) == 0 : (m.Flags & MapFlags.Anonymous) != 0 || m.FileId < 0 || m.Offset < 0 || (m.Offset & 4095) != 0) ||
                ((int)m.Protection & ~7) != 0 ||
                (snapshot.Version == 1 && (m.AnonRootId != null || m.AnonPageOffset != null)) ||
                (snapshot.Version == 2 && (m.AnonPageOffset == null || m.AnonPageOffset > uint.MaxValue || m.AnonRootId is <= 0 ||
                    (m.Pages.Any(p => p?.BackingId != null) && m.AnonRootId == null))) ||
                ((m.SyntheticZeroStart != 0 || m.SyntheticZeroEnd != 0) &&
                 (m.SyntheticZeroStart < m.Start || m.SyntheticZeroEnd > m.Start + m.Length || m.SyntheticZeroStart >= m.SyntheticZeroEnd)))
                throw new InvalidDataException("Invalid checkpoint mapping.");
            end = m.Start + m.Length;
#if FIBER_NATIVE_KERNEL
            using var offsets = new NativeRestorePages(m.Length);
#else
            var offsets = new HashSet<ulong>();
#endif
            foreach (var page in m.Pages)
            {
                if (page == null || page.Data == null || (page.Offset & 4095) != 0 || page.Offset >= m.Length || !offsets.Add(page.Offset) ||
                    (snapshot.Version == 1 && (page.Zero || page.BackingId != null)) ||
                    (snapshot.Version == 2 && page.Offset / 4096 > uint.MaxValue - m.AnonPageOffset!.Value) ||
                    (page.Zero ? page.Data.Length != 0 || page.BackingId != null :
                        page.BackingId is int backingId ? backingId <= 0 || page.Data.Length != 0 : page.Data.Length != 4096))
                    throw new InvalidDataException("Invalid checkpoint page.");
                total = checked(total + 4096);
                if (total > MaximumBytes) throw new InvalidDataException("Checkpoint exceeds resident memory limit.");
            }
#if !FIBER_NATIVE_KERNEL
            var resident = new HashSet<ulong>();
#endif
            foreach (var offset in m.ResidentExecutablePages)
#if FIBER_NATIVE_KERNEL
                if (m.FileId == null || (m.Protection & Protection.Exec) == 0 || !offsets.AddExecutable(offset))
#else
                if (m.FileId == null || (m.Protection & Protection.Exec) == 0 || (offset & 4095) != 0 || offset >= m.Length || !resident.Add(offset) || offsets.Contains(offset))
#endif
                    throw new InvalidDataException("Invalid executable resident page.");
        }
        CheckAbi();
        var engine = runtime.Engine;
        engine.SelectArchitecture(snapshot.Architecture);
        runtime.Memory.Layout = snapshot.Layout.Clone();
        try
        {
            foreach (var m in snapshot.Mappings)
            {
                LinuxFile? file = m.FileId is int id ? graph.GetOwnedReference(id) : null;
                try
                {
                    var actual = runtime.Memory.Mmap(m.Start, m.Length, m.Protection, m.Flags | MapFlags.Fixed, file, m.Offset, m.Name, engine);
                    file = null; // successful Mmap owns the reference
                    if (actual != m.Start) throw new InvalidDataException("Checkpoint mapping address changed.");
                }
                catch { file?.Close(); throw; }
                var vma = runtime.Memory.FindVmArea(m.Start)!;
                vma.DontFork = m.DontFork; vma.WipeOnFork = m.WipeOnFork;
                vma.GrowDownLimit = m.GrowDownLimit; vma.GrowDownGuardGap = m.GrowDownGuardGap;
                vma.SetSyntheticZeroRange(m.SyntheticZeroStart, m.SyntheticZeroEnd);
                if (m.AnonPageOffset is ulong pageOffset) vma.VmPgoff = pageOffset;
                if (m.AnonRootId is int rootId)
                    runtime.Memory.EnsurePrivateObject(vma, graph.RestoreAnonRoot(rootId, runtime.MemoryContext));
                var probe = new byte[1];
                foreach (var page in m.Pages)
                {
                    var address = m.Start + page.Offset;
#if FIBER_NATIVE_KERNEL
                    var pointer = IntPtr.Zero;
                    var existing = false;
                    if (page.BackingId is int backingId)
                    {
                        graph.ValidatePrivateBinding(backingId, m.AnonRootId!.Value, vma.GetPageIndex(address));
                        existing = graph.TryGetPrivatePage(backingId, out pointer);
                    }
                    switch (NativeRestoreMm.PageAction(page.Zero, page.BackingId, existing))
                    {
                        case 0: runtime.Memory.RestoreSnapshotZeroPage(vma, address); break;
                        case 1: runtime.Memory.RestoreSnapshotPrivatePage(vma, address, page.Data); break;
                        case 2:
                            pointer = runtime.Memory.RestoreSnapshotSharedPrivatePage(vma, address, graph.PrivatePageData(page.BackingId!.Value), IntPtr.Zero);
                            graph.RememberPrivatePage(page.BackingId.Value, pointer);
                            break;
                        case 3: runtime.Memory.RestoreSnapshotSharedPrivatePage(vma, address, [], pointer); break;
                        default: throw new InvalidDataException("Invalid checkpoint page action.");
                    }
#else
                    if (page.Zero)
                    {
                        runtime.Memory.RestoreSnapshotZeroPage(vma, address);
                    }
                    else if (page.BackingId is int backingId)
                    {
                        graph.ValidatePrivateBinding(backingId, m.AnonRootId!.Value, vma.GetPageIndex(address));
                        if (!graph.TryGetPrivatePage(backingId, out var pointer))
                        {
                            pointer = runtime.Memory.RestoreSnapshotSharedPrivatePage(vma, address, graph.PrivatePageData(backingId), IntPtr.Zero);
                            graph.RememberPrivatePage(backingId, pointer);
                        }
                        else runtime.Memory.RestoreSnapshotSharedPrivatePage(vma, address, [], pointer);
                    }
                    else runtime.Memory.RestoreSnapshotPrivatePage(vma, address, page.Data);
#endif
                    if ((m.Protection & Protection.Exec) != 0 && !runtime.Memory.AccessPtraceWord(engine, address, probe, false))
                        throw new IOException("Cannot install executable private page.");
                }
                foreach (var offset in m.ResidentExecutablePages)
                {
                    // Missing backing is kept stale; guest instruction access will fault.
                    if (vma.File?.OpenedInode is not StaleSnapshotInode &&
                        !runtime.Memory.AccessPtraceWord(engine, m.Start + offset, probe, false))
                        throw new IOException("Cannot install executable file page.");
                }
            }
            RestoreCpu(engine, snapshot);
        }
        catch { runtime.Memory.Clear(engine); runtime.Memory.Layout = null; throw; }
    }

    internal static void ValidateCpu(Engine engine, EngineSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Architecture != engine.Architecture || snapshot.Registers == null ||
            snapshot.Segments == null || snapshot.FloatingPoint == null ||
            (snapshot.Architecture == GuestArchitecture.I386 &&
             (snapshot.Registers.Length != 15 || snapshot.Segments.Length != 6 || snapshot.FloatingPoint.Length != 208 ||
              snapshot.Registers.Any(value => value > uint.MaxValue))) ||
            (snapshot.Architecture == GuestArchitecture.AArch64 &&
             (snapshot.Registers.Length != 106 || snapshot.Segments.Length != 0 || snapshot.FloatingPoint.Length != 0)) ||
            snapshot.Architecture is not (GuestArchitecture.I386 or GuestArchitecture.AArch64))
            throw new InvalidDataException("Invalid checkpoint CPU state.");
    }

    internal static unsafe void RestoreCpu(Engine engine, EngineSnapshot snapshot)
    {
        ValidateCpu(engine, snapshot);
        CheckAbi();
        if (engine.IsAArch64)
        {
            int[] slots = [.. Enumerable.Range(0, 37), .. Enumerable.Range(38, 5), .. Enumerable.Range(64, 64)];
            for (int i = 0; i < slots.Length; i++) AArch64Native.Write(engine.State, slots[i], snapshot.Registers[i]);
        }
        else
        {
            for (int i = 0; i < 14; i++) X86Native.RegWrite(engine.State, i, (uint)snapshot.Registers[i]);
            engine.Eip = (uint)snapshot.Registers[14]; engine.Eflags = snapshot.Flags;
            for (int i = 0; i < 6; i++) engine.SetSegBase((Seg)i, snapshot.Segments[i]);
            X86Native.SetFCW(engine.State, snapshot.Fcw); X86Native.SetFSW(engine.State, snapshot.Fsw);
            X86Native.SetFTW(engine.State, snapshot.Ftw); X86Native.SetMXCSR(engine.State, snapshot.Mxcsr);
            fixed (byte* bytes = snapshot.FloatingPoint)
                for (var i = 0; i < 8; i++) { X86Native.WriteFPUReg(engine.State, i, bytes + i * 10); X86Native.WriteXMM(engine.State, i, bytes + 80 + i * 16); }
        }
    }
}
