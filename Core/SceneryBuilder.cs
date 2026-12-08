using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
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

        public string SceneryName { get; set; } = "MyScenery";

        public bool SkipExisting { get; set; } = true;
        public int DownloadThreads { get; set; } = 16;
        public int WorkerThreads { get; set; }

        public TtcCodec Codec { get; set; } = TtcCodec.Zlib;

        // 🚨 打包工具选择：0=C#内置(不推荐), 1=WinRAR, 2=7-Zip, 3=Bandizip
        public int PackerType { get; set; } = 0; 
        
        // 🚨 自定义打包工具路径，如果留空则走默认路径
        public string PackerPath { get; set; } 

        public ImageTuningOptions Tuning { get; set; } = new ImageTuningOptions();

        public int ResolveZoom(int level)
        {
            int z;
            if (LevelZooms != null && LevelZooms.TryGetValue(level, out z) && z > 0)
                return Math.Clamp(z, 0, Target.MaxImageZoom());
            if (ImageZoom > 0)
                return Math.Clamp(ImageZoom, 0, Target.MaxImageZoom());
            return Math.Clamp(MosaicComposer.AutoZoom(level), 0, Target.MaxImageZoom());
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

    public sealed class SceneryBuilder
    {
        private readonly ImageryCache cache;

        public SceneryBuilder(ImageryCache cache)
        {
            this.cache = cache ?? throw new ArgumentNullException("cache");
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
            
            // 强制 DLC 标准结构：dlc_scenery_xxx
            string fsgRoot = job.Target.WantsFsg() ? Path.Combine(output, "fsg", "dlc_scenery_" + name) : null;
            string fsgImages = fsgRoot != null ? Path.Combine(fsgRoot, "scenery", "images") : null;

            List<TilePlan> plans = Plan(job, fs4Images, fsgImages);
            if (plans.Count == 0) throw new InvalidOperationException(Loc.T("选择范围内没有可生成的区块。"));

            int workers = RecommendedWorkers(job.WorkerThreads);
            int done = 0;
            int failed = 0;
            long written = 0;
            long downloadBase = cache.DownloadedBytes;
            int downloadTileBase = cache.DownloadedTiles;
            var errors = new ConcurrentQueue<string>();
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
                Report(progress, plans.Count == 0 ? 0 : (double)doneNow / plans.Count, plans.Count,
                    Interlocked.Read(ref written), failed, message, stage, tile,
                    cache.DownloadedBytes - downloadBase, cache.DownloadedTiles - downloadTileBase,
                    watch.Elapsed.TotalSeconds, workers);
            };

            Action<string> noteError = message =>
            {
                if (errors.Count > 200) return;
                errors.Enqueue(message);
                Interlocked.Increment(ref failed);
            };

            report(0, Loc.F("准备中：共 {0} 个区块 · {1} 个转换线程 · {2} 个下载线程…",
                plans.Count, workers, Math.Max(1, job.DownloadThreads)), "准备", "", true);

            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = workers,
                CancellationToken = ct
            };

            await Parallel.ForEachAsync(plans, options, async (plan, token) =>
            {
                token.ThrowIfCancellationRequested();

                bool needFs4 = plan.Fs4Path != null && !(job.SkipExisting && IsComplete(plan.Fs4Path));
                bool needFsg = plan.FsgPath != null && !(job.SkipExisting && IsComplete(plan.FsgPath));

                if (!needFs4 && !needFsg)
                {
                    int d = Interlocked.Increment(ref done);
                    report(d, Loc.F("跳过已完成 {0}", plan.Tile.FileName), "下载并转换", plan.Tile.FileName, false);
                    return;
                }

                report(Volatile.Read(ref done), Loc.F("下载 {0}", plan.Tile.FileName), "下载并转换", plan.Tile.FileName, true);

                try
                {
                    byte[] mosaic = await MosaicComposer.ComposeAsync(cache, job.Source, plan.Tile, plan.Zoom, token)
                        .ConfigureAwait(false);

                    // 1. 电脑端 (原生 DXT1)
                    if (needFs4)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(plan.Fs4Path));
                        TtcWriter.WriteDxt1(plan.Fs4Path, mosaic, MosaicComposer.TileSize, MosaicComposer.TileSize,
                            plan.Tile.Level, true, TtcCodec.Zlib);
                        Interlocked.Add(ref written, new FileInfo(plan.Fs4Path).Length);
                    }

                    // 2. 手机端 (强制 24 位 PNG 留给官方 tmc)
                    if (needFsg || job.SaveOriginalImages)
                    {
                        SaveOriginalPng(mosaic, job, plan, token);
                    }

                    int d = Interlocked.Increment(ref done);
                    report(d, plan.Tile.FileName + " · ZL" + plan.Zoom + (needFs4 ? " · DXT1" : "") + (needFsg ? " · PNG已存" : ""), "下载并转换", plan.Tile.FileName, false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    noteError(Loc.F("失败 {0}：{1}", plan.Tile.FileName, ex.Message));
                    int d = Interlocked.Increment(ref done);
                    report(d, Loc.F("失败 {0}：{1}", plan.Tile.FileName, ex.Message), "下载并转换", plan.Tile.FileName, false);
                }
            }).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();

            // 3. 调用官方 tmc (仅针对 FSG)
            if (job.Target.WantsFsg())
            {
                report(plans.Count, "正在生成 .tmc 配置并调用官方转换器...", "转换", "", true);
                
                string pngRoot = Path.Combine(Path.GetFullPath(job.OriginalImagesDirectory ?? output), name);
                if (!Directory.Exists(pngRoot))
                {
                    pngRoot = Path.Combine(output, "originals", name);
                }

                string tmcConfigPath = Path.Combine(output, "auto_convert.tmc");
                string templatePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "template.tmc"); 

                if (Directory.Exists(pngRoot) && File.Exists(templatePath))
                {
                    try
                    {
                        string templateContent = File.ReadAllText(templatePath);

                        string safePngRoot = pngRoot.Replace("\\", "/") + "/";
                        templateContent = templateContent.Replace("../12-geoconvert-raw/", safePngRoot);
                        
                        string relOutRoot = "./fsg/dlc_scenery_" + name + "/scenery/images/";
                        templateContent = templateContent.Replace("./images/", relOutRoot);
                        
                        templateContent = templateContent.Replace("<[uint32][recurse_level][1]>", "<[uint32][recurse_level][0]>");

                        File.WriteAllText(tmcConfigPath, templateContent, new System.Text.UTF8Encoding(false));

                        string batPath = Path.Combine(output, "run_tmc.bat");
                        string batContent = $@"@echo off
cd /d ""{output}""
start /wait """" ""{tmcConfigPath}""
";
                        File.WriteAllText(batPath, batContent);

                        var psi = new ProcessStartInfo
                        {
                            FileName = batPath,
                            UseShellExecute = true,
                            CreateNoWindow = true,
                            WindowStyle = ProcessWindowStyle.Hidden
                        };
                        using (var proc = Process.Start(psi))
                        {
                            if (proc != null) proc.WaitForExit();
                        }
                    }
                    catch (Exception ex)
                    {
                        errors.Enqueue("调用官方转换器失败：" + ex.Message);
                    }
                }
                else
                {
                    errors.Enqueue("找不到生成的 PNG 目录，或者同目录下缺少 template.tmc 模板文件！");
                }
            }

            // 高程处理 (保持原样)
            int elevationTiles = 0;
            string elevationDirectory = null;
            if (job.GenerateElevation)
            {
                List<Afs2Tile> tiles = Afs2Grid.TilesForBounds(job.North, job.South, job.East, job.West, 10);
                if (tiles.Count > 0)
                {
                    elevationDirectory = job.Target.WantsFs4() ? Path.Combine(output, "fs4", "scenery", "elevation") : Path.Combine(output, "elevation");
                    Directory.CreateDirectory(elevationDirectory);
                    string elevationCache = Path.Combine(output, ".elevation-cache");
                    int elevationDone = 0;
                    report(plans.Count, Loc.F("生成地形高程：0 / {0}…", tiles.Count), "高程", "", true);

                    await Parallel.ForEachAsync(tiles, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = ct }, async (tile, token) =>
                    {
                        string fileName = Afs2Grid.TileName(10, tile.GridX, tile.GridY).Replace("map_", "maph_") + ".tth";
                        string path = Path.Combine(elevationDirectory, fileName);
                        try
                        {
                            if (!(job.SkipExisting && IsComplete(path)))
                            {
                                ushort[] samples = await TerrariumDem.BuildTileAsync(10, tile.GridX, tile.GridY, elevationCache, token).ConfigureAwait(false);
                                TthWriter.Write(path, 10, samples, TthWriter.GridSize, TthWriter.GridSize);
                            }
                            int d = Interlocked.Increment(ref elevationDone);
                            report(plans.Count, Loc.F("高程 {0} / {1}：{2}", d, tiles.Count, fileName), "高程", fileName, true);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                        catch (Exception ex)
                        {
                            noteError(Loc.F("高程 {0}：{1}", fileName, ex.Message));
                            Interlocked.Increment(ref elevationDone);
                        }
                    }).ConfigureAwait(false);

                    elevationTiles = tiles.Count;
                    try { Directory.Delete(elevationCache, true); } catch { }

                    if (job.InstallIntoScenery && job.Target.WantsFs4() && !string.IsNullOrWhiteSpace(job.SceneryDirectory))
                    {
                        string sceneryRoot = Path.GetDirectoryName(job.SceneryDirectory);
                        if (!string.IsNullOrWhiteSpace(sceneryRoot))
                        {
                            report(plans.Count, Loc.T("安装高程到 Aerofly FS 4…"), "安装", "", true);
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

            // 4. FS4 处理
            if (fs4Images != null && Directory.Exists(fs4Images))
            {
                WriteManifest(Path.Combine(output, "fs4", "scenery", "aeroscenery.json"), job, plans, "fs4");
                if (job.InstallIntoScenery && !string.IsNullOrWhiteSpace(job.SceneryDirectory))
                {
                    report(plans.Count, Loc.T("安装到 Aerofly FS 4…"), "安装", "", true);
                    Directory.CreateDirectory(job.SceneryDirectory);
                    CopyTree(fs4Images, job.SceneryDirectory);
                }
            }

            // 5. FSG 打包与安装 (外部压缩软件)
            if (fsgImages != null && Directory.Exists(fsgImages))
            {
                WriteManifest(Path.Combine(output, "fsg", "aeroscenery.json"), job, plans, "fsg");

                if (job.PackageTme)
                {
                    report(plans.Count, Loc.T("打包 FSG TME…"), "打包", "", true);
                    string tme = Path.Combine(output, "dlc_scenery_" + name + ".tme");
                    string zipTarget = Path.Combine(output, "dlc_scenery_" + name + ".zip");
                    string sourceDir = Path.Combine(output, "fsg"); 

                    if (File.Exists(tme)) File.Delete(tme);
                    if (File.Exists(zipTarget)) File.Delete(zipTarget);

                    bool packedSuccessfully = false;

                    try
                    {
                        // 👇 调用外部软件打包 👇
                        if (job.PackerType == 1) // WinRAR
                        {
                            string rarPath = string.IsNullOrWhiteSpace(job.PackerPath) ? @"C:\Program Files\WinRAR\WinRAR.exe" : job.PackerPath;
                            if (File.Exists(rarPath))
                            {
                                string args = $"a -afzip -m0 -r -ep1 \"{zipTarget}\" \"{Path.Combine(sourceDir, "dlc_scenery_" + name)}\"";
                                RunProcess(rarPath, args);
                                packedSuccessfully = true;
                            }
                        }
                        else if (job.PackerType == 2) // 7-Zip
                        {
                            string sevenZipPath = string.IsNullOrWhiteSpace(job.PackerPath) ? @"C:\Program Files\7-Zip\7z.exe" : job.PackerPath;
                            if (File.Exists(sevenZipPath))
                            {
                                string args = $"a -tzip -mx=0 -r \"{zipTarget}\" \"{Path.Combine(sourceDir, "dlc_scenery_" + name)}\"";
                                RunProcess(sevenZipPath, args);
                                packedSuccessfully = true;
                            }
                        }
                        else if (job.PackerType == 3) // Bandizip
			{
   			 string bandiZipPath = string.IsNullOrWhiteSpace(job.PackerPath)
        ? @"C:\Program Files\Bandizip\bz.exe"
        : job.PackerPath;

    			string sourceRoot = Path.Combine(sourceDir, "dlc_scenery_" + name);

    			if (File.Exists(bandiZipPath))
    			{
      				  // 修正后的 Bandizip CLI：c + -r(启用递归) + -l:0(store) + -storeroot:yes
      				  string args = $"c -r -l:0 -storeroot:yes -fmt:zip \"{zipTarget}\" \"{sourceRoot}\"";
        				RunProcess(bandiZipPath, args);
        				packedSuccessfully = File.Exists(zipTarget);
    			}

    			// 不管 Bandizip 成没成，都用 C# 重打一遍带目录条目的版本（覆盖）
   			 // 这样 100% 对齐你手动 GUI 的结构
  			  if (File.Exists(zipTarget)) File.Delete(zipTarget);

    			using (var zipArchive = ZipFile.Open(zipTarget, ZipArchiveMode.Create))
  			 {
      			  // 1. 先写目录条目（带尾斜杠，空内容）
       			 zipArchive.CreateEntry("dlc_scenery_" + name + "/");
        		foreach (string dir in Directory.EnumerateDirectories(sourceRoot, "*", SearchOption.AllDirectories))
      			  {
         		   string relDir = dir.Substring(sourceRoot.Length)
            		    .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
           		 zipArchive.CreateEntry("dlc_scenery_" + name + "/" + relDir.Replace('\\', '/') + "/");
       			 }

      			  // 2. 再写文件条目
        		foreach (string file in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
        		{
        			    string relPath = file.Substring(sourceRoot.Length)
        	     	   .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        			    string entryName = "dlc_scenery_" + name + "/" + relPath.Replace('\\', '/');
         				   var entry = zipArchive.CreateEntry(entryName, CompressionLevel.NoCompression);
        			    using (var es = entry.Open())
          			  using (var fs = File.OpenRead(file))
          	   	   fs.CopyTo(es);
       			 }
   			 }
    packedSuccessfully = true;
}

                        // 保底 C# 原生打包
                        if (!packedSuccessfully)
                        {
                            using (var zipArchive = ZipFile.Open(tme, ZipArchiveMode.Create))
                            {
                                foreach (string file in Directory.EnumerateFiles(Path.Combine(sourceDir, "dlc_scenery_" + name), "*", SearchOption.AllDirectories))
                                {
                                    string relPath = file.Substring(Path.Combine(sourceDir, "dlc_scenery_" + name).Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                                    string entryName = "dlc_scenery_" + name + "/" + relPath.Replace('\\', '/');
                                    
                                    var entry = zipArchive.CreateEntry(entryName, CompressionLevel.NoCompression);
                                    using (var entryStream = entry.Open())
                                    using (var fileStream = File.OpenRead(file))
                                    {
                                        fileStream.CopyTo(entryStream);
                                    }
                                }
                            }
                            packedSuccessfully = true;
                        }

                        // 统一改名
                        if (packedSuccessfully && File.Exists(zipTarget))
                        {
                            File.Move(zipTarget, tme);
                        }
                    }
                    catch (Exception ex)
                    {
                        errors.Enqueue("打包失败：" + ex.Message);
                    }
                    
                    summary.TmePath = tme;
                }

                if (!string.IsNullOrWhiteSpace(job.FsgDirectory))
                {
                    try
                    {
                        string sourceRoot = fsgRoot;
                        string destRoot = Path.Combine(job.FsgDirectory, "dlc_scenery_" + name);
                        Directory.CreateDirectory(job.FsgDirectory);
                        CopyTree(sourceRoot, destRoot);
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

        // 辅助方法：运行外部进程
        private static void RunProcess(string exePath, string arguments)
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using (var proc = Process.Start(psi))
            {
                if (proc != null) proc.WaitForExit();
            }
        }

        private static List<TilePlan> Plan(SceneryJob job, string fs4Images, string fsgImages)
        {
            var plans = new List<TilePlan>();
            int maxLevel = job.Target.MaxAfLevel();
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
                        FsgPath = fsgImages == null ? null : Path.Combine(fsgImages, square, file)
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