using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using Microsoft.Win32;

namespace MacDockPrototype;

/// <summary>
/// Shell 的 AppsFolder（shell:AppsFolder）枚举。
/// UWP / MSIX 应用在开始菜单里根本不写 .lnk 文件，只按 AUMID 注册，
/// 所以扫 %AppData%\...\Start Menu\Programs 永远扫不到它们（ChatGPT、Claude 就是这样从启动台漏掉的）。
/// 这里走同一条 Shell 命名空间把手应用都取出来，并用同一通路取图标、激活启动。
/// </summary>
internal static class AppsFolder
{
    internal sealed class AppEntry
    {
        public required string Name { get; init; }

        /// <summary>AUMID（UWP/MSIX，如 OpenAI.Codex_2p2nqsd0c76g0!App）或可执行文件路径（经典 Win32 项）。</summary>
        public required string Target { get; init; }

        public bool IsAumid { get; init; }

        /// <summary>外部使用的解析名：AUMID 项必须带 shell:AppsFolder\ 前缀，Win32 项就是路径本身。</summary>
        public string LaunchPath => IsAumid ? AumidPrefix + Target : Target;
    }

    internal const string AumidPrefix = "shell:AppsFolder\\";

    private const long FreshMs = 5 * 60 * 1000;
    private const long StaleMs = 30 * 60 * 1000;

    private static readonly object Gate = new();
    private static List<AppEntry>? _cache;
    private static long _at;
    private static int _refreshing;

    /// <summary>AUMID → "png:包内 logo" / "exe:包内主程序"，null 表示只能靠 shell 图标。</summary>
    private static readonly ConcurrentDictionary<string, string?> IconSourceCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>PackageFullName → 安装目录（启动后只读一次注册表）。</summary>
    private static Dictionary<string, string>? _packageRoots;

    private const string PackageRepoPath =
        @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

    private static readonly XNamespace UapNs = "http://schemas.microsoft.com/appx/manifest/uap/windows10";
    private static readonly XNamespace FoundationNs = "http://schemas.microsoft.com/appx/manifest/foundation/windows10";

    /// <summary>
    /// 全量枚举一次要 300~370ms（实测），绝不能放在"点启动台"的路径上同步跑。
    /// 缓存策略：5 分钟内直接用；5~30 分钟的旧结果先拿来用、后台刷新；超过 30 分钟才同步重扫。
    /// </summary>
    public static List<AppEntry> Apps()
    {
        lock (Gate)
        {
            var age = Environment.TickCount64 - _at;
            if (_cache != null && age < FreshMs) return _cache;
            if (_cache != null && age < StaleMs)
            {
                if (Interlocked.CompareExchange(ref _refreshing, 1, 0) == 0)
                    Task.Run(() =>
                    {
                        try { Refresh(); }
                        finally { Volatile.Write(ref _refreshing, 0); }
                    });
                return _cache;
            }
            return Refresh();
        }
    }

    public static bool IsAumidPath(string? path) =>
        !string.IsNullOrEmpty(path) && path.StartsWith(AumidPrefix, StringComparison.OrdinalIgnoreCase);

    public static string AumidOf(string path) =>
        IsAumidPath(path) ? path[AumidPrefix.Length..] : path;

    /// <summary>
    /// 从包内 exe 路径反查 AUMID：Dock 里固定的 MSIX 应用存的是
    /// <c>C:\Program Files\WindowsApps\OpenAI.Codex_...\app\ChatGPT.exe</c>，
    /// 这种 exe 直接 Process.Start 会被 AppContainer 拒绝（点了没反应），必须换成 AUMID 激活。
    /// </summary>
    public static string? AumidForExePath(string? exePath)
    {
        if (string.IsNullOrEmpty(exePath)) return null;
        const string marker = @"\WindowsApps\";
        var idx = exePath.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;

        var rest = exePath[(idx + marker.Length)..];
        var slash = rest.IndexOf('\\');
        var fullName = slash > 0 ? rest[..slash] : rest;         // Name_Version_Arch__PublisherId
        var parts = fullName.Split('_');
        if (parts.Length < 5) return null;
        var pfn = parts[0] + "_" + parts[^1];                     // Name_PublisherId

        string? fallback = null;
        foreach (var app in Apps())
        {
            if (!app.IsAumid) continue;
            var bang = app.Target.IndexOf('!');
            if (bang <= 0) continue;
            if (!app.Target[..bang].Equals(pfn, StringComparison.OrdinalIgnoreCase)) continue;
            if (app.Target.EndsWith("!App", StringComparison.OrdinalIgnoreCase)) return app.Target;
            fallback ??= app.Target;
        }
        return fallback;
    }

