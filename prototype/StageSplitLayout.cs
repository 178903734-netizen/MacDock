using Rect = System.Windows.Rect;
using Size = System.Windows.Size;

namespace MacDockPrototype;

// 保存比例，不保存像素。顺序独立于应用组的成员定义和侧栏图标顺序。
internal sealed class SplitOptions
{
    public double X { get; set; } = .5;
    public double Y { get; set; } = .5;
    public double Second { get; set; } = 2d / 3;
    public bool Mirror { get; set; }
    public bool Alternate { get; set; }
    public List<string> Order { get; set; } = new();

    public void Reset(int count, bool alternate = false)
    {
        Alternate = alternate;
        Mirror = false;
        X = count == 3 && alternate ? 1d / 3 : count == 2 || count == 4 && !alternate ? .5 : .58;
        Y = count == 4 && alternate ? 1d / 3 : .5;
        Second = 2d / 3;
    }
}

internal enum SplitAxis { X, Y, Both, SecondX, SecondY }
internal readonly record struct SplitBar(SplitAxis Axis, Rect Bounds);

/// <summary>所有边界按物理像素对齐，真窗口、分隔条和标题栏拖放共用这些矩形。</summary>
internal sealed class StageSplitLayout
{
    public List<Rect> Cells { get; } = new();
    public List<SplitBar> Bars { get; } = new();
    public static double Snap(double ratio, double length, double dpi)
    {
        double nearest = ratio < 5d / 12 ? 1d / 3 : ratio > 7d / 12 ? 2d / 3 : .5;
        return Math.Abs(ratio - nearest) * length <= 10 * dpi ? nearest : ratio;
    }

    public StageSplitLayout(Rect area, double dpi, SplitOptions p, IReadOnlyList<Size> minimum)
    {
        int n = minimum.Count;
        double l = Math.Round(area.Left), r = Math.Round(area.Right);
        double t = Math.Round(area.Top), b = Math.Round(area.Bottom);
        double width = r - l, height = b - t;
        double gap = Math.Min(Math.Round(12 * dpi), Math.Floor(Math.Min(width, height) / 10));
        double half = gap / 2;
        if (n < 2) { if (n == 1) Cells.Add(area); return; }

        // 空间不足时按比例分摊，实际可缩小到的尺寸最终由应用决定。
        static double Cut(double length, double ratio, double before, double after)
        {
            if (!double.IsFinite(ratio)) ratio = .5;
            if (before + after > length) return length * before / (before + after);
            return Math.Clamp(length * ratio, before, length - after);
        }
        double W(int i) => Math.Max(224 * dpi, minimum[i].Width);
        double H(int i) => Math.Max(132 * dpi, minimum[i].Height);
        void Cell(double x, double y, double right, double bottom) =>
            Cells.Add(new Rect(x, y, Math.Max(1, right - x), Math.Max(1, bottom - y)));
        void V(double x, SplitAxis axis = SplitAxis.X) => Bars.Add(new(axis, new Rect(x, t, gap, height)));
        void Horizontal(double x, double y, double w, SplitAxis axis = SplitAxis.Y) =>
            Bars.Add(new(axis, new Rect(x, y, w, gap)));

        // 三等分的两个拖点独立移动。先限制最外侧，再限制中间一格。
        (double, double) Thirds(double length, double value, double a, double mid, double end)
        {
            double space = length - gap * 2;
            double k = Math.Min(1, space / (a + mid + end));
            a *= k; mid *= k; end *= k;
            var second = Cut(length, p.Second, a + mid + 3 * half, end + half);
            var first = Cut(length, value, a + half, length - second + mid + gap);
            return (Math.Round(first - half), Math.Round(second - half));
        }
        if (n == 3 && p.Alternate)
        {
            var (a, c) = Thirds(width, p.X, W(0), W(1), W(2));
            Cell(l, t, l + a, b); Cell(l + a + gap, t, l + c, b); Cell(l + c + gap, t, r, b);
            V(l + a); V(l + c, SplitAxis.SecondX);
            return;
        }

        bool grid = n == 4 && !p.Alternate;
        bool mirror = p.Mirror && !grid;
        double primary = grid ? Math.Max(W(0), W(2)) : W(0);
        double aux = grid ? Math.Max(W(1), W(3)) : Enumerable.Range(1, n - 1).Max(W);
        double x = l + Math.Round(Cut(width, p.X, (mirror ? aux : primary) + half,
            (mirror ? primary : aux) + half) - half);
        V(x);
        if (grid)
        {
            double y = t + Math.Round(Cut(height, p.Y, Math.Max(H(0), H(1)) + half,
                Math.Max(H(2), H(3)) + half) - half);
            Cell(l, t, x, y); Cell(x + gap, t, r, y);
            Cell(l, y + gap, x, b); Cell(x + gap, y + gap, r, b);
            Horizontal(l, y, width);
            Bars.Add(new(SplitAxis.Both, new Rect(x - half, y - half, gap * 2, gap * 2)));
            return;
        }
        double left = mirror ? l : x + gap, right = mirror ? x : r;
        Cell(mirror ? x + gap : l, t, mirror ? r : x, b);
        if (n == 2) Cell(left, t, right, b);
        else if (n == 3)
        {
            double y = t + Math.Round(Cut(height, p.Y, H(1) + half, H(2) + half) - half);
            Cell(left, t, right, y); Cell(left, y + gap, right, b);
            Horizontal(left, y, right - left);
        }
        else if (n == 4)
        {
            var (a, c) = Thirds(height, p.Y, H(1), H(2), H(3));
            Cell(left, t, right, t + a); Cell(left, t + a + gap, right, t + c);
            Cell(left, t + c + gap, right, b);
            Horizontal(left, t + a, right - left);
            Horizontal(left, t + c, right - left, SplitAxis.SecondY);
        }
        else
        {
            // 五窗以上保留主窗口。副窗太多时错开标题栏，避免压成无法使用的细条。
            double step = (height + gap) / (n - 1);
            bool cascade = step - gap < 160 * dpi;
            if (cascade) step = Math.Min(36 * dpi, height * .55 / (n - 2));
            for (int i = 0; i < n - 1; i++)
                Cell(left, t + Math.Round(step * i), right, cascade ? b : t + Math.Round(step * (i + 1)) - gap);
        }
    }
}
