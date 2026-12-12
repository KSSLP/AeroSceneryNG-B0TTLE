# AeroScenery NG 效率与格式报告（v2.33）

## 一、转换速度

测试机 16 核；每块纹理 2048×2048、12 级 mip、zlib 载荷。

| 编码 | 1 线程 | 8 线程 | 16 线程 | 输出体积 |
| --- | --- | --- | --- | --- |
| DXT1（FS4） | 581 ms | 116 ms | 81 ms | 约 1.7 MB |
| ETC2（FSG） | 7909 ms | 1613 ms | 1284 ms | 约 1.0 MB |

原版官方 geoconvert 约 10.5 秒/块，且必须前台等待。当前 DXT1 快 90–130 倍，ETC2 快 6.5–8 倍。ETC2 仍是主要瓶颈，v2.31 已把块搜索从 8 表×4 候选×2 轮降到 4 表×2 候选×1 轮，画质仍可用。

## 二、下载速度

v2.33 默认 128 下载线程，设置上限 256；HttpClient 使用 SocketsHttpHandler、HTTP/2 多连接、每服务器 256 连接；相同源瓦片请求会合并，失败重试前释放下载槽。

实测（同一网络、高德 Z12、16 个 L9 区块）：

| 版本/配置 | 用时 | 输出 | 吞吐 |
| --- | ---: | ---: | ---: |
| v2.31（64 线程，Bing/Esri 路径） | 10.5 s | 11.6 MB | 1.1 MB/s |
| v2.33（128 线程，zlib，预取+合并） | 5.5–6.6 s | 33.2 MB | 5.0–6.0 MB/s |

裸下载基准 `--dl-bench 450`：12.97 MB / 1.09 s，约 **11.9 MB/s**。因此网络不是唯一瓶颈，端到端主要耗在 2048² 拼接和编码。

结论：5 MB/s 目标在测试网络、高德源、16 个 L9 区块下达到；Bing 在部分网络不可达，默认图源已改为高德。实际速度取决于图源、地区、线路和 CPU。

## 三、TTC / 压缩

- TTC 头 256 字节：magic `0x303A`、version `0x100`、level、payload 长度、原始长度、宽高、mip 数、格式 ID（DXT1=10、DXT5=12、ETC2=21）。
- 载荷支持 zlib（默认，`tmcompress` 64 字节头 + zlib 流）、LZHAM（体积小约 10%）、原样存储。
- 官方商店里的 Basis 瓦片格式 ID 是 `0x12345671`，不是 DXT/ETC2；本工具不生成 Basis，只生成游戏可直接读取的 DXT1/ETC2。
- DXT1/ETC2 是固定码率块压缩，2048² + 12 级 mip 的原始体积固定为 2,796,216 字节；LZHAM/zlib 只能在此基础上再压 10%–40%，不能拿 Basis 的 8.6× 来要求 DXT/ETC2。

## 四、高程 TTH

- 1028×1028、16 位归一化样本，`米 = min + raw/65535 × (max-min)`。
- 1024² 主体 + 每边 2 像素裙边，第 0 行是南边。
- 数据偏移 320，LZHAM 压缩；北京 L10 与官方对比平均误差 0.57 m。

## 五、复现

```powershell
dotnet run --project Cli\AeroSceneryNG.Cli.csproj -c Release -- --bench
dotnet run --project Cli\AeroSceneryNG.Cli.csproj -c Release -- `
  --bbox 39.93,39.89,116.43,116.39 --levels 12,13,14 `
  --source esri --zoom 15 --target both --out demoout --name BeijingDemo `
  --cache tilecache --download-threads 64
```
