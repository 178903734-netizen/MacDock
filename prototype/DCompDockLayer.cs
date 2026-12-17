using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DXGI;
using Vortice.Mathematics;
using WRect = System.Windows.Rect;

namespace MacDockPrototype;

// ---------------- 场景与状态的数据契约 ----------------

/// <summary>一个 Dock 图标的静态描述（UI 线程在结构变化时整体推给渲染层）。</summary>
internal struct DockSceneItem
{
    public int Key;               // 稳定 id（DockWindow 分配；>=1000 的纹理跟随图标生命周期）
    public double BaseCenterPx;   // 静止时图标中心（宿主窗口物理像素）
    public bool IsTrash;
    public bool IsDesktop;
    public bool Running;          // 运行指示点
    public int IconTexKey;        // 图标纹理（废纸篓填 -1：它拆成桶身/盖/涟漪三件）
    public int Badge;             // <=0 不显示角标
    public int BadgeTexKey;
    public double BadgeTexW;      // 角标位图的像素宽（宽随文字变化，高固定 18 DIP）
}

/// <summary>一次完整的 Dock 布局快照（不可变；UI 线程构建，渲染线程整份读取）。</summary>
internal sealed class DockScene
{
    public double Dpi = 1;
    public double IconSizePx, SlotPx, GapPx;
    public double PeakScale = 1.62;
    public double InfluencePx;
    public int BarLeftPx, BarRightPx;       // 静止时底座左右边界（设备像素对齐）
    public double BarTopPx, BarHeightPx, BarCapPx, BarPadPx;
    public bool BarImageMode;
    public int BarLeftTexKey, BarMidTexKey, BarRightTexKey, BarImageTexKey, DotTexKey;
    public DockSceneItem[] Items = Array.Empty<DockSceneItem>();
}

/// <summary>渲染线程每帧发布的"当前值"（HitIndex / 气泡 / 替身落点都读它）。</summary>
internal sealed class DockRenderState
{
    public double Hover;      // 放大量 0..1（单写多读；volatile 不支持 double，读方容许旧值）
    public double CursorX;    // 平滑光标（窗口 px）
    public bool Moving;       // 波浪/拖拽/动画 是否在动（瞬态信号，读到旧值只影响"要不要补一帧"）
    public double[] Offsets = Array.Empty<double>();   // 发布的是上一帧写完的整份（双缓冲，无撕裂）
    public double[] Scales = Array.Empty<double>();
}

// ---------------- 渲染层本体 ----------------

/// <summary>
/// Dock 主窗口的 GPU 渲染层（根治波浪卡顿）。
///
/// 背景：Dock 原来是 AllowsTransparency=true 的分层窗口，WPF 对它强制 CPU 软件渲染 +
/// UpdateLayeredWindow 提交，4K 屏上悬停只有 33~54fps、慢帧中位 32ms（fps.log/fly.log 实测）。
/// 这一层复用 DCompFlyLayer 已验证的路线：WS_EX_NOREDIRECTIONBITMAP 隐藏窗口 +
/// CreateSwapChainForComposition + 专用渲染线程 Present(1) 锁垂直同步，图标/底座全部 GPU 合成。
///
/// 分工：WPF 窗口保留为**纯输入宿主**（内容清空，不再有渲染回调，软件渲染成本归零）；
/// 本层负责全部像素 —— 波浪放大、弹跳、淡入淡出、拖拽推挤、废纸篓动画、角标弹出，
/// 并每帧发布 DockRenderState 供 UI 侧 HitIndex/气泡/预览/替身落点使用。
/// 渲染线程空闲（波浪收敛、无动画、无光标）时挂起等待，被鼠标/场景/动画事件唤醒。
/// </summary>
internal sealed partial class DCompDockLayer : IDisposable
{
    private const string Hlsl = @"
struct VSIn  { float2 pos : POSITION; float2 uv : TEXCOORD0; float a : TEXCOORD1; };
struct VSOut { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; float a : TEXCOORD1; };

VSOut VSMain(VSIn i)
{
    VSOut o;
    o.pos = float4(i.pos, 0.0f, 1.0f);
    o.uv  = i.uv;
    o.a   = i.a;
    return o;
}

Texture2D    tex0  : register(t0);
SamplerState samp0 : register(s0);

float4 PSMain(VSOut i) : SV_Target
{
    return tex0.Sample(samp0, i.uv) * i.a;
}

// Only the desktop stack uses this filter. Average the premultiplied colors
// over a screen pixel, including the transparent margin of each tilted card.
float4 PSDesktop(VSOut i) : SV_Target
{
    float2 dx = ddx(i.uv) * 0.25;
    float2 dy = ddy(i.uv) * 0.25;
    float4 sum = 0;
    [unroll] for (int y = 0; y < 4; ++y)
        [unroll] for (int x = 0; x < 4; ++x)
            sum += tex0.SampleLevel(samp0, i.uv + (x - 1.5) * dx + (y - 1.5) * dy, 0);
    return sum * (i.a / 16.0);
}
";

    [StructLayout(LayoutKind.Sequential)]
    private struct Vertex
    {
        public Vector2 Pos;
        public Vector2 Uv;
        public float Alpha;
    }

    private sealed class TexEntry
    {
        public ID3D11Texture2D? Tex;
        public ID3D11ShaderResourceView? Srv;
        public int W, H;
    }

    /// <summary>每个图标的运行期动画状态（按 Key 索引，结构重建后仍可续用）。</summary>
    private sealed class ItemRuntime
    {
        public double DesktopFan, DesktopVelocity;
        // 淡入淡出
        public double FadeFrom = 1, FadeTo = 1, FadeStart = -1, FadeDur;
        public bool FadeEase;
        public Action? FadeDone;
        public bool FadeActive => FadeStart >= 0;
        /// <summary>淡出到 0 之后保持不可见（直到场景重建把它撤掉），防止"闪回来一帧"。</summary>
        public bool FadedOut;

        // 附加缩放（退出脉冲 / 拖出移除），锚点 = 图标底边中点，两段衔接
        public double S1From = 1, S1To = 1, S1Start = -1, S1Dur;
        public double S2From = 1, S2To = 1, S2Start = -1, S2Dur;
        public bool S2Ease;
        public Action? ScaleDone;
        public bool ScaleActive => S1Start >= 0 || S2Start >= 0;

        // 弹跳（启动 forever / 提醒有限轮数）
        public double BounceStart = -1;
        public bool BounceForever;
        public int BounceHops, BounceRounds;
        public double BounceGapMs, BounceHopMs = 260, BounceApexMs = 115, BounceEndMs = 250, BounceLiftPx;
        public bool BounceActive => BounceStart >= 0;

        // 桌面切换收拢：往底座中心缩没 + 淡出（ease-in-out，起收都缓）
        public double CollapseTo = double.NaN;
        public double CollapseStart = -1;
        public const double CollapseDurMs = 340;
        public Action? CollapseDone;
        public bool CollapseActive => CollapseStart >= 0;

        // 拖拽让位弹簧
        public double DragShift, DragShiftVel;

        // 松手归位（旧位置 → 新槽位，200ms ease-out）
        public double SettleFrom = double.NaN, SettleStart = -1;
        /// <summary>松手瞬间被拖图标的上浮量(px，负=向上) / 放大倍数：和 SettleFrom 一起收回去，别瞬间弹回。</summary>
        public double SettleLift, SettleScale = 1;
        public const double SettleDurMs = 200;
        public bool SettleActive => !double.IsNaN(SettleFrom);

        // 角标弹一下
        public double PopStart = -1;
        public bool PopActive => PopStart >= 0;

        public int LastBadge = -1;

        public bool HasAnyAnim() => FadeActive || ScaleActive || BounceActive || SettleActive || PopActive || CollapseActive;
    }

    // ---- 拖拽输入（UI 线程写，渲染线程读）----
    // 和场景共用 _sceneLock：松手时"关拖拽态"必须和"换新场景"在同一个临界区里完成，
    // 否则渲染线程会抢出一帧「拖拽已关、场景还是旧的」—— 那一帧里让位偏移全部归零，
    // 图标瞬间弹回原槽再滑出来，就是用户看到的"松手闪跳一下"。
    private bool _dragActive;
    private double _dragX;
    private bool _dragOut;
    private int _dragIndex = -1;

    // ---- 松手原子提交（UI 线程写，渲染线程读）----
    private bool _dropArmed;
    private int _dropIndex = -1;
    private double _dropX, _dropLift, _dropScale = 1;

    // ---- 废纸篓动画（UI 触发写、渲染线程读，共用 _trashLock）----
    private readonly object _trashLock = new();
    private double _lidAngle;                     // 当前盖角
    private double _lidFrom, _lidTo, _lidStart = -1, _lidDur;
    private bool _lidEaseInOut;
    private double _dropStart = -1;
    private bool _dropOk;

    // ---- 波浪状态（渲染线程私有）----
    private double _hover, _hoverVel;
    private double _cursorX, _cursorVel;
    private bool _hoverActive;
    private bool _wasMoving;
    private bool _loggedLiveCursor;

    /// <summary>
    /// 光标跟随的临界阻尼弹簧频率（rad/s）。
    /// 原来是一阶指数滤波（τ=18ms）：只能滤抖动，匀速滞后 τ。但输入是 WPF MouseMove 推来的阶梯
    /// （实测悬停时只有 ~12 次/秒），阶梯进一阶滤波 = 一帧跳十几 px、然后连着 4 帧几乎不动，肉眼就是"一顿一顿"。
    /// 换成二阶弹簧后两次采样之间也在持续运动（速度不为零），阶梯进、连续曲线出。
    /// ω=90：匀速滞后 2/ω≈22ms（和原来 18ms 同一量级，不发木），阶跃 90% 约 43ms。
    /// </summary>
    private const double CursorOmega = 90;

