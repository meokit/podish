# Android 13 Native private networking

## Scope

On Native (not Browser/WASM), `--network private` creates a guest IPv4
namespace on `10.88.0.0/24`, normally with `eth0 = 10.88.0.2/24` and
gateway `10.88.0.1`. `Fiberish.Core/Net/PrivateNetworkBackend.cs` allocates
addresses. The userspace smoltcp stack (`Fiberish.Netstack`) handles local
traffic; off-namespace TCP and UDP use host sockets through the private
egress NAT path in `Fiberish.Core/VFS/NetstackSocketInode.cs`. Host egress
is subject to `Fiberish.Core/Net/PrivateEgressPolicy.cs`, including its
destination, socket-mark and configured permission checks. This is not a
host NIC bridged into the guest.

The scope below is Android Ethernet provisioning and IPv4 connectivity,
including dual-stack clients using IPv4-mapped addresses, not a complete
Linux routing or IPv6 implementation.

## Implemented control plane

### Rtnetlink and interface ioctls (`382d062f`)

`Fiberish.Core/Net/GuestNetworkState.cs`,
`Fiberish.Core/VFS/NetlinkSocketInode.cs`,
`Fiberish.Core/Syscalls/SyscallHandlers.Socket.cs` and
`Fiberish.Core/Native/LinuxConstants.cs` implement the following guest
network ABI:

- `RTM_NEWLINK` accepts `AF_UNSPEC`; link reports include
  `IFF_LOWER_UP` when the interface is up.
- `RTM_NEWADDR`/`RTM_DELADDR` update IPv4 interface addresses and send
  address notifications. Address reports carry `IFA_FLAGS` with
  `IFA_F_PERMANENT`.
- `RTM_NEWROUTE`/`RTM_DELROUTE` track guest route entries, including
  types `RTN_THROW` and `RTN_UNREACHABLE`.
  `RTM_NEWRULE`/`RTM_DELRULE` preserve `FRA_IIFNAME`,
  `FRA_OIFNAME` and `FRA_UID_RANGE`; delete with table 0 matches any
  table subject to the other filter fields. Unreachable rules
  (`FR_ACT_UNREACHABLE`) and IPv6 route/rule bookkeeping are supported;
  this does not imply IPv6 forwarding or full policy routing.
- `RTM_GETNEIGH` dumps virtual IPv4 neighbors. A `RTM_NEWNEIGH`
  request with `NUD_PROBE` produces a synthetic `NUD_REACHABLE`
  notification with link-layer address.
- Subscribed sockets receive rtnetlink multicast notifications with the
  corresponding group in the source `sockaddr_nl` (kernel port ID 0).
  `SO_PASSCRED` provides kernel `SCM_CREDENTIALS` (PID/UID/GID 0).
  `recvmsg` sets output `MSG_TRUNC` for a truncated datagram and returns
  its original length when input `MSG_TRUNC` is set; an insufficient
  ancillary buffer sets `MSG_CTRUNC`.

The existing ioctl dispatcher
(`Fiberish.Core/Net/NetDeviceIoctlHelper.cs`) uses the same network state.
`SIOCSIFADDR` sets IPv4 and clears the address when given `0.0.0.0`;
`SIOCSIFNETMASK` and `SIOCSIFFLAGS` update the netmask and flags.
Queries include `SIOCGIFCONF`, `SIOCGIFFLAGS`, `SIOCGIFADDR`,
`SIOCGIFNETMASK`, `SIOCGIFMTU`, `SIOCGIFINDEX`, `SIOCGIFTXQLEN`
and `SIOCGIFHWADDR`.

### Procfs and network sysctls (`bd7b6cb2`)

`Fiberish.Core/VFS/ProcFs.cs` and `Fiberish.Core/Syscalls/InotifyRuntimeState.cs`
expose an empty `/proc/net/if_inet6` and guest-local readable/writable
network configuration values. The implemented paths below are relative to
`/proc/sys/net/`; each `<iface>` is one of `all`, `default`, `lo`
or `eth0`.

