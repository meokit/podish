# Android 13 — Q03 present 时戳与 Native GLES HOME 重入

## 范围与结论边界

基线 `ec74c08da8f18109c884f9b75cf0a750ddccb028`，分支
`fix/q03-present-and-native-reentry`。本专项将下列三个验收项分开：

1. Linux sync_file ABI 能否返回真实、非零的 fence 完成时间；
2. Native GLES 游戏 HOME、pause、stop、热重入后的实际画面是否恢复；
3. Q03 标准窗口是否采得足以证明目标游戏实际 present 的时间序列和 FPS。

第一项的修复已有合成 RED/GREEN 及真实 Android SurfaceFlinger 对照证据；
第二项的 guest EGL 锁竞争已定位并窄修，Godot 和 SPD 的真实画面与
热重入后输入恢复，P02 的既有生命周期通过状态保持。第三项中 SPD 原始
Q03 parser 三窗均测得严格递增且非零有限的 layer reported actual，
Unciv 的静止场景则仅旧历史、无窗内新值。已有 Native HWC1→HWC2
适配链路缺少可证明的逐帧显示反馈，不能把 release fence 时间、
Wayland frame callback、虚拟刷新频率或 host 上传/显示队列计数冒充
真实游戏 FPS。真实逐帧显示语义仍 BLOCKED。

证据根为本专项独立临时目录（见交付摘要）；下文路径均相对该目录。
此前 Q03 的输入和结果只读。固定 Round-2 Stage-2 Native rootfs、SDK、APK
及 HWC/ANGLE 资产用于独立构建和实测，未修改禁止范围内的 Browser、
WebGPU、Fiberish.Core、libfibercpu、游戏工具与主兼容性跟踪文档。用户后续
明确授权检查并窄修 `graphics/guest/egl.c`，但没有扩大到 Host CLI/Display
或重新实现 HWC2。构建、试验和回归登记如下；证据根的
`sha256.txt`、`sha256-verification.log`、`host-info-scan.json`
为独立最终完整性与隐私审计记录。

| 最终验收项 | 结果 |
| --- | --- |
| sync_file 完成 timestamp ABI | 修复，5 个专项 ABI 测试、实际 SF 对照通过 |
| P02 Native 生命周期 | PASS，HOT 450 ms |
| SPD Native 3.3.8 第一层、HOME 与热重入后移动 | PASS，HOT 322 ms |
| Godot Squash GLES HOME 与热重入后输入 | PASS，HOT 590 ms |
| SPD 标准 Q03 parser 窗口 | 3/3，52.633333 / 52.883333 / 52.566667（SF 报告值，非独立真实显示 FPS） |
| Unciv 5.0.5 固定 seed 玩法与实际时序 | 真实地图与移动通过；0/3 可用窗口，FPS UNAVAILABLE |
| 可信逐帧实际显示反馈 | BLOCKED，未修改显示范围外代码或伪造反馈 |
| 全回归 | .NET 6045 PASS / 1 SKIP / 0 FAIL；Python 116/116 PASS |

## 1. 历史 Q03 基线复核

来源：[Q03 游戏实测报告](android13-q03-gameplay-benchmarks.md) 与其原始
CSV/JSON/logcat，未更改采集工具和有效性标准。下表时间窗为半开区间，
单位为 guest CLOCK_MONOTONIC ns；每窗同一目标 SurfaceView BLAST 层，
Native 请求周期 16,666,666 ns、Browser 33,333,333 ns。

| 历史试验 | 窗口区间 [start,end) ns | 实际经过 s | 查询/原始行 | actual=0 / pending / 有限非零 | 窗内有效 actual / FPS |
| --- | --- | ---: | ---: | ---: | --- |
| SPD Native 03 #115 | [1022264185632250,1022324185632250) | 60.468866833 | 84 / 10668 | 10638 / 30 / 0 | 0 / UNAVAILABLE |
| 同上 | [1022333103888125,1022393103888125) | 60.148355791 | 83 / 10541 | 10507 / 34 / 0 | 0 / UNAVAILABLE |
| 同上 | [1022401633256541,1022461633256541) | 60.166706917 | 83 / 10541 | 10516 / 25 / 0 | 0 / UNAVAILABLE |
| Unciv Native 01 #115 | [1020666513436041,1020726513436041) | 60.497807959 | 90 / 11430 | 11430 / 0 / 0 | 0 / UNAVAILABLE |
| 同上 | [1020734510128083,1020794510128083) | 60.729881792 | 89 / 11303 | 11303 / 0 / 0 | 0 / UNAVAILABLE |
| 同上 | [1020802924298583,1020862924298583) | 60.358189542 | 88 / 11176 | 11176 / 0 / 0 | 0 / UNAVAILABLE |
| Unciv Browser 02 #111 | [1248081310000,1268081310000) | 20.580620 | 18 / 2286 | 0 / 0 / 2286 | 0 / UNAVAILABLE |
| 同上 | [1277580430000,1297580430000) | 21.307830 | 19 / 2413 | 0 / 0 / 2413 | 0 / UNAVAILABLE |
| 同上 | [1308126345000,1328126345000) | 21.265315 | 19 / 2413 | 0 / 0 / 2413 | 0 / UNAVAILABLE |

