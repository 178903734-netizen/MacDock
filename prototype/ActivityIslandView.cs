using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace MacDockPrototype;

internal sealed class IslandView : Canvas
{
    internal const int SurfaceWidth = 404, SurfaceHeight = 274;
    const double Full = 352;
    static SolidColorBrush Ink(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#" + hex));
        b.Freeze();
        return b;
    }
    static readonly Brush White = Brushes.White, Muted = Ink("A7A9B8"), Mint = Ink("69EAC0"),
        Coral = Ink("FF696D"), Lilac = Ink("B6A3FF"), Amber = Ink("FFC678"), Dark = Ink("0C0D13"),
        Tint = Ink("16FFFFFF"), Clear = Brushes.Transparent;
    readonly ActivityIsland.Host? host;
    readonly Border shell = new() { Background = Dark };
    readonly Border rim = new() { BorderThickness = new(1), BorderBrush = Ink("38FFFFFF"), IsHitTestVisible = false };
    readonly Border bridge = new() { Background = Ink("01000000"), Height = 10 };
    readonly RectangleGeometry clip = new();
    readonly Canvas layers = new();
    Canvas? panel, exiting;
    IslandFrame? last;
    TextBlock? clock, date, counter, elapsed, duration;
    TextBlock? liveText;
    TextBox? draft;
    string? draftId;
    [StructLayout(LayoutKind.Sequential)]
    struct InputSource { public int Device, Origin; }
    [DllImport("user32.dll")]
    static extern bool GetCurrentInputMessageSource(out InputSource source);
    static bool Injected() => GetCurrentInputMessageSource(out var source) && source.Origin == 2;
    Border? progress, rail, seek;
    Ellipse? ring;
    bool moving;
    long stamp;
    double w, h, y, vw, vh, vy, width, height, top, reveal;

    internal IslandView(ActivityIsland.Host? host)
    {
        this.host = host;
        Width = SurfaceWidth;
        Height = SurfaceHeight;
        layers.Clip = clip;
        Children.Add(bridge);
        Children.Add(shell);
        Children.Add(layers);
        Children.Add(rim);
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
    }

    internal void Update(IslandFrame f, bool animate)
    {
        if (last == f && panel != null) return;
        bool open = f.Expanded;
        if (f.Agent?.Id != draftId) { draft = null; draftId = f.Agent?.Id; }
        if (open && f.Page == IslandPage.Agent && last is { Expanded: true, Page: IslandPage.Agent }
            && f.Agent is { Live: true } update && last.Agent?.Id == update.Id && liveText != null &&
            f.Agent.Count == last.Agent.Count && f.Agent.Stop == last.Agent.Stop && f.Agent.Reply == last.Agent.Reply)
        {
            liveText.Text = update.Text;
            last = f;
            return;
        }
        liveText = null;
        bool permission = f.Agent?.Pending == true;
        width = open ? Full : f.Brief != null ? (f.Brief.Volume.HasValue ? 210 : 278) : 94;
        height = open ? f.Page == IslandPage.Agent ? f.Agent?.Live == true ? LiveHeight(f.Agent)
            : permission ? 212 : 168 : 146 : f.Brief != null ? 38 : 16;
        top = open ? 7 : f.Brief != null ? 4 : -8;
        bool transition = last == null || open != last.Expanded || f.Page != last.Page ||
            (f.Brief == null) != (last.Brief == null) || (open && f.Track?.Title != last.Track?.Title) ||
            f.Agent?.Id != last.Agent?.Id;
        bool instant = !animate || !SystemParameters.ClientAreaAnimation;
        // Ignore unrelated changes in the tiny handle (e.g. arrival of album artwork).
        if (!open && f.Brief == null && last is { Expanded: false, Brief: null } old && panel != null &&
            Indicator(f) == Indicator(old) && !instant) { last = f; return; }
        last = f;
        clock = date = counter = elapsed = duration = null;
        progress = rail = seek = null;
        ring = null;
        if (exiting != null) layers.Children.Remove(exiting);
        exiting = null;
        if (panel != null)
        {
            if (transition && !instant) { exiting = panel; exiting.IsHitTestVisible = false; }
            else layers.Children.Remove(panel);
        }
        panel = new Canvas { Width = width, Height = height, Background = Clear };
        layers.Children.Add(panel);
        if (open) BuildPanel(panel, f);
        else if (f.Brief != null) BuildBrief(panel, f.Brief);
        else Handle(panel, f);
        reveal = transition && !instant ? 0 : 1;
        bridge.Width = open ? 132 : width - 14;
        SetLeft(bridge, (SurfaceWidth - bridge.Width) / 2);
        if (instant)
        {
            StopMotion();
            w = width; h = height; y = top;
            ArrangeShell();
            return;
        }
        ArrangeShell();
        if (!moving && (reveal < 1 || !Settled))
        {
            stamp = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += OnFrame;
            moving = true;
        }
    }

