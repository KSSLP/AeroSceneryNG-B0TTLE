using System;
using System.Collections.Generic;
using AeroSceneryNG.Core;

namespace AeroSceneryNG.Tth
{
    /// <summary>
    /// Burns approximate 2.5D building blocks into an AFS elevation grid. This is deliberately a
    /// heightfield approximation: flat roofs and vertical sides at one sample per grid cell, no
    /// facades, overhangs or materials.
    /// </summary>
    public static class BuildingRasterizer
    {
        private const double MinElevation = -500.0;
        private const double MaxElevation = 9000.0;
        private const int Skirt = TthWriter.Skirt;
        private const int Interior = TthWriter.InteriorSize;
        private const int Grid = TthWriter.GridSize;

        public static int Apply(ushort[] samples, int level, int gridX, int gridY,
            IReadOnlyList<BuildingFootprint> buildings, double heightScale = 1.0)
        {
            if (samples == null || buildings == null || buildings.Count == 0) return 0;

            // Keep the pre-building terrain so the roof pass can be smoothed without
            // dragging the underlying hills into the city blocks.
            ushort[] baseTerrain = (ushort[])samples.Clone();
            bool[] touched = new bool[samples.Length];

            double west = Afs2Grid.LonAtGridX(gridX, level);
            double east = Afs2Grid.LonAtGridX(gridX + 1, level);
            double south = Afs2Grid.LatAtGridY(gridY, level);
            double north = Afs2Grid.LatAtGridY(gridY + 1, level);
            double lonSpan = east - west;
            double latSpan = north - south;
            if (lonSpan <= 0 || latSpan <= 0) return 0;

            int touchedCount = 0;
            foreach (BuildingFootprint b in buildings)
            {
                if (b.MaxLon < west || b.MinLon > east || b.MaxLat < south || b.MinLat > north) continue;

                int x0 = Math.Max(-Skirt, (int)Math.Floor((b.MinLon - west) / lonSpan * Interior) + Skirt - 1);
                int x1 = Math.Min(Interior + Skirt - 1, (int)Math.Ceiling((b.MaxLon - west) / lonSpan * Interior) + Skirt + 1);
                int y0 = Math.Max(-Skirt, (int)Math.Floor((b.MinLat - south) / latSpan * Interior) + Skirt - 1);
                int y1 = Math.Min(Interior + Skirt - 1, (int)Math.Ceiling((b.MaxLat - south) / latSpan * Interior) + Skirt + 1);
                if (x1 < x0 || y1 < y0) continue;

                // Sample the terrain once at the footprint centroid: roofs stay flat instead of
                // following every terrain wiggle under the building.
                double cx = (b.MinLon + b.MaxLon) * 0.5;
                double cy = (b.MinLat + b.MaxLat) * 0.5;
                int cxp = Math.Clamp((int)Math.Round((cx - west) / lonSpan * Interior), 0, Interior - 1);
                int cyp = Math.Clamp((int)Math.Round((cy - south) / latSpan * Interior), 0, Interior - 1);
                double ground = ToMetres(baseTerrain[(cyp + Skirt) * Grid + cxp + Skirt]);

                // At L10 one sample is ~30 m.  A 60 m tower is only 2x2 samples; if its full
                // height is written as a single sample it becomes a needle in the heightfield.
                // Cap the height by the footprint's area in samples so small buildings remain
                // low mounds, while genuinely large blocks can still carry some height.
                double pxW = Math.Max(0.05, (b.MaxLon - b.MinLon) / lonSpan * Interior);
                double pxH = Math.Max(0.05, (b.MaxLat - b.MinLat) / latSpan * Interior);
                double areaPx = pxW * pxH;
                if (areaPx < 2.0) continue;
                double areaCap = 6.0 + 7.0 * Math.Sqrt(areaPx);
                double height = Math.Min(Math.Max(2.0, b.Height * heightScale), areaCap);
                double roof = ground + height;
                if (roof > MaxElevation) roof = MaxElevation;
                ushort roofRaw = ToRaw(roof);

                for (int y = y0; y <= y1; y++)
                {
                    double lat = south + (y + 0.5) / Interior * latSpan;
                    for (int x = x0; x <= x1; x++)
                    {
                        double lon = west + (x + 0.5) / Interior * lonSpan;
                        if (!Inside(b, lon, lat)) continue;
                        int index = (y + Skirt) * Grid + (x + Skirt);
                        if (roofRaw > samples[index])
                        {
                            samples[index] = roofRaw;
                            touched[index] = true;
                        }
                    }
                }
                touchedCount++;
            }
            SmoothTouched(samples, baseTerrain, touched, level <= 10 ? 2 : 1);
            return touchedCount;
        }

        /// <summary>
        /// One 3x3 box blur over the building *increment* only.  Large blocks keep their flat
        /// roofs; isolated one-sample towers turn into short mounds instead of 300 m spikes.
        /// </summary>
        private static void SmoothTouched(ushort[] samples, ushort[] baseTerrain, bool[] touched, int radius)
        {
            float[] delta = new float[samples.Length];
            bool any = false;
            for (int i = 0; i < samples.Length; i++)
            {
                if (!touched[i]) continue;
                double d = ToMetres(samples[i]) - ToMetres(baseTerrain[i]);
                if (d > 0.25) { delta[i] = (float)d; any = true; }
            }
            if (!any) return;

            float[] blurred = new float[samples.Length];
            for (int y = 0; y < Grid; y++)
            {
                for (int x = 0; x < Grid; x++)
                {
                    float sum = 0f;
                    int n = 0;
                    for (int dy = -radius; dy <= radius; dy++)
                    {
                        int yy = y + dy;
                        if (yy < 0 || yy >= Grid) continue;
                        for (int dx = -radius; dx <= radius; dx++)
                        {
                            int xx = x + dx;
                            if (xx < 0 || xx >= Grid) continue;
                            sum += delta[yy * Grid + xx];
                            n++;
                        }
                    }
                    blurred[y * Grid + x] = sum / n;
                }
            }

            for (int i = 0; i < samples.Length; i++)
            {
                if (blurred[i] <= 0.25f) continue;
                samples[i] = ToRaw(ToMetres(baseTerrain[i]) + blurred[i]);
            }
        }

        private static bool Inside(BuildingFootprint b, double lon, double lat)
        {
            if (lon < b.MinLon || lon > b.MaxLon || lat < b.MinLat || lat > b.MaxLat) return false;
            bool inside = false;
            double[] px = b.Lon, py = b.Lat;
            for (int i = 0, j = px.Length - 1; i < px.Length; j = i++)
            {
                if ((py[i] > lat) != (py[j] > lat) &&
                    lon < (px[j] - px[i]) * (lat - py[i]) / (py[j] - py[i] + 1e-15) + px[i])
                {
                    inside = !inside;
                }
            }
            return inside;
        }

        private static double ToMetres(ushort raw) =>
            MinElevation + raw / 65535.0 * (MaxElevation - MinElevation);

        private static ushort ToRaw(double metres)
        {
            double value = Math.Round((metres - MinElevation) / (MaxElevation - MinElevation) * 65535.0);
            return (ushort)Math.Clamp(value, 0, 65535);
        }
    }
}
