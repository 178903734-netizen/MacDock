using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MacDockPrototype;

/// <summary>
/// 任务栏"截图替身"：启动/退出时用来做"任务栏整体滑出/滑入"的视觉层。
/// 真任务栏只能在显示/隐藏之间瞬切，不能平滑移动（它是 AppBar，逐帧移动会让所有窗口重排）；
/// 所以用一张截图盖在原位置做位移，真任务栏在它下面切换，用户看不到突变。
/// 纯视觉层：不接收任何输入（WS_EX_TRANSPARENT + WS_EX_NOACTIVATE）。
/// </summary>
internal sealed class TaskbarGhostWindow : Window
{
    private const int WS_EX_NOACTIVATE = 0x08000000;

    public TaskbarGhostWindow(BitmapSource shot, Rect rectPx, double dpi)
    {
        if (dpi <= 0) dpi = 1;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        IsHitTestVisible = false;
        Focusable = false;
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;

        Width = rectPx.Width / dpi;
        Height = rectPx.Height / dpi;
        Left = rectPx.Left / dpi;
        Top = rectPx.Top / dpi;

        Content = new Image
        {
            Source = shot,
            Stretch = Stretch.Fill,
            SnapsToDevicePixels = true
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        var ex = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE).ToInt64();
        Native.SetWindowLongPtr(hwnd, Native.GWL_EXSTYLE,
            new IntPtr(ex | Native.WS_EX_TOOLWINDOW | Native.WS_EX_TRANSPARENT | WS_EX_NOACTIVATE));
    }
}
