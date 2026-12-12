namespace Fiberish.VFS;

/// <summary>
/// A versioned codec for an open file description's private state. The snapshot
/// coordinator records <see cref="SnapshotKind"/> with the returned bytes and
/// restores them on a freshly opened, matching inode before guest use. A codec
/// must never serialize native handles or process-local object references.
/// </summary>
public interface IFilePrivateSnapshot
{
    string SnapshotKind { get; }
    byte[] CaptureFilePrivateSnapshot(LinuxFile file);
    void RestoreFilePrivateSnapshot(LinuxFile file, ReadOnlySpan<byte> record);
}

/// <summary>An anonymous description reconstructed by a registered guest device.</summary>
public interface IDeviceAnonymousSnapshot
{
    string SnapshotDevicePath { get; }
    byte[] CaptureAnonymousSnapshot();
}

public interface IDeviceAnonymousSnapshotFactory
{
    LinuxFile RestoreAnonymousSnapshot(Syscalls.SyscallManager syscalls, Core.KernelScheduler scheduler,
        ReadOnlySpan<byte> record);
}

/// <summary>A native shared mapping whose contents are deliberately lost on restore.
/// Its restored inode must have size zero, making mapped accesses raise SIGBUS.</summary>
public interface ILostDeviceMappingSnapshot : IDeviceAnonymousSnapshot { }

/// <summary>Only one distinct open description may reference this anonymous inode.</summary>
public interface ISingleDescriptionDeviceSnapshot : IDeviceAnonymousSnapshot { }
