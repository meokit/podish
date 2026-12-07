# Android 13 — Q03 物理显示反馈与 HWC retire

基线 `97de645e598d7ad5b0ae5adc6311fd2617644046`，专项分支
`fix/q03-physical-present`。独立证据目录名
`podish-physical-present.MXEmXF`（绝对路径见交付摘要，下文证据路径相对该根）。
本专项直接处理 [Round-5 §3](android13-present-and-reentry.md#3-实际显示语义并未因此解决)
遗留的真实显示语义问题。不要将 GPU 上传、Wayland buffer release、frame callback、
虚拟 KMS flip 或重复的 display refresh 当作新的应用帧实际显示。

## 1. 语义与架构

分离三种时间/事件：

* **BO 可复用**：保留旧的 producer/consumer lease 与 GPU 完成 serial/sync，
  仅在 GPU 不再读取旧 BO 后发送 explicit immediate release。此事件不声明显示。
* **实际显示 outcome**：每个新的 surface attachment 有唯一 surface ID 与 lease
  token。渲染线程保留待提交的最新 attachment；A 被 B 覆盖且未进入真实输出提交时
  A 立即 discarded（时间为零）。捕获绘制快照后 receipt 与该次输出提交绑定，
  不能被后续 surface 替换、复用或异步回调重新归属。静止画面重新绘制、mapping
  更新、frame callback 或 vblank 不产生新 attachment 的 displayed 时间。
* **HWC1 retire**：stock HWC2-on-1 适配器会延迟前一帧的 retire，并将该信号用于
  client-target BO 可复用。对应帧 N 的 retire 仅在 N 的 BO 安全和 N+1 的真实
  replacement outcome 两项均已明确后才结束。对于 N+1 displayed，保存 Metal/EGL
  物理时间；对于 N+1 discarded，成功完成仅表示 BO 可复用，timestamp=0，
  不表示显示。独立 `wp_presentation` 对 N+1 发送 discarded。

Apple Vulkan compositor 在 Mesa WSI 保存与**确切 VkSwapchainKHR/VkImage** 绑定
的 CAMetalDrawable 引用，直至队列 present/release。Diligent 内部记录实际 VkResult，
而非把其 void Present 返回或 GPU submission serial 当作成功。C++ compositor 为当前
drawable 注册 `addPresentedHandler`，仅实际 positive `presentedTime` 且队列
Present 成功（含非错误的 SUBOPTIMAL）才回报 displayed。拒绝超过当前时钟、早于该次
提交的时间，缺失 drawable、失败、未收到正面确认、清理或超时均 discarded。GPU
完成序号仍用于原有 BO release；二者各自独立。原生 handler 只持有独立反馈对象，不
持有已经销毁的 compositor，Apple 动态库回调代码不在 handler 仍可能运行时卸载。

CLI 和 Native desktop 使用同一个 renderer feedback 和 per-surface tracker；隐藏、移除、
import 失败、无有效 draw、输出不可呈现等路径 discarded。Virtual KMS / ANGLE 输出
尝试 EGL_ANDROID_get_frame_timestamps 的 DISPLAY_PRESENT_TIME 并在 swap 前获取
exact frame ID、成功 swap 后异步轮询其时间；只接受同一 monotonic 时间域且在当前
swap 之后的实际时间。后端不支持该扩展或时间属性时没有正面显示证据，明确
discarded，绝不把虚拟 flip 的毫秒数或 EGL swap return 当作物理时间。隐藏及零尺寸
窗口 Present 返回 false；重新可见时允许 redraw 但不伪造旧 lease 的新显示时间。

`wp_presentation` v1 广告 CLOCK_MONOTONIC=1，反馈 object 绑定下一次新 attachment；
presented 包含 sec_hi/sec_lo/nsec，不猜测 refresh/MSC/flags；discarded 不带时间。
Android HWC 利用私有 `podish_hwc_retirement_v1` 将独立的 virtual sync_file fd
交给 host，同时请求标准 wp_presentation。监听 release 与 feedback 的对象表独立，
确保延迟反馈不占用 8 个 BO reuse slots。旧 direct/probe dma-buf API 仍返回原本
只用于 BO 复用的 release fence；Native HWC 使用新 retire API，未修改 WebGPU
HWC 分支，SHM fallback 没有可信独立 retire 时返回 -1。

## 2. Stock adapter 的真实限制及 RED → 修复

实际 ReDroid HWC1→HWC2-on-1 adapter 继续冻结于 Stage-2 根文件系统，未重编
vendor.img 或修改 guest 提交器。这个 adapter 的 display retire 同时承担 client-target
release，并跨帧延迟；从 HWC1 不可能为 SurfaceFlinger 独立、零失真地报告每个
应用 layer 的实际显示与独立 BO 安全信号。**不能将 SF raw actual 时间序列自动
宣称为 per-app 真实 FPS。** Host/Wayland exact lease 的正面反馈及 discarded
才是独立物理证据。

初次真实 P02（`p02-angle-2/`）采用 discarded retire=-EIO。证据中 host 和 guest
101 条正面显示时间逐一匹配，20 条 discarded 时间全零；然而 stock adapter 又将
这个 error fence 作为 client-target release 传回 GPU producer，下一次 acquire 合并
继承错误，实际出现反复 `GPU acquire fence failed` 与 Wayland connection ended。
初次试验主动停止并保留日志，不作为 P02 lifecycle PASS。该结果证明只用 error
fence 区分丢帧不适用于 frozen stock adapter。

协调人授权极窄修改 `VirtualGpuSyncFile.cs`：host-only completion
`SignalAt(timestampNs)` 和 `SignalDiscardedRetirement()`，不新增/改动 guest ioctl。
后者仅在明确 discarded 且已满足安全条件时以 status=1、timestamp=0 结束，
避免毒化后续 acquire。普通 guest SIGNAL、GPU signal 或 error 保留首次完成时间，
已有 ABI 测试不变。由于外部准确时间可早于 delivery/merge 时刻，仅对这种 fence
禁用 pending leaf 的已完成 peer 省略优化，真实 merge 仍取 max 时间并传播真实错误。
修复后双架构 CLI 诊断（`p02-angle-final/`）确认 315 条 guest feedback，
240 displayed/75 discarded；240 条 positive timestamp 匹配 host、严格递增、
无未来时间、0 GPU acquire fence failed、0 Wayland reconnect。此轮有其他高负载
全系统试验并行，system_server/ART 多次重启，不能作为完整 lifecycle 验收。
随后以单独 AArch64-only CLI 及独占 Native 验证时段重试。

## 3. 时钟域及独立构建

guest `SysClockGetTime64(CLOCK_MONOTONIC)` 使用 Stopwatch ticks/frequency
转换，与 VirtualGpuFence 单调纳秒域相同。独立同进程探针 `clock-probe.log`
实测 10/10 次 CACurrentMediaTime 与 mach_absolute_time(timebase)
均在 Stopwatch 前后采样区间内；CLOCK_UPTIME_RAW 同量纲，未发现跨参考原点偏移。
实际 HWC 每次 displayed feedback 同时记录 guest CLOCK_MONOTONIC 接收时刻，
验证没有未来时戳，避免把 log wall clock 用于比较。

独立重编 Mesa/KosmicKrisp、Diligent 与 PodishCompositor；首次 native build
暴露 WSI 函数前置声明缺失，修复后实际 macOS arm64 构建成功。
`patch-check.2.log` 记录 Mesa patch 应用，`compositor-build-final.log` 为最终
构建。独立 Android API 33 NDK r27d 严格 Werror HWC 构建成功。
HEAD 未改动的 `graphics/guest` 重新生成 adapter，SHA-256
`81069704ca137ec62cae097568a048b7f151f768acc305fb5321d2bd08b91786`，
与 Round-5 修复后验证输入逐字节一致；未修改 guest EGL/ANGLE 回归范围。

Stage-2 原 native-rootfs.tar SHA-256
`694d26a93aaccb8fa9713a92f180d9bdc5f9524797f7b18f55889106697af3be`。
APK、ANGLE、Godot export manifest 和 rootfs 只读比对 8/8 通过：
`input-integrity.json`。初次复制先前已脱敏 fixture 的 OCI index 不可加载，
以原冻结 tar 重新执行未经修改的 prepare-stage2-native-fixture.py，明确保留失败
`p02-angle/` 日志，不改输入。新 fixture 只覆盖新构建 HWC 和 SHA 匹配的
HEAD guest adapter/thunks，其余来自冻结根文件系统。

双架构 .NET 回归的 native lib SHA-256
`119915d0b0479aabef120205992068cc71229c902e6a111a20d0debd94a1177b`；
最终 AArch64-only CLI 与 Round-5 已实机验收的 native lib 完全相同
`3f5c54434a1b1286d1ed9c33030e0d0866f745c75242a5776b40b40714483ca4`，
排除 emulator 核心构建变体混淆。

最终实际运行的二进制校验如下（完整发布目录 52 项及 SHA 验证见
`runtime-final-sha256.txt` / `runtime-final-sha256-verification.log`）：

| 产物 | SHA-256 |
|---|---|
| Podish.Cli.dll | `45967990f8b21c316306e80586ac44753fee8f75b724eae0b70eee31dfe6c3c3` |
| Podish.Core.dll | `335dac2bed81bdba09d975dc128dd538e207c34998176f63a31aaa87937d2c16` |
| PodishCompositor | `fca37d306cbb8e2d8458d6e68fc5c86d13dc1ff3a916c5b1b79f1135034f6f17` |
| PodishKosmicKrisp | `1a811abe1eb873ac71ea0cf48fe01aede00e0c163416b8bf3918f9c7858fe3eb` |
| hwcomposer.podish.so | `5e9cd89d335f0c01adbb9f38db43d936d0f53b67d7e0087cc942257e676e95a4` |
| libGLES_podish_host.so | `81069704ca137ec62cae097568a048b7f151f768acc305fb5321d2bd08b91786` |
| libGLES_podish_thunks.so | `615d1d1a919a00e551dc68e4bc3a512134c7eab9913fa3f99f98eab431f52dbe` |

AArch64-only fixture 必须以同构建的 CLI 重新 import，OCI key 为 arm64；
复用 dual import 的 fixture 元数据不可加载，`p02-angle-aarch64/` 保留了此
未开始 guest 的失败。最终 `fixture-aarch64/` 从同一冻结 tar 独立生成。


## 4. 单元测试与全回归

先写 exact receipt tracker 的 RED 测试（缺少现有支持，编译失败，
`tracker-red.log`），实现后独立 GREEN 3/3；随后扩充真实 Wayland wire / explicit
release / frame tick / no-new-attachment 的测试。Fiberish.Tests 专项通过实际
AArch64 guest SYNC_IOC_FILE_INFO 和 CLOCK_MONOTONIC 验证两个完成事件任意
顺序、discarded 无时戳、同域显示时间及 merge保留后完成 peer。未修改既有
PresentFenceTimestampTests。

使用独立 APFS SDK 克隆，TMPDIR 无末尾斜杠，--disable-build-servers，顺序运行
测试项目，已独立重编 dual native（回归重用该份已构建 native，不重复改动）。
6 个 .NET 项目：

| 项目 | PASS | SKIP | FAIL |
|---|---:|---:|---:|
| Fiberish.Tests | 2626 | 1 | 0 |
| Fiberish.X86.Tests | 3277 | 0 | 0 |
| Fiberish.SilkFS.Tests | 14 | 0 | 0 |
| Podish.Wayland.Tests | 53 | 0 | 0 |
| Podish.Pulse.Tests | 53 | 0 | 0 |
| Podish.PerfTools.Tests | 32 | 0 | 0 |
| 合计 | 6055 | 1 | 0 |

Native desktop 的 GLES 配置随 Fiberish.Tests 编译；独立 Vulkan 配置
`regression/native-vulkan-compile.log` 编译 0 errors。Python tests/android
26/26、games 72/72、gles 18/18、vulkan 2/2，共 118/118 PASS。
测试只读运行，未修改游戏 runner/采样解析器。

## 5. 实机验收（独立验证时段）

### 5.1 P02 Native ANGLE & Zink

最终 AArch64-only 运行 `p02-angle-clean/` 和 `p02-zink-clean/` 均
`PRODUCER_LIFECYCLE_AND_HOST_CHECKPOINTS_PASS`，60+1+60 的 app GL
readback 连号、单调，3/3 像素 QA，SystemUI PID 全程稳定，实际触摸、HOME、
HOT、恢复、Back/Destroy 全通过。每次关键 PNG 全部亲自审图，
各运行的 `operator-visual-review.md` 记录 SHA-256 与视觉判定。

| 指标 | ANGLE | Zink |
|---|---:|---:|
| HOT WaitTime | 392 ms | 297 ms |
| HWC wp_presentation 反馈 | 474 | 447 |
| displayed / discarded | 435 / 39 | 402 / 45 |
| 丢弃时戳全零 | 是 | 是 |
| displayed 严格递增、无未来时间 | 是 | 是 |
| 正面 guest timestamp 与 host exact lease 匹配 | 435/435 | 402/402 |
| guest callback 接收延迟 median | 3.476 ms | 3.462 ms |
| phase1 SF finite actual / 匹配物理时戳 | 59 / 59 | 57 / 57 |
| touch SF finite actual / 匹配物理时戳 | 59 / 59 | 57 / 57 |
| background SF rows | 0 | 0 |
| phase3 SF finite actual / 匹配物理时戳 | 60 / 60 | 60 / 60 |

touch 阶段的 positive SF actual 仍是 phase1 历史，不是新 touch 的
物理证据。ANGLE 的新 phase2 desired=1037223188382291，actual=0，
host lease185 经 draw 后收到非正面物理 outcome 并明确 discarded，
没有伪造新 actual。touch PNG 可见正确的蓝紫色 seq1，说明窗口缓冲内容
已经改变，但 macOS 窗口截图并不能独立证明物理曝光。
Zink 同样未凭静止画面创造新 actual。完整原始账本：
`physical-feedback-guest.json`、`physical-feedback-host.json`、
`physical-feedback-summary.json`，包括 boot/HOME 非 app layer 合成帧。
其中 P02 所有 352 行有限 nonzero SF reported actual（含重复历史）
均与真实物理反馈完全相等；不把这些累计行数当作独立应用帧数。

### 5.2 SPD 3.3.8 Native ANGLE

`spd/` 真机进入第一层，Warrior 向右、向下两步（地图坐标相对移动
32px），标准三窗后 HOME，同 PID 热重入（HOT WaitTime 318 ms），
左移动再次确认交互。原始 operator approval 全部绑定当前 PNG SHA，
每个关键画面及 before-action PNG 均亲自打开。首个入口透明背景动画
导致 target region 改变，runner 明确未触摸；重新审图后选择实际入口图标，
未将失败触摸当成成功。

标准 15.044543042 s 预热，固定目标 SurfaceView BLAST #116，3/3 测得
`MEASURED_STANDARD_PROTOCOL`，且每个 SF unique actual 与精确 HWC
物理时间集合逐一相等。三窗内整个 Android output 的正面物理时间数也
恰与目标 layer unique actual 相同。注意这是此场景的对照事实，不代表
stock adapter 对任意合成场景有独立 per-app fence 的能力。

| 窗 [CLOCK_MONOTONIC ns 半开区间] | 实际 s | queries / 原始行 | actual=0 / pending / finite | unique in-window / exact HWC match | FPS | p95 ms / stall |
|---|---:|---:|---:|---:|---:|---:|
| [1037733413641541,1037793413641541) | 60.575633750 | 84 / 10668 | 0 / 78 / 10590 | 2912 / 2912 | 48.533333 | 41.666542 / 0 |
| [1037802909853458,1037862909853458) | 60.227145958 | 83 / 10541 | 0 / 78 / 10463 | 2820 / 2820 | 47.000000 | 41.666583 / 2 |
| [1037871610766666,1037931610766666) | 60.199546834 | 84 / 10668 | 8 / 83 / 10577 | 2836 / 2836 | 47.266667 | 40.689541 / 0 |

三窗均无观察到夹在首末正面反馈 seq 中间的 discarded；实际 cadence
低于名义 60 Hz，不把缺少的 VSYNC 次数当成准确丢帧数，也不将 parser
stall=2 解释成设备丢帧。原始 parser 明确 dropped_frames=null。
完整运行 HWC 可解析的 24354 条 outcome（24306 displayed、48 discarded，
终止时一条截断 displayed 日志没有接收时间，明确排除）；accepted
positive 均严格递增且不晚于 guest 接收时间、discarded 全零，
接收延迟 median 1.644583 ms。游戏 runner 固定 INFO host logging，
故游戏端独立证据为真实 guest wp_presentation request/response sequence，
P02 debug 对照已验证与 host surface/lease 一一对应，不能把没有 host
debug 日志误报成 0 host display。完整采样原始行、解析结果、
`physical-feedback-summary.json` 及 `operator-visual-review.md` 均保留。

### 5.3 Unciv 5.0.5 Native ANGLE — 静止 vs 交互

`unciv/` 真实 English、Version 5.0.5、新游戏设置、Tiny/Generated
Rectangular Pangaea，清空随机 seed 后输入并提交 **49301**（原始
`scene-16-raw.png` 清楚显示 49301）。随机文明 Ethiopia，Turn 0，
Warrior 两次实际移动：2/2 → 1/2 → Settler 自动选中，周边资源/海岸
被揭示。不是复用历史截图。稳定地图采样前后亲审 PNG，玩法状态保持不变。

预热 15.057385 s；固定 SurfaceView BLAST #116，所有三窗 collector OK，
无新 finite nonzero actual in-window，严格 parser 输出 UNAVAILABLE
（0/3，可用新帧少于两帧，**不是 0 FPS**）。每窗 112 个唯一旧 positive
历史，均匹配独立 HWC 物理反馈。

| 窗 [CLOCK_MONOTONIC ns] | 实际 s | queries / 原始行 | actual=0 / pending / finite | 窗内新 actual / 全输出新 displayed |
|---|---:|---:|---:|---:|
| [1038669724777583,1038729724777583) | 60.729602292 | 87 / 11049 | 1305 / 0 / 9744 | 0 / 0 |
| [1038738481767291,1038798481767291) | 60.163152334 | 86 / 10922 | 1290 / 0 / 9632 | 0 / 0 |
| [1038806543140875,1038866543140875) | 60.144858750 | 86 / 10922 | 1290 / 0 / 9632 | 0 / 0 |

真实交互对照：第一次/第二次移动箭头触发后 8 秒诊断区间内分别
有 33/31 个正面 HWC 反馈。三窗结束后现场 tap Found city，
`scene-28-raw.png` 确认 Addis Ababa 建成、领土和 Pick a tech/
Pick construction UI 变更（此前 `scene-27-raw.png` 为静止 Settler）。
新物理显示 timestamp=1038900479086250，晚于本次输入的 host
monotonic 时间1038897358000000，明确不是旧静止历史。该比较为单一
Android 输出反馈，不把所有系统 UI 帧自动归属于应用。
完整运行 2880 个 HWC outcome：2437 displayed、443 discarded；
strict monotonic、无未来时间、discarded 全零。图像 SHA 和人工判断见
`operator-visual-review.md`，实际内容状态对照与 raw histories 均保留。

### 5.4 Godot Squash GLES Native ANGLE

`godot/` 固定已审核本地 export APK，初始 arena、Score0、retry prompt
实际显示，HOME 到 launcher，热重入恢复同一 arena，HOT **208 ms**
（TotalTime177 ms，优于此前本机 590 ms 对照；不声称不同机器的时延 SLA）。
重入后的 KEYCODE_ENTER 发送与 guest rc0，`scene-05-raw.png` 亲审
真实白色竞技场、中央黄色玩家、右上蓝色敌人、retry prompt 消失；
末尾截图后来又回到 retry（未继续游戏控制），并非重入 splash 或错误的
旧图。此项按真实 HOME/重入/输入和画面验收 PASS。

未经修改的 runner callback 子快照为空，明确保留
`Q03_LIFECYCLE_CALLBACKS_UNAVAILABLE` 和 JSON
`pause_stop_and_reentry_evidenced=false`，未修改 parser 结果。
独立复核完整 `android-trial/output/logcat.txt`，同 PID 1726、
Activity token 102344133，唯一 `am_proc_start` 于行14243，
`wm_on_resume_called` 行14581 → `wm_on_paused_called` 行26260 →
`wm_on_stop_called` 行26341 → `wm_on_resume_called` 行28316，
期间无 app process restart；与 HOME/前台截图与 am start HOT 交叉证实。
因此不是仅凭 HOT 退出码承认生命周期。Enter host monotonic
1039150779000000 后 8 秒内，394 个正面物理反馈，首个
1039150788958166；共 5667 个完整 HWC outcome（5612 displayed、
55 discarded，排除终止时截断的一行），严格递增、无未来、discarded
全零。此验收未执行 Godot FPS 采样，不宣称 Godot Q03 FPS。

## 6. 验收边界与交付

* **Apple Vulkan compositor / Wayland 正面物理反馈已闭环**：支持逐
  surface/lease displayed(timestampNs) 或 discarded；P02 双 backend 的
  实际有限 SF actual 及 SPD 三窗的全部 unique actual 与真实 HWC
  时间匹配，Unciv 无提交时没有新 actual，真实交互产生新反馈。
* **Buffer release 与 HWC retire 分离已闭环**：fence 仅在旧 BO 安全
  加替换 outcome 明确后完成；discarded 零时戳、无 error poisoning。
  Stock HWC2-on-1 的跨帧保留及 client target reuse 语义仍存在，
  无法给出任意复杂合成场景独立、完全无损的 per-app HWC2 presentFence。
  不把窗口截图、driver present return、GPU copy completion 或 refresh
  计数冒充真实上屏。P02 touch 没有正面物理时戳，明确保留为未知。
* **Virtual KMS/EGL 限制**：实现基于实际 EGL frame ID 的
  DISPLAY_PRESENT_TIME 接口，并对隐藏、失败、无支持走 discarded。
  独立 host capability probe（`egl-angle-capability.json`、
  `egl-zink-capability.json`）实测本机固定 ANGLE Metal 和 Zink EGL
  均**不广告** EGL_ANDROID_get_frame_timestamps，所以该预览路径
  在本机没有可验证的 positive actual 时间，不能宣称该后端已实现
  无条件物理时戳。实际 P02/游戏均使用 Apple Vulkan compositor，
  Native ANGLE/Zink 是 guest GLES backend，二者不能混淆。
* 所有请求的实机 Native 实例运行完毕并退出，已通知协调人释放
  单实例验收时段。未修改固定 rootfs、Browser、Fiberish.Core、
  graphics/guest、graphics/bridge、ANGLE Host 边界或游戏 runner，
  唯一追加范围是协调人批准的 VirtualGpuSyncFile host-only 窄接口。
  未提交任何构建产物。

最终完整 32/32 冻结输入/实际挂载 rootfs 与 HWC/EGL adapter SHA
一致（`post-validation-input-integrity.json`），最终运行后二进制清单
再次校验全 OK；PresentFenceTimestampTests + 新 PhysicalPresentSemanticsTests
单独回归 9/9 PASS；Python 四套在最终 HWC 源码后再运行均 PASS。

证据文本隐私扫描通过（`CLEAN_NO_HOST_INFO`、`host-info-scan.json`；
零保留宿主身份匹配）。首轮脱敏统计见 `redaction-initial-summary.json`；
原始未脱敏文本仅保存在本地排除目录 raw-scratch，不属于共享证据。
最终清单 `sha256.txt` 和 `sha256-verification.log` 覆盖已选择的证据文件，
二进制完整性校验不等同于二进制字符串隐私扫描；范围与排除项见
`manifest-scope.json`。源码范围验证及 `git diff --check 97de645e` 均通过。
