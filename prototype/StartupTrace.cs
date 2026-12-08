using System.Diagnostics;

namespace MacDockPrototype;

/// <summary>
/// 启动耗时探针：每个里程碑一行日志（fly.log 里搜 "startup:"）。
/// 先量再改——这几行日志能直接回答"慢在系统让你等了 10 秒，还是慢在自己"。
///
///   startup: main entered  processStart→Main=Xms  bootTick=Tms
///       自定义入口 Program.Main 的第一行（还没碰 WPF）。X 很大 = 运行时 / 杀毒扫描 / 磁盘冷读 / 稀疏包身份
///       这类"我们代码之外"的等待；热启动同机器 X 只有几百毫秒。
///       bootTick = 开机到现在的毫秒数（单调时钟，不受系统校时影响），拿它对"登录时刻"算绝对时间。
///   startup: begin  processStart→OnStartup=Xms  mainToOnStartup=Yms  args=[...]
///       Y = WPF 程序集冷加载 + Application 构造；Y 很大说明慢在 WPF 框架加载这一段
///   startup: explorer gap  explorerStart→processStart=Yms
///       Y ≈ 10000 以上：被 Run 键的排队拖住了（换成登录任务后应当接近 0 甚至为负）
///       这一行在后台线程上算：枚举全部进程要几毫秒到几十毫秒，别让探针自己顶在启动路径最前面
///   startup: dock window shown / dock loaded / waiting for taskbar / taskbar ready / taskbar hidden, dock in place …
///       每行带"进程启动以来"的毫秒数，相邻两行相减就是那一段的耗时
/// </summary>
internal static class StartupTrace
{
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static double _baseMs;
    private static bool _begun;
    private static bool _early;
    private static double _earlyBaseMs;

    /// <summary>Program.Main 的第一行：此刻还没碰 WPF，量的是纯"进程创建 → 托管入口"。</summary>
    internal static void EarlyMark()
    {
        if (_early) return;
        _early = true;
        try
        {
            using var me = Process.GetCurrentProcess();
            _earlyBaseMs = Math.Max(0, (DateTime.Now - me.StartTime).TotalMilliseconds);
            _baseMs = _earlyBaseMs;
            RunLog.AppendFly($"startup: main entered processStart→Main={_earlyBaseMs:0}ms " +
                             $"bootTick={Environment.TickCount64}ms");
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("startup: early mark failed " + ex.Message);
        }
    }

    /// <summary>放在 OnStartup 最前面调一次。</summary>
    internal static void Begin()
    {
        if (_begun) return;
        _begun = true;
        try
        {
            using var me = Process.GetCurrentProcess();
            var started = me.StartTime;
            var toOnStartup = Math.Max(0, (DateTime.Now - started).TotalMilliseconds);
            // 走了自定义入口：沿用入口处的基准，"进程启动以来"的毫秒数在整个日志里保持一致
            if (!_early) _baseMs = toOnStartup;
            var mainToOnStartup = _early ? Math.Max(0, toOnStartup - _earlyBaseMs) : -1;

            RunLog.AppendFly($"startup: begin processStart→OnStartup={toOnStartup:0}ms " +
                             $"mainToOnStartup={(mainToOnStartup >= 0 ? mainToOnStartup.ToString("0") + "ms" : "n/a")} " +
                             $"args=[{string.Join(" ", Environment.GetCommandLineArgs().Skip(1))}]");

            _ = Task.Run(() => LogExplorerGap(started));
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("startup: trace begin failed " + ex.Message);
        }
    }

    /// <summary>本会话里最早的 explorer.exe 就是这次登录的外壳。进程启动时间 − 外壳启动时间。</summary>
    private static void LogExplorerGap(DateTime processStarted)
    {
        try
        {
            using var me = Process.GetCurrentProcess();
            double? sinceExplorer = null;
            foreach (var p in Process.GetProcessesByName("explorer"))
            {
                try
                {
                    if (p.SessionId != me.SessionId) continue;
                    var d = (processStarted - p.StartTime).TotalMilliseconds;
                    if (sinceExplorer == null || d > sinceExplorer) sinceExplorer = d;   // 最早的那个 → 差值最大
                }
                catch
                {
                    // 读不到某个 explorer 进程的信息：跳过
                }
                finally
                {
                    p.Dispose();
                }
            }

            RunLog.AppendFly("startup: explorer gap explorerStart→processStart=" +
                             (sinceExplorer.HasValue ? sinceExplorer.Value.ToString("0") + "ms" : "n/a"));
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("startup: explorer gap failed " + ex.Message);
        }
    }

    /// <summary>记一个里程碑。显示的是"进程启动以来"的毫秒数。</summary>
    internal static void Mark(string name)
    {
        try
        {
            RunLog.AppendFly($"startup: {name} +{_baseMs + Clock.Elapsed.TotalMilliseconds:0}ms");
        }
        catch
        {
            // 日志失败不影响启动
        }
    }

    /// <summary>
    /// 把进程优先级拉回"正常"。
    /// 任务计划程序拉起的进程默认是"低于正常"，子进程还会继承：不处理的话，
    /// 从 Dock 里点开的 Edge、微信都会跑在低于正常的优先级上。XML 里已经写了 Priority=4，这里是双保险。
    /// （不要提到"高"：我们要等的 Explorer 也在抢 CPU，抢赢它只会让任务栏更晚出现。）
    /// </summary>
    internal static void EnsureNormalPriority()
    {
        try
        {
            using var me = Process.GetCurrentProcess();
            if (me.PriorityClass is ProcessPriorityClass.BelowNormal or ProcessPriorityClass.Idle)
            {
                me.PriorityClass = ProcessPriorityClass.Normal;
                RunLog.AppendFly("startup: priority was below normal, reset to normal");
            }
        }
        catch
        {
            // 没权限改就算了
        }
    }
}