    internal void StopMotion()
    {
        if (moving) CompositionTarget.Rendering -= OnFrame;
        moving = false;
        vw = vh = vy = 0;
    }
    bool Settled => Math.Abs(w - width) + Math.Abs(h - height) + Math.Abs(y - top) < .15 &&
        Math.Abs(vw) + Math.Abs(vh) + Math.Abs(vy) < 3;

    // Preserve velocity when the pointer reverses direction. Width leads height.
    void OnFrame(object? sender, EventArgs args)
    {
        var now = Stopwatch.GetTimestamp();
        double dt = Math.Min(.05, Stopwatch.GetElapsedTime(stamp, now).TotalSeconds);
        stamp = now;
        Advance(dt);
    }

    internal void Advance(double dt)
    {
        reveal = Math.Min(1, reveal + dt * 4.7);
        bool opening = width > 100;
        while (dt > 0)
        {
            double t = Math.Min(.004, dt);
            void Step(ref double x, ref double v, double goal, double speed)
            {
                v += ((goal - x) * speed * speed - (opening ? 1.41 : 1.85) * speed * v) * t;
                x += v * t;
            }
            Step(ref w, ref vw, width, 26);
            Step(ref h, ref vh, height, 21);
            Step(ref y, ref vy, top, 19);
            dt -= t;
        }
        if (reveal == 1 && Settled)
        {
            StopMotion();
            w = width; h = height; y = top;
        }
        ArrangeShell();
    }

    void ArrangeShell()
    {
        double x = (SurfaceWidth - w) / 2;
        double radius = Math.Min(h / 2, 28);
        void Place(Border b)
        {
            b.Width = w; b.Height = h;
            b.CornerRadius = new(radius);
            SetLeft(b, x); SetTop(b, y);
        }
        Place(shell);
        Place(rim);
        clip.Rect = new Rect(x, y, w, h);
        clip.RadiusX = clip.RadiusY = Math.Max(0, radius - .5);
        if (exiting != null)
        {
            exiting.Opacity = Math.Max(0, 1 - reveal * 2.8);
            if (exiting.Opacity == 0) { layers.Children.Remove(exiting); exiting = null; }
        }
        if (panel == null) return;
        double fade = Math.Clamp((reveal - .18) / .82, 0, 1);
        panel.Opacity = fade * fade * (3 - 2 * fade);
        panel.IsHitTestVisible = reveal > .8;
        SetLeft(panel, (SurfaceWidth - width) / 2);
        SetTop(panel, y - (height - h) * .22 + (1 - fade) * 7);
    }

    static T Put<T>(Canvas p, T child, double x, double y, double w, double h) where T : FrameworkElement
    {
        child.Width = w; child.Height = h;
        SetLeft(child, x); SetTop(child, y);
        p.Children.Add(child);
        return child;
    }
    static Border Box(Canvas p, double x, double y, double w, double h, Brush ink, double radius = 0)
        => Put(p, new Border { CornerRadius = new(radius), Background = ink }, x, y, w, h);

