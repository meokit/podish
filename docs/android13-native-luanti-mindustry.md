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
