# AeroScenery NG — Android B0TTLE-0.17

FSG（AeroFly FS Global）移动端地景生成器。输出 ETC2 TTC + `dlc_scenery_<name>.tme`。

## 环境

- .NET 10 / 11 SDK + Android workload（`dotnet workload install android`）
- Android SDK 36（`platforms;android-36`、`build-tools;36.0.0`）+ JDK 17
  - 安装平台：`sdkmanager "platforms;android-36" "build-tools;36.0.0" "platform-tools"`
    （`sdkmanager` 在 `%LOCALAPPDATA%\Android\Sdk\cmdline-tools\latest\bin`）
  - 无 JDK 时：下载 Microsoft Build of OpenJDK 17 解压，构建时加 `/p:JavaSdkDirectory=...`
- NDK 27.2（仅修改 native 编码器时需要）
- Windows 构建，arm64 手机（APK 同时含 x86_64，供模拟器）

## 构建

**务必先清理 `bin/` 和 `obj/`**（原因见下面的“构建注意事项”）。用脚本最省事：

```bat
AeroSceneryMobile\build-release.cmd
```

或手动：

```powershell
Remove-Item -Recurse -Force .\AeroSceneryMobile\bin, .\AeroSceneryMobile\obj
dotnet build .\AeroSceneryMobile\AeroSceneryMobile.csproj -c Release `
  -p:JavaSdkDirectory="$env:LOCALAPPDATA\Android\jdk17\jdk"
```

Release 签名需要自己的 keystore（仓库**不包含**签名密钥）：

```powershell
dotnet build .\AeroSceneryMobile\AeroSceneryMobile.csproj -c Release `
  -p:AndroidKeyStore=true `
  -p:AndroidSigningKeyStore=C:\path\to\your.keystore `
  -p:AndroidSigningKeyAlias=youralias `
  -p:AndroidSigningKeyPass=YOURPASS `
  -p:AndroidSigningStorePass=YOURPASS
```

输出：`AeroSceneryMobile/bin/Release/net10.0-android/com.aeroscenery.mobile-Signed.apk`

## 构建注意事项（0.16 闪退根因）

**增量 Release 构建会产出启动即闪退的 APK，必须清理后重建。**

表现（logcat）：

```text
java.lang.UnsatisfiedLinkError: No implementation found for void
  crc...MainActivity.n_onCreate(android.os.Bundle)
```

原因不是代码逻辑，而是**增量构建复用了过期的 `libxamarin-app.so`（JNI typemap）**：

| 构建方式 | `lib/x86_64/libxamarin-app.so` | APK 条目数 | 结果 |
|---|---|---|---|
| 清理后构建 | ~1,272,416 字节（含 `Java_crc..._n_1onCreate` 符号） | 319 | 正常 |
| 增量构建 | ~966,952 字节（缺 JNI 名称表） | 83 | 启动闪退 |

判断手上 APK 是否可用：

```powershell
Add-Type -AssemblyName System.IO.Compression.FileSystem
$z=[System.IO.Compression.ZipFile]::OpenRead("...\com.aeroscenery.mobile-Signed.apk")
$z.GetEntry('lib/x86_64/libxamarin-app.so').Length   # ~1272416 = 正常，~966952 = 坏包
$z.Entries.Count                                     # 319 = 正常，83 = 坏包
$z.Dispose()
```

## Native ETC 编码器

`lib/arm64-v8a/libetcpak.so` 和 `lib/x86_64/libetcpak.so` 是预编译产物，日常构建不需要 NDK。

修改 `native/asng_etcpak.cpp` 或 etcpak 源码后，设置 `ANDROID_NDK` 并运行：

```bat
AeroSceneryMobile\build-native.cmd
```

etcpak 源码位于 `AeroSceneryMobile/etcpak-src/etcpak-master`，BSD-3-Clause。

## 使用

1. 安装 APK，打开后在地图上选区域：
   - 点“框选”进入选格模式：**单击切换一个 AFS 网格格，拖拽选中矩形内的所有网格格**。
   - 底栏“网格 L12”旁的“粗/细”调节微调网格级别（L9..L14，同 PC）。
2. 选择输出级别，手机 FSG 最高 L14。
3. （可选）右上角 ⚙ 设置：图源密钥（天地图 / Mapbox / 高德）、影像处理（亮度/对比度/饱和度/锐度/红绿蓝/水面统一）、建筑体块（Overture/OSM）、保存原图 PNG、地景名称、缓存上限。
4. （可选）底栏输入城市名点“搜索”，选择服务（Photon / 高德 / uapis）。高德按真实边界多边形选中网格，其余按中心 ±1.2° 矩形选中网格。
5. 点“开始生成”；完成后点“分享 TME”。
6. 把 `dlc_scenery_*.tme` 放到：

```text
/storage/emulated/0/Android/data/com.aerofly.aeroflyfsg1/files/
```

7. 重启 FSG。生成文件同时保留在：

```text
/storage/emulated/0/Android/data/com.aeroscenery.mobile/files/AeroScenery/
```

## B0TTLE-0.17 变更

