using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using Screen = System.Windows.Forms.Screen;
using Box = System.Drawing.Rectangle;

namespace MacDockPrototype;

internal static partial class WorkScenes
{
    internal sealed record Slot(string Exe, string Title, string Device, double X, double Y, double W, double H, bool Max);
    internal sealed record Scene(string Name, bool Launch, Slot[] Items);
    private static readonly StringComparer Same = StringComparer.OrdinalIgnoreCase;
    private static string FileName => Path.Combine(AppSettings.DataDir, "work-scenes.json");
    private static SceneWindow? _window;
    private static bool _restoring;
    private static bool Stage => DockWindow.Current?.StageManagerOn == true;
    private const string Conflict = "请先关闭台前调度，再保存或恢复场景。";
    private static bool Valid(List<Scene> list) => list.All(s => s != null && !string.IsNullOrWhiteSpace(s.Name)
        && s.Items is { Length: > 0 } && s.Items.All(i => i != null && !string.IsNullOrWhiteSpace(i.Exe)
        && i.Title != null && double.IsFinite(i.X) && double.IsFinite(i.Y) && i.W is > 0 and < 100 && i.H is > 0 and < 100));
    private static List<Scene> Load() => ConfigFile.Load<List<Scene>>(FileName, Valid) ?? new();
    private static bool Save(List<Scene> list) => ConfigFile.Save(FileName, list, Valid);
    public static string[] Names() => Load().Select(s => s.Name).ToArray();

    public static void ShowManager()
    {
        if (_window == null)
        {
            _window = new SceneWindow();
            _window.Closed += (_, _) => _window = null;
            _window.Show();
        }
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }
    public static void Close() => _window?.Close();

    // 使用工作区比例保存普通窗口的位置和尺寸。最大化窗口同时记录其正常位置。
    private static List<(AppWindow App, Slot Item)> Capture()
    {
        var result = new List<(AppWindow, Slot)>();
        foreach (var a in RunningApps.Enumerate())
        {
            try
            {
                if (a.Script != null || string.IsNullOrWhiteSpace(a.Title) || !a.ExePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    || RunningApps.IsScriptHost(a.ExePath)) continue;
                var p = Placement();
                if (!Native.GetWindowPlacement(a.Hwnd, ref p)) continue;
                var r = p.rcNormalPosition;
                var screen = Screen.FromHandle(a.Hwnd);
                var work = screen.WorkingArea;
                if (r.Width < 1 || r.Height < 1 || work.Width < 1 || work.Height < 1) continue;
                var origin = IsTool(a.Hwnd) ? work : screen.Bounds;
                var item = new Slot(a.ExePath, a.Title, screen.DeviceName,
                    (r.Left - origin.Left)/(double)work.Width, (r.Top - origin.Top)/(double)work.Height,
                    (double)r.Width/work.Width, (double)r.Height/work.Height, p.showCmd == 3 || (a.Minimized && (p.flags & 2) != 0));
                result.Add((a, item));
            }
            catch (Exception ex) { RunLog.AppendFly("scene: skip " + ex.GetType().Name); }
        }
        return result;
    }

    private static Native.WINDOWPLACEMENT Placement() => new() { length = Marshal.SizeOf<Native.WINDOWPLACEMENT>() };
    private static bool IsTool(IntPtr handle) => (Native.GetWindowLongPtr(handle, Native.GWL_EXSTYLE).ToInt64() & Native.WS_EX_TOOLWINDOW) != 0;
    internal static Box Fit(Slot item, Box area)
    {
        int Scale(double v, int n) => (int)Math.Round(n * Math.Clamp(v, 0, 1));
        var w = Math.Max(Math.Min(160, area.Width), Scale(item.W, area.Width));
        var h = Math.Max(Math.Min(100, area.Height), Scale(item.H, area.Height));
        return new Box(area.Left + Math.Min(area.Width - w, Scale(item.X, area.Width)),
                       area.Top + Math.Min(area.Height - h, Scale(item.Y, area.Height)), w, h);
    }

    // 自动补开只允许标准安装路径下的常用桌面程序，永不传入文件、参数或脚本。
    internal static bool CanLaunch(string path)
    {
        string[] apps = { @"Google\Chrome\Application\chrome.exe", @"Microsoft\Edge\Application\msedge.exe",
            @"Mozilla Firefox\firefox.exe", @"Microsoft Office\root\Office16\WINWORD.EXE",
            @"Microsoft Office\root\Office16\EXCEL.EXE", @"Microsoft Office\root\Office16\POWERPNT.EXE",
            @"Microsoft VS Code\Code.exe", @"Notepad++\notepad++.exe", @"Adobe\Acrobat DC\Acrobat\Acrobat.exe" };
        return new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
            .Select(Environment.GetFolderPath).Any(root => root.Length != 0 && apps.Any(rel => Same.Equals(path, Path.Combine(root, rel))));
    }

