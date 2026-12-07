# Android 13 Q03 — 真实玩法、存档重入与 per-app present 时序

本专项对应 Track A。基线为 `0e3f53be`；只调整
`tests/android/games/` 下的测试和基准工具。APK、emulator runtime、CPU、ANGLE、
kernel、以及主兼容性跟踪文档均不属于本专项修改范围。以下把工具测试、
真实游戏截图验收、Android 生命周期证据和时序证据分别记录；其中任何单项
不能替代另外三项。

## 基线审计

| 文件 | 基线已有 | Q03 缺口 |
| --- | --- | --- |
| `run.py` | 安装前 APK 摘要与签名检查；启动及 resumed/focus/reportedDrawn 门禁；可选单次 native 语言选择、系统弹窗、重试检查点；有界入场后诊断 | 无通用多步游戏交互、真实背景/重入和存档闭环；admission 不是 gameplay PASS |
| `run-browser-scene.py` | 逐截图人工选中真实 canvas 控件，校验请求与截图局部、发出真实触摸；有界步数 | 未提供完整前景→HOME→重入门禁；没有持续真实 per-app present 窗口 |
| `frame_metrics.py` | 根据明确时间窗和已严格排序的唯一真实时间戳计算离线统计量 | 不负责采集，不可输入宿主截图、canvas 更新轮询或显示刷新 |
| `surface_latency.py` | 解析入场前后有限的目标 SurfaceView BLAST 历史，保留 desired、actual、ready 三列 | 只有离散快照；没有窗口边界、持续覆盖、滚动历史去重验证；可能只有非零 desired 而没有实际 present |
| `games.json` | 固定 APK 摘要、签名与游戏场景目标；默认预热 15 s、采样 60 s、重复 3 次 | 游戏场景预定描述不代表已观察到的实际步骤；不能凭预设坐标声称通过 |
| `README.md` | 明确 admission/独立视觉 QA/性能来源的区别，列出未来标准 | Q03 需要真实逐步画面、输入、生命周期及有效时序证据 |

## 新工具与门禁

### 多步交互和状态转换

Native 使用截图绑定的人工审阅请求、按顺序提交的有界命令邮箱与实际 guest
输入；Browser 使用实际 canvas 指针输入。动作前检查当前焦点、正确画面尺寸
与截图目标范围。HOME 与重入必须分别观察到游戏之外的 HOME 状态和应用重新
resumed/focused，同时保存对应应用的 Android pause、stop、resume 事件。
这些机械记录只能证明命令和状态转换，存档/玩法是否保存仍必须打开实际
前、后截图判断，不允许用 focus 或 runner exit 代替。任何一步的卡死、无响应、
未触发、无可见变化或重入不正确都应明确标出。

Browser 默认仅用实际 canvas 手势进行系统导航。对沉浸式界面吞掉导航
手势的场景，后续新试验可显式预设
`--q03-scheduled-home-heartbeat 60 --q03-scheduled-home-hold-seconds 30`，
在预定的场景 heartbeat 检查当前前景、真实 HOME Activity 及初始回调，
发出真实 Android guest shell `input keyevent KEYCODE_HOME`，记录返回码、
观察 HOME 并留出截图时间，确认新 pause/stop 后才执行真实
`am start -W --user 0 -n`。需要重新观察该 App 前景及新 resume 回调。
这条路径明确标记为预设 guest shell 生命周期，不能冒充成功的 Browser
导航手势；游戏内输入仍由真实 canvas 操作。必须在预定 heartbeat 之前
人工确认真实玩法，若未到达则先终止，不把自动时序当作玩法证据。

另有显式 `--q03-sample-before-scheduled-home`，把单次受控采样安排在
HOME 之前的已人工核验玩法状态；保存 warmup 中实际 PNG、独立时序/返回码，
采样完重新确认 app 前景才进入 HOME、pause/stop/reentry 路线。此模式
不会在重入后再采一次。理由是实际 Native SPD 重试已观察到机械
HOME/pause/stop/resume 证据，但重入命令内报告 `Status: timeout` 且
重入关键画面没有恢复真实玩法（详见该轮证据）。不能因此对灰色/错误
画面采样后声称有效游戏 FPS。即使 HOME 前取得有效时序，仍与重入
及状态存活门禁分别登记；该选项不应掩盖后续重入失败。

### Per-app present 窗口

新增 `q03-measure.sh` 与 `q03-clock.S`，通过 `surface_latency.py` 的
`q03_guest_script` 构造测试专用独立 AArch64 clock helper（宿主构建需
`clang`、`ld.lld`）。helper 直接调用 guest
`clock_gettime(CLOCK_MONOTONIC)`，不修改 APK 或生产代码。基线 emulator 中
`/proc/uptime` 的实现使用调度器 tick，而 `CLOCK_MONOTONIC` 使用
Stopwatch 时间源，不能假定两者原点相同。因此预热、窗口边界和查询前后记录
使用后者，避免 host 时间或 guest 实时时钟混入 SF present 时间域。

- 完整 Q03 调度是 15 s 预热及 3 个各 60 s 的窗口。允许短窗口诊断，但必须
  保存请求时长、实际预热及每窗结束时实际经过时长；不完整调度不得标为标准。
- 目标名称仅接受该固定包名和 Activity 对应的唯一
  `SurfaceView[package/activity](BLAST)#id` 图层。发现多个候选、未找到真实图层、
  或采集期间标识改变时不可生成 FPS；不回退到壁纸、显示全局刷新、Activity
  容器或宿主队列。允许该固定 Activity 的 Android 短类名形式。
- 每窗开始前先取得基线历史，然后按固定 guest monotonic 边界轮询
  `dumpsys SurfaceFlinger --latency "$layer"`，结束边界之后再取得一次；采集
  前后及过程中检查 resumed/focused。测量期间不发游戏输入；原始历史先保存在
  guest scratch，窗口结束后才输送日志。缺少目标图层且安全保持前景时仍等待
  所请求窗口并记录经过时长，不能暗中跳过窗口。
- 新的专用 `GAME_ADMISSION Q03_PRESENT_*` 记录包含窗口 ID、查询序号、
  查询前后时间、退出码、刷新周期、行号、总行数及三列原始时间戳。
  连续有效的实际 present 时间序列须严格递增；相邻滚动历史需要可验证的
  后缀/前缀重叠。日志碎片、缺行、查询错误、反序、重复、无交叠、超出同一
  时钟域的未来时间戳等使相关数据不可用；不通过排序或猜测修补。
- **只计非零且非 pending 的第二列 actual-present 时间戳。** 不计第一列
  desired、第三列 ready、第一行刷新周期、host display queue/readback、
  浏览器 canvas 更新或截图次数。历史仅有相同旧时间戳、所有 actual 为
  0/pending 或窗内不足两个新实际 present 均标记 `UNAVAILABLE`，不是 0 FPS。
- `q03-present-history.csv` 保留原始三列及查询界限；只有验证过的唯一且
  落在半开区间 `[start_ns,end_ns)` 的实际 present 才写入
  `q03-present-frames.csv`。`q03-present-summary.json` 保存每窗时长、
  图层、采样/退出状态、可用性原因、原始行统计及有效窗指标。
