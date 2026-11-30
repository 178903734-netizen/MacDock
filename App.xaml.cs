using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MacDockPrototype;

public partial class App : Application
{
    private Mutex? _single;
    private MenuBarWindow? _menuBar;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 先定 DPI 感知，否则 175% 缩放下启动台会只铺满屏幕的一小块
        Native.EnsureDpiAware();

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

        // 自绘标题栏（HTCLIENT）窗口的最小化+还原 E2E：验证自定义按钮判定、拦截日志、还原落点
        if (e.Args.Length >= 1 && e.Args[0] == "--test-caption")
        {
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

        // 守护进程模式：等 Dock 退出后恢复任务栏，自身不显示任何窗口
        if (e.Args.Length >= 2 && e.Args[0] == "--guard")
        {
            if (int.TryParse(e.Args[1], out var guardPid)) Taskbar.RunGuard(guardPid);
            Shutdown(0);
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

        // 菜单栏 / 控制中心预览：--menubar [cc|nc|ime|bt|sound|apps]
        // 只起一个独立的顶部菜单栏窗口，不接管任务栏、不影响现有 Dock 的任何逻辑。
        if (e.Args.Length >= 1 && e.Args[0] == "--menubar")
        {
            var menuBar = new MenuBarWindow(e.Args.Length >= 2 ? e.Args[1] : null);
            MainWindow = menuBar;
            menuBar.Show();
            return;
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

        _single = new Mutex(true, @"Local\MacDockPrototype.SingleInstance", out var createdNew);
        if (!createdNew)
        {
            Shutdown();
            return;
        }

        try
        {
            var win = new DockWindow();
            MainWindow = win;
            win.Show();

            // 右上角菜单栏（控制中心 / 通知中心 / 输入法 / 蓝牙 / 声音 / 后台应用）：同进程、同生命周期
            try
            {
                _menuBar = new MenuBarWindow();
                _menuBar.Show();
            }
            catch (Exception mex)
            {
                RunLog.AppendFly("menubar: start failed " + mex.Message);
            }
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

                        Native.SendMouseClick(cx, cy);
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

    protected override void OnExit(ExitEventArgs e)
    {
        try { _menuBar?.Close(); } catch { /* 退出路径不抛 */ }
        Taskbar.EnsureVisible();
        _single?.Dispose();
        base.OnExit(e);
    }
}
