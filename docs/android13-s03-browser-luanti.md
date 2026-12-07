# Android 13 Stage 2：Browser S03 与 Luanti 5.18.1 独立验收

## 范围与输入

本次验收使用 `b44e29e6388840e7bc0851aaedbc1461230399f2`（包含
`744e86cc` 的 Fiberish VFS 挂载点身份修复）。新证据目录为
`/private/tmp/podish-s03-luanti-verify.nyh3uI/`，以下路径相对于该目录。
没有修改 Fiberish、Podish、AOSP 构建、P02/P03 或通用游戏 runner，也没有
碰触 Godot Native Vulkan。只新增独立诊断工具及此专报。

| 输入／运行时 | SHA-256 |
|---|---|
| Stage 2 native-rootfs.tar（4130 条目，0 whiteouts） | `359acc83e6913313e98d332c467f230c59b20a35403ce0d2c74d5cc52797d0fe` |
| Stage 2 browser-rootfs.tar（4037 条目，0 whiteouts） | `1ffd418463afe10887b84424d8be76e6a69debd4e2978064d55d5b7844546579` |
| Stage 2 Browser lifecycle image.json（原三层均 0 whiteouts） | `22e24e355de1934e9bb84778dfa4b35fbfb55d2131781992491ca826722672c2` |
| 新构建 cli/Podish.Cli.dll | `9d3808d976b5953264a9ed581ed520b672b4ee5b3d4dc62374273449b5c2d729` |
| 新构建 cli/libfibercpu.dylib | `37370020fd963040c9862e471fb7ef16d242d99f2270272b243d0ad51306bc60` |
| 新构建 Fiberish.Core.o8yb3413v4.wasm | `18c5485ab852240f7d15b471204377aff640ced246bee6cbeecbc475c8047d79` |
| 新构建 Podish.Browser.ynsr79ol2z.wasm | `224b3630e2d380179e207d9f68e14b8e0d397a555891ff6267f833f1a4884654` |
| 新构建 Podish.Browser.r2r.m9zrvdwa6m.wasm | `b6c1789ecea89b53a076d3197185c9fd264b64e98682160d13f3f0b354479517` |
| 新构建 dotnet.native.od74xo2tdq.wasm | `5c7f10c1b7c6d6193220d3175ab08d25d267624c9b63254158ad4626ed02878d` |
| 已验证配套 ANGLE WebGPU wasm | `26798850c38dac1bdb54f64fb81f832b275fc51e60a06f396cb84a2d71f47c64` |
| 原 StorageProbe APK（只读复制） | `275fc07bf009709328888a41a19b2702fd87d5bbd5c137851157043e3ba7373c` |
| 固定 Luanti 5.18.1 ARM64 APK | `c421f0afa5ff25c0473c5df764ec1b38dc76090de58e4a490c633eaa6c1dfdc1` |
| Luanti signer 证书 | `5323d1a1b4f68be97639eec667edf7e4e1741a8cf5223d1792da5d1f1d6e41a7` |

`build.sh` 以该提交的 `git archive` 在新目录中重编 Release CLI（AArch64
JIT/3m）与 WASM（WasmBlockJit/1.5m/PodishBootProfile），两者成功；
`input-audit.json` 校验原 Stage 2 镜像哈希与 tar whiteout；Native fixture
由原 `android/prepare-stage2-native-fixture.py` 生成，证明在
`stage2-fixture/fixture-provenance.json`。Browser 游戏和 S03 使用同一
次新 publish，WebGPU 资产使用既有匹配的只读副本。原 APK 与原镜像没有
重签、改包或更换。原 Native/Vulkan 路径没有执行。

## Browser S03

新增 `tests/android/browser-s03.py`、`browser-s03-probe.sh`、
`test_browser_s03.py` 和原合成 APK 的 Java / manifest 源码。独立 adapter
只在新的 OCI overlay 内覆盖 **诊断** rc 的 logcat 标签，加入
`vold:V StorageManagerService:V StorageSessionController:V Stage2Storage:V`；
原 P03 runner 和原镜像不变。持续采集从 logd 启动开始的日志，最后再取
上述标签的 logcat snapshot。probe 不自行 mount、chmod、chown 或为 app
建目录；APK 使用真实 Android API，脚本只读取/核对 app 创建的文件、
以 app UID 写独立卷标记，并以 UID 2000 验证拒绝。

### 临时 guest：PASS