- 有效窗 FPS = 唯一实际 present 次数 / 固定窗口秒数；p50/p95/p99 是相邻
  帧间隔的 nearest rank；1% low 为最慢 ceil(1%) 间隔均值的倒数；stall
  阈值为 max(100 ms, 3 个请求帧周期)。未证明丢帧数不填。其来源明确为
  `surfaceflinger_layer_presented`，不等同于 app-produced FPS。
- Native 当前请求 60 fps，Browser 当前请求 30 fps；若没有匹配配置和
  按同样流程验收的相同游戏状态，不做横向性能结论。即使三个完整时序窗口
  成功，也仍需独立真实玩法与生命周期验收，不能据统计报告宣称兼容性 PASS。

### TDD 和回归记录

Q03 per-app present 单测先于实现添加：初始运行
`python3 -m unittest -v test_q03_present` 因尚不存在
`parse_q03` 失败；完成新增解析与采集后初始 11 项通过。后续加入不存在
guest 日志测试，先因 `FileNotFoundError` 失败，再实现明确不可用输出。
当前 16 项 per-app 单测通过，覆盖精确图层、短 Activity 类名、真实第二列、
连续历史重叠、重复/反序、缺行、未来时间、退出码、刷新周期变化、
不完整预热/采样、缺图层的三窗经过时长、标准与非标准调度区分、日志缺失、
场景事件命名空间隔离和原始/去重 CSV。另有先失败、后通过的 shell 格式
测试，保证每个时序记录独立调用 guest emitter，降低 Browser kmsg 分片风险；
日志输出在采样窗外。shell 语法检查通过，测试时成功独立
构建 clock helper。上述都是合成测试夹具，不是游戏实测 FPS。
整个 Python 回归和 .NET 回归的最终结果随下文实测总结登记。

## 实测登记（本轮结论）

本轮证据根目录为 `/private/tmp/podish-q03-gameplay.8hpkaJ/`。以下仅登记
当前实际试验和人工读图结果；没有用历史入场图或单元测试填入 FPS。
原始 runner 机械状态（例如 `ADMISSION_ONLY`、`CAPTURES_PENDING_QA`）
与独立玩法验收分开：这两类状态本身均非 gameplay PASS。

| 游戏 / 场景 | 后端 | 完整玩法与重入 | Q03 时序 |
| --- | --- | --- | --- |
| SPD 3.3.8 / warrior-first-floor | Native ANGLE | 3 次；01 邮箱传输阻塞；02/03 实见第一层及两步移动，HOME/回调实证；02 重入终点灰屏，03 超时后迟到视觉恢复，未验证恢复后的输入 | 03 实际 15.050 s + 60 s × 3，三个窗均无有限非零实际 present，FPS N/A |
| SPD 3.3.8 / warrior-first-floor | Browser ANGLE | 01 不可见系统提示抢焦点；02 CTS 教学提示初始化后真实第一层及两步移动，实际顶部滑动只平移游戏镜头，HOME 未建立；03 根据收尾指令中止 | 0 个采样窗，FPS N/A |
| SPD 3.3.8 / warrior-first-floor | Native Zink（附加） | NOT_RUN（停止加测） | NOT_RUN |
| Unciv 5.0.5 / fixed-map | Native ANGLE | 01 实际固定 seed 49301、Tiny/Pangaea 地图、Warrior 移动、HOME 后 HOT 重入及 Settler 选择，热重入玩法闭环通过 | 实际 15.037 s + 60 s × 3，actual 全为零；FPS N/A |
| Unciv 5.0.5 / fixed-map | Native Zink | NOT_RUN（停止加测） | NOT_RUN |
| Unciv 5.0.5 / fixed-map | Browser ANGLE | 01 seed 49301 设置成功但提前停于设置页；02 实际固定 seed 地图、Warrior 移动，预声明真实 guest HOME/HOT 重入、返回后创建 Kyoto，热重入玩法闭环通过 | 02 实际 15.161 s + 20 s × 3 短协议，只有窗外陈旧 actual，FPS N/A；非标准 Q03 |
| Godot Squash / Mobile Vulkan（附加） | Native Direct Vulkan | NOT_RUN（仅签名预检，不是实机玩法试验） | NOT_RUN |

两端 Unciv 的固定 RNG seed 与地图参数一致，但文明选择保留 Random，
Native 为 Iroquois、Browser 为 Japan，起始游戏状态非完全一致。
SPD 各轮为新 Warrior 的程序生成第一层，不声称跨端固定布局。两端硬件
请求帧率（60/30 fps）、host 并行 Track 负载等条件也非等价，不能比较性能。
已实际执行三个 Q03 调度、合计九个窗口，**0 个可用 FPS 窗口**。
首个完整热重入玩法闭环达成于 Unciv Native ANGLE，Browser ANGLE
随后也达成；未取得冷机重启 `/data` 存档持久性或完整 Q03 时序通过。

实际启动次数：**9 次**。7 次 runner 正常结束（exit 0 不等于通过），
Native SPD 01 因测试邮箱回执阻塞而中断（exit 1）；Browser SPD 03 在
收到停止深测的指令后仅终止本轮自有进程（exit 143，见
`browser-angle-shattered-03/operator-abort.json`，此文件是操作者中止记录，
不是 runner summary）。后者尚处于 boot、无 `GAME_ADMISSION` 标记、
无 PNG、未安装/启动应用、未发输入、未采样。未再启动其他试验。

### SPD Native ANGLE 首轮工具传输阻塞（实测 01）

本轮证据相对目录 `native-angle-shattered-01/`。实际安装、启动及进入
游戏前景后，`android-trial/output/runner.log` 记录了
`Q03_ACTION_BEGIN 1 tap` / `Q03_ACTION_END 1 0`、
`Q03_ACTION_BEGIN 2 tap` / `Q03_ACTION_END 2 0`。对应
`scene-01.png`、`scene-02.png`、`scene-03.png`
和两次真实输入前的独立截图、审核请求及回执保存在同一目录。
Step 3 对 Warrior 的 Start 按钮已有当前截图绑定的审批；
`scene-actions.json` 记录发送，宿主
`android-trial/output/q03-scene-command.txt` 的实际内容为
`3 tap 75 279`，但 guest 日志始终没有
`Q03_ACTION_BEGIN 3 tap` 或 `Q03_ACTION_END 3 ...`，仍继续输出
`Q03_STATE app` 到序号 56。操作者随后终止该轮，原始
`summary.json` 为 `INTERRUPTED`、performance `N/A`。
因此不能声称 Step 3 已实际发给 Android 游戏，更不能以此推断游戏
Start 按钮无响应。第一层、玩法推进、重入及采样均未建立。

可疑点为旧版测试用邮箱反复通过 rename 替换同一个路径，guest
HostFS 路径/内容缓存可能未及时看到新文件；尚无证据证明具体底层
缓存机制。不改 runtime、APK 或该轮既有证据。后续轮使用不同的
只写一次、原子发布的编号文件；guest 枚举当前已有文件、核对
文件编号与命令编号、保证单调序号和每次 heartbeat 最多一个动作，
host 校验唯一有序 BEGIN/END。增加有界未确认超时（BEGIN 90 s；
END 普通 120 s、重入 300 s、采样 600 s），超时结束独立试验且绝不
自动重发不确定输入。先新增失败测试覆盖重复命名文件无法满足独立
slot、guest 多步/非法编号、缺失确认，再实现并通过测试；真实重试
结果另行登记。这是工具传输缺口，不是游戏兼容性结论。

