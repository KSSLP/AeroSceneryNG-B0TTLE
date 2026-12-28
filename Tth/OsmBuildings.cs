using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AeroSceneryNG.Core;

namespace AeroSceneryNG.Tth
{
    /// <summary>
    /// One building footprint. Coordinates are lon/lat pairs in the same order as the way.
    /// Height is metres above local ground (estimated from tags when present).
    /// </summary>
    public sealed class BuildingFootprint
    {
        public double[] Lon { get; init; }
        public double[] Lat { get; init; }
        public double Height { get; init; }
        public double MinLon { get; init; }
        public double MaxLon { get; init; }
        public double MinLat { get; init; }
        public double MaxLat { get; init; }
        public string Name { get; init; }
    }

    /// <summary>
    /// Downloads building footprints for a scenery area. The primary source is Overture Maps'
    /// global buildings PMTiles archive on tiles.overturemaps.org (a Cloudflare/AWS CDN with
    /// world-wide coverage). Only the archive header/directories and the vector tiles under the
    /// selected area are fetched with HTTP Range requests, so no API key, account or bulk planet
    /// download is required. When that service cannot be reached the reader transparently falls
    /// back to the public Overpass mirrors, and local JSON / .osm.pbf files keep working offline.
    /// The high-precision mode is experimental: coverage and height tags vary by region.
    /// </summary>
    public static class OsmBuildings
    {
        private const int MaxOvertureZoom = 14; // Overture keeps building height attributes at its max zoom
        private const int MinOvertureZoom = 10; // below z9 Overture's archive has no building tiles; z9/z10 may be empty, so z10 is the safe floor
        private const int MaxOvertureTiles = 256; // larger selections fall back to a coarser zoom instead of pulling thousands of tiles
        private const int MaxParallelTileDownloads = 6;
        private const string OvertureCatalogUrl = "https://stac.overturemaps.org/catalog.json";
        private const string OvertureReleaseEnv = "AEROSCENERY_OVERTURE_PMTILES";
        private const string SourceOverrideEnv = "AEROSCENERY_BUILDINGS_SOURCE";

        // Pinned releases keep the app usable when the STAC catalogue is unreachable. The live
        // catalogue is consulted first because older releases are removed from the CDN after a while.
        private static readonly string[] PinnedOvertureArchives =
        {
            "https://tiles.overturemaps.org/2026-12-16.0/buildings.pmtiles",
            "https://tiles.overturemaps.org/2026-11-18.0/buildings.pmtiles"
        };

        private static readonly string[] Endpoints =
        {
            "https://overpass-api.de/api/interpreter",
            "https://overpass.kumi.systems/api/interpreter",
            "https://overpass.private.coffee/api/interpreter"
        };
        private const double ChunkDegrees = 0.20;
        private static readonly HttpClient Http = CreateClient();
        private static readonly HttpClient OvertureHttp = CreateClient(Timeout.InfiniteTimeSpan);
        private static readonly object EndpointSync = new object();
        private static string[] cachedOvertureEndpoints;
        private static DateTime cachedOvertureEndpointsAt = DateTime.MinValue;
        public static string LastError { get; private set; } = "";

        /// <summary>Where the most recent successful network download came from ("Overture Maps" or "Overpass").</summary>
        public static string LastSource { get; private set; } = "";

