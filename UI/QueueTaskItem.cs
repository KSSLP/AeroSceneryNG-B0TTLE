using System;
using System.ComponentModel;
using System.Linq;
using AeroSceneryNG.Core;

namespace AeroSceneryNG.UI
{
    /// <summary>Bindable wrapper around a <see cref="QueueTask"/> for the task queue area.</summary>
    public sealed class QueueTaskItem : INotifyPropertyChanged
    {
        public QueueTaskItem(QueueTask task)
        {
            Task = task;
        }

        public QueueTask Task { get; private set; }

        public string Name { get { return Task.Name; } }

        public string SourceName
        {
            get
            {
                MapSource source = MapSources.Get(Task.SourceId);
                return source != null ? source.DisplayName : (Task.SourceId ?? "");
            }
        }

        public string TargetName
        {
            get
            {
                SceneryTarget target = SceneryTarget.Fs4;
                Enum.TryParse(Task.Target, true, out target);
                return target.DisplayName();
            }
        }

        public string LevelsText
        {
            get
            {
                int[] levels = Task.Levels ?? new int[0];
                return levels.Length == 0 ? "—" : string.Join("/", levels.OrderBy(l => l).Select(l => "L" + l));
            }
        }

        public string DetailText
        {
            get { return Loc.F("图源 {0} · 目标 {1} · 级别 {2}", SourceName, TargetName, LevelsText); }
        }

        public string StatusText
        {
            get
            {
                switch (Task.Status)
                {
                    case QueueTask.StatusRunning: return Loc.T("运行中");
                    case QueueTask.StatusCompleted: return Loc.T("已完成");
                    case QueueTask.StatusPartial: return Loc.T("部分完成");
                    case QueueTask.StatusFailed: return Loc.T("失败");
                    case QueueTask.StatusCanceled: return Loc.T("已取消");
                    default: return Loc.T("等待中");
                }
            }
        }

        public string Message { get { return Task.Message ?? ""; } }

        public bool HasMessage { get { return !string.IsNullOrEmpty(Task.Message); } }

        public event PropertyChangedEventHandler PropertyChanged;

        public void Refresh()
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        }
    }
}