Native SPD 与 Unciv 实际预热分别为 15.049766250 s、15.036797125 s，
均执行了 60 s×3；Browser 为 15.161040 s 预热、20 s×3 非标准短窗口。
SPD 三窗合计 31,750 个原始行，31,661 个 actual=0、89 pending，
ready 全零。Unciv Native 三窗合计 33,909 行 actual/ready 均为零，
且所有查询仅重复同一批 127 个旧 desired。Unciv Browser 三窗共
7,112 行，同一批 127 项旧序列中只有 120 个唯一 actual、7 处相邻相等，
没有窗内新 actual。任何一种都不能计算真实 FPS。

`present/baseline-evidence.txt` 从此前 Native SPD 03 日志复核出
29,354 条 `Present State : Presented`、29,080 条 `Unknown Present`、
29,353 条 `Present time: 0`，而 HWC 的 dma-buf 提交计数已增至 29,520。
Native Unciv 01 有 3,274 条 `Present time: 0`，HWC 提交至 3,480。
两个日志均没有 release fence signal 失败、Wayland 连接结束或
Wayland protocol error。由此不能推断整个 HWC 或 Wayland 不工作；
应检查完成信息是否正确传入 SF。

## 2. 实证根因之一：完成了的 sync_file 仍返回零时间戳

### 源码因果链

Native GLES 的 PGR1 producer 经 `AngleDevice.LinearPresent.cs`
完成 GPU 拷贝/异步 publication，使用 virtual sync_file 作为 acquire
fence。Native HWC `android/hwc/hwcomposer.c:present` 把 SF client target
以 dma-buf 与 acquire fence 提交给 Wayland，并取 release fd 作为
`retireFenceFd`。Wayland server `WaylandCore.cs:HandleBufferConsumedAsync`
完成 explicit buffer release，HWC `wayland.c:event` 调用
`FENCE_SIGNAL`，通知同一个虚拟 sync_file 已可释放。

基线 `Podish.Core/Graphics/VirtualGpuSyncFile.cs` 的
`SYNC_IOC_FILE_INFO` 返回 80 字节 `sync_fence_info`，写入 offset 64
的 status，却因整体清零而始终没有写 offset 72 的 `timestamp_ns`。
`VirtualGpuFence` 自身也不保留 signal 时刻。因此 Android 可以观察到
fence 已完成却得到时间戳 0；这解释了 Native SF 的 actual 与 ready
零值现象，并不要求真实 GPU/Wayland stop。

### 窄修与 RED/GREEN

只修改 `Podish.Core/Graphics/VirtualGpuSyncFile.cs`，新增
`Fiberish.Tests/Podish/PresentFenceTimestampTests.cs`。

- 首次真实完成或失败时，在与 guest `clock_gettime(CLOCK_MONOTONIC)`
  等原点的 Stopwatch 纳秒域记录时刻。已有同步完成则在实际完成路径
  构造 fence 时记录；不使用 scheduler tick、墙钟、查询当前时间。
- pending 返回 status=0/timestamp=0；成功或失败的 sync_file detail
  返回首次真实完成的时间，一个加锁快照保证 status/time 一致。
  重复 signal、查询或 fd wrapper 不覆盖首次时刻。
- merge 等待实际的两个输入，在两者都完成时保留最大真实时间；
  错误输入仍传播错误。仅当另一输入是普通 pending leaf（之后才会
  signal）或已有成功的、已比较时间戳的完成 fence 时，才安全略去
  已成功输入。pending composite 可能延迟传播早于当前时刻的时间戳，
  因此不能直接略去较晚成功输入。sequence identity 不单独证明真实
  完成时刻与成功状态；不依赖该旧优化。

TDD 使用真实 AArch64 guest syscall dispatcher 的 `ioctl` 和
`clock_gettime`，不是 mock clock：依赖上一轮 Q03 native dual-arch
构建的独立 APFS 副本，确认基线与该副本的 fence、SyscallTestEnv、
guest clock 实现 SHA-256 相同（`present/provenance.json`）。
先加入三项测试，均失败（0 或无法满足递增），再修 ABI 后 3/3 通过
（`present/red.log`、`present/green.log`）。随后加入延迟 merge
传播与失败 merge 测试；延迟传播反例在第一版修改上先失败（4 pass /
1 fail，`red-race.log`），最终 5 项新增测试和 10 项既有
SharedGpuEpochTests 共 **15/15 PASS**（`green-race.log`）。
回归源码及差异摘要见 `present/source.patch` 和 `provenance.json`。

### 独立真实 Android 对照：ABI 修复有效，重入问题仍在

