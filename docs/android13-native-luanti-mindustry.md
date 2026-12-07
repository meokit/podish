# Android 13 Round 6 Track 3：Native Luanti 字体与 Mindustry E01

基线 `97de645e`，独立 SDK 副本、编译、运行与证据目录为
`/private/tmp/podish-native-luanti-mindustry.g6XE3Y/`（下文日志均相对于此目录）。
未修改 APK、Stage 2 原镜像、GPU driver/framework、Browser runtime、Android HWC、
Wayland/Display、Fiberish 或其他 Track 文件。

## 固定输入

- Stage 2 Native fixture 从 `podish-s03-luanti-verify.nyh3uI/stage2-fixture`
  APFS clone；原 provenance rootfs SHA-256
  `359acc83e6913313e98d332c467f230c59b20a35403ce0d2c74d5cc52797d0fe`。
  只覆盖 clone 的 `egl-host/libGLES_podish_host.so`；原 placeholder
  thunks 由新编 CLI 的 embedded ELF 提供。
- Luanti 5.18.1 ARM64 APK SHA-256
  `c421f0afa5ff25c0473c5df764ec1b38dc76090de58e4a490c633eaa6c1dfdc1`。
- Mindustry 160.8 (1116) APK SHA-256
  `fca4c9d9d2218eb6f9d0a810abb0f8bf66863abcc5362319882e5a7c3cee0290`。
- 原签名和 APK 通过原 game runner 的固定 provenance gate；CTS immersive
  一次性教学确认仅用于独立可丢弃 Native trial，复用原 runner 的
  写入、读回、丢弃语义，不跳过权限或启动门禁。
- Native ANGLE Metal 为已验证的 reentry 参考库，Zink 为
  `podish-zink-es3.loBLyg` 的真实 Mesa 25.0.7/KosmicKrisp、ES3 without TF
  构建；没有软件 renderer 或 GL version override。
  `src/` 为基线的 git archive + 本 Track 改动；新 Release CLI
  `cli-window-final/`（AArch64 JIT、3m）及 Bionic adapter
  `glue-window/egl/` 独立编译。

## Luanti：缺失的是 indexed range draw

官方 5.18.1 tag 的只读 source clone（commit
`d4692a50d06084b2ad422a8c6b050693563225af`）调用链：
`src/irrlicht_changes/CGUITTFont.cpp` 的 CGUITTGlyphPage 创建带 alpha atlas，
`updateTexture` 通过 texture lock/copy/unlock 更新，字体绘制按 page
调用 `Driver->draw2DImageBatch`。在 `irr/src/OpenGL/Driver.cpp`，
COpenGL3DriverBase（ES2 driver 也使用）批量生成 client vertices、
绑定 QuadIndexVBO，再由 `drawElements` **无条件调用 GL.DrawRangeElements**。
统一 GLES 库解析该 symbol；guest 使用 opcode 207，但此前 AngleDevice
的 ES3 dispatch gate 在 ES2 context 拒绝，sticky error
`GL_INVALID_OPERATION`，根本没有 draw。普通背景/矩形不依赖同一批处理；
RGBA、GL_ALPHA、GL_LUMINANCE_ALPHA / mipmap 既有 probes 本身正常。

新增 `tests/gles/glyph-range-draw.c`：ES2 context、非空 RGBA glyph
覆盖纹理、client attributes、已上传 EBO，普通 glDrawElements 为同状态
对照，再通过实际 eglGetProcAddress 返回的 glDrawRangeElements 调用。

| Native Bionic probe | 普通 draw RGB coverage | range RGB coverage | range GL error | exit |
|---|---|---|---|---|
| ANGLE RED | 0,128,255 | 0,0,0 | 0x502 | 1 |
| Zink RED | 0,128,255 | 0,0,0 | 0x502 | 1 |
| ANGLE GREEN | 0,128,255 | 0,128,255 | 0 | 0 |
| Zink GREEN | 0,128,255 | 0,128,255 | 0 | 0 |

证据 `glyph-range-red-{angle,zink}.log`、`glyph-range-green-{angle,zink}.log`、
最终 `headless-window-{angle,zink}.log`。
修复只允许扩展 wire frame 的 opcode 207 进入现有 draw 路径；
ES2 用核心 glDrawElements 实现合法 range draw（range 为优化提示）。
保留 end/start、count/type 校验、实际 EBO 读取与 guest client vertex
访存限制；ES3 保持 native glDrawRangeElements。最终 fallback 放在
DrawRangeElements 本身，故原 reader/writer/managed EGLImage draw 生命周期
不被绕过。不增加 ES3 version/extension 广告，不放宽其他 ES3 op gate；
GREEN 另验证 end<start、ES2 unsigned-int index 和 ES3-only
glTexStorage2D 错误。Browser dispatch 不变。

