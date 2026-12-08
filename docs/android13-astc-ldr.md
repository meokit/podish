# Android 13 跨后端 ASTC LDR 专项

## 状态与范围（阶段 1：仅离线设计）

基线 `dc51bcae`。本报告的代码观察来自该基线和固定 ANGLE
`3a08fe158c95b95504fc913b3f499951adf1f92a` + Browser 0040
源码；**没有重新编译宿主、启动 GPU/Chrome/Android 或检验运行时能力**。
Round 9/10 的输入和证据只读。先等待 GL straight-through refactor
合入与明确重型测试槽位，随后重新审阅新的 ABI、数据方向、传输上限、
padded unpack 修复及补丁序列；此处的 opcode 是历史定位，不是新的协议设计。
不得据此报告宣称任何新后端已经支持 ASTC。

目标：Native Zink、Native ANGLE Metal、Browser ANGLE WebGPU
在其实际可用能力下，完整实现/如实披露 GLES ASTC LDR。仅限 ASTC
2D block formats；不扩展 ETC2/EAC/BC，不添加 HDR、sliced 3D 或 3D block
能力，不改 APK、游戏路径、MediaCodec、WebView 或调度。

历史回归基准：
[兼容性总账](android13-game-compatibility-followup.md)、
[0040 STK](android13-browser-stk-webgpu-race.md)、
[Round 10 HOME](android13-browser-home-black-desktop.md)。
Round 10 的 tight 64 MiB 普通 2D upload gate 和已知 padded unpack RED
不是 ASTC 通过证明；也不能以原来压缩格式被忽略时的游戏画面代替
真实 ASTC 采样验收。

## 官方规范约束

