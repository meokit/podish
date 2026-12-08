# Browser cooperative scheduler overhead

2026-12-09，基线 `a52b53e3d0eb16181dc109d3366b002c95044c61`。
本次仅测量，**没有修改生产调度器、量子、A0 策略、GL transport
或启用静态 ANGLE 默认路径**。结果适用于当前单 vCPU Browser
CoreCLR Wasm，不能外推为 Native SMP 或 Android 游戏 FPS。

## 结论

- 实测当前 cooperative pump 在持续 runnable 的 CPU 负载下有显著
  wall-throughput 损失。8 个等成本任务吞吐下降 **46.6%**，16 个
  下降 **56.4%**；主要不是 ready queue/dispatch bookkeeping，而是
  当前每隔约 8ms 让 Worker 执行宿主事件的 await 占去了大量时间。
- 同一份源码、同一份编译产物中直接比较 `KernelScheduler.Run` 和
  `RunBrowserCooperativeAsync`，而非把旧/新 GL transport 的差异
  算进调度器。原生产同步模式仍然是默认。
- 异步 idle 等待没有相同数量级的持续性能损失；已有 SAB/IRQ
  在 runnable 时也会 poll。在这个非 GPU 实验中，cooperative
  模式反而增加了负载下的 SAB I/O 尾延迟。
- 因此先优化宿主让出/恢复路径，再谈默认启用。不能直接删除
  event-loop turn 或改成只会跑 microtask 的无限链，因为 WebGPU
  completion、timer、message 和停止处理仍需要有界进展。
  本次没有实施这种优化，也不宣称减少 GPU 上传复制的净收益。

## 方法、制品与隔离

沿用 [Browser A0 harness](scheduler-browser-baseline-harness.md)。
生产 scheduler、CPU、MMU、syscall、EventFd、SAB ring、IRQ
controller 皆原源码；只在外部 staged copy 插入观测钩子。
真实 AArch64 guest 指令运行于 CoreCLR Wasm 的同一编译产物；
Browser AArch64 quota 1,000,000（foreground 既有 250,000），
1 vCPU、JitMode=exact/8m block cache，1.5m AArch64 CPU archive。
没有 Android image、网络、GPU、ANGLE 或 rootfs 参与；Chrome
headless、GPU disabled、有 sandbox、COOP/COEP/CORP。
本地 ARM64 Darwin 18 logical CPUs，HeadlessChrome 158.0.8127.108，
.NET SDK 12.0.100-alpha.1.26604.107、UseMonoRuntime=false、
Release ReadyToRun。宿主并非完全空闲，runner 保存了聚合
process activity；没有其他协调的重型实验。每次只有一套测试
Chrome、一个 emulator worker 和一个独立 SAB host worker。

- 以 128 指令循环 workload 测固定次数和真实进程/线程 exit；
  sys1/sys16 每隔固定循环包含真实 getpid syscall（异质任务）。
- I/O 组为真实 AArch64 read/write eventfd + 原生产 SAB/IRQ；
  independent host 每 5ms 发布或 4-per-20ms burst；48 个
  request 全部收到，callback-only 单独对照，24 个真实 managed
  scheduler timer 单独对照。持续 CPU load 截止请求完成，**不是
  固定总工作量**，不以 I/O case wall ratio 推算 CPU 吞吐。
- 7 次交错随机顺序完整配对（seed 20261208），每个正式 case
  启动新 Wasm worker，先跑一次真实 40k loop 预热 managed runtime，
  再创建新 guest scope；不声称 guest block/JIT cache 已完全热。
  另留 3 次 cold pairs（4 配置），2 次 warm recheck pairs（5 配置）。
  不按时钟校准或性能好坏筛掉样本。主矩阵 smoke 12/12；
  24 cold +196 formal +20 recheck = **240/240** 通过。