## E01：真实不透明 EGL framebuffer 与 RGBX PGR1 window

Raw Host 枚举（`host-{angle,zink}-profile.json`）：

| 实际 host | config 数 | 真 R8G8B8/A0、D24/S8、ES2+ES3 pbuffer |
|---|---:|---|
| ANGLE Metal | 10 | 无 |
| Zink/KosmicKrisp | 80 | 有（config 39） |

旧 native guest 只返回 RGBA；最低 alpha size=0 仍匹配 A=8，而 Arc
选择器检查 exact R/G/B/A。不能把 RGBA 的 EGL_ALPHA_SIZE 改成 0。
`opaque-red-zink.log` 先通过 RGBA pixel/destination-alpha blend 对照，
随后因没有 A=0 config 真实失败。

Host 选用独立 handle：精确检查 R/G/B/A=8/8/8/0、D/S=24/8、buffer
size=24、非 multisample、pbuffer bit、ES2+ES3 bits；无 candidate 则维持
原 config。原 RGBA handle 和语义不变。Zink 现有 native linear format
查询对 RGB888 config 返回 0，不能由此宣告 RGBX producer。
独立 host GPU 诊断 `opaque-host-copy-zink.log` 进一步实测，同一
RGB888 framebuffer 清屏 alpha=.125，glReadPixels=(64,128,191,255)；
直接请求 XBGR fourcc 返回 -2；现有 ABGR 色序转换路径返回成功且
file-backed 真 GPU copy=(64,128,191,255)。RGBX 与 RGBA 物理
R/G/B/X 字节放置相同，但逻辑 framebuffer/consumer 语义不同。

新增 **默认关闭、实测启用** 的 opaque Android window profile：
host 必须具备 exact native config、原 RGBA linear-copy ABI、RGBX native
reader capability；一次启动期实际 ES3 A0 pbuffer 检查 GL_ALPHA_BITS=0，
不同 alpha 的红/绿上下半屏经现有 native linear GPU copy（若支持 async
则 submit + wait）写入独立 file-backed mapping；逐像素校验行序、颜色及
第四字节 255。此诊断不是 product CPU relay；只有 GPU retirement 已确认
才 unmap；失败则不暴露 opaque window，未确认 retirement 则 quarantine。
普通 Zink headless 可提供 opaque pbuffer，但不能提供窗口。

Guest PG_INIT 新增可选 word 7 output（EGL surface bits），默认 0；
**不改变 ABI version、d->presentation、PG_ASYNC_FENCE_ABI 或旧 config ID=1**。
BrowserAngleGles 只写既有 outputs，故仍为单 config。
新 config ID=2 在支持的 Android native profile 有
EGL_NATIVE_VISUAL_ID=HAL_PIXEL_FORMAT_RGBX_8888、EGL_ALPHA_SIZE=0；
不支持窗口时仅 PBUFFER、native visual=0。A>=0 为最小值，
requested surface type 匹配时列出两者，保留原 RGBA-first 兼容性；
exact chooser 可查询 A=0，A>=8 排除 opaque。context/window/pbuffer
creation 的可选 selector 缺省 0，真 A0 使用原生 RGB888 EGLConfig；
resize 同样保持该 config；不同 framebuffer class make-current 返回
EGL_BAD_MATCH。未改变 swap、锁释放、重入、epoch、native fence、
GPU publication 路径。

PGR1 producer 必须验证 opaque surface 的 handle format **恰为 2 (RGBX)**，
RGBA/BGRA 不能替代。真实 A0 framebuffer 通过经验证的 ABGR GPU copy
byte-order 转换写入 RGBX backing（X=255），逻辑 PGR1 metadata 仍是 RGBX；
现有 consumer 按 XBGR/GL_RGB 读取。RGBA path 仍要求原 native visual
format，保留 alpha 写入与混合。独立 .NET 测试覆盖 exact config
和 PGR1 format 不可混用。

### 像素和窗口证据

`opaque-config.c` 最终 Bionic probe：
| config / 后端 | clear(.25,.5,.75,.125) RGBA | GL_DST_ALPHA blend red/alpha | GL_ALPHA_BITS |
|---|---|---|---|
| RGBA / ANGLE | 64,128,191,32 | 32/0 | 8 |
| RGBA / Zink | 64,128,191,32 | 32/0 | 8 |
| RGB888 / Zink | 64,128,191,255 | 255/255 | 0 |

