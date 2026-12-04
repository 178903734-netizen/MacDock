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

    public static List<PinnedApp> LoadPinned(int max)
    {
        // 优先用用户配置（拖拽排序 / 拖入添加 / 右键固定都写这里）
        var cfg = DockConfig.Load();
        if (cfg.Pinned.Count > 0)
        {
            var list = new List<PinnedApp>();
            foreach (var item in cfg.Pinned.Take(max))
            {
                var target = string.IsNullOrEmpty(item.Exe) && !string.IsNullOrEmpty(item.Path)
                    ? ResolveTarget(item.Path)
                    : item.Exe;
                list.Add(new PinnedApp
                {
                    ShortcutPath = item.Path,
                    Name = item.Name,
                    TargetExe = target,
                    Icon = IconForPath(target ?? item.Path)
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

    private static List<string> Scan()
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
                    IgnoreInaccessible = true
                });
            }
            catch { continue; }

            foreach (var f in files)
            {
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

    // ---------- 图标 ----------

    // 共享图标缓存：Dock / 启动台 / 顶栏面板原先各自存一份 256px 图标（三个 Dictionary，永不清理），
    // 同一个应用要付三份内存。键都是"路径，忽略大小写"，语义完全一致，所以合并成一份。
    // 存进来的都是 Freeze 过的位图，跨线程共享安全；提取本身无状态，重复调用只是浪费 CPU。
    private static readonly Dictionary<string, ImageSource?> SharedIconCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object SharedIconLock = new();

    /// <summary>按路径取图标（带共享缓存）。Dock / 启动台 / 顶栏面板都走这里，不要再各自建缓存。</summary>
    public static ImageSource? IconForPathCached(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        lock (SharedIconLock)
        {
            if (SharedIconCache.TryGetValue(path, out var cached)) return cached;
        }
        // 提取在锁外做（SHGetFileInfo 几十毫秒，不能让别的线程等着）；重复提取只是多花 CPU，
        // 后写覆盖先写，结果一致。
        var icon = IconForPath(path);
        lock (SharedIconLock) SharedIconCache[path] = icon;
        return icon;
    }

    /// <summary>共享缓存里已有的图标（不触发提取）。用于"先同步贴缓存，再后台补缺"的路径。</summary>
    public static bool TryGetCachedIcon(string path, out ImageSource? icon)
    {
        lock (SharedIconLock) return SharedIconCache.TryGetValue(path, out icon);
    }

    /// <summary>把已提取的图标放进共享缓存（调用方自己提取过、想给别处复用时用）。</summary>
    public static void CacheIcon(string path, ImageSource? icon)
    {
        if (string.IsNullOrEmpty(path)) return;
        lock (SharedIconLock) SharedIconCache[path] = icon;
    }

    /// <summary>共享缓存当前条目数（诊断用）。</summary>
    public static int CachedIconCount
    {
        get { lock (SharedIconLock) return SharedIconCache.Count; }
    }

    public static ImageSource? IconForPath(string path)
    {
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

    [ComImport]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int maxPath, IntPtr findData, uint flags);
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
