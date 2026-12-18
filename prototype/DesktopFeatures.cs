using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace MacDockPrototype;

public partial class DockWindow
{
    internal IEnumerable<AppWindow> IslandWindows() => _entries.SelectMany(e => e.Windows);
    private readonly LinkedList<IntPtr> recentWindows = new();
    private SpotlightWindow? spotlight;
    private bool searchKey, previewKey, startedDesktop;
    private HwndSource? keySource;
    private const int FocusId=0x2711, LookId=0x2712, QuitId=0x2713;
    // 退出键：Javis 的全局退出是 Ctrl+Alt+Shift+Q，避开它；被占用时依次降级到备选键
    private static readonly (uint Mods, uint Vk, string Text)[] QuitCandidates =
    {
        (0x4007, (uint)'X', "Ctrl + Alt + Shift + X"),
        (0x4007, 0x7B, "Ctrl + Alt + Shift + F12"),
        (0x4007, 0x7A, "Ctrl + Alt + Shift + F11"),
    };
    private bool quitKey;
    private string quitKeyText = "";
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hwnd,int id,uint mods,uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hwnd,int id);
    internal string QuitKeyText => quitKey ? quitKeyText : "退出快捷键已占用";
    internal string ShortcutHint =>
        (!AppSettings.Current.DesktopKeys ? "全局搜索/预览已关闭" :
            $"{(searchKey ? "搜索 Ctrl + Shift + Space" : "搜索快捷键已占用")}   /   {(previewKey ? "预览 Ctrl + Alt + Space" : "预览快捷键已占用")}") +
        $"   /   退出 {QuitKeyText}";

    void RememberForeground(IntPtr h)
    {
        recentWindows.Remove(h);
        recentWindows.AddFirst(h);
        if (recentWindows.Count>64) recentWindows.RemoveLast();
    }
    AppWindow? PreferredWindow(List<AppWindow> windows)
    {
        if(windows.Count==0) return null;
        var front=Native.GetForegroundWindow();
        var current=windows.Find(w=>w.Hwnd==front);
        if(current!=null) return current;
        foreach(var h in recentWindows)
        {
            var match=windows.Find(w=>w.Hwnd==h);
            if(match!=null && Native.IsWindow(h)) return match;
        }
        return windows.FirstOrDefault(w=>!w.Minimized && Native.IsWindow(w.Hwnd)) ??
            windows.FirstOrDefault(w=>Native.IsWindow(w.Hwnd));
    }
    internal void StartDesktopFeatures()
    {
        if(startedDesktop) return;
        startedDesktop=true;
        StartDesktopStack();
        keySource=HwndSource.FromHwnd(_hwnd);
        keySource?.AddHook(DesktopMessages);
        AppSettings.Changed+=ApplyDesktopOptions;
        RememberForeground(Native.GetForegroundWindow());
        ApplyDesktopOptions();
        Closed+=(_,_)=>StopDesktopFeatures();
    }
    void ApplyDesktopOptions()
    {
        if(!startedDesktop)return;
        SyncDesktopStack();
        if(AppSettings.Current.DesktopKeys)
        {
            if(!searchKey) searchKey=RegisterHotKey(_hwnd,FocusId,0x4006,32);
            if(!previewKey) previewKey=RegisterHotKey(_hwnd,LookId,0x4003,32);
        }
        else RemoveKeys();
        RegisterQuitKey();
        try { if(AppSettings.Current.LiveIsland) ActivityIsland.Start();else ActivityIsland.Stop(); }
        catch(Exception ex){RunLog.AppendFly("island: "+ex.GetType().Name);}
        RunLog.AppendFly($"desktop: search={searchKey} preview={previewKey} quit={quitKey} quitKey={(quitKey?quitKeyText:"none")} island={AppSettings.Current.LiveIsland}");
    }
    /// <summary>退出热键始终注册（不受「快捷键」开关影响）：界面卡住/全屏时还能用它退出并恢复任务栏。</summary>
    void RegisterQuitKey()
    {
        if(quitKey)return;
        foreach(var c in QuitCandidates)
        {
            if(RegisterHotKey(_hwnd,QuitId,c.Mods,c.Vk))
            {
                quitKey=true;quitKeyText=c.Text;
                RunLog.AppendFly("hotkey: quit registered "+c.Text);
                return;
            }
        }
        quitKeyText="";
        RunLog.AppendFly("hotkey: quit 所有候选键都被占用，退出快捷键不可用");
    }
    void RemoveKeys()
    {
        if(searchKey) UnregisterHotKey(_hwnd,FocusId);
        if(previewKey) UnregisterHotKey(_hwnd,LookId);
        searchKey=previewKey=false;
    }
    internal void StopDesktopFeatures()
    {
        if(!startedDesktop)return;
        startedDesktop=false;
        StopDesktopStack();
        AppSettings.Changed-=ApplyDesktopOptions;
        RemoveKeys();
        if(quitKey) UnregisterHotKey(_hwnd,QuitId);
        quitKey=false;
        if(keySource is {IsDisposed:false})keySource.RemoveHook(DesktopMessages);
        ActivityIsland.Stop();spotlight?.Close();QuickLook.Close();WorkScenes.Close();
    }
    IntPtr DesktopMessages(IntPtr hwnd,int msg,IntPtr wp,IntPtr lp,ref bool handled)
    {
        if(msg!=0x312 || !startedDesktop)return IntPtr.Zero;
        if(wp==FocusId && searchKey){handled=true;Dispatcher.InvokeAsync(ShowSpotlight);}
        if(wp==LookId && previewKey){handled=true;Dispatcher.InvokeAsync(QuickLook.FromExplorer);}
        if(wp==QuitId && quitKey)
        {
            handled=true;
            RunLog.AppendFly("hotkey: quit "+quitKeyText+" -> RequestExit");
            Dispatcher.InvokeAsync(RequestExit);
        }
        return IntPtr.Zero;
    }
    void OnSpotlight(object sender,RoutedEventArgs e)=>ShowSpotlight();
    void OnScenes(object sender,RoutedEventArgs e)=>WorkScenes.ShowManager();
    internal void ShowSpotlight()
    {
        if(_exiting)return;
        if(spotlight!=null){if(spotlight.IsActive)spotlight.Close();else spotlight.Activate();return;}
        var items=new List<FocusItem>();
        void ActionItem(string name,string hint,string icon,Action open)=>items.Add(new(name,hint,"操作",icon,open));
        ActionItem("工作场景","保存窗口布局，随时恢复","\uE8A9",WorkScenes.ShowManager);
        ActionItem("启动台","浏览所有应用","\uE80A",ToggleLaunchpad);
        ActionItem("设置中心",ShortcutHint,"\uE713",()=>SettingsWindow.ShowCenter());
        foreach(string name in WorkScenes.Names())
            items.Add(new(name,"恢复窗口布局","场景","\uE8A9",()=>RestoreScene(name)));
        foreach(var e in _entries.ToArray())
        {
            if(e.IsLaunchpad || e.IsTrash)continue;
            if(e.Pinned)items.Add(new(e.Name,"程序坞","应用","\uECAA",()=>ActivateEntry(e),Icon:e.Icon));
            foreach(var w in e.Windows.ToArray())
                if(!string.IsNullOrWhiteSpace(w.Title))
                    items.Add(new(w.Title,e.Name,"窗口","\uE737",()=>{if(Native.IsWindow(w.Hwnd))RunningApps.Activate(w.Hwnd);}));
        }
        foreach(var (title,uri) in new[]{("蓝牙","bluetooth"),("声音","sound"),("显示器","display"),("无线网络","network-wifi")})
            ActionItem(title,"Windows 设置","\uE713",()=>SpotlightWindow.Open("ms-settings:"+uri));
        var panel=spotlight=new SpotlightWindow(items);
        panel.Closed+=(_,_)=>spotlight=null;
        panel.Show();panel.Activate();
        _=LoadIndex(panel);
    }
    async Task LoadIndex(SpotlightWindow panel)
    {
        try
        {
            var apps=_launchpadApps?.ToArray() ?? await Task.Run(()=>CollectLaunchpadApps().ToArray());
            if(panel!=spotlight)return;
            panel.AddApps(apps.Select(a=>new FocusItem(a.Name,"启动台","应用","\uECAA",
                ()=>{if(!LaunchFromLaunchpad(a.Name,a.Exe,a.Path))ShowDesktopError("无法打开 "+a.Name);})));
        }
        catch(Exception ex){RunLog.AppendFly("focus: "+ex.GetType().Name);}
    }
    internal static void ShowDesktopError(string message)=>NotificationBanner.Show(new BannerSpec{App="MacDock",Title="操作未完成",Body=message,Warn=true});
    static async void RestoreScene(string name)
    {
        try {
            var result=await WorkScenes.RestoreAsync(name);
            if(AppSettings.Current.LiveIsland)ActivityIsland.Pulse(name,result);
            else NotificationBanner.Show(new BannerSpec{App="工作场景",Title=name,Body=result});
        } catch(Exception e){ShowDesktopError(e.Message);}
    }
}