        private static HttpClient CreateClient(TimeSpan? timeout = null)
        {
            var client = new HttpClient { Timeout = timeout ?? TimeSpan.FromSeconds(45) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("AeroSceneryNG/2.34 (+https://github.com/Serein949/AeroSceneryNG)");
            return client;
        }

        public static async Task<List<BuildingFootprint>> LoadAsync(double north, double south,
            double east, double west, string cacheRoot, CancellationToken ct = default)
        {
            var result = new List<BuildingFootprint>();
            LastError = "";
            LastSource = "";
            if (north <= south || east <= west) return result;

            string overtureError = "";
            bool overtureOk = false;
            // Power-user escape hatch: AEROSCENERY_BUILDINGS_SOURCE=overpass skips the CDN and
            // queries the OSM Overpass mirrors directly (e.g. to prefer raw OSM height tags).
            string sourceOverride = Environment.GetEnvironmentVariable(SourceOverrideEnv)?.Trim();
            bool forceOverpass = string.Equals(sourceOverride, "overpass", StringComparison.OrdinalIgnoreCase);
            try
            {
                if (!forceOverpass)
                    overtureOk = await TryLoadOvertureAsync(north, south, east, west, cacheRoot, result, ct).ConfigureAwait(false);
                overtureError = LastError;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                overtureError = LastError;
            }
            if (overtureOk)
            {
                LastSource = "Overture Maps";
                return result;
            }
            result.Clear();

            // Fallback: public Overpass mirrors (kept for users who cannot reach the CDN and as a
            // second opinion when a release archive is unavailable). Downloaded in small chunks.
            LastError = "";
            Directory.CreateDirectory(Path.Combine(cacheRoot, "osm"));
            int nx = Math.Max(1, (int)Math.Ceiling((east - west) / ChunkDegrees));
            int ny = Math.Max(1, (int)Math.Ceiling((north - south) / ChunkDegrees));
            double dx = (east - west) / nx;
            double dy = (north - south) / ny;

            for (int y = 0; y < ny; y++)
            {
                for (int x = 0; x < nx; x++)
                {
                    double w = west + x * dx;
                    double e = Math.Min(east, w + dx);
                    double s = south + y * dy;
                    double n = Math.Min(north, s + dy);
                    try
                    {
                        result.AddRange(await LoadChunkAsync(n, s, e, w, cacheRoot, ct).ConfigureAwait(false));
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // A missing OSM chunk must not abort terrain generation, but the UI should
                        // be able to explain why no buildings appeared.
                        LastError = ex.Message;
                    }
                }
            }

            if (result.Count > 0)
            {
                LastSource = "Overpass";
            }
            else if (string.IsNullOrWhiteSpace(LastError) && !string.IsNullOrWhiteSpace(overtureError))
            {
                LastError = overtureError;
            }
            return result;
        }

        /// <summary>
        /// Fetches every Overture z14 vector tile intersecting the bounding box. Returns true when
        /// the service answered (an area with no buildings is a valid success with zero results);
        /// false means no tile could be fetched and the caller should try the Overpass fallback.
        /// </summary>
        /// <summary>
        /// Picks the highest Overture zoom whose tile grid over the selection fits in the tile
        /// budget. z14 carries height attributes, so normal city-sized selections use it; very
        /// large selections step down to z13/z12/z11/z10 where polygons are coarser (and mostly
        /// lack height tags, so the 6 m default is used) but the download stays bounded.
        /// </summary>
        private static int ChooseOvertureZoom(double north, double south, double east, double west,
            out int xMin, out int xMax, out int yMin, out int yMax)
        {
            double northEdge = Math.BitDecrement(north);
            double eastEdge = Math.BitDecrement(east);
            for (int z = MaxOvertureZoom; z >= MinOvertureZoom; z--)
            {
                xMin = TileMath.LonToTileX(west, z);
                xMax = TileMath.LonToTileX(eastEdge, z);
                yMin = TileMath.LatToTileY(northEdge, z);
                yMax = TileMath.LatToTileY(south, z);
                if (xMax < xMin || yMax < yMin) return z;
                long count = (long)(xMax - xMin + 1) * (yMax - yMin + 1);
                if (count <= MaxOvertureTiles) return z;
            }
            xMin = TileMath.LonToTileX(west, MinOvertureZoom);
            xMax = TileMath.LonToTileX(eastEdge, MinOvertureZoom);
            yMin = TileMath.LatToTileY(northEdge, MinOvertureZoom);
            yMax = TileMath.LatToTileY(south, MinOvertureZoom);
            return MinOvertureZoom;
        }

        private static async Task<bool> TryLoadOvertureAsync(double north, double south, double east, double west,
            string cacheRoot, List<BuildingFootprint> result, CancellationToken ct)
        {
            north = Math.Clamp(north, -85.05112878, 85.05112878);
            south = Math.Clamp(south, -85.05112878, 85.05112878);
            west = Math.Clamp(west, -180.0, 180.0);
            east = Math.Clamp(east, -180.0, 180.0);
            if (north <= south || east <= west) return true;

            int zoom = ChooseOvertureZoom(north, south, east, west, out int xMin, out int xMax, out int yMin, out int yMax);
            if (xMax < xMin || yMax < yMin) return true;

            string[] archives = await ResolveOvertureEndpointsAsync(ct).ConfigureAwait(false);
            if (archives.Length == 0)
            {
                LastError = "No Overture Maps building archive is available.";
                return false;
            }

            var archive = new PmtilesArchive(archives, OvertureHttp);
            string tag = HashTag(archives[0]);
            string cacheDir = Path.Combine(cacheRoot, "overture", tag);
            Directory.CreateDirectory(cacheDir);

            int tilesOk = 0;
            int tilesFailed = 0;
            string tileError = "";
            var perTile = new ConcurrentBag<List<BuildingFootprint>>();

            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = MaxParallelTileDownloads,
                CancellationToken = ct
            };
            try
            {
                await Parallel.ForEachAsync(
                    System.Linq.Enumerable.Range(yMin, yMax - yMin + 1)
                        .SelectMany(y => System.Linq.Enumerable.Range(xMin, xMax - xMin + 1).Select(x => (X: x, Y: y))),
                    options,
                    async (coord, token) =>
                    {
                        try
                        {
                            string file = Path.Combine(cacheDir, string.Format(CultureInfo.InvariantCulture,
                                "z{0}_{1}_{2}.mvt", zoom, coord.X, coord.Y));
                            byte[] mvt;
                            if (File.Exists(file) && new FileInfo(file).Length > 0)
                            {
                                mvt = await File.ReadAllBytesAsync(file, token).ConfigureAwait(false);
                            }
                            else
                            {
                                mvt = await archive.GetTileAsync(zoom, coord.X, coord.Y, token).ConfigureAwait(false);
                                if (mvt != null && mvt.Length > 0)
                                {
                                    string tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                                    await File.WriteAllBytesAsync(tmp, mvt, token).ConfigureAwait(false);
                                    File.Move(tmp, file, true);
                                }
                            }
                            Interlocked.Increment(ref tilesOk);
                            if (mvt == null || mvt.Length == 0) return;

                            TileMath.TileBounds(coord.X, coord.Y, zoom,
                                out double tn, out double ts, out double tw, out double te);
                            List<BuildingFootprint> decoded = MvtBuildings.Decode(mvt, tn, ts, te, tw);
                            if (decoded.Count > 0) perTile.Add(decoded);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            Interlocked.Increment(ref tilesFailed);
                            tileError = ex.Message;
                        }
                    }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }

            foreach (List<BuildingFootprint> tile in perTile) result.AddRange(tile);

            if (tilesOk == 0)
            {
                LastError = string.IsNullOrWhiteSpace(tileError)
                    ? (archive.LastError.Length > 0 ? archive.LastError : "Overture Maps building tiles could not be downloaded.")
                    : tileError;
                return false;
            }
            if (tilesFailed > 0)
                LastError = tilesFailed.ToString(CultureInfo.InvariantCulture) + " building tile(s) failed: " + tileError;
            return true;
        }

        /// <summary>
        /// Builds the ordered list of PMTiles endpoints. The newest release is read from Overture's
        /// STAC catalogue; the S3 host is an independent path to the same bucket, and pinned
        /// releases guard against the catalogue being unreachable. A self-hosted mirror or proxy
        /// can be prepended through the AEROSCENERY_OVERTURE_PMTILES environment variable
        /// (semicolon-separated URLs).
        /// </summary>
        private static async Task<string[]> ResolveOvertureEndpointsAsync(CancellationToken ct)
        {
            lock (EndpointSync)
            {
                if (cachedOvertureEndpoints != null && DateTime.UtcNow - cachedOvertureEndpointsAt < TimeSpan.FromHours(6))
                    return cachedOvertureEndpoints;
            }

            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Add(string url)
            {
                if (string.IsNullOrWhiteSpace(url)) return;
                url = url.Trim();
                if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
                if (seen.Add(url)) list.Add(url);
            }

            string env = Environment.GetEnvironmentVariable(OvertureReleaseEnv);
            if (!string.IsNullOrWhiteSpace(env))
            {
                foreach (string part in env.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries)) Add(part);
            }

            string latest = null;
            string catalogPmtiles = null;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                using var request = new HttpRequestMessage(HttpMethod.Get, OvertureCatalogUrl);
                using HttpResponseMessage response = await OvertureHttp.SendAsync(request, timeout.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    string text = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                    using JsonDocument doc = JsonDocument.Parse(text);
                    if (doc.RootElement.TryGetProperty("latest", out JsonElement latestEl) && latestEl.ValueKind == JsonValueKind.String)
                        latest = latestEl.GetString();
                }

                if (!string.IsNullOrWhiteSpace(latest) && latest.Length < 40 && latest.All(c => char.IsDigit(c) || c == '.' || c == '-'))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(8));
                    string buildingsUrl = "https://stac.overturemaps.org/" + latest + "/buildings/catalog.json";
                    using var request2 = new HttpRequestMessage(HttpMethod.Get, buildingsUrl);
                    using HttpResponseMessage response2 = await OvertureHttp.SendAsync(request2, timeout.Token).ConfigureAwait(false);
                    if (response2.IsSuccessStatusCode)
                    {
                        string text2 = await response2.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                        using JsonDocument doc2 = JsonDocument.Parse(text2);
                        if (doc2.RootElement.TryGetProperty("links", out JsonElement links) && links.ValueKind == JsonValueKind.Array)
                        {
                            foreach (JsonElement link in links.EnumerateArray())
                            {
                                if (link.TryGetProperty("rel", out JsonElement rel) && rel.GetString() == "pmtiles" &&
                                    link.TryGetProperty("href", out JsonElement href) && href.ValueKind == JsonValueKind.String)
                                {
                                    catalogPmtiles = href.GetString();
                                    break;
                                }
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Catalogue unreachable: pinned archives below still work.
            }

            if (!string.IsNullOrWhiteSpace(latest) && latest.Length < 40 && latest.All(c => char.IsDigit(c) || c == '.' || c == '-'))
            {
                Add(catalogPmtiles);
                Add("https://tiles.overturemaps.org/" + latest + "/buildings.pmtiles");
                Add("https://overturemaps-extras-us-west-2.s3.us-west-2.amazonaws.com/tiles/" + latest + "/buildings.pmtiles");
                Add("https://s3.us-west-2.amazonaws.com/overturemaps-extras-us-west-2/tiles/" + latest + "/buildings.pmtiles");
            }
            foreach (string pinned in PinnedOvertureArchives) Add(pinned);

            string[] resolved = list.ToArray();
            lock (EndpointSync)
            {
                cachedOvertureEndpoints = resolved;
                cachedOvertureEndpointsAt = DateTime.UtcNow;
            }
            return resolved;
        }

        private static string HashTag(string value)
        {
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..12].ToLowerInvariant();
        }

