using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using AeroSceneryNG.Core;
using AeroSceneryNG.Ttc;
using AeroSceneryNG.Tth;

namespace AeroSceneryNG.UI
{
    public sealed class LevelOption : INotifyPropertyChanged
    {
        private bool isSelected;
        private bool isEnabled = true;
        private int imageZoom;
        private int inheritedZoom;

        public int Level { get; set; }
        public string Label { get; set; }
        public string Hint { get; set; }

        public event EventHandler Changed;

        public bool IsSelected
        {
            get { return isSelected; }
            set
            {
                if (isSelected == value) return;
                isSelected = value;
                OnPropertyChanged("IsSelected");
                RaiseChanged();
            }
        }

        public bool IsEnabled
        {
            get { return isEnabled; }
            set
            {
                if (isEnabled == value) return;
                isEnabled = value;
                OnPropertyChanged("IsEnabled");
            }
        }

        public int ImageZoom
        {
            get { return imageZoom; }
            set
            {
                int clamped = Math.Max(0, Math.Min(19, value));
                if (imageZoom == clamped) return;
                imageZoom = clamped;
                OnPropertyChanged("ImageZoom");
                OnPropertyChanged("ZoomText");
                OnPropertyChanged("IsAutoZoom");
                RaiseChanged();
            }
        }

        public bool IsAutoZoom
        {
            get { return imageZoom <= 0; }
        }

        public int InheritedZoom
        {
            get { return inheritedZoom; }
            set
            {
                if (inheritedZoom == value) return;
                inheritedZoom = value;
                OnPropertyChanged("InheritedZoom");
                OnPropertyChanged("ZoomText");
            }
        }

        public string ZoomText
        {
            get
            {
                int zoom = imageZoom > 0 ? imageZoom : inheritedZoom;
                return zoom > 0 ? "Z" + zoom : Loc.T("自动");
            }
        }

        public RelayCommand ZoomInCommand { get; set; }
        public RelayCommand ZoomOutCommand { get; set; }
        public RelayCommand AutoZoomCommand { get; set; }

        private void RaiseChanged()
        {
            var handler = Changed;
            if (handler != null) handler(this, EventArgs.Empty);
        }

        public event PropertyChangedEventHandler PropertyChanged;
        private void OnPropertyChanged(string name)
        {
            var handler = PropertyChanged;
            if (handler != null) handler(this, new PropertyChangedEventArgs(name));
        }
    }

    public sealed class MainViewModel : INotifyPropertyChanged
    {
        private readonly AppSettings settings;
        private ImageryCache cache;
        private SceneryBuilder builder;
        private readonly ResourceUsageControl resourceUsage;
        private CancellationTokenSource cancellation;

        private MapSource selectedSource;
        private GeoBounds selection;
        private bool hasSelection;
        private readonly HashSet<SelectionCell> selectionCells = new HashSet<SelectionCell>();
        private readonly HashSet<SelectionCell> completedCells = new HashSet<SelectionCell>();
        private int gridLevel;
        private int completedCount;
        private int cacheLimitMb;
        private string cacheDirectory;
        private bool autoCleanCache;
        private bool saveOriginalImages;
        private string originalImagesDirectory;
        private int completedScanVersion;
        private string outputDirectory;
        private string sceneryDirectory;
        private string fsgDirectory;
        private bool installIntoScenery;
        private bool packageTme;
        private bool generateElevation;
        private int elevationLevel;
        private bool generateBuildings;
        private string buildingsFile;
        private string sceneryName;
        private bool isRunning;
        private double progress;
        private string statusMessage;
        private string detailMessage;
        private bool useAutoZoom;
        private bool suppressLevelSync;
        private int imageZoom;
        private SceneryTarget target;
        private int downloadThreads;
        private bool skipExisting;
        private bool useLzham;
        private string themeName;
        private string cacheSizeText;

        private string searchCityName;
        private bool isSearching;

        private bool isTaskView;
        private string taskStatus = "准备中";
        private string taskStage = "准备";
        private int taskStageIndex;
        private string taskPercentText = "0%";
        private string taskDownloadText = "0 张 · 0 MB";
        private string taskConvertText = "0 / 0 瓦片";
        private string taskSpeedText = "0 MB/s";
        private string taskElapsedText = "00:00";
        private string taskCurrentText = "";
        private string taskInfoText = "";
        private string taskOutputPath = "";
        private long lastSpeedBytes;
        private DateTime lastSpeedAt = DateTime.UtcNow;
        private double lastSpeed;
        private long taskDownloadedBytes;
        private int taskDownloadedTiles;
        private long taskOutputBytes;
        private int taskDone;
        private int taskTotal;
        private int taskFailed;
        private SceneryJob currentJob;

        public event Action<double, double> MapCenterChanged;

        public MainViewModel()
        {
            settings = AppSettings.Load();
            gridLevel = settings.GridLevel;
            cacheDirectory = settings.CacheDirectory;
            cacheLimitMb = settings.CacheLimitMb;
            autoCleanCache = settings.AutoCleanCache;
            saveOriginalImages = settings.SaveOriginalImages;
            originalImagesDirectory = settings.OriginalImagesDirectory;
            cache = new ImageryCache(CacheRoot(), settings.DownloadThreads);
            resourceUsage = new ResourceUsageControl(settings.DownloadThreads, settings.WorkerThreads);
            cache.AttachResourceUsage(resourceUsage);
            builder = new SceneryBuilder(cache, resourceUsage);

            Sources = new ObservableCollection<MapSource>(MapSources.All);
            TaskLogs = new ObservableCollection<string>();
            Layers = new ObservableCollection<LevelOption>();
            for (int level = 9; level <= 15; level++)
            {
                int captured = level;
                var option = new LevelOption
                {
                    Level = level,
                    Label = "Level " + level,
                    Hint = string.Format("{0:F1} m/px", Afs2Grid.MetresPerPixel(level, 35.0)),
                    IsSelected = settings.Levels != null && settings.Levels.Contains(level),
                    ZoomInCommand = new RelayCommand(() => NudgeZoom(captured, +1), () => true),
                    ZoomOutCommand = new RelayCommand(() => NudgeZoom(captured, -1), () => true),
                    AutoZoomCommand = new RelayCommand(() => SetLevelZoom(captured, 0), () => true)
                };
                int savedZoom;
                if (settings.LevelZooms != null && settings.LevelZooms.TryGetValue(level, out savedZoom))
                    option.ImageZoom = savedZoom;
                option.Changed += (s, e) => RefreshEstimates();
                option.PropertyChanged += (s, e) =>
                {
                    if (e.PropertyName == "ImageZoom") PersistLevels();
                };
                Layers.Add(option);
            }

            selectedSource = MapSources.Get(settings.SourceId) ?? Sources.FirstOrDefault();
            outputDirectory = settings.OutputDirectory;
            sceneryDirectory = settings.SceneryDirectory;
            fsgDirectory = settings.FsgDirectory;
            installIntoScenery = settings.InstallIntoScenery;
            packageTme = settings.PackageTme;
            generateElevation = settings.GenerateElevation;
            elevationLevel = settings.ElevationLevel;
            generateBuildings = settings.GenerateBuildings;
            buildingsFile = settings.BuildingsFile;
            sceneryName = settings.SceneryName;
            useAutoZoom = settings.ImageZoom <= 0;
            imageZoom = settings.ImageZoom > 0 ? settings.ImageZoom : 14;
            target = settings.TargetKind;
            downloadThreads = settings.DownloadThreads;
            skipExisting = settings.SkipExistingTiles;
            useLzham = settings.UseLzham;
            themeName = settings.IsDarkTheme ? "Dark" : "Light";
            TiandituKey = settings.TiandituKey;
            MapboxKey = settings.MapboxKey;
            searchCityName = "";

            statusMessage = Loc.T("在地图上拖拽框选区域，选择级别后点击“开始生成”。");
            detailMessage = "";

            StartCommand = new RelayCommand(async () => await StartAsync(), () => HasSelection && !IsRunning && SelectedSource != null);
            CancelCommand = new RelayCommand(Cancel, () => IsRunning);
            ClearSelectionCommand = new RelayCommand(() => ClearSelection(), () => HasSelection && !IsRunning);
            BrowseOutputCommand = new RelayCommand(BrowseOutput, () => !IsRunning);
            BrowseSceneryCommand = new RelayCommand(BrowseScenery, () => !IsRunning);
            BrowseFsgCommand = new RelayCommand(BrowseFsg, () => !IsRunning);
            OpenOutputCommand = new RelayCommand(() => OpenFolder(OutputDirectory), () => Directory.Exists(OutputDirectory));
            ToggleThemeCommand = new RelayCommand(ToggleTheme, () => true);
            ClearCacheCommand = new RelayCommand(ClearCache, () => !IsRunning);
            UseAllLevelsCommand = new RelayCommand(() => SetAllLevels(true), () => !IsRunning);
            UseNoLevelsCommand = new RelayCommand(() => SetAllLevels(false), () => !IsRunning);
            // 返回配置只在任务结束后才允许；运行中必须留在任务页（可点取消）。
            // 以前这里无条件切 isTaskView=false，任务仍在后台跑时界面会显示配置页，
            // 而下一次进度回调用一次 UpdateTaskStats 把 TaskView 又显示出来，
            // 于是“刚回配置页就被 SceneryBuilder 任务页盖住”。
            ShowConfigCommand = new RelayCommand(() => IsTaskView = false, () => !IsRunning);
            OpenTaskOutputCommand = new RelayCommand(() => OpenFolder(taskOutputPath),
                () => !string.IsNullOrEmpty(taskOutputPath) && Directory.Exists(taskOutputPath));
            GridLevelMinusCommand = new RelayCommand(() => NudgeGridLevel(-1), () => !IsRunning);
            GridLevelPlusCommand = new RelayCommand(() => NudgeGridLevel(1), () => !IsRunning);
            ElevationLevelMinusCommand = new RelayCommand(() => NudgeElevationLevel(-1), () => !IsRunning);
            ElevationLevelPlusCommand = new RelayCommand(() => NudgeElevationLevel(1), () => !IsRunning);
            BrowseOriginalsCommand = new RelayCommand(BrowseOriginals, () => !IsRunning);
            SearchCityCommand = new RelayCommand(async () => await ExecuteSearchCityAsync(), () => !IsRunning && !IsSearching && !string.IsNullOrWhiteSpace(SearchCityName));
            DownloadBuildingsCommand = new RelayCommand(async () => await DownloadBuildingsAsync(), () => !IsRunning);

            ClampZoomsForTarget();
            UpdateInheritedZooms();
            RefreshCacheSize();
            if (autoCleanCache && cacheLimitMb > 0)
            {
                long limit = (long)cacheLimitMb * 1048576L;
                _ = Task.Run(() => { try { cache.EnforceLimit(limit); } catch { } });
            }
            RefreshEstimates();
            _ = RefreshCompletedAsync();
        }