先只部署上述 host fence 修复（没有 guest EGL 重入修改），比较干净
`ec74c08d` Godot Squash GLES，保持原 rootfs/APK/HWC。
Baseline 试验为 `validation/baseline/godot-observer-03/`；
timestamp-only fixed 为 `validation/fixed/godot-observer/`。
两轮都实际见到初始竞技场，正常 HOME 到 launcher，之后热启动
停于淡白色 splash；所有关键 PNG 及逐图验收见各自
`operator-visual-review.md`，未将残留截图或 runner 的退出码当成通过。
真实 `am start -W` baseline `Status: timeout` /
`WaitTime: 40159`，timestamp-only fixed 同为 timeout / 40057 ms。

独立 guest observer 在重入等待前后取得 SF 精确游戏 BLAST 层的
`--latency` 三组原始历史，各为 127 行，16,666,666 ns 显示周期。
Baseline 目标 #139、fixed 目标 #140（不同 guest run 的 layer id 无需相同）。
原始文件为各轮 `android-trial/output/reentry-observer/{01,02,03}-latency.txt`。

| 试验 | 快照 | actual=0 / pending / 有限非零 | 有限 ready | 有限 actual 最小–最大 ns（仅快照内） |
| --- | --- | ---: | ---: | --- |
| Baseline | 01 | 127 / 0 / 0 | 0 | N/A |
| Baseline | 02 | 126 / 1 / 0 | 0 | N/A |
| Baseline | 03 | 127 / 0 / 0 | 0 | N/A |
| Timestamp-only fixed | 01 | 0 / 0 / 127 | 127 | 1025817394651375–1025819657394250 |
| Timestamp-only fixed | 02 | 0 / 0 / 127 | 127 | 1025838238562875–1025840537801500 |
| Timestamp-only fixed | 03 | 0 / 0 / 127 | 127 | 1025873778590083–1025879572409083 |

修复后全部三个快照内 actual 严格递增，示例：快照 02 最后一行为
`1025840464164000 1025840537801500 1025840465316458`
(desired/actual/ready)。这是 SurfaceFlinger 读到真实 fence 完成信息的
端到端反证，不是 mock 的测试值。但是游戏画面仍被 splash 遮挡，且
没有按 Q03 标准调度采样；不从这些快照算游戏 FPS，仍为 UNAVAILABLE。
原始 `q03-present-summary.json` 也明确 measured_windows=0。

## 3. 实际显示语义并未因此解决

当前 HWC 将 Wayland explicit immediate_release 对应的虚拟 fence
当作 HWC1 retire。这里必须区分 guest Native ANGLE 和 host compositor：
本轮 Godot 窗口标题是 `Podish Wayland (Vulkan)`，使用 host Vulkan
compositor，其 `Podish.Core.Native/DesktopVulkanRenderer.cs`
直接 import LinearPrime、持有 backing consumer lease，
旧 texture 被替换/销毁时按最后实际用到它的 GPU submission serial
排队，`TakeCompletedUploads` 按完成 serial 释放。若一个 texture
import 后尚未 draw 就被另一提交替换，LastUse=0，也可直接释放。
它证明旧 BO 已无需读取，不保证新提交已实际送显。
另一个 host ANGLE/Virtual KMS 路径
`Podish.Cli/Display/AngleDisplayRenderer.Import.cs` 先从 guest BO
blit 到 compositor texture，再用 EGL fence 判断复制已完成并释放 BO；
此时 compositor texture 同样可能尚未实际送显。若 Wayland
surface 未显示、附件未呈现，server 也可能直接完成 release；
连接 reset 还会 signal outstanding release 以避免 stranded buffer。
buffer 可复用与已经显示是独立事件。

不能在允许修改的 Wayland server 层把已有 frame callback 升格为
`wp_presentation`：连续的同一 surface 提交 A、B 可在一次
`DrainCommands` 内替换或更新 texture，随后场景绘制只看到 B；
`HandlePresentationTickAsync` 仍会完成所有 <= B 的 callback。
隐藏的 surface、上传失败也不保证呈现过；即使最新序号也不足以证明。
本轮实际 Vulkan host 路径的明确反例：
`scripts/apple/compositor/compositor.mm:podish_compositor_end`
在 swapChain->Present(0) 前 EnqueueSignal、Flush，且内层 Present
错误的返回值未用于决定最终 submission serial；CLI
`TryPresentVulkanFrame` 仍以 EndScene 返回后发 VSyncTick。
另一 Virtual KMS 路径的 `KmsEglOutput.Textures.cs:PresentTexture`
在 `CanPresent=false` 时直接返回 true、不提交窗口 swap，
调用者仍可能发出 VSyncTick。两种 tick 都没有 exact surface/lease
的 displayed-or-discarded 状态；Virtual KMS 的时间还是虚拟
page flip 的 uint 毫秒事件。

