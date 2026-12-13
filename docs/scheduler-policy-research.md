# Fiberish cooperative scheduler：响应延迟与公平性研究

后续调研见[交互式调度、优先级继承与 SMP 选型](scheduler-priority-smp.md)。

研究日期：2026-12-08。源码基线：`43beb6ff8c28a98cf13d88bbaed20e147447d566`
（包含 Round 8 的 cooperative futex wake 修复 `796be119`）。
本报告是设计建议，不是实现、性能实测或 Android 兼容性验收。
仅阅读源码、已有验证报告和公开调度器资料；未运行 Android、Chrome 或构建 guest/native 产物。

## 1. 结论

**主推荐：单 owner 的、按实际占用量记账的最小虚拟运行时间调度
（bounded cooperative vruntime / variable-quantum stride）。**
保留现有事件、等待和 futex 机制；把普通 runnable 选择变成一条按
`(vruntime, enqueueSequence)` 排序的队列。每次交还控制权时，按该任务
真正占用 scheduler 的时间代理计账。任务睡眠回来时至少放在当前虚拟时间
下限，不积攒任意长的睡眠奖励。所有线程默认等权；短运行段本身就对
间歇性工作友好，无需辨认 Android 应用名、RenderThread 或进程前台状态。

**机制上最优先的是缩短并测量不可抢占的 guest 段，保证 ingress/timer
服务机会；排序策略本身不能解决长 JIT/同步宿主调用。** 面向 Browser 的
目标是普通运行段约 2 ms（这是软目标，不是硬实时保证）。保留正数 futex
wake 的合作式让出及延后 admission，并显式保护一次普通调度机会，防止
换成堆后无意中复现已有的两线程失败。

**简单 fallback：单 FIFO RR + 同样的小运行段及有界事件 drain**，保留
现有 futex defer。若虚拟时间计账/堆成本没有换来可测的好处，先采用 RR；
无需因为 Linux 采用 EEVDF 就复制它。对于串口/终端确实需要的特殊响应，
先用同一事件机制与小运行段验证，而非默认保留无限续期的优先队列。

先以 Browser/单 vCPU opt-in 做微基准，不动 native SMP 默认路径。
若收益成立再统一单 vCPU i386/AArch64，最后评估 native SMP 扩展；
不改变 guest ABI、futex 等待语义、地址空间协调、图形设备或安全配置。

## 2. 当前实现：policy 和 mechanism

以下链接为相对于本报告的路径，行号均以研究基线为准。

### 2.1 两条任务 ready queue，不等于两个入口事件通道

[KernelScheduler.cs](../Fiberish.Core/Core/KernelScheduler.cs)：

- 18–27、51–55：两个 FIFO `_foregroundRunQueue`、`_runQueue`；
  `TryDequeueInternal`（1547–1574）无条件先取 foreground，再取普通队列。
  类内 FIFO，没有比例、老化或背景最小份额。