- Khronos [KHR ASTC 联合 LDR/HDR 扩展规范（v8）](https://github.com/KhronosGroup/OpenGL-Registry/blob/main/extensions/KHR/KHR_texture_compression_astc_hdr.txt)
  同时定义两个 extension string；LDR 必须提供 14 种 footprint
  (4×4, 5×4, 5×5, 6×5, 6×6, 8×5, 8×6, 8×8, 10×5,
  10×6, 10×8, 10×10, 12×10, 12×12)，各有 RGBA 和 sRGB8-alpha8
  枚举（连续 0x93B0–0x93BD、0x93D0–0x93DD）。
  每块固定 16 bytes。LDR 允许 2D、cube face、2D array，若基础
  API 支持 cube map array 也需支持；不要求 TEXTURE_3D。
  RGB 才进行 sRGB 到线性转换，alpha 不转换。
- 压缩数据紧密按 block row 排布。用 checked 算术计算
  `ceil(w/bx) * ceil(h/by) * layerCount * 16`，避免乘法溢出；
  合法零尺寸不读取 payload。偏移必须 block 对齐；宽高允许
  非 block 倍数仅在相应纹理右/上边界（不是任何任意子矩形）。
  GL 校验规约要求 imageSize 正确；无效调用不能覆盖旧图像。
  普通 GL_UNPACK_ALIGNMENT/ROW_LENGTH/SKIP 等不得被误套到
  紧密压缩字节流；PBO 则以 buffer offset 而非 guest CPU 指针解释。
  特定 GL API 的错误码仍由 GLES frontend 按版本/target/状态验证。
- 需要逐级手工上传完整 mip chain 和 immutable storage + subimage；
  不把 `glGenerateMipmap` 当成 LDR 必须实现的压缩编码器。
  GLES/ANGLE 对 compressed base 的 GenerateMipmap 校验返回
  INVALID_OPERATION；软件回退不能因为实际物理格式 RGBA8 就绕开
  逻辑压缩格式检查。类似地，不能把 ASTC 标为 color-renderable。
- Vulkan [VkPhysicalDeviceFeatures](https://docs.vulkan.org/refpages/latest/refpages/source/VkPhysicalDeviceFeatures.html)
  规定 textureCompressionASTC_LDR 及全部 28 格式的 optimal-tiling
  sampled/linear-filter/blit-src 能力。设备 feature、format properties
  和实际 GLES 运行时结果分别记录。
- W3C [WebGPU optional ASTC feature](https://www.w3.org/TR/webgpu/#texture-compression-astc)
  与 [texel copy](https://www.w3.org/TR/webgpu/#texel-copies)：
  adapter 支持不是 device 已启用；原生压缩图不能用 render attachment，
  buffer-copy 行 pitch 需 256-byte 对齐，rowsPerImage 按块行而非 texel 行。
  按物理 mip extent 将末尾不足一块的合法上传舍入为整块 copy。
  传统 WebGPU 压缩 base extent 必须 block 对齐，而 GL 支持任意
  正逻辑尺寸；新的 draft 有独立 texture-compression-unaligned
  feature，**不能假定当前 pinned Dawn/Chrome 已暴露它**。
  不可把 base extent 无条件 round-up 然后直接采样：这会改变
  normalized UV、边缘/重复采样、textureSize 与 mip 尺寸。
  需要覆盖任意尺寸的合规回退，或者实际验证已获批的 unaligned
  feature；仅 block-aligned 快路径不能单独广告完整扩展。

## 当前能力矩阵（静态审阅，不是运行结论）

| 后端 | 固定实现/源码可见状态 | guest 通路/广告 | Stage 2 首要确认 |
|---|---|---|---|
| Native Zink | Mesa 25.0.7，现有 Apple host Zink build；底层 Vulkan ASTC feature 和格式能力未实测 | generated compressed 2D/3D calls 存在；Native legacy Extensions() 只选择少量格式扩展，无 ASTC | 锁定实际 loader/ICD/renderer，分别采集 Vk feature + 28 optimal-tiling format flags，宿主 EGL/GLES 2/3 extension+format list、真实上传读回，再走 guest |
| Native ANGLE Metal | 同一 ANGLE pin，Metal 有 ASTC linear/sRGB 映射；DisplayMtl 按 Apple GPU family 单独门控 sliced 3D/HDR；不由枚举推导 LDR 支持 | 同 Native 路径，CPU input 和 PBO offset 有 generated 分支；host 能力不自动成为 guest 能力 | 采集实际 EGL/GLES renderer、extension/format list，2D/cube/array/immutable/upload/sample；若已支持，仅补必要 guest 能力发布 |
| Browser ANGLE WebGPU | 0040 wgpu_format_map.json 有全部 ASTC mappings；DisplayWgpu::initializeDawn requestDevice 列表只包含可选 swizzle，无 ASTC 请求；TextureWgpu::setCompressedImage/SubImage 直接 Continue；setStorage 同样空；build-wasm-graph.py 选择 AstcDecompressorNoOp | guest generated 85/86/211/212 存在；gles-exports.py 明确不导出 compression；BrowserAngleGles/JS payload 不落实压缩上传；guestExtensions 无 LDR | 当前不应广告 ASTC；在实际 adapter/device 有 ASTC 时测试原生快路径，同时决定非对齐尺寸/无 feature 的合规软件路径，否则如实不支持 |

Native `AngleDevice.Marshalling.cs` 的基线扩展过滤，以及
`AngleDevice.Gl.g.cs` 的四个压缩入口，需在 Track 1 后重核。
后者的 CPU data 按 imageSize 拷贝，绑定 unpack buffer 时传 offset，
尚无本专项图片证据。压缩格式枚举目前的 getter count 来源于
GL_NUM_COMPRESSED_TEXTURE_FORMATS；实际完整 getter 输出须与
extension string 一致（包括 indexed extension queries）。
注意 host 可能报告 HDR/sliced 3D：本专项并不因此转发它们。
若宿主 GLES 3.2 core ASTC 要求与实际能力不一致，不能通过隐藏
扩展字符串使一个不完整 GLES 3.2 声称变得合法，应检查真实
guest context 版本并单独记录既有版本边界。

## Stage 2 实施决策（待槽位）

1. **先实测原生能力，保留已有正确后端。** 固定 Native libraries
   与 pinned Browser 模块，以独立 standalone EGL/GLES pbuffer 和
   guest fixture 先取得 RED/能力组；记录 renderer、版本、格式、实际
   上传结果，不改 host capabilities 作实验绿灯。Zink 若 Vulkan native
   ASTC 不具备，先核对 Mesa 已有软件解码；ANGLE Metal 若自身支持，
   不另写 decoder。host direct, guest wire 分开验证；扩展只有在
   完整语义成立时一同发布。如果缺乏支持，优先在现有宿主/ANGLE
   texture 实现层补路径，不在 guest shader 或游戏数据层做转换。

2. **Browser wire。** 等 Track 1 明确新接口后，由生成定义或其
   指定表统一处理 CompressImage2D/3D 与 SubImage2D/3D 的 CPU
   input、PBO offset、null/empty 与错误。ASTC imageSize 必须在
   输入复制前与实际块跨度一致，先检查有符号维度和范围，普通
   GL 状态校验留给原 ANGLE frontend。零指针不作为真实 Wasm
   pointer 回传；PBO 解析须满足合法绑定、范围、同步，可复用已审阅
   BufferWgpu read/transfer API，不能把 offset 当裸地址。旧 cap
   非压缩命令仍受原限制；不盲目扩大通用命令上限。输入-only
   数据不做无意义 copy-back。合法错误转 GL error，raw 调用
   传输失败可追踪，不能 void thunk 假成功。

3. **WebGPU 原生路径。** 在 DisplayWgpu 获取实际 adapter 后
   查询 ASTC feature，按批准能力 requestDevice，再从实际 device
   查询是否启用。若支持且实现完整，才允许原生格式进入 caps；
   `wgpu_format_utils.cpp` / `wgpu_utils.cpp` 的 texture caps
   不能把 compressed 当通用 renderable/filterable 模板；根据
   激活格式实际能力设置 texturable/filterable，拒绝 attachment。
   `TextureWgpu` 的 compressed image 走 level redefine、staging、
   sync/flush；setStorage 需真实支持 immutable 逻辑和分配，
   cube/array 正确 layer count。区分 intended compressed format 和
   actual backing。原生压缩资源 usage 只含 copy src/dst + texture
   binding，不带 render attachment。ImageHelper 需专用
   block-row copy：tight bytesPerRow=ceil(w/bx)*16，mapped staging
   padded bytesPerRow=align256(tight)，rowsPerImage=ceil(h/by)，逐
   层/块行复制。不能沿用现有 stageTextureUpload 中的
   rowsPerImage=glExtents.height。预分配校验 stride/layer/mip
   范围，在实际 image replace、base/max level 切换与重分配时
   保存未覆盖的 subresources；0034 mip preservation 的 copy
   需按压缩物理 extent 审阅。WebGPU validation 错误必须为 0，
   不关闭验证。pixel QA 不依赖直接 FBO attach 压缩图。

4. **软件回退候选。** Pinned ANGLE DEPS 已固定 Arm astc-encoder
   `2319d9c4d4af53a7fc7c52985e264ce6e8a02a9b`（Apache-2.0；
   需随将来接入记录具体 license/notice）。优先评审 ANGLE 已有
   AstcDecompressor.cpp/GN 集成及其他 backend 的成熟实际回退。
   目前 Browser graph 排除了它且使用 NoOp，不能靠打开一个 flag
   就认为可用：已有 wrapper context cache 按 block 尺寸、
   profile 硬编码 ASTCENC_PRF_LDR，并明确有 sRGB TODO；输出 U8，
   dim_z=1，使用 worker pool。应支持各 LDR profile，并在 sRGB
   backing 中保存正确编码值，令 sampler 完成转换，避免 CPU/GPU
   双转换；按层解码，正确输出 stride；验证 RGBA8 精度、错误与
   threadless Wasm。优先解码专用 build，固定低线程数，限制 cache
   和临时内存，不将编码器引入 production；不自产 ASTC decoder。
   对 2D NPOT/缺 feature 的纹理可用 actual RGBA8/SRGB8_ALPHA8、
   维度与 mip 不变；逻辑压缩格式及 frontend validation 必须保留，
   不能靠改 internalformat 为 RGBA 从而接受本不合法操作。
   推荐先证明单一完整 fallback 后评估 aligned 原生快路径；
   有 feature 的设备若能满足全域 GL 语义则优先原生，否则
   按纹理在明确的分配/redefine 边界选实际 backing，避免无设计
   的混合 mip 格式、同一纹理中途丢内容。任一必要语义缺失时，
   暂不发布 LDR extension 或 28-format 能力；可分阶段送审。

## 测试素材（本阶段仅源代码和算术自检）

`tests/gles/astc-ldr/generate-fixtures.py` 原创 palette、RGBA
gradient source；14 footprints 的 56 个小 case（NPOT、aligned、
edge-update、one-block），linear/sRGB 共用块数据和各自 RGBA 参考。
采用合法 LDR UNORM16 constant (void-extent)，每个纹理有不同
色/alpha 的块，部分透明以发现 alpha 丢失。规范位布局与 pinned
astcenc 的 symbolic-to-physical constant color 路径一致。
`.astc` 是带 16-byte 容器头的文件供 decoder；`.blocks` 才是
GLES payload。参考 bottom-left，linear RGBA8 framebuffer，
禁用 blend/dither，nearest 采样；sRGB RGB EOTF 后比较字节，
alpha 原样，常量 case 容差预设 ±1 LSB（不得看结果后放宽）。
纯 Python 自检不代表独立解码器验证。

在新外部目录生成素材（不存在的子目录）：

```sh
python3 tests/gles/astc-ldr/generate-fixtures.py --out "$EVIDENCE/fixtures"
```

待放行后用固定 revision 的独立 astcenc CLI `-dl`/`-ds`
解码常量容器，核实方向、alpha 与预期；再为每个 footprint
对原创 `gradient.tga` 执行 `-cl`/`-cs` 编码及相应解码，例如
`astcenc -cl gradient.tga gradient-5x4.astc 5x4 -medium -j 1`
及 `astcenc -dl gradient-5x4.astc reference-5x4.tga`。
保存 revision、CLI hash/version、参数、raw block/decoded/reference
hash；解析 TGA origin，统一为底行优先。验证实数据不都是 void
extent，并预先定义 reference decode → sample RGBA8 的量化
容差：非恒定块依据 KHR decoder 规范及参考实现的 u8 rounding，
以 ±1 LSB 为初始门禁；另存误差统计，任何更改需独立规范依据
与审阅，不得因为自己 backend 出错而降低门禁。
本阶段未安装/编译 CLI，未称独立 decode 或梯度压缩已经完成。

## Stage 2 验收矩阵

每项分别在固定 Native Zink、Native ANGLE Metal、Browser ANGLE
WebGPU standalone 及真实 AArch64 guest GLES wire 运行；i386
按已有 ABI guest smoke/结构测试实测。没有能力的设备记录
明确 unsupported，不计为支持 PASS。对支持路径必须同时通过：

| 用例 | 验收 |
|---|---|
| 能力 | EGL/GLES renderer 与 context 版本、host extension/GL_COMPRESSED_TEXTURE_FORMATS；guest string、indexed strings/count、格式数与列表 28 项、无虚假 HDR/3D；Browser adapter vs device features 实际记录，真实有/无 feature 分支 |
| 14×2 全格式 | constant blocks + independent nonconstant reference；aligned/NPOT/1×1，逐像素 compare；nearest + linear filter、重复/边缘采样；测试多个方向并保存可视化颜色图 |
| mutable subimage | 局部 aligned replacement、最后合法 partial block (offset 2*bx,2*by, width bx-1,height 1，在 fixture npot 上)；未触及区域逐像素相等，包括其他 mip/layer/face |
| mip lifecycle | 从 base 到 1×1 每个手工上传不同颜色，包含 odd dims、分配前多级 staging、首次 draw 后更新非零 mip、base/max 调整与重分配；textureLod/texelFetch/GLES2 minification 方式证明选取实际 mip；GenerateMipmap 对 compressed 应 error |
| immutable | TexStorage2D + 各级 CompressedTexSubImage2D，TexStorage3D + 2D-array 各层分区；重复 TexImage redefining immutable 应 error 且旧图不变 |
| cube/array | 6 cube faces 各色与明确方向采样，array 多层和跨层 subimage；若基础 API 提供 cube map array 则必须补相应用例 |
| UNPACK/PBO | 标准非默认 pixel store 不改变 compressed tight blob，PBO offset 0/非零实际数据正确；没有 PBO 能力的 ES2 不测试 ES3 专属 API；ES3 不能把未实现 PBO compressed 路径当完整支持 |
| 错误 | 错误 imageSize（少/多）、misaligned offset、非边缘 partial width/height、格式 mismatch、负值/出界、非法 target、非方 cube face、immutable redefine、压缩 attachment；按官方 GL error，后续合法绘制仍正确，旧纹理像素/hash 不变；LDR-only path 不接受 TEXTURE_3D（已有独立合法宿主能力另记录）；unsupported extension 不列 28 formats |
| 4096² | 4×4 16 MiB、8×8 4 MiB；真实 upload/subupload + 多区非同色 sampling；记录 cap、raw rc、GL error、submit/readback 时间、峰值内存/进程基线及 allocator 受限时的正常失败；原 tight 64 MiB RGBA8、普通 16 MiB 非纹理 cap 门禁原样保持 |

大图实际用逐块生成的原始 compressed payload，禁止把同色全图当作
正确 stride/corner 的证明。紧密 LDR 4×4/8×8 base bytes 如上；
fallback 为 64 MiB RGBA8 base，完整 mip 链约 85.33 MiB
GPU 纹理（未计 alignment/driver metadata），相比压缩基础级
4×/16×；另计 managed/SAB/ANGLE heap、staging、decoder context
和同时存活数据。原生压缩完整链近似 4/3 base（tiny mip
以整块为下界）。这些是算术估算，不是测量；比较 native vs
fallback real RSS、Wasm heap、GPU allocation、CPU upload latency、
同步到 GPU completion 的时间、APK/publish 模块增量。
现有 Round 10 4K RGBA8 sampled RSS 高峰不能外推到低内存手机。
低内存/受限分配实测若不能安全通过，留作 unsupported 或
独立明确的限制；拒绝应可恢复，不产生不完整纹理假成功。
不扩大通用 wire 限制，不同时存储完整不必要 RGBA8 副本。

## 终版质量门禁（未运行）

放行后 merge main、固定新 baseline/patch 顺序；所有测试使用
新外部证据目录，记录 toolchain、renderer/feature/caps、源和产物
hash、fixture manifest、每条测试结果/退出码、实际 readback/PNG，
保留 RED/失败，不修改冻结 Round9/10 输入。
fresh clean build + fresh Browser publish，运行全 .NET/Python/Node、
原 11 WebGPU suites + ASTC、standalone Native/Browser 和上述
guest 矩阵。P02 Native ANGLE/Zink 原严格 lifecycle；P03 Browser
原严格 60+1+60、3/3 像素/条码、真实触控、HOME 实际 stock
壁纸与独立 audit，保留普通大纹理/padded 和既有场景门禁。
Godot、Luanti、STK、SPD 短回归依风险及调度串行执行；若原 APK
确实调用 ASTC，记录实际 format/upload/sample 路径，禁止修改
APK 或下载额外内容；不能以视觉菜单证明所有 ASTC 或 gameplay。
报告 native/fallback 判据及限制，记录实际体积、CPU、显存/heap。
最终检查 diff --check、CLEAN_NO_HOST_INFO、仅源代码和文档入 git；
不自行合入主线。

阶段 1 结论：具备实现决策与测试素材源，**运行时能力仍未确认**。
下一步需协调人明确授权 Track 1 合入后槽位，重审接口后才动
生产实现、重型编译、Chrome/GPU/Android。

## 阶段 2：固定后端能力与原生路径实现（2026-12-08）

合入 Track 1 基线 `8f4e78f1`（merge `ccb1eb86`），保留阶段
1 素材提交 `79c1b2a8`。以下新证据均来自独立外部目录
`/private/tmp/podish-astc-stage2.eOl6gt/`，旧 Round9/10/Track1
目录没有写入。0041 输入 Wasm hash 与协调人固定值一致：
`ea8a9620d4cd30827e5f4c3ac635dc7f3e7a6e4fc4f053ca9347433b6db5ce6c`。

### 实际 capability（不是编译枚举推断）

| 固定后端 | 实际 host/adapter/device 证据 | 选择 |
|---|---|---|
| Native ANGLE Metal | pinned `3a08fe158c95`，真实 Metal GLES 3.0 context；host LDR + 28 格式 | 保留宿主压缩，不编译新 decoder |
| Native Zink | qualified Mesa 25.0.7、KosmicKrisp Vulkan 1.4；真实 ICD physical feature `textureCompressionASTC_LDR=1`，28/28 optimal format flags `0x1d401` (sampled/linear-filter/blit-src 全有)，host GLES 3.0 LDR + 28 格式 | 保留宿主压缩 |
| Browser ANGLE WebGPU 0041 | 实际 Chrome adapter 同时有 `texture-compression-astc` **和** `texture-compression-unaligned`；装置仅获 swizzle，GL ASTC format 0、compressed upload export undefined | RED |
| Browser ANGLE WebGPU 0042 | pinned emdawn 声明并实际向 adapter 请求这两个可选 feature，返回的 device.features 均含两项。实际 ANGLE GL LDR 扩展及 28 格式 | 原生 GPU 压缩，不额外引入软件回退 |
| Browser 缺任意必要 feature | 完整 LDR 扩展不广告。控制组正常创建一个真实 WebGPU device，显式不授两项（不改 feature 返回值）；actual device features 缺失、0 ASTC formats、无 LDR，ASTC 上传 INVALID_ENUM | 如实 unsupported；未宣称不具备 feature 的实机已转为软件支持 |

`angle-caps.json`、`zink-caps.json`、`vulkan-caps.log`、
`browser-caps.log` 和 `browser-astc-gated.log` 均保留。
固定 Native libraries SHA-256（libEGL / libGLESv2 / qualified Zink /
KosmicKrisp）分别为
`f92a6b403e5c736b635afaf19ca97d6a205ee8bd59582c56338d85be05b955d8`、
`f057bd5ddbb8938ad5fa147b912224c210deb5047814b5205c2c77315709e08a`、
`6d744b393e6970d9c987157f4c75d3903a92ab5850f4787bab3a99b0169f6714`、
`519503231ebd3690995742631306d919e6784a6dad37337834ccb7cc898442ed`。
宿主还可返回自己的额外 HDR/sliced 3D 扩展；guest Native 不把这些
名称一并转发。未宣称完整 HDR、TEXTURE_3D 或 cube-array GLES 3.2
能力。

### 实现与真实 RED/GREEN

- Native 保留 generated 压缩 API 和 host implementation，只补
  `AngleDevice.Marshalling.cs` 的 exact LDR extension allowlist。
  首次候选只处理 LinearReader 后，真正 Native headless GLES
  两端仍返回 LDR=0/format=28（`guest-angle.log`、
  `guest-zink.log` 均失 1）。正常 pbuffer context 的
  LinearReader 为空，原 String/IndexedString 两处 early-return
  隐藏 extension；改为普通 native 与 LinearReader 都可查
  host ASTC，并保留 Managed context 和其他 legacy 扩展原范围。
  `guest-*-retry.log` 两端实际 guest 28 格式通过。
- Browser 使用 Track1 的 `GlesOp` 和输入-only direction，
  新导出四个 compressed image/subimage 入口（85/86/211/212
  原 ABI 不变），按 14 footprint checked 16-byte block count
  验证 signed dim/imageSize 后才复制。CPU pointer 仅用于 guest
  copy，wire 对 CPU pointer 清零，真实 PBO binding 则传 32-bit
  offset（含 0），JS 替换 CPU payload 为实际 Wasm scratch pointer。
  64 MiB CPU texture bound 只用于这些 texture commands，其他
  command limit 不扩；失败取得 GL error，原 raw E2BIG/ENOMEM
  语义保留。四项输入-only 不做 SAB copy-back。
- ANGLE patch `0042-enable-native-webgpu-astc-ldr.patch` 接续
  0041，不改 CPU noncompressed unpack skip。实际 device feature
  门控 texture caps；native ASTC mapping 直接用 intended 元素，
  不依赖未实现通用 format fallback；仅 texture binding/copy，
  no render target usage，ASTC row count 与 bytesPerRow 正确
  （256-byte mapped copy alignment），partial edge copy extent
  block-round，逻辑尺寸保持 NPOT。TextureWgpu 真正 stage compressed
  image/subimage 和 immutable allocation。PBO 沿用 BufferWgpu
  已有同步 readRange，和 CPU pointer 路径分开。ANGLE frontend
  仍做完整格式、目标、subimage 等校验。
- 首个真正 device features GREEN 模块仍在 compressed image
  首次调用发生 null indirect function（`browser-astc-first.log`
  / `browser-astc-debug.log`）：自动生成的 ASTC fallback 列表
  进入未实现的 initImageFallback，actual format 为 NONE。
  显式选 native ASTC backing 后直接 28 格式 + layered/PBO
  通过；扩大用例发现 mutable 5×4 base draw 后增加 mips 得
  ASTC error magenta（`browser-astc-final.log`），0034 特意跳过
  压缩旧级保存。0042 仅解除 ASTC 的这一排除，并保持原 logical
  check 后 block-round 实际 texture-to-texture copy。相同用例
  重跑全部 28 constant/gradient + mutable + 4K GREEN。
- 对缺 ASTC/unaligned 的浏览器不引入软件 fallback，因为本机能力
  已完整原生且软件路径要另外评估 profile/精度/内存和架构。
  新代码无生产 decoder；astcenc 只用于测试素材的独立参考工具。
  0041 基线 ES3 GL_FORMATS 已列出十种 ETC2/EAC，但实际压缩
  上传以前未导出；本轮未实现这些格式，Browser dispatcher 对
  非 ASTC 格式拒绝，不能宣称 ETC2/EAC/BC 已修复。

### 独立素材、干净构建和新实测

原 56 个 void-extent 样本通过 pinned astcenc decoder 独立逐像素
检查。参考 CLI 源由 ANGLE DEPS pin
`2319d9c4d4af53a7fc7c52985e264ce6e8a02a9b`
（Apache-2.0），独立 `astcenc-neon` SHA-256
`34cc201cbbda80109555b5b893f25b3a620e3132e365ca93aa7d0a46284c3cdc`，
不链接到 production/module。每 footprint 分别 `-cl/-cs`
medium，固定 `-j 1`，`-dl/-ds` 得 28 个非恒定块 gradient
reference（均验证不是仅 void extent），RGBA8 按前置 ±1 LSB
门禁；reference manifest SHA
`9677b9b488ce75673f6883c80a46b02c354572c1ae5a9d8316ad4a7d3c15d3a0`。
首次 CLI 常量验收的 TGA 逻辑行序误翻转被如实保留
(`reference-first-red`)；以已知独立常量矩阵确认容器的首块行
映射到 CLI 逻辑首行、在 GLES 是 y=0，修正仅在测试转码方向。
输出是用户自生成原图和压缩参考，不含第三方游戏素材。

0042 从只读 0041 源新 clone 按仓库 patch 应用，与候选源码
逐文件 diff 相等；fresh 294 个 ANGLE object 从无 obj 的
`wasm-angle-clean` 目录完整编译，fresh .NET Browser publish
使用固定 1.5m AArch64 archive（没有在此专项改变 CPU 原生模块）。
Native CLI 3m 常量/host 新 build 和后续 native GL allowlist
修正重编均 exit 0。终版：

| 实际运行产物 | SHA-256 |
|---|---|
| ANGLE 0042 Wasm | `b90be26e93fd3bc8feb537f62b44f565ce29b5013b40f8ac4c6621b59ecdc711` |
| ANGLE 0042 JS | `e40ef76c4f254391fb9798477fac01e58b8967d758d7f468ecb9633c82e8ef8e` |
| GLES manifest | `be09ae6848337cc7c35553a8ab91e8e318ea5755e62c2ee7d6fdddc248e07a6c` |
| dotnet.native Wasm | `591f34fe5e68526c798a3a1551aed0615a7afe2b62c4334a7116cce24884f33e` |
| Podish.Browser Wasm | `4a5411cf61630d587e6b643c23f06f594fca99d9b27ce822e93c79702b8cee3a` |
| Podish.Browser R2R | `5c67b1bd0b87be212596e296273036c7f159324cc4bf04dab25fda06f85a62ea` |

ANGLE Wasm 3,950,318 bytes，相比 0041 3,947,617 bytes 增
**2,701 bytes (0.0684%)**，GPU 原生压缩没有 RGBA8 解压
side allocation。独立 standalone 的 Native 双后端和 clean module
Browser 各 exit 0，实际 AArch64 guest Bionic/Native 两端和
Browser generated thunk actual worker/GPU 各 exit 0。所有支持
路径 28 constant formats、逐像素 NPOT/edge subimage、
non-default unpack ignore、invalid alignment/size/mismatch
保留原图、完整手工 mip chain、immutable、PBO、array/cube、
mutable mip growth/redefinition、非恒定梯度全部通过；28/28
nonconstant reference 每种最大误差 **1 LSB**。
Native 完整 guest 用例额外包含 linear 插值与 repeat，Browser
同一 C 用例也通过；Browser standalone 主要验证各
compressed commands 的采样与 mip lifecycle，实际 guest
还执行真实 fence/present。

实际图片：Native 两后端最后一幅 sRGB 12×12 nonconstant
gradient 对 linear RGBA8 FBO 的 37×29 readback 完全同 hash
`f6faab2d182221e2d4884f13486b5f80b8aef199a70632425159e2aa0d5a2694`；
放大 10× nearest 真实图 `angle-readback.png` /
`zink-readback.png` 的 SHA
`349fe0dccce76d16a0f059b1ca61a202e750c95bf0fe8e7ee7f9f32207b2ef20`。
Browser 实际 compositor Canvas `browser-verified/canvas.png`
SHA `a11ba33b262b81de7ae27039c6236b77c43f332c9f4676549d1536ede1fecd3f`，
可见最后一次 gradient 以及既有 4K palette 采样区域；
并非合成 PNG，不能单凭截图代替机械 FBO 比对。

### 4096² 与内存（参考设备）

4096² 4×4/8×8 的原生上传 payload 为实际 16,777,216 /
4,194,304 bytes，对 image、全尺寸 subimage 分别以不同颜色
块图做 64×64 多区域 sampling/readback。通过时间为调用返回
直至后续真实 FBO pixels，非物理帧率。一次测量（ms）：

| 路径 | 4×4 image / subimage through-readback | 8×8 image / subimage through-readback |
|---|---:|---:|
| Standalone Native Metal | 2.825 / 1.835 | 0.803 / 0.522 |
| Standalone Native Zink | 1.771 / 1.360 | 0.737 / 0.635 |
| Standalone Browser 0042 | 6.90 / 5.20 | 4.00 / 3.10 |
| AArch64 Guest Native Metal | 11.023 / 10.644 | 3.455 / 8.872 |
| AArch64 Guest Native Zink | 11.220 / 11.260 | 3.254 / 9.829 |

Browser guest 真实全套通过（exit 0），bounded terminal 截取
可能滚掉部分性能行；不假设未保留的特定时值。进程树 aggregate
RSS 每约 0.5 秒采样：Native ANGLE 131.5 MiB (2 样本)、Native
Zink 148.1 MiB (2 样本)，Browser 1565.4 MiB (15 样本)，
最小 host available 约 36–37 GiB。因共享页可能重复计数且
极短 Native 案例会漏过瞬时峰值，这只是参考采样，不是 GPU
dedicated allocation 或可外推到低内存手机的证明。WebGPU
native compressed GPU base 理论 16 / 4 MiB，free of 64 MiB
RGBA8 decompression copy，另有 block-aligned mapped staging，
实际 driver alignment/metadata 未直接量化，不把估计记为实测。
真实低内存压力和不具备可选 feature 的物理 GPU/浏览器未实测，
无软件回退宣称。

### 终版 standalone / 原 wire / 全量 unit 门禁

终版 fresh publish + clean 0042 的 11 个原 WebGPU suites
（NPOT 2/2、八个 mip scene、Godot ES3 27/27、triangle fan
4/4、facing 3/3、WGSL 11/11、legacy luminance 2/2、
sampler array、vertex attributes 7/7、inspector smoke、
STK focused 5 cases）逐项 exit 0。新的 ASTC standalone
和 device-withheld gating 也 exit 0。原 strict 4096² RGBA8
wire 完整 64 MiB image/subimage、4/4 padded unpack、
实际 67,125,248-byte over-cap raw -7、纹理不变、16 MiB
非纹理 limit 不变，exit 0；原 Godot ES3 high-pointer/UBO/sync
wire 精确 RGBA `64,128,191,255`、exit 0。都用同一 clean
module/fresh publish，而非旧 probe 上的功能推断。

六套 .NET 项目 **6,098 PASS / 1 existing skip / 0 fail**；
Browser wire arithmetic 33 checks（含 ASTC 4K、NPOT array、
tiny mip、empty、负值、溢出、非 ASTC 格式）。Node frontend
**10/10**、Browser touch queue 与 Swift device contract
通过。Python 229/229（分组逐个 exit 0，LTP 28 项按原
preinitialized platform cache）。注意首次 graphics-bridge
旧完整 manifest SHA 断言失败（其他 frozen ABI digests 已通过）；
仅将测试改为同时验证精确新增四项 signature、新完整 manifest、
移除四个 ASTC opcode 后旧 manifest 与旧 exports **byte-exact
hash**，并保留 i386/AArch64 generated thunk digest 与
inventory digest 的未变断言。原失败日志保留，独立重跑
graphics-bridge 16/16 PASS。实际 guest i386 全图形未单独
启动，不从 ABI hash 或 Fiberish.X86 tests 推断 i386 GPU
runtime 新验收。

### 扩大 PBO 验收发现并修复 Native Zink 独立缺口

不能用前面的 unaligned PBO offset=3 PASS 代替完整扩展。
扩展最终 fixture 加入 immutable 错误更新（读回不变）、
non-renderable FBO、PBO offset 0、16 和 3（fresh buffer/texture
分别测 image 与 subimage），以及 Browser >4 GiB 真实 guest
CPU pointer。Native Metal 和 Browser 扩大用例先 GREEN，
固定旧 Zink host 与真实 guest 的 offset=0 产生洋红而 GL error=0，
失败留在 `extra-host-zink.log` / `extra-guest-zink.log`。
独立隔离组 `zink-pbo-isolation.log` 在每次 fresh buffer 情况：

| PBO offset (bytes) | 固定旧 Zink image / subimage | 新 Zink 真实结果 |
|---:|---|---|
| 0 | (255,0,255,255) / 同 | (80,64,208,96) / 同 |
| 16 | (255,0,255,255) / 同 | (80,64,208,96) / 同 |
| 3 | (80,64,208,96) / 同 | (80,64,208,96) / 同 |

全部调用 GL error=0；错误与 16-byte block 对齐有关，而非 buffer
复用。Mesa pinned `st_CompressedTexSubImage` 的 fast path
对齐时把 ASTC block reinterpret 为 R32G32B32A32_UINT
render target 并 blit，非对齐则走已有
`_mesa_store_compressed_texsubimage`。因此新增 Apple Zink
packaging 专用 `mesa-astc-pbo-block-copy.patch`：仅 ASTC
layout 跳过这一 PBO blit，仍用 Mesa 原映射/紧密 block copy
保存原压缩 texture；不是 CPU ASTC decode，不更改其他压缩格式、
Vulkan capability、全局 render/transfer 路径或 guest ABI。
`prepare-host-zink.sh` 内容寻址 source ID 含该 patch。
固定 Mesa 25.0.7 tar SHA
`592272df3cf01e85e7db300c449df5061092574d099da275d19e97ef0510f8a6`，
fresh 944 objects 编译+framework 签名 exit 0，新
`PodishHostZink` SHA
`04f408a34ab697e7c847ae53322e9b42157d1c1beff92c3668d0eb59c6371def`，
16,0 MB 级 framework executable（与 qualified 旧版均为
15,994,864 bytes，无新依赖）；KosmicKrisp ICD 不变。
只验证 macOS host，未推断 iOS pass。使用旧 host library 的
PBO aligned 路径不合格；最终部署必须使用重新构建并通过此门禁
的 Zink host。

最终同一扩展 C fixture `native-astc.c` 重跑：
`host-angle-pbo-final.log`、`host-zink-pbo-final.log`、
`native-angle-pbo-final.log`、`zink-final-wire.log` 和
`browser-final-wire.log` 全 exit 0。新六项 fresh PBO image/
subimage 0/16/3 皆逐像素 PASS，28 constant、NPOT filter/repeat、
edge/negative/immutable/FBO、all mips、mutable array/cube、
大图与独立 28 nonconstant 参考全通过；Native 双后端最后
readback SHA 仍同前，实际 Browser final canvas SHA
`52d638e907364c1b9affa388c0212de1cf5cef5b6ab438fd1fb47c2cdc7726c5`。
原 Native headless GLES2/3 glyph/range/mip/opaque 等双后端
gate 也通过（Zink patched host 重跑），仅更新原 ES3 fixture
空 extension 的断言为 **实际 28 enum 全部出现才恰好一个
LDR 名称**，indexed 检查和越界 INVALID_VALUE 保持，其他
版本/功能断言不改。新增 frontend 受控 SAB RangeError
测试验证四项 CPU 压缩 op 都返回原 ENOMEM（不声称真实 RAM
压力已测）。

完整 PBO 增量后最终 guest 4096 through-readback ms：

| 实际运行路径 | 4×4 image / subimage | 8×8 image / subimage |
|---|---:|---:|
| Native ANGLE | 11.246 / 10.791 | 3.511 / 9.595 |
| Native Zink（新 patched Mesa host） | 9.437 / 10.186 | 2.964 / 9.381 |
| Browser 0042 actual wire | 27.390 / 18.620 | 5.335 / 5.280 |

新增 Zink、Browser 进程树 sampled aggregate RSS peak
232.2 MiB (3 样本) / 1541.0 MiB (16 样本)，说明同前的
sampled RSS 限制；不是单一纹理真实 dedicated VRAM。
native GPU 压缩基础级仍为 16 / 4 MiB payload，无软件解码
额外 64 MiB RGBA8 副本。软件 fallback 仍明确未交付。

### 联合全系统与原游戏（严格门禁不放宽）

P02（历史 qualified Round7 image；原 runner）：ANGLE 一次
exit 1，NO_TOUCH_TARGET，55 个 phase1 app readback
日志但 60 GPU transfer，SystemUI boot/phase1 单 PID 无
failure events，后续 checkpoints 未建立。旧固定 Zink 一次
exit 1，3/3 pixel+barcode、guest lifecycle、SystemUI 单 PID、
121 GPU transfer，但严格 producer 55+1+60 不是 60+1+60。
后发现 aligned PBO bug，换新 Mesa host 的唯一新 P02 尝试
仍 exit 1/NO_TOUCH_TARGET，55 phase1 logs+60 GPU、SystemUI
后续 checkpoints 未建立，无 observed failure events。
Track1 的 dc51bcae/Q03 同样 NO_TOUCH_TARGET 及 Round7 失败
已经有保留；不将 runner 限制武断归因于 ASTC，也不据此宣称
P02 PASS，不继续无限重复或改 gate。

Browser P03 第一次原 runner + independent audit 均 exit 1；
60+1+60 完整严格、真实 Canvas touch DOWN/UP（无 guest control
fallback）、phase1/phase3 现有像素/条码通过、463/463
whole-display queue，但缺 touch.png，严格 3/3 不成立。
fresh serial retry 原 runner/audit 仍 exit 1；60+1+60、真实
touch、touch/phase3 通过，phase1 实图 view top y=206 而旧
TOUCH_TARGET y=184，和 Round8/9 历史 22 px inset 一致；
center RGB 匹配而 barcode 错用坐标采到 center 色，严格 2/3，
510/510 whole-display（都不是 per-app FPS）。保持第一次和
retry 失败证据，不换 checker 或放宽阈值。**两次实际 HOME**
background PNG 固定 ROI [96,108,864,459) 均 0/269,568 纯黑、
986 种 RGB、crop SHA
`ba9744dff27e872336212fdc232999933bda0d4d052095b7fd7fd8d6aca4c278`
与 Round10 正常 stock wallpaper reference 完全一致。
第二次实际 background PNG SHA
`b04f407266e001889e38ae16a4b46fb3aeafaf034a571a339f6eb7ac2964756d`，
非 host 合成背景。

Godot Squash 原 signed APK、同一 fresh Browser runtime，
实际原 normal-control runner exit 0；人工复核真实 active
白地+橙色玩家+Score、gray game-over 和可读 Retry 文案，
预先定义 focus-checked guest Enter actual input RC0 后重见
活跃白地与玩家。三张实际图 SHA：
`early-05.png 476078a228dd7be83baf6cb462c903fa34ffe5efa2348c095b6bd9996b499b93`、
`early-08.png eed187cc23eb494b6b172e8fefc432f2c34b096c0653fd7e6ea6bfaeceede055`、
`early-22.png ecda4cf0e0a12feac8c77e0989ef41034440381afcf0e5b838a00bbff2de875c`。
这是真实游戏场景/重开验证，不是 performance/FPS 证明。

Luanti 原 signed APK，实际原 scene runner exit 0：
`scene-00.png` 主菜单完整 Logo/文字/真实 gear
SHA `e6fd1d39240f90c563b0ed8eafff166b089e1ee0fe2058572fe3919422b84b59`；
只批准实际截图 gear ROI，runner 验证 stable region 后真实
Canvas tap (768,114)；`scene-01.png` 清晰 Settings、Accessiblity/
Controls、Font size、GUI/HUD scaling，SHA
`75f28150cb79d58db0b7a39fa2dca09b5ee53f5d47b568e16e44ab13b6efc53e`。
人工复核 finish，无 network game/assets 下载，不宣称世界 gameplay。

STK 1.5 原 APK，原 scene runner exit 0。先实际 loading
refresh 无输入；方向盘 Control Apply、拒绝 Internet add-ons、
跳过 tutorial、实际 Singleplayer 共四次真实 Canvas tap；
main menu 完整 Logo / Story Mode / Singleplayer / Addons /
toolbar，随后 `Choose a Kart` 可见有纹理 Tux 3D kart、
stats bars 和选项角色图标。人工复核 finish，未开始赛道，
不重复 90s race 性能 protocol。关键 PNG SHA：
`scene-01.png 277f742a9a3b667ace772ab4b3779a1f33d3bc267fd3dae801d78859e71f3d8c`、
`scene-04.png 4f687dd8ab66a131fab73b7767a1b6c1ed29cce0624048c2cf9c20ccfab6cf2a`、
`scene-05.png 615456be4ac30ccc22325fa927214bfa99c33f6de39731b5dbdfdd8b07de4b5d`。

Shattered Pixel Dungeon 3.3.8 原 APK，原 scene/Q03 runner
exit 0。第一次 translucent Enter target 实时 region 变化
拒绝输入（保留 target_changed_no_touch）；新实际稳定入口
图标 tap，进入 Choose Your Hero/Warrior、Start、Continue，
第一层实图 `scene-05.png`。真实 Canvas move left 和 up，
地形/楼梯分别右移和下移 32 px，实图 `scene-07.png`。
预先定义的 heartbeat 30/30 guest HOME hold 运行，正常
guest KEYCODE_HOME RC0，实际 stock wallpaper
`q03-scheduled-home.png` SHA
`a67ddff21628d805987604559f41a6a34c01d42b5fe127b0566608ce014b4b6d`；
同一固定 ROI crop hash 与前两次 P03/Round10 **exact**，
986 RGB、zero black。生命周期实际 foreground→home→
foreground、pause/stop/new resume、scheduled reentry RC0、
Q03_SCHEDULED_COMPLETE；HOT `scene-08.png` 与 pre-HOME
同一 Warrior/地图位置。随后真实 Canvas up/right 两步，
`scene-09/10.png` 地形按方向偏移且出现新可见地图，
人工检查后 finish，未见相关 fatal/platform crash events。
关键 PNG：

| 场景 | SHA-256 |
|---|---|
| 初始一层 scene-05 | `abbf714fc2af4f03971d212a18ce10b3b36e8ab28c920469450138adf170d878` |
| 第二步后 pre-HOME scene-07 | `dc980a8b7b2866d93d832c25b9cd9760d27c4df5fb77c30910210f618ca3010d` |
| HOT same position scene-08 | `21b9a08a07af5075e4f676d73a0529bc12569b1274a233f4e8e1f8b07a157b5d` |
| HOT 后 up scene-09 | `de197d557559a405083ccf554728bfc85f73d02f3ac01d12abf3326df4cfc27f` |
| HOT 后 right scene-10 | `a14149b1d71c90e7fc9cb21b303843d24f974ddc02069456ad067fb88fd54803` |

这四款 game 使用同一前述 `clean-publish/wwwroot` 和
0042 Wasm 固定 hash，全部原签名 APK，原 runner 和实际
画面验证（Godot 实际 Enter、其余 game interaction true
Canvas touches，SPD HOME 阶段预定义 guest lifecycle
command 明示）。这些是 short visual/interaction regression，
并非证明各游戏实际使用了 ASTC upload 或物理 FPS；
游戏没有替代真实 ASTC fixture。无完整玩法/耐久性能宣称。

### 旧 Zink override fail-closed qualification

最终进一步避免只信旧宿主 extension 的问题：Apple
Mesa ASTC PBO patch 中 link-time implementation
revision 1，由 host bridge 新导出
`podish_zink_astc_pbo_block_copy_revision` 包装（不修改
guest GLES ABI；编译新 bridge 但未应用真正 Mesa patch 会
缺对应链接符号）。`HostGlLibrary` 只在 Zink marker=1
且本 context 实际 native LDR extension 存在时才转发 LDR；
Metal 仍只依据其真实 native string。显式选择旧 Zink
library 的普通 GLES 保持可用，但遮蔽 28 ASTC enum
（四个 GL 数值 getter 类型一致），拒绝 ASTC compressed
image/subimage/storage with GL_INVALID_ENUM，不做假成功，
其他格式原样。对于从未具备 GPU ASTC 特性的宿主，该实现
marker 当然不产生新的 capability。

最终带 marker 的新 package （fresh 944 object，
source ID `aca1df3b21fc...`）与 CLI publish exit 0，
最终 Zink executable SHA
`95e28a9502951c3c35e08041291ac1a18fa2180e5f27c2ad232b4a1ab575f475`，
仍使用原 ICD，Mesa block-copy 修复语义与前一候选一致。
使用真正旧固定 Zink library 的 AArch64 guest
`legacy-unsupported-guest.log` exit 0：
LDR=0/ASTC formats=0、Boolean/Float/Int/Int64 enum/count
一致、合法 ASTC image/storage INVALID_ENUM。新 qualified
Zink 和原 Metal 的真实 AArch64 guest 全套通过
(`qualified-zink-guest.log`、`qualified-angle-guest.log`)，
28 nonconstant references 每项 max 1 LSB，所有 PBO
及 4K 不退化。新 host marker 没有改变 Browser ANGLE/JS/GLES
wire 路径；游戏记录精确保留上一 fresh Browser runtime，
不会把未重新执行的每款游戏声称为后续 native-only
capability gate build 的独立运行。

### 最终 fresh publish 与 regression

最终 Native qualification 改动后重新运行全部 Native headless
（ANGLE、新 Zink、旧 Zink override，exit 均 0）、直接 EGL
像素以及 AArch64 Guest ASTC 全矩阵。最终 standalone module
仍是 clean 0042 build；随后 fresh publish `qualified-publish/wwwroot`：

| Artifact | SHA-256 |
|---|---|
| dotnet.native.wasm | `591f34fe5e68526c798a3a1551aed0615a7afe2b62c4334a7116cce24884f33e` |
| Fiberish.Core.wasm | `bdc8c4903f2f97cc41f10029a5b1d2ab078ff23576d0dd758951d9570ace65a6` |
| Podish.Browser.wasm | `9b7dcba25759d60bd0beda9a29eab4f89591e82c8b584bdb20b18fe2fb9e3fc4` |
| Podish.Browser.r2r.wasm | `f08f60dd0f1efcbca0bf00b1e6d93f748834c69102ec3716f80b4adbbe452f09` |
| angle-webgpu.wasm | `b90be26e93fd3bc8feb537f62b44f565ce29b5013b40f8ac4c6621b59ecdc711` |
| angle-webgpu.mjs | `e40ef76c4f254391fb9798477fac01e58b8967d758d7f468ecb9633c82e8ef8e` |
| gles-commands.mjs | `be09ae6848337cc7c35553a8ab91e8e318ea5755e62c2ee7d6fdddc248e07a6c` |

最终实际 Browser AArch64 Guest ASTC 全套 exit 0，
`browser-qualified/console.log`：28 独立 nonconstant
reference max 1 LSB，实际 4096² 4×4 image/subimage
28.490/19.470 ms，8×8 5.605/5.080 ms。原 ordinary 4K
（含 padded 64 MiB）、ES3 实际 Guest wire 均 exit 0。
原 11 个 WebGPU suites（facing、Godot ES3/WGSL、
inspector、legacy luminance、eight mips、NPOT、sampler
array、STK focused、triangle fan、vertex attributes）最终
11/11 exit 0。各自 .exit、.log 保留于 `probes-qualified/`；
并非以新的 ASTC fixture 代替原门禁。

最终 `qualified-dotnet/` 与 `qualified-unit/` 全部 exit 0：
六 .NET test projects 共 6098 passed、1 既有 skipped、
0 failed；独立 33 wire checks；Python 共 229 tests；
Node 10 tests；Browser touch queue、Swift contract typecheck
均 PASS。最终 `qualified-final.log` 记录串行执行顺序。

### 最终 P03 严格通过与收口

第三次也是最后一次 P03 使用上述最终 qualified fresh publish，
完全不修改原 runner/independent audit。两个 exit 均 0，
`p03-final-audit.log` / `p03-final/independent-p03-audit.json`：
**PASS_EVIDENCE_GATES**，module SHA 与 clean 0042 一致；
严格连续且 monotonic producer 60+1+60；真实 Canvas touch
delivered=true、guest control delivered=false；三张
960×540 capture 实际 center/barcode 3/3 PASS；display queue
411 submit / 411 complete（不是 app FPS）；SurfaceFlinger
desired/actual/ready rows 为 60/61/60，不能从这里推导完整持续
presented frames。

| Capture | SHA-256 |
|---|---|
| phase1.png | `d06dc4314e73957ed0925ca87fc70624fb23dd1835103c6f90e2636e61aa4dc7` |
| touch.png | `df862e2b2bd9e613d2ebbd79b019309b69b330065350c2c63831abe2ea2b45ea` |
| phase3.png | `0f6ae806df8087f1271ac01aed705b89522176bcc528c25d2ef20b4773a2a6c2` |
| background.png | `202df8666caf75345a32eb4950ef57741f435149cf31d72e4fa77fdb624b0748` |

最终四张实图人工复核：phase1 浅色、触控后蓝紫、phase3
深绿且 barcode 各正确；HOME 有 stock wallpaper、搜索栏
和导航条，不是黑桌面。实际 background ROI
[96,108,864,459) RGB hash
`ba9744dff27e872336212fdc232999933bda0d4d052095b7fd7fd8d6aca4c278`，
986 colors、zero black，exact Round10、此前 P03 与 SPD HOME。
保留前两次 P03 失败（missing touch capture / stale geometry），
不更改历史证据和门禁。P02 本轮严格结果仍非 PASS（见上），
不以 headless、P03、游戏短验收或已知 runner 限制代替，
也不将任何全系统/性能缺口称为通过。

最终输入校验 `final-fixed-inputs.log`、`final-input-sha.log`
全部 OK：0041/0040 固定 module、旧 native host/ICD、
Q03/Browser rootfs/layers、签名 APK、原 compositor/CPU archive
等未变化。原 guest-facing host-info checker 扩展到最终 ASTC
实际 Guest 输出，`final-host-info.log` 为
`CLEAN_NO_HOST_INFO`（branch diff + 61 guest-facing 文件/流）。
本专项只提交生产源码、patch、small fixtures 源码及本报告；
新 build/test 证据统一留在独立外部目录，不提交二进制。

结论：在本次真实 Apple host 上，qualified Native Zink、原
Native ANGLE Metal、具备两项所需 WebGPU device feature 的
Browser ANGLE 28 ASTC LDR formats 均有真实独立像素、
CPU/PBO compressed image/subimage、immutable、mip、
layered/array/cube、4K 与错误门禁证据。三者使用原压缩格式，
没有生产软件解码器。旧 Zink 或缺少所需 feature 的 Browser
不广告扩展/格式，诚实 unsupported。未测 i386 实机整套图形、
其它 GPU/iOS、极低内存压力；不主张 ASTC HDR、3D ASTC、
其他压缩格式新增支持或实际游戏 FPS。P02 全系统严格 runner
缺口仍须单独追踪。
