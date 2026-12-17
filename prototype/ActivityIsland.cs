using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace MacDockPrototype;

internal enum IslandPage { Clock, Music, Focus, Record, Agent }
internal sealed record IslandBrief(string Title, string Detail, int? Volume = null);
internal sealed record IslandFrame(IslandPage Page, bool Expanded, IslandBrief? Brief,
    IslandTrack? Track, bool CanSwitch, bool Manual, string? Recording, IslandMessage? Agent,
    bool Focusing, bool Paused, int Minutes, string? Error = null);

internal static class ActivityIsland
{
    static Host? host;
    public static void Start() => (host ??= new Host()).Configure();
    public static void Stop() { var old = host; host = null; old?.Dispose(); }
    internal static void RaiseAboveMenu() => host?.RaiseAboveMenu();
    public static void Pulse(string title, string detail) => host?.Brief(new(title, detail), 2400);
    public static void Volume(double percent)
    {
        if (double.IsFinite(percent)) host?.Brief(new("", "", (int)Math.Clamp(Math.Round(percent), 0, 100)), 1450);
    }

    internal sealed class Host : IDisposable
    {
        readonly DispatcherTimer tick = new() { Interval = TimeSpan.FromMilliseconds(450) };
        readonly DispatcherTimer hover = new() { Interval = TimeSpan.FromMilliseconds(65) };
        readonly DispatcherTimer leave = new() { Interval = TimeSpan.FromMilliseconds(260) };
        readonly Window window;
        readonly IslandView view;
        IslandMusic? music;
        MiniCodeBridge? bridge;
        IslandMessage? agent;
        IslandBrief? brief;
        IslandPage? page;
        long expires, agentUntil, errorUntil, stopUntil;
        long finish, remaining;
        int minutes = 25;
        string? previousRecording, error;
        string? previousSong;
        bool expanded, closed, suppressHover;
        bool stickyBrief;
        bool editing;
        bool Focusing => finish > 0 || remaining > 0;
        static long Now => Environment.TickCount64;
        static RecorderState? Recording => AppSettings.Current.IslandRecorder && ScreenRecorderBridge.Connected &&
            ScreenRecorderBridge.Last is { State: "recording" or "stopping" } state ? state : null;

        internal Host()
        {
            view = new IslandView(this);
            window = new Window
            {
                Title = "MacDock 灵动岛", Content = view, Width = IslandView.SurfaceWidth, Height = IslandView.SurfaceHeight,
                AllowsTransparency = true, Background = Brushes.Transparent, WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize, Topmost = true, ShowInTaskbar = false, ShowActivated = false,
                Focusable = false, Top = 0, WindowStartupLocation = WindowStartupLocation.Manual
            };
            window.SourceInitialized += (_, _) =>
            {
                var h = new WindowInteropHelper(window).Handle;
                Native.MakeToolWindow(h);
                var style = Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE);
                Native.SetWindowLongPtr(h, Native.GWL_EXSTYLE, new IntPtr(style.ToInt64() | 0x08000000L));
            };
            window.MouseEnter += (_, _) =>
            {
                leave.Stop();
                if (!expanded && !suppressHover && Mouse.LeftButton == MouseButtonState.Released) hover.Start();
            };
            window.MouseLeave += (_, _) =>
            {
                hover.Stop();
                suppressHover = false;
                if (expanded) leave.Start();
            };
            window.MouseRightButtonUp += (_, e) =>
            {
                if (editing) return;
                suppressHover = true; Collapse();
            };
            window.Deactivated += (_, _) => { EndEdit(); if (!window.IsMouseOver) leave.Start(); };
            hover.Tick += (_, _) =>
            {
                hover.Stop();
                if (window.IsMouseOver && Mouse.LeftButton == MouseButtonState.Released) Expand();
            };
            leave.Tick += (_, _) =>
            {
                leave.Stop();
                if (!window.IsMouseOver && !editing) Collapse();
            };
            tick.Tick += (_, _) => Refresh();
            tick.Start();
            ScreenRecorderBridge.Changed += RecordingChanged;
        }

        public void Configure()
        {
            var cfg = AppSettings.Current;
            if (cfg.IslandMusic) music ??= new IslandMusic(Refresh, Error);
            else { music?.Dispose(); music = null; }
            if (cfg.IslandMiniCode)
            {
                try { bridge ??= new MiniCodeBridge(Message); }
                catch (Exception ex) { RunLog.AppendFly($"island: bridge unavailable {ex.HResult:X8}"); }
            }
            else { bridge?.Dispose(); bridge = null; agent = null; }
            brief = null;
            stickyBrief = false;
            Refresh();
        }

