using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Vortice.Direct3D11;

namespace MacDockPrototype;

// 独立入口，不启动 Dock、不更改 Explorer、工作区或真实桌面。
internal static class DesktopStackTest
{
    static readonly string Output = AppContext.BaseDirectory;
    static readonly string Root = Path.Combine(Output, "sample-" + Guid.NewGuid().ToString("N"));
    static string FileAt(string name) => Path.Combine(Root, name);
    static readonly string Log = Path.Combine(Output, "test.log");
    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        File.AppendAllText(Log,"OK  " + message + "\n");
    }

    [STAThread]
    public static int Main()
    {
        File.WriteAllText(Path.Combine(Output,"isolated.profile"),"");
        var profile = Directory.CreateDirectory(Path.Combine(Output,"Profile")).FullName;
        foreach (var name in new[]{"settings.json", "dock.json"})
            File.WriteAllText(Path.Combine(profile,name),"{}");
        File.WriteAllText(Log,"");
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_,e) =>
        {
            File.AppendAllText(Log,e.Exception.ToString());
            e.Handled = true;
            app.Shutdown(1);
        };
        app.Startup += async (_,_) =>
        {
            try { await Test(); app.Shutdown(0); }
            catch (Exception ex) { File.AppendAllText(Log,ex.ToString()); app.Shutdown(1); }
        };
        return app.Run();
    }

    internal static async Task Until(Func<bool> ready, string label)
    {
        for (int i = 0; i < 160 && !ready(); i++) await Task.Delay(50);
        Check(ready(),label);
    }

    static void Save(Visual root, int w, int h, string name)
    {
        var bmp = new RenderTargetBitmap(w,h,96,96,PixelFormats.Pbgra32);
        bmp.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var stream = File.Create(Path.Combine(Output,name + ".png"));
        encoder.Save(stream);
    }

    static async Task Test()
    {
        var personal = Directory.CreateDirectory(FileAt("Desktop")).FullName;
        var shared = Directory.CreateDirectory(FileAt("Public")).FullName;
        var storage = FileAt("history.json");
        string At(string name) => Path.Combine(personal,name);
        foreach (var name in new[]{"设计素材","旅行照片","MacDock","归档","项目文档"}) Directory.CreateDirectory(At(name));
        foreach (var name in new[]{"月度计划.docx","色彩参考.pdf","预算表.xlsx","阅读清单.txt","原型.zip","音乐.mp3",
            "合同.pdf","产品介绍.pptx","发布记录.md","周报.docx","界面方案.fig","产品截图.jpg","数据.csv","学习资料.zip","旅行视频.mp4"})
            File.WriteAllText(At(name),"example");
        File.WriteAllText(Path.Combine(shared,"公共文件.txt"),"test");
        File.WriteAllText(At("desktop.ini"),"test");
        File.WriteAllText(At("临时文件.crdownload"),"test");
        File.WriteAllText(At("未完成.part"),"test");
        File.WriteAllText(At("未完成"),"test");
        var dispatcher = Dispatcher.CurrentDispatcher;
        await StageManager.TestFloatingAsync(Check);
        await StageManager.TestSplitsAsync(Check);
        SettingsWindow.TestStageSettings(Check, Save);
        var dock = new DockWindow();
        Check(dock.TestStackLayout(),"Dock insertion, dynamic app order, drag bounds and removal");
        await dock.TestDesktopCards(Directory.CreateDirectory(FileAt("covers")).FullName,Check,Save);
        const DragDropEffects allowed = DragDropEffects.Move | DragDropEffects.Copy;
        Check(DesktopStackWindow.ChooseTransfer([@"C:\one\a"],@"C:\two",0,allowed)==DragDropEffects.Move &&
              DesktopStackWindow.ChooseTransfer([@"C:\one\a"],@"D:\two",0,allowed)==DragDropEffects.Copy &&
              DesktopStackWindow.ChooseTransfer([@"C:\one\a"],@"C:\two",DragDropKeyStates.ControlKey,allowed)==DragDropEffects.Copy,
              "drive and Ctrl drop rules");
        Check(DesktopStackWindow.ChooseTransfer([@"C:\one\a"],@"C:\one",0,allowed)==DragDropEffects.None &&
              DesktopStackWindow.ChooseTransfer([@"C:\one"],@"C:\one\child",0,allowed)==DragDropEffects.None,"no same-folder or recursive drop");
        using var source = new DesktopCatalog(dispatcher, [personal,shared], storage);
        var arrivals = new List<string>();
        source.Updated += snap => arrivals.AddRange(snap.Arrivals.Select(f => f.Name));
        await Until(() => source.Current?.Items.Length == 21,"personal + shared, exclude partial files");
        Check(arrivals.Count == 0,"no startup alerts");
        var old = FileAt("old");
        File.WriteAllText(old,"test");
        File.SetCreationTimeUtc(old,DateTime.UtcNow.AddYears(-3));
        File.SetLastWriteTimeUtc(old,DateTime.UtcNow.AddYears(-2));
        File.Move(old,At("项目合同.pdf"));
        await Until(() => source.Current?.Items[0].Name == "项目合同.pdf","old moved file ranks first");
        var added = source.Current!.Items[0].Added;
        File.Move(At("项目合同.pdf"),At("合作合同.pdf"));
        await Until(() => source.Current?.Items[0].Name == "合作合同.pdf","rename refresh");
        Check(source.Current!.Items[0].Added == added && arrivals.Count == 1,"rename preserves time without new alert");
        using (var file = File.OpenWrite(At("更新日志.txt")))
        {
            file.WriteByte(1);
            await Task.Delay(1400);
            Check(!arrivals.Contains("更新日志.txt"),"writer still open");
        }
        await Until(() => arrivals.Contains("更新日志.txt"),"completed write");
        File.Move(At("临时文件.crdownload"),At("安装文件.zip"));
        await Until(() => arrivals.Contains("安装文件.zip"),"browser download rename");
        Check(arrivals.Count == 3,"exact arrival count");
        File.Delete(At("更新日志.txt"));
        await Until(() => !source.Current!.Items.Any(f=>f.Name=="更新日志.txt"),"removed file disappears");
        using var restarted = new DesktopCatalog(dispatcher,[personal,shared],storage);
        await Until(() => restarted.Current?.Items.Any(x=>x.Name=="合作合同.pdf" && x.Added==added) == true,"arrival history survives restart");
        Check(!File.ReadAllText(storage).Contains("合同"),"history excludes plaintext names");
        var dest = Directory.CreateDirectory(FileAt("copy")).FullName;
        var temp = FileAt("transfer.txt");
        File.WriteAllText(temp,"transfer");
        Check(await ShellRecycle.Transfer([temp],dest,false,IntPtr.Zero) && File.Exists(temp) &&
            File.ReadAllText(Path.Combine(dest,"transfer.txt"))=="transfer","shell copy");
        var moved = Directory.CreateDirectory(FileAt("move")).FullName;
        Check(await ShellRecycle.Transfer([temp],moved,true,IntPtr.Zero) && !File.Exists(temp) &&
            File.Exists(Path.Combine(moved,"transfer.txt")),"shell move");
        foreach (var theme in new[] { "light", "dark" })
        {
            Environment.SetEnvironmentVariable("MACDOCK_PREVIEW_THEME",theme);
            var panel = new DesktopStackWindow(source);
            panel.Present(-5000,-5000,new Rect(-6000,-6000,1600,1200),1,true);
            panel.KeepOpen();
            await Task.Delay(900);
            panel.UpdateLayout();
            Save(panel,(int)panel.Width,(int)panel.Height,theme);
            var grid = (ListBox)panel.FindName("Files");
            var fifth = (ListBoxItem)grid.ItemContainerGenerator.ContainerFromIndex(4);
            Check(fifth.TranslatePoint(new Point(),grid).Y < 5,"five columns");
            var query = (TextBox)panel.FindName("Query");
            Check(grid.Items.Count == source.Current!.Items.Length,"grid populated");
            query.Text = "合同";
            Check(grid.Items.Count==2,"multiple matches");
            query.Text = "合作合同";
            panel.UpdateLayout();
            Check(grid.Items.Count==1 && ((DesktopFile)grid.Items[0]).Name=="合作合同.pdf","search");
            query.Text = "找不到";
            Check(grid.Items.Count==0,"empty search");
            query.Clear();
            panel.KeepOpen();
            grid.SelectAll();
            Check(grid.SelectedItems.Count==source.Current.Items.Length,"multi-select");
            panel.TestOpenFolder();
            await Until(() => grid.Items.Count==0 && panel.Empty.Text=="此文件夹为空","enter folder");
            panel.BackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(grid.Items.Count == source.Current.Items.Length,"back to desktop");
            panel.KeepOpen();
            Check(panel.TestManyItems(),"virtualized grid scroll and selection");
            panel.Dismiss();
            await Until(()=>!panel.IsVisible,"panel dismiss");
        }
        var renamePanel = new DesktopStackWindow(source);
        Check(renamePanel.TestRename(),"rename collision rejected and valid name saved");
        renamePanel.Close();
    }
}

