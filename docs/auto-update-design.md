# MacDock 自动更新 + 多服务器下载 设计方案

> 状态：设计稿（未实施）
> 依据：D:\MacDock\prototype 现有代码实测
> 参考：D:\Shotcut\claude\zuanke8-vue 的 electron-updater 实现（Electron 项目，不能直接搬）

---

## 0. 一句话结论

能做，而且比你想的简单。但你真正需要的**不是**「服务端按压力挑一台」，而是
**「客户端手上有几个下载地址，哪台不行就换哪台」**——因为下载是客户端发起的，
客户端自己判断失败/超时最快，服务端反而要额外写一套负载检测。

纯 Nginx 配置做不出「按当前连接数返回 302」；能做到的是加权随机。真要做负载
感知得上 OpenResty。以你现在的量，**客户端多源 failover 就够，而且天然容灾**。

---

## 1. 现状（都是实测，不是记忆）

| 事实 | 来源 |
|---|---|
| MacDock 是 .NET 8 WPF，**不是 Electron** | `prototype/MacDockPrototype.csproj`：`TargetFramework=net8.0-windows10.0.19041.0`、`UseWPF=true` |
| 安装包 = 自研 setup.exe，内嵌 payload.zip | `prototype/installer/build-installer.ps1` 五步流程 |
| 安装包体积 **10.45 MiB**（10,953,330 字节） | `dist/MacDock-Setup-1.0.0.exe` 实测 |
| 装到用户级目录，**不需要管理员** | `Installer.cs`：`%LOCALAPPDATA%\Programs\MacDockDesktop` |
| setup.exe **支持 `--silent` 静默安装** | `SetupForm.cs:13`（认 `--silent` / `/S` / `/silent`） |
| `--silent` 装完**不启动程序** | `SetupForm.cs:17` 注释明写「装完不启动」 |
| `--silent` **不进**安装目录参数，装死默认路径 | `SetupForm.cs` `new Installer.Options()`，Dir 取默认值 |
| 安装器会先关掉运行中的 MacDock | `Installer.cs:197 CloseRunning()`：WM_CLOSE 等 4 秒，不走再强杀 |
| 主程序有单实例锁 | `App.xaml.cs:353`：`Local\MacDockPrototype.SingleInstance` |
| 版本号**硬编码在 5 处** | `build-installer.ps1:17`、`Installer.cs:22`、3 个 `.csproj` |
| 主程序目前**没有任何网络请求代码** | 全仓 grep `HttpClient\|WebClient\|WebRequest` 无结果 |
| 设置中心有版本号显示位 | `SettingsWindow.xaml:341` `x:Name="VersionText"` |

### 参考项目为什么不能直接复用

`zuanke8-vue` 用 `electron-updater` + generic provider 单源
（`package.json` → `publish[0].url = https://www.meinb.com/zuanke8/updates/`）。
它是 Electron 生态，MacDock 是 .NET WPF，**没有对应库**，更新器得自己写。
它的设计有几处值得抄：

- 启动后 **8~28 秒随机延迟**再检查（错峰，避免所有人同时打服务器）
- 之后每 **6 小时**查一次
- `autoDownload = false`：**先问再下载**，不偷偷占带宽
- 更新日志落盘 `update.log`，超过 2MB 截半（差分失败只在运行时暴露，必须留证据）
- `ZK_UPDATE_URL` 环境变量可临时换源，**不用重新打包就能联调**

它缺的正是你要的：**没有多源切换**。

---

## 2. 总体架构

