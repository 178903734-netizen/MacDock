using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace MacDockPrototype;

/// <summary>
/// 屏蔽 Windows 自己的通知横幅，只留 MacDock 的横幅。
///
/// 做法：把 HKCU\...\Notifications\Settings\&lt;AUMID&gt; 下的 ShowBanner 设成 0
/// （等价于「设置 → 通知 → 某应用 → 显示通知横幅」关掉）。通知仍然进通知中心，
/// UserNotificationListener 照样读得到，MacDock 的横幅靠的就是它。
/// 不碰全局「获取通知」开关 —— 那个一关通知根本不投递，MacDock 也就读不到了。
///
/// 安全：
///   · 每个应用的原值先记进 banner.json 再改；关闭开关 / 正常退出 / 守护进程都会按它还原；
///   · 默认关闭（没有 banner.json 或 Enabled=false 时一个注册表值都不动）；
///   · 新应用第一次发通知时它的注册表项才会出现，只能在下一次 <see cref="Sync"/> 补上，
///     所以每个新应用的第一条通知，Windows 横幅仍可能弹一次。
/// </summary>
internal static class BannerSuppressor
{
    const string Root = @"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings";
    const string ValueName = "ShowBanner";
    /// <summary>Saved 里表示"原来没有这个值"。</summary>
    const int Absent = -1;

    sealed class State
    {
        public bool Enabled { get; set; }
        public Dictionary<string, int> Saved { get; set; } = new();
    }

    static readonly object Gate = new();
    static State _st = Load();

    static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MacDockPrototype", "banner.json");

    public static bool Enabled { get { lock (Gate) return _st.Enabled; } }

    static State Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<State>(File.ReadAllText(FilePath)) ?? new State();
        }
        catch { /* 配置损坏就当没有：不改任何东西 */ }
        return new State();
    }

    static void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(_st, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { RunLog.AppendFly("banner: save failed " + ex.Message); }
    }

    /// <summary>MacDock 自己不走系统 toast，不需要动它；其余全部接管。</summary>
    static bool ShouldManage(string aumid) =>
        !aumid.StartsWith("MacDockPrototype", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 开 / 关。开：立即对所有已知应用生效；关：全部还原。返回受影响的应用数。
    /// 写失败的应用不计入，也不进 Saved（不会有"改了又没记原值"的半成品）。
    /// </summary>
    public static int SetEnabled(bool on)
    {
        lock (Gate)
        {
            _st.Enabled = on;
            var n = on ? SyncLocked() : RestoreLocked();
            Save();
            RunLog.AppendFly($"banner: set enabled={on} affected={n}");
            return n;
        }
    }

    /// <summary>开着的时候补上新出现的应用（新通知到来、定时器里都会调）。关着时什么都不做。</summary>
    public static int Sync()
    {
        lock (Gate)
        {
            if (!_st.Enabled) return 0;
            var n = SyncLocked();
            if (n > 0) Save();
            return n;
        }
    }

    /// <summary>退出时调用：把注册表还原，但保留 Enabled，下次启动再接管。</summary>
    public static void RestoreAll()
    {
        lock (Gate)
        {
            var n = RestoreLocked();
            if (n > 0) Save();
            RunLog.AppendFly($"banner: restore on exit restored={n}");
        }
    }

    /// <summary>守护进程用：主进程被强杀 / 崩溃时按磁盘上的记录还原。</summary>
    public static void RestoreFromDisk()
    {
        lock (Gate)
        {
            _st = Load();
            var n = RestoreLocked();
            if (n > 0) Save();
            RunLog.AppendFly($"banner: guard restore restored={n}");
        }
    }

    /// <summary>返回 name → 当前 ShowBanner（-1 = 无值），仅测试 / 诊断用。</summary>
    internal static Dictionary<string, int> Snapshot()
    {
        var r = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(Root);
            if (root == null) return r;
            foreach (var name in root.GetSubKeyNames())
            {
                using var k = root.OpenSubKey(name);
                r[name] = k?.GetValue(ValueName) is int v ? v : Absent;
            }
        }
        catch { }
        return r;
    }

    static int SyncLocked()
    {
        var changed = 0;
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(Root);
            if (root == null) return 0;
            foreach (var name in root.GetSubKeyNames())
            {
                if (!ShouldManage(name)) continue;
                try
                {
                    int cur;
                    using (var ro = root.OpenSubKey(name))
                        cur = ro?.GetValue(ValueName) is int v ? v : Absent;
                    if (cur == 0) continue;                       // 已经是关的（本来就关 / 之前已处理）

                    using var rw = root.OpenSubKey(name, writable: true);
                    if (rw == null) continue;
                    // 原值只记一次：重复 Sync 不能把"我们改过的 0"当成原值记下来
                    if (!_st.Saved.ContainsKey(name)) _st.Saved[name] = cur;
                    rw.SetValue(ValueName, 0, RegistryValueKind.DWord);
                    changed++;
                }
                catch (Exception ex)
                {
                    _st.Saved.Remove(name);
                    RunLog.AppendFly($"banner: skip {name} {ex.GetType().Name}");
                }
            }
        }
        catch (Exception ex) { RunLog.AppendFly("banner: sync failed " + ex.Message); }
        return changed;
    }

    static int RestoreLocked()
    {
        var restored = 0;
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(Root);
            if (root != null)
            {
                foreach (var (name, orig) in _st.Saved.ToList())
                {
                    try
                    {
                        using var rw = root.OpenSubKey(name, writable: true);
                        if (rw == null) { _st.Saved.Remove(name); continue; }   // 应用的项已被系统删掉，没东西可还原
                        if (orig == Absent) rw.DeleteValue(ValueName, throwOnMissingValue: false);
                        else rw.SetValue(ValueName, orig, RegistryValueKind.DWord);
                        _st.Saved.Remove(name);
                        restored++;
                    }
                    catch (Exception ex)
                    {
                        // 还原失败的留在 Saved 里，下次启动 / 守护还会再试
                        RunLog.AppendFly($"banner: restore failed {name} {ex.GetType().Name}");
                    }
                }
            }
        }
        catch (Exception ex) { RunLog.AppendFly("banner: restore failed " + ex.Message); }
        return restored;
    }
}
