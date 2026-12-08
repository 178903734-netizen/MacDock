using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using WRect = System.Windows.Rect;

namespace MacDockPrototype;

/// <summary>
/// 切桌面用的"盖子"素材：后台每隔 1 秒用 GDI BitBlt 抓一张整屏，
/// 切换瞬间把"切换之前就抓完的那一帧"交给调度器，盖在新桌面上。
///
/// 为什么必须在切换之前备好（2026-12-08 探针实测）：
///   · 新桌面的窗口在旧桌面被遮蔽后 10–20ms 就解除遮蔽，并按它们原来的位置画出来；
///     切换之后才抓的屏里已经有它们了 —— 盖上去等于把"新窗口在旧位置"那一帧定住。
///   · 系统的切换动画持续约 670ms：旧桌面约 200ms 内滑出，新桌面窗口约 150ms 起从另一侧滑入。
///     盖子把这段动画和我们自己的挪窗口全部藏在下面，新布局摆好后一次滑走淡出。
///
/// GDI 抓不到 DComp 图层：缩略图卡片由调度器用自己手里的纹理补画在盖子上面。
/// 顶栏和 Dock（分层窗口 / 实测连图标都抓得到）本来就在快照里，不用另外处理。
/// </summary>
internal sealed class StageCover : IDisposable
{
    /// <summary>
    /// 两次抓屏的间隔（毫秒）。整屏 BitBlt 在本机实测 78ms（4K），每 200ms 抓一次等于常驻吃掉近四成单核，
    /// 所以放到 1 秒一次：盖子是一张"切换前那一帧"，旧 1 秒肉眼看不出差别。
    /// </summary>
    private const int IntervalMs = 1000;

    private readonly int _x, _y, _w, _h;
    private readonly IntPtr[] _dc = new IntPtr[2];
    private readonly IntPtr[] _dib = new IntPtr[2];
    private readonly IntPtr[] _bits = new IntPtr[2];

    private int _cur;                  // 正在写的缓冲
    private volatile int _last = -1;   // 最近完成的一帧（-1 = 还没抓到过）
    private volatile bool _paused;      // 有人拿着"最近完成的那一帧"：暂停抓屏，别把它覆盖了
    private volatile bool _stop;
    private long _lastCostMs;
    private Thread? _thread;

    /// <summary>盖子盖住的屏幕矩形（物理像素）。</summary>
    public WRect Region => new(_x, _y, _w, _h);

    /// <summary>最近一次抓屏耗时（毫秒）：诊断用，切换时写进日志。</summary>
    public long LastCostMs => Interlocked.Read(ref _lastCostMs);

    public StageCover(WRect region)
    {
        _x = (int)Math.Round(region.Left);
        _y = (int)Math.Round(region.Top);
        _w = Math.Max(16, (int)Math.Round(region.Width));
        _h = Math.Max(16, (int)Math.Round(region.Height));
    }

    public void Start()
    {
        if (_thread != null) return;
        try
        {
            var screen = Native.GetDC(IntPtr.Zero);
            if (screen == IntPtr.Zero) return;
            for (var i = 0; i < 2; i++)
            {
                _dc[i] = Native.CreateCompatibleDC(screen);
                var bmi = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = _w,
                    biHeight = -_h,          // 负数 = 自上而下：第 0 行就是屏幕最上面一行
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0,
                };
                _dib[i] = CreateDIBSection(_dc[i], ref bmi, 0, out _bits[i], IntPtr.Zero, 0);
                if (_dc[i] == IntPtr.Zero || _dib[i] == IntPtr.Zero || _bits[i] == IntPtr.Zero)
                {
                    Native.ReleaseDC(IntPtr.Zero, screen);
                    RunLog.AppendFly("stage: cover snapshot unavailable (no DIB)");
                    Free();
                    return;
                }
                Native.SelectObject(_dc[i], _dib[i]);
            }
            Native.ReleaseDC(IntPtr.Zero, screen);
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("stage: cover snapshot init failed " + ex.Message);
            Free();
            return;
        }

        _thread = new Thread(Loop)
        {
            IsBackground = true,
            Name = "stage-cover-capture",
            Priority = ThreadPriority.BelowNormal,
        };
        _thread.Start();
    }

    private void Loop()
    {
        while (!_stop)
        {
            if (_paused) { Thread.Sleep(15); continue; }
            var t0 = Environment.TickCount64;
            try
            {
                var screen = Native.GetDC(IntPtr.Zero);
                if (screen != IntPtr.Zero)
                {
                    Native.BitBlt(_dc[_cur], 0, 0, _w, _h, screen, _x, _y, Native.SRCCOPY);
                    Native.ReleaseDC(IntPtr.Zero, screen);
                    // 抓屏期间如果已经被叫停（切换已经开始），这一帧可能一半旧桌面一半新桌面，不算数
                    if (!_paused) { _last = _cur; _cur ^= 1; }
                }
            }
            catch { /* 抓屏失败就等下一轮 */ }
            Interlocked.Exchange(ref _lastCostMs, Environment.TickCount64 - t0);
            var rest = (int)(IntervalMs - (Environment.TickCount64 - t0));
            if (rest > 0) Thread.Sleep(rest);
        }
    }

    /// <summary>
    /// 拿走"最近完成的那一帧"并暂停抓屏（保证这块内存不会被覆盖）。
    /// 拿到的帧一定是在调用之前就抓完的 —— 切换瞬间新桌面的窗口已经上屏，之后抓的帧不能用。
    /// 用完调 <see cref="Release"/>。还没抓到过任何一帧时返回 false。
    /// </summary>
    public bool TryTake(out IntPtr bits, out int w, out int h)
    {
        _paused = true;                   // 先停：保证拿到的这块内存不会被覆写
        var idx = _last;
        if (idx < 0)
        {
            // 还没抓到过任何一帧：必须把抓屏放开，否则一次失败就永久停摆、盖子静默失效
            _paused = false;
            bits = IntPtr.Zero;
            w = h = 0;
            return false;
        }
        bits = _bits[idx];
        w = _w;
        h = _h;
        return true;
    }

    /// <summary>是否已经抓到过至少一帧（= 盖子现在能用）。</summary>
    public bool HasFrame => _last >= 0;

    public void Release() => _paused = false;

    public void Dispose()
    {
        _stop = true;
        try { _thread?.Join(500); } catch { }
        _thread = null;
        Free();
    }

    private void Free()
    {
        for (var i = 0; i < 2; i++)
        {
            try { if (_dib[i] != IntPtr.Zero) Native.DeleteObject(_dib[i]); } catch { }
            try { if (_dc[i] != IntPtr.Zero) Native.DeleteDC(_dc[i]); } catch { }
            _dib[i] = _dc[i] = _bits[i] = IntPtr.Zero;
        }
        _last = -1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER bmi, uint usage,
        out IntPtr bits, IntPtr hSection, uint offset);
}
