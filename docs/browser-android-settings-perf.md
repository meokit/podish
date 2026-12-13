# Browser Android 13 冷启动与设置页滑动

2026-12-13 以 `b4af05e9` 为基线构建 AArch64 Release。宿主为 Apple M5 Max、64 GiB、macOS arm64，使用无头 Chrome 158.0.8127.108，ANGLE 报告 Apple Metal 3。每轮串行启动独立浏览器、空 OPFS 和临时 Android 数据。镜像由回环 HTTP 服务提供，宿主文件缓存保留。结果适用于这台机器上的本地冷启动，未测公网、持久化设备二次启动或快照恢复。

## 优化后的复测

在相同基线加上本次运行时修改，重新发布 AArch64 Release。沿用同一台机器、镜像、boot 预取配置、ANGLE 模块、WebGPU 显示和 8 次交替拖动。所有正式轮和下文基线均使用空 OPFS。未调整分辨率、刷新率上限和 JIT 热点阈值。

| 轮次 | WebGPU 首帧 s | 桌面可见 s | 设置滑动 FPS | 帧间隔中位数 / P95 ms | 目录读取数 | 目录扫描累计 s |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 原双核汇总 | 72.95 | 123.56 | 26.05 | 36.52 / 55.92 | 303,031 | 8.81 |
| opt1 双核 | 74.07 | 123.85 | 26.75 | 35.35 / 56.97 | 171,498 | 5.64 |
| opt2 双核 | 70.30 | 114.95 | 26.03 | 35.41 / 54.52 | 166,334 | 5.12 |
| 新双核汇总 | 72.18 | 119.40 | 26.39 | 35.38 / 55.63 | 168,916 | 5.38 |

各汇总行的启动和缓存数据取各轮中位数，FPS 按总提交数除以总拖动时间，帧间隔合并所有手势内样本。基线有三次启动和两次有效滑动测试。新双核两轮均跑完两个场景。

- **目录元数据读取减少 44.3%，扫描累计时间减少 39.0%。** opt1 和 opt2 分别完成了 779、772 次缓存写入。到桌面时待完成写入均为零，校验后的网络字节数与成功写入字节数相同。写入排队和扫描与模拟器并行，计时存在重叠。两轮中网络累计计时分别为 5.14 和 3.56 秒。仍有大量分散的单块需求，只有同一把锁内的请求可共用预算。
- **桌面中位时间缩短 4.16 秒（3.4%），滑动增加 0.34 FPS（1.3%）。** 本轮两次启动相差 8.90 秒，滑动差 0.72 FPS。样本较少，变化落在轮次波动范围内，不能据此承诺稳定提速。两轮均未记录 SMP JIT 安装失败。现场未重现不能证明历史错误均已消除。
- 正式 16 次拖动共 24.062 秒，635 帧。619 个间隔中有 49 个超过 50 ms。**最长停顿增至 241.47 ms**，发生在 opt2 第三次拖动的 T+163.773 至 164.014 秒。前后两帧的队列完成回调分别用时 0.37 和 0.77 ms。对应的全局代码缓存回收记录在 T+167.845 秒。现有数据无法确认这次长停顿的原因。保留全部长帧，未作异常值裁剪。
- 测试在保存数据后强制停止临时 Android。两次双核均返回 1，未测正常关机。修改后的启动耗时取桌面可见时间，本次没有开启详细 kmsg，未复测 init 的启动完成事件。

[优化后汇总、环境和文件指纹](browser-android-settings-evidence/optimized/summary.json) · [逐手势](browser-android-settings-evidence/optimized/drags.csv) · [逐帧](browser-android-settings-evidence/optimized/frames.csv)

### 单核对照

同一优化包用 `--settings --vcpus 1 --cpu-profile scroll` 加测一次，SMP 专用路径不参与。首帧 67.92 秒，桌面 114.55 秒。正式 8 次拖动在 12.072 秒中提交 334 帧，**27.67 FPS**，帧间隔中位数 33.78 ms，P95 为 51.83 ms，最长 118.70 ms。该轮独立于双核汇总，同样在保存后强制停止，返回码 1。

