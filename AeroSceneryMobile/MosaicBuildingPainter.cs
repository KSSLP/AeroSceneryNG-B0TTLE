using System;
using System.Collections.Generic;
using AeroSceneryNG.Core;
using AeroSceneryNG.Tth;

namespace AeroSceneryMobile;

/// <summary>
/// Experimental: paints approximate 2.5D OSM building blocks into the 2048x2048 RGBA mosaic
/// before ETC2 encoding.
///
/// The desktop port burns building blocks into the elevation grid (BuildingRasterizer →
/// maph_*.tth), but FSG on phones does not load elevation files, so the mobile port draws
/// the blocks into the satellite texture itself: a height-proportional south-east drop
/// shadow plus a flat roof fill with a darker outline. The result is only an approximation
/// of 2.5D and, unlike the desktop's real heightfield, is not lit by the simulator.
/// </summary>
public static class MosaicBuildingPainter
{
    private const int Size = MosaicComposer.TileSize; // 2048

    // Blend a source pixel towards a target colour with the given alpha (0..255).
    private static void Blend(byte[] rgba, int offset, byte r, byte g, byte b, int alpha)
    {
        int sr = rgba[offset];
        int sg = rgba[offset + 1];
        int sb = rgba[offset + 2];
        int a = alpha;
        rgba[offset] = (byte)((sr * (255 - a) + r * a) / 255);
        rgba[offset + 1] = (byte)((sg * (255 - a) + g * a) / 255);
        rgba[offset + 2] = (byte)((sb * (255 - a) + b * a) / 255);
        // alpha channel stays 255 (RGB imagery).
    }

    public static void Apply(byte[] rgba, Afs2Tile tile, IReadOnlyList<BuildingFootprint> buildings)
    {
        if (rgba == null || rgba.Length < Size * Size * 4 || buildings == null || buildings.Count == 0) return;

        double west = tile.West, east = tile.East, south = tile.South, north = tile.North;
        double lonSpan = east - west;
        double latSpan = north - south;
        if (lonSpan <= 0 || latSpan <= 0) return;

        double mppx = Afs2Grid.MetresPerPixel(tile.Level, (north + south) * 0.5);
        if (mppx <= 0) mppx = 19.0;

        foreach (BuildingFootprint b in buildings)
        {
            if (b == null || b.Lon == null || b.Lat == null ||
                b.MaxLon < west || b.MinLon > east || b.MaxLat < south || b.MinLat > north) continue;

            int n = b.Lon.Length;
            if (n < 3) continue;

            // Project every vertex into mosaic pixels (row 0 = northern edge, like MosaicComposer).
            var xs = new double[n];
            var ys = new double[n];
            double minX = Size, maxX = 0, minY = Size, maxY = 0;
            for (int i = 0; i < n; i++)
            {
                xs[i] = (b.Lon[i] - west) / lonSpan * Size;
                ys[i] = (north - b.Lat[i]) / latSpan * Size;
                minX = Math.Min(minX, xs[i]);
                maxX = Math.Max(maxX, xs[i]);
                minY = Math.Min(minY, ys[i]);
                maxY = Math.Max(maxY, ys[i]);
            }

            // Drop shadow offset grows with the building height (metres → pixels), capped.
            double heightPx = Math.Clamp(b.Height / mppx, 1.5, 28.0);
            double shadowDx = heightPx * 0.55;
            double shadowDy = heightPx * 0.30;

            int sx0 = Math.Max(0, (int)Math.Floor(minX));
            int sx1 = Math.Min(Size - 1, (int)Math.Ceiling(maxX + shadowDx));
            int sy0 = Math.Max(0, (int)Math.Floor(minY));
            int sy1 = Math.Min(Size - 1, (int)Math.Ceiling(maxY + shadowDy));
            if (sx1 < sx0 || sy1 < sy0) continue;

            int w = sx1 - sx0 + 1;
            int h = sy1 - sy0 + 1;
            bool[] roof = new bool[w * h];
            for (int py = 0; py < h; py++)
            {
                for (int px = 0; px < w; px++)
                {
                    if (PointInPolygon(xs, ys, sx0 + px + 0.5, sy0 + py + 0.5))
                        roof[py * w + px] = true;
                }
            }

            for (int py = 0; py < h; py++)
            {
                for (int px = 0; px < w; px++)
                {
                    int off = ((sy0 + py) * Size + (sx0 + px)) * 4;

                    // Shadow first (the offset polygon), drawn under the roof.
                    if (PointInPolygon(xs, ys, sx0 + px + 0.5 - shadowDx, sy0 + py + 0.5 - shadowDy))
                        Blend(rgba, off, 8, 10, 14, 120);

                    if (roof[py * w + px])
                    {
                        // Outline: any roof pixel adjacent to a non-roof pixel gets darkened.
                        bool edge = px == 0 || py == 0 || px == w - 1 || py == h - 1 ||
                                    !roof[py * w + (px - 1)] || !roof[py * w + (px + 1)] ||
                                    !roof[(py - 1) * w + px] || !roof[(py + 1) * w + px];
                        if (edge)
                            Blend(rgba, off, 22, 28, 38, 200);
                        else
                            Blend(rgba, off, 118, 126, 140, 130);
                    }
                }
            }
        }
    }

    private static bool PointInPolygon(double[] xs, double[] ys, double x, double y)
    {
        bool inside = false;
        int n = xs.Length;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            if ((ys[i] > y) != (ys[j] > y) &&
                x < (xs[j] - xs[i]) * (y - ys[i]) / (ys[j] - ys[i]) + xs[i])
            {
                inside = !inside;
            }
        }
        return inside;
    }
}