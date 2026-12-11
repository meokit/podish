# Android 13 Native Zink：无 transform feedback 的 GLES 3.0 兼容模式

## 决策与边界

目标是最大化现代游戏兼容性，而不是宣称 GLES 3.0 一致性认证。
Native Zink/KosmicKrisp 在其余 Mesa ES 3.0 版本条件满足时允许创建 ES 3.0
上下文，transform feedback（TF）能力保持为实测的不支持；
只有应用实际请求 TF 操作时返回 `GL_INVALID_OPERATION`（`0x0502`）。
不修改游戏 APK、不伪造 EGL alpha=0、条目或扩展，不使用
`MESA_GLES_VERSION_OVERRIDE`。不放开 ES 3.1/3.2 或桌面 GL 的 TF 门槛。
ANGLE Metal、Direct Vulkan、Browser 和 Android guest EGL 实现保持原样。

### Host Mesa 25.0.7

`scripts/apple/host-zink/mesa-es3-without-tf.patch` 由
`prepare-host-zink.sh` 纳入补丁内容寻址的 source ID，并在原有三个补丁之后应用。
Mesa 原始 archive SHA-256 校验通过。
- Zink 在 Apple 私有构建中，当 Gallium 的
  `max_stream_output_buffers == 0` 时设置独立能力标记
  `podish_es3_without_tf`，不修改 TF buffer 数量、TF 扩展支持位或 Vulkan feature。
  单独、交错 TF component 上限也显式为零；原有 Gallium 默认值不是
  此设备具备的真实 TF 能力。
- `st_init_limits` 将该标记传至 gl constants（包括 DRI 的 contextless capability
  检测和真实上下文初始化）。`compute_version_es2` **只**允许该标记替代
  ES 3.0 的 `EXT_transform_feedback` 条件；ES 3.1 仍显式要求 TF。
  其余原有 Mesa 条件不变：half-float vertex、internalformat query、
  map-buffer-range、shader texture LOD、float/half-float textures、RG、
  depth-buffer float、FBO、sRGB、packed float、array/shared-exponent、
  instancing、UBO、SNORM、fixed primitive restart、depth cube、2:10:10:10、
  至少四个 color attachments，等等。旧、新 profile 实测表明其余这一组条件通过。
  Mesa 自己注明该版本条件表未必穷尽整个 GLES 规范；
  这里不宣称所有非 TF 特性已通过 CTS。
- `get.c` 允许 ES 3.0 查询 TF limits 和 rasterizer discard
  （后者不依赖实际 TF 操作）；未设置 `EXT_transform_feedback`。
  Mesa 对十个 TF 专用 checked entry points 也显式拒绝，保护直接 Host GL 调用。
- Zink 的 `check_base_requirements` 对 `fillModeNonSolid`、
  `VK_EXT_custom_border_color` 缺口打印警告，而不是版本/初始化硬 gate（ES 3.0 core 不包含桌面 polygon mode
  或 texture border color API）；
  `VK_EXT_depth_clip_enable` 缺口映射到 `depth_clip_disable` capability，
  渲染时仍可能出现警告。实测新旧框架相同警告。没有假设这些 Vulkan
  特性可用，也不将已有的潜在渲染限制归因于 TF 修复。

### C# Host / Guest 桥接

保留 `HostGlLibrary.SupportsEs3` 的函数指针及实际 ES2|ES3 pbuffer
config 检查，保留 `CreateContext` 的 EGL 版本检查。
首次真实 make-current 的 Zink guest ES3 context 上查询
`GL_MAX_TRANSFORM_FEEDBACK_SEPARATE_ATTRIBS` 并检查 GL error；
只有采样到正值且无 error 才认为 TF 可用。探测发生在任何 guest GL
命令前，不将探测本身的错误留给 guest。
每个 context 存储探测结果，未影响 ANGLE、ES2 或不同共享上下文。

`AngleDevice` 在普通及 PGR1/managed dispatch 之前检查：
若实际是 TF 请求且该 context 无 TF，使用 `Flag(context, InvalidOperation)`
并记录 API 名和错误。未调用 native TF 实现、未读写 guest 输出指针，
不修改 program/TF state。正常错误的 sticky/读取逻辑不变；
`glGetError` 读取后清除。未更动 G13 的 `ZinkMipmapsPending` 分支。