### SPD Native ANGLE 第二轮（实测 02）：第一层两步成功，重入灰屏

证据相对目录 `native-angle-shattered-02/`。本轮安装
`INSTALL_RC=0`；首次启动 `Status: ok`、`LaunchState: COLD`、
`WaitTime: 2566`（ms）。应用自身的 `logcat.txt` 中
`AndroidGraphics: OGL renderer: ANGLE Metal Renderer` 与
`OGL version: OpenGL ES 2.0 (ANGLE 2.1.1 git hash: 3a08fe158c95)`
确认实际游戏 GL 渲染器（不是仅根据系统属性判断）。完整原始文本
在 `android-trial/output/logcat.txt`。

实际读图及 guest `Q03_ACTION_BEGIN/END` 联合复核：

| 场景输入 | 审批截图与后继截图 | 实际结果 |
| --- | --- | --- |
| 真实系统全屏提示 GOT IT | `native-modal-before.png` → `native-modal-after.png` | 蓝色 Android 提示确实消失，游戏标题可辨 |
| Step 0 `tap 192 274` | `scene-00-before-action.png` → `scene-01.png` | Enter the Dungeon → Choose Your Hero |
| Step 3 `tap 10 75` | `scene-03-before-action.png` → `scene-04.png` | Warrior 名称、红发角色立绘与 Start 按钮出现；Step 1 渐变目标不再一致，未触摸 |
| Step 4 `tap 68 270` | `scene-04-before-action.png` → `scene-05.png`、`scene-06.png` | Descending…，随后下水道介绍 |
| Step 6 `tap 234 264` | `scene-06-before-action.png` → `scene-07.png`、`scene-08.png` | Continue 后真实第一层：Warrior、石砖、水、木桥、楼梯、移动教程 |
| Step 8 `tap 238 160` | `scene-08-before-action.png` → `scene-09.png` | 向左移动一格；楼梯相对 Warrior 向右 32 px |
| Step 9 `tap 270 128` | `scene-09-before-action.png` → `scene-10.png` | 向上移动一格；楼梯相对 Warrior 向右下方各一格 |
| Step 10 `home` | `scene-10.png` → `scene-11.png`、`scene-12.png` | 真正 Android launcher：壁纸、搜索栏及应用图标，不是游戏菜单 |
| Step 12 `reentry` | `scene-12.png` → `scene-13.png`、`scene-14.png`、`scene-15.png`、`native-window.png` | **失败**：连续灰色平面，只有系统时间/电池，未恢复地牢画面 |

六个游戏触摸均有对应 guest 动作回执 rc=0；实际游戏画面和相对楼梯
位置验证两步移动，而非仅把触摸发送当成玩法成功。图层不同或仍在动画过渡
时先拒绝输入或刷新，不重复发送不确定触摸。最终 16 个审核请求/动作记录
中九个 `real_guest_command_sent`（六次游戏触摸、HOME、重入、结束），
四个无输入刷新、两个焦点变化无动作、一个目标变化无触摸。

重入精确复现：第一层从楼梯位置左移一格、上移一格，Android
`KEYCODE_HOME` 后等待真实 launcher，再执行
`am start -W --user 0 -n com.shatteredpixel.shatteredpixeldungeon/com.shatteredpixel.shatteredpixeldungeon.android.AndroidLauncher`。
`runner.log` 中 Step 10 返回 rc=0，状态从 `app 66` 转为
`home 67`，同一 Activity token 77661308 的事件记录为：

- `08:19:08.827 wm_on_resume_called ... RESUME_ACTIVITY`（初次启动）；
- `08:23:07.311 wm_on_paused_called ... performPause`；
- `08:23:07.838 wm_on_stop_called ... STOP_ACTIVITY_ITEM`；
- `08:23:45.828 wm_on_resume_called ... RESUME_ACTIVITY`（重入）。

Step 12 虽有 `Q03_ACTION_END 12 0`，实际 `am start -W` 输出为
`Status: timeout`、`LaunchState: UNKNOWN (-1)`、`WaitTime: 40030`（ms）。
焦点/前景状态恢复为 `app 80`，但该 Activity 记录
`mVisibleRequested=true mVisible=true mClientVisible=true reportedDrawn=false reportedVisible=false`；
后续仍至 `app 103`，重复截图仍然灰屏。原始应用相关日志也有该
SurfaceView BLAST #141 的 `Removing the front of pending jank deque ... to prevent memory leak`
告警；它不是灰屏根因的证明。没有发现本轮 summary 判定的应用 crash/ANR，
但有明确重入超时和视觉故障。生命周期 callback 成功不证明游戏存档恢复，
也不能推断存档文件损坏；**存档重入视觉门禁未闭合**。不修改底层以规避。

本轮未批准在失败画面上的时序采样。`runner.log` 无
`Q03_PRESENT_*` 记录，`q03-present-summary.json` 的
`status=UNAVAILABLE`、`measured_windows=0`，预热和三窗实际运行均为
未开始；没有真实 FPS。原始 runner 状态 `CAPTURES_PENDING_QA`，
不代表玩法闭环 PASS。

### SPD Browser ANGLE（实测 01、02）：真实第一层两步成功，HOME 未触发

**01，证据 `browser-angle-shattered-01/`**：安装和首次启动成功
（`Status: ok`、`LaunchState: COLD`、`WaitTime: 8726` ms）。
实际读图 `scene-00.png`、`end-admission.png` 均为清晰的 SPD
标题及 Enter the Dungeon，但 guest `guest-markers.log` 连续出现
`mCurrentFocus=Window{... ImmersiveModeConfirmation}` 和
`GAME_ADMISSION SYSTEM_MODAL_XML_UNAVAILABLE`，canvas 没有真实可见的
系统确认控件。故只批准无输入的 finish，未进行任何游戏触摸。
原始 summary `BLOCKED_AT_SYSTEM_DIALOG`；未进入第一层、未触发 HOME。
不能因为标题截图有效或 runner 正常结束而认定游戏前景可交互。

**02，证据 `browser-angle-shattered-02/`**：使用现有 opt-in 的 Android
CTS 一次性 fullscreen 教程初始化，仅限此次独立、可丢弃 guest；
`CTS_IMMERSIVE_TEST_VALUE=confirmed`、`CTS_IMMERSIVE_READBACK=confirmed`、
`CTS_IMMERSIVE_INIT_READY` 与 `CTS_IMMERSIVE_RESTORE_POLICY=discard_disposable_trial`
均实际记录在 guest log。没有修改 APK 或通过此初始化发出游戏动作。
安装、启动成功（`Status: ok`、`LaunchState: COLD`、
`WaitTime: 6528` ms）。两轮 guest 日志都显示
`RenderEngine: renderer : ANGLE (WebGPU, WebGPU, )`；这只证明系统
合成器路径，不把它冒充额外的应用 GL renderer 日志。

