# Browser cooperative/SAB 调度微基准准备

**状态：PREPARED / NOT YET MEASURED。** 2026-12-08；生产基线
43beb6ff，Native A0 研究 d0bf3ede 已合入 ddb43aa0。
后者与当前研究分支生产源码相同。本阶段仅准备 benchmark、可重复
构建/运行/汇总及低资源离线检查。**没有 Wasm publish、Chrome
launch、Android、rootfs image、完整 guest 或 GPU 测量。**
没有新的调度政策，没有 Browser 性能数字。先前
[Native A0 report](scheduler-baseline-measurements.md) 不改，
不把其中时间当 Browser 结果。

源码：[benchmark/scheduler-browser/](../benchmark/scheduler-browser/)。

## 1. 真实路径与边界

```text
independent host worker (timer/event loop, no managed runtime)
    scheduled due → publish attempt → production SPSC input ring commit
    → production IRQ_INPUT_READY signal
          │                     (SharedArrayBuffer + Atomics)
          ▼
emulator worker (.NET browser-wasm, synchronous KernelScheduler.Run)
    idle: real BrowserSchedulerHostBridge.WaitForEvent
          → waitForInterruptSync → production interrupt-controller.waitSync
    runnable: real KernelScheduler.Run → PollPendingInterrupts
          → production interrupt-controller.take
    IRQ take → production BrowserEventDispatcher.DispatchQueue(Input, budget)
          → linked BrowserSabInterop.PollPacketInto / TryParsePacket
          → benchmark device adapter: real EventFdInode.WriteFromHost(+1)
          → existing waiter/async syscall completion + ready token
          → actual guest AArch64 read(fd, buffer, 8)
          → actual guest write(responseEventFd, buffer, 8)
    observed successful guest write → BrowserEventDispatcher.Emit(Output)
          → real output SAB ring commit, IRQ_OUTPUT_READY
          ▼
independent host worker → production IRQ wait/take + output ring read → ID received
```

- stage.py 使用当前
  [KernelScheduler](../Fiberish.Core/Core/KernelScheduler.cs) 和
  [BrowserSchedulerHostBridge](../Fiberish.Core/Core/BrowserSchedulerHostBridge.cs)
  源码，**用真正 OperatingSystem.IsBrowser() 与 Run(maxTicks)**
  进入既有 timer/idle/IRQ/poll/dispatch，不手工调用 poll、
  不强制唤醒 guest task、不将 host 写成 owner callback。
  原 PacketBudget=128、normal ingress、ready FIFO、TTY/grace、
  futex defer 等均保持。
- [BrowserSabInterop.cs](../Podish.Browser/BrowserSabInterop.cs) 和
  [BrowserEventDispatcher.cs](../Podish.Browser/BrowserEventDispatcher.cs)
  链接原文件，无重写 parser/dispatcher。
  [sab-ring.mjs](../Podish.Browser/frontend/public/sab-ring.mjs) 和
  [interrupt-controller.mjs](../Podish.Browser/frontend/public/interrupt-controller.mjs)
  逐字节复制原文件，执行真正 SPSC ring/IRQ flags/seq/Atomics。
  输入容量 64 KiB、输出 1 MiB，与生产 worker-client 一致。
- 不加载整个 podish-worker.mjs（它会引入 WebGPU、HTTP、OPFS
  和 session/rootfs）。小 bench-worker 提供同名 JS module
  imports，按原 worker 的共享内存包布局拷贝到 Wasm；timer
  arm/cancel 采用原 podish-worker.mjs 和
  [worker-client.js](../Podish.Browser/frontend/src/worker-client.js)
  的三字控制协议；host worker 运行同样的 IRQ waitAsync pump。
  这是 test-only adapter，不声称实测完整生产 UI/网络/OPFS
  worker-client。没有 buffered console output，因此
  flushOutput 回调返回 0；仍有真实 output SAB / drained IRQ。
  未支持的 HTTP、log、OPFS imports 明确抛错，不假返回成功。
