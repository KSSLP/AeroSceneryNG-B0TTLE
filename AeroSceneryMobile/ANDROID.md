# AeroScenery NG — Android 0.15

FSG（AeroFly FS Global）移动端地景生成器。输出 ETC2 TTC + `dlc_scenery_<name>.tme`。

## 环境

- .NET 10 SDK + Android workload（`dotnet workload install android`）
- Android SDK 36、JDK 17+（Java 26 需 `SKIP_JDK_VERSION_CHECK=1`）
- NDK 27.2（仅修改 native 编码器时需要）
- Windows 构建，arm64 手机（APK 同时含 x86_64，供模拟器）

## 构建

```powershell
dotnet build .\AeroSceneryMobile\AeroSceneryMobile.csproj -c Release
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

## Native ETC 编码器

`lib/arm64-v8a/libetcpak.so` 和 `lib/x86_64/libetcpak.so` 是预编译产物，日常构建不需要 NDK。

修改 `native/asng_etcpak.cpp` 或 etcpak 源码后，设置 `ANDROID_NDK` 并运行：

```bat
AeroSceneryMobile\build-native.cmd
```

etcpak 源码位于 `AeroSceneryMobile/etcpak-src/etcpak-master`，BSD-3-Clause。

## 使用

1. 安装 APK，打开后在地图上框选区域（点“框选”后拖出矩形）。
2. 选择输出级别，手机 FSG 最高 L14。
3. 点“开始生成”；完成后点“分享 TME”。
4. 把 `dlc_scenery_*.tme` 放到：

```text
/storage/emulated/0/Android/data/com.aerofly.aeroflyfsg1/files/
```

5. 重启 FSG。生成文件同时保留在：

```text
/storage/emulated/0/Android/data/com.aeroscenery.mobile/files/AeroScenery/
```

## 0.15 关键修复

- ETC2 TTC 头 `0x08` 固定为 **0**；写成实际层级会导致 FSG 里不显示。
- `0x24 = 0x00410101`、`0x28 = 0`，载荷 LZHAM。
- TME 为 Store、根目录与文件名同名、TTC 平铺在 `scenery/images/`，只打包本次选区。

旧版本生成的 TTC/TME 不会被自动覆盖；升级后请清除旧输出或换区域。

## 许可

App 代码与桌面端一致，MIT。第三方组件见仓库根目录 `THIRD-PARTY-NOTICES.md`。
