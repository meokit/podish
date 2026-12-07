# Browser runnable 调度期间的 SAB IRQ dispatch 修复

基线：`e2e90ed3`；范围仅限 Browser scheduler host bridge、前端 output drain 和回归测试。Android 图形栈、ANGLE/WebGPU 资产、guest runtime、签名 APK 均不作修改。本报告区分调度器合成验证、Browser lifecycle 校验与游戏的实际视觉/输入证据；不评定完整 gameplay 或 FPS。

## 根因与修复边界

前端 Canvas 触控处理将 `EVENT_TOUCH`（8 字节头 + 5 字节 payload，共 13 字节，SAB ring 对齐占 16 字节）写入 input ring，再设置 `IRQ_INPUT_READY`。此前 Round-2 实验中，单次 down/up 写入成功，readable 从 16 增至 32，但没有 worker 读包，SPD 仍停在入口。

- `KernelScheduler.Run` 原先每轮只执行 `PollHttpRpc`；其余 IRQ 由 `BrowserSchedulerHostBridge.WaitForEvent` 消费。后者只有 runnable queue 和 ingress event queue 均无工作时才进入。持续渲染的 guest 可以一直不进入该分支。
- 修复：每轮 timer advance 后、事件队列 drain 和 guest slice 前，Browser 非阻塞地 poll input ready、output drained，以及已有 HTTP waiter 时的 HTTP completion；共享原有 `ProcessInterrupts` 分发函数。空闲 wait、timer、scheduler-wake 的处理保持原有路径，未注册 waiter 的 HTTP 位也不被运行态 poll 抢先清除。Native 默认不执行该 poll。
- SAB IRQ 是合并的位，不是 packet count。每类 dispatch/flush 保留原有 128 包预算；若取满预算，重新设置该类位，使剩余包下一轮继续，避免一次信号被大批量消费后剩余包滞留。若输出 ring 仍满、flush 未取满，不自行循环等待，而由下一次 page 端实际 drain 发信号。
- 另确认 page drain 之前只对 `EVENT_OUTPUT_BYTES` 设置 `drainedAny`。仅出现 control packet 时，其释放的 ring 容量没有通知 worker；修复为所有实际取出的 output packet 都计入 drain，不改变 callback 分流。

## 输入链路与公平性审核

`worker-client.js` 的 Canvas down/up（含 pointer capture、cancel、backpressure）→ SAB ring + Atomics IRQ → `BrowserSabInterop.PollPacketInto` / `BrowserEventDispatcher.DispatchQueue` → `BrowserExports` 的 touch handler（校验 5 字节 payload）→ `VirtualConsoleInput.PublishTouch` → `KernelScheduler.RunIngress` → `EvdevInode.PublishTouch` → 每个打开的 evdev 客户端队列、`DataAvailable` 与 async/poll read 通知。

worker 上的调度器和 dispatch 同线程；输入通过 SAB/Atomics，不依赖阻塞中的 worker JS event loop 执行普通 `postMessage`。`RunIngress` 在 scheduler owner 上直接执行、跨线程才入队。运行态 poll 位于 `DrainEventsWithBudget` 之前，有 runnable work 时普通 ingress 每轮仍限 64 项（现有 `RunQueueDrainEventBudget`）；guest slice 仍使用既有 Browser AArch64 instruction limit 和 foreground burst 机制。Evdev 已有独立每 open queue、read/poll readiness 通知，continuation 走现有 scheduler 唤醒/foreground urgent 规则。未因本次缺乏读包的现象额外修改 evdev、优先级或调度预算。

## TDD

`Fiberish.Tests/Core/BrowserSchedulerIrqTests.cs` 在 Native Release 通过 internal Run overload 打开与 Browser 相同的运行态 poll 分支，mock SAB 用 take-mask 清位语义；始终 runnable 的 task 在首 slice 写入两个 IRQ，随后连续 yield 四次，不依赖 producer 再次 signal。测试不是直接调用 dispatch helper，而是实际驱动 scheduler.Run。

先仅引入测试入口、保留 `PollHttpRpc` 的前修复代码，实际执行测试（`tdd-red.log` / `tdd-red.exit=1`）：

| 场景 | 首次后续 slice 预期 input/output | 实际（修复前） |
|---|---:|---:|
| 1 包 | (1, 1) | (0, 0) |
| 257 包、合并 IRQ | (128, 128) | (0, 0) |

