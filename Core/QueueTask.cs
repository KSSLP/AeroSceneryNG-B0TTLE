using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AeroSceneryNG.Core
{
    /// <summary>
    /// One queued scenery job. Generation settings are captured as a snapshot when the task is
    /// added so later UI changes do not alter it.
    /// </summary>
    public sealed class QueueTask
    {
        public const string StatusPending = "pending";
        public const string StatusRunning = "running";
        public const string StatusCompleted = "completed";
        public const string StatusPartial = "partial";
        public const string StatusFailed = "failed";
        public const string StatusCanceled = "canceled";

        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = "";
        public string Status { get; set; } = StatusPending;
        public string Message { get; set; } = "";

        // ---- generation settings snapshot ----
        public string SourceId { get; set; } = "bing";
        public double North { get; set; }
        public double South { get; set; }
        public double East { get; set; }
        public double West { get; set; }
        public List<SelectionCell> SelectedCells { get; set; } = new List<SelectionCell>();
        public int SelectionLevel { get; set; } = 12;
        public int[] Levels { get; set; } = new[] { 12, 13, 14 };
        public Dictionary<int, int> LevelZooms { get; set; } = new Dictionary<int, int>();
        public int ImageZoom { get; set; } = -1;
        public string Target { get; set; } = "fs4";
        public string OutputDirectory { get; set; } = "";
        public string SceneryDirectory { get; set; } = "";
        public string FsgDirectory { get; set; } = "";
        public bool InstallIntoScenery { get; set; }
        public bool PackageTme { get; set; } = true;
        public bool GenerateElevation { get; set; }
        public int ElevationLevel { get; set; } = 10;
        public bool GenerateBuildings { get; set; }
        public string BuildingsFile { get; set; } = "";
        public string SceneryName { get; set; } = "MyScenery";
        public bool SkipExisting { get; set; } = true;
        public int DownloadThreads { get; set; } = 64;
        public int WorkerThreads { get; set; }
        public bool SaveOriginalImages { get; set; }
        public string OriginalImagesDirectory { get; set; } = "";
        public bool EnableImageProcessing { get; set; }
        public int BrightnessAdjustment { get; set; }
        public int ContrastAdjustment { get; set; }
        public int SaturationAdjustment { get; set; }
        public int SharpnessAdjustment { get; set; }
        public int RedAdjustment { get; set; }
        public int GreenAdjustment { get; set; }
        public int BlueAdjustment { get; set; }
        public bool WaterTintEnabled { get; set; }
        public string WaterTintColor { get; set; } = "#1B4F8A";
        public int WaterTintStrength { get; set; } = 100;
        public int PackerType { get; set; }
        public string PackerPath { get; set; } = "";
    }

    /// <summary>JSON persistence for the task queue, stored next to settings.json.</summary>
    public static class QueueTaskStore
    {
        public static string QueuePath
        {
            get
            {
                string dir = Path.GetDirectoryName(AppSettings.SettingsPath);
                if (string.IsNullOrEmpty(dir))
                {
                    dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AeroSceneryNG");
                }
                return Path.Combine(dir, "task-queue.json");
            }
        }

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new SelectionCellConverter() }
        };

        /// <summary>SelectionCell is a readonly struct; serialize just its three grid coordinates.</summary>
        private sealed class SelectionCellConverter : JsonConverter<SelectionCell>
        {
            public override SelectionCell Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            {
                if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException();
                int level = 0, gx = 0, gy = 0;
                while (reader.Read())
                {
                    if (reader.TokenType == JsonTokenType.EndObject) return new SelectionCell(level, gx, gy);
                    if (reader.TokenType != JsonTokenType.PropertyName) continue;
                    string name = reader.GetString();
                    reader.Read();
                    if (string.Equals(name, "Level", StringComparison.OrdinalIgnoreCase)) level = reader.GetInt32();
                    else if (string.Equals(name, "GridX", StringComparison.OrdinalIgnoreCase)) gx = reader.GetInt32();
                    else if (string.Equals(name, "GridY", StringComparison.OrdinalIgnoreCase)) gy = reader.GetInt32();
                    else reader.Skip();
                }
                throw new JsonException();
            }

            public override void Write(Utf8JsonWriter writer, SelectionCell value, JsonSerializerOptions options)
            {
                writer.WriteStartObject();
                writer.WriteNumber("Level", value.Level);
                writer.WriteNumber("GridX", value.GridX);
                writer.WriteNumber("GridY", value.GridY);
                writer.WriteEndObject();
            }
        }

        public static List<QueueTask> Load()
        {
            try
            {
                string path = QueuePath;
                if (File.Exists(path))
                {
                    List<QueueTask> list = JsonSerializer.Deserialize<List<QueueTask>>(File.ReadAllText(path), JsonOptions);
                    if (list != null)
                    {
                        list.RemoveAll(t => t == null);
                        return list;
                    }
                }
            }
            catch { }
            return new List<QueueTask>();
        }

        public static void Save(IEnumerable<QueueTask> tasks)
        {
            try
            {
                string path = QueuePath;
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, JsonSerializer.Serialize(tasks.ToList(), JsonOptions));
            }
            catch { }
        }
    }
}