- wall 是 managed scheduler begin/end Stopwatch 间隔；
  guest service 是现有 UserCpuTimeNs accounting（elapsed proxy、
  不是 host CPU cycles）。ready/slice 是同一 managed clock；
  host RTT publish→receive 均在独立 host worker 同一 clock；
  timer lateness 是 same managed clock。跨时钟 calibration 的
  warning 原样保留，本文不用跨时钟相减。
- yield/idle 的 hook 在实际 await/wait 边界；residual =
  run wall − sum(dispatch slice wall) − sum(yield wall) − sum(idle wall)。
  它包含 scheduler bookkeeping、IRQ、timer、GC/preemption、
  观测等，不是精确 CPU 成本。trace-off control 保留 yield/idle
  观测，但关闭 per-dispatch 观测，验证大幅差异不是 recorder。
  GC allocation 为单 owner thread 当前 allocated byte delta，
  不是整个浏览器内存；计数不包含 run 外 setup/serialization。
- 分位使用 nearest rank，另保留统计 median；每组 7 trial，
  小样本 p95/p99 的 trial-level 推断有限；request-level tail
  另有 n=336/168，不能当作独立 336 个宿主环境复验。

两个诊断 publish 的 native runtime SHA256 相同：
`2ce5e5d473c61b8e5fe1d31abcaee14b437817c711b3acb521ffcb32b80b16eb`。
JS runtime SHA256
`bc3d58e824cd27c83740cc0d6223d1c7169ded8014e76a7d9e1f51d9f46fb2ec`。
CPU archive `61556427ca986f4ba091e203b9a7212106deac1bf59295d17753ce210cb6cbca`，
SQLite archive `9a507a439863d8f030ba0d0531afbcddfbc591d8172e7bf4c198004cdacd1f22`
（只链接，不访问 SQLite）。主矩阵和额外 host 模块编译的 managed
制品不同，故**不混合**两次统计；每个矩阵内部所有 arms 相同
publish，完整 framework/module SHA 在 environment.json。

## 固定 CPU 工作量（formal median，ms）

| Guest task / workload | sync wall | coop wall | 配对 wall 增幅 | 配对吞吐变化 | sync→coop guest service | coop yield 次数 / 总时间 | residual sync→coop |
|---|---:|---:|---:|---:|---:|---:|---:|
| 1 × 300k equal | 9.94 | 11.18 | +12.8% | −11.4% | 9.28→9.60 | 1 / 0.88 | 0.175→0.205 |
| 2 × 160k equal | 14.35 | 15.39 | +7.1% | −6.7% | 13.62→13.95 | 1 / 0.70 | 0.200→0.240 |
| 8 × 80k equal | 43.92 | 82.71 | +87.2% | −46.6% | 42.74→44.19 | 5 / 37.01 | 0.370→0.455 |
| 16 × 80k equal | 88.38 | 203.00 | +129.4% | −56.4% | 86.21→92.12 | 11 / 108.11 | 0.675→1.025 |
| 4 × 80k sys1 | 45.44 | 82.36 | +79.5% | −44.3% | 44.47→45.02 | 5 / 36.21 | 0.265→0.335 |
| 4 × 40k sys16 | 219.56 | 316.22 | +43.2% | −30.2% | 218.75→220.14 | 10 / 96.39 | 0.235→0.455 |
| 8 × 80k trace-off | 43.59 | 81.83 | +87.0% | −46.5% | 42.60→43.99 | 5 / 37.11 | — |

百分比是逐 pair ratio 的 median，不能用表中四舍五入后的
总体 median 重新计算。8-task 各 pair wall +83.2%~+89.9%，
16-task +125.8%~+136.3%；cold 8-task +70.4%，warm recheck
+87.2%，sys16 cold +48.6%、warm recheck +46.3%。
8-task 有相同 88 dispatch / 87 switches；配对 residual 仅多
0.075ms（总运行期间），guest service 多 1.285ms，而总 wall
多 38.64ms、yield 37.005ms；其 35 个 yield 的 p50/p95/p99
为 11.960/12.180/12.200ms（并非每次都如此，最小 0.045ms）。
**这是宿主让出/恢复的 elapsed time，不是每次 context switch
花掉十几毫秒处理 CPU 指令。**
8-task measured allocation 3316→5020 B（trace-off 4180→5884 B，
差值同为 1704 B）；无 GC collection。16-task 4652→7028 B。
Ready→dispatch p99（已 dispatch 的实际等待）8-task
11.97→20.48ms，16-task 25.94→57.25ms；多任务下延迟也变差。