        public ObservableCollection<MapSource> Sources { get; private set; }
        public ObservableCollection<LevelOption> Layers { get; private set; }
        public ObservableCollection<string> TaskLogs { get; private set; }

        public string SearchCityName
        {
            get { return searchCityName; }
            set
            {
                searchCityName = value;
                OnPropertyChanged("SearchCityName");
                SearchCityCommand.RaiseCanExecuteChanged();
            }
        }

        public bool IsSearching
        {
            get { return isSearching; }
            private set
            {
                if (isSearching == value) return;
                isSearching = value;
                OnPropertyChanged("IsSearching");
                SearchCityCommand.RaiseCanExecuteChanged();
            }
        }

        public MapSource SelectedSource
        {
            get { return selectedSource; }
            set
            {
                if (selectedSource == value) return;
                selectedSource = value;
                settings.SourceId = value != null ? value.Id : "bing";
                settings.Save();
                OnPropertyChanged("SelectedSource");
                OnPropertyChanged("SourceHint");
                OnPropertyChanged("NeedsKey");
                RefreshEstimates();
                SourceChanged(this, EventArgs.Empty);
            }
        }

        public string SourceHint
        {
            get { return selectedSource != null ? selectedSource.DisplayDescription : ""; }
        }

        public bool NeedsKey
        {
            get { return selectedSource != null && selectedSource.RequiresKey; }
        }

        public string TiandituKey { get; set; }

        public string MapboxKey { get; set; }

        public bool HasSelection
        {
            get { return hasSelection; }
            private set { if (hasSelection != value) { hasSelection = value; OnPropertyChanged("HasSelection"); } }
        }

        public string SelectionText
        {
            get
            {
                if (!hasSelection) return Loc.T("尚未选择区域");
                return Loc.F("北 {0:F4}°   南 {1:F4}°\n西 {2:F4}°   东 {3:F4}°",
                    selection.North, selection.South, selection.West, selection.East);
            }
        }

        public string EstimateText { get; private set; }

        public string OutputDirectory
        {
            get { return outputDirectory; }
            set
            {
                outputDirectory = value;
                settings.OutputDirectory = value;
                settings.Save();
                OnPropertyChanged("OutputDirectory");
                _ = RefreshCompletedAsync();
            }
        }

        public string SceneryDirectory
        {
            get { return sceneryDirectory; }
            set { sceneryDirectory = value; settings.SceneryDirectory = value; settings.Save(); OnPropertyChanged("SceneryDirectory"); }
        }

        public string FsgDirectory
        {
            get { return fsgDirectory; }
            set { fsgDirectory = value; settings.FsgDirectory = value; settings.Save(); OnPropertyChanged("FsgDirectory"); }
        }

        public bool InstallIntoScenery
        {
            get { return installIntoScenery; }
            set { installIntoScenery = value; settings.InstallIntoScenery = value; settings.Save(); OnPropertyChanged("InstallIntoScenery"); }
        }

        public bool PackageTme
        {
            get { return packageTme; }
            set { packageTme = value; settings.PackageTme = value; settings.Save(); OnPropertyChanged("PackageTme"); }
        }

        public bool GenerateElevation
        {
            get { return generateElevation; }
            set { generateElevation = value; settings.GenerateElevation = value; settings.Save(); OnPropertyChanged("GenerateElevation"); }
        }

        public int ElevationLevel
        {
            get { return elevationLevel; }
            set
            {
                int clamped = Math.Clamp(value, 10, 13);
                if (elevationLevel == clamped) return;
                elevationLevel = clamped;
                settings.ElevationLevel = clamped;
                settings.Save();
                OnPropertyChanged("ElevationLevel");
                OnPropertyChanged("ElevationLevelText");
            }
        }

        public string ElevationLevelText
        {
            get { return Loc.F("地形 L{0}", elevationLevel); }
        }

        public bool GenerateBuildings
        {
            get { return generateBuildings; }
            set
            {
                generateBuildings = value;
                settings.GenerateBuildings = value;
                settings.Save();
                OnPropertyChanged("GenerateBuildings");
            }
        }

        public string BuildingsFile
        {
            get { return buildingsFile; }
            set
            {
                buildingsFile = value ?? "";
                settings.BuildingsFile = buildingsFile;
                settings.Save();
                OnPropertyChanged("BuildingsFile");
            }
        }

        public string SceneryName
        {
            get { return sceneryName; }
            set
            {
                sceneryName = value ?? "";
                settings.SceneryName = value;
                settings.Save();
                OnPropertyChanged("SceneryName");
            }
        }

        public string ThemeName
        {
            get { return themeName; }
        }

        public bool IsDarkTheme
        {
            get { return themeName == "Dark"; }
        }

        public string ThemeIcon
        {
            get { return IsDarkTheme ? "☀" : "☾"; }
        }

        public string ThemeTip
        {
            get { return Loc.T(IsDarkTheme ? "切换到浅色主题" : "切换到深色主题"); }
        }

        public string CacheSizeText
        {
            get { return cacheSizeText; }
            private set { cacheSizeText = value; OnPropertyChanged("CacheSizeText"); }
        }

        public string CachePathText
        {
            get { return cache.RootDirectory; }
        }

