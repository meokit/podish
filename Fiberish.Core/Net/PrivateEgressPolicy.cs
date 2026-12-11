using System.Net;
using System.Net.Sockets;
using Fiberish.Native;

namespace Fiberish.Core.Net;

/// <summary>
///     An IPv4 CIDR block used by <see cref="PrivateEgressPolicy" />. Addresses are kept in
///     big-endian (network) order so prefix masks are simple shifts.
/// </summary>
public readonly record struct Ipv4Cidr
{
    public Ipv4Cidr(uint networkBe, byte prefixLength)
    {
        if (prefixLength > 32) throw new ArgumentOutOfRangeException(nameof(prefixLength));
        NetworkBe = networkBe;
        PrefixLength = prefixLength;
    }

    public uint NetworkBe { get; }
    public byte PrefixLength { get; }

    public static Ipv4Cidr Parse(string cidr)
    {
        ArgumentNullException.ThrowIfNull(cidr);
        var slash = cidr.IndexOf('/');
        var addressText = slash < 0 ? cidr : cidr[..slash];
        if (!IPAddress.TryParse(addressText, out var address) ||
            address.AddressFamily != AddressFamily.InterNetwork)
            throw new FormatException($"'{cidr}' is not an IPv4 CIDR block.");

        byte prefix = 32;
        if (slash >= 0 && !byte.TryParse(cidr.AsSpan(slash + 1), out prefix))
            throw new FormatException($"'{cidr}' has an invalid prefix length.");

        return new Ipv4Cidr(ToBe(address), prefix);
    }

    public static uint ToBe(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        if (bytes.Length != 4) throw new ArgumentException("Not an IPv4 address.", nameof(address));
        return ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
    }

    public bool Contains(IPAddress address)
    {
        return address.AddressFamily == AddressFamily.InterNetwork && Contains(ToBe(address));
    }

    public bool Contains(uint addressBe)
    {
        var mask = PrefixLength == 0 ? 0u : uint.MaxValue << (32 - PrefixLength);
        return (addressBe & mask) == (NetworkBe & mask);
    }

    public override string ToString()
    {
        return $"{new IPAddress([(byte)(NetworkBe >> 24), (byte)(NetworkBe >> 16), (byte)(NetworkBe >> 8), (byte)NetworkBe])}/{PrefixLength}";
    }
}

/// <summary>
///     Egress security policy for native <c>--network private</c> sockets that are proxied to host
///     OS sockets (Option A: socket-level egress NAT).
///     <para>
///         Local destinations (loopback, <c>0.0.0.0</c> and the container private IP) never reach
///         this policy: <see cref="Fiberish.VFS.NetstackSocketInode" /> keeps them on smoltcp. This
///         policy only decides whether a destination that would leave the private namespace may be
///         proxied, and which host endpoint it maps to.
///     </para>
/// </summary>
public sealed class PrivateEgressPolicy
{
    /// <summary>Android <c>AID_INET</c>; used when strict internet-group enforcement is enabled.</summary>
    public const int AndroidInternetGroupId = 3003;

    private readonly List<Ipv4Cidr> _allowed = [];
    private readonly List<Ipv4Cidr> _blocked = [];
    private readonly HashSet<uint> _deniedMarks = [];

    public PrivateEgressPolicy()
    {
        _blocked.Add(Ipv4Cidr.Parse("127.0.0.0/8"));
        _blocked.Add(Ipv4Cidr.Parse("169.254.0.0/16"));
    }

    /// <summary>Master switch. When false every egress destination reports <c>ENETUNREACH</c>.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Destinations rejected with <c>EACCES</c>. Defaults to host loopback and link-local.</summary>
    public IList<Ipv4Cidr> BlockedCidrs => _blocked;

    /// <summary>
    ///     Optional allowlist. When non-empty only listed destinations may egress, and a listed
    ///     destination overrides the default blocklist.
    /// </summary>
    public IList<Ipv4Cidr> AllowedCidrs => _allowed;

    /// <summary>Socket marks (<c>SO_MARK</c>) that may never egress.</summary>
    public ISet<uint> DeniedSocketMarks => _deniedMarks;

    /// <summary>When set, only sockets carrying this <c>SO_MARK</c> value may egress.</summary>
    public uint? RequiredSocketMark { get; set; }

    /// <summary>
    ///     When true, egress requires root, <c>CAP_NET_ADMIN</c> or membership of the Android
    ///     internet group (<c>AID_INET</c>). Plain Linux containers keep working because this is
    ///     off by default.
    /// </summary>
    public bool RequireInternetGroup { get; set; }

