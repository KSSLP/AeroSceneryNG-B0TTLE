# AeroScenery NG

AeroFly FS 4 / AeroFly FS Global 地景生成器，用 C# 与 WPF 重写。目标是把原来「装 Java、开好几个窗口、手动点几百个区块、等官方 geoconvert」的流程，压缩成：**在地图上拖一个框 → 选级别 → 点开始**。

- 现代浅色 / 深色界面，无第三方 UI 框架，配置页与任务页带过渡动画
- 中英文界面即时切换，设置里可选语言并自动记住
- 矩形批量框选 + 网格单击微调，已制作区块自动用绿色标记
- 一次生成多个 AFS 级别，每个级别可单独指定影像细节（ZL）
- 同时输出 FS4（桌面 DXT1）与 FSG（手机 ETC2），或只出其中一种
- 128 线程下载（可调到 256）+ HTTP/2 + 流式 `.part` 断点续传；TTC 编码多线程
- 缓存目录可迁移、容量上限可设，超限自动清理最旧瓦片
- 官方 TTC 容器；DXT1 默认 zlib、ETC2 固定 LZHAM；自动打包 `dlc_scenery_<name>.tme`
- 可选额外保存未压缩的 2048×2048 PNG 原图，方便外部修图
- 内置约 10 个图源，支持天地图 / Mapbox 密钥与自定义 XYZ
- CLI 可脚本化，方便批量出图

---

## 1. 运行

需要 Windows 10/11 x64 与 .NET 10 桌面运行时。自己编译：

```powershell
dotnet build AeroSceneryNG.csproj -c Release
.\bin\Release\net10.0-windows\AeroSceneryNG.exe
```

发布成不依赖运行时的单文件：

```powershell
dotnet publish AeroSceneryNG.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```