        public string CacheDirectory
        {
            get { return cacheDirectory; }
            set
            {
                string next = value ?? "";
                if (string.Equals(cacheDirectory, next, StringComparison.Ordinal)) return;
                cacheDirectory = next;
                settings.CacheDirectory = next;
                settings.Save();
                RecreateCache();
                OnPropertyChanged("CacheDirectory");
                OnPropertyChanged("CachePathText");
            }
        }

        public int CacheLimitMb
        {
            get { return cacheLimitMb; }
            set
            {
                int clamped = Math.Clamp(value, 0, 102400);
                if (cacheLimitMb == clamped) return;
                cacheLimitMb = clamped;
                settings.CacheLimitMb = clamped;
                settings.Save();
                OnPropertyChanged("CacheLimitMb");
                OnPropertyChanged("CacheLimitText");
                if (autoCleanCache) ApplyCacheLimit();
            }
        }

        public string CacheLimitText
        {
            get { return cacheLimitMb <= 0 ? Loc.T("不限制") : cacheLimitMb + " MB"; }
        }

        public bool AutoCleanCache
        {
            get { return autoCleanCache; }
            set
            {
                autoCleanCache = value;
                settings.AutoCleanCache = value;
                settings.Save();
                OnPropertyChanged("AutoCleanCache");
                if (value) ApplyCacheLimit();
            }
        }

        public bool SaveOriginalImages
        {
            get { return saveOriginalImages; }
            set
            {
                saveOriginalImages = value;
                settings.SaveOriginalImages = value;
                settings.Save();
                OnPropertyChanged("SaveOriginalImages");
            }
        }

        public string OriginalImagesDirectory
        {
            get { return originalImagesDirectory; }
            set
            {
                originalImagesDirectory = value ?? "";
                settings.OriginalImagesDirectory = originalImagesDirectory;
                settings.Save();
                OnPropertyChanged("OriginalImagesDirectory");
            }
        }

        public int GridLevel
        {
            get { return gridLevel; }
            set
            {
                int clamped = Math.Clamp(value, 9, 14);
                if (gridLevel == clamped) return;
                gridLevel = clamped;
                settings.GridLevel = clamped;
                settings.Save();
                OnPropertyChanged("GridLevel");
                OnPropertyChanged("GridLevelText");
                if (hasSelection)
                {
                    SetSelection(new GeoBounds(selection.North, selection.South, selection.East, selection.West));
                }
                else
                {
                    ClearSelection();
                }
            }
        }

        public string GridLevelText
        {
            get { return Loc.F("微调网格 L{0}", gridLevel); }
        }

        public string SelectionGridText
        {
            get
            {
                if (!hasSelection) return Loc.F("网格 L{0}", gridLevel);
                return Loc.F("网格 L{0} · {1} 格", gridLevel, selectionCells.Count);
            }
        }

        public string CompletedText
        {
            get { return Loc.F("绿色 = 已制作（{0} 格）", completedCount); }
        }

        public int SelectionVersion { get; private set; }

        public IReadOnlyCollection<SelectionCell> SelectedCells
        {
            get { return selectionCells; }
        }

        public IReadOnlyCollection<SelectionCell> CompletedCellSet
        {
            get { return completedCells; }
        }

        public List<GeoRect> SelectionCellRects()
        {
            return selectionCells.Select(c => new GeoRect(c.North, c.South, c.West, c.East)).ToList();
        }

        public List<GeoRect> CompletedCellRects()
        {
            return completedCells.Select(c => new GeoRect(c.North, c.South, c.West, c.East)).ToList();
        }

        public SceneryTarget Target
        {
            get { return target; }
            set
            {
                if (target == value) return;
                target = value;
                settings.Target = value.ToString().ToLowerInvariant();
                settings.Save();
                OnPropertyChanged("Target");
                OnPropertyChanged("TargetFs4");
                OnPropertyChanged("TargetFsg");
                OnPropertyChanged("TargetBoth");
                OnPropertyChanged("TargetHint");
                ClampZoomsForTarget();
                RefreshEstimates();
                _ = RefreshCompletedAsync();
            }
        }

        public bool TargetFs4
        {
            get { return target == SceneryTarget.Fs4; }
            set { if (value) Target = SceneryTarget.Fs4; }
        }

        public bool TargetFsg
        {
            get { return target == SceneryTarget.Fsg; }
            set { if (value) Target = SceneryTarget.Fsg; }
        }

        public bool TargetBoth
        {
            get { return target == SceneryTarget.Both; }
            set { if (value) Target = SceneryTarget.Both; }
        }

        public string TargetHint
        {
            get
            {
                switch (target)
                {
                    case SceneryTarget.Fsg:
                        return Loc.T("手机版 · ETC2 纹理 · 最高 Level 14 / 影像 Z17");
                    case SceneryTarget.Both:
                        return Loc.T("两套文件 · 共用上限 Level 14 / 影像 Z17");
                    default:
                        return Loc.T("电脑版 · DXT1 纹理 · 最高 Level 15 / 影像 Z19");
                }
            }
        }

        public int DownloadThreads
        {
            get { return downloadThreads; }
            set
            {
                int clamped = Math.Max(1, Math.Min(128, value));
                if (downloadThreads == clamped) return;
                downloadThreads = clamped;
                settings.DownloadThreads = clamped;
                settings.Save();
                OnPropertyChanged("DownloadThreads");
                OnPropertyChanged("DownloadThreadsText");
                if (!isRunning) RecreateCache();
            }
        }

        public string DownloadThreadsText
        {
            get { return Loc.F("{0} 线程", downloadThreads); }
        }

        public int ResourceStep
        {
            get { return resourceUsage.Step; }
            set
            {
                int clamped = ResourceUsageControl.ClampStep(value);
                if (resourceUsage.Step == clamped) return;
                resourceUsage.SetStep(clamped);
                NotifyResourceUsageChanged();
            }
        }

        public string ResourceLevelText
        {
            get { return ResourceUsageControl.Label(resourceUsage.Step); }
        }

        public string ResourceDescription
        {
            get { return ResourceUsageControl.Description(resourceUsage.Step); }
        }

        public string ResourceDetailText
        {
            get
            {
                return Loc.F("下载 {0} · 压图 {1} · 采样 {2}",
                    resourceUsage.DownloadWorkers, resourceUsage.ConvertWorkers, resourceUsage.CpuWorkers);
            }
        }

        private void NotifyResourceUsageChanged()
        {
            OnPropertyChanged("ResourceStep");
            OnPropertyChanged("ResourceLevelText");
            OnPropertyChanged("ResourceDescription");
            OnPropertyChanged("ResourceDetailText");
        }

        public bool SkipExisting
        {
            get { return skipExisting; }
            set { skipExisting = value; settings.SkipExistingTiles = value; settings.Save(); OnPropertyChanged("SkipExisting"); }
        }

        public bool UseLzham
        {
            get { return useLzham; }
            set { useLzham = value; settings.UseLzham = value; settings.Save(); OnPropertyChanged("UseLzham"); }
        }

        public int PackerType
        {
            get { return settings.PackerType; }
            set
            {
                if (settings.PackerType == value) return;
                settings.PackerType = value;
                settings.Save();
                OnPropertyChanged("PackerType");
            }
        }

        public string CustomPackerPath
        {
            get { return settings.CustomPackerPath; }
            set
            {
                if (settings.CustomPackerPath == value) return;
                settings.CustomPackerPath = value;
                settings.Save();
                OnPropertyChanged("CustomPackerPath");
            }
        }

        public bool UseAutoZoom
        {
            get { return useAutoZoom; }
            set
            {
                useAutoZoom = value;
                settings.ImageZoom = value ? -1 : imageZoom;
                settings.Save();
                OnPropertyChanged("UseAutoZoom");
                OnPropertyChanged("SliderEnabled");
                OnPropertyChanged("ZoomHint");
                UpdateInheritedZooms();
                RefreshEstimates();
            }
        }

        public bool SliderEnabled
        {
            get { return !useAutoZoom; }
        }

