using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace MacDockPrototype
{
    /// <summary>
    /// "清除全部通知"动画：卡片从上到下依次回拉一点、向右滑出并淡出，
    /// 滑到一半就开始折叠高度，让下面的卡片顺势上移。全部消失后才回调去清数据。
    ///
    /// 用法：
    ///   var cards = ClearAnimator.GetContainers(NotificationList);   // 或 stackPanel.Children.OfType&lt;FrameworkElement&gt;()
    ///   await _clearAnim.PlayAsync(cards, () => Notifications.Clear(), NotificationScroll);
    ///
    /// 单条关闭也能复用：
    ///   await _clearAnim.PlayAsync(new[] { card }, () => Notifications.Remove(item));
    /// </summary>
    public sealed class ClearAnimator
    {
        // ================= 可调参数 =================

        /// <summary>相邻两张卡片的出发间隔（毫秒）</summary>
        public double StaggerMs = 45;

        /// <summary>整体错开时间上限：卡片很多时自动压缩间隔，避免等太久</summary>
        public double MaxTotalStaggerMs = 450;

        /// <summary>单张卡片滑出 + 淡出的时长</summary>
        public double SlideMs = 340;

        /// <summary>单张卡片折叠高度的时长</summary>
        public double CollapseMs = 240;

        /// <summary>滑出进行到多少比例时开始折叠（0.4 到 0.7 之间比较自然，太大会有停顿感）</summary>
        public double CollapseStart = 0.55;

        /// <summary>滑出距离 = 卡片宽度 × 该值 + 24</summary>
        public double SlideDistance = 1.0;

        /// <summary>起步回拉的幅度，0 = 不回拉，0.2 到 0.35 是轻微的"蓄力"感</summary>
        public double Anticipation = 0.25;

        /// <summary>滑出过程中缩小到的比例</summary>
        public double EndScale = 0.92;

        /// <summary>动画期间开 BitmapCache，卡片带阴影或毛玻璃时明显更流畅</summary>
        public bool UseBitmapCache = true;

        public bool IsPlaying { get; private set; }

        // ================= 对外接口 =================

        /// <summary>
        /// cards：要消失的卡片（传"容器"，即带外边距的最外层元素，间距才会一起收起来）
        /// onAllGone：所有卡片都看不见之后调用，在里面清空你的数据源
        /// viewport：卡片所在的 ScrollViewer（可选），只给"当前看得见"的卡片排队错开，屏幕外的一起走
        /// </summary>
        public async Task PlayAsync(IEnumerable<FrameworkElement> cards, Action onAllGone, ScrollViewer? viewport = null)
        {
            if (IsPlaying) return;

            var list = cards.Where(c => c != null && c.ActualHeight > 0).ToList();

            // 没有卡片，或系统关闭了动画效果：直接清
            if (list.Count == 0 || !SystemParameters.ClientAreaAnimation)
            {
                if (onAllGone != null) onAllGone();
                return;
            }

            IsPlaying = true;
            var dispatcher = list[0].Dispatcher;
            var saved = list.Select(Save).ToList();

            // 只有可见的卡片按顺序错开，屏幕外的和最后一张可见的同时走
            var vis = list.Select(c => IsVisibleIn(c, viewport)).ToList();
            int visCount = Math.Max(1, vis.Count(v => v));
            double stagger = Math.Min(StaggerMs, MaxTotalStaggerMs / Math.Max(1, visCount - 1));

            var tcs = new TaskCompletionSource<bool>();
            int pending = list.Count;
            Action done = () => { if (--pending == 0) tcs.TrySetResult(true); };

            int rank = 0;
            double maxDelay = 0;
            for (int i = 0; i < list.Count; i++)
            {
                double delay = vis[i] ? rank++ * stagger : (visCount - 1) * stagger;
                if (delay > maxDelay) maxDelay = delay;
                AnimateOut(list[i], delay, done);
            }

            // 保险：万一某个动画没触发 Completed（元素被卸载等），超时后也继续往下走
            double total = maxDelay + SlideMs * CollapseStart + CollapseMs + 600;
            await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromMilliseconds(total)));

            try
            {
                if (onAllGone != null) onAllGone();
            }
            finally
            {
                IsPlaying = false;
                // 等数据清空、容器被移除并渲染完，再把样式还原。
                // 开了虚拟化的列表会复用容器，不还原的话下一条新通知会是透明的。
                _ = dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    foreach (var s in saved) Restore(s);
                }));
            }
        }

        /// <summary>取出 ItemsControl 里已生成的所有卡片容器</summary>
        public static List<FrameworkElement> GetContainers(ItemsControl ic)
        {
            var result = new List<FrameworkElement>();
            for (int i = 0; i < ic.Items.Count; i++)
            {
                var fe = ic.ItemContainerGenerator.ContainerFromIndex(i) as FrameworkElement;
                if (fe != null) result.Add(fe);
            }
            return result;
        }

        // ================= 单张卡片的动画 =================

        private void AnimateOut(FrameworkElement c, double delayMs, Action done)
        {
            double w = c.ActualWidth;
            double h = c.ActualHeight;
            TimeSpan begin = Ms(delayMs);

            // 位移 + 缩放，以卡片中心为原点
            var tx = new TranslateTransform();
            var sc = new ScaleTransform(1, 1);
            var group = new TransformGroup();
            group.Children.Add(sc);
            group.Children.Add(tx);
            c.RenderTransformOrigin = new Point(0.5, 0.5);
            c.RenderTransform = group;
            c.IsHitTestVisible = false;

            if (UseBitmapCache)
                c.CacheMode = new BitmapCache(VisualTreeHelper.GetDpi(c).DpiScaleX);

            // 1) 滑出：先轻微回拉，再加速飞向右侧
            var slide = new DoubleAnimation(0, w * SlideDistance + 24, Ms(SlideMs))
            {
                BeginTime = begin,
                EasingFunction = new BackEase { EasingMode = EasingMode.EaseIn, Amplitude = Anticipation }
            };
            tx.BeginAnimation(TranslateTransform.XProperty, slide);

            // 2) 缩小一点点，增加"被推走"的层次
            var shrink = new DoubleAnimation(1, EndScale, Ms(SlideMs))
            {
                BeginTime = begin,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            };
            sc.BeginAnimation(ScaleTransform.ScaleXProperty, shrink);
            sc.BeginAnimation(ScaleTransform.ScaleYProperty, shrink);

            // 3) 淡出：比位移晚一点开始，开头先让人看清它在动
            var fade = new DoubleAnimation(1, 0, Ms(SlideMs * 0.8))
            {
                BeginTime = begin + Ms(SlideMs * 0.2),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            };
            c.BeginAnimation(UIElement.OpacityProperty, fade);

            // 4) 折叠：滑到一半就开始，高度和上下外边距一起收起，下面的卡片顺势上移
            TimeSpan collapseBegin = begin + Ms(SlideMs * CollapseStart);
            var collapseEase = new CubicEase { EasingMode = EasingMode.EaseInOut };

            c.MaxHeight = h;   // 先把 MaxHeight 固定成当前高度，动画才有起点（对 Height=Auto 和固定 Height 都有效）
            var collapse = new DoubleAnimation(h, 0, Ms(CollapseMs))
            {
                BeginTime = collapseBegin,
                EasingFunction = collapseEase
            };
            collapse.Completed += (s, e) => done();
            c.BeginAnimation(FrameworkElement.MaxHeightProperty, collapse);

            Thickness m = c.Margin;
            if (m.Top != 0 || m.Bottom != 0)
            {
                var marginAnim = new ThicknessAnimation(m, new Thickness(m.Left, 0, m.Right, 0), Ms(CollapseMs))
                {
                    BeginTime = collapseBegin,
                    EasingFunction = collapseEase
                };
                c.BeginAnimation(FrameworkElement.MarginProperty, marginAnim);
            }
        }

        // ================= 状态保存与还原 =================

        private sealed class Saved
        {
            public FrameworkElement El = null!;
            public double Opacity, MaxHeight;
            public Thickness Margin;
            public Transform? Transform;
            public Point Origin;
            public bool HitTest;
            public CacheMode? Cache;
        }

        private static Saved Save(FrameworkElement c)
        {
            return new Saved
            {
                El = c,
                Opacity = c.Opacity,
                MaxHeight = c.MaxHeight,
                Margin = c.Margin,
                Transform = c.RenderTransform,
                Origin = c.RenderTransformOrigin,
                HitTest = c.IsHitTestVisible,
                Cache = c.CacheMode
            };
        }

        private static void Restore(Saved s)
        {
            var c = s.El;
            c.BeginAnimation(UIElement.OpacityProperty, null);
            c.BeginAnimation(FrameworkElement.MaxHeightProperty, null);
            c.BeginAnimation(FrameworkElement.MarginProperty, null);
            c.Opacity = s.Opacity;
            c.MaxHeight = s.MaxHeight;
            c.Margin = s.Margin;
            c.RenderTransform = s.Transform;
            c.RenderTransformOrigin = s.Origin;
            c.IsHitTestVisible = s.HitTest;
            c.CacheMode = s.Cache;
        }

        // ================= 小工具 =================

        private static TimeSpan Ms(double ms)
        {
            return TimeSpan.FromMilliseconds(ms);
        }

        private static bool IsVisibleIn(FrameworkElement el, ScrollViewer? sv)
        {
            if (sv == null) return true;
            try
            {
                Rect r = el.TransformToAncestor(sv)
                           .TransformBounds(new Rect(0, 0, el.ActualWidth, el.ActualHeight));
                return r.Bottom > 0 && r.Top < sv.ViewportHeight;
            }
            catch
            {
                return false;   // 不在 sv 的可视树里
            }
        }
    }
}
