using System.Net;
using Fiberish.Native;
using Fiberish.Syscalls;

namespace Fiberish.Core.Net;

public static class NetDeviceSnapshotProvider
{
    /// <summary>
    ///     Builds a fresh, unmodified device snapshot for the given mode/namespace. Kept for
    ///     callers that need the pristine topology; live state comes from
    ///     <see cref="Capture(SyscallManager)" />.
    /// </summary>
    public static NetDeviceSetSnapshot Capture(NetworkMode mode, LoopbackNetNamespace? privateNamespace)
    {
        return new GuestNetworkState(mode, privateNamespace).Capture();
    }

    /// <summary>Captures the live, mutable guest network state owned by <paramref name="sm" />.</summary>
    public static NetDeviceSetSnapshot Capture(SyscallManager sm)
    {
        ArgumentNullException.ThrowIfNull(sm);
        return sm.GuestNetworkState.Capture();
    }

    public static NetDeviceSetSnapshot Capture(GuestNetworkState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return state.Capture();
    }

    public static IPAddress PrefixToNetmask(byte prefixLen)
    {
        return GuestNetworkState.PrefixToNetmask(prefixLen);
    }
}
