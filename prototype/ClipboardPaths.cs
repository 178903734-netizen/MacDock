namespace MacDockPrototype;

/// <summary>
/// 把剪贴板纯文本解析成"整段（或逐行）就是路径"的候选。
/// 只认完整路径：普通句子、网址、相对路径一律不认，避免复制一段聊天文字就误触发。
/// 路径是否存在不在这里查（纯函数，方便单测）；Dock 那边在后台查 File/Directory.Exists。
/// </summary>
internal static class ClipboardPaths
{
    public const int MaxCandidates = 6;

    public static List<string> ParseText(string? text)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return result;
        foreach (var rawLine in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var p = Normalize(rawLine);
            if (p == null) continue;
            if (result.Any(x => string.Equals(x, p, StringComparison.OrdinalIgnoreCase))) continue;
            result.Add(p);
            if (result.Count >= MaxCandidates) break;
        }
        return result;
    }

    /// <summary>清洗单个候选；不像完整本地路径就返回 null。</summary>
    public static string? Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        // 去掉一层成对引号："C:\a b.exe" 或 'C:\a.exe'
        if (s.Length >= 2 && ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\'')))
            s = s[1..^1].Trim();
        if (s.Length == 0 || s.Length > 1024) return null;
        if (s.Any(c => c < ' ')) return null;
        if (s.Contains('"')) return null;   // 本地路径里不会有引号，出现多半是句子
        // file:///C:/... 或 file://服务器/共享
        if (s.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(s, UriKind.Absolute, out var uri) || uri == null ||
                !string.Equals(uri.Scheme, Uri.UriSchemeFile, StringComparison.OrdinalIgnoreCase)) return null;
            try { s = uri.LocalPath; } catch { return null; }
        }
        if (s.Contains("://", StringComparison.Ordinal)) return null;   // 网址不是本地路径
        s = Environment.ExpandEnvironmentVariables(s);
        if (!IsAcceptableRoot(s)) return null;
        return s;
    }

    private static bool IsAcceptableRoot(string s)
    {
        // 盘符绝对路径 C:\ 或 C:/
        if (s.Length >= 3 && char.IsLetter(s[0]) && s[1] == ':' && (s[2] == '\\' || s[2] == '/')) return true;
        // UNC \\server\share（\\?\ 长路径也走这条）
        if (s.StartsWith(@"\\", StringComparison.Ordinal)) return true;
        return false;
    }
}