        public int ImageZoom
        {
            get { return imageZoom; }
            set
            {
                int clamped = Math.Max(2, Math.Min(19, value));
                if (imageZoom == clamped) return;
                imageZoom = clamped;
                if (!useAutoZoom) { settings.ImageZoom = clamped; settings.Save(); }
                OnPropertyChanged("ImageZoom");
                OnPropertyChanged("ZoomHint");
                UpdateInheritedZooms();
                if (!suppressLevelSync) SyncLevelsToZoom();
                RefreshEstimates();
            }
        }

        public string ZoomHint
        {
            get
            {
                if (useAutoZoom) return Loc.T("自动（各级 = Level + 3）");
                int matched = MatchedLevel(imageZoom);
                return Loc.F("统一 Z{0} · 最高 Level {1}", imageZoom, matched);
            }
        }

        private int MatchedLevel(int zoom)
        {
            return Math.Clamp(zoom - 3, 9, target.MaxAfLevel());
        }

        private void SyncLevelsToZoom()
        {
            int finest = MatchedLevel(imageZoom);
            var selected = Layers.Where(l => l.IsSelected && l.IsEnabled).Select(l => l.Level).ToList();
            int floor = selected.Count > 0 ? Math.Min(selected.Min(), finest) : finest;

            bool changed = false;
            foreach (LevelOption layer in Layers)
            {
                bool select = layer.IsEnabled && layer.Level >= floor && layer.Level <= finest;
                if (layer.IsSelected != select)
                {
                    layer.IsSelected = select;
                    changed = true;
                }
            }
            if (changed)
            {
                PersistLevels();
                if (!IsRunning)
                {
                    int count = Layers.Count(l => l.IsSelected);
                    StatusMessage = floor == finest
                        ? Loc.F("影像 Z{0} → 已自动选中 Level {1}", imageZoom, finest)
                        : Loc.F("影像 Z{0} → 输出 Level {1}–{2}（{3} 级）", imageZoom, floor, finest, count);
                }
            }
        }

        private void UpdateInheritedZooms()
        {
            foreach (LevelOption layer in Layers)
            {
                int zoom = useAutoZoom ? MosaicComposer.AutoZoom(layer.Level) : imageZoom;
                layer.InheritedZoom = Math.Clamp(zoom, 2, MaxZoomFor(layer.Level));
            }
        }

        public bool IsRunning
        {
            get { return isRunning; }
            private set
            {
                if (isRunning == value) return;
                isRunning = value;
                OnPropertyChanged("IsRunning");
                StartCommand.RaiseCanExecuteChanged();
                DownloadBuildingsCommand.RaiseCanExecuteChanged();
                CancelCommand.RaiseCanExecuteChanged();
                ClearSelectionCommand.RaiseCanExecuteChanged();
                BrowseOutputCommand.RaiseCanExecuteChanged();
                ClearCacheCommand.RaiseCanExecuteChanged();
                SearchCityCommand.RaiseCanExecuteChanged();
                ShowConfigCommand.RaiseCanExecuteChanged();
            }
        }

        public double Progress
        {
            get { return progress; }
            private set { progress = value; OnPropertyChanged("Progress"); }
        }

        public string StatusMessage
        {
            get { return statusMessage; }
            private set { statusMessage = value; OnPropertyChanged("StatusMessage"); }
        }

        public string DetailMessage
        {
            get { return detailMessage; }
            private set { detailMessage = value; OnPropertyChanged("DetailMessage"); }
        }

        public bool IsTaskView
        {
            get { return isTaskView; }
            private set
            {
                if (isTaskView == value) return;
                isTaskView = value;
                OnPropertyChanged("IsTaskView");
            }
        }

        public string TaskStatus
        {
            get { return Loc.T(taskStatus); }
            private set { taskStatus = value; OnPropertyChanged("TaskStatus"); }
        }

        public string TaskStage
        {
            get { return Loc.T(taskStage); }
            private set { taskStage = value; OnPropertyChanged("TaskStage"); }
        }

        public int TaskStageIndex
        {
            get { return taskStageIndex; }
            private set { taskStageIndex = value; OnPropertyChanged("TaskStageIndex"); }
        }

        public string TaskPercentText
        {
            get { return taskPercentText; }
            private set { taskPercentText = value; OnPropertyChanged("TaskPercentText"); }
        }

        public string TaskDownloadText
        {
            get { return taskDownloadText; }
            private set { taskDownloadText = value; OnPropertyChanged("TaskDownloadText"); }
        }

        public string TaskConvertText
        {
            get { return taskConvertText; }
            private set { taskConvertText = value; OnPropertyChanged("TaskConvertText"); }
        }

        public string TaskSpeedText
        {
            get { return taskSpeedText; }
            private set { taskSpeedText = value; OnPropertyChanged("TaskSpeedText"); }
        }

        public string TaskElapsedText
        {
            get { return taskElapsedText; }
            private set { taskElapsedText = value; OnPropertyChanged("TaskElapsedText"); }
        }

        public string TaskCurrentText
        {
            get { return taskCurrentText; }
            private set { taskCurrentText = value; OnPropertyChanged("TaskCurrentText"); }
        }

        public string TaskInfoText
        {
            get { return taskInfoText; }
            private set { taskInfoText = value; OnPropertyChanged("TaskInfoText"); }
        }

        public string TaskOutputPath
        {
            get { return taskOutputPath; }
            private set
            {
                taskOutputPath = value;
                OnPropertyChanged("TaskOutputPath");
                OpenTaskOutputCommand.RaiseCanExecuteChanged();
            }
        }

        public RelayCommand StartCommand { get; private set; }
        public RelayCommand CancelCommand { get; private set; }
        public RelayCommand ClearSelectionCommand { get; private set; }
        public RelayCommand BrowseOutputCommand { get; private set; }
        public RelayCommand BrowseSceneryCommand { get; private set; }
        public RelayCommand BrowseFsgCommand { get; private set; }
        public RelayCommand OpenOutputCommand { get; private set; }
        public RelayCommand ToggleThemeCommand { get; private set; }
        public RelayCommand ClearCacheCommand { get; private set; }
        public RelayCommand UseAllLevelsCommand { get; private set; }
        public RelayCommand UseNoLevelsCommand { get; private set; }
        public RelayCommand ShowConfigCommand { get; private set; }
        public RelayCommand OpenTaskOutputCommand { get; private set; }
        public RelayCommand GridLevelMinusCommand { get; private set; }
        public RelayCommand GridLevelPlusCommand { get; private set; }
        public RelayCommand ElevationLevelMinusCommand { get; private set; }
        public RelayCommand ElevationLevelPlusCommand { get; private set; }
        public RelayCommand BrowseOriginalsCommand { get; private set; }
        public RelayCommand SearchCityCommand { get; private set; }
        public RelayCommand DownloadBuildingsCommand { get; private set; }

        public event EventHandler SourceChanged = delegate { };
        public event EventHandler ThemeChanged = delegate { };

        public AppSettings Settings
        {
            get { return settings; }
        }

        public void SaveSettings()
        {
            settings.Save();
        }

        public string Language
        {
            get { return settings.Language; }
        }

        public void SetLanguage(string language)
        {
            string next = string.Equals(language, Loc.English, StringComparison.OrdinalIgnoreCase)
                ? Loc.English
                : Loc.Chinese;
            settings.Language = next;
            settings.Save();
            Loc.Language = next;
            RefreshLocalizedText();
        }

        private void RefreshLocalizedText()
        {
            OnPropertyChanged(string.Empty);
            RefreshSources();
            RefreshEstimates();
            OnPropertyChanged("SelectionVersion");
            UpdateTaskStatTexts();
            if (currentJob != null)
            {
                TaskInfoText = BuildTaskInfo(currentJob);
            }

            if (taskStatus == "已完成" || taskStatus == "部分完成")
            {
                TaskCurrentText = taskFailed > 0
                    ? Loc.F("{0} 个区块失败", taskFailed)
                    : Loc.T("全部区块生成成功");
            }
            else if (taskStatus == "已取消")
            {
                TaskCurrentText = Loc.T("任务已取消");
            }
            else if (taskStatus == "失败")
            {
                TaskCurrentText = StatusMessage;
            }
            else if (!IsRunning)
            {
                StatusMessage = Loc.T("在地图上拖拽框选区域，选择级别后点击“开始生成”。");
            }
        }

