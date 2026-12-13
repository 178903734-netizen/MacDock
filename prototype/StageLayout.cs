using WRect = System.Windows.Rect;

namespace MacDockPrototype;

/// <summary>
/// 台前调度的几何（全部物理像素）。
///
/// 参照 macOS 的台前调度：屏幕一侧一条"缩略图卡片列"，卡片等宽、不重叠，
/// 每张卡靠外侧一角挂一个应用图标角标；舞台（当前那一组真窗口）占剩余空间。
/// 列可以在左侧（默认）或右侧（设置里选），全部几何由 Right 一个开关决定。
///
/// 纯计算，不碰任何窗口：舞台层和调度器都只读它算出来的矩形，
/// 这样"代理画在哪"和"真窗口该挪到哪"永远是同一套数，交接时不会差几个像素。
/// </summary>
internal sealed class StageLayout
{
    /// <summary>虚拟屏（多显示器时是所有屏幕的并集）。</summary>
    public WRect Virtual;
    /// <summary>舞台区：卡片列另一侧、去掉顶栏和 Dock 之后剩下的那块。</summary>
    public WRect Stage;
    /// <summary>卡片列：靠屏幕一侧的左边界与卡宽。</summary>
    public double CardLeft, CardWidth;
    /// <summary>卡片列上下边界（避开顶栏和 Dock）。</summary>
    public double ColumnTop, ColumnBottom;
    public double Dpi = 1;
    /// <summary>true = 缩略图列贴右侧（舞台在左）；false = 列贴左侧（macOS 默认，舞台在右）。</summary>
    public bool Right;

    /// <summary>
    /// 卡宽占虚拟屏宽的比例。12-05 用户反馈"有点大"：0.115 → 0.09；12-06 再反馈"可以再小点"：0.09 → 0.075
    /// （4K/175% 实测 346px → 288px），配合上下限，读得清窗口内容又不占地方。
    /// </summary>
    private const double CardRatio = 0.075;
    private const double MarginDip = 18;
    /// <summary>组与组（应用与应用）之间的空隙。</summary>
    private const double GroupGapDip = 26;
    /// <summary>同一组里相邻两张卡的空隙。</summary>
    private const double CardGapDip = 16;
    /// <summary>顶栏 / Dock 占掉的高度（DIP）。</summary>
    private const double TopReserveDip = 44;
    private const double BottomReserveDip = 108;

    /// <summary>应用角标边长 = 卡宽 × 这个比例（苹果截图中角标约占卡宽 28%）。</summary>
    public const double BadgeRatio = 0.28;
    /// <summary>角标圆角 = 角标边长 × 这个比例（iOS 图标那种圆角方）。</summary>
    public const double BadgeRadiusRatio = 0.245;
    /// <summary>角标有 22% 悬在卡片靠外那一边的外侧，卡片列要给它让位。</summary>
    public const double BadgeOverhang = 0.22;

    public double BadgeSize => CardWidth * BadgeRatio;

    /// <summary>
    /// 渲染层要盖住卡片列需要的额外留白（物理像素）：阴影模糊 + 悬停展开（12%）+ 透视外扩。
    /// 背景层的 swapchain 只开这一条，不开全屏。
    /// </summary>
    public double ShadowReserve => (34 + 26) * Dpi + CardWidth * 0.14;

    /// <summary>
    /// 卡片列到舞台边线的距离（物理像素，就是那一圈边距）。渲染层靠舞台的那一侧最多留到这里：
    /// 这层窗口的空白处不传点击给别的进程（见 StageLayer.OnWndProc），再多留一像素都是吃点击的死区。
    /// </summary>
    public double StageMargin => MarginDip * Dpi;