实际读图与 `scene-actions.json` 对应如下：

| 浏览器真实 canvas 动作 | 审批截图与后继截图 | 实际结果 |
| --- | --- | --- |
| Step 1 `tap 192 274` | `scene-01-before-action.png` → `scene-02.png` | Enter the Dungeon → Choose Your Hero；Step 0 目标动画变化，未触摸 |
| Step 2 `tap 10 75` | `scene-02-before-action.png` → `scene-03.png` | Warrior 立绘、名称及 Start |
| Step 3 `tap 68 270` | `scene-03-before-action.png` → `scene-04.png`、`scene-05.png` | 进入真实下水道加载/介绍，刷新仅等待 |
| Step 5 `tap 234 264` | `scene-05-before-action.png` → `scene-06.png`、`scene-07.png` | 真实第一层，红发 Warrior、石砖、木桶、水池、楼梯与教程 |
| Step 7 `tap 301 164` | `scene-07-before-action.png` → `scene-08.png` | 向右移动一格；楼梯在 Warrior 左方 32 px；Step 6 因镜头变化未触摸 |
| Step 8 `tap 270 196` | `scene-08-before-action.png` → `scene-09.png` | 向下移动一格；楼梯位于 Warrior 左上一格 |
| Step 9、10 底边手势 | `scene-09-before-action.png`、`scene-10-before-action.png` | 目标区域改变，拒绝，两次均无输入 |
| Step 11 顶边手势 | `scene-11-before-action.png` → `scene-12.png`、`scene-13.png`、`end-admission.png` | 真正 canvas swipe 只平移游戏镜头约 80 px，没有显示 Android 导航或 HOME 界面 |

最终共 14 个审批记录：六个真实 canvas tap、一个真实 canvas swipe、
四个目标变化无输入、两个无输入刷新、一个无输入 finish。可见游戏地图
和相对楼梯位置证明两步游戏状态真实推进；与 Native 02 的新地图不同，
不把两个随机生成地图当作同一基准种子。末帧仍为第一层，不是 launcher。
guest 只有初次 `08:11:38.661 wm_on_resume_called ... RESUME_ACTIVITY`
（token 246054613）的 baseline 记录；`Q03_STATE app 1` 至
`app 50`，没有 `home` 或新 pause/stop/resume 证据。
故 Browser 02 的 HOME、pause/stop、存档/重入门禁均未达到；不能判断
真正 HOME 后是否会像 Native 一样重入失败。原始 summary
`ADMISSION_ONLY`，未声称 full compatibility PASS。

Browser 两轮均无 `Q03_PRESENT_*` 记录；各自
`q03-present-summary.json` 均为 `status=UNAVAILABLE`、
`measured_windows=0`，实际预热及 60 s 窗口均未开始，不是短窗口
基准、更不是 0 FPS。至此 SPD 实际尝试次数为 Native ANGLE 两次，
Browser ANGLE 两次；两个后端各有一次真实第一层两步玩法证据，
均无已通过的重入与 per-app present 数值。

### SPD Native ANGLE 第三轮（实测 03）：两步玩法、完整采样、重入迟到画面恢复

证据目录 `native-angle-shattered-03/`。初次启动
`Status: ok`、`LaunchState: COLD`、`TotalTime: 3023`、
`WaitTime: 3144` ms；游戏自己的 `AndroidGraphics` 日志再次显示
ANGLE Metal Renderer、OpenGL ES 2.0 (ANGLE 2.1.1 git hash:
3a08fe158c95)。16 个审核动作中，十个实际 guest 命令（六次游戏触摸、
sample、HOME、reentry、finish）、四个无输入 refresh、两个焦点变化
无动作；实际命令均有 guest BEGIN/END rc=0。

读图流程与回执对应：`native-modal-before.png` → `native-modal-after.png`
实际全屏教程消失。Step 0 `tap 192 274` 进入 Choose Your Hero，
转场渐变时刷新至 `scene-02.png`；Step 2 `tap 10 75` 得到
`scene-03.png` Warrior 名称、立绘及 Start；Step 3 `tap 68 270`
进入 Descending，`scene-05.png` 实际下水道介绍和 Continue；
Step 5 `tap 234 264` 后 `scene-06.png` 显示地图渐入，
刷新 `scene-07.png` 明确为真实第一层（Warrior、石砖、水、木桥、
红书、楼梯及移动教程）。地图与 Native 02 不同，未声称固定随机地图。

Step 7 `tap 270 128`，`scene-07-before-action.png` →
`scene-08.png`：向上移动一格，楼梯出现在 Warrior 下方，地图移动
32 px。Step 8 `tap 302 160`，`scene-08-before-action.png` →
`scene-09.png`：向右移动一格，楼梯相对 Warrior 在左下方各一格。
由实际角色/地图位置变化和输入回执共同确认重复实现第一层两步玩法。
`scene-10.png` 采样后仍为同一地图和相对位置。

#### 第一次 SPD 完整规定时长调度，实际 present 未建立

Step 9 在真实第一层两步之后、HOME 之前开始采集，期间未发送其他游戏输入。
日志完整 `Q03_PRESENT_BEGIN 15 60 3`、WARMUP、三个 WINDOW 与
WINDOW_END OK、最终 Q03_PRESENT_END。实际预热 **15.049766250 s**。
固定 guest CLOCK_MONOTONIC 时间窗每个 60 s，目标均为
`SurfaceView[com.shatteredpixel.shatteredpixeldungeon/com.shatteredpixeldungeon.android.AndroidLauncher](BLAST)#115`（唯一精确游戏
图层）。所有 query rc=0，报告刷新周期 16,666,666 ns（仅显示模式）。
从原始 `q03-present-history.csv` 重算：

| 窗口 | 固定窗 (s) | 实际经过 (s) | 完整查询次数 | 原始行数 | actual=0 | actual=pending | 有限非零 actual | 唯一有限 desired（诊断）/ 窗内 | FPS |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| 1 | 60 | 60.468866833 | 84 | 10,668 | 10,638 | 30 | 0 | 3,394 / 3,241 | UNAVAILABLE |
| 2 | 60 | 60.148355791 | 83 | 10,541 | 10,507 | 34 | 0 | 3,322 / 3,188 | UNAVAILABLE |
| 3 | 60 | 60.166706917 | 83 | 10,541 | 10,516 | 25 | 0 | 3,362 / 3,226 | UNAVAILABLE |
| 合计 | 180 | 180.783929541 | 250 | 31,750 | 31,661 | 89 | 0 | 10,078 / 9,655 | UNAVAILABLE |

每次 query 都有 127 行；所有 ready=0，全部 actual 只有 0 或
9223372036854775807（pending）。与 Unciv Native ANGLE 01 的重复旧
desired 不同，本轮 SPD 采样确有大量**窗内**非零、唯一的 desired
记录；它们仍不是 actual-present，不能从这些记录或 60 Hz 推算游戏
FPS，甚至不能据此确认真实 present 连续性。`q03-present-frames.csv`
仅表头，summary `status=UNAVAILABLE`、`measured_windows=0`、
`standard_q03=false`，三个窗均无 metrics。完整采集调度确实执行，
但未通过可用 per-app present 时序门禁。

