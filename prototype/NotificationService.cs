using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace MacDockPrototype;

/// <summary>
/// 读 Windows 系统通知（UserNotificationListener）。
/// 以授权结果和实际读取为准，包标识仅作失败诊断。读取失败不得冒充空列表。
/// </summary>
internal static class NotificationService
{
    /// <summary>通知增删时触发（UserNotificationListener.NotificationChanged 转发）。</summary>
    public static event Action? Changed;

    static bool _watching;

    public static void StartWatching()
    {
        if (_watching) return;
        try
        {
            var listener = UserNotificationListener.Current;
            if (listener == null) return;
            // 事件是「实时」的主路；某些桌面/凭证环境下 WinRT 不会触发，日志留一行好判断
            listener.NotificationChanged += (_, e) =>
            {
                RunLog.AppendFly($"notif: changed kind={e.ChangeKind} id={e.UserNotificationId}");
                Changed?.Invoke();
            };
            _watching = true;
        }
        catch { /* 无身份/未授权 */ }
    }

    public static bool HasIdentity()
    {
        try { return Windows.ApplicationModel.Package.Current != null; }
        catch { return false; }
    }

    public static bool IsAccessAllowed()
    {
        try
        {
            var listener = UserNotificationListener.Current;
            return listener != null && listener.GetAccessStatus() == UserNotificationListenerAccessStatus.Allowed;
        }
        catch { return false; }
    }

    /// <summary>首次调用会弹一次系统授权框（必须在 UI 线程）。</summary>
    public static async Task<bool> EnsureAccessAsync()
    {
        try
        {
            var listener = UserNotificationListener.Current;
            if (listener == null) return false;
            var status = listener.GetAccessStatus();
            if (status == UserNotificationListenerAccessStatus.Allowed) return true;
            if (status == UserNotificationListenerAccessStatus.Denied) return false;
            var result = await listener.RequestAccessAsync();
            return result == UserNotificationListenerAccessStatus.Allowed;
        }
        catch { return false; }
    }

    public static async Task<(List<NotifGroup> groups, int platform, string? error)> FetchAsync()
    {
        var result = await ReadAsync();
        return (result.groups, result.platform, result.error);
    }

    public static async Task<(List<NotifGroup> groups, int platform, string? error, bool accessLost)> ReadAsync()
    {
        var groups = new List<NotifGroup>();
        var platform = 0;
        try
        {
            var listener = UserNotificationListener.Current;
            if (listener == null) return (groups, 0, "通知服务不可用", false);
            var status = listener.GetAccessStatus();
            if (status != UserNotificationListenerAccessStatus.Allowed)
                return (groups, 0, status == UserNotificationListenerAccessStatus.Denied
                    ? "请在 Windows 设置中允许通知访问" : "点此申请通知访问权限", true);

            var notifs = await listener.GetNotificationsAsync(NotificationKinds.Toast)
                .AsTask().WaitAsync(TimeSpan.FromSeconds(8));
            platform = notifs.Count;
            foreach (var n in notifs)
            {
                try
                {
                    var appName = n.AppInfo?.DisplayInfo?.DisplayName;
                    if (string.IsNullOrWhiteSpace(appName)) appName = "通知";

                    var binding = n.Notification?.Visual?.GetBinding(KnownNotificationBindings.ToastGeneric);
                    if (binding == null) continue;
                    var texts = binding.GetTextElements()
                        .Select(t => t.Text)
                        .Where(t => !string.IsNullOrWhiteSpace(t))
                        .ToList();
                    if (texts.Count == 0) continue;

                    var aumid = n.AppInfo?.AppUserModelId ?? "";
                    var key = aumid.Length == 0 ? appName : aumid;
                    var group = groups.FirstOrDefault(g => g.Key == key);
                    if (group == null)
                    {
                        group = new NotifGroup
                        {
                            App = appName,
                            Key = key,
                            Glyph = appName.Substring(0, 1),
                            Color = PickColor(appName),
                        };
                        groups.Add(group);
                    }
                    var created = n.CreationTime.ToLocalTime().DateTime;
                    group.Items.Add(new NotifItem
                    {
                        Id = n.Id,
                        Aumid = aumid,
                        Title = texts[0],
                        Body = string.Join(" ", texts.Skip(1)),
                        CreatedAt = created,
                        Time = Relative(created),
                    });
                }
                catch { /* 单条坏数据不影响其它通知 */ }
            }

            groups.RemoveAll(g => g.Items.Count == 0);
            if (platform > 0 && groups.Count == 0)
                return (groups, platform, "系统通知暂时无法解析", false);
            SortByTime(groups);
        }
        catch (Exception ex)
        {
            return (groups, platform, $"通知读取失败 (0x{ex.HResult:X8})", ex is UnauthorizedAccessException);
        }
        return (groups, platform, null, false);
    }

