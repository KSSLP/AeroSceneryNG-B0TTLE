using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Views;
using AeroSceneryNG.Core;

namespace AeroSceneryMobile;

/// <summary>
/// Slippy map with AFS grid-cell selection (mirrors the desktop workflow):
/// pan with one finger, pinch/+- to zoom. In 框选 mode a tap toggles one AFS grid
/// cell, a drag selects every grid cell inside the dragged rectangle, and the
/// Amap polygon search can select the cells inside a district boundary.
/// Tiles are downloaded through the same ImageryCache used by the generator.
/// </summary>
public sealed class MapView : View
{
    private const double MaxLat = 85.05112878;
    private const int TileSize = 256;
    private const int MinGridLevel = 9;
    private const int MaxGridLevel = 14;

    private readonly ImageryCache cache;
    private readonly Paint tilePaint = new Paint(PaintFlags.FilterBitmap) { FilterBitmap = true, Dither = true };
    private readonly Paint placeholderPaint = new Paint { Color = Color.ParseColor("#11151C") };
    private readonly Paint tileGridPaint = new Paint { Color = Color.ParseColor("#1B2230"), StrokeWidth = 2 };
    private readonly Paint selectionFill = new Paint { Color = Color.ParseColor("#3338BDF8") };
    private readonly Paint selectionStroke = new Paint { Color = Color.ParseColor("#FF38BDF8"), StrokeWidth = 4, AntiAlias = true };
    private readonly Paint gridLinePaint = new Paint { Color = Color.ParseColor("#50FFFFFF"), StrokeWidth = 2, AntiAlias = true };
    private readonly Paint cellFill = new Paint { Color = Color.ParseColor("#6638BDF8") };
    private readonly Paint cellStroke = new Paint { Color = Color.ParseColor("#FF38BDF8"), StrokeWidth = 3, AntiAlias = true };
    private readonly Paint dragFill = new Paint { Color = Color.ParseColor("#3338BDF8") };
    private readonly Paint dragStroke = new Paint { Color = Color.ParseColor("#FF38BDF8"), StrokeWidth = 4, AntiAlias = true };
    private readonly Paint smallTextPaint = new Paint { Color = Color.ParseColor("#D5DCE8"), AntiAlias = true };
    private readonly Dictionary<string, Bitmap> tiles = new Dictionary<string, Bitmap>();
    private readonly HashSet<string> loading = new HashSet<string>();
    private readonly SemaphoreSlim slots = new SemaphoreSlim(6, 6);
    private readonly ScaleGestureDetector scaleDetector;
    private readonly Handler tickHandler = new Handler(Looper.MainLooper);
    private bool tickQueued;

    private MapSource source;
    private double centerLat = 39.9042;
    private double centerLon = 116.4074;
    private int zoom = 10;
    private int gridLevel = 12;
    private bool selectMode;
    private bool panning;
    private bool moved;
    private float lastX, lastY;
    private float startX, startY;
    private RectF dragRect;
    private GeoBounds selection;
    private readonly HashSet<SelectionCell> selectionCells = new HashSet<SelectionCell>();
    private float pinchAccum = 1f;

    public event Action<GeoBounds> SelectionChanged;

    public MapView(Context context, ImageryCache cache) : base(context)
    {
        this.cache = cache;
        Focusable = true;
        Clickable = true;
        SetBackgroundColor(Color.ParseColor("#0B0E13"));
        // Software canvas is the most reliable path for many small bitmaps on all OEM GPUs.
        SetLayerType(LayerType.Software, null);
        smallTextPaint.TextSize = 11.5f * Resources.DisplayMetrics.ScaledDensity;
        smallTextPaint.SetShadowLayer(3f * Resources.DisplayMetrics.Density, 0, 1f * Resources.DisplayMetrics.Density, Color.ParseColor("#CC000000"));
        selectionStroke.SetStyle(Paint.Style.Stroke);
        tileGridPaint.SetStyle(Paint.Style.Stroke);
        cellStroke.SetStyle(Paint.Style.Stroke);
        gridLinePaint.SetStyle(Paint.Style.Stroke);
        dragStroke.SetStyle(Paint.Style.Stroke);
        scaleDetector = new ScaleGestureDetector(context, new ScaleListener(this));
    }

    public MapSource Source
    {
        get => source;
        set
        {
            source = value;
            tiles.Clear();
            lock (loading) loading.Clear();
            Invalidate();
        }
    }

    public int Zoom => zoom;

    /// <summary>Union of the selected AFS grid cells (invalid when none are selected).</summary>
    public GeoBounds Selection => selection;

