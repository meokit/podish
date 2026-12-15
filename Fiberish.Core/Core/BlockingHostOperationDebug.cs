namespace Fiberish.Core;

internal static class BlockingHostOperationDebug
{
    private static readonly bool Enabled = Environment.GetEnvironmentVariable("FIBERISH_DEBUG_BLOCKING_HOST_OP") == "1";

    public static void Trace(string message)
    {
        if (!Enabled)
            return;

        Console.Error.WriteLine($"[BlockingHostOp {DateTime.UtcNow:O}] {message}");
    }
}
