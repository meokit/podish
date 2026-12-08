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