输出在 `bin\Release\net10.0-windows\win-x64\publish\`。

首次启动会在 `%LOCALAPPDATA%\AeroSceneryNG\tilecache` 建影像缓存；如果该目录不可写（受限账户、沙箱），会依次退到 `%TEMP%\AeroSceneryNG\tilecache` 和程序目录下的 `tilecache`。

---

## 2. 界面流程

1. **选择制作区域**：左键拖拽 = 矩形批量框选；单击 = 按当前微调网格（L9–L14，默认 L12）加/减一格。卡片会即时显示经纬度范围、网格格数、实际 AFS 瓦片数和预计体积。地图上绿色覆盖表示输出目录里已经做过的区块，方便续做和补漏。
2. **影像图源与目标**：选图源；目标选 `电脑 FS4`、`手机 FSG` 或 `两者都要`。目标下方有 **「同时生成地形高程（DEM，电脑版）」** 开关；勾选后可选地形精度 `L10`（默认，和官方一致）到 `L13`（实验高精度，约 2.4 m/像素），还可勾选 **建筑体块（OSM，实验）** 把建筑轮廓烘成 2.5D 体块；旁边的 **下载** 按钮会按当前选区自动从 Overpass 拉取并缓存建筑轮廓，不需要手动找文件。
3. **输出级别**：勾选需要的 AFS 级别（9–15）。每一行右侧的 `− / 自动 / +` 是该级别单独的影像细节；点中间「自动」恢复 `级别 + 3`。级别应当连续，不要跳级。选 `手机 FSG` 或 `两者都要` 时，Level 15 会自动置灰并取消勾选。
4. **统一影像细节**：不想逐级设置时，用这个滑块统一覆盖；拖动滑块会按 `ZL − 3` 自动勾选输出级别，并保留从当前最低级别到最高级别的连续区间（例如原 L12–L14 拖到 ZL18 → L12–L15）。每一级右侧会同步显示实际使用的 Z 值。
5. **生成选项**：地景名、下载线程（默认 128）、跳过已存在瓦片、LZHAM（仅影响桌面 DXT1；默认关闭，zlib 更快）、自动 TME、输出目录、生成后安装。手机 ETC2 固定使用 LZHAM，不受此开关影响。
6. 点 **开始生成**。界面会自动切到 **任务详情** 页：左侧是总进度、四步阶段（准备 / 下载与转换 / 安装与打包 / 完成）、下载与转换统计、实时日志；右侧是任务信息和 `打开输出目录 / 取消任务 / 重新生成 / 返回配置`。下载、转换、安装仍然在同一个后台任务里连续执行，只是展示分开，不再停留在配置页。

### 设置与影像处理

「设置」里除了天地图 / Mapbox 密钥和目录，还恢复了原版 AeroScenery 的影像处理项：

- **外观**：深色 / 浅色主题即时切换并写入 `%APPDATA%\AeroSceneryNG\settings.json`，下次启动保持。
- **语言 / Language**：设置里可在中文与 English 之间即时切换，界面、任务页、日志、提示和错误信息都会同步翻译；选择会写入设置文件，下次启动保持。图源名称与说明也会跟着切换。
- **影像处理**：亮度、对比度、饱和度、锐度、红 / 绿 / 蓝通道微调，作用在每张 2048×2048 拼接图上，再编码为 TTC。默认关闭，关闭时输出与原始影像完全一致。
- **水面颜色统一**：按颜色识别偏蓝 / 青 / 深色的水体，统一混合到指定颜色（默认 `#1B4F8A`），并做连通区域面积过滤，只处理湖泊、河流等大片水域，避免把蓝色屋顶和停车场地标线也染蓝。这是近似处理，不是 OSM 水面掩膜；遇到蓝色建筑较多的地方可降低强度或关闭。
- **附加输出**：可勾选「同时保存未处理原图（PNG）」，把每块 2048×2048 的拼接图在调色/编码前另存到指定目录（默认 `文档\AeroSceneryNG\originals\<地景名>\L<级别>\`）。默认关闭，不占额外空间。
- **缓存管理**：缓存目录默认在 `%LOCALAPPDATA%\AeroSceneryNG\tilecache`，可改到其他盘；「缓存上限」默认 4096 MB（0 = 不限制），勾选自动清理后，启动和每次生成结束都会删除最旧的瓦片直到低于上限。反馈的「C 盘异常占用」通常是瓦片缓存长期累积，把目录换到 D 盘并设上限即可。

图源说明：

| id | 名称 | 密钥 | 备注 |
| --- | --- | --- | --- |
| `bing` | 必应卫星 | 否 | 全球覆盖稳定，部分网络下不可达 |
| `google` | 谷歌卫星 | 否 | 国内可能需要代理 |
| `esri` | Esri 高清影像 | 否 | World Imagery |
| `esri_clarity` | Esri Clarity | 否 | 城市区域更清晰 |
| `sentinel2` | Sentinel-2 无云 | 否 | 全球免密钥，分辨率较低 |
| `tianditu_img` | 天地图·影像 | 是 | 国内合规图源，需申请 key |
| `amap_sat` | 高德卫星 | 否 | 国内访问快，默认 |
| `tencent_sat` | 腾讯卫星 | 否 | 国内访问快 |
| `mapbox_sat` | Mapbox 卫星 | 是 | 画质好，需 access token |
| `yandex_sat` | Yandex 卫星 | 否 | 部分地区细节好 |

天地图与 Mapbox 的密钥在「设置」里填写。

---

## 3. 输出结构

### FS4（桌面）

```
<输出目录>\fs4\
  aeroscenery.json
  scenery\images\
    map_09_d280_9f00\          ← 9 级网格目录
      map_12_d2c0_9f30.ttc
      map_13_d2c0_9f30.ttc
      ...
```

安装：把 `map_09_*` 目录整个复制到

```
%USERPROFILE%\Documents\Aerofly FS 4\scenery\images\
```

即最终为 `...\scenery\images\map_09_d280_9f00\*.ttc`。勾选「生成后安装」会自动完成这一步。

### FSG（手机）

```
<输出目录>\fsg\
  dlc_scenery_BeijingDemo\
    scenery\images\map_09_d280_9f00.ttc
