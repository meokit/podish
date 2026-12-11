# 方案 B 设计文档：Browser WASM 通过模块化 Rust Tailscale / DERP-over-WebSocket 接入网络

> **状态**：架构设计冻结（暂不实现）。按当前排期，优先级为**先打通 Native Android 13 联网**，再依据本文档启动 Browser 端原型验证（P0）。
> **前提与边界**：不自建面向公网的 WebSocket-to-SOCKS/TCP 出口网关；延续无内核 eBPF / 无 SELinux 约束，并保留既有共享 WebAssembly 线程与隔离契约。
>
> **关于本文记录的证据路径**：§7 之后大量 `/tmp/podish-*` 路径是当时实测机器的临时目录记录，现已不可读取（reboot 会清空）。当前布局见 `docs/browser-tailnet-runbook.md` 的 "Durable state"：工具链在 `$HOME/.podish/toolchain`，build/fixture/evidence 在仓库的 `artifacts/`（gitignored）。测量结论仍然有效，但这些路径本身不是可复读的产物。

---

## 1. 背景与方案选型原因

Browser 端（`Podish.Browser`）将容器与 Android 13 运行在受浏览器沙箱限制的 CoreCLR + Emscripten WASM 环境中，仅能使用 `fetch`/HTTP、`WebSocket`、`WebTransport` 或 `WebRTC`，不具备原生裸 TCP/UDP socket 与 `/dev/net/tun`。

综合评估四条可行路径后，放弃了另外三条路线并选定 **方案 B**：

- **放弃“直接编译整包 `tailscale-rs`”**：上游 `tailscale/tailscale-rs` 仅支持 Linux/macOS/Windows；其控制面与 DERP 传输（`ts_derp`、`ts_http_util`、`ts_control`）硬依赖 `tokio::net::TcpStream`、`hyper` 与 `tokio-rustls` (`aws-lc-rs`)，只走 TCP + HTTP `Upgrade: DERP`（浏览器 `fetch`/WS API 禁止伪造自定义 `Upgrade` 请求头）；`ts_netcheck` 依赖 `stun-rs` / UDP socket，`ts_netmon` 在非桌面平台走 `NoopMon`（`ty()` 为 `unimplemented!()`），`ts_runtime` 拉入 `wasm32` 不支持的 `tokio rt-multi-thread`，`ts_time` 使用桌面 `std::time`；更关键的是，`tailscale-rs` 目前尚不支持 **Exit Node**（上游 open issue `#405`）、**MagicDNS** 与 **私有 DERP**。
- **放弃“自建 WebSocket 出口网关”**：需要自研并长期运维公网代理解析与转发服务，承担滥用防控、流量合规与鉴权扩展成本。
- **暂不优先选“双 WASM（Go `tsconnect`）”**：虽然 WebVM 与官方 `cmd/tsconnect` 已证明可行，但会引入独立 Go runtime/GC 及约 16–20+ MB 的额外 WASM 体积，且上游 `tsconnect` 默认配置 `RouteAll: false`，仍需打补丁启用 Exit Node。
- **选定方案 B**：在既有 `Fiberish.Netstack`（基于 `smoltcp`）上新增面向虚拟隧道的 IP 网卡，仅复用纯无 IO（sans-io）的密码学、Noise/WireGuard 与序列化组件，传输层改由 JS 侧 `WebSocket` + 现有 SharedArrayBuffer（SAB）环形队列 + IRQ 唤醒承接，并自行实现兼容浏览器 `wss://` 的 `ts2021` 控制面、DERP 数据面、Exit Node 路由与 DNS 分发。

---

## 2. 当前仓库基础与现状缺口（已核实）

### 2.1 Browser WASM 宿主与原生库构建链路

- [Podish.Browser.csproj](../Podish.Browser/Podish.Browser.csproj) 采用 `Microsoft.NET.Sdk.WebAssembly`（`net12.0`、`RuntimeIdentifier=browser-wasm`、`UseMonoRuntime=false`、`EmccFlags -pthread`），要求共享内存运行时与产物一致性（经 `scripts/audit_shared_browser.py` 审计）。
- 原生静态库通过 `NativeFileReference` 链接进 Emscripten 模块（现已包含 `libfibercpu.a` 与 `libsqlite3.a`），而 [NativeLibraryResolver.cs](../Fiberish.Core/Native/NativeLibraryResolver.cs) 在 Browser 模式下会先通过 `NativeLibrary.TryLoad("__Internal", ...)` 解析 P/Invoke 符号。
- **当前缺口**：[Fiberish.Core.csproj](../Fiberish.Core/Fiberish.Core.csproj) 在 `IsBrowserWasm == true` 时跳过了 `BuildNetstackNative` 与原生库打包，`Podish.Browser.csproj` 也没有引入 `libfiberish_netstack.a`。

### 2.2 线程与异步通信模型

- [podish-worker.mjs](../Podish.Browser/frontend/public/podish-worker.mjs) 启动后校验 `SharedArrayBuffer`，[interrupt-controller.mjs](../Podish.Browser/frontend/public/interrupt-controller.mjs) 通过 `Atomics.wait(...)` 让 WASM 线程阻塞等待宿主中断。
- 现有的 `httpRpc`（[BrowserSabInterop.cs](../Podish.Browser/BrowserSabInterop.cs)、[BrowserHttpRpc.cs](../Podish.Browser/BrowserHttpRpc.cs) 与 [worker-client.js](../Podish.Browser/frontend/src/worker-client.js)）已确立成熟范式：**页面主线程负责事件循环与浏览器网络 IO，完成或失败后写入共享内存并触发 IRQ（如 `IrqHttpRpc`）唤醒 WASM Worker**。

### 2.3 Guest 网络控制面与浏览器端隔离门

- `Batch 1` 已在原生端建立共享的 [GuestNetworkState.cs](../Fiberish.Core/Net/GuestNetworkState.cs)、`NETLINK_ROUTE` / `ioctl` / `/proc/net` 控制面、[ContainerNetworkDiscovery.cs](../Podish.Core/Networking/ContainerNetworkDiscovery.cs) 与 [NetstackSocketInode.cs](../Fiberish.Core/VFS/NetstackSocketInode.cs)。
- [Fiberish.Netstack/Cargo.toml](../Fiberish.Netstack/Cargo.toml) 仅依赖无线程纯库 `smoltcp 0.12`（`alloc, std, medium-ip, proto-ipv4, socket-tcp, socket-udp, multicast`）；[src/lib.rs](../Fiberish.Netstack/src/lib.rs) 当前通过 `Loopback::new(Medium::Ip)` 构造纯环回命名空间。
- 浏览器模式下目前有四处策略门强制保持完全无网络状态：
  1. [BrowserExports.cs](../Podish.Browser/BrowserExports.cs) 与 [AndroidDeviceConfig.cs](../Podish.Core/AndroidDeviceConfig.cs) 将运行时固定为 `NetworkMode.Host`；
  2. [ContainerRuntimeService.cs](../Podish.Core/ContainerRuntimeService.cs) 在 `OperatingSystem.IsBrowser()` 下将 `NetworkMode.Private` 强制降级为 `NetworkMode.Host`；
  3. [SyscallHandlers.Socket.cs](../Fiberish.Core/Syscalls/SyscallHandlers.Socket.cs) 在 Browser 下对 `AF_INET` / `AF_INET6` 直接返回 `-EAFNOSUPPORT`；
  4. [PrivateEgressPolicy.cs](../Fiberish.Core/Net/PrivateEgressPolicy.cs) 在 Browser 下直接返回 `-ENETUNREACH`。

---

## 3. 浏览器 Tailscale + DERP 协议边界

根据上游 Tailscale Go 客户端（`cmd/tsconnect`、`control/controlhttp/client_js.go`、`derp/derphttp/websocket.go`、`cmd/derper`）与 Headscale（PR `#3359`）已验证的协议事实：

1. **Control Plane over WebSocket**：浏览器无法通过 `fetch` 发送自定义 `Upgrade` 头，因此控制面协商使用 `wss://<control-host>/ts2021?X-Tailscale-Handshake=<base64-init>`（子协议 `tailscale-control-protocol`），并在该二进制 WebSocket 流上运行 `controlbase` Noise IK 握手及后续 HTTP/2 / JSON 控制报文（用于节点注册、获取与订阅 `netmap`、接收 DERPMap 与 peer 列表）。
2. **DERP over WebSocket**：数据面中继使用 `wss://<derp-host>/derp`（子协议 `derp`），由 `derper` 原生开启（`derpserver.AddWebSocketSupport`，放行跨域连接且支持延迟探测端点）。
3. **Relay-only 传输现实**：浏览器中不存在原生 UDP/STUN/Disco P2P 打洞能力，所有出站与入站流量**全部通过 DERP 中继**，且在 WebSocket/TLS 内部再叠一层 WireGuard 端到端加密。
4. **Tailnet 互访 vs 访问公网互联网的本质区分**：
   - **Tailnet 内网互访（`100.64.0.0/10`）**：DERP 仅按节点公钥在 Tailnet 节点之间盲转发加密 WireGuard 帧；无需 Exit Node 即可访问同一 Tailnet 内的服务端/代理。
   - **让 Browser 里的 Android 13 直接上公网**：DERP 服务器**不会**代客户端解包 WireGuard 并代连公网目标。必须由用户在 Tailnet 中配置一台可用的 **Exit Node**，并由浏览器侧客户端选择该 Exit Node，将默认路由（`0.0.0.0/0`）与公网 DNS 转发到该 Exit Node 上完成出口 NAT。

---

## 4. 方案 B 总体架构设计

### 4.1 端到端数据通路

```text
Android Guest (WebView / app)
  │ connect / sendto / DNS
  ▼
Fiberish.Core (SyscallHandlers.Socket -> NetstackSocketInode)
  │ 本地 127.0.0.0/8 / 容器私网直走环回；Tailnet / 公网走 TUN-like 出口接口
  ▼
Fiberish.Netstack (libfiberish_netstack.a, wasm32-unknown-emscripten)
  ├─ smoltcp Interface (100.64.x.y + 0.0.0.0/0 默认路由, MTU ~1280)
  ├─ TailnetDevice (实现 smoltcp::phy::Device, Medium::Ip)
  └─ Rust Sans-IO 协议层
       ├─ Control/Netmap/Peer 状态机 (ts_noise + ts_control_serde)
       ├─ WireGuard 加密/解密与 Keepalive/Handshake (ts_tunnel + ts_keys)
       └─ DERP 帧封装/解封装 (ts_derp::frame)
  │ Tx/Rx 字节流帧经 SAB 环形缓冲区 + IRQ 唤醒
  ▼
JS 宿主传输层 (主线程或专用 net-worker，绝不放进阻塞中的 Emscripten Worker)
  ├─ Control WebSocket: wss://<control>/ts2021?X-Tailscale-Handshake=...
  ├─ DERP WebSocket(s): wss://<derp>/derp (subprotocol="derp")
  └─ 延迟探测 / OAuth 弹窗登录 / 节点密钥持久化 (OPFS 或 IndexedDB)
```

### 4.2 构建与链接方案

1. **Rust 交叉编译目标**：为 `Fiberish.Netstack` 增加 `wasm32-unknown-emscripten` 构建脚本或 MSBuild target，输出静态库 `libfiberish_netstack.a`（严格保持单线程无 OS 阻塞依赖，禁止引入 `tokio rt-multi-thread`、`hyper`、`aws-lc-rs`、`stun-rs`、`rtnetlink`）。
2. **静态链接接入**：在 [Podish.Browser.csproj](../Podish.Browser/Podish.Browser.csproj) 中按 `libfibercpu.a` / `libsqlite3.a` 同款方式添加 `<NativeFileReference Include=".../libfiberish_netstack.a" />`（及必要 `DirectPInvoke`），并放开 [Fiberish.Core.csproj](../Fiberish.Core/Fiberish.Core.csproj) 中对 Browser 编译链接 Netstack 托管 P/Invoke（`NetstackNative.cs`）的条件限制。
3. **共享 WASM 运行时兼容**：必须通过 `scripts/audit_shared_browser.py` 的共享内存一致性审计。

### 4.3 JS ↔ SAB ↔ WASM 桥接机制（零 Asyncify）

沿用现有 `httpRpc` 的设计避免打破 `Atomics.wait` 阻塞模型：

1. **JS 侧持有 WebSocket 连接池**：在主线程（`worker-client.js`）或专门的轻量化网络 Worker 中维护控制面 `WebSocket` 与主用/备用 DERP `WebSocket`，同时支持打开控制面初始握手与 DERP 区域延迟 `fetch` 探针。
2. **新增网络 SAB 通道与中断位**：
   - 在 [BrowserSabInterop.cs](../Podish.Browser/BrowserSabInterop.cs) 与 `interrupt-controller.mjs` 新增网络收包/状态 IRQ（如 `IrqNetEvent`）及定长双向帧环（Tx 环：WASM → JS `ws.send()`；Rx 环：JS `ws.onmessage` → WASM 驱动 `smoltcp` + WireGuard 解包）。
   - 控制信令（建连 WebSocket、发送 DERP/Control 二进制块、连接关闭/错误回调）采用独立轻量 opcode，避免与 `QueuePacket` 终端/输入字节混流阻塞。
3. **调度器协作唤醒**：JS 收到 WS 二进制帧写入 Rx 环后 `Atomics.notify` 触发 `IrqNetEvent`，唤醒 Fiberish 调度器与 `LoopbackNetNamespace.PollPump`，由 `NetstackSocketInode` 通知对应 guest socket 的 `POLLIN`/`POLLOUT`。

**P0 已验证的桥接边界（§7.6）：** 共享侧车采用两个固定槽位 SPSC IPv4 包环，不与终端/HTTP RPC 环混流；`IRQ_TUNNEL`（bit 8）由宿主用于 ingress、egress 腾出空间和 stop，`IRQ_TUNNEL_OUTPUT`（bit 9）用于 worker 向页面报告 egress。空闲诊断泵复用 `interrupt-controller.waitSync` 的同步阻塞，不创建线程或使用 Asyncify；页面用异步 IRQ wait，不阻塞 UI。此处已验收的是独立内存隧道/哑反射器，后续仍需接入实际 guest 调度器、定时期限和协议传输（不是现有 guest 已联网）。

### 4.4 Rust 网络栈与协议模块划分

1. **保留兼容 Native**：`Fiberish.Netstack` 保持现有 `Loopback::new(Medium::Ip)` 路径不变，供原生 `--network private` 既有测试与容器继续使用。
2. **新增 `TailnetDevice`**：在 `Fiberish.Netstack` 中实现 `smoltcp::phy::Device`（`Medium::Ip`），作为虚拟三层点对点接口：
   - 保留 `127.0.0.1/8` 本机环回与私有子网回环处理；
   - 出站 IPv4 包查路由表（优先匹配 `100.64.0.0/10` peer、AllowedIPs 或 `0.0.0.0/0` Exit Node peer），交由 `WireGuard`（复用 `ts_tunnel`/`ts_keys` 等 sans-io 逻辑）加密并打包为 DERP `SendPacket` 帧推入 Tx 环；
   - 入站 DERP `RecvPacket` 帧经 WireGuard 解密后注入 `TailnetDevice` 接收队列供 `smoltcp` 协议栈消费并触发 `notify_cb`。
3. **Control / Netmap 状态机**：
   - 复用 `ts_noise`（Noise IK 加密信道）与 `ts_control_serde`（`MapRequest` / `MapResponse` / `DERPMap` / `DNSConfig` 类型），**不引入 `ts_control` 原生超集（跳过 hyper/tokio）**；
   - 在 Rust 内部以状态机驱动 HTTP-over-Noise（手工序列化/解析 HTTP/1.1 或轻量 h2 帧跑在 DERP/Control WS 的 Noise 隧道上），完成注册、周期长轮询 `/machine/map`、节点公钥更新与 Exit Node `AllowedIPs`（`0.0.0.0/0`）生效。
4. **MTU 与背压控制**：
   - 由于存在 `Guest IP/TCP + WireGuard (Nonce/AEAD) + DERP 帧头 + WebSocket/TLS` 多层封装，必须将暴露给 `smoltcp`、`GuestNetworkState`（如 `eth0` / `tailnet0`）及 Android `LinkProperties` 的 MTU 下调至约 **1280 字节**，避免分片与隐性丢包。
   - 当 Tx 环或 `ws.bufferedAmount` 超阈值时及时收敛 `TailnetDevice` 发送配额，由 `smoltcp` TCP 窗口与 `NetstackSocketInode` 背压反推给 guest。

### 4.5 `.NET` 策略门、Android 集成与安全边界

1. **显式 Opt-in 门控（默认全隔离不回退）**：
   - 仅当 Browser 配置显式开启 Tailnet 模式（含控制面 URL、authkey 或已完成交互认证的会话）时，允许 `ContainerRuntimeService` 在 Browser 下走 `NetworkMode.Private` 语义、放开 `SyscallHandlers.Socket` 的 `AF_INET`（IPv4 TCP/UDP）并将外部流量路由到 Tailnet `smoltcp` 实例。
   - **未启用 Tailnet 时，必须继续维持当前 4 处策略门的严格隔离**（`AF_INET` 返回 `EAFNOSUPPORT`、`PrivateEgressPolicy` 返回 `ENETUNREACH`）。
2. **DNS / MagicDNS 衔接**：
   - 由控制面 `netmap.DNSConfig` 提供解析器与 `search domains`（或透过 Exit Node 隧道做 UDP/TCP 53 转发），更新 `ContainerRuntimeService.BuildResolvConfContent` 与 Batch 2 确立的 Android DNS 解析配置。
3. **凭据与密钥隔离**：
   - 优先支持受限 Scope / Ephemeral `authkey`；支持交互 OAuth 登录时由主线程弹窗完成认证，控制面通过长轮询获知授信。
   - 节点私钥只归属当前浏览器会话用户（不内置项目公共密钥），持久化建议使用独立域隔离的 OPFS/IndexedDB 私有存储并明确 XSS/同源风险边界。
4. **COEP / CORS 注意事项**：
   - `wss://` 握手不受 COEP `require-corp` 拦截，且 `derper` / `controlhttpserver` 均允许跨 Origin 连接；但 `fetch` 拉取静态 HTTPS JSON（如 `https://controlplane.tailscale.com/derpmap/default`）或外链资源在 `require-corp` 下可能受跨域响应头约束，需在原型阶段单独验证（必要时由前端同源静态资源/自建控制面响应 `Cross-Origin-Resource-Policy` 或反代，而不承载数据面转发）。

---

## 5. 分阶段实施规划（待 Native 网络做通后启动）

| 阶段 | 目标 | 验收标准 |
|---|---|---|
| **P0：构建与管道验证** | `Fiberish.Netstack` 编为 `wasm32-unknown-emscripten` 静态链接进 `Podish.Browser`；接入“JS 回环哑管道”的 `TailnetDevice` 与 SAB/IRQ | Browser 下不再直接返回 `EAFNOSUPPORT`，在无公网前提下验证 `SysSocket` → `smoltcp` → SAB/IRQ → JS 环回收发畅通 |
| **P1：Tailnet 内网互访** | 集成 `ts_tunnel`/`ts_noise`/`ts_keys`/`ts_control_serde`/`ts_derp::frame` + JS `control-ws` & `derp-ws` 状态机；支持 `authkey` 登录 | 浏览器里的容器/Android 能连上同一 Tailnet 节点（`100.64.x.y`）上的 TCP/UDP 服务，稳定重连 |
| **P2：Exit Node 与公网/DNS** | 实现 Exit Node 选择、`0.0.0.0/0` 默认路由、`1280` MTU 与背压、MagicDNS / DNS 53 透传，打通 Android 联网控制面 | Browser 内 Android 13 `ConnectivityService` 就绪，WebView 能经过用户自持 Exit Node 正常加载公网 HTTPS |
| **P3：兼容性矩阵与加固** | 验证官方 Tailscale 控制面 + `headscale`（含 `/ts2021` WS）+ 自建 `derper`；完善状态保存、开关降级与单测/Chrome 回归 | 未配置 Tailnet 时默认隔离 100% 不回退；已配置时具备稳定延迟、错误上报与干净退出 |

---

## 6. 暂未核实清单（P0 启动前须实测确认）

1. `wasm32-unknown-emscripten` + `-pthread` / `+atomics` 环境下编译完整 Rust `std` 与 `smoltcp` + 密码学 crate 的具体工具链参数（含是否需要 `-Z build-std` 及 Emscripten 链接符号冲突排查）。
2. 官方 `controlplane.tailscale.com` 的 `/derpmap/default` 等非 WebSocket 接口在 `COEP: require-corp` 页面中的真实响应头表现。
3. 单线程 WASM Worker 在大量小包场景下跨 JS ↔ SAB ↔ `smoltcp` 边界转发时的真实吞吐、延迟与 MTU 调优空间。

---

## 7. 实测：wasm32-unknown-emscripten 构建与链接可行性

**日期：2026-12-10。** 测试基线 `ce82532d`，macOS arm64。仅复制现有 `Fiberish.Netstack` 到一次性目录 `/tmp/podish-wasm-netstack-spike/`，未修改任何生产代码，也未发布 Podish.Browser。

### 7.1 Q1：构建、共享内存链接及 Node 自检

**结论：可行，但本次实测的共享内存构建必须连 Rust 标准库一起按 atomics 重编。** 单独启用 Netstack 及其 Cargo 依赖的 atomics 不够。

工具链（实测版本）：

- stable：rustc 1.99.1 (`58cf8f9c3`, 2026-10-13, LLVM 23.1.1)，Cargo 1.99.1。
- nightly：rustc 1.97.0-nightly (`14196dbfa`, 2026-04-12, LLVM 22.1.2)，Cargo 1.97.0-nightly；安装 `rust-src`。
- .NET workload 的 SDK、Node、Cache pack 均为 `12.0.0-alpha.1.26575.1`；包名带 `Emscripten.6.0.2`，实际 `emcc --version` 为 **6.0.3** (`6ea9c28c38cdd40c1032fa04400c9d16230ee180`)，Node v24.18.1。
- `smoltcp 0.12.0`，使用仓库原样的 Cargo.lock、Cargo.toml 和 lib.rs；无需改动任何 crate 特性。Cargo.toml 同时声明 cdylib/staticlib，实验用 `cargo rustc --crate-type staticlib` 只生成所需静态库。

关键复现命令（在上述一次性目录内，`crate/` 为源文件副本）：

```sh
export DIAG_DIR=/tmp/podish-native-net-diag.kr9Rmq
export DOTNET_ROOT="$DIAG_DIR/dotnet-sdk" HOME="$DIAG_DIR/dotnet-home"
export TMPDIR=/tmp/podish-wasm-netstack-spike/tmp/
export RUSTUP_HOME=/Users/jiangyiheng/.rustup CARGO_HOME=/Users/jiangyiheng/.cargo
P="$DOTNET_ROOT/packs/Microsoft.NET.Runtime.Emscripten.6.0.2"
V=12.0.0-alpha.1.26575.1
TOOLS="$P.Sdk.osx-arm64/$V/tools"
EM="$TOOLS/emscripten"
NODE="$P.Node.osx-arm64/$V/tools/bin/node"
export PATH="$EM:$DOTNET_ROOT:$CARGO_HOME/bin:$PATH"
export DOTNET_EMSCRIPTEN_LLVM_ROOT="$TOOLS/bin"
export DOTNET_EMSCRIPTEN_BINARYEN_ROOT="$TOOLS"
export DOTNET_EMSCRIPTEN_NODE_JS="$NODE"
export EM_CONFIG="$EM/.emscripten"
export EM_CACHE="$P.Cache.osx-arm64/$V/tools/emscripten/cache"
export CC_wasm32_unknown_emscripten="$EM/emcc"
export AR_wasm32_unknown_emscripten="$EM/emar"
export CARGO_TARGET_WASM32_UNKNOWN_EMSCRIPTEN_LINKER="$EM/emcc"

rustup target add --toolchain stable wasm32-unknown-emscripten
RUSTFLAGS="" CARGO_TARGET_DIR=target-default cargo +stable rustc \
  --manifest-path crate/Cargo.toml --release --locked \
  --target wasm32-unknown-emscripten --lib --crate-type staticlib
export RUSTFLAGS="-C target-feature=+atomics,+bulk-memory,+mutable-globals"
CARGO_TARGET_DIR=target-atomics cargo +stable rustc \
  --manifest-path crate/Cargo.toml --release --locked \
  --target wasm32-unknown-emscripten --lib --crate-type staticlib

rustup component add --toolchain nightly rust-src
rustup target add --toolchain nightly wasm32-unknown-emscripten
CARGO_TARGET_DIR=target-atomics-std cargo +nightly rustc -Z build-std=std,panic_unwind \
  --manifest-path crate/Cargo.toml --release --locked \
  --target wasm32-unknown-emscripten --lib --crate-type staticlib

emcc -O2 -pthread -sSHARED_MEMORY=1 -sENVIRONMENT=node -sEXIT_RUNTIME=1 \
  -DBASELINE smoke.c -o baseline.js
emcc -O2 -pthread -sSHARED_MEMORY=1 -sENVIRONMENT=node -sEXIT_RUNTIME=1 \
  smoke.c target-atomics-std/wasm32-unknown-emscripten/release/libfiberish_netstack.a \
  -o atomics-std.js
"$NODE" baseline.js
"$NODE" atomics-std.js
wc -c baseline.wasm atomics-std.wasm
```

`rustup target add` 成功，stable 默认配置及显式 atomics 配置均能直接生成静态库，无需 `-Z build-std` 即可完成**归档**；但链接是独立的验收条件：

| 静态库构建配置 | `.a` 字节数 | `-pthread -sSHARED_MEMORY=1` 链接及运行 |
|---|---:|---|
| stable 默认（无 RUSTFLAGS） | 12,930,450 | 失败：Netstack 对象缺 atomics |
| stable +atomics,+bulk-memory,+mutable-globals | 12,930,820 | 失败：预编译 panic_unwind 对象 |
| nightly 同 flags + `-Z build-std=std,panic_unwind` | 2,155,294 | 成功：Node UDP 环回自检 PASS |

两次失败的 wasm-ld 原文：

```text
wasm-ld: error: --shared-memory is disallowed by fiberish_netstack-6cdec936e7749a92.fiberish_netstack.2b05a370eb0baf0-cgu.0.rcgu.o because it was not compiled with 'atomics' or 'bulk-memory' features.
wasm-ld: error: --shared-memory is disallowed by panic_unwind-d80889a6ed9f545a.panic_unwind.4b633b3109595412-cgu.0.rcgu.o because it was not compiled with 'atomics' or 'bulk-memory' features.
```

stable 默认 target cfg 已包含 bulk-memory、mutable-globals，但无 atomics。添加 atomics 之后，阻塞点从 Netstack 对象变为预编译 Rust 标准库依赖；因此不能只给自身 crate 添加 flags。nightly 重编 std/panic_unwind 后，本次链接无未解析符号或其他链接错误。两种显式 atomics 构建均有 Rust 警告：`` unstable feature specified for `-Ctarget-feature`: `atomics` ``，P0 应固定已验证工具链并保留共享链接回归，不应视为稳定编译选项。未逐个隔离 bulk-memory、mutable-globals 或尝试 panic=abort 等替代方案。

自检程序通过现有 C ABI 创建命名空间、检查 IPv4/prefix、注册回调、创建两个 UDP socket 并绑定端口，发送 10 字节至 127.0.0.1，通过 `fiber_netns_poll` 驱动 smoltcp，校验接收内容和来源端点，再关闭 socket、销毁命名空间。实际 Node 输出：

```text
shared threading support=1
namespace=1 ipv4=0a000001/24 sent=10
recv rc=0 bytes=10 payload=hello wasm source=7f000001:12345 next=50 notifications=2
PASS
```

`wasm-dis` 确认 baseline 和 atomics-std 两者均导入共享内存：`(import "env" "memory" (memory $mimport$0 256 256 shared))`。本测试只在一个调用线程中使用 Netstack；验证了共享内存模块链接及运行，不代表并发调用或真实 CoreCLR P/Invoke 已验证。

**体积**（原始未压缩 wasm，emcc `-O2`，相同 C 源码由 `-DBASELINE` 去掉 Rust 调用作对照）：

| 对照 | baseline .wasm | 带 Netstack .wasm | 增量 |
|---|---:|---:|---:|
| pthread/shared，nightly 重编 std | 26,669 B | 129,602 B | **102,933 B** |
| 非共享，stable 默认（也实测 PASS） | 7,247 B | 141,359 B | 134,112 B |

此数值含自检逻辑及链接进来的必要依赖，经过链接器死代码消除，仅覆盖自检使用路径，**不是**全部 ABI、密码学 crate 或完整 Podish.Browser 的最终体积增量。归档大小差异还受编译器版本及预编译/现场编译 std 的构建配置影响，不能归因于 atomics 本身。

实验目录保留 `README.md`、`env.sh`、`build.sh`、`build-std.sh`、`link.sh`、`smoke.c`、源码副本及全部编译/链接/运行日志、归档与 wasm 产物。

### 7.2 Q2：现有 C ABI 与 P0 最小缺口

此前 §7.1 atomics-std 静态库实验中有 **47 个** `T fiber_*` 符号（SDK `llvm-nm --defined-only --extern-only`）。P0 的 Native 隧道设备新增 3 个导出，当前源码共 50 个；下表仍列原有 47 个签名与语义，而非每个 API 均已动态执行。新增 3 个见下方。

记号：`n: u64` 为 namespace handle，`s: u64` 为 socket handle；`ip: u32` 为 IPv4 大端数值（如 127.0.0.1 = 0x7f000001）；`port: u16`；`len/capacity: usize`（wasm32 为 32 位）；`T*` 表示指向 T 的指针，`const u8*` 为输入。除注明返回 u64 的创建函数外，返回值均为 i32：成功通常为 0，负数为错误（-1 参数、-2 对象不存在、-3 状态、-4 WouldBlock、-5 协议、-6 地址占用、-7 消息大小）；状态/容量查询有非负返回值。

| 导出 | 参数 | 语义 |
|---|---|---|
| `fiber_netns_create_loopback` | ip, prefix: u8 | 创建 Loopback namespace，返回 u64 |
| `fiber_netns_destroy` | n | 销毁 namespace |
| `fiber_netns_get_ipv4` | n, u32* ip, u8* prefix | 读取配置 |
| `fiber_netns_set_notify_callback` | n, Option&lt;extern C fn(usize)&gt; cb, usize userdata | 注册通知回调 |
| `fiber_netns_clear_notify` | n | 清除通知合并标志 |
| `fiber_netns_poll` | n, i64 now_ms, i64* next_poll_ms | 驱动 iface/device/socket，返回下次 poll 相对毫秒数 |
| `fiber_netns_join_multicast` | n, ip | 加入 IPv4 组播、增加引用计数 |
| `fiber_netns_leave_multicast` | n, ip | 退出组播、减少引用计数 |
| `fiber_netns_allocate_ephemeral_port` | n, u16* port | 分配并预留临时 TCP 端口 |
| `fiber_netns_reserve_tcp_port` | n, port | 预留指定 TCP 端口 |
| `fiber_netns_release_tcp_port` | n, port | 释放 TCP 端口预留 |
| `fiber_tcp_stream_create` | n | 创建 TCP stream，返回 u64（0 表示失败） |
| `fiber_tcp_stream_create_sized` | n, usize send_bytes, usize recv_bytes | 指定 buffer 创建 stream，返回 u64 |
| `fiber_tcp_listener_create` | n | 创建 TCP listener，返回 u64 |
| `fiber_tcp_listener_create_sized` | n, usize send_bytes, usize recv_bytes | 指定 buffer 创建 listener，返回 u64 |
| `fiber_udp_socket_create` | n | 创建 UDP socket，返回 u64 |
| `fiber_udp_socket_create_sized` | n, usize send_bytes, usize recv_bytes | 指定 buffer 创建 UDP socket，返回 u64 |
| `fiber_socket_set_buffers` | n, s, usize send_bytes, usize recv_bytes | 未连接/未绑定时调整 buffer |
| `fiber_socket_get_buffers` | n, s, usize* send_bytes, usize* recv_bytes | 读取 buffer 容量 |
| `fiber_tcp_stream_set_nodelay` | n, s, i32 enabled | 设置 TCP_NODELAY（也支持 listener） |
| `fiber_tcp_stream_get_nodelay` | n, s | 返回 TCP_NODELAY 0/1 |
| `fiber_tcp_stream_set_keepalive` | n, s, i64 interval_ms | 设置 keepalive，0 关闭（也支持 listener） |
| `fiber_tcp_stream_get_keepalive` | n, s, i64* interval_ms | 读取 keepalive 周期 |
| `fiber_tcp_stream_abort` | n, s | 中止 TCP stream |
| `fiber_tcp_listener_listen` | n, s, port, u32 backlog | 开始监听并记录 backlog |
| `fiber_tcp_listener_get_local_port` | n, s, u16* port | 查询监听端口 |
| `fiber_tcp_stream_connect` | n, s, ip, port | 尝试 TCP connect，目前要求本地 listener 存在 |
| `fiber_tcp_listener_accept` | n, s, u64* accepted | 取出待 accept 的 stream |
| `fiber_tcp_stream_send` | n, s, const u8* data, usize len, usize* written | 写入 TCP 字节流 |
| `fiber_tcp_stream_recv` | n, s, u8* buf, usize len, usize* read | 读取 TCP 字节流，EOF 返回 0 字节 |
| `fiber_tcp_stream_can_read` | n, s | 当前可读 0/1 |
| `fiber_tcp_stream_can_write` | n, s | 当前可写 0/1 |
| `fiber_tcp_stream_send_available` | n, s | 返回剩余发送容量 |
| `fiber_tcp_stream_may_read` | n, s | TCP 状态允许读 0/1 |
| `fiber_tcp_stream_may_write` | n, s | TCP 状态允许写 0/1 |
| `fiber_tcp_stream_close` | n, s | TCP 协议层关闭（不删除 handle） |
| `fiber_tcp_listener_accept_pending` | n, s | 有待 accept 对象 0/1 |
| `fiber_socket_close` | n, s | 删除对象，TCP 可能进入 linger 清理 |
| `fiber_tcp_stream_state` | n, s | TCP 状态枚举 0–10 |
| `fiber_tcp_stream_get_local_endpoint` | n, s, u32* ip, u16* port | 读取 TCP 本地端点 |
| `fiber_tcp_stream_get_remote_endpoint` | n, s, u32* ip, u16* port | 读取 TCP 对端 |
| `fiber_udp_socket_bind` | n, s, port | 绑定 UDP 端口，0 自动分配 |
| `fiber_udp_socket_send_to` | n, s, ip, port, const u8* data, usize len, usize* written | 发送 UDP payload |
| `fiber_udp_socket_recv_from` | n, s, u8* buf, usize len, usize* read, u32* ip, u16* port | 读取 UDP payload 和源端点 |
| `fiber_udp_socket_can_read` | n, s | UDP 当前可读 0/1 |
| `fiber_udp_socket_can_write` | n, s | UDP 当前可写 0/1 |
| `fiber_udp_socket_get_local_endpoint` | n, s, u32* ip, u16* port | 读取 UDP 本地端点 |

**可复用性（源码核对）：** 所有原有 socket API 都在传输层及其上，send/recv/send_to/recv_from 处理应用 payload，不能代替完整 IP 包注入/取出。原有 `Loopback` 模式（127.0.0.1/8 与私网 CIDR）保持不变，namespace 现在也可选择独立的 `TunnelDevice`（`Medium::Ip`）。已有 `fiber_netns_poll`、通知回调和 clear_notify 继续作为驱动与调度契约；回调在持有 namespace mutex 时触发，应仅用于通知而非重入 Netstack。P0 的 Native 传输选择现由 namespace 创建时固定为 Nat 或 Tunnel；Tunnel 在托管层按 GuestNetworkState 的 IPv4 最长前缀匹配（同前缀取较低 metric）进行 connect/sendto 准入，不继承 Nat 的默认网关，未匹配与拒绝路由均返回 ENETUNREACH。当前查找使用平面路由条目，尚未实现按 mark/UID 的策略路由选择。Rust 的本地 listener 检查只保留在 Loopback 模式，Tunnel 的 TCP SYN 与 UDP 包均由 raw IP TX 队列输出，不落入宿主 NAT。该选择仍不等于完整 P0 外网隧道。

**P0 Native 第一步（已实现的 C ABI）：**

```rust
extern "C" fn fiber_netns_create_tunnel(ipv4_be: u32, prefix_len: u8, mtu: u16) -> u64;
unsafe extern "C" fn fiber_netns_tunnel_rx(n: u64, packet: *const u8, len: usize) -> i32;
unsafe extern "C" fn fiber_netns_tunnel_tx(n: u64, out: *mut u8, cap: usize, out_len: *mut usize) -> i32;
// 复用已有接口：
extern "C" fn fiber_netns_poll(n: u64, now_ms: i64, next_poll_ms: *mut i64) -> i32;
```

- `create_tunnel`：IPv4 大端数值必须为单播地址，prefix 为 0–32，MTU 为 576–65535 字节；成功返回非零 namespace handle，失败返回 0。复用现有 `destroy` / `get_ipv4` / `poll`。
- RX/TX 各有 **64 包** FIFO，MTU 不包含以太网帧头；软件计算并校验 checksum，无硬件 offload。TX 满时 device 不再提供 RX/TX token，已入队 RX 保留，待宿主 drain 后继续 poll。
- `tunnel_rx`：每次复制一个完整 IPv4 包，成功返回 0；RX 满返回 `-4`（WouldBlock），非法大小（小于 IPv4 头、超 MTU、长度字段不符）返回 `-7`，不合法的 IP 版本/头返回 `-5`。校验和由 smoltcp 在 poll 时校验。成功入队触发现有合并通知。
- `tunnel_tx`：返回 1 时复制并移除一包，`out_len` 为实际字节数；返回 0 表示空队列且 `out_len=0`（与原建议的空队列 -4 不同，成功也以 1 区分）。容量不足返回 `-7`，`out_len` 为所需容量，包仍在队首、不会截断。解除 TX 满队列背压时触发合并通知。
- 两者返回 `-1` 表示无效指针参数（空指针、`out_len` 未对齐，或 `cap > isize::MAX`），`-2` 为未知 handle，`-3` 为非隧道 namespace / 内部状态错误（包括捕获的 Rust unwind）。对通过指针参数检查的 TX 调用，除成功取包或容量不足外 `out_len=0`。非空指针仍须由调用方保证指向合法、可访问且长度足够的缓冲区，TX 两个输出区不得重叠；不会保留跨 ABI 的指针。
- Native `NetstackNative.cs` 新增对应 `LibraryImport`，类型为 ulong/uint/byte/ushort、byte*、nuint、out nuint；Rust 与 C# 均以 ICMPv4 echo request → poll → echo reply 自测。SAB ring、IRQ、动态路由以及 Browser 静态链接/托管符号解析留待后续，不改 Native Loopback 私有网络。

**.NET Browser 静态导入路径（源码核对，尚未实测 Browser 托管调用）：** `Fiberish.Core/Native/NetstackNative.cs` 当前使用 `[LibraryImport("fiberish_netstack", EntryPoint = "fiber_...")]`，由 ModuleInitializer 注册库名。 `NativeLibraryResolver.Resolve` 在 Browser 或禁止动态代码环境中先尝试 `NativeLibrary.TryLoad("__Internal", assembly, searchPath, ...)`；若失败再尝试原库名。P0 可沿用 LibraryImport + resolver，也可在 Browser 专用路径通过 `[DllImport("__Internal", EntryPoint = "fiber_netns_tunnel_rx", CallingConvention = CallingConvention.Cdecl)]` 对应 `static extern unsafe int TunnelRx(ulong n, byte* packet, nuint len)`，其他签名按 u64/usize/i64 对应 ulong/nuint/long。链接仍需按 §4.2 将静态库接入 `NativeFileReference`、按实际 P/Invoke 名称配置 `DirectPInvoke`（已有 SQLite 范式）、解除 Browser 条件限制并运行共享内存审计。本次 C 自检并未验证这些 MSBuild 或 CoreCLR 符号解析步骤。

### 7.3 第 6 节复核状态及后续

1. **第 6.1 项部分核实**：现有 smoltcp/std 静态库构建与 pthread/shared 链接、Node UDP 环回已通过；默认预编译 std 的共享链接失败并已找到 nightly 重编绕法。未来密码学 crate、CoreCLR 全量原生链接及 `audit_shared_browser.py` 尚未测。
2. **第 6.2 项未核实**：未访问 Tailscale controlplane 或验证 COEP 响应头。
3. **第 6.3 项未核实**：当前 47 个 C ABI 中无外部 IP 包入口或出口，未接入 TailnetDevice/SAB/IRQ，也未测小包吞吐、延迟、MTU。P0 下一步应在上述已验证共享工具链上实现并验证内存内哑管道，而非直接进入公网协议联调。

### 7.4 工具链收敛实验（2026-12-10）

复用 §7.1 的源码副本、`smoke.c`、Emscripten 6.0.3、Node v24.18.1 和相同共享内存链接参数，在 stable rustc 1.99.1 (`58cf8f9c3`)、Cargo 1.99.1 上继续验证；`rustup component add --toolchain stable rust-src` 成功（已安装）。源码 SHA-256 与上次实验一致。

**Q1：stable + RUSTC_BOOTSTRAP=1 能否替代 nightly？能。** 以下所有命令在 `/tmp/podish-wasm-netstack-spike/` 执行，先加载 §7.1 环境（`source env.sh`）：

```bash
rustup component add --toolchain stable rust-src
export RUSTFLAGS="-C target-feature=+atomics,+bulk-memory,+mutable-globals"
args=(--manifest-path crate/Cargo.toml --release --locked
      --target wasm32-unknown-emscripten --lib --crate-type staticlib)

RUSTC_BOOTSTRAP=1 CARGO_TARGET_DIR=target-bootstrap-unwind \
  cargo +stable rustc -Z build-std=std,panic_unwind "${args[@]}"

# 对每个成功归档的实验使用同一 C 自检和链接参数：
mode=bootstrap-unwind
emcc -O2 -pthread -sSHARED_MEMORY=1 -sENVIRONMENT=node -sEXIT_RUNTIME=1 \
  smoke.c "target-$mode/wasm32-unknown-emscripten/release/libfiberish_netstack.a" \
  -o "$mode.js"
"$NODE" "$mode.js"
```

归档 2,210,510 B，链接成功，wasm 134,825 B（相对 §7.1 共享 baseline 增加 108,156 B）。Node 退出码 0，输出与 nightly 自检相同：

```text
shared threading support=1
namespace=1 ipv4=0a000001/24 sent=10
recv rc=0 bytes=10 payload=hello wasm source=7f000001:12345 next=50 notifications=2
PASS
```

仍有以下警告，不是纯 stable 功能保证：

```text
warning: unstable feature specified for `-Ctarget-feature`: `atomics`
  |
  = note: this feature is not stably supported; its behavior can change in the future
```

**Q2：panic=abort 能否省掉 build-std？不能。** 按以下三个配置构建，分别使用独立 target 目录；其中第三个为附加对照，让 Cargo profile 与重编标准库所用 panic 策略一致。

```bash
# A: 只设置 panic=abort，不使用 bootstrap 或 build-std
unset RUSTC_BOOTSTRAP
RUSTFLAGS="$RUSTFLAGS -C panic=abort" CARGO_TARGET_DIR=target-abort-prebuilt \
  cargo +stable rustc "${args[@]}"

# B: RUSTFLAGS 设置 panic=abort，重编 std
RUSTC_BOOTSTRAP=1 RUSTFLAGS="$RUSTFLAGS -C panic=abort" \
  CARGO_TARGET_DIR=target-bootstrap-abort \
  cargo +stable rustc -Z build-std=std "${args[@]}"

# C: 用 Cargo profile 选择 abort，并重编 std,panic_abort
RUSTC_BOOTSTRAP=1 CARGO_PROFILE_RELEASE_PANIC=abort \
  CARGO_TARGET_DIR=target-bootstrap-abort-profile \
  cargo +stable rustc -Z build-std=std,panic_abort "${args[@]}"
```

| 配置 | 归档字节数 | 共享链接 / Node 自检 | wasm 字节数 |
|---|---:|---|---:|
| A：预编译 std + panic=abort | 12,893,856 | 链接失败（std 对象） | — |
| B：RUSTFLAGS panic=abort + build-std=std | — | rustc 编译失败 E0152 | — |
| C：Cargo profile abort + build-std=std,panic_abort | 2,124,508 | 链接成功 / PASS | 128,358 |

A 的实际 wasm-ld 报错（阻塞点已从 panic_unwind 转到 std 本身）：

```text
wasm-ld: error: --shared-memory is disallowed by std-d9e0869befef156c.std.2100e443908761e6-cgu.0.rcgu.o because it was not compiled with 'atomics' or 'bulk-memory' features.
```

B 的实际 rustc 报错（日志显示两个 core 分别来自本次重编产物与 rustup 预编译 sysroot）：

```text
error[E0152]: duplicate lang item in crate `core`: `sized`
  |
  = note: the lang item is first defined in crate `core` (which `std` depends on)
  = note: first definition in `core` loaded from /tmp/podish-wasm-netstack-spike/target-bootstrap-abort/wasm32-unknown-emscripten/release/deps/libcore-fd37fb1d752f3ec9.rlib, /tmp/podish-wasm-netstack-spike/target-bootstrap-abort/wasm32-unknown-emscripten/release/deps/libcore-fd37fb1d752f3ec9.rmeta
  = note: second definition in `core` loaded from /Users/jiangyiheng/.rustup/toolchains/stable-aarch64-apple-darwin/lib/rustlib/wasm32-unknown-emscripten/lib/libcore-a2fa5f70dc0d50dd.rlib, /Users/jiangyiheng/.rustup/toolchains/stable-aarch64-apple-darwin/lib/rustlib/wasm32-unknown-emscripten/lib/libcore-a2fa5f70dc0d50dd.rmeta
```

C 的 Node 输出同 Q1，退出码 0；与 Q1 同样有 atomics 不稳定警告。C 的正常路径自检成功不代表 panic 时的行为已验证。它仍须重编 std，不能消除 build-std。

**Q3：atomics 是否必须？是，对当前 Podish.Browser 的同模块静态链接路径必须。** 注意仓库正式路径直接指定的是 `-pthread`，而非在 csproj 中同时显式拼接 `-sSHARED_MEMORY=1`。本次同版本 emcc 追加对照（省略显式 SHARED_MEMORY）：

```sh
emcc -O2 -pthread -sENVIRONMENT=node -sEXIT_RUNTIME=1 smoke.c \
  target-bootstrap-unwind/wasm32-unknown-emscripten/release/libfiberish_netstack.a \
  -o pthread-implicit.js
"$NODE" pthread-implicit.js
"$EMSDK_TOOLS/bin/wasm-dis" pthread-implicit.wasm -o pthread-implicit.wat
grep -m 1 'memory.*shared' pthread-implicit.wat
```

同样输出 PASS，wasm 字节数仍为 134,825，实际内存声明（Q1 与 C 产物亦相同）：

```wat
(import "env" "memory" (memory $mimport$0 256 256 shared))
```

仓库证据（查阅时 HEAD 为 `0c04f7c3`，以下为文件、行号及原文）：

- [Podish.Browser/Podish.Browser.csproj:10–15](../Podish.Browser/Podish.Browser.csproj#L10-L15)：

  ```xml
  <RuntimeIdentifier>browser-wasm</RuntimeIdentifier>
  <UseMonoRuntime>false</UseMonoRuntime>
  <WasmBuildNative>true</WasmBuildNative>
  <PublishReadyToRun>true</PublishReadyToRun>
  <EmccExtraLDFlags>$(EmccExtraLDFlags) -mtail-call</EmccExtraLDFlags>
  <EmccFlags>$(EmccFlags) -pthread</EmccFlags>
  ```

- [Directory.Build.props:71–74](../Directory.Build.props#L71-L74)：

  ```xml
  <!-- Browser Wasm has one graphics/scheduler ABI: shared memory + sync pump.
       Keep its outputs separate from native builds. -->
  <PropertyGroup Condition="'$(MSBuildProjectName)' == 'Podish.Browser' Or '$(RuntimeIdentifier)' == 'browser-wasm' Or '$(FiberishForceBrowserWasm)' == 'true'">
    <DefineConstants>$(DefineConstants);PODISH_BROWSER_SYNC</DefineConstants>
  ```

- [Fiberish.X86/Fiberish.X86.csproj:174](../Fiberish.X86/Fiberish.X86.csproj#L174)：

  ```xml
  <CMakeArgs Condition="'$(IsBrowserWasm)' == 'true'">$(CMakeArgs) -DFIBERCPU_ENABLE_WASM_JIT=$(WasmBlockJit) -DCMAKE_C_FLAGS=-pthread -DCMAKE_CXX_FLAGS=-pthread -DCMAKE_TRY_COMPILE_TARGET_TYPE=STATIC_LIBRARY -DCMAKE_TOOLCHAIN_FILE=&quot;$(EmscriptenToolchainFile)&quot; -DCMAKE_CROSSCOMPILING_EMULATOR=&quot;$(BrowserWasmNodeExecutable)&quot;</CMakeArgs>
  ```

- [Podish.Browser/scripts/shared_toolchain.py:166–167](../Podish.Browser/scripts/shared_toolchain.py#L166-L167)：

  ```python
  common = ["-DCMAKE_C_FLAGS=-pthread", "-DCMAKE_CXX_FLAGS=-pthread",
            "-DCLR_CMAKE_RUNTIME_CORECLR=1", "-DCMAKE_BUILD_RUNTIME_FLAVOR=CoreCLR",
  ```

- [docs/gles-browser-sync-only.md:45–50](gles-browser-sync-only.md#L45-L50)：

  ```text
  The Browser target now **requires** the same shared native CoreCLR,
  Crossgen2 and WebCIL pack tasks qualified before this cleanup. Native
  managed multithreading and Guest SMP have not been enabled. No new
  runtime patch is introduced. Browser native CPU and SQLite compile with
  `-pthread`, and the canonical Guest Wasm emitter declares the matching
  shared memory import; the native emitter is unchanged.
  ```

  同文件 :54–56：`reproducible bootstrap, single publish command, and CI qualification. Stock` / `private-memory packs are not a fallback mode. The Browser runtime still` / `checks that its heap is a SharedArrayBuffer. The historical results below`。

- [Podish.Browser/frontend/public/podish-worker.mjs:269–270](../Podish.Browser/frontend/public/podish-worker.mjs#L269-L270)：

  ```js
  if (!(runtime.Module.HEAPU8.buffer instanceof SharedArrayBuffer))
      throw new Error('Podish Browser requires the shared CoreCLR runtime pack');
  ```

- [Podish.Browser/scripts/audit_shared_browser.py:69–70](../Podish.Browser/scripts/audit_shared_browser.py#L69-L70)：

  ```python
  require(mem["flags"] == 3 and mem["shared"] and mem["maximum"] == 65536,
          f"{p.name}: memory must be shared wasm32 with maximum 65536 pages: {mem}")
  ```

非共享例外：§7.1 的单线程独立 C 自检已通过，但不属于 Browser 产品构建；历史独立 CoreCLR fixture 明确可用 stock 或 private SDK（[docs/gles-shared-coreclr-native-feasibility.md:192–195](gles-shared-coreclr-native-feasibility.md#L192-L195)，原文 `The new [fixture](../tests/gles/shared-clr/) is intentionally not a production` / `project reference.`，以及 `` For shared mode add `-p:EmccFlags=-pthread -p:WasmCachePath=<private cache>`. ``）。另外 ANGLE 模块具有独立私有内存（[Podish.Browser/scripts/audit_shared_browser.py:108–109](../Podish.Browser/scripts/audit_shared_browser.py#L108-L109)，原文 `# ANGLE has its own private memory owner; do not include this independent` / `# module in the 37/37 accounting or demand that it be shared.`）。这些都不是当前 CoreCLR/Netstack 同模块的非共享备用路径。

**建议：固定 stable 1.99.1 + rust-src + 局部 `RUSTC_BOOTSTRAP=1 -Z build-std=std,panic_unwind`，保留 §7.1 的 atomics flags。** 不必额外依赖 nightly，也不必为此改变 panic 策略；但 bootstrap 和 atomics 仍是非稳定功能，应只作用于 Browser Netstack 的交叉构建，固定版本并将共享链接及 Node 自检列为升级验收门。预编译 std 不能用于本次共享链接。本节收敛了 §7.1 的工具链选择，不改变其余未核实项。

本次实验从首次启动至最后共享内存检查耗时 58 秒（两次矩阵脚本执行合计 27 秒）。`/tmp/podish-wasm-netstack-spike/converge.sh`、README、`convergence*.log` 与各分组 build/link/run 日志保留；未运行 Browser 发布或修改 Netstack 源码。

### 7.5 Browser 静态链接与真实浏览器隧道自检（2026-12-10）

**通过。** 在 Native 隧道 ABI 已验收的基线 `f84bfdd2` 上完成 P0 的 Browser 静态链接与托管调用验证。本步未改变 Rust 逻辑、Cargo.toml/Cargo.lock、Native 私网行为或 Browser 网络策略门，未接入 Tailscale、SAB 网络环或 WebSocket。

- [Podish.Browser.csproj](../Podish.Browser/Podish.Browser.csproj) 新增增量 `BuildNetstackWasm` target，输入覆盖 Cargo manifest/lock、Rust 源文件、构建脚本、项目文件及共享工具链输入，输出在 `Podish.Browser/obj/netstack-wasm/<toolchain>/wasm32-unknown-emscripten/release/libfiberish_netstack.a`。使用 `NativeFileReference` 和 `DirectPInvoke Include="fiberish_netstack"`，不改 Fiberish.Core.csproj 的 Native dylib 条件。独立重复执行 target 时 MSBuild 实测 `Skipping target "BuildNetstackWasm" because all output files are up-to-date with respect to the input files.`
- [build_netstack_wasm.py](../Podish.Browser/scripts/build_netstack_wasm.py) 校验 rustc 1.99.1、rust-src 和 wasm32 target，缺项时给出 rustup 安装命令；在局部 Cargo 子进程中设置 §7.4 的原生工具路径及构建 flag。SDK 的 `callhelpers-pinvoke.cpp` 实测生成 `{"fiberish_netstack", s_fiberish_netstack, 50}` 及三条隧道符号记录，emcc link response file 实际包含 archive。最终 archive 为 2,256,248 B，llvm-nm 查到 50 个 `fiber_*` 导出。Browser 调用沿用 Fiberish.Core 的原有 LibraryImport 声明（添加 friend assembly），以 SDK direct P/Invoke 表完成静态解析；并非额外证明 resolver 的动态 `__Internal` fallback。
- [BrowserExports.TunnelSelfTest.cs](../Podish.Browser/BrowserExports.TunnelSelfTest.cs) 的 `RunTunnelSelfTest()` 仅在内存内创建 10.64.0.2/24、MTU 1280 隧道，注入来自 10.64.0.1 的合法 ICMPv4 echo request（IPv4/ICMP checksum、identifier、sequence、11 B payload），poll 后取回、校验完整 echo reply、销毁 namespace；P/Invoke 解析异常转换为 `FAIL entrypoint <name>: ...`，不传异常到 JS。它不启动 guest 或外部网络连接。
- [netstack-tunnel-self-test.py](../tests/browser/netstack-tunnel-self-test.py) 复用 `serve_browserwasm.CoopCoepHandler` 与真实 worker-client，等待 worker ready、调用 JSExport、断言 PASS，保存原文、截图及控制台日志。

**额外必需的异常处理配置：** 第一次完整链接通过，共享内存审计 37/37，但 Chrome 无法实例化模块，实际错误：

```text
WebAssembly.instantiateStreaming(): Compiling function #266 failed: module uses a mix of legacy and new exception handling instructions @+109411
```

CoreCLR SDK 的实际 `emcc-link.rsp` 含 `-fwasm-exceptions -sWASM_LEGACY_EXCEPTIONS=0`。Rust 默认产物使用 legacy `try`；孤立的 C 隧道自检对两种 Rust 归档均能在 Node 运行，并不能暴露生产模块混用异常指令的问题。用 `wasm-dis` 核实添加 `-C llvm-args=-wasm-use-legacy-eh=false` 后 Rust 产物改为新版 `try_table`，Node 隧道自检仍通过；再次完整发布后真实 Chrome 自检通过。故在 §7.4 参数上增加该 flag，对 Rust crate **及重编的 std** 同时生效：

```sh
RUSTC_BOOTSTRAP=1 \
RUSTFLAGS="-C target-feature=+atomics,+bulk-memory,+mutable-globals -C llvm-args=-wasm-use-legacy-eh=false" \
CARGO_PROFILE_RELEASE_PANIC=unwind \
cargo +stable rustc -Z build-std=std,panic_unwind --release --locked \
  --target wasm32-unknown-emscripten --lib --crate-type staticlib
```

这次正常路径自检并未触发 Rust panic，不能据此宣称跨语言 unwind 已验收。共享内存审计单独也不能检测新旧异常指令混用，真实浏览器自检应继续保留。

**复现正式发布与浏览器验证：** 使用实际已核验的 17,712 文件 shared toolchain（lock SHA-256 `1fbc2b5adf96f98c35db0b382d8b0b33cf5336f318be097e6b66970d97f9a502`），与基线完全相同的 AArch64-only 1.5m/Wasm JIT、composite R2R/WebCIL 参数。macOS arm64，Rust stable 1.99.1，SDK 12.0.100-alpha.1.26604.107，Emscripten 6.0.3。使用已安装 Chrome 158.0.8127.108：

```sh
export TOOLCHAIN=/private/tmp/podish-formal-cache.0QIfey
export OUT=/tmp/podish-browser-netstack-p0
# 在新输出路径上复现，正式 builder 会验证工具链并拒绝覆盖已有结果。
python3 Podish.Browser/scripts/shared_toolchain.py --root "$TOOLCHAIN" --jobs 4 \
  publish --out "$OUT/netstack-new-eh"
python3 tests/browser/netstack-tunnel-self-test.py "$OUT/netstack-new-eh/wwwroot" \
  --chromium "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome" \
  --out "$OUT/netstack-new-eh-browser"
python3 Podish.Browser/scripts/audit_shared_browser.py "$OUT/netstack-new-eh/wwwroot" \
  --out "$OUT/final-audit.json"
```

实际 Playwright 输出（退出码 0，控制台无 error/pageerror）：

```text
PASS tunnel-echo bytes=39 payload=tunnel-echo
Playwright assertion PASS (worker ready, tunnel echo)
```

未修改之前基线发布的负对照在相同 worker 入口返回 `Unknown BrowserExports method: RunTunnelSelfTest`，断言失败，说明脚本并非仅检查 worker 成功启动。

**发布体积与耗时（同仓库、同工具链、未压缩，实际完整发布差值）：**

| | 未改动基线 | 最终 Netstack + JSExport | 增量 |
|---|---:|---:|---:|
| dotnet.native.*.wasm | 4,663,896 B | 4,830,807 B | **166,911 B** |
| 全部 framework *.wasm | 29,396,944 B | 29,576,351 B | 179,407 B |
| 正式 publish 耗时 | 98 s | 48 s | — |

第一次（legacy EH）发布耗时 84 s，链接通过但 Chrome 启动失败。最终发布复用了已构建中间产物，耗时不可与全冷基线直接比较。独立执行审计输出 `PASS: 37/37 shared framework memories`，最终 `dotnet.native` 仍 import `env.memory`，flags=3，shared=true、min=8192、max=65536。共享链接无非 atomics 对象拒绝；未改动审计逻辑或放宽 inventory。

Native 定向回归（使用 `/tmp/podish-native-net-diag.kr9Rmq/dotnet-sdk`）：

```sh
dotnet test Fiberish.Tests/Fiberish.Tests.csproj -c Release \
  --filter 'FullyQualifiedName~TunnelNetstackTests|FullyQualifiedName~PrivateEgressNatTests'
```

```text
Passed!  - Failed:     0, Passed:    24, Skipped:     0, Total:    24, Duration: 477 ms - Fiberish.Tests.dll (net12.0)
```

原始发布日志、两个成功审计 manifest、Chrome 成功及失败截图、控制台、尺寸与 Native 测试日志均保留于 `/tmp/podish-browser-netstack-p0/`（最终证据在 `netstack-new-eh-browser/`）。已在 Browser CI 的正式发布步骤前增加固定 Rust 版本与组件安装；本地已验收正式发布及 Playwright，未运行远端 CI。

结论：§6.1 中现有 smoltcp/std 的完整 Browser 静态链接、现有隧道 ABI 的 P/Invoke、真实 Chrome 运转与共享 ABI 审计现已核实。后续下一步仍为 P0 的 JS 本地哑管道、SAB/IRQ 调度及背压验证；密码学 crate、COEP 外部响应、真实网络与吞吐未验证。

### 7.6 SAB 隧道双向泵与真实 JS 主动 IRQ 唤醒（2026-12-10）

**P0 第三步通过。** 基线 `467bba51`（§7.5 已验收 Browser 静态隧道 ABI）；本步未修改 Rust、Native 私网、guest 策略门或 Tailscale/WebSocket/加密。使用相同 macOS arm64 共享工具链及真实 Chrome 158.0.8127.108。

#### 实现边界与 ABI

- [tunnel-sab.mjs](../Podish.Browser/frontend/public/tunnel-sab.mjs) 采用现有 `sab-ring.mjs` 的 4×i32 header 风格（偏移 0/4/8/12：读游标、写游标、拒绝写次数、reserved）。两个独立 SAB：ingress（JS 主线程生产、WASM worker 消费）、egress（WASM worker 生产、JS 主线程消费）。每环 **16 槽**，槽大小 1,540 B = 4 B length + 1,536 B payload，容纳测试 MTU 1280；单环 24,656 B，两环 49,312 B。独立 control SAB 5×i32（stop、waiting、wait 调用次数、匹配 IRQ 且实际 wait 返回 ok 的次数、最后一次匹配等待的微秒数），共新增 49,332 B sidecar 存储。
- 读/写游标为 uint32 单调（模 2^32），槽号 mod 16，生产者先复制数据与长度，再 `Atomics.store` 发布写游标；消费者复制整包后才发布读游标。不用 mutex、自旋或无界队列。满环写返回 `-4`、超槽容量/空包写返回 `-7`，均累加对应环的 dropped（**拒绝写尝试**，是否重试由调用方选择）。短读返回 `-7` 且不消耗、不截断。
- [BrowserSabInterop.cs](../Podish.Browser/BrowserSabInterop.cs) 与 [podish-worker.mjs](../Podish.Browser/frontend/public/podish-worker.mjs) 增加从/向 WASM heap 拷贝整包、检查 egress 空位和停止标志、同步等待的 JSImport。独立 IRQ bit8/bit9 用同一个 [interrupt-controller.mjs](../Podish.Browser/frontend/public/interrupt-controller.mjs) seq/flags，不抢占现有 HTTP、日志、终端或 timer bits。
- [BrowserExports.TunnelPump.cs](../Podish.Browser/BrowserExports.TunnelPump.cs) 的 `RunTunnelPump(bool seedEcho)` 在空闲 owner worker 创建 10.64.0.2/24、MTU 1280 单一诊断 namespace。每轮有界 intake → `fiber_netns_tunnel_rx` → `fiber_netns_poll` → `fiber_netns_tunnel_tx` → SAB egress。若 Rust RX 返回 -4，保留一个尚未接受的包、统计 backpressure，poll 后根据进度/IRQ 再尝试；egress 满不继续取 ingress 或从 Rust dequeue，以免已取出的包被丢弃；无进展则等待。退出时销毁 namespace，返回诊断计数。此实现仅运行独立 ICMP 诊断，不与 guest run loop 同时运行、不处理实际 socket 定时期限。
- [worker-client.js](../Podish.Browser/frontend/src/worker-client.js) 的 `startTunnelPump(seedEcho)` 只在没有活跃诊断泵时启动，重置闲置环/control 后通过已有 invoke 启动 JSExport；返回的 Promise 在 managed pump 停止时才 resolve。停止用 `stopTunnelPump()` 写入独立 control stop flag 并 signal `IRQ_TUNNEL`，**不**向已阻塞 worker 发送另一个 JSExport 消息。重复 start 仅在前一次结束后允许；stop 为取消（测试先 drain，待发送包/剩余 ingress 不保证在 stop 后继续处理）。`writeTunnelPacket/readTunnelPacket/waitForTunnelOutput/tunnelStats` 是宿主侧边界；哑反射逻辑仅在测试脚本内。

#### 阻塞及唤醒证明

无包或背压停滞时，.NET 进入 `WaitForTunnelInterrupt()` → worker import `waitForTunnelInterruptSync()` → `interruptController.waitSync(IRQ_TUNNEL,-1)` → **`Atomics.wait(i32, IRQ_SEQ_INDEX=0, seq, waitTimeoutMs)`**。原有 waitSync 按 100ms 阻塞切片检查 IRQ，不会在切片超时后返回托管 pump 做轮询。页面写入 ingress 后 `signal(IRQ_TUNNEL)`：OR flags、增加 seq、`Atomics.notify(i32,0)`；页面每次消费 egress 也 signal bit8 以释放背压；stop 同理，与队列是否满无关。worker 发布 egress 后 signal bit9，页面用控制器的 `Atomics.waitAsync`（不支持时原有异步 timer fallback），不阻塞主线程，mask 将两个方向分开。

本步在 waitSync 增加可选 observer，仅对**实际 `Atomics.wait` 返回 `ok` 且匹配 bit8** 的等待累加 notified；已 pending 或竞态返回 `not-equal` 不计入。lastWaitUs 为整个对应同步等待调用的实测耗时。B 测试先要求 worker WAITING=1、空环且 wait 调用次数在约 25ms 内不变，然后由页面写位/发 IRQ；在读取回复（会额外 signal freed capacity）之前断言 notified 增长。这比只检查回包成功更严格，证明不是靠 pending IRQ 或超时轮询完成。

#### 真实浏览器结果

[tests/browser/netstack-tunnel-sab.py](../tests/browser/netstack-tunnel-sab.py)使用正式发布的 wwwroot、现有 CoopCoepHandler/worker-client，保存 JSON、截图、console log，并断言无 console error/pageerror。

- **场景 A**：冻结 ABI 没有 raw outbound IP 注入/ICMP 发起 socket，故使用任务允许的“pump 自发一包”方式：managed 构造合法 43 B Echo Request（源 10.64.0.2、目的 10.64.0.1、payload `sab-tunnel-echo`），直接从 managed 写 egress；测试 JS reflector 仅交换两 IPv4 地址并计算 IPv4 checksum，保留 ICMP 类型与 checksum，写回 ingress。Rust/smoltcp 生成真正 Echo Reply，由 managed 在 TX drain 时校验 IP 头/地址、双 checksum、ICMP id/seq/payload，JS 再独立校验并原样反射 Reply（无下一包）。不将 JS 伪造 Echo Reply 计作成功。
- **场景 B**：页面在上述稳定 idle wait 后独立构造 request，直接写 ingress 及 IRQ，检查实际 Atomics wait wake 计数和 1s 内有效 reply；无 worker postMessage、guest 定时器或忙等。
- **压力**：不消费 egress 直至两个环均 16/16，worker 进入阻塞；再写一包返回 -4，拒绝计数 +1。恢复消费后，32 个被接受的包全部按序校验，无 egress drop，停机无 pending。Node 单测另外覆盖两个方向的满环、oversize、FIFO 槽位回绕、短读保留与停止/等待 telemetry。Native Rust 本次未达到内部 -4（rxBackpressure=0）。

最终一轮原始 console 行：

```text
PASS A reflector {"bytes":43,"reflectedRttMs":0.934999942779541}
PASS B JS notify {"idleObservedMs":25.90999984741211,"workerWaitMs":26.145,"responseMs":0.1700000762939453,"notifiedBefore":0,"notifiedAfter":1}
PASS N=100 {"count":100,"elapsedMs":2.6650002002716064,"averageMs":0.02640000104904175,"p95Ms":0.04500007629394531,"maxMs":0.20000004768371582,"packetsPerSecond":37523.44933775554}
PASS tunnel-pump rx=135 tx=134 seedReply=1 rxBackpressure=0 txBackpressure=4 pending=0
Playwright assertion PASS (A/B, pressure, stop, no console errors)
```

同一成功发布复用、共 5 次独立 Chrome 启动（未重复发布），全部 A/B/pressure/stop PASS：

| Run | A 反射 RTT (ms) | B worker wait (ms) | B JS→reply (ms) | N=100 elapsed (ms) | mean RTT (ms) |
|---|---:|---:|---:|---:|---:|
| chrome | 0.870 | 26.105 | 0.150 | 2.570 | 0.02550 |
| chrome-2 | 0.885 | 26.390 | 0.160 | 2.680 | 0.02655 |
| chrome-3 | 0.875 | 27.230 | 0.155 | 2.695 | 0.02675 |
| chrome-4 | 0.895 | 25.915 | 0.145 | 2.625 | 0.02615 |
| chrome-final | 0.935 | 26.145 | 0.170 | 2.665 | 0.02640 |

每次 B notified 均从 0→1，未依赖 100ms wait 切片超时；每次压力均 32 accepted/1 rejected、egress dropped=0、managed txBackpressure=4、pending=0。100 个请求逐个验证 ICMP payload/identifier/sequence 往返，粗测 37,106–38,911 RTT/s；仅为同机器、同浏览器、短包、内存内同步/异步桥接时间，不代表最大吞吐、真实公网、加密或 guest app 延迟。JSON 保留每个 RTT 样本。

#### 发布、Native 回归及复现

先在 §7.5 旧 wwwroot 的 APFS 副本覆盖本次三个 public JS 模块，复用旧 WASM `RunTunnelSelfTest`（PASS），避免反复发布进行 JS 迭代。第一次正式 publish 在 21 s 失败于旧 StaticWebAssets manifest 仍引用 Vite 已替换的 hash 文件：

```text
No file exists for the asset at either location '/Users/jiangyiheng/repos/x86emu-android13/Podish.Browser/wwwroot/assets/AndroidDevices-C3Z4RgkG.js' or 'wwwroot/assets/AndroidDevices-C3Z4RgkG.js'.
```

将 `Podish.Browser/obj/1.5m/browser-sync/Release/net12.0/` 下已忽略的 `staticwebassets*`、`*.dswa.cache.json`、`swae.*` 中间产物移至外部诊断目录（未修改构建代码/锁），同参数重试正式 publish **60 秒**成功。共享审计仍为 37/37（独立复跑也 PASS）。

| 未压缩产物 | §7.5 baseline | 本节最终产物 | 增量 |
|---|---:|---:|---:|
| dotnet.native.*.wasm | 4,830,807 B | 4,830,807 B | 0 B |
| 全部 framework *.wasm | 29,576,351 B | 29,593,343 B | **16,992 B** |

Native `TunnelNetstackTests|PrivateEgressNatTests`：`Passed!  - Failed:     0, Passed:    24, Skipped:     0, Total:    24, Duration: 1 s - Fiberish.Tests.dll (net12.0)`；Node tunnel-sab + 旧 worker-output-irq 单测 3/3。

```sh
export TOOLCHAIN=/private/tmp/podish-formal-cache.0QIfey
export OUT=/tmp/podish-browser-tunnel-sab
# 正式 publish 使用新输出路径，复用已发布 wwwroot 时只运行测试。
python3 Podish.Browser/scripts/shared_toolchain.py --root "$TOOLCHAIN" --jobs 4 publish --out "$OUT/publish"
python3 tests/browser/netstack-tunnel-sab.py "$OUT/publish/wwwroot" \
  --chromium "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome" \
  --out "$OUT/chrome-final"
python3 Podish.Browser/scripts/audit_shared_browser.py "$OUT/publish/wwwroot" --out "$OUT/final-audit.json"
node --test Podish.Browser/frontend/test/tunnel-sab.test.mjs Podish.Browser/frontend/test/worker-output-irq.test.js
dotnet test Fiberish.Tests/Fiberish.Tests.csproj -c Release \
  --filter 'FullyQualifiedName~TunnelNetstackTests|FullyQualifiedName~PrivateEgressNatTests'
```

所有截图、console、JSON（含每包样本）、发布/回归/审计日志保留在 `/tmp/podish-browser-tunnel-sab/`，最终浏览器证据 `chrome-final/`。本节完成独立 P0 数据面与主线程唤醒验收；后续仍需把 pump 合入 guest scheduler 的实际生命周期/定时期限及 opt-in 策略，在宿主的读写边界替换测试 reflector 为协议传输，并验证实际 MTU、吞吐、断线及背压。未提前实作 Tailscale/DERP/WebSocket 或密码学路径。

### 7.7 Android guest 调度器接入与双向 ICMP（2026-12-10）

本节区分 **真实 Android 13 rootfs 的交互 shell** 与 **完整 init/netd/ConnectivityService 启动**。两种模式分别验证数据面，不以 shell-only 替代完整 A 验收。

#### 调度器、namespace 与路由

- `KernelScheduler.WaitForEvent`（包括 synchronous host waits）复用 `BrowserSchedulerHostBridge.WaitForEvent`；同一个有界 `BrowserTunnelService.Step` 在 park 前、唤醒后以及 runnable 路径的 `PollPendingInterrupts` 执行。guest 的等待掩码增加 `IRQ_TUNNEL = 1 << 8`；`IRQ_TUNNEL_OUTPUT = 1 << 9` 仍只由页面消费（worker 若消费此位会抢走页面的 egress 通知）。页面 ingress 写入、释放 egress 槽均走 `irq.signal(IRQ_TUNNEL)`，signal OR flags、递增 seq、`Atomics.notify(i32, IRQ_SEQ_INDEX)`；worker 在原 `interrupt-controller.mjs:waitSync` 的 `Atomics.wait(i32, IRQ_SEQ_INDEX, seq, waitTimeoutMs)` 阻塞。页面等待 egress 使用异步 wait。现有调度器定时器/wake/input/output/http IRQ 不变。没有新的 guest 独占循环、忙等线程或 Asyncify。
- owner 创建 namespace 后注册 pump，teardown 先解除注册再销毁 namespace。独立 `RunTunnelPump` 诊断入口仍可在无 guest 时运行，与 guest 共用 Step；不可与 guest 同时运行。Step drain ingress（最多一环）、poll、drain egress（直到容量耗尽），无进展回到原 park。保留 16 槽 × 1536 B/方向的环和 drop 计数；Rust RX 返回 -4 时保留一个待重试包，JS 释放 egress 槽后通知，避免静默破坏背压。
- Browser 五处限制：`AndroidDeviceConfig` 与 `BrowserExports` 两处请求改用 Private；`ContainerRuntimeService` 不再降级成 Host，Browser 创建 Tunnel（10.88.0.2/24，MTU 1280）、Native 仍 Nat；`SyscallHandlers.Socket` 仅允许 Browser 私有 namespace 走 AF_INET/IPv4-mapped 路径，不开 Browser host socket；`PrivateEgressPolicy` 是 NAT 专用策略，Browser 的 ENETUNREACH 防线保留，但 Tunnel 使用 `GuestNetworkState` 路由准入，不进入该策略。Browser Tunnel 不配置 host DNS 转发或 host port publishing。
- owner 在 guest 执行前调用 `GuestNetworkState.AddRoute`，安装 eth0 的 0.0.0.0/0 via 10.88.0.1，RTPROT_BOOT/RT_TABLE_MAIN。**GuestNetworkState 是唯一真源**；IPv4 default Add/Delete（包括后续 netlink 修改）在同一锁内选中最低 priority 的 default 并经新增 `fiber_netns_tunnel_set_default_gateway(handle: u64, gateway_be: u32) -> i32` 投影至 smoltcp，0 删除；投影失败回滚托管修改。Native Nat 不投影，三条冻结隧道 ABI / create_loopback 不变。这仅投影固定连接网段之外的 P0 默认路由，不表示 Rust 实现了全部 Linux 多表路由。实测 smoltcp Medium::Ip 可在没有 default 时仍发 raw IP，故路由准入仍由托管 guest socket 层的实时 lookup 执行，禁止把 Rust 表当成额外独立策略。
- Android ping 使用 AF_INET + SOCK_DGRAM + IPPROTO_ICMP。经用户批准增加 smoltcp `socket-icmp` feature 及 Tunnel-only `fiber_icmp_socket_{create_sized,bind,send_to,recv_from,can_read,can_write,get_local_endpoint}`；发送为真实 ICMP echo request（绑定 identifier、重算校验和），接收/等待走 smoltcp socket 和既有 datagram inode/poll。不是在 JS 或 host socket 代替 guest ping。JS→guest 的 echo request 由 smoltcp 回 reply。Native Nat 不启用此 ICMP 路径。

#### A：完整 Android 启动（未达成）

同一 prepared image（原始两层，加一层仅测试用 init service/脚本）进行了两次硬件显示启动：`StartAndroidDesktopWithWebGpu` 返回 `Error: Android WebGPU display initialization failed`；console 中有 `ANGLE GPU display initialization failed TypeError: Cannot read properties of undefined (reading 'features')`（`_wgpuAdapterHasFeature`）。复跑开启 Chrome unsafe WebGPU/GPU flags 仍失败。随后走软件显示 `StartAndroidDesktop`，owner/guest run loop 成功启动，但 **900.8 s** 上限仍无第一帧、无 netd/ConnectivityService 成功 marker、无 shell/eth0 的全启动证据。结果：

```text
T+900.8s started=True peerReplies=0 B2=False
[SysPrctl] Unhandled option: 1398164801
linker: Warning: failed to find generated linker configuration from "/linkerconfig/ld.config.txt"
RESULT FAIL peerReplies 0 B2 None
```

`android-software/canvas.png` 为黑屏，console error/pageerror 计数为 0；不能据此断言 UI 无 ANR 或 Ethernet CONNECTED。该次 B2 触发条件是 netd 诊断 marker，未出现所以没有发送 B2，不是收到包后超时。随后发现 Browser 默认 warn 隐藏了 GuestKmsgInode 的 Information marker，不能用日志缺失推断 netd 未启动。开启现有 `?fuseProfile=1`，无需重发 wasm。

复测中将 `ip`/ioctl-CIDR 查询与 `dumpsys connectivity` 解耦，完整 init 的 netd 启动和 eth0 地址证据已取得（`android-profile-parallel/console.log`）：

```text
TUNNEL_PROBE TUNNEL_PROBE_SHELL_READY netd=running
TUNNEL_PROBE IP eth0      Link encap:Ethernet  HWaddr 02:42:0a:58:00:02
TUNNEL_PROBE IP           inet addr:10.88.0.2  Mask:255.255.255.0
TUNNEL_PROBE IP           UP RUNNING  MTU:1280  Metric:1
```

完整 init 的 ingress/egress 实测见 B。软件显示仍无首帧，最终 240 s 复测 39 次 `dumpsys connectivity` 检查尚无 Ethernet CONNECTED，且两个信息级运行均观察到 system_server watchdog（`/data/system/dropbox/system_server_pre_watchdog@....txt.gz`、`system_server_watchdog@....txt.gz` 写入日志）。不能据此定位 watchdog 根因，也无同 fixture 的当次 A/B baseline 将问题归因到本次网络改动。**A 部分通过（netd、地址、tunnel 与完整 init 共存）；A 的 ConnectivityService/CONNECTED、完整 init 交互 shell/正常 UI 尚未验收。**

#### B：真实 Chrome + Android 13 userspace 与完整 init

使用用户提供的 `/private/tmp/podish-aosp-round2.HZ8ymr/browser-hardware-image/image.json`；shell-only 模式仅附一层 runtime APEX 路径 symlink（正常 init 尚未挂载 APEX），保留原 Android `/system/bin/sh` 与 `/system/bin/ping`。真实 guest 指令/系统调用通过 P0 Tunnel，页面仅针对 peer 10.88.0.1 实现 echo responder。最终严格测试（`android-shell-strict/`）console error/pageerror 为 0：

```text
PING 10.88.0.1 (10.88.0.1) 56(84) bytes of data.
64 bytes from 10.88.0.1: icmp_seq=1 ttl=0 time=5.00 ms
64 bytes from 10.88.0.1: icmp_seq=2 ttl=0 time=3.00 ms
64 bytes from 10.88.0.1: icmp_seq=3 ttl=0 time=3.00 ms
3 packets transmitted, 3 received, 0% packet loss, time 2007ms
rtt min/avg/max/mdev = 3.000/3.666/5.000/0.945 ms
TUNNEL_PROBE_PING_EXIT=0
TUNNEL_PROBE_WAITING_FOR_HOST
TUNNEL_PROBE_SHELL_RESUMED
:/ #
```

B1：3 个请求/对应回复均 84 B，src/dst 10.88.0.2 ↔ 10.88.0.1，type 8→0，id=1，seq=1/2/3，IPv4/ICMP checksum 均有效，JS responder 分别 0.065/0.025/0.015 ms。B2：JS 独立请求 payload `guest-tunnel-echo`，收到 `{"bytes":45,"src":"10.88.0.2","dst":"10.88.0.1","type":0,"code":0,"id":25201,"seq":1,"validChecksum":true}`，payload 也逐字校验。RTT **0.195 ms**，注入前 `waiting=true, waits=198, notified=1`，注入后 `waiting=false, waits=198, notified=2, lastWaitUs=1915`，两环 queued=0/dropped=0；不是等待 100 ms slice 超时。Playwright `RESULT PASS peerReplies 3`。两次先前 Android shell 复跑同样 3/3，B2 RTT 0.160 ms；合成 AArch64 真 guest syscall 测试也 3/3，B2 RTT 0.365 ms、notified 0→1。以上 RTT 为本机内存链路，不代表 Tailscale 或公网性能。

在完整 init 的诊断 service 中也执行了未修改的 Android ping；`android-profile-parallel/console.log` 的 guest kmsg 原文：

```text
TUNNEL_PROBE PING 64 bytes from 10.88.0.1: icmp_seq=1 ttl=0 time=8.00 ms
TUNNEL_PROBE PING 64 bytes from 10.88.0.1: icmp_seq=2 ttl=0 time=3.00 ms
TUNNEL_PROBE PING 64 bytes from 10.88.0.1: icmp_seq=3 ttl=0 time=9.00 ms
TUNNEL_PROBE PING 3 packets transmitted, 3 received, 0% packet loss, time 2016ms
TUNNEL_PROBE PING rtt min/avg/max/mdev = 3.000/6.666/9.000/2.626 ms
TUNNEL_PROBE TUNNEL_PROBE_PING_EXIT=0
```

完整 init 的早期 ingress 运行（`android-early-ingress/result.json`）：B2 收到 45 B echo reply（src=10.88.0.2, dst=10.88.0.1, type=0/code=0, id=25201/seq=1, checksum/payload 均校验通过），RTT **0.785 ms**，注入前 `waiting=true, waits=353, notified=0`，之后 `waiting=false, waits=353, notified=1, lastWaitUs=190`，无 ring drop；同一次捕获 3 个来自 guest 的 84 B echo requests 和 JS replies。信息级运行 `android-profile/` 中 B1 3/3、退出 0，B2 RTT 0.735 ms；最终同一次 `android-profile-parallel/` 复测中 B1 3/3、退出 0，B2 RTT **0.785 ms**、waiting=true→false、waits=343、notified=0→1、lastWaitUs=1000、两环无 drop，consoleErrors=[]。A 的状态未通过导致 `RESULT FAIL peerReplies 3 B2 {...}`。故完整 init 中的数据面 B1/B2 有独立实测证据，不仅是 shell-only。完整 A+B 验收仍需 CONNECTED，不能将整个 Playwright 测试的 FAIL 标为 PASS。

真实 Android ping 同时报告 `setsockopt(IP_RECVTTL): Protocol not available`、`setsockopt(IP_RETOPTS): Protocol not available`、`no SO_TIMESTAMP support, falling back to SIOCGSTAMP`；本次不实现这些 ancillary options，故打印 ttl=0，不影响 echo payload / checksum 实测。shell-only 截图 `final.png` 是诊断终端而非 Android Launcher。

#### 发布及 Native 回归

| 未压缩产物 | §7.6 baseline | 本节正式产物 | 增量 |
|---|---:|---:|---:|
| dotnet.native.*.wasm | 4,830,807 B | 4,847,660 B | **16,853 B** |
| 全部 framework *.wasm | 29,593,343 B | 29,631,764 B | **38,421 B** |

正式 publish 第一次 25 s 失败（旧 StaticWebAssets manifest 引用已替换的 `AndroidDevices-XEHqXQ7L.js`）。移动被忽略的 staticwebassets 中间产物至诊断目录，同参数重试 71 s 成功；随发布审计 `PASS: 37/37 shared framework memories`。旧独立诊断泵回归：`Playwright assertion PASS (A/B, pressure, stop, no console errors)`。

Rust 9/9；指定 Native 单测 90/90（原 89 + 默认路由删除/ICMP 回归，0 skipped）；Browser scheduler IRQ 单测 4/4。Native 实机原 19 项初次 19/19，最终构建首轮 18/19（没有抓到 PROBE_DNS 日志，但 HTTP/HTTPS 204 和 VALIDATED 通过），同 CLI、同 fixture 复跑 **19/19 PASS (126.65s)**。原文：`ok VALIDATED capability id=100 ... VALIDATED ...`、`ok eth0 address 10.88.0.2/24`，`PROBE_DNS www.google.com 357ms OK`、`PROBE_HTTP ... time=607ms ret=204`、`PROBE_HTTPS ... time=959ms ret=204`。人工核对 example.com 与 google.com 两张 WebView 截图实际渲染内容。首轮 DNS 日志缺失仍保留，不称为每次都通过。

```sh
export OUT=/tmp/podish-browser-guest-tunnel
export TOOLCHAIN=/private/tmp/podish-formal-cache.0QIfey
export IMAGE=/private/tmp/podish-aosp-round2.HZ8ymr/browser-hardware-image/image.json
python3 Podish.Browser/scripts/shared_toolchain.py --root "$TOOLCHAIN" --jobs 4 publish --out "$OUT/publish"
python3 tests/browser/netstack-guest-tunnel.py --wwwroot "$OUT/publish/wwwroot" --out "$OUT/synthetic-new"
python3 tests/browser/netstack-guest-tunnel.py --wwwroot "$OUT/publish/wwwroot" \
  --android-image "$IMAGE" --android-shell --timeout 60 --out "$OUT/android-shell-new"
python3 tests/browser/netstack-guest-tunnel.py --wwwroot "$OUT/publish/wwwroot" \
  --android-image "$IMAGE" --early-ingress --timeout 240 --out "$OUT/android-full-new"
dotnet test Fiberish.Tests/Fiberish.Tests.csproj -c Release \
  --filter 'FullyQualifiedName~PrivateEgressNatTests|FullyQualifiedName~NetControlPlaneTests|FullyQualifiedName~ContainerRuntimeServiceDnsTests|FullyQualifiedName~NetstackSocketOptionTests|FullyQualifiedName~TunnelNetstackTests'
dotnet test Fiberish.Tests/Fiberish.Tests.csproj -c Release --filter 'FullyQualifiedName~BrowserSchedulerIrqTests'
(cd Fiberish.Netstack && cargo test --locked)
```

Native 实机使用 `tests/android/native-private-network.py`（参数见 Native 网络文档/本次 artifact 的 run-config.json 和 command.json）。所有截图、console、packet summary JSON、Native 逐项结果和发布日志保留在 `$OUT`；最终证据目录为 `android-shell-strict/`、`android-profile-parallel/`、`native-final-e2e-repeat/`。没有引入 Tailscale/WebSocket/加密。

### 7.8 完整 framework 启动的归因实验（2026-12-10）

**结论 A：§7.7 的无首帧 / system_server watchdog 是本次 Browser 私有网络改动之前就可复现的平台问题。** 实测在同一 fixture、同一软件显示入口、同一观测脚本下，`b7300a1e`（Host）和 `bfcccbd3`（Tunnel）均在 900 s 内无首帧，且首次完整 watchdog 的时间分别为 T+162.700 s 和 T+163.649 s；两侧各确认 6 个 pre-watchdog 与 6 个 watchdog 文件存在。本结论只归因这次完整 framework 启动的相同失败现象，不等同于已经证明所有 Android 网络功能（特别是 Tunnel 的 Ethernet CONNECTED）无回归；未进行二分或修改生产代码。

#### 对照条件与复现

- 基准 `b7300a1e722f9866a5335c0484f2ac8d505952c0` 独立 worktree，当前 `bfcccbd3debbdb8f7311a6574de7a5c7d28d24a5`；使用同一正式 shared toolchain、4 jobs、Release、`FiberGuestI386=false`、`FibercpuBakingPreset=1.5m`、`WasmBlockJit=ON`、ReadyToRun composite 与 WebCIL。两次 publish 随包共享内存审计均 `PASS: 37/37 shared framework memories`。
- 同一原始双层镜像 `/private/tmp/podish-aosp-round2.HZ8ymr/browser-hardware-image/image.json`，rootfs blob 1,067,253,760 B；一次构造第三层诊断 overlay，两侧共用该 prepared store（以 `/android-lite/image.json` 提供），不修改原镜像。最终 image.json SHA-256 `cf0dfa8649d4a5c1fcf8158814697924fbca041efd9313d468240a4aa0a24e31`；所有 layer blob/index 哈希见 `fixture-hashes.json`。
- 共用外部 `run.py`（SHA-256 `14091ca422adb1792bc9015d9d0f6d75535f534726f9bac86a7f0427f4a08ae6`）、`probe.tar`、Chrome 158.0.8127.108，独立新浏览器实例，1200×900 viewport、960×540 canvas、COOP/COEP localhost；软件显示均调用 `StartAndroidDesktop(image,24,80)` + `startRunLoop`，`imageCache=off&fuseProfile=1`，不注入/反射隧道流量。probe 在 `init.svc.netd=running` 启动，独立查询 ifconfig/ip、每 10 s 记录 netd/boot_completed 和 watchdog 文件存在性、循环 `timeout 20 dumpsys connectivity` 后 sleep 5 s；以 host 单调时钟为时间轴。两侧软件运行**串行**，各自到 900 s deadline 即结束观测（最终计时均 900.002 s）。
- 基准 fresh worktree 首次 publish 因被 git ignore 的 Cargo.lock 不存在而失败（`cannot create the lock file .../Fiberish.Netstack/Cargo.lock because --locked was passed to prevent this`）；两版本 Cargo.toml 依赖版本相同、仅 ICMP feature 不同，复制现有 lock（SHA-256 `546ca89986d71c0a24997a9224d6479c1a3b294575473de56c9bd5218264d12f`）后不改参数重试成功，用时 101 s。当前发布 77 s。未再遇到 stale StaticWebAssets 错误；没有修改 tracked build 或功能代码。

```sh
export OUT=/tmp/podish-browser-attrib
export TOOLCHAIN=/private/tmp/podish-formal-cache.0QIfey
export REPO=/Users/jiangyiheng/repos/x86emu-android13
git worktree add /tmp/podish-attrib-baseline b7300a1e
cp Fiberish.Netstack/Cargo.lock /tmp/podish-attrib-baseline/Fiberish.Netstack/Cargo.lock
# prepare.py 仅执行一次，生成共用 fixture；已保留 probe.sh/probe.rc/probe.tar。
python3 "$OUT/prepare.py"
(cd /tmp/podish-attrib-baseline && python3 Podish.Browser/scripts/shared_toolchain.py \
  --root "$TOOLCHAIN" --jobs 4 publish --out "$OUT/baseline/publish")
python3 Podish.Browser/scripts/shared_toolchain.py --root "$TOOLCHAIN" --jobs 4 \
  publish --out "$OUT/current/publish"
python3 "$OUT/run.py" --repo /tmp/podish-attrib-baseline \
  --wwwroot "$OUT/baseline/publish/wwwroot" --out "$OUT/baseline/software" --timeout 900
python3 "$OUT/run.py" --repo "$REPO" \
  --wwwroot "$OUT/current/publish/wwwroot" --out "$OUT/current/software" --timeout 900
# 单点 WebGPU 对照（同一模块、相同 Chrome --enable-unsafe-webgpu --enable-gpu）。
export ANGLE=/private/tmp/podish-readback-commit.KuL5mm/module-0051
python3 "$OUT/run.py" --repo /tmp/podish-attrib-baseline \
  --wwwroot "$OUT/baseline/publish/wwwroot" --out "$OUT/baseline/webgpu" --angle-dir "$ANGLE" --timeout 30
python3 "$OUT/run.py" --repo "$REPO" \
  --wwwroot "$OUT/current/publish/wwwroot" --out "$OUT/current/webgpu" --angle-dir "$ANGLE" --timeout 30
git worktree remove /tmp/podish-attrib-baseline
```

（实际单点 WebGPU 对照先于软件运行；复现目录应为空或使用新的 out 路径。）

#### 软件路径：时间线与 marker

所有时间为 harness 发起页面启动后的 T+ 秒，marker 的 guest 日志正文保持原样。

| 观察项 | 基准 b7300a1e（Host） | 当前 bfcccbd3（Tunnel） |
|---|---|---|
| publish（成功一次） | 101 s | 77 s |
| `ATTRIB_RUN_LOOP_STARTED` | 0.268 | 0.267 |
| init starting service 'netd' | 10.269 | 10.321 |
| `ATTRIB NETD=running` | 10.971 | 11.006 |
| eth0 | 12.214 `ifconfig: socket 2 0: Address family not supported by protocol`；12.576 `Device "eth0" does not exist.` | 12.195 `inet addr:10.88.0.2 Mask:255.255.255.0`；12.196 `UP RUNNING MTU:1280` |
| 首次 dumpsys | 12.870 `Can't find service: connectivity` | 12.909 同报错 |
| 首次可见 ConnectivityService dump | 93.496 `Active default network: none` | 95.527 `Active default network: none` |
| 首次 pre-watchdog rename | 122.487 | 124.396 |
| 首次 watchdog rename | 162.700 | 163.649 |
| guest 确认完整 watchdog 文件存在 | 169.273 | 170.550 |
| 最后一次得到 default network dump | 868.093 `none` | 891.290 `none` |
| Ethernet CONNECTED marker | 0（141 次 dumpsys） | 0（140 次 dumpsys） |
| 最后一次 netd/boot_completed 采样 | 894.116 `netd=running boot_completed=` | 896.351 `netd=restarting boot_completed=` |
| boot_completed=1 采样 | 0/85 | 0/85 |
| 首帧 marker | 0，900.002 s 截止 | 0，900.002 s 截止 |
| canvas 截图 | 8/8 RGB 所有像素为 (0,0,0) | 8/8 RGB 所有像素为 (0,0,0) |
| console error / pageerror | 0 | 0 |
| guest 确认不同 watchdog 文件数 | 6 pre / 6 full | 6 pre / 6 full |

首个 watchdog rename 与随后 `-f` 检查记录的实际文件：

```text
# baseline
T+122.487 ... newpath='/data/system/dropbox/system_server_pre_watchdog@1796847866084.txt.gz'
T+162.700 ... newpath='/data/system/dropbox/system_server_watchdog@1796847906298.txt.gz'
T+169.273 WATCHDOG_FILE: ATTRIB WATCHDOG_FILE /data/system/dropbox/system_server_watchdog@1796847906298.txt.gz
# current
T+124.396 ... newpath='/data/system/dropbox/system_server_pre_watchdog@1796848769433.txt.gz'
T+163.649 ... newpath='/data/system/dropbox/system_server_watchdog@1796848808685.txt.gz'
T+170.550 WATCHDOG_FILE: ATTRIB WATCHDOG_FILE /data/system/dropbox/system_server_watchdog@1796848808685.txt.gz
```

两侧日志均记录 13 次 init starting netd；基准、当前分别 141/140 次 dumpsys 返回、82/83 次记录 `Active default network: none`。未取得 watchdog 压缩文件的内容/堆栈，仅确认文件确实存在；本实验不定位 watchdog 的具体根因。

#### WebGPU 路径：同一个 TypeError 已存在于基准

两侧用完全相同的 `/private/tmp/podish-readback-commit.KuL5mm/module-0051`（mjs SHA-256 `5f79dcef845d9ff9e97b81560d72abba50eca9de0b2dc2fee9968b191b5f454a`，wasm `4c707f8a1d7d892e416da015536eada2030788c5fdd2904d4595b39f8b6d55d3`）。基准 T+0.251 s、当前 T+0.199 s 均有相同报错（仅端口不同），与 §7.7 的栈定位相同：

```text
ANGLE GPU display initialization failed TypeError: Cannot read properties of undefined (reading 'features')
    at _wgpuAdapterHasFeature (.../angle-webgpu/angle-webgpu.mjs:5280:22)
    at .../angle-webgpu/angle-webgpu.wasm:wasm-function[8507]:0x1e3b23
ATTRIB_START_ERROR Error: Android WebGPU display initialization failed
```

未进入 run loop；基准 1.058 s、当前 1.039 s 终止该单点测试。确认该错误在本次网络改动前即可复现。

#### 证据目录与收尾

`/tmp/podish-browser-attrib/` 保存共用 harness、fixture/hash、`comparison.json`（包括每张 canvas 的像素极值、具体 watchdog 文件名及时间戳）以及：

- `baseline/`、`current/` 各有 `publish.log`、`boot.log`、`publish/browser-abi-manifest.json`；
- `<side>/software/{config.json,console.log,markers.log,result.json,final.png,canvas.png,canvas-*s.png}`；
- `<side>/webgpu/{config.json,console.log,markers.log,result.json,final.png,canvas.png}`；
- 基准首次缺锁的失败日志 `baseline/publish-lock-missing.log`。

已移除基准 worktree，未修改生产代码。归因实验支持将完整 Android framework / 显示启动缺口从 P0 Tunnel 数据面中单独跟踪。

### 7.9 system_server watchdog 根因（2026-12-10）

**阻塞点已定位到 AudioService 启动依赖，而非 Tunnel、显示合成等待或 system_server Java monitor 死锁。** Host/Tunnel 各两份原始 watchdog 转储的主线程调用链相同：AudioService 构造 → AudioProductStrategy JNI → 等待尚未注册的 `media.audio_policy`。两侧 audioserver 在约 17–18 s 开始反复 SIGABRT。对同一镜像的实际 ELF 反汇编、audioserver crash 栈及独立 guest `clock_gettime` 探针进一步把故障定位至 AudioFlinger 构造时的 32-bit 时间种子溢出：Browser 暴露给 guest 的 CLOCK_MONOTONIC 秒数为约 1.797×10⁹（与 UNIX realtime 同数量级），乘 8 超过 UINT32_MAX，命中该构造函数的 abort 条件。未改生产代码。

#### 1. 原始转储获取与验证

复用 §7.8 已发布的 `b7300a1e`（Host）及 `bfcccbd3`（Tunnel）产物，不重新发布；相同两层 Android 原镜像，追加相同一次性诊断层，不改变 Android/guest 服务启动策略。原 900 s 运行的临时 guest 文件系统已随浏览器退出消失；本次仅重取每侧首个 pre-watchdog 和 watchdog，不重跑 900 s。各侧 200 s deadline，原始 gzip 在完成 rename 后由 guest init 诊断 service 复制到 `/data/local/tmp/wd-probe/`，记录长度和 sha256sum，用 `base64 -w 512` 编号块，经现有 `/dev/kmsg` / INFO SAB log 路径输出；host 检查所有序号、字节数、SHA-256 及 gzip 解压，才写出完整文件。没有改传输或持久卷行为。附抓 `logcat -d -b main -b system -b crash` 中的 WATCHDOG/Blocked in/binder/futex/monitor 行及 `/data/anr` 列表。

| 侧 / 转储 | rename (T+秒) | 文件发现 (T+秒) | gzip B | 解压 B | 导出完成 T+秒 |
|---|---:|---:|---:|---:|---:|
| Host pre-watchdog | 119.385 | 119.782 | 13,138 | 131,874 | 126.325 |
| Host watchdog | 157.915 | 158.885 | 13,158 | 132,078 | 164.870 |
| Tunnel pre-watchdog | 120.372 | 121.307 | 13,128 | 131,257 | 128.124 |
| Tunnel watchdog | 159.166 | 160.154 | 13,203 | 130,952 | 166.490 |

各 35 块、0 missing、SHA-256 与 guest 完全一致，gzip 解压完成，文本包括目标进程栈与其他 native 进程 end marker，非截取的 stack snippet。两侧均 0 console error/pageerror，观测止于 200.000/200.003 s。辅助 logcat pre 阶段获取到目标等待日志与 ANR 文件列表；full 阶段到 deadline 时部分辅助日志尚未输出完（不影响已在 164.870/166.490 s 完整取回的原始 watchdog）。实际文件与散列：

```text
baseline/capture/system_server_pre_watchdog@1796850110531.txt.gz
c60b67507f52dc6dc5cdbaefc4dc31a03b90e103357d87a340674ef619bcfea0
baseline/capture/system_server_watchdog@1796850149062.txt.gz
c280f5d003a88bd620198b3389e47cb599d67888b4036086a2d78722a622932f
current/capture/system_server_pre_watchdog@1796849906231.txt.gz
18a03138e14276e0b8b41c9a682d0dd3bab756a1601e7f744e6bb5ead1545f35
current/capture/system_server_watchdog@1796849945025.txt.gz
6d13cc234cb1afb77edb9657455570d71fa9923e53dc55c5e00f6a9b11eea1ae
```

#### 2. system_server 阻塞的线程、monitor 与等待对象

四份 dump 的 Subject 都是 `Blocked in handler on main thread (main)`。以下为 current full 的原文（省略线程元数据及后续 frames）：

```text
"main" prio=5 tid=1 Native
  | sysTid=292 nice=0 cgrp=default sched=0/0 handle=0xf5b084f8
  | state=S schedstat=( 0 0 0 ) utm=2411 stm=0 core=0 HZ=100
  | held mutexes=
  native: #00 pc 00000000000a2b78  MMAP2 (???)
  native: #01 pc 00000000000649ec  MMAP2 (???)
  native: #02 pc 0000000000061424  MMAP2 (???)
  native: #03 pc 000000000006cb40  MMAP2 (???)
  native: #04 pc 0000000000083304  MMAP2 (???)
  native: #05 pc 0000000000191a4c  MMAP2 (???)
  native: #06 pc 00000000001a8aa0  MMAP2 (Java_android_media_audiopolicy_AudioProductStrategy_native_1list_1audio_1product_1strategies__Ljava_util_ArrayList_2+128)
  at android.media.audiopolicy.AudioProductStrategy.native_list_audio_product_strategies(Native method)
  at android.media.audiopolicy.AudioProductStrategy.initializeAudioProductStrategies(AudioProductStrategy.java:191)
  at android.media.audiopolicy.AudioProductStrategy.getAudioProductStrategies(AudioProductStrategy.java:77)
  - locked <0x0776e027> (a java.lang.Object)
  at com.android.server.audio.AudioService.<init>(AudioService.java:1049)
  at com.android.server.audio.AudioService.<init>(AudioService.java:981)
  at com.android.server.audio.AudioService.<init>(AudioService.java:964)
  at com.android.server.audio.AudioService$Lifecycle.<init>(AudioService.java:909)
  at com.android.server.SystemServiceManager.startService(SystemServiceManager.java:221)
  at com.android.server.SystemServer.startOtherServices(SystemServer.java:2132)
```

基准 PID/TID=285，monitor `0x00a704e4`；当前 PID/TID=292，monitor `0x0776e027`。各自在 pre/full 间保持同一对象。七个 native PC、Java 调用链完全相同；四份中未见其他线程等待该对象的记录。main **持有**这个 monitor，不是等待取得该 monitor；native 栈顶未符号化，不能从 `MMAP2 (???)` 断言 futex 的具体 syscall。等待对象由同 PID/TID 的实际 logcat 识别：

```text
# Host
12-09 21:01:18.966   285   285 I ServiceManager: Waiting for service 'media.audio_policy' on '/dev/binder'...
12-09 21:01:24.658   285   285 I ServiceManager: Waiting for service 'media.audio_policy' on '/dev/binder'...
# Tunnel
12-09 20:57:57.755   292   292 I ServiceManager: Waiting for service 'media.audio_policy' on '/dev/binder'...
12-09 20:58:03.366   292   292 I ServiceManager: Waiting for service 'media.audio_policy' on '/dev/binder'...
```

当前 T+18.054 s、基准 T+16.920 s 首次 init 记录 `Service 'audioserver' ... received signal 6`；两侧 200 s 日志各 34 次，且有对应 vendor.audio-hal 重启/被 signal 9 终止。诊断期间 guest 时间继续推进、logcat 每隔约 5–6 秒重复 service lookup、watchdog 仍按期出 dump；没有卡在显示合成调用链或 netlink。dump 中 `/proc/.../wchan` 不存在和 watchdog 后期 `/proc/sysrq-trigger` EACCES 均是已观察到的诊断缺口，不能替代 AudioService 等待证据。不能据此证明 binder/futex 所有行为均正确，但没有证据支持本次等待为 binder 事务死锁，而有明确的未注册服务及服务进程自身死亡证据。

#### 3. audioserver 为什么不能提供服务：ELF + 实测时钟

另做一个 90 s 上限的当前侧短 probe（实际 52.145 s 结束），不等 watchdog，导出完整 crash buffer 和 audio 相关 main/system/crash 过滤日志，均 SHA-256 校验成功。T+39.302 s 的独立 guest 查询：

```text
WD SERVICE_CHECK Service media.audio_policy: not found
12-09 21:03:32.589    79    79 F libc : Fatal signal 6 (SIGABRT), code -1 (SI_QUEUE) in tid 79 (DeviceEffectMan), pid 79 (DeviceEffectMan)
F DEBUG : Cmdline: /system/bin/audioserver
F DEBUG : pid: 79, tid: 79, name: DeviceEffectMan  >>> /system/bin/audioserver <<<
F DEBUG :       #00 pc 0000000000051994  MMAP2
F DEBUG :       #01 pc 00000000000356cc  MMAP2
F DEBUG :       #02 pc 00000000000349b4  MMAP2
F DEBUG :       #03 pc 0000000000001100  ELF_LOAD
F DEBUG :       #04 pc 000000000004a1f4  MMAP2
```

前 5 个 crash 的 stack 相同。无 Abort message，原始栈提示映射名/BuildId 丢失。没有用猜测的 native library 版本来符号化：从**同一镜像** rootfs.index.json 的 DataOffset/Size 提取实际 `/system/bin/audioserver`、`/system/lib64/libaudioflinger.so`、`/system/apex/com.android.runtime/lib64/bionic/libc.so`（第二层不覆盖这些文件，并保存 SHA-256），用 llvm-objdump、llvm-nm、llvm-readelf 交叉匹配四个 PC。相关 RX 段 offset=VA；匹配的精确调用指令构成连续调用链：

```text
audioserver:        1100: bl AudioFlinger::instantiate()@plt
libaudioflinger:   349b4: bl AudioFlinger::AudioFlinger()@plt
libaudioflinger:   356cc: bl abort@plt
libc:              51994: ...                  # abort() 的 syscall 后一条指令
```

AudioFlinger ctor dynamic symbol `0x34c38`；在同一构造函数内实测反汇编：

```text
35308: add x1, sp, #0x18
35318: mov w0, #0x1
353b4: bl clock_gettime@plt
353b8: ldr x8, [sp, #0x18]
353c4: cmp x8, #0x1
353c8: csinc w8, w8, wzr, gt
353d0: lsl x8, x8, #3
353d4: tst x8, #0xffffffff00000000
353d8: b.ne 0x356c8
...
356c8: mov w0, #0xc
356cc: bl abort@plt
```

即 CLOCK_MONOTONIC（clockid 1）取得的 seconds（大于 1 时转 uint32）× 8 必须适合 32 bit；在未截断的范围内 seconds 上限为 536,870,911。超过时跳到**正是 crash stack 所记录的 abort callsite**。同一 abort block 另有 vector 内存地址比较分支；未在 audioserver 指令级抓现场寄存器，但下面实测时钟值已独立满足时间分支的充分条件。

为验证该条件，在两版原 publish 上以同 Android 镜像再加一个静态 AArch64 小程序，仅执行真实 guest `clock_gettime`，报告 timespec 与上述种子表达式。未修改 AudioFlinger 或任何 syscall handler。实测：

| 版本 | 观测 T+秒 | CLOCK_MONOTONIC sec/nsec（rc=0） | CLOCK_REALTIME sec | CLOCK_BOOTTIME sec | uint32(sec)×8 |
|---|---:|---|---:|---:|---:|
| Host | 10.598 | 1796850368 / 902020096 | 1796850368 | 1796850368 | 14,374,802,944 |
| Tunnel | 10.616 | 1796850356 / 757114880 | 1796850356 | 1796850356 | 14,374,802,848 |

两个结果远超 UINT32_MAX=4,294,967,295，guest 输出 `overflow=1`。两次均约 11.06 s 正常结束。这不是 guest 不推进时钟，而是 guest MONOTONIC 和 BOOTTIME 的**绝对值与 realtime 同一 UNIX epoch 数量级**。对应仓库 `Fiberish.Core/Syscalls/SyscallHandlers.System.cs:717–728` 直接使用 `Stopwatch.GetTimestamp()/Stopwatch.Frequency`，没有 guest 启动原点归一化；`GetSleepClockNs`（688–700）与 `Core/MonotonicClock.cs:12–18` 也使用相同绝对 origin。实测所见的 Browser 时间域满足 overflow 分支，同时 crash PCs 精确匹配该 abort 位点，随后 service check/等待与 watchdog 栈闭合了证据链。没有捕获首次 audioserver clock call 的 live 寄存器，也没有执行更换 clock origin 后的反事实 boot；本节不声称验证了修复。

#### 4. 最小复现窗口与后续边界

复用 §7.8 的 publish 与同一基础 fixture，使用外部脚本（输出目录需新建；prepare.py 只执行一次）。不需要 worktree 或重新 publish。

```sh
export D=/tmp/podish-browser-watchdog
export A=/tmp/podish-browser-attrib
# 两份已发布代码对应的 frontend/src 已用 git archive 保存于 D。
python3 "$D/prepare.py"
for side in baseline current; do
  if [ "$side" = baseline ]; then rev=b7300a1e; else rev=bfcccbd3; fi
  python3 "$D/run.py" --src "$D/$side/src" --revision "$rev" \
    --wwwroot "$A/$side/publish/wwwroot" --out "$D/$side/capture" --timeout 200
  python3 "$D/extract.py" "$D/$side/capture"
  # 判定：两个 export-summary entries valid=true，Subject / main stack 同上。
done
# 更短的 clock predicate 回归（约 11 s）：
python3 "$D/clock-probe/prepare.py"
python3 "$D/clock-probe/run.py" --src "$D/current/src" --revision bfcccbd3 \
  --wwwroot "$A/current/publish/wwwroot" --out "$D/clock-probe/current" --timeout 30
grep 'WD CLOCK' "$D/clock-probe/current/console.log"
# 约 39 s 可见 audio_policy not found + crash buffer，52.145 s 导出完：
python3 "$D/audio-probe/prepare.py"
python3 "$D/audio-probe/run.py" --src "$D/current/src" --revision bfcccbd3 \
  --wwwroot "$A/current/publish/wwwroot" --out "$D/audio-probe/capture" --timeout 90
python3 "$D/extract.py" "$D/audio-probe/capture"
```

全 watchdog 窗口 200 s 已验证（最早完整导出 164.870 s，最晚 166.490 s；约 170 s 仅够转储，200 s 额外保留辅助日志）。clock 判定只需 11 s，可在完整 framework 起起来前查出 epoch overflow；audio-only 查证只需约 52 s，分别比完整 watchdog 更短。未尝试通过删减 Android 必要服务来加速，以免改变故障。

全部证据在 `/tmp/podish-browser-watchdog/`：各侧 `capture/{system_server*.txt.gz,system_server*.txt,export-summary.json,console.log,markers.log,supplemental.log,canvas.png,final.png}`；`stack-comparison.json`、`clock-comparison.json`、`symbols/{audioserver.disasm,audioflinger-ctor.disasm,symbol-match.txt}`、`audio-probe/capture/audio-{crash,filter}.txt{,.gz}`、`clock-probe/{baseline,current}/console.log`、原始 fixture/hash 与复现脚本。没有修改生产代码：时钟域涉及 clock_gettime、absolute sleep/futex/timerfd 等，不是单一 JNI 或 watchdog 的低风险补丁。本次定位与网络路径无关，后续应单独收敛 guest monotonic clock origin 与所有 absolute deadline 的一致性，再复跑短探针、音频服务注册和完整 Android framework。

### 7.10 guest 单调时间域修复与 framework 推进（2026-12-10）

本节执行 §7.9 的时钟修复：**修复 CLOCK_MONOTONIC epoch-sized overflow，原 AudioFlinger SIGABRT 不再复现，media.audio_policy 已成功注册；200 s 内仍出现另一组 watchdog，完整 framework 验收尚未全部通过。** 未改 Rust/Netstack 或发布参数，也未越过本次时间域范围修理新的 framework 阻塞。

#### 唯一基准与时间消费者审计

`Fiberish.Core/Core/MonotonicClock.cs` 只有一个 runtime 启动基准 `OriginTicks = Stopwatch.GetTimestamp()`，由首次 KernelScheduler 构造触发类型初始化。其后的 `Nanoseconds = ToNanoseconds(Stopwatch.GetTimestamp() - OriginTicks)`、`Milliseconds = Nanoseconds/1000000` 共用此 origin；不为每个 syscall、task 或 clock 建立独立 origin。不论 Browser 或 Native，guest 单调域现在是 emulator runtime 启动相对的，而不是 host 的绝对 Stopwatch origin。原 scheduler 局部 TimeWheel/CurrentRealTick 仍用于**相对**等待，guest 绝对 deadline 首先在相同 guest 时间域减去 now 转成 delay，不直接把 guest absolute 数值当成 wheel tick。REALTIME/TAI、UTC 文件/IPC 元数据仍为 epoch。未改 syscall 返回码/结构布局。

审计范围：基于 `4abf53c4` 的 `rg/git grep` 枚举 Stopwatch.GetTimestamp/Stopwatch.Frequency/MonotonicClock.Milliseconds/DateTime.UtcNow/DateTimeOffset.UtcNow/Environment.TickCount64，另查所有 CLOCK_*、CurrentTick 和 guest 可见图形 timestamp 消费点。逐行 118 项（包含传递调用与下面额外边界）保存于 `/tmp/podish-clock-fix/inventory-analysis.tsv`，前后 grep 原文亦保留。下表为按文件及原始行号合并的落点：

| 文件（修改前行号） | 改动 | 理由 |
|---|---|---|
| `Core/MonotonicClock.cs:10–18`, `Core/KernelScheduler.cs:80` | 直接改 | 唯一 origin，scheduler 初始化；ns/ms 同源 |
| `Syscalls/SyscallHandlers.System.cs:39–54` | 直接改 | sysinfo uptime、times elapsed ticks 不再各自创建 origin |
| 同文件 :696–700, 717–728 | 直接改 | GetSleepClockNs 与 TryGetClockTime 的 MONOTONIC/RAW/COARSE/BOOTTIME 读取同一 ns |
| 同文件 :577, 642–663 | 传递改 | nanosleep、clock_nanosleep relative/absolute、SleepSyscallCompletion remain 经同一 helper；absolute REALTIME 仍 epoch |
| 同文件 :60,487,692,712,853 | 不改 | time/gettimeofday/realtime/TAI epoch；CPU clock resolution 用频率而非 absolute |
| `Syscalls/SyscallHandlers.Thread.cs:74,111,463,495` | 传递改 | futex WAIT_BITSET/WAIT_REQUEUE_PI 的 time32/time64 absolute 使用 GetSleepClockNs；FUTEX_WAIT relative 与 origin 无关 |
| `Syscalls/SyscallHandlers.Time64.cs:15–20,462,526` | 传递改 | POSIX timer absolute monotonic 使用 MonotonicClock.Milliseconds、REALTIME epoch；relative 和 gettime remaining 保持 scheduler 局部期限差 |
| `Syscalls/VirtualFDs.cs:459–461` | 传递改 | timerfd MONOTONIC/BOOTTIME/BOOTTIME_ALARM absolute 使用同一 ms；REALTIME/REALTIME_ALARM epoch |
| `Syscalls/ProcFsManager.cs:366–367,385` | 直接改 | /proc/uptime、stat btime 与 sysinfo/BOOTTIME 同源 |
| `VFS/DrmCardInode.cs:567,588` | 传递改 | flip timer delay 和返回 guest 的 DRM_EVENT_FLIP_COMPLETE timestamp 使用同一 ms |
| `VFS/EvdevInode.cs:154–155` | 直接改 | EVIOCSCLOCKID=1/7 input_event 使用 boot-relative us；0 保持 epoch |
| `Podish.Core/Graphics/VirtualGpuSyncFile.cs:54–58` | 直接改 | guest sync_file timestamp_ns 与 clock_gettime MONOTONIC 一致 |
| `Podish.Wayland/WaylandCore.cs:1064–1076`、WaylandPhysicalPresentationProtocol 注释 | 直接改 | renderer 原始 physical timestamp 进入 guest fence/wp_presentation 时统一 FromHostNanoseconds；discard 的 0 保持；Host KmsEglWindow 的实际 timestamp 验证不改 |
| `Core/KernelScheduler.cs:729,1207,1282`、KernelScheduler.BootProfile.cs:12–200、KernelScheduler.AArch64Smp.cs:547–615 | 不改 | scheduler 相对耗时/切片/诊断/自旋，raw 起止点同域 |
| `Core/FiberTask.cs:253,264,273,289–291` | 不改 | CPU accounting duration，CPU clocks 累加运行耗时 |
| `Syscalls/SyscallHandlers.Select.cs:214`、SysVSemManager.cs:252,330–331 | 不改 | select 诊断耗时/semtimedop 相对等待；raw 起止同域 |
| `Memory/{MonotonicTime,MemoryStatsSnapshot,AddressSpacePolicy}.cs` | 不改 | LRU、cache TTL、内存统计内部时间，非 guest 时钟 |
| `VFS/FuseFileSystem.cs:174,180`、FuseDevice.cs:61,72,81,285 | 不改 | FUSE TTL/roundtrip 内部域 |
| `VFS/BinderDeviceInode.cs:376`、BlockingHostOperationAwaitable.cs:152 | 不改 | profile/诊断时间，非 guest deadline |
| `Net/LoopbackNetNamespace.cs:850,953`、VFS/NetstackSocketInode.cs:1658,1686,1702、HostSocketProbeEngine.cs:174,637 | 不改 | smoltcp/host sockets polling 与内部 timeout，网络时间源一致且不作为 guest timestamp |
| `Syscalls/SysVShmManager.cs:127,262,305,408,459,552`、SysVSemManager.cs:204,318,421,459,499,630；Filesystem.Utimes.cs:32；VFS/{DevPts,Structs,ProcFs}.cs | 不改 | IPC/文件 stat 时间戳是 realtime |
| `Podish.Core/Graphics/KmsEglWindow.cs:95–98`、DesktopWaylandCompositor.cs:2176、BrowserAndroidDesktop.cs:72、BrowserExports.TunnelPump.cs:115 | 不改 | host physical timestamp 校验/动画时间/协议 origin 未指定的 wl_callback.done / smoltcp 内部时钟；实际 frame presentation guest timestamp 已在 Wayland 边界转换 |

原 PosixTimerTests / VirtualFDsTests 本来就从 MonotonicClock 取 deadline，没有放宽其原断言；新增 syscall 级测试直接从 guest clock_gettime 计算 now+50 ms，针对 MONOTONIC/REALTIME 的 nanosleep及 FUTEX_WAIT_BITSET、MONOTONIC/BOOTTIME/REALTIME 的实际 timerfd read，另测 monotonic 量级/递增、RAW/COARSE/BOOTTIME 同域、realtime epoch。新增 host physical timestamp 归一化测试；原 guest sync fence 和 physical present 测试一并复跑。发起绝对期限的测试使用独立 host Stopwatch 测实际等待，50 ms 请求的断言为 [35,500] ms（能拒绝立即返回、明显错误或无期限等待，不更改既有测试断言）。

#### 单测与 Browser 发布

- 指定精确过滤集实际 **119/119 PASS**（原 94 网络/scheduler 范围加 PosixTimerTests、VirtualFDsTests 25 项），0 skipped。
- 另跑 `GuestClocks_`、PresentFenceTimestampTests、PhysicalPresentSemanticsTests、SysinfoSyscallTests、ProcFsTests、EvdevReadReturnsNativeInputEventRecords：**55/55 PASS**，含上述新时间域测试。
- Browser 正式 shared publish 77 s，审计 **37/37 PASS**，未改构建 flags。

#### Browser 真实时钟与 200 s framework 观测

原相同 clock-probe（不重新编写 guest test binary）：

| 指标 | 修前 bfcccbd3 | 修后 7df5ccf0 |
|---|---:|---:|
| MONOTONIC sec/nsec | 1796850356 / 757114880 | **10 / 399589632** |
| REALTIME sec/nsec | 1796850356 / 770000000 | 1796851000 / 97000000 |
| BOOTTIME sec/nsec | 1796850356 / 770035200 | 10 / 414625024 |
| AudioFlinger uint32(sec)×8 | 14,374,802,848，overflow=1 | **80，overflow=0** |

修后 T+10.705 s 原文 `WD CLOCK id=1 rc=0 errno=0 sec=10 nsec=399589632 seed=80 overflow=0`。CLOCK_REALTIME 仍为 epoch；不是所有时钟简单减相同 offset。

同 §7.9 harness、同基础镜像，诊断 overlay 追加独立 service check、watchdog count/文件名，每 10 s 查询 framework state。200.001 s 截止，console error/pageerror=0：

| 项目 | 修前 §7.9 | 修后 |
|---|---|---|
| audioserver SIGABRT（signal 6） | 34/200 s | **0/200 s** |
| media.audio_flinger | 未作为通过项观测 | found T+29.063 s |
| media.audio_policy | not found | **found T+92.921 s** |
| activity | 未作为通过项观测 | found T+94.034 s |
| window | 未作为通过项观测 | found T+94.403 s |
| connectivity | 未作为通过项观测 | found T+107.833 s |
| pre-watchdog / full watchdog rename | 120.372/159.166 s | **137.824/190.112 s（新 watchdog）** |
| 首帧 / boot_completed | 无 / 未达 | 无 / 未达 |

修后 signal 9 的两条 audioserver exit 在新 watchdog 出现后（191.074/191.409 s），不是 §7.9 的反复 signal 6。T+184.263 仍检查到 `Service media.audio_policy: found`。`framework/canvas-120s.png`、`framework/canvas.png` 逐像素纯黑，不能宣称 A 通过或 Ethernet CONNECTED。

新文件列表（guest 实际发现，不仅 logcat 推断）：

```text
T+138.404 WD FILE_FOUND /data/system/dropbox/system_server_pre_watchdog@1796851139404.txt.gz
T+191.895 WD FILE_FOUND /data/system/dropbox/system_server_watchdog@1796851191693.txt.gz
```

新 pre-watchdog 原始 gzip 16,338 B / 解压 171,264 B，43 chunks、SHA-256 `f645be3cf92483c62786a349139cff6eaf10b882ffa2b7317bba73a303477399` 一致，完整栈：

```text
Subject: Blocked in handler on main thread (main)
"main" prio=5 tid=1 Native
  at android.os.BinderProxy.transactNative(Native method)
  at android.os.BinderProxy.transact(BinderProxy.java:584)
  at com.android.connectivity.android.net.INetd$Stub$Proxy.bandwidthSetGlobalAlert(INetd.java:2587)
  at com.android.server.net.NetworkStatsService.registerGlobalAlert(NetworkStatsService.java:1284)
  at com.android.server.net.NetworkStatsService.systemReady(NetworkStatsService.java:870)
  at com.android.server.NetworkStatsServiceInitializer.onBootPhase(NetworkStatsServiceInitializer.java:56)
  at com.android.server.SystemServiceManager.startBootPhase(SystemServiceManager.java:294)
  at com.android.server.am.ActivityManagerService.systemReady(ActivityManagerService.java:8180)
```

完整 watchdog 文件在 T+190 s 后出现，deadline 前仅收到 7,680/18,251 B 的 gzip prefix（20 chunks，无 END、SHA 未匹配，**不能标为完整导出**）。保留 `.partial` 文件；zlib 可解压前 38,629 B（eof=False），其 visible Subject 与 main stack 已进入更后一阶段：

```text
Subject: Blocked in handler on main thread (main)
"main" prio=5 tid=1 TimedWaiting
  at jdk.internal.misc.Unsafe.park(Native method)
  - waiting on an unknown object
  at java.util.concurrent.locks.LockSupport.parkNanos(LockSupport.java:234)
  at java.util.concurrent.CompletableFuture$Signaller.block(CompletableFuture.java:1774)
  at java.util.concurrent.CompletableFuture.timedGet(CompletableFuture.java:1844)
  at java.util.concurrent.CompletableFuture.get(CompletableFuture.java:1997)
  at com.android.role.RoleService.maybeGrantDefaultRolesSync(RoleService.java:211)
  at com.android.role.RoleService.onUserStarting(RoleService.java:204)
  at com.android.server.am.ActivityManagerService.systemReady(ActivityManagerService.java:8207)
```

因此不能说 main 永久卡在 netd：两次采样间已经推进。新 watchdog 的根因尚未定位（不能仅凭 TimedWaiting 断言 futex/时钟错误）；本次确实解除 AudioFlinger 时间种子溢出及 audio_policy 缺失，**framework 无新 watchdog、首帧/CONNECTED 门槛仍未达到**。

#### 实际 absolute wait 与 Native 实机回归

另外用同一 Android Browser 镜像加载静态 AArch64 诊断程序（`wait-probe/clock.c`），从 guest clock_gettime 建立 now+50 ms 绝对期限，真实 syscall 完成时以 guest MONOTONIC 差计时（含当时 guest 调度延迟）。T+11.058 s probe 完成：

| 真实 Browser absolute wait | MONOTONIC | REALTIME |
|---|---:|---:|
| clock_nanosleep（rc=0） | 66.295 ms | 63.190 ms |
| timerfd read（rc=8） | 69.779 ms | 54.665 ms |
| futex WAIT_BITSET（rc=-1, errno=110 ETIMEDOUT） | 64.499 ms | 58.150 ms |

既非立即返回也非永久等待；这是实机时延，不是单测断言上限。原 Browser Android 交互 shell Tunnel ping 也复跑 `RESULT PASS peerReplies 3`，B2=0.355 ms、notified 1→2、无环 drop（`tunnel-ping/`）。

Native 实机采用 §7.7 相同 prepared fixture、Native AArch64 JIT publish 约定和同一次编译产生的 CLI，未修改 smoke 判定：

| 运行 | 结果 | 耗时 | 未通过项 |
|---|---:|---:|---|
| native-e2e（publish + run） | 17/19 | 143.78 s | PROBE_DNS / PROBE_HTTP 无匹配日志 |
| native-e2e-repeat（同 CLI） | 18/19 | 120.60 s | PROBE_DNS 无匹配日志；HTTP/HTTPS=204 |
| native-e2e-third（同 CLI） | **19/19 PASS** | 118.46 s | 无 |

三轮均完成 boot/unlock、VALIDATED、两个 WebView 页面检查；第三轮原文：

```text
ok VALIDATED capability ... VALIDATED ...
ok PROBE_DNS ... PROBE_DNS www.google.com 260ms OK 198.18.0.168
ok PROBE_HTTP ... http://connectivitycheck.gstatic.com/generate_204 time=531ms ret=204
ok PROBE_HTTPS ... https://www.google.com/generate_204 time=760ms ret=204
PASS  (118.46s)
```

第三轮实际 example.com / google.com 的两张 WebView 截图已核对。保留前两轮不完整日志结果（§7.7 修前也曾出现 DNS marker 缺失，不据此保证以后每轮都通过）。最终 Native 硬门槛已在相同最终构建上达到。

#### 复现与最终验收状态

```sh
export D=/tmp/podish-clock-fix
export W=/tmp/podish-browser-watchdog
export SRC="$PWD/Podish.Browser/frontend/src"
# 使用 §7.7 环境 export 以及相同正式发布工具链。
python3 Podish.Browser/scripts/shared_toolchain.py --root /private/tmp/podish-formal-cache.0QIfey \
  --jobs 4 publish --out "$D/publish"
dotnet test Fiberish.Tests/Fiberish.Tests.csproj -c Release \
  --filter 'FullyQualifiedName~PrivateEgressNatTests|FullyQualifiedName~NetControlPlaneTests|FullyQualifiedName~ContainerRuntimeServiceDnsTests|FullyQualifiedName~NetstackSocketOptionTests|FullyQualifiedName~TunnelNetstackTests|FullyQualifiedName~BrowserSchedulerIrqTests|FullyQualifiedName~PosixTimerTests|FullyQualifiedName~VirtualFDsTests'
dotnet test Fiberish.Tests/Fiberish.Tests.csproj -c Release --no-build \
  --filter 'FullyQualifiedName~GuestClocks_|FullyQualifiedName~PresentFenceTimestampTests|FullyQualifiedName~PhysicalPresentSemanticsTests|FullyQualifiedName~SysinfoSyscallTests|FullyQualifiedName~ProcFsTests|FullyQualifiedName~EvdevReadReturnsNativeInputEventRecords'
python3 "$W/clock-probe/run.py" --src "$SRC" --revision 7df5ccf0 \
  --wwwroot "$D/publish/wwwroot" --out "$D/clock-after" --timeout 30
python3 "$D/framework-probe/prepare.py"
python3 "$D/framework-probe/run.py" --src "$SRC" --revision 7df5ccf0 \
  --wwwroot "$D/publish/wwwroot" --out "$D/framework" --timeout 200
python3 "$W/extract.py" "$D/framework"
# 已编译的辅助 wait-probe 使用其自身 fixture；脚本及 C 源码均保留。
python3 "$D/wait-probe/run.py" --src "$SRC" --revision 7df5ccf0 \
  --wwwroot "$D/publish/wwwroot" --out "$D/wait-probe/capture" --timeout 30
"$D/run-native.sh"
# 同一 CLI 复跑而非重新编译：
"$D/run-native-repeat.sh"
"$D/run-native-third.sh"
```

复现时需新 out 路径、已存在的 fixture 无需重复 prepare。全部 log、JSON、截图、转储（已验证的 pre 与明确标记 partial 的 full）、probe 源及逐行时间域清单在 `/tmp/podish-clock-fix/`。正式 Browser publish 与 Native CLI 均使用最终时间域代码 `7df5ccf0`。四关状态：单测 PASS、Native 最终实机 PASS、Browser 11 s probe PASS、200 s framework **部分通过但整体 FAIL（新 watchdog）**。不得标记完整 A 已验收。后续应单独定位 netd global alert 长等待及之后 RoleService 默认角色 Future 的完成/超时，不在本次时钟修复中改其它子系统。

### 7.11 超时乘数实验：慢与卡死的区分（2026-12-10）

**结论：§7.10 所见的 NetworkStats/RoleService 初始化等待是慢速执行下的超时级联，不是永久死锁。** 同一个时钟修复后的 Browser publish，仅在诊断镜像层加入 `ro.hw_timeout_multiplier=5`，在 400 s 窗口内观测到 system_server 越过上述初始化、Ethernet CONNECTED、Wayland 首帧 marker、`sys.boot_completed=1`；没有新 pre/full watchdog。该结论针对本次已越过的启动等待，不代表所有 Binder/网络实现均无问题。

#### 属性注入与直接生效证据

复用 `7df5ccf0` 的 `/tmp/podish-clock-fix/publish/wwwroot`、§7.10 同一原始两层镜像、Chrome 158.0.8127.108、`StartAndroidDesktop(image,24,80)`、`imageCache=off&fuseProfile=1`、COOP/COEP 本地服务、1200×900 viewport/960×540 canvas。原 `/system/build.prop` 从 rootfs index 的 DataOffset/Size 读取（4648 B，mode 0600，无该属性）；乘数侧在独立第三层覆盖同一文件内容，仅追加一行 `ro.hw_timeout_multiplier=5`，保留 mode/uid/gid，无原 blob 修改。没有改 init/framework、Rust、时钟域或 Browser 构建。

复用 §7.10 framework-probe，追加相同的独立 `dumpsys connectivity`、role/launcherapps service check、Java property probe、稍后两次 debuggerd -j 诊断。Java probe 是通过 javac/d8 编译的独立 guest 程序，通过 app_process64 反射读真实 `android.os.Build.HW_TIMEOUT_MULTIPLIER`，同时读 `SystemProperties.getInt(...,1)`（不是在 JS 模拟 Build 值）。控制 200 s，乘数正式侧 400 s，串行运行。

```text
# control（未设置，Java 默认 1）
T+11.748 WD GETPROP_MULTIPLIER=
T+41.687 WD JAVA BUILD_HW_TIMEOUT_MULTIPLIER=1
T+41.802 WD JAVA SYSTEM_PROPERTIES_MULTIPLIER=1
# mult5-fixed
T+11.887 WD GETPROP_MULTIPLIER=5
T+42.330 WD JAVA BUILD_HW_TIMEOUT_MULTIPLIER=5
T+42.509 WD JAVA SYSTEM_PROPERTIES_MULTIPLIER=5
```

另从实际镜像提取 `/system/framework/services.jar`，dexdump `Lcom/android/server/Watchdog;`。构造函数原值 `const-wide/32 ... #0000ea60`（60000 ms），写入 `mWatchdogTimeoutMillis`；`run()` 确实有：

```text
247f3a ... iget-wide v2, v13, Lcom/android/server/Watchdog;.mWatchdogTimeoutMillis:J
247f7e ... sget v10, Landroid/os/Build;.HW_TIMEOUT_MULTIPLIER:I
247f82 ... int-to-long v10, v10
247f84 ... mul-long/2addr v10, v2
...
247fa2 ... invoke-virtual {v9, v10, v11}, Lcom/android/server/Watchdog$HandlerChecker;.scheduleCheckLocked:(J)V
```

因此默认 checker 的 timeout 从 60 s 放大至 300 s（custom timeout 走 Optional.orElse 的例外分支；实际检查时长、dump 开销与启动前段不同）。**不是**把从页面启动到首次 watchdog 的全部 T+190 s 直接乘 5 得到必然 T+950 s。正式乘数运行完成启动且到 400 s 没有 watchdog，实际 watchdog 触发时间未测到，不能声称实测 950 s。生效依据为直接 guest getprop、Java Build field 和实际 Watchdog DEX，而不是只凭「未触发」。

首次乘数尝试 T+42.486 已读到 Build=5，在 T+69 s 中止，仅因控制侧稍后取栈中 `pidof system_server` 为空：本模拟器的 `/proc/cmdline` 仍显示 zygote 启动的 app_process64（§7.10 dump 可核对），无法按系统服务改名后的 comm 可靠取 PID。正式 `mult5-fixed` 只修改外部 probe 在晚期取栈点使用 `SystemServerTiming` 日志 PID 的 fallback，早期启动/查询其余流程未改。保留原 control 与短尝试日志；正式窗口从新 guest 开始计 400 s，不混算前次时间。

#### 对照时间线

| 事件（页面启动后秒） | 本次 control（Build=1） | mult5-fixed（Build=5） |
|---|---:|---:|
| 观测截止 | 200.001 | 400.002 |
| netd running | 11.178 | 11.293 |
| audio_flinger found | 31.077 | 31.417 |
| audio_policy found | 100.115 | 111.876 |
| activity found | 100.894 | 113.326 |
| window found | 115.218 | 114.271 |
| connectivity found | 129.602 | 128.752 |
| role found | 102.115 | 115.401 |
| launcherapps found | 130.920 | 144.859 |
| pre-watchdog rename | **181.021** | 无 |
| full watchdog 文件 | 截止未出现（§7.10 原 190.112） | **无** |
| Active default network | none | **100，199.049** |
| Ethernet CONNECTED marker | 无 | **201.704** |
| Wayland first shm frame marker | 无 | **217.639，960×540** |
| sys.boot_completed=1（首次采样） | 无 | **258.054** |
| 末次 watchdog count | 1（198.494） | **0（397.014）** |
| console error/pageerror | 0 | 0 |

增加诊断后 control 的首次 pre-watchdog 在 181.021 s（§7.10 旧探针为 137.824 s）；没有把两种探针的时间差解释成乘数效果。控制侧 T+182.207 s 找到 `system_server_pre_watchdog@1796852065142.txt.gz`，18,063 B、24 chunks、SHA-256 `5b032afd38217ff304af73aac93a8c9f37fc339c8bfd293817ae99b1de111c85` 校验成功，T+196.044 完整取回。其主线程为 `TimedWaiting`，实际栈：

```text
Subject: Blocked in handler on main thread (main)
  at java.util.concurrent.CompletableFuture.timedGet(CompletableFuture.java:1844)
  at java.util.concurrent.CompletableFuture.get(CompletableFuture.java:1997)
  at com.android.role.RoleService.maybeGrantDefaultRolesSync(RoleService.java:211)
  at com.android.role.RoleService.onUserStarting(RoleService.java:204)
  at com.android.server.am.ActivityManagerService.systemReady(ActivityManagerService.java:8207)
```

乘数侧 T+199.704 s 真实 ConnectivityService dump（重点原文）：

```text
NetworkAgentInfo{network{100} ... ni{Ethernet CONNECTED extra: 02:42:0a:58:00:02} ...
InterfaceName: eth0 LinkAddresses: [ 10.88.0.2/24 ] DnsAddresses: [ /8.8.8.8 ] ...
Routes: [ 10.88.0.0/24 -> 0.0.0.0 eth0 mtu 0,0.0.0.0/0 -> 10.88.0.1 eth0 mtu 0 ] ...
Transports: ETHERNET Capabilities: NOT_METERED&INTERNET&NOT_RESTRICTED&TRUSTED&NOT_VPN&NOT_ROAMING&FOREGROUND&NOT_CONGESTED&NOT_SUSPENDED&NOT_VCN_MANAGED ...
```

T+201.704 `WD ETHERNET_CONNECTED`，后续累计 11 次、末次 392.024 s。这里是 CONNECTED，未声称 VALIDATED（Capabilities 无该字段）。T+217.639 首帧日志 `[podish/android] first Wayland shm frame 960x540`，原截图仍为纯黑；T+360 s canvas 已非黑（均匀 RGB 218,217,228），最终 T+400 s canvas 实际可见 Android 时间/状态栏，主体黑色，无 Launcher 内容证明。与单纯首帧 marker 区分，不宣称完整 Launcher/UI 正常。

启动完成采样：

```text
T+245.225 WD FRAMEWORK_STATE boot= netd=running audio=running zygote=running
T+258.054 WD FRAMEWORK_STATE boot=1 netd=running audio=running zygote=running
...
T+396.595 WD FRAMEWORK_STATE boot=1 netd=running audio=running zygote=running
T+397.014 WD WATCHDOG_COUNT 0
```

`sys.boot_completed=1` 在 (245.225,258.054] s 内首次观测到，之后一直为 1。32 次 watchdog 文件采样全部 0；console 中 `system_server_*watchdog` rename / FILE_FOUND 也为 0，audioserver SIGABRT=0。故实际证明本 fixture 在该参数下约 4 分钟半能够完成 framework boot，无需再等到 950 s 才判断。

#### Independent debuggerd 栈：证明确实推进而非仅延迟 watchdog

正式侧两次 `debuggerd -j` 均 rc=0，PID=462 不变。gzip 通过 guest SHA-256/字节数/分片校验，因 1024 字符写入会被 kmsg 分成连续两条，host extractor 拼接相邻纯 base64 continuation 后验证，不把不完整输出称为通过。

| 栈 | 采样开始/返回（s） | 文件 | gzip / 解压 B | 导出完成 |
|---|---|---|---|---|
| a | 186.488 / 190.894 | wd-stack-a.txt.gz | 13,372 / 117,017 | 206.258 |
| b | 317.347 / 325.009 | wd-stack-b.txt.gz | 14,173 / 133,477 | 347.320 |

第一次 main stack 原文（此时正在正常 Looper 中处理广播，而非等待 RoleService）：

```text
"main" prio=5 tid=1 Native
  | sysTid=462 ...
  | state=S ... utm=3326 ...
  at android.media.AudioSystem.setVolumeIndexForAttributes(Native method)
  at com.android.server.audio.AudioService$VolumeGroupState.setVolumeIndexInt(AudioService.java:7711)
  at com.android.server.audio.AudioService$VolumeGroupState.applyAllVolumes(AudioService.java:7779)
  - locked <0x0b6a6c87> (a java.lang.Class<com.android.server.audio.AudioService$VolumeStreamState>)
  at com.android.server.audio.AudioService.readVolumeGroupsSettings(AudioService.java:7455)
  at com.android.server.audio.AudioService.readAudioSettings(AudioService.java:5952)
  at com.android.server.audio.AudioService$AudioServiceBroadcastReceiver.onReceive(AudioService.java:9268)
  ...
  at android.os.Handler.dispatchMessage(Handler.java:99)
  at android.os.Looper.loopOnce(Looper.java:201)
  at android.os.Looper.loop(Looper.java:288)
  at com.android.server.SystemServer.run(SystemServer.java:962)
```

第二次（`STACK_START tag=b pid=462 boot=1`）：

```text
"main" prio=5 tid=1 Native
  | sysTid=462 ...
  | state=S ... utm=5216 ...
  native: #04 pc 00000000001a9094 MMAP2 (Java_android_os_MessageQueue_nativePollOnce__JI+116)
  at android.os.MessageQueue.nativePollOnce(Native method)
  at android.os.MessageQueue.next(MessageQueue.java:335)
  at android.os.Looper.loopOnce(Looper.java:161)
  at android.os.Looper.loop(Looper.java:288)
  at com.android.server.SystemServer.run(SystemServer.java:962)
```

即同一 system_server 的主线程已从 systemReady 初始化跨到正常事件循环/idle polling，CPU accounting 继续变化，且 CONNECTED 和 boot_completed 已取得。这区分「延长 watchdog 但仍死锁」和「真正继续运行」；没有理由将 §7.10 的临时 bandwidthSetGlobalAlert/RoleService 等待认定成永久 Binder/netd 死锁。本次不进行 Binder delivery 或 netd 内部二分。独立日志仍保留后期 `NetworkStats: Fail to set UidCounterSet: Null bpf map` 等观测，不据此推断其它子系统已全部正常。

#### 复现与证据

```sh
export D=/tmp/podish-timeout-multiplier
export C=/tmp/podish-clock-fix/publish/wwwroot
export SRC="$PWD/Podish.Browser/frontend/src"
# prepare.py 构建 control/初版 multiplier fixture；Java jar 已保留。
python3 "$D/prepare.py"
python3 "$D/control/run.py" --src "$SRC" --revision 7df5ccf0 \
  --wwwroot "$C" --out "$D/control/capture" --timeout 200
# 修改晚期 PID 探针后使用最终 fixture：
python3 "$D/prepare-fixed.py"
python3 "$D/mult5-fixed/run.py" --src "$SRC" --revision 7df5ccf0 \
  --wwwroot "$C" --out "$D/mult5-fixed/capture" --timeout 400
python3 "$D/extract.py" "$D/control/capture"
python3 "$D/extract.py" "$D/mult5-fixed/capture"
```

复现需新目录，已有 fixture 不重复 prepare（最终脚本依赖 java/probe.jar、probe-original.sh、probe.rc 已保存）。`comparison.json`、`fixture-hashes.json`、`fixed-fixture-hashes.json`、`java/services-classes.dex.watchdog.txt`、`control/capture/`（原始 pre-watchdog）、`mult5-fixed/capture/`（完整两份栈、两份 logcat gzip、控制台、marker、帧与最终截图、config/result/export-summary JSON）均在 `/tmp/podish-timeout-multiplier/`。本次只提交文档。400 秒内已获得明确 framework boot marker，无需继续等才能区分慢与死锁；Launcher 主体渲染、交互及完整 UI 验收仍为独立缺口。

### 7.12 正式化 Browser guest 超时乘数（2026-12-10）

**产品注入点与作用域。** `8c10dd31` 将 §7.11 的实验属性变成可选 V1 device preference：`browserHwTimeoutMultiplier`（整数 1–10，省略为 5）。Browser 的 `StartAndroidDevice`、持久化设备及旧 `StartAndroidDesktop` 等 Android 入口都汇聚到 `BrowserExports.StartStoredImage`，只在 Android 的 `device` 非空时将值传入 `BrowserLayerRootfs.CreateRootFileSystemFactory`。它在合并 OCI layer index、挂载 layerfs 和运行 guest `/init` **之前**由 `AndroidBrowserBootProperties.ApplyTimeoutMultiplier` 读取已有 `/system/build.prop`、去除同名赋值、追加所选值。仅替换本次 session 的 index entry 的内联数据、字节数和 backing reference；保留路径、类型、mode、uid/gid 和时间戳。临时 tmpfs overlay 与持久化只读 root 两条路径均使用同一 lower index；原始 image.json、layer index、blob、OPFS /data 均不改，无新增 guest 挂载或文件。读取失败/文件缺失或非普通文件时明确报错，不静默启动。

方案选择：

- 镜像构建期写入：§7.11 的独立覆盖层已实测有效，但作为产品配置会要求额外 Browser 专用镜像/tag 或层，并使每次调整都重新准备镜像；不选择。
- 启动时独立只读 bind mount：可覆盖同一路径，但引入额外挂载和 inode/属性语义；原有 layerfs index 已能提供相同路径及 metadata，故不新增 mount。LayerIndex 原本不表示 SELinux xattr，本次不创建新的标记/权限策略；保留现有文件信息，并以下文真实 init 属性读取验证。
- `androidboot.hw_timeout_multiplier`：其 `ro.boot.*` 映射不是 `Build.HW_TIMEOUT_MULTIPLIER` 读取的 `ro.hw_timeout_multiplier`。不走 boot args，也不在 init 后修改只读 `ro.*` 属性。
- 最终选择 **Browser session 的合并 index 内联覆盖**，沿用 §7.11 已验过的 `/system/build.prop` 属性来源。实测 fixture 的 base `/system/build.prop` 4648 B，0600、uid/gid 0；另 7 个 partition build.prop 和上层均不含目标属性（见 `fixture-property-inventory.json`）。若未来引入在其他 init 属性源声明同名键的自定义镜像，需要重新验证其加载优先级；本次没有对任意 Android 版本/镜像承诺。

Native 的 `NativeSoftwareRunArguments` 不消费此字段，Native rootfs 路径不执行上述 helper，Browser 非 Android shell 同样不传该参数。旧 profile 不需迁移；React、managed parser 都验证取值，Swift 生成契约同步更新。回退：设备界面 **Advanced preferences → Framework timeout multiplier → 1× (unscaled)**，Save 后重启，或 V1 profile JSON 添加 `"browserHwTimeoutMultiplier":1`；移除该字段恢复默认 5。该值不是时钟倍率，不改变 MONOTONIC/REALTIME 或 socket/tunnel 行为。

**值为何选 5：** §7.11 的 Android 13 Watchdog DEX 证实默认 60 s checker timeout 乘此值（5→300 s），不是整个 boot wall time 的倍数。1 已实测在初始化中触发 watchdog；5 是已验证可完成启动的最小**实测通过值**，而非证明 2–4 都不行。3（180 s）未测，不能据此承诺足够；10（600 s）没有通过本场景所需的证据，还会更长地掩盖真正死锁/延迟超时判定。保留 1–10 的显式覆盖能力，默认不再继续放大。

**Browser 实测。** 重新发布产品代码 `8c10dd31`（同 §7.10 shared toolchain，63 s，shared-memory audit 37/37）。初次发布因 SDK StaticWebAssets 残留旧 Vite `AndroidDevices-BVl93FM4.js` 路径失败；移走 ignored obj 中的 staticwebassets/cache 后以相同参数重发成功。Chrome 158.0.8127.108，COOP/COEP，本地服务；`imageCache=off&fuseProfile=1`，1200×900 viewport、960×540 canvas。复用 §7.11 **control** fixture（image.json SHA256 `344551b2982f98fb81017951f9aadcd28407661ce171973bb99101b3c2ae9499`），原两层镜像 + 独立只读诊断层（仅 probe.sh/probe.rc/Java jar 及 root，**无 build.prop**）。调用实际 UI 同款的 `StartAndroidDevice(imageUrl, profileJson,24,80)`，profile 不带 multiplier 字段；不使用属性测试 overlay，不改镜像 blob。

| 产品默认值（400.002 s 观测） | 首次实测时间 | 原始 marker |
|---|---:|---|
| guest netd | 11.366 s | `WD NETD=running` |
| getprop | 11.999 s | `WD GETPROP_MULTIPLIER=5` |
| Java Build field | 42.201 s | `WD JAVA BUILD_HW_TIMEOUT_MULTIPLIER=5` |
| Java SystemProperties | 42.369 s | `WD JAVA SYSTEM_PROPERTIES_MULTIPLIER=5` |
| Ethernet | 202.035 s / 203.042 s | `ni{Ethernet CONNECTED ...}` / `WD ETHERNET_CONNECTED` |
| 首帧 | 207.144 s | `[podish/android] first Wayland shm frame 960x540`、`ATTRIB_FIRST_FRAME {"width":960,"height":540}` |
| framework boot | 232.114 s | `WD FRAMEWORK_STATE boot=1 netd=running audio=running zygote=running` |
| watchdog | 32 次计数均为 0，末次 390.712 s | `WD WATCHDOG_COUNT 0`；无 `WATCHDOG_FILE` |

Ethernet agent 的 `LinkAddresses: [ 10.88.0.2/24 ]`、`0.0.0.0/0 -> 10.88.0.1 eth0` 均在 dump 中，11 次 CONNECTED marker、末次 392.420 s；未宣称 VALIDATED。首帧截图仍黑，最终 `canvas.png` 可见 Android 状态栏、壁纸与 Google 搜索条，尚未单独验证 Launcher 手势/应用交互。400.002 s 结束时 worker 未退出、无 pageerror / console error。

**回退实测。** 同一 publish/fixture 新 session、profile 显式 `browserHwTimeoutMultiplier=1`，55.003 s 短探针：T+11.732 `WD GETPROP_MULTIPLIER=1`，T+41.476 `WD JAVA BUILD_HW_TIMEOUT_MULTIPLIER=1`，T+41.594 `WD JAVA SYSTEM_PROPERTIES_MULTIPLIER=1`。无 console error。只验证配置开关，不重复 §7.11 的不放大完整 boot 对照。

**Native 与单测。** 历史 Native 实机夹具的 `init.rc` 有诊断专用 `setprop ro.hw_timeout_multiplier 4`（`android/prepare-stage2-native-fixture.py`），不能拿它验证 Native 产品默认值。此次 APFS clone 原 fixture 到 `native-fixture`，只删除该一行，新增 boot_completed 后读 getprop 到 `/podish-desktop/native-timeout-multiplier.txt` 的 oneshot probe；原 fixture/原 blob/仓库中的 Native fixture preparer 均不改。三次真实 Native 启动的输出文件均为字节 `0a 50 52 4f 42 45 5f 43 4f 4d 50 4c 45 54 45 0a`，即 getprop 空行后 `PROBE_COMPLETE`，属性未设置（Android Build fallback 1）。

| Native e2e（同无额外乘数 fixture） | 结果 | 耗时 | 失败项 |
|---|---:|---:|---|
| native-e2e（publish） | 18/19 | 137.59 s | `PROBE_DNS no matching probe` |
| native-e2e-repeat（同 CLI） | 18/19 | 121.51 s | `PROBE_HTTPS no matching probe` |
| native-e2e-third（同 CLI） | **19/19 PASS** | 121.45 s | 无 |

前两轮均已 VALIDATED，属于 §7.10 同类 probe 日志缺失，保留失败记录，不声称每次无波动；没有改断言、网络实现或源镜像。第三轮原文：

```text
ok    VALIDATED capability  id=100, Capabilities: ...&VALIDATED&...
ok    eth0 address  10.88.0.2/24
ok    PROBE_DNS  ... PROBE_DNS connectivitycheck.gstatic.com 462ms OK 198.18.2.177
ok    PROBE_HTTP  ... PROBE_HTTP http://connectivitycheck.gstatic.com/generate_204 time=599ms ret=204
ok    PROBE_HTTPS  ... PROBE_HTTPS https://www.google.com/generate_204 time=794ms ret=204
PASS  (121.45s)
```

人工核对 third 的 `browser-1.png` 和 `browser-2.png` 均为真实渲染的目标站点。原 8 类 .NET 定向过滤集 **119/119**；增加 AndroidDeviceConfigTests、AndroidBrowserBootPropertiesTests 后 **152/152**（含配置缺省/回退/非法值、Native args 不变、index 隔离和原 metadata 保留）；前端 config test **8/8**；生成 Swift contract 的 `--check` 通过。

复现命令（使用 §7.10 环境以及 §7.11 留存的 fixture/Java probe；每次 run 使用新的 out 目录）：

```sh
D=/tmp/podish-browser-timeout-product
python3 Podish.Browser/scripts/shared_toolchain.py \
  --root /private/tmp/podish-formal-cache.0QIfey --jobs 4 publish --out "$D/publish"
python3 "$D/harness/run.py" --src "$PWD/Podish.Browser/frontend/src" \
  --revision 8c10dd31 --wwwroot "$D/publish/wwwroot" --out "$D/browser-default" --timeout 400
python3 "$D/harness/run.py" --src "$PWD/Podish.Browser/frontend/src" \
  --revision 8c10dd31 --wwwroot "$D/publish/wwwroot" --out "$D/browser-unscaled" --timeout 55 --multiplier 1
# Native fixture clone、init.rc diff 与精确 runner 参数均保存在 D；
# 后两次复用同一个已发布的 CLI，不修改 fixture/测试断言。
sh "$D/run-native.sh"
sh "$D/run-native-repeat.sh"
sh "$D/run-native-third.sh"
F='FullyQualifiedName~PrivateEgressNatTests|FullyQualifiedName~NetControlPlaneTests|FullyQualifiedName~ContainerRuntimeServiceDnsTests|FullyQualifiedName~NetstackSocketOptionTests|FullyQualifiedName~TunnelNetstackTests|FullyQualifiedName~BrowserSchedulerIrqTests|FullyQualifiedName~PosixTimerTests|FullyQualifiedName~VirtualFDsTests'
dotnet test Fiberish.Tests/Fiberish.Tests.csproj -c Release --filter "$F|FullyQualifiedName~AndroidDeviceConfigTests|FullyQualifiedName~AndroidBrowserBootPropertiesTests"
dotnet test Fiberish.Tests/Fiberish.Tests.csproj -c Release --no-build --filter "$F"
node --test Podish.Browser/frontend/test/android-device-config.test.js
python3 scripts/android/generate-device-contract-swift.py --check
```

证据根目录 `/tmp/podish-browser-timeout-product/`：`fixture-property-inventory.json`、`harness/run.py`、`publish.log` / `publish-stale.log`、`browser-default/` 与 `browser-unscaled/` 的 config/result JSON、console/markers、帧/最终截图、`native-fixture.diff`、三次 Native 的 summary/guest 日志、getprop 与截图、`unit.log` / `unit-baseline.log` / `frontend.log`。本步仅增 Browser boot policy，不改 Rust、时间域或 Tunnel 数据面。

## 8. P1 DERP-over-WebSocket 传输层（2026-12-10）

### 8.1 协议核对与本步边界

按 Tailscale 官方 [DERP wire format](https://github.com/tailscale/tailscale/blob/main/derp/derp.go) 与 [客户端读取 ServerInfo](https://github.com/tailscale/tailscale/blob/main/derp/derp_client.go) 实现：header = 1 B type + **4 B 大端** payload length（不含 header），不是小端。0x01 是 ServerKey（8 B magic + 32 B public key + 可选扩展），0x02 ClientInfo（public key、nonce、加密 body），0x03 才是 ServerInfo（nonce + encrypted body），不是 plaintext JSON。真实 server 的顺序是 ServerKey → 加密 ClientInfo → 加密 ServerInfo，随后进入 steady state Ping/Pong。**本步不引入加密/登录，因此公网验收只到 ServerKey，不声称真实 server 的 ServerInfo JSON 或 Ping/Pong 成功。** WebSocket/TLS 握手不等于 DERP login。RTT 后续验收需要已授权的有效 DERP session，而非将 mock 当作真实中继。

`Fiberish.Netstack/src/derp.rs`：独立 sans-I/O codec，不改 smoltcp namespace/tunnel。支持 ServerKey、ClientInfo、ServerInfo（后两者 opaque）、SendPacket、RecvPacket（v2 源 key）、KeepAlive、Ping、Pong；32 B public key、packet payload ≤64 KiB、全局 frame payload ≤1 MiB、Ping/Pong 严格 8 B、KeepAlive 0 B。对未知 type，完整长度内跳过，不解释 payload；超长/错误长度/magic 返回错误。在半 header 或半 body 时返回 0、不消费，调用方保留前缀再追加。C ABI：

```c
int32_t fiber_derp_frame_decode(const uint8_t *input, size_t len, uint8_t *kind);
int32_t fiber_derp_frame_encode(uint8_t kind, const uint8_t *payload, size_t len,
                                uint8_t *output, size_t capacity);
```

decode 返回完整 frame 已消耗字节数，0=不完整，负值=错误；完整 unknown 的 kind=0，调用方跳过。encode 返回写入字节数/负值。单测覆盖所有已知帧 round-trip、每一个截断前缀、超长、非法 magic/长度、unknown 后跟已知帧同步。Rust **12/12**（含原 9 条）。

### 8.2 独立 SAB 与显式 transport probe

`derp-sab.mjs` 复用 `sab-ring.mjs` 的 raw byte stream，独立双向 SPSC 各 2 MiB，16 B header 为 read/write/rejected/reserved（4 个 Int32）；字节流不添加 slot/packet padding，JS 不解释 DERP 帧。独立 8 B control 为 status/closeCode；新的 IRQ bit10 host→worker（状态、ingress、egress space），bit11 worker→host（egress）。既有 tunnel bit8/9、ABI/guest scheduler 不改变。

显式 `worker.runDerpProbe(url, simulation, timeoutMs)` 仅无 guest/run loop 时允许启动，每次创建新的 SAB；托管 `RunDerpTransportProbe` 通过 JS import 请求主线程建 WebSocket（`derp` 子协议、binaryType=arraybuffer）。主线程事件回调写 ingress、signal/notify，worker 通过已存的同步 wait/Atomics.wait 阻塞，Rust C ABI 解析合并后的字节；worker 编码的帧经 egress SAB、IRQ bit11 驱动 page 的异步 drain（Atomics.waitAsync/已有 fallback）。主线程不阻塞，不引入 Asyncify、轮询线程或 guest network policy 改动；探针结束关闭 socket、等待 drain 退出后释放 sidecar。默认产品启动不分配/连接该通道。真服务器探针只接受到 ServerKey，模拟模式 URL 限 loopback。

Backpressure：原始队列全量写或拒绝（不部分发布），环满 rejected++。WS 无标准接收 backpressure，所以 ingress 拒绝即 fail status=5、关闭连接，杜绝流丢字节后继续解析。发送环拒绝也立即报错；WebSocket bufferedAmount 加本次数据超过 2 MiB 则 fail/close（不是隐性丢包，也非长期连接可靠背压策略）。可观测 status/close code/error/rxBytes/txBytes/ingressRejected/egressRejected/wsBufferedPeak。JS 单测 **3/3**，验证环绕、分段、满环拒写与独立 IRQ。

### 8.3 Chrome 实测：公网 ServerKey 与 loopback 模拟 Ping/Pong

用 §7.12 相同 shared CoreCLR toolchain 发布，成功轮 62 s，`audit_shared_browser.py` **37/37** shared memories。首次 publish 遇到 stale StaticWebAssets 指旧资产 `AndroidDevices-DhPtKrRZ.js`，清理 ignored obj manifests 后重发通过。Chrome 158.0.8127.108，COOP/COEP 下真实 WebSocket。测试脚本 `tests/browser/derp-transport.py`（Python websockets 17.0.1 + Playwright）依赖本地模拟 server，不仿称真实 derper。

公网 `wss://derp1.tailscale.com/derp` 可达（两次都通过），子协议 `derp`，接收 **45 B**，发送 0 B，真实 Rust decode 验证 header/magic，最终轮原文：

```text
PASS DERP server-key (no login) key=69DCB9035AA4A1ED1D17322BDF383496FBAFF5746815C41040C27E4D4B817171 elapsedMs=836.000
```

初次同类探针 959.240 ms；这两个数字是从请求连接至收到完整 ServerKey 的耗时，**不是 Ping/Pong RTT**。由于不实现登录，无真实 ServerInfo 原文可提供。

模拟 server 的 synthetic JSON 仅为测试 fixture：`{"version":2,"name":"loopback-mock"}`；前置 40 B dummy nonce/tag，**不是实际密文或真实 ServerInfo 解密结果**。Rust 仅处理为 opaque payload。ServerKey/ServerInfo/Pong 分别拆成多个 WS 消息，混入未知帧和 keepalive，既测试客户端 Ping，也测试收到服务端 Ping 回 Pong。最终轮：

| 场景 | 真实 Chrome 结果 |
|---|---|
| 模拟 Ping/Pong | `PASS DERP simulated ping-pong rttMs=8.305` |
| 断线后同 worker 重连 | `PASS DERP simulated ping-pong rttMs=8.105` |
| 每轮 | unknown=1 keepalive=1，tx=26 B，rx=169 B，rejected=0/0，WS buffered peak=13 B |
| server 主动关闭 | `FAIL DERP transport status=2 close=1008`，`diagnostic server close` |
| 子协议不接受 | status=3 close=1006，Chrome: `Sent non-empty 'Sec-WebSocket-Protocol' header but no response was received` |
| HTTP 拒绝 | status=3 close=1006，Chrome: `Unexpected response code: 403` |
| ingress 2 MiB+1 | status=5，`DERP ingress ring full; stream aborted`，ingressRejected=1 |
| 非法 Ping length=7 | `FAIL DERP malformed frame rc=-5` |

本地 Ping/Pong RTT 含 mock 的拆帧延迟及额外 server-initiated Ping 回合，不代表公网延迟。首轮小失败样本使用已 bind 未 listen 的端口，得到 `FAIL DERP timeout elapsedMs=5010.210 partialBytes=0`，未触发预期 error 状态；保留日志，最终轮改为确定性 HTTP 403 的握手拒绝测试，未改产品逻辑或放宽断言。最终 Playwright 全部断言 PASS，pageerror=0；console 中两条 error 是刻意测试的 WS 握手失败。

### 8.4 回归与后续接口

- Rust 12/12；DERP raw SAB unit 3/3；§7.12 同 .NET 过滤集 152/152。
- 同一最终 publish 的 `netstack-tunnel-sab.py`：`Playwright assertion PASS (A/B, pressure, stop, no console errors)`；A reflected RTT 0.805 ms，B worker wait 26.445 ms、response 0.150 ms，100 包平均 0.027 ms；`PASS tunnel-pump rx=135 tx=134 seedReply=1 rxBackpressure=0 txBackpressure=4 pending=0`。
- Native 使用 §7.12 相同未放大 fixture 与新 CLI，首次 18/19（`PROBE_HTTP no matching probe`，已 VALIDATED），同 CLI 复跑 **19/19 PASS (121.54s)**，未改变断言。DNS 341/408 ms OK，HTTP 621 ms ret=204，HTTPS 963 ms ret=204，VALIDATED；两张 WebView 截图人工核对实际页面渲染。
- 下一步接口边界：独立、经授权的 DERP session handshake/state；对已经验证的 session 提供 opaque packet send/receive 与断线事件；再由单独 WireGuard 模块处理 peer 密钥及加密包。现在没有登录、WireGuard/noise、control plane、guest 路由变更或 relay packet 转发实现。

复现（§7.12 同工具链/环境；每次产物使用新目录）：

```sh
D=/tmp/podish-derp-transport
CHROME='/Applications/Google Chrome.app/Contents/MacOS/Google Chrome'
cargo +stable test --locked --manifest-path Fiberish.Netstack/Cargo.toml
node --test Podish.Browser/frontend/test/derp-sab.test.mjs
python3 Podish.Browser/scripts/shared_toolchain.py --root /private/tmp/podish-formal-cache.0QIfey --jobs 4 publish --out "$D/publish"
python3 tests/browser/derp-transport.py "$D/publish/wwwroot" --chromium "$CHROME" --out "$D/chrome-final"
python3 tests/browser/netstack-tunnel-sab.py "$D/publish/wwwroot" --chromium "$CHROME" --out "$D/tunnel"
F='FullyQualifiedName~PrivateEgressNatTests|FullyQualifiedName~NetControlPlaneTests|FullyQualifiedName~ContainerRuntimeServiceDnsTests|FullyQualifiedName~NetstackSocketOptionTests|FullyQualifiedName~TunnelNetstackTests|FullyQualifiedName~BrowserSchedulerIrqTests|FullyQualifiedName~PosixTimerTests|FullyQualifiedName~VirtualFDsTests|FullyQualifiedName~AndroidDeviceConfigTests|FullyQualifiedName~AndroidBrowserBootPropertiesTests'
dotnet test Fiberish.Tests/Fiberish.Tests.csproj -c Release --filter "$F"
sh "$D/run-native.sh"
sh "$D/run-native-repeat.sh"
```

证据：`/tmp/podish-derp-transport/` 内的 Rust/.NET/SAB unit 日志、publish/audit、`chrome/` 首次失败样本、`chrome-final/` 完整 console/result JSON/screenshot、`tunnel/`、两轮 Native e2e summary/console/screenshots。真实服务器 Ping/Pong 与 ServerInfo 解密留作后续有认证的 session 验收，不把公网 ServerKey 或本地模拟等同于完成该项。

### 8.5 真实 DERP session：NaCl box、ServerInfo 与 KeepAlive（2026-12-10）

**已完成公网 session，不再是 §8.3 的 ServerKey-only / mock 成功。** 本步只握手、认证 ServerInfo、Ping/Pong，不做 Tailscale 控制面注册/登录，不发送 relay packet，不改变 guest/Tunnel 路径。探针仍是显式 API。

**官方源码依据**（固定 upstream revision `fbe5a0312bceb87930aea69953fd1ba3982b3890`；源码副本与 revision 在证据目录 `upstream/`，行号按该版本）：

| 文件 / 函数 / 行 | 关键片段或行为 |
|---|---|
| [derp/derp_client.go](https://github.com/tailscale/tailscale/blob/fbe5a0312bceb87930aea69953fd1ba3982b3890/derp/derp_client.go#L151-L175) `newClient`, 151–175 | 先接收 ServerKey（或已知 key），发送 ClientInfo 后即返回 client；没有等待 ServerInfo 的额外 RTT。 |
| 同文件 `sendClientKey`, 255–271 | `c.privateKey.SealTo(c.serverKey, msg)`；JSON 序列化后拼 32 B client public key，再拼密封 body，最后 frame header。 |
| 同文件 `parseServerInfo`, 197–214 | `c.privateKey.OpenFrom(c.serverKey, b)`；认证失败返回错误，成功后 JSON 反序列化。 |
| [types/key/node.go](https://github.com/tailscale/tailscale/blob/fbe5a0312bceb87930aea69953fd1ba3982b3890/types/key/node.go#L54-L63) `NewNode`, 55–62；[`SealTo` / `OpenFrom`, 136–156](https://github.com/tailscale/tailscale/blob/fbe5a0312bceb87930aea69953fd1ba3982b3890/types/key/node.go#L136-L156) | 随机 32 B node key、Curve25519 clamping；`box.Seal(nonce[:], cleartext, &nonce, &p.k, &k.k)`，24 B 随机 nonce 前置；反向切取 nonce 后 NaCl Open。 |
| [derp/derpserver/derpserver.go](https://github.com/tailscale/tailscale/blob/fbe5a0312bceb87930aea69953fd1ba3982b3890/derp/derpserver/derpserver.go#L1234-L1255) `accept`, 1234–1255；1300–1305 | ServerKey → 接收 ClientInfo → 按服务端配置验证准入；成功才注册和发 ServerInfo。 |
| 同文件 [`recvClientKey` / `sendServerInfo`, 2022–2074](https://github.com/tailscale/tailscale/blob/fbe5a0312bceb87930aea69953fd1ba3982b3890/derp/derpserver/derpserver.go#L2022-L2074) | `s.privateKey.OpenFrom(clientKey, msgbox)`；返回 `s.privateKey.SealTo(clientKey, msg)`，ServerInfo 只有密封 body、没有重复 key 或内部长度前缀。 |
| [derp/derp.go](https://github.com/tailscale/tailscale/blob/fbe5a0312bceb87930aea69953fd1ba3982b3890/derp/derp.go#L306-L313), ServerInfo 308–313 | version 与两个可选 token bucket 字段，**没有必然存在的 name**。 |
| derp_client.go，Recv switch 644–768；`NotePreferred`, 408–430 | 接收 ServerInfo、KeepAlive、PeerGone/Present、RecvPacket、Ping/Pong、Health、Restarting；未知默认跳过。NotePreferred 是 client→server 的偏好统计，不是需处理的服务端握手。 |
| derpserver.go，`handleFramePing`, 1444–1464；`keepAliveInterval`, 2755–2756；`sendKeepAlive`, 2871–2872 | Ping 回显 8 B；KeepAlive 是 0 B，默认约 60 s 加 jitter。 |

Wire 确认：header 1 B type + BE u32 body length；ClientInfo body = 32 B client pub + 24 B nonce + 16 B MAC + ciphertext；ServerInfo body = 24 B nonce + 16 B MAC + ciphertext。双方由各自 private 和对端 public 得到 NaCl box 密钥，XSalsa20-Poly1305；不是 libsodium 匿名 sealed box，也不是 WireGuard/Noise。官方 client 允许一发出 ClientInfo 就写其他数据，但本 probe **更严格**：只有认证出 ServerInfo JSON version=2 后才发 Ping，TLS 正常验证，不绕过 server admission policy。

**依赖及构建：** `crypto_box 0.9.1`（仅 alloc/salsa20），`curve25519-dalek 4.1.3`（已有 transitive，显式检查 low-order 公钥导致全零 X25519 shared secret），`getrandom 0.2.17`（Emscripten target 走 getentropy），`zeroize 1.9.2`。主要 transitive：crypto_secretbox 0.1.1 → salsa20 0.10.2 + poly1305 0.8.0 + cipher 0.4.4/aead 0.5.2；curve25519-dalek → subtle/zeroize；getrandom → libc/cfg-if。无 C crypto、WireGuard、Noise、TLS/HTTP 或 control plane crate。原 Cargo.lock 被忽略，但 Browser 构建使用 `--locked`；此处纳入 lock，确保新依赖的版本和 checksum 可复现。

Rust `Session` 临时在 Rust 内部生成 32 B key、24 B nonce 和每个 Ping 8 B token，不经 JS/managed ABI 传私钥或共享密钥；只输出 public key、状态/长度、已验证的 ServerInfo JSON 和 RTT，不输出 ClientInfo 明文或密文。临时 raw key/shared secret 用 Zeroizing，RustCrypto SecretBox Drop 清除 key，ServerInfo 解封后丢弃 box；诊断会话销毁。不声称整个进程内存都已擦除（crypto_box v0.9.1 SecretKey Drop 只显式清 scalar，非所有内部副本），后续持久身份需要单独的密钥生命周期设计。

沿用 `build_netstack_wasm.py` 原样参数：stable 1.99.1、`RUSTC_BOOTSTRAP=1`、`-Z build-std=std,panic_unwind`、`+atomics,+bulk-memory,+mutable-globals`、`-C llvm-args=-wasm-use-legacy-eh=false`；新增 crate 编译/静态库成功（2.40 s cargo release），完整 Browser publish 成功轮 63 s，audit 37/37。首次仍遇到 stale StaticWebAssets 旧 `AndroidDevices-CSBxAjXz.js`；清掉 ignored manifests 后相同参数重发通过。对比 §8 publish 的 raw wasm：

| 发布产物（同工具链） | 变更前 B | 变更后 B | 增量 B |
|---|---:|---:|---:|
| dotnet.native.*.wasm | 4,848,291 | 4,884,680 | **36,389** |
| 全部 37 个 _framework/*.wasm 合计 | 29,658,427 | 29,754,624 | **96,197** |

前者含 native 代码增量，后者含 managed probe/链接差异，不将所有增量单独归因于 crypto。精确清单见 `wasm-before.json` / `wasm-after.json`。

**状态规则（sans-I/O，独立于既有 DERP SAB ABI）：**

| Rust 状态 | 允许输入与转移 |
|---|---|
| Connecting | 仅完整合法 ServerKey；生成 ClientInfo wire frame → SentClientInfo |
| SentClientInfo | 仅完整 ServerInfo；认证解封 → ReceivedServerInfo，失败终止 |
| ReceivedServerInfo | 托管检查 JSON object/version=2，再调用 ready → Ready；不提前发 Ping |
| Ready | KeepAlive 计数；Ping 回 Pong；唯一 pending Ping token 匹配 Pong；Peer/RecvPacket/未知扩展消费但不转发；Health 计数、Restarting 报错；重复 ServerKey/ServerInfo 或错误方向 ClientInfo/SendPacket 拒绝 |
| Failed | 状态机错误后终止，释放握手 box |

原 streaming codec 保留不完整前缀，完整 frame 才进入 session 状态机。拓展 C ABI 为 opaque create/destroy、receive（事件及长度）、ready、ping，独占 worker；SAB 和 IRQ 无布局变化。连接失败、握手超时、Pong timeout、状态错误、CSPRNG 失败、低阶公钥、MAC 验证、Pong mismatch、Restarting、ring 拒写均有可区分结果。Rust 固定 libsodium（PyNaCl）向量匹配、错误密钥/低阶 key 拒绝、非法状态、半帧、服务端 Ping 回 Pong和 KeepAlive 后 Pong 单测通过，总计 **15/15**。

**真实 Chrome 公网验证**（`tests/browser/derp-session.py`，真实 `wss://derp1.tailscale.com/derp`，90 s deadline）。ServerInfo 解封后原始 JSON：

```json
{"version":2}
```

未观察到 name/限流字段，不补假字段。关键原文：

```text
PASS DERP session state=Ready elapsedMs=61883.675 readyMs=1118.065 keepalive=1 keepaliveAtMs=61629.310 ignored=0 serverPings=0 health=0
rttMs=[225.710,240.520,227.635,248.704] minMs=225.710 avgMs=235.642 maxMs=248.704
serverInfo={"version":2}
```

前三次 Ping 立即测量；第 4 次明确由 KeepAlive 到达触发，且成功回原始 payload，证实流仍同步。总 tx=180 B（128 B ClientInfo + 4×13 B Ping），rx=160 B（45 B ServerKey + 58 B 密封 ServerInfo + 52 B Pong + 5 B KeepAlive），SAB ingress/egress rejected=0/0。真实连接可达且已完成，无需本地 derper 替代。

故障样本为本地错误认证数据（仅此支路 mock）：同 Worker 新 session 收到无效 MAC 的 ServerInfo，6.035 ms 明确返回：

```text
FAIL DERP session frame type=0x03 rc=-15 (ServerInfo authentication failed) state=SentClientInfo
```

未进入 Ready、未发送 Ping；真实 public session 与错误 sample 的 client public key 不同。Playwright：`PASS real DERP session, post-KeepAlive ping, invalid ServerInfo rejected`；pageerror=0。公网握手、ServerInfo 解封、Pong 与 KeepAlive 均非模拟。

**回归：** Rust 15/15；DERP SAB 3/3；原 .NET 过滤集 152/152；Browser 共享内存 37/37；前一节 `derp-transport.py` 所有既有断言 PASS；同一 publish 的 `netstack-tunnel-sab.py` 输出 `Playwright assertion PASS (A/B, pressure, stop, no console errors)`，A RTT 0.950 ms，B JS 主动 wake response 0.170 ms（worker wait 26.260 ms），`PASS tunnel-pump rx=135 tx=134 seedReply=1 rxBackpressure=0 txBackpressure=4 pending=0`。Native 实机同 §7.12 未放大 fixture，**19/19 PASS (142.55s)**，含 VALIDATED、DNS 240 ms OK、HTTP 562 ms ret=204、HTTPS 896 ms ret=204；两张目标站点截图人工核对正常。无 Rust netstack/tunnel 功能改动或 Android guest 路由改动。

下一步接口边界：独立管理经授权的 node identity 生命周期（当前探针密钥不可作为持久身份）；提供已建立 DERP session 的 peer-addressed opaque packet 事件与断线/背压事件；独立 WireGuard 模块保持密钥、加密和 guest packet 边界。本步不转发 payload。

复现（沿用 §7.12 环境，输出目录须为新目录）：

```sh
D=/tmp/podish-derp-session
CHROME='/Applications/Google Chrome.app/Contents/MacOS/Google Chrome'
cargo +stable test --locked --manifest-path Fiberish.Netstack/Cargo.toml
cargo +stable tree --locked --manifest-path Fiberish.Netstack/Cargo.toml --target wasm32-unknown-emscripten -e normal
node --test Podish.Browser/frontend/test/derp-sab.test.mjs
python3 Podish.Browser/scripts/shared_toolchain.py --root /private/tmp/podish-formal-cache.0QIfey --jobs 4 publish --out "$D/publish"
python3 tests/browser/derp-session.py "$D/publish/wwwroot" --chromium "$CHROME" --out "$D/chrome-public"
python3 tests/browser/derp-transport.py "$D/publish/wwwroot" --chromium "$CHROME" --out "$D/transport-regression"
python3 tests/browser/netstack-tunnel-sab.py "$D/publish/wwwroot" --chromium "$CHROME" --out "$D/tunnel"
F='FullyQualifiedName~PrivateEgressNatTests|FullyQualifiedName~NetControlPlaneTests|FullyQualifiedName~ContainerRuntimeServiceDnsTests|FullyQualifiedName~NetstackSocketOptionTests|FullyQualifiedName~TunnelNetstackTests|FullyQualifiedName~BrowserSchedulerIrqTests|FullyQualifiedName~PosixTimerTests|FullyQualifiedName~VirtualFDsTests|FullyQualifiedName~AndroidDeviceConfigTests|FullyQualifiedName~AndroidBrowserBootPropertiesTests'
dotnet test Fiberish.Tests/Fiberish.Tests.csproj -c Release --filter "$F"
sh "$D/run-native.sh"
```

证据：`/tmp/podish-derp-session/`，含 upstream 源码版本/hash、cargo tree / Rust unit、wasm 体积清单、publish/audit、`chrome-public/` 原始 result/summary/console/screenshot、两套 Browser 回归、Native summary/guest/log/screenshot。未记录私钥、共享密钥或实际 ClientInfo 明文。

## 9. WireGuard 引擎选型与 packet-only 边界（2026-12-10）

**选型：固定 BoringTun 0.7.1（带一处 Emscripten 时间源兼容补丁），不自研 WireGuard。** 本步仅住在独立 packet engine / debug 自检中，不接 DERP SendPacket、真实 tailnet、控制面或 Android guest route。wire 兼容性由 BoringTun 实现承担，并以下文独立 Go 实现互操作实测。

### 9.1 选型与构建证据

- BoringTun crate 0.7.1，BSD-3-Clause；crate metadata 指向 upstream `051c9d47dc9c5cb36e461b7d36dcd673820dc98b`（2026-05-01，Prepare 0.7.1），查询时 [GitHub repo](https://github.com/cloudflare/boringtun) archived=false，pushed_at=2026-06-29。上游 README 特别提示 master 正在重构，建议使用 crates.io 发布版；因此固定发布版本、保留 license/lock，不以 master 漂移依赖。维护风险：需要追踪安全更新、上游 Emscripten 支持与本地适配 diff；不声称有稳定发布节奏。
- `boringtun::noise::Tunn` 的 `encapsulate`、`decapsulate`、`update_timers` 无真实 socket/TUN/线程依赖，输出明确 action。默认 features=[]，不启用 device、FFI、JNI。**不是完全无 C 依赖**：Rust 引擎使用 ring 0.17.14 的 C/ASM 后端（WASM 编译 C），也使用 RustCrypto；这与原先“纯 Rust 实现”描述有区别。已验证现有 emcc 能编译、链接。
- `update_timers` 由 owner 显式调用，但内部自己读单调时钟，不能传任意 now_ms；所以 C ABI 采用 `tick(handle,out,cap,out_len)`，不伪造 unused now 参数。测试用 BoringTun 自带 `mock-instant` dev feature 推进时间，正式 wasm 依赖树无 mock-instant。无后台轮询或真实 UDP socket。
- 候选原版独立静态库 spike 经现有 `build_netstack_wasm.py` 参数编译成功（5.06 s）；第一次因 Emscripten 空 frozen cache 缺 `sysroot_install.stamp` 失败，复制正式工具链 cache 后通过。单独 C/Node 链接另缺 frozen cache 的 `libc-mt-debug.a`，不作引擎不兼容结论，改走正式发布。
- 原版完整 Browser 发布/**37/37** 共享内存审计通过（75 s），但真实 Chrome 初始化 Tunn **失败**：

```text
panicked at .../boringtun-0.7.1/src/sleepyinstant/unix.rs:29:41:
called `Result::unwrap()` on an `Err` value: EINVAL
panic in a function that cannot unwind
Aborted()
```

原因是 wasm32-unknown-emscripten 被归入 unix 非 mac/freebsd 的 `CLOCK_BOOTTIME` 路径，而 Emscripten 不支持该 clock ID。本地 vendor 从发布 crate 保留源/许可证，唯一 Rust source diff 是在 `sleepyinstant/unix.rs` 的两条 cfg 中加入 emscripten，使其与 macOS 一样走 `CLOCK_MONOTONIC`。不改密码学、计时阈值、Native OS 或 guest clock 语义；README/未使用 FFI header 仅仓库格式化。通过 Cargo patch 指向 vendor，MSBuild incremental inputs 覆盖 vendor manifest/src。补丁后重新正式 publish **73 s**、audit **37/37**、真实 Chrome 双 peer/ABI 成功。稳定工具链参数保持原有 +atomics/+bulk-memory/+mutable-globals、build-std、非 legacy EH。与自研相比，上述可控时钟补丁明显小于实现/审计完整 Noise IK、AEAD、replay window 和 rekey；本步不再引入第二引擎。

依赖树主要新增：boringtun 0.7.1 → ring 0.17.14、x25519-dalek 2.0.1、chacha20poly1305 0.10.1、blake2 0.10.6、hmac 0.12.1、portable-atomic、parking_lot、nix 0.31.4、tracing 等；沿用 rand_core/getrandom/curve25519-dalek/zeroize。完整 native/wasm tree 与 lock 已保存。对比 §8.5 同工具链 raw wasm：

| 发布产物 | §8.5 B | 原版 BoringTun B（运行失败） | 补丁后 B | 最终增量 B |
|---|---:|---:|---:|---:|
| dotnet.native.*.wasm | 4,884,680 | 5,020,015 | 5,018,320 | **133,640** |
| 全部 37 个 _framework/*.wasm | 29,754,624 | 29,899,671 | 29,897,976 | **143,352** |

增量包括 crypto engine/wrapper 与 managed 自检，不称其全部为纯 crypto 增量。

### 9.2 ABI 与 MTU 账本

`Fiberish.Netstack/src/wg.rs`，独立 opaque peer，owner 按 peer 指定，未建立真实 routing/peer selection；未来 DERP envelope 的已验证 peer 身份作为选择依据。没有改 Tunnel/SAB/DERP ABI。

```c
int32_t fiber_wg_public_key(const uint8_t *local, uint8_t *out32);
uintptr_t fiber_wg_peer_add(const uint8_t *local, const uint8_t *remote,
                           const uint8_t *psk_or_null, uint16_t keepalive, uint32_t index);
void fiber_wg_peer_destroy(uintptr_t peer);
int32_t fiber_wg_encapsulate(uintptr_t peer,const uint8_t *ip,size_t len,
                             uint8_t *out,size_t cap,size_t *written);
int32_t fiber_wg_decapsulate(uintptr_t peer,const uint8_t *wire,size_t len,
                             uint8_t *out,size_t cap,size_t *written);
int32_t fiber_wg_tick(uintptr_t peer,uint8_t *out,size_t cap,size_t *written);
```

输出 action：0 Done；1 network wire；2/3 IPv4/IPv6 IP；4 握手 wire（原 IP **未消费**）；5 retry（无 wire，原 IP 未消费）；负数错误。明确要求 caller 保留原 IP 并仅在会话建立后重试，避免依赖 BoringTun 内部可能丢包的 256-packet 队列。输入 IP≤1280，wire/output cap=1312，预检输出容量避免 upstream panic。IPv4/IPv6 header/长度检查，low-order 公钥拒绝；没有将解密数据注入 guest，未来必须先按 peer 做 AllowedIPs/source policy 和正常生命周期/背压。私钥由受信任 owner 提供，不经 JSExport 入参；自检生成临时密钥、无私钥日志，暂未做真实持久 identity 策略。

按 [WireGuard 官方 protocol](https://www.wireguard.com/protocol/) data message 16 B header + 16 B tag 与 16 B padding；BoringTun 0.7.1 `noise/session.rs::format_packet_data` 原实现没有自动 padding，本 wrapper 补零至 16 的倍数（不超过 1280），解封按内层 IP length 截断。两种内层 IP 版本的 WG overhead 一样；不额外重复计算内层 IP header。经 DERP 时在 WG datagram 外加 32 B peer pub + 5 B DERP header（[DERP upstream](https://github.com/tailscale/tailscale/blob/fbe5a0312bceb87930aea69953fd1ba3982b3890/derp/derp.go#L25-L28) MaxPacketSize=64 KiB；FrameSendPacket 为 32 B dest key + packet）。

| 原始 IP | padding | WG data 实测 | DERP 完整 frame（计算） |
|---|---:|---:|---:|
| IPv4 最小 20 B | 12 | 64 | 101 |
| IPv6 最小 40 B | 8 | 80 | 117 |
| IPv4 1280 B | 0 | 1312 | 1349 |
| IPv6 1280 B | 0 | 1312 | 1349 |
| 1281 B | — | 拒绝 | — |

若假想直接 UDP transport，外层 IPv4+UDP 28 B → 1340 B；外层 IPv6+UDP 48 B → 1360 B。Browser 使用 WSS/TLS/TCP，不依赖一个物理 UDP datagram，真实 DERP packet 上限 65536 B，1312 B 明显低于上限；wireguard-go `MessageTransportHeaderSize=16`、`MessageTransportSize=32`、默认 `MaxSegmentSize=(1<<16)-1`、`MaxContentSize=MaxSegmentSize-32`（其特定平台有不同值），均足够本路径。**保留 guest MTU 1280**，不进一步降低。现有 tunnel 1536 slot 只运内层 IP，不承担 WG/DERP overhead；现有 DERP raw ring 2 MiB，亦无需变动。

### 9.3 同进程与独立实现自验证

真实 Chrome 的 Rust A/B 握手、双向 IPv4/IPv6 最大/最小包与 .NET C ABI 自检：

```text
PASS WireGuard dual-peer IK handshake=148/92/32 v4min=64 v6min=80 v4max=1312 v6max=1312 mtu=1280 oversize=rejected ABI=ok tick=ok
Playwright assertion PASS (worker ready, WireGuard dual-peer and C ABI)
```

无 console/page error。Rust **18/18**（含原15）：
- 双 peer 正常握手，双向边界与逐字节校验；IPv4/IPv6 1281 拒绝、小输出 buffer/非法 header 拒绝。
- 乱序的两个合法 data 均接受，旧包 replay 拒绝、修改 data tag 拒绝、修改握手 MAC1 拒绝，未损害原合法包随后接收。
- 丢初始 148 B 握手，重复 IP 返回 retry、不消费，mock clock 推进 6 s → tick 发起重试；建立后推进 120 s → rekey，完成新握手后继续解包；persistent keepalive 25 s → 32 B 空认证 transport，正确消费。测试 time mock 非产品 feature。

跨实现：`tests/native/wireguard-cross`，Go 1.25.6，正式上游 `golang.zx2c4.com/wireguard v0.0.0-20261024220952-b3bc704ef0ee` 的真实 `device.NewDevice`。使用该实现的 ChannelTUN / ChannelBind fixture 做纯内存 I/O，不需真实网络/OS TUN/管理员；Go cgo 调用本仓库 Native dylib 的实际 C ABI，双方独立生成密钥、Go 自己实现 WireGuard crypto，非第二个 BoringTun：

```text
PASS cross-implementation Rust BoringTun <-> wireguard-go handshake=148/92/32 rustIP=32 rustWire=64 goIP=32 goWire=64 payloads=identical in-memory bind/TUN
```

只验证协议互操作，不宣称 OS TUN/UDP、真实 Tailscale tailnet 互通。

### 9.4 最终回归与后续边界

- Rust 18/18（包括 3 条 WG 定向测试）；.NET 152/152；共享内存 37/37。
- 最终 publish 同一 Chrome 的 `netstack-tunnel-sab.py`：`Playwright assertion PASS (A/B, pressure, stop, no console errors)`；旧 `derp-transport.py` 全部断言 PASS；真实 `derp-session.py` 公网 ServerInfo=`{"version":2}`，四次 RTT 259.410 / 229.450 / 295.445 / 227.645 ms，KeepAlive T+64.977 s 后第4次成功，invalid Box 拒绝，未改变原 ABI。
- Native 实机首轮 **19/19 PASS (139.46s)**，含 VALIDATED、DNS 440/523 ms OK、HTTP 532 ms ret=204、HTTPS 771 ms ret=204，人工核对 WebView 两张实际页面截图。使用 §7.12 未放大 fixture，产品 Native Nat 不变。
- 跨实现 harness 最终用 patched Native release dylib 重建/复跑，仍为上述 PASS。Go 仅测试依赖，未引入 Browser 运行时。

后续还缺：代码侧（1）持久授权 identity/peer lifecycle、AllowedIPs、实际 scheduler tick 与 session/DERP packet pump；（2）控制面/netmap、peer 选择与 exit node/DNS 路由语义，以及 Browser suspend/resume 下时钟/重连资格验证；基础设施侧（3）合法可用的 tailnet/headscale、节点凭据及受控制的对端/出口。当前没有 tailnet 连接、没有实际 WG-over-DERP 转发、没有 guest route 变更。

复现（沿用 §7.12 环境，输出目录须为新目录）：

```sh
D=/tmp/podish-wg-spike
CHROME='/Applications/Google Chrome.app/Contents/MacOS/Google Chrome'
cargo +stable test --locked --manifest-path Fiberish.Netstack/Cargo.toml
cargo +stable tree --locked --manifest-path Fiberish.Netstack/Cargo.toml --target wasm32-unknown-emscripten -e normal
python3 Podish.Browser/scripts/shared_toolchain.py --root /private/tmp/podish-formal-cache.0QIfey --jobs 4 publish --out "$D/publish"
python3 tests/browser/wireguard-self-test.py "$D/publish/wwwroot" --chromium "$CHROME" --out "$D/chrome-wg-final"
python3 tests/browser/netstack-tunnel-sab.py "$D/publish/wwwroot" --chromium "$CHROME" --out "$D/tunnel"
python3 tests/browser/derp-transport.py "$D/publish/wwwroot" --chromium "$CHROME" --out "$D/derp-transport"
python3 tests/browser/derp-session.py "$D/publish/wwwroot" --chromium "$CHROME" --out "$D/derp-session"
F='FullyQualifiedName~PrivateEgressNatTests|FullyQualifiedName~NetControlPlaneTests|FullyQualifiedName~ContainerRuntimeServiceDnsTests|FullyQualifiedName~NetstackSocketOptionTests|FullyQualifiedName~TunnelNetstackTests|FullyQualifiedName~BrowserSchedulerIrqTests|FullyQualifiedName~PosixTimerTests|FullyQualifiedName~VirtualFDsTests|FullyQualifiedName~AndroidDeviceConfigTests|FullyQualifiedName~AndroidBrowserBootPropertiesTests'
dotnet test Fiberish.Tests/Fiberish.Tests.csproj -c Release --filter "$F"
sh "$D/run-native.sh"
cargo +stable build --release --locked --manifest-path Fiberish.Netstack/Cargo.toml
LIB="$PWD/Fiberish.Netstack/target/release"
(cd tests/native/wireguard-cross; CGO_LDFLAGS="-L$LIB -lfiberish_netstack -Wl,-rpath,$LIB" go build -o "$D/go-cross-final" .)
DYLD_LIBRARY_PATH="$LIB" "$D/go-cross-final"
```

证据根目录 `/tmp/podish-wg-spike/`：candidate 静态库与 build/link 日志、upstream metadata、`boringtun-clock.patch`、原版失败的 `publish-unpatched/` / `chrome-wg/`、最终 publish/audit 与 `chrome-wg-final/`、wasm-before/unpatched/after JSON、Rust tests/native/wasm cargo tree、Go cross 最终日志、全部 Browser 与 Native 回归原文和截图。测试只在显式入口执行，不进入产品启动。

## 10. Headscale 与 Browser TS2021 控制面资格验证（2026-12-10）

**第一判定点通过；真实 Chrome Noise 握手、两台节点注册、netmap 与双向 peer 可见性均通过。** 本步只实现独立的显式控制面诊断/客户端骨架，不引入 CoreCLR 产品启动路径、WG-over-DERP 数据转发、guest 路由、Exit Node 或 DNS 代理，也没有 SaaS/Tailscale 账号登录。

### 10.1 可复现本机 fixture

选 Headscale **0.29.8**（2026-11-26 官方 macOS arm64 发布二进制，commit `5aeae67c551d681f79e14be45eddac093c604de8`，binary built with go1.27.3）；SHA256 `7348ad39eabc943dad14b78d268bd43c2189aae34756ee60e5f09ce36b54c4d3` 校验通过。上游 [#3357](https://github.com/juanfont/headscale/issues/3357) / [v0.29.2 release](https://github.com/juanfont/headscale/releases/tag/v0.29.2) 记录过 WS GET 405 回归及修复，不能仅根据历史文档判断。使用最新稳定发布包避免安装新 SDK；已有 host Go 1.25.6（`/opt/homebrew/bin/go`），控制客户端 build 使用它且 `GOTOOLCHAIN=local`。

`tests/tailnet/start-headscale.sh` / `stop.sh` / `README.md`：固定目录 `${PODISH_ARTIFACTS}/tailnet/`（0700，可用 `PODISH_TAILNET_DIR` 覆盖；此后已从 `/tmp` 迁出，见 §14.1 与 runbook 的 "Durable state"），SQLite、Noise/DERP private key、TLS key、user/credential 均留该目录。绑定 127.0.0.1:18443 TLS、18444 gRPC、13478 STUN（嵌入式 DERP region 999，verify_clients=true；不拉公网 DERPMap，禁用 update check/logtail/DNS override）。自签 P-256 TLS（SAN localhost/127.0.0.1），Python 使用本地证书验证；Chrome 本次测试进程 `--ignore-certificate-errors`，不改系统信任库。选择此方案是临时本机资格验证，非生产证书策略。无系统 daemon、OS 路由或 DNS 改动。

生成独立 user 与 1h 短效可重复使用的 preauth key（便于两节点测试），仅私有文件保存，不进 repo/log。重复 start 已实测复用同一服务、同一有效 credential（mtime 未变化）；stop 后 health 连接拒绝（curl exit 7），restart 恢复 SQLite 中两节点，最终 stop，证据与状态保留。首次脚本对无用户的 JSON null 处理有误（TypeError），修正为空列表后通过。清理仅该专用目录，详见 README。

### 10.2 HTTP WebSocket 判定点

`tests/tailnet/probe-websocket.py` 使用已验证的 fixture TLS 证书，向 `wss://localhost:18443/ts2021?X-Tailscale-Handshake=AAAA` 发起常规 WS upgrade（仅此原生探针构建请求 headers；真实 Browser 不手工设置 Upgrade）。原始响应：

```text
HTTP/1.1 101 Switching Protocols
Connection: Upgrade
Content-Security-Policy: frame-ancestors 'none'
Referrer-Policy: no-referrer
Sec-Websocket-Accept: vdc0ZwY21/VxGnd7B48+pI1HoTs=
Sec-Websocket-Protocol: tailscale-control-protocol
Upgrade: websocket
X-Content-Type-Options: nosniff
X-Frame-Options: DENY
Date: Wed, 09 Dec 2026 22:54:12 GMT
PASS WebSocket upgrade; synthetic invalid Noise initiation is not a session.
```

响应无 Server header，101 不是普通 HTTP body；Accept 值按请求随机 challenge 计算校验通过。AAAA 只是测试 HTTP 升级，不是有效 Noise initiation。后续真实 Chrome 四次有效 Noise 升级也有独立 101 server log，故无需尝试 HTTP/2 fallback、服务器补丁或 SaaS。

### 10.3 客户端实现与适用性局限

选独立 Go JS/WASM 模块 `Podish.ControlProbe`，固定 Tailscale **v1.92.5**（capability=131，满足 Headscale min 1.80，go.mod 要求 Go1.25.5，可用本机1.25.6）。直接复用官方 Noise/协议封装而不重写密码学：`controlbase.ClientDeferred` 生成 Noise IK initiation 和 continuation，按 [controlhttp/client_js.go](https://github.com/tailscale/tailscale/blob/v1.92.5/control/controlhttp/client_js.go) 以 base64 query + WebSocket subprotocol 运送；浏览器 API 自行生成 Upgrade。验证 Noise peer 公钥，`ts2021.NewConn` 解析可选 early payload，`http2.Transport.NewClientConn` 在 Noise 上建立 H2，而非浏览器 fetch 的裸 HTTP/2 request。随后 `POST /machine/register`（官方 tailcfg RegisterRequest/Auth/Hostinfo，MachineAuthorized、Error、AuthURL 分支）和 `POST /machine/map`（Stream=true，uncompressed 初始 full frame，LE u32 length + JSON，8 MiB cap）。收到初始 map 验证 NodeKey 和已注册自身一致，关闭 stream，不处理 delta、route、DNS、PingRequest 等控制指令。

**限制如实记录：** Headscale `/key?v=131` 直接跨域 GET 的 HTTP response 未带 Access-Control-Allow-Origin。为了不禁用浏览器 CORS、不改服务器，测试 Python 使用私有证书验证 GET 得到公开 control key，并传给 WASM；浏览器中只执行真实 WSS/Noise/注册/netmap，未验证浏览器自动 discovery 控制公钥的产品路径。后续产品必须使用受信任的 same-origin bootstrap / server-approved CORS / 显式公钥配置。独立 Go probe WASM 11,105,803 B（stripped），**不包含于现有 37 个 CoreCLR wasm**。不是已完成的 Rust 静态库控制子系统或产品接线；选择上游 Go WASM 是为本步资格实验最大化协议兼容、避免自写 Noise/h2；长期依赖体积、身份保存、delta 重连需要后续决策。

### 10.4 真 Chrome 注册与 peers

`tests/tailnet/chrome-control-probe.py`，COOP/COEP，本机 Chrome 158.0.8127.108，独立 Go WASM。无需安装 Tailscale CLI（现有系统 CLI 虽存在但未调用其登录/联网命令）。两个节点均在同页的 Go WASM 内分别创建 machine/node/disco identity，A 注册/初始 map，B 注册/初始 map，A 刷新 full map。一次 probe 成功后 Headscale SQLite 实际只有两个已注册节点，双向 map 包含对方；故障样本另外独立生成 identity，不成为已注册节点。

实际输出（摘录 public fields 原文，DERP URL 从原始 host/port 构造）：

```json
{
  "nodeA": {
    "NodeKey": "nodekey:b5858fca5bfb39de0e023447c3808979bff829c116922f26064025334cbf415b",
    "StableID": "1",
    "Name": "podish-browser-a.podish.test.",
    "Addresses": ["100.64.0.1/32", "fd7a:115c:a1e0::1/128"]
  },
  "nodeB": {
    "NodeKey": "nodekey:98543961e0659b517a7890c2954a925048775e74b099a91e5ff744309ad7ac4c",
    "StableID": "2",
    "Name": "podish-browser-b.podish.test.",
    "Addresses": ["100.64.0.2/32", "fd7a:115c:a1e0::2/128"]
  },
  "DERPMap": [{
    "RegionID": 999,
    "RegionCode": "podish-local",
    "RegionName": "Podish local fixture",
    "URL": "wss://localhost:18443/derp"
  }]
}
```

A/B 注册分别 `{"httpStatus":200,"machineAuthorized":true,"authURLPresent":false}`；A.Peers 中 StableID=2 与上述 B NodeKey/Addresses 完整匹配，B.Peers 中 StableID=1 与 A 匹配。四条 WebSocket 均为 `wss://localhost:18443/ts2021`，subprotocol=tailscale-control-protocol，NoiseVersion=131，ControlPublic=`mkey:429154c9681322893d40ea21e22b28d41e328a6838ae0b88b04735d16474cf78`。Headscale 服务端对应四条 register 200，proto=HTTP/2.0；三个 map 请求 200（bytes=1361/1967/1967），不是从 fixture 静态文件读取。

失败样本：

```text
invalidAuth:  HTTP 200, machineAuthorized=false, authURLPresent=false,
              error="invalid pre auth key"
unauthorized: HTTP 200, machineAuthorized=false, authURLPresent=true,
              authURL="https://localhost:18443/[redacted]"
```

AuthURL 表明需要交互授权，本步不跟随，不打印 transient auth ID；HTTP 200 不等同认证成功。Playwright 原文：`PASS real Chrome Noise, two authorized nodes, bidirectional netmap peers and auth failures`，console/page errors=0。日志不保存 WS handshake query、私钥或实际 auth key；扫描原始 Chrome/Headscale 日志及 evidence JSON，实际 preauth credential 未出现。诊断身份私钥仅存在于当次 Go WASM，不持久化；不能把已注册的 SQLite 节点记录当作可复用的持有人身份。

### 10.5 回归、交付与后续

产品源码/既有 ABI 未改，复用 §9 已资格验证的 Browser publish 与 Native CLI（而非为新 Go probe 重新发布 CoreCLR），重新运行全部硬门槛：Rust **18/18**；.NET **152/152**；Native 实机首轮 **19/19 PASS (121.52s)**（VALIDATED，DNS 169/215 ms OK，HTTP 589 ms、HTTPS 810 ms 均 204；一个已知 optional AF_PACKET diagnostic 按原断言处理，两张 WebView 页面人工核对）；Browser 隧道 A/B 压力/停止 PASS；WG 双 peer、MTU/ABI/tick PASS；旧 DERP transport PASS；DERP 真实 session ServerInfo=`{"version":2}`、四次 RTT 231.800 / 231.080 / 326.520 / 231.695 ms（KeepAlive 后最后一次）、invalid Box 拒绝 PASS；重新共享内存审核 **37/37**。

复现（所有 evidence out 均用新目录；Headscale 已停止，状态保留）：

```sh
tests/tailnet/start-headscale.sh
python3 tests/tailnet/probe-websocket.py
tests/tailnet/build-control-probe.sh
python3 tests/tailnet/chrome-control-probe.py --out /tmp/podish-tailnet/chrome-new-run
tests/tailnet/stop.sh
```

证据位于 `/tmp/podish-tailnet/`（权限 0700）：`release.json`、configtest/start/restart/stop logs、`ws-probe.log`、`control-build.log`、`chrome-first/` 的 result/console/screenshot、SQLite nodes snapshot、既有产品回归日志和截图。不要把该目录的 private key/preauth/DB 当作需分发的测试证据。用户没有需要立即决策的阻塞；下一步产品化前需要决定 Go WASM sidecar 与 Rust 控制子集的体积/维护取舍、可信 public-key bootstrap 和持久化授权 node identity，再考虑将已建立控制会话输出的 netmap 接入 peer/routing 生命周期。此步没有把注册成功当成实际数据面互通。

## 11. Rust TS2021 控制面资格实验（2026-12-10）

**判定点已通过（Native 真实 Headscale；同一 Rust codec 已链入共享内存 WASM 并在 Chrome 自检）。** 不是 Browser 实际注册产品路径：本节没有把控制面 WebSocket/SAB 接入 worker，没有持久化 identity、处理 netmap delta 或连接 guest/Tunnel/WG。§10 的 Go 11,105,803 B WASM 保留为 **non-shipping qualification probe/oracle**，其 README 与 `tests/tailnet/README.md` 明确不参与产品构建；不采用 CoreCLR + Rust + Go 三运行时方案。

### 11.1 协议边界、选择与编译

`Fiberish.Netstack/src/control/{noise,h2,mod}.rs`：sans-I/O codec；`native_probe.rs` 只在 Native 测试编译。选择固定 `snow 0.10.0`，关闭默认 features，启用 std、RustCrypto ChaChaPoly、BLAKE2、Curve25519、getrandom；这一版与现有 crypto-box/boringtun 依赖共同使用 curve25519-dalek **4.1.3**、chacha20poly1305 **0.10.1**、blake2 **0.10.6**、sha2 **0.10.9**。新 entropy 依赖 getrandom 0.3.4 与既有 0.2.17 并存，实测无链接冲突；Snow 的 std feature 还带 ring 0.17.14（既已由 boringtun 使用），未启用其加密 resolver。没有自行实现 DH、HKDF、AEAD 或 Noise IK。

与 §10 固定的官方 Tailscale v1.92.5 对照：

- [controlbase/handshake.go](https://github.com/tailscale/tailscale/blob/v1.92.5/control/controlbase/handshake.go) 的 `ClientDeferred` / `protocolVersionPrefix`：Noise_IK_25519_ChaChaPoly_BLAKE2s，prologue 为 Tailscale Control Protocol v131，预先持有远端公开 machine key。消息与 [controlbase/messages.go](https://github.com/tailscale/tailscale/blob/v1.92.5/control/controlbase/messages.go) 的 initiation/response/record 布局一致：101 B initiation（5 B header 包含 BE capability/type/length，96 B Noise）；51 B response（3 B header+48 B Noise），认证成功后 type=4 transport records，BE u16 ciphertext length、4096 B 总长度上限。
- [controlbase/conn.go](https://github.com/tailscale/tailscale/blob/v1.92.5/control/controlbase/conn.go) `nonce.Increment`（385–396 行）使用 `binary.BigEndian.PutUint64`；Snow RustCrypto ChaChaPoly 默认标准 Noise little-endian nonce。适配使用 Snow 的 StatelessTransportState 显式传入交换字节序后的独立收发 counter，严格顺序、自增且溢出拒绝；不是自行实现密码学。分片直到完整记录才认证/解密，认证失败将 session 置为 terminal。Native 真实 server 多 records 的双向交换通过，排除仅同实现对测造成的字节序假阳性。
- [controlhttp/client_js.go](https://github.com/tailscale/tailscale/blob/v1.92.5/control/controlhttp/client_js.go)：WS query `X-Tailscale-Handshake` + subprotocol `tailscale-control-protocol`；Native 测试按同一格式连接，实际 HTTP 101 后才进行 Noise。
- H2 使用有界、单 active stream framing，不复刻 HPACK：`httlib-hpack 0.1.3` + `httlib-huffman 0.3.4`（含 Huffman 解码、动态表），JSON 使用 `serde_json 1.0.157`。H2 preface/SETTINGS ACK、可选 TS2021 early payload、HEADERS/CONTINUATION、DATA/END_STREAM、流级与连接级 WINDOW_UPDATE、PING ACK、未知 extension 跳过；拒绝非预期 PUSH、RST/GOAWAY 结束诊断。16 KiB frame、64 KiB compressed header、8 MiB body 及 Noise input 上限。初始 map 不请求压缩，只取一帧 LE u32 length + JSON。**资格子集**，尚不具备通用 H2 多路复用、trailer/informational response、任意 authority、持续流/重连、更严格的 decoded-header quota、长期控制指令/生命周期等产品级语义。
- `tungstenite 0.30` / `native-tls 0.2` / base64 仅 Native dev-dependencies，正常 WASM dependency tree 不含这条 host socket/TLS 路径。WASM 只有显式 `fiber_control_codec_self_test`，由 `RunControlCodecSelfTest` P/Invoke；无生产 caller、无网络连接、无凭据。原有 ABI/guest 路由及构建 flags 未改。

### 11.2 Native 独立 Headscale 验证

复用 §10 Headscale v0.29.8（localhost:18443，SQLite 中已有两台 Go oracle 节点）。第一次 Native TLS 验证失败原文：

```text
Error: "WS connect: TLS error: native-tls error: The extended key usage is not valid."
```

旧生成证书为 CA:TRUE，缺少 EKU。停止服务、将旧的 cert/key 保存至原私有临时目录的备份，再生成带 CA:FALSE、digitalSignature、serverAuth 的 P-256 localhost 自签叶证书；更新 start 脚本的生成模板。Native 仅为此连接显式信任该叶证书，没有跳过证书校验、改系统 trust store 或改变 Headscale Noise 私钥/SQLite。修正后连续两次真实服务端注册/首帧 map 都通过（第一次 2,640 B，第二次因新增 peer 为 3,292 B）。

复现（已有 Go 节点的 fixture，见 `tests/tailnet/README.md`）：

```sh
tests/tailnet/start-headscale.sh
curl -fsS --cacert /tmp/podish-tailnet/cert.pem \
  'https://localhost:18443/key?v=131' > /tmp/podish-tailnet/control-key-public.json
cargo +stable test --locked --manifest-path Fiberish.Netstack/Cargo.toml \
  control_native_headscale -- --ignored --nocapture
tests/tailnet/stop.sh
```

实际第二次样本（公开字段；无私钥、preauth key 或 login URL）：

```text
WS HTTP 101 Switching Protocols subprotocol accepted
Noise IK accepted in 24 ms
HTTP/2 SETTINGS received/ACK sent
RegisterResponse HTTP 200 bytes=275 machineAuthorized=true authURLPresent=false error=""
MapResponse HTTP 200 bytes=3292 (plus 4-byte LE length)
NodeKey="nodekey:3eb2d8133ebd43552fba7c68d8ee50bde3b1b6508c94fcaa18a2331e071a8e0f"
StableID="4" Addresses=["100.64.0.4/32","fd7a:115c:a1e0::4/128"]
DERPRegion={"Nodes":[{"DERPPort":18443,"HostName":"localhost","IPv4":"127.0.0.1","Name":"999","RegionID":999,"STUNPort":13478}],"RegionCode":"podish-local","RegionID":999,"RegionName":"Podish local fixture"}
Peers=[{"Addresses":["100.64.0.1/32","fd7a:115c:a1e0::1/128"],"Key":"nodekey:b5858fca5bfb39de0e023447c3808979bff829c116922f26064025334cbf415b","StableID":"1"},{"Addresses":["100.64.0.2/32","fd7a:115c:a1e0::2/128"],"Key":"nodekey:98543961e0659b517a7890c2954a925048775e74b099a91e5ff744309ad7ac4c","StableID":"2"},{"Addresses":["100.64.0.3/32","fd7a:115c:a1e0::3/128"],"Key":"nodekey:bbf80e6a95fa4d7707889fe3c2cd0a714605d3fa84d5affe64c183ce4a73e854","StableID":"3"}]
PASS Rust Headscale control in 1664 ms
WS HTTP 101 Switching Protocols subprotocol accepted
Noise IK accepted in 7 ms
HTTP/2 SETTINGS received/ACK sent
RegisterResponse HTTP 200 bytes=215 machineAuthorized=false authURLPresent=false error="invalid pre auth key"
test control::native_probe::control_native_headscale ... ok
```

在解密的 HTTP/2 response body 里读取 RegisterResponse（275/215 B、HTTP 200 但授权结果不同）及初始 MapResponse（HTTP 200、3,292 B JSON，不含 4 B length）。自身 Key 与请求 NodeKey 匹配；Go oracle 的两台 StableID=1/2、公钥/地址与 §10 完全一致，第 3 台为前一次 Rust 实验。Region 999 的 DERP URL 为 `wss://localhost:18443/derp`。未从数据库/CLI 代取 map；关闭首帧后停止观察。每次身份皆临时生成，节点私钥不持久化。Native failure path 只验证 invalid preauth，未重测 §10 的交互 AuthURL 分支。本次 Headscale 已停止。

### 11.3 同源码 WASM 与后续

```sh
D=/tmp/podish-rust-control
CHROME='/Applications/Google Chrome.app/Contents/MacOS/Google Chrome'
python3 Podish.Browser/scripts/shared_toolchain.py \
  --root /private/tmp/podish-formal-cache.0QIfey --jobs 4 publish --out "$D/publish"
python3 tests/browser/control-codec-self-test.py "$D/publish/wwwroot" \
  --chromium "$CHROME" --out "$D/chrome-codec"
```

正式 publish **82 s**、stable rustc 1.99.1、原 `RUSTC_BOOTSTRAP=1`/`-Z build-std=std,panic_unwind`/`+atomics,+bulk-memory,+mutable-globals`/`-C llvm-args=-wasm-use-legacy-eh=false`。审计 **37/37**。与 §9 的同构产物比较（raw .wasm，未压缩，含新 codec 的显式自检、JSON 与 P/Invoke，不是最终完整产品控制面）：

| | §9 baseline | 本次 | 增量 |
|---|---:|---:|---:|
| `dotnet.native.*.wasm` | 5,018,320 B | 5,186,676 B | +168,356 B |
| 全部 37 wasm | 29,897,976 B | 30,069,212 B | +171,236 B |

真实 Chrome worker（COOP/COEP）结果：

```text
PASS control codec Noise IK and HTTP/2 HPACK
Playwright assertion PASS (worker ready, Noise IK, HTTP/2 HPACK and C ABI)
```

仅同一库的 in-process Noise responder + H2/HPACK fixture，不是 Browser→Headscale 的实际 Rust 注册。真实 wire 互通证据来自 Native，Browser 证据为 WASM 编译、链接、运行及随机源与 codec 自检。证据目录 `/tmp/podish-rust-control/`，含 native-control-final.log、unit-final.log、publish.log、tree-wasm.txt、wasm-after.json、chrome-codec/ 截图及 console。

建议继续 Rust 路线，保留 Go 仅作 oracle；核心风险（握手与最小 H2/HPACK）已实测消除。下一步工程估计：1–2 日为独立 control WS/SAB + stateful C ABI、Chrome 真实注册/首 map（需明确可信 public-key bootstrap，§10 已证明 /key CORS 限制）；另 3–5 日补有界长期 map/delta、错误/断线/reconnect/授权 key 持久化与 H2 规范/资源限制测试。估算不是实测工期，不含 guest routing、Exit Node、DNS 或 WG-over-DERP 数据面。产品化前需更新/审计被固定的 Snow 版本与 H2/HPACK 依赖，避免把资格子集直接作通用网络客户端。

### 11.4 回归

本次重新构建产物，而非仅复用 §9/§10 旧发布：

- Rust **21 PASS / 0 FAIL**（原 18 + 新 Snow 分片/认证失败、H2 分片/HPACK/flow control 与联合 codec 3 个）；另独立 `--ignored` Native Headscale **1/1 PASS**。
- 现有 .NET 152 项过滤集 **152/152 PASS (783 ms)**。
- Chrome 隧道 A/B、压力与 stop：`Playwright assertion PASS (A/B, pressure, stop, no console errors)`；A RTT 0.940 ms，B wake wait 27.235 ms / response 0.165 ms，100 包平均 0.02635 ms；`PASS tunnel-pump rx=135 tx=134 seedReply=1 rxBackpressure=0 txBackpressure=4 pending=0`。
- WireGuard 原自检：`PASS WireGuard dual-peer IK handshake=148/92/32 v4min=64 v6min=80 v4max=1312 v6max=1312 mtu=1280 oversize=rejected ABI=ok tick=ok`。
- DERP transport 公网 ServerKey 及 loopback failures/reconnect PASS；真实公网 DERP session ServerInfo=`{"version":2}`、RTT 225.445 / 261.790 / 225.940 / 228.695 ms，KeepAlive T+62,868.175 ms 后 ping，invalid ServerInfo Box 拒绝；`PASS real DERP session, post-KeepAlive ping, invalid ServerInfo rejected`。
- 共享内存 37/37。
- Native 实机首轮 18/19（139.99 s）：VALIDATED、DNS 462 ms OK、HTTPS 770 ms ret=204、两张 WebView 页面截图人工核对正常；唯一失败为 `FAIL  PROBE_HTTP  no matching probe`，原始 logcat 中无该行。使用同一份 CLI、同一 fixture 再运行，未改断言，**19/19 PASS (123.66 s)**：VALIDATED、DNS 218/326 ms OK、HTTP 592 ms ret=204、HTTPS 790 ms ret=204；两张 WebView 实际截图人工核对正常。首轮缺失为何发生未进一步定位，不把它隐藏为全程无波动。

证据：`/tmp/podish-rust-control/` 下 dotnet-regression.log、native-e2e.log、native-e2e-repeat.log、tunnel.log、wg.log、derp-transport.log、derp-session.log、各 tests 的 JSON/console/截图。扫描实际 fixture preauth key 确认没有出现在提交内容与本次选取的 Native control、unit、publish 日志中。

## 12. Rust Browser 控制面闭环（2026-12-10）

**真实 Chrome ↔ Headscale v0.29.8：Noise IK、授权注册、首个完整 netmap、显式身份导出/复用、关闭 WS 后重新注册通过。** 产品仍只含 CoreCLR + Rust；Go probe 保持 non-shipping oracle。新增控制面不是 Android guest 启动路径的一部分，不接现有 Tunnel/DERP/WG 包转发或 guest 路由。

### 12.1 独立 transport 与调度

- `frontend/public/control-sab.mjs`：两条独立 2 MiB SPSC raw byte rings，复用 `sab-ring.mjs` 的 4×i32 header（read、write、rejected、reserved）和 byte cursor。另 2×i32 status/closeCode。主线程持有 WSS 与子协议 `tailscale-control-protocol`；URL 只允许 wss://host/ts2021，无 userinfo/hash/query，唯一追加的是 Noise initiation query（不是 preauth 或私钥）。H2 :authority 由 URL host/port 传入 Rust，不再固定 localhost。
- IRQ **bit12 / bit13**（host→worker transport state/ingress/freed egress；worker→host stream output）。不占用或改变 8/9/10/11。JS drain 使用 `irq.wait(IRQ_CONTROL_OUTPUT)`，不使用主线程 Atomics.wait；调用者显式 `poll(0..250ms)` 驱动 worker，空闲时阻塞在既有 `WaitForInterrupt(IrqControl,waitMs)` 的 Atomics.wait，主线程 status/ingress/space 写入后 notify。无后台忙等线程或 Asyncify。
- Worker 每次读/写最多 64 KiB；写前查 egress writable capacity，Rust 保留尚未复制的密文（1 MiB pending cap），不是丢弃。WebSocket ingress ring 无法反压浏览器接收，满则 rejected++、状态 Overflow、关闭整个 stream。WebSocket bufferedAmount 上限 2 MiB，超过则明确 abort/disconnect，不允许静默缺字节继续解密。独立 status=0 pending/1 open/2 closed/3 connection error/4 subprotocol or binary protocol/5 overflow；closeCode、固定原因（不回显任意可能敏感的 close reason）、tx/rx bytes、ingressRejected/egressRejected、wsBufferedPeak 可查询。
- `tests/browser/control-sab.test.mjs`：2/2 PASS，双向 raw stream 与 IRQ 分离、满 ingress 后明确关闭并计数。Chrome 初始会话 tx=1,019 B、rx=6,569 B、wsBufferedPeak=505 B、两个 rejected=0。
- `worker-client.js` 的 `startControlSession` 显式入口与 standalone DERP/tunnel/guest run loop 互斥，调用者持有 session 对象并驱动 poll、copy、disconnect、stop。断线后重新 start 可复用调用者安全保存的同一 identity；不是自动无界重试。连接超时由调用方决定（测试 15 s），不依赖宿主 timer thread。

### 12.2 C ABI 与状态

Rust `Fiberish.Netstack/src/control/session.rs`，标准 C ABI，`usize` 对应 size_t/nuint。独立 handle store（最多 16），不改已有 ABI：

```c
size_t fiber_ctl_start(const uint8_t *identity, size_t identity_len,
                       const uint8_t *control_public32,
                       const uint8_t *auth, size_t auth_len,
                       const uint8_t *authority, size_t authority_len,
                       const uint8_t *hostname, size_t hostname_len);
int32_t fiber_ctl_poll(size_t h, int32_t transport_status,
                       const uint8_t *input, size_t input_len,
                       uint8_t *out, size_t cap, size_t *written);
int32_t fiber_ctl_init_copy(size_t h, uint8_t *out, size_t cap, size_t *written);
int32_t fiber_ctl_public_copy(size_t h, uint8_t *out, size_t cap, size_t *written);
int32_t fiber_ctl_private_copy(size_t h, uint8_t *out, size_t cap, size_t *written);
int32_t fiber_ctl_netmap_copy(size_t h, uint8_t *out, size_t cap, size_t *written);
int32_t fiber_ctl_error_copy(size_t h, uint8_t *out, size_t cap, size_t *written);
int32_t fiber_ctl_auth_url_copy(size_t h, uint8_t *out, size_t cap, size_t *written);
int32_t fiber_ctl_stop(size_t h);
```

Start identity len=0 生成，或 len=64（machine private 32 || node private 32）；control public 32 B、其余 UTF-8，URL 的 authority 由 transport 解析；失败 handle=0。Init copy 101 B 用于 WS initiation，public copy 64 B 为两把公钥；private copy 64 B 只在调用者明确要求时返回。Copy 0=成功/-2=cap 不足且 written 给 required length/-1=无效；poll 正值事件、0 Idle、负值 ABI/IO error；出站不足时未复制部分保持，调用者继续 poll。身份/授权状态不通过日志传递。

| poll rc | 事件 | 判定 |
|---:|---|---|
| 1 | Connecting | 新会话开始 |
| 2 | AuthNeeded | RegisterResponse 未授权、有 AuthURL、无 Error；URL 通过单独显式 copy |
| 3 | Registered | 真正 MachineAuthorized=true |
| 4 | Netmap | 解密后的初始 MapResponse，self key 校验匹配 |
| 5 | Unauthorized | 注册被拒（invalid preauth / 其它拒绝分类） |
| 6 | ProtocolError | Noise/H2/JSON/结构错误 |
| 7 | Disconnected | 传输非 open/pending，结合 transport status/close/error 区分 TLS/close/overflow |
| 8 | MapChanged | 后续非 keepalive 更新，首帧快照 Stale=true，需要刷新 |

起初使用 `Stream=false`，Chrome 虽 Registered 但实际 map 空响应（Headscale log `bytes=0 ... path=/machine/map`，客户端 `map ended before initial response`）。改回 §11 已验证的 Stream=true，首帧按 LE length+JSON 解析，消费完整 frame，keepalive 不影响同步。后续 delta 尚未建模：不静默把旧快照当作当前状态，发 MapChanged、标记 Stale；Rust synthetic test 覆盖。当前只提供首个完整 map、不是完整长期 netmap 订阅/路由更新实现。

普通 public summary 不含任何私钥：Node={Key,StableID,Addresses}，DERPMap region + Nodes={HostName,IPv4,DERPPort,STUNPort}，Peers={Key,StableID,Addresses}，MapBytes/Stale。Native 与 WASM 共用同一 Rust 模块。

### 12.3 真实 Chrome 验收

`tests/tailnet/chrome-rust-control.py` COOP/COEP 真实共享 worker；复用 §10/§11 的 local Headscale，public machine key 由证书验证的 Python GET /key?v=131 bootstrap（仍没有跨域自动 discovery）；所有 Noise、注册、map 在 Rust WASM 内真实完成。Headscale CLI 仅用于独立计数，不为客户端代取 netmap。测试 Chrome process-local `--ignore-certificate-errors`；单独不加 flags 的 Chrome 验证证书拒绝，正常连接不需要/不应该禁用 TLS 验证。

最后完整通过的 `chrome-verified/result.json` 原文公开字段（当时 fixture 内七个已注册 peer）：

```json
{
  "machinePublic": "mkey:ed1d5850404a0caf33c1cb8faf41a32a453796fd212e4f8e0bba8818ae698b3d",
  "Node": {
    "Key": "nodekey:d03b7c4f3db11771d3962041998113c187055af7336a52fe9fb5cb81df526337",
    "StableID": "8",
    "Addresses": ["100.64.0.8/32", "fd7a:115c:a1e0::8/128"]
  },
  "DERPMap": [{
    "RegionID": 999, "RegionCode": "podish-local", "RegionName": "Podish local fixture",
    "Nodes": [{"DERPPort":18443,"HostName":"localhost","IPv4":"127.0.0.1","STUNPort":13478}]
  }],
  "MapBytes": 5864,
  "Stale": false,
  "Peers (first of 7)": [{
    "Key": "nodekey:b5858fca5bfb39de0e023447c3808979bff829c116922f26064025334cbf415b",
    "StableID": "1",
    "Addresses": ["100.64.0.1/32","fd7a:115c:a1e0::1/128"]
  }]
}
```

状态原文/时间（elapsedMs 从该场景首次 poll 开始，WS 在 start 返回时已经发起；不是完整连接 RTT）：

| 场景 | 状态迁移 | StableID / node count |
|---|---|---|
| 有效 preauth | Connecting 2.570 → Registered 551.465 → Netmap 1553.700 ms | 8 / 7→8 |
| 普通 WS close | Disconnected 0.515 ms，status=2，closeCode=1000，error="Control WebSocket closed code=1000" | 8 |
| 同一浏览器新会话，无 auth | Connecting 0.095 → Registered 1.730 → Netmap 948.725 ms | 8 / 8 |
| 独立 Chrome 进程（新 worker），同 identity，无 auth | Connecting 1.100 → Registered 3.785 → Netmap 885.185 ms | 8 / 8 |
| 无效 preauth，新 identity | Unauthorized 1.995 ms，reason="invalid pre auth key" | 不新增 |
| 无 preauth，新 identity | AuthNeeded 6.215 ms，reason="interactive authorization required"，authUrlPresent=true | 不新增 |
| 不信任 fixture 自签证书 | Disconnected 1.590 ms，status=3，closeCode=1006，error="Control WebSocket connection/TLS error (browser hides handshake details)" | 不新增 |

证书负例 console 原文 `Error in connection establishment: net::ERR_CERT_AUTHORITY_INVALID`，浏览器 WS API 本身不提供细分 TLS handshake 原因（仅 connection/TLS group）。前五次实际 WS 均接受 tailscale-control-protocol，正常会话 console/pageerror=0，唯一 console error 是刻意测试的证书失败。实际 Playwright：

```text
PASS real Chrome Rust Noise registration, netmap, invalid/interactive auth, identity reuse and reconnect
```

身份由 Rust CSPRNG 生成；Rust handle 使用 Zeroizing，显式 private export 时托管 byte[] 清零，auth bytes 同样清理；JS/.NET immutable strings 无法保证清除，调用者需把身份当作机密。测试仅把显式导出的 64 B identity 保存在 Python 调用者内存，关闭第一次 Chrome 后传入另一独立 Chrome 进程，两个公钥完全相同，未提交/写入任何 private identity 文件或 localStorage。用户可在自己的安全存储中持久保存；当前没有默认明文持久化。AuthURL 单独按需取回，诊断只记录是否存在，未输出值。测试对 console/public JSON 做实际 preauth 与私钥 redaction/leak assertions；日志只保留公钥、公开字段和 WS path（不含 query）。没有更改系统 trust store。

### 12.4 构建、回归与交付

使用 §11 原共享构建配置；两次 stale StaticWebAssets 缓存引用已不存在的 Vite hash 文件，移出 ignored obj 内的 staticwebassets/cache 文件后按同参数重发，不改 SDK 或产品参数。最终正式发布 **43 s**，共享内存 **37/37**；raw `dotnet.native.*.wasm` 5,186,676→5,257,522 B（+70,846），全部 37 WASM 30,069,212→30,170,442 B（+101,230，含 managed 入口等）。

```sh
D=/tmp/podish-control-browser
tests/tailnet/start-headscale.sh
python3 Podish.Browser/scripts/shared_toolchain.py --root /private/tmp/podish-formal-cache.0QIfey \
  --jobs 4 publish --out "$D/publish-final"
python3 tests/tailnet/chrome-rust-control.py "$D/publish-final/wwwroot" --out "$D/chrome-verified"
node --test tests/browser/control-sab.test.mjs
tests/tailnet/stop.sh
```

证据：`/tmp/podish-control-browser/` 的 publish-final.log、wasm-final.json、chrome-verified.log、chrome-verified/{result.json,console.log,initial.png,reconnect.png,reused.png}、unit-final.log、native-headscale-final.log、dotnet-final.log、各 Browser regression log/截图。

后续连接数据面前仍需：可信公钥 bootstrap / 调用方身份存储策略与 node key 生命周期；长期 map delta merge/重连 backoff 与完整 netmap policy（当前 stale 明确拒绝冒充新 map）；把经认证的 peer/AllowedIPs/DERP region 更新接入现有 WG peer 生命周期与 Tunnel 路由。本步不做这些。

最终构建回归：
- Rust **24 PASS / 0 FAIL**（基线 21 + 3 个 session 状态/身份、注册/快照/keepalive/delta、授权分类测试）。Native 真实 Headscale ignored integration **1/1 PASS**（新样本 MapResponse 6516 B，authorized true/false 均通过）。
- Node 控制面 SAB **2/2 PASS**，.NET 原定向集 **152/152 PASS**。
- Browser 隧道 `Playwright assertion PASS (A/B, pressure, stop, no console errors)`，A RTT 0.985 ms，B JS wake worker wait 25.815 ms、response 0.190 ms，N=100 平均 0.02630 ms；`PASS tunnel-pump rx=135 tx=134 seedReply=1 rxBackpressure=0 txBackpressure=4 pending=0`。
- DERP transport 公网 ServerKey、模拟失败/重连 PASS；真实 DERP session ServerInfo=`{"version":2}`、四次 RTT 276.330 / 229.340 / 247.360 / 267.350 ms，KeepAlive T+65,735.895 ms 后 ping 与 invalid Box 拒绝 PASS。
- WG 原双 peer/MTU/ABI/tick PASS；audit **37/37**。
- Native Android 首轮 18/19（140.39 s，缺 PROBE_DNS；两个 204 与 VALIDATED 均在），最终代码新 CLI 首轮 17/19（137.20 s，缺 PROBE_DNS、PROBE_HTTP；HTTPS 857 ms ret=204、VALIDATED 均在）；均保留原始失败，不变更 Native 行为或断言。同一最终 CLI、无其它浏览器回归并行，原样复跑 **19/19 PASS (123.59 s)**，VALIDATED、DNS 314 ms OK、HTTP 654 ms ret=204、HTTPS 847 ms ret=204，example.com 与 google.com 两张截图人工核对正常。不能从两次日志缺失推断具体根因。

## 13. Netmap → WireGuard over DERP → 官方 Tailscale 对端（2026-12-10）

**真实 Chrome 内 Android 13 userspace shell 的 toybox TCP 本次已通过官方 Tailscale tsnet 对端 echo。** 不是两个 Podish 节点对测；未做 Exit Node，未改 Android 路由策略、Native Nat、原镜像及已冻结 Tunnel/DERP/WG/control ABI。新的 relay 是显式 opt-in，默认 guest SAB reflector 路径不变。

### 13.1 官方 DERP 依据和身份

依据固定 Tailscale v1.92.5（本机官方 Go module source，和 §10 oracle 一致）：

- [derp/derp_client.go](https://github.com/tailscale/tailscale/blob/v1.92.5/derp/derp_client.go) 165–182 (`ClientInfo`) 字段是 Version、MeshKey（普通 client 为空）、CanAckPings、IsProber；**不是 JSON 内另填 NodeKey 或 OmitDefaultPorts**。195–210 (`sendClientKey`) 先 marshal ClientInfo，`msgbox := c.privateKey.SealTo(c.serverKey, msg)`，再 `c.publicKey.AppendTo(buf)` 运送 node public key 和 box。
- [types/key/node.go](https://github.com/tailscale/tailscale/blob/v1.92.5/types/key/node.go) 124–147 (`NodePrivate.SealTo/OpenFrom`) 使用随机 24 B nonce 前置 NaCl box。故 ClientInfo 必须以控制面真实授权的 node private key 密封；§8.5 随机临时 key 仅证明加密握手，不代表 tailnet admission。
- [derp/derp.go](https://github.com/tailscale/tailscale/blob/v1.92.5/derp/derp.go) 72–88：0x02 node public(32)+nonce(24)+box；0x03 serverInfo nonce+box；0x04 destination public(32)+WG packet；0x05 source public(32)+WG packet；0x07 NotePreferred 一字节；0x08 PeerGone key+reason。137–140 reason=0 disconnected/1 not here。官方 `Client.send` 240–249、`NotePreferred` 319–329、`Recv` 605–613 对应上述格式。
- [derp/derpserver/derpserver.go](https://github.com/tailscale/tailscale/blob/v1.92.5/derp/derpserver/derpserver.go) `accept` 919–927 先 recvClientKey 再 verifyClient；`verifyClient` 1369–1395 依据服务器配置检查 node key。1199–1227 按 dest key 转发，不在线时丢弃/请求 PeerGone。**867–875 实际只对 disco wrapper 发 rate-limited NotHere**，不是所有 WG 握手都返回 PeerGone；不能把纯 WG 未收到 NotHere 误判为 peer 在线。

Rust 新 `derp_session::Session::new_relay` 从已授权、未 stale 的 control handle 在 Rust 内复制 node identity（不经 JS/.NET 私钥字符串），使用同一 NaCl box，ClientInfo JSON 为 `{"version":2,"CanAckPings":true}`，无 privileged mesh key；ServerInfo 解封后 Ready，发送 NotePreferred=1。新 mode 处理 RecvPacket、PeerGone，既有临时诊断 mode 的返回值/语义不变。真实 fixture `verify_clients: true`：注册身份收到 ServerInfo，未注册 key 在同服务器发 ClientInfo 后关闭（见负例）。

### 13.2 数据面和 park

- `control/session.rs` 的 netmap public summary 增加 `AllowedIPs`、`HomeDERP`、`Online` 和派生 `ExitNode`（AllowedIPs 有 /0）。官方 [tailcfg/tailcfg.go](https://github.com/tailscale/tailscale/blob/v1.92.5/tailcfg/tailcfg.go) 357–365 规定 capability>=112 nil AllowedIPs 等价 Addresses；376–386 定义 HomeDERP。缺 AllowedIPs 使用 Addresses，非空明确列表不被覆盖。
- `Fiberish.Netstack/src/tailnet.rs` 从 fresh 已认证 map 构造 snapshot-scoped peer store。每个适用 selected region（HomeDERP=同 region 或未知）的 peer 按 node public key 创建与原 `fiber_wg_peer_add` 共用的 Rust `Peer::new` engine，keepalive 25s，仅有实际收发的 peer tick。路由 IPv4 longest prefix，等长冲突拒绝，/0 排除，匹配不到计 noRoute，不 fallback 到 host socket。收到 WG 数据后校验源 IP 的 longest prefix 仍属于对应 DERP source key，且目的为 self IP 才注入 tunnel。
- **单 guest IPv4 边界地址映射**：guest 保持 10.88.0.x/24 和现有 default route；官方端只接受授权的 node IP，因此在 WG 封装前把 guest source 转为 assigned tailnet IPv4，回包解封后把目的 tailnet IP 改回 guest source。只做 IPv4 one-to-one translation，不改端口，重算 IPv4/TCP/UDP pseudo-header checksum；拒绝不支持/分片包，计数可见。现有 guest MTU 1280→WG 最大 1312 B，DERP payload 32+1312=1344 B、含 header 1349 B，远小于 64 KiB packet 上限。实际 TCP echo 不发生 MTU 错误；§9 最大边界单测仍通过。
- Native 内部 Rust 方法直接调用同一 WG/DERP engine，新增 `fiber_tailnet_create(control_handle,region)`、`fiber_tailnet_step(handle,netns,status,input,len,now,out,cap,written)`、`fiber_tailnet_stats(handle,out,cap,written)`、`fiber_tailnet_destroy(handle)`。不改变已有导出语义。
- WG 握手未 ready：保留原 IP 包，统一 DERP SendPacket 发 IK initiation/retry；收到回复后重新封装并取出 IP。全局 64 包队列与 15s age cap、入站最多 64 包、密文 pending 1 MiB；满/超时/invalid/engine errors 计数，不静默回退或热循环。密文输出按 DERP SAB 可写量保留未复制部分；已有 DERP 2 MiB 字节环及 bit10/11 ABI 不变。
- Browser `startTailnetRelay(control,region)` 从 netmap 取 WSS endpoint，Rust 在 control handle 尚活跃时接管 identity/snapshot；关闭 control WS，主线程直接持有 DERP WS，预检 Ready。guest `CreateGuestTunnelService` 选择 `ServiceTailnetGuest`（无 relay 时原 reflector）。原 `BrowserSchedulerHostBridge` service park 前、唤醒后及 runnable interrupt poll 执行 bounded step；mask 加 IRQ_DERP bit10，谁等待/notify 仍是既有 Atomics.wait 与 seq/flags。明确 1s 主线程 timer signal IRQ_DERP 驱动 WG tick（无独占 loop/新线程/Asyncify）；guest 结束清 timer，stop 释放 Rust peer/queue/DERP handle。
- **限制**：快照仅限该显式 session；当前不做跨 region relay discovery、disco/endpoint 更新、持续控制 delta 或 ACL/packet-filter 全量 enforcement，关闭控制面也不保证长期授权实时撤销。需停止 guest/relay 后用新鲜认证 map 重建；不是生产通用 tailnet routing。IPv6、fragmented IPv4 与默认路由本步不支持。No exit-node default prefix 导入。生产化必须完成策略/生命周期再默认启用。

### 13.3 官方 userspace 对端实测

本机 `/usr/local/bin/tailscale` 是 GUI wrapper（1.102.3），无独立 tailscaled。使用已装 Go 1.25.6，从固定官方 module 构建 `tailscale.com/cmd/tailscaled` / `cmd/tailscale`，版本输出 `1.92.5-ERR-BuildInfo`（module build 无 release metadata）。普通用户启动 `--tun=userspace-networking --state=/tmp/podish-tailnet/official-peer/state/tailscaled.state --socket=.../tailscale.sock --no-logs-no-support` 成功；但 `SSL_CERT_FILE` 不能让本机 Darwin 系统验证信任自签叶，登录失败：

```text
fetch control key: Get "https://127.0.0.1:18443/key?v=131": x509: certificate signed by unknown authority
timeout waiting for Tailscale service to enter a Running state
```

最初独立工具 shell 退出时 Headscale 进程被回收，出现 connection refused；保持 Headscale fixture 进程存活后确认上面的实际 TLS 错误。Docker daemon 也不可用（Cannot connect to the Docker daemon）。未修改系统信任、路由或 GUI Tailscale 配置；改用 **官方 Tailscale v1.92.5 tsnet userspace 实现**（不是 Podish/自研 WG 对端），`tests/tailnet/official-echo/peer.go` 仅包装官方 `tsnet.Server.Up/Listen("tcp",":9000")` 与 TCP echo；进程内 `x509.SetFallbackRoots` 加 exact local cert，`GODEBUG=x509usefallbackroots=1 TS_NO_LOGS_NO_SUPPORT=true`，不 skip TLS 验证，也无需 root/TUN。官方实际日志：

```text
magicsock: home is now derp-999 (podish-local)
magicsock: derp-999 connected; connGen=1
OFFICIAL_READY IPs=[100.64.0.10 fd7a:115c:a1e0::a] node=nodekey:bc758b132e245d4f1f08ecf5b1932fd214566e9c153824e3b3a831f41a813b45
```

复现使用 `tests/tailnet/README.md`。Chrome 使用 §12 的 certificate-verified public-key bootstrap、process-local 自签测试 flag；实际注册/map/DERP/WG 均在 CoreCLR+Rust WASM。使用原 Browser Android 13 prepared image `/private/tmp/podish-aosp-round2.HZ8ymr/browser-hardware-image/image.json` + §7.7 既有 APEX symlink diagnostic overlay，**实际 Android userspace shell，不是 synthetic guest 或完整 Launcher boot**。未改原 blob。

两次独立真实 guest 均 PASS：第一次 tailnet self 100.64.0.11，第二次 100.64.0.13（StableID=13，真实 peer count=12）；官方端固定 100.64.0.10. 最终实际授权 map 关键字段：peer StableID=10，AllowedIPs=["100.64.0.10/32","fd7a:115c:a1e0::a/128"]，HomeDERP=999，Online=true；offline StableID=9，AllowedIPs=["100.64.0.9/32","fd7a:115c:a1e0::9/128"]，HomeDERP=null，Online=false（均来自客户端真实 map，不由 CLI 代填）。预检 status=1 protocol=derp，Ready=true notePreferred=1，txBytes=115 rxBytes=103，rejected=0；实际耗时 2.335 ms（从预检 poll 起，非 TLS RTT）。

实际 guest 命令和原文：

```sh
printf 'podish-tailnet-echo\n' | /system/bin/timeout 20 /system/bin/toybox nc -w 15 100.64.0.10 9000
```
```text
podish-tailnet-echo
TAILNET_ECHO_RC=0
```

最终 guest command→output+rc 314.267 ms（Playwright 100ms 采样粒度）；第一次 419.176 ms。官方 host 第二次 echo 日志原文：

```text
2026/12/10 07:48:48 ECHO_RX remote=100.64.0.13:49152 bytes=20 payload="podish-tailnet-echo\n"
2026/12/10 07:48:48 ECHO_TX bytes=20 elapsed=42.248792ms err=<nil>
```

host elapsed 从 TCP Accept 后开始计，不是网络 RTT。成功路径包括实际 WG initiation/response 与 TCP 收发（guest 和官方 host 日志双重证据）；最终 DERP counters（含随后离线故障）：

```json
{"derpRecv":6,"derpSend":11,"handshakeRx":1,"handshakeTx":5,"ipRx":4,"ipTx":5,"notePreferred":1,"engineErrors":0,"invalid":0,"noRoute":0,"queueRejected":0,"rxBackpressure":0,"peerGone":0,"peerNotHere":0,"peakQueue":11,"expired":4,"queued":8,"ready":true}
```

离线对端 100.64.0.9 的 guest 原文 `nc: Timeout` / `TAILNET_OFFLINE_RC=1`，18,231.851 ms；握手重试与队列过期计数（4）可见，捕获时尚有 8 包在 owner queue，测试终止会话时释放。PeerGone=0 与上游仅 disco wrapper 返回 NotHere 的规则一致。覆盖 PeerGone reason/SendPacket/RecvPacket 语义的 Rust 单测通过，不谎称线上收到 PeerGone。

未授权 DERP 负例：Headscale 同一 verifier，用临时未注册 key 仅发 ClientInfo，未尝试发数据。真实 Chrome：

```text
FAIL DERP session transport status=2 close=1000 state=SentClientInfo
elapsedMs=5.470 readyMs=-1.000 ... serverInfo=
```

rx=45 B（仅 ServerKey），tx=128 B，明确没有 ServerInfo/Ready。此错误与已认证会话内离线 peer 的 WG timeout 分离；浏览器无法从无 reason 的 WS close 单独推断具体 TLS/认证错误。不能把 close=1000 当成成功 admission。

Playwright 最终原文：

```text
PASS real Android shell TCP echo over WG/DERP to official Tailscale tsnet; offline peer distinguished
```

console error/pageerror=0，原始 guest 输出/截图、公开 map、计数、host echo 行保存。实际 fixture preauth key 扫描不在选择的 evidence logs 或 git diff 中，私钥只留 Rust/官方 tsnet 私有 state。Headscale 及本次官方 peer 已停止，临时状态保留。

### 13.4 构建与回归

同一 §12 stable shared WASM 工具链，stale StaticWebAssets 缓存一次（Vite hash 不存在），移出 ignored asset cache 后同参数重发。最终 publish 67 s，audit 37/37。raw WASM 体积：

| | §12 | 本次 | 增量 |
|---|---:|---:|---:|
| dotnet.native.*.wasm | 5,257,522 | 5,296,656 | +39,134 B |
| 37 wasm 总和 | 30,170,442 | 30,222,712 | +52,270 B |

回归：Rust 27/27（含三项新增 authorized DERP packet events、AllowedIPs longest prefix/no exit、IPv4/TCP 地址翻译校验和）；Native Headscale integration 1/1；.NET 152/152（925ms）；Browser 隧道 A/B 压力/stop PASS（A 0.955ms、B 25.725ms wait / 0.195ms response、100 平均 0.02935ms）；DERP transport 公网 key、失败/重连 PASS；真实公网 DERP session ServerInfo={"version":2}、RTT 272.730 / 233.570 / 290.500 / 306.465 ms、KeepAlive 后 ping / invalid Box 拒绝 PASS；WG 自检 PASS；真实 Chrome control 闭环含身份复用与错误分支 PASS；共享内存 37/37。

证据：`/tmp/podish-tailnet-dataplane/` 中 guest-first/guest-final（result.json、guest.txt、console.log、guest.png）、guest-final.log、publish.log、wasm-after.json、unit-final.log、native-headscale.log、dotnet.log、tunnel/wg/DERP/control regression evidence；官方对端日志 `/tmp/podish-tailnet/official-peer/tsnet-final.log`，daemon/TLS 阻塞日志同目录。不分发私有 fixture state、preauth 或证书私钥。

Exit Node 之前还需：1) 长期 control map/ACL/packet-filter、identity/key rotation 和 multi-region relay 生命周期，不把此首帧 snapshot 当永久授权；2) 明确 exit node 选择/默认 AllowedIPs 和 guest 出口地址/DNS/防泄漏策略，当前 /0 硬拒绝；3) 真实 exit peer 的转发、DNS/IPv6/MTU/断线与失败路径验收。本步仅证明同一 tailnet 官方对端的 TCP 数据链。

Native 实机首轮 18/19（141.15 s）、第二轮 18/19（120.54 s），均只有 `FAIL PROBE_DNS no matching probe`；两轮 VALIDATED、HTTP/HTTPS 204 均在。未修改代码/断言，最终用同一新 CLI 原样第三轮 **19/19 PASS (119.49 s)**，DNS 119/194 ms OK，HTTP 548 ms ret=204，HTTPS 801 ms ret=204；example.com/google.com 两张实际 WebView 截图人工核对正常。保留三个结果，不掩盖偶发缺失 marker，未对其根因下结论。另从 official tsnet 私有 state 识别的三把私有 key 做不输出值的扫描，未出现在选定的 host/guest-final 证据中。fixture 源码 `go build -mod=readonly` 复建通过。

## 14. 显式 IPv4 Exit Node 与公网 DNS UDP 实测（2026-12-10）

本节完成 §13 的出口数据面资格验证。可复现步骤、参数、故障对照与限制见英文 [Browser tailnet runbook](browser-tailnet-runbook.md)。验收使用真实 Chrome/CoreCLR/Rust、实际 Android 13 AArch64 userspace shell（prepared stage2-browser image），不是完整 framework/Launcher 或 WebView 出口验收。原镜像未修改，诊断层仅添加 shell 所需 APEX symlink 与 AArch64 DNS 探针。

### 14.1 官方 exit peer 与路由

先尝试已验证的官方 tsnet v1.92.5：`SetAdvertiseExitNode(true)` / LocalClient.EditPrefs 后 Headscale 可批准双栈 /0，但真实 guest TCP 被拒绝（`nc: connect: Connection refused`），UDP DNS timeout。官方该版本 `tsnet/tsnet.go` 913–934 无匹配 listener 时返回 `(nil,true)`，`wgengine/netstack/netstack.go` 1419–1432 / 1656–1669 的 TCP/UDP handler 分支拒绝该连接。撤销此测试 peer 的 /0 后停止。未将 listener-only tsnet 冒充出口转发。

改用相同官方模块的 tailscaled userspace 模式（Go 1.25.6；`tailscaled --version` 为 `1.92.5-ERR-BuildInfo`，源码构建缺 release metadata）。Darwin 上原官方 daemon 对 Headscale 自签证书返回 `x509: certificate signed by unknown authority`；新增测试 fixture 仅在临时官方模块副本中注入进程级 `x509.SetFallbackRoots` + `GODEBUG=x509usefallbackroots=1`，信任指定 fixture 证书，保留正常 TLS 校验，不修改转发/协议实现，也不修改系统信任库或系统路由。Go cache overlay 曾失败（`Files beneath GOMODCACHE ... must not be replaced`），最终用副本解决。官方 `wgengine/netstack/netstack.go` 1458–1499 TCP、1723–1755 / 1811–1843 UDP forwarding/packet-copy 路径由下述实际 host 日志验证。编排在 `tests/tailnet/official-exit/{build.sh,start.sh,fixture-root.go}`。

实际官方 daemon 和 advertise 命令（状态/密钥均在私有临时目录）：

```sh
. scripts/podish-env.sh
TAILNET=${PODISH_TAILNET_DIR:-$PODISH_ARTIFACTS/tailnet}
D=$TAILNET/official-peer
PODISH_FIXTURE_CERT=$TAILNET/cert.pem GODEBUG=x509usefallbackroots=1 \
TS_NO_LOGS_NO_SUPPORT=true TS_DEBUG_NETSTACK=true \
"$D/tailscaled-exit" --tun=userspace-networking \
  --state="$D/exit-daemon-state/tailscaled.state" --socket="$D/exit-daemon.sock" \
  --no-logs-no-support --port=0 --verbose=2
"$D/tailscale" --socket="$D/exit-daemon.sock" up \
  --login-server=https://127.0.0.1:18443 \
  --auth-key=file:$TAILNET/preauth-key --hostname=podish-official-exit \
  --accept-dns=false --accept-routes=false --advertise-exit-node --timeout=30s
HS=$TAILNET/headscale
CFG=$TAILNET/config.yaml
"$HS" --config "$CFG" nodes list-routes -i 21
"$HS" --config "$CFG" nodes approve-routes -i 21 -r '0.0.0.0/0,::/0'
"$HS" --config "$CFG" nodes list-routes -i 21
```

Headscale 0.29.8 输出（去行尾空格）：

```text
ID | Hostname             | Approved | Available | Serving (Primary)
21 | podish-official-exit |          | 0.0.0.0/0 |
   |                      |          | ::/0      |
Node updated
ID | Hostname             | Approved  | Available | Serving (Primary)
21 | podish-official-exit | 0.0.0.0/0 | 0.0.0.0/0 | 0.0.0.0/0
   |                      | ::/0      | ::/0      | ::/0
```

真实客户端 netmap 候选字段（节选）：

```json
{"StableID":"21","Key":"nodekey:026891f15d1e94f37483a6b6ab99edfcab4e6e2e30d633fd4b82ee1a97c6ad37","Online":true,"ExitNode":true,"ExitNodeOption":true,"AllowedIPs":["0.0.0.0/0","100.64.0.21/32","::/0","fd7a:115c:a1e0::15/128"]}
```

DERP region 999。ExitNodeOption 由已批准 IPv4 /0 投影，而非仅凭 advertise 或 CLI 输出；本次 IPv6 /0 虽已批准，客户端仍仅 IPv4。

### 14.2 客户端与失败语义

新增 `fiber_tailnet_create_exit(control_handle, region, exit_public32) -> usize` 与 `PrepareTailnetExitDataPlane`；worker `startTailnetRelay(control, region, exitNodeKey=null)` 原语义保留，不选择时不导入 /0。Rust 校验未 stale 的已授权 map、精确 node key、Online、同 relay region 可达规则与批准的 IPv4 /0；unapproved/unknown/offline exit 拒绝。测试同时验证了未批准 peer 拒绝。既有 Tunnel/DERP/WG/control ABI、owner park/IRQ 与 MTU 1280（WG 最大 1312 B）不变。没有新独占循环。

最长前缀优先，选定 peer 的 /0 仅覆盖公网 IPv4；未知 CGNAT/tailnet、loopback、私有、本地、multicast、文档和 benchmark 等特殊地址不落到默认出口（显式更长的 map 前缀仍优先）。接收端对 /0 额外校验来源是选定 peer 且 TCP/UDP tuple 或 ICMP echo 匹配最近发出的流（256 项、120 s idle），带拒绝计数；不是完整 ACL/packet-filter。guest 既有默认路由由 ContainerRuntimeService owner 写入 GuestNetworkState 并同步 smoltcp，exit 选择不维护第二份 guest 路由。唯一 guest socket 防宿主 NAT 回退约束仍是 `Fiberish.Core/VFS/NetstackSocketInode.cs` 的 host egress 仅对 Nat namespace 开启，Tunnel 不允许宿主 socket；Browser 页面资源/控制 WS 不属于该保证。断线无自动切换，只排队/丢弃/超时。

### 14.3 真实 guest 三组对照

```sh
python3 tests/tailnet/chrome-exit-node.py \
  --wwwroot "$PODISH_ARTIFACTS/browser-publish/wwwroot" \
  --android-image "$PODISH_ARTIFACTS/fixtures/browser-image/image.json" \
  --exit-stable-id 21 \
  --host-log "$TAILNET/official-peer/exit-daemon.log" \
  --exit-pid-file "$TAILNET/official-peer/exit-daemon.pid" \
  --out "$PODISH_ARTIFACTS/evidence/exit-node-guest"
```

同一官方已批准 online 候选，不选 exit 的 guest self=100.64.0.24；显式选 exit 的 guest self=100.64.0.25，后一 guest 原地停止已核实 PID 的官方 daemon 后再次访问。两个目的地/三组结果：

| 条件 | TCP `1.1.1.1:80` | UDP `8.8.8.8:53` |
|---|---|---|
| 未选 exit | timeout rc=1，8400.949 ms | timeout rc=3，6041.844 ms |
| 已选 online exit | HTTP 301 rc=0，837.393 ms | DNS response rc=0，107.942 ms |
| 已选但进程停止 | timeout rc=1，8257.435 ms | timeout rc=3，6090.289 ms |

以上为 guest command→marker 含 100 ms Playwright 采样的耗时；DNS 探针自身测得 3.785 ms。实际 guest 原文：

```text
HTTP/1.1 301 Moved Permanently
EXIT_HTTP_RC=0
DNS_RESPONSE from=8.8.8.8:53 id=0x5044 rcode=0 answers=1 bytes=45 A=198.18.2.175 elapsedMs=3.785
EXIT_DNS_RC=0
```

未选择和停止后原文均为：

```text
nc: Timeout
EXIT_HTTP_RC=1
DNS_TIMEOUT from=8.8.8.8:53
EXIT_DNS_RC=3
```

官方 exit log 原文：

```text
2026/12/10 08:09:52 netstack: forwarding incoming connection to 1.1.1.1:80
2026/12/10 08:09:52 netstack: forwarder connection to 1.1.1.1:80 closed
2026/12/10 08:09:52 netstack: startPacketCopy to 8.8.8.8:53 (*net.UDPConn) from *gonet.UDPConn
2026/12/10 08:09:52 wrote UDP packet 100.64.0.25:49153 -> 8.8.8.8:53
2026/12/10 08:09:52 wrote UDP packet 8.8.8.8:53 -> 100.64.0.25:49153
```

未选择时匹配 forwarding log=0、noRoute=9、derpSend/Recv=0、exitIpTx/Rx=0。选中后 derpSend=8、derpRecv=6、handshakeTx/Rx=1/1、exitIpTx/Rx=6/5、exitFlows=2、invalid/queueRejected/rxBackpressure/exitFlowRejected=0。停 daemon 后实收 DERP PeerGone=1、lastPeerGoneReason=0（断开）、lastPeerGoneKey 与所选公钥一致，exitIpTx 6→15、exitIpRx 仍=5，relay Ready=true；未收到公网回包。Playwright 三组断言原文：

```text
PASS real Android public IPv4 HTTP and UDP DNS via selected official exit; unselected and stopped exit fail closed
```

**未实现 tailnet DNS 配置。** 目前是实际 guest AF_INET UDP socket 直发 8.8.8.8:53 查询 example.com，不是 Android resolver/MagicDNS，不是宿主 DNS proxy。当前环境 host `dig @8.8.8.8 example.com A` 亦为 198.18.2.175；该 synthetic benchmark 地址不在公网默认路由允许范围内，不能据此声称已验证域名网页访问或权威 DNS 正确性。后续需导入 netmap DNS 配置、解析器/Android resolver 集成并做实际域名验证。

### 14.4 回归、体积与证据

同 §13 qualified shared toolchain，stale StaticWebAssets 一次（旧 Vite hash AndroidDevices-Bk2LvJOo.js 不存在），移开 ignored cache 后同参数发布 68 s。共享内存 37/37，raw WASM：

| | §13 | 本次 | 增量 |
|---|---:|---:|---:|
| dotnet.native.*.wasm | 5,296,656 | 5,306,279 | +9,623 B |
| 37 wasm 总和 | 30,222,712 | 30,235,759 | +13,047 B |

Rust 29/29（新增 exit 候选/最长前缀/特殊地址与回包 tuple 测试），真实 Native Headscale ignored integration 单独 1/1，.NET 152/152。Native Android 原样 19/19 PASS（161.34 s，VALIDATED，DNS 218/268 ms OK、HTTP 561ms 204 / HTTPS 831ms 204，WebView 两张截图人工核对正常）。Browser tunnel ICMP/SAB、WG 自检、DERP transport / 真实 session、Chrome control 闭环、§13 官方 tsnet TCP echo 及 offline 对照、本节官方 userspace exit 三组对照均 PASS。

原始证据 `/tmp/podish-exit-node/`：daemon-routes-before/after.log、daemon-approve.log、official-daemon-start.log、exit-daemon-final.log、guest-final/result.json、各模式 guest.txt/console.log/png、guest-final.log、guest-first（tsnet 未转发样本）、host-dns.txt、publish.log、wasm-after.json、各回归 log；Headscale 和官方出口均停止，保留临时私有状态，不提交密钥。无完整 framework 出口 boot、IPv6、跨 relay region、ACL/packet-filter、netmap delta/revoke/自动重连退避、tailnet DNS、浏览器暂停恢复/持续吞吐/PMTU 的验收；runbook 明确当前非产品默认路径。

## 15. 完整 Android framework + WebView 经 Exit Node 的尝试（2026-12-10，BLOCKED）

§14 只启动 Android userspace shell。本节补做“完整 framework 里的 WebView 打开真实公网站点并走 Exit Node”这一项，结论：**未通过，且阻塞点不在 tailnet**。可复现命令与原始文本见 [runbook §5](browser-tailnet-runbook.md)；证据目录 `artifacts/evidence/webview-tailnet/`（`result.json`、两次 boot 的 `guest.txt`、`result.json`、截图与 console）。

### 15.1 环境与做法

本轮使用持久布局（`scripts/podish-env.sh`）：pinned SDK/crossgen 在 `$HOME/.podish/toolchain/browser-shared`（`verify` 通过，17712 文件），headscale/官方出口与临时状态在 `artifacts/tailnet`，Browser publish 在 `artifacts/browser-publish-profile`（共享内存审计 37/37）。镜像仍是 `artifacts/fixtures/browser-image/image.json`（1 层，1,108,398,080 B），未改原 blob。

`tests/tailnet/chrome-webview-exit-node.py` 复用 §14 的控制面/exit 选择路径，但改为：`StartAndroidDesktop` 启动完整 framework；追加一层诊断 overlay（init 探针脚本 + `ro.hw_timeout_multiplier=5` 的 build.prop 副本 + `com.android.webview` 与 `org.chromium.webview_shell` 两个 APK，后者取自同一 AOSP 构建的 Native profile，未重打包、未重签名）。探针以 init service 身份运行，跨 `/dev/kmsg` 报告；Browser 只有 **boot-profile** 发布（`--boot-profile`，即 `PODISH_BOOT_PROFILE`）才把 guest kmsg 转成 `[guest kmsg]` 日志，否则探针输出全部不可见——这一点在本轮排查中确认，非 boot-profile 构建下 console 里 0 条 guest 行。

### 15.2 已通过的部分

- 完整 framework 在 Browser 内 boot 完成：`sys.boot_completed=1`，约 167 s（同一 boot 内 `init.svc.netd=running`、`init.svc.zygote=running`）。
- Connectivity：`Ethernet CONNECTED`，`10.88.0.2/24`，`0.0.0.0/0 -> 10.88.0.1`，DNS `8.8.8.8`。
- **Exit 数据面在完整 framework 内成立**：选中已批准出口后，guest 自己的 `nc 1.1.1.1 80` 得到 `HTTP/1.1 301 Moved Permanently`（cloudflare），官方 daemon 记录 `netstack: forwarding incoming connection to 1.1.1.1:80`，`exitIpTx/exitIpRx` 非零。
- **同一次 boot 内的负对照**：杀掉隔离出口进程后，同一命令返回 `nc: Timeout`；另一次 boot 不选出口，同一命令同样超时，`noRoute=145`、`exitIpTx=exitIpRx=0`（fail-closed）。
- 两个 APK 被 PackageManager 正常扫描（`pm list packages -f` 给出 `com.android.webview` 与 `org.chromium.webview_shell`）。

### 15.3 阻塞点一：Browser boot 里没有 `webviewupdate` binder service

```text
WVU|Can't find service: webviewupdate
AM1|Status: ok
AM1|LaunchState: UNKNOWN (0)
AM1|Activity: org.chromium.webview_shell/.WebViewBrowserActivity
LOG1|E/AndroidRuntime( 1105): FATAL EXCEPTION: main
LOG1|E/AndroidRuntime( 1105): java.lang.RuntimeException: Unable to start activity ...: java.lang.UnsupportedOperationException
LOG1|E/AndroidRuntime( 1105): 	at android.webkit.WebViewFactory.getProvider(WebViewFactory.java:338)
LOG1|ERR1_COUNT=0
```

`service list` 中完全没有 `webviewupdate` 条目，因此 `WebViewFactory.getProvider()` 在选择 provider 之前即抛出；`net::ERR_*` 计数为 0 不是“网页成功”，而是**根本没有发起 URL 请求**（activity 在 `setWebContentsDebuggingEnabled` 阶段就崩掉，随后出现 `Application Error: org.chromium.webview_shell` 窗口）。`am start -W` 的 `Status: ok` 只代表 intent 被解析并拉起进程，不能作为网页打开的证据。

镜像内 `services.jar` 的 md5 与 Native profile 完全一致（`fc2ae7ce7af959fd380e7a816ea3a7c0`），其中确实含 `WebViewUpdateService`/`webviewupdate` 字符串，所以不是“overlay 装 APK 没被识别”这类表层问题；需要按该 AOSP 构建确认 SystemServer 注册该服务的条件，属于产品/runtime 侧工作。此前的 [Round 2 trim 记录](android13-aosp-round2-trim.md) 已记录过另一条同源失败（未 trim 的 Native 镜像上 WebView isolated renderer 在 `setresgid(99000)` 处 EPERM），本轮没有去抑制沙箱或身份处理。

### 15.4 阻塞点二：software display 路径 0 帧

整个 boot 期间 worker 的 `onFrame` 从未触发，canvas 截图为 962×542 的纯色空图（6 次采样一致）。framework 活着（Launcher3 是 focused app）、但 Browser 在这个配置下不呈现 guest 画面，因此**任何** guest UI 都无法作为视觉证据。硬件显示路径（`StartAndroidDesktopWithWebGpu`）需要独立 qualified 的 ANGLE/webgpu 模块目录，本轮 publish 中没有该目录，也没有在本轮重建它。

### 15.5 结论与后续

完整 framework + 选中出口的数据面已在本轮取得证据；WebView 打开真实站点这一项**未通过**，两个阻塞点（缺 `webviewupdate` binder service、无 guest 帧）都在产品/runtime 侧，且都不是 tailnet/DERP/WG/控制面语义问题，本轮没有为此改动任何产品代码。后续若继续，建议顺序：先让 Browser 完整 framework 呈现帧（否则无法验收任何 UI），再定位 `WebViewUpdateService` 在该镜像 boot 中未注册的原因，最后才是 WebView 的 isolated renderer 身份问题。

### 7.13 0 帧与 WebView provider 的根因：lite 镜像缺 Wayland HWC、产品移除了 webview feature（2026-12-10）

**结论：换 `browser-rootfs*.tar` 不能修好 0 帧，也不会有 WebView provider。** 三个可用 rootfs 都是同一个 `browser-lite` 产品的导出，启动都能到 `sys.boot_completed=1`（163.6–183.4 s），但 guest 画面永远不呈现；WebView provider 与该镜像的 `webviewupdate` binder 服务都因产品声明 feature 不可用而根本不会出现。两处都不属于 tailnet/exit 语义。

#### 变量隔离：`imageCache=off` 与 `fuseProfile=1`

`fuseProfile=1` 只把 `PODISH_FUSE_PROFILE=1` 传给 worker（[`worker-client.js`](../Podish.Browser/frontend/src/worker-client.js)），进而让 `BrowserExports.StartStoredImage` 把 `LogLevel` 从 `warn` 提到 `info`，并由 `FuseDevice` 保留 FUSE op 统计；它不改帧路径、不改 netmap/exit。`imageCache=off` 只关闭 worker 侧 OPFS 块缓存（`image-cache.js`）。**但它决定了能否看见 guest**：这些镜像的 `/dev/kmsg` transcript 由 `SyscallManager` 以 INFO 级转发，`warn` 级下整段 probe 输出被过滤，run 看起来"什么都没发生"。因此本节所有 guest 证据都用 `imageCache=off&fuseProfile=1`；`imageCache=off` 单独一次（620 s）只用于对照"看起来静默但同样 0 帧"。

#### 第 1 步：两镜像帧计数对照（同一 harness、同一 publish、串行）

`--display-only` 只做 `StartAndroidDesktop(image,24,80)` + `startRunLoop`：无 control session、无 relay、无出口选择、不装 WebView overlay。截图取自 canvas，`uniqueColors` 由页面在 97 像素步长的稀疏网格上统计。

| run | rootfs | tar 字节 | `boot_completed` | `onFrame` | 首帧 | canvas |
|---|---|---:|---:|---:|---|---|
| v3 `imageCache=off` | round2-out-v3 | 1,067,253,760 | 未观测（warn 级过滤） | **0**（620 s） | 无 | 962×542，2 色 = 纯黑 + 1px `#333` 边框 |
| v3 `+fuseProfile` | round2-out-v3 | 1,067,253,760 | 183.4 s | **0** | 无 | 同上 |
| v3 diag | round2-out-v3 | 1,067,253,760 | 163.6 s | **0** | 无 | 同上 |
| stage2 diag | stage2-out | 1,108,398,080 | 164.3 s | **0** | 无 | 同上 |
| webview diag | artifacts-secure2 | 1,051,453,440 | 174.0 s | **0** | 无 | 同上 |
| webview feature check | artifacts-secure2 | 1,051,453,440 | 159.4 s | **0** | 无 | 同上 |

三个 tar 的差异只有产品配置，不是"取错镜像"：v3 与 stage2 之间只差 5 个 `/vendor/lib64/hw/vulkan.*.so`（init/surfaceflinger/services.jar 的几 KiB 差异与 build.prop 的日期/host 差异来自同一条 `redroid_arm64_only` userdebug 构建线，间隔 2.5 h）；v3 与 webview 变体之间只差 16 个 NFC 路径和 framework.jar 263 B 等编译抖动，**没有任何 webview 路径新增**。所以 stage2→v3 的替换无法恢复帧；上一轮 §7.11/§7.12 的 `first Wayland shm frame 960x540` 来自**当时 prepared store 里额外注入的一层**，而不是这些 tar 自带的内容。

#### 0 帧的具体不满足条件

`/vendor/bin/gpu_config.sh` 末尾的门控：

```sh
if [ "$(getprop ro.boot.podish_wayland 0)" = "1" ] &&
   [ -f /vendor/lib64/hw/hwcomposer.podish.so ] &&
   [ -S /run/wayland-0 ] && ... then
    setprop ro.hardware.hwcomposer podish
fi
```

guest 实测（webview 变体，`imageCache=off&fuseProfile=1`，T+174 s 完成 boot）：

```text
WVB|HWC_PROP hwcomposer= gralloc=redroid egl=angle podish_wayland=1 gpu_mode=guest
WVB|HWC_FILES /vendor/lib64/hw/hwcomposer.redroid.so /vendor/lib64/hw/gralloc.podish.so
WVB|WAYLAND_SOCKET srwxr-xr-x 1 root root 0 2026-12-10 09:17 /run/wayland-0
WVB|HWC_TAG_LINES=0
WVB|SF_CHECK Service SurfaceFlinger: found
WVB|SF_SVC running bootanim=stopped
WVB|FOCUS   mCurrentFocus=null   mFocusedApp=ActivityRecord{... com.android.launcher3/.uioverrides.QuickstepLauncher} t4}
```

即：boot 参数 `androidboot.podish_wayland=1` 已下发、`/run/wayland-0` 已由 Browser 侧 virtual daemon 建好，但 **`/vendor/lib64/hw/hwcomposer.podish.so` 不存在**，于是 `ro.hardware.hwcomposer` 保持空、gralloc 回落到 `redroid`，SurfaceFlinger 绑到 stock `hwcomposer.redroid.so`（guest logcat 里只有 `hwcomposer: VSYNC event status:1/0`），没有任何进程向 `wl_shm` 提交 buffer。`PodishWaylandHwc` tag 的行数为 0（`android/hwc/wayland.c` 的 "Wayland connected"/"Wayland initialization failed" 一条都没出现），worker 的 `drawDesktop` 因此从未被调用，页面 `onFrame` 计数恒为 0。

离线字节扫描（把整个 rootfs blob 流式扫描一遍并映射回 index 条目）：`wayland-0` 只有 4 处命中，全在 `/vendor/bin/gpu_config.sh`；`PodishWaylandHwc` 与 `podish-wayland` 命中数为 0。三个 rootfs 都不含该 HAL；远端构建机的 5 个 `browser-rootfs.tar` 导出（含 `round2-nfc-out`、`stage2-out`、`webview-seccomp` 两版）用 `tar tf | grep hwcomposer` 也只有 `hwcomposer.redroid.so`。`hwcomposer.podish.so` 由 `android/build-wayland-hwc.sh` 用 API 33 NDK + AOSP `hardware/libhardware` 头文件在 out-of-tree 构建后注入（[`Podish.Browser/README.md`](../Podish.Browser/README.md)、[`android/README.md`](../android/README.md)），本机与构建机都没有该 `.so` 也未安装 NDK，本轮无法重建，所以**显示仍是坏的**，只是原因已收窄到一个文件。

#### 第 2 步：WebView provider / `webviewupdate` 为什么在任一镜像上都不存在

guest（webview 变体，同一次 boot）：

```text
WVB|WVU|Can't find service: webviewupdate
WVB|WV_TREE app=ls: /system/app/webview: No such file or directory ls: /system/product/app/webview: Invalid argument
WVB|WV_LIBS /system/lib64/libwebviewchromium_loader.so /system/lib64/libwebviewchromium_plat_support.so
```

镜像内容（三个 tar 一致）：没有 `webview.apk`（`/system/app/webview`、`/system/product/app/webview` 都不存在），也没有 `libwebviewchromium.so`，只有 loader/plat_support 两个 shim。framework 侧并不缺类：`framework.jar` 含 `android/webkit/WebView`、`WebViewFactory` 描述符（48/16 处），`services.jar` 含 `WebViewUpdateService` 与 `webviewupdate`（20/1 处）。

真正的不满足条件在 feature 解析：`/system/etc/permissions/android.software.webview.xml` 仍声明 `<feature name="android.software.webview"/>`，但产品层 `/vendor/etc/permissions/podish-browser-lite.xml` 声明：

```xml
<unavailable-feature name="android.software.webview" />
```

而 AOSP 13 的 SystemServer 只在 feature 可用时启动该服务（构建机源码 `frameworks/base/services/java/com/android/server/SystemServer.java:1354`）：

```java
// Tracks whether the updatable WebView is in a ready state and watches for update installs.
if (mPackageManager.hasSystemFeature(PackageManager.FEATURE_WEBVIEW)) {
    t.traceBegin("StartWebViewUpdateService");
    mWebViewUpdateService = mSystemServiceManager.startService(WebViewUpdateService.class);
    t.traceEnd();
}
```

guest 侧直接读 PackageManager 已确认这一点（同一次 boot）：`pm list features | grep -c -i webview` 得到 `WVB|FEATURE_COUNT 0`，即该 feature 在运行时完全不存在。因此 `webviewupdate` binder 从未 publish，`dumpsys webviewupdate` 只能是 `Can't find service`，`WebViewFactory.getProvider()` 在选择 provider 之前就抛异常——这与上一轮 §15.3 观察到的 `java.lang.UnsupportedOperationException at WebViewFactory.getProvider` 以及"append APK 也不注册"完全闭合：**问题不是 overlay 没被识别，而是这个产品起点就没有 webview feature**。同源 Native rootfs（`artifacts/fixtures/native-rootfs.tar`）里 `/system/product/app/webview/webview.apk`（含 oat/vdex）与 webview 权限文件都还在，说明正是 Browser profile 的 trim 移除了它们。

#### 第 3 步：为什么没有做 WebView 两站点验收

前置条件两条都不成立（无帧、无 provider），`am start` 只会重复测同一个缺失，因此不产出"网页已打开"的证据，也不做出口正负对照的 WebView 版本；出口数据面本身上一轮已实测（enabled 37 条 host forwarding / `exitFlows=12`，未选出口 `noRoute=145`、0 条转发），见 `artifacts/evidence/webview-tailnet/result.json`。本轮 `artifacts/evidence/webview-tailnet-v2/result.json` 记录 BLOCKED 与上述逐条证据。

#### 复现

```sh
. scripts/podish-env.sh
python3 tests/tailnet/chrome-webview-exit-node.py --display-only --display-grace 100 \
  --wwwroot artifacts/browser-publish/wwwroot --out "$PODISH_ARTIFACTS/evidence/frames-image-v3/d4-webview-image" \
  --android-image artifacts/fixtures/browser-image-webview/image.json \
  --query "imageCache=off&fuseProfile=1" --timeout 420
dotnet test Fiberish.Tests/Fiberish.Tests.csproj -c Release --filter "$F"   # 8 类定向过滤集，119/119
```

**后续若要真正通过该项验收**，需要两件事同时到位：(a) 用 `android/build-wayland-hwc.sh` 构建 `hwcomposer.podish.so` 并作为独立层注入 `/vendor/lib64/hw/`（或改用自带该 HAL 的硬件档 rootfs），先证明 `onFrame` 增长且 canvas 非纯色；(b) 换用未 trim 的 rootfs（自带 `webview.apk`/`libwebviewchromium.so`）且不声明 `android.software.webview` 不可用，确认 `dumpsys webviewupdate` 有输出，再谈站点与出口正负对照。

### 7.14 补上 Wayland HWC 与 WebView 缺口：出帧与 provider 修复，两站点仍卡在 renderer 沙箱身份（2026-12-10）

**结论：§7.13 的两个根因都已修好并复验。** `hwcomposer.podish.so` 在本机用 API 33 NDK + 远端 AOSP 头文件构建后以追加层注入，`gpu_config.sh` 门控通过，`onFrame` 首次触发并提交了 `960x540` 的 Wayland shm 帧；WebView 的 feature 与 provider 同时补齐后 `webviewupdate` binder 服务真实存在且 provider 有效。**但两站点验收仍未通过**：本镜像的 `webview_zygote` 无法把子进程切到 isolated gid，renderer 在 `Zygote.cpp:1828` abort；已打补丁的 Native 镜像 + strict 身份能力能过这一关，却仍因 renderer 通道身份不可信与 system_server abort 而没有绘制出页面。`am start` 的 `Status: timeout` 记录在案，未当作"网页已打开"。

#### HWC 构建（无需改脚本或源码）

| 项 | 值 |
|---|---|
| NDK | `/opt/homebrew/share/android-ndk`，r30 `30.0.16248370`，`toolchains/llvm/prebuilt/darwin-x86_64/bin/aarch64-linux-android33-clang` |
| AOSP 头文件 | `jiang@100.76.209.32:/home/jiang/aosp-build/source` 的 `hardware/libhardware/include`(1.2 M)、`system/core/libcutils/include`(176 K)、`system/core/libsystem/include`(72 K)，`scp` 到 `artifacts/fixtures/aosp-include/` |
| 源码改动 | 无：`android/hwc/hwcomposer.c`、`android/hwc/wayland.c`、`android/build-wayland-hwc.sh` 全部未改 |
| 产物 | 28,864 B，`sha256 c66e2955ce7261f81877acb55e02f7534f0d8438c3f3baf70e618c26556033c9` |
| 注入 | `vendor/lib64/hw/hwcomposer.podish.so`，`root:root 0644`（与同目录 `.so` 一致），作为**追加 overlay 层**进入新 store，原 blob 未改 |

`build-wayland-hwc.sh` 的第 2 个参数确实是"含 `hardware/libhardware/include` 的 AOSP 源码根"。第一次 `scp -r … libcutils/include <dest>/libcutils/` 因目标目录不存在被落成 `libcutils/cutils`，按要求**改目录布局而不是改脚本**（重排为 `libcutils/include/cutils`、`libsystem/include/system`）后一次构建通过，无编译错误、无告警。

#### 门控与出帧复验（`browser-image-v3`，`--display-only`，`imageCache=off&fuseProfile=1`）

```text
WVB|HWC_PROP hwcomposer=podish gralloc=redroid egl=angle podish_wayland=1 gpu_mode=guest
WVB|HWC_FILES /vendor/lib64/hw/gralloc.podish.so /vendor/lib64/hw/hwcomposer.podish.so /vendor/lib64/hw/hwcomposer.redroid.so
WVB|WAYLAND_SOCKET srw-rw---- 1 root graphics 0 2026-12-10 09:45 /run/wayland-0
```

| 指标 | 结果 |
|---|---|
| `onFrame` | 1 |
| 首帧 | T+143.9 s（`BOOT_COMPLETED` 在 T+167.6 s，因此首帧是 bootanim 收尾那一帧） |
| host 侧原文 | `[podish/android] first Wayland shm frame 960x540`（`console.log` 1 处） |
| 截图 | `hwc-display/first-frame.png` 全黑；`final.png` 为 `#DAD9E4` 纯色（`uniqueColors=1, mean=[218,217,228]`） |

**`onFrame` 只会报 1 次不是丢帧**：`worker-client.js` 的 `desktop-frame` 处理里 `onFrameCallback` 只在 `!desktopHasFrame` 时调用一次，之后每帧只做 `putImageData`。因此"帧计数=1"只能证明**首帧已呈现**，画面是否继续更新必须看 canvas 采样。为此 harness 增加了 5 s 一次的 `canvasSeries` 采样（`uniqueColors`/`mean`）。

**`HWC_TAG_LINES=0` 不能当作"HWC 未运行"**：同一时刻 `logcat -d | wc -l` 也是 0（`LOGCAT_LINES`），guest 的 log 环形缓冲在那个窗口是空的，所以 `PodishWaylandHwc` tag 计数为 0 与 HAL 是否加载无关。判定改用三件事：`ro.hardware.hwcomposer=podish`、`HWC_FILES` 含该 `.so`、`onFrame` 增长 + host 侧首帧原文。

browser-lite 的桌面内容本身是纯色（Launcher 没有壁纸/图标层）。同一 harness 换成 **Native 镜像**（`artifacts/fixtures/native-rootfs.tar`，同源 AOSP 构建）后，桌面是完整的：状态栏（时间 10:29、信号/电量）+ 底部任务栏（全部应用、Browser2、图库图标）+ 三键导航，见 `c-native-strict/site2-45s.png`。也就是说 Wayland 出帧链路确实在画东西，browser-lite 的纯色不是显示坏了。

#### WebView：feature 与 provider 必须同时补（两者缺一即失败）

| 改动 | 内容 |
|---|---|
| 产品权限 | 覆盖 `/vendor/etc/permissions/podish-browser-lite.xml`，只删 `unavailable-feature name="android.software.webview"` 一行（脚本断言"恰好删掉 1 行"，其余 7 条 `unavailable-feature` 原样保留） |
| provider | `android/extract-webview-provider.py` 从 `native-rootfs.tar` 流式取 7 个成员：`system/product/app/webview/{webview.apk,oat/arm64/webview.{odex,vdex}}`、`system/product/app/Browser2/{Browser2.apk,oat/arm64/Browser2.{odex,vdex}}`、`system/etc/permissions/android.software.webview.xml`，并写 `provenance.json`（含源 tar 的 SHA-256 与逐成员哈希） |

guest 复验（`b-singleproc`）：

```text
WVB|WVU|Current WebView Update Service state
WVB|WVU|  Current WebView package (name, version): (com.android.webview, 109.0.5414.123)
WVB|WVU|  Number of relros started: 1 / finished: 1
WVB|WVU|  Preferred WebView package (name, version): (com.android.webview, 109.0.5414.123)
WVB|FEATURE_COUNT 1 ALL_FEATURES=37
WVB|FEATURE|feature:android.software.webview
WVB|PKG|package:/system/product/app/webview/webview.apk=com.android.webview
WVB|PKG|package:/system/product/app/Browser2/Browser2.apk=org.chromium.webview_shell
WVB|OAT webview=webview.odex webview.vdex  browser2=Browser2.odex Browser2.vdex
```

叠加层顺序与覆盖语义：追加层在 `image.json` 的 `Layers` 末尾，guest 解析同名路径时后层覆盖前层；同一层里 `system/build.prop`（`ro.hw_timeout_multiplier=5`，实测 `PROBE_START … multiplier=5`）与本次的 `vendor/etc/permissions/podish-browser-lite.xml` 都按预期生效，而 `hwtimeout`/`ro.build.type` 等其余行来自原层，未被重写（`base_file()` 只读取镜像自带层作为底稿）。门控脚本 `gpu_config.sh` 与产品代码一行未改。

#### 为什么两站点仍未打开（3 个配置都失败，逐条留证）

1. **`browser-image-v3`（多进程 WebView，默认）**：renderer 由 `webview_zygote`（非 root）fork，`setresgid(99000)` 返回 EPERM，AOSP 在 `com_android_internal_os_Zygote.cpp:1828` abort：
   `Abort message: 'JNI FatalError called: (com.android.webview:sandboxed_process0:…) setresgid(99000) failed: Operation not permitted'`。
   Podish 的委派路径要求 `StrictIdentityCapabilities` **且**线程 seccomp 链能证明 identity range（`DelegatedIdentityIdsAllowed`，`% 100000 ∈ 90000..99999`）。该镜像的 AOSP 源码树里 `SetUpSeccompFilter` 位于 `setresgid` **之后**（`frameworks/base/core/jni/com_android_internal_os_Zygote.cpp:1827/1837`），即 docs/android13-game-compatibility-followup.md 记录的补丁 `0005-install-child-zygote-identity-filter-early` 没进这棵源码树，所以非 root 的 `webview_zygote` 拿不到约束，直接 EPERM。
   主机侧对照单元探针（临时，已删除）：EUID 0 时 `SysSetResGid(99000)` 在默认 / `androidServices` / `strictIdentityCapabilities` 三种配置下都返回 0，说明策略没有"一刀切禁止 99000"，问题只在"非 root + 无 identity-range 约束"这条路径。
2. **`native-rootfs.tar` + `PODISH_ANDROID_STRICT_IDENTITY_CAPS=1`（已打补丁的镜像 + 严格身份能力）**：`setresgid` 不再失败（renderer 身份这关过了），应用进程 `u0a47` 正常起来并向 `ConnectivityService` 申请了网络，但页面仍不绘制，并出现两类新错误：
   - `F/libc (247): Fatal signal 6 (SIGABRT) in tid 261 (pool-123-thread)`：system_server 在 `/system` 上被 abort，`dumpsys`/`cmd activity` 随后 `Broken pipe (32)`；
   - Chromium 侧刷屏 `E/webview_service: untrusted uid 4294967295 on other end of socket` / `adb socket is not trusted`：`SO_PEERCRED` 仿真对端 uid 得到 `-1`，renderer/broker 通道身份不可信。
3. **`cmd webviewupdate enable-multiprocess false`（单进程回退）**：命令返回 `Success`，但同一 boot 内 `dumpsys webviewupdate` 仍报 `Multiprocess enabled: true`，运行期拿不到单进程模式，因此这条回退也没有用上。

`am start -W` 在三个配置里都是 `Status: timeout`（`WaitTime` 51.6–52.4 s），页面没有加载；`ERR1_COUNT=0` 只说明没有 Chromium 网络错误，不说明加载成功。截图看到的是 WebView 启动图（`site1-45s.png`：白底 + 绿色 Android 图标），不是网页。

#### 出口正负对照（guest 数据面，与 WebView 无关）

同一 Native 镜像、同一 harness，只改"是否显式选出口"：

| run | 模式 | 出口节点日志 | guest 侧 |
|---|---|---|---|
| `c-native-strict` | enabled（选中 `podish-official-exit`，publicKey `nodekey:07d7…`） | `netstack: forwarding incoming connection to <IP>:443/:80` 多条 | `nc 1.1.1.1 80` 有 HTTP 响应 |
| `d-no-exit` | disabled（不选出口） | 新增 0 条 forwarding | 同一 `nc`/站点请求失败 |

服务端旁证不依赖截图：`tests/tailnet/official-echo` 的 tsnet 节点在同一进程里多开一个 `:8080` HTTP handler（`tests/tailnet/official-echo/peer.go`），guest 用 `toybox nc` 发 `GET /shell?from=guest-shell` + `User-Agent: podish-guest-probe`，fixture 侧打印 `HTTP_RX method=… uri=… ua=… remote=…`。这条证据证明"guest 的 HTTP 真的经 tailnet 到达我们自己的服务端"，且这条请求**不可能**由页面/截图伪造。

#### 复现

```sh
. scripts/podish-env.sh
# 1) 头文件（只需一次）
mkdir -p artifacts/fixtures/aosp-include/{hardware/libhardware,system/core/libcutils,system/core/libsystem}
scp -r jiang@100.76.209.32:/home/jiang/aosp-build/source/hardware/libhardware/include \
    artifacts/fixtures/aosp-include/hardware/libhardware/
scp -r jiang@100.76.209.32:/home/jiang/aosp-build/source/system/core/libcutils/include \
    artifacts/fixtures/aosp-include/system/core/libcutils/
scp -r jiang@100.76.209.32:/home/jiang/aosp-build/source/system/core/libsystem/include \
    artifacts/fixtures/aosp-include/system/core/libsystem/
# 2) HAL
android/build-wayland-hwc.sh /opt/homebrew/share/android-ndk artifacts/fixtures/aosp-include artifacts/build/hwc
# 3) provider（从同源 Native 导出取）
python3 android/extract-webview-provider.py artifacts/fixtures/native-rootfs.tar \
    artifacts/fixtures/webview-provider
# 4) 出帧 + 门控
python3 tests/tailnet/chrome-webview-exit-node.py --display-only --display-grace 60 \
  --wwwroot artifacts/browser-publish/wwwroot --out "$PODISH_ARTIFACTS/evidence/webview-tailnet-v3/hwc-display" \
  --android-image artifacts/fixtures/browser-image-v3/image.json \
  --query "imageCache=off&fuseProfile=1" --timeout 600
# 5) WebView feature/provider + 站点（会停在 renderer 沙箱，见上）
python3 tests/tailnet/chrome-webview-exit-node.py --mode enabled --with-webview --exit-stable-id 1 \
  --peer-url "http://100.64.0.9:8080/peer?from=webview" \
  --wwwroot artifacts/browser-publish/wwwroot --out "$PODISH_ARTIFACTS/evidence/webview-tailnet-v3/b-singleproc" \
  --android-image artifacts/fixtures/browser-image-v3/image.json \
  --query "imageCache=off&fuseProfile=1" --host-log "$PODISH_TAILNET_DIR/official-peer/exit-daemon.log" \
  --exit-pid-file "$PODISH_TAILNET_DIR/official-peer/exit-daemon.pid" --timeout 1300
F='FullyQualifiedName~PrivateEgressNatTests|FullyQualifiedName~NetControlPlaneTests|FullyQualifiedName~ContainerRuntimeServiceDnsTests|FullyQualifiedName~NetstackSocketOptionTests|FullyQualifiedName~TunnelNetstackTests|FullyQualifiedName~BrowserSchedulerIrqTests|FullyQualifiedName~PosixTimerTests|FullyQualifiedName~VirtualFDsTests'
dotnet test Fiberish.Tests/Fiberish.Tests.csproj -c Release --filter "$F"   # 119/119
```

**下一步（未完成项）**：(a) 用带 `0005-install-child-zygote-identity-filter-early` 的源码重新导出 browser 档 rootfs（或在可信宿主对 Browser 显式开 `PODISH_ANDROID_STRICT_IDENTITY_CAPS=1` 并确认该镜像同样带补丁），先让 `webview_zygote` 能 specialization；(b) 修 `SO_PEERCRED` 对端 uid 返回 `-1`（`untrusted uid 4294967295`）与 Native 镜像上 system_server `pool-*` 线程的 SIGABRT，renderer/broker 通道建立后才有页面；(c) 两者就位后再跑 `https://example.com/` + `https://www.google.com/` 的两站点与出口正负对照。

## 16. SO_PEERCRED 对端凭据与 WebView child Zygote 的下一层阻塞（2026-12-10）

本节关闭 §15 的 (b) 中可关闭的一半：`SO_PEERCRED` 现在按内核语义回答对端凭据，
`untrusted uid 4294967295` 噪声消失；并给出 WebView renderer 真正停住的那一步
（child Zygote 的 `capset`），以及为什么本地两档镜像都不可能通过它。
证据目录 `artifacts/evidence/webview-tailnet-v4/`。

### 16.1 内核语义（先核对再改）

`net/unix/af_unix.c`（v5.15 与 v6.6 的 `init_peercred`/`copy_peercred` 调用点一致）只有三处写入对端凭据：

| 位置 | 行为 |
|---|---|
| `unix_listen()` | `init_peercred(sk)`，注释原文 "set credentials so connect can copy them" |
| `unix_stream_connect()` | 对新连接 `init_peercred(newsk)`（= 发起 connect 的任务），并对客户端 `copy_peercred(sk, other)`（= **监听方**在 listen 时锁定的凭据） |
| `unix_socketpair()` | 两端都 `init_peercred()` |

`SO_PEERCRED` 在 `net/core/sock.c` 读 `sk->sk_peer_cred`，经 `cred_to_ucred()` 输出；
`sk_peer_cred == NULL` 时是 `pid=0, uid=-1, gid=-1`。**创建 socket 时不写对端凭据**，
所以"未连接时回退到创建者凭据"不是内核行为；把创建者/调用方身份冒充对端会掩盖真实
的 sock 关系。修复因此只补三条真实路径：

| 改动 | 文件 |
|---|---|
| connect 双向记录：accepted 侧记连接任务，客户端 `copy_peercred` 监听方 | `Fiberish.Core/VFS/UnixSocketInode.cs`（`ConnectAsync`） |
| `Listen(backlog, listenerCredentials)` 在 listen 时锁定凭据，`ISocketEndpointOps.Listen` 传入任务身份 | `Fiberish.Core/VFS/UnixSocketInode.cs` |
| `socketpair()` 两端写入当前任务 | `Fiberish.Core/Syscalls/SyscallHandlers.Socket.cs` |
| 虚拟守护进程监听器带自身任务凭据 | `Fiberish.Core/Core/VirtualDaemonRuntime.cs` |
| `SO_PEERCRED` 按 `sizeof(struct ucred)` 截断而不是 `EINVAL`，字段仍是 little-endian int32 | `Fiberish.Core/VFS/UnixSocketInode.cs` |

这 4 条测试都运行在 Fiberish 唯一隐式的 pid/user namespace 里：没有 pid namespace、
没有 user namespace，第二个进程只是同一 namespace 下的另一个 `Process`/地址空间。因此
它们证明的是**同 namespace 的跨进程行为**，**不**证明跨 namespace 的 ABI；`SO_PEERCRED`
里的 `from_kuid_munged(current_user_ns(), …)` 与 `pid_vnr()` 换算**未实现、未验证**
（见 `UnixSocketInode.cs` 的同一注释）。加入 namespace 时必须同时补换算和对应测试。

单测（`Fiberish.Tests/Syscalls/SocketSyscallTests.cs`，`FullyQualifiedName~SoPeerCred`）：
`socketpair` 两端、无对端 socket（0/-1/-1 与 12/8/64 字节长度处理）、connect 前后的双向
与"connect 后再改身份不回溯"、第二个进程（独立地址空间、uid 10447）连接时 accepted 侧
报 10447 而客户端报监听方。把 `Fiberish.Core` 的改动 `git stash` 掉后同这 4 条全部失败
（`Assert.Equal() Failure: Expected: UnixCredentials { Pid = 100, Uid = 2000, Gid = 2000 } Actual: null` 等），
说明它们确实固定了本次语义。

### 16.2 `untrusted uid` 到底是谁在报

字符串归属可定位：`artifacts/fixtures/native-rootfs.tar` 内
`system/apex/com.android.adbd/lib64/libadbconnection_client.so` 同时含
`untrusted uid `、` on other end of socket`、`adb socket is not trusted, aborting connection`、
`getpwnam`、`shell`。即 Android 13 的 `packages/modules/adb/libs/adbconnection/adbconnection_client.cpp`：
应用进程连 adbd 的 jdwp 控制 socket，用 `SO_PEERCRED` 校验对端是否为 shell uid。
它**不是** Chromium 的 mojo 通道，`-1` 只会中止这次 JDWP 交接。上一轮把它当成
"renderer/broker 通道身份不可信"是过度解读；本节把它按真实调用点归类。

实测对照（同一镜像、同一 harness，guest logcat 过滤原文计数）：

| run | `untrusted uid` | `adb socket is not trusted` |
|---|---:|---:|
| `webview-tailnet-v3/c-native-strict`（修复前） | 19 | 19 |
| `webview-tailnet-v4/a-native-strict`（修复后） | 0 | 0 |

### 16.3 WebView renderer 的下一层阻塞：child Zygote 的 `capset`

`a-native-strict`（`native-image` + `--with-webview` + 选中出口 + `strictIdentityCaps=1`）
里两个站点仍然打不开，但失败链现在是完整的、且不再有身份噪声：

```text
W/cr_ChildProcessConn( 1916): Fallback to ComponentInfo{com.android.webview/org.chromium.content.app.SandboxedProcessService1}
E/ActivityManager(  245): Failure starting process com.android.webview:sandboxed_process0:...SandboxedProcessService0:0
F/zygote64( 2183): JNI FatalError called: (webview_zygote) frameworks/base/core/jni/com_android_internal_os_Zygote.cpp:710:
    capset(perm=1c0, eff=1c0, inh=1c0) failed: Operation not permitted
I/ActivityManager(  245): Force stopping org.chromium.webview_shell appid=99000 user=0: start failure
E/ZygoteProcess(  245): Failed to connect to Zygote through socket com.android.internal.os.WebViewZygoteInit/cf450ac3-...
E/WebViewZygote(  245): Error connecting to webview zygote: android.os.ZygoteStartFailedEx: Error connecting to zygote
WVB|AM1|Status: timeout          WVB|AM1|WaitTime: 51533
```

`0x1c0` 正是 AOSP `CalculateCapabilities` 为 child Zygote 申请的 `CAP_SETGID|CAP_SETUID|CAP_SETPCAP`。
本地用同一套 `CredentialService` 复现了四种组合（临时探针，已删除）：

| 进程身份 | 严格档 | `CapPermitted[0]` | `capset(1c0,1c0,1c0)` |
|---|---|---:|---:|
| root（init，`androidServices`） | 关 | `0x00200120` | -1 (EPERM) |
| root（init，`androidServices`） | 开 | `0x002001E0` | 0 |
| uid 1053（KEEPCAPS 离根后） | 关 | `0x002001E0` | 0 |
| uid 1053（KEEPCAPS 离根后） | 开 | `0x00200120` | -1 (EPERM) |

严格档下 root→非 root 的 transition 只有在已安装 identity-range 过滤器链时才把
SETUID/SETGID 留在 permitted（`CredentialService.Commit` 的第一个分支），否则清掉：
这正是 docs/android13-webview-sandbox-seccomp.md 记录的设计，而它要求的
`0005-install-child-zygote-identity-filter-early` **不在这两棵本地镜像里**：

```text
shasum -a 256 artifacts/fixtures/native-rootfs.tar
359acc83e6913313e98d332c467f230c59b20a35403ce0d2c74d5cc52797d0fe   # 文档里严格档镜像是 5e58e5a4…
LC_ALL=C grep -a -c "Podish: child Zygote identity policy installed" native-rootfs.tar   -> 0
LC_ALL=C grep -a -c "Could not install early child Zygote"            native-rootfs.tar   -> 0
LC_ALL=C grep -a -c "capset(perm="                                    native-rootfs.tar   -> 1   # 检索本身有效
```

也就是说：**native 档与 browser 档都缺 0005**。两档的失败点正好互补，与上面的矩阵一致：
`b-singleproc` 记录到的是 `AndroidRuntime: Abort message ... Zygote.cpp:1828
setresgid(99000) failed`，即 capset 已通过、死在标识切换（对应矩阵里"未开严格档、identity
位留在 permitted"那一行）；native 档在严格档下死在更早的 capset。两种表现都只由
"0005 是否在镜像里"决定。§15 记录的 `5e58e5a4…` 镜像不在 `artifacts/fixtures/`。

Browser 侧的严格档开关此前根本没有通路（`PODISH_ANDROID_STRICT_IDENTITY_CAPS` 只在
Native CLI 的宿主环境里读）。本节按既有 `fuseProfile=1` 的同一种模式补上：
页面参数 `strictIdentityCaps=1` → worker `withEnvironmentVariable('PODISH_ANDROID_STRICT_IDENTITY_CAPS','1')`，
并在 `ContainerRuntimeService` 记录解析结果。

初始化器这一侧同时要求 `request.EnableAndroidBinder` 与宿主环境变量（两者都在
`ContainerRuntimeService` 的合取里），`CredentialService` 里那层
`androidServices && strictIdentityCapabilities` 保持不变；测试
`AndroidIdentityDelegationTests.DelegationRequiresBothTheBinderAndTheEnvironmentOptIn`
固定"Binder 关闭 + env=1 → 不开启"。

这是一条 **page-level opt-in（`?strictIdentityCaps=1`）**，不是"只有宿主能打开"的开关：
参数来自 `globalThis.location.search`（`Podish.Browser/frontend/src/worker-client.js`），
任何能给页面加 query 的一方都能替**该访客自己的 guest** 打开它。它不授予宿主权限、
不影响其他访客，但当前没有 UI 提示——**一条链接就能静默改变凭据档位**，这是已知的
残余风险。Native 档仍是宿主环境变量，两者语义不同，不要互相套用。实测原文：

```text
Android identity delegation: strictIdentityCapabilities=True
```

`d-native-strict-retry` 与本轮所有 native run 都是这条通路下的结果，仍停在 16.3 的 capset，
即 **缺 0005 是唯一剩余的前置**；开关本身已可验证。

### 16.4 出口数据面正负对照（同一镜像、同一 URL、只改是否选出口）

| run | 出口选择 | 出口日志 forwarding | `exitFlows` | `exitIpTx/Rx` | guest `nc 1.1.1.1 80` | guest `nc 100.64.0.9:8080` |
|---|---|---:|---:|---|---|---|
| `a-native-strict` | 选中 `podish-official-exit`（StableID 1） | 49 条 | 1 | 263 / 119 | `HTTP/1.1 301 Moved Permanently`（RC=0） | `HTTP/1.0 200 OK` + fixture 页（RC=0） |
| `c-native-strict-no-exit` | 未选 | 0 条 | 0 | 0 / 0，`noRoute=192` | `nc: Timeout`（RC=1） | `HTTP/1.0 200 OK`（RC=0） |
| `d-native-strict-retry` | 选中 | 43 条 | 1 | 229 / 113 | RC=0 | RC=0 |

服务端旁证（`tests/tailnet/official-echo/peer.go` 的 `:8080` handler，请求行原文）：

```text
2026/12/10 20:25:42 HTTP_RX method=GET uri="/shell?from=guest-shell" host="100.64.0.9" ua="podish-guest-probe" remote=100.64.0.14:49312
```

这条请求来自 guest 的 `toybox nc`，**不是 WebView**：WebView 自身还没走到发请求那一步，
所以 §15 要求的"由 WebView 发出、服务端记录 UA"仍不成立，本节不拿它冒充。

### 16.5 截图与日志（不是"am start 成功"当网页打开）

`a-native-strict`：`frames=1`（`onFrame` 只回调一次），`canvasSeries` 的 `uniqueColors`
在 34–49 之间、`mean≈[254,255,254]`；`site1-45s.png` 的内容是白底加绿色 Android
机器人图标——WebView 的启动图，不是 example.com 的页面。`ERR1_COUNT=ERR2_COUNT=ERR3_COUNT=0`
只说明没有 `net::ERR_*`，不说明加载成功（与 §15 同一条告警）。

### 16.6 回归

- `.NET` 原 8 类定向集 **119/119 PASS**；加 `AndroidDeviceConfigTests`、
  `AndroidBrowserBootPropertiesTests` 后 **152/152 PASS**（均 0 skipped）。
- 本次改动面（socket/VFS/守护进程）加跑
  `SocketSyscallTests|VFS.NetworkTests|VirtualDaemonTests|NetControlPlaneTests|CapabilityBoundingSetTests|SeccompTests`
  **190/190 PASS**。
- Rust / 前端 / Native 实机 `tests/android/native-private-network.py` 本轮未跑：
  该脚本要求的 `--compositor`（PodishCompositor framework 可执行文件）、`--angle-dir`、
  预置 `--fixture`（含 `android-trial/`）在本环境都不存在，且它不是本次改动面
  （无 socket 身份路径）的必要证据。

### 16.7 复现

```sh
. scripts/podish-env.sh
python3 Podish.Browser/scripts/shared_toolchain.py --root "$HOME/.podish/toolchain/browser-shared" \
  --jobs 4 publish --out "$PODISH_ARTIFACTS/browser-publish-v4t"
tests/tailnet/start-headscale.sh
GODEBUG=x509usefallbackroots=1 TS_NO_LOGS_NO_SUPPORT=true \
  "$PODISH_TAILNET_DIR/official-peer/tsnet-peer" > "$PODISH_TAILNET_DIR/official-peer/tsnet-final-v4.log" 2>&1 &
tests/tailnet/official-exit/start.sh
python3 tests/tailnet/chrome-webview-exit-node.py --mode enabled --with-webview --exit-stable-id 1 \
  --peer-url "http://100.64.0.9:8080/webview?from=webview" \
  --wwwroot "$PODISH_ARTIFACTS/browser-publish-v4t/wwwroot" \
  --out "$PODISH_ARTIFACTS/evidence/webview-tailnet-v4/d-native-strict-retry" \
  --android-image artifacts/fixtures/native-image/image.json \
  --query "imageCache=off&fuseProfile=1&strictIdentityCaps=1" \
  --host-log "$PODISH_TAILNET_DIR/official-peer/exit-daemon.log" \
  --exit-pid-file "$PODISH_TAILNET_DIR/official-peer/exit-daemon.pid" --timeout 1300
```

**未完成项**：两站点经 WebView 打开（前置是带 `0005` 的镜像：文档里的
`5e58e5a4…` Native rootfs 或重构建的 browser 档；本节已把开关、provider、HWC、
出口与负对照都备齐，只差镜像）；由 WebView 自身发起并落到 fixture `:8080` 的请求；
`am start -W` 的 `Status: ok`；system_server 在本轮仍出现 `Fatal signal 6`（多进程
renderer 启动失败后的连带 abort），未单独定位。

## 17. 带 0005 的镜像：child Zygote 已通过，公网 HTTPS 出现分档差异（2026-12-11）

§16 把唯一剩余前置指到 `0005-install-child-zygote-identity-filter-early`。本节用带该补丁的
镜像重跑，确认 **0005 生效、WebView renderer 可以启动、WebView 自己发出的 HTTP 经 tailnet
落到 fixture**；同时把公网 HTTPS 的新现象如实记录：browser 档能显示 example.com 正文，
native 档同一 URL 仍报 `ERR_SOCKET_NOT_CONNECTED`，google 在本环境的出口网络上不可达。
证据目录 `artifacts/evidence/webview-tailnet-v5/`（原始运行产物）；
精选证据与索引已归档在 [`docs/tailnet-verification-evidence/`](tailnet-verification-evidence/README.md)，
包含 example.com 正文、apple.com 导航、白页反例、`:80` marker 与服务端 UA 摘录、
无出口负对照。

### 17.1 镜像身份与 0005 标记

| tar | 字节 | SHA-256 | 文档记录 |
|---|---:|---|---|
| `native-rootfs-0005.tar` | 1,219,522,560 | `5e58e5a42c1fa471eb8d71a71387ecaf97186285d61faab8350d9f61a90b0765` | 与 `docs/android13-webview-sandbox-seccomp.md` 一致 |
| `browser-rootfs-webview.tar` | 1,051,453,440 | `fc9f63396f9f865fa5d03e7d9d3a400e26e09fb7c00efc5f1f6cecb7aabc8b96` | 与 `browser-image-webview/image.json` 一致 |

两档都用同一组三条补丁字符串加一条对照字符串检查（`LC_ALL=C grep -a -c`，串行读取整个 tar）：

| tar | `Podish: child Zygote identity policy installed` | `Could not install early child Zygote` | `Invalid child Zygote isolated UID range` | 对照 `capset(perm=` |
|---|---:|---:|---:|---:|
| native | 1 | 1 | 1 | 1 |
| browser | 1 | 1 | 1 | 1 |

结论：**两档都带 0005**，来自同一次 `artifacts-secure2` 构建，不是只给 native 打补丁。
（对照串确认检索路径本身有效，避免把"没搜到"当成"没打补丁"。）

据 tar 生成的 store：`native-image-0005/image.json`（blob=`5e58e5a4…`，4109 个索引项）与
`browser-image-webview-0005/image.json`（blob=`fc9f6339…`，4016 个索引项）；原 tar 未被改写。
WebView provider 由 `android/extract-webview-provider.py` 从同一 0005 tar 重新抽出，
经 overlay 层注入（`--webview-provider artifacts/fixtures/webview-provider-0005`），
与 §15/§16 同法。

### 17.2 0005 生效的直接证据

`d-native`/`f-native` 与 `d-browser` 的 guest logcat 中，§16.3 那条致命链不再出现：

```text
grep -c "capset\|Identity policy\|FatalError\|setresgid"  f-native-0005-exit.log  -> 0
grep -c "capset\|Identity policy\|FatalError\|setresgid"  d-browser-0005-exit.log  -> 0
```

取而代之的是真实的 renderer 启动与页面提交：

```text
I/ActivityManager( 242): Start proc 2053:com.android.webview:sandboxed_process0:org.chromium.content.app.SandboxedProcessService0:0/u0ai9000
I/cr_LibraryLoader( 2053): Successfully loaded native library
I/ActivityTaskManager( 242): Displayed org.chromium.webview_shell/.WebViewBrowserActivity: +16s110ms
I/ActivityTaskManager( 242): Displayed org.chromium.webview_shell/.WebViewBrowserActivity: +2s997ms
```

`dumpsys webviewupdate`（两档相同）：

```text
Current WebView package (name, version): (com.android.webview, 109.0.5414.123)
Preferred WebView package (name, version): (com.android.webview, 109.0.5414.123)
```

### 17.3 `am start -W` 原文

首次冷启动要 ~112 s 才能 Displayed，超过 `am start -W` 的固定预算（本例 52 s），所以
冷启动那次只会得到 `Status: timeout`。诊断层因此先做一次 `about:blank` 预热（见 17.7），
把计时启动变成 WARM 后再逐站点测：

**browser 档（`d-browser-0005-exit`）**

```text
AM1|Starting: Intent { act=android.intent.action.VIEW dat=https://example.com/... }
AM1|Status: ok
AM1|LaunchState: WARM
AM1|TotalTime: 8657
AM2|Starting: Intent { act=android.intent.action.VIEW dat=https://www.google.com/... }
AM2|Status: ok
AM2|LaunchState: WARM
AM2|TotalTime: 3016
AM3|Starting: Intent { act=android.intent.action.VIEW dat=http://100.64.0.9:8080/... }
AM3|Status: ok
AM3|LaunchState: WARM
AM3|TotalTime: 3232
```

**native 档（`f-native-0005-exit`）**

```text
AM1|Status: ok
AM1|LaunchState: WARM
AM1|TotalTime: 16110
AM2|Status: ok
AM3|Status: ok
```

`Status: ok` 只说明 Activity 启动完成，**不能**当页面打开成功；下面的截图与正文才是判据。

### 17.4 截图与内容

| run | 站点 | 截图 | `uniqueColors` | 均值 | 实际内容 |
|---|---|---|---:|---|---|
| `d-browser-0005-exit` | example.com | `site1-45s.png` | 555 | [240,239,240] | **example.com 正文**："This domain is for use in documentation examples without needing permission. This is not a service; avoid relying on it for testing and monitoring purposes." |
| `d-browser-0005-exit` | google.com | `site2-45s.png` | 885 | [239,239,239] | `Webpage not available` / `net::ERR_CONNECTION_CLOSED` |
| `d-browser-0005-exit` | peer `:8080` | `site3-50s.png` | 555 | [238,238,239] | **fixture 页正文**："podish tailnet fixture / request received" |
| `f-native-0005-exit` | example.com | `site1-75s.png` | 1273 | [239,239,239] | `Webpage not available` / `net::ERR_SOCKET_NOT_CONNECTED` |
| `f-native-0005-exit` | google.com | `site2-45s.png` | 1285 | [239,239,239] | `net::ERR_CONNECTION_CLOSED` |
| `f-native-0005-exit` | peer `:8080` | `site3-50s.png` | 956 | [238,238,239] | **fixture 页正文**（同上） |
| `b-native-0005-no-exit` | example.com | `site1-75s.png` | 1273 | [239,239,239] | `net::ERR_NAME_NOT_RESOLVED` |
| `b-native-0005-no-exit` | peer `:8080` | `site3-50s.png` | 955 | [238,238,239] | **fixture 页正文**（tailnet 内不依赖出口） |
| `g-native-0005-diag` | example.com（首次） | `site1-75s.png` | 1273 | [239,239,239] | `net::ERR_SSL_PROTOCOL_ERROR` |
| `g-native-0005-diag` | example.com（同 boot 重试） | `retry-30s.png` | 956 | [238,238,239] | **example.com 正文**（同上三段文字） |
| `g-native-0005-diag` | `http://172.66.147.243/` | `iphttp-30s.png` | 955 | [238,238,239] | Cloudflare `error code: 1003`（第三方 IP 字面量；只说明明文页能渲染，**不用于归因 TLS**，受控对照见 17.13） |

启动图是白底加绿色机器人，`site1-20s.png`（native，unique 2131）仍是它；正文页的
`uniqueColors` 更低但含成段文字，肉眼可直接区分。裸色/空白的判据是同尺寸纯色块的
unique 值为 1–2，以上截图都远高于此。

### 17.5 出口日志与 WebView 自发的 tailnet 请求

同一 URL、同一出口（StableID 1，`podish-official-exit`）下，出口端记录到 WebView 进程
发起的连接：

```text
2026/12/10 23:32:41 TCP ForwarderRequest: 100.64.0.20:49311 -> 172.66.147.243:443
2026/12/10 23:32:41 netstack: forwarding incoming connection to 172.66.147.243:443
2026/12/10 23:58:58 TCP ForwarderRequest: 100.64.0.21:49326 -> 172.66.147.243:443
2026/12/10 23:58:58 netstack: forwarding incoming connection to 172.66.147.243:443
```

`172.66.147.243` 是 guest 解析 example.com 得到的真实 Cloudflare 地址（见 17.6 的 curl 对照）。
google 的 guest 侧答案是 `174.132.167.252` / `185.45.5.35`，出口只转发到这两个被污染的地址，
**不是** Google 的真实 IP：

```text
2026/12/10 23:32:38 netstack: forwarding incoming connection to 174.132.167.252:443
2026/12/10 23:57:14 netstack: forwarding incoming connection to 185.45.5.35:443
```

WebView 自己发出的 tailnet HTTP（不是 shell 探针）在 fixture 服务端的原文，UA 带 `; wv`：

```text
2026/12/10 23:34:46 HTTP_RX method=GET uri="/webview?from=webview" host="100.64.0.9:8080" \
  ua="Mozilla/5.0 (Linux; Android 13; redroid13_arm64_only Build/TQ3A.230805.001.S1; wv) \
  AppleWebKit/537.36 (KHTML, like Gecko) Version/4.0 Chrome/109.0.5414.123 Safari/537.36" \
  remote=100.64.0.20:49323
2026/12/11 00:01:15 HTTP_RX method=GET uri="/webview?from=webview" host="100.64.0.9:8080" \
  ua="Mozilla/5.0 (Linux; Android 13; redroid13_arm64_only ...; wv) ... Chrome/109.0.5414.123 ..." \
  remote=100.64.0.21:49348
```

同一次运行里 shell 探针的请求 UA 是 `podish-guest-probe`，两者可区分。这完成了 §15 起
一直缺的"WebView 的 HTTP 经 tailnet 出去"的独立证据。

### 17.6 为什么 google 打不开：出口所在网络不可达（环境，不是 0005）

guest 的 DNS 走 `8.8.8.8:53` 经出口，但在本环境返回被污染/改写的答案：

```text
guest: ping www.google.com -> 174.132.167.252, 185.45.5.35（两次运行不同）
host : dig @8.8.8.8 www.google.com A -> 174.132.167.252
```

出口主机本身也到不了 Google，与解析无关：

```text
curl https://www.google.com/            -> curl: (35) Recv failure: Connection reset by peer, http=000, ip=31.13.92.37
curl --resolve www.google.com:443:142.250.66.100  -> http=000
curl --resolve www.google.com:443:216.58.200.46   -> http=000
curl https://example.com/               -> http=200, ip=172.66.147.243
curl --resolve example.com:443:172.66.147.243 -> http=200
```

所以 `www.google.com` 在本 fixture 的出口网络上不可能成功；`ERR_CONNECTION_CLOSED`
与出口日志里的 `read: connection reset by peer` 一致。这一条必须在报告里与环境绑定，
不能算作模拟器缺陷。

### 17.7 判定性实验：native 档首次导航是瞬时中止，不是能力/CPU/权限缺陷

`c-native`、`f-native` 的首次导航分别是 `ERR_SOCKET_NOT_CONNECTED`、`ERR_CONNECTION_CLOSED`，
而 tailnet 的 `:8080` 一直正常。为区分"网络能力回调中止 pending socket""CPU 饥饿"和
"路径本身坏了"，`g-native-0005-diag` 在一次 boot 内加了四个对照点：

1. 预热后记录并等待 45 s，再打印 `dumpsys connectivity` 状态与 `/proc/loadavg`；
2. 首次导航后**不重启 guest**，在同一 `boot` 内用同一 URL 再导航一次；
3. 再用 `http://172.66.147.243/`（公网 IP 字面量、端口 80）测应用的 TCP/HTTP 通路；
4. 全程记录出口侧 `forwarding` 与 guest 解析地址。

原文（guest kmsg）：

```text
STATE_BEFORE  load=1.00 1.00 1.00  partial=1  active=Active default network: 100
STATE_SETTLED load=1.00 1.00 1.00  partial=1  active=Active default network: 100
AM1|Status: ok   AM1|TotalTime: 3072
RETRY_BEGIN load=1.00 1.00 1.00 partial=1
RETRY|Status: ok  RETRY|TotalTime: 2588
IPHTTP|Status: ok  IPHTTP|TotalTime: 2857
```

- 系统已 settle（`loadavg` 1.00，不是 CPU 饥饿），网络在两次尝试中都保持
  `PARTIAL_CONNECTIVITY`；**同一个 partial 状态先失败、后成功**，所以 partial/能力回调
  不是触发条件；
- 首次导航 `site1-75s.png` = `net::ERR_SSL_PROTOCOL_ERROR`（`c`/`f` 是
  `ERR_SOCKET_NOT_CONNECTED`/`ERR_CONNECTION_CLOSED`），但同一 boot 内 74 s 后的重试
  `retry-30s.png` 渲染出 **example.com 正文**；
- 首次与重试在出口侧解析到**同一个**地址，且都有 `forwarding` 记录：
  `00:27:49 … 104.20.23.154:443`（首次，失败）与 `00:29:03 … 104.20.23.154:443`（重试，成功）；
- 端口 80 的第三方 IP 字面量 `http://172.66.147.243/` 渲染出 Cloudflare `error code: 1003`，
  出口日志同时有 `00:30:01 forwarding incoming connection to 172.66.147.243:80`。因此这次
  实验**确实证明了**：该次 WebView 的公网明文请求经出口发出，并收到了一个响应、显示为
  `1003` 页面。它**不能**进一步推断响应的来源、重定向链，或与 HTTPS 失败的关系——该端点
  不受我们控制、没有服务端记录。受控、带唯一标记、有服务端 UA 记录的 :80 对照见 17.13，
  两条实验各自只保留各自能证明的部分。

结论（按 review 降级）：同一镜像、同一 URL、同一出口在 `g`/`h` 的重试里确实渲染出了
example.com 正文，说明**这套配置可以成功**；但 `i` 这次重试同样失败，所以"重试成功"
不是稳定判据，**这次失败发生在哪一层仍未定位**。可以保留的负面结论只有：
两次尝试的 `PARTIAL_CONNECTIVITY` 与 `loadavg` 相同（能力回调、CPU 饥饿都不足以解释
差异），失败那次的连接在出口侧确实被 `forwarding`（不是"没有路由"）。真正的下一个
修点在 guest 侧首连：需要抓第一次 `connect` 的 errno 与 relay 的 flow key（见 17.11），
现有证据不足以在"首 flow 绑定"与"Chromium 启动期网络回调"之间二选一，本节不做断言。

诊断层为此增加（`tests/tailnet/chrome-webview-exit-node.py`）：

1. 计时启动前用 `about:blank` 预热一次 WebView，使 `am start -W` 测页面而不是冷启动；
2. `RESOLVE|` 行记录 guest 实际解析地址；
3. 预热后的 settle 状态（`PARTIAL_CONNECTIVITY`/`loadavg`）与同 boot 重试；
4. `--http-ip-url` 的受控 :80 对照（参数强制 `http://` + IPv4 字面量 + 端口 80）。

### 17.8 负对照（同一镜像、同一 URL、只改是否选出口）

`b-native-0005-no-exit`（`--mode disabled`，未选出口）：

- example.com → `net::ERR_NAME_NOT_RESOLVED`，`RESOLVE|example.com|ping: unknown host example.com`；
- 出口日志在本 run 窗口内没有到公网 `:443` 的 `forwarding incoming connection`；
- `http://100.64.0.9:8080/webview?from=webview` 仍返回 200 并渲染（tailnet 内地址不依赖出口）。

`c-native-0005-exit` / `f-native-0005-exit` / `d-browser-0005-exit`（选中出口）恢复为
有出口日志、有解析、WebView 向公网发起连接。负对照因此落在"公网"这一维度上，而不是
"tailnet 是否通"。

### 17.9 回归

- 8 类定向集：**119/119 PASS**，0 skipped。
- 加 Socket/VFS/守护进程/能力/Seccomp：**190/190 PASS**，0 skipped。

### 17.10 复现

```sh
. scripts/podish-env.sh
# 镜像（原 tar 不动）
python3 android/prepare-stage2-browser-image.py \
  artifacts/fixtures/native-rootfs-0005.tar artifacts/fixtures/native-image-0005
python3 android/extract-webview-provider.py \
  artifacts/fixtures/native-rootfs-0005.tar artifacts/fixtures/webview-provider-0005
tests/tailnet/start-headscale.sh
tests/tailnet/official-exit/start.sh        # 另开终端，批准 0.0.0.0/0,::/0
GODEBUG=x509usefallbackroots=1 TS_NO_LOGS_NO_SUPPORT=true \
  artifacts/tailnet/official-peer/tsnet-peer > /dev/null 2>&1 &
python3 tests/tailnet/chrome-webview-exit-node.py --mode enabled --with-webview --exit-stable-id 1 \
  --peer-url "http://100.64.0.9:8080/webview?from=webview" \
  --http-ip-url "http://100.64.0.9:80/iphttp-control?from=webview" \
  --wwwroot artifacts/browser-publish-v4t/wwwroot \
  --out artifacts/evidence/webview-tailnet-v5/g-native-0005-diag \
  --android-image artifacts/fixtures/native-image-0005/image.json \
  --webview-provider artifacts/fixtures/webview-provider-0005 \
  --query "imageCache=off&fuseProfile=1&strictIdentityCaps=1" \
  --host-log artifacts/tailnet/official-peer/exit-daemon.log --timeout 1500
```

preauth key 有效期 1 h；超时后重跑 `tests/tailnet/start-headscale.sh` 会轮换凭据
（`e-native-0005-exit-retry` 就是这次轮换前的 `Unauthorized registration`，不作为技术信号）。

### 17.11 下一个要修的点

首次导航失败发生在 guest 内、SYN 已到出口之后。要定位它，下一次运行需要同时拿到：

1. 第一次 `connect()`/首次读的 errno（在 syscall 层记录，不靠 Chromium 的 `net_error`）；
2. relay 侧该 flow 的 key（uid/网络绑定/四元组）与 SYN-ACK 写入结果；
3. Chromium 启动窗口内的 `NetworkChangeNotifier` 回调（`logcat -b events` 的
   connectivity 广播）。

三者对齐后才能判定是"首次 flow 的 uid/网络绑定未稳定导致回程被丢"（我们 Tunnel 侧要修）
还是"Chromium 启动期网络变更回调主动中止"（客户端时序，重试即可）。

**未完成项**：上述首连定位；google 在本环境的出口网络上不可达，无法用任何镜像验证。

### 17.12 第二站点改用 `www.apple.com`（google 在本环境出口网络不可达）

§17.6 已证明 `www.google.com` 在出口主机的网络上不可达（DNS 被污染 + 直连真实 IP 也被
reset），因此不能拿它验证"第二站点"。按"先在出口节点侧确认可达、再跑"的顺序，先在
**出口主机、禁用代理**的条件下测候选（本机没有 `http_proxy`/`https_proxy` 环境变量，
`curl --noproxy '*'` 明确绕过任何代理）：

| URL | 出口主机 `curl --noproxy '*'` | 备注 |
|---|---|---|
| `https://www.apple.com/` | `http=200`，`140.206.210.210`，TLS 0.02 s，253,498 B | guest 经 8.8.8.8 也解析到该地址 |
| `https://www.bing.com/` | `http=302`，`202.89.233.101` | 备选 |
| `https://www.cloudflare.com/` | `http=200`，`104.16.123.96` | 备选 |
| `https://example.com/` | `http=200`，`104.20.23.154` | 第一站点基线 |
| `https://www.google.com/` | `curl: (35) Recv failure: Connection reset by peer` | 不可达，保留原证据 |

补充：guest 对 apple 的第二个解析结果 `17.8.132.148` 在出口主机上 `http=000`
（不可达），这解释了同 boot 重试时 Chromium 先撞上死地址、`TotalTime` 拉到 34 s 的现象。

`h-native-0005-apple`（native-0005 + 选中出口 + `strictIdentityCaps=1`，`--site2
https://www.apple.com/`）原文：

```text
AM1|Starting: Intent { ... dat=https://example.com/... }
AM1|Status: ok   AM1|TotalTime: 2923
RETRY|Status: ok  RETRY|TotalTime: 2655
AM2|Starting: Intent { ... dat=https://www.apple.com/... }
AM2|Status: ok   AM2|TotalTime: 2715
RETRY2|Status: ok RETRY2|TotalTime: 34462
AM3|Starting: Intent { ... dat=http://100.64.0.9:8080/... }
AM3|Status: ok   AM3|TotalTime: 13965
ERR1_COUNT=0  ERR2_COUNT=0  RETRY_ERR_COUNT=0  RETRY2_ERR_COUNT=0  ERR3_COUNT=0
```

截图与内容（`result.json` 的 `sites` 已是 `example.com / www.apple.com / 100.64.0.9:8080`）：

| 截图 | uniqueColors / 均值 | 内容 |
|---|---|---|
| `site1-75s.png`（example 首次） | 1273 / [239,239,239] | `net::ERR_SOCKET_NOT_CONNECTED`（§17.7 的瞬时首连中止） |
| `retry-30s.png`（example 重试） | 956 / [239,239,239] | **example.com 正文**（三段文字） |
| `site2-45s.png`（apple 首次） | 1018 / [240,239,240] | **apple.com 顶部导航**：Apple 标识、Store、Mac、iPad、iPhone、Watch、Vision、AirPods、Home、Entertainment、Accessories、Support、搜索与购物袋图标 |
| `retry2-10s/30s.png`（apple 重试中） | 601 / [21,21,21] | 导航切换的纯黑过渡帧（只有状态栏/任务栏），不是页面 |
| `retry2-55s.png` | 951 / [240,240,240] | **apple.com 顶部导航**（同上） |
| `site3-50s.png` | 956 / [238,238,239] | **fixture 页正文**"podish tailnet fixture / request received" |

`am start` 在这里同样**只作参考**：apple 首次 `ok`，`TotalTime` 2.7 s 是 **Activity 启动
耗时，不是页面加载完成耗时**（harness 没有页面完成事件，不声称页面耗时），截图有导航；
纯黑过渡帧证明"`ok` + 非纯色"本身也不足以判成功，判据必须是**可辨认的页面内容**。

出口侧（apple 的真实 CDN 地址，不是代理侧结论）：

```text
2026/12/11 00:53:37 netstack: forwarding incoming connection to 140.206.210.210:443
2026/12/11 00:53:46 netstack: forwarding incoming connection to 140.206.210.210:443
2026/12/11 00:55:02 netstack: forwarding incoming connection to 23.215.188.247:443
2026/12/11 00:55:20 netstack: forwarding incoming connection to 17.8.132.148:443
```

WebView 自身 UA 命中 tsnet `:8080`（同 run）：

```text
2026/12/11 00:56:11 HTTP_RX method=GET uri="/webview?from=webview" host="100.64.0.9:8080" \
  ua="Mozilla/5.0 (Linux; Android 13; redroid13_arm64_only Build/TQ3A.230805.001.S1; wv) \
  AppleWebKit/537.36 (KHTML, like Gecko) Version/4.0 Chrome/109.0.5414.123 Safari/537.36" \
  remote=100.64.0.23:49369
```

负对照仍用公网地址（§17.8 的 `b-native-0005-no-exit`：example.com →
`ERR_NAME_NOT_RESOLVED`、出口 `forwarding` 0 条），本次不重复。

诊断层同时把 `RESOLVE|` 改成解析真实的 `SITE1`/`SITE2` 主机名（而不是写死两个域名），
并允许 `--site2` 选择第二站点、对第二站点也做同 boot 重试；google 的失败证据
（§17.6、`d-browser-0005-exit/site2-45s.png`）原样保留，未删除。

### 17.13 受控的 :80 对照（替换不可控的第三方 IP）

§17.7 里用 `http://172.66.147.243/` 做的那次实验，**已经证明**该次 WebView 的公网明文
请求经出口发出（出口日志 `00:30:01 forwarding … 172.66.147.243:80`）并显示了响应
（`error code: 1003` 页面）；**未证明**的是响应来源、重定向链，以及它与 HTTPS 失败的
层次关系——该端点不受控、没有服务端记录。`i-native-0005-http80` 另外改成受控端点
（下面的结论只覆盖受控端点本身，不替代上面那次实验的结论）：

- 参数校验：`--http-ip-url` 必须是 `http://`、IPv4 字面量、端口 80，否则直接报错退出；
- `tests/tailnet/official-echo` 的同一 tsnet 节点新增 `:80` 监听（与 `:8080` 同一 handler），
  每个请求都记 `HTTP_RX port=…`（含 UA/path/时间），页面带唯一标记
  `PODISH_HTTP80_MARKER`，`Cache-Control: no-store`，不做任何重定向；
- guest 打开 `http://100.64.0.9:80/iphttp-control?from=webview`。

`am start` 与截图（`iphttp-30s.png`，uniqueColors 956、均值 [238,238,238]）：

```text
IPHTTP|Starting: Intent { … dat=http://100.64.0.9:80/iphttp-control?from=webview }
IPHTTP|Status: ok   IPHTTP|TotalTime: 3061
地址栏最终 URL: http://100.64.0.9/iphttp-control?from=webview
页面正文: podish tailnet fixture / request received / PODISH_HTTP80_MARKER
```

服务端原文（同一个 WebView UA，不是 shell 探针）：

```text
2026/12/11 01:35:01 HTTP_RX port=80 method=GET uri="/iphttp-control?from=webview" \
  host="100.64.0.9" ua="Mozilla/5.0 (Linux; Android 13; redroid13_arm64_only \
  Build/TQ3A.230805.001.S1; wv) AppleWebKit/537.36 (KHTML, like Gecko) \
  Version/4.0 Chrome/109.0.5414.123 Safari/537.36" remote=100.64.0.24:49321
2026/12/11 01:35:07 HTTP_RX port=80 method=GET uri="/favicon.ico" … 同一 UA …
```

结论只到这里：**WebView 的明文 HTTP（端口 80）路径与页面渲染可用，且服务端能独立记录
这次请求**。它不是出口路径的证据（该地址在 tailnet 内，不经过 exit），也不能单独证明
"公网 HTTPS 失败是 TLS 问题"。对 HTTPS 只能说到：**同一配置（镜像/URL/出口）在 `g`/`h`
曾成功过，而首次失败的层次仍未定位**，port-80 对照不参与该归因。

本轮 `result.json` 也首次带上结构化证据：`pageConclusionValid=true`（预热聚焦成功）、
`attempts[]` 逐次记录 `status/totalTimeMs/focusWebView/errorCodes/shots`、
`shotDetails[]` 记录每张截图时的 focus 行。**`status` 是 Activity 的启动结果，不是页面
结果**：`am start -W` 在页面报错时照样返回 `ok`，`errorCodes` 只是 logcat 里出现的
distinct `net::ERR_*`（WebView 的错误页不一定写 logcat，本 run 就是空）。页面判据是截图，
逐次如下：

| attempt | `status`（Activity） | 截图所见 |
|---|---|---|
| example-first | ok（2824 ms） | `site1-75s.png`：`net::ERR_SOCKET_NOT_CONNECTED` |
| example-retry | ok（2671 ms） | `retry-30s.png`：`net::ERR_SSL_PROTOCOL_ERROR`（不是正文） |
| site2-first（apple） | ok（2903 ms） | `site2-45s.png`：地址栏到位，页面**仅**渲染出大号 `Apple` 标题与返回箭头（样式/导航未加载，页面未完成） |
| site2-retry（apple） | ok（29443 ms） | `retry2-10s/30s.png` 为切换黑帧；`retry2-55s.png` **地址栏到位、页面区全白（未渲染）**，不是导航成功 |
| peer（tailnet `:8080`） | ok（21528 ms） | `site3-50s.png`：`PODISH_HTTP8080_MARKER` 页面 |
| http-ip（受控 `:80`） | ok（3061 ms） | `iphttp-30s.png`：`PODISH_HTTP80_MARKER` 页面 |

上表与 `i-native-0005-http80/result.json` 的 `attempts[]` 一致（六个 attempt 的
`status` 都是 `ok`、`errorCodes` 都为空、`errCount` 都是 0；这恰好说明它们不能当页面判据）。
**完整顶部导航**（Store/Mac/iPad/…/Support）的截图证据**只**取自前一 run
`h-native-0005-apple/site2-45s.png`（同一 harness、
`with-webview`、同一出口）；本 run 的 apple 两次都未渲染完成（首次仅 `Apple` 标题与返回
箭头，重试只有地址栏与白页）。

也就是说本 run 的 example.com **两次都没出正文**（两次错误码还不同），apple 重试也未渲染；
把它们当作"重试即可成功"会与留档不符，故按上表逐条记录。

## 18. 上游合入前的 5 个 P0 整改（2026-12-11）

本节记录审计给出的 5 个 P0 的改法、验证方式与仍然存在的前提。改动只涉及
`Fiberish.Core`/`Podish.Core`/`Podish.Browser` 的资格工具与显示/退出路径、
`tests/tailnet`、`tests/browser` 与文档；没有改 Rust、Tunnel/DERP/WG 的控制面 ABI，
没有改镜像 blob。

### 18.1 Native Android 出网权限（P0-1）

问题：`PrivateEgressPolicy.RequireInternetGroup` 只在测试里被打开。Native 私网
namespace 用宿主 socket 承载 guest egress，缺 `AID_INET` 的进程因此仍能出网。

改法：`Podish.Core/ContainerRuntimeService.cs` 在 Nat 分支装配 namespace 时调用新的
`ConfigureAndroidPrivateEgress(policy, request.EnableAndroidBinder)`；普通 Linux
容器保持默认（false）。依据写在方法注释里：这是唯一把 guest socket 落到宿主 socket
的路径，而 Android 用 `AID_INET` 声明网络权限，所以检查必须与 namespace 一起装配，
将来新的 Android 入口也不能绕过。

验证：`Fiberish.Tests/Podish/PrivateEgressNatTests.cs`
`AndroidPrivateEgress_RequiresInternetGroup_ForTcpAndUdp` 通过生产函数装配策略，再对
**TCP（connect）与 UDP（sendto）**分别断言：无 `AID_INET` → `EACCES`；有 `AID_INET`
→ 通过策略（`ENETUNREACH` 来自刻意 decline 的 resolver）；root/系统服务 → 通过。
`AndroidPrivateEgress_IsOffForPlainLinuxContainers` 固定普通 Linux 的兼容默认。

仍存在的前提（2026-12-11 复核）：本机仍然缺少 `tests/android/native-private-network.py`
要求的 `--compositor`（全仓与 `~/.podish` 均无 `PodishCompositor.framework`）、
`--angle-dir`（无 `libEGL.dylib`/`libGLESv2.dylib`）与 native fixture；
`scripts/apple/prepare-compositor.sh` 需要联网拉取 DiligentCore/abseil/Vulkan-Headers/
KosmicKrisp 与 Metal 4 工具链，超出本轮验证预算。`--window-finder` 可用 `--no-capture`
跳过，但前两项无法替代，因此该三类进程的真实启动验证**未做**，不用单测冒充。

### 18.2 Release 里的 relay/资格入口（P0-2）

问题：`startTailnetRelay` 移交 netmap 快照后停止 control，之后没有撤权通道；Rust 侧
`Stale:false` 且入站只有路由所有者检查，没有 ACL。Release 发布物里任何人都能起这个
数据面。

改法（最小合入）：新增 MSBuild 属性 `PodishQualificationTools`（默认 `false`，
`true` 时定义 `PODISH_QUALIFICATION`）。只有该构建才 `[JSExport]`
`RunTunnelPump`、`RunTunnelSelfTest`、`RunNetnsDnsSelfTest`、`RunControlCodecSelfTest`、
`RunWireGuardSelfTest`、两个 DERP probe，以及 tailnet 数据面
`PrepareTailnetDataPlane`/`PrepareTailnetExitDataPlane`/`PollTailnetRelay`/
`StopTailnetDataPlane`。真实 guest 需要的非阻塞 `Step`/路由路径
不受影响（`StepTailnet`、`ServiceTailnetGuest` 未加门）。JS 侧 `startTailnetRelay`
先调用始终导出的 `QualificationToolsEnabled()`，Release 下直接抛
`requires a qualification build (-p:PodishQualificationTools=true)`。

决策记录（用户确认，2026-12-11）：**Tailnet 数据面按最小合入，只在 qualification 构建里
存在，Release 一律拒绝建立数据面。** 具体四条：

1. Release 不含 relay/DERP/WG/pump/self-test 入口；`startTailnetRelay` 等调用得到明确
   错误（`requires a qualification build (-p:PodishQualificationTools=true)`）。
2. Release 里 `StartAndroidDevice` 的普通 Android 启动不受影响：它不依赖这些入口，
   也不需要 tailnet DNS；设备按 profile 自己的 DNS 配置启动。
3. 重开（放回 Release）的条件是三者齐备：packet filter（ACL 语义）、保留控制更新通道
   （不再"交完 netmap 快照就 `control.stop()`"）、撤权/失效时停止转发。三者缺一不可。
4. 当前快照语义 `Stale:false` 是**资格环境的简化**（快照即视为新鲜），不是产品语义；
   它不能替代第 3 条的撤权与失效处理。

Rust 侧同样是符号级门控，而不是运行期返回错误：`fiber_tailnet_create`、
`fiber_tailnet_create_exit`、`fiber_tailnet_step` 都带
`#[cfg(feature = "qualification")]`，默认静态库里这三个符号**不存在**。
`Fiberish.Netstack/scripts/check_qualification_symbols.py` 用 `nm -g` 分别检查两档：

```text
OK   default staticlib has none of: fiber_tailnet_create, fiber_tailnet_create_exit, fiber_tailnet_step
OK   qualification staticlib exports: fiber_tailnet_create, fiber_tailnet_create_exit, fiber_tailnet_step
```

发布前检查：`Podish.Browser/scripts/check_release_exports.py` 解析每个 wasm 的 export
section，出现任一上述名字即失败；`shared_toolchain.py publish` 在**非**
`--qualification` 发布中自动运行它。runbook 与 `tests/tailnet/README.md` 的 harness
发布命令已改为 `--qualification`，并写明 Release 不含这些入口。

并行工作（Tailnet DNS / MagicDNS，另一位 agent）同样属于 tailnet 接入：其
`CopyControlDns`（JSExport）、`TailnetDnsServers()` 与 `StartAndroidDevice` 的 DNS 参数
已用**同一个** `PODISH_QUALIFICATION` 开关门控——Release 不导出 `CopyControlDns`、不把
`100.100.100.100` 传给 guest；Rust 侧 responder 只在 tunnel namespace 内存在，而 Release
不建立该数据面。`check_release_exports.py` 的禁止名单也加入了 `CopyControlDns`，防止
将来遗漏。该 DNS 代码属于另一位 agent 的未提交工作，我只补门控、未删除、也未替它提交；
门控补丁留档在 `artifacts/evidence/p0-2/tailnet-dns-qualification-gate.patch`。

**终态包的可靠投递（机制，不是重试窗口）**：`Session.WaitAsync()` 返回时输出环可能
持续满，放进会话私有队列依赖"稍后还有调度"，而 session 已经结束。现改为两条路径，
**两者互斥**：

1. 环路径：先冲刷待发输出，写环失败则等 `IrqOutputDrained`（100 ms 粒度）重试，最多
   5 s；写成功即唯一一次投递，并清空 pending。
2. 显式交接路径：**停止请求（`StopRequested`）或资格强制时立即 stash，完全不进入环
   等待**；只有正常退出才尝试环。`RunCurrentSession()` 在返回**之前**调用
   `publishTerminal()`（一次性 JSImport → `self.postMessage({type:'terminal'})`），页面用
   `encodeExitPacket()` 还原同一个控制包并只派发一次。取走一次即清除，环路径成功时
   pending 为空，因此页面**恰好收到一次**，且一定带存储关闭结果。

时序（停止流程）变为：页面 `stopSession()` → guest 收到停止 → `StopRequested=true` →
关闭存储（可能耗时）→ 终态**立即 stash** → `RunCurrentSession` 内 `publishTerminal` 先把
消息 post 出去，然后才返回 → 页面收到 `terminal` 并 `finish()`（清掉 stopTimer）。
前端 stopTimer 从 5 s 放宽到 **15 s**（大于 worker 最坏关闭时间 5 s 环等待 + 关闭），
且只有到上限才 kill，kill 文案明确写"terminal event was not delivered"，不再假装成功。

单测：`TerminalDeliveryTests`（环满两次后恰好写一次；有界退出）、
`TerminalOutboxTests`（取走一次、环路径成功时丢弃 stash）；`node --test
tests/browser/exit-notice.test.mjs` 覆盖 `encodeExitPacket` 往返与"NOT retained"文案。
端到端（资格发布 + 真实浏览器，同一 boot 内启动、出首帧、停止）：

- 停止 + 关闭耗时 **7 s**（超过旧的 5 s 页面计时器）、页面计时器 15 s：
  `android-software-display.py --exercise-terminal --close-delay 7000 --page-kill-ms 15000`
  → `terminalHoldLogged=true`（停止路径立即 stash）、`stopTimerFired=false`、`terminals`
  恰好 1 条且 `storageStatus=0`（归档证据
  [`terminal-delivery-stop-close-delay.json`](tailnet-verification-evidence/terminal-delivery-stop-close-delay.json)
  与同目录 `command.txt`；原始 `artifacts/evidence/p0-verify/terminal-delay/result.json`）。
- 资格钩子强制 stash：`--force-pending-terminal` 同样 1 条（归档证据
  [`terminal-delivery-forced-pending.json`](tailnet-verification-evidence/terminal-delivery-forced-pending.json)）。

### 18.3 持久 `/data` 关闭与"已保留"（P0-3）

问题：退出包先发、卷 `Dispose()` 在 `finally` 里后做；页面收到退出包就显示
"Persistent /data retained."，flush/close 失败也照报。

改法：`Podish.Core/PodishExitNotice.cs` 定义终态包布局（退出码 + 存储状态 + UTF-8
诊断）与 `CloseVolume`；`BrowserExports.RunUntilExitAsync` **先**关闭卷、**再**发一次
终态包。状态为 `NoVolume`/`Closed`/`Failed`。前端新增
`Podish.Browser/frontend/src/exit-notice.js`（`parseExitPacket`/`formatExitNotice`），
`AndroidDevices.jsx` 只有 `Closed` 才显示 "retained"；失败显示
`Persistent /data was NOT retained: <原因>`，并保留诊断日志。旧格式（无状态字节）按
`Failed` 处理，不会误报保留。

验证：`tests/browser/exit-notice.test.mjs`（node --test，6 条）覆盖 flush 失败、
close 超时、无卷、旧包；`Fiberish.Tests/Podish/PodishExitNoticeTests.cs`（4 条）覆盖
包往返与 `CloseVolume` 的失败/超时映射。

### 18.4 缺软件 HWC 时不再等首帧（P0-4）

问题：产品 profile 总传 `androidboot.podish_wayland=1`，但缺
`/vendor/lib64/hw/hwcomposer.podish.so` 时 guest 只是不选 Wayland，最终表现为
"等首帧"；`BrowserLayerRootfs` 之前只校验存储与 `build.prop`。

改法：新增 `Podish.Core/AndroidSoftwareDisplay.RequireHwc`，在合并后的镜像索引上检查
ABI（`arm64`）与该 HWC 是否为普通文件；`BrowserLayerRootfs.CreateRootFileSystemFactory`
增加 `requireSoftwareHwc` 参数，`StartStoredImage` 对 `android && !hardwareDisplay`
传入 true，因此错误发生在 `/init` 之前，消息包含具体路径、镜像 URL 与修复方法
（`android/build-wayland-hwc.sh` + overlay，或改用硬件显示 profile）。运行期
"socket 未连上 compositor" 通过新的 `GetDisplayDiagnostics()`（Wayland client 数、
frame 数、socket 路径）单独报告；harness 在结果里记录并在 0 frame 时打印
`DISPLAY DIAG`，与"缺库"的启动前失败区分。

验证：`Fiberish.Tests/Podish/AndroidSoftwareDisplayTests.cs`（4 条：存在通过、缺失带
路径/修复、目录被拒、非 arm64 ABI 被拒）。

端到端验证（2026-12-11，默认 Release 发布，导出扫描通过；两次只换镜像 store）：

| | 缺库方向 | 有库方向 |
|---|---|---|
| image store | `artifacts/fixtures/browser-image-v3` | `artifacts/fixtures-hwc/browser-image-v3-hwc` |
| `image.json` sha256 | `1a2a0bae9cdcf29fff8d7c7b04cbf3866afc4f3f8d5b7ea5fe261cff4377ebb9` | `e7d8bd4ece0e4cec25b63164280dfebce5191caed1c73aede72e68ae38adf568` |
| layers | `blobs/rootfs.tar`（sha `40828c36…`，1,067,253,760 B） | 同 base + `blobs/33714a1b….tar`（30,720 B） |
| HWC entry | 无 | `/vendor/lib64/hw/hwcomposer.podish.so`，mode 0644，uid/gid 0，28,864 B，sha `c66e2955…33c9` |

有库 store 由 `android/append-framework-overlay.py` 从**同一个** base 追加一个 layer 得到，
除该 layer 外与缺库 store 完全一致。两方向都用 `tests/browser/android-software-display.py`
启动（不注入任何诊断 overlay；静态路由复用 18.5 的处理器）。

缺库方向：`StartAndroidDevice` 在 **85 ms** 返回、0 frame、guest 输出为空（从未执行
`/init`），错误原文节选：

```text
System.InvalidOperationException: Software display requires the guest Wayland HWC at
'/vendor/lib64/hw/hwcomposer.podish.so', but it is absent from the merged image index of
'…/fixture/image.json'. Build it with android/build-wayland-hwc.sh and append it as an
overlay layer (or use the hardware/WebGPU display profile). …
   at Podish.Core.AndroidSoftwareDisplay.RequireHwc(...)
   at Podish.Browser.BrowserLayerRootfs.CreateRootFileSystemFactory(...)
```

有库方向：启动返回 `ok`；`firstFrameSeconds=133.3`，`contentReadySeconds=249.5`，
`frames=1`，canvas `uniqueColors=536`、均值 `[25,27,38]`，`final.png` 是 Launcher 与
Google 搜索栏（非纯色、非启动图）。归档证据：
[`software-display-missing-hwc-result.json`](tailnet-verification-evidence/software-display-missing-hwc-result.json)、
[`software-display-first-frame.png`](tailnet-verification-evidence/software-display-first-frame.png)、
[`software-display-first-frame-result.json`](tailnet-verification-evidence/software-display-first-frame-result.json)。

仍存在的前提：没有"无诊断 overlay 且自带该 HWC"的可发布镜像，因此本轮**没有**做
"缺库立即失败 / 有库出首帧"的整机启动验证；只做了索引校验与诊断导出的代码级验证。

### 18.5 资格服务的静态文件边界（P0-5）

问题：三个 harness 把请求路径直接拼到根目录，`..%2f`、绝对路径或根外符号链接可越界。

改法：新增 `tests/tailnet/static_files.py`，声明每个 URL 前缀对应的根，先解码、拒绝
绝对路径与 `..` 段，再 `resolve()` 并要求仍在声明根内；只返回普通文件。**未声明前缀的
回退路径也走同一套检查**（以 publish 目录为根，允许目录/index 与预压缩 `.br`/`.gz`
变体，但每个变体在交给 `send_head` 打开前都先 `resolve()` 并校验根归属），因此
`wwwroot` 内指向根外的符号链接同样被拒。目录请求的索引选择**与 stdlib 一致**（`index.html` 先、`index.htm` 后，按 `isfile`
判定），只对最终会被打开的那个文件做归属检查；拒绝分支的占位路径（`denied_path`）
不仅落在根内，还要求它自身的 `.br`/`.gz` 变体都不存在/不越界，避免被压缩协商绕过。
三个脚本
（`chrome-webview-exit-node.py`、`chrome-tailnet-guest.py`、`chrome-exit-node.py`）
改为调用同一个 `StaticRoutes.translate`，仍只绑定 `127.0.0.1`。

验证：`tests/tailnet/test_static_files.py`（15 条）**通过真实 HTTP 请求**对三个脚本各断言：
声明文件可取；`..%2f`、绝对路径、根外符号链接（末级与祖先）、未声明前缀都被 404；
`Accept-Encoding: br` 协商到的 `/escape.js.br`（指向根外）也被 404；根路径与子目录的
`index.html` 指向根外时，`/` 与 `/sub/` 均 404；`.gz` 协商、以及 `.denied` 占位路径被
预先替换成根外链接时，响应体都不含根外内容；只有 `index.htm` 是根外链接时 `/only-htm/`
404；`index.html` 正常而 `index.htm` 是根外链接时 `/html-wins/` 仍返回 html 内容（不被
未选中的候选毒化）。不再只调用 `resolve()` 断言。

## 19. Tailnet DNS / MagicDNS（2026-12-11）

### 19.1 实现位置与数据通路

Rust 控制面从 `MapResponse` 取出 `DNSConfig` 并归一化为
`{"Present","MagicDNS","BaseDomain","Domains","SearchDomains","Nameservers",
"Resolvers","FallbackResolvers","Routes","ExtraRecords","CertDomains",
"ExitNodeFilteredSet","Proxied"}`。Netmap 摘要同时保留每个 peer 的
`Name`（FQDN，带尾点）与 `Hostinfo.Hostname`（短名）。真实 Headscale v0.29.8
片段（`magic_dns: true`、`override_local_dns: true`、`nameservers.global: [8.8.8.8]`）：

```json
"DNSConfig": {
  "Resolvers": [{"Addr": "8.8.8.8"}],
  "Domains": ["podish.test"],
  "Proxied": true,
  "Routes": {"100.100.in-addr.arpa": [], "corp.example.com": [...]},
  "CertDomains": [],
  "ExtraRecords": [],
  "ExitNodeFilteredSet": []
}
```

归一化结果（`fiber_ctl_dns_copy` 原文）：

```json
{"BaseDomain":"podish.test","CertDomains":[],"Domains":["podish.test"],
 "ExitNodeFilteredSet":[],"ExtraRecords":[],"FallbackResolvers":[],
 "MagicDNS":true,"Nameservers":["8.8.8.8"],"Present":true,"Proxied":true,
 "Resolvers":["8.8.8.8"],"Routes":{...},"SearchDomains":["podish.test"]}
```

DNS 服务位于 `Fiberish.Netstack/src/dns.rs`，是**包级**实现，不创建任何
smoltcp 或宿主 socket：

- `fiber_netns_dns_configure(ns, json)` 只解析 netmap 快照（self/peer 别名、
  base domain、resolver 列表）并存入 `NamespaceState.dns`。
- guest 的 UDP 查询照常经 `fiber_netns_tunnel_tx` 出队；该边界先交给
  `DnsService::handle_tx`。MagicDNS 命中时直接生成响应包并注入 namespace
  ingress（`device.enqueue_rx`），smoltcp 再投递给 guest 的 UDP socket；因此
  `100.100.100.100:53` 不需要任何监听 socket，也不需要给接口加地址。
- 公网名把 IPv4/UDP 目的地址改写为 netmap 的第一个 resolver（缺省
  `8.8.8.8`），源地址/端口保持 guest 的地址/端口，继续走原有 Exit Node 路由。
  回包经 `fiber_netns_tunnel_rx` 进入时，`DnsService::handle_rx` 按
  `(resolver, guest port, DNS id)` 匹配并把源改写回 `100.100.100.100:53` 后
  注入 ingress；未知回包原样通过。
- 转发条目记录 **payload offset**（IPv4 IHL + 8），超时路径用同一偏移解析 DNS 载荷，
  不再写死字节 28；带 IPv4 选项（IHL=6）的合法查询在超时路径正确返回 SERVFAIL 而不是
  被当作 error 丢弃（`ipv4_options_query_times_out_with_servfail_instead_of_an_error`）。
- question 解析做完整边界检查：NAME 各标签、QTYPE 与 **QCLASS** 都必须在输入内，
  `q_end > query.len()` 按解析失败处理；截断查询不会产生越界的 `end`。
- SERVFAIL 的响应缓冲按问题段长度分配（上限 `1232`），不再使用固定 64 字节；
  `servfail()` 对合法查询返回 `Some`，对非法/截断查询返回 `None` 并由 `step()`
  丢弃并计入 `errors`——理由：截断查询不会进入 `forwards`，替它编造一个"格式正确"的
  应答会掩盖输入损坏，且没有安全的长度可回显。回归用例：
  `servfail_copies_a_long_question_without_panicking`（221 字节问题段）、
  `truncated_qclass_is_rejected_without_panicking_or_replying`（QCLASS 前/中截断）、
  `question_ending_exactly_at_the_packet_end_is_valid`（`q_end == len` 边界）、
  `servfail_is_identical_to_a_direct_rcode_reply_for_normal_queries`。
- 重传、超时和截断都在 `fiber_netns_poll` 的既有 tick 中推进：
  `2000 ms` 后轮换 resolver 重试一次，再超时返回 SERVFAIL；超过
  `1232` 字节的上游响应设置 `TC=1` 并保留问题段。没有新增循环、线程或忙等。
- `fiber_netns_dns_stats` 暴露 `queries/answered/nxdomain/forwarded/
  upstreamAnswers/timeouts/truncated/errors/pending`，`fiber_tailnet_stats`
  把同一对象并入 relay 统计。

Tailnet 创建时用完整 peer 列表构造别名表（跨 DERP region 的 peer 也包含，
因为这是名字解析而非路由授权），并把 `Self.Name`/`Self.IPv4` 放入同一张表。
短名与全名都命中；`<name>.<base_domain>` 中未知名字返回 NXDOMAIN，非
base domain 的名字一律转发。

### 19.2 Guest 如何拿到 100.100.100.100

这个镜像里 Android 没有 DHCP 服务器。链路配置来自
`/vendor/bin/ipconfigstore`：它在 `post-fs-data` 读取
`ro.boot.redroid_net_ndns`（个数）与 `ro.boot.redroid_net_dns1..N`
（反汇编确认编号从 1 开始，而不是逗号列表），写出
`/data/misc/ethernet/ipconfig.txt` 的静态配置；
`EthernetTracker` 再把它变成 `LinkProperties.DnsAddresses`。因此
`GuestNetworkState.DnsServers` 是托管侧视图，而 Android 实际读取的是
**link properties**（不是 DHCP，也不是 `net.dns1`；`getprop net.dns1`
在本镜像里始终为空）。

`BrowserExports.TailnetDnsServers()` 在启动 guest 前检查存活的 control
session 或 tailnet relay 的 DNS 快照，命中则把
`androidboot.redroid_net_ndns=1`、`androidboot.redroid_net_dns1=100.100.100.100`
加入 `/init` 参数（`AndroidDeviceConfig.BootArguments`）。无 tailnet 时保持
镜像原有行为（不追加这两个属性，由 AOSP 的静态默认值决定）。

实测（Android 13 完整 framework）：

```text
LinkAddresses: [ 10.88.0.2/24 ] DnsAddresses: [ /100.100.100.100 ]
WVB|DNS_MAGIC|PING podish-official-echo.podish.test (100.64.0.9) 56(84) bytes of data.
WVB|DNS_NC|HTTP/1.1 200 OK
WVB|DNS_PUBLIC|PING exam...            # 经 exit 转发 example.com
```

不选出口的负对照：

```text
WVB|DNS_MAGIC|PING podish-official-echo.podish.test (100.64.0.9) ...
WVB|DNS_NC|HTTP/1.1 200 OK
WVB|DNS_PUBLIC|ping: unknown host example.com
```

归档证据：[`tailnet-dns-enabled.txt`](tailnet-verification-evidence/tailnet-dns-enabled.txt)、
[`tailnet-dns-disabled.txt`](tailnet-verification-evidence/tailnet-dns-disabled.txt)（从对应
harness 日志摘录的 `WVB|DNS_*` 与 `DnsAddresses` 行）。

对应的 relay 统计为 `answered=2, forwarded=114, timeouts=114, exitIpTx=0,
exitIpRx=0`；选中出口时 `forwarded=13, upstreamAnswers=13`，官方 exit 日志
出现 `wrote UDP packet 8.8.8.8:53 -> 100.64.0.x:<port>`。

### 19.3 限制

- `Proxied` 只作为 MagicDNS 开关使用，没有实现 Tailscale 的完整 DNS
  proxy/ACL 语义；`Routes`（split DNS）只被解析和展示，转发仍用全局
  resolver 列表。
- `SearchDomains` 被解析和展示，但 guest 侧没有把搜索域下发到 Android；
  Android 的短名解析仍依赖 resolver 的搜索行为。
- `ExtraRecords`、`CertDomains` 未参与应答；`ExitNodeFilteredSet` 未实现。
- 仅 IPv4 A 记录；AAAA 对已知 MagicDNS 名返回 NODATA，公网 AAAA 不转发。
  未实现 DoT/DoH、TCP DNS 回退和 EDNS 大小协商；超过 1232 字节的响应统一
  截断为 `TC=1`。
- 只处理单 question 的查询；畸形查询返回 FORMERR。每个 namespace 最多
  8 个并发转发，超时 2 s、重试 1 次。

### 19.4 资格开关与重新开放条件

Tailnet DNS 属于 tailnet 数据面，因此与 relay 共用同一个编译开关：

- MSBuild 属性 `PodishQualificationTools`，默认 `false`；为 `true` 时定义
  `PODISH_QUALIFICATION`，并给 Rust netstack 传 Cargo feature `qualification`。
- `CopyControlDns`、`RunNetnsDnsSelfTest`、`PrepareTailnet*`、`PollTailnetRelay`、
  `StopTailnetDataPlane` 等只在 `PODISH_QUALIFICATION` 下带 `[JSExport]`；
  Release 的 `check_release_exports.py` 扫描 webcil/assembly，确认这些名字不存在。
- Rust 侧 `fiber_netns_dns_configure`/`fiber_netns_dns_stats`/`fiber_tailnet_dns_copy`
  在未启用 `qualification` 时返回 `-95`（ENOTSUP），不解析、不安装 resolver。
- 资格构建使用独立的 Cargo 输出目录
  `obj/netstack-wasm/<toolchain>-qualification`，避免 Release 复用带 DNS 的静态库。
- `worker-client.js` 在建立 relay 前调用 `QualificationToolsEnabled`；Release 直接
  拒绝，不会创建数据面。

Release 实测（原始 `artifacts/evidence/release-dns-gate/result.json`；归档：
[`release-exports-ok.txt`](tailnet-verification-evidence/release-exports-ok.txt)、
[`qualification-symbols.txt`](tailnet-verification-evidence/qualification-symbols.txt)）：

```text
qualification=false
CopyControlDns            -> Unknown BrowserExports method
RunNetnsDnsSelfTest       -> Unknown BrowserExports method
PrepareTailnetDataPlane   -> Unknown BrowserExports method
PrepareTailnetExitDataPlane -> Unknown BrowserExports method
PollTailnetRelay          -> Unknown BrowserExports method
StopTailnetDataPlane      -> Unknown BrowserExports method
```

普通 `StartAndroidDevice` 不经过这些入口；没有 tailnet 时 `AndroidDeviceConfig`
不会追加 `androidboot.redroid_net_ndns/...dns1`，仍使用镜像原有的静态默认值。
Rust 无 feature 的单元测试也直接断言三个 DNS 入口返回 `-95`。

DNS 地址上限只作用于 Android：`ContainerRuntimeService.ApplyGuestDns` 仅在
`EnableAndroidBinder` 时写 `GuestNetworkState`，超过 3 条给出
`ContainerConfigurationException`（"Android link properties support at most three DNS
servers; N were requested…"）；普通 Linux 容器完全不调用该上限，继续把全部地址写进
`resolv.conf`。回归：`GuestDns_PlainLinuxKeepsResolvConfAndIgnoresTheAndroidLimit`、
`GuestDns_AndroidAcceptsThreeAndRejectsFourWithAProfileError`，以及真实启动用例
`NativeContainer_WithFourDnsServers_StillStarts`（4 个 DNS 的普通 Linux 容器退出码 0）。

**重新开放条件**（三项都完成前保持 qualification-only）：

1. tailnet ACL / packet filter 以及 guest 侧路由撤权语义；
2. 控制面 netmap delta、节点/路由删除与持续更新通道（当前只接受首个快照）；
3. 撤权后立即停止转发（包括已建立的 exit flow、MagicDNS 名字和转发 socket 状态）。
