# Browser AArch64 Guest SMP 与并行 Wasm JIT

2026-12-12，在基于 `5fdea978` 的工作树上验证。`publish` 默认给 AArch64 和 dual 包编入 SMP 支持。Android 页面缺省为 2 vCPU，Linux 页面缺省为 1 vCPU，使用 `?vcpus=2`、`?vcpus=3` 或 `?vcpus=4` 开启多核。`--no-smp` 可显式生成单核包。i386 专用包和热点分析包仍使用单核构建。

2026-12-14 新增[Browser Rust 系统调用入口与对照结果](browser-rust-syscalls.md)。以下历史数据仍对应各自标明的版本。

Android 冷启动的核数对照与调度采样见[Android 13 启动分析](android-smp-boot-profile.md)。

## 验收结果

同机运行同一个静态 AArch64 Linux ELF。每一项的基准是**本平台同一包的单核 JIT**。加速比取单核耗时中位数除以 N 核耗时中位数。相对值取 Browser 加速比除以 Native 加速比。本次把每组 2 核、4 核相对值均不低于 90% 作为工程验收线，可通过 `--minimum` 调整。

| 每线程工作量 | Browser 1 / 2 / 4 核，ms | Native 1 / 2 / 4 核，ms | 双核加速比，浏览器 / Native | 四核加速比，浏览器 / Native | 相对值，2 / 4 核 |
| --- | --- | --- | --- | --- | --- |
| 200 万次整数混合 | 25.892 / 13.530 / 7.318 | 24.460 / 12.681 / 6.547 | 1.91 / 1.93 | 3.54 / 3.74 | 99.2% / 94.7% |
| 256 遍缓冲区更新 | 13.788 / 7.160 / 3.900 | 12.860 / 6.778 / 3.537 | 1.93 / 1.90 | 3.54 / 3.64 | 101.5% / 97.2% |
| 800 万次整数混合 | 101.530 / 51.935 / 26.825 | 97.640 / 50.692 / 25.885 | 1.95 / 1.93 | 3.78 / 3.77 | 101.5% / 100.3% |
| 1,024 遍缓冲区更新 | 53.865 / 27.570 / 14.655 | 51.357 / 27.188 / 14.669 | 1.95 / 1.89 | 3.68 / 3.50 | 103.4% / 105.0% |

[原始纳秒样本与 ELF SHA-256](browser-smp-guest.csv) 来自 Apple M5 Max、macOS arm64、Chrome 158.0.8127.108、Zig 0.15.2、[共享工具链](browser-shared-toolchain.md) 的 .NET 12.0.100-alpha.1.26604.107 和 Emscripten 6.0.2。两端均为 Release、`JitMode=region`。Native 指本仓库 macOS arm64 模拟器 CLI。四核长负载中，Browser 整数计算耗时比 Native 高约 3.6%，缓冲区更新时间相差约 0.1%。接近 100% 的相对值受测量噪声影响。

[Guest 程序](../tests/browser/smp/guest.c) 固定四个工作 pthread 和一个协调线程。工作线程执行依赖前一结果的 SplitMix64 整数混合，第二项还读写各自 32 KiB 的数组。四个数组属于同一个 Guest 地址空间，各线程同时更新一个共享原子计数器。计时覆盖起止屏障、Guest 调度、并行计算和同步，使用 Guest `CLOCK_MONOTONIC`。不计镜像装载、建线程与初始化数组。轮换核数顺序，每次启动每项预热两次，再测七次。长负载独立启动三次，共 21 个样本。短负载中，Native 四核缓冲区在第三次启动发生明显波动。因此两端短负载都加测三次，将全部 42 个样本纳入统计。单核也执行全部四个线程的相同工作。脚本校验核数、退出码、14 个校验值、各并行 Worker 的 JIT 安装和 Native 的 `arm_parallel_install` 事件。

[调度与 JIT 计数](browser-smp-jit.csv) 覆盖相同进程的整个运行期，包括预热。四核长负载三次运行合计 3,130 次已有偏好的并行调度，65 次迁移，留在上次 vCPU 的比例为 97.9%。484 次并行安装中本地编译 310 次，直接复用其他 Worker 的模块 174 次（36.0%）。程序没有填满函数表。容量回收由独立压力测试验证。这些计数没有对照关闭亲和性的运行，不能据此计算单项优化收益。

这些数据适用于预热后的并行计算。缓冲区测试没有写热点争用。未把探针、冷启动、I/O 或 Android 整机性能计入上表。

