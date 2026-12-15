using System.Buffers;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DXGI;
using Vortice.Mathematics;
using WRect = System.Windows.Rect;

namespace MacDockPrototype;

/// <summary>一个代理（窗口快照）或应用角标的静态描述。矩形是屏幕物理像素。</summary>
internal struct StageQuad
{
    public int Id;             // 稳定 id：同一个 id 换目标矩形 = 弹簧从当前位置滑过去
    public int TexKey;
    public double X, Y, W, H;              // 目标矩形
    public bool HasFrom;                   // 新建时代理从 From 出发；false = 直接出现在目标处
    public double FromX, FromY, FromW, FromH;
    public double Alpha;                   // 目标不透明度
    public double FromAlpha;               // 新建时的起始不透明度（做淡入）
    /// <summary>这次淡入淡出用多少毫秒（0 = 默认 AlphaDurMs）。揭示真窗口时代理要短促地退场。</summary>
    public double AlphaMs;
    public double DelayMs;                 // 起始前先原地停这么久（stagger / 等真窗口先撤）
    /// <summary>
    /// 已存在的代理改目标矩形时的延迟（毫秒）：卡片列重排用。
    /// 切换时先让代理飞、静态卡晚一拍再落位，整列不会和飞行同时抖。
    /// </summary>
    public double MoveDelayMs;
    /// <summary>透视倾斜量 0..1（1 = 卡片列里那种"侧身"；0 = 正对屏幕）。</summary>
    public double Tilt;
    /// <summary>新建时代理的起始倾角（false = 直接落在目标角度上）。</summary>
    public bool HasFromTilt;
    public double FromTilt;
    /// <summary>
    /// 新建时代理的起始展开倍率（0 或 1 = 不展开）。被点中的那张卡起飞时还是悬停放大的样子，
    /// 飞行途中才收到 1 —— 直接从原尺寸起飞就是"点一下，那张卡先缩一下"。
    /// </summary>
    public double FromExpand;
    /// <summary>这一张的弹簧角频率（0 = 用默认 OmegaMove）。入场代理用更快的弹簧换更短的死区。</summary>
    public double Omega;
    /// <summary>入场代理（卡片列→舞台）：到位即触发 EnterDone，UI 线程用它提前揭示真窗口（12-06f）。</summary>
    public bool NeedEnter;
    public double RadiusPx, ShadowPx, ShadowAlpha;
    /// <summary>
    /// 正对屏幕（透视 0）时的圆角（物理像素）；负数 = 沿用 RadiusPx 不变。
    /// 卡片列里是 macOS 那种 10dip 圆角；飞上舞台盖住真窗口时要收敛成真窗口自己的圆角
    /// （Win10 直角 / Win11 系统圆角），否则撤代理时四角会变一下。
    /// </summary>
    public double RadiusEndPx;
    /// <summary>画序：小的先画（被后画的盖住）。悬停的卡片抬到别的卡片上面。</summary>
    public int Z;
    /// <summary>是否参与命中测试（只有卡片吃点击/悬停，角标和背景一律穿透）。</summary>
    public bool HitTest;
    /// <summary>左下角应用角标：IconTexKey = 0 表示这张卡没有角标。</summary>
    public int IconTexKey;
    /// <summary>角标边长 = 卡片宽度 × 这个比例（跟随卡片动画一起走，所以只存比例不存矩形）。</summary>
    public double IconRatio;
    /// <summary>角标圆角 = 角标边长 × 这个比例。</summary>
    public double IconRadiusRatio;
    /// <summary>
    /// 卡片右上角的 ✕（关闭）贴图：0 = 这张卡没有 ✕（飞行代理、舞台上正盖着真窗口的卡都没有）。
    /// 平时不显示，指针移到卡片右上角那一小块才淡入 —— 显隐由渲染线程按指针位置自己驱动。
    /// </summary>
    public int CloseTexKey;
    /// <summary>指针压在 ✕ 上时的贴图（macOS 红）。0 = 不变色。</summary>
    public int CloseHotTexKey;
    /// <summary>✕ 边长 = 卡片宽度 × 这个比例（卡片悬停放大时一起放大）。</summary>
    public double CloseRatio;
    /// <summary>
    /// 贴在卡片上的子图（应用组卡片用：成员窗口的贴纸 + 底部成员图标）。
    /// 用"相对卡片显示矩形的归一化坐标"表示，所以卡片悬停放大、整列重排、避让位移时
    /// 贴纸自动跟着走，不需要调度器每帧重算。见 <see cref="DrawLayer"/>。
    /// </summary>
    public StageDecal[]? Decals;
}

/// <summary>
/// 一张贴在卡片上的小图。归一化坐标是"相对父卡片当帧显示矩形"的 0..1，
/// 绘制时乘上父卡片实际矩形的宽高，再走父卡片同一个透视变换 —— 所以它是"贴在那张斜卡片上"的。
/// </summary>
internal struct StageDecal
{
    public int TexKey;
    public double U0, V0, U1, V1;
    /// <summary>这一块自己的不透明度（再乘父卡片的）。未运行的成员图标用 0.4 左右。</summary>
    public double Alpha;
    /// <summary>true = 认纹理自身的 alpha（图标四角透明）；false = 当不透明图（窗口快照）。</summary>
    public bool TexAlpha;
    /// <summary>圆角 / min(宽,高)。0 = 直角。</summary>
    public double RadiusRatio;
}

/// <summary>一次完整的舞台场景（不可变；UI 线程构建，渲染线程整份读取）。</summary>
internal sealed class StageScene
{
    public int BackdropTexKey;                 // 0 = 不画背景
    public double BackdropAlpha = 1;
    public List<StageQuad> Back = new();       // 画在背景层（所有应用窗口下面）
    public List<StageQuad> Above = new();      // 画在过渡层（TOPMOST，盖住真窗口）
}

/// <summary>
/// 台前调度的 GPU 渲染层。
///
/// 两个窗口、两个 swapchain，共用一个 D3D 设备和一个渲染线程：
///  · 背景层（非 TOPMOST，锚在所有应用窗口下面、桌面上面）：模糊桌面 + 右侧堆叠里的静态快照；
///  · 过渡层（TOPMOST、点击穿透）：只在交接/滑入期间画"正在动的代理"，用来盖住正在重绘的真窗口。
///
/// 为什么必须是两层：舞台上的真窗口必须压在背景层之上（否则被背景糊掉），
/// 而交接时又必须有东西盖在真窗口之上（否则真窗口没画完的那几帧会露黑）。这两件事一个 z 序做不到。
///
/// 圆角和阴影在像素着色器里用 SDF 做（不开 MSAA）：全屏 4K swapchain 上 MSAA 的填充量不可接受，
/// 而 SDF 抗锯齿只需要 1px 的边缘过渡。
/// </summary>
internal sealed class StageLayer : IDisposable
{
    // 注意：这段着色器里绝对不能出现非 ASCII 字符（连注释也不行）——
    // D3DCompiler 把源码当 ANSI 读，中文注释会让它报 "unexpected end of file"。
    private const string Hlsl = @"
struct VSIn  { float2 pos : POSITION; float2 uv : TEXCOORD0; float4 g : TEXCOORD1; float4 a : TEXCOORD2; float4 b : TEXCOORD3; };
struct VSOut { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; float4 g : TEXCOORD1; float4 a : TEXCOORD2; float4 b : TEXCOORD3; };

VSOut VSMain(VSIn i)
{
    VSOut o;
    o.pos = float4(i.pos, 0.0f, 1.0f);
    o.uv  = i.uv;
    o.g   = i.g;
    o.a   = i.a;
    o.b   = i.b;
    return o;
}

Texture2D    tex0  : register(t0);
SamplerState samp0 : register(s0);

// Signed distance to a rounded rect: negative inside, positive outside.
float sdRoundRect(float2 p, float2 halfSize, float r)
{
    float2 q = abs(p - halfSize) - (halfSize - r);
    return length(max(q, 0.0f)) + min(max(q.x, q.y), 0.0f) - r;
}

float4 PSMain(VSOut i) : SV_Target
{
    // g.xy = pixel offset from the content rect's top-left; g.zw = content rect size
    // a.x = content alpha; a.y = shadow alpha; a.z = corner radius; a.w = shadow blur
    float2 size = max(i.g.zw, float2(1.0f, 1.0f));
    float r = min(i.a.z, min(size.x, size.y) * 0.5f);
    float d = sdRoundRect(i.g.xy, size * 0.5f, r);
    float cover = saturate(0.5f - d);                 // 1px anti-aliased content coverage

    float blur = max(i.a.w, 0.001f);
    float ds = sdRoundRect(i.g.xy - float2(0.0f, blur * 0.6f), size * 0.5f, r);
    float sh = i.a.y * saturate(1.0f - ds / blur);
    sh = sh * sh * (3.0f - 2.0f * sh);                // soften the falloff
    // Shadow must only appear OUTSIDE the content shape. The SDF is negative inside,
    // so saturate(1 - ds/blur) saturates to 1 there: while the quad is semi-transparent
    // (the 90ms proxy fade-out) that pure-black layer is mixed in as sh*(1-ca), making
    // the blend a*tex + (1-a)*(1-sh)*bg -- the background loses sh of its weight and the
    // whole window rect darkens by ~10% for the duration of the fade. Static cards have
    // ca=1, which is why this is invisible everywhere except during the cross-fade.
    sh *= (1.0f - cover);

    // Proxy textures are opaque window screenshots: do NOT multiply by the texture's
    // own alpha - GDI bitmaps often leave it at 0, which would make the whole card vanish.
    // b.x = 1 means this quad is an app icon: respect the texture alpha (icons have
    // transparent corners). Icon textures are uploaded premultiplied (Pbgra32), so
    // rgb * (coverage * alpha) is already the correct premultiplied color in both cases.
    float4 s = tex0.Sample(samp0, i.uv);
    float ta = i.b.x > 0.5f ? s.a : 1.0f;
    float ca = cover * i.a.x * ta;
    float outA = ca + sh * (1.0f - ca);
    // Premultiplied output: the shadow is pure black (rgb = 0).
    return float4(s.rgb * cover * i.a.x, outA);
}
";

    [StructLayout(LayoutKind.Sequential)]
    private struct Vertex
    {
        public Vector2 Pos;
        public Vector2 Uv;
        public Vector4 G;
        public Vector4 A;
        public Vector4 B;
    }

    /// <summary>
    /// 一张卡片的透视变换：绕卡片中心的竖轴转一个角度，投影到屏幕上。
    /// 角标和卡片共用同一个变换，所以角标是"贴在那张斜卡片上"的，不会和卡片边缘错位。
    /// 局部坐标 (lx, ly) 以卡片左上角为原点，单位是卡片自己的像素。
    /// </summary>
    private readonly struct TiltXform
    {
        public readonly double Cx, Cy, W, H, Cos, Sin, Focal;

        public TiltXform(double cx, double cy, double w, double h, double cos, double sin, double focal)
        {
            Cx = cx; Cy = cy; W = w; H = h; Cos = cos; Sin = sin; Focal = focal;
        }

        public bool Tilted => Sin != 0;

        /// <summary>局部坐标 → 屏幕物理像素。dx&gt;0（靠右）的一侧更远 → 更小。</summary>
        public void Project(double lx, double ly, out double px, out double py)
        {
            var dx = lx - W / 2.0;
            var dy = ly - H / 2.0;
            var s = Sin == 0 ? 1.0 : Focal / (Focal + dx * Sin);
            px = Cx + dx * Cos * s;
            py = Cy + dy * s;
        }
    }

    private sealed class TexEntry
    {
        public ID3D11Texture2D? Tex;
        public ID3D11ShaderResourceView? Srv;
        public int W, H;
        /// <summary>这张纹理建的时候带不带 mip 链：同 key 换 mip 配置必须重建，不能只 Update。</summary>
        public bool Mips;
        /// <summary>这张纹理占的显存（含 mip，估算）：调度器用它控制高清纹理的总量。</summary>
        public long Bytes;
    }

