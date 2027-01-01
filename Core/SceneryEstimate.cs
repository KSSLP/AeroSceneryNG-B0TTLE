using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AeroSceneryNG.Ttc;

namespace AeroSceneryNG.Core
{
    /// <summary>Result of the pre-run size/time estimate. All byte figures are file sizes on disk.</summary>
    public sealed class SceneryEstimate
    {
        public int Tiles { get; set; }
        public int Fs4Tiles { get; set; }
        public int FsgTiles { get; set; }
        public int ElevationTiles { get; set; }
        public long Fs4Bytes { get; set; }
        public long FsgBytes { get; set; }
        public long ElevationBytes { get; set; }

        public long TotalBytes
        {
            get { return Fs4Bytes + FsgBytes + ElevationBytes; }
        }

        /// <summary>Estimated image-pipeline time from the local encode benchmark.</summary>
        public double? ImageSeconds { get; set; }

        /// <summary>Estimated time for the elevation stage, when elevation is selected.</summary>
        public double? ElevationSeconds { get; set; }

        /// <summary>Estimated time for loading/rasterising building blocks, when selected with elevation.</summary>
        public double? BuildingsSeconds { get; set; }

        /// <summary>Total full-speed encode time from the local benchmark, including elevation/buildings.</summary>
        public double? EncodeSeconds { get; set; }

        /// <summary>Total full-speed time from a real run on this machine, including elevation/buildings.</summary>
        public double? FullSpeedSeconds { get; set; }

        public double ExtraSeconds
        {
            get { return (ElevationSeconds ?? 0) + (BuildingsSeconds ?? 0); }
        }

        public double FullSpeedRateUsed { get; set; }
        public double Dxt1RateUsed { get; set; }
        public double Etc2RateUsed { get; set; }
        public double ElevationRateUsed { get; set; }
        public double BuildingsRateUsed { get; set; }
        public bool ElevationFromHistory { get; set; }
        public bool BuildingsFromHistory { get; set; }
        public int Dxt1SampleCount { get; set; }
        public int Etc2SampleCount { get; set; }
        public int TthSampleCount { get; set; }
    }

    /// <summary>
    /// Estimates generated scenery size and full-speed time without inventing numbers.
    ///
    /// Size: the average comes from real files already written under the selected output folder
    /// (TTC format id is read from the container header). If a format has no local sample yet,
    /// the constants below are real measurements from this project's own generated files.
    ///
    /// Time: only a recorded full-speed run or a measured local encode benchmark is used for
    /// imagery; elevation and building stages use recorded stage rates, falling back to the
    /// reference measurements below until a real run has measured them on this machine.
    /// </summary>
    public static class SceneryEstimator
    {
        // Real measurements: 214 FS4 DXT1+zlib tiles averaged 2.326 MiB; one FSG ETC2+LZHAM
        // tile was 2,383,349 bytes; one real Level 13 TTH was 371,014 bytes.
        public const double ReferenceDxt1Bytes = 2.326 * 1024 * 1024;
        public const double ReferenceEtc2Bytes = 2383349;
        public const double ReferenceTthBytes = 371014;

        // Real measurement on the development machine: one warm-cache L10 TTH tile (Terrarium
        // sampling plus TTH write) took 9.2 s. Building loading/rasterisation is assumed to add
        // about half of that until a full-speed run records the stage on this machine. Network,
        // elevation level and building density can change both figures substantially.
        public const double ReferenceElevationSecondsPerTile = 9.2;
        public const double ReferenceBuildingsSecondsPerTile = 4.6;

        private const int MaxTtcSamplesPerRoot = 400;
        private const int MaxTthSamples = 400;
        private static readonly TimeSpan SampleCacheLifetime = TimeSpan.FromSeconds(30);
        private static readonly object SampleLock = new object();
        private static string cachedOutput;
        private static DateTime cachedAtUtc;
        private static OutputSamples cachedSamples;