#### HOME、重复超时灰屏、末次画面迟到恢复（重要）

Step 10 HOME 后 `scene-11.png`、`scene-12.png` 为真正 Android
launcher。guest 从 app 转 `home 73` 并持续至 `home 81`；同一
Activity token 194264751 的原始事件：

- `08:59:05.162 wm_on_resume_called ... RESUME_ACTIVITY`（初次启动）；
- `09:07:01.439 wm_on_paused_called ... performPause`；
- `09:07:01.945 wm_on_stop_called ... STOP_ACTIVITY_ITEM`；
- `09:07:29.939 wm_on_resume_called ... RESUME_ACTIVITY`（重入）。

Step 12 真正 `am start -W` 在宿主观测 T+562.597 s 开始；输出
`Warning: Activity not started, its current task has been brought to the front`、
`Status: timeout`、`LaunchState: UNKNOWN (-1)`、
`WaitTime: 40026` ms，虽 shell rc=0 和后续 `Q03_STATE app 82`，
`scene-13.png`（T+601.427 s）、`scene-14.png`（T+607.624 s）及
`scene-15.png`（T+632.081 s）均为真实灰色画面，三个 PNG 的
SHA-256 相同。Step 15 当时灰屏审核决定结束。与 Native 02 独立复现
相同的约 40 s reentry timeout 和持续灰屏现象。

**但本轮终点与 Native 02 不同，必须区分。**
实际打开末次 `native-window.png`（T+650.449 s，距最后灰屏
18.368 s、距宿主观测 reentry 开始 87.852 s），画面已迟到恢复为
真实原第一层：同一河流、木桥、红书、石砖，Warrior 在原位置，楼梯
仍在其左下方各一格。宿主终点 PNG 包含窗口标题栏及 2× 像素尺寸，
不能直接以文件 hash 对比 guest 尺寸截图；人工读图及操作者的
归一尺寸比较均确认相同布局与位置（楼梯区域精确匹配）。原始
`operator-visual-review.md` 保留该迟到纠正，未改原始审批/证据。
这证明本轮**热重入后可见游戏状态最终出现**，不是永久灰屏结论。
但无法确定两次截图之间的准确恢复时刻，未在恢复后再做真实输入，
且发生约 40 s 超时、长时间灰屏，故不声称及时/稳定/可互动重入；
也无冷重启或磁盘持久存档证明。原始 summary 仍为
`CAPTURES_PENDING_QA`、`compatibility_pass=false`，未报告相关
crash/ANR。三次 Native ANGLE SPD 实测中，02/03 两次真实第一层
两步均成功；两轮均发生 reentry timeout，02 终点仍灰，
03 终点迟到恢复。无有效 FPS、无完整 Q03 PASS。

### Unciv Native ANGLE（实测 01）：固定地图、可互动热重入；全调度但 present 不可用

证据相对目录 `native-angle-unciv-01/`。安装和初次启动成功，
`Status: ok`、`LaunchState: COLD`、`TotalTime: 4022`、
`WaitTime: 4288` ms；应用自己的 `android-trial/output/logcat.txt`
记录 `AndroidGraphics: OGL renderer: ANGLE Metal Renderer` 及
`OGL version: OpenGL ES 2.0 (ANGLE 2.1.1 git hash: 3a08fe158c95)`。
本轮共 31 个截图审核/动作记录，26 个实际 guest 命令回执、3 个无输入
刷新、2 个焦点变化无动作；所有已发送动作均有顺序对应的
`Q03_ACTION_BEGIN/END` 且 rc=0。实际游戏状态以截图为准。

#### 真实固定地图路径

- `native-modal-before.png` → `native-modal-after.png`：实际 Android
  全屏提示，经读图审批的 GOT IT 触摸消失。语言页 English (100%)、
  Français、Bahasa Indonesia、Italiano 文字及 Pick language 可辨。
  `scene-00-before-action.png` → `scene-01.png`：真实 Pick language
  (`tap 499 296`) 进入可辨读的 Version 5.0.5 主菜单。
- `scene-01-before-action.png` → `scene-02.png`、`scene-03.png`：
  真正 Start new game (`tap 110 160`)，等待新游戏设置出现。
  `scene-03.png` → `scene-04.png` → `scene-05.png`：实际 World Size
  下拉菜单选 Tiny。设置为 Generated、Rectangular、Pangaea、
  Default resources、Quick、Prince、Civ V - Gods & Kings，文明列表
  保持 Random，故未证明随机文明/起点可以跨后端完全复现。
- `scene-05.png` → `scene-06.png` 至 `scene-10.png`：真实滚动
  Map Options、点击 Advanced Settings 再滚动至 RNG Seed 项。
  `scene-11.png` 至 `scene-16.png`：真实 IME 输入框、长按退格清除、
  移动光标、输入文本 `49301`；`seed-ime-inspection.png` 只是标记的原图
  放大检查，未替代原图。`scene-17.png` 和
  `scene-17-before-action.png` 显示已提交的实际 RNG Seed **49301**。
- `scene-17-before-action.png` → `scene-18.png`、`scene-19.png`：
  Start game (`tap 503 295`) 经过 Working… 后进入真实生成地图。
  `scene-19.png` 至 `scene-22.png` 经真实触摸关闭两页教程及
  Hiawatha of Iroquois 介绍。地图左上显示 Iroquois，回合 0、4000 BC，
  六边形地块及单位清晰可见。
- `scene-22-before-action.png` → `scene-23.png`：
  Step 22 `tap 304 176` 选中相邻 Grassland，显示实际移动确认箭头。
  Step 23 `tap 302 154` 后 `scene-24.png`：Warrior 移动点从
  **2/2 → 1/2**、其位置变化、显示更多海陆地形，教程由 Move a unit!
  变成 Found a city!。由真实单位位置/移动点及教程同时证明玩法状态推进。

#### 完整采集调度实测，但没有有效游戏 present

在已人工审验的 `scene-24.png` 状态批准 Step 24 sample；期间无其他
游戏输入。实际命令日志有 `Q03_PRESENT_BEGIN 15 60 3`、
`Q03_PRESENT_WARMUP 1020650910611000 1020665947408125`，
三组完整 WINDOW/ELAPSED/END OK 及 `Q03_PRESENT_END`；
实际预热 **15.036797125 s**。三窗半开区间各精确 60 s，以下实际经过
时长含最终跨过边界的查询完成时间，使用 guest CLOCK_MONOTONIC。
唯一目标均为
`SurfaceView[com.unciv.app/com.unciv.app.AndroidLauncher](BLAST)#115`，
所有查询均 rc=0，刷新周期 16,666,666 ns（仅显示模式，不是游戏 FPS）。
从原始 `q03-present-history.csv` 重算如下，保留滚动历史的重复原始行：

