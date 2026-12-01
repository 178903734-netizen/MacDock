using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace MacDockPrototype;

/// <summary>
/// 系统回收站操作（Dock 右侧那个垃圾桶全靠它）。
///
/// 关键约束：**只允许进回收站，绝不允许永久删除**。
///   · SHFileOperationW 用 FO_DELETE + FOF_ALLOWUNDO（= 移到回收站，可在回收站里还原）。
///   · 故意**不带** FOF_NOCONFIRMATION：正常情况下拖普通文件进来不会有任何弹窗；
///     只有"这个文件太大，回收站装不下"这种极端情况，系统才会问一句，用户可以取消——
///     带 NOCONFIRMATION 反而会在同一情形下静默永久删除，那正是要避免的。
///   · 另外先判驱动器类型：网络位置 / U 盘这类地方 Windows 自己也不保证有回收站，
///     这类路径直接拒绝并给明确提示，而不是"删了就回不来"。
///
/// 每次操作前后都读一次 SHQueryRecycleBin 的条目数，写进日志 —— 这是"真的进了回收站"的硬证据。
/// </summary>
internal static class RecycleBin
{
    public sealed class Outcome
    {
        public bool Ok;
        public string Message = "";
        public int Moved;
        public long ItemsBefore;
        public long ItemsAfter;
        public bool Refused;
        public override string ToString() =>
            $"ok={Ok} refused={Refused} moved={Moved} items={ItemsBefore}->{ItemsAfter} msg={Message}";
    }

    // ---------------- 公开操作 ----------------

    /// <summary>把一批路径移到回收站。UI 线程可调用（小文件是毫秒级），调用方自行决定要不要放后台。</summary>
    public static Outcome MoveToRecycleBin(IEnumerable<string> paths, IntPtr ownerHwnd)
    {
        var list = paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var result = new Outcome();
        if (list.Count == 0)
        {
            result.Message = "没有可移到回收站的项目";
            return result;
        }

        // ① 驱动器检查：只有固定磁盘才保证有回收站
        foreach (var p in list)
        {
            var why = WhyCannotRecycle(p);
            if (why == null) continue;
            result.Refused = true;
            result.Message = why;
            return result;
        }

        var existing = list.Where(p => File.Exists(p) || Directory.Exists(p)).ToList();
        if (existing.Count == 0)
        {
            result.Message = "文件已经不在了";
            return result;
        }

        var roots = existing.Select(DriveRoot).Where(r => r.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        result.ItemsBefore = roots.Sum(r => QueryItems(r));

        var op = new SHFILEOPSTRUCT
        {
            hwnd = ownerHwnd,
            wFunc = FO_DELETE,
            // 多个路径用 '\0' 分隔、末尾再来一个 '\0'（这是 SHFileOperation 的老式约定）
            pFrom = string.Join("\0", existing) + "\0\0",
            fFlags = FOF_ALLOWUNDO | FOF_SILENT | FOF_NOERRORUI,
        };
        var hr = SHFileOperationW(ref op);
        result.ItemsAfter = roots.Sum(r => QueryItems(r));

        if (hr != 0 || (op.fAnyOperationsAborted & 0xFFFF) != 0)
        {
            result.Message = hr != 0 ? $"系统拒绝了这个操作（错误码 0x{hr:X}）" : "操作被取消了";
            return result;
        }

        // ② 用文件系统的真实状态确认：源文件必须已经不在了
        var gone = existing.Count(p => !File.Exists(p) && !Directory.Exists(p));
        result.Moved = gone;
        if (gone == 0)
        {
            result.Message = "文件没有被移走（可能被占用）";
            return result;
        }
        result.Ok = true;
        result.Message = gone == existing.Count ? "已移到回收站" : $"移到回收站 {gone}/{existing.Count}";
        return result;
    }

    /// <summary>这条路径为什么不能进回收站；能进返回 null。</summary>
    public static string? WhyCannotRecycle(string path)
    {
        try
        {
            // UNC（\\server\share）不是盘符，DriveInfo 会直接抛；先单独认掉
            if (path.StartsWith(@"\\", StringComparison.Ordinal))
            {
                if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
                    return path.Contains("UNC", StringComparison.OrdinalIgnoreCase) ? "网络位置的文件无法放进回收站，已取消" : null;
                return "网络位置的文件无法放进回收站，已取消";
            }
            var root = DriveRoot(path);
            if (root.Length == 0) return "路径不在任何磁盘上";
            var type = new DriveInfo(root).DriveType;
            return type switch
            {
                DriveType.Fixed => null,
                DriveType.Removable => "U 盘/移动磁盘上的文件无法放进回收站，已取消",
                DriveType.Network => "网络位置的文件无法放进回收站，已取消",
                DriveType.CDRom => "光驱上的文件无法放进回收站",
                _ => "这个磁盘上不支持回收站，已取消",
            };
        }
        catch (Exception ex)
        {
            return "无法确认磁盘类型（" + ex.Message + "）";
        }
    }

    /// <summary>回收站里的条目数（数字大了可能不准，这里只用来做"前后对比"）。</summary>
    public static long QueryItems(string rootPath = "")
    {
        try
        {
            var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
            var hr = SHQueryRecycleBinW(string.IsNullOrEmpty(rootPath) ? null : rootPath, ref info);
            return hr == 0 ? info.i64NumItems : -1;
        }
        catch { return -1; }
    }

    /// <summary>清空回收站（调用方负责先问用户，这里不打任何弹窗）。</summary>
    public static int Empty()
    {
        try { return SHEmptyRecycleBinW(IntPtr.Zero, null, SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND); }
        catch { return -1; }
    }

    /// <summary>打开回收站窗口（等同双击桌面图标）。</summary>
    public static void Open()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("shell:RecycleBinFolder")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex) { RunLog.AppendFly("trash: open recycle bin failed " + ex.Message); }
    }

    static string DriveRoot(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full) ?? "";
            return root;
        }
        catch { return ""; }
    }

    // ---------------- P/Invoke ----------------

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        public int fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHFileOperationW(ref SHFILEOPSTRUCT op);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHQueryRecycleBinW(string? rootPath, ref SHQUERYRBINFO info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHEmptyRecycleBinW(IntPtr hwnd, string? rootPath, uint flags);

    const uint FO_DELETE = 0x0003;
    const ushort FOF_ALLOWUNDO = 0x0040;
    const ushort FOF_SILENT = 0x0004;
    const ushort FOF_NOERRORUI = 0x0400;
    const uint SHERB_NOCONFIRMATION = 0x00000001;
    const uint SHERB_NOPROGRESSUI = 0x00000002;
    const uint SHERB_NOSOUND = 0x00000004;
}