    public int GridLevel => gridLevel;

    public int SelectedCellCount => selectionCells.Count;

    public IReadOnlyCollection<SelectionCell> SelectedCells => selectionCells;

    public void SetView(double lat, double lon, int z)
    {
        centerLat = Math.Clamp(lat, -MaxLat, MaxLat);
        centerLon = ClampLon(lon);
        zoom = Math.Clamp(z, 3, 18);
        Invalidate();
    }

    public void SetSelectMode(bool enabled)
    {
        selectMode = enabled;
        dragRect = null;
        Invalidate();
    }

    public void SetGridLevel(int level)
    {
        gridLevel = Math.Clamp(level, MinGridLevel, MaxGridLevel);
        Invalidate();
    }

    public void ClearSelection()
    {
        selectionCells.Clear();
        selection = default;
        dragRect = null;
        SelectionChanged?.Invoke(default);
        Invalidate();
    }

    /// <summary>Tap toggle: add or remove the AFS grid cell under a lat/lon point.</summary>
    public void ToggleCell(double latitude, double longitude)
    {
        SelectionCell cell = TileSelection.CellAt(latitude, longitude, gridLevel);
        if (!selectionCells.Remove(cell))
            selectionCells.Add(cell);
        selection = UnionOfCells(selectionCells);
        SelectionChanged?.Invoke(selection);
        Invalidate();
    }

    /// <summary>Select every grid cell whose rectangle intersects the given geo box (drag box).</summary>
    public void SelectCellsInRect(GeoBounds b)
    {
        if (!b.IsValid) return;
        foreach (SelectionCell cell in TileSelection.CellsForBounds(b.North, b.South, b.East, b.West, gridLevel))
            selectionCells.Add(cell);
        selection = UnionOfCells(selectionCells);
        SelectionChanged?.Invoke(selection);
        Invalidate();
    }

    /// <summary>Select the grid cells hit by a boundary polygon (Amap district polyline).</summary>
    public void SelectCellsInPolygon(List<(double Lon, double Lat)> polygon)
    {
        if (polygon == null || polygon.Count < 3)
        {
            SelectionChanged?.Invoke(selection);
            return;
        }

        double minLon = double.MaxValue, maxLon = double.MinValue;
        double minLat = double.MaxValue, maxLat = double.MinValue;
        foreach (var (lon, lat) in polygon)
        {
            minLon = Math.Min(minLon, lon);
            maxLon = Math.Max(maxLon, lon);
            minLat = Math.Min(minLat, lat);
            maxLat = Math.Max(maxLat, lat);
        }

        int minGridX = Afs2Grid.TileX(minLon, gridLevel);
        int maxGridX = Afs2Grid.TileX(maxLon, gridLevel);
        int minGridY = Afs2Grid.TileY(minLat, gridLevel);
        int maxGridY = Afs2Grid.TileY(maxLat, gridLevel);

        for (int gx = minGridX; gx <= maxGridX; gx++)
        {
            for (int gy = minGridY; gy <= maxGridY; gy++)
            {
                double lonWest = Afs2Grid.LonAtGridX(gx, gridLevel);
                double lonEast = Afs2Grid.LonAtGridX(gx + 1, gridLevel);
                double latNorth = Afs2Grid.LatAtGridY(gy, gridLevel);
                double latSouth = Afs2Grid.LatAtGridY(gy + 1, gridLevel);
                double centerLon = (lonWest + lonEast) / 2;
                double centerLat = (latNorth + latSouth) / 2;

                // Same hit test as the desktop: centre, four corners and four edge midpoints.
                bool hit = IsPointInPolygon(centerLon, centerLat, polygon) ||
                           IsPointInPolygon(lonWest, latNorth, polygon) ||
                           IsPointInPolygon(lonEast, latNorth, polygon) ||
                           IsPointInPolygon(lonWest, latSouth, polygon) ||
                           IsPointInPolygon(lonEast, latSouth, polygon) ||
                           IsPointInPolygon(centerLon, latNorth, polygon) ||
                           IsPointInPolygon(centerLon, latSouth, polygon) ||
                           IsPointInPolygon(lonWest, centerLat, polygon) ||
                           IsPointInPolygon(lonEast, centerLat, polygon);

                if (hit)
                    selectionCells.Add(TileSelection.CellAt(centerLat, centerLon, gridLevel));
            }
        }

        selection = UnionOfCells(selectionCells);
        SelectionChanged?.Invoke(selection);
        Invalidate();
    }