```
MacDock.exe 启动
  │
  ├─ 延迟 30~120 秒（随机，错峰）
  │
  ├─ ① 拉清单：GET {manifest_urls}  ← 客户端内置 2~3 个地址，逐个试
  │      https://dl.xx.com/macdock/update.json
  │      https://dl1.xx.com/macdock/update.json
  │      https://dl2.xx.com/macdock/update.json
  │
  ├─ ② 比版本：清单里的 version > 本机 AssemblyVersion ?
  │      否 → 结束，安静退出
  │
  ├─ ③ 用户确认（弹 Dock 气泡 / 设置中心红点）
  │      「发现新版本 1.0.8，是否下载？」  ← 默认先问，不偷跑
  │
  ├─ ④ 下载：从清单的 mirrors[] 取，**直连后端，不经过入口**
  │      失败/超时/太慢 → 自动换下一个镜子（这就是你要的"切换"）
  │
  ├─ ⑤ 校验：sha256 必须匹配，不匹配直接删掉重下
  │
  ├─ ⑥ 安装：启动 setup.exe --silent --dir "<实际安装目录>" --launch
  │      主程序自己退出，让安装器接管
  │
  └─ ⑦ 装完新版本启动，回到 ①
```

**关键：清单（几 KB）走入口域名，安装包（10 MB）直连各台。**
入口只发 JSON 和 302，出网几乎为零，带宽各自直出，这才是「总带宽 = 各台之和」。

---

## 3. 清单格式 `update.json`

```json
{
  "schema": 1,
  "version": "1.0.8",
  "minVersion": "1.0.0",
  "publishedAt": "2026-12-10T10:00:00Z",
  "mandatory": false,
  "notes": "修复台前调度切换时窗口闪烁",
  "file": {
    "name": "MacDock-Setup-1.0.8.exe",
    "size": 10953330,
    "sha256": "a3f1...（64 位十六进制）",
    "mirrors": [
      "https://dl1.xx.com/macdock/MacDock-Setup-1.0.8.exe",
      "https://dl2.xx.com/macdock/MacDock-Setup-1.0.8.exe",
      "https://dl3.xx.com/macdock/MacDock-Setup-1.0.8.exe"
    ]
  }
}
```

字段说明：

- `version`：必须和 setup.exe 内嵌的 AssemblyVersion 一致，否则装完还认为有新版本 → **无限更新循环**
- `minVersion`：低于它的版本强制更新（`mandatory` 也强制）
- `mirrors`：顺序即优先级。客户端按顺序试，第 1 个失败换第 2 个
- **清单本身也要多源**：客户端内置 3 个 manifest 地址，任一可用即可

---

## 4. 客户端更新器设计

新增 `prototype/Updater.cs`（约 300~400 行），不引入第三方包。

```csharp
internal sealed class UpdateManifest
{
    public int Schema { get; set; }
    public string Version { get; set; } = "";
    public string MinVersion { get; set; } = "";
    public bool Mandatory { get; set; }
    public string Notes { get; set; } = "";
    public UpdateFile File { get; set; } = new();
}

internal sealed class UpdateFile
{
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public string Sha256 { get; set; } = "";
    public List<string> Mirrors { get; set; } = new();
}
```

### 4.1 检查

```csharp
// 多源拉清单：任一成功立刻返回，全失败返回 null（静默，不打扰用户）
static async Task<UpdateManifest?> FetchManifestAsync(CancellationToken ct)
{
    foreach (var url in ManifestUrls)   // 内置 3 个，带 no-store
    {
        try
        {
            using var resp = await Http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) continue;
            var json = await resp.Content.ReadAsStringAsync(ct);
            var m = JsonSerializer.Deserialize<UpdateManifest>(json);
            if (m?.File?.Mirrors?.Count > 0) return m;
        }
        catch { /* 换下一个 */ }
    }
    return null;
}
```

版本比较**必须用 `Version` 类型**，不能比字符串：

```csharp
// ❌ "1.0.10" < "1.0.9"（字符串比较）
// ✅ new Version("1.0.10") > new Version("1.0.9")
static bool IsNewer(string remote, Version local) =>
    Version.TryParse(remote, out var r) && r > local;
```

### 4.2 下载（多源 failover，这就是"自动切换"）

