namespace Podish.Core.Graphics;

// A shared scalar array is written injectively by every invocation or
// read from a prior completed phase. Native workgroup execution+memory
// barriers separate these phases; a memory-only barrier is insufficient.
internal sealed class DirectVulkanWorkgroupArrayState
{
    internal const uint SmallByteCap = 128, WideByteCap = 1024;
    internal static uint ByteCap(DirectVulkanComputeWorkgroup local) => local.Wide ? WideByteCap : SmallByteCap;
    internal const int BarrierCap = 4;
    internal bool Defined { get; private set; }
    internal bool ReadThisPhase { get; private set; }
    internal bool WrittenThisPhase { get; private set; }
    internal bool Used { get; private set; }

    internal bool TryRead()
    {
        if (!Defined || WrittenThisPhase) return false;
        Used = ReadThisPhase = true;
        return true;
    }

    // Caller proves a full unique local-invocation index for the store.
    internal bool TryWrite()
    {
        if (ReadThisPhase) return false;
        Used = WrittenThisPhase = true;
        return true;
    }

    internal void Barrier()
    {
        if (WrittenThisPhase) Defined = true;
        ReadThisPhase = WrittenThisPhase = false;
    }

    internal static bool IsLaneIndex(DirectVulkanComputeWorkgroup local, DirectVulkanComputeIndex index) =>
        local.Reviewed && local.Multi && !index.Global && index.X == 1 &&
        index.Y == (local.Y == 1 ? 0 : local.X);
}
