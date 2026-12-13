# Browser Android 13 冷启动与设置页滑动

2026-12-13 以 `b4af05e9` 为基线构建 AArch64 Release。宿主为 Apple M5 Max、64 GiB、macOS arm64，使用无头 Chrome 158.0.8127.108，ANGLE 报告 Apple Metal 3。每轮串行启动独立浏览器、空 OPFS 和临时 Android 数据。镜像由回环 HTTP 服务提供，宿主文件缓存保留。结果适用于这台机器上的本地冷启动，未测公网、持久化设备二次启动或快照恢复。

## 设置页拖动时的渲染瓶颈

**优先查 Guest 产生绘制命令的节奏，以及主 Worker 上的长时间同步工作。** 在相同索引绘制次数下，超过 50 ms 的帧间隔主要多花在首次索引绘制之前。另有三处明显的输入处理停顿，CPU 栈分别指向双核执行轮次、读取进程内存统计、共享文件映射维护。下文各项耗时以毫秒计。

在 `077185e3` 加可选退避的同一 AArch64 Release 发布包上测试，退避开关保持默认关闭。使用上文机器、Android 13、960×540、60 Hz、2 vCPU、WebGPU。每轮先预热 2 次，再在设置列表 x=295、y=436 和 170 之间交替拖动，每次约 1.5 秒，松开后等 700 ms 并截图验证列表变化。帧率为按下到松开之间最终合成的 WebGPU 提交数除以拖动时长。间隔不跨手势。没有测量浏览器实际呈现或触摸到屏幕更新的延迟。

| 组别 | 手势 | 提交 | FPS | 间隔中位数 | P95 | 最长 | 超过 50 ms | 提交后完成回调 P95 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 基线，仅记录提交 | 8 | 330 | 27.36 | 34.19 | 59.36 | 133.58 | 33 / 322 | 0.805 |
| 追踪，记录输入与图形事件 | 8 | 288 | 23.94 | 37.99 | 55.35 | 126.14 | 46 / 280 | 0.815 |
| 追踪后追加三路 CPU 采样 | 6 | 219 | 24.21 | 37.53 | 64.01 | 137.91 | 26 / 213 | 0.820 |

基线和追踪各启动一次新浏览器。追加采样与追踪共用一次启动。插桩和轮次波动会影响结果，只用第一行描述当前帧率。两轮均未记录 SMP JIT 安装失败，保存结果后强制停止临时 Guest，返回码 1。首次诊断在追加 CPU 采样时未找到子目录中的 Worker，修正后完整重跑。失败轮仅在汇总的 `partialRunExample` 单列一处停顿，未混入表格。

![8 次拖动中每次提交前的时间分布](browser-android-settings-evidence/interaction/drags.svg)

### 持续掉帧发生在哪一段

追踪组 280 个间隔中 252 个恰好有 4 次索引绘制，另有 15 个没有、13 个有 8 次。为控制绘制数量，下面只比较 4 次的间隔。每列独立取中位数。首次索引绘制指上一次提交后图形 Worker 首次收到相应命令，期间可以有其他 GLES 工作。窗口缓冲与合成目标使用独立 ID，无法把该绘制唯一对应到某次提交。

| 同一间隔内 4 次索引绘制 | 样本 | 帧间隔 | 至首次索引绘制 | 其后到提交 | 同步 GLES 等待 |
| --- | ---: | ---: | ---: | ---: | ---: |
| 追踪 ≤50 ms | 219 | 37.19 | 14.91 | 21.30 | 4.16 |
| 追踪 >50 ms | 33 | 52.12 | 32.48 | 19.89 | 4.37 |
| 追加采样 ≤50 ms | 178 | 37.28 | 14.21 | 22.71 | 4.31 |
| 追加采样 >50 ms | 17 | 55.64 | 32.44 | 22.74 | 4.49 |

