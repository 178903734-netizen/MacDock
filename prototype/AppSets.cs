using System.IO;
using System.Text.Json;

namespace MacDockPrototype;

/// <summary>
/// 「应用组」：用户把几个应用绑成一组。模型（用户 12-13 定的）：
///  · 列里每个成员应用**各有自己的一张缩略图**，不管它在舞台上还是在列里 —— 点它只打开这一个应用；
///  · 整组都被最小化时，列里才多出**一张组卡片**：点它整组一起上舞台（每个成员一栏）；
///  · 「新建应用组」= 此刻舞台上同屏的那几个应用 + 右击的那个，建完当场并排。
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
        // 关闭一个成员后可以调整剩下的窗口，原组合的布局仍然保留。
        public Dictionary<int, SplitOptions> Layouts { get; set; } = new();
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
                    // 单成员组也一并清掉：它不出组卡，留着只会让右键菜单出现"移出应用组"这种怪状态（12-14 晚）
                    cfg.Sets.RemoveAll(s => s.Members.Count < 2);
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
    /// 新建一个组，成员一次给齐（顺序照给 = 舞台上从左到右的栏序）。
    /// 「新建应用组」= 此刻舞台上同屏的那几个应用 + 右击的那个 —— 只把右击的那个放进去的话，
    /// 舞台上原来那个应用不算组成员：它在列里没有缩略图，最小化也收不成一个组。
    /// 一个应用最多属于一个组：先把它从原组里摘掉，原组因此变空就删掉。
    /// </summary>
    public Set Create(IEnumerable<string> members)
    {
        var list = members.Where(m => !string.IsNullOrWhiteSpace(m))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count == 0) throw new ArgumentException("成员不能为空", nameof(members));
        var target = new Set { Id = Guid.NewGuid().ToString("N")[..8] };
        foreach (var exe in list)
            SetOf(exe)?.Members.RemoveAll(m => string.Equals(m, exe, StringComparison.OrdinalIgnoreCase));
        target.Members.AddRange(list);
        target.Name = AutoName(target);
        Sets.Add(target);
        // 同一个应用最多属于一个组：被摘走成员的原组如果只剩一个，也一并解散（12-14 晚）
        Sets.RemoveAll(s => s.Members.Count < 2);
        Save();
        return target;
    }

    /// <summary>
    /// 把 exe 加入一个已有的组。一个应用最多属于一个组：先把它从原组里摘掉，原组因此变空就删掉。
    /// </summary>
    public Set Join(string exe, string setId)
    {
        if (string.IsNullOrEmpty(exe)) throw new ArgumentException("exe 不能为空", nameof(exe));
        var target = ById(setId) ?? throw new ArgumentException("组不存在", nameof(setId));
        var cur = SetOf(exe);
        if (cur != null && ReferenceEquals(cur, target)) return target;
        cur?.Members.RemoveAll(m => string.Equals(m, exe, StringComparison.OrdinalIgnoreCase));
        target.Members.Add(exe);
        target.Name = AutoName(target);
        // 被摘走成员的原组只剩一个也解散（12-14 晚：不留单成员组）
        Sets.RemoveAll(s => s.Members.Count < 2);
        Save();
        return target;
    }

    /// <summary>
    /// 把 exe 从它所在的组里移出。**移出后只剩一个应用就直接解散这个组**（12-14 晚用户口径）：
    /// 单成员组没有意义 —— 列里不出组卡（`HasSetCard` 要求 ≥2 个成员），右键却还挂着"移出应用组"，
    /// 看起来就像"组还在但找不着"。剩下那个应用回到独立应用，它自己的缩略图照旧。
    /// </summary>
    public void RemoveMember(string exe)
    {
        var cur = SetOf(exe);
        if (cur == null) return;
        cur.Members.RemoveAll(m => string.Equals(m, exe, StringComparison.OrdinalIgnoreCase));
        cur.Name = AutoName(cur);
        Sets.RemoveAll(s => s.Members.Count < 2);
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
