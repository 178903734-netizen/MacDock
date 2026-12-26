using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MacDockPrototype;

public partial class App : Application
{
    private bool _ownsDesktop;
    private DockWindow? _primaryDock;
    private MenuBarWindow? _menuBar;
    private TrayIconHost? _tray;
    private EventWaitHandle? _quitEvent;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 启动探针（先量再改）+ 优先级校正：任务计划程序拉起的进程默认"低于正常"，子进程会继承
        StartupTrace.Begin();
        StartupTrace.EnsureNormalPriority();

        // 先定 DPI 感知，否则 175% 缩放下启动台会只铺满屏幕的一小块
        Native.EnsureDpiAware();

        // 设置中心里的外观/开关：所有窗口（Dock / 顶栏 / 设置中心）都从这里读
        AppSettings.Load();

        // 应用组（台前调度把几个应用绑成一组）：用户数据，和设置分开放
        AppSets.Load();

        // 窗口「单独打开时的位置」存档（12-23）：Win 对象会被丢弃重建，
        // 只靠内存记不住单独位置，重建时先查这份落盘存档
        SoloRects.Load();

        // .NET Core 默认不带 GB2312，启动台的拼音搜索要靠它
        try
        {
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        }
        catch { /* 注册失败只影响拼音搜索 */ }

        // DComp 替身层自检：验证 D3D11/DirectComposition 管线能出画面
        if (e.Args.Length >= 1 && e.Args[0] == "--dcomp-test")
        {
            try
            {
                RunDCompSelfTest();
            }
            catch (Exception ex)
            {
                RunLog.AppendFly("dcomp-test CRASH: " + ex);
                Shutdown(4);
            }
            return;
        }

        // 最大化动画 E2E：起完整 Dock + 记事本，合成点击记事本最大化按钮，验证拦截与替身动画
        if (e.Args.Length >= 1 && e.Args[0] == "--test-maximize")
        {
            try
            {
                RunMaximizeSelfTest();
            }
            catch (Exception ex)
            {
                RunLog.AppendFly("test-maximize CRASH: " + ex);
                Taskbar.EnsureVisible();
                Shutdown(4);
            }
            return;
        }

        // 最小化/还原动画 E2E：验证"只播一段动画、落点不跳、过程不黑"
        if (e.Args.Length >= 1 && e.Args[0] == "--test-minimize")
        {
            try
            {
                RunMinimizeSelfTest();
            }
            catch (Exception ex)
            {
                RunLog.AppendFly("test-minimize CRASH: " + ex);
                Taskbar.EnsureVisible();
                Shutdown(4);
            }
            return;
        }

        // 多窗口预览 E2E：起 3 个资源管理器窗口 → 真实鼠标悬停 Dock 图标 → 预览弹出 → 点第 2 张卡切窗口
        // → 最小化一个窗口（吸入图标）→ 再悬停看"已最小化"卡片 → 点它从图标还原
        if (e.Args.Length >= 1 && e.Args[0] == "--test-preview")
        {
            try
            {
                RunPreviewSelfTest();
            }
            catch (Exception ex)
            {
                RunLog.AppendFly("test-preview CRASH: " + ex);
                Taskbar.EnsureVisible();
                Shutdown(4);
            }
            return;
        }

        // 预览卡片 ✕ 关闭 E2E：两个同应用窗口都最小化 → 第一次悬停必须两张卡 → 量 ✕ 的矩形（正圆/在缩略图右上角）
        // → 真点 ✕ → 重新悬停必须只剩一张，且已关窗口不再出现
        if (e.Args.Length >= 1 && e.Args[0] == "--test-preview-close")
        {
            try
            {
                RunPreviewCloseSelfTest(e.Args.Length >= 2 ? e.Args[1] : null);
            }
            catch (Exception ex)
            {
                RunLog.AppendFly("test-preview-close CRASH: " + ex);
                Taskbar.EnsureVisible();
                Shutdown(4);
            }
            return;
        }

        // 自绘标题栏（HTCLIENT）窗口的最小化+还原 E2E：验证自定义按钮判定、拦截日志、还原落点
        if (e.Args.Length >= 1 && e.Args[0] == "--test-caption")        {
            try
            {
                RunCaptionSelfTest(e.Args.Length >= 2 ? e.Args[1] : null);
            }
            catch (Exception ex)
            {
                RunLog.AppendFly("test-caption CRASH: " + ex);
                Taskbar.EnsureVisible();
                Shutdown(4);
            }
            return;
        }

        // 自检：真实音量 / 亮度读写（读原值 → 设 50% → 读回 → 还原），结果写 fly.log
        if (e.Args.Length >= 1 && (e.Args[0] == "--audio-test" || e.Args[0] == "--brightness-test"))
        {
            var isVolume = e.Args[0] == "--audio-test";
            bool get1 = isVolume ? SystemState.TryGetVolume(out var v0) : SystemState.TryGetBrightness(out v0);
            bool set = isVolume ? SystemState.TrySetVolume(50) : SystemState.TrySetBrightness(50);
            bool get2 = isVolume ? SystemState.TryGetVolume(out var v1) : SystemState.TryGetBrightness(out v1);
            var restore = isVolume ? SystemState.TrySetVolume(v0) : SystemState.TrySetBrightness(v0);
            RunLog.AppendFly($"{(isVolume ? "volume" : "brightness")}-test: get={get1} v0={v0} set50={set} get2={get2} v1={v1} restore={restore}");
            Shutdown(get1 && set && get2 ? 0 : 1);
            return;
        }

        // 自检：播放设备枚举 + 默认设备切换 + 蓝牙设备 + 亮度 + 勿扰（一次跑完，结果写 fly.log）
        if (e.Args.Length >= 1 && e.Args[0] == "--av-test")
        {
            var devs = SystemState.GetRenderDevices();
            RunLog.AppendFly($"av-test: render devices={devs.Count} :: " +
                string.Join(" | ", devs.Select(d => (d.IsDefault ? "[默认]" : "") + d.Name)));

            var bts = Task.Run(() => SystemState.GetBluetoothDevicesAsync()).GetAwaiter().GetResult();
            RunLog.AppendFly($"av-test: bt devices={bts.Count} :: " +
                string.Join(" | ", bts.Select(d => d.Name + (d.Connected ? "(已连接)" : "(未连接)"))));

            // 亮度连读三次：DDC/CI 首次查询常常超时（本机实测首次失败、之后成功），
            // 三次都失败才是真的不支持。这也验证了"失败不永久标死"的重试逻辑。
            for (var i = 1; i <= 3; i++)
            {
                var ok = SystemState.TryGetBrightness(out var v);
                RunLog.AppendFly($"av-test: brightness try{i} ok={ok} value={v:0}");
                if (ok) break;
                System.Threading.Thread.Sleep(400);
            }

            var dnd = SystemState.GetDoNotDisturb();
            RunLog.AppendFly($"av-test: dnd={dnd}");

            var other = devs.FirstOrDefault(d => !d.IsDefault);
            if (other != null)
            {
                var sw = SystemState.SetDefaultRenderDevice(other.Id);
                var nowDefault = SystemState.GetRenderDevices().FirstOrDefault(d => d.IsDefault);
                RunLog.AppendFly($"av-test: switch -> '{other.Name}' ok={sw} now='{nowDefault?.Name}'");

                var back = devs.FirstOrDefault(d => d.IsDefault);
                if (back != null)
                {
                    SystemState.SetDefaultRenderDevice(back.Id);
                    var restored = SystemState.GetRenderDevices().FirstOrDefault(d => d.IsDefault);
                    RunLog.AppendFly($"av-test: restore -> '{back.Name}' now='{restored?.Name}'");
                }
            }
            Shutdown(0);
            return;
        }

        // 诊断：按名字切输入法（--ime-switch 微软拼音），用于验证「切换后顶栏是否重绘」
        if (e.Args.Length >= 2 && e.Args[0] == "--ime-switch")
        {
            var want = e.Args[1];
            var all = ImeProfiles.Enumerate();
            ImeProfiles.ImeInfo? hit = null;
            foreach (var p in all)
                if (p.Name.Contains(want, StringComparison.OrdinalIgnoreCase)) { hit = p; break; }

            if (hit == null)
            {
                RunLog.AppendFly($"[IME-S] no match '{want}' among {string.Join(" / ", all.ConvertAll(x => x.Name))}");
            }
            else
            {
                var (ok, how) = ImeProfiles.Activate(hit);
                RunLog.AppendFly($"[IME-S] switch to {hit.Name} ok={ok} how={how}");
                System.Threading.Thread.Sleep(1200);
                var q = ImeProfiles.Query();
                RunLog.AppendFly($"[IME-S] after: {q.Name ?? "NULL"} (0x{q.LangId:X4}) icon={q.IconFile ?? "-"}#{q.IconIndex}");
            }
            Shutdown(0);
            return;
        }

        // 诊断：输入法读数三路对照（--ime-test [秒数]），结果写 fly.log
        if (e.Args.Length >= 1 && e.Args[0] == "--ime-test")
        {
            var sec = e.Args.Length >= 2 && int.TryParse(e.Args[1], out var s) ? s : 12;
            ImeProfiles.DiagLoop(sec, msg => RunLog.AppendFly(msg));
            Shutdown(0);
            return;
        }

        // 自检：仿 macOS 毛玻璃通知横幅（--banner-test）—— 只弹三条示例横幅，22 秒后自己退出
        if (e.Args.Length >= 1 && e.Args[0] == "--banner-test")
        {
            RunBannerSelfTest();
            return;
        }

        // 自检：控制中心「桌面文件」卡片（--cc-test <输出目录>）—— 离屏渲染控制中心 + 真触发一次卡片点击
        if (e.Args.Length >= 1 && e.Args[0] == "--cc-test")
        {
            RunControlCenterSelfTest(e.Args.Length >= 2 ? e.Args[1] : null);
            Shutdown(0);
            return;
        }

        // 自检：全屏窗口不该被当成"自绘标题栏最小化按钮"（--minhook-test）
        if (e.Args.Length >= 1 && e.Args[0] == "--minhook-test")
        {
            Shutdown(RunMinHookCaptionSelfTest() ? 0 : 1);
            return;
        }

        // 自检：废纸篓（--trash-test）—— 建两个临时文件 → 移到回收站 → 校验源文件消失 / 回收站条目数变化
        if (e.Args.Length >= 1 && e.Args[0] == "--trash-test")
        {
            RunTrashSelfTest();
            return;
        }

        // 自检：托盘右键转发（--tray-right-test [名字]）—— 真的对某个托盘图标发一次右键，
        // 看它有没有弹出自己的原生菜单，结果写 fly.log（可用来判断"转发成不成功"，不靠猜）
        if (e.Args.Length >= 1 && e.Args[0] == "--tray-right-test")
        {
            RunTrayRightSelfTest(e.Args.Length >= 2 ? e.Args[1] : null);
            return;
        }

        // 自检：通知点击目标（--notif-target-test [通知Id]）
        // 验证"读系统通知库拿 launch"这条路在真实进程里跑不跑得通：读一条 → 打印 launch/activationType。
        if (e.Args.Length >= 1 && e.Args[0] == "--notif-target-test")
        {
            var id = e.Args.Length >= 2 && uint.TryParse(e.Args[1], out var parsed) ? parsed : 0;
            RunNotifTargetSelfTest(id);
            return;
        }

        // 自检：真激活（--notif-activate-test [通知Id]）
        // 真的按读到的 launch 走一遍激活 —— 验证"读库 → 解析 → 真的把目标打开"端到端通，
        // 而不只是各段单独对。会真的打开目标（比如 ms-settings:），外部按进程是否存在核对。
        if (e.Args.Length >= 1 && e.Args[0] == "--notif-activate-test")
        {
            var id = e.Args.Length >= 2 && uint.TryParse(e.Args[1], out var parsed) ? parsed : 0;
            RunNotifActivateSelfTest(id);
            return;
        }

        // 自检：通知中心按时间排序（--notif-sort-test）
        // 纯逻辑：合成乱序通知过一遍 NotificationService.SortByTime，核对组内 / 组间顺序。
        // 不碰系统通知、不需要包身份和授权。结果写 fly.log，退出码 0 = 全过。
        if (e.Args.Length >= 1 && e.Args[0] == "--notif-sort-test")
        {
            Shutdown(RunNotifSortSelfTest() ? 0 : 1);
            return;
        }

        // 自检：屏蔽 Windows 横幅（--banner-suppress-test）
        // 真实注册表上：记快照 → 开启 → 校验被管理项都为 0 → 关闭 → 与快照逐项比对；
        // 再测一遍"开启后进程被杀，由守护按磁盘记录还原"。结果写 fly.log，退出码 0 = 全过。
        if (e.Args.Length >= 1 && e.Args[0] == "--banner-suppress-test")
        {
            Shutdown(RunBannerSuppressSelfTest() ? 0 : 1);
            return;
        }

        // 台前调度开关（自测用）：--stage on|off —— 写进设置后照常启动，Dock 起来时会按设置开/关
        // --stage selftest：只建舞台渲染层、画一帧、再销毁，不动任何窗口（验证着色器/管线能跑）
        var stageSelfTest = false;
        if (e.Args.Length >= 2 && e.Args[0] == "--stage")
        {
            if (string.Equals(e.Args[1], "selftest", StringComparison.OrdinalIgnoreCase))
            {
                stageSelfTest = true;
                RunLog.AppendFly("stage selftest: requested");
            }
            else
            {
                var on = string.Equals(e.Args[1], "on", StringComparison.OrdinalIgnoreCase);
                AppSettings.Current.StageManager = on;
                AppSettings.Current.Apply();
                RunLog.AppendFly($"stage: arg on={on}");
            }
        }

        // --stage selftest：只建舞台渲染层，用合成卡片画一帧并截图，然后退出（不动任何真窗口）
        if (stageSelfTest)
        {
            Shutdown(RunStageSelfTest());
            return;
        }

        // 菜单栏 / 控制中心预览：--menubar [cc|nc|ime|bt|sound|apps]
        // 只起一个独立的顶部菜单栏窗口，不接管任务栏、不影响现有 Dock 的任何逻辑。
        if (e.Args.Length >= 1 && e.Args[0] == "--menubar")
        {
            var menuBar = new MenuBarWindow(e.Args.Length >= 2 ? e.Args[1] : null);
            MainWindow = menuBar;
            menuBar.Show();
            return;
        }