internal partial class DesktopStackWindow
{
    internal void TestOpenFolder() => Open(shown.First(f => f.Folder));
    internal bool TestRename()
    {
        var file = catalog.Current!.Items.First(x=>x.Name=="合同.pdf");
        Rename(file);
        NewName.Text="合作合同.pdf";
        SaveName(this,new RoutedEventArgs());
        if (!File.Exists(file.Path) || NameError.Text.Length == 0) return false;
        NewName.Text="已确认.pdf";
        SaveName(this,new RoutedEventArgs());
        return !File.Exists(file.Path) && File.Exists(Path.Combine(Path.GetDirectoryName(file.Path)!,NewName.Text));
    }
    internal bool TestManyItems()
    {
        var items = Enumerable.Range(0,1500).Select(i=>shown[0] with { Path=FilePathForTest(i), Cloud=true }).ToArray();
        Files.ItemsSource = items;
        Files.UpdateLayout();
        var generator = Files.ItemContainerGenerator;
        if (generator.ContainerFromIndex(1499)!=null || generator.ContainerFromIndex(0)==null) return false;
        Files.SelectedIndex = 1499;
        Files.ScrollIntoView(items[1499]);
        Files.UpdateLayout();
        bool reached = generator.ContainerFromIndex(1499)!=null && generator.ContainerFromIndex(0)==null;
        Files.ScrollIntoView(items[0]);
        Files.UpdateLayout();
        return reached && generator.ContainerFromIndex(0)!=null && Files.SelectedIndex==1499;
    }
    static string FilePathForTest(int i) => Path.Combine(AppContext.BaseDirectory,i+".txt");
}

