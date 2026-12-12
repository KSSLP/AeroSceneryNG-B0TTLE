using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace AeroSceneryNG.Tth
{
    /// <summary>
    /// Minimal OSM PBF reader that extracts building ways. It parses the file twice:
    /// first for building ways and the node ids they need, then for those node coordinates.
    /// This keeps memory proportional to buildings instead of every node in the extract.
    /// Supports raw and zlib Blob payloads (the formats used by Geofabrik/BBBike).
    /// </summary>
    public static class OsmPbf
    {
        private sealed class Way
        {
            public long[] Refs;
            public double Height;
            public string Name;
        }

        private readonly struct Coord
        {
            public readonly double Lat;
            public readonly double Lon;
            public Coord(double lat, double lon) { Lat = lat; Lon = lon; }
        }

        public static List<BuildingFootprint> Load(string path, double north, double south,
            double east, double west, out string error)
        {
            error = "";
            var ways = new List<Way>();
            var needed = new HashSet<long>();

            try
            {
                foreach (byte[] block in ReadBlocks(path))
                    ReadWays(block, ways, needed);
                var coords = new Dictionary<long, Coord>(needed.Count);
                foreach (byte[] block in ReadBlocks(path))
                    ReadNodes(block, needed, coords);

                var list = new List<BuildingFootprint>(ways.Count);
                foreach (Way way in ways)
                {
                    int n = way.Refs.Length;
                    if (n < 3) continue;
                    var lon = new double[n];
                    var lat = new double[n];
                    bool ok = true;
                    for (int i = 0; i < n; i++)
                    {
                        if (!coords.TryGetValue(way.Refs[i], out Coord c)) { ok = false; break; }
                        lon[i] = c.Lon;
                        lat[i] = c.Lat;
                    }
                    if (!ok) continue;

                    double minLon = lon.Min(), maxLon = lon.Max();
                    double minLat = lat.Min(), maxLat = lat.Max();
                    if (maxLon < west || minLon > east || maxLat < south || minLat > north) continue;
                    if (maxLon - minLon < 1e-7 || maxLat - minLat < 1e-7) continue;

                    list.Add(new BuildingFootprint
                    {
                        Lon = lon,
                        Lat = lat,
                        Height = way.Height,
                        MinLon = minLon,
                        MaxLon = maxLon,
                        MinLat = minLat,
                        MaxLat = maxLat,
                        Name = way.Name
                    });
                }

                if (list.Count == 0)
                    error = "PBF 中没有找到 bbox 内的建筑轮廓（building 标签）";
                return list;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return new List<BuildingFootprint>();
            }
        }

        // ---------------------------------------------------------------- blobs

        private static IEnumerable<byte[]> ReadBlocks(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.SequentialScan);
            var lenBuf = new byte[4];
            while (true)
            {
                int got = ReadFull(fs, lenBuf, 4);
                if (got == 0) yield break;
                if (got != 4) throw new InvalidDataException("PBF header length truncated.");
                uint headerLen = BinaryPrimitives.ReadUInt32BigEndian(lenBuf);
                if (headerLen == 0 || headerLen > 64 * 1024) throw new InvalidDataException("Invalid PBF header length.");
                var header = new byte[headerLen];
                if (ReadFull(fs, header, header.Length) != header.Length)
                    throw new InvalidDataException("PBF header truncated.");

                int hp = 0;
                string type = null;
                int dataSize = -1;
                while (hp < header.Length)
                {
                    ulong tag = ReadVarint(header, ref hp);
                    int field = (int)(tag >> 3);
                    int wire = (int)(tag & 7);
                    if (field == 1 && wire == 2)
                    {
                        type = ReadString(header, ref hp);
                    }
                    else if (field == 3 && wire == 0)
                    {
                        dataSize = checked((int)ReadVarint(header, ref hp));
                    }
                    else
                    {
                        SkipField(header, ref hp, wire);
                    }
                }
                if (dataSize < 0 || dataSize > 64 * 1024 * 1024)
                    throw new InvalidDataException("Invalid PBF blob size.");

                var blob = new byte[dataSize];
                if (ReadFull(fs, blob, blob.Length) != blob.Length)
                    throw new InvalidDataException("PBF blob truncated.");

                if (type == "OSMData")
                    yield return DecompressBlob(blob);
            }
        }

        private static byte[] DecompressBlob(byte[] blob)
        {
            int p = 0;
            byte[] raw = null;
            byte[] zlib = null;
            int rawSize = -1;
            while (p < blob.Length)
            {
                ulong tag = ReadVarint(blob, ref p);
                int field = (int)(tag >> 3);
                int wire = (int)(tag & 7);
                if (field == 1 && wire == 2) raw = ReadBytes(blob, ref p);
                else if (field == 2 && wire == 0) rawSize = checked((int)ReadVarint(blob, ref p));
                else if (field == 3 && wire == 2) zlib = ReadBytes(blob, ref p);
                else SkipField(blob, ref p, wire);
            }

            if (raw != null) return raw;
            if (zlib == null) throw new InvalidDataException("Unsupported PBF blob compression (only raw/zlib).");
            int expected = rawSize > 0 ? rawSize : 0;
            using var input = new MemoryStream(zlib, false);
            using var z = new ZLibStream(input, CompressionMode.Decompress);
            using var output = expected > 0 ? new MemoryStream(expected) : new MemoryStream();
            z.CopyTo(output);
            return output.ToArray();
        }

        // ---------------------------------------------------------------- ways

        private static void ReadWays(byte[] block, List<Way> ways, HashSet<long> needed)
        {
            int p = 0;
            List<string> strings = null;
            var groups = new List<byte[]>();
            while (p < block.Length)
            {
                ulong tag = ReadVarint(block, ref p);
                int field = (int)(tag >> 3);
                int wire = (int)(tag & 7);
                if (field == 1 && wire == 2) strings = ParseStringTable(ReadBytes(block, ref p));
                else if (field == 2 && wire == 2) groups.Add(ReadBytes(block, ref p));
                else SkipField(block, ref p, wire);
            }
            if (strings == null) return;

            foreach (byte[] group in groups)
            {
                int gp = 0;
                while (gp < group.Length)
                {
                    ulong tag = ReadVarint(group, ref gp);
                    int field = (int)(tag >> 3);
                    int wire = (int)(tag & 7);
                    if (field == 3 && wire == 2)
                    {
                        Way way = ParseWay(ReadBytes(group, ref gp), strings);
                        if (way != null)
                        {
                            ways.Add(way);
                            foreach (long id in way.Refs) needed.Add(id);
                        }
                    }
                    else SkipField(group, ref gp, wire);
                }
            }
        }

        private static Way ParseWay(byte[] way, List<string> strings)
        {
            int p = 0;
            long[] refs = null;
            uint[] keys = null;
            uint[] vals = null;
            while (p < way.Length)
            {
                ulong tag = ReadVarint(way, ref p);
                int field = (int)(tag >> 3);
                int wire = (int)(tag & 7);
                if (field == 2 && wire == 2) keys = ReadPackedUInt32(ReadBytes(way, ref p));
                else if (field == 3 && wire == 2) vals = ReadPackedUInt32(ReadBytes(way, ref p));
                else if (field == 8 && wire == 2) refs = ReadPackedSInt64(ReadBytes(way, ref p));
                else SkipField(way, ref p, wire);
            }
            if (refs == null || refs.Length < 3 || keys == null || vals == null) return null;

            string height = null, levels = null, name = null;
            bool building = false;
            int count = Math.Min(keys.Length, vals.Length);
            for (int i = 0; i < count; i++)
            {
                string k = StringAt(strings, keys[i]);
                string v = StringAt(strings, vals[i]);
                if (k == "building")
                {
                    building = !string.IsNullOrEmpty(v) && v != "no";
                }
                else if (k == "height") height = v;
                else if (k == "building:levels") levels = v;
                else if (k == "name") name = v;
            }
            if (!building) return null;

            return new Way
            {
                Refs = refs,
                Height = EstimateHeight(height, levels),
                Name = name
            };
        }

        // ---------------------------------------------------------------- nodes

        private static void ReadNodes(byte[] block, HashSet<long> needed, Dictionary<long, Coord> coords)
        {
            int p = 0;
            int granularity = 100;
            long latOffset = 0, lonOffset = 0;
            var groups = new List<byte[]>();
            while (p < block.Length)
            {
                ulong tag = ReadVarint(block, ref p);
                int field = (int)(tag >> 3);
                int wire = (int)(tag & 7);
                if (field == 2 && wire == 2) groups.Add(ReadBytes(block, ref p));
                else if (field == 17 && wire == 0) granularity = checked((int)ReadVarint(block, ref p));
                else if (field == 19 && wire == 0) latOffset = (long)ReadVarint(block, ref p);
                else if (field == 20 && wire == 0) lonOffset = (long)ReadVarint(block, ref p);
                else SkipField(block, ref p, wire);
            }

            foreach (byte[] group in groups)
            {
                int gp = 0;
                while (gp < group.Length)
                {
                    ulong tag = ReadVarint(group, ref gp);
                    int field = (int)(tag >> 3);
                    int wire = (int)(tag & 7);
                    if (field == 1 && wire == 2)
                    {
                        ParseNode(ReadBytes(group, ref gp), needed, coords, granularity, latOffset, lonOffset);
                    }
                    else if (field == 2 && wire == 2)
                    {
                        ParseDenseNodes(ReadBytes(group, ref gp), needed, coords, granularity, latOffset, lonOffset);
                    }
                    else SkipField(group, ref gp, wire);
                }
            }
        }

        private static void ParseNode(byte[] node, HashSet<long> needed, Dictionary<long, Coord> coords,
            int granularity, long latOffset, long lonOffset)
        {
            int p = 0;
            long id = 0, lat = 0, lon = 0;
            while (p < node.Length)
            {
                ulong tag = ReadVarint(node, ref p);
                int field = (int)(tag >> 3);
                int wire = (int)(tag & 7);
                if (field == 1 && wire == 0) id = ZigZag(ReadVarint(node, ref p));
                else if (field == 8 && wire == 0) lat = ZigZag(ReadVarint(node, ref p));
                else if (field == 9 && wire == 0) lon = ZigZag(ReadVarint(node, ref p));
                else SkipField(node, ref p, wire);
            }
            if (!needed.Contains(id)) return;
            coords[id] = new Coord(1e-9 * (latOffset + (long)granularity * lat),
                1e-9 * (lonOffset + (long)granularity * lon));
        }

        private static void ParseDenseNodes(byte[] dense, HashSet<long> needed, Dictionary<long, Coord> coords,
            int granularity, long latOffset, long lonOffset)
        {
            int p = 0;
            long[] ids = Array.Empty<long>();
            long[] lats = Array.Empty<long>();
            long[] lons = Array.Empty<long>();
            while (p < dense.Length)
            {
                ulong tag = ReadVarint(dense, ref p);
                int field = (int)(tag >> 3);
                int wire = (int)(tag & 7);
                if (field == 1 && wire == 2) ids = ReadPackedSInt64(ReadBytes(dense, ref p));
                else if (field == 8 && wire == 2) lats = ReadPackedSInt64(ReadBytes(dense, ref p));
                else if (field == 9 && wire == 2) lons = ReadPackedSInt64(ReadBytes(dense, ref p));
                else SkipField(dense, ref p, wire);
            }
            int n = Math.Min(ids.Length, Math.Min(lats.Length, lons.Length));
            for (int i = 0; i < n; i++)
            {
                // ReadPackedSInt64 already returns absolute values (delta-decoded).
                long id = ids[i];
                long lat = lats[i];
                long lon = lons[i];
                if (!needed.Contains(id)) continue;
                coords[id] = new Coord(1e-9 * (latOffset + (long)granularity * lat),
                    1e-9 * (lonOffset + (long)granularity * lon));
            }
        }

        // ---------------------------------------------------------------- helpers

        private static List<string> ParseStringTable(byte[] table)
        {
            var list = new List<string>();
            int p = 0;
            while (p < table.Length)
            {
                ulong tag = ReadVarint(table, ref p);
                int field = (int)(tag >> 3);
                int wire = (int)(tag & 7);
                if (field == 1 && wire == 2) list.Add(ReadString(table, ref p));
                else SkipField(table, ref p, wire);
            }
            return list;
        }

        private static string StringAt(List<string> strings, uint index)
        {
            return index < (uint)strings.Count ? strings[(int)index] : null;
        }

        private static double EstimateHeight(string height, string levels)
        {
            if (TryMetres(height, out double metres) && metres > 0) return Math.Clamp(metres, 2, 300);
            if (double.TryParse(levels, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) && n > 0)
                return Math.Clamp(n * 3.2 + 0.8, 3, 300);
            return 6.0;
        }

        private static bool TryMetres(string text, out double value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;
            text = text.Trim().TrimEnd('m', 'M').Trim();
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        private static int ReadFull(Stream stream, byte[] buffer, int count)
        {
            int total = 0;
            while (total < count)
            {
                int n = stream.Read(buffer, total, count - total);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }

        private static ulong ReadVarint(byte[] data, ref int p)
        {
            ulong result = 0;
            int shift = 0;
            while (p < data.Length && shift < 70)
            {
                byte b = data[p++];
                result |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return result;
                shift += 7;
            }
            throw new InvalidDataException("Malformed varint.");
        }

        private static long ZigZag(ulong v) => (long)(v >> 1) ^ -(long)(v & 1);

        private static string ReadString(byte[] data, ref int p)
        {
            int len = checked((int)ReadVarint(data, ref p));
            if (p + len > data.Length) throw new InvalidDataException("String truncated.");
            string s = System.Text.Encoding.UTF8.GetString(data, p, len);
            p += len;
            return s;
        }

        private static byte[] ReadBytes(byte[] data, ref int p)
        {
            int len = checked((int)ReadVarint(data, ref p));
            if (p + len > data.Length) throw new InvalidDataException("Bytes truncated.");
            var result = new byte[len];
            Buffer.BlockCopy(data, p, result, 0, len);
            p += len;
            return result;
        }

        private static void SkipField(byte[] data, ref int p, int wire)
        {
            switch (wire)
            {
                case 0: ReadVarint(data, ref p); break;
                case 1: p += 8; break;
                case 2:
                    int len = checked((int)ReadVarint(data, ref p));
                    p += len;
                    break;
                case 5: p += 4; break;
                default: throw new InvalidDataException("Unsupported protobuf wire type.");
            }
            if (p > data.Length) throw new InvalidDataException("Field truncated.");
        }

        private static uint[] ReadPackedUInt32(byte[] data)
        {
            int p = 0;
            var list = new List<uint>();
            while (p < data.Length) list.Add((uint)ReadVarint(data, ref p));
            return list.ToArray();
        }

        private static long[] ReadPackedSInt64(byte[] data)
        {
            int p = 0;
            var list = new List<long>();
            long last = 0;
            while (p < data.Length)
            {
                last += ZigZag(ReadVarint(data, ref p));
                list.Add(last);
            }
            return list.ToArray();
        }
    }
}