| Opcode | 独立 TF API |
|---:|---|
| 239 | glBeginTransformFeedback |
| 240 | glEndTransformFeedback |
| 243 | glTransformFeedbackVaryings |
| 244 | glGetTransformFeedbackVarying |
| 296 | glBindTransformFeedback |
| 297 | glDeleteTransformFeedbacks |
| 298 | glGenTransformFeedbacks |
| 299 | glIsTransformFeedback |
| 300 | glPauseTransformFeedback |
| 301 | glResumeTransformFeedback |

共享调用根据 **实际 target** 拦截，而不是按整个函数拒绝：
`GL_TRANSFORM_FEEDBACK_BUFFER` 的 bind/data/subdata/map/flush/unmap/
buffer parameter/pointer、bind range/base，以及 copy source/destination；
`GL_TRANSFORM_FEEDBACK_PRIMITIVES_WRITTEN` 的 begin/end/get query；
indexed TF buffer binding/start/size 查询。UBO、PBO、普通 buffer、
occlusion query、GL_RASTERIZER_DISCARD 及 TF limits 的查询不因缺 TF 被拒绝。
Guest `EGL_CONFORMANT` 仍为 0（Zink 没有一致性认证）。

## 验证

外部独立证据目录：`/private/tmp/podish-zink-es3.loBLyg/`。
Native Release CLI（AArch64 JIT、3m preset）与新签名框架
`host-zink/macosx/PodishHostZink.framework/` 位于该目录。
旧证据目录和签名输入 APK 为只读。
最终补丁去除 diff 文件的空白 context marker 后，重新应用并逐文件 cmp，
结果与实际编译的 Mesa 源字节完全一致（`patch-equivalence.log`）。

### 真实 Host EGL 与 Guest EGL

| 项目 | 旧 Zink | 新 Zink | ANGLE Metal 对照 |
|---|---|---|---|
| Host EGL renderable（含桌面 GL/ES1） | 0x0d | 0x4d | 支持 ES3 |
| ES3 创建 | EGL_BAD_CONFIG 0x3005 | EGL_SUCCESS 0x3000 | EGL_SUCCESS |
| 实际 GL/GLSL | ES 2.0 / ESSL 1.0 | ES 3.0 / ESSL 3.00 | ES 3.0 / ESSL 3.00 |
| ESSL 300 vertex 编译 | 失败（ES2 context） | 成功 | 成功 |
| TF separate attribs / separate components / interleaved components | 未创建 ES3 | 0 / 0 / 0，无 query error | 4 / 4 / 128 |
| GL_EXT_transform_feedback | — | 不暴露 | 不暴露（core TF 可用） |
| 直接 glGenTransformFeedbacks | — | 0x0502、不生成对象 | GL_NO_ERROR，生成对象 |
| Guest EGL_RENDERABLE_TYPE | 0x04 | 0x44 | 0x44 |
| Guest exact A=0 RGB888 + depth>=16 | 无 | 无 | 无 |

证据：`old-egl.json`、`new-egl.json`、`angle-egl.json`、
`headless-final-{zink,angle}.log`。Host Mesa 自身 RGB888 无 alpha
pbuffer 此时也带 ES3 bit；这**不等于**桥接提供真正 RGB888 guest surface。
Guest 实际仍返回 RGBA8（A=8），未伪造 A=0。
Mesa raw EGL config 的 upstream `Conformant = ClientAPIs` 不作为一致性证据；
对外的 Podish guest EGL 明确报告 0。

### 回归门禁

- `run-aarch64-headless.sh`：Native Zink 和 Native ANGLE 均退出 0。
  `es3.c` 增加十个 TF 专用入口和 TF buffer/query target 负向用例：
  每次 GL error 恰为 0x0502、随后清除，TF limits 全零；立即在**同一**
  ES3 context 正常 link program 和执行非 TF 绘制。ANGLE 正向实际捕获
  float 0.25（含 pause/resume、map readback）。
  增加实际 ESSL 300 UBO + sampler2D/sampler object + instanced draw
  绿色像素检查；原有 3D texture、integer attributes、PBO/
  buffer mapping、sync、shared contexts、高地址数组、反向 blit 全通过。
  `tf-engine-final.log` 逐条记录十个 TF API 及所有上述共享 buffer/query 入口的 0x0502；
  同时独立的 rasterizer discard 状态查询成功。
  第二个上下文独立检测。两端 glyph alpha 与 glyph-mipmap-update 通过：
  Zink 的 sprite=0,0,255，glyph=255,255,255，edge=0，GL error=0。
