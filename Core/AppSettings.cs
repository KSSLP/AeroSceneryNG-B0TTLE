using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AeroSceneryNG.Core
{
    public sealed class AppSettings
    {
        public string SourceId { get; set; }

        public int ImageZoom { get; set; }

        public Dictionary<int, int> LevelZooms { get; set; }

        public int[] Levels { get; set; }

        public string Target { get; set; }

        public string OutputDirectory { get; set; }
        public string SceneryDirectory { get; set; }
        public string FsgDirectory { get; set; }
        public bool InstallIntoScenery { get; set; }

        public bool PackageTme { get; set; }

        public bool GenerateElevation { get; set; }
        public string SceneryName { get; set; }

        public string Theme { get; set; }

        public string Language { get; set; }

        public int DownloadThreads { get; set; }
        public int WorkerThreads { get; set; }
        public bool SkipExistingTiles { get; set; }

        public int GridLevel { get; set; }

        public string CacheDirectory { get; set; }

        public int CacheLimitMb { get; set; }

        public bool AutoCleanCache { get; set; }

        public bool SaveOriginalImages { get; set; }
        public string OriginalImagesDirectory { get; set; }

        public bool UseLzham { get; set; }

        /// <summary>TME 打包工具：0=内置(不压缩), 1=WinRAR, 2=7-Zip, 3=Bandizip</summary>
        public int PackerType { get; set; }

        /// <summary>自定义打包工具路径（选填，留空则使用默认安装路径）</summary>
        public string CustomPackerPath { get; set; }

        // ---- optional image processing ----
        public bool EnableImageProcessing { get; set; }
        public int BrightnessAdjustment { get; set; }
        public int ContrastAdjustment { get; set; }
        public int SaturationAdjustment { get; set; }
        public int SharpnessAdjustment { get; set; }
        public int RedAdjustment { get; set; }
        public int GreenAdjustment { get; set; }
        public int BlueAdjustment { get; set; }

        public bool WaterTintEnabled { get; set; }
        public string WaterTintColor { get; set; }
        public int WaterTintStrength { get; set; }

        public string TiandituKey { get; set; }
        public string MapboxKey { get; set; }

        public double LastLat { get; set; }
        public double LastLon { get; set; }
        public int LastZoom { get; set; }

        public AppSettings()
        {
            SourceId = "bing";
            ImageZoom = -1;
            LevelZooms = new Dictionary<int, int>();
            Levels = new[] { 12, 13, 14 };
            Target = "fs4";
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            OutputDirectory = Path.Combine(docs, "AeroSceneryNG", "output");
            SceneryDirectory = Path.Combine(docs, "Aerofly FS 4", "scenery", "images");
            FsgDirectory = "";
            InstallIntoScenery = true;
            PackageTme = true;
            GenerateElevation = false;
            SceneryName = "MyScenery";
            Theme = "Dark";
            Language = "zh";
            DownloadThreads = 64;
            WorkerThreads = 0;
            SkipExistingTiles = true;
            GridLevel = 12;
            CacheDirectory = "";
            CacheLimitMb = 4096;
            AutoCleanCache = true;
            SaveOriginalImages = false;
            OriginalImagesDirectory = Path.Combine(docs, "AeroSceneryNG", "originals");
            UseLzham = true;
            PackerType = 0; // 默认使用内置不压缩
            CustomPackerPath = "";
            EnableImageProcessing = false;
            WaterTintEnabled = false;
            WaterTintColor = "#1B4F8A";
            WaterTintStrength = 100;
            TiandituKey = "";
            MapboxKey = "";
            LastLat = 39.9042;
            LastLon = 116.4074;
            LastZoom = 11;
        }

        public static string SettingsPath
        {
            get
            {
                string custom = Environment.GetEnvironmentVariable("AEROSCENERY_SETTINGS");
                if (!string.IsNullOrWhiteSpace(custom))
                {
                    return Path.GetFullPath(custom);
                }

                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "AeroSceneryNG", "settings.json");
            }
        }

        [JsonIgnore]
        public SceneryTarget TargetKind
        {
            get
            {
                SceneryTarget t;
                return Enum.TryParse(Target, true, out t) ? t : SceneryTarget.Fs4;
            }
        }

        [JsonIgnore]
        public bool IsDarkTheme
        {
            get { return !string.Equals(Theme, "Light", StringComparison.OrdinalIgnoreCase); }
        }

        public static AppSettings Load()
        {
            try
            {
                string path = SettingsPath;
                if (File.Exists(path))
                {
                    AppSettings loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path),
                        JsonOptions);
                    if (loaded != null)
                    {
                        loaded.Normalise();
                        return loaded;
                    }
                }
            }
            catch { }

            AppSettings fresh = new AppSettings();
            fresh.Normalise();
            return fresh;
        }

        public void Save()
        {
            try
            {
                string path = SettingsPath;
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
            }
            catch
            {
            }
        }

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        private void Normalise()
        {
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

            if (string.IsNullOrEmpty(SourceId)) SourceId = "bing";
            if (Levels == null || Levels.Length == 0) Levels = new[] { 12, 13, 14 };
            LevelZooms = LevelZooms ?? new Dictionary<int, int>();

            if (string.IsNullOrEmpty(Target)) Target = "fs4";
            if (TargetKind == SceneryTarget.Fs4) Target = "fs4";
            else if (TargetKind == SceneryTarget.Fsg) Target = "fsg";
            else Target = "both";

            if (string.IsNullOrEmpty(OutputDirectory))
                OutputDirectory = Path.Combine(docs, "AeroSceneryNG", "output");
            if (string.IsNullOrEmpty(SceneryDirectory))
                SceneryDirectory = Path.Combine(docs, "Aerofly FS 4", "scenery", "images");
            FsgDirectory = FsgDirectory ?? "";
            SceneryName = SanitiseName(string.IsNullOrWhiteSpace(SceneryName) ? "MyScenery" : SceneryName);

            if (LastZoom < 2 || LastZoom > 19) LastZoom = 11;
            if (double.IsNaN(LastLat) || Math.Abs(LastLat) > 85) LastLat = 39.9042;
            if (double.IsNaN(LastLon) || Math.Abs(LastLon) > 180) LastLon = 116.4074;

            if (ImageZoom != -1 && (ImageZoom < 8 || ImageZoom > 19)) ImageZoom = -1;
            DownloadThreads = Math.Clamp(DownloadThreads, 1, 128);
            WorkerThreads = Math.Clamp(WorkerThreads, 0, 16);
            GridLevel = Math.Clamp(GridLevel, 9, 14);
            CacheLimitMb = Math.Clamp(CacheLimitMb, 0, 102400);
            CacheDirectory = CacheDirectory ?? "";
            if (string.IsNullOrWhiteSpace(OriginalImagesDirectory))
                OriginalImagesDirectory = Path.Combine(docs, "AeroSceneryNG", "originals");
            TiandituKey = TiandituKey ?? "";
            MapboxKey = MapboxKey ?? "";
            if (!string.Equals(Theme, "Light", StringComparison.OrdinalIgnoreCase)) Theme = "Dark";
            else Theme = "Light";
            if (!string.Equals(Language, Loc.English, StringComparison.OrdinalIgnoreCase)) Language = Loc.Chinese;
            else Language = Loc.English;

            BrightnessAdjustment = Math.Clamp(BrightnessAdjustment, -100, 100);
            ContrastAdjustment = Math.Clamp(ContrastAdjustment, -100, 100);
            SaturationAdjustment = Math.Clamp(SaturationAdjustment, -100, 100);
            SharpnessAdjustment = Math.Clamp(SharpnessAdjustment, 0, 100);
            RedAdjustment = Math.Clamp(RedAdjustment, -100, 100);
            GreenAdjustment = Math.Clamp(GreenAdjustment, -100, 100);
            BlueAdjustment = Math.Clamp(BlueAdjustment, -100, 100);
            WaterTintStrength = Math.Clamp(WaterTintStrength, 0, 100);
            if (string.IsNullOrWhiteSpace(WaterTintColor)) WaterTintColor = "#1B4F8A";

            // 校验打包工具设置
            if (PackerType < 0 || PackerType > 3) PackerType = 0;
            CustomPackerPath = CustomPackerPath ?? "";
        }

        public static string SanitiseName(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            name = name.Trim();
            return string.IsNullOrEmpty(name) ? "MyScenery" : name;
        }
    }
}