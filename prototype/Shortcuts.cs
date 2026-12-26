using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MacDockPrototype;

internal sealed class PinnedApp
{
    public required string ShortcutPath { get; init; }
    public required string Name { get; init; }
    public string? TargetExe { get; init; }
    /// <summary>python 脚本应用才有：ShortcutPath 是解释器，TargetExe 是脚本文件，启动要带上这两项。</summary>
    public string? Args { get; init; }
    public string? WorkDir { get; init; }
    /// <summary>进程真正的 exe。只有 python 脚本应用才和 TargetExe 不同（TargetExe 是脚本文件）；其它应用为空。</summary>
    public string? ProcessExe { get; init; }
    /// <summary>普通文件/文件夹固定项（从剪贴板临时项"固定到 Dock"转正）：没有进程 exe，点击就是用默认程序打开这个文件本身。</summary>
    public bool IsFileItem { get; init; }
    public ImageSource? Icon { get; init; }
}

/// <summary>桌面/开始菜单快捷方式扫描、.lnk 目标解析、shell 大图标提取（含透明边裁剪）。</summary>
internal static class Shortcuts
{
    private static readonly string[] Preferred =
    {
        "微信", "WeChat", "Google Chrome", "Chrome", "Microsoft Edge", "QQ",
        "Visual Studio Code", "哔哩哔哩", "爱奇艺", "迅雷", "WinRAR", "LightC"
    };

    /// <summary>启动台/AppsFolder 共用的排除词：这些不是"用户想启动的应用"。</summary>
    internal static readonly string[] Excluded =
    {
        "MacDock", "卸载", "Uninstall", "Setup", "安装", "Installer"
    };

