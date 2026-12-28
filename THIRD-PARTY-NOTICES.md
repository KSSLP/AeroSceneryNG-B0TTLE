# \# Third-Party Notices

# 

# AeroScenery NG - B0TTLE 分支是一个非官方的社区工具，与 AeroFly / Aerofly FS 或其任何影像提供商无附属、认可或赞助关系。

# 

# \## SixLabors.ImageSharp 3.1.5

# 

# 本应用程序使用 ImageSharp 进行图像解码、编码和 PNG 输出。

# 

# \- Copyright (c) Six Labors

# \- License: Six Labors Split License 1.0

# \- https://github.com/SixLabors/ImageSharp/blob/main/LICENSE

# 

# ImageSharp 是第三方依赖，\*\*不\*\*适用本项目的 MIT 许可。如果您重新分发二进制文件，请保留 ImageSharp 的许可证和包元数据。商业使用可能需要从 Six Labors 获得单独的许可证。

# 

# \## LZHAM

# 

# TTC/TTH 载荷编解码器是一个兼容 LZHAM 的 C# 实现。

# 

# \- 原始 LZHAM 算法和 C++ 参考：Rich Geldreich，公有领域

# \- 本分支所使用的 C# 移植版，其初始架构基于社区开源项目（包含原作者 Serein949 的贡献）。本项目（KSSLP）在此基础上进行了集成与修改。

# 

# \## ETC2 encoder

# 

# ETC2 编码器遵循 ETC1/ETC2 块格式。其 EAC Alpha 布局和表搜索基于 etcpak 使用的方法和表。

# 

# \- etcpak: Copyright (c) 2015 Bartosz Taudul

# \- License: BSD 3-Clause

# \- https://github.com/wolfpld/etcpak

# 

# \## .NET / WPF

# 

# 桌面应用程序目标框架为 .NET 10 和 Windows Presentation Foundation。

# 

# \- Copyright (c) .NET Foundation and Contributors

# \- License: MIT

# 

# \## Imagery and trademarks

# 

# 源代码中包含第三方影像服务的 URL 模板。它不包含、缓存或重新分发任何影像、地图瓦片、API 密钥或游戏资产。用户有责任遵守每个提供商的服务条款以及他们输入的密钥。

# 

# AeroFly, Aerofly FS 4, 和 Aerofly FS Global 是其各自所有者的商标。本项目是一个独立工具，不附带任何官方游戏内容。

## 建筑轮廓数据（Overture Maps / OpenStreetMap）

“建筑体块”功能默认从 Overture Maps 的公共建筑瓦片档案下载（`tiles.overturemaps.org` / AWS S3，PMTiles 格式，仅按需读取选区瓦片），失败时回退到 OpenStreetMap Overpass 公共镜像，或读取用户提供的本地文件。程序不内嵌任何建筑数据。

- Overture Maps Foundation：https://overturemaps.org ，归属要求见 https://docs.overturemaps.org/attribution 。Overture 建筑数据融合自 OpenStreetMap（ODbL 1.0）、Microsoft Global ML Building Footprints（ODbL）、Google Open Buildings（CC-BY-4.0）、Esri Community Maps 等开放来源，具体来源标注记录在每个要素的 `sources` 属性中。
- © OpenStreetMap contributors，Open Database License (ODbL) 1.0：https://www.openstreetmap.org/copyright
- 下载到的建筑轮廓衍生素材（如 `buildings_*.json`）与生成的地景一并分发时，使用者应保留上述归属说明并遵守 ODbL 的相同方式共享要求。Overture Maps 与 OpenStreetMap 均与本项目无附属或背书关系。
- PMTiles v3 与 Mapbox Vector Tile 2.1 的读取逻辑为本项目自行编写的纯净 C# 实现（`Tth/PmtilesArchive.cs`、`Tth/MvtBuildings.cs`），未引入额外第三方库或程序集。

# 

# \## 官方转换器调用声明

# 

# 本项目在工作流中会调用 IPACS 官方提供的 `Aerofly Content Converter` 工具（需用户自行安装）。本项目源码中不包含任何官方工具的可执行文件或反编译代码，仅通过标准配置文件（`config.tmc`）调用其公开接口，符合官方 SDK 的使用规范。
