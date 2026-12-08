# A1：多预设软时间预算与钳位反馈实验

**仅设计，未实现/未测量。** 2026-12-08。本阶段补充
[调度策略研究 §4.3](scheduler-policy-research.md#43-运行段先小-quota再有节制地自适应)；
基于 [Native A0 实测](scheduler-baseline-measurements.md)。
[Browser SAB harness](scheduler-browser-baseline-harness.md) 仍为
PREPARED / NOT YET MEASURED，等待独占 slot。原生产调度器不改。

## 1. 为什么先实验时间预算

A0 Native AArch64 单 vCPU 的普通 10M 指令段，同成本循环后续
段 P50 约 6–8ms、P99 约 9.4–9.6ms；syscall-heavy 同 quota 段
后续 P99 约 72–76ms，首次段可超过 160ms。16 个普通竞争线程下，
5ms cadence 的真实 eventfd 响应 P99 为 125.61ms，纯 callback
对照仅 8.24ms。结果来自同一台非独占 Native host，已足以否定
“相同指令量 = 相同占用时间”，但不能外推其他设备或 Browser。
设备算力、JIT 模式/冷热、ISA、内存、同步 syscall 及宿主暂停皆可
改变速度。单一固定 instruction quota 既可能让慢设备尾延迟很差，
也可能让快设备付出不必要的 MMU/scheduler transition 成本。

**建议提供以 ms 表达的三类预设，内部自适应到原 instruction
budget；不把 wall 时间变成 guest 硬抢占时钟。** 每次仍调用一次
既有 Engine.RunSlice，返回后才观察与调整。这里的目标 T 是一次
owner dispatch 的软 wall 占用目标（native 执行、同步 syscall、
task prepare/complete 均可能占用 owner）；不包含独立 ingress/timer
drain 或 idle。另记 native elapsed、两个 dispatch 间实际 poll gap，
辨别目标未达究竟来自 native 还是 owner 服务。rate 是有效 quota
单位/ms，不是 guest IPS、host CPU cycle 或 guest CLOCK 的改写。

| 候选预设 | 初始目标 T | 适用场景与取舍 |
|---|---:|---|
| Low latency | 1ms（另测 0.5ms aggressive） | 输入、audio/refill 较敏感；更多 transition/计时开销 |
| Balanced | 2ms | **首推待测默认起点**，不预先宣称最佳 |
| Throughput | 4ms | 启动、CPU 密集批量；尾延迟允许更长段 |
| Legacy / fixed quota | 保留原配置 | A0、故障回退/诊断基线，非时间保证 |

四个目标 0.5/1/2/4ms 都扫；预设仅改变 T，先不自动按 runnable
数量改 T，避免混杂两个反馈环。即使只有一个 runnable，Browser
仍须有短段返回以处理外部 SAB/timer。低延迟预设不是给特定 app
高 priority。正式策略默认必须由数据决定。

## 2. A1 实验分臂（不加入 B/C 公平排序）

| Arm | 变化 |
|---|---|
| A0 | 原 ready/foreground 队列、quota、事件机制 |
| A1-Q | 同 A0，普通指令 quota 固定扫 50k/250k/1M（Native 另测 2.5M、原 10M） |
| A1-W | 每个 host/ISA/mode 用独立短校准得到有效 rate，在 0.5/1/2/4ms T 下预先换算固定 quota，run 中不反馈 |
| A1-F | 同四个 T，按下面反馈调节 quota |
| A1-F-task | 仅当共享反馈的混合负载表现不稳，再试轻量 per-task rate |
| A1-ingress | 有界 callback drain 独立开关，必要时再与最优 quota 机制组合 |

所有 arm 保留 Round 8 的真实正数 futex wake yield/defer、原
wait token/async completion、signal/ptrace、timer 时钟；不改
队列顺序、ABI、guest nice、JIT 抢占点或 Native SMP。短 quota
仅在单 vCPU opt-in。A1 尚不移除 TTY grace/strict priority，
但计算 quota 不超过当前 legacy class cap，以免意外扩大
已有 foreground 短段（最多 250k）或 grace 上限（1M）。
不把已有 TTY 不均衡解释为 feedback 失败；独立量测后交给 B/C。

## 3. 钳位控制器：先简单、可逆

### 3.1 可信样本

每次实际 guest run 前后/dispatch 前后用 host 单调 Stopwatch 取样。
本阶段需要**可核对的 budget-exhausted 标志**：不能仅依赖 Ready
状态或以任意 EmuStatus.Stopped 判定完成 quota。例如
[aarch64_engine.cpp:442–564](../libfibercpu/src/aarch64_engine.cpp#L442)
在多种退出条件后可将 Running 转 Stopped；
[i386 Run:1006–1041](../libfibercpu/src/bindings.cpp#L1006)
也有其他 Stopped 路径。首先在诊断版本用 native 既有 budget
remaining/result.executed 或明确的退出原因观察证实，该次确实
耗尽请求 budget；若现有接口不能无歧义区分，**A1-F 不启用**
（后续可加只读观测，不更改执行机制）。block-budget overshoot
单独统计，使用请求的 quota 单位估计下一次请求的有效速率；
有可靠实际退休量也另记，不用它替换请求预算的控制变量。
不以 A0 的所有 dispatch 平均直接当可信 rate。

- 有效 full sample：实际 guest run，正常 budget exhausted，
  elapsed 为正且足够大于实测时钟量化，未被非普通 class/timer
  clamp 或 ptrace/pause 干预。普通 full sample 包含真实同步
  syscall 成本；这正是 owner 占用差异之一。
- early block/yield、futex yield、 fault、cache-pressure、
  pure continuation/exit、单步：保留原始 latency 与退出原因，
  **不**用 requested quota / 短 elapsed 训练；不因此增大 quota。
  长 early/continuation 段单独诊断，不是可按指令线性缩放的证据。
- 明确 lifecycle suspension/暂停、clock reversal/低分辨率读数、
  已确认冷 JIT compilation 首段：保留 wall 尾延迟；不将其作为
  稳态速率。暂停恢复将 candidate reset 至不高于当前 quota 的安全初值，清增长 streak；
  冷阶段可临时最多减半一次作保护，等待可信 warm 样本再估计。
  单靠“elapsed 大”**不**标成异常；未证实 host pause 的慢 full
  样本仍走保守下降规则，避免剔除真实慢 workload。
- 运行段 cap 严格遵循普通/foreground/grace 的现有上界；额外
  被短 cap 限制的样本不训练 ordinary 全局估计，避免固定开销
  或短 burst 污染速度。无足够可信样本时保持安全固定 quota。

### 3.2 建议起点与伪代码

先每 scheduler / ISA / engine mode 一个小状态：
有效 rate、候选 quota、连续可信增长 streak；不可跨设备、跨
JIT/interpreter/state cache 重用未校准值。
以下参数为**待测起点**，不是现有实现。

| 参数 | 起点 |
|---|---|
| Qmin | 10k；若最小段 overhead 过高，按测量调 |
| Qmax ordinary | Browser AArch64/i386 首轮 ≤1M；Native 单 vCPU ≤原 10M（探索阶段亦可单独限制 1M） |
| Q0 无历史 | 250k；慢设备可用已验证更保守固定起点 50k |
| rate EWMA | 慢样本 alpha=1/2；快样本 alpha=1/8 |
| per-update quota 倍率 | [0.5, 1.25]，随后绝对 clamp；慢大尾可立即减半 |
| growth qualification | 至少连续 4 个可信 full sample 均明显低于 T（示例 <0.8T）；任何无效/慢 sample 清 streak |
| deadband | 0.8T–1.2T 内不调整候选 quota（仍记 observation） |

```text
profile reset/change, ISA/mode change:
    q = clamp(Q0, Qmin, Qmax); rate = unknown; fastStreak = 0
    # 同模式更换为更短 target 可取 min(Q0, oldQ * newT / oldT)，
    # 再做绝对 clamp，不等待增长反馈

before dispatch:
    actualQ = min(q, existingClassCap)      # 单 vCPU；保持现有语义
    RunSlice(actualQ)                      # 不新增运行中 wall 抢占

on return:
    collect full wall/native elapsed, actualQ, reason
    if confirmedPause:
        q = clamp(min(q, Q0), Qmin, Qmax)
        rate = unknown; fastStreak = 0; return
    if confirmedColdCompile:
        apply at most one temporary half-cap per cold phase
        fastStreak = 0; return
    if !credibleFullBudgetExhausted or actualQ != q:
        fastStreak = 0; return              # 不误用短 early sample
    e = fullOwnerDispatchElapsedMs
    if e < measuredReliableClockThreshold:
        fastStreak = 0; return
    observedRate = actualQ / e             # quota/ms，非精确退休 IPS
    if rate unknown: rate = observedRate
    else if observedRate < rate:
        rate = lerp(rate, observedRate, 1/2)
    else:
        rate = lerp(rate, observedRate, 1/8)
    if e < 0.8*T: fastStreak += 1
    else: fastStreak = 0
    desired = floor(T * rate)
    next = clamp(desired, ceil(q/2), floor(1.25*q))
    if e > 2*T: next = min(next, ceil(q/2))  # 严重可信慢段立即减半
    else if e > 1.2*T:
        next = min(next, clamp(floor(q*T/e), ceil(q/2), q))
    else if 0.8*T <= e <= 1.2*T: next = q
    if next > q && fastStreak < 4: next = q
    q = clamp(next, Qmin, Qmax)             # 正整数、溢出安全
```

说明：有固定 prepare/complete 成本时 effective rate 随 quota
而变，不是线性 IPS；反馈的目标是相对当前 quota 的有效 owner
占用，不能达到 T 就会在下界饱和。先不加复杂 PID、积分项、timer
紧迫度与 ready count 双重反馈。若下一合法 timer 已近，后续单独
测 cap（只减少下一段、不 spin、不提前执行 timer、不用 cap 样本升速）。
可信时钟必须实测 effective granularity/调用耗时，而非单看
Stopwatch.Frequency。建议 reliable elapsed 至少 4 个量化单位，
当 T 本身不足 4 个单位或计时成本明显占 T（例 >5%）时，该预设
不适用；选择较长 T 或回退固定 quota，记录原因。

若 min quota 仍反复超时（例如连续 ≥4 个可信 full 段 >2T），
**不继续减到 0，也不 spin/假抢占**。标记 saturated-min，
保留 min 或切回已验证的低延迟固定 quota；分析 JIT compile、
block overshoot、同步 host service 或 dispatch 固定成本。
若 min 已导致吞吐/计时开销不可接受，退回更长预设/固定方案。
若 max 饱和则保持 legal cap，即使实际段比 T 短也不擅自扩大。
控制器开关关闭立即恢复选择的固定/legacy quota，不改变当前
running slice、中断、time wheel 或 task 状态机。

## 4. 异质混合反馈与设备阶段迁移

共享 per-ISA/engine-mode rate 是最少状态的起点，但 fast/slow
交替时上一线程的样本未必代表下一线程。若快线程率高、慢线程率
低，共享 q 会交替抬升和下降，表现为 slow overshoot 与 fast
under-run；不对这种状态宣称收敛到逐 task 公平。非对称增长、
streak、deadband 与上下钳位抑制振荡，却不能消除混合偏差。

先测共享 F（与 fixed Q/W 同条件），画每 task 的 quota/e 序列、
更新倍率/方向、裁剪比例、过冲和 ready/IO p99。若交替混合组
明显出现振荡、slow 尾部或 fast 吞吐受损，才比较 F-task：
每 FiberTask 仅加 rate、最近有效 quota、warm sample count/streak，
新 task 以保守共享种子启动，真实 full samples 后独立学习；
block 不清账，长 sleep/已知 runtime mode/地址空间变更可让历史
失效并安全重种。不要按进程名、猜测 guest foreground 或引入
反馈优先级；若已有低成本明确 execution class 信息并被数据证明
足够，也可用少数 class 的 estimator 降低 per-task 状态。
没有证据不做 classifier、heap 或 JIT instrumentation 常开。
最终只保留满足真实响应/吞吐的最简单者。

## 5. 后续实测与决策

先完成协调后的 Browser A0/Native 独占复测，再在诊断 build
运行 A1；不在本次执行任何 benchmark。保持相同 guest work、
seed、trial 数（每组 ≥5）、温度/电源状态与 instrumentation；
Browser 真实 SAB publish/IRQ/ready/guest reply/host receive，
Native 真实 eventfd 口径分别报告。最低要求：

- 真快/慢设备各一，native i386/AArch64（可行时）与 Browser Wasm
  exact/off 分开；如果只有一台，明确写单机，不将人为 host
  contention 冒充跨设备。每模式 cold-start + warm steady。
- 阶段迁移以固定工作/请求序列驱动：equal → mixed slow
  syscall-heavy → equal，idle → 2/4/8/16 runnable → idle，
  真实或可识别 host pause/resume；记录恢复可信 turn 数、
  rate 漂移、overshoot、min/max saturation。可用注入 clock 的
  单测验证 clamp、异常分支及回退，但不能当性能数据。
- 固定 work 完成数/throughput、owner dispatch 与 native elapsed
  p50/p95/p99/max、超 T 比例、poll gap、ready wait p50/p95/p99/max、
  CPU service share/Jain、switch/transition/GC、真实 IO 分段
  p50/p95/p99/max、timer lateness、idle wake/CPU 耗电代理、
  测量 sink on/off 和 clock resolution；报告所有失败、缺样和
  host activity。保留 Round 8 positive/zero wake regression
  与 IRQ/idle/no-lost-wake gates；SMP 原路径不变。
- 初始探索 gate：相对 A0 有竞争 IO/ready p99 有明确改善
  （可先以 ≥25% 为目标）、固定 work throughput 损失 ≤5%
  （超过须显式权衡）；相对同 T 最佳 fixed Q/W，F 必须在不同
  设备/阶段减小尾部且无显著吞吐损失。暖态可信 full 段的
  P95≤1.5T/P99≤2T 可作 sizing 诊断目标，不是硬 SLA；
  输出总体 tail（含冷 JIT/暂停）而非只看筛选后数据。
  若一套固定 quota 已满足某模式目标，保留简单 fallback；
  若 F-task 无显著附加收益，保持共享状态。全部阈值可由实际
  数据调整，不能将模型或有限观测称为无饥饿保证。

本阶段推荐：先做 **Balanced 2ms** 以及 0.5/1/4ms sweep，
短段/反馈/A1-ingress 分离；数据支持后再在同样机制下比较
单 FIFO 与 vruntime。任何默认预设或新政策均需另行实测认可。
