namespace Fiberish.Core.Net;

public sealed class PrivateNetworkBackend : INetworkBackend
{
    private readonly bool[] _allocatedIps = new bool[256];
    private readonly Lock _ipLock = new();
    private readonly INetworkSwitch _switch;
    private readonly NetworkNamespaceTransport _transport;

    public PrivateNetworkBackend(INetworkSwitch @switch, NetworkNamespaceTransport transport = NetworkNamespaceTransport.Nat)
    {
        _switch = @switch;
        _transport = transport;
    }

    public NetworkMode Mode => NetworkMode.Private;

    public ContainerNetworkContext CreateContainerNetwork(ContainerNetworkSpec spec)
    {
        var octet = -1;
        lock (_ipLock)
        {
            for (var i = 2; i <= 254; i++)
                if (!_allocatedIps[i])
                {
                    _allocatedIps[i] = true;
                    octet = i;
                    break;
                }
        }

        if (octet == -1) throw new InvalidOperationException("Private network IP pool exhausted");

        var ipBe = (uint)(0x0A580000 | octet);
        var ns = _transport == NetworkNamespaceTransport.Tunnel
            ? LoopbackNetNamespace.CreateTunnel(ipBe, 24, 1280)
            : LoopbackNetNamespace.Create(ipBe, 24);
        var ctx = new ContainerNetworkContext(spec.ContainerId, NetworkMode.Private, ns.PrivateIpv4Address, ns,
            _switch);
        _switch.Attach(ctx);
        return ctx;
    }

    public void StartPublishedPorts(ContainerNetworkContext context, IReadOnlyList<PublishedPortSpec> ports)
    {
        // This will be handled by PortForwardManager at the runtime level, 
        // but the interface allows backend-specific logic if needed.
        // For now, we leave it to the caller (ContainerRuntimeService) to use PortForwardManager.
    }

    public void DestroyContainerNetwork(ContainerNetworkContext context)
    {
        _switch.Detach(context);

        var ipBytes = context.PrivateIpv4.GetAddressBytes();
        if (ipBytes.Length == 4 && ipBytes[0] == 10 && ipBytes[1] == 88 && ipBytes[2] == 0)
        {
            int octet = ipBytes[3];
            if (octet >= 2 && octet <= 254)
                lock (_ipLock)
                {
                    _allocatedIps[octet] = false;
                }
        }
    }

    public void Dispose()
    {
    }
}