- 660–742：`EnqueueTask` 必须在 scheduler owner 上运行，拒绝退出或
  retiring task；`IsReadyQueued` 是**预约 dequeue token**，不是 Ready
  状态本身。旧 token 可在 Waiting 后复用；缺失实体会扫描两个队列修复并
  再发 wake。dequeue 清 token，Run 检查状态后跳过 stale entry。
  `PrepareFreshWakeAfterAsyncWait` 还会清掉旧预约（见
  [FiberTask.cs:3308–3315](../Fiberish.Core/Core/FiberTask.cs#L3308)）。
  改数据结构须覆盖重复 wake、stale 实体和这条 fresh-wake 路径；
  不能让旧 token 清掉新 token 或漏掉真实 Ready。
- 744–790：foreground 由 task 的 controlling TTY 及其 PGID 是否等于
  `tty.ForegroundPgrp` 判定。只有此类任务的 `NoteInteractiveWake`
  会把每 task 的 burst 补到最多 3（不是加 3），并把 scheduler-wide
  grace 延伸到 timer wheel 当前 tick + 50 ms。不是 Android Window/
  Activity 处于前台，也不是 Linux nice/cgroup、RT/audio priority。
  普通 Android Binder/futex/epoll 依赖线程不应被假定有此 TTY。
- 719–727、1157–1199：admission 时取分类；已排队的普通 token 不因
  后续醒来自动搬到前台。dispatch 以队列来源 **或** 当下交互资格决定短
  quota；即使 grace 已过期，原 foreground token 仍享受这一 dispatch。
  [FiberTask.cs:208–227](../Fiberish.Core/Core/FiberTask.cs#L208)
  在 dispatch 消耗一次 burst，在普通 Yield/Running/CachePressure
  返回路径（2201–2213）清空剩余 burst，经正常 Schedule 再分类。
  因而 3 不等于必定连续给 3 个短 guest slices；中间的 async/continuation
  dispatch 也可能用掉 burst，grace 期间仍可反复入 foreground。

| 单 vCPU dispatch 分支（按顺序） | 最大请求 guest 指令数 |
|---|---:|
| interactive | 250,000 |
| 非 interactive，foreground grace 生效 | 1,000,000 |
| Browser AArch64 | 1,000,000 |
| 其他（含 Browser i386 默认） | 10,000,000 |

这是指令 quota 而非毫秒；syscall、fault、explicit yield、cache pressure、
ptrace 或 I/O 等均可能提前返回。热 JIT、冷编译、复杂指令、内存和 host
设备服务使同一 quota 的占用时长不同。

### 2.2 事件入口、时间与等待

- `_events` 和 `_urgentEvents` 是两条多 producer/单 reader 的
  unbounded Channel（32–45），与 runnable FIFO 独立。Wait/awaiter
  continuation 优先通过 ingress 执行（924–955），在 task context 下
  恢复 async syscall，再真正使 guest runnable；不是每条 callback 就
  对应一个 guest slice。`ExecuteEvent`（1383–1440）还处理 SyncContext
  Post/Send、退休、ResumeTask、完成 generation 等，保持原有状态门控。
- Run（1059–1222）每轮先以 `Stopwatch.ElapsedMilliseconds` 推进
  timer wheel，再 poll Browser IRQ，然后处理事件、接纳 deferred waker、
  选 task/等待。`DrainEventsWithBudget`（1301–1327）：若轮首已有任务
  （含 deferred waker），普通事件最多 64；无 runnable 则可 drain
  到空。在 SMP-enabled build urgent 另限 64，无 runnable 时 urgent
  唤醒了任务还会压缩普通预算；**非 SMP build urgent drain 不限数**，
  普通 drain 也可能在轮中已产生 runnable 后持续很久。64 个 callback
  不代表固定耗时。Timer wheel 的到期 callback 也不受 64 限制。
- [FiberTask.cs:1869–2213](../Fiberish.Core/Core/FiberTask.cs#L1869)
  先恢复 Continuation/async syscall、处理 signal/ptrace/stop，只有
  `TryEnterGuestRun` 成立才进 native；return 根据 execution status
  重入队、停车、fault、terminate 等。状态转换仍属于运行机制；
  选择政策不能擅自调用任意等待中的线程。
- [FiberTask.cs:229–278、2028–2060](../Fiberish.Core/Core/FiberTask.cs#L229)
  已有 `BeginGuestCpuAccounting/EndGuestCpuAccounting`，基于 Stopwatch
  elapsed，累计 guest-facing user CPU time；这并非 OS 的 thread CPU
  clock，也不涵盖每段 scheduler callback。SMP lane 有独立 elapsed。
  不重用/改变这些 ABI 可见计数的语义来实现新政策。
- [KernelScheduler.cs:991–1015、1103–1140、1347–1380](../Fiberish.Core/Core/KernelScheduler.cs#L991)
  定时请求映射到单调真实时间与 `TimeWheel` 的 ms tick，向上取整，
  不提前到期。空闲等最近 timer 或无限期等外部消息；发布工作与 waiter
  recheck 配合，避免丢 wake。native 用
  [HighResolutionWait.cs:97–132](../Fiberish.Core/Core/HighResolutionWait.cs#L97)
  （Windows 可用 waitable timer，fallback WaitOne 向上取整），不是
  周期性 spinning。`EnqueueWake` 合并 wake event，只有 waiter 才做
  native wait-handle Set；Browser 走 host IRQ。
  [TimeWheel.Advance](../Fiberish.Core/Core/TimeWheel.cs#L108) 逐 tick
  catch-up 并同步执行到期 callback；长时间暂停后可能有大量工作，
  不能以调小 guest quota 解决，也不能为追求延迟而跳掉合法 timer。
- [FutexManager.cs:165–189](../Fiberish.Core/Core/FutexManager.cs#L165)
  等待队列按 key、bitset 匹配，wake 移除匹配项并完成 wait；
  [WaitHandle.cs:192](../Fiberish.Core/Core/WaitHandle.cs#L192)、
  [FiberTaskAsyncScope.cs:254](../Fiberish.Core/Core/FiberTaskAsyncScope.cs#L254)、
  [EpollInode.cs:850](../Fiberish.Core/VFS/EpollInode.cs#L850)、
  signal path 均有交互 wake 入口。pipe/eventfd/epoll、Binder 和设备 I/O
  最终也需经过已有的 wait/continuation/ready 机制（例如
  [BinderDeviceInode.cs:164–180、633、796](../Fiberish.Core/VFS/BinderDeviceInode.cs#L164)
  的 readiness 等待与 AsyncWaitQueue）。保持 token、
  first-winner、timeout/signal、retirement 的语义，不能用策略补“假 wake”。
  `sched_yield` 本来显式调用 Engine.Yield
  （[SyscallHandlers.System.cs:396–401](../Fiberish.Core/Syscalls/SyscallHandlers.System.cs#L396)）。

### 2.3 Round 8 已修的正数 futex wake（必须保留）

[SyscallHandlers.Thread.cs:253–264](../Fiberish.Core/Syscalls/SyscallHandlers.Thread.cs#L253)
的 `WakeFutexForSyscall` 检查 **Futex.Wake 实际返回的 woken > 0**，不是
用户请求的 wake count，也不是 syscall 最终返回值 > 0：例如 REQUEUE/
CMP_REQUEUE 的返回值还包括移动数，纯 requeue 不触发；WAKE_OP 可唤醒两
个 key；UNLOCK_PI 即使 syscall 成功返回 0，内部真正 wake > 0 也触发。
这里描述的是实现现有计数；不赋予 waiter mutex 所有权。

[FiberTask.cs:1851–1859](../Fiberish.Core/Core/FiberTask.cs#L1851)
只在两种 architecture 的配置 vCPU 数均为 1 且 caller 是
`Process.RunningTask` 时设置 flag 并 CPU.Yield。正常完成 slice 后
（2137–2213）清 flag、将 unlocker 标 Ready、登记 `_deferredFutexWaker`
这一唯一暂存槽，**而非当场入 ready FIFO**。下一轮 timer/poll 及正常
ingress drain 后 `AdmitDeferredFutexWaker` 接纳；其间再次 Schedule 同一
task 只记 Ready，不产生提前 token；内核 stop/retirement 不被复活；
Run finally 也释放 defer。没有 waiter FIFO 跨类强制优先、没有改
futex word、没有给 waiter 特殊 ownership，亦没有逐次保证对应 waiter
在所有其他任务之前运行。若 callback 超过 drain 预算，或两者归不同优先
类，机会是不保证的。

[Round 8](android13-browser-stk-spd-input-anr.md#cooperative-scheduling-repair)
给出了真实 guest 两线程 RED/GREEN：waiter 等值 1，unlocker 存 0、实际
wake 一人，随后试图重新写 1；旧实现 waiter 首次读到 1，新实现读到 0。
WAIT/WAKE、WAIT_BITSET/WAKE_BITSET 各有一次正数和零 wake 控制；这些
是修复正确性证据，不是所有 mutex 的公平数学证明。报告还观察 SPD
RenderThread 反复成功完成等待但又等待，主线程很长条件等待被 ANR 后
信号中断；并没有证明两个游戏是同一个锁或线程依赖。修复后 STK 菜单/
SPD 生命周期游戏交互恢复，STK 实际 3D race 门槛仍因另外的图形问题
BLOCKED，物理显示时序未测量。不能以本研究代替该证据，也不能推断
其他 ANR 都可由换 scheduler 解决。

### 2.4 Browser vs native SMP：边界

- [Directory.Build.props:6–12](../Directory.Build.props#L6) 明确不在
  browser-wasm 启用 guest SMP。Browser 单 worker 的 guest 调度通过
  [BrowserExports.cs:32–45、380–411](../Podish.Browser/BrowserExports.cs#L32)
  配置 IRQ/input bridge，并由
  [ContainerRuntimeService.cs:716](../Podish.Core/ContainerRuntimeService.cs#L716)
  进入 scheduler.Run。触摸通过 SAB dispatch 到 touchscreen；
  [BrowserSchedulerHostBridge.cs](../Fiberish.Core/Core/BrowserSchedulerHostBridge.cs)
  runnable path 在段间 poll input/output/HTTP（尚无 HTTP waiter 时保留
  对应 IRQ）；每方向 packet budget 128，满批重发 IRQ。
  idle path arm/cancel timer，然后
  [interrupt-controller.mjs:83](../Podish.Browser/frontend/public/interrupt-controller.mjs#L83)
  的 Atomics.wait 等信号。JS/host worker/main thread 的通知不意味着当前
  Wasm guest 执行被硬抢占。输入、音频补充、frame submit 等都需要 worker
  中的实际工作机会；界面最终显示/音频输出还依赖宿主渲染、音频设备
  与其他线程，不能由 task scheduler 单方面保证。
- [Engine.cs:1008–1020、1047–1051](../Fiberish.Core/Core/Engine.cs#L1008)
  i386 调 Run(maxInsts)，AArch64 有 native RunSlice；CPU.Yield 是已有
  停止请求。没有可假定的 host 每 1 ms 中断 guest JIT、也不得从 callback
  重入 native Run。长编译、慢指令、同步 GPU/HTTP/文件等宿主工作都可能
  使 slice 超过 quota 对应的估计时间。
- [KernelScheduler.AArch64Smp.cs:98–205、285–319、544–576](../Fiberish.Core/Core/KernelScheduler.AArch64Smp.cs#L98)
  native 多 vCPU 由 owner 收集 cohort/准备工作，worker 在 round 内
  跑 250,000 指令的并行段，结果回 owner 计账、owner-only 服务和完成；
  还可在无 pending wake/近 timer、有宿主容量且满足条件时继续填充 lane，
  urgent ingress 可以请求 round stop。AArch64 目前从队首看架构；
  [I386Smp.cs:64–82、127–180](../Fiberish.Core/Core/KernelScheduler.I386Smp.cs#L64)
  和 [MixedSmp.cs:8–128](../Fiberish.Core/Core/KernelScheduler.MixedSmp.cs#L8)
  直接遍历这两条 FIFO，按 architecture/并行安全可行性收集 lane。
  不能简单把 FIFO 字段换成 PriorityQueue 就认为支持 SMP：
  architecture/affinity、owner service、set membership、准备后失效、
  round barrier、extra lane work 及真实 per-lane charging 都需要对接。
  不引入新线程或改变这些约束。

总结：现有实现胜在 FIFO 热路径简单、就绪/等待回路清晰、idle 不忙轮询、
有事件处理机会和真实 wake 修复；但公平性主要是**次数**，不是占用时间。
TTY strict priority + 可一直延期的 grace，在持续交互 ingress 下没有
普通任务最长等待保证；短 quota 本身不等于限份额。非 TTY 的 Android UI
依赖线程无特别快速通道。有 backlog、callback 大段执行、长 native 段和
时钟跳跃时都可能出现尾延迟。修 scheduler 排序和修执行段/入口饥饿是两件事。

## 3. 一手资料与策略取舍

已联网核对日期 2026-12-08：[kernel.org](https://www.kernel.org/) 页面
列出 2026-12-06 stable 7.3.8、mainline 7.4-rc6、LTS 6.18.67；
不是把 2007 年 CFS 教程当成当前 Linux 行为。以下以可复查的公开版本和
原始资料为基础，不需要在仓库引入外部实现。

1. Linux [CFS design](https://docs.kernel.org/scheduler/sched-design-CFS.html)
   （2.6.23 起的历史设计）：按加权运行量推进虚拟时间，取最小项，
   用 monotonic min_vruntime 放置新任务。适合抽取概念，不需要照抄
   红黑树、group scheduling、负载均衡或 Linux host clock。
2. Linux [EEVDF documentation](https://docs.kernel.org/scheduler/sched-eevdf.html)：
   6.6（[官方 release](https://www.kernel.org/releases.html)，2023-10-29）
   开始迁移；当前 stable 系列 7.3 的
   [固定 v7.3 fair.c](https://raw.githubusercontent.com/torvalds/linux/v7.3/kernel/sched/fair.c)
   已核对 `pick_eevdf`、`sched_delayed`、`wakeup_preempt_fair`。
   其核心是先判断欠服务量（lag）是否允许调度，再选虚拟 deadline 最早者；
   短 request 可改善 latency 而不必提高长期 weight。睡眠 lag 的衰减/
   delayed dequeue 防止短睡眠直接抹掉欠账。Linux 的 preempt、slice
   protection、placement 细节是机制依赖，不直接适用于 Wasm。
   Virtual deadline 是公平服务顺序，不是音频/画面的 wall deadline。
3. Waldspurger & Weihl, [Stride Scheduling, MIT/LCS/TM-528, 1995](https://waldspurger.org/carl/papers/stride-mit-tm528.pdf)，
   尤其 §§2–3：选择最小 pass、按份额的倒数推进，讨论动态参与者和不同
   quantum。确定性加权公平是这里很实用的模型；将 pass 的增量从固定
   stride 改为实际运行量/weight，即本建议核心。不是随机 lottery。
4. Arpaci-Dusseau & Arpaci-Dusseau, [OSTEP MLFQ, v1.10](https://pages.cs.wisc.edu/~remzi/OSFEP/cpu-sched-mlfq.pdf)：
   用运行行为反馈优先级，同时需累计 allotment、防止反复睡眠刷新额度、
   周期恢复低优任务机会。对于未知 guest 指令成本，靠此分类会引入
   正常 I/O/JIT 工作被误判及多个参数的问题。
5. Shreedhar & Varghese, [Efficient Fair Queuing Using Deficit Round Robin,
   SIGCOMM 1995](https://doi.org/10.1145/217382.217453)，
   [IEEE/ACM ToN 1996 原文](https://web.stanford.edu/class/ee384x/EE384X/papers/DRR.pdf)：
   网络中用 deficit 跨轮累积补偿不同大小的包，摊销 O(1)，basic DRR
   不自带 latency bound。类比 CPU variable-cost dispatch 要注意 cost
   通常在执行后才知道，且空队列信用必须限制；亦可适配但不比当前推荐
   明显简单。
6. Roberson, [ULE: A Modern Scheduler for FreeBSD, BSDCon 2003](https://www.usenix.org/conference/bsdcon-2003/ule-modern-scheduler-freebsd)：
   按 CPU 队列、交互估计和拓扑/负载考虑，是 native 多核心方向的依据；
   此处引用原始设计论文而非宣称 2003 参数仍是当前 FreeBSD 默认值。
   单 worker 无需 affinity-aware balancing。真正 deadline scheduling
   如 [Linux SCHED_DEADLINE](https://docs.kernel.org/scheduler/sched-deadline.html)
   则需 admission 与 runtime/period 模型；本 guest 没有可靠 WCET/
   时间抢占保证，不适合给 app 声称硬实时。

| policy（相同安全执行段下比较） | 实现/选取开销 | 交互、尾延迟与饥饿 | 吞吐/fairness | 时钟/host thread 依赖 | SMP 扩展 |
|---|---|---|---|---|---|
| 现状双 FIFO strict foreground | O(1) 通常；token repair O(N) | 前台 TTY 快，Android 不确定；普通可饿死 | 同类按次数，长慢指令占比高；局部 cache 友好 | 不需硬抢占，grace 依赖 wheel | 已实现 cohort，但优先偏差延续 |
| 单 RR（fallback） | O(1)，索引可 O(1) 删除 | 有限 runnable、段长和 ingress 下可估计最长等一圈；大量线程会排队 | 同等时间段接近等权；早 yield 的任务用量小，quota 偏差仍在 | 时间目标可选，固定 quota 可完全无新计时 | 容易适配 cohort |
| 加权 RR / DRR 类 | 队列+deficit，通常摊销 O(1) | 取决于每轮服务/deficit 上限；连续给大权重 burst 增长尾延迟 | 能按实际 cost 纠偏；要处理欠账/跨轮 | 不需 host 线程，需段后 cost | 中等：round/多 lane deficit |
| **最小 vruntime / 动态 stride（主推荐）** | O(log N) indexed heap，段边界 2 次时间读，可只读现成计数/注入时钟 | 间歇任务不需先分类，wake 回到 frontier，长期 hungry task 能进展；无实时承诺 | 按实际占用代理分 share；工作守恒；短段可能降低 JIT 局部性 | 无 tick preemption；需粗略单调 elapsed proxy，低精度可降级 | 中等：owner 挑选、lane 独立 charge |
| EEVDF | augmented tree O(log N)，lag、eligibility、deadline、request 状态 | 短 request 更有机会、较精细迟延目标；仍受不可抢占上限 | 比最小 vruntime 更灵活的 latency/share 解耦 | 不要求照搬 host timer，但缺少安全 preempt 会打折 | 较高：sleep lag、eligible set、迁移/round |
| MLFQ / ULE-like feedback | 多队列和动态分类/allotment/boost | 轻负载交互优，需防长等与错误分类 | 可能优待频繁阻塞者；权重不直接可预测 | 需行为历史，精度不高也可做 | 较高：多个 queue/class 与 topology |

选择 stride/vruntime 的原因是它只增加一个连续可解释的资源账本、
一个稳定下限和有序队列；在 syscall-heavy 和 compute-heavy 混合时，
短实际运行 **不被当成用满一个公平份额**。当前主要痛点更接近“在哪个安全
边界能给依赖线程机会”，而非需要高级 deadline/priority 表达能力。

## 4. 建议设计（只给方案）

### 4.1 三种时间量不得混淆

| 时间量 | 含义 |
|---|---|
| wall monotonic (Stopwatch/host event timestamp) | timer/timeout、用户等待、frame/audio deadline、观测；保持现有 wheel |
| service charge | 该次 dispatch 占用 owner 的 elapsed proxy，优先含 guest execution + task-specific prepare/complete/synchronous work；不含独立 idle/等待、其他 task callback 或 owner barrier |
| virtual service | service charge * referenceWeight / taskWeight，单位归一化为 ns，**只供挑选** |

Browser 单 worker 没有跨平台廉价 thread CPU clock，先使用 Stopwatch
边界差。即使暂停/GC/宿主 deschedule，也会延长 wall elapsed，但不全是
guest 的真实 CPU 消耗。公平目标是近似 owner service，不是退休指令数、
也不是所有 worker / GPU 实际耗电。同步宿主 I/O 若占着 owner 就计入
占用，另行统计；真正异步等待不计。任务上下文的 ingress callback 单独
量测，第一阶段不再双重记账到 runnable。如果某类 callback 成本显著，
在后续版本按可归属 context 统一计一次，并更新队列 key；否则总份额只
声明涵盖 dispatch，不对整个进程资源收费。

冻结/后台 tab/host suspension：标记异常长 gap（初值如 >100 ms，结合
宿主 lifecycle 信号；阈值仅用于调查而非判定 CPU）；wall latency 仍
报告该 gap，guest timer 仍 catch up。能够确认暂停的部分不计 policy service，
无法区分的长段按实测占用计入，记录异常，避免用简单 max cap 免费抹掉
确实运行很久的任务。跨 session/已知暂停恢复要重置预测器样本，虚拟时间
不随 idle 墙钟增长；不用 guest-facing CPU 计时倒推这一量。
低分辨率/0 delta 时，使用正的最小 charge，避免无限 0-cost turn；
若计时粗到不能稳定区分短段或附加开销过大，选 RR fallback。无需新增
高分辨率 host timer、busy-wait、每条 guest 指令读钟或宿主 thread priority。

### 4.2 一个账本、一条有序队列

每 task 保存：

- `v` (64-bit fixed-point virtual ns)，初始由 `floorV` 给定；
  `weight`（默认 1024、验证阶段内部有限正数，如 512/1024/2048/4096）。
- `heapIndex`（-1 表示无 token）或等价索引、单调 admission sequence；
  `readySince`（首次 Ready 时间，重复 wake 不重写），`everAdmitted`；
  原 Status/ExecutionMode/wait generation 不动。
- 可选测量状态（上次 quota、elapsed）；先只做 per-architecture/engine-mode
  的共享 sizing estimate，不需要按线程历史分类。

owner 保存 `floorV`、indexed min-heap（key = v, seq）、active dispatch
指针以及一个 deferred-waker 槽。indexed heap 允许 O(log N) 删除/更新；
无每轮全表扫描或大量陈旧 heap token；dispatch 时二次检查 Status/
retirement，若旧实体已经失效则删除后继续；恢复/复用 token 要保持唯一。
如果未来使用 lazy heap，须有 generation 检查和有限 compaction，绝不能
让旧 entry 删除新预约。现有修复/sanity scan 保留为诊断兜底，
不当热路径。队列和账本只由 owner 修改，外线程仍只发 ingress。
整数除法使用溢出安全的中间类型/余数或 fixed-point；长期运行以
`floorV` 为基准重标定活跃和睡眠 task 的历史（或用安全差值比较；
不能饱和到所有 key 相同）。重标定、动态 weight change 必须有单测。

**睡眠策略**：新 task `v=floorV`；真正 sleeping→ready 时
`v=max(oldV,floorV)`；连续 runnable requeue 不重置。无 additive
sleep credit、无“睡了多久就补多久”、无 TTY grace 或按短 sleep 减账。
睡眠者丢弃落后的历史但保留超前的欠账；长睡后 frontier 自然追上它。
这是一种保守 placement，可能不如 EEVDF 的 lag 保存，短期 I/O 份额
不会承诺精确 GPS，应由实验判断。floor 只按实际进展单调推进，不因
无 runnable 的时间经过而跳增。

不需要一开始做 priority/nice/latency nice；现有
[SyscallHandlers.System.cs:860–877](../Fiberish.Core/Syscalls/SyscallHandlers.System.cs#L860)
nice/getpriority/setpriority 是 stub，不能假定 Android 设置线程 priority
已经生效。weight 接口只用于内部试验；若以后要对接 guest nice、group
fairness、RT priority，需独立设计/验证 syscall 语义、继承及权限。
长期份额与响应请求是两件事：不要因为 audio 需要短延迟就永久赋予大
weight；默认不需要 latency nice 或每 wake 加权。若对等权真实数据证明
vruntime+小段不能兼顾 latency，则下一期才考虑小 request/eligible
deadline 而不是再建立 strict priority。

### 4.3 运行段：先小 quota，再有节制地自适应

只靠 vruntime 排序不能缩短正在执行的段。建议目标
`qMs = clamp(8 / max(1, readyCountIncludingCurrent), 0.5, 2.0)`
（目标等权轮约 8 ms，最小 0.5 ms 防切换过密；无论是否只有一个 task，
Browser 保持 2 ms 上限目标以服务外部事件）。参数见 §6；可先直接固定
2 ms 做 A/B，隔离自适应收益。注意目标是 guest 占用的软边界而非 deadline。

机制 v1 不新增 JIT 抢占点：`CPU.RunSlice(quota)` 仍唯一执行入口，
每次返回 owner。按架构+执行模式用连续 quota-exhausted 样本更新
指令/elapsed 估计；早 yield/block/fault 不把“请求 quota”当实际退休量。
有可靠退休计数才用实际值；无则只用确实 budget exhausted 的样本（仍可能
有 block overshoot），冷 JIT/host outlier 不拿来快速增加 quota。
qMs 换算成 quota 并 clamp；每次增长不超过 25%，慢样本允许立即减半；
可采用 EWMA 1/8 加保守速率/近段 p95 超目标回退。近到期 timer 可把下次
目标缩到合法最小段（不 spin，不执行将来 timer）。timer tick 仍独立。

初始 quota Browser 250k 两架构，扫 50k–1M；最小 10k，Browser AArch64
和 i386 首阶段上限均 1M，不能因核数少而跳回 10M。
native 单 vCPU 独立调参，可先用 250k–1M 起点、保留 legacy flag 对照。
这些不是所有机器在 0.5–2 ms 内必定完成的承诺。如果慢设备在 10k
也频繁超过目标，或者 JIT compile/同步 host service 有长尾，先测
native 返回点再单独考虑安全的更细工作边界；不让另一个 host thread
假装能任意强制打断 Wasm。过小 quota 会使 native ingress、MMU/code
cache sync、managed transition 开销上升。

### 4.4 owner 伪代码

现有 FiberTask 内部可同步请求 Schedule，也可由 callback 使其他 task Ready，
因此把 current dispatch 的 requeue 视为 transaction：暂存 admission，
先 charge 再上 heap。以下是语义伪代码，不是可直接替换的方法。

```text
admit(task, cause):                       # owner only
    if invalid_or_retiring(task): return
    if task == deferredWaker:
        note_ready_using_existing_state_machine(task); return
    if task == current:                  # RunSlice 尚未结账
        request_ready_at_boundary(task); return
    if valid_token(task):
        restore_ready_if_real_resume(task); signalWake(); return
    if !everAdmitted: task.v = floorV
    else if cause == freshWake: task.v = max(task.v, floorV)
    # 只有第一次真实 Ready 设 readySince；状态机确认后登记
    markReadyUsingExistingStateMachine(task)
    insertUnique(task, (task.v, nextSequence()))
    signalWake()                         # 原 idle 发布/check 合约

dispatch(task):
    consumeToken(task); validate runnable; set Running; set current
    t0 = serviceClock()
    RunSlice(quota(target, arch))        # 原 prepare/native/complete
    c = max(minCharge, occupiedProxySince(t0))
    task.v += c * refWeight / task.weight
    current = null
    # 更新 frontier 用结账后本轮 task 与其余合法 Ready 的最小 v
    floorV = max(floorV, min(task.v, minReadyV_or_infinity()))
    if task became Ready:
        if positiveFutexYield: deferredWaker = task
        else admit(task, requeue)
    else: removeTokenIfPresent(task)      # Waiting/Stopped/Exited
    # 若 RunSlice 期间有别的真实 wake，仍按既有 owner 顺序有效 admission；
    # 此时它们的 floor 是已完成的 service frontier，不含未结账的 future。
    updateQuotaEstimateIfValidSample()
    checkExistingProcessCpuAccounting()

loop:
    advanceTimersToNow()                # 不跳过既有合法到期 timers
    pollBrowserIrqIfConfigured()
    drainUrgentAndNormalBounded()        # §4.5，不改 callback 内容/相对 FIFO
    waker = releaseDeferredSlotIfStillReady()
    if waker: admit(waker, requeue)
    if hasValidReady():
        candidate = minKey()
        if candidate == waker && existsAnotherReady():
            candidate = minimumOtherReady()   # 仅本次 pick 排除刚让出的 waker
        dispatch(candidate)              # skip rule 在该次有效 dispatch 后消失
    else if pendingEventsOrTimersDue(): continue
    else: existingIdleWaitUntilNextTimerOrExternalWake()
finally:
    admitAnyDeferredReadyWaker()          # 不复活退役/停止对象
```

这里 `minReadyV` 必须不包含 stale/non-ready 实体，且不因 temporary
dequeue 抬升 floor。最后一个执行者 block/exit 时仍以其结账值推进
floor；idle 不推进；如果所有 task 在准备阶段失效，丢 stale 后重新 pick，
不能空等而漏 work。若在 RunSlice 内其它 task 变 ready，按当时 floor
admit 并纳入结束时最小值；current 同步 requeue 只在结账后正常入队。
`readySince` 在本次运行/阻塞结束下一次 Ready 时重新开始，而不是在 heap
swap/重复 Schedule/修复 token 时刷新。故 stop/block/exit 应删除 token，
等待 winner 再真正 admit；retirement generation、async cancellation、
ptrace、信号、syscall result 仍由原机制决定。

**futex 特例为何还需要？** 延后 admission 保证 FIFO 中同类 waiter
先排，换成按 v 排序就不再保证旧行为；当 waiter 历史超前而 waker
欠服务时，堆可能再次立即选 waker。因此保留一次性的 *waker skip*：
只当正数真实 wake 的当前 unlocker 在下一轮 defer admission 后正好是
最优候选，且另有有效 Ready task，才给最佳非 waker 一次 dispatch。
实现可 pop/暂存 waker 再还原相同 key/seq，或者在 indexed heap 取
第二最小项（检查有效状态）；waker 不被惩罚 v、不持久提升其他 task；
两线程、有 waiter 已 Ready 的场景满足 Round 8 机会。若预算未及
waiter completion 或另一无关任务先执行，仍无锁交接保证。无其它 ready、
纯 requeue/零 wake、SMP 均不做这一特例；不扩大 wake 定义，不为每个
IPC 自行发出 yield。优先跑 existing 四例和多次真实锁 ping-pong，
保留“机会而非 ownership”的合同。若数据证明切换过多，先分析
positive wake 到 waiter ready/first instruction 的时间；本阶段不建议
关闭 yield 或以 quota 耗尽代替它。

另需保留显式 `sched_yield` 的让出意图：单 FIFO 自然入尾，在最小 v
策略中若调用者仍是最小项，允许使用同一类一次性 pick 排除（但不需要
futex defer ingress 槽）。区分显式 yield 与普通 quota/CachePressure/
async exit；不将每个 native Yield 都视为一次优先调度请求。该规则
不清除 v、不重复生效、sole runnable 不等待，和 futex skip 共用最多一次
排除而不叠加。先在 mock clock 验证 explicit yield 与公平性，再决定是否
启用这一兼容细节。

### 4.5 入口、idle 与 deadline 是独立机制

第一阶段用单 owner 有限批：urgent/ordinary 各最多 64，与已在 SMP
使用的 budget 对齐，且只在 owner safe boundary 上处理。空闲但有 backlog
也逐批处理、每批重看是否有 runnable / timer；两类队列都得到机会，
继续遵循现有 urgent signal/SyncContext/retirement 语义，不因某一类
callback 长期 refill 丢弃普通项。可进一步在每 8 个 callback 检查
elapsed 目标（两条通道各软 0.5 ms，至少服务 1 项非空通道），保留
先 urgent 再 ordinary 的顺序。单个 callback 无法被此预算强行终止。
本阶段保留 Browser 128 packet/retry、timer wheel 语义；如果 timer
catch-up 或单 callback 本身过长，测量并独立设计事件分批，不在 policy
中提前 timer 或吞 timer。SAB IRQ 与实际输入发布时间需分别记录；
render/audio deadline 不适合直接做 runnable 优先类别。

只有任务和待处理事件都空、没有已到期 timer 时睡到下一 timer 或 IRQ。
不靠轮询 wake/read clock 来维持公平；保证原 `EnqueueWake`/
`HasPendingWakeWork`/waiter recheck，新的 defer 也算 pending。
音频 refill、frame computation 与 input handler 的实际周期/服务需求取决于
设备缓冲、刷新率和工作量。以它们的完成 deadline miss 衡量效果；
过载时只能有取舍，不能承诺 60 FPS 或不 underrun。

### 4.6 公平性边界（推导，不是实测）

- 固定持续 runnable 的集合，权重有限且为正，service delta 可测、
  每次正增长。最小 v 的任务运行后 v 上升；若没有额外干扰，各 task
  的归一化 service 差异大致被最大单次虚拟增量夹住
  （从相同初始 v 开始，严格最小选择时最多一最大增量）。
  服务长期趋向 `weight_i / sum(weight)`；不是每个 task 得到相同
  guest 工作吞吐。每次 handoff/显式 yield 的 skip 最多给另一 task 多一个 dispatch，
  引入有限额外误差（可形成持续工作负载相关偏差，必须单测 weighted share）。
- 若 i 一直 Ready，v_i 不变，固定其它 N-1 task 要在它之前运行，
  每个普通 j 最多推进至刚越过 v_i；设单次 service 上界 Cmax，
  则它们占用量的上界可用
  `sum_j(max(0, v_i-v_j) * w_j/refWeight + Cmax)`，
  加上至多一次针对 i 的 handoff/显式 yield skip 段、当前剩余段、有限 event/
  timer 与 dispatch 开销。估算以**正确计账、已就绪固定集合、Cmax
  存在**为前提；0-读数用正 charge，若要单独约束 dispatch 次数还需
  最小 charge。重复 sleep 不回退 v，不能无限重获免费时间。
- 新任务持续创建/退出、无限 backlog、超过预期的 host/JIT 时间或暂停
  均破坏上述墙钟上界；每线程公平也可能偏向多线程进程，group fairness
  不在 v1。避免笼统宣称“绝不饿死”。大量 runnable 时 FIFO/vruntime
  都受总需求限制：32 个各 0.5 ms 段已经约 16 ms 一轮（未含开销）。
- RR fallback 在固定 N、每段最多 Cmax 时，普通 Ready 的等一圈上界
  约为 (N-1)*Cmax + 当前剩余/入口开销；无 strict priority。
  如果 host cost 不同、早结束和 quota 误差，RR 的次数公平不能保证
  service share。

简单可复算的反例（非测量）：同样请求 1M 指令，A 每次占 1 ms，B
每次占 8 ms。原 RR 每轮 9 ms，A/B owner time 11.1%/88.9%。
等权 min-v 若重复该执行段，长期约每 8 个 A 段才一个 B 段（各约
8 ms）；仍会被 B 的 8 ms 不可抢占阻挡。若 A/B 都能用 1 ms 时间段，
单 FIFO 已接近公平且延迟较低；所以必须分别测试 quota 与排序收益，
不能把所有改善算给新 policy。

## 5. 低开销、可复现的比较方案

本次未执行 benchmark/guest/simulation。以下是后续阶段的实验协议及可直接
手算的例子，不是杜撰的 p95/FPS。先做事件驱动 toy 或 MockEngine/真实
短 ELF 微基准，只有通过后才另行申请 Browser 全系统槽。本研究不占用
当前 Android/Chrome 运行槽。

### 5.1 A/B 与离线模型

同一固定事件/CPU 工作 trace，至少四臂：

- **A0**：基线 43beb6ff，两个 ready queue、实际 quota、原 ingress
  budget、futex positive wake/defer。
- **A1**：同样 ready policy、同样正 wake，但用 §4.3 短段及 §4.5
  有界事件服务（也可把这两项拆为两臂）。隔离机制贡献。
- **B**：单 FIFO RR fallback + A1 机制；无 strict foreground。
- **C**：最小 vruntime + 同 A1 机制 + 一次 waker skip；关闭外部 weight，
  再单独用 weight 实验。不删除 Round 8 wake yield 作为 A/B 变量；
  其零/正数保证属于 correctness gate。

离线模型用离散事件、整数 us **假设的占用成本**，不需要 sleep 或循环模拟
每条指令，也不启动 guest。固定 seed 1–5 与事件相位（例如 0、1、3、
7 ms），排序 tie 用 TID/序列，保存 trace SHA256 和结果。实现时可用
下列 runner 骨架：

```text
events = sorted((releaseUs, jobId, kind, serviceUnits, deadlineUs), ...)
while unfinishedJobs or events or ready:
    admit every release <= simulatedNow; run bounded ingress cost
    if ready empty: simulatedNow = nextExternalRelease; continue
    t = pick(policy)
    work = min(remainingBurstWork, quotaWorkFor(t, policy))
    dt = work * traceCostPerUnit(t, burstIndex) + dispatchCostUs
    record start/readiness; simulatedNow += dt
    # 在 dt 中新到达的事件不能抢占本段；保留原 releaseUs
    record actual charged cost; handle finish/block/requeue; policy charge
    # IPC consumer release 由 producer 完成时产生，timeout/signal 独立事件
report quantiles, per-job completion time, shares, dispatches, idle windows
```

cost table 对每臂一致，可替换为后续真实 microtrace 的 cost。无每条指令
计时；例如模型设普通 request 100 work units、每单位分别 10/80 us
对应上述 1/8 ms 服务，callback 5 us、dispatch overhead 扫
1/10/50 us。短段模型按目标 service 和相同 cost 表换算工作 quota，
加入每 100 段一次 10/30 ms 不可分割工作验证尾部限制。toy 输出注明
“假设时间/模型”，绝不能当 Browser 实际毫秒。实际版本的异步 slice
提前结束、分段 JIT/block cache 影响只有真正微基准能观察。

### 5.2 固定工作量/请求的测试矩阵

| 场景 | 输入与控制（建议起点） | 重点 |
|---|---|---|
| 单 CPU worker / 2/8/32/64 workers | 每线程相同固定 loop body x 100,000，异质 cost 1:8 再扫 1:2/1:16；热/冷分别测 | makespan、work/s、dispatch/有效切换数、host overhead、最大 ready wait |
| UI I/O + CPU saturation | 4/16 CPU workers；每 20 ms 一个 200–500 us 假定 UI job，共 200 次；再以 seeded burst 5–10 请求；非 TTY 与 TTY 分开、所有工作最终完成 | source→ingress→ready→first guest→finish p50/p95/p99、最大等待、CPU 进度 |
| 依赖链 | 3 个线程 input→service→render；每级固定 100–500 us；真实 futex waiter/unlocker 用 Round 8 的既有 ELF（正/空 wake、bitset）及固定 ping-pong 次数 | wake completion 是否真使 waiter Ready、交接延迟、锁竞争和回退 |
| ingress flood + timer | 300/1000 callbacks，urgent/ordinary 各一组，callback 成本小/长混合，加入 timer、input/HTTP/output 128+ 包 | 两类事件与 runnable 进度、timer tardiness、lost wake、refill |
| 长期 share | 4 个持续 backlog tasks，权重 1:1:1:1、1:2:4:1；固定前缀的总服务预算/测量窗口，之后每任务各完成固定总 work；另测试真实 block/rejoin、退出与启动 | normalized share error、service lag、sleep debt、公平过渡；RR 为等权对照而非假称支持权重 |
| audio + frame | 模型 10 ms 周期 audio 要 0.5 ms，16.667 ms/frame 要 1.5 ms；各固定 200 个周期，再增加 CPU 满载和依赖链 | 各自 deadline miss/最大迟到、队列 backlog、高负载吞吐；真实音频按 buffer/设备周期，不假定 10 ms 普适 |
| idle/暂停 | 无 runnable 无限等 IRQ；50/100/1000ms 稀疏 event/timer；注入 gap 100ms/5s，suspend/恢复或 fake clock | 无空转、wakeSet/idle transitions、定时不提前、恢复后 catch-up、无凭空 sleep credit |

固定 work 的含义是固定实际完成任务数、payload/guest loop iterations，
而不是固定每组 dispatch 个数；观察期间未完成的事件也计为 deadline
miss/censored，禁止只对成功完成的请求算尾延迟。长期 share 以持续
backlogged 的共同窗口计算，再 drain 到相同总工作量测吞吐，不把提前
做完造成的自然 idle 算“不公平”。轻载/饱和/超载分别报告。

### 5.3 实际测量（不需要完整 Android）

使用可注入 mock clock、MockEngine（已有 KernelSchedulerTests）先测
state machine、队列、quota 选择；测时间用真正 clock 另做 small guest
ELF 的固定循环、pipe/eventfd、futex ping-pong。利用现有
[Podish.Benchmarks/SchedulerBenchmarks.cs](../Podish.Benchmarks/SchedulerBenchmarks.cs)
的 scheduler.wakeup.no-waiter、wakeup.latency、precise-sleep 项作为
idle/wake 原语的对照，不把这些 microbenchmark 错当 run-queue 公平性
测试。按机器、架构 i386/AArch64、native/interpreter/JIT 和 Browser
Wasm 分别记录；先 native 小测，Browser 小 harness 另约空闲槽。
使用固定构建、guest work digest、CPU/浏览器版本、JIT/cache 状态，
相同设备前台/电源状态；warmup 1 次（cold 边另报）、每臂最少 5 次
交错 A0/A1/B/C、随机化顺序；小规模单进程每轮约数秒，资源超预算则
缩小 requests 但报告样本数，不跑整套系统。不得把模拟指令计数直接
贴“ms”单位，也不使用人工 busy wait 模仿 CPU cost。

记录低成本 timestamp/counter 到预分配 ring/histogram，避免每 slice
日志/分配；先测空 instrumentation overhead 并对所有臂开启相同观测。
时钟精度不足时报告 quantization，不伪造微秒。已有
[KernelScheduler.BootProfile.cs:25–66](../Fiberish.Core/Core/KernelScheduler.BootProfile.cs#L25)
提供 slice ticks、ready wait 累计/最大值，可作为 hook 位置参考，
但诊断 build 汇总非完整百分位，不能据此给 p99。
建议采集：

- 请求 ID 对应外部发布、owner 取 IRQ/callback、真正 Ready、
  首次 guest 指令段开始、请求完成/实际设备提交时间；对各差值分别
  求 p50/p95/p99 (nearest rank ceil(p*n))、最大值与分母、timeout/
  censored 数。跨 SAB/host/guest 时钟需同步或单域测 delta，不混用 epoch。
  首次 task dispatch 可能只是 async continuation，不能当成首次 guest。
- 每任务每次 Ready 至 dispatch（含未被调度的时间尾段），报告最大连续
  ready wait、host pause 单列，CPU-bound 和 latency job 分层。
  每 task 实际 service charge 和 wall，占用份额对 active-runnable 权重
  归一化（固定 backlog 目标 w_i/sum w），最大绝对比例误差、归一化
  Jain fairness `(sum x)^2/(n*sum x^2)`，其中 `x_i=service_i/w_i`。
  动态 runnable 下记录窗口而非以全程总权重作分母。
- 固定工作量 makespan/有效 jobs/s 或 loop iterations/s；总 dispatch、
  task identity change（同 task 重入 vs 切换）、native enter、syscall
  completion、cold compile、fault、quota 越界、ingress/timer cost、
  heap 操作和分配/GC。额外抽样 native thread CPU time（如果 OS 支持），
  Browser 可用 host profiling 区分执行与 suspension；报告测得的 wall
  service 是代理，而不是线程实际 CPU cycle。
- idle wall fraction、无 work 时 scheduler turn/clock read、
  WakeSetCount/空 wake/arm-cancel 及 host CPU time 作为空转耗电代理；
  不由这些代理直接声称设备电池续航。frame ready/submit/present、
  audio refill/underrun 分开，miss ratio、迟到 p99/max、实际物理刷新
  另需设备证据；合成 deadline 不是 Q03 FPS。

## 6. 参数与后续决策闸门

| 参数 | 初始值（试验，不是承诺） | sweep/拒绝条件 |
|---|---|---|
| wall 段目标 | 2 ms；轮目标 8 ms；最小 0.5 ms | 固定 0.5/1/2/4 ms，adaptive vs fixed；测单段 p99/max 及 cache throughput |
| 初始 Browser quota | 250k；min 10k，max 1M | 50k/250k/1M fixed；分架构独立调；若 min 仍慢先定位长 native/host 工作 |
| policy weight | 默认全部 1024；实验 512–4096 | 权重比 1:2:4；不映射 guest nice；发现 TID 数导致进程份额问题再议 group |
| min service charge | 1 us 或实际 clock quantum 两者较大 | 观测 zero-delta/公平偏差；粗时钟回退 FIFO |
| sleep credit | 0；保留 oldV 正债 | 先不调；若 wake p99 不达标从真实短 request/机制分析 |
| 正数 futex defer | 保留；新排序最多跳过 waker 1 次 | 两线程正/空 wake 必须过；无其他 runnable 不延迟 |
| ingress budget | urgent 64 / normal 64；可选每通道软 0.5 ms 小批计时 | 16/64/128；IRQ 128 packets 不动；callback 超时独立记录 |
| idle | 原 deadline wait / IRQ | 空闲不得增加周期性 wake；host 暂停未确认耗时不盲扣 |

建议**先保 correctness，再比较性能**。已有测试位置：

- [KernelSchedulerTests.cs](../Fiberish.Tests/Core/KernelSchedulerTests.cs)
  PingPong、ingress flood、foreground enqueue、grace capping 两架构；
  交互顺序是旧 policy contract 的用例，opt-in 下需并列新期望而非删测试。
  SMP-only urgent refill 测试应扩展到非 SMP。
- [Elf64LoaderTests.cs:990](../Fiberish.Tests/Loader/Elf64LoaderTests.cs#L990)
  `CooperativeFutexWakeYieldsForActualWaiterOnly` 四种组合。
- [FiberTaskAsyncSyscallTests.cs](../Fiberish.Tests/Core/FiberTaskAsyncSyscallTests.cs)
  token reuse/drift repair、fresh queue、单次 completion、first wait reason、
  stale timer、retirement；[AsyncWaitQueueTests.cs](../Fiberish.Tests/Core/AsyncWaitQueueTests.cs)
  wait race；WaitSyscallTests、CpuAccountingTests、CpuItimerTests、TimeWheelTests、
  SleepTests、Vfork/ptrace/signal/retirement 确保无 guest 语义回归。
- [BrowserSchedulerIrqTests.cs](../Fiberish.Tests/Core/BrowserSchedulerIrqTests.cs)
  runnable 处理 bounded input/output；[KernelSchedulerDisposeTests.cs](../Fiberish.Tests/Core/KernelSchedulerDisposeTests.cs)
  idle wake 竞态、cancelled timer、native wait handles；SMP 的
  I386SmpTests、MixedArchitectureSmpTests、KernelSchedulerUrgentIngressTests
  必须保持旧路径原样通过。

迁移次序：

1. **观测-only**：先做无 policy 行为变更的 microtrace/统计和 fake clock
   可测性，获得长段/ingress/ready 分解；修新队列前就锁定 invariant
   与 Round 8 red/green 期望。本报告不实现。
2. **单 vCPU 机制 opt-in**：有界 urgent/ordinary drain、短固定及自适应
   quota，用 A0/A1 对比。核对原 time wheel、IRQ、真实 positive wake
   的全部 correctness； 不改 JIT 内部执行/设备逻辑。
3. **policy opt-in**：将 ready selector/token 容器抽为 owner-only
   frontier/queue（legacy selector 仍用于多 vCPU）；接入结账和单次
   waker skip。加 fake clock 用例：equal/weighted long run、不同 cost、
   sleeper 不积 credit、同一 token 重复 wake/old generation、退出、
   current 延迟 requeue、显式 sched_yield、空队列/stop、floor 单调/溢出。B/C 同机制比较，
   差值才是选择政策贡献。无额外 daemon 线程、host priority 或 tick。
4. **验收选择**：目标不是最佳 toy 分数。建议初始 go/no-go：所有正确性
   通过；代表性有竞争场景相对 A0 的 input/ready p95/p99 和 max ready
   wait 有明确改善（可先以 p99 降 ≥25% 为探索目标），timer/IRQ
   不倒退、audio/frame miss 不恶化、有效吞吐相对 A0 损失 ≤5%
   （可在 10% 内单独讨论尾延迟取舍）；持续 backlog equal/weighted
   share 在 ≥数百段窗口内误差 ≤5 个百分点，无明显 sleep/reset
   偏差，idle 不增加 wake/poll。相对 B，C 应当在异质占用/weights
   有明显 share 或尾延迟改善且不明显更慢；否则选 B。
   指标阈值是讨论起点，报告各架构区间/重复差异，不能把模型通过当作
   Android PASS。最后经过独立排期的真实 input/audio/frame regression
   和 Round 8 核心用例，才能考虑默认启用 Browser。
5. **native SMP 后续**：初期条件为两种 vCPU count 均为 1。后续将
   selectors 暴露为 pop/peek/eligible cohort extraction，owner 对每
   lane 选各自最小 eligible v，预留 token、在 round 完成按现有
   `GuestSlice.ElapsedTicks`（独立执行段代理）加 owner-specific
   service，不能把整轮 wall barrier 时间重复算到每个 task。
   floor 取当前所有 in-flight/ready 的保守最小进度；extra work 计账，
   比较 worker 容量、idle lanes、跨 ISA eligibility/同地址空间的既有
   可行性和 round stop。不能让 v 小但不适合当前 cohort 的 task 阻塞
   其它 lane，亦不能长期跳过它。先单 owner 共享结构，实测 contention
   和 locality 后才考虑 per-CPU queues 与负载均衡；保留 legacy
   rollback。需要新的并行公平性证明与测试，不声称本报告的单 CPU
   界限自然推广。

尚待测量：真实各 host/ISA 的段长分布（包含冷 JIT、cache miss、同步
syscall），Android 非 TTY 依赖链的 wake→ready→guest 比例，callback
与 timer catch-up 的占用，heap/计时 overhead、quota 对 native/JIT
吞吐的影响，host 停顿可识别性、render/audio buffer/deadline 和 SMP
cohort 可调度数量。数据能决定是否真的需要 latency hint 或 EEVDF；
现在没有证据证明必须上复杂 scheduler。
