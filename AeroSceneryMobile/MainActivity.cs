using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using ColorStateList = Android.Content.Res.ColorStateList;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Views;
using Android.Widget;
using IOPath = System.IO.Path;
using AndroidX.Core.Content;
using AeroSceneryNG.Core;
using AeroSceneryNG.Ttc;

namespace AeroSceneryMobile;

[Activity(Label = "AeroScenery NG", MainLauncher = true, Theme = "@android:style/Theme.Material.NoActionBar", ScreenOrientation = Android.Content.PM.ScreenOrientation.Portrait)]
public class MainActivity : Activity
{
    private readonly Color bg = Color.ParseColor("#0B0E13");
    private readonly Color panel = Color.ParseColor("#11151C");
    private readonly Color card = Color.ParseColor("#161B24");
    private readonly Color subtle = Color.ParseColor("#1B2230");
    private readonly Color border = Color.ParseColor("#232A36");
    private readonly Color text = Color.ParseColor("#E6E9EF");
    private readonly Color muted = Color.ParseColor("#8A94A6");
    private readonly Color accent = Color.ParseColor("#38BDF8");
    private readonly Color accentDark = Color.ParseColor("#06121C");

    private ImageryCache cache;
    private ResourceUsageControl resourceUsage;
    private SeekBar resourceBar;
    private TextView resourceValueText;
    private TextView resourceDescText;
    private MapView map;
    private TextView selectionText;
    private TextView statusText;
    private ProgressBar progress;
    private Button selectButton;
    private Button startButton;
    private Button shareButton;
    private Button sourceButton;
    private Button zoomButton;
    private EditText searchInput;
    private Button searchButton;
    private Button providerButton;
    private readonly List<(int Level, CheckBox Box)> levels = new List<(int, CheckBox)>();
    private AlertDialog advancedDialog;

    private MapSource source;
    private List<MapSource> sources;
    private int sourceIndex;
    private GeoBounds bounds;
    private CancellationTokenSource cts;
    private ScenerySummary lastSummary;
    private bool running;
    private bool isSearching;
    private int cacheLimitMb = 1024;        // 0 = 不限（PC 默认 1024 MB，自动清理最旧瓦片）
    private int gridLevel = 12;              // 微调网格级别（PC 的 GridLevel，9..14）
    private bool generateBuildings;          // 建筑体块（画进影像，实验）
    private string buildingsFile = "";       // 本地建筑轮廓 JSON（可选，留空走在线下载：Overture Maps 优先，Overpass 兜底）

    // ---- 从 PC 版移植的设置 ----
    private int imageZoom = -1;              // -1 = 自动（Level + 3）
    private int searchProvider;              // 0 Photon, 1 高德, 2 uapis
    private bool saveOriginals;              // 同时保存未处理原图（PNG，24 位 RGB）
    private string sceneryName = "MobileScenery";
    private bool tuningEnabled;
    private int brightness, contrast, saturation, sharpness;
    private int redTune, greenTune, blueTune;
    private bool waterEnabled;
    private string waterColor = "#1B4F8A";
    private int waterStrength = 100;

    private ImageTuningOptions TuningOptions => new ImageTuningOptions
    {
        Enabled = tuningEnabled,
        Brightness = brightness,
        Contrast = contrast,
        Saturation = saturation,
        Sharpness = sharpness,
        Red = redTune,
        Green = greenTune,
        Blue = blueTune,
        WaterEnabled = waterEnabled,
        WaterColor = waterColor,
        WaterStrength = waterStrength
    };

    protected override void OnCreate(Bundle savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Window.SetStatusBarColor(bg);
        Window.SetNavigationBarColor(bg);
        Window.AddFlags(WindowManagerFlags.KeepScreenOn);

        LoadSettings();

        string cacheRoot = IOPath.Combine(FilesDir.AbsolutePath, "tilecache");
        cache = new ImageryCache(cacheRoot, 32);
        resourceUsage = new ResourceUsageControl(32, 0);
        cache.AttachResourceUsage(resourceUsage);
        // 全部图源（含需要密钥的天地图 / Mapbox），密钥在设置里填。
        sources = MapSources.All.ToList();
        source = sources.FirstOrDefault(s => s.Id == "esri") ?? sources[0];
        sourceIndex = sources.IndexOf(source);

        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
        root.SetBackgroundColor(bg);
        root.SetPadding(0, GetSystemDimension("status_bar_height"), 0, GetSystemDimension("navigation_bar_height"));
        SetContentView(root);

        root.AddView(BuildHeader(), new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(58)));

        var mapFrame = new FrameLayout(this);
        map = new MapView(this, cache) { Source = source };
        map.SelectionChanged += OnSelectionChanged;
        map.SetView(39.9042, 116.4074, 10);
        mapFrame.AddView(map, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        var hint = MakeText("拖拽平移 · 双指缩放 · 点“框选”后点选/拖选网格格", 11, muted);
        hint.Background = (Round(Color.ParseColor("#CC11151C"), 18));
        hint.SetPadding(Dp(12), Dp(7), Dp(12), Dp(7));
        var hintParams = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { LeftMargin = Dp(12), TopMargin = Dp(12) };
        mapFrame.AddView(hint, hintParams);

        var zoomBar = new LinearLayout(this) { Orientation = Orientation.Vertical };
        zoomBar.AddView(MakeSmallButton("+", () => map.ZoomBy(1)));
        zoomBar.AddView(MakeSmallButton("−", () => map.ZoomBy(-1)));
        var zoomParams = new FrameLayout.LayoutParams(Dp(44), ViewGroup.LayoutParams.WrapContent) { Gravity = GravityFlags.Right | GravityFlags.Bottom, RightMargin = Dp(12), BottomMargin = Dp(58) };
        mapFrame.AddView(zoomBar, zoomParams);

        root.AddView(mapFrame, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));
        root.AddView(BuildPanel(), new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        UpdateSelectionText();
        UpdateLevelsEnabled();
        UpdateSourceButtonText();
        UpdateZoomButtonText();
        UpdateResourceTexts();
    }

