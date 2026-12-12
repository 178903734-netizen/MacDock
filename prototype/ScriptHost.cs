using System.IO;
using System.Text;

namespace MacDockPrototype;

/// <summary>
/// python 脚本应用的识别（纯逻辑，不碰 Win32；命令行、工作目录由 RunningApps 取了再传进来）。
///
/// 几个 Python 应用共用同一个 pythonw.exe，光看进程 exe 分不清是哪个应用。以前 Dock 把它们全并成一个
/// "pythonw"，固定下来的也只是光秃秃的解释器 —— 点击 = 启动一个没有脚本的 pythonw.exe，
/// 它一起来就自己退出，什么窗口都没有（用户 12-12 反馈："固定的 Python 应用点了打不开"）。
/// 所以脚本应用按**脚本文件**认：命令行里第一个不是选项、而且确实在磁盘上的参数。
/// </summary>
internal static class ScriptHost
{
    /// <summary>这个进程是不是 Python 解释器（python / pythonw / python3 / python3.12 / py …）。</summary>
    public static bool IsHost(string processPath)
    {
        var stem = Path.GetFileNameWithoutExtension(processPath).ToLowerInvariant();
        if (stem == "py") return true;
        if (!stem.StartsWith("python", StringComparison.Ordinal)) return false;
        // "python" 后面只允许跟 w 和版本号：pythonw / python3 / python3.12。"python-center" 这种不算。
        foreach (var c in stem[6..])
            if (c != 'w' && !char.IsAsciiDigit(c) && c != '.') return false;
        return true;
    }

    /// <summary>命令行里去掉开头的 exe（argv[0]）剩下的部分，引号原样保留 —— 启动时原样传回去。</summary>
    public static string CommandLineTail(string commandLine)
    {
        var i = 0;
        while (i < commandLine.Length && (commandLine[i] == ' ' || commandLine[i] == '\t')) i++;
        if (i >= commandLine.Length) return "";
        if (commandLine[i] == '"')
        {
            var end = commandLine.IndexOf('"', i + 1);
            return end < 0 ? "" : commandLine[(end + 1)..].TrimStart();
        }
        while (i < commandLine.Length && commandLine[i] != ' ' && commandLine[i] != '\t') i++;
        return commandLine[i..].TrimStart();
    }

    /// <summary>
    /// 按 CommandLineToArgvW 的规则切分参数：引号成对开关，引号里紧挨着的两个引号算一个普通引号，
    /// 反斜杠只在紧挨着引号时才特殊（12-12 拿系统自己的切分结果逐条对照过）。
    /// </summary>
    public static List<string> SplitArgs(string args)
    {
        var result = new List<string>();
        var i = 0;
        while (i < args.Length)
        {
            while (i < args.Length && (args[i] == ' ' || args[i] == '\t')) i++;
            if (i >= args.Length) break;

            var sb = new StringBuilder();
            var quoted = false;
            while (i < args.Length)
            {
                var c = args[i];
                if (c == '\\')
                {
                    var start = i;
                    while (i < args.Length && args[i] == '\\') i++;
                    var n = i - start;
                    if (i < args.Length && args[i] == '"')
                    {
                        sb.Append('\\', n / 2);
                        if (n % 2 == 1) sb.Append('"');        // 奇数个：多出来的那个反斜杠把引号转义成普通字符
                        else quoted = !quoted;                 // 偶数个：引号是分隔符
                        i++;
                    }
                    else sb.Append('\\', n);
                    continue;
                }
                if (c == '"')
                {
                    if (quoted && i + 1 < args.Length && args[i + 1] == '"')
                    {
                        sb.Append('"');                        // 引号里的 ""：一个普通引号，还在引号里
                        i += 2;
                        continue;
                    }
                    quoted = !quoted;
                    i++;
                    continue;
                }
                if (!quoted && (c == ' ' || c == '\t')) break;
                sb.Append(c);
                i++;
            }
            result.Add(sb.ToString());
        }
        return result;
    }

    /// <summary>后面跟一个值的解释器选项：它们的下一个参数不是脚本。</summary>
    private static readonly string[] OptionsWithValue = { "-x", "-w", "-q", "--check-hash-based-py-cs" };

    /// <summary>
    /// 从完整命令行里认出脚本应用。<paramref name="cwd"/> 是这个进程的工作目录（读不到传 null，
    /// 那时相对路径的脚本认不出来）。
    /// 返回"脚本文件的绝对路径 + 原样的启动参数"；不是脚本应用（-c 代码 / -m 模块 / 脚本文件找不到）返回 null，
    /// 调用方就按老办法对待（只认 pythonw.exe），不会比改动以前更差。
    /// </summary>
    public static (string Script, string Args)? Resolve(string commandLine, string? cwd)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return null;
        var args = CommandLineTail(commandLine);
        if (string.IsNullOrWhiteSpace(args)) return null;       // 光秃秃的解释器，没有脚本

        var expectValue = false;
        foreach (var arg in SplitArgs(args))
        {
            if (expectValue) { expectValue = false; continue; }
            if (arg.Length > 0 && arg[0] == '-')
            {
                // -c 代码 / -m 模块：后面跟的不是脚本文件（长选项都是 -- 开头，不会和它们撞）
                if (!arg.StartsWith("--", StringComparison.Ordinal) &&
                    (arg.StartsWith("-c", StringComparison.Ordinal) || arg.StartsWith("-m", StringComparison.Ordinal)))
                    return null;
                if (arg == "-") return null;                    // 脚本从标准输入读
                if (OptionsWithValue.Contains(arg.ToLowerInvariant())) expectValue = true;
                continue;                                       // 解释器自己的选项：-u / py 的 -3.12 …
            }
            var script = ExistingFile(arg, cwd);
            return script == null ? null : (script, args);
        }
        return null;
    }

    private static string? ExistingFile(string arg, string? cwd)
    {
        try
        {
            var path = arg;
            if (!Path.IsPathRooted(path))
            {
                if (string.IsNullOrEmpty(cwd)) return null;
                path = Path.Combine(cwd, path);
            }
            return File.Exists(path) ? Path.GetFullPath(path) : null;
        }
        catch
        {
            return null;        // 路径里有非法字符之类：当认不出来
        }
    }

    /// <summary>这些名字说明不了"是哪个应用"（脚本就叫 app.py / main.py），改用窗口标题当名字。</summary>
    private static readonly HashSet<string> GenericNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "app", "main", "run", "start", "gui", "launch", "launcher", "index", "server", "program", "__main__"
    };

    public static bool IsGenericName(string? scriptPath) =>
        !string.IsNullOrEmpty(scriptPath) && GenericNames.Contains(Path.GetFileNameWithoutExtension(scriptPath));

    /// <summary>Dock 上显示的名字：脚本文件名；脚本名太泛（app.py）就用窗口标题，没有标题才退回脚本名。</summary>
    public static string DisplayName(string scriptPath, string? windowTitle)
    {
        var stem = Path.GetFileNameWithoutExtension(scriptPath);
        if (!GenericNames.Contains(stem)) return stem;
        var title = windowTitle?.Trim();
        if (string.IsNullOrEmpty(title)) return stem;
        return title.Length > 48 ? title[..48] + "…" : title;
    }
}
