using System.Text.Json;
using Fiberish.VFS;

namespace Fiberish.Core;

public interface IVirtualDaemon
{
    string Name { get; }
    string UnixPath { get; }

    void OnStart(VirtualDaemonContext context);
    void OnSignal(VirtualDaemonContext context, int signo);
    void OnStop(VirtualDaemonContext context);
}

/// <summary>Opt-in checkpoint state for a virtual daemon at a quiescent scheduler boundary.</summary>
public interface ICheckpointVirtualDaemon : IVirtualDaemon
{
    JsonElement CaptureCheckpoint(Func<LinuxFile, int> captureFile, Action<LinuxFile, FiberTask> approveSocket);
    void ResumeCheckpoint(VirtualDaemonContext context, JsonElement state, Func<int, LinuxFile> resolveFile);
}