ANGLE 无 exact config；Zink headless opaque config window create
明确 BAD_MATCH；两端退出 0。额外验证 config id/query、A>=8 过滤、
RGBA/opaque 不相容 binding。dst-alpha blend 排除了只在 glReadPixels
时把 alpha 强写为 255 的假方案。

真实 Bionic + 原 gralloc HAL + ANativeWindow test callbacks +
production HWC Wayland GPU consumer 的独立 GLES3 测试
`opaque-window.log`、`opaque-window-engine.log`（exit=0）：
exact A0 window config -> PGR1 RGBX handle -> 清屏 alpha .125 的窗口
实际 GL_RGBA 读回 alpha=255，8 次真实 asynchronous GPU publication，
每次用 **另一个 RGBA pbuffer** 上的 external image shader 采样检查
RGB 与 alpha=255（非不透明 consumer pbuffer 掩盖源 alpha）；
三 slot 复用/retire，实际 compositor 8 次 GPU composition、无 shm relay，
错误 layout/fd 和 teardown cancel 仍通过。原 RGBA config 未修改。

## 原 APK 实机观察（菜单视觉与稳定性分开计）

### Luanti

实际打开并审查以下未经加工的 host window PNG：

| backend / screenshot | SHA-256 | 审图 |
|---|---|---|
| ANGLE `luanti-angle/native-window.png` | `8e4eaea49a5d69db99c6f78df4f3287b8b80dc320e60f6aa2553a0cae5b9fa71` | Start Game、Join Game、Content、About、说明与 Install a game 清晰 |
| Zink `luanti-zink-window/live-menu-1.png` | `0750c28c69c76d70163f33fa887c49a30ef34ce3cc7884396c402b3cc0e64677` | 同样标签/按钮清晰，背景与文字完整 |
| Zink `luanti-zink-window/live-menu-2.png` | `15db762f4d4cf1756139ab4537debe6f31a49e8c8d0493ae7228e5bd16f27f30` | 同上 |
| Zink `luanti-zink-window/live-menu-3.png` | `96168207fbece9bebe7eeaa008068fc6999a949942567ff35864fb9d2bdfb745` | 同上 |

ANGLE 是独立 Luanti fix build 的实际成功 trial，runner exit=0；
最终 Zink candidate 的真实 app PID 1758 报告 COpenGLES2Driver、
Zink OpenGL ES 2.0、main menu modules initialized，且 GameActivity
focused/top-resumed。live captures 针对该运行的真实 PID/窗口，不是
其他运行的截图。两端菜单文字缺失视觉症状均已消除。实际菜单明确
提示此 APK 默认不附带 game、必须安装后才能创建 world；无预置离线 game，
未臆造点击或声称离线世界完成。

**Zink 独立的稳定性问题尚未关闭**：最终 Zink trial 展示三张真实菜单后
发生 host SIGSEGV，runner `BLOCKED_AT_HOST_RUNTIME`，不是 app Java crash。
真实 stack 为
`zink_resource_buffer_barrier -> zink_set_vertex_buffers -> tc_batch_execute
-> _tc_sync -> tc_buffer_map -> _mesa_bufferobj_map_range -> _mesa_MapBufferRange`。
先前试验在 `kk_draw -> kk_CmdDrawMultiEXT -> zink_draw -> tc_batch_execute
-> threaded_context_unwrap_sync -> podish_zink_submit_linear` 发生 host SIGSEGV。
另一次因 Luanti UnzipService 的既有 background-service start 拒绝返回 Launcher；
ANGLE 重复 trial 在 am start 等待期间被停止。均保留原 runner summary。
在本地、真实 Zink Bionic headless 进一步运行 2,048 次 transient range draw、
4,096 次变动 batch/共享 context/混合普通 VBO draw，
均 exit 0（`glyph-range-{stress,mixed-stress}-zink.log`），
尚未得到独立可重复的 driver crash。没有为碰巧通过这些 controls 而写
全局 glFinish 或禁用驱动线程的 speculative product workaround。
源码证明缺字的 gate 与上述后续 driver 故障不同；不能以视觉症状
关闭声称稳定游戏兼容性。

### Mindustry 160.8

`mindustry-zink-window/android-trial/output/logcat.txt` 中真正 app PID 2279
报告：

