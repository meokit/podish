# Fiberish A0：Native 复测与 Browser SAB 实测

2026-12-08，独占测试槽（Round 9 STK 结束后协调放行）。生产
Core/Native scheduler 与 43beb6ff A0 相同；核对与图形主线
984a31c3 的 Core、Native、BrowserSabInterop、BrowserEventDispatcher、
SAB ring/IRQ modules 无差异。本文只测现有 A0，不实现 A1、不比较尚未
实现的新调度策略。

前置资料：[Native 并发 host 实测](scheduler-baseline-measurements.md)、
[Browser harness 准备](scheduler-browser-baseline-harness.md)、
[A1 软时间预算设计](scheduler-a1-time-budget-design.md)。

## 1. Native A0：同一二进制独立复测

新外部证据根：/private/tmp/podish-scheduler-a0-exclusive-20261208-115005/。
其中 native/ 复制上一正式 run 的**完全相同** diagnostic assembly、
native lib、配置及依赖，逐文件 SHA-256 与原 environment.json 核对，
timed harness 源文件 SHA 同样核对（provenance.json）；不编译 native
CPU，不修改旧证据。使用相同 seed 20261208、每配置 5 次、同一
400k loop fixed work、Native AArch64 1 vCPU interpreter/baked 3m、
普通 10M quota，重复之前完整 40 配置。**200/200 trial 通过，
1,800/1,800 真实 eventfd requests 完成。** 累计 child wall
87.26s（原 concurrent 87.56s）。

| 宿主活动（每 trial 起止 ps 聚合较大值，100%=1 core） | 上一并发 host median [min,max] | 本次独占测试槽 median [min,max] |
|---|---:|---:|
| Chrome 类 | 119.5 [106.7,190.0]% | 0.9 [0.7,65.0]% |
| compiler | 0 | 0 |
| dotnet 其它 | 0 | 0 |
| node | 1.8 [0,17.7]% | 0 |
| other | 63.65 [54.6,424.9]% | 160.7 [153.3,325.6]% |

本次没有其它协调中的 Chrome/guest 测试，已有普通应用和系统活动
未干预；可称**独占测试槽**，不是空载/物理独占 host。other CPU
活动反而增加，所以即便去掉 STK Chrome 并发，也不能将时延差异
因果归于 Chrome。保留所有计时样本，结果并列而不挑最快。

### 同成本 CPU 公平性与等待（并发 → 本次）

各行 5 次。Jain 为 per-trial owner-service share Jain 中位数；
P99/max 是合并 Ready→dispatch 样本，吞吐是实际固定循环数/s。
口径与原 A0 report 完全相同。

| CPU workers | Jain | 最大份额误差 median pp | Ready P99/max (ms) | M loops/s |
|---:|---:|---:|---:|---:|
| 2 | .998 → 1.000 | 2.46 → 1.02 | 12.41/12.41 → 11.50/11.50 | 9.01 → 8.47 |
| 4 | .978 → .971 | 5.83 → 5.84 | 26.84/28.69 → 27.18/27.18 | 10.15 → 9.92 |
| 8 | .984 → .988 | 2.72 → 2.51 | 57.29/58.83 → 60.85/61.41 | 10.93 → 10.22 |
| 16 | .982 → .987 | 1.88 → 1.61 | 123.68/130.56 → 122.93/124.60 | 11.53 → 10.79 |
| 32 | .985 → .984 | 1.07 → 1.04 | 223.23/232.41 → 239.76/245.31 | 12.30 → 11.07 |

同 10M quota 仍每线程严格 5 个非终止段、相同 fixed work；公平性
结论复现，尾部等待仍随 runnable 数增大，而非仅 Chrome 并发造成。

