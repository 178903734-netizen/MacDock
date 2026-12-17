using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace MacDockPrototype;

internal static class QuickLook
{
    static QuickLookWindow? current;
    static int request;
    static int reading;

    public static void Close()
    {
        request++;
        current?.Close();
        current = null;
    }

    public static void Show(string path, Window? owner = null)
    {
        Close();
        var window = new QuickLookWindow(path);
        if (owner != null) window.Owner = owner;
        current = window;
        window.Closed += (_,_) => { if (current == window) current = null; };
        window.Show();
        window.Activate();
    }

    public static async void FromExplorer()
    {
        if (current?.IsActive == true) { Close(); return; }
        if (Interlocked.Exchange(ref reading, 1) != 0) return;
        var ui = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        var hwnd = GetForegroundWindow();
        int id = ++request;
        var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try { ready.TrySetResult(Selected(hwnd)); }
            catch { ready.TrySetResult(""); }
            finally { Interlocked.Exchange(ref reading, 0); }
        }) { IsBackground = true, Name = "MacDock.ExplorerSelection" };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        string path = await Task.WhenAny(ready.Task, Task.Delay(2500)) == ready.Task ? ready.Task.Result : "";
        if (!ui.HasShutdownStarted) _ = ui.InvokeAsync(() =>
        {
            if (request == id && hwnd == GetForegroundWindow()) Show(path);
        });
    }

    static string Selected(IntPtr hwnd)
    {
        var refs = new Stack<object>();
        dynamic Keep(object o) { if (o != null && Marshal.IsComObject(o)) refs.Push(o); return o!; }
        try
        {
            dynamic shell = Keep(Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!);
            dynamic windows = Keep(shell.Windows());
            var matches = new List<object>();
            for (int i = 0; i < windows.Count; i++)
            {
                try
                {
                    dynamic w = Keep(windows.Item(i));
                    if ((long)w.HWND == hwnd.ToInt64() &&
                        string.Equals(Path.GetFileName((string)w.FullName),"explorer.exe",StringComparison.OrdinalIgnoreCase))
                        matches.Add(w);
                }
                catch { /* 窗口可能已关闭 */ }
            }
            // Win11 多标签窗口共享 HWND。无法分辨活动页时不猜测。
            foreach (dynamic w in matches)
            {
                if (matches.Count > 1)
                {
                    Guid service = new("4C96BE40-915C-11CF-99D3-00AA004AE837");
                    var iid = typeof(IShellBrowser).GUID;
                    if (((IServiceProvider)w).QueryService(ref service,ref iid,out var browser) < 0) continue;
                    Keep(browser);
                    if (browser.GetWindow(out var tab) < 0 || !IsWindowVisible(tab)) continue;
                }
                dynamic doc = Keep(w.Document);
                dynamic items = Keep(doc.SelectedItems());
                if (items.Count > 0) return (string)Keep(items.Item(0)).Path;
                return "";
            }
            return "";
        }
        finally
        {
            foreach (var o in refs) try { Marshal.ReleaseComObject(o); } catch { }
        }
    }
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IServiceProvider { [PreserveSig] int QueryService(ref Guid service,ref Guid iid,out IShellBrowser browser); }
    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellBrowser { [PreserveSig] int GetWindow(out IntPtr hwnd); }
}

internal sealed class QuickLookWindow : Window
{
    static SolidColorBrush Ink(uint n) => new(Color.FromRgb((byte)(n >> 16), (byte)(n >> 8), (byte)n));
    readonly string path;
    readonly Grid stage = new();
    readonly TextBlock kind = Label("快速预览",12,0x285EAA);
    readonly TextBlock status = Label("",12,0x536174);
    readonly TextBlock count = Label("",13);
    readonly StackPanel nav = new() { Orientation = Orientation.Horizontal };
    readonly Button prev, next;
    CancellationTokenSource? pending;
    MediaElement? media;
    int index, pages = 1;

    static TextBlock Label(string text, double size=14, uint color=0x1C2635) => new()
    {
        Text=text, FontSize=size, Foreground=Ink(color), VerticalAlignment=VerticalAlignment.Center,
        TextTrimming=TextTrimming.CharacterEllipsis
    };

    static Button ActionButton(string title, Action act, string hint)
    {
        var button = new Button { Content=title, ToolTip=hint, BorderThickness=new Thickness(0),
            Background=Ink(0xEFF2F6), Foreground=Ink(0x34445B), Cursor=Cursors.Hand,
            FontSize=15, MinWidth=32, Height=32, Padding=new Thickness(9,0,9,0) };
        var style = new Style(typeof(Border));
        style.Setters.Add(new Setter(Border.CornerRadiusProperty, new CornerRadius(10)));
        button.Resources[typeof(Border)] = style;
        button.Click += (_,_) => act();
        return button;
    }