- GL2JNIView: creating OpenGL ES 3.0 context / Returning a GLES 3 context；
- AndroidGraphics: OGL renderer 为 Zink、OGL version 为 ES3；
  framebuffer **(8, 8, 8, 0)**、depthbuffer 24、stencilbuffer 8、samples 0；
- 游戏自身记录 GLES 3.0.0 / Mesa / Zink，Using OpenGL 3 API。

安装、am start RC=0；实际 GLThread 越过原 E01 IllegalArgumentException，
不以自造配置属性推断。原 runner exit=0 `CAPTURES_PENDING_QA`。
但实际终点截图 `mindustry-zink-window/native-window.png`
SHA-256 `06457f43abe0cd57e7906d6a2f3c5da44fa0b190ba2c96385b52d171002c32c0`
亲自审查为 Launcher，而非游戏主菜单；不能算 gameplay 或视觉 PASS。
原日志还观察到 app audio / libOpenSLES timeout、进程重新启动及
系统睡眠/Activity loss，未证实其为没有可见画面的唯一原因。
**E01 EGL gate PASS；主菜单未验证。** ANGLE 当前实际 10 host configs
无 R8G8B8/A0，故 E01 Native ANGLE NOT_SUPPORTED；不会用 RGBA 假装 A0。

## 门禁和资源调度

双端最终 headless Bionic 退出 0（`headless-window-{angle,zink}.log`）：
direct-host、ES3（含 Zink TF 负向、ANGLE TF 捕获、UBO/sampler、
instanced/反向 blit）、alpha/glyph-mipmap、range draw、RGB888 均实测。
`native-egl-opaque-profile.c` / Python test 直接编译真实 egl.c，
模拟原 Browser 仅写 renderable/presentation 的 PG_INIT，验证仍为单
RGBA config、selector 为 0；Native pbuffer-only vs RGBX window 选择、
context/surface IDs 与 reinitialize 能力清空通过。
原 `test_native_egl_reentry.py` 独立退出 0；该测试和既有 Native swap
无锁重入实现均未编辑。

`android/build-webgpu-guest.sh ... --smoke` 和
`android/build-webgpu-generated-glue.sh` 均退出 0（-Wall -Wextra -Werror）；
真实 Browser 运行未在本 Track 启动，不越权修改 Browser 任何文件。

全量 .NET 使用独立 SDK clone、TMPDIR 无尾斜杠、--disable-build-servers、
dual guest arch、顺序运行：Fiberish.Tests 2645 pass/1 existing skip，
Fiberish.X86.Tests 3277、Fiberish.SilkFS.Tests 14、Podish.Wayland.Tests 49、
Podish.PerfTools.Tests 32、Podish.Pulse.Tests 53，全部 fail=0。
Python unittest tests/android 26、tests/android/games 72、tests/gles 19、
tests/vulkan 2、graphics/bridge 15，全部通过。证据
`final-*.log/.exit`，未隐瞒初期错误构建和已知 warnings。

协调人要求 Track 1 P02/Q03 时序窗口独占 Native 资源后，
Track 3 首先让已启动 Zink Luanti 自然结束，然后实际停止后续
Android boot 串行脚本；当前无本 Track Android guest。
ANGLE Godot Squash/Unciv/P02、Mindustry 较长实机视觉复测及
Zink 稳定性额外诊断等待 Native 时序槽位放行，不以历史其他构建的
通过假称为本次 FINAL 回归通过。

最后额外收紧 exact attr bitmask 的负值拒绝与 opaque producer 对
RGBA-copy capability 的独立校验，定向
NativeEglOpaqueConfigAndGlesTests 26/26 通过
（`focused-final-opaque-tests.log`）。暂停时的 guest-origin
log/txt 扫描为 `CLEAN_NO_HOST_INFO`（`privacy-paused.log`）；
普通 guest `/data/system/users/` 不应误判为 macOS `/Users/`。

## 放行后最终收尾（从 e7430093 重建）