### 失效队列和本地模块缓存改动后复测

[长负载原始样本](browser-smp-cache-benchmark.json) 使用同一套 `compare.py --scale 4 --stress`，两端均重新构建。每格为相对各自单核的加速比。

| Guest 工作量 | Browser 双核 | Native 双核 | Browser 四核 | Native 四核 |
| --- | ---: | ---: | ---: | ---: |
| 整数计算 | 1.906× | 1.900× | 3.630× | 3.588× |
| 缓冲区更新 | 1.911× | 1.804× | 3.593× | 3.541× |

两项负载的校验值一致，另通过六个同步、缺页和系统调用压力用例。Android 首次可见内容的结果见[冷启动记录](android-smp-boot-profile.md)。

### 加入回收与解码实验后的复测

[全部样本](browser-smp-arena-benchmark.json) 保留两轮 `--scale 4` 的独立统计，使用相同 ELF 和两端默认配置。首轮三个进程的 Native 单核缓冲区耗时为 51.2 至 119.7 ms，Browser 双核和四核的相对加速比分别为 85.8% 和 88.1%，未达到 90% 门槛。两端各追加六个进程，通过同一门槛。以下为合并后的中位数，每项每种核数均有 63 个计时样本，无剔除。比值针对各自的单核时间。

| Guest 工作量 | Browser 单 / 双 / 四核 ms | Native 单 / 双 / 四核 ms | Browser 双 / 四核加速比 | Native 双 / 四核加速比 |
| --- | ---: | ---: | ---: | ---: |
| 整数计算 | 102.00 / 52.93 / 27.40 | 98.16 / 51.37 / 26.61 | 1.93× / 3.72× | 1.91× / 3.69× |
| 缓冲区更新 | 54.27 / 28.79 / 15.09 | 52.00 / 27.92 / 14.85 | 1.88× / 3.60× | 1.86× / 3.50× |