## SAB/IRQ 与 timer 响应

| RTT / timer lateness (ms) | n / arm | sync p50 / p95 / p99 | coop p50 / p95 / p99 |
|---|---:|---:|---:|
| eventfd，idle | 336 | 0.145 / 0.435 / 2.915 | 0.155 / 0.505 / 2.585 |
| eventfd，8 runnable | 336 | 1.365 / 8.330 / 14.075 | 6.105 / 19.850 / 27.365 |
| eventfd，8 runnable burst | 336 | 1.415 / 9.250 / 11.200 | 9.325 / 28.405 / 33.150 |
| callback，idle | 336 | 0.075 / 0.175 / 0.780 | 0.085 / 0.235 / 0.835 |
| callback，8 runnable | 336 | 0.155 / 0.925 / 1.295 | 1.745 / 10.785 / 13.135 |
| timer，idle | 168 | 4.205 / 5.700 / 6.865 | 4.465 / 5.790 / 6.940 |
| timer，8 runnable | 168 | 0.565 / 1.085 / 1.655 | 1.135 / 8.215 / 8.715 |

Idle I/O wall 251.72→251.15ms，均无 periodic yield；busy I/O
5ms wall 248.36→258.15ms（受固定 host cadence 约束），但
guest service 233.93→104.79ms、14 次 yield 共 144.82ms。
普通同步 scheduler 本身已具备 SAB/IRQ 轮询，不能将这组现象
解释为所有 host Promise/WebGPU completion 同样能够在同步
Run 内得到执行。

## 单独控制：拆分实际 host yield

第二次 publish 增加 JS timer start→callback elapsed 观测，
保持 managed await hook 不变。独立 4 配置 ×3 pairs =24/24，
不并入主矩阵。8-task 的 15 次 yield，16-task 的 33 次 yield：

| 配置 | managed await p50/p95/p99 ms | JS timer p50/p95/p99 ms | await 减去 JS p50/p95/p99 ms |
|---|---|---|---|
| 8 CPU | 12.075 / 12.200 / 12.200 | 6.025 / 6.070 / 6.070 | 6.050 / 6.130 / 6.130 |
| 16 CPU | 12.090 / 12.160 / 12.170 | 6.035 / 6.055 / 6.055 | 6.055 / 6.105 / 6.115 |
| 8 CPU + I/O | 12.080 / 12.160 / 12.550 | 6.035 / 6.055 / 6.435 | 6.055 / 6.110 / 6.125 |
| 1 CPU | 0.855 / 0.945 / 0.945 | 0.815 / 0.895 / 0.895 | 0.040 / 0.050 / 0.050 |

8/16 task 的典型长等待约一半来自 JS timer，另一半出现在
JS timer callback 到 managed await 之后；两列为同一 worker
的独立 elapsed，差值含 import、Promise、宿主调度、continuation
与测量误差，**不等于 C# 栈恢复消耗的 CPU 时间**。目前测量足以
定位主要延迟边界，尚不足以确定 runtime 内部究竟使用哪一个
timer 或调度队列。

## 单独控制：真实 host ioctl 快路径与真实挂起