```csharp
static async Task<string?> DownloadAsync(UpdateManifest m, IProgress<double>? p, CancellationToken ct)
{
    var dest = Path.Combine(UpdateDir, m.File.Name);

    foreach (var url in m.File.Mirrors)   // 按清单顺序，失败就换
    {
        try
        {
            using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode) continue;
            if (m.File.Size > 0 && resp.Content.Headers.ContentLength != m.File.Size) continue;

            await using (var src = await resp.Content.ReadAsStreamAsync(ct))
            await using (var dst = File.Create(dest))
            {
                var buf = new byte[81920];
                long got = 0; int n;
                while ((n = await src.ReadAsync(buf, ct)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n), ct);
                    got += n;
                    p?.Report(m.File.Size > 0 ? got * 100.0 / m.File.Size : 0);
                }
            }

            // sha256 校验：不匹配就删掉，换下一个镜子
            if (await Sha256Async(dest, ct) == m.File.Sha256.ToLowerInvariant())
                return dest;
            File.Delete(dest);
        }
        catch { /* 超时/断流 → 换下一个 */ }
    }
    return null;   // 全挂
}
```

**建议加一个总的超时**（比如 90 秒无进展就换镜子），否则一个卡死的连接会把更新拖死。

### 4.3 安装

```csharp
static void LaunchInstaller(string setupPath)
{
    var dir = ReadInstallLocation();   // 见第 6 节，必须传
    var psi = new ProcessStartInfo(setupPath)
    {
        UseShellExecute = false,
        Arguments = $"--silent --dir \"{dir}\" --launch"
    };
    Process.Start(psi);
    // 主程序随后自己 Application.Current.Shutdown()
}
```

### 4.4 触发时机

| 时机 | 行为 |
|---|---|
| 启动后 30~120 秒随机 | 静默检查（错峰，抄 zuanke8-vue 的 8~28 秒思路，这里放大到分钟级） |
| 之后每 6 小时 | 静默检查 |
| 设置中心「检查更新」按钮 | 手动检查，显示结果 |
| 用户点「立即重启更新」 | 走 4.3 |

**不要**在启动瞬间就发请求——MacDock 对冷启动耗时极敏感（项目里有
`StartupTrace`、`ReadyToRun`、关 `TieredPGO` 一堆优化），更新检查必须让它先跑完。

### 4.5 失败处理原则

| 情况 | 处理 |
|---|---|
| 无网 / 所有镜子都连不上 | 静默，什么都不显示 |
| 清单拉到了但下载全失败 | 提示一句「更新下载失败，稍后自动重试」，不阻塞 |
| sha256 不匹配 | 删文件重下，重试仍失败则放弃 |
| 装完起不来 | 见第 8 节回滚 |
| 用户装的是绿色版（非安装版） | **不自动更新**，只在设置里提示有新版 |

---

## 5. 多服务器：三档方案，推荐 A

### A. 客户端多源 failover（推荐）

清单里给 `mirrors[]`，客户端自己按顺序试、失败就换。

- 服务端**零配置**，每台就是普通静态文件服务器
- 天然容灾：哪台挂了，客户端自己跳过
- 带宽各自直出，不经过任何中转
- 缺点：不是"负载均衡"，是"故障转移"——三台都活着时，第一个镜子会承担大部分流量

**这个缺点可以缓解**：客户端启动时对 `mirrors` 做一次并发探测（各发一个 HEAD），
选响应最快的那台下载。对用户就是「离我最近的服务器」，对你是天然分流。

### B. 入口 302 + 加权随机

```nginx
split_clients "$remote_addr" $dl_host {
    40%  "dl1.xx.com";
    35%  "dl2.xx.com";
    25%  "dl3.xx.com";
}
location = /macdock/latest.exe {
    add_header Cache-Control "no-store" always;
    return 302 https://$dl_host$request_uri;
}
```

- 权重按带宽配，改权重改配置重载即可
- 按 `$remote_addr` hash，同一用户固定落到同一台（可缓存友好）
- **做不到按实时负载切换**，只是按权重分流

### C. OpenResty + Lua 真负载感知

读各后端的 `stub_status`，取 `active connections` 最少的返回 302。

- 这才是你最初描述的「哪台压力大就换哪台」
- 代价：要装 OpenResty、写 Lua、维护一套后端健康探测
- **以你现在的量，收益接近于零**——见下一节

### 为什么不建议现在就上 C

10.45 MB 的包，5 Mbps 固定带宽下：

- 一台下完约 **17 秒**（10.45 / 0.625）
- 一台一天满载能出 **54 GB**，约 **5000 次下载**

