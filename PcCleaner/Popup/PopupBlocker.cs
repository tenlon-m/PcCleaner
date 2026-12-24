using System.Diagnostics;
using System.Windows.Forms;
using PcCleaner.Core;

namespace PcCleaner.Popup;

public sealed class PopupHit
{
    public IntPtr Hwnd { get; set; }
    public string Title { get; set; } = string.Empty;
    public string ClassName { get; set; } = string.Empty;
    public string ProcessName { get; set; } = string.Empty;
    public DateTime Time { get; set; } = DateTime.Now;
    public string Rule { get; set; } = string.Empty;
    public string Action { get; set; } = "仅记录";
}

/// <summary>
/// 弹窗广告拦截：用 WinEventHook 监听新出现的顶层窗口，命中规则时按模式处理。
/// 默认“观察模式”只记录不关闭，确认规则可靠后切到“拦截模式”。
/// </summary>
public sealed class PopupBlocker : IDisposable
{
    private static readonly string[] SkipClasses =
    {
        "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Progman", "WorkerW", "TaskListThumbnailWnd",
        "DV2ControlHost", "Windows.UI.Core.CoreWindow", "ApplicationFrameWindow", "SysShadow",
        "MsgrIMEWindowClass", "ForegroundStaging", "MultitaskingViewFrame", "XamlExplorerHostIslandWindow",
        "TopLevelWindowForOverflowXamlIsland"
    };

    private Native.WinEventProc _proc;   // 必须保持引用，否则会被 GC 回收导致崩溃
    private IntPtr _hook = IntPtr.Zero;

    public event Action<PopupHit> Hit;
    public event Action<string> LogLine;

    public List<PopupRule> Rules { get; set; } = new();
    public string Mode { get; set; } = "observe";
    public bool HeuristicCandidates { get; set; } = true;

    public bool IsRunning => _hook != IntPtr.Zero;

    public void Start()
    {
        if (_hook != IntPtr.Zero) return;
        _proc = OnWinEvent;
        _hook = Native.SetWinEventHook(Native.EVENT_OBJECT_SHOW, Native.EVENT_OBJECT_SHOW,
            IntPtr.Zero, _proc, 0, 0, Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS);
        Log.Info("[弹窗拦截] 监听已启动，hook=" + _hook);
    }

    public void Stop()
    {
        if (_hook == IntPtr.Zero) return;
        try { Native.UnhookWinEvent(_hook); } catch { }
        _hook = IntPtr.Zero;
        _proc = null;
        Log.Info("[弹窗拦截] 监听已停止");
    }

    private void OnWinEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild,
        uint dwEventThread, uint dwmsEventTime)
    {
        if (idObject != 0 || idChild != 0 || hwnd == IntPtr.Zero) return;

        try
        {
            if (!Native.IsWindowVisible(hwnd)) return;
            if (hwnd == Native.GetForegroundWindow()) return;                 // 用户自己切过去的窗口
            if (Native.GetWindow(hwnd, Native.GW_OWNER) != IntPtr.Zero) return; // 有父窗口，通常是正常对话框

            var exStyle = Native.GetWindowLongSafe(hwnd, Native.GWL_EXSTYLE);
            if ((exStyle & Native.WS_EX_TOOLWINDOW) != 0) return;            // 气泡/提示类

            var className = Native.GetWindowClass(hwnd);
            if (string.IsNullOrEmpty(className)) return;
            if (SkipClasses.Contains(className, StringComparer.OrdinalIgnoreCase)) return;

            var title = Native.GetWindowText(hwnd)?.Trim() ?? string.Empty;
            Native.GetWindowThreadProcessId(hwnd, out var pid);
            var procName = GetProcessName(pid);

            var hit = new PopupHit
            {
                Hwnd = hwnd,
                Title = title,
                ClassName = className,
                ProcessName = procName
            };

            var matched = MatchRule(hit);
            if (matched == null)
            {
                // 没有命中规则时不动作，只在开启启发式时记录“像弹窗”的候选，交给用户判断
                if (HeuristicCandidates && !string.IsNullOrEmpty(title) && LooksLikePopup(hwnd))
                {
                    hit.Rule = "（未命中规则，候选）";
                    hit.Action = "仅记录";
                    RaiseHit(hit);
                }
                return;
            }

            hit.Rule = matched;
            if (string.Equals(Mode, "block", StringComparison.OrdinalIgnoreCase))
            {
                Block(hit);
            }
            else
            {
                hit.Action = "仅记录（观察模式）";
                RaiseHit(hit);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("[弹窗拦截] 处理异常：" + ex.Message);
        }
    }

    private string MatchRule(PopupHit hit)
    {
        foreach (var rule in Rules)
        {
            if (rule == null || !rule.Enabled || string.IsNullOrWhiteSpace(rule.Pattern)) continue;
            var pattern = rule.Pattern.Trim();
            bool matched = rule.Type switch
            {
                "class" => string.Equals(hit.ClassName, pattern, StringComparison.OrdinalIgnoreCase),
                "process" => string.Equals(hit.ProcessName, pattern, StringComparison.OrdinalIgnoreCase),
                _ => hit.Title.Contains(pattern, StringComparison.OrdinalIgnoreCase)
            };
            if (matched) return PopupRule.TypeText(rule.Type) + "：" + pattern;
        }
        return null;
    }

    private void Block(PopupHit hit)
    {
        var hwnd = hit.Hwnd;
        hit.Action = "已发送关闭";
        Native.PostMessageW(hwnd, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        RaiseHit(hit);

        Task.Run(async () =>
        {
            try
            {
                await Task.Delay(450);
                if (Native.IsWindow(hwnd) && Native.IsWindowVisible(hwnd))
                {
                    Native.ShowWindow(hwnd, Native.SW_HIDE);
                    Log.Info($"[弹窗拦截] 已隐藏：{hit.Title}（{hit.ProcessName}）规则={hit.Rule}");
                }
                else
                {
                    Log.Info($"[弹窗拦截] 已关闭：{hit.Title}（{hit.ProcessName}）规则={hit.Rule}");
                }
            }
            catch { }
        });
    }

    private void RaiseHit(PopupHit hit)
    {
        try { Hit?.Invoke(hit); } catch { }
        try { LogLine?.Invoke($"{hit.Time:HH:mm:ss} [{hit.Action}] {hit.ProcessName} · {hit.Title}"); } catch { }
    }

    private static string GetProcessName(uint pid)
    {
        try
        {
            using var p = Process.GetProcessById((int)pid);
            return p.ProcessName;
        }
        catch { return "pid:" + pid; }
    }

    /// <summary>候选判定：只记录中小尺寸的窗口，避免把常用软件主窗口当成弹窗候选。</summary>
    private static bool LooksLikePopup(IntPtr hwnd)
    {
        try
        {
            if (!Native.GetWindowRect(hwnd, out var rect)) return false;
            int w = rect.Right - rect.Left;
            int h = rect.Bottom - rect.Top;
            if (w <= 0 || h <= 0) return false;
            if (w > 960 || h > 720) return false;

            var screen = Screen.FromHandle(hwnd).WorkingArea;
            long area = (long)w * h;
            long screenArea = (long)screen.Width * screen.Height;
            return area <= screenArea * 55 / 100;
        }
        catch { return false; }
    }

    public void Dispose() => Stop();
}
