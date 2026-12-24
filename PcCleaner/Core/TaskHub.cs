namespace PcCleaner.Core;

/// <summary>一个正在跑的重任务（扫描 / 清理 / 迁移 / 删残留）。</summary>
public sealed class JobHandle
{
    public string Title { get; init; } = "";
    public CancellationTokenSource Cts { get; } = new();
    public DateTime StartedAt { get; } = DateTime.Now;
    public bool CancelRequested { get; private set; }

    internal void MarkCancel()
    {
        CancelRequested = true;
        try { Cts.Cancel(); } catch { }
    }
}

/// <summary>
/// 全局任务协调：同一时刻只允许一个「重 IO / 改系统」的任务在跑。
/// 目的是别再出现「清理垃圾的同时又在跑瘦身扫描」这种自己打自己的情况——
/// 两边一起遍历 C 盘会把磁盘队列占满，清理还会因为文件被扫描占用而跳过。
/// 第二个任务启动时，界面会明确告诉用户是谁在跑、可以取消。
/// </summary>
public static class TaskHub
{
    private static readonly object Gate = new();
    private static JobHandle _current;

    public static event Action<JobHandle> Started;
    public static event Action<JobHandle> Finished;

    public static JobHandle Current
    {
        get { lock (Gate) return _current; }
    }

    public static bool IsBusy => Current != null;

    /// <summary>试着开始一个任务；已有任务在跑时返回 null，并通过 busyWith 说明是谁。</summary>
    public static JobHandle TryBegin(string title, out string busyWith)
    {
        lock (Gate)
        {
            if (_current != null)
            {
                busyWith = _current.Title;
                return null;
            }
            _current = new JobHandle { Title = title };
            busyWith = null;
        }
        try { Started?.Invoke(_current); } catch { }
        Log.Info($"[任务] 开始：{title}");
        return _current;
    }

    public static void Finish(JobHandle job)
    {
        if (job == null) return;
        lock (Gate)
        {
            if (ReferenceEquals(_current, job)) _current = null;
        }
        try { Finished?.Invoke(job); } catch { }
        var span = DateTime.Now - job.StartedAt;
        Log.Info($"[任务] 结束：{job.Title}（{span.TotalSeconds:0.0} 秒{(job.CancelRequested ? "，已取消" : "")}）");
    }

    /// <summary>取消当前任务（取消是协作式的：任务在下一个取消点退出）。</summary>
    public static bool CancelCurrent()
    {
        var job = Current;
        if (job == null) return false;
        job.MarkCancel();
        return true;
    }
}
