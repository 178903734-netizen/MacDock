using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace MacDockPrototype;

// 只使用本测试创建的透明窗口。不给调度器启动全局发现、工作区接管和 GPU 图层。
internal sealed partial class StageManager
{
    internal static async Task TestFloatingAsync(Action<bool,string> check)
    {
        var windows = new List<Window>();
        using var manager = new StageManager(Dispatcher.CurrentDispatcher,1)
        {
            _layout = StageLayout.Compute(1),
            _layer = new StageLayer(),
            _enabled = true,
            _mode = Mode.Idle
        };
        Win Add(string exe, Group g, int x, bool fresh)
        {
            var view = new Window
            {
                Width=330, Height=230, Left=x, Top=100, WindowStyle=WindowStyle.None,
                ShowInTaskbar=false, ShowActivated=false, AllowsTransparency=true, Opacity=0,
                IsHitTestVisible=false, ResizeMode=ResizeMode.NoResize
            };
            windows.Add(view);
            view.Show();
            var h = new WindowInteropHelper(view).Handle;
            var rect = RunningApps.WindowRectPx(h)!.Value;
            var w = new Win { Hwnd=h, ExePath=exe, GroupId=g.Id, RectPx=rect, OrigPx=rect, SizePx=rect,
                InStack=fresh, Fresh=fresh, TexKey=1000+windows.Count, StackQuadId=windows.Count*2,
                AboveQuadId=windows.Count*2+1 };
            g.Wins.Add(w);
            manager._wins.Add(h,w);
            return w;
        }

        try
        {
            var work = new Group { Id=1, SetId="test-only", CardQuadId=99 };
            var utility = new Group { Id=2, ExePath="recorder.exe" };
            manager._groups.AddRange([work, utility]);
            var editor = Add("editor.exe",work,200,false);
            var browser = Add("browser.exe",work,600,false);
            var recorder = Add("recorder.exe",utility,300,true);
            var fresh = new List<Win> { recorder };
            bool LayoutUnchanged() => manager.StageColumnCount()==2 && manager.LiveStageWins().Count==2 &&
                editor.InLayout && browser.InLayout && !editor.Parked && !browser.Parked &&
                RunningApps.WindowRectPx(editor.Hwnd)==editor.OrigPx && RunningApps.WindowRectPx(browser.Hwnd)==browser.OrigPx;
            check(manager._openMode==StageOpenMode.Classic && LayoutUnchanged(),"classic default and two-column app set");
            manager.AcceptFloatingWindows(fresh);
            check(fresh.Count==1 && recorder.InStack,"classic leaves new window to standard transition");
            var legacy = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("""{"StageFreeMode":true}""")!;
            check(legacy.StageMode==StageOpenMode.Free,"free mode restored from old profile");
            var settings = AppSettings.Current;
            settings.StageMode=StageOpenMode.Smart;
            manager.SetOpenMode(settings.StageMode);
            var screen = Add(@"D:\tools\屏幕录制.exe",utility,280,true);
            screen.SizePx=new Rect(0,0,1200,900);
            manager.OnForeground(screen.Hwnd);
            var batch = new List<Win>{screen};
            manager.AcceptFloatingWindows(batch);
            check(screen.Floating && batch.Count==0 && manager._pendingGroupId==0 && LayoutUnchanged(),
                "smart recognizes recorder standby regardless of size and preserves both columns");
            screen.InStack=true;
            manager.EnterBusy();
            check(manager.TryHandleDockClick(screen.ExePath) && manager._pendingFloat?.Window==screen,
                "smart recalls a stacked recorder via Dock without switching");
            manager.LeaveBusy();
            manager.ClearFloatingRequests();
            var web = Add(@"C:\apps\msedge.exe",utility,300,true);
            web.SizePx=new Rect(0,0,1200,900);
            var webWindow=windows.Last();
            webWindow.Title="项目文档 - Microsoft Edge";
            check(!manager.WantsFloating(web),"ordinary browser stays a normal app");
            manager.OnStagePointerDown(editor.Hwnd);
            manager.TrackWorkActivation(web.Hwnd);
            check(manager.WantsFloating(web) && !manager.SmartFloat(web, true),
                "smart recognizes an editor opening an existing browser before title updates");
            manager.OnStagePointerDown(IntPtr.Zero);
            check(!manager.WantsFloating(web),"click outside work cancels browser inference");
            manager._workClick=(editor,manager._clock.ElapsedMilliseconds-2000,IntPtr.Zero);
            manager.TrackWorkActivation(web.Hwnd);
            check(!manager.WantsFloating(web),"stale editor click cannot change the next switch");
            manager._workClick=(editor,manager._clock.ElapsedMilliseconds-2000,web.Hwnd);
            check(manager.WantsFloating(web),"matched browser remains bound while its first frame is captured");
            manager._workClick=(editor,manager._clock.ElapsedMilliseconds-5000,web.Hwnd);
            check(!manager.WantsFloating(web),"first frame grace is bounded");
            webWindow.Title="示例.PNG (1920×1080) - Microsoft Edge";
            check(manager.WantsFloating(web),"browser image by title even without a click");
            webWindow.Title="示例.png.html - Microsoft Edge";
            check(!manager.WantsFloating(web),"web document containing image extension is not a preview");
            manager.OnStagePointerDown(editor.Hwnd);
            manager.OnForeground(web.Hwnd);
            manager.AcceptFloatingWindows([web]);
            check(web.Floating && LayoutUnchanged() && manager._workClick==null,
                "new browser from editor floats once without displacing work");
            var extra = Add(web.ExePath,utility,350,true);
            var separate = new Group { Id=3, ExePath="large.exe" };
            manager._groups.Add(separate);
            var background = Add(separate.ExePath,separate,360,true);
            background.SizePx=new Rect(0,0,1300,800);
            var others=new List<Win>{extra,background};
            manager.AcceptFloatingWindows(others);
            await manager.StackFreshOnParentAsync(others,web);
            check(extra.Floating && background.InStack && !background.Fresh && LayoutUnchanged(),
                "floating child and simultaneous background window do not become work columns");
            manager._wins.Remove(extra.Hwnd);
            manager._wins.Remove(background.Hwnd);
            utility.Wins.Remove(extra);
            manager._groups.Remove(separate);
            var area=new Rect(0,0,1750,960);
            check(CompactTool(new Rect(0,0,650,412),area,1) && !CompactTool(new Rect(0,0,500,920),area,1)
                && !CompactTool(new Rect(0,0,900,600),new Rect(0,0,3800,2100),1),
                "compact utility threshold excludes tall columns and desktop apps on 4K");
            var rule = manager.BuildCardMenu(web.StackQuadId,0,0)!.Items.Single(i=>i.Header=="此应用始终悬浮打开");
            rule.Invoke();
            AppSettings.Load();
            check(AppSettings.Current.StageMode==StageOpenMode.Smart &&
                AppSettings.Current.AlwaysFloat(@"C:\APPS\msedge.exe") && !AppSettings.Current.AlwaysFloat(@"D:\apps\msedge.exe"),
                "smart and rule persist by path, case-insensitive without matching another copy");
            manager.SetOpenMode(StageOpenMode.Classic);
            await manager.FinishFloatingRequestsAsync();
            check(web.Floating && manager.WantsFloating(web) && LayoutUnchanged(),"explicit app rule overrides classic");
            manager.BuildCardMenu(web.StackQuadId,0,0)!.Items.Single(i=>i.Header.StartsWith("取消此应用")).Invoke();
            AppSettings.Load();
            check(!manager.WantsFloating(web) && AppSettings.Current.StageFloatingApps.Count==0,"card removes rule permanently");
            AppSettings.Current.StageMode=StageOpenMode.Classic;
            AppSettings.Current.Apply();
            foreach(var done in new[]{screen,web})
            {
                manager._wins.Remove(done.Hwnd);
                utility.Wins.Remove(done);
            }
            manager.SetOpenMode(StageOpenMode.Free);
            manager.OnForeground(recorder.Hwnd);
            check(manager._pendingGroupId==0,"foreground before first snapshot does not switch");
            manager.AcceptFloatingWindows(fresh);
            check(recorder.Floating && !recorder.Fresh && fresh.Count==0 && LayoutUnchanged(),"new recorder leaves both columns untouched");
            check(manager.ComputeSlots().Tiles.ContainsKey(recorder) && manager.BuildCardMenu(recorder.StackQuadId,0,0)!.Items[0].Header=="置于前台",
                "floating card remains accessible");
            var image = Add("browser.exe",work,340,true);
            manager.AcceptFloatingWindows([image]);
            check(image.Floating && LayoutUnchanged() && manager.StageGroupCount()==1,"extra browser window does not become a column");
            manager.OnForeground(image.Hwnd);
            manager.OnForeground(editor.Hwnd);
            check(manager._pendingGroupId==0 && LayoutUnchanged(),"clicking between work and tools does not regroup");
            image.InStack=true;
            check(!image.Floating && LayoutUnchanged(),"minimized temporary window leaves layout unchanged");
            manager._wins.Remove(image.Hwnd);
            work.Wins.Remove(image);
            check(LayoutUnchanged(),"closing temporary window leaves layout unchanged");
            var small = new Rect(100,100,300,180);
            var stage = new Rect(80,50,1500,900);
            check(FloatingBounds(small,stage)==small && stage.Contains(FloatingBounds(new Rect(4000,100,1900,1050),stage)),
                "utility size preserved and recalled browser fits stage");
            manager.SetOpenMode(StageOpenMode.Classic);
            await manager.FinishFloatingRequestsAsync();
            check(recorder.InStack && !recorder.Floating && recorder.Parked && LayoutUnchanged(),"return to classic parks only tool");
            manager.EnterBusy();
            check(manager.TryHandleDockClick(recorder.ExePath,temporary:true) && manager._pendingFloat?.Window==recorder,
                "Alt click selects one parked window while busy");
            manager.LeaveBusy();
            manager.ClearFloatingRequests();
            await manager.TransitionAsync(new(),[recorder],skipCapture:true,floating:true);
            check(!recorder.Parked && recorder.Floating && LayoutUnchanged() && manager._mode==Mode.Idle,"recall from stack preserves work windows");
            check(manager.ComputeSlots().Tiles.ContainsKey(recorder),"recalled tool can be promoted using its card");
            await manager.TransitionAsync([editor,browser],[recorder],skipCapture:true);
            check(editor.InStack && browser.InStack && recorder.InLayout && !recorder.Floating &&
                manager.StageColumnCount()==1 && !manager.ComputeSlots().Tiles.ContainsKey(recorder),"explicit transition promotes tool");
            manager.RememberFloatingLaunch("preview.exe");
            var other = Add("other.exe",utility,240,true);
            manager.AcceptFloatingWindows([other]);
            check(!other.Floating,"Alt launch ignores unrelated apps");
            var preview = Add("preview.exe",utility,280,true);
            manager.AcceptFloatingWindows([preview]);
            check(preview.Floating && manager._floatingLaunch==null,"Alt launch consumed by matching app only");
            manager.SetOpenMode(StageOpenMode.Free);
            manager.AcceptFloatingWindows([other]);
            check(other.Floating && recorder.InLayout && manager.StageColumnCount()==1 &&
                manager.LiveStageWins().Single()==recorder, "free mode also preserves a single work window");
            manager.EnterBusy();
            check(manager.TryHandleDockClick(other.ExePath, other.Hwnd) &&
                manager._pendingFloat?.Window==other, "Dock preview picks the exact requested window");
            manager.LeaveBusy();
            manager.ClearFloatingRequests();
            check(manager._pendingFloat==null, "explicit card switch cancels a stale floating request");
            recorder.InStack=true;
            check(!manager.HasWorkLayout() && !manager.WantsFloating(other),"empty stage accepts first main window normally");
        }
        finally
        {
            manager.Disable(animated:false);
            foreach (var window in windows) window.Close();
        }
    }
}