协调人确认 Track 1 全系统 Native 时序测试结束后才恢复；Mindustry、
Godot、Unciv、P02、Luanti 依次运行，始终至多一个 full-system Android
guest。重建的 `cli-committed/` 和 `glue-committed/` 对应已提交源
（此前最后三条防御性 attr/format 单测已纳入）。
最终 Podish.Core.dll SHA-256
`d0764179e1eb2edcde163f7125dfe8c87f413a82e650a5424f37d87e3d98f1b2`，
Bionic libGLES_podish_host.so
`85658da166949545911ef7967ad9b1e1d1369ce339938a78b6732adf745bd7ed`。
试验使用原 fixture clone 与原 APK；独立 adapter 仅在可丢弃 trial
复用 CTS immersive confirmation、重复一次正常 WAKEUP/dismiss-keyguard
（安装后启动前），并每 10 秒抓取该运行的实际 Podish PID 窗口。
Mindustry/Luanti 长观察另记录临时 screen timeout 原值与 600000ms
readback；不改 APK 或音频设置、不修改既有 runner。

### Mindustry Zink：E01 和可见菜单均 PASS

`mindustry-zink-long/`：安装/启动 RC=0，实际 PID 2017 的
AndroidGraphics 记录真实 Zink GLES3、framebuffer **(8,8,8,0)**，
游戏自身记录 Using OpenGL 3 API。加载时先后显示动态黄金色箭头及
SYSTEM / CONTENT 阶段（live-010/011/012.png），游戏日志
Total time to load: **67605ms**，所以先前仅 20 秒的试验不足以
覆盖初始化。90 秒观察完成（OBSERVE_BEGIN/END 和 DONE）；
同一 SurfaceView BLAST #125 的前后 latency snapshots 分别有
127/126 条有效、互异实际 present 时间戳（这是有限 history，
不是 gameplay FPS 或连续呈现证明）。

亲自审图：T+160.453s `live-016.png`、T+180.878s
`live-018.png`、T+191.115s `live-019.png`、T+199.518s
`native-window.png`，均为真正 Mindustry F-Droid build 160.8 主菜单；
Campaign / Join Game / Custom Game / Load Game / Editor / Settings /
Mods / Quit 清晰，背景发生变化。最终截图 SHA-256
`6eb2aaaae9bee581940738175731e73ca9a267104c7c6da60144df026b9daa77`，
其中 live-018 为
`efe6bce8d08cffdc99c2564568f82a7afc9b76230be1a54e97b9871348c25628`。
runner exit=0、无 app fatal 或 host runtime failure；其原机器 QA 状态
CAPTURES_PENDING_QA 保留，由本报告记录实际人工审图结果。

OpenSLES pthread_mutex_lock_timeout_np returned 110 并未消失：
PID 2017 计 35 条（load complete 之后 3 条）。它不是本轮菜单渲染阻断，
但音频功能/质量仍未验收；没有关闭音效、注入时序修复、进行联网或离线
gameplay。Native ANGLE 仍无真实 A0 host config，维持 NOT_SUPPORTED。

### Native ANGLE 回归

- `godot-angle-closeout/` exit=0，原 Godot Squash local pinned export
  通过 manifest/signer gate，应用 PID 1770 明确 Godot 4.3 Compatibility
  ANGLE Metal GLES3。已亲自审阅 `live-008.png`：
  3D arena、蓝色敌人、Score: 0、正向 Press Space or Enter to retry，
  SHA-256 `81611fcc9c1ccf0273878ac9f8c8281ceeb05048e04fcf2b25f8af32e6a52f89`。
  `native-window.png` 同一可辨识场景的最终重试文字/计分，
  SHA-256 `f98afe275ba9db089966a0cd1a45e26ee6a52f39b3635b5dde44edb49855a18f`。
  渲染/文字方向无回归；未执行后续重试输入。
- `unciv-angle-closeout/` exit=0，PID 2044 明确 ANGLE Metal GLES2。
  已亲自审阅 `live-009.png`、`native-window.png`：
  原语言选择页、English (100%)、Français、Bahasa Indonesia、Italiano、
  Pick language 按钮清晰；最终 PNG SHA-256
  `93048bda9e5821caf76331555ec425670ec4870259eac10af93c37288091bd55`。
  语言选择页渲染无回归，未假称已完成固定 gameplay。
- `p02-angle-closeout/` exit=0，
  status PRODUCER_LIFECYCLE_AND_HOST_CHECKPOINTS_PASS、blockers=[]；
  producer 60/1/60 连续严格单调 readback，TOUCH_DOWN/UP、PAUSED、
  STOP、RESUME、BACK_EXIT、DESTROY 全真；121 次 unique-size async
  transfer submit/transfer，494 次所有 final-display GPU compositions
  （不是 per-app presents）。SystemUI boot/phase1/touch/background/
  phase3/final PID 全为 363、logcat state 全 running、无 failure events。
  三张截图亲自审阅且中心色/条形码自动 pixel QA 均 PASS：
  phase1 `43c29ee05898881cae6ab84167d9058a2fbe218c69138378763e641a3729daf3`，
  touch `c8b168b7bbca525a81c4b7699f12a93e6bcf9b6ec7d2100f7f1ba8e11f3e22e0`，
  phase3 `451c4e839f7b90119cc46db6c9029acad2eb3cc27f98bb1286c46812f6467642`。
  Surface history before/touch/background/after 有效 reported-present
  rows 60/61/0/60；continuous_presented_frames 保持 NOT_ESTABLISHED。

