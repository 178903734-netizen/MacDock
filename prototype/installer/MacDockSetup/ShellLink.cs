using System.Reflection;
using System.Runtime.InteropServices;

namespace MacDockSetup;

/// <summary>
/// 建 .lnk 快捷方式。用 WScript.Shell 的 CreateShortcut（系统自带，比手写 IShellLink
/// 的 COM 接口声明短得多，字段顺序错了也不会静默失败）。
/// 图标取目标 exe 里嵌的 MacDock.ico（ApplicationIcon），所以快捷方式显示的就是桌面那个图标。
/// </summary>
internal static class ShellLink
{
    internal static void Create(string lnkPath, string targetPath, string arguments,
        string iconPath, string workingDir, string description)
    {
        object? shell = null;
        object? shortcut = null;
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell")
                            ?? throw new InvalidOperationException("系统缺少 WScript.Shell，无法创建快捷方式");
            shell = Activator.CreateInstance(shellType)!;
            shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell,
                new object[] { lnkPath });

            var t = shortcut!.GetType();
            void Set(string name, object value) =>
                t.InvokeMember(name, BindingFlags.SetProperty, null, shortcut, new[] { value });

            Set("TargetPath", targetPath);
            if (!string.IsNullOrEmpty(arguments)) Set("Arguments", arguments);
            if (!string.IsNullOrEmpty(workingDir)) Set("WorkingDirectory", workingDir);
            if (!string.IsNullOrEmpty(iconPath)) Set("IconLocation", iconPath + ",0");
            if (!string.IsNullOrEmpty(description)) Set("Description", description);
            t.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
        }
        finally
        {
            if (shortcut != null && Marshal.IsComObject(shortcut)) Marshal.ReleaseComObject(shortcut);
            if (shell != null && Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell);
        }
    }
}
