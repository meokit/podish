using System.Collections.Concurrent;
using Fiberish.Core.VFS.TTY;
using Fiberish.Memory;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Fiberish.X86.Native;

namespace Fiberish.Core;

/// <summary>
///     Global runtime objects that should be initialized once for the first process.
/// </summary>
public sealed class KernelRuntime : IDisposable
{
    private KernelRuntime(MemoryRuntimeContext memoryContext, Engine engine, VMAManager memory, SyscallManager syscalls,
        Configuration configuration, DeviceNumberManager deviceNumbers, CheckpointMemoryLifetime? memoryLifetime = null)
    {
        _memoryLifetime = memoryLifetime ?? new CheckpointMemoryLifetime(memoryContext);
        MemoryContext = memoryContext;
        Engine = engine;
        Memory = memory;
        Syscalls = syscalls;
        Configuration = configuration;
        DeviceNumbers = deviceNumbers;
    }

    private sealed class CheckpointMemoryLifetime(MemoryRuntimeContext context)
    {
        private int _references = 1;
        public void Retain()
        {
            while (true)
            {
                var count = Volatile.Read(ref _references);
                if (count == 0) throw new ObjectDisposedException(nameof(KernelRuntime));
                if (Interlocked.CompareExchange(ref _references, checked(count + 1), count) == count) return;
            }
        }
        public void Release() { if (Interlocked.Decrement(ref _references) == 0) context.Dispose(); }
    }
    private readonly CheckpointMemoryLifetime _memoryLifetime;
    private int _disposed;

    public MemoryRuntimeContext MemoryContext { get; }
    public Engine Engine { get; }
    public VMAManager Memory { get; }
    public SyscallManager Syscalls { get; }
    public Configuration Configuration { get; }
    public DeviceNumberManager DeviceNumbers { get; }

