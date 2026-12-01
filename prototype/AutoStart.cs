using Microsoft.Win32;

namespace MacDockPrototype;

/// <summary>
/// 开机自启：只写用户级 HKCU\Software\Microsoft\Windows\CurrentVersion\Run，
/// 不碰 HKLM、不建计划任务、不要管理员权限。
/// 命令行带双引号，路径里有空格也不会被截断；启动的是 WinExe，不会闪 cmd 黑窗。
/// </summary>
internal static class AutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>值名和第三方 MacDock 的条目区分开，避免互相覆盖。</summary>
    internal const string ValueName = "MacDockDesktop";

    /// <summary>当前进程的可执行路径（守护/自启都用它，换成安装目录后自动跟着变）。</summary>
    internal static string ExePath => Environment.ProcessPath ?? "";

    internal static string Command => string.IsNullOrEmpty(ExePath) ? "" : "\"" + ExePath + "\"";

    /// <summary>注册表里此刻是否已经是指向本 exe 的自启项。</summary>
    internal static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            var v = key?.GetValue(ValueName) as string;
            return !string.IsNullOrEmpty(v) && string.Equals(v.Trim(), Command, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>注册表里有没有同名值（哪怕指向别的路径，比如旧安装目录）。</summary>
    internal static bool HasAnyEntry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string s && s.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    internal static bool Set(bool on)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, true);
            if (key == null) return false;
            if (on)
            {
                if (string.IsNullOrEmpty(Command)) return false;
                key.SetValue(ValueName, Command, RegistryValueKind.String);
            }
            else if (key.GetValue(ValueName) != null)
            {
                key.DeleteValue(ValueName, false);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 启动时对齐一次：设置里开着就写/纠正路径（换安装目录后自动更新），
    /// 关着就把残留条目删掉。
    /// </summary>
    internal static void Sync()
    {
        if (AppSettings.Current.AutoStart) Set(true);
        else if (HasAnyEntry()) Set(false);
    }
}