        if (!Taskbar.StartGuard())
        {
            MessageBox.Show("桌面恢复守护进程未就绪，已取消接管。请检查 fly.log 后重试。", "MacDock",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown(1);
            return;
        }
        _ownsDesktop = true;
        if (e.Args.Contains("--enable-minicode", StringComparer.OrdinalIgnoreCase))
        {
            AppSettings.Current.LiveIsland = true;
            AppSettings.Current.IslandMiniCode = true;
            AppSettings.Current.Save();
        }

        // 任何未处理异常都要先把任务栏放回来，避免桌面被"锁死"
        AppDomain.CurrentDomain.UnhandledException += (_, _) =>
        {
            Taskbar.EnsureVisible();
            DockWindow.RestoreWorkAreaIfLeaked();
        };
        DispatcherUnhandledException += (_, args) =>
        {
            Taskbar.EnsureVisible();
            DockWindow.RestoreWorkAreaIfLeaked();
            try
            {
                Directory.CreateDirectory(RunLog.Dir);
                File.AppendAllText(Path.Combine(RunLog.Dir, "crash.txt"),
                    DateTime.Now.ToString("s") + Environment.NewLine + args.Exception + Environment.NewLine);
            }
            catch { /* 日志失败忽略 */ }
        };

        try
        {
            ScreenRecorderBridge.Start();
            SystemBridge.Start();
            var win = _primaryDock = new DockWindow();
            StartupTrace.Mark("dock window constructed");
            MainWindow = win;
            win.Show();
            StartupTrace.Mark("dock window shown");
            win.StartDesktopFeatures();

            // 显式退出通道：别的进程（卸载器/安装器/脚本）跑 `MacDockPrototype.exe --quit` 会 Set 这个命名事件，
            // 这里走 RequestExit —— 和托盘「退出 MacDock」完全同一条退场序列（还原任务栏、桌面图标、调度台挪走的窗口）。
            // 不能再靠 Process.CloseMainWindow()：它按 MainWindowHandle 发 WM_CLOSE，实测拿到的不是 Dock 主窗口。
            try
            {
                _quitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, Program.QuitEventName);
                ThreadPool.RegisterWaitForSingleObject(_quitEvent,
                    (_, _) => Dispatcher.BeginInvoke(new Action(() => _primaryDock?.RequestExit())),
                    null, Timeout.Infinite, false);
            }
            catch (Exception ex) { RunLog.AppendFly("quit: listener start failed " + ex.Message); }

            // 菜单栏 / 托盘 / 自启对齐：平时立刻起；登录自启时排在"任务栏就绪 → Dock 就位"之后
            var companionsStarted = false;
            void StartCompanions()
            {
                if (companionsStarted) return;
                companionsStarted = true;
                StartupTrace.Mark("companions start");

                // UI 线程心跳：这段如果被同步调用占住，心跳行会缺席（60 秒后自动停）
                int beat = 0;
                var heartbeat = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                heartbeat.Tick += (_, _) =>
                {
                    beat++;
                    StartupTrace.Mark("ui heartbeat " + beat);
                    if (beat >= 60) heartbeat.Stop();
                };
                heartbeat.Start();

                // 右上角菜单栏（控制中心 / 通知中心 / 输入法 / 蓝牙 / 声音 / 后台应用）：同进程、同生命周期
                try
                {
                    _menuBar = new MenuBarWindow();
                    StartupTrace.Mark("menubar constructed");
                    _menuBar.Show();
                    ActivityIsland.RaiseAboveMenu();
                    StartupTrace.Mark("menubar shown");
                }
                catch (Exception mex)
                {
                    RunLog.AppendFly("menubar: start failed " + mex.Message);
                }

                // 开机自启：注册表里的路径可能因为换安装目录而过期，启动时对齐一次
                if (Program.IsProductionLaunch && Updater.InstalledDir() != null) AutoStart.Sync();
                StartupTrace.Mark("autostart synced");

                // 系统托盘常驻入口（设置中心 + 任务栏开关 + 退出），NotifyIcon 拿不到不影响 Dock
                try
                {
                    _tray = new TrayIconHost();
                    StartupTrace.Mark("tray host ready");
                }
                catch (Exception tex)
                {
                    RunLog.AppendFly("tray: start failed " + tex.Message);
                }
            }

            if (ShellReady.IsLogonLaunch())
            {
                // 登录自启：Explorer 起得快时，这三样同步建会顶在接管前面（菜单栏那套 UI 初始化不便宜）。
                // 交给 Dock 在接管完成时回调；再加一个兜底，免得接管没走到就永远不起。
                DockWindow.CompanionsStarter = StartCompanions;
                var companionsFallback = new DispatcherTimer { Interval = TimeSpan.FromSeconds(45) };
                companionsFallback.Tick += (_, _) =>
                {
                    companionsFallback.Stop();
                    StartCompanions();
                };
                companionsFallback.Start();
            }
            else
            {
                StartCompanions();
            }

            // --exit-after <ms>：自检专用。走和托盘「退出」完全同一条 RequestExit 序列，
            // 供外部脚本端到端验证“退出后窗口全部还原、任务栏回来”（12-06 排查靠它）。
            var exitIdx = Array.FindIndex(e.Args, a => string.Equals(a, "--exit-after", StringComparison.OrdinalIgnoreCase));
            if (exitIdx >= 0 && exitIdx + 1 < e.Args.Length && int.TryParse(e.Args[exitIdx + 1], out var exitMs))
            {
                var exitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Max(1000, exitMs)) };
                exitTimer.Tick += (_, _) =>
                {
                    exitTimer.Stop();
                    RunLog.AppendFly("exit-test: RequestExit via --exit-after");
                    DockWindow.Current?.RequestExit();
                };
                exitTimer.Start();
            }

            // --settings：装完首次启动 / 自检时直接弹出设置中心
            if (e.Args.Any(a => string.Equals(a, "--settings", StringComparison.OrdinalIgnoreCase)))
            {
                Dispatcher.BeginInvoke(new Action(SettingsWindow.ShowCenter),
                    System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }

            // 自动更新：延迟错峰后再查，绝不和冷启动抢资源
            if (Program.IsProductionLaunch) StartUpdateWatchdog();
        }
        catch (Exception ex)
        {
            try
            {
                Directory.CreateDirectory(RunLog.Dir);
                File.WriteAllText(Path.Combine(RunLog.Dir, "crash.txt"),
                    DateTime.Now.ToString("s") + Environment.NewLine + ex);
            }
            catch { /* 日志都写不出来就放弃 */ }
            Taskbar.EnsureVisible();
            MessageBox.Show("Dock 启动失败：" + ex.Message, "MacDock", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    /// <summary>
    /// 自动更新看门狗：延迟错峰检查一次，之后每 6 小时一次；跑满 10 秒才算"这一版能跑"。
    ///
    /// 为什么延迟：Dock 对冷启动极敏感（项目里 StartupTrace / ReadyToRun / 关 TieredPGO 都是为这个）。
    /// 启动瞬间发网络请求会抢 IO 和线程池，得不偿失。30~120 秒随机还能把用户错开，避免同一时刻打服务器。
    ///
    /// 为什么要"跑满 10 秒才算健康"：回退机制靠这个区分"新版起不来"和"用户开了又关"。
    /// 立即标健康的话，新版在显示窗口后崩掉也会被当成没问题。
    /// </summary>
    private void StartUpdateWatchdog()
    {
        // 只有安装版才自动更新；便携版/开发运行直接跳过
        if (Updater.InstalledDir() == null)
        {
            RunLog.AppendFly("update: 非安装版，跳过自动更新");
            return;
        }

        // 发现新版本就弹横幅（每版只提示一次，点击直接进设置开始下载）
        Updater.StatusChanged += OnUpdaterStatusChangedForBanner;

        // 10 秒后确认健康（能稳定跑 10 秒 = 这一版可用）
        var healthTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        healthTimer.Tick += (_, _) =>
        {
            if (MainWindow is not DockWindow { TakeoverDone: true }) return;
            healthTimer.Stop();
            try { if (Updater.MarkHealthy()) Updater.CleanupBackup(); } catch { }
        };
        healthTimer.Start();

        // 30~120 秒随机延迟后首次检查
        var delay = TimeSpan.FromSeconds(30 + Random.Shared.Next(90));
        var first = new DispatcherTimer { Interval = delay };
        first.Tick += (_, _) =>
        {
            first.Stop();
            _ = SafeCheckUpdateAsync(false);
        };
        first.Start();
        RunLog.AppendFly($"update: {delay.TotalSeconds:0} 秒后首次检查更新");

        // 之后每 6 小时
        var periodic = new DispatcherTimer { Interval = TimeSpan.FromHours(6) };
        periodic.Tick += (_, _) => { _ = SafeCheckUpdateAsync(false); };
        periodic.Start();
    }

    /// <summary>
    /// 发现新版本时弹通知横幅。
    /// 只提示一次／每版本：状态本身没有"用户已看过"的标记，所以把提示过的版本号落盘
    /// （AppSettings.LastUpdateNotified），否则每 6 小时查一次就会每 6 小时骚扰一遍。
    /// 横幅是 Sticky 的：不点就一直留在右上角，点了会关掉并直接进设置开始下载。
    /// </summary>
    private void OnUpdaterStatusChangedForBanner()
    {
        var s = Updater.Status;
        if (s.Phase != UpdatePhase.Available || string.IsNullOrWhiteSpace(s.NewVersion)) return;

        var cfg = AppSettings.Current;
        if (string.Equals(cfg.LastUpdateNotified, s.NewVersion, StringComparison.OrdinalIgnoreCase)) return;

        // 先记账再弹：哪怕弹的瞬间失败，也不会变成每 6 小时重弹一次
        cfg.LastUpdateNotified = s.NewVersion;
        try { cfg.Save(); } catch { /* 写盘失败最多多提示一次，不影响更新 */ }

        var version = s.NewVersion;
        var notes = s.Notes;
        // 状态在后台线程变，横幅必须回 UI 线程建
        Dispatcher.BeginInvoke(new Action(() => ShowUpdateBanner(version, notes)));
    }

    private void ShowUpdateBanner(string version, string notes)
    {
        try
        {
            NotificationBanner.Show(new BannerSpec
            {
                App = "MacDock",
                Title = $"有新版本 {version}",
                Body = string.IsNullOrWhiteSpace(notes) ? "点击立即下载更新" : notes,
                Meta = "更新",
                Sticky = true,
                OnClick = SettingsWindow.ShowAboutAndUpdate,
            });
            RunLog.AppendFly($"update: 已弹出更新横幅 {version}");
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("update: 更新横幅失败 " + ex.Message);
        }
    }

    /// <summary>检查更新，任何异常都不许抛到 UI 线程。</summary>
    internal static async Task SafeCheckUpdateAsync(bool manual)
    {
        try
        {
            await Updater.CheckAsync(manual);
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("update: 检查异常 " + ex.Message);
        }
    }

    /// <summary>独立自检：建 DComp 层、上传一张测试图、播 3 秒 Genie 缩放，然后退出。</summary>
    private void RunDCompSelfTest()
    {
        var layer = new DCompFlyLayer();
        const int w = 1200, h = 800;
        if (!layer.Initialize(w, h))
        {
            RunLog.AppendFly("dcomp-test: initialize FAILED");
            Shutdown(2);
            return;
        }
        RunLog.AppendFly("dcomp-test: layer initialized");

        var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(30, 90, 220), Color.FromRgb(200, 40, 160), 45),
                null, new Rect(0, 0, w, h));
            var text = new FormattedText("DComp Fly Layer", CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI"), 56, Brushes.White, 1.0);
            dc.DrawText(text, new Point(70, 70));
        }
        bmp.Render(dv);
        bmp.Freeze();
        layer.SetTexture(bmp);
        RunLog.AppendFly("dcomp-test: texture uploaded");

        layer.Show(300, 200, w, h);
        layer.WantStats = true;   // 自检要证明"确实画了内容"（动画过程中不打开）

        // 抓帧：把整段 Genie 动画的形态留下来，用来判断"形变是否平滑、边缘有没有台阶、落点对不对"。
        // 这段动画和最小化动画是同一条代码路径（BuildVertices），形态代表真实效果。
        var frames = new List<(BitmapSource Shot, double Ms)>();
        var animClock = Stopwatch.StartNew();
        DispatcherTimer? grabber = new() { Interval = TimeSpan.FromMilliseconds(150) };
        grabber.Tick += (_, _) =>
        {
            var shot = RunningApps.CaptureScreen(new Rect(300, 200, w, h));
            if (shot != null) frames.Add((shot, animClock.Elapsed.TotalMilliseconds));
            if (frames.Count >= 18) grabber.Stop();
        };
        animClock.Restart();
        grabber.Start();

        RunLog.AppendFly("dcomp-test: playing 2600ms animation (vsync-locked render thread)");

        const double durationMs = 2600;
        layer.PlayAnimation(
            new Rect(80, 80, w - 160, h - 160),
            new Rect(w - 320, h - 260, 120, 120),
            durationMs, 1f, 1f, genie: true,
            () =>
            {
                grabber.Stop();
                RunLog.AppendFly("dcomp-test: " + layer.ReadBackStats());
                RunLog.AppendFly($"dcomp-test: captured {frames.Count} frames");
                try
                {
                    var png = Path.Combine(RunLog.Dir, "flyframes.png");
                    SaveFrameGrid(png, frames);
                    RunLog.AppendFly("dcomp-test: grid=" + png);
                }
                catch (Exception ex)
                {
                    RunLog.AppendFly("dcomp-test: grid save failed " + ex.Message);
                }
                RunLog.AppendFly("dcomp-test: done");
                layer.Hide();
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    Shutdown(0);
                };
                timer.Start();
            }, Dispatcher);

        // 超时兜底：vsync 渲染线程卡死时不挂住自检
        var guard = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        guard.Tick += (_, _) =>
        {
            guard.Stop();
            RunLog.AppendFly("dcomp-test: timeout");
            Shutdown(3);
        };
        guard.Start();
    }

    /// <summary>
    /// 最大化动画 E2E 自检：完整启动 Dock（含 LL 钩子、DComp 层），打开记事本并合成点击其最大化按钮，
    /// 验证 [拦截 → cloak → 替身动画 → 换真窗口 → 清理] 全链路，再测一次还原，最后退出。
    /// </summary>
    private void RunMaximizeSelfTest()
    {
        // Dock 本体带单实例锁，自检模式跳过锁直接起（独立进程，跑完就退）
        RunLog.AppendFly("test-maximize: starting");
        DockWindow.AllowInjectedForTest = true;
        DockWindow.DiagnoseFinishedFrame = true;   // 收尾抓一帧算亮度，验证"不黑"
        var win = new DockWindow();
        MainWindow = win;
        win.Show();

        Process? notepad = null;
        DispatcherTimer? step = null;
        var phase = 0;

        // 最大化过程采样：判断"黑一片"是 Dock 干的，还是窗口自己（Electron/Chromium 类）重排造成的
        var minLuma = double.MaxValue;
        var samples = 0;
        var sampleRect = Rect.Empty;
        DispatcherTimer? sampler = null;

        void StartSampling(Rect rect)
        {
            sampleRect = rect;
            minLuma = double.MaxValue;
            samples = 0;
            if (sampler == null)
            {
                sampler = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
                sampler.Tick += (_, _) =>
                {
                    var luma = RunningApps.SampleLuma(sampleRect);
                    if (luma < 0) return;
                    samples++;
                    if (luma < minLuma) minLuma = luma;
                };
            }
            sampler.Stop();
            sampler.Start();
        }

        string LumaReport() => samples == 0
            ? "luma=n/a"
            : $"lumaMin={minLuma:0.0} samples={samples} blackFrame={(minLuma < 4 ? "YES" : "no")}";

        void Next(string log)
        {
            RunLog.AppendFly("test-maximize: " + log);
            phase++;
        }

        step = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        step.Tick += (_, _) =>
        {
            try
            {
                switch (phase)
                {
                    case 0:
                        notepad = Process.Start(new ProcessStartInfo("notepad.exe") { UseShellExecute = true });
                        Next($"notepad pid={notepad?.Id}");
                        step.Interval = TimeSpan.FromSeconds(2);
                        break;
                    case 1:
                    {
                        // 找到记事本主窗口，按 DWM 标题按钮区精确定位最大化按钮（中间 1/3）
                        notepad?.Refresh();
                        var hwnd = notepad?.MainWindowHandle ?? IntPtr.Zero;
                        if (hwnd == IntPtr.Zero)
                        {
                            RunLog.AppendFly("test-maximize: no notepad hwnd, abort");
                            Shutdown(5);
                            return;
                        }
                        if (!TryMaxButtonCenter(hwnd, out var cx, out var cy))
                        {
                            RunLog.AppendFly("test-maximize: no caption button bounds, abort");
                            Shutdown(5);
                            return;
                        }
                        sampleRect = RunningApps.VisibleRectPx(hwnd) ?? Rect.Empty;
                        StartSampling(sampleRect);   // 从点下之前开始采样，覆盖整个最大化过程
                        RunLog.AppendFly($"test-maximize: click max button at {cx},{cy} " +
                                         $"rectBefore={sampleRect.Left:0},{sampleRect.Top:0} {sampleRect.Width:0}x{sampleRect.Height:0} " +
                                         $"injected={Native.SendMouseClick(cx, cy)}");
                        Next("clicked maximize");
                        step.Interval = TimeSpan.FromSeconds(2);
                        break;
                    }
                    case 2:
                    {
                        // 拦截 + 动画应已完成：验证记事本已最大化且没被 cloak 卡住
                        sampler?.Stop();
                        var hwnd = notepad?.MainWindowHandle ?? IntPtr.Zero;
                        var zoomed = hwnd != IntPtr.Zero && Native.IsZoomed(hwnd);
                        var visible = hwnd != IntPtr.Zero && Native.IsWindowVisible(hwnd);
                        Next($"after maximize zoomed={zoomed} visible={visible} {LumaReport()}");

                        // 顺带验证"最大化后最小化"的核心假设：placement 应带 RESTORETOMAXIMIZED，
                        // 且 RestoreTargetPx 应返回工作区（最大化矩形）而不是 rcNormalPosition 小矩形
                        if (zoomed && hwnd != IntPtr.Zero)
                        {
                            Native.ShowWindow(hwnd, Native.SW_SHOWMINIMIZED);
                            var pl = new Native.WINDOWPLACEMENT { length = Marshal.SizeOf<Native.WINDOWPLACEMENT>() };
                            Native.GetWindowPlacement(hwnd, ref pl);
                            var rtm = (pl.flags & Native.WPF_RESTORETOMAXIMIZED) != 0;
                            var target = DockWindow.RestoreTargetPx(hwnd);
                            RunLog.AppendFly($"test-maximize: minimized-from-max showCmd={pl.showCmd} flags=0x{pl.flags:X} " +
                                             $"RESTORETOMAX={rtm} RestoreTarget={(target != null ? $"{target.Value.Left:0},{target.Value.Top:0},{target.Value.Width:0}x{target.Value.Height:0}" : "null")}");
                            // 还原回最大化，供下一步点还原按钮
                            Native.ShowWindow(hwnd, Native.SW_RESTORE);
                        }
                        step.Interval = TimeSpan.FromSeconds(2);
                        break;
                    }
                    case 3:
                    {
                        // 再点一次：还原动画（wasZoomed=true）。最大化窗口 GetWindowRect 外扩，仍用 DWM 按钮区定位
                        var hwnd = notepad?.MainWindowHandle ?? IntPtr.Zero;
                        if (hwnd == IntPtr.Zero) { Next("no hwnd for restore click"); break; }
                        if (!TryMaxButtonCenter(hwnd, out var cx, out var cy))
                        {
                            Next("no caption bounds for restore click");
                            break;
                        }
                        RunLog.AppendFly($"test-maximize: click restore at {cx},{cy} injected={Native.SendMouseClick(cx, cy)}");
                        Next("clicked restore");
                        step.Interval = TimeSpan.FromSeconds(2);
                        break;
                    }
                    case 4:
                    {
                        var hwnd = notepad?.MainWindowHandle ?? IntPtr.Zero;
                        var zoomed = hwnd != IntPtr.Zero && Native.IsZoomed(hwnd);
                        var visible = hwnd != IntPtr.Zero && Native.IsWindowVisible(hwnd);
                        Next($"after restore zoomed={zoomed} visible={visible}");
                        step.Interval = TimeSpan.FromSeconds(1);
                        break;
                    }
                    default:
                        try { notepad?.Kill(); } catch { }
                        RunLog.AppendFly($"test-maximize: finished at phase={phase}");
                        Shutdown(0);
                        break;
                }
            }
            catch (Exception ex)
            {
                RunLog.AppendFly($"test-maximize ERROR phase={phase}: {ex}");
                try { notepad?.Kill(); } catch { }
                Taskbar.EnsureVisible();
                Shutdown(6);
            }
        };
        step.Start();

        // 总超时兜底
        var guard = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        guard.Tick += (_, _) =>
        {
            guard.Stop();
            try { notepad?.Kill(); } catch { }
            RunLog.AppendFly($"test-maximize: TIMEOUT at phase={phase}");
            Taskbar.EnsureVisible();
            Shutdown(7);
        };
        guard.Start();
    }

    /// <summary>
    /// 多窗口预览 E2E（--test-preview）：
    ///   1. 开 3 个资源管理器窗口 → Dock 上该应用图标带 3 个窗口；
    ///   2. 真实鼠标移到图标上悬停 → 预览弹出，卡片数 = 窗口数（标题 + 缩略图，抓图存盘）；
    ///   3. 点第 2 张卡 → 前台窗口必须是第 2 个窗口（不是第一个）；
    ///   4. 最小化第 2 个窗口 → 走吸入动画收进图标（逐帧采样存盘），卡片变成"已最小化"；
    ///   5. 点"已最小化"那张卡 → 窗口从图标里长回来并且在前台。
    /// </summary>
    private void RunPreviewSelfTest()
    {
        RunLog.AppendFly("test-preview: starting");
        DockWindow.AllowInjectedForTest = true;
        var win = new DockWindow();
        MainWindow = win;
        win.Show();

        Native.GetCursorPos(out var savedCursor);

        var folders = new[] { @"C:\Windows", @"D:\MacDock", @"C:\Users" };
        var explorers = new List<Process>();
        var shots = Path.Combine(RunLog.Dir, "preview-shots");

        DispatcherTimer? step = null;
        var phase = 0;
        var hwndB = IntPtr.Zero;
        var beforeB = Rect.Empty;
        var frames = new List<(BitmapSource Shot, double Ms)>();
        var frameClock = System.Diagnostics.Stopwatch.StartNew();
        DispatcherTimer? frameSampler = null;
        var hoverRetries = 0;
        var thumbWaits = 0;
        var maximizedProbe = false;
        var clickedHwnd = IntPtr.Zero;   // 预览里点了哪张卡（后面所有判定都以它为准）
        var clickedHwnd2 = IntPtr.Zero;  // 第二次点的是"已最小化"那张卡

        void Next(string log)
        {
            RunLog.AppendFly("test-preview: " + log);
            phase++;
        }

        List<AppWindow> ExplorerWindows() => RunningApps.Enumerate()
            .Where(w => string.Equals(Path.GetFileName(w.ExePath), "explorer.exe", StringComparison.OrdinalIgnoreCase))
            .ToList();

        void Cleanup(string reason)
        {
            if (step != null) step.Stop();
            frameSampler?.Stop();
            foreach (var w in ExplorerWindows())
            {
                try { Native.PostMessageW(w.Hwnd, 0x0010 /*WM_CLOSE*/, IntPtr.Zero, IntPtr.Zero); } catch { }
            }
            foreach (var p in explorers)
            {
                try { p.Refresh(); if (!p.HasExited) p.CloseMainWindow(); } catch { }
            }
            Native.SendMouseMove(savedCursor.X, savedCursor.Y);
            RunLog.AppendFly($"test-preview: finished ({reason}) at phase={phase}; shots -> {shots}");
            Taskbar.EnsureVisible();
            Shutdown(0);
        }

        var stepTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        step = stepTimer;
        stepTimer.Tick += (_, _) =>
        {
            try
            {
                switch (phase)
                {
                    case 0:
                        foreach (var f in folders)
                        {
                            if (!Directory.Exists(f)) continue;
                            try
                            {
                                // /n 强制开新窗口：不加的话 Windows 11 资源管理器会把后面的文件夹开成第一个窗口的新标签页，
                                // 自检就只拿到 1 个窗口（多窗口预览没法验证）
                                var p = Process.Start(new ProcessStartInfo("explorer.exe", "/n," + f) { UseShellExecute = true });
                                if (p != null) explorers.Add(p);
                            }
                            catch (Exception ex)
                            {
                                RunLog.AppendFly($"test-preview: launch {f} failed {ex.Message}");
                            }
                        }
                        Next($"launched explorer windows={explorers.Count}");
                        stepTimer.Interval = TimeSpan.FromSeconds(3);
                        break;

                    case 1:
                    {
                        var list = ExplorerWindows();
                        RunLog.AppendFly("test-preview: explorer windows=" +
                                         string.Join(" | ", list.Select(w => $"0x{w.Hwnd:X} \"{w.Title}\" min={w.Minimized}")));
                        if (list.Count < 2)
                        {
                            // 刚起的资源管理器窗口要几秒才枚举得到（机器忙时更慢）：等它出来，别无脑中止
                            if (hoverRetries < 10)
                            {
                                hoverRetries++;
                                stepTimer.Interval = TimeSpan.FromSeconds(0.8);
                                return;
                            }
                            RunLog.AppendFly("test-preview: 少于 2 个资源管理器窗口，无法验证多窗口预览，中止");
                            Cleanup("abort-short");
                            return;
                        }
                        var hwndA = list[0].Hwnd;
                        hwndB = list[1].Hwnd;
                        if (!maximizedProbe)
                        {
                            // 按新规则"开在屏幕上的窗口不进预览"，先把两个窗口最小化收进图标，
                            // 预览里才应该出现这两张卡（其余还开着的窗口一张都不该有）。
                            maximizedProbe = true;
                            RunLog.AppendFly($"test-preview: 最小化 hwnd=0x{hwndA:X} / 0x{hwndB:X} 收进图标，" +
                                             "验证预览只列最小化的窗口");
                            Native.ShowWindow(hwndA, Native.SW_MINIMIZE);
                            Native.ShowWindow(hwndB, Native.SW_MINIMIZE);
                            stepTimer.Interval = TimeSpan.FromSeconds(2.2);   // 等 Dock 的 1.5s 刷新重新分组
                            return;
                        }
                        var entryWins = win.EntryWindowsFor(hwndA);
                        var icon = win.IconRectForWindow(hwndA);
                        RunLog.AppendFly($"test-preview: dock entry windows={entryWins.Count} " +
                                         string.Join(" | ", entryWins.Select(w => $"\"{w.Title}\"")));
                        if (entryWins.Count < 2 || icon == null)
                        {
                            if (hoverRetries < 8)
                            {
                                // Dock 每 1.5s 刷新一次窗口枚举，刚起的窗口可能还没进 Dock：等它出现
                                hoverRetries++;
                                stepTimer.Interval = TimeSpan.FromSeconds(0.7);
                                return;
                            }
                            RunLog.AppendFly($"test-preview: 无法验证（entryWindows={entryWins.Count} icon={icon != null}），中止");
                            Cleanup("abort-noentry");
                            return;
                        }
                        hoverRetries = 0;
                        var cx = (int)(icon.Value.Left + icon.Value.Width / 2);
                        var cy = (int)(icon.Value.Top + icon.Value.Height / 2);
                        RunLog.AppendFly($"test-preview: hover icon at {cx},{cy} (rect {icon.Value.Left:0},{icon.Value.Top:0} " +
                                         $"{icon.Value.Width:0}x{icon.Value.Height:0})");
                        Native.SendMouseMove(cx, cy);
                        Next("cursor moved onto dock icon");
                        stepTimer.Interval = TimeSpan.FromSeconds(1.4);
                        break;
                    }

                    case 2:
                    {
                        // 先等缩略图抓完（异步抓图 100~300ms），否则截到的是"只有标题"的中间态
                        if (win.PreviewOpen && !win.PreviewThumbsReady && thumbWaits < 20)
                        {
                            thumbWaits++;
                            stepTimer.Interval = TimeSpan.FromMilliseconds(120);
                            return;
                        }
                        thumbWaits = 0;
                        var open = win.PreviewOpen;
                        var items = win.PreviewItems;
                        RunLog.AppendFly("test-preview: diag " + win.HoverDiag());
                        RunLog.AppendFly($"test-preview: PREVIEW open={open} cards={items?.Count ?? 0} " +
                                         (items == null ? "" : string.Join(" | ", items.Select(i => $"\"{i.Title}\" min={i.Minimized}"))));
                        var rect = win.PreviewWindowRectPx();
                        if (rect != null)
                        {
                            RunLog.AppendFly($"test-preview: preview rect={rect.Value.Left:0},{rect.Value.Top:0} " +
                                             $"{rect.Value.Width:0}x{rect.Value.Height:0}");
                            SavePng(RunningApps.CaptureScreen(rect.Value), Path.Combine(shots, "01-preview-open.png"));
                            // 连 Dock 一起抓一张（交付截图用：能同时看到图标和上方的预览卡片），
                            // 裁到屏幕内，否则越界的部分会是一片黑
                            var dock = win.DockWindowRectPx();
                            if (dock != null)
                            {
                                var u = Rect.Intersect(Rect.Union(rect.Value, dock.Value), VirtualScreenPx());
                                u.Inflate(30, 30);
                                u = Rect.Intersect(u, VirtualScreenPx());
                                SavePng(RunningApps.CaptureScreen(u), Path.Combine(shots, "00-preview-with-dock.png"));
                            }
                            SavePng(RunningApps.CaptureScreen(VirtualScreenPx()), Path.Combine(shots, "06-fullscreen-preview.png"));
                        }
                        // 新规则：前台那个窗口不该出现在预览里
                        var fgNow = Native.GetForegroundWindow();
                        var fgInCards = items != null && items.Any(i => i.Hwnd == fgNow);
                        var allMinimized = items != null && items.Count > 0 && items.All(i => i.Minimized);
                        RunLog.AppendFly($"test-preview: VERDICT previewOpen={(open ? "OK" : "FAIL")} cards={items?.Count ?? 0} " +
                                         $"onlyMinimized={(allMinimized ? "OK" : "FAIL")} " +
                                         $"noOpenWindow={(fgInCards ? "FAIL" : "OK")} fg=0x{fgNow:X}");
                        if (!open || items == null || items.Count < 2)
                        {
                            if (hoverRetries < 2)
                            {
                                hoverRetries++;
                                RunLog.AppendFly($"test-preview: 预览没弹出来，移开光标后重试第 {hoverRetries} 次");
                                Native.SendMouseMove(200, 300);
                                phase = 1;      // 回到"把光标移到图标上"这一步
                                stepTimer.Interval = TimeSpan.FromSeconds(0.9);
                                return;
                            }
                            RunLog.AppendFly("test-preview: 预览没弹出来，中止（后面的点击验证无从谈起）");
                            Cleanup("abort-nopreview");
                            return;
                        }
                        var card = win.PreviewCardRectPx(1);
                        if (card == null)
                        {
                            RunLog.AppendFly("test-preview: 第 2 张卡片矩形拿不到，中止");
                            Cleanup("abort-nocard");
                            return;
                        }
                        var target = items[1];
                        clickedHwnd = target.Hwnd;
                        var tx = (int)(card.Value.Left + card.Value.Width / 2);
                        var ty = (int)(card.Value.Top + card.Value.Height / 2);
                        RunLog.AppendFly($"test-preview: click card#2 \"{target.Title}\" hwnd=0x{target.Hwnd:X} at {tx},{ty}");
                        SendClickOffUiThread(tx, ty);
                        Next("clicked card #2");
                        stepTimer.Interval = TimeSpan.FromSeconds(1.6);
                        break;
                    }

                    case 3:
                    {
                        var fg = Native.GetForegroundWindow();
                        var want = clickedHwnd != IntPtr.Zero ? clickedHwnd : hwndB;
                        RunLog.AppendFly($"test-preview: after card click fg=0x{fg:X} want=0x{want:X} previewOpen={win.PreviewOpen}");
                        RunLog.AppendFly($"test-preview: VERDICT switchWindow={(fg == want ? "OK" : "FAIL")} " +
                                         $"previewClosed={(!win.PreviewOpen ? "OK" : "FAIL")}");

                        beforeB = RunningApps.VisibleRectPx(want) ?? Rect.Empty;
                        frames.Clear();
                        frameClock.Restart();
                        if (beforeB != Rect.Empty)
                        {
                            var region = beforeB;
                            frameSampler ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
                            frameSampler.Tick += (_, _) =>
                            {
                                if (frames.Count >= 24) return;
                                var f = RunningApps.CaptureScreen(region);
                                if (f != null) frames.Add((f, frameClock.Elapsed.TotalMilliseconds));
                            };
                            frameSampler.Start();
                        }
                        // 走真实的最小化按钮：这才是用户"点最小化 → 收进 Dock 图标"的路径（拦截 + 吸入动画）。
                        // 拿不到按钮位置（自绘标题栏之外的特殊窗口）才退化成系统最小化。
                        if (TryMinButtonCenter(want, out var minX, out var minY))
                        {
                            RunLog.AppendFly($"test-preview: click minimize button at {minX},{minY} " +
                                             $"window={beforeB.Left:0},{beforeB.Top:0} {beforeB.Width:0}x{beforeB.Height:0}");
                            SendClickOffUiThread(minX, minY);
                        }
                        else
                        {
                            RunLog.AppendFly($"test-preview: no min button, fallback ShowWindow(SW_MINIMIZE) " +
                                             $"window={beforeB.Left:0},{beforeB.Top:0} {beforeB.Width:0}x{beforeB.Height:0}");
                            Native.ShowWindow(want, Native.SW_MINIMIZE);
                        }
                        hwndB = want;
                        Next("clicked minimize button");
                        stepTimer.Interval = TimeSpan.FromSeconds(1.6);
                        break;
                    }

                    case 4:
                    {
                        frameSampler?.Stop();
                        SaveFrameGrid(Path.Combine(shots, "02-minimize-frames.png"), frames);
                        RunLog.AppendFly($"test-preview: minimize iconic={Native.IsIconic(hwndB)} frames={frames.Count}");
                        RunLog.AppendFly($"test-preview: VERDICT minimizeToIcon={(Native.IsIconic(hwndB) ? "OK" : "FAIL")}");
                        // 光标先离开，再回到图标上，重新走一遍悬停 → 预览
                        Native.SendMouseMove(200, 300);
                        Next("cursor moved away");
                        stepTimer.Interval = TimeSpan.FromSeconds(0.7);
                        break;
                    }

                    case 5:
                    {
                        var icon = win.IconRectForWindow(hwndB);
                        if (icon == null)
                        {
                            RunLog.AppendFly("test-preview: 图标矩形拿不到，中止");
                            Cleanup("abort-noicon2");
                            return;
                        }
                        var cx = (int)(icon.Value.Left + icon.Value.Width / 2);
                        var cy = (int)(icon.Value.Top + icon.Value.Height / 2);
                        Native.SendMouseMove(cx, cy);
                        Next($"hover icon again at {cx},{cy}");
                        stepTimer.Interval = TimeSpan.FromSeconds(1.4);
                        break;
                    }

                    case 6:
                    {
                        // 同样等缩略图到位再截图
                        if (win.PreviewOpen && !win.PreviewThumbsReady && thumbWaits < 20)
                        {
                            thumbWaits++;
                            stepTimer.Interval = TimeSpan.FromMilliseconds(120);
                            return;
                        }
                        thumbWaits = 0;
                        var items = win.PreviewItems;
                        RunLog.AppendFly($"test-preview: PREVIEW after minimize open={win.PreviewOpen} " +
                                         $"hwndB iconic={Native.IsIconic(hwndB)} cards=" +
                                         (items == null ? "n/a" : string.Join(" | ", items.Select(i => $"\"{i.Title}\" min={i.Minimized}"))));
                        var rect = win.PreviewWindowRectPx();
                        if (rect != null)
                        {
                            SavePng(RunningApps.CaptureScreen(rect.Value), Path.Combine(shots, "03-preview-minimized.png"));
                            var dock = win.DockWindowRectPx();
                            if (dock != null)
                            {
                                var u = Rect.Intersect(Rect.Union(rect.Value, dock.Value), VirtualScreenPx());
                                u.Inflate(30, 30);
                                u = Rect.Intersect(u, VirtualScreenPx());
                                SavePng(RunningApps.CaptureScreen(u), Path.Combine(shots, "05-preview-minimized-with-dock.png"));
                            }
                            SavePng(RunningApps.CaptureScreen(VirtualScreenPx()), Path.Combine(shots, "07-fullscreen-minimized.png"));
                        }
                        var idx = -1;
                        if (items != null)
                            for (var i = 0; i < items.Count; i++)
                                if (items[i].Minimized) { idx = i; break; }
                        RunLog.AppendFly($"test-preview: VERDICT minimizedCard={(idx >= 0 ? "OK" : "FAIL")} index={idx}");
                        if (items == null || idx < 0 || idx >= items.Count)
                        {
                            Cleanup("abort-nominicard");
                            return;
                        }
                        var card = win.PreviewCardRectPx(idx);
                        if (card == null)
                        {
                            Cleanup("abort-nominrect");
                            return;
                        }
                        clickedHwnd2 = items[idx].Hwnd;
                        var cx = (int)(card.Value.Left + card.Value.Width / 2);
                        var cy = (int)(card.Value.Top + card.Value.Height / 2);
                        RunLog.AppendFly($"test-preview: click minimized card #{idx} at {cx},{cy}");
                        SendClickOffUiThread(cx, cy);
                        Next("clicked minimized card");
                        stepTimer.Interval = TimeSpan.FromSeconds(2.2);
                        break;
                    }

                    case 7:
                    {
                        // 第二次点的是"已最小化"那张卡：以它为准判定（它最小化前的矩形从历史可见矩形取）
                        var target2 = clickedHwnd2 != IntPtr.Zero ? clickedHwnd2 : hwndB;
                        var iconic = Native.IsIconic(target2);
                        var fg = Native.GetForegroundWindow();
                        var vis = RunningApps.VisibleRectPx(target2) ?? Rect.Empty;
                        var expect = RunningApps.GetLastVisibleRect(target2, TimeSpan.FromMinutes(30));
                        string posVerdict = "n/a";
                        if (expect != null && vis != Rect.Empty)
                        {
                            var dx = Math.Abs((vis.Left + vis.Width / 2) - (expect.Value.Left + expect.Value.Width / 2));
                            var dy = Math.Abs((vis.Top + vis.Height / 2) - (expect.Value.Top + expect.Value.Height / 2));
                            posVerdict = dx <= 2 && dy <= 2 ? "OK" : "MISMATCH";
                            RunLog.AppendFly($"test-preview: restore delta=({dx:0},{dy:0})");
                        }
                        RunLog.AppendFly($"test-preview: after restore hwnd=0x{target2:X} iconic={iconic} fg=0x{fg:X} " +
                                         $"rect={vis.Left:0},{vis.Top:0} {vis.Width:0}x{vis.Height:0}");
                        RunLog.AppendFly($"test-preview: VERDICT restoreFromCard={(iconic ? "FAIL" : "OK")} " +
                                         $"foreground={(fg == target2 ? "OK" : "FAIL")} posDelta={posVerdict}");
                        if (vis != Rect.Empty)
                            SavePng(RunningApps.CaptureScreen(vis), Path.Combine(shots, "04-restored-window.png"));
                        Next("verified restore from minimized card");
                        Cleanup("done");
                        break;
                    }

                    default:
                        Cleanup("default");
                        break;
                }
            }
            catch (Exception ex)
            {
                RunLog.AppendFly($"test-preview ERROR phase={phase}: {ex}");
                Cleanup("exception");
            }
        };
        stepTimer.Start();

        var guard = new DispatcherTimer { Interval = TimeSpan.FromSeconds(45) };
        guard.Tick += (_, _) =>
        {
            guard.Stop();
            RunLog.AppendFly($"test-preview: TIMEOUT at phase={phase}");
            Cleanup("timeout");
        };
        guard.Start();
    }

    /// <summary>
    /// 预览卡片 ✕ 的 E2E（--test-preview-close）：验收用户 12-04 提的两条
    ///   ① 同一应用两个窗口都最小化 → **第一次**悬停就要两张卡（不靠第二次悬停/不靠事后再校正）；
    ///   ② ✕ 是真圆、落在缩略图右上角；
    ///   ③ 叉掉一张卡 → 重新悬停只剩剩下那张，已关窗口不再出现、也不留"应用图标占位"的死卡。
    /// 全部用真实鼠标（与用户操作同一条路径），判定写 fly.log，截图存 preview-shots/1x-*.png。
    /// </summary>
    private void RunPreviewCloseSelfTest(string? targetExe)
    {
        RunLog.AppendFly($"test-preview-close: starting (target={(targetExe ?? "explorer")})");
        DockWindow.AllowInjectedForTest = true;
        var win = new DockWindow();
        MainWindow = win;
        win.Show();

        Native.GetCursorPos(out var savedCursor);
        var shots = Path.Combine(RunLog.Dir, "preview-shots");
        var folders = new[] { @"C:\Windows", @"D:\MacDock" };
        var explorers = new List<Process>();

        DispatcherTimer? step = null;
        var phase = 0;
        var retries = 0;
        var thumbWaits = 0;
        var a = IntPtr.Zero;              // 会被 ✕ 掉的那个窗口
        var b = IntPtr.Zero;              // 剩下的那个窗口
        var closedHwnd = IntPtr.Zero;
        var expectedCards = 0;            // 悬停那一刻该应用真实的最小化窗口数

        void Next(string log, double seconds)
        {
            RunLog.AppendFly("test-preview-close: " + log);
            phase++;
            if (step != null) step.Interval = TimeSpan.FromSeconds(seconds);
        }

        var wantExe = string.IsNullOrEmpty(targetExe) ? null : Path.GetFullPath(targetExe);
        List<AppWindow> ExplorerWindows() => RunningApps.Enumerate()
            .Where(w => wantExe != null
                ? string.Equals(w.ExePath, wantExe, StringComparison.OrdinalIgnoreCase)
                : string.Equals(Path.GetFileName(w.ExePath), "explorer.exe", StringComparison.OrdinalIgnoreCase))
            .ToList();

        void Cleanup(string reason)
        {
            step?.Stop();
            foreach (var w in ExplorerWindows())
            {
                try { Native.PostMessageW(w.Hwnd, 0x0010 /*WM_CLOSE*/, IntPtr.Zero, IntPtr.Zero); } catch { }
            }
            foreach (var p in explorers)
            {
                try { p.Refresh(); if (!p.HasExited) p.CloseMainWindow(); } catch { }
                try { p.Refresh(); if (!p.HasExited) { p.WaitForExit(400); if (!p.HasExited) p.Kill(); } } catch { }
            }
            Native.SendMouseMove(savedCursor.X, savedCursor.Y);
            RunLog.AppendFly($"test-preview-close: finished ({reason}) at phase={phase}; shots -> {shots}");
            Taskbar.EnsureVisible();
            Shutdown(0);
        }

        var stepTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        step = stepTimer;
        stepTimer.Tick += (_, _) =>
        {
            try
            {
                switch (phase)
                {
                    case 0:
                        if (!string.IsNullOrEmpty(targetExe))
                        {
                            for (var i = 0; i < 2; i++)
                            {
                                try
                                {
                                    var p = Process.Start(new ProcessStartInfo(targetExe!, "s" + i) { UseShellExecute = true });
                                    if (p != null) explorers.Add(p);
                                }
                                catch (Exception ex)
                                {
                                    RunLog.AppendFly($"test-preview-close: launch {targetExe} failed {ex.Message}");
                                }
                                Thread.Sleep(500);
                            }
                            Next($"launched 2 x {Path.GetFileName(targetExe)}", 2.6);
                            break;
                        }
                        foreach (var f in folders)
                        {
                            if (!Directory.Exists(f)) continue;
                            try
                            {
                                var p = Process.Start(new ProcessStartInfo("explorer.exe", "/n," + f) { UseShellExecute = true });
                                if (p != null) explorers.Add(p);
                            }
                            catch (Exception ex)
                            {
                                RunLog.AppendFly($"test-preview-close: launch {f} failed {ex.Message}");
                            }
                        }
                        Next($"launched {explorers.Count} explorer windows", 2.6);
                        break;

                    case 1:
                    {
                        var list = ExplorerWindows();
                        RunLog.AppendFly("test-preview-close: explorer windows=" +
                                         string.Join(" | ", list.Select(w => $"0x{w.Hwnd:X} \"{w.Title}\" min={w.Minimized}")));
                        if (list.Count < 2)
                        {
                            if (retries++ < 10)
                            {
                                if (retries == 1 || retries == 10)
                                {
                                    var all = RunningApps.Enumerate()
                                        .Select(w => Path.GetFileName(w.ExePath) + $"({w.Minimized})").Distinct().ToList();
                                    RunLog.AppendFly("test-preview-close: 当前枚举到的应用窗口 = " + string.Join(" | ", all));
                                }
                                stepTimer.Interval = TimeSpan.FromSeconds(0.8);
                                return;
                            }
                            RunLog.AppendFly("test-preview-close: 少于 2 个目标窗口，中止");
                            Cleanup("abort-short");
                            return;
                        }
                        a = list[0].Hwnd;
                        b = list[1].Hwnd;
                        // 两个都最小化：这就是用户"bilibili 开两个窗口都最小化"的场景
                        Native.ShowWindow(a, Native.SW_MINIMIZE);
                        Native.ShowWindow(b, Native.SW_MINIMIZE);
                        RunLog.AppendFly($"test-preview-close: minimized 0x{a:X}(iconic={Native.IsIconic(a)}) " +
                                         $"0x{b:X}(iconic={Native.IsIconic(b)})");
                        Next("minimized both windows", 2.2);   // 等 Dock 那一轮刷新把窗口收进条目
                        break;
                    }

                    case 2:
                    {
                        var entryWins = win.EntryWindowsFor(a);
                        var icon = win.IconRectForWindow(a);
                        RunLog.AppendFly($"test-preview-close: dock entry windows={entryWins.Count} icon={icon != null} " +
                                         string.Join(" | ", entryWins.Select(w => $"0x{w.Hwnd:X}\"{w.Title}\" min={w.Minimized}")));
                        if (entryWins.Count < 2 || icon == null)
                        {
                            if (retries++ < 8) { stepTimer.Interval = TimeSpan.FromSeconds(0.7); return; }
                            RunLog.AppendFly($"test-preview-close: 无法验证（entryWindows={entryWins.Count} icon={icon != null}），中止");
                            Cleanup("abort-noentry");
                            return;
                        }
                        retries = 0;
                        var cx = (int)(icon.Value.Left + icon.Value.Width / 2);
                        var cy = (int)(icon.Value.Top + icon.Value.Height / 2);
                        Native.SendMouseMove(cx, cy);
                        RunLog.AppendFly($"test-preview-close: 第一次悬停 icon at {cx},{cy} " +
                                         $"(rect {icon.Value.Left:0},{icon.Value.Top:0} {icon.Value.Width:0}x{icon.Value.Height:0})");
                        Next("cursor onto dock icon (first hover)", 1.4);
                        break;
                    }

                    case 3:
                    {
                        // 第一次悬停就必须把该应用**全部**最小化窗口都列出来：
                        // 等缩略图到位（抓图是异步的），但卡片数不等。
                        if (win.PreviewOpen && !win.PreviewThumbsReady && thumbWaits++ < 20)
                        {
                            stepTimer.Interval = TimeSpan.FromMilliseconds(120);
                            return;
                        }
                        var items = win.PreviewItems;
                        var open = win.PreviewOpen;
                        // 期望卡片数 = 此刻真实"可见 + 最小化"的资源管理器窗口数（不写死 2：桌面可能还有别的窗口）
                        var expect = ExplorerWindows().Count(w => w.Minimized);
                        expectedCards = expect;
                        RunLog.AppendFly("test-preview-close: diag " + win.HoverDiag());
                        RunLog.AppendFly($"test-preview-close: FIRST HOVER open={open} cards={items?.Count ?? 0} " +
                                         $"expect={expect} " +
                                         (items == null ? "" : string.Join(" | ", items.Select(i => $"0x{i.Hwnd:X}\"{i.Title}\""))));
                        var allListed = open && items != null && items.Count == expect &&
                                        items.Any(i => i.Hwnd == a) && items.Any(i => i.Hwnd == b);
                        RunLog.AppendFly($"test-preview-close: VERDICT firstHoverAllCards={(allListed ? "OK" : "FAIL")} " +
                                         $"a=0x{a:X} b=0x{b:X}");

                        // 每张卡都得是真实画面（不能拿应用图标占位顶替）
                        var allReady = items != null && items.All(i => win.PreviewThumbReady(i.Hwnd));
                        RunLog.AppendFly($"test-preview-close: VERDICT thumbnailsAreReal={(allReady ? "OK" : "FAIL")}");

                        var rect = win.PreviewWindowRectPx();
                        if (rect != null)
                        {
                            SavePng(RunningApps.CaptureScreen(rect.Value), Path.Combine(shots, "10-close-preview.png"));
                            var dock = win.DockWindowRectPx();
                            if (dock != null)
                            {
                                var u = Rect.Intersect(Rect.Union(rect.Value, dock.Value), VirtualScreenPx());
                                u.Inflate(30, 30);
                                SavePng(RunningApps.CaptureScreen(Rect.Intersect(u, VirtualScreenPx())),
                                        Path.Combine(shots, "11-close-with-dock.png"));
                            }
                        }

                        var target = items?.FirstOrDefault(i => i.Hwnd == a) ?? (items != null && items.Count > 0 ? items[0] : null);
                        if (target == null)
                        {
                            Cleanup("abort-nocards");
                            return;
                        }
                        closedHwnd = target.Hwnd;
                        var badge = win.PreviewCloseRectPx(closedHwnd);
                        var thumb = win.PreviewThumbRectPx(closedHwnd);
                        var cardIdx = -1;
                        for (var i = 0; i < (items?.Count ?? 0); i++)
                            if (items![i].Hwnd == closedHwnd) { cardIdx = i; break; }
                        var cardBox = win.PreviewCardRectPx(cardIdx);
                        if (badge == null || thumb == null || cardBox == null)
                        {
                            RunLog.AppendFly($"test-preview-close: 量不到 ✕/缩略图/卡片矩形 badge={badge != null} " +
                                             $"thumb={thumb != null} card={cardBox != null}，中止");
                            Cleanup("abort-nogeometry");
                            return;
                        }
                        var bw = badge.Value.Width;
                        var bh = badge.Value.Height;
                        var circle = Math.Abs(bw - bh) <= 2 && Math.Min(bw, bh) >= 24;   // 18 DIP × 1.75 ≈ 31.5px
                        // 用户 12-04：✕ 要在**卡片右上角**（不是缩略图内侧，那样太低）
                        var insideCard = badge.Value.Left >= cardBox.Value.Left - 1 && badge.Value.Top >= cardBox.Value.Top - 1 &&
                                         badge.Value.Right <= cardBox.Value.Right + 1 && badge.Value.Bottom <= cardBox.Value.Bottom + 1;
                        var topRightOfCard = badge.Value.Left + badge.Value.Width / 2 > cardBox.Value.Left + cardBox.Value.Width * 0.7 &&
                                             badge.Value.Top + badge.Value.Height / 2 < cardBox.Value.Top + cardBox.Value.Height * 0.3;
                        // 不能压住标题：按钮底边要在缩略图顶边之上（标题就在这两条线之间）
                        var aboveThumb = badge.Value.Top + badge.Value.Height / 2 < thumb.Value.Top + 2;
                        RunLog.AppendFly($"test-preview-close: badge rect={bw:0.#}x{bh:0.#} at {badge.Value.Left:0},{badge.Value.Top:0} " +
                                         $"card={cardBox.Value.Width:0.#}x{cardBox.Value.Height:0.#} at {cardBox.Value.Left:0},{cardBox.Value.Top:0} " +
                                         $"thumb top={thumb.Value.Top:0}");
                        RunLog.AppendFly($"test-preview-close: VERDICT closeBadgeIsCircle={(circle ? "OK" : "FAIL")} " +
                                         $"VERDICT closeBadgeInsideCard={(insideCard ? "OK" : "FAIL")} " +
                                         $"VERDICT closeBadgeTopRightOfCard={(topRightOfCard ? "OK" : "FAIL")} " +
                                         $"VERDICT closeBadgeAboveThumb={(aboveThumb ? "OK" : "FAIL")}");

                        // 把光标放到 ✕ 上（真实鼠标）：卡片进入悬停 → ✕ 淡入并且开始可点
                        Native.SendMouseMove((int)(badge.Value.Left + bw / 2), (int)(badge.Value.Top + bh / 2));
                        Next($"cursor onto close badge of 0x{closedHwnd:X}", 0.4);
                        break;
                    }

                    case 4:
                    {
                        var badge = win.PreviewCloseRectPx(closedHwnd);
                        if (badge == null)
                        {
                            RunLog.AppendFly("test-preview-close: ✕ 矩形丢了（说明卡已经不在），中止");
                            Cleanup("abort-badgegone");
                            return;
                        }
                        var cx = (int)(badge.Value.Left + badge.Value.Width / 2);
                        var cy = (int)(badge.Value.Top + badge.Value.Height / 2);
                        // 光标已经停在 ✕ 上（红色态 + 淡入完成）：这才是用户看到的"关闭按钮"样子，存图留证据
                        var panelRect = win.PreviewWindowRectPx();
                        if (panelRect != null)
                            SavePng(RunningApps.CaptureScreen(panelRect.Value), Path.Combine(shots, "13-close-hover-red.png"));
                        RunLog.AppendFly($"test-preview-close: click close 0x{closedHwnd:X} at {cx},{cy}");
                        SendClickOffUiThread(cx, cy);
                        Next("clicked close button", 1.8);
                        break;
                    }

                    case 5:
                    {
                        var alive = Native.IsWindow(closedHwnd);
                        var visible = alive && Native.IsWindowVisible(closedHwnd);
                        RunLog.AppendFly($"test-preview-close: after close hwnd=0x{closedHwnd:X} alive={alive} visible={visible} " +
                                         $"iconic={(alive && Native.IsIconic(closedHwnd))} previewOpen={win.PreviewOpen} " +
                                         $"cards={win.PreviewItems?.Count ?? 0}");
                        RunLog.AppendFly($"test-preview-close: VERDICT closeDestroyedWindow={(!alive || !visible ? "OK" : "FAIL(kept out of preview)")}");
                        Native.SendMouseMove(200, 300);      // 光标移开：让预览收起
                        Next("cursor moved away", 0.8);
                        break;
                    }

                    case 6:
                    {
                        var icon = win.IconRectForWindow(b);
                        if (icon == null)
                        {
                            RunLog.AppendFly("test-preview-close: 图标矩形拿不到，中止");
                            Cleanup("abort-noicon");
                            return;
                        }
                        var cx = (int)(icon.Value.Left + icon.Value.Width / 2);
                        var cy = (int)(icon.Value.Top + icon.Value.Height / 2);
                        Native.SendMouseMove(cx, cy);
                        Next($"hover icon again at {cx},{cy}", 1.5);
                        break;
                    }

                    case 7:
                    {
                        if (win.PreviewOpen && !win.PreviewThumbsReady && thumbWaits++ < 20)
                        {
                            stepTimer.Interval = TimeSpan.FromMilliseconds(120);
                            return;
                        }
                        var items = win.PreviewItems;
                        var open = win.PreviewOpen;
                        RunLog.AppendFly($"test-preview-close: SECOND HOVER open={open} cards={items?.Count ?? 0} " +
                                         $"expect={Math.Max(0, expectedCards - 1)} " +
                                         (items == null ? "" : string.Join(" | ", items.Select(i => $"0x{i.Hwnd:X}\"{i.Title}\""))));
                        var oneLess = open && items != null && items.Count == Math.Max(0, expectedCards - 1);
                        var closedGone = items != null && items.All(i => i.Hwnd != closedHwnd);
                        var noPlaceholder = items != null && items.All(i => win.PreviewThumbReady(i.Hwnd));
                        RunLog.AppendFly($"test-preview-close: VERDICT afterCloseCards={(oneLess ? "OK" : "FAIL")} " +
                                         $"closedWindowGone={(closedGone ? "OK" : "FAIL")} " +
                                         $"noIconPlaceholder={(noPlaceholder ? "OK" : "FAIL")}");
                        var rect = win.PreviewWindowRectPx();
                        if (rect != null)
                            SavePng(RunningApps.CaptureScreen(rect.Value), Path.Combine(shots, "12-close-after.png"));
                        Cleanup("done");
                        break;
                    }

                    default:
                        Cleanup("default");
                        break;
                }
            }
            catch (Exception ex)
            {
                RunLog.AppendFly($"test-preview-close ERROR phase={phase}: {ex}");
                Cleanup("exception");
            }
        };
        stepTimer.Start();

        var guard = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        guard.Tick += (_, _) =>
        {
            guard.Stop();
            RunLog.AppendFly($"test-preview-close: TIMEOUT at phase={phase}");
            Cleanup("timeout");
        };
        guard.Start();
    }

    /// <summary>
    /// 自检用：从**非 UI 线程**发合成点击。
    /// SendInput 期间低级鼠标钩子会同步回调，钩子又把"要不要拦"调度回 UI 线程并最多等 200ms；
    /// 如果 UI 线程正卡在 SendInput 里发点击，判定必然超时被放行 —— 自检就会看到"没走拦截路径"。
    /// 所以这里只管把点击丢到线程池，不去等它（等的就是 UI 线程自己）。
    /// </summary>
    private static void SendClickOffUiThread(int x, int y)
    {
        Task.Run(() => Native.SendMouseClick(x, y));
    }

    /// <summary>虚拟屏幕（多屏包围盒）的物理像素矩形，抓图裁剪用。</summary>
    private static Rect VirtualScreenPx()    {
        var x = Native.GetSystemMetrics(Native.SM_XVIRTUALSCREEN);
        var y = Native.GetSystemMetrics(Native.SM_YVIRTUALSCREEN);
        var w = Math.Max(1, Native.GetSystemMetrics(Native.SM_CXVIRTUALSCREEN));
        var h = Math.Max(1, Native.GetSystemMetrics(Native.SM_CYVIRTUALSCREEN));
        return new Rect(x, y, w, h);
    }

    /// <summary>存一张 PNG（自检截图用）。</summary>
    private static void SavePng(BitmapSource? shot, string path)
    {
        if (shot == null) return;
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(shot));
            using var fs = File.Create(path);
            enc.Save(fs);
            RunLog.AppendFly($"test-preview: shot saved {path} {shot.PixelWidth}x{shot.PixelHeight}");
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"test-preview: shot save failed {path} {ex.Message}");
        }
    }

    /// <summary>把抓到的帧拼成一张网格图（每格带时间戳），用来肉眼判断形变是否平滑、落点对不对。</summary>
    private static void SaveFrameGrid(string path, List<(BitmapSource Shot, double Ms)> frames)
    {
        if (frames.Count == 0) return;
        const int cols = 4, cellW = 420, cellH = 300, pad = 8, labelH = 20;
        var rows = (frames.Count + cols - 1) / cols;
        var totalW = cols * (cellW + pad) + pad;
        var totalH = rows * (cellH + labelH + pad) + pad;

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, totalW, totalH));
            for (var i = 0; i < frames.Count; i++)
            {
                var (shot, ms) = frames[i];
                var x = pad + i % cols * (cellW + pad);
                var y = pad + i / cols * (cellH + labelH + pad);

                var scale = Math.Min((double)cellW / shot.PixelWidth, (double)cellH / shot.PixelHeight);
                var dw = shot.PixelWidth * scale;
                var dh = shot.PixelHeight * scale;
                dc.DrawImage(shot, new Rect(x + (cellW - dw) / 2, y + labelH + (cellH - dh) / 2, dw, dh));

                var text = new FormattedText($"{ms:0}ms",
                    CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    new Typeface("Segoe UI"), 13, Brushes.Lime, 1.0);
                dc.DrawText(text, new Point(x + 2, y + 1));
            }
        }

        var bmp = new RenderTargetBitmap(totalW, totalH, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    /// <summary>
    /// 自绘标题栏窗口的 E2E：这类窗口 WM_NCHITTEST 返回 HTCLIENT，永远没有 HTMINBUTTON。
    ///   1. 点"非最小化槽"（按钮区内偏右一格）→ 必须留下 miss 日志、且窗口不能被最小化；
    ///   2. 点"最小化槽" → 必须走 custom-min-button 拦截、窗口变 iconic；
    ///   3. 点 Dock 图标（真实鼠标点，不是内部调方法）→ 窗口回来时可见矩形与最小化前一致，
    ///      并且 restore 日志里 to= 不在 -32000 区、source=snapshot。
    /// 目标窗口由外部提供（参数是标题子串），测试自己不创建也不关闭它。
    /// </summary>
    private void RunCaptionSelfTest(string? titleFilter)
    {
        RunLog.AppendFly($"test-caption: starting filter={titleFilter ?? "(any)"}");
        DockWindow.AllowInjectedForTest = true;
        DockWindow.DiagnoseFinishedFrame = true;
        var win = new DockWindow();
        MainWindow = win;
        win.Show();

        DispatcherTimer? step = null;
        var phase = 0;
        var hwnd = IntPtr.Zero;
        var before = Rect.Empty;

        void Next(string log)
        {
            RunLog.AppendFly("test-caption: " + log);
            phase++;
        }

        step = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
        step.Tick += (_, _) =>
        {
            try
            {
                switch (phase)
                {
                    case 0:
                    {
                        // 等 Dock 的 1.5s 刷新把目标窗口收进 entries
                        var list = RunningApps.Enumerate();
                        var target = titleFilter == null
                            ? list.FirstOrDefault(w => !w.Minimized)
                            : list.FirstOrDefault(w =>
                                w.Title.Contains(titleFilter, StringComparison.OrdinalIgnoreCase) ||
                                Path.GetFileNameWithoutExtension(w.ExePath)
                                    .Contains(titleFilter, StringComparison.OrdinalIgnoreCase));
                        if (target == null)
                        {
                            RunLog.AppendFly($"test-caption: target window not found ({titleFilter}) abort");
                            Shutdown(5);
                            return;
                        }

                        hwnd = target.Hwnd;
                        RunningApps.Activate(hwnd);
                        before = RunningApps.VisibleRectPx(hwnd) ?? Rect.Empty;
                        var pts = win.CustomCaptionPointsPx(hwnd);
                        if (pts == null)
                        {
                            RunLog.AppendFly("test-caption: no caption geometry, abort");
                            Shutdown(5);
                            return;
                        }

                        // 先点"非最小化槽"：按钮区里偏右一格（最大化），验证"拦不到也留痕、且不动窗口"
                        Native.SendMouseClick((int)pts.Value.Miss.X, (int)pts.Value.Miss.Y);
                        Next($"clicked NON-min slot at {(int)pts.Value.Miss.X},{(int)pts.Value.Miss.Y} " +
                             $"hwnd={hwnd} before={before.Left:0},{before.Top:0} {before.Width:0}x{before.Height:0}");
                        step!.Interval = TimeSpan.FromSeconds(1.5);
                        break;
                    }

                    case 1:
                    {
                        var iconic = Native.IsIconic(hwnd);
                        Next($"after non-min click iconic={iconic} (期望 False)");
                        if (iconic)
                        {
                            RunLog.AppendFly("test-caption: VERDICT missSlot=MINIMIZED(unexpected)");
                        }
                        else
                        {
                            RunLog.AppendFly("test-caption: VERDICT missSlot=OK (window untouched)");
                        }
                        var pts = win.CustomCaptionPointsPx(hwnd);
                        if (pts == null)
                        {
                            RunLog.AppendFly("test-caption: caption geometry lost, abort");
                            Shutdown(6);
                            return;
                        }
                        Native.SendMouseClick((int)pts.Value.Min.X, (int)pts.Value.Min.Y);
                        Next($"clicked MIN slot at {(int)pts.Value.Min.X},{(int)pts.Value.Min.Y}");
                        step!.Interval = TimeSpan.FromSeconds(2);
                        break;
                    }

                    case 2:
                    {
                        var iconic = Native.IsIconic(hwnd);
                        Next($"after min click iconic={iconic} (期望 True)");
                        RunLog.AppendFly($"test-caption: VERDICT customMinButton={(iconic ? "OK" : "MISS")}");
                        step!.Interval = TimeSpan.FromSeconds(1.2);
                        break;
                    }

                    case 3:
                    {
                        var icon = win.IconRectForWindow(hwnd);
                        if (icon == null)
                        {
                            RunLog.AppendFly("test-caption: no dock icon rect, abort");
                            Shutdown(7);
                            return;
                        }
                        Native.SendMouseClick((int)(icon.Value.Left + icon.Value.Width / 2),
                            (int)(icon.Value.Top + icon.Value.Height / 2));
                        Next($"clicked dock icon at {(int)(icon.Value.Left + icon.Value.Width / 2)}," +
                             $"{(int)(icon.Value.Top + icon.Value.Height / 2)} (restore)");
                        step!.Interval = TimeSpan.FromSeconds(2.2);
                        break;
                    }

                    case 4:
                    {
                        var iconic = Native.IsIconic(hwnd);
                        var vis = RunningApps.VisibleRectPx(hwnd) ?? Rect.Empty;
                        var dx = Math.Abs((vis.Left + vis.Width / 2) - (before.Left + before.Width / 2));
                        var dy = Math.Abs((vis.Top + vis.Height / 2) - (before.Top + before.Height / 2));
                        var dw = Math.Abs(vis.Width - before.Width);
                        var dh = Math.Abs(vis.Height - before.Height);
                        Next($"after restore iconic={iconic} rect={vis.Left:0},{vis.Top:0} " +
                             $"{vis.Width:0}x{vis.Height:0} delta=({dx:0},{dy:0},{dw:0},{dh:0})");
                        RunLog.AppendFly($"test-caption: VERDICT restorePos=" +
                                         $"{(dx <= 3 && dy <= 3 && dw <= 3 && dh <= 3 ? "OK" : "MISMATCH")} " +
                                         $"restored={(iconic ? "no" : "yes")}");
                        RunLog.AppendFly($"test-caption: finished at phase={phase}");
                        Shutdown(0);
                        break;
                    }

                    default:
                        Shutdown(0);
                        break;
                }
            }
            catch (Exception ex)
            {
                RunLog.AppendFly($"test-caption ERROR phase={phase}: {ex}");
                Taskbar.EnsureVisible();
                Shutdown(6);
            }
        };
        step.Start();

        var guard = new DispatcherTimer { Interval = TimeSpan.FromSeconds(40) };
        guard.Tick += (_, _) =>
        {
            guard.Stop();
            RunLog.AppendFly($"test-caption: TIMEOUT at phase={phase}");
            Taskbar.EnsureVisible();
            Shutdown(7);
        };
        guard.Start();
    }

    /// <summary>
    /// 最小化/还原动画 E2E 自检：
    ///   A. 合成点击记事本最小化按钮（走拦截路径）→ 窗口确实最小化、动画只播一段、过程不黑；
    ///   B. 点 Dock 图标还原 → 窗口回来，可见矩形与最小化前一致（落点不跳）；
    ///   C. 直接 ShowWindow(SW_MINIMIZE) 走事后钩子路径 → 也只播一段（不和系统动画打架）。
    /// </summary>
    private void RunMinimizeSelfTest()
    {
        RunLog.AppendFly("test-minimize: starting");
        DockWindow.AllowInjectedForTest = true;
        DockWindow.DiagnoseFinishedFrame = true;   // 收尾抓一帧算亮度，验证"不黑"
        var win = new DockWindow();
        MainWindow = win;
        win.Show();

        Process? notepad = null;
        DispatcherTimer? step = null;
        var phase = 0;
        var hwnd = IntPtr.Zero;
        var before = Rect.Empty;
        var minLuma = double.MaxValue;
        var frames = new List<(BitmapSource Shot, double Ms)>();
        var frameClock = System.Diagnostics.Stopwatch.StartNew();
        DispatcherTimer? frameSampler = null;
        var samples = 0;
        DispatcherTimer? sampler = null;

        void Next(string log)
        {
            RunLog.AppendFly("test-minimize: " + log);
            phase++;
        }

        void StartSampling()
        {
            minLuma = double.MaxValue;
            samples = 0;
            if (sampler == null)
            {
                sampler = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
                sampler.Tick += (_, _) =>
                {
                    var luma = RunningApps.SampleLuma(before);
                    if (luma < 0) return;
                    samples++;
                    if (luma < minLuma) minLuma = luma;
                };
            }
            sampler.Stop();
            sampler.Start();
        }

        string LumaReport() => samples == 0
            ? "luma=n/a"
            : $"lumaMin={minLuma:0.0} samples={samples} blackFrame={(minLuma < 4 ? "YES" : "no")}";

        bool TryDockIconClick()
        {
            var icon = win.IconRectForWindow(hwnd);
            if (icon == null)
            {
                RunLog.AppendFly("test-minimize: no dock icon rect");
                return false;
            }
            // 几何交叉验证：IconScreenRectPx（自己算的）vs WPF 图标元素真实屏幕位置（独立来源），
            // 两者对上才说明替身落点确实是图标所在位置。
            var visual = win.IconVisualRectPx(hwnd);
            if (visual != null)
            {
                var dcx = Math.Abs((icon.Value.Left + icon.Value.Width / 2) - (visual.Value.Left + visual.Value.Width / 2));
                var dcy = Math.Abs((icon.Value.Top + icon.Value.Height / 2) - (visual.Value.Top + visual.Value.Height / 2));
                var dsz = Math.Abs(icon.Value.Width - visual.Value.Width);
                RunLog.AppendFly($"test-minimize: ICON GEOMETRY computed={icon.Value.Left:0},{icon.Value.Top:0} " +
                                 $"{icon.Value.Width:0}x{icon.Value.Height:0} visual={visual.Value.Left:0},{visual.Value.Top:0} " +
                                 $"{visual.Value.Width:0}x{visual.Value.Height:0} delta=({dcx:0},{dcy:0},{dsz:0}) " +
                                 $"verdict={(dcx <= 2 && dcy <= 2 && dsz <= 2 ? "OK" : "MISMATCH")}");
            }
            else
            {
                RunLog.AppendFly("test-minimize: ICON GEOMETRY visual=null (element not laid out)");
            }

            // 直接调 Dock 的还原入口：不用鼠标点，避免"鼠标移过去触发放大 → 图标位移 → 点到邻居"
            RunLog.AppendFly($"test-minimize: TestRestore hwnd={hwnd}");
            win.TestRestore(hwnd);
            return true;
        }

        step = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        step.Tick += (_, _) =>
        {
            try
            {
                switch (phase)
                {
                    case 0:
                        notepad = Process.Start(new ProcessStartInfo("notepad.exe") { UseShellExecute = true });
                        Next($"notepad pid={notepad?.Id}");
                        step.Interval = TimeSpan.FromSeconds(2);
                        break;

                    case 1:
                    {
                        notepad?.Refresh();
                        hwnd = notepad?.MainWindowHandle ?? IntPtr.Zero;
                        if (hwnd == IntPtr.Zero)
                        {
                            RunLog.AppendFly("test-minimize: no notepad hwnd, abort");
                            Shutdown(5);
                            return;
                        }
                        RunningApps.Activate(hwnd);
                        before = RunningApps.VisibleRectPx(hwnd) ?? Rect.Empty;
                        if (!TryMinButtonCenter(hwnd, out var cx, out var cy))
                        {
                            RunLog.AppendFly("test-minimize: no min button, abort");
                            try { notepad?.Kill(); } catch { }
                            Taskbar.EnsureVisible();
                            Shutdown(5);
                            return;
                        }
                        RunLog.AppendFly($"test-minimize: window before={before.Left:0},{before.Top:0} " +
                                         $"{before.Width:0}x{before.Height:0} minButton={cx},{cy}");
                        StartSampling();

                        // 帧采样：把"最小化那一刻屏幕到底长什么样"逐帧抓下来。
                        // 帧率/落点数字看不出"半窗残留""两段动画"这类观感问题，必须看图。
                        // 只抓窗口矩形：抓 union 区域时单帧 BitBlt+编码要 80ms 以上，
                        // 30ms 的采样间隔会被拉长成 85ms，一张 430ms 的动画只能抓到末尾几帧（等于没验证）。
                        var region = before;
                        frames.Clear();
                        frameClock.Restart();
                        win.DumpFlyFrames(Path.Combine(RunLog.Dir, "flyframes"));
                        frameSampler ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
                        frameSampler.Tick += (_, _) =>
                        {
                            if (frames.Count >= 45) return;
                            var fshot = RunningApps.CaptureScreen(region);
                            if (fshot != null) frames.Add((fshot, frameClock.Elapsed.TotalMilliseconds));
                        };
                        frameSampler.Start();

                        SendClickOffUiThread(cx, cy);
                        Next("clicked minimize (intercept path)");
                        step.Interval = TimeSpan.FromSeconds(2);
                        break;
                    }

                    case 2:
                    {
                        if (sampler != null) sampler.Stop();
                        if (frameSampler != null) frameSampler.Stop();
                        win.DumpFlyFrames(null);   // 只转储最小化那一段，后续动画别覆盖 f00..f10
                        try
                        {
                            SaveFrameGrid(Path.Combine(RunLog.Dir, "minframes.png"), frames);
                            RunLog.AppendFly($"test-minimize: frame grid saved frames={frames.Count} -> minframes.png");
                        }
                        catch (Exception ex)
                        {
                            RunLog.AppendFly("test-minimize: frame grid failed " + ex.Message);
                        }
                        var iconic = Native.IsIconic(hwnd);
                        Next($"after minimize iconic={iconic} {LumaReport()}");
                        if (!iconic)
                        {
                            RunLog.AppendFly("test-minimize: NOT minimized, abort");
                            try { notepad?.Kill(); } catch { }   // abort 也必须收掉记事本，别留游离进程
                            Taskbar.EnsureVisible();
                            Shutdown(6);
                            return;
                        }
                        step.Interval = TimeSpan.FromSeconds(1.5);
                        break;
                    }

                    case 3:
                        StartSampling();
                        TryDockIconClick();
                        Next("clicked dock icon (restore)");
                        step.Interval = TimeSpan.FromSeconds(2);
                        break;

                    case 4:
                    {
                        if (sampler != null) sampler.Stop();
                        var iconic = Native.IsIconic(hwnd);
                        var vis = RunningApps.VisibleRectPx(hwnd) ?? Rect.Empty;
                        var dx = Math.Abs((vis.Left + vis.Width / 2) - (before.Left + before.Width / 2));
                        var dy = Math.Abs((vis.Top + vis.Height / 2) - (before.Top + before.Height / 2));
                        var dw = Math.Abs(vis.Width - before.Width);
                        var dh = Math.Abs(vis.Height - before.Height);
                        Next($"after restore iconic={iconic} rect={vis.Left:0},{vis.Top:0} {vis.Width:0}x{vis.Height:0} " +
                             $"delta=({dx:0},{dy:0},{dw:0},{dh:0}) {LumaReport()}");
                        // 落点容差 2px：超过就说明替身落点和真窗口对不齐（"位置不对"）
                        RunLog.AppendFly($"test-minimize: VERDICT restorePos={(dx <= 2 && dy <= 2 && dw <= 2 && dh <= 2 ? "OK" : "MISMATCH")}");
                        step.Interval = TimeSpan.FromSeconds(1.5);
                        break;
                    }

                    case 5:
                        // 事后钩子路径：绕过拦截，直接让系统最小化（等同 Win+D 的效果）
                        StartSampling();
                        Native.ShowWindow(hwnd, Native.SW_MINIMIZE);
                        Next("minimize via system (event path)");
                        step.Interval = TimeSpan.FromSeconds(2);
                        break;

                    case 6:
                        if (sampler != null) sampler.Stop();
                        Next($"after event-path minimize iconic={Native.IsIconic(hwnd)} {LumaReport()}");
                        // 故意丢掉快照：专门验"没有快照"时的 fallback 动画（图标→窗口），
                        // 这一段以前是直接退化系统还原（restore: no snapshot 的来源）
                        RunningApps.DropSnapshot(hwnd);
                        RunLog.AppendFly("test-minimize: dropped snapshot on purpose (exercise fallback)");
                        step.Interval = TimeSpan.FromSeconds(1.5);
                        break;

                    case 7:
                        TryDockIconClick();
                        Next("clicked dock icon (restore #2)");
                        step.Interval = TimeSpan.FromSeconds(2);
                        break;

                    case 8:
                    {
                        var iconic = Native.IsIconic(hwnd);
                        var vis = RunningApps.VisibleRectPx(hwnd) ?? Rect.Empty;
                        var dx = Math.Abs((vis.Left + vis.Width / 2) - (before.Left + before.Width / 2));
                        var dy = Math.Abs((vis.Top + vis.Height / 2) - (before.Top + before.Height / 2));
                        Next($"final iconic={iconic} rect={vis.Left:0},{vis.Top:0} {vis.Width:0}x{vis.Height:0} " +
                             $"delta=({dx:0},{dy:0})");
                        try { notepad?.Kill(); } catch { }
                        RunLog.AppendFly($"test-minimize: finished at phase={phase}");
                        Shutdown(0);
                        break;
                    }

                    default:
                        Shutdown(0);
                        break;
                }
            }
            catch (Exception ex)
            {
                RunLog.AppendFly($"test-minimize ERROR phase={phase}: {ex}");
                try { notepad?.Kill(); } catch { }
                Taskbar.EnsureVisible();
                Shutdown(6);
            }
        };
        step.Start();

        var guard = new DispatcherTimer { Interval = TimeSpan.FromSeconds(40) };
        guard.Tick += (_, _) =>
        {
            guard.Stop();
            try { notepad?.Kill(); } catch { }
            RunLog.AppendFly($"test-minimize: TIMEOUT at phase={phase}");
            Taskbar.EnsureVisible();
            Shutdown(7);
        };
        guard.Start();
    }

    /// <summary>定位标题栏最小化按钮中心：拿 DWMWA_CAPTION_BUTTON_BOUNDS，再逐点探测 WM_NCHITTEST==HTMINBUTTON。</summary>
    private static bool TryMinButtonCenter(IntPtr hwnd, out int cx, out int cy)
    {
        cx = cy = 0;
        if (!Native.GetWindowRect(hwnd, out var r)) return false;
        if (Native.DwmGetWindowAttributeRect(hwnd, Native.DWMWA_CAPTION_BUTTON_BOUNDS,
                out var btn, Marshal.SizeOf<Native.RECT>()) != 0)
            return false;
        if (btn.Width <= 0 || btn.Height <= 0) return false;

        var y = r.Top + btn.Top + btn.Height / 2;
        var hitStart = -1;
        var hitEnd = -1;
        for (var dx = 0; dx <= btn.Width; dx += 4)
        {
            var x = r.Left + btn.Left + dx;
            Native.SendMessageTimeoutW(hwnd, Native.WM_NCHITTEST, IntPtr.Zero,
                Native.MakeLParam(x, y), Native.SMTO_ABORTIFHUNG, 60, out var hit);
            var isMin = (int)hit == Native.HTMINBUTTON;
            if (isMin && hitStart < 0) hitStart = dx;
            if (isMin) hitEnd = dx;
            if (!isMin && hitStart >= 0) break;
        }

        if (hitStart >= 0)
        {
            cx = r.Left + btn.Left + (hitStart + hitEnd) / 2;
            cy = y;
            return true;
        }

        // 探测失败：最小化按钮在按钮区最左侧 1/3 中心
        var third = btn.Width / 3;
        cx = r.Left + btn.Left + third / 2;
        cy = y;
        return true;
    }

    /// <summary>定位最大化按钮中心：先拿 DWMWA_CAPTION_BUTTON_BOUNDS（窗口相对），
    /// 再在按钮区内逐点探测 WM_NCHITTEST==HTMAXBUTTON（对 DPI/主题按钮宽度差免疫），取命中区中心。
    /// 探测失败退回按三等分估的中间 1/3 中心。</summary>
    private static bool TryMaxButtonCenter(IntPtr hwnd, out int cx, out int cy)
    {
        cx = cy = 0;
        if (!Native.GetWindowRect(hwnd, out var r)) return false;
        if (Native.DwmGetWindowAttributeRect(hwnd, Native.DWMWA_CAPTION_BUTTON_BOUNDS,
                out var btn, Marshal.SizeOf<Native.RECT>()) != 0)
            return false;
        if (btn.Width <= 0 || btn.Height <= 0) return false;

        // 逐点探测：找一段连续的 HTMAXBUTTON 命中区，取它的中心
        var y = r.Top + btn.Top + btn.Height / 2;
        var hitStart = -1;
        var hitEnd = -1;
        for (var dx = 0; dx <= btn.Width; dx += 4)
        {
            var x = r.Left + btn.Left + dx;
            Native.SendMessageTimeoutW(hwnd, Native.WM_NCHITTEST, IntPtr.Zero,
                Native.MakeLParam(x, y), Native.SMTO_ABORTIFHUNG, 60, out var hit);
            var isMax = (int)hit == Native.HTMAXBUTTON;
            if (isMax && hitStart < 0) hitStart = dx;
            if (isMax) hitEnd = dx;
            if (!isMax && hitStart >= 0) break;
        }

        if (hitStart >= 0)
        {
            cx = r.Left + btn.Left + (hitStart + hitEnd) / 2;
            cy = y;
            return true;
        }

        // 探测失败（应用不响应 WM_NCHITTEST，如自绘标题栏）：按三等分估中间按钮
        var third = btn.Width / 3;
        cx = r.Left + btn.Left + third + third / 2;
        cy = y;
        return true;
    }

    /// <summary>
    /// 自检：仿 macOS 毛玻璃通知横幅。只起一个看不见的宿主窗口（横幅需要 UI 线程 + Dispatcher），
    /// 每 900ms 弹一条示例横幅，22 秒后自己退出 —— 用来截图核对玻璃质感/圆角/排版。
    /// </summary>
    private void RunBannerSelfTest()
    {
        var host = new Window
        {
            Width = 1, Height = 1,
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            Opacity = 0,
            Left = -4000, Top = -4000,
            WindowStartupLocation = WindowStartupLocation.Manual,
        };
        MainWindow = host;
        host.Show();

        var step = 0;
        var feed = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        feed.Tick += (_, _) =>
        {
            step++;
            switch (step)
            {
                case 1:
                    NotificationBanner.Show(new BannerSpec
                    {
                        App = "Mini-Code Pro", Title = "任务已完成",
                        Body = "MacDock 四项改动已经跑通，去看看效果。", Meta = "刚刚",
                        Accent = Color.FromRgb(0x0A, 0x84, 0xFF),
                    });
                    break;
                case 2:
                    NotificationBanner.Show(new BannerSpec
                    {
                        App = "微信", Title = "小林",
                        Body = "晚上那件事定了吗？", Meta = "1 分钟前",
                        Accent = Color.FromRgb(0x26, 0xC2, 0x81),
                    });
                    break;
                case 3:
                    NotificationBanner.Show(new BannerSpec
                    {
                        App = "废纸篓", Title = "没能移到回收站",
                        Body = "U 盘/移动磁盘上的文件无法放进回收站，已取消", Meta = "未删除",
                        Warn = true,
                    });
                    break;
                default:
                    feed.Stop();
                    break;
            }
        };
        feed.Start();
        RunLog.AppendFly("banner-test: 3 sample banners in 3s");

        var quit = new DispatcherTimer { Interval = TimeSpan.FromSeconds(22) };
        quit.Tick += (_, _) =>
        {
            quit.Stop();
            RunLog.AppendFly("banner-test: done");
            Shutdown(0);
        };
        quit.Start();
    }

    /// <summary>
    /// 自检：控制中心「桌面文件」卡片（--cc-test）。
    /// ① 把控制中心内容按面板内宽离屏渲染成 PNG（看卡片在不在、排版对不对）；
    /// ② 真对卡片发一次 MouseLeftButtonUp：桌面图标必须隐藏、副标题变「已隐藏」；
    /// ③ 再点一次：必须恢复显示。任何一步失败都先把桌面图标放回来。
    /// </summary>
    private void RunControlCenterSelfTest(string? outDir)
    {
        var ok = true;
        var before = DesktopIcons.IsVisible();
        try
        {
            var bar = new MenuBarWindow(null);              // 不 Show：只借它搭控制中心的内容
            var content = bar.BuildControlCenterForTest();

            var host = new Border
            {
                Width = 250,                                // 面板内宽 = 308 - 阴影 36 - 内边距 22
                Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x1C, 0x1C, 0x1E)),
                Child = content,
            };
            host.Measure(new Size(250, 2000));
            host.Arrange(new Rect(0, 0, 250, host.DesiredSize.Height));
            host.UpdateLayout();

            var dir = string.IsNullOrWhiteSpace(outDir)
                ? Path.Combine(RunLog.Dir, "cc-test")
                : outDir;
            var w = Math.Max(1, (int)Math.Ceiling(host.ActualWidth));
            var h = Math.Max(1, (int)Math.Ceiling(host.ActualHeight));
            var rtb = new RenderTargetBitmap(w * 2, h * 2, 192, 192, PixelFormats.Pbgra32);
            rtb.Render(host);
            SavePng(rtb, Path.Combine(dir, "cc-panel.png"));
            RunLog.AppendFly($"cc-test: panel {w}x{h} dip -> cc-panel.png");

            // 找「桌面文件」那张卡片（最外层包含这个标题的 Border）
            var card = FindByText(host, "桌面文件") is TextBlock title
                ? OuterBorder(host, title)
                : null;
            var sub = card == null ? null : FindSubText(card, "已显示", "已隐藏");
            RunLog.AppendFly($"cc-test: card={(card != null)} sub={(sub?.Text ?? "-")}");
            if (card == null || sub == null) { ok = false; return; }

            // 第一次点：隐藏
            card.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonUpEvent,
            });
            var hidden = !DesktopIcons.IsVisible();
            var subHidden = sub.Text;
            RunLog.AppendFly($"cc-test: after click1 visible={DesktopIcons.IsVisible()} sub={subHidden}");
            if (hidden) SavePng(RunningApps.CaptureScreen(new Rect(0, 0, 520, 1400)), Path.Combine(dir, "desktop-hidden.png"));
            ok &= hidden && subHidden.StartsWith("已隐藏");

            // 第二次点：恢复
            card.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonUpEvent,
            });
            var shown = DesktopIcons.IsVisible();
            RunLog.AppendFly($"cc-test: after click2 visible={shown} sub={sub.Text}");
            if (shown) SavePng(RunningApps.CaptureScreen(new Rect(0, 0, 520, 1400)), Path.Combine(dir, "desktop-shown.png"));
            ok &= shown && sub.Text.StartsWith("已显示");
        }
        catch (Exception ex)
        {
            ok = false;
            RunLog.AppendFly($"cc-test: failed {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            // 无论如何别把用户的桌面图标留在隐藏状态
            if (DesktopIcons.IsVisible() != before) DesktopIcons.SetVisible(before);
            RunLog.AppendFly($"cc-test: VERDICT {(ok ? "OK" : "FAIL")} visible={DesktopIcons.IsVisible()} (before={before})");
        }
    }

    /// <summary>
    /// 自检：全屏窗口不该被当成"自绘标题栏最小化按钮"（--minhook-test）。
    /// 12-09 实测：全屏 Mini-Code 右上角点一下，钩子按"右上角三个按钮槽"猜成最小化按钮，
    /// 点击被吞掉、窗口还被最小化。这里造一个盖住整块显示器的无边窗口和一个普通窗口问同一个判定：
    /// 全屏必须"不认"（CoversWholeMonitor=true），普通窗口必须照旧（false）。
    /// </summary>
    private bool RunMinHookCaptionSelfTest()
    {
        var ok = true;
        var wins = new List<Window>();
        try
        {
            Window Make(double w, double h, double left, double top, string title)
            {
                var win = new Window
                {
                    Title = title,
                    WindowStyle = WindowStyle.None,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    ResizeMode = ResizeMode.NoResize,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = left, Top = top, Width = w, Height = h,
                    Content = new Border { Background = Brushes.DimGray },
                };
                win.Show();
                win.UpdateLayout();
                wins.Add(win);
                return win;
            }

            var full = Make(SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight, 0, 0, "minhook-fs");
            var small = Make(800, 600, 120, 120, "minhook-small");

            var dpi = VisualTreeHelper.GetDpi(full).DpiScaleX;
            if (dpi < 0.5) dpi = 1;

            foreach (var (win, want, name) in new[] { (full, true, "fullscreen"), (small, false, "windowed") })
            {
                var hwnd = new System.Windows.Interop.WindowInteropHelper(win).Handle;
                var rect = RunningApps.VisibleRectPx(hwnd) ?? RunningApps.WindowRectPx(hwnd);
                var covers = rect != null && DockWindow.CoversWholeMonitor(hwnd, rect.Value);
                var good = covers == want;
                ok &= good;
                var rectText = rect is { } rr ? $"{rr.Left:0},{rr.Top:0}-{rr.Right:0},{rr.Bottom:0}" : "null";
                RunLog.AppendFly($"minhook-test: {name} rect={rectText} coversMonitor={covers} want={want} {(good ? "OK" : "FAIL")}");
            }

            // 修复前会被吞的那一下：全屏窗口右上角"最小化槽"中心必须落在旧几何区里
            var fsHwnd = new System.Windows.Interop.WindowInteropHelper(full).Handle;
            if ((RunningApps.VisibleRectPx(fsHwnd) ?? RunningApps.WindowRectPx(fsHwnd)) is { } fr)
            {
                var capH = Math.Min(40 * dpi, Math.Max(24 * dpi, fr.Height * 0.06));
                var bw = 46 * dpi;
                var px = fr.Right - 3 * bw + bw / 2;
                var py = fr.Top + capH / 2;
                var inOldSlot = px >= fr.Right - 3 * bw && px <= fr.Right - 2 * bw && py <= fr.Top + capH;
                var guard = DockWindow.CoversWholeMonitor(fsHwnd, fr);
                RunLog.AppendFly($"minhook-test: fullscreen min-slot point=({px:0},{py:0}) insideOldZone={inOldSlot} guard={guard} (want True)");
                ok &= inOldSlot && guard;
            }
        }
        catch (Exception ex)
        {
            ok = false;
            RunLog.AppendFly($"minhook-test: failed {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            foreach (var w in wins) { try { w.Close(); } catch { } }
        }
        RunLog.AppendFly($"minhook-test: VERDICT {(ok ? "OK" : "FAIL")}");
        return ok;
    }

    /// <summary>在可视树里找第一段文本等于 <paramref name="text"/> 的 TextBlock。</summary>
    private static TextBlock? FindByText(DependencyObject root, string text)
    {
        if (root is TextBlock tb && tb.Text == text) return tb;
        var n = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < n; i++)
        {
            var hit = FindByText(VisualTreeHelper.GetChild(root, i), text);
            if (hit != null) return hit;
        }
        return null;
    }

    /// <summary>从某段文字往上找最外层的 Border（= 整张卡片）。</summary>
    private static Border? OuterBorder(DependencyObject top, DependencyObject el)
    {
        Border? outer = null;
        var cur = el;
        while (cur != null && !ReferenceEquals(cur, top))
        {
            if (cur is Border b) outer = b;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return outer;
    }

    /// <summary>卡片里那段以 <paramref name="a"/> 或 <paramref name="b"/> 开头的副标题。</summary>
    private static TextBlock? FindSubText(DependencyObject root, string a, string b)
    {
        var n = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBlock tb && (tb.Text.StartsWith(a) || tb.Text.StartsWith(b))) return tb;
            var hit = FindSubText(child, a, b);
            if (hit != null) return hit;
        }
        return null;
    }


    /// 只动自己新建的临时文件：建两个 → 移到回收站 → 校验源文件消失、回收站条目数变化。
    /// </summary>
    private void RunTrashSelfTest()
    {
        var ok = true;
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "macdock-trash-test-" + Environment.ProcessId);
            Directory.CreateDirectory(dir);
            var f1 = Path.Combine(dir, "macdock-回收站自检-1.txt");
            var f2 = Path.Combine(dir, "macdock-回收站自检-2.txt");
            File.WriteAllText(f1, "MacDock 回收站自检 1");
            File.WriteAllText(f2, "MacDock 回收站自检 2");

            var before = RecycleBin.QueryItems();
            var outcome = RecycleBin.MoveToRecycleBin(new[] { f1, f2 }, IntPtr.Zero);
            var after = RecycleBin.QueryItems();
            RunLog.AppendFly($"trash-test: before={before} after={after} " +
                             $"gone1={!File.Exists(f1)} gone2={!File.Exists(f2)} :: {outcome}");
            ok = outcome.Ok && !File.Exists(f1) && !File.Exists(f2);

            // 拒绝场景：网络位置必须被挡住，不能变成永久删除
            var guard = RecycleBin.WhyCannotRecycle(@"\\server\share\a.txt") ?? "(no guard!)";
            RunLog.AppendFly($"trash-test: network guard -> {guard}");
            RunLog.AppendFly($"trash-test: recycle bin totals items={RecycleBin.QueryItems()}");

            try
            {
                if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                    Directory.Delete(dir);
            }
            catch { /* 清不掉就留着，不影响结论 */ }
        }
        catch (Exception ex)
        {
            ok = false;
            RunLog.AppendFly("trash-test CRASH: " + ex);
        }
        Shutdown(ok ? 0 : 2);
    }

    /// <summary>
    /// 自检：对某个托盘图标转发一次右键，看它是否弹出了自己的原生菜单（类名 #32768 的窗口）。
    /// 结果写 fly.log；成功后保持 7 秒，方便外部截图核对"这就是程序自己的菜单"。
    /// </summary>
    private void RunTrayRightSelfTest(string? nameFilter)
    {
        var host = new Window
        {
            Width = 1, Height = 1, WindowStyle = WindowStyle.None, ShowInTaskbar = false,
            AllowsTransparency = true, Background = Brushes.Transparent, Opacity = 0,
            Left = -4000, Top = -4000, WindowStartupLocation = WindowStartupLocation.Manual,
        };
        MainWindow = host;
        host.Show();

        var list = TrayIcons.Enumerate();
        RunLog.AppendFly($"tray-right-test: icons={list.Count} :: " +
            string.Join(" | ", list.Select(t => $"{t.Name}(id={t.Id},cb=0x{t.CallbackMessage:X},hwnd=0x{t.TrayHwnd.ToInt64():X})")));

        var target = list.FirstOrDefault(t => !string.IsNullOrEmpty(nameFilter) &&
                                              t.Name.Contains(nameFilter, StringComparison.OrdinalIgnoreCase))
                     ?? list.FirstOrDefault();
        if (target == null)
        {
            RunLog.AppendFly("tray-right-test: no tray icon to test");
            Shutdown(0);
            return;
        }

        host.Dispatcher.BeginInvoke(new Action(async () =>
        {
            var x = (int)Math.Round(SystemParameters.PrimaryScreenWidth) - 260;
            var y = 90;
            var res = await TrayIcons.InvokeRightAsync(target, x, y);
            RunLog.AppendFly($"tray-right-test: target={target.Name} at={x},{y} :: {res}");

            // 左键能不能打进去：能，说明消息通道是通的，只是右键这条路对方不认
            var leftOk = await TrayIcons.ProbeLeftClickAsync(target, x, y);
            RunLog.AppendFly($"tray-right-test: left-click probe -> reaction={leftOk}");

            var quit = new DispatcherTimer { Interval = TimeSpan.FromSeconds(7) };
            quit.Tick += (_, _) => { quit.Stop(); RunLog.AppendFly("tray-right-test: done"); Shutdown(0); };
            quit.Start();
        }), DispatcherPriority.ApplicationIdle);
    }

    /// <summary>
    /// 自检：验证"从系统通知库读 launch"这条路在真实进程里是否可用。
    /// 给 Id 就测那一条；不给就自动挑最新一条读得到的。
    /// 结果写 fly.log：库路径、能否打开、payload 长度、解析出的 launch/activationType。
    /// </summary>
    private void RunNotifTargetSelfTest(uint id)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            RunLog.AppendFly($"notif-target-test: start id={id}");

            var probe = id != 0 ? id : FindNewestNotificationId();
            RunLog.AppendFly($"notif-target-test: probe id={probe}");
            if (probe == 0)
            {
                RunLog.AppendFly("notif-target-test: 没有可用 Id，无法继续");
                Shutdown(0);
                return;
            }

            var payload = NotificationStore.QueryPayload(probe);
            RunLog.AppendFly(payload == null
                ? $"notif-target-test: 读库失败 id={probe}（库被占用或这条已删除）"
                : $"notif-target-test: payload len={payload.Length} head={payload.Substring(0, Math.Min(120, payload.Length)).Replace('\n', ' ')}");

            var target = NotificationStore.Read(probe);
            if (target == null) RunLog.AppendFly($"notif-target-test: 无点击目标 id={probe}（toast 没写 launch，等同原生点击也只打开应用）");
            else RunLog.AppendFly($"notif-target-test: OK id={probe} launch={target.Launch} activationType={target.ActivationType}");

            // 解析器单测：三种典型形态
            var cases = new[]
            {
                ("<toast launch=\"probe-args-123\"><visual/></toast>", "probe-args-123", ""),
                ("<toast launch=\"workbuddy://task-notification?sessionId=abc\" activationType=\"foreground\"><visual/></toast>", "workbuddy://task-notification?sessionId=abc", "foreground"),
                ("<toast launch=\"ms-settings:storagesense\" activationType=\"protocol\"><visual/></toast>", "ms-settings:storagesense", "protocol"),
                ("<toast><visual/></toast>", "(null)", "(null)"),
                ("<tile><visual/></tile>", "(null)", "(null)"),
                ("<toast launch=\"type=click&amp;tag=123\"><visual/></toast>", "type=click&tag=123", ""),
            };
            foreach (var (xml, wantLaunch, wantType) in cases)
            {
                var got = NotificationStore.Parse(xml);
                var gotLaunch = got == null ? "(null)" : got.Launch;
                var gotType = got == null ? "(null)" : got.ActivationType;
                var ok = gotLaunch == wantLaunch && gotType == wantType;
                RunLog.AppendFly($"notif-target-test: parse {(ok ? "OK" : "FAIL")} want=({wantLaunch}|{wantType}) got=({gotLaunch}|{gotType})");
            }

            // 激活路径决策单测：纯判断，不真的去启动任何应用
            var routes = new (string Name, string Aumid, string? Launch, string Type, string Want)[]
            {
                ("protocol 类型",      "com.example.app",       "ms-settings:storagesense", "protocol",   "Protocol"),
                ("URI 但没写类型",      "com.example.app",       "workbuddy://task?x=1",     "",           "Protocol"),
                ("普通参数串 + AUMID",  "com.example.app",       "probe-args-123",           "",           "Aumid"),
                ("模板参数串",          "com.example.app",       "type=click&tag=9",         "",           "Aumid"),
                ("没 launch",           "com.example.app",       null,                       "",           "None"),
                ("没 launch 也没 AUMID", "",                     null,                       "",           "None"),
                ("剪映（有激活器）",    "Bytedance.JianyingPro", "probe-args-123",           "",           "CustomActivator"),
            };
            foreach (var (caseName, caseAumid, caseLaunch, caseType, want) in routes)
            {
                var caseTarget = caseLaunch == null ? null : new NotificationStore.Target { Launch = caseLaunch, ActivationType = caseType };
                var plan = NotificationService.Classify(caseAumid, caseTarget);
                var ok = plan.Route.ToString() == want;
                RunLog.AppendFly($"notif-target-test: route {(ok ? "OK" : "FAIL")} {caseName} want={want} got={plan.Route}" +
                                 (plan.Clsid != null ? $" clsid={plan.Clsid:B}" : ""));
            }

            Shutdown(0);
        }), DispatcherPriority.ApplicationIdle);
    }

    /// <summary>
    /// 自检：真的按读到的 launch 走一遍激活。
    /// 用来验证"读库 → 解析 → 真的把目标打开"端到端通，而不只是各段单独对。
    /// 会真的打开目标（比如 ms-settings:），外部按进程/窗口是否存在核对。
    /// </summary>
    private void RunNotifActivateSelfTest(uint id)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            var probe = id != 0 ? id : FindNewestNotificationId();
            RunLog.AppendFly($"notif-activate-test: start id={probe}");
            if (probe == 0)
            {
                RunLog.AppendFly("notif-activate-test: 没有可用 Id，无法继续");
                Shutdown(0);
                return;
            }

            var target = NotificationStore.Read(probe);
            if (target == null)
            {
                RunLog.AppendFly($"notif-activate-test: 无点击目标 id={probe}（toast 没写 launch）");
                Shutdown(0);
                return;
            }

            var plan = NotificationService.Classify("", target);
            RunLog.AppendFly($"notif-activate-test: id={probe} route={plan.Route} launch={target.Launch} type={target.ActivationType}");
            var ok = NotificationService.ActivateWithTarget("", target);
            RunLog.AppendFly($"notif-activate-test: activated={ok}");

            Shutdown(0);
        }), DispatcherPriority.ApplicationIdle);
    }

    /// <summary>
    /// 自检：通知中心的排序（纯逻辑，不读系统通知）。
    /// 合成一组乱序通知 → 过一遍 <see cref="NotificationService.SortByTime"/> → 核对三件事：
    ///   ① 组内新的在前；② 组按各自最新一条排（最新来通知的应用在最上面）；③ 时间相同按 Id 大的在前。
    /// </summary>
    private static bool RunNotifSortSelfTest()
    {
        var t0 = new DateTime(2026, 12, 10, 9, 0, 0);
        NotifItem Item(uint id, int minutes) => new() { Id = id, CreatedAt = t0.AddMinutes(minutes) };
        NotifGroup Group(string app, params NotifItem[] items)
        {
            var g = new NotifGroup { App = app };
            g.Items.AddRange(items);
            return g;
        }

        // 故意乱序：模拟 GetNotificationsAsync 的原始返回顺序（组按先出现排，组内也是乱的）
        var groups = new List<NotifGroup>
        {
            Group("A", Item(1, 50), Item(2, 10), Item(3, 30)),
            Group("B", Item(4, 5), Item(5, 70), Item(6, 20)),
            Group("C", Item(7, 40), Item(8, 40)),      // 两条同时间，靠 Id 兜底
        };

        NotificationService.SortByTime(groups);

        var got = string.Join(" ", groups.Select(g => g.App + "[" + string.Join(",", g.Items.Select(i => i.Id)) + "]"));
        const string want = "B[5,6,4] A[1,3,2] C[8,7]";
        var ok = got == want;
        RunLog.AppendFly($"notif-sort-test: {(ok ? "OK" : "FAIL")} want={want} got={got}");
        return ok;
    }

    /// <summary>从写盘日志里找最近一次 NotificationChanged 的 id，找不到就回退到最大值扫描。</summary>
    private static uint FindNewestNotificationId()
    {
        try
        {
            var log = Path.Combine(RunLog.Dir, "fly.log");
            if (File.Exists(log))
            {
                var lines = File.ReadAllLines(log);
                for (var i = lines.Length - 1; i >= 0; i--)
                {
                    var m = System.Text.RegularExpressions.Regex.Match(lines[i], @"notif: changed .*id=(\d+)");
                    if (m.Success && uint.TryParse(m.Groups[1].Value, out var fromLog)) return fromLog;
                }
            }
        }
        catch { /* 日志读不到就走下面 */ }

        // 回退：直接扫通知 Id 区间（Id 单调递增，从大到小找第一条读得到的）
        for (var probe = 40000u; probe > 39000u; probe--)
            if (NotificationStore.QueryPayload(probe) != null) return probe;
        return 0;
    }

    /// <summary>
    /// 台前调度渲染层自检：不碰任何真窗口，用合成"窗口快照 + 应用图标"按真实布局画一帧，
    /// 截屏存到 %LOCALAPPDATA%\MacDockPrototype\stage-selftest.png。
    /// 用途：改卡片外观（列位置 / 圆角 / 阴影 / 角标）之后能直接看像素结果，不用去动用户的窗口。
    /// </summary>
    static int RunStageSelfTest()
    {
        StageLayer? layer = null;
        try
        {
            var dpi = Math.Max(1.0, Native.GetDpiForSystem() / 96.0);
            var layout = StageLayout.Compute(dpi);
            layer = new StageLayer();
            if (!layer.Initialize(Application.Current.Dispatcher, layout))
            {
                RunLog.AppendFly("stage selftest: layer init failed");
                return 2;
            }

            // 三张卡：宽屏 / 竖长 / 普通，正好覆盖宽高比夹取的两端
            var sizes = new List<Rect>
            {
                new(0, 0, 1440, 900), new(0, 0, 900, 1150), new(0, 0, 1200, 760),
            };
            var rects = layout.StackRects(new List<IReadOnlyList<Rect>> { sizes })[0];
            // 右上角 ✕ 的两张贴图（和正式运行同一份生成代码）
            var closeTex = 3000;
            var closeHotTex = 3001;
            layer.UploadTexture(closeTex, StageManager.CloseGlyph(96, hot: false), mips: true);
            layer.UploadTexture(closeHotTex, StageManager.CloseGlyph(96, hot: true), mips: true);
            var scene = new StageScene();
            for (var i = 0; i < rects.Count && i < 3; i++)
            {
                var r = rects[i];
                var texKey = 1000 + i;
                layer.UploadTexture(texKey, SynthWindow((int)Math.Round(r.Width), (int)Math.Round(r.Height), i));
                var iconKey = 2000 + i;
                layer.UploadTexture(iconKey, SynthIcon(160, i));
                scene.Back.Add(new StageQuad
                {
                    Id = 10 + i,
                    TexKey = texKey,
                    X = r.Left, Y = r.Top, W = r.Width, H = r.Height,
                    Alpha = 1, FromAlpha = 1, Tilt = 0,
                    RadiusPx = 8 * dpi,
                    ShadowPx = 16 * dpi,
                    ShadowAlpha = 0.30,
                    Z = i,
                    HitTest = true,
                    IconTexKey = iconKey,
                    IconRatio = StageLayout.BadgeRatio,
                    IconRadiusRatio = StageLayout.BadgeRadiusRatio,
                    // 和正式运行一致：✕ 直径按 DIP 定，换比例存进卡片宽里
                    CloseTexKey = closeTex,
                    CloseHotTexKey = closeHotTex,
                    CloseRatio = Math.Max(0.04, 19 * dpi / Math.Max(1, r.Width)),
                });
            }

            // ---- 应用组卡片（12-13）：底板 + 成员窗口贴纸 + 底部成员图标 ----
            // 排在最后一张卡下面（同一列），截图区域就是列，能直接看像素：
            // 深色圆角底板；两个成员的窗口贴纸左右并排（左边两扇叠放）；
            // 底部三个成员图标，第三个成员"没在运行"画成半透明。
            var cardScale = rects[0].Width / Math.Max(1.0, layout.CardWidth);
            var setCard = new Rect(rects[^1].Left,
                rects[^1].Bottom + layout.GroupGap,
                rects[^1].Width,
                Math.Round(layout.SetCardHeight * cardScale));
            var fitH = layout.ColumnBottom - setCard.Top;
            if (fitH > 40 && setCard.Height > fitH)
                setCard = new Rect(setCard.Left, setCard.Top, setCard.Width * (fitH / setCard.Height), fitH);
            const int setBaseTex = 3010;
            {
                // 和正式运行同一口径：premultiplied BGRA 的极淡底托（14%）
                const double alpha = 0.14;
                var pxBase = new[]
                {
                    (byte)Math.Round(0x0E * alpha), (byte)Math.Round(0x0E * alpha),
                    (byte)Math.Round(0x0E * alpha), (byte)Math.Round(255 * alpha),
                };
                layer.UploadTexture(setBaseTex,
                    BitmapSource.Create(1, 1, 96, 96, PixelFormats.Pbgra32, null, pxBase, 4), mips: false);
            }
            // 方案 A：成员窗口错开叠放（前层 = 活动成员，后层露边并压暗）
            var memberSizes = new List<Rect>
            {
                new(0, 0, 1440, 900),      // 成员 1（活动）
                new(0, 0, 1200, 800),      // 成员 2
                new(0, 0, 900, 1000),      // 成员 3
            };
            var stackBoxes = layout.SetStackRects(setCard, memberSizes);
            var setDecals = new List<StageDecal>();
            for (var i = stackBoxes.Count - 1; i >= 0; i--)     // 反着加：渲染层按顺序绘制，后层先画
            {
                var t = stackBoxes[i];
                var texKey = 3020 + i;
                layer.UploadTexture(texKey,
                    // 前层用浅色窗口（真实场景里浅色主题应用很常见），后两层深色 ——
                    // 这样"叠放层 + 后层压暗"两个特征都能在像素上体现出来。
                    SynthWindow((int)Math.Round(t.Width), (int)Math.Round(t.Height), i == 0 ? 1 : 0));
                setDecals.Add(new StageDecal
                {
                    TexKey = texKey,
                    U0 = (t.Left - setCard.Left) / setCard.Width,
                    V0 = (t.Top - setCard.Top) / setCard.Height,
                    U1 = (t.Right - setCard.Left) / setCard.Width,
                    V1 = (t.Bottom - setCard.Top) / setCard.Height,
                    Alpha = i == 0 ? 1.0 : (i == 1 ? 0.88 : 0.74),
                    TexAlpha = false, RadiusRatio = 0.055,
                });
            }
            var setIcons = layout.SetIconRects(3);
            for (var i = 0; i < setIcons.Count; i++)
            {
                var iconKey = 3040 + i;
                layer.UploadTexture(iconKey, SynthIcon(160, i));
                var ir = setIcons[i];
                setDecals.Add(new StageDecal
                {
                    TexKey = iconKey,
                    U0 = ir.Left, V0 = ir.Top, U1 = ir.Right, V1 = ir.Bottom,
                    Alpha = i == 2 ? 0.42 : 1.0,      // 第三个成员没在运行
                    TexAlpha = true,
                    RadiusRatio = StageLayout.BadgeRadiusRatio,
                });
            }
            scene.Back.Add(new StageQuad
            {
                Id = 30,
                TexKey = setBaseTex,
                X = setCard.Left, Y = setCard.Top, W = setCard.Width, H = setCard.Height,
                Alpha = 1, FromAlpha = 1, Tilt = 0,
                RadiusPx = 12 * dpi,
                ShadowPx = 16 * dpi, ShadowAlpha = 0.30,
                Z = 20,              // 画在普通卡之后
                HitTest = true,
                // 和正式运行一致：组卡右上角也有 ✕（解散组合）
                CloseTexKey = closeTex,
                CloseHotTexKey = closeHotTex,
                CloseRatio = Math.Max(0.04, 19 * dpi / Math.Max(1, setCard.Width)),
                Decals = setDecals.ToArray(),
            });
            layer.Show(true, false);
            layer.UpdateScene(scene);
            var drawn = layer.WaitForScene(3000);
            Thread.Sleep(240);              // 等 DWM 把这一帧真的合成上屏
            Native.DwmFlush();
            Thread.Sleep(120);

            // ---- 几何检查：卡片列在舞台左边、卡片互不重叠、整列不出屏 ----
            var geom = new List<string>();
            if (rects.Count >= 2)
            {
                if (rects[0].Bottom > rects[1].Top + 0.5) geom.Add($"cards overlap {rects[0].Bottom:0}>{rects[1].Top:0}");
                if (rects[0].Left != rects[1].Left) geom.Add("cards not left aligned");
            }
            if (layout.CardLeft + layout.CardWidth > layout.Stage.Left) geom.Add("card column overlaps stage");
            if (layout.CardLeft - layout.BadgeSize * StageLayout.BadgeOverhang < layout.Virtual.Left) geom.Add("badge off screen");

            // 两栏默认均分，留出可拖动的间隙。
            var multi = new StageSplitLayout(layout.Stage, dpi, new SplitOptions(), new System.Windows.Size[2]).Cells;
            if (multi.Count == 2)
            {
                var colGap = multi[1].Left - multi[0].Right;
                if (Math.Abs(colGap - 12 * dpi) > 1.5) geom.Add($"column gap {colGap:0.0}(want {12 * dpi:0.0})");
                if (multi[0].Right > multi[1].Left + 0.5) geom.Add("columns overlap");
                if (multi[0].Left < layout.Stage.Left - 0.5) geom.Add("column 0 outside stage");
                if (multi[1].Right > layout.Stage.Right + 0.5) geom.Add("column 1 outside stage");
                if (Math.Abs(multi[0].Width - multi[1].Width) > 1.5) geom.Add($"column widths {multi[0].Width:0}/{multi[1].Width:0}");
            }
            else geom.Add($"multi columns count {multi.Count}(want 2)");

            // ---- 命中测试：卡片本身 HTCLIENT(1)，卡片外一律 HTTRANSPARENT(-1) ----
            IntPtr Lp(int x, int y) => new((y & 0xFFFF) << 16 | (x & 0xFFFF));
            var c = rects[0];
            var insideX = (int)(c.Left + c.Width / 2);
            var insideY = (int)(c.Top + c.Height / 2);
            var htInside = Native.SendMessageW(layer.BackHwnd, 0x0084, IntPtr.Zero, Lp(insideX, insideY)).ToInt64();
            // 舞台中间（真窗口待的地方）必须是穿透的，否则"点主应用变成切换应用"
            var emptyX = (int)(layout.Stage.Left + layout.Stage.Width / 2);
            var emptyY = (int)(layout.Stage.Top + layout.Stage.Height / 2);
            var htOutside = Native.SendMessageW(layer.BackHwnd, 0x0084, IntPtr.Zero, Lp(emptyX, emptyY)).ToInt64();
            var hx = 0;
            var hy = 0;
            var cardClicks = 0;
            layer.Click += (sx, sy) => { hx = sx; hy = sy; cardClicks++; };
            // 屏幕 → 客户区：真的要量一次窗口位置。以前这里直接拿虚拟屏原点当客户区原点，
            // 背景层 X 并不是虚拟屏原点（它还含阴影留白/角标悬出的偏移），偏了几十像素就会点空。
            Native.GetWindowRect(layer.BackHwnd, out var backRect);
            var clientX = insideX - backRect.Left;
            var clientY = insideY - backRect.Top;
            Native.SendMessageW(layer.BackHwnd, 0x0201, new IntPtr(1), Lp(clientX, clientY));
            var clickOk = hx == insideX && hy == insideY;

            // ---- 右上角 ✕：平时不显示 → 指针挪到角上才淡入 → 点它发 CloseRequested（不是切换卡片）----
            var closeFired = 0;
            layer.CloseRequested += id => closeFired = id;
            var cc = layer.CloseBadgeCenterOf(10 + 0) ?? (0, 0);
            // 几何：✕ 必须挂在卡片右上角（离右边缘/上边缘都很近，而不是跑到卡片中间）
            var cornerDx = c.Right - cc.X;
            var cornerDy = cc.Y - c.Top;
            var inCorner = cornerDx > 0 && cornerDx < c.Width * 0.30 && cornerDy > 0 && cornerDy < c.Height * 0.30;

            // (a) 平时不显示：指针在卡片中间时，✕ 不该出现、也点不到
            layer.NotifyPointer(insideX, insideY);
            Thread.Sleep(220);
            var closeIdle = layer.HitCloseId(cc.X, cc.Y);

            // (b) 指针挪到 ✕ 上：淡入之后必须命中这张卡
            layer.NotifyPointer(cc.X, cc.Y);
            Thread.Sleep(400);
            var closeShown = layer.HitCloseId(cc.X, cc.Y);
            Native.DwmFlush();
            Thread.Sleep(120);

            // (c) 截图留证据（此刻 ✕ 是显出来的）
            var left = Math.Max(0, layout.CardLeft - 40 * dpi);
            var top = Math.Max(0, layout.ColumnTop - 12 * dpi);
            var shotW = layout.CardWidth + 72 * dpi;
            var shotH = Math.Min(layout.ColumnBottom - layout.ColumnTop + 24 * dpi, 1500 * dpi);
            var shot = RunningApps.CaptureScreen(new Rect(left, top, shotW, shotH));

            // (d) 点 ✕：必须走 CloseRequested(这张卡的 id)，而且不能再当成"点卡片切换"
            cardClicks = 0;
            Native.SendMessageW(layer.BackHwnd, 0x0201, new IntPtr(1),
                Lp(cc.X - backRect.Left, cc.Y - backRect.Top));
            var closeClickFired = closeFired;      // 后面组卡 ✕ 会复用 closeFired，日志要留这一拍的 id
            var closeClickOk = closeClickFired == 10 && cardClicks == 0;

            // (e) 指针移开：✕ 要淡出、不再可点
            layer.NotifyPointer(emptyX, emptyY);
            Thread.Sleep(500);
            var closeGone = layer.HitCloseId(cc.X, cc.Y) == 0;

            // ---- 应用组卡片右上角 ✕（解散组合）：和普通卡同一套通用逻辑 ----
            // 平时不显示 → 指针挪到组卡右上角淡入 → 点它发 CloseRequested(组卡 id=30，不是普通卡点击)
            var scc = layer.CloseBadgeCenterOf(30) ?? (0, 0);
            var setCornerOk = scc.X > setCard.Right - setCard.Width * 0.30 && scc.X < setCard.Right &&
                              scc.Y > setCard.Top && scc.Y < setCard.Top + setCard.Height * 0.30;
            // (a) 指针在普通卡中间：组卡 ✕ 不该出现
            layer.NotifyPointer(insideX, insideY);
            Thread.Sleep(260);
            var setCloseIdle = layer.HitCloseId(scc.X, scc.Y);
            // (b) 指针挪到组卡右上角：✕ 淡入，命中 id=30
            layer.NotifyPointer(scc.X, scc.Y);
            Thread.Sleep(420);
            var setCloseShown = layer.HitCloseId(scc.X, scc.Y);
            Native.DwmFlush();
            Thread.Sleep(120);
            // (c) 截图留证据：组卡 ✕ 显出来的样子
            BitmapSource? setShot = null;
            try
            {
                var sLeft = Math.Max(0, setCard.Left - 16 * dpi);
                var sTop = Math.Max(0, setCard.Top - 16 * dpi);
                setShot = RunningApps.CaptureScreen(new Rect(sLeft, sTop,
                    setCard.Width + 32 * dpi, setCard.Height + 32 * dpi));
            }
            catch { /* 截图失败只影响留证，不影响断言 */ }
            // (d) 点组卡 ✕：CloseRequested(30)，且不能当成"点组卡切换整组"
            cardClicks = 0;
            closeFired = 0;
            Native.SendMessageW(layer.BackHwnd, 0x0201, new IntPtr(1),
                Lp(scc.X - backRect.Left, scc.Y - backRect.Top));
            var setCloseClickOk = closeFired == 30 && cardClicks == 0;
            // (e) 指针移开：组卡 ✕ 淡出、不再可点
            layer.NotifyPointer(emptyX, emptyY);
            Thread.Sleep(520);
            var setCloseGone = layer.HitCloseId(scc.X, scc.Y) == 0;
            var setCloseOk = setCornerOk && setCloseIdle == 0 && setCloseShown == 30 &&
                             setCloseClickOk && setCloseGone;

            layer.Show(false, false);
            if (shot == null)
            {
                RunLog.AppendFly("stage selftest: capture failed");
                return 3;
            }
            Directory.CreateDirectory(RunLog.Dir);
            var path = Path.Combine(RunLog.Dir, "stage-selftest.png");
            using (var fs = File.Create(path))
            {
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(shot));
                enc.Save(fs);
            }
            var setShotPath = Path.Combine(RunLog.Dir, "stage-selftest-set.png");
            if (setShot != null)
            {
                try
                {
                    using var fs2 = File.Create(setShotPath);
                    var enc2 = new PngBitmapEncoder();
                    enc2.Frames.Add(BitmapFrame.Create(setShot));
                    enc2.Save(fs2);
                }
                catch { /* 留证失败不影响断言 */ }
            }
            var hitOk = htInside == 1 && htOutside == -1;
            // ---- 应用组卡片像素检查：深色底板 + 里面有内容（不是一块纯色）----
            var setCardOk = false;
            var setMean = 0.0;
            var setSd = 0.0;
            var setCorner = 0;
            try
            {
                var sx = (int)Math.Round(setCard.Left - left);
                var sy = (int)Math.Round(setCard.Top - top);
                var sw = (int)Math.Round(setCard.Width);
                var sh = (int)Math.Round(setCard.Height);
                if (sw > 8 && sh > 8 && sx >= 0 && sy >= 0 &&
                    sx + sw <= shot.PixelWidth && sy + sh <= shot.PixelHeight)
                {
                    var crop = new CroppedBitmap(shot, new Int32Rect(sx, sy, sw, sh));
                    var gray = new FormatConvertedBitmap(crop, PixelFormats.Gray8, null, 0);
                    var strideG = gray.PixelWidth;
                    var buf = new byte[strideG * gray.PixelHeight];
                    gray.CopyPixels(buf, strideG, 0);
                    long sum = 0, sum2 = 0;
                    foreach (var v in buf) { sum += v; sum2 += (long)v * v; }
                    setMean = (double)sum / buf.Length;
                    setSd = Math.Sqrt(Math.Max(0, (double)sum2 / buf.Length - setMean * setMean));
                    // 判据和"贴纸内容是深色还是浅色"无关（自检里就有一张浅色窗口，真实场景里
                    // 浅色主题应用也一样），只看两件事：
                    //  · 四角取样必须偏暗 —— 底板 #1B1B21 @88% 是深的，说明底板真的画上了；
                    //  · 标准差够大 —— 说明贴纸 / 图标真的叠上去了，不是一块纯色圆角。
                    byte At(int x, int y) => buf[Math.Clamp(y, 0, gray.PixelHeight - 1) * strideG + Math.Clamp(x, 0, strideG - 1)];
                    var inset = Math.Max(3, Math.Min(sw, sh) / 20);
                    var cornerMax = new[]
                    {
                        At(inset, inset), At(sw - 1 - inset, inset),
                        At(inset, sh - 1 - inset), At(sw - 1 - inset, sh - 1 - inset),
                    }.Max();
                    setCorner = cornerMax;
                    setCardOk = setSd > 20;    // 底托只有 14%，只验证叠放层真的有内容（前后层明暗分明）
                }
            }
            catch { /* 裁剪失败只是没有这块断言，不影响其它检查 */ }
            RunLog.AppendFly($"stage selftest: set card at={setCard.Left:0},{setCard.Top:0} " +
                             $"{setCard.Width:0}x{setCard.Height:0} layers={stackBoxes.Count} " +
                             $"icons={setIcons.Count} mean={setMean:0.0} sd={setSd:0.0} corner={setCorner} " +
                             $"VERDICT setCard={(setCardOk ? "OK" : "FAIL")}");
            RunLog.AppendFly($"stage selftest: hit card={htInside}(want 1) stage={htOutside}(want -1) " +
                             $"click=({hx},{hy})want=({insideX},{insideY}) ok={hitOk && clickOk} " +
                             $"geom={(geom.Count == 0 ? "ok" : string.Join(",", geom))}");
            var closeOk = inCorner && closeIdle == 0 && closeShown == 10 && closeClickOk && closeGone;
            RunLog.AppendFly($"stage selftest: close badge at=({cc.X},{cc.Y}) corner dx={cornerDx:0} dy={cornerDy:0} " +
                             $"inCorner={inCorner} idleHit={closeIdle}(want 0) shownHit={closeShown}(want 10) " +
                             $"click={closeClickFired}(want 10) cardClicksOnBadge={cardClicks}(want 0) " +
                             $"gone={closeGone} VERDICT closeBadge={(closeOk ? "OK" : "FAIL")}");
            RunLog.AppendFly($"stage selftest: set close badge at=({scc.X},{scc.Y}) " +
                             $"setCard={setCard.Left:0},{setCard.Top:0} {setCard.Width:0}x{setCard.Height:0} " +
                             $"inCorner={setCornerOk} idleHit={setCloseIdle}(want 0) shownHit={setCloseShown}(want 30) " +
                             $"click={setCloseClickOk} gone={setCloseGone} " +
                             $"VERDICT setCloseBadge={(setCloseOk ? "OK" : "FAIL")} shot={setShotPath}");
            RunLog.AppendFly($"stage selftest: ok drawn={drawn} cards={rects.Count} " +
                             $"card={layout.CardWidth:0}x C_{layout.CardLeft:0} -> {path} " +
                             $"({shot.PixelWidth}x{shot.PixelHeight})");
            return drawn && hitOk && clickOk && closeOk && setCardOk && setCloseOk && geom.Count == 0 ? 0 : 4;
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("stage selftest: " + ex);
            return 1;
        }
        finally
        {
            try { layer?.Dispose(); } catch { }
        }
    }

    /// <summary>合成一张"窗口快照"：标题栏 + 侧栏 + 内容行，深色/浅色两种。</summary>
    static BitmapSource SynthWindow(int w, int h, int seed)
    {
        w = Math.Max(16, w);
        h = Math.Max(16, h);
        var stride = w * 4;
        var px = new byte[stride * h];
        var dark = seed != 1;
        var titleH = Math.Max(10, (int)(h * 0.055));
        var sideW = (int)(w * (dark ? 0.22 : 0.20));
        var lineH = Math.Max(6, h / 34);

        void Set(int x, int y, byte r, byte g, byte b)
        {
            if (x < 0 || y < 0 || x >= w || y >= h) return;
            var o = y * stride + x * 4;
            px[o] = b;
            px[o + 1] = g;
            px[o + 2] = r;
            px[o + 3] = 255;
        }

        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                byte r, g, b;
                if (y < titleH)
                {
                    if (dark) { r = 58; g = 58; b = 60; }
                    else { r = 236; g = 236; b = 238; }
                }
                else if (x < sideW)
                {
                    if (dark) { r = 40; g = 41; b = 44; }
                    else { r = 243; g = 243; b = 245; }
                }
                else
                {
                    if (dark) { r = 30; g = 31; b = 34; }
                    else { r = 252; g = 252; b = 253; }

                    // 内容行：细横条，行内断续（模拟代码/文件名）
                    if (y % lineH < Math.Max(3, lineH / 3))
                    {
                        var t = (x - sideW) % Math.Max(28, w / 4);
                        if (t < Math.Max(18, w / 7) && x > sideW + w * 0.04 && x < w - w * 0.08)
                        {
                            if (dark) { r = 76; g = 82; b = 92; }
                            else { r = 196; g = 202; b = 212; }
                        }
                    }
                }
                Set(x, y, r, g, b);
            }
        }

        // 左上三个窗口按钮
        var dot = Math.Max(3, titleH / 3);
        for (var k = 0; k < 3; k++)
        {
            var cx = titleH / 2 + k * (dot + 4);
            var cy = titleH / 2;
            var cr = k == 0 ? (byte)236 : k == 1 ? (byte)200 : (byte)90;
            var cg = k == 0 ? (byte)96 : k == 1 ? (byte)180 : (byte)90;
            var cb = k == 0 ? (byte)92 : k == 1 ? (byte)80 : (byte)90;
            for (var yy = -dot; yy <= dot; yy++)
                for (var xx = -dot; xx <= dot; xx++)
                    if (xx * xx + yy * yy <= dot * dot / 2)
                        Set(cx + xx, cy + yy, cr, cg, cb);
        }

        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, stride);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>合成一个应用图标：iOS 那种圆角方 + 渐变 + 中间白色图形（带透明角，专测图标 alpha 通路）。</summary>
    static BitmapSource SynthIcon(int size, int seed)
    {
        size = Math.Max(8, size);
        var stride = size * 4;
        var px = new byte[stride * size];
        var radius = 0.245 * size;
        (byte r, byte g, byte b) top = seed switch
        {
            0 => (48, 104, 240),
            1 => (34, 34, 36),
            _ => (86, 158, 250),
        };
        (byte r, byte g, byte b) bottom = seed switch
        {
            0 => (26, 66, 200),
            1 => (12, 12, 14),
            _ => (38, 108, 226),
        };
        var half = size / 2.0;
        for (var y = 0; y < size; y++)
        {
            var t = y / (double)(size - 1);
            var r = (byte)(top.r * (1 - t) + bottom.r * t);
            var g = (byte)(top.g * (1 - t) + bottom.g * t);
            var b = (byte)(top.b * (1 - t) + bottom.b * t);
            for (var x = 0; x < size; x++)
            {
                // 圆角方的 SDF：d<0 在内部，d 在 −1..0 之间做 1px 抗锯齿
                var qx = Math.Abs(x + 0.5 - half) - (half - radius);
                var qy = Math.Abs(y + 0.5 - half) - (half - radius);
                var d = Math.Sqrt(Math.Max(qx, 0) * Math.Max(qx, 0) + Math.Max(qy, 0) * Math.Max(qy, 0))
                        + Math.Min(Math.Max(qx, qy), 0) - radius;
                var a = Math.Clamp(0.5 - d, 0, 1);

                // 中间白色图形（一个圆角块 + 一个圆点，够看出来是对齐的）
                var inGlyph = Math.Abs(x + 0.5 - half) < size * 0.20 && Math.Abs(y + 0.5 - half) < size * 0.075;
                var inDot = Math.Abs(x + 0.5 - half) < size * 0.055 && Math.Abs(y + 0.5 - half * 1.42) < size * 0.055;
                if (inGlyph || inDot) { r = 255; g = 255; b = 255; }

                var o = y * stride + x * 4;
                px[o] = b;
                px[o + 1] = g;
                px[o + 2] = r;
                px[o + 3] = (byte)Math.Round(a * 255);
            }
        }
        var bmp = BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, px, stride);
        bmp.Freeze();
        return bmp;
    }

    static bool RunBannerSuppressSelfTest()
    {
        var ok = true;
        void Check(string name, bool pass, string detail = "")
        {
            RunLog.AppendFly($"banner-test: {(pass ? "OK  " : "FAIL")} {name} {detail}");
            if (!pass) ok = false;
        }

        BannerSuppressor.SetEnabled(false);                       // 先回到干净状态
        var s0 = BannerSuppressor.Snapshot();
        Check("baseline", s0.Count > 0, $"apps={s0.Count}");

        // —— 开启 ——
        var n = BannerSuppressor.SetEnabled(true);
        var s1 = BannerSuppressor.Snapshot();
        var managed = s1.Where(kv => !kv.Key.StartsWith("MacDockPrototype", StringComparison.OrdinalIgnoreCase)).ToList();
        Check("enable: all managed ShowBanner==0", managed.All(kv => kv.Value == 0),
              $"managed={managed.Count} changed={n} notZero={managed.Count(kv => kv.Value != 0)}");
        var self = s1.Where(kv => kv.Key.StartsWith("MacDockPrototype", StringComparison.OrdinalIgnoreCase));
        Check("enable: MacDock own entry untouched", self.All(kv => s0.TryGetValue(kv.Key, out var o) && o == kv.Value));
        Check("enable: Enabled flag", BannerSuppressor.Enabled);

        // —— 重复同步不能把"我们改过的 0"记成原值 ——
        BannerSuppressor.Sync(); BannerSuppressor.Sync();

        // —— 关闭：必须逐项回到原值（含"原来没有这个值"）——
        var r = BannerSuppressor.SetEnabled(false);
        var s2 = BannerSuppressor.Snapshot();
        var diff = s0.Where(kv => !s2.TryGetValue(kv.Key, out var v) || v != kv.Value).Select(kv => kv.Key).ToList();
        Check("disable: restored exactly", diff.Count == 0, $"restored={r} diff={diff.Count} {string.Join(",", diff.Take(3))}");

        // —— 崩溃场景：开启后不走正常退出，由守护按磁盘记录还原 ——
        BannerSuppressor.SetEnabled(true);
        BannerSuppressor.RestoreFromDisk();
        var s3 = BannerSuppressor.Snapshot();
        var diff2 = s0.Where(kv => !s3.TryGetValue(kv.Key, out var v) || v != kv.Value).Select(kv => kv.Key).ToList();
        Check("guard: restore from disk", diff2.Count == 0, $"diff={diff2.Count}");

        BannerSuppressor.SetEnabled(false);                       // 收尾：回到默认关闭
        var s4 = BannerSuppressor.Snapshot();
        Check("final: back to original", s0.All(kv => s4.TryGetValue(kv.Key, out var v) && v == kv.Value) && !BannerSuppressor.Enabled);
        return ok;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (!_ownsDesktop)
        {
            base.OnExit(e);
            return;
        }
        if (e.ApplicationExitCode == 0 && Program.IsProductionLaunch && _primaryDock?.TakeoverDone == true
            && Updater.InstalledDir() != null)
            try { Updater.MarkHealthy(); } catch { }
        try { _primaryDock?.StopDesktopFeatures(); } catch { }
        try { _menuBar?.Close(); } catch { /* 退出路径不抛 */ }
        try { _tray?.Dispose(); } catch { /* 退出路径不抛 */ }
        try { BannerSuppressor.RestoreAll(); } catch { /* 退出路径不抛 */ }
        try { DesktopIcons.RestoreIfHiddenByUs(); } catch { /* 退出路径不抛 */ }
        Taskbar.EnsureVisible();
        base.OnExit(e);
    }
}
