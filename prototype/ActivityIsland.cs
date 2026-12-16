using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Windows.Media.Control;
using Manager = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager;
using Session = Windows.Media.Control.GlobalSystemMediaTransportControlsSession;
using Status = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

namespace MacDockPrototype;

internal static class ActivityIsland
{
    static Host? host;
    public static void Start() => host ??= new Host();
    public static void Stop() { var old = host; host = null; old?.Dispose(); }
    public static void Pulse(string title, string detail) => host?.Brief(new("task", title, detail), 2400);
    public static void Volume(double percent)
    {
        if (double.IsFinite(percent)) host?.Brief(new("volume", "", "", (int)Math.Clamp(Math.Round(percent),0,100)), 1450);
    }

    // 始终只订阅当前系统媒体会话，录屏状态沿用顶栏的管道。没有活动时不创建窗口或轮询。
    sealed class Host : IDisposable
    {
        readonly Dispatcher ui = Dispatcher.CurrentDispatcher;
        readonly DispatcherTimer tick = new() { Interval = TimeSpan.FromMilliseconds(420) };
        Manager? manager;
        Session? session;
        Window? window;
        IslandState? brief, media, shown;
        long expires, pausedUntil;
        int revision;
        bool closed, expanded, busy;

        public Host()
        {
            tick.Tick += (_, _) => Refresh();
            ScreenRecorderBridge.Changed += RecordingChanged;
            Refresh();
            _ = Subscribe();
        }

        void Post(Action a)
        {
            if (!ui.HasShutdownStarted) ui.BeginInvoke(new Action(() => { if (!closed) a(); }));
        }
        void RecordingChanged() => Post(Refresh);
        void CurrentChanged(Manager sender, CurrentSessionChangedEventArgs args) => Post(Select);
        void PlaybackChanged(Session sender, PlaybackInfoChangedEventArgs args) => Post(() => _ = Read());
        void TrackChanged(Session sender, MediaPropertiesChangedEventArgs args) => Post(() => _ = Read());