    public static StageLayout Compute(double dpi, bool right = false)
    {
        if (dpi <= 0.1) dpi = 1;
        var vx = Native.GetSystemMetrics(Native.SM_XVIRTUALSCREEN);
        var vy = Native.GetSystemMetrics(Native.SM_YVIRTUALSCREEN);
        var vw = Math.Max(1, Native.GetSystemMetrics(Native.SM_CXVIRTUALSCREEN));
        var vh = Math.Max(1, Native.GetSystemMetrics(Native.SM_CYVIRTUALSCREEN));

        var l = new StageLayout { Dpi = dpi, Virtual = new WRect(vx, vy, vw, vh), Right = right };
        var margin = MarginDip * dpi;
        var top = TopReserveDip * dpi;
        var bottom = BottomReserveDip * dpi;

        l.CardWidth = Math.Clamp(vw * CardRatio, 108 * dpi, 252 * dpi);
        l.ColumnTop = vy + top;
        l.ColumnBottom = vy + vh - bottom;

        if (right)
        {
            // 列贴右边：角标悬在卡片右缘外侧（朝屏幕外），舞台只需要让出卡片本身 + 边距 ——
            // 和左列完全镜像：左列时角标朝左悬，舞台同样不多扣角标。
            l.CardLeft = vx + vw - margin - l.CardWidth;
            var stageRight = l.CardLeft - margin;
            l.Stage = new WRect(vx + margin, vy + top,
                Math.Max(64, stageRight - (vx + margin)), Math.Max(64, vh - top - bottom));
        }
        else
        {
            // 列贴左边：角标悬在卡片左缘外侧，卡片列起点要把这块让出来，否则角标被屏幕切掉
            l.CardLeft = vx + margin + l.BadgeSize * BadgeOverhang;
            var stageLeft = l.CardLeft + l.CardWidth + margin;
            l.Stage = new WRect(stageLeft, vy + top,
                Math.Max(64, vx + vw - margin - stageLeft), Math.Max(64, vh - top - bottom));
        }
        return l;
    }

    /// <summary>卡片靠外下角的应用角标（跟着卡片尺寸走，悬停放大时一起放大）。</summary>
    public static WRect BadgeRect(WRect card, bool right)
    {
        var b = card.Width * BadgeRatio;
        return new WRect(
            right ? card.Right - b * (1 - BadgeOverhang) : card.Left - b * BadgeOverhang,
            card.Bottom - b * 0.72,
            b, b);
    }

    /// <summary>以中心为原点缩放一个矩形（悬停放大用）。</summary>
    public static WRect ScaleAbout(WRect r, double s)
    {
        var w = r.Width * s;
        var h = r.Height * s;
        return new WRect(r.Left + (r.Width - w) / 2, r.Top + (r.Height - h) / 2, w, h);
    }

    /// <summary>指针是否落在缩略图列附近（拖窗口避让判定用，比列本身放宽一圈）。</summary>
    public bool PointerNearStack(double x, double y)
    {
        var pad = 24 * Dpi;
        if (y < ColumnTop - pad || y > ColumnBottom + pad) return false;
        return Right
            ? x >= CardLeft - BadgeSize * BadgeOverhang - pad
            : x <= CardLeft + CardWidth + BadgeSize * BadgeOverhang + pad;
    }

    /// <summary>一组窗口在卡片列里的槽位。输入/输出按同样的"组 → 窗口"形状一一对应。
    /// 窗口统一缩到卡宽（保持宽高比），不重叠；总高超出可用高度时整体等比缩小。</summary>
    public List<List<WRect>> StackRects(IReadOnlyList<IReadOnlyList<WRect>> groups)
    {
        var result = new List<List<WRect>>();
        if (groups.Count == 0) return result;

        var gap = CardGapDip * Dpi;
        var groupGap = GroupGapDip * Dpi;

        // 摊平成一列"块"（每扇窗口一块），同时记住它属于哪一组 —— 排布交给 PlaceBlocks，
        // 应用组卡片（一个组一块）才能和普通卡排在同一个列里不重叠。
        var blocks = new List<(double Height, double GapBefore)>();
        var owner = new List<(int Group, int Index)>();
        for (var gi = 0; gi < groups.Count; gi++)
        {
            var g = groups[gi];
            for (var i = 0; i < g.Count; i++)
            {
                var aspect = g[i].Width > 1 ? g[i].Height / g[i].Width : 0.6;
                aspect = Math.Clamp(aspect, 0.35, 2.2);
                var before = i == 0 ? (gi == 0 ? 0 : groupGap) : gap;
                blocks.Add((CardWidth * aspect, before));
                owner.Add((gi, i));
            }
        }

        var rects = PlaceBlocks(blocks);
        foreach (var g in groups) result.Add(new List<WRect>(new WRect[g.Count]));
        for (var k = 0; k < rects.Count; k++) result[owner[k].Group][owner[k].Index] = rects[k];
        return result;
    }

