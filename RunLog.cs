using System.Globalization;
using System.IO;

namespace MacDockPrototype;

/// <summary>运行期事实日志，供本版验证使用（截图脚本按窗口矩形定位鼠标）。</summary>
internal static class RunLog
{
    public static string Dir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MacDockPrototype");

    public static string File_ => Path.Combine(Dir, "run.log");

    public static void Write(IEnumerable<string> lines)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllLines(File_, lines, System.Text.Encoding.UTF8);
        }
        catch
        {
            // 日志失败不影响 Dock 本身
        }
    }

    /// <summary>动画/钩子诊断日志写在独立文件，避免被 run.log 的整份重写冲掉。</summary>
    public static void AppendFly(string line)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.AppendAllText(Path.Combine(Dir, "fly.log"),
                DateTime.Now.ToString("HH:mm:ss.fff") + " " + line + Environment.NewLine);
        }
        catch
        {
            // 日志失败不影响运行
        }
    }

    public static string F(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
}