- Native PGR1 reader/writer（两后端、ES2 与 ES3）均退出 0。
  `pgr1-{zink,angle}-{reader,writer}.log` 与
  `pgr1-es3-{zink,angle}-{reader,writer}.log`。
  ES3 reader indexed/joined extension queries 一致、八次实际 GPU publication
  及精确 GPU sample；writer 在 ES3 下验证真实 FBO 输出、fence、
  reader retirement、三个 GPU compositions。无 shm relay。
- i386 Native Zink selection：双架构 Release CLI + 克隆 glibc fixture，
  `selection-retry.exit=0`，正确识别 0x44、实际 renderer，拒绝相对或空 ICD 路径。
- Python unittest：`tests/gles` 17、`tests/android` 26、
  `tests/android/games` 28，全通过。
- .NET：双架构 `Fiberish.Tests` 2613 pass、1 条既有 skip、0 fail；
  `Podish.Wayland.Tests` 49 pass、`Fiberish.SilkFS.Tests` 14 pass。
  首次误用 Android-only 编译配置运行通用 i386 测试失败，保留该日志；
  以双架构重跑全部通过，不掩盖误配置。
- Stage 2 P02：新 Zink framework + 新 Release CLI，`p02-zink.exit=0`，
  `PRODUCER_LIFECYCLE_AND_HOST_CHECKPOINTS_PASS`。实际 app GL readback
  60+1+60、strict monotonic；touch、pause/stop/resume、back/destroy
  全通过。3/3 center+barcode 像素 QA PASS，实际查看三个 PNG；6 个观测点 SystemUI 同一 PID，
  无异常死亡，121 次目标尺寸 GPU transfers。LMKD 连接失败、SLOW OOM ADJ、
  ART checksum mismatch、traced_probes、rild 与 vold EBUSY 均为 0。不是连续 presented frame/FPS
  认证。见 `p02-zink/summary.json` 与保存的 PNG。

## 实际游戏复测

基线 `tests/android/games/run.py` 对本地 Godot Native Zink 仍有历史 E02
`NOT_SUPPORTED` 短路，且 CTS 的一次性 immersive 教程确认仅开放 Browser。
按本次限制不修改该目录。外部 `run-zink-games.py` 复用原 runner，仅在本次
隔离、可丢弃 Native trial 中取消陈旧 E02 短路并可显式使用原 CTS
初始化（写入、读回 `immersive_mode_confirmations=confirmed`）。
其余签名、固定 provenance、实际启动、Activity 门禁、截图及日志原样使用。
保存原 runner summary；审图判定单列于 `visual-qa.json`。

- **Unciv 5.0.5 G13：无回归。** 首轮实际 Android immersive confirmation
  遮挡语言界面（`unciv/modal-live.png`）；不把遮挡画面记为成功。
  新 disposable trial 使用 CTS 初始化后，`unciv-confirmed.exit=0`，
  原 renderer log 明确 Zink / guest ES 2.0。实际查看
  `unciv-confirmed/native-window.png`：方向正确，顶部说明文字、
  English (100%)、Français (99.9%)、Bahasa Indonesia (99.9%)、
  Italiano (99.8%) 与 Pick language 按钮均完整可读，国旗和字形无缺失。
  仅判定 G13 语言选择画面，不宣称完整玩法。