public partial class SettingsWindow
{
    // 只加载真实 XAML，不创建生产窗口、抓取桌面或加载在线内容。
    private SettingsWindow(bool testStage)
    {
        _loading = true;
        InitializeComponent();
        PanelAppearance.Visibility=Visibility.Collapsed;
        PanelSystem.Visibility=Visibility.Visible;
        RefreshStageMode();
        AppSettings.Changed += RefreshStageMode;
        _loading = false;
    }

    internal static void TestStageSettings(Action<bool,string> check, Action<Visual,int,int,string> save)
    {
        var view = new SettingsWindow(testStage:true);
        var settings=AppSettings.Current;
        try
        {
            view.StageSmart.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            check(settings.StageMode==StageOpenMode.Smart && view.StageSmart.IsChecked==true &&
                view.StageModeHint.Text.Contains("录屏"),"settings mode click and live explanation");
            const string path = @"D:\Program Files\screen-recorder\屏幕录制.exe";
            settings.FloatingRuleItem(path).Invoke();
            check(view.StageRuleList.Items.Count==1,"settings rule list updates from context menu");
            var root=(FrameworkElement)view.Content;
            root.Measure(new Size(900,620));
            root.Arrange(new Rect(0,0,900,620));
            root.UpdateLayout();
            var panel=(StackPanel)view.StageRuleList.Parent;
            var card=(Border)panel.Parent;
            var width=(int)Math.Ceiling(card.ActualWidth);
            var height=(int)Math.Ceiling(card.ActualHeight);
            check(width>400 && height>100 && view.StageSmart.ActualWidth>30 && view.StageRuleList.ActualHeight>30,
                "stage settings and saved app row rendered");
            var drawing=new DrawingVisual();
            using(var dc=drawing.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(29,32,42)),null,new Rect(0,0,width+32,height+32));
                dc.DrawRectangle(new VisualBrush(card),null,new Rect(16,16,width,height));
            }
            save(drawing,width+32,height+32,"stage-settings");
            view.OnRemoveStageRule(new Button{Tag=path},new RoutedEventArgs());
            check(view.StageRuleList.Items.Count==0 && !settings.AlwaysFloat(path),"settings removes a saved rule");
            settings.StageMode=StageOpenMode.Free;
            settings.Apply();
            check(view.StageFree.IsChecked==true && view.StageSmart.IsChecked==false,"external mode change updates settings");
        }
        finally
        {
            view.Close();
            settings.StageMode=StageOpenMode.Classic;
            settings.Apply();
        }
    }
}
