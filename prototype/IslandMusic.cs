using System.IO;
using System.Text;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Media.Control;
using Windows.Storage.Streams;
using Manager = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager;
using Session = Windows.Media.Control.GlobalSystemMediaTransportControlsSession;
using Status = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

namespace MacDockPrototype;

internal sealed record IslandTrack(string Source, string Title, string Artist, bool Playing = false,
    bool Prev = true, bool Toggle = true, bool Next = true, bool Seek = false, BitmapSource? Art = null,
    bool Global = false)
{
    public static readonly IslandTrack Keys = new("系统媒体键", "没有媒体会话", "可尝试唤醒播放器", Global: true);
}

internal sealed class IslandMusic : IDisposable
{
    // Names are for presentation and legacy fallback only. SMTC is open to every app.
    static readonly Dictionary<string, string> Players = new(StringComparer.OrdinalIgnoreCase)
    {
        ["cloudmusic"]="网易云音乐", ["neteasecloudmusic"]="网易云音乐", ["qqmusic"]="QQ 音乐",
        ["kugou"]="酷狗音乐", ["kugoumusic"]="酷狗音乐", ["kwmusic"]="酷我音乐", ["kuwo"]="酷我音乐",
        ["soda"]="汽水音乐", ["sodamusic"]="汽水音乐", ["qishui"]="汽水音乐", ["qqkaraoke"]="全民 K 歌",
        ["spotify"]="Spotify", ["applemusic"]="Apple Music", ["itunes"]="iTunes", ["tidal"]="TIDAL",
        ["deezer"]="Deezer", ["amazonmusic"]="Amazon Music", ["musicbee"]="MusicBee",
        ["foobar2000"]="foobar2000", ["aimp"]="AIMP", ["aimp3"]="AIMP", ["winamp"]="Winamp",
        ["potplayermini64"]="PotPlayer", ["potplayermini"]="PotPlayer", ["wmplayer"]="Windows Media Player",
        ["microsoft.zunemusic"]="媒体播放器", ["vlc"]="VLC", ["mpv"]="mpv", ["mpvnet"]="mpv.net",
        ["lx-music-desktop"]="洛雪音乐", ["yesplaymusic"]="YesPlayMusic", ["listen1"]="Listen 1",
        ["saltplayer"]="Salt Player", ["splayer"]="SPlayer", ["musicfree"]="MusicFree",
        ["foobar2000_64"]="foobar2000", ["mediamonkey"]="MediaMonkey", ["cider"]="Cider",
        ["audirvana"]="Audirvana", ["youtube music"]="YouTube Music", ["kuwomusic"]="酷我音乐",
        ["lx-music"]="洛雪音乐", ["musicplayer"]="媒体播放器", ["kugouconcept"]="酷狗概念版",
        ["netease.cloudmusic"]="网易云音乐", ["applemusicpreview"]="Apple Music"
    };

    internal static string Name(string id)
    {
        var key = Path.GetFileName(id).Split('!')[0].Split('_')[0];
        if (key.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) key = key[..^4];
        if (Players.TryGetValue(key, out var name)) return name;
        return key.ToLowerInvariant() switch
        {
            "chrome" or "google.chrome" => "Chrome", "msedge" or "microsoftedge" => "Edge",
            "firefox" => "Firefox", "brave" => "Brave", "vivaldi" => "Vivaldi", "opera" => "Opera",
            var k when k.Contains("spotify") => "Spotify",
            var k when k.Contains("applemusic") => "Apple Music",
            var k when k.Contains("cloudmusic") => "网易云音乐",
            var k when k.Contains("qqmusic") => "QQ 音乐",
            _ => string.IsNullOrWhiteSpace(key) ? "系统媒体" : key
        };
    }