    /// <summary>
    /// 按时间排好：组内新的在前；组按各自最新一条排（最新来通知的应用排最上面）。
    /// GetNotificationsAsync 不保证返回顺序，也不保证按时间排 —— 不排的话面板显示的就是 API 的原始顺序。
    /// 时间相同的用 Id 兜底（Id 单调递增）：面板指纹按顺序算，顺序抖动会被当成"数据变了"而白白重建面板。
    /// </summary>
    internal static void SortByTime(List<NotifGroup> groups)
    {
        foreach (var g in groups)
        {
            if (g.Items.Count < 2) continue;
            var sorted = g.Items
                .OrderByDescending(i => i.CreatedAt)
                .ThenByDescending(i => i.Id)
                .ToList();
            g.Items.Clear();
            g.Items.AddRange(sorted);
        }

        // 组内已经排好，Items[0] 就是这一组最新的一条；空组（理论上不会有）排到最后
        var ordered = groups
            .OrderByDescending(g => g.Items.Count > 0 ? g.Items[0].CreatedAt : DateTime.MinValue)
            .ThenByDescending(g => g.Items.Count > 0 ? g.Items[0].Id : 0u)
            .ToList();
        groups.Clear();
        groups.AddRange(ordered);
    }

    public static bool Remove(uint id)
    {
        try
        {
            var listener = UserNotificationListener.Current;
            if (listener == null) return false;
            listener.RemoveNotification(id);
            return true;
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"notif: remove failed 0x{ex.HResult:X8}");
            return false;
        }
    }

    /// <summary>按 AUMID 激活通知来源应用（UserNotificationListener 本身没有“激活原通知”的 API）。</summary>
    public static bool ActivateApp(string aumid) => ActivateApp(aumid, null);

    /// <summary>
    /// 按 AUMID 激活应用，可带应用自己写进 toast 的启动参数。
    /// <paramref name="arguments"/> 非空时应用会收到它，从而能自己跳到对应页面 —— 这正是点原生 toast 时发生的事。
    /// </summary>
    public static bool ActivateApp(string aumid, string? arguments)
    {
        if (string.IsNullOrWhiteSpace(aumid)) return false;
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C"));
            if (type == null) return false;
            var mgr = (IApplicationActivationManager?)Activator.CreateInstance(type);
            if (mgr == null) return false;
            var hr = mgr.ActivateApplication(aumid, arguments, 0, out _);
            return hr >= 0;
        }
        catch { return false; }
    }

    /// <summary>
    /// 按通知自己声明的点击目标激活，等价于用户去点原生 toast。
    ///
    /// 三条路依次尝试（对应 Windows 自己点击时的分派，见 <see cref="Classify"/>）：
    ///   1. protocol / launch 本身是 URI → 交给默认处理器打开；
    ///   2. 应用注册了通知激活器（CustomActivator CLSID）→ 直接调它的 Activate，launch 原样交回；
    ///   3. 其余按 AUMID 激活并把 launch 当 arguments 传进去。
    ///
    /// 全部不成立返回 false，调用方退回“激活应用窗口”，保证点了至少不会毫无反应。
    /// </summary>
    public static bool ActivateWithTarget(string aumid, NotificationStore.Target? target)
    {
        var route = Classify(aumid, target);
        if (route.Route == Route.None) return false;

        var launch = target!.Launch;
        switch (route.Route)
        {
            case Route.Protocol:
                if (ShellOpen(launch))
                {
                    RunLog.AppendFly($"notif: activate protocol {launch}");
                    return true;
                }
                break;
            case Route.CustomActivator:
                if (InvokeActivator(route.Clsid!.Value, aumid, launch))
                {
                    RunLog.AppendFly($"notif: activate custom {aumid} launch={launch}");
                    return true;
                }
                break;
            case Route.Aumid:
                if (ActivateApp(aumid, launch))
                {
                    RunLog.AppendFly($"notif: activate aumid {aumid} launch={launch}");
                    return true;
                }
                break;
        }
        return false;
    }

    internal enum Route
    {
        /// <summary>没有可用目标（通知没写 launch，或 aumid 也空）：只能退回"打开应用"。</summary>
        None,
        /// <summary>用默认处理器打开 launch（协议 / URI）。</summary>
        Protocol,
        /// <summary>调应用自己注册的通知激活器。</summary>
        CustomActivator,
        /// <summary>按 AUMID 激活并把 launch 当参数传进去。</summary>
        Aumid,
    }

    internal readonly struct RoutePlan
    {
        public readonly Route Route;
        public readonly Guid? Clsid;
        public RoutePlan(Route route, Guid? clsid = null) { Route = route; Clsid = clsid; }
    }

    /// <summary>
    /// 判断这条通知该走哪条路（纯判断，不触发任何激活）。
    /// 抽出来是为了能自检：激活本身有副作用，决策逻辑不该只能靠"点一下看反应"来验证。
    /// </summary>
    internal static RoutePlan Classify(string aumid, NotificationStore.Target? target)
    {
        if (target == null || !target.HasLaunch) return new RoutePlan(Route.None);

        var launch = target.Launch;
        if (target.ActivationType.Equals("protocol", StringComparison.OrdinalIgnoreCase) || LooksLikeUri(launch))
            return new RoutePlan(Route.Protocol);

        if (string.IsNullOrWhiteSpace(aumid)) return new RoutePlan(Route.None);

        var clsid = CustomActivatorOf(aumid);
        if (clsid != null) return new RoutePlan(Route.CustomActivator, clsid);

        return new RoutePlan(Route.Aumid);
    }

    /// <summary>launch 是不是 scheme:... 形式的 URI（"type=click&amp;tag=..." 这种参数串不算）。</summary>
    internal static bool LooksLikeUri(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return false;
        var colon = s.IndexOf(':');
        if (colon <= 0 || !char.IsLetter(s[0])) return false;
        for (var i = 0; i < colon; i++)
        {
            var c = s[i];
            if (!char.IsLetterOrDigit(c) && c != '+' && c != '-' && c != '.') return false;
        }
        return true;
    }

    static bool ShellOpen(string uri)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"notif: shell open failed {uri} {ex.GetType().Name}");
            return false;
        }
    }

    /// <summary>应用在 HKCU\Software\Classes\AppUserModelId\&lt;AUMID&gt; 下注册的通知激活器 CLSID。</summary>
    static Guid? CustomActivatorOf(string aumid)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Classes\AppUserModelId\" + aumid);
            if (key?.GetValue("CustomActivator") is not string raw || string.IsNullOrWhiteSpace(raw)) return null;
            return Guid.TryParse(raw.Trim().Trim('{', '}'), out var g) ? g : null;
        }
        catch { return null; }
    }

    /// <summary>调应用自己的通知激活器，等价于 shell 在用户点击 toast 时做的事。</summary>
    static bool InvokeActivator(Guid clsid, string aumid, string launch)
    {
        try
        {
            var type = Type.GetTypeFromCLSID(clsid);
            if (type == null) return false;
            if (Activator.CreateInstance(type) is not INotificationActivationCallback callback) return false;
            callback.Activate(aumid, launch, IntPtr.Zero, 0);
            return true;
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"notif: activator {clsid:B} failed {ex.GetType().Name}");
            return false;
        }
    }

    [ComImport, Guid("2e941141-7f97-4756-ba1d-9decde894a3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IApplicationActivationManager
    {
        [PreserveSig] int ActivateApplication(string appUserModelId, string? arguments, int options, out uint processId);
    }

    /// <summary>桌面应用在注册 toast 激活器时实现的那个接口（shell 点击 toast 时调它）。</summary>
    [ComImport, Guid("53e31837-6600-4a81-9395-75cffe746f94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface INotificationActivationCallback
    {
        void Activate(
            [MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
            [MarshalAs(UnmanagedType.LPWStr)] string invokedArgs,
            IntPtr data,
            uint count);
    }

    static string Relative(DateTime t)
    {
        var d = DateTime.Now - t;
        if (d.TotalMinutes < 1) return "刚刚";
        if (d.TotalHours < 1) return (int)d.TotalMinutes + " 分钟前";
        if (d.TotalDays < 1) return (int)d.TotalHours + " 小时前";
        return (int)d.TotalDays + " 天前";
    }

    static string PickColor(string app)
    {
        var palette = new[] { "#0A84FF", "#26C281", "#F2994A", "#9B51E0", "#EB5757", "#8E8E93" };
        var i = Math.Abs(app.GetHashCode()) % palette.Length;
        return palette[i];
    }
}