首轮软件显示 guest 的 `dumpsys mount` 已报告
`emulated;0 state=MOUNTED`，但 10s 的 `sm` Java CLI 观察窗口不够，
probe 按失败退出（`s03/boot-1.log`）；没有将缺失的观察误称为通过。
复测使用 Stage 2 lifecycle 硬件 ANGLE WebGPU 临时 guest，与较长的
有界 CLI deadline；`s03-retry/boot-1.log` 和
`s03-retry/results.json` 记录全部断言：

- `emulated;0 mounted null`，且真实 `vold`／
  `StorageManagerService` logcat 中没有 bind mount EBUSY。
- APK `PASS uid=10064 dir=/storage/emulated/0/Android/data/org.podish.tests.stage2storage/files state=mounted bytes=19`。
- 三视角 `/storage/emulated/0`、`/mnt/user/0/emulated/0`、
  `/data/media/0` 的 app 目录均为设备/inode `2050:1957`、
  `10064:10064:0700`；文件均为 `2050:1959`、
  `10064:10064:0600`，内容 `stage2-storage-test`。
- 真实 `su 2000 id` 后，每个视角的读和新文件写均返回
  `Permission denied`，无负向文件残留。
- `sm unmount emulated;0` → `unmounted` → `sm mount emulated;0` →
  `mounted`，复查上述三视角 inode、权限、内容不变，
  `S03_REMOUNT_PASS`、`S03_SYNC_COMPLETE`、`S03_PASS`。
  stop control 后有退出确认（code 1 为用户选择的 stop 路径，
  不是假称 Android 自然 poweroff）。

临时 guest 证据哈希：
`s03-retry/boot-1.log` =
`a5db75d465f4e9171b9099c9df35a4ad2a97e98afb94bdd236f66572a3f50eaf`。

### 持久 OPFS SilkFS

无显式配额（0）的独立软件 guest 首次试验已报告 mounted，
但真正的 PackageInstaller 拒绝安装：`Requested internal only, but not
enough space`（`s03-retry/boot-2.log`）。SilkFS 的无限 OPFS 卷没有同步
主机容量查询；不修改容量计算、不绕过安装 gate。改为产品设备配置支持
的真实逻辑配额 2 GiB（2147483648 bytes），使用全新的 Browser profile
和 OPFS id 进行验收；首次 `df -k /data` 真实返回 2097152 blocks，
5504 used、2091648 available。

使用同一个 localhost origin 和 Chrome profile，但每次创建新 page 与
新 emulator worker，首次写入后先 guest `sync`，再真实 stop control
确认退出、terminate worker 才冷启动。冷启动脚本先检查原 marker/卷标和
权限，不安装、不运行 APK。A 初始→A 冷启动→独立 B 初始→A 再冷启动，
各阶段原始 kmsg 和 console 分开保存。

**四次 OPFS boot 全部 PASS**（`s03-opfs.exit=0`）：

| 卷与阶段 | 目录/文件设备:inode（三视角一致） | UID:GID:mode | 秒（仅诊断耗时） | 证据 | SHA-256 |
|---|---|---|---:|---|---|
| A 首次写入 | 2054:1845 / 2054:1847 | 10064:10064:0700/0600 | 422.084 | `s03-opfs/boot-1.log` | `0ebb0a003284420b24ca6fa2b52e011e68dea2d595c406c6c6683b39a427a251` |
| A 冷启动未重跑 APK | 2054:1845 / 2054:1847 | 10064:10064:0700/0600 | 281.083 | `s03-opfs/boot-2.log` | `4646b097419383e451b661601fe66f46839141f8abfd3de6de09ef3ffc49978f` |
| B 首次写入 | 2054:1840 / 2054:1842 | 10064:10064:0700/0600 | 288.861 | `s03-opfs/boot-3.log` | `c5e6299785e38e72abd7e20224c963ffec1c646c73a903033658cfe29d1eee68` |
| A 冷启动未重跑 APK | 2054:1845 / 2054:1847 | 10064:10064:0700/0600 | 226.911 | `s03-opfs/boot-4.log` | `4babed07b61f9772e66dd56c5284c97df2e90987f9e3505b630219f24c1e216e` |

A 首次及两次冷启动的三视角 stat 完全相同；B 首次看到 marker/tag
均不存在，写 B 后 A 再冷启动仍读 A；所有阶段 UID 2000 读/写
拒绝、marker 内容一致、同步完成，实际 logcat 无 bind EBUSY。
`s03-audit.json` 独立复核五个成功 boot 的原始证据（临时加四次 OPFS），
逐 boot 存储 vold／StorageManagerService 记录数及 logfile 哈希。
关闭最后一个 guest 后，使用只读 Browser OPFS API 直接枚举同 origin
的两个 volume 目录，`opfs-census.json` 记录：

