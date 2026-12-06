using System.Diagnostics;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WRect = System.Windows.Rect;

namespace MacDockPrototype;

/// <summary>
/// 台前调度（Stage Manager）的调度器。
///
/// 模型（对齐苹果）：所有窗口按 exe 分组；任意时刻只有一组在"舞台"上（真窗口摆在卡片列右侧），
/// 其余组的窗口全部挪到屏幕外，各用一张静态快照排成左侧卡片列，卡片左下角挂应用图标角标。
/// 切换一组 = 舞台上的窗口滑进卡片列 + 目标组的代理从卡片滑到舞台 → 真窗口在代理下面重绘 → 撤代理。
///
/// 交接顺序是"不闪"的关键（探针实测结论）：
///   1. 先把代理（静态快照）提交上屏并等一帧，确认它已经盖住真窗口；
///   2. 再撤/挪走真窗口 —— 中间没有"既没代理也没窗口"的空窗帧；
///   3. 目标真窗口在代理下面还原并摆到位，等它真的重绘完（连续两次探测都有内容）才撤代理。
/// 顺序反过来（先抬真窗口再等它画完）会露 284ms 的黑帧。
/// </summary>
internal sealed class StageManager : IDisposable
{
    private enum Mode { Off, Idle, Switching }

    private sealed class Win
    {
        public IntPtr Hwnd;
        public string ExePath = "";
        public int GroupId;
        /// <summary>窗口自己的尺寸（只用来算宽高比和舞台矩形，不随我们挪动而改）。</summary>
        public WRect SizePx;
        /// <summary>窗口当前在屏幕上的矩形（我们把它挪到舞台后就是舞台矩形）。</summary>
        public WRect RectPx;
        /// <summary>开启台前调度之前的矩形，关闭时还原。</summary>
        public WRect OrigPx;
        public int TexKey;              // 0 = 还没有快照纹理（抓不到图的窗口不接管）
        public int StackQuadId;         // 卡片列里那张代理的 id（稳定）
        public int AboveQuadId;         // 过渡层里那张代理的 id（稳定）
        public bool InStack;            // true = 在左侧卡片列里（真窗口已被挪到屏幕外或用户最小化）
        public bool Parked;             // true = 被我们挪到了屏幕外面
        public bool MovedByUs;
        /// <summary>刚出现的窗口（Dock 打开应用 / 新开窗口）：直接落到舞台矩形，不走"挪走再还原"。</summary>
        public bool Fresh;
        /// <summary>Adopt 进来的窗口（之前最小化、没跟踪到）：还原动画从缩略图列的占位槽出发，"从缩略图里展开"。</summary>
        public WRect? AdoptFrom;
    }

    private sealed class Group
    {
        public int Id;
        public string ExePath = "";
        public List<Win> Wins = new();
    }

    private readonly Dispatcher _ui;
    private readonly Action? _onChanged;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private StageLayer? _layer;
    private StageLayout _layout = null!;
    private double _dpi = 1;
    /// <summary>缩略图列贴哪一侧（true = 右侧）。设置页改，切换时整列带动画滑过去。</summary>
    private bool _wantRight;
    /// <summary>缩略图列换边的待办（动画忙时先记下，Tick 空闲时重放）。</summary>
    private bool _sideQueued;

    private bool _enabled;
    private bool _suspended;
    private bool _busy;
    /// <summary>_busy 被置位的时刻：看门狗用它判断"这个 busy 是不是烂在手里没人还"。</summary>
    private long _busyAt;
    private Mode _mode = Mode.Off;
    private long _switchAt;
    private int _pendingGroupId;
    /// <summary>开关换代计数：关掉/重新打开时 +1，正在跑的交接看到它变了就作废。</summary>
    private int _epoch;

    private readonly List<Group> _groups = new();
    private readonly Dictionary<IntPtr, Win> _wins = new();
    private readonly Dictionary<string, int> _iconTex = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>AdoptWindow 记下的"还原动画出发点"（按 hwnd 记账，DiscoverAsync 建 Win 时取走）。</summary>
    private readonly Dictionary<IntPtr, WRect> _adoptFrom = new();
    private int _nextGroupId = 1;
    private int _nextTex = 1000;
    private int _nextQuadId = 1;
    /// <summary>有窗口的状态变了但场景还没重推（动画中最小化的兜底），下一轮 Tick 补上。</summary>
    private bool _sceneStale;
    private long _anchorAt;
    /// <summary>悬停的卡片（只影响画面：抬高 + 放大一点）。</summary>
    private Win? _hoverWin;
    /// <summary>有新的顶层窗口出现（Dock 的事件钩子会立刻推一下，不等 300ms 轮询）。</summary>
    private bool _discoverSoon;
    private bool _discoverQueued;
    /// <summary>
    /// 这个时刻之前的前台变化一律不当成"用户想切组"。
    /// 最小化之后系统会把焦点交给别的窗口，那个前台事件不代表用户想看别的应用 ——
    /// 12-06 用户要求：最小化后舞台空着，等他自己点缩略图，不要自动把别的应用推上来。
    /// </summary>
    private long _noAutoSwitchUntil;
    private const long NoAutoSwitchAfterMinimizeMs = 2000;
    /// <summary>上次重算"缩略图列有没有被界面压住"的时刻（鼠标钩子里节流用）。</summary>
    private long _coverAt;

    private DispatcherTimer? _tick;

    public bool Enabled => _enabled;
    public bool Busy => _busy;
    /// <summary>缩略图列当前贴哪一侧。</summary>
    public bool StackRight => _wantRight;
    /// <summary>这扇窗口是否被台前调度跟踪（Dock 侧用来决定拦不拦最小化、认不认领）。</summary>
    public bool Handles(IntPtr hwnd) => _enabled && _wins.ContainsKey(hwnd);

    public StageManager(Dispatcher ui, double dpi, Action? onChanged = null)
    {
        _ui = ui;
        _dpi = dpi > 0.1 ? dpi : 1;
        _onChanged = onChanged;
        _wantRight = AppSettings.Current.StageStackRight;
    }

    // ---------------- 忙标记（带自愈） ----------------
    //
    // 12-06 用户反馈"开启台前调度经常界面卡住不动"。根因之一就在这里：
    // 以前 EnableAsync 的 finally 写的是 `if (epoch == _epoch) _busy = false;` ——
    // 开启过程中只要被 Disable/Suspend 打断（它们会 _epoch++），这个 _busy 就再也没人清。
    // 之后所有入口（EnableAsync / Tick / TickAsync）看到 _busy 直接 return，
    // 台前调度彻底瘫痪，点了开关也没反应。
    //
    // 现在：任何持有者退出时无条件归还；另有看门狗兜底，_busy 挂了超过 8 秒就当它烂了。

    private void EnterBusy()
    {
        _busy = true;
        _busyAt = _clock.ElapsedMilliseconds;
    }

    private void LeaveBusy() => _busy = false;

    /// <summary>看门狗：_busy 被某个早已放弃的流程攥在手里超过 8 秒 → 强制归还。</summary>
    private void ReapStaleBusy(long now)
    {
        if (!_busy) return;
        if (now - _busyAt <= 8000) return;
        RunLog.AppendFly($"stage: stale busy for {now - _busyAt}ms -> reclaimed");
        _busy = false;
        if (_mode == Mode.Switching) ForceRecover();
    }

    // ---------------- 开关 ----------------

    public void SetEnabled(bool on)
    {
        if (on == _enabled) return;
        if (on) { _suspended = false; _ = EnableAsync(); }
        else Disable(animated: true);
    }

    public void Toggle() => SetEnabled(!_enabled);

    /// <summary>真全屏 / 切虚拟桌面时先收起来（窗口全部还原，图层隐藏），回来再重开。</summary>
    public void Suspend()
    {
        if (!_enabled || _suspended) return;
        _suspended = true;
        Disable(animated: false);
        RunLog.AppendFly("stage: suspended");
    }

    public void Resume()
    {
        if (!_enabled || !_suspended) return;
        _suspended = false;
        _ = EnableAsync();
    }