- **输入与显示时钟**。追踪组发出的 699 个触摸包均按顺序、坐标和状态匹配到出队事件。出队延迟中位数 0.08，P95 为 0.71，最大 58.72。主 Worker 取走 671 个显示时钟事件，取走时事件年龄 P95 为 2.40。时钟只保留最新一次，长停顿会合并事件。按下到首次提交的最大值另有 142.37，未计入相邻提交间隔。
- **窗口与合成**。图形 Worker 收到 289 次窗口缓冲完成请求，间隔中位数 39.34，P95 为 57.63。最终合成提交 288 次。进入合成处理到提交的中位数约 0.04。窗口完成、创建 GPU 围栏、合成三类异步请求从发出到主 Worker 取回成功状态的 P95 分别为 1.36、1.14、1.58。未看到最终合成队列长期积压的证据。
- **同步 GLES**。追踪期间共 53,153 次回复等待，累计 1,240.84，折合每提交约 4.31。仅 `GlDrawElements` 就占 556.81，其中图形端调用累计 547.75，内部绘制函数占 544.23。这三项重叠。按所有相邻提交区间裁剪后，主 Worker 同步 GLES 等待占 10.42%，发送围栏等待回复占 0.48%。余下时间包括 Guest 执行、调度、其他服务和未记录的等待，不能全部视为 CPU 工作。

### 百毫秒停顿时主 Worker 在做什么

在追加采样的 6 次手势中，按每个提交间隔内最长的触摸出队空档截取 V8 样本。以下列出所有超过 50 ms 的出队空档。三个空档中图形 Worker 的样本均为 `(idle)`，页面仍每隔约 17–19 ms 发送移动事件。采样按时间加权，包含阻塞。调用栈包含子调用，各项不可相加。