2 fail、0 pass（并非编译失败）。修复后增补逐 slice 预算与未抢占 timer/wake/HTTP 位断言，`tdd-green.log` / `tdd-green.exit=0`：2 pass、0 fail；257 包分别在三轮累计 128、256、257，第四轮保持 257。

另用实际 `createPodishWorkerClient` 的 mock Worker/共享 SAB 测试 control-only output drain（`worker-output-irq.test.js`）。同一测试分别用于原始前端源码与修复版：前者 SIG bit 实测 0（预期 4），后者 1 pass（`output-control-red.log` / `output-control-green.log`）。

## 全量回归

使用 .NET 12 SDK `12.0.100-alpha.1.26604.107`，原生双 guest 默认配置，Release（在外部独立 source copy 中构建；log 和 exit code 均保存）。所有要求的套件均 exit 0。

| 套件 | 通过 | 失败 | 跳过 |
|---|---:|---:|---:|
| Fiberish.SilkFS.Tests | 14 | 0 | 0 |
| Podish.Wayland.Tests | 49 | 0 | 0 |
| Podish.Pulse.Tests | 53 | 0 | 0 |
| Fiberish.X86.Tests | 3277 | 0 | 0 |
| Fiberish.Tests | 2615 | 0 | 1 |
| Python tests/android | 26 | 0 | 0 |
| Python tests/android/games | 28 | 0 | 0 |
| Python tests/gles | 17 | 0 | 0 |
| Node android-device-config | 7 | 0 | 0 |
| Node worker-output-irq | 1 | 0 | 0 |

另 `node tests/android/browser-touch-queue.mjs` exit 0：coordinate、cancellation、backpressure 和 final release PASS。Fiberish.Tests 的既有跳过项为 `NativeContainer_ImageBacked_StartStopStart_DoesNotLoseExecutable`，未将 skip 计为通过。构建仍存在既有编译器/包依赖警告；没有把警告改写为失败或新增与 IRQ 无关的依赖改动。

## Browser WASM 发布

从当前修复版源码的独立外部目录完整发布（非复用旧 runtime）：

```sh
dotnet publish Podish.Browser -c Release \
  -p:FiberGuestI386=false -p:FibercpuBakingPreset=1.5m \
  -p:WasmBlockJit=ON -p:PodishBootProfile=true -o "$out/browser-publish"
```

`browser-publish.exit=0`。ANGLE WebGPU 三个预构建资产按字节复制，逐一 SHA-256 比对一致（其中 angle-webgpu.wasm: `26798850c38dac1bdb54f64fb81f832b275fc51e60a06f396cb84a2d71f47c64`）。验收使用既有 Stage 2 lifecycle 镜像（`image.json` SHA-256 `22e24e355de1934e9bb84778dfa4b35fbfb55d2131781992491ca826722672c2`）。

发布的 `dotnet.native.7c4nist0g6.wasm` SHA-256 为 `b78794451e3a9b5e11a79d6b160082620aff805a1d10de42a757287bad0b6be2`，两个 Browser trial 的 config 都记录这一 hash。

### P03 Browser lifecycle（未经修改的 runner）

`tests/gles/run-android-frame-lifecycle-browser.py` exit 0；`p03/summary.json` 状态 `PRODUCER_LIFECYCLE_AND_HOST_CHECKPOINTS_PASS`：

- guest complete、lifecycle true；producer 三阶段 60 / 1 / 60，连续且严格单调；Canvas delivered true、guest control delivered false。
- phase1 / touch / phase3 的 center + barcode pixel QA 3/3 PASS；实际打开三张 PNG 也与合成 graphics probe 阶段颜色和 barcode 一致。
- whole-display queue submitted/completed 458/458；这一数值不是独立 app 帧数，`continuous_presented_frames=NOT_ESTABLISHED`，performance N/A。

| P03 截图 | SHA-256 |
|---|---|
| phase1.png | `d4905141f8230e5900fac55f8c50b260022ef61e16ec3673ec12088d6e4743d5` |
| touch.png | `a340fd38196afc15c7bfe2c373200b442fff5b0ee36c807efbb92ef3086c80e1` |
| phase3.png | `c38af7affc92f273d9c8ca4e40958bbd09ee834b9cf30ee677f0b146e693d067` |

### SPD 3.3.8：入口按钮真实触控 — PASS

