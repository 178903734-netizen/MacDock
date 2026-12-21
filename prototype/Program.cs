
namespace MacDockPrototype;

/// <summary>
/// 自定义入口：唯一目的是在"碰任何 WPF 程序集之前"先记一个时间点。
///
/// 为什么需要：原来的 "processStart→Main" 其实是在 App.OnStartup 里量的，
/// 它把三段时间揉成了一个数：
///   ① 进程创建 → 托管 Main：宿主/运行时启动、杀毒按需扫描、稀疏包身份解析、磁盘冷读 —— 都在我们的代码之外
///   ② Main → OnStartup：WPF 程序集（PresentationFramework / PresentationCore / System.Xaml …）冷加载
///   ③ OnStartup 之后：才是我们自己的代码
/// 开机冷启动 25 秒而热启动 282ms，差的几乎一定在 ① 或 ②。拆开量，才知道该去追哪一段。
/// </summary>
internal static class Program
{
    internal const string InstanceName = @"Local\MacDockPrototype.SingleInstance";
    /// <summary>
    /// 显式退出通道的命名事件：另一个进程跑 `MacDockPrototype.exe --quit` 就 Set 它，
    /// 已跑的实例收到后走 RequestExit 正常退场（还原任务栏、桌面图标、台前调度挪走的窗口）。
    /// 卸载器/安装器不必猜窗口句柄（Process.MainWindowHandle 实测拿到的不是 Dock 主窗口）。
    /// </summary>
    internal const string QuitEventName = @"Local\MacDockPrototype.QuitRequest";
    internal static bool IsProductionLaunch { get; private set; }

    [STAThread]
    public static int Main(string[] args)
    {
        StartupTrace.EarlyMark();
        // 守护和安装钩子既不抢主实例，也不进入 WPF 的退出清理路径。
        var role = args.FirstOrDefault();
        if (role == "--guard")
            return args.Length == 3 && int.TryParse(args[1], out var pid)
                ? Taskbar.RunGuard(pid, args[2]) : 2;
        if (role is "--install-autostart" or "--remove-autostart" or "--sync-autostart" or "--cleanup-autostart")
        {
            AppSettings.Load();
            if (role is "--install-autostart" or "--remove-autostart")
            {
                AppSettings.Current.AutoStart = role == "--install-autostart";
                if (!AppSettings.Current.Save()) return 1;
            }
            return AutoStart.Set(role != "--cleanup-autostart" && AppSettings.Current.AutoStart) ? 0 : 1;
        }

        // 显式退出通道：通知已在跑的实例走正常退场。没人跑就返回 1（调用方自己决定下一步）。
        if (role == "--quit")
        {
            try
            {
                using var quit = System.Threading.EventWaitHandle.OpenExisting(QuitEventName);
                quit.Set();
                return 0;
            }
            catch
            {
                return 1;
            }
        }

        // 从回退自检前一直持有到 WPF 清理完毕，重复启动不能干扰桌面或更新状态。
        using var single = new System.Threading.Mutex(false, InstanceName, out var created);
        if (!created) return 0;
        IsProductionLaunch = args.All(a => a.Equals(AutoStart.TaskArgs, StringComparison.OrdinalIgnoreCase)
                                        || a.Equals("--enable-minicode", StringComparison.OrdinalIgnoreCase)
                                        || a.Equals("--settings", StringComparison.OrdinalIgnoreCase));
        try
        {
            if (IsProductionLaunch && Updater.InstalledDir() != null && Updater.HandleStartupRollback()) return 0;
        }
        catch (Exception ex) { RunLog.AppendFly("update: startup check failed " + ex.Message); }

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