    /// <summary>
    /// 列排布原语：按"块高 + 块前间距"垂直居中排一列（总高超出可用高度时整体等比缩小）。
    /// blocks 的 GapBefore 对第一块忽略；返回每块的矩形（宽 = 卡宽 × 缩放）。
    ///
    /// 普通卡（一扇窗口一块）和应用组卡（一个组一块）共用它。以前排布写死在 StackRects 里，
    /// 加组卡片时如果各排一套，组卡和普通卡就会互相压住 —— 一条列只能有一套几何。
    /// </summary>
    public List<WRect> PlaceBlocks(IReadOnlyList<(double Height, double GapBefore)> blocks)
    {
        var result = new List<WRect>();
        if (blocks.Count == 0) return result;

        var avail = Math.Max(64, ColumnBottom - ColumnTop);
        var total = 0.0;
        for (var i = 0; i < blocks.Count; i++)
        {
            total += Math.Max(0, blocks[i].Height);
            if (i > 0) total += Math.Max(0, blocks[i].GapBefore);
        }
        var scale = total > avail ? avail / total : 1.0;

        var colW = Math.Max(1, Math.Round(CardWidth * scale));
        var used = total * scale;
        var y = ColumnTop + Math.Max(0, (avail - used) / 2);

        for (var i = 0; i < blocks.Count; i++)
        {
            if (i > 0) y += Math.Max(0, blocks[i].GapBefore) * scale;
            // 全部收到整像素：代理纹理是线性采样，小数像素会让整张图再糊一点。
            // 累加也用取整后的高度，相邻卡片的间距才不会越累越偏。
            var h = Math.Max(1, Math.Round(Math.Max(0, blocks[i].Height) * scale));
            result.Add(new WRect(Math.Round(CardLeft), Math.Round(y), colW, h));
            y += h;
        }
        return result;
    }

    // ---------------- 应用组卡片（12-13） ----------------
    //
    // 组卡不是"某扇窗口的快照"，而是一块底板 + 里面贴着成员窗口的小贴纸 + 底部一行成员图标：
    //  · 一眼看出"这是一组"，而不是一张普通缩略图；
    //  · 贴纸按成员在舞台上的栏序左右排开、栏内多窗口错开露边，和点开以后看到的布局对得上；
    //  · 没在运行的成员没有贴纸，但图标条里那一格还在（画成半透明），组里"有谁"始终看得见。

    /// <summary>组卡片的高宽比（高 / 宽）。0.62 ≈ 舞台区常见比例，读起来像"一扇整屏"。</summary>
    public const double SetCardAspect = 0.62;
    /// <summary>组卡片里内容的内缩（占卡宽比例）。</summary>
    public const double SetInnerPad = 0.045;
    /// <summary>组卡片底部成员图标条占的高度（占卡宽比例）。</summary>
    public const double SetIconStrip = 0.17;
    /// <summary>成员图标边长 / 卡宽。</summary>
    public const double SetIconRatio = 0.115;

    public double SetCardHeight => CardWidth * SetCardAspect;

    /// <summary>同一组里相邻两张卡的空隙（物理像素）。ComputeSlots 自己摊平列条目时要它。</summary>
    public double CardGap => CardGapDip * Dpi;
    /// <summary>组与组之间的空隙（物理像素）。</summary>
    public double GroupGap => GroupGapDip * Dpi;