`tests/browser/smp/run.py --decode-cache` 还会检查 Chrome 探针确实命中另一通道创建的解码模板。开关与 Android 结果见[按通道回收与共享解码模板](android-smp-boot-profile.md#按通道回收与共享解码模板)。

### Wasm32 解码槽压缩后的复测

[长负载样本及校验用 ELF 指纹](browser-smp-compact-benchmark.json) 来自 `compare.py --scale 4 --stress`，每个核数和工作量计时 21 次。六个压力用例通过。双核与四核的相对加速比为 Native 的 99.6% 至 106.9%，Browser 的绝对耗时仍更长。

| Guest 工作量 | Browser 单 / 双 / 四核 ms | Native 单 / 双 / 四核 ms | Browser 双 / 四核加速比 | Native 双 / 四核加速比 |
| --- | ---: | ---: | ---: | ---: |
| 整数计算 | 96.675 / 51.130 / 26.480 | 91.392 / 48.152 / 25.417 | 1.89× / 3.65× | 1.90× / 3.60× |
| 缓冲区更新 | 52.430 / 27.290 / 14.055 | 48.116 / 26.767 / 13.662 | 1.92× / 3.73× | 1.80× / 3.52× |

[内存与冷启动对照](android-smp-boot-profile.md#wasm32-解码槽压缩) 另测 Android 13。AArch64 离线块生成源码版本升至 3，已有训练数据可复用，旧的 C++ include 需要用新版 `fibercpu_block_cache` 重新生成。发布清单包含 8,000 个处理函数的新版校验值。

### 启用 Android 8K 离线块的发布包

[Android 双核启动与逐通道计数](android-smp-boot-profile.md#双核-worker-使用-8k-启动离线块) 验证实际安装。另用最终发布包运行 `compare.py --scale 4 --stress`，在两个平台执行相同 Linux Guest ELF。三轮共 21 个样本（每项每种核数），校验值一致，六项压力测试通过。下表为相对各自单核中位数的加速比，[原始样本](browser-smp-linked-benchmark.json) 包含 Guest 摘要和动态 JIT 统计。

| 工作量 | Browser 双核 | Native 双核 | Browser 四核 | Native 四核 |
| --- | ---: | ---: | ---: | ---: |
| 整数计算 | 1.924× | 1.901× | 3.661× | 3.609× |
| 缓冲区更新 | 1.903× | 1.805× | 3.694× | 3.499× |


## 短循环与 Worker 交接

[Wasm 代码生成器](../libfibercpu/src/jit/arm_wasm_builder.cpp) 对 region 模式下首个分支跳回块首、最多 16 个解码操作的循环，分开生成首次迭代与重复迭代。首次按原指令顺序检查访存，后续在 Wasm 局部变量中保留寄存器，预算耗尽、离开循环或回退解释器时写回。并行执行时只在同一次调用内复用已检查且基址不变的固定偏移地址。所有共享读写仍逐次发出原子指令，地址变化、跨页、非对齐和缺页仍需检查或回退。Worker 交接前的自旋上限从 4,096 次提高到 16,384 次，以减少短轮次睡眠和唤醒，代价是可能占用更多宿主 CPU。长等待仍使用 Wasm wait/notify。

[独立 CPU 探针](../tests/browser/smp/probe.cpp) 在最小 CoreCLR 宿主上执行固定指令数。每组独立启动 Chrome 三次，每次预热一轮、采样七轮，表中为[全部 21 个样本](browser-smp-loops.csv)的耗时中位数。读改写循环每轮都对同一位置加载、加一、写回，各线程计数器相距 128 字节。

| 循环 | 优化前 1 / 2 / 4 核，ms | 优化后 1 / 2 / 4 核，ms | 四核耗时变化 | 四核加速比变化 |
| --- | --- | --- | --- | --- |
| 寄存器 | 9.610 / 5.120 / 2.915 | 2.000 / 1.050 / 0.585 | −79.9% | 3.30× → 3.42× |
| 读改写 | 3.845 / 4.115 / 2.270 | 2.945 / 3.525 / 1.975 | −13.0% | 1.69× → 1.49× |

早先单次构建的读改写四核结果为 0.99×，本轮从修改前源码重新构建未能稳定复现，原因仍未确定。采用本轮重建对照，读改写在各核数的绝对耗时都下降，但单核提升更多，因此四核相对加速比下降，双核仍慢于单核。

## 复现

准备仓库锁定的本机 .NET SDK 和[浏览器工具链](browser-shared-toolchain.md)、Zig、Python Playwright 与本机 Chrome。`OUT` 应为新的目录名。示例使用本机已安装的 Rust 工具链版本，按实际安装调整 `NetstackRustToolchain`。

```sh
export TC="$HOME/.podish/toolchain/browser-shared"
export OUT="$(mktemp -d)/smp"
export NetstackRustToolchain=1.99.1
python3 -B Podish.Browser/scripts/shared_toolchain.py --root "$TC" --jobs 8 publish --guest-arch aarch64 --out "$OUT"

dotnet build Podish.Cli/Podish.Cli.csproj -m:1 -c Release -p:FiberGuestI386=false -p:FiberAArch64Smp=true -p:AArch64Jit=ON
CLI=Podish.Cli/bin/aarch64-smp/Release/net12.0/Podish.Cli.dll
python3 -B tests/browser/smp/compare.py "$OUT/wwwroot" --cli "$CLI" --repeat 6 --stress --out "$OUT/short.json"
python3 -B tests/browser/smp/compare.py "$OUT/wwwroot" --cli "$CLI" --scale 4 --out "$OUT/long.json"
```

[对照脚本](../tests/browser/smp/compare.py) 通过本机隔离 HTTP 站点启动发布包的 `podish-worker.mjs`，使用当前工作树的前端客户端，注入最小只读镜像并以 `/bin/sh` 运行测试 ELF。Native 从临时 rootfs 执行同一文件。脚本单独运行一次 Native JIT 跟踪，计时阶段关闭该跟踪。`--stress` 加跑两种 futex 唤醒、线程与进程首次触页、时钟和文件描述符测试。

手动使用 `python3 scripts/serve_browserwasm.py --dir "$OUT/wwwroot"`，打开 `http://127.0.0.1:8081/?vcpus=4&smpProfile=1`。首次在各并行执行通道安装 JIT 时，控制台各输出一次 `[browser-smp] lane=N jit_installed`。首次安装来自其他 Worker 的模块会输出 `jit_peer_reused`。线程池销毁时报告 `repeated`、`migrations`、`compiles`、`peer_reuses`、`local_reuses`、`evictions`，对照脚本会把它们写入 JSON 的 `browser_profile`。需要至少两个同时可运行的 AArch64 任务。部署环境必须支持[跨源隔离与共享内存](https://developer.mozilla.org/en-US/docs/Web/JavaScript/Reference/Global_Objects/SharedArrayBuffer)。

其他验证命令如下。最小宿主测试重用发布包的 pthread 入口和原有 [Native 内存套件](../tests/native/aarch64_smp_memory_test.cpp)。冷文件测试使用 Clang、LLD 及 Playwright Chromium，可通过 `--chromium` 指向 Chrome。

```sh
python3 -B tests/browser/smp/run.py --root "$TC" --jobs 8 --repeat 3 --out "$OUT/loops.csv"
python3 -B tests/browser/smp/renewal.py "$OUT/wwwroot"
python3 -B tests/browser/cold_file_io.py "$OUT/wwwroot" --arch aarch64 --vcpus 4
python3 -B Podish.Browser/scripts/audit_shared_browser.py "$OUT/wwwroot" --smp --out "$OUT/recheck.json"
```

[续跑回归](../tests/browser/smp/renewal.py) 在 2 核和 4 核下运行同一个
[计算程序](../tests/browser/smp/renewal.c)。主线程与其余线程一起计算，
避免主线程在计算开始时就进入等待。脚本逐个验证线程结果和总校验和，
并要求每种配置的 `renewal_advances` 大于零。常规吞吐量基准使用了
额外的屏障等待者，不能单独证明调度器授予了续跑许可。

## 方案选择

| 方案 | 结论 |
| --- | --- |
| 单个 CoreCLR 调度者和 [Emscripten pthread](https://emscripten.org/docs/porting/pthreads.html) | 已采用。沿用当前共享 Wasm 堆、C++ TLS、协作式切片和 Guest 地址空间，多个 Worker 真正并发执行 AArch64 指令。 |
| CoreCLR 托管线程 | 锁定的运行时关闭托管多线程。需要重新验证 GC、反向 P/Invoke 和 JS 调度。 |
| [Wasm Workers](https://emscripten.org/docs/api_reference/wasm_workers.html) 或自建模块实例 | 需要额外处理栈、TLS、启动就绪、模块导入和生命周期。 |
| 单 Worker 轮转 | 可以验证调度语义，无法提供并行吞吐。 |

早期[解释器实验](browser-smp-samples.csv)在两个线程更新不同计数器时测得全局锁 31.075 ms、分锁 8.220 ms、单线程路径约 1.45 ms。该历史探针与当前 JIT 测试的指令量不同，仅用于说明为何改用原子访存。

## 线程亲和性与 JIT 缓存

1. [Browser 和 Native 共用的 AArch64 调度器](../Fiberish.Core/Core/KernelScheduler.AArch64Smp.cs) 按原有队列顺序选出本轮任务，复查状态后优先保留各自上次并行运行的 vCPU。多个任务偏好相同通道时，队首优先，其余任务和新线程填空位。完成处理仍按原任务顺序执行。单独运行、退回调度者处理服务时保留上次并行通道。软亲和性允许迁移，不绑定宿主物理核。
2. [Browser JIT](../libfibercpu/src/jit/arm_direct_jit.cpp) 优先使用空槽。表满时按 CLOCK 扫描，跳过并清除近期执行过的引用位，回收一个冷槽。若全部都热，第二圈可以回收。同步单块路径只替换同一分配区的代码。异步批量路径保护仍在编译的模块，任一成员执行过就让整个模块获得第二次机会。显式失效仍会解除关联和取消过期请求。
3. [Native 编译池](../libfibercpu/src/jit/native_jit_pool.cpp) 在执行代码或命中已有编译结果时标记对应的 64 KiB 代码页。容量不足时关闭新执行入口，等现有执行者和编译者都退出后，按 CLOCK 回收已分配页数的四分之一，向上取整。只剩一页时该页也可被回收。保留其余机器码与编译结果，重建快速查找表。AArch64 缓存重新使用前核对每页最后一次回收的代号，保留有效的块和 region 入口。即使缓存跳过多次回收、页号和机器码地址都已复用，也会摘掉旧入口。此策略适用于默认编译池，显式指定 `JitWorkers=0` 会绕过该池。
4. [跨 Worker 复用](../libfibercpu/src/browser_smp.cpp) 为每对通道建立私有 `MessageChannel`。只发送并行单块生成的 `WebAssembly.Module` 和完整字节键。接收端在本地生成字节并逐字节匹配，使用本实例的内存和函数表创建实例。动态槽号、实例、块指针、异步批量模块均不跨通道传递。每通道用同一个 LRU 保留本地构造和同伴发来的模块，最多 4,096 项，键的原始 Wasm 字节总计最多 16 MiB。上限不含 JS 对象和引擎内部内存。只共享和缓存不超过 16 KiB 的程序。命中后仍需实例化和安装槽位。首次使用同伴模块计入 `peer_reuses`，此后在本地命中计入 `local_reuses`。用 `moduleCache=0` 恢复只保留 256 个同伴模块的旧策略。目标积压达到 64 条时暂停向它发送，已有发送者可能同时在途。pthread 仅在有待收消息时于执行边界返回 JS 事件循环，设置 4 ms 定时器作为退路。模块尚未送达或不支持传递时本地编译，并发冷启动仍可能重复编译。

[Chrome 探针](../tests/browser/smp/probe.cpp) 先使用默认的 1,024 个槽，再将容量配置为 1,031，覆盖非二次幂回绕。每次填满真实 Worker 的表，重访首槽后检查第二槽被替换、重新安装时本地模块复用一次，撤销映射后再检查优先使用空槽。探针还验证调度者向三个 Worker 共享、两个 pthread 直接共享，以及同一地址和同一后备页改写指令后执行新结果。[Native 压力测试](../tests/native/native_jit_pool_test.cpp) 覆盖 12 次回收、保留热点入口、跨代失效及等待所有线程退出的屏障。

## 实现和边界

- [托管调度器](../Fiberish.Core/Core/KernelScheduler.BrowserSmp.cs) 复用 Native 的任务选择、地址空间同步和退出处理。AArch64 多核模式下，宿主 Worker 负责调度和驱动服务，通道 0 也使用独立的 pthread。[启动配置](../Podish.Browser/native/browser-smp.targets) 使用带指纹的原生模块 URL，按请求的 2 到 4 个 vCPU 预热等量的 Worker，每个线程预留 4 MiB 栈空间。单核和 i386 不创建 vCPU Worker。
- 单 vCPU 直接执行普通时间片，不轮询并行轮次的停止标志。独占执行的 Wasm JIT 用普通访存，DMB 和 DSB 保留指令计数但不生成屏障。并行路径仍使用原子访存并交给解释器处理屏障。ISB 继续触发重新取指。
- [执行池](../libfibercpu/src/browser_smp.cpp) 为每个工作项分配独立票据。每次进入 CPU 的指令预算是 600 万条，时间目标是 2 ms。执行期间会检查停止标志和 IRQ 序列。编译和宿主调度可能延长实际用时。
- 同一地址空间的 AArch64 计算任务占满全部通道时，调度线程可通过 `Advance` 模式 3 等待一个完成事件，并允许原通道用新票据继续执行同一任务。每个任务仍受单次 CPU 预算约束。完成队列按通道轮转。只要一个通道退出且没有新任务接续，本次提交就不能再获得额外续跑许可。
- 调度线程在两次授权之间检查就绪任务、定时器、运行期限和宿主工作。需要处理紧急工作时，调度线程设置停止标志并用模式 2 等待剩余任务全部退出，然后才能运行托管回调或修改共享映射。SVC 已推进 PC，缺页和需要串行化的原子指令保持原 PC，在调度线程重试一次。
- [宿主中断桥](../Fiberish.Core/Core/BrowserSchedulerHostBridge.cs) 为续跑检查和外层中断轮询生成同一套掩码。输入就绪和输出已排空始终有效，HTTP RPC 仅在有 I/O 等待者时有效，隧道相关中断仅在服务挂接后有效。调度器按需监听唤醒位。`X86_BrowserRenewalPending` 只读取中断和 JIT 状态。提前到达的 HTTP 完成位保留到等待者注册后再由外层循环消费，在此之前不会阻止纯计算任务续跑。
- `[browser-smp]` 中的 `renewal_advances` 记录模式 3 取回一个结果后仍有任务在途的次数。[Chromium 探针](../tests/browser/smp/probe.cpp) 另用阻塞通道和独立执行计数验证同一提交内的实际续跑。
- [Wasm JIT](../libfibercpu/src/jit/arm_direct_jit.cpp) 按地址空间和执行通道隔离块缓存。每个 Worker 首次编译时按 `WasmJitBatchSlots` 在自己的函数表上保留动态槽，同步安装热点块。未指定时每通道 1,024 个槽，[Android 设备策略](../spec/android/device-v1.json) 指定 4,096。显式设置需启用 `WasmJitBatch=1`，范围为 256 到 32,768。此设置不改变 JS 模块 LRU 容量。清除映射、回收缓存和销毁线程池时解除块与槽的关联。并行路径不共享动态表索引，不使用单线程异步批量安装。Linux 使用 region，Android 沿用设备策略的 exact 配置。
- [Android 启动离线块](../libfibercpu/src/jit/arm_linked_block_cache.cpp) 在构建时用 `--android-boot-block-cache` 链接 8,000 个处理函数。各通道独立检查可执行页、指令和解码槽布局，命中后直接写入本通道的块入口，不占用动态 JIT 槽。未命中时沿用热点编译。共享模式下的访存使用 `SharedFast`，探测失败后从当前指令进入通用访存路径。单核沿用 `Direct`。
- [访存代码生成](../libfibercpu/src/jit/arm_wasm_builder.cpp) 校验 39 位地址、TLB、权限、对齐和整段页边界。并行快路径使用 1/2/4/8 字节 Wasm 原子操作，普通 128 位向量分段传输。慢路径处理非对齐和跨页访问。不满足对齐要求的原子操作交回调度线程。模式切换会清理不兼容的 TLB 标签。
- 满足并行条件并有可运行同伴时，每轮都调度多个 vCPU。单步、跟踪和需要调度线程处理的服务仍遵守原有的执行条件。系统调用性能使用[独立发布的 main 和当前分支](browser-rust-syscalls.md#chrome-对照)对照。
- 当前发布清单由[共享内存审计](../Podish.Browser/scripts/audit_shared_browser.py)校验。SMP 和单核共用 Rust 任务和进程注册表，两者的框架模块清单相同。dual 中 i386 只支持单核，启动 i386 镜像时使用 `?vcpus=1`。未验证 Android 完整启动、Firefox、Safari、托管并行系统调用或高争用应用的加速比。SMP 与 AArch64 热点分析构建互斥。

## 回归记录

- 本机 arm64 的 CTest 共 15 项通过。Node 的单块和批量 Wasm JIT 测试分别在启用与关闭 SMP 的构建中通过。批量测试在调度线程上使用单核运行模式。
- Chrome 最小 CoreCLR 宿主跑完原有 SMP 内存套件。执行池额外检查已提交的 SVC、未提交的缺页、LDAXP/STLXP/CASP 重试、同一物理页重映射后的 JIT 失效和四路竞争 LDADDAL。
- Chrome 完整发布包通过六项 Guest 压力测试。冷文件的 read、mmap、多次写入和 kill 在 AArch64 四核、dual 的 AArch64 三核与 i386 单核、常规 AArch64 单核均通过。dual 包另跑过一次四倍工作量对照，上表仅统计 AArch64 包。

## 128 位原子操作

[ART 的实测热点](android-smp-boot-profile.md#128-位访问在-art-中的用途) 是两个相邻的 64 位值。Browser 在首个对齐的 16 字节原子操作遇到未标记的后备页时请求停轮。所有 Worker 返回后，调度线程按实际 Wasm 地址标记 4 KiB 页并递增代次。各 MMU 再进入并行执行前检查代次，失效旧 TLB。映射可跨两个后备页，填充 TLB 时检查两端。不同 Guest 地址映射到同一 Wasm 地址时共用标记与锁。每个执行池的标记表占 1 MiB，标记保留至池销毁。重用后备内存可能使无关访问继续走慢路径。

[共享访存](../libfibercpu/src/mem/arm_shared_memory.cpp) 在标记页上按 16 字节粒度使用 4096 个分段锁。普通加载、存储、标量读改写和成对原子指令使用同一套锁。跨粒度的普通访问拆分，每次只持一把锁。锁表占 256 KiB。未标记且对齐的页面仍使用原有 TLB 快路径。

[Wasm JIT](../libfibercpu/src/jit/arm_wasm_builder.cpp) 识别相邻的 LDAXP 原值写回 STXP，或 LDXP 丢弃旧值后 STLXP 发布新值，两种形式都要求 CBNZ 检查对应状态并回跳至独占读。保留条件分支的指令计数。快路径检查地址、读写权限、脏页及后备页标记，再尝试最多 8 次 Wasm 原子 CAS。成功后在锁内完成两个 64 位访问，释放锁并清除独占状态。失败则从独占读开始按原指令执行。解释器争锁时短暂自旋后限时等待。未融合序列和 CASP 在已标记页上也能在原 Worker 完成。

[Chrome 探针](../tests/browser/smp/probe.cpp) 覆盖不同 MMU 别名、并发写入及快照一致性、LDADD 与独占循环交错、只读页写故障、重映射和 CASP。诊断构建在退出时按通道报告 `wide_atomics`（因宽访问交回调度线程的次数）、`fused_reads` 和 `fused_writes`（JIT 成功执行的融合序列数），两类计数单位不同。
