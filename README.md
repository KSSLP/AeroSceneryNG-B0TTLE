# AeroScenery NG - B0TTLE 分支

**当前版本：PC 版 `B0TTLE-20270101.2` · Mobile 版 `B0TTLE-20270101.2`**

**⚠️ 重要声明：**
本项目是 [Serein949/AeroSceneryNG](https://github.com/Serein949/AeroSceneryNG) 的**第三方 Fork 分支**。本项目不是官方版本，主要由 KSSLP 维护，旨在优化中国大陆用户的网络环境和生成流程。

---

## 1. 版权与许可
本分支的原创改动代码采用 **MIT License**，版权归 KSSLP (c) 2026 所有，详见 `LICENSE` 文件。
第三方组件、算法说明见 `THIRD-PARTY-NOTICES.md`，主要依赖如下：
- `SixLabors.ImageSharp 3.1.5` 使用 Six Labors Split License。
- LZHAM 算法及其 C# 移植基于公有领域实现。
- ETC2 编码器的 EAC 布局参考了 etcpak（BSD-3-Clause）。

本项目是**非官方工具**，与 AeroFly / Aerofly FS 的开发商（IPACS）无关联。仓库不包含任何官方游戏文件、图源缓存或密钥。使用者需自行遵守各图源的服务条款。

---

## 2. B0TTLE 分支的独有改动
基于原项目（Serein949/AeroSceneryNG），本分支做出了以下针对性的二次开发：
- **图源增强**：新增必应混合图源（带路网）。*（注：建议用于选址参考，实际生成地景时请切换回纯卫星图，否则地景会包含扁平的道路标注文字）。*
- **智能容错**：新增“图源无缝降级”机制，主图源下载失败时自动切换至备用图源。
- **内置搜索**：新增高德地图多边形边界自动框选功能。
- **流水线重构**：将下载与转换解耦（双阶段流水线），解决网络带宽跑不满的问题。
- **精简体积**：删除了原项目中本项目不再使用的 Mobile 版本代码。
- **自动搜索**：通过unipas、photon、高德服务自动匹配城市并自动框选，其中，高德服务需要自行在高德开放平台注册获取API，且此服务精度最高
- **建筑数据全球直连**（PC 与手机版通用）：建筑体块的在线下载源从公共 Overpass 镜像改为 **Overture Maps 全球建筑瓦片（PMTiles）**，通过 Cloudflare / AWS CDN 提供，免账号、免 API 密钥、全球可用；不可用时自动回退到 Overpass 镜像，仍支持导入本地 JSON / `.osm.pbf` 离线使用。详见下方“建筑数据源”。

---

## 3. 使用须知（必读）
因本分支采用了**纯 C# 原生直写 TTC** 的生成逻辑（不再依赖官方 SDK），在使用前请务必确认：
1. **无需安装**任何官方 SDK （Geoconvert/Content Converter）。
2. 请在界面的“设置”中，**务必勾选“同时保存未处理原图（PNG）”**。
3. 建议将“缓存上限”设置为 **512MB - 1024MB**（过高会导致程序在拼图时内存占用过大甚至未响应）。
4.程序可能会卡在最后一个文件的生成，会有Windows通知并把软件置于前台，请自行点击“取消任务”和“重新生成”以执行断点续做

---

## 4. 建筑数据源（PC 与 Android 通用）

勾选“建筑体块（Overture/OSM，实验）”并生成高程/影像时，若“建筑数据”留空，程序按以下顺序取建筑轮廓：

1. **Overture Maps 全球建筑瓦片（主源，默认）**
   - 地址：`https://tiles.overturemaps.org/<最新发布>/buildings.pmtiles`，发布号从 Overture STAC 目录 `https://stac.overturemaps.org/catalog.json` 自动解析，并内置固定发布号与 AWS S3 直连地址作为备用。
   - 仅用 HTTP Range 请求按需拉取：127 字节文件头 → 根/叶目录 → 选区覆盖的矢量瓦片；不会下载整包（全球约 180 GB），无需任何密钥。
   - 瓦片按 `z/x/y` 解码为建筑外轮廓与高度（`height` / `num_floors` / `min_height`，缺失时默认 6 m），与原有 `BuildingFootprint` 管线完全兼容。
   - 普通城市选址使用 z14（带高度属性）；选区过大时自动降到 z13/z12/z11/z10 以限制瓦片数（实测 z10 以下几乎无建筑瓦片；超出 z10 覆盖范围的超大选区建议改用本地 `.osm.pbf`）。
   - 原始 `.mvt` 瓦片缓存在缓存目录 `overture/<标签>/`，同一区域第二次生成不再联网。
2. **Overpass 公共镜像（自动回退）**：Overture 全部端点不可达时，按原有方式分块请求 `overpass-api.de`、`overpass.kumi.systems`、`overpass.private.coffee`。
3. **本地离线文件**：设置里选择或直接放入 `文档\AeroSceneryNG\buildings\` 的 Overpass 兼容 JSON / `.osm.pbf`，完全不联网。

可选环境变量：
- `AEROSCENERY_BUILDINGS_SOURCE=overpass`：跳过 CDN，直接走 Overpass 镜像（例如需要 OSM 原始高度标签时）。
- `AEROSCENERY_OVERTURE_PMTILES=<url1>;<url2>`：把自建镜像/代理放在最前面（仅接受 `https://`，分号分隔）。

Overture Maps 数据由 OpenStreetMap、Microsoft ML Building Footprints、Google Open Buildings、Esri 等开放数据融合而成；使用与分发须遵守其归属要求，见 `THIRD-PARTY-NOTICES.md`。
