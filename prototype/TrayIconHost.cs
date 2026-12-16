using System.Drawing;
using System.Windows;
using WinForms = System.Windows.Forms;

namespace MacDockPrototype;

/// <summary>
/// 系统托盘里的 MacDock 入口（设置中心的稳定入口：顶栏通知中心被挡住/全屏时也能点）。
/// 用 WinForms 的 NotifyIcon —— WPF 没有托盘 API，自己 P/Invoke Shell_NotifyIcon 要维护
/// 隐藏消息窗口和 NOTIFYICONDATA 布局，不如直接用现成的。
/// 左键单击 / 双击 = 打开设置中心；右键 = 小菜单（设置中心 / 任务栏开关 / 退出）。
/// </summary>
internal sealed class TrayIconHost : IDisposable
{
    private readonly WinForms.NotifyIcon _icon;
    private readonly WinForms.ContextMenuStrip? _menu;
    private readonly WinForms.ToolStripMenuItem? _taskbarItem;
    private bool _disposed;

    public TrayIconHost()
    {
        _icon = new WinForms.NotifyIcon
        {
            Icon = LoadIcon(),
            Text = "MacDock",
            Visible = true,
        };

        _menu = new WinForms.ContextMenuStrip { ShowImageMargin = false };
        _menu.Items.Add("聚焦搜索", null, (_,_) => DockWindow.Current?.ShowSpotlight());
        _menu.Items.Add("工作场景", null, (_,_) => WorkScenes.ShowManager());
        _menu.Items.Add("设置中心…", null, (_, _) => ShowSettings());
        _menu.Items.Add(new WinForms.ToolStripSeparator());

        _taskbarItem = new WinForms.ToolStripMenuItem("隐藏 Windows 任务栏");
        _taskbarItem.Click += (_, _) => ToggleTaskbar();
        _menu.Items.Add(_taskbarItem);
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add("退出 MacDock", null, (_, _) => QuitDock());

        // 打开菜单前把任务栏开关的勾选刷新一次，别显示成过期状态
        _menu.Opening += (_, _) =>
        {
            if (_taskbarItem != null) _taskbarItem.Checked = DockWindow.Current is { TaskbarVisible: false };
        };

        _icon.ContextMenuStrip = _menu;
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left) ShowSettings();
        };
        _icon.DoubleClick += (_, _) => ShowSettings();
    }

    private static void ShowSettings() => SettingsWindow.ShowCenter();

    private static void ToggleTaskbar()
    {
        var dock = DockWindow.Current;
        if (dock == null) return;
        dock.SetTaskbarVisibleFromSettings(!dock.TaskbarVisible);
    }

    private static void QuitDock()
    {
        var dock = DockWindow.Current;
        if (dock != null) dock.RequestExit();
        else Application.Current?.Shutdown();
    }

    private static Icon LoadIcon()
    {
        try
        {
            var info = Application.GetResourceStream(new Uri("assets/MacDock.ico", UriKind.Relative));
            if (info != null)
            {
                // NotifyIcon 需要能随时取用的 icon 句柄，这里保留一份不释放
                return new Icon(info.Stream, new System.Drawing.Size(32, 32));
            }
        }
        catch
        {
            // 回退到 exe 自带图标
        }

        try
        {
            var path = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(path))
            {
                var ico = Icon.ExtractAssociatedIcon(path);
                if (ico != null) return ico;
            }
        }
        catch
        {
            // 最后退回系统默认图标
        }
        return SystemIcons.Application;
    }

    /// <summary>托盘气球提示（安装后首次启动时告诉用户设置在哪）。</summary>
    public void ShowBalloon(string title, string text)
    {
        try
        {
            _icon.BalloonTipTitle = title;
            _icon.BalloonTipText = text;
            _icon.BalloonTipIcon = WinForms.ToolTipIcon.Info;
            _icon.ShowBalloonTip(4000);
        }
        catch
        {
            // 系统通知被关掉时这里会失败，不影响功能
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _icon.Visible = false; } catch { }
        try { _icon.Dispose(); } catch { }
        try { _menu?.Dispose(); } catch { }
    }
}
