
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
    [STAThread]
    public static int Main(string[] args)
    {
        StartupTrace.EarlyMark();      // 此刻还没碰 WPF，量的是纯"进程创建 → 托管入口"

        // 回退自检必须在碰任何 WPF 代码之前：新版如果连界面都起不来，
        // 走到 OnStartup 就已经晚了。返回 true = 已安排回退，本进程应立即退出。
        try
        {
            if (Updater.HandleStartupRollback()) return 0;
        }
        catch
        {
            // 回退逻辑本身出错绝不能挡住启动
        }

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
