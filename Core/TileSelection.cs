using System;
using System.Collections.Generic;

namespace AeroSceneryNG.Core
{
    /// <summary>
    /// One cell of the interactive selection grid. The cell is always stored at the grid level the
    /// user is editing; output levels are expanded from it when the job starts.
    /// </summary>
    public readonly struct SelectionCell : IEquatable<SelectionCell>
    {
        public SelectionCell(int level, int gridX, int gridY)
        {
            Level = level;
            GridX = gridX;
            GridY = gridY;
        }

        public int Level { get; }
        public int GridX { get; }
        public int GridY { get; }

        public double West => Afs2Grid.LonAtGridX(GridX, Level);
        public double East => Afs2Grid.LonAtGridX(GridX + 1, Level);
        public double South => Afs2Grid.LatAtGridY(GridY, Level);
        public double North => Afs2Grid.LatAtGridY(GridY + 1, Level);

        public Afs2Tile ToTile()
        {
            return new Afs2Tile
            {
                Level = Level,
                GridX = GridX,
                GridY = GridY,
                West = West,
                East = East,
                South = South,
                North = North
            };
        }

        public bool Equals(SelectionCell other)
        {
            return Level == other.Level && GridX == other.GridX && GridY == other.GridY;
        }

        public override bool Equals(object obj)
        {
            return obj is SelectionCell other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = Level * 73856093;
                hash ^= GridX * 19349663;
                hash ^= GridY * 83492791;
                return hash;
            }
        }