    /// <summary>
    /// 按显示名反查 AUMID。给"开始菜单 .lnk 解析出来的目标是包内相对路径"用：
    /// 例如截图工具的 .lnk 解析出 <c>{1AC14E77-...}\SnippingTool.exe</c>，这种路径
    /// 既不是绝对路径、也不含 <c>\WindowsApps\</c>，<see cref="AumidForExePath"/> 反查不到，
    /// 但它确实是个 MSIX 应用，只能靠名字回到 AppsFolder 里找它的 AUMID。
    /// </summary>
    public static string? AumidByName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        string? fallback = null;
        foreach (var app in Apps())
        {
            if (!app.IsAumid) continue;
            if (!app.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase)) continue;
            if (app.Target.EndsWith("!App", StringComparison.OrdinalIgnoreCase)) return app.Target;
            fallback ??= app.Target;
        }
        return fallback;
    }

    /// <summary>用 AUMID 原型激活应用（点击启动台图标走这里）。失败返回 false，由调用方回退。</summary>
    public static bool Activate(string aumid) => Activate(aumid, null);

    /// <summary>
    /// 带激活参数的版本。跳转列表里"新建对话""新建 Code 会话"这类项靠命令行参数区分动作，
    /// 只传 AUMID 激活会把已有窗口调到前台、并不会真的新建 —— 参数要原样喂给 ActivateApplication。
    /// 注意回退用的 explorer 只认 shell URI、带不了参数，所以带参数时回退会丢参数（日志里会写）。
    /// </summary>
    public static bool Activate(string aumid, string? arguments)
    {
        var hasArgs = !string.IsNullOrEmpty(arguments);
        try
        {
            var mgr = (IApplicationActivationManager)new ApplicationActivationManager();
            var hr = mgr.ActivateApplication(aumid, hasArgs ? arguments : null, ActivateOptions.None, out _);
            if (hr >= 0) return true;
            RunLog.AppendFly($"apps: ActivateApplication 0x{hr:X8} for {aumid}" +
                             (hasArgs ? $" args=\"{arguments}\"" : ""));
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"apps: ActivateApplication fail {aumid} {ex.GetType().Name}: {ex.Message}");
        }

        // 回退：让 explorer 解析 shell: 命名空间（ActivateApplication 对个别老式 MSIX 会拒绝）
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                "explorer.exe", AumidPrefix + aumid) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"apps: explorer activate fail {aumid} {ex.Message}");
            return false;
        }
    }

    // ---------- 枚举 ----------

    private static List<AppEntry> Refresh()
    {
        List<AppEntry> list;
        try
        {
            list = Enumerate();
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"apps: appsfolder enum fail {ex.GetType().Name}: {ex.Message}");
            list = _cache ?? new List<AppEntry>();
        }
        lock (Gate)
        {
            _cache = list;
            _at = Environment.TickCount64;
        }
        RunLog.AppendFly($"apps: appsfolder {list.Count} apps (aumid={list.Count(x => x.IsAumid)})");
        return list;
    }

    private static List<AppEntry> Enumerate()
    {
        var result = new List<AppEntry>();
        var rfid = FolderIdAppsFolder;
        var iid = IID_IShellItem;
        if (SHGetKnownFolderItem(ref rfid, 0, IntPtr.Zero, ref iid, out var ppvFolder) != 0 || ppvFolder == IntPtr.Zero)
            return result;

        IShellItem? folder = null;
        IEnumShellItems? e = null;
        try
        {
            folder = (IShellItem)Marshal.GetObjectForIUnknown(ppvFolder);

            var bhid = BHID_EnumItems;
            var iidEnum = IID_IEnumShellItems;
            folder.BindToHandler(IntPtr.Zero, ref bhid, ref iidEnum, out var ppvEnum);
            if (ppvEnum == IntPtr.Zero) return result;
            try
            {
                e = (IEnumShellItems)Marshal.GetObjectForIUnknown(ppvEnum);
            }
            finally
            {
                Marshal.Release(ppvEnum);
            }

            while (true)
            {
                IShellItem? item = null;
                uint fetched;
                try
                {
                    e.Next(1, out item, out fetched);
                }
                catch
                {
                    break;
                }
                if (fetched == 0 || item == null) break;

                try
                {
                    var name = GetDisplayName(item, SIGDN_NORMALDISPLAY);
                    var target = GetDisplayName(item, SIGDN_PARENTRELATIVEPARSING);
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(target)) continue;
                    if (!IsWanted(name, target)) continue;
                    result.Add(new AppEntry
                    {
                        Name = name,
                        Target = target,
                        IsAumid = !LooksLikePath(target)
                    });
                }
                finally
                {
                    if (Marshal.IsComObject(item)) Marshal.ReleaseComObject(item);
                }
            }
        }
        finally
        {
            if (e != null && Marshal.IsComObject(e)) Marshal.ReleaseComObject(e);
            if (folder != null && Marshal.IsComObject(folder)) Marshal.ReleaseComObject(folder);
            Marshal.Release(ppvFolder);
        }
        return result;
    }

    private static string GetDisplayName(IShellItem item, uint sigdn)
    {
        IntPtr p = IntPtr.Zero;
        try
        {
            item.GetDisplayName(sigdn, out p);
            return p == IntPtr.Zero ? "" : Marshal.PtrToStringUni(p) ?? "";
        }
        finally
        {
            if (p != IntPtr.Zero) Marshal.FreeCoTaskMem(p);
        }
    }

    private static bool LooksLikePath(string target) =>
        target.Contains('\\') || target.Contains('/') || target.Contains(':');

    /// <summary>
    /// 系统管理/诊断类项：开始菜单里它们藏在"Windows 管理工具"等目录下（.lnk 扫描已按目录过滤），
    /// AppsFolder 里没有目录信息，只能按名字排掉，不然启动台会铺一屏白纸图标。
    /// </summary>
    private static readonly string[] SystemJunkNames =
    {
        "事件查看器", "性能监视器", "资源监视器", "计算机管理", "任务计划程序", "本地安全策略",
        "系统配置", "系统信息", "打印管理", "防火墙", "odbc", "字符映射表", "放大镜", "讲述人",
        "屏幕键盘", "内存诊断", "碎片整理", "磁盘清理", "iscsi", "组件服务", "恢复驱动器",
        "步骤记录器", "快速助手", "管理工具", "app cert kit", "application verifier",
        "注册表编辑器", "math input panel", "语音识别", "传真和扫描", "远程桌面连接",
        "软件包", "software development kit", "event viewer", "performance monitor",
        "resource monitor", "computer management", "task scheduler", "system information",
        "disk cleanup", "defragment", "print management", "character map", "magnifier",
        "narrator", "on-screen keyboard", "registry editor", "run dialog", "运行",
    };

    private static bool IsWanted(string name, string target)
    {
        if (Shortcuts.Excluded.Any(x => name.Contains(x, StringComparison.OrdinalIgnoreCase))) return false;
        if (SystemJunkNames.Any(x => name.Contains(x, StringComparison.OrdinalIgnoreCase))) return false;

        // 网页快捷方式（B 站官网、Node.js website 之类）：启动台只放能启动的应用
        if (target.StartsWith("http", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) return false;

        if (LooksLikePath(target))
        {
            // 指向目录的项（如 WPS 的"配置工具"指到安装目录）点了只会打开资源管理器
            if (!File.Exists(target) && Directory.Exists(target)) return false;
            var ext = Path.GetExtension(target).ToLowerInvariant();
            if (ext is not (".exe" or ".bat" or ".cmd" or ".com")) return false;
        }
        return true;
    }

    // ---------- 图标 ----------

    /// <summary>UWP/MSIX 图标：SHGetFileInfo 认不出 AUMID，必须走 IShellItemImageFactory。</summary>
    public static ImageSource? IconForAumid(string aumid)
    {
        // 1) 包内 logo 资源：透明底大图案，和开始菜单/任务栏里看到的一致
        // 2) 包内主程序 exe 自带图标
        // 3) shell 的 plated 图标兜底（蓝底 + 小图案，最难看，所以放最后）
        var source = IconSourceFor(aumid);
        if (source != null)
        {
            var path = source[4..];
            if (source.StartsWith("png:", StringComparison.Ordinal))
            {
                var logo = LoadLogoPng(path);
                if (logo != null)
                {
                    RunLog.AppendFly($"apps: icon {aumid} <- logo {Path.GetFileName(path)}");
                    return logo;
                }
            }
            else
            {
                var exeIcon = Shortcuts.IconForPath(path);   // exe 路径不会回到本方法，无递归
                if (exeIcon != null)
                {
                    RunLog.AppendFly($"apps: icon {aumid} <- exe {Path.GetFileName(path)}");
                    return exeIcon;
                }
            }
        }
        RunLog.AppendFly($"apps: icon {aumid} <- shell fallback (plated)");
        return IconFromShell(aumid);
    }

    /// <summary>
    /// 找 AUMID 对应包内的图标来源，返回 "png:&lt;logo 文件&gt;" 或 "exe:&lt;主程序&gt;"，找不到返回 null。
    /// 结果按 AUMID 缓存：解析 manifest 要读 XML，启动台预热时会并行调很多次。
    /// </summary>
    private static string? IconSourceFor(string aumid)
    {
        if (IconSourceCache.TryGetValue(aumid, out var cached)) return cached;

        string? source = null;
        try
        {
            var (root, appId) = FindPackageRoot(aumid);
            if (root != null)
            {
                var manifest = Path.Combine(root, "AppxManifest.xml");
                XDocument? doc = null;
                try { doc = XDocument.Load(manifest); } catch { /* 部分系统包不可读，走兜底 */ }
                if (doc != null)
                {
                    var app = FindApplication(doc, appId);

                    var logo = (string?)app?.Descendants(UapNs + "VisualElements").FirstOrDefault()
                        ?.Attribute("Square44x44Logo");
                    if (!string.IsNullOrWhiteSpace(logo))
                    {
                        var png = PickLogoVariant(root, logo);
                        if (png != null) source = "png:" + png;
                    }

                    if (source == null && (string?)app?.Attribute("Executable") is { Length: > 0 } exe)
                    {
                        var exePath = Path.Combine(root, exe.Replace('/', '\\'));
                        if (File.Exists(exePath)) source = "exe:" + exePath;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"apps: icon source fail {aumid} {ex.GetType().Name}: {ex.Message}");
        }

        IconSourceCache[aumid] = source;
        if (source == null)
            RunLog.AppendFly($"apps: icon source none for {aumid} (pkgRoots={_packageRoots?.Count ?? -1})");
        return source;
    }

    private static XElement? FindApplication(XDocument doc, string appId)
    {
        var apps = doc.Descendants(FoundationNs + "Application").ToList();
        if (apps.Count == 0) return null;
        return apps.FirstOrDefault(a =>
                   string.Equals((string?)a.Attribute("Id"), appId, StringComparison.OrdinalIgnoreCase))
               ?? apps[0];
    }

    /// <summary>
    /// 在包目录里挑最合适的 logo 资源变体：优先 altform-unplated（透明底），再按尺寸从大到小。
    /// 直接读 plated 版会得到"蓝底 + 小图案"，铺在启动台上就是一片糊方块。
    /// </summary>
    private static string? PickLogoVariant(string root, string relativeLogo)
    {
        var full = Path.Combine(root, relativeLogo.Replace('/', '\\'));
        var dir = Path.GetDirectoryName(full);
        var stem = Path.GetFileNameWithoutExtension(full);
        if (dir == null || stem.Length == 0) return File.Exists(full) ? full : null;

        var best = File.Exists(full) ? full : null;
        var bestScore = best != null ? 1 : -1;
        try
        {
            if (!Directory.Exists(dir)) return best;
            foreach (var file in Directory.EnumerateFiles(dir, stem + "*.png"))
            {
                var name = Path.GetFileName(file).ToLowerInvariant();
                var score = 10;
                if (name.Contains("altform-unplated")) score += 100;
                else if (name.Contains("unplated")) score += 80;
                if (name.Contains("contrast") || name.Contains("lang-")) score -= 60;

                if (name.Contains("targetsize-256")) score += 50;
                else if (name.Contains("scale-400")) score += 40;
                else if (name.Contains("scale-200")) score += 25;
                else if (name.Contains("scale-150")) score += 15;

                if (score > bestScore)
                {
                    bestScore = score;
                    best = file;
                }
            }
        }
        catch
        {
            // 列目录失败就用手上已有的
        }
        return best;
    }

    private static (string? Root, string AppId) FindPackageRoot(string aumid)
    {
        var bang = aumid.IndexOf('!');
        if (bang <= 0) return (null, "");
        var pfn = aumid[..bang];
        var appId = aumid[(bang + 1)..];

        // PackageFamilyName = Name_PublisherId，PackageFullName = Name_Version_Arch__PublisherId
        var us = pfn.LastIndexOf('_');
        if (us <= 0) return (null, appId);
        var name = pfn[..us];
        var publisherId = pfn[(us + 1)..];

        EnsurePackageRoots();
        foreach (var kv in _packageRoots!)
        {
            if (!kv.Key.StartsWith(name + "_", StringComparison.OrdinalIgnoreCase)) continue;
            if (!kv.Key.EndsWith("_" + publisherId, StringComparison.OrdinalIgnoreCase)) continue;
            return (kv.Value, appId);
        }
        return (null, appId);
    }

    /// <summary>包安装目录只在启动后查一次：一次性把整张 PackageFullName → PackageRoot 表读进内存。</summary>
    private static void EnsurePackageRoots()
    {
        if (_packageRoots != null) return;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var repo = hive.OpenSubKey(PackageRepoPath);
                if (repo == null) continue;
                foreach (var fullName in repo.GetSubKeyNames())
                {
                    using var pkg = repo.OpenSubKey(fullName);
                    // 实际键值叫 PackageRootFolder；老系统上是 PackageRoot，两个都认
                    var root = pkg?.GetValue("PackageRootFolder") as string
                               ?? pkg?.GetValue("PackageRoot") as string;
                    if (!string.IsNullOrEmpty(root)) map[fullName] = root;
                }
            }
            catch
            {
                // 某个 hive 读不到就只用另一个
            }
        }
        _packageRoots = map;
        RunLog.AppendFly($"apps: package roots loaded = {map.Count}");
    }

    private static ImageSource? LoadLogoPng(string path)
    {
        try
        {
            // 不用 BitmapImage：它内部按"文件路径"做 URI 缓存，在后台线程解码时
            // 会抛 ArgumentNullException(Parameter 'key')（实测每个包内 logo 都失败）。
            // PngBitmapDecoder 直接解内存流，没有缓存参与。
            var bytes = File.ReadAllBytes(path);
            using var ms = new MemoryStream(bytes, writable: false);
            var decoder = new PngBitmapDecoder(ms,
                BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreImageCache,
                BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            if (frame.CanFreeze) frame.Freeze();
            return frame;
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"apps: logo load fail {path} {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static ImageSource? IconFromShell(string aumid)
        => ShellImage(AumidPrefix + aumid, 256, false);

    internal static ImageSource? ShellImage(string path, int size, bool thumbnail)
    {
        IntPtr ppv = IntPtr.Zero;
        IntPtr hbm = IntPtr.Zero;
        IShellItemImageFactory? factory = null;
        try
        {
            var iid = typeof(IShellItemImageFactory).GUID;
            if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out ppv) != 0 || ppv == IntPtr.Zero)
                return null;
            factory = (IShellItemImageFactory)Marshal.GetObjectForIUnknown(ppv);

            factory.GetImage(new SIZE { cx = size, cy = size }, thumbnail ? 0 : SIIGBF_BIGGERSIZEOK | SIIGBF_ICONONLY, out hbm);
            if (hbm == IntPtr.Zero) return null;

            var src = Imaging.CreateBitmapSourceFromHBitmap(hbm, IntPtr.Zero, Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            var trimmed = thumbnail ? src : Shortcuts.TrimTransparent(src);
            trimmed.Freeze();
            return trimmed;
        }
        catch (Exception ex)
        {
            if (path.StartsWith(AumidPrefix)) RunLog.AppendFly($"apps: icon fail {path} {ex.GetType().Name}: {ex.Message}");
            return null;
        }
        finally
        {
            if (hbm != IntPtr.Zero) DeleteObject(hbm);
            if (factory != null) Marshal.ReleaseComObject(factory);
            if (ppv != IntPtr.Zero) Marshal.Release(ppv);
        }
    }

    // ---------- COM / Win32 ----------

    private const uint SIGDN_NORMALDISPLAY = 0x00000000;
    private const uint SIGDN_PARENTRELATIVEPARSING = 0x80018001;
    private const int SIIGBF_BIGGERSIZEOK = 0x1;
    private const int SIIGBF_ICONONLY = 0x4;

    private static readonly Guid FolderIdAppsFolder = new("1e87508d-89c2-42f0-8a7e-645a0f50ca58");
    private static Guid IID_IShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");
    private static Guid IID_IEnumShellItems = new("70629033-e363-4a28-a567-0db78006e6d7");
    private static Guid BHID_EnumItems = new("94f60519-2850-4924-aa5a-d15e84868039");

    private enum ActivateOptions
    {
        None = 0
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int cx, cy;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderItem(ref Guid rfid, uint flags, IntPtr hToken, ref Guid riid, out IntPtr ppv);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string pszPath, IntPtr pbc, ref Guid riid, out IntPtr ppv);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [ComImport]
    [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        void GetParent(out IShellItem ppsi);
        void GetDisplayName(uint sigdnName, out IntPtr ppszName);
        void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        void Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [ComImport]
    [Guid("70629033-e363-4a28-a567-0db78006e6d7")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumShellItems
    {
        void Next(uint celt, out IShellItem rgelt, out uint pceltFetched);
        void Skip(uint celt);
        void Reset();
        void Clone(out IEnumShellItems ppenum);
    }

    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        void GetImage(SIZE size, int flags, out IntPtr phbm);
    }

    [ComImport]
    [Guid("2e941141-7f97-4756-ba1d-9decde894a3d")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationActivationManager
    {
        [PreserveSig]
        int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
            [MarshalAs(UnmanagedType.LPWStr)] string? arguments, ActivateOptions options, out uint processId);

        [PreserveSig]
        int ActivateForFile([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId, IntPtr itemArray,
            [MarshalAs(UnmanagedType.LPWStr)] string verb, out uint processId);

        [PreserveSig]
        int ActivateForProtocol([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId, IntPtr itemArray,
            out uint processId);
    }

    [ComImport]
    [Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")]
    private class ApplicationActivationManager
    {
    }
}
