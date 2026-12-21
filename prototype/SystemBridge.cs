using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;

namespace MacDockPrototype;

/// <summary>
/// Javis（本机 system 工具）→ MacDock 的白名单系统控制通道。
///
/// 协议（UTF-8 JSON 一行一条，命名管道 MacDock.System.v1，仅当前用户可连）：
///   请求  {"action":"volume.set","value":30}
///   应答  {"ok":true,"action":"volume.set","text":"音量已调到 30%","data":{"percent":30}}
///          {"ok":false,"action":"...","error":"原因"}
///
/// 设计取舍：
///   - 只认白名单动作（音量 / 亮度 / 蓝牙 / Wi-Fi / 勿扰 / 通知 / 后台应用 / 媒体），不提供任意命令执行；
///   - 一个连接一问一答：Javis 每次调用新开连接、拿到一行应答就关，服务端并发接几个没问题；
///   - 能力全部复用现有 SystemState / RunningApps / NotificationService / IslandMusic，不复制实现；
///   - MacDock 没启动时管道连不上，由调用方判成「MacDock 没在运行」，这里不做额外进程探测。
internal static class SystemBridge
{
    // 正式运行固定用 MacDock.System.v1；自检/独立进程验证可用 MACDOCK_SYSTEM_PIPE 指向另一条管道
    // （和 Javis 侧的 JAVIS_SYSTEM_PIPE 对应），不影响正在运行的主实例。
    public static readonly string PipeName = string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MACDOCK_SYSTEM_PIPE"))
        ? "MacDock.System.v1"
        : Environment.GetEnvironmentVariable("MACDOCK_SYSTEM_PIPE")!.Trim();
    const int MaxLineBytes = 8192;
    const int MaxServerInstances = 4;
    static readonly TimeSpan ActionTimeout = TimeSpan.FromSeconds(20);

    static int _started;
    static Dispatcher? ui;
    static IslandMusic? music;
    static volatile string? mediaError;

