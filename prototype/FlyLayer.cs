using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MacDockPrototype;

/// <summary>
/// 最小化/还原替身层（WPF 版，Genie 网格）。
///
/// 三个和上一版的关键差别：
/// 1. 窗口常驻、预热过一次 Show，动画开始时不再"新建窗口 + 首次渲染"（第一帧卡顿/黑闪的来源）；
/// 2. 画面切成 24 条横向切片，每片独立缩放/位移，做出"下沿先被 Dock 吸走"的形变，
///    而不是整体等比缩放（整体缩放怎么调都是"飞"，不是"吸"）；
/// 3. 只改 RenderTransform，不改 Width/Height，避免每帧触发布局。
/// </summary>
internal static class FlyLayer
{
    private const int Rows = 96;   // 切片越多台阶越细；56 条时曲线边缘仍有可见锯齿
    private const float Phase = 0.5f;      // 行间相位差：越大拖尾越长
    private const float NarrowEnd = 1.0f;  // 收窄与下落同步完成（0.6 时会"先缩小成窄条再平移"）

    private static Window? _win;
    private static Canvas? _canvas;
    private static readonly Image[] _slices = new Image[Rows];
    private static readonly ScaleTransform[] _scale = new ScaleTransform[Rows];
    private static readonly TranslateTransform[] _move = new TranslateTransform[Rows];
    private static bool _hostReady;
    private static EventHandler? _tick;
    private static bool _busy;
    private static int _activeRows = Rows;

    /// <summary>替身层是否可用（用于决定要不要接管系统过渡动画）。</summary>
    public static bool IsReady => _hostReady && _win != null;

    public static void EnsureHost()
    {
        if (_hostReady) return;
        _hostReady = true;

        _canvas = new Canvas { ClipToBounds = false };
        for (var i = 0; i < Rows; i++)
        {
            var scale = new ScaleTransform(1, 1);
            var move = new TranslateTransform(0, 0);
            var group = new TransformGroup();
            group.Children.Add(scale);
            group.Children.Add(move);
            _scale[i] = scale;
            _move[i] = move;
            _slices[i] = new Image
            {
                Stretch = Stretch.Fill,
                RenderTransform = group,
                RenderTransformOrigin = new Point(0.5, 0),   // 以顶边中心为原点，便于按行算位置
                IsHitTestVisible = false,
                Opacity = 0
            };
            RenderOptions.SetBitmapScalingMode(_slices[i], BitmapScalingMode.HighQuality);
            _canvas.Children.Add(_slices[i]);
        }

        _win = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.Manual,
            IsHitTestVisible = false,
            Focusable = false,
            Width = 8,
            Height = 8,
            Left = -32000,
            Top = -32000,
            Content = _canvas
        };

        // 预热：先 Show 一次再隐藏。第一次 Show 要走完 WPF 窗口初始化 + 首次渲染，
        // 留着不做，动画第一帧就会卡一下（用户看到的"黑一下"）。
        try
        {
            _win.Show();
            _win.UpdateLayout();
            _win.Hide();
        }
        catch
        {
            // 预热失败不影响后续动画
        }