- `s03-A/metadata.sqlite3` 925696 bytes、124 个 live payload entries，
  SHA-256 `dbd20912107be03678a9b6dfb06331fd24e27d6806cc4d857f126fd6fb974a49`。
- `s03-B/metadata.sqlite3` 765952 bytes、117 个 live payload entries，
  SHA-256 `a226888f089bd6a639a29282c89457b7c746421c237c0587c6eb7e3933f22408`。

**S03 只针对单 namespace 的 app-specific external storage**；不代表
全量 per-app FUSE/scoped-storage、MediaProvider 任意公共媒体目录、
外置 SD 卡或跨 namespace Android 安全语义等价。仍观察到早期
vold 缺默认 fstab／尚未创建目录、StorageSessionController 无
storage user connection 等日志，不能泛称 vold 零错误。无限 OPFS
配置的 PackageInstaller 容量问题也未关闭。


## Luanti 5.18.1：Native 与 Browser 串行实测

使用原始签名 APK；实际 `apksigner` 和 SHA-256 与 `games.json` 一致。
所有 Native/Browser 游戏试验彼此串行，使用原 game admission runner
与 Browser scene runner。没有以开机帧、SurfaceFlinger 刷新、合成帧
或 `am start` 返回代替 gameplay/FPS。独立 Browser log adapter 另外
扩展 `MainActivity:V Utils:V UnzipService:V Luanti:V SDL:V`；
没有修改游戏本体或 framework。

1. **Native ANGLE 初试**（`luanti-angle/`，runner `FAIL_APP_CRASH`）。
   安装返回 0，`MainActivity` 同 PID 1617 记录
   `found v0, want v5180100, install is invalid`，之后
   `BackgroundServiceStartNotAllowedException`：
   `MainActivity.checkAppVersion(MainActivity.java:132)` 调
   `startService(.UnzipService)`，系统判 app 为 background
   （uid 10077、TOP_SLEEPING）。实际审图 `native-window.png`
   返回 Android Launcher；空的 guest screencap 不能作为游戏画面。
   APK 自身 DEX 只读反汇编（`luanti-external-api-dexdump.txt`）
   确认版本检查先调用 `Utils.isInstallValid` →
   `getUserDataDirectory`，其中 `getExternalFilesDir(null)` 经过
   `Objects.requireNonNull`；故达到版本检查日志已超出原 null 崩溃点。
   此初试尚不能证明资产解压写入成功。
2. **Native Zink 首试**（`luanti-zink/`）。真实 `UnzipService`
   解压 586 条目并报告完成，`GameActivity` 的 Luanti 日志明确从
   `/storage/emulated/0/Android/data/net.minetest.minetest/files/Minetest`
   加载 Lua、shader、菜单纹理和字体；游戏实际 renderer 是
   OpenGL ES 2.0 Mesa 25.0.7 / Zink Vulkan 1.4（host Zink，不是
   Godot direct Vulkan）。截图是实际 Android immersive 确认覆盖
   Luanti 菜单。审查 `native-modal-before.png` 后发出真实 guest
   `input tap 360 171`（RC=0），但提示仍在
   `native-modal-after.png` 与 `native-window.png`；故不将 runner 的
   `CAPTURES_PENDING_QA` 当作视觉/输入通过。
3. **Browser ANGLE 初试**（`luanti-browser/`）。静态模块 HTTP 请求
   出现 BrokenPipe、无 guest kmsg；runner `BLOCKED_AT_BOOT`。
   新独立目录复测已成功启动同一 runtime、WebGPU 显示、框架 boot
   ready、CTS 一次性沉浸提示 pre-confirmation 的 readback=confirmed，
   真 APK install RC=0；`StorageManagerService` 记录 external volume
   `MOUNTED`，无 vold bind EBUSY。其后 PID 1272 的 MainActivity
   实际 start proc，但一直等待 system_server binder reply
   （code=13, tx=16335, receiver tid 200 等待 syscall 422），
   Watchdog WAITED_HALF，随后：
   `*** WATCHDOG KILLING SYSTEM PROCESS: Blocked in handler on PackageManager (PackageManager)`，
   annotated stack 为 PackageManager broadcast 等待 ActivityManagerService 锁。
   system_server PID 186 SIGKILL，Luanti 与 Launcher 同时
   `DeadSystemException: The system died`；`am start` RC=124。
   原 runner 分类 `FAIL_APP_CRASH`，但完整日志证明是共享平台 Watchdog
   故障，不是证实了 Luanti 自身存储错误。此试验没有到达可观察的
   Luanti 外部目录 API 或资产解压；不能声称 Browser Luanti
   非空/写入已经实证。真实 `boot-frame.png` 为黑色，终点
   `end-admission.png` 仅黑底 Android 状态栏，没有游戏画面，
   无可确认 scene click。
