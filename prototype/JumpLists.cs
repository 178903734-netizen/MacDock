using System.Diagnostics;
using System.IO;
using System.Text;

namespace MacDockPrototype;

/// <summary>跳转列表里的一条任务（系统任务栏右键菜单里的"新建窗口"那类项）。</summary>
internal sealed record JumpItem(string Category, string Title, string Target, string Arguments, string WorkingDir)
{
    /// <summary>无名分类：Windows 自己把它显示成"任务"。</summary>
    public const string TasksCategory = "任务";
}

/// <summary>
/// 读系统跳转列表（Jump List），让 Dock 右键能给出和系统任务栏一样的菜单。
///
/// 为什么不用官方 API：<c>ICustomDestinationList</c> 的 CLSID 能 CoCreateInstance，但 QueryInterface 任何接口
/// 都只返回 IUnknown —— MSDN 也写明它只能通过任务栏的 ITaskbarList3 拿到，普通程序拿不到。
/// 而 <c>.customDestinations-ms</c> 也不是 OLE/CFB（实测 2317 个文件全是自定义格式，magic 是 02 00 00 00），
/// <c>StgOpenStorage</c> 直接失败。所以这里自己解析，格式已在本机实测验证：
///
/// <code>
/// 文件头 16 字节: version(4)=2 | 保留(4) | 0(4) | 保留(4)
/// 循环分类:
///   可选: WORD 字符数 + WCHAR[字符数] 分类名（UTF-16，无结尾 0）
///   DWORD 条目数
///   重复 条目数 次:
///     CLSID(16) = 00021401-0000-0000-C000-000000000046
///     DWORD 0x4C
///     ShellLink（标准 MS-SHLLINK，含 ExtraData 直到 size=0 的终止块）
/// </code>
///
/// 定位方式不靠文件名（那是 AppID 的哈希，逆向成本高且随版本变），而是**扫全部文件按条目目标 exe 路径建索引**，
/// 所以对任何软件都通用，不需要为哪个应用单独写规则。
/// </summary>
internal static class JumpLists
{
    private static readonly byte[] LnkClsid =
        { 0x01, 0x14, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46 };

    /// <summary>单个 exe 最多保留多少条，避免某个应用装了上千个 Chromium 测试 profile 时菜单炸掉。</summary>
    private const int MaxItemsPerExe = 40;

    private static volatile Dictionary<string, List<JumpItem>>? _index;
    private static int _building;

    private static string StoreDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Microsoft", "Windows", "Recent", "CustomDestinations");

    /// <summary>后台建索引（幂等）。挂在 Dock 现有的启动预热上，别让第一次右键等。</summary>
    public static void StartIndex()
    {
        if (_index != null) return;
        if (Interlocked.Exchange(ref _building, 1) == 1) return;
        _ = Task.Run(() =>
        {
            try { BuildIndex(); }
            catch (Exception ex) { RunLog.AppendFly("jumplist: index failed " + ex.Message); }
            finally { Interlocked.Exchange(ref _building, 0); }
        });
    }

    /// <summary>这个 exe 在系统跳转列表里的菜单项；没有就返回空（调用方静默只显示自带那几项）。</summary>
    public static IReadOnlyList<JumpItem> ForExe(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return Array.Empty<JumpItem>();
        var idx = _index ?? BuildIndex();
        if (idx == null) return Array.Empty<JumpItem>();
        return idx.TryGetValue(Normalize(exePath), out var list) ? list : Array.Empty<JumpItem>();
    }

    /// <summary>按分类分组，顺序：有名分类按首次出现顺序，无名分类（"任务"）排最后 —— 和系统任务栏一致。</summary>
    public static List<(string Category, List<JumpItem> Items)> Grouped(string? exePath)
    {
        var all = ForExe(exePath);
        var order = new List<string>();
        var map = new Dictionary<string, List<JumpItem>>(StringComparer.Ordinal);
        foreach (var it in all)
        {
            if (!map.TryGetValue(it.Category, out var l)) { l = new List<JumpItem>(); map[it.Category] = l; order.Add(it.Category); }
            l.Add(it);
        }
        var named = order.Where(c => c != JumpItem.TasksCategory).ToList();
        var result = new List<(string, List<JumpItem>)>();
        foreach (var c in named) result.Add((c, map[c]));
        if (map.TryGetValue(JumpItem.TasksCategory, out var tasks)) result.Add((JumpItem.TasksCategory, tasks));
        return result;
    }

