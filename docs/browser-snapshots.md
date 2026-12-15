# Browser 快照与恢复设计

## 交付范围

用户可以保存并停止当前 Android 实例，刷新页面或重新打开同一浏览器后，从快照恢复到可操作的应用或桌面。恢复使用新的 emulator Worker、Wasm runtime 和显示端点。快照保存 Guest 内核模型和进程状态，Browser 为其重新配置宿主资源。

| 阶段 | 支持范围 | 完成条件 |
| --- | --- | --- |
| 1 | Chromium、1、2、4 vCPU 的 AArch64 Linux 测试实例、临时 overlay、无交互 TTY | 在真实浏览器中写入 OPFS，结束源 Worker，在新 Worker 恢复进程、文件、内存映射和等待。测试接口也覆盖文件下载、导入与恢复。 |
| 2 | 临时存储的 Android 13、软件 Wayland、私有网络且无外部连接 | 保存启动完成的 Android，恢复后校验 Binder、SurfaceFlinger、前台应用、新帧和触摸。验收通过后在该配置开放 UI。 |
| 3 | Android 持久化 SilkFS `/data` | 快照固定保存时的数据视图。同一快照重复恢复得到独立可写数据卷，并验证 SQLite、mmap 和跨标签页租约。 |
| 4 | Android ANGLE/WebGPU 硬件路径 | Guest 收到图形丢失通知，实测 Android 重新出帧并可交互后，对该配置开放功能。 |

Chromium 是首轮验收对象。其他浏览器按现有运行能力和快照验收结果开放。已提交快照支持下载为文件，用户通过文件选择器在兼容的 Browser 发布版本中导入。公开启动快照从通过验收的 Android 配置开始，由发布构建生成。后台自动保存和 Native/Browser 快照互导留待后续。普通持久化数据导出继续使用现有 TAR/PAX 功能。

### 当前实现

Linux 测试入口通过 `startSnapshotLinux` 启动 AArch64 临时 overlay 实例。SMP 构建在启动和恢复时都读取 URL 的 `vcpus` 参数，支持 1 到 4，默认值为 1。`waitSnapshotReady` 在挂载和恢复完成后确认启动，`saveSnapshot` 请求调度器在安全点暂停，OPFS 提交后结束源会话。此配置支持无交互终端 EOF，无外部网络传输，状态文件上限为 512 MiB。存储 Worker 提供独立的快照列表、下载、导入和删除，Android 产品入口随 Android 验收开放。

真实 Chromium 测试先终止源 Worker，再刷新页面，在新 Worker 继续运行，检查 futex、休眠、终端 EOF、描述符偏移、共享映射和 CoW 数据。测试随后下载同一份快照，在空的 Chromium 配置中导入并再次恢复。独立存储测试覆盖写入未提交时终止 Worker，以及文件下载、兼容性检查和删除。

```sh
python3 tests/snapshots/test_browser_snapshot_storage.py
python3 tests/snapshots/test_browser_live_checkpoint.py \
  --wwwroot artifacts/browser/wwwroot --podish-cli /path/to/Podish.Cli
python3 tests/snapshots/test_browser_smp_live_checkpoint.py \
  --wwwroot artifacts/browser/wwwroot --podish-cli /path/to/Podish.Cli
```

[多核快照测试](../tests/snapshots/test_browser_smp_live_checkpoint.py) 默认分别启动 2 和 4 个 vCPU。[测试客户机](../tests/snapshots/browser-smp-guest.c) 在计算进行中保存快照，随后在新的 Chromium 上下文导入。测试核对恢复后的计算进度、最终校验值和 futex 等待任务的完成标记。它还检查客户机实际看到的 CPU 数量，避免多核请求静默降为单核。

## 运行时边界

