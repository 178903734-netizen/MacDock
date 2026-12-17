using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;

namespace MacDockPrototype;

internal sealed partial class StageManager
{
    // 只在 UI 线程保留一次点击的来源和短时目标。没有窗口内容、网址或鼠标坐标。
    (Win Source, long At, IntPtr Target)? _workClick;
    const int WorkClickMs = 1500;
    const int WorkCaptureMs = 4000; // 已匹配的前台窗口在等待首帧，不能把抓图时间算成点击延迟。

    public void OnStagePointerDown(IntPtr root)
    {
        _workClick = _openMode == StageOpenMode.Smart && _enabled && !_suspended &&
            _wins.TryGetValue(root, out var source) && source.InLayout && !source.Parked
            ? (source, _clock.ElapsedMilliseconds, IntPtr.Zero) : null;
    }

    // 前台事件常早于抓图。先绑定目标，避免识别时把同一批的其他浏览器也算进去。
    void TrackWorkActivation(IntPtr hwnd)
    {
        if (_workClick is not { } click || hwnd == click.Source.Hwnd) return;
        if (_clock.ElapsedMilliseconds - click.At > (click.Target == IntPtr.Zero ? WorkClickMs : WorkCaptureMs) ||
            (click.Target != IntPtr.Zero && click.Target != hwnd) ||
            (Native.GetAsyncKeyState(0x12) & 0x8000) != 0) // Alt+Tab
            _workClick = null;
        else
            _workClick = (click.Source, click.At, hwnd);
    }

    bool FromWorkClick(Win w) =>
        _workClick is { } click &&
        _clock.ElapsedMilliseconds - click.At <= (click.Target != IntPtr.Zero && w.Fresh ? WorkCaptureMs : WorkClickMs) &&
        click.Source.InLayout && !click.Source.Parked &&
        _wins.TryGetValue(click.Source.Hwnd, out var source) && source == click.Source &&
        !SameExe(source.ExePath, w.ExePath) &&
        (click.Target == w.Hwnd || (click.Target == IntPtr.Zero && Native.GetForegroundWindow() == w.Hwnd));

    static readonly HashSet<string> Browsers = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "vivaldi", "opera", "quark", "360se", "360chrome", "qqbrowser"
    };

    static readonly HashSet<string> Tools = new(StringComparer.OrdinalIgnoreCase)
    {
        "屏幕录制", "录屏", "截图", "ScreenRecorder", "screen-recorder", "SnippingTool", "ScreenClippingHost",
        "Snipaste", "PixPin", "Lightshot", "ShareX", "CalculatorApp", "calc", "QuickLook", "ImageGlass",
        "Microsoft.Photos", "Photos"
    };

    // 用原始尺寸，避免把台前调度排过版的窄分栏当成小工具。大屏还要有绝对尺寸上限。
    internal static bool CompactTool(Rect size, Rect stage, double dpi)
    {
        if (size.Width < 80 || size.Height < 50 || stage.Width <= 0 || stage.Height <= 0) return false;
        return size.Width <= 680 * dpi && size.Height <= 520 * dpi &&
            size.Width * size.Height <= stage.Width * stage.Height * .22;
    }

    static bool ImageTitle(IntPtr hwnd)
    {
        var title = new StringBuilder(512);
        if (Native.GetWindowText(hwnd, title, title.Capacity) == 0) return false;
        return Regex.IsMatch(title.ToString(),
            @"\.(?:jpe?g|png|webp|gif|bmp|avif|svg|tiff?|heic)(?:$|[?#]|\s*[\(（]|\s+[-–—])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    bool SmartFloat(Win w, bool dockClick)
    {
        var name = Path.GetFileNameWithoutExtension(w.ExePath);
        if (Tools.Contains(name)) return true;
        var owner = Native.GetWindow(w.Hwnd, Native.GW_OWNER);
        if (owner != IntPtr.Zero && _wins.TryGetValue(owner, out var parent) && !parent.InStack) return true;
        var cls = new StringBuilder(64);
        Native.GetClassName(w.Hwnd, cls, cls.Capacity);
        if (cls.ToString() == "#32770") return true;
        var ex = Native.GetWindowLongPtr(w.Hwnd, Native.GWL_EXSTYLE).ToInt64();
        if ((ex & (Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE)) != 0) return true;
        if (Browsers.Contains(name))
            return !dockClick && (FromWorkClick(w) || ImageTitle(w.Hwnd));
        if (Native.IsZoomed(w.Hwnd)) return false;
        return (ex & Native.WS_EX_TOPMOST) != 0 || CompactTool(SoloRect(w), _layout.Stage, _dpi);
    }
}