public partial class DockWindow
{
    internal async Task TestDesktopCards(string root, Action<bool,string> check, Action<Visual,int,int,string> save)
    {
        string At(string f) => System.IO.Path.Combine(root,f);
        void Photo(string file,string sample)
        {
            var path=System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"Web","Wallpaper",sample);
            if (File.Exists(path)) File.Copy(path,At(file));
            else
            {
                var encoder=new JpegBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(DesktopStackArt.Folder()));
                using var stream=File.Create(At(file));
                encoder.Save(stream);
            }
        }
        Photo("first.jpg",@"Theme2\img8.jpg");
        File.WriteAllText(At("second.txt"),"desktop");
        Photo("beach.jpg",@"Theme1\img1.jpg");
        using var catalog=new DesktopCatalog(Dispatcher,[root]);
        _desktopCatalog=catalog;
        await DesktopStackTest.Until(()=>catalog.Current?.Items.Length==3,"initial desktop before showing icon");
        catalog.Updated+=DesktopUpdated;
        SetDesktopStack(true);
        await DesktopStackTest.Until(()=>_desktopCards.Length==3,"load recent files when entry becomes visible");
        check(!_desktopUnread && _desktopFiles.SequenceEqual(catalog.Current!.Items),"initial order and no blue dot");
        var previous=_desktopCards;
        DesktopUpdated(catalog.Current!);
        check(previous==_desktopCards && !_desktopLoading,"unchanged snapshot skips thumbnail work");
        Photo("flower.jpg.crdownload",@"Theme2\img7.jpg");
        await Task.Delay(450);
        check(previous==_desktopCards,"partial download does not replace stack");
        File.Move(At("flower.jpg.crdownload"),At("flower.jpg"));
        await DesktopStackTest.Until(()=>_desktopFiles.FirstOrDefault()?.Name=="flower.jpg","download promoted to first thumbnail");
        check(_desktopUnread && _desktopCards.Length==3 && _desktopCards[1]==previous[0] &&
            _desktopCards[2]==previous[1],"blue dot and exact reuse of the previous two thumbnails");
        check(_desktopCards.All(c=>c.IsFrozen && c.PixelWidth==160 && c.PixelHeight==122),"three padded immutable textures");
        var preview=new DrawingVisual();
        using(var dc=preview.RenderOpen())
        {
            dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(29,57,101),Color.FromRgb(92,124,172),32),
                null,new Rect(0,0,800,240));
            for(int state=0;state<4;state++)
            {
                dc.PushTransform(new TranslateTransform(20+state*200,40));
                dc.PushTransform(new ScaleTransform(1.6,1.6));
                var box=new Rect(0,0,100,100);
                if(state==0) dc.DrawImage(DesktopStackArt.Folder(),box);
                else
                {
                    dc.DrawImage(DesktopStackArt.Rear,box);
                    var cards=state==1?previous:_desktopCards;
                    for(int i=2;i>=0;i--)
                    {
                        dc.PushTransform(new MatrixTransform(DesktopStackArt.Pose(i,state==3?1:0)));
                        dc.DrawImage(cards[i],new Rect(0,0,DesktopStackArt.TextureWidth,DesktopStackArt.TextureHeight));
                        dc.Pop();
                    }
                    dc.DrawImage(DesktopStackArt.Cover,box);
                    if(state==2) dc.DrawImage(DesktopStackArt.Dot,box);
                }
                dc.Pop();dc.Pop();
            }
        }
        save(preview,800,240,"desktop-cards");
        await DCompDockLayer.TestDesktopRendering(_desktopCards,check);
        _desktopUnread=false;
        File.Move(At("flower.jpg"),At("renamed.jpg"));
        await DesktopStackTest.Until(()=>_desktopFiles[0].Name=="renamed.jpg","rename refreshes the icon");
        check(!_desktopUnread,"no new dot on rename");
        File.Delete(At("renamed.jpg"));
        await DesktopStackTest.Until(()=>_desktopFiles[0]==catalog.Current!.Items[0] &&
            _desktopFiles[0].Name!="renamed.jpg","removing newest promotes the next item");
        var stamp=DateTime.UtcNow;
        DesktopFile fake=new(At("not-local.png"),false,stamp,stamp,0,stamp,true);
        DesktopUpdated(new([fake],[],false));
        DesktopUpdated(new([fake with {Path=At("placeholder"),Folder=true}],[],false));
        await DesktopStackTest.Until(()=>!_desktopLoading && _desktopCards.Length==1 && _desktopFiles[0].Folder,
            "rapid updates discard stale results and handle online-only folders");
        DesktopUpdated(new([],[],false));
        check(_desktopCards.Length==0 && !_desktopUnread,"empty desktop returns to plain folder");
        DesktopUpdated(catalog.Current!);
        SetDesktopStack(false);
        ApplyPendingRemoves();
        await DesktopStackTest.Until(()=>!_desktopLoading && _desktopCards.Length==0,"hidden entry rejects late thumbnail results");
        catalog.Updated-=DesktopUpdated;
        _desktopCatalog=null;
    }

    internal bool TestStackLayout()
    {
        _sliding = true;
        _entries.Add(new DockEntry { IsLaunchpad=true });
        _entries.Add(new DockEntry { IsTrash=true });
        LayoutVisuals();
        SetDesktopStack(true);
        SetDesktopStack(true);
        var app = new DockEntry { Dynamic=true, Order=1 };
        InsertDynamic(app);
        AddVisualsFor([app]);
        LayoutVisuals();
        _dragFromIndex = 1;
        if (_entries.Count!=4 || _entries[1]!=app || !_entries[2].IsDesktop || !_entries[3].IsTrash ||
            ComputeDropIndex(10000)!=1 || _desktopEntry!.Pinned || StackAnchor()==null) return false;
        SetDesktopStack(false);
        ApplyPendingRemoves();
        return _entries.Count==3 && _visuals.Count==3 && _entries[2].IsTrash;
    }
}