<输出目录>\dlc_scenery_BeijingDemo.tme
```

安装：把 `dlc_scenery_BeijingDemo.tme` 复制到

```
/storage/emulated/0/Android/data/com.aerofly.aeroflyfsg1/files/
```

TME 是 Store 的 ZIP，内部根目录与文件名一致，TTC 平铺在 `scenery/images/` 下（以标准 `dlc_scenery_test.tme` 为准）。

> 手机端只认 **ETC2**，桌面端只认 **DXT1**；两者不能混用。FSG 官方支持到 AFS Level 14（约 ZL17），更高精度的瓦片游戏不会加载。这也是旧工具在手机上「最多到 ZL16」的根本原因之一：旧流程既可能写错纹理格式，又常常把 Level 14 以上的图塞给手机。本工具在 FSG 目标下会把级别钳制到 14、影像细节钳制到 17。

仓库里的 `samples` 是早期生成示例，仅用于检查 TTC 结构；其 `_images.tme` 命名已被 v2.41 的 `dlc_scenery_<name>.tme` 取代，不要直接用于 FSG。

---

## 4. 命令行

```powershell
dotnet build Cli\AeroSceneryNG.Cli.csproj -c Release

# 北京二环，FS4 + FSG，级别 12/13/14，统一 ZL15
dotnet run --project Cli\AeroSceneryNG.Cli.csproj -c Release -- `
  --bbox 39.93,39.89,116.43,116.39 `
  --levels 12,13,14 --source esri --zoom 15 `
  --target both --out demoout --name BeijingDemo `
  --cache tilecache --workers 8 --download-threads 64

# 分级别指定细节：L12→ZL13，L14→ZL17
... --level-zooms 12:13,14:17

# 校验输出
dotnet run --project Cli\AeroSceneryNG.Cli.csproj -c Release -- --verify demoout

# 把某个 TTC 解成 PNG 看画质
... --png demoout\fs4\scenery\images\map_09_d280_9f00\map_14_d2c4_9f30.ttc

# 只跑编码基准
... --bench

# 打开影像处理并统一水面颜色
... --tune --brightness 8 --saturation 10 --water --water-color "#1B4F8A"
```

主要参数：

- `--bbox 北,南,东,西`：区域
- `--levels 12,13,14`：AFS 级别，逗号分隔
- `--level-zooms 12:13,14:17`：每个级别的影像 ZL；优先级高于 `--zoom`
- `--target fs4|fsg|both`；`both` 共用手机端上限（Level 14 / 影像 Z17）
- `--ttc-codec zlib|lzham`：仅影响桌面 DXT1，默认 `zlib`（快）；ETC2 固定 LZHAM
- `--workers`：TTC 编码线程；`--download-threads`：下载并发
- `--force`：不跳过已存在的瓦片
- `--no-tme`：不打包 FSG 的 `dlc_scenery_<name>.tme`
- `--install --fsg-dir <path>`：生成后复制
- `--tune`：启用影像处理；也可只给下面任意一项
- `--brightness --contrast --saturation --sharpness`：−100..100
- `--red --green --blue`：通道增益，−100..100
- `--water`：统一水体颜色；`--water-color #RRGGBB`、`--water-strength 0..100`
- `--originals`：额外保存未调色的 2048×2048 PNG 原图；`--originals-dir <path>` 指定目录
- `--download-threads`：默认 128，最大 256；实际速度主要受图源服务器和本地网络限制
- `--dl-bench N`：只测下载，打印 N 个源瓦片的 MB/s 与平均大小，用于排查网络/图源

---

## 5. 性能

16 核测试机，2048×2048、12 级 mip、zlib 载荷：

| 编码 | 1 线程 | 8 线程 | 16 线程 |
| --- | ---: | ---: | ---: |
| DXT1（FS4） | 约 580 ms/瓦片 | 约 116 ms/瓦片 | 约 81 ms/瓦片 |
| ETC2（FSG） | 约 7.9 s/瓦片 | 约 1.6 s/瓦片 | 约 1.3 s/瓦片 |