    /// <summary>每个代理的运行期动画状态（按 Id 索引；换目标矩形时弹簧从当前值接着走）。</summary>
    private sealed class QuadRt
    {
        public int Id;
        public bool Above;
        public int TexKey;
        public double X, Y, W, H;
        public double Vx, Vy, Vw, Vh;
        public double TX, TY, TW, TH;
        public double Tilt, VTilt, TTilt;
        public double Omega;
        public double Alpha, FromAlpha, ToAlpha, AlphaStart, AlphaDur;
        public double StartAt;
        public bool Started;
        /// <summary>
        /// 待生效的新目标（&gt;= 0 = 到 StagedAt 这一刻才交给弹簧）。给"等他先飞完、我再落位"用：
        /// 卡片列的静态卡在切换时不是立刻跟着重排，而是原地等一拍再滑到新槽位。
        /// </summary>
        public double StagedAt = -1;
        public double StagedX, StagedY, StagedW, StagedH, StagedTilt;
        public double RadiusPx, ShadowPx, ShadowAlpha;
        /// <summary>正对屏幕时的圆角（负数 = 沿用 RadiusPx）。见 StageQuad.RadiusEndPx。</summary>
        public double RadiusEndPx = -1;
        public int Z;
        public bool HitTest;
        public int IconTexKey;
        public double IconRatio, IconRadiusRatio;
        public int CloseTexKey;
        public int CloseHotTexKey;
        public double CloseRatio;
        /// <summary>贴在卡片上的子图（组卡片的成员贴纸 / 成员图标），见 <see cref="StageQuad.Decals"/>。</summary>
        public StageDecal[]? Decals;
        /// <summary>右上角 ✕ 的显示度 0..1：指针挪到卡片右上角才淡入，移开就淡出。</summary>
        public double CloseAlpha;
        /// <summary>指针正压在 ✕ 上（用红贴图）。</summary>
        public bool CloseHot;
        /// <summary>✕ 在屏幕上的中心与边长（渲染线程每帧算，UI 线程点选用）。</summary>
        public double CloseCx, CloseCy, ClosePx;
        public bool Seen;
        public bool Animating;
        /// <summary>
        /// 宽松的"视觉到位"：还差 ≤1.5px、速度 &lt; 15px/s —— 人眼已经看不出在动。
        /// 换层 / 揭示真窗口只看它（严格阈值 0.3px 那一段是看不见的蠕动，白等约 100ms）。
        /// 精确落位、悬停、避让、整列重排仍然按严格阈值，不受影响。
        /// </summary>
        public bool SettledLoose;
        /// <summary>入场代理：到位后配合 _enterPending 触发 EnterDone（渲染线程读）。</summary>
        public bool NeedEnter;
        /// <summary>悬停展开倍率（1 = 原大小）。展开在渲染线程里做：卡片跟着指针连续变化。</summary>
        public double Expand = 1, VExpand;
        /// <summary>拖拽避让量 0..1（0 = 原位，1 = 完全滑出屏幕）。弹簧驱动。</summary>
        public double Dg, VDg;
        /// <summary>
        /// 悬停展开把邻卡推开的方向偏移。目标值每帧由 ComputeHoverPush 重算，实际值由弹簧追：
        /// 以前目标一变就一帧硬跳（点下卡片那一下悬停消失，邻卡在一帧内弹回原位）。
        /// </summary>
        public double PushY, VPushY, PushTarget;
    }

    private sealed class LayerTarget
    {
        public IntPtr Hwnd;
        /// <summary>本层在屏幕上的矩形（物理像素）。背景层只盖缩略图列，过渡层盖整个虚拟屏。</summary>
        public int X, Y, W, H;
        public IDXGISwapChain1? Swap;
        public ID3D11Texture2D? Buf;
        public ID3D11RenderTargetView? Rtv;
        public IDCompositionTarget? Target;
        public IDCompositionVisual? Visual;
        public bool Dirty;
        public bool Visible;
        public bool Animating;
    }

    /// <summary>
    /// 一帧最多画多少个 quad。12-13 从 96 提到 160：应用组卡片除了底板，还要画
    /// 成员窗口贴纸（每成员最多 3 张）+ 底部一排成员图标（最多 5 个），
    /// 十几张卡里混两三个组就接近旧上限了。顶点缓冲只有 160×6×20 ≈ 19KB，抬上去不心疼。
    /// </summary>
    private const int MaxQuads = 160;
    private const int VertCapacity = MaxQuads * 6;
    /// <summary>
    /// 代理纹理宽度上限（像素）。卡片列里的卡只有 ~300px 宽，但"从卡片飞上舞台"的那张代理
    /// 要盖住整扇真窗口（4K/175% 下约 3000px）—— 1280 的上限会让它在舞台尺寸上发虚，
    /// 淡出时读成"缩略图换真窗口"。提到 2560：揭示真窗口后会用当前内容重抓一张（见 StageManager）。
    /// </summary>
    private const int MaxTexWidth = 2560;
    private const double OmegaMove = 46;
    private const double AlphaDurMs = 150;
    /// <summary>悬停卡片放大倍率（对齐 macOS：悬停的缩略图显著变大、向侧面展开）。</summary>
    internal const double HoverExpand = 1.12;
    /// <summary>
    /// 堆叠卡片的最大倾斜角（弧度）。macOS 的堆叠缩略图是"侧过身"的：靠屏幕那一侧的边缘更远、更矮。
    /// 左列时右缘（朝舞台那面）更远；右列时反过来，由 tilt 的符号决定。
    ///
    /// 12-06 用户反馈"整个缩略图都挤变形了"：原来的 15°/1.55 让近侧边比远侧边高约 14%，
    /// 梯形太夸张。改成 11°/2.5 → 高度差约 6.7%，倾斜感在、内容不再被挤扁。
    /// </summary>
    private const double MaxTiltRad = 11.0 * Math.PI / 180.0;
    /// <summary>透视焦距系数：焦距 = 卡片对角线 × 这个数。越小透视越明显。</summary>
    private const double TiltFocal = 2.5;

    private readonly Vertex[] _verts = new Vertex[VertCapacity];
    private readonly int[] _quadTex = new int[MaxQuads];
    private int _vertCount;

    private readonly Dictionary<int, TexEntry> _textures = new();
    private readonly Dictionary<int, QuadRt> _rts = new();
    private readonly object _gpuLock = new();
    private readonly object _sceneLock = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private StageScene _scene = new();
    private List<StageQuad>? _pinnedAbove;
    private bool _sceneDirty = true;

    private ID3D11Device _device = null!;
    private ID3D11DeviceContext _context = null!;
    private IDCompositionDevice _dcomp = null!;
    private ID3D11VertexShader _vs = null!;
    private ID3D11PixelShader _ps = null!;
    private ID3D11Buffer _vb = null!;
    private ID3D11SamplerState _sampler = null!;
    private ID3D11BlendState _blend = null!;
    private ID3D11RasterizerState _raster = null!;
    private ID3D11InputLayout _layout = null!;

    private readonly LayerTarget _back = new();
    private readonly LayerTarget _fly = new();

    private Dispatcher? _ui;
    private Thread? _thread;
    private volatile bool _stopRequested;
    private bool _wasAnimating;
    private long _frameSeq;
    private long _sceneGen;
    private long _renderedGen;
    private readonly ManualResetEventSlim _frameSignal = new(false);
    private long _errAt;

    private int _vx, _vy, _vw, _vh;
    /// <summary>缩略图列在哪一侧（决定透视的"侧身"方向和角标挂哪一角）。</summary>
    private bool _right;
    /// <summary>
    /// 背景层的留白（物理像素）：_pad = 阴影 + 悬停展开（靠屏幕外那侧和上下），_badge = 角标外悬量，
    /// _stagePad = 靠舞台那侧到舞台边线。换边时用它们重算背景层的 X。
    /// </summary>
    private int _pad, _badge, _stagePad;
    /// <summary>
    /// 避让会话期间背景层被抬到了 TOPMOST：缩略图滑回来时必须压在应用窗口上面，还得能点选。
    /// 会话结束（指针离开列附近 + 整列已滑回原位）才放回"所有应用窗口下面"。
    /// </summary>
    private volatile bool _topRaised;
    /// <summary>有别的应用界面压在缩略图列上（窗口挪过来 / 最大化 / 全屏）。由调度器推过来。</summary>
    private volatile bool _covered;
    /// <summary>
    /// 压着列的是铺满整个显示器的无边框窗口（全屏视频 / 自己铺满的界面 / 截图工具的遮罩）。
    /// 这种时候鼠标靠近也不弹回来：弹回来就是缩略图盖在人家贴边的按钮上（12-12 用户反馈"边缘按钮点不动"）。
    /// </summary>
    private volatile bool _fullscreenCovered;

    /// <summary>
    /// 告诉渲染层"缩略图列现在被应用界面压着"。可以在后台线程调用。
    /// <paramref name="fullscreenCovered"/> = 压着的是整屏无边框窗口，鼠标靠近也不弹回来。
    /// </summary>
    public void SetStackCovered(bool covered, bool fullscreenCovered = false)
    {
        fullscreenCovered &= covered;
        if (covered == _covered && fullscreenCovered == _fullscreenCovered) return;
        _covered = covered;
        _fullscreenCovered = fullscreenCovered;
        _wake.Set();
        RunLog.AppendFly($"stage: stack covered={covered}{(fullscreenCovered ? " (fullscreen)" : "")}");
    }

    /// <summary>
    /// "左键按着、而且确实在挪窗口"的判定，调度器提供；渲染线程每次判避让时调它。
    /// 不设置 = 只看左键状态。
    /// </summary>
    private Func<bool>? _isDrag;

    public void SetDragDetector(Func<bool>? isDrag) => _isDrag = isDrag;

    /// <summary>
    /// 工作区变了（Dock 注册/注销 AppBar）之后调用：shell 会把一些伸出工作区的窗口对到工作区边上
    /// （Dock 条就被这么挪过），图层窗口也可能被挪。按我们自己记的位置摆回去（没被挪就什么都不做）。
    /// 只挪位置不改大小：swapchain 尺寸是定死的，resize 会卡 86~133ms。
    /// </summary>
    public void ReassertBounds()
    {
        try
        {
            if (_back.Hwnd != IntPtr.Zero && Native.GetWindowRect(_back.Hwnd, out var b) &&
                (b.Left != _back.X || b.Top != _back.Y))
                Native.SetWindowPos(_back.Hwnd, IntPtr.Zero, _back.X, _back.Y, 0, 0,
                    0x0001 | 0x0004 | 0x0010);   // SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE
            if (_fly.Hwnd != IntPtr.Zero && Native.GetWindowRect(_fly.Hwnd, out var f) &&
                (f.Left != _fly.X || f.Top != _fly.Y))
                Native.SetWindowPos(_fly.Hwnd, IntPtr.Zero, _fly.X, _fly.Y, 0, 0,
                    0x0001 | 0x0004 | 0x0010);
        }
        catch { /* 摆不回去也不影响下一帧渲染 */ }
    }

    /// <summary>
    /// 背景层左上角的 X（物理像素）。靠屏幕外那侧留 _pad + _badge（角标悬在卡片靠外那一边的外侧），
    /// 靠舞台那侧留 _stagePad：左列时窗口右缘 = 卡片右缘 + _stagePad，右列时窗口左缘 = 卡片左缘 - _stagePad。
    /// </summary>
    private int BackX(StageLayout layout) => layout.Right
        ? (int)Math.Floor(layout.CardLeft + layout.CardWidth) + _pad + _badge - _back.W
        : (int)Math.Floor(layout.CardLeft - _pad - _badge);

    /// <summary>最新场景里"能吃点击的卡片矩形"（屏幕物理像素）+ 对应 id。渲染线程写、UI 线程读。</summary>
    private readonly object _hitLock = new();
    private (int Id, WRect Rect)[] _hitCards = Array.Empty<(int, WRect)>();
    /// <summary>
    /// 当前"已经显出来的右上角 ✕"热区（屏幕物理像素）。和 _hitCards 一样每帧刷新：
    /// 只有淡入超过一半的 ✕ 才进这张表，避免用户刚把鼠标扫过角落就误关窗口。
    /// </summary>
    private (int Id, WRect Rect)[] _hitCloses = Array.Empty<(int, WRect)>();
    private int _hoverId;
    private bool _trackingLeave;
    /// <summary>指针上一次是不是在背景层（缩略图列）范围内：用来在"离开"那一下叫醒渲染线程收 ✕。</summary>
    private bool _ptWasIn;
    private long _ptWakeAt;
    /// <summary>还有 ✕ 亮着（渲染线程读，钩子线程用它决定"指针离开列也要叫醒一次"）。</summary>
    private volatile bool _closeVisible;
    /// <summary>绘制排序用的复用列表（每帧不清空重建会产生 GC，动画期间 60fps）。</summary>
    private readonly List<QuadRt> _drawOrder = new();

    public IntPtr BackHwnd => _back.Hwnd;
    public IntPtr FlyHwnd => _fly.Hwnd;
    public bool IsAnimating { get; private set; }
    /// <summary>已渲染的帧数（只增）。切换流程用它统计"这次动画一共画了多少帧"，限帧前后对比用。</summary>
    public long FrameSeq => Interlocked.Read(ref _frameSeq);