        async Task Subscribe()
        {
            try
            {
                var m = await Manager.RequestAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8));
                if (closed || m == null) return;
                manager = m;
                m.CurrentSessionChanged += CurrentChanged;
                Select();
            }
            catch (Exception ex) { RunLog.AppendFly($"island: media unavailable {ex.HResult:X8}"); }
        }

        void Detach()
        {
            revision++;
            if (session != null)
            {
                try { session.PlaybackInfoChanged -= PlaybackChanged; } catch { }
                try { session.MediaPropertiesChanged -= TrackChanged; } catch { }
            }
            session = null;
            media = null;
            pausedUntil = 0;
        }

        void Select()
        {
            Detach();
            try
            {
                session = manager?.GetCurrentSession();
                if (session != null)
                {
                    session.PlaybackInfoChanged += PlaybackChanged;
                    session.MediaPropertiesChanged += TrackChanged;
                    _ = Read();
                }
            }
            catch (Exception ex) { Detach(); RunLog.AppendFly($"island: media session {ex.HResult:X8}"); }
            Refresh();
        }

        async Task Read()
        {
            var s = session;
            if (s == null) return;
            int token = ++revision;
            try
            {
                var info = s.GetPlaybackInfo();
                bool playing = info.PlaybackStatus == Status.Playing;
                if (!playing && (info.PlaybackStatus != Status.Paused || media == null))
                {
                    media = null;
                    Refresh();
                    return;
                }
                if (!playing && media?.Playing == true) pausedUntil = Environment.TickCount64 + 6500;
                var controls = info.Controls;
                var props = await s.TryGetMediaPropertiesAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(4));
                if (closed || token != revision) return;
                media = new("media", string.IsNullOrWhiteSpace(props.Title) ? "系统媒体" : props.Title,
                    props.Artist, Playing: playing, Prev: controls.IsPreviousEnabled,
                    Toggle: playing ? controls.IsPauseEnabled : controls.IsPlayEnabled, Next: controls.IsNextEnabled);
            }
            catch
            {
                if (closed || token != revision) return;
                media = null;
            }
            Refresh();
        }

        async Task Control(int command)
        {
            if (session is not { } s || busy || media == null) return;
            busy = true;
            try
            {
                var operation = command switch
                {
                    -1 => s.TrySkipPreviousAsync(),
                    1 => s.TrySkipNextAsync(),
                    _ => media.Playing ? s.TryPauseAsync() : s.TryPlayAsync()
                };
                bool ok = await operation.AsTask().WaitAsync(TimeSpan.FromSeconds(4));
                if (closed || session != s) return;
                if (!ok) Brief(new("task","媒体控制未生效","请在播放器中操作"), 1800);
                else await Read();
            }
            catch { if (!closed && session == s) Brief(new("task","播放器未响应","请稍后重试"),1800); }
            finally { busy = false; }
        }

        public void Brief(IslandState state, int ms)
        {
            brief = state;
            expires = Environment.TickCount64 + ms;
            Refresh();
        }

        void Refresh()
        {
            if (closed) return;
            long now = Environment.TickCount64;
            if (now >= expires) brief = null;
            var record = ScreenRecorderBridge.Connected ? ScreenRecorderBridge.Last : null;
            var state = IslandState.Choose(brief, record, media, now < pausedUntil || expanded);
            if (state == null)
            {
                tick.Stop();
                window?.Hide();
                expanded = false;
                shown = null;
                return;
            }
            if (!tick.IsEnabled) tick.Start();
            if (SystemState.IsFullscreenLike(SystemState.ForegroundWindow()))
            {
                window?.Hide();
                expanded = false;
                shown = null;
                return;
            }
            window ??= Create();
            if (state.Kind != "media") expanded = false;
            var view = state with { Expanded = expanded };
            if (shown != view)
            {
                var visual = IslandView.Build(view, command => _ = Control(command));
                window.Width = visual.Width;
                window.Height = visual.Height;
                window.Content = visual;
                if (shown == null || shown.Kind != view.Kind || shown.Expanded != expanded)
                    visual.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.35, 1, TimeSpan.FromMilliseconds(155)));
                shown = view;
            }
            double left = Math.Round((SystemParameters.PrimaryScreenWidth - window.Width) / 2);
            if (window.Left != left) window.Left = left;
            if (!window.IsVisible) window.Show();
        }

        Window Create()
        {
            var w = new Window
            {
                AllowsTransparency=true, Background=Brushes.Transparent, WindowStyle=WindowStyle.None,
                ResizeMode=ResizeMode.NoResize, Topmost=true, ShowInTaskbar=false, ShowActivated=false,
                Focusable=false, Top=6, UseLayoutRounding=true, WindowStartupLocation=WindowStartupLocation.Manual
            };
            w.SourceInitialized += (_,_) =>
            {
                var h = new WindowInteropHelper(w).Handle;
                Native.MakeToolWindow(h);
                var style = Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE);
                Native.SetWindowLongPtr(h, Native.GWL_EXSTYLE, new IntPtr(style.ToInt64() | 0x08000000L));
            };
            w.MouseLeftButtonUp += (_,_) =>
            {
                if (shown?.Kind == "media") { expanded = !expanded; Refresh(); }
            };
            w.MouseLeave += (_,_) => { if (expanded) { expanded = false; Refresh(); } };
            w.MouseRightButtonUp += (_,_) => { brief = null; expanded = false; Refresh(); };
            return w;
        }

        public void Dispose()
        {
            closed = true;
            tick.Stop();
            ScreenRecorderBridge.Changed -= RecordingChanged;
            Detach();
            try { if (manager != null) manager.CurrentSessionChanged -= CurrentChanged; } catch { }
            window?.Close();
            window = null;
        }
    }
}

internal sealed record IslandState(string Kind, string Title, string Detail, int Level=0, bool Playing=false,
    bool Prev=false, bool Toggle=false, bool Next=false, bool Expanded=false)
{
    internal static IslandState? Choose(IslandState? brief, RecorderState? record, IslandState? media, bool holdPause)
    {
        if (brief != null) return brief;
        if (record is { State: "recording" or "stopping" })
        {
            int seconds = double.IsFinite(record.Elapsed) ? (int)Math.Clamp(record.Elapsed, 0, int.MaxValue) : 0;
            return new("record", record.State == "recording" ? "录屏中" : "正在保存",
                seconds >= 3600 ? $"{seconds/3600}:{seconds/60%60:00}:{seconds%60:00}" : $"{seconds/60:00}:{seconds%60:00}");
        }
        return media?.Playing == true || holdPause ? media : null;
    }
}