    /// <summary>
    /// 开启。有动画：每扇窗口的代理从它自己现在的位置出发，
    /// 当前前台那一组滑到舞台、其余组滑进左侧卡片列（苹果的行为：开启后台前调度不空屏）。
    /// </summary>
    private async Task EnableAsync()
    {
        // 上一段"关闭动画"还在跑：等它收完再开，否则两层会抢同一个场景
        var swWait = Stopwatch.StartNew();
        while (_busy && swWait.ElapsedMilliseconds < 2000) await Task.Delay(30);
        if (_busy)
        {
            // 等不到就当它烂了（见 ReapStaleBusy），不能一走了之 —— 那样 _enabled 永远起不来
            RunLog.AppendFly("stage: enable waited 2s for busy, reclaiming");
            LeaveBusy();
            if (_mode == Mode.Switching) ForceRecover();
        }
        EnterBusy();
        var epoch = ++_epoch;
        try
        {
            _enabled = true;
            _layout = StageLayout.Compute(_dpi, _wantRight);
            if (_layer == null)
            {
                var l = new StageLayer();
                if (!l.Initialize(_ui, _layout))
                {
                    _enabled = false;
                    return;
                }
                l.Click += OnStageClick;
                l.HoverChanged += OnCardHover;
                l.DodgeEnded += OnDodgeEnded;
                _layer = l;
            }
            _layer.UpdateSide(_layout);
            _layer.SetStackNearHit(_layout.PointerNearStack);

            // macOS 的台前调度不盖桌面：桌面照常可见，只是窗口被收走。所以这里不抓任何背景。
            await DiscoverAsync();
            await EnsureIconsAsync();
            if (epoch != _epoch) return;

            _mode = Mode.Idle;
            if (_wins.Count == 0)
            {
                StartTick();
                RunLog.AppendFly("stage: enabled (no windows)");
                return;
            }

            // 前台那一组留在舞台上，其余组缩进缩略图列。
            // 注意前台组走 fromOverride 路径（窗口留在原位演滑入），所以要清掉 Fresh：
            // Fresh 的"直接落位不演动画"是给新打开的窗口用的，开启时对前台组不适用
            // （开启时前台组已经摆在用户眼前，从原位滑到舞台才对）。
            var fg = Native.GetForegroundWindow();
            var keepGroup = _wins.TryGetValue(fg, out var fw) ? fw.GroupId : 0;
            if (keepGroup == 0)
                keepGroup = _wins.Values.GroupBy(w => w.GroupId).OrderByDescending(g => g.Count()).First().Key;
            var toStage = _wins.Values.Where(w => w.GroupId == keepGroup).ToList();
            var toStack = _wins.Values.Where(w => w.GroupId != keepGroup).ToList();
            foreach (var w in toStage) w.Fresh = false;

            // 此刻所有窗口都还在屏幕上：代理从每扇窗口自己现在的位置出发
            var from = new Dictionary<Win, WRect>();
            foreach (var w in _wins.Values) from[w] = w.RectPx;

            _layer.Show(true, true);
            _layer.AnchorBack();
            await TransitionAsync(toStack, toStage, from, skipCapture: true, delayMs: 0, epoch: epoch);

            StartTick();
            RunLog.AppendFly($"stage: enabled groups={_groups.Count} wins={_wins.Count} " +
                             $"staged={_wins.Values.Count(w => !w.InStack)}");
            _onChanged?.Invoke();
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("stage: enable failed " + ex);
        }
        finally
        {
            // 无条件归还：以前是 `if (epoch == _epoch) _busy = false;`，被 Disable/Suspend 打断
            // （它们会 _epoch++）时 _busy 永远没人清，台前调度就此瘫痪。
            LeaveBusy();
        }
    }

    /// <summary>关闭。animated = true 时先把所有窗口的代理滑回原位再揭开（丝滑收场）。</summary>
    public void Disable(bool animated = true)
    {
        if (!_enabled) return;
        _enabled = false;
        _epoch++;
        _tick?.Stop();
        _pendingGroupId = 0;
        _hoverWin = null;
        _discoverSoon = false;
        if (!animated || _layer == null || _wins.Count == 0)
        {
            _mode = Mode.Off;
            RestoreAllInstantly(keepTextures: false);
            return;
        }
        _ = DisableAnimatedAsync();
    }

    /// <summary>
    /// 关闭动画：每扇窗口的代理从当前位置（舞台矩形 / 卡片槽位）滑回它自己的原始矩形，
    /// 真窗口在代理下面先还原好，最后代理淡出、图层收起。
    /// </summary>
    private async Task DisableAnimatedAsync()
    {
        var epoch = _epoch;
        EnterBusy();
        try
        {
            // 正在跑的交接要先走完，否则它会把我们刚摆正的窗口又挪走
            var sw = Stopwatch.StartNew();
            while (_mode == Mode.Switching && sw.ElapsedMilliseconds < 2500) await Task.Delay(30);

            var layer = _layer;
            if (layer == null) { RestoreAllInstantly(keepTextures: false); return; }

            _mode = Mode.Switching;
            var slots = ComputeSlots();
            var scene = new StageScene();          // 卡片也交给过渡层画：两层不会各画一份
            var i = 0;
            foreach (var w in _wins.Values)
            {
                if (w.TexKey == 0) continue;
                var from = !w.InStack
                    ? w.RectPx
                    : (slots.TryGetValue(w, out var s) ? s : w.RectPx);
                scene.Above.Add(MakeQuad(w, w.AboveQuadId, from, w.OrigPx,
                    delayMs: Math.Min(i++, 7) * 14, alpha: 1, hitTest: false, above: true,
                    fromTilt: !w.InStack ? 0 : 1));
            }
            layer.Show(true, true);
            layer.UpdateScene(scene);
            await layer.WaitForSceneAsync(300);
            if (epoch != _epoch) return;

            // 真窗口全部回原位（此刻都被代理盖着，看不到跳变）
            RestoreAllInstantly(keepTextures: true);

            await WaitSettledAsync(1200);

            // 代理原地淡出，露出已经就位的真窗口
            var fade = new StageScene();
            foreach (var q0 in scene.Above)
            {
                var q = q0;
                q.Alpha = 0;
                fade.Above.Add(q);
            }
            layer.UpdateScene(fade);
            await Task.Delay(220);
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("stage: disable anim failed " + ex.Message);
            RestoreAllInstantly(keepTextures: false);
        }
        finally
        {
            _mode = Mode.Off;
            if (_layer != null)
            {
                _layer.Show(false, false);
                DropAllTextures();
            }
            LeaveBusy();
            _onChanged?.Invoke();
        }
    }

    /// <summary>把所有被我们挪过的窗口放回它原来的位置（不动用户自己最小化的窗口）。</summary>
    private void RestoreAllInstantly(bool keepTextures)
    {
        try
        {
            var v = _layout != null ? _layout.Virtual : new WRect(0, 0,
                Native.GetSystemMetrics(Native.SM_CXVIRTUALSCREEN),
                Native.GetSystemMetrics(Native.SM_CYVIRTUALSCREEN));

            foreach (var w in _wins.Values.ToList())
            {
                try
                {
                    if (Native.IsIconic(w.Hwnd))
                    {
                        // 最小化中的窗口不能 SetWindowPos（会被忽略），但它的"还原落点"停在 placement 里。
                        // 被我们停靠到屏幕外之后又最小化的窗口（Win+D / 程序自己收起），还原落点
                        // 仍是屏幕外 —— 用户点开它界面就"不见了"。这里趁退出把 placement 纠回屏幕内。
                        var pl = new Native.WINDOWPLACEMENT { length = System.Runtime.InteropServices.Marshal.SizeOf<Native.WINDOWPLACEMENT>() };
                        if (Native.GetWindowPlacement(w.Hwnd, ref pl) &&
                            RunningApps.IsUsableRect(w.OrigPx) && w.OrigPx.Right > v.Right - 8)
                        {
                            var o = w.OrigPx;
                            var onScreen = o.Left >= v.Right - 200 ? new WRect(v.Left + 160, v.Top + 160, o.Width, o.Height) : o;
                            pl.rcNormalPosition = new Native.RECT
                            {
                                Left = (int)onScreen.Left, Top = (int)onScreen.Top,
                                Right = (int)(onScreen.Left + onScreen.Width), Bottom = (int)(onScreen.Top + onScreen.Height),
                            };
                            Native.SetWindowPlacement(w.Hwnd, ref pl);
                            RunLog.AppendFly($"stage: fixed iconic restore pos hwnd={w.Hwnd} -> {RunLog.F(onScreen.Left)},{RunLog.F(onScreen.Top)}");
                        }
                        continue;
                    }
                    if (w.Parked || w.MovedByUs)
                        Native.SetWindowPos(w.Hwnd, IntPtr.Zero,
                            (int)w.OrigPx.Left, (int)w.OrigPx.Top,
                            (int)w.OrigPx.Width, (int)w.OrigPx.Height,
                            0x0004 | 0x0010);
                }
                catch { /* 单个窗口还原失败不影响其它 */ }
                finally { EnableTransitions(w.Hwnd); }
            }
        }
        catch { }

        if (!keepTextures && _layer != null) DropAllTextures();
        _groups.Clear();
        _wins.Clear();
        _hoverWin = null;
        _onChanged?.Invoke();
    }

