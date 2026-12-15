# Browser AArch64 SMP 的 Rust 系统调用

Linux 页面用 `?vcpus=4&smpProfile=1` 启动。AArch64 并行轮次中的 Worker 对满足条件的系统调用直接进入 Rust。只要具备并行条件，调度器每轮都安排可运行的同伴，不再按短服务次数暂停并行。单核、独占时间片和 i386 仍由调度线程执行系统调用。

Native 和 Browser 的所有构建共用 Rust 的 futex 队列、文件描述符表、打开文件的引用与偏移，以及任务到文件表的关联。C# 保活任务和打开文件。任务键为 64 位，Native 用任务句柄，Wasm32 用独立递增的编号，避免复用 guest TID 时误认旧任务。

## 每轮执行

1. [调度线程](../Fiberish.Core/Core/KernelScheduler.BrowserSmp.cs)选择任务，在每条通道的 `BrowserKernel` 中填入身份、调度参数、时钟原点、可写页和地址空间 ID。仅在本轮借用 Rust 表。C# 保活 SafeHandle，并锁定文件描述符表的结构。相同表可由调度线程重入借用。
2. [CPU](../libfibercpu/src/aarch64_engine.cpp) 遇到 SVC 后，把已推进的 PC、X0 到 X8 和单独的结果槽交给 [Rust](../Fiberish.Kernel/src/browser.rs)。直接返回时只更新 X0，继续执行当前时间片。Worker 不进入托管运行时。
3. 未命中时保留原始参数和用户缓冲区，停轮后由调度线程执行该次调用。等待或唤醒已修改 futex 表时用单独的交接结果，禁止重放。只有调度线程执行托管回调。
4. 全部通道退出后，Rust 先为存活副本找到仍打开的源，再输出删除记录和新绑定。C# 依次结算引用，最后解除页和表的借用。[调度器](../Fiberish.Core/Core/KernelScheduler.AArch64Smp.cs)先登记本轮所有等待票据，再交付唤醒，最后为仍在等待的任务安装异步等待。这一顺序覆盖同一轮注册和唤醒的情况。

[准入检查](../Fiberish.Core/Core/Engine.AArch64Smp.cs)拒绝跟踪、单步、seccomp 过滤器、非标准中断处理器、挂起的系统调用、未屏蔽的待处理信号和退出中的任务。策略变更、信号和检查点仍需调度线程协调。

## 已接入的范围

| 计数 | AArch64 调用 | 限制 |
| --- | --- | --- |
| `rust_identity` | getpid、getppid、getuid、geteuid、getgid、getegid、gettid | 本轮任务快照 |
| `rust_queries` | clock_getres、sched_getscheduler、sched_getparam、sched_getaffinity、sched_get_priority_max/min、sched_rr_get_interval、getpriority、getcpu、sched_getattr | [参数限制](../Fiberish.Kernel/src/browser/user.rs)包括只查询当前任务和最多一次输出 |
| `rust_clocks` | clock_gettime、gettimeofday | [时钟实现](../Fiberish.Kernel/src/browser/clock.rs)复用 System.Native 时源，单调钟扣除当前调度器原点。CPU 计时和非空时区回退 |
| `rust_futex` | futex 的 private WAIT、WAIT_BITSET、WAKE、WAKE_BITSET | [无超时等待](../Fiberish.Kernel/src/vcpu.rs)。定时、共享、重排和 PI 操作回到调度线程，使用同一张等待表 |
| `rust_fd` | fcntl 的 F_GETFD 和 F_SETFD | [同一张 FD 表](../Fiberish.Kernel/src/fd.rs)上的原子 CLOEXEC 位，也能访问本轮副本 |
| `rust_dups` | dup、fcntl 的 F_DUPFD 和 F_DUPFD_CLOEXEC | 统计直接处理的调用，包含直接返回错误的调用 |
| `rust_closes` | close | 本轮副本，以及仍有原始描述符的已发布副本。后者另计入 `rust_cross_closes` |
| `rust_reads` | read | 在已授权的 memfd 前四页内读取至多 4096 字节。成功复制后推进共享偏移 |
| `rust_preads` | pread64 | 同样的来源和长度限制。使用指定偏移，保留共享偏移 |

输出限于本轮开始时授权的一个栈页。C# 检查宿主页及可执行别名，[CPU](../libfibercpu/src/browser_smp.cpp)在实际访问时检查映射和权限，沿用访存锁及脏页处理。跨页、写时复制、缺页和需要失效翻译块的访问交回调度线程。futex 比较只读取自然对齐且已映射的字。等待前后用唤醒代次检查竞争。

线程池销毁时输出计数。两种读取涉及第二页或之后的非空结果另计入 `rust_page_reads`。`rust_parks` 是交给调度线程的等待数，`rust_wakes` 是需要调度线程交付的唤醒人数，`svc_deferred` 是交回调度线程执行的 SVC 数。独占执行没有计入这些计数，不能据此推算应用的系统调用覆盖率。

## 文件描述符和页的借用

某个源 fd 首次需要复制或读取时，Worker 记录该号码并交回调度线程。每张表分别记住最近 8 个未命中的源号码和 8 个跨轮存活的副本号码，交替选取，每轮最多授权 8 个。每轮开始时[重新查表](../Fiberish.Core/Syscalls/SyscallManager.FileDescriptors.cs)，核实文件身份、关闭语义和页面状态。仅保留号码，关闭复用后会按新文件重新判断。FUSE、带文件锁的文件和自定义关闭回调的类型不能直接复制。

[本轮副本](../Fiberish.Kernel/src/fd/browser.rs)在同一张表的各个 Worker 之间可见，按最低可用号码分配，避开预留槽位并遵守当前进程的 RLIMIT_NOFILE。传递复制始终指向基础表中仍打开的源文件。本轮内最多同时持有 64 个临时副本。超出时回到调度线程，不限制 guest 能打开的总数。在同轮关闭的副本无需调用 C#。所有通道退出后，存活副本各取得一个独立文件引用，并保留各自的 CLOEXEC 标志。

