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
/// 前提：应用有包标识（稀疏包）+ 清单声明 userNotificationListener 能力 + 用户授权一次。
/// 没有包标识时所有方法安全返回 false / 空列表，不会抛到 UI。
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

    public static async Task<(List<NotifGroup> groups, int platform)> FetchAsync()
    {
        var groups = new List<NotifGroup>();
        var platform = 0;
        try
        {
            var listener = UserNotificationListener.Current;
            if (listener == null) return (groups, platform);
            if (listener.GetAccessStatus() != UserNotificationListenerAccessStatus.Allowed) return (groups, platform);

            var notifs = await listener.GetNotificationsAsync(NotificationKinds.Toast);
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

                    var group = groups.FirstOrDefault(g => g.App == appName);
                    if (group == null)
                    {
                        group = new NotifGroup
                        {
                            App = appName,
                            Glyph = appName.Substring(0, 1),
                            Color = PickColor(appName),
                        };
                        groups.Add(group);
                    }
                    group.Items.Add(new NotifItem
                    {
                        Id = n.Id,
                        Aumid = n.AppInfo?.AppUserModelId ?? "",
                        Title = texts[0],
                        Body = string.Join(" ", texts.Skip(1)),
                        Time = Relative(n.CreationTime.ToLocalTime().DateTime),
                    });
                }
                catch { /* 单条坏数据不影响其它通知 */ }
            }
        }
        catch { /* 无身份 / 未授权 / API 异常：返回空 */ }
        return (groups, platform);
    }

    public static void Remove(uint id)
    {
        try { UserNotificationListener.Current?.RemoveNotification(id); } catch { }
    }

    /// <summary>按 AUMID 激活通知来源应用（UserNotificationListener 本身没有“激活原通知”的 API）。</summary>
    public static bool ActivateApp(string aumid)
    {
        if (string.IsNullOrWhiteSpace(aumid)) return false;
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C"));
            if (type == null) return false;
            var mgr = (IApplicationActivationManager?)Activator.CreateInstance(type);
            if (mgr == null) return false;
            var hr = mgr.ActivateApplication(aumid, null, 0, out _);
            return hr >= 0;
        }
        catch { return false; }
    }

    [ComImport, Guid("2e941141-7f97-4756-ba1d-9decde894a3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IApplicationActivationManager
    {
        [PreserveSig] int ActivateApplication(string appUserModelId, string? arguments, int options, out uint processId);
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
