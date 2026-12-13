# 交互式调度、优先级继承与 SMP 选型

基线 `12d9523c`。这是源码和公开资料调研，尚未实现或测量。与[单核公平性研究](scheduler-policy-research.md)相比，这次把优先级继承和多 vCPU 选取放进第一版设计。

**优先做一个原型，采用少量优先级队列、同级轮转、短暂的交互提升和显式优先级继承。** 以 QNX 的选取规则为骨架，参考 Windows 的交互提升、Linux 的 PI futex 和 Android 的同步 Binder。保留加权虚拟运行时间作为对照，重点比较后台进度和输入尾延迟。

实现进展见 [Linux 调度系统调用](linux-sched-syscalls.md)。

## 操作系统比较

下表的复杂度判断针对 Fiberish 要移植的机制，未对各内核代码量或延迟排名。

| 系统 | 交互与优先级 | 反转处理与 SMP | 对本项目的价值 |
|---|---|---|---|
| Windows | [基础优先级和同级轮转](https://learn.microsoft.com/en-us/windows/win32/procthread/scheduling-priorities)，[输入、I/O 等事件临时提级，随后衰减](https://learn.microsoft.com/en-us/windows/win32/procthread/priority-boosts) | [AutoBoost](https://learn.microsoft.com/en-us/windows/win32/procthread/priority-inversion) 为受跟踪的资源持有者设置优先级下限。多处理器仍须考虑线程可在哪些核运行 | 最符合交互目标。模拟器能观察唤醒原因，却未必知道哪个 guest 线程拥有窗口 |
| QNX Neutrino | [可抢占的固定优先级](https://www.qnx.com/developers/docs/8.0/com.qnx.doc.neutrino.prog/topic/overview_PRIOR.html)，[同级可选 RR](https://qnx.com/developers/docs/8.0/com.qnx.doc.neutrino.prog/topic/overview_SCHEDS.html) | SMP 选可运行的高优先级线程，[互斥锁](https://qnx.com/developers/docs/8.0/com.qnx.doc.ide.userguide/topic/detecting_priority_inversion.html)和[同步消息](https://qnx.com/developers/docs/8.0/com.qnx.doc.neutrino.sys_arch/topic/ipc_Priority_inheritance_messages.html)均有继承机制 | 选取逻辑最容易复用。严格优先级在持续过载时会饿死后台，也要求调用方准确设置优先级 |
| FreeBSD ULE | [ULE 原始设计](https://www.usenix.org/legacy/event/bsdcon03/tech/full_papers/roberson/roberson.pdf)利用运行和睡眠历史估计交互性，结合 nice | 每 CPU 队列和均衡。[内核 turnstile](https://cgit.freebsd.org/src/tree/sys/kern/subr_turnstile.c) 沿锁拥有者链传播优先级 | 适合无法识别输入来源的负载。需额外维护历史，周期性后台唤醒也可能获益 |
| Linux / Android | [CFS 的 nice 权重与 SMP 均衡](https://docs.kernel.org/scheduler/sched-design-CFS.html)，[EEVDF](https://docs.kernel.org/scheduler/sched-eevdf.html) 在有资格运行的任务里选虚拟截止期最早者，较短请求可改善响应 | [PI futex](https://man7.org/linux/man-pages/man2/FUTEX_LOCK_PI.2const.html) 借助 [RT-mutex 等待链](https://docs.kernel.org/locking/rt-mutex-design.html)，[Android Binder](https://source.android.com/docs/core/architecture/ipc/priority-inheritance)另有事务继承 | 最适合作为 guest 语义参考。完整 EEVDF 需要额外处理资格、睡眠和虚拟截止期。不能据此推断 Android 13 已使用 EEVDF |

## 现状与设计边界

- [KernelScheduler](../Fiberish.Core/Core/KernelScheduler.cs) 先取前台 FIFO，再取普通 FIFO。前台依据控制终端进程组判断，无法覆盖所有 Android 输入链。urgent 事件负责把工作送到调度线程，和 Ready 线程顺序分开处理。
- [系统调用](../Fiberish.Core/Syscalls/SyscallHandlers.System.cs) 的 SysSetPriority 返回成功，SysGetPriority 固定返回 20。先落实每线程 nice 的存储、权限、继承和读回。nice 越小越优先，映射到少量内部档位会损失分辨率，也不保证 Linux 比例份额。若必须兼容份额，优先考虑加权虚拟运行时间。
- [FutexLockPi 和解锁](../Fiberish.Core/Syscalls/SyscallHandlers.Thread.cs) 能识别 owner TID，但等待时没有向持锁者捐赠优先级，解锁时清掉 owner 后普通唤醒一个等待者。需要核对跨 vCPU 原子性、按优先级交接所有权及 owner 死亡处理。普通 WAIT/WAKE 没有通用的 owner 协议，不能从任意 futex 值猜 TID。
- [Binder](../Fiberish.Core/VFS/BinderDeviceInode.cs) 已区分同步和 one-way。同步事务确定实际处理线程后才建立继承，回复、失败或线程退出时撤销。请求仍在进程队列时要单独测排队时间。one-way 不继承发送者优先级。

## 建议的最小原型

1. 调度线程独占一组共享 FIFO。先用少量档位线性查找，档内轮转。每个 Ready 线程至多持有一个有效队列节点，改优先级时迁移，保留旧唤醒失效检查和 futex 唤醒者延迟回队语义。
2. 内部用大数表示更高优先级。有效级别取基础级别加临时提升与所有有效捐赠中的最高值。可识别的交互唤醒先试提升一档、一次短片，重复唤醒不叠加。普通队列等待过久时给一次运行机会，按实际等待时间判断。该方案提供软优先级，不能承诺实时上界。
3. 高优先级 H 等待低优先级 L 持有的 PI 锁，另有中优先级 M 持续运算时，L 应以 H 的级别参与下一次选取。若 L 又阻塞，继续沿链传播并检查环。解锁、取消、超时、退出或优先级改变时，按剩余等待者重算并继续传播。仅保存一个旧优先级会在多锁场景过早降级。
4. [AArch64](../Fiberish.Core/Core/KernelScheduler.AArch64Smp.cs)、[i386](../Fiberish.Core/Core/KernelScheduler.I386Smp.cs) 和[混合架构](../Fiberish.Core/Core/KernelScheduler.MixedSmp.cs) 共用排序规则，保留各自的组队约束。每轮依次预留最高优先级的兼容任务，跳过不兼容项并保持其顺序，准备失败要归还预留。运行中的持锁者被提级时更新状态，不能重复入队。先沿用安全点和轮次结束机制，避免引入每核队列和迁移协议。
5. 分开记录事件到 Ready、Ready 到运行、等待锁到交接的延迟。协作式执行下，长 JIT、同步宿主调用和 SMP 轮次屏障都能推迟下一次调度。短片只能约束可让出的执行段。

## 验证与决策

在相同片长和事件预算下比较现有双 FIFO、上述原型和加权虚拟运行时间。后两者使用相同的 PI 场景，另做关闭继承的对照。按 1、2、4 vCPU 分开报告。

- 用确定性测试验证 H/M/L，SMP 下用足够多的 M 占满可用核，防止空闲核掩盖反转。覆盖两层等待链、多锁撤销、最高等待者取消、持锁者退出和同步 Binder 嵌套。
- 覆盖非 TTY 输入、持续输入加后台编译、频繁睡醒、跨核唤醒和混合架构队首不兼容。检查重复派发、丢唤醒、空闲核、快照恢复后的优先级和等待关系。
- 报告输入 p95/p99、最大后台等待、各 nice 档实际 CPU 份额、吞吐和调度开销。如果轮次屏障主导延迟，先缩短不可让出的执行段。如果后台保障需要不断增加例外规则，改用加权公平队列，再独立验证持锁者能否及时运行。