    /// <summary>执行一条任务（等价于在系统任务栏的跳转列表里点它）。</summary>
    public static bool Launch(JumpItem item)
    {
        // MSIX / 商店应用（Claude、照片、计算器这类）装在 WindowsApps 下：包内 exe 不能直接
        // CreateProcess（报"拒绝访问"，用户看到的就是点了没反应），必须换成 AUMID 激活。
        // 实测：Claude_.../app/claude.exe 直启 3 次全失败，而 AUMID（Claude_pzs8sxrjxfjjc!Claude）
        // 走 AppsFolder.Activate 就能起来。有 AUMID 就先走它。
        var aumid = AppsFolder.AumidForExePath(item.Target);
        if (aumid != null)
        {
            if (AppsFolder.Activate(aumid, item.Arguments))
            {
                var argText = string.IsNullOrEmpty(item.Arguments) ? "（无参数）" : $" args=\"{item.Arguments}\"";
                RunLog.AppendFly($"jumplist: launch \"{item.Title}\" -> AUMID {aumid}{argText}（MSIX，包内 exe 直启会被拒）");
                return true;
            }
            // 带参数激活被拒：退回不带参数再试一次 —— 至少让窗口起来，别点了没反应
            if (!string.IsNullOrEmpty(item.Arguments) && AppsFolder.Activate(aumid, null))
            {
                RunLog.AppendFly($"jumplist: launch \"{item.Title}\" -> AUMID {aumid}（带参数激活失败，已忽略参数）");
                return true;
            }
        }

        try
        {
            var psi = new ProcessStartInfo(item.Target) { UseShellExecute = true };
            if (!string.IsNullOrEmpty(item.Arguments)) psi.Arguments = item.Arguments;
            if (!string.IsNullOrEmpty(item.WorkingDir) && Directory.Exists(item.WorkingDir))
                psi.WorkingDirectory = item.WorkingDir;
            Process.Start(psi);
            RunLog.AppendFly($"jumplist: launch \"{item.Title}\" -> {item.Target}");
            return true;
        }
        catch (Exception ex)
        {
            // 路径反查不到 AUMID（版本段数不对、或跳转列表给的是包内相对路径）时，按包名再试一次：
            // Claude_18.35363.0.0_x64__pzs8sxrjxfjjc → "Claude" → AppsFolder 里同名项。
            var byName = AppsFolder.AumidByName(PackageNameOf(item.Target) ?? item.Title);
            if (byName != null && byName != aumid && AppsFolder.Activate(byName))
            {
                RunLog.AppendFly($"jumplist: launch \"{item.Title}\" -> AUMID {byName}（exe 直启被拒后回退）");
                return true;
            }
            RunLog.AppendFly($"jumplist: launch failed \"{item.Title}\" {ex.Message}");
            return false;
        }
    }

    /// <summary>从 WindowsApps 路径取包名：Name_Version_Arch__PublisherId → Name。取不到返回 null。</summary>
    private static string? PackageNameOf(string path)
    {
        const string marker = @"\WindowsApps\";
        var idx = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;
        var rest = path[(idx + marker.Length)..];
        var slash = rest.IndexOf('\\');
        var full = slash > 0 ? rest[..slash] : rest;
        var us = full.IndexOf('_');
        return us > 0 ? full[..us] : null;
    }

    // ---------------- 索引 ----------------

    private static Dictionary<string, List<JumpItem>>? BuildIndex()
    {
        var dir = StoreDir;
        var map = new Dictionary<string, List<JumpItem>>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(dir)) { _index = map; return map; }

        string[] files;
        try { files = Directory.GetFiles(dir, "*.customDestinations-ms"); }
        catch { _index = map; return map; }