| Path | Files |
| --- | --- |
| `ipv4/` | `fwmark_reflect`, `tcp_fwmark_accept`, `ip_forward`, `tcp_default_init_rwnd`, `ping_group_range` |
| `ipv4/conf/<iface>/` | `accept_redirects`, `send_redirects`, `rp_filter`, `forwarding`, `tag` |
| `ipv6/conf/<iface>/` | `accept_ra`, `accept_ra_rt_info_min_plen`, `accept_ra_rt_info_max_plen`, `accept_ra_rt_table`, `accept_redirects`, `addr_gen_mode`, `accept_dad`, `dad_transmits`, `disable_ipv6`, `forwarding`, `optimistic_dad`, `use_optimistic`, `use_oif_addrs_only`, `use_tempaddr` |
| `ipv4/neigh/<iface>/`, `ipv6/neigh/<iface>/` | `base_reachable_time_ms`, `retrans_time_ms`, `ucast_solicit`, `mcast_resolicit` |

These are stored configuration values, not an implementation of every
Linux sysctl's packet-processing effects. `ipv6/conf/eth0/stable_secret`
is deliberately absent (open returns `ENOENT`); Android netd reports
`EOPNOTSUPP` (95) from `setIPv6AddrGenMode` on that missing file and
continues provisioning.

### Socket ABI (`0dcbb2e8`)

`Fiberish.Core/Syscalls/SyscallHandlers.Socket.cs` and
`Fiberish.Core/VFS/NetstackSocketInode.cs` accept private-mode
`AF_INET6` TCP/UDP sockets with IPv4-mapped endpoints. A dual-stack bind
to IPv6Any (`::`) translates to `0.0.0.0`; mapped destinations
translate to IPv4 and use the existing IPv4 data path. Returned endpoints
are formatted back into the socket's IPv6 address family. `IPV6_V6ONLY`
disables this mapped path.

The private socket options include `SO_DOMAIN`, `SO_PROTOCOL`,
`SO_BROADCAST`, `SO_RCVTIMEO`/`SO_SNDTIMEO` (AArch64 64-bit timeval
and `_NEW` variants), and `IP_MULTICAST_ALL`.
`Fiberish.Core/Native/LinuxConstants.cs` defines the ABI constants;
`Fiberish.Core/VFS/HostSocketInode.cs` also reports
`SO_DOMAIN` and `SO_PROTOCOL` for host-mode sockets. UDP connect to an egress destination
at port 0 can succeed as a route probe after policy evaluation and local
bind, without making an invalid host UDP connection. Sending an actual
egress datagram to port 0 returns `EINVAL`.

### Shared process state (`6d1e89b4`)

`Fiberish.Core/Syscalls/SyscallManager.cs` passes the shared
`GuestNetworkState` holder through `Clone`, including lazy initialization.
Otherwise netd and NetworkStack can see distinct interface/address state:
IpClient does not receive the address notification and cannot finish
provisioning.

### DNS (`e468d9d6`)

`Podish.Core/ContainerRuntimeService.cs` configures
`PrivateEgressPolicy` via `ConfigurePrivateGatewayDns`: guest
gateway port 53 forwards to the first IPv4 upstream DNS server selected
from the runtime's DNS configuration, or the configured fallback if none
is IPv4. The forwarding path still consults egress policy; it does not
implement a new DNS server or bypass host policy.

## Native validation

### Build and boot

Use a Native SDK/build environment and an already prepared Android 13
ARM64 image with Binder and a working graphical/WebView fixture (see
[Android image build and launch](../android/README.md)). From the repository
root, publish:

```sh
out=/tmp/podish-native-private-cli
dotnet publish Podish.Cli/Podish.Cli.csproj -c Release -o "$out" \
  -p:FiberGuestI386=false -p:FibercpuBakingPreset=3m -p:AArch64Jit=ON
```

Do not omit `-p:AArch64Jit=ON`: the exact JIT launch
(`--cpu-opt JitMode=exact`) otherwise fails at startup with
`Requested JIT options require a JIT-enabled build` (observed in run7).

