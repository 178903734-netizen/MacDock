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

    static string FilePath => Path.Combine(AppSettings.DataDir, "banner.json");

    public static bool Enabled { get { lock (Gate) return _st.Enabled; } }

    static bool _loadFailed;
    public static bool PendingRestore { get { lock (Gate) return _loadFailed || (!_st.Enabled && _st.Saved.Count != 0); } }

    static State Load()
    {
        _loadFailed = false;
        try
        {
            var state = JsonSerializer.Deserialize<State>(File.ReadAllText(FilePath));
            return state?.Saved != null ? state : throw new InvalidDataException();
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex)
        {
            _loadFailed = true;
            RunLog.AppendFly("banner: invalid recovery data " + ex.GetType().Name);
        }
        return new State();
    }

    static bool Save()
    {
        if (_loadFailed) return false;
        string tmp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, _st);
                stream.Flush(true);
            }
            File.Move(tmp, FilePath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("banner: save failed " + ex.Message);
            return false;
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    /// <summary>MacDock 自己不走系统 toast，不需要动它；其余全部接管。</summary>
    static bool ShouldManage(string aumid) =>
        !aumid.StartsWith("MacDockPrototype", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 开 / 关。开：立即对所有已知应用生效；关：全部还原。返回受影响的应用数。
    /// 开启前必须能够保存恢复信息，关闭时优先恢复系统值。
    /// </summary>
    public static int SetEnabled(bool on)
    {
        lock (Gate)
        {
            _st.Enabled = on;
            if (on && !Save()) { _st.Enabled = false; return 0; }
            var n = on ? SyncLocked() : RestoreLocked();
            if (!on) Save();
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
            return SyncLocked();
        }
    }

    /// <summary>退出时调用：把注册表还原，但保留 Enabled，下次启动再接管。</summary>
    public static void RestoreAll()
    {
        lock (Gate)
        {
            if (_st.Saved.Count == 0) return;
            var n = RestoreLocked();
            Save();
            RunLog.AppendFly($"banner: restored={n}");
        }
    }

    /// <summary>守护进程用：主进程被强杀 / 崩溃时按磁盘上的记录还原。</summary>
    public static void RestoreFromDisk()
    {
        lock (Gate)
        {
            _st = Load();
            var n = RestoreLocked();
            if (n > 0 || _st.Saved.Count == 0 && File.Exists(FilePath)) Save();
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
            var plan = new Dictionary<string, int>();
            foreach (var name in root.GetSubKeyNames())
            {
                if (!ShouldManage(name)) continue;
                try
                {
                    using var ro = root.OpenSubKey(name);
                    if (ro == null) continue;
                    var raw = ro.GetValue(ValueName);
                    if (raw != null && raw is not int) continue;
                    var current = raw is int v ? v : Absent;
                    if (current != 0) plan[name] = current;
                }
                catch (Exception ex) { RunLog.AppendFly("banner: read " + ex.GetType().Name); }
            }
            if (plan.Count == 0) return 0;

            // 一批原值全部落盘后才能开始改注册表，进程中断时守护进程有完整恢复信息。
            var previous = _st.Saved;
            _st.Saved = new Dictionary<string, int>(previous);
            foreach (var (name, value) in plan) _st.Saved[name] = value;
            if (!Save())
            {
                _st.Saved = previous;
                _st.Enabled = false;
                RestoreLocked();
                Save();
                return 0;
            }
            foreach (var (name, value) in plan)
            {
                try
                {
                    using var rw = root.OpenSubKey(name, writable: true);
                    if (rw == null || (rw.GetValue(ValueName) is int cur ? cur : Absent) != value) continue;
                    rw.SetValue(ValueName, 0, RegistryValueKind.DWord);
                    changed++;
                }
                catch (Exception ex) { RunLog.AppendFly("banner: skip " + ex.GetType().Name); }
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
                        // 跳过尚未写入或用户自行调回的项。
                        if (rw.GetValue(ValueName) is not 0) { _st.Saved.Remove(name); continue; }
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
