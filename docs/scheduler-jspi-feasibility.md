# JSPI 与 CoreCLR Wasm 的 scheduler 边界研究

2026-12-09，承接 [cooperative scheduler overhead](scheduler-cooperative-overhead.md)。
目标是绕开频繁的 managed async 挂起/续调开销，**不是**允许
任意正在执行的 managed/JIT 或 Guest CPU 栈在缺少 runtime
支持时挂起。本轮未改生产 scheduler、GLES transport、Guest ABI、
MMU 或 CoreCLR runtime。

2026-12-12，Browser CPU 调度切换至同步 RunSlice。以下研究记录涵盖
曾验证的 JSPI 方案。独立 ANGLE WebGPU 模块仍使用 JSPI。

## 1. 延迟来源：本地 pinned runtime 的证据

主线当前 SDK `12.0.100-alpha.1.26604.107`，链接产物
`dotnet.native.phlsxhouzo.js` SHA256
`33ff507db540e500add126b6055bf7ed4faddca88768bc9e9e897aaec83bc08a`，
其中 runtime gitHash
`2c710a85cf2a12e36008753b80ec6f6029294193`。
实际发布的 JS glue 中，`_SystemJS_ScheduleBackgroundJob` 使用
`safeSetTimeout(..., 0)` 在下一轮调用
`_SystemJS_ExecuteBackgroundJobCallback`；`safeSetTimeout`
底层为 JS setTimeout。这是 runtime background job 的具体调度
机制，不是假定所有 C# async 都这样实现。

8 CPU task yield 的 JS timer p50=6.025ms，managed 完整 await
p50=12.075ms，差值 p50=6.050ms（15 次，独立复验）。
无真实 host 工作、只有 queueMicrotask 完成的 1-task
ioctl arm 仍为 5.804ms/call，1000 次 idle 共 5.690s。
另有 7 次正式 repeats、无 GPU。与 runtime timer 路径表现相符；
目前未在 runtime 内逐次 trace background job，故不能断言
每次等待都由这一入口独自造成。区分 continuation 开销及
JS 调度等待，不能把 6ms 计成恢复 C# 栈执行的 CPU cycles。

## 2. 原生 JSPI 的独立微基准

原探针使用同一套 pinned SDK
内的 Clang 编译纯标量 C 循环为 standalone wasm32。无 CoreCLR、
对象引用、Guest、WebGPU、共享内存或可重入调用，只有一个
Wasm 计算；`WebAssembly.promising` export 调用一个
`WebAssembly.Suspending` import，循环逐次独立等待。
同一 dedicated Worker、同一操作 JS loop await vs JSPI
stack suspension；每种 7 次随机交错，预热 16 次，逐 trial
核对整数 checksum。单独一套 headless Chrome 158.0.8127.108。
每次 JSPI 位于独立非重入 native computation；没有挂起
CoreCLR managed stack，也没有尝试破坏 GC 或内存隔离。

| host wait primitive | 每 trial waits | JS await µs/wait median (min–max) | native JSPI µs/wait median (min–max) |
|---|---:|---:|---:|
| queueMicrotask | 10000 | 0.370 (0.240–0.790) | 0.440 (0.320–0.640) |
| MessageChannel | 1000 | 3.000 (1.700–3.400) | 2.000 (1.800–4.700) |
| setTimeout(0) | 64 | 5584 (5434–5633) | 5598 (5480–5714) |

42/42 checksum PASS。此为整批平均 µs/wait、跨 7 trials
median/range，非单次延迟 p99。简化 standalone Worker 的
MessageChannel/JSPI 结果是低负载边界的参考；与 managed
完整 scheduler 不同环境/工作量，**不能**把其差值解释为
可直接获得的 Podish FPS 或声称 JSPI 比 JS await 本身更快。
JSPI 对 timer clamp 没有魔法：仍约 5.6ms。纯 microtask
链也不能替代真实 host event-loop turn。

原始证据：scheduler overhead 同一外部目录的 `jspi-research/`
（environment、rows、summary、compiled fixture）。
Wasm SHA256
`116a98b48647b8e2f7bdb1680f759151b0625470d9af6a17a8d728c9ebaf346d`。

## 3. C# 能否直接使用 JSPI？

应区分三个层次：

