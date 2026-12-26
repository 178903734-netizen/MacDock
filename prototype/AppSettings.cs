using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MacDockPrototype;

internal enum StageOpenMode { Classic, Smart, Free }

/// <summary>
/// 设置中心持久化（%LOCALAPPDATA%\MacDockPrototype\settings.json）。
/// 和 DockConfig（固定项）分开放：设置是"外观/开关"，固定项是"用户数据"，
/// 重置外观不该把 Dock 上的图标一起清空。
/// 任何一处改完调用 Apply()（= Save + 广播 Changed），Dock 窗口和顶栏会立刻响应。
/// </summary>
internal sealed class AppSettings
{
    // ---- 外观 ----
    /// <summary>底座背景：dark / light / graphite / image（自定义图片）。</summary>
    public string BarStyle { get; set; } = "dark";
    /// <summary>自定义背景图片的绝对路径（选图时复制到设置目录，原图删了也不影响）。</summary>
    public string BarImage { get; set; } = "";
    /// <summary>自定义图片上的暗化遮罩 0..0.85，保证图标和放大气泡在亮图上还看得清。</summary>
    public double BarImageDim { get; set; } = 0.35;
    /// <summary>底座整体不透明度 0.55..1。</summary>
    public double BarOpacity { get; set; } = 1.0;

    // ---- 行为 ----
    /// <summary>
    /// 图标大小倍率（1.0 = 48 DIP 基准）。三档按"实际 DIP"定：
    /// 小 0.67≈32（等于旧版本被条宽上限压出来的样子，用户熟悉的尺寸）/ 中 0.83≈40 / 大 1.0≈48。
    /// 详见 SettingsWindow 里三个 Tag。
    /// </summary>
    public double IconScale { get; set; } = 0.83;
    /// <summary>悬停放大强度 0..1；0 = 关闭放大。</summary>
    public double Magnify { get; set; } = 1.0;
    /// <summary>开机自动启动（写入 HKCU\...\Run，见 AutoStart）。</summary>
    public bool SlimBar { get; set; } = true;
    public bool LiveIsland { get; set; } = true;
    public bool IslandMusic { get; set; } = true;
    public bool IslandRecorder { get; set; } = true;
    public bool IslandMiniCode { get; set; }
    public bool DesktopKeys { get; set; } = true;
    public bool DesktopArrivalCard { get; set; }
    public bool AlwaysShowDesktopStack { get; set; }
    public bool AutoStart { get; set; } = true;
    /// <summary>台前调度：只有一组窗口在舞台上，其余组缩成静态快照排在右侧（见 StageManager）。</summary>
    public bool StageManager { get; set; } = false;
    /// <summary>自由模式：新窗口和从 Dock 唤回的窗口临时叠在原布局上，点侧边卡片才切换。</summary>
    public bool StageFreeMode { get; set; }
    public bool StageSmartMode { get; set; }
    // 兼容已发布的自由模式开关，界面和调度器只读写互斥的三档模式。
    [JsonIgnore]
    public StageOpenMode StageMode
    {
        get => StageFreeMode ? StageOpenMode.Free : StageSmartMode ? StageOpenMode.Smart : StageOpenMode.Classic;
        set
        {
            StageFreeMode = value == StageOpenMode.Free;
            StageSmartMode = value == StageOpenMode.Smart;
        }
    }

