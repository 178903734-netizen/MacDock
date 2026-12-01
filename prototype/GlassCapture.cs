using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MacDockPrototype;

/// <summary>
/// 给「毛玻璃面板」抓一张屏幕底图并模糊。
///
/// WPF 的 AllowsTransparency=true 窗口拿不到 DWM 的系统模糊（分层窗口 + acrylic 互相冲突），
/// 所以和启动台（<see cref="LaunchpadWindow"/>）走同一条路：StretchBlt 一次缩到 1/6 → 三次 box blur。
/// 面板只有几百像素宽，实测几毫秒，可以放在弹出路径上同步执行。
/// </summary>
internal static class GlassCapture
{
    /// <summary>最近一次抓屏各阶段耗时，写日志用。</summary>
    public static string LastStages { get; private set; } = "-";

    /// <summary>抓屏幕矩形（物理像素）→ 模糊图。失败返回 null（调用方回退成纯色玻璃）。</summary>
    public static ImageSource? CaptureBlurred(int x, int y, int w, int h, int factor = 6)
    {
        if (w <= 0 || h <= 0) return null;
        var dw = Math.Max(16, w / factor);
        var dh = Math.Max(16, h / factor);

        var screen = Native.GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) return null;
        var mem = Native.CreateCompatibleDC(screen);
        var bmp = Native.CreateCompatibleBitmap(screen, dw, dh);
        if (bmp == IntPtr.Zero)
        {
            Native.DeleteDC(mem);
            Native.ReleaseDC(IntPtr.Zero, screen);
            return null;
        }

        var old = Native.SelectObject(mem, bmp);
        try
        {
            var stages = Stopwatch.StartNew();
            Native.SetStretchBltMode(mem, Native.COLORONCOLOR);
            // 先缩到 1/6 再抓，传输量从 4K 的 33MB 降到 ~0.9MB
            if (!Native.StretchBlt(mem, 0, 0, dw, dh, screen, x, y, w, h, Native.SRCCOPY | 0x40000000))
                return null;
            var tStretch = stages.ElapsedMilliseconds;
            stages.Restart();

            var src = Imaging.CreateBitmapSourceFromHBitmap(bmp, IntPtr.Zero, Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            var tWrap = stages.ElapsedMilliseconds;
            stages.Restart();

            var result = Blur(src);
            LastStages = $"stretch={tStretch}ms wrap={tWrap}ms blur={stages.ElapsedMilliseconds}ms";
            return result;
        }
        catch
        {
            return null;
        }
        finally
        {
            Native.SelectObject(mem, old);
            Native.DeleteObject(bmp);
            Native.DeleteDC(mem);
            Native.ReleaseDC(IntPtr.Zero, screen);
        }
    }

    static ImageSource? Blur(BitmapSource src)
    {
        var w = src.PixelWidth;
        var h = src.PixelHeight;
        var conv = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
        conv.Freeze();

        var stride = w * 4;
        var px = new byte[stride * h];
        conv.CopyPixels(px, stride, 0);

        // 三次 box blur 近似高斯：玻璃要"糊"但不出现方块
        BoxBlur(px, w, h, 3);
        BoxBlur(px, w, h, 3);
        BoxBlur(px, w, h, 3);

        var output = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, stride);
        output.Freeze();
        return output;
    }

    static void BoxBlur(byte[] px, int w, int h, int r)
    {
        var tmp = new byte[px.Length];
        var div = 2 * r + 1;
        for (var y = 0; y < h; y++)                                  // 横向滑动窗口
        {
            var row = y * w * 4;
            for (var c = 0; c < 4; c++)
            {
                var sum = 0;
                for (var i = -r; i <= r; i++) sum += px[row + Math.Clamp(i, 0, w - 1) * 4 + c];
                for (var x = 0; x < w; x++)
                {
                    tmp[row + x * 4 + c] = (byte)(sum / div);
                    var add = Math.Clamp(x + r + 1, 0, w - 1);
                    var sub = Math.Clamp(x - r, 0, w - 1);
                    sum += px[row + add * 4 + c] - px[row + sub * 4 + c];
                }
            }
        }

        for (var x = 0; x < w; x++)                                  // 纵向
        {
            var col = x * 4;
            for (var c = 0; c < 4; c++)
            {
                var sum = 0;
                for (var i = -r; i <= r; i++) sum += tmp[Math.Clamp(i, 0, h - 1) * w * 4 + col + c];
                for (var y = 0; y < h; y++)
                {
                    px[y * w * 4 + col + c] = (byte)(sum / div);
                    var add = Math.Clamp(y + r + 1, 0, h - 1);
                    var sub = Math.Clamp(y - r, 0, h - 1);
                    sum += tmp[add * w * 4 + col + c] - tmp[sub * w * 4 + col + c];
                }
            }
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern uint GetDpiForWindow(IntPtr hwnd);

    /// <summary>窗口所在显示器的 DPI 缩放（DIP → 物理像素要用它）。</summary>
    public static double DpiScale(Window w)
    {
        var dpi = VisualTreeHelper.GetDpi(w).DpiScaleX;
        if (dpi > 0.1) return dpi;
        var hwnd = new WindowInteropHelper(w).EnsureHandle();
        dpi = GetDpiForWindow(hwnd) / 96.0;
        return dpi > 0.1 ? dpi : 1;
    }
}