你说的场景是"好几个人一起下载"。几个人 × 17 秒，任何一台 5 Mbps 都毫无压力。
**多服务器对你的真实价值是容灾（某台挂了还能下），不是分流。**

建议：先上 A，把它跑通。等真有单日几百次下载了，再考虑 B 或 C。

---

## 6. 上线前必须先改的 4 处

这几处不改，自动更新会出故障。都是现有代码的问题。

### 6.1 版本号硬编码 5 处 → 单一来源

现状：`build-installer.ps1:17`、`Installer.cs:22`、三个 `.csproj` 各写死 `1.0.0`。
漏改任何一处，就会出现「装完还提示有新版本」的死循环。

改法：

```powershell
# build-installer.ps1 加参数
param([Parameter(Mandatory)][string]$Version)
# 传给三个工程
dotnet publish ... -p:Version=$Version
```

```csharp
// Installer.cs：不再硬编码，读自己的程序集版本
internal static string Version =>
    typeof(InstallInfo).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
```

好处：`DisplayVersion` 注册表项、清单、主程序显示的版本，全部自动一致。

### 6.2 `--silent` 不支持安装目录 → 必须加 `--dir`

现状：`SetupForm.cs` 的 silent 分支直接 `new Installer.Options()`，装到默认路径。
用户在安装界面里改过目录的话，自动更新会**装出第二份**，Dock 列表里可能两个。

改法：

```csharp
// 解析 --dir "路径"
var dirArg = args.SkipWhile(a => !a.Equals("--dir", StringComparison.OrdinalIgnoreCase))
                .Skip(1).FirstOrDefault();
var opt = new Installer.Options();
if (!string.IsNullOrWhiteSpace(dirArg)) opt.Dir = dirArg;
Installer.Run(opt);
```

客户端侧从注册表读实际目录：

```csharp
const string Key = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\MacDockDesktop";
using var k = Registry.CurrentUser.OpenSubKey(Key);
var dir = k?.GetValue("InstallLocation") as string;
// 读不到 = 绿色版，不自动更新
// 还要校验：当前进程路径 == Path.Combine(dir, "MacDockPrototype.exe")
```

### 6.3 `--silent` 装完不启动 → 必须加 `--launch`

现状：`SetupForm.cs:17` 明写「装完不启动」。自动更新装完如果没人启动，
用户会以为 Dock 没了。

改法：silent 分支里装完判断 `--launch`，然后 `Process.Start(exePath)`。

### 6.4 任务栏恢复必须验证

Dock 运行时会**隐藏 Windows 任务栏**。更新流程是「主程序退出 → 安装 → 新版启动」，
中间如果退出没走正常路径（被强杀），任务栏可能停在隐藏状态，用户会以为系统坏了。

现有 `Installer.CloseRunning()` 是先 `WM_CLOSE` 等 4 秒、不走才强杀，方向是对的。
**但这条必须实测**：更新完成后检查任务栏是否正常出现、Dock 是否正常重新隐藏。
项目里已有 `RestoreWorkAreaIfLeaked`（`DockWindow.xaml.cs:1190`）这类补救，需要确认它覆盖这条路径。

---

## 7. 发版流程

```
① 改版本：.\publish.ps1 -Version 1.0.8
② 构建：  build-installer.ps1 -Version 1.0.8
          → dist/MacDock-Setup-1.0.8.exe
③ 算 hash：sha256 + size
④ 生成 update.json
⑤ 同步到各台：先传 exe，最后传 update.json   ← 顺序不能反
⑥ 抽查：curl 每台的 update.json 和 exe 的 HEAD
```

**⑤ 的顺序是硬要求**：如果先传清单，客户端会立刻拿到新版本号，
但那时 exe 还没到各台 → 全部 404。反过来（先传 exe 后传清单）坏情况只是
"晚几分钟才能更新"，无害。

同步脚本（`publish.ps1`）大致：