4. **Native ANGLE 独立复测**（`luanti-angle-retry/`）。
   此次完成 586 条目解压、同一外部目录的 share/user path 发现，
   加载 shader、Lua、纹理与字体；游戏实际 OpenGL ES 2.0 ANGLE Metal。
   审查本次 `native-modal-before.png` 后，将完整 2x 窗口截图的
   GOT IT 中心对应 guest `(350,152)`，真实 guest tap RC=0，
   `native-modal-after.png` 的沉浸提示消失。实际可见 Luanti
   标题、蓝天空、云、tab 矩形和中央按钮框；**tab 和按钮文字未显示**，
   右下还有 Android resize 提示。没有可辨认的离线世界/安装游戏按钮，
   不盲猜点击；这是主菜单渲染不足，不是 gameplay 完成。
5. **Native Zink 独立复测**（`luanti-zink-retry/`）。也真实解压
   586 条目、读取相同外部路径并进入 Zink GLES2 菜单。审查本次
   实际模态截图并发出修正后的 `(350,152)` tap，提示消失（RC=0）。
   最终菜单与 ANGLE 相同：标题、云、tab/按钮框出现，但文字不可见，
   Android resize 提示仍在。未猜测不可辨认的游戏操作，未进入离线世界。
   两次 Native 复测 runner 都返回 0 / `CAPTURES_PENDING_QA`，只代表
   admission 和实际可审查截图；两者均证明 app-specific external
   storage 可写可读，而不是完整游戏兼容性通过。

6. **Browser ANGLE 最终独立复测**（`luanti-browser-final/`）。
   原 runner + 同一新 WASM/Stage 2 镜像，CTS pre-confirm readback 确认。
   BOOT_READY T+178.743s，INSTALL_RC=0 T+224.349s，
   START_RC=0 T+231.525s，真正解压 586 条目 T+233.893s、
   Done extracting T+238.339s。Luanti PID 1222 记录外部 share/user
   路径并读取 `Minetest/builtin/init.lua`、shader、纹理与字体；
   游戏 renderer OpenGL ES 2.0 / ANGLE WebGPU，非宿主框架推测；
   T+253.163s 初始化 main menu modules，后续 GameActivity
   top-resumed/focused、SCENE_READY 1–4 均实见。没有原 external-files
   null 或创建目录失败，也没有 app fatal。**真实 Browser Luanti
   external-storage 验收通过**。但是实际 540x320 `scene-00.png`
   只显示蓝色 viewport 和黑 letterbox；无 Luanti 标题、菜单 tab
   或可确认点击的控件。继续观察约 60 秒到 T+370.867s，
   `end-admission.png` 仍只有蓝色 viewport 和 Android resize 提示。
   审查真实 scene PNG 后，以绑定图片哈希的 `action=finish`
   明确停止，未向不可识别的目标盲点。runner exit 0 /
   `ADMISSION_ONLY` / `compatibility_pass=false`，不是 gameplay。
   首次的 Watchdog 仍是独立观察过的间歇性平台故障，不因复测成功
   而抹去。Browser 的菜单渲染阻塞比两种 Native 更早：
   背景色出现，但实际菜单 UI 没有显示。

### 关键审图证据（实际截图，非生成图）

