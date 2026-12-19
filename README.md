# AeroScenery NG - B0TTLE 分支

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
- **打包优化**：移除内置打包，改为调用外部压缩软件（Bandizip），彻底解决安卓端 TME 包解析失败的问题。注意需要下载Bandizip，推荐6.29版本https://bandisoft.app/bandizip.old/BANDIZIP6-SETUP.EXE
- **流水线重构**：将下载与转换解耦（双阶段流水线），解决网络带宽跑不满的问题。
- **精简体积**：删除了原项目中本项目不再使用的 Mobile 版本代码。

---

## 3. 使用须知（必读）
因本分支采用了**纯 C# 原生直写 TTC** 的生成逻辑（不再依赖官方 SDK），在使用前请务必确认：
1. **无需安装**任何官方 SDK （Geoconvert/Content Converter）。
2. 请在界面的“设置”中，**务必勾选“同时保存未处理原图（PNG）”**。
3. 建议将“缓存上限”设置为 **512MB - 1024MB**（过高会导致程序在拼图时内存占用过大甚至未响应）。
4.程序可能会卡在最后一个文件的生成，会有Windows通知并把软件置于前台，请自行点击“取消任务”和“重新生成”以执行断点续做
