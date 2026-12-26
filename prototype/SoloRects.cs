using System.IO;
using System.Text.Json;
using WRect = System.Windows.Rect;

namespace MacDockPrototype;

/// <summary>
/// 窗口「单独打开时的位置」存档（solo-rects.json，按 exe 路径存，物理像素）。
///
/// 背景（12-23）：SoloPx 原来只挂在内存的 Win 对象上，窗口对象被丢弃重建
/// （关主窗口进托盘被 Tick 撤跟踪、抓图失败丢弃、关开台前调度、MacDock 重启）后，
/// 新 Win 拿「发现那一刻的当前矩形」当 SoloPx —— 窗口若正在应用组里并排，
/// 那就是组里那栏的 tile 矩形，于是单独打开也被摆回组里的位置；用户手动拉到
/// 中间的单独位置同理丢失。这里给 SoloPx 一个落盘的家：记账时写、Win 创建时
/// 优先读，文件损坏就当没有存档。
///
/// 矩形是物理像素、与当时的显示器/DPI 绑定；用时由 KeepInside 钳进当前舞台，
/// 分辨率变化后最多是位置略偏，不会飞出屏幕。
/// </summary>
internal static class SoloRects
{
    private sealed class Entry
    {
        public double Left { get; set; }
        public double Top { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
    }

    private static readonly Dictionary<string, Entry> _rects = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object _lock = new();
    private static bool _loaded;

    /// <summary>有未落盘的记账（Tick 巡检负责节流写，关台前调度时强制写）。</summary>
    public static bool Dirty { get; private set; }

    private static string FilePath => Path.Combine(AppSettings.DataDir, "solo-rects.json");

    public static void Load()
    {
        lock (_lock)
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                if (File.Exists(FilePath))
                {
                    var cfg = JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(FilePath));
                    if (cfg != null)
                        foreach (var (k, v) in cfg)
                            if (v != null && v.Width >= 16 && v.Height >= 16) _rects[k] = v;
                }
            }
            catch { /* 配置损坏就当没有存档，不让台前调度起不来 */ }
        }
    }

    public static WRect? Get(string? exe)
    {
        if (string.IsNullOrEmpty(exe)) return null;
        Load();
        lock (_lock)
            return _rects.TryGetValue(exe, out var e) ? new WRect(e.Left, e.Top, e.Width, e.Height) : null;
    }

    /// <summary>记一笔（只改内存、置 Dirty，落盘交给节流点）。条目数设上限，防文件无限长。</summary>
    public static void Set(string exe, WRect rect)
    {
        if (string.IsNullOrEmpty(exe) || rect.Width < 16 || rect.Height < 16) return;
        Load();
        lock (_lock)
        {
            if (_rects.Count >= 512 && !_rects.ContainsKey(exe)) _rects.Clear();
            _rects[exe] = new Entry
            {
                Left = rect.Left, Top = rect.Top, Width = rect.Width, Height = rect.Height,
            };
            Dirty = true;
        }
    }

    public static void Save()
    {
        lock (_lock)
        {
            if (!Dirty) return;
            try
            {
                Directory.CreateDirectory(AppSettings.DataDir);
                File.WriteAllText(FilePath,
                    JsonSerializer.Serialize(_rects, new JsonSerializerOptions { WriteIndented = true }));
                Dirty = false;
            }
            catch { /* 写盘失败不影响本次运行，下次记账再试 */ }
        }
    }
}
