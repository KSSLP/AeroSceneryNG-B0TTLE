using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace AeroSceneryNG.Tth
{
    /// <summary>
    /// Decodes the Mapbox Vector Tile 2.1 "building" layer published by Overture Maps into
    /// <see cref="BuildingFootprint"/> rings. Only the parts needed for 2.5D elevation blocks are
    /// parsed: polygon geometry, height / min_height / num_floors / class attributes. The
    /// protobuf decoding is hand-written so PC and Android share it without extra NuGet packages.
    ///
    /// MVT geometry is integer coordinates in a 4096-unit tile grid, y growing south, with
    /// command-encoded delta zig-zag moves. Outer rings are clockwise in screen space (positive
    /// shoelace area with y pointing down); counter-clockwise rings are holes and are skipped
    /// because a building footprint is represented as its outer boundary only.
    /// </summary>
    internal static class MvtBuildings
    {
        public const string BuildingLayer = "building";
        public const string BuildingPartLayer = "building_part";
        private const double DefaultHeight = 6.0; // metres, same fallback as the OSM Overpass reader

        /// <summary>
        /// Decodes every building polygon in the tile into footprints. <paramref name="north"/>,
        /// <paramref name="south"/>, <paramref name="east"/> and <paramref name="west"/> are the
        /// tile's geographic bounds in degrees; coordinates are clamped to that tile.
        /// </summary>
        public static List<BuildingFootprint> Decode(byte[] mvt, double north, double south, double east, double west)
        {
            var result = new List<BuildingFootprint>();
            if (mvt == null || mvt.Length == 0) return result;
            double lonSpan = east - west;
            if (lonSpan <= 0 || north <= south) return result;

            foreach (ProtoField layerField in ReadFields(mvt))
            {
                if (layerField.Number != 3 || layerField.Wire != 2) continue;
                string layerName = null;
                int extent = 4096;
                var keys = new List<string>();
                var values = new List<AttrValue>();
                var featureBytes = new List<byte[]>();

                foreach (ProtoField f in ReadFields(layerField.Bytes))
                {
                    switch (f.Number)
                    {
                        case 1 when f.Wire == 2:
                            layerName = Encoding.UTF8.GetString(f.Bytes);
                            break;
                        case 5 when f.Wire == 0 && f.Varint > 0:
                            extent = (int)Math.Min(f.Varint, 65536);
                            break;
                        case 3 when f.Wire == 2:
                            keys.Add(Encoding.UTF8.GetString(f.Bytes));
                            break;
                        case 4 when f.Wire == 2:
                            values.Add(ParseValue(f.Bytes));
                            break;
                        case 2 when f.Wire == 2:
                            featureBytes.Add(f.Bytes);
                            break;
                    }
                }

                if (layerName != BuildingLayer && layerName != BuildingPartLayer) continue;
                bool isPart = layerName == BuildingPartLayer;

                foreach (byte[] fb in featureBytes)
                {
                    uint geomType = 0;
                    byte[] geometry = null;
                    var tags = new List<uint>();
                    foreach (ProtoField f in ReadFields(fb))
                    {
                        if (f.Number == 3 && f.Wire == 0) geomType = (uint)f.Varint;
                        else if (f.Number == 2 && f.Wire == 2) tags.AddRange(ReadPackedVarints(f.Bytes));
                        else if (f.Number == 4 && f.Wire == 2) geometry = f.Bytes;
                    }
                    if (geomType != 3 || geometry == null) continue; // polygons only

                    double? height = null, minHeight = null;
                    double? floors = null;
                    string buildingClass = null;
                    bool underground = false;
                    for (int i = 0; i + 1 < tags.Count; i += 2)
                    {
                        int keyIndex = (int)tags[i];
                        int valueIndex = (int)tags[i + 1];
                        if (keyIndex < 0 || keyIndex >= keys.Count || valueIndex < 0 || valueIndex >= values.Count) continue;
                        string key = keys[keyIndex];
                        AttrValue v = values[valueIndex];
                        switch (key)
                        {
                            case "height": if (v.TryNumber(out double h)) height = h; break;
                            case "min_height": if (v.TryNumber(out double mh)) minHeight = mh; break;
                            case "num_floors": if (v.TryNumber(out double nf)) floors = nf; break;
                            case "class": if (v.Kind == AttrKind.String) buildingClass = v.AsString(); break;
                            case "is_underground": underground = v.Kind == AttrKind.Bool ? v.BoolValue : (v.Kind == AttrKind.Number && v.NumberValue != 0); break;
                        }
                    }

                    // Underground structures contribute nothing to a terrain heightfield; "roof"
                    // outlines in Overture are already covered by the building footprint beneath.
                    if (underground) continue;
                    if (isPart && buildingClass == "roof") continue;
                    double estimated = EstimateHeight(height, floors, minHeight);
                    if (estimated <= 0) continue;

                    List<double[]> rings = DecodePolygon(geometry, extent, north, south, east, west);
                    if (rings.Count == 0) continue;
                    foreach (double[] ring in rings)
                    {
                        if (ring.Length < 6) continue; // at least 3 vertices (x/y pairs)
                        int n = ring.Length / 2;
                        var lon = new double[n];
                        var lat = new double[n];
                        double minLon = double.MaxValue, maxLon = double.MinValue;
                        double minLat = double.MaxValue, maxLat = double.MinValue;
                        for (int i = 0; i < n; i++)
                        {
                            double lo = ring[i * 2];
                            double la = ring[i * 2 + 1];
                            lon[i] = lo;
                            lat[i] = la;
                            if (lo < minLon) minLon = lo;
                            if (lo > maxLon) maxLon = lo;
                            if (la < minLat) minLat = la;
                            if (la > maxLat) maxLat = la;
                        }
                        if (maxLon - minLon < 1e-9 || maxLat - minLat < 1e-9) continue;
                        result.Add(new BuildingFootprint
                        {
                            Lon = lon,
                            Lat = lat,
                            Height = estimated,
                            MinLon = minLon,
                            MaxLon = maxLon,
                            MinLat = minLat,
                            MaxLat = maxLat
                        });
                    }
                }
            }
            return result;
        }

        /// <summary>Height model shared by Overture and the Overpass fallback.</summary>
        public static double EstimateHeight(double? height, double? floors, double? minHeight)
        {
            if (height.HasValue && height.Value > 0)
                return Math.Clamp(height.Value, 2.5, 300);
            if (floors.HasValue && floors.Value > 0)
                return Math.Clamp(floors.Value * 3.2 + 0.8, 3, 300);
            if (minHeight.HasValue && minHeight.Value > 0)
                return Math.Clamp(minHeight.Value + 3, 3, 300);
            return DefaultHeight;
        }

        /// <summary>
        /// Converts one encoded MVT polygon (a sequence of MoveTo/LineTo/ClosePath commands) into
        /// outer rings in lon/lat. Interior rings (holes/courtyards) are dropped.
        /// </summary>
        private static List<double[]> DecodePolygon(byte[] geometry, int extent, double north, double south, double east, double west)
        {
            var output = new List<double[]>();
            var ring = new List<(int X, int Y)>();
            int pos = 0;
            int px = 0, py = 0;
            int len = geometry.Length;

            void Flush()
            {
                if (ring.Count >= 3)
                {
                    // Twice the signed area in tile units (y grows south, so clockwise outer rings are positive).
                    double area2 = 0;
                    for (int i = 0; i < ring.Count; i++)
                    {
                        var a = ring[i];
                        var b = ring[(i + 1) % ring.Count];
                        area2 += (double)a.X * b.Y - (double)b.X * a.Y;
                    }
                    if (area2 > 0 && area2 < 4096.0 * 4096.0 * 4)
                    {
                        double[] lonlat = new double[ring.Count * 2];
                        for (int i = 0; i < ring.Count; i++)
                        {
                            // MVT rings may legitimately extend past [0, extent] (tile buffers /
                            // overflow). Keep a generous margin instead of clipping, otherwise
                            // rings on the tile edge change shape.
                            double fx = Math.Clamp(ring[i].X / (double)extent, -0.5, 1.5);
                            double fy = Math.Clamp(ring[i].Y / (double)extent, -0.5, 1.5);
                            lonlat[i * 2] = west + fx * (east - west);
                            lonlat[i * 2 + 1] = InvMercatorY(MercatorY(north) - fy * (MercatorY(north) - MercatorY(south)));
                        }
                        output.Add(lonlat);
                    }
                }
                ring.Clear();
            }

            while (pos < len)
            {
                ulong cmdInt = ReadVarintAt(geometry, ref pos, len, out bool ok);
                if (!ok) break;
                int id = (int)(cmdInt & 7);
                int count = (int)(cmdInt >> 3);
                if (id == 7) { Flush(); continue; }
                if (id != 1 && id != 2) break;
                for (int i = 0; i < count; i++)
                {
                    ulong dxRaw = ReadVarintAt(geometry, ref pos, len, out ok);
                    if (!ok) break;
                    ulong dyRaw = ReadVarintAt(geometry, ref pos, len, out ok);
                    if (!ok) break;
                    int dx = ZigZag((int)(uint)dxRaw);
                    int dy = ZigZag((int)(uint)dyRaw);
                    px += dx;
                    py += dy;
                    if (id == 1) { if (ring.Count > 0) Flush(); }
                    ring.Add((px, py));
                }
                if (!ok) break;
            }
            Flush();
            return output;
        }

        private static int ZigZag(int v) => (v >> 1) ^ -(v & 1);

        private static double MercatorY(double lat)
        {
            lat = Math.Clamp(lat, -85.05112878, 85.05112878);
            double r = lat * Math.PI / 180.0;
            return Math.Log(Math.Tan(r) + 1.0 / Math.Cos(r));
        }

        private static double InvMercatorY(double y)
        {
            return Math.Atan(Math.Sinh(y)) * 180.0 / Math.PI;
        }

        private enum AttrKind { String, Number, Bool, Other }

        private struct AttrValue
        {
            public AttrKind Kind;
            public string Text;
            public double NumberValue;
            public bool BoolValue;

            public string AsString() => Text ?? "";

            public bool TryNumber(out double value)
            {
                if (Kind == AttrKind.Number) { value = NumberValue; return true; }
                if (Kind == AttrKind.String && double.TryParse(Text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) return true;
                value = 0;
                return false;
            }
        }

        private static AttrValue ParseValue(byte[] bytes)
        {
            var v = new AttrValue { Kind = AttrKind.Other };
            foreach (ProtoField f in ReadFields(bytes))
            {
                switch (f.Number)
                {
                    case 1 when f.Wire == 2: v.Kind = AttrKind.String; v.Text = Encoding.UTF8.GetString(f.Bytes); break;
                    case 2 when f.Wire == 5: v.Kind = AttrKind.Number; v.NumberValue = BitConverter.ToSingle(f.Bytes, 0); break;
                    case 3 when f.Wire == 1: v.Kind = AttrKind.Number; v.NumberValue = BitConverter.ToDouble(f.Bytes, 0); break;
                    case 4 when f.Wire == 0: v.Kind = AttrKind.Number; v.NumberValue = (long)f.Varint; break;
                    case 5 when f.Wire == 0: v.Kind = AttrKind.Number; v.NumberValue = (ulong)f.Varint; break;
                    case 6 when f.Wire == 0: v.Kind = AttrKind.Number; v.NumberValue = (long)f.Varint; break;
                    case 7 when f.Wire == 0: v.Kind = AttrKind.Bool; v.BoolValue = f.Varint != 0; break;
                }
            }
            return v;
        }

        private struct ProtoField
        {
            public int Number;
            public int Wire;
            public ulong Varint;
            public byte[] Bytes;
        }

        private static IEnumerable<ProtoField> ReadFields(byte[] buffer)
        {
            int pos = 0;
            int len = buffer.Length;
            while (pos < len)
            {
                ulong key = ReadVarintAt(buffer, ref pos, len, out bool ok);
                if (!ok) yield break;
                int number = (int)(key >> 3);
                int wire = (int)(key & 7);
                if (number <= 0) yield break;
                switch (wire)
                {
                    case 0:
                        ulong value = ReadVarintAt(buffer, ref pos, len, out ok);
                        if (!ok) yield break;
                        yield return new ProtoField { Number = number, Wire = 0, Varint = value };
                        break;
                    case 1:
                        if (pos + 8 > len) yield break;
                        byte[] fixed64 = new byte[8];
                        Buffer.BlockCopy(buffer, pos, fixed64, 0, 8);
                        pos += 8;
                        yield return new ProtoField { Number = number, Wire = 1, Bytes = fixed64 };
                        break;
                    case 2:
                        ulong length = ReadVarintAt(buffer, ref pos, len, out ok);
                        if (!ok || length > (ulong)(len - pos)) yield break;
                        byte[] bytes = new byte[(int)length];
                        Buffer.BlockCopy(buffer, pos, bytes, 0, bytes.Length);
                        pos += bytes.Length;
                        yield return new ProtoField { Number = number, Wire = 2, Bytes = bytes };
                        break;
                    case 5:
                        if (pos + 4 > len) yield break;
                        byte[] fixed32 = new byte[4];
                        Buffer.BlockCopy(buffer, pos, fixed32, 0, 4);
                        pos += 4;
                        yield return new ProtoField { Number = number, Wire = 5, Bytes = fixed32 };
                        break;
                    default:
                        yield break; // unsupported wire type: abandon this message safely
                }
            }
        }

        private static List<uint> ReadPackedVarints(byte[] buffer)
        {
            var list = new List<uint>();
            int pos = 0;
            while (pos < buffer.Length)
            {
                ulong v = ReadVarintAt(buffer, ref pos, buffer.Length, out bool ok);
                if (!ok) break;
                list.Add((uint)v);
            }
            return list;
        }

        private static ulong ReadVarintAt(byte[] buffer, ref int pos, int end, out bool ok)
        {
            ulong value = 0;
            int shift = 0;
            ok = false;
            while (pos < end && shift <= 63)
            {
                byte b = buffer[pos++];
                value |= (ulong)(b & 0x7f) << shift;
                if ((b & 0x80) == 0) { ok = true; return value; }
                shift += 7;
            }
            return 0;
        }
    }
}