| 手势 | 帧间隔 | 出队空档 | 空档内的调用栈证据 |
| --- | ---: | ---: | --- |
| 1 | 137.91 | 97.56 | [AArch64_RunBrowserRound](../libfibercpu/src/browser_smp.cpp#L389) 叶子样本 89.19，副 vCPU 同窗有 81.59 落在 `(idle)`。该函数涵盖准备、执行与等待副核，尚不能区分具体停点。 |
| 4 | 107.85 | 64.46 | `SysOpenAt` 进入 [GenerateSmaps](../Fiberish.Core/Syscalls/ProcFsManager.cs#L510) 约 59.30，其中 [CountVmaResidentKb](../Fiberish.Core/Syscalls/ProcFsManager.cs#L460) 约 56.29。普通区间按页查询驻留状态。 |
| 5 | 99.97 | 65.89 | [MaybeRunMaintenance](../Fiberish.Core/Memory/AddressSpacePolicy.cs#L73) 约 54.27，其中同步共享文件映射 43.73，[CaptureDirtySharedFilePages](../Fiberish.Core/Memory/VMAManager.cs#L3980) 约 40.73。默认每 5 秒检查一次到期维护，逐映射、逐引擎访问已映射页。 |

整个采样拖动窗口中，主 Worker 动态 Guest Wasm、解释器、离线块的叶子占比分别为 20.74%、14.93%、8.74%。双核轮次函数的叶子占比从全窗口 8.07% 升至长于 50 ms 的提交间隔内 13.04%。图形 Worker 有 95.90% 样本为 `(idle)`，这个数仅描述 Worker，不衡量硬件 GPU 利用率。三次空档的调用栈只适用于这次采样，不能回填基线最长帧的原因。

**后续验证顺序**。先在 `smaps` 生成和定期维护处加调用次数、扫描页数、耗时统计，分别验证驻留页区间统计和减少重复扫描的收益，同时核对 RSS、匿名页去重和脏页写回语义。再拆分双核准备、主核执行、副核模块消息与汇合等待。若要提高持续帧率，需关联 Guest 输入分发、UI 线程、RenderThread 和合成时序，解释为何首批索引绘制常晚一个刷新周期。当前数据仅能锁定时间段。

[各组摘要、符号指纹和空档调用栈](browser-android-settings-evidence/interaction/summary.json) · [815 个逐帧间隔](browser-android-settings-evidence/interaction/intervals.csv) · [追踪脚本](../tests/browser/smp/drag_trace.py) · [分析脚本](../tests/browser/smp/drag_report.py)

### 分层复核与同一手势对照

[分层数据及交叉统计](browser-android-settings-evidence/interaction/layers.json)使用追加采样的 6 次手势，合计 9,046.97 ms、219 次提交。每个 V8 样本按与目标区间重叠的时间加权，按最内层函数只记一次。R2R 基础库函数按最近的 Fiberish 或 Podish 调用者归属。ANGLE 一项是能从调用栈归到 BrowserAngle 的 JS、消息和等待，不含托管图形代码。原生运行时另计。副核与图形 Worker 可同时运行，不与主 Worker 相加。

| 主 Worker | 手势内占比 | 平均 ms/提交 | >50 ms 的间隔内占比 |
| --- | ---: | ---: | ---: |
| CPU 模拟，含 JIT、解释器与 MMU | 58.37% | 24.11 | 49.17% |
| 双核轮次函数自身 | 8.07% | 3.33 | 13.04% |
| C# 内核及其托管库调用 | 9.26% | 3.82 | 13.72% |
| ANGLE 通信与等待 | 13.89% | 5.74 | 10.14% |
| 原生 IRQ 等待与信号 | 3.61% | 1.49 | 5.83% |
| 其余托管代码 | 1.37% | 0.57 | 1.39% |
| 运行时及其他 | 5.43% | 2.24 | 6.72% |

**同一手势中，中等慢帧多花在哪儿**。选恰有 4 次索引绘制的间隔，单列 ≥80 ms 的异常后，采样组有 14 个 >50 且 <80 ms 的间隔，分布在前 3 次手势，分别为 5、8、1 个。先对每次手势内 ≤50 ms 的间隔取均值，再按 5、8、1 加权。下表是均值，不能与上文跨手势中位数直接相减。

| 同一手势内的对照 | 常规间隔 ms | 中等慢帧 ms | 差值 ms |
| --- | ---: | ---: | ---: |
| 提交间隔 | 41.75 | 56.63 | +14.88 |
| 上次提交至首次索引绘制 | 20.60 | 31.46 | +10.86 |
| 其中 CPU 模拟 | 12.09 | 16.31 | +4.22 |
| 其中 IRQ 等待与信号 | 2.57 | 4.96 | +2.39 |
| 其中 C# 内核 | 1.46 | 3.48 | +2.03 |
| 其中双核轮次函数自身 | 1.40 | 2.77 | +1.37 |
| 其中 ANGLE 通信 | 1.52 | 1.55 | +0.03 |

另外用两组事件记录独立检查。追踪组 32 个中等慢帧相对同手势常规间隔平均多 9.72 ms，其中首次索引绘制前多 8.13 ms。整个间隔的同步 GLES 等待只增加 0.16 ms，采样组增加 0.17 ms。首次索引绘制前的 ANGLE 采样与整段 GLES 等待有不同边界。此对照仍受 Guest 负载和时钟相位影响，各层差值不能解释为可直接消除的开销。

#### CPU 模拟和双核

- 主 Worker 归为 CPU 模拟的 5,280.73 ms 中，有 4,487.99 ms 经过单任务执行路径，746.46 ms 经过双核执行路径，其余缺少可识别父栈。两条路径内解释器处理函数分别占 22.66% 和 44.70%。总体解释器处理样本中，整数操作占 41.57%，加载与存储占 29.56%。这是时间占比，无法据此推算指令命中率。下一步按执行路径分别计数解释执行的块、JIT 准入及退出原因，优先查看单任务路径上的高频整数与访存块。
- 双核轮次函数自身的 729.92 ms 中，与副核模拟执行重叠约 323.20 ms，与 [Worker::Resume](../libfibercpu/src/browser_smp.cpp#L278) 重叠约 308.72 ms，与副核空闲重叠约 83.07 ms。其中 81.59 ms 集中在一次停顿。将最长帧单列，其余 25 个慢帧的双核轮次占比为 8.21%。需要单独计时模块接收、通道执行和汇合。
- 现有逐帧 `sleepMs` 只记录 JS 等待。共享控制下实际调用 [X86_BrowserIrqWait](../libfibercpu/src/browser_host_control.cpp#L49)，其 235.40 ms 样本均经过 [scheduler-idle](../Fiberish.Core/Core/KernelScheduler.cs#L1579)。可用 [WaitInterruptProfiled](../Fiberish.Core/Core/BrowserSchedulerHostBridge.cs#L166) 记录超时、返回标志并对齐显示事件。现有数据不能证明漏唤醒。

#### C# 内核

- 26 个 >50 ms 间隔中，内核占 236.81 ms。按调用栈筛出 `GenerateSmaps` 59.45 ms、`MaybeRunMaintenance` 46.93 ms，合计 44.9%。前者可试一次读取内将有序映射页与 VMA 归并，并补未绑定匿名页。应避免为每个 VMA 重扫整个 [页表索引](../Fiberish.Core/Memory/AdaptivePageBindingIndex.cs#L347)。
- [批量枚举](../libfibercpu/src/bindings.cpp#L196) 已返回 Dirty 标志，[脏页扫描](../Fiberish.Core/Memory/VMAManager.cs#L3980) 仍对每页调用 `IsDirty`。建议先验证调度器独占期间映射和脏位是否稳定，再比较复用标志与逐页查询结果，保持多引擎同步和写回语义。
- 全部手势中，[移除 inode](../Fiberish.Core/VFS/Structs.cs#L630)、[查找空闲 FD](../Fiberish.Core/Syscalls/SyscallManager.FileDescriptors.cs#L163) 和[就绪队列排序](../Fiberish.Core/Core/KernelScheduler.Priority.cs#L49) 的内核样本分别为 46.15、44.52、36.60 ms。另有 1,577.87 ms 样本经过 `DispatchIoctl`，其中 1,252.90 ms 已归入 ANGLE 通信，只有 160.87 ms 归入 C# 内核。

#### ANGLE 通信与索引绘制

- 追踪组每提交约 185 次同步 GLES。主 Worker 等待 4.31 ms，图形 Worker 的处理与之重叠约 2.88 ms。差额 1.43 ms 包括消息调度、唤醒等，未覆盖发送前组包。仅合并 9 种连续标量命令的静态估算为每提交少约 26 次往返，对应约 0.17 ms 等待差额，未实测合批收益。必须保留命令顺序、错误查询及借用数据的生命周期。
- 限定相邻两次窗口缓冲完成请求均在同一手势，且中间恰好 4 次 `GlDrawElements`。追踪组 281 组，追加采样 213 组。以图形 Worker 的 `display.gles` 耗时 0.25 ms 为界，全部 494 组均为第 1、4 次慢，第 2、3 次快。这个分组独立于最终提交间隔。

**额外验证定位到顶点属性读回**。同一发布包另开一个浏览器，在本地服务副本的 ANGLE 模块中记录索引调用参数、顶点属性、缓冲复制、提交、映射发起和完成。8 次拖动共 12.024 秒、312 次提交、25.95 FPS。该轮仅用于机制验证，不与基线合并。以下按内部绘制函数起止计时，以 0.25 ms 为界。

| 绘制 | 次数 | 属性 2 最近一次设置 | 调用内读映射次数 | 绘制中位数 ms |
| --- | ---: | --- | ---: | ---: |
| 慢 | 628 | 2 × GL_UNSIGNED_SHORT，未归一化，步长 16 | 628 | 0.900 |
| 快 | 628 | 2 或 4 × GL_FLOAT，步长 20 或 28 | 0 | 0.005 |

628 次慢调用均为三角形绘制，依次出现 `copyBufferToBuffer`、提交、`mapAsync(READ)`、映射完成、返回。每次源偏移都等于属性 2 的偏移，复制大小都符合 `(索引数 × 4 / 6 − 1) × 16 + 4` 字节，且映射对象与复制目标相同。快慢两组索引类型均为无符号短整型。这与 [ANGLE 顶点布局检查](../android/angle-webgpu/0029-pack-webgpu-vertex-buffer-slots.patch#L619) 和 [流式顶点读回](../android/angle-webgpu/0029-pack-webgpu-vertex-buffer-slots.patch#L807) 相符，未直接记录 C++ 条件分支。

读映射累计 518.03 ms，占慢调用内 563.72 ms 的 91.9%，约 **1.66 ms/提交**，已包含在绘制等待内。建议先做针对该属性格式的 GPU 侧转换实验，保留未归一化整数转浮点的数值语义，检查顶点偏移、步长、缓冲更新和画面对照，并同时统计映射次数和整帧时间。1.66 ms 是观测到的等待量，实际收益还需扣除转换和提交开销。

### 消除顶点读回并减少内核页表扫描

[本轮原始统计摘要](browser-android-settings-evidence/optimized-interaction/summary.json)包含各次手势的起止时间、帧数、列表变化量和发布包指纹。以下对照沿用上述设备和启动参数，关闭自适应退避，使用相同镜像和 Chrome。先运行原版，再运行最终版，每次都启动独立浏览器。测试只记录最终提交，冷启动以识别桌面为终点。

| 版本 | 到桌面 s | 提交 / 拖动秒数 | FPS | 间隔中位数 ms | P95 ms | 最长 ms | >50 ms |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 原版 | 123.50 | 317 / 12.029 | 26.35 | 36.28 | 49.74 | 116.84 | 15 / 309 |
| 最终版 | 112.15 | 363 / 12.033 | 30.17 | 32.71 | 50.28 | 68.60 | 18 / 355 |

本轮提交帧率提高 14.5%，8 次拖动各自的提交数全部增加。最长间隔缩短，P95 和超过 50 ms 的间隔占比没有改善。原版在首次进入设置后关闭了任务栏教程，最终版未出现教程。两组均在列表可操作后预热 2 次，再执行上下交替拖动，截图显示相同的列表区段。

每版只有一次冷启动和一组手势。早先同配置原版另一次为 27.36 FPS、P95 59.36 ms。两轮原版之间已存在明显波动。中间版有一轮手势与编译重叠，测得 24.64 FPS，在摘要中单列。所有组都在保存结果后强制停止临时 Guest，返回码 1，未记录 SMP JIT 安装失败。

本机完整同步 ANGLE 依赖时，宿主 Clang 工具下载停滞。实际构建使用项目固定的 ANGLE、Dawn 和 Emscripten 5.0.6，以本机 GN 环境生成编译清单。最终发布时重建了损坏的 R2R Brotli 缓存，39 个框架模块均通过共享内存和压缩文件校验，ANGLE 独立内存检查通过。

**顶点格式转换**。[ANGLE 补丁 0053](../android/angle-webgpu/0053-fetch-uscaled-short2-without-readback.patch) 仅对未归一化的两个无符号短整数、着色器输入为 `vec2` 且布局可直接绑定的属性启用。WebGPU 以 `Unorm16x2` 取数，在用户顶点着色器运行前执行 `round(value * 65535.0)`。属性位置掩码是管线缓存键的一部分。正常归一化数据不做还原，客户端数组、未对齐布局和槽不足时保留原转换路径。[像素测试](../tests/gles/webgpu-godot-wgsl.html) 在同一个缓冲上切换归一化标志，更新数据并测试 12 和 10 字节偏移。旧版在直接绘制检查中触发了读回，新版五次绘制的像素全部匹配。

**图形追踪**。下表比较两次带 ANGLE 后端事件的 8 次拖动。第二轮使用最终版的 ANGLE、脏页优化和中间版的驻留页排序实现。按手势内的全部提交数折算等待。索引绘制等待包含在 GLES 总等待中。

| 指标 | 原版 | 优化过程中的追踪版 |
| --- | ---: | ---: |
| 提交数 / FPS | 312 / 25.95 | 329 / 27.22 |
| 索引绘制次数 | 1,256 | 1,326 |
| 目标格式读映射 / 目标格式绘制 | 628 / 628 | 0 / 662 |
| 目标格式绘制中位数 ms | 0.900 | 0.015 |
| GlDrawElements 同步等待 ms/提交 | 1.866 | 0.086 |
| 全部 GLES 同步等待 ms/提交 | 4.299 | 2.551 |
| 四次索引绘制的间隔中位数 ms | 36.84 | 35.23 |
| 所有间隔 P95 ms | 47.94 | 57.39 |

追踪版 34 个超过 50 ms 的间隔中，25 个包含 8 次索引绘制。全部 28 个包含 8 次绘制的间隔中，26 个紧跟在零次绘制的间隔之后。原版相应组合为 5 / 6。绘制耗时下降后仍需关注长短间隔交替。这里按时间归组，无法直接推算丢弃的帧数。

**内核**。[驻留页统计](../Fiberish.Core/Memory/AdaptivePageBindingIndex.cs#L379) 一次遍历页表，对稀疏页查找所属 VMA，对密集块按 VMA 边界截取位图并计数。只对尚未计满的区域补计未绑定匿名页。早期排序版在满驻留映射上变慢，最终版不再复制和排序每个页地址。宿主 Release 微基准在同一进程交替调用原版和最终版 `GenerateSmaps`，每轮各调用 3 次，取 13 轮每次平均耗时的中位数。每组先核对输出完全一致。此处为宿主 .NET 耗时，不能等比例换算成浏览器帧率。

| 区间数 × 每区间页数 | 每区间驻留页数 | 原版 ms | 位图版 ms |
| --- | ---: | ---: | ---: |
| 256 × 1,024 | 16 | 4.017 | 0.213 |
| 256 × 1,024 | 64 | 8.198 | 0.494 |
| 256 × 64 | 64 | 0.222 | 0.104 |
| 1 × 16,384 | 16,384 | 0.085 | 0.005 |

[脏页捕获](../Fiberish.Core/Memory/VMAManager.cs#L3998) 直接使用批量枚举返回的 Dirty 位。按原分层方法，追踪版追加的 6 次拖动中主 Worker 的 CPU 模拟、双核轮次、C# 内核、ANGLE 通信与等待分别占 60.91%、10.50%、8.93%、9.37%。`CaptureDirtySharedFilePages` 含子调用的样本时间从 46.35 降至 5.36 ms。这两轮未控制维护次数，且新轮未采到 `GenerateSmaps`，不能据此报告单次调用的加速比。追踪版的 R2R 符号重建文件与发布包从开头至代码段末尾的前 `0x13207d1` 字节一致。

### 复现交互追踪

`SITE` 指向发布包的 wwwroot，`IMAGE` 含设备镜像和缓存清单。用同次构建目录中的 `dotnet.native.js.symbols` 解析原生符号。只有合用两个诊断选项才采样图形 Worker 和副 vCPU。按 Worker 的时间原点统一事件时钟，用 CDP NavigationStart 对齐 CPU 采样，剔除手势之间的空档。

```sh
python3 -B tests/browser/smp/android_boot.py "$SITE" "$IMAGE" "$OUT/baseline" --settings
python3 -B tests/browser/smp/android_boot.py "$SITE" "$IMAGE" "$OUT/trace" --settings --trace-stalls --cpu-profile scroll
python3 -B tests/browser/smp/drag_report.py "$OUT/trace"
python3 -B tests/browser/smp/drag_report.py "$OUT/trace" --group profile --symbols "$NATIVE_SYMBOLS" --r2r-symbols "$R2R_SYMBOLS"
```

若没有匹配的托管符号表，省略 `--r2r-symbols`，保留函数编号。本次用同一工具链和保留的链接后 DLL 单独生成符号表。重建文件的数据段及构建标识与实测文件有差异。用 `wasm-objdump -h` 检查后比对文件开头至 Code 段末尾，本次两个文件的前 `0x13205e3` 字节完全一致，包含所有函数编号、类型和代码。其他构建应重新核对段边界。

```bash
OBJ=Podish.Browser/obj/1.5m/aarch64-smp/browser-sync/Release/net12.0
mkdir -p "$OUT/r2r"
pins=()
while IFS= read -r module; do pins+=("--directpinvoke:$module"); done < "$OBJ/R2R/pinvoke-modules.txt"
DOTNET_ROOT="$TC/sdk" "$TC/crossgen-pack/tools/crossgen2" --targetos:browser --targetarch:wasm \
  --obj-format:wasm --composite -O --wasm-debug-info:symbol-map --strip-debug-info --strip-inlining-info \
  "${pins[@]}" -o:"$OUT/r2r/Podish.Browser.r2r.wasm" "$OBJ"/linked/*.dll
R2R_SYMBOLS="$OUT/r2r/Podish.Browser.r2r.symbols"
```

## 双核短服务退避与长帧追踪

在 `077185e3` 后的同一发布包上交叉测试。第一组先开后关，记录输入与 GLES。第二组先关后开，仅保留常规帧统计。每行是新浏览器中的一次冷启动和 8 次拖动。**默认继续使用原策略**。两组测量开销不同，每组内只有一对样本，不能据此判断稳定的启动或帧率收益。

| 轮次 | 策略 | 首帧 s | 桌面 s | 滑动 FPS | 间隔 P95 ms | 并行轮数 | 导航后 100 秒渲染进程 CPU 秒 |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| adaptive1 | 连续探测 | 66.49 | 119.13 | 27.99 | 53.05 | 280,208 | 124.12 |
| control1 | 原策略 | 66.87 | 111.82 | 28.10 | 51.96 | 370,216 | 129.50 |
| control2 | 原策略 | 77.08 | 126.90 | 27.06 | 60.97 | 390,864 | 127.58 |
| adaptive2 | 连续探测 | 68.82 | 118.72 | 28.47 | 51.10 | 260,356 | 126.75 |

两组的全会话并行轮数分别减少 24.3% 和 33.4%。常规组桌面提前 8.18 秒，滑动增加 1.41 FPS，最长帧间隔从 170.43 降至 84.41 ms。追踪组桌面晚了 7.31 秒，滑动减少 0.11 FPS。四轮均未记录 SMP JIT 安装失败。

渲染进程 CPU 秒按导航后第 100 秒两侧的 CDP 进程采样线性插值，包含该渲染进程的多个线程。它衡量固定时段内的 CPU 使用量，不代表相同数量的 Guest 工作。附加 6 次拖动的主 Worker 采样中，`AArch64_RunBrowserRound` 的叶子时间占比从 7.50% 降至 2.98%，该符号包含汇合与调度，不能全部归为纯等待。第一组新策略的网络累计时间多出约 1.20 秒。

### 长帧发生时

- 追踪组共 16 次正式拖动，出现 5 个至少 80 ms 的帧间隔，均在第一次或第三次拖动。4 个超过 100 ms 的间隔中，页面触摸移动的最大间隔为 16.69–18.35 ms，上一帧队列完成回调为 0.68–0.77 ms。同步 GLES 累计等待 4.45–5.06 ms，其中最长连续无同步 GLES 等待时段达 70.80–85.82 ms。更值得追踪的阶段是 Guest 处理输入到产生下一批绘制命令之间，以及异步围栏和线程调度。原先的 241 ms 停顿未记录这些事件，无法追溯确认成因。
- 两轮各执行了 1,347 次 `GlDrawElements`。控制组图形 Worker 的 `display.gles` 累计 642.22 ms，其中原生绘制函数调用到返回占 638.31 ms。实验组对应 658.01 和 654.01 ms。两轮中绑定和参数处理等外围工作合计均约 4 ms，保留了索引缓冲绑定校验。原生调用包括异步等待，不能直接换算为 GPU 时间。

### 实验设计

在 `077185e3` 上增加可选的双核调度策略，使用同一次 AArch64 Release 发布、同一镜像和同一 ANGLE 模块。设备、计时和手势定义见下文。均从空 OPFS 开始。启动测试前核对了发布包的共享内存和独立 ANGLE，测试结束后校验两个通道实际安装了离线块，以及实验组的调度器确实报告 `adaptive_backoff=1`。

- 原策略每 8 个并行轮次统计一次。若至少 5 轮需要调度线程处理服务，且各自最长通道执行时间小于 100 微秒，接下来最多 32 次调度走单任务路径。经过 2 ms 即停止退避并重新尝试并行。
- [实验策略](../Fiberish.Core/Core/BrowserSmpBackoff.cs)保持首次判定和退出上限。仅当刚结束退避后的前两轮都满足上述短服务条件时，提前续用同样的退避。任一轮不满足时，两次探测计入原 8 轮窗口。Guest 仍看到两个 vCPU，长期计算任务沿用并行调度。页面开关为 `adaptiveBackoff=1`，默认关闭。
- [测试工具](../tests/browser/smp/android_settings.py)的 `--trace-stalls` 记录触摸事件发送时间，以及主 Worker 等待和图形 Worker 执行同步 GLES 的起止时间。对同一拖动内相邻提交间隔至少 80 ms 的样本，裁剪跨边界调用后，分别累计两端耗时。两端时间重叠。`quietMs` 表示区间内最长的无此类调用时段。异步上传、围栏、Guest 执行和系统调度仍可能在此期间发生。长帧统计不包含按下到首次提交，首次响应另见 `firstSubmitMs`。
- `--cpu-profile scroll` 另做 6 次拖动，采样主 Worker 的 CPU。第一组的两轮均在 8 次拖动后才导出追踪，再开始附加诊断。导出期间 Guest 仍在执行。汇合次数和单任务调度次数覆盖整次会话，包含导出和收尾。四轮均在保存数据后强制停止临时 Android，返回码为 1。追踪组完成后将 Playwright 逐项导出改为一次 JSON 传输，未改变计时点。

```sh
python3 -B tests/browser/smp/android_boot.py "$SITE" "$IMAGE" "$OUT/adaptive1" --settings --trace-stalls --cpu-profile scroll --adaptive-backoff
python3 -B tests/browser/smp/android_boot.py "$SITE" "$IMAGE" "$OUT/control1" --settings --trace-stalls --cpu-profile scroll
python3 -B tests/browser/smp/android_boot.py "$SITE" "$IMAGE" "$OUT/control2" --settings
python3 -B tests/browser/smp/android_boot.py "$SITE" "$IMAGE" "$OUT/adaptive2" --settings --adaptive-backoff
```

[诊断汇总与长帧明细](browser-android-settings-evidence/backoff/summary.json) · [逐次拖动](browser-android-settings-evidence/backoff/drags.csv)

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