- 一个真实 guest consumer 先在 eventfd 上**实际 park**；
  observer 向另一 JS worker 发 setup barrier 消息，随后只有
  SAB packet/IRQ 承载测量请求。控制消息只用于 setup、clock
  calibration 和收集结果。Host 以 setTimeout 发布、
  Atomics.waitAsync（或生产模块的 timeout fallback）等 IRQ，
  不忙轮询。Emulator worker 的 JS event loop 在同步 Run 期间
  不必能处理消息。
- 复用 Native A0 guest machine code：EFD_SEMAPHORE 每请求+1，
  每次 8-byte read 返回 1，实际 guest write 回应。
  回应 inode 调用真实 base 实现成功后核对 buffer 值为 1，
  再发对应 FIFO request ID 到输出 ring；guest 本身验证两个
  syscall 返回值为 8。累积请求可 inline read，ID 不丢失。
  最后一个回应后仍等 consumer 正常 exit(0)，再停 CPU load。
  任务创建只挂空内存 tmpfs 作为 syscall fixture，不加载外部
  rootfs image/进程/Android/GPU。
- callback-only control：同一 SAB 输入/输出和独立发布端，
  owner handler 直接回送 ID，**不是 guest I/O**。保留真实
  parked consumer 使 idle scheduler 存活。timer control：
  真实 ScheduleTimer callback → output SAB，deadline
  在 owner setup 完成后由 Stopwatch 定义。
- 额外 130-packet smoke：先写完 130 个不同 ID，只打一次 input
  IRQ，要求实际观察至少两次 input take（生产 128-packet budget
  与 retry）。只作 correctness control，不加入标准 24-request
  latency 结果，不做长期 flood。

## 2. 配置与观测定义

### Browser 配置

