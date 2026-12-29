using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AeroSceneryNG.Core
{
    /// <summary>
    /// 实时作业的综合资源档位。只限制新的网络读取、解码、采样与压图任务；
    /// 不会中断已经开始的纹理写入，调低档位后等待中的任务会按新上限逐步恢复。
    /// </summary>
    public sealed class ResourceUsageControl
    {
        public const int Steps = 3;

        private readonly object sync = new object();
        private readonly DynamicGate planGate;
        private readonly DynamicGate bufferGate;

        private int step = Steps;
        private int configuredDownloads;
        private int configuredCpu;
        private int downloadWorkers;
        private int convertWorkers;
        private int cpuWorkers;
        private int bufferCapacity;

        public int Step { get { lock (sync) return step; } }
        public int Level { get { return Step; } }
        public int DownloadWorkers { get { lock (sync) return downloadWorkers; } }
        public int ConvertWorkers { get { lock (sync) return convertWorkers; } }
        public int MaxCpuWorkers { get { lock (sync) return configuredCpu; } }
        // 解码、采样默认继承压图并发，避免多个 CPU 阶段各自占满所有核心。
        public int CpuWorkers { get { lock (sync) return cpuWorkers; } }
        public int BufferCapacity { get { lock (sync) return bufferCapacity; } }

        public int MemoryEntries
        {
            get
            {
                switch (ClampStep(Step))
                {
                    case 0: return 128;
                    case 1: return 256;
                    case 2: return 384;
                    default: return 512;
                }
            }
        }

        public long MemoryByteLimit
        {
            get
            {
                int mb;
                switch (ClampStep(Step))
                {
                    case 0: mb = 24; break;
                    case 1: mb = 48; break;
                    case 2: mb = 72; break;
                    default: mb = 96; break;
                }
                return mb * 1024L * 1024L;
            }
        }

        public event Action Changed;

        public ResourceUsageControl(int downloadThreads, int requestedWorkers)
        {
            configuredDownloads = downloadThreads > 0
                ? Math.Clamp(downloadThreads, 1, 256)
                : SceneryBuilder.DefaultDownloadThreads;
            configuredCpu = requestedWorkers > 0
                ? Math.Clamp(requestedWorkers, 1, 16)
                : Math.Max(1, Environment.ProcessorCount);

            step = Steps;
            downloadWorkers = configuredDownloads;
            convertWorkers = cpuWorkers = configuredCpu;
            bufferCapacity = BufferCapacityFor(step, cpuWorkers);

            planGate = new DynamicGate(downloadWorkers);
            bufferGate = new DynamicGate(bufferCapacity);
        }

        /// <summary>0 = 低占用，1 = 均衡，2 = 高，3 = 全速（沿用配置的并发，不限制档位）。</summary>
        public void SetStep(int newStep)
        {
            Recompute(ClampStep(newStep));
        }

        /// <summary>并发配置变化后按当前档位重新计算，运行中也可以调用。</summary>
        public void Configure(int downloadThreads, int requestedWorkers)
        {
            int nextDownloads = downloadThreads > 0
                ? Math.Clamp(downloadThreads, 1, 256)
                : SceneryBuilder.DefaultDownloadThreads;
            int nextCpu = requestedWorkers > 0
                ? Math.Clamp(requestedWorkers, 1, 16)
                : Math.Max(1, Environment.ProcessorCount);

            lock (sync)
            {
                if (nextDownloads == configuredDownloads && nextCpu == configuredCpu) return;
                configuredDownloads = nextDownloads;
                configuredCpu = nextCpu;
            }
            Recompute(Step);
        }

        private void Recompute(int newStep)
        {
            int nextDownloads;
            int nextCpu;
            int nextBuffer;
            bool changed;
            lock (sync)
            {
                int oldStep = step;
                step = ClampStep(newStep);
                nextDownloads = ScaleDownloads(configuredDownloads, step);
                nextCpu = ScaleCpu(configuredCpu, step);
                nextBuffer = BufferCapacityFor(step, nextCpu);
                changed = step != oldStep || downloadWorkers != nextDownloads || convertWorkers != nextCpu || bufferCapacity != nextBuffer;
                downloadWorkers = nextDownloads;
                convertWorkers = nextCpu;
                cpuWorkers = nextCpu;
                bufferCapacity = nextBuffer;
            }

            planGate.SetLimit(nextDownloads);
            bufferGate.SetLimit(nextBuffer);
            if (changed) Changed?.Invoke();
        }

        public Task WaitForPlanAsync(CancellationToken ct) => planGate.WaitAsync(ct);
        public void ReleasePlan() => planGate.Release();

        public Task WaitForBufferAsync(CancellationToken ct) => bufferGate.WaitAsync(ct);
        public void ReleaseBuffer() => bufferGate.Release();

        public static int ClampStep(int value) => value < 0 ? 0 : (value > Steps ? Steps : value);

        public static string Label(int value)
        {
            return ClampStep(value) switch
            {
                0 => Loc.T("低占用"),
                1 => Loc.T("均衡"),
                2 => Loc.T("高"),
                _ => Loc.T("全速")
            };
        }

        public static string Description(int value)
        {
            return ClampStep(value) switch
            {
                0 => Loc.T("最低占用，适合边跑地景边做别的事"),
                1 => Loc.T("留出余量，兼顾生成速度与日常使用"),
                2 => Loc.T("走高并发，建议设备保持空闲"),
                _ => Loc.T("沿用设置中的并发，尽量用满资源")
            };
        }

        public static int ScaleDownloads(int configured, int step)
        {
            configured = configured > 0 ? configured : SceneryBuilder.DefaultDownloadThreads;
            switch (ClampStep(step))
            {
                case 0: return Math.Max(1, configured / 8);
                case 1: return Math.Max(1, configured / 4);
                case 2: return Math.Max(1, configured / 2);
                default: return configured;
            }
        }

        public static int ScaleCpu(int configured, int step)
        {
            configured = Math.Max(1, configured);
            switch (ClampStep(step))
            {
                case 0: return Math.Max(1, Math.Min(2, configured / 4));
                case 1: return Math.Max(1, configured / 2);
                case 2: return Math.Max(1, configured * 3 / 4);
                default: return configured;
            }
        }

        private static int BufferCapacityFor(int step, int cpuWorkers)
        {
            switch (ClampStep(step))
            {
                case 0: return 2;
                case 1: return 4;
                case 2: return Math.Max(6, cpuWorkers);
                default: return Math.Max(10, cpuWorkers);
            }
        }
    }

    /// <summary>可动态调整上限的异步并发门槛；调高上限会立刻放行排队任务。</summary>
    internal sealed class DynamicGate
    {
        private readonly object sync = new object();
        private readonly Queue<Waiter> waiters = new Queue<Waiter>();
        private int limit;
        private int active;

        public DynamicGate(int limit)
        {
            this.limit = Math.Max(1, limit);
        }

        public int Limit { get { lock (sync) return limit; } }
        public int Active { get { lock (sync) return active; } }

        public void SetLimit(int value)
        {
            lock (sync)
            {
                limit = Math.Max(1, value);
                GrantLocked();
            }
        }

        public Task WaitAsync(CancellationToken ct)
        {
            if (ct.IsCancellationRequested) return Task.FromCanceled(ct);
            lock (sync)
            {
                PruneCanceledLocked();
                if (active < limit && waiters.Count == 0)
                {
                    active++;
                    return Task.CompletedTask;
                }
                var waiter = new Waiter(ct);
                waiters.Enqueue(waiter);
                return waiter.Task;
            }
        }

        public void Release()
        {
            lock (sync)
            {
                if (active > 0) active--;
                GrantLocked();
            }
        }

        private void GrantLocked()
        {
            while (active < limit && waiters.Count > 0)
            {
                Waiter waiter = waiters.Dequeue();
                if (waiter.IsCanceled) continue;
                active++;
                if (!waiter.TrySetResult())
                {
                    active--;
                    continue;
                }
            }
        }

        private void PruneCanceledLocked()
        {
            while (waiters.Count > 0 && waiters.Peek().IsCanceled) waiters.Dequeue();
        }

        private sealed class Waiter : TaskCompletionSource<bool>
        {
            private readonly CancellationTokenRegistration registration;
            private int canceled;

            public bool IsCanceled => Volatile.Read(ref canceled) != 0;

            public Waiter(CancellationToken ct)
                : base(TaskCreationOptions.RunContinuationsAsynchronously)
            {
                if (ct.CanBeCanceled)
                {
                    registration = ct.Register(() =>
                    {
                        Volatile.Write(ref canceled, 1);
                        base.TrySetCanceled(ct);
                    });
                }
            }

            public bool TrySetResult()
            {
                bool ok = base.TrySetResult(true);
                if (ok) registration.Dispose();
                return ok;
            }
        }
    }
}
