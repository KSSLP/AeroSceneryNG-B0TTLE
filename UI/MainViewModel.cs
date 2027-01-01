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
        private readonly SemaphoreSlim cacheMaintenanceGate = new SemaphoreSlim(1, 1);
        private CancellationTokenSource cacheScanCts;
        private Task cacheScanTask;
        private CancellationTokenSource cacheTrimCts;
        private Task cacheTrimTask;
        private CancellationTokenSource cancellation;

        private MapSource selectedSource;
        private GeoBounds selection;
        private bool hasSelection;
        private readonly HashSet<SelectionCell> selectionCells = new HashSet<SelectionCell>();
        private readonly HashSet<SelectionCell> completedCells = new HashSet<SelectionCell>();
        private List<(double Lat, double Lon)> selectionPolygon;
        private bool freehandSelectionMode;
        private int gridLevel;
        private int completedCount;
        private int cacheLimitMb;
        private string cacheDirectory;
        private bool autoCleanCache;
        private bool saveOriginalImages;
        private string originalImagesDirectory;
        private int completedScanVersion;
        private int cacheSizeVersion;
        private bool isClearingCache;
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
        private Task benchmarkTask;
        private CancellationTokenSource benchmarkCts;
        private string benchmarkFailedKey = "";
        private bool fullSpeedRun;
        private string estimateBasisText = "";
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

        private readonly ObservableCollection<QueueTaskItem> queueTasks = new ObservableCollection<QueueTaskItem>();
        private bool queueRunning;
        private bool queueCancelRequested;
        private bool autoRestartRequested;
        private string queueSummaryText = "";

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

            StartCommand = new RelayCommand(async () => await StartAsync(), () => HasSelection && !IsRunning && !isClearingCache && SelectedSource != null);
            CancelCommand = new RelayCommand(Cancel, () => IsRunning);
            ClearSelectionCommand = new RelayCommand(() => ClearSelection(), () => HasSelection && !IsRunning);
            BrowseOutputCommand = new RelayCommand(BrowseOutput, () => !IsRunning);
            BrowseSceneryCommand = new RelayCommand(BrowseScenery, () => !IsRunning);
            BrowseFsgCommand = new RelayCommand(BrowseFsg, () => !IsRunning);
            OpenOutputCommand = new RelayCommand(() => OpenFolder(OutputDirectory), () => Directory.Exists(OutputDirectory));
            ToggleThemeCommand = new RelayCommand(ToggleTheme, () => true);
            ClearCacheCommand = new RelayCommand(async () => await ClearCacheAsync(), () => !IsRunning && !queueRunning && !isClearingCache);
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
            DownloadBuildingsCommand = new RelayCommand(async () => await DownloadBuildingsAsync(), () => !IsRunning && !isClearingCache && target.SupportsTerrainFeatures());
            AddToQueueCommand = new RelayCommand(AddCurrentSelectionToQueue, () => HasSelection && QueueIdle && SelectedSource != null);
            RemoveQueueTaskCommand = new RelayCommand(p => RemoveQueueTask(p as QueueTaskItem), p => p is QueueTaskItem && QueueIdle);
            ClearQueueCommand = new RelayCommand(ClearQueue, () => QueueIdle && queueTasks.Count > 0);
            StartQueueCommand = new RelayCommand(async () => await RunQueueAsync(), () => QueueIdle && queueTasks.Count > 0);
            queueTasks.CollectionChanged += (s, e) =>
            {
                OnPropertyChanged("HasNoQueueTasks");
                OnPropertyChanged("HasQueueTasks");
                OnPropertyChanged("QueueCountText");
                RefreshQueueCommands();
            };
            LoadQueue();

            ClampZoomsForTarget();
            UpdateInheritedZooms();
            // Cache size/trimming is intentionally deferred until the settings page is opened or
            // a run finishes: a recursive walk over a large tile cache at launch makes the whole
            // app (and the map's own tile reads) compete with thousands of metadata operations.
            RefreshEstimates();
            _ = RefreshCompletedAsync();
        }

        public ObservableCollection<MapSource> Sources { get; private set; }
        public ObservableCollection<LevelOption> Layers { get; private set; }
        public ObservableCollection<string> TaskLogs { get; private set; }
        public ObservableCollection<QueueTaskItem> QueueTasks { get { return queueTasks; } }

        public bool HasNoQueueTasks
        {
            get { return queueTasks.Count == 0; }
        }

        public bool HasQueueTasks
        {
            get { return queueTasks.Count > 0; }
        }

        public string QueueCountText
        {
            get { return Loc.F("共 {0} 项", queueTasks.Count); }
        }

        public string QueueSummaryText
        {
            get { return queueSummaryText; }
            private set
            {
                queueSummaryText = value ?? "";
                OnPropertyChanged("QueueSummaryText");
                OnPropertyChanged("HasQueueSummary");
            }
        }

        public bool HasQueueSummary
        {
            get { return !string.IsNullOrEmpty(queueSummaryText); }
        }

        private bool QueueIdle
        {
            get { return !IsRunning && !queueRunning && !isClearingCache; }
        }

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
                AddToQueueCommand?.RaiseCanExecuteChanged();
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
            private set
            {
                if (hasSelection != value)
                {
                    hasSelection = value;
                    OnPropertyChanged("HasSelection");
                    AddToQueueCommand?.RaiseCanExecuteChanged();
                }
            }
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

        public string EstimateBasisText
        {
            get { return estimateBasisText; }
            private set { estimateBasisText = value ?? ""; OnPropertyChanged("EstimateBasisText"); }
        }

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
            get { return generateElevation && target.SupportsTerrainFeatures(); }
            set
            {
                generateElevation = value;
                settings.GenerateElevation = value;
                settings.Save();
                OnPropertyChanged("GenerateElevation");
                RefreshEstimates();
            }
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
                RefreshEstimates();
            }
        }

        public string ElevationLevelText
        {
            get { return Loc.F("地形 L{0}", elevationLevel); }
        }

        public bool GenerateBuildings
        {
            get { return generateBuildings && target.SupportsTerrainFeatures(); }
            set
            {
                generateBuildings = value;
                settings.GenerateBuildings = value;
                settings.Save();
                OnPropertyChanged("GenerateBuildings");
                RefreshEstimates();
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
                    List<(double Lat, double Lon)> polygon = selectionPolygon;
                    if (polygon != null && polygon.Count >= 3 && SetSelectionByPolygon(polygon))
                    {
                        return;
                    }

                    SetSelection(new GeoBounds(selection.North, selection.South, selection.East, selection.West));
                }
                else
                {
                    ClearSelection();
                }
            }
        }

        public bool GridSelectionMode
        {
            get { return !freehandSelectionMode; }
            set { if (value) SetFreehandSelectionMode(false); }
        }

        public bool FreehandSelectionMode
        {
            get { return freehandSelectionMode; }
            set { if (value) SetFreehandSelectionMode(true); }
        }

        private void SetFreehandSelectionMode(bool enabled)
        {
            if (freehandSelectionMode == enabled) return;
            freehandSelectionMode = enabled;
            OnPropertyChanged("GridSelectionMode");
            OnPropertyChanged("FreehandSelectionMode");
            OnPropertyChanged("SelectionModeHint");
            OnPropertyChanged("MapHintText");
        }

        public string SelectionModeHint
        {
            get
            {
                return Loc.T(freehandSelectionMode ? "圈选区域 · 自动生成" : "单击网格 · 拖拽框选");
            }
        }

        public string MapHintText
        {
            get
            {
                return Loc.T(freehandSelectionMode
                    ? "按住左键自由圈选 · 松开自动生成区域 · 右键平移 · 滚轮缩放"
                    : "左键拖拽框选 · 单击网格微调 · 右键平移 · 滚轮缩放");
            }
        }

        public IReadOnlyList<(double Lat, double Lon)> SelectionPolygon
        {
            get { return selectionPolygon; }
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
                OnPropertyChanged("SupportsTerrainFeatures");
                OnPropertyChanged("GenerateElevation");
                OnPropertyChanged("GenerateBuildings");
                DownloadBuildingsCommand?.RaiseCanExecuteChanged();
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
                        return Loc.T("手机版 · ETC2 纹理 · 最高 Level 14 / 影像 Z17 · 不支持高程/建筑");
                    case SceneryTarget.Both:
                        return Loc.T("两套文件 · 共用上限 Level 14 / 影像 Z17 · 高程/建筑仅写入 FS4");
                    default:
                        return Loc.T("电脑版 · DXT1 纹理 · 最高 Level 15 / 影像 Z19");
                }
            }
        }

        /// <summary>Elevation and building blocks only apply to the desktop FS4 half.</summary>
        public bool SupportsTerrainFeatures
        {
            get { return target.SupportsTerrainFeatures(); }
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
            if (IsRunning && resourceUsage.Step != ResourceUsageControl.Steps) fullSpeedRun = false;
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
                RefreshQueueCommands();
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
        public RelayCommand AddToQueueCommand { get; private set; }
        public RelayCommand RemoveQueueTaskCommand { get; private set; }
        public RelayCommand ClearQueueCommand { get; private set; }
        public RelayCommand StartQueueCommand { get; private set; }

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
            foreach (QueueTaskItem item in queueTasks) item.Refresh();
            OnPropertyChanged("QueueCountText");
            if (HasQueueSummary) UpdateQueueSummaryText();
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

            // 队列运行中：由队列循环重跑当前这一项，再继续后续任务。
            if (queueRunning)
            {
                autoRestartRequested = true;
                return;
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
                                    SetSelectionByPolygon(polygonPoints.Select(p => (p.Lat, p.Lon)).ToList());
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

        /// <summary>
        /// Selects every grid cell overlapped by a freehand lasso or district polygon.
        /// Coordinates are WGS84 degrees.
        /// </summary>
        public bool SetSelectionByPolygon(IReadOnlyList<(double Lat, double Lon)> polygon)
        {
            if (polygon == null || polygon.Count < 3) return false;

            List<SelectionCell> cells = TileSelection.CellsForPolygon(polygon, gridLevel);
            if (cells.Count == 0) return false;

            selectionPolygon = new List<(double Lat, double Lon)>(polygon);
            selectionCells.Clear();
            foreach (SelectionCell cell in cells)
            {
                selectionCells.Add(cell);
            }

            selection = UnionOfCells(selectionCells);
            HasSelection = true;
            OnPropertyChanged("SelectionText");
            OnPropertyChanged("SelectionGridText");
            SelectionVersion++;
            OnPropertyChanged("SelectionVersion");
            RefreshEstimates();
            return true;
        }

        public void SetSelection(GeoBounds bounds)
        {
            selectionPolygon = null;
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

            selectionPolygon = null;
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
            selectionPolygon = null;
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
                EstimateBasisText = "";
                OnPropertyChanged("EstimateText");
                StartCommand.RaiseCanExecuteChanged();
                return;
            }

            double metresPerPixel = 0;
            List<int> levels = SelectedLevels();
            foreach (var layer in Layers.Where(l => l.IsSelected))
            {
                metresPerPixel = Math.Max(metresPerPixel, Afs2Grid.MetresPerPixel(layer.Level, selection.CenterLat));
            }

            bool elevationSelected = GenerateElevation;
            bool buildingsSelected = elevationSelected && GenerateBuildings;
            SceneryEstimate estimate = SceneryEstimator.Estimate(selectionCells, levels, selection, target,
                elevationSelected, elevationLevel, outputDirectory, settings, buildingsSelected);

            if (estimate.Tiles == 0)
            {
                EstimateText = Loc.T("请至少选择一个级别");
                EstimateBasisText = "";
                OnPropertyChanged("EstimateText");
                StartCommand.RaiseCanExecuteChanged();
                return;
            }

            bool benchmarkPending = estimate.FullSpeedSeconds.HasValue || estimate.EncodeSeconds.HasValue
                ? false
                : EnsureBenchmark(estimate);

            var parts = new List<string>();
            if (estimate.Fs4Tiles > 0) parts.Add(Loc.F("FS4 {0}", FormatSize(estimate.Fs4Bytes)));
            if (estimate.FsgTiles > 0) parts.Add(Loc.F("FSG {0}", FormatSize(estimate.FsgBytes)));
            if (estimate.ElevationTiles > 0) parts.Add(Loc.F("高程 {0}", FormatSize(estimate.ElevationBytes)));
            string sizeText = parts.Count > 1
                ? Loc.F("约 {0}（{1}）", FormatSize(estimate.TotalBytes), string.Join(" + ", parts))
                : Loc.F("约 {0}", FormatSize(estimate.TotalBytes));

            string timeText;
            if (estimate.FullSpeedSeconds.HasValue)
            {
                timeText = Loc.F(" · 全速约 {0}", FormatDuration(estimate.FullSpeedSeconds.Value));
            }
            else if (estimate.EncodeSeconds.HasValue)
            {
                timeText = Loc.F(" · 全速编码约 {0}（不含下载）", FormatDuration(estimate.EncodeSeconds.Value));
            }
            else if (benchmarkPending)
            {
                timeText = Loc.T(" · 全速耗时实测中…");
            }
            else
            {
                timeText = Loc.T(" · 全速耗时待实测");
            }

            EstimateText = Loc.F("{0} 个瓦片 · 最细 {1:F1} m/px\n{2}{3}",
                estimate.Tiles, metresPerPixel, sizeText, timeText);
            EstimateBasisText = BuildEstimateBasis(estimate, benchmarkPending);

            OnPropertyChanged("EstimateText");
            StartCommand.RaiseCanExecuteChanged();
        }

        private int FullSpeedWorkers()
        {
            return settings.WorkerThreads > 0
                ? Math.Clamp(settings.WorkerThreads, 1, 16)
                : Math.Max(1, Environment.ProcessorCount);
        }

        private bool HasValidBenchmark(double rate)
        {
            return rate > 0
                && settings.BenchmarkWorkers == FullSpeedWorkers()
                && settings.BenchmarkCpuCount == Environment.ProcessorCount;
        }

        private bool EnsureBenchmark(SceneryEstimate estimate)
        {
            if (IsRunning) return false;
            bool needDxt1 = estimate.Fs4Tiles > 0 && !HasValidBenchmark(settings.BenchmarkDxt1TilesPerSecond);
            bool needEtc2 = estimate.FsgTiles > 0 && !HasValidBenchmark(settings.BenchmarkEtc2TilesPerSecond);
            if (!needDxt1 && !needEtc2) return false;
            if (benchmarkTask != null && !benchmarkTask.IsCompleted) return true;

            int workers = FullSpeedWorkers();
            string key = (needDxt1 ? "1" : "0") + (needEtc2 ? "1" : "0") + ":" + workers + ":" + Environment.ProcessorCount;
            if (string.Equals(benchmarkFailedKey, key, StringComparison.Ordinal)) return false;

            benchmarkCts?.Cancel();
            benchmarkCts = new CancellationTokenSource();
            benchmarkTask = RunBenchmarkAsync(needDxt1, needEtc2, workers, key, benchmarkCts.Token);
            return true;
        }

        private async Task RunBenchmarkAsync(bool needDxt1, bool needEtc2, int workers, string key, CancellationToken ct)
        {
            try
            {
                EncodingBenchmarkResult result = await EncodingBenchmark.RunAsync(needDxt1, needEtc2, workers, ct);
                if (ct.IsCancellationRequested) return;
                if (needDxt1 && result.Dxt1TilesPerSecond > 0) settings.BenchmarkDxt1TilesPerSecond = result.Dxt1TilesPerSecond;
                if (needEtc2 && result.Etc2TilesPerSecond > 0) settings.BenchmarkEtc2TilesPerSecond = result.Etc2TilesPerSecond;
                settings.BenchmarkWorkers = workers;
                settings.BenchmarkCpuCount = Environment.ProcessorCount;
                settings.Save();
                benchmarkFailedKey = "";
            }
            catch (OperationCanceledException) { }
            catch { benchmarkFailedKey = key; }
            finally
            {
                benchmarkTask = null;
            }
            RefreshEstimates();
        }

        private string BuildEstimateBasis(SceneryEstimate estimate, bool benchmarkPending)
        {
            string size = Loc.F(
                "大小：本机样本 FS4 {0} 个 / FSG {1} 个 / TTH {2} 个；无样本格式按项目实测参考值估算。",
                estimate.Dxt1SampleCount, estimate.Etc2SampleCount, estimate.TthSampleCount);
            string time;
            if (estimate.FullSpeedSeconds.HasValue)
            {
                time = Loc.F("耗时：按本机全速实测 {0:F2} 瓦片/秒估算影像（含下载与转换）{1}。",
                    estimate.FullSpeedRateUsed, BuildExtraTimeBasis(estimate));
            }
            else if (estimate.EncodeSeconds.HasValue)
            {
                time = Loc.F("耗时：按本机全速编码基准 {0:F2} 瓦片/秒（DXT1） / {1:F2} 瓦片/秒（ETC2）估算影像（不含下载）{2}。",
                    estimate.Dxt1RateUsed, estimate.Etc2RateUsed, BuildExtraTimeBasis(estimate));
            }
            else if (benchmarkPending)
            {
                time = Loc.T("耗时：正在本机实测全速编码速度，完成后自动更新。");
            }
            else
            {
                time = Loc.T("耗时：尚无本机实测数据，开始一次全速生成后会自动记录。");
            }
            return size + "\n" + time;
        }

        private static string BuildExtraTimeBasis(SceneryEstimate estimate)
        {
            var parts = new List<string>();
            if (estimate.ElevationSeconds.HasValue)
                parts.Add(Loc.F("高程约 {0}", FormatDuration(estimate.ElevationSeconds.Value)));
            if (estimate.BuildingsSeconds.HasValue)
                parts.Add(Loc.F("建筑体块约 {0}", FormatDuration(estimate.BuildingsSeconds.Value)));
            return parts.Count == 0 ? "" : Loc.F("，另加{0}", string.Join(" + ", parts));
        }

        private static string FormatDuration(double seconds)
        {
            TimeSpan span = TimeSpan.FromSeconds(Math.Max(1, Math.Round(seconds)));
            return span.TotalHours >= 1 ? span.ToString(@"hh\:mm\:ss") : span.ToString(@"mm\:ss");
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
            if (IsRunning || isClearingCache) return;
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
            _ = TrimCacheAndRefreshAsync((long)cacheLimitMb * 1048576L);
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

        /// <summary>Snapshots the current main-window configuration into a new queue task.</summary>
        private QueueTask CaptureCurrentAsQueueTask()
        {
            return new QueueTask
            {
                Name = AppSettings.SanitiseName(sceneryName),
                SourceId = selectedSource != null ? selectedSource.Id : settings.SourceId,
                North = selection.North,
                South = selection.South,
                East = selection.East,
                West = selection.West,
                SelectedCells = selectionCells.ToList(),
                SelectionLevel = gridLevel,
                Levels = SelectedLevels().ToArray(),
                LevelZooms = Layers.Where(l => l.ImageZoom > 0).ToDictionary(l => l.Level, l => l.ImageZoom),
                ImageZoom = useAutoZoom ? -1 : imageZoom,
                Target = target.ToString().ToLowerInvariant(),
                OutputDirectory = outputDirectory,
                SceneryDirectory = sceneryDirectory,
                FsgDirectory = fsgDirectory,
                InstallIntoScenery = installIntoScenery,
                PackageTme = packageTme,
                GenerateElevation = generateElevation && target.SupportsTerrainFeatures(),
                ElevationLevel = elevationLevel,
                GenerateBuildings = generateBuildings && target.SupportsTerrainFeatures(),
                BuildingsFile = buildingsFile ?? "",
                SceneryName = AppSettings.SanitiseName(sceneryName),
                SkipExisting = skipExisting,
                DownloadThreads = downloadThreads,
                WorkerThreads = settings.WorkerThreads,
                SaveOriginalImages = saveOriginalImages,
                OriginalImagesDirectory = originalImagesDirectory ?? "",
                EnableImageProcessing = settings.EnableImageProcessing,
                BrightnessAdjustment = settings.BrightnessAdjustment,
                ContrastAdjustment = settings.ContrastAdjustment,
                SaturationAdjustment = settings.SaturationAdjustment,
                SharpnessAdjustment = settings.SharpnessAdjustment,
                RedAdjustment = settings.RedAdjustment,
                GreenAdjustment = settings.GreenAdjustment,
                BlueAdjustment = settings.BlueAdjustment,
                WaterTintEnabled = settings.WaterTintEnabled,
                WaterTintColor = settings.WaterTintColor,
                WaterTintStrength = settings.WaterTintStrength,
                PackerType = settings.PackerType,
                PackerPath = settings.CustomPackerPath ?? ""
            };
        }

        private void LoadQueue()
        {
            foreach (QueueTask task in QueueTaskStore.Load())
            {
                if (string.IsNullOrWhiteSpace(task.Id)) task.Id = Guid.NewGuid().ToString("N");
                // A task that was running when the app closed never finished; put it back in line.
                if (task.Status == QueueTask.StatusRunning)
                {
                    task.Status = QueueTask.StatusPending;
                    task.Message = "";
                }
                queueTasks.Add(new QueueTaskItem(task));
            }
        }

        private void SaveQueue()
        {
            QueueTaskStore.Save(queueTasks.Select(i => i.Task));
        }

        private void RefreshQueueCommands()
        {
            AddToQueueCommand?.RaiseCanExecuteChanged();
            RemoveQueueTaskCommand?.RaiseCanExecuteChanged();
            ClearQueueCommand?.RaiseCanExecuteChanged();
            StartQueueCommand?.RaiseCanExecuteChanged();
            ClearCacheCommand?.RaiseCanExecuteChanged();
        }

        public void AddCurrentSelectionToQueue()
        {
            if (!HasSelection || !QueueIdle || selectedSource == null) return;
            QueueTask task = CaptureCurrentAsQueueTask();
            queueTasks.Add(new QueueTaskItem(task));
            SaveQueue();
            StatusMessage = Loc.F("已加入队列：{0}", task.Name);
        }

        public void RemoveQueueTask(QueueTaskItem item)
        {
            if (item == null || !QueueIdle) return;
            if (queueTasks.Remove(item)) SaveQueue();
        }

        public void ClearQueue()
        {
            if (!QueueIdle || queueTasks.Count == 0) return;
            queueTasks.Clear();
            QueueSummaryText = "";
            SaveQueue();
        }

        public async Task RunQueueAsync()
        {
            if (!QueueIdle || queueTasks.Count == 0) return;
            queueRunning = true;
            queueCancelRequested = false;
            autoRestartRequested = false;
            QueueSummaryText = "";
            RefreshQueueCommands();
            try
            {
                List<QueueTaskItem> snapshot = queueTasks.ToList();
                foreach (QueueTaskItem item in snapshot)
                {
                    item.Task.Status = QueueTask.StatusPending;
                    item.Task.Message = "";
                    item.Refresh();
                }
                SaveQueue();

                foreach (QueueTaskItem item in snapshot)
                {
                    if (queueCancelRequested) break;

                    item.Task.Status = QueueTask.StatusRunning;
                    item.Refresh();
                    SaveQueue();

                    string outcome = "失败";
                    int restartAttempt = 0;
                    while (true)
                    {
                        try
                        {
                            SceneryJob job = BuildQueueJob(item.Task);
                            job.AutoRestartAttempt = restartAttempt;
                            outcome = await RunJobAsync(job);
                        }
                        catch (Exception ex)
                        {
                            outcome = "失败";
                            StatusMessage = Loc.F("生成失败：{0}", ex.Message);
                            item.Task.Message = ex.Message;
                        }

                        if (autoRestartRequested)
                        {
                            autoRestartRequested = false;
                            restartAttempt = 1;
                            await Task.Delay(1000);
                            continue;
                        }
                        break;
                    }

                    if (outcome == "已完成")
                    {
                        item.Task.Status = QueueTask.StatusCompleted;
                        item.Task.Message = "";
                    }
                    else if (outcome == "部分完成")
                    {
                        item.Task.Status = QueueTask.StatusPartial;
                        item.Task.Message = Loc.F("{0} 个区块失败", taskFailed);
                    }
                    else if (outcome == "已取消")
                    {
                        item.Task.Status = QueueTask.StatusCanceled;
                        item.Task.Message = "";
                        queueCancelRequested = true;
                    }
                    else
                    {
                        item.Task.Status = QueueTask.StatusFailed;
                        if (string.IsNullOrEmpty(item.Task.Message)) item.Task.Message = StatusMessage;
                    }
                    item.Refresh();
                    SaveQueue();
                }
            }
            finally
            {
                queueRunning = false;
                autoRestartRequested = false;
                UpdateQueueSummaryText();
                StatusMessage = QueueSummaryText;
                IsTaskView = false;
                RefreshQueueCommands();
            }
        }

        private void UpdateQueueSummaryText()
        {
            int total = queueTasks.Count;
            int ok = queueTasks.Count(i => i.Task.Status == QueueTask.StatusCompleted);
            int partial = queueTasks.Count(i => i.Task.Status == QueueTask.StatusPartial);
            int failed = queueTasks.Count(i => i.Task.Status == QueueTask.StatusFailed);
            int canceled = queueTasks.Count(i => i.Task.Status == QueueTask.StatusCanceled);
            int notRun = queueTasks.Count(i => i.Task.Status == QueueTask.StatusPending || i.Task.Status == QueueTask.StatusRunning);

            var parts = new List<string>();
            if (ok > 0) parts.Add(Loc.F("成功 {0}", ok));
            if (partial > 0) parts.Add(Loc.F("部分完成 {0}", partial));
            if (failed > 0) parts.Add(Loc.F("失败 {0}", failed));
            if (canceled > 0) parts.Add(Loc.F("已取消 {0}", canceled));
            if (notRun > 0) parts.Add(Loc.F("未运行 {0}", notRun));

            string summary = Loc.F(queueCancelRequested ? "队列已取消：共 {0} 项（{1}）" : "队列完成：共 {0} 项（{1}）",
                total, string.Join("，", parts));
            List<string> incomplete = queueTasks
                .Where(i => i.Task.Status == QueueTask.StatusFailed || i.Task.Status == QueueTask.StatusPartial)
                .Select(i => i.Task.Name)
                .Distinct()
                .ToList();
            if (incomplete.Count > 0) summary += " " + Loc.F("未完成：{0}", string.Join("、", incomplete));
            QueueSummaryText = summary;
        }

        private SceneryJob BuildQueueJob(QueueTask task)
        {
            MapSources.TiandituKey = settings.TiandituKey ?? "";
            MapSources.MapboxKey = settings.MapboxKey ?? "";
            MapSource source = MapSources.Get(task.SourceId) ?? Sources.FirstOrDefault();
            if (source == null) throw new InvalidOperationException(Loc.T("请选择一个图源。"));

            SceneryTarget jobTarget = SceneryTarget.Fs4;
            Enum.TryParse(task.Target, true, out jobTarget);

            List<int> levels = (task.Levels ?? new int[0])
                .Where(l => l >= 8 && l <= jobTarget.MaxWrittenLevel())
                .Distinct().OrderBy(l => l).ToList();
            if (levels.Count == 0) throw new InvalidOperationException(Loc.T("请至少选择一个 AFS 层级。"));

            string output = string.IsNullOrWhiteSpace(task.OutputDirectory) ? outputDirectory : task.OutputDirectory;
            if (string.IsNullOrWhiteSpace(output)) throw new InvalidOperationException(Loc.T("请选择输出目录。"));

            return new SceneryJob
            {
                Source = source,
                North = task.North,
                South = task.South,
                East = task.East,
                West = task.West,
                Levels = levels,
                LevelZooms = task.LevelZooms != null ? new Dictionary<int, int>(task.LevelZooms) : new Dictionary<int, int>(),
                SelectedCells = task.SelectedCells != null ? new List<SelectionCell>(task.SelectedCells) : new List<SelectionCell>(),
                SelectionLevel = task.SelectionLevel,
                ImageZoom = task.ImageZoom,
                OutputDirectory = output,
                SaveOriginalImages = task.SaveOriginalImages,
                OriginalImagesDirectory = task.OriginalImagesDirectory,
                Target = jobTarget,
                InstallIntoScenery = task.InstallIntoScenery,
                SceneryDirectory = task.SceneryDirectory,
                FsgDirectory = task.FsgDirectory,
                PackageTme = task.PackageTme,
                GenerateElevation = task.GenerateElevation && jobTarget.SupportsTerrainFeatures(),
                ElevationLevel = task.ElevationLevel,
                GenerateBuildings = task.GenerateBuildings && jobTarget.SupportsTerrainFeatures(),
                BuildingsFile = task.BuildingsFile ?? "",
                SceneryName = AppSettings.SanitiseName(task.SceneryName),
                SkipExisting = task.SkipExisting,
                DownloadThreads = task.DownloadThreads,
                WorkerThreads = task.WorkerThreads,
                Codec = TtcCodec.Lzham,
                Tuning = new ImageTuningOptions
                {
                    Enabled = task.EnableImageProcessing,
                    Brightness = task.BrightnessAdjustment,
                    Contrast = task.ContrastAdjustment,
                    Saturation = task.SaturationAdjustment,
                    Sharpness = task.SharpnessAdjustment,
                    Red = task.RedAdjustment,
                    Green = task.GreenAdjustment,
                    Blue = task.BlueAdjustment,
                    WaterEnabled = task.WaterTintEnabled,
                    WaterColor = task.WaterTintColor,
                    WaterStrength = task.WaterTintStrength
                },
                PackerType = task.PackerType,
                PackerPath = task.PackerPath
            };
        }

        private async Task StartAsync()
        {
            if (!HasSelection || IsRunning || isClearingCache) return;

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
                GenerateElevation = generateElevation && target.SupportsTerrainFeatures(),
                ElevationLevel = elevationLevel,
                GenerateBuildings = generateBuildings && target.SupportsTerrainFeatures(),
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

            await RunJobAsync(job);
        }

        /// <summary>Runs a prepared job through the shared progress/task-page pipeline. Returns the final task status.</summary>
        private async Task<string> RunJobAsync(SceneryJob job)
        {
            currentJob = job;
            benchmarkCts?.Cancel();
            fullSpeedRun = resourceUsage.Step == ResourceUsageControl.Steps;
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
                job.Source != null ? job.Source.DisplayName : "—",
                string.Join(",", job.Levels.Select(l => "L" + l))));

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
                RecordFullSpeedThroughput(job.Target, summary);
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
                SceneryEstimator.InvalidateSampleCache();
                RefreshEstimates();
            }
            return taskStatus;
        }

        private void RecordFullSpeedThroughput(SceneryTarget jobTarget, ScenerySummary summary)
        {
            if (!fullSpeedRun || summary.Tiles <= 0 || summary.Failed > 0) return;
            double imageSeconds = summary.ImageElapsed.TotalSeconds;
            if (imageSeconds >= 0.5)
            {
                double rate = summary.Tiles / imageSeconds;
                switch (jobTarget)
                {
                    case SceneryTarget.Fsg: settings.FullSpeedFsgTilesPerSecond = rate; break;
                    case SceneryTarget.Both: settings.FullSpeedBothTilesPerSecond = rate; break;
                    default: settings.FullSpeedFs4TilesPerSecond = rate; break;
                }
            }
            if (summary.ElevationTiles > 0 && summary.ElevationElapsed.TotalSeconds >= 0.5)
                settings.FullSpeedElevationTilesPerSecond = summary.ElevationTiles / summary.ElevationElapsed.TotalSeconds;
            if (summary.ElevationTiles > 0 && summary.BuildingsElapsed.TotalSeconds >= 0.5)
                settings.FullSpeedBuildingsTilesPerSecond = summary.ElevationTiles / summary.BuildingsElapsed.TotalSeconds;
            settings.Save();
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

        private static string FormatCacheSize(long bytes)
        {
            return bytes >= 1073741824
                ? string.Format("{0:F1} GB", bytes / 1073741824.0)
                : string.Format("{0:F0} MB", bytes / 1048576.0);
        }

        public async Task ClearCacheAsync()
        {
            if (isClearingCache || IsRunning || queueRunning) return;

            isClearingCache = true;
            ClearCacheCommand.RaiseCanExecuteChanged();
            StartCommand.RaiseCanExecuteChanged();
            DownloadBuildingsCommand.RaiseCanExecuteChanged();
            RefreshQueueCommands();
            int version = ++cacheSizeVersion;
            ImageryCache target = cache;
            CacheSizeText = Loc.T("正在清理缓存…");
            StatusMessage = Loc.T("正在清理缓存…");
            try
            {
                // A size scan or trim may still be walking the old tree. Cancel and wait for the
                // workers to leave it before renaming/deleting, otherwise the rename fails on an
                // open directory handle and clear falls back to a much slower in-place delete.
                await StopCacheScanAsync();
                await StopCacheTrimAsync();
                await cacheMaintenanceGate.WaitAsync();
                try
                {
                    if (!ReferenceEquals(target, cache)) return;
                    long remaining = await Task.Run(() => target.ClearDiskCache());
                    if (ReferenceEquals(target, cache))
                    {
                        StatusMessage = remaining > 0
                            ? Loc.F("清空缓存失败：{0}", Loc.T("部分文件无法删除"))
                            : Loc.T("缓存已清空");
                        if (version == cacheSizeVersion) CacheSizeText = FormatCacheSize(remaining);
                    }
                }
                finally { cacheMaintenanceGate.Release(); }
            }
            catch (Exception ex)
            {
                if (version == cacheSizeVersion && ReferenceEquals(target, cache))
                {
                    CacheSizeText = "—";
                    StatusMessage = Loc.F("清空缓存失败：{0}", ex.Message);
                }
            }
            finally
            {
                isClearingCache = false;
                ClearCacheCommand.RaiseCanExecuteChanged();
                StartCommand.RaiseCanExecuteChanged();
                DownloadBuildingsCommand.RaiseCanExecuteChanged();
                RefreshQueueCommands();
            }
        }

        public void RefreshCacheSize()
        {
            _ = RefreshCacheSizeAsync();
        }

        private async Task StopCacheScanAsync()
        {
            cacheScanCts?.Cancel();
            Task task = cacheScanTask;
            if (task != null)
            {
                try { await task; }
                catch { }
            }
        }

        private async Task StopCacheTrimAsync()
        {
            cacheTrimCts?.Cancel();
            Task task = cacheTrimTask;
            if (task != null)
            {
                try { await task; }
                catch { }
            }
        }

        private async Task RefreshCacheSizeAsync()
        {
            int version = ++cacheSizeVersion;
            ImageryCache target = cache;
            await StopCacheScanAsync();
            if (version != cacheSizeVersion || !ReferenceEquals(target, cache)) return;

            CancellationTokenSource cts = new CancellationTokenSource();
            cacheScanCts = cts;
            if (!isClearingCache) CacheSizeText = Loc.T("正在统计缓存…");
            Task<long> work = null;
            try
            {
                work = Task.Run(() => target.CacheSizeBytes(cts.Token), cts.Token);
                cacheScanTask = work;
                long bytes = await work;
                if (version != cacheSizeVersion || !ReferenceEquals(target, cache)) return;
                CacheSizeText = FormatCacheSize(bytes);
            }
            catch (OperationCanceledException) { }
            catch
            {
                if (version == cacheSizeVersion && ReferenceEquals(target, cache)) CacheSizeText = "—";
            }
            finally
            {
                if (ReferenceEquals(cacheScanTask, work)) cacheScanTask = null;
                if (ReferenceEquals(cacheScanCts, cts)) cacheScanCts = null;
                cts.Dispose();
            }
        }

        private async Task TrimCacheAndRefreshAsync(long limit)
        {
            int version = ++cacheSizeVersion;
            ImageryCache target = cache;
            cacheTrimCts?.Cancel();
            CancellationTokenSource cts = new CancellationTokenSource();
            cacheTrimCts = cts;
            if (!isClearingCache) CacheSizeText = Loc.T("正在清理旧缓存…");
            bool acquired = false;
            Task<long> work = null;
            try
            {
                await cacheMaintenanceGate.WaitAsync();
                acquired = true;
                if (cts.IsCancellationRequested || version != cacheSizeVersion || !ReferenceEquals(target, cache)) return;
                work = Task.Run(() =>
                {
                    long left;
                    target.EnforceLimit(limit, out left, cts.Token);
                    return left;
                }, cts.Token);
                cacheTrimTask = work;
                long remaining = await work;
                if (version != cacheSizeVersion || !ReferenceEquals(target, cache)) return;
                CacheSizeText = FormatCacheSize(remaining);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (version == cacheSizeVersion && ReferenceEquals(target, cache))
                {
                    CacheSizeText = "—";
                    StatusMessage = Loc.F("清理缓存失败：{0}", ex.Message);
                }
            }
            finally
            {
                if (ReferenceEquals(cacheTrimTask, work)) cacheTrimTask = null;
                if (ReferenceEquals(cacheTrimCts, cts)) cacheTrimCts = null;
                cts.Dispose();
                if (acquired) cacheMaintenanceGate.Release();
            }
        }

        public void Shutdown()
        {
            settings.Levels = Layers.Where(l => l.IsSelected).Select(l => l.Level).ToArray();
            settings.Save();
            benchmarkCts?.Cancel();
            cacheScanCts?.Cancel();
            cacheTrimCts?.Cancel();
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