    /// <summary>背景层空白处被点到（屏幕物理像素）。在创建窗口的线程（UI 线程）上回调。</summary>
    public event Action<int, int>? Click;
    /// <summary>悬停的卡片 id 变了（0 = 没有悬停）。UI 线程回调。</summary>
    public event Action<int>? HoverChanged;
    /// <summary>
    /// 点了卡片右上角的 ✕：参数是卡片 id。UI 线程回调（WndProc 就在 UI 线程）。
    /// 真正的关窗由调度器做（它才知道 id 对应的 hwnd）—— 这里只负责"点中了"。
    /// </summary>
    public event Action<int>? CloseRequested;
    /// <summary>
    /// 右键点了卡片（屏幕物理像素）。12-13：应用组的"加入/移出/解散"都从这里进。
    /// 这里只报"点在哪个坐标"，由调度器命中卡片、组织菜单项，Dock 窗口负责弹出。
    /// </summary>
    public event Action<int, int>? CardMenu;
    /// <summary>一段动画收敛（所有弹簧到位、所有淡入淡出走完）时回调一次。</summary>
    public event Action? Settled;

    /// <summary>
    /// 入场代理（卡片列 → 舞台）到位：不用等整场动画收敛，UI 线程用这个决定何时揭示真窗口
    /// （12-06f：切换时长压缩到一半的主开关 —— 以前要等两组弹簧全收敛才揭示，可见过程太长）。
    /// </summary>
    public event Action? EnterDone;

    /// <summary>还有入场代理在飞（true = UI 线程可以挂 EnterDone 等）。</summary>
    public bool HasPendingEnter => _enterPending;

    /// <summary>
    /// 过渡层（盖在真窗口上面那一层）里的代理是不是都落定了 —— 换层前用。
    /// 只看 Above：背景层卡片列的重排慢一档、时间长一点，但它不影响"代理和静态卡重影"，
    /// 所以换层不该等它（等它会把"揭示真窗口"推迟到 400ms 以上，只见代理不动）。
    /// </summary>
    // Only the render thread enumerates the live animation dictionary here.
    private long _strictSettledGen = -1, _looseSettledGen = -1;
    public bool AboveSettled(bool loose = false)
    {
        var done = loose ? Interlocked.Read(ref _looseSettledGen) : Interlocked.Read(ref _strictSettledGen);
        return done == Interlocked.Read(ref _sceneGen);
    }

    private void PublishSettled(long gen)
    {
        bool strict = true, loose = true;
        foreach (var rt in _rts.Values)
        {
            if (!rt.Above) continue;
            if (!rt.Started || rt.StagedAt >= 0) { strict = loose = false; break; }
            if (!rt.Animating) continue;
            strict = false;
            if (!rt.SettledLoose) { loose = false; break; }
        }
        Interlocked.Exchange(ref _strictSettledGen, strict ? gen : -1);
        Interlocked.Exchange(ref _looseSettledGen, loose ? gen : -1);
    }

    /// <summary>入场代理是否还没到位（UI 线程提交场景时置位，渲染线程清零）。仅对 NeedEnter 的代理计时。</summary>
    private volatile bool _enterPending;

    // ---------------- 生命周期 ----------------

    public bool Initialize(Dispatcher ui, StageLayout layout)
    {
        try
        {
            _ui = ui;
            _vx = (int)layout.Virtual.Left;
            _vy = (int)layout.Virtual.Top;
            _vw = Math.Max(16, (int)layout.Virtual.Width);
            _vh = Math.Max(16, (int)layout.Virtual.Height);
            _right = layout.Right;

            // 过渡层盖整个虚拟屏（代理要飞到舞台上）。
            _fly.X = _vx; _fly.Y = _vy; _fly.W = _vw; _fly.H = _vh;
            // 背景层只盖缩略图列：卡片只占屏幕一条，4K 全屏 swapchain 每帧要合成 830 万像素，
            // 缩到列宽之后只有 ~1/7。命中判定范围也跟着小一圈。
            //
            // 尺寸对左右两边是同一个值（列宽、列高、两侧留白都跟贴哪一侧无关），只有 X 不同 ——
            // 所以换边时整块平移窗口就行，swapchain 一次定死永不 resize（resize 会冻结 86~133ms）。
            _pad = (int)Math.Ceiling(layout.ShadowReserve);
            _badge = (int)Math.Ceiling(layout.BadgeSize * (StageLayout.BadgeOverhang + 0.1));
            // 靠屏幕外的那一侧留 _pad + _badge（阴影、悬停展开、角标悬出）；靠舞台的那一侧只留到
            // 舞台边线（12-12）。这层窗口里没画卡片的像素并不"穿透"：WM_NCHITTEST 回 HTTRANSPARENT
            // 只会接着问本线程里压在下面的窗口，传不到别的进程 —— 窗口矩形盖住哪里，哪里的点击就被吃掉。
            // 以前两侧各留 _pad，右缘到 x=483，压进舞台 114px：贴着列放的窗口，左缘的按钮（浏览器后退
            // 之类）落在这一条里就点不动，挪远一点才点得到。卡片朝舞台那侧的阴影是 35px 渐隐，
            // 截在边线（31px）处透明度只剩 ~1.6%，看不出切边。
            _stagePad = (int)Math.Floor(layout.StageMargin);
            _back.W = (int)Math.Ceiling(layout.CardWidth) + _pad + _badge + _stagePad;
            _back.H = (int)Math.Ceiling(layout.ColumnBottom - layout.ColumnTop) + _pad * 2;
            _back.X = BackX(layout);
            _back.Y = (int)Math.Floor(layout.ColumnTop) - _pad;

            CreateWindows();
            if (_back.Hwnd == IntPtr.Zero || _fly.Hwnd == IntPtr.Zero) return false;
            CreateDevice();
            CreatePipeline();
            BindComposition();
            _thread = new Thread(RenderLoop)
            {
                IsBackground = true,
                Name = "dcomp-stage-render",
                Priority = ThreadPriority.AboveNormal,
            };
            _thread.Start();
            RunLog.AppendFly($"stage: layer ready virtual={_vw}x{_vh}@{_vx},{_vy} " +
                             $"back={_back.W}x{_back.H}@{_back.X},{_back.Y}");
            return true;
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("stage: layer init failed " + ex);
            Dispose();
            return false;
        }
    }

    private Native.WndProcDelegate? _wndProc;