        private void RefreshSources()
        {
            string selectedId = selectedSource != null ? selectedSource.Id : settings.SourceId;
            List<MapSource> items = MapSources.All.ToList();
            Sources.Clear();
            foreach (MapSource source in items)
            {
                Sources.Add(source);
            }

            selectedSource = items.FirstOrDefault(s => string.Equals(s.Id, selectedId, StringComparison.OrdinalIgnoreCase))
                             ?? items.FirstOrDefault();
            OnPropertyChanged("SelectedSource");
            OnPropertyChanged("SourceHint");
            OnPropertyChanged("NeedsKey");
        }

        private void UpdateTaskStatTexts()
        {
            TaskDownloadText = Loc.F("{0} · {1} 张影像", FormatSize(taskDownloadedBytes), taskDownloadedTiles);
            TaskConvertText = Loc.F("{0} / {1} 瓦片 · {2}", taskDone, taskTotal, FormatSize(taskOutputBytes));
        }

        private string BuildTaskInfo(SceneryJob job)
        {
            string text = Loc.F(
                "区域  {0:F4}°N / {1:F4}°S / {2:F4}°W / {3:F4}°E\n图源  {4}\n级别  {5}\n目标  {6}\n输出  {7}",
                job.North, job.South, job.West, job.East,
                job.Source != null ? job.Source.DisplayName : "—",
                string.Join(" / ", job.Levels.Select(l => "L" + l)),
                job.Target.DisplayName(),
                job.OutputDirectory);
            if (job.GenerateElevation)
            {
                text += "\n" + Loc.F("高程  L{0}{1}", job.ElevationLevel,
                    job.GenerateBuildings ? Loc.T(" + 建筑体块") : "");
            }
            return text;
        }

        // 👇 新增：自动重启救命逻辑
        public void AutoRestartOnDeadlock()
        {
            if (currentJob != null) 
            {
                currentJob.AutoRestartAttempt = 1; // 标记已经自动重启过
            }

            // 1. 内部取消当前任务
            if (cancellation != null && !cancellation.IsCancellationRequested)
            {
                cancellation.Cancel();
            }

            // 2. 给系统 1 秒钟时间清理旧线程和通道
            Task.Delay(1000).ContinueWith(t =>
            {
                System.Windows.Application.Current?.Dispatcher.Invoke(async () =>
                {
                    // 3. 重新调用 StartAsync 进行断点续做
                    // 因为底下已经做了 SkipExisting，所以它会光速跳过已经下好的图，直奔最后那张图
                    if (!IsRunning)
                    {
                        await StartAsync();
                    }
                });
            });
        }

