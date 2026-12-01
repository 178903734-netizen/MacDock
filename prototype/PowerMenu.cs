using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

namespace MacDockPrototype;

/// <summary>控制中心「电源中心」的四个动作。</summary>
internal enum PowerKind { Lock, Sleep, Restart, Shutdown }

/// <summary>真的去执行系统电源动作（锁定 / 睡眠 / 重启 / 关机）。</summary>
internal static class PowerActions
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool LockWorkStation();

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);

    public static string Label(PowerKind k) => k switch
    {
        PowerKind.Lock => "锁定",
        PowerKind.Sleep => "睡眠",
        PowerKind.Restart => "重新启动",
        _ => "关机",
    };

    /// <summary>"要关机吗？"这种问句标题。</summary>
    public static string Question(PowerKind k) => k switch
    {
        PowerKind.Lock => "要锁定屏幕吗？",
        PowerKind.Sleep => "要进入睡眠吗？",
        PowerKind.Restart => "要重新启动吗？",
        _ => "要关机吗？",
    };

    public static string Detail(PowerKind k) => k switch
    {
        PowerKind.Lock => "锁屏后需要输入密码（或 PIN）才能回来。",
        PowerKind.Sleep => "电脑会挂起，按任意键或移动鼠标唤醒。",
        PowerKind.Restart => "未保存的工作会丢失，所有程序都会关闭。",
        _ => "未保存的工作会丢失，电脑会完全关闭。",
    };

    /// <summary>关机/重启用红色按钮，锁定/睡眠用系统蓝（和 macOS、Windows 的语义一致）。</summary>
    public static bool IsDestructive(PowerKind k) => k is PowerKind.Restart or PowerKind.Shutdown;

    public static void Run(PowerKind kind)
    {
        try
        {
            switch (kind)
            {
                case PowerKind.Lock:
                    RunLog.AppendFly("power: lock");
                    if (!LockWorkStation()) RunLog.AppendFly("power: lock failed");
                    break;
                case PowerKind.Sleep:
                    RunLog.AppendFly("power: sleep");
                    if (!SetSuspendState(false, false, false)) RunLog.AppendFly("power: sleep failed");
                    break;
                case PowerKind.Restart:
                    RunLog.AppendFly("power: restart");
                    Process.Start(new ProcessStartInfo("shutdown.exe", "/r /t 0") { CreateNoWindow = true, UseShellExecute = false });
                    break;
                case PowerKind.Shutdown:
                    RunLog.AppendFly("power: shutdown");
                    Process.Start(new ProcessStartInfo("shutdown.exe", "/s /t 0") { CreateNoWindow = true, UseShellExecute = false });
                    break;
            }
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"power: {kind} failed {ex.Message}");
        }
    }
}