    public static void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        ui = Dispatcher.CurrentDispatcher;
        // 媒体控制自己拿一份 IslandMusic（不依赖灵动岛音乐卡片开关）：Control 走 SMTC，没有会话时退化为系统媒体键。
        try
        {
            music = new IslandMusic(() => { }, msg =>
            {
                mediaError = msg;
                RunLog.AppendFly("system-bridge: media " + msg);
            });
        }
        catch (Exception ex) { RunLog.AppendFly("system-bridge: media init failed " + ex.Message); }
        _ = Task.Run(AcceptLoopAsync);
        RunLog.AppendFly("system-bridge: 命名管道服务已启动 " + PipeName);
    }

    static async Task AcceptLoopAsync()
    {
        var lastLog = DateTime.MinValue;
        while (true)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(PipeName, PipeDirection.InOut, MaxServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync().ConfigureAwait(false);
                var conn = server;
                server = null; // 所有权交给处理任务；这里继续 accept 下一个
                _ = Task.Run(() => ServeAsync(conn));
            }
            catch (Exception ex)
            {
                if (DateTime.UtcNow - lastLog > TimeSpan.FromSeconds(15))
                {
                    lastLog = DateTime.UtcNow;
                    RunLog.AppendFly("system-bridge: 管道异常 " + ex.Message);
                }
                try { server?.Dispose(); } catch { /* 已经关了 */ }
                await Task.Delay(400).ConfigureAwait(false);
            }
        }
    }

    static async Task ServeAsync(NamedPipeServerStream server)
    {
        try
        {
            using (server)
            {
                var line = await ReadLineAsync(server).ConfigureAwait(false);
                if (line == null) return;
                var reply = await DispatchAsync(line).ConfigureAwait(false);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(reply);
                await server.WriteAsync(bytes).ConfigureAwait(false);
                await server.WriteAsync(new byte[] { (byte)'\n' }).ConfigureAwait(false);
                await server.FlushAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("system-bridge: 连接处理失败 " + ex.Message);
        }
    }

    /// <summary>读一行（到 \n 为止，不含 \n）；超过 MaxLineBytes 直接当坏请求丢掉。</summary>
    static async Task<string?> ReadLineAsync(Stream stream)
    {
        var buf = new byte[MaxLineBytes];
        var n = 0;
        var chunk = new byte[1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length)).ConfigureAwait(false);
            if (read <= 0) break;
            for (var i = 0; i < read; i++)
            {
                var b = chunk[i];
                if (b == (byte)'\n') return Encoding.UTF8.GetString(buf, 0, n);
                if (n >= buf.Length) throw new InvalidDataException("请求过长");
                buf[n++] = b;
            }
        }
        return n == 0 ? null : Encoding.UTF8.GetString(buf, 0, n);
    }

    static Dictionary<string, object?> Ok(string action, string text, object? data = null)
    {
        var reply = new Dictionary<string, object?> { ["ok"] = true, ["action"] = action, ["text"] = text };
        if (data != null) reply["data"] = data;
        return reply;
    }

    static Dictionary<string, object?> Fail(string action, string error) =>
        new() { ["ok"] = false, ["action"] = action, ["error"] = error };

    static async Task<Dictionary<string, object?>> DispatchAsync(string line)
    {
        var action = "";
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Fail(action, "请求必须是 JSON 对象");
            action = root.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String
                ? (a.GetString() ?? "").Trim() : "";
            if (action.Length == 0) return Fail(action, "缺少 action");
            Dictionary<string, object?> reply;
            try
            {
                reply = await HandleAsync(action, root).WaitAsync(ActionTimeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                reply = Fail(action, "操作超时（20 秒内没有完成）");
            }
            var ok = reply.TryGetValue("ok", out var v) && v is true;
            RunLog.AppendFly($"system-bridge: {action} -> {(ok ? "ok" : "fail " + (reply.TryGetValue("error", out var e) ? e : ""))}");
            return reply;
        }
        catch (JsonException)
        {
            return Fail(action, "请求不是合法的 JSON");
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("system-bridge: 处理失败 " + ex.Message);
            return Fail(action, "系统通道异常：" + ex.Message);
        }
    }

    /* ── 参数读取 ── */

    static string Str(JsonElement req, string name, int max = 128)
    {
        if (!req.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String) return "";
        var s = (el.GetString() ?? "").Trim();
        return s.Length > max ? s[..max] : s;
    }

    static bool TryNumber(JsonElement req, string name, out double value)
    {
        value = 0;
        if (!req.TryGetProperty(name, out var el)) return false;
        if (el.ValueKind == JsonValueKind.Number) return el.TryGetDouble(out value);
        if (el.ValueKind == JsonValueKind.String)
            return double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        return false;
    }

    static bool TryValue(JsonElement req, out double value)
    {
        value = 0;
        return TryNumber(req, "value", out value) || TryNumber(req, "percent", out value) ||
               TryNumber(req, "level", out value) || TryNumber(req, "target", out value);
    }

    static bool? Bool(JsonElement req, string name)
    {
        if (!req.TryGetProperty(name, out var el)) return null;
        if (el.ValueKind == JsonValueKind.True) return true;
        if (el.ValueKind == JsonValueKind.False) return false;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var d)) return d != 0;
        if (el.ValueKind == JsonValueKind.String)
        {
            var s = (el.GetString() ?? "").Trim().ToLowerInvariant();
            if (s is "true" or "1" or "on" or "yes") return true;
            if (s is "false" or "0" or "off" or "no") return false;
        }
        return null;
    }

    static string Clip(string s, int max)
    {
        s ??= "";
        return s.Length <= max ? s : s[..max] + "…";
    }

    /* ── 动作分派（白名单） ── */

    static async Task<Dictionary<string, object?>> HandleAsync(string action, JsonElement req)
    {
        switch (action)
        {
            case "status":
            {
                var parts = new Dictionary<string, object?>();
                var texts = new List<string>();
                foreach (var sub in new[] { "volume.get", "brightness.get", "bluetooth.get", "wifi.get", "dnd.get", "media.get" })
                {
                    var r = await HandleAsync(sub, req).ConfigureAwait(false);
                    var key = sub.Split('.')[0];
                    if (r.TryGetValue("ok", out var okv) && okv is true && r.TryGetValue("data", out var d))
                    {
                        parts[key] = d;
                        if (r.TryGetValue("text", out var t) && t is string ts) texts.Add(ts);
                    }
                    else
                    {
                        var err = r.TryGetValue("error", out var e) && e is string es ? es : "读取失败";
                        parts[key] = new Dictionary<string, object?> { ["error"] = err };
                        texts.Add($"{key}：{err}");
                    }
                }
                return Ok(action, string.Join("；", texts), parts);
            }

            // ---- 音量 ----
            case "volume.get":
            {
                if (!SystemState.TryGetVolume(out var v)) return Fail(action, "读不到系统音量（没有可用的音频输出设备）");
                var p = Math.Round(v);
                return Ok(action, $"当前音量 {p:0}%", new Dictionary<string, object?> { ["percent"] = p });
            }
            case "volume.set":
            {
                if (!TryValue(req, out var raw)) return Fail(action, "volume.set 需要 value（0-100 的百分比）");
                var target = Math.Clamp(Math.Round(raw), 0, 100);
                if (!SystemState.TrySetVolume(target)) return Fail(action, "设置音量失败（没有可用的音频输出设备）");
                var read = SystemState.TryGetVolume(out var now);
                var shown = read ? Math.Round(now) : target;
                return Ok(action, $"音量已调到 {shown:0}%", new Dictionary<string, object?> { ["percent"] = shown });
            }

            // ---- 亮度（DDC/CI，首次查询常超时一次，重试一次）----
            case "brightness.get":
            {
                var (ok, v) = await Task.Run(() => ReadBrightness(0)).ConfigureAwait(false);
                if (!ok) return Fail(action, "当前显示器不支持亮度读取（外接显示器需要打开 DDC/CI）");
                var p = Math.Round(v);
                return Ok(action, $"当前亮度 {p:0}%", new Dictionary<string, object?> { ["percent"] = p });
            }
            case "brightness.set":
            {
                if (!TryValue(req, out var raw)) return Fail(action, "brightness.set 需要 value（0-100 的百分比）");
                var target = Math.Clamp(Math.Round(raw), 0, 100);
                var (ok, now) = await Task.Run(() =>
                {
                    if (!SystemState.TrySetBrightness(target)) return (false, 0d);
                    return (true, ReadBrightness(0) is { Item1: true } r ? r.Item2 : target);
                }).ConfigureAwait(false);
                if (!ok) return Fail(action, "设置亮度失败（当前显示器不支持 DDC/CI 亮度控制）");
                var shown = Math.Round(now);
                return Ok(action, $"亮度已调到 {shown:0}%", new Dictionary<string, object?> { ["percent"] = shown });
            }

            // ---- 蓝牙 ----
            case "bluetooth.get":
            {
                var on = await SystemState.GetBluetoothAsync().ConfigureAwait(false);
                if (on == null) return Fail(action, "没有读到蓝牙适配器");
                return Ok(action, on.Value ? "蓝牙已开启" : "蓝牙已关闭", new Dictionary<string, object?> { ["on"] = on.Value });
            }
            case "bluetooth.set":
            {
                var on = Bool(req, "on");
                if (on == null) return Fail(action, "bluetooth.set 需要 on（true 打开 / false 关闭）");
                if (!await SystemState.SetBluetoothAsync(on.Value).ConfigureAwait(false))
                    return Fail(action, on.Value ? "打开蓝牙失败" : "关闭蓝牙失败");
                var now = await SystemState.GetBluetoothAsync().ConfigureAwait(false);
                return Ok(action, on.Value ? "蓝牙已打开" : "蓝牙已关闭",
                    new Dictionary<string, object?> { ["on"] = now ?? on.Value });
            }
            case "bluetooth.devices":
            {
                var list = await SystemState.GetBluetoothDevicesAsync().ConfigureAwait(false);
                var devices = list.Select(d => new Dictionary<string, object?>
                {
                    ["name"] = d.Name,
                    ["connected"] = d.Connected,
                    ["address"] = d.Address == 0 ? "" : d.Address.ToString("X12"),
                    ["classic"] = d.IsClassic,
                }).ToList();
                var text = list.Count == 0
                    ? "没有已配对的蓝牙设备"
                    : string.Join("；", list.Select(d => $"{d.Name}{(d.Connected ? "(已连接)" : "(未连接)")}"));
                return Ok(action, text, new Dictionary<string, object?> { ["count"] = list.Count, ["devices"] = devices });
            }
            case "bluetooth.connect":
            {
                var on = Bool(req, "on") ?? true;
                var name = Str(req, "name");
                var address = Str(req, "address", 32);
                if (name.Length == 0 && address.Length == 0)
                    return Fail(action, "bluetooth.connect 需要 name（设备名）或 address（蓝牙地址）");
                var list = await SystemState.GetBluetoothDevicesAsync().ConfigureAwait(false);
                var hit = FindBtDevice(list, name, address);
                if (hit == null)
                {
                    var known = list.Count == 0 ? "（当前没有已配对设备）" : string.Join("、", list.Select(d => d.Name));
                    return Fail(action, $"没找到蓝牙设备「{name}{address}」；已配对的有：{known}");
                }
                var (ok, note) = await Task.Run(() => SystemState.SetBluetoothDeviceConnected(hit.Address, on)).ConfigureAwait(false);
                return ok
                    ? Ok(action, note, new Dictionary<string, object?> { ["name"] = hit.Name, ["on"] = on })
                    : Fail(action, note);
            }

            // ---- Wi-Fi ----
            case "wifi.get":
            {
                var st = await SystemState.ReadWifiStateAsync().ConfigureAwait(false);
                var text = st.RadioOn == false ? "Wi-Fi 已关闭"
                    : st.Connected ? $"已连接 Wi-Fi「{st.Ssid}」，信号 {st.Signal}%"
                    : "Wi-Fi 未连接";
                return Ok(action, text, new Dictionary<string, object?>
                {
                    ["radioOn"] = st.RadioOn,
                    ["connected"] = st.Connected,
                    ["ssid"] = st.Ssid,
                    ["signal"] = st.Signal,
                    ["interfaceName"] = st.InterfaceName,
                });
            }
            case "wifi.set":
            {
                var on = Bool(req, "on");
                if (on == null) return Fail(action, "wifi.set 需要 on（true 打开 / false 关闭）");
                if (!await SystemState.SetWifiRadioAsync(on.Value).ConfigureAwait(false))
                    return Fail(action, on.Value ? "打开 Wi-Fi 失败" : "关闭 Wi-Fi 失败");
                return Ok(action, on.Value ? "Wi-Fi 已打开" : "Wi-Fi 已关闭", new Dictionary<string, object?> { ["on"] = on.Value });
            }
            case "wifi.list":
            {
                // 先读系统缓存（通常已是最新）；几乎没有网络时才触发一次 WlanScan 再补读。
                var nets = await SystemState.ReadWifiNetworksAsync().ConfigureAwait(false);
                if (nets.Count <= 1)
                {
                    await SystemState.TriggerWifiScanAsync().ConfigureAwait(false);
                    for (var i = 0; i < 5; i++)
                    {
                        await Task.Delay(600).ConfigureAwait(false);
                        var again = await SystemState.ReadWifiNetworksAsync().ConfigureAwait(false);
                        if (again.Count > nets.Count) nets = again;
                        if (nets.Count > 1) break;
                    }
                }
                var arr = nets.Select(n => new Dictionary<string, object?>
                {
                    ["ssid"] = n.Ssid,
                    ["signal"] = n.Signal,
                    ["secure"] = n.Secure,
                    ["saved"] = n.Saved,
                }).ToList();
                var text = nets.Count == 0
                    ? "没有扫描到 Wi-Fi 网络"
                    : "可见 Wi-Fi：" + string.Join("；", nets.Take(12).Select(n => $"{n.Ssid}(信号{n.Signal}%{(n.Saved ? "，已保存" : "")})"));
                return Ok(action, text, new Dictionary<string, object?> { ["count"] = nets.Count, ["networks"] = arr });
            }
            case "wifi.connect":
            {
                var ssid = Str(req, "ssid");
                if (ssid.Length == 0) return Fail(action, "wifi.connect 需要 ssid");
                var ok = await SystemState.ConnectWifiAsync(ssid).ConfigureAwait(false);
                return ok
                    ? Ok(action, $"正在连接 Wi-Fi「{ssid}」", new Dictionary<string, object?> { ["ssid"] = ssid, ["connected"] = true })
                    : Fail(action, $"连接 Wi-Fi「{ssid}」失败：这个网络没有保存过配置（新网络要在 Windows 里先输密码），或被系统拒绝");
            }
            case "wifi.disconnect":
            {
                var ok = await SystemState.DisconnectWifiAsync().ConfigureAwait(false);
                return ok
                    ? Ok(action, "已断开当前 Wi-Fi", new Dictionary<string, object?> { ["connected"] = false })
                    : Fail(action, "断开 Wi-Fi 失败");
            }

            // ---- 勿扰 ----
            case "dnd.get":
            {
                var on = SystemState.GetDoNotDisturb();
                return Ok(action, on ? "勿扰已开启（通知被压制）" : "勿扰未开启", new Dictionary<string, object?> { ["on"] = on });
            }
            case "dnd.set":
            {
                var on = Bool(req, "on");
                if (on == null) return Fail(action, "dnd.set 需要 on（true 打开勿扰 / false 关闭）");
                if (!SystemState.SetDoNotDisturb(on.Value)) return Fail(action, "设置勿扰失败");
                return Ok(action, on.Value ? "勿扰已打开" : "勿扰已关闭", new Dictionary<string, object?> { ["on"] = on.Value });
            }

            // ---- 通知 ----
            case "notifications.list":
            {
                var (groups, platform, error, _) = await NotificationService.ReadAsync().ConfigureAwait(false);
                if (error != null) return Fail(action, "读取通知失败：" + error);
                var items = groups
                    .SelectMany(g => g.Items.Select(i => (g.App, Item: i)))
                    .OrderByDescending(x => x.Item.CreatedAt)
                    .Take(20)
                    .Select(x => new Dictionary<string, object?>
                    {
                        ["app"] = x.App,
                        ["title"] = Clip(x.Item.Title, 120),
                        ["body"] = Clip(x.Item.Body, 200),
                        ["time"] = x.Item.Time,
                    }).ToList();
                var text = items.Count == 0
                    ? "当前没有系统通知"
                    : $"共 {items.Count} 条通知：" + string.Join("；", items.Take(6).Select(i => $"{i["app"]}：{Clip((string)i["title"]!, 30)}"));
                return Ok(action, text, new Dictionary<string, object?> { ["count"] = items.Count, ["items"] = items });
            }

            // ---- 后台应用（RunningApps 枚举的窗口，按应用归并）----
            case "apps.list":
            {
                var wins = await OnUiAsync(() => RunningApps.Enumerate()).ConfigureAwait(false);
                var groups = wins
                    .GroupBy(w => w.ExePath, StringComparer.OrdinalIgnoreCase)
                    .Select(g =>
                    {
                        var first = g.First();
                        var name = first.Script is { } s ? Path.GetFileNameWithoutExtension(s.Path) : Path.GetFileNameWithoutExtension(first.ExePath);
                        var titles = g.Where(w => w.Title.Length > 0).Select(w => Clip(w.Title, 100)).Take(4).ToList();
                        return new Dictionary<string, object?>
                        {
                            ["app"] = string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(first.ExePath) : name,
                            ["exe"] = Path.GetFileName(first.ExePath),
                            ["windows"] = g.Count(),
                            ["allMinimized"] = g.All(w => w.Minimized),
                            ["titles"] = titles,
                        };
                    })
                    .Take(40)
                    .ToList();
                var text = groups.Count == 0
                    ? "当前没有可见的应用窗口"
                    : $"{groups.Count} 个应用在运行：" + string.Join("、", groups.Take(12).Select(a => $"{a["app"]}{(a["allMinimized"] is true ? "(最小化)" : "")}"));
                return Ok(action, text, new Dictionary<string, object?> { ["count"] = groups.Count, ["apps"] = groups });
            }

            // ---- 打开/置前应用（Javis open_app 自己搞不定时的兜底；复用 Dock 的找窗口 + Activate）----
            case "apps.open":
            {
                var exe = Str(req, "exe", 400);
                var name = Str(req, "name", 64);
                if (exe.Length == 0 && name.Length == 0)
                    return Fail(action, "apps.open 需要 exe（应用 .exe 的绝对路径）或 name（应用名）");
                if (exe.Length > 0 && !IsSafeExePath(exe))
                    return Fail(action, "apps.open 的 exe 只接受本机 .exe 绝对路径（不允许脚本解释器/命令行壳/高危系统工具）");
                var (openOk, openText, openData) = await Task.Run(() => OpenAppCore(exe, name)).ConfigureAwait(false);
                return openOk ? Ok(action, openText, openData) : Fail(action, openText);
            }

            // ---- 媒体 ----
            case "media.get":
            {
                var m = music;
                if (m == null) return Fail(action, "媒体控制没有初始化");
                var track = await OnUiAsync(() => m.Track).ConfigureAwait(false);
                if (track.Global)
                    return Ok(action, "当前没有正在播放的媒体会话", new Dictionary<string, object?>
                    {
                        ["hasSession"] = false, ["playing"] = false, ["source"] = "", ["title"] = "", ["artist"] = "",
                    });
                var desc = $"{track.Source}：{track.Title}{(track.Artist.Length > 0 ? " - " + track.Artist : "")}（{(track.Playing ? "播放中" : "已暂停")}）";
                return Ok(action, desc, new Dictionary<string, object?>
                {
                    ["hasSession"] = true,
                    ["playing"] = track.Playing,
                    ["source"] = track.Source,
                    ["title"] = track.Title,
                    ["artist"] = track.Artist,
                });
            }
            case "media.control":
            {
                var cmd = Str(req, "command", 32).ToLowerInvariant();
                int code;
                switch (cmd)
                {
                    case "next" or "next_track" or "skip_next" or "下一首": code = 1; break;
                    case "previous" or "prev" or "previous_track" or "skip_previous" or "上一首": code = -1; break;
                    case "" or "toggle" or "play_pause" or "playpause" or "play" or "pause" or "播放" or "暂停" or "播放暂停": code = 0; break;
                    default: return Fail(action, "media.control 的 command 只支持 toggle（播放/暂停）、next（下一首）、previous（上一首）");
                }
                var m = music;
                if (m == null) return Fail(action, "媒体控制没有初始化");
                mediaError = null;
                await OnUiAsync(async () => await m.Control(code)).ConfigureAwait(false);
                var err = mediaError;
                if (err != null) return Fail(action, err);
                var track = await OnUiAsync(() => m.Track).ConfigureAwait(false);
                var label = code switch { 1 => "下一首", -1 => "上一首", _ => "播放/暂停" };
                var state = track.Global ? "已发送系统媒体键" : $"{track.Source}：{track.Title}（{(track.Playing ? "播放中" : "已暂停")}）";
                return Ok(action, $"已执行媒体控制「{label}」，{state}", new Dictionary<string, object?>
                {
                    ["command"] = cmd.Length == 0 ? "toggle" : cmd,
                    ["hasSession"] = !track.Global,
                    ["playing"] = track.Playing,
                    ["source"] = track.Source,
                    ["title"] = track.Title,
                    ["artist"] = track.Artist,
                });
            }

            default:
                return Fail(action, "不支持的动作：只开放白名单（status / volume / brightness / bluetooth / wifi / dnd / notifications / apps / media）");
        }
    }

    /* ── apps.open：把应用唤到前台 / 启动后置前 ── */

    // 与 Javis open_app 同一份安全边界：这些名字的 exe 一律拒绝（维护时两边同步）。
    static readonly HashSet<string> BlockedExes = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "powershell", "powershell_ise", "pwsh", "wscript", "cscript", "mshta",
        "rundll32", "regedit", "reg", "diskpart", "format", "bcdedit", "vssadmin",
        "certutil", "bitsadmin", "schtasks", "msiexec", "wmic", "netsh", "net", "sc",
        "fsutil", "cipher", "wbadmin", "takeown", "icacls", "cacls", "subst", "assoc", "ftype",
    };

    static bool IsSafeExePath(string exe)
    {
        if (exe.Length < 5 || exe[1] != ':' || exe[2] != '\\') return false;
        if (!exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
        if (exe.IndexOfAny(new[] { '<', '>', '"', '|', '?', '*', (char)13, (char)10, ';', '&', '`', '$', '(', ')' }) >= 0) return false;
        var baseName = Path.GetFileNameWithoutExtension(exe);
        return baseName.Length > 0 && !BlockedExes.Contains(baseName);
    }

    static uint PidOfWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return 0;
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        return pid;
    }

    /// <summary>等窗口落到「前台 / 可见 / 还藏着」，返回 foreground / visible / minimized / hidden / gone。</summary>
    static string WaitWindowState(IntPtr hwnd, int ms)
    {
        var sw = Stopwatch.StartNew();
        var state = "hidden";
        while (sw.ElapsedMilliseconds < ms)
        {
            if (hwnd == IntPtr.Zero) return "gone";
            var visible = Native.IsWindowVisible(hwnd);
            var iconic = Native.IsIconic(hwnd);
            if (visible && !iconic)
            {
                var pid = PidOfWindow(hwnd);
                if (pid != 0 && PidOfWindow(Native.GetForegroundWindow()) == pid) return "foreground";
                state = "visible";
            }
            else state = visible ? "minimized" : "hidden";
            Thread.Sleep(80);
        }
        if (hwnd == IntPtr.Zero) return "gone";
        if (Native.IsWindowVisible(hwnd) && !Native.IsIconic(hwnd) &&
            PidOfWindow(hwnd) != 0 && PidOfWindow(Native.GetForegroundWindow()) == PidOfWindow(hwnd)) return "foreground";
        return state;
    }

    static Dictionary<string, object?> OpenData(bool activated, bool launched, string state, AppWindow w, long elapsedMs) => new()
    {
        ["activated"] = activated,
        ["launched"] = launched,
        ["foreground"] = state == "foreground",
        ["visible"] = state == "foreground" || state == "visible",
        ["hwnd"] = w.Hwnd.ToInt64(),
        ["pid"] = PidOfWindow(w.Hwnd),
        ["title"] = Clip(w.Title, 120),
        ["elapsedMs"] = elapsedMs,
    };

    /// <summary>
    /// apps.open 的实现：有窗口（最小化 / 托盘隐藏 / 别的桌面）直接唤醒并置前；没窗口就启动后等窗口出现再置前；
    /// 只有应用名时走 AUMID 的 Shell 激活。窗口查找/置前全部复用 RunningApps + VirtualDesktop。
    /// </summary>
    static (bool Ok, string Text, Dictionary<string, object?>? Data) OpenAppCore(string exe, string name)
    {
        var sw = Stopwatch.StartNew();
        var label = name.Length > 0 ? name : (exe.Length > 0 ? Path.GetFileNameWithoutExtension(exe) : "应用");
        if (exe.Length > 0)
        {
            // 1) 已经在跑（含最小化 / 托盘隐藏窗口）→ 还原并置前。单实例应用（豆包/夸克）再 Process.Start 只会把
            //    打开信号丢给旧进程然后自己退出，最小化/隐藏的窗口原样不动，所以有窗口就绝不再起新进程。
            var wins = RunningApps.FindWindowsByExe(exe, includeHidden: true);
            if (wins.Count > 0)
            {
                var target = wins[0];
                VirtualDesktop.EnsureOnCurrentDesktop(target.Hwnd, "system-open");
                RunningApps.Activate(target.Hwnd);
                var st = WaitWindowState(target.Hwnd, 900);
                if (st == "foreground" || st == "visible")
                    return (true, $"已把「{label}」唤到前台", OpenData(true, false, st, target, sw.ElapsedMilliseconds));
            }
            // 2) 没窗口（或隐藏窗口唤不出来）→ 启动后等窗口出现（新窗口或单实例旧进程收到信号后弹出的窗口）
            if (!File.Exists(exe)) return (false, $"没找到可执行文件：{exe}", null);
            try
            {
                Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe) ?? "" });
            }
            catch (Exception ex)
            {
                return (false, $"启动「{label}」失败：{ex.Message}", null);
            }
            var deadline = sw.ElapsedMilliseconds + 7000;
            while (sw.ElapsedMilliseconds < deadline)
            {
                Thread.Sleep(280);
                var list = RunningApps.FindWindowsByExe(exe, includeHidden: true);
                if (list.Count == 0) continue;
                var w = list[0];
                if (!Native.IsWindowVisible(w.Hwnd) && !Native.IsIconic(w.Hwnd)) continue;   // 窗口还没显示出来，继续等
                VirtualDesktop.EnsureOnCurrentDesktop(w.Hwnd, "system-open");
                RunningApps.Activate(w.Hwnd);
                var st = WaitWindowState(w.Hwnd, 700);
                if (st == "foreground" || st == "visible")
                    return (true, $"已启动并把「{label}」调到前台", OpenData(true, true, st, w, sw.ElapsedMilliseconds));
            }
            return (false, $"「{label}」已尝试启动，但 7 秒内没有等到能显示的窗口", null);
        }
        // 3) 只有应用名：反查 AUMID 走 Shell 激活（商店 / UWP 应用）
        var aumid = AppsFolder.AumidByName(name);
        if (aumid != null && AppsFolder.Activate(aumid))
            return (true, $"已按应用名激活「{label}」", new Dictionary<string, object?>
            {
                ["activated"] = true, ["launched"] = false, ["foreground"] = false, ["visible"] = true,
                ["hwnd"] = 0, ["pid"] = 0, ["title"] = "", ["elapsedMs"] = sw.ElapsedMilliseconds,
            });
        return (false, $"没有可启动的 exe，也没按名字找到商店应用「{label}」", null);
    }

    static (bool Ok, double Value) ReadBrightness(int retries)
    {
        if (SystemState.TryGetBrightness(out var v)) return (true, v);
        for (var i = 0; i < retries; i++)
        {
            Thread.Sleep(350);
            if (SystemState.TryGetBrightness(out v)) return (true, v);
        }
        return (false, 0);
    }

    static SystemState.BtDevice? FindBtDevice(List<SystemState.BtDevice> list, string name, string address)
    {
        if (address.Length > 0)
        {
            var want = address.Replace(":", "").Replace("-", "").Trim().TrimStart('0').ToUpperInvariant();
            var hit = list.FirstOrDefault(d => d.Address != 0 &&
                d.Address.ToString("X12").TrimStart('0').Equals(want, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit;
        }
        if (name.Length > 0)
        {
            return list.FirstOrDefault(d => d.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                   ?? list.FirstOrDefault(d => d.Name.Contains(name, StringComparison.OrdinalIgnoreCase));
        }
        return null;
    }

    /* ── UI 线程调度（媒体会话 / RunningApps 都在 UI 线程上维护状态） ── */

    static async Task<T> OnUiAsync<T>(Func<T> func)
    {
        var dispatcher = ui;
        if (dispatcher == null) return await Task.Run(func).ConfigureAwait(false);
        return await dispatcher.InvokeAsync(func);
    }

    static async Task OnUiAsync(Func<Task> func)
    {
        var dispatcher = ui;
        if (dispatcher == null) { await func().ConfigureAwait(false); return; }
        var inner = await dispatcher.InvokeAsync(func);
        await inner.ConfigureAwait(false);
    }
}
