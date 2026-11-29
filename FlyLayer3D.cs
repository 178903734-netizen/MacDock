using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace MacDockPrototype;

/// <summary>
/// Genie 动画的 3D 网格版本。
///
/// 和切片版的区别：切片版是 96 张独立图片各自缩放，边缘必然是阶梯；
/// 这里是 96 行 × 2 列的三角形网格，顶点位置连续变化、UV 由光栅化线性插值，
/// 边缘是一条连续的曲线，不会出现台阶（WPF 3D 走 D3D 管线，内部抗锯齿）。
///
/// 坐标约定：世界坐标 X 向右、Y 向上，所以屏幕 y 要取负；正交相机宽度对齐窗口宽。
/// </summary>
internal static class FlyLayer3D
{
    private const int Rows = 64;              // 行数越多曲线越顺，代价是顶点缓冲更大
    private const float Phase = 0.5f;
    private const float NarrowEnd = 0.6f;

    private static Window? _win;
    private static Viewport3D? _viewport;
    private static MeshGeometry3D? _mesh;
    private static ImageBrush? _brush;
    private static OrthographicCamera? _camera;
    private static bool _ready;
    private static bool _busy;
    private static Int32Collection? _indices;

    public static void EnsureHost()
    {
        if (_ready) return;
        _ready = true;

        _brush = new ImageBrush { Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(_brush, BitmapScalingMode.HighQuality);

        _mesh = new MeshGeometry3D();
        _camera = new OrthographicCamera
        {
            Position = new Point3D(0, 0, 1),
            LookDirection = new Vector3D(0, 0, -1),
            UpDirection = new Vector3D(0, 1, 0),
            Width = 1        // 只设 Width：正交相机的高度按视口宽高比自动推导
        };

        var model = new GeometryModel3D
        {
            Geometry = _mesh,
            Material = new DiffuseMaterial(_brush),
            BackMaterial = new DiffuseMaterial(_brush)
        };

        var group = new Model3DGroup();
        group.Children.Add(model);
        // 关键：用环境光让纹理保持原色，不受光照方向影响
        group.Children.Add(new AmbientLight(Colors.White));

        _viewport = new Viewport3D { Camera = _camera, ClipToBounds = true };
        _viewport.Children.Add(new ModelVisual3D { Content = group });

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
            Content = _viewport
        };

        try
        {
            _win.Show();          // 预热，避免动画首帧卡一下
            _win.UpdateLayout();
            _win.Hide();
        }
        catch
        {
            // 预热失败不影响后续
        }
    }

    public static void Play(BitmapSource shot, Rect fromPx, Rect toPx, double dpiScale,
        double durationMs, double fromOpacity, double toOpacity, Action? completed)
    {
        try
        {
            PlayCore(shot, fromPx, toPx, dpiScale, durationMs, fromOpacity, toOpacity, completed);
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"fly3d ERROR {ex.GetType().Name}: {ex.Message}");
            Reset();
            completed?.Invoke();
        }
    }

    private static void PlayCore(BitmapSource shot, Rect fromPx, Rect toPx, double dpiScale,
        double durationMs, double fromOpacity, double toOpacity, Action? completed)
    {
        if (_busy) { completed?.Invoke(); return; }

        EnsureHost();
        if (_win == null || _viewport == null || _mesh == null || _brush == null || _camera == null)
        {
            completed?.Invoke();
            return;
        }

        var from = ToDip(fromPx, dpiScale);
        var to = ToDip(toPx, dpiScale);
        if (from.Width < 8 || from.Height < 8 || to.Width < 2 || to.Height < 2)
        {
            completed?.Invoke();
            return;
        }

        var union = Rect.Union(from, to);
        union.Inflate(12, 12);
        var w = union.Width;
        var h = union.Height;

        _busy = true;
        _brush.ImageSource = shot;

        // 网格拓扑只建一次：Rows 行、每行左右两个顶点
        if (_indices == null)
        {
            var idx = new Int32Collection(Rows * 6);
            for (var i = 0; i < Rows - 1; i++)
            {
                var b = i * 2;
                idx.Add(b); idx.Add(b + 1); idx.Add(b + 2);
                idx.Add(b + 1); idx.Add(b + 3); idx.Add(b + 2);
            }
            idx.Freeze();
            _indices = idx;
            _mesh.TriangleIndices = _indices;
        }

        // 相机对齐窗口：视口宽高 = 包围盒，世界坐标 (x, -y)
        _camera.Width = w;      // 视口宽高比 = w:h，所以垂直可见高度正好是 h
        _camera.Position = new Point3D(w / 2, -h / 2, 1);

        _win.Left = union.Left;
        _win.Top = union.Top;
        _win.Width = w;
        _win.Height = h;
        _win.UpdateLayout();
        _win.Show();

        var fromCenterX = from.Left + from.Width / 2;
        var toCenterX = to.Left + to.Width / 2;
        var sw = Stopwatch.StartNew();
        var frameCount = 0;
        EventHandler? tick = null;

        void Stop()
        {
            if (tick != null) CompositionTarget.Rendering -= tick;
            try { _win?.Hide(); } catch { }
            _busy = false;
        }

        tick = (_, _) =>
        {
            var t = Math.Min(1.0, sw.Elapsed.TotalMilliseconds / durationMs);
            var p = (float)t;

            var pos = new Point3DCollection(Rows * 2);
            var uv = new PointCollection(Rows * 2);

            for (var i = 0; i < Rows; i++)
            {
                var r = i / (float)(Rows - 1);
                var pr = Math.Clamp(p * (1 + Phase) - (1 - r) * Phase, 0f, 1f);
                var eMove = Smooth(pr);
                var eNarrow = Smooth(Math.Clamp(pr / NarrowEnd, 0f, 1f));

                var y = Lerp((float)(from.Top + r * from.Height), (float)(to.Top + to.Height / 2), eMove);
                var cx = Lerp((float)fromCenterX, (float)toCenterX, Smooth(eMove));
                var hw = Lerp((float)from.Width, (float)to.Width, eNarrow) * 0.5f;

                // 转成窗口内坐标 + 世界坐标 Y 取负
                var localY = -(y - union.Top);
                pos.Add(new Point3D(cx - hw - union.Left, localY, 0));
                pos.Add(new Point3D(cx + hw - union.Left, localY, 0));
                uv.Add(new Point(0, r));
                uv.Add(new Point(1, r));
            }

            pos.Freeze();
            uv.Freeze();
            _mesh.Positions = pos;
            _mesh.TextureCoordinates = uv;

            var op = fromOpacity + (toOpacity - fromOpacity) * Smooth(p);
            _viewport.Opacity = op;

            frameCount++;
            if (t >= 1)
            {
                RunLog.AppendFly($"fly3d: done frames={frameCount} rows={Rows}");
                Stop();
                completed?.Invoke();
            }
        };

        CompositionTarget.Rendering += tick;
    }

    private static void Reset()
    {
        _busy = false;
        try { _win?.Hide(); } catch { }
    }

    private static float Smooth(float t) => t * t * (3 - 2 * t);
    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    private static Rect ToDip(Rect px, double scale) =>
        new(px.Left / scale, px.Top / scale, px.Width / scale, px.Height / scale);
}
