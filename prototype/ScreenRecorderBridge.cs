using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MacDockPrototype;

/// <summary>
/// 录屏软件（screen-recorder-demo）→ 顶栏红点的命名管道服务端。
///
/// 协议（两边一致，UTF-8 JSON 一行一条）：
///   录屏 → MacDock：{"type":"state","state":"recording|stopping|idle","elapsed":12,"hwnd":"123456"}
///   MacDock → 录屏：{"type":"stop"}
///
/// 设计取舍：
///   - 服务端固定一个实例、连上就独占；录屏软件断线（它退出/崩溃）立刻回到"没有红点"的状态，
///     所以顶栏永远只反映活着的录制，不需要心跳超时那套。
///   - 状态只记最后一条：顶栏每秒会被刷一次（elapsed 在走），不需要队列。
///   - 录屏软件自己会重连（5 秒一次），这边只管"accept → 读 → 断开 → 再 accept"。
/// </summary>
internal static class ScreenRecorderBridge
{
    const string PipeName = "MacDockScreenRecorder";

    static readonly object Sync = new();
    static StreamWriter? _writer;
    static volatile bool _connected;
    static RecorderState? _last;
    static int _started;

    /// <summary>状态或连接变化（在后台线程上触发，订阅方自己 BeginInvoke 回 UI 线程）。</summary>
    public static event Action? Changed;

    public static bool Connected => _connected;

    /// <summary>最近一条上报；断开时清空。</summary>
    public static RecorderState? Last => _last;

    /// <summary>录制中那扇浮窗的 HWND：台前调度据此把它排除在外（待机时为 0，不干预）。</summary>
    public static long RecordingHwnd { get; private set; }

    public static bool RecordingActive => _connected && _last is { } s && s.State == "recording";

    /// <summary>这扇窗口是不是"录制中的录屏浮窗"——只有真正在录的时候才认。</summary>
    public static bool IsRecordingOverlay(IntPtr hwnd)
        => RecordingActive && hwnd != IntPtr.Zero && hwnd.ToInt64() == RecordingHwnd;

    public static void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        _ = Task.Run(AcceptLoopAsync);
        RunLog.AppendFly("bridge: 命名管道服务已启动 " + PipeName);
    }

    static async Task AcceptLoopAsync()
    {
        // 同一个管道名只能有一个服务端：第二个 MacDock 进程（手动又开了一次 / 更新器拉起）
        // 硬抢会一直抛「所有的管道范例都在使用中」，日志刷屏还会让第一个进程的管道没人收。
        // 用命名互斥体排队：拿不到就老实等着，别每 300ms 撞一次。
        using var only = new Mutex(false, "MacDock.ScreenRecorderBridge.Server");
        var lastBusyLog = DateTime.MinValue;
        while (true)
        {
            try
            {
                if (!only.WaitOne(TimeSpan.FromSeconds(1)))
                {
                    await Task.Delay(500).ConfigureAwait(false); // 另一个进程在服务，本进程只待命
                    continue;
                }
            }
            catch (AbandonedMutexException) { /* 上一个进程崩了：互斥体归我 */ }

            NamedPipeServerStream? server = null;
            var held = true;
            try
            {
                server = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync().ConfigureAwait(false);

                var writer = new StreamWriter(server, new UTF8Encoding(false)) { AutoFlush = true };
                lock (Sync) { _writer = writer; }
                _connected = true;
                RunLog.AppendFly("bridge: 录屏软件已连上");
                Changed?.Invoke();

                await ReadLoopAsync(server).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // 同一类异常最多 15 秒记一条：管道忙/busy 是瞬态，刷屏只会把 fly.log 冲掉
                if (DateTime.UtcNow - lastBusyLog > TimeSpan.FromSeconds(15))
                {
                    lastBusyLog = DateTime.UtcNow;
                    RunLog.AppendFly("bridge: 管道异常 " + ex.Message);
                }
            }
            finally
            {
                lock (Sync) { _writer = null; }
                var was = _connected;
                _connected = false;
                _last = null;
                RecordingHwnd = 0;
                try { server?.Dispose(); } catch { /* 已经关了 */ }
                if (was)
                {
                    RunLog.AppendFly("bridge: 录屏软件断开，顶栏红点收起");
                    Changed?.Invoke();
                }
                if (held)
                {
                    try { only.ReleaseMutex(); } catch { /* 不属于本线程 */ }
                }
                await Task.Delay(300).ConfigureAwait(false); // 对端秒退时别空转
            }
        }
    }

    static async Task ReadLoopAsync(NamedPipeServerStream server)
    {
        using var reader = new StreamReader(server, new UTF8Encoding(false));
        while (true)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                RunLog.AppendFly("bridge: 读管道失败 " + ex.Message);
                return;
            }
            if (line == null) return; // 对端关了
            if (Apply(line)) Changed?.Invoke();
        }
    }

    /// <summary>解析一行状态；不是 state 消息就忽略（返回 false，不打扰顶栏）。</summary>
    static bool Apply(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return false;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String
                || type.GetString() != "state") return false;

            var state = root.TryGetProperty("state", out var s) && s.ValueKind == JsonValueKind.String
                ? s.GetString() ?? "idle" : "idle";
            double elapsed = 0;
            if (root.TryGetProperty("elapsed", out var e))
            {
                if (e.ValueKind == JsonValueKind.Number) elapsed = e.GetDouble();
                else if (e.ValueKind == JsonValueKind.String && double.TryParse(e.GetString(), out var parsed)) elapsed = parsed;
            }
            long hwnd = 0;
            if (root.TryGetProperty("hwnd", out var h))
            {
                var text = h.ValueKind == JsonValueKind.String ? h.GetString() : h.ToString();
                long.TryParse(text, out hwnd);
            }

            _last = new RecorderState(state, elapsed, hwnd);
            // 只有 recording 期间才认那个句柄：stopping / idle 一律恢复原样
            RecordingHwnd = state == "recording" ? hwnd : 0;
            return true;
        }
        catch
        {
            return false; // 半行/坏行丢掉，管道不断
        }
    }

    /// <summary>顶栏点了红点：告诉录屏软件"现在停"，收尾仍然由它自己做。</summary>
    public static void RequestStop()
    {
        StreamWriter? writer;
        lock (Sync) writer = _writer;
        if (writer == null) return;
        try
        {
            writer.WriteLine("{\"type\":\"stop\"}");
            writer.Flush();
            RunLog.AppendFly("bridge: 顶栏点了红点，已发 stop");
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("bridge: 发 stop 失败 " + ex.Message);
        }
    }
}

/// <summary>录屏软件上报的一条状态。</summary>
internal sealed record RecorderState(string State, double Elapsed, long Hwnd);
