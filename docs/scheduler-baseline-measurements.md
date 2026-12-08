# Fiberish 当前调度器 A0：公平性与真实 I/O 微基准

日期：2026-12-08。生产基线 `43beb6ff`（Round 8 cooperative futex wake
修复已在内），研究工作树起点 `738861be`；其与主线合并点 `3df08c43`
的生产源码一致。本报告落实
[调度策略研究](scheduler-policy-research.md) 的 A0 实测，**没有实现或
比较新的 scheduler policy**。

## 结论先行

- **同成本、普通 runnable 的轮转次数相当公平，但响应不快。**
  2/4/8/16/32 个 AArch64 CPU-bound guest 线程，在第一个线程完成前，
  每线程各获得 5 次 1000 万指令 quota，完成相同循环工作。等权 owner
  占用时间 Jain 指数中位数约 0.978–0.998，但 32 线程 Ready→dispatch
  P99 达 **223.23 ms**，最大实测 **232.41 ms**。
- **不同真实执行成本使按次数公平不等于时间公平。** 固定 128 指令循环，
  一半线程替换少量 ALU 指令为真实、同步的 guest getpid syscall，
  不改变每轮指令数。约 1:2 cost 组的慢线程一半取得约 65–68% 的
  service；约 1:8（随 host/runtime 实际差异变化）组取得约 91–92%，
  Jain 约 0.58–0.59。8 线程后一组观察到最大 Ready wait **381.81 ms**。
- **TTY 严格优先级的独立问题**：一次受控 foreground wake hint 后，
  4 个等成本 worker（两个 foreground TTY、两个普通）在全部 5 次
  重复中，第一 worker 连跑 204 个非终止短段，其余三个仍 Ready 而
  无 dispatch，直到该 worker 完工；共同 runnable 前缀的 Jain 为
  0.25。有限试验不能证明无限饥饿，但直接证实了不均衡的优先 admission
  和同类已入普通队列 token 不会主动升级。
- **真实 I/O 不是 ingress 已发生就结束**。Host producer 投递事件，
  scheduler owner 真正写 semaphore eventfd，guest 真实 read 后再用
  write 回复。0 CPU 竞争、5 ms 请求间隔，P50/P95/P99 为
  **0.04/0.26/5.47 ms**（首次冷路径造成尾部）；16 CPU 竞争则为
  **64.27/116.19/125.61 ms**。16 竞争的纯 host callback P99
  8.24 ms，而已阻塞 consumer 的 Ready→guest entry 中位数约
  100 ms，主要延迟在任务被接纳后的等待，不能用 callback latency
  冒充用户响应。
- 数据支持先实验**更短的安全运行段与有界 ingress**，再在相同机制下
  实验 owner-service vruntime 与单 FIFO。仅固定降低 instruction
  quota 不保证消除异质时间份额偏差；仅用 vruntime 又不能打断正在
  执行的长段。这是基于 A0 的设计判断，**不是 A1/B/C 的实测收益**。

全部 40 种配置 × 5 次 = **200 个独立进程 trial 成功**：
普通/异质/TTY 固定工作量及观测开关 65 次、真实 I/O 75 次、
callback 40 次、timer 15 次、futex 对照 5 次。真实 I/O
**1,800/1,800** 请求获得实际 guest write 回应，全部 read/write
成功、consumer 退出码 0；无 trial timeout、丢弃样本或非零退出。
所有数字都是 Stopwatch 或已有 guest CPU accounting 代理实测；
没有把指令数换算成虚构的时间或把 native 结果标为 Browser 数据。

## 环境、证据与资源约束