与 opt2 比较，两轮到桌面都写入 772 个对象，均约 808 MB。导航后约 114.5 秒，渲染进程累计 CPU 时间分别为单核 131.62 秒和双核 145.01 秒。单核到桌面前未记录全局代码缓存回收，双核两轮各有 6 和 5 次。单核在附加拖动中仍有 4.39 ms/帧同步 GLES 等待。两个 Worker 分别按调用起点筛选触摸窗口，边界上有一条 GlGetError 计数差。单核绕过并行轮次，同时改变了 JIT 模式下的访存路径和缓存压力。这次对照无法单独归因于调度，也不足以改变设备的双核默认值。

### 同步 GLES 到底在等什么

opt1 的额外 6 次拖动记录了 231 帧。除了主 Worker 发消息后的等待，脚本现在还在图形 Worker 上计量 `display.gles` 调用到 Promise 返回的时间。两个时间窗口分别按各自的开始时刻归入拖动。计时范围重叠，不能相加。图形端执行包括 EGL 上下文绑定、参数处理、ANGLE 和可能的异步等待。

| 操作 | 调用数 | 主 Worker 等待 ms | 图形 Worker 调用 ms |
| --- | ---: | ---: | ---: |
| 全部同步 GLES | 42,850 | 987.15 | 656.43 |
| GlDrawElements | 928 | 434.67 | 428.28 |
| GlDrawArrays | 2,793 | 81.68 | 61.86 |
| GlGetError | 6,285 | 77.15 | 23.75 |

每个提交帧约 186 次同步调用，等待 4.27 ms，图形端调用累计 2.84 ms。两者相差约 1.43 ms/帧，包含调度和唤醒，计时没有覆盖发送前的组包。基线诊断为 4.47 ms/帧，两个诊断轮的命令构成和计时开销存在差异。索引绘制约 98.5% 的等待都落在图形端调用内，下一步应分开测量索引缓冲绑定检查与实际 ANGLE 绘制。主 Worker CPU 采样中，动态 Wasm JIT 占 19.6%，解释器处理函数占 15.1%，其他 Guest CPU/MMU 占 14.9%，其中 `AArch64_RunBrowserRound` 占全部样本时间的 6.1%。Guest 执行仍是重要成本。

### 优化内容和验证

- [镜像读取](../Podish.Browser/frontend/src/image-cache.js)在并行模式下先验证长度和 SHA-256，允许 RAM 可容纳的 TAR 块在 OPFS 写完前交给 Guest。同一会话至多有 8 个异步写入，最多额外保留 8 MiB。达到上限时后续请求等待写入。同一个哈希和大小再次缺失或遇到预加载时，先等待已有写入，再从持久层读回校验。关闭页面可能损失最后几块可选缓存。预加载、关闭 RAM 和串行对照仍等待持久化结果。
- 每把 Web Lock 最多处理 8 笔同一标签页的写入，锁内复用剩余空间下界。释放锁就丢弃估算。需要淘汰时重新盘点，遵守每个请求的保护列表。Node 测试覆盖跨标签预算、写入失败、批次上限和配额压力。另用本机 Chrome 和 Alpine 多块镜像验证了 OPFS 重开、损坏恢复、预加载和离线热读。Android 正式轮保持空缓存。
- [SMP 安装](../libfibercpu/src/jit/arm_direct_jit.cpp)和[同步 JIT 与采样](../libfibercpu/src/jit/wasm_runtime.cpp)在切片前按无符号解释 Wasm32 指针，保留 JS 数值计算的结束地址。[回归测试](../tests/browser/smp/wasm_high_address.test.mjs)直接执行三处 EM_JS，在 2304 MiB 共享内存的 0x81000000 读取同一模块，实际调用导出的函数并检查采样字节。已确认发布 JS 包含无符号转换。基线异常发生时没有保存指针，无法追溯确认这 7 次错误都来自同一原因。
- [GLES 调用方](../Podish.Browser/frontend/public/angle-webgpu-probe.mjs)与[图形 Worker](../Podish.Browser/frontend/public/angle-webgpu-worker.mjs)在准备时共享一个命令槽。同步无载荷命令将参数和三个 EGL 句柄写入槽，只发送数值操作码。收到完成状态后才复用。重建 Worker 会更换槽。原有上传、读取、围栏和跨线程排序保持独立。旧 Worker 未确认支持时沿用完整消息。
- 在 Chrome 里用异步求和函数替换 `display.gles`，保留真实两个 Worker 的消息传递、参数校验和唤醒。每组预热 3,000 次，再交替测量各 10 批，每批 10,000 次。单次往返用时的批次中位数从 9.73 降至 8.52 微秒（下降 12.4%）。该测试隔离通信开销，没有执行 ANGLE 绘制。原始批次见汇总中的 `scalarRoundTripUs`。