        public static SceneryEstimate Estimate(IEnumerable<SelectionCell> cells, IEnumerable<int> levels,
            GeoBounds bounds, SceneryTarget target, bool generateElevation, int elevationLevel,
            string outputDirectory, AppSettings settings, bool generateBuildings = false)
        {
            var result = new SceneryEstimate();
            List<int> wanted = (levels ?? Enumerable.Empty<int>())
                .Where(l => l >= 8 && l <= target.MaxWrittenLevel())
                .Distinct().OrderBy(l => l).ToList();
            List<Afs2Tile> tiles = TileSelection.Expand(cells ?? Enumerable.Empty<SelectionCell>(), wanted);
            result.Tiles = tiles.Count;
            result.Fs4Tiles = target.WantsFs4() ? tiles.Count : 0;
            result.FsgTiles = target.WantsFsg() ? tiles.Count : 0;

            if (generateElevation && target.SupportsTerrainFeatures() && bounds.IsValid)
            {
                int level = Math.Clamp(elevationLevel, 10, 13);
                result.ElevationTiles = Afs2Grid.TilesForBounds(bounds.North, bounds.South,
                    bounds.East, bounds.West, level).Count;
            }

            OutputSamples samples = GetSamples(outputDirectory);
            result.Dxt1SampleCount = samples.Dxt1Count;
            result.Etc2SampleCount = samples.Etc2Count;
            result.TthSampleCount = samples.TthCount;

            double dxt1 = samples.Dxt1Count > 0 ? samples.Dxt1Bytes / (double)samples.Dxt1Count : ReferenceDxt1Bytes;
            double etc2 = samples.Etc2Count > 0 ? samples.Etc2Bytes / (double)samples.Etc2Count : ReferenceEtc2Bytes;
            double tth = samples.TthCount > 0 ? samples.TthBytes / (double)samples.TthCount : ReferenceTthBytes;

            result.Fs4Bytes = (long)Math.Round(result.Fs4Tiles * dxt1);
            result.FsgBytes = (long)Math.Round(result.FsgTiles * etc2);
            result.ElevationBytes = (long)Math.Round(result.ElevationTiles * tth);

            double? imageSeconds = null;
            bool usedHistory = false;
            if (result.Tiles > 0 && settings != null)
            {
                double historyRate = FullSpeedHistoryRate(settings, target);
                if (historyRate > 0)
                {
                    result.FullSpeedRateUsed = historyRate;
                    imageSeconds = result.Tiles / historyRate;
                    usedHistory = true;
                }
                else
                {
                    result.Dxt1RateUsed = settings.BenchmarkDxt1TilesPerSecond;
                    result.Etc2RateUsed = settings.BenchmarkEtc2TilesPerSecond;
                    bool dxt1Needed = result.Fs4Tiles > 0;
                    bool etc2Needed = result.FsgTiles > 0;
                    bool dxt1Ready = !dxt1Needed || result.Dxt1RateUsed > 0;
                    bool etc2Ready = !etc2Needed || result.Etc2RateUsed > 0;
                    if (dxt1Ready && etc2Ready)
                    {
                        double seconds = 0;
                        if (dxt1Needed) seconds += result.Fs4Tiles / result.Dxt1RateUsed;
                        if (etc2Needed) seconds += result.FsgTiles / result.Etc2RateUsed;
                        imageSeconds = seconds;
                    }
                }
            }

            result.ImageSeconds = imageSeconds;
            if (result.ElevationTiles > 0)
            {
                double rate = settings != null ? settings.FullSpeedElevationTilesPerSecond : 0;
                result.ElevationFromHistory = rate > 0;
                if (!result.ElevationFromHistory) rate = 1.0 / ReferenceElevationSecondsPerTile;
                result.ElevationRateUsed = rate;
                result.ElevationSeconds = result.ElevationTiles / rate;
            }

            if (generateBuildings && result.ElevationTiles > 0)
            {
                double rate = settings != null ? settings.FullSpeedBuildingsTilesPerSecond : 0;
                result.BuildingsFromHistory = rate > 0;
                if (!result.BuildingsFromHistory) rate = 1.0 / ReferenceBuildingsSecondsPerTile;
                result.BuildingsRateUsed = rate;
                result.BuildingsSeconds = result.ElevationTiles / rate;
            }

            if (imageSeconds.HasValue)
            {
                double total = imageSeconds.Value + result.ExtraSeconds;
                if (usedHistory) result.FullSpeedSeconds = total;
                else result.EncodeSeconds = total;
            }

            return result;
        }