### 最终代码门禁

已提交 e7430093 重新编译的实际 Bionic headless ANGLE/Zink 各 exit=0
（`committed-headless-{angle,zink}.log`）；
同一源码和 CLI 再用**原 Stage 2 Native tar 中提取的 gralloc HAL**
（SHA-256 `a114606e1f085f032bd58c3dfe6c7ee8e740bcde01a935377a8b34d8340fde03`，
与前期 Round2 HAL 的证据分开）执行 RGBX window/reader 8 次 GPU
publication，exit=0（`committed-opaque-window{,-engine}.log`），
实际 PGR1 producer/reader、byte placement、opaque alpha、fence 与
retirement 全部通过。

最终源码全量 .NET（六项目顺序执行，dual arch，--disable-build-servers，
独立已复制的 SDK，TMPDIR 无尾斜杠）：
| project | passed | skipped | failed |
|---|---:|---:|---:|
| Fiberish.Tests | 2648 | 1 existing | 0 |
| Fiberish.X86.Tests | 3277 | 0 | 0 |
| Fiberish.SilkFS.Tests | 14 | 0 | 0 |
| Podish.Wayland.Tests | 49 | 0 | 0 |
| Podish.PerfTools.Tests | 32 | 0 | 0 |
| Podish.Pulse.Tests | 53 | 0 | 0 |
| 合计 | 6073 | 1 | 0 |

Python committed tests/android 26、tests/android/games 72、
tests/gles 19、tests/vulkan 2、graphics/bridge 15，全部 exit=0；
独立 reentry 再次通过。最终 `android/build-webgpu-guest.sh --smoke`
exit=0（`browser-committed.log`）；产物 SHA-256
`dec59836e173e25609f859bef532937685536efb6f3dba6f690cfa124581746c`。
重新哈希原 APK 和 Stage2 rootfs，与固定值一致
（`committed-inputs.sha256`）。

### Zink Luanti 稳定性最终复查

`luanti-zink-closeout/`：安装、am start RC=0，但实际 app PID 1833
启动 MainActivity/UnzipService 时再次发生
BackgroundServiceStartNotAllowedException（TPSL / background），
runner FAIL_APP_CRASH；终点亲自审查是 Launcher
(`3d2fdab86ea73fab19da04d0e561a0b6d3e8d8123ffa0601b51ed13a1ec21750`)。
不能用于判定 GLES 或 Mesa SIGSEGV 是否再现。

随后在其他门禁全部结束后再独立串行一次
`luanti-zink-stability-retry/`：PID 1871 实际 Zink GLES2、Irrlicht
初始化 main menu modules、font textures、GameActivity focused/top-resumed，
START_RC=0；35 秒 observation 完成、PID 一致、DONE、runner exit=0，
无 app fatal 和 host SIGSEGV。本次所有 live snapshots（25 张
menu-init 后实际 PID 窗口抓取，加间隔截图）以及终点为 Launcher，
未见 app SurfaceView BLAST history；终点 SHA-256
`b0586a1d60cbb536cbdd3f5ff5b267e94b313d883b54da45aea071b58ac1b04c`。
故本次未达到前两次实际可见菜单的呈现条件，不能据此声称 Mesa
崩溃已修复。已有 ANGLE 与 Zink 缺字视觉 PASS 的证据不变；
Zink host SIGSEGV / 后续偶发无可见 app 内容仍 OPEN。
没有切换软件 renderer、驱动全局线程配置或添加全局 glFinish。

最终所有 full-system Native 实机和 headless probes 均已退出，
无留存本 Track Android 实例；`privacy-closeout-final.log`
扫描 51 个 guest-origin log/txt 文件，`CLEAN_NO_HOST_INFO`。
关键 APK、rootfs、构建和截图证据 SHA-256 清单保存在独立证据目录
`sha256-closeout.txt`。最终结论只针对上述 renderer / 菜单 / lifecycle
覆盖，不宣称完整游戏兼容性或 gameplay FPS。