    internal static List<(Slot Target, AppWindow App)> Match(Slot[] saved, IEnumerable<AppWindow> current)
    {
        var available = current.ToList();
        var pending = saved.ToList();
        var matches = new List<(Slot,AppWindow)>();
        foreach (bool exact in new[] { true, false })
        foreach (var item in pending.ToArray())
        {
            var hits = available.Where(a => Same.Equals(a.ExePath,item.Exe) && (!exact || a.Title == item.Title)).ToArray();
            if (hits.Length == 0 || (!exact && (hits.Length > 1 || pending.Count(x => Same.Equals(x.Exe,item.Exe)) > 1))) continue;
            pending.Remove(item);
            available.RemoveAll(a => a.Hwnd == hits[0].Hwnd);
            matches.Add((item,hits[0]));
        }
        return matches;
    }

    private static bool Apply(Slot item, AppWindow a, out Native.RECT desired)
    {
        desired = default;
        var screen = Screen.AllScreens.FirstOrDefault(s => Same.Equals(s.DeviceName,item.Device)) ?? Screen.PrimaryScreen;
        if (screen == null || !Same.Equals(RunningApps.IdentityPathOfHwnd(a.Hwnd),item.Exe)) return false;
        var work = screen.WorkingArea;
        var pos = Fit(item,work);
        if (!IsTool(a.Hwnd)) pos.Offset(screen.Bounds.Left-work.Left,screen.Bounds.Top-work.Top);
        var p = Placement();
        if (!Native.GetWindowPlacement(a.Hwnd,ref p)) return false;
        desired = p.rcNormalPosition = new Native.RECT { Left=pos.Left,Top=pos.Top,Right=pos.Right,Bottom=pos.Bottom };
        p.showCmd = item.Max ? 3 : 4; // SW_SHOWNOACTIVATE
        p.flags = 4; // WPF_ASYNCWINDOWPLACEMENT
        p.ptMaxPosition = new Native.POINT { X = -1, Y = -1 };
        return Native.SetWindowPlacement(a.Hwnd,ref p);
    }

    public static async Task<string> RestoreAsync(string name)
    {
        if (_restoring) return "正在恢复其他场景，请稍候。";
        if (Stage) return Conflict;
        _restoring = true;
        try
        {
            var scene = Load().FirstOrDefault(s => Same.Equals(s.Name,name));
            if (scene == null) return "找不到这个场景，请重新打开场景管理。";
            var current = Capture();
            var launched = new HashSet<string>(Same);
            if (scene.Launch)
            {
                foreach (var exe in scene.Items.Select(x=>x.Exe).Distinct(Same))
                {
                    if (Stage) return Conflict;
                    if (!CanLaunch(exe) || !File.Exists(exe) || current.Any(x=>Same.Equals(x.Item.Exe,exe))
                        || RunningApps.FindWindowsByExe(exe).Count > 0) continue;
                    try
                    {
                        using var app = Process.Start(new ProcessStartInfo(exe) { UseShellExecute=false, WorkingDirectory=Path.GetDirectoryName(exe)! });
                        if (app != null) launched.Add(exe);
                    }
                    catch (Exception ex) { RunLog.AppendFly("scene: launch failed " + ex.GetType().Name); }
                }
                for (int i=0; i<16 && launched.Any(e=>!current.Any(x=>Same.Equals(e,x.Item.Exe))); i++)
                {
                    await Task.Delay(300);
                    if (Stage) return Conflict;
                    current = Capture();
                }
            }
            var sent = new List<(AppWindow App, Native.RECT Rect, bool Max)>();
            foreach (var (item,app) in Match(scene.Items,current.Select(x=>x.App)))
            {
                if (Stage) return Conflict;
                try { if (Apply(item,app,out var rect)) sent.Add((app,rect,item.Max)); }
                catch (Exception ex) { RunLog.AppendFly("scene: place failed " + ex.GetType().Name); }
            }
            if (sent.Count > 0) await Task.Delay(360);
            var ok = sent.Count(v =>
            {
                var p = Placement();
                if (!Native.GetWindowPlacement(v.App.Hwnd,ref p) || Native.IsIconic(v.App.Hwnd) || Native.IsZoomed(v.App.Hwnd)!=v.Max) return false;
                var r=p.rcNormalPosition;
                return Math.Abs(r.Left-v.Rect.Left)<=12 && Math.Abs(r.Top-v.Rect.Top)<=12 &&
                       Math.Abs(r.Width-v.Rect.Width)<=12 && Math.Abs(r.Height-v.Rect.Height)<=12;
            });
            return $"「{scene.Name}」已恢复 {ok}/{scene.Items.Length} 个窗口" +
                   (ok==scene.Items.Length ? "。" : "，其余未匹配或未能确认位置。");
        }
        catch (Exception ex) { RunLog.AppendFly("scene: " + ex.GetType().Name); return "恢复未完成，请检查窗口及显示器状态。"; }
        finally { _restoring = false; }
    }
}