        var sw = Stopwatch.StartNew();
        // 先原样收下来（记下每条是否"干净"），扫完再统一筛 —— 筛的时候要知道这个 exe 有没有干净来源。
        var raw = new Dictionary<string, List<(JumpItem Item, bool Clean)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files)
        {
            byte[] d;
            try { d = File.ReadAllBytes(f); }
            catch { continue; }               // 正在被系统写，跳过这一轮
            try
            {
                foreach (var it in ParseFile(d))
                {
                    if (string.IsNullOrEmpty(it.Target)) continue;
                    var key = Normalize(it.Target);
                    if (!raw.TryGetValue(key, out var l)) { l = new List<(JumpItem, bool)>(); raw[key] = l; }
                    l.Add((it, !ReferencesTemp(it.Arguments)));
                }
            }
            catch { /* 单个文件坏掉不影响其它 */ }
        }

        int itemCount = 0;
        foreach (var (key, all) in raw)
        {
            // 同一个 exe 底下可能压着上千个 Chromium 测试/自动化 profile 的跳转列表文件
            // （本机 msedge.exe 就有 2192 个，参数全是 --user-data-dir="...\Temp\playwright..."）。
            // 它们和真 Edge 的菜单项标题各不相同，光靠去重去不掉 —— 只要这个 exe 有"干净"来源，
            // 就把指向临时目录的那批整条丢掉，否则右键菜单会被测试 profile 的垃圾项塞满。
            bool anyClean = false;
            foreach (var x in all) if (x.Clean) { anyClean = true; break; }

            var list = new List<JumpItem>();
            var best = new Dictionary<string, int>(StringComparer.Ordinal);
            var slot = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (it, clean) in all)
            {
                if (anyClean && !clean) continue;
                var dk = it.Category + "\u0001" + it.Title;
                var sc = Score(it.Arguments);
                if (best.TryGetValue(dk, out var old))
                {
                    // 同一条任务被多个实例各写了一遍：留参数最"干净"的那个（见 Score）。
                    if (sc > old) { best[dk] = sc; list[slot[dk]] = it; }
                    continue;
                }
                if (list.Count >= MaxItemsPerExe) continue;
                best[dk] = sc;
                slot[dk] = list.Count;
                list.Add(it);
                itemCount++;
            }
            if (list.Count > 0) map[key] = list;
        }

        RunLog.AppendFly($"jumplist: indexed {files.Length} files, {itemCount} items, {map.Count} exes in {sw.ElapsedMilliseconds}ms");
        _index = map;
        return map;
    }

    /// <summary>参数里指向临时目录 = 多半是自动化/测试实例留下的跳转列表，不是用户真正在用的那个。</summary>
    private static bool ReferencesTemp(string args)
    {
        if (string.IsNullOrEmpty(args)) return false;
        return args.IndexOf(@"\Temp\", StringComparison.OrdinalIgnoreCase) >= 0
            || args.IndexOf(@"\tmp\", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>
    /// 同一条任务被多个实例各写了一遍时该留哪个：参数越短越干净。
    /// 真 Edge 的"新建窗口"就是光秃秃的 <c>--edge-jumplist-new-window</c>，
    /// 而自动化实例会额外塞一串 <c>--user-data-dir="..."</c> 指到自己的 profile 上 —— 点了会开错 profile。
    /// </summary>
    private static int Score(string args)
    {
        var s = -(args?.Length ?? 0);
        if (args != null && ReferencesTemp(args)) s -= 1_000_000;
        return s;
    }

    private static string Normalize(string p)
    {
        try { return Path.GetFullPath(p.Trim().Trim('"')); }
        catch { return p.Trim(); }
    }

    // ---------------- 解析 ----------------

    private static IEnumerable<JumpItem> ParseFile(byte[] d)
    {
        // 条目用 24 字节签名定位，比"顺着上一个条目的长度往下走"稳 —— 实测按长度算会少算 6 字节。
        var entries = new List<int>();
        for (int i = 0; i + 40 <= d.Length; i++)
        {
            if (!Match(d, i, LnkClsid)) continue;
            if (d[i + 16] != 0x4C || d[i + 17] != 0 || d[i + 18] != 0 || d[i + 19] != 0) continue;
            if (!Match(d, i + 20, LnkClsid)) continue;
            entries.Add(i);
        }
        if (entries.Count == 0) yield break;

        int lower = 16;                 // 分类头不可能出现在文件头 16 字节里
        string cat = JumpItem.TasksCategory;
        for (int ei = 0; ei < entries.Count; ei++)
        {
            int e = entries[ei];
            int hardEnd = ei + 1 < entries.Count ? entries[ei + 1] : d.Length;

            // 分类头一定紧贴它的第一条条目：往前找一个"刚好结束在 e"的合法头。
            var name = FindCategoryHeader(d, lower, e);
            if (name != null) cat = name.Length == 0 ? JumpItem.TasksCategory : name;
            lower = e + 20;              // 下一个分类头至少在这条条目之后

            var it = ReadEntry(d, e + 20, hardEnd, cat);
            if (it != null) yield return it;
        }
    }

    /// <summary>往前找"恰好结束在 entryOffset"的分类头，返回分类名（空串 = 无名分类）。找不到返回 null。</summary>
    private static string? FindCategoryHeader(byte[] d, int lower, int entryOffset)
    {
        // 形式 A：WORD 字符数 + WCHAR[字符数] + DWORD 条目数
        for (int n = 1; n <= 64; n++)
        {
            int q = entryOffset - 6 - 2 * n;
            if (q < lower) break;
            if (U16(d, q) != n) continue;
            if (U32(d, entryOffset - 4) is var cnt && (cnt < 1 || cnt > 64)) continue;
            var sb = new StringBuilder(n);
            bool ok = true;
            for (int k = 0; k < n; k++)
            {
                char c = (char)U16(d, q + 2 + 2 * k);
                if (!TextChar(c)) { ok = false; break; }
                sb.Append(c);
            }
            if (ok) return sb.ToString();
        }
        // 形式 B：只有 DWORD 条目数（无名分类，Windows 显示成"任务"）
        int q2 = entryOffset - 4;
        if (q2 >= lower)
        {
            uint cnt = U32(d, q2);
            if (cnt >= 1 && cnt <= 64) return "";
        }
        return null;
    }

    private static JumpItem? ReadEntry(byte[] d, int linkStart, int hardEnd, string category)
    {
        if (linkStart + 72 > d.Length) return null;
        int p = linkStart + 16;
        uint flags = U32(d, p);
        p += 56;                                        // CLSID 之后的其余头字段

        if ((flags & 0x1) != 0)                         // HasLinkTargetIDList
        {
            if (p + 2 > d.Length) return null;
            ushort idSize = U16(d, p);
            p += 2 + idSize;
        }

        string target = "";
        if ((flags & 0x2) != 0)                         // HasLinkInfo
        {
            if (p + 28 > d.Length) return null;
            int li = p;
            uint liSize = U32(d, li);
            uint liHeader = U32(d, li + 4);
            uint localOff = U32(d, li + 16);
            if (localOff > 0 && li + localOff < d.Length) target = ReadCStr(d, (int)(li + localOff));
            if (target.Length == 0 && liHeader >= 0x24)
            {
                uint localOffU = U32(d, li + 28);
                if (localOffU > 0 && li + localOffU < d.Length) target = ReadCStrW(d, (int)(li + localOffU));
            }
            if (liSize < 28 || li + liSize > d.Length) return null;
            p = (int)(li + liSize);
        }

        bool uni = (flags & 0x80) != 0;
        string name = "", workDir = "", args = "";
        uint[] bits = { 0x4, 0x8, 0x10, 0x20, 0x40 };  // NAME / RELATIVE_PATH / WORKING_DIR / ARGUMENTS / ICON_LOCATION
        for (int i = 0; i < bits.Length; i++)
        {
            if ((flags & bits[i]) == 0) continue;
            if (p + 2 > d.Length) return null;
            ushort cnt = U16(d, p);
            p += 2;
            int bytes = uni ? cnt * 2 : cnt;
            if (p + bytes > d.Length) return null;
            var val = uni ? Enc16(d, p, cnt) : Enc8(d, p, cnt);
            p += bytes;
            if (i == 0) name = val;
            else if (i == 2) workDir = val;
            else if (i == 3) args = val;
        }

        if (target.Length == 0) return null;

        // 标题：这些条目上 HasName 几乎都是 false，真实标题藏在条目尾部的 1SPS 记录里，
        // 结构是"DWORD 字符数 + UTF-16 串 + 结尾 0"，而且串的起始偏移可能是奇数 —— 必须逐字节扫，不能按对齐扫。
        var title = name.Trim();
        if (title.Length == 0) title = ScanTitle(d, linkStart, Math.Min(hardEnd, d.Length));
        if (title.Length == 0) title = Path.GetFileName(target);

        return new JumpItem(category, title, target, args, workDir);
    }

    /// <summary>在 [from,to) 里找"长度前缀 + UTF-16 + 结尾 0"结构，返回最长的、不像路径的那个。</summary>
    private static string ScanTitle(byte[] d, int from, int to)
    {
        string best = "";
        for (int q = from; q + 6 <= to; q++)
        {
            uint n = U32(d, q);
            if (n < 2 || n > 300) continue;
            int s = q + 4;
            if (s + 2 * (int)n > to) continue;
            if (!TextChar(CharAt(d, s))) continue;               // 便宜的预筛，避免大量无效全量校验

            // 形式 A：n 含结尾 0
            if (CharAt(d, s + 2 * ((int)n - 1)) == 0)
            {
                var sb = new StringBuilder();
                bool ok = true;
                for (int k = 0; k < n - 1; k++)
                {
                    char c = CharAt(d, s + 2 * k);
                    if (!TextChar(c)) { ok = false; break; }
                    sb.Append(c);
                }
                if (ok) { var str = sb.ToString(); if (!LooksLikePath(str) && str.Length > best.Length) best = str; }
            }
            // 形式 B：n 不含结尾 0
            else if (s + 2 * (int)n + 2 <= d.Length && CharAt(d, s + 2 * (int)n) == 0)
            {
                var sb = new StringBuilder();
                bool ok = true;
                for (int k = 0; k < n; k++)
                {
                    char c = CharAt(d, s + 2 * k);
                    if (!TextChar(c)) { ok = false; break; }
                    sb.Append(c);
                }
                if (ok) { var str = sb.ToString(); if (!LooksLikePath(str) && str.Length > best.Length) best = str; }
            }
        }
        return best;
    }

    private static bool LooksLikePath(string s)
    {
        if (s.Length < 2) return true;
        if (s.Contains(":\\") || s.Contains(":/") || s.Contains('\\')) return true;
        if (s.StartsWith('%') || s.Contains(".exe") || s.Contains(".dll") || s.Contains(".tmp")) return true;
        return false;
    }

    private static bool TextChar(char c)
    {
        if (c < 0x20) return false;
        if (c == 0xFFFD) return false;
        if (c >= 0xE000 && c <= 0xF8FF) return false;     // 私用区：解析错位时最容易撞进来
        return true;
    }

    // ---------------- 小工具 ----------------

    private static bool Match(byte[] d, int i, byte[] pat)
    {
        if (i < 0 || i + pat.Length > d.Length) return false;
        for (int k = 0; k < pat.Length; k++) if (d[i + k] != pat[k]) return false;
        return true;
    }

    private static uint U32(byte[] d, int o) => o >= 0 && o + 4 <= d.Length ? BitConverter.ToUInt32(d, o) : 0;
    private static ushort U16(byte[] d, int o) => o >= 0 && o + 2 <= d.Length ? BitConverter.ToUInt16(d, o) : (ushort)0;
    private static char CharAt(byte[] d, int o) => o >= 0 && o + 1 < d.Length ? (char)(d[o] | (d[o + 1] << 8)) : (char)0;

    private static string Enc8(byte[] d, int p, int cnt)
    {
        var b = new byte[cnt];
        Array.Copy(d, p, b, 0, Math.Min(cnt, Math.Max(0, d.Length - p)));
        return Encoding.UTF8.GetString(b);
    }

    private static string Enc16(byte[] d, int p, int cnt)
    {
        var b = new byte[cnt * 2];
        Array.Copy(d, p, b, 0, Math.Min(b.Length, Math.Max(0, d.Length - p)));
        return Encoding.Unicode.GetString(b);
    }

    private static string ReadCStr(byte[] d, int o)
    {
        var sb = new StringBuilder();
        while (o < d.Length && d[o] != 0) { sb.Append((char)d[o]); o++; }
        return sb.ToString();
    }

    private static string ReadCStrW(byte[] d, int o)
    {
        var sb = new StringBuilder();
        while (o + 1 < d.Length)
        {
            char c = (char)(d[o] | (d[o + 1] << 8));
            if (c == 0) break;
            sb.Append(c);
            o += 2;
        }
        return sb.ToString();
    }
}