        private async Task ExecuteSearchCityAsync()
        {
            if (string.IsNullOrWhiteSpace(SearchCityName) || isSearching) return;
            
            IsSearching = true;
            string queryName = SearchCityName.Trim();
            StatusMessage = Loc.F("正在搜索 {0} ...", queryName);

            double centerLat = 0, centerLon = 0;
            bool found = false;

            using (var client = new HttpClient())
            {
                client.Timeout = TimeSpan.FromSeconds(15);
                client.DefaultRequestHeaders.Add("User-Agent", "AeroSceneryNG/2.34");

                try
                {
                    if (settings.SearchProvider == 1) // 高德
                    {
                        if (string.IsNullOrWhiteSpace(settings.AmapApiKey))
                        {
                            StatusMessage = Loc.T("请在设置中填写高德 API Key！");
                            IsSearching = false;
                            return;
                        }
                        string url = $"https://restapi.amap.com/v3/config/district?keywords={Uri.EscapeDataString(queryName)}&subdistrict=0&extensions=all&key={settings.AmapApiKey}";
                        string json = await client.GetStringAsync(url);
                        using (var doc = JsonDocument.Parse(json))
                        {
                            var root = doc.RootElement;
                            if (root.GetProperty("status").GetString() == "1" && root.GetProperty("districts").GetArrayLength() > 0)
                            {
                                var district = root.GetProperty("districts")[0];
                                string polyline = district.GetProperty("polyline").GetString();
                                string centerStr = district.GetProperty("center").GetString();

                                List<(double Lon, double Lat)> polygonPoints = new List<(double, double)>();

                                if (!string.IsNullOrEmpty(centerStr))
                                {
                                    var c = centerStr.Split(',');
                                    centerLon = double.Parse(c[0], System.Globalization.CultureInfo.InvariantCulture);
                                    centerLat = double.Parse(c[1], System.Globalization.CultureInfo.InvariantCulture);
                                }

                                if (!string.IsNullOrEmpty(polyline))
                                {
                                    foreach (var pair in polyline.Split(';'))
                                    {
                                        var latLon = pair.Split(',');
                                        if (latLon.Length == 2)
                                        {
                                            polygonPoints.Add((
                                                double.Parse(latLon[0], System.Globalization.CultureInfo.InvariantCulture),
                                                double.Parse(latLon[1], System.Globalization.CultureInfo.InvariantCulture)
                                            ));
                                        }
                                    }
                                }

                                if (polygonPoints.Count > 0)
                                {
                                    SelectCellsByPolygon(polygonPoints);
                                    MapCenterChanged?.Invoke(centerLat, centerLon);
                                    StatusMessage = Loc.F("已按真实边界选中 {0}。", queryName);
                                    IsSearching = false;
                                    return;
                                }
                            }
                        }
                    }
                    else if (settings.SearchProvider == 2) // uapis
                    {
                        string url = $"https://uapis.cn/api/v1/misc/district?keywords={Uri.EscapeDataString(queryName)}";
                        string json = await client.GetStringAsync(url);
                        using (var doc = JsonDocument.Parse(json))
                        {
                            var root = doc.RootElement;
                            if (root.TryGetProperty("results", out var results) && results.GetArrayLength() > 0)
                            {
                                var center = results[0].GetProperty("center");
                                centerLat = center.GetProperty("lat").GetDouble();
                                centerLon = center.GetProperty("lng").GetDouble();
                                found = true;
                            }
                        }
                    }
                    else // Photon
                    {
                        string url = $"https://photon.komoot.io/api/?q={Uri.EscapeDataString(queryName)}&limit=1";
                        string json = await client.GetStringAsync(url);
                        using (var doc = JsonDocument.Parse(json))
                        {
                            var features = doc.RootElement.GetProperty("features");
                            if (features.GetArrayLength() > 0)
                            {
                                var coords = features[0].GetProperty("geometry").GetProperty("coordinates");
                                centerLon = coords[0].GetDouble();
                                centerLat = coords[1].GetDouble();
                                found = true;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    StatusMessage = Loc.F("搜索接口连接失败：{0}", ex.Message);
                    IsSearching = false;
                    return;
                }
            }

            if (found && Math.Abs(centerLat) > 0.01 && Math.Abs(centerLon) > 0.01)
            {
                // 兜底：如果不是高德，或者高德没返回边界，就用矩形框
                double delta = 1.2;
                double north = centerLat + delta;
                double south = centerLat - delta;
                double east = centerLon + delta;
                double west = centerLon - delta;

                GridLevel = 9;
                var bounds = new GeoBounds(north, south, east, west);
                
                ClearSelection(); 
                SetSelection(bounds);
                
                SelectionVersion++;
                OnPropertyChanged("SelectionVersion");
                MapCenterChanged?.Invoke(centerLat, centerLon);
                
                StatusMessage = Loc.F("已选中 {0} 及周边区域。", queryName);
            }
            else
            {
                StatusMessage = Loc.F("未能获取到“{0}”的位置，请尝试更换搜索服务。", queryName);
            }

            IsSearching = false;
        }

                private void SelectCellsByPolygon(List<(double Lon, double Lat)> polygon)
        {
            int level = GridLevel;

            double minLon = polygon.Min(p => p.Lon);
            double maxLon = polygon.Max(p => p.Lon);
            double minLat = polygon.Min(p => p.Lat);
            double maxLat = polygon.Max(p => p.Lat);

            int minGridX = Afs2Grid.TileX(minLon, level);
            int maxGridX = Afs2Grid.TileX(maxLon, level);
            int minGridY = Afs2Grid.TileY(minLat, level);
            int maxGridY = Afs2Grid.TileY(maxLat, level);

            selectionCells.Clear();

            for (int gx = minGridX; gx <= maxGridX; gx++)
            {
                for (int gy = minGridY; gy <= maxGridY; gy++)
                {
                    double lonWest = Afs2Grid.LonAtGridX(gx, level);
                    double lonEast = Afs2Grid.LonAtGridX(gx + 1, level);
                    double latNorth = Afs2Grid.LatAtGridY(gy, level);
                    double latSouth = Afs2Grid.LatAtGridY(gy + 1, level);
                    
                    double centerLon = (lonWest + lonEast) / 2;
                    double centerLat = (latNorth + latSouth) / 2;

                    // 👇 核心修复：判定中心点、四个角、甚至一条边的中点，只要有一点在范围内，就选中！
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
                    {
                        selectionCells.Add(TileSelection.CellAt(centerLat, centerLon, level));
                    }
                }
            }

            selection = UnionOfCells(selectionCells);
            HasSelection = selectionCells.Count > 0;
            
            OnPropertyChanged("SelectionText");
            OnPropertyChanged("SelectionGridText");
            SelectionVersion++;
            OnPropertyChanged("SelectionVersion");
            RefreshEstimates();
        }

        private bool IsPointInPolygon(double lon, double lat, List<(double Lon, double Lat)> polygon)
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

        public void SetSelection(GeoBounds bounds)
        {
            selectionCells.Clear();
            if (bounds.IsValid)
            {
                foreach (SelectionCell cell in TileSelection.CellsForBounds(bounds.North, bounds.South,
                             bounds.East, bounds.West, gridLevel))
                {
                    selectionCells.Add(cell);
                }
            }

            selection = UnionOfCells(selectionCells);
            HasSelection = bounds.IsValid && selectionCells.Count > 0;
            OnPropertyChanged("SelectionText");
            OnPropertyChanged("SelectionGridText");
            SelectionVersion++;
            OnPropertyChanged("SelectionVersion");
            RefreshEstimates();
        }

        public void ToggleCell(double latitude, double longitude)
        {
            if (IsRunning) return;

            SelectionCell cell = TileSelection.CellAt(latitude, longitude, gridLevel);
            if (!selectionCells.Add(cell))
            {
                selectionCells.Remove(cell);
            }

            selection = UnionOfCells(selectionCells);
            HasSelection = selectionCells.Count > 0;
            OnPropertyChanged("HasSelection");
            OnPropertyChanged("SelectionText");
            OnPropertyChanged("SelectionGridText");
            SelectionVersion++;
            OnPropertyChanged("SelectionVersion");
            RefreshEstimates();
        }

        public void SetCompletedCells(HashSet<SelectionCell> cells)
        {
            completedCells.Clear();
            if (cells != null)
            {
                foreach (SelectionCell cell in cells) completedCells.Add(cell);
            }
            completedCount = completedCells.Count;
            OnPropertyChanged("CompletedText");
            OnPropertyChanged("SelectionVersion");
        }

        public void ClearSelection()
        {
            selectionCells.Clear();
            hasSelection = false;
            selection = default(GeoBounds);
            OnPropertyChanged("HasSelection");
            OnPropertyChanged("SelectionText");
            OnPropertyChanged("SelectionGridText");
            SelectionVersion++;
            OnPropertyChanged("SelectionVersion");
            RefreshEstimates();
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
            return any ? new GeoBounds(north, south, east, west) : default(GeoBounds);
        }

        private void RefreshEstimates()
        {
            if (!hasSelection)
            {
                EstimateText = Loc.T("拖拽地图框选，或单击网格微调");
                OnPropertyChanged("EstimateText");
                StartCommand.RaiseCanExecuteChanged();
                return;
            }

            int totalTiles = 0;
            double metresPerPixel = 0;
            List<int> levels = SelectedLevels();
            totalTiles = TileSelection.Count(selectionCells, levels);
            foreach (var layer in Layers.Where(l => l.IsSelected))
            {
                metresPerPixel = Math.Max(metresPerPixel, Afs2Grid.MetresPerPixel(layer.Level, selection.CenterLat));
            }

            if (totalTiles == 0)
            {
                EstimateText = Loc.T("请至少选择一个级别");
            }
            else
            {
                double megabytes = totalTiles * 2.2;
                string size = megabytes < 10.0 ? megabytes.ToString("F1") + " MB" : megabytes.ToString("F0") + " MB";
                EstimateText = Loc.F("{0} 个瓦片 · 最细 {1:F1} m/px · 约 {2}", totalTiles, metresPerPixel, size);
            }

            OnPropertyChanged("EstimateText");
            StartCommand.RaiseCanExecuteChanged();
        }

        private List<int> SelectedLevels()
        {
            var levels = Layers.Where(l => l.IsSelected).Select(l => l.Level).OrderBy(l => l).ToList();
            if (levels.Count == 0) levels.Add(13);
            return levels;
        }

        private void SetAllLevels(bool value)
        {
            foreach (var layer in Layers) layer.IsSelected = value;
            PersistLevels();
        }

        private void NudgeZoom(int level, int delta)
        {
            var option = Layers.FirstOrDefault(l => l.Level == level);
            if (option == null) return;
            int baseline = option.ImageZoom > 0 ? option.ImageZoom : MosaicComposer.AutoZoom(level);
            SetLevelZoom(level, Math.Max(8, Math.Min(MaxZoomFor(level), baseline + delta)));
        }

        private void SetLevelZoom(int level, int zoom)
        {
            var option = Layers.FirstOrDefault(l => l.Level == level);
            if (option == null) return;
            option.ImageZoom = Math.Clamp(zoom, 0, MaxZoomFor(level));
            PersistLevels();
        }

        /// <summary>
        /// Highest image zoom this level may request: the target's ceiling and the level's own
        /// source-tile budget, whichever is lower. Anything higher would be clamped again by
        /// <see cref="SceneryJob.ResolveZoom"/>, so showing it would only mislead.
        /// </summary>
        private int MaxZoomFor(int level)
        {
            return Math.Min(target.MaxImageZoom(), MosaicComposer.MaxZoomForLevel(level));
        }

        private void PersistLevels()
        {
            settings.Levels = Layers.Where(l => l.IsSelected).Select(l => l.Level).ToArray();
            settings.LevelZooms = Layers.Where(l => l.ImageZoom > 0)
                                        .ToDictionary(l => l.Level, l => l.ImageZoom);
            settings.Save();
            RefreshEstimates();
        }

        private void ClampZoomsForTarget()
        {
            int maxLevel = target.MaxAfLevel();
            int maxZoom = target.MaxImageZoom();
            foreach (var layer in Layers)
            {
                layer.IsEnabled = layer.Level <= maxLevel;
                if (!layer.IsEnabled && layer.IsSelected)
                {
                    layer.IsSelected = false;
                }
                int levelCap = Math.Min(maxZoom, MosaicComposer.MaxZoomForLevel(layer.Level));
                if (layer.ImageZoom > levelCap)
                {
                    layer.ImageZoom = levelCap;
                }
            }
            PersistLevels();
            OnPropertyChanged("ZoomHint");

            int max = target.MaxImageZoom();
            bool previousSuppress = suppressLevelSync;
            suppressLevelSync = true;
            try
            {
                if (imageZoom > max) ImageZoom = max;
                foreach (var layer in Layers)
                {
                    int levelCap = Math.Min(max, MosaicComposer.MaxZoomForLevel(layer.Level));
                    if (layer.ImageZoom > levelCap) layer.ImageZoom = levelCap;
                }
            }
            finally
            {
                suppressLevelSync = previousSuppress;
            }
            UpdateInheritedZooms();
        }

        private void NudgeGridLevel(int delta)
        {
            GridLevel = gridLevel + delta;
        }

        private void NudgeElevationLevel(int delta)
        {
            ElevationLevel = elevationLevel + delta;
        }

        private async Task DownloadBuildingsAsync()
        {
            if (IsRunning) return;
            if (!HasSelection)
            {
                StatusMessage = Loc.T("请先在地图上框选区域");
                return;
            }

            IsRunning = true;
            StatusMessage = Loc.T("下载建筑轮廓（Overture Maps 优先）…");
            try
            {
                string root = Path.Combine(cache.RootDirectory, "buildings");
                List<BuildingFootprint> list = await OsmBuildings.LoadAsync(
                    selection.North, selection.South, selection.East, selection.West, root);
                if (list.Count == 0)
                {
                    StatusMessage = string.IsNullOrWhiteSpace(OsmBuildings.LastError) && !string.IsNullOrEmpty(OsmBuildings.LastSource)
                        ? Loc.F("该区域在 {0} 中没有建筑轮廓", OsmBuildings.LastSource)
                        : Loc.F("未获取到建筑轮廓：{0}",
                            string.IsNullOrWhiteSpace(OsmBuildings.LastError) ? "数据源无返回" : OsmBuildings.LastError);
                    return;
                }

                string file = Path.Combine(root,
                    string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "buildings_{0:F3}_{1:F3}.json", selection.South, selection.West));
                OsmBuildings.SaveSimple(list, file);
                BuildingsFile = file;
                GenerateBuildings = true;
                StatusMessage = Loc.F("已从 {1} 下载 {0} 个建筑轮廓", list.Count,
                    string.IsNullOrEmpty(OsmBuildings.LastSource) ? "Overture/Overpass" : OsmBuildings.LastSource);
            }
            catch (Exception ex)
            {
                StatusMessage = Loc.F("建筑轮廓下载失败：{0}", ex.Message);
            }
            finally
            {
                IsRunning = false;
            }
        }

        private string CacheRoot()
        {
            return string.IsNullOrWhiteSpace(cacheDirectory)
                ? ImageryCache.DefaultCacheDirectory
                : cacheDirectory;
        }

        private void RecreateCache()
        {
            ImageryCache old = cache;
            resourceUsage.Configure(downloadThreads, settings.WorkerThreads);
            cache = new ImageryCache(CacheRoot(), downloadThreads);
            cache.AttachResourceUsage(resourceUsage);
            builder = new SceneryBuilder(cache, resourceUsage);
            try { old.Dispose(); } catch { }
            OnPropertyChanged("CachePathText");
            NotifyResourceUsageChanged();
            RefreshCacheSize();
        }

        private void ApplyCacheLimit()
        {
            if (!autoCleanCache || cacheLimitMb <= 0) return;
            try
            {
                cache.EnforceLimit((long)cacheLimitMb * 1048576L);
                RefreshCacheSize();
            }
            catch (Exception ex)
            {
                StatusMessage = "清理缓存失败：" + ex.Message;
            }
        }

        public async Task RefreshCompletedAsync()
        {
            int version = ++completedScanVersion;
            try
            {
                string output = outputDirectory;
                SceneryTarget scanTarget = target;
                HashSet<SelectionCell> cells = await Task.Run(() => CompletedScans.Scan(output, scanTarget));
                if (version != completedScanVersion) return;
                SetCompletedCells(cells);
            }
            catch
            {
            }
        }

        private void BrowseOriginals()
        {
            string chosen = PickFolder("选择原图输出目录", originalImagesDirectory);
            if (chosen != null) OriginalImagesDirectory = chosen;
        }

        private async Task StartAsync()
        {
            if (!HasSelection || IsRunning) return;

            MapSources.TiandituKey = TiandituKey ?? "";
            MapSources.MapboxKey = MapboxKey ?? "";

            var levelZooms = Layers.Where(l => l.ImageZoom > 0)
                                    .ToDictionary(l => l.Level, l => l.ImageZoom);

            // Building data: a file chosen in settings wins; otherwise fall back to a single
            // OSM PBF or Overpass JSON already dropped into Documents\AeroSceneryNG\buildings.
            string effectiveBuildings = buildingsFile ?? "";
            if (generateBuildings && string.IsNullOrWhiteSpace(effectiveBuildings))
            {
                string autoDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "AeroSceneryNG", "buildings");
                if (Directory.Exists(autoDir))
                {
                    var pbfs = Directory.GetFiles(autoDir, "*.osm.pbf");
                    if (pbfs.Length == 1)
                    {
                        effectiveBuildings = pbfs[0];
                    }
                    else if (pbfs.Length == 0)
                    {
                        var jsons = Directory.GetFiles(autoDir, "*.json");
                        if (jsons.Length == 1)
                        {
                            effectiveBuildings = jsons[0];
                        }
                    }

                    if (!string.IsNullOrEmpty(effectiveBuildings))
                    {
                        BuildingsFile = effectiveBuildings;
                    }
                }
            }

            if (generateBuildings && string.IsNullOrWhiteSpace(effectiveBuildings))
            {
                string checkDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "AeroSceneryNG", "buildings");
                if (Directory.Exists(checkDir) &&
                    Directory.GetFiles(checkDir, "*.osm.pbf").Length > 1)
                {
                    StatusMessage = Loc.T("检测到多个离线 PBF，请在设置中选择对应的城市文件");
                    return;
                }
            }

            var job = new SceneryJob
            {
                Source = selectedSource,
                North = selection.North,
                South = selection.South,
                East = selection.East,
                West = selection.West,
                Levels = SelectedLevels(),
                LevelZooms = levelZooms,
                SelectedCells = selectionCells.ToList(),
                SelectionLevel = gridLevel,
                ImageZoom = useAutoZoom ? -1 : imageZoom,
                OutputDirectory = outputDirectory,
                SaveOriginalImages = saveOriginalImages,
                OriginalImagesDirectory = originalImagesDirectory,
                Target = target,
                InstallIntoScenery = installIntoScenery,
                SceneryDirectory = sceneryDirectory,
                FsgDirectory = fsgDirectory,
                PackageTme = packageTme,
                GenerateElevation = generateElevation,
                ElevationLevel = elevationLevel,
                GenerateBuildings = generateBuildings,
                BuildingsFile = effectiveBuildings,
                SceneryName = AppSettings.SanitiseName(sceneryName),
                SkipExisting = skipExisting,
                DownloadThreads = downloadThreads,
                Codec = TtcCodec.Lzham,
                Tuning = ImageTuningOptions.FromSettings(settings),
                PackerType = settings.PackerType,
                PackerPath = settings.CustomPackerPath,
                AutoRestartAttempt = currentJob?.AutoRestartAttempt ?? 0 // 👈 继承之前的重试次数
            };

            currentJob = job;
            cancellation = new CancellationTokenSource();
            TaskLogs.Clear();
            taskDownloadedBytes = 0;
            taskDownloadedTiles = 0;
            taskOutputBytes = 0;
            taskDone = 0;
            taskTotal = 0;
            taskFailed = 0;
            TaskStatus = "准备中";
            TaskStage = "准备";
            TaskStageIndex = 0;
            TaskPercentText = "0%";
            TaskDownloadText = Loc.T("0 张 · 0 MB");
            TaskConvertText = Loc.T("0 / 0 瓦片");
            TaskSpeedText = "0 MB/s";
            TaskElapsedText = "00:00";
            TaskCurrentText = Loc.T("正在规划区块…");
            TaskOutputPath = "";
            lastSpeed = 0;
            lastSpeedBytes = 0;
            lastSpeedAt = DateTime.UtcNow;
            TaskInfoText = BuildTaskInfo(job);

            IsTaskView = true;
            IsRunning = true;
            Progress = 0;
            StatusMessage = Loc.T("开始生成…");
            DetailMessage = "";
            AddTaskLog(Loc.F("开始生成 · {0} · {1}",
                selectedSource != null ? selectedSource.DisplayName : "—",
                string.Join(",", SelectedLevels().Select(l => "L" + l))));

            var reporter = new Progress<SceneryProgress>(p =>
            {
                Progress = p.Fraction;
                StatusMessage = p.Message;
                TaskPercentText = (p.Fraction * 100).ToString("F0") + "%";
                TaskStage = string.IsNullOrEmpty(p.Stage) ? "下载并转换" : p.Stage;
                TaskStageIndex = StageIndex(p.Stage);
                TaskStatus = p.Stage == "完成" ? (p.Failed > 0 ? "部分完成" : "已完成") : "生成中";
                taskDownloadedBytes = p.DownloadedBytes;
                taskDownloadedTiles = p.DownloadedTiles;
                taskOutputBytes = p.BytesDownloaded;
                taskDone = p.Done;
                taskTotal = p.Total;
                taskFailed = p.Failed;
                UpdateTaskStatTexts();
                TaskElapsedText = TimeSpan.FromSeconds(p.ElapsedSeconds).ToString(@"mm\:ss");
                if (!string.IsNullOrEmpty(p.CurrentTile)) TaskCurrentText = p.CurrentTile;

                DateTime now = DateTime.UtcNow;
                double seconds = (now - lastSpeedAt).TotalSeconds;
                if (seconds >= 0.35)
                {
                    double instant = Math.Max(0, p.DownloadedBytes - lastSpeedBytes) / seconds;
                    lastSpeed = lastSpeed <= 0 ? instant : lastSpeed * 0.55 + instant * 0.45;
                    lastSpeedBytes = p.DownloadedBytes;
                    lastSpeedAt = now;
                    TaskSpeedText = FormatSpeed(lastSpeed);
                }

                if (!string.IsNullOrEmpty(p.Message))
                    AddTaskLog(p.Message);
            });

            try
            {
                ScenerySummary summary = await builder.RunAsync(job, reporter, cancellation.Token);
                ApplyCacheLimit();
                _ = RefreshCompletedAsync();
                Progress = 1;
                TaskPercentText = "100%";
                TaskStageIndex = 3;
                TaskStage = "完成";
                taskFailed = summary.Failed;
                TaskStatus = summary.Failed > 0 ? "部分完成" : "已完成";
                TaskCurrentText = summary.Failed > 0
                    ? Loc.F("{0} 个区块失败", summary.Failed)
                    : Loc.T("全部区块生成成功");
                StatusMessage = Loc.F("完成：{0} 个瓦片，用时 {1:F0} 秒", summary.Tiles, summary.Elapsed.TotalSeconds);
                string detail = summary.Failed > 0 ? Loc.F("{0} 个失败", summary.Failed) : Loc.T("全部成功");
                if (!string.IsNullOrEmpty(summary.TmePath)) detail += Loc.T(" · 已打包 TME");
                if (summary.ElevationTiles > 0) detail += Loc.F(" · 高程 {0} 瓦片", summary.ElevationTiles);
                DetailMessage = detail;
                TaskOutputPath = summary.Fs4ImagesDirectory ?? summary.FsgImagesDirectory ?? OutputDirectory;
                AddTaskLog(StatusMessage);

                foreach (string error in summary.Errors.Take(50)) AddTaskLog(Loc.F("失败：{0}", error));
                OnPropertyChanged("OutputDirectory");
            }
            catch (OperationCanceledException)
            {
                TaskStatus = "已取消";
                StatusMessage = Loc.T("已取消");
                TaskCurrentText = Loc.T("任务已取消");
                AddTaskLog(Loc.T("任务已取消"));
            }
            catch (Exception ex)
            {
                TaskStatus = "失败";
                StatusMessage = Loc.F("生成失败：{0}", ex.Message);
                TaskCurrentText = ex.Message;
                AddTaskLog(Loc.F("生成失败：{0}", ex.Message));
            }
            finally
            {
                IsRunning = false;
                cancellation.Dispose();
                cancellation = null;
                StartCommand.RaiseCanExecuteChanged();
            }
        }