真实网络端到端（16 个 L9 区块，高德 Z12，DXT1，含下载、拼接、编码、清单）：**5.5 秒，33.2 MB，约 6.0 MB/s 输出 / 4.85 MB/s 下载**。优化前同一区域约 10.5 秒 / 1.1 MB/s。

下载器本身的裸吞吐（`--dl-bench 450`，高德 Z12）约 **11.9 MB/s**，所以端到端瓶颈是拼接 + 编码，不是网络。默认 128 下载线程、`CPU*3/4`（2–12）转换线程；低配机器可把下载线程降到 8–16，转换线程保持默认。

> 5 MB/s 是测试网络下的结果，实际速度取决于图源、地区、线路和 CPU。Bing 在部分网络不可达，默认图源已改为高德；可在界面里换 Esri / 天地图等。

---

## 6. 格式与兼容性

TTC 是 256 字节头 + `tmcompress` 块：

- 头：magic `0x303A`、version `0x100`、level、payload 长度、原始长度、宽高、mip 数、格式号
- 格式号：`10` DXT1、`12` DXT5、`21` ETC2
- 载荷：64 字节 `tmcompress` 头（magic `0xA810BEF4`）+ LZHAM 或 zlib 流

桌面 **DXT1 默认 zlib**（编码/解码更快）；手机 **ETC2 固定 LZHAM**，这是标准 FSG 移动端 TTC 的实际格式，不能用 zlib 替代。桌面 DXT1 可在界面勾选「LZHAM 压缩」或加 `--ttc-codec lzham` 切换。生成的 LZHAM TTC 已用独立 AeroflyConv 解码器验证可读。

官方商店地景里的 `map_*.ttc` 使用 Basis Universal（格式号 `0x12345671/72`），不是 DXT/ETC2。这类文件本工具只做识别、不做解码；自己生成的地景不依赖它们。

---

## 7. 项目结构

```
Core/        AFS 网格与投影、图源、下载缓存、拼接、TTC 写出、TME、任务调度
Ttc/         DXT1/DXT5/ETC2 编码器、LZHAM、TTC 读写与解码
Tth/         AFS 高程瓦片读写、Terrarium DEM 采样
UI/          WPF 界面、地图控件、视图模型
Theme/       Controls.xaml + Dark.xaml + Light.xaml
Cli/         命令行入口
docs/        效率与格式笔记
```

关键文件：

- `Core\Afs2Grid.cs` — AFS 世界网格、瓦片命名 `map_LL_XXXX_YYYY`
- `Core\MosaicComposer.cs` — 把 Web Mercator 影像重投影到 AFS 瓦片
- `Core\SceneryBuilder.cs` — 多级别、双目标、断点跳过、安装、TME
- `Core\ImageryCache.cs` — 多线程下载、Range 续传、磁盘/内存缓存
- `Ttc\TtcWriter.cs` / `Ttc\TtcReader.cs` — 容器读写
- `Ttc\EtcEncoder.cs` — ETC2 编码
- `Tth\TthFile.cs` / `Tth\TthWriter.cs` — 官方高程瓦片 `maph_*.tth` 读写
- `Tth\TerrariumDem.cs` — 从免密钥 Terrarium DEM 生成高程网格

---

## 8. 高程（实验）

AFS4 的高程瓦片是 `scenery\elevation\maph_LL_XXXX_YYYY.tth`，格式已从官方文件反推并验证：

- 256 字节头：magic `0x0009FBF1`，层级、数据长度、原始长度、最低/最高海拔、1028×1028 网格、2 字节采样
- 60 字节 `tmcompress` 块头 + LZHAM 载荷
- 2,113,568 字节解压后是 1028×1028 的 **uint16**，按 `-500..9000 m` 线性归一化
- 1024×1024 主体，四周各 2 像素裙边；**第 0 行在南边**（和影像瓦片相反）

命令行原型：