        private static async Task<List<BuildingFootprint>> LoadChunkAsync(double north, double south,
            double east, double west, string cacheRoot, CancellationToken ct)
        {
            string query = string.Format(CultureInfo.InvariantCulture,
                "[out:json][timeout:120];way[\"building\"]({0:F6},{1:F6},{2:F6},{3:F6});out geom;",
                south, west, north, east);
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(query)))[..20];
            string file = Path.Combine(cacheRoot, "osm", hash + ".json");

            string json;
            if (File.Exists(file) && new FileInfo(file).Length > 64)
            {
                json = await File.ReadAllTextAsync(file, ct).ConfigureAwait(false);
            }
            else
            {
                Exception last = null;
                json = null;
                foreach (string endpoint in Endpoints)
                {
                    try
                    {
                        using var content = new FormUrlEncodedContent(new Dictionary<string, string> { ["data"] = query });
                        using HttpResponseMessage response = await Http.PostAsync(endpoint, content, ct).ConfigureAwait(false);
                        response.EnsureSuccessStatusCode();
                        string text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                        if (text.IndexOf("\"elements\"", StringComparison.Ordinal) < 0)
                            throw new InvalidDataException("Overpass did not return OSM elements.");
                        json = text;
                        break;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        last = ex;
                    }
                }
                if (json == null) throw last ?? new IOException("All Overpass endpoints are unavailable.");
                string tmp = file + ".tmp";
                await File.WriteAllTextAsync(tmp, json, ct).ConfigureAwait(false);
                File.Move(tmp, file, true);
            }