另一个独立限制是 stock HWC2-on-1 适配语义：参考
[AOSP HWC2On1Adapter 实现](https://android.googlesource.com/platform/hardware/interfaces/+/master/graphics/composer/2.1/utils/hwc2on1adapter/HWC2On1Adapter.cpp)
和
[DeferredFence 定义](https://android.googlesource.com/platform/frameworks/native/+/5549004ed039df3f9efc5bc7d203fa68806266c8/libs/hwc2on1adapter/include/hwc2on1adapter/HWC2On1Adapter.h)，
HWC2 N 帧 present 取 HWC1 N-1 帧 retire，语义应为 N-1 已被替换；
framebuffer-target release fd 被丢弃并使用 display retire。
上游适配器也标记 HWC1 present fence 不可靠。此处引用上游设计，
不冒充已验证和固定 ReDroid OCI binary 构建源码逐字一致。
即使只在 HWC1 额外填 client-target release fd，也不能从这条适配链路
独立传递真实 present/release。

因此在现有范围内只修 sync_file completion ABI，不伪造 retire 或
显示时间。要进一步解决真正显示时序，需要 host compositor 输出
exact lease 已显示/丢弃的可信反馈，并将其与独立安全 buffer release
对齐至 HWC 接口；会涉及未授权的 Host CLI/Display 或新的 HWC2
适配实现。已选择严格工作范围，**实际显示语义仍为 BLOCKED**。
最终 Q03 数值必须分别记录原始 parser 输出与显示语义结论，不能宣称
任何有限 raw fence 时间自动成为真实游戏 FPS。

Browser HWC 共享 `android/hwc/hwcomposer.c`，但 WebGPU 分支
`present_webgpu` 使用 WebGPU present ioctl，不走上述 Wayland
release 路径。其 `BrowserGpuCompletion` 共享 VirtualGpuSyncFile
ABI，故需独立验证该路径。历史 Browser Unciv 是有限但过期、
相邻重复的历史记录，不证明与 Native zero timestamp 完全相同根因。
本轮不改 Browser。

## 4. Native GLES HOME 重入：独立定位

历史 P02 的 Native 生命周期通过；同为 Native ANGLE 的 SPD 3.3.8
实测 02/03 以及 Godot Squash GLES 明确失败。旧试验后 reentry 期间
HWC 仍产生提交，SF 子层事务与 VSYNC 状态仍推进（见
`reentry/prior-lifecycle-summary.json`、`prior-lifecycle-analysis.md`）。

| 旧试验 | am start -W 热重入 | 最后 resume 后 HWC 报告计数（首→末） | 游戏 SurfaceView 子层事务 / VSYNC 状态记录 |
| --- | --- | --- | ---: |
| P02 Native | ok，HOT 241 ms，画面 PASS | 480→480 | 37 / 94 |
| SPD Native 03 | timeout，40026 ms；迟到恢复画面 | 24720→29520 | 4959 / 1724 |
| Godot Squash GLES | timeout，40141 ms；淡色空白终点 | 720→4200 | 3581 / 1223 |

SPD 03 一次 HWUI Davey log 中 SwapBuffers=1022524896608791，
SwapBuffersCompleted=1022612132374791，相差 **87.235766 s**，
QueueBufferDuration=636666 ns，DequeueBufferDuration=0；
零 dequeue 统计不排除未计入 HWUI 统计点的等待。这些历史记录不支持
整个 HWC、Wayland 或 SF vsync 停摆，而 P02 能在同样零 present 时间
下正常重入也证明 ABI 修复不等价于重入修复。

本轮 baseline Godot observer 的 snapshot 01/02 显示主应用
BASE_APPLICATION 窗口 surface shown=false、mDrawState=DRAW_PENDING、
ActivityRecord reportedDrawn=false、firstWindowDrawn=false，Splash
Screen 已绘制且占整个可见视口；与此同时子 SurfaceView BLAST active
buffer 有效、dequeueTime 仍推进但 visible region 为空。因此真实
游戏线程有提交、却尚未完成顶层 HWUI 首帧，splash 遮挡游戏画面。
Timestamp-only fixed 之后白屏仍能复现，已取得应用进程 thread stack。

`reentry/fixed-godot-stack-symbolization.txt` 用固定 guest ELF 的
真实符号/反汇编校验：tid 1775 的 HWUI 调用
`eglSwapBuffersWithDamageKHR`，进入
`libGLES_podish_host.so:eglSwapBuffers + 0x28` 的
`pthread_mutex_lock`，栈上为 futex wait；tid 1814 的游戏 EGL swap
则进入 `pg_android_window_acquire` → Android
`Surface::dequeueBuffer` → `BufferQueueProducer::waitForFreeSlotThenRelock` →
condition wait。固定二进制和 guest 源码的 `eglSwapBuffers` 都显示
process-global mutex 覆盖这两个路径。这是锁竞争导致独立 HWUI 首帧
无法完成的直接定位，而非依据画面颜色推测 surface 重建故障。

### Guest EGL 窄修与 RED/GREEN

修改 `graphics/guest/egl.c` 的 Native PGR1 linear swap。保留 native
既有延迟获取下一 BufferQueue slot 的合同，不另改 GPU publication、fence
等待或 ANativeWindow helper 的 fd/slot 所有权：

- 持 object-list 锁预先 pin 当前 surface，标记该 surface 有 in-flight
  swap；只在真正可能阻塞的 acquire、enqueue 阶段释放 process-global
  EGL mutex，期间独立 surface/context 可正常执行 EGL 工作。
- 两次返回后均重新持锁验证 display initialized/initialization epoch、
  surface 是否 deleted、当前线程 TLS binding（display/draw/context）；
  尺寸更新只在持锁时发布。旧 epoch、逻辑删除、失去当前绑定时返回
  EGL 错误，不发起下阶段操作。
- 对 busy surface 的 competing MakeCurrent（draw 或 read）在任何
  acquire 之前返回 EGL_BAD_ACCESS；SwapInterval 同样不能接触忙碌
  的 mutable window state。正常 deferred destruction 等所有当前和
  临时引用退出才 close/cancel；已经 queue 的 slot/fence 已转移给
  Android，不二次 cancel 或 close。
- Browser managed eager-next-buffer 分支完全保留。首次 MakeCurrent
  的获取操作仍锁内（本次实际观察到的 owner 在 native swap）；
  不宣称所有 EGL API 或多个独立 wrapper 共享同一个 ANativeWindow
  的并发行为均已改变。

新增 `tests/gles/native-egl-reentry-lock.c` 与
`test_native_egl_reentry.py`：在 host 编译真实 guest egl.c，
以明确标记的 mock ANativeWindow、ioctl 构造可确定重现的阻塞，
不依赖实机 GPU。这不是以 mock 代替真实 Android 验收。
基线编译后 RED 同时报告独立 HWUI swap 被游戏 acquire 及 enqueue
阻塞（`reentry/native-egl-red.log`、exit 1）。
窄修后 GREEN，增加并通过 destroy during acquire/enqueue、
terminate/reinitialize during acquire/enqueue、busy draw/read 竞争拒绝、
延迟 close 与 exactly-once cancel、acquire failure / before-queue
failure / queue error 后重试，以及 Browser eager contract 检查
（`native-egl-green.log`、exit 0）。另外以 ASAN+UBSAN 运行，
20/20 独立进程重复通过（`native-egl-repeat.log`；进程全局 EGLDisplay
列表的 leak detection 关闭）。所有内部场景在同一 unittest 内运行，
不把内部断言数量冒充 discovery 测试数。

### Guest 适配器与固定试验副本构建

发现本机已有只读 Android NDK r27d（API33，Clang 18.0.4）和
Mesa 26.2.7 Android stub headers。使用未修改的
`graphics/build-android-generated-glue.sh` 在独立目录重新构建
`libGLES_podish_host.so`。干净 baseline git archive 重编的文件
与固定 Round-2 fixture 中原始适配器逐字节相同：

| 文件 | SHA-256 |
| --- | --- |
| baseline `libGLES_podish_host.so` | `a9b03e20ccb4b5a06f60f03049e2b85ffe63caee88f65d312d4b9af27ba48b89` |
| candidate `libGLES_podish_host.so` | `81069704ca137ec62cae097568a048b7f151f768acc305fb5321d2bd08b91786` |
| 固定 native rootfs tar | `694d26a93aaccb8fa9713a92f180d9bdc5f9524797f7b18f55889106697af3be` |

两件 adapter 均为 AArch64 ELF；导出符号名/类型及 DT_NEEDED、
SONAME、RUNPATH 比较一致（`reentry/native-glue-abi.txt`，
`native-glue-provenance.txt`）。仅在独立
`validation/inputs/fixture-final/` fixture 复制品覆盖这一个
adapter（17 项文件 SHA 比较仅一项变化；记录
`fixture-final-overlay-provenance.json`）。固定原 OCI/rootfs、
HWC、thunks、其余库/APK均不动，无需重编 HWC。

### 最终端到端验收

以下使用 guest EGL 与 host fence 两项修复，不把 timestamp-only
Godot 结果写成重入修复结果。

#### Godot Squash GLES：重入与交互恢复

证据 `validation/final/godot/`。独立安装固定签名 APK，
冷启动 `Status: ok`、`LaunchState: COLD`、`WaitTime: 13901`。
应用 logcat 自报 `PODISH_GAME_RENDERER rd=false api=OpenGL ES 3.0
(ANGLE 2.1.1 git hash: 3a08fe158c95)`，确认为游戏实际 GLES ANGLE。

人工读图及真实命令：

- `scene-00.png` 实见四棵柱子的竞技场、Score: 0 和
  Press Space or Enter to retry；Step 0 实际 HOME，`scene-02.png`
  是 launcher 搜索栏、壁纸、系统图标。Step 1 无指令（过渡画面）。
- Step 2 的 `am start -W` 显示 **Status: ok / HOT,
  TotalTime: 478 ms, WaitTime: 590 ms**；同 Activity 回到前景，
  runner focus 证据 `reportedDrawn=true reportedVisible=true`。
  `scene-03.png`、`scene-04.png` 已恢复同一竞技场与 retry prompt，
  不是此前白色 splash。scene-00 与 scene-04 PNG SHA 相同。
- 为排除只是残留画面，在当前可见 retry prompt 上实际发送
  `KEYCODE_ENTER`（Step 4 rc=0）。`scene-05.png` 实见明亮竞技场、
  中央橙色玩家及右上蓝色敌人，retry prompt 消失；后续直接截图、
  终点 `native-window.png` 是正常游戏结束后的 retry 场景而非白屏。
  因此不仅画面恢复，还证明热重入后实际输入有响应。

原始 `android-trial/output/logcat.txt` 行 15060/22632/22742/
23708/23710/23711，PID 1558、同一 Activity token 105896360：
首次 resume → performPause → STOP_ACTIVITY_ITEM → restart →
start → 新 resume。runner 的机械 callback query 未提取到这些回调，
保留其 false 原值，不篡改工具；上述来自独立原始 logcat，并有
实际 HOME、foreground/focus 与逐图证据相互支持。Runner exit 0、
原始 `CAPTURES_PENDING_QA`（不能代替视觉判断），此次 **Godot
热重入/视觉/重入后输入门禁 PASS**。未执行 Q03 性能调度，
measured_windows=0，FPS UNAVAILABLE。与 baseline 40159 ms、
timestamp-only 40057 ms 的 timeout 及白屏形成直接对照。

#### P02 Native：既有生命周期门禁保持通过

证据 `validation/final/p02/`；沿用既有 synthetic frame lifecycle
probe，不将其 readback 计数当成游戏 FPS。独立打开五张关键 PNG：
`phase1.png` 显示淡橙色矩形/条码，`touch.png` 真实触摸后蓝色矩形及
条码变化，`background.png` 是实际 launcher，`phase3.png` 热重入后
深绿色矩形/条码，`end.png` Back exit 后又回 launcher。自动像素 oracle
phase1/touch/phase3 中心颜色和条码均 PASS。

`trial/android-trial/output/runner.log` 冷启动 ok / COLD /
WaitTime 4387 ms，热重入 **ok / HOT / WaitTime 450 ms**。
`app-extracted.log` 有 TOUCH_DOWN/UP、PAUSED phase=2、STOP phase=2、
RESUME phase=3、BACK_EXIT、DESTROY phase=3；SystemUI 全部检查点同 PID
366、状态 running、无 failure event。Producer 三阶段分别
60/1/60 帧，均连续且严格单调。SF latency 的有限 actual 记录
phase1/touch/phase3 为 60/61/60，background 无层历史；属独立
checkpoint，不构成连续真实 present 窗口。原始结果
`PRODUCER_LIFECYCLE_AND_HOST_CHECKPOINTS_PASS`，无 blocker；本专项
P02 生命周期门禁 PASS，真实 FPS N/A。

#### SPD 3.3.8 Native ANGLE：第一层、三窗采样及热重入

证据 `validation/final/shattered/`。冷启动 ok / COLD /
TotalTime 2887 ms / WaitTime 2919 ms；应用日志自报
ANGLE Metal Renderer、OpenGL ES 2.0 (ANGLE 2.1.1 git hash 3a08fe158c95)。
实际系统 immersive 提示经当前截图批准的触摸关闭；不跳过应用入场。
Step 0 目标变化未发输入，Step 1 refresh，Step 2 真正 Enter the
Dungeon；`scene-03.png` 进入 Choose Your Hero，Step 3 选择红发 Warrior，
`scene-04.png` 有 Warrior/Start，Step 4 Start、Descend、下水道介绍，
Step 6 Continue 后 `scene-08.png` 实见第一层地牢、战士、楼梯、
水/桥/红书及移动教程。Step 8 向右、Step 9 向上；`scene-09.png`、
`scene-10.png` 楼梯、桥、红书相对战士移动的像素关系验证两步真实移动。

在已人工验收的第一层画面 Step 10 批准完整 pre-HOME 标准 Q03
采样（无其他输入）；实际预热 **15.060377584 s**、三个 60 s
固定窗，目标始终为唯一
`SurfaceView[com.shatteredpixel.shatteredpixeldungeon/com.shatteredpixel.shatteredpixeldungeon.android.AndroidLauncher](BLAST)#115`，
刷新周期 16,666,666 ns。原始 `q03-present-history.csv` 全部查询
rc=0、127 行历史、各窗覆盖完整；有限 actual 在每次查询内严格递增，
所有 raw ready 31,242 行均有限非零。按未改动的 Q03 parser 与
`q03-present-frames.csv` 独立复核：

| 窗 | [start,end) ns | 结束查询后实际经过 s | 查询/原始行 | actual=0 / pending / 有限非零 | 窗内唯一有限 actual（严格递增） |
| --- | --- | ---: | ---: | ---: | ---: |
| 1 | [1026845233582541,1026905233582541) | 60.724813375 | 82 / 10414 | 0 / 25 / 10389 | 3158 |
| 2 | [1026915443726041,1026975443726041) | 60.329873042 | 82 / 10414 | 0 / 29 / 10385 | 3173 |
| 3 | [1026984953374416,1027044953374416) | 60.986393042 | 82 / 10414 | 0 / 31 / 10383 | 3154 |

| 窗 | 窗内 actual 首–末 ns | Q03 parser FPS | p50 / p95 / p99 ms | 1% low FPS | stall |
| --- | --- | ---: | --- | ---: | ---: |
| 1 | 1026845249980666–1026905219909375 | 52.633333 | 16.868791 / 35.532000 / 54.460834 | 14.775870 | 0 |
| 2 | 1026915445319916–1026975432643458 | 52.883333 | 16.850125 / 36.993750 / 53.446500 | 15.378664 | 0 |
| 3 | 1026984960115416–1027044947589083 | 52.566667 | 16.913375 / 35.032166 / 53.501875 | 13.862478 | 1 |

原始 summary `MEASURED_STANDARD_PROTOCOL`、standard_q03=true、
measured_windows=3、faults=[]，总共 9,485 个经 parser 验证的窗口内
实际时间值，dropped_frames=null（无丢帧证明）。这是**原始 SF layer
reported actual 的有效 Q03 数学统计**，并证明时间戳 ABI 不是以
zero/pending 抹消真实完成信息。根据第 3 节的 HWC1 retire / host
消费语义限制，这些值还不能作为逐帧真实显示或物理 scanout FPS；
不将 52.x 的诊断指标冒充已闭合真实 present 语义。

采样结束 `scene-11.png` 仍是同一已推进的可玩地牢。Step 11
真实 HOME 后 `scene-12.png`/13 是 launcher，等待正确 home state
和新 pause/stop 回调。Step 13 实际 `am start -W` 为
**Status: ok / HOT / TotalTime 310 ms / WaitTime 322 ms**，
前景与 focus 恢复，reportedDrawn=true、reportedVisible=true。
同 PID 1663/Activity token 134527069 的原始回调：

- 10:16:44.039 初次 resume；
- 10:23:13.210 performPause；
- 10:23:13.689 STOP_ACTIVITY_ITEM；
- 10:23:44.626 新 resume。

`scene-14.png` 已恢复真实地牢，`scene-15.png` 为正确当前 app
状态；楼梯仍在战士左下、桥/红书布局保持。Step 15 真正
tap(302,160) 后 `scene-16.png`、`native-window.png` 显示楼梯、桥、
红书相对战士再向左一格，证实恢复后仍可操作，不是 retained frame。
关键 PNG 实际打开审图，动作有对应 guest BEGIN/END rc=0。
**SPD 第一层真实玩法 + HOME/pause/stop + 热重入画面 + 后续移动 PASS**，
未测试冷杀/磁盘持久化；真实显示时序语义门禁仍 BLOCKED。

#### Unciv 5.0.5 Native ANGLE：真实固定地图、ABI 恢复，静止场景时序不可用

证据 `validation/final/unciv/`。此前一条未带 window-finder 的
调用在 argument parsing 阶段失败（`unciv-preexec.exit`、exit 2），
未启动 guest，不计为游戏失败。正确调用后冷启动 ok / COLD /
WaitTime 6519 ms；应用 logcat 自报 ANGLE Metal Renderer 与
OpenGL ES 2.0 (ANGLE 2.1.1 git hash 3a08fe158c95)。

人工读图、逐步截图绑定输入建立真实玩法：
语言 English (100%) → Version 5.0.5 主菜单 → Start new game →
World Size Tiny → Advanced Settings。每当示例地图加载/滚动导致
点击目标变化时拒绝不确定输入并重新审阅。真实软件键盘删除旧 seed、
输入并提交 **49301**，`scene-20.png` 显示已提交的准确值。
Tiny / Generated / Rectangular / Pangaea、默认资源、Quick、
Prince、Civ V - Gods & Kings，文明保持 Random，此轮为 Ottomans，
与旧 Native Iroquois 不声称逐帧同场景。
实际生成地图、关闭教程、Suleiman I 介绍后进入可玩地图：

- `scene-26.png` Warrior 2/2 移动点、2 idle、Move a unit!；
  Step 26 选相邻 Plains/Forest/Silk 六边形，
  `scene-27.png` 出现真实移动确认箭头；
- Step 27 实际触摸后 `scene-28.png` 可见范围扩大、
  idle 由 2 变 1、Settler 被选择且出现 Found a city!。
  这证明实际成功移动而非仅发送命令。
- Step 28 在该可玩状态批准 Q03 标准采样，无额外游戏输入。
  `scene-29.png` 与终点 `native-window.png` 仍为同一地图布局、
  Settler 2/2、Found a city!，无灰白屏；没有假装静止画面
  成为持续新帧。该轮目标为 actual-present 行为，未再执行 HOME；
  旧 Unciv 热重入通过不代替本轮未重测的明确结论。

实际预热 **15.068173625 s**，目标唯一
`SurfaceView[com.unciv.app/com.unciv.app.AndroidLauncher](BLAST)#116`，
三个精确 60 s 窗，刷新周期 16,666,666 ns；所有 poll rc=0，
每次 127 行。依据原始 `q03-present-history.csv`、
`q03-present-summary.json`：

| 窗 | [start,end) ns | 实际经过 s | 查询/原始行 | actual=0 / pending / 有限非零 | 窗内唯一有限 actual / FPS |
| --- | --- | ---: | ---: | ---: | --- |
| 1 | [1027673351578000,1027733351578000) | 60.399088458 | 83 / 10541 | 0 / 0 / 10541 | 0 / UNAVAILABLE |
| 2 | [1027743443196708,1027803443196708) | 60.170940208 | 85 / 10795 | 0 / 0 / 10795 | 0 / UNAVAILABLE |
| 3 | [1027813411537416,1027873411537416) | 60.721627000 | 87 / 11049 | 0 / 0 / 11049 | 0 / UNAVAILABLE |

32,385 个 raw actual 和 ready 现在均有限非零；不同于基线
Native 全零，**三个窗口共 255 次查询的完整三列历史逐行完全相同**，
只有同一批 127 个严格递增的旧 actual，无相邻重复：
1027586313802750–1027649013030291 ns；
最新值早于首窗 24.338547709 s。desired 同为固定旧历史
1027586234702250–1027648690196625 ns。可见静止地图期间没有
新 layer actual 证据，与事件驱动/按需渲染相符，不能把完全相同
的历史重复累计为 FPS。原始 parser 每窗故障仅
`fewer than two new completed presents within window`，
collector_status=OK、metrics=null、measured_windows=0、
standard_q03=false。完成规定采集协议不等于取得可用标准 FPS。
`q03-present-frames.csv` 仅表头。Runner exit 0 / CAPTURES_PENDING_QA，
未报告相关 crash/ANR；固定 seed 地图真实玩法获得视觉与输入证明，
**Unciv 时间戳 ABI 恢复，但新窗内 actual 与 FPS UNAVAILABLE**。

## 5. 回归与证据完整性

Timestamp-only host 修复独立从完整 `ec74c08d` git archive 构建，
Release 3m，dual-arch (FiberGuestAArch64/FiberGuestI386=true)，
AArch64Jit ON，LLVM 21，.NET 12 SDK
12.0.100-alpha.1.26604.107。工作区与回归 overlay 的 source SHA
核对相同；native dual-arch dependency build exit 0。
以下全部通过（`present/regression/`）：

| .NET suite | PASS | SKIP | FAIL |
| --- | ---: | ---: | ---: |
| Fiberish.Tests | 2620 | 1 | 0 |
| Fiberish.X86.Tests | 3277 | 0 | 0 |
| Fiberish.SilkFS.Tests | 14 | 0 | 0 |
| Podish.Wayland.Tests | 49 | 0 | 0 |
| Podish.Pulse.Tests | 53 | 0 | 0 |
| Podish.PerfTools.Tests | 32 | 0 | 0 |
| 总计 | **6045** | **1** | **0** |

Timestamp-only Python unittest discover 也通过：tests/android 26/26，
tests/android/games 72/72，tests/gles 17/17，合计 **115/115**。

在 guest EGL 修复与专项测试加入后，冻结生产/测试 5 个文件，
同步 overlay 到同一个 clean-baseline 独立回归树，逐文件 SHA
核对一致（`present/final-regression/source-provenance.json`）。
重新执行上述全部六套 .NET 回归，仍为 **6045 PASS / 1 SKIP /
0 FAIL**；三套 Python 重新执行，Android 26/26、games 72/72、
GLES 18/18（含新增专项），合计 **116/116 PASS**。最后追加的 C
mock 场景不改变生产源码或 .NET 编译输入，已同步并再次完整重跑
全部三套 Python，结果不变。所有退出码为 0，日志在
`present/final-regression/`。

`present/host-info-scan.json`、`present/final-regression/host-info-scan.json`：
本专项回归证据文本 CLEAN_NO_HOST_INFO、0 命中；
对应 redaction-summary.json 保留路径脱敏数量，原始日志存于
排除的隔离 scratch。完整源补丁与 SHA 见
`present/final-regression/source.patch`、`source-patch-sha256.txt`。
证据交付根的 `sha256.txt`、`sha256-verification.log`、
`host-info-scan.json`、`git-diff-check.log` 独立记录最终审计，
不在本报告写入真实账号、主机名、worktree 绝对路径或内网 IP。

本专项未采集音频质量、持久化冷重启存档或真实物理 scanout timing，
不扩大上述热重入与诊断数据的结论。不存在 fake timestamp、伪造
retire fence，未改动 Q03 parser 的 strict history、窗口或有效性规则。