    public List<string> StageFloatingApps { get; set; } = new();
    public static string StageModeHint(StageOpenMode mode) => mode switch
    {
        StageOpenMode.Smart => "录屏、计算器等小工具和从工作窗口点开的浏览器会临时悬浮，其他应用正常切换。",
        StageOpenMode.Free => "打开应用时保留当前布局。点侧边卡片切换工作，按住 Shift 点击可并排。",
        _ => "打开其他应用时收起当前布局。按住 Alt 点击 Dock 图标可临时打开。"
    };
    public bool AlwaysFloat(string exe) => StageFloatingApps.Contains(exe, StringComparer.OrdinalIgnoreCase);
    public void SetAlwaysFloat(string exe, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(exe)) return;
        StageFloatingApps.RemoveAll(x => string.Equals(x, exe, StringComparison.OrdinalIgnoreCase));
        if (enabled) StageFloatingApps.Add(exe);
    }

    public (string Header, Action Invoke) FloatingRuleItem(string exe)
    {
        var pinned = AlwaysFloat(exe);
        return (pinned ? "取消此应用始终悬浮" : "此应用始终悬浮打开", () =>
        {
            SetAlwaysFloat(exe, !pinned);
            Apply();
        });
    }
    /// <summary>台前调度缩略图列贴哪一侧：true = 右侧（舞台在左），false = 左侧（macOS 默认）。</summary>
    public bool StageStackRight { get; set; } = false;
    /// <summary>
    /// 点图标收起窗口：应用窗口在最前面时，再点一下它的 Dock 图标，整组窗口缩回图标里；
    /// 全部缩着时再点一下整组还原。默认关闭（关着时点图标和以前完全一样）。台前调度开着时不生效。
    /// </summary>
    public bool ClickIconCollapse { get; set; } = false;
    /// <summary>
    /// 最大化也像全屏一样：应用最大化铺满屏幕时，Dock / 顶栏 / 灵动岛自动隐藏，
    /// 主屏工作区临时放到整屏让窗口真正铺满；鼠标碰屏幕底边（顶栏是右下角）再唤出。默认关闭。
    /// </summary>
    public bool MaximizeAsFullscreen { get; set; } = false;
    /// <summary>复制文件/文件夹或纯路径文本时，在 Dock 右端显示临时图标（点击打开，右键可固定到 Dock）。
    /// 只在复制瞬间读剪贴板并校验路径存在，普通文字不会有任何反应。默认开，关掉后不再监听。</summary>
    public bool ClipboardDock { get; set; } = true;

    // ---- 顶栏 ----
    /// <summary>
    /// 顶栏上被隐藏的项（键见 <see cref="BarKeys"/>）：空 = 全部显示。
    /// 用"记隐藏"而不是"记显示"，这样老配置（没有这个字段）读回来就是原来全显示的样子。
    /// </summary>
    public List<string> BarHidden { get; set; } = new();

    /// <summary>
    /// 顶栏左侧那排快捷打开的小图标：用户在设置里自己添加的应用路径（.exe / .lnk 等）。
    /// 点了直接打开；已经在跑就把窗口唤到前台。空 = 这排暂时没有快捷图标
    /// （有通知的应用仍会自动补进来按原来的弹跳/呼吸/小点闪动）。
    /// </summary>
    public List<string> BarQuickApps { get; set; } = new();

    /// <summary>顶栏快捷图标最多显示多少个（再多会把顶栏撑满屏幕）。</summary>
    public const int MaxBarQuickApps = 8;

    /// <summary>
    /// 启动台里被用户右键「移出启动台」隐藏的应用身份键（优先 exe，无 exe 的 AUMID 用路径）。
    /// 记隐藏而不是记显示，老配置没有这个字段读回来就是全部显示。
    /// </summary>
    public List<string> LaunchpadHidden { get; set; } = new();

    /// <summary>添加/移除顶栏快捷应用（按路径去重，忽略大小写）。</summary>
    public bool AddBarQuickApp(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        path = path.Trim();
        BarQuickApps.RemoveAll(x => string.Equals(x, path, StringComparison.OrdinalIgnoreCase));
        if (BarQuickApps.Count >= MaxBarQuickApps) return false;
        BarQuickApps.Add(path);
        return true;
    }

    public void RemoveBarQuickApp(string path)
    {
        BarQuickApps.RemoveAll(x => string.Equals(x, path, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 已经用横幅提示过的版本号。同一个版本只打扰用户一次 ——
    /// 自动检查每 6 小时跑一次，没有这个字段就会每 6 小时弹一次同样的"有新版本"。
    /// </summary>
    public string LastUpdateNotified { get; set; } = "";

    /// <summary>顶栏可以单独显隐的项。顺序 = 设置里列的观察顺序。</summary>
    public static readonly (string Key, string Label, string Hint)[] BarKeys =
    {
        ("apps", "快捷应用图标", "顶栏左侧那排小图标：设置里自己添加的应用，点图标直接打开；有通知的应用会照旧在这里闪动"),
        ("overview", "桌面总览", "点开显示所有虚拟桌面布局的总览界面"),
        ("ime", "输入法", "中/英切换时变化的那个输入法图标"),
        ("wifi", "WiFi", "无线网络状态图标"),
        ("bt", "蓝牙", "蓝牙状态图标"),
        ("vol", "声音", "音量图标（点开是音量滑块）"),
        ("battery", "电池电量", "笔记本的电量百分比与充电状态（点开打开系统电源设置）；台式机没有电池，自动不显示"),
        ("taskbar", "任务栏开关", "点一下在 Dock 栏和 Windows 原生任务栏之间切换"),
        ("stage", "台前调度", "点一下开关台前调度（当前组在舞台，其余组缩到右侧堆叠；按住 Shift 点缩略图 = 与当前窗口并排）"),
        ("cc", "控制中心", "两组药丸图标，点开是控制中心"),
        ("rec", "录制中", "录屏软件正在录的时候出现的红点+计时（点它停止录制；平时不占位置）"),
        ("clock", "日期与时间", "顶栏最右边的时间，点开是通知中心"),
    };

    public bool BarShown(string key) => !BarHidden.Contains(key);

    public void SetBarShown(string key, bool shown)
    {
        BarHidden.Remove(key);
        if (!shown) BarHidden.Add(key);
    }

    public static string DataDir { get; } = ResolveDataDir();
    private static string ResolveDataDir()
    {
        var original = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MacDockPrototype");
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "isolated.profile"))) return original;
        var dir = Path.Combine(AppContext.BaseDirectory, "Profile");
        try
        {
            Directory.CreateDirectory(dir);
            foreach (var name in new[]{"settings.json","dock.json"})
            {
                var from=Path.Combine(original,name);
                var to=Path.Combine(dir,name);
                if (!File.Exists(to) && !File.Exists(to+".bak") && File.Exists(from))
                    File.Copy(from,to,false);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return dir;
    }

    public static string SettingsPath => Path.Combine(DataDir, "settings.json");

    public static string BackgroundDir => Path.Combine(DataDir, "backgrounds");

    /// <summary>当前生效的设置（启动时 Load 一次，之后由设置中心改）。</summary>
    public static AppSettings Current { get; private set; } = new();

    /// <summary>设置变化广播：Dock 窗口用来实时重画底座/图标。</summary>
    public static event Action? Changed;

    public static void Load()
    {
        Current = ConfigFile.Load<AppSettings>(SettingsPath, _ => true) ?? new AppSettings();
        Current.Clamp();
    }

    public bool Save() => ConfigFile.Save(SettingsPath,this, _ => true);
    private static bool _warned;

    /// <summary>保存并让所有窗口立刻应用。</summary>
    public void Apply()
    {
        Clamp();
        if (Save()) _warned = false;
        else if (!_warned)
        {
            _warned = true;
            System.Windows.MessageBox.Show("本次更改仅在当前会话生效。请检查可用磁盘空间和配置目录写入权限。", "MacDock 设置未保存");
        }
        try { Changed?.Invoke(); } catch { /* 订阅者异常不能影响设置本身 */ }
    }

    /// <summary>恢复默认值（外观 + 开关），但不碰 Dock 固定项。</summary>
    public void ResetToDefault()
    {
        BarStyle = "dark";
        BarImage = "";
        BarImageDim = 0.35;
        BarOpacity = 1.0;
        IconScale = 0.83;
        Magnify = 1.0;
        BarHidden.Clear();          // 顶栏图标显隐也属于"外观"，一起恢复成全部显示
        // AutoStart 保留用户选择，避免"恢复外观"把开机启动悄悄关掉
        Apply();
    }

    /// <summary>防止手改 JSON 写出越界值把 Dock 画歪。</summary>
    private void Clamp()
    {
        if (BarStyle is not ("dark" or "light" or "graphite" or "image")) BarStyle = "dark";
        BarImageDim = Math.Clamp(BarImageDim, 0, 0.85);
        BarOpacity = Math.Clamp(BarOpacity, 0.55, 1.0);
        IconScale = Math.Clamp(IconScale, 0.6, 1.1);
        Magnify = Math.Clamp(Magnify, 0, 1);
        if (StageFreeMode) StageSmartMode = false;
        StageFloatingApps = (StageFloatingApps ?? new()).Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        // 顶栏隐藏项：只认已知键，手改 JSON 写错不会让整排图标莫名消失
        BarHidden ??= new List<string>();
        BarHidden = BarHidden.Where(k => BarKeys.Any(b => b.Key == k)).Distinct().ToList();
        // 顶栏快捷应用：去掉空项、去重（忽略大小写），并限制数量
        BarQuickApps = (BarQuickApps ?? new List<string>())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxBarQuickApps).ToList();
        // 启动台隐藏名单：去空去重
        LaunchpadHidden = (LaunchpadHidden ?? new List<string>())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>自定义背景图是否可用（文件被删就走回预设色，不能画成空底座）。不写进 json。</summary>
    [JsonIgnore]
    public bool HasImage => BarStyle == "image" && !string.IsNullOrWhiteSpace(BarImage) && File.Exists(BarImage);
}