    public bool EnableGuestStatsCollection { get; set; }
    // Restored detached mappings own file holds that must be released before the engine.
    private int _clearMemoryOnDispose;
    internal bool ClearMemoryOnDispose
    {
        set => Volatile.Write(ref _clearMemoryOnDispose, value ? 1 : 0);
    }
    public ConcurrentQueue<Engine> RetiredEngines { get; } = new();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            // Host presentation can still be reading guest pages while the runtime exits.
            Syscalls.Framebuffer?.StopPresentation();
            if (Interlocked.Exchange(ref _clearMemoryOnDispose, 0) != 0)
            {
                try { Syscalls.Mem.Clear(Engine); }
                finally { Syscalls.Close(); }
            }
        }
        finally
        {
            try
            {
                while (RetiredEngines.TryDequeue(out var engine)) engine.Dispose();
            }
            finally
            {
                try { Engine.Dispose(); }
                finally { _memoryLifetime.Release(); }
            }
        }
    }

    /// <summary>
    /// Create detached process resources in this runtime's memory and mount namespaces.
    /// No process or task is registered. The caller must quiesce the source and dispose
    /// the returned runtime after its scheduler has stopped using its engine.
    /// </summary>
    internal KernelRuntime CreateCheckpointProcessRuntime(FiberTask source)
    {
        ArgumentNullException.ThrowIfNull(source);
        source.CommonKernel.AssertSchedulerThread();
        if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(KernelRuntime));
        if (!ReferenceEquals(source.Process.Syscalls, Syscalls) || !ReferenceEquals(source.Process.Mem, Memory))
            throw new ArgumentException("Source task does not belong to this runtime.", nameof(source));
        _memoryLifetime.Retain();
        Engine? engine = null;
        SyscallManager? sys = null;
        try
        {
            var memory = new VMAManager(MemoryContext);
            engine = new Engine(MemoryContext);
            engine.SelectArchitecture(source.CPU.Architecture);
            sys = Syscalls.Clone(memory, shareFiles: false, shareFs: false, source);
            sys.CurrentSyscallEngine = engine;
            sys.RegisterEngine(engine);
            foreach (var fd in sys.FDs.Keys.ToArray()) sys.TryFreeFD(fd);
            return new KernelRuntime(MemoryContext, engine, memory, sys, Configuration, DeviceNumbers, _memoryLifetime)
                { ClearMemoryOnDispose = true };
        }
        catch
        {
            try { sys?.Close(); }
            finally { try { engine?.Dispose(); } finally { _memoryLifetime.Release(); } }
            throw;
        }
    }

    /// <summary>Export quiescent engines' cumulative Continue edges, without ASLR addresses.</summary>
    public unsafe void DumpSequenceProfile(Stream output)
    {
        var pairs = new Dictionary<(uint First, uint Second), ulong>();
        var ngrams = new Dictionary<(uint First, uint Second, uint Third, uint? Fourth), ulong>();
        var handlerIds = new Dictionary<IntPtr, uint>();
        uint OperationId(IntPtr handler)
        {
            if (handlerIds.TryGetValue(handler, out var id)) return id;
            id = X86Native.GetTrainingHandlerId(handler);
            if (id == 0 || id >> 30 != 0)
                throw new InvalidDataException($"Sequence profile handler has no scalar training ID (0x{id:x8})");
            handlerIds.Add(handler, id);
            return id;
        }
        foreach (var engine in new[] { Engine }.Concat(RetiredEngines).DistinctBy(engine => engine.State))
        {
            var count = checked((int)X86Native.GetSequenceProfile(engine.State, null, 0));
            var entries = new X86Native.SequenceProfileEntry[count];
            fixed (X86Native.SequenceProfileEntry* pointer = entries)
                if (X86Native.GetSequenceProfile(engine.State, pointer, (nuint)count) != (nuint)count)
                    throw new InvalidOperationException("Profile changed during quiescent export");
            foreach (var entry in entries)
            {
                var key = (OperationId(entry.First), OperationId(entry.Second));
                pairs[key] = checked(pairs.GetValueOrDefault(key) + entry.Count);
            }
            var ngramCount = checked((int)X86Native.GetNGramProfile(engine.State, null, 0));
            var ngramEntries = new X86Native.NGramProfileEntry[ngramCount];
            fixed (X86Native.NGramProfileEntry* pointer = ngramEntries)
                if (X86Native.GetNGramProfile(engine.State, pointer, (nuint)ngramCount) != (nuint)ngramCount)
                    throw new InvalidOperationException("NGram profile changed during quiescent export");
            foreach (var entry in ngramEntries)
            {
                var key = (OperationId(entry.First), OperationId(entry.Second), OperationId(entry.Third),
                    entry.Fourth == IntPtr.Zero ? (uint?)null : OperationId(entry.Fourth));
                ngrams[key] = checked(ngrams.GetValueOrDefault(key) + entry.Count);
            }
        }
        using var writer = new System.Text.Json.Utf8JsonWriter(output, new() { Indented = true });
        writer.WriteStartObject();
        writer.WriteNumber("schemaVersion", 3);
        writer.WriteString("counterSemantics", "within-block-continue-edges-v1");
        writer.WriteNumber("buildFeatures", X86Native.GetBuildFeatures());
        writer.WriteString("superOpcodeSetHash", X86Native.GetSuperOpcodeSetHash());
        writer.WriteStartObject("operations");
        if (pairs.Count != 0)
            foreach (var id in Engine.GetTrainingOperationIds())
                writer.WriteString(id.ToString(System.Globalization.CultureInfo.InvariantCulture), X86Native.GetTrainingOperationName(id));
        writer.WriteEndObject();
        writer.WriteStartArray("pairs");
        foreach (var (pair, count) in pairs.OrderBy(entry => entry.Key.First)
                     .ThenBy(entry => entry.Key.Second))
        {
            writer.WriteStartObject();
            writer.WriteNumber("first", pair.First);
            writer.WriteNumber("second", pair.Second);
            writer.WriteNumber("count", count);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteString("ngramSemantics", "consecutive-within-block-dispatch-entries-v1");
        writer.WriteStartArray("ngrams");
        foreach (var (sequence, count) in ngrams.OrderBy(entry => entry.Key.First)
                     .ThenBy(entry => entry.Key.Second).ThenBy(entry => entry.Key.Third)
                     .ThenBy(entry => entry.Key.Fourth))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("ops");
            writer.WriteNumberValue(sequence.First);
            writer.WriteNumberValue(sequence.Second);
            writer.WriteNumberValue(sequence.Third);
            if (sequence.Fourth is uint fourth) writer.WriteNumberValue(fourth);
            writer.WriteEndArray();
            writer.WriteNumber("count", count);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    public void DumpAllBlocks(Stream output)
    {
        var blocks = new HashSet<IntPtr>(Engine.GetBlockPointers());
        foreach (var engine in RetiredEngines)
            blocks.UnionWith(engine.GetBlockPointers());

        Engine.WriteBlockDump(output, blocks);
    }

    public static KernelRuntime BootstrapBare(bool strace, TtyDiscipline? tty = null,
        MemoryRuntimeContext? memoryContext = null)
    {
        return BootstrapBare(strace, tty, memoryContext, initializeVdso: true);
    }

    /// <summary>Bootstrap an empty runtime, optionally deferring the vDSO until the first exec.</summary>
    public static KernelRuntime BootstrapBare(bool strace, TtyDiscipline? tty, MemoryRuntimeContext? memoryContext,
        bool initializeVdso)
    {
        var configuration = new Configuration();
        memoryContext ??= new MemoryRuntimeContext();
        var engine = new Engine(memoryContext);
        var mm = new VMAManager(memoryContext);
        var deviceNumbers = new DeviceNumberManager();

        var sys = new SyscallManager(engine, mm, 0, tty, deviceNumbers, initializeVdso)
        {
            Strace = strace
        };

        return new KernelRuntime(memoryContext, engine, mm, sys, configuration, deviceNumbers);
    }

    public static KernelRuntime Bootstrap(string rootRes, bool strace, bool useOverlay, TtyDiscipline? tty = null)
    {
        return BootstrapWithRoot(strace, sys =>
        {
            if (useOverlay)
            {
                sys.MountRootOverlay(rootRes);
                sys.MountStandardDev(tty);
                sys.MountStandardProc();
                sys.MountStandardShm();
                sys.CreateStandardTmp();
            }
            else
            {
                sys.MountRootHostfs(rootRes);
                sys.MountStandardDev(tty);
                sys.MountStandardProc();
                sys.MountStandardShm();
            }
        }, tty);
    }

    public static KernelRuntime BootstrapWithRoot(bool strace, Action<SyscallManager> mountRoot,
        TtyDiscipline? tty = null)
    {
        var runtime = BootstrapBare(strace, tty);
        mountRoot(runtime.Syscalls);
        return runtime;
    }
}