    static TextBlock Text(string value, double size, Brush brush, bool bold = false) => new()
    {
        Text = value.Replace('\n', ' ').Replace('\r', ' '), FontFamily = new("Segoe UI, Microsoft YaHei UI"),
        FontSize = size, Foreground = brush, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
    };
    static TextBlock Label(Canvas p, string value, double x, double y, double w, double size, Brush brush, bool bold = false)
    {
        var t = Text(value, size, brush, bold);
        var wrap = Box(p, x, y, w, Math.Ceiling(size * 1.58), Clear);
        wrap.Child = t;
        return t;
    }

    static TextBlock Icon(string glyph, Brush brush, double size = 15) => new()
    {
        Text = glyph, Foreground = brush, FontFamily = new("Segoe Fluent Icons, Segoe MDL2 Assets"),
        FontSize = size, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center
    };

    static UIElement Spark(Brush ink, double size) => new System.Windows.Shapes.Path
    {
        Data = Geometry.Parse("M 8,2 Q 9,9 16,10 Q 9,11 8,18 Q 7,11 0,10 Q 7,9 8,2 Z M 16,0 Q 16.4,3.2 20,4 Q 16.4,4.6 16,8 Q 15.5,4.6 12,4 Q 15.5,3.2 16,0 Z"),
        Width = size, Height = size, Fill = ink, Stretch = Stretch.Uniform,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
    };

    static Border Button(Canvas p, double x, double y, double w, double h, string hint, UIElement content,
        Brush color, Action click, bool enabled = true)
    {
        var b = Box(p, x, y, w, h, color, h / 2);
        b.Child = content;
        b.ToolTip = hint;
        b.Opacity = enabled ? 1 : .34;
        if (!enabled) return b;
        b.Cursor = Cursors.Hand;
        bool armed = false;
        b.MouseEnter += (_, _) => b.Background = color == Clear ? Tint : color == Tint ? Ink("2BFFFFFF") : color;
        b.MouseLeave += (_, _) => { b.Background = color; armed = false; b.Opacity = 1; };
        b.MouseLeftButtonDown += (_, e) => { armed = !Injected(); b.Opacity = .65; e.Handled = true; };
        b.MouseLeftButtonUp += (_, e) =>
        {
            b.Opacity = 1;
            if (!armed || Injected()) return;
            armed = false; e.Handled = true;
            click();
        };
        return b;
    }
    static TextBlock Center(string label, double size, Brush ink) =>
        new() { Text = label, FontSize = size, Foreground = ink, FontWeight = FontWeights.SemiBold,
            FontFamily = new("Segoe UI, Microsoft YaHei UI"), VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center };

    static Brush Indicator(IslandFrame f) => f.Agent?.Pending == true ? Amber : f.Recording != null ? Coral :
        f.Agent != null ? Lilac : f.Focusing ? Mint : f.Track?.Playing == true ? Mint : Muted;

    static void Handle(Canvas p, IslandFrame f)
    {
        var ink = Indicator(f);
        Box(p, 29, 10, 36, 2, ink == Muted ? Ink("686973") : ink, 1);
        if (f.Recording != null) Box(p, 14, 9, 4, 4, Coral, 2);
        if (f.Agent != null) Box(p, 76, 9, 4, 4, f.Agent.Pending ? Amber : Lilac, 2);
    }