| 截图（相对路径） | SHA-256 |
|---|---|
| `luanti-angle/native-window.png`（Launcher） | `471e03744b550ee9f3aa871f8e94becb1578514041afb40a6b153f054f4f8edb` |
| `luanti-zink/native-modal-before.png` | `40982a60b0ba6ae073f50938b6d56ed7640d2acaf19f474f61a68f42d31b71c5` |
| `luanti-zink/native-modal-after.png` | `f33296d839e955b34a1b05312859a5e26ffd09d0d26bc671339b48c1f1fd3d09` |
| `luanti-zink/native-window.png` | `e1a4c3ad992a537563996e5b14d44793f54d949b7042b3aee7d2579c61d2b547` |
| `luanti-browser-retry/boot-frame.png`（黑色首帧） | `b8d67e2ff7ca6a255999ad7f3982e8f6a37847a249acb10673c2b172a5f991b5` |
| `luanti-browser-retry/end-admission.png`（黑底状态栏） | `f6d121d42d1ac458fa6e7955dba9d97437cc69f9c68adee27d85ad3df9b962a8` |
| `luanti-angle-retry/native-modal-before.png` | `efe992f3f387d385c4234b22ce2524f2ae0246ad4d91ff365cca578161e2ca1d` |
| `luanti-angle-retry/native-modal-after.png` | `300422c40ec8775dc8903e620635d1a47e34d5dcca62478cd8272739c68a8a4b` |
| `luanti-angle-retry/native-window.png` | `3ed29db5b6b1c126cb9a02fc8e2744b1bf7aa18710baa5131cccd03b11050200` |
| `luanti-zink-retry/native-modal-before.png` | `f0da398709312178552c550fd104397870d30041155f5bd67ab78df5a6eb305d` |
| `luanti-zink-retry/native-modal-after.png` | `6f2022ab9d5699921855953e7ff8aaa93604af6f2f94c0cbe934ab96d28fbdfb` |
| `luanti-zink-retry/native-window.png` | `28f9ed99157494270d195b272fadf7b5aa6b1e34aba6b4306ff913c9279cec5b` |
| `luanti-browser-final/boot-frame.png` | `da02115786710ff02f24a106024fc62e73f4c8572713d197596be00023f57d99` |
| `luanti-browser-final/scene-00.png` | `9a9e46fdfe17ccc87474184ac74f8e08422a6edf997080d15ec981f9232b4cf4` |
| `luanti-browser-final/end-admission.png` | `11f1d2729a1756a83346ef919d82b4e2043ad5ebc89477f108069b43901d8f4a` |

全部详细 logcat、runner／console、配置、实际截图及 QA approval JSON
保留在新证据目录。宿主 window 标题不是游戏 renderer 判据；
仅以游戏进程自身 Irrlicht renderer 日志为准。

## 结论与自检

| 验收项 | 结论 |
|---|---|
| Browser 临时 guest S03 | PASS |
| Browser 2 GiB OPFS SilkFS cold restart + A/B 隔离 | PASS（四次 cold/fresh 组合） |
| Luanti 5.18.1 Native ANGLE | external storage PASS；真实主菜单框架，标签缺失 |
| Luanti 5.18.1 Native Zink | external storage PASS；真实主菜单框架，标签缺失 |
| Luanti 5.18.1 Browser ANGLE | external storage PASS；真实导入、解压与 GameActivity admission；蓝色 viewport 无菜单控件 |
| 完整游戏兼容性 / 离线世界 / FPS | NOT ESTABLISHED / 未验证 / N/A |

后续瓶颈与 S03 区分：Native 首试 background service 拒绝、Browser 复测
PackageManager/AMS 锁及 Watchdog；稳定启动后的 Native 文字渲染不完整、
Browser 界面仅蓝背景。没有修改图形或 runtime 本体来消除症状。

- `games-audit.json` 校验各试验原始日志、截图 hash、APK hash 和
  既有 runner summary；成功的 Native ANGLE/Zink 与 Browser ANGLE
  均有真实 586 items 解压、外部 user path 和 Lua read，原 vold
  bind EBUSY、external null 和 Minetest create-dirs failure 匹配均为 0。
- 原镜像 tar、lifecycle 层和固定 APK 复算与初始完全一致
  （`input-audit-after.json`、`apk-sha256-after.txt`）。
- 单测：Android 22/22（含新增 9 个 Browser S03 测试），
  Android games 28/28，P03/GLES 17/17。均 exit 0。
- `host-info-scan.json` 对 guest kmsg / logcat / runner 记录扫描，
  `CLEAN_NO_HOST_INFO`；没有主机账户路径、真实 hostname、
  私钥或宿主证据目录泄露。原始 host runner/build 日志保留本地命令路径
  用于重现；实际 renderer 名称不作为主机身份。
- `sha256.txt` 为新证据目录内关键构建产物、输入证据、诊断镜像、
  真实日志、截图、QA 文件和审计结果的清单；`sha256-verification.log`
  为逐文件复算。报告与测试工具同时提交，不修改已冻结的既有文件。