| 异质组 | 并发慢组 CPU share / Jain | 本次慢组 CPU share / Jain | Ready P99/max (ms)，并发 → 本次 |
|---|---:|---:|---:|
| 2 sys1 | 65.97% / .907 | 65.41% / .913 | 20.65/20.65 → 19.19/19.19 |
| 4 sys1 | 68.09% / .879 | 64.94% / .914 | 44.73/44.88 → 46.39/48.48 |
| 8 sys1 | 65.39% / .907 | 63.40% / .929 | 87.56/88.91 → 87.48/88.85 |
| 2 sys16 | 91.46% / .593 | 90.78% / .600 | 166.53/166.53 → 165.51/165.51 |
| 4 sys16 | 91.38% / .584 | 91.00% / .588 | 236.86/237.00 → 235.33/243.19 |
| 8 sys16 | 92.00% / .577 | 90.58% / .593 | 373.44/381.81 → 364.74/372.51 |

复测的 sys1 暖段 slow:fast ratio 中位数 1.41–1.86；
sys16 7.72–8.15。仍是相同 quota 不同真实成本、慢组超额占用，
非权重调度。TTY 组共同窗口 Jain .250 两次均复现，尾部
59.59/66.11 → 52.39/62.90ms；这不是无限饥饿证明。

### 真实 eventfd IO（并发 → 本次）

5ms cadence，每行 n=120，P50/P95/P99/max，单位 ms：

| CPU competitors | 并发 host publish→guest reply | 本次 publish→guest reply | 本次 publish→ingress P99 |
|---:|---|---|---:|
| 0 | .04/.26/5.47/5.52 | .07/.19/4.83/5.10 | .23 |
| 2 | 15.86/31.13/33.67/35.54 | 14.92/29.85/32.17/33.18 | 8.65 |
| 4 | 21.93/38.92/43.43/47.18 | 24.35/43.21/49.07/53.94 | 8.70 |
| 8 | 33.12/60.49/64.24/65.93 | 42.55/71.99/80.68/84.43 | 8.66 |
| 16 | 64.27/116.19/125.61/130.44 | 66.91/121.66/132.64/137.49 | 8.49 |

16 CPU 下纯 callback P99 8.43ms（原 8.24ms）；本次 20ms cadence
真实 blocked consumer ready→guest n=20，P50/P95/P99/max
109.94/119.10/122.83/122.83ms。仍是 ingress 及时、真正
guest response 等待较长的现象，不是丢 wake。
其它 cadence、first/subsequent、每段 latency 与 trial 波动在
native/trials/summary.json、requests.csv 中保留。
timer 0/4/16 workers P99 = 6.05/9.08/8.38ms；
positive futex wake→peer 下一次 wake P99 2.08µs（无 CPU load
控制，非 I/O），原语正确性未改。Trace on/off 8 equal run median
313.11/301.88ms（+3.7%，5 次范围重叠；前次 -1.2%），说明
粗 quota 下小观测差异与宿主抖动不可无条件归因。

## 2. Browser A0：真实 cooperative/SAB 微基准

### 配置、阶段及完整性

- **独立 Wasm publish 成功（exit 0）**：使用 pinned SDK
  12.0.100-alpha.1.26604.107 / CoreCLR browser-wasm、
  Release/1.5m AArch64 only、SMP false、UseMonoRuntime=false、
  PublishReadyToRun、WasmBuildNative、-mtail-call、关闭 BootProfile。
  复用 Round 8 native archive 与 SQLite archive，SHA256 分别为
  61556427ca986f4ba091e203b9a7212106deac1bf59295d17753ce210cb6cbca
  和 9a507a439863d8f030ba0d0531afbcddfbc591d8172e7bf4c198004cdacd1f22。
  只串行构建 benchmark 与外部 Core 观察副本、生成/链接 Wasm；
  未重编 CPU、SQLite、ANGLE 或前端。Native Wasm SHA256 为
  5f3c779bf7683f78a566470e522896ec5d45e1717341b2bc43524fac969bf807，
  diagnostic Fiberish.Core Wasm 为
  f85ec227691201a17534517a5077dd28db10eaa3db8fcbef03aa6492549fa6b3，
  benchmark Wasm 为
  32fe10581c4f0e1518f94c0dc202f2f8b0829769a2df820f0fcda4e620457310。
  全部框架/静态文件 SHA 与命令保留在 environment.json、
  stage-manifest.json 和 publish log。