        internal void RaiseAboveMenu()
        {
            if (window.IsVisible)
                Native.SetWindowPos(new WindowInteropHelper(window).Handle, new IntPtr(-1), 0, 0, 0, 0,
                    Native.SWP_NOACTIVATE | 0x0001 | 0x0002);
        }

        void RecordingChanged()
        {
            if (!window.Dispatcher.HasShutdownStarted) window.Dispatcher.BeginInvoke(new Action(Refresh));
        }

        void Message(IslandMessage? msg)
        {
            if (closed) return;
            bool update = msg?.Type == "progress" && agent?.Type == "progress" ||
                msg?.Live == true && agent?.Id == msg.Id;
            if (!update) EndEdit();
            agent = msg;
            agentUntil = msg?.Type switch
            {
                "done" or "error" => Now + 8000,
                "message" => Now + 20000,
                _ => long.MaxValue
            };
            if (msg == null) { brief = null; stickyBrief = false; Refresh(); return; }
            if (update)
            {
                if (msg!.Live && msg.Type == "computer")
                {
                    if (brief == null || stickyBrief) { brief = new("MiniCode", msg.Text); expires = long.MaxValue; stickyBrief = true; }
                    Refresh();
                    return;
                }
                bool wasSticky = stickyBrief;
                stickyBrief = false;
                if (msg.Live && msg.Type == "working") { brief = null; expires = 0; }
                else if (brief?.Title == "MiniCode" || wasSticky)
                {
                    brief = new("MiniCode", msg.Type == "stopped" ? "电脑操作已停止"
                        : msg.Type == "handoff" ? "键鼠已让给你 · 可补充方向" : msg.Text);
                    expires = Now + (msg.Pending ? 4200 : 1800);
                }
                Refresh();
                return;
            }
            if ((msg.Pending || msg.Type is "computer" or "handoff" or "returning") && expanded) page = IslandPage.Agent;
            if (msg.Live && msg.Type == "working") { Refresh(); return; }
            if (msg.Live && msg.Type == "computer")
            {
                brief = new("MiniCode", msg.Text);
                expires = long.MaxValue;
                stickyBrief = true;
                Refresh();
                return;
            }
            Brief(new("MiniCode", msg.Pending ? (msg.Type == "question" ? "等待回复" : "等待确认")
                : msg.Type == "stopped" ? "电脑操作已停止" : msg.Type == "handoff" ? "键鼠已让给你 · 可补充方向" : msg.Text),
                msg.Pending ? 4200 : 1800);
        }