    /// <summary>Replace the whole selection with a set of cells (city search results).</summary>
    public void SetSelectionCells(IEnumerable<SelectionCell> cells)
    {
        selectionCells.Clear();
        if (cells != null)
        {
            foreach (SelectionCell cell in cells) selectionCells.Add(cell);
        }
        selection = UnionOfCells(selectionCells);
        SelectionChanged?.Invoke(selection);
        Invalidate();
    }

    private static bool IsPointInPolygon(double lon, double lat, List<(double Lon, double Lat)> polygon)
    {
        bool inside = false;
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
        {
            if (((polygon[i].Lat > lat) != (polygon[j].Lat > lat)) &&
                (lon < (polygon[j].Lon - polygon[i].Lon) * (lat - polygon[i].Lat) / (polygon[j].Lat - polygon[i].Lat) + polygon[i].Lon))
            {
                inside = !inside;
            }
        }
        return inside;
    }

    private static GeoBounds UnionOfCells(IEnumerable<SelectionCell> cells)
    {
        bool any = false;
        double north = -90, south = 90, east = -180, west = 180;
        foreach (SelectionCell cell in cells)
        {
            any = true;
            north = Math.Max(north, cell.North);
            south = Math.Min(south, cell.South);
            east = Math.Max(east, cell.East);
            west = Math.Min(west, cell.West);
        }
        return any ? new GeoBounds(north, south, east, west) : default;
    }

    public void ZoomBy(int delta)
    {
        zoom = Math.Clamp(zoom + delta, 3, 18);
        Invalidate();
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        canvas.DrawColor(Color.ParseColor("#0B0E13"));
        if (Width <= 0 || Height <= 0 || source == null) return;

        DrawTiles(canvas);
        DrawGrid(canvas);
        DrawSelectedCells(canvas);

        RectF rect = dragRect;
        if (rect != null && rect.Width() > 1 && rect.Height() > 1)
        {
            canvas.DrawRect(rect, dragFill);
            canvas.DrawRect(rect, dragStroke);
        }

        int pad = (int)Math.Round(12 * Resources.DisplayMetrics.Density);
        float baseline = Height - pad;
        string label = "Z" + zoom + (selectMode ? " · 框选模式" : " · 拖动平移");
        canvas.DrawText(label, pad, baseline, smallTextPaint);

        // 标注当前图源；窄屏时优先保证缩放/模式提示完整显示。
        string credit = source.Name ?? "";
        float labelEnd = pad + smallTextPaint.MeasureText(label);
        if (credit.Length > 0 && labelEnd + pad + smallTextPaint.MeasureText(credit) <= Width)
            canvas.DrawText(credit, Width - pad - smallTextPaint.MeasureText(credit), baseline, smallTextPaint);
    }

    private void DrawTiles(Canvas canvas)
    {
        double total = TileSize * Math.Pow(2, zoom);
        double worldX = LonToX(centerLon, total);
        double worldY = LatToY(centerLat, total);
        double originX = worldX - Width / 2.0;
        double originY = worldY - Height / 2.0;

        int firstX = (int)Math.Floor(originX / TileSize);
        int lastX = (int)Math.Floor((originX + Width) / TileSize);
        int firstY = (int)Math.Floor(originY / TileSize);
        int lastY = (int)Math.Floor((originY + Height) / TileSize);
        int maxTile = (1 << zoom) - 1;

        for (int ty = firstY; ty <= lastY; ty++)
        {
            for (int tx = firstX; tx <= lastX; tx++)
            {
                float left = (float)(tx * TileSize - originX);
                float top = (float)(ty * TileSize - originY);
                var dest = new RectF(left, top, left + TileSize, top + TileSize);
                if (tx < 0 || ty < 0 || tx > maxTile || ty > maxTile)
                {
                    canvas.DrawRect(dest, placeholderPaint);
                    continue;
                }

                string key = source.Id + "/" + zoom + "/" + tx + "/" + ty;
                if (tiles.TryGetValue(key, out Bitmap bmp) && bmp != null && !bmp.IsRecycled)
                {
                    canvas.DrawBitmap(bmp, new Rect(0, 0, bmp.Width, bmp.Height), dest, tilePaint);
                }
                else
                {
                    canvas.DrawRect(dest, placeholderPaint);
                    RequestTile(tx, ty);
                    EnsureTick();
                }
                canvas.DrawRect(dest, tileGridPaint);
            }
        }
    }

