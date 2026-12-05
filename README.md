# AeroScenery NG
1.本项目原创代码采用 **MIT License**，见 `LICENSE`。第三方组件、算法和商标说明见 `THIRD-PARTY-NOTICES.md`，其中最重要的是：

- `SixLabors.ImageSharp 3.1.5` 使用 Six Labors Split License，不适用本项目的 MIT 许可。
- LZHAM 算法来自 Rich Geldreich 的公有领域实现，C# 移植来自作者的 AeroflyConv 项目。
- ETC2 编码器的 EAC 布局与表搜索参考了 etcpak（BSD-3-Clause）。

本项目是**非官方工具**，与 AeroFly / Aerofly FS 的开发商和发行商无关联。仓库不包含任何官方游戏 `.ttc` / `.tth`、图源缓存、API 密钥或下载的影像。使用者需自行遵守各图源的服务条款。

2.本分支在AeroSceneryNG原有基础上做出如下改动：

- 确保可用性
- 删除mobile版本
- 添加bing混合图源（带路网）
- 自动打包选择（Bandizip、7-zip）

3.使用须知：

- 需提前安装Aerofly Content Converter （无需Geoconvert）
- 需在设置中开启“保留PNG”
- 缓存上限设为1024MB（否则会很卡）
- 选择图源“必应混合”可以看到包括路网的地图，但生成是注意换成别的图源