    // ---- 帧统计（fps.log / fly.log，格式与旧版一致便于对比）----
    private int _fpsFrames;
    private double _fpsMark, _fpsLast, _costSum, _dtMax;
    private int _hitchCount, _gc0Mark;
    private long _errAt;
    // 上一帧的耗时拆分：hitch 的 gap 是"上一帧到这一帧"的间隔，
    // 所以归因必须看上一帧自己的耗时，原来记这一帧的 costMs 是错位一帧的。
    private double _prevFrameMs, _prevLockMs, _prevDrawMs;
    private bool _prevDrew;
    private volatile string _diag = "tip=null preview=null";

    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private IntPtr _hwnd;
    private IntPtr _hostHwnd;
    private System.Windows.Threading.Dispatcher? _ui;
    private ID3D11Device _device = null!;
    private ID3D11DeviceContext _context = null!;
    private IDXGISwapChain1 _swapChain = null!;
    private IDCompositionDevice _dcomp = null!;
    private IDCompositionVisual _visual = null!;
    private IDCompositionTarget _target = null!;
    private ID3D11VertexShader _vs = null!;
    private ID3D11PixelShader _ps = null!;
    private ID3D11PixelShader _desktopPs = null!;
    private ID3D11Buffer _vb = null!;
    private ID3D11SamplerState _sampler = null!;
    private ID3D11BlendState _blend = null!;
    private ID3D11RasterizerState _raster = null!;
    private ID3D11InputLayout _layout = null!;
    private ID3D11Texture2D? _backBuffer;
    private ID3D11RenderTargetView? _backRtv;
    private int _scW, _scH;
    private bool _loggedPresentFailure;

    // 组装图标顶点时会在 GPU 锁外查询纹理，桌面内容刷新可能同时新增或移除纹理。
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, TexEntry> _textures = new();
    private readonly object _gpuLock = new();
    private readonly object _sceneLock = new();
    private DockScene _scene = new();
    private volatile bool _sceneDirty = true;

    private double? _mouseX;      // 窗口 px；null = 不在 Dock 上
    private double? _pinX;
    private int _mouseUpdates;    // 诊断：上一秒里 SetMouse 被调用的次数（fps.log 行里带一眼，分辨"宿主没发 MouseMove"还是"渲染层没吃到"）
    private volatile int _watchdogFixes;
    private volatile bool _stopRequested;
    private volatile bool _forceDirty = true;
    private readonly AutoResetEvent _wake = new(false);
    private Thread? _thread;
    private bool _shown;
    private int _winX, _winY, _winW, _winH;
    private bool _hostVisible = true;
    private long _zAssertAt;

    private readonly Dictionary<int, ItemRuntime> _runtime = new();
    // 松手归位：换场景前抓一份"当前视觉中心"，换完从那里滑到新槽位
    private Dictionary<int, double>? _settleCapture;
    private bool _settleArmed;

    private const int MaxQuads = 256;
    private const int VertCapacity = MaxQuads * 6;
    private readonly Vertex[] _verts = new Vertex[VertCapacity];
    private readonly int[] _quadTex = new int[MaxQuads];
    private int _vertCount;

    // Offsets/Scales 双缓冲：UI 读到的一定是上一帧写完的整份，绝不会看到写一半的 double
    private double[] _offA = [], _offB = [], _sclA = [], _sclB = [];

    /// <summary>渲染线程每帧发布；UI 线程只读。</summary>
    public DockRenderState State { get; } = new();

    public IntPtr Hwnd => _hwnd;

    /// <summary>UI 侧渲染循环守护的累计纠正数，随 fps.log 一起落盘。</summary>
    public int WatchdogFixes { set => _watchdogFixes = value; }