    private void DrawGrid(Canvas canvas)
    {
        double total = TileSize * Math.Pow(2, zoom);
        double originX = LonToX(centerLon, total) - Width / 2.0;
        double originY = LatToY(centerLat, total) - Height / 2.0;
        double west = XToLon(originX, total);
        double east = XToLon(originX + Width, total);
        double north = YToLat(originY, total);
        double south = YToLat(originY + Height, total);

        int gx0 = Afs2Grid.TileX(west, gridLevel);
        int gx1 = Afs2Grid.TileX(east, gridLevel);
        int gy0 = Afs2Grid.TileY(south, gridLevel);
        int gy1 = Afs2Grid.TileY(north, gridLevel);
        int max = (1 << gridLevel) - 1;

        double cellWidth = Math.Abs(LonToX(Afs2Grid.LonAtGridX(Math.Max(0, gx0) + 1, gridLevel), total) - LonToX(Afs2Grid.LonAtGridX(Math.Max(0, gx0), gridLevel), total));
        if (cellWidth < 26.0) return;

        for (int gx = Math.Max(0, gx0); gx <= Math.Min(max, gx1 + 1); gx++)
        {
            double lon = Afs2Grid.LonAtGridX(gx, gridLevel);
            float x = (float)(LonToX(lon, total) - originX);
            canvas.DrawLine(x, 0, x, Height, gridLinePaint);
        }
        for (int gy = Math.Max(0, gy0); gy <= Math.Min(max, gy1 + 1); gy++)
        {
            double lat = Afs2Grid.LatAtGridY(gy, gridLevel);
            float y = (float)(LatToY(lat, total) - originY);
            canvas.DrawLine(0, y, Width, y, gridLinePaint);
        }
    }

    private void DrawSelectedCells(Canvas canvas)
    {
        if (selectionCells.Count == 0) return;
        double total = TileSize * Math.Pow(2, zoom);
        double originX = LonToX(centerLon, total) - Width / 2.0;
        double originY = LatToY(centerLat, total) - Height / 2.0;

        foreach (SelectionCell cell in selectionCells)
        {
            float left = (float)(LonToX(cell.West, total) - originX);
            float right = (float)(LonToX(cell.East, total) - originX);
            float top = (float)(LatToY(cell.North, total) - originY);
            float bottom = (float)(LatToY(cell.South, total) - originY);
            var rect = new RectF(left, top, right, bottom);
            if (right < 0 || bottom < 0 || left > Width || top > Height) continue;
            canvas.DrawRect(rect, cellFill);
            canvas.DrawRect(rect, cellStroke);
        }
    }

    private void EnsureTick()
    {
        if (tickQueued) return;
        tickQueued = true;
        tickHandler.PostDelayed(() =>
        {
            tickQueued = false;
            Invalidate();
        }, 1200);
    }

    protected override void OnDetachedFromWindow()
    {
        tickHandler.RemoveCallbacksAndMessages(null);
        base.OnDetachedFromWindow();
    }

    private void RequestTile(int x, int y)
    {
        if (source == null) return;
        MapSource src = source;
        string key = src.Id + "/" + zoom + "/" + x + "/" + y;
        lock (loading)
        {
            if (loading.Contains(key)) return;
            loading.Add(key);
        }
        Android.Util.Log.Info("AeroSceneryMap", "request " + key);
        _ = LoadTileAsync(key, src, x, y, zoom);
    }