1. Wasm VM 的 JSPI 保存/恢复 Wasm 执行 continuation；
   `promising` entry 对应标记 `Suspending` import。两者之间
   不能存在阻碍 suspension 的普通 JS frame；JSPI 不修改
   C# compiler / IL，也不等于把 `Task` 自动变为 Wasm stack。
   见 [JSPI overview](https://github.com/WebAssembly/js-promise-integration/blob/main/proposals/js-promise-integration/Overview.md)。
2. CoreCLR 的 managed code 与 native C code 共用 Wasm
   **linear-memory data stack**。Safepoint、GC roots、
   managed/native transition frames 和 thread state 均是 CLR
   自身的 ABI，不能由 Wasm VM 的执行栈切换自动维护。
   见 [CoreCLR Wasm ABI](https://github.com/dotnet/runtime/blob/main/docs/design/coreclr/botr/clr-abi.md)
   和 [CLR threading/GC](https://github.com/dotnet/runtime/blob/main/docs/design/coreclr/botr/threading.md)。
3. .NET 的 `RuntimeAsync` 是另一条 runtime-managed
   continuation 路线，非 JSPI。上游在浏览器 CoreCLR
   runtime-async 资格仍有特定限制和未完成工作：
   [.NET runtime release notes](https://github.com/dotnet/core/blob/main/release-notes/11.0/preview/preview1/runtime.md)、
   [browser RuntimeAsync tracking](https://github.com/dotnet/runtime/issues/132311)。
   当前 pinned BrowserWasmApp.CoreCLR.targets 未暴露
   任意 managed JSPI suspend 的配置。我没有找到可受支持地将
   普通 C# 同步方法跨 Promise 挂起并在挂起期间运行同 runtime
   任意其他 managed 工作的公开入口。需要 runtime 级证明，
   不能用原生 C++ ANGLE probe PASS 代替。

如果整个 C# scheduler 在 EGL/GLES 调用上直接同步挂起，
即使浏览器 JS event loop 能运行，其他 Guest task 也不会
自动执行；那只是把这条 scheduler 调用一起挂起。
在挂起点安全运行另一 managed activation 还要解决
stack/GC/exception/TLS/thread states 以及 native resource
lifetime 等契约。单 vCPU 并不取消这些要求。

## 4. 当时的候选架构

先保留 Podish managed scheduler 的状态所有权和同步执行
hot path，改变外围驱动而不是任意堆栈：

```text
JS event loop
  ├─ synchronous managed RunBatch(bounded CPU slices)
  │    ├─ dispatch guest; ordinary syscall completed inline
  │    ├─ pending host ioctl stores checked request + owner lease
  │    └─ return at a complete slice boundary, no managed frame parked
  ├─ drain/start allowed ANGLE JSPI native operation
  │    └─ Promise resolution → queue checked completion
  ├─ real host turn / idle IRQ
  └─ synchronous managed RunBatch → owner retires completion → ready task
```

The outer JS orchestration 可以普通 JS await/promise、或 native
JSPI loop（后者不自动更快）。关键是多个 Guest 调度 slice
内部不出现 managed async pump continuation。真实可能挂起的
ANGLE 仍走已资格认证 native JSPI，只有当合法 host operation
实际完成才进入 owned completion。保持 context ordering、
停止/drain、generation/file/lease 校验、device loss，
缺乏确认时保守 fallback。不能在任意 managed call 正执行时
重入 scheduler；同时仍需在 CPU runnable 情况保证 host event
turn，不能只轮 microtask 或靠无限 busy wait。

先对相同 guest 实验三臂：原同步 Run、现 cooperative async、
新的 opt-in JS-driven synchronous batches。仅以真实 AArch64
CPU 固定 workload、ready latency、真正 host pending/async
completion 与原 idle IRQ 的对照证明它有效，再进入 ANGLE。
本报告中的 native JSPI 独立 microprobe 不等于这一路线
已经实现或验收。若目标最终是通用 C# stackful JSPI，
应另开 CoreCLR runtime/compiler 研究，先有明确受支持的
挂起与 GC 所有权模型，且不得直接替换现生产运行方式。

## 5. 独占 owner 的栈挂起原型

一个 managed await 通过 `WebAssembly.promising` 进入原生入口，再调用已注册
的 reverse P/Invoke，恢复容器的 ExecutionContext。Guest 完成一个调度步后，
原生代码比较共享内存中的 ready 和 received 序号。如果对应回执已发出，
`WebAssembly.Suspending` 导入等待该条 JS 消息。恢复后，原生代码清除挂起标记，
校验 ticket 再安装模块。

挂起期间只有 JS 编译回执处理可运行。普通 managed 请求和已知的 CoreCLR
timer、background、finalizer 回调延后，其他 interop 以及线性内存栈分配入口
拒绝重入。原生入口返回后才排空延后的回调。若挂起的入口发生 trap，丢弃
整个 owner Worker。

在同一套 CoreCLR R2R runtime 和共享内存上，原探针在 256 次挂起中核对
了 stackalloc canary、managed 引用和 owner 线程 ID，包含 16 次
`GC.Collect`，总耗时 3.475 ms。Chrome 158 预热后的 9 组测试均通过
校验。

| 操作 | 每组次数 | 每次耗时中位数 | 最小–最大 |
| --- | ---: | ---: | ---: |
| JS → 原生 Wasm → JS 空调用 | 500,000 | 1.78 ns | 1.62–4.80 ns |
| JS → 原生 Wasm → managed UCO → JS 空调用 | 500,000 | 8.74 ns | 8.61–10.76 ns |
| 带校验的 managed 循环，同步导入 | 4,096 | 0.867 µs | 0.835–1.199 µs |
| 同样的循环，等待 MessageChannel 回执并通过 JSPI 挂起 | 4,096 | 2.443 µs | 2.267–3.352 µs |

两个带校验循环相差 1.576 µs/次，其中包含真实消息投递。空调用反映的是
精简边界的成本。

## 6. 退出再进入与栈挂起的对照

两个方案使用同一个 CoreCLR Release build，在 Apple M5 Max 的 Chrome
158 Worker 里执行相同的回执操作，每种操作测试两轮，每轮 20 组配对。

| 回执 | 同步退出/重进（µs/次） | JSPI（µs/次） | 配对差值（µs/次） |
| --- | ---: | ---: | ---: |
| 已解决的 Promise | 1.038–1.048 | 0.086–0.087 | 0.952–0.961 |
| MessageChannel | 2.286–2.357 | 1.152–1.185 | 1.142–1.154 |

这些是配对微基准的中位数。以每 8 ms 一次同类切换估算，RunSlice 每秒
多花约 0.12–0.14 ms。真实 Android 启动和计算负载的交错测试没有显示
稳定的 JSPI 优势。Browser 因此采用同步 RunSlice，保留异步 JIT 编译
Worker、共享内存 IRQ 和同步等待。

本地原始数据位于忽略的 `artifacts/scheduler-boundary/` 和
`artifacts/chrome-run-slice/`。将来如果重新研究 CPU 调度的栈挂起，
应验证目标浏览器的 CLR 栈、GC、线性内存重入和宿主回调约束，并与相同
唤醒策略下的真实负载对照。
