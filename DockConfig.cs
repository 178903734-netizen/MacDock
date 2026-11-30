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
        public string Path { get; set; } = "";      // .lnk 或 .exe
        public string Name { get; set; } = "";
        public string? Exe { get; set; }            // 解析出的目标 exe
    }

    public List<PinnedItem> Pinned { get; set; } = new();

    private static string FilePath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MacDockPrototype", "dock.json");

    public static DockConfig Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var cfg = JsonSerializer.Deserialize<DockConfig>(json);
                if (cfg?.Pinned != null) return cfg;
            }
        }
        catch
        {
            // 配置损坏就当没有，回退到扫描
        }
        return new DockConfig();
    }

    public void Save()
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(FilePath,
                JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // 写入失败不影响 Dock 运行
        }
    }
}