- 实际 Chromium 158.0.8127.108，headless，sandbox 开启，--disable-gpu，
  localhost COOP/COEP/CORP；crossOriginIsolated=true、
  SharedArrayBuffer=true、Atomics.waitAsync=true、visibility=visible。
  Host 同一台 Apple M5 Max / Darwin 27.2.0 arm64 / 18 CPU；UA
  reduction 的 Macintosh Intel 字样不是实际 ISA。
  单 Chrome、每 trial 独立 Wasm worker + 外部 JS host worker，
  独立 scope/cache；不加载 rootfs image、Android、GPU workload。
- 普通 quota 1M（实际 trace 核对），TTY short 250k；所有 full trial
  采用 JitMode=exact、BlockCacheSize=8m，ConfigureCpu 成功。
  AArch64 Wasm JIT archive 已核对符号及签名；未开启额外 hot profile，
  因而不声称每段实际 JIT hit 数量。每次新 worker 区分 first 与
  later full slice；宿主 Chromium 内部缓存可复用。
- **7/7 smoke 完成**，clock gate 7/7。包括 130 个真实 eventfd
  read/write/host receive，独立 host 写完批只信号一次，实际生产
  bridge 观察到 inputTakes=2（128-packet retry）、无 drop。
  Idle timer 实际 wait/arm/cancel；exact/off 各一 2 equal case，
  run wall 18.91/25.53ms，不以 1 次 smoke 作 JIT 加速统计。
- **175/175 正式 trial 通过功能检查**：60 fair、80 I/O（75
  formal trace-on + 5 trace-off）、20 callback、15 timer。
  **1,800/1,800** 正式 trace-on 与 **120/120** trace-off
  请求获得真实 guest read、write、输出 SAB host 接收；
  480/480 callback、360/360 timer 返回；无 timeout、无 drop、
  无丢失 ID、无 guest 非零退出、无未运行 trial。
  Trace 共 110,259 个 slice records。所有原始 JSON/CSV 保留。
  publish 与 smoke/full runner 均 exit 0。
  两次 Chrome console 各有 1 条未定位通用 404（保留原 log，
  未影响完整性；不武断归因）。无 runner 新错误。
- 实际 full 175 child-case wall 累计 63.44s，最慢单 case 0.776s
  （含 worker 初始化/结束，不含全 suite 的间隔），明显低于预留
  720s budget。未延长 slot 做新参数或 A1 试验。

### Host 活动

Browser full 每 case 起止 ps 聚合 CPU 取较大值，median [min,max]：

| 类别 | % CPU |
|---|---:|
| launch 前已存在 Chrome 类进程 | 0.9 [0.7,17.9] |
| launch 后新 Chrome 类进程（主要是本次 Chrome） | 113.7 [31.3,188.5] |
| compiler / dotnet | 0 / 0 |
| node | 3.9 [1.0,15.7] |
| other | 165.2 [153.4,318.9] |

统计不保存进程 ID/path，不能从起止快照认定 OS 不抢占。
独占的是编排测试槽而不是其它宿主活动；未杀其它应用。

### 关键限制：正式 clock quality gate

**功能成功不等于全部跨时钟分段可靠。** 按准备阶段预声明的
0.1ms realm probe tolerance、0.5ms anchor/drift gate：

- Full 175 次中 **76/175 realm clock gate 通过，99/175
  跨 realm clock warning**。99 次全部 guest probe 越界，
  其中 93 次 host probe 亦越界；相对于 page probe bracket
  的最大正残差 guest 0.2452ms、host 0.2401ms。后半 suite
  出现较多 warnings，不能把合格子集当随机缺样。
- 独立 managed→同 guest JS anchor **175/175 通过**；
  Stopwatch.Frequency=1GHz（单位，不是精度），最大 pre/post
  drift 0.0251ms，最大 bracket 宽 0.0601ms。汇总器补充
  独立 guest-local anchor 判定以保留 packetRead→managed ingress、
  managed reply→output commit 这两段同 worker 内有效观测；
  **未放宽跨 realm gate**。原 summary-original-gate.json 保留。
