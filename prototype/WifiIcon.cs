using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MacDockPrototype
{
    /// <summary>
    /// macOS 风格 WiFi 图标（纯矢量，任意尺寸都清晰）
    /// level: 0~3 = 亮起的弧条数（底部扇形始终亮）；-1 = 关闭（全暗 + 斜杠）
    /// </summary>
    public static class WifiIcon
    {
        // ====== 可调参数（设计坐标系 24 x 24）======
        private const double CX = 12, CY = 19.1;     // 扇形圆心
        private const double HalfAngle = 45;          // 扇形半角（度），想更宽就调大，如 50
        private const double BandThickness = 2.0;     // 弧条粗细
        private const double TipRadius = 3.6;         // 底部扇形半径
        private const double TipStroke = 1.2;         // 底部扇形描边（用来做圆角）
        private const double DimOpacity = 0.28;       // 未亮起部分的透明度
        private static readonly double[] BandRadius = { 6.9, 10.4, 13.9 };

        private static readonly Geometry Tip = BuildSector(TipRadius, HalfAngle);
        private static readonly Geometry[] Bands =
        {
            BuildArc(BandRadius[0], HalfAngle),
            BuildArc(BandRadius[1], HalfAngle),
            BuildArc(BandRadius[2], HalfAngle),
        };
        private static readonly Point SlashA = new Point(4.5, 3.5);
        private static readonly Point SlashB = new Point(20.5, 19.5);
        private static readonly Geometry SlashGap = BuildSlashGap();

        // ================= 对外接口 =================

        /// <summary>信号百分比 → 0~3 级</summary>
        public static int LevelFromPercent(int percent) =>
            percent >= 70 ? 3 : percent >= 45 ? 2 : percent >= 20 ? 1 : 0;

        /// <summary>直接画到你自己的 DrawingContext 里（DrawingVisual 场景用这个）</summary>
        public static void Draw(DrawingContext dc, Rect bounds, int level, Color color)
        {
            bool off = level < 0;
            Brush on = MakeBrush(color);
            Brush dim = MakeBrush(Color.FromArgb((byte)(color.A * DimOpacity), color.R, color.G, color.B));

            dc.PushTransform(Frozen(new TranslateTransform(bounds.X, bounds.Y)));
            dc.PushTransform(Frozen(new ScaleTransform(bounds.Width / 24.0, bounds.Height / 24.0)));

            // 透明底，保证 DrawingImage 的尺寸固定为 24x24，不会被内容裁小
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, 24, 24));

            if (off) dc.PushClip(SlashGap);   // 关闭状态：给斜杠让出一条缝

            // 底部扇形（描边 + 圆角连接 = 圆润的小扇面）
            Brush tipBrush = off ? dim : on;
            dc.DrawGeometry(tipBrush, MakePen(tipBrush, TipStroke, PenLineCap.Flat), Tip);

            // 三条弧
            for (int i = 0; i < Bands.Length; i++)
            {
                Brush b = (!off && i < level) ? on : dim;
                dc.DrawGeometry(null, MakePen(b, BandThickness, PenLineCap.Round), Bands[i]);
            }

            if (off)
            {
                dc.Pop();
                dc.DrawLine(MakePen(on, 2.0, PenLineCap.Round), SlashA, SlashB);
            }

            dc.Pop();
            dc.Pop();
        }

        /// <summary>生成 DrawingImage，直接赋给 Image.Source</summary>
        public static DrawingImage CreateImage(int level, Color color)
        {
            var group = new DrawingGroup();
            using (var dc = group.Open())
                Draw(dc, new Rect(0, 0, 24, 24), level, color);
            if (group.CanFreeze) group.Freeze();
            var img = new DrawingImage(group);
            if (img.CanFreeze) img.Freeze();
            return img;
        }

        /// <summary>渲染成位图（你现在用 RenderTargetBitmap 的话用这个）</summary>
        public static BitmapSource Render(int level, Color color, double size, double dpiScale = 1.0)
        {
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
                Draw(dc, new Rect(0, 0, size, size), level, color);

            int px = (int)Math.Ceiling(size * dpiScale);
            var rtb = new RenderTargetBitmap(px, px, 96 * dpiScale, 96 * dpiScale, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            return rtb;
        }

        // ================= 几何构造 =================

        // 角度：0° = 正上方，负数向左，正数向右
        private static Point Pt(double r, double angleDeg)
        {
            double a = (angleDeg - 90) * Math.PI / 180.0;
            return new Point(CX + r * Math.Cos(a), CY + r * Math.Sin(a));
        }

        private static Geometry BuildArc(double r, double half)
        {
            var g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(Pt(r, -half), false, false);
                c.ArcTo(Pt(r, half), new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
            }
            g.Freeze();
            return g;
        }

        private static Geometry BuildSector(double r, double half)
        {
            var g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(new Point(CX, CY), true, true);
                c.LineTo(Pt(r, -half), true, true);
                c.ArcTo(Pt(r, half), new Size(r, r), 0, false, SweepDirection.Clockwise, true, true);
            }
            g.Freeze();
            return g;
        }

        private static Geometry BuildSlashGap()
        {
            var line = new LineGeometry(SlashA, SlashB);
            var widened = line.GetWidenedPathGeometry(
                new Pen(Brushes.Black, 4.4) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
            widened.Freeze();
            var rect = new RectangleGeometry(new Rect(0, 0, 24, 24));
            rect.Freeze();
            var clip = new CombinedGeometry(GeometryCombineMode.Exclude, rect, widened);
            clip.Freeze();
            return clip;
        }

        // ================= 小工具 =================

        private static Brush MakeBrush(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        private static Pen MakePen(Brush b, double thickness, PenLineCap cap)
        {
            var p = new Pen(b, thickness)
            {
                StartLineCap = cap,
                EndLineCap = cap,
                LineJoin = PenLineJoin.Round
            };
            p.Freeze();
            return p;
        }

        private static T Frozen<T>(T f) where T : Freezable
        {
            f.Freeze();
            return f;
        }
    }
}