| 项目 | 设置/实况 |
|---|---|
| host | Apple M5 Max / Mac17,6，arm64，18 逻辑 CPU，64 GiB，Darwin 27.2.0 |
| 源码 | 649 个 tracked production 文件与 Round 8 host test-source 逐字节 SHA-256 一致；`git diff 3df08c43 HEAD -- Fiberish.Core Fiberish.X86 libfibercpu` 无差异 |
| managed 编译 | .NET SDK 12.0.100-alpha.1.26604.107；Runtime 12.0.0-alpha.1.26604.107；Release、dual guest 定义、关闭 SMP、关闭 BootProfile；仅串行 `-m:1` 构建观察副本和小 harness |
| 本次 guest | **Native AArch64，1 vCPU，interpreter/baked blocks**。未设置 runtime JitMode；[ArmDirectJitEnabled](../libfibercpu/src/jit/arm_direct_jit.cpp#L695) 需要明确 Exact/Region 选项，本试验没有设置；不声称 native JIT 编译效果 |
| native 库 | 复用 Round 8 已验证 unchanged host regression library；Mach-O arm64，SHA256 `7987691c12c696bfff5c75ce7867081f32e9cb80f6c0ee818a025e127da10118`；嵌入签名显示 3m preset、static specialization ON、两 ISA、AArch64 SMP false、X0,X1 pins、TLB 1024。未重新编译旧库，未取得其完整 CMakeCache/compiler invocation；不把另一个 native CTest 的 JIT ON 配置当成本库配置 |
| quota | 普通 10,000,000 guest instructions；TTY short 250,000，grace 50 tick-ms / 其它普通 grace cap 1,000,000；实际请求 quota 每段记录。此次 TTY trace 观测 250k 与 10M，没有命中 1M。仍使用原 positive futex wake/defer、timer/ingress/idle |
| 时间轴 | host Stopwatch monotonic，Frequency=1,000,000,000 ticks/s，精度不等于 1 ns；同一进程内记录差值，无 wall UTC / guest clock 混用 |
| 冷/暖 | 每 trial 新进程、独立 guest memory/cache；单次 run 的 first dispatch / subsequent full dispatch 分层。IO 请求 1 与后续分别汇总。运行 managed JIT/tiered compilation、OS 调度和 GC 未禁用，不把冷路径全部归因于 native JIT |
| 并发限制 | 所有 trial 顺序执行，最多一个测试 child；每次后 40 ms 空闲间隔，外层 22 s timeout，guest Run 8/15 s guard；最长 child 1.723 s（含启动/退出）；全部 child wall 累计 87.56 s，child CPU 76.88 s。未启动 Chrome、Android、全系统 guest、GPU 工作或大规模编译 |
| 其他主机活动 | STK 图形专项独占 Chrome，故**非独占 host**：trial 起止 `ps` 聚合，Chrome CPU max-of-two-snapshots 中位 119.5%（106.7–190.0%，100%=1 logical core）；编译器类抽样 0%，other 中位 63.65%（54.6–424.9%）；node 中位 1.8%。仅快照，无法排除试验中间的编译/宿主 preempt。样本保留，无因慢值删除；建议空闲时重复，不能声称独占性能 |

### 外部证据目录（新建，不修改以往 Round 8 证据）

`/private/tmp/podish-scheduler-baseline-20261208-102929/`

- `source-provenance.json`：逐文件验证旧 native artifact 对应的生产
  source tree 与当前相同；`native-signature.txt`：库的 embedded
  build signature；`base-to-mainline.stat`：对比 baseline 与合并点。
- `build.log`、`app-build-final.log`：串行 build 成功；编译的是在该
  外部目录复制的 Core 源码，非本 Git worktree。初始 smoke/calibration
  JSON 保留在目录根，**不加入** 200 个正式 trial。
- `trials/environment.json`：环境、种子、所有 case、最终使用 assembly/
  library 及实测 harness 源码 SHA256；`trials/manifest.jsonl`：
  run order、seed、退出状态、host 摘要、耗时、host child CPU。
- `trials/<order>-<kind>-<n>-<variant>-<trace>-r<rep>.json` 和
  同名 stderr：全部原始 samples（共 200 个 JSON）。
- `trials/summary.json`：每项聚合分位及 5 次 trial 的 min/median/max、
  sample count、完整性检查；`fair-trials.csv`、`fair-shares.csv`、
  `slices.csv`、`requests.csv`、`futex-wakes.csv` 是直接可绘图的
  每任务和分段数据，含 trial ID、原始 tick、转换后的 ms。
  不提交这些运行产物或二进制。仅对原始记录作派生汇总。
- `repro-smoke/`：正式矩阵后，用最终提交版本的 prepare.py 从零创建
  外部诊断项目并重复 build，再单跑 2 worker / 8 请求 eventfd，8/8
  真回应且 consumer exit 0；不加入正式 200 trials。

## Harness 与观测定义

源码在 [benchmark/scheduler-baseline/](../benchmark/scheduler-baseline/)。
`prepare.py` 将 Git tracked Core .cs 拷贝到外部目录、链接既有 native
test artifacts 和生成器，以独立 Release project 编译；不触碰旧证据、
生产源码、SMP/guest ABI、quota、wait 条件或权限检查。诊断副本仅插入
四类观察点：

1. [KernelScheduler.EnqueueReadyTask](../Fiberish.Core/Core/KernelScheduler.cs#L719)
   真正 enqueue（不是外部 publish，也不是任意 callback）的 timestamp。
   初始化入队时间统一设为 Run 开始，排除 guest 构造/代码映射耗时。
   这个 probe 捕获实际新 token；CPU loop 每次正常 quota 不重复 wake。
   不能推广为所有 stale-token 场景的 Ready 语义。
2. Run loop 中 `task.RunSlice(instructionLimit)` 前后 stopwatch，
   记录实际传入 quota、task TID、结束状态和原有 `UserCpuTimeNs`
   delta（现有 wall-based guest accounting）。
3. [FiberTask native run 入口](../Fiberish.Core/Core/FiberTask.cs#L2028)
   timestamp（第一次进入实际 guest 执行的最近 host proxy，而非精确第
   一条机器指令的硬件时间戳）。与纯 continuation dispatch 分开。
4. 正常 [WakeFutexForSyscall](../Fiberish.Core/Syscalls/SyscallHandlers.Thread.cs#L253)
   已有执行/让出判断之后记录真实 wake count 和时刻；不伪造 wake。

观测是 owner-only、预分配 list 容量 8192 的值类型记录、event 记录数组；
跨 host producer 的请求时间在投递前写各自记录。无 per-slice 磁盘 I/O，
不做 spin wait 模拟 I/O，不开启 boot profile/logging 热循环。
每个 CPU 非终止 slice 读一次 guest X11 取得已完成循环工作量；
不能从 quota 推断实际退休计数（最后一个 slice 可能提前 exit）。
每次运行结束后才 JSON serialize。

- **service wall proxy** = dispatch End−Begin（含该 task 准备、
  guest run、同步 syscall 和完成/停退管理；不包含独立 ingress drain、
  idle）；已有 `UserCpuTimeNs` 的差额独立作为更窄的 native-run
  elapsed proxy（仍含同步宿主工作）。停顿也可能计入两者，非真实
  thread CPU time。host process CPU 另记录（含 setup/cleanup/producer）。
- **share** = 共同 runnable 前缀内 task service / 所有 worker service；
  **共同前缀**从 Run 起到首个终止 dispatch 的 Begin（避免把该终止
  段退出清理算成 share）；固定工作量仍一直运行直到全部线程退出。
  普通 CPU 任务的 5 个全 quota 段均包含在前缀。TTY 情况第一线程
  极早完成且余者未运行，零份额照计。Jain = (sum x)^2/(N sum x²)，
  x 为等权各 task service；guest nice 当前为 stub，未假称支持权重。
  绝对 share error 用百分点相对 100/N。
- **Ready wait** = dispatch Begin−最近实际 enqueue；在表中汇总全部
  CPU dispatch（含启动和末段），另存 common-prefix 样本。
  **switch** 只计相邻 dispatch 的 TID 改变，和 native enter 数不同；
  不能把同一 task 重新入队视为不同 task context switch。
- **分位数**采用 nearest rank ceil(p*n)；表中 p99 是所有 5 次 trial
  样本合并，trial p99 的范围另外列出。小样本（如 8 个 blocked IO）
  的 P99 实际就是最大值，不能声明统计上稳定的总体尾部。

### 固定工作

真实 guest 在 scheduler 中执行 AArch64 指令（小匿名代码页、guest
register、Linux syscall），未用 MockEngine、人工 delay 代替 CPU。
普通/异质组是共享一个真实 Process/VMAManager/SyscallManager 的多个
独立 FiberTask/engine（harness 以现有构造/注册 API 建任务，不测
guest clone/pthread 创建成本），按正常 Ready/Running/exit 路径执行。
每线程固定 400,000 次循环、每循环 128 条指令（126 个 body slots，
SUBS/BNE 控制）；只有循环计数耗尽才访 exit(0)。每线程固定循环
指令工作 51.2M（另有 exit）。普通 body 是 ADD；异质组奇数下标
用 1 或 16 次真实 getpid SVC 替换 ADD（相同循环计数及 body 长度），
不是人为 sleep。测得 cost ratio 不是严格预设整数。此混合场景同时
包含 guest/managed syscall cold/tiering cost，因此不能把差异全解释为
guest ISA 指令执行速度。TTY 用 4 个独立进程，以合法 controlling
TTY/PGID 构造两个 foreground；第一轮 owner ingress 中调用一次受控
`NoteInteractiveWake` 作为策略条件（**不是实际终端输入**，无重复
boost 或生产修改）。

## 1. 同成本 CPU fairness

每配置 5 次。share/Jain、span 和 throughput 为 5 次中位数，方括号
为 5 次 min–max；ready 是全部合并样本，单位 ms。Work/s 是实际固定
循环迭代/s（以 M 表示百万），不是合成指令延迟。

| workers | run ms | owner share Jain | 最大份额偏差 pp | 最小–最大 task share（各 trial 极值的中位） | dispatch / switch | M loops/s |
|---:|---:|---:|---:|---:|---:|---:|
| 2 | 88.80 [80.79–104.84] | .998 [.995–1.000] | 2.46 [0.62–3.55] | 47.54–52.46% | 12 / 11 | 9.01 |
| 4 | 157.59 [149.20–171.46] | .978 [.920–.992] | 5.83 [3.61–9.71] | 20.41–30.83% | 24 / 23 | 10.15 |
| 8 | 292.68 [268.41–296.65] | .984 [.967–.988] | 2.72 [2.49–4.07] | 10.36–15.15% | 48 / 47 | 10.93 |
| 16 | 555.15 [489.29–591.84] | .982 [.966–.991] | 1.88 [1.49–2.45] | 4.82–8.13% | 96 / 95 | 11.53 |
| 32 | 1040.73 [1034.04–1100.75] | .985 [.977–.987] | 1.07 [0.88–1.23] | 2.39–4.10% | 192 / 191 | 12.30 |

每次共同前缀内每任务均为 5 × 10M quota，完成 390,625/400,000
次循环；每次全 run 6 dispatch/task，全部退出 0。不是每线程
主动 yield；以真实 native quota 返回驱动 task requeue。用现有
guest-run elapsed proxy 算 Jain 的中位数分别为
.995、.982、.984、.984、.986，结论一致。

| workers | ready samples | Ready→dispatch P50 | P95 | P99 | max | 后续 full-quota guest service P50/P99 (ms) |
|---:|---:|---:|---:|---:|---:|---:|
| 2 | 60 | 7.88 | 11.00 | 12.41 | 12.41 | 7.78/9.40 |
| 4 | 120 | 19.70 | 24.91 | 26.84 | 28.69 | 6.84/9.50 |
| 8 | 240 | 43.46 | 53.07 | 57.29 | 58.83 | 6.86/9.55 |
| 16 | 480 | 92.64 | 110.29 | 123.68 | 130.56 | 6.42/9.52 |
| 32 | 960 | 190.07 | 212.20 | 223.23 | 232.41 | 6.32/9.43 |

可见单次普通段约数 ms（固定 quota，实际成本波动显著），队列轮长
随 runnable 数量增加；不是 native CPU 上有 32 个可独立跑的 host
thread。32 worker 理想每 task 3.125% share，1.07 pp 偏差虽看似小，
相对约为 34%，不宣称精确公平。4 worker 某次 Jain 仅 .920，
host/slice cost 波动、有限 5 次轮转均有影响。

**观测开销控制**：8 worker 等成本，各 5 次 sink on/off，固定同样
guest 计数。无 sink（hook 仍存在但 delegate 为空）run 中位
296.20 ms [278.93–321.96]、开启 292.68 ms [268.41–296.65]。
约 −1.2% 的中位差在 run 波动方向内，不能理解成观测加速或负开销；
只能说在该较粗 quota 实验未检出显著正 overhead，并未精确估算
每次 Stopwatch/寄存器读取成本。未对最小 250k 运行段或 Browser
单独测量开销。两组 dispatch 数不比较（off 本来不记录），不是 0 次
真实执行。JIT/cache first/full subsequent 样本均保留；无需用模拟
费时代替计时。

## 2. 异质 cost：次数公平、时间不公平

一半线程是普通 ADD，另一半为真实 syscall body；5 次重复。
Ratio 是每 trial 第二个及以后 full quota 的两个组 guest service
中位数之比，再取 trial 中位及范围。慢组本应取得 50% 的等权占用；
这里是共同窗口**实际 owner wall service**份额。

| workers / variant | 实测 slow:fast ratio | 慢组份额 % | owner Jain | 最大份额误差 pp (median) | run median ms | M loops/s |
|---|---:|---:|---:|---:|---:|---:|
| 2 / sys1 | 1.94 [1.82–2.01] | 65.97 [63.59–66.39] | .91 [.90–.93] | 15.97 | 149.97 | 5.33 |
| 4 / sys1 | 2.41 [1.87–2.53] | 68.09 [66.74–69.98] | .88 [.85–.89] | 11.75 | 246.78 | 6.48 |
| 8 / sys1 | 1.61 [1.47–2.11] | 65.39 [64.57–69.42] | .91 [.86–.92] | 5.13 | 432.20 | 7.40 |
| 2 / sys16 | 8.13 [7.71–10.10] | 91.46 [90.31–92.17] | .59 [.58–.61] | 41.46 | 496.51 | 1.61 |
| 4 / sys16 | 8.95 [8.63–11.89] | 91.38 [90.36–92.10] | .58 [.57–.60] | 26.29 | 877.87 | 1.82 |
| 8 / sys16 | 11.79 [8.38–13.40] | 92.00 [90.76–92.83] | .58 [.57–.59] | 15.39 | 1559.46 | 2.05 |

约 1:2、1:8 是**校准目标**，不是被硬编码的模拟时间；
8-way sys16 暖样本实际 ratio 明显超过 8，完整报告不选择性删除。
每 task 仍恰好 5 个非终止 10M 段、391k 左右循环工作；两种慢组
完整固定工作也完成，绝对 work throughput 不可直接与 ADD 算术
效率等同（syscall 语义成本不同）。

| workers / variant | samples | Ready wait P50/P95/P99/max ms | full quota first (各 task) service P99 | 后续 full quota service P99 |
|---|---:|---:|---:|---:|
| 2 / sys1 | 60 | 9.46/18.11/20.65/20.65 | 20.20 | 17.60 |
| 4 / sys1 | 120 | 31.24/43.19/44.73/44.88 | 20.39 | 18.65 |
| 8 / sys1 | 240 | 66.65/85.78/87.56/88.91 | 19.45 | 18.03 |
| 2 / sys16 | 60 | 9.54/160.50/166.53/166.53 | 166.06 | 75.56 |
| 4 / sys16 | 120 | 85.36/180.18/236.86/237.00 | 165.42 | 73.35 |
| 8 / sys16 | 240 | 228.16/311.89/373.44/381.81 | 167.11 | 72.08 |

同 quota 的慢段即使不考虑 Ready 队列已长达几十 ms，
首次甚至超过 160 ms；这是同步 managed syscall-heavy workload，
不能单靠公平排序抢占正在运行的段。

### Foreground TTY 对照（4 个等 cost workers）

两个 TTY 的 foreground PGID 合法，另两个普通。四者先以普通 token
入队，第一轮 drain 仅一次 NoteInteractiveWake，两 foreground 有
burst/grace。每次第一 worker 被出队后随短段 requeue 入 foreground，
而已经被预约在普通队列的另一 foreground 未被自动搬移。结果：

| 指标 | 5 次结果 |
|---|---|
| 共同前缀到第一个终止 dispatch 被选 | 41.92 ms [39.82–43.56] |
| 每 task 前缀 dispatch | 每次 [204, 0, 0, 0] |
| 共同前缀 owner share / Jain | [100%, 0%, 0%, 0%] / 0.250 |
| 普通 task 最早首次 dispatch | 各 run 55.69–60.67 ms（第一终止段结束后） |
| Ready P50/P95/P99/max (1130 样本) | 约 0/10.86/59.59/66.11 ms |
| 全 run 计数（median） | 226 dispatch / 19 switches；5 次总计 1,040 次 250k quota、90 次 10M |
| 固定工作量全部完成 | 5/5；run median 150.91 ms [140.22–158.61]；10.60 M loops/s |

P50 极小是大量同 task 连续重入的结果，不表示系统整体很响应。
单个 hint、有限 50ms grace 仍造成普通和已有 token 的 foreground
等待；真实终端 workload 的 hint/arrival 分布尚未测，不能据此声称
所有 Android 线程都会进入此分类，也不能从有限案例证明无限饥饿。

## 3. I/O 响应：Host publish → eventfd → guest response

真实阻塞/唤醒使用
[EventFdInode](../Fiberish.Core/Syscalls/VirtualFDs.cs#L11) 的
EFD_SEMAPHORE 模式。独立 host producer thread 在 consumer 首次真实
read 返回 Waiting 后，由 AutoResetEvent 唤醒开始发请求；不是忙轮询。
每个请求发布一个普通 ingress action，owner 调用真正
`WriteFromHost`（计数加 1，正常 wait queue completion）。
guest AArch64 loop 真实 `read(fd, buf, 8)`、验证返回值 8，随后
真实 `write(responseEventFd, buf, 8)`、验证返回值 8。观察 inode
只 override 方法在调用 base 成功后 timestamp，不改资源或 wait
行为。后续请求如果在 consumer 还未 dispatch 时累积到计数器，
一条 native slice 可以作多个普通同步读/写，不把它们假作独立 Ready
转换。每组 24 个请求 × 5 次，24 次 read/response 全部完成。

CPU 竞争 0/2/4/8/16：CPU loop 初始工作上限远大于 trial，响应全部
完成后退出 scheduler 并清理 load task；所有竞争 worker 在测量窗口内
保持可运行，没有为了等待 producer 而 yield。该项不是固定总 CPU
work 的吞吐比较，公平性数据在 §1–2。Cadence 5 ms、20 ms 周期及
20 ms 间隔每批 4 request（burst），第一发布相位由固定 seed
20261208+rep 取 1–3 ms 偏移。记录了 due 和实际 publish，Thread.Sleep
的 host jitter 不算为 publish 后的 scheduler latency。

**定义**：Publish=host 调 ScheduleFromAnyThread 之前；Ingress=owner
action 入口（随后 eventfd 真 write）；Read=base ReadToHost 成功
的时刻（可能在 async continuation，也可能在 guest inline syscall）；
Ready=阻塞 read 真正成功后的 task enqueue；Guest=之后 native
Run entry；Reply=之后的真实 guest write 到 response eventfd 成功。
Publish→Reply 是 **单向 host 请求至 guest 回应提交**，不是生产者
host 再读取返回值的 round trip，更不是 UI 物理呈现时间。Inline
read 不生成独立 ready/guest 样本，空字段保留；所有 1,800 个请求的
Publish/Ingress/Read/Reply 均实测。总计 blocked 550、inline 1250。

### 汇总：end-to-end

各行 120 个 requests，单位 ms。Trial P99 范围（每 trial 24 样本，
即该 trial 最大值）保留用来了解跨次波动。Ingress P99 仅表示到 owner
callback，与真正 guest response 的差别见下表。

| 外部间隔 | CPU workers | Publish→Reply P50 | P95 | P99 | max | trial P99 min–max | Publish→Ingress P99 |
|---|---:|---:|---:|---:|---:|---:|---:|
| 5 ms | 0 | .04 | .26 | 5.47 | 5.52 | 5.01–5.52 | .23 |
| 5 ms | 2 | 15.86 | 31.13 | 33.67 | 35.54 | 31.80–35.54 | 8.58 |
| 5 ms | 4 | 21.93 | 38.92 | 43.43 | 47.18 | 36.90–47.18 | 8.00 |
| 5 ms | 8 | 33.12 | 60.49 | 64.24 | 65.93 | 60.37–65.93 | 8.43 |
| 5 ms | 16 | 64.27 | 116.19 | 125.61 | 130.44 | 114.12–130.44 | 9.40 |
| 20 ms | 0 | .08 | .28 | 5.63 | 5.66 | 4.94–5.66 | .23 |
| 20 ms | 2 | 20.89 | 31.16 | 32.84 | 33.35 | 30.42–33.35 | 8.45 |
| 20 ms | 4 | 22.00 | 41.52 | 46.11 | 50.78 | 41.20–50.78 | 8.09 |
| 20 ms | 8 | 38.53 | 71.14 | 75.46 | 75.86 | 63.17–75.86 | 8.55 |
| 20 ms | 16 | 60.98 | 113.75 | 121.44 | 126.68 | 108.53–126.68 | 8.02 |
| burst | 0 | .08 | 5.42 | 5.82 | 5.84 | 5.20–5.84 | .62 |
| burst | 2 | 20.13 | 33.51 | 34.30 | 34.30 | 25.25–34.30 | 8.14 |
| burst | 4 | 28.03 | 48.04 | 48.07 | 48.07 | 37.33–48.07 | 8.81 |
| burst | 8 | 36.55 | 61.91 | 71.24 | 71.31 | 55.37–71.31 | 7.64 |
| burst | 16 | 59.99 | 118.03 | 120.03 | 120.03 | 108.04–120.03 | 7.15 |

### 关键分段（20 ms cadence，便于观察较多真正 blocked read）

单元格 P50/P95/P99/max，ms；Publish→Ingress/Ingress→Read/
Read→Reply 为全部 120，无样本遗漏。仅在真实 blocked-read 后
发生 Ready 的记录上计算 Ready→Guest 等阶段，分母单列。
不同阶段分位数不能相加当 end-to-end 分位数。

| CPU workers | Publish→Ingress | Ingress→Read | Read→Reply | blocked / inline |
|---:|---:|---:|---:|---:|
| 0 | .02/.18/.23/.27 | .02/.20/1.35/1.41 | .05/.14/3.99/4.05 | 120/0 |
| 2 | 3.41/7.70/8.45/8.63 | .02/7.97/9.37/9.63 | 15.50/26.20/26.93/27.51 | 62/58 |
| 4 | 2.86/7.55/8.09/9.02 | 1.27/20.03/25.45/26.14 | .01/37.49/41.84/42.90 | 55/65 |
| 8 | 3.10/7.39/8.55/8.59 | 13.28/47.99/53.14/56.06 | .00/66.47/71.89/71.93 | 35/85 |
| 16 | 3.12/7.22/8.02/8.59 | 32.66/91.63/100.32/104.32 | .00/109.25/118.92/120.20 | 23/97 |

| CPU workers | blocked n | Ingress→Ready | Ready→Guest | Guest→Reply |
|---:|---:|---:|---:|---:|
| 0 | 120 | .05/.24/3.26/3.32 | .00/.01/.03/.04 | .01/.03/2.04/2.10 |
| 2 | 62 | 8.06/9.36/9.70/9.70 | 15.22/18.42/19.16/19.16 | .02/1.98/2.22/2.22 |
| 4 | 55 | 6.94/9.49/10.88/10.88 | 25.84/34.49/35.03/35.03 | .02/2.16/2.22/2.22 |
| 8 | 35 | 7.36/9.81/9.89/9.89 | 51.13/64.38/64.86/64.86 | .02/2.25/2.26/2.26 |
| 16 | 23 | 6.16/9.38/9.87/9.87 | 98.26/111.30/115.01/115.01 | .03/2.26/2.46/2.46 |

入口写入要等当前 CPU 段返回（约 8–10 ms 尾），异步 read completion
及真 Ready 又可能需一个段间机会，Ready token 通常在一整轮 CPU
队列之后才能进入 guest。积攒的同批事件 inline read 不需再激活，
但依旧等首次 dispatch；所有请求都计在 end-to-end，避免样本选择。

第一台空载试验的 P99 ~5 ms 不是稳定状态。5 ms cadence 的请求 1
（每次新进程第一次真实 read/response 路径）5 个样本 P50 5.07 ms；
排除每次第一个请求，115 个后续样本 P50/P95/P99/max =
0.042/0.185/0.256/0.708 ms。保留冷尾；不同负载下同样拆分：

| CPU workers | first request P50 ms (n=5) | 后续 requests P50/P95/P99/max ms (n=115) | blocked n (全部) |
|---:|---:|---:|---:|
| 0 | 5.07 | .04/.18/.26/.71 | 120 |
| 2 | 33.62 | 15.64/29.37/31.80/31.85 | 23 |
| 4 | 37.99 | 21.67/38.92/43.43/47.18 | 17 |
| 8 | 62.10 | 32.08/59.24/61.99/64.24 | 10 |
| 16 | 115.27 | 62.46/113.97/120.61/125.61 | 8 |

## 4. 对照：纯 host callback、timer、已有 futex

Callback 不写 eventfd；同样独立 producer、相同 cadence/publish
方式，测 owner 执行 callback 到结束；保留一个真实 waiting guest
使 idle scheduler 不因无活 task 退出。120 requests/配置的
Publish→callback-completion 结果如下。0 worker 是真实 idle
wake，对照 §3，不是无真实等待的微秒函数调用。

| CPU workers | 5 ms P50/P95/P99/max ms | burst P50/P95/P99/max ms |
|---:|---:|---:|
| 0 | .01/.18/.30/.40 | .01/.11/.25/.25 |
| 2 | 3.72/8.29/8.84/8.93 | 3.89/7.26/7.78/7.78 |
| 8 | 3.12/7.18/8.08/9.36 | 3.51/7.43/7.81/7.81 |
| 16 | 3.05/7.53/8.24/8.45 | 1.93/7.50/7.58/7.60 |

Timer：在 owner 初始化 24 个相隔 10 ms 的真实 ScheduleTimer，
按传入 delay 形成请求 deadline（调用前 Stopwatch 时间 + delay，
未人为提前 wheel）。时间到期至原 callback 开始；0/4/16 CPU，
每项 120 个样本，全部到期：

| CPU workers | late min | P50 | P95 | P99 | max (ms) |
|---:|---:|---:|---:|---:|---:|
| 0 | 1.18 | 3.85 | 5.50 | 6.17 | 6.25 |
| 4 | .15 | 3.91 | 8.23 | 9.40 | 9.44 |
| 16 | .40 | 3.60 | 7.94 | 9.31 | 9.89 |

无提前样本。空闲 timer 比纯 callback 慢，测到了 TimeWheel
ms round-up、host WaitOne timeout 和 owner 运行机会的组合；
本试验没有隔离 timer rounding/WaitOne quantization 的份额。
没有加 busy-poll 或改 high-resolution wait。
Host 本身的请求发布时间误差在 requests.csv 的 publish_delay_ms；
真实 I/O 5 ms cadence 的 P99 约 1.1–1.2 ms，非 end-to-end 的一部分。

Futex：两真实 AArch64 threads 按共享 word 交替 ownership turn，
Wait/Wake private syscalls 每线程固定 500 turns，共 5,000 wake
calls；观测 2,500 actual positive 和 2,500 zero wake，交替完成
且 10/10 guest exit 0。仅作已有 Round 8 机会机制控制，不算真实
设备 I/O。观察点为正常 actual Wake 返回后（含原 Yield 请求），
不是用户态锁拿到精确时刻；相邻不同 TID wake stamp 的差值，
以及同 TID 隔一个 peer wake 的非重叠 round trip：

| 测量 | n | P50/P95/P99/max (µs) |
|---|---:|---:|
| positive wake → peer 下一次 wake | 2500 | 1.42/1.63/4.25/793.08 |
| zero wake → peer 下一次 wake | 2495 | 2.46/3.17/7.71/220.25 |
| 同一侧 wake→下一轮同侧 wake（非重叠） | 2495 | 3.92/4.88/10.00/812.50 |

第一次 cold control 段为上百 µs；此 workload 无外部 CPU
竞争，而且 zero wake 不触发让出，不将其误称正数 wake。
快速依赖线程互相调度的结果不代表外部 eventfd 的响应。
本轮未关闭 futex yield 来制造对照或复现已修竞态。

## 5. 对策略选择的含义、未测量的边界

1. 对普通等成本工作，A0 的公平性不是首要瓶颈：5 轮共同
   窗口严格按次数轮转，service share 可接受但等待随 N 增长。
   试验 A1（更短运行段与 bounded ingress）、B（同机制的 FIFO）
   优先量化响应/吞吐的权衡。Native 10M 段实测 P99 约 9.5 ms，
   是目前收到下一 ingress/guest task 机会的量级；短 quota 应以
   wall service 观测作为调参目标，不能假设所有 workload 的
   guest instruction 成本相等。
2. 异质测试显示 **即使两个 dispatch 同样 10M guest 指令，CPU
   占用相差一个数量级**；纯缩短固定 quota 虽有望改善尾部，按次数
   份额并不会自动变成按时间公平。若短时间目标足够准确，FIFO
   对等成本接近公平；否则有理由进一步比较带真实 service charge
   （默认等权、无无限 sleep credit）的最小 vruntime。C 需与 B
   共享相同 quota/事件机制，比较公平/吞吐/ready 尾，不从本报告
   预报百分比。异质 workload 中单段冷 syscall 大尾还需要更细安全
   返回点/测量，heap policy 无法处理正在运行的段。
3. TTY 对照验证 strict priority 有会话内顺序不均衡的风险；
   支持去掉无界重入优先或明确限制策略，但尚未测长期真正 TTY
   人机交互，只判定原行为存在，保留 Linux 语义/正常 wait path。
4. **Round 8 positive futex wake yield/defer 不应删**。当前锁
   依赖控制确有快速交接机会；IO latency 来自普通 Ready 排队，
   不能把所有 I/O wake 当成 positive futex handoff，亦不能给
   人工 wake 或修改实际锁 ownership。
5. Native ≠ Browser：Browser AArch64 baseline 是 1M 普通指令
   quota、SAB host bridge/IRQ、Wasm worker/不同 JIT，和本 trial
   的 Native 10M 与 host Channel/WaitOne 不等价。未测 i386、
   native JIT runtime ON、SMP、Browser、Android、图形/audio
   deadline、真实设备耗电、CPU thread-time 分布或 64-thread；
   不外推绝对延迟。当次负载已达到用户要求的 32 workers；64
   不是必要，且资源受图形专项限制。结果仅有限采样，不是无饥饿
   证明，不是全系统 ANR/FPS/音频验收。

### 后续协调

- 图形专项完成后安排 **约 3–5 分钟独占 Native host**，复跑这
  200 个短测试（命令不变，新的 evidence dir），分辨宿主 activity
  造成的波动。不要把当前并发 Chrome 数据丢弃；并列报告。
- 若要测真正 Browser external SAB response，建议先准备一个小
  browser-wasm harness：无 rootfs、无 Android、一个真实 AArch64
  eventfd consumer 与几个 CPU workers，用生产
  `BrowserSchedulerHostBridge.Configure` 的 SAB input poll/
  dispatch/idle wait 契约传 request ID（publisher 在独立 host
  worker/main event source，不能用 guest owner callback 模拟外部
  发布）；记录同一 monotonic 域或校准 clock offset 的 publish、
  IRQ take、ready、guest response、宿主收到 reply 的时间。用
  0/2/4/8/16 workers、24 requests、同一 seed/cadence 复跑。
  这需要另立小型 Wasm harness/build，不能把本地使用 Thread 的
  native harness 直接叫成 Browser SAB。准备与构建另作低资源阶段；
  随后申请 **约 10–15 分钟独占 Chrome/Browser 微基准时段**，
  由主 agent 排期，不自行启动 Chrome、Android 或全系统 guest。
- 此后才比较尚未实现的 A1/B/C；若 Browser 的真实
  publish→IRQ 受宿主 event loop/renderer 限制，先分解机制延迟，
  不把整个 tail 归因于 runnable selector。

## 6. 重复命令

在生产源码与本基线一致且有 matching Release native test
artifacts / generator DLL / pinned SDK 的仓库执行。为避免高占用
native 编译，优先复用经校验的 artifacts。以下使用 Round 8 证据
只读路径；自定义 artifact 需核对源版本与 native 签名。新 evidence
目录必须尚未存在。

```sh
R=/private/tmp/podish-browser-round8-input.9yl3Ub
E=/private/tmp/podish-scheduler-baseline-repro-$(date +%Y%m%d-%H%M%S)
export DOTNET_CLI_HOME="$E-home" DOTNET_CLI_TELEMETRY_OPTOUT=1
python3 benchmark/scheduler-baseline/prepare.py \
  --artifacts "$R/test-src/Fiberish.Tests/bin/Release/net12.0" \
  --generator "$R/test-src/Fiberish.FsName.Generator/bin/Release/net12.0/Fiberish.FsName.Generator.dll" \
  --logging-generator "$R/test-src/Podish.Logging.Generator/bin/Release/net12.0/Podish.Logging.Generator.dll" \
  --dotnet "$R/dotnet-sdk/dotnet" --out "$E"
python3 benchmark/scheduler-baseline/run.py \
  --dotnet "$R/dotnet-sdk/dotnet" --prepared "$E" --repeats 5 --seed 20261208
python3 benchmark/scheduler-baseline/summarize.py "$E"
```

单项复核（已准备 executable，只跑一个短 process）：

```sh
A="$E/app/bin/Release/net12.0/Podish.Benchmarks.dll"
D="$R/dotnet-sdk/dotnet"
"$D" "$A" fair 8 equal 400000 20261208 trace
"$D" "$A" fair 4 sys16 400000 20261208 trace
"$D" "$A" io 16 20ms 24 20261208 trace
"$D" "$A" futex 2 turns 500 20261208 trace
```

脚本 seed、run order、每 trial 数量、原始 quantiles 及失败记录
以 evidence manifest/summary 为准。每项成功次数必须检查；
不能仅对成功请求的样本作“全部速度”的宣传。