- Host publish→host receive 在同一 host worker monotonic domain，
  包含真正 guest read/write 及 SAB 回传；**120/120 每配置**
  完整有效，不依赖跨 realm。Managed ingress→Read、
  Ready→Guest、Guest→Reply 同样为本域有效。
- Publish→guest reply（Native 口径），正式 trace-on **792/1800**
  有合格 cross-clock mapping、1008/1800 无合格 mapping；
  trace-off 72/120 合格、48 缺该分段。功能及 raw samples 仍
  全保留，CSV 用 clock_ok 标志与空字段，不补造、不以 host
  RTT 冒充 one-way。每配置有 48 或 72 合格样本，P99 因
  样本少等于该子集 max；报告 n。Cross-realm stage 有 11 个
  burst piggyback 请求（publish 晚于最近 IRQ take），其
  单独 publish→IRQ 无可用值，不伪造 IRQ。
- Guest JS packetRead→managed ingress 映射出现约 -0.02ms
  量级 median（校准不确定度）；保留有符号原始差值，
  不能解释为负因果延迟或将其绝对值当测得成本。
  后续若须完整跨 realm one-way 证据，应在每次 trial 前后作
  两个 worker 的往返 offset bracket 与漂移检查，再用可追溯
  区间校准；本次不追溯放宽阈值/重测选好值。无跨 realm
  gate 时仍可用本域 RTT/Ready 段回答主要问题。

### 2.1 CPU fairness、fixed work、Ready wait

与 Native 相同实际 guest loop（128 指令/循环），但 Browser
每 task 固定 40k loops = 5.12M loop instructions，普通 1M quota。
共同 runnable 窗口到首个终止 dispatch Begin；与 Native 口径一致，
**工作量/配置不同，不直接以绝对 Native vs Browser 数值作同条件
性能倍数比较**。每任务前缀 5 full quota、全程 6 dispatch，
实际固定工作均完成。Owner wall service、guest-run elapsed proxy
均保留在 shares.csv。

| workers | Jain median [min,max] | 最大份额误差 median pp | task share 极值中位 % | run median [min,max] ms | M loops/s |
|---:|---:|---:|---:|---:|---:|
| 2 | .967 [.966,.971] | 9.29 | 40.71–59.29 | 18.81 [18.64,19.22] | 4.25 |
| 4 | .966 [.964,.966] | 8.15 | 21.96–33.14 | 28.32 [27.75,28.63] | 5.65 |
| 8 | .974 [.973,.975] | 5.38 | 11.55–17.88 | 47.33 [46.57,47.90] | 6.76 |
| 16 | .984 [.981,.985] | 3.10 | 5.93–9.35 | 84.49 [83.69,85.84] | 7.57 |

| workers | ready n | Ready→dispatch P50/P95/P99/max ms | 后续 full-quota guest service P50/P99/max ms | dispatch / switch |
|---:|---:|---:|---:|---:|
| 2 | 60 | .96/4.64/4.86/4.86 | .67/1.46/1.46 | 12/11 |
| 4 | 120 | 2.71/6.66/8.46/8.52 | .67/1.35/1.35 | 24/23 |
| 8 | 240 | 5.64/12.44/15.31/15.60 | .69/1.36/1.36 | 48/47 |
| 16 | 480 | 11.61/25.27/28.65/29.37 | .67/1.40/1.64 | 96/95 |

First dispatch guest proxy P99 分别 3.47/3.51/3.50/3.48ms；
比后续 warm full quota 大，含初始化/冷 code/cache/managed
路径，不能全归因于 JIT compilation。本试验相对较短的共存窗口
会放大初次执行偏差；等成本次数均等并非 wall service 精确等权。