        private static int StageIndex(string stage)
        {
            switch (stage)
            {
                case "准备": return 0;
                case "安装":
                case "打包": return 2;
                case "完成": return 3;
                default: return 1;
            }
        }

        private void AddTaskLog(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            if (TaskLogs.Count > 0 && TaskLogs[TaskLogs.Count - 1] == message) return;
            TaskLogs.Add(DateTime.Now.ToString("HH:mm:ss") + "  " + message);
            while (TaskLogs.Count > 400) TaskLogs.RemoveAt(0);
        }

        private static string FormatSize(long bytes)
        {
            if (bytes >= 1073741824) return (bytes / 1073741824.0).ToString("F2") + " GB";
            if (bytes >= 1048576) return (bytes / 1048576.0).ToString("F1") + " MB";
            if (bytes >= 1024) return (bytes / 1024.0).ToString("F0") + " KB";
            return bytes + " B";
        }

        private static string FormatSpeed(double bytesPerSecond)
        {
            if (bytesPerSecond >= 1048576) return (bytesPerSecond / 1048576.0).ToString("F1") + " MB/s";
            if (bytesPerSecond >= 1024) return (bytesPerSecond / 1024.0).ToString("F0") + " KB/s";
            return bytesPerSecond.ToString("F0") + " B/s";
        }

