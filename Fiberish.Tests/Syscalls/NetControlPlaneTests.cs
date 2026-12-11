using System.Buffers.Binary;
using System.Net;
using System.Reflection;
using System.Text;
using Fiberish.Core;
using Fiberish.Core.Net;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.Syscalls;

/// <summary>
///     Track A: unified guest network control plane — NETLINK_ROUTE connect/dump/mutation,
///     interface ioctls and the /proc/net + /proc/sys/net views.
/// </summary>
public class NetControlPlaneTests
{
    private const uint Scratch = 0x40000;
    private const uint PathAddr = 0x41000;
    private const uint IfreqAddr = 0x42000;
    private const uint AddrBuf = 0x43000;

    // ── netlink: connect / names ────────────────────────────────────────────

    [Fact]
    public async Task Netlink_Connect_ToKernelEndpoint_SucceedsAndReportsPeer()
    {
        using var env = new TestEnv();
        var fd = await OpenRouteNetlink(env);

        WriteNetlinkAddr(env, AddrBuf, 0, 0);
        Assert.Equal(0, await CallSysConnect(env, fd, AddrBuf, 12));

        env.WriteInt32(AddrBuf + 8, 12);
        Assert.Equal(0, await CallSysGetPeerName(env, fd, AddrBuf, AddrBuf + 8));
        var peer = env.ReadBytes(AddrBuf, 12);
        Assert.Equal(LinuxConstants.AF_NETLINK, BinaryPrimitives.ReadUInt16LittleEndian(peer));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(peer.AsSpan(4)));
    }

    [Fact]
    public async Task Netlink_Connect_NonZeroPortId_IsRejected()
    {
        using var env = new TestEnv();
        var fd = await OpenRouteNetlink(env);

        WriteNetlinkAddr(env, AddrBuf, 4242, 0);
        Assert.Equal(-(int)Errno.ECONNREFUSED, await CallSysConnect(env, fd, AddrBuf, 12));
    }

    [Fact]
    public async Task Netlink_GetPeerName_BeforeConnect_ReturnsEnotconn()
    {
        using var env = new TestEnv();
        var fd = await OpenRouteNetlink(env);

        env.WriteInt32(AddrBuf + 8, 12);
        Assert.Equal(-(int)Errno.ENOTCONN, await CallSysGetPeerName(env, fd, AddrBuf, AddrBuf + 8));
    }

    [Fact]
    public async Task Netlink_GetSockName_ReportsBoundPortId()
    {
        using var env = new TestEnv();
        var fd = await OpenRouteNetlink(env);
        WriteNetlinkAddr(env, AddrBuf, 0, 0);
        Assert.Equal(0, await CallSysBind(env, fd, AddrBuf, 12));

        env.WriteInt32(AddrBuf + 8, 12);
        Assert.Equal(0, await CallSysGetSockName(env, fd, AddrBuf, AddrBuf + 8));
        var local = env.ReadBytes(AddrBuf, 12);
        Assert.Equal(LinuxConstants.AF_NETLINK, BinaryPrimitives.ReadUInt16LittleEndian(local));
        Assert.Equal((uint)env.Process.TGID, BinaryPrimitives.ReadUInt32LittleEndian(local.AsSpan(4)));
    }

    // ── netlink: dumps ──────────────────────────────────────────────────────

    [Theory]
    [InlineData(LinuxConstants.RTM_GETLINK)]
    [InlineData(LinuxConstants.RTM_GETADDR)]
    [InlineData(LinuxConstants.RTM_GETROUTE)]
    [InlineData(LinuxConstants.RTM_GETRULE)]
    [InlineData(LinuxConstants.RTM_GETNEIGH)]
    public async Task Netlink_Dump_CompletionMatchesRequestingPortAndSequence(ushort type)
    {
        using var env = new TestEnv(NetworkMode.Private);
        var fd = await OpenRouteNetlink(env);
        WriteNetlinkAddr(env, AddrBuf, 0, 0);
        Assert.Equal(0, await CallSysBind(env, fd, AddrBuf, 12));

        const uint seq = 123;
        var port = (uint)env.Process.TGID;
        var request = BuildRequest(type,
            LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_DUMP, seq, new byte[16]);
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(12), port);
        await SendNetlink(env, fd, request);

        var messages = await Drain(env, fd);
        Assert.NotEmpty(messages);
        // Applications such as fastfetch validate both fields before checking
        // NLMSG_DONE. A mismatched terminator leads to a blocking recv forever.
        Assert.All(messages, msg =>
        {
            Assert.Equal(seq, BinaryPrimitives.ReadUInt32LittleEndian(msg.AsSpan(8)));
            Assert.Equal(port, BinaryPrimitives.ReadUInt32LittleEndian(msg.AsSpan(12)));
            Assert.NotEqual(0, BinaryPrimitives.ReadUInt16LittleEndian(msg.AsSpan(6))
                & LinuxConstants.NLM_F_MULTI);
        });
        var done = messages[^1];
        Assert.Equal(LinuxConstants.NLMSG_DONE, MessageType(done));
        Assert.Equal(20u, BinaryPrimitives.ReadUInt32LittleEndian(done));
        Assert.Equal(20, done.Length);
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(done.AsSpan(16)));
    }

    [Fact]
    public async Task Netlink_Dump_RepliesUseBoundPortNotUntrustedRequestHeader()
    {
        using var env = new TestEnv(NetworkMode.Private);
        var fd = await OpenRouteNetlink(env);
        const uint port = 0x4242;
        WriteNetlinkAddr(env, AddrBuf, port, 0);
        Assert.Equal(0, await CallSysBind(env, fd, AddrBuf, 12));
        // The request header's pid is zero, but the socket is explicitly bound.
        await SendNetlink(env, fd, BuildRequest(LinuxConstants.RTM_GETROUTE,
            LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_DUMP, 7, BuildRtmsg(0, 0)));
        var messages = await Drain(env, fd);
        Assert.NotEmpty(messages);
        Assert.Equal(LinuxConstants.NLMSG_DONE, MessageType(messages[^1]));
        Assert.All(messages,
            message => Assert.Equal(port, BinaryPrimitives.ReadUInt32LittleEndian(message.AsSpan(12))));
    }

    [Fact]
    public async Task Netlink_FirstSendAutoBindsAndUsesLocalPortForReplies()
    {
        using var env = new TestEnv(NetworkMode.Private);
        var fd = await OpenRouteNetlink(env);
        await SendNetlink(env, fd, BuildRequest(LinuxConstants.RTM_GETROUTE,
            LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_DUMP, 8, BuildRtmsg(0, 0)));
        env.WriteInt32(AddrBuf + 8, 12);
        Assert.Equal(0, await CallSysGetSockName(env, fd, AddrBuf, AddrBuf + 8));
        var port = BinaryPrimitives.ReadUInt32LittleEndian(env.ReadBytes(AddrBuf + 4, 4));
        Assert.Equal((uint)env.Process.TGID, port);
        var messages = await Drain(env, fd);
        Assert.NotEmpty(messages);
        Assert.Equal(LinuxConstants.NLMSG_DONE, MessageType(messages[^1]));
        Assert.All(messages,
            message => Assert.Equal(port, BinaryPrimitives.ReadUInt32LittleEndian(message.AsSpan(12))));
    }

    [Fact]
    public async Task Netlink_GetRoute_Dump_ReturnsRoutesThenDone()
    {
        using var env = new TestEnv(NetworkMode.Private);
        var fd = await OpenRouteNetlink(env);

        await SendNetlink(env, fd, BuildRequest(LinuxConstants.RTM_GETROUTE,
            LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_DUMP, 1, BuildRtmsg(0, 0)));

        var messages = await Drain(env, fd);
        Assert.NotEmpty(messages);
        Assert.Equal(LinuxConstants.NLMSG_DONE, MessageType(messages[^1]));
        Assert.Contains(messages, m => MessageType(m) == LinuxConstants.RTM_NEWROUTE);
    }

    [Fact]
    public async Task Netlink_GetRoute_Dump_ContainsDefaultRouteForPrivateNamespace()
    {
        using var env = new TestEnv(NetworkMode.Private);
        var fd = await OpenRouteNetlink(env);

        await SendNetlink(env, fd, BuildRequest(LinuxConstants.RTM_GETROUTE,
            LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_DUMP, 7, BuildRtmsg(0, 0)));

        var messages = await Drain(env, fd);
        var hasDefault = messages.Where(m => MessageType(m) == LinuxConstants.RTM_NEWROUTE)
            .Any(m => m[16 + 1] == 0 && HasAttr(m, 28, LinuxConstants.RTA_GATEWAY));
        Assert.True(hasDefault, "expected a default route carrying RTA_GATEWAY");
    }

    [Fact]
    public async Task Netlink_GetRule_Dump_ReturnsDefaultPolicyRules()
    {
        using var env = new TestEnv();
        var fd = await OpenRouteNetlink(env);

        await SendNetlink(env, fd, BuildRequest(LinuxConstants.RTM_GETRULE,
            LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_DUMP, 2, BuildRuleHdr()));

        var messages = await Drain(env, fd);
        Assert.Equal(LinuxConstants.NLMSG_DONE, MessageType(messages[^1]));

        var ruleMsgs = messages.Where(m => MessageType(m) == LinuxConstants.RTM_NEWRULE).ToList();
        Assert.NotEmpty(ruleMsgs);
        Assert.All(ruleMsgs, m =>
        {
            Assert.Equal(LinuxConstants.FR_ACT_TO_TBL, m[16 + 7]);
            Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(m.AsSpan(16 + 8, 4)));
        });

        var priorities = ruleMsgs
            .Select(m => ReadAttrU32(m, 28, LinuxConstants.FRA_PRIORITY))
            .ToList();
        Assert.Contains(0u, priorities);
        Assert.Contains(32766u, priorities);
        Assert.Contains(32767u, priorities);
    }

    // ── netlink: mutations ──────────────────────────────────────────────────

    [Fact]
    public async Task Netlink_NewRoute_AsRoot_AcksAndShowsUpInDump()
    {
        using var env = new TestEnv(NetworkMode.Private);
        env.MakePrivileged();
        var fd = await OpenRouteNetlink(env);

        var body = BuildRtmsg(24, LinuxConstants.RT_TABLE_MAIN);
        body = Concat(body, BuildAttrU32(LinuxConstants.RTA_OIF, 2));
        body = Concat(body, BuildAttrU32(LinuxConstants.RTA_PRIORITY, 100));
        body = Concat(body, BuildAttr(LinuxConstants.RTA_DST, new byte[] { 10, 0, 0, 0 }));

        await SendNetlink(env, fd, BuildRequest(LinuxConstants.RTM_NEWROUTE,
            LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_ACK | LinuxConstants.NLM_F_CREATE, 11, body));

        var ack = await Drain(env, fd);
        Assert.Single(ack);
        Assert.Equal(LinuxConstants.NLMSG_ERROR, MessageType(ack[0]));
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(ack[0].AsSpan(16, 4)));

        await SendNetlink(env, fd, BuildRequest(LinuxConstants.RTM_GETROUTE,
            LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_DUMP, 12, BuildRtmsg(0, 0)));
        var dumped = await Drain(env, fd);
        Assert.Contains(dumped, m => MessageType(m) == LinuxConstants.RTM_NEWROUTE &&
                                      m[16 + 1] == 24 &&
                                      ReadAttrU32(m, 28, LinuxConstants.RTA_PRIORITY) == 100);
    }

    [Fact]
    public async Task Netlink_NewRoute_Unprivileged_ReturnsEpermViaNlmsgError()
    {
        using var env = new TestEnv(NetworkMode.Private);
        env.MakeUnprivileged();
        var fd = await OpenRouteNetlink(env);

        var body = BuildRtmsg(24, LinuxConstants.RT_TABLE_MAIN);
        body = Concat(body, BuildAttrU32(LinuxConstants.RTA_OIF, 2));
        body = Concat(body, BuildAttr(LinuxConstants.RTA_DST, new byte[] { 10, 0, 0, 0 }));

        await SendNetlink(env, fd, BuildRequest(LinuxConstants.RTM_NEWROUTE,
            LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_ACK | LinuxConstants.NLM_F_CREATE, 21, body));

        var responses = await Drain(env, fd);
        Assert.Single(responses);
        Assert.Equal(LinuxConstants.NLMSG_ERROR, MessageType(responses[0]));
        Assert.Equal(-(int)Errno.EPERM, BinaryPrimitives.ReadInt32LittleEndian(responses[0].AsSpan(16, 4)));
    }

    [Fact]
    public async Task Netlink_DelRoute_RemovesRouteAndAcks()
    {
        using var env = new TestEnv(NetworkMode.Private);
        env.MakePrivileged();
        var fd = await OpenRouteNetlink(env);

        var add = Concat(BuildRtmsg(24, LinuxConstants.RT_TABLE_MAIN),
            Concat(BuildAttrU32(LinuxConstants.RTA_OIF, 2), BuildAttr(LinuxConstants.RTA_DST, new byte[] { 10, 1, 0, 0 })));
        await SendNetlink(env, fd, BuildRequest(LinuxConstants.RTM_NEWROUTE,
            LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_ACK | LinuxConstants.NLM_F_CREATE, 31, add));
        await Drain(env, fd);

        await SendNetlink(env, fd, BuildRequest(LinuxConstants.RTM_DELROUTE,
            LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_ACK, 32, add));
        var ack = await Drain(env, fd);
        Assert.Single(ack);
        Assert.Equal(LinuxConstants.NLMSG_ERROR, MessageType(ack[0]));
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(ack[0].AsSpan(16, 4)));

        await SendNetlink(env, fd, BuildRequest(LinuxConstants.RTM_GETROUTE,
            LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_DUMP, 33, BuildRtmsg(0, 0)));
        var dumped = await Drain(env, fd);
        Assert.DoesNotContain(dumped, m => MessageType(m) == LinuxConstants.RTM_NEWROUTE && m[16 + 1] == 24 &&
                                              m.Length > 32 && HasAttr(m, 28, LinuxConstants.RTA_DST) &&
                                              AttrPayload(m, 28, LinuxConstants.RTA_DST)[0] == 10 &&
                                              AttrPayload(m, 28, LinuxConstants.RTA_DST)[1] == 1);
    }

    [Fact]
    public async Task Netlink_NewRule_AsRoot_AddsRuleAndAcks()
    {
        using var env = new TestEnv();
        env.MakePrivileged();
        var fd = await OpenRouteNetlink(env);

        var body = BuildRuleHdr();
        body = Concat(body, BuildAttrU32(LinuxConstants.FRA_PRIORITY, 15000));
        body = Concat(body, BuildAttrU32(LinuxConstants.FRA_TABLE, LinuxConstants.RT_TABLE_MAIN));
        body = Concat(body, BuildAttrU32(LinuxConstants.FRA_FWMARK, 0x1234));

        await SendNetlink(env, fd, BuildRequest(LinuxConstants.RTM_NEWRULE,
            LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_ACK | LinuxConstants.NLM_F_CREATE, 41, body));

        var ack = await Drain(env, fd);
        Assert.Single(ack);
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(ack[0].AsSpan(16, 4)));

        await SendNetlink(env, fd, BuildRequest(LinuxConstants.RTM_GETRULE,
            LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_DUMP, 42, BuildRuleHdr()));
        var dumped = await Drain(env, fd);
        Assert.Contains(dumped, m => MessageType(m) == LinuxConstants.RTM_NEWRULE &&
                                      ReadAttrU32(m, 28, LinuxConstants.FRA_PRIORITY) == 15000);
    }

    [Fact]
    public async Task Netlink_DelRule_Unprivileged_ReturnsEperm()
    {
        using var env = new TestEnv();
        env.MakeUnprivileged();
        var fd = await OpenRouteNetlink(env);

        var body = Concat(BuildRuleHdr(), BuildAttrU32(LinuxConstants.FRA_PRIORITY, 32766));
        await SendNetlink(env, fd, BuildRequest(LinuxConstants.RTM_DELRULE,
            LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_ACK, 51, body));

        var responses = await Drain(env, fd);
        Assert.Single(responses);
        Assert.Equal(LinuxConstants.NLMSG_ERROR, MessageType(responses[0]));
        Assert.Equal(-(int)Errno.EPERM, BinaryPrimitives.ReadInt32LittleEndian(responses[0].AsSpan(16, 4)));
    }

    [Fact]
    public async Task Netlink_UnsupportedRequest_ReturnsNlmsgErrorInsteadOfSilentDrop()
    {
        using var env = new TestEnv();
        env.MakePrivileged();
        var fd = await OpenRouteNetlink(env);

        await SendNetlink(env, fd, BuildRequest(200, LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_ACK, 61,
            BuildRtmsg(0, 0)));

        var responses = await Drain(env, fd);
        Assert.Single(responses);
        Assert.Equal(LinuxConstants.NLMSG_ERROR, MessageType(responses[0]));
        Assert.Equal(-(int)Errno.EOPNOTSUPP, BinaryPrimitives.ReadInt32LittleEndian(responses[0].AsSpan(16, 4)));
    }

    // ── netlink: unsupported families ───────────────────────────────────────

    [Fact]
    public async Task Netlink_Xfrm_StillReturnsEprotonosupport()
    {
        using var env = new TestEnv();
        Assert.Equal(-(int)Errno.EPROTONOSUPPORT,
            await CallSysSocket(env, LinuxConstants.AF_NETLINK, LinuxConstants.SOCK_RAW, LinuxConstants.NETLINK_XFRM));
    }

    [Fact]
    public async Task Netlink_Uevent_GuestWriteInjectionStaysDisabled()
    {
        using var env = new TestEnv();
        var fd = await CallSysSocket(env, LinuxConstants.AF_NETLINK, LinuxConstants.SOCK_RAW,
            LinuxConstants.NETLINK_KOBJECT_UEVENT);
        Assert.True(fd >= 0);

        var payload = BuildRequest(LinuxConstants.RTM_NEWLINK, LinuxConstants.NLM_F_REQUEST, 71, BuildRtmsg(0, 0));
        env.WriteBytes(Scratch, payload);
        Assert.Equal(-(int)Errno.EOPNOTSUPP, await CallSysSendTo(env, (uint)fd, Scratch, (uint)payload.Length, 0));
    }

    // ── netlink: multicast notifications ────────────────────────────────────

    [Fact]
    public async Task Netlink_LinkGroupMember_ReceivesNotificationOnFlagChange()
    {
        using var env = new TestEnv();
        env.MakePrivileged();

        var listener = await OpenRouteNetlink(env);
        WriteNetlinkAddr(env, AddrBuf, 0, LinuxConstants.RTMGRP_LINK);
        Assert.Equal(0, await CallSysBind(env, listener, AddrBuf, 12));

        var ioctlFd = await OpenIoctlSocket(env);
        WriteIfreq(env, IfreqAddr, "lo");
        env.WriteUInt16(IfreqAddr + 16, 0);
        Assert.Equal(0, await CallSysIoctl(env, ioctlFd, LinuxConstants.SIOCSIFFLAGS, IfreqAddr));

        var notifications = await Drain(env, listener);
        Assert.Contains(notifications, m => MessageType(m) == LinuxConstants.RTM_NEWLINK);
    }

    [Fact]
    public async Task Netlink_GroupMembership_ViaSetsockopt_ReceivesAddressNotification()
    {
        using var env = new TestEnv();
        env.MakePrivileged();

        var listener = await OpenRouteNetlink(env);
        env.WriteInt32(Scratch, (int)LinuxConstants.RTMGRP_IPV4_IFADDR);
        Assert.Equal(0, await CallSysSetSockOpt(env, listener, LinuxConstants.SOL_NETLINK,
            LinuxConstants.NETLINK_ADD_MEMBERSHIP, Scratch, 4));

        var ioctlFd = await OpenIoctlSocket(env);
        WriteIfreq(env, IfreqAddr, "lo");
        WriteSockaddrIn(env, IfreqAddr + 16, IPAddress.Parse("127.0.0.2"));
        Assert.Equal(0, await CallSysIoctl(env, ioctlFd, LinuxConstants.SIOCSIFADDR, IfreqAddr));

        var notifications = await Drain(env, listener);
        Assert.Contains(notifications, m => MessageType(m) == LinuxConstants.RTM_NEWADDR);
    }

    // ── ioctl ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Ioctl_GetIfHwAddr_ReportsLoopbackAndEtherTypes()
    {
        using var env = new TestEnv(NetworkMode.Private);
        var fd = await OpenIoctlSocket(env);

        WriteIfreq(env, IfreqAddr, "lo");
        Assert.Equal(0, await CallSysIoctl(env, fd, LinuxConstants.SIOCGIFHWADDR, IfreqAddr));
        var lo = env.ReadBytes(IfreqAddr, IfreqSize(env));
        Assert.Equal(LinuxConstants.ARPHRD_LOOPBACK, BinaryPrimitives.ReadUInt16LittleEndian(lo.AsSpan(16)));

        WriteIfreq(env, IfreqAddr, "eth0");
        Assert.Equal(0, await CallSysIoctl(env, fd, LinuxConstants.SIOCGIFHWADDR, IfreqAddr));
        var eth = env.ReadBytes(IfreqAddr, IfreqSize(env));
        Assert.Equal(LinuxConstants.ARPHRD_ETHER, BinaryPrimitives.ReadUInt16LittleEndian(eth.AsSpan(16)));
        Assert.Equal(0x02, eth[18]);
        Assert.Equal(0x42, eth[19]);
    }

    [Fact]
    public async Task Ioctl_SetIfFlags_AsRoot_UpdatesLiveState()
    {
        using var env = new TestEnv();
        env.MakePrivileged();
        var fd = await OpenIoctlSocket(env);

        WriteIfreq(env, IfreqAddr, "lo");
        env.WriteUInt16(IfreqAddr + 16, 0);
        Assert.Equal(0, await CallSysIoctl(env, fd, LinuxConstants.SIOCSIFFLAGS, IfreqAddr));

        WriteIfreq(env, IfreqAddr, "lo");
        Assert.Equal(0, await CallSysIoctl(env, fd, LinuxConstants.SIOCGIFFLAGS, IfreqAddr));
        Assert.Equal(0, env.ReadUInt16(IfreqAddr + 16));
    }

    [Fact]
    public async Task Ioctl_SetAddrNetmaskMtu_AsRoot_MutateLiveState()
    {
        using var env = new TestEnv(NetworkMode.Private);
        env.MakePrivileged();
        var fd = await OpenIoctlSocket(env);

        WriteIfreq(env, IfreqAddr, "eth0");
        WriteSockaddrIn(env, IfreqAddr + 16, IPAddress.Parse("10.89.0.5"));
        Assert.Equal(0, await CallSysIoctl(env, fd, LinuxConstants.SIOCSIFADDR, IfreqAddr));

        WriteIfreq(env, IfreqAddr, "eth0");
        WriteSockaddrIn(env, IfreqAddr + 16, IPAddress.Parse("255.255.255.0"));
        Assert.Equal(0, await CallSysIoctl(env, fd, LinuxConstants.SIOCSIFNETMASK, IfreqAddr));

        WriteIfreq(env, IfreqAddr, "eth0");
        env.WriteInt32(IfreqAddr + 16, 1400);
        Assert.Equal(0, await CallSysIoctl(env, fd, LinuxConstants.SIOCSIFMTU, IfreqAddr));

        WriteIfreq(env, IfreqAddr, "eth0");
        Assert.Equal(0, await CallSysIoctl(env, fd, LinuxConstants.SIOCGIFADDR, IfreqAddr));
        Assert.Equal(IPAddress.Parse("10.89.0.5"), ReadSockaddrIn(env, IfreqAddr + 16));

        WriteIfreq(env, IfreqAddr, "eth0");
        Assert.Equal(0, await CallSysIoctl(env, fd, LinuxConstants.SIOCGIFNETMASK, IfreqAddr));
        Assert.Equal(IPAddress.Parse("255.255.255.0"), ReadSockaddrIn(env, IfreqAddr + 16));

        WriteIfreq(env, IfreqAddr, "eth0");
        Assert.Equal(0, await CallSysIoctl(env, fd, LinuxConstants.SIOCGIFMTU, IfreqAddr));
        Assert.Equal(1400, env.ReadInt32(IfreqAddr + 16));
    }

    [Fact]
    public async Task Ioctl_SetIfMtu_InvalidValue_ReturnsEinval()
    {
        using var env = new TestEnv();
        env.MakePrivileged();
        var fd = await OpenIoctlSocket(env);

        WriteIfreq(env, IfreqAddr, "lo");
        env.WriteInt32(IfreqAddr + 16, 10);
        Assert.Equal(-(int)Errno.EINVAL, await CallSysIoctl(env, fd, LinuxConstants.SIOCSIFMTU, IfreqAddr));
    }

    [Fact]
    public async Task Ioctl_Setters_Unprivileged_ReturnEperm()
    {
        using var env = new TestEnv();
        env.MakeUnprivileged();
        var fd = await OpenIoctlSocket(env);

        WriteIfreq(env, IfreqAddr, "lo");
        env.WriteUInt16(IfreqAddr + 16, 0);
        Assert.Equal(-(int)Errno.EPERM, await CallSysIoctl(env, fd, LinuxConstants.SIOCSIFFLAGS, IfreqAddr));

        WriteIfreq(env, IfreqAddr, "lo");
        WriteSockaddrIn(env, IfreqAddr + 16, IPAddress.Parse("127.0.0.9"));
        Assert.Equal(-(int)Errno.EPERM, await CallSysIoctl(env, fd, LinuxConstants.SIOCSIFADDR, IfreqAddr));

        WriteIfreq(env, IfreqAddr, "lo");
        env.WriteInt32(IfreqAddr + 16, 1400);
        Assert.Equal(-(int)Errno.EPERM, await CallSysIoctl(env, fd, LinuxConstants.SIOCSIFMTU, IfreqAddr));
    }

    [Fact]
    public async Task Ioctl_UnknownInterface_ReturnsEnodev()
    {
        using var env = new TestEnv();
        env.MakePrivileged();
        var fd = await OpenIoctlSocket(env);

        WriteIfreq(env, IfreqAddr, "wlan9");
        Assert.Equal(-(int)Errno.ENODEV, await CallSysIoctl(env, fd, LinuxConstants.SIOCGIFFLAGS, IfreqAddr));
        Assert.Equal(-(int)Errno.ENODEV, await CallSysIoctl(env, fd, LinuxConstants.SIOCSIFMTU, IfreqAddr));
    }

    [Fact]
    public async Task Ioctl_GetIfConf_UsesGuestIfreqAbiSize()
    {
        using var env = new TestEnv(NetworkMode.Private);
        var fd = await OpenIoctlSocket(env);

        var wordSize = env.Engine.IsAArch64 ? 8 : 4;
        var ifreqSize = IfreqSize(env);
        var ifreqPtr = IfreqAddr + 64;
        env.WriteInt32(AddrBuf, ifreqSize * 4);
        if (env.Engine.IsAArch64)
        {
            var ptr = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(ptr, ifreqPtr);
            env.WriteBytes(AddrBuf + (uint)wordSize, ptr);
        }
        else
        {
            env.WriteUInt32(AddrBuf + (uint)wordSize, ifreqPtr);
        }

        Assert.Equal(0, await CallSysIoctl(env, fd, LinuxConstants.SIOCGIFCONF, AddrBuf));
        var reported = env.ReadInt32(AddrBuf);
        Assert.Equal(0, reported % ifreqSize);
        Assert.True(reported >= ifreqSize);
    }

    // ── /proc ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task ProcNet_Dev_ListsGuestInterfaces()
    {
        using var env = new TestEnv(NetworkMode.Private);
        var text = await ReadProcFile(env, "/proc/net/dev");
        Assert.Contains("lo:", text);
        Assert.Contains("eth0:", text);
    }

    [Fact]
    public async Task ProcNet_Route_ReportsMainTableRoutes()
    {
        using var env = new TestEnv(NetworkMode.Private);
        var text = await ReadProcFile(env, "/proc/net/route");
        Assert.Contains("Iface", text);
        Assert.Contains("lo", text);
        Assert.Contains("eth0", text);
        // default route: destination and mask both all-zero
        Assert.Contains("00000000	", text);
    }

    [Fact]
    public async Task ProcSys_NetIpv4_KnobsAreReadableAndWritableByRoot()
    {
        using var env = new TestEnv();
        env.MakePrivileged();

        Assert.Equal(1, await WriteProcFile(env, "/proc/sys/net/ipv4/conf/all/accept_redirects", "0"));
        Assert.Equal("0", (await ReadProcFile(env, "/proc/sys/net/ipv4/conf/all/accept_redirects")).Trim());

        Assert.Equal(1, await WriteProcFile(env, "/proc/sys/net/ipv4/fwmark_reflect", "1"));
        Assert.Equal("1", (await ReadProcFile(env, "/proc/sys/net/ipv4/fwmark_reflect")).Trim());

        Assert.Equal(1, await WriteProcFile(env, "/proc/sys/net/ipv4/tcp_fwmark_accept", "1"));
        Assert.Equal("1", (await ReadProcFile(env, "/proc/sys/net/ipv4/tcp_fwmark_accept")).Trim());

        Assert.Equal(12, await WriteProcFile(env, "/proc/sys/net/ipv4/ping_group_range", "0 2147483647"));
        Assert.Equal("0 2147483647",
            (await ReadProcFile(env, "/proc/sys/net/ipv4/ping_group_range")).Trim());
    }

    [Fact]
    public async Task ProcSys_NetIpv4_UnprivilegedWriteIsDenied()
    {
        using var env = new TestEnv();
        env.MakeUnprivileged();

        var rc = await WriteProcFile(env, "/proc/sys/net/ipv4/conf/all/accept_redirects", "0");
        Assert.True(rc == -(int)Errno.EACCES || rc == -(int)Errno.EPERM,
            $"expected EACCES/EPERM for an unprivileged sysctl write, got {rc}");
    }

    [Fact]
    public async Task ProcSys_NetIpv4_Eth0ConfDirectoryExists()
    {
        using var env = new TestEnv(NetworkMode.Private);
        var text = await ReadProcFile(env, "/proc/sys/net/ipv4/conf/eth0/accept_redirects");
        Assert.Equal("1", text.Trim());
    }

    [Fact]
    public async Task Netlink_SetAndGetSockOpt_SolSocketBufferSizes_RespectForceCapability()
    {
        using var env = new TestEnv();
        var fd = await OpenRouteNetlink(env);

        env.MakeUnprivileged();
        env.WriteInt32(Scratch, 1024 * 1024);
        Assert.Equal(-(int)Errno.EPERM, await CallSysSetSockOpt(env, fd, LinuxConstants.SOL_SOCKET,
            LinuxConstants.SO_RCVBUFFORCE, Scratch, 4));
        Assert.Equal(0, await CallSysSetSockOpt(env, fd, LinuxConstants.SOL_SOCKET,
            LinuxConstants.SO_RCVBUF, Scratch, 4));

        env.MakePrivileged();
        Assert.Equal(0, await CallSysSetSockOpt(env, fd, LinuxConstants.SOL_SOCKET,
            LinuxConstants.SO_RCVBUFFORCE, Scratch, 4));

        env.WriteInt32(Scratch + 16, 4);
        Assert.Equal(0, await env.Invoke("SysGetSockOpt", fd, (uint)LinuxConstants.SOL_SOCKET,
            (uint)LinuxConstants.SO_RCVBUF, Scratch + 32, Scratch + 16, 0u));
        Assert.Equal(4, env.ReadInt32(Scratch + 16));
        Assert.Equal(2 * 1024 * 1024, env.ReadInt32(Scratch + 32));

        Assert.Equal(0, await env.Invoke("SysGetSockOpt", fd, (uint)LinuxConstants.SOL_SOCKET,
            (uint)LinuxConstants.SO_DOMAIN, Scratch + 32, Scratch + 16, 0u));
        Assert.Equal(LinuxConstants.AF_NETLINK, env.ReadInt32(Scratch + 32));
    }

    [Fact]
    public async Task Netlink_NewLink_AsRoot_UpdatesInterfaceFlagsViaIfiChange()
    {
        using var env = new TestEnv(NetworkMode.Private);
        env.MakePrivileged();
        var nl = await OpenRouteNetlink(env);

        var body = new byte[16];
        body[0] = 0; // AF_UNSPEC
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(4, 4), 2); // eth0
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(8, 4), 0u); // clear IFF_UP
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(12, 4), LinuxConstants.IFF_UP);

        await SendNetlink(env, nl, BuildRequest(LinuxConstants.RTM_NEWLINK,
            LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_ACK, 71, body));
        var ack = await Drain(env, nl);
        Assert.Single(ack);
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(ack[0].AsSpan(16, 4)));

        var ioctlFd = await OpenIoctlSocket(env);
        WriteIfreq(env, IfreqAddr, "eth0");
        Assert.Equal(0, await CallSysIoctl(env, ioctlFd, LinuxConstants.SIOCGIFFLAGS, IfreqAddr));
        var flags = env.ReadUInt16(IfreqAddr + 16);
        Assert.Equal(0u, flags & LinuxConstants.IFF_UP);
        Assert.NotEqual(0u, flags & LinuxConstants.IFF_RUNNING);

        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(8, 4), LinuxConstants.IFF_UP);
        await SendNetlink(env, nl, BuildRequest(LinuxConstants.RTM_NEWLINK,
            LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_ACK, 72, body));
        await Drain(env, nl);

        WriteIfreq(env, IfreqAddr, "eth0");
        Assert.Equal(0, await CallSysIoctl(env, ioctlFd, LinuxConstants.SIOCGIFFLAGS, IfreqAddr));
        Assert.NotEqual(0u, env.ReadUInt16(IfreqAddr + 16) & LinuxConstants.IFF_UP);
    }

    [Fact]
    public async Task Netlink_SetAndGetSockOpt_PassCred_AndNoEnobufs_Succeed()
    {
        using var env = new TestEnv();
        var ueventFd = await CallSysSocket(env, LinuxConstants.AF_NETLINK,
            (uint)(LinuxConstants.SOCK_DGRAM | LinuxConstants.SOCK_CLOEXEC), LinuxConstants.NETLINK_KOBJECT_UEVENT);
        Assert.True(ueventFd >= 0);

        env.WriteInt32(Scratch, 1);
        Assert.Equal(0, await CallSysSetSockOpt(env, (uint)ueventFd, LinuxConstants.SOL_SOCKET,
            LinuxConstants.SO_PASSCRED, Scratch, 4));

        env.WriteInt32(Scratch + 16, 4);
        Assert.Equal(0, await env.Invoke("SysGetSockOpt", (uint)ueventFd, (uint)LinuxConstants.SOL_SOCKET,
            (uint)LinuxConstants.SO_PASSCRED, Scratch + 32, Scratch + 16, 0u));
        Assert.Equal(1, env.ReadInt32(Scratch + 32));

        Assert.Equal(0, await CallSysSetSockOpt(env, (uint)ueventFd, LinuxConstants.SOL_NETLINK,
            LinuxConstants.NETLINK_NO_ENOBUFS, Scratch, 4));
    }

    [Fact]
    public async Task ProcNet_IfInet6_IsEmptyReadableFile()
    {
        using var env = new TestEnv(NetworkMode.Private);
        var fd = await OpenPath(env, "/proc/net/if_inet6", FileFlags.O_RDONLY);
        Assert.True(fd >= 0);
        Assert.Equal(0, await CallSysRead(env, (uint)fd, Scratch, 128));
        await CallSysClose(env, (uint)fd);
    }

    [Fact]
    public async Task ProcSys_NetIpv6AndNeigh_AreReadableAndWritableByRoot_AndStableSecretStaysAbsent()
    {
        using var env = new TestEnv(NetworkMode.Private);
        env.MakePrivileged();

        Assert.Equal(1, await WriteProcFile(env, "/proc/sys/net/ipv6/conf/eth0/accept_ra", "2"));
        Assert.Equal("2", (await ReadProcFile(env, "/proc/sys/net/ipv6/conf/eth0/accept_ra")).Trim());
        Assert.Equal(5, await WriteProcFile(env, "/proc/sys/net/ipv6/conf/eth0/accept_ra_rt_table", "-1000"));
        Assert.Equal("-1000", (await ReadProcFile(env, "/proc/sys/net/ipv6/conf/eth0/accept_ra_rt_table")).Trim());
        Assert.Equal(1, await WriteProcFile(env, "/proc/sys/net/ipv6/conf/eth0/disable_ipv6", "1"));
        Assert.Equal("1", (await ReadProcFile(env, "/proc/sys/net/ipv6/conf/eth0/disable_ipv6")).Trim());
        Assert.Equal(2, await WriteProcFile(env, "/proc/sys/net/ipv4/neigh/eth0/ucast_solicit", "10"));
        Assert.Equal("10", (await ReadProcFile(env, "/proc/sys/net/ipv4/neigh/eth0/ucast_solicit")).Trim());
        Assert.Equal(4, await WriteProcFile(env, "/proc/sys/net/ipv6/neigh/eth0/retrans_time_ms", "1500"));
        Assert.Equal("1500", (await ReadProcFile(env, "/proc/sys/net/ipv6/neigh/eth0/retrans_time_ms")).Trim());
        Assert.Equal(1, await WriteProcFile(env, "/proc/sys/net/ipv4/ip_forward", "1"));
        Assert.Equal("1", (await ReadProcFile(env, "/proc/sys/net/ipv4/ip_forward")).Trim());
        Assert.Equal("60", (await ReadProcFile(env, "/proc/sys/net/ipv4/tcp_default_init_rwnd")).Trim());

        Assert.Equal(-(int)Errno.ENOENT, await OpenPath(env, "/proc/sys/net/ipv6/conf/eth0/stable_secret",
            FileFlags.O_WRONLY));

        env.MakeUnprivileged();
        Assert.Equal(-(int)Errno.EACCES, await WriteProcFile(env, "/proc/sys/net/ipv6/conf/eth0/accept_ra", "0"));
    }

    [Fact]
    public async Task Ioctl_SetIfAddr_ZeroAddress_ClearsIpv4Address_AndRtmNewAddrRestoresIt()
    {
        using var env = new TestEnv(NetworkMode.Private);
        env.MakePrivileged();

        var listener = await OpenRouteNetlink(env);
        WriteNetlinkAddr(env, AddrBuf, 0, LinuxConstants.RTMGRP_IPV4_IFADDR);
        Assert.Equal(0, await CallSysBind(env, listener, AddrBuf, 12));

        var ioctlFd = await OpenIoctlSocket(env);
        WriteIfreq(env, IfreqAddr, "eth0");
        WriteSockaddrIn(env, IfreqAddr + 16, IPAddress.Any);
        Assert.Equal(0, await CallSysIoctl(env, ioctlFd, LinuxConstants.SIOCSIFADDR, IfreqAddr));

        WriteIfreq(env, IfreqAddr, "eth0");
        Assert.Equal(-(int)Errno.EADDRNOTAVAIL, await CallSysIoctl(env, ioctlFd, LinuxConstants.SIOCGIFADDR, IfreqAddr));

        var body = new byte[8];
        body[0] = LinuxConstants.AF_INET;
        body[1] = 24;
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(4, 4), 2);
        body = Concat(body, BuildAttr(LinuxConstants.IFA_LOCAL, new byte[] { 10, 88, 0, 2 }));
        await SendNetlink(env, listener, BuildRequest(LinuxConstants.RTM_NEWADDR,
            LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_ACK | LinuxConstants.NLM_F_CREATE, 88, body));

        var msgs = await Drain(env, listener);
        Assert.Contains(msgs, m => MessageType(m) == LinuxConstants.RTM_DELADDR);
        Assert.Contains(msgs, m => MessageType(m) == LinuxConstants.RTM_NEWADDR);

        WriteIfreq(env, IfreqAddr, "eth0");
        Assert.Equal(0, await CallSysIoctl(env, ioctlFd, LinuxConstants.SIOCGIFADDR, IfreqAddr));
        Assert.Equal(IPAddress.Parse("10.88.0.2"), ReadSockaddrIn(env, IfreqAddr + 16));
    }

    [Fact]
    public async Task Netlink_RuleAndRoute_Ipv6UidRangeInterfaceWildcard_AndUnreachableRule_Work()
    {
        using var env = new TestEnv(NetworkMode.Private);
        env.MakePrivileged();
        var nl = await OpenRouteNetlink(env);

        var uidRange = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(uidRange.AsSpan(0, 4), 10000);
        BinaryPrimitives.WriteUInt32LittleEndian(uidRange.AsSpan(4, 4), 19999);

        var ruleBody = BuildRuleHdr();
        ruleBody[0] = LinuxConstants.AF_INET6;
        ruleBody[7] = (byte)LinuxConstants.FR_ACT_TO_TBL;
        ruleBody = Concat(ruleBody, BuildAttrU32(LinuxConstants.FRA_PRIORITY, 19000));
        ruleBody = Concat(ruleBody, BuildAttrU32(LinuxConstants.FRA_TABLE, 1002));
        ruleBody = Concat(ruleBody, BuildAttr(LinuxConstants.FRA_IIFNAME, Encoding.ASCII.GetBytes("lo\0")));
        ruleBody = Concat(ruleBody, BuildAttr(LinuxConstants.FRA_OIFNAME, Encoding.ASCII.GetBytes("eth0\0")));
        ruleBody = Concat(ruleBody, BuildAttr(LinuxConstants.FRA_UID_RANGE, uidRange));

        await SendNetlink(env, nl, BuildRequest(LinuxConstants.RTM_NEWRULE,
            LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_ACK | LinuxConstants.NLM_F_CREATE, 91, ruleBody));
        var ack1 = await Drain(env, nl);
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(ack1[0].AsSpan(16, 4)));

        // Wildcard table=0 delete matching Netd's clearTetheringRules pattern.
        var delRule = BuildRuleHdr();
        delRule[0] = LinuxConstants.AF_INET6;
        delRule = Concat(delRule, BuildAttrU32(LinuxConstants.FRA_PRIORITY, 19000));
        delRule = Concat(delRule, BuildAttr(LinuxConstants.FRA_IIFNAME, Encoding.ASCII.GetBytes("lo\0")));
        delRule = Concat(delRule, BuildAttr(LinuxConstants.FRA_OIFNAME, Encoding.ASCII.GetBytes("eth0\0")));
        delRule = Concat(delRule, BuildAttr(LinuxConstants.FRA_UID_RANGE, uidRange));
        await SendNetlink(env, nl, BuildRequest(LinuxConstants.RTM_DELRULE,
            LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_ACK, 92, delRule));
        var ack2 = await Drain(env, nl);
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(ack2[0].AsSpan(16, 4)));

        await SendNetlink(env, nl, BuildRequest(LinuxConstants.RTM_DELRULE,
            LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_ACK, 93, delRule));
        var ack3 = await Drain(env, nl);
        Assert.Equal(-(int)Errno.ENOENT, BinaryPrimitives.ReadInt32LittleEndian(ack3[0].AsSpan(16, 4)));

        // Unreachable rule + AF_INET6 throw route.
        var unreachableRule = BuildRuleHdr();
        unreachableRule[0] = LinuxConstants.AF_INET6;
        unreachableRule[7] = (byte)LinuxConstants.FR_ACT_UNREACHABLE;
        unreachableRule = Concat(unreachableRule, BuildAttrU32(LinuxConstants.FRA_PRIORITY, 32000));
        await SendNetlink(env, nl, BuildRequest(LinuxConstants.RTM_NEWRULE,
            LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_ACK | LinuxConstants.NLM_F_CREATE, 94, unreachableRule));

        var v6ThrowRoute = BuildRtmsg(0, 1002);
        v6ThrowRoute[0] = LinuxConstants.AF_INET6;
        v6ThrowRoute[7] = LinuxConstants.RTN_THROW;
        await SendNetlink(env, nl, BuildRequest(LinuxConstants.RTM_NEWROUTE,
            LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_ACK | LinuxConstants.NLM_F_CREATE, 95, v6ThrowRoute));
        var routeAcks = await Drain(env, nl);
        Assert.All(routeAcks, a => Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(a.AsSpan(16, 4))));
    }

    [Fact]
    public async Task Netlink_NeighborProbe_AndDump_EmitReachableNotification()
    {
        using var env = new TestEnv(NetworkMode.Private);
        env.MakePrivileged();
        var nl = await OpenRouteNetlink(env);

        WriteNetlinkAddr(env, AddrBuf, 0, LinuxConstants.RTMGRP_NEIGH);
        Assert.Equal(0, await CallSysBind(env, nl, AddrBuf, 12));

        var ndmsg = new byte[12];
        ndmsg[0] = LinuxConstants.AF_INET;
        BinaryPrimitives.WriteInt32LittleEndian(ndmsg.AsSpan(4, 4), 2); // eth0
        BinaryPrimitives.WriteUInt16LittleEndian(ndmsg.AsSpan(8, 2), LinuxConstants.NUD_PROBE);
        var probe = Concat(ndmsg, BuildAttr(LinuxConstants.NDA_DST, new byte[] { 10, 88, 0, 1 }));
        await SendNetlink(env, nl, BuildRequest(LinuxConstants.RTM_NEWNEIGH,
            LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_ACK, 96, probe));

        var msgs = await Drain(env, nl);
        Assert.Contains(msgs, m => MessageType(m) == LinuxConstants.RTM_NEWNEIGH &&
                                    BinaryPrimitives.ReadUInt16LittleEndian(m.AsSpan(16 + 8, 2)) ==
                                    LinuxConstants.NUD_REACHABLE &&
                                    HasAttr(m, 28, LinuxConstants.NDA_LLADDR));

        var dumpReq = new byte[12];
        dumpReq[0] = LinuxConstants.AF_INET;
        await SendNetlink(env, nl, BuildRequest(LinuxConstants.RTM_GETNEIGH,
            LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_DUMP, 97, dumpReq));
        var dumped = await Drain(env, nl);
        Assert.Contains(dumped, m => MessageType(m) == LinuxConstants.RTM_NEWNEIGH);
    }

    [Fact]
    public async Task Netlink_WriteV_MultiIovecRouteRule_AddsAndListsRule()
    {
        using var env = new TestEnv(NetworkMode.Private);
        env.MakePrivileged();
        var nl = await OpenRouteNetlink(env);

        var body = Concat(BuildRuleHdr(),
            Concat(BuildAttrU32(LinuxConstants.FRA_PRIORITY, 12000),
                BuildAttrU32(LinuxConstants.FRA_TABLE, 1003)));
        var fullMsg = BuildRequest(LinuxConstants.RTM_NEWRULE,
            (ushort)(LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_CREATE | LinuxConstants.NLM_F_ACK),
            91, body);

        // Split the message across multiple iovecs (including a zero-length iovec) like AOSP netd's writev().
        env.WriteBytes(Scratch + 0x100, fullMsg.AsSpan(0, 16).ToArray());
        env.WriteBytes(Scratch + 0x200, fullMsg.AsSpan(16, 12).ToArray());
        env.WriteBytes(Scratch + 0x300, fullMsg.AsSpan(28).ToArray());

        var iovStride = (env.Engine.IsAArch64 ? 8 : 4) * 2;
        WriteIovec(env, AddrBuf, Scratch + 0x100, 16);
        WriteIovec(env, (uint)(AddrBuf + iovStride), Scratch + 0x180, 0);
        WriteIovec(env, (uint)(AddrBuf + 2 * iovStride), Scratch + 0x200, 12);
        WriteIovec(env, (uint)(AddrBuf + 3 * iovStride), Scratch + 0x300, (uint)(fullMsg.Length - 28));

        var written = await CallSysWriteV(env, nl, AddrBuf, 4);
        Assert.Equal(fullMsg.Length, written);

        var acks = await Drain(env, nl);
        var ack = Assert.Single(acks);
        Assert.Equal(LinuxConstants.NLMSG_ERROR, MessageType(ack));
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(ack.AsSpan(16, 4)));

        await SendNetlink(env, nl, BuildRequest(LinuxConstants.RTM_GETRULE,
            (ushort)(LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_DUMP), 92, BuildRuleHdr()));
        var rules = await Drain(env, nl);
        Assert.Contains(rules, m =>
            MessageType(m) == LinuxConstants.RTM_NEWRULE &&
            HasAttr(m, 28, LinuxConstants.FRA_PRIORITY) &&
            ReadAttrU32(m, 28, LinuxConstants.FRA_PRIORITY) == 12000 &&
            HasAttr(m, 28, LinuxConstants.FRA_TABLE) &&
            ReadAttrU32(m, 28, LinuxConstants.FRA_TABLE) == 1003);
    }

    [Fact]
    public async Task Netlink_DumpLinkAndAddr_EmitAndroidRtNetlinkFields()
    {
        using var env = new TestEnv(NetworkMode.Private);
        var nl = await OpenRouteNetlink(env);

        var rtGenMsg = new byte[4];
        await SendNetlink(env, nl, BuildRequest(LinuxConstants.RTM_GETLINK,
            (ushort)(LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_DUMP), 93, rtGenMsg));
        var links = await Drain(env, nl);
        var ethLink = Assert.Single(links, m =>
            MessageType(m) == LinuxConstants.RTM_NEWLINK &&
            HasAttr(m, 32, LinuxConstants.IFLA_IFNAME) &&
            Encoding.ASCII.GetString(AttrPayload(m, 32, LinuxConstants.IFLA_IFNAME)).TrimEnd('\0') == "eth0");
        Assert.Equal(0, ethLink[16]); // ifi_family == AF_UNSPEC (0)
        var ifiFlags = BinaryPrimitives.ReadUInt32LittleEndian(ethLink.AsSpan(24, 4));
        Assert.NotEqual(0u, ifiFlags & LinuxConstants.IFF_UP);
        Assert.NotEqual(0u, ifiFlags & LinuxConstants.IFF_LOWER_UP);

        await SendNetlink(env, nl, BuildRequest(LinuxConstants.RTM_GETADDR,
            (ushort)(LinuxConstants.NLM_F_REQUEST | LinuxConstants.NLM_F_DUMP), 94, rtGenMsg));
        var addrs = await Drain(env, nl);
        var ethAddr = Assert.Single(addrs, m =>
            MessageType(m) == LinuxConstants.RTM_NEWADDR &&
            HasAttr(m, 24, LinuxConstants.IFA_LABEL) &&
            Encoding.ASCII.GetString(AttrPayload(m, 24, LinuxConstants.IFA_LABEL)).TrimEnd('\0') == "eth0");
        Assert.Equal((byte)LinuxConstants.IFA_F_PERMANENT, ethAddr[18]);
        Assert.True(HasAttr(ethAddr, 24, LinuxConstants.IFA_FLAGS));
        Assert.Equal(LinuxConstants.IFA_F_PERMANENT, ReadAttrU32(ethAddr, 24, LinuxConstants.IFA_FLAGS));
    }

    [Fact]
    public async Task Netlink_RecvMsg_WithPassCred_EmitsCredentialsAndMulticastAddr()
    {
        using var env = new TestEnv(NetworkMode.Private);
        env.MakePrivileged();

        var listenerFd = await CallSysSocket(env, LinuxConstants.AF_NETLINK, LinuxConstants.SOCK_DGRAM,
            LinuxConstants.NETLINK_ROUTE);
        Assert.True(listenerFd >= 0);

        env.WriteInt32(AddrBuf, 1);
        Assert.Equal(0, await CallSysSetSockOpt(env, (uint)listenerFd, (uint)LinuxConstants.SOL_SOCKET,
            (uint)LinuxConstants.SO_PASSCRED, AddrBuf, 4));

        WriteNetlinkAddr(env, AddrBuf + 32, 0, LinuxConstants.RTMGRP_IPV4_IFADDR);
        Assert.Equal(0, await CallSysBind(env, (uint)listenerFd, AddrBuf + 32, 12));

        var ioctlFd = await OpenIoctlSocket(env);
        WriteIfreq(env, IfreqAddr, "eth0");
        WriteSockaddrIn(env, IfreqAddr + 16, IPAddress.Parse("10.88.0.44"));
        Assert.Equal(0, await CallSysIoctl(env, ioctlFd, LinuxConstants.SIOCSIFADDR, IfreqAddr));

        var wordSize = env.Engine.IsAArch64 ? 8 : 4;
        var msgPtr = Scratch;
        var namePtr = Scratch + 0x100;
        var iovPtr = Scratch + 0x140;
        var dataPtr = Scratch + 0x200;
        var ctlPtr = Scratch + 0x800;

        env.WriteBytes(namePtr, new byte[12]);
        WriteIovec(env, iovPtr, dataPtr, 512);
        env.WriteBytes(ctlPtr, new byte[64]);
        WriteMsgHdr(env, msgPtr, namePtr, 12, iovPtr, 1, ctlPtr, 64, 0);

        var received = await CallSysRecvMsg(env, (uint)listenerFd, msgPtr, LinuxConstants.MSG_DONTWAIT);
        Assert.True(received > 16);

        var namelen = (uint)env.ReadInt32(msgPtr + (uint)wordSize);
        Assert.Equal(12u, namelen);
        var srcAddr = env.ReadBytes(namePtr, 12);
        Assert.Equal(LinuxConstants.AF_NETLINK, BinaryPrimitives.ReadUInt16LittleEndian(srcAddr.AsSpan(0, 2)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(srcAddr.AsSpan(4, 4)));
        Assert.Equal(LinuxConstants.RTMGRP_IPV4_IFADDR, BinaryPrimitives.ReadUInt32LittleEndian(srcAddr.AsSpan(8, 4)));

        var headerSize = wordSize + 8;
        var expectedCtlLen = (headerSize + 12 + wordSize - 1) & ~(wordSize - 1);
        var outCtlLen = env.Engine.IsAArch64
            ? (int)BinaryPrimitives.ReadUInt64LittleEndian(env.ReadBytes(msgPtr + (uint)(5 * wordSize), 8))
            : env.ReadInt32(msgPtr + (uint)(5 * wordSize));
        Assert.Equal(expectedCtlLen, outCtlLen);

        var outFlags = env.ReadInt32(msgPtr + (uint)(6 * wordSize));
        Assert.Equal(0, outFlags & LinuxConstants.MSG_CTRUNC);

        var cmsg = env.ReadBytes(ctlPtr, outCtlLen);
        var cmsgLen = env.Engine.IsAArch64
            ? (int)BinaryPrimitives.ReadUInt64LittleEndian(cmsg.AsSpan(0, 8))
            : BinaryPrimitives.ReadInt32LittleEndian(cmsg.AsSpan(0, 4));
        Assert.Equal(headerSize + 12, cmsgLen);
        Assert.Equal(LinuxConstants.SOL_SOCKET, BinaryPrimitives.ReadInt32LittleEndian(cmsg.AsSpan(wordSize, 4)));
        Assert.Equal(LinuxConstants.SCM_CREDENTIALS,
            BinaryPrimitives.ReadInt32LittleEndian(cmsg.AsSpan(wordSize + 4, 4)));
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(cmsg.AsSpan(headerSize, 4)));
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(cmsg.AsSpan(headerSize + 4, 4)));
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(cmsg.AsSpan(headerSize + 8, 4)));

        var firstPayload = env.ReadBytes(dataPtr, received);
        Assert.Equal(LinuxConstants.RTM_DELADDR, MessageType(firstPayload));

        env.WriteBytes(namePtr, new byte[12]);
        env.WriteBytes(ctlPtr, new byte[64]);
        WriteMsgHdr(env, msgPtr, namePtr, 12, iovPtr, 1, ctlPtr, 64, 0);
        var secondReceived = await CallSysRecvMsg(env, (uint)listenerFd, msgPtr, LinuxConstants.MSG_DONTWAIT);
        Assert.True(secondReceived > 16);
        var secondPayload = env.ReadBytes(dataPtr, secondReceived);
        Assert.Equal(LinuxConstants.RTM_NEWADDR, MessageType(secondPayload));
    }

    [Fact]
    public async Task Netlink_ClonedSyscallManager_SharesGuestNetworkStateAndPropagatesEvents()
    {
        using var env = new TestEnv(NetworkMode.Private);
        var listener = await CallSysSocket(env, LinuxConstants.AF_NETLINK, LinuxConstants.SOCK_DGRAM,
            LinuxConstants.NETLINK_ROUTE);
        Assert.True(listener >= 0);

        WriteNetlinkAddr(env, AddrBuf, 0, LinuxConstants.RTMGRP_IPV4_IFADDR);
        Assert.Equal(0, await CallSysBind(env, (uint)listener, AddrBuf, 12));

        var child = env.SyscallManager.Clone(env.Vma, shareFiles: false, shareFs: true);
        Assert.Same(env.SyscallManager.GuestNetworkState, child.GuestNetworkState);
        Assert.Equal(0, child.GuestNetworkState.SetInterfaceIpv4Address("eth0", IPAddress.Parse("10.88.0.77"), 24));

        var messages = await Drain(env, (uint)listener);
        Assert.Contains(messages, m => MessageType(m) == LinuxConstants.RTM_NEWADDR);
    }

    // ── helpers ─────────────────────────────────────────────────────────────

    private static ushort MessageType(byte[] message)
    {
        return BinaryPrimitives.ReadUInt16LittleEndian(message.AsSpan(4, 2));
    }

    private static bool HasAttr(byte[] message, int offset, ushort type)
    {
        while (offset + 4 <= message.Length)
        {
            var len = BinaryPrimitives.ReadUInt16LittleEndian(message.AsSpan(offset, 2));
            var attrType = BinaryPrimitives.ReadUInt16LittleEndian(message.AsSpan(offset + 2, 2));
            if (len < 4 || offset + len > message.Length) return false;
            if (attrType == type) return true;
            offset += (len + 3) & ~3;
        }

        return false;
    }

    private static byte[] AttrPayload(byte[] message, int offset, ushort type)
    {
        while (offset + 4 <= message.Length)
        {
            var len = BinaryPrimitives.ReadUInt16LittleEndian(message.AsSpan(offset, 2));
            var attrType = BinaryPrimitives.ReadUInt16LittleEndian(message.AsSpan(offset + 2, 2));
            if (len < 4 || offset + len > message.Length) return [];
            if (attrType == type) return message.AsSpan(offset + 4, len - 4).ToArray();
            offset += (len + 3) & ~3;
        }

        return [];
    }

    private static uint ReadAttrU32(byte[] message, int offset, ushort type)
    {
        var payload = AttrPayload(message, offset, type);
        return payload.Length >= 4 ? BinaryPrimitives.ReadUInt32LittleEndian(payload) : 0;
    }

    private static byte[] Concat(byte[] left, byte[] right)
    {
        var result = new byte[left.Length + right.Length];
        left.CopyTo(result, 0);
        right.CopyTo(result, left.Length);
        return result;
    }

    private static byte[] BuildRequest(ushort type, ushort flags, uint seq, byte[] body)
    {
        var len = 16 + body.Length;
        var msg = new byte[(len + 3) & ~3];
        BinaryPrimitives.WriteUInt32LittleEndian(msg.AsSpan(0, 4), (uint)len);
        BinaryPrimitives.WriteUInt16LittleEndian(msg.AsSpan(4, 2), type);
        BinaryPrimitives.WriteUInt16LittleEndian(msg.AsSpan(6, 2), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(msg.AsSpan(8, 4), seq);
        BinaryPrimitives.WriteUInt32LittleEndian(msg.AsSpan(12, 4), 0);
        body.CopyTo(msg, 16);
        return msg;
    }

    private static byte[] BuildRtmsg(byte dstLen, int table)
    {
        var body = new byte[12];
        body[0] = LinuxConstants.AF_INET;
        body[1] = dstLen;
        body[4] = (byte)table;
        body[5] = LinuxConstants.RTPROT_BOOT;
        body[6] = LinuxConstants.RT_SCOPE_UNIVERSE;
        body[7] = LinuxConstants.RTN_UNICAST;
        return body;
    }

    private static byte[] BuildRuleHdr()
    {
        var body = new byte[12];
        body[0] = LinuxConstants.AF_INET;
        body[7] = LinuxConstants.FR_ACT_TO_TBL;
        return body;
    }

    private static byte[] BuildAttr(ushort type, byte[] payload)
    {
        var len = 4 + payload.Length;
        var attr = new byte[(len + 3) & ~3];
        BinaryPrimitives.WriteUInt16LittleEndian(attr.AsSpan(0, 2), (ushort)len);
        BinaryPrimitives.WriteUInt16LittleEndian(attr.AsSpan(2, 2), type);
        payload.CopyTo(attr, 4);
        return attr;
    }

    private static byte[] BuildAttrU32(ushort type, uint value)
    {
        var payload = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, value);
        return BuildAttr(type, payload);
    }

    private static int IfreqSize(TestEnv env) => env.Engine.IsAArch64 ? 40 : 32;

    private static void WriteIfreq(TestEnv env, uint addr, string name)
    {
        var ifreq = new byte[IfreqSize(env)];
        var bytes = Encoding.ASCII.GetBytes(name);
        Array.Copy(bytes, ifreq, Math.Min(bytes.Length, LinuxConstants.IFNAMSIZ - 1));
        env.WriteBytes(addr, ifreq);
    }

    private static void WriteSockaddrIn(TestEnv env, uint addr, IPAddress ip)
    {
        var sockaddr = new byte[16];
        BinaryPrimitives.WriteUInt16LittleEndian(sockaddr.AsSpan(0, 2), LinuxConstants.AF_INET);
        ip.GetAddressBytes().CopyTo(sockaddr, 4);
        env.WriteBytes(addr, sockaddr);
    }

    private static IPAddress ReadSockaddrIn(TestEnv env, uint addr)
    {
        var sockaddr = env.ReadBytes(addr, 16);
        return new IPAddress(sockaddr.AsSpan(4, 4).ToArray());
    }

    private static void WriteNetlinkAddr(TestEnv env, uint addr, uint portId, uint groups)
    {
        var raw = new byte[12];
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(0, 2), LinuxConstants.AF_NETLINK);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(4, 4), portId);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(8, 4), groups);
        env.WriteBytes(addr, raw);
    }

    private static async Task<uint> OpenRouteNetlink(TestEnv env)
    {
        var fd = await CallSysSocket(env, LinuxConstants.AF_NETLINK,
            (uint)(LinuxConstants.SOCK_RAW | LinuxConstants.SOCK_NONBLOCK), LinuxConstants.NETLINK_ROUTE);
        Assert.True(fd >= 0);
        return (uint)fd;
    }

    private static async Task<uint> OpenIoctlSocket(TestEnv env)
    {
        var fd = await CallSysSocket(env, LinuxConstants.AF_INET, LinuxConstants.SOCK_DGRAM, 0);
        Assert.True(fd >= 0);
        return (uint)fd;
    }

    private static async Task SendNetlink(TestEnv env, uint fd, byte[] request)
    {
        env.WriteBytes(Scratch, request);
        var rc = await CallSysSendTo(env, fd, Scratch, (uint)request.Length, 0);
        Assert.Equal((int)request.Length, rc);
    }

    private static async Task<List<byte[]>> Drain(TestEnv env, uint fd)
    {
        var messages = new List<byte[]>();
        for (var i = 0; i < 64; i++)
        {
            var rc = await CallSysRecvFrom(env, fd, Scratch, 8192, LinuxConstants.MSG_DONTWAIT);
            if (rc == -(int)Errno.EAGAIN) break;
            Assert.True(rc > 0, $"unexpected recv rc {rc}");
            messages.Add(env.ReadBytes(Scratch, rc));
        }

        return messages;
    }

    private static async Task<string> ReadProcFile(TestEnv env, string path)
    {
        var fd = await OpenPath(env, path, FileFlags.O_RDONLY);
        Assert.True(fd >= 0, $"open({path}) failed with {fd}");
        var read = await CallSysRead(env, (uint)fd, Scratch, 8192);
        Assert.True(read > 0);
        await CallSysClose(env, (uint)fd);
        return Encoding.ASCII.GetString(env.ReadBytes(Scratch, read));
    }

    private static async Task<int> WriteProcFile(TestEnv env, string path, string value)
    {
        var fd = await OpenPath(env, path, FileFlags.O_WRONLY);
        if (fd < 0) return fd;

        var data = Encoding.ASCII.GetBytes(value);
        env.WriteBytes(Scratch, data);
        var rc = await CallSysWrite(env, (uint)fd, Scratch, (uint)data.Length);
        await CallSysClose(env, (uint)fd);
        return rc;
    }

    private static async Task<int> OpenPath(TestEnv env, string path, FileFlags flags)
    {
        var bytes = Encoding.ASCII.GetBytes(path + "\0");
        env.WriteBytes(PathAddr, bytes);
        return await CallSysOpen(env, PathAddr, (uint)flags, 0);
    }

    private static ValueTask<int> CallSysSocket(TestEnv env, uint domain, uint type, uint protocol)
    {
        return env.Invoke("SysSocket", domain, type, protocol, 0u, 0u, 0u);
    }

    private static ValueTask<int> CallSysBind(TestEnv env, uint fd, uint addrPtr, uint addrLen)
    {
        return env.Invoke("SysBind", fd, addrPtr, addrLen, 0u, 0u, 0u);
    }

    private static ValueTask<int> CallSysConnect(TestEnv env, uint fd, uint addrPtr, uint addrLen)
    {
        return env.Invoke("SysConnect", fd, addrPtr, addrLen, 0u, 0u, 0u);
    }

    private static ValueTask<int> CallSysGetSockName(TestEnv env, uint fd, uint addrPtr, uint addrLenPtr)
    {
        return env.Invoke("SysGetSockName", fd, addrPtr, addrLenPtr, 0u, 0u, 0u);
    }

    private static ValueTask<int> CallSysGetPeerName(TestEnv env, uint fd, uint addrPtr, uint addrLenPtr)
    {
        return env.Invoke("SysGetPeerName", fd, addrPtr, addrLenPtr, 0u, 0u, 0u);
    }

    private static ValueTask<int> CallSysSetSockOpt(TestEnv env, uint fd, uint level, uint optname, uint optval,
        uint optlen)
    {
        return env.Invoke("SysSetSockOpt", fd, level, optname, optval, optlen, 0u);
    }

    private static ValueTask<int> CallSysSendTo(TestEnv env, uint fd, uint bufPtr, uint len, uint flags)
    {
        return env.Invoke("SysSendTo", fd, bufPtr, len, flags, 0u, 0u);
    }

    private static ValueTask<int> CallSysRecvFrom(TestEnv env, uint fd, uint bufPtr, uint len, uint flags)
    {
        return env.Invoke("SysRecvFrom", fd, bufPtr, len, flags, 0u, 0u);
    }

    private static ValueTask<int> CallSysIoctl(TestEnv env, uint fd, uint request, uint arg)
    {
        return env.Invoke("SysIoctl", fd, request, arg, 0u, 0u, 0u);
    }

    private static ValueTask<int> CallSysOpen(TestEnv env, uint pathPtr, uint flags, uint mode)
    {
        return env.Invoke("SysOpen", pathPtr, flags, mode, 0u, 0u, 0u);
    }

    private static ValueTask<int> CallSysRead(TestEnv env, uint fd, uint bufPtr, uint len)
    {
        return env.Invoke("SysRead", fd, bufPtr, len, 0u, 0u, 0u);
    }

    private static ValueTask<int> CallSysWrite(TestEnv env, uint fd, uint bufPtr, uint len)
    {
        return env.Invoke("SysWrite", fd, bufPtr, len, 0u, 0u, 0u);
    }

    private static ValueTask<int> CallSysClose(TestEnv env, uint fd)
    {
        return env.Invoke("SysClose", fd, 0u, 0u, 0u, 0u, 0u);
    }

    private static ValueTask<int> CallSysWriteV(TestEnv env, uint fd, uint iovPtr, uint iovCount)
    {
        return env.Invoke("SysWriteV", fd, iovPtr, iovCount, 0u, 0u, 0u);
    }

    private static ValueTask<int> CallSysRecvMsg(TestEnv env, uint fd, uint msgPtr, uint flags)
    {
        return env.Invoke("SysRecvMsg", fd, msgPtr, flags, 0u, 0u, 0u);
    }

    private static void WriteIovec(TestEnv env, uint addr, uint iovBase, uint iovLen)
    {
        if (env.Engine.IsAArch64)
        {
            var raw = new byte[16];
            BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(0, 8), iovBase);
            BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(8, 8), iovLen);
            env.WriteBytes(addr, raw);
            return;
        }

        env.WriteUInt32(addr, iovBase);
        env.WriteUInt32(addr + 4, iovLen);
    }

    private static void WriteMsgHdr(TestEnv env, uint addr, uint namePtr, uint nameLen,
        uint iovPtr, uint iovLen, uint controlPtr, int controlLen, int flags)
    {
        var wordSize = env.Engine.IsAArch64 ? 8 : 4;
        var raw = new byte[wordSize == 8 ? 56 : 28];
        if (wordSize == 8)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(0, 8), namePtr);
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(8, 4), nameLen);
            BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(16, 8), iovPtr);
            BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(24, 8), iovLen);
            BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(32, 8), controlPtr);
            BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(40, 8), (uint)controlLen);
            BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(48, 4), flags);
        }
        else
        {
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(0, 4), namePtr);
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(4, 4), nameLen);
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(8, 4), iovPtr);
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(12, 4), iovLen);
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(16, 4), controlPtr);
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(20, 4), (uint)controlLen);
            BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(24, 4), flags);
        }

        env.WriteBytes(addr, raw);
    }

    private sealed class TestEnv : IDisposable
    {
        private readonly TestRuntimeFactory _runtime = new();

        public TestEnv(NetworkMode mode = NetworkMode.Host)
        {
            Engine = _runtime.CreateEngine();
            Vma = _runtime.CreateAddressSpace();
            SyscallManager = new SyscallManager(Engine, Vma, 0);
            Process = new Process(100, Vma, SyscallManager);
            Scheduler = new KernelScheduler();
            Task = new FiberTask(100, Process, Engine, Scheduler);
            Engine.Owner = Task;
            Task.Status = FiberTaskStatus.Waiting;

            SyscallManager.MountRootHostfs(".");
            SyscallManager.MountStandardProc();

            SyscallManager.NetworkMode = mode;
            if (mode == NetworkMode.Private)
                SyscallManager.GetOrCreatePrivateNetNamespace();

            MapUserPage(Scratch);
            MapUserPage(PathAddr);
            MapUserPage(IfreqAddr);
            MapUserPage(AddrBuf);
        }

        public Engine Engine { get; }
        public VMAManager Vma { get; }
        public Process Process { get; }
        public FiberTask Task { get; }
        public KernelScheduler Scheduler { get; }
        public SyscallManager SyscallManager { get; }

        public void MakePrivileged()
        {
            Process.EUID = 0;
            Process.SetCapability(Process.CapabilityNetAdmin, true, true, false);
        }

        public void MakeUnprivileged()
        {
            Process.EUID = 2000;
            Process.SetCapability(Process.CapabilityNetAdmin, false, false, false);
        }

        public void Dispose()
        {
            SyscallManager.Close();
            GC.KeepAlive(Task);
        }

        public ValueTask<int> Invoke(string methodName, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
        {
            var method = typeof(SyscallManager).GetMethod(methodName, BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(method);

            var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

            async void Entry()
            {
                var previous = Engine.CurrentSyscallManager;
                Engine.CurrentSyscallManager = SyscallManager;
                try
                {
                    var pending = (ValueTask<int>)method!.Invoke(SyscallManager, [Engine, a1, a2, a3, a4, a5, a6])!;
                    var rc = await pending;
                    tcs.TrySetResult(rc);
                }
                catch (TargetInvocationException ex) when (ex.InnerException != null)
                {
                    tcs.TrySetException(ex.InnerException);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
                finally
                {
                    Engine.CurrentSyscallManager = previous;
                    Scheduler.Running = false;
                    Scheduler.WakeUp();
                }
            }

            Task.Continuation = Entry;
            Scheduler.Running = true;
            Scheduler.Schedule(Task);
            Scheduler.Run();
            return new ValueTask<int>(tcs.Task);
        }

        public void MapUserPage(uint addr)
        {
            Vma.Mmap(addr, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "[test]", Engine);
            Assert.True(Vma.HandleFault(addr, true, Engine));
        }

        public void WriteInt32(uint addr, int value)
        {
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(buf, value);
            Assert.True(Engine.CopyToUser(addr, buf));
        }

        public void WriteUInt32(uint addr, uint value)
        {
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
            Assert.True(Engine.CopyToUser(addr, buf));
        }

        public void WriteUInt16(uint addr, ushort value)
        {
            Span<byte> buf = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(buf, value);
            Assert.True(Engine.CopyToUser(addr, buf));
        }

        public int ReadInt32(uint addr)
        {
            Span<byte> buf = stackalloc byte[4];
            Assert.True(Engine.CopyFromUser(addr, buf));
            return BinaryPrimitives.ReadInt32LittleEndian(buf);
        }

        public ushort ReadUInt16(uint addr)
        {
            Span<byte> buf = stackalloc byte[2];
            Assert.True(Engine.CopyFromUser(addr, buf));
            return BinaryPrimitives.ReadUInt16LittleEndian(buf);
        }

        public void WriteBytes(uint addr, byte[] data)
        {
            Assert.True(Engine.CopyToUser(addr, data));
        }

        public byte[] ReadBytes(uint addr, int len)
        {
            var data = new byte[len];
            Assert.True(Engine.CopyFromUser(addr, data));
            return data;
        }
    }
}