Use the fixture's normal Native launch arguments and mount overrides,
but select `Podish.Cli run --rm --android-binder --network private`
rather than host networking. The retained run8 fixture used
`--fs-backend overlay-tmpfs --memory 1536M --cpu-opt JitMode=exact`
and the Native GLES/Wayland compositor, booting
`localhost/podish-redroid13:stock /init` with the ReDroid boot properties.
The exact invocation, working directory's image state and volume files
are recorded under the diagnostic directory described below;
[the Native fixture launcher](../tests/android/games/native_launch.py)
constructs the launch command.

For the original local fixture only, if its external assets are still
available, the following reproduces the launch and guest diagnostic
collection using a fresh trial directory. Run from the repository root
with the diagnostic SDK environment:

```sh
DIAG_DIR=/tmp/podish-native-net-diag.kr9Rmq
export DOTNET_ROOT="$DIAG_DIR/dotnet-sdk" PATH="$DIAG_DIR/dotnet-sdk:$PATH"
export HOME="$DIAG_DIR/dotnet-home" TMPDIR="$DIAG_DIR/tmp"
export RUSTUP_HOME=/Users/jiangyiheng/.rustup CARGO_HOME=/Users/jiangyiheng/.cargo
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1

dotnet publish Podish.Cli/Podish.Cli.csproj -c Release -o "$DIAG_DIR/cli" \
  -p:FiberGuestI386=false -p:FibercpuBakingPreset=3m -p:AArch64Jit=ON
python3 "$DIAG_DIR/diag.py" "$DIAG_DIR" "run-$(date +%Y%m%d-%H%M%S)"
```

The temporary harness prepares a disposable image clone and invokes the
published CLI with `run --rm --android-binder --network private`; it
waits for boot completion and user 0 to unlock, then writes connectivity
and logcat dumps and captures the two WebView pages. It depends on
external local artifacts, not a checked-in end-to-end test.

### Acceptance checks

After boot and Ethernet validation, run these commands in the Android
guest shell. They must match the active Ethernet network (network ID 100
in the tested fresh boot; adjust the ID for a different allocation).
Capture logcat after the validation completes.

```sh
dumpsys connectivity > /data/local/tmp/private-connectivity.txt
logcat -d -v time > /data/local/tmp/private-logcat.txt
cd /data/local/tmp

grep -F 'NetworkAgentInfo{network{100}' private-connectivity.txt | \
  grep -E 'Capabilities: ([^ ]*&)?VALIDATED(&| |$)'
grep -F 'NetworkAgentInfo{network{100}' private-connectivity.txt | \
  grep -F 'InterfaceName: eth0 LinkAddresses: [ 10.88.0.2/24 ]' | \
  grep -F '0.0.0.0/0 -> 10.88.0.1'
grep -E 'D/NetworkMonitor/100.*PROBE_DNS.* OK' private-logcat.txt
grep -E 'D/NetworkMonitor/100.*PROBE_HTTP .*ret=204' private-logcat.txt
grep -E 'D/NetworkMonitor/100.*PROBE_HTTPS .*ret=204' private-logcat.txt
! grep -E '\[100 ETHERNET\] validation failed|EAFNOSUPPORT' private-logcat.txt
```

Expected: the first two pipelines print network 100 with
`Capabilities: ...&VALIDATED&...`, `eth0` at `10.88.0.2/24`
and the default route `0.0.0.0/0 -> 10.88.0.1`. Each probe grep
prints at least one positive match; the final grep prints nothing
and the negated command succeeds.

For the graphical gate, in the guest (with the WebView Browser Tester
installed), launch each page in turn and wait for it to render:

```sh
am start -W --user 0 -a android.intent.action.VIEW -d 'https://example.com/' \
  -n org.chromium.webview_shell/.WebViewBrowserActivity
```

Check the actual example.com page content in the Native display, not
just the URL or activity startup. Then repeat with:

```sh
am start -W --user 0 -a android.intent.action.VIEW -d 'https://www.google.com/' \
  -n org.chromium.webview_shell/.WebViewBrowserActivity
```

The Google homepage should visibly render. Do not count a blank page,
network error, or merely successful `am start` as a pass.

