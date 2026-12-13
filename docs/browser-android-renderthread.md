# Browser Android Settings 滑动时的 RenderThread

两轮独立诊断中，Settings 的 RenderThread 每次最终合成提交执行约 106 万条 AArch64 指令。
最常见的工作是遍历渲染节点并重放显示列表。还有大量时间发生在 futex 系统调用退出至重新运行之间。
要解释掉帧，需分别度量这两项。

## 线程时间线

沿用[容量实验](browser-dispatch-study.md)的 Android 13、WebGPU、双 vCPU 和 2048 热点阈值。
先跑每核 4096 槽位，再跑 1024。每轮预热两次后，取八次普通拖动的按下至松开窗口。
两轮各一次启动，另六次带 V8 采样的拖动在[分轮汇总](../tests/browser/dispatch-study/render-thread.csv)中单列为 profile。
诊断版有额外计时、栈采样和日志开销，不能用这两轮比较配置优劣。

用 PR_SET_NAME 识别同一地址空间内的 ndroid.settings 和 RenderThread，
以线程对应的原生引擎和地址空间同时匹配。其他进程的 RenderThread 和 SurfaceFlinger 不计入。
时间单位为每次最终 WebGPU 合成提交的毫秒，两轮分别记录 341 和 322 次提交。
没有将某个窗口缓冲与某次最终提交强行配对。

| 每核槽位 | 手势时长 / 提交 | 线程执行 | GLES 调用后空档 | 其中同步回复等待 | WAIT_BITSET 后空档 |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 4096 | 35.39 | 9.12 | 3.12 | 1.29 | 20.51 |
| 1024 | 37.41 | 9.47 | 3.16 | 1.27 | 21.32 |

- 在线程每次进入和离开 [AArch64 Run 或 RunCooperative](../libfibercpu/src/aarch64_engine.cpp) 时记录时钟与执行指令数。执行时长包含运行时开销及可能的宿主抢占。它是线程运行窗口的墙钟时间，不能当作精确 CPU 周期。
- 调用后空档从系统调用退出模拟器计到该线程下次进入，包含内核处理、阻塞和调度。各段均裁剪到手势窗口。表中省略其他系统调用与轮次交接。用 [PG_IOCTL](../graphics/guest/transport.h) 操作号和时间区间匹配主 Worker 的[同步回复等待](../tests/browser/smp/android_settings.py)，只计重叠部分。回复等待已包含在 GLES 空档内。
- 每提交约 91 次 [GLES 设备调用](../graphics/guest/transport.c)，其中约 22 次 glVertexAttribPointer、9 次 glDrawArrays 和 4 次 glDrawElements。4096 轮该线程匹配的同步回复等待约 1.29 ms，主 Worker 所有调用者合计约 2.55 ms。

## 执行时在做什么

沿用[块入口采样](browser-dispatch-study.md#browser-aarch64-jit-coverage)，平均每 4096 次观察随机采样一次。
每条样本附带独立时间戳、当前块 PC、16 字节对齐指令片段和最多 17 层 x29 帧链。
将指令与本次镜像和 HAL 的 ELF 可执行段匹配，同一个页对齐加载基址至少有两处独立匹配，
并排除指令冲突。用 ELF 和 .gnu_debugdata 中有大小的函数符号定位，返回地址前一条指令须为 BL 或 BLR 才计入父栈。
深栈截断、内联、同址符号及省略帧指针都会限制归因。

两轮分别取得 7379 和 6852 个线程块入口，libhwui.so 叶子占 84.8% 和 84.9%。
依次匹配节点绘制、flush、交换缓冲和树准备的调用栈，首个匹配决定分类，每条只记一次。以下均为样本百分比，不能直接换算成 CPU 时间。

| 每核槽位 | 节点绘制和显示列表 | Skia flush | 交换和取还缓冲 | 树准备 | 其他 |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 4096 | 57.4 | 16.8 | 8.4 | 12.2 | 5.3 |
| 1024 | 56.8 | 17.4 | 8.6 | 12.3 | 4.9 |

节点绘制看 DisplayListData::draw 或 RenderNodeDrawable::drawContent、forceDraw，
可见 SkCanvas 状态恢复、矩阵拼接及矩形映射。GrDrawingManager::flush 一路有
skgpu::KeyBuilder::addBits 等生成绘制状态键的工作。树准备包括 RenderNode::prepareTreeImpl 和有效图层类型判断。
交换路径可见 eglSwapBuffers、Surface::queueBuffer 和 dequeueBuffer。

| 每核槽位 | 动态 JIT | 离线块 | 解释器 |
| ---: | ---: | ---: | ---: |
| 4096 | 69.6 | 16.7 | 13.7 |
| 1024 | 68.6 | 17.2 | 14.1 |

两轮解释器入口中仅 42 / 1013 和 54 / 968 的热点计数为零。正计数既可能来自冷块，也可能来自被重新计数的块。

## 下一步追踪两处等待

用本线程的 glDrawArrays 或 glDrawElements 和
[PG_FINISH_ANDROID_BUFFER](../graphics/guest/android-window.c) 标记绘制及窗口完成。
4096 轮从绘制至窗口完成前累计约 9.99 ms/提交的 WAIT_BITSET 后空档，
从发出完成请求到下一次绘制前约 10.52 ms/提交。1024 轮对应为 11.53 和 9.80 ms/提交。
前一阶段两轮分别有 192 和 203 段超过 5 ms，
这 395 段空档之前的最后一个 GLES 操作均为 glGetError，
且接下来九次以内的模拟器运行就发出窗口完成请求。glGetError 在此仅作为时序标记。

应在 futex 入口补采等待地址和调用栈，关联唤醒者、超时、进入就绪队列与实际再次执行的时间，
再与[窗口入队和下一缓冲获取](../graphics/guest/egl.c)关联。现有记录不能区分等待工作、
同步依赖和调度延迟，也不能把这些空档归给 GPU 或当作可全部消除的成本。