## 优化前的基线结果

三次冷启动到 **Launcher 搜索框可见的中位数为 123.56 秒**，首次 WebGPU 通知中位数为 72.95 秒。每轮首帧到桌面仍需 47.30–51.57 秒。用首帧作为结束条件会漏掉约四成等待时间。

| 轮次 | WebGPU 首帧 s | 桌面可见 s | 设置滑动 FPS | 帧间隔中位数 / P95 ms |
| --- | ---: | ---: | ---: | ---: |
| cold1 | 72.95 | 120.25 | 27.00 | 35.38 / 50.08 |
| cold2 | 72.58 | 124.15 | 未测得 | — |
| cold3 | 74.62 | 123.56 | 25.11 | 38.13 / 65.23 |

两次有效测试合计 16 次拖动，24.104 秒内提交 628 帧，**平均 26.05 FPS**。612 个手势内帧间隔的中位数为 36.52 ms，P95 为 55.92 ms，最长 113.28 ms，48 个超过 50 ms。目标 60 FPS 的单帧预算为 16.67 ms。

[桌面](browser-android-settings-evidence/desktop.png) · [进入设置](browser-android-settings-evidence/settings-ready.png) · [向上拖动后](browser-android-settings-evidence/scroll-0.png) · [反向拖动后](browser-android-settings-evidence/scroll-1.png)

另跑一次开启详细日志和 CPU 采样的 bootdiag。首帧 71.73 秒，**init 执行 `sys.boot_completed=1` 动作为 94.61 秒**，桌面可见 115.55 秒。该轮用于确认启动阶段，未纳入正式计时中位数。

cold1 的预热遇到任务栏教程。复查截图后，两次预热全部排除，首次拖动的列表灰度变化为零。cold2 首次上滑后仍在桌面，等候 60 秒超时，保留启动结果。脚本随后延长桌面稳定等待时间，增加限次重试、教程识别及逐次位移检查。以上等待均在记录桌面时间之后。

[各轮配置、CPU、镜像和 SMP 计数](browser-android-settings-evidence/summary.json) · [逐手势数据](browser-android-settings-evidence/drags.csv) · [逐帧提交和队列完成时间](browser-android-settings-evidence/frames.csv)

### 如何计时

- 从导航到测试页开始计时，包含加载运行时、初始化 WebGPU、读取镜像和启动 Guest。首帧取前端 `onFrame` 首次通知，包含最多约 100 ms 的正常轮询延迟。此时画布可能全黑。桌面取第一次识别到 Launcher3 搜索框的截图，大约每 0.5 秒检查一次，加上截图与调度延迟。该里程碑不保证触摸已经可用。
- 详细日志轮单列。解析 Guest kmsg 中 init 实际执行的 `processing action (sys.boot_completed=1) from (...)`。它与直接读 getprop、首帧、Launcher 可见是四种不同的观测。普通 Release 日志级别无法看到这个事件。
- 用产品的 `writeTouch` 上滑打开应用抽屉，点击 Settings，检查标题、搜索栏和列表区域。首次进入可能出现任务栏教程。预热两次后，在 x=295、y=436 与 170 之间交替拖动 8 次，每次约 1.5 秒，松手后等 700 ms 并截图。检查该区域的灰度变化，排除未滚动的手势。输入按 rAF 发送，计帧取独立 ANGLE Worker 在 [WebGPU 合成器](../Podish.Browser/frontend/public/angle-webgpu-display.mjs) 的最终 `queue.submit` 时间。页面和 Worker 时间轴用 `performance.timeOrigin` 对齐。
- FPS 为按下至松开区间内提交数除以实际拖动总秒数。间隔仅在单次拖动内计算，包含首帧等待的影响体现在 FPS 中。统计排除预热、截图、两次手势之间的惯性和附加诊断。提交数可能包含重复画面，不能直接当作物理屏幕去重帧数。队列完成时间包括 GPU 排队和 JS 回调，不包含提交前的指令模拟、绘制和跨 Worker 往返。
- 测试结束主动请求 Stop，Browser 调用 `ForceStop`。cold3 收尾记录主任务仍在等待系统调用，强制停止返回码为 1。测试在停止前保存指标，随后等待终止包并读取 SMP 计数，未验证 Android 正常关机。