```powershell
AeroSceneryNG.Cli.exe --tth-gen --level 10 --grid 843,637 --out maph_10_d2c0_9f40.tth
AeroSceneryNG.Cli.exe --tth maph_10_d2c0_9f40.tth --tth-png
# 高精度地形 + OSM 建筑体块（实验）
AeroSceneryNG.Cli.exe --bbox 39.98,39.90,116.42,116.30 --levels 9 --source amap_sat --zoom 12 `
  --elevation --elevation-level 12 --buildings --out hires
# 离线建筑轮廓（Overpass JSON）
AeroSceneryNG.Cli.exe ... --buildings-file buildings.json
```

`--grid` 是 AFS 网格索引；例如北京 `843,637` 对应 `maph_10_d2c0_9f40`。用 Terrarium DEM（免密钥）生成后与官方同瓦片比较，平均误差约 **0.57 m**，结构、压缩比一致（官方 839,878 B，生成 848,212 B）。

图形界面已接入：在「2 影像图源与目标」目标选择下方勾选 **同时生成地形高程（DEM，电脑版）**，生成影像时会按选区自动生成 `output\fs4\scenery\elevation\maph_LL_*.tth`，和 `output\fs4\scenery\images` 组成一套完整 FS4 地景；勾选「生成后安装」时会复制到 `文档\Aerofly FS 4\scenery\elevation`。命令行对应 `--elevation`。

**高精度（实验）**：地形精度可选 L10–L13。L10 为官方同款 1028² 网格，L12/L13 分别约为 9.5 m / 4.8 m 像素间距（40°N），瓦片数量按 4×/16× 增长，体积和耗时也近似按此增长；游戏引擎是否渲染 L10 以上尚未完全验证。L11–L13 的 `maph_*.tth` 仍是标准格式，可先用一两个瓦片在游戏里确认效果，再批量生成。

**建筑体块（实验）**：勾选后用 OSM/Overpass 建筑轮廓，按每个 footprint 的平均地面高程抬升为平顶体块，写入同一份 TTH。它只是 2.5D 高度场，不是真 3D 模型，近距离会看到斜面/无立面，只适合中远距离城市轮廓。当前网络下 Overpass 可能返回 502/超时；失败时会记录错误并保留纯地形。设置里新增 **建筑数据（可选）**，可选择一个 Overpass JSON 文件，生成时优先使用本地文件；命令行对应 `--buildings-file <JSON>`。也可以先用可访问的网络/代理下载该 JSON 再生成。

**内置下载（v2.36）**：勾选建筑体块后，旁边的「下载 OSM 数据」按钮会按当前选区向 Overpass 逐块请求建筑轮廓（自动尝试多个镜像），成功后保存为本地 JSON 并自动填入建筑数据路径，下次生成直接复用缓存，不再依赖网络。若所在网络访问 Overpass 不稳定，按钮会提示错误，此时仍可用下面的离线 PBF。

## 离线 OSM PBF（v2.35）

除 Overpass JSON 外，设置里的「建筑数据（可选）」和 CLI 的 `--buildings-file` 现在也支持 OSM PBF（`.osm.pbf`）。推荐从 Geofabrik 或 BBBike 下载城市/省级提取，解析完全在本机完成，不依赖 Overpass：

```bat
AeroSceneryNG.Cli.exe --bbox 39.98,39.90,116.42,116.30 --levels 9 ^
  --source amap_sat --zoom 12 --target fs4 --out hires ^
  --elevation --elevation-level 12 --buildings ^
  --buildings-file beijing.osm.pbf