    private View BuildHeader()
    {
        var header = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        header.SetGravity(GravityFlags.CenterVertical);
        header.SetPadding(Dp(16), 0, Dp(12), 0);
        header.SetBackgroundColor(bg);

        var logo = MakeText("A", 18, accentDark);
        logo.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        logo.Gravity = GravityFlags.Center;
        logo.Background = RoundGradient(accent, Color.ParseColor("#22D3EE"), 10);
        header.AddView(logo, new LinearLayout.LayoutParams(Dp(34), Dp(34)));

        var titleStack = new LinearLayout(this) { Orientation = Orientation.Vertical };
        titleStack.SetPadding(Dp(10), 0, 0, 0);
        var title = MakeText("AeroScenery NG", 16, text);
        title.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        titleStack.AddView(title);
        var subtitle = MakeText("FS Global 地景生成", 10, muted);
        subtitle.SetPadding(0, Dp(1), 0, 0);
        titleStack.AddView(subtitle);
        header.AddView(titleStack, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

        var version = MakeText("B0TTLE-20270101.2", 10, muted);
        version.Background = Round(card, 8, false);
        version.SetPadding(Dp(7), Dp(3), Dp(7), Dp(3));
        var vp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = Dp(6) };
        header.AddView(version, vp);

        var settingsBtn = MakeSmallButton("⚙", ShowSettingsDialog);
        settingsBtn.SetTextColor(accent);
        settingsBtn.ContentDescription = "设置";
        header.AddView(settingsBtn);
        return header;
    }

    private View BuildPanel()
    {
        var panelLayout = new LinearLayout(this) { Orientation = Orientation.Vertical };
        panelLayout.SetPadding(Dp(16), Dp(8), Dp(16), Dp(12));
        panelLayout.Background = RoundTop(panel, 22);
        panelLayout.Elevation = Dp(8);

        var handle = new View(this);
        handle.Background = Round(Color.ParseColor("#2A3444"), 2, false);
        panelLayout.AddView(handle, new LinearLayout.LayoutParams(Dp(40), Dp(4))
        {
            Gravity = GravityFlags.CenterHorizontal,
            BottomMargin = Dp(8)
        });

        var row1 = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        row1.SetGravity(GravityFlags.CenterVertical);
        sourceButton = MakeButton(source.Name, false);
        sourceButton.Gravity = GravityFlags.Left | GravityFlags.CenterVertical;
        sourceButton.Click += (s, e) => CycleSource();
        row1.AddView(sourceButton, new LinearLayout.LayoutParams(0, Dp(42), 1f));
        var target = MakeText("手机 FSG · L14", 11, muted);
        target.Gravity = GravityFlags.CenterVertical | GravityFlags.Right;
        var tp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(42)) { LeftMargin = Dp(8) };
        row1.AddView(target, tp);

        var advancedButton = MakeButton("高级", false);
        advancedButton.Click += (s, e) => ShowAdvancedDialog();
        row1.AddView(advancedButton, new LinearLayout.LayoutParams(Dp(56), Dp(42)) { LeftMargin = Dp(6) });
        panelLayout.AddView(row1);

        // ---- 城市搜索（PC 已内置：Photon / uapis / 高德边界自动框选）----
        var searchRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        searchRow.SetGravity(GravityFlags.CenterVertical);
        searchInput = new EditText(this) { Hint = "搜索城市或地区", TextSize = 12 };
        searchInput.SetTextColor(text);
        searchInput.SetHintTextColor(muted);
        searchInput.Background = Round(subtle, 10);
        searchInput.SetPadding(Dp(11), 0, Dp(11), 0);
        searchInput.SetSingleLine(true);
        searchRow.AddView(searchInput, new LinearLayout.LayoutParams(0, Dp(40), 1f));

        providerButton = MakeButton(ProviderName(searchProvider), false);
        providerButton.Click += (s, e) =>
        {
            searchProvider = (searchProvider + 1) % 3;
            providerButton.Text = ProviderName(searchProvider);
            statusText.Text = "搜索服务：" + ProviderName(searchProvider);
        };
        var pb = new LinearLayout.LayoutParams(Dp(68), Dp(40)) { LeftMargin = Dp(6) };
        searchRow.AddView(providerButton, pb);