| 异质 workers | measured warm slow:fast rate cost ratio [min,max] | 慢组 share median | Jain median | Ready P50/P95/P99/max ms | warm full quota P99 ms |
|---|---:|---:|---:|---:|---:|
| 2 sys1 | 1.98 [1.97,2.11] | 61.94% | .946 | 1.44/5.16/5.29/5.29 | 1.77 |
| 4 sys1 | 2.07 [2.05,2.15] | 61.98% | .919 | 3.52/9.78/11.64/11.83 | 1.73 |
| 8 sys1 | 2.10 [2.07,2.16] | 62.05% | .913 | 7.66/15.74/18.84/19.02 | 1.71 |
| 2 sys16 | 25.09 [24.18,25.40] | 93.47% | .570 | 1.81/24.10/24.43/24.43 | 19.81 |
| 4 sys16 | 26.70 [26.23,27.02] | 94.28% | .560 | 22.63/39.99/45.60/45.62 | 19.28 |
| 8 sys16 | 27.71 [26.54,28.74] | 94.78% | .555 | 60.09/79.26/86.72/87.38 | 19.02 |

其同 quota 冷段 P99 24.48ms；实际成本比远高于 Native 的
约 8，故不能把 Native cost ratio 硬套 Browser。所有任务仍
各 5 次 full dispatch，慢线程取得 >93% service。

TTY 组 4 等成本任务 5/5 trial，首 task 前缀连续 **20 个 250k
段**，其余 0，share [100,0,0,0]、Jain=.25；全程 54 dispatch/
13 switches、Ready P50/P95/P99/max=.01/12.22/16.41/16.63ms。
复现严格优先入队的问题，P50 极小不等于整体 responsive。

### 2.2 真实 SAB eventfd：完整 host round trip 与合格 guest one-way

外部 host worker 写真实 SAB ring→真实 input IRQ，owner
经生产 bridge/dispatcher 写 eventfd，guest 实际 read(8)、
write(8) 并核对返回值与 payload 1，SAB output IRQ 由独立 host
worker 正常消费。**不是 ScheduleFromAnyThread 伪造外部请求**；
response ID 完整。确切路径与 adapter 边界见准备文档。没有全产品
UI/OPFS/HTTP/音频/图形负载。以下 latency 不代表 Android FPS/ANR。

每配置 5 次 ×24 请求，host round trip 全 n=120；one-way
publish→actual guest write 仅在合格 clock subset，n 列出。
各值 P50/P95/P99/max (ms)，不把两个列的不同样本分位相减。

| cadence | CPU load | host publish→host receive (n=120) | valid one-way n | publish→actual guest reply (合格子集) |
|---|---:|---:|---:|---:|
| 5ms | 0 | .140/.480/2.895/2.905 | 72 | .100/.700/2.648/2.648 |
| 5ms | 2 | .495/4.130/9.245/9.300 | 48 | .450/4.107/8.982/8.982 |
| 5ms | 4 | .795/4.405/12.080/12.125 | 48 | .763/4.308/11.773/11.773 |
| 5ms | 8 | 1.380/10.885/19.085/19.145 | 48 | 1.345/10.345/18.835/18.835 |
| 5ms | 16 | 3.935/24.495/29.920/29.925 | 48 | 3.400/24.460/29.600/29.600 |
| 20ms | 0 | .210/3.215/5.085/5.295 | 48 | .178/3.295/5.028/5.028 |
| 20ms | 2 | .485/.855/6.785/6.835 | 48 | .458/.632/6.398/6.398 |
| 20ms | 4 | .785/.880/6.915/6.935 | 48 | .740/.833/6.553/6.553 |
| 20ms | 8 | 1.375/2.525/15.110/15.610 | 72 | 1.317/2.470/15.275/15.275 |
| 20ms | 16 | 2.525/11.200/25.150/25.400 | 48 | 2.485/11.125/25.065/25.065 |
| burst | 0 | .255/3.315/3.645/3.670 | 48 | .210/3.258/3.313/3.313 |
| burst | 2 | .605/6.785/6.885/6.895 | 48 | .577/6.807/6.852/6.852 |
| burst | 4 | .890/7.130/7.385/7.395 | 72 | .853/7.062/7.352/7.352 |
| burst | 8 | 1.520/14.885/15.475/15.475 | 48 | 1.398/14.285/14.325/14.325 |
| burst | 16 | 3.130/25.240/26.020/26.030 | 48 | 3.075/25.175/25.220/25.220 |