    static void BuildBrief(Canvas p, IslandBrief b)
    {
        if (b.Volume is int level)
        {
            Box(p, 13, 6, 24, 26, Clear).Child = Icon(level == 0 ? "\uE74F" : "\uE767", White);
            Box(p, 44, 17, 108, 4, Tint, 2);
            Box(p, 44, 17, level * 1.08, 4, White, 2);
            Label(p, level + "%", 160, 9, 42, 12, White, true).TextAlignment = TextAlignment.Center;
            return;
        }
        Brush color = b.Title == "屏幕录制" ? Coral : b.Title == "MiniCode" ? Lilac : Mint;
        Box(p, 16, 16, 6, 6, color, 3);
        int cut = b.Title == "MiniCode" ? b.Detail.IndexOf('\n') : -1;
        if (cut > 0)
        {
            // Live computer-control strip: current action on top, progress summary below.
            Label(p, b.Detail[..cut], 31, 4, 231, 12.5, White, true);
            Label(p, b.Detail[(cut + 1)..], 31, 21, 231, 10.5, Muted);
            return;
        }
        Label(p, b.Title, 31, 9, 79, 12.5, color, true);
        Label(p, b.Detail, 113, 9, 147, 12.5, White).TextAlignment = TextAlignment.Right;
    }

