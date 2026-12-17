using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Threading;

namespace MacDockPrototype;

internal sealed record DesktopFile(string Path, bool Folder, DateTime Created, DateTime Modified,
    long Size, DateTime Added, bool Cloud)
{
    public string Name => System.IO.Path.GetFileName(Path);
    public string Label => !Folder && System.IO.Path.GetExtension(Path).Equals(".lnk", StringComparison.OrdinalIgnoreCase)
        ? System.IO.Path.GetFileNameWithoutExtension(Path) : Name;
    public string Age
    {
        get
        {
            var age = DateTime.UtcNow - Added;
            return age.TotalMinutes < 1 ? "刚刚" : age.TotalHours < 1 ? $"{(int)age.TotalMinutes} 分钟前"
                : age.TotalDays < 1 ? $"{(int)age.TotalHours} 小时前" : Added.ToLocalTime().ToString("M 月 d 日");
        }
    }
}

// 只读桌面第一层。工作线程串行合并文件通知，UI 只接收快照，不在动画线程访问云目录。
internal sealed class DesktopCatalog : IDisposable
{
    internal sealed record Stamp(DateTime Created, DateTime Added);
    internal sealed record Snapshot(DesktopFile[] Items, DesktopFile[] Arrivals, bool Incomplete);
    static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    readonly Dispatcher ui;
    readonly string[] roots;
    readonly string? history;
    readonly AutoResetEvent wake = new(false);
    readonly ConcurrentQueue<(string Path, string? From, DateTime At)> changes = new();
    readonly Dictionary<string, FileSystemWatcher> watches = new(Paths);
    readonly Dictionary<string, DesktopFile> pending = new(Paths);
    readonly Dictionary<string, DateTime> arrivals = new(Paths);
    Dictionary<string, DesktopFile> known = new(Paths);
    Dictionary<string, Stamp> saved = new();
    volatile bool stopped;
    bool first = true;
    public Snapshot? Current { get; private set; }
    public event Action<Snapshot>? Updated;
    public static string Desktop => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