    private async Task LoadTileAsync(string key, MapSource src, int x, int y, int z)
    {
        await slots.WaitAsync().ConfigureAwait(false);
        try
        {
            Android.Util.Log.Info("AeroSceneryMap", "begin " + key);
            byte[] bytes = await cache.GetTileBytesAsync(src, z, x, y, CancellationToken.None).ConfigureAwait(false);
            Android.Util.Log.Info("AeroSceneryMap", "bytes " + key + " = " + (bytes?.Length ?? -1));
            if (bytes == null || bytes.Length < 100) return;
            var options = new BitmapFactory.Options
            {
                InPreferredConfig = Bitmap.Config.Argb8888,
                InSampleSize = 1
            };
            Bitmap bmp = BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, options);
            if (bmp == null) return;
            Post(() =>
            {
                tiles[key] = bmp;
                Invalidate();
            });
        }
        catch (Exception ex)
        {
            Android.Util.Log.Warn("AeroSceneryMap", "tile " + z + "/" + x + "/" + y + " failed: " + ex);
        }
        finally
        {
            lock (loading) loading.Remove(key);
            slots.Release();
        }
    }

    public override bool OnTouchEvent(MotionEvent e)
    {
        scaleDetector.OnTouchEvent(e);
        if (scaleDetector.IsInProgress)
        {
            return true;
        }

        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                lastX = e.GetX();
                lastY = e.GetY();
                startX = lastX;
                startY = lastY;
                moved = false;
                if (selectMode)
                {
                    dragRect = new RectF(lastX, lastY, lastX, lastY);
                    Invalidate();
                }
                else
                {
                    panning = true;
                }
                return true;

            case MotionEventActions.Move:
                if (selectMode && dragRect != null)
                {
                    float x = e.GetX(), y = e.GetY();
                    if (Math.Abs(x - startX) > 8 || Math.Abs(y - startY) > 8) moved = true;
                    if (moved)
                    {
                        dragRect.Set(Math.Min(startX, x), Math.Min(startY, y), Math.Max(startX, x), Math.Max(startY, y));
                        Invalidate();
                    }
                    return true;
                }
                if (panning)
                {
                    float dx = e.GetX() - lastX;
                    float dy = e.GetY() - lastY;
                    lastX = e.GetX();
                    lastY = e.GetY();
                    PanBy(dx, dy);
                    return true;
                }
                break;

            case MotionEventActions.Up:
                if (selectMode && dragRect != null)
                {
                    if (moved && dragRect.Width() > 16 && dragRect.Height() > 16)
                    {
                        // Drag: select every grid cell intersecting the rectangle.
                        GeoBounds b = ScreenRectToGeo(dragRect);
                        if (b.IsValid) SelectCellsInRect(b);
                    }
                    else
                    {
                        // Tap: toggle the single grid cell under the finger.
                        ScreenToGeo(startX, startY, out double cellLat, out double cellLon);
                        ToggleCell(cellLat, cellLon);
                    }
                    dragRect = null;
                    Invalidate();
                    return true;
                }
                panning = false;
                return true;

            case MotionEventActions.Cancel:
                dragRect = null;
                panning = false;
                Invalidate();
                return true;
        }
        return base.OnTouchEvent(e);
    }

    private void PanBy(float dx, float dy)
    {
        double total = TileSize * Math.Pow(2, zoom);
        double x = LonToX(centerLon, total) - dx;
        double y = LatToY(centerLat, total) - dy;
        centerLon = XToLon(x, total);
        centerLat = YToLat(y, total);
        Invalidate();
    }

    private GeoBounds ScreenRectToGeo(RectF rect)
    {
        double total = TileSize * Math.Pow(2, zoom);
        double originX = LonToX(centerLon, total) - Width / 2.0;
        double originY = LatToY(centerLat, total) - Height / 2.0;
        double left = originX + rect.Left;
        double right = originX + rect.Right;
        double top = originY + rect.Top;
        double bottom = originY + rect.Bottom;
        return new GeoBounds(YToLat(top, total), YToLat(bottom, total), XToLon(right, total), XToLon(left, total));
    }

    private void ScreenToGeo(float sx, float sy, out double lat, out double lon)
    {
        double total = TileSize * Math.Pow(2, zoom);
        double originX = LonToX(centerLon, total) - Width / 2.0;
        double originY = LatToY(centerLat, total) - Height / 2.0;
        lon = XToLon(originX + sx, total);
        lat = YToLat(originY + sy, total);
    }

    private static double LonToX(double lon, double total) => (lon + 180.0) / 360.0 * total;

    private static double XToLon(double x, double total) => x / total * 360.0 - 180.0;

    private static double LatToY(double lat, double total)
    {
        lat = Math.Clamp(lat, -MaxLat, MaxLat);
        double rad = lat * Math.PI / 180.0;
        return (1.0 - Math.Log(Math.Tan(rad) + 1.0 / Math.Cos(rad)) / Math.PI) / 2.0 * total;
    }

    private static double YToLat(double y, double total)
    {
        double n = Math.PI - 2.0 * Math.PI * y / total;
        return Math.Atan(Math.Sinh(n)) * 180.0 / Math.PI;
    }

    private static double ClampLon(double lon)
    {
        while (lon > 180) lon -= 360;
        while (lon < -180) lon += 360;
        return lon;
    }

    private sealed class ScaleListener : ScaleGestureDetector.SimpleOnScaleGestureListener
    {
        private readonly MapView owner;
        public ScaleListener(MapView owner) { this.owner = owner; }

        public override bool OnScale(ScaleGestureDetector detector)
        {
            owner.pinchAccum *= detector.ScaleFactor;
            if (owner.pinchAccum > 1.35f)
            {
                owner.ZoomBy(1);
                owner.pinchAccum = 1f;
            }
            else if (owner.pinchAccum < 0.74f)
            {
                owner.ZoomBy(-1);
                owner.pinchAccum = 1f;
            }
            return true;
        }
    }
}