当前 Android 由 `AndroidDevices.jsx` 启动，页面通过 `worker-client.js` 调用 `podish-worker.mjs` 和 `BrowserExports.StartStoredImage`。Guest 在 emulator Worker 中以约 8 ms 的 `RunSchedulerSlice` 运行。HTTP 由页面侧 RPC 协作，GPU、JIT 和 OPFS payload 各有自己的 Worker 或共享传输。Native 的入口依赖 POSIX 文件发布并限制了 Browser、TTY 和自定义 rootfs。Browser 用独立入口复用 `GuestProcessGraphCheckpoint`、等待和文件图编解码器。相关实现见 [AndroidDevices.jsx](../Podish.Browser/frontend/src/AndroidDevices.jsx)、[podish-worker.mjs](../Podish.Browser/frontend/public/podish-worker.mjs)、[BrowserExports.cs](../Podish.Browser/BrowserExports.cs) 和 [ContainerRuntimeService.cs](../Podish.Core/ContainerRuntimeService.cs)。

### 如何取得一致状态

1. 前端提交请求，冻结新的触摸、按键、resize 和导航操作。已被接受的触摸先送达结束事件，等 Worker 确认输入水位。之后关闭这次运行的外部输入通道。日志、进度和完成已有工作的回调继续流转。
2. emulator Worker 把请求交给 `ScheduleAtCheckpointBoundary`。在调度器 owner 排空已接受的事件、接纳延迟 futex 唤醒者之后，核对 runnable 队列、计时器和等待图。HTTP、OPFS、Wayland、GPU 各自提供快照准备状态。在途工作完成后可以重试边界。无法重建的持久等待或活跃宿主资源按模块返回具体原因。每次请求有截止时间，持续流量不能让界面无限等候。
3. 达到边界后记录 Guest 时钟，禁止再运行 Guest slice，并将暂停结果返回 JS。后续捕获、流式写入和 OPFS 提交可在暂停期间分批进行。调度器回调内禁止等待一个需要该 Worker 让出事件循环的 Promise。若采用分块读取，必须在同一次冻结内完成，且每个借用的 Guest 页面只在受控的读窗口有效。
4. 在提交前取消或失败时，丢弃临时文件并恢复源实例的调度及输入。只有确认原 Worker 的宿主写入权限和缓冲区状态仍安全时才解冻。GPU 输出 pin 状态无法确认等不可恢复的宿主故障走会话失败处理。提交成功后源实例进入退出流程，再等待存储租约释放。源实例不会从同一暂停点再次执行。

保存并停止与恢复启动各有自己的会话。每个会话生成新的 transport ID，迟到的输入、HTTP 回包、GPU completion 和前端回调按会话身份丢弃。JIT 编译票据和已生成模块随 Worker 生命周期结束，恢复时按本次运行的 CPU 选项重建。

核心层负责安全点、暂停态和 Guest 图。Browser 协调器负责驱动分批捕获、调度恢复、协调各 Worker 并向 UI 报告结果。OPFS 目录服务负责提交、列表、租约和回收。图形及网络适配器负责判定在途操作和构造新宿主端点。

### 模块分工和恢复语义

