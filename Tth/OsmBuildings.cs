using System;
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

namespace AeroSceneryNG.Tth
{
    /// <summary>
    /// One OSM building footprint. Coordinates are lon/lat pairs in the same order as the way.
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
    /// Downloads OSM building footprints from Overpass in small chunks and caches the raw JSON.
    /// The high-precision mode is experimental: OSM coverage and height tags vary by region.
    /// </summary>
    public static class OsmBuildings
    {
        private static readonly string[] Endpoints =
        {
            "https://overpass-api.de/api/interpreter",
            "https://overpass.kumi.systems/api/interpreter",
            "https://overpass.private.coffee/api/interpreter"
        };
        private const double ChunkDegrees = 0.20;
        private static readonly HttpClient Http = CreateClient();
        public static string LastError { get; private set; } = "";

        private static HttpClient CreateClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("AeroSceneryNG/2.34 (+https://github.com/Serein949/AeroSceneryNG)");
            return client;
        }

        public static async Task<List<BuildingFootprint>> LoadAsync(double north, double south,
            double east, double west, string cacheRoot, CancellationToken ct = default)
        {
            var result = new List<BuildingFootprint>();
            LastError = "";
            if (north <= south || east <= west) return result;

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

            return result;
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