internal sealed partial class DCompDockLayer
{
    volatile TaskCompletionSource<BitmapSource>? _capture;

    partial void InspectTestFrame(ID3D11Texture2D buffer)
    {
        if (_capture is not { } request) return;
        // 请求可能落在上一帧的绘制中间，等渲染线程取到新尺寸再回读。
        lock (_sceneLock) { if (_sceneDirty) return; }
        _capture=null;
        try
        {
            var desc=buffer.Description;
            desc.Usage=ResourceUsage.Staging;
            desc.BindFlags=BindFlags.None;
            desc.CPUAccessFlags=CpuAccessFlags.Read;
            desc.MiscFlags=ResourceOptionFlags.None;
            using var staging=_device.CreateTexture2D(desc);
            _context.CopyResource(staging,buffer);
            var map=_context.Map(staging,0,MapMode.Read);
            try
            {
                int stride=(int)map.RowPitch;
                var pixels=new byte[stride*_winH];
                System.Runtime.InteropServices.Marshal.Copy(map.DataPointer,pixels,0,pixels.Length);
                var bitmap=BitmapSource.Create(_winW,_winH,96,96,PixelFormats.Pbgra32,null,pixels,stride);
                bitmap.Freeze();
                request.SetResult(bitmap);
            }
            finally { _context.Unmap(staging,0); }
        }
        catch (Exception ex) { request.SetException(ex); }
    }