        searchButton = MakeButton("搜索", true);
        searchButton.Click += async (s, e) => await SearchCityAsync();
        var sb2 = new LinearLayout.LayoutParams(Dp(58), Dp(40)) { LeftMargin = Dp(6) };
        searchRow.AddView(searchButton, sb2);
        panelLayout.AddView(searchRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = Dp(8) });

        var selectionCard = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        selectionCard.SetGravity(GravityFlags.CenterVertical);
        selectionCard.SetPadding(Dp(10), Dp(5), Dp(6), Dp(5));
        selectionCard.Background = Round(subtle, 12);
        selectionText = MakeText("尚未选择区域", 11, muted);
        selectionText.Gravity = GravityFlags.CenterVertical;
        selectionCard.AddView(selectionText, new LinearLayout.LayoutParams(0, Dp(56), 1f));

        selectButton = MakeButton("框选", false);
        selectButton.Click += (s, e) => ToggleSelect();
        selectionCard.AddView(selectButton, new LinearLayout.LayoutParams(Dp(60), Dp(38)));

        var clear = MakeButton("清除", false);
        clear.Click += (s, e) =>
        {
            bounds = default;
            map.ClearSelection();
            UpdateSelectionText();
        };
        var cp = new LinearLayout.LayoutParams(Dp(60), Dp(38)) { LeftMargin = Dp(6) };
        selectionCard.AddView(clear, cp);
        panelLayout.AddView(selectionCard, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = Dp(8) });

        var levelHeader = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        levelHeader.SetGravity(GravityFlags.CenterVertical);
        levelHeader.AddView(MakeText("输出级别", 11, muted), new LinearLayout.LayoutParams(0, Dp(20), 1f));
        levelHeader.AddView(MakeText("L9 – L14", 10, muted));
        panelLayout.AddView(levelHeader, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = Dp(10) });

        var levelScroll = new HorizontalScrollView(this) { HorizontalScrollBarEnabled = false };
        var levelRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        levelRow.SetPadding(0, Dp(4), 0, Dp(2));
        for (int level = 9; level <= 14; level++)
        {
            var box = new CheckBox(this) { Text = "L" + level, TextSize = 12 };
            box.SetTextColor(new ColorStateList(
                new[] { new[] { Android.Resource.Attribute.StateChecked }, Array.Empty<int>() },
                new[] { accent.ToArgb(), text.ToArgb() }));
            box.Background = LevelChipBackground();
            box.SetButtonDrawable((Drawable)null);
            box.Gravity = GravityFlags.Center;
            box.SetSingleLine(true);
            box.SetPadding(Dp(12), 0, Dp(12), 0);
            box.Checked = level >= 12 && level <= 14;
            box.CheckedChange += (s, e) => UpdateSelectionText();
            var lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(34)) { RightMargin = Dp(6) };
            levelRow.AddView(box, lp);
            levels.Add((level, box));
        }
        levelScroll.AddView(levelRow);
        panelLayout.AddView(levelScroll);

        progress = new ProgressBar(this, null, Android.Resource.Attribute.ProgressBarStyleHorizontal) { Max = 1000, Progress = 0 };
        progress.ProgressTintList = ColorStateList.ValueOf(accent);
        progress.ProgressBackgroundTintList = ColorStateList.ValueOf(Color.ParseColor("#263141"));
        panelLayout.AddView(progress, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(4)) { TopMargin = Dp(8) });

        statusText = MakeText("选择一个区域，勾选输出级别，然后开始生成。", 11, muted);
        statusText.SetPadding(0, Dp(5), 0, Dp(6));
        statusText.SetMinHeight(Dp(32));
        panelLayout.AddView(statusText);

        var actionRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        startButton = MakeButton("开始生成", true);
        startButton.Enabled = false;
        startButton.Click += async (s, e) => await OnStartOrCancelAsync();
        actionRow.AddView(startButton, new LinearLayout.LayoutParams(0, Dp(46), 1f));

        shareButton = MakeButton("分享 TME", false);
        shareButton.Visibility = ViewStates.Gone;
        shareButton.Click += (s, e) => ShareTme();
        var sp = new LinearLayout.LayoutParams(Dp(110), Dp(46)) { LeftMargin = Dp(8) };
        actionRow.AddView(shareButton, sp);
        panelLayout.AddView(actionRow);

        return panelLayout;
    }

    private void ShowAdvancedDialog()
    {
        if (advancedDialog == null)
            advancedDialog = BuildAdvancedDialog();
        advancedDialog.Show();
    }

    private AlertDialog BuildAdvancedDialog()
    {
        var scroll = new ScrollView(this);
        scroll.SetBackgroundColor(bg);
        var container = new LinearLayout(this) { Orientation = Orientation.Vertical };
        container.SetPadding(Dp(18), Dp(6), Dp(18), Dp(8));
        container.SetBackgroundColor(bg);

        // ---- 微调网格（PC 的“降低/提高微调网格”，点按循环 9..14）----
        container.AddView(SectionLabel("微调网格"));
        var gridRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        gridRow.SetGravity(GravityFlags.CenterVertical);
        var gridLabel = MakeText("网格 L" + gridLevel + " · 点选/拖拽选格", 12, text);
        gridRow.AddView(gridLabel, new LinearLayout.LayoutParams(0, Dp(40), 1f));
        var gridMinus = MakeButton("粗", false);
        gridMinus.Click += (s, e) =>
        {
            gridLevel = Math.Max(9, gridLevel - 1);
            gridLabel.Text = "网格 L" + gridLevel + " · 点选/拖拽选格";
            map.SetGridLevel(gridLevel);
            UpdateSelectionText();
        };
        gridRow.AddView(gridMinus, new LinearLayout.LayoutParams(Dp(54), Dp(38)) { LeftMargin = Dp(6) });
        var gridPlus = MakeButton("细", false);
        gridPlus.Click += (s, e) =>
        {
            gridLevel = Math.Min(14, gridLevel + 1);
            gridLabel.Text = "网格 L" + gridLevel + " · 点选/拖拽选格";
            map.SetGridLevel(gridLevel);
            UpdateSelectionText();
        };
        gridRow.AddView(gridPlus, new LinearLayout.LayoutParams(Dp(54), Dp(38)) { LeftMargin = Dp(6) });
        container.AddView(gridRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = Dp(2) });

        // ---- 影像细节（PC 的统一 ZL 控件；-1 = 自动 Level+3）----
        container.AddView(SectionLabel("影像细节"));
        var detailRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        detailRow.SetGravity(GravityFlags.CenterVertical);
        detailRow.AddView(MakeText("统一影像细节", 12, text), new LinearLayout.LayoutParams(0, Dp(40), 1f));
        zoomButton = MakeButton(ImageZoomText(), false);
        zoomButton.Click += (s, e) =>
        {
            imageZoom = imageZoom < 0 ? 10 : (imageZoom >= 17 ? -1 : imageZoom + 1);
            zoomButton.Text = ImageZoomText();
            statusText.Text = imageZoom < 0 ? "影像细节：自动（Level + 3）" : "影像细节：统一 Z" + imageZoom;
        };
        detailRow.AddView(zoomButton, new LinearLayout.LayoutParams(Dp(64), Dp(38)) { LeftMargin = Dp(6) });
        container.AddView(detailRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = Dp(2) });
        var zipHint = MakeText("自动 = 各级 Level + 3", 10, muted);
        zipHint.SetPadding(0, Dp(3), 0, 0);
        container.AddView(zipHint);

        // ---- 资源占用滑块（运行中可实时调低，腾出设备资源做别的事）----
        container.AddView(SectionLabel("系统资源"));
        var resourceRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        resourceRow.SetGravity(GravityFlags.CenterVertical);
        resourceRow.AddView(MakeText("资源占用", 12, text), new LinearLayout.LayoutParams(Dp(68), ViewGroup.LayoutParams.WrapContent));
        resourceBar = new SeekBar(this) { Max = ResourceUsageControl.Steps, Progress = resourceUsage.Step };
        resourceBar.ProgressTintList = ColorStateList.ValueOf(accent);
        resourceBar.ThumbTintList = ColorStateList.ValueOf(accent);
        resourceBar.ProgressBackgroundTintList = ColorStateList.ValueOf(Color.ParseColor("#263141"));
        resourceBar.ProgressChanged += (s, e) =>
        {
            if (!e.FromUser) return;
            resourceUsage.SetStep(e.Progress);
            UpdateResourceTexts();
            statusText.Text = "资源占用：" + ResourceUsageControl.Label(e.Progress);
        };
        resourceRow.AddView(resourceBar, new LinearLayout.LayoutParams(0, Dp(38), 1f) { LeftMargin = Dp(4), RightMargin = Dp(4) });
        resourceValueText = MakeText(ResourceUsageControl.Label(resourceUsage.Step), 11, accent);
        resourceValueText.Gravity = GravityFlags.CenterVertical | GravityFlags.Right;
        resourceRow.AddView(resourceValueText, new LinearLayout.LayoutParams(Dp(68), ViewGroup.LayoutParams.WrapContent));
        container.AddView(resourceRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = Dp(2) });
        resourceDescText = MakeText(ResourceUsageControl.Description(resourceUsage.Step), 10, muted);
        resourceDescText.SetPadding(0, Dp(2), 0, 0);
        container.AddView(resourceDescText, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        scroll.AddView(container);
        return new AlertDialog.Builder(this)
            .SetTitle("高级选项")
            .SetView(scroll)
            .SetPositiveButton("完成", (s, e) => { })
            .Create();
    }

    private static string ProviderName(int provider) => provider switch
    {
        1 => "高德",
        2 => "uapis",
        _ => "Photon"
    };

    private string ImageZoomText() => imageZoom < 0 ? "自动" : "Z" + imageZoom;

    private void UpdateSourceButtonText() => sourceButton.Text = source.Name + (source.RequiresKey ? " ⚠" : "");

    private void UpdateZoomButtonText()
    {
        if (zoomButton != null) zoomButton.Text = ImageZoomText();
    }

    private void UpdateResourceTexts()
    {
        if (resourceUsage == null || resourceValueText == null || resourceDescText == null) return;
        resourceValueText.Text = ResourceUsageControl.Label(resourceUsage.Step);
        resourceDescText.Text = ResourceUsageControl.Description(resourceUsage.Step);
    }

    private void CycleSource()
    {
        if (running) return;
        sourceIndex = (sourceIndex + 1) % sources.Count;
        source = sources[sourceIndex];
        UpdateSourceButtonText();
        map.Source = source;
        statusText.Text = "图源：" + source.Name + " · " + source.Description;
        if (source.RequiresKey)
            statusText.Text += "\n需要密钥，请在设置（⚙）中填写后才会返回真实影像。";
    }

    private void ToggleSelect()
    {
        bool next = selectButton.Text != "取消框选";
        map.SetSelectMode(next);
        selectButton.Text = next ? "取消框选" : "框选";
        selectButton.SetTextColor(next ? accent : text);
    }

    private void OnSelectionChanged(GeoBounds b)
    {
        bounds = b;
        RunOnUiThread(() =>
        {
            UpdateSelectionText();
            if (selectButton.Text == "取消框选")
            {
                selectButton.Text = "框选";
                map.SetSelectMode(false);
            }
        });
    }

    private void UpdateSelectionText()
    {
        if (map.SelectedCellCount == 0)
        {
            selectionText.Text = "尚未选择区域";
            startButton.Enabled = false;
            return;
        }

        var selectedLevels = levels.Where(x => x.Box.Checked).Select(x => x.Level).ToList();
        int count = TileSelection.Count(map.SelectedCells, selectedLevels);
        double metresPerPixel = 0;
        foreach (int level in selectedLevels)
            metresPerPixel = Math.Max(metresPerPixel, Afs2Grid.MetresPerPixel(level, bounds.CenterLat));

        selectionText.Text = string.Format("网格 L{0} · {1} 格\n{2} 个 AFS 瓦片 · {3:F1} m/px · 约 {4:F1} MB",
            map.GridLevel, map.SelectedCellCount, count, metresPerPixel, count * 0.33);
        startButton.Enabled = running || count > 0;
    }

    private void UpdateLevelsEnabled()
    {
        foreach (var (level, box) in levels)
        {
            box.Enabled = level <= 14;
            if (level > 14) box.Checked = false;
        }
    }

    // ------------------------------------------------------------------ 城市搜索（移植自 PC）
    private async Task SearchCityAsync()
    {
        if (running || isSearching) return;
        string query = searchInput.Text == null ? "" : searchInput.Text.Trim();
        if (query.Length == 0)
        {
            statusText.Text = "请输入城市名。";
            return;
        }

        isSearching = true;
        searchButton.Enabled = false;
        statusText.Text = string.Format("正在搜索 {0} …", query);

        try
        {
            double centerLat = 0, centerLon = 0;
            List<(double Lon, double Lat)> polygon = null;

            using (var client = new HttpClient())
            {
                client.Timeout = TimeSpan.FromSeconds(15);
                client.DefaultRequestHeaders.Add("User-Agent", "AeroSceneryNG/2.34");

                if (searchProvider == 1) // 高德：真实边界多边形
                {
                    if (string.IsNullOrWhiteSpace(AmapKey()))
                    {
                        statusText.Text = "请在设置（⚙）中填写高德 API Key！";
                        return;
                    }
                    string url = $"https://restapi.amap.com/v3/config/district?keywords={Uri.EscapeDataString(query)}&subdistrict=0&extensions=all&key={Uri.EscapeDataString(AmapKey())}";
                    string json = await client.GetStringAsync(url).ConfigureAwait(false);
                    using (var doc = JsonDocument.Parse(json))
                    {
                        var root = doc.RootElement;
                        if (root.TryGetProperty("status", out var st) && st.GetString() == "1"
                            && root.TryGetProperty("districts", out var districts) && districts.GetArrayLength() > 0)
                        {
                            var district = districts[0];
                            string polyline = district.TryGetProperty("polyline", out var pl) ? pl.GetString() : null;
                            string centerStr = district.TryGetProperty("center", out var cen) ? cen.GetString() : null;
                            if (!string.IsNullOrEmpty(centerStr))
                            {
                                var c = centerStr.Split(',');
                                if (c.Length == 2)
                                {
                                    centerLon = double.Parse(c[0], System.Globalization.CultureInfo.InvariantCulture);
                                    centerLat = double.Parse(c[1], System.Globalization.CultureInfo.InvariantCulture);
                                }
                            }
                            if (!string.IsNullOrEmpty(polyline))
                            {
                                polygon = new List<(double, double)>();
                                foreach (var pair in polyline.Split(';'))
                                {
                                    var latLon = pair.Split(',');
                                    if (latLon.Length == 2)
                                    {
                                        polygon.Add((
                                            double.Parse(latLon[0], System.Globalization.CultureInfo.InvariantCulture),
                                            double.Parse(latLon[1], System.Globalization.CultureInfo.InvariantCulture)));
                                    }
                                }
                            }
                        }
                    }
                }
                else if (searchProvider == 2) // uapis
                {
                    string url = $"https://uapis.cn/api/v1/misc/district?keywords={Uri.EscapeDataString(query)}";
                    string json = await client.GetStringAsync(url).ConfigureAwait(false);
                    using (var doc = JsonDocument.Parse(json))
                    {
                        var root = doc.RootElement;
                        if (root.TryGetProperty("results", out var results) && results.GetArrayLength() > 0)
                        {
                            var center = results[0].GetProperty("center");
                            centerLat = center.GetProperty("lat").GetDouble();
                            centerLon = center.GetProperty("lng").GetDouble();
                        }
                    }
                }
                else // Photon
                {
                    string url = $"https://photon.komoot.io/api/?q={Uri.EscapeDataString(query)}&limit=1";
                    string json = await client.GetStringAsync(url).ConfigureAwait(false);
                    using (var doc = JsonDocument.Parse(json))
                    {
                        var root = doc.RootElement;
                        if (root.TryGetProperty("features", out var features) && features.GetArrayLength() > 0)
                        {
                            var coords = features[0].GetProperty("geometry").GetProperty("coordinates");
                            centerLon = coords[0].GetDouble();
                            centerLat = coords[1].GetDouble();
                        }
                    }
                }
            }

            RunOnUiThread(() =>
            {
                if (polygon != null && polygon.Count > 0)
                {
                    // 高德多边形 → 按真实边界选中相交的网格格（同 PC SelectCellsByPolygon）
                    map.SelectCellsInPolygon(polygon);
                    statusText.Text = string.Format("已按 {0} 的真实边界选中 {1} 个网格。", query, map.SelectedCellCount);
                }
                else if (Math.Abs(centerLat) > 0.01 && Math.Abs(centerLon) > 0.01)
                {
                    // 兜底：Photon / uapis → 中心 ±1.2° 矩形（同 PC）
                    ApplySearchSelection(centerLat + 1.2, centerLat - 1.2, centerLon + 1.2, centerLon - 1.2);
                    statusText.Text = string.Format("已选中 {0} 及周边区域。", query);
                }
                else
                {
                    statusText.Text = string.Format("未能获取到“{0}”的位置，请尝试更换搜索服务。", query);
                }
            });
        }
        catch (Exception ex)
        {
            RunOnUiThread(() => statusText.Text = "搜索接口连接失败：" + ex.Message);
        }
        finally
        {
            isSearching = false;
            RunOnUiThread(() => searchButton.Enabled = true);
        }
    }

    private void ApplySearchSelection(double north, double south, double east, double west)
    {
        map.SetView((north + south) / 2.0, (east + west) / 2.0, Math.Max(map.Zoom, 10));
        // 与 PC 一致：按包围盒选中相交的网格格（GridLevel 决定粒度）。
        map.SelectCellsInRect(new GeoBounds(north, south, east, west));
    }

    // ------------------------------------------------------------------ 设置对话框（密钥 / 影像处理 / 原图 PNG / 名称 / 清缓存）
    private void ShowSettingsDialog()
    {
        var scroll = new ScrollView(this);
        scroll.SetBackgroundColor(bg);
        var container = new LinearLayout(this) { Orientation = Orientation.Vertical };
        container.SetPadding(Dp(16), Dp(8), Dp(16), Dp(8));
        container.SetBackgroundColor(bg);

        var keys = AddSettingsCard(container, "密钥");
        var keysHint = MakeText("只保存在本机；需要密钥的图源和搜索服务才会使用。", 10.5f, muted);
        keysHint.SetPadding(0, 0, 0, Dp(4));
        keys.AddView(keysHint);
        var tianditu = AddEdit(keys, "天地图密钥（tianditu.gov.cn 免费注册）", TiandituKey());
        var mapbox = AddEdit(keys, "Mapbox 访问令牌（可选）", MapboxKey());
        var amap = AddEdit(keys, "高德 API Key（自动框选用）", AmapKey());

        var image = AddSettingsCard(container, "影像处理");
        var imageHint = MakeText("对每张 2048×2048 影像调色；关闭时完全保留原始影像。", 10.5f, muted);
        imageHint.SetPadding(0, 0, 0, Dp(2));
        image.AddView(imageHint);
        var tuneOn = AddCheck(image, "启用影像处理", tuningEnabled);
        var brightnessBar = AddSlider(image, "亮度", brightness, -100, 100);
        var contrastBar = AddSlider(image, "对比度", contrast, -100, 100);
        var saturationBar = AddSlider(image, "饱和度", saturation, -100, 100);
        var sharpnessBar = AddSlider(image, "锐度", sharpness, 0, 100);
        var redBar = AddSlider(image, "红通道", redTune, -100, 100);
        var greenBar = AddSlider(image, "绿通道", greenTune, -100, 100);
        var blueBar = AddSlider(image, "蓝通道", blueTune, -100, 100);
        var waterOn = AddCheck(image, "水面颜色统一（近似，会误判蓝色屋顶）", waterEnabled);
        var waterColorEdit = AddEdit(image, "水面目标颜色 #RRGGBB", waterColor);
        var waterStrengthBar = AddSlider(image, "水面统一强度", waterStrength, 0, 100);

        var buildings = AddSettingsCard(container, "建筑体块（Overture / OSM，实验）");
        var buildingsOn = AddCheck(buildings, "把建筑体块画进影像（近似 2.5D，非高程）", generateBuildings);
        var buildingsFileEdit = AddEdit(buildings, "本地建筑轮廓 JSON（留空则在线下载）", buildingsFile);
        var chooseBuildings = MakeButton("选择文件", false);
        chooseBuildings.Click += (s, e) => PickBuildingsFile(buildingsFileEdit);
        buildings.AddView(chooseBuildings, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(40)) { TopMargin = Dp(4) });

        var output = AddSettingsCard(container, "附加输出与缓存");
        var saveOriginalsCheck = AddCheck(output, "同时保存未处理原图（PNG，24 位 RGB）", saveOriginals);
        var nameEdit = AddEdit(output, "地景名称", sceneryName);
        var cacheRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        cacheRow.SetGravity(GravityFlags.CenterVertical);
        var cacheText = MakeText(string.Format("缓存：{0:F0} MB（上限 {1} MB）", cache.CacheSizeBytes() / 1048576.0, cacheLimitMb <= 0 ? "不限" : cacheLimitMb.ToString()), 11, muted);
        var clearCache = MakeButton("清空缓存", false);
        clearCache.Click += (s, e) =>
        {
            cache.ClearDiskCache();
            cacheText.Text = string.Format("缓存：0 MB（上限 {0} MB）", cacheLimitMb <= 0 ? "不限" : cacheLimitMb.ToString());
        };
        cacheRow.AddView(cacheText, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        cacheRow.AddView(clearCache, new LinearLayout.LayoutParams(Dp(96), Dp(40)));
        output.AddView(cacheRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = Dp(6), BottomMargin = Dp(4) });

        var limitEdit = AddEdit(output, "缓存上限（MB，0 = 不限，超过自动清理最旧瓦片）", cacheLimitMb.ToString());

        scroll.AddView(container);

        var dialog = new AlertDialog.Builder(this)
            .SetTitle("设置")
            .SetView(scroll)
            .SetPositiveButton("保存", (s, e) =>
            {
                SetKeyValues(tianditu.Text.Trim(), mapbox.Text.Trim(), amap.Text.Trim());
                tuningEnabled = tuneOn.Checked;
                brightness = brightnessBar.Progress - 100;
                contrast = contrastBar.Progress - 100;
                saturation = saturationBar.Progress - 100;
                sharpness = sharpnessBar.Progress;
                redTune = redBar.Progress - 100;
                greenTune = greenBar.Progress - 100;
                blueTune = blueBar.Progress - 100;
                waterEnabled = waterOn.Checked;
                waterColor = string.IsNullOrWhiteSpace(waterColorEdit.Text) ? "#1B4F8A" : waterColorEdit.Text.Trim();
                waterStrength = waterStrengthBar.Progress;
                saveOriginals = saveOriginalsCheck.Checked;
                generateBuildings = buildingsOn.Checked;
                buildingsFile = buildingsFileEdit.Text == null ? "" : buildingsFileEdit.Text.Trim();
                sceneryName = string.IsNullOrWhiteSpace(nameEdit.Text) ? "MobileScenery" : AppSettings.SanitiseName(nameEdit.Text);
                if (int.TryParse(limitEdit.Text.Trim(), out int limit) && limit >= 0) cacheLimitMb = limit;
                SaveSettings();
                statusText.Text = "设置已保存。影像处理：" + (tuningEnabled ? "开" : "关")
                    + (generateBuildings ? " · 建筑体块" : "") + (saveOriginals ? " · 保存原图 PNG" : "") + " · 名称：" + sceneryName;
            })
            .SetNegativeButton("取消", (s, e) => { })
            .Create();
        dialog.Show();
    }

    private LinearLayout AddSettingsCard(LinearLayout parent, string title)
    {
        var cardView = new LinearLayout(this) { Orientation = Orientation.Vertical };
        cardView.SetPadding(Dp(14), Dp(12), Dp(14), Dp(10));
        cardView.Background = Round(card, 14);
        parent.AddView(cardView, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = Dp(12) });
        var heading = MakeText(title, 12, accent);
        heading.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        heading.SetPadding(0, 0, 0, Dp(4));
        cardView.AddView(heading);
        return cardView;
    }

    private TextView SectionLabel(string text)
    {
        var label = MakeText(text, 12, accent);
        label.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        label.SetPadding(0, Dp(12), 0, Dp(4));
        return label;
    }

    private EditText AddEdit(LinearLayout container, string hint, string value)
    {
        var edit = new EditText(this) { Hint = hint, Text = value ?? "", TextSize = 12.5f };
        edit.SetTextColor(text);
        edit.SetHintTextColor(muted);
        edit.Background = Round(subtle, 10);
        edit.SetPadding(Dp(12), Dp(6), Dp(12), Dp(6));
        edit.SetSingleLine(true);
        container.AddView(edit, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(46)) { TopMargin = Dp(4) });
        return edit;
    }

    private CheckBox AddCheck(LinearLayout container, string label, bool checkedValue)
    {
        var box = new CheckBox(this) { Text = label, TextSize = 12.5f, Checked = checkedValue };
        box.SetTextColor(text);
        box.ButtonTintList = ColorStateList.ValueOf(accent);
        box.SetPadding(Dp(2), 0, 0, 0);
        container.AddView(box, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(42)) { TopMargin = Dp(2) });
        return box;
    }

    /// <summary>SeekBar with progress 0..(max-min), remapped to [min..max]. Returns the bar (progress = value - min).</summary>
    private SeekBar AddSlider(LinearLayout container, string label, int value, int min, int max)
    {
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.CenterVertical);
        var name = MakeText(label, 12, text);
        row.AddView(name, new LinearLayout.LayoutParams(Dp(78), ViewGroup.LayoutParams.WrapContent));
        var bar = new SeekBar(this) { Max = max - min, Progress = Math.Clamp(value - min, 0, max - min) };
        bar.ProgressTintList = ColorStateList.ValueOf(accent);
        bar.ThumbTintList = ColorStateList.ValueOf(accent);
        bar.ProgressBackgroundTintList = ColorStateList.ValueOf(Color.ParseColor("#263141"));
        row.AddView(bar, new LinearLayout.LayoutParams(0, Dp(38), 1f));
        var valueText = MakeText(value.ToString(), 11, accent);
        valueText.Gravity = GravityFlags.CenterVertical | GravityFlags.Right;
        row.AddView(valueText, new LinearLayout.LayoutParams(Dp(36), ViewGroup.LayoutParams.WrapContent));
        bar.ProgressChanged += (s, e) =>
        {
            if (e.FromUser) valueText.Text = (e.Progress + min).ToString();
        };
        container.AddView(row, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(44)) { TopMargin = Dp(2) });
        return bar;
    }

    // ------------------------------------------------------------------ 生成
    private async Task OnStartOrCancelAsync()
    {
        if (running)
        {
            cts?.Cancel();
            statusText.Text = "正在取消…";
            return;
        }
        await StartGenerationAsync();
    }

    private async Task StartGenerationAsync()
    {
        if (running || !bounds.IsValid || map.SelectedCellCount == 0) return;
        var selectedLevels = levels.Where(x => x.Box.Checked).Select(x => x.Level).ToList();
        if (selectedLevels.Count == 0)
        {
            statusText.Text = "至少勾选一个输出级别。";
            return;
        }

        // 需要密钥的图源且未填密钥 → 提示去设置
        if (source.RequiresKey)
        {
            string key = source.Id.StartsWith("tianditu", StringComparison.Ordinal) ? TiandituKey() : MapboxKey();
            if (string.IsNullOrWhiteSpace(key))
            {
                statusText.Text = "图源需要密钥，请先点右上角 ⚙ 填写。";
                return;
            }
        }

        // 应用密钥到 MapSources（BuildUrl 会替换 {key}）
        MapSources.TiandituKey = TiandituKey();
        MapSources.MapboxKey = MapboxKey();

        string root = IOPath.Combine(GetExternalFilesDir(null)?.AbsolutePath ?? FilesDir.AbsolutePath, "AeroScenery");
        EtcCodec.FastMode = true;
        var job = new SceneryJob
        {
            Source = source,
            North = bounds.North,
            South = bounds.South,
            East = bounds.East,
            West = bounds.West,
            Levels = selectedLevels,
            ImageZoom = imageZoom,
            Target = SceneryTarget.Fsg,
            OutputDirectory = root,
            SceneryName = sceneryName,
            PackageTme = true,
            SkipExisting = true,
            DownloadThreads = 32,
            WorkerThreads = 4,
            Codec = TtcCodec.Lzham,
            SaveOriginalImages = saveOriginals,
            OriginalImagesDirectory = IOPath.Combine(root, "originals"),
            Tuning = TuningOptions,
            GenerateBuildings = generateBuildings,
            BuildingsFile = string.IsNullOrWhiteSpace(buildingsFile) ? null : buildingsFile,
            SelectedCells = map.SelectedCells.ToList(),
            SelectionLevel = gridLevel
        };

        running = true;
        startButton.Text = "取消任务";
        startButton.Enabled = true;
        shareButton.Visibility = ViewStates.Gone;
        progress.Progress = 0;
        statusText.Text = "准备中…";
        cts = new CancellationTokenSource();

        var reporter = new Progress<SceneryProgress>(p =>
        {
            RunOnUiThread(() =>
            {
                progress.Progress = (int)Math.Round(Math.Clamp(p.Fraction, 0, 1) * 1000);
                statusText.Text = string.Format("{0}  {1}%  {2}/{3}  {4}",
                    p.Stage ?? "", (int)Math.Round(p.Fraction * 100), p.Done, p.Total, p.Message ?? "");
            });
        });

        try
        {
            var builder = new SceneryBuilder(cache, resourceUsage);
            lastSummary = await builder.RunAsync(job, reporter, cts.Token);
            // 与 PC 一致：生成结束后按上限自动清理最旧瓦片。
            if (cacheLimitMb > 0)
                cache.EnforceLimit(cacheLimitMb * 1048576L);
            progress.Progress = 1000;
            if (lastSummary.Bytes <= 0)
                statusText.Text = string.Format("完成：{0} 个瓦片均已存在，已跳过；用时 {1:F0} 秒", lastSummary.Tiles, lastSummary.Elapsed.TotalSeconds);
            else
                statusText.Text = string.Format("完成：{0} 个瓦片，{1:F1} MB，用时 {2:F0} 秒", lastSummary.Tiles, lastSummary.Bytes / 1048576.0, lastSummary.Elapsed.TotalSeconds);
            if (saveOriginals)
                statusText.Text += "\n原图 PNG 已保存到：" + IOPath.Combine(root, "originals", sceneryName);
            shareButton.Visibility = string.IsNullOrEmpty(lastSummary.TmePath) ? ViewStates.Gone : ViewStates.Visible;
        }
        catch (System.OperationCanceledException)
        {
            statusText.Text = "已取消。已下载的瓦片会保留，下次继续（断点续作）。";
        }
        catch (Exception ex)
        {
            statusText.Text = "失败：" + ex.GetType().Name + " " + ex.Message;
        }
        finally
        {
            running = false;
            startButton.Text = "开始生成";
            startButton.Enabled = bounds.IsValid;
            cts?.Dispose();
            cts = null;
        }
    }

    private void ShareTme()
    {
        string tme = lastSummary?.TmePath;
        if (string.IsNullOrEmpty(tme) || !File.Exists(tme))
        {
            string root = IOPath.Combine(GetExternalFilesDir(null)?.AbsolutePath ?? FilesDir.AbsolutePath, "AeroScenery");
            if (Directory.Exists(root))
            {
                tme = Directory.GetFiles(root, "dlc_scenery_*.tme", SearchOption.AllDirectories)
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault()
                    ?? Directory.GetFiles(root, "*.tme", SearchOption.AllDirectories)
                        .OrderByDescending(File.GetLastWriteTimeUtc)
                        .FirstOrDefault();
            }
        }
        if (string.IsNullOrEmpty(tme) || !File.Exists(tme))
        {
            statusText.Text = "没有可分享的 TME，请先生成一次。";
            return;
        }
        try
        {
            var file = new Java.IO.File(tme);
            var uri = FileProvider.GetUriForFile(this, PackageName + ".fileprovider", file);
            var intent = new Intent(Intent.ActionSend);
            intent.SetType("application/zip");
            intent.PutExtra(Intent.ExtraStream, uri);
            intent.AddFlags(ActivityFlags.GrantReadUriPermission);
            StartActivity(Intent.CreateChooser(intent, "分享 FSG 地景包"));
        }
        catch (Exception ex)
        {
            statusText.Text = "分享失败：" + ex.Message;
        }
    }

    // ------------------------------------------------------------------ 设置持久化
    private sealed class MobileSettings
    {
        public string TiandituKey { get; set; } = "";
        public string MapboxKey { get; set; } = "";
        public string AmapKey { get; set; } = "";
        public int SearchProvider { get; set; }
        public int ImageZoom { get; set; } = -1;
        public bool SaveOriginals { get; set; }
        public string SceneryName { get; set; } = "MobileScenery";
        public bool TuningEnabled { get; set; }
        public int Brightness { get; set; }
        public int Contrast { get; set; }
        public int Saturation { get; set; }
        public int Sharpness { get; set; }
        public int Red { get; set; }
        public int Green { get; set; }
        public int Blue { get; set; }
        public bool WaterEnabled { get; set; }
        public string WaterColor { get; set; } = "#1B4F8A";
        public int WaterStrength { get; set; } = 100;
        public int CacheLimitMb { get; set; } = 1024;
        public int GridLevel { get; set; } = 12;
        public bool GenerateBuildings { get; set; }
        public string BuildingsFile { get; set; } = "";
    }

    private string SettingsPath => IOPath.Combine(FilesDir.AbsolutePath, "settings.json");

    private string TiandituKey() => _settings?.TiandituKey ?? "";
    private string MapboxKey() => _settings?.MapboxKey ?? "";
    private string AmapKey() => _settings?.AmapKey ?? "";

    private MobileSettings _settings;

    private void LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                _settings = JsonSerializer.Deserialize<MobileSettings>(File.ReadAllText(SettingsPath)) ?? new MobileSettings();
            }
        }
        catch { _settings = new MobileSettings(); }
        _settings ??= new MobileSettings();

        imageZoom = _settings.ImageZoom;
        searchProvider = Math.Clamp(_settings.SearchProvider, 0, 2);
        gridLevel = Math.Clamp(_settings.GridLevel, 9, 14);
        saveOriginals = _settings.SaveOriginals;
        sceneryName = string.IsNullOrWhiteSpace(_settings.SceneryName) ? "MobileScenery" : AppSettings.SanitiseName(_settings.SceneryName);
        tuningEnabled = _settings.TuningEnabled;
        brightness = _settings.Brightness;
        contrast = _settings.Contrast;
        saturation = _settings.Saturation;
        sharpness = _settings.Sharpness;
        redTune = _settings.Red;
        greenTune = _settings.Green;
        blueTune = _settings.Blue;
        waterEnabled = _settings.WaterEnabled;
        waterColor = string.IsNullOrWhiteSpace(_settings.WaterColor) ? "#1B4F8A" : _settings.WaterColor;
        waterStrength = _settings.WaterStrength;
        cacheLimitMb = Math.Max(0, _settings.CacheLimitMb);
        generateBuildings = _settings.GenerateBuildings;
        buildingsFile = _settings.BuildingsFile ?? "";
    }

    private void SetKeyValues(string tianditu, string mapbox, string amap)
    {
        _settings.TiandituKey = tianditu;
        _settings.MapboxKey = mapbox;
        _settings.AmapKey = amap;
    }

    /// <summary>
    /// Picks a local JSON file of building footprints (Overpass-shaped or saved by the app) via the storage
    /// access framework. The chosen path is a content:// URI; we copy the content into app
    /// storage so OsmBuildings.LoadFile can read it with a plain path.
    /// </summary>
    private void PickBuildingsFile(EditText target)
    {
        try
        {
            var intent = new Intent(Intent.ActionOpenDocument);
            intent.AddCategory(Intent.CategoryOpenable);
            intent.SetType("*/*");
            StartActivityForResult(Intent.CreateChooser(intent, "选择建筑轮廓 JSON"), 4001);
            _pendingBuildingsPath = target;
        }
        catch (Exception ex)
        {
            statusText.Text = "打开文件选择失败：" + ex.Message;
        }
    }

    private EditText _pendingBuildingsPath;

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode != 4001 || resultCode != Result.Ok || data?.Data == null) return;

        try
        {
            using (var input = ContentResolver.OpenInputStream(data.Data))
            {
                byte[] bytes = ReadAllBytes(input);
                string dest = IOPath.Combine(FilesDir.AbsolutePath, "buildings.json");
                File.WriteAllBytes(dest, bytes);
                if (_pendingBuildingsPath != null)
                    _pendingBuildingsPath.Text = dest;
                statusText.Text = "已选择建筑轮廓文件（" + bytes.Length + " 字节）。";
            }
        }
        catch (Exception ex)
        {
            statusText.Text = "读取建筑文件失败：" + ex.Message;
        }
    }

    private static byte[] ReadAllBytes(Stream stream)
    {
        using (var ms = new MemoryStream())
        {
            stream.CopyTo(ms);
            return ms.ToArray();
        }
    }

    private void SaveSettings()
    {
        _settings.ImageZoom = imageZoom;
        _settings.SearchProvider = searchProvider;
        _settings.SaveOriginals = saveOriginals;
        _settings.SceneryName = sceneryName;
        _settings.TuningEnabled = tuningEnabled;
        _settings.Brightness = brightness;
        _settings.Contrast = contrast;
        _settings.Saturation = saturation;
        _settings.Sharpness = sharpness;
        _settings.Red = redTune;
        _settings.Green = greenTune;
        _settings.Blue = blueTune;
        _settings.WaterEnabled = waterEnabled;
        _settings.WaterColor = waterColor;
        _settings.WaterStrength = waterStrength;
        _settings.CacheLimitMb = cacheLimitMb;
        _settings.GridLevel = gridLevel;
        _settings.GenerateBuildings = generateBuildings;
        _settings.BuildingsFile = buildingsFile;
        try
        {
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(_settings, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    protected override void OnDestroy()
    {
        cts?.Cancel();
        cache?.Dispose();
        base.OnDestroy();
    }

    private int Dp(int value) => (int)Math.Round(value * Resources.DisplayMetrics.Density);

    private int GetSystemDimension(string name)
    {
        int id = Resources.GetIdentifier(name, "dimen", "android");
        return id > 0 ? Resources.GetDimensionPixelSize(id) : 0;
    }

    private TextView MakeText(string value, float size, Color color)
    {
        var view = new TextView(this) { Text = value };
        view.SetTextColor(color);
        view.SetTextSize(Android.Util.ComplexUnitType.Sp, size);
        return view;
    }

    private Button MakeButton(string value, bool primary)
    {
        var button = new Button(this) { Text = value };
        button.SetAllCaps(false);
        button.SetTextSize(Android.Util.ComplexUnitType.Sp, 13);
        button.SetTextColor(ButtonTextColors(primary ? accentDark : text, Color.ParseColor("#5B6677")));
        button.Background = ButtonBackground(
            primary ? accent : subtle,
            primary ? Color.ParseColor("#0EA5E9") : Color.ParseColor("#222B38"),
            Color.ParseColor("#1A222E"),
            11, !primary);
        button.StateListAnimator = null;
        button.Gravity = GravityFlags.Center;
        button.SetPadding(Dp(12), 0, Dp(12), 0);
        button.SetMinHeight(0);
        button.SetMinWidth(0);
        return button;
    }

    private Button MakeSmallButton(string value, Action action)
    {
        var button = new Button(this) { Text = value };
        button.SetAllCaps(false);
        button.SetTextSize(Android.Util.ComplexUnitType.Sp, 18);
        button.SetTextColor(text);
        button.Background = ButtonBackground(
            Color.ParseColor("#E611151C"),
            Color.ParseColor("#222B38"),
            Color.ParseColor("#141A23"),
            12, true);
        button.StateListAnimator = null;
        button.Gravity = GravityFlags.Center;
        button.SetPadding(0, 0, 0, 0);
        button.SetMinHeight(0);
        button.SetMinWidth(0);
        button.Click += (s, e) => action();
        button.LayoutParameters = new LinearLayout.LayoutParams(Dp(44), Dp(44));
        return button;
    }

    private ColorStateList ButtonTextColors(Color normal, Color disabled)
    {
        return new ColorStateList(
            new[] { new[] { Android.Resource.Attribute.StateEnabled }, Array.Empty<int>() },
            new[] { normal.ToArgb(), disabled.ToArgb() });
    }

    private Drawable ButtonBackground(Color normal, Color pressed, Color disabled, int radiusDp, bool withBorder)
    {
        var states = new StateListDrawable();
        states.AddState(new[] { Android.Resource.Attribute.StatePressed }, Round(pressed, radiusDp, withBorder));
        states.AddState(new[] { Android.Resource.Attribute.StateEnabled }, Round(normal, radiusDp, withBorder));
        states.AddState(Array.Empty<int>(), Round(disabled, radiusDp, false));
        return states;
    }

    private Drawable LevelChipBackground()
    {
        var states = new StateListDrawable();
        states.AddState(new[] { Android.Resource.Attribute.StateChecked }, RoundAccent(Color.ParseColor("#15364B"), 10));
        states.AddState(new[] { Android.Resource.Attribute.StateEnabled }, Round(subtle, 10));
        states.AddState(Array.Empty<int>(), Round(Color.ParseColor("#141A23"), 10, false));
        return states;
    }

    private GradientDrawable Round(Color color, int radiusDp) => Round(color, radiusDp, true);

    private GradientDrawable Round(Color color, int radiusDp, bool withBorder)
    {
        var drawable = new GradientDrawable();
        drawable.SetColor(color);
        drawable.SetCornerRadius(Dp(radiusDp));
        if (withBorder) drawable.SetStroke(Dp(1), border);
        return drawable;
    }

    private GradientDrawable RoundAccent(Color color, int radiusDp)
    {
        var drawable = new GradientDrawable();
        drawable.SetColor(color);
        drawable.SetCornerRadius(Dp(radiusDp));
        drawable.SetStroke(Dp(1), accent);
        return drawable;
    }

    private GradientDrawable RoundGradient(Color start, Color end, int radiusDp)
    {
        var drawable = new GradientDrawable(GradientDrawable.Orientation.TlBr, new[] { start.ToArgb(), end.ToArgb() });
        drawable.SetCornerRadius(Dp(radiusDp));
        return drawable;
    }

    private GradientDrawable RoundTop(Color color, int radiusDp)
    {
        var drawable = new GradientDrawable();
        drawable.SetColor(color);
        float radius = Dp(radiusDp);
        drawable.SetCornerRadii(new[] { radius, radius, radius, radius, 0f, 0f, 0f, 0f });
        drawable.SetStroke(Dp(1), border);
        return drawable;
    }
}