第二次 publish 加四个 arm：原普通 IAsyncIoctl 同步完成
（sync/coop pump）；标记 ICooperativeHostIoctl 同步完成
（coop）；标记同接口实际 JS Promise 异步完成（coop）。
真实 AArch64 ioctl 循环含 fd/request 和返回值 123 的检查，
每个 task 全部 exit 0；记录进入、pending、completion 数，
异步 arm 每次都实际 pending。JS Promise 仅 queueMicrotask
完成，不人工加入 timer/GPU 延迟；真实 scheduler async idle
IRQ 等待和 continuation 路径。每 case 预热 32 个同 variant
请求、关闭 slice tracing，7 次随机交错四臂。8/8 smoke、
56/56 formal，共 14 个完整四臂组；不混入 CPU 正式矩阵。

| task × 调用数 | plain sync µs/call | plain coop | marked immediate coop | marked pending coop |
|---|---:|---:|---:|---:|
| 1 × 1000 | 1.820 | 1.805 | 1.955 | 5803.660 |
| 8 × 256 | 1.892 | 1.868 | 2.048 | 766.016 |

这里的 µs/call 是整批 wall / 完成调用总数（包括 guest 指令，
不是单次 syscall latency），8 task 的 pending 并发可共享
event-loop turn，所以摊薄。立即完成差异只有约 0.15µs/call；
pending 1 task wall 5.804s，1000 次 idle wait 共 5.690s，
idle p50/p95/p99=6.060/6.135/6.195ms（7000 样本）。
8 task 2048 calls wall 1.569s，256 次 idle wait 共 1.470s，
idle p50/p95/p99=6.105/6.215/6.430ms（1792 样本）。
四臂 periodic yield 全为 0。即使 Promise 不包含真实 GPU 工作，
当前异步完成路径亦产生 ms 级恢复等待。单 owner allocated
bytes/call：1 task 1.47/7.65/7.65/703.34；8 task
2.30/5.32/5.32/586.51。开销属于当前完整 synthetic host
completion 路径，不代表每一次 ANGLE 命令的独立实测延迟。

## 建议与复现

优先研究真实 host event-loop turn 的快速机制、Promise→
managed continuation 的唤醒策略、只在必要时使用 async，
并确保 pending completion/stop/timer/message 都有可证明的
有界进展。现有普通 immediate syscall fast path 应保留。
不要以本测量的 elapsed 断言 C# async 状态机恢复本身耗费
6ms CPU；也不能简单以悬挂整个 arbitrary managed/native 栈
替代 task scheduler 所有权或 GC、安全释放契约。

本地 evidence: `/private/tmp/podish-cooperative-overhead.MtEdIc/`。
`src/`、`publish/` 对应主矩阵；`host-src/`、`host-publish/`
对应第二次实验。两个 stage-manifest 保存原生产源码及 staged
source SHA，原始 managedRaw/ticks、warmup、clock warnings、
全部 raw trials、manifest/environment、console、exit；
`formal/`、`host-formal/`、`yield-recheck/` 各有
overhead-summary.json 和 trial/pair CSV。主矩阵第一次
staged snapshot 不含第二次 JS timer 观测，保留原产物，
不覆盖原证据；仓库提交的 harness 可复现两类实验，
增加的小观测开销需视为新复验而非原始样本。

在 repo 根目录依照
[原 harness 的 pinned publish 指令](scheduler-browser-baseline-harness.md#4-复现命令)
使用同 hash archive 和匹配 SDK，stage 至新外部目录并
fresh publish，授权独占 Chrome 后运行：

```sh
for profile in overhead-smoke overhead overhead-host-smoke overhead-host overhead-yield
do
  python3 benchmark/scheduler-browser/run_browser.py --plan --profile "$profile"
  python3 benchmark/scheduler-browser/run_browser.py --execute --profile "$profile" \
    --site "$SITE" --chrome "$CHROME" --out "$E/$profile"
  python3 benchmark/scheduler-browser/summarize_overhead.py "$E/$profile"
done
```

本轮只更改 benchmark 与报告，不涉及生产回归门禁；Node 原 ring/
IRQ protocol control、Python 原 summary schema/filter control、
JS/Python syntax checks、两次真实 publish 均成功。没有
重跑全 Android、Native 或 WebGPU 门禁，不能将本测量替代它们。
