using System.Diagnostics;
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

/// <summary>
/// D3D11 + DirectComposition 替身层（修复版）。
/// 关键修复：上一版 DrawIndexed 但从未创建/绑定索引缓冲 → GPU 一个三角形都没画。
/// 改成 TriangleStrip + Draw。
/// </summary>
internal sealed class DCompFlyLayer : IDisposable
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
";

    private const int Rows = 128;
    private const int VertexCount = Rows * 2;

    // ---- Genie 形态参数（macOS 式"漏斗"）----
    // 模型：窗口只有"顶行"和"底行"两个锚点，各自走自己的进度；中间所有行沿两个锚点之间线性铺开
    // （内容被沿漏斗拉长，而不是像旧版那样把下半部分压进图标）；
    // 横向宽度/中心用 S 曲线从顶行过渡到底行（颈部 = 图标宽度），得到上宽下窄、两侧内弯的瓶颈。
    //   前半段：底行先被吸向图标、漏斗被拉出来；后半段：整个窗口顺着漏斗滑进图标。
    private const float GenieNeck = 0.80f;         // 颈部半宽 = 图标半宽 × 此值
    private const float GenieBendSpan = 0.40f;     // 前 40% 时间把"逐行弯曲"长满（弯曲按空间距离算，不按时间错开）
    private const float GenieOver = 0.90f;         // 底边最终越过图标多少（×窗口高）：越过即被吞掉
    private const float GenieSquash = 0.12f;       // 纵向轻微压缩，增强"吸走"感（超过 0.2 就变成拉伸变形）
    private const float GenieFadeStart = 0.90f;    // 最后 10% 才淡出，避免尾巴收成细线时"啪"地消失
    private const int MsaaSamples = 4;   // swapchain 只覆盖"窗口∪图标"包围盒（还会降采样），4x MSAA 的填充量早就不成问题了；关掉时斜边是硬锯齿

    // 降采样档位（线性倍数）：按面积逐档试，取第一个能落进像素预算的，避免直接跳到 1/2 把画面糊掉
    private static readonly double[] DownscaleTiers = { 1.0, 1.25, 4.0 / 3.0, 1.5, 2.0, 3.0 };

    [StructLayout(LayoutKind.Sequential)]
    private struct Vertex
    {
        public Vector2 Pos;
        public Vector2 Uv;
        public float Alpha;
    }

    private IntPtr _hwnd;
    private ID3D11Device _device = null!;
    private ID3D11DeviceContext _context = null!;
    private IDXGISwapChain1 _swapChain = null!;
    private IDCompositionDevice _dcomp = null!;
    private IDCompositionVisual _visual = null!;
    private IDCompositionTarget _target = null!;
    private ID3D11Texture2D? _texture;
    private ID3D11ShaderResourceView? _srv;
    private ID3D11VertexShader _vs = null!;
    private ID3D11PixelShader _ps = null!;
    private ID3D11Buffer _vb = null!;
    private ID3D11SamplerState _sampler = null!;
    private ID3D11BlendState _blend = null!;
    private ID3D11RasterizerState _raster = null!;
    private ID3D11InputLayout _layout = null!;
    private ID3D11Texture2D? _msaaTex;
    private ID3D11RenderTargetView? _msaaRtv;

    private int _width;
    private int _height;
    private int _frame;
    private ID3D11Texture2D? _backBuffer;
    private ID3D11RenderTargetView? _backRtv;
    private bool _loggedPresentFailure;
    private bool _wantStats;          // 只在自检里打开：一次性回读 backbuffer 证明"确实画了内容"
    public string? DumpDir;           // 非空时把动画前若干帧的 backbuffer 回读存 PNG（GDI 抓不到本层内容，这是唯一能看到形态的办法）
    private int _dumpCount;

    private readonly Vertex[] _vertices = new Vertex[VertexCount];

    // ---- 动画状态：动画参数由 UI 线程写入、渲染线程读取（简单字段 + volatile 标记）----
    private readonly object _gpuLock = new();          // D3D/DComp 资源跨线程访问（SetTexture 上传 / 渲染线程）
    private readonly object _animLock = new();
    private WRect _animFrom, _animTo;
    private float _animFromOpacity, _animToOpacity;
    private bool _animGenie;
    private bool _animReverse;                         // genie 倒放：from=图标、to=窗口（还原）
    private volatile bool _stopRequested;              // 停止当前动画（Hide 时置位）
    private long _pendingTextureHash;                   // 上传去重：同一张截图不重复拷贝到 GPU
    private Thread? _renderThread;
    private ManualResetEventSlim _renderThreadExited = new(false);
    private double _contentScale = 1;                   // 降采样倍数：swapchain 像素 / 目标区域像素
    private IDCompositionMatrixTransform? _transform;  // DComp 放大变换（把降采样的画面放大回全尺寸）
    // 上一段动画的缩放倍数：连续动画（同一窗口反复最小化/还原）往往不变，
    // 这时没必要再等一帧 Commit 落到合成器（每次白等约 16ms，全屏动画上就是"卡一下"）。
    private float _lastFx = -1, _lastFy = -1;
    private int _targetW, _targetH;                     // 目标区域物理尺寸（顶点 NDC 按它算）

    public string? LastStats { get; private set; }

    /// <summary>自检用：下一帧回读一次 backbuffer（GPU→CPU 拷贝，动画里绝不能开，会掉帧）。</summary>
    public bool WantStats
    {
        get => _wantStats;
        set => _wantStats = value;
    }

    public bool IsReady => _hwnd != IntPtr.Zero && _swapChain != null;

    public bool Initialize(int width, int height)
    {
        try
        {
            _width = Math.Max(2, width);
            _height = Math.Max(2, height);

            CreateHiddenWindow(_width, _height);
            if (_hwnd == IntPtr.Zero) return false;

            CreateDevice();
            CreateSwapChain();
            CreatePipeline();
            BindComposition();
            return true;
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"dcomp init failed: {ex}");
            Dispose();
            return false;
        }
    }

    private Native.WndProcDelegate? _wndProc;

    private void CreateHiddenWindow(int w, int h)
    {
        const int WS_POPUP = unchecked((int)0x80000000);
        const int WS_EX_NOREDIRECTIONBITMAP = 0x00200000;
        const int WS_EX_TOPMOST = 0x00000008;
        const int WS_EX_TRANSPARENT = 0x00000020;
        const int WS_EX_NOACTIVATE = 0x08000000;
        const int WS_EX_TOOLWINDOW = 0x00000080;

        var className = "MacDockDCompLayer_" + Environment.ProcessId;
        var hInst = Native.GetModuleHandleW(null);

        _wndProc = OnWndProc;
        var wc = new Native.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<Native.WNDCLASSEXW>(),
            style = 0,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = hInst,
            hbrBackground = IntPtr.Zero,
            lpszClassName = className
        };
        var atom = Native.RegisterClassExW(ref wc);
        if (atom == 0) RunLog.AppendFly($"dcomp: RegisterClassEx failed err={Marshal.GetLastWin32Error()}");

        _hwnd = Native.CreateWindowExW(
            WS_EX_NOREDIRECTIONBITMAP | WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW,
            className, "", WS_POPUP, 0, 0, w, h, IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero)
            RunLog.AppendFly($"dcomp: CreateWindowEx failed err={Marshal.GetLastWin32Error()}");
        else
            // 虚拟桌面：替身层宿主也要跟着 Dock 走，否则切完桌面播还原动画时画面落在旧桌面上
            try { VirtualDesktop.RegisterHandle(_hwnd); } catch { /* 跟随失败不影响动画 */ }
    }

    private IntPtr OnWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        // 只做鼠标穿透；WM_PAINT/WM_ERASEBKGND 交给 DefWindowProc（它会验证无效区）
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

    private void CreateSwapChain()
    {
        using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        using var factory = adapter.GetParent<IDXGIFactory2>();

        var desc = new SwapChainDescription1
        {
            Width = (uint)_width,
            Height = (uint)_height,
            Format = Format.B8G8R8A8_UNorm,
            Stereo = false,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput,
            BufferCount = 2,
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipSequential,
            AlphaMode = AlphaMode.Premultiplied,
            Flags = SwapChainFlags.None
        };

        _swapChain = factory.CreateSwapChainForComposition(_device, desc);

        try
        {
            if (_device.CheckMultisampleQualityLevels(Format.B8G8R8A8_UNorm, MsaaSamples) != 0)
            {
                _msaaTex = _device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)_width,
                    Height = (uint)_height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(MsaaSamples, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.RenderTarget,
                    CPUAccessFlags = CpuAccessFlags.None,
                    MiscFlags = ResourceOptionFlags.None
                });
                _msaaRtv = _device.CreateRenderTargetView(_msaaTex);
            }
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"dcomp: MSAA unavailable, falling back to 1x: {ex.Message}");
            _msaaRtv?.Dispose(); _msaaRtv = null;
            _msaaTex?.Dispose(); _msaaTex = null;
        }
        RunLog.AppendFly($"dcomp: swapchain {_width}x{_height} msaa={(_msaaRtv != null ? MsaaSamples : 1)}x");
    }

    private void CreatePipeline()
    {
        var vsBlob = Compiler.Compile(Hlsl, "VSMain", "flyVS", "vs_4_0");
        var psBlob = Compiler.Compile(Hlsl, "PSMain", "flyPS", "ps_4_0");

        _vs = _device.CreateVertexShader(vsBlob.Span);
        _ps = _device.CreatePixelShader(psBlob.Span);

        _layout = _device.CreateInputLayout(new[]
        {
            new InputElementDescription("POSITION", 0, Format.R32G32_Float, 0, 0),
            new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float, 8, 0),
            new InputElementDescription("TEXCOORD", 1, Format.R32_Float, 16, 0),
        }, vsBlob.Span);

        _vb = _device.CreateBuffer(new BufferDescription(
            (uint)(VertexCount * Marshal.SizeOf<Vertex>()), BindFlags.VertexBuffer, ResourceUsage.Dynamic,
            CpuAccessFlags.Write));

        _sampler = _device.CreateSamplerState(new SamplerDescription
        {
            // 漏斗颈部横向被压缩几十倍、纵向却在拉长：各向同性的 mip 会按"压缩最狠的方向"选层，
            // 整个尾巴糊成一团。各向异性过滤分别处理两个方向，颈部才保持清晰。
            Filter = Filter.Anisotropic,
            MaxAnisotropy = 8,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            ComparisonFunc = ComparisonFunction.Never,
            MinLOD = 0,
            MaxLOD = float.MaxValue
        });

        _blend = _device.CreateBlendState(CreatePremultipliedBlend());

        _raster = _device.CreateRasterizerState(new RasterizerDescription(CullMode.None, FillMode.Solid)
        {
            MultisampleEnable = true
        });
    }

    private static BlendDescription CreatePremultipliedBlend()
    {
        // PS 输出的是预乘颜色（tex * alpha），所以混合必须用 One/InvSrcAlpha。
        // 用标准的 AlphaBlend(SrcAlpha/InvSrcAlpha) 会再乘一次 alpha：淡出时画面"变黑"而不是"变透明"，
        // 这就是最大化收尾那一下黑闪的另一半原因。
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
        _dcomp = DComp.DCompositionCreateDevice<IDCompositionDevice>(dxgiDevice);
        _dcomp.CreateTargetForHwnd(_hwnd, true, out _target).CheckError();
        _visual = _dcomp.CreateVisual();
        _visual.SetContent(_swapChain);
        _target.SetRoot(_visual);
        _dcomp.Commit();
    }

    /// <summary>上传纹理（带 mip 链）。opaque=true 用于窗口截图（GDI 抓的 alpha 常常是 0）。
    /// 连续动画用同一张截图：按（尺寸+指纹）去重，避免每帧白拷几 MB 到 GPU。</summary>
    public void SetTexture(BitmapSource source, bool opaque = true, int cornerRadiusPx = 0)
    {
        var conv = new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);
        var w = conv.PixelWidth;
        var h = conv.PixelHeight;
        var stride = w * 4;
        var pixels = new byte[stride * h];
        conv.CopyPixels(pixels, stride, 0);

        // 指纹：抽样 64 个点（间隔取质数减少规律性重复），加上尺寸和 opaque 标记
        var fp = ((long)w << 40) ^ ((long)h << 24) ^ (opaque ? 0x100000L : 0L) ^ (cornerRadiusPx << 16);
        var step = Math.Max(16, pixels.Length / 64);
        for (var i = 0; i < pixels.Length; i += step)
            fp = (fp * 31 + pixels[i]) & 0xFFFFFFFFFFFFL;

        lock (_gpuLock)
        {
            if (_texture != null && fp == _pendingTextureHash && _srv != null)
                return;   // 和上次是同一张图（例如还原动画复用最小化时存的截图），跳过上传
            _pendingTextureHash = fp;

            if (opaque)
                for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            if (cornerRadiusPx > 1)
                RoundCorners(pixels, w, h, cornerRadiusPx);

            _texture?.Dispose();
            _srv?.Dispose();

            _texture = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)w,
                Height = (uint)h,
                MipLevels = 0,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
                CPUAccessFlags = CpuAccessFlags.None,
                MiscFlags = ResourceOptionFlags.GenerateMips
            });
            _srv = _device.CreateShaderResourceView(_texture);

            var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                _context.UpdateSubresource(_texture, 0, null, pinned.AddrOfPinnedObject(), (uint)stride, 0);
            }
            finally
            {
                pinned.Free();
            }
            _context.GenerateMips(_srv);
        }
    }

    private static void RoundCorners(byte[] px, int w, int h, int r)
    {
        r = Math.Min(r, Math.Min(w, h) / 2);
        for (var y = 0; y < r; y++)
        {
            for (var x = 0; x < r; x++)
            {
                var dx = r - (x + 0.5f);
                var dy = r - (y + 0.5f);
                var cov = Math.Clamp(r - MathF.Sqrt(dx * dx + dy * dy) + 0.5f, 0f, 1f);
                if (cov >= 1f) continue;
                Scale(px, (y * w + x) * 4, cov);
                Scale(px, (y * w + (w - 1 - x)) * 4, cov);
                Scale(px, ((h - 1 - y) * w + x) * 4, cov);
                Scale(px, ((h - 1 - y) * w + (w - 1 - x)) * 4, cov);
            }
        }
    }

    private static void Scale(byte[] p, int o, float c)
    {
        p[o] = (byte)(p[o] * c);
        p[o + 1] = (byte)(p[o + 1] * c);
        p[o + 2] = (byte)(p[o + 2] * c);
        p[o + 3] = (byte)(p[o + 3] * c);
    }

    /// <summary>
    /// 把 swapchain 缩到"动画包围盒"并把 visual 偏移过去。
    /// 整屏 3840x2160 每帧清屏+Present 8.3M 像素，实测只有 38fps；
    /// 缩到窗口∪图标的包围盒（约 1700x1900）后填充量降到 40% 左右。
    /// 包围盒仍超预算（最大化动画 union 可达 3864x2114）时按整数倍降采样：
    /// swapchain 尺寸 /scale，DComp transform 放大回去，GPU 填充量降为 1/scale²。
    /// </summary>
    public void SetTargetRect(int x, int y, int w, int h)
    {
        // 上限取虚拟屏尺寸：多屏时"窗口在副屏、图标在主屏"的 union 轻松超过 4096，
        // 写死 4096 会把内容裁掉、落点也就跟着错了
        var maxW = Math.Max(4096, Native.GetSystemMetrics(78 /* SM_CXVIRTUALSCREEN */));
        var maxH = Math.Max(4096, Native.GetSystemMetrics(79 /* SM_CYVIRTUALSCREEN */));
        w = Math.Clamp(w, 16, maxW);
        h = Math.Clamp(h, 16, maxH);
        _targetW = w;
        _targetH = h;

        // 5M 像素是这块 GTX 770 上仍能稳 vsync 的实测预算（2364x2107≈5.0M 可 60fps）。
        // 分档降采样，不再"要么全分辨率、要么直接砍掉一半"：
        // 3180x1761 以前直接 1/2（画面糊得很明显），现在先试 1.25/1.33/1.5，能留在预算里就不降到 1/2。
        const double pixelBudget = 5.0e6;
        var area = (double)w * h;
        var scale = 1.0;
        foreach (var tier in DownscaleTiers)
        {
            scale = tier;
            if (area / (scale * scale) <= pixelBudget) break;
        }
        var sw = Math.Max(16, (int)Math.Ceiling(w / scale));
        var sh = Math.Max(16, (int)Math.Ceiling(h / scale));
        if (scale > 1.0)
            RunLog.AppendFly($"dcomp: target {w}x{h} area={area / 1e6:0.00}Mpx > budget " +
                             $"{pixelBudget / 1e6:0.0}Mpx -> downscale x{scale:0.##} swapchain={sw}x{sh}");

        // UI 线程调用，渲染线程可能正在出帧：resize / transform 都走 GPU 锁
        lock (_gpuLock)
        {
            // 目标尺寸变了就重建：动画按实际目标尺寸渲染，GPU 填充量回到原来的水平
            // （保留大 swapchain 会让每次普通动画都多渲染一倍像素，悬停/波浪跟着发涩）。
            // 启动时预热过一次常用尺寸，第一次全屏动画只需同量级 resize，比从整屏重建快。
            if (sw != _width || sh != _height)
            {
                try
                {
                    _context.OMSetRenderTargets((ID3D11RenderTargetView?)null);
                    _backRtv?.Dispose();
                    _backRtv = null;
                    _backBuffer?.Dispose();
                    _backBuffer = null;
                    _msaaRtv?.Dispose();
                    _msaaRtv = null;
                    _msaaTex?.Dispose();
                    _msaaTex = null;
                    _context.Flush();
                    _swapChain.ResizeBuffers(2, (uint)sw, (uint)sh, Format.B8G8R8A8_UNorm, SwapChainFlags.None);
                    _width = sw;
                    _height = sh;
                    RunLog.AppendFly($"dcomp: swapchain resized {sw}x{sh} scale={scale}");
                }
                catch (Exception ex)
                {
                    RunLog.AppendFly("dcomp: ResizeBuffers failed " + ex.Message);
                }
            }

            try
            {
                // 偏移与放大合成进一个矩阵：offset/transform 两个属性都设会互相覆盖
                _transform ??= _dcomp.CreateMatrixTransform();
                _contentScale = scale;
                // 用实际 swapchain 尺寸算缩放：swapchain 可能比目标大（复用时），
                // 内容仍按目标矩形铺满窗口，不会缩到一角。
                var fx = w / (float)_width;
                var fy = h / (float)_height;
                // 这里只能有"缩放"，绝对不能再加平移。
                // DirectComposition 里 visual 的坐标是【相对 target 窗口左上角】的，而 Show() 已经用
                // SetWindowPos 把整个替身窗口挪到了 (x, y)——位置由窗口负责。以前这里又平移了一次 (x, y)，
                // 内容被偏移两次：全屏时 x,y≈0 只差 12px 看不出来；窗口化的应用离屏幕原点几百 px，
                // 动画整体错位几百 px、超出的部分还被 DWM 裁掉 —— 这就是"全屏对、窗口化完全不对"的根。
                var m = System.Numerics.Matrix3x2.CreateScale(fx, fy);
                _transform.SetMatrix(ref m);
                _visual.SetTransform(_transform);
                _dcomp.Commit();
                // Commit 是异步生效的：不等它，Show 之后 DWM 可能先用上一段动画的旧 transform
                // 合成新内容——用户看到的就是"先在一个不对的位置变小一点，然后才开始缩小"。
                // 但只有变换真的变了才需要等：连续动画（同一窗口反复最小化/还原、全屏窗口每次
                // 都是同一个降采样倍数）时 fx/fy 不变，每次白等一帧就是几十毫秒的起手延迟。
                var changed = Math.Abs(fx - _lastFx) > 0.0001f || Math.Abs(fy - _lastFy) > 0.0001f;
                if (changed)
                {
                    try { _dcomp.WaitForCommitCompletion(); }
                    catch (Exception ex) { RunLog.AppendFly("dcomp: WaitForCommitCompletion failed " + ex.Message); }
                    _lastFx = fx;
                    _lastFy = fy;
                }
            }
            catch (Exception ex)
            {
                RunLog.AppendFly("dcomp: SetTransform failed " + ex.Message);
            }
        }
    }

    // ---------------- 点击穿透洞 ----------------
    //
    // 这个窗口只有 WS_EX_TRANSPARENT（没有 WS_EX_LAYERED），WM_NCHITTEST 返回 HTTRANSPARENT。
    // 这个组合只对"同一线程的窗口"穿透——跨进程的应用窗口并不保证收得到点击。实测表现：
    // 认领期间替身一盖上，鼠标抬起就落在替身上被丢掉，标题栏上的 最小化/□/✕ 点了没反应，
    // 一过期（400ms）替身撤掉，窗口还在，用户得再点一次（像是"点的是截图，不是真窗口"）。
    // 不改窗口样式（不敢在没法实测的情况下动 DComp 窗口的 LAYERED），改用窗口区域：
    // 区域之外的点系统不会当成这个窗口的一部分，命中测试直接落到下面的真窗口，跨进程也成立。
    // 洞之外的部分照常显示；就算 DWM 没按区域裁剪画面，也只是替身依旧完整盖着、点击仍然能穿过去。
    private bool _holeSet;
    private int _showW, _showH;

    [DllImport("gdi32.dll")] private static extern IntPtr CreateRectRgn(int l, int t, int r, int b);
    [DllImport("gdi32.dll")] private static extern int CombineRgn(IntPtr dest, IntPtr src1, IntPtr src2, int mode);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool redraw);

    public IntPtr Hwnd => _hwnd;

    /// <summary>在替身窗口上挖一个洞（窗口客户区坐标，物理像素），洞里的点击落到下面的真窗口。</summary>
    public void SetClickHole(int x, int y, int w, int h)
    {
        if (_hwnd == IntPtr.Zero || _showW <= 0 || _showH <= 0 || w <= 0 || h <= 0) return;
        IntPtr full = IntPtr.Zero, hole = IntPtr.Zero;
        try
        {
            full = CreateRectRgn(0, 0, _showW, _showH);
            hole = CreateRectRgn(x, y, x + w, y + h);
            if (full == IntPtr.Zero || hole == IntPtr.Zero) return;
            CombineRgn(full, full, hole, 4 /* RGN_DIFF */);
            if (SetWindowRgn(_hwnd, full, false) != 0)
            {
                full = IntPtr.Zero;         // 设置成功后区域归系统所有，不能再释放
                _holeSet = true;
            }
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("dcomp: SetClickHole failed " + ex.Message);
        }
        finally
        {
            if (hole != IntPtr.Zero) Native.DeleteObject(hole);
            if (full != IntPtr.Zero) Native.DeleteObject(full);
        }
    }

    /// <summary>去掉洞（恢复整块窗口）。Show() 会自动调用，播动画前也要调。</summary>
    public void ClearClickHole()
    {
        if (!_holeSet || _hwnd == IntPtr.Zero) return;
        _holeSet = false;
        try { SetWindowRgn(_hwnd, IntPtr.Zero, false); } catch { /* 失败也只是洞还在，不影响动画 */ }
    }

    public void Show(int x, int y, int w, int h)
    {
        ClearClickHole();      // 上一次认领留下的洞不能带到下一段动画里
        _showW = w;
        _showH = h;
        // 虚拟桌面：宿主窗口是在启动那一刻的桌面上建的，切过桌面后要先搬过来，否则动画画在用户看不见的桌面上。
        VirtualDesktop.EnsureOnCurrentDesktop(_hwnd, "dcomp");
        // 窗口必须覆盖整个目标区域：visual 内容超出窗口矩形会被 DWM 裁剪（降采样时窗口≠swapchain 尺寸）。
        // NOREDIRECTIONBITMAP 窗口没有位图内存，窗口大不产生像素开销；贵的是 swapchain 填充，那才是被降采样的。
        Native.SetWindowPos(_hwnd, new IntPtr(-1), x, y, w, h, 0x0010 | 0x0040);
        Native.ShowWindow(_hwnd, Native.SW_SHOWNA);
        _frame = 0;
    }

    /// <summary>
    /// 立刻把 rect 处的静态画面（alpha 固定）画进 swapchain，但**不**等合成、也不要求窗口已显示。
    /// 用途：在 Show() 之前先把第一帧准备好——否则窗口一出现，DWM 合成的还是 swapchain 里
    /// 上一段动画的残留内容（通常就是上次最小化停下来的那一小块），看起来像"界面先变小一点再最小化"。
    /// </summary>
    public void RenderStatic(WRect rect, float alpha = 1f)
    {
        if (!IsReady) return;
        lock (_gpuLock)
        {
            if (_srv == null) return;
            RenderFrame(rect, rect, 0f, alpha, alpha, genie: false, vsync: false);
        }
    }

    /// <summary>
    /// 立刻把 rect 处的静态画面（alpha 固定）画一帧并等它真的上屏（DwmFlush）。
    /// 用途：先让替身层盖住真窗口，之后才让真窗口最小化/切换状态，
    /// 否则中间会露出 1~2 帧桌面/黑底——这就是"最大化黑一下""最小化闪一下"的直接来源。
    /// </summary>
    public void PresentStatic(WRect rect, float alpha = 1f)
    {
        RenderStatic(rect, alpha);
        try { Native.DwmFlush(); } catch { /* 没有合成器时忽略 */ }
    }

    public void Hide()
    {
        // 先让渲染线程收尾（正在播的动画立即停），再藏窗口
        _stopRequested = true;
        try
        {
            _renderThreadExited.Wait(200);
        }
        catch (ObjectDisposedException) { }
        Native.ShowWindow(_hwnd, Native.SW_HIDE);
    }

    /// <summary>
    /// 播一段 from→to 的形变动画，duration 后自动停止并回调 completed（UI 线程执行）。
    /// 渲染在专用线程上跑：Present(1) 等垂直同步，节奏精确锁定到屏幕刷新率（60Hz → 16.7ms/帧），
    /// 不再依赖 DispatcherTimer（受 Win32 定时器 15.6ms 粒度 + 队列延迟拖累，实测 26ms/帧）。
    /// </summary>
    /// <param name="reverse">仅 genie 有效。false=最小化（from=窗口、to=图标）；
    /// true=还原（from=图标、to=窗口），形态是最小化那条曲线倒着播——窗口从图标里"倒"出来，
    /// 底部最后才离开图标，和 macOS 一致。</param>
    public void PlayAnimation(WRect from, WRect to, double durationMs,
        float fromOpacity, float toOpacity, bool genie, Action? completed, System.Windows.Threading.Dispatcher? dispatcher,
        bool reverse = false)
    {
        if (!IsReady) { completed?.Invoke(); return; }

        // 上一段还没停就先停掉（还原紧接着最小化的情况）
        _stopRequested = true;
        try { _renderThreadExited.Wait(200); } catch (ObjectDisposedException) { }
        _stopRequested = false;

        lock (_animLock)
        {
            _animFrom = from;
            _animTo = to;
            _animFromOpacity = fromOpacity;
            _animToOpacity = toOpacity;
            _animGenie = genie;
            _animReverse = reverse;
        }
        _renderThreadExited.Reset();
        _dumpCount = 0;

        var thread = new Thread(() => RenderLoop(durationMs, completed, dispatcher))
        {
            IsBackground = true,
            Name = "dcomp-fly-render",
            Priority = ThreadPriority.AboveNormal
        };
        _renderThread = thread;
        thread.Start();
    }

    private void RenderLoop(double durationMs, Action? completed, System.Windows.Threading.Dispatcher? dispatcher)
    {
        var frames = 0;
        var sw = Stopwatch.StartNew();
        try
        {
            while (!_stopRequested)
            {
                var t = Math.Min(1.0, sw.Elapsed.TotalMilliseconds / Math.Max(1, durationMs));

                WRect from, to;
                float opA, opB;
                bool genie, reverse;
                lock (_animLock)
                {
                    from = _animFrom; to = _animTo;
                    opA = _animFromOpacity; opB = _animToOpacity;
                    genie = _animGenie;
                    reverse = _animReverse;
                }

                lock (_gpuLock)
                {
                    if (_srv != null && !RenderFrame(from, to, (float)t, opA, opB, genie, reverse: reverse))
                        break;   // 设备丢失等硬错误，放弃本段动画
                }
                frames++;

                if (t >= 1.0) break;
            }
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"dcomp: render loop error: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _renderThreadExited.Set();
        }

        RunLog.AppendFly($"dcomp: anim frames={frames} dur={durationMs:0}ms");

        // completed 尽量回到 UI 线程执行（还原动作要操作 WPF 状态）
        if (completed != null)
        {
            if (dispatcher != null && !dispatcher.HasShutdownStarted)
                dispatcher.BeginInvoke(completed);
            else
                completed();
        }
    }

    /// <summary>画一帧并按 vsync 提交。调用方需持有 _gpuLock。返回 false 表示设备级失败。
    /// vsync=false 用于"先把第一帧塞进 swapchain"的场合，不等垂直同步（少 16ms 延迟）。</summary>
    private bool RenderFrame(WRect from, WRect to, float p, float opA, float opB, bool genie, bool vsync = true,
        bool reverse = false)
    {
        if (_srv == null) return false;

        BuildVertices(from, to, p, opA, opB, genie, reverse);
        UploadVertices();

        // backbuffer 和 RTV 都缓存：每帧重新 GetBuffer + CreateRenderTargetView 是纯浪费
        if (_backRtv == null)
        {
            _backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
            _backRtv = _device.CreateRenderTargetView(_backBuffer);
        }
        var back = _backBuffer!;
        var rtv = (ID3D11RenderTargetView?)_msaaRtv ?? _backRtv;

        _context.OMSetRenderTargets(rtv);
        _context.RSSetViewport(new Viewport(0, 0, _width, _height));
        _context.RSSetState(_raster);
        _context.IASetInputLayout(_layout);
        _context.IASetVertexBuffer(0, _vb, (uint)Marshal.SizeOf<Vertex>());
        _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
        _context.VSSetShader(_vs);
        _context.PSSetShader(_ps);
        _context.PSSetShaderResource(0, _srv);
        _context.PSSetSampler(0, _sampler);
        _context.OMSetBlendState(_blend);

        _context.ClearRenderTargetView(rtv, new Color4(0, 0, 0, 0));
        _context.Draw((uint)VertexCount, 0);

        if (_msaaTex != null)
            _context.ResolveSubresource(back, 0, _msaaTex, 0, Format.B8G8R8A8_UNorm);

        if (_wantStats)
        {
            _wantStats = false;
            LastStats = ComputeStats(back);
        }

        // Present(1) 等垂直同步：帧节奏由 DWM 锁定（60Hz 屏 ≈ 16.7ms/帧），比定时器准
        var hr = _swapChain.Present(vsync ? 1u : 0u, PresentFlags.None);
        if (hr.Failure)
        {
            if (!_loggedPresentFailure)
            {
                _loggedPresentFailure = true;
                RunLog.AppendFly($"dcomp: Present failed hr=0x{hr.Code:X8}");
            }
            return hr.Code == Vortice.DXGI.ResultCode.DeviceRemoved.Code
                || hr.Code == Vortice.DXGI.ResultCode.DeviceReset.Code;
        }
        _frame++;

        if (DumpDir != null && _dumpCount <= 20 && _dumpCount % 2 == 0)
            DumpBackBuffer(back, _dumpCount / 2);
        _dumpCount++;

        return true;
    }

    /// <summary>把 backbuffer 回读成 PNG（自检用）。回读会拖慢动画，只前十几帧开。</summary>
    private void DumpBackBuffer(ID3D11Texture2D back, int index)
    {
        try
        {
            var desc = back.Description;
            desc.Usage = ResourceUsage.Staging;
            desc.BindFlags = BindFlags.None;
            desc.CPUAccessFlags = CpuAccessFlags.Read;
            desc.MiscFlags = ResourceOptionFlags.None;

            using var staging = _device.CreateTexture2D(desc);
            _context.CopyResource(staging, back);
            var map = _context.Map(staging, 0, MapMode.Read);
            try
            {
                var stride = (int)map.RowPitch;
                var rowBytes = _width * 4;
                var pixels = new byte[rowBytes * _height];
                for (var y = 0; y < _height; y++)
                    Marshal.Copy(map.DataPointer + y * stride, pixels, y * rowBytes, rowBytes);

                var bmp = BitmapSource.Create(_width, _height, 96, 96, PixelFormats.Pbgra32, null, pixels, rowBytes);
                bmp.Freeze();
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(bmp));
                using var fs = System.IO.File.Create(System.IO.Path.Combine(DumpDir!, $"f{index:00}.png"));
                enc.Save(fs);
            }
            finally
            {
                _context.Unmap(staging, 0);
            }
        }
        catch
        {
            // 转储失败不影响动画本身
        }
    }

    private void BuildVertices(WRect from, WRect to, float p, float opA, float opB, bool genie, bool reverse)
    {
        // 目标区域可能被降采样（_width/_height 是 swapchain 尺寸）：NDC 按目标尺寸归一，
        // 输出经 DComp transform 放大回全尺寸
        var tw = (float)(_targetW > 0 ? _targetW : _width);
        var th = (float)(_targetH > 0 ? _targetH : _height);

        if (genie)
        {
            // 统一按"最小化"方向算形状：win=大矩形（窗口），icon=小矩形（Dock 图标），pm: 0=整窗 → 1=收进图标。
            // 还原就是同一条曲线倒着播（pm = 1-p）。形状只由 (win, icon, pm) 决定，
            // 和图标在窗口左边/右边/正下方都无关——旧版两条边各飞各的，所以图标偏一侧时会被"斜着扯"。
            var win = reverse ? to : from;
            var icon = reverse ? from : to;
            var pm = reverse ? 1f - p : p;
            var opMinA = reverse ? opB : opA;      // 最小化方向的起止透明度
            var opMinB = reverse ? opA : opB;
            BuildGenieVertices(win, icon, pm, opMinA, opMinB, tw, th);
            return;
        }

        float NdcX(double px) => (float)(px / tw * 2.0 - 1.0);
        float NdcY(double py) => (float)(1.0 - py / th * 2.0);

        var fromCx = (float)(from.Left + from.Width / 2);
        var toCx = (float)(to.Left + to.Width / 2);
        var fromHw = (float)(from.Width / 2);
        var toHw = (float)(to.Width / 2);

        // 非 genie：整块矩形平滑过渡（静态呈现 / 交叉淡出 / 兜底）
        var e = Smooth(p);
        var alpha = Lerp(opA, opB, e);
        var cx = Lerp(fromCx, toCx, e);
        var hw = Lerp(fromHw, toHw, e);
        for (var i = 0; i < Rows; i++)
        {
            var r = i / (float)(Rows - 1);
            var y = Lerp((float)(from.Top + r * from.Height), (float)(to.Top + r * to.Height), e);
            var yNdc = NdcY(y);
            _vertices[i * 2] = new Vertex { Pos = new Vector2(NdcX(cx - hw), yNdc), Uv = new Vector2(0, r), Alpha = alpha };
            _vertices[i * 2 + 1] = new Vertex { Pos = new Vector2(NdcX(cx + hw), yNdc), Uv = new Vector2(1, r), Alpha = alpha };
        }
    }

    /// <summary>
    /// Genie 漏斗网格（最小化方向）。
    ///   顶行锚点：yt / cxt / hwt        底行锚点：yb / cxb / hwb
    ///   第 r 行（0=顶、1=底）：y 在两锚点间线性铺开；中心和半宽按 S 曲线 Smooth(r) 从顶过渡到底。
    /// 时间线（GenieLag=0.85 时）：底行在 pm≈0~0.54 内被吸进图标并把漏斗拉长；
    /// 顶行从 pm≈0.46 才开始下滑，到 1.0 到位——前半"拉"、后半"吸"，中间有重叠，所以是连贯的流动。
    /// </summary>
    private void BuildGenieVertices(WRect win, WRect icon, float pm, float opMinA, float opMinB, float tw, float th)
    {
        float NdcX(double px) => (float)(px / tw * 2.0 - 1.0);
        float NdcY(double py) => (float)(1.0 - py / th * 2.0);

        var wcx = (float)(win.Left + win.Width / 2);
        var wt = (float)win.Top;
        var wb = (float)(win.Top + win.Height);
        var whw = (float)(win.Width / 2);
        var icx = (float)(icon.Left + icon.Width / 2);
        var iy = (float)(icon.Top + icon.Height * 0.5);     // 目标高度：图标中心
        var ihw = (float)(icon.Width / 2) * GenieNeck;

        // ==== 模型：整块同步下滑（高度基本不变）→ 底边被图标吞掉 ====
        // GPU 回读帧（f02）证实：上一版让"顶行也跑到图标"，窗口被拉成 2.7 倍长的斜三角尖锥。
        // 全屏窗口底边本来就贴着图标，拉长量极小所以看着没问题；普通窗口就变成一根长锥。
        // 现在：位移量 = 到底边的距离（不是到顶边的距离），高度只压缩 GenieSquash，
        // 越过图标中心的行被钳住 = 被吞掉。窗口始终是"窗口"，只是往下走并被吸进去。
        var wh = (float)Math.Max(1.0, win.Height);
        var shift = Smooth(pm) * ((iy + wh * GenieOver) - wb);
        var yb = wb + shift;
        var yt = yb - wh * (1f - GenieSquash * Smooth(pm));
        var denom = (float)Math.Max(1.0, Math.Abs(iy - wt));
        var bend = Math.Min(1f, pm / GenieBendSpan);

        var alpha = Lerp(opMinA, opMinB, Smooth(Math.Clamp((pm - GenieFadeStart) / (1f - GenieFadeStart), 0f, 1f)));

        for (var i = 0; i < Rows; i++)
        {
            var r = i / (float)(Rows - 1);
            var yScr = Lerp(yt, yb, r);
            if (yScr > iy) yScr = iy;            // 已经滑到图标下方：钳在图标位置（视觉上被吞掉）

            var dist = Math.Clamp((yScr - wt) / denom, 0f, 1f);
            var curve = (1f - MathF.Cos(MathF.PI * dist)) * 0.5f * bend;
            var hw = whw + (ihw - whw) * curve;
            var cx = wcx + (icx - wcx) * curve;

            var yNdc = NdcY(yScr);
            _vertices[i * 2] = new Vertex { Pos = new Vector2(NdcX(cx - hw), yNdc), Uv = new Vector2(0, r), Alpha = alpha };
            _vertices[i * 2 + 1] = new Vertex { Pos = new Vector2(NdcX(cx + hw), yNdc), Uv = new Vector2(1, r), Alpha = alpha };
        }
    }

    private static float Smooth(float t) => t * t * (3 - 2 * t);
    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    private void UploadVertices()
    {
        var mapped = _context.Map(_vb, 0, MapMode.WriteDiscard);
        try
        {
            var span = mapped.AsSpan<Vertex>(VertexCount);
            _vertices.CopyTo(span);
        }
        finally
        {
            _context.Unmap(_vb, 0);
        }
    }

    private string ComputeStats(ID3D11Texture2D back)
    {
        try
        {
            var desc = back.Description;
            desc.Usage = ResourceUsage.Staging;
            desc.BindFlags = BindFlags.None;
            desc.CPUAccessFlags = CpuAccessFlags.Read;
            desc.MiscFlags = ResourceOptionFlags.None;

            using var staging = _device.CreateTexture2D(desc);
            _context.CopyResource(staging, back);
            var map = _context.Map(staging, 0, MapMode.Read);
            try
            {
                var stride = (int)map.RowPitch;
                var buf = new byte[stride * _height];
                Marshal.Copy(map.DataPointer, buf, 0, buf.Length);

                long colored = 0, alphaSet = 0;
                const int step = 4 * 53;
                for (var i = 0; i + 3 < buf.Length; i += step)
                {
                    if (buf[i] != 0 || buf[i + 1] != 0 || buf[i + 2] != 0) colored++;
                    if (buf[i + 3] != 0) alphaSet++;
                }
                var samples = buf.Length / step;
                return $"readback {_width}x{_height} samples={samples} colored={colored} alphaSet={alphaSet}";
            }
            finally
            {
                _context.Unmap(staging, 0);
            }
        }
        catch (Exception ex)
        {
            return "readback failed: " + ex.Message;
        }
    }

    public string ReadBackStats() => LastStats ?? "readback: no frame captured yet";

    public void Dispose()
    {
        try
        {
            // 渲染线程可能在跑动画，先停再释放 GPU 资源
            _stopRequested = true;
            try { _renderThreadExited.Wait(300); } catch (ObjectDisposedException) { }

            lock (_gpuLock)
            {
            _msaaRtv?.Dispose();
            _msaaTex?.Dispose();
            _raster?.Dispose();
            _blend?.Dispose();
            _sampler?.Dispose();
            _layout?.Dispose();
            _vb?.Dispose();
            _ps?.Dispose();
            _vs?.Dispose();
            _srv?.Dispose();
            _texture?.Dispose();
            _target?.Dispose();
            _visual?.Dispose();
            _transform?.Dispose();
            _dcomp?.Dispose();
            _swapChain?.Dispose();
            _context?.Dispose();
            _device?.Dispose();
            }
            if (_hwnd != IntPtr.Zero) Native.DestroyWindow(_hwnd);
        }
        catch
        {
            // 退出阶段释放失败不影响进程结束
        }
        _hwnd = IntPtr.Zero;
    }
}
