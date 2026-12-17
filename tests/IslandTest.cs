using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MacDockPrototype;

internal static class IslandTest
{
    static readonly string Root = AppContext.BaseDirectory;
    static readonly string Log = Path.Combine(Root, "test.log");
    static void Check(bool value, string name)
    {
        if (!value) throw new Exception(name);
        File.AppendAllText(Log, "OK  " + name + "\n");
    }

    [STAThread]
    static int Main(string[] args)
    {
        if (!args.Contains("--test")) return Preview();
        File.WriteAllText(Log, "");
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, e) =>
        {
            File.AppendAllText(Log, e.Exception.ToString());
            e.Handled = true;
            app.Shutdown(1);
        };
        app.Startup += async (_, _) =>
        {
            try
            {
                Render();
                LivePreview();
                Motion(args.Contains("--frames"));
                await TestBridge();
                if (args.Contains("--peer")) await TestPeer(args[^2], args[^1]);
                await TestMusic();
                await TestHost();
                app.Shutdown(0);
            }
            catch (Exception ex) { File.AppendAllText(Log, ex.ToString()); app.Shutdown(1); }
        };
        return app.Run();
    }

    static void LivePreview()
    {
        var canvas = new Canvas { Width = 808, Height = 538, Background = new LinearGradientBrush(
            Color.FromRgb(155, 167, 203), Color.FromRgb(84, 85, 121), 58) };
        void Add(IslandMessage msg, int x, int y)
        {
            var view = new IslandView(null);
            view.Update(new IslandFrame(IslandPage.Agent, true, null, IslandTrack.Keys, false, false,
                null, msg, false, false, 25), false);
            Canvas.SetLeft(view, x);
            Canvas.SetTop(view, y);
            canvas.Children.Add(view);
        }
        Add(new("computer", "编辑器  ·  正在检查项目布局", "1", Name: "桌面交互优化", Tag: "17820", Stop: true, Reply: true, Live: true), 0, 12);
        Add(new("approval", "Bash · 允许在当前项目里运行单元测试吗？\ndotnet test", "2", Name: "助理", Count: 2, Stop: true, Live: true), 404, 12);
        Add(new("handoff", "键鼠已让给你。可先发送补充指令，确认交还后才会继续操作。90 秒后停止。", "3", Name: "桌面交互优化", Tag: "17820", Stop: true, Reply: true, Live: true), 0, 273);
        Add(new("resume", "恢复此会话的电脑接管？允许后可操作所有应用，截图和控件文字可能发给模型。接管空闲 10 分钟后退出。Ctrl+Shift+F12 可随时停止。", "4", Name: "桌面交互优化", Tag: "17820", Live: true), 404, 273);
        canvas.Measure(new Size(808, 538));
        canvas.Arrange(new Rect(0, 0, 808, 538));
        canvas.UpdateLayout();
        var bmp = new RenderTargetBitmap(1616, 1076, 192, 192, PixelFormats.Pbgra32);
        bmp.Render(canvas);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var image = File.Create(Path.Combine(Root, "MiniCode.png"));
        encoder.Save(image);
    }

    static async Task TestPeer(string script, string module)
    {
        string pipe = "island-node-" + Guid.NewGuid().ToString("N");
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var file = Path.Combine(Root, pipe + ".key");
        File.WriteAllBytes(file, key);
        var frames = new List<IslandMessage>();
        using var bridge = new MiniCodeBridge(m =>
        {
            if (m != null) frames.Add(m);
        }, pipe, key);
        var start = new System.Diagnostics.ProcessStartInfo("node.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
            ArgumentList = { script, module, pipe, file }
        };
        using var peer = System.Diagnostics.Process.Start(start)!;
        try
        {
            async Task<IslandMessage> Wait(string type, string text)
            {
                for (int i = 0; i < 200 && !peer.HasExited; i++)
                {
                    var card = frames.LastOrDefault(f => f.Type == type && f.Text.Contains(text));
                    if (card != null) return card;
                    await Task.Delay(25);
                }
                throw new Exception(type + (peer.HasExited ? peer.StandardError.ReadToEnd() : " timeout"));
            }
            var approve = await Wait("approval", "dotnet test");
            Check(approve.Name == "助理", "live assistant request");
            bridge.Respond(approve, "allow");
            var live = await Wait("computer", "填写内容");
            Check(!live.Text.Contains("PRIVATE") && live.Reply && live.Stop, "live private input filtered");
            bridge.Respond(approve, "allow");
            bridge.Act(live, "reply", "先检查布局");
            bridge.Act(live, "reply", "再看动画");
            var updated = await Wait("computer", "查看窗口");
            Check(updated.Id == live.Id, "stable action card across activity");
            var held = await Wait("handoff", "键鼠");
            Check(held.Stop && held.Reply, "handoff offers steer and hard stop");
            bridge.Act(updated, "giveBack");
            bridge.Act(held, "reply", "只预览");
            bridge.Act(held, "giveBack");
            await Wait("returning", "松开");
            var resumed = frames.Last(f => f.Type == "computer" && f.Id != live.Id);
            bridge.Act(resumed, "stop");
            bridge.Respond(await Wait("resume", "恢复"), "deny");
            await peer.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Check(peer.ExitCode == 0, "Node to WPF approval / steer / stop / decline resume " + peer.StandardError.ReadToEnd());
        }
        finally { File.Delete(file); }
    }

    static async Task TestHost()
    {
        AppSettings.Current.IslandMusic = false;
        using var host = new ActivityIsland.Host();
        var window = Application.Current.Windows.OfType<Window>().Single();
        window.Top = -400;
        host.Configure();
        if (!window.IsVisible) return; // Respect a fullscreen app.
        host.Expand();
        await Task.Delay(620);
        var view = (IslandView)window.Content;
        Check(view.InputHitTest(new Point(202, 50)) != null, "WPF host expansion");
        host.Navigate(IslandPage.Focus);
        host.FocusToggle();
        await Task.Delay(500);
        Check(view.InputHitTest(new Point(270, 55)) is FrameworkElement, "WPF focus controls");
        host.FocusToggle();
        host.FocusReset();
    }

    static int Preview()
    {
        Native.EnsureDpiAware();
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += (_, _) =>
        {
            ActivityIsland.Start();
            var window = app.Windows.OfType<Window>().Single();
            window.PreviewMouseRightButtonUp += (_, e) =>
            {
                e.Handled = true;
                ActivityIsland.Stop();
                app.Shutdown();
            };
            ActivityIsland.Pulse("灵动岛预览", "悬停展开 · 右键退出");
        };
        return app.Run();
    }

    static void Motion(bool saveFrames)
    {
        var canvas = new Canvas { Width = 472, Height = 240, Background = new LinearGradientBrush(
            Color.FromRgb(176, 192, 220), Color.FromRgb(88, 99, 145), 62) };
        var island = new IslandView(null);
        Canvas.SetLeft(island, 34);
        canvas.Children.Add(island);
        var basic = new IslandFrame(IslandPage.Clock, false, null, IslandTrack.Keys, false, false, null, null, false, false, 25);
        var folder = Directory.CreateDirectory(Path.Combine(Root, "motion")).FullName;
        int i = 0;
        void Take(IslandFrame f, int frames)
        {
            island.Update(f, i != 0);
            island.Tick(new DateTime(2026, 12, 17, 17, 26, 0), 853, 281, (89, 237));
            for (int k = 0; k < frames; k++, i++)
            {
                island.Advance(1d / 40);
                canvas.Measure(new Size(472, 240));
                canvas.Arrange(new Rect(0, 0, 472, 240));
                canvas.UpdateLayout();
                if (!saveFrames) continue;
                var bmp = new RenderTargetBitmap(944, 480, 192, 192, PixelFormats.Pbgra32);
                bmp.Render(canvas);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bmp));
                using var stream = File.Create(Path.Combine(folder, $"{i:000}.png"));
                encoder.Save(stream);
            }
        }
        Take(basic, 20);
        var open = basic with { Expanded = true };
        Take(open, 61);
        // Off-screen visuals have no PresentationSource, so use the visual hit test.
        Check(VisualTreeHelper.HitTest(island, new Point(202, 135))?.VisualHit is not null, "expanded controls hit target");
        Take(open with { Page = IslandPage.Music, Track = new("网易云音乐", "星河入梦", "晚风电台", true, Seek:true), CanSwitch = true }, 53);
        Take(basic, 34);
        Check(VisualTreeHelper.HitTest(island, new Point(202, 135)) == null, "collapsed shell releases input");
        Take(basic with { Brief = new("MiniCode", "等待授权"), Agent = new("approval", "运行测试？", "req") }, 38);
        Take(open with { Page = IslandPage.Agent, Agent = new("approval", "允许我运行项目测试并生成本地报告吗？", "req") }, 67);
        Take(basic, 32);
        island.StopMotion();
    }

    static void Render()
    {
        var background = new LinearGradientBrush(Color.FromRgb(148, 163, 189), Color.FromRgb(73, 83, 111), 80);
        var grid = new Canvas { Width = 808, Height = 622, Background = background };
        var track = new IslandTrack("网易云音乐", "星河入梦", "晚风电台", true, Seek: true);
        var basic = new IslandFrame(IslandPage.Clock, true, null, IslandTrack.Keys, false, false, null, null, false, false, 25);
        void Add(IslandFrame f, int x, int y)
        {
            var view = new IslandView(null);
            view.Update(f, false);
            view.Tick(new DateTime(2026, 12, 17, 17, 26, 0), 853, 281, (89, 237));
            Canvas.SetLeft(view, x);
            Canvas.SetTop(view, y);
            grid.Children.Add(view);
        }
        Add(basic with { Expanded = false }, 0, 0);
        Add(basic with { Expanded = false, Brief = new("MiniCode", "正在检查项目测试结果") }, 404, 0);
        Add(basic, 0, 54);
        Add(basic with { Page = IslandPage.Music, Track = track, CanSwitch = true }, 404, 54);
        Add(basic with { Page = IslandPage.Focus, Focusing = true }, 0, 224);
        Add(basic with { Page = IslandPage.Record, Recording = "recording", Track = track }, 404, 224);
        Add(basic with { Page = IslandPage.Agent, Agent = new("approval", "允许我在当前项目运行测试，并把结果写入本地报告吗？", "r1"), Recording = "recording", Track = track }, 0, 394);
        Add(basic with { Page = IslandPage.Agent, Agent = new("question", "测试通过了。接下来要打开预览，还是继续检查代码？", "r2", ["打开预览", "继续检查", "先停一下"]) }, 404, 394);
        grid.Measure(new Size(808, 622));
        grid.Arrange(new Rect(0, 0, 808, 622));
        grid.UpdateLayout();
        var bmp = new RenderTargetBitmap(1616, 1244, 192, 192, PixelFormats.Pbgra32);
        bmp.Render(grid);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var stream = File.Create(Path.Combine(Root, "Island.png"));
        encoder.Save(stream);
        Check(IslandView.Time(double.NaN) == "00:00" && IslandView.Time(3785.1) == "1:03:05", "timer formatting");
    }

    static async Task TestBridge()
    {
        var name = "island-test-" + Guid.NewGuid().ToString("N");
        IslandMessage? received = null;
        using var bridge = new MiniCodeBridge(m => received = m, name, new byte[32]);
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(4000);
        using var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, true);
        async Task Send(string json, string? kind)
        {
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(json + "\n"));
            for (int i = 0; i < 100 && received?.Type != kind; i++) await Task.Delay(20);
            Check(received?.Type == kind, "message " + (kind ?? "clear"));
        }
        async Task<JsonElement> Read() => JsonSerializer.Deserialize<JsonElement>((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3)))!);
        await Send("bad\n{\"type\":\"progress\",\"text\":\"checking\"}", "progress");
        await Send("""{"type":"approval","id":"A","text":"run tests?"}""", "approval");
        var old = received;
        await Send("""{"type":"clear"}""", null);
        await Send("""{"type":"approval","id":"B","text":"review?"}""", "approval");
        bridge.Respond(old, "allow");
        bridge.Respond(received, "deny");
        var reply = await Read();
        Check(reply.GetProperty("id").GetString() == "B" && !reply.GetProperty("allow").GetBoolean(), "deny and stale button guard");
        await Send("""{"type":"question","id":"C","text":"choose","choices":["yes","no"]}""", "question");
        bridge.Respond(received, "yes");
        Check((await Read()).GetProperty("text").GetString() == "yes", "quick reply");
        await Send("""{"type":"approval","id":"D","text":"preview?"}""", "approval");
        bridge.Respond(received, "allow");
        Check((await Read()).GetProperty("allow").GetBoolean(), "allow once");
        await Send("""{"type":"approval","id":"E","text":"preview?"}""", "approval");
        pipe.Dispose();
        for (int i = 0; i < 100 && received != null; i++) await Task.Delay(20);
        Check(received == null, "disconnect clears request");
    }

    static async Task TestMusic()
    {
        Check(IslandMusic.FromWindow("cloudmusic.exe", "Song - Artist - 网易云音乐", true) is { Title: "Song", Artist: "Artist", Playing: true }, "NetEase title");
        Check(IslandMusic.FromWindow("Kugou.exe", "Artist - Song - 酷狗音乐", false) is { Title: "Song", Artist: "Artist", Playing: false }, "KuGou title");
        Check(IslandMusic.FromWindow("unknown.exe", "Song - Artist", true) == null, "no arbitrary window titles");
        Check(IslandMusic.Name("AppleInc.AppleMusic_nzyj5cx40ttqa!App") == "Apple Music", "packaged Apple Music");
        Check(IslandMusic.Name("SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify") == "Spotify", "packaged Spotify");
        await Task.Run(SystemState.ActiveAudioApps);
        using var music = new IslandMusic(() => { }, e => throw new Exception(e));
        await Task.Delay(800);
        File.AppendAllText(Log, "System sessions: " + music.Count + "\n");
        if (music.Count != 0) return;
        using var player = new Windows.Media.Playback.MediaPlayer { IsMuted = true };
        player.CommandManager.IsEnabled = false;
        var smtc = player.SystemMediaTransportControls;
        smtc.IsPlayEnabled = smtc.IsPauseEnabled = smtc.IsNextEnabled = true;
        smtc.IsEnabled = true;
        var updater = smtc.DisplayUpdater;
        updater.Type = Windows.Media.MediaPlaybackType.Music;
        updater.MusicProperties.Title = "Island session test";
        updater.MusicProperties.Artist = "MacDock";
        var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(Path.Combine(Root, "Island.png"));
        updater.Thumbnail = Windows.Storage.Streams.RandomAccessStreamReference.CreateFromFile(file);
        updater.Update();
        smtc.UpdateTimelineProperties(new Windows.Media.SystemMediaTransportControlsTimelineProperties
        {
            Position = TimeSpan.FromSeconds(30), EndTime = TimeSpan.FromSeconds(200), MaxSeekTime = TimeSpan.FromSeconds(200)
        });
        Windows.Media.SystemMediaTransportControlsButton? button = null;
        smtc.ButtonPressed += (_, args) => button = args.Button;
        smtc.PlaybackStatus = Windows.Media.MediaPlaybackStatus.Playing;
        // Windows publishes the title, playback state and available controls separately.
        bool Published() => music.Track is { Title:"Island session test", Artist:"MacDock", Playing:true, Next:true, Global:false };
        for (int j = 0; j < 160 && !Published(); j++) await Task.Delay(50);
        Check(Published(), "live SMTC metadata");
        for (int j = 0; j < 60 && music.Track.Art == null; j++) await Task.Delay(50);
        Check(music.Track.Art is { IsFrozen: true }, "live SMTC thumbnail");
        Check(music.Timeline() is { Duration: 200, Elapsed: >= 30 and < 60 }, "live SMTC timeline");
        if (music.Track.Title == "Island session test")
        {
            await music.Control(1);
            for (int j = 0; j < 40 && button == null; j++) await Task.Delay(50);
            Check(button == Windows.Media.SystemMediaTransportControlsButton.Next, "live SMTC next to test session");
        }
        smtc.PlaybackStatus = Windows.Media.MediaPlaybackStatus.Paused;
        for (int j = 0; j < 40 && music.Track.Playing; j++) await Task.Delay(50);
        Check(!music.Track.Playing, "live SMTC pause event");
        smtc.IsEnabled = false;
    }
}