/// <summary>
/// 电源动作的二次确认框：毛玻璃小窗 + 两个胶囊按钮（取消 / 确认），ESC 和点外面都算取消。
/// 用独立窗口而不是面板内的浮层：PopupPanel 内容在 ScrollViewer 里，浮层会跟着滚动错位。
/// </summary>
internal sealed class PowerConfirmWindow : Window
{
    // 和顶栏面板同一套玻璃色
    static readonly Brush GlassBg = Freeze(Color.FromArgb(0xF2, 0x1B, 0x1B, 0x1E));
    static readonly Brush GlassStroke = Freeze(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF));
    static readonly Brush TextMain = Freeze(Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF));
    static readonly Brush TextSub = Freeze(Color.FromArgb(0x9E, 0xFF, 0xFF, 0xFF));
    static readonly Brush CancelBg = Freeze(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));
    static readonly Brush CancelBgHover = Freeze(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
    static readonly Brush Blue = Freeze(Color.FromArgb(0xFF, 0x0A, 0x84, 0xFF));
    static readonly Brush Red = Freeze(Color.FromArgb(0xFF, 0xFF, 0x45, 0x3A));

    readonly Action<bool> _done;
    bool _finished;

    static Brush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public PowerConfirmWindow(PowerKind kind, Action<bool> done)
    {
        _done = done;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Width = 344;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.Manual;
        FontFamily = MenuBarWindow.UiFont;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;

        var accent = PowerActions.IsDestructive(kind) ? Red : Blue;

        // 图标圆点
        var icon = new Border
        {
            Width = 34, Height = 34, CornerRadius = new CornerRadius(17),
            Background = accent,
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new TextBlock
            {
                Text = kind switch { PowerKind.Lock => "🔒", PowerKind.Sleep => "🌙", PowerKind.Restart => "↻", _ => "⏻" },
                FontSize = 16, Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            },
        };

        var title = new TextBlock
        {
            Text = PowerActions.Question(kind), FontSize = 14.5, FontWeight = FontWeights.SemiBold,
            Foreground = TextMain, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 12, 0, 0),
        };
        var detail = new TextBlock
        {
            Text = PowerActions.Detail(kind), FontSize = 11.5, Foreground = TextSub,
            TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
            Margin = new Thickness(8, 6, 8, 0), LineHeight = 17,
        };

        var cancel = PillButton("取消", false, accent, () => Finish(false));
        var confirm = PillButton(PowerActions.Label(kind), true, accent, () => Finish(true));
        var buttons = new Grid { Margin = new Thickness(0, 16, 0, 0) };
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        buttons.Children.Add(cancel);
        Grid.SetColumn(confirm, 2);
        buttons.Children.Add(confirm);

        var body = new StackPanel { Margin = new Thickness(20, 20, 20, 16) };
        body.Children.Add(icon);
        body.Children.Add(title);
        body.Children.Add(detail);
        body.Children.Add(buttons);

        var sheen = new Border
        {
            Height = 90, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false,
            CornerRadius = new CornerRadius(18, 18, 0, 0),
            Background = new LinearGradientBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 90),
        };
        var glass = new Grid();
        glass.Children.Add(sheen);
        glass.Children.Add(body);

        var root = new Border
        {
            CornerRadius = new CornerRadius(18),
            Background = GlassBg,
            BorderBrush = GlassStroke,
            BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { BlurRadius = 36, ShadowDepth = 10, Direction = 270, Opacity = 0.55, Color = Colors.Black },
            RenderTransform = new ScaleTransform(0.96, 0.96),
            RenderTransformOrigin = new Point(0.5, 0.5),
            Opacity = 0,
            Child = glass,
        };
        Content = root;

        Loaded += (_, _) =>
        {
            Left = (SystemParameters.PrimaryScreenWidth - ActualWidth) / 2;
            Top = (SystemParameters.PrimaryScreenHeight - ActualHeight) / 2 - 40;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)) { EasingFunction = ease });
            var st = (ScaleTransform)root.RenderTransform;
            st.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.96, 1, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
            st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.96, 1, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
        };

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Finish(false); }
            else if (e.Key == Key.Enter) { e.Handled = true; Finish(true); }
        };
        // 点到别处 = 取消（和系统对话框一致），不然这个小窗会一直浮在最上面
        Deactivated += (_, _) => Finish(false);
    }

    Border PillButton(string text, bool primary, Brush accent, Action onClick)
    {
        var label = new TextBlock
        {
            Text = text, FontSize = 12, Foreground = primary ? Brushes.White : TextMain,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        var bg = primary ? accent : CancelBg;
        var btn = new Border
        {
            Height = 32, CornerRadius = new CornerRadius(16),
            Background = bg,
            Cursor = Cursors.Hand,
            Child = label,
        };
        btn.MouseEnter += (_, _) => { if (!primary) btn.Background = CancelBgHover; };
        btn.MouseLeave += (_, _) => { if (!primary) btn.Background = CancelBg; };
        btn.MouseLeftButtonUp += (_, e) => { e.Handled = true; onClick(); };
        return btn;
    }

    void Finish(bool ok)
    {
        if (_finished) return;
        _finished = true;
        try { _done(ok); } catch { /* 回调失败也要把窗关掉 */ }
        Close();
    }
}
