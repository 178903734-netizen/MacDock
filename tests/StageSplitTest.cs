using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Size = System.Windows.Size;

namespace MacDockPrototype;

internal sealed partial class StageManager
{
    internal static async Task TestSplitsAsync(Action<bool, string> check)
    {
        var area = new Rect(-1420, 40, 1400, 850);
        var p = new SplitOptions();
        StageSplitLayout Layout(int n) => new(area, 1.5, p, new Size[n]);
        var pair = Layout(2);
        check(pair.Cells[0].Width == pair.Cells[1].Width && pair.Cells.All(c => c.Height == area.Height) &&
            pair.Cells[0].Right == pair.Bars[0].Bounds.Left && pair.Cells[1].Left == pair.Bars[0].Bounds.Right,
            "split equal two windows share physical pixel edges");
        check(StageSplitLayout.Snap(.34,1200,1) == 1d / 3 && StageSplitLayout.Snap(.499,1200,1) == .5 &&
            StageSplitLayout.Snap(.67,1200,1) == 2d / 3 && StageSplitLayout.Snap(.6,1200,1) == .6,
            "split snaps only close to thirds and half");
        p.X = .95;
        var bounded = new StageSplitLayout(area, 1, p, [new Size(),new Size(450,250)]);
        check(bounded.Cells[1].Width >= 450, "split respects app minimum");
        p.Reset(3);
        var three = Layout(3);
        check(three.Cells[0].Height == area.Height && three.Cells[0].Width > three.Cells[1].Width &&
            three.Cells[1].Bottom < three.Cells[2].Top, "split three main and two stacked");
        p.Mirror = true; p.X = 1-p.X;
        check(Layout(3).Cells[0].Right == area.Right && Layout(3).Cells[0].Width == three.Cells[0].Width,
            "split mirrored primary retains width");
        p.Reset(4); p.X=.62; p.Y=.41;
        var grid = Layout(4);
        check(grid.Cells[0].Width == grid.Cells[2].Width && grid.Cells[1].Height == grid.Cells[0].Height &&
            grid.Bars.Last().Axis == SplitAxis.Both && grid.Cells.Last().BottomRight == area.BottomRight,
            "split grid center moves both axes");
        foreach (var n in new[]{2,3,4,5,9})
        foreach (var alt in new[]{false,true})
        foreach (var ratio in new[]{.01,.5,.95})
        {
            p.Reset(n,alt); p.X = p.Y = ratio;
            var layout = Layout(n);
            if (layout.Cells.Count != n || layout.Cells.Any(c => !area.Contains(c) || c.Width < 100 || c.Height < 100))
                throw new Exception("split bounds " + n + " / " + alt);
        }
        check(true, "split extreme ratios and alternate layouts stay in bounds");

        using var manager = new StageManager(Dispatcher.CurrentDispatcher,1)
        {
            _layout = StageLayout.Compute(1), _layer = new StageLayer(), _enabled = true, _mode = Mode.Idle
        };
        var group = new Group { Id = 99, SetId = "split-tests", CardQuadId=211 };
        manager._groups.Add(group);
        var views = new List<Window>();
        Win Add(string exe,int x)
        {
            var view = new Window { Width=384, Height=280, Left=x, Top=120, WindowStyle=WindowStyle.None,
                ShowInTaskbar=false, ShowActivated=false, AllowsTransparency=true, Opacity=0,
                IsHitTestVisible=false, ResizeMode=ResizeMode.CanResize };
            views.Add(view);
            view.Show();
            var h = new WindowInteropHelper(view).Handle;
            var rect = RunningApps.VisibleRectPx(h)!.Value;
            var w = new Win { Hwnd=h, ExePath=exe, GroupId=99, RectPx=rect, OrigPx=rect, SizePx=rect,
                InStack=false, TexKey=2000+views.Count, StackQuadId=100+views.Count*2, AboveQuadId=101+views.Count*2 };
            group.Wins.Add(w);
            manager._wins.Add(h,w);
            return w;
        }
        var set = new AppSets.Set { Id=group.SetId, Members=["first.exe","second.exe","third.exe","fourth.exe"] };
        AppSets.Current.Sets.Add(set);
        try
        {
            var a = Add("first.exe",230);
            var b = Add("second.exe",600);
            var orig = KeepInside(a.OrigPx, manager._layout.Stage);
            check(Flexible(a) && Flexible(b), "split resizable test windows");
            await manager.TransitionAsync(new(), [a,b], skipCapture:true,columnStarts:[0,1]);
            check(a.Tiled && b.Tiled && a.RectPx.Height == Math.Round(manager._layout.Stage.Height) &&
                a.RectPx.Right < b.RectPx.Left && a.SoloPx == a.OrigPx, "split real window placement preserves solo size");
            var session = manager._split!;
            session.Options.X = .61;
            manager.ApplySplit(session);
            await Task.Delay(70);
            check(a.RectPx.Width > b.RectPx.Width && Math.Abs(RunningApps.VisibleRectPx(a.Hwnd)!.Value.Width-a.RectPx.Width)<4,
                "split live resize changes native window");
            await manager.SwapTilesAsync(session,0,1);
            check(b.RectPx.Left < a.RectPx.Left && set.Layouts[2].Order[0] == b.ExePath, "split swap order saved");
            var previous = a.RectPx;
            var back = manager._split!;
            back.Focus = a;
            await manager.TransitionAsync([b],[a],skipCapture:true,focusBack:back);
            check(a.RectPx==manager._layout.Stage && b.InStack && a.SoloPx==a.OrigPx, "split temporary focus has independent size");
            await manager.ReflowSplitAsync(back);
            check(a.RectPx==previous && !b.InStack && !b.Parked, "split return restores order and ratios");
            await manager.TransitionAsync([b],[a],skipCapture:true);
            check(!a.Tiled && a.RectPx == orig && manager._split==null, "split solo restores original position and dimensions");
            var resized = new Rect(orig.Left+12,orig.Top+12,orig.Width-36,orig.Height-32);
            manager.RestoreWindowTo(a,resized);
            await Task.Delay(60);
            // 模拟列里的窗口仍然是上次单开时的尺寸，记录每一次系统位置变化。
            // 仅检查最后一个矩形会漏掉「先放大、再缩回来」。
            var expectedB = b.RectPx;
            var offscreen = (int)manager._layout.Virtual.Right + 60;
            Native.SetWindowPos(b.Hwnd,IntPtr.Zero,offscreen,120,640,360,0x14);
            var positions = new List<Rect>();
            var source = HwndSource.FromHwnd(b.Hwnd)!;
            IntPtr Observe(IntPtr hwnd, int msg, IntPtr wp, IntPtr lp, ref bool handled)
            {
                if (msg == 0x47 && RunningApps.WindowRectPx(hwnd) is { } r) positions.Add(r);
                return IntPtr.Zero;
            }
            source.AddHook(Observe);
            try { await manager.TransitionAsync(new(),[a,b],skipCapture:true,columnStarts:[0,1]); }
            finally { source.RemoveHook(Observe); }
            var final = RunningApps.WindowRectPx(b.Hwnd)!.Value;
            check(positions.Any(r => r.Left >= offscreen && r.Size == final.Size),
                "split parked member resized before reveal");
            var visible = positions.Where(r => r.IntersectsWith(manager._layout.Virtual)).ToList();
            check(visible.Count > 0 && visible.All(r => r == final) && b.RectPx == expectedB,
                "split first visible bounds already match final tile");
            check(a.RectPx==previous && Math.Abs(a.SoloPx.Width-resized.Width)<4, "split recalls group and updates last solo geometry");
            Native.ShowWindow(b.Hwnd,7); // SW_SHOWMINNOACTIVE
            b.InStack = true;
            check(Native.IsIconic(b.Hwnd),"split member minimized for restore test");
            await manager.TransitionAsync(new(),[a,b],skipCapture:true,columnStarts:[0,1]);
            check(!Native.IsIconic(b.Hwnd) && !Native.IsZoomed(b.Hwnd) &&
                RunningApps.WindowRectPx(b.Hwnd)==final, "split minimized member restored directly to tile");
            var c = Add("third.exe",450);
            var d = Add("fourth.exe",560);
            await manager.TransitionAsync(new(),[a,b,c,d],skipCapture:true,columnStarts:[0,1,2,3]);
            check(c.RectPx.Top>a.RectPx.Bottom && d.RectPx.Left>c.RectPx.Right, "split real four window grid");
            await manager.CollapseMemberAsync(d.ExePath);
            check(manager._split?.Columns.Count==3 && a.RectPx.Height==Math.Round(manager._layout.Stage.Height),
                "split removal redistributes three remaining windows");
            await manager.CollapseMemberAsync(c.ExePath);
            check(a.RectPx==previous, "split two-window ratio survives three and four");
            // 12-23：Win 对象被丢弃重建（关主窗口进托盘被撤跟踪等）后，SoloPx 不能被当时的
            // tile 矩形顶替。此刻 a 正处在并排 tile 上；摘掉 a、同一 hwnd/exe 重新发现，
            // 再单独打开，应当回到之前单独摆过的几何（resized 落盘存档），而不是 tile。
            var tileNow = a.RectPx;
            manager._wins.Remove(a.Hwnd);
            group.Wins.Remove(a);
            var reborn = manager.TryAdoptDiscoveredWin(
                new AppWindow(a.Hwnd, a.ExePath, "", false), Guid.Empty, filterForeignDesktop: false);
            check(reborn != null && Math.Abs(reborn.SoloPx.Width - resized.Width) < 4 &&
                  Math.Abs(reborn.SizePx.Width - tileNow.Width) < 4,
                "recreated window seeds solo geometry from archive, not current tile");
            reborn!.TexKey = a.TexKey;
            var savedSolo = reborn.SoloPx;
            await manager.TransitionAsync([b], [reborn], skipCapture:true);
            check(!reborn.Tiled && reborn.RectPx == savedSolo, "recreated window solos back to saved geometry");
            var json = System.Text.Json.JsonSerializer.Serialize(set);
            var saved = System.Text.Json.JsonSerializer.Deserialize<AppSets.Set>(json)!;
            check(saved.Layouts[2].X==.61 && saved.Layouts[2].Order[0]==b.ExePath,
                "split saved set round trip");
            manager.EnterBusy();
            check(manager.TryHandleDockClick(a.ExePath,a.Hwnd) && manager._pendingMemberHwnd==a.Hwnd,
                "split Dock click targets only the requested member");
            manager._pendingGroupId=0;
            manager._pendingMemberHwnd=IntPtr.Zero;
            manager.LeaveBusy();
            var temp = manager.MakeBar(manager._split!,SplitAxis.X);
            try
            {
                var foreground = Native.GetForegroundWindow();
                temp.Place(new Rect(-10000,-10000,18,460));
                await Task.Delay(80);
                var hwnd = new WindowInteropHelper(temp).Handle;
                check((Native.GetWindowLongPtr(hwnd,Native.GWL_EXSTYLE).ToInt64() & Native.WS_EX_NOACTIVATE)!=0 &&
                    Native.GetForegroundWindow()==foreground, "split tool does not take focus");
                var bounds = RunningApps.WindowRectPx(hwnd)!.Value;
                check(bounds.Width==18 && bounds.Height==460, "split bar uses exact physical pixels");
                temp.Place(new Rect(-9900,-10000,18,460));
                await Task.Delay(60);
                check(RunningApps.WindowRectPx(hwnd)!.Value.Left==-9900,"split bar follows drag without DPI drift");
            }
            finally { temp.Close(); }
        }
        finally
        {
            AppSets.Current.Sets.Remove(set);
            AppSets.Current.Save();
            manager.Disable(false);
            foreach (var v in views) v.Close();
        }
    }
}