        public override string ToString()
        {
            return string.Format("L{0}/{1}/{2}", Level, GridX, GridY);
        }
    }

    /// <summary>
    /// Converts between the interactive grid and the actual AFS2 output tiles.
    /// </summary>
    public static class TileSelection
    {
        public static SelectionCell CellAt(double latitude, double longitude, int level)
        {
            int maxIndex = (1 << level) - 1;
            int gx = Math.Max(0, Math.Min(maxIndex, Afs2Grid.TileX(longitude, level)));
            int gy = Math.Max(0, Math.Min(maxIndex, Afs2Grid.TileY(latitude, level)));
            return new SelectionCell(level, gx, gy);
        }

        public static List<SelectionCell> CellsForBounds(double north, double south, double east, double west, int level)
        {
            var cells = new List<SelectionCell>();
            foreach (Afs2Tile tile in Afs2Grid.TilesForBounds(north, south, east, west, level))
            {
                cells.Add(new SelectionCell(level, tile.GridX, tile.GridY));
            }
            return cells;
        }

        /// <summary>
        /// Enumerates every grid cell that overlaps the given polygon. A cell is included when a
        /// polygon vertex lies in it, one of its corners lies in the polygon, or any edge of the
        /// polygon crosses an edge of the cell.
        /// </summary>
        public static List<SelectionCell> CellsForPolygon(IReadOnlyList<(double Lat, double Lon)> polygon, int level)
        {
            var cells = new List<SelectionCell>();
            if (polygon == null || polygon.Count < 3 || level < 0 || level > Afs2Grid.MaxLevel)
            {
                return cells;
            }

            double minLat = double.MaxValue, maxLat = double.MinValue;
            double minLon = double.MaxValue, maxLon = double.MinValue;
            for (int i = 0; i < polygon.Count; i++)
            {
                double lat = polygon[i].Lat;
                double lon = polygon[i].Lon;
                if (double.IsNaN(lat) || double.IsNaN(lon)) return cells;
                if (lat < minLat) minLat = lat;
                if (lat > maxLat) maxLat = lat;
                if (lon < minLon) minLon = lon;
                if (lon > maxLon) maxLon = lon;
            }

            if (maxLat < -90.0 || minLat > 90.0 || maxLon < -180.0 || minLon > 180.0)
            {
                return cells;
            }

            int maxIndex = (1 << level) - 1;
            int gx0 = Math.Max(0, Math.Min(maxIndex, Afs2Grid.TileX(Math.Max(-180.0, minLon), level)));
            int gx1 = Math.Max(0, Math.Min(maxIndex, Afs2Grid.TileX(Math.Min(180.0, maxLon), level)));
            int gy0 = Math.Max(0, Math.Min(maxIndex, Afs2Grid.TileY(Math.Max(-90.0, minLat), level)));
            int gy1 = Math.Max(0, Math.Min(maxIndex, Afs2Grid.TileY(Math.Min(90.0, maxLat), level)));

            for (int gy = gy0; gy <= gy1; gy++)
            {
                double south = Afs2Grid.LatAtGridY(gy, level);
                double north = Afs2Grid.LatAtGridY(gy + 1, level);
                for (int gx = gx0; gx <= gx1; gx++)
                {
                    double west = Afs2Grid.LonAtGridX(gx, level);
                    double east = Afs2Grid.LonAtGridX(gx + 1, level);
                    if (PolygonIntersectsRect(polygon, west, south, east, north))
                    {
                        cells.Add(new SelectionCell(level, gx, gy));
                    }
                }
            }

            return cells;
        }

        private static bool PolygonIntersectsRect(IReadOnlyList<(double Lat, double Lon)> polygon,
            double west, double south, double east, double north)
        {
            int count = polygon.Count;

            // Polygon entirely inside the cell, touching an edge, or a vertex inside it.
            for (int i = 0; i < count; i++)
            {
                double lat = polygon[i].Lat;
                double lon = polygon[i].Lon;
                if (lat >= south && lat <= north && lon >= west && lon <= east)
                {
                    return true;
                }
            }

            // Cell inside the polygon (including corners on its boundary).
            if (PointInPolygon(west, south, polygon) ||
                PointInPolygon(east, south, polygon) ||
                PointInPolygon(east, north, polygon) ||
                PointInPolygon(west, north, polygon))
            {
                return true;
            }

            // Polygon crosses the cell without containing any vertex/corner.
            for (int i = 0, j = count - 1; i < count; j = i++)
            {
                double ax = polygon[j].Lon, ay = polygon[j].Lat;
                double bx = polygon[i].Lon, by = polygon[i].Lat;
                if (SegmentsIntersect(ax, ay, bx, by, west, south, east, south) ||
                    SegmentsIntersect(ax, ay, bx, by, east, south, east, north) ||
                    SegmentsIntersect(ax, ay, bx, by, east, north, west, north) ||
                    SegmentsIntersect(ax, ay, bx, by, west, north, west, south))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool PointInPolygon(double lon, double lat, IReadOnlyList<(double Lat, double Lon)> polygon)
        {
            bool inside = false;
            for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
            {
                double xi = polygon[i].Lon, yi = polygon[i].Lat;
                double xj = polygon[j].Lon, yj = polygon[j].Lat;
                if (PointOnSegment(lon, lat, xj, yj, xi, yi))
                {
                    return true;
                }

                if ((yi > lat) != (yj > lat) &&
                    lon < (xj - xi) * (lat - yi) / (yj - yi) + xi)
                {
                    inside = !inside;
                }
            }
            return inside;
        }

        private static bool SegmentsIntersect(double ax, double ay, double bx, double by,
            double cx, double cy, double dx, double dy)
        {
            const double eps = 1e-12;
            double d1 = Cross(ax, ay, bx, by, cx, cy);
            double d2 = Cross(ax, ay, bx, by, dx, dy);
            double d3 = Cross(cx, cy, dx, dy, ax, ay);
            double d4 = Cross(cx, cy, dx, dy, bx, by);

            if (((d1 > eps && d2 < -eps) || (d1 < -eps && d2 > eps)) &&
                ((d3 > eps && d4 < -eps) || (d3 < -eps && d4 > eps)))
            {
                return true;
            }

            return (Math.Abs(d1) <= eps && PointOnSegment(cx, cy, ax, ay, bx, by)) ||
                   (Math.Abs(d2) <= eps && PointOnSegment(dx, dy, ax, ay, bx, by)) ||
                   (Math.Abs(d3) <= eps && PointOnSegment(ax, ay, cx, cy, dx, dy)) ||
                   (Math.Abs(d4) <= eps && PointOnSegment(bx, by, cx, cy, dx, dy));
        }

        private static double Cross(double ax, double ay, double bx, double by, double cx, double cy)
        {
            return (bx - ax) * (cy - ay) - (by - ay) * (cx - ax);
        }

        private static bool PointOnSegment(double px, double py, double ax, double ay, double bx, double by)
        {
            const double eps = 1e-12;
            if (Math.Abs(Cross(ax, ay, bx, by, px, py)) > eps) return false;
            return px >= Math.Min(ax, bx) - eps && px <= Math.Max(ax, bx) + eps &&
                   py >= Math.Min(ay, by) - eps && py <= Math.Max(ay, by) + eps;
        }

        /// <summary>
        /// Expands every grid cell to the requested output levels. Higher levels become a block of
        /// descendants; lower levels become the single ancestor that contains the cell.
        /// </summary>
        public static List<Afs2Tile> Expand(IEnumerable<SelectionCell> cells, IEnumerable<int> levels)
        {
            var seen = new HashSet<long>();
            var tiles = new List<Afs2Tile>();

            foreach (int level in levels)
            {
                if (level < 0 || level > Afs2Grid.MaxLevel)
                {
                    continue;
                }

                int maxIndex = (1 << level) - 1;

                foreach (SelectionCell cell in cells)
                {
                    if (cell.Level < 0 || cell.Level > Afs2Grid.MaxLevel)
                    {
                        continue;
                    }

                    if (level >= cell.Level)
                    {
                        int factor = 1 << (level - cell.Level);
                        int x0 = cell.GridX * factor;
                        int y0 = cell.GridY * factor;

                        for (int dy = 0; dy < factor; dy++)
                        {
                            for (int dx = 0; dx < factor; dx++)
                            {
                                int gx = x0 + dx;
                                int gy = y0 + dy;
                                if (gx < 0 || gy < 0 || gx > maxIndex || gy > maxIndex)
                                {
                                    continue;
                                }

                                AddTile(tiles, seen, level, gx, gy);
                            }
                        }
                    }
                    else
                    {
                        int shift = cell.Level - level;
                        int gx = cell.GridX >> shift;
                        int gy = cell.GridY >> shift;
                        if (gx < 0 || gy < 0 || gx > maxIndex || gy > maxIndex)
                        {
                            continue;
                        }

                        AddTile(tiles, seen, level, gx, gy);
                    }
                }
            }

            tiles.Sort((a, b) =>
            {
                int byLevel = a.Level.CompareTo(b.Level);
                if (byLevel != 0) return byLevel;
                int byY = a.GridY.CompareTo(b.GridY);
                return byY != 0 ? byY : a.GridX.CompareTo(b.GridX);
            });

            return tiles;
        }

        public static int Count(IEnumerable<SelectionCell> cells, IEnumerable<int> levels)
        {
            return Expand(cells, levels).Count;
        }

        public static bool TryParseTtcName(string path, out int level, out int gridX, out int gridY)
        {
            level = 0;
            gridX = 0;
            gridY = 0;

            string name = System.IO.Path.GetFileNameWithoutExtension(path);
            if (string.IsNullOrEmpty(name) || !name.StartsWith("map_", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string[] parts = name.Split('_');
            if (parts.Length != 4 ||
                !int.TryParse(parts[1], out level) ||
                !int.TryParse(parts[2], System.Globalization.NumberStyles.HexNumber, null, out int xValue) ||
                !int.TryParse(parts[3], System.Globalization.NumberStyles.HexNumber, null, out int yValue))
            {
                return false;
            }

            if (level < 0 || level > Afs2Grid.MaxLevel)
            {
                return false;
            }

            int scale = 65536 >> level;
            gridX = (int)Math.Round((double)xValue / scale);
            gridY = (int)Math.Round((double)yValue / scale);

            int maxIndex = (1 << level) - 1;
            gridX = Math.Max(0, Math.Min(maxIndex, gridX));
            gridY = Math.Max(0, Math.Min(maxIndex, gridY));
            return true;
        }

        private static void AddTile(List<Afs2Tile> tiles, HashSet<long> seen, int level, int gx, int gy)
        {
            long key = ((long)level << 40) ^ ((long)gx << 20) ^ (uint)gy;
            if (!seen.Add(key))
            {
                return;
            }

            tiles.Add(new Afs2Tile
            {
                Level = level,
                GridX = gx,
                GridY = gy,
                West = Afs2Grid.LonAtGridX(gx, level),
                East = Afs2Grid.LonAtGridX(gx + 1, level),
                South = Afs2Grid.LatAtGridY(gy, level),
                North = Afs2Grid.LatAtGridY(gy + 1, level)
            });
        }
    }
}