## 基线瓶颈分析

### 启动期间主 Worker 的时间分配

单独诊断轮从启动后 10 秒起，对调度者 Worker 采样 20.08 秒，共 13,737 个样本。按时间加权，离线块执行占 26.1%，解释器处理函数占 22.9%，动态 Wasm JIT 执行占 6.0%，其他 Guest CPU/MMU 占 15.2%。其中 `AArch64_RunBrowserRound` 和 `RunArm<true>` 的叶子样本分别占 5.49% 和 5.27%。JIT 生成与缓存管理占 0.3%，这个值不含后端编译线程。这里的百分比覆盖采样窗口的主 Worker，无法代表整机或整段开机时间。

**开机优先检查仍在解释执行的高频路径和并行轮次开销。** 离线块占比高说明它承担了较多执行工作，不能把这部分直接算作可消除的开销。三轮正式测试到桌面前都发生了 6–7 次全局代码缓存回收，累计释放约 302–354 MiB。建议对照测量回收后的重解码与重编译次数，再决定是否增加预算。cold1 和 cold3 退出时两个通道累计分别报告 762,052 和 744,638 次离线安装，跨通道模板复用分别为 756,043 和 733,348 次。这些全会话计数含滑动和停止，不能换算成启动命中率。

### 设置页的跨线程等待

合并正式数据，最终合成提交到队列完成回调的中位耗时 **0.71 ms**，P95 约 0.805 ms。与约 36.5 ms 的帧间隔相比，最终提交后的等待只占很小一部分。前面的绘制、CPU 模拟和同步调用仍需计入。

附加 6 次拖动单独开启 CPU 和 GLES 计时，9.04 秒内提交 209 帧，23.12 FPS，不计入正式成绩。仅统计触摸窗口内开始的 [同步 GLES 回复等待](../Podish.Browser/frontend/public/angle-webgpu-probe.mjs)，共 39,332 次、933.48 ms，按提交数折算为 **188 次、4.47 ms/帧**。其中 `GlDrawElements` 849 次、379.51 ms，占同步等待时间的 40.7%。`GlGetError` 5,687 次、76.13 ms，调用多但耗时低于绘制命令。测量从发出消息之后开始，包含对端执行和线程调度，未分离纯传输开销。

同轮主 Worker 时间采样包含手势间停顿，动态 Wasm JIT 执行占 17.4%，其他 Guest CPU/MMU 16.7%，解释器 12.5%，离线块 8.3%，JS 互操作 11.9%（其中 `waitForSharedStatus` 占整个窗口的 9.5%）。IRQ 等待占 14.4%，含自然空闲。上述比例和单独计时存在重叠。**滑动优先拆解绘制命令的排队与执行时长**，再测试批量提交无需同步返回的状态设置命令。即便忽略全部同步等待，当前数据也不足以支持只靠这一项达到 60 FPS。

### 检查 SMP 模块安装异常

cold3 在 T+144.60–151.20 秒记录了 7 次 `[WasmJIT] SMP install failed`，模块头为全零或全 FF，均早于正式拖动。两次有效轮的成绩分别保留。无法据此认定这 7 次错误导致帧率差异。

[InstallBrowserModule](../libfibercpu/src/jit/arm_direct_jit.cpp) 使用 `HEAPU8.slice(ptr, ptr + len)`，基线发布 JS 保留该表达式。可疑点为 Wasm i32 指针高位。单独在 2304 MiB 共享 Wasm 内存中把有效模块头写到 `0x81000000`，以有符号索引切片得到全零，以无符号索引切片可通过模块验证。真实故障未记录 ptr 和堆长，仍需捕获失败现场验证。上文复测使用修正后的运行时。

### 镜像缓存的目录遍历

三轮冷启动到桌面需传输 318–327 MB gzip 块，取回 806–824 MB 未压缩数据（含元数据）。压缩包无回退，预取命中 200–211 次，含顺序预取。累计网络计时 3.37–3.43 秒。三轮均无 RAM 淘汰，可复核冷启动缓存计数。

[OPFS 写入](../Podish.Browser/frontend/src/image-cache.js)每次在锁内调用 `entries`，根据文件时间排序、计算已用空间，按需淘汰。cold1 插入 770 个新对象，遍历了 296,065 个已有文件，正好是 0 到 769 的和。三个样本的目录遍历累计 8.64–9.60 秒，实际写入累计 1.39–1.45 秒。累计计时可能与其他工作重叠，不能直接从启动时间扣减。上文复测已在同一把锁内批量处理并发写入。

## 复现

使用 [Browser 工具链](browser-shared-toolchain.md) 和 [.github/workflows/android-browser.yml](../.github/workflows/android-browser.yml) 的发布流程，构建时启用 `--guest-arch aarch64 --android-boot-block-cache --webgpu-hal-dir "$HAL"`，并放入独立 `wwwroot/angle-webgpu` 模块。本机用 NDK r27c、Mesa 26.2.7 头文件和本地 Android 13 HWC 头文件构建 Guest 库，复用本机已有的独立 ANGLE 模块。已检查生成的 GLES 清单和共享内存 ABI，未重建 ANGLE 源码。镜像、模块和符号表 SHA-256 见汇总。

测试需要 Python Playwright、Pillow 和本机 Chrome。`SITE` 指向发布目录的 wwwroot，`IMAGE` 指向可写的测试镜像副本，`OUT` 为结果父目录。使用与本次相同的单层 Android 13 镜像、英文浅色主题、Pocket 13 横屏布局。其他布局需要调整图标位置和截图判断。已有带 gzip pack 和 boot 预取配置的 sidecar 时可跳过前三条命令。

```sh
python3 -B Podish.Browser/scripts/build_image_cache_manifest.py "$IMAGE/image.json" --gzip-pack
python3 -B tests/browser/smp/android_boot.py "$SITE" "$IMAGE" "$OUT/train" --optimized --boot-log
python3 -B Podish.Browser/scripts/add_image_prefetch_profile.py "$IMAGE/image-cache.json" "$OUT/train/image-cache-stats.json" boot

python3 -B tests/browser/smp/android_boot.py "$SITE" "$IMAGE" "$OUT/cold" --settings
python3 -B tests/browser/smp/android_boot.py "$SITE" "$IMAGE" "$OUT/repeat" --settings --cpu-profile scroll
python3 -B tests/browser/smp/android_boot.py "$SITE" "$IMAGE" "$OUT/solo" --settings --vcpus 1 --cpu-profile scroll
python3 -B tests/browser/smp/android_boot.py "$SITE" "$IMAGE" "$OUT/diag" --optimized --boot-log --cpu-profile boot
python3 -B tests/android/summarize-browser-cpu-profile.py --symbols "$SYMBOLS" "$OUT/diag/boot.cpuprofile" "$OUT/repeat/scroll.cpuprofile"
```

`SYMBOLS` 使用同一次发布的 `wasm/for-publish/dotnet.native.js.symbols`。原来的软件显示对照命令继续可用。`--optimized` 只测启动，`--settings` 包含同一优化配置和启动测量。运行时不改产品默认值。测试页和脚本使用以下组合。

| 项目 | 双核设置 |
| --- | --- |
| 设备 | 2 vCPU、1536 MiB、960×540、120 dpi、60 FPS 上限 |
| CPU | 1.5m、exact JIT、热点阈值 2048、独占批量 JIT 4096 槽、并行 JIT、8K 离线块 |
| 缓存 | 本地和跨通道模块复用、Worker 离线块、共享解码模板、按 arena 回收，64 MiB / 384 MiB 预算 |
| 镜像 | OPFS、1024 MiB RAM 上限、并行按需访问、gzip pack、128 块 boot 预取配置 |
| 显示 | 强制 WebGPU，初始化失败即报错。使用测试服务为返回的 JS 添加计时，保留原始发布文件 |

回归测试使用 Node 22 和 Python Playwright。最后一条命令需要一份至少包含三个块的 Alpine 测试镜像。

```sh
node --test tests/browser/smp/wasm_high_address.test.mjs Podish.Browser/frontend/test/*.test.*
python3 -B -m unittest discover -s tests/browser/smp -p 'test_*.py'
python3 -B Podish.Browser/frontend/test/image-cache-browser.py "$ALPINE_STORE" --channel chrome
```

全量预下载会关闭 [并行按需预取](../Podish.Browser/frontend/src/image-cache.js)，因此选按需模式。未使用会替换正常 JIT 或与 SMP 互斥的训练构建。未做逐个开关的消融对照，不能从这一组数据推导每项优化的提速。