    /// <summary>
    ///     Allows a resolved host endpoint inside the default-blocked ranges (host loopback or
    ///     link-local). Off by default: a private guest must never reach host loopback unless an
    ///     operator explicitly configures it (virtual gateway DNS forwarder, test endpoint, ...).
    /// </summary>
    public bool AllowHostLoopbackEndpoints { get; set; }

    /// <summary>Guest-visible endpoint that is forwarded by <see cref="GatewayDnsHostEndpoint" />.</summary>
    public IPEndPoint? GatewayDnsForwarder { get; set; }

    /// <summary>Host-side resolver endpoint used for <see cref="GatewayDnsForwarder" />.</summary>
    public IPEndPoint? GatewayDnsHostEndpoint { get; set; }

    /// <summary>
    ///     Operator/test hook that rewrites a guest destination to a host endpoint. Returning
    ///     <c>null</c> declines the destination (<c>ENETUNREACH</c>). When unset the destination is
    ///     used verbatim, so host NAT applies to the real address.
    /// </summary>
    public Func<IPAddress, int, IPEndPoint?>? EndpointResolver { get; set; }

    public static PrivateEgressPolicy CreateDefault()
    {
        return new PrivateEgressPolicy();
    }

    /// <summary>
    ///     Decides whether <paramref name="destination" /> may leave the private namespace.
    /// </summary>
    /// <returns><c>0</c> when egress is allowed, otherwise a negative errno.</returns>
    public int Evaluate(IPAddress destination, int port, uint socketMark, Fiberish.Core.Process? process,
        out IPEndPoint hostEndpoint)
    {
        hostEndpoint = new IPEndPoint(IPAddress.Any, 0);

        // This policy is only for host-socket NAT. Browser Tunnel traffic is
        // admitted by GuestNetworkState routes and never calls this policy;
        // keep the NAT fallback fail-closed on Browser.
        if (OperatingSystem.IsBrowser()) return -(int)Errno.ENETUNREACH;
        if (!Enabled) return -(int)Errno.ENETUNREACH;
        if (destination.AddressFamily != AddressFamily.InterNetwork) return -(int)Errno.EAFNOSUPPORT;

        var destinationBe = Ipv4Cidr.ToBe(destination);
        var explicitlyAllowed = _allowed.Count > 0 && Contains(_allowed, destinationBe);

        if (!explicitlyAllowed && Contains(_blocked, destinationBe)) return -(int)Errno.EACCES;
        if (_allowed.Count > 0 && !explicitlyAllowed) return -(int)Errno.EACCES;
        if (_deniedMarks.Contains(socketMark)) return -(int)Errno.EACCES;
        if (RequiredSocketMark.HasValue && RequiredSocketMark.Value != socketMark) return -(int)Errno.EACCES;
        if (RequireInternetGroup && !HasInternetPermission(process)) return -(int)Errno.EACCES;

        IPEndPoint? resolved;
        if (GatewayDnsForwarder != null && GatewayDnsHostEndpoint != null &&
            GatewayDnsForwarder.Port == port && GatewayDnsForwarder.Address.Equals(destination))
            resolved = GatewayDnsHostEndpoint;
        else if (EndpointResolver != null)
            resolved = EndpointResolver(destination, port);
        else
            resolved = new IPEndPoint(destination, port);

        if (resolved == null) return -(int)Errno.ENETUNREACH;

        // An explicitly allowed destination may resolve to itself even inside a default-blocked
        // range; only a redirect (resolver or gateway forwarder) can hand a guest host loopback,
        // and that needs an explicit opt-in.
        var redirected = !resolved.Address.Equals(destination) || resolved.Port != port;
        if (redirected && !AllowHostLoopbackEndpoints && Contains(_blocked, Ipv4Cidr.ToBe(resolved.Address)))
            return -(int)Errno.EACCES;

        hostEndpoint = resolved;
        return 0;
    }

    private static bool HasInternetPermission(Fiberish.Core.Process? process)
    {
        if (process == null) return false;
        if (process.HasEffectiveCapabilityOrRoot(Fiberish.Core.Process.CapabilityNetAdmin)) return true;
        if (process.EGID == AndroidInternetGroupId) return true;
        return process.SupplementaryGroups.Contains(AndroidInternetGroupId);
    }

    private static bool Contains(List<Ipv4Cidr> cidrs, uint addressBe)
    {
        foreach (var cidr in cidrs)
            if (cidr.Contains(addressBe))
                return true;

        return false;
    }
}