            return Parse(json);
        }

        /// <summary>Writes a minimal Overpass-shaped JSON that <see cref="LoadFile"/> can read back.</summary>
        public static void SaveSimple(IEnumerable<BuildingFootprint> buildings, string path)
        {
            var elements = new List<object>();
            foreach (BuildingFootprint b in buildings)
            {
                var geometry = new List<object>(b.Lon.Length);
                for (int i = 0; i < b.Lon.Length; i++)
                {
                    geometry.Add(new { lat = b.Lat[i], lon = b.Lon[i] });
                }

                elements.Add(new
                {
                    type = "way",
                    geometry,
                    tags = new Dictionary<string, string> { ["height"] = b.Height.ToString("F1", CultureInfo.InvariantCulture) }
                });
            }

            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(new { elements }));
        }

        /// <summary>Parse an Overpass `out geom` response from disk (useful offline or behind a firewall).</summary>
        public static List<BuildingFootprint> LoadFile(string path)
        {
            LastError = "";
            try
            {
                return Parse(File.ReadAllText(path));
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                return new List<BuildingFootprint>();
            }
        }

        private static List<BuildingFootprint> Parse(string json)
        {
            var list = new List<BuildingFootprint>();
            JsonNode root;
            try { root = JsonNode.Parse(json); }
            catch { return list; }
            JsonNode elements = root?["elements"];
            if (elements is not JsonArray array) return list;

            foreach (JsonNode element in array)
            {
                if ((string)element?["type"] != "way") continue;
                JsonArray geometry = element["geometry"] as JsonArray;
                if (geometry == null || geometry.Count < 3) continue;

                int n = geometry.Count;
                var lon = new double[n];
                var lat = new double[n];
                for (int i = 0; i < n; i++)
                {
                    JsonNode p = geometry[i];
                    lat[i] = p["lat"]?.GetValue<double>() ?? 0;
                    lon[i] = p["lon"]?.GetValue<double>() ?? 0;
                }

                double height = EstimateHeight(element["tags"] as JsonObject);
                if (height <= 0) continue;
                double minLon = lon.Min(), maxLon = lon.Max();
                double minLat = lat.Min(), maxLat = lat.Max();
                if (maxLon - minLon < 1e-7 || maxLat - minLat < 1e-7) continue;
                list.Add(new BuildingFootprint
                {
                    Lon = lon,
                    Lat = lat,
                    Height = height,
                    MinLon = minLon,
                    MaxLon = maxLon,
                    MinLat = minLat,
                    MaxLat = maxLat,
                    Name = (string)element["tags"]?["name"]
                });
            }
            return list;
        }

        private static double EstimateHeight(JsonObject tags)
        {
            if (tags == null) return 6.0;
            string h = (string)tags["height"];
            if (TryMetres(h, out double metres) && metres > 0) return Math.Clamp(metres, 2, 300);

            string levels = (string)tags["building:levels"];
            if (double.TryParse(levels, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) && n > 0)
                return Math.Clamp(n * 3.2 + 0.8, 3, 300);

            string minHeight = (string)tags["min_height"];
            if (TryMetres(minHeight, out double min) && min > 0) return Math.Clamp(min + 3, 3, 300);
            return 6.0;
        }

        private static bool TryMetres(string text, out double value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;
            text = text.Trim().TrimEnd('m', 'M').Trim();
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }
    }
}
