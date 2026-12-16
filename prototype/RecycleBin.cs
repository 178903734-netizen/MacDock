using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace MacDockPrototype;

/// <summary>
/// 每项单独请求回收。数量仅用于辅助诊断，成功依据是该项对应的 Windows 回收回执。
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

    /// <summary>由 Dock 在后台调用。Shell 文件操作须在 STA 上执行。</summary>
    public static Outcome MoveToRecycleBin(IEnumerable<string> paths, IntPtr ownerHwnd)
    {
        var list = paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var result = new Outcome();
        if (list.Count == 0)
        {
            result.Message = "没有可移到回收站的项目";
            return result;
        }
        foreach (var p in list)
        {
            var why = WhyCannotRecycle(p);
            if (why == null) continue;
            result.Refused = true;
            result.Message = why;
            return result;
        }

        void Execute()
        {
            try
            {
                var roots = list.Select(DriveRoot).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                result.ItemsBefore = roots.Sum(root => QueryItems(root));
                foreach (var path in list)
                {
                    if (!Path.Exists(path))
                    {
                        result.Message = $"找不到或无法访问 {Path.GetFileName(path)}。";
                        break;
                    }
                    bool ok = ShellRecycle.TryMove(path, ownerHwnd, out var detail);
                    RunLog.AppendFly($"trash: item {result.Moved + 1}/{list.Count} {detail}");
                    if (!ok)
                    {
                        result.Message = $"未确认 {Path.GetFileName(path)} 已回收，请核对原位置和回收站。";
                        break;
                    }
                    result.Moved++;
                }
                result.ItemsAfter = roots.Sum(root => QueryItems(root));
                result.Ok = result.Moved == list.Count;
            }
            catch (Exception ex)
            {
                result.Message = $"回收中断（0x{ex.HResult:X}），请核对原位置和回收站。";
            }
        }

        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA) Execute();
        else
        {
            var worker = new Thread(Execute) { IsBackground = true, Name = "MacDock.Recycle" };
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
            worker.Join();
        }
        result.Message = result.Ok ? $"已逐项确认 {result.Moved} 项进入回收站。" :
            $"已确认回收 {result.Moved}/{list.Count} 项。{result.Message}";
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
                    return "暂不支持设备路径或扩展路径，已取消";
                return "网络位置的文件无法放进回收站，已取消";
            }
            if (!Path.IsPathFullyQualified(path) || path.AsSpan(2).Contains(':'))
                return "请使用本机文件的完整路径";
            var root = DriveRoot(path);
            var full = Path.GetFullPath(path);
            if (full.Length == root.Length ||
                full.StartsWith(root + @"$Recycle.Bin\", StringComparison.OrdinalIgnoreCase) ||
                full.Equals(root + "$Recycle.Bin", StringComparison.OrdinalIgnoreCase))
                return "不能回收磁盘根目录或回收站本身";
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

    [StructLayout(LayoutKind.Sequential)]
    struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHQueryRecycleBinW(string? rootPath, ref SHQUERYRBINFO info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHEmptyRecycleBinW(IntPtr hwnd, string? rootPath, uint flags);

    const uint SHERB_NOCONFIRMATION = 0x00000001;
    const uint SHERB_NOPROGRESSUI = 0x00000002;
    const uint SHERB_NOSOUND = 0x00000004;
}
