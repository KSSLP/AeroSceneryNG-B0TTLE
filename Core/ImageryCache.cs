using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace AeroSceneryNG.Core
{
    /// <summary>A decoded, top-down RGBA32 imagery tile.</summary>
    public sealed class RgbaTile
    {
        public RgbaTile(int width, int height, byte[] pixels)
        {
            Width = width;
            Height = height;
            Pixels = pixels;
        }

        public int Width { get; private set; }
        public int Height { get; private set; }

        /// <summary>RGBA32, row-major, length = Width * Height * 4.</summary>
        public byte[] Pixels { get; private set; }
    }

    /// <summary>
    /// Thread-safe imagery downloader with memory + disk cache.
    ///
    /// * Several downloads run at once (default 16), independent of the CPU-bound encoder.
    /// * Every tile is cached on disk as <c>{root}\{sourceId}\{z}\{x}\{y}.{ext}</c>, so a cancelled
    ///   or crashed run resumes without re-downloading.
    /// * Interrupted single-tile downloads keep a <c>.part</c> file and continue with an HTTP
    ///   Range request instead of restarting from zero.
    /// </summary>
    public sealed class ImageryCache : IDisposable
    {
        private static readonly HttpClient Http = CreateHttpClient();
        private static readonly EnumerationOptions CacheEnumerationOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false
        };

        private const string DeletingSuffix = ".asng-deleting-";
        private static readonly int DeleteParallelism = Math.Max(1, Math.Min(Environment.ProcessorCount, 8));

        private readonly string rootDirectory;
        private readonly object sync = new object();
        private readonly DynamicGate downloadGate;
        private readonly DynamicGate decodeGate;
        private readonly ConcurrentDictionary<string, Task<byte[]>> inFlight =
            new ConcurrentDictionary<string, Task<byte[]>>(StringComparer.Ordinal);
        private readonly Dictionary<string, LinkedListNode<MemoryEntry>> memory =
            new Dictionary<string, LinkedListNode<MemoryEntry>>(StringComparer.Ordinal);
        private readonly LinkedList<MemoryEntry> memoryLru = new LinkedList<MemoryEntry>();

        private int memoryEntriesLimit = 512;
        private long memoryBytes;
        private long memoryByteLimit = 96L * 1024 * 1024;

        private long downloadedBytes;
        private int downloadedTiles;
        private int failedTiles;

        public ImageryCache(string rootDirectory)
            : this(rootDirectory, 16)
        {
        }

        public ImageryCache(string rootDirectory, int downloadThreads)
        {
            this.rootDirectory = EnsureWritable(rootDirectory ?? DefaultCacheDirectory);
            downloadGate = new DynamicGate(Math.Clamp(downloadThreads > 0 ? downloadThreads : 16, 1, 256));
            decodeGate = new DynamicGate(Math.Max(1, Environment.ProcessorCount));
            ScheduleTombstoneCleanup();
        }

        // 由 SceneryBuilder 设置资源上限；保留 setter 兼容既有无资源限制的调用方。
        public int ActiveDownloads
        {
            get { return downloadGate.Limit; }
            set { downloadGate.SetLimit(value); }
        }

        public int ActiveCpuWorkers
        {
            get { return decodeGate.Limit; }
            set { decodeGate.SetLimit(value); }
        }

        public int CurrentCpuWorkers
        {
            get { return decodeGate.Limit; }
        }

        public int ActiveDecodeCount => decodeGate.Active;

        private ResourceUsageControl usage;

        public void AttachResourceUsage(ResourceUsageControl control)
        {
            if (ReferenceEquals(usage, control))
            {
                ApplyUsageLimits();
                return;
            }
            if (usage != null) usage.Changed -= OnUsageChanged;
            usage = control;
            if (usage != null) usage.Changed += OnUsageChanged;
            ApplyUsageLimits();
        }

        private void OnUsageChanged()
        {
            try { ApplyUsageLimits(); }
            catch (ObjectDisposedException) { }
        }

        private void ApplyUsageLimits()
        {
            ResourceUsageControl control = usage;
            if (control == null) return;
            downloadGate.SetLimit(control.DownloadWorkers);
            decodeGate.SetLimit(control.CpuWorkers);
            lock (sync)
            {
                memoryEntriesLimit = control.MemoryEntries;
                memoryByteLimit = control.MemoryByteLimit;
                TrimMemoryLocked();
            }
        }

        private void TrimMemoryLocked()
        {
            while (memory.Count > memoryEntriesLimit || memoryBytes > memoryByteLimit)
            {
                LinkedListNode<MemoryEntry> last = memoryLru.Last;
                if (last == null) break;
                memoryLru.RemoveLast();
                memory.Remove(last.Value.Key);
                memoryBytes -= last.Value.Tile.Pixels.Length;
            }
        }

        public Task WaitForDownloadAsync(CancellationToken ct) => downloadGate.WaitAsync(ct);
        public Task WaitForDecodeAsync(CancellationToken ct) => decodeGate.WaitAsync(ct);
        /// <summary>解码、采样、压图共用的 CPU 并发门槛。</summary>
        public Task WaitForCpuAsync(CancellationToken ct) => decodeGate.WaitAsync(ct);
        public void ReleaseDownload() => downloadGate.Release();
        public void ReleaseDecode() => decodeGate.Release();
        public void ReleaseCpu() => decodeGate.Release();

        /// <summary>
        /// Verifies that the cache root can actually be written. Some sandboxed or locked-down
        /// profiles deny <c>%LOCALAPPDATA%</c>; fall back to the temp directory instead of letting
        /// every tile download fail.
        /// </summary>
        private static string EnsureWritable(string preferred)
        {
            string[] candidates =
            {
                preferred,
                Path.Combine(Path.GetTempPath(), "AeroSceneryNG", "tilecache"),
                Path.Combine(AppContext.BaseDirectory, "tilecache")
            };

            Exception last = null;
            foreach (string candidate in candidates)
            {
                try
                {
                    Directory.CreateDirectory(candidate);
                    string probe = Path.Combine(candidate, ".write-test");
                    File.WriteAllText(probe, "ok");
                    File.Delete(probe);
                    return candidate;
                }
                catch (Exception ex)
                {
                    last = ex;
                }
            }

            throw new IOException("没有可写的影像缓存目录。", last);
        }

        public string RootDirectory { get { return rootDirectory; } }

        public static string DefaultCacheDirectory
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "AeroSceneryNG", "tilecache");
            }
        }

        public long DownloadedBytes { get { return Interlocked.Read(ref downloadedBytes); } }
        public int DownloadedTiles { get { return Volatile.Read(ref downloadedTiles); } }
        public int FailedTiles { get { return Volatile.Read(ref failedTiles); } }

        private static HttpClient CreateHttpClient()
        {
            SocketsHttpHandler handler = new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                MaxConnectionsPerServer = 256,
                EnableMultipleHttp2Connections = true,
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                ConnectTimeout = TimeSpan.FromSeconds(15),
                UseProxy = true
            };

            HttpClient client = new HttpClient(handler);
            client.Timeout = TimeSpan.FromSeconds(30);
            bool forceHttp1 = Environment.GetEnvironmentVariable("ASNG_HTTP1") == "1";
            client.DefaultRequestVersion = forceHttp1 ? HttpVersion.Version11 : HttpVersion.Version20;
            client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "image/avif,image/webp,image/apng,image/*,*/*;q=0.8");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");
            return client;
        }

        /// <summary>Downloads (or reads from cache) one tile and decodes it to RGBA32.</summary>
        public async Task<RgbaTile> GetTileAsync(MapSource source, int zoom, int x, int y, CancellationToken ct)
        {
            if (source == null) throw new ArgumentNullException("source");

            string key = source.Id + "/" + zoom + "/" + x + "/" + y;
            RgbaTile cached = TryGetMemory(key);
            if (cached != null) return cached;

            byte[] bytes = await GetTileBytesAsync(source, zoom, x, y, ct).ConfigureAwait(false);
            await WaitForDecodeAsync(ct).ConfigureAwait(false);
            try
            {
                RgbaTile tile = Decode(bytes, source.FileExtension);
                if (tile != null) PutMemory(key, tile);
                return tile;
            }
            finally
            {
                ReleaseDecode();
            }
        }

        /// <summary>Downloads one tile with resume support and returns the encoded bytes.</summary>
        public Task<byte[]> GetTileBytesAsync(MapSource source, int zoom, int x, int y, CancellationToken ct)
        {
            if (source == null) throw new ArgumentNullException("source");

            string path = TilePathForInstance(source, zoom, x, y);
            byte[] cached = TryReadCached(path);
            if (cached != null) return Task.FromResult(cached);

            // Coalesce identical requests (prefetch + compose, or two AFS tiles sharing a source tile).
            return inFlight.GetOrAdd(path, _ => DownloadAndStoreAsync(source, zoom, x, y, path, ct));
        }

        private async Task<byte[]> DownloadAndStoreAsync(MapSource source, int zoom, int x, int y,
            string path, CancellationToken ct)
        {
            string url = source.BuildUrl(x, y, zoom);
            Exception last = null;
            try
            {
                byte[] cached = TryReadCached(path);
                if (cached != null) return cached;

                for (int attempt = 0; attempt < 3; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    await WaitForDownloadAsync(ct).ConfigureAwait(false);
                    try
                    {
                        cached = TryReadCached(path);
                        if (cached != null) return cached;

                        byte[] bytes = await DownloadOnceAsync(source, url, path, ct).ConfigureAwait(false);
                        if (bytes == null || bytes.Length < 200)
                            throw new IOException("Tile response was too small (" + (bytes == null ? 0 : bytes.Length) + " bytes).");
                        if (!LooksLikeImage(bytes))
                            throw new IOException("Tile response was not an image (" + bytes.Length + " bytes).");

                        Directory.CreateDirectory(Path.GetDirectoryName(path));
                        string temp = path + ".tmp";
                        File.WriteAllBytes(temp, bytes);
                        if (File.Exists(path)) File.Delete(path);
                        File.Move(temp, path);

                        Interlocked.Add(ref downloadedBytes, bytes.Length);
                        Interlocked.Increment(ref downloadedTiles);
                        return bytes;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        last = ex;
                        Interlocked.Increment(ref failedTiles);
                    }
                    finally
                    {
                        ReleaseDownload();
                    }

                    if (attempt < 2)
                        await Task.Delay(200 * (attempt + 1), ct).ConfigureAwait(false);
                }

                throw new IOException("下载瓦片失败 " + zoom + "/" + x + "/" + y + " "
                    + (last != null ? last.Message : "未知错误"), last);
            }
            finally
            {
                inFlight.TryRemove(path, out _);
            }
        }

        private static bool LooksLikeImage(byte[] b)
        {
            if (b.Length < 12) return false;
            if (b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return true;                 // JPEG
            if (b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return true; // PNG
            if (b[0] == 0x52 && b[1] == 0x49 && b[2] == 0x46 && b[3] == 0x46 &&
                b[8] == 0x57 && b[9] == 0x45 && b[10] == 0x42 && b[11] == 0x50) return true; // WebP
            return false;
        }

        private static byte[] TryReadCached(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                byte[] bytes = File.ReadAllBytes(path);
                return bytes.Length >= 200 ? bytes : null;
            }
            catch (IOException)
            {
                return null;
            }
        }

        private async Task<byte[]> DownloadOnceAsync(MapSource source, string url, string path, CancellationToken ct)
        {
            string part = path + ".part";
            Directory.CreateDirectory(Path.GetDirectoryName(path));

            long have = 0;
            try
            {
                if (File.Exists(part)) have = new FileInfo(part).Length;
            }
            catch (IOException) { }

            using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, url))
            {
                if (!string.IsNullOrEmpty(source.UserAgent))
                    request.Headers.TryAddWithoutValidation("User-Agent", source.UserAgent);
                if (!string.IsNullOrEmpty(source.Referer))
                    request.Headers.TryAddWithoutValidation("Referer", source.Referer);
                if (have > 0)
                    request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(have, null);

                HttpResponseMessage response;
                try
                {
                    response = await Http.SendAsync(
                        request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new IOException("下载超时（" + Math.Round(Http.Timeout.TotalSeconds) + " 秒）");
                }

                using (response)
                {
                    if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && have > 0)
                    {
                        // The .part file already holds the complete tile.
                        byte[] done = File.ReadAllBytes(part);
                        File.Delete(part);
                        return done;
                    }

                    if (!response.IsSuccessStatusCode)
                        throw new HttpRequestException("HTTP " + (int)response.StatusCode + " " + response.ReasonPhrase);

                    bool append = have > 0 && response.StatusCode == HttpStatusCode.PartialContent;
                    if (!append && File.Exists(part))
                    {
                        File.Delete(part);
                        have = 0;
                    }

                    // Buffer in memory for speed, but persist the prefix if the transfer is
                    // interrupted so the next attempt can resume with a Range request.
                    byte[] prefix = append && File.Exists(part) ? File.ReadAllBytes(part) : Array.Empty<byte>();
                    using (MemoryStream ms = new MemoryStream(prefix.Length + 64 * 1024))
                    {
                        if (prefix.Length > 0) ms.Write(prefix, 0, prefix.Length);
                        try
                        {
                            using (Stream body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                            {
                                byte[] buffer = new byte[64 * 1024];
                                int n;
                                while ((n = await body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                                {
                                    ms.Write(buffer, 0, n);
                                }
                            }
                        }
                        catch
                        {
                            try { File.WriteAllBytes(part, ms.ToArray()); } catch { }
                            throw;
                        }

                        byte[] bytes = ms.ToArray();
                        if (File.Exists(part)) File.Delete(part);
                        return bytes;
                    }
                }
            }
        }

        public static RgbaTile Decode(byte[] bytes, string extension)
        {
            if (bytes == null || bytes.Length == 0) return null;

            try
            {
                using (Image<Rgba32> image = Image.Load<Rgba32>(bytes))
                {
                    byte[] pixels = new byte[image.Width * image.Height * 4];
                    image.CopyPixelDataTo(pixels);
                    return new RgbaTile(image.Width, image.Height, pixels);
                }
            }
            catch
            {
                // Some providers return HTML/error images; skip that tile instead of failing the job.
                return null;
            }
        }

        private static string TilePath(MapSource source, int zoom, int x, int y)
        {
            string ext = string.IsNullOrEmpty(source.FileExtension) ? "jpg" : source.FileExtension.TrimStart('.');
            return Path.Combine(DefaultRootFor(source), source.Id, zoom.ToString(), x.ToString(), y + "." + ext);
        }

        private static string DefaultRootFor(MapSource source)
        {
            return DefaultCacheDirectory;
        }

        private string TilePathForInstance(MapSource source, int zoom, int x, int y)
        {
            string ext = string.IsNullOrEmpty(source.FileExtension) ? "jpg" : source.FileExtension.TrimStart('.');
            return Path.Combine(rootDirectory, source.Id, zoom.ToString(), x.ToString(), y + "." + ext);
        }

        private RgbaTile TryGetMemory(string key)
        {
            lock (sync)
            {
                LinkedListNode<MemoryEntry> node;
                if (!memory.TryGetValue(key, out node)) return null;
                memoryLru.Remove(node);
                memoryLru.AddFirst(node);
                return node.Value.Tile;
            }
        }

        private void PutMemory(string key, RgbaTile tile)
        {
            lock (sync)
            {
                LinkedListNode<MemoryEntry> existing;
                if (memory.TryGetValue(key, out existing))
                {
                    memoryLru.Remove(existing);
                    memoryBytes -= existing.Value.Tile.Pixels.Length;
                    memory.Remove(key);
                }

                LinkedListNode<MemoryEntry> node = new LinkedListNode<MemoryEntry>(
                    new MemoryEntry { Key = key, Tile = tile });
                memoryLru.AddFirst(node);
                memory[key] = node;
                memoryBytes += tile.Pixels.Length;
                TrimMemoryLocked();
            }
        }

        public void ClearMemory()
        {
            lock (sync)
            {
                memory.Clear();
                memoryLru.Clear();
                memoryBytes = 0;
            }
        }

        public long CacheSizeBytes()
        {
            return CacheSizeBytes(CancellationToken.None);
        }

        /// <summary>Measures the cache; cancellable so a clear operation never waits for a long scan.</summary>
        public long CacheSizeBytes(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            long total = 0;
            try
            {
                DirectoryInfo root = new DirectoryInfo(rootDirectory);
                if (!root.Exists) return 0;
                int seen = 0;
                foreach (FileInfo file in root.EnumerateFiles("*", CacheEnumerationOptions))
                {
                    if ((++seen & 63) == 0) ct.ThrowIfCancellationRequested();
                    try { total += file.Length; }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return total;
        }

        /// <summary>
        /// Deletes the oldest cached files until the cache fits into <paramref name="maxBytes"/>.
        /// A value of zero (or less) disables the limit. Returns the number of bytes freed.
        /// </summary>
        public long EnforceLimit(long maxBytes)
        {
            long remainingBytes;
            return EnforceLimit(maxBytes, out remainingBytes);
        }

        /// <summary>
        /// Single-pass variant of <see cref="EnforceLimit(long)"/> that also reports the cache size
        /// left after trimming, so callers do not have to scan the directory a second time.
        /// </summary>
        public long EnforceLimit(long maxBytes, out long remainingBytes)
        {
            return EnforceLimit(maxBytes, out remainingBytes, CancellationToken.None);
        }

        /// <summary>
        /// Single-pass, cancellable trim. Files are removed in parallel because a tile cache is
        /// typically made of a very large number of tiny files.
        /// </summary>
        public long EnforceLimit(long maxBytes, out long remainingBytes, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            remainingBytes = 0;
            if (maxBytes <= 0) return 0;

            long total = 0;
            long freed = 0;
            var files = new List<CacheFileEntry>();
            try
            {
                DirectoryInfo root = new DirectoryInfo(rootDirectory);
                if (!root.Exists) return 0;
                int seen = 0;
                foreach (FileInfo info in root.EnumerateFiles("*", CacheEnumerationOptions))
                {
                    if ((++seen & 63) == 0) ct.ThrowIfCancellationRequested();
                    try
                    {
                        long length = info.Length;
                        total += length;
                        if (!info.Name.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
                        {
                            files.Add(new CacheFileEntry
                            {
                                Path = info.FullName,
                                Length = length,
                                LastWriteUtcTicks = info.LastWriteTimeUtc.Ticks
                            });
                        }
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }

                if (total <= maxBytes)
                {
                    remainingBytes = total;
                    return 0;
                }

                files.Sort((a, b) => a.LastWriteUtcTicks.CompareTo(b.LastWriteUtcTicks));
                int deleteCount = 0;
                long planned = 0;
                while (deleteCount < files.Count && total - planned > maxBytes)
                {
                    planned += files[deleteCount].Length;
                    deleteCount++;
                }

                long actualFreed = 0;
                try
                {
                    Parallel.For(0, deleteCount, new ParallelOptions
                    {
                        MaxDegreeOfParallelism = DeleteParallelism,
                        CancellationToken = ct
                    }, i =>
                    {
                        try
                        {
                            File.Delete(files[i].Path);
                            Interlocked.Add(ref actualFreed, files[i].Length);
                        }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    });
                }
                finally
                {
                    freed = Interlocked.Read(ref actualFreed);
                }

                ct.ThrowIfCancellationRequested();
                RemoveEmptyDirectories(rootDirectory);
            }
            catch (OperationCanceledException)
            {
                ClearMemory();
                remainingBytes = Math.Max(0, total - freed);
                throw;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

            ClearMemory();
            remainingBytes = Math.Max(0, total - freed);
            return freed;
        }

        private static void RemoveEmptyDirectories(string root)
        {
            try
            {
                var directories = new List<string>();
                foreach (string directory in Directory.EnumerateDirectories(root, "*", CacheEnumerationOptions))
                {
                    directories.Add(directory);
                }

                // Delete children before parents; top-down enumeration alone leaves empty branches behind.
                directories.Sort((a, b) => b.Length.CompareTo(a.Length));
                foreach (string directory in directories)
                {
                    try
                    {
                        if (!Directory.EnumerateFileSystemEntries(directory).Any())
                        {
                            Directory.Delete(directory);
                        }
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        /// <summary>
        /// Empties the cache without walking the whole tree on the caller's thread. When the root
        /// can be moved, the old tree is renamed to a tombstone and deleted in the background;
        /// the caller gets an empty cache directory immediately. Returns the bytes left behind.
        /// </summary>
        public long ClearDiskCache()
        {
            ClearMemory();

            string tombstone = null;
            try
            {
                string full = Path.GetFullPath(rootDirectory);
                string parent = Path.GetDirectoryName(full);
                string name = Path.GetFileName(full);
                if (!string.IsNullOrEmpty(parent) && !string.IsNullOrEmpty(name) && Directory.Exists(full))
                {
                    string candidate = Path.Combine(parent, name + DeletingSuffix + Guid.NewGuid().ToString("N"));
                    Directory.Move(full, candidate);
                    tombstone = candidate;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

            if (tombstone != null)
            {
                try { Directory.CreateDirectory(rootDirectory); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                QueueDeleteDirectory(tombstone);
                return 0;
            }

            // Rename can fail when a map tile or another process holds a handle inside the root.
            // Fall back to a parallel in-place delete, keeping the root directory itself.
            try
            {
                if (Directory.Exists(rootDirectory)) DeleteDirectoryTree(rootDirectory);
                Directory.CreateDirectory(rootDirectory);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return CacheSizeBytes();
        }

        /// <summary>Removes tombstones left by an earlier clear that exited before the delete finished.</summary>
        private void ScheduleTombstoneCleanup()
        {
            try
            {
                string full = Path.GetFullPath(rootDirectory);
                string parent = Path.GetDirectoryName(full);
                string name = Path.GetFileName(full);
                if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(name)) return;

                string prefix = name + DeletingSuffix;
                foreach (string directory in Directory.EnumerateDirectories(parent, prefix + "*", SearchOption.TopDirectoryOnly))
                {
                    string tombstone = directory;
                    Task.Run(async () =>
                    {
                        await Task.Delay(2000).ConfigureAwait(false);
                        DeleteDirectoryTree(tombstone);
                    });
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static void QueueDeleteDirectory(string path)
        {
            Task.Run(() => DeleteDirectoryTree(path));
        }

        private static void DeleteDirectoryTree(string path)
        {
            try
            {
                if (!Directory.Exists(path)) return;

                // Flatten the tree so file deletion can use all workers across different
                // directories. Deleting one leaf directory at a time is far slower when a
                // cache has millions of small tile directories.
                var directories = new List<string>();
                directories.Add(path);
                foreach (string directory in Directory.EnumerateDirectories(path, "*", CacheEnumerationOptions))
                {
                    directories.Add(directory);
                }

                var failedFiles = new ConcurrentBag<string>();
                Parallel.ForEach(directories, new ParallelOptions { MaxDegreeOfParallelism = DeleteParallelism }, directory =>
                {
                    string[] files;
                    try { files = Directory.GetFiles(directory); }
                    catch (IOException) { return; }
                    catch (UnauthorizedAccessException) { return; }

                    if (files.Length > 64)
                    {
                        Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = DeleteParallelism }, file =>
                        {
                            try { File.Delete(file); }
                            catch (IOException) { failedFiles.Add(file); }
                            catch (UnauthorizedAccessException) { failedFiles.Add(file); }
                        });
                        return;
                    }

                    foreach (string file in files)
                    {
                        try { File.Delete(file); }
                        catch (IOException) { failedFiles.Add(file); }
                        catch (UnauthorizedAccessException) { failedFiles.Add(file); }
                    }
                });

                // Antivirus/indexers can briefly hold a freshly written tile. Retry the few
                // failures before giving up so the old tree can still be removed in one pass.
                for (int attempt = 0; attempt < 3 && !failedFiles.IsEmpty; attempt++)
                {
                    Thread.Sleep(100 * (attempt + 1));
                    var stillFailed = new ConcurrentBag<string>();
                    foreach (string file in failedFiles)
                    {
                        try { File.Delete(file); }
                        catch (IOException) { stillFailed.Add(file); }
                        catch (UnauthorizedAccessException) { stillFailed.Add(file); }
                    }
                    failedFiles = stillFailed;
                }

                // All files were removed in parallel above. Unlink the empty directory skeleton
                // deepest-first in parallel batches; a single recursive delete is serial and can
                // take seconds when the cache has thousands of leaf folders.
                DeleteEmptyDirectories(directories);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static void DeleteEmptyDirectories(List<string> directories)
        {
            string[] ordered = directories.ToArray();
            int[] depths = new int[ordered.Length];
            for (int i = 0; i < ordered.Length; i++)
            {
                int depth = 0;
                foreach (char c in ordered[i])
                {
                    if (c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar) depth++;
                }
                depths[i] = depth;
            }

            Array.Sort(depths, ordered);
            for (int end = ordered.Length; end > 0; )
            {
                int depth = depths[end - 1];
                int start = end - 1;
                while (start > 0 && depths[start - 1] == depth) start--;
                int from = start;
                int to = end;
                Parallel.For(from, to, new ParallelOptions { MaxDegreeOfParallelism = DeleteParallelism }, i =>
                {
                    try { Directory.Delete(ordered[i], false); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                });
                end = start;
            }
        }

        public void Dispose()
        {
            ResourceUsageControl control = usage;
            if (control != null) control.Changed -= OnUsageChanged;
            usage = null;
            ClearMemory();
        }

        private struct CacheFileEntry
        {
            public string Path;
            public long Length;
            public long LastWriteUtcTicks;
        }

        private sealed class MemoryEntry
        {
            public string Key;
            public RgbaTile Tile;
        }
    }
}
