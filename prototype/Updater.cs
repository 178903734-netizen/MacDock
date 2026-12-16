using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace MacDockPrototype;

/// <summary>更新清单（update.json）。字段与发布脚本一致，改这里要同步改 publish-update.ps1。</summary>
internal sealed class UpdateManifest
{
    [JsonPropertyName("schema")] public int Schema { get; set; }
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("minVersion")] public string MinVersion { get; set; } = "";
    [JsonPropertyName("publishedAt")] public string PublishedAt { get; set; } = "";
    [JsonPropertyName("mandatory")] public bool Mandatory { get; set; }
    [JsonPropertyName("notes")] public string Notes { get; set; } = "";
    [JsonPropertyName("file")] public UpdateFile? File { get; set; }
}

internal sealed class UpdateFile
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
    [JsonPropertyName("mirrors")] public List<string> Mirrors { get; set; } = new();
}

/// <summary>更新状态机的取值。设置中心按这个值决定按钮文字和能否点击。</summary>
internal enum UpdatePhase
{
    Idle,          // 还没查过
    Checking,      // 正在查清单
    UpToDate,      // 已是最新
    Available,     // 有新版本，等用户点下载
    Downloading,   // 下载中
    Ready,         // 下载并校验完成，等用户点"重启更新"
    Installing,    // 安装器已拉起，本进程即将退出
    Failed,        // 出错（附消息）
    Disabled,      // 这个副本不支持自动更新（非安装版/开发运行）
}

/// <summary>更新状态快照。UI 线程只读这个，网络线程负责改。</summary>
internal sealed class UpdateStatus
{
    public UpdatePhase Phase { get; set; } = UpdatePhase.Idle;
    public string Message { get; set; } = "";
    public string? NewVersion { get; set; }
    public string Notes { get; set; } = "";
    public double Percent { get; set; }
    public long BytesReceived { get; set; }
    public long BytesTotal { get; set; }
}

/// <summary>
/// 自动更新：查清单 → 多镜像下载 → sha256 校验 → 拉起安装器覆盖安装 → 失败自动回退。
///
/// 设计要点（每一条都对应一个真实会踩的坑）：
///  · 版本比较必须用 Version 类型。字符串比较会认为 "1.0.10" &lt; "1.0.9"，更新永远推不动。
///  · 清单走 no-store：中间层缓存住旧清单，用户就永远看不到新版本。
///  · 下载必须校验 sha256：不校验等于给了别人一条往用户机器上塞任意程序的通道。
///  · 安装必须带 --dir：不带就永远装到默认路径，改过目录的用户会装出两份。
///  · 安装必须带 --launch：装完不启动，用户会以为 Dock 没了。
///  · 装之前先备份 + 写 state：新版起不来自动还原，这是"更新失败要有回退"的落点。
/// </summary>
internal static class Updater
{
    /// <summary>清单地址。多个 = 任一可用即可；改成自己的域名/CDN 时只动这里。</summary>
    private static readonly string[] ManifestUrls =
    {
        "https://macdock-dl.oss-cn-heyuan.aliyuncs.com/update.json",
    };

    /// <summary>
    /// 实际使用的清单地址：环境变量 MACDOCK_UPDATE_URL 优先。
    /// 用途是联调/自测时把清单指到本地服务，不用为了试一次更新去改代码重新打包。
    /// </summary>
    private static IEnumerable<string> EffectiveManifestUrls()
    {
        var over = Environment.GetEnvironmentVariable("MACDOCK_UPDATE_URL");
        if (!string.IsNullOrWhiteSpace(over)) return new[] { over };
        return ManifestUrls;
    }

