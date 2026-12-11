using System.Net;
using System.Net.Sockets;
using Fiberish.Core;
using Fiberish.Core.Net;
using Fiberish.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Fiberish.VFS;

public sealed partial class NetstackSocketInode
{
    // Explicit browser qualification diagnostics only. Never capture guest
    // application bytes, TLS data, headers, keys, or authentication strings.
    // There is no per-socket diagnostics allocation when the option is off.
    private static readonly bool NetworkProfileEnabled = OperatingSystem.IsBrowser() &&
        Environment.GetEnvironmentVariable("PODISH_NETWORK_PROFILE") == "1";
    private static readonly ILogger NetworkProfileLogger = Logging.CreateLogger("Fiberish.NetworkProfile");
    private const int NetworkProfileEventLimit = 4096;
    private static int _networkProfiles, _networkProfileEvents;
    private NetworkProfileState? _networkProfile;

    private sealed class NetworkProfileState(int id, string remote, int pid, int uid)
    {
        public readonly int Id = id;
        public string Local = "?";
        public string Remote = remote;
        public readonly int Pid = pid;
        public readonly int Uid = uid;
        public int LastState = -1;
        public short LastPoll = -1;
        public int Polls, Sends, Receives;
    }

    private void BeginNetworkProfile(FiberTask task, IPEndPoint endpoint)
    {
        if (!NetworkProfileEnabled || _namespace.Transport != NetworkNamespaceTransport.Tunnel ||
            _socketType != SocketType.Stream || endpoint.Port != 443 ||
            Volatile.Read(ref _networkProfileEvents) >= NetworkProfileEventLimit)
            return;
        _networkProfile ??= new(Interlocked.Increment(ref _networkProfiles),
            endpoint.ToString(), task.Process.TGID, task.Process.EUID);
        EmitNetworkProfile("connect.begin", $"target={endpoint} tid={task.TID}");
    }

    private void ProfileStreamEndpoints()
    {
        var profile = _networkProfile;
        if (profile == null || _stream == null) return;
        try
        {
            profile.Local = _stream.LocalEndPoint.ToString();
            profile.Remote = _stream.RemoteEndPoint.ToString();
        }
        catch (InvalidOperationException)
        {
            // A terminal backend may already have forgotten its endpoint.
        }
        EmitNetworkProfile("endpoints", "");
        ProfileStreamState();
    }

    private void ProfileStreamState()
    {
        var profile = _networkProfile;
        if (profile == null || _stream == null) return;
        var state = _stream.State;
        if (profile.LastState == state) return;
        var old = profile.LastState;
        profile.LastState = state;
        EmitNetworkProfile("state", $"old={old} state={state}");
    }

    private void ProfilePoll(short requested, short returned)
    {
        var profile = _networkProfile;
        if (profile == null || profile.Polls >= 16 || returned == profile.LastPoll) return;
        profile.Polls++;
        profile.LastPoll = returned;
        EmitNetworkProfile("poll", $"requested=0x{requested:x} returned=0x{returned:x}");
    }

    private async ValueTask<int> ProfileIoAsync(ValueTask<int> operation, FiberTask task, string kind,
        long requested, int flags)
    {
        var rc = await operation;
        var profile = _networkProfile;
        if (profile == null) return rc;
        // Bound each direction so streaming a successful page does not flood
        // the worker's log channel. Preserve signed errno and byte counts.
        var count = kind == "recv" ? profile.Receives++ : profile.Sends++;
        if (count < 16)
            EmitNetworkProfile(kind, $"tid={task.TID} requested={requested} flags=0x{flags:x} rc={rc}");
        return rc;
    }

    private void EndNetworkProfile()
    {
        EmitNetworkProfile("close", "");
        _networkProfile = null;
    }

    private void EmitNetworkProfile(string kind, string detail)
    {
        var profile = _networkProfile;
        if (profile == null || Volatile.Read(ref _networkProfileEvents) >= NetworkProfileEventLimit ||
            Interlocked.Increment(ref _networkProfileEvents) > NetworkProfileEventLimit)
            return;
        NetworkProfileLogger.LogWarning("NET_PROFILE id={Id} ms={Time} event={Event} pid={Pid} uid={Uid} " +
            "mark={Mark:x} local={Local} remote={Remote} {Detail}", profile.Id, Environment.TickCount64,
            kind, profile.Pid, profile.Uid, _socketMark, profile.Local, profile.Remote, detail);
    }
}
