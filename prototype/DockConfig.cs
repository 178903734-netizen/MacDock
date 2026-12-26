using System.IO;
using System.Text.Json;

namespace MacDockPrototype;

/// <summary>
/// 用户固定项持久化（%LOCALAPPDATA%\MacDockPrototype\dock.json）。
/// 拖拽排序 / 拖入添加 / 拖出移除 / 右键固定 都写这里；启动时优先读它，
/// 没有配置（首次运行）才扫描桌面和开始菜单初始化一份。
/// </summary>
internal sealed class DockConfig
{
    public sealed class PinnedItem
    {
        public string Path { get; set; } = "";      // .lnk 或 .exe；python 脚本应用是解释器（pythonw.exe）
        public string Name { get; set; } = "";
        public string? Exe { get; set; }            // 解析出的目标 exe；python 脚本应用是脚本文件（= 身份）
        /// <summary>
        /// python 脚本应用才有：解释器后面的启动参数（脚本路径在里面）。
        /// 没有 Args 的固定项一律按老办法启动 —— 旧版存下的条目读进来也一样，不受影响。
        /// </summary>
        public string? Args { get; set; }
        public string? WorkDir { get; set; }        // 启动时的工作目录（脚本应用才有）
        /// <summary>文件项才有（"file"）：Path 是普通文件/文件夹，Exe 同为该路径，点击按文件打开而不是启动应用。
        /// 老配置没有这个字段、读回来为 null，按应用项处理，向后兼容。</summary>
        public string? Kind { get; set; }
    }

    [System.Text.Json.Serialization.JsonRequired]
    public List<PinnedItem> Pinned { get; set; } = new();

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsFirstRun { get; private init; }
    private static string FilePath => Path.Combine(AppSettings.DataDir, "dock.json");
    private static bool Valid(DockConfig data) => data.Pinned != null &&
        data.Pinned.All(p => p != null && !string.IsNullOrWhiteSpace(p.Path) && p.Name != null);

    public static DockConfig Load() =>
        ConfigFile.Load<DockConfig>(FilePath,Valid) ?? new DockConfig
        {
            IsFirstRun = !File.Exists(FilePath) && !File.Exists(FilePath + ".bak")
        };

    public bool Save() => ConfigFile.Save(FilePath,this,Valid);
}