    private void DropAllTextures()
    {
        if (_layer == null) return;
        foreach (var w in _wins.Values)
            if (w.TexKey != 0) _layer.DropTexture(w.TexKey);
        foreach (var key in _iconTex.Values) _layer.DropTexture(key);
        _iconTex.Clear();
    }

    public void Dispose()
    {
        try { Disable(animated: false); } catch { }
        try { _layer?.Dispose(); } catch { }
        _layer = null;
    }

    // ---------------- 外部事件 ----------------

    /// <summary>
    /// 缩略图列换到另一侧（设置页切换左右时调用）。开着时整列卡片弹簧滑到新的一边，
    /// 舞台上的窗口不动（舞台矩形变了也不挪：用户正在用，别打扰；下一次切换窗口时会用新布局）。
    /// </summary>
    public void SetStackSide(bool right)
    {
        if (right == _wantRight) return;
        _wantRight = right;
        _layout = StageLayout.Compute(_dpi, right);
        if (!_enabled || _layer == null) return;
        if (_busy || _mode != Mode.Idle)
        {
            _sideQueued = true;      // 动画忙：Tick 空闲时重放
            return;
        }
        _layer.UpdateSide(_layout);
        _layer.SetStackNearHit(_layout.PointerNearStack);
        PushScene(null);            // 新槽位整列弹簧滑过去
        RunLog.AppendFly($"stage: stack side -> {(right ? "right" : "left")}");
    }

    /// <summary>
    /// 鼠标钩子把指针位置推过来（Dock 的 LL 钩子每次移动都调）。
    /// 拖拽判定在这里做：左键按着 + 指针在缩略图列附近 + 前台窗口不在舞台上 → 整列避让。
    /// </summary>
    public void OnPointer(int x, int y)
    {
        if (!_enabled || _layer == null || _mode == Mode.Off) return;
        _layer.NotifyPointer(x, y);
        if (_layout == null) return;
        try
        {
            var dragging = (Native.GetAsyncKeyState(0x01) & 0x8000) != 0;
            if (dragging && _layout.PointerNearStack(x, y))
                _layer.BeginDodge();                     // 拖着窗口靠近缩略图列：整列提前让开
            // 拖动中窗口矩形一直在变：节流重算"有没有界面压在列上"，让位判定跟得上（钩子线程，只发信号）
            var now = _clock.ElapsedMilliseconds;
            if (now - _coverAt > 80)
            {
                _coverAt = now;
                _ = Task.Run(() => { try { _layer?.SetStackCovered(IsStackCovered()); } catch { } });
            }
        }
        catch { /* 钩子线程上的异常不能往外抛 */ }
    }