- 版本号更新为 `B0TTLE-0.17`（Android versionCode 17，versionName `B0TTLE-0.17`，与 PC 版 `B0TTLE-2.41` 同步发布）。
- 建筑体块在线下载源改为 **Overture Maps 全球建筑瓦片（PMTiles，免密钥，HTTP Range 按需下载）**，不可用时自动回退到 Overpass 镜像；详见下方“建筑体块”说明。

## 0.16 移植自 PC 版的功能

从桌面版（mobile 文件夹外的 PC 端）移植了以下功能，**PC 端文件一律未改动**：

- **全部图源**：必应卫星 / 必应混合 / 谷歌 / Esri / 天地图·影像 / 高德卫星 / 腾讯卫星 / Esri Clarity / Sentinel-2 / Mapbox / Yandex，含密钥设置（天地图、Mapbox 需在 ⚙ 里填写后才有真实影像，会显示 ⚠ 提示）。
- **城市搜索自动选格**：Photon / 高德 / uapis 三种搜索服务，循环切换；高德按真实边界多边形选中相交的网格格（同 PC `SelectCellsByPolygon`），Photon/uapis 按中心 ±1.2° 矩形选格；高德需 API Key。
- **网格点选**（与 PC 相同的选择模型）：点“框选”后单击切换一个网格格、拖拽选中矩形内所有格；显示“网格 L{0} · {1} 格 / N 个 AFS 瓦片 / m/px / 约 MB”估算。底栏“粗/细”调节微调网格 L9..L14。
- **影像细节（统一 ZL）**：自动（各级 Level + 3）或统一 Z10..Z17，点击循环切换；生成时按 FSG 上限 17 截断。
- **影像处理**：亮度 / 对比度 / 饱和度 / 锐度 / 红绿蓝通道 / 水面颜色统一（近似，非 OSM 掩膜），每张 2048×2048 影像在压图前应用。
- **建筑体块（Overture/OSM，实验）**：PC 版把建筑体块烧进高程网格（FS4 的 `maph_*.tth`）；FSG 手机端不加载高程，所以手机版改为把建筑体块**画进卫星影像本身**（高度成比例的阴影 + 平屋顶 + 深色描边，近似 2.5D，无模拟器光照）。设置里开关，数据来自本地 JSON（可选）或在线下载：手机端与 PC 共用 `Tth/OsmBuildings.cs`、`Tth/PmtilesArchive.cs`、`Tth/MvtBuildings.cs`，**优先 Overture Maps 全球建筑瓦片（Cloudflare/AWS CDN，免密钥，HTTP Range 按需下载）**，不可用时自动回退到 Overpass 镜像；下载的 `.mvt` 瓦片缓存在输出目录 `.buildings-cache/overture/` 下。失败不中断生成。可通过环境变量 `AEROSCENERY_BUILDINGS_SOURCE=overpass` 强制走 Overpass，或用 `AEROSCENERY_OVERTURE_PMTILES` 指定自建镜像。
- **保存未处理原图（PNG）**：每块原始拼接图单独存为 **24 位 RGB PNG**（位深 24、色型 truecolor RGB，不是位深 32 的 RGBA），保存到 `AeroScenery/originals/<名称>/`。
- **缓存管理**：清空缓存 + 缓存上限（MB，0 = 不限），生成结束后自动清理最旧瓦片。
- **地景名称**：默认 `MobileScenery`，可在设置中修改，影响输出目录与 TME 文件名。
- **断点续作**：`SkipExisting = true`，已下载瓦片在取消后保留，下次继续（PC“跳过已存在的瓦片”）。
- **图源无缝降级**：主图源失败自动切换 Esri ↔ 必应重试（另次尝试后仍失败才记为失败）。

### 与 PC 版的有意差异

- **地形高程未移植**：PC 版高程是“电脑版 · DEM”专用（输出 `maph_*.tth` 供 FS4 使用），FSG 手机端不会加载高程，移植只会浪费手机存储；建筑体块因此改为直接画进影像（见上）。
- **卡死看门狗改为 Android 安全版**：0.15 后 PC 的 `SceneryBuilder` 混入了 WPF `Dispatcher`/`MessageBox`/`MainViewModel` 自动重启代码，Android 无法编译，也无法弹 Windows 窗。mobile 目录内保留了独立的 `SceneryBuilder.cs` 副本（其余 Core/Ttc/Tth 仍直接链接 PC 文件），看门狗仅通过进度回调提示“超过 30 秒无进展，请取消后重新生成”，不做自动重启、不弹窗。

## 0.15 关键修复（保留）

- ETC2 TTC 头 `0x08` 固定为 **0**；写成实际层级会导致 FSG 里不显示。
- `0x24 = 0x00410101`、`0x28 = 0`，载荷 LZHAM。
- TME 为 Store、根目录与文件名同名、TTC 平铺在 `scenery/images/`，只打包本次选区。

旧版本生成的 TTC/TME 不会被自动覆盖；升级后请清除旧输出或换区域。

## 许可

App 代码与桌面端一致，MIT。第三方组件见仓库根目录 `THIRD-PARTY-NOTICES.md`。