        public void Edit(TextBox box)
        {
            if (closed || !expanded) return;
            var h = new WindowInteropHelper(window).Handle;
            var style = Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE).ToInt64();
            Native.SetWindowLongPtr(h, Native.GWL_EXSTYLE, new IntPtr(style & ~0x08000000L));
            editing = true;
            window.Activate();
            box.Focus();
            Keyboard.Focus(box);
        }
        public void EndEdit()
        {
            if (!editing) return;
            editing = false;
            Keyboard.ClearFocus();
            var h = new WindowInteropHelper(window).Handle;
            var style = Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE).ToInt64();
            Native.SetWindowLongPtr(h, Native.GWL_EXSTYLE, new IntPtr(style | 0x08000000L));
            if (!window.IsMouseOver && !closed) leave.Start();
        }
        public void Act(IslandMessage card, string action, string? text = null)
        {
            if (card.Id != agent?.Id) return;
            EndEdit();
            bridge?.Act(card, action, text);
        }
        public void Respond(IslandMessage request, string answer) => bridge?.Respond(request, answer);
        public void Media(int command, double? position = null)
        {
            if (music != null) _ = music.Control(command, position);
        }
        public void Cycle() => music?.Cycle();
        public void StopRecording()
        {
            if (Recording?.State != "recording" || stopUntil > Now) return;
            stopUntil = Now + 3500;
            ScreenRecorderBridge.RequestStop();
            Refresh();
        }
        public void FocusToggle()
        {
            if (finish > 0) { remaining = Math.Max(1, finish - Now); finish = 0; }
            else { finish = Now + (remaining > 0 ? remaining : minutes * 60000L); remaining = 0; }
            Refresh();
        }
        public void FocusReset()
        {
            if (Focusing) finish = remaining = 0;
            else minutes = minutes switch { 25 => 45, 45 => 5, _ => 25 };
            Refresh();
        }
        void Error(string message)
        {
            error = message;
            errorUntil = Now + 2200;
            Brief(new("音乐", message), 2000);
        }

        public void Brief(IslandBrief state, int ms)
        {
            brief = state;
            expires = Now + ms;
            stickyBrief = false;
            Refresh();
        }

        public void Expand()
        {
            if (closed) return;
            expanded = true;
            brief = null;
            stickyBrief = false;
            Refresh();
        }
        public void Navigate(IslandPage target)
        {
            EndEdit();
            page = target;
            Refresh();
        }
        void Collapse()
        {
            hover.Stop();
            leave.Stop();
            expanded = false;
            page = null;
            brief = null;
            stickyBrief = false;
            Refresh();
        }

        void Refresh()
        {
            if (closed) return;
            long now = Now;
            if (now >= expires) brief = null;
            if (now >= agentUntil) agent = null;
            if (now >= errorUntil) error = null;
            // Keep a narrow strip on screen while MiniCode is controlling this computer,
            // so the current action stays visible after hover collapse and between updates.
            bool liveComputer = agent is { Live: true, Type: "computer" };
            if (stickyBrief && !liveComputer) { stickyBrief = false; brief = null; expires = 0; }
            if (!expanded && liveComputer && (brief == null || stickyBrief))
            {
                brief = new("MiniCode", agent!.Text);
                expires = long.MaxValue;
                stickyBrief = true;
            }
            if (finish > 0 && now >= finish)
            {
                finish = 0;
                brief = new("专注完成", $"{minutes} 分钟 · 休息一下");
                expires = now + 5000;
                if (expanded) page = IslandPage.Focus;
            }

            var fg = SystemState.ForegroundWindow();
            if (agent is not { Live: true, Stop: true } && SystemState.IsOnPrimaryMonitor(fg) && SystemState.IsFullscreenLike(fg))
            {
                if (window.IsVisible)
                {
                    hover.Stop();
                    leave.Stop();
                    window.Hide();
                    view.StopMotion();
                    expanded = suppressHover = false;
                    page = null;
                }
                return;
            }

            music?.ScanLegacy();
            var record = Recording;
            if (music?.Track is { Playing: true } track && track.Title != previousSong)
            {
                previousSong = track.Title;
                if (!expanded && agent == null && record == null && !Focusing && brief == null && track.Title != track.Source)
                {
                    brief = new(track.Source, track.Title);
                    expires = now + 1800;
                }
            }
            if (record?.State != previousRecording)
            {
                previousRecording = record?.State;
                stopUntil = 0;
                if (record != null && !expanded)
                {
                    brief = new("屏幕录制", record.State == "recording" ? "正在录制" : "正在保存");
                    expires = now + 2000;
                }
            }
            if (stopUntil > 0 && now >= stopUntil)
            {
                stopUntil = 0;
                error = "未收到停止确认，请重试";
                errorUntil = now + 2200;
            }

            if ((page == IslandPage.Agent && agent == null) || (page == IslandPage.Music && music == null) ||
                (page == IslandPage.Record && record == null)) page = null;
            var active = page ?? (agent?.Pending == true || agent?.Type is "handoff" or "returning" ? IslandPage.Agent :
                record != null ? IslandPage.Record : agent != null ? IslandPage.Agent :
                Focusing ? IslandPage.Focus : music?.Track.Playing == true ? IslandPage.Music : IslandPage.Clock);
            if (expanded) page = active;
            if (active != IslandPage.Agent || agent == null) EndEdit();
            var frame = new IslandFrame(active, expanded, expanded ? null : brief, music?.Track,
                music?.Count > 1 || music?.Manual == true, music?.Manual == true,
                stopUntil > now ? "stopping" : record?.State, agent, Focusing, remaining > 0, minutes, error);
            view.Update(frame, window.IsVisible);
            if (expanded)
            {
                double seconds = finish > 0 ? (finish - now) / 1000d : remaining > 0 ? remaining / 1000d : minutes * 60;
                view.Tick(DateTime.Now, seconds, record?.Elapsed ?? 0,
                    active == IslandPage.Music && music != null ? music.Timeline() : default);
            }
            double left = Math.Round((SystemParameters.PrimaryScreenWidth - window.Width) / 2);
            if (window.Left != left) window.Left = left;
            if (!window.IsVisible) window.Show();
        }

        public void Dispose()
        {
            closed = true;
            EndEdit();
            hover.Stop();
            leave.Stop();
            tick.Stop();
            ScreenRecorderBridge.Changed -= RecordingChanged;
            music?.Dispose();
            bridge?.Dispose();
            view.StopMotion();
            window.Close();
        }
    }
}
