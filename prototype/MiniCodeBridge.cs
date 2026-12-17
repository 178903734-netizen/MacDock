using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using System.Windows.Threading;

namespace MacDockPrototype;

// A display channel only. A button answers the original request on the same
// connection. There is deliberately no command execution or remembered grant.
internal sealed record IslandMessage(string Type, string Text, string Id = "", string[]? Choices = null,
    string Name = "", string Tag = "", bool Stop = false, bool Reply = false, int Count = 0, bool Live = false,
    bool OtherComputer = false)
{
    internal bool Pending => Type is "approval" or "question" or "resume" or "grant" or "review";

    internal static IslandMessage? LiveCard(JsonElement root)
    {
        string Field(string key) => root.TryGetProperty(key, out var x) && x.ValueKind == JsonValueKind.String ? x.GetString()! : "";
        bool Flag(string key) => root.TryGetProperty(key, out var x) && x.ValueKind == JsonValueKind.True;
        var type = Field("mode");
        var id = Field("id");
        var text = Field("text").Replace("\r\n", "\n");
        if (!Guid.TryParse(id, out _) || type is not ("approval" or "resume" or "grant" or "question" or "review"
            or "computer" or "working" or "stopped" or "handoff" or "returning") || text.Length is 0 or > 1200) return null;
        if (text.Any(c => c != '\n' && c != '\t' && UnsafeChar(c)))
        {
            type = "review";
            text = "请前往原会话查看完整内容";
        }
        string[]? choices = null;
        if (type == "question" && root.TryGetProperty("choices", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            choices = list.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString()! : "").ToArray();
            if (choices.Length is < 1 or > 3 || choices.Any(x => x.Length is 0 or > 8 || x.Any(UnsafeChar))) return null;
        }
        int count = root.TryGetProperty("count", out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out var v) ? v : 0;
        return new(type, text, id, choices, Field("name"), Field("tag"), Flag("stop"),
            Flag("reply") || type == "question" && Flag("custom"), count, true, Flag("otherComputer"));
    }

    internal static IslandMessage? Parse(string line)
    {
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;
        string Field(string name) => root.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String
            ? item.GetString()!.Trim() : "";
        var type = Field("type");
        if (type == "clear") return new(type, "");
        var text = Field("text");
        if (text.Length is 0 or > 240 || text.Any(UnsafeChar)) return null;
        if (type is "progress" or "message" or "done" or "error") return new(type, text);
        var id = Field("id");
        if (id.Length is 0 or > 80 || id.Any(UnsafeChar) || text.Length > 100) return null;
        if (type == "approval") return new(type, text, id);
        if (type != "question" || !root.TryGetProperty("choices", out var items) ||
            items.ValueKind != JsonValueKind.Array || items.GetArrayLength() is < 1 or > 3) return null;
        var choices = items.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString()!.Trim() : "").ToArray();
        if (choices.Any(x => x.Length is 0 or > 6 || x.Any(UnsafeChar)) || choices.Distinct().Count() != choices.Length)
            return null;
        return new(type, text, id, choices);
    }

    static bool UnsafeChar(char c) => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format
        || c is '\u2028' or '\u2029';
}

internal sealed class MiniCodeBridge : IDisposable
{
    readonly Dispatcher ui = Dispatcher.CurrentDispatcher;
    readonly CancellationTokenSource stop = new();
    readonly Action<IslandMessage?> changed;
    readonly DispatcherTimer timeout = new() { Interval = TimeSpan.FromSeconds(90) };
    NamedPipeServerStream? client;
    IslandMessage? pending;
    long expires;
    bool writing;
    readonly SemaphoreSlim writes = new(1, 1);
    readonly byte[] key;

    static byte[] LoadKey()
    {
        Directory.CreateDirectory(AppSettings.DataDir);
        var file = Path.Combine(AppSettings.DataDir, "island.key");
        if (File.Exists(file) && File.ReadAllBytes(file) is { Length: 32 } bytes) return bytes;
        var created = RandomNumberGenerator.GetBytes(32);
        File.WriteAllBytes(file, created);
        return created;
    }

