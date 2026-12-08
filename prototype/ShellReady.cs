using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;

namespace MacDockPrototype;

/// <summary>
/// 登录自启专用：等 Explorer 把任务栏搭好，以及 Explorer 重启后重新接管。
///
/// 为什么需要它：
///   计划任务在"登录那一刻"就拉起进程，这时 Explorer 往往还没建好任务栏（Shell_TrayWnd）。
///   现有的接管流程假定任务栏已经存在：找不到就没有截图、没有替身、真任务栏也没被隐藏，
///   等 Explorer 随后把任务栏建出来，它就会盖在 Dock 上面。
///   正确的做法是"Dock 在屏幕外先把自己建好（和 Explorer 启动并行），任务栏一就绪立刻接管"——
///   这才是真正的最快路径：Dock 出现的时刻只取决于 Explorer，不再取决于我们自己。
///
///   Explorer 崩溃/被结束任务后会重建任务栏并向所有顶层窗口广播 "TaskbarCreated"，
///   新任务栏默认是可见的，不处理就会盖住 Dock（现有代码里没有这个处理）。
/// </summary>
internal static class ShellReady
{
    /// <summary>计划任务启动时带的参数（AutoStart.TaskArgs）：说明这次是"登录自启"。</summary>
    internal static bool IsLogonLaunch()
    {
        try
        {
            return Environment.GetCommandLineArgs().Any(a => string.Equals(a, AutoStart.TaskArgs, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>任务栏是否已经搭好：窗口存在且可见，并且托盘区（TrayNotifyWnd）已经建出来。</summary>
    internal static bool IsTaskbarReady()
    {
        var bar = FindWindowW("Shell_TrayWnd", null);
        if (bar == IntPtr.Zero || !IsWindowVisible(bar)) return false;
        return FindWindowExW(bar, IntPtr.Zero, "TrayNotifyWnd", null) != IntPtr.Zero;
    }

    /// <summary>
    /// 等任务栏就绪。轮询间隔 40ms，等到就立刻返回，不会白等。
    /// 任务栏窗口先出现、托盘区晚一点才建；个别系统版本/第三方外壳下托盘区窗口可能根本没有，
    /// 所以"任务栏已可见但一直没有托盘区"超过 1.5 秒也当作就绪，免得永远等下去。
    /// </summary>
    /// <returns>true = 就绪；false = 超时（调用方应当照旧继续，别卡死）。</returns>
    internal static async Task<bool> WaitForTaskbarAsync(TimeSpan timeout)
    {
        var total = Stopwatch.StartNew();
        Stopwatch? barVisibleFor = null;
        while (true)
        {
            if (IsTaskbarReady()) return true;

            var bar = FindWindowW("Shell_TrayWnd", null);
            if (bar != IntPtr.Zero && IsWindowVisible(bar))
            {
                barVisibleFor ??= Stopwatch.StartNew();
                if (barVisibleFor.ElapsedMilliseconds > 1500) return true;
            }

            if (total.Elapsed >= timeout) return false;
            await Task.Delay(40);
        }
    }

    private static uint _taskbarCreatedMsg;

    /// <summary>
    /// 在 Dock 主窗口上监听 "TaskbarCreated"（Explorer 重建了任务栏）。
    /// 回调在 UI 线程上执行，一共调三次：立刻 / 400ms / 1200ms —— 新任务栏摆好位置后 Explorer
    /// 还可能自己再 ShowWindow 一次，只隐藏一次有时会被它随后的"显示"盖回去。
    /// 所以回调必须幂等：只在任务栏可见时截图 + 隐藏，AppBar 标志只在第一次清。
    /// </summary>
    /// <param name="hwnd">Dock 主窗口句柄（SourceInitialized 之后才有）。</param>
    /// <param name="onTaskbarRecreated">重新隐藏任务栏、重新注册 AppBar 的动作。</param>
    internal static void WatchTaskbarCreated(IntPtr hwnd, Action onTaskbarRecreated)
    {
        try
        {
            if (_taskbarCreatedMsg == 0) _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");
            if (_taskbarCreatedMsg == 0) return;

            var source = HwndSource.FromHwnd(hwnd);
            if (source == null) return;

            var msgId = (int)_taskbarCreatedMsg;
            var dispatcher = source.Dispatcher;
            source.AddHook((IntPtr h, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (msg == msgId)
                {
                    RunLog.AppendFly("shell: TaskbarCreated (Explorer 重建了任务栏)，重新接管");
                    Invoke(dispatcher, onTaskbarRecreated, 0);
                    Invoke(dispatcher, onTaskbarRecreated, 400);
                    Invoke(dispatcher, onTaskbarRecreated, 1200);
                }
                return IntPtr.Zero;
            });
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("shell: WatchTaskbarCreated failed " + ex.Message);
        }
    }

    private static void Invoke(Dispatcher dispatcher, Action action, int delayMs)
    {
        _ = Task.Delay(delayMs).ContinueWith(_ =>
        {
            try { dispatcher.BeginInvoke(action); }
            catch { /* 正在退出 */ }
        });
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string cls, string? title);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string? cls, string? title);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string name);
}