固定 APK SHA-256：`f4d0323def2790a6709cea2405b0f492ccb23a853232846bbd70b339ac56bcf9`，原签名、原 APK 字节不变。使用原 `run-browser-scene.py` 的当前截图/approval 协议、`--cts-immersive-confirmed`（disposable guest，readback=confirmed），以及外部诊断 wrapper `run-spd-input-hold.py`：仅在该 trial 私有 wwwroot copy 增加 front SAB write 和 worker SAB read 日志，原始 publish 与 WASM 不变。guest 同时记录 input viewport、event2 getevent、focus；真实 Playwright Canvas click hold 150 ms，不使用 guest input tap 或直接调用 C# handler。

1. 第 0 步实际 PNG 中可见 **Enter the Dungeon**；文字区域背后的动画导致像素 guard 不匹配，runner 正确记录 `target_changed_no_touch`，未点击。
2. 第 1 步重新读取当前 PNG，确认按钮内静态门图标，像素 guard 匹配，实际按下/释放坐标 (194, 279)，Canvas 540×320。当前 focus 和 topResumedActivity 都是 SPD AndroidLauncher，touchscreen viewport 为 [0,0,540,320]。
3. 日志 `spd/console.log`（T+ 为该次 host elapsed time；不是性能基准）：

| 事件 | host elapsed | 内容 |
|---|---:|---|
| pointerdown、SAB write | 454.102 s | payload [194,0,23,1,1]，written=13，readable=16 |
| worker SAB read | 454.111 s | [194,0,23,1,1] |
| guest evdev | 454.167–454.168 s | BTN_TOUCH DOWN、ABS_X 0x2e1a、ABS_Y 0x6fcb、SYN_REPORT |
| pointerup、SAB write | 454.255 s | payload [194,0,23,1,0]，written=13，readable=16 |
| worker SAB read | 454.262 s | [194,0,23,1,0] |
| guest evdev | 454.294 s | BTN_TOUCH UP、SYN_REPORT |

4. 第 2 步及最终 capture **亲自打开实际 540×320 PNG**：标题为 **Choose Your Hero**，两排六个英雄图标（第一项亮，其余较暗），不再是入场画面。随后以 finish 结束，未选择英雄或进行地牢 gameplay。原始 runner exit 0，保留原始 summary 的 `ADMISSION_ONLY`、`CAPTURES_PENDING_QA`、`compatibility_pass=false`；本专报的独立人工 QA 仅确认本次菜单入口推进，不等同于 runner 的完整 warrior-first-floor 兼容性校验。

| SPD 截图（实际视觉复核） | SHA-256 |
|---|---|
| scene-01-before-action.png，入口（实际点击前） | `9ab6c587c8e9c3e31cbb5d3ba232154ac79dc203a70445057dda893af3bfc1e0` |
| scene-02.png，选英雄（实际点击后） | `7ad64f6a7508777a583275ba4da4eb076e498250a69e5623cd55f11fdc14c753` |
| end-admission.png，最终选英雄 | `7c42ad59f8e3ae284a6010b10f3f69ad3aa1bf6bc90431555eb793cbf41f0d98` |

## 审计与证据

`platform-health.json` 对两个 Browser console 的故障匹配数均为 0：Failed to connect to lmkd、SLOW OOM ADJ、ClassLoaderContext checksum mismatch、明确 OOM 和 LMKD kill，另 traced_probes、rild、keychain application error 均为 0。正常 lmkd init 项不是错误。SPD runner crash_evidence 的 related_fatal_events / shared_platform_faults 均为空。

只读输入 hash 前后复算一致（APK、P03 签名 probe、base image JSON、全部三项 ANGLE 资产），APK 签名检查通过。源码改动限于授权文件；`host-info-scan.json` 扫描 guest kmsg、导出 guest logs、guest scripts、仓库提交 diff，结果 `CLEAN_NO_HOST_INFO`。原始宿主 build/runner 日志仅保留在本地外部证据目录，用于可重现性，不纳入仓库。

外部新建证据目录保存 red/green + 全量单测 log/exit、完整 publish、运行时 diagnostic copy、原始 runner logs/summary/PNG、`manual-visual-qa.json`、`readonly-inputs-{before,after}.json`、`platform-health.json`、`host-info-scan.json`、git 审计和 `sha256.txt`。manifest 覆盖报告、源码 patch、实际测试 binaries/runtime、两个 trial 的原始证据与诊断镜像；不重复纳入可丢弃 SDK/package cache、临时 build object tree。逐文件复算结果写入 `sha256-verification.log`。
