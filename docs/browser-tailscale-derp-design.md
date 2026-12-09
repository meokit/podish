# 方案 B 设计文档：Browser WASM 通过模块化 Rust Tailscale / DERP-over-WebSocket 接入网络

> **状态**：架构设计冻结（暂不实现）。按当前排期，优先级为**先打通 Native Android 13 联网**，再依据本文档启动 Browser 端原型验证（P0）。
> **前提与边界**：不自建面向公网的 WebSocket-to-SOCKS/TCP 出口网关；延续无内核 eBPF / 无 SELinux 约束，并保留既有共享 WebAssembly 线程与隔离契约。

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
