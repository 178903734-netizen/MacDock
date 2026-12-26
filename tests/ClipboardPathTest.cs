using System.IO;

namespace MacDockPrototype;

// 独立入口：只测 ClipboardPaths 纯解析，不启动 Dock、不碰真实剪贴板/桌面。
internal static class ClipboardPathTest
{
    static readonly string Log = Path.Combine(AppContext.BaseDirectory, "test.log");

    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        File.AppendAllText(Log, "OK  " + message + "\n");
    }

    static void Eq(string? actual, string? expected, string label) =>
        Check(actual == expected, label + $" (expected=[{expected}] actual=[{actual}])");

    public static int Main()
    {
        File.WriteAllText(Log, "");
        try
        {
            Run();
            return 0;
        }
        catch (Exception ex)
        {
            File.AppendAllText(Log, ex.ToString());
            return 1;
        }
    }

    static void Run()
    {
        Eq(ClipboardPaths.Normalize(@"C:\a\b.txt"), @"C:\a\b.txt", "plain drive path");
        Eq(ClipboardPaths.Normalize("\"C:\\a b\\setup.exe\""), @"C:\a b\setup.exe", "double-quoted path with space");
        Eq(ClipboardPaths.Normalize("'C:\\a.exe'"), @"C:\a.exe", "single-quoted path");
        Eq(ClipboardPaths.Normalize("file:///C:/a%20b.txt"), @"C:\a b.txt", "file uri decodes");
        Eq(ClipboardPaths.Normalize(@"\\server\share\file.txt"), @"\\server\share\file.txt", "UNC path");
        Eq(ClipboardPaths.Normalize("C:/a/b.txt"), "C:/a/b.txt", "forward slash drive path");
        Eq(ClipboardPaths.Normalize(@"%USERPROFILE%\clip-test.txt"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "clip-test.txt"),
            "environment variable expands");

        Eq(ClipboardPaths.Normalize("请打开 C:\\a.txt 看看"), null, "sentence containing a path is rejected");
        Eq(ClipboardPaths.Normalize("https://example.com/a.exe"), null, "web url rejected");
        Eq(ClipboardPaths.Normalize(@"a\b.txt"), null, "relative path rejected");
        Eq(ClipboardPaths.Normalize("/a/b.txt"), null, "root-relative path rejected");
        Eq(ClipboardPaths.Normalize(""), null, "empty rejected");
        Eq(ClipboardPaths.Normalize(null), null, "null rejected");
        Eq(ClipboardPaths.Normalize("just some ordinary clipboard text"), null, "ordinary text rejected");

        var lines = ClipboardPaths.ParseText("C:\\one.txt\r\nnot a path\r\nD:\\two.doc\r\nC:\\one.txt\r\n");
        Check(lines.Count == 2 && lines[0] == @"C:\one.txt" && lines[1] == @"D:\two.doc",
            "multi-line: junk skipped, duplicates removed [" + string.Join(" | ", lines) + "]");

        var many = ClipboardPaths.ParseText(string.Join("\n",
            Enumerable.Range(1, 9).Select(i => $@"C:\f{i}.txt")));
        Check(many.Count == ClipboardPaths.MaxCandidates,
            $"multi-line capped at {ClipboardPaths.MaxCandidates} (got {many.Count})");

        Check(ClipboardPaths.ParseText(null).Count == 0, "null text -> empty list");
        Check(ClipboardPaths.ParseText("ordinary words only").Count == 0, "ordinary text -> empty list");
    }
}