5ms host RTT 的每 trial P99（24 样本实际 max）范围：
0:2.715–2.905、2:6.590–9.300、4:11.510–12.125、
8:17.880–19.145、16:29.215–29.925ms。
除每 trial 第一次请求的 115 个后续观测，尾部仍存在：

| CPU load | first RTT median, n=5 (ms) | subsequent P50/P95/P99/max n=115 (ms) |
|---:|---:|---:|
| 0 | 2.890 | .135/.215/.480/.750 |
| 2 | 6.920 | .495/.845/4.130/4.155 |
| 4 | 11.735 | .795/3.645/4.405/6.325 |
| 8 | 18.850 | 1.375/9.920/10.885/13.735 |
| 16 | 29.270 | 3.505/21.055/24.495/24.715 |

正常 trace-on 1800 请求中 1245 blocked（505/595/145 为
5ms/20ms/burst）、555 inline；inline 没有独立 Ready→Guest
事件，不伪造。5ms 0/2/4/8/16 全 load Ready wait 最大值（只
计实际 dispatch 的 ready tokens）分别 N/A、7.72、16.35、
23.74、34.65ms。

### 2.3 分段响应（20ms cadence）

单位 ms。仅跨 realm 的 publish→IRQ 与 publish→managed ingress
用合格 subset，其余 managed/guest-local 用完整样本。
20ms 组无 piggyback；IRQ→packetRead 是 guest JS 同域 interval。
所有 20ms 配置各 120 个请求，真正 blocked 0/2/4/8/16 分别
120/120/120/120/115；最后一组有 5 个 inline。

| load | cross n | publish→IRQ P50/P95/P99/max | publish→managed ingress P50/P95/P99/max | IRQ take→packet read P50/P95/P99/max (n=120) |
|---:|---:|---:|---:|---:|
| 0 | 48 | .040/.075/.110/.110 | .060/.173/.695/.695 | .025/.095/.420/.475 |
| 2 | 48 | .135/.145/.150/.150 | .127/.152/3.968/3.968 | .005/.025/3.700/3.720 |
| 4 | 48 | .130/.140/.145/.145 | .118/.150/3.818/3.818 | .010/.025/3.575/3.660 |
| 8 | 72 | .130/.245/1.250/1.250 | .120/.255/4.970/4.970 | .005/.025/3.750/3.765 |
| 16 | 48 | .130/.905/1.315/1.315 | .125/1.095/1.320/1.320 | .010/.025/.465/.470 |

两跨域 stage 的中位数并非严格单调（约 0.01–0.02ms
clock error/quantization），不以此虚构负处理时延。

| load | ingress→read P50/P95/P99/max (n=120) | blocked n | ingress→Ready P50/P95/P99/max | Ready→Guest P50/P95/P99/max | Guest→Reply P50/P95/P99/max |
|---:|---:|---:|---:|---:|---:|---:|
| 0 | .050/.190/.950/1.000 | 120 | .080/.265/1.485/1.550 | .010/.030/.030/.060 | .025/.755/4.925/5.130 |
| 2 | .015/.040/.875/.890 | 120 | .025/.065/1.405/1.455 | .290/.320/.330/.435 | .010/.095/.745/.750 |
| 4 | .015/.045/.825/.845 | 120 | .025/.065/1.375/1.405 | .580/.610/.630/.630 | .010/.085/.780/.785 |
| 8 | .015/.040/.880/.890 | 120 | .025/.060/1.415/1.560 | 1.170/2.110/7.335/7.990 | .010/.090/.890/.975 |
| 16 | .015/.835/7.820/7.865 | 115 | .030/.060/1.340/1.365 | 2.320/10.540/21.545/21.815 | .010/.120/1.065/1.095 |

这验证了 Browser 自身“事件进入较快、guest 仍有排队尾部”的
问题。16 load 的 ready→guest P99 21.545ms 与 host roundtrip
P99 25.150ms 量级相近，但不同条件分位**不能相加**。冷 path
贡献明显（2/4/8 load IRQ→packetRead p99 约 3.6–3.8ms）。
20ms 下 reply→output commit 同 guest realm P99
0.207–0.247ms（n=120）；output commit→host receive 合格
subset P99 0.110–0.120ms，回传这部分非主要等待。
完整 per-request stage plot data、clock warning 与 piggyback 标志
见 requests.csv。