```

PBF 解析器支持 raw/zlib Blob、DenseNodes、普通 Node 和 building way；会分两遍读取（先收集建筑 way 和节点 ID，再解析这些节点坐标），内存与建筑数量相关，而不是整个文件。城市级 20–50 MB 提取很合适；全国包会占用较多内存。没有 `height`/`building:levels` 的建筑默认按 6 m 处理，最高 300 m。建筑体块仍是 2.5D 高度场，不是 3D 模型。

## TTC / ETC2 兼容性修复（v2.38）

用一份标准 FS Global 移动端 `map_09_b700_8600.ttc` 逐字段对照后，确认移动端 ETC2 的容器格式是：

- `0x08`（extra/level）= `0`；
- `0x24` = `0x00410101`，`0x28` = `0`（不是桌面 DXT 的 `0xFFFFFFFF`）；
- `0x100` 起必须是 64 字节 tmcompress 头 + **LZHAM**；标准移动端 TTC 不使用 zlib。

v2.38 的 ETC2 写出已按上述标准固定：ETC2 强制 LZHAM、level 字段写 0、flags 写 `0x00410101/0`，tmcompress 头与标准文件逐字节一致。桌面 DXT1 仍保持参考转换器的颜色 flags 与 zlib。Android 0.9 同步该修复，并保留原生 NEON + ETC1 兼容块（ETC2 RGB 的子集）。

重要：旧版本生成的 ETC2 TTC 不能复用。测试 0.9 时请卸载旧版、清除应用数据，或换一个未生成过的区域，否则“跳过已存在瓦片”会保留旧文件。

## TME 打包修复（v2.41）

用一份可正常显示的 `dlc_scenery_test.tme` 对照后确认：FSG 的 TME 必须是 **Store（ZIP method 0，不压缩）**，内部根目录与 TME 文件名（去掉 `.tme`）一致，并显式包含 `scenery/images/` 目录项；TTC 直接平铺在 `scenery/images/` 下，不再多一层 `map_09_*` 子目录。

v2.38 及更早版本使用 Deflate（method 8）、根目录固定为 `fsg_scenery_<name>_images`，与 TME 文件名不一致，因此 FSG 可能完全不加载。v2.41 的 `TmePackager` / `SceneryBuilder` 已改为：

- 输出 `<输出目录>\fsg\dlc_scenery_<name>\scenery\images\*.ttc`；
- TME 文件名与内部根目录均为 `dlc_scenery_<name>`；
- Store（`CompressionLevel.NoCompression`）；
- 显式写入根目录、`scenery/`、`scenery/images/` 三个目录项；
- TTC 平铺在 `<root>/scenery/images/` 下，不带 level-9 子目录；
- TME 只打包本次选区生成的 TTC（`plans` 对应的 `FsgPath`），不再把输出目录里旧区域/旧地景名残留的瓦片一起打包；
- 指定 FSG 目录时，会同时复制 `dlc_scenery_<name>` 文件夹和 `dlc_scenery_<name>.tme`。

旧 TME 必须删除后重新生成；旧版 `fsg_scenery_*_images` 目录不要混用。

## ETC2 level 字段修复（v2.42）

v2.41 曾按一份诊断报告把 ETC2 TTC 头偏移 `0x08` 改成实际层级（9/10/11…），但实测移动端 ETC2 地形瓦片必须写 **0** 才能正常注册；写成实际层级后文件存在、解码正常，但游戏里不显示。

v2.42 起：

- ETC2：`0x08 = 0`，`0x24 = 0x00410101`，`0x28 = 0`，载荷固定 LZHAM；
- DXT1：`0x08 = 实际层级`，不受影响；
- 已用一份 L9 ETC2 瓦片逐字段验证：`fmt=0x15`、`u24=0x00410101`、`u28=0`、载荷 `40 00 00 00 F4 BE 10 A8…`。

旧版 ETC2 TTC 仍会被“跳过已存在瓦片”保留，升级后必须清除旧输出或换区域重新生成。

## 10. Android 客户端（0.15）

仓库包含 `AeroSceneryMobile/`，与桌面端共享 `Core/`、`Ttc/`、`Tth/` 代码。

- 目标：手机 FSG，输出 ETC2 TTC + `dlc_scenery_<name>.tme`
- 构建：`.NET 10 Android workload`；详见 `AeroSceneryMobile/ANDROID.md`
- Native ETC 编码：etcpak（BSD-3-Clause），`lib/<abi>/libetcpak.so` 已预编译
- 0.15 修复：ETC2 TTC 头 `0x08` 固定为 0；否则 FSG 不显示
- Release APK：`AeroSceneryNG-Android-0.15.apk`

仓库不包含签名 keystore、APK 构建产物和测试地景。

