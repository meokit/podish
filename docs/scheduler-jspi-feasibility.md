# JSPI 与 CoreCLR Wasm 的 scheduler 边界研究

2026-12-09，承接 [cooperative scheduler overhead](scheduler-cooperative-overhead.md)。
目标是绕开频繁的 managed async 挂起/续调开销，**不是**允许
任意正在执行的 managed/JIT 或 Guest CPU 栈在缺少 runtime
支持时挂起。本轮未改生产 scheduler、GLES transport、Guest ABI、
MMU 或 CoreCLR runtime。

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

[probe](../benchmark/scheduler-browser/jspi/) 用相同 pinned SDK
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
复现（授权独占一次 Chrome，不跑全系统）：

```sh
python3 benchmark/scheduler-browser/jspi/run.py \
  --clang "$CLANG" --chrome "$CHROME" --out "$E/jspi-research"
```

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

## 4. 推荐最小下一阶段：native JSPI + 同步 managed batch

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