    static string Proof(byte[] key, string role, string nonce) =>
        Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(role + ":" + nonce))).ToLowerInvariant();

    public MiniCodeBridge(Action<IslandMessage?> changed, string name = "MacDock.MiniCode.v1", byte[]? testKey = null)
    {
        key = testKey ?? LoadKey();
        this.changed = changed;
        timeout.Tick += (_, _) => Respond(pending, null);
        _ = Task.Run(() => Listen(name, stop.Token));
    }

    async Task Listen(string name, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(token);
                await ui.InvokeAsync(() => { if (!token.IsCancellationRequested) client = pipe; });
                using var reader = new StreamReader(pipe, new UTF8Encoding(false, true), false, 4096, true);
                var buffer = new char[2048];
                var line = new StringBuilder();
                bool authenticated = false;
                int count;
                while ((count = await reader.ReadAsync(buffer.AsMemory(), token)) != 0)
                {
                    for (int i = 0; i < count; i++)
                    {
                        if (buffer[i] != '\n')
                        {
                            if (line.Length >= 8192) throw new InvalidDataException();
                            line.Append(buffer[i]);
                            continue;
                        }
                        IslandMessage? msg;
                        string raw = line.ToString();
                        line.Clear();
                        try
                        {
                            using var doc = JsonDocument.Parse(raw);
                            var root = doc.RootElement;
                            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var kind)
                                || kind.ValueKind != JsonValueKind.String) continue;
                            if (kind.ValueEquals("hello"))
                            {
                                if (!root.TryGetProperty("nonce", out var challenge) || challenge.ValueKind != JsonValueKind.String ||
                                    challenge.GetString() is not { Length: 48 } nonce || !root.TryGetProperty("proof", out var signature)
                                    || signature.ValueKind != JsonValueKind.String || !signature.ValueEquals(Proof(key, "client", nonce))) throw new InvalidDataException();
                                authenticated = true;
                                await Send(pipe, new { type = "ready", proof = Proof(key, "dock", nonce) });
                                continue;
                            }
                            if (authenticated && kind.ValueEquals("ping"))
                            {
                                await Send(pipe, new { type = "pong" });
                                continue;
                            }
                            msg = authenticated && kind.ValueEquals("live") ? IslandMessage.LiveCard(root) : IslandMessage.Parse(raw);
                        }
                        catch (JsonException) { msg = null; }
                        if (msg == null) continue;
                        await ui.InvokeAsync(() =>
                        {
                            if (client != pipe || token.IsCancellationRequested) return;
                            if (msg.Type == "clear") { Reset(); return; }
                            if (msg.Live)
                            {
                                timeout.Stop();
                                pending = msg;
                                changed(msg);
                                return;
                            }
                            if (pending != null) return;
                            if (msg.Pending)
                            {
                                pending = msg;
                                expires = Environment.TickCount64 + 90000;
                                timeout.Start();
                            }
                            changed(msg);
                        }, DispatcherPriority.Background);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException
                or ObjectDisposedException or DecoderFallbackException or InvalidDataException) { }
            if (token.IsCancellationRequested || ui.HasShutdownStarted) break;
            await ui.InvokeAsync(() => { client = null; Reset(); });
            await Task.Delay(400, token);
        }
    }

    async Task Send(NamedPipeServerStream pipe, object message)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        deadline.CancelAfter(2000);
        await writes.WaitAsync(deadline.Token);
        try { await pipe.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message) + "\n"), deadline.Token); }
        finally { writes.Release(); }
    }

    public async void Act(IslandMessage card, string action, string? text = null)
    {
        if (!card.Live || pending?.Id != card.Id || client is not { } pipe || stop.IsCancellationRequested) return;
        try { await Send(pipe, new { type = "action", id = card.Id, action, text }); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            pipe.Dispose();
        }
    }

    void Reset()
    {
        pending = null;
        timeout.Stop();
        changed(null);
    }

    public async void Respond(IslandMessage? request, string? answer)
    {
        if (request?.Live == true)
        {
            if (request.Type == "question") Act(request, "reply", answer);
            else Act(request, answer == "allow" ? "allow" : "deny");
            return;
        }
        if (request == null || !ReferenceEquals(request, pending) || client is not { } pipe || writing) return;
        if (Environment.TickCount64 >= expires) answer = null;
        bool approval = request.Type == "approval";
        if (!approval && answer != null && request.Choices?.Contains(answer) != true) return;
        writing = true;
        Reset();
        var json = approval
            ? JsonSerializer.Serialize(new { type = "decision", id = request.Id, allow = answer == "allow" })
            : JsonSerializer.Serialize(new { type = "reply", id = request.Id, text = answer });
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            deadline.CancelAfter(2000);
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(json + "\n"), deadline.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            pipe.Dispose();
        }
        finally { writing = false; }
    }

    public void Dispose()
    {
        stop.Cancel();
        timeout.Stop();
        pending = null;
        client?.Dispose();
        client = null;
    }
}