    internal static IslandTrack? FromWindow(string path, string caption, bool active)
    {
        if (!Players.TryGetValue(Path.GetFileNameWithoutExtension(path), out var name)) return null;
        var title = caption.Trim();
        foreach (var suffix in new[] { " - " + name, " - " + name.Replace(" ", ""), " | " + name, " [foobar2000]", " - VLC media player" })
            if (title.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) title = title[..^suffix.Length].Trim();
        if (title.Length == 0 || title.Replace(" ", "").Equals(name.Replace(" ", ""), StringComparison.OrdinalIgnoreCase))
            return active ? new(name, name, "音频活动", true, Global: true) : null;
        var parts = title.Split(new[] { " - ", " – ", " — " }, 2, StringSplitOptions.TrimEntries);
        bool artistFirst = name is "酷狗音乐" or "酷我音乐" or "Spotify" or "foobar2000" or "Winamp" or "AIMP" or "MusicBee";
        if (parts.Length == 1 && !active) return null;
        if (parts.Length == 2 && artistFirst) Array.Reverse(parts);
        return new(name, parts[0], parts.Length == 2 ? parts[1] : "", active, Global: true);
    }

    readonly Dispatcher ui = Dispatcher.CurrentDispatcher;
    readonly Action changed;
    readonly Action<string> error;
    readonly List<Session> sessions = new();
    readonly List<IslandTrack> legacy = new();
    Manager? manager;
    Session? selected, manual;
    string? manualLegacy;
    IslandTrack? current;
    bool disposed, busy, scanning;
    int revision;
    long nextScan;

    public IslandTrack Track => current ?? IslandTrack.Keys;
    public int Count => sessions.Count + legacy.Count;
    public bool Manual => manual != null || manualLegacy != null;
    public IslandMusic(Action changed, Action<string> error)
    {
        this.changed = changed;
        this.error = error;
        _ = Subscribe();
    }

    void Post(Action action)
    {
        if (!ui.HasShutdownStarted) ui.BeginInvoke(new Action(() => { if (!disposed) action(); }));
    }