    internal QuickLookWindow(string path)
    {
        this.path = path;
        Title = "快速预览";
        WindowStyle=WindowStyle.None;
        AllowsTransparency=true;
        Background=Brushes.Transparent;
        ResizeMode=ResizeMode.NoResize;
        ShowInTaskbar=false;
        WindowStartupLocation=WindowStartupLocation.CenterScreen;
        Width=Math.Min(880,SystemParameters.WorkArea.Width);
        Height=Math.Min(650,SystemParameters.WorkArea.Height);
        FontFamily=new FontFamily("Microsoft YaHei UI");
        UseLayoutRounding=true;

        var layout = new DockPanel();
        Content=new Border { Background=Brushes.White, CornerRadius=new CornerRadius(21), BorderThickness=new Thickness(1),
            BorderBrush=Ink(0xDCE2EA), Margin=new Thickness(20), Padding=new Thickness(20,0,20,0), Child=layout,
            Effect=new DropShadowEffect { BlurRadius=19, ShadowDepth=4, Opacity=0.2 } };
        var top=new DockPanel { Height=68, Background=Brushes.Transparent };
        top.MouseLeftButtonDown += (_,e) => { if (e.LeftButton==MouseButtonState.Pressed) DragMove(); };
        DockPanel.SetDock(top,Dock.Top);
        layout.Children.Add(top);
        var close=ActionButton("×", Close, "关闭预览");
        close.FontSize=21;
        DockPanel.SetDock(close,Dock.Right);
        top.Children.Add(close);
        top.Children.Add(new Border { CornerRadius=new CornerRadius(8), Background=Ink(0xEDF4FF),
            Padding=new Thickness(10,5,10,5), VerticalAlignment=VerticalAlignment.Center, Child=kind });
        var name=Label(string.IsNullOrEmpty(path)?"快速预览":Path.GetFileName(Path.TrimEndingDirectorySeparator(path)),16);
        name.Margin=new Thickness(12,0,12,0);
        name.FontWeight=FontWeights.SemiBold;
        top.Children.Add(name);
        var bottom=new DockPanel { Height=58 };
        DockPanel.SetDock(bottom,Dock.Bottom);
        layout.Children.Add(bottom);
        var keys=Label("空格 / Esc 关闭",12,0x657083);
        DockPanel.SetDock(keys,Dock.Right);
        bottom.Children.Add(keys);
        prev=ActionButton("←",()=>Turn(index-1),"上一页");
        next=ActionButton("→",()=>Turn(index+1),"下一页");
        nav.Children.Add(prev);
        count.Margin=new Thickness(12,0,12,0);
        nav.Children.Add(count);
        nav.Children.Add(next);
        nav.Margin=new Thickness(0,0,15,0);
        nav.Visibility=Visibility.Collapsed;
        bottom.Children.Add(nav);
        status.Margin=new Thickness(0,0,8,0);
        bottom.Children.Add(status);
        layout.Children.Add(new Border { CornerRadius=new CornerRadius(12), Background=Ink(0xF4F6F9),
            Padding=new Thickness(12),Child=stage });
        PreviewKeyDown += (_,e) =>
        {
            if (e.Key is Key.Space or Key.Escape) Close();
            else if (e.Key is Key.Left or Key.PageUp) Turn(index-1);
            else if (e.Key is Key.Right or Key.PageDown) Turn(index+1);
            else return;
            e.Handled=true;
        };
        Loaded += (_,_) => Turn(0);
        Closed += (_,_) => { Stop(); Content=null; };
    }

    void Stop()
    {
        pending?.Cancel();
        pending?.Dispose();
        pending=null;
        media?.Close();
        media=null;
        stage.Children.Clear();
    }

    void Message(string text)
    {
        stage.Children.Clear();
        var label=Label(text,15,0x475569);
        label.HorizontalAlignment=HorizontalAlignment.Center;
        label.TextWrapping=TextWrapping.Wrap;
        stage.Children.Add(label);
    }

    async void Turn(int page)
    {
        if (page<0 || page>=pages) return;
        Stop();
        if (string.IsNullOrWhiteSpace(path)) { Message("请在前台资源管理器中选中一个文件或文件夹。"); return; }
        index=page;
        Message("正在读取…");
        var token=(pending=new CancellationTokenSource()).Token;
        try
        {
            var content=await Task.Run(()=>QuickLookContent.Load(path,page,token),token);
            if (!token.IsCancellationRequested) await Dispatcher.InvokeAsync(() =>
            {
                if (!token.IsCancellationRequested) Display(content);
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!token.IsCancellationRequested && !Dispatcher.HasShutdownStarted)
                _ = Dispatcher.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested) return;
                    status.Text="无法预览";
                    Message("请检查文件是否存在、可读取且未加密，或用原应用打开。");
                });
        }
    }

    internal void Display(QuickLookContent content)
    {
        stage.Children.Clear();
        kind.Text=content.Kind;
        status.Text=content.Summary;
        pages=content.Pages;
        nav.Visibility=pages>1 ? Visibility.Visible:Visibility.Collapsed;
        prev.IsEnabled=index>0;
        next.IsEnabled=index+1<pages;
        count.Text=$"{index+1} / {pages}";
        if (content.Picture!=null)
            stage.Children.Add(new Image { Source=content.Picture, Stretch=Stretch.Uniform });
        else if (content.Media)
        {
            var player=media=new MediaElement { LoadedBehavior=MediaState.Manual, UnloadedBehavior=MediaState.Close,
                Stretch=Stretch.Uniform, Volume=0.45 };
            bool playing=false;
            var play=ActionButton("播放",()=>{}, "播放或暂停");
            play.HorizontalAlignment=HorizontalAlignment.Center;
            play.VerticalAlignment=VerticalAlignment.Bottom;
            play.Click += (_,_) =>
            {
                if (playing) player.Pause(); else player.Play();
                playing=!playing;
                play.Content=playing?"暂停":"播放";
            };
            player.MediaEnded += (_,_) => { player.Stop(); playing=false; play.Content="播放"; };
            player.MediaFailed += (_,_) =>
            {
                if (media == player) { player.Close(); Message("无法播放此格式，请检查系统解码器。"); }
            };
            stage.Children.Add(player);
            stage.Children.Add(play);
            player.Source=new Uri(path);
            player.Pause();
        }
        else
        {
            var text=Label(content.Text??"",15);
            text.TextWrapping=TextWrapping.Wrap;
            text.TextTrimming=TextTrimming.None;
            text.LineHeight=27;
            text.VerticalAlignment=VerticalAlignment.Top;
            text.Margin=new Thickness(14,6,14,6);
            stage.Children.Add(new ScrollViewer { Content=text, VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled });
        }
    }
}