### 2.4 对照、开销、时钟与 idle

纯 SAB callback-only control（没有真实 guest IO，host roundtrip
包含 output SAB）5ms 各 n=120：

| CPU load | host publish→host receive P50/P95/P99/max ms |
|---:|---:|
| 0 | .080/.165/.795/.810 |
| 2 | .160/.500/5.310/5.325 |
| 8 | .160/1.360/4.210/4.215 |
| 16 | .250/1.340/1.580/1.765 |

16 CPU 真实 eventfd host RTT P99 29.920ms，纯 callback P99
1.580ms。两者为同 host realm、同 cadence、各 120 样本，
实际区别包括 wait completion 和 guest scheduling，不等同
Native callback API 的定义。禁止用短 callback 数字宣称
用户已收到回应。

Timer 真实 ScheduleTimer callback 到期延后，同 managed clock：

| CPU load | min | P50/P95/P99/max ms (n=120) |
|---:|---:|---:|
| 0 | .840 | 3.900/5.290/6.090/6.385 |
| 4 | .185 | .815/1.430/1.640/1.650 |
| 16 | .115 | .960/2.045/2.520/2.595 |

无提前样本；idle timer 采用生产 arm/cancel + host setTimeout
协议，在无 runnable 时确实 Atomics wait，忙时 owner 每段 poll。
Idle 5ms IO median 21 wait calls，CPU 竞争 ≥2 时 median 0
wait calls。没有为提高响应人为 spin。

观测 overhead：8 equal 冷新 worker、40k loops、5 次
trace on/off wall median 47.325 / 47.700ms（-0.8%，
range 重叠；不宣称负 overhead）；8-load I/O trace on/off
同 host RTT P99 19.085 / 19.190ms，max 19.145 / 19.930ms。
后者 trace-off 仍需真实 read/write/host/IRQ clocks；
不是无观测生产 binary，故只能说在此规模未看到显著正开销。
完整 clock quality 上述明确记录，不以 Stopwatch 标称 1GHz
冒充高精度计时，更不能用 signed mapped microstage 作物理精度声明。

## 3. 对 A1 后续的实测判定

1. Native 在不同宿主活动下复测，仍显示同成本约按次数公平但
   Ready/IO 尾部随 runnable 增大；纯 callback 与真实 guest
   响应差距大，并非上一轮 Chrome 活动的偶然产物。
2. Browser 本身亦有相同结构性现象；常见暖 1M 段在本 host 约
   0.67ms，但 sys16 后续 full quota 约 19ms 尾（cost ratio
   25–28），同固定 instruction quota 的 CPU share 仍严重不均。
   支持以真实占用时间软目标做低延迟/平衡/吞吐预设、再比较反馈；
   不直接从本机数据声称 2ms 在所有设备都会达成。
3. 先分离 A1 fixed quota/0.5–4ms target/有界反馈与 ingress
   机制，保留真实 positive futex yield/defer、SMP 不改。
   数据支持后才比较同样机制下 FIFO 与 vruntime。无未实现
   策略的性能预测；不从 finite samples 证明无饥饿。
4. Native 10M interpreter/baked、Browser 1M exact JIT、host
   eventfd channel vs SAB IRQ、work amount、clock mapping 不同，
   不应直接把两套 p99/loops/s 相除宣称平台倍率。
   本轮无 Android、rootfs、GUI、GPU、真实 audio/frame；不能
   替代全系统相应的实际 deadline/ANR 验收。要完整 cross-realm
   stage，下一次在有授权时做前后 offset bracket 校准；
   当前保留缺样，不重测到“全绿”为止。

## 4. 复现和证据路径

新根 E=/private/tmp/podish-scheduler-a0-exclusive-20261208-115005，
旧 evidence 未改；全部运行产物不入 Git。以下在 repository root，
**再次使用 test slot 必须获得协调人授权**：