        private void Cancel()
        {
            var cts = cancellation;
            if (cts != null) cts.Cancel();
        }

        private void BrowseOutput()
        {
            string chosen = PickFolder(Loc.T("选择输出目录"), outputDirectory);
            if (chosen != null) OutputDirectory = chosen;
        }

        private void BrowseScenery()
        {
            string chosen = PickFolder(Loc.T("选择 Aerofly FS 4 的 scenery\\images 目录"), sceneryDirectory);
            if (chosen != null) SceneryDirectory = chosen;
        }

        private void BrowseFsg()
        {
            string chosen = PickFolder(Loc.T("选择手机 FSG 的 files 目录（可留空）"), fsgDirectory);
            if (chosen != null) FsgDirectory = chosen;
        }

        private static string PickFolder(string title, string initial)
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = title,
                Multiselect = false
            };
            try
            {
                if (!string.IsNullOrEmpty(initial) && Directory.Exists(initial))
                    dialog.InitialDirectory = initial;
            }
            catch { }

            return dialog.ShowDialog() == true ? dialog.FolderName : null;
        }

        private void OpenFolder(string path)
        {
            try
            {
                if (Directory.Exists(path)) Process.Start("explorer.exe", "\"" + path + "\"");
            }
            catch { }
        }

        private void ToggleTheme()
        {
            SetTheme(!IsDarkTheme);
        }

        public void SetTheme(bool dark)
        {
            string name = dark ? "Dark" : "Light";
            if (themeName == name) return;
            themeName = name;
            settings.Theme = name;
            settings.Save();
            OnPropertyChanged("ThemeName");
            OnPropertyChanged("IsDarkTheme");
            OnPropertyChanged("ThemeIcon");
            OnPropertyChanged("ThemeTip");
            ThemeChanged(this, EventArgs.Empty);
        }

        public void ClearCache()
        {
            try
            {
                cache.ClearDiskCache();
                cache.ClearMemory();
                RefreshCacheSize();
                StatusMessage = Loc.T("缓存已清空");
            }
            catch (Exception ex)
            {
                StatusMessage = Loc.F("清空缓存失败：{0}", ex.Message);
            }
        }

        public void RefreshCacheSize()
        {
            try
            {
                long bytes = cache.CacheSizeBytes();
                CacheSizeText = bytes >= 1073741824
                    ? string.Format("{0:F1} GB", bytes / 1073741824.0)
                    : string.Format("{0:F0} MB", bytes / 1048576.0);
            }
            catch { CacheSizeText = "—"; }
        }

        public void Shutdown()
        {
            settings.Levels = Layers.Where(l => l.IsSelected).Select(l => l.Level).ToArray();
            settings.Save();
            Cancel();
            cache.Dispose();
        }

        public event PropertyChangedEventHandler PropertyChanged;
        private void OnPropertyChanged(string name)
        {
            var handler = PropertyChanged;
            if (handler != null) handler(this, new PropertyChangedEventArgs(name));
        }
    }
}
