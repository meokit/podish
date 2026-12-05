namespace Podish.Core.Graphics;

// The shader policy proves only positive affine invocation indices.
// The command path then checks their actual dispatch dimensions, neither
// guessing a guest index nor trusting a shader-supplied resource range.
internal readonly record struct DirectVulkanComputeIndex(bool Global, uint X, uint Y)
{
    internal const uint CoefficientCap = 64;
    internal bool IsLinear => X == 1 && Y <= CoefficientCap;

    internal static bool TryAdd(DirectVulkanComputeIndex a, DirectVulkanComputeIndex b, out DirectVulkanComputeIndex result)
    {
        result = default;
        if (a.Global != b.Global || a.X > CoefficientCap || a.Y > CoefficientCap ||
            b.X > CoefficientCap - a.X || b.Y > CoefficientCap - a.Y) return false;
        result = new(a.Global, a.X + b.X, a.Y + b.Y);
        return true;
    }

    internal bool TryScale(uint multiplier, out DirectVulkanComputeIndex result)
    {
        result = default;
        if (multiplier is 0 or > CoefficientCap || X > CoefficientCap / multiplier || Y > CoefficientCap / multiplier) return false;
        result = new(Global, X * multiplier, Y * multiplier);
        return true;
    }
}

internal readonly record struct DirectVulkanComputeWorkgroup(uint X, uint Y, uint Z)
{
    internal const uint SmallInvocationsCap = 64, InvocationsCap = 256, GroupAxisCap = 8;
    internal bool Wide => (X, Y, Z) == (16u, 8u, 1u);
    internal bool Reviewed => (X, Y, Z) is (1, 1, 1) or (8, 1, 1) or (4, 4, 1) || Wide;
    internal uint DispatchCap => Wide ? InvocationsCap : SmallInvocationsCap;
    internal bool Multi => X != 1 || Y != 1 || Z != 1;
    internal bool FitsNative(uint invocations, uint x, uint y, uint z) =>
        Reviewed && X <= x && Y <= y && Z <= z && X * Y * Z <= invocations;
}

internal readonly record struct DirectVulkanComputeArrayAccess(DirectVulkanComputeIndex Index, uint Count)
{
    internal bool Allows(uint width, uint height, uint groupsX, uint groupsY)
    {
        if (!Index.IsLinear || Count is 0 or > DirectVulkanComputeWorkgroup.InvocationsCap ||
            width == 0 || height == 0 ||
            // Local IDs repeat in different workgroups. Even for read-only
            // arrays keep the one-group domain if local IDs form the index.
            !Index.Global && (groupsX != 1 || groupsY != 1)) return false;
        // x + y*stride must be injective across the full invocation grid,
        // including when several groups cover the same rows.
        return (height == 1 || Index.Y >= width) &&
            (ulong)(width - 1) + (ulong)(height - 1) * Index.Y < Count;
    }
}

internal sealed record DirectVulkanComputeDomain(DirectVulkanComputeWorkgroup Workgroup, DirectVulkanComputeArrayAccess[] Arrays, bool HasImages = false)
{
    internal bool Multi => Workgroup.Multi;
    internal bool Allows(uint x, uint y, uint z)
    {
        if (!Workgroup.Reviewed || x == 0 || y == 0 || z != 1) return false;
        if (!Multi) return x == 1 && y == 1;
        if (Arrays.Length == 0 && !HasImages || x > DirectVulkanComputeWorkgroup.GroupAxisCap || y > DirectVulkanComputeWorkgroup.GroupAxisCap) return false;
        uint width = Workgroup.X * x, height = Workgroup.Y * y;
        if (width * height > (HasImages ? DirectVulkanComputeWorkgroup.SmallInvocationsCap : Workgroup.DispatchCap)) return false;
        foreach (var array in Arrays)
            if (!array.Allows(width, height, x, y)) return false;
        return true;
    }
}
