using System.IO;
using System.Text.Json;

namespace MacDockPrototype;

/// <summary>
/// 「应用组」：用户把几个应用绑成一组，在台前调度里算一个单位 ——
/// 缩略图列里只占一张卡，点一下整组上舞台（每个成员一栏），最小化任一成员整组收回；
/// 而从 Dock / 开始菜单单独打开某个成员时只出现它自己，不影响组。
///
/// 单独存一个文件（%LOCALAPPDATA%\MacDockPrototype\sets.json），不和 dock.json（Dock 固定项）、
/// settings.json（外观开关）混在一起：这是用户数据，台前调度关掉再打开、Dock 重启、装新版本都要在。
///
/// 成员身份 = 窗口的 exe 完整路径（和 StageManager 的分组口径一致）。
/// 由此带来的限制：共用一个 exe 的应用分不开（UWP 都挂 ApplicationFrameHost.exe、
/// python 脚本应用都挂 pythonw.exe）—— 要么整体进组，要么都进不了。
/// </summary>
internal sealed class AppSets
{
    public sealed class Set
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        /// <summary>成员 exe 完整路径。顺序 = 舞台上从左到右的栏序，也是图标条的顺序。</summary>
        public List<string> Members { get; set; } = new();
        /// <summary>点组缩略图时，把没在运行的成员也启动起来（默认开）。</summary>
        public bool LaunchMissing { get; set; } = true;
    }

    public List<Set> Sets { get; set; } = new();

    /// <summary>当前生效的组定义（启动时 Load 一次，之后随增删改实时保存）。</summary>
    public static AppSets Current { get; private set; } = new();

    private static string FilePath => Path.Combine(AppSettings.DataDir, "sets.json");

    public static void Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var cfg = JsonSerializer.Deserialize<AppSets>(File.ReadAllText(FilePath));
                if (cfg?.Sets != null)
                {
                    // 手改 JSON 可能写出空 id / 重复 id / 空成员：读进来就洗一遍，
                    // 后面各处都能安心假设"id 唯一、成员非空"。
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var s in cfg.Sets)
                    {
                        if (string.IsNullOrWhiteSpace(s.Id) || !seen.Add(s.Id)) s.Id = Guid.NewGuid().ToString("N")[..8];
                        s.Members ??= new List<string>();
                        s.Members = s.Members.Where(m => !string.IsNullOrWhiteSpace(m))
                            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                        s.Name ??= "";
                    }
                    cfg.Sets.RemoveAll(s => s.Members.Count == 0);
                    Current = cfg;
                    return;
                }
            }
        }
        catch
        {
            // 配置损坏就当没有组，不要让台前调度起不来
        }
        Current = new AppSets();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(AppSettings.DataDir);
            File.WriteAllText(FilePath,
                JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // 写盘失败不影响本次运行（内存里的组照旧生效）
        }
    }

    /// <summary>这个 exe 属于哪个组（没有返回 null）。</summary>
    public Set? SetOf(string? exe)
    {
        if (string.IsNullOrEmpty(exe)) return null;
        foreach (var s in Sets)
            foreach (var m in s.Members)
                if (string.Equals(m, exe, StringComparison.OrdinalIgnoreCase)) return s;
        return null;
    }

    public Set? ById(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        return Sets.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.Ordinal));
    }

    /// <summary>
    /// 把 exe 加入一个组（setId 为空 = 新建一个只含它的组）。
    /// 一个应用最多属于一个组：先把它从原组里摘掉，原组因此变空就删掉。
    /// </summary>
    public Set Join(string exe, string? setId = null)
    {
        if (string.IsNullOrEmpty(exe)) throw new ArgumentException("exe 不能为空", nameof(exe));
        var cur = SetOf(exe);
        Set target;
        if (!string.IsNullOrEmpty(setId))
        {
            target = ById(setId) ?? throw new ArgumentException("组不存在", nameof(setId));
            if (cur != null && ReferenceEquals(cur, target)) return target;
        }
        else
        {
            if (cur != null) return cur;      // 已经在某个组里：不重复建组
            target = new Set { Id = Guid.NewGuid().ToString("N")[..8] };
            Sets.Add(target);
        }
        if (cur != null) cur.Members.RemoveAll(m => string.Equals(m, exe, StringComparison.OrdinalIgnoreCase));
        target.Members.Add(exe);
        target.Name = AutoName(target);
        Sets.RemoveAll(s => s.Members.Count == 0);
        Save();
        return target;
    }

    /// <summary>把 exe 从它所在的组里移出（组空了就删组）。</summary>
    public void RemoveMember(string exe)
    {
        var cur = SetOf(exe);
        if (cur == null) return;
        cur.Members.RemoveAll(m => string.Equals(m, exe, StringComparison.OrdinalIgnoreCase));
        cur.Name = AutoName(cur);
        Sets.RemoveAll(s => s.Members.Count == 0);
        Save();
    }

    /// <summary>解散整组（成员各自回到"单独应用"）。</summary>
    public void Dissolve(string? setId)
    {
        var s = ById(setId);
        if (s == null) return;
        Sets.Remove(s);
        Save();
    }

    /// <summary>exe 的显示名（文件名的可读化版本，例如 WeChat → WeChat）。</summary>
    public static string NameOf(string exe)
    {
        try
        {
            var n = Path.GetFileNameWithoutExtension(exe);
            return string.IsNullOrEmpty(n) ? "应用" : n;
        }
        catch { return "应用"; }
    }

    /// <summary>
    /// 组的显示名按成员自动拼（"微信 + Chrome"，多于两个时补" 等 N 个"）。
    /// 不给用户改名的入口，就不会出现"名字和数据对不上"的状态。
    /// </summary>
    private static string AutoName(Set s)
    {
        var names = s.Members.Select(NameOf).ToList();
        if (names.Count == 0) return "";
        if (names.Count <= 2) return string.Join(" + ", names);
        return names[0] + " + " + names[1] + $" 等 {names.Count} 个";
    }
}