    /// <summary>
    /// 组卡片里"错开叠放"的窗口层（12-13 视觉改版，方案 A）：
    /// 前层（活动成员）贴卡片左上、铺满卡宽，后层依次往右下错开、略小一点 ——
    /// 读起来就是一叠窗口，和单个窗口的缩略图是同一套视觉语言。
    /// 每层都严格落在卡片矩形内：贴纸绘制不做裁剪，越界的部分会画到卡片外面。
    /// 返回顺序 = 传入顺序（前层在前）；绘制要反着来（后层先画，前层压在上面）。
    /// </summary>
    public List<WRect> SetStackRects(WRect card, IReadOnlyList<WRect> members, int maxLayers = 3)
    {
        var result = new List<WRect>();
        if (card.Width < 8 || card.Height < 8) return result;
        var n = Math.Min(Math.Max(0, members.Count), maxLayers);
        // 三层"同尺寸、往右下错开"，每层都露出 L 形边（约卡宽 5.5% ≈ 16px）。
        // 之前是"前层铺满卡片、后层只从右下露一条"，结果组卡和普通卡几乎分不清
        // （自检实测：mean=233 / corner=252，整张卡就是一张浅色窗口）。
        var step = card.Width * 0.055;
        var span = (n - 1) * step;
        for (var i = 0; i < n; i++)
        {
            var off = i * step;
            var w = Math.Max(8, card.Width - span);
            var h = Math.Max(8, card.Height - span);
            var aspect = members[i].Width > 1 ? members[i].Height / members[i].Width : SetCardAspect;
            aspect = Math.Clamp(aspect, 0.35, 2.2);
            var bh = Math.Min(h, w * aspect);
            result.Add(new WRect(Math.Round(card.Left + off), Math.Round(card.Top + off),
                Math.Max(1, Math.Round(w)), Math.Max(1, Math.Round(bh))));
        }
        return result;
    }

    /// <summary>
    /// 组卡片底部那一行成员图标（最多画 5 个，多于 5 个只画前 5 个 —— 卡片只有那么宽）。
    /// 返回归一化矩形：宽按卡片宽度取比例，高按卡片高度取比例（两个比例不同，图标才是正方形）。
    /// 之所以返回归一化值，是因为卡片会随悬停放大 / 整列重排改变实际尺寸，图标要跟着一起缩放。
    /// </summary>
    public List<WRect> SetIconRects(int count)
    {
        var list = new List<WRect>();
        if (count <= 0) return list;
        var shown = Math.Min(count, 5);
        var size = SetIconRatio;                       // 相对卡宽
        var gap = SetIconRatio * 0.26;                 // 相对卡宽
        var totalW = shown * size + (shown - 1) * gap;
        // 靠右下角对齐（方案 A：图标挂在叠放窗口的右下，像 macOS 堆叠上的成员标识），
        // 以前是水平居中，会和窗口画面抢视觉重心。
        var x0 = 1 - totalW - SetInnerPad * 0.6;
        var hNorm = size / SetCardAspect;              // 相对卡高
        var y0 = 1 - SetInnerPad / SetCardAspect - hNorm;
        for (var i = 0; i < shown; i++)
            list.Add(new WRect(x0 + i * (size + gap), y0, size, hNorm));
        return list;
    }

    /// <summary>
    /// 一组窗口在舞台上的矩形（12-06h：堆叠 + 露边切换，对齐 macOS 台前调度原版策略）。
    /// 活动窗口独占舞台（只缩到塞得进、居中）；其余窗口压在它后面、往"远离卡片列"
    /// 的方向错开 28dip 露出一条边 —— 在 Windows 上点这条露边就是系统原生的"点中置顶"，
    /// 不用写任何命中逻辑。想并排的用户自己把窗口拖出去摆（调度器平时不收回拖动的窗口）。
    /// 以前同组一律横向并排再整体等比缩：B站开播放窗时两扇各缩一半，视频太小（12-06 用户反馈）。
    /// </summary>
    public List<WRect> StageRects(IReadOnlyList<WRect> windows, int activeIndex = 0) =>
        StageRectsIn(Stage, windows, activeIndex);