```powershell
param([Parameter(Mandatory)][string]$Version)
$ErrorActionPreference = 'Stop'
$exe = "prototype\installer\dist\MacDock-Setup-$Version.exe"
if (!(Test-Path $exe)) { throw "找不到 $exe，先跑 build-installer.ps1" }

$sha  = (Get-FileHash $exe -Algorithm SHA256).Hash.ToLower()
$size = (Get-Item $exe).Length

# 1) 先传 exe 到每台
foreach ($h in $Hosts) {
    scp $exe "${h}:/var/www/dl/macdock/MacDock-Setup-$Version.exe"
}
# 2) 再传清单（用同一份内容，各台都放，保证任一入口可用）
$json = @{ schema=1; version=$Version; ...; file=@{ sha256=$sha; size=$size; mirrors=@(...) } } | ConvertTo-Json -Depth 5
$json | Set-Content update.json -Encoding utf8
foreach ($h in $Hosts) {
    scp update.json "${h}:/var/www/dl/macdock/update.json"
}
# 3) 抽查
foreach ($h in $Hosts) {
    curl.exe -sI "https://$h/macdock/MacDock-Setup-$Version.exe" | Select-String "200|Content-Length"
}
```

---

## 8. 安全（这条不能省）

自动更新通道 = **远程代码执行入口**。做错了，等于给每个用户装了个后门。

必须做到：

1. **HTTPS**，且证书有效。客户端不能用「忽略证书错误」的写法
2. **sha256 校验**，清单里的 hash 和下载下来的文件必须一致
3. **版本单调递增**，拒绝比当前版本低的（防降级攻击）
4. 清单响应带 `Cache-Control: no-store`，防止中间层缓存旧清单

当前项目有 `MacDockDev.pfx`（自签证书），**不能用于公开分发**——
用户机器不信任它。所以现阶段靠 HTTPS + sha256；等量大了再考虑买代码签名证书，
那样连 SmartScreen 警告也能消掉。

---

## 9. 回滚

装完新版本起不来怎么办？三个层次：

1. **保留上一版安装包**：更新时把旧的 `MacDock-Setup-x.exe` 留在 `%LOCALAPPDATA%\MacDockDesktop\update\`，
   起不来时用户能手动重装
2. **首次启动自检**：新版启动后写一个 marker 文件，稳定运行 60 秒后标记 ok。
   下次启动发现 marker 缺失 = 上次异常 → 提示「新版本启动异常，是否回滚？」
3. **清单侧止血**：把 `update.json` 的 `version` 改回旧版号，
   还没更新的用户就不会中招（已经更新的人不受影响）

第 3 条最快，发版出问题时**先做这个**。

---

## 10. 需要你提供的数字

方案本身不依赖这些，但落地配置要：

| 项 | 为什么需要 |
|---|---|
| 几台服务器、哪家云 | 决定用 `scp` 还是阿里云 OSS 的 CLI 同步 |
| 每台公网带宽 Mbps + 计费方式 | 验算上面的容量；固定带宽才能"多台相加" |
| 有没有已备案域名 | 国内服务器绑域名必须备案，否则 80/443 直接被拦 |
| 域名能否上 CDN | 如果能，其实比多服务器更省事（CDN 按流量计费，但你量小，可能更便宜） |

**特别提醒**：如果这几台是阿里云国内机器，域名没备案的话，
`https://dl.xx.com` 根本访问不了。这种情况下要么去备案，要么把安装包放对象存储
（OSS/COS 不需要备案，走它们给的域名）。

---

## 11. 实施顺序建议

| 阶段 | 内容 | 产出 |
|---|---|---|
| 1 | 改 6.1~6.3（版本单一来源、`--dir`、`--launch`） | 安装器具备被自动调用的能力 |
| 2 | 写 `Updater.cs` + 设置中心入口 | 客户端能检查、下载、校验 |
| 3 | 写 `publish.ps1` + 单台服务器 | 能完整走通一次更新（**先单台**） |
| 4 | 加第 2、3 台 + `mirrors[]` | 多源切换生效 |
| 5 | 实测：断网、改目录、任务栏、回滚 | 填第 6.4 的验证空白 |

**先单台跑通再上多台**——多源切换是在单源跑通之后加的，不要一开始就并行搞两件事。
