using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Fiberish.Core;
using Fiberish.Native;

namespace Fiberish.Memory;

public sealed class GuestAddressSpaceLayout
{
    public const uint CompatStackRandomMaskPages = 0x7FF;
    public const uint CompatMmapRandomMaskPages = 0x7FF;
    public const uint DefaultStackGuardGap = 256u * LinuxConstants.PageSize;
    public const uint MinimumStackGap = 128u * 1024 * 1024;
    private const uint PieBaseOffset = 0x01000000;
    private const uint InterpreterGap = 0x02000000;
    private const uint ReservedTopPages = 2;

    public required ulong TaskSize { get; init; }
    public required ulong StackTopMax { get; init; }
    public required ulong InitialStackTop { get; init; }
    [JsonInclude]
    public ulong InitialStackPointer { get; internal set; }
    public required ulong StackLowerBound { get; init; }
    public required ulong MmapBase { get; init; }
    public required ulong LegacyMmapBase { get; init; }
    public required ulong PieBase { get; init; }
    public required ulong InterpreterBaseHint { get; init; }
    public required ulong VdsoBaseHint { get; init; }
    public required ulong StackRandomOffset { get; init; }
    public required ulong MmapRandomOffset { get; init; }
    public required ulong StackGuardGap { get; init; }
    public required byte[] AuxRandomBytes { get; init; }

    public GuestAddressSpaceLayout Clone() => Copy(TaskSize);

    // Keep the conventional low exec layout while allowing explicit and
    // oversized mappings anywhere in AArch64's lower 39-bit user range.
    internal GuestAddressSpaceLayout WithAArch64AddressLimit() => Copy(LinuxConstants.TaskSizeAArch64);

    private GuestAddressSpaceLayout Copy(ulong taskSize)
    {
        return new GuestAddressSpaceLayout
        {
            TaskSize = taskSize,
            StackTopMax = StackTopMax,
            InitialStackTop = InitialStackTop,
            InitialStackPointer = InitialStackPointer,
            StackLowerBound = StackLowerBound,
            MmapBase = MmapBase,
            LegacyMmapBase = LegacyMmapBase,
            PieBase = PieBase,
            InterpreterBaseHint = InterpreterBaseHint,
            VdsoBaseHint = VdsoBaseHint,
            StackRandomOffset = StackRandomOffset,
            MmapRandomOffset = MmapRandomOffset,
            StackGuardGap = StackGuardGap,
            AuxRandomBytes = AuxRandomBytes.ToArray()
        };
    }

#if FIBER_NATIVE_KERNEL
    [StructLayout(LayoutKind.Sequential)]
    private struct Layout32
    {
        public ulong Max, Top, Floor, Mmap, Legacy, Pie, Interpreter, Vdso, StackRandom, MmapRandom, Guard;
    }

    [DllImport(NativeKernel.Library)]
    private static extern int fk_compat_layout(ulong taskSize, ulong minimum, ulong limit, uint stackSeed,
        uint mmapSeed, out Layout32 layout);
#endif