```sh
R=/private/tmp/podish-browser-round8-input.9yl3Ub
O=/private/tmp/podish-scheduler-baseline-20261208-102929
E=/private/tmp/podish-scheduler-a0-repro-$(date +%Y%m%d-%H%M%S)
mkdir -p "$E/native/app/bin/Release"
cp -R "$O/app/bin/Release/net12.0" "$E/native/app/bin/Release/"
cp global.json "$E/native/global.json"
# Verify artifact and timed harness hashes against O/trials/environment.json.
DOTNET_CLI_HOME="$E/sdk-home" DOTNET_CLI_TELEMETRY_OPTOUT=1 \
  python3 benchmark/scheduler-baseline/run.py --dotnet "$R/dotnet-sdk/dotnet" \
  --prepared "$E/native" --repeats 5 --seed 20261208
python3 benchmark/scheduler-baseline/summarize.py "$E/native"

# Sequentially, only after Native exits:
python3 benchmark/scheduler-browser/stage.py \
 --archive "$R/candidate-src/Fiberish.X86/build_native/browser-wasm/net12.0/1.5m/aarch64/libfibercpu.a" \
 --sqlite "$R/candidate-src/Podish.Browser/obj/sqlite-opfs/libsqlite3.a" \
 --out "$E/browser-src"
export DOTNET_ROOT="$R/dotnet-sdk" DOTNET_CLI_HOME="$E/sdk-home"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 PATH="$DOTNET_ROOT:$PATH"
export CMAKE_BUILD_PARALLEL_LEVEL=1 EMCC_CORES=1 DOTNET_PROCESSOR_COUNT=1
mkdir -p "$E/tmp"; export TMPDIR="$E/tmp"
(cd "$E/browser-src" && "$DOTNET_ROOT/dotnet" publish \
 benchmark/scheduler-browser/BrowserBench.csproj -c Release \
 -o "$E/browser-publish" -m:1 --disable-build-servers \
 -p:UseSharedCompilation=false -p:FiberGuestI386=false \
 -p:FibercpuBakingPreset=1.5m -p:WasmBlockJit=ON \
 -p:FiberishSkipNativeBuild=true -p:PodishBootProfile=false) \
 > "$E/browser-publish.log" 2>&1
SITE="$E/browser-publish/wwwroot"
CHROME="/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"
python3 benchmark/scheduler-browser/run_browser.py --execute --profile smoke \
 --site "$SITE" --chrome "$CHROME" --out "$E/browser-smoke" --wall-budget-s 180
python3 benchmark/scheduler-browser/summarize_browser.py "$E/browser-smoke"
# After the smoke has passed:
python3 benchmark/scheduler-browser/run_browser.py --execute --profile full \
 --site "$SITE" --chrome "$CHROME" --out "$E/browser-full" --wall-budget-s 720
python3 benchmark/scheduler-browser/summarize_browser.py "$E/browser-full"
```

证据：

- native/provenance.json、native/trials/{environment.json,
  manifest.jsonl, summary.json, fair-shares.csv, slices.csv, requests.csv,
  futex-wakes.csv} 和全部 200 原始 per-trial JSON。
- browser-src/stage-manifest.json、browser-publish.log/.exit、
  browser-smoke/、browser-full/；后三者每次 run 的 environment、
  manifest、console、summary、requests、slices、shares、after-close
  和全部 raw JSON。Original gate summary 另存，不改 raw 样本。
- browser runner 只增加 host activity snapshots、artifact SHA
  与结束记录；summary adapter 只独立保留 guest-local 通过
  anchor 的 stages。check_summary schema fixture 通过；没有改
  生产 scheduler、quota、futex 规则、IRQ/安全机制。
- 本次 Native/Browser runner 已结束，Browser context/process 正常
  close，after-close.json 新 Chrome 类 CPU=0；release-check.json
  检查候选遗留 benchmark/Playwright 测试进程数 **0**，
  Native/publish/smoke/full exit 均 0。独占测试槽已经明确释放，
  不再进行实机测试。