    /// <summary>
    /// 有没有别的应用界面压在缩略图列上（窗口被挪到列上 / 最大化 / 全屏）。
    /// 压着就让整列让开，鼠标移到列上再弹回来（见 StageLayer 的避让判定）。
    /// </summary>
    private bool IsStackCovered()
    {
        var l = _layout;
        if (l == null) return false;
        var self = (uint)Environment.ProcessId;
        var minOverlap = 12 * _dpi;      // 擦边不算：至少压进来这么多才算"界面在列上"
        var covered = false;

        Native.EnumWindows((h, _) =>
        {
            try
            {
                if (covered) return false;
                if (!Native.IsWindowVisible(h) || Native.IsIconic(h)) return true;
                Native.GetWindowThreadProcessId(h, out var pid);
                if (pid == 0 || pid == self) return true;          // 自己的图层 / Dock / 顶栏不算
                var ex = Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE).ToInt64();
                if ((ex & Native.WS_EX_TOOLWINDOW) != 0) return true;
                var cls = new System.Text.StringBuilder(64);
                Native.GetClassName(h, cls, 64);
                if (cls.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return true;
                if (Native.DwmGetWindowAttribute(h, Native.DWMWA_CLOAKED, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
                    return true;                                   // 别的虚拟桌面上的窗口
                var r = RunningApps.VisibleRectPx(h);
                if (r == null || !RunningApps.IsUsableRect(r.Value)) return true;
                var v = r.Value;
                var ox = Math.Min(v.Right, l.CardLeft + l.CardWidth) - Math.Max(v.Left, l.CardLeft);
                var oy = Math.Min(v.Bottom, l.ColumnBottom) - Math.Max(v.Top, l.ColumnTop);
                if (ox > minOverlap && oy > minOverlap) covered = true;
            }
            catch { /* 单个窗口取不到矩形不影响其它 */ }
            return true;
        }, IntPtr.Zero);
        return covered;
    }

    private void OnDodgeEnded()
    {
        // 整列滑回后重申一次 z 序：避让期间别的窗口可能压到背景层上面
        try { _layer?.AnchorBack(); } catch { }
    }

    /// <summary>
    /// Dock 图标被点。返回 true = 台前调度接管了（Dock 不要再播还原/最小化动画，
    /// 否则会和舞台交接叠成"两段动画 + 界面闪一下"）。
    /// </summary>
    public bool TryHandleDockClick(string? exePath)
    {
        if (!_enabled || string.IsNullOrEmpty(exePath)) return false;

        var g = _groups.FirstOrDefault(x => string.Equals(x.ExePath, exePath, StringComparison.OrdinalIgnoreCase));
        if (g != null && g.Wins.Count > 0)
        {
            if (_busy || _mode != Mode.Idle) { _pendingGroupId = g.Id; return true; }
            _ = SwitchToGroupAsync(g.Id);
            return true;
        }

        // 没有跟踪到窗口：多半是它被最小化了（最小化窗口不在 _wins 里）。
        // 自己把它还原上舞台 —— 不能让 Dock 去播 genie，那段动画和舞台交接会打架。
        var found = RunningApps.FindWindowsByExe(exePath);
        var target = found.FirstOrDefault(w => !w.Minimized) ?? found.FirstOrDefault();
        if (target == null) return false;      // 真的没窗口：交给 Dock 正常启动（弹跳 + 新窗口由我们接）
        AdoptWindow(target.Hwnd);
        return true;
    }

    /// <summary>
    /// 把一个现有窗口（最小化的 / 没跟踪到的）直接请上舞台，不播任何系统动画。
    /// 先抓一张快照、在缩略图列里占一个槽当出发点（用户要求：还原=从台前调度缩略图里展开，
    /// 不是从 Dock 图标里飞出来），再还原 → DiscoverAsync 会带着 AdoptFrom 走 TransitionAsync。
    /// </summary>
    private void AdoptWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd)) return;
        try
        {
            DisableTransitions(hwnd);
            if (Native.IsIconic(hwnd))
            {
                Native.ShowWindow(hwnd, Native.SW_RESTORE);
                if (Native.IsIconic(hwnd)) Native.RestoreWindow(hwnd);
            }
            // 还原动画的出发点：先按最小化前的矩形在缩略图列里算一个槽（Discover 之后会按真实比例重排，
            // 这里只求一个合理的"从列里出发"的视觉起点），记账交给后续 Transition 用
            try
            {
                var last = RunningApps.GetLastVisibleRect(hwnd, TimeSpan.FromMinutes(60));
                if (last != null && RunningApps.IsUsableRect(last.Value))
                    _adoptFrom[hwnd] = _layout.StackRects(
                        new List<IReadOnlyList<WRect>> { new List<WRect> { new WRect(0, 0, last.Value.Width, last.Value.Height) } })[0][0];
            }
            catch { /* 占位槽算不出来就不给出发点，直接落位 */ }
            RunningApps.Activate(hwnd);
        }
        catch (Exception ex) { RunLog.AppendFly("stage: adopt failed " + ex.Message); }
        // 还原完再把系统过渡还回去（1200ms 足够我们把它摆到舞台上）
        var t = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(1200) };
        t.Tick += (_, _) => { t.Stop(); EnableTransitions(hwnd); };
        t.Start();
        OnWindowAppeared();
    }

    /// <summary>前台窗口变了：属于卡片列里某一组就把它切上舞台（macOS 台前调度的行为）。</summary>
    public void OnForeground(IntPtr hwnd)
    {
        if (!_enabled || hwnd == IntPtr.Zero) return;
        if (_clock.ElapsedMilliseconds < _noAutoSwitchUntil) return;   // 刚最小化：焦点变化不算切组
        if (!_wins.TryGetValue(hwnd, out var w)) return;
        _layer?.AnchorBack();
        if (!w.InStack || Native.IsIconic(hwnd)) return;
        if (_busy || _mode != Mode.Idle) { _pendingGroupId = w.GroupId; return; }
        _ = SwitchToGroupAsync(w.GroupId);
    }

    /// <summary>
    /// 用户点了最小化按钮（点击已被 Dock 拦下）：关系统过渡 → 代理先从窗口原位出发滑进缩略图列，
    /// 等代理真的盖在窗口上（WaitForScene）才补上真正的最小化动作——中间没有"窗口先消失、代理后到"的空窗帧。
    /// </summary>
    public void MinimizeNow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd)) return;
        _noAutoSwitchUntil = _clock.ElapsedMilliseconds + NoAutoSwitchAfterMinimizeMs;
        if (!_wins.TryGetValue(hwnd, out var w))
        {
            Native.MinimizeWindow(hwnd);      // 没跟踪到：动作必须补上，动画交给系统
            return;
        }
        if (w.InStack || Native.IsIconic(hwnd)) { Native.MinimizeWindow(hwnd); return; }
        DisableTransitions(hwnd);             // 系统别播自己的最小化动画：代理来演
        if (_busy || _mode != Mode.Idle)
        {
            w.InStack = true;
            _sceneStale = true;
            Native.MinimizeWindow(hwnd);
            return;
        }
        _ = MinimizeAsync(w);
    }

    /// <summary>最小化的完整交接：抓最新画面 → 代理上屏盖住窗口 → 最小化 → 代理滑进缩略图列 → 提升静态卡。</summary>
    private async Task MinimizeAsync(Win w)
    {
        var layer = _layer;
        if (layer == null) { Native.MinimizeWindow(w.Hwnd); return; }
        var epoch = _epoch;
        _noAutoSwitchUntil = _clock.ElapsedMilliseconds + NoAutoSwitchAfterMinimizeMs;
        _mode = Mode.Switching;
        // 看门狗按 _switchAt 判断"卡死超 4 秒"。这里不刷新的话它拿的还是上一次切换的起点：
        // 最小化动画开跑才 130ms 就被误判超时强拉 force recover（12-06 日志 10:20:37 实录），
        // 场景重建 + 窗口重 Park —— 用户看到的就是"卡一下、图标闪、窗口点不了"。
        _switchAt = _clock.ElapsedMilliseconds;
        _hoverWin = null;
        try
        {
            // 1) 趁窗口还在屏幕上，抓一张最新画面（滑走的代理用它，比开台前时抓的那张新）
            await CaptureAsync(new List<Win> { w });
            if (epoch != _epoch) return;

            // 2) 改标记、算新槽位，代理从窗口原位出发滑进列里
            w.InStack = true;
            var slots = ComputeSlots();
            var scene = BuildScene(slots, skipBack: new List<Win> { w });
            if (slots.TryGetValue(w, out var slot))
                scene.Above.Add(MakeQuad(w, w.AboveQuadId, w.RectPx, slot, 0, alpha: 1, hitTest: false, above: true,
                    tilt: 1, fromTilt: 0));

            layer.Show(true, scene.Above.Count > 0);
            layer.UpdateScene(scene);
            await layer.WaitForSceneAsync(300);  // 代理已经盖在窗口正上方（异步等，不冻 UI 线程）
            if (epoch != _epoch) return;

            // 3) 现在才真正最小化：窗口在代理下面消失，用户看不到空窗
            Native.MinimizeWindow(w.Hwnd);

            // 4) 等代理滑进列里收敛，然后提升成静态卡（和切换组同一条规则）
            await WaitSettledAsync(700);
            if (epoch != _epoch) return;
            layer.UpdateScene(BuildScene(ComputeSlots()));
            layer.Show(true, false);
            EnableTransitions(w.Hwnd);
            _mode = Mode.Idle;
            RunLog.AppendFly($"stage: minimized into stack hwnd={w.Hwnd} cost={_clock.ElapsedMilliseconds - _switchAt}ms");
            _onChanged?.Invoke();
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("stage: minimize failed " + ex.Message);
            if (epoch == _epoch) ForceRecover(); else _mode = Mode.Off;
        }
        finally
        {
            if (epoch != _epoch && _mode == Mode.Switching) _mode = Mode.Off;
        }
    }

    /// <summary>窗口开始最小化：返回 true 表示台前调度接管了（不要再播 genie）。</summary>
    public bool OnMinimize(IntPtr hwnd)
    {
        if (!_enabled || _mode == Mode.Off) return false;
        _noAutoSwitchUntil = _clock.ElapsedMilliseconds + NoAutoSwitchAfterMinimizeMs;
        if (!_wins.TryGetValue(hwnd, out var w)) return false;   // 没跟踪的窗口交给 Dock 正常处理
        if (w.InStack) return true;              // 本来就在卡片列里：没什么可播的
        // 接管就关掉系统过渡：Dock 侧认领如果也压在这扇窗口上，会以为 genie 要播——
        // 由 Dock 收到返回 true 后撤掉认领（见 OnWinEvent）。
        DisableTransitions(hwnd);
        if (_busy || _mode != Mode.Idle)
        {
            w.InStack = true;                    // 动画中：只记账，下一轮 Tick 会把场景补齐
            _sceneStale = true;
            return true;
        }
        _ = TransitionAsync(new List<Win> { w }, new List<Win>());
        return true;
    }

    /// <summary>
    /// 有新的顶层窗口出现（Dock 的 WinEvent 钩子直接推过来，不等 300ms 轮询）。
    /// 从 Dock 打开应用时，这一步决定"新窗口是直接出现在舞台上"还是"先露一下再被挪走"。
    /// </summary>
    public void OnWindowAppeared()
    {
        if (!_enabled || _suspended) return;
        _discoverSoon = true;
        if (_discoverQueued) return;
        _discoverQueued = true;
        try
        {
            _ui.BeginInvoke(new Action(() =>
            {
                _discoverQueued = false;
                if (!_enabled || _busy || _mode != Mode.Idle || !_discoverSoon) return;
                _ = TickAsync();
            }), DispatcherPriority.Background);
        }
        catch { _discoverQueued = false; }
    }

    private void OnCardHover(int quadId)
    {
        if (!_enabled || _layer == null) return;
        var win = quadId == 0 ? null : _wins.Values.FirstOrDefault(w => w.StackQuadId == quadId);
        if (ReferenceEquals(win, _hoverWin)) return;
        _hoverWin = win;
        // 动画中不要抢场景：交接的场景里有正在滑的代理，被这张静态场景顶掉就露了
        if (_mode == Mode.Idle && !_busy) PushScene(null);
    }

    private void OnStageClick(int x, int y)
    {
        if (!_enabled) return;
        // 命中判定用渲染层报上来的"实际显示矩形"（悬停展开、避让中都跟得上），
        // 不再用静态槽位——悬停展开后卡片的可视边比槽位大一圈，静态判定会点空。
        var id = _layer?.HitCardId(x, y) ?? 0;
        if (id == 0) return;
        var win = _wins.Values.FirstOrDefault(w => w.StackQuadId == id);
        if (win == null) return;
        if (_busy || _mode != Mode.Idle) { _pendingGroupId = win.GroupId; return; }
        _ = SwitchToGroupAsync(win.GroupId);
    }

    // ---------------- 发现 / 同步 ----------------

    private async Task<List<Win>> DiscoverAsync()
    {
        _discoverSoon = false;
        var fresh = new List<Win>();
        List<AppWindow> list;
        try { list = await Task.Run(() => RunningApps.Enumerate()); }
        catch { return fresh; }

        foreach (var a in list)
        {
            if (_wins.ContainsKey(a.Hwnd)) continue;
            if (a.Minimized) continue;
            if (Native.IsWindowHigherIntegrity(a.Hwnd)) continue;    // 提权窗口不接管（也搬不动）
            var rect = RunningApps.VisibleRectPx(a.Hwnd) ?? RunningApps.WindowRectPx(a.Hwnd);
            if (rect == null || !RunningApps.IsUsableRect(rect.Value)) continue;

            var g = GetOrCreateGroup(a.ExePath);
            var w = new Win
            {
                Hwnd = a.Hwnd,
                ExePath = a.ExePath,
                GroupId = g.Id,
                SizePx = rect.Value,
                RectPx = rect.Value,
                OrigPx = rect.Value,
                StackQuadId = _nextQuadId++,
                AboveQuadId = _nextQuadId++,
                InStack = true,
                Fresh = true,
            };
            g.Wins.Add(w);
            _wins[a.Hwnd] = w;
            // AdoptWindow 预留的"从缩略图列出发"的占位槽：还原动画用它当起点
            if (_adoptFrom.Remove(a.Hwnd, out var af)) w.AdoptFrom = af;
            fresh.Add(w);
        }

        await CaptureAsync(fresh);

        // 抓不到图的窗口不接管：留在屏幕上，别把它挪走了却没有任何东西代表它
        foreach (var w in fresh.Where(x => x.TexKey == 0).ToList())
        {
            _wins.Remove(w.Hwnd);
            _groups.FirstOrDefault(g => g.Id == w.GroupId)?.Wins.Remove(w);
        }
        fresh.RemoveAll(w => w.TexKey == 0);
        if (fresh.Count > 0) await EnsureIconsAsync();
        return fresh;
    }

    private Group GetOrCreateGroup(string exe)
    {
        var g = _groups.FirstOrDefault(x => string.Equals(x.ExePath, exe, StringComparison.OrdinalIgnoreCase));
        if (g != null) return g;
        g = new Group { Id = _nextGroupId++, ExePath = exe };
        _groups.Add(g);
        return g;
    }

    /// <summary>
    /// 抓窗口快照并上传成代理纹理。
    /// 抓图和上传都放后台线程：上传要持 _gpuLock 建纹理 + UpdateSubresource + GenerateMips，
    /// 以前跑在 UI 线程上，渲染线程（DrawLayer）要同一把锁 —— 两边互相等，
    /// 表现就是"界面卡住不动 + 动画先顿一下"。
    /// </summary>
    private async Task CaptureAsync(List<Win> wins)
    {
        if (_layer == null || wins.Count == 0) return;
        var layer = _layer;
        // 并行抓：多窗口时逐个 DWM 抓图会线性叠加（实测每个 30~80ms），合成一次 ~60ms 省掉这段延迟
        var shots = new (Win W, BitmapSource? Shot, WRect? Rect)[wins.Count];
        await Task.Run(() => Parallel.For(0, wins.Count, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
        {
            var w = wins[i];
            try
            {
                var s = RunningApps.CaptureViaDwm(w.Hwnd, 960);
                if (s != null && RunningApps.IsUnusableShot(s)) s = null;
                shots[i] = (w, s, RunningApps.VisibleRectPx(w.Hwnd));
            }
            catch { shots[i] = (w, null, null); }
        }));

        foreach (var (w, _, rect) in shots)
        {
            if (rect != null && RunningApps.IsUsableRect(rect.Value))
            {
                w.RectPx = rect.Value;
                w.SizePx = rect.Value;
            }
        }

        // 上传也在后台线程做（StageLayer.UploadTexture 内部有 _gpuLock 保护，线程安全）
        var jobs = shots.Where(s => s.Shot != null).Select(s => (s.W, s.Shot!)).ToList();
        if (jobs.Count == 0) return;
        await Task.Run(() =>
        {
            foreach (var (w, shot) in jobs)
            {
                try
                {
                    if (w.TexKey == 0) w.TexKey = _nextTex++;
                    layer.UploadTexture(w.TexKey, shot);
                }
                catch { /* 单张上传失败：这张卡没纹理，不影响其它 */ }
            }
        });
    }

    /// <summary>每个应用抓一张大图标当卡片角标（苹果的缩略图左下角就挂着这个）。</summary>
    private async Task EnsureIconsAsync()
    {
        var layer = _layer;
        if (layer == null) return;
        foreach (var g in _groups.ToList())
        {
            if (string.IsNullOrEmpty(g.ExePath) || _iconTex.ContainsKey(g.ExePath)) continue;
            var key = _nextTex++;
            _iconTex[g.ExePath] = key;
            var exe = g.ExePath;
            System.Windows.Media.ImageSource? img;
            try { img = await Task.Run(() => Shortcuts.IconForPath(exe)); }
            catch { img = null; }
            if (img is not BitmapSource bmp)
            {
                _iconTex.Remove(exe);
                continue;
            }
            try { layer.UploadTexture(key, bmp, mips: true); } catch { /* 角标失败只是少个图标 */ }
        }
    }

    private int IconTexFor(string exe) =>
        !string.IsNullOrEmpty(exe) && _iconTex.TryGetValue(exe, out var key) ? key : 0;

    // ---------------- 切换 ----------------

    private async Task SwitchToGroupAsync(int groupId)
    {
        var g = _groups.FirstOrDefault(x => x.Id == groupId);
        if (g == null) return;
        var toStage = g.Wins.Where(w => w.InStack).ToList();
        if (toStage.Count == 0)
        {
            ActivateTop(g);
            return;
        }
        var toStack = _wins.Values.Where(w => !w.InStack).ToList();
        await TransitionAsync(toStack, toStage);
        // 切过去之后把组里的主窗口带前台：macOS 点缩略图 = 这组变成"正在用"的那组
        ActivateTop(g);
    }

    private static void ActivateTop(Group g)
    {
        var w = g.Wins.FirstOrDefault(x => !Native.IsIconic(x.Hwnd));
        if (w != null) RunningApps.Activate(w.Hwnd);
    }

    /// <summary>
    /// 一次完整的交接：toStack 的窗口滑进左侧卡片列，toStage 的窗口从卡片滑到舞台。
    /// 两组代理在同一次 UpdateScene 里提交，中间没有"旧组已经走了、新组还没来"的帧。
    ///
    /// 12-06e 动画重排（用户："切换动画能否做好点，丝滑点不要有跳跃的感觉"）：
    ///  · 目标组恢复入场动画 —— 代理从它在卡片列里的槽位飞到舞台矩形，途中从"侧身"转成正对，
    ///    飞到位之后才揭示真窗口、代理原地淡出。这是 macOS 的做法，也是"跳跃感"的最大来源：
    ///    12-06d 把入场代理全删了之后，目标组是 SetWindowPos 瞬间落位的，零过渡。
    ///  · 入场代理用快弹簧（omega 40，settle ~230ms），把"代理飞着、真窗口还没上屏"的死区
    ///    压到比 12-06c 的 0.5~1.2s 短一个量级。
    ///  · 代理上屏后不再原地停 90ms（delayMs 90 → 0）：那一停顿本身就是"卡一下再动"。
    ///  · 换层（过渡层 → 背景层）改成两阶段：先让背景层把卡片画出来、过渡层的代理原地留着，
    ///    等背景层真的上屏一帧再撤过渡层。两层是不同 swapchain，Present 不同步，
    ///    一次提交里同时清 A 加 B 会漏一帧空白或重影。
    /// </summary>
    private async Task TransitionAsync(List<Win> toStack, List<Win> toStage,
        Dictionary<Win, WRect>? fromOverride = null, bool skipCapture = false,
        double delayMs = 0, int epoch = -1)
    {
        if (_layer == null || _mode == Mode.Switching) return;
        if (toStack.Count == 0 && toStage.Count == 0) return;
        if (epoch < 0) epoch = _epoch;
        _mode = Mode.Switching;
        _switchAt = _clock.ElapsedMilliseconds;
        _hoverWin = null;
        var layer = _layer;
        long tMark = 0, tCapture = 0, tPark = 0, tSettle = 0, tPaint = 0;
        try
        {
            // 1) 抓图与舞台矩形并行：点击后屏幕完全静止的抓图是切换"慢半拍"的主体（实测 77~333ms），
            //    布局是纯数学，排在抓图后面就是白等（12-06f）。
            var captureTask = skipCapture
                ? Task.CompletedTask
                : CaptureAsync(toStack.Where(w => !Native.IsIconic(w.Hwnd) && !w.Parked).ToList());
            // 2) 目标组的舞台矩形（按窗口自己的尺寸算）—— 先算出来，2b 的 Fresh 摆位马上要用
            var stageRects = _layout.StageRects(toStage.Select(w => w.SizePx).ToList());
            await captureTask;
            if (epoch != _epoch) return;
            tMark = _clock.ElapsedMilliseconds - _switchAt;
            tCapture = tMark;

            // 2b) 刚出现的窗口立刻摆到它的舞台矩形上（赶在它被用户看清之前）。
            //     从 Dock 打开的应用不该"先在应用自己要的位置露一下，再跳到舞台"——
            //     这一句就是"打开时界面闪一下"的直接修复。它们已经在舞台上了，所以不再播入场代理。
            for (var i = 0; i < toStage.Count; i++)
            {
                var w = toStage[i];
                if (!w.Fresh) continue;
                var to = i < stageRects.Count ? stageRects[i] : w.RectPx;
                if (Math.Abs(to.Left - w.RectPx.Left) < 1 && Math.Abs(to.Top - w.RectPx.Top) < 1 &&
                    Math.Abs(to.Width - w.RectPx.Width) < 1 && Math.Abs(to.Height - w.RectPx.Height) < 1) continue;
                RestoreWindowTo(w, to);
            }

            // 3) 旧槽位（toStage 现在还在卡片列里）→ 改标记 → 新槽位
            var oldSlots = ComputeSlots();
            foreach (var w in toStack) w.InStack = true;
            foreach (var w in toStage) w.InStack = false;
            var newSlots = ComputeSlots();

            // 4) 一次提交：Back 只画"没在动"的卡片；Above 画两组正在滑的代理。
            var scene = BuildScene(newSlots, skipBack: toStack);
            var idx = 0;
            foreach (var w in toStack)
            {
                if (w.TexKey == 0) continue;
                var slot = newSlots.TryGetValue(w, out var s) ? s : w.RectPx;
                var from = fromOverride != null && fromOverride.TryGetValue(w, out var fr) ? fr : w.RectPx;
                // tilt=1 / fromTilt=0：从舞台上正对的窗口滑进卡片列，途中慢慢"转过身子"，
                // 到位时角度和静态卡片一致，提升到背景层那一帧不会"啪"一下变斜。
                scene.Above.Add(MakeQuad(w, w.AboveQuadId, from, slot,
                    delayMs + Math.Min(idx++, 6) * 12, alpha: 1, hitTest: false, above: true,
                    tilt: 1, fromTilt: 0));
            }

            // 4b) 入场代理：从卡片列里的槽位飞到舞台矩形，角度从"侧身"转成正对。
            //     只给"原本就在卡片列里"的窗口播：已经在舞台上的同组窗口保持原位不动，
            //     Fresh 的新窗口 2b 已经摆好了 —— 再飞一个代理过来就是叠影。
            var entering = new List<(Win W, WRect To)>();
            for (var i = 0; i < toStage.Count; i++)
            {
                var w = toStage[i];
                if (w.TexKey == 0 || w.Fresh) continue;
                if (!oldSlots.TryGetValue(w, out var from)) continue;      // 原来不在卡片列里：不播
                var to = i < stageRects.Count ? stageRects[i] : w.RectPx;
                entering.Add((w, to));
                // omega 58 ≈ ~170ms 收敛；NeedEnter = 到位即报 EnterDone，第 6 步不等旧组尾巴
                scene.Above.Add(MakeQuad(w, w.AboveQuadId, from, to,
                    delayMs, alpha: 1, hitTest: false, above: true,
                    tilt: 0, fromTilt: 1, omega: 58, needEnter: true));
            }

            layer.Show(true, scene.Above.Count > 0);     // 先显示再提交：渲染线程处理新场景时过渡层必须已经可见
            layer.UpdateScene(scene);
            await layer.WaitForSceneAsync(300);          // 异步等：不冻 UI 线程
            if (epoch != _epoch) return;

            // 5) 代理已经盖住真窗口 → 现在才把真窗口挪走。
            //    toStage 不用挪：它们本来就被停靠在屏幕外（Fresh 的已在 2b 摆上舞台）。
            //    toStack 里的 Fresh（开启时刚发现、或后台新冒出来的别组窗口）必须挪走：
            //    以前的条件是"Fresh 一律不挪"，开启台前调度时所有窗口都是 Fresh，
            //    于是其余组的窗口全部留在屏幕上 —— 这就是"开了台前调度其他软件还在主界面"的根因。
            var toPark = toStack
                .Where(w => !w.Parked && !Native.IsIconic(w.Hwnd))
                .ToList();
            if (toPark.Count > 0)
                await Task.Run(() => Parallel.ForEach(toPark, new ParallelOptions { MaxDegreeOfParallelism = 4 }, w =>
                {
                    try { Park(w); }
                    catch { /* 单个窗口挪动失败不影响其它 */ }
                }));
            if (epoch != _epoch) return;
            tPark = _clock.ElapsedMilliseconds - _switchAt - tMark;
            tMark = _clock.ElapsedMilliseconds - _switchAt;

            // 6) 只等入场代理到位（卡片列→舞台那一段）。旧组滑进卡片列的尾巴不等了：
            //    视线焦点已经在舞台上，列那边的尾巴收没收完根本看不出来 —— 12-06f 之前
            //    这里等全场收敛（settle 实测 335~470ms），是"过程感明显"的最大一段。
            //    没有入场代理（新窗口直入 / 只进列）照旧等收敛，promote 才不会吃掉飞行中的代理。
            if (entering.Count > 0) await WaitEnterDoneAsync(layer, 500);
            else await WaitSettledAsync(500);
            if (epoch != _epoch) return;
            tSettle = _clock.ElapsedMilliseconds - _switchAt - tMark;
            tMark = _clock.ElapsedMilliseconds - _switchAt;

            // 7) 入场代理到位 → 揭示目标真窗口（此刻还被代理盖着，看不到跳变）
            for (var i = 0; i < toStage.Count; i++)
            {
                var w = toStage[i];
                var to = i < stageRects.Count ? stageRects[i] : w.RectPx;
                try { RestoreWindowTo(w, to); }
                catch { /* 单个窗口失败不影响其它 */ }
            }
            tPaint = _clock.ElapsedMilliseconds - _switchAt - tMark;
            tMark = _clock.ElapsedMilliseconds - _switchAt;

            // 7b) 揭示已经完成（用户看到真窗口了），这里只等旧组滑进卡片列的尾巴落定
            //     —— promote 换层时静态卡才冒出来，飞行中的代理没落定就会和它重影一瞬。
            if (entering.Count > 0) await WaitSettledAsync(400);

            // 8) 两阶段换层：
            //    8a) 背景层开始画 toStack 的静态卡片，过渡层的代理原地留着（已收敛，不会动），
            //        入场代理原地淡出。像素完全一样，所以这一帧两层重合也看不出重影。
            var promote = BuildScene(ComputeSlots());
            foreach (var w in toStack)
            {
                if (w.TexKey == 0 || !newSlots.TryGetValue(w, out var s)) continue;
                promote.Above.Add(MakeQuad(w, w.AboveQuadId, s, s,
                    0, alpha: 1, hitTest: false, above: true, tilt: 1, fromTilt: 1));
            }
            foreach (var (w, to) in entering)
            {
                promote.Above.Add(MakeQuad(w, w.AboveQuadId, to, to,
                    0, alpha: 0, hitTest: false, above: true, tilt: 0, fromTilt: 0));
            }
            layer.UpdateScene(promote);
            await layer.WaitForSceneAsync(200);          // 背景层的卡片真的上屏了

            //    8b) 过渡层清空并收起
            layer.UpdateScene(BuildScene(ComputeSlots()));
            await layer.WaitForSceneAsync(200);
            layer.Show(true, false);
            // 代理撤了，系统过渡要还给这批窗口（否则它们以后最大化/还原都没有系统动画）
            foreach (var w in toStack) EnableTransitions(w.Hwnd);
            foreach (var w in toStage) EnableTransitions(w.Hwnd);
            foreach (var w in _wins.Values) w.Fresh = false;

            _mode = Mode.Idle;
            RunLog.AppendFly($"stage: transition done toStack={toStack.Count} toStage={toStage.Count} " +
                             $"enter={entering.Count} cost={_clock.ElapsedMilliseconds - _switchAt}ms " +
                             $"capture={tCapture} park={tPark} settle={tSettle} paint={tPaint} " +
                             $"tail={_clock.ElapsedMilliseconds - _switchAt - tMark}");
            _onChanged?.Invoke();
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("stage: transition failed " + ex);
            if (epoch == _epoch) ForceRecover(); else _mode = Mode.Off;
        }
        finally
        {
            if (epoch != _epoch)
            {
                if (_mode == Mode.Switching) _mode = Mode.Off;
            }
            else if (_mode == Mode.Switching) ForceRecover();
        }
    }

    private async Task WaitSettledAsync(int maxMs)
    {
        var layer = _layer;
        if (layer == null) return;
        await Task.Delay(24);
        if (!layer.IsAnimating) return;
        var tcs = new TaskCompletionSource();
        Action? h = null;
        h = () => { layer.Settled -= h; tcs.TrySetResult(); };
        layer.Settled += h;
        try { await Task.WhenAny(tcs.Task, Task.Delay(maxMs)); }
        finally { layer.Settled -= h; }
    }

    /// <summary>等入场代理（卡片列→舞台）到位：渲染线程在最后一张 NeedEnter 代理收敛时回调一次。</summary>
    private async Task WaitEnterDoneAsync(StageLayer layer, int maxMs)
    {
        var tcs = new TaskCompletionSource();
        Action? h = null;
        h = () => { layer.EnterDone -= h; tcs.TrySetResult(); };
        layer.EnterDone += h;
        try
        {
            // 先挂事件再查标记：查到 false 说明到位事件已经在挂上之前发过了，直接过
            if (!layer.HasPendingEnter) return;
            await Task.WhenAny(tcs.Task, Task.Delay(maxMs));
        }
        finally { layer.EnterDone -= h; }
    }

    /// <summary>等这批真窗口画好内容：连续两次（间隔 40ms）DWM 抓图都"有内容"就算画好。</summary>
    private async Task WaitPaintedAsync(List<IntPtr> hwnds, int maxMs, int hardMs)
    {
        if (hwnds.Count == 0) return;
        var sw = Stopwatch.StartNew();
        var ok = await Task.Run(() =>
        {
            var good = 0;
            while (sw.ElapsedMilliseconds < maxMs)
            {
                var all = true;
                foreach (var h in hwnds)
                {
                    if (Native.IsIconic(h)) { all = false; break; }
                    var s = RunningApps.CaptureViaDwm(h, 192);
                    if (s == null || RunningApps.IsUnusableShot(s)) { all = false; break; }
                }
                if (all) { if (++good >= 2) return true; }
                else good = 0;
                Thread.Sleep(40);
            }
            return false;
        });
        if (!ok)
        {
            // 没等到：再顶一会儿才撤代理（探针实测慢重绘的应用最多黑 284ms）
            RunLog.AppendFly($"stage: paint-wait timeout after {sw.ElapsedMilliseconds}ms, holding proxy");
            var rest = hardMs - (int)sw.ElapsedMilliseconds;
            if (rest > 0) await Task.Delay(Math.Min(rest, 260));
        }
    }

    /// <summary>交接卡死的兜底：按标记把窗口状态摆正，图层恢复成静态。</summary>
    private void ForceRecover()
    {
        RunLog.AppendFly("stage: force recover");
        if (!_enabled)
        {
            _mode = Mode.Off;
            RestoreAllInstantly(keepTextures: false);
            return;
        }
        try
        {
            foreach (var w in _wins.Values.ToList())
            {
                if (w.InStack && !w.Parked && !Native.IsIconic(w.Hwnd) && w.TexKey != 0) Park(w);
                else if (!w.InStack && (w.Parked || Native.IsIconic(w.Hwnd))) RestoreWindowTo(w, w.RectPx);
                EnableTransitions(w.Hwnd);
            }
            if (_layer != null)
            {
                _layer.UpdateScene(BuildScene(ComputeSlots()));
                _layer.Show(true, false);
            }
        }
        catch (Exception ex) { RunLog.AppendFly("stage: recover failed " + ex.Message); }
        _mode = Mode.Idle;
    }

    // ---------------- 场景构建 ----------------

    private Dictionary<Win, WRect> ComputeSlots()
    {
        var result = new Dictionary<Win, WRect>();
        var groups = _groups.Where(g => g.Wins.Any(w => w.InStack && w.TexKey != 0)).ToList();
        if (groups.Count == 0) return result;
        var input = groups
            .Select(g => (IReadOnlyList<WRect>)g.Wins.Where(w => w.InStack && w.TexKey != 0)
                .Select(w => new WRect(0, 0, w.SizePx.Width, w.SizePx.Height)).ToList())
            .ToList();
        var rects = _layout.StackRects(input);
        for (var gi = 0; gi < groups.Count && gi < rects.Count; gi++)
        {
            var ws = groups[gi].Wins.Where(w => w.InStack && w.TexKey != 0).ToList();
            for (var i = 0; i < ws.Count && i < rects[gi].Count; i++)
                result[ws[i]] = rects[gi][i];
        }
        return result;
    }

    private StageScene BuildScene(Dictionary<Win, WRect>? slots, IEnumerable<Win>? skipBack = null)
    {
        // macOS 的台前调度不盖桌面：背景层只画左侧卡片列，桌面照常透出来。
        var scene = new StageScene { BackdropTexKey = 0 };
        slots ??= ComputeSlots();
        var skip = skipBack != null ? new HashSet<Win>(skipBack) : null;
        var z = 0;
        foreach (var kv in slots)
        {
            if (skip != null && skip.Contains(kv.Key)) continue;
            var w = kv.Key;
            var r = kv.Value;
            var hovered = ReferenceEquals(_hoverWin, w) && _mode == Mode.Idle && !_busy;
            var q = new StageQuad
            {
                Id = w.StackQuadId,
                TexKey = w.TexKey,
                X = r.Left, Y = r.Top, W = r.Width, H = r.Height,
                Alpha = 1, FromAlpha = 1,
                RadiusPx = 10 * _layout.Dpi,
                ShadowPx = 20 * _layout.Dpi,
                ShadowAlpha = 0.34,
                Z = hovered ? 10000 : z++,
                Tilt = 1,                    // 缩略图卡片带 macOS 那种"侧身"透视
                HitTest = true,
                IconTexKey = IconTexFor(w.ExePath),
                IconRatio = StageLayout.BadgeRatio,
                IconRadiusRatio = StageLayout.BadgeRadiusRatio,
            };
            scene.Back.Add(q);
        }
        return scene;
    }

    /// <summary>过渡层里的一张代理：从 from 滑到 to。tilt = 到位后的透视角（进卡片列 1，上舞台 0）。
    /// fromTilt = 出发时的透视角（舞台上的窗口是 0，卡片列里的是 1）—— 代理在飞行途中慢慢
    /// "转过身子"，到位时角度和静态卡一致，落地不会"啪"一下变斜。
    /// omega = 这一张的弹簧速度（入场代理用更快的弹簧，把"点不了真窗口"的死区压到最短）。
    /// 飞行中的代理不带应用角标（IconTexKey=0）：角标只在停稳的静态卡上出现。
    /// 12-06 用户反馈"切换动画带上图标，动画一完图标突然消失会闪一下"——代理撤掉时角标跟着消失就是那个闪。</summary>
    private StageQuad MakeQuad(Win w, int id, WRect from, WRect to, double delayMs,
        double alpha, bool hitTest, bool above, double tilt = 0, double fromTilt = 0, double omega = 0,
        bool needEnter = false)
    {
        return new StageQuad
        {
            Id = id,
            TexKey = w.TexKey,
            NeedEnter = needEnter,
            X = to.Left, Y = to.Top, W = to.Width, H = to.Height,
            HasFrom = true,
            FromX = from.Left, FromY = from.Top, FromW = from.Width, FromH = from.Height,
            Alpha = alpha, FromAlpha = 1,
            DelayMs = delayMs,
            Tilt = tilt,
            HasFromTilt = true,
            FromTilt = fromTilt,
            Omega = omega,
            RadiusPx = 10 * _layout.Dpi,
            ShadowPx = 20 * _layout.Dpi,
            ShadowAlpha = 0.34,
            Z = 0,
            HitTest = hitTest,
            IconTexKey = 0,
        };
    }

    private void PushScene(StageScene? scene)
    {
        if (_layer == null) return;
        _layer.UpdateScene(scene ?? BuildScene(null));
    }

    // ---------------- 窗口操作 ----------------

    /// <summary>
    /// 把窗口挪到屏幕外面（不是最小化）。
    /// macOS 台前调度就是这么做的：窗口还"活着"，只是不在视野里 ——
    /// 切回来时不用还原，也就不会有系统的还原动画和"还原后内容错乱"那 1 秒。
    /// </summary>
    private void Park(Win w)
    {
        if (Native.IsIconic(w.Hwnd)) return;
        var v = _layout.Virtual;
        if (Native.IsZoomed(w.Hwnd))
        {
            DisableTransitions(w.Hwnd);
            Native.ShowWindow(w.Hwnd, Native.SW_RESTORE);
        }
        Native.SetWindowPos(w.Hwnd, IntPtr.Zero,
            (int)(v.Right + 60), (int)w.RectPx.Top,
            (int)w.SizePx.Width, (int)w.SizePx.Height,
            0x0004 | 0x0010);           // SWP_NOZORDER | SWP_NOACTIVATE
        w.Parked = true;
        w.MovedByUs = true;
    }

    private void RestoreWindowTo(Win w, WRect r)
    {
        DisableTransitions(w.Hwnd);      // 还原时别让系统播自己的动画（代理已经演完了）
        if (Native.IsZoomed(w.Hwnd)) Native.ShowWindow(w.Hwnd, Native.SW_RESTORE);
        if (Native.IsIconic(w.Hwnd))
        {
            Native.ShowWindow(w.Hwnd, Native.SW_RESTORE);
            if (Native.IsIconic(w.Hwnd)) Native.RestoreWindow(w.Hwnd);
        }
        Native.SetWindowPos(w.Hwnd, IntPtr.Zero,
            (int)r.Left, (int)r.Top, (int)r.Width, (int)r.Height,
            0x0004 | 0x0010);           // SWP_NOZORDER | SWP_NOACTIVATE
        w.RectPx = r;
        w.MovedByUs = true;
        w.Parked = false;
    }

    private static void DisableTransitions(IntPtr hwnd)
    {
        var one = 1;
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_TRANSITIONS_FORCEDISABLED, ref one, sizeof(int));
    }

    private static void EnableTransitions(IntPtr hwnd)
    {
        var zero = 0;
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_TRANSITIONS_FORCEDISABLED, ref zero, sizeof(int));
    }

    // ---------------- 兜底轮询 ----------------

    private void StartTick()
    {
        if (_tick != null) { _tick.Start(); return; }
        _tick = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        _tick.Tick += (_, _) => Tick();
        _tick.Start();
    }

    private void Tick()
    {
        if (!_enabled || _layer == null) return;
        // z 序重申：别的窗口被插到背景层下面时才需要重锚，平时 2 秒一次就够
        var now = _clock.ElapsedMilliseconds;
        if (now - _anchorAt > 2000) { _anchorAt = now; _layer.AnchorBack(); }

        // 缩略图列上有没有别的应用界面压着（窗口挪过来 / 最大化 / 全屏）：
        // 压着就让位，鼠标移到列上再弹回来。枚举窗口放后台线程，别占 UI 线程。
        var layer = _layer;
        _ = Task.Run(() => { try { layer.SetStackCovered(IsStackCovered()); } catch { } });

        // 忙标记自愈：某个早已放弃的流程把 _busy 攥在手里不放（历史上真出过），收回来
        ReapStaleBusy(now);

        if (_mode == Mode.Switching)
        {
            if (now - _switchAt > 4000) ForceRecover();
            return;
        }
        if (_busy || _mode != Mode.Idle) return;
        _ = TickAsync();
    }

    private async Task TickAsync()
    {
        if (_busy || _mode != Mode.Idle) return;
        EnterBusy();
        try
        {
            // 清掉已经关掉的窗口
            var dead = _wins.Values.Where(w => !Native.IsWindow(w.Hwnd)).ToList();
            if (dead.Count > 0)
            {
                foreach (var w in dead)
                {
                    _wins.Remove(w.Hwnd);
                    _groups.FirstOrDefault(g => g.Id == w.GroupId)?.Wins.Remove(w);
                    if (w.TexKey != 0) _layer?.DropTexture(w.TexKey);
                }
                _groups.RemoveAll(g => g.Wins.Count == 0);
                PushScene(null);
            }

            var fresh = await DiscoverAsync();
            if (fresh.Count > 0)
            {
                if (_pendingGroupId != 0)
                {
                    // 切换已经在排队：新窗口直接并入目标组，一次交接完成
                    var id = _pendingGroupId;
                    _pendingGroupId = 0;
                    await SwitchToGroupAsync(id);
                }
                else await SyncFreshAsync(fresh);
            }
            else if (_sceneStale)
            {
                _sceneStale = false;
                PushScene(null);
            }
            else if (_pendingGroupId != 0)
            {
                var id = _pendingGroupId;
                _pendingGroupId = 0;
                await SwitchToGroupAsync(id);
            }
            if (_sideQueued)
            {
                _sideQueued = false;
                _layer?.UpdateSide(_layout);
                if (_layer != null && _layout != null) _layer.SetStackNearHit(_layout.PointerNearStack);
                PushScene(null);
            }
        }
        catch (Exception ex) { RunLog.AppendFly("stage: tick failed " + ex.Message); }
        finally { LeaveBusy(); }
    }

    /// <summary>
    /// 新出现的窗口：它那一组直接上舞台（macOS：从 Dock 打开的应用占住舞台），其余组让位进卡片列。
    /// 新窗口自己不演"卡片→舞台"那段：它就是从这里出现的，直接落到舞台矩形里最像"应用打开了"。
    /// </summary>
    private async Task SyncFreshAsync(List<Win> fresh)
    {
        var fg = Native.GetForegroundWindow();
        Win? fgWin = fresh.FirstOrDefault(w => w.Hwnd == fg);
        if (fgWin == null && fg != IntPtr.Zero && _wins.TryGetValue(fg, out var f)) fgWin = f;
        var target = fgWin ?? fresh[0];

        var toStage = _groups.FirstOrDefault(g => g.Id == target.GroupId)?.Wins.ToList() ?? new List<Win>();
        if (!toStage.Contains(target)) toStage.Add(target);
        // 同组里已经在舞台上的窗口保持原位（只是重新排版）
        var toStack = _wins.Values.Where(w => w.GroupId != target.GroupId && !w.InStack).ToList();

        await TransitionAsync(toStack, toStage);
    }
}
