namespace Podish.Core.Graphics;

// Native operation/transfer-row ceilings are independent of lifetime and
// staging interval metadata. A single ordinary indexed draw may retain
// 16 vertex streams, its index range and shader resources.
internal static class DirectVulkanCommandBudget
{
    internal const int OperationCap = 16, TransferRowCap = 16, ComputeResourceCap = 128;
    internal const int ResourceRecordCap = 128;

    internal static bool CanAddResources(int existing, int count) =>
        existing >= 0 && existing <= ResourceRecordCap && count >= 0 && count <= ResourceRecordCap - existing;

    internal static bool CanAddTransfers(int rows, int existing, int count) =>
        rows >= 0 && rows <= TransferRowCap && count >= 0 && count <= TransferRowCap - rows &&
        CanAddResources(existing, count);

    internal static bool CanAddCompute(int existing, int computeRecords, int count) =>
        computeRecords >= 0 && computeRecords <= ComputeResourceCap && count >= 0 &&
        count <= ComputeResourceCap - computeRecords && CanAddResources(existing, count);
}