    /// <summary>
    /// 多栏舞台（并排）：Stage 横向均分成 columnStarts.Count 栏（栏间 24dip），每栏内沿用单栏规则。
    /// columnStarts = 每栏在 windows 里的起始下标（[0, 2] = 第一栏 0..1、第二栏 2..end）；
    /// activeInColumn = 每栏的活动窗口下标（相对 windows 的绝对下标）。返回与 windows 等长的矩形。
    /// 只有一栏时和 StageRects 完全一样，现有调用点不受影响。
    /// </summary>
    public List<WRect> StageRectsMulti(IReadOnlyList<WRect> windows,
        IReadOnlyList<int> columnStarts, IReadOnlyList<int> activeInColumn)
    {
        if (windows.Count == 0) return new List<WRect>();
        var cols = columnStarts.Count;
        if (cols <= 1) return StageRects(windows, activeInColumn.Count > 0 ? activeInColumn[0] : 0);

        var result = new WRect[windows.Count];
        var gap = 24 * Dpi;
        var colW = Math.Max(64, (Stage.Width - gap * (cols - 1)) / cols);
        for (var c = 0; c < cols; c++)
        {
            var start = columnStarts[c];
            var end = c + 1 < cols ? columnStarts[c + 1] : windows.Count;
            if (start < 0 || start >= windows.Count || start >= end) continue;
            end = Math.Min(end, windows.Count);
            var sub = new List<WRect>(end - start);
            for (var i = start; i < end; i++) sub.Add(windows[i]);
            var area = new WRect(Stage.Left + c * (colW + gap), Stage.Top, colW, Stage.Height);
            var active = c < activeInColumn.Count ? activeInColumn[c] - start : 0;
            var rects = StageRectsIn(area, sub, active);
            for (var i = 0; i < rects.Count; i++) result[start + i] = rects[i];
        }
        // 兜底：没算到的位置保持窗口原矩形，别给出 0 尺寸（调用方会按它 SetWindowPos）
        for (var i = 0; i < result.Length; i++)
            if (result[i].Width <= 0) result[i] = windows[i];
        return result.ToList();
    }

    /// <summary>单栏排版：area 是这一栏可用的矩形（整块 Stage，或并排时的一栏）。</summary>
    private List<WRect> StageRectsIn(WRect area, IReadOnlyList<WRect> windows, int activeIndex = 0)
    {
        var result = new List<WRect>();
        if (windows.Count == 0) return result;
        if (activeIndex < 0 || activeIndex >= windows.Count) activeIndex = 0;
        var cx = area.Left + area.Width / 2;
        var cy = area.Top + area.Height / 2;

        double FitScale(WRect r)
        {
            var w = Math.Max(64, r.Width);
            var h = Math.Max(48, r.Height);
            return Math.Min(1.0, Math.Min(area.Width / w, area.Height / h));
        }

        // 活动窗口：适配舞台、居中，独占前台
        var a = windows[activeIndex];
        var ascale = FitScale(a);
        var aw = a.Width * ascale;
        var ah = a.Height * ascale;
        var ax = cx - aw / 2;
        var ay = cy - ah / 2;

        // 后面的窗口逐个错开：远离卡片列 + 往下，各露一条边；错开量封顶避免越飘越远
        var step = 28 * Dpi;
        var dx = Right ? -step : step;    // 列在右 → 往左错；列在左 → 往右错
        var behind = 0;
        for (var i = 0; i < windows.Count; i++)
        {
            if (i == activeIndex) { result.Add(Snap(new WRect(ax, ay, aw, ah))); continue; }
            var r = windows[i];
            var s = FitScale(r);
            var k = Math.Min(++behind, 3);
            var w = r.Width * s;
            var h = r.Height * s;
            // 并排时错开量要夹在本栏内：否则后排会压到隔壁栏，拖放命中会跑到它身上
            var x = cx - w / 2 + dx * k;
            var y = cy - h / 2 + step * k;
            x = Math.Clamp(x, area.Left, Math.Max(area.Left, area.Right - w));
            y = Math.Clamp(y, area.Top, Math.Max(area.Top, area.Bottom - h));
            result.Add(Snap(new WRect(x, y, w, h)));
        }
        return result;
    }

    /// <summary>
    /// 把矩形收到整像素。代理纹理是线性采样：矩形带小数像素时整张图会再糊一点，
    /// 到位后和真窗口（SetWindowPos 只接受整数）也对不齐。
    /// </summary>
    private static WRect Snap(WRect r) =>
        new(Math.Round(r.Left), Math.Round(r.Top), Math.Max(1, Math.Round(r.Width)), Math.Max(1, Math.Round(r.Height)));
}