关闭已发布的副本前，C# 验证原始描述符和副本仍引用同一个 `LinuxFile`，Rust 确认原始描述符本身不是副本，本轮无法直接关闭。关闭后各通道立即看见空号，`dup` 可以当轮复用。旧文件的引用和页仍保留到所有通道返回。结算前 Rust 将尚存的副本关联到可保留的原始描述符，C# 先释放已关闭的副本引用，再为新绑定取得引用。原始号码被换成其他文件、存在文件锁或需要最后一次关闭时交回调度线程。

[Worker 读取](../Fiberish.Kernel/src/browser/pread.rs)要求普通、可读、无映射、无 inotify 监听的 memfd，大小为 1 到 2,147,483,647 字节。[调度线程](../Fiberish.Core/Syscalls/SyscallManager.BrowserRead.cs)每轮重新检查并固定文件前四页中无写别名的驻留页。Rust 按 EOF 截短，跨源页时先确认两段都可读，拼接后只向 guest 提交一次。缺页、空洞、需要第五页、输出跨页、普通文件和写操作交回调度线程。所有映射和文件内容变化仍由调度线程执行，页地址不会沿用到下一轮。

## 胶水层和验证

[生成器](../scripts/gen_kernel_abi.py)读取 Rust 的受限 C ABI 声明，生成 task、registry、pipe、event、futex、fd、io_queue 和 shmem 的 P/Invoke 声明、futex、fd 和 I/O 请求记录、文件表的授权与副本上限、C# 和 C++ 共用的轮次布局、动作码和 Browser 入口声明。C# 保留句柄所有权与驱动对象。其余手写导入检查符号、参数数量和可识别的标量宽度、指针不匹配。手写结构体和枚举仍需独立验证。