    private void CreateWindows()
    {
        const int WS_POPUP = unchecked((int)0x80000000);
        const int WS_EX_NOREDIRECTIONBITMAP = 0x00200000;
        const int WS_EX_TOPMOST = 0x00000008;
        const int WS_EX_TRANSPARENT = 0x00000020;
        const int WS_EX_NOACTIVATE = 0x08000000;
        const int WS_EX_TOOLWINDOW = 0x00000080;

        var className = "MacDockStage_" + Environment.ProcessId;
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
            RunLog.AppendFly($"stage: RegisterClassEx failed err={Marshal.GetLastWin32Error()}");

        // 背景层：要收点击（点堆叠 = 切换），所以不能点穿透，也不能抢焦点。
        // 12-06 起它只盖缩略图列（不再全屏），12-12 起靠舞台一侧只留到舞台边线：舞台里的点击都归应用窗口。
        _back.Hwnd = Native.CreateWindowExW(
            WS_EX_NOREDIRECTIONBITMAP | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW,
            className, "", WS_POPUP, _back.X, _back.Y, _back.W, _back.H,
            IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
        // 过渡层：TOPMOST + 点击穿透，只负责"盖住正在重绘的真窗口"。
        _fly.Hwnd = Native.CreateWindowExW(
            WS_EX_NOREDIRECTIONBITMAP | WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW,
            className, "", WS_POPUP, _fly.X, _fly.Y, _fly.W, _fly.H,
            IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);

        if (_back.Hwnd == IntPtr.Zero || _fly.Hwnd == IntPtr.Zero)
        {
            RunLog.AppendFly($"stage: CreateWindowEx failed err={Marshal.GetLastWin32Error()}");
            return;
        }
        try { VirtualDesktop.RegisterHandle(_back.Hwnd); } catch { }
        try { VirtualDesktop.RegisterHandle(_fly.Hwnd); } catch { }
    }

    private IntPtr OnWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        const int WM_NCHITTEST = 0x0084;
        const int WM_MOUSEACTIVATE = 0x0021;
        const int WM_LBUTTONDOWN = 0x0201;
        const int WM_RBUTTONUP = 0x0205;
        const int WM_MOUSEMOVE = 0x0200;
        const int WM_MOUSELEAVE = 0x02A3;

        if (hWnd == _fly.Hwnd)
        {
            if (msg == WM_NCHITTEST) return new IntPtr(-1);        // HTTRANSPARENT
            if (msg == WM_MOUSEACTIVATE) return new IntPtr(3);     // MA_NOACTIVATE
            return Native.DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        if (msg == WM_MOUSEACTIVATE) return new IntPtr(3);         // 点了也别抢焦点

        // 只有卡片本身吃鼠标，其余地方一律回 HTTRANSPARENT。注意它不是"穿透给下面的窗口"：
        // 系统只接着问本线程里压在下面的窗口（这儿没有），传不到别的进程 —— 意思是"这一下不处理"。
        // 点在卡片缝隙里不能当成点卡片，否则用户"在主应用里点东西，反而变成了切换应用"。
        // 也正因为空白处是吃点击而不是穿透，窗口矩形本身不能压到舞台上（见 Initialize，12-12）。
        if (msg == WM_NCHITTEST)
        {
            // WM_NCHITTEST 的 lParam 是屏幕坐标（本窗口无边框，客户区起点就是 _back.X,_back.Y）
            var sx = (short)(lParam.ToInt64() & 0xFFFF);
            var sy = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
            return new IntPtr(HitCard(sx, sy) != 0 ? 1 : -1);       // HTCLIENT / HTTRANSPARENT
        }

        if (msg == WM_MOUSEMOVE)
        {
            var sx = _back.X + (short)(lParam.ToInt64() & 0xFFFF);
            var sy = _back.Y + (short)((lParam.ToInt64() >> 16) & 0xFFFF);
            UpdateHover(HitCard(sx, sy));
            if (!_trackingLeave)
            {
                // 只有卡片吃鼠标，移到卡片外面就收不到消息了，靠 TME_LEAVE 清掉悬停
                _trackingLeave = true;
                var tme = new Native.TRACKMOUSEEVENT
                {
                    cbSize = Marshal.SizeOf<Native.TRACKMOUSEEVENT>(),
                    dwFlags = 0x00000002,          // TME_LEAVE
                    hwndTrack = hWnd,
                };
                Native.TrackMouseEvent(ref tme);
            }
            return IntPtr.Zero;
        }

        if (msg == WM_MOUSELEAVE)
        {
            _trackingLeave = false;
            UpdateHover(0);
            return IntPtr.Zero;
        }

        if (msg == WM_LBUTTONDOWN)
        {
            var x = (short)(lParam.ToInt64() & 0xFFFF);
            var y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
            var sx = _back.X + x;
            var sy = _back.Y + y;
            // 右上角 ✕ 优先：它压在卡片里，不先判的话点 ✕ 会变成"切换到这个窗口"
            var closeId = HitClose(sx, sy);
            if (closeId != 0)
            {
                try { CloseRequested?.Invoke(closeId); } catch { }
                return IntPtr.Zero;
            }
            try { Click?.Invoke(sx, sy); } catch { }
            return IntPtr.Zero;
        }

        // 右键卡片 = 上下文菜单（12-13：应用组的加入/移出/解散）。
        // 落在卡片之外的一律回 DefWindowProc：WM_NCHITTEST 那边已经把它们判成 THTRANSPARENT，
        // 系统不会把这类点击派到本窗口，这里只是兜底。
        if (msg == WM_RBUTTONUP)
        {
            var x = (short)(lParam.ToInt64() & 0xFFFF);
            var y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
            var sx = _back.X + x;
            var sy = _back.Y + y;
            if (HitCard(sx, sy) != 0)
            {
                try { CardMenu?.Invoke(sx, sy); } catch { }
                return IntPtr.Zero;
            }
        }
        return Native.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    /// <summary>屏幕坐标命中的卡片 id（0 = 没命中）。只看卡片本身，角标和空白都算穿透。</summary>
    private int HitCard(int sx, int sy)
    {
        (int Id, WRect Rect)[] cards;
        lock (_hitLock) cards = _hitCards;
        for (var i = cards.Length - 1; i >= 0; i--)
        {
            var r = cards[i].Rect;
            if (sx >= r.Left && sx <= r.Right && sy >= r.Top && sy <= r.Bottom) return cards[i].Id;
        }
        return 0;
    }

    /// <summary>UI 线程用：屏幕坐标命中的卡片 id（含悬停展开后的实际矩形）。</summary>
    public int HitCardId(int sx, int sy) => HitCard(sx, sy);

    /// <summary>屏幕坐标命中的、已经显示出来的右上角 ✕（0 = 没命中）。</summary>
    private int HitClose(int sx, int sy)
    {
        (int Id, WRect Rect)[] list;
        lock (_hitLock) list = _hitCloses;
        for (var i = list.Length - 1; i >= 0; i--)
        {
            var r = list[i].Rect;
            if (sx >= r.Left && sx <= r.Right && sy >= r.Top && sy <= r.Bottom) return list[i].Id;
        }
        return 0;
    }

    /// <summary>自检用：屏幕坐标命中的右上角 ✕（含"必须已经显出来"的门槛）。</summary>
    public int HitCloseId(int sx, int sy) => HitClose(sx, sy);

    private void UpdateHover(int id)
    {
        if (id == _hoverId) return;
        _hoverId = id;
        _wake.Set();          // 悬停要立刻起弹簧：渲染线程空闲时是无限等待，得叫醒它
        try { _ui?.BeginInvoke(new Action(() => { try { HoverChanged?.Invoke(id); } catch { } })); } catch { }
    }

    // ---------------- 拖拽避让（把窗口拖到缩略图列上，整列让开；鼠标移过来再滑回来） ----------------

    private volatile bool _stackDodged;
    /// <summary>调度器最近一次 Show() 要不要背景层。渲染线程只会在这之上做"滑出屏幕停稳后临时藏起来"。</summary>
    private volatile bool _backWanted;
    /// <summary>整列已经滑出屏幕并停稳，背景层窗口先藏着（见 RenderFrameOnce 末尾）。</summary>
    private volatile bool _hideDodged;
    /// <summary>上一帧是不是也"整列已让开且没有动画"：躲开刚开始让开、避让目标还没交给弹簧的那一帧。</summary>
    private bool _dodgeSettledPrev;
    /// <summary>这个时刻（_clock 毫秒）之前不把左键按下当成拖拽：刚点了卡片，整列正在重新落位。</summary>
    private long _dodgeHoldUntil;
    private Native.POINT _lastPt;
    private bool _havePt;
    /// <summary>判定"指针在缩略图列附近"的回调（UI 线程提供，内部按布局实现）。返回 true = 该躲。</summary>
    private Func<double, double, bool>? _nearStack;

    /// <summary>整列当前处于避让状态（真窗口此刻不需要给它让位）。</summary>
    public bool StackDodged => _stackDodged;

    /// <summary>注册"指针是否在缩略图列附近"的判定（UI 线程在布局就绪后调用一次）。</summary>
    public void SetStackNearHit(Func<double, double, bool> near) => _nearStack = near;

    /// <summary>
    /// 每次鼠标移动（LL 钩子由 Dock 侧转发进来，也可以是本层 WM_MOUSEMOVE）都记一笔指针位置：
    /// 避让状态下指针回到列附近 → 触发 un-dodge，卡片整列淡入滑回。
    /// </summary>
    public void NotifyPointer(int x, int y)
    {
        _lastPt = new Native.POINT { X = x, Y = y };
        _havePt = true;
        // 卡片右上角 ✕ 的显隐跟着指针：指针在缩略图列里移动、或者刚从里面出来，
        // 都要叫醒渲染线程跑一帧 —— 静止时它是在 _wake.WaitOne(-1) 上无限等待的。
        // 只认背景层窗口矩形（它就是缩略图列），指针在别处乱动不唤醒。
        var inBack = _back.Hwnd != IntPtr.Zero &&
                     x >= _back.X && x <= _back.X + _back.W &&
                     y >= _back.Y && y <= _back.Y + _back.H;
        var changed = inBack != _ptWasIn;
        _ptWasIn = inBack;
        if (!inBack && !changed && !_closeVisible) return;
        var now = _clock.ElapsedMilliseconds;
        if (changed || now - _ptWakeAt >= 12)
        {
            _ptWakeAt = now;
            _wake.Set();
        }
    }

    private void ApplyDodge(bool dodge)
    {
        if (dodge == _stackDodged) return;
        _stackDodged = dodge;
        if (dodge) RaiseTop();   // 让开之前先抬到最上：等它滑回来时必须压在应用窗口上面、并且点得到
        _wake.Set();
        RunLog.AppendFly($"stage: stack dodge {(dodge ? "on" : "off")} (covered={_covered})");
    }

    /// <summary>
    /// 这段时间内不把"左键按下"当成拖拽（毫秒）。点了卡片之后整列要重新落位，
    /// 指针下面那张卡在动，"按下时不在卡片上"就不再成立 —— 不按住的话点一下就会误判成拖窗口。
    /// </summary>
    public void HoldDodge(int ms) => _dodgeHoldUntil = _clock.ElapsedMilliseconds + Math.Max(0, ms);

    /// <summary>把背景层抬到 TOPMOST（缩略图要盖在用户拖过来的窗口上面，并且吃点击）。</summary>
    private void RaiseTop()
    {
        if (_topRaised) return;
        _topRaised = true;
        if (_back.Hwnd == IntPtr.Zero) return;
        // HWND_TOPMOST | SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE
        Native.SetWindowPos(_back.Hwnd, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
    }

    /// <summary>把整列缩略图滑出屏幕（用户把窗口拖到列上时调用，带弹簧动画）。</summary>
    public void BeginDodge() => ApplyDodge(true);

    /// <summary>避让会话结束（整列已滑回原位、指针离开列附近，背景层放回应用窗口下面）时在 UI 线程回调一次。</summary>
    public event Action? DodgeEnded;

    /// <summary>
    /// 缩略图列换到另一侧（设置页切换左右时调用；卡片弹簧会从旧位置滑过去）。
    /// 背景层整块平移到新的一侧：左右两边的列宽/列高完全相同，只挪 X，不碰 swapchain 尺寸。
    /// </summary>
    public void UpdateSide(StageLayout layout)
    {
        _right = layout.Right;
        _stackDodged = false;   // 换边/重开时清掉避让状态，否则卡片会卡在屏幕外
        _topRaised = false;
        _covered = false;       // 布局变了，下一轮 Tick 会重新判定有没有界面压着
        foreach (var rt in _rts.Values) rt.Dg = 0;   // 换边时清掉残留避让，避免卡片从屏幕外滑回来
        MoveBack(layout);
        AnchorBack();
        _wake.Set();
    }

    /// <summary>把背景层窗口挪到布局指定的那一侧（只挪位置，大小永远不变）。</summary>
    private void MoveBack(StageLayout layout)
    {
        var x = BackX(layout);
        var y = (int)Math.Floor(layout.ColumnTop) - _pad;
        if (x == _back.X && y == _back.Y) return;
        _back.X = x; _back.Y = y;
        _back.Dirty = true;
        if (_back.Hwnd == IntPtr.Zero) return;
        // SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE（z 序交给 AnchorBack）
        Native.SetWindowPos(_back.Hwnd, IntPtr.Zero, x, y, 0, 0, 0x0001 | 0x0004 | 0x0010);
    }

    /// <summary>避让位移（屏幕像素，带方向）：整列沿"远离舞台"的方向滑出屏幕。显示矩形和命中区共用这一份。</summary>
    private double DodgeOffsetX(QuadRt rt)
    {
        var od = rt.Dg * (_vw * 0.55 + Math.Max(rt.W, rt.H));
        return _right ? od : -od;
    }

    /// <summary>卡片当帧的显示矩形：悬停展开 + 邻卡推挤 + 拖拽避让位移都在里面。</summary>
    private WRect DisplayRect(QuadRt rt)
    {
        var cx = rt.X + rt.W / 2;
        var cy = rt.Y + rt.H / 2;
        var w = rt.W * rt.Expand;
        var h = rt.H * rt.Expand;
        var ox = DodgeOffsetX(rt);
        return new WRect(cx - w / 2 + ox, cy - h / 2 + rt.PushY, w, h);
    }

    /// <summary>
    /// 悬停卡片展开时把上下相邻的卡片推开：离得越近推得越多，量跟着展开程度连续变化。
    /// 这里只算"该被推多少"（目标值），实际偏移由弹簧追 —— 目标值突变时（比如点下卡片、
    /// 悬停那张变成飞行代理，hover 一帧内消失）邻卡是滑回去的，不是一帧弹回去。
    /// </summary>
    private void ComputeHoverPush(double dt)
    {
        QuadRt? hover = null;
        foreach (var rt in _rts.Values)
            if (!rt.Above && rt.HitTest && rt.Id == _hoverId && rt.Expand > 1.001) { hover = rt; break; }

        double k = 0, need = 0, range = 1, hy = 0;
        if (hover != null)
        {
            k = Math.Clamp((hover.Expand - 1) / (HoverExpand - 1), 0, 1);   // 展开程度 0..1
            need = Math.Max(0, hover.H * (HoverExpand - 1) / 2 - 8) + 4;     // 需要让出的高度
            range = hover.H * (HoverExpand - 1) * 2 + 160;                   // 只推这个范围内的邻卡
            hy = hover.Y + hover.H / 2;
        }

        foreach (var rt in _rts.Values)
        {
            double target = 0;
            if (hover != null && !ReferenceEquals(rt, hover) && !rt.Above && rt.HitTest)
            {
                var dyc = (rt.Y + rt.H / 2) - hy;
                if (dyc != 0)
                {
                    var fall = Math.Clamp(1 - Math.Abs(dyc) / Math.Max(1, range), 0, 1);
                    target = Math.Sign(dyc) * need * k * fall;
                }
            }
            rt.PushTarget = target;
            StepSpring(ref rt.PushY, ref rt.VPushY, target, OmegaMove, dt);
            if (Math.Abs(rt.PushY - target) > 0.3 || Math.Abs(rt.VPushY) > 2)
            {
                // 推挤还在动：算"没收敛"，否则渲染线程判定整场静止直接睡过去，邻卡会卡在半路
                rt.Animating = true;
                if (rt.Above) _fly.Animating = true; else _back.Animating = true;
            }
            else { rt.PushY = target; rt.VPushY = 0; }
        }
    }

    /// <summary>
    /// ✕ 的边长与距角内缩（物理像素）。绘制、悬停、命中、自检都调这一份，避免各处算法漂移。
    /// cardWidthPx 传"未悬停放大"的卡片宽，ratio 见 <see cref="StageQuad.CloseRatio"/>。
    /// </summary>
    internal static (double Size, double Inset) CloseBadgeMetrics(double cardWidthPx, double ratio)
    {
        var b = Math.Max(10.0, cardWidthPx * ratio);
        return (b, b * 0.42);
    }

    /// <summary>
    /// 某张卡右上角 ✕ 在屏幕上的几何：中心 (cx, cy) 和边长 size（物理像素）。
    /// 返回 false = 这张卡没有 ✕（飞行代理 / 舞台上的卡）。
    ///
    /// 位置跟着**当帧显示矩形**（悬停放大的实际大小）的右上角走 —— 用户看到的是放大后的角，
    /// ✕ 就得贴在那个角上；若钉在"未放大"的角上，悬停时会浮在缩略图内部、看着不像贴角。
    /// 绘制、悬停判定、点击命中、自检全部走这一处，避免"看得见"和"点得到"对不上。
    /// </summary>
    private bool CloseBadgeGeometry(QuadRt rt, out double cx, out double cy, out double size,
        out double offX, out double offY)
    {
        cx = cy = size = offX = offY = 0;
        if (rt.CloseTexKey == 0) return false;
        var dr = DisplayRect(rt);
        var dTilt = rt.Tilt;
        if (rt.Dg > 0.001) dTilt *= Math.Max(0, 1 - rt.Dg * 1.4);

        var (b, inset) = CloseBadgeMetrics(dr.Width, rt.CloseRatio);
        offX = dr.Width - inset - b;            // 卡片局部坐标：✕ 的左上角
        offY = inset;
        var xf = MakeTilt(dr, dTilt);
        xf.Project(offX + b / 2, offY + b / 2, out cx, out cy);
        size = b;
        return true;
    }

    /// <summary>
    /// 自检用：某张卡 ✕ 的屏幕中心（物理像素）。没有这张卡 / 这张卡没有 ✕ 时返回 null。
    /// 只读 _rts 快照，不参与任何状态变更。
    /// </summary>
    public (int X, int Y)? CloseBadgeCenterOf(int quadId)
    {
        foreach (var rt in _rts.Values)
        {
            if (rt.Id != quadId || rt.Above || !rt.HitTest) continue;
            if (!CloseBadgeGeometry(rt, out var cx, out var cy, out _, out _, out _)) return null;
            return ((int)Math.Round(cx), (int)Math.Round(cy));
        }
        return null;
    }

    /// <summary>
    /// 卡片右上角 ✕ 的显隐：指针挪到卡片右上角那一小块才淡入，移开就淡出。
    /// 位置用卡片当帧的显示矩形（悬停放大、邻卡推挤、避让位移都算进去）加同一个透视变换投影，
    /// 所以 ✕ 是"贴在那张斜卡片右上角"的，不是浮在屏幕上。
    /// </summary>
    private void UpdateCloseBadges(double dt)
    {
        var hp = _havePt;
        var px = _lastPt.X;
        var py = _lastPt.Y;
        var anyOn = false;
        foreach (var rt in _rts.Values)
        {
            if (rt.Above || !rt.HitTest || rt.CloseTexKey == 0 || rt.Alpha <= 0.05)
            {
                rt.CloseAlpha = 0;
                rt.CloseHot = false;
                continue;
            }
            if (!CloseBadgeGeometry(rt, out var cx, out var cy, out var b, out _, out _))
            {
                rt.CloseAlpha = 0;
                rt.CloseHot = false;
                continue;
            }
            rt.CloseCx = cx; rt.CloseCy = cy; rt.ClosePx = b;

            // 热点比 ✕ 本身大一圈：用户得能"移到右上角"就把 ✕ 引出来，不能要求精准压在钮上。
            // 已显示时用大得多的半径（迟滞）：悬停会把卡片放大 12%、✕ 跟着往外挪十几像素，
            // 用同一个半径的话指针会在"够得着/够不着"之间反复跳，表现成 ✕ 一闪一闪。
            var reach = b * (rt.CloseAlpha > 0.10 ? 1.9 : 0.95);
            var near = hp && Math.Abs(px - cx) <= reach && Math.Abs(py - cy) <= reach;
            var hot = near && Math.Abs(px - cx) <= b * 0.62 && Math.Abs(py - cy) <= b * 0.62;
            var hotChanged = hot != rt.CloseHot;
            rt.CloseHot = hot;

            var target = near ? 1.0 : 0.0;
            var before = rt.CloseAlpha;
            rt.CloseAlpha += (target - rt.CloseAlpha) * Math.Min(1.0, dt * (near ? 24 : 17));
            if (Math.Abs(rt.CloseAlpha - target) < 0.004) rt.CloseAlpha = target;

            // 只有"还在动"才要求重绘：✕ 完全显出来以后静止不动，别让渲染线程空转
            if (Math.Abs(rt.CloseAlpha - before) > 0.0008 || hotChanged)
            {
                rt.Animating = true;
                _back.Animating = true;
            }
            if (rt.CloseAlpha > 0.004) anyOn = true;
        }
        _closeVisible = anyOn;
    }

    /// <summary>把"现在能吃点击的卡片矩形"同步给 UI 线程（每帧刷新，卡片在动画中也能点准）。</summary>
    private void RefreshHitCards()
    {
        List<(int, WRect)>? list = null;
        List<(int, WRect)>? closes = null;
        foreach (var rt in _rts.Values)
        {
            // 命中只用卡片本体：DisplayRect 含悬停展开（Expand）和推挤位移，鼠标离开后
            // Expand 回落的这段时间里命中区仍比看得见的卡片大，会挡住旁边的窗口
            // （12-11 用户反馈：台前调度开着时，浏览器返回按钮点不动）。
            // 淡出中的卡片同样不挡：Alpha 掉到 0.35 以下就视为"看不见"。
            // 避让位移要跟上（12-12）：整列滑出屏幕以后卡片已经看不见，命中区却还留在原位，
            // 点那块"空白"会被一张看不见的卡片吃掉。位移要么是 0 要么把卡片整个送出屏幕，
            // 和上面说的"展开回落"不是一回事。
            if (!rt.HitTest || rt.Above || rt.Alpha <= 0.35) continue;
            (list ??= new List<(int, WRect)>()).Add((rt.Id, new WRect(rt.X + DodgeOffsetX(rt), rt.Y, rt.W, rt.H)));
            // ✕ 淡入过半才可点：鼠标扫过角落那一下不该把窗口关掉
            if (rt.CloseTexKey == 0 || rt.CloseAlpha < 0.55 || rt.ClosePx < 6) continue;
            var b = rt.ClosePx;
            (closes ??= new List<(int, WRect)>()).Add((rt.Id,
                new WRect(rt.CloseCx - b * 0.62, rt.CloseCy - b * 0.62, b * 1.24, b * 1.24)));
        }
        lock (_hitLock)
        {
            _hitCards = list != null ? list.ToArray() : Array.Empty<(int, WRect)>();
            _hitCloses = closes != null ? closes.ToArray() : Array.Empty<(int, WRect)>();
        }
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
        var vsBlob = Compiler.Compile(Hlsl, "VSMain", "stageVS", "vs_4_0");
        var psBlob = Compiler.Compile(Hlsl, "PSMain", "stagePS", "ps_4_0");
        _vs = _device.CreateVertexShader(vsBlob.Span);
        _ps = _device.CreatePixelShader(psBlob.Span);
        _layout = _device.CreateInputLayout(new[]
        {
            new InputElementDescription("POSITION", 0, Format.R32G32_Float, 0, 0),
            new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float, 8, 0),
            new InputElementDescription("TEXCOORD", 1, Format.R32G32B32A32_Float, 16, 0),
            new InputElementDescription("TEXCOORD", 2, Format.R32G32B32A32_Float, 32, 0),
            new InputElementDescription("TEXCOORD", 3, Format.R32G32B32A32_Float, 48, 0),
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
        var desc = BlendDescription.AlphaBlend;
        desc.RenderTarget[0].SourceBlend = Blend.One;
        desc.RenderTarget[0].DestinationBlend = Blend.InverseSourceAlpha;
        desc.RenderTarget[0].SourceBlendAlpha = Blend.One;
        desc.RenderTarget[0].DestinationBlendAlpha = Blend.InverseSourceAlpha;
        _blend = _device.CreateBlendState(desc);
        _raster = _device.CreateRasterizerState(new RasterizerDescription(CullMode.None, FillMode.Solid));

        using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
        _dcomp = DComp.DCompositionCreateDevice<IDCompositionDevice>(dxgiDevice);
    }

    private void BindComposition()
    {
        using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        using var factory = adapter.GetParent<IDXGIFactory2>();

        foreach (var t in new[] { _back, _fly })
        {
            var desc = new SwapChainDescription1
            {
                Width = (uint)t.W,
                Height = (uint)t.H,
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
            t.Swap = factory.CreateSwapChainForComposition(_device, desc);
            _dcomp.CreateTargetForHwnd(t.Hwnd, true, out var target).CheckError();
            t.Target = target;
            t.Visual = _dcomp.CreateVisual();
            t.Visual.SetContent(t.Swap);
            t.Target.SetRoot(t.Visual);
        }
        _dcomp.Commit();
    }

    // ---------------- UI 线程入口 ----------------

    /// <summary>整份换场景（原子）。渲染线程下一帧开始按新场景画。</summary>
    public void UpdateScene(StageScene scene)
    {
        lock (_sceneLock)
        {
            // 切桌面盖子期间：把钉住的代理（盖子 + 补画的旧卡片）原样加回过渡层，
            // 别的流程收尾推场景时不会把盖子挤掉
            if (_pinnedAbove is { Count: > 0 }) scene.Above.AddRange(_pinnedAbove);
            _scene = scene;
            _sceneDirty = true;
            _sceneGen++;
        }
        _back.Dirty = true;
        _fly.Dirty = true;
        _wake.Set();
    }

    /// <summary>钉住一批过渡层代理：之后每次换场景都把它们原样带上（切桌面盖子用）。传 null 解除。</summary>
    public void SetPinnedAbove(List<StageQuad>? quads)
    {
        lock (_sceneLock) _pinnedAbove = quads;
    }

    /// <summary>最近一次提交的场景（UI 线程读：切桌面时要把卡片原样补画到盖子上面）。</summary>
    public StageScene CurrentScene
    {
        get { lock (_sceneLock) return _scene; }
    }

    /// <summary>
    /// 等"最近一次提交的场景"真的画完一帧（超时返回 false）。交接前用它确认"盖子已经盖上"。
    /// 必须按场景代次等而不是按帧序号等：按帧序号会被"提交之前渲染线程刚好画了一帧"骗过去，
    /// 那样真窗口就被撤在代理上屏之前 —— 正好露一帧空窗。
    /// </summary>
    public bool WaitForScene(int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (Interlocked.Read(ref _renderedGen) >= Interlocked.Read(ref _sceneGen)) return true;
            _frameSignal.Reset();
            if (Interlocked.Read(ref _renderedGen) >= Interlocked.Read(ref _sceneGen)) return true;
            _frameSignal.Wait(20);
        }
        return Interlocked.Read(ref _renderedGen) >= Interlocked.Read(ref _sceneGen);
    }

    /// <summary>
    /// WaitForScene 的异步版：交接流程里一律用它。
    /// 同步版是在调用线程上自旋等待的，而交接流程跑在 UI 线程上 ——
    /// 等渲染线程的那几十毫秒里 WPF 消息泵整个停住，用户看到的就是"界面卡住不动"。
    /// </summary>
    public async Task<bool> WaitForSceneAsync(int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            if (Interlocked.Read(ref _renderedGen) >= Interlocked.Read(ref _sceneGen)) return true;
            if (sw.ElapsedMilliseconds >= timeoutMs) return false;
            await Task.Delay(3);
        }
    }

    /// <summary>当前所有纹理占的显存（估算字节，含 mip）：调度器用它控制高清代理纹理的总量。</summary>
    public long TextureBytes
    {
        get
        {
            lock (_gpuLock)
            {
                long n = 0;
                foreach (var t in _textures.Values) n += t.Bytes;
                return n;
            }
        }
    }

    /// <summary>上传/替换一张纹理。同 key 重复上传 = 换内容。可以在后台线程调用（内部有 _gpuLock）。</summary>
    public void UploadTexture(int key, BitmapSource source, bool mips = true)
    {
        if (_device == null) return;
        try
        {
            var src = source;
            if (src.PixelWidth > MaxTexWidth)
            {
                var s = (double)MaxTexWidth / src.PixelWidth;
                src = new TransformedBitmap(source, new ScaleTransform(s, s));
                src.Freeze();
            }
            var conv = new FormatConvertedBitmap(src, PixelFormats.Pbgra32, null, 0);
            var w = conv.PixelWidth;
            var h = conv.PixelHeight;
            if (w < 2 || h < 2) return;
            var stride = w * 4;
            // 复用缓冲池：以前每次都是 new byte[stride*h]（一张 1900x1380 就 10MB 大对象），
            // 切换收尾一次要传好几张，分配 + GC 全压在关键路径上。
            var pixels = ArrayPool<byte>.Shared.Rent(stride * h);
            try
            {
                conv.CopyPixels(pixels, stride, 0);

                lock (_gpuLock)
                {
                    // 同尺寸 + 同 mip 配置：只 Update 内容，不重建纹理。重建实测 4K 下 50–100ms（12-08e），
                    // 而代理刷新每轮都要传一张全窗口宽的图 —— 正好压在淡出前的关键路径上。
                    if (_textures.TryGetValue(key, out var reuse) && reuse.Tex != null &&
                        reuse.W == w && reuse.H == h && reuse.Mips == mips)
                    {
                        var pinReuse = GCHandle.Alloc(pixels, GCHandleType.Pinned);
                        try { _context.UpdateSubresource(reuse.Tex, 0, null, pinReuse.AddrOfPinnedObject(), (uint)stride, 0); }
                        finally { pinReuse.Free(); }
                        if (mips && reuse.Srv != null) _context.GenerateMips(reuse.Srv);
                    }
                    else
                    {
                        DropLocked(key);
                        var tex = _device.CreateTexture2D(new Texture2DDescription
                        {
                            Width = (uint)w,
                            Height = (uint)h,
                            MipLevels = mips ? 0u : 1u,
                            ArraySize = 1,
                            Format = Format.B8G8R8A8_UNorm,
                            SampleDescription = new SampleDescription(1, 0),
                            Usage = ResourceUsage.Default,
                            BindFlags = mips ? BindFlags.ShaderResource | BindFlags.RenderTarget : BindFlags.ShaderResource,
                            CPUAccessFlags = CpuAccessFlags.None,
                            MiscFlags = mips ? ResourceOptionFlags.GenerateMips : ResourceOptionFlags.None,
                        });
                        var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
                        try { _context.UpdateSubresource(tex, 0, null, pinned.AddrOfPinnedObject(), (uint)stride, 0); }
                        finally { pinned.Free(); }
                        var srv = _device.CreateShaderResourceView(tex);
                        if (mips) _context.GenerateMips(srv);
                        // 带 mip 的纹理约占 4/3：用来给调度器算"高清纹理还能不能再抓"
                        var bytes = (long)w * h * 4 * (mips ? 4 : 3) / 3;
                        _textures[key] = new TexEntry { Tex = tex, Srv = srv, W = w, H = h, Bytes = bytes, Mips = mips };
                    }
                }
            }
            finally { ArrayPool<byte>.Shared.Return(pixels); }
            _back.Dirty = true;
            _fly.Dirty = true;
            _wake.Set();
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"stage: upload tex {key} failed {ex.Message}");
        }
    }

    /// <summary>
    /// 直接从一块 32bpp BGRA 内存（行优先、每行 w*4 字节）建纹理，不走 WPF 的格式转换。
    /// 切桌面的整屏盖子用：4K 下一张约 30MB，FormatConvertedBitmap + CopyPixels 要多拷两遍。
    /// 内存只在调用期间有效（内部立刻 UpdateSubresource 拷进显存）。
    /// </summary>
    public void UploadTextureRaw(int key, IntPtr pixels, int w, int h)
    {
        if (_device == null || pixels == IntPtr.Zero || w < 2 || h < 2) return;
        try
        {
            lock (_gpuLock)
            {
                // 同尺寸的纹理直接复用，只 UpdateSubresource：4K 下重建纹理实测 50–100ms，
                // 而切桌面时这笔开销正好压在"盖子必须抢在系统动画前上屏"的关键路径上。
                if (_textures.TryGetValue(key, out var reuse) && reuse.Tex != null && reuse.W == w && reuse.H == h && !reuse.Mips)
                {
                    _context.UpdateSubresource(reuse.Tex, 0, null, pixels, (uint)(w * 4), 0);
                }
                else
                {
                    DropLocked(key);
                    var tex = _device.CreateTexture2D(new Texture2DDescription
                    {
                        Width = (uint)w,
                        Height = (uint)h,
                        MipLevels = 1u,
                        ArraySize = 1,
                        Format = Format.B8G8R8A8_UNorm,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Default,
                        BindFlags = BindFlags.ShaderResource,
                        CPUAccessFlags = CpuAccessFlags.None,
                        MiscFlags = ResourceOptionFlags.None,
                    });
                    _context.UpdateSubresource(tex, 0, null, pixels, (uint)(w * 4), 0);
                    var srv = _device.CreateShaderResourceView(tex);
                    _textures[key] = new TexEntry { Tex = tex, Srv = srv, W = w, H = h, Bytes = (long)w * h * 4, Mips = false };
                }
            }
            _back.Dirty = true;
            _fly.Dirty = true;
            _wake.Set();
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"stage: upload raw tex {key} failed {ex.Message}");
        }
    }

    public void DropTexture(int key)
    {
        lock (_gpuLock) DropLocked(key);
    }

    private void DropLocked(int key)
    {
        if (!_textures.TryGetValue(key, out var t)) return;
        t.Srv?.Dispose();
        t.Tex?.Dispose();
        _textures.Remove(key);
    }

    /// <summary>
    /// 切虚拟桌面后确认两层窗口在当前桌面上（被 cloak 才会真搬，没被 cloak 是一次廉价的空判断）。
    /// 两层平时靠"工具窗全桌面可见"跟着走；万一系统把它们算到了某个桌面，这里兜住。
    /// </summary>
    public void FollowDesktop()
    {
        try
        {
            if (_back.Hwnd != IntPtr.Zero) VirtualDesktop.EnsureOnCurrentDesktop(_back.Hwnd, "stage-back");
            if (_fly.Hwnd != IntPtr.Zero) VirtualDesktop.EnsureOnCurrentDesktop(_fly.Hwnd, "stage-fly");
        }
        catch { /* 搬不动也不影响其余流程 */ }
    }

    /// <summary>显示/隐藏两层。过渡层只在有"盖在真窗口上面的代理"时才显示。</summary>
    public void Show(bool back, bool fly)
    {
        _backWanted = back;
        ShowLayer(_back, back && !_hideDodged);   // 整列滑出屏幕停稳期间不显示，见 RenderFrameOnce 末尾
        ShowLayer(_fly, fly || HoldFly);   // 盖子期间过渡层必须一直显示：别的流程收尾别把它关掉
        _wake.Set();          // 刚显示的层要立刻画一帧：渲染线程空闲时是无限等待，得叫醒它
    }

    /// <summary>切桌面盖子期间为 true：过渡层不许被隐藏（盖子就画在里面）。</summary>
    public volatile bool HoldFly;

    /// <summary>
    /// 把过渡层抬到所有 TOPMOST 窗口的最上面（切桌面时盖子要盖住一切，包括别的置顶窗口）。
    /// 过渡层点击穿透、不抢焦点，抬到最顶上不影响任何操作。
    /// </summary>
    public void RaiseFly()
    {
        if (_fly.Hwnd == IntPtr.Zero) return;
        try
        {
            Native.SetWindowPos(_fly.Hwnd, new IntPtr(-1), 0, 0, 0, 0,
                0x0001 | 0x0002 | 0x0010);   // SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE
        }
        catch { /* 抬不动也不影响盖子本身 */ }
    }

    private void ShowLayer(LayerTarget t, bool on)
    {
        if (t.Hwnd == IntPtr.Zero) return;
        if (on == t.Visible) return;
        t.Visible = on;
        t.Dirty = true;
        Native.ShowWindow(t.Hwnd, on ? Native.SW_SHOWNA : Native.SW_HIDE);
    }

    /// <summary>
    /// 把背景层重新锚到"所有应用窗口下面、桌面上面"。
    /// 舞台上的真窗口必须压在背景层之上（否则被背景糊掉），别的应用窗口也必须在它之上（否则被背景挡住看不见）。
    /// 所以锚点 = z 序里最靠下的那个可见、非 TOPMOST、非桌面的窗口。
    /// </summary>
    public void AnchorBack()
    {
        if (_back.Hwnd == IntPtr.Zero) return;
        if (_topRaised) return;   // 避让会话中：缩略图必须压在窗口上面，别把它沉下去
        var self = (uint)Environment.ProcessId;

        // EnumWindows 自上而下给出 z 序
        var order = new List<IntPtr>();
        Native.EnumWindows((h, _) =>
        {
            if (h != _back.Hwnd && h != _fly.Hwnd) order.Add(h);
            return true;
        }, IntPtr.Zero);

        static bool IsDesktop(IntPtr h)
        {
            var cls = new System.Text.StringBuilder(64);
            Native.GetClassName(h, cls, 64);
            var c = cls.ToString();
            return c is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
        }

        IntPtr anchor = IntPtr.Zero;
        for (var i = 0; i < order.Count; i++)
        {
            var h = order[i];
            if (IsDesktop(h))
            {
                // 走到桌面了：锚点 = 桌面上方紧挨着的那一个（没有可用的就干脆不挪）
                if (anchor == IntPtr.Zero && i > 0) anchor = order[i - 1];
                break;
            }
            if (!Native.IsWindowVisible(h)) continue;
            // 别的虚拟桌面上的窗口也在 EnumWindows 里（可见但被 cloak）：拿它们当锚点，
            // 背景层会被排到当前桌面窗口的上面，盖住缩略图列附近的真窗口
            if (Native.DwmGetWindowAttribute(h, Native.DWMWA_CLOAKED, out var cloakedWin, sizeof(int)) == 0 && cloakedWin != 0) continue;
            if ((Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE).ToInt64() & 0x00000008L) != 0) continue;  // TOPMOST
            Native.GetWindowThreadProcessId(h, out var pid);
            if (pid == self) continue;
            anchor = h;   // 一直往下取，最后留下的就是最靠下的那个应用窗口
        }

        // SetWindowPos(h, anchor) 是把 h 放到 anchor 正下方 —— 正好是"所有应用窗口下面、桌面上面"
        if (anchor == IntPtr.Zero) return;
        // 已经就在 anchor 正下方：别再 SetWindowPos。z 序一改 DWM 会重新合成这块区域，
        // 缩略图列会跟着闪一下 —— 每 2 秒的兜底轮询 + 每次前台变化都无条件重锚，
        // 切换那一下正好赶上就是"整个屏幕晃一下"。
        if (Native.GetWindow(_back.Hwnd, 2 /* GW_HWNDNEXT */) == anchor) return;
        Native.SetWindowPos(_back.Hwnd, anchor, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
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
                    RunLog.AppendFly($"stage: render error {ex.GetType().Name}: {ex.Message}");
                }
                _wake.WaitOne(100);
            }
        }
    }

    private void RenderFrameOnce(Stopwatch sw, ref double last)
    {
        StageScene scene;
        bool dirty;
        long gen;
        lock (_sceneLock)
        {
            scene = _scene;
            dirty = _sceneDirty;
            _sceneDirty = false;
            gen = _sceneGen;
        }
        var now = sw.Elapsed.TotalSeconds;
        var dt = Math.Min(0.06, Math.Max(0.001, now - last));
        last = now;
        var ms = _clock.Elapsed.TotalMilliseconds;

        if (dirty) Rebind(scene, ms);

        var anyAnim = false;
        _back.Animating = false;
        _fly.Animating = false;
        foreach (var rt in _rts.Values)
        {
            rt.Animating = false;
            if (!rt.Started)
            {
                if (ms < rt.StartAt) { rt.Animating = true; continue; }
                rt.Started = true;
                rt.AlphaStart = ms;
            }
            // 改期的新目标：到点才交给弹簧。没到点就原地待着（但算"还没收敛"，
            // 否则渲染线程会判定整场静止、直接睡过去，排队的目标永远等不到人叫醒）。
            if (rt.StagedAt >= 0)
            {
                if (ms < rt.StagedAt)
                {
                    rt.Animating = true;
                    if (rt.Above) _fly.Animating = true; else _back.Animating = true;
                }
                else
                {
                    rt.TX = rt.StagedX; rt.TY = rt.StagedY; rt.TW = rt.StagedW; rt.TH = rt.StagedH;
                    rt.TTilt = rt.StagedTilt;
                    rt.StagedAt = -1;
                }
            }
            StepSpring(ref rt.X, ref rt.Vx, rt.TX, rt.Omega, dt);
            StepSpring(ref rt.Y, ref rt.Vy, rt.TY, rt.Omega, dt);
            StepSpring(ref rt.W, ref rt.Vw, rt.TW, rt.Omega, dt);
            StepSpring(ref rt.H, ref rt.Vh, rt.TH, rt.Omega, dt);
            StepSpring(ref rt.Tilt, ref rt.VTilt, rt.TTilt, rt.Omega, dt);

            // 悬停展开：只有"背景层里的卡片"参与；避让中/过渡层代理一律不展开
            var wantExpand = (!rt.Above && rt.HitTest && rt.Id == _hoverId && !_stackDodged) ? HoverExpand : 1.0;
            StepSpring(ref rt.Expand, ref rt.VExpand, wantExpand, OmegaMove, dt);
            // 拖拽避让：dodge = 0 正常显示，1 完全滑出屏幕外
            var wantDg = (_stackDodged && !rt.Above && rt.HitTest) ? 1.0 : 0.0;
            StepSpring(ref rt.Dg, ref rt.VDg, wantDg, 22, dt);
            if (rt.Dg < 0.0006 && wantDg == 0.0) { rt.Dg = 0; rt.VDg = 0; }

            if (rt.AlphaStart >= 0 && rt.AlphaDur > 0)
            {
                var u = (ms - rt.AlphaStart) / rt.AlphaDur;
                if (u >= 1) { rt.Alpha = rt.ToAlpha; rt.AlphaStart = -1; }
                else rt.Alpha = rt.FromAlpha + (rt.ToAlpha - rt.FromAlpha) * u;
            }
            else rt.Alpha = rt.ToAlpha;

            var settled =
                Math.Abs(rt.X - rt.TX) < 0.3 && Math.Abs(rt.Y - rt.TY) < 0.3 &&
                Math.Abs(rt.W - rt.TW) < 0.3 && Math.Abs(rt.H - rt.TH) < 0.3 &&
                Math.Abs(rt.Tilt - rt.TTilt) < 0.002 &&
                Math.Abs(rt.Vx) < 2 && Math.Abs(rt.Vy) < 2 &&
                Math.Abs(rt.Vw) < 2 && Math.Abs(rt.Vh) < 2 &&
                Math.Abs(rt.VTilt) < 0.05 &&
                Math.Abs(rt.Expand - wantExpand) < 0.002 && Math.Abs(rt.VExpand) < 0.02 &&
                Math.Abs(rt.Dg - wantDg) < 0.002 && Math.Abs(rt.VDg) < 0.02 &&
                rt.AlphaStart < 0 && rt.StagedAt < 0;
            if (settled)
            {
                rt.X = rt.TX; rt.Y = rt.TY; rt.W = rt.TW; rt.H = rt.TH;
                rt.Tilt = rt.TTilt;
                rt.Expand = wantExpand; rt.Dg = wantDg;
                rt.Vx = rt.Vy = rt.Vw = rt.Vh = rt.VTilt = rt.VExpand = rt.VDg = 0;
                rt.SettledLoose = true;
            }
            else
            {
                rt.SettledLoose = VisuallySettled(rt, wantExpand, wantDg);
                rt.Animating = true;
                if (rt.Above) _fly.Animating = true; else _back.Animating = true;
            }
        }

        // 入场代理（卡片列→舞台）全部到位 → 通知 UI 线程提前揭示真窗口（12-06f：
        // 以前要等整场收敛，可见过程多出"旧组滑列尾巴"那 ~300ms）。只看 NeedEnter 的代理，
        // 旧组滑进卡片列的收敛早晚不用等——入场代理已经把视线焦点带到舞台上了。
        // 12-09：判定改用"视觉到位"（≤1.5px / <15px/s）。严格阈值那最后 0.3px 是看不见的蠕动，
        // 却要多等约 40ms 才能揭示，期间代理一动不动盖着真窗口。
        if (_enterPending)
        {
            var flying = false;
            foreach (var rt in _rts.Values)
                if (rt.NeedEnter && (!rt.Started || (rt.Animating && !rt.SettledLoose))) { flying = true; break; }
            if (!flying)
            {
                _enterPending = false;
                try { _ui?.BeginInvoke(new Action(() => { try { EnterDone?.Invoke(); } catch { } })); } catch { }
            }
        }

        // 悬停展开时把上下相邻的卡片推开（中心距离越近推得越多，跟着展开程度连续变化）
        ComputeHoverPush(dt);

        // 卡片右上角 ✕ 的显隐（指针挪到角上才淡入）
        UpdateCloseBadges(dt);

        // 避让判定（12-06 用户要求）：
        //   · 有应用界面压在缩略图列上（窗口挪过来 / 最大化 / 全屏）→ 整列让开；
        //   · 拖着窗口靠近列 → 提前让开；
        //   · 鼠标停在列上（没在拖东西）→ 整列弹回来，压在窗口上面并且点得到；
        //   · 压着列的是整屏无边框窗口（全屏视频之类）→ 不弹回来，等它不压列了再恢复；
        //   · 鼠标移走、界面挪开不压列了 → 恢复原位。
        try
        {
            var near = _havePt && _nearStack != null && _nearStack(_lastPt.X, _lastPt.Y);
            // 指针压在卡片上按左键 = 在点卡片（切换），不是拖着窗口经过 —— 不算拖拽。
            // 以前只看左键状态：点一下卡片，按下的那几十毫秒整列被判定成"拖窗口靠近列"，
            // 滑出屏幕再滑回来（ω22 的弹簧按 100ms 就滑出约 1500px）—— 用户看到的"缩略图消失一下"。
            var overCard = _havePt && HitCard(_lastPt.X, _lastPt.Y) != 0;
            // "左键按着"还得确实在挪窗口才算拖拽（12-12）：以前只看左键，在列附近点旁边窗口的东西
            // （舞台最左边那一条也在"列附近"里）整列照样滑出去、松手再滑回来。
            // 是不是真在挪窗口由调度器判（系统的移动循环开着，或者按下之后指针底下那扇窗口挪了）。
            var dragging = (Native.GetAsyncKeyState(0x01) & 0x8000) != 0 &&
                           !overCard && ms >= _dodgeHoldUntil &&
                           (_isDrag == null || _isDrag());
            // 被整屏无边框窗口盖着时鼠标靠近也不弹回来：弹回来就盖住人家贴着边的按钮
            var hover = near && !dragging && !_fullscreenCovered;
            var wantDodge = (_covered || (dragging && near)) && !hover;
            if (wantDodge != _stackDodged) ApplyDodge(wantDodge);
        }
        catch { /* GetAsyncKeyState 失败就等下一帧 */ }

        if (_back.Visible && (_back.Dirty || _back.Animating)) DrawLayer(_back, scene, above: false);
        if (_fly.Visible && (_fly.Dirty || _fly.Animating)) DrawLayer(_fly, scene, above: true);
        _back.Dirty = false;
        _fly.Dirty = false;
        RefreshHitCards();

        PublishSettled(gen);
        anyAnim = _back.Animating || _fly.Animating;
        IsAnimating = anyAnim;

        // 整列已经滑出屏幕、停稳了：背景层窗口里什么都不画，可矩形还压在窗口上面，空白处的点击
        // 传不到别的进程（见 OnWndProc）—— 被它盖住的那扇窗口贴着列那一条就点不动，整屏无边框
        // 窗口（避让不弹回的那种）左缘的按钮同理。停稳后把背景层藏起来，要弹回来时再显示。
        // 要连续两帧都"已让开且没有动画"才算停稳：刚开始让开的那一帧避让目标还没交给弹簧，
        // 这时藏会把滑出的动画整个藏掉。过渡层（代理、切桌面盖子）是另一扇窗口，不受影响。
        var settledDodged = _stackDodged && !anyAnim;
        var hideBack = settledDodged && _dodgeSettledPrev;
        _dodgeSettledPrev = settledDodged;
        if (hideBack != _hideDodged)
        {
            _hideDodged = hideBack;
            try { _ui?.BeginInvoke(new Action(() => { try { ShowLayer(_back, _backWanted && !_hideDodged); } catch { } })); } catch { }
        }

        // 避让会话收尾：整列已经滑回原位、指针离开了列附近、列上也没有界面压着
        // → 把背景层放回"所有应用窗口下面"。
        // 不能在"滑回来"那一刻就沉下去：那样缩略图刚回到窗口上面就又被挡住，用户点不到。
        if (_topRaised && !_stackDodged && !anyAnim && !_covered &&
            (!_havePt || _nearStack == null || !_nearStack(_lastPt.X, _lastPt.Y)))
        {
            _topRaised = false;
            try { _ui?.BeginInvoke(new Action(() => { try { DodgeEnded?.Invoke(); } catch { } })); } catch { }
        }

        Interlocked.Increment(ref _frameSeq);
        Interlocked.Exchange(ref _renderedGen, gen);
        _frameSignal.Set();

        if (_wasAnimating && !anyAnim)
        {
            _wasAnimating = false;
            try { _ui?.BeginInvoke(new Action(() => Settled?.Invoke())); } catch { }
        }
        else if (anyAnim) _wasAnimating = true;

        // 静止时不空转：无限期睡到有人叫醒（提交场景 / 上传纹理 / 悬停变化 / 显隐 / 换边）。
        // 以前是每 120ms 全量跑一遍弹簧 + 重建命中数组，常驻 CPU 和 GC。
        // 只有"整列避让中 / 背景层还抬着 / 列被界面压着"需要轮询指针位置（要判断鼠标有没有回到列附近），那时才短等。
        if (anyAnim) return;
        _wake.WaitOne(_stackDodged || _topRaised || _covered ? 30 : -1);
    }

    /// <summary>把新场景绑到运行期状态上：已有的改目标（弹簧从当前值接着走），新出现的按 From 起步。</summary>
    private void Rebind(StageScene scene, double ms)
    {
        foreach (var rt in _rts.Values) rt.Seen = false;

        void Bind(StageQuad q, bool above)
        {
            if (!_rts.TryGetValue(q.Id, out var rt))
            {
                rt = new QuadRt { Id = q.Id };
                if (q.HasFrom)
                {
                    rt.X = q.FromX; rt.Y = q.FromY; rt.W = q.FromW; rt.H = q.FromH;
                }
                else
                {
                    rt.X = q.X; rt.Y = q.Y; rt.W = q.W; rt.H = q.H;
                }
                rt.Alpha = q.FromAlpha;
                rt.FromAlpha = q.FromAlpha;
                // 新建的代理：有 FromTilt 就从起始角度翻过来，没有就直接落在目标角度上
                rt.Tilt = q.HasFromTilt ? q.FromTilt : q.Tilt;
                rt.VTilt = 0;
                // 被点中的卡起飞时还带着悬停放大：展开量从 FromExpand 收到 1（渲染循环里弹簧追）
                rt.Expand = q.FromExpand > 1 ? q.FromExpand : 1;
                rt.VExpand = 0;
                rt.Omega = q.Omega > 0 ? q.Omega : OmegaMove;
                _rts[q.Id] = rt;
            }
            else rt.Omega = q.Omega > 0 ? q.Omega : OmegaMove;
            rt.Above = above;
            rt.NeedEnter = q.NeedEnter;
            rt.TexKey = q.TexKey;

            // 目标矩形改期：已有代理（已经在屏上的静态卡）遇到 MoveDelayMs > 0 时，
            // 新目标先记账、到点才交给弹簧 —— 切换刚开始那几十毫秒整列保持不动，
            // 视线跟着飞行的代理走，之后整列再轻轻沉到新位置（读成"让位"，不是"抖一下"）。
            var retarget = Math.Abs(rt.TX - q.X) > 0.4 || Math.Abs(rt.TY - q.Y) > 0.4 ||
                           Math.Abs(rt.TW - q.W) > 0.4 || Math.Abs(rt.TH - q.H) > 0.4 ||
                           Math.Abs(rt.TTilt - q.Tilt) > 0.002;
            var sameStaged = rt.StagedAt >= 0 &&
                             Math.Abs(rt.StagedX - q.X) < 0.4 && Math.Abs(rt.StagedY - q.Y) < 0.4 &&
                             Math.Abs(rt.StagedW - q.W) < 0.4 && Math.Abs(rt.StagedH - q.H) < 0.4 &&
                             Math.Abs(rt.StagedTilt - q.Tilt) < 0.002;
            if (sameStaged)
            {
                // 还是那个排队中的目标：让它继续等（连续提交同一份场景不该把计时推后）
            }
            else if (rt.Started && q.MoveDelayMs > 0 && retarget)
            {
                rt.StagedAt = ms + q.MoveDelayMs;
                rt.StagedX = q.X; rt.StagedY = q.Y; rt.StagedW = q.W; rt.StagedH = q.H;
                rt.StagedTilt = q.Tilt;
            }
            else
            {
                rt.TX = q.X; rt.TY = q.Y; rt.TW = q.W; rt.TH = q.H;
                rt.TTilt = q.Tilt;
                rt.StagedAt = -1;
            }
            rt.RadiusPx = q.RadiusPx;
            rt.RadiusEndPx = q.RadiusEndPx;
            rt.ShadowPx = q.ShadowPx;
            rt.ShadowAlpha = q.ShadowAlpha;
            rt.Z = q.Z;
            rt.HitTest = q.HitTest && !above;
            rt.IconTexKey = q.IconTexKey;
            rt.IconRatio = q.IconRatio > 0 ? q.IconRatio : StageLayout.BadgeRatio;
            rt.IconRadiusRatio = q.IconRadiusRatio > 0 ? q.IconRadiusRatio : StageLayout.BadgeRadiusRatio;
            rt.CloseTexKey = q.CloseTexKey;
            rt.CloseHotTexKey = q.CloseHotTexKey;
            rt.CloseRatio = q.CloseRatio > 0 ? q.CloseRatio : 0.17;
            rt.Decals = q.Decals;
            rt.Seen = true;

            var alphaChanged = Math.Abs(rt.ToAlpha - q.Alpha) > 1e-4 || rt.AlphaStart >= 0;
            if (alphaChanged || !rt.Started)
            {
                rt.FromAlpha = rt.Started ? rt.Alpha : q.FromAlpha;
                rt.ToAlpha = q.Alpha;
                rt.AlphaDur = q.AlphaMs > 0 ? q.AlphaMs : AlphaDurMs;
                rt.AlphaStart = rt.Started ? ms : -1;   // 没开始过的等 DelayMs 到了再计时
            }
            if (!rt.Started) rt.StartAt = ms + Math.Max(0, q.DelayMs);
        }

        foreach (var q in scene.Back) Bind(q, false);
        foreach (var q in scene.Above) Bind(q, true);

        // 入场代理在这里（渲染线程）置位：本帧检测在 Rebind 之后，代理一定已经绑定，
        // 不会出现"UI 线程刚置位、旧帧还没绑定就误判全部到位"的提前放行。
        if (scene.Above.Count > 0)
            foreach (var q in scene.Above)
                if (q.NeedEnter) { _enterPending = true; break; }

        foreach (var id in _rts.Where(kv => !kv.Value.Seen).Select(kv => kv.Key).ToList())
            _rts.Remove(id);
    }

    private void DrawLayer(LayerTarget t, StageScene scene, bool above)
    {
        if (t.Swap == null) return;

        _vertCount = 0;
        if (!above && scene.BackdropTexKey != 0)
            PushQuad(t, scene.BackdropTexKey, _vw, _vh, 0, 0, 0, scene.BackdropAlpha, false,
                new TiltXform(_vx + _vw / 2.0, _vy + _vh / 2.0, _vw, _vh, 1, 0, 1));

        // 按 Z 升序画：悬停抬起来的那张卡 Z 更大，最后画，压住别的卡片
        _drawOrder.Clear();
        foreach (var rt in _rts.Values)
            if (rt.Above == above && rt.Alpha > 0.001) _drawOrder.Add(rt);
        if (_drawOrder.Count > 1)
            _drawOrder.Sort(static (a, b) => a.Z != b.Z ? a.Z.CompareTo(b.Z) : a.Id.CompareTo(b.Id));

        foreach (var rt in _drawOrder)
        {
            var dr = DisplayRect(rt);
            var dTilt = rt.Tilt;
            // 避让中透视归零：整张卡正对屏幕滑出，不带着角度 disappearing
            if (rt.Dg > 0.001) dTilt *= Math.Max(0, 1 - rt.Dg * 1.4);
            // 阴影跟着透视一起收敛：正对屏幕（= 这一张正盖着舞台上的真窗口）时，
            // 卡片那圈又大又重的阴影会绕真窗口多出一圈暗边，撤代理（淡出）时那圈边跟着
            // 消失 —— 这就是"缩略图换真窗口那一下看得出来"的来源之一。
            // 透视越接近 0，阴影越接近系统窗口自带的软影（更小更淡），换手时边缘不跳。
            var look = Math.Clamp(dTilt, 0, 1);
            var sa = rt.ShadowAlpha * (0.58 + 0.42 * look) * (rt.Expand > 1.001 ? 1.5 : 1);
            var sp = rt.ShadowPx * (0.60 + 0.40 * look) * (rt.Expand > 1.001 ? 1.3 : 1);
            // 圆角跟着透视一起收敛：卡片列里是 10dip 圆角，正对屏幕（= 这一张正盖着舞台上的真窗口）时
            // 收敛成真窗口自己的圆角（Win10 直角 / Win11 系统圆角），撤代理时四角不跳。
            var radius = rt.RadiusEndPx >= 0
                ? rt.RadiusEndPx + (rt.RadiusPx - rt.RadiusEndPx) * look
                : rt.RadiusPx;
            var xf = MakeTilt(dr, dTilt);
            PushQuad(t, rt.TexKey, dr.Width, dr.Height, radius, sp, sa, rt.Alpha, false, xf);

            // 贴在卡片上的子图（应用组：成员窗口贴纸 + 底部成员图标）。
            // 用父卡片当帧的显示矩形 + 同一个透视变换画 —— 卡片悬停放大、整列重排、
            // 避让位移时贴纸自动跟着走，调度器不需要每帧重算这些（见 StageQuad.Decals）。
            // 贴纸不画阴影：底板已经有整块阴影，再叠一层会在卡片外缘多出一圈暗边。
            if (rt.Decals is { Length: > 0 } decals)
            {
                foreach (var d in decals)
                {
                    if (d.TexKey == 0 || d.Alpha <= 0.004) continue;
                    var dw = (d.U1 - d.U0) * dr.Width;
                    var dh = (d.V1 - d.V0) * dr.Height;
                    if (dw < 2 || dh < 2) continue;
                    var dr2 = d.RadiusRatio > 0 ? Math.Min(dw, dh) * d.RadiusRatio : 0;
                    PushQuad(t, d.TexKey, dw, dh, dr2, 0, 0, rt.Alpha * d.Alpha, d.TexAlpha, xf,
                        d.U0 * dr.Width, d.V0 * dr.Height);
                }
            }

            // 右上角 ✕（平时不显示，指针挪到卡片右上角才淡入）。用卡片同一个透视变换画，
            // 所以它贴在斜卡片的角上；贴图是"圆底 + 白叉"，useTexAlpha 让圆外全透明。
            if (rt.CloseTexKey != 0 && rt.CloseAlpha > 0.004 &&
                CloseBadgeGeometry(rt, out _, out _, out var cb, out var coffX, out var coffY))
            {
                var key = rt.CloseHot && rt.CloseHotTexKey != 0 ? rt.CloseHotTexKey : rt.CloseTexKey;
                PushQuad(t, key, cb, cb, cb * 0.5, cb * 0.18, 0.34, rt.Alpha * rt.CloseAlpha, true, xf,
                    coffX, coffY);
            }

            // 应用角标：挂在卡片靠外下角。用卡片同一个透视变换画 ——
            // 以前角标是正对着画的（tilt=0），卡片一斜角标就悬空、和卡片边缘对不上。
            if (rt.IconTexKey == 0) continue;
            var b = dr.Width * rt.IconRatio;
            if (b < 6) continue;
            var bx = _right ? dr.Width - b * 0.78 : -b * 0.22;
            var by = dr.Height - b * 0.72;
            PushQuad(t, rt.IconTexKey, b, b, b * rt.IconRadiusRatio, b * 0.16, 0.34, rt.Alpha, true, xf, bx, by);
        }

        // 整个绘制（含 Present）都在 _gpuLock 里：UI 线程上传纹理用的是同一个 context，
        // D3D11 的 immediate context 不是线程安全的，交错调用会偶发崩溃。
        lock (_gpuLock)
        {
            if (t.Rtv == null)
            {
                t.Buf = t.Swap.GetBuffer<ID3D11Texture2D>(0);
                t.Rtv = _device.CreateRenderTargetView(t.Buf);
            }

            _context.OMSetRenderTargets(t.Rtv);
            _context.RSSetViewport(new Viewport(0, 0, t.W, t.H));
            _context.RSSetState(_raster);
            _context.IASetInputLayout(_layout);
            _context.IASetVertexBuffer(0, _vb, (uint)Marshal.SizeOf<Vertex>());
            _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            _context.VSSetShader(_vs);
            _context.PSSetShader(_ps);
            _context.PSSetSampler(0, _sampler);
            _context.OMSetBlendState(_blend);
            _context.ClearRenderTargetView(t.Rtv, new Color4(0, 0, 0, 0));

            if (_vertCount > 0)
            {
                var mapped = _context.Map(_vb, 0, MapMode.WriteDiscard);
                try
                {
                    var span = mapped.AsSpan<Vertex>(VertCapacity);
                    _verts.AsSpan(0, _vertCount).CopyTo(span);
                }
                finally { _context.Unmap(_vb, 0); }

                for (var q = 0; q < _vertCount / 6; q++)
                {
                    if (!_textures.TryGetValue(_quadTex[q], out var e) || e.Srv == null) continue;
                    _context.PSSetShaderResource(0, e.Srv);
                    _context.Draw(6, (uint)(q * 6));
                }
            }

            var hr = t.Swap.Present(1u, PresentFlags.None);
            if (hr.Failure && (hr.Code == Vortice.DXGI.ResultCode.DeviceRemoved.Code ||
                               hr.Code == Vortice.DXGI.ResultCode.DeviceReset.Code))
                RunLog.AppendFly($"stage: present failed hr=0x{hr.Code:X8}");
        }
    }

    /// <summary>一张卡片矩形 + 倾斜量 → 透视变换。tilt 0..1：堆叠里的卡片 1，舞台上 0。</summary>
    private TiltXform MakeTilt(WRect r, double tilt)
    {
        var ang = Math.Clamp(tilt, 0, 1) * MaxTiltRad;
        var sin = Math.Sin(ang) * (_right ? -1 : 1);   // 右列时透视反向：左缘更远
        return new TiltXform(
            r.Left + r.Width / 2.0, r.Top + r.Height / 2.0, r.Width, r.Height,
            Math.Cos(ang), sin, Math.Sqrt(r.Width * r.Width + r.Height * r.Height) * TiltFocal);
    }

    /// <summary>
    /// 画一张卡片（或卡片上的角标）。xf 是它所在卡片的透视变换：
    /// 卡片自己用 (0,0) 偏移，角标用 (offX,offY) —— 两者走同一套投影，
    /// 所以角标是"贴在那张斜卡片上"的。着色器拿到的仍是这张图自己的局部坐标，
    /// 圆角和阴影跟着一起倾斜。
    /// </summary>
    private void PushQuad(LayerTarget t, int texKey, double w, double h,
        double radius, double shadow, double shadowAlpha, double alpha, bool useTexAlpha,
        TiltXform xf, double offX = 0, double offY = 0)
    {
        if (_vertCount + 6 > VertCapacity) return;
        if (w < 1 || h < 1) return;
        var pad = Math.Ceiling(shadow * 1.7) + 2;
        var lx0 = -pad; var ly0 = -pad; var lx1 = w + pad; var ly1 = h + pad;

        float Nx(double px) => (float)((px - t.X) / t.W * 2.0 - 1.0);
        float Ny(double py) => (float)(1.0 - (py - t.Y) / t.H * 2.0);

        var qi = _vertCount / 6;
        _quadTex[qi] = texKey;
        var a = new Vector4((float)alpha, (float)shadowAlpha, (float)radius, (float)shadow);
        var i = _vertCount;
        var v = _verts;

        void Put(int idx, double lx, double ly)
        {
            // 先在"这张图自己的局部坐标"里算（给着色器的 SDF 用），再换算到卡片的局部坐标做投影
            xf.Project(offX + lx, offY + ly, out var px, out var py);
            v[idx] = new Vertex
            {
                Pos = new Vector2(Nx(px), Ny(py)),
                Uv = new Vector2((float)(lx / w), (float)(ly / h)),
                G = new Vector4((float)lx, (float)ly, (float)w, (float)h),
                A = a,
                B = new Vector4(useTexAlpha ? 1f : 0f, 0f, 0f, 0f),
            };
        }
        Put(i, lx0, ly0);
        Put(i + 1, lx1, ly0);
        Put(i + 2, lx0, ly1);
        Put(i + 3, lx1, ly0);
        Put(i + 4, lx1, ly1);
        Put(i + 5, lx0, ly1);
        _vertCount += 6;
    }

    /// <summary>
    /// 宽松的"视觉到位"判定：还差 ≤1.5px、速度 &lt; 15px/s —— 人眼已经看不出在动。
    /// 只给"换层 / 揭示真窗口"用；精确落位仍按 RenderFrameOnce 里的严格阈值（0.3px / 2px/s），
    /// 悬停推挤、避让、整列重排都不受影响。
    /// </summary>
    private static bool VisuallySettled(QuadRt rt, double wantExpand, double wantDg) =>
        Math.Abs(rt.X - rt.TX) < 1.5 && Math.Abs(rt.Y - rt.TY) < 1.5 &&
        Math.Abs(rt.W - rt.TW) < 1.5 && Math.Abs(rt.H - rt.TH) < 1.5 &&
        Math.Abs(rt.Tilt - rt.TTilt) < 0.01 &&
        Math.Abs(rt.Vx) < 15 && Math.Abs(rt.Vy) < 15 &&
        Math.Abs(rt.Vw) < 15 && Math.Abs(rt.Vh) < 15 &&
        Math.Abs(rt.VTilt) < 0.2 &&
        Math.Abs(rt.Expand - wantExpand) < 0.01 && Math.Abs(rt.VExpand) < 0.2 &&
        Math.Abs(rt.Dg - wantDg) < 0.01 && Math.Abs(rt.VDg) < 0.2 &&
        rt.AlphaStart < 0 && rt.StagedAt < 0;

    /// <summary>临界阻尼弹簧（解析解，任意 dt 稳定）。与 Dock 渲染层同一套。</summary>
    private static void StepSpring(ref double x, ref double v, double target, double omega, double dt)
    {
        var delta = x - target;
        var e = Math.Exp(-omega * dt);
        var temp = (v + omega * delta) * dt;
        v = (v - omega * temp) * e;
        x = target + (delta + temp) * e;
    }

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
                foreach (var t in new[] { _back, _fly })
                {
                    t.Rtv?.Dispose();
                    t.Buf?.Dispose();
                    t.Visual?.Dispose();
                    t.Target?.Dispose();
                    t.Swap?.Dispose();
                }
                _raster?.Dispose();
                _blend?.Dispose();
                _sampler?.Dispose();
                _layout?.Dispose();
                _vb?.Dispose();
                _ps?.Dispose();
                _vs?.Dispose();
                _dcomp?.Dispose();
                _context?.Dispose();
                _device?.Dispose();
            }
            if (_back.Hwnd != IntPtr.Zero) Native.DestroyWindow(_back.Hwnd);
            if (_fly.Hwnd != IntPtr.Zero) Native.DestroyWindow(_fly.Hwnd);
        }
        catch { /* 退出阶段失败不影响进程结束 */ }
        _back.Hwnd = IntPtr.Zero;
        _fly.Hwnd = IntPtr.Zero;
    }
}