    /// <summary>慢帧归因用的附加字段（tip/preview 状态，UI 变化时才更新，避免每帧字符串分配）。</summary>
    public void SetDiag(string diag) => _diag = diag;

    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);

    // ---------------- 生命周期 ----------------

    public bool Initialize(IntPtr hostHwnd, System.Windows.Threading.Dispatcher ui)
    {
        try
        {
            _hostHwnd = hostHwnd;
            _ui = ui;
            CreateWindow();
            if (_hwnd == IntPtr.Zero) return false;
            CreateDevice();
            CreatePipeline();
            BindComposition();
            SyncWindowToHost(force: true);
            _thread = new Thread(RenderLoop)
            {
                IsBackground = true,
                Name = "dcomp-dock-render",
                Priority = ThreadPriority.AboveNormal,
            };
            _thread.Start();
            RunLog.AppendFly($"docklayer: ready hostRect={_winW}x{_winH}@{_winX},{_winY}");
            return true;
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"docklayer init failed: {ex}");
            Dispose();
            return false;
        }
    }

    private Native.WndProcDelegate? _wndProc;

    private void CreateWindow()
    {
        const int WS_POPUP = unchecked((int)0x80000000);
        const int WS_EX_NOREDIRECTIONBITMAP = 0x00200000;
        const int WS_EX_TOPMOST = 0x00000008;
        const int WS_EX_TRANSPARENT = 0x00000020;
        const int WS_EX_NOACTIVATE = 0x08000000;
        const int WS_EX_TOOLWINDOW = 0x00000080;

        var className = "MacDockDCompDock_" + Environment.ProcessId;
        var hInst = Native.GetModuleHandleW(null);

        _wndProc = OnWndProc;
        var wc = new Native.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<Native.WNDCLASSEXW>(),
            style = 0,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = hInst,
            hbrBackground = IntPtr.Zero,
            lpszClassName = className,
        };
        if (Native.RegisterClassExW(ref wc) == 0)
            RunLog.AppendFly($"docklayer: RegisterClassEx failed err={Marshal.GetLastWin32Error()}");

        _hwnd = Native.CreateWindowExW(
            WS_EX_NOREDIRECTIONBITMAP | WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW,
            className, "", WS_POPUP, 0, 0, _winW > 0 ? _winW : 64, _winH > 0 ? _winH : 96,
            IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero)
        {
            RunLog.AppendFly($"docklayer: CreateWindowEx failed err={Marshal.GetLastWin32Error()}");
            return;
        }
        // 点击穿透：WS_EX_TRANSPARENT + HTTRANSPARENT 只对同线程窗口可靠——输入宿主就是本进程同线程的，成立。
        try { VirtualDesktop.RegisterHandle(_hwnd); } catch { /* 跟随失败不影响显示 */ }
    }

    private IntPtr OnWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == 0x0084 /* WM_NCHITTEST */) return new IntPtr(-1);
        return Native.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void CreateDevice()
    {
        D3D11.D3D11CreateDevice(
            null,
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport,
            new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 },
            out _device,
            out _context).CheckError();
    }

    private void CreatePipeline()
    {
        var vsBlob = Compiler.Compile(Hlsl, "VSMain", "dockVS", "vs_4_0");
        var psBlob = Compiler.Compile(Hlsl, "PSMain", "dockPS", "ps_4_0");
        _vs = _device.CreateVertexShader(vsBlob.Span);
        _ps = _device.CreatePixelShader(psBlob.Span);
        var desktopBlob = Compiler.Compile(Hlsl, "PSDesktop", "dockDesktopPS", "ps_4_0");
        _desktopPs = _device.CreatePixelShader(desktopBlob.Span);
        _layout = _device.CreateInputLayout(new[]
        {
            new InputElementDescription("POSITION", 0, Format.R32G32_Float, 0, 0),
            new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float, 8, 0),
            new InputElementDescription("TEXCOORD", 1, Format.R32_Float, 16, 0),
        }, vsBlob.Span);
        _vb = _device.CreateBuffer(new BufferDescription(
            (uint)(VertCapacity * Marshal.SizeOf<Vertex>()), BindFlags.VertexBuffer, ResourceUsage.Dynamic,
            CpuAccessFlags.Write));
        _sampler = _device.CreateSamplerState(new SamplerDescription
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            ComparisonFunc = ComparisonFunction.Never,
        });
        _blend = _device.CreateBlendState(CreatePremultipliedBlend());
        _raster = _device.CreateRasterizerState(new RasterizerDescription(CullMode.None, FillMode.Solid));

        using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
        _dcomp = DComp.DCompositionCreateDevice<IDCompositionDevice>(dxgiDevice);
        _dcomp.CreateTargetForHwnd(_hwnd, true, out _target).CheckError();
        _visual = _dcomp.CreateVisual();
    }

    private static BlendDescription CreatePremultipliedBlend()
    {
        var desc = BlendDescription.AlphaBlend;
        desc.RenderTarget[0].SourceBlend = Blend.One;
        desc.RenderTarget[0].DestinationBlend = Blend.InverseSourceAlpha;
        desc.RenderTarget[0].SourceBlendAlpha = Blend.One;
        desc.RenderTarget[0].DestinationBlendAlpha = Blend.InverseSourceAlpha;
        return desc;
    }

    private void BindComposition()
    {
        using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        using var factory = adapter.GetParent<IDXGIFactory2>();
        var w = (uint)Math.Max(16, _winW);
        var h = (uint)Math.Max(16, _winH);
        var desc = new SwapChainDescription1
        {
            Width = w,
            Height = h,
            Format = Format.B8G8R8A8_UNorm,
            Stereo = false,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput,
            BufferCount = 2,
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipSequential,
            AlphaMode = AlphaMode.Premultiplied,
            Flags = SwapChainFlags.None,
        };
        _swapChain = factory.CreateSwapChainForComposition(_device, desc);
        _scW = (int)w;
        _scH = (int)h;
        _visual.SetContent(_swapChain);
        _target.SetRoot(_visual);
        _dcomp.Commit();
    }

    // ---------------- 窗口跟随 ----------------

    /// <summary>把渲染层窗口贴到输入宿主的位置/尺寸上（宿主滑动时每帧跟随，z 序插在宿主正上方）。</summary>
    private void SyncWindowToHost(bool force)
    {
        if (_hwnd == IntPtr.Zero) return;
        if (!Native.GetWindowRect(_hostHwnd, out var r)) return;
        var visible = IsWindowVisible(_hostHwnd);
        var x = r.Left; var y = r.Top;
        var w = r.Right - r.Left; var h = r.Bottom - r.Top;
        if (w <= 0 || h <= 0) { visible = false; w = Math.Max(16, w); h = Math.Max(16, h); }

        if (visible != _hostVisible)
        {
            _hostVisible = visible;
            if (visible) Native.ShowWindow(_hwnd, Native.SW_SHOWNA);
            else Native.ShowWindow(_hwnd, Native.SW_HIDE);
            _forceDirty = true;
        }
        if (!visible) return;

        if (force || x != _winX || y != _winY || w != _winW || h != _winH)
        {
            _winX = x; _winY = y; _winW = w; _winH = h;
            // insertAfter = 宿主：渲染层永远压在宿主正上方（宿主是空的，只为输入存在），
            // 也压过任务栏替身这类"先 Show 再被 BringSelfToFront 顶下去"的窗口。
            // 0x0010 = SWP_NOACTIVATE。
            Native.SetWindowPos(_hwnd, _hostHwnd, x, y, w, h, 0x0010);
            if (!_shown) { Native.ShowWindow(_hwnd, Native.SW_SHOWNA); _shown = true; }
            _forceDirty = true;
            try { _dcomp.WaitForCommitCompletion(); } catch { }
        }
        else
        {
            // 稳态下每 2s 重申一次 z 序，防止别的 topmost 窗口插进来
            var now = _clock.ElapsedMilliseconds;
            if (now - _zAssertAt > 2000)
            {
                _zAssertAt = now;
                // NOMOVE|NOSIZE|NOACTIVATE：只重申 z 序，绝不带 SHOWWINDOW（误写的 0x0040 会让
                // 每 2 秒一次的重申在 DWM 里制造一次窗口状态翻转，正好和探针的"2 秒活跃/2 秒冻结"对上）
                Native.SetWindowPos(_hwnd, _hostHwnd, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
            }
        }
    }

    private void ResizeSwapChain()
    {
        var w = Math.Max(16, _winW);
        var h = Math.Max(16, _winH);
        if (w == _scW && h == _scH) return;
        _context.OMSetRenderTargets(Array.Empty<ID3D11RenderTargetView>());
        _backRtv?.Dispose();
        _backRtv = null;
        _backBuffer?.Dispose();
        _backBuffer = null;
        _context.Flush();
        _swapChain.ResizeBuffers(2, (uint)w, (uint)h, Format.B8G8R8A8_UNorm, SwapChainFlags.None);
        _scW = w;
        _scH = h;
        RunLog.AppendFly($"docklayer: swapchain resized {w}x{h}");
    }

    // ---------------- UI 线程入口 ----------------

    /// <summary>结构变化（重建/布局/设置/角标）时整份推给渲染线程。</summary>
    public void UpdateScene(DockScene scene)
    {
        lock (_sceneLock)
        {
            if (_dropArmed)
            {
                // 拖拽松手：**关拖拽态 + 抓快照 + 换场景在同一个锁里做完**（见 ArmDrop 的说明）。
                // 别的图标在让位动画里已经滑开了，这里直接把起点钉在"当前视觉位置"，
                // 新场景一到位就从那里滑进新槽位 —— 中间不会有一帧"弹回原位"的画面。
                _settleCapture = new Dictionary<int, double>();
                var off = State.Offsets;
                var items = _scene.Items;
                for (var i = 0; i < items.Length && i < off.Length; i++)
                    _settleCapture[items[i].Key] = items[i].BaseCenterPx + off[i];
                if (_dropIndex >= 0 && _dropIndex < items.Length)
                {
                    // 被拖的那个：起点 = 松手位置（跟着光标），不是它的原槽位
                    _settleCapture[items[_dropIndex].Key] = _dropX;
                    _settleDragKey = items[_dropIndex].Key;
                    _settleLift = _dropLift;
                    _settleScale = _dropScale;
                }
                else
                {
                    _settleDragKey = int.MinValue;
                    _settleLift = 0;
                    _settleScale = 1;
                }
                _dropArmed = false;
                _dropIndex = -1;
                _dragActive = false;      // 和换场景同一个临界区：渲染线程看不到"关了拖拽但还是旧场景"
                _dragIndex = -1;
                _dragOut = false;
            }
            else if (_settleArmed && _settleCapture == null)
            {
                // 松手归位：抓当前视觉中心（含波浪偏移），新场景到位后从这里滑过去
                _settleCapture = new Dictionary<int, double>();
                var off = State.Offsets;
                var items = _scene.Items;
                for (var i = 0; i < items.Length && i < off.Length; i++)
                    _settleCapture[items[i].Key] = items[i].BaseCenterPx + off[i];
                _settleArmed = false;
            }
            _scene = scene;
            _sceneDirty = true;
        }
        Wake();
    }

    /// <summary>松手重排前调用一次：下一次 UpdateScene 时从"当前视觉位置"平滑归位。</summary>
    public void PreCaptureSettle()
    {
        _settleArmed = true;
    }

    /// <summary>
    /// 拖拽松手：把"关拖拽态 + 抓归位快照 + 钉住松手位置"**挂起**，等下一次 UpdateScene 在同一个锁里一起完成。
    ///
    /// 为什么必须挂起而不是当场做完：松手后 UI 线程还要重排 _entries 再推新场景。
    /// 如果这里当场关掉拖拽态，渲染线程会抢先出一帧「拖拽已关、场景还是旧的」——
    /// 那一帧里所有让位偏移归零，别的图标瞬间弹回原槽，下一帧才从快照滑出去，
    /// 视觉上就是"闪跳一下再替换"（用户 12-05 反馈）。
    /// 挂起后关拖拽态和换场景原子发生：让位动画里别的图标已经滑开了，松手直接落进去，中间没有回弹帧。
    ///
    /// dragIndex / dragXPx：被拖图标的序号和它松手时的视觉中心（窗口 px）。
    /// liftPx / scale：松手瞬间的上浮量(px，负=向上) 和放大倍数，归位时一起平滑收掉。
    /// </summary>
    public void ArmDrop(int dragIndex, double dragXPx, double liftPx, double scale)
    {
        lock (_sceneLock)
        {
            _dropArmed = true;
            _dropIndex = dragIndex;
            _dropX = dragXPx;
            _dropLift = liftPx;
            _dropScale = scale;
        }
    }

    private int _settleDragKey = int.MinValue;
    private double _settleLift, _settleScale = 1;

    /// <summary>上传/替换一张纹理（key>=1000 视为图标私有，重建时统一清理）。同 key 重复上传=换内容。</summary>
    public void UploadTexture(int key, BitmapSource source)
    {
        if (_hwnd == IntPtr.Zero) return;
        try
        {
            var conv = new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);
            var w = conv.PixelWidth;
            var h = conv.PixelHeight;
            var stride = w * 4;
            var pixels = new byte[stride * h];
            conv.CopyPixels(pixels, stride, 0);

            lock (_gpuLock)
            {
                if (_textures.TryGetValue(key, out var old)) { old.Srv?.Dispose(); old.Tex?.Dispose(); }
                var tex = _device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)w,
                    Height = (uint)h,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.ShaderResource,
                    CPUAccessFlags = CpuAccessFlags.None,
                    MiscFlags = ResourceOptionFlags.None,
                });
                var srv = _device.CreateShaderResourceView(tex);
                var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
                try
                {
                    _context.UpdateSubresource(tex, 0, null, pinned.AddrOfPinnedObject(), (uint)stride, 0);
                }
                finally { pinned.Free(); }
                _textures[key] = new TexEntry { Tex = tex, Srv = srv, W = w, H = h };
            }
            _forceDirty = true;
            Wake();
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"docklayer: upload tex {key} failed {ex.Message}");
        }
    }

    /// <summary>重建图标行前清掉所有"图标私有"纹理（key>=1000），基础设施纹理（底座/圆点/废纸篓）保留。</summary>
    public void ClearItemTextures()
    {
        lock (_gpuLock)
        {
            foreach (var kv in _textures.Where(kv => kv.Key >= 1000).ToList())
            {
                kv.Value.Srv?.Dispose();
                kv.Value.Tex?.Dispose();
                _textures.TryRemove(kv.Key, out _);
            }
        }
    }

    /// <summary>
    /// 删掉一张图标私有纹理（条目被移除时用）。增量移除走这里，比 ClearItemTextures 全清再重传
    /// 轻得多，也不会让其余图标在重传间隙闪一下。
    /// </summary>
    public void DropTexture(int key)
    {
        lock (_gpuLock)
        {
            if (!_textures.TryGetValue(key, out var t)) return;
            t.Srv?.Dispose();
            t.Tex?.Dispose();
            _textures.TryRemove(key, out _);
        }
    }

    public void SetMouse(double? xPx)
    {
        _mouseX = xPx;
        Interlocked.Increment(ref _mouseUpdates);
        Wake();
    }

    public void SetPin(double? xPx)
    {
        _pinX = xPx;
        Wake();
    }

    public void UpdateDrag(bool active, double xPx, bool outZone, int index)
    {
        lock (_sceneLock)
        {
            _dragActive = active;
            _dragX = xPx;
            _dragOut = outZone;
            _dragIndex = index;
        }
        Wake();
    }

    // ---- 动画触发 ----

    public void BounceLaunch(int key)
    {
        var rt = Rt(key);
        rt.BounceStart = _clock.Elapsed.TotalMilliseconds;
        rt.BounceForever = true;
        rt.BounceHopMs = 560; rt.BounceApexMs = 240; rt.BounceEndMs = 540;
        rt.BounceLiftPx = 22 * _scene.Dpi;
        Wake();
    }

    public void BounceAttention(int key, int hops, int rounds, double gapMs)
    {
        if (hops <= 0 || rounds <= 0) return;
        var rt = Rt(key);
        rt.BounceStart = _clock.Elapsed.TotalMilliseconds;
        rt.BounceForever = false;
        rt.BounceHops = hops; rt.BounceRounds = rounds; rt.BounceGapMs = gapMs;
        rt.BounceHopMs = 260; rt.BounceApexMs = 115; rt.BounceEndMs = 250;
        rt.BounceLiftPx = 22 * _scene.Dpi;
        Wake();
    }

    public void StopBounce(int key)
    {
        if (_runtime.TryGetValue(key, out var rt)) rt.BounceStart = -1;
        Wake();
    }

    public void FadeIn(int key)
    {
        var rt = Rt(key);
        rt.FadedOut = false;
        rt.FadeFrom = 0; rt.FadeTo = 1; rt.FadeStart = _clock.Elapsed.TotalMilliseconds;
        rt.FadeDur = 180; rt.FadeEase = true; rt.FadeDone = null;
        Wake();
    }

    public void FadeOutRemove(int key, Action done)
    {
        var rt = Rt(key);
        rt.FadeFrom = CurrentFade(rt); rt.FadeTo = 0;
        rt.FadeStart = _clock.Elapsed.TotalMilliseconds;
        rt.FadeDur = 160; rt.FadeEase = false; rt.FadeDone = done;
        Wake();
    }

    public void RemovePulse(int key, Action done)
    {
        var rt = Rt(key);
        var now = _clock.Elapsed.TotalMilliseconds;
        rt.S1From = CurrentScale(rt); rt.S1To = 0.1; rt.S1Start = now; rt.S1Dur = 170; rt.S2Ease = true;
        rt.S2From = 1; rt.S2To = 1; rt.S2Start = -1;
        rt.ScaleDone = done;
        rt.FadeFrom = CurrentFade(rt); rt.FadeTo = 0; rt.FadeStart = now;
        rt.FadeDur = 170; rt.FadeEase = false; rt.FadeDone = null;
        Wake();
    }

    public void QuitPulse(int key, Action done)
    {
        var rt = Rt(key);
        var now = _clock.Elapsed.TotalMilliseconds;
        rt.S1From = CurrentScale(rt); rt.S1To = 1.14; rt.S1Start = now; rt.S1Dur = 90; rt.S2Ease = false;
        rt.S2From = 1.14; rt.S2To = 0.12; rt.S2Start = now + 90; rt.S2Dur = 200;
        rt.ScaleDone = done;
        rt.FadeFrom = 1; rt.FadeTo = 0.05; rt.FadeStart = now + 90;
        rt.FadeDur = 200; rt.FadeEase = false; rt.FadeDone = null;
        Wake();
    }

    /// <summary>
    /// 退出脉冲结束后复位该图标的视觉状态。
    /// 动态项退场时条目会被删掉、场景重建顺手把状态带走；固定项（Pinned）在应用退出后
    /// 条目仍留在 Dock 上，既不退场也不重建场景 —— 不复位就会永远停在 0.12 缩放 /
    /// 0.05 透明度上，用户看到的是"Dock 那一格突然空了，重新打开应用也不回来"。
    /// </summary>
    public void ResetPulse(int key)
    {
        var rt = Rt(key);
        rt.S1Start = -1; rt.S2Start = -1; rt.ScaleDone = null;
        rt.FadeStart = -1; rt.FadeDone = null; rt.FadedOut = false;
        // 复位后必须重画一帧：出帧条件是"在动 / 场景变了 / 强制脏 / 上一帧还在动"，
        // 单 Wake 只是唤醒等待，静止状态下不会 present，图标会停在 alpha=0 那一帧
        // （用户看到的是"Dock 那格空白，动一下鼠标才回来"）。
        _forceDirty = true;
        RunLog.AppendFly($"docklayer: reset pulse key={key}");
        Wake();
    }

    /// <summary>
    /// 启动"桌面切换收拢"：图标从当前位置向底座中心滑去，同时缩没 + 淡出（ease-in-out，340ms）。
    /// 两边的图标往当中聚，这就是用户要的"从两边往当中缩"。
    /// </summary>
    public void CollapseToCenter(int key, Action done)
    {
        var rt = Rt(key);
        double center;
        lock (_sceneLock) { var s = _scene; center = (s.BarLeftPx + s.BarRightPx) / 2; }
        rt.CollapseTo = center;
        rt.CollapseStart = _clock.Elapsed.TotalMilliseconds;
        rt.CollapseDone = done;
        Wake();
    }

    // 只给桌面入口保留 3 张小卡片。悬停期间仅改变四边形顶点，不重读文件或重传纹理。
    sealed record DesktopLayers(BitmapSource[] Cards, bool Unread, bool Open, double Arrived);
    volatile DesktopLayers _desktop = new([], false, false, -1);
    bool _desktopArtReady;
    public void SetDesktopLayers(BitmapSource[] cards, bool unread, bool open, bool arrival)
    {
        var old = _desktop;
        if (old.Cards == cards && old.Unread == unread && old.Open == open && !arrival) return;
        if (cards.Length > 0 && !_desktopArtReady)
        {
            UploadTexture(TexDesktopRear, DesktopStackArt.Rear);
            UploadTexture(TexDesktopCover, DesktopStackArt.Cover);
            UploadTexture(TexDesktopDot, DesktopStackArt.Dot);
            _desktopArtReady = true;
        }
        if (old.Cards != cards)
        {
            for (int i=0; i<cards.Length; i++)
                if (i >= old.Cards.Length || cards[i] != old.Cards[i])
                    UploadTexture(TexDesktopCard + i, cards[i]);
            for (int i=cards.Length; i<old.Cards.Length; i++) DropTexture(TexDesktopCard + i);
        }
        _desktop = new(cards, unread, open, arrival ? _clock.Elapsed.TotalMilliseconds :
            old.Cards == cards && unread ? old.Arrived : -1);
        // 交给下一帧消费，避免渲染线程已取走旧封面后把本次更新的脏标记清掉。
        lock (_sceneLock) _sceneDirty = true;
        Wake();
    }

    public void TrashOpen(bool open)
    {
        lock (_trashLock)
        {
            _lidFrom = _lidAngle;
            _lidTo = open ? -17 : 0;
            _lidStart = _clock.Elapsed.TotalMilliseconds;
            _lidDur = open ? 150 : 210;
            _lidEaseInOut = !open;
            _dropStart = -1;
        }
        Wake();
    }

    public void TrashDrop(bool ok)
    {
        lock (_trashLock)
        {
            _dropStart = _clock.Elapsed.TotalMilliseconds;
            _dropOk = ok;
        }
        Wake();
    }

    public void Wake()
    {
        _wake.Set();
    }

    private ItemRuntime Rt(int key)
    {
        // Dictionary 访问在渲染线程 + UI 触发线程之间共用，加一把小锁
        lock (_runtime)
        {
            if (!_runtime.TryGetValue(key, out var rt))
            {
                rt = new ItemRuntime();
                _runtime[key] = rt;
            }
            return rt;
        }
    }

    private double CurrentFade(ItemRuntime rt)
    {
        if (!rt.FadeActive) return 1;
        var t = Math.Min(1.0, (_clock.Elapsed.TotalMilliseconds - rt.FadeStart) / Math.Max(1, rt.FadeDur));
        return rt.FadeFrom + (rt.FadeTo - rt.FadeFrom) * (rt.FadeEase ? EaseOutQuad(t) : t);
    }

    private double CurrentScale(ItemRuntime rt)
    {
        if (rt.S1Start >= 0)
        {
            var t = Math.Min(1.0, (_clock.Elapsed.TotalMilliseconds - rt.S1Start) / Math.Max(1, rt.S1Dur));
            return rt.S1From + (rt.S1To - rt.S1From) * EaseOutQuad(t);
        }
        return 1;
    }

    // ---------------- 渲染线程 ----------------

    private void RenderLoop()
    {
        var sw = Stopwatch.StartNew();
        var last = sw.Elapsed.TotalSeconds;
        while (!_stopRequested)
        {
            try
            {
                RenderFrameOnce(sw, ref last);
            }
            catch (Exception ex)
            {
                var t = _clock.ElapsedMilliseconds;
                if (t - _errAt > 5000)
                {
                    _errAt = t;
                    RunLog.AppendFly($"docklayer: render error {ex.GetType().Name}: {ex.Message}");
                }
                _wake.WaitOne(100);
            }
        }
    }

    /// <summary>
    /// 读真实光标并换算成渲染层窗口内的物理像素（= 场景坐标系，和 BaseCenterPx 同一套）。
    /// 返回 false = 这次读不到（窗口尺寸还没同步 / API 失败），调用方保持原判据不变；
    /// inWindow=false 表示读到了、但光标确实已经不在渲染层窗口范围内。
    /// </summary>
    private bool TryReadCursor(out double xPx, out bool inWindow)
    {
        xPx = 0;
        inWindow = false;
        if (_winW <= 0 || _winH <= 0) return false;
        if (!Native.GetCursorPos(out var pt)) return false;
        var lx = pt.X - _winX;
        var ly = pt.Y - _winY;
        inWindow = lx >= 0 && lx <= _winW && ly >= 0 && ly <= _winH;
        xPx = lx;
        if (inWindow && !_loggedLiveCursor)
        {
            _loggedLiveCursor = true;
            RunLog.AppendFly($"wave: live cursor sampling on (win={_winX},{_winY} {_winW}x{_winH})");
        }
        return true;
    }

    private void RenderFrameOnce(Stopwatch sw, ref double last)
    {
        var frameEnter = sw.Elapsed.TotalSeconds;

        // 场景和拖拽态必须在**同一个锁里一起读**：松手时"关拖拽态"和"换新场景"是原子提交的
        // （见 UpdateScene / ArmDrop）。分两次读的话，可能读到「新场景 + 拖拽态还是 true」或
        // 「旧场景 + 拖拽态已 false」—— 后者就是让位偏移全部归零的那一帧，图标会闪跳一下。
        bool dragActive; double dragX = 0, dragOutAlpha = 1, dragScale = 1; int dragIndex = -1;
        DockScene scene; bool sceneDirty;
        lock (_sceneLock)
        {
            scene = _scene;
            sceneDirty = _sceneDirty;
            if (sceneDirty) _sceneDirty = false;
            dragActive = _dragActive && scene.Items.Length > 0 && _dragIndex >= 0;
            dragX = _dragX;
            dragIndex = _dragIndex;
            if (dragActive && _dragOut) { dragOutAlpha = 0.62; dragScale = 0.82; }
            else if (dragActive) dragScale = 1.14;
        }

        SyncWindowToHost(force: false);
        if (!_hostVisible)
        {
            _wake.WaitOne(200);
            return;
        }
        var tLock = sw.Elapsed.TotalSeconds;
        lock (_gpuLock) { ResizeSwapChain(); }
        var lockMs = (sw.Elapsed.TotalSeconds - tLock) * 1000;

        var now = sw.Elapsed.TotalSeconds;
        var dt = Math.Min(0.06, Math.Max(0.001, now - last));

        // ---- 卡顿归因（放在帧首：gap 是"上一帧 → 这一帧"的间隔，要配上一帧自己的耗时拆分）----
        //   prevFrame  上一帧整个 RenderFrameOnce 的耗时
        //   prevLock   其中等 _gpuLock（UI 线程在上传纹理时会长时间持有它）
        //   prevDraw   其中 DrawAndPresent（含 Present(1) 等 vsync）
        //   lost       gap 减去上一帧耗时 = 帧外丢掉的时间：>0 说明渲染线程被系统抢占/没被唤醒，不是我们代码慢
        var gap = now - last;
        if (_wasMoving && gap > 0.025)
        {
            _hitchCount++;
            RunLog.AppendFly($"frame: hitch gap={gap * 1000:0}ms fps={_fpsLast:0} {_diag} " +
                             $"prevPresent={_presentMs:0.0}ms prevFrame={_prevFrameMs:0.0}ms prevLock={_prevLockMs:0.0}ms prevDraw={_prevDrawMs:0.0}ms " +
                             $"prevDrew={_prevDrew} lost={(gap * 1000 - _prevFrameMs):0.0}ms " +
                             $"mouse={(_mouseX?.ToString("0.0") ?? "null")} pin={(_pinX?.ToString("0.0") ?? "null")} " +
                             $"gc0={GC.CollectionCount(0) - _gc0Mark} drag={dragActive}");
        }

        var ms = _clock.Elapsed.TotalMilliseconds;

        // 松手归位：换场景瞬间把"上一份的视觉中心"作为各图标的起点，从这里滑到新槽位
        if (sceneDirty)
        {
            Dictionary<int, double>? cap = null;
            int capDragKey; double capLift, capScale;
            lock (_sceneLock)
            {
                // 快照和它的参数必须一起读：UI 线程在 UpdateScene 里是一起写的，分开读会配错对
                if (_settleCapture != null) { cap = _settleCapture; _settleCapture = null; }
                capDragKey = _settleDragKey;
                capLift = _settleLift;
                capScale = _settleScale;
                _settleDragKey = int.MinValue;
            }
            if (cap != null)
            {
                foreach (var item in scene.Items)
                {
                    var isDragged = item.Key == capDragKey;
                    if (!cap.TryGetValue(item.Key, out var oldCx)) continue;
                    // 被拖的那个：即使新旧位置几乎重合也要走归位 —— 它的上浮和放大要平滑收掉
                    if (!isDragged && Math.Abs(oldCx - item.BaseCenterPx) <= 0.5) continue;
                    var srt = Rt(item.Key);
                    srt.SettleFrom = oldCx;
                    srt.SettleStart = ms;
                    srt.SettleLift = isDragged ? capLift : 0;
                    srt.SettleScale = isDragged ? capScale : 1;
                    // 拖拽让位弹簧的残留值必须清掉：归位动画已经从快照起步了，
                    // 下次再拖拽时不能让弹簧从上次的中间值接着算。
                    srt.DragShift = 0;
                    srt.DragShiftVel = 0;
                }
            }
        }

        // ---- 波浪（和旧 ApplyWave/OnFrame 完全同一套弹簧与钟形曲线）----
        var cursor = _mouseX ?? _pinX;
        var inside = cursor.HasValue && !dragActive;

        // 光标位置每帧自己读一次真实光标，不再等 WPF MouseMove 推：
        // 系统会合并 WM_MOUSEMOVE（fps.log 实测悬停时中位只有 ~12 次/秒），而且事件要排 UI 线程，
        // UI 一忙（预览缩略图/BitBlt/GC）波浪就跟着发涩。GetCursorPos 约 1µs，直接在渲染线程拿，
        // 采样率从 12Hz 提到每帧一次，且不受 UI 线程阻塞。
        // 只在 UI 已判定"悬停中"（_mouseX 非空）时覆盖；pin（气泡/预览期间锁住放大位置）保持原样。
        if (inside && _mouseX.HasValue && TryReadCursor(out var liveX, out var liveInWindow))
        {
            if (liveInWindow) cursor = liveX;
            else inside = false;   // 光标其实已经不在窗口里、MouseLeave 还没到：自己先收，不等 UI 看门狗
        }

        if (inside)
        {
            var mx = cursor!.Value;
            if (!_hoverActive) { _cursorX = mx; _cursorVel = 0; _hoverActive = true; }
            else StepSpring(ref _cursorX, ref _cursorVel, mx, CursorOmega, dt);
        }
        else { _hoverActive = false; _cursorVel = 0; }

        StepSpring(ref _hover, ref _hoverVel, inside ? 1.0 : 0.0, 26, dt);
        if (_hover < 0) { _hover = 0; _hoverVel = 0; }
        if (_hover > 1) { _hover = 1; if (_hoverVel > 0) _hoverVel = 0; }
        var hoverSettled = inside
            ? _hover > 0.9995 && Math.Abs(_hoverVel) < 0.01
            : _hover < 0.0005 && Math.Abs(_hoverVel) < 0.01;
        if (hoverSettled) { _hover = inside ? 1.0 : 0.0; _hoverVel = 0; }
        // 收敛判据必须带上速度：二阶弹簧"位置已到位但还在穿过目标"时速度不为零，
        // 只比位置差会误判静止、提前停帧，动画被截在半路。
        var cursorSettled = !inside || (Math.Abs(cursor!.Value - _cursorX) < 0.05 && Math.Abs(_cursorVel) < 1.0);
        if (inside && cursorSettled) { _cursorX = cursor!.Value; _cursorVel = 0; }
        var moving = !(hoverSettled && cursorSettled);

        var amp = (scene.PeakScale - 1) * _hover;
        var activeWave = amp > 1e-4;
        var radius = scene.InfluencePx;

        // ---- 逐图标：波浪缩放/位移 + 弹跳 + 淡入淡出 + 附加缩放 + 拖拽 + 归位 ----
        var n = scene.Items.Length;
        if (_offA.Length != n)
        {
            _offA = new double[n]; _offB = new double[n];
            _sclA = new double[n]; _sclB = new double[n];
        }
        var offsets = !ReferenceEquals(_offA, State.Offsets) ? _offA : _offB;
        var scales = ReferenceEquals(offsets, _offA) ? _sclA : _sclB;

        // 拖拽的目标插入位（和旧 ApplyDragLayout 同一规则：跳过 0 号启动台与废纸篓）
        //
        // 语义是「光标右边还剩几个可移动图标」，从 1 起步：0 号启动台虽然不参与比较，但它占着 0 号槽，
        // 所以光标左边有 0 个可移动图标时插入位是 1（紧跟启动台），不是 0。
        // 以前从 0 起步，导致落点整体偏左一个槽 —— 拖到 C 和 E 之间会落在 B 和 C 之间（用户 12-05 反馈）。
        // UI 侧 ComputeDropIndex 用的是同一套规则，两边必须一致，否则"让出来的空位"和"松手落点"对不上。
        int dragTarget = 1;
        if (dragActive)
        {
            for (var i = 1; i < n; i++)
            {
                if (i == dragIndex || scene.Items[i].IsTrash || scene.Items[i].IsDesktop) continue;
                if (dragX > scene.Items[i].BaseCenterPx) dragTarget++;
            }
        }

        _vertCount = 0;
        var anyAnim = false;

        // 底座（拖拽期间波浪弹簧也在向 0 收敛，底座跟着缓缓合拢，同旧实现）
        DrawBar(scene, activeWave ? amp : 0, radius);

        for (var i = 0; i < n; i++)
        {
            var item = scene.Items[i];
            var rt = Rt(item.Key);

            if (item.Badge != rt.LastBadge)
            {
                if (item.Badge > 0) rt.PopStart = ms;    // 角标变化弹一下（含首次出现）
                rt.LastBadge = item.Badge;
            }

            double scale = 1, offset = 0, yOff = 0, alpha = rt.FadedOut ? 0 : 1, extra = 1;

            if (dragActive)
            {
                if (i == dragIndex)
                {
                    offset = dragX - item.BaseCenterPx;
                    scale = dragScale;
                    alpha = dragOutAlpha;
                    yOff = -8 * scene.Dpi;
                    anyAnim = true;
                }
                else if (i != 0 && !item.IsTrash && !item.IsDesktop)
                {
                    var j = i > dragIndex ? i - 1 : i;
                    var finalIndex = j >= dragTarget ? j + 1 : j;
                    if (finalIndex < 1) finalIndex = 1;
                    var targetCenter = scene.BarLeftPx + scene.BarPadPx + finalIndex * scene.SlotPx + scene.IconSizePx / 2;
                    StepSpring(ref rt.DragShift, ref rt.DragShiftVel, targetCenter - item.BaseCenterPx, 34, dt);
                    offset = rt.DragShift;
                    anyAnim = true;
                }
            }
            else if (activeWave)
            {
                var u = item.BaseCenterPx - _cursorX;
                scale = 1 + amp * Bell(u, radius);
                offset = amp * BellIntegral(u, radius);
            }

            // 松手归位：从"松手位置"滑到新槽位（200ms ease-out）；上浮和放大一起平滑收掉
            if (rt.SettleActive)
            {
                var st = (ms - rt.SettleStart) / ItemRuntime.SettleDurMs;
                if (st >= 1)
                {
                    rt.SettleFrom = double.NaN;
                    rt.SettleLift = 0;
                    rt.SettleScale = 1;
                }
                else
                {
                    var k = 1 - EaseOutQuad(Math.Max(0, st));
                    offset += (rt.SettleFrom - item.BaseCenterPx) * k;
                    yOff += rt.SettleLift * k;
                    scale *= 1 + (rt.SettleScale - 1) * k;
                    anyAnim = true;
                }
            }

            // 桌面切换收拢：向底座中心滑去 + 缩没 + 淡出（ease-in-out，起收都缓，丝滑）
            if (rt.CollapseActive)
            {
                var ctt = (ms - rt.CollapseStart) / ItemRuntime.CollapseDurMs;
                if (ctt >= 1)
                {
                    rt.CollapseStart = -1;
                    rt.CollapseTo = double.NaN;
                    rt.FadedOut = true;             // 收拢完成保持不可见，直到场景重建把它撤掉
                    alpha = 0;
                    var ccb = rt.CollapseDone;
                    rt.CollapseDone = null;
                    if (ccb != null) DoneOnUi(ccb);
                }
                else
                {
                    var ce = EaseInOutCubic(ctt);
                    offset += (rt.CollapseTo - item.BaseCenterPx) * ce;
                    scale *= 1 - 0.72 * ce;
                    alpha *= 1 - ce;
                    anyAnim = true;
                }
            }

            // 淡入淡出
            if (rt.FadeActive)
            {
                var t = (ms - rt.FadeStart) / Math.Max(1, rt.FadeDur);
                if (t >= 1)
                {
                    rt.FadeStart = -1;
                    rt.FadedOut = rt.FadeTo < 0.5;     // 淡出到 0 保持不可见，直到场景把它撤掉
                    alpha = rt.FadedOut ? 0 : rt.FadeTo;
                    var cb = rt.FadeDone;
                    rt.FadeDone = null;
                    if (cb != null) DoneOnUi(cb);
                }
                else
                {
                    alpha = rt.FadeFrom + (rt.FadeTo - rt.FadeFrom) * (rt.FadeEase ? EaseOutQuad(t) : t);
                    anyAnim = true;
                }
            }

            // 附加缩放（退出脉冲 / 拖出移除脉冲）
            if (rt.ScaleActive)
            {
                if (rt.S1Start >= 0)
                {
                    var t = (ms - rt.S1Start) / Math.Max(1, rt.S1Dur);
                    if (t >= 1) rt.S1Start = -1;
                    else { extra = rt.S1From + (rt.S1To - rt.S1From) * EaseOutQuad(t); anyAnim = true; }
                }
                if (rt.S2Start >= 0)
                {
                    if (ms >= rt.S2Start)
                    {
                        var t = (ms - rt.S2Start) / Math.Max(1, rt.S2Dur);
                        if (t >= 1)
                        {
                            rt.S2Start = -1;
                            var cb = rt.ScaleDone;
                            rt.ScaleDone = null;
                            extra = rt.S2To;
                            if (cb != null) DoneOnUi(cb);
                        }
                        else { extra = rt.S2From + (rt.S2To - rt.S2From) * (rt.S2Ease ? EaseOutQuad(t) : t * t); anyAnim = true; }
                    }
                    else anyAnim = true;
                }
                scale *= extra;
            }

            // 弹跳
            if (rt.BounceActive)
            {
                var bt = ms - rt.BounceStart;
                if (rt.BounceForever && bt > 0)
                {
                    yOff += EvalHop(bt % rt.BounceHopMs, rt.BounceApexMs, rt.BounceEndMs, rt.BounceLiftPx);
                    anyAnim = true;
                }
                else if (!rt.BounceForever)
                {
                    var roundMs = rt.BounceHopMs * rt.BounceHops + rt.BounceGapMs;
                    var r = (int)(bt / roundMs);
                    if (r < rt.BounceRounds)
                    {
                        var rt2 = bt - r * roundMs;
                        if (rt2 < rt.BounceHopMs * rt.BounceHops)
                        {
                            var hop = (int)(rt2 / rt.BounceHopMs);
                            yOff += EvalHop(rt2 - hop * rt.BounceHopMs, rt.BounceApexMs, rt.BounceEndMs, rt.BounceLiftPx);
                        }
                        anyAnim = true;
                    }
                    else rt.BounceStart = -1;
                }
            }

            offsets[i] = offset;
            scales[i] = scale;

            var size = scene.IconSizePx * scale;
            var cx = item.BaseCenterPx + offset;
            var bottom = scene.BarTopPx + (scene.BarHeightPx - scene.IconSizePx) / 2 + scene.IconSizePx;
            var iconTop = bottom - size + yOff;
            var half = size / 2;

            if (alpha > 0.003)
            {
                if (item.IsTrash)
                {
                    DrawTrash(scene, item, cx, iconTop, size, alpha, ms, ref anyAnim);
                }
                else if (item.IsDesktop && _desktop is { Cards.Length: > 0 } desktop)
                {
                    bool hover = inside && _mouseX.HasValue && Math.Abs(cursor!.Value - cx) <= scene.SlotPx * scale / 2;
                    DrawDesktop(desktop, rt, cx, iconTop, size, alpha, hover, dt, ms, ref anyAnim);
                }
                else if (item.IconTexKey >= 0)
                {
                    TryQuad(item.IconTexKey, cx - half, iconTop, cx + half, iconTop + size, alpha);
                }
            }

            // 运行指示点：跟着水平偏移走、不缩放（同旧 DotMove 行为）
            if (item.Running && alpha > 0.003)
            {
                TryQuad(scene.DotTexKey,
                    item.BaseCenterPx + offset - 1.5 * scene.Dpi,
                    bottom + 2 * scene.Dpi,
                    item.BaseCenterPx + offset + 1.5 * scene.Dpi,
                    bottom + 5 * scene.Dpi, alpha);
            }

            // 角标
            if (item.Badge > 0 && alpha > 0.003 && item.BadgeTexKey >= 0)
            {
                var pop = 1.0;
                if (rt.PopActive)
                {
                    var t = (ms - rt.PopStart) / 200.0;
                    if (t >= 1) rt.PopStart = -1;
                    else { pop = 1.35 - 0.35 * EaseOutQuad(t); anyAnim = true; }
                }
                var bw = item.BadgeTexW * scale * pop;
                var bh = 18 * scene.Dpi * scale * pop;
                // 贴图标右上角、向外探出 5 DIP（同旧 Margin(0,-5,-5,0) + 跟随放大）
                var rightEdge = cx + (scene.IconSizePx / 2 + 5 * scene.Dpi) * scale;
                var topEdge = bottom - (scene.IconSizePx + 5 * scene.Dpi) * scale + yOff;
                var bCx = rightEdge - bw / 2;
                var bCy = topEdge + bh / 2;
                TryQuad(item.BadgeTexKey, bCx - bw / 2, bCy - bh / 2, bCx + bw / 2, bCy + bh / 2, alpha);
            }
        }

        State.Offsets = offsets;
        State.Scales = scales;
        State.Hover = _hover;
        State.CursorX = _cursorX;
        var nowMoving = moving || dragActive || anyAnim;
        State.Moving = nowMoving;

        // ---- 出帧 ----
        var frameStart = sw.Elapsed.TotalSeconds;
        var deviceLost = false;
        var drew = false;
        var drawLockMs = 0.0;
        if (nowMoving || sceneDirty || _forceDirty || _wasMoving)
        {
            _forceDirty = false;
            drew = true;
            // 单独量一下等锁：UI 线程 UploadTexture（FormatConvertedBitmap + 建纹理 + UpdateSubresource）
            // 持有 _gpuLock 的时间就是渲染线程被卡住的时间，这是最可疑的卡顿来源之一。
            var t0 = sw.Elapsed.TotalSeconds;
            Monitor.Enter(_gpuLock);
            drawLockMs = (sw.Elapsed.TotalSeconds - t0) * 1000;
            try { deviceLost = DrawAndPresent(); }
            finally { Monitor.Exit(_gpuLock); }
            if (_presentRetry > 0)
            {
                drew = false;
                _forceDirty = true;
                Thread.Sleep(3);
            }
        }

        // ---- 统计 ----
        if (_wasMoving && gap > _dtMax) _dtMax = gap;
        if (drew) _fpsFrames++;      // 只数真出了帧的：悬停空闲时改成 8ms 短轮询，循环次数不再等于帧数
        if (now - _fpsMark >= 1.0)
        {
            _fpsLast = _fpsFrames / (now - _fpsMark);
            AppendFps(_fpsLast, _costSum / Math.Max(1, _fpsFrames), _dtMax, _hitchCount, _watchdogFixes,
                Interlocked.Exchange(ref _mouseUpdates, 0),
                _mouseX == null ? "null" : Math.Round(_mouseX.Value).ToString(System.Globalization.CultureInfo.InvariantCulture));
            _fpsFrames = 0; _costSum = 0; _dtMax = 0; _hitchCount = 0;
            _fpsMark = now;
            _gc0Mark = GC.CollectionCount(0);
            PruneRuntime(scene);
        }
        _costSum += sw.Elapsed.TotalSeconds - frameStart;
        _prevFrameMs = (sw.Elapsed.TotalSeconds - frameEnter) * 1000;
        _prevLockMs = lockMs + drawLockMs;
        _prevDrawMs = (sw.Elapsed.TotalSeconds - frameStart) * 1000 - drawLockMs;
        _prevDrew = drew;
        _wasMoving = nowMoving;
        last = now;

        if (deviceLost)
        {
            RunLog.AppendFly("docklayer: device removed, stop render loop");
            _stopRequested = true;
            return;
        }

        // 空闲挂起：波浪收敛、无动画、不拖拽 → 静帧保持，等事件唤醒。
        // 悬停中改用 8ms 短轮询：光标位置已经改成渲染线程自己读（不等 WPF 事件），
        // 但"光标动了"这件事仍然只有 UI 的 MouseMove 会 Wake 唤醒；UI 线程一忙就等于波浪被卡住。
        // 短轮询只是每 8ms 读一次光标 + 推一下弹簧（纯 CPU、几微秒），没动就照样不出帧。
        if (nowMoving && _useNonBlocking && drew)
        {
            int delay = (int)(9 - (sw.Elapsed.TotalSeconds - frameEnter)*1000);
            if (delay > 0) Thread.Sleep(delay);
        }
        if (!nowMoving && !_forceDirty)
            _wake.WaitOne(_mouseX.HasValue ? 8 : 200);
    }

    private void PruneRuntime(DockScene scene)
    {
        lock (_runtime)
        {
            if (_runtime.Count <= scene.Items.Length + 16) return;
            var live = new HashSet<int>();
            foreach (var it in scene.Items) live.Add(it.Key);
            foreach (var kv in _runtime.Where(kv => !live.Contains(kv.Key) && !kv.Value.HasAnyAnim()).ToList())
                _runtime.Remove(kv.Key);
        }
    }

    private void DoneOnUi(Action cb)
    {
        var ui = _ui;
        if (ui != null && !ui.HasShutdownStarted) ui.BeginInvoke(cb);
        else cb();
    }

    /// <summary>出帧并按 vsync 提交。返回 true 表示设备级失败（DeviceRemoved/Reset），调用方停循环。</summary>
    private bool _useNonBlocking = true;
    private int _presentRetry;
    private double _presentMs;
    // 仅独立渲染测试实现此钩子。生产构建会移除声明和调用，不回读显存。
    partial void InspectTestFrame(ID3D11Texture2D buffer);
    private bool DrawAndPresent()
    {
        if (_backRtv == null)
        {
            _backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
            _backRtv = _device.CreateRenderTargetView(_backBuffer);
        }
        _context.OMSetRenderTargets(_backRtv);
        _context.RSSetViewport(new Viewport(0, 0, _winW, _winH));
        _context.RSSetState(_raster);
        _context.IASetInputLayout(_layout);
        _context.IASetVertexBuffer(0, _vb, (uint)Marshal.SizeOf<Vertex>());
        _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        _context.VSSetShader(_vs);
        _context.PSSetShader(_ps);
        _context.PSSetSampler(0, _sampler);
        _context.OMSetBlendState(_blend);

        _context.ClearRenderTargetView(_backRtv, new Color4(0, 0, 0, 0));

        if (_vertCount > 0)
        {
            var mapped = _context.Map(_vb, 0, MapMode.WriteDiscard);
            try
            {
                var span = mapped.AsSpan<Vertex>(VertCapacity);
                _verts.AsSpan(0, _vertCount).CopyTo(span);
            }
            finally { _context.Unmap(_vb, 0); }

            // 按纹理分组出 draw（相邻同纹理的 quad 合并）。纹理 key 存在 _quadTex（按 quad 序），
            // 不用改着色器输入布局。
            var drawn = 0;
            bool desktopFilter = false;
            while (drawn < _vertCount)
            {
                var tex = _quadTex[drawn / 6];
                var lastIdx = drawn;
                while (lastIdx + 6 < _vertCount && _quadTex[(lastIdx + 6) / 6] == tex) lastIdx += 6;
                if (_textures.TryGetValue(tex, out var e) && e.Srv != null)
                {
                    bool desktop = tex >= TexDesktopRear && tex < TexDesktopCard + DesktopStackArt.MaxCards;
                    if (desktop != desktopFilter)
                    {
                        _context.PSSetShader(desktop ? _desktopPs : _ps);
                        desktopFilter = desktop;
                    }
                    _context.PSSetShaderResource(0, e.Srv);
                    _context.Draw((uint)(lastIdx - drawn + 6), (uint)drawn);
                }
                drawn = lastIdx + 6;
            }
        }

        InspectTestFrame(_backBuffer!);
        // Avoid blocking uploads behind a full presentation queue. Retry the latest scene
        // outside the GPU lock; always retry the last frame even when motion has stopped.
        long started = Stopwatch.GetTimestamp();
        var hr = _swapChain.Present(_useNonBlocking ? 0u : 1u, _useNonBlocking ? PresentFlags.DoNotWait : PresentFlags.None);
        if (hr.Code == unchecked((int)0x887A000A) && _useNonBlocking) // DXGI_ERROR_WAS_STILL_DRAWING
        {
            _presentRetry++;
            if (_presentRetry < 5) return false;
            hr = _swapChain.Present(1u, PresentFlags.None);
        }
        if (hr.Code == unchecked((int)0x887A0001) && _useNonBlocking)
        {
            _useNonBlocking = false;
            hr = _swapChain.Present(1u, PresentFlags.None);
        }
        _presentMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        _presentRetry = 0;
        if (hr.Failure && (hr.Code == Vortice.DXGI.ResultCode.DeviceRemoved.Code ||
                          hr.Code == Vortice.DXGI.ResultCode.DeviceReset.Code))
        {
            if (!_loggedPresentFailure)
            {
                _loggedPresentFailure = true;
                RunLog.AppendFly($"docklayer: Present failed hr=0x{hr.Code:X8}");
            }
            return true;
        }
        return false;
    }

    private bool TryQuad(int texKey, double x0, double y0, double x1, double y1, double alpha)
    {
        if (_vertCount + 6 > VertCapacity) return false;
        if (!TryTex(texKey)) return false;
        var w = Math.Max(1, _winW);
        var h = Math.Max(1, _winH);
        float Nx(double px) => (float)(px / w * 2.0 - 1.0);
        float Ny(double py) => (float)(1.0 - py / h * 2.0);
        var a = (float)alpha;
        var qi = _vertCount / 6;
        _quadTex[qi] = texKey;
        var i = _vertCount;
        var v = _verts;
        v[i] = new Vertex { Pos = new Vector2(Nx(x0), Ny(y0)), Uv = new Vector2(0, 0), Alpha = a };
        v[i + 1] = new Vertex { Pos = new Vector2(Nx(x1), Ny(y0)), Uv = new Vector2(1, 0), Alpha = a };
        v[i + 2] = new Vertex { Pos = new Vector2(Nx(x0), Ny(y1)), Uv = new Vector2(0, 1), Alpha = a };
        v[i + 3] = new Vertex { Pos = new Vector2(Nx(x1), Ny(y0)), Uv = new Vector2(1, 0), Alpha = a };
        v[i + 4] = new Vertex { Pos = new Vector2(Nx(x1), Ny(y1)), Uv = new Vector2(1, 1), Alpha = a };
        v[i + 5] = new Vertex { Pos = new Vector2(Nx(x0), Ny(y1)), Uv = new Vector2(0, 1), Alpha = a };
        _vertCount += 6;
        return true;
    }

    /// <summary>任意四边形（旋转后的废纸篓盖子用）。</summary>
    private void PushQuadTex(int texKey,
        double ax, double ay, double bx, double by, double cx2, double cy2, double dx, double dy, double alpha)
    {
        if (_vertCount + 6 > VertCapacity) return;
        if (!TryTex(texKey)) return;
        var w = Math.Max(1, _winW);
        var h = Math.Max(1, _winH);
        float Nx(double px) => (float)(px / w * 2.0 - 1.0);
        float Ny(double py) => (float)(1.0 - py / h * 2.0);
        var a = (float)alpha;
        var qi = _vertCount / 6;
        _quadTex[qi] = texKey;
        var i = _vertCount;
        var v = _verts;
        v[i] = new Vertex { Pos = new Vector2(Nx(ax), Ny(ay)), Uv = new Vector2(0, 0), Alpha = a };
        v[i + 1] = new Vertex { Pos = new Vector2(Nx(bx), Ny(by)), Uv = new Vector2(1, 0), Alpha = a };
        v[i + 2] = new Vertex { Pos = new Vector2(Nx(dx), Ny(dy)), Uv = new Vector2(0, 1), Alpha = a };
        v[i + 3] = new Vertex { Pos = new Vector2(Nx(bx), Ny(by)), Uv = new Vector2(1, 0), Alpha = a };
        v[i + 4] = new Vertex { Pos = new Vector2(Nx(cx2), Ny(cy2)), Uv = new Vector2(1, 1), Alpha = a };
        v[i + 5] = new Vertex { Pos = new Vector2(Nx(dx), Ny(dy)), Uv = new Vector2(0, 1), Alpha = a };
        _vertCount += 6;
    }

    private bool TryTex(int key) => _textures.TryGetValue(key, out var e) && e.Srv != null;

    private void DrawBar(DockScene scene, double amp, double radius)
    {
        var l = scene.BarLeftPx + (amp > 0 ? amp * BellIntegral(scene.BarLeftPx - _cursorX, radius) : 0);
        var r = scene.BarRightPx + (amp > 0 ? amp * BellIntegral(scene.BarRightPx - _cursorX, radius) : 0);
        var top = scene.BarTopPx;
        var bottom = top + scene.BarHeightPx;
        if (scene.BarImageMode)
        {
            TryQuad(scene.BarImageTexKey, l, top, r, bottom, 1);
        }
        else
        {
            var cap = scene.BarCapPx;
            TryQuad(scene.BarLeftTexKey, l, top, l + cap, bottom, 1);
            TryQuad(scene.BarMidTexKey, l + cap, top, r - cap, bottom, 1);
            TryQuad(scene.BarRightTexKey, r - cap, top, r, bottom, 1);
        }
    }

    void DrawDesktop(DesktopLayers layers, ItemRuntime rt, double cx, double top, double size,
        double alpha, bool hover, double dt, double ms, ref bool anyAnim)
    {
        double target = hover || layers.Open ? 1 : 0;
        StepSpring(ref rt.DesktopFan, ref rt.DesktopVelocity, target, 27, dt);
        if (Math.Abs(rt.DesktopFan - target) > .001 || Math.Abs(rt.DesktopVelocity) > .01)
            anyAnim = true;
        else { rt.DesktopFan = target; rt.DesktopVelocity = 0; }

        double left = cx - size/2;
        TryQuad(TexDesktopRear, left, top, left+size, top+size, alpha);
        for (int i=layers.Cards.Length-1; i>=0; i--)
        {
            var m = DesktopStackArt.Pose(i,rt.DesktopFan);
            var opacity = alpha;
            if (i == 0 && layers.Arrived >= 0 && ms - layers.Arrived < 260)
            {
                var t = EaseOutCubic(Math.Clamp((ms - layers.Arrived)/260,0,1));
                m.RotateAt(10*(1-t),50,70);
                m.Translate(0,-17*(1-t));
                opacity *= .35 + .65*t;
                anyAnim = true;
            }
            m.Scale(size/100,size/100);
            m.Translate(left,top);
            var a = m.Transform(new System.Windows.Point(0,0));
            var b = m.Transform(new System.Windows.Point(DesktopStackArt.TextureWidth,0));
            var c = m.Transform(new System.Windows.Point(DesktopStackArt.TextureWidth,DesktopStackArt.TextureHeight));
            var d = m.Transform(new System.Windows.Point(0,DesktopStackArt.TextureHeight));
            PushQuadTex(TexDesktopCard+i,a.X,a.Y,b.X,b.Y,c.X,c.Y,d.X,d.Y,opacity);
        }
        TryQuad(TexDesktopCover, left, top, left+size, top+size, alpha);
        if (layers.Unread) TryQuad(TexDesktopDot, left, top, left+size, top+size, alpha);
    }

    private void DrawTrash(DockScene scene, DockSceneItem item, double cx, double top, double size, double alpha,
        double ms, ref bool anyAnim)
    {
        double lid, squash = 1, dropT;
        bool dropOk;
        lock (_trashLock)
        {
            dropOk = _dropOk;
            dropT = _dropStart >= 0 ? ms - _dropStart : -1;

            // 盖角：投放动画期间由关键帧接管，平时走开合动画
            if (dropT >= 0 && dropT < 430)
            {
                lid = dropT < 90 ? -22 * (dropT / 90.0)
                    : dropT < 300 ? -22 + 26 * ((dropT - 90) / 210.0)
                    : 4 - 4 * ((dropT - 300) / 130.0);
                anyAnim = true;
            }
            else if (_lidStart >= 0)
            {
                var t = (ms - _lidStart) / Math.Max(1, _lidDur);
                if (t >= 1) { _lidAngle = _lidTo; _lidStart = -1; lid = _lidTo; }
                else
                {
                    var e = _lidEaseInOut ? EaseInOutCubic(t) : EaseOutCubic(t);
                    _lidAngle = _lidFrom + (_lidTo - _lidFrom) * e;
                    lid = _lidAngle;
                    anyAnim = true;
                }
            }
            else lid = _lidAngle;
            if (dropT >= 500) _dropStart = -1;

            // 桶身挤压（锚点 = 24 空间的 (12, 23.3)）
            if (dropT is >= 0 and < 430)
            {
                squash = dropT < 80 ? 1 - 0.16 * (dropT / 80.0)
                    : dropT < 240 ? 0.84 + 0.22 * ((dropT - 80) / 160.0)
                    : 1.06 - 0.06 * ((dropT - 240) / 190.0);
                anyAnim = true;
            }
        }

        var anchorY = top + size * (23.3 / 24.0);
        var bodyTop = anchorY + (top - anchorY) * squash;
        var bodyBottom = anchorY + (top + size - anchorY) * squash;
        TryQuad(TexTrashBody, cx - size / 2, bodyTop, cx + size / 2, bodyBottom, alpha);

        // 盖子：绕 (4.2, 8.4)/24 的铰链旋转
        if (TryTex(TexTrashLid))
        {
            var hx = cx - size / 2 + size * (4.2 / 24.0);
            var hy = top + size * (8.4 / 24.0);
            var theta = lid * Math.PI / 180.0;
            var cos = Math.Cos(theta);
            var sin = Math.Sin(theta);
            var x0 = cx - size / 2; var x1 = cx + size / 2;
            var y0 = top; var y1 = top + size;
            // WPF 坐标（y 向下）下正角 = 顺时针，与 RotateTransform 一致
            void Rot(double px, double py, out double rx, out double ry)
            {
                var dx = px - hx; var dy = py - hy;
                rx = hx + cos * dx - sin * dy;
                ry = hy + sin * dx + cos * dy;
            }
            Rot(x0, y0, out var ax, out var ay);
            Rot(x1, y0, out var bx, out var by);
            Rot(x1, y1, out var cxx, out var cyy);
            Rot(x0, y1, out var dxx, out var dyy);
            PushQuadTex(TexTrashLid, ax, ay, bx, by, cxx, cyy, dxx, dyy, alpha);
        }

        // 投放涟漪（成功才有）：alpha 0.7→0、scale 0.55→1.75，各 440ms ease-out
        if (dropOk && dropT is >= 0 and < 440 && TryTex(TexTrashRing))
        {
            var t = dropT / 440.0;
            var rs = 0.55 + (1.75 - 0.55) * EaseOutQuad(t);
            var ra = (float)(0.7 * (1 - EaseOutQuad(t)));
            var half = size * rs / 2;
            TryQuad(TexTrashRing, cx - half, top + size / 2 - half, cx + half, top + size / 2 + half, ra);
            anyAnim = true;
        }
    }

    // ---------------- 数学（与旧 DockWindow 完全同源）----------------

    private static double Bell(double u, double radius)
    {
        var a = Math.Abs(u);
        return a >= radius ? 0 : 0.5 * (1 + Math.Cos(Math.PI * a / radius));
    }

    private static double BellIntegral(double u, double radius)
    {
        var a = Math.Min(Math.Abs(u), radius);
        var g = 0.5 * a + radius / (2 * Math.PI) * Math.Sin(Math.PI * a / radius);
        return u < 0 ? -g : g;
    }

    /// <summary>临界阻尼弹簧（解析解，任意 dt 稳定）。</summary>
    private static void StepSpring(ref double x, ref double v, double target, double omega, double dt)
    {
        var delta = x - target;
        var e = Math.Exp(-omega * dt);
        var temp = (v + omega * delta) * dt;
        v = (v - omega * temp) * e;
        x = target + (delta + temp) * e;
    }

    private static double EaseOutQuad(double t) => 1 - (1 - t) * (1 - t);
    private static double EaseOutCubic(double t) => 1 - (1 - t) * (1 - t) * (1 - t);
    private static double EaseInOutCubic(double t) => t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2;

    /// <summary>一次弹跳的竖直位移（ease-out 升 + ease-in 降，同旧 DoubleAnimationUsingKeyFrames）。</summary>
    private static double EvalHop(double ph, double apexMs, double endMs, double lift)
    {
        if (ph < 0 || ph >= endMs + 10) return 0;
        if (ph <= apexMs) { var u = ph / Math.Max(1, apexMs); return -lift * EaseOutQuad(u); }
        if (ph <= endMs) { var u = (ph - apexMs) / Math.Max(1, endMs - apexMs); return -lift * (1 - u * u); }
        return 0;
    }

    // ---------------- 日志 ----------------

    private void AppendFps(double fps, double costAvg, double maxGap, int hitches, int watchdog, int mouseUpdates, string mouseX)
    {
        if (fps <= 0 && hitches == 0 && mouseUpdates == 0) return;
        var line = $"renderedFps={fps:0.0} costMs={costAvg * 1000:0.0} maxGapMs={maxGap * 1000:0.0} " +
                   $"hitches(>25ms)={hitches} watchdogFixes={watchdog} mouseUpdates={mouseUpdates} mouseX={mouseX} " +
                   $"at={DateTime.Now:HH:mm:ss}";
        _ = Task.Run(() => RunLog.Append("fps.log",line));
    }

    // ---------------- 纹理 key 约定 ----------------
    public const int TexBarLeft = 1, TexBarMid = 2, TexBarRight = 3, TexBarImage = 4, TexDot = 5;
    public const int TexTrashBody = 10, TexTrashLid = 11, TexTrashRing = 12;
    const int TexDesktopRear = 20, TexDesktopCover = 21, TexDesktopDot = 22, TexDesktopCard = 23;

    public void Dispose()
    {
        try
        {
            _stopRequested = true;
            _wake.Set();
            _thread?.Join(300);
            lock (_gpuLock)
            {
                foreach (var e in _textures.Values) { e.Srv?.Dispose(); e.Tex?.Dispose(); }
                _textures.Clear();
                _backRtv?.Dispose();
                _backBuffer?.Dispose();
                _raster?.Dispose();
                _blend?.Dispose();
                _sampler?.Dispose();
                _layout?.Dispose();
                _vb?.Dispose();
                _ps?.Dispose();
                _desktopPs?.Dispose();
                _vs?.Dispose();
                _target?.Dispose();
                _visual?.Dispose();
                _dcomp?.Dispose();
                _swapChain?.Dispose();
                _context?.Dispose();
                _device?.Dispose();
            }
            if (_hwnd != IntPtr.Zero) Native.DestroyWindow(_hwnd);
        }
        catch { /* 退出阶段失败不影响进程结束 */ }
        _hwnd = IntPtr.Zero;
    }
}
