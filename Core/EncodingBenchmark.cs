using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AeroSceneryNG.Ttc;

namespace AeroSceneryNG.Core
{
    public sealed class EncodingBenchmarkResult
    {
        public double Dxt1TilesPerSecond { get; set; }
        public double Etc2TilesPerSecond { get; set; }
        public int Workers { get; set; }
    }

    /// <summary>
    /// Measures this machine's real full-speed TTC encode throughput with the same writers used
    /// by SceneryBuilder. Synthetic imagery only drives the encoder; no result is invented.
    /// </summary>
    public static class EncodingBenchmark
    {
        public static Task<EncodingBenchmarkResult> RunAsync(bool needDxt1, bool needEtc2,
            int workers, CancellationToken ct)
        {
            return Task.Run(() => Run(needDxt1, needEtc2, workers, ct), ct);
        }

        private static EncodingBenchmarkResult Run(bool needDxt1, bool needEtc2, int workers, CancellationToken ct)
        {
            workers = Math.Clamp(workers, 1, 16);
            int size = Afs2Tile.PixelSize;
            byte[] rgba = SyntheticImage(size);
            var result = new EncodingBenchmarkResult { Workers = workers };
            string directory = Path.Combine(Path.GetTempPath(), "asng-estimate-bench-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                if (needDxt1)
                {
                    int tiles = Math.Clamp(workers, 1, 8);
                    result.Dxt1TilesPerSecond = Measure(directory, "dxt1", rgba, size, tiles, workers, false, ct);
                }
                if (needEtc2)
                {
                    int tiles = Math.Clamp(workers, 1, 4);
                    result.Etc2TilesPerSecond = Measure(directory, "etc2", rgba, size, tiles, workers, true, ct);
                }
                return result;
            }
            finally
            {
                try { Directory.Delete(directory, true); } catch { }
            }
        }

        private static double Measure(string directory, string label, byte[] rgba, int size,
            int tiles, int workers, bool etc2, CancellationToken ct)
        {
            var watch = Stopwatch.StartNew();
            Parallel.For(0, tiles, new ParallelOptions
            {
                MaxDegreeOfParallelism = workers,
                CancellationToken = ct
            }, i =>
            {
                string path = Path.Combine(directory, label + "_" + i + ".ttc");
                if (etc2) TtcWriter.WriteEtc2(path, rgba, size, size, 14, true, TtcCodec.Lzham);
                else TtcWriter.WriteDxt1(path, rgba, size, size, 14, true, TtcCodec.Zlib);
            });
            watch.Stop();
            return tiles / Math.Max(watch.Elapsed.TotalSeconds, 0.001);
        }

        private static byte[] SyntheticImage(int size)
        {
            var rgba = new byte[size * size * 4];
            var random = new Random(12345);
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    int i = (y * size + x) * 4;
                    int checker = ((x / 128) + (y / 128)) % 2 == 0 ? 40 : 0;
                    rgba[i] = (byte)Math.Min(255, x * 255 / size + checker + random.Next(0, 12));
                    rgba[i + 1] = (byte)Math.Min(255, y * 255 / size + checker + random.Next(0, 12));
                    rgba[i + 2] = (byte)Math.Min(255, 128 + checker);
                    rgba[i + 3] = 255;
                }
            }
            return rgba;
        }
    }
}