| 窗口 | 固定窗 (s) | 实际经过 (s) | 完整查询次数 | 原始行数 | actual=0 | actual=pending | 有限非零 actual | 唯一有限 desired（诊断）/ 窗内 | FPS |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| 1 | 60 | 60.497807959 | 90 | 11,430 | 11,430 | 0 | 0 | 127 / 0 | UNAVAILABLE |
| 2 | 60 | 60.729881792 | 89 | 11,303 | 11,303 | 0 | 0 | 127 / 0 | UNAVAILABLE |
| 3 | 60 | 60.358189542 | 88 | 11,176 | 11,176 | 0 | 0 | 127 / 0 | UNAVAILABLE |
| 共计 | 180 | 181.585879293 | 267 | 33,909 | 33,909 | 0 | 0 | 同一批 127 / 0 | UNAVAILABLE |

每次历史均 127 行；全部 33,909 个 actual 和 ready 为 0，pending
actual 为 0。第一列 desired 每行非零，但全程仅同一批 127 个唯一旧值
（最小 1020528010441041 ns、最大 1020628080341083 ns，
均在首窗开始 1020666513436041 ns 之前）。它们只是滚动历史的重复
desired 记录，连窗内新 desired 都未证明；绝不能用 33,909、267、
127 或 60 Hz 计算游戏 FPS。`q03-present-frames.csv` 仅有表头，
summary `status=UNAVAILABLE`、`measured_windows=0`、
`standard_q03=false`，三个 window collector_status 都为 OK 但各自
metrics=null、status=UNAVAILABLE，原因是无 completed actual-present 及
窗内不足两个新实际 present。**已跑完规定时间调度，不是完成可用
Q03 标准基准**。采样前后 `scene-24.png` 和 `scene-25.png` 图像一致。

#### 真实 HOME 与可互动热重入

Step 25 HOME 后 `scene-26.png` 是焦点转换间残留游戏帧，未作批准依据；
`scene-27.png` 是实际 launcher（壁纸、搜索栏、系统图标）并与
guest `home 180` 至 `home 189` 状态对应。同一 Activity token
139783186 的生命周期证据如下：

- `08:27:14.392 wm_on_resume_called ... RESUME_ACTIVITY`（初次）；
- `08:40:30.269 wm_on_paused_called ... performPause`；
- `08:40:31.414 wm_on_stop_called ... STOP_ACTIVITY_ITEM`；
- `08:41:01.086 wm_on_resume_called ... RESUME_ACTIVITY`（重入）。

Step 27 的真实 `am start -W` 输出 `Status: ok`、
`LaunchState: HOT`、`TotalTime: 184`、`WaitTime: 205` ms，
回到 `app 190`。过渡中的 `scene-28.png` 焦点尚未同步，不单独
据此决定；`scene-29.png` 已有当前 app focus 及完全相同玩法状态，
`scene-24.png`、`scene-25.png`、`scene-29.png` 三张 PNG SHA-256
均为 `b626b098480d0503b0ea951673c4f632de0179f84641d1e4a90b93333fa3ec08`。
进一步验证而非仅认定保留帧：Step 29 真实 `tap 485 60`（Next unit），
`scene-29-before-action.png` → `scene-30.png` 选中 Settler，
移动点 2/2、1 unit idle，Found city 可见；最终
`native-window.png` 也确认该 Settler 及地图。**固定 seed 地图玩法及
热 Activity 重入后仍可交互的状态恢复得到验证**。
未执行进程冷杀、持久化 /data 后重新启动或从磁盘载入存档，故不声称
冷重启磁盘存档持久性。原始 summary `CAPTURES_PENDING_QA`，
`compatibility_pass=false`，未报告相关 crash/ANR；音频未验收，
无有效 per-app FPS。本轮是一次完整的真实尝试，不以时间调度完成替代
时序数据可用性，也不以热重入替代冷持久化。

### Unciv Browser ANGLE（实测 01）：语言/菜单/固定 seed UI 成功，预定门禁前停止

证据相对目录 `browser-angle-unciv-01/`。本轮使用现有 disposable guest
的 CTS 一次性 fullscreen 教程初始化；guest 日志显示
`CTS_IMMERSIVE_TEST_VALUE=confirmed`、`CTS_IMMERSIVE_READBACK=confirmed`、
`CTS_IMMERSIVE_INIT_READY` 和丢弃该 trial 的恢复策略。普通 APK 安装
`INSTALL_RC=0`，初次启动 `Status: ok`、`LaunchState: COLD`、
`TotalTime: 6497`、`WaitTime: 6713` ms；
`RenderEngine: renderer : ANGLE (WebGPU, WebGPU, )` 仅是系统合成器
证据，未声称获悉单独的应用 GL renderer 日志。

本轮逐截图人工复核的真实 UI 路径：

- `scene-00.png` 至 `scene-02.png`：English (100%) 已高亮，
  Français、Bahasa Indonesia、Italiano 等语言文字清晰；初次目标
  变化未触摸，重新审验稳定的真实 Pick language 按钮。Step 2
  `tap 481 290` 的实际 canvas 触摸使 `scene-03.png` 显示
  Version 5.0.5 主菜单。地图背景尚加载的 Step 3 被拒绝，无触摸；
  `scene-04.png` 显示已渲染背景，Step 4 `tap 110 160`
  真正 Start new game，刷新等待，`scene-06.png` 出现实际新游戏设置。
- `scene-06.png` 至 `scene-10.png`：实际 World Size 下拉框。
  预览图生成导致下拉布局发生变化，旧目标 Step 7 拒绝无触摸；
  重新打开当前下拉后 Step 9 `tap 296 224` 选中 Tiny。与 Native 同样
  显示 Generated、Rectangular、Pangaea、默认资源、Quick、Prince、
  Civ V - Gods & Kings，文明位依然 Random。
- `scene-10.png` 至 `scene-15.png`：首次滚动目标变化拒绝，
  随后真实 canvas scroll、Advanced Settings 点击及滚动露出 RNG Seed。
  `scene-15-before-action.png` → `scene-16.png`：实际 seed 字段
  激活，光标可见；待 `scene-17.png` 真正 Android IME 出现，
  才用真实画面中的键盘控件长按退格及切换数字键盘。
- `scene-18.png` 至 `scene-20.png` 的原始输入框仍有一个尾数 3；
  根据当前画面调整，不虚构清空成功。真实数字按键 4、9（Step 20、21）
  与移动光标（Step 22），之后真实数字按键 0、1（Step 23、24），
  经 `scene-21.png`、`scene-22.png`、`scene-23.png`、
  `scene-24.png` 观察中间值 43、49 后带尾数 3、493、4930，
  `scene-25.png` 显示 49301。Step 25 `tap 501 269`
  真正 IME 确认；`scene-26.png` 清晰显示提交后的 RNG Seed
  **49301**。`seed-ime-inspection.png` 仅为标记的原始 PNG 放大检查。
- Step 26 已针对当前 Start game 按钮申请真实输入，但
  `scene-26-before-action.png` 与 `scene-26.png` 目标区域不符合
  精确一致性门禁，`scene-actions.json` 明确
  `target_changed_no_touch`，未发出此触摸。`scene-27.png`
  和 `end-admission.png` 均仍为实际新游戏设置页，seed 49301，
  没有生成后可操作地图或单位。因此不是 Start game 游戏无响应；
  该输入根本未发出，不能判定应用或 runtime 在地图生成处失败。