    public DesktopCatalog(Dispatcher dispatcher, string[]? folders = null, string? storage = null)
    {
        ui = dispatcher;
        roots = (folders ?? new[] { Desktop, Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory) })
            .Where(Path.IsPathFullyQualified).Distinct(Paths).ToArray();
        history = folders == null ? Path.Combine(AppSettings.DataDir, "desktop-arrivals.json") : storage;
        new Thread(Run) { IsBackground = true, Name = "MacDock.Desktop" }.Start();
    }

    public void Refresh() { if (!stopped) wake.Set(); }
    public void Dispose() { stopped = true; wake.Set(); }

    static bool Temporary(string name) => name.StartsWith("~$", StringComparison.Ordinal)
        || name.StartsWith(".~", StringComparison.Ordinal)
        || name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase)
        || Path.GetExtension(name).ToLowerInvariant() is ".crdownload" or ".part" or ".partial"
            or ".tmp" or ".download" or ".opdownload" or ".aria2" or ".td" or ".xltd";

    void Changed(object sender, FileSystemEventArgs e)
    {
        if (stopped) return;
        if (e.ChangeType is WatcherChangeTypes.Created or WatcherChangeTypes.Renamed)
            changes.Enqueue((e.FullPath, (e as RenamedEventArgs)?.OldFullPath, DateTime.UtcNow));
        try { wake.Set(); } catch (ObjectDisposedException) { }
    }

    void Watch(string root)
    {
        if (watches.TryGetValue(root, out var old))
        {
            if (old.EnableRaisingEvents) return;
            old.Dispose();
            watches.Remove(root);
        }
        var watcher = new FileSystemWatcher(root)
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Attributes | NotifyFilters.LastWrite
        };
        watcher.Created += Changed;
        watcher.Deleted += Changed;
        watcher.Renamed += Changed;
        watcher.Changed += Changed;
        watcher.Error += (_, _) => { try { wake.Set(); } catch (ObjectDisposedException) { } };
        try { watcher.EnableRaisingEvents = true; watches.Add(root, watcher); }
        catch { watcher.Dispose(); throw; }
    }

    void Run()
    {
        try
        {
            if (history != null) saved = ConfigFile.Load<Dictionary<string, Stamp>>(history,
                map => map.Values.All(v => v != null && v.Added.Kind == DateTimeKind.Utc)) ?? new();
            while (!stopped)
            {
                try { Scan(); }
                catch (Exception e) { RunLog.AppendFly("desktop scan: " + e.GetType().Name); }
                if (stopped) break;
                if (wake.WaitOne(pending.Count > 0 ? 650 : 60000) && !stopped)
                {
                    // 连续写入最多合并一秒，避免一个大下载饿死其余文件的刷新。
                    for (int i = 0; i < 5 && !stopped && wake.WaitOne(200); i++) { }
                }
            }
        }
        finally
        {
            foreach (var watch in watches.Values) watch.Dispose();
            wake.Dispose();
        }
    }

    // 磁盘不保留文件名。首次运行及程序未运行期间新出现的项目回退到创建时间。
    static string Key(string path) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));

    void Scan()
    {
        var incomplete = roots.Length == 0;
        var found = new Dictionary<string, DesktopFile>(Paths);
        var now = DateTime.UtcNow;
        foreach (var root in roots)
        {
            try
            {
                try { Watch(root); } catch (Exception) { incomplete = true; }
                var entries = new DirectoryInfo(root).GetFileSystemInfos();
                var partials = entries.Where(e => Path.GetExtension(e.Name).ToLowerInvariant() is ".part" or ".aria2" or ".crdownload")
                    .Select(e => Path.ChangeExtension(e.FullName, null)).ToHashSet(Paths);
                foreach (var info in entries)
                {
                    var flags = info.Attributes;
                    if ((flags & (FileAttributes.Hidden | FileAttributes.System)) != 0 || Temporary(info.Name)
                        || partials.Contains(info.FullName)) continue;
                    var created = info.CreationTimeUtc;
                    found[info.FullName] = new(info.FullName, info is DirectoryInfo, created, info.LastWriteTimeUtc,
                        info is FileInfo file ? file.Length : 0, created > now ? now : created,
                        ((int)flags & (0x1000 | 0x40000 | 0x400000)) != 0);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                incomplete = true;
                foreach (var f in known.Values.Where(f => Paths.Equals(Path.GetDirectoryName(f.Path), root)))
                    found.TryAdd(f.Path, f);
            }
        }

        var renamed = new Dictionary<string, DesktopFile>(Paths);
        while (changes.TryDequeue(out var c))
        {
            if (c.From != null && (known.TryGetValue(c.From, out var prior) || renamed.TryGetValue(c.From, out prior)))
                renamed[c.Path] = prior;
            else if (!Temporary(c.Path)) arrivals[c.Path] = c.At;
        }
        var next = new Dictionary<string, DesktopFile>(Paths);
        var fresh = new List<DesktopFile>();
        foreach (var (path, file) in found)
        {
            DesktopFile item = file;
            if (renamed.TryGetValue(path, out var old) || known.TryGetValue(path, out old) && old.Created == file.Created)
                item = file with { Added = old.Added };
            else if (first)
            {
                if (saved.Count > 0 && saved.TryGetValue(Key(path), out var stamp) && stamp.Created == file.Created)
                    item = file with { Added = stamp.Added };
            }
            else
            {
                // 直接写到最终路径的文件：两次大小/时间稳定且写句柄释放后才发出提醒。
                pending.TryGetValue(path, out var last);
                item = file with { Added = arrivals.GetValueOrDefault(path, last?.Added ?? now) };
                if (!file.Folder && !file.Cloud && (last == null || last.Modified != file.Modified
                    || last.Size != file.Size || StillWriting(path)))
                {
                    pending[path] = item;
                    continue;
                }
                fresh.Add(item);
            }
            pending.Remove(path);
            next[path] = item;
        }
        foreach (var path in pending.Keys.Where(p => !found.ContainsKey(p)).ToArray()) pending.Remove(path);
        foreach (var path in arrivals.Keys.Where(p => !pending.ContainsKey(p)).ToArray()) arrivals.Remove(path);
        var dirty = first || known.Count != next.Count || next.Any(kv => !known.TryGetValue(kv.Key, out var before)
            || before.Added != kv.Value.Added || before.Created != kv.Value.Created);
        known = next;
        first = false;
        var snapshot = new Snapshot(next.Values.OrderByDescending(f => f.Added).ThenBy(f => f.Name).ToArray(),
            fresh.OrderByDescending(f => f.Added).ToArray(), incomplete);
        if (!stopped) ui.InvokeAsync(() => { if (!stopped) { Current = snapshot; Updated?.Invoke(snapshot); } });
        if (history != null && dirty && !incomplete)
        {
            saved = next.Values.ToDictionary(f => Key(f.Path), f => new Stamp(f.Created, f.Added));
            ConfigFile.Save(history, saved, _ => true);
        }
    }

    static bool StillWriting(string path)
    {
        try { using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
        catch (IOException e) when ((e.HResult & 65535) is 32 or 33) { return true; }
        catch (Exception) { /* 不可读的项目仍允许在资源管理器中定位 */ }
        return false;
    }
}