计划首测 **AArch64 browser-wasm，单 vCPU，普通 quota 1,000,000**
（非 Native 10,000,000）；250k foreground 仍存在。
复用 Round 8 Browser 已验证的 1.5m AArch64 Wasm archive：
SHA256 61556427ca986f4ba091e203b9a7212106deac1bf59295d17753ce210cb6cbca。
Embedded signature: AArch64 true / i386 false / SMP false /
unpinned / static specialization ON；archive strings 含 AArch64
Wasm JIT 符号。CMake 的
[FIBERCPU_ENABLE_AARCH64_WASM_JIT](../libfibercpu/CMakeLists.txt#L240)
按目标默认开启；WasmBlockJit=ON 是既有 publish 参数，
不单凭该参数推断 ARM JIT hit。
MemoryRuntimeContext.ConfigureCpu(["JitMode=exact", "BlockCacheSize=8m"])
与 [device policy](../spec/android/device-v1.json) 同选项。
配置失败须报告，不静默改成 off；smoke 有独立 JitMode=off
control，不把 off 混入 exact 正式组。此时仅知 archive/config，
尚未验证 browser link/runtime 或每个 block 的 JIT hit；
正式运行记录启动模式、archive/runtime SHA、CPU options、
first/later slice。若需实际 JIT-entry 统计，另行低干扰 profiling，
不能把 native interpreter 数据伪装为 Browser JIT 测量。

.NET SDK pinned 12.0.100-alpha.1.26604.107 + matching
browser-wasm workload/Emscripten。与生产一样
UseMonoRuntime=false、WasmBuildNative=true、PublishReadyToRun=true、
-mtail-call、Release、1.5m preset、单 worker。为了 Core 中
SilkFS 的兼容链接，复用现成 SQLite archive 及生产 JS import
library（不实际打开 SQLite/OPFS）。
SQLite SHA256 9a507a439863d8f030ba0d0531afbcddfbc591d8172e7bf4c198004cdacd1f22。
外部副本插入与 Native A0 相同的新 ready token/RunSlice
enter+exit/guest native entry observation 点；无原 Core/Browser
修改。不用 BootProfile，trimming 使用 source-generated JSON
metadata；staged Native 程序只复用 workload/fixture/recorder，
移除 Native CLI、Thread producer 和 unused drivers。
正式运行核对真实 quota、guest exit、packet/drop/clock gate。

### 单调时钟与响应分段

两个 worker 使用 performance.timeOrigin - pageTimeOrigin +
performance.now()，变换到同一页面相对单调 ms 轴。每次初始化后
page 发 clock probe，记录 send/receive bracket；被采样 worker
时间必须位于 bracket 内（容许 0.1 ms）。Managed Stopwatch 原 tick
和 Frequency 保留，run 前后各执行一次 JS clock bracket：

```text
loMs = JS clock
tick = Stopwatch.GetTimestamp()
hiMs = JS clock
mapManaged(t) = midpoint(loMs, hiMs) + (t - tick) * 1000 / Frequency
```

用结束 bracket 验证 drift，要求每 bracket 宽 ≤0.5 ms、
绝对 drift ≤0.5 ms、realm probes 合格且 JS anchor tick 为
safe integer。原 managed JSON string 同时保存，Python 直接解析
整数，避免 JS Number 抹掉精度。失败只标记跨时钟阶段不可可靠解释，
保留原始样本与同域时延；不删除整个试验来美化 p99。这是 clock
quality gate，不是对所有间隔承诺 ±0.5 ms 准确。
不使用 Date.now differences 跨 realm，不从 quota 推导时长。

1. Host dueMs（计划 cadence）、publishMs（写 ring 前）、
   committedMs（真正 write 成功后）、IRQ signal stamp。
   区分外部 timer jitter 与发布到回应。
2. Emulator JS IRQ take 和 packet read；若 packet publish
   晚于本轮 IRQ take（边 drain 边到达），标记 piggyback，
   不替其计算 publish→该 IRQ take；packet read 保留。
3. 真 dispatcher handler entry、真实 eventfd read 成功（可在
   async continuation）、新 Ready token、后续 actual native
   guest-entry proxy（不是 continuation-only dispatch）、
   real guest eventfd write 成功。
   Inline read 无独立 Ready/guest-enter，字段留空，所有请求
   计入端到端。
4. Output SAB commit/signal、independent host receiveMs（从正常
   IRQ pump 取出 ID）。Snapshot 只收集记录，不主动 drain 输出 ring。
   Publish→guest write 与 Native 口径相同，为 one-way submission；
   publish→host receive 是完整 host round trip（同 host clock，
   独立于 cross-domain gate）。callback-only、timer lateness
   与 guest I/O 分开汇总。

### Fairness 与采样开销

同 Native 的 128-instruction fixed loop；Browser 根据 1M quota
固定每线程 40,000 loops（5.12M guest 循环指令，预计约 5 次
全 quota dispatch，实际核对）。同 trial 固定工作、全部 exit 0。
公平窗口截止首个终止 dispatch Begin，排除清理成本；记录 per-task
owner wall service、UserCpuTimeNs elapsed proxy、实际完成 loop、
dispatch/switch、share、等权 Jain、max share error、
Ready→dispatch p50/p95/p99/max。IO load workers 在请求完成
前持续 runnable，单独汇总 load share，未获 dispatch 的 load 计零
service；consumer 不计为 CPU load share。与 Native 一样只观测
已 dispatch 的 Ready 等待；末尾仍 Ready 被实验停止的 load 无完整
等待时长，不能造样本或宣称绝对饥饿界限。

异质 body 同 Native：替换 1/16 条 ALU 为真实 getpid，**不假定
Browser 实际成本比等于 Native 1:2/1:8**，待实测。
TTY control 重用 legal controlling TTY/PGID 和单次 note，
非 Android UI。每 case 新 Wasm worker 与 guest scope；
Chrome process 的模块/cache 可能复用，不能视为完全冷物理 host。
首轮与后续 slice 均可从 raw data 分层。

诊断开销：同 native recorder 预分配 8192 struct rows；每段
enter/end 时钟、actual guest-entry、一次 register progress
读取与原 CPU accounting 差额；每 I/O 固定记录与少量 JS timestamps，
poll/wait 只加计数，input IRQ take 才读 JS clock。
停止后才 serialize JSON，无 per-slice log/file I/O。
IO trace-off 保留初次 park barrier、真实 read/write 与
host/IRQ/packet timestamps（否则无法测 I/O），不留 per-slice
Ready/guest recorder；fair trace-off 不留 recorder。
各 5 次 on/off 对照估计 overhead，不是 untouched binary 严格对照。

## 3. 事先确定的矩阵

run_browser.py --plan --profile full：35 unique cases × 5
重复 = **175 串行 trial**，seed 20261208+rep，组内 shuffle。
每次只有一个 emulator scheduler 与独立 host worker。

| 类别 | 配置 | cases × repeats |
|---|---|---:|
| 等成本公平性 | 2/4/8/16 workers，40k loops | 4×5 |
| 异质公平性 | 2/4/8，sys1/sys16 body | 6×5 |
| TTY / trace overhead | 4 TTY、8 equal trace-off | 2×5 |
| 真实 SAB eventfd | 0/2/4/8/16 CPU competitors，5ms/20ms/4-per-20ms burst，24 requests | 15×5 |
| IO trace overhead | 8 competitors，5ms，24 requests，trace-off | 1×5 |
| SAB callback-only | 0/2/8/16 competitors，5ms，24 requests | 4×5 |
| timer | 0/4/16，10ms deadline，24 timers | 3×5 |

正式 75 个真实 I/O 基线 trial 共 1,800 个请求，加 5 个 trace-off
I/O trial。独立 7-case smoke：idle/2-load IO、小 fair、callback
burst、idle timer、130-packet retry、off-JIT fair，默认各 1 次。
若 smoke fail，不启动 full 或修改生产路径来“通过”；保留错误和
partial snapshots，修 harness 后新目录重复。每 case 有 managed
8/15s Run guard，page watchdog（setup 30s、run 12/20s、receive
3s）；full 总 wall budget 默认 720s，超过后每个未跑 case 写
not_run failure，不默默删试验。

summarize_browser.py 输出 summary.json（成功/失败、clock quality、
分位及跨 trial 范围）、requests.csv（所有计划请求含失败和缺失字段）、
slices.csv、shares.csv。统计仅成功 trial，失败 trial/censored
requests 仍明确留 raw/CSV，成功率分母含失败或未运行。
Cross-clock gate 失败仅排除不可靠跨时钟阶段，保留同域 host
roundtrip 及 managed duration。nearest rank p50/p95/p99/max
须报告 n；未测量前不生成性能表。实际运行后另作测量报告。

## 4. 复现命令

在 repo 根目录执行；pinned SDK/workload、native archive 与 SQLite
archive 必须 matching。stage.py **只复制源码/小 archive，不构建**。
新目录在仓库外；不重新编译 native CPU/SQLite/ANGLE/npm frontend。

```sh
R=/private/tmp/podish-browser-round8-input.9yl3Ub
E=/private/tmp/podish-scheduler-browser-repro-$(date +%Y%m%d-%H%M%S)
python3 benchmark/scheduler-browser/stage.py \
  --archive "$R/candidate-src/Fiberish.X86/build_native/browser-wasm/net12.0/1.5m/aarch64/libfibercpu.a" \
  --sqlite "$R/candidate-src/Podish.Browser/obj/sqlite-opfs/libsqlite3.a" \
  --out "$E"
# Offline checks; no browser or Wasm publish.
node benchmark/scheduler-browser/check_protocol.mjs "$E/benchmark/scheduler-browser/wwwroot"
python3 benchmark/scheduler-browser/check_summary.py
python3 benchmark/scheduler-browser/run_browser.py --plan --profile full > "$E/full-plan.json"
```

以下 **尚未执行，必须等待图形 agent 释放 slot 以及协调人授权
publish/launch**。仅 external staged project，限制 build 并行。
先验证 archive hashes 和 stage-manifest.json。

```sh
export DOTNET_ROOT="$R/dotnet-sdk" DOTNET_CLI_HOME="$E/sdk-home"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export PATH="$DOTNET_ROOT:$PATH"
export CMAKE_BUILD_PARALLEL_LEVEL=1 EMCC_CORES=1
# Only after coordinator grants publish resources:
(cd "$E" && "$DOTNET_ROOT/dotnet" publish benchmark/scheduler-browser/BrowserBench.csproj \
  -c Release -o "$E/publish" -m:1 --disable-build-servers \
  -p:FiberGuestI386=false -p:FibercpuBakingPreset=1.5m \
  -p:WasmBlockJit=ON -p:FiberishSkipNativeBuild=true -p:PodishBootProfile=false) \
  > "$E/publish.log" 2>&1
SITE="$E/publish/wwwroot"
test -f "$SITE/_framework/dotnet.js" && test -f "$SITE/bench-page.mjs"
```

若 SDK 未把 staged static files 拷入 wwwroot，检查输出目标后在
external site 内复制 benchmark wwwroot/*（包括生产 ring/controller），
**不能代替失败的 Wasm build/runtime**。保留 publish log、
实际 native archive/runtime digest。协调人给出 Chrome executable。
Runner 用独立 localhost server，生产要求 COOP/COEP/CORP headers，
Chromium sandbox 开启，**不禁用浏览器安全机制**，不需要现有用户
profile、外网、GPU、Android 资源。

```sh
# only in coordinated exclusive slot
CHROME=/path/to/coordinator-approved/chrome
python3 benchmark/scheduler-browser/run_browser.py --execute --profile smoke \
  --site "$SITE" --chrome "$CHROME" --out "$E/smoke" --wall-budget-s 180
python3 benchmark/scheduler-browser/summarize_browser.py "$E/smoke"
# Only after successful smoke and clock quality check:
python3 benchmark/scheduler-browser/run_browser.py --execute --profile full \
  --site "$SITE" --chrome "$CHROME" --out "$E/full" --wall-budget-s 720
python3 benchmark/scheduler-browser/summarize_browser.py "$E/full"
```

本机 Python Playwright 可 import、Node v22.21.1、pinned SDK/
browser runtime packs、两个 archive 已存在。--plan 不启动
server/Chrome，--execute 必须显式提供路径；实际 Chrome version/
UA/isolation、manifest、framework digest、console errors、每 case
raw JSON 写新外部目录。无全系统启动命令。

预计（**不是测量**）复用 CPU/SQLite archive 的 serial publish
需要数分钟，须协调 CPU 构建时段；Browser smoke 约 1–2 分钟，
full 先预留约 10–15 分钟独占 Chrome（首次 Wasm 编译/worker
startup、实际 JIT 速度影响；若不够保留部分结果续测）。
后续 Native 独占 3–5 分钟复测使用此前已验收的 Native harness。

## 5. 本阶段离线验证，不是 Browser 实测

外部准备目录 /private/tmp/podish-scheduler-browser-prep-final-20261208-105852/：

- stage-manifest.json：production 源及两个 archive 的 hashes；
  外部 Core hook 与 Native 观察点相同，原 worktree 不动。
- typecheck.log：使用已验证的 Native diagnostic reference DLL
  和 pinned .NET SDK，编译 benchmark C#、JSImport/JSExport
  generator、source-generated JSON metadata 及链接的 Browser
  interop/dispatcher；Release -m:1，0 warnings / 0 errors。
  **不是 browser target/link**，不能验证 Wasm runtime export
  binding、trim/link、Atomics wait 或 actual guest scheduling。
- msbuild-eval.json：只 evaluate Browser SDK project，确认
  browser-wasm、1.5m/aarch64 NativeFileReference、UseMonoRuntime=false、
  WasmBuildNative=true、PublishTrimmed；未执行 Build/Publish。
- protocol.log：Node 使用生产 SAB/IRQ 模块核对 packet framing、
  130-packet queue + retry signal、mask、output drain、timer
  arm/cancel PASS；是 JS 协议级自检，**不是**真实 C# PacketBudget
  分支运行；所有新增 .mjs 语法检查通过。
- planned-full.json：35 unique × 5，Python 脚本语法检查通过。
  check_summary.py 用明确标为 fixture 的临时 schema/math 样本验证
  clock gate 与失败行，不留下伪造 latency 证据。
- 最重要 runtime correctness（actual JS export resolution、
  NativeAOT Wasm link、真实 worker/IRQ/bridge/eventfd response、
  128-packet retry 与 idle timer、matched JIT runtime）仍待协调
  后 smoke 验证。

当前无需占用 Chrome 或运行全系统 guest。