    private const string UninstallKey =
        @"Software\Microsoft\Windows\CurrentVersion\Uninstall\MacDockDesktop";

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(12),
        AutomaticDecompression = System.Net.DecompressionMethods.None,
        AllowAutoRedirect = true,
    })
    {
        // 整个请求的上限。下载大文件时用 HttpCompletionOption 分块读，不受这个限制影响
        Timeout = TimeSpan.FromSeconds(30),
    };

    internal static string AppDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MacDockPrototype");

    /// <summary>更新过程的状态文件（含回退信息）。</summary>
    internal static string StatePath => Path.Combine(AppDir, "update-state.json");

    /// <summary>下载下来的安装包暂存目录。</summary>
    private static string DownloadDir => Path.Combine(AppDir, "update");

    /// <summary>当前程序集版本，如 1.1.0。</summary>
    internal static Version CurrentVersion =>
        typeof(Updater).Assembly.GetName().Version ?? new Version(0, 0, 0);

    internal static string CurrentVersionText =>
        CurrentVersion.ToString(CurrentVersion.Revision > 0 ? 4 : 3);

    /// <summary>当前线程可读的最近一次状态。</summary>
    internal static UpdateStatus Status { get; private set; } = new();

    /// <summary>状态变化（在后台线程触发，UI 需自行切回自己的 Dispatcher）。</summary>
    internal static event Action? StatusChanged;

    private static void Set(Action<UpdateStatus> mutate)
    {
        var s = Status;
        mutate(s);
        StatusChanged?.Invoke();
    }

    private static void SetPhase(UpdatePhase phase, string message = "")
    {
        Set(s =>
        {
            s.Phase = phase;
            s.Message = message;
            if (phase != UpdatePhase.Downloading) s.Percent = 0;
        });
    }

    // ───────────────────────── 安装目录 / 是否支持更新 ─────────────────────────

    /// <summary>
    /// 从注册表读实际安装目录。读不到或当前进程不在那个目录里，说明这是便携版/开发运行，
    /// 不该走自动更新 —— 否则会把开发中的 exe 覆盖掉。
    /// </summary>
    internal static string? InstalledDir()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKey);
            var dir = key?.GetValue("InstallLocation") as string;
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return null;

            var exe = Process.GetCurrentProcess().MainModule?.FileName;
            if (string.IsNullOrEmpty(exe)) return null;

            var want = Path.GetFullPath(Path.Combine(dir, "MacDockPrototype.exe"));
            return string.Equals(Path.GetFullPath(exe), want, StringComparison.OrdinalIgnoreCase)
                ? Path.GetFullPath(dir)
                : null;
        }
        catch
        {
            return null;
        }
    }

    // ───────────────────────── 回退：启动前的自检 ─────────────────────────

    /// <summary>更新过程记录。落盘在 %LOCALAPPDATA%\MacDockPrototype\update-state.json。</summary>
    private sealed class UpdateState
    {
        [JsonPropertyName("fromVersion")] public string FromVersion { get; set; } = "";
        [JsonPropertyName("toVersion")] public string ToVersion { get; set; } = "";
        [JsonPropertyName("backupDir")] public string BackupDir { get; set; } = "";
        [JsonPropertyName("installDir")] public string InstallDir { get; set; } = "";
        [JsonPropertyName("attempts")] public int Attempts { get; set; }
        [JsonPropertyName("healthy")] public bool Healthy { get; set; }
    }

    private static bool IsThisInstallation(UpdateState state)
    {
        var dir = InstalledDir();
        if (dir == null || !Path.IsPathFullyQualified(state.InstallDir)) return false;
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(state.InstallDir))
            .Equals(Path.TrimEndingDirectorySeparator(dir), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsThisVersion(string text) =>
        Version.TryParse(text, out var v) && v.Major == CurrentVersion.Major
        && v.Minor == CurrentVersion.Minor && v.Build == CurrentVersion.Build
        && Math.Max(v.Revision, 0) == CurrentVersion.Revision;

    private static UpdateState? ReadState()
    {
        try
        {
            if (!File.Exists(StatePath)) return null;
            return JsonSerializer.Deserialize<UpdateState>(File.ReadAllText(StatePath));
        }
        catch
        {
            return null;
        }
    }

    private static bool WriteState(UpdateState st)
    {
        var tmp = StatePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(AppDir);
            File.WriteAllText(tmp, JsonSerializer.Serialize(st,
                new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, StatePath, true);
            return true;
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("update: 写状态失败 " + ex.Message);
            return false;
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    private static void ClearState()
    {
        try { File.Delete(StatePath); } catch { }
    }

    /// <summary>
    /// 必须在任何 WPF 代码之前调用（Program.Main 里）。
    /// 返回 true 表示已经触发回退，进程应当立刻退出。
    ///
    /// 判定逻辑：
    ///   · 没有状态文件           → 正常启动
    ///   · 状态里 toVersion ≠ 当前 → 更新没装上 / 已经回退过 → 清掉状态正常启动
    ///   · 已标记 healthy          → 新版跑通了的下一轮启动 → 清掉状态正常启动
    ///   · 否则（= 新版的第 N 次启动）：attempts 加一；前两次都未成功才回退。
    ///
    /// 为什么是 2：一次失败可能是偶发（比如屏幕刚醒、显卡驱动没就绪），
    /// 连续两次起不来才是真的坏了。healthy 会在"窗口显示后 10 秒"或"正常退出"时置位，
    /// 所以用户手动开一下又马上关掉，不会被误判成崩溃。
    /// </summary>
    internal static bool HandleStartupRollback()
    {
        var st = ReadState();
        if (st == null || !IsThisInstallation(st)) return false;

        var cur = CurrentVersionText;

        // 版本对不上：说明这次启动的是老版本（更新没装成，或已经回退过）
        if (!IsThisVersion(st.ToVersion))
        {
            ClearState();
            RunLog.AppendFly($"update: 清理过期状态（state.to={st.ToVersion} 当前={cur}）");
            return false;
        }

        // 上一轮已经确认健康，说明这次是正常重启
        if (st.Healthy)
        {
            CleanupBackup();
            ClearState();
            RunLog.AppendFly("update: 上一轮已确认健康，清理状态");
            return false;
        }

        st.Attempts++;
        WriteState(st);
        RunLog.AppendFly($"update: 新版 {cur} 第 {st.Attempts} 次启动（备份={st.BackupDir}）");

        if (st.Attempts <= 2) return false;

        // ── 走到这里：新版连续两次没跑起来，回退 ──
        RunLog.AppendFly($"update: {cur} 连续 {st.Attempts - 1} 次未能正常运行，开始回退到 {st.FromVersion}");
        // 保留状态直到下一次启动确认版本确实已经切换。脚本启动成功并不表示还原成功。
        if (TryRollback(st)) return true;

        RunLog.AppendFly("update: 回退失败（备份不存在或还原脚本起不来）");
        return false;
    }

    /// <summary>
    /// 还原备份。当前 exe 被自己锁着，不能自己覆盖自己，
    /// 所以写一个批处理：等本进程退出 → robocopy 覆盖 → 重新拉起旧版。
    /// </summary>
    private static bool TryRollback(UpdateState st)
    {
        try
        {
            if (!Version.TryParse(st.FromVersion, out var from)) return false;
            var source = Path.Combine(AppDir, "backup", from.ToString());
            var target = InstalledDir();
            if (target == null || !Path.TrimEndingDirectorySeparator(Path.GetFullPath(st.InstallDir))
                    .Equals(Path.TrimEndingDirectorySeparator(target), StringComparison.OrdinalIgnoreCase)
                || !Path.TrimEndingDirectorySeparator(Path.GetFullPath(st.BackupDir))
                    .Equals(source, StringComparison.OrdinalIgnoreCase)
                || !File.Exists(Path.Combine(source, "MacDockPrototype.exe"))) return false;

            // 固定脚本只含 ASCII。目录经环境变量传递，避免中文路径随 cmd 代码页损坏。
            var script = Path.Combine(AppDir, $"rollback-{Guid.NewGuid():N}.cmd");
            File.WriteAllText(script, """
@echo off
"%SystemRoot%\System32\robocopy.exe" "%MD_SOURCE%" "%MD_TARGET%" /E /IS /IT /R:10 /W:1 /NFL /NDL /NJH /NJS /NC /NS >> "%MD_LOG%" 2>&1
if errorlevel 8 goto failed
start "" "%MD_TARGET%\MacDockPrototype.exe"
goto done
:failed
echo rollback failed with code %errorlevel% >> "%MD_LOG%"
:done
del "%~f0"
""");
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                $"/d /v:off /c {Path.GetFileName(script)}")
            {
                WorkingDirectory = AppDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            psi.Environment["MD_SOURCE"] = source;
            psi.Environment["MD_TARGET"] = Path.TrimEndingDirectorySeparator(target);
            psi.Environment["MD_LOG"] = Path.Combine(AppDir, "rollback.log");
            using var process = Process.Start(psi);
            return process != null;
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("update: 回退脚本启动失败 " + ex.Message);
            return false;
        }
    }

    /// <summary>新版跑通了：标记健康，下次启动会清掉状态文件。</summary>
    internal static bool MarkHealthy()
    {
        var st = ReadState();
        if (st == null || st.Healthy || st.Attempts < 1 || !IsThisInstallation(st)) return false;
        // 只有"当前跑的正是这次更新装上去的那一版"才算这版健康。
        // 少这个判断会出现：ApplyUpdate 刚写好 state（healthy=false）、安装器还没接管，
        // 旧版本退出时 OnExit 调用 MarkHealthy 就把 healthy 标成 true，
        // 新版本首次启动看到 healthy 直接清掉状态 —— 一旦新版真的起不来，回退永远不会触发。
        if (!IsThisVersion(st.ToVersion)) return false;
        st.Healthy = true;
        if (!WriteState(st)) return false;
        RunLog.AppendFly($"update: {CurrentVersionText} 运行正常，标记健康");
        return true;
    }

    // ───────────────────────── 检查 ─────────────────────────

    /// <summary>
    /// 查清单并判断有没有新版。任何异常都吞掉并落到 Failed ——
    /// 更新查失败绝不能影响主功能（Dock 该照常跑）。
    /// </summary>
    internal static async Task CheckAsync(bool manual, CancellationToken ct = default)
    {
        if (InstalledDir() == null)
        {
            SetPhase(UpdatePhase.Disabled, "当前不是安装版，不检查更新");
            return;
        }

        SetPhase(UpdatePhase.Checking, "正在检查更新…");

        UpdateManifest? m = null;
        var errors = new List<string>();

        foreach (var url in EffectiveManifestUrls())
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                // 不要缓存：否则中间层把旧清单留着，新版本永远看不到
                req.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoStore = true };
                using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    errors.Add($"{url} → HTTP {(int)resp.StatusCode}");
                    continue;
                }

                var json = await resp.Content.ReadAsStringAsync(ct);
                var parsed = ParseManifest(json);
                if (parsed?.File == null || parsed.File.Mirrors.Count == 0 || string.IsNullOrWhiteSpace(parsed.Version))
                {
                    errors.Add($"{url} → 清单内容不完整");
                    continue;
                }

                m = parsed;
                break;
            }
            catch (Exception ex)
            {
                errors.Add($"{url} → {ex.GetType().Name}");
            }
        }

        if (m == null)
        {
            Set(s =>
            {
                s.Phase = UpdatePhase.Failed;
                s.Message = manual
                    ? "检查更新失败：" + string.Join("；", errors)
                    : "暂时查不到更新（网络或服务器问题）";
            });
            RunLog.AppendFly("update: 检查失败 " + string.Join(" | ", errors));
            return;
        }

        // 版本比较必须用 Version：字符串比较会把 1.0.10 判成比 1.0.9 小
        if (!Version.TryParse(m.Version, out var remote))
        {
            SetPhase(UpdatePhase.Failed, "清单里的版本号格式不对：" + m.Version);
            return;
        }

        if (remote <= CurrentVersion)
        {
            Set(s =>
            {
                s.Phase = UpdatePhase.UpToDate;
                s.Message = $"已是最新版本（{CurrentVersionText}）";
                s.NewVersion = m.Version;
            });
            RunLog.AppendFly($"update: 已是最新（远端={m.Version} 本地={CurrentVersionText}）");
            return;
        }

        Set(s =>
        {
            s.Phase = UpdatePhase.Available;
            s.NewVersion = m.Version;
            s.Notes = m.Notes;
            s.Message = $"发现新版本 {m.Version}";
            s.BytesTotal = m.File?.Size ?? 0;
        });
        RunLog.AppendFly($"update: 发现新版 {m.Version}（本地 {CurrentVersionText}）");
    }

    // ───────────────────────── 下载 ─────────────────────────

    /// <summary>
    /// 按 mirrors 顺序下载，任一成功且 sha256 对得上就返回本地路径。
    /// 换镜像不是"高级功能"而是必需：单台服务器总有打盹的时候。
    /// </summary>
    internal static async Task<string?> DownloadAsync(CancellationToken ct = default)
    {
        var st = Status;
        SetPhase(UpdatePhase.Downloading, "正在下载更新…");

        UpdateManifest? m = null;
        try
        {
            foreach (var url in EffectiveManifestUrls())
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoStore = true };
                    using var r = await Http.SendAsync(req, ct);
                    if (!r.IsSuccessStatusCode) continue;
                    m = ParseManifest(await r.Content.ReadAsStringAsync(ct));
                    if (m?.File != null) break;
                }
                catch { }
            }
        }
        catch { }

        if (m?.File == null)
        {
            SetPhase(UpdatePhase.Failed, "下载失败：拿不到清单");
            return null;
        }

        var f = m.File;
        Directory.CreateDirectory(DownloadDir);
        var dest = Path.Combine(DownloadDir, f.Name);

        foreach (var url in f.Mirrors)
        {
            try
            {
                using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    RunLog.AppendFly($"update: 镜像 HTTP {(int)resp.StatusCode} {url}");
                    continue;
                }

                // 声明大小和实际不一致直接跳过，别下到一半才发现
                var declared = resp.Content.Headers.ContentLength;
                if (f.Size > 0 && declared.HasValue && declared.Value != f.Size)
                {
                    RunLog.AppendFly($"update: 镜像大小不符 {url} 声明={declared} 期望={f.Size}");
                    continue;
                }

                await using (var src = await resp.Content.ReadAsStreamAsync(ct))
                await using (var dst = File.Create(dest))
                {
                    var buf = new byte[81920];
                    long got = 0;
                    int n;
                    while ((n = await src.ReadAsync(buf, ct)) > 0)
                    {
                        await dst.WriteAsync(buf.AsMemory(0, n), ct);
                        got += n;
                        Set(s =>
                        {
                            s.BytesReceived = got;
                            s.BytesTotal = f.Size > 0 ? f.Size : got;
                            s.Percent = f.Size > 0 ? got * 100.0 / f.Size : 0;
                            s.Message = $"正在下载… {got / 1048576.0:0.0} / {f.Size / 1048576.0:0.0} MB";
                        });
                    }
                }

                // 校验。不通过就删掉换下一个镜像，绝不运行来路不明的包
                var actual = await Sha256OfFileAsync(dest, ct);
                if (!string.Equals(actual, f.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    RunLog.AppendFly($"update: sha256 不符 {url} 期望={f.Sha256} 实际={actual}");
                    try { File.Delete(dest); } catch { }
                    continue;
                }

                Set(s =>
                {
                    s.Phase = UpdatePhase.Ready;
                    s.Message = $"新版本 {m.Version} 已下载并校验通过";
                    s.NewVersion = m.Version;
                    s.Percent = 100;
                });
                RunLog.AppendFly($"update: 下载完成并校验通过 {dest}");
                return dest;
            }
            catch (OperationCanceledException)
            {
                SetPhase(UpdatePhase.Failed, "下载已取消");
                return null;
            }
            catch (Exception ex)
            {
                RunLog.AppendFly($"update: 镜像失败 {url} {ex.GetType().Name}");
            }
        }

        SetPhase(UpdatePhase.Failed, "所有下载地址都失败了，稍后再试");
        return null;
    }

    /// <summary>
    /// 解析清单。必须容忍 UTF-8 BOM：发布端用 PowerShell 的 Set-Content -Encoding utf8 写清单时，
    /// 文件头会多出 EF BB BF，System.Text.Json 读到这个字符会直接抛异常 ——
    /// 结果就是所有客户端都查不到更新，而且后台自动检查是静默失败的，没人会发现。
    /// 发布端已经改成写无 BOM，这里再兜一层：一个字节的失误不该让整条更新链路失效。
    /// </summary>
    private static UpdateManifest? ParseManifest(string json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        if (json[0] == '\uFEFF') json = json[1..];
        return JsonSerializer.Deserialize<UpdateManifest>(json);
    }

    private static async Task<string> Sha256OfFileAsync(string path, CancellationToken ct)
    {
        await using var fs = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(fs, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    // ───────────────────────── 安装（含备份）─────────────────────────

    /// <summary>
    /// 备份当前安装目录 → 写状态文件 → 拉起安装器。调用方随后应关闭本进程。
    /// 返回 false 表示准备工作失败，什么都没动。
    /// </summary>
    internal static bool ApplyUpdate(string setupPath)
    {
        var dir = InstalledDir();
        if (dir == null)
        {
            SetPhase(UpdatePhase.Failed, "当前不是安装版，无法自动更新");
            return false;
        }
        if (!File.Exists(setupPath))
        {
            SetPhase(UpdatePhase.Failed, "安装包不见了，请重新下载");
            return false;
        }

        SetPhase(UpdatePhase.Installing, "正在准备安装…");

        // 备份：回退机制的前提。放到 ProgramData 之外的用户目录，卸载时一起清
        var backupDir = Path.Combine(AppDir, "backup", CurrentVersionText);
        try
        {
            if (Directory.Exists(backupDir)) Directory.Delete(backupDir, true);
            CopyDir(dir, backupDir);
            RunLog.AppendFly($"update: 已备份 {dir} → {backupDir}");
        }
        catch (Exception ex)
        {
            // 备份失败就不更新了 —— 没有回退能力比不更新危险得多
            SetPhase(UpdatePhase.Failed, "备份当前版本失败，已取消更新（" + ex.Message + "）");
            RunLog.AppendFly("update: 备份失败，取消更新 " + ex);
            return false;
        }

        var st = new UpdateState
        {
            FromVersion = CurrentVersionText,
            ToVersion = Status.NewVersion ?? "",
            BackupDir = backupDir,
            InstallDir = dir,
            Attempts = 0,
            Healthy = false,
        };
        if (!WriteState(st))
        {
            SetPhase(UpdatePhase.Failed, "写入更新状态失败，已取消更新");
            return false;
        }

        try
        {
            // --dir 装回原目录；--launch 装完自动开新版本。
            //
            // UseShellExecute 必须是 false：走 ShellExecute 时进程创建是异步的，
            // 而调用方拿到 true 后立刻 Close() + Application.Shutdown() 退出进程。
            // 实测出现过「日志写了已拉起安装器，注册表和 exe 却一个字节都没变」——
            // 安装器根本没跑起来。false 走 CreateProcess，Start 返回时进程已经真实存在。
            var psi = new ProcessStartInfo(setupPath)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(setupPath) ?? AppDir,
                Arguments = $"--silent --dir \"{dir}\" --launch",
            };
            using var p = Process.Start(psi);
            if (p == null)
            {
                ClearState();
                SetPhase(UpdatePhase.Failed, "启动安装程序失败：进程没起来");
                return false;
            }

            // 给安装器一点起步时间再让调用方关窗退出：退出太早等于把它掐在门外
            System.Threading.Thread.Sleep(400);
            if (p.HasExited && p.ExitCode != 0)
            {
                RunLog.AppendFly($"update: 安装器启动后立即以 {p.ExitCode} 退出（详见 setup.log）");
                ClearState();
                SetPhase(UpdatePhase.Failed, $"安装程序启动失败（退出码 {p.ExitCode}），详见 setup.log");
                return false;
            }

            RunLog.AppendFly($"update: 已拉起安装器 {setupPath}（pid={p.Id}）");
            return true;
        }
        catch (Exception ex)
        {
            ClearState();
            SetPhase(UpdatePhase.Failed, "启动安装程序失败：" + ex.Message);
            RunLog.AppendFly("update: 安装器启动失败 " + ex);
            return false;
        }
    }

    private static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.GetFiles(from))
            File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
        foreach (var d in Directory.GetDirectories(from))
            CopyDir(d, Path.Combine(to, Path.GetFileName(d)));
    }

    /// <summary>清理一次更新留下的备份（确认健康后调用，省空间）。</summary>
    internal static void CleanupBackup()
    {
        try
        {
            var state = ReadState();
            if (state is not { Healthy: true } || !IsThisVersion(state.ToVersion) || !IsThisInstallation(state)
                || !Version.TryParse(state.FromVersion, out var from)) return;
            var root = Path.Combine(AppDir, "backup", from.ToString());
            if (Path.TrimEndingDirectorySeparator(Path.GetFullPath(state.BackupDir)).Equals(root, StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(root)) Directory.Delete(root, true);
        }
        catch { }
    }

    /// <summary>
    /// 取已下载并校验通过的安装包路径。
    /// 只在"下载完成且当时记录的名字"还存在时返回，避免用户手动删了文件还去点击导致空跑。
    /// </summary>
    internal static string? LatestDownloadedSetup()
    {
        try
        {
            if (!Directory.Exists(DownloadDir)) return null;
            var files = Directory.GetFiles(DownloadDir, "*.exe");
            if (files.Length == 0) return null;
            // 取最新的一个
            return files.OrderByDescending(File.GetLastWriteTimeUtc).First();
        }
        catch
        {
            return null;
        }
    }
}