    // Keep the launcher as the shell target. Only unify a known launcher and its sibling payload.
    internal static string WindowIdentity(string path)
    {
        if (!path.EndsWith("Doubao.exe", StringComparison.OrdinalIgnoreCase)) return path;
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (dir == null || !Path.GetFileName(path).Equals("Doubao.exe",StringComparison.OrdinalIgnoreCase)) return path;
            var payload = Path.Combine(dir,"app","Doubao.exe");
            if (!File.Exists(payload) || !File.Exists(path)) return path;
            var a = System.Diagnostics.FileVersionInfo.GetVersionInfo(path);
            var b = System.Diagnostics.FileVersionInfo.GetVersionInfo(payload);
            if (a.ProductName == "Doubao Launcher" && b.ProductName == "Doubao" &&
                !string.IsNullOrWhiteSpace(a.CompanyName) && a.CompanyName == b.CompanyName)
                return payload;
        }
        catch (Exception ex) { RunLog.AppendFly("pin: identity fallback "+ex.GetType().Name); }
        return path;
    }

    public static List<PinnedApp> LoadPinned(int max)
    {
        // 优先用用户配置（拖拽排序 / 拖入添加 / 右键固定都写这里）
        var cfg = DockConfig.Load();
        if (!cfg.IsFirstRun)
        {
            var list = new List<PinnedApp>();
            // max 只限制首次推荐。用户固定项不得因重启被截断。
            var repairs = new Lazy<Dictionary<string, string>>(BuildRepairIndex);
            foreach (var item in cfg.Pinned)
            {
                // 文件项（复制来的普通文件/文件夹固定下来的）：不走快捷方式解析那套，Path 就是要打开的文件本身
                if (string.Equals(item.Kind, "file", StringComparison.OrdinalIgnoreCase))
                {
                    list.Add(new PinnedApp
                    {
                        ShortcutPath = item.Path,
                        Name = item.Name,
                        TargetExe = item.Path,
                        IsFileItem = true,
                        Icon = IconForPath(item.Path)
                    });
                    continue;
                }
                var target = string.IsNullOrEmpty(item.Exe) && !string.IsNullOrEmpty(item.Path)
                    ? ResolveTarget(item.Path)
                    : item.Exe;
                var launch = item.Path;
                // 原链接可能已移动。仅用同目标、无额外参数的快捷方式，不用名字猜程序或启动裸解释器。
                if (launch.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) &&
                    !File.Exists(launch) && string.IsNullOrEmpty(item.Args) &&
                    target != null && Path.IsPathFullyQualified(target) &&
                    target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                    !RunningApps.IsScriptHost(target) && File.Exists(target))
                {
                    launch = repairs.Value.TryGetValue(target, out var link) ? link : target;
                    RunLog.AppendFly($"dock: recovered pinned target {item.Name} via {Path.GetExtension(launch)}");
                }
                // 进程真正的 exe：普通应用就是 target 本身。下面两种 python 的情况里 target 是脚本文件，不是 exe。
                var processExe = target;
                if (!string.IsNullOrEmpty(item.Exe) && !string.IsNullOrEmpty(item.Args))
                {
                    // 运行中固定下来的脚本应用：Path 是解释器，Exe 是脚本。先登记"身份 → 启动命令"，
                    // 下面取图标（和应用没在跑时启动台点击）才认得它
                    processExe = item.Path;
                    RunningApps.RegisterScript(new ScriptLaunch(item.Exe, item.Path, item.Args, item.WorkDir));
                }
                else if (IsInterpreterShortcut(item.Path, target, out var viaShortcut))
                {
                    // 快捷方式直接指向解释器（pythonw.exe "…\app.py"，开始菜单里的 IDLE 这类）：按它启动的脚本认，
                    // 运行起来的窗口才知道该归到这个固定项上
                    processExe = viaShortcut!.Exe;
                    target = viaShortcut.Path;
                    RunningApps.RegisterScript(viaShortcut);
                }
                list.Add(new PinnedApp
                {
                    ShortcutPath = launch,
                    Name = item.Name,
                    TargetExe = target,
                    ProcessExe = processExe,
                    Args = item.Args,
                    WorkDir = item.WorkDir,
                    Icon = IconForPath(target ?? item.Path)      // 脚本应用在 IconForPath 里换成解释器的图标
                });
            }
            return list;
        }

        // 首次运行：扫描桌面/开始菜单初始化，并把结果写成配置（之后用户怎么改都持久）
        var scanned = ScanPreferred(max);
        if (scanned.Count > 0)
        {
            var save = new DockConfig
            {
                Pinned = scanned.Select(p => new DockConfig.PinnedItem
                {
                    Path = p.ShortcutPath,
                    Name = p.Name,
                    Exe = p.TargetExe
                }).ToList()
            };
            save.Save();
        }
        return scanned;
    }

    private static List<PinnedApp> ScanPreferred(int max)
    {
        var found = Scan();
        var ordered = new List<string>();

        foreach (var key in Preferred)
        {
            var hit = found.FirstOrDefault(p =>
                Path.GetFileNameWithoutExtension(p).Contains(key, StringComparison.OrdinalIgnoreCase));
            if (hit != null && !ordered.Contains(hit, StringComparer.OrdinalIgnoreCase))
                ordered.Add(hit);
        }

        foreach (var p in found.OrderBy(Path.GetFileNameWithoutExtension, StringComparer.CurrentCulture))
        {
            if (ordered.Count >= max) break;
            if (ordered.Contains(p, StringComparer.OrdinalIgnoreCase)) continue;

            var candidate = Path.GetFileNameWithoutExtension(p);
            var duplicate = ordered.Any(o =>
            {
                var name = Path.GetFileNameWithoutExtension(o);
                return name.Contains(candidate, StringComparison.OrdinalIgnoreCase)
                       || candidate.Contains(name, StringComparison.OrdinalIgnoreCase);
            });
            if (duplicate) continue;
            ordered.Add(p);
        }

        var result = new List<PinnedApp>();
        foreach (var path in ordered.Take(max))
        {
            var target = ResolveTarget(path);
            result.Add(new PinnedApp
            {
                ShortcutPath = path,
                Name = Path.GetFileNameWithoutExtension(path),
                TargetExe = target,
                Icon = IconForPath(target ?? path)
            });
        }
        return result;
    }

    /// <summary>启动台用：全量扫描桌面/开始菜单的快捷方式（不做 Preferred 排序、"MacDock"等排除仍然生效）。</summary>
    public static List<string> ScanAllShortcuts() => Scan();

    private static readonly string[] JunkDirs =
    {
        "administrative tools", "管理工具", "windows kits", "accessories", "附件",
        "system tools", "系统工具", "windows power", "windows ease of access", "辅助工具"
    };

    private static readonly string[] JunkNames =
    {
        "documentation", "readme", "release notes", "license", "getting started",
        "application verifier", "component services", "computer management", "control panel",
        "character map", "disk cleanup", "dfrgui", "defrag", "system information",
        "resource monitor", "performance monitor", "event viewer", "task scheduler",
        "windows memory diagnostic", "steps recorder", "odbcconf", "certificate",
        "local security policy", "print management", "quick assist", "uninstall", "卸载",
        "manual", "使用说明", "帮助", "官网"
    };

    /// <summary>
    /// 启动台筛掉 Windows 自带的系统管理工具/文档/网页链接。
    /// 这些快捷方式本来就在开始菜单深处的"Windows 管理工具"里，全铺到启动台会是一屏白纸图标。
    /// </summary>
    public static bool IsLaunchpadJunk(string shortcutPath, string? targetExe)
    {
        var full = shortcutPath.ToLowerInvariant();
        if (JunkDirs.Any(d => full.Contains(d, StringComparison.OrdinalIgnoreCase))) return true;

        var name = Path.GetFileNameWithoutExtension(shortcutPath);
        if (JunkNames.Any(n => name.Contains(n, StringComparison.OrdinalIgnoreCase))) return true;

        // 指向文档/网页的快捷方式不进启动台（那里只放能启动的应用）
        if (!string.IsNullOrEmpty(targetExe))
        {
            var ext = Path.GetExtension(targetExe).ToLowerInvariant();
            if (ext is not (".exe" or ".bat" or ".cmd" or ".com")) return true;
        }
        return false;
    }

    // Persist transient drag links, including the original arguments and working directory.
    internal static string PreserveLink(string source)
    {
        if (!source.EndsWith(".lnk",StringComparison.OrdinalIgnoreCase)) return source;
        try
        {
            var dir = Path.Combine(AppSettings.DataDir,"links");
            var full = Path.GetFullPath(source);
            if (full.StartsWith(dir + Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)) return source;
            using var input = File.OpenRead(full);
            if (input.Length > 4*1024*1024) return source;
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(input));
            Directory.CreateDirectory(dir);
            var dest = Path.Combine(dir,hash+".lnk");
            if (!File.Exists(dest))
            {
                var temp = dest+"."+Guid.NewGuid().ToString("N")+".tmp";
                try
                {
                    input.Position = 0;
                    using(var output = File.Create(temp)) input.CopyTo(output);
                    File.Move(temp,dest);
                }
                finally { File.Delete(temp); }
            }
            return dest;
        }
        catch (Exception ex) { RunLog.AppendFly("pin: shortcut backup failed " + ex.GetType().Name); return source; }
    }

    private static Dictionary<string, string> BuildRepairIndex()
    {
        var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Scan(forRepair: true))
        {
            IShellLinkW? link = null;
            try
            {
                link = (IShellLinkW)new ShellLink();
                ((IPersistFile)link).Load(path, 0);
                var target = new StringBuilder(32768);
                link.GetPath(target, target.Capacity, IntPtr.Zero, 0);
                if (target.Length == 0) continue;
                var args = new StringBuilder(32768);
                link.GetArguments(args, args.Capacity);
                if (args.Length == 0) index.TryAdd(target.ToString(), path);
            }
            catch { /* 损坏的链接跳过 */ }
            finally { if (link != null) Marshal.ReleaseComObject(link); }
        }
        return index;
    }

    private static List<string> Scan(bool forRepair = false)
    {
        var dirs = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs"),
        };

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();

        foreach (var dir in dirs)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir, "*.lnk", new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    MaxRecursionDepth = 3,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                }).ToArray();
            }
            catch { continue; }

            foreach (var f in files)
            {
                if (forRepair) { result.Add(f); continue; }
                var name = Path.GetFileNameWithoutExtension(f);
                if (Excluded.Any(e => name.Contains(e, StringComparison.OrdinalIgnoreCase))) continue;
                if (name.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase)) continue;
                if (!seen.Add(name)) continue;
                result.Add(f);
            }
        }
        return result;
    }

    public static string? ResolveTarget(string shortcutPath)
    {
        try
        {
            var link = (IShellLinkW)new ShellLink();
            ((IPersistFile)link).Load(shortcutPath, 0);
            var sb = new StringBuilder(1024);
            link.GetPath(sb, sb.Capacity, IntPtr.Zero, 0);
            var path = sb.ToString();
            return string.IsNullOrWhiteSpace(path) ? null : path;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 这个固定项是不是"直接指向 Python 解释器的快捷方式"。是的话顺便认出它启动的脚本（<paramref name="script"/>）。
    /// 普通快捷方式（目标是普通 exe）头一个判断就返回 false，不做任何额外的事。
    /// </summary>
    private static bool IsInterpreterShortcut(string shortcutPath, string? target, out ScriptLaunch? script)
    {
        script = null;
        if (!shortcutPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(target)) return false;
        // 目标是解释器；或者目标已经是脚本文件（重新保存过的固定项，Exe 里存的就是脚本路径）
        if (!RunningApps.IsScriptHost(target) && target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
        script = ScriptOfShortcut(shortcutPath);
        return script != null;
    }

    /// <summary>
    /// 快捷方式指向 Python 解释器时（目标 pythonw.exe，参数里带脚本），认出它启动的是哪个脚本。
    /// 认不出来返回 null：普通快捷方式、-m / -c 启动的、脚本文件不在了。
    /// </summary>
    public static ScriptLaunch? ScriptOfShortcut(string shortcutPath)
    {
        try
        {
            var link = (IShellLinkW)new ShellLink();
            ((IPersistFile)link).Load(shortcutPath, 0);
            var exe = new StringBuilder(1024);
            link.GetPath(exe, exe.Capacity, IntPtr.Zero, 0);
            if (string.IsNullOrWhiteSpace(exe.ToString()) || !RunningApps.IsScriptHost(exe.ToString())) return null;
            var args = new StringBuilder(1024);
            link.GetArguments(args, args.Capacity);
            var dir = new StringBuilder(1024);
            link.GetWorkingDirectory(dir, dir.Capacity);
            // 拼成一条完整命令行交给同一套识别逻辑（脚本路径相对工作目录的也认得出）
            var commandLine = (exe.ToString()!.Contains(' ') ? "\"" + exe + "\"" : exe.ToString()) +
                              (args.Length > 0 ? " " + args : "");
            var found = ScriptHost.Resolve(commandLine, dir.Length > 0 ? dir.ToString() : null);
            if (found == null) return null;
            return new ScriptLaunch(found.Value.Script, exe.ToString()!, found.Value.Args,
                dir.Length > 0 ? dir.ToString() : Path.GetDirectoryName(found.Value.Script));
        }
        catch
        {
            return null;
        }
    }

    // ---------- 图标 ----------

    // 共享图标缓存：Dock / 启动台 / 顶栏面板原先各自存一份 256px 图标（三个 Dictionary，永不清理），
    // 同一个应用要付三份内存。键都是"路径，忽略大小写"，语义完全一致，所以合并成一份。
    // 存进来的都是 Freeze 过的位图，跨线程共享安全；提取本身无状态，重复调用只是浪费 CPU。
    private static readonly Dictionary<string, ImageSource?> SharedIconCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object SharedIconLock = new();
    // Bounded LRU. Keep the hot Dock entries without retaining every launchpad bitmap forever.
    private const int IconLimit = 128;
    private static readonly LinkedList<string> Recency = new();
    private static readonly Dictionary<string,LinkedListNode<string>> Nodes = new(StringComparer.OrdinalIgnoreCase);

    private static void Touch(string path)
    {
        if (Nodes.TryGetValue(path,out var node))
        {
            Recency.Remove(node);
            Recency.AddFirst(node);
            return;
        }
        Nodes[path] = Recency.AddFirst(path);
        if (Recency.Count <= IconLimit) return;
        var old = Recency.Last!.Value;
        Recency.RemoveLast();
        Nodes.Remove(old);
        SharedIconCache.Remove(old);
    }

    /// <summary>按路径取图标（带共享缓存）。Dock / 启动台 / 顶栏面板都走这里，不要再各自建缓存。</summary>
    public static ImageSource? IconForPathCached(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        lock (SharedIconLock)
        {
            if (SharedIconCache.TryGetValue(path, out var cached)) { Touch(path); return cached; }
        }
        // 提取在锁外做（SHGetFileInfo 几十毫秒，不能让别的线程等着）；重复提取只是多花 CPU，
        // 后写覆盖先写，结果一致。
        var icon = IconForPath(path);
        lock (SharedIconLock) { SharedIconCache[path] = icon; Touch(path); }
        return icon;
    }

    /// <summary>共享缓存里已有的图标（不触发提取）。用于"先同步贴缓存，再后台补缺"的路径。</summary>
    public static bool TryGetCachedIcon(string path, out ImageSource? icon)
    {
        lock (SharedIconLock)
        {
            if (!SharedIconCache.TryGetValue(path, out icon)) return false;
            Touch(path);
            return true;
        }
    }

    /// <summary>把已提取的图标放进共享缓存（调用方自己提取过、想给别处复用时用）。</summary>
    public static void CacheIcon(string path, ImageSource? icon)
    {
        if (string.IsNullOrEmpty(path)) return;
        lock (SharedIconLock) { SharedIconCache[path] = icon; Touch(path); }
    }

    /// <summary>共享缓存当前条目数（诊断用）。</summary>
    public static int CachedIconCount
    {
        get { lock (SharedIconLock) return SharedIconCache.Count; }
    }

    internal static ImageSource? TypeIcon(string path)
    {
        var info = new SHFILEINFO();
        try
        {
            const uint useFileAttributes = 0x10;
            if (SHGetFileInfo(path, FILE_ATTRIBUTE_NORMAL, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(),
                    SHGFI_ICON | useFileAttributes) == IntPtr.Zero || info.hIcon == IntPtr.Zero) return null;
            var icon = Imaging.CreateBitmapSourceFromHIcon(info.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            icon.Freeze();
            return icon;
        }
        finally { if (info.hIcon != IntPtr.Zero) DestroyIcon(info.hIcon); }
    }

    public static ImageSource? IconForPath(string path)
    {
        // python 脚本应用是按脚本文件认的，图标要用解释器的；其他路径原样返回（一次后缀判断就出去了）
        path = RunningApps.IconPathFor(path);
        // UWP/MSIX 的 AUMID 不是文件路径，SHGetFileInfo 认不出来，走 Shell 项图片工厂
        if (AppsFolder.IsAumidPath(path))
            return AppsFolder.IconForAumid(AppsFolder.AumidOf(path));

        var hIcon = IntPtr.Zero;
        try
        {
            var info = new SHFILEINFO();
            if (SHGetFileInfo(path, FILE_ATTRIBUTE_NORMAL, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(),
                    SHGFI_SYSICONINDEX | SHGFI_SYSMALLICON | SHGFI_LARGEICON) == IntPtr.Zero)
                return null;
            hIcon = TryGetJumboIcon(info.iIcon);
            if (hIcon == IntPtr.Zero)
            {
                info = new SHFILEINFO();
                if (SHGetFileInfo(path, FILE_ATTRIBUTE_NORMAL, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(),
                        SHGFI_ICON | SHGFI_LARGEICON) == IntPtr.Zero)
                    return null;
                hIcon = info.hIcon;
            }
            if (hIcon == IntPtr.Zero) return null;

            var src = Imaging.CreateBitmapSourceFromHIcon(hIcon, Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            var trimmed = TrimTransparent(src);
            trimmed.Freeze();
            return trimmed;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hIcon != IntPtr.Zero) DestroyIcon(hIcon);
        }
    }

    /// <summary>裁掉四周全透明像素：有些程序的图标本身只有 32px，在 256px 画布里居中留白，直接用会显得很小。</summary>
    internal static BitmapSource TrimTransparent(BitmapSource src)
    {
        try
        {
            var conv = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
            var w = conv.PixelWidth;
            var h = conv.PixelHeight;
            var stride = w * 4;
            var pixels = new byte[stride * h];
            conv.CopyPixels(pixels, stride, 0);

            int minX = w, minY = h, maxX = -1, maxY = -1;
            for (var y = 0; y < h; y++)
            {
                var row = y * stride;
                for (var x = 0; x < w; x++)
                {
                    if (pixels[row + x * 4 + 3] < 12) continue;
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
            if (maxX < 0 || maxY < 0) return src;

            // 正方形裁剪，保持图标比例
            var side = Math.Max(maxX - minX + 1, maxY - minY + 1);
            var cx = (minX + maxX + 1) / 2;
            var cy = (minY + maxY + 1) / 2;
            var left = Math.Clamp(cx - side / 2, 0, w - 1);
            var top = Math.Clamp(cy - side / 2, 0, h - 1);
            side = Math.Min(side, Math.Min(w - left, h - top));
            if (side <= 0) return src;

            // 裁剪结果落成独立位图，而不是 CroppedBitmap：
            // CroppedBitmap 只是个视图，会一直拽着 conv 和 src（256px 源图）不放。图标要进长期缓存，
            // 存视图等于把整张源图一起留住。拷成独立副本后源图能被回收，缓存条目只占裁剪后的实际大小。
            // 注意：像素逐点相同，视觉零差异；DPI 沿用源图，避免 WPF 按 DPI 缩放出偏差。
            var outStride = side * 4;
            var outPx = new byte[outStride * side];
            for (var row = 0; row < side; row++)
            {
                var srcOff = (top + row) * stride + left * 4;
                Buffer.BlockCopy(pixels, srcOff, outPx, row * outStride, outStride);
            }
            var independent = BitmapSource.Create(side, side, conv.DpiX, conv.DpiY,
                PixelFormats.Bgra32, null, outPx, outStride);
            independent.Freeze();
            return independent;
        }
        catch
        {
            return src;
        }
    }

    private static IntPtr TryGetJumboIcon(int index)
    {
        IImageList? list = null;
        try
        {
            var iid = IID_IImageList;
            if (SHGetImageList(SHIL_JUMBO, ref iid, out list) != 0 || list == null) return IntPtr.Zero;
            list.GetIcon(index, ILD_TRANSPARENT, out var hIcon);
            return hIcon;
        }
        catch
        {
            return IntPtr.Zero;
        }
        finally
        {
            if (list != null && Marshal.IsComObject(list)) Marshal.ReleaseComObject(list);
        }
    }

    private const uint FILE_ATTRIBUTE_NORMAL = 0x80;
    private const uint SHGFI_ICON = 0x100;
    private const uint SHGFI_LARGEICON = 0x0;
    private const uint SHGFI_SYSMALLICON = 0x1;
    private const uint SHGFI_SYSICONINDEX = 0x4000;
    private const int SHIL_JUMBO = 0x4;
    private const int ILD_TRANSPARENT = 0x1;

    private static readonly Guid IID_IImageList = new("46EB5926-582E-4017-9FDF-E8998DAA0950");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes,
        ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("shell32.dll")]
    private static extern int SHGetImageList(int iImageList, ref Guid riid, out IImageList? ppv);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [ComImport]
    [Guid("46EB5926-582E-4017-9FDF-E8998DAA0950")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IImageList
    {
        [PreserveSig] int Add(IntPtr hbmImage, IntPtr hbmMask);
        [PreserveSig] int ReplaceIcon(int i, IntPtr hicon);
        [PreserveSig] int SetOverlayImage(int iImage, int iOverlay);
        [PreserveSig] int Replace(int i, IntPtr hbmImage, IntPtr hbmMask);
        [PreserveSig] int AddMasked(IntPtr hbmImage, int crMask);
        [PreserveSig] int Draw(IntPtr pimldp);
        [PreserveSig] int Remove(int i);
        [PreserveSig] int GetIcon(int i, int flags, out IntPtr picon);
    }

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink
    {
    }

    /// <summary>
    /// IShellLink 的方法在接口里是有固定顺序的（vtable 顺序），中间用不到的也必须占着位，
    /// 否则 GetArguments 调到的就是别的方法。
    /// </summary>
    [ComImport]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int maxPath, IntPtr findData, uint flags);
        void GetIDList(out IntPtr idList);
        void SetIDList(IntPtr idList);
        void GetDescription([MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int maxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] StringBuilder dir, int maxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        void GetArguments([MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int maxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
    }

    [ComImport]
    [Guid("0000010b-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFile
    {
        void GetClassID(out Guid classId);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string fileName, uint mode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string? fileName, [MarshalAs(UnmanagedType.Bool)] bool remember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string fileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string fileName);
    }
}
