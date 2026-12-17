using System.Windows;
using System.Windows.Media;

namespace MacDockPrototype;

internal static class IslandLandscape
{
    // Draw once in device-independent coordinates. The sky bleeds into the shell.
    internal static readonly DrawingBrush Dusk = Create();
    static DrawingBrush Create()
    {
        var group = new DrawingGroup();
        using (var d = group.Open())
        {
            static Color C(string hex) => (Color)ColorConverter.ConvertFromString("#" + hex);
            static SolidColorBrush B(string hex) => new(C(hex));
            static LinearGradientBrush Fade(double angle, params string[] stops)
            {
                var g = new LinearGradientBrush { StartPoint = new(), EndPoint = angle == 0 ? new(1, 0) : new(0, 1) };
                for (int i = 0; i < stops.Length; i++) g.GradientStops.Add(new(C(stops[i]), i / (stops.Length - 1d)));
                return g;
            }
            d.DrawRectangle(Fade(90, "171935", "484380", "C67F9E", "FFC98A"), null, new Rect(0, 0, 352, 75));
            var rand = new Random(371);
            for (int i = 0; i < 58; i++)
            {
                double r = .22 + rand.NextDouble() * .59;
                d.DrawEllipse(B(i % 3 == 0 ? "D3FFF8ED" : "77FFEDEA"), null, new Point(84 + rand.NextDouble() * 265, rand.NextDouble() * 43), r, r);
            }
            var sun = new Point(257, 52);
            d.DrawEllipse(new RadialGradientBrush(C("EEFFB970"), C("00FF9370")), null, sun, 95, 53);
            d.DrawEllipse(Fade(90, "FFFBD9", "FFD090", "FF9372"), null, sun, 17, 17);
            void Ridge(string color, string data) => d.DrawGeometry(B(color), null, Geometry.Parse(data));
            Ridge("805883", "M0 80 L0 52 120 38 165 45 186 40 201 46 215 48 227 54 238 56 247 61 270 60 285 51 295 50 311 39 319 42 352 29 V82Z");
            Ridge("4E406D", "M0 80 L0 42 146 45 169 50 184 46 195 50 201 50 210 55 222 58 235 64 268 64 292 54 297 54 326 40 332 41 352 31 V82Z");
            Ridge("27294E", "M0 80 L0 36 148 43 178 54 186 53 201 58 213 59 223 64 244 67 264 67 286 63 299 58 310 56 321 51 328 52 352 43 V82Z");
            d.DrawRectangle(Fade(90, "D98896", "77618C", "18192D"), null, new Rect(0, 67, 352, 32));
            for (int i = 0; i < 53; i++)
            {
                var y = 67 + rand.NextDouble() * 20;
                var x = 257 + (rand.NextDouble() - .5) * (y - 56) * 1.4;
                d.DrawRectangle(B(i % 2 == 0 ? "70FFC488" : "80FFE7AE"), null,
                    new Rect(x - 6, y, 1 + rand.NextDouble() * 12, .35 + rand.NextDouble() * .55));
            }
            Ridge("121528", "M0 103 L0 50 133 49 174 60 188 61 192 64 202 65 214 69 201 70 212 72 224 73 239 80 205 85 278 86 307 79 288 77 301 74 282 71 303 67 315 62 322 62 343 52 352 51 V103Z");
            for (int i = 0; i < 75; i++)
            {
                double x = 308 + rand.NextDouble() * 44, y = 70 - (x - 308) * .37, h = (x - 303) * .35 * rand.NextDouble();
                var tree = new StreamGeometry();
                using (var c = tree.Open())
                {
                    c.BeginFigure(new Point(x - h * .19, y), true, true);
                    c.LineTo(new Point(x, y - h), true, false);
                    c.LineTo(new Point(x + h * .19, y), true, false);
                }
                d.DrawGeometry(B("121528"), null, tree);
            }
            d.DrawRectangle(Fade(0, "FF0A0B12", "FB0D0E19", "950D0E19", "000D0E19", "000D0E19"), null, new Rect(0, 0, 352, 103));
            d.DrawRectangle(Fade(90, "000C0D13", "940C0D13", "FF0C0D13"), null, new Rect(0, 72, 352, 31));
        }
        var brush = new DrawingBrush(group) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, 352, 103) };
        brush.Freeze();
        return brush;
    }
}