    public static GuestAddressSpaceLayout CreateCompat32(ResourceLimit stackLimit, ReadOnlySpan<byte> randomBytes)
    {
        if (randomBytes.Length < 24)
            throw new ArgumentException("Compat layout requires at least 24 bytes of exec-scoped randomness.",
                nameof(randomBytes));

        var taskSize = LinuxConstants.TaskSize32;
#if FIBER_NATIVE_KERNEL
        if (fk_compat_layout(taskSize, LinuxConstants.MinMmapAddr, stackLimit.Soft,
                BinaryPrimitives.ReadUInt32LittleEndian(randomBytes[16..]),
                BinaryPrimitives.ReadUInt32LittleEndian(randomBytes[20..]), out var layout) == 0)
            throw new InvalidOperationException("Unsupported compatibility address space.");
        return new GuestAddressSpaceLayout
        {
            TaskSize = taskSize, StackTopMax = layout.Max, InitialStackTop = layout.Top,
            StackLowerBound = layout.Floor, MmapBase = layout.Mmap, LegacyMmapBase = layout.Legacy,
            PieBase = layout.Pie, InterpreterBaseHint = layout.Interpreter, VdsoBaseHint = layout.Vdso,
            StackRandomOffset = layout.StackRandom, MmapRandomOffset = layout.MmapRandom,
            StackGuardGap = layout.Guard, AuxRandomBytes = randomBytes[..16].ToArray()
        };
#else
        var stackTopMax = AlignDown(taskSize - ReservedTopPages * LinuxConstants.PageSize);
        var vdsoBaseHint = AlignDown(taskSize - LinuxConstants.PageSize);
        var stackGuardGap = DefaultStackGuardGap;

        var stackRandomPages = BinaryPrimitives.ReadUInt32LittleEndian(randomBytes[16..20]) &
                               CompatStackRandomMaskPages;
        var mmapRandomPages = BinaryPrimitives.ReadUInt32LittleEndian(randomBytes[20..24]) &
                              CompatMmapRandomMaskPages;
        var stackRandomOffset = stackRandomPages * LinuxConstants.PageSize;
        var mmapRandomOffset = mmapRandomPages * LinuxConstants.PageSize;

        var effectiveStackLimit = ClampStackLimit(stackLimit.Soft, stackTopMax);
        var initialStackTop = AlignDown(stackTopMax - stackRandomOffset);
        var stackFloor = initialStackTop > effectiveStackLimit ? initialStackTop - effectiveStackLimit : 0;
        var stackLowerBound = Math.Max(LinuxConstants.MinMmapAddr, AlignDown(stackFloor));

        var gapTarget = SaturatingAdd(effectiveStackLimit, stackGuardGap);
        gapTarget = SaturatingAdd(gapTarget,
            (CompatStackRandomMaskPages + 1) * LinuxConstants.PageSize);
        var gapMax = ((ulong)taskSize / 6) * 5;
        var gap = Clamp(gapTarget, MinimumStackGap, gapMax);
        var mmapBase = AlignDown(taskSize - (uint)Math.Min(gap, taskSize - LinuxConstants.MinMmapAddr));
        mmapBase = mmapBase > mmapRandomOffset ? AlignDown(mmapBase - mmapRandomOffset) : LinuxConstants.MinMmapAddr;

        var legacyMmapBase = AlignUp(taskSize / 3);
        var pieBase = AlignDown(legacyMmapBase + PieBaseOffset);
        var interpreterBaseHint = AlignDown((uint)Math.Max((ulong)(pieBase + InterpreterGap),
            mmapBase > InterpreterGap ? (ulong)(mmapBase - InterpreterGap) : (ulong)pieBase));
        if (interpreterBaseHint >= vdsoBaseHint)
            interpreterBaseHint = AlignDown(vdsoBaseHint - InterpreterGap);
        if (interpreterBaseHint <= pieBase)
            interpreterBaseHint = AlignDown(pieBase + LinuxConstants.PageSize);

        return new GuestAddressSpaceLayout
        {
            TaskSize = taskSize,
            StackTopMax = stackTopMax,
            InitialStackTop = initialStackTop,
            StackLowerBound = stackLowerBound,
            MmapBase = Math.Max(mmapBase, LinuxConstants.MinMmapAddr),
            LegacyMmapBase = legacyMmapBase,
            PieBase = pieBase,
            InterpreterBaseHint = interpreterBaseHint,
            VdsoBaseHint = vdsoBaseHint,
            StackRandomOffset = stackRandomOffset,
            MmapRandomOffset = mmapRandomOffset,
            StackGuardGap = stackGuardGap,
            AuxRandomBytes = randomBytes[..16].ToArray()
        };
#endif
    }

#if !FIBER_NATIVE_KERNEL
    private static uint ClampStackLimit(ulong requestedLimit, uint stackTopMax)
    {
        if (requestedLimit == 0)
            return LinuxConstants.PageSize;

        var maxStackSpan = (ulong)stackTopMax - LinuxConstants.MinMmapAddr;
        if (requestedLimit == LinuxConstants.RLIM64_INFINITY || requestedLimit > maxStackSpan)
            requestedLimit = maxStackSpan;

        return AlignUp((uint)requestedLimit);
    }

    private static ulong SaturatingAdd(ulong left, uint right)
    {
        var sum = left + right;
        return sum < left ? ulong.MaxValue : sum;
    }

    private static ulong Clamp(ulong value, uint min, ulong max)
    {
        if (value < min)
            return min;
        return value > max ? max : value;
    }

    private static uint AlignUp(uint value)
    {
        return (value + LinuxConstants.PageOffsetMask) & LinuxConstants.PageMask;
    }

    private static uint AlignDown(uint value)
    {
        return value & LinuxConstants.PageMask;
    }
#endif
}
