using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace MacDockPrototype;

/// <summary>
/// 悬停名称气泡：独立的小透明窗口。
/// 放在 Dock 主窗口里会让主窗口高度多出 30+ DIP，每帧整窗重绘的像素量跟着变大，动画更容易掉帧。
/// </summary>
internal sealed class TipWindow : Window
{
    private readonly TextBlock _text;

    public TipWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        SizeToContent = SizeToContent.WidthAndHeight;
        IsHitTestVisible = false;
        Focusable = false;

        _text = new TextBlock
        {
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x22)),
            Margin = new Thickness(10, 3, 10, 3)
        };

        Content = new Border
        {
            CornerRadius = new CornerRadius(7),
            Background = new SolidColorBrush(Color.FromArgb(0xF2, 0xF3, 0xF3, 0xF7)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x28, 0x00, 0x00, 0x00)),
            BorderThickness = new Thickness(1),
            Child = _text
        };

        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            var ex = Native.GetWindowLongPtr(handle, Native.GWL_EXSTYLE).ToInt64();
            // 鼠标穿透 + 不抢焦点
            Native.SetWindowLongPtr(handle, Native.GWL_EXSTYLE,
                new IntPtr(ex | Native.WS_EX_TRANSPARENT | 0x08000000 | Native.WS_EX_TOOLWINDOW));
        };
    }

    private const double ParkPos = -32000;
    private bool _parked = true;

    /// <summary>启动时预热：先在屏幕外 Show 一次，把建窗口/建分层渲染面的开销提前付掉。</summary>
    public void Warmup()
    {
        try
        {
            Left = ParkPos;
            Top = ParkPos;
            Show();
            _parked = true;
        }
        catch
        {
            // 预热失败不影响功能，退化成第一次悬停时才 Show
        }
    }

    public void ShowTip(string name, double centerXDip, double bottomYDip)
    {
        if (_text.Text != name)
        {
            _text.Text = name;
            UpdateLayout();
        }

        Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var w = ActualWidth > 0 ? ActualWidth : DesiredSize.Width;
        var h = ActualHeight > 0 ? ActualHeight : DesiredSize.Height;

        Left = Math.Round(centerXDip - w / 2);
        Top = Math.Round(bottomYDip - h);
        if (!IsVisible) Show();
        _parked = false;
    }

    /// <summary>
    /// "隐藏"= 停放到屏幕外，窗口一直保持 Show 状态。
    /// Hide()/Show() 每次都要拆建分层窗口的渲染面（几 ms），而且 DWM 会闪一下；停放只是一次位置移动。
    /// </summary>
    public void HideTip()
    {
        if (_parked || !IsVisible) return;
        _parked = true;
        Left = ParkPos;
        Top = ParkPos;
    }
}
