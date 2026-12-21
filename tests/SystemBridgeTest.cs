using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace MacDockPrototype;

/// <summary>
/// 系统通道 apps.open 的独立自检（StartupObject=SystemBridgeTest，不启动 Dock 本体、不抢单实例锁）。
/// 用 MACDOCK_SYSTEM_PIPE 起一条独立测试管道，和 Javis 侧一样按「一行 JSON 一问一答」真实走管道：
///   1) 没打开的经典 Win32 应用 → 启动 + 等到窗口 + 置前；
///   2) 已运行但最小化 → 还原置前，不重复起进程；
///   3) 已运行但窗口被藏起来（托盘/后台驻留）→ ShowWindow 回来并置前；
///   4) 安全边界：命令行壳/脚本被拒、缺文件/找不到名字明确报错、白名单外的动作被拒。
/// 结果写 test.log，退出码 0 = 全过。
/// </summary>
internal static class SystemBridgeTest
{
    static readonly string Log = Path.Combine(AppContext.BaseDirectory, "test.log");
    const string TestExe = @"C:\Windows\System32\charmap.exe";

    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("FAIL  " + message);
        File.AppendAllText(Log, "OK  " + message + "\n");
    }

    [STAThread]
    public static int Main(string[] args)
    {
        // --serve <秒数>：只起系统通道当常驻服务（测试管道 MacDockSystemServeTest），
        // 给 Javis 端做「open_app 兜底 → 真实 MacDock 代码」的管道端到端验证用。
        var serve = args.Length > 0 && string.Equals(args[0], "--serve", StringComparison.OrdinalIgnoreCase);
        var serveSecs = serve && args.Length > 1 && int.TryParse(args[1], out var sec) ? sec : 45;
        // 必须在第一次触碰 SystemBridge（静态字段初始化读这个环境变量）之前设置
        Environment.SetEnvironmentVariable("MACDOCK_SYSTEM_PIPE", serve ? "MacDockSystemServeTest" : "MacDockSystemTest-" + Environment.ProcessId);
        File.WriteAllText(Log, "");
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, e) =>
        {
            File.AppendAllText(Log, e.Exception.ToString());
            e.Handled = true;
            app.Shutdown(1);
        };
        app.Startup += async (_, _) =>
        {
            try
            {
                if (serve)
                {
                    SystemBridge.Start();
                    File.AppendAllText(Log, "serve " + SystemBridge.PipeName + " " + serveSecs + "s\n");
                    await Task.Delay(serveSecs * 1000);
                    app.Shutdown(0);
                    return;
                }
                await Test();
                app.Shutdown(0);
            }
            catch (Exception ex) { File.AppendAllText(Log, ex.ToString()); app.Shutdown(1); }
        };
        return app.Run();
    }

    /// <summary>同步一问一答（只能在后台线程调，别卡 UI 线程的消息泵）。</summary>
    static string AskSync(string json)
    {
        using var client = new NamedPipeClientStream(".", SystemBridge.PipeName, PipeDirection.InOut);
        client.Connect(4000);
        var bytes = Encoding.UTF8.GetBytes(json + "\n");
        client.Write(bytes, 0, bytes.Length);
        client.Flush();
        using var ms = new MemoryStream();
        var buf = new byte[4096];
        while (true)
        {
            var n = client.Read(buf, 0, buf.Length);
            if (n <= 0) break;
            ms.Write(buf, 0, n);
            var text = Encoding.UTF8.GetString(ms.ToArray());
            if (text.Contains('\n')) break;
        }
        return Encoding.UTF8.GetString(ms.ToArray()).Trim();
    }

    /// <summary>管道读写放后台线程：UI 线程必须留着跑消息泵，否则任务里的 STA/UI 调用会互相等死。</summary>
    static Task<string> AskAsync(string json) => Task.Run(() => AskSync(json));

    static async Task<(JsonElement Data, JsonElement Root)> OpenAsync(string exe, string name)
    {
        var payload = JsonSerializer.Serialize(new Dictionary<string, object?> { ["action"] = "apps.open", ["exe"] = exe, ["name"] = name });
        var raw = await AskAsync(payload);
        File.AppendAllText(Log, "reply " + raw + "\n");
        var root = JsonDocument.Parse(raw).RootElement.Clone();
        JsonElement data = default;
        if (root.TryGetProperty("data", out var d)) data = d;
        return (data, root);
    }

    static bool Flag(JsonElement data, string key) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;

    static IntPtr Hwnd(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("hwnd", out var v)) return IntPtr.Zero;
        return new IntPtr(v.TryGetInt64(out var n) ? n : 0);
    }

    static async Task Test()
    {
        Check(SystemBridge.PipeName != "MacDock.System.v1" && SystemBridge.PipeName.Length > 0,
            "测试用独立管道名（不碰主实例的 MacDock.System.v1）：" + SystemBridge.PipeName);
        SystemBridge.Start();
        await Task.Delay(300);

        Check(File.Exists(TestExe), "测试用经典 Win32 应用存在：" + TestExe);
        // 上一轮/手工开着的字符映射表会让「未打开 → 启动」这条断言失效：先关掉（系统小工具，没有未保存数据）
        foreach (var p in Process.GetProcessesByName("charmap"))
        {
            try { p.CloseMainWindow(); p.WaitForExit(1500); if (!p.HasExited) p.Kill(); } catch { /* 已退或无权 */ }
        }
        await Task.Delay(400);
        Check(Process.GetProcessesByName("charmap").Length == 0, "自检开始前清掉了残留的 charmap 进程");
        var preexisting = new HashSet<int>();

        // 1) 没打开 → 启动 + 窗口出现 + 置前
        var (data1, root1) = await OpenAsync(TestExe, "字符映射表");
        Check(root1.GetProperty("ok").GetBoolean(), "apps.open 启动未运行的应用返回 ok:true");
        Check(Flag(data1, "launched") && Flag(data1, "visible") && Flag(data1, "activated"), "apps.open 启动后窗口可见并已置前");
        var hwnd1 = Hwnd(data1);
        Check(hwnd1 != IntPtr.Zero && Native.IsWindowVisible(hwnd1) && !Native.IsIconic(hwnd1), "apps.open 返回的窗口句柄真实可见（hwnd=" + hwnd1 + "）");
        Check(Flag(data1, "foreground"), "apps.open 启动后窗口在前台（前台进程 = 目标进程）");
        var pid1 = data1.GetProperty("pid").GetInt32();

        // 2) 已运行但最小化 → 还原置前，不再起新进程
        Native.MinimizeWindow(hwnd1);
        Check(Native.IsIconic(hwnd1), "先把字符映射表最小化");
        var (data2, root2) = await OpenAsync(TestExe, "字符映射表");
        Check(root2.GetProperty("ok").GetBoolean() && Flag(data2, "activated") && !Flag(data2, "launched"),
            "apps.open 对已运行（最小化）的应用：还原并置前，没有重复启动");
        Check(!Native.IsIconic(hwnd1) && Native.IsWindowVisible(hwnd1), "最小化的窗口被还原成可见");
        Check(Flag(data2, "foreground"), "还原后窗口在前台");
        Check(Process.GetProcessesByName("charmap").Count(p => !preexisting.Contains(p.Id)) == 1, "没有多起第二个 charmap 进程");

        // 3) 已运行但窗口隐藏（托盘/后台驻留形态）→ 显示回来并置前
        // 隐藏可能被目标线程异步处理：轮询 2.5 秒等它生效（必要时再发一次 SW_HIDE），并把状态写进日志
        for (var i = 0; i < 25 && Native.IsWindowVisible(hwnd1); i++)
        {
            if (i % 8 == 0) Native.ShowWindow(hwnd1, 0); // SW_HIDE
            await Task.Delay(100);
        }
        File.AppendAllText(Log, "hide-state visible=" + Native.IsWindowVisible(hwnd1) + " iconic=" + Native.IsIconic(hwnd1) + "\n");
        Check(!Native.IsWindowVisible(hwnd1), "先把字符映射表的窗口藏起来（IsWindowVisible=false）");
        var (data3, root3) = await OpenAsync(TestExe, "字符映射表");
        Check(root3.GetProperty("ok").GetBoolean() && Flag(data3, "visible") && Flag(data3, "activated"),
            "apps.open 对隐藏窗口的应用：ShowWindow 回来并置前");
        Check(Native.IsWindowVisible(hwnd1) && Flag(data3, "foreground"), "隐藏窗口恢复后可见且在前台");

        // 4) 安全边界与失败路径
        var rawCmd = await AskAsync(JsonSerializer.Serialize(new Dictionary<string, object?> { ["action"] = "apps.open", ["exe"] = @"C:\Windows\System32\cmd.exe" }));
        var rootCmd = JsonDocument.Parse(rawCmd).RootElement;
        Check(rootCmd.GetProperty("ok").GetBoolean() == false && rootCmd.GetProperty("error").GetString()!.Contains("exe 只接受"),
            "apps.open 拒绝命令行壳（cmd.exe），不接受非 .exe 路径");
        var rawRel = await AskAsync(JsonSerializer.Serialize(new Dictionary<string, object?> { ["action"] = "apps.open", ["exe"] = "notepad.exe" }));
        Check(JsonDocument.Parse(rawRel).RootElement.GetProperty("ok").GetBoolean() == false,
            "apps.open 拒绝相对 exe 名（只认绝对路径）");
        var rawMissing = await AskAsync(JsonSerializer.Serialize(new Dictionary<string, object?> { ["action"] = "apps.open", ["exe"] = @"C:\no-such-dir\no-such-app.exe" }));
        Check(JsonDocument.Parse(rawMissing).RootElement.GetProperty("ok").GetBoolean() == false,
            "apps.open 对不存在的 exe 返回 ok:false");
        var rawName = await AskAsync(JsonSerializer.Serialize(new Dictionary<string, object?> { ["action"] = "apps.open", ["name"] = "绝对不存在的应用zzz" }));
        Check(JsonDocument.Parse(rawName).RootElement.GetProperty("ok").GetBoolean() == false,
            "apps.open 按名字找不到商店应用时返回 ok:false");
        var rawEmpty = await AskAsync("{\"action\":\"apps.open\"}");
        Check(JsonDocument.Parse(rawEmpty).RootElement.GetProperty("ok").GetBoolean() == false,
            "apps.open 不带 exe/name 时返回 ok:false");
        var rawOther = await AskAsync("{\"action\":\"apps.exec\",\"exe\":\"calc.exe\"}");
        Check(JsonDocument.Parse(rawOther).RootElement.GetProperty("ok").GetBoolean() == false,
            "白名单之外的动作仍被拒绝");
        var rawList = await AskAsync("{\"action\":\"apps.list\"}");
        Check(JsonDocument.Parse(rawList).RootElement.GetProperty("ok").GetBoolean() == true,
            "原有 actions（apps.list）不受影响");

        // 收尾：只关掉这次自检启动的 charmap 进程
        foreach (var p in Process.GetProcessesByName("charmap"))
        {
            if (preexisting.Contains(p.Id)) continue;
            try { if (p.Id == pid1) p.Kill(); } catch { /* 已经退了 */ }
        }
        File.AppendAllText(Log, "DONE pid=" + pid1 + "\n");
    }
}