    async Task Subscribe()
    {
        try
        {
            var m = await Manager.RequestAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8));
            if (disposed || m == null) return;
            manager = m;
            m.CurrentSessionChanged += CurrentChanged;
            m.SessionsChanged += ListChanged;
            Rebuild();
        }
        catch (Exception ex) { RunLog.AppendFly($"island: media unavailable {ex.HResult:X8}"); }
    }

    void CurrentChanged(Manager sender, CurrentSessionChangedEventArgs args) => Post(() => Select());
    void ListChanged(Manager sender, SessionsChangedEventArgs args) => Post(Rebuild);
    void PlaybackChanged(Session sender, PlaybackInfoChangedEventArgs args) => Post(() => Select(sender == selected));
    void TrackChanged(Session sender, MediaPropertiesChangedEventArgs args) => Post(() =>
    {
        if (sender == selected) _ = Read(sender, true);
    });

    void Unhook()
    {
        foreach (var s in sessions)
        {
            try { s.PlaybackInfoChanged -= PlaybackChanged; } catch { }
            try { s.MediaPropertiesChanged -= TrackChanged; } catch { }
        }
        sessions.Clear();
    }

    static string Source(Session s)
    {
        try { return Name(s.SourceAppUserModelId); } catch { return "系统媒体"; }
    }

    void Rebuild()
    {
        Unhook();
        try
        {
            foreach (var s in manager!.GetSessions())
            {
                sessions.Add(s);
                s.PlaybackInfoChanged += PlaybackChanged;
                s.MediaPropertiesChanged += TrackChanged;
            }
        }
        catch (Exception ex) { RunLog.AppendFly($"island: sessions {ex.HResult:X8}"); }
        legacy.RemoveAll(t => sessions.Any(s => Source(s) == t.Source));
        if (manual != null && !sessions.Contains(manual)) manual = null;
        Select(true);
    }

    static bool Playing(Session s)
    {
        try { return s.GetPlaybackInfo()?.PlaybackStatus == Status.Playing; } catch { return false; }
    }

    // Default follows playback, not a paused browser tab. Users can cycle back to Auto.
    void Select(bool force = false)
    {
        Session? system = null;
        try { system = manager?.GetCurrentSession(); } catch { }
        var fallback = legacy.FirstOrDefault(x => x.Source == manualLegacy);
        if (fallback == null) manualLegacy = null;
        var s = manual;
        if (s == null && fallback == null)
        {
            var preferred = sessions.FirstOrDefault(x => x == system);
            s = preferred != null && Playing(preferred) ? preferred : sessions.FirstOrDefault(Playing);
            if (s == null) fallback = legacy.FirstOrDefault(t => t.Playing);
            if (s == null && fallback == null) s = preferred ?? sessions.FirstOrDefault();
            if (s == null) fallback ??= legacy.FirstOrDefault();
        }
        if (s == null)
        {
            revision++;
            selected = null;
            current = fallback;
            changed();
            return;
        }
        bool switched = s != selected;
        if (switched)
        {
            selected = s;
            current = new(Source(s), "正在读取媒体…", "", Prev: false, Toggle: false, Next: false);
            changed();
        }
        if (force || switched) _ = Read(s, switched);
    }

    public void Cycle()
    {
        if (Count < 2 && !Manual) return;
        var index = manual != null ? sessions.IndexOf(manual) : manualLegacy != null
            ? sessions.Count + legacy.FindIndex(t => t.Source == manualLegacy) : -1;
        int next = index + 1;
        if (index < 0 && (sessions.Count > 0 ? sessions[0] == selected : legacy[0] == current)) next++;
        manual = next < sessions.Count ? sessions[next] : null;
        manualLegacy = next >= sessions.Count && next < Count ? legacy[next - sessions.Count].Source : null;
        Select(true);
    }

    // A player minimized to its notification icon has no Dock entry. Only read
    // titles for known player processes with an active audio session.
    static List<IslandTrack> FindPlayers(AppWindow[] windows, HashSet<string> handled)
    {
        var active = SystemState.ActiveAudioApps();
        var apps = active.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found = windows.Select(w => FromWindow(w.ExePath, w.Title, apps.Contains(Path.GetFileNameWithoutExtension(w.ExePath))))
            .OfType<IslandTrack>().Where(t => !handled.Contains(t.Source)).ToList();
        var hidden = active.Where(pair => Players.TryGetValue(pair.Value, out var source) && !handled.Contains(source)
            && found.All(t => t.Source != source)).ToDictionary(x => x.Key, x => x.Value);
        if (hidden.Count > 0)
        {
            var buffer = new StringBuilder(512);
            Native.EnumWindows((h, _) =>
            {
                Native.GetWindowThreadProcessId(h, out uint pid);
                if (hidden.TryGetValue(pid, out var exe) && Native.GetWindowText(h, buffer, buffer.Capacity) > 0 &&
                    FromWindow(exe + ".exe", buffer.ToString(), true) is { } track && track.Artist.Length > 0)
                    found.Add(track);
                return true;
            }, IntPtr.Zero);
            foreach (var exe in hidden.Values)
                if (FromWindow(exe + ".exe", "", true) is { } track) found.Add(track);
        }
        return found.OrderByDescending(t => t.Artist.Length > 0 && t.Artist != "音频活动").DistinctBy(t => t.Source).ToList();
    }

    public async void ScanLegacy()
    {
        if (disposed || scanning || Environment.TickCount64 < nextScan) return;
        nextScan = Environment.TickCount64 + (legacy.Count > 0 ? 2500 : 4500);
        scanning = true;
        try
        {
            var windows = DockWindow.Current?.IslandWindows()
                .Where(w => Players.ContainsKey(Path.GetFileNameWithoutExtension(w.ExePath))).ToArray() ?? [];
            var handled = sessions.Select(Source).ToHashSet();
            var found = await Task.Run(() => FindPlayers(windows, handled));
            if (disposed) return;
            found.RemoveAll(t => sessions.Any(s => Source(s) == t.Source));
            if (legacy.SequenceEqual(found)) return;
            legacy.Clear();
            legacy.AddRange(found);
            Select();
            changed();
        }
        catch (Exception ex) { RunLog.AppendFly($"island: audio status {ex.HResult:X8}"); }
        finally { scanning = false; }
    }

    async Task Read(Session s, bool refreshArt)
    {
        int token = ++revision;
        try
        {
            var info = s.GetPlaybackInfo();
            var c = info.Controls;
            bool playing = info.PlaybackStatus == Status.Playing;
            var source = Source(s);
            GlobalSystemMediaTransportControlsSessionMediaProperties? props = null;
            try { props = await s.TryGetMediaPropertiesAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(4)); } catch { }
            if (disposed || token != revision) return;
            string title = string.IsNullOrWhiteSpace(props?.Title) ? source : props.Title.Trim();
            string artist = string.IsNullOrWhiteSpace(props?.Artist) ? props?.AlbumArtist ?? "" : props.Artist;
            var art = current?.Title == title && current.Artist == artist ? current.Art : null;
            current = new(source, title, artist, playing, c.IsPreviousEnabled,
                c.IsPlayPauseToggleEnabled || (playing ? c.IsPauseEnabled : c.IsPlayEnabled),
                c.IsNextEnabled, c.IsPlaybackPositionEnabled, art);
            changed();
            if ((!refreshArt && art != null) || props?.Thumbnail is not { } thumb) return;
            var image = await Task.Run(() => Decode(thumb));
            if (!disposed && token == revision && image != null)
            {
                current = current with { Art = image };
                changed();
            }
        }
        catch
        {
            if (disposed || token != revision) return;
            current = null;
            changed();
        }
    }

    static async Task<BitmapSource?> Decode(IRandomAccessStreamReference thumbnail)
    {
        try
        {
            using var stream = await thumbnail.OpenReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(4));
            if (stream.Size is 0 or > 8388608) return null;
            using var input = stream.AsStreamForRead();
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 144;
            image.StreamSource = input;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch { return null; }
    }

    public (double Elapsed, double Duration) Timeline()
    {
        try
        {
            if (selected == null) return default;
            var t = selected.GetTimelineProperties();
            double duration = (t.EndTime - t.StartTime).TotalSeconds;
            if (duration is <= 0 or > 604800) return default;
            double pos = (t.Position - t.StartTime).TotalSeconds;
            double age = (DateTimeOffset.UtcNow - t.LastUpdatedTime).TotalSeconds;
            if (Track.Playing && age >= 0 && age < duration) pos += age * (selected.GetPlaybackInfo().PlaybackRate ?? 1);
            return (Math.Clamp(pos, 0, duration), duration);
        }
        catch { return default; }
    }

    public async Task Control(int command, double? fraction = null)
    {
        if (disposed || busy) return;
        if (Track.Global)
        {
            if (fraction == null && !Native.SendMediaKey(command)) error("无法发送系统媒体键");
            return;
        }
        if (selected is not { } s) return;
        busy = true;
        try
        {
            var c = s.GetPlaybackInfo().Controls;
            var t = fraction.HasValue ? s.GetTimelineProperties() : null;
            if (fraction.HasValue && (t == null || t.EndTime <= t.StartTime || !c.IsPlaybackPositionEnabled)) return;
            var operation = t != null
                ? s.TryChangePlaybackPositionAsync(t.StartTime.Ticks + (long)((t.EndTime - t.StartTime).Ticks * Math.Clamp(fraction!.Value, 0, 1)))
                : command switch
                {
                    -1 => s.TrySkipPreviousAsync(),
                    1 => s.TrySkipNextAsync(),
                    _ when c.IsPlayPauseToggleEnabled => s.TryTogglePlayPauseAsync(),
                    _ => Track.Playing ? s.TryPauseAsync() : s.TryPlayAsync()
                };
            bool ok = await operation.AsTask().WaitAsync(TimeSpan.FromSeconds(4));
            if (disposed || selected != s) return;
            if (!ok) error("播放器不支持此操作");
            else await Read(s, false);
        }
        catch { if (!disposed && selected == s) error("播放器未响应"); }
        finally { busy = false; }
    }

    public void Dispose()
    {
        disposed = true;
        Unhook();
        try { if (manager != null) manager.CurrentSessionChanged -= CurrentChanged; } catch { }
        try { if (manager != null) manager.SessionsChanged -= ListChanged; } catch { }
    }
}