        public static double FullSpeedHistoryRate(AppSettings settings, SceneryTarget target)
        {
            if (settings == null) return 0;
            switch (target)
            {
                case SceneryTarget.Fsg: return settings.FullSpeedFsgTilesPerSecond;
                case SceneryTarget.Both: return settings.FullSpeedBothTilesPerSecond;
                default: return settings.FullSpeedFs4TilesPerSecond;
            }
        }

        /// <summary>Drops cached file samples so the next estimate rescans freshly written scenery.</summary>
        public static void InvalidateSampleCache()
        {
            lock (SampleLock)
            {
                cachedOutput = null;
                cachedAtUtc = DateTime.MinValue;
                cachedSamples = null;
            }
        }

        private static OutputSamples GetSamples(string outputDirectory)
        {
            string root = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(outputDirectory))
                {
                    root = Path.GetFullPath(outputDirectory);
                }
            }
            catch
            {
                root = null;
            }

            lock (SampleLock)
            {
                if (root != null && string.Equals(root, cachedOutput, StringComparison.OrdinalIgnoreCase)
                    && DateTime.UtcNow - cachedAtUtc < SampleCacheLifetime)
                {
                    return cachedSamples;
                }

                OutputSamples samples = new OutputSamples();
                if (root != null && Directory.Exists(root))
                {
                    ScanTtc(Path.Combine(root, "fs4"), samples, MaxTtcSamplesPerRoot);
                    ScanTtc(Path.Combine(root, "fsg"), samples, MaxTtcSamplesPerRoot);
                    ScanTth(Path.Combine(root, "fs4", "scenery", "elevation"), samples);
                }

                cachedOutput = root;
                cachedAtUtc = DateTime.UtcNow;
                cachedSamples = samples;
                return samples;
            }
        }

        private static void ScanTtc(string root, OutputSamples samples, int max)
        {
            if (!Directory.Exists(root)) return;
            int seen = 0;
            try
            {
                foreach (string file in Directory.EnumerateFiles(root, "*.ttc", SearchOption.AllDirectories))
                {
                    if (seen >= max) break;
                    seen++;
                    try
                    {
                        using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        {
                            if (stream.Length < 36) continue;
                            byte[] header = new byte[36];
                            if (stream.Read(header, 0, header.Length) < header.Length) continue;
                            if (BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4)) != TtcWriter.Magic) continue;
                            int format = (int)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(32, 4));
                            if (format == TtcWriter.FormatDxt1)
                            {
                                samples.Dxt1Count++;
                                samples.Dxt1Bytes += stream.Length;
                            }
                            else if (format == TtcWriter.FormatEtc2)
                            {
                                samples.Etc2Count++;
                                samples.Etc2Bytes += stream.Length;
                            }
                        }
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static void ScanTth(string root, OutputSamples samples)
        {
            if (!Directory.Exists(root)) return;
            int seen = 0;
            try
            {
                foreach (string file in Directory.EnumerateFiles(root, "*.tth", SearchOption.AllDirectories))
                {
                    if (seen >= MaxTthSamples) break;
                    seen++;
                    try
                    {
                        var info = new FileInfo(file);
                        if (info.Length <= 0) continue;
                        samples.TthCount++;
                        samples.TthBytes += info.Length;
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private sealed class OutputSamples
        {
            public int Dxt1Count;
            public long Dxt1Bytes;
            public int Etc2Count;
            public long Etc2Bytes;
            public int TthCount;
            public long TthBytes;
        }
    }
}
