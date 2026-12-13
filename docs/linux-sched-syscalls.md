# Linux 调度系统调用调研

Fiberish 默认 UTS release 为 6.1.0。以下是改动前的基线（12d9523c），编号核对自 Linux 6.1 [i386 表](https://github.com/torvalds/linux/blob/v6.1/arch/x86/entry/syscalls/syscall_32.tbl)和 [arm64 使用的通用表](https://github.com/torvalds/linux/blob/v6.1/include/uapi/asm-generic/unistd.h)。

| 系统调用 | i386 | AArch64 | 基线 |
|---|---:|---:|---|
| nice | 34 | 无 | 空操作 |
| getpriority / setpriority | 96 / 97 | 141 / 140 | 固定 20 / 空操作 |
| sched_setparam / sched_getparam | 154 / 155 | 118 / 121 | 缺失 / 固定 0 |
| sched_setscheduler / sched_getscheduler | 156 / 157 | 119 / 120 | 缺失 / 固定 OTHER |
| sched_yield | 158 | 124 | Engine.Yield |
| sched_get_priority_max / min | 159 / 160 | 125 / 126 | 缺失 |
| sched_rr_get_interval | 161 | 127 | 缺失 |
| sched_rr_get_interval_time64 | 423 | 使用 127 | 缺失 |
| sched_setaffinity / sched_getaffinity | 241 / 242 | 122 / 123 | 缺失 / 拓扑掩码 |
| sched_setattr / sched_getattr | 351 / 352 | 274 / 275 | 缺失 |

## ABI 和权限

- [Linux 调度核心](https://github.com/torvalds/linux/blob/v6.1/kernel/sched/core.c)按 TID 查找，0 表示调用线程。sched_param 只有 4 字节。FIFO 和 RR 取 1 至 99，数字越大越优先。OTHER、BATCH、IDLE 和 DEADLINE 的静态优先级为 0。DEADLINE 需要独立的准入控制、预算和周期，不能当成 RR。普通线程的 nice 和实时优先级独立，PI 临时提升不能覆盖基础配置。
- [nice 系列](https://github.com/torvalds/linux/blob/v6.1/kernel/sys.c)按线程、进程组或真实 UID 作用。raw getpriority 返回 20 减最小 nice，raw nice 返回成功码。检查目标身份、CAP_SYS_NICE、RLIMIT_NICE 和 RLIMIT_RTPRIO。降 nice 值权限不足通常为 EACCES，跨用户权限失败为 EPERM。[调度手册](https://man7.org/linux/man-pages/man7/sched.7.html)列出实时类和 IDLE 的特殊限制。
- [sched_attr](https://github.com/torvalds/linux/blob/v6.1/include/uapi/linux/sched/types.h) 前 48 字节含 size、policy、flags、nice、priority 和三个 64 位时间，56 字节版增加 util_min/max。set 的 size=0 按 48 处理，未知尾部须为零；大小错误回填内核大小并返回 E2BIG。get 按 min(用户长度,56) 写出。独立 syscall flags 必须为零。
- [Android 13 SchedulingPolicyService](https://github.com/aosp-mirror/platform_frameworks_base/blob/android-13.0.0_r1/services/core/java/com/android/server/os/SchedulingPolicyService.java) 通过 [JNI](https://github.com/aosp-mirror/platform_frameworks_base/blob/android-13.0.0_r1/core/jni/android_util_Process.cpp) 请求 FIFO 和 RESET_ON_FORK。后者在传统接口为 policy 的 0x40000000 位，在 attr 中为 flags 的第 0 位。子线程重置实时策略、负 nice 和重置标志，父线程不变。
- [亲和性](https://man7.org/linux/man-pages/man2/sched_setaffinity.2.html)需与可用 vCPU 求交，交集为空返回 EINVAL。raw get 返回写入字节数。fork 继承，exec 保留。双架构应分别处理指针宽度和 CPU 字宽。i386 161 写 8 字节，423 和 arm64 127 写 16 字节。
- [实时类](https://github.com/torvalds/linux/blob/v6.1/kernel/sched/rt.c) FIFO 在阻塞、主动让出或更高优先级就绪前保持同级先后顺序，RR 用完时间片才移至队尾。模拟器安全点和 guest 的主动让出需要分开。SMP 必须允许仅绑非零核的线程独自运行，并让 getcpu 与实际调度一致。

配套设计见[交互调度和优先级继承](scheduler-priority-smp.md)。

## 本次实现

[系统调用处理](../Fiberish.Core/Syscalls/SyscallHandlers.Scheduling.cs)和[线程状态](../Fiberish.Core/Core/FiberTask.Scheduling.cs)由 i386 和 AArch64 共用。表中所有入口都已接入。普通策略支持 OTHER、BATCH 和 IDLE，实时策略支持 FIFO 和 RR。RESET_ON_FORK、KEEP_POLICY、KEEP_PARAMS、nice、实时优先级、CPU 掩码都作用于 guest。读取进程组或用户优先级时回到调度线程，避免工作线程遍历正在变化的注册表。

[派发决策](../Fiberish.Core/Core/KernelScheduler.Priority.cs)保留单一调度线程。与调研建议的多级 FIFO 有一处差异。为了复用现有 SMP 组队和唤醒预约机制，第一版使用一条共享队列，按有效优先级和入队顺序检查，顺序不符时才排序。普通同级轮转。交互唤醒给 OTHER 临时加 5 级，无控制终端的等待者只获得一次短片。普通线程等待 100 ms 后获得一次优先于其他普通线程的机会。RT 级别始终高于普通级别。FIFO 保持同级次序，RR 按已有 guest CPU 计时累计 100 ms 后轮转。指令预算耗尽提供调度检查点，不等于主动 sched_yield。

显式绑核时，按顺序为候选线程匹配允许的 vCPU；必要时把先前的候选移到其他允许的核。实际提交前再检查掩码、架构和内存兼容性。虚拟 CPU 编号可以不同于工作线程下标。新快照记录策略、nice、RT 优先级、RR 已用时间、重置标志和亲和性。若恢复时显式掩码与目标拓扑无交集，拒绝恢复。旧快照使用默认调度参数。

PI futex 竞争和已递送的同步 Binder 事务建立等待者到拥有者的依赖。派发前按所有活跃依赖传播最高级别。PI 解锁先写入新的拥有者，再唤醒最高有效优先级的等待者。同级按等待顺序选择。取消、超时、交接、回复和线程退出时移除相应依赖。普通 futex 没有持锁者协议，不参与捐赠。

### 兼容范围

- 基于协作式执行。长宿主调用和 SMP 屏障仍可能延迟派发。nice 顺序与 Linux 一致，CPU 比例没有复刻 CFS。100 ms 老化和 RR 片长是首版参数。持续运行的实时任务可以压制普通任务，未实现 RT 带宽节流和 RLIMIT_RTTIME 信号。
- 未实现 DEADLINE 准入和调度、利用率钳制及期限专用标志。请求这些功能返回 EOPNOTSUPP。sched_rr_get_interval 仅对 RR 报告正片长。普通类返回零。亲和性限于现有虚拟拓扑，不模拟 cpuset 控制器。
- Binder 使用调度器统一的优先级继承规则，未完整模拟 Android 的节点级 RT 继承开关。阻塞中的 PI futex 不能创建检查点。WAIT_REQUEUE_PI 和 CMP_REQUEUE_PI 仍沿用原有兼容路径。

## 本地验证

使用仓库固定的 .NET SDK 和原生库，在同一台 macOS 主机上比较 `12d9523c` 和本次改动。两边均用 [scheduler-baseline](../benchmark/scheduler-baseline/prepare.py) 的外部插桩副本，调度核心和基准程序为 Release，依赖取自同一份 Debug 测试输出。基线副本保留旧入队插桩点。每轮交换先后次序。以下为单 vCPU AArch64 合成工作负载，不代表 Android 实机、浏览器或 SMP 性能。

| 项目 | 基线 | 本次 |
|---|---:|---:|
| I/O 发布到回复 p50 | 21.20 ms | 7.02 ms |
| I/O 发布到回复 p95 | 41.08 ms | 14.38 ms |
| I/O 发布到回复 p99 | 45.45 ms | 16.62 ms |
| 等权 CPU 固定工作量总耗时中位数 | 164.90 ms | 164.63 ms |

I/O 使用 `io 4 5ms 64`、种子 42 至 47，各版本 384 次请求全部回复，合并请求后取最近秩分位数。CPU 用 `fair 4 equal 400000`、种子 42 至 67，每版 26 轮，任务均正常退出。两者均启用 trace。CPU 耗时差异很小，不据此推断吞吐提升。另验证了两个线程各交替 50 轮的 futex 用例，均正常退出。

Fiberish.Tests 默认配置通过 3131 项，双架构 SMP 通过 3173 项，均跳过同一项镜像容器重启测试。仅开启 AArch64 SMP 时另有 27 项专项测试通过。