按[构建步骤](browser-smp.md#复现)发布 AArch64 SMP 包，使用该步骤的 `OUT`。Rust 签名或布局变化后先运行 `python3 scripts/gen_kernel_abi.py`，再一起重建 Rust、CPU 和 C#。

```sh
python3 -B scripts/gen_kernel_abi.py --check
python3 -B -m unittest discover -s scripts/tests -p test_kernel_abi.py -v
python3 -B tests/browser/smp/rust_svc.py "$OUT/wwwroot"
python3 -B tests/browser/smp/rust_futex.py "$OUT/wwwroot"
python3 -B tests/browser/smp/rust_fd.py "$OUT/wwwroot"
python3 -B tests/browser/smp/rust_dup.py "$OUT/wwwroot"
python3 -B tests/browser/smp/rust_fd_lifetime.py "$OUT/wwwroot"
```

AArch64 SMP 发布包通过 39 个共享内存模块检查，AArch64 和 i386 单核发布包各通过 38 个，三者均通过导出符号检查。Chrome 158 上，身份、调度和时钟测试覆盖 2、4 vCPU，futex 和 FD 测试覆盖 1、2、4 vCPU。AArch64 单核发布包也单独验证了 futex、FD 标志、复制和关闭复用。AArch64 四核和 i386 单核都通过了[冷文件 I/O 测试](../tests/browser/cold_file_io.py)。

[rust_dup.py](../tests/browser/smp/rust_dup.py) 用 8 个线程同时保留 520 个副本，检查容量回退、跨线程访问、部分读取、EOF、fork、源号码复用和文件偏移。[rust_fd_lifetime.py](../tests/browser/smp/rust_fd_lifetime.py) 用 7 个线程在复制与关闭之间执行 `lseek`，强制经过调度线程，随后复用相同号码，检查 CLOEXEC、替换原始描述符后的旧文件内容、跨页读取、短读、EOF 和第五页回退。1、2、4 vCPU 的校验和应为 `4154f483`。2、4 vCPU 还检查 `rust_cross_closes` 和 `rust_page_reads`。

## 按系统调用定位停轮

AArch64 SMP 包用 `?vcpus=4&svcProfile=1` 开启统计，也能指定 1 核记录独占执行。默认关闭。每个 Worker 只更新本通道按号分配的计数器，调度线程在所有通道汇合后处理回退。会话结束时，控制台按 AArch64 Linux 系统调用号和原因输出 `[browser-svc]`。超过 511 的调用号合并到 -1。统计不保留参数、文件内容或 guest 指针。

| 原因 | 计数范围 |
| --- | --- |
| `direct` | Rust 已处理，含 futex 停放和唤醒交接 |
| `solo` | 调度线程直接进入系统调用，含单核、无并行同伴及跟踪场景 |
| `filtered` / `ineligible` | 并行轮次有 seccomp 过滤器，或其他条件阻止直接分发。前者包含过滤器放行的调用 |
| `output` / `source` | 输出不在授权页或无法一次写入，或者 memfd 源文件或源页未获授权 |
| `descriptor` / `futex` | 文件描述符操作或 futex 操作需要调度线程处理 |
| `unsupported` / `other` | 已接入的操作不支持这组参数，或者该调用号尚未接入 |

- `calls` 为调用次数。`owner_us` 累计从读取系统调用号后到同步处理返回的时间，包含派发开销，排除挂起后等待 I/O 的时间。`pending` 统计返回时仍有挂起操作的次数。`driver` 仅统计进入文件 ReadV、写入准备或 WriteV、ioctl 调度的调用，每次最多计一次。`direct` 行只记录调用次数，其他字段为零。
- `join_us` 累计从并行轮次汇合到各个回退调用开始处理的等待时间。同一轮多个任务的等待可能重叠。`[browser-svc-rounds]` 的 `joined_us` 每轮只计一次，从含回退的轮次汇合到处理完该轮，包括文件表结算和任务收尾。`unserved` 记录已交回但未进入处理器的调用，例如同伴先退出了整个进程。`stale_faults` 记录因重新规划的读取与原请求不符而丢弃的缺页回复。
- `[browser-svc-owner]` 统计调度线程在一轮中途取回控制权的次数。每次 `Advance` 返回且仍有任务未完成时，`pending_returns` 加一。同轮可多次返回。调度线程此时只检查紧急事件、停止请求、待处理回调和临近到期的定时器。`urgent_drains` 记录它主动停止继续派发、等待已启动任务退出的次数。每轮最后一次返回后，调度线程才能结算文件表、处理回调和释放内存保护。两个计数均不代表任务切换次数。
- [校验 guest](../tests/browser/smp/rust_service_profile.c) 用 8 个线程核对 258 次 lseek、512 次 pread64 和 513 次 getuid。安装 seccomp 之后的 256 次 getuid 均须返回 EPERM。[校验脚本](../tests/browser/smp/rust_service_profile.py) 交叉核对通道计数，并检查单核的 `pending_returns` 为零、多核的 `pending_returns` 为正。也可指定自带入口的静态 AArch64 ELF，脚本按 `owner_us` 降序输出 JSON。

```sh
python3 -B tests/browser/smp/rust_service_profile.py "$OUT/wwwroot"
zig cc -target aarch64-linux-musl -O3 -static -pthread -s -o "$OUT/guest" tests/browser/smp/rust_fd_lifetime.c
python3 -B tests/browser/smp/rust_service_profile.py "$OUT/wwwroot" --guest "$OUT/guest" --vcpus 4
```

一次 Chrome 158 四核校验中，512 次 pread64 均进入文件驱动。257 次未获得源页，255 次未获得输出页。过滤前 256 次并行 getuid 全部由 Rust 处理，过滤后 256 次全部交回调度线程。该用例刻意制造回退，只用于核对归因和数据完整性。

## 异步文件缺页与授权失效

[读取完成策略](../Fiberish.Kernel/src/page_read.rs)同时处理预读、填充映射和可重启缺页。Browser 为实际读取的 VMA 分配 64 位代次。更改权限、拆分或重新绑定映射会使旧代次失效。调度线程在安装前重新检查任务、地址空间、文件映射、偏移、inode 版本和代次。即使权限已改回原值，旧结果也不能安装为新页或触发新映射的错误。

[冷文件测试](../tests/browser/cold_file_io.py)在首次读取挂起时让同一地址空间的另一任务撤销并恢复权限。分别返回成功和 HTTP 503，均应丢弃一个旧回复。503 用例还必须重新读取一次并得到正确内容。更改同一文件另一处映射的权限应保留原请求。memfd 生命周期测试另覆盖别名写入、解除映射、截断、扩展空洞和重填后的读取。

```sh
for n in 1 2 4; do
  python3 -B tests/browser/cold_file_io.py "$OUT/wwwroot" --arch aarch64 --vcpus "$n" --check-pager --chromium "$CHROME"
done
```

将 `CHROME` 设为 Chrome 可执行文件路径。使用 Playwright 安装的 Chromium 时可去掉 `--chromium "$CHROME"`。

## SilkFS 外置文件异步读取

第 9 批覆盖启用软件页缓存的持久卷。普通读、定位读和文件映射缺页可以在缓存未命中时挂起当前任务。已驻留的页继续从缓存读取。第 17 批把外置文件的打开、写回等操作也接入队列。第 19 批把 SQLite 移入单独的 Worker。内联数据和同步元数据请求仍可能占用调度线程。第 21a 批允许 Worker 提交外置文件的整页定位读，OPFS 派发和返回值仍由调度线程处理。

1. [SilkInode](../Fiberish.Core/VFS/SilkFileSystemAdapter.cs) 按文件页提交最多 4096 字节的请求。普通读在恢复时重查 inode 版本和驻留页，保留并发写入的数据。缺页由现有的 VMA 完成路径重验。
2. 第 16b 批让 Browser 和 Native 共用每卷一个的 [Rust 请求队列](../Fiberish.Kernel/src/io_queue.rs)。每卷最多容纳 32 个请求，最多 16 个在执行。Rust 请求缓冲区共用 64 KiB 额度，包含尚未领取的结果。同一文件的读可以并行派发，修改操作要等该文件的前序请求完成。队列满时，[调度器桥接层](../Fiberish.Core/Core/HostIoQueue.cs)挂起申请者。后端暂时没有空位时，按原票据和位置等待重试。
3. [OPFS Worker](../Podish.Browser/frontend/public/podish-opfs-payload-worker.mjs) 按顺序处理同一卷的操作，避免后续写入或关闭越过等待中的读取。每个异步请求使用独立的共享缓冲区。完成后通过与 HTTP 共用的 `IRQ_HTTP_RPC` 通知调度器，调度器按 ID 检查结果。Worker 在发布完成状态前记录时刻，调度器轮询时分别累计排队、后端服务和唤醒耗时。轮询只借用 Rust 缓冲区，验证返回长度后才复制到调用方。
4. 读取被信号中断时返回 `-ERESTARTSYS`，单次请求含排队至多等待 30 秒，超时返回 `-EIO`。任务退出时释放读票据并取消对应邮箱。已投递的邮箱继续占用 Worker 名额，直到 Worker 确认取消。迟到的回复无法改写下一个请求的缓冲区。

[Chrome 回归](../tests/browser/opfs_read.py)在同源卷上启动两次。第一次写入 20 KiB 文件并执行 fsync，第二次先读入最后一页，再通过测试服务器提供的 Worker 脚本暂停其他页的首个冷读至少 500 毫秒。放行前，另一个任务必须读到同文件的驻留页、唤醒 futex 等待线程、通过隔离的浏览器隧道与测试页完成 UDP 往返，并写入 tmpfs。恢复后检查跨页的 5120 字节和共享偏移，mmap 用例在首次访问前关闭读取者的 fd。

```sh
python3 -B tests/browser-storage/opfs_handle_smoke.py
for n in 1 2 4; do
  python3 -B tests/browser/opfs_read.py "$OUT/wwwroot" --vcpus "$n" --chromium "$CHROME"
done
python3 -B tests/browser/opfs_read.py "$I386_OUT/wwwroot" --arch i386 --chromium "$CHROME"
```

上面的 `OUT` 指向 AArch64 SMP 发布目录，`I386_OUT` 指向单核 i386 发布目录。两个版本共通过 12 个 OPFS 场景。该测试验证等待期间的任务进度和恢复后的数据正确性，不衡量吞吐量。

## 共享路径解析与挂载

第 10 批把 Native 的 Rust 路径遍历、目录缓存和挂载实现接入 AArch64 和 i386 Browser。路径类系统调用仍由调度线程执行。多 vCPU 会在进入这条路径前汇合，Rust 在这里负责决策和状态管理。

- [path_bytes](../Fiberish.Kernel/src/path_bytes.rs) 按字节检查长度、拆分创建路径并扫描分量，保留非 UTF-8 名字。[path](../Fiberish.Kernel/src/path.rs) 保存符号链接展开栈、剩余链接预算和遍历位置。[C# 调用方](../Fiberish.Core/Syscalls/PathResolution/PathWalker.Native.cs)执行 Rust 要求的查找、权限检查、挂载跨越和驱动回调。
- [namei](../Fiberish.Kernel/src/namei.rs) 决定打开标志、创建、删除、改名和部分 openat2 解析规则。[directory](../Fiberish.Kernel/src/directory.rs) 负责目录记录布局、名字预留和交换顺序。
- [dcache](../Fiberish.Kernel/src/dcache.rs)、[mount](../Fiberish.Kernel/src/mount.rs) 和 [superblock](../Fiberish.Kernel/src/superblock.rs) 管理目录项、挂载拓扑、引用和回收。[inode](../Fiberish.Kernel/src/inode.rs) 管理别名和分类引用。映射按 64 位地址空间 ID 计数，同一地址空间的多个 VMA 片段共享一个托管引用，解除最后一个片段后释放。
- 具体驱动、Browser 的 DAC 权限检查和托管对象保活仍在 C#。

[Chrome 测试](../tests/browser/vfs_path.py)运行[静态 Linux 客户机](../tests/browser/vfs_path_guest.c)，验证多级符号链接创建、循环、路径长度、非 UTF-8 改名、硬链接、目录枚举、O_PATH 和截断。它还验证跨挂载限制、延迟卸载后 fd 和映射的有效性。三个读取线程在每次文件名交换后复制并读取同一复用的 fd，共检查 16 轮。屏障将每次替换和后续读取分开。

```sh
(cd Fiberish.Kernel && cargo check --locked --tests --target wasm32-unknown-emscripten)
for n in 1 2 4; do
  python3 -B tests/browser/vfs_path.py "$OUT/wwwroot" --vcpus "$n" --chromium "$CHROME"
done
python3 -B tests/browser/vfs_path.py "$I386_OUT/wwwroot" --arch i386 --chromium "$CHROME"
```

## tmpfs 与 memfd

第 11 批在两种 Browser 架构和 Native 上共用 [shmem](../Fiberish.Kernel/src/shmem.rs) 与 [page_cache](../Fiberish.Kernel/src/page_cache.rs)。Rust 管理文件长度、挂载配额、封印、稀疏页索引、分块复制、截断和写回顺序。硬链接、重新打开的 memfd 和共享映射都访问同一份页数据。C# 负责获取驻留页、标脏、通知地址空间和协调独立打开文件的追加写入。

挂载的 `size=` 仍按逻辑文件长度计费。写入前预留可能增长的字节，短写只保留完成部分的费用。运行时内存配额单独限制驻留页。页区间的右端点使用 32 位无符号整数，因此文件最大长度为 `(2^32 - 1) × 4096` 字节。超过该范围的写入和截断返回 `EFBIG`。

上节的 `vfs_path.py` 还会运行 tmpfs 和 memfd 测试。客机在 4 GiB 以上写入一个字节，核对低地址空洞、页索引越界拒绝、跨页映射写入、截断再增长的清零范围，并验证三个线程分别打开文件后追加的 96 条记录。memfd 测试检查封印失败时的原子性，以及已有映射在 `F_SEAL_FUTURE_WRITE` 后仍可写入和同步。

这批没有扩展 Worker 的直接系统调用范围。调度线程继续处理普通文件读写和映射变更。已有的 memfd 直接读取仍受每轮页授权限制。

## 共享文件偏移和向量读写

第 12 批让 Browser 和 Native 共用 Rust 的[打开文件状态](../Fiberish.Kernel/src/file.rs)和[偏移提交](../Fiberish.Kernel/src/io_commit.rs)。普通读写和向量读写在取用户参数前固定同一份打开文件。异步缺页和驱动等待期间释放偏移预留。恢复后重新检查偏移，已有传输进度时只返回连续完成的前缀。`preadv` 和 `pwritev` 使用指定位置。

AArch64 Worker 的 `read` 与 `pread64` 共用上文的驻留页授权。读请求在一次查表中取得源页和对应的打开文件，临时副本与跨轮副本共享偏移。Worker 尝试取得偏移预留，复制成功才推进位置。未命中授权、目标不可写或偏移忙时，Worker 保持用户缓冲区和文件位置不变，交给调度线程处理。EOF 不移动偏移。调度线程在所有通道退出后才释放借用。普通文件、向量读写、写入和 `lseek` 仍由调度线程执行。

运行上文的 `vfs_path.py` 即可复现。三个线程通过 `dup` 共享同一个 memfd，混用标量和向量操作，逐条校验 96 条跨页分布的记录。其他用例检查 4 GiB 以上的定位读写、共享映射别名、EOF 和中途缺页的短传输。多核测试同时检查 `rust_reads` 非零且等于 `nr=63 reason=direct` 的调用次数。双核和四核各三次复测中，每轮有 47 或 48 次直接读取。该计数仅描述这个测试的执行路径。

## LayerFS 镜像读取

第 13 批将 Native 和 Browser 的 LayerFS 路径查找、子项索引、目录顺序和稳定 inode 编号放入 [Rust 索引](../Fiberish.Kernel/src/layer_index.rs)。路径按 UTF-16 序数排序以保留原有编号，子项按原始 UTF-8 字节查找。C# 仍解析 JSON、合并 OCI 图层、保留条目对象，按需创建 inode。

Browser 每个内容提供器都有独立的 [Rust 缓存](../Fiberish.Kernel/src/layer_cache.rs)。按 128 KiB 对齐后，摘要、起点和请求长度都相同的异步读取共享一次传输。缓存按最近使用顺序保留 64 个窗口，另有最多 64 个未释放的请求编号。达到上限后仍可加入正在读取的窗口。其他阻塞读取等待名额，非阻塞读取在缓存未命中时直接返回 `EAGAIN`。

[调度线程](../Podish.Browser/BrowserLayerRootfs.cs)为各读者分别登记取消操作。任一读者都可在 HTTP 中断后推进[同一个流](../Podish.Browser/BrowserHttpRpc.cs)。JS 只写入这次传输专用的缓冲区。最后一名读者离开时关闭未完成的流，再解除固定。失败不会写入缓存，已取消或已完成的请求编号不能再次发布。成功结果可用于其他读者，映射缺页仍要逐次校验 VMA 代次。同步启动读取共享缓存，未命中时独立取数。LayerFS 系统调用和缓存命中仍由调度线程处理。

[冷文件测试](../tests/browser/cold_file_io.py)使用 Clang、LLD 和 Zig。可用 `--zig` 指定 Zig 路径。按上文命令运行 AArch64，再验证 i386 单核。

```sh
python3 -B tests/browser/cold_file_io.py "$I386_OUT/wwwroot" --arch i386 --vcpus 1 --chromium "$CHROME"
```

[共享读取 guest](../tests/browser/cold_file_shared_guest.c) 从两个独立打开的文件描述符读取不同区间。服务端暂扣响应，guest 确认两个任务都已挂起，并在放行前读完另一个文件。测试逐次检查 Range 头、请求总数及返回字节。

| 场景 | 预期行为 |
| --- | --- |
| 同时读取跨越 128 KiB 边界的文件 | 两次读取共用一次 HTTP 请求，第二块只有两个字节，再次打开命中缓存 |
| 终止发起者 | 另一名读者取得完整结果，仍只有一次 HTTP 请求 |
| 首次请求返回 503 | 两名读者都得到 `EIO`，再次打开只发起一次重试 |
| 终止所有读者 | 在旧回复放行前，新打开的文件已发起第二次请求 |

Chrome 158 验收中，AArch64 在 1、2、4 个 vCPU 下各通过 11 项，i386 单核通过 8 项。合计 41 项，包含 AArch64 的映射代次检查。该测试统计请求次数并核对内容，未测量吞吐量。

## OverlayFS 复制与重命名

第 14 批让 Native 和 Browser 共用三组 Rust 实现。

- [向上层复制](../Fiberish.Kernel/src/overlay_copy.rs)按最多 64 KiB 分块暂存异步读取的内容。短读只推进实际读到的字节数，提前遇到 EOF 返回 `EIO`。提交前核对下层对象、文件长度、读取版本、打开的目录项和父目录。若已有写者完成复制，则沿用它发布的上层文件。任务退出时，即使不再执行异步回调，也会释放暂存区。
- [白化和不透明目录](../Fiberish.Kernel/src/overlay_whiteouts.rs)按设备号和完整 inode 编号隔离。按原始字节处理名称、`.wh.` 前缀、`.wh..wh..opq` 和设备号为零的字符设备。目录删除或被覆盖后清理对应的逻辑状态。检查点仍沿用现有格式。
- [重命名](../Fiberish.Kernel/src/overlay_rename.rs)检查挂载边界、名称、目录类型、目标是否为空和祖先关系。复制完成后再核对两侧父目录和源、目标条目。替换含白化标记的空目录时先将其临时改名，驱动提交失败则恢复。成功后再按计划发布白化和不透明状态。

[C# 适配层](../Fiberish.Core/VFS/OverlayFileSystem.cs)仍执行上下层驱动调用、目录合并、打开文件重绑和映射迁移。每个 Overlay 挂载的同步命名空间操作共用一把锁，异步下层读取不持锁。复制期间暂存的内存峰值随文件大小增长。同步读取路径仍可占用调度线程。vCPU Worker 尚不能独立提交这些操作。

回滚覆盖运行中的驱动错误和取消。重命名失败时，已成功复制的源文件可能留在上层。如果恢复目标或清理临时条目时驱动再次失败，可能留下隐藏条目。此流程没有跨崩溃恢复日志。

上文的 `cold_file_io.py` 同时运行 [OverlayFS guest](../tests/browser/cold_file_overlay_guest.c)。服务端在复制完首个 64 KiB 后暂扣末尾 4 字节，另一进程核对下层设备号、inode、长度和全部 65540 字节。测试预热一个独立的跨块窗口，避免 Chrome 对同一 URL 的请求排队干扰可见性检查。分别验证成功、HTTP 503 后重试和终止写者后重试，再检查覆盖重命名、删除和同名重建。

Native 的[复制竞态测试](../Fiberish.Tests/Syscalls/OverlayCopyUpRaceTests.cs)覆盖同名替换、父目录移动、长度变化、短读和并发截断。[驱动故障注入](../Fiberish.Tests/VFS/OverlayRenameTransactionTests.cs)还检查上层写入失败时不能删除另一个操作替换的文件，以及重命名返回错误或抛异常时能恢复白化目标。

第 14 批在 Chrome 158 上用 AArch64 的 1、2、4 个 vCPU 和 i386 单核各运行一轮，冷文件测试共通过 53 项，其中 12 项是新增的 OverlayFS 场景。测试验证可见性与重试行为，未测量并行吞吐量。

## SilkFS 元数据和持久化

第 15 批保持现有 `/data` 格式、SQLite schema v4、按 inode 命名的外置文件和内联数据表。Native 和 Browser 共用三组 Rust 策略。

- [挂载和目录索引](../Fiberish.Kernel/src/silk_metadata.rs)按父目录和原始名称字节保存 dentry ID。挂载先校验 inode 和目录关系，按父目录优先的顺序恢复目录项，再按需加载文件。无效目录图会在清理孤儿前中止挂载。分配 inode 号时保留 SQLite 的历史最大值。
- [卷配额](../Fiberish.Kernel/src/silk_payload.rs)按逻辑长度记账，稀疏空洞计费，硬链接只计一次。Rust 决定短写长度、拒绝超限截断，并选择内联或外置存储。转为外置时，先刷新新文件再切换 SQLite 记录。中断后若内联记录仍在，加载 inode 时清除未完成的外置副本。
- [刷盘状态](../Fiberish.Kernel/src/silk_sync.rs)跟踪脏页和待提交的元数据。完整同步依次写出脏页、刷新映射窗口和外置文件，再提交 inode 元数据。范围同步仍有其他脏页时推迟发布文件大小。OverlayFS 转发底层同步和异步刷盘请求。失败后保留待重试状态。

[SilkFS 适配层](../Fiberish.Core/VFS/SilkFileSystemAdapter.cs)串行使用每卷的 SQLite 会话，按 Rust 给出的链接数在同一事务内变更目录项和计数。删除最后一个名字会保留零链接记录。最后一个运行时引用释放后先删除外置文件，再删除记录。如果页面提前关闭，下一次挂载按零链接记录继续回收。旧版本已经丢失记录的孤立文件不在此清理范围。此机制不扫描整个 OPFS 目录。

[Rust 存储层](../Fiberish.Kernel/src/silk_db/store.rs)执行 SQL 和 WAL 事务。C# 继续负责对象保活、VFS 接入、外置文件句柄及读写。Browser 的[冷读](#silkfs-外置文件异步读取)和[写回](#silkfs-外置文件异步写回)共用一条有界队列。元数据操作仍可能阻塞调度线程，vCPU Worker 暂不能独立提交这些请求。

[恢复测试](../tests/browser/opfs_durability.py)在同一浏览器源上启动四次 [Linux guest](../tests/browser/opfs_durability_guest.c)。`--seed-wwwroot` 仅用于第一次启动，验证旧卷兼容性。省略时四次均使用当前版本。第二次在 `fsync` 返回后保持一个已删除文件打开，直接关闭页面。第三次检查 OPFS 实际文件列表和 16 MiB 配额边界，第四次验证缩小再扩展后的零填充。此测试覆盖页面和 Worker 中断，未模拟设备断电。

```sh
for n in 1 2 4; do
  python3 -B tests/browser/opfs_durability.py "$OUT/wwwroot" --arch aarch64 --vcpus "$n" \
    --seed-wwwroot "$PREVIOUS_OUT/wwwroot" --chromium "$CHROME"
done
python3 -B tests/browser/opfs_durability.py "$I386_OUT/wwwroot" --arch i386 --vcpus 1 \
  --seed-wwwroot "$PREVIOUS_I386_OUT/wwwroot" --chromium "$CHROME"
```

第 15 批在 Chrome 158 上用第 14 批的发布包首次写卷，AArch64 的 1、2、4 个 vCPU 和 i386 单核均通过四次启动的恢复流程。同一组配置还通过了 4 项 VFS、12 项异步 OPFS 读取和 53 项冷文件场景。

Native 另有 [SQLite 事务中止与硬链接恢复](../Fiberish.Tests/VFS/SilkMetadataRecoveryTests.cs)、[外置文件写入中断](../Fiberish.Tests/VFS/SilkPayloadPolicyTests.cs)、[刷盘错误与重试](../Fiberish.Tests/VFS/SilkSyncTests.cs)和 [OverlayFS 错误传递](../Fiberish.Tests/VFS/OverlayDurabilityTests.cs)测试。

## SilkFS 和 rusqlite

第 16a 批移除了 C# SQLite 驱动与三个 SQLitePCLRaw 依赖。Native 在 Rust 静态库和动态库中编入 SQLite。Browser 关闭 rusqlite 的默认功能，只启用语句缓存，沿用[已有 SQLite 和 OPFS VFS](../Podish.Browser/native/sqlite/CMakeLists.txt)。Rust 在打开数据库之前注册 VFS。

[托管层](../Fiberish.SilkFS/SilkMetadataStore.cs)把目录操作、链接数和白化标记等编辑按顺序组成一条请求。回调只收集编辑，回调结束后才统一提交。名称、属性和内联数据按字节复制，区分空值与缺失记录。Rust 使用 rusqlite 完成连接管理、迁移、查询、提交和回滚。打开 OPFS 时先设置独占锁，再访问 schema。保持外键、WAL 和 `synchronous=FULL`，遇锁立即报错，避免在调度线程上睡眠重试。

第 18 批接入的 [Native 专用线程](native-rust-kernel.md#dedicated-native-io-workers)处理 SilkFS 软件缓存的外置文件操作，以及 Hostfs 的冷读和刷盘。

第 19 批为每个 Browser 卷创建[元数据 Worker](../Podish.Browser/frontend/public/podish-silk-worker.mjs)。独立的 `podish-silk-db.wasm` 使用私有内存，包含 Rust、rusqlite、`SQLITE_THREADSAFE=0` 的 SQLite 和 OPFS VFS。该 Worker 独占数据库及 WAL、SHM、journal 句柄，负责初始化、执行和关闭。模拟器 Worker 持有卷租约，关卷时等待队列排空和句柄关闭，再释放租约。外置文件使用另一个 Worker。

[请求协议](../Podish.Browser/frontend/public/podish-silk-protocol.mjs)按连接顺序处理查询和完整事务。提交时复制输入，异步队列限制为 32 项、总输入 64 MiB。同步回复使用 64 KiB 的共享窗口分段传输。写回脏 inode 和异步删除外置文件后的清理事务通过共享中断唤醒调度器。等待时不持有会话锁。任务退出只能取消尚未开始的事务，执行中的事务继续完成。同步查询、目录编辑、内联数据转换和关卷仍可能等待队列。

[故障测试](../tests/browser-storage/opfs_handle_smoke.py)在测试副本中截断一次 WAL 写入，终止 Worker 后重开，检查已提交的大值和未提交的新键。另用 `opfs_mutation.py --stall-metadata` 在 Worker 取得事务执行权后暂停，验证另一个 guest 进程可以完成 tmpfs 读写，且 `fsync` 直到提交后才返回。

[兼容性样本](../tests/storage/silkfs/generate.py)覆盖 v2 拒绝、v3 升级和 v4 事务中止。测试直接解压已提交的数据库样本。运行 `dotnet test Fiberish.SilkFS.Tests -c Release` 验证存储接口。上面的四次启动测试可交换新旧发布目录，验证相同 v4 卷在两版驱动之间重开。此处只验证格式兼容性。性能对照仍使用 `main`。

## SilkFS 外置文件异步写回

第 17 批将普通文件的打开、写回、截断、刷盘、显式关闭和删除接入 [OPFS Worker](../Podish.Browser/frontend/public/podish-opfs-payload-worker.mjs)。调度线程仍负责发起请求。等待期间其他任务可以运行，同一卷的 Worker 仍顺序执行操作。同步元数据请求、挂载恢复、关机清理和部分内核内部同步路径仍可能阻塞调度线程。

- [打开文件](../Fiberish.Core/Syscalls/SyscallHandlers.PendingOpen.cs)时先预留 fd 并固定文件及挂载，成功后才发布。关闭时先摘除对应 fd，后续回调只操作原文件。已提交的修改在调用者退出后仍保留顺序约束。
- [写入](../Fiberish.Core/VFS/SilkInode.Async.cs)遇到内联转外置或部分覆盖未驻留页时可以挂起。恢复后重新解析用户缓冲区和文件位置。增长前预留配额，失败时归还。新外置文件刷盘成功后才切换 SQLite 记录。
- `fsync` 和 `fdatasync` 先收集共享映射的脏页，每次复制至多 16 个连续页。短写只续传剩余字节。写回完成时核对页面内容，[Rust](../Fiberish.Kernel/src/silk_sync.rs)允许再次变脏的页多写一轮。若仍有脏页则返回 `EIO` 并推迟发布元数据。删除最后一个名字后仍按引用计数决定实际删除时机。

[三次启动测试](../tests/browser/opfs_mutation.py)先创建文件，再注入一次真实短写并暂停后续刷盘至少 500 毫秒。此时父进程必须能在 tmpfs 上完成读写，子进程的 `fsync` 必须仍在等待。放行后检查共享偏移、缩小再扩展、刷盘和关闭顺序。第三次启动检查零填充、删除顺序和 OPFS 实际文件数。

```sh
for n in 1 2 4; do
  python3 -B tests/browser/opfs_mutation.py "$OUT/wwwroot" --vcpus "$n" --chromium "$CHROME"
  python3 -B tests/browser/opfs_mutation.py "$OUT/wwwroot" --vcpus "$n" --chromium "$CHROME" --stall-metadata
done
python3 -B tests/browser/opfs_mutation.py "$I386_OUT/wwwroot" --arch i386 --chromium "$CHROME"
```

第 17 批在 Chrome 中验证了 AArch64 的 1、2、4 个 vCPU 和 i386 单核。四组配置都通过了三次启动测试和上面的卷恢复测试。延迟注入用于验证其他任务能继续运行，未测量吞吐量。

## 共享文件映射和 msync

第 20 批让 Browser 和 Native 共用 [Rust 映射策略](../Fiberish.Kernel/src/mapped_io.rs)，检查访问权限、文件偏移、页号和 EOF。对于使用软件页缓存的 SilkFS 文件，直接建立的 `MAP_SHARED` 映射即便具有 `PROT_WRITE` 权限，冷缺页也能通过队列读取。返回后仍需复验映射和 inode 版本。Overlay 需要先复制到上层，继续单独处理。

`msync(MS_SYNC)` 在地址空间锁内采集脏页并保留原映射文件，释放锁后才等待写回。范围之外的脏页保留，旧写回完成时要核对宿主页槽位、脏页代次和提交时的字节。未请求 `MS_SYNC` 时只检查范围和标志。含空洞的范围先刷新有效片段，再返回 `ENOMEM`。存储错误优先返回。取消等待会释放剩余引用，迟到的回复不能启动下一个片段。

[测试](../tests/browser/opfs_msync.py)在三次启动中检查建卷、并发写回和重新读取。[Guest](../tests/browser/opfs_msync_guest.c)关闭 fd 后通过共享可写映射读入目标页。子进程写脏两页，只同步第二页。测试在 Worker 中暂停写入至少 500 毫秒，父进程此时必须完成 tmpfs 读写，并经 fork 别名改写目标页首尾。放行后再暂停刷盘，检查调用者仍在等待。加上 `--fail-first` 时首次刷盘返回 `EIO`，之后必须能重试。两种模式都检查写入偏移和重启后的完整文件。

```sh
for n in 1 2 4; do
  python3 -B tests/browser/opfs_msync.py "$OUT/wwwroot" --vcpus "$n" --chromium "$CHROME"
  python3 -B tests/browser/opfs_msync.py "$OUT/wwwroot" --vcpus "$n" --chromium "$CHROME" --fail-first
done
python3 -B tests/browser/opfs_msync.py "$I386_OUT/wwwroot" --arch i386 --chromium "$CHROME"
python3 -B tests/browser/opfs_msync.py "$I386_OUT/wwwroot" --arch i386 --chromium "$CHROME" --fail-first
```

调度线程仍负责采集脏页、发起请求和安装页面。同步解除映射、关闭卷和内部同步写回仍可能阻塞它。延迟测试只验证执行顺序和其他任务的进展。

## Worker 提交整页定位读

第 21a 批覆盖 Browser AArch64 并行轮次。已授权的直接 SilkFS 外置文件可以用 `pread64` 请求文件范围内、偏移按 4096 字节对齐的一整页。首次未获得授权时，Worker 记录 fd，调度线程在下一轮重新查表。内联文件、共享偏移的普通文件读取、向量、写入和映射缺页继续由调度线程发起。

1. Worker 在[描述符表](../Fiberish.Kernel/src/fd/browser.rs)的同一次加锁中解析原始文件或临时副本，并向[卷队列](../Fiberish.Kernel/src/io_queue.rs)提交请求。每卷最多暂存 4 条，每个任务每轮至多 1 条，与普通请求共享 32 个编号名额和 64 KiB 字节额度。Worker 只写入定长记录，不保存 guest 地址，也不调用 JS。
2. 所有 Worker 返回后，调度线程在发布描述符变更前按 TID 取出原文件身份。系统调用照常获得文件引用并解析用户页。只有未命中缓存、文件和卷相同、inode 版本仍有效且请求范围匹配时，[调度线程](../Fiberish.Core/Core/HostIoQueue.Browser.cs)才采用原编号，把它按采用顺序加入派发队列。未认领的记录在汇合时释放。未采用的记录在本轮清理时释放。
3. 已采用的请求沿用任务的异步登记、信号和退出清理。回复后重新检查文件页状态并解析用户目标页。调度线程只在任务没有活跃请求时允许其作为可运行任务进入检查点。真实浏览器的[快照恢复测试](browser-snapshots.md)目前只覆盖单 vCPU 临时 overlay。

`rust_io_submitted` 统计汇合时交给调度线程的请求，`rust_io_adopted` 统计实际进入派发队列的请求。命中缓存时两者可能不同。这些 SVC 仍计入 `svc_deferred`，不会增加 memfd 的 `rust_preads`。

[Chrome 测试](../tests/browser/opfs_lane.py)在 OPFS Worker 内暂停第一个冷读至少 500 ms。分别验证 fd 替换、撤销目标页权限后的 EFAULT 和原缓冲区、SA_RESTART、子进程退出后重读。单核运行相同用例，多核还检查 Worker 请求计数。

```sh
for n in 1 2 4; do
  for mode in '' --protect --restart --kill; do
    python3 -B tests/browser/opfs_lane.py "$WWWROOT" --vcpus "$n" --chromium "$CHROME" $mode || exit 1
  done
done
```

## 共享任务状态和就绪队列

第 22 批让 Browser 和 Native 共用 Rust 的[任务与进程状态](../Fiberish.Kernel/src/task.rs)、[PID/TID 注册表](../Fiberish.Kernel/src/registry.rs)和[就绪队列](../Fiberish.Kernel/src/scheduler.rs)。C# 为队列槽位保留任务引用，提供基础优先级、等待依赖、入队时间和 CPU 亲和性。Rust 计算优先级继承、等待过久的任务提权和 CPU 分配。

任务的运行状态和队列槽位分别记录。任务再次进入等待时，旧槽位可能还在队列中。唤醒时复用该槽位，避免同一任务排队两次。排序时 Rust 同时检查槽号和入队代次，拒绝槽位回收前取出的旧快照。调度线程取出任务后，通过原子操作把就绪状态改为运行中。迟到的唤醒无法让僵尸或已终止的任务重新运行。

Browser 仍由调度线程选择本轮任务，等待所有通道返回后再分派。第 23 批先统一 Native 和 Browser 的 Rust 线程管理及 CPU 执行入口，再让常驻 Worker 在授权范围内自行领取后续任务。

在已发布的站点上运行调度回归。

```sh
python3 -B tests/browser/ready_queue.py "$WWWROOT" --arch aarch64 --vcpus 4 --chromium "$CHROME"
```

AArch64 覆盖 1、2、3、4 个 vCPU，i386 覆盖单核。每次运行分三批创建线程，每批 12 个线程各完成 12 次 futex 等待与唤醒，共 432 次。用例还检查 CPU 亲和性、线程身份、nice 值，以及 fork 前后的文件描述符上限和 umask。

## Chrome 对照

只和 `main` 对比。按[构建步骤](browser-smp.md#复现)设置 `TC`、`NetstackRustToolchain` 和当前分支的 `OUT`。从本地 `main` 建立独立工作树，使用相同工具链和配置发布。脚本要求两个不同的发布目录。每种负载只编译一次 guest ELF，交替运行两份发布包，校验结果并输出 Chrome 版本、ELF SHA-256、每次耗时和中位数比值。

```sh
BASE=$(mktemp -d)
git worktree add --detach "$BASE/src" main
git rev-parse HEAD
git -C "$BASE/src" rev-parse HEAD
(cd "$BASE/src" && python3 -B Podish.Browser/scripts/shared_toolchain.py --root "$TC" --jobs 8 publish --guest-arch aarch64 --out "$BASE/main")
python3 -B tests/browser/smp/rust_svc_bench.py "$OUT/wwwroot" --main "$BASE/main/wwwroot" --repeat 3 --iterations 5000
git worktree remove "$BASE/src"
```

2026-12-14，Apple M5 Max，Chrome 158.0.8127.108，AArch64 SMP Release。基线为 `main` 的 `65a5aaa2`，重构分支为 `aa0c3aab`。四个 pthread 各执行 5,000 次循环。下表为三次 guest 计时的中位数，关闭调度和系统调用统计，不含浏览器启动。

| 负载 | vCPU | main (ms) | 重构分支 (ms) | main 耗时 / 分支耗时 |
| --- | ---: | ---: | ---: | ---: |
| 身份查询 | 2 | 26.175 | 12.060 | 2.170× |
| 身份查询 | 4 | 25.290 | 11.015 | 2.296× |
| 时钟 | 2 | 47.665 | 19.280 | 2.472× |
| 时钟 | 4 | 50.060 | 14.245 | 3.514× |
| 复制、定位读取和关闭 | 2 | 131.185 | 24.540 | 5.346× |
| 复制、定位读取和关闭 | 4 | 130.425 | 23.820 | 5.475× |

样本只反映两个版本在这些循环上的整体差异。无法单独估算调度策略、某个 syscall 或 GC 的贡献，也不能据此推断 Android 整机性能。

## 接下来

1. 按[共用 Rust vCPU 运行时方案](native-rust-roadmap.md#shared-rust-vcpu-runtime)推进第 23a–23d 批。先在实际发布包验证 Rust 建线程、JIT 消息投递和退出，再统一常驻循环、CPU 调用和线程池。第 23e 批复用 Native 的任务租约协议，验证同一 Worker 在一次分派中能执行两个不同的任务。
2. 第 24 至 26 批依次接入 Rust 异步恢复、托管驱动服务、信号和定时器。第 25 批在多核模式下将通道 0 从宿主服务线程分离。第 27 批处理跨核内存失效和延迟回收。第 28 批去除常规停轮，保留检查点等必要的全局安全点。
3. 暂缓第 21b 批的非整页、跨页定位读和共享偏移授权。恢复这项工作时要验证 lseek 竞争、短传输和多核在途 I/O 的真实快照恢复。