        // 虚拟桌面：这个宿主窗口是在启动那一刻的桌面上建的。它不 eager 跟随，
        // 改成"每次要显示之前"调 EnsureOnCurrentDesktop（见 PlayCore），省掉每次切桌面的 COM 调用。
        try { VirtualDesktop.Register(_win); } catch { /* 跟随失败不影响动画 */ }
    }

    /// <summary>
    /// 对外入口：替身动画出任何问题都只跳过这一帧动画，绝不能把 Dock 进程带崩
    /// （之前 CroppedBitmap 越界直接抛到消息循环，Dock 整个退出，守护进程又把任务栏放了回来）。
    /// </summary>
    public static void Play(BitmapSource shot, Rect fromPx, Rect toPx, double dpiScale,
        double durationMs, double fromOpacity, double toOpacity, Action? completed)
    {
        try
        {
            PlayCore(shot, fromPx, toPx, dpiScale, durationMs, fromOpacity, toOpacity, completed);
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"flylayer ERROR {ex.GetType().Name}: {ex.Message}");
            if (_tick != null)
            {
                CompositionTarget.Rendering -= _tick;
                _tick = null;
            }
            _busy = false;
            try { _win?.Hide(); } catch { /* 忽略 */ }
            completed?.Invoke();
        }
    }

    private static void PlayCore(BitmapSource shot, Rect fromPx, Rect toPx, double dpiScale,
        double durationMs, double fromOpacity, double toOpacity, Action? completed)
    {
        if (_busy)
        {
            completed?.Invoke();
            return;
        }

        // 虚拟桌面：宿主窗口可能还留在启动时的那个桌面上，播动画前先搬过来（一次 COM 调用，不影响帧率）。
        try
        {
            if (_win != null)
                VirtualDesktop.EnsureOnCurrentDesktop(new System.Windows.Interop.WindowInteropHelper(_win).Handle, "flylayer");
        }
        catch
        {
            // 搬不动也只影响这一段动画能不能看见，不影响 Dock 本身
        }

        EnsureHost();
        if (_win == null || _canvas == null) { completed?.Invoke(); return; }

        var from = ToDip(fromPx, dpiScale);
        var to = ToDip(toPx, dpiScale);
        if (from.Width < 8 || from.Height < 8 || to.Width < 2 || to.Height < 2)
        {
            completed?.Invoke();
            return;
        }

        var union = Rect.Union(from, to);
        union.Inflate(12, 12);

        _busy = true;
        // 切片数不能超过图像高度：还原时如果只拿到 48px 的图标兜底，96 条切片会算出
        // yPix == PixelHeight 的越界矩形，CroppedBitmap 直接抛 ArgumentException 把整个 Dock 带崩。
        var activeRows = Math.Clamp(Math.Min(Rows, shot.PixelHeight), 4, Rows);
        _activeRows = activeRows;
        var partH = from.Height / activeRows;

        // 切片：每条对应原图的一条横带（预先 CroppedBitmap，之后每帧不再碰位图）
        for (var i = 0; i < activeRows; i++)
        {
            var yPix = (int)Math.Round(i * (double)shot.PixelHeight / activeRows);
            yPix = Math.Clamp(yPix, 0, Math.Max(0, shot.PixelHeight - 1));
            var hPix = (int)Math.Round((double)shot.PixelHeight / activeRows);
            hPix = Math.Clamp(hPix, 1, Math.Max(1, shot.PixelHeight - yPix));

            var crop = new CroppedBitmap(shot, new Int32Rect(0, yPix, shot.PixelWidth, hPix));
            crop.Freeze();

            var slice = _slices[i];
            slice.Source = crop;
            slice.Width = from.Width;
            slice.Height = partH;
            slice.Opacity = fromOpacity;
            Canvas.SetLeft(slice, from.Left - union.Left);
            Canvas.SetTop(slice, from.Top - union.Top + i * partH);
            _scale[i].ScaleX = 1;
            _scale[i].ScaleY = 1;
            _move[i].X = 0;
            _move[i].Y = 0;
        }

        for (var i = activeRows; i < Rows; i++)
        {
            _slices[i].Opacity = 0;
            _slices[i].Source = null;
        }

        _win.Left = union.Left;
        _win.Top = union.Top;
        _win.Width = union.Width;
        _win.Height = union.Height;
        _canvas.Width = union.Width;
        _canvas.Height = union.Height;
        _win.UpdateLayout();
        _win.Show();
        RunLog.AppendFly($"flylayer: show visible={_win.IsVisible} rect={_win.Left:0},{_win.Top:0},{_win.Width:0},{_win.Height:0} canvas={_canvas.Width:0}x{_canvas.Height:0}");

        var fromCenterX = from.Left + from.Width / 2;
        var toCenterX = to.Left + to.Width / 2;
        var seamY = new float[Rows + 1];
        var seamCx = new float[Rows];
        var seamHw = new float[Rows];
        var seamOp = new double[Rows];
        var sw = Stopwatch.StartNew();
        var frameCount = 0;

        void Stop()
        {
            if (_tick != null) CompositionTarget.Rendering -= _tick;
            _tick = null;
            try { _win?.Hide(); } catch { }
            _busy = false;
        }

        EventHandler tick = (_, _) =>
        {
            var now = sw.Elapsed.TotalSeconds;
            var t = Math.Min(1.0, sw.Elapsed.TotalMilliseconds / durationMs);
            var p = (float)t;

            // 先把 Rows+1 条"接缝"的位置算出来，再让每条的高度等于相邻接缝之差。
            // 上一版每条各自按比例缩放，条与条之间就裂开了（截图里那种白黑横条）。
            var rows = _activeRows;
            for (var i = 0; i <= rows; i++)
            {
                var r = i == rows ? 1f : i / (float)rows;
                var pr = Math.Clamp(p * (1 + Phase) - (1 - r) * Phase, 0f, 1f);   // 下沿先走
                var e = Smooth(pr);
                seamY[i] = Lerp((float)(from.Top + r * from.Height), (float)(to.Top + r * to.Height), e);
                if (i < rows)
                {
                    seamCx[i] = Lerp((float)fromCenterX, (float)toCenterX, Smooth(e));
                    var eNarrow = Smooth(Math.Clamp(pr / NarrowEnd, 0f, 1f));
                    seamHw[i] = Lerp((float)(from.Width / 2), (float)(to.Width / 2), eNarrow);
                    seamOp[i] = fromOpacity + (toOpacity - fromOpacity) * e;
                }
            }

            for (var i = 0; i < rows; i++)
            {
                var h = Math.Max(0.4f, seamY[i + 1] - seamY[i]);
                _scale[i].ScaleY = h / (float)partH;
                _scale[i].ScaleX = Math.Max(0.001f, (2 * seamHw[i]) / (float)from.Width);
                _move[i].X = seamCx[i] - fromCenterX;
                _move[i].Y = seamY[i] - (float)(from.Top + i * partH);
                _slices[i].Opacity = seamOp[i];
            }

            _ = now;

            frameCount++;
            if (t >= 1)
            {
                RunLog.AppendFly($"flylayer: done frames={frameCount} lastScale0={_scale[0].ScaleX:0.000}x{_scale[0].ScaleY:0.000} w={_win?.Width:0}");
                Stop();
                completed?.Invoke();
            }
        };

        _tick = tick;
        CompositionTarget.Rendering += tick;
    }

    private static float Smooth(float t) => t * t * (3 - 2 * t);
    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    private static Rect ToDip(Rect px, double scale) =>
        new(px.Left / scale, px.Top / scale, px.Width / scale, px.Height / scale);
}