- **Godot Squash Compatibility（E02）：ES3 正向出图。**
  `godot-squash.exit=0`；CTS 初始化读回 confirmed，真实 Activity 已
  focused/resumed/drawn。应用日志 `PODISH_GAME_RENDERER rd=false
  api=OpenGL ES 3.0 Mesa 25.0.7 device=zink ...`；Godot 实际
  `OpenGL API OpenGL ES 3.0 Mesa 25.0.7 - Compatibility`，主循环开始。
  已实际查看 `godot-squash/native-window.png`：四角橙色立柱与投影、
  左上 Score: 0、居中 Press Space or Enter to retry 均正向可读，
  未发现翻转或黑/白屏。该图为游戏 retry 页面，不是完整玩法、输入成功
  或 FPS 证据。Godot 明确警告 MSAA 不支持，未伪造该能力。
  两游戏的 guest screencap 生成零字节文件，因此审图只采用 PID 定位的
  真实 native compositor PNG，不将无效 guest 截图记为 PASS。

- **Mindustry 1116（E01）：仍阻塞，不伪造 A=0。**
  新 Zink 的 ES3 config bit 已向 guest 实际暴露（0x44），但 RGB888
  chooser 的返回 config 仍为 A=8；游戏需要 exact A=0。
  APK 真实安装后日志 `creating OpenGL ES 3.0 context`，
  `Before eglCreateContext 3: EGL error: 0x3004`，
  随后 GLThread `java.lang.IllegalArgumentException`，栈位于
  `EGLImpl._eglCreateContext`。runner `FAIL_APP_CRASH`，exit 1；
  无共享平台故障。实际查看 `mindustry/native-window.png` 是退出后的
  Android Launcher，不是游戏画面。E02 已解决不代表 E01 解决；
  真实 RGBX/opaque surface 仍是独立工作。
- **Godot TPS Compatibility：ES3 门禁通过，游戏场景仍阻塞。**
  466 MiB 签名 APK 不修改。使用 `overlay-silkfs` 磁盘后端
  （独立于 guest 2048 MiB 内存预算；不是 4 GiB 持久化配额试验）。
  guest 启动时实际 `df -k /data` 报告约 720,023,416 KiB 可用，
  成功安装（INSTALL_RC=0）并启动（START_RC=0）。
  CTS immersive 初始化读回 confirmed。真实应用日志
  `OpenGL API OpenGL ES 3.0 Mesa 25.0.7 - Compatibility`、
  `PODISH_GAME_RENDERER rd=false api=OpenGL ES 3.0 Mesa 25.0.7 device=zink ...`，
  程序主循环开始。实际查看 `godot-tps-capacity/native-window.png`：
  均匀深灰背景、无菜单及场景几何；**不判定视觉通过**。
  日志明确缺少 `CompressedTexture2D` 的 loader/导入资源
  `res://menu/experiment.hdr`、`res://menu/floor.png`，
  导致 `menu.tscn` 加载失败及 null instance 的 instantiate script error。
  与先前记录的 TPS 资源导入缺口一致；不能据此宣称 TPS 完整兼容，
  也不能将资源错误当作 TF 或 EGL version gate 的失败。
  首次 runner 误传不支持的 4096 MiB **内存**选项，在 argparse 阶段
  拒绝（未运行 APK）；修正使用实际磁盘容量的 `godot-tps-capacity.exit=0`
  记录才是本次真实运行结果。

## 自检与交付

- 签名输入四 APK 运行前后 SHA-256 全一致（`apk-before.sha256`、
  `apk-after-check.log`、`apk-final-check.log`）。
- framework ad-hoc codesign verify --deep --strict 通过。
- guest 来源 logcat / runner / 文本证据扫描真实 host user、hostname、
  绝对账户路径、worktree 路径：`CLEAN_NO_HOST_INFO`；
  原始 host engine 日志为外部诊断数据，不纳入仓库。
- `sha256.txt` 覆盖实际测试 CLI、framework、Mesa archive、
  可复验代码 diff、测试日志、截图、QA、游戏签名检查及 gate summary；
  `shasum -a 256 -c sha256.txt` 自检通过。
- 限定文件范围，`git diff --check` 通过；既有游戏兼容 ledger 未修改。

**结论：** E02 的 Native Zink ES3 上下文/ESSL 300/普通 GLES3 调用门禁已实现
并通过真实双后端回归；缺失的 TF 不被伪造，按实际调用明确报错。
Squash 正向可读，G13 与 P02 无回归。Mindustry E01、TPS 资源加载仍独立开放。
未宣称完整 GLES CTS、游戏完整玩法或性能通过。