    void BuildPanel(Canvas p, IslandFrame f)
    {
        switch (f.Page)
        {
            case IslandPage.Clock:
                Box(p, 0, 0, 352, 103, IslandLandscape.Dusk);
                clock = Label(p, "", 23, 7, 172, 37, White, true);
                date = Label(p, "", 26, 61, 164, 13, Ink("D9DCF0"));
                break;
            case IslandPage.Music: Music(p, f); break;
            case IslandPage.Focus: Focus(p, f); break;
            case IslandPage.Record: Record(p, f); break;
            case IslandPage.Agent: Agent(p, f.Agent!); break;
        }
        var tabs = new List<(IslandPage Page, string Name, string Icon, Brush Color)>
        {
            (IslandPage.Clock, "时钟", "", White)
        };
        if (f.Track != null) tabs.Add((IslandPage.Music, "音乐", "\uE8D6", f.Track.Playing ? Mint : White));
        tabs.Add((IslandPage.Focus, "专注", "\uE916", f.Focusing ? Mint : White));
        if (f.Recording != null) tabs.Add((IslandPage.Record, "录屏", "\uE7C8", Coral));
        if (f.Agent != null) tabs.Add((IslandPage.Agent, "MiniCode", "", f.Agent.Pending ? Amber : Lilac));
        double left = 13, each = (Full - 26) / tabs.Count;
        foreach (var tab in tabs)
        {
            bool on = tab.Page == f.Page;
            Brush ink = !on && tab.Color == White ? Muted : tab.Color;
            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            if (tab.Page == IslandPage.Clock)
            {
                var face = new Canvas { Width = 14, Height = 14, VerticalAlignment = VerticalAlignment.Center };
                Put(face, new Ellipse { Stroke = ink, StrokeThickness = 1.25 }, 0, 0, 14, 14);
                face.Children.Add(new System.Windows.Shapes.Path { Data = Geometry.Parse("M7,3 L7,7 L10,8.5"),
                    Stroke = ink, StrokeThickness = 1.25, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
                row.Children.Add(face);
            }
            else row.Children.Add(tab.Page == IslandPage.Agent ? Spark(ink, 15) : Icon(tab.Icon, ink, 14));
            if (tabs.Count <= 3 || on)
            {
                var label = Text(tab.Name, 12, ink, on);
                label.Margin = new Thickness(7, 0, 0, 0);
                row.Children.Add(label);
            }
            double size = tabs.Count <= 3 ? each : on ? 113 : (Full - 26 - 113) / (tabs.Count - 1);
            Button(p, left + 2, height - 43, size - 4, 32, tab.Name, row, on ? Tint : Clear, () => host?.Navigate(tab.Page));
            left += size;
        }
        if (f.Error != null && f.Page is IslandPage.Music or IslandPage.Record)
            Box(p, 52, 69, 248, 28, Dark, 14).Child = Center(f.Error, 12, Coral);
    }

    static void Glow(Canvas p, Color color)
    {
        var fade = new RadialGradientBrush(Color.FromArgb(80, color.R, color.G, color.B), Colors.Transparent);
        Box(p, -106, -98, 390, 278, fade);
    }

    void Music(Canvas p, IslandFrame f)
    {
        var t = f.Track!;
        Glow(p, Color.FromRgb(66, 139, 149));
        var cover = Box(p, 19, 17, 54, 54, Tint, 13);
        if (t.Art != null)
        {
            cover.Background = new ImageBrush(t.Art) { Stretch = Stretch.UniformToFill };
            RenderOptions.SetBitmapScalingMode(cover, BitmapScalingMode.HighQuality);
        }
        else if (!t.Playing) cover.Child = Icon("\uE8D6", Mint, 23);
        var title = Label(p, t.Title, 85, 11, 139, 15, White, true);
        title.ToolTip = t.Title;
        string subtitle = string.IsNullOrEmpty(t.Artist) ? t.Playing ? "正在播放" : "已暂停" : t.Artist;
        Label(p, subtitle, 85, 33, 139, 12, Muted).ToolTip = subtitle;
        string name = (f.CanSwitch ? "\u21C4  " : "") + t.Source + (t.Global && t != IslandTrack.Keys ? " · 系统键" : "");
        var source = Text(name, 11, Mint);
        source.Margin = new Thickness(5, 0, 5, 0);
        string help = f.CanSwitch ? (f.Manual ? "手动选择" : "自动跟随") + " · 点击切换来源" : t.Source;
        if (t.Global) help += " · 系统媒体键由 Windows 分配给播放器";
        if (f.CanSwitch)
            Button(p, 80, 50, 149, 24, help, source, Clear, () => host?.Cycle());
        else Label(p, name, 85, 53, 139, 11, Mint).ToolTip = help;
        string prefix = t.Global ? "系统媒体键 · " : "";
        Button(p, 229, 24, 32, 38, prefix + "上一首", Icon("\uE892", White, 16), Clear, () => host?.Media(-1), t.Prev);
        Button(p, 263, 23, 40, 40, prefix + (t.Global ? "播放 / 暂停" : t.Playing ? "暂停" : "播放"),
            Icon(t.Playing ? "\uE769" : "\uE768", Dark, 18), White, () => host?.Media(0), t.Toggle);
        Button(p, 305, 24, 32, 38, prefix + "下一首", Icon("\uE893", White, 16), Clear, () => host?.Media(1), t.Next);
        elapsed = Label(p, "", 20, 78, 44, 10, Muted);
        duration = Label(p, "", 288, 78, 44, 10, Muted);
        duration.TextAlignment = TextAlignment.Right;
        rail = Box(p, 67, 85, 218, 3, Tint, 2);
        progress = Box(p, 67, 85, 0, 3, Mint, 2);
        if (t.Seek)
        {
            var hit = seek = Box(p, 67, 77, 218, 19, Clear);
            hit.ToolTip = "跳转播放位置";
            hit.Cursor = Cursors.Hand;
            hit.MouseLeftButtonDown += (_, e) =>
            {
                if (duration.Text.Length != 0) host?.Media(0, e.GetPosition(hit).X / hit.Width);
                e.Handled = true;
            };
        }
        if (t.Playing)
        {
            bool bare = t.Art == null;
            var waves = bare ? Box(p, 19, 17, 54, 54, Clear) : Box(p, 26, 46, 28, 18, Ink("B5070A0C"), 9);
            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            waves.Child = row;
            foreach (int step in new[] { 3, 7, 5, 9 })
            {
                var bar = new Border { Background = Mint, Width = bare ? 3.5 : 2, Height = bare ? step * 3 : step, Margin = new(bare ? 2 : 1, 0, bare ? 2 : 1, 0),
                    CornerRadius = new(1), VerticalAlignment = VerticalAlignment.Center };
                row.Children.Add(bar);
                if (SystemParameters.ClientAreaAnimation)
                    bar.BeginAnimation(HeightProperty, new DoubleAnimation(bare ? 6 : 3, bare ? 29 : 11, TimeSpan.FromMilliseconds(140 + step * 27))
                        { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
            }
        }
    }

    void Focus(Canvas p, IslandFrame f)
    {
        Glow(p, Color.FromRgb(52, 167, 146));
        Box(p, 22, 20, 58, 58, Clear, 29).Child = Icon("\uE916", Mint, 23);
        Put(p, new Ellipse { Stroke = Tint, StrokeThickness = 4 }, 22, 20, 58, 58);
        ring = Put(p, new Ellipse { Stroke = Mint, StrokeThickness = 4, StrokeDashCap = PenLineCap.Round,
            RenderTransformOrigin = new(.5, .5), RenderTransform = new RotateTransform(-90) }, 22, 20, 58, 58);
        counter = Label(p, "", 97, 11, 127, 29, White, true);
        Label(p, f.Focusing ? f.Paused ? "已暂停" : "正在专注" : "专注计时", 99, 54, 120, 13, Muted);
        Button(p, 227, 28, 42, 42, !f.Focusing ? "开始专注" : f.Paused ? "继续" : "暂停",
            Icon(f.Focusing && !f.Paused ? "\uE769" : "\uE768", Dark, 17), Mint, () => host?.FocusToggle());
        Button(p, 277, 28, 56, 42, f.Focusing ? "结束并重置" : "切换时长 · 5 / 25 / 45 分钟",
            f.Focusing ? Icon("\uE777", White) : Center(f.Minutes + " 分", 12, White), Tint, () => host?.FocusReset());
    }

    void Record(Canvas p, IslandFrame f)
    {
        Glow(p, Color.FromRgb(219, 62, 78));
        bool saving = f.Recording == "stopping";
        Box(p, 22, 22, 54, 54, Ink("30FF6268"), 27).Child = Icon("\uE7C8", Coral, 28);
        counter = Label(p, "", 91, 12, 148, 27, White, true);
        Label(p, saving ? "正在保存" : "正在录屏", 93, 54, 136, 13, Coral);
        Button(p, 242, 30, 90, 38, "停止并保存录屏", Center(saving ? "保存中…" : "停止录制", 13, Dark),
            Coral, () => host?.StopRecording(), !saving);
    }

    void Agent(Canvas p, IslandMessage m)
    {
        if (m.Live) { LivePanel(p, m); return; }
        Glow(p, Color.FromRgb(129, 91, 243));
        Brush color = m.Pending ? Amber : Lilac;
        Box(p, 19, 14, 28, 28, Tint, 14).Child = Spark(color, 17);
        Label(p, "MiniCode", 55, 16, 132, 14, White, true);
        string status = m.Type switch { "approval" => "请求授权", "question" => "等待回复", "progress" => "正在操作电脑",
            "done" => "已完成", "error" => "操作失败", _ => "新消息" };
        Label(p, status, 190, 18, 140, 12, color).TextAlignment = TextAlignment.Right;
        var text = Text(m.Text, 13, White);
        text.TextWrapping = TextWrapping.Wrap;
        text.TextTrimming = TextTrimming.None;
        text.VerticalAlignment = VerticalAlignment.Top;
        var scroll = new ScrollViewer { Content = text, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Put(p, scroll, 23, 49, 306, m.Pending ? 72 : 63);
        if (!m.Pending) return;
        if (m.Type == "approval")
        {
            Button(p, 22, 128, 147, 32, "拒绝本次请求", Center("拒绝", 12, White), Tint, () => host?.Respond(m, "deny"));
            Button(p, 179, 128, 151, 32, "只允许上面这一次操作", Center("仅允许这次", 12, Dark), Amber,
                () => host?.Respond(m, "allow"));
        }
        else if (m.Choices is { } choices)
        {
            double size = 314d / choices.Length;
            int i = 0;
            foreach (var choice in choices)
                Button(p, 19 + size * i++ + 3, 128, size - 6, 32, choice, Center(choice, 12, White), Tint,
                    () => host?.Respond(m, choice));
        }
    }

    static double LiveHeight(IslandMessage m) => m.Type switch
    {
        "question" or "handoff" when m.Reply => 246,
        "resume" or "grant" or "approval" => m.Text.Length > 80 || m.Text.Contains('\n') ? 243 : 208,
        _ => 201
    };

    void LivePanel(Canvas p, IslandMessage m)
    {
        Glow(p, Color.FromRgb(115, 79, 227));
        bool decision = m.Type is "approval" or "resume" or "grant";
        Brush accent = m.Pending ? Amber : m.Type == "stopped" ? Coral : m.Type == "handoff" ? Mint : Lilac;
        Button(p, 18, 14, 31, 31, "打开原会话", Spark(Lilac, 19), Tint, () => host?.Act(m, "open"));
        Label(p, "MiniCode", 57, 9, 118, 14, White, true);
        var name = m.Name + (m.Tag.Length == 0 ? "" : " · " + m.Tag);
        Label(p, name, 57, 29, 132, 11, Muted).ToolTip = name;
        string status = m.Type switch
        {
            "resume" => "恢复接管", "grant" => "电脑授权", "approval" => "等待放行",
            "question" => "等待回复", "review" => "待核对", "stopped" => "已停止",
            "handoff" => "由你操作", "returning" => "正在交还", "computer" => "接管中", _ => "执行中"
        };
        var right = m.Stop ? 269 : 334;
        if (m.Count > 1)
            Button(p, right - 79, 15, 78, 29, "查看下一条待处理请求", Center($"待办 {m.Count}  ›", 12, accent), Tint, () => host?.Act(m, "next"));
        else Label(p, status, right - 78, 19, 74, 12, accent, true).TextAlignment = TextAlignment.Right;
        if (m.Stop)
            Button(p, 274, 14, 60, 31, m.OtherComputer ? "停止正在接管电脑的另一个任务" : "打断当前任务",
                Center(m.OtherComputer ? "停电脑" : "打断", 12, Coral), Ink("27FF696D"),
                () => host?.Act(m, "stop"));
        double row = p.Height - 91;
        double choiceRow = (m.Type is "question" or "handoff") && m.Reply ? row - 44 : row;
        liveText = Text(m.Text, 13, White);
        liveText.Text = m.Text;
        liveText.TextWrapping = TextWrapping.Wrap;
        liveText.TextTrimming = TextTrimming.None;
        liveText.VerticalAlignment = VerticalAlignment.Top;
        var scroll = new ScrollViewer { Content = liveText, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Put(p, scroll, 22, 56, 308, choiceRow - 63);
        if (m.Type == "returning")
        {
            Label(p, "正在等待键鼠静止…", 22, row + 8, 300, 12, Lilac);
            return;
        }
        Border? giveBack = null;
        if (m.Type == "handoff")
        {
            giveBack = Button(p, 20, row, 312, 36, "允许此会话重新操作电脑", Center("确认交还电脑控制", 12, Dark), Mint,
                () => host?.Act(m, "giveBack"));
            if (!m.Reply) return;
            row = choiceRow;
        }
        if (decision)
        {
            var no = m.Type == "resume" ? "保持停止" : "拒绝";
            var yes = m.Type switch { "resume" => "确认恢复", "grant" => "允许本任务", _ => "仅允许这次" };
            Button(p, 20, row, 150, 36, no, Center(no, 12, White), Tint, () => host?.Respond(m, "deny"));
            var allow = Button(p, 178, row, 154, 36, yes, Center(yes, 12, Dark), Amber, () => host?.Respond(m, "allow"));
            void CheckEnd()
            {
                bool end = scroll.ScrollableHeight - scroll.VerticalOffset < 1;
                allow.IsHitTestVisible = end;
                allow.Opacity = end ? 1 : .65;
                allow.Child = Center(end ? yes : "下滑查看全部", 12, Dark);
            }
            scroll.Loaded += (_, _) => CheckEnd();
            scroll.ScrollChanged += (_, _) => CheckEnd();
            return;
        }
        if (m.Type == "review" || !m.Reply && m.Type != "question")
        {
            Button(p, 20, row, 312, 36, "打开原会话", Center("在 MiniCode 中查看  ›", 12, Lilac), Tint,
                () => host?.Act(m, "open"));
            return;
        }
        if (m.Type == "question" && m.Choices is { Length: > 0 } choices)
        {
            double size = 318d / choices.Length;
            int i = 0;
            foreach (var choice in choices)
                Button(p, 20 + size * i++, choiceRow, size - 6, 35, choice, Center(choice, 11.5, White), Tint,
                    () => host?.Respond(m, choice));
        }
        if (!m.Reply) return;
        Box(p, 19, row - 1, 314, 38, Tint, 19);
        var placeholder = Label(p, m.Type == "question" ? "输入你的回复…" : m.Type == "stopped" ? "输入继续或新指令…" : "补充方向，回车发送…", 34, row + 8, 229, 12, Muted);
        string saved = draft?.Text ?? "";
        var input = draft = Put(p, new TextBox
        {
            FontFamily = new("Segoe UI, Microsoft YaHei UI"), FontSize = 13, Foreground = White, CaretBrush = White,
            MaxLength = 800, Background = Clear, BorderThickness = new(0), Padding = new(0), Text = saved,
            VerticalContentAlignment = VerticalAlignment.Center, FocusVisualStyle = null
        }, 32, row + 1, 249, 34);
        void Prompt()
        {
            placeholder.Visibility = input.Text.Length == 0 ? Visibility.Visible : Visibility.Hidden;
            if (giveBack == null) return;
            bool ready = string.IsNullOrWhiteSpace(input.Text);
            giveBack.IsHitTestVisible = ready;
            giveBack.Opacity = ready ? 1 : .5;
            giveBack.Child = Center(ready ? "确认交还电脑控制" : "请先发送或清空输入框", 12, Dark);
        }
        Prompt();
        input.TextChanged += (_, _) => Prompt();
        input.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (Injected()) { e.Handled = true; return; }
            host?.Edit(input);
        };
        void Submit()
        {
            var text = input.Text.Trim();
            if (text.Length == 0 || Injected()) return;
            host?.Act(m, "reply", text);
            input.Clear();
            placeholder.Text = "已提交至 MiniCode";
        }
        input.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; Submit(); }
            if (e.Key == Key.Escape) { e.Handled = true; host?.EndEdit(); }
        };
        Button(p, 297, row + 3, 30, 30, "发送", Icon("\uE74A", Dark, 14), Lilac, Submit);
    }

    internal static string Time(double value)
    {
        int s = double.IsFinite(value) ? (int)Math.Clamp(value, 0, int.MaxValue) : 0;
        return s >= 3600 ? $"{s / 3600}:{s / 60 % 60:00}:{s % 60:00}" : $"{s / 60:00}:{s % 60:00}";
    }

    internal void Tick(DateTime now, double focus, double recording, (double Elapsed, double Duration) timeline)
    {
        if (clock != null && date != null)
        {
            clock.Text = now.ToString("HH:mm", CultureInfo.InvariantCulture);
            date.Text = now.ToString("M月d日   dddd", CultureInfo.GetCultureInfo("zh-CN"));
        }
        if (counter != null) counter.Text = Time(ring == null ? recording : Math.Ceiling(focus));
        if (ring != null && last != null)
            ring.StrokeDashArray = new DoubleCollection { Math.PI * 54 / 4 * Math.Clamp(focus / (last.Minutes * 60), 0, 1), 50 };
        if (elapsed != null && duration != null && progress != null)
        {
            bool valid = timeline.Duration > 0;
            if (rail != null) rail.Visibility = valid ? Visibility.Visible : Visibility.Hidden;
            if (seek != null) seek.Visibility = valid ? Visibility.Visible : Visibility.Hidden;
            elapsed.Text = valid ? Time(timeline.Elapsed) : "";
            duration.Text = valid ? Time(timeline.Duration) : "";
            progress.Width = valid ? 218 * Math.Clamp(timeline.Elapsed / timeline.Duration, 0, 1) : 0;
        }
    }
}
