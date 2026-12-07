# Android 13 游戏兼容性第一轮：问题收敛与后续跟踪

评估日期：2026-12-07；评估基线：`a87d0195`（`feature/android13-emulator`）。本文是本轮的结项问题台账，不替代 [逐次实验和证据记录](android13-game-admission.md)。旧 admission matrix 是历史快照，不能用作本轮末尾的状态。未在本次整理中重新启动 Android、复现宿主故障或运行性能负载。

后续独立分支实测：[P01/P03 Browser 平台健康与 Activity 生命周期](android13-browser-platform-lifecycle-p0.md)：P01 的 eager-Zygote 镜像迁移、KeyChain provider 修复与 Shattered Pixel Dungeon 真实入口焦点/画面门禁已验证并合入。本节及下方矩阵保留原评估基线的历史结论和“关闭”定义。

**Stage 2 完整源码镜像与 S03 VFS 修复更新（2026-12-07）：**
- **P02（Stage 2 正式镜像 Native ANGLE 与 Zink）：关闭（已验证）。** 基于完整 dexpreopt 的 `m systemimage vendorimage`（含 `0003`、`0006` init、`0002` vold 与 `external/perfetto/0001` 停用 `traced_probes` 自启）串行通过 `run-android-frame-lifecycle.py`（未用 Stage 1 overlay），两后端均 exit 0 / `PRODUCER_LIFECYCLE_AND_HOST_CHECKPOINTS_PASS`、60+1+60 帧、3/3 像素/条码 QA、SystemUI 全程单一连续 PID；日志中 `Failed to connect to lmkd`、`SLOW OOM ADJ`、ART `ClassLoaderContext checksum mismatch`、`traced_probes`/`rild` 均为 **0**（S03 VFS 修复合入后已复跑两后端全回归 PASS，同时 `vold` bind `EBUSY` 归零；证据 `/private/tmp/podish-stage2-verify.nueA0D/`、`/private/tmp/podish-s03-verify.Dy3VaG/`）。
- **P03（Stage 2 物理裁剪 Browser 自动门禁）：关闭（已验证）。** 先在 `51947f6b` 修复 Browser runner 在 phase3 有限 logcat 滚动后直接使用当阶段 `dumpsys input` BLAST frame 边界解析（仍严格 fail-closed）；再使用零 whiteout 物理裁剪后的 Stage 2 Browser 镜像（tar 缩减 220.819 MiB 文件负载，未额外做 eager 迁移或 overlay）跑通未修改原 runner，直接返回 **exit 0** / `PRODUCER_LIFECYCLE_AND_HOST_CHECKPOINTS_PASS`、3/3 像素/条码 QA（center RGB `(21,38,30)`、bits `001111`）、真实 Canvas 触摸送达；LMKD/SLOW OOM/ART mismatch/`traced_probes`/`rild` 均为 **0**（证据 `/private/tmp/podish-p03-stage2-verify.kdSLgc/`；详见 [Browser 专项报告](android13-browser-platform-lifecycle-p0.md#stage-2-full-image-browser-verification-2026-12-07)）。
- **P01（Stage 2 Browser SPD 回归）：入场与平台健康 PASS；菜单转入仍为 `NOT_ESTABLISHED`。** 使用已校验 Stage 2 lifecycle Browser 镜像完成 SPD 3.3.8 回归：`AndroidKeyStoreProvider` 与 `KeyChainService` 正常，0 fatal/crash dialog，0 LMKD/SLOW OOM/ART mismatch，15/15 游戏焦点，Entry 清晰渲染并送出单次静态图标 ROI canvas 点击（点击后仍停在入口，无 gameplay/FPS 结论）。
- **S03（Fiberish VFS 挂载身份修复与 Native/SilkFS 实测）：部分关闭（Native 临时与持久化 SilkFS `StorageProbe` 通过；Browser S03 与 Luanti 待测）。** 根因定位为 `/mnt/user/0` → `/storage` bind 后 `SyscallHandlers.Filesystem` / `SysMount` 与 `AttachDetachedMount` 误用全局 `Dentry.IsMounted` 代替 `(parentMount, dentry)` 占用判定，`Mount.Detach` 又无条件清除 `IsMounted`；已在 `744e86cc` 修复（`Fiberish.Core/` 与 18 项挂载身份专项/全量 `.NET` 测试）。复用原 Stage 2 镜像（未改 `0002` `vold` 补丁、未重编 AOSP）实测：临时 guest 与持久化 SilkFS 卷冷重启 `vold` `EBUSY` 归 0、`emulated;0 MOUNTED`、`StorageProbe` `getExternalFilesDir(null)` 读写通过、三路径 inode/设备号/内容/属主 `10077:10077:0700` 一致、UID 2000 读写拒绝、`sm unmount/mount` 保留数据、两独立设备卷 SQLite 无串写。Browser 侧受限于诊断 logcat 未包含 `vold` 标签尚缺实测证明，Luanti 5.18.1 真实 APK 及完整 per-app FUSE scoped storage 等价性仍未宣称。

Stage 1 历史记录目录 `/private/tmp/podish-p03-verify.4cjmZ8/`；Stage 2 与 S03 证据目录分别位于 `/private/tmp/podish-aosp-stage2.LgzOBo/`、`/private/tmp/podish-stage2-verify.nueA0D/`、`/private/tmp/podish-p03-stage2-verify.kdSLgc/` 与 `/private/tmp/podish-s03-verify.Dy3VaG/`。

## 1. 判断标准与结论

- **关闭（已验证）**：具体根因已修复、修复进入主线、真实相关回归通过；不意味着整个游戏或全部 API 已覆盖。
- **部分关闭**：已修复具体缺陷，但旧游戏路径、跨后端部署、相邻合法用法或重要验收尚缺证据。
- **缓解**：只使测试/开发可继续，并不证明生产问题被修复。
- **待解决／待验证**：仍阻塞普通功能，或者仅有现象、源代码补丁但没有实际已部署的证明。

优先级：P0 = 阻塞共同平台或端到端验收，P1 = 明确游戏／产品能力缺口，P2 = 可延后但应保留跟踪项。

本轮最重要的成果是 Browser ANGLE 的默认 SurfaceView 黑屏、输入设备发现与真实触摸、普通 GLES 读回，以及 Native 导入 Vulkan backing 所有权修复。**尚没有任何游戏通过完整 gameplay gate，也没有可比较的游戏 FPS。** 修复后的 Browser 已证明 60+1 个实际 GPU 读回帧、两个真实可见检查点和触摸；不等同于 61 个去重的实际显示帧，也没有完整前后台切换验收。

## 2. 已修复与缓解方案审计

| ID | 问题 / 适用范围 | 已合入方案及实际依据 | 完备性与跟踪决策 |
|---|---|---|---|
| G01 | Native EGLImage 完整 texture upload 被拒，Android hardware bitmap 初始化受阻 | `ce5cd9eb`；真实 ANGLE/Zink 完整 RGBA8 上传、像素、fence 和 publication 通过；初期 SystemUI uploader 错误不再出现 | **关闭**已支持的完整 level-0 RGBA/UBYTE 路径。partial update 仍不支持；有实际合法应用需求再扩展（P2），不强行扩大能力。 |
| G02 | GLES2 RGBA8/RGB8 renderbuffer 能力被过滤，Skia/HWUI 初始化失败 | `3cbbc07c`；两 Native 驱动实际能力查询和 renderbuffer 像素通过，旧共同 HWUI 初始化失败消失 | **关闭**该能力发布错误。后续 Native SystemUI 生命周期事件应另列，不能认为仍是同一 HWUI 问题。 |
| G03 | Native ANGLE 未绘制过默认 FBO 的合法首次 swap/copy 失败 | `9195734f`；真实 fresh surface、已有 private FBO、正常像素与 stock SF/HWC 回归通过，SPD 不再出现该首帧错误 | **关闭**。正常 draw / empty first swap 纳入常规 GPU suite。 |
| G04 | Native GLES EGLImage writer 行方向被额外翻转 | `7f28c3b6`；两后端非对称纹理行、正确 SF 截图和旧 GLES 组件回归通过 | **部分关闭**。底层 row-order 契约已验证；早期倒置的 Godot GLES 游戏因后续 Activity 阻塞未重新达到有效场景，待 P0 平台修复后做一次正向场景验收。不能将这一修复推及 Native Vulkan 的独立方向问题。 |
| G05 | Browser GLES2 client-memory vertex arrays 与 sparse EBO 未正确桥接 | `6d97fe88`；真实高地址 interleaved client attributes、VBO/EBO 正常功能及旧 ES3/window 回归通过；SPD 修后真实入口文字可见 | **关闭**已支持的正常 GLES2 client-array 路径。Native Zink Unciv 缺字仍是独立未解决项（G13）。 |
| G06 | Browser glReadPixels 不导出／不回传 | `0c61bf25`；实际 GLES2/3 color readback、pack alignment/row/skips、padding、真实 Activity 60 帧读回通过 | **关闭** client-memory color readback；PBO 与 depth/stencil 当前明确不支持（P2，需按真实应用或 GLES 能力契约补齐）。其他尚未测试的格式不宣称全部支持。 |
| G07 | Browser GLSL shift count 转 WGSL 类型不符合要求 | `811a379d`（ANGLE 0016）；真实标量/向量、signed/unsigned、compound 结果和旧 GPU 回归通过 | **关闭**已验证的转换。升级 ANGLE 时确认 patch 是否被上游吸收。 |
| G08 | Browser 默认下层 SurfaceView 黑屏、HWUI 透明 hole 丢失 | `17f91a36`（ANGLE 0017）；定向实际后端证据归因 pipeline 切换的 active vertex slot 状态；真实双 SurfaceView 两个颜色、CLEAR/SRC 和 Button 输入 A/B 均通过 | **关闭**已定位的根因。不是 SurfaceFlinger 流程或一般 alpha 错误；保留同一普通双 view 验收作为门禁，不继续堆叠先前已通过的排除式组件。 |
| G09 | Browser 非索引绘制后延迟 EBO dirty 状态丢失 | `fc9e9874`（ANGLE 0018）；独立普通 EBO 像素回归、既有五项 GPU 回归、修后 Activity 无 vertex/index binding 错误 | **关闭**该独立状态错误。与 G08 一起保留正常回归，不认为整个 ANGLE WebGPU backend 已完备。 |
| G10 | Vulkan 导入 GPU backing 文件生命周期错误 | `1d6cf7a0`，独立 owner file / mapping hold 所有权；主线重新构建 52/52 定向通过。独立分支的 Godot Mobile Vulkan 原始报告已实际出图且没有此次宿主故障 | **部分关闭**：根因的窄修复已合；独立分支实测并非主线最终精确代码组合的完整 ICD 验收，且图像方向错误。保留主线正常生命周期回归；不把未合入的 native 守卫、allocation 延迟释放当成已上线方案。原宿主故障调查保持暂停，不安排故障复现。 |
| I01 | Browser 实际镜像 init 删除输入节点 | 已有源码 `be2cfc25`；`c0d7527b` 将同一 rc patch 应用于真实 indexed image；`4c36336f` 实测 EventHub/InputReader；`ba6ebd86` 双 view 实际 Button，最终 Activity 实际 touch PASS | **部分关闭（部署）**。patched fixture 已真实解决；标准镜像流水线仍应确保 rc patch 随镜像发布，记录版本/哈希，避免回归为旧镜像。只在 tested input profile 内主张正确。P1。 |
| S01 | statfs/fstatfs 固定 256 MiB／128 MiB 可用，阻塞 APK 安装 | `b92bd168` 真实 mount/backend 容量；6 新 ABI tests、1954 VFS/Syscalls、256 Core；`7de61e0f` disk overlay，STK 与 TPS 真安装成功；`fb3ecad8` Browser 真实 quota 和使用量下降 | **关闭**虚假容量问题。STK 后来的 guest SIGILL 不是 storage regression。容量架构和产品配额仍另列 S02/S03。 |
| Q01 | 首次沉浸式全屏教学提示阻塞 fresh 游戏试验 | `a7842e84` 显式 CTS 测试初始化；`a87d0195` 实测原值空串、读回 confirmed、无后续该窗口焦点 | **缓解完整、生产 UI 未关闭**。仅 disposable opt-in 测试；默认不变。真实提示控件未正确显示的现象仍保留为 P2 UI 验收，不与 KeyChain 应用错误混同，不修改其他提示。 |
| Q02 | 少量截图和日志不足以定位 GPU 缺陷 | Inspector 1.9.0 pinned worker 接入 `72c059f4`、离线分析 `9c2f2b09`、有界 rearm `8b973dbd`；实际 45 pass/34 draw | **缓解**诊断能力，不是无扰动可靠 benchmark。完整抓帧曾产生实际扰动，在线试验已停止；保留离线分析、简单 smoke、必要定向日志。不能把抓帧中的附带异常归为生产故障。 |

## 3. 尚未解决的跟踪项（按优先级）

| ID / 优先级 | 范围与实际证据 | 现有缓解的局限 | 下一步验收条件 |
|---|---|---|---|
| P01 / P0 | Browser 普通框架健康与窗口焦点：SPD 与 Unciv 实际安装/启动成功，`Application Error: com.android.keychain` 占焦点 | CTS 只解决全屏教学提示；系统应用错误的原因尚未证明。未操作错误窗口 | **Stage 2 Browser 平台健康与 SPD 回归 PASS**（`AndroidKeyStoreProvider` / `KeyChainService` 正常、0 fatal/crash、15/15 游戏焦点、入口渲染清晰；见开头更新，使用诊断 lifecycle adapter）。Unciv 与 SPD 进菜单/完整游戏仍独立待测。 |
| P02 / P0 | Native ANGLE 与 Zink：SystemUI binder death → KeyguardService disconnect → sleep/pause，普通 Activity 随后无法连续运行 | G01/G02 解决早期 HWUI 缺陷；foreground KEEP_SCREEN_ON 控制未解决。不能把 P01 与 P02 当成同一根因 | **Stage 2 完整源码镜像门禁已关闭（ANGLE 与 Zink 均 PASS）**（无需 Stage 1 overlay，0 LMKD/OOM/checksum mismatch/`traced_probes`/`rild`/`vold` EBUSY；S03 VFS 修复后已复跑两后端全通过）。 |
| P03 / P0 | Browser 完整 Activity lifecycle：两项 GPU 状态修复后，真实 60+1 和触摸均通过，HOME 后 PAUSE gate 未过 | 早期一次 guest input control 完成 121 readback 但黑屏且非 canvas touch；不能代替修后完整生命周期 | **Stage 2 物理裁剪 Browser 自动门禁已关闭（PASS，exit 0）**（`51947f6b` 修复 phase3 BLAST 边界解析后，未修改原 runner 直接输出 `PRODUCER_LIFECYCLE_AND_HOST_CHECKPOINTS_PASS`，3/3 像素/条码 QA PASS，0 ART mismatch）。 |
| P04 / P1 | APK/fixture 与生产制品一致性：patched redroid input、ANGLE 0016–0018 分别在独立 publish 验收 | 旧 Browser 镜像未带输入 rc，独立 publish 不保证标准产品制品同步 | 记录标准构建的源码/补丁/ABI/renderer/镜像/wasm 哈希；Stage 2 已产出同源构建/物理裁剪制品与 SHA-256 追溯；仍待标准化发布流水线与 Native ANGLE 构建产物追溯整合。 |
| S02 / P1 | Native Overlay tmpfs 仍使用独立 2 GiB memory context 而 guest 配置 1536 MiB；Browser TPS 466 MiB APK 在真实默认 quota 下安装不足 | S01 已报告真实容量，disk overlay 只是 Native 测试选择，不是统一 Android storage 产品设计 | 与 storage 专项对齐 root overlay、独立 /data、quota、实际使用/available、持久化与 Browser backend；按产品明确配置并验证正常大 APK 安装/重启。不要捏造空间或绕过 PackageInstaller。 |
| S03 / P1 | Luanti stock vold emulated external volume 缺失，getExternalFilesDir() null | `28ccbd8a` 应用专用目录源码 patch 已在主线，但实际 fixture 未部署由其构建的 vold；早期独立探针不代表真实服务已验证 | **部分关闭（Stage 2 Native 临时与持久化 SilkFS `StorageProbe` 通过）**：`744e86cc` 修复 Fiberish VFS `(parentMount, dentry)` 挂载点身份后，Stage 2 真实 `vold` bind `EBUSY` 归 0、`emulated;0 MOUNTED`、UID 2000 隔离与冷重启/多卷隔离通过；待补 Browser S03 实测与 Luanti 5.18.1 真实 APK 验收（仍不宣称完整 per-app FUSE scoped storage 等价）。 |
| E01 / P1 | Mindustry exact RGB888 alpha=0 + GLES3 EGL config，Native ANGLE 无实际 alpha0 config，Native Zink guest 仅 ES2 | 真实 EGL config 枚举已记录；不伪造 opaque config 或改变签名 APK。Browser 上次退出未证明同一 EGL 原因 | 真实 RGBX/opaque surface 语义与合成/实际 config 枚举，真实 GLES3 能力；重新运行该正常游戏，按实际后端错误分别归因。 |
| E02 / P1 | Native Zink guest GLES3 profile 缺口；Godot Compatibility GLES3/Mindustry 受限 | native driver 实际支持的能力不等于 guest 桥接已实现 | 实际 GLES3 context、资源/API、着色器及 window/present 验收后再广告，不把 Zink ES2 游戏失败归咎于全部 native driver。 |
| C01 / P1 | STK Native ANGLE 和 Browser 在安装成功后都出现 guest SDLTimer SIGILL | 容量错误已修；根因尚未确证，无 FPS | 交给 CPU/平台正常指令与计时能力的防御性维护工作；待普通合法功能证据和修复后再进行正常游戏验收。不要重复相同已阻塞游戏。 |
| C02 / P1 | Browser Godot Squash 旧试验出现 AudioTrack guest fatal；Native Godot 另有 Activity pause/stop 后 guest trap | 不同事件，不能推断音频、CPU 或 SystemUI 共有根因 | 正常音频/Activity 组件健康及实际 game renderer/scene/input 证据；与平台专项协调。 |
| G11 / P1 | Native Vulkan Godot Mobile 实际出图但上下颠倒 | G10 修所有权，G04 是独立 GLES writer 方向修复；当前 Vulkan 方向未修 | 使用现有正常 Vulkan/PGR1 非对称图像的 render/copy/present 行方向验收后再看实际场景；不全局翻转，不动已正确的 GL/PGR1 consumer。 |
| G12 / P2 | Native guest screencap 0 字节，linear gralloc 拒绝 stock usage 0xb33 | host window/canvas capture 可用于视觉 QA，但不证明 guest screenshot API 正常 | 如需 Android screenshot/录屏支持，再按真实 gralloc usage 和 CPU/GPU 同步语义设计、验证实际非空 screenshot；不要仅为 runner 放开 usage。 |
| G13 / P1 | Unciv Native Zink 的真实语言界面缺文字；Browser 原 black 已有通用修复但新场景被系统错误窗口挡住 | 普通 glyph/atlas/mixed batch 均真实 PASS，尚无实际 Unciv 根因；游戏未改 | 待 P0 健康平台后复测同一正常界面；若缺字仍存在，直接对实际绘制做定向分析，不再堆叠一般 glyph 控制。 |
| G14 / P2 | Browser 直接 Vulkan 不支持；Native Vulkan 除上述 Godot 外的游戏尚未证明实际 renderer | 明确标记 NOT_SUPPORTED／NOT_RUN，不以 GLES fallback 伪装 Vulkan | 由产品决定是否新增 Browser Vulkan 功能；Native 先通过已有正常 Vulkan GPU 和方向验收再逐个扩大兼容矩阵。 |
| Q03 / P1 | 游戏真实流程／性能不可比较：尚无完整游戏 pass、固定场景 seed/save、音频、重启恢复 | QA runner 审核当前 PNG、实际焦点、ROI 与输入，固定 demo export，数据分层记录；日志和 timestamps 有部分缺失 | 首个真实游戏通过完整场景前后台及输入门禁；固定 seed/save、统一设备 profile、15s warmup + 60s×3（沿用原实验方案），记录实际 per-app present 时序和 host/guest profile。不得从 refresh、desired、readback 或全 display queue 数量推算游戏 FPS。 |

P01–P03 共同平台门禁已在 Stage 2 源码构建与物理裁剪镜像上全部通过（P02 Native ANGLE/Zink 完整源码镜像 PASS，并在 S03 VFS 修复 `744e86cc` 后复跑全通过；P03 Browser 原自动 runner exit 0 PASS；P01 Browser SPD 入口/焦点/KeyChain 回归 PASS），仍不据此宣称完整游戏玩法/FPS 或跨全站全部服务兼容。S03 已完成 `Fiberish.Core` VFS 挂载身份修复与 Native 临时 / 持久化 SilkFS `StorageProbe` 验收；后续重点转向 Browser 侧 S03 / Luanti 5.18.1 外部存储验收、S02（大 APK 配额与存储产品化）、E01/E02/G11/G13/C01/C02 与第二轮按需 A/B 裁剪，并在共享台账中继续保持已有真实边界与独立证据口径。

P02 专项与 Stage 2 正式镜像验收见 [Native SystemUI lifecycle](android13-native-systemui-lifecycle.md#stage-2-complete-source-image-acceptance-2026-12-07)，P01/P03 Stage 2 Browser 专项证据见 [Browser 平台健康与 Activity 生命周期](android13-browser-platform-lifecycle-p0.md#stage-2-full-image-browser-verification-2026-12-07)，S03 实测与 SilkFS 隔离证据位于 `/private/tmp/podish-s03-verify.Dy3VaG/`。**2026-12-07 Stage 2 总结**：关闭 `WITH_DEXPREOPT=false`、新增 `external/perfetto/0001` 停用 `traced_probes` 自启并物理裁剪 Browser tarfs（去除 220.819 MiB 文件负载、0 whiteouts）后，Native ANGLE/Zink（60+1+60 读回、真实触摸、HOME/QuickstepLauncher、重入恢复、3/3 像素/条码 QA、SystemUI 连续单一 PID `361`/`363`）与 Browser P03（原 runner 直接 `exit 0`、`phase3` 解析当阶段 `dumpsys input` BLAST frame、3/3 QA PASS、真实 Canvas 触控）均一次通过；全部实测中 `Failed to connect to lmkd`、`SLOW OOM ADJ`、ART `ClassLoaderContext checksum mismatch`、`traced_probes`、`rild` 均为 **0**。合入 `744e86cc` 修复 Fiberish VFS `(parentMount, dentry)` 挂载点身份后，Stage 2 Native 临时 guest、持久化 SilkFS 卷冷重启、两独立设备卷隔离及 ANGLE/Zink P02 全回归均已通过且 `vold` bind `EBUSY` 归 0。Browser S03、Luanti 5.18.1 真实 APK、游戏玩法/FPS、连续去重显示帧及完整 per-app FUSE scoped storage 等价性仍不在本阶段宣称通过范围内。

## 4. 游戏矩阵（本轮末尾实际已知状态，不作新测试推断）

| 游戏 | Native ANGLE | Native Zink | Browser GLES | Native direct Vulkan |
|---|---|---|---|---|
| SPD 3.3.8 | 启动、GLES2；旧黑屏／系统提示，P02 | 启动、GLES2；旧黑屏，P02 | 修后实际标题/介绍/入口可见；CTS 已确认；KeyChain 焦点阻塞 | 未测 |
| Mindustry 160.8 | EGL config 不匹配 | EGL context 失败，ES3 gap | 旧启动 clean exit；修后未测 | 未测 |
| STK 1.5 | disk-backed 安装、ES3 renderer 后 SDLTimer SIGILL | 未测 | 真实容量安装后 SDLTimer SIGILL；修后未测 | APK 含 Vulkan code，但未实际验收 renderer |
| Luanti 5.18.1 | 已观察 stock vold external directory 失败 | 等 S03 | 等 S03 | 未测 |
| Godot Squash | 旧 GLES3 游戏倒置；G04 修后未完成有效场景 | GLES3 profile 不支持 | 旧 AudioTrack guest fatal；修后未测 | 独立修复分支实际 Mobile Vulkan 1.4 出图，方向失败；主线仅正常窄修复回归 |
| Unciv 5.0.5 | 焦点未过 | 旧部分 UI，缺字；重试未过 | 修后安装/启动，但 KeyChain 焦点阻塞，无视觉 PASS | 未测 |
| Godot TPS | disk-backed 安装、GLES3 renderer，灰屏 | GLES3 profile 不支持 | 默认真实 quota 安装不足 | 未测 |
| GRID Autosport | 许可待定 | 许可待定 | 许可待定 | 许可待定 |

Browser direct Vulkan 整列 NOT_SUPPORTED；不等同于 Browser ANGLE WebGPU 的 GLES 桥接。旧结论不是对新修复或新镜像的重新测量。GRID 在合法可用测试素材与授权确定前继续保留 PENDING_LICENSE。

## 5. 建议保留的最小回归门禁与证据

- 常规源码/构建：Python generator、ABI 与 Native/Browser publish；相关 Core、Wayland、PGR1 正常功能回归。已有测试按缺陷对应关系选择，不再构造一套重叠驱动验证器或无限扩充组件组合。
- Browser 正常 GPU：旧 client/readback/shift/window/index binding tests，真实 dual SurfaceView、真实 frame lifecycle；游戏用正向场景及实际可见输入。Inspector 默认关闭，仅定向诊断时使用。
- Native 正常 GPU：真实 RGB8/RGBA8、EGLImage upload/row order、正常 fence/present；imported backing owner/mapping 独立引用与 VMA ownership helper 正常回归。更复杂生命周期提案保持独立，不因原始故障修复而自动合入。
- 证据按试验保存 APK/renderer/镜像/wasm 版本、独立 QA、截图 SHA256、原始 guest/host 日志、退出原因与时间戳时钟域。不能将验证/diagnostic 构建的采样与正式性能比较混用。
- 本轮主要本地 artifact root：`/private/tmp/podish-game-hwui-debug.qswy0C/`，其中 `browser-surface-order-slot-fix/`、`frame-lifecycle-browser-fixed-slots-index/`、`shattered-browser-cts-scene/`、`unciv-browser-fixed-scene/` 为关键最终证据；原始首轮见详细实验报告。独立 Vulkan 正常出图报告附图 `/private/tmp/vulkan-rootcause-repro/head-jit-run4/native-window.png`。这些是临时目录，应在后续归档时保留稳定 artifact manifest、代表性截图与日志（不提交原始 APK、签名密钥、整块镜像或大抓帧文件，不自动公开任何本地制品）。
- 原始宿主故障相关实验保持暂停，本台账只评估已提交的防御性修复和正常回归。不得因为已有窄修复便声称所有不可信 Guest 或一般 Vulkan 生命周期已得到证明。
