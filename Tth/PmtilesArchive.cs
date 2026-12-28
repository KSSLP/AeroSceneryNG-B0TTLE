using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace AeroSceneryNG.Tth
{
    /// <summary>
    /// Minimal PMTiles v3 reader for Overture Maps' global buildings archive.
    /// The archive is hundreds of gigabytes, but every request here is an HTTP Range request:
    /// 127 bytes for the header, a root/leaf directory, then only the vector tiles inside the
    /// requested scenery area. No account, API key or bulk download is needed.
    ///
    /// Several archive URLs (CDN + S3 hosts + older release) are kept as failover endpoints.
    /// A failing endpoint is retired for the current run and the next one is initialised.
    /// </summary>
    internal sealed class PmtilesArchive
    {
        private const int MaxRangeBytes = 64 * 1024 * 1024;
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(25);

        private readonly string[] endpoints;
        private readonly HttpClient http;
        private readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);
        private int nextIndex;
        private EndpointState active;
        private string lastError = "";

        public PmtilesArchive(IEnumerable<string> archiveUrls, HttpClient httpClient)
        {
            endpoints = new List<string>(archiveUrls ?? Array.Empty<string>()).ToArray();
            http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        }

        /// <summary>Last transport/format error; used in status messages when every endpoint fails.</summary>
        public string LastError
        {
            get { lock (gate) { return lastError; } }
        }

        /// <summary>
        /// Returns the decompressed Mapbox Vector Tile for z/x/y, or null when the archive has no
        /// tile at that address (open water, desert, etc.). Transport failures throw after rotating
        /// through every configured endpoint.
        /// </summary>
        public async Task<byte[]> GetTileAsync(int z, int x, int y, CancellationToken ct)
        {
            if (endpoints.Length == 0) throw new IOException("No Overture Maps archive endpoint is configured.");

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                EndpointState state;
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (active == null)
                    {
                        if (nextIndex >= endpoints.Length)
                            throw new IOException(lastError.Length > 0 ? lastError : "All Overture Maps archive endpoints are unavailable.");

                        string url = endpoints[nextIndex++];
                        try
                        {
                            active = await EndpointState.CreateAsync(url, http, ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            lastError = ex.Message;
                            continue;
                        }
                    }

                    state = active;
                }
                finally
                {
                    gate.Release();
                }

                try
                {
                    return await state.GetTileBytesAsync(z, x, y, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Retire this endpoint (CDN outage, release expired, corrupt directory...) and
                    // let the next loop iteration initialise the next archive URL.
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        if (ReferenceEquals(active, state))
                        {
                            active = null;
                            lastError = ex.Message;
                        }
                    }
                    finally
                    {
                        gate.Release();
                    }
                }
            }
        }

        private sealed class EndpointState
        {
            private readonly string url;
            private readonly HttpClient http;
            private readonly Header header;
            private readonly List<DirEntry> root;
            private readonly ConcurrentDictionary<ulong, Lazy<Task<List<DirEntry>>>> leafCache =
                new ConcurrentDictionary<ulong, Lazy<Task<List<DirEntry>>>>();

            private EndpointState(string url, HttpClient http, Header header, List<DirEntry> root)
            {
                this.url = url;
                this.http = http;
                this.header = header;
                this.root = root;
            }

            public static async Task<EndpointState> CreateAsync(string url, HttpClient http, CancellationToken ct)
            {
                byte[] headerBytes = await FetchRangeAsync(http, url, 0, 127, ct).ConfigureAwait(false);
                Header header = ParseHeader(headerBytes);
                byte[] rootRaw = await FetchRangeAsync(http, url, header.RootOffset, header.RootLength, ct).ConfigureAwait(false);
                byte[] rootPlain = Decompress(rootRaw, header.InternalCompression);
                List<DirEntry> root = ParseDirectory(rootPlain);
                if (root.Count == 0) throw new InvalidDataException("PMTiles root directory is empty.");
                return new EndpointState(url, http, header, root);
            }

            public async Task<byte[]> GetTileBytesAsync(int z, int x, int y, CancellationToken ct)
            {
                ulong tileId = ZxyToTileId(z, x, y);
                List<DirEntry> entries = root;

                for (int depth = 0; depth < 5; depth++)
                {
                    int lo = 0, hi = entries.Count - 1, hit = -1;
                    while (lo <= hi)
                    {
                        int mid = lo + ((hi - lo) >> 1);
                        if (entries[mid].TileId <= tileId) { hit = mid; lo = mid + 1; }
                        else hi = mid - 1;
                    }
                    if (hit < 0) return null; // before the first tile in this directory

                    DirEntry entry = entries[hit];
                    if (entry.RunLength == 0)
                    {
                        // A leaf directory pointer. Cache it: neighbouring tiles almost always share one.
                        Lazy<Task<List<DirEntry>>> lazy = leafCache.GetOrAdd(entry.TileId,
                            _ => new Lazy<Task<List<DirEntry>>>(() => LoadLeafAsync(entry, ct), LazyThreadSafetyMode.ExecutionAndPublication));
                        try
                        {
                            entries = await lazy.Value.ConfigureAwait(false);
                        }
                        catch
                        {
                            leafCache.TryRemove(entry.TileId, out _);
                            throw;
                        }
                        continue;
                    }

                    if (tileId < entry.TileId + entry.RunLength)
                    {
                        byte[] raw = await FetchRangeAsync(http, url, header.TileOffset + entry.Offset, entry.Length, ct).ConfigureAwait(false);
                        return Decompress(raw, header.TileCompression);
                    }
                    return null; // inside this directory's range, but no tile at this address
                }

                throw new InvalidDataException("PMTiles directory nesting is too deep.");
            }

            private async Task<List<DirEntry>> LoadLeafAsync(DirEntry entry, CancellationToken ct)
            {
                byte[] raw = await FetchRangeAsync(http, url, header.LeafOffset + entry.Offset, entry.Length, ct).ConfigureAwait(false);
                byte[] plain = Decompress(raw, header.InternalCompression);
                return ParseDirectory(plain);
            }
        }

        private sealed class Header
        {
            public int Version;
            public ulong RootOffset;
            public ulong RootLength;
            public ulong LeafOffset;
            public ulong TileOffset;
            public byte InternalCompression;
            public byte TileCompression;
            public byte TileType;
            public byte MinZoom;
            public byte MaxZoom;
        }

        private struct DirEntry
        {
            public ulong TileId;
            public uint RunLength;
            public ulong Offset;
            public ulong Length;
        }

        private static Header ParseHeader(byte[] h)
        {
            if (h == null || h.Length < 127 ||
                h[0] != (byte)'P' || h[1] != (byte)'M' || h[2] != (byte)'T' ||
                h[3] != (byte)'i' || h[4] != (byte)'l' || h[5] != (byte)'e' || h[6] != (byte)'s')
                throw new InvalidDataException("The server did not return a PMTiles archive.");

            var header = new Header
            {
                Version = h[7],
                RootOffset = ReadUInt64(h, 8),
                RootLength = ReadUInt64(h, 16),
                LeafOffset = ReadUInt64(h, 40),
                TileOffset = ReadUInt64(h, 56),
                InternalCompression = h[97],
                TileCompression = h[98],
                TileType = h[99],
                MinZoom = h[100],
                MaxZoom = h[101]
            };

            if (header.Version != 3) throw new InvalidDataException("Unsupported PMTiles version " + header.Version + ".");
            if (header.TileType != 1) throw new InvalidDataException("Overture archive is not a vector tile archive.");
            if (header.InternalCompression != 1 && header.InternalCompression != 2)
                throw new NotSupportedException("Unsupported PMTiles directory compression " + header.InternalCompression + ".");
            if (header.TileCompression != 1 && header.TileCompression != 2)
                throw new NotSupportedException("Unsupported PMTiles tile compression " + header.TileCompression + ".");
            if (header.RootLength == 0 || header.RootLength > MaxRangeBytes)
                throw new InvalidDataException("Invalid PMTiles root directory length.");
            return header;
        }

        private static ulong ReadUInt64(byte[] buffer, int offset)
        {
            return (ulong)buffer[offset]
                | ((ulong)buffer[offset + 1] << 8)
                | ((ulong)buffer[offset + 2] << 16)
                | ((ulong)buffer[offset + 3] << 24)
                | ((ulong)buffer[offset + 4] << 32)
                | ((ulong)buffer[offset + 5] << 40)
                | ((ulong)buffer[offset + 6] << 48)
                | ((ulong)buffer[offset + 7] << 56);
        }

        private static byte[] Decompress(byte[] data, byte compression)
        {
            if (compression == 1) return data;
            if (compression == 2)
            {
                using var input = new MemoryStream(data, false);
                using var gzip = new GZipStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream();
                gzip.CopyTo(output);
                return output.ToArray();
            }
            throw new NotSupportedException("Unsupported PMTiles compression " + compression + ".");
        }

        private static List<DirEntry> ParseDirectory(byte[] buffer)
        {
            int pos = 0;
            int end = buffer.Length;
            ulong countValue = ReadVarint(buffer, ref pos, end);
            if (countValue == 0 || countValue > 5_000_000)
                throw new InvalidDataException("Invalid PMTiles directory entry count.");
            int count = (int)countValue;

            ulong[] ids = new ulong[count];
            ulong last = 0;
            for (int i = 0; i < count; i++)
            {
                last += ReadVarint(buffer, ref pos, end);
                ids[i] = last;
            }

            uint[] runs = new uint[count];
            for (int i = 0; i < count; i++)
            {
                ulong run = ReadVarint(buffer, ref pos, end);
                if (run > uint.MaxValue) throw new InvalidDataException("Invalid PMTiles run length.");
                runs[i] = (uint)run;
            }

            ulong[] lengths = new ulong[count];
            for (int i = 0; i < count; i++) lengths[i] = ReadVarint(buffer, ref pos, end);

            var entries = new List<DirEntry>(count);
            for (int i = 0; i < count; i++)
            {
                ulong rawOffset = ReadVarint(buffer, ref pos, end);
                ulong offset;
                if (rawOffset == 0)
                    offset = i > 0 ? entries[i - 1].Offset + entries[i - 1].Length : 0UL;
                else
                    offset = rawOffset - 1;
                entries.Add(new DirEntry { TileId = ids[i], RunLength = runs[i], Offset = offset, Length = lengths[i] });
            }
            return entries;
        }

        private static ulong ReadVarint(byte[] buffer, ref int pos, int end)
        {
            ulong value = 0;
            int shift = 0;
            while (true)
            {
                if (pos >= end || shift > 63) throw new InvalidDataException("Truncated PMTiles directory.");
                byte b = buffer[pos++];
                if (shift == 63 && (b & 0x7e) != 0) throw new InvalidDataException("PMTiles varint overflow.");
                value |= (ulong)(b & 0x7f) << shift;
                if ((b & 0x80) == 0) return value;
                shift += 7;
            }
        }

        /// <summary>Maps an XYZ tile to its PMTiles v3 Hilbert-curve TileID.</summary>
        internal static ulong ZxyToTileId(int z, int x, int y)
        {
            ulong n = 1UL << z;
            ulong ux = (ulong)x;
            ulong uy = (ulong)y;
            ulong d = 0;
            for (ulong s = n >> 1; s > 0; s >>= 1)
            {
                ulong rx = (ux & s) != 0 ? 1UL : 0UL;
                ulong ry = (uy & s) != 0 ? 1UL : 0UL;
                d += s * s * ((3 * rx) ^ ry);
                if (ry == 0)
                {
                    if (rx == 1)
                    {
                        ux = n - 1 - ux;
                        uy = n - 1 - uy;
                    }
                    ulong tmp = ux;
                    ux = uy;
                    uy = tmp;
                }
            }
            return ((1UL << (2 * z)) - 1UL) / 3UL + d;
        }

        private static async Task<byte[]> FetchRangeAsync(HttpClient http, string url, ulong offset, ulong length, CancellationToken ct)
        {
            if (length == 0) return Array.Empty<byte>();
            if (length > MaxRangeBytes) throw new InvalidDataException("PMTiles range request is unexpectedly large.");
            if (offset > long.MaxValue || length > (ulong)long.MaxValue - offset) throw new InvalidDataException("PMTiles range is out of bounds.");

            Exception last = null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(RequestTimeout);
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.TryAddWithoutValidation("Range", "bytes=" + offset.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        + "-" + (offset + length - 1UL).ToString(System.Globalization.CultureInfo.InvariantCulture));
                    request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");

                    using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                    if (response.StatusCode != HttpStatusCode.PartialContent)
                        throw new InvalidDataException("Overture archive returned HTTP " + (int)response.StatusCode + " instead of a partial byte range.");

                    using Stream stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                    byte[] buffer = new byte[(int)length];
                    int read = 0;
                    while (read < buffer.Length)
                    {
                        int n = await stream.ReadAsync(buffer.AsMemory(read, buffer.Length - read), timeout.Token).ConfigureAwait(false);
                        if (n <= 0) throw new IOException("The connection closed before the requested byte range was complete.");
                        read += n;
                    }
                    return buffer;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException ex)
                {
                    last = new TimeoutException("Timed out reading from the building tile archive.", ex);
                    if (attempt == 0) await Task.Delay(250, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpRequestException || ex is IOException)
                {
                    last = ex;
                    if (attempt == 0) await Task.Delay(250, ct).ConfigureAwait(false);
                }
            }
            throw last ?? new IOException("Reading from the building tile archive failed.");
        }
    }
}