| 模块 | 保存与重建 |
| --- | --- |
| Scheduler、Binder、进程 | 复用进程图、CPU 寄存器、队列、Guest 时钟、信号、Binder 和受支持等待的编解码。恢复前完成挂载、进程、文件和等待的关联。Host Promise、SAB 位置和 CLR continuation 随 Worker 重建。多核测试在源会话和恢复会话使用相同的 vCPU 数量。CPU 执行选项由恢复运行决定。 |
| VFS、Guest 内存 | 临时 rootfs 使用 Browser overlay 和挂载快照。只读镜像及 clean file-backed 页引用固定镜像内容。文件支持写回时先同步 dirty shared 页。私有 CoW 页按 backing 身份复用，零页使用标记。保留 FD offset 和 mmap 关系。目录查找、已打开文件、VMA 的缺失分别交给各自的文件系统和故障语义。 |
| 文件缺失和 `/sys` | `/sys` 的路径变化按正常 VFS 处理。缺少整份镜像或快照依赖在恢复前报错；可追踪的单个文件按现有身份解析和失效规则处理。新查找不存在时返回 `ENOENT`。已打开的 Hostfs 类失效描述符沿用适用的 I/O 错误，访问失效的文件映射按 Guest VMA 语义递送 `SIGBUS`。普通无映射或保护错误继续走 `SIGSEGV`。 |
| Browser HTTP、网络 | 分开处理启动所需的只读镜像 HTTP 和 Guest 外部连接。等待已进入 Guest 语义的 RPC 完成或到达可重建状态。首期仅允许能够重建的本地 socket 和无外部连接的私有网络；活跃 Tailnet、远端 TCP/WebSocket 等提供可定位的阻止原因。 |
| TTY、输入和画面 | 首阶段用无交互 TTY 的测试入口。Android 阶段逐项确认现有启动规格中的 console、触摸和导航设备及 FD；无法表示的状态在预检指出。新页面创建 canvas 和输入端点。软件 Wayland 复用已存在的 `WaylandServerSession` 编解码边界，补足 `BrowserAndroidDesktop` 的 daemon、socket、对象图和 SHM FD 关联，验收关闭了旧 buffer 后仍能提交新帧。 |
| ANGLE/WebGPU | 源端到达命令与回执边界、收回共享 Wasm 页上的 GPU pin。保留可恢复的 Guest 句柄身份和图形代次。目标新建 GPU Worker、device、queue 与 canvas。已有 Guest EGL 上下文返回 `EGL_CONTEXT_LOST`，GLES 路径报告相应上下文丢失。Guest Vulkan 只有在实际接入该设备路径时才开放，并用 `VK_ERROR_DEVICE_LOST` 通知旧设备。未完成的 fence 必须走错误或丢失路径。后续新建 context 可重新提交。验收重点是 SurfaceFlinger/RenderEngine、系统栏和应用重新显示。 [WebGPU 规范](https://www.w3.org/TR/webgpu/) · [EGL 1.5 规范](https://registry.khronos.org/EGL/specs/eglspec.1.5.pdf#page=17) |

## OPFS、数据一致性与格式

每个快照使用 `podish-snapshots-v1/<snapshot-id>/`。目录内存放独立的 `state.bin`、可选的 SilkFS 数据副本和最后发布的 `commit.json`。快照 ID 由本地生成、验证格式且永不复用，名称仅用于展示。列表只读取已提交的元数据，可据此判断运行时、镜像和渲染配置是否兼容。写入、恢复读取及删除使用同一个快照租约。删除先移除提交文件，再清理内容。清理过程保留租约文件，避免其他标签页为同一 ID 打开另一把锁。

`commit.json` 记录版本、`requestId`、架构、镜像摘要与挂载配置指纹、显示后端、数据模式、创建时间、复制的项目清单、长度和 SHA-256。写入方按块写入快照内容，flush 并关闭内容句柄，最后通过 `createWritable().close()` 发布提交文件。列表只显示有提交记录的快照。恢复前核对提交记录和镜像依赖，校验已保存内容的长度、摘要和格式上限，再启动 Guest。只读镜像页仍按正常缓存和校验路径读取。源会话或页面在提交附近退出时，可按 `requestId` 在目录中查询结果。OPFS 持久性受 origin 存储策略影响，配额估算只用于提示，实际写入错误决定事务结果。 [File System Standard](https://fs.spec.whatwg.org/#api-filesystemfilehandle-createwritable) · [存储配额与回收](https://developer.mozilla.org/en-US/docs/Web/API/Storage_API/Storage_quotas_and_eviction_criteria)

临时存储快照包含 overlay 的变更。持久化 `/data` 阶段在源 Worker 仍持有独占卷租约且 Guest 暂停时，写回脏页并同步 SQLite 元数据和 payload，生成保留 inode 身份的独立卷副本。元数据和外部 `live/<ino>.bin` 由当前卷的拥有者在同一个暂停点复制，避免另开与现有句柄冲突的租约。实现验收须证明 WAL 一致性，以及提交前取消时原卷仍可读写。恢复从快照副本创建新的可写卷，确认恢复运行且新数据卷可用后才启用。原卷和快照副本可以保留并独立使用。 [SilkFS Browser 存储实现](silkfs-unification-phase-b.md)

Browser 使用有版本的容器封装，内部复用 Guest 逻辑图的可用版本。兼容性按 Guest ISA、图格式、rootfs 摘要、设备 ABI 和渲染路径判断。宿主侧 GPU 内容、Tailnet 凭据、存储句柄和 Wasm runtime 随会话重建。Guest RAM 可能含应用的已登录状态，因此快照保存在当前 origin 的本地存储。有界缓冲读写 OPFS 会限制传输开销。由于现有 JSON 进程图会构造页对象，Browser 内存验收还需测量分块页编码和按需恢复的峰值。

## UI

界面沿用当前 Android Settings 对话框与 Welcome 卡片。

| 页面 | 操作和反馈 |
| --- | --- |
| 运行中 → Settings → Snapshots | 主操作 `Save snapshot and stop`。名称默认使用时间，可修改。确认后显示正在准备、写入、停止实例三个阶段。提交前提供 `Cancel`；等待安全点失败时恢复原来的画面及输入，并显示具体阻止原因。 |
| Welcome → Snapshots | 在 `Start Android` 旁提供 `Resume snapshot`。列表显示名称、保存时间、大小和兼容状态。每条已提交快照有 `Download`，列表提供 `Import snapshot`。删除需确认，恢复失败保留选中的快照以便重试。 |
| Welcome → Quick Start | 当前配置匹配发布清单时提供 `Quick Start`，同时显示下载体积或已缓存状态。加载期间显示已验证字节、恢复进度和等待画面。用户可使用 `Start Android` 冷启动，也可通过 `Download startup snapshot` 取得发布包。 |
| 正在恢复 | `Checking snapshot` → `Restoring Android` → `Waiting for Android display`。新 Worker 确认 Guest 已开始运行后，等该会话提交有效的新帧再开放正常输入。长时间没有新帧时显示诊断和停止操作。视觉验收另行验证非黑画面和真实输入结果。 |
| 持久化数据 | 恢复前说明将启用独立的可写副本和保留原数据卷；成功后显示新卷 ID，并展示原卷 ID 以便在现有设置中切回。数据重置单独保留原有入口，作用域限于明确选定的卷。 |

按钮是否可用由当前会话能力和操作状态决定。快照写入期间暂时禁止 Stop、Restart 和 Reset；用户可用快照取消来返回原会话。恢复完成后继续用现有 Android 导航栏与触摸机制，状态变化通过 `role="status"` 提示，失败使用 `role="alert"`。

## 接口草案

页面只持有 ID 和少量元数据。命令使用现有 Worker `invoke` 的请求应答机制，支持进度和单次终态通知。OPFS token 由 Worker 绑定到会话，Managed 层按 token 读写，Guest 不接收浏览器路径。下面的名称描述协议，实现在 Browser exports 中可以保留 C# 命名习惯。

```ts
type SnapshotCommand =
  | { method: 'snapshot.capabilities'; sessionId?: string }
  | { method: 'snapshot.list' }
  | { method: 'snapshot.save'; sessionId: string; requestId: string; name: string }
  | { method: 'snapshot.cancel'; requestId: string }
  | { method: 'snapshot.restore'; snapshotId: string; requestId: string }
  | { method: 'snapshot.export'; snapshotId: string; requestId: string }
  | { method: 'snapshot.import'; uploadId: string; requestId: string }
  | { method: 'snapshot.restorePublished'; releaseSnapshotId: string; requestId: string }
  | { method: 'snapshot.delete'; snapshotId: string };

type SnapshotProgress = {
  requestId: string;
  sessionId?: string;
  phase: 'draining' | 'writing' | 'published' | 'stopped' |
         'exporting' | 'importing' | 'downloading' | 'validating' |
         'restoring' | 'waiting-for-frame';
  completedBytes?: number;
  totalBytes?: number;
};
```

- `capabilities` 返回当前 profile、`canSave`、是否可还原及结构化阻止原因。`list` 返回 `snapshotId`、`name`、`createdAt`、`byteLength`、`imageDigest`、`dataMode` 和兼容判断。
- `save` 接受后按 `requestId` 发事件，终态为 `{ snapshotId, source: 'stopped' }` 或结构化失败。若已提交但数据卷释放未确认，快照仍在列表，UI 显示源会话停止未确认并等候租约，避免启动第二个写者。
- `restore` 只在无运行会话时调用。页面为该请求新建 Worker 并附加新显示端点。Worker 预先打开并验证快照，恢复进程图后才启动 slice，返回新 `sessionId`。源端保存的数据和已有快照在恢复失败后仍可用于重试。
- `export` 返回导出任务或已完成的 OPFS 导出文件 ID。前端用该文件进行本地下载。`import` 读取用户文件的临时 OPFS 上传 ID，验证后返回新的 `snapshotId`。`restorePublished` 只接受当前发布清单中的 ID，并使用同一个恢复入口。
- 同一活动会话仅允许一个更改运行状态的请求。重复 `requestId` 返回同一操作状态。错误回传 `code`、`module`、`retryable` 和可选的 Guest 资源描述，例如 `BUSY`、`UNSUPPORTED_RESOURCE`、`STORAGE_QUOTA`、`VOLUME_IN_USE`、`CORRUPT`、`INCOMPATIBLE_IMAGE`、`UNSUPPORTED_FORMAT` 或 `CANCELLED`。
- 后续接入 `/sys/podish/checkpoint` 时，写入使用同一个边界与提交流程。目标槽位必须由 Browser 会话授权，Guest 仍通过该文件读取当前状态。首批可通过宿主测试接口触发。

```mermaid
sequenceDiagram
    participant UI as Android UI
    participant W as 源 Emulator Worker
    participant K as 源 Guest scheduler
    participant S as OPFS
    participant W2 as 新 Emulator Worker
    UI->>W: 请求保存并停止
    W->>K: 排空输入，申请安全点
    K-->>W: 已冻结，交出 Guest 状态
    W->>S: 分块写入并提交
    alt 提交成功
        W->>K: 结束源会话
        W-->>UI: 快照已发布，源会话已停止
    else 提交前可恢复失败
        W->>K: 解冻源会话
        W-->>UI: 显示失败原因并恢复输入
    end
    UI->>W2: 请求恢复已提交的快照
    W2->>S: 验证并读取快照
    W2->>W2: 重建 Guest 图、调度器与设备
    W2-->>UI: 新会话开始运行并提交画面
```

## 下载与导入

- 快照文件扩展名为 `.podish-snapshot`。封装包含版本、依赖清单、Guest 状态和可选的 SilkFS 卷副本。清单记录镜像与索引摘要、设备 ABI、原始与压缩大小、分块位置及摘要。基础 Android 镜像继续由同一发布提供。下载界面明确显示所需版本和镜像。个人快照可能包含应用登录状态和 `/data`，下载由用户主动触发。
- 导出只读取已经提交的快照。支持文件保存选择器时，在点击 `Download` 时取得文件句柄，再从 OPFS 逐块写入。兼容路径先生成 OPFS 文件，使用该 `File` 创建下载链接。前端保留导出文件直到下载端可以安全释放，采用到期回收处理无法观测结束的下载。取消或磁盘空间不足时保留 OPFS 中的原快照。 [文件保存选择器](https://developer.mozilla.org/en-US/docs/Web/API/Window/showSaveFilePicker)
- 导入先以流式方式写入临时区，并检查清单大小、偏移及范围、解压总量、摘要、格式和镜像依赖。校验完成后使用相同的 OPFS 提交流程，用户从列表主动恢复。个人导入包不进入启动快照目录或部署流程。

## 预构建启动快照与发布管线

公开启动快照使用相同的包格式，来源是无用户数据的发布构建。构建从干净的 Chromium profile、空 `/data` 和已审核的 Release 镜像启动。Guest 和浏览器均不接入用户账号、Tailnet、主机个人目录或发布凭据。构建产物记录镜像构建、Browser runtime 构建、渲染模式、设备配置和启动点。每次从公开包恢复都创建独立的可写数据，用户已有的 `/data` 卷继续按原路径使用。

发布模板还需要验证实例隔离。首次启动可能已经生成设备标识、随机状态或密钥，即使构建从空 `/data` 开始。构建验收应从同一包恢复两个实例，确认需按设备生成的标识、密钥和随机源在新会话得到正确初始化。优先选择生成这些状态之前的启动点。若采用更晚的点，需具体验证触发了相应的 Android 初始化且进程内状态也已更新。

### 构建与验收

1. 在 `.github/workflows/android-browser.yml` 完成 Release runtime 和 ANGLE 审计后，增加可选的启动快照阶段。复用 `android_pages.py` 的镜像准备逻辑，按部署格式生成相同的镜像与索引身份。本地 bundle 与 Pages 可使用不同的基址，兼容性绑定规范化镜像、索引和实际挂载配置。部署包装产生的相对 URL 不参与兼容性身份。
2. 用固定版本 Chromium 和现有 Playwright 启动、里程碑及画面观测脚本启动这套 Release bundle。候选点包括较早、体积较小的可恢复点，以及启动完成且 Launcher 可见的点。按实际可交互时间和网络开销选择。捕获和导出使用正常快照入口，发布包继续通过现有 Release exports 检查。
3. 完全结束源 Worker。用新 Chromium profile 通过 HTTP 读取、校验并恢复候选包，确认有新的可见帧，发送触摸并验证目标 Activity 和画面。对照同版本冷启动，分别测首次下载、校验、恢复、首帧和可交互用时。测试冷缓存、热缓存及受限网络。只有包含首次下载的端到端结果有收益，才对相应配置开放 Quick Start。
4. 把包、SHA-256、启动清单和验收记录作为独立 `andish-browser-startup-snapshots` 工件，与同一个 Browser workflow run 关联。记录精确的镜像构建 ID 和 runtime/快照 ABI，便于 deploy-only 重试校验组合。优先复用已通过的同一发布组合；镜像、runtime、快照 ABI 或设备配置变更时重新生成并验收。 [Browser 构建工作流](../.github/workflows/android-browser.yml) · [现有 Browser 里程碑解析](../tests/android/browser_boot_milestones.py)

### 发布与客户端

| 环节 | 设计 |
| --- | --- |
| 部署输入 | `android-deploy.yml` 从选中的 Browser run 下载快照工件。`deploy_pages.py` 核对其来源、完整摘要和当前 image/runtime/profile 配对。带快照的部署要求工件完整通过验证。未选择快照的发布继续提供冷启动。 |
| R2 | 大包使用 SHA-256 内容寻址，沿用现有 multipart 上传和上传后校验方式。建议同源路由 `/android/snapshots/<sha256>.podish-snapshot`，以不可变缓存、字节 Range 和无内容变换提供。服务路由只接受规范化摘要文件名。 |
| Pages | 先验证 R2 和镜像对象，再随同 runtime 发布 `/android/startup-snapshots.json`。它只包含兼容性、快照 ID、URL、体积、摘要和启动点，按发布更新并重新验证缓存。验证使用精确的 HEAD、首尾 Range、块摘要以及真实快照恢复。保留前一版引用的大包，供已打开的页面和回滚使用。 |
| 浏览器 | Quick Start 读取当前发布清单，按当前渲染模式和设备配置选择匹配项，再按块下载到 OPFS。通过长度和摘要校验后才将缓存标记为可用。首版从完整验证的本地包启动，后续按首启数据决定是否做分块断点续传或分段恢复。匹配失败、网络中断或内容损坏时提供冷启动入口。手动下载与 Quick Start 使用同一个发布包。 |

启动清单使用应用同源的 Release 发布配置，包摘要验证独立于 R2 对象的 ETag。Pages 部署继续使用现有受控入口。Pages 的单文件资产上限为 25 MiB，因此这里只部署清单和前端/runtime 资产。 [Andish 发布约定](release.md#web-build-and-deployment) · [Pages 资产限制](https://developers.cloudflare.com/pages/platform/limits/)

## 验收矩阵

| 场景 | 判定 |
| --- | --- |
| Linux 真浏览器 | 前后不同 Worker，关闭旧标签页并重新打开同一 origin。校验 PID/TID、memfd 共享计数、阻塞 futex、定时器和 FD offset。测试 CoW、零页、dirty shared 回写，以及路径消失、旧 FD 和失效 mmap 的返回值或信号。 |
| 在途命令 | 快照撞上触摸、HTTP、GPU readback、fence 和 OPFS 写入时，已接受工作只执行一次。过期回调不进入新会话，准备超时后安全解冻或明确终止。 |
| 提交故障 | 在写入、flush、提交前后终止 Worker，注入 quota 错误、损坏内容、镜像摘要变化和受限内存。旧快照继续可用，半成品不显示，刷新能找回已提交记录。同一快照在两次恢复中可重复使用。 |
| Android 软件 | 分别在早期 init、完全启动后的 Launcher 和前台 Settings 保存。在新 Worker 中核对 Binder 调用、SurfaceFlinger、新的可见 SHM 帧、状态栏与壁纸，发送 Home 和触摸并确认新 Activity 与可见新帧。 |
| 持久化 `/data` | 保存前创建 WAL、打开未链接文件并修改 shared mmap。覆盖 lease 冲突、卷复制中断、同一快照重复恢复、恢复前后原卷内容。没有相应编解码支持的打开对象应在预检明确拒绝。 |
| Android WebGPU | Guest 探针确认旧 EGL context、同步对象首次使用的错误和新 context 可绘制。检查旧 GPU Worker 清退后才释放 pin。用真正的 Android 验收桌面、系统栏和输入，分别记录 SurfaceFlinger、SystemUI 和 zygote PID。 |
| 下载与导入 | 下载、存盘、在干净 Browser profile 导入并恢复。覆盖大包、取消、回收、截断、错误摘要、错误镜像，以及导出时源快照仍可恢复。 |
| 启动快照发布 | 对照冷启动与下载加恢复。覆盖冷缓存、热缓存、限速、缺包、坏 Range、缓存被回收、版本错配和回滚。检查模板内容，并验证两次 Quick Start 的可写状态与设备级身份独立。 |
| UI 与性能 | 复用现有 Browser UI 自动化框架覆盖保存、取消、刷新、恢复、故障与键盘导航。以同镜像及 1.5 GiB Guest 配额对照冷启动，分别测安全点等待、暂停写入、镜像校验、进程图恢复、首个非黑新帧、可交互时间、OPFS 字节和 Wasm 内存峰值。按热缓存与冷缓存分别采样。 |

交付验收要求真实浏览器仍能在原 Guest 内存配额下完成恢复。可交互时间以输入产生新的 Android 前台 Activity 和可见帧判定。首轮测量建立基线后再设用时与存储预算。[现有 Browser 启动与 UI 测试入口](../tests/android/browser-device-ui.py)