### Recorded run8 evidence (2026-12-09, guest UTC)

The local artifacts are in
`/tmp/podish-native-net-diag.kr9Rmq/run8/`; guest dumps are under
`trial/android-trial/output/`. The prior run completed with
`probe.exit = 0`. The retained connectivity dump shows network 100,
Ethernet connected, `VALIDATED`, `10.88.0.2/24` and
`0.0.0.0/0 -> 10.88.0.1`. Logcat records:

| Probe | Observed result |
| --- | --- |
| DNS connectivitycheck.gstatic.com | 211 ms, OK |
| DNS www.google.com | 276 ms, OK |
| HTTP generate_204 | `time=593ms ret=204` |
| HTTPS generate_204 | `time=779ms ret=204` |

Neither `[100 ETHERNET] validation failed` nor `EAFNOSUPPORT` occurs
in the retained logcat. `browser-1.png` shows example.com's
documentation-domain content; `browser-2.png` shows the rendered Google
homepage. The connectivity dump lists `8.8.8.8` as DNS, so the probes
establish ordinary DNS connectivity, not an isolated gateway-port-53
forwarding test.

To check the retained dumps on the host without booting again:

```sh
cd /tmp/podish-native-net-diag.kr9Rmq/run8/trial/android-trial/output
grep -F 'NetworkAgentInfo{network{100}' connectivity.txt | \
  grep -E 'Capabilities: ([^ ]*&)?VALIDATED(&| |$)'
grep -F 'NetworkAgentInfo{network{100}' connectivity.txt | \
  grep -F 'InterfaceName: eth0 LinkAddresses: [ 10.88.0.2/24 ]' | \
  grep -F '0.0.0.0/0 -> 10.88.0.1'
grep -E 'D/NetworkMonitor/100.*PROBE_DNS.* OK' logcat.txt
grep -E 'D/NetworkMonitor/100.*PROBE_HTTP .*ret=204' logcat.txt
grep -E 'D/NetworkMonitor/100.*PROBE_HTTPS .*ret=204' logcat.txt
! grep -E '\[100 ETHERNET\] validation failed|EAFNOSUPPORT' logcat.txt
```

### Managed regression tests

```sh
dotnet test Fiberish.Tests/Fiberish.Tests.csproj -c Release
```

The unfiltered suite passed on macOS arm64 with the diagnostic SDK:
2784 passed, 0 failed, 1 skipped (image-backed container restart, missing
`test_futex` guest asset). Relevant coverage includes
`Fiberish.Tests/Syscalls/NetControlPlaneTests.cs`,
`Fiberish.Tests/Podish/PrivateEgressNatTests.cs`, and
`Fiberish.Tests/Podish/ContainerRuntimeServiceDnsTests.cs`.
There is no separate `Podish.Tests/Podish.Tests.csproj` in this checkout.

## Known gaps

- No native IPv6 egress. Genuine IPv6 connect/send destinations return
  `ENETUNREACH`; genuine IPv6 bind returns `EADDRNOTAVAIL`. Only the
  IPv4-mapped data path is implemented.
- Opportunistic Private DNS (DNS over TLS) validation still fails:
  run8's `dnsresolver.txt` records `8.8.8.8:853` with
  `state=fail`. Ordinary DNS works.
- Browser/WASM is not covered by Native acceptance.
  `Podish.Core/AndroidDeviceConfig.cs` and the two request paths in
  `Podish.Browser/BrowserExports.cs` still select `NetworkMode.Host`.
  `Podish.Core/ContainerRuntimeService.cs` downgrades private mode to
  host on `IsBrowser()`; `Fiberish.Core/Syscalls/SyscallHandlers.Socket.cs`
  short-circuits Internet socket creation with `EAFNOSUPPORT`, and
  `Fiberish.Core/Net/PrivateEgressPolicy.cs` returns `-ENETUNREACH`
  on Browser. See [Browser Tailscale/DERP design](browser-tailscale-derp-design.md)
  for the separate design.
- No repository-owned automated Android private-network end-to-end
  regression script yet. The above diagnostic harness resides in
  `/tmp` and requires local fixtures.