    async Task<BitmapSource> CaptureIcon(int size)
    {
        var request=new TaskCompletionSource<BitmapSource>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sceneLock)
        {
            _scene=new DockScene {IconSizePx=size,SlotPx=size+10,InfluencePx=100,BarHeightPx=60,BarTopPx=70,
                Items=[new DockSceneItem { Key=1050, IconTexKey=1050, BaseCenterPx=120,IsDesktop=true }]};
            _sceneDirty=true;
            _capture=request;
        }
        Wake();
        var full=await request.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var icon=new CroppedBitmap(full,new Int32Rect(120-size/2,100-size/2,size,size));
        var png=new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(icon));
        using var output=File.Create(Path.Combine(AppContext.BaseDirectory,$"stack-{size}.png"));
        png.Save(output);
        return icon;
    }

    internal static async Task TestDesktopRendering(BitmapSource[] cards,Action<bool,string> check)
    {
        var host=new Window { Width=240,Height=150,Left=-10000,Top=-10000,ShowInTaskbar=false,
            WindowStyle=WindowStyle.None, ShowActivated=false, AllowsTransparency=true, Opacity=0 };
        host.Show();
        try
        {
            using var layer=new DCompDockLayer();
            check(layer.Initialize(new System.Windows.Interop.WindowInteropHelper(host).Handle,host.Dispatcher),
                "offscreen DirectComposition layer");
            layer.UpdateScene(new DockScene {IconSizePx=32,SlotPx=42,InfluencePx=100,BarHeightPx=60,BarTopPx=70,
                Items=[new DockSceneItem { Key=1050, IconTexKey=1050, BaseCenterPx=120,IsDesktop=true }]});
            layer.SetDesktopLayers(cards,true,false,true);
            await DesktopStackTest.Until(()=>layer._vertCount==36 && !layer.State.Moving,"GPU draws rear, 3 cards, cover and dot");
            check(layer._quadTex.Take(6).SequenceEqual(new[]{TexDesktopRear,TexDesktopCard+2,TexDesktopCard+1,
                TexDesktopCard,TexDesktopCover,TexDesktopDot}),"GPU stack order at 32 pixels");
            layer.SetDesktopLayers(cards,false,true,false);
            await DesktopStackTest.Until(()=>layer._vertCount==30 && layer.Rt(1050).DesktopFan>.99,"opening fans cards out and clears dot");
            layer.SetDesktopLayers(cards,false,false,false);
            await DesktopStackTest.Until(()=>layer.Rt(1050).DesktopFan<.001,"fan closes");
            await DesktopStackTest.Until(()=>!layer.State.Moving,"GPU settles before native-size readback");
            foreach (int size in new[]{32,56,88})
            {
                var icon=await layer.CaptureIcon(size);
                var pixels=new byte[size*size*4];
                icon.CopyPixels(pixels,size*4,0);
                check(pixels[(size/2*size+size/2)*4+3]>240 && pixels[3]==0,$"GPU readback at {size} px");
                // 旋转纸张上沿应当有连续的半透明过渡，白色硬裁切在这里几乎只有 0 和 255。
                int edgePixels=0;
                for (int y=0; y<size*.32; y++)
                    for (int x=(int)(size*.14); x<size*.86; x++)
                        if (pixels[(y*size+x)*4+3] is >0 and <255) edgePixels++;
                check(edgePixels>=size*.7,$"antialiased upper edges at {size} px");
            }
            layer.SetDesktopLayers([],false,false,false);
            check(!layer.TryTex(TexDesktopCard),"released thumbnail textures");
        }
        finally { host.Close(); }
    }
}