本轮 28 个审核动作记录：15 次真实 canvas tap、4 次真实 canvas swipe、
5 次目标变化拒绝而未输入、3 次无输入 refresh、1 次无输入 finish。
预先声明的 guest 生命周期测试为 heartbeat **120**、HOME hold 45 s，
且采样顺序为先采集再 HOME（`Q03_SCHEDULED_PREDECLARED 120 45`）。
在仍处于设置页时，操作者于 heartbeat 117 批准 finish；
最后记录 `Q03_STATE app 119`，在 heartbeat 120 前结束，未触发任何
预定采集或 HOME。只有 baseline 的
`08:46:16.161 wm_on_resume_called ... RESUME_ACTIVITY`（token 4566719），
无 home、pause、stop、新 resume 或重入。

配置计划为 **15 s 预热 + 20 s × 3** 的短窗口诊断（Browser 请求
30 fps），但实际无 `Q03_PRESENT_*` 记录，预热与三个采样窗均未开始；
`q03-present-history.csv`、`q03-present-frames.csv` 都只有表头，
summary 为 `UNAVAILABLE`，`measured_windows=0`、
`standard_q03=false`，FPS 不可用而非 0。终止是为了防止在非玩法画面
上采样/触发生命周期，并非实证游戏卡死或 runtime crash；
原始 summary `ADMISSION_ONLY`、`compatibility_pass=false`，
未报告相关 crash/ANR。固定 seed 配置已经真实完成，地图创建、玩法动作、
存档重入与时序均仍未闭合，需另轮有足够操作时限的真实尝试。

### Unciv Browser ANGLE（实测 02）：固定地图、可互动热重入，短窗口仅有旧历史

证据目录 `browser-angle-unciv-02/`。仍使用独立 disposable guest 内
既有 CTS fullscreen 教程初始化，有实际 confirmed readback。APK
正常安装（`INSTALL_RC=0`），初次启动 `Status: ok`、
`LaunchState: COLD`、`TotalTime: 6754`、`WaitTime: 6971` ms。
guest `RenderEngine` 报告 ANGLE (WebGPU, WebGPU, )；仅证明该
系统合成器路径，不替代应用 GL renderer 日志。40 个审核动作记录中
22 次真实 canvas tap、4 次真实 canvas swipe、10 次无输入 refresh、
2 次目标变化无输入、1 次预定生命周期开始无 canvas 触摸、
1 次无输入 finish。

#### 固定 seed 创建地图及真实单位移动

独立打开实际关键 PNG、真实输入前后帧和终点，结合
`scene-actions.json`、`operator-visual-review.md` 复核：

- `scene-00.png` 至 `scene-02.png`：清晰语言列表、English (100%)；
  Step 0 目标变化拒绝，Step 1 `tap 499 285` 真实 Pick language，
  Version 5.0.5 主菜单出现。刷新待背景地图渲染，Step 3
  `tap 110 160` Start new game，`scene-05.png` 至 `scene-07.png`
  新游戏设置和预览逐步渲染。
- `scene-07.png` → `scene-08.png` → `scene-09.png`：当前
  World Size 下拉及 Tiny 真实选择。预览变化使一次滚动拒绝，无输入；
  其后真实滚动、Advanced Settings 点击和滚动至 RNG Seed，
  `scene-10.png` 至 `scene-14.png`。
- `scene-14.png` 至 `scene-19.png`：实际 seed 输入字段激活，
  等真实 Android IME 可见后移动光标至末尾，长按实际退格清除，
  点击 ?123 数字键盘。Step 19–23 依次真实点击 4、9、3、0、1，
  `scene-20.png` 至 `scene-24.png` 实际数字逐个增加。
  Step 24 `tap 501 269` IME 确认后 `scene-25.png`
  的 RNG Seed **49301** 清晰可读。地图参数为
  Tiny / Generated / Rectangular / Pangaea，文明仍为 Random；
  同 seed 和地图参数但不声称相同文明、起点或跨后端严格 matched route。
- Step 25 `tap 503 284` 的当前可见 Start game 按钮目标稳定，
  实际触摸成功。`scene-26.png` 至 `scene-28.png` 逐图等待
  Working…；`scene-29.png` 显示实际生成地图与 Welcome 教程、
  Japan、turn 0 / 4000 BC，与 Native ANGLE 01 的 Iroquois 不同。
- Step 29 真实 Close 首个教程，`scene-30.png` 出现第二教程。
  Step 30 T+921.534 s `tap 270 181` 后，`scene-31.png`、
  `scene-32.png`、`scene-33.png` 持续显示绿色高亮的 Close，
  不把高亮作为页面已关闭。当前可见目标再审验，Step 33 T+1006.264 s
  `tap 270 182`（相隔 84.730 s），`scene-34.png` 才出现
  Oda Nobunaga of Japan 介绍；Step 34 `tap 270 258`
  Let's begin 后 `scene-35.png` 真正可操作地图。第二教程首次
  触摸未产生页面转换，第二次才观测到推进；不把该延迟掩盖为一次成功。
- Step 35 `tap 302 178`，`scene-35-before-action.png` →
  `scene-36.png`，选中相邻 Plains/Forest/Silk 六边形并出现移动箭头。
  Step 36 `tap 302 154`，`scene-36-before-action.png` →
  `scene-37.png`，Warrior 移至选定地块、地图显示更多地形，
  idle units 由 2 变 1，教程从 Move a unit! 变成 Found a city!，
  自动选择 Settler 2/2。真实玩法推进已观察到，而非仅命令发送成功。

#### 短窗口 pre-HOME 采样：有限 actual 均为旧的重复历史

此轮预先声明 heartbeat **200**，采样先于 HOME、guest HOME hold
45 s。实际 `scene-37.png`、`q03-scheduled-pre-home.png`（T+1223.929 s）、
`q03-pre-home-sample-warmup.png`（T+1230.047 s）均经读图确认同一
推进后的 Japan 地图、Settler/Found city 状态，采样期间无其他
游戏输入。Browser 以预设短诊断运行 **15 s + 20 s × 3**，其实际
guest 预热 **15.161040 s**。有完整
`Q03_SCHEDULED_PRE_HOME_SAMPLE_BEGIN`、`Q03_PRESENT_BEGIN 15 20 3`、
三个 WINDOW/ELAPSED/END OK、`Q03_PRESENT_END`，
及 scheduled sample rc=0/end。
目标为唯一精确游戏图层
`SurfaceView[com.unciv.app/com.unciv.app.AndroidLauncher](BLAST)#111`，
实际刷新周期 33,333,333 ns（Browser 请求 30 fps，仅显示模式）。
从原始 `q03-present-history.csv` 重算：

| 窗口 | 固定窗 (s) | 实际经过 (s) | 完整查询次数 | 原始行数 | actual=0 / pending | 有限非零 actual 行数 | 唯一有限 actual（历史）/ 窗内 | 唯一有限 desired（诊断）/ 窗内 | FPS |
| --- | ---: | ---: | ---: | ---: | --- | ---: | ---: | ---: | --- |
| 1 | 20 | 20.580620 | 18 | 2,286 | 0 / 0 | 2,286 | 120 / 0 | 127 / 0 | UNAVAILABLE |
| 2 | 20 | 21.307830 | 19 | 2,413 | 0 / 0 | 2,413 | 120 / 0 | 127 / 0 | UNAVAILABLE |
| 3 | 20 | 21.265315 | 19 | 2,413 | 0 / 0 | 2,413 | 120 / 0 | 127 / 0 | UNAVAILABLE |
| 合计 | 60 | 63.153765 | 56 | 7,112 | 0 / 0 | 7,112 | 同一批 120 / 0 | 同一批 127 / 0 | UNAVAILABLE |

