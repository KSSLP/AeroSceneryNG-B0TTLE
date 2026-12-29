using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AeroSceneryMobile;
using AeroSceneryNG.Ttc;
using AeroSceneryNG.Tth;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace AeroSceneryNG.Core
{
    public sealed class SceneryJob
    {
        public MapSource Source { get; set; }
        public double North { get; set; }
        public double South { get; set; }
        public double East { get; set; }
        public double West { get; set; }

        public List<int> Levels { get; set; } = new List<int>();
        public Dictionary<int, int> LevelZooms { get; set; } = new Dictionary<int, int>();

        public List<SelectionCell> SelectedCells { get; set; } = new List<SelectionCell>();
        public int SelectionLevel { get; set; } = 12;

        public bool SaveOriginalImages { get; set; }
        public string OriginalImagesDirectory { get; set; }

        public int ImageZoom { get; set; } = -1;

        public string OutputDirectory { get; set; }
        public SceneryTarget Target { get; set; } = SceneryTarget.Fs4;

        public bool InstallIntoScenery { get; set; }
        public string SceneryDirectory { get; set; }

        public string FsgDirectory { get; set; }

        public bool PackageTme { get; set; } = true;

        public bool GenerateElevation { get; set; }

        /// <summary>AFS elevation grid level used when <see cref="GenerateElevation"/> is on (10-13).</summary>
        public int ElevationLevel { get; set; } = 10;

        /// <summary>Burn approximate 2.5D OSM building blocks into the generated elevation (experimental).</summary>
        public bool GenerateBuildings { get; set; }

        /// <summary>Optional local buildings JSON or OSM PBF; when set no network building download happens.</summary>
        public string BuildingsFile { get; set; }

        public string SceneryName { get; set; } = "MyScenery";

        public bool SkipExisting { get; set; } = true;
        public int DownloadThreads { get; set; } = 128;
        public int WorkerThreads { get; set; }

        public TtcCodec Codec { get; set; } = TtcCodec.Zlib;

        public int PackerType { get; set; } = 0;
        public string PackerPath { get; set; }

        public ImageTuningOptions Tuning { get; set; } = new ImageTuningOptions();

        public bool AutoFixMissing { get; set; } = true;
        internal bool IsFixingMissing { get; set; } = false;
        public int AutoRestartAttempt { get; set; } = 0;

        public int ResolveZoom(int level)
        {
            // Never ask for more source tiles than MosaicComposer can fetch: a low level with a
            // high zoom (for example L9 at Z17) would otherwise abort the whole run with
            // "超出合理范围" instead of quietly using the finest zoom that fits.
            int cap = Math.Min(Target.MaxWrittenZoom(), MosaicComposer.MaxZoomForLevel(level));
            int z;
            if (LevelZooms != null && LevelZooms.TryGetValue(level, out z) && z > 0)
                return Math.Clamp(z, 0, cap);
            if (ImageZoom > 0)
                return Math.Clamp(ImageZoom, 0, cap);
            return Math.Clamp(MosaicComposer.AutoZoom(level), 0, cap);
        }
    }

    public sealed class SceneryProgress
    {
        public double Fraction { get; set; }
        public string Message { get; set; }
        public int Done { get; set; }
        public int Total { get; set; }
        public long BytesDownloaded { get; set; }
        public int Failed { get; set; }
        public string Stage { get; set; } = "";
        public string CurrentTile { get; set; } = "";
        public long DownloadedBytes { get; set; }
        public int DownloadedTiles { get; set; }
        public double ElapsedSeconds { get; set; }
        public int Workers { get; set; }
    }

    public sealed class ScenerySummary
    {
        public int Tiles;
        public int Failed;
        public long Bytes;
        public int ElevationTiles;
        public string ElevationDirectory;
        public string Fs4ImagesDirectory;
        public string FsgImagesDirectory;
        public string TmePath;
        public TimeSpan Elapsed;
        public List<string> Errors = new List<string>();
    }

    /// <summary>
    /// Android-safe copy of the desktop Core\SceneryBuilder pipeline.
    ///
    /// The desktop file now contains WPF-only deadlock handling (System.Windows.Dispatcher /
    /// MessageBox / MainViewModel auto-restart), which does not exist on Android. To keep the
    /// desktop files untouched while letting the phone share the same core pipeline, this copy
    /// lives inside the mobile project and replaces only that one Windows-specific piece with an
    /// Android-safe watchdog that reports the stall through progress callbacks.
    ///
    /// Differences from the desktop copy (by design, mirrored in the mobile UI):
    ///   * ImageTuning.Apply is applied to each mosaic before encoding (the desktop pipeline no
    ///     longer calls it, but the mobile port exposes the 影像处理 feature and applies it).
    ///   * SaveOriginalPng runs before tuning so the saved PNG is the unprocessed original, and
    ///     it writes 24-bit RGB PNGs (Rgb24), not 32-bit RGBA.
    /// </summary>
    public sealed class SceneryBuilder
    {
        public const int DefaultDownloadThreads = 16;
        private readonly ImageryCache cache;
        private readonly ResourceUsageControl usage;

        public SceneryBuilder(ImageryCache cache, ResourceUsageControl usage = null)
        {
            this.cache = cache ?? throw new ArgumentNullException("cache");
            this.usage = usage;
        }

        public static int RecommendedWorkers(int requested)
        {
            if (requested > 0) return Math.Clamp(requested, 1, 16);
            int cpu = Environment.ProcessorCount;
            return Math.Clamp(cpu / 2, 2, 6);
        }

        public async Task<ScenerySummary> RunAsync(SceneryJob job, IProgress<SceneryProgress> progress, CancellationToken ct)
        {
            if (job == null) throw new ArgumentNullException("job");
            if (job.Source == null) throw new ArgumentException(Loc.T("请选择一个图源。"), "job");
            if (job.Levels == null || job.Levels.Count == 0) throw new ArgumentException(Loc.T("请至少选择一个 AFS 层级。"), "job");
            if (string.IsNullOrWhiteSpace(job.OutputDirectory)) throw new ArgumentException(Loc.T("请选择输出目录。"), "job");

            Stopwatch watch = Stopwatch.StartNew();
            string name = AppSettings.SanitiseName(job.SceneryName);
            string output = Path.GetFullPath(job.OutputDirectory);

            string fs4Images = job.Target.WantsFs4() ? Path.Combine(output, "fs4", "scenery", "images") : null;

            string fsgRoot = job.Target.WantsFsg() ? Path.Combine(output, "fsg", "dlc_scenery_" + name) : null;
            string fsgImages = fsgRoot != null ? Path.Combine(fsgRoot, "scenery", "images") : null;

            List<TilePlan> plans = Plan(job, fs4Images, fsgImages);
            if (plans.Count == 0) throw new InvalidOperationException(Loc.T("选择范围内没有可生成的区块。"));
            if (fsgImages != null) PruneStaleFsgImages(fsgImages);

            ResourceUsageControl control = usage ?? new ResourceUsageControl(job.DownloadThreads, job.WorkerThreads);
            cache.AttachResourceUsage(control);
            int done = 0;
            int failed = 0;
            long written = 0;
            long downloadBase = cache.DownloadedBytes;
            int downloadTileBase = cache.DownloadedTiles;
            var errors = new ConcurrentQueue<string>();
            var missingPlans = new ConcurrentQueue<TilePlan>();
            var reportLock = new object();
            DateTime lastReport = DateTime.MinValue;

            Action<int, string, string, string, bool> report = (doneNow, message, stage, tile, force) =>
            {
                if (progress == null) return;
                DateTime now = DateTime.UtcNow;
                lock (reportLock)
                {
                    if (!force && (now - lastReport).TotalMilliseconds < 120) return;
                    lastReport = now;
                }
                // 所有进度上报统一用 plans.Count 作分子：doneNow 由调用方传当前阶段的真实完成数，
                // 阶段切换/阶段结束等尚未完成的节点一律传 0，这样进度条只会单调上升、不会跳变。
                Report(progress, plans.Count == 0 ? 0 : (double)Math.Max(0, Math.Min(doneNow, plans.Count)) / plans.Count, plans.Count,
                    Interlocked.Read(ref written), failed, message, stage, tile,
                    cache.DownloadedBytes - downloadBase, cache.DownloadedTiles - downloadTileBase,
                    watch.Elapsed.TotalSeconds, control.ConvertWorkers);
            };

            Action<string> noteError = message =>
            {
                if (errors.Count > 200) return;
                errors.Enqueue(message);
                Interlocked.Increment(ref failed);
            };

            report(0, Loc.F("准备中：共 {0} 个区块 · 真流水线并行模式已开启", plans.Count), "准备", "", true);

            // FSG 手机端不加载高程 .tth，所以建筑体块改为直接画进影像（MosaicBuildingPainter）。
            // 与 PC 一样：先从本地文件或在线源（Overture Maps 优先，Overpass 兜底）抓取一次，失败不中断生成。
            List<BuildingFootprint> mosaicBuildings = null;
            if (job.GenerateBuildings)
            {
                report(0, Loc.T("读取建筑轮廓…"), "建筑", "", true);
                try
                {
                    string loadError = "";
                    if (!string.IsNullOrWhiteSpace(job.BuildingsFile))
                    {
                        mosaicBuildings = OsmBuildings.LoadFile(job.BuildingsFile);
                        loadError = OsmBuildings.LastError;
                    }
                    else
                    {
                        string cacheDir = Path.Combine(output, ".buildings-cache");
                        mosaicBuildings = await OsmBuildings.LoadAsync(job.North, job.South, job.East, job.West, cacheDir, ct)
                            .ConfigureAwait(false);
                        loadError = OsmBuildings.LastError;
                    }
                    if (mosaicBuildings.Count == 0 && !string.IsNullOrEmpty(loadError))
                        noteError(Loc.F("建筑轮廓读取失败：{0}", loadError));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    noteError(Loc.F("建筑轮廓读取失败：{0}", ex.Message));
                    mosaicBuildings = new List<BuildingFootprint>();
                }
            }

            // 队列上限由资源档位实时控制，防止下载太快把内存撑爆。
            var channel = Channel.CreateUnbounded<(TilePlan Plan, byte[] Mosaic, bool NeedFs4, bool NeedFsg)>();

            int processDone = 0;

            // 用于检测卡死的计时器变量（Android 版：只汇报，不弹窗、不自动重启）。
            long lastSuccessTime = Environment.TickCount64;
            int isDeadlockPrompted = 0;
            // 看门狗只在"下载+压图"阶段运行：进入补漏/高程/安装/打包后置为 false，避免误报。
            bool watchdogActive = false;

            // 卡死监控后台任务：30 秒内没有任何压图/下载/打包进展才提示，且只在"下载+压图"阶段启用。
            // 之所以出现误报：原实现只看压图计数，打包 TME / 复制目录等阶段长时间不更新计数器，
            // 于是插件已打包完，进度却只有 34% 还弹了"请取消任务后重新生成"。
            var watchdogTask = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(2000, ct); // 每 2 秒检查一次

                        if (watchdogActive && Environment.TickCount64 - Interlocked.Read(ref lastSuccessTime) > 30000)
                        {
                            if (Interlocked.CompareExchange(ref isDeadlockPrompted, 1, 0) == 0)
                            {
                                report(0, "检测到任务超过 30 秒无进展。请取消任务后重新生成（可断点续做）。",
                                    "转换", "", true);
                                return; // 看门狗退出
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch
                    {
                    }
                }
            }, ct);

            // 【消费者】压图线程组：任务数固定为 CPU 上限，实际并行度由资源档位实时控制。
            int maxConvertWorkers = Math.Max(1, control.MaxCpuWorkers);
            var convertTasks = Enumerable.Range(0, maxConvertWorkers).Select(workerId => Task.Run(async () =>
            {
                while (true)
                {
                    if (!await channel.Reader.WaitToReadAsync(ct).ConfigureAwait(false)) break;
                    if (!channel.Reader.TryRead(out var item)) continue;
                    bool cpu = false;
                    try
                    {
                        await cache.WaitForCpuAsync(ct).ConfigureAwait(false);
                        cpu = true;

                        try
                        {
                            // 先保存未处理原图（PNG，24 位 RGB），再做颜色校正/建筑，最后压图。
                            if (job.SaveOriginalImages)
                            {
                                SaveOriginalPng(item.Mosaic, job, item.Plan, ct);
                            }

                            if (mosaicBuildings != null && mosaicBuildings.Count > 0 && job.GenerateBuildings)
                            {
                                MosaicBuildingPainter.Apply(item.Mosaic, item.Plan.Tile, mosaicBuildings);
                            }

                            ImageTuning.Apply(item.Mosaic, MosaicComposer.TileSize, MosaicComposer.TileSize, job.Tuning);

                            if (item.NeedFs4)
                            {
                                Directory.CreateDirectory(Path.GetDirectoryName(item.Plan.Fs4Path));
                                TtcWriter.WriteDxt1(item.Plan.Fs4Path, item.Mosaic, MosaicComposer.TileSize, MosaicComposer.TileSize,
                                    item.Plan.Tile.Level, true, TtcCodec.Zlib);
                                Interlocked.Add(ref written, new FileInfo(item.Plan.Fs4Path).Length);
                            }

                            if (item.NeedFsg)
                            {
                                Directory.CreateDirectory(Path.GetDirectoryName(item.Plan.FsgPath));
                                TtcWriter.WriteEtc2(item.Plan.FsgPath, item.Mosaic, MosaicComposer.TileSize, MosaicComposer.TileSize,
                                    item.Plan.Tile.Level, true, TtcCodec.Lzham);
                                Interlocked.Add(ref written, new FileInfo(item.Plan.FsgPath).Length);
                            }

                            var local = item;
                            local.Mosaic = null;

                            int d = Interlocked.Increment(ref processDone);
                            report(Math.Min(done + d, plans.Count), Loc.F("[压图完成] {0}", item.Plan.Tile.FileName), "转换", item.Plan.Tile.FileName, false);

                            Interlocked.Exchange(ref lastSuccessTime, Environment.TickCount64);
                            Interlocked.Exchange(ref isDeadlockPrompted, 0);
                        }
                        catch (Exception ex)
                        {
                            noteError(Loc.F("压图崩溃 {0}：{1}", item.Plan.Tile.FileName, ex.Message));
                            int d = Interlocked.Increment(ref processDone);
                            report(Math.Min(done + d, plans.Count), Loc.F("[压图崩溃] {0}", item.Plan.Tile.FileName), "转换", item.Plan.Tile.FileName, false);
                            Interlocked.Exchange(ref lastSuccessTime, Environment.TickCount64);
                        }
                    }
                    finally
                    {
                        if (cpu) cache.ReleaseCpu();
                        control.ReleaseBuffer();
                    }
                }
            })).ToArray();

            // 下载+压图阶段开始，看门狗投入工作。
            watchdogActive = true;

            // 【生产者】下载线程组
            var downloadOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, job.DownloadThreads),
                CancellationToken = ct
            };

            try
            {
                await Parallel.ForEachAsync(plans, downloadOptions, async (plan, token) =>
                {
                    await control.WaitForPlanAsync(token).ConfigureAwait(false);
                    try
                    {
                        token.ThrowIfCancellationRequested();

                        bool needFs4 = plan.Fs4Path != null && !(job.SkipExisting && IsComplete(plan.Fs4Path));
                        bool needFsg = plan.FsgPath != null && !(job.SkipExisting && IsComplete(plan.FsgPath));

                        if (!needFs4 && !needFsg)
                        {
                            int d = Interlocked.Increment(ref done);
                            report(d, Loc.F("跳过已完成 {0}", plan.Tile.FileName), "下载并转换", plan.Tile.FileName, false);
                            if (job.IsFixingMissing) missingPlans.Enqueue(plan);
                            return;
                        }

                        report(Volatile.Read(ref done), Loc.F("下载 {0}", plan.Tile.FileName), "下载并转换", plan.Tile.FileName, true);

                        byte[] mosaic = null;
                        MapSource currentSource = job.Source;
                        int maxAttempts = 2;

                        for (int attempt = 1; attempt <= maxAttempts; attempt++)
                        {
                            try
                            {
                                mosaic = await MosaicComposer.ComposeAsync(cache, currentSource, plan.Tile, plan.Zoom, token)
                                    .ConfigureAwait(false);
                                break;
                            }
                            catch (Exception) when (attempt < maxAttempts && !token.IsCancellationRequested)
                            {
                                string oldId = currentSource.Id;
                                if (oldId.StartsWith("esri"))
                                    currentSource = MapSources.Get("bing");
                                else
                                    currentSource = MapSources.Get("esri");

                                report(Volatile.Read(ref done), Loc.F("图源 {0} 失败，无缝切换至 {1} 重试...", oldId, currentSource.Id),
                                    "下载并转换", plan.Tile.FileName, true);
                                await Task.Delay(500, token);
                            }
                        }

                        if (mosaic == null)
                        {
                            noteError(Loc.F("失败 {0}：所有图源均下载失败", plan.Tile.FileName));
                            int d = Interlocked.Increment(ref done);
                            report(d, Loc.F("失败 {0}：所有图源均下载失败", plan.Tile.FileName), "下载并转换", plan.Tile.FileName, false);
                            if (job.AutoFixMissing && !token.IsCancellationRequested) missingPlans.Enqueue(plan);
                            return;
                        }

                        await control.WaitForBufferAsync(token).ConfigureAwait(false);
                        bool queued = false;
                        try
                        {
                            await channel.Writer.WriteAsync((plan, mosaic, needFs4, needFsg), token).ConfigureAwait(false);
                            queued = true;
                        }
                        finally
                        {
                            if (!queued) control.ReleaseBuffer();
                        }
                        int d2 = Interlocked.Increment(ref done);
                        report(d2, Loc.F("[已下完，成功入队] {0}", plan.Tile.FileName), "下载并转换", plan.Tile.FileName, false);
                    }
                    finally
                    {
                        control.ReleasePlan();
                    }
                }).ConfigureAwait(false);
            }
            finally
            {
                channel.Writer.Complete();
            }

            await Task.WhenAll(convertTasks);

            // 下载与压图已结束，后续是补漏/高程/安装/打包阶段，看门狗不再判定为卡死。
            watchdogActive = false;
            Interlocked.Exchange(ref lastSuccessTime, Environment.TickCount64);

            if (job.AutoFixMissing && !job.IsFixingMissing && missingPlans.Count > 0)
            {
                report(0, Loc.F("发现 {0} 个缺失/失败瓦片，开始自动补漏...", missingPlans.Count), "补漏", "", true);

                var missingCells = missingPlans.Select(p => TileSelection.CellAt(
                    (p.Tile.North + p.Tile.South) / 2,
                    (p.Tile.East + p.Tile.West) / 2,
                    p.Tile.Level)).ToList();

                var retryJob = new SceneryJob
                {
                    Source = job.Source,
                    North = job.North,
                    South = job.South,
                    East = job.East,
                    West = job.West,
                    Levels = job.Levels,
                    LevelZooms = job.LevelZooms,
                    SelectedCells = missingCells,
                    SelectionLevel = job.SelectionLevel,
                    ImageZoom = job.ImageZoom,
                    OutputDirectory = job.OutputDirectory,
                    SaveOriginalImages = job.SaveOriginalImages,
                    OriginalImagesDirectory = job.OriginalImagesDirectory,
                    Target = job.Target,
                    InstallIntoScenery = false,
                    SceneryDirectory = job.SceneryDirectory,
                    FsgDirectory = job.FsgDirectory,
                    PackageTme = false,
                    GenerateElevation = false,
                    SceneryName = job.SceneryName,
                    SkipExisting = false,
                    DownloadThreads = job.DownloadThreads,
                    Codec = job.Codec,
                    Tuning = job.Tuning,
                    PackerType = job.PackerType,
                    PackerPath = job.PackerPath,
                    IsFixingMissing = true,
                    AutoFixMissing = true
                };

                if (retryJob.SelectedCells.Count > 0)
                {
                    var subSummary = await RunAsync(retryJob, progress, ct);
                    failed = subSummary.Failed;
                    Interlocked.Add(ref written, subSummary.Bytes);
                }
            }

            int elevationTiles = 0;
            string elevationDirectory = null;
            if (job.GenerateElevation)
            {
                int elevationLevel = Math.Clamp(job.ElevationLevel, 10, 13);
                List<Afs2Tile> tiles = Afs2Grid.TilesForBounds(job.North, job.South, job.East, job.West, elevationLevel);
                if (tiles.Count > 0)
                {
                    elevationDirectory = job.Target.WantsFs4() ? Path.Combine(output, "fs4", "scenery", "elevation") : Path.Combine(output, "elevation");
                    Directory.CreateDirectory(elevationDirectory);
                    string elevationCache = Path.Combine(output, ".elevation-cache");

                    // Building footprints come from a local JSON / OSM PBF when one is configured,
                    // otherwise from Overture Maps' global building tiles (Overpass mirrors as a
                    // fallback). A failed download only leaves the terrain untouched; it must
                    // not abort scenery generation.
                    List<BuildingFootprint> buildings = null;
                    if (job.GenerateBuildings)
                    {
                        report(0, Loc.T("读取建筑轮廓…"), "高程", "", true);
                        try
                        {
                            string loadError = "";
                            if (!string.IsNullOrWhiteSpace(job.BuildingsFile))
                            {
                                string ext = Path.GetExtension(job.BuildingsFile);
                                if (string.Equals(ext, ".pbf", StringComparison.OrdinalIgnoreCase))
                                {
                                    buildings = OsmPbf.Load(job.BuildingsFile, job.North, job.South,
                                        job.East, job.West, out loadError);
                                }
                                else
                                {
                                    buildings = OsmBuildings.LoadFile(job.BuildingsFile);
                                    loadError = OsmBuildings.LastError;
                                }
                            }
                            else
                            {
                                buildings = await OsmBuildings.LoadAsync(job.North, job.South, job.East,
                                    job.West, elevationCache, ct).ConfigureAwait(false);
                                loadError = OsmBuildings.LastError;
                            }
                            if (buildings.Count == 0 && !string.IsNullOrEmpty(loadError))
                                noteError(Loc.F("建筑轮廓读取失败：{0}", loadError));
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch (Exception ex)
                        {
                            noteError(Loc.F("建筑轮廓读取失败：{0}", ex.Message));
                            buildings = new List<BuildingFootprint>();
                        }
                    }

                    int elevationDone = 0;
                    report(0, Loc.F("生成地形高程 L{0}：0 / {1}…", elevationLevel, tiles.Count), "高程", "", true);

                    await Parallel.ForEachAsync(tiles, new ParallelOptions
                    {
                        MaxDegreeOfParallelism = elevationLevel > 10 ? 4 : 2,
                        CancellationToken = ct
                    }, async (tile, token) =>
                    {
                        string fileName = Afs2Grid.TileName(elevationLevel, tile.GridX, tile.GridY).Replace("map_", "maph_") + ".tth";
                        string path = Path.Combine(elevationDirectory, fileName);
                        await cache.WaitForCpuAsync(token).ConfigureAwait(false);
                        try
                        {
                            if (!(job.SkipExisting && IsComplete(path)))
                            {
                                ushort[] samples = await TerrariumDem.BuildTileAsync(elevationLevel, tile.GridX, tile.GridY, elevationCache, token).ConfigureAwait(false);
                                if (buildings != null && buildings.Count > 0)
                                {
                                    // At L10 (~30 m per sample) real building heights turn into needles;
                                    // damp them for the default level and keep full height only for the
                                    // experimental higher-resolution levels.
                                    BuildingRasterizer.Apply(samples, elevationLevel, tile.GridX, tile.GridY,
                                        buildings, elevationLevel <= 10 ? 0.35 : 1.0);
                                }
                                TthWriter.Write(path, elevationLevel, samples, TthWriter.GridSize, TthWriter.GridSize);
                            }
                            int d = Interlocked.Increment(ref elevationDone);
                            report(0, Loc.F("高程 {0} / {1}：{2}", d, tiles.Count, fileName), "高程", fileName, true);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                        catch (Exception ex)
                        {
                            noteError(Loc.F("高程 {0}：{1}", fileName, ex.Message));
                            Interlocked.Increment(ref elevationDone);
                        }
                        finally
                        {
                            cache.ReleaseCpu();
                        }
                    }).ConfigureAwait(false);

                    elevationTiles = tiles.Count;
                    try { Directory.Delete(elevationCache, true); } catch { }

                    if (job.InstallIntoScenery && job.Target.WantsFs4() && !string.IsNullOrWhiteSpace(job.SceneryDirectory))
                    {
                        string sceneryRoot = Path.GetDirectoryName(job.SceneryDirectory);
                        if (!string.IsNullOrWhiteSpace(sceneryRoot))
                        {
                            report(0, Loc.T("安装高程到 Aerofly FS 4…"), "安装", "", true);
                            CopyTree(elevationDirectory, Path.Combine(sceneryRoot, "elevation"));
                        }
                    }
                }
            }

            ScenerySummary summary = new ScenerySummary
            {
                Tiles = plans.Count,
                Failed = failed,
                Bytes = Interlocked.Read(ref written),
                ElevationTiles = elevationTiles,
                ElevationDirectory = elevationDirectory,
                Fs4ImagesDirectory = fs4Images,
                FsgImagesDirectory = fsgImages
            };

            if (fs4Images != null && Directory.Exists(fs4Images))
            {
                WriteManifest(Path.Combine(output, "fs4", "scenery", "aeroscenery.json"), job, plans, "fs4");
                if (job.InstallIntoScenery && !string.IsNullOrWhiteSpace(job.SceneryDirectory))
                {
                    report(0, Loc.T("安装到 Aerofly FS 4…"), "安装", "", true);
                    Directory.CreateDirectory(job.SceneryDirectory);
                    CopyTree(fs4Images, job.SceneryDirectory);
                }
            }

            if (fsgImages != null && Directory.Exists(fsgImages))
            {
                WriteManifest(Path.Combine(output, "fsg", "aeroscenery.json"), job, plans, "fsg");

                if (job.PackageTme)
                {
                    report(0, Loc.T("打包 FSG TME…"), "打包", "", true);
                    string tme = Path.Combine(output, "dlc_scenery_" + name + ".tme");
                    try
                    {
                        // FSG only loads a Store (uncompressed) ZIP whose root folder equals the
                        // TME file name and whose scenery/images/ directory entries are explicit.
                        // Only this run's planned tiles are packaged, so leftover files from old
                        // names or regions never end up inside the new TME.
                        TmePackager.PackImages(fsgRoot, tme,
                            plans.Where(p => !string.IsNullOrWhiteSpace(p.FsgPath)).Select(p => p.FsgPath));
                        summary.TmePath = tme;
                    }
                    catch (Exception ex)
                    {
                        errors.Enqueue("打包失败：" + ex.Message);
                    }
                }

                if (!string.IsNullOrWhiteSpace(job.FsgDirectory))
                {
                    try
                    {
                        Directory.CreateDirectory(job.FsgDirectory);
                        CopyTree(fsgRoot, Path.Combine(job.FsgDirectory, "dlc_scenery_" + name));
                        if (!string.IsNullOrWhiteSpace(summary.TmePath) && File.Exists(summary.TmePath))
                        {
                            File.Copy(summary.TmePath,
                                Path.Combine(job.FsgDirectory, Path.GetFileName(summary.TmePath)), true);
                        }
                    }
                    catch (Exception ex)
                    {
                        errors.Enqueue(Loc.F("复制到 FSG 目录失败：{0}", ex.Message));
                    }
                }
            }

            summary.Elapsed = watch.Elapsed;
            summary.Errors = errors.ToList();
            report(plans.Count, Loc.F("完成：{0} 个区块，{1:F1} MB，用时 {2:F0} 秒{3}",
                plans.Count, summary.Bytes / 1048576.0, summary.Elapsed.TotalSeconds,
                failed > 0 ? Loc.F("，{0} 个失败", failed) : ""),
                "完成", "", true);
            return summary;
        }

        private static List<TilePlan> Plan(SceneryJob job, string fs4Images, string fsgImages)
        {
            var plans = new List<TilePlan>();
            int maxLevel = job.Target.MaxWrittenLevel();
            var levels = job.Levels.Distinct().Where(l => l >= 8 && l <= maxLevel).OrderBy(l => l).ToList();

            List<Afs2Tile> selected = job.SelectedCells != null && job.SelectedCells.Count > 0
                ? TileSelection.Expand(job.SelectedCells, levels)
                : null;

            foreach (int level in levels)
            {
                int zoom = job.ResolveZoom(level);
                IEnumerable<Afs2Tile> levelTiles = selected != null
                    ? selected.Where(t => t.Level == level)
                    : Afs2Grid.TilesForBounds(job.North, job.South, job.East, job.West, level);

                foreach (Afs2Tile tile in levelTiles)
                {
                    double centerLat = (tile.North + tile.South) * 0.5;
                    double centerLon = (tile.East + tile.West) * 0.5;
                    int gx9 = Afs2Grid.TileX(centerLon, 9);
                    int gy9 = Afs2Grid.TileY(centerLat, 9);
                    string square = Afs2Grid.TileName(9, gx9, gy9);
                    string file = tile.FileName;

                    plans.Add(new TilePlan
                    {
                        Tile = tile,
                        Zoom = zoom,
                        Fs4Path = fs4Images == null ? null : Path.Combine(fs4Images, square, file),
                        // FSG wants every TTC flat under dlc_scenery_<name>/scenery/images/.
                        // The level-9 <square> subfolder is an FS4-only convention; phones
                        // can silently fail to load a TME that nests the tiles one level deeper.
                        FsgPath = fsgImages == null ? null : Path.Combine(fsgImages, file)
                    });
                }
            }
            return plans;
        }

        private static bool IsComplete(string path)
        {
            try
            {
                return File.Exists(path) && new FileInfo(path).Length > 512;
            }
            catch (IOException) { return false; }
        }

        /// <summary>
        /// FSG tiles are rewritten flat under dlc_scenery_&lt;name&gt;/scenery/images/. Older forks
        /// nested them in a map_09_* folder, which the phone does not load (and which the TME
        /// packager would otherwise pick up as a second copy). Only that one package folder is
        /// touched; other scenery names and the FS4 tree are left alone.
        /// </summary>
        private static void PruneStaleFsgImages(string fsgImages)
        {
            try
            {
                if (!Directory.Exists(fsgImages)) return;
                foreach (string dir in Directory.EnumerateDirectories(fsgImages))
                    Directory.Delete(dir, true);
                foreach (string file in Directory.EnumerateFiles(fsgImages))
                    File.Delete(file);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static void Report(IProgress<SceneryProgress> progress, double fraction, int total,
            long bytes, int failed, string message, string stage, string currentTile,
            long downloadedBytes, int downloadedTiles, double elapsedSeconds, int workers)
        {
            if (progress == null) return;
            progress.Report(new SceneryProgress
            {
                Fraction = Math.Clamp(fraction, 0, 1),
                Done = (int)Math.Round(Math.Clamp(fraction, 0, 1) * total),
                Total = total,
                BytesDownloaded = bytes,
                Failed = failed,
                Message = message,
                Stage = stage,
                CurrentTile = currentTile,
                DownloadedBytes = downloadedBytes,
                DownloadedTiles = downloadedTiles,
                ElapsedSeconds = elapsedSeconds,
                Workers = workers
            });
        }

        /// <summary>
        /// Saves the raw 2048x2048 mosaic as a PNG file. The desktop version writes 24-bit RGB
        /// (Rgb24); this mobile copy keeps that convention so the "原图" archive has no alpha
        /// channel (位深 24 的 RGB，而不是位深 32 的 RGBA).
        /// </summary>
        private static void SaveOriginalPng(byte[] rgba, SceneryJob job, TilePlan plan, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            string name = AppSettings.SanitiseName(job.SceneryName);
            string directory = Path.Combine(Path.GetFullPath(job.OriginalImagesDirectory ?? job.OutputDirectory), name);
            string path = Path.Combine(directory, Path.GetFileNameWithoutExtension(plan.Tile.FileName) + ".png");

            if (job.SkipExisting && IsComplete(path)) return;

            Directory.CreateDirectory(directory);

            using (Image<Rgba32> image = Image.LoadPixelData<Rgba32>(rgba, MosaicComposer.TileSize, MosaicComposer.TileSize))
            {
                using (Image<Rgb24> rgbImage = image.CloneAs<Rgb24>())
                {
                    rgbImage.SaveAsPng(path);
                }
            }
        }

        private static void CopyTree(string source, string destination)
        {
            if (!Directory.Exists(source)) return;
            Directory.CreateDirectory(destination);
            foreach (string dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            {
                string rel = dir.Substring(source.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                Directory.CreateDirectory(Path.Combine(destination, rel));
            }
            foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                string rel = file.Substring(source.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string target = Path.Combine(destination, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.Copy(file, target, true);
            }
        }

        private static void WriteManifest(string path, SceneryJob job, List<TilePlan> plans, string kind)
        {
            try
            {
                var manifest = new
                {
                    generator = "AeroScenery NG",
                    version = "2.0",
                    kind,
                    target = job.Target.ToString(),
                    scenery = job.SceneryName,
                    source = job.Source != null ? job.Source.Id : "",
                    bounds = new { north = job.North, south = job.South, east = job.East, west = job.West },
                    levels = plans.GroupBy(p => p.Tile.Level).Select(g => new
                    {
                        level = g.Key,
                        zoom = g.First().Zoom,
                        tiles = g.Count()
                    }).ToList(),
                    tiles = plans.Count,
                    generatedUtc = DateTime.UtcNow.ToString("o")
                };
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
        }

        private sealed class TilePlan
        {
            public Afs2Tile Tile;
            public int Zoom;
            public string Fs4Path;
            public string FsgPath;
        }
    }
}
