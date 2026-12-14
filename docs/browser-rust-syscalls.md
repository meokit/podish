# Browser AArch64 SMP 的 Rust 系统调用

多核包默认启用。Linux 页面用 `?vcpus=4&smpProfile=1` 启动，在同一个包的 URL 后加 `&rustSvc=0` 可关闭 Worker 直接分发。单核、独占时间片和 i386 仍由调度线程执行系统调用。开关保留 SMP 构建中共用的 Rust futex 表和文件描述符表。

## 每轮执行

1. [调度线程](../Fiberish.Core/Core/KernelScheduler.BrowserSmp.cs)选择任务，在每条通道的 `BrowserKernel` 中填入身份、调度参数、时钟原点、可写页和地址空间 ID。仅在本轮借用 Rust 表。C# 保活 SafeHandle，并锁定文件描述符表的结构。相同表可由调度线程重入借用。
2. [CPU](../libfibercpu/src/aarch64_engine.cpp) 遇到 SVC 后，把已推进的 PC、X0 到 X8 和单独的结果槽交给 [Rust](../Fiberish.Kernel/src/browser.rs)。直接返回时只更新 X0，继续执行当前时间片。Worker 不进入托管运行时。
3. 未命中时保留原始参数和用户缓冲区，停轮后由调度线程执行该次调用。等待或唤醒已修改 futex 表时用单独的交接结果，禁止重放。只有调度线程执行托管回调。
4. 全部通道退出后释放借用。[调度器](../Fiberish.Core/Core/KernelScheduler.AArch64Smp.cs)先登记本轮所有等待票据，再交付唤醒，最后为仍在等待的任务安装异步等待。这一顺序覆盖同一轮注册和唤醒的情况。

[准入检查](../Fiberish.Core/Core/Engine.AArch64Smp.cs)拒绝跟踪、单步、seccomp 过滤器、非标准中断处理器、挂起的系统调用、未屏蔽的待处理信号和退出中的任务。策略变更、信号和检查点仍需调度线程协调。

## 已接入的范围

| 计数 | AArch64 调用 | 限制 |
| --- | --- | --- |
| `rust_identity` | getpid、getppid、getuid、geteuid、getgid、getegid、gettid | 本轮任务快照 |
| `rust_queries` | clock_getres、sched_getscheduler、sched_getparam、sched_getaffinity、sched_get_priority_max/min、sched_rr_get_interval、getpriority、getcpu、sched_getattr | [参数限制](../Fiberish.Kernel/src/browser/user.rs)包括只查询当前任务和最多一次输出 |
| `rust_clocks` | clock_gettime、gettimeofday | [时钟实现](../Fiberish.Kernel/src/browser/clock.rs)复用 System.Native 时源，单调钟扣除当前调度器原点。CPU 计时和非空时区回退 |
| `rust_futex` | futex 的 private WAIT、WAIT_BITSET、WAKE、WAKE_BITSET | [无超时等待](../Fiberish.Kernel/src/vcpu.rs)。定时、共享、重排和 PI 操作回到调度线程，使用同一张等待表 |
| `rust_fd` | fcntl 的 F_GETFD 和 F_SETFD | [同一张 FD 表](../Fiberish.Kernel/src/fd.rs)上的原子 CLOEXEC 位。打开、复制、关闭和 I/O 仍由调度线程执行 |

输出限于本轮开始时授权的一个栈页。C# 检查宿主页及可执行别名，[CPU](../libfibercpu/src/browser_smp.cpp)在实际访问时检查映射和权限，沿用访存锁及脏页处理。跨页、写时复制、缺页和需要失效翻译块的访问交回调度线程。futex 比较只读取自然对齐且已映射的字。等待前后用唤醒代次检查竞争。

线程池销毁时输出计数。`rust_parks` 是交给调度线程的等待数，`rust_wakes` 是需要调度线程交付的唤醒人数，`svc_deferred` 是交回调度线程执行的 SVC 数。独占执行没有计入这些计数，不能据此推算应用的系统调用覆盖率。

## 胶水层和验证

[生成器](../scripts/gen_kernel_abi.py)读取 Rust 的受限 C ABI 声明，生成 task、registry、pipe、event、futex 的 95 个 P/Invoke 声明、futex 记录、C# 和 C++ 共用的轮次布局、动作码和 Browser 入口声明。C# 保留句柄所有权与驱动对象。其余手写导入检查符号、参数数量和可识别的标量宽度、指针不匹配。手写结构体和枚举仍需独立验证。

按[构建步骤](browser-smp.md#复现)发布 AArch64 SMP 包，使用该步骤的 `OUT`。Rust 签名或布局变化后先运行 `python3 scripts/gen_kernel_abi.py`，再一起重建 Rust、CPU 和 C#。

```sh
python3 -B scripts/gen_kernel_abi.py --check
python3 -B -m unittest discover -s scripts/tests -p test_kernel_abi.py -v
python3 -B tests/browser/smp/rust_svc.py "$OUT/wwwroot"
python3 -B tests/browser/smp/rust_futex.py "$OUT/wwwroot"
python3 -B tests/browser/smp/rust_fd.py "$OUT/wwwroot"
python3 -B tests/browser/smp/rust_svc_bench.py "$OUT/wwwroot" --repeat 3 --iterations 5000
```

2026-12-14 在 Chrome 158 验证了 AArch64 和 dual 两种 SMP 发布包的 AArch64 guest。两包均通过 39 个共享内存模块和导出符号检查。身份、调度和时钟测试使用 2、4 vCPU。futex 和 FD 测试另覆盖 1 vCPU。2、4 vCPU 均测试了开关两种状态。AArch64 的 `--no-smp` 包通过 38 个模块检查，两项单核 guest 也通过。

## Chrome 对照

2026-12-14，Apple M5 Max，Chrome 158.0.8127.108，AArch64 SMP Release。每种负载使用同一份静态 ELF，四个 pthread 各执行 5,000 次循环。每组开关交替运行，关闭调度计数，校验 guest 输出。下表报告三次 guest 计时的中位数，不含浏览器启动。

| 循环内容 | vCPU | 关闭直接入口（ms） | 开启直接入口（ms） | 关闭耗时 / 开启耗时 |
| --- | ---: | ---: | ---: | ---: |
| gettid、getpid | 2 | 24.855 | 11.025 | 2.25× |
| gettid、getpid | 4 | 25.870 | 10.745 | 2.41× |
| gettid、sched_getscheduler、clock_gettime | 2 | 46.625 | 20.410 | 2.28× |
| 同上 | 4 | 48.040 | 13.900 | 3.46× |
| dup 或 F_DUPFD_CLOEXEC、F_GETFD、pread、close | 2 | 134.990 | 135.720 | 0.995× |
| 同上 | 4 | 137.315 | 136.985 | 1.002× |

复制描述符的负载中只有 F_GETFD 可直接执行，整体耗时基本持平。基准未覆盖 Android 整机、GC 压力或其他浏览器。

## 接下来

1. 先按 guest 的实际调用频率和停轮时间记录回退原因，区分独占执行、seccomp、输出页和驱动请求。
2. 为共享打开文件增加可跨轮次的引用与代次验证。先接通 dup、close 和已驻留的读操作，最后一次关闭和驱动调用保留在调度线程。加入并发关闭复用、异步取消和检查点测试。
3. 为等待者和普通就绪任务增加带代次的执行权交接，验证信号中断、退出和检查点后再允许 Worker 独立继续执行。
4. 推进 Rust 地址空间、页固定和失效协议，再扩大用户缓冲区和文件映射的直接访问范围。具体文件系统和设备继续通过驱动请求处理。