与 Native 的 actual=0/pending 情形不同，这次每条 actual、desired、
ready 均有限非零。然而每次查询返回**完全相同的 127 项实际
present 序列**（120 个唯一值，7 处相邻相等、无反序），严格递增
要求未满足；三个窗均无新实际时间戳。actual 最小
844975050005 ns、最大 1080075047654 ns；第一窗开始
1248081310000 ns，最新历史 actual 也早于开窗约 168.006 s。
desired 的相同 127 个旧值范围 844833810000–1080068180000 ns，
同样都不落在任一窗口。七千余行不能冒充新帧，也不能以 120 个旧
实际时间戳或 30 Hz 推算本次游戏 FPS。`q03-present-frames.csv`
仅表头；每窗 `actual-present history is not strictly increasing`
及 `fewer than two new completed presents within window`，
metrics=null、status=UNAVAILABLE；整体 `measured_windows=0`、
`standard_q03=false`。这是**实际运行过的非标准短窗口诊断**，
不是标准 15+60×3，更不是有效 FPS。

#### 预定 guest HOME / 45 s hold / HOT 重入与建城

本轮明确采用预定 guest shell 生命周期输入而非 Browser canvas HOME
手势成功。记录 `Q03_SCHEDULED_PREDECLARED 200 45`，采样结束后
`Q03_SCHEDULED_HOME_BEGIN 200`、`Q03_SCHEDULED_HOME_RC 0`、
`Q03_SCHEDULED_HOME_HOLD_BEGIN 45` 与对应 END；实际
`q03-scheduled-home.png`（T+1346.481 s）是 launcher、搜索栏及
Android 系统导航，不是游戏。guest 状态 home 201，同一 Activity
token 259917214 的事件：

- `09:13:03.624 wm_on_resume_called ... RESUME_ACTIVITY`（初次）；
- `09:31:44.231 wm_on_paused_called ... performPause`；
- `09:31:46.894 wm_on_stop_called ... STOP_ACTIVITY_ITEM`；
- `09:32:42.156 wm_on_resume_called ... RESUME_ACTIVITY`（重入）。

预定 reentry 命令返回 rc=0、`Status: ok`、`LaunchState: HOT`、
`TotalTime: 1035`、`WaitTime: 1164` ms；`app 202` 和
`Q03_SCHEDULED_COMPLETE` 可见。实际 `q03-scheduled-reentry.png`
（T+1412.940 s）和 `scene-38.png` 均为同一推进后地图、Settler 2/2
及 Found city，两个 PNG SHA-256 一致
`e8cdcbb42c839815016ba26385ce35c7b5eef1ecde1c0b0233ec3f72057d1403`。
进一步验证真实互动：Step 38 `tap 40 176`（Found city）经
`scene-38-before-action.png` → `scene-39.png` 在当前地图
**成功建立京都（Kyoto）**，出现城市名、领土边界/城市图标，
Pick a tech! 与 Pick construction 及 Enter the city screen! 教程。
`end-admission.png`（T+1467.692 s）实际终点仍为京都地图。故
本轮完成固定 seed 地图真实玩法、guest HOME/pause/stop、热重入可见
状态恢复和真实重入后互动，不能仅以 retained frame 解释；没有证明
Browser canvas HOME 通路（本试验使用 guest shell），也没有冷重启
磁盘存档持久性证明。原始 summary `ADMISSION_ONLY`、
`compatibility_pass=false`，未报告相关 crash/ANR，无 FPS。

## 构建、回归与证据完整性

- `build-logs/build-provenance.json`：从完整基线
  `0e3f53bededca63268cb9deffad4c33e5f652925` 分别进行干净 git archive
  源码构建。Native Release 3m、AArch64Jit=ON、FiberGuestI386=false；
  Browser Release 1.5m、WasmBlockJit=ON、PodishBootProfile=true、
  FiberGuestI386=false。SDK 12.0.100-alpha.1.26604.107；Native LLVM 21，
  独立 SDK/Home/TMPDIR（尾斜杠已处理），两端 publish exit 0。
- 固定 Round-2 NFC rootfs 经过 `--round2-nfc` verifier；固定 SPD/Unciv
  APK SHA-256、签名和 API33 AAPT/APK signer 预检通过。Godot 仅预检。
  Browser 三件匹配 ANGLE WebGPU module 资产直接复制并核对 SHA-256，
  没有修改签名 APK 或生产构建源码。
- 输入源与副本的前/后 SHA-256 核对全部通过（66/66 条）；
  `inputs/provenance.json`、`inputs/sha256.txt`、
  `build-logs/final-input-check.log`、CLI 和 Browser publish 的逐文件
  摘要自检保留于证据目录。未就地改动既存输入目录。
- 最终 Python：Android 26/26、games 72/72、GLES 17/17，合计 115/115；
  实际构建测试 clock helper，Native ANGLE、Native Zink、Browser 默认/预声明
  重入后与 HOME 前五种 guest 脚本均 `sh -n` 通过；`git diff --check` 通过。
  日志见 `build-logs/python-regression-final-status.txt` 及个别套件日志。
- 相关 .NET 最终回归：Fiberish.Tests 2615 pass / 1 skip，
  Fiberish.X86.Tests 3277 pass，SilkFS 14、Wayland 49、Pulse 53、
  PerfTools 32 均 pass，合计 **6040 pass / 1 skip / 0 fail**。
  初次误用仅 AArch64 的发布预设执行含 i386 的两套测试，exit 1 已保留；
  随后独立 dual-arch 重跑两套通过，而不是删掉失败日记或降低断言。
  见 `build-logs/test-status.txt` 及 `test-dual-*`、其他测试日志。
- 外部证据保存当前审核的原始截图、操作请求/审批、真实 guest 回执、
  原始 per-app 三列历史、独立实际帧 CSV/summary 和 `operator-visual-review.md`。
  所有失败与未闭合点按实测登记；未用 desired/refresh/readback 代替 FPS，
  未修改 runtime/CPU/ANGLE/kernel 或主兼容性跟踪文档。
- 最终 `sha256.txt` 覆盖证据树 2195 项常规文件；在证据根执行
  `shasum -a 256 -c sha256.txt` 全部 2195/2195 OK、exit 0，见
  `sha256-verification.log`。范围见 `manifest-scope.txt`（排除仅用于构建的
  scratch 源码、SDK、构建 home/tmp/cache、符号链接和 manifest/自检日志本身）。
- `host-info-scan.json` 为 **CLEAN_NO_HOST_INFO**：704 项生成文本扫描、
  0 命中待处理、0 处需脱敏；对待提交 14 项代码/文档另作主机信息扫描，
  亦为 CLEAN_NO_HOST_INFO。保留原始证据和失败原因，不在本报告写真实账号、
  主机名、worktree 绝对路径或内网 IP。
