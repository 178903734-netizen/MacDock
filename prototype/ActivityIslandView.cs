using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MacDockPrototype;

internal static class IslandView
{
    static SolidColorBrush Ink(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r,g,b));
        brush.Freeze();
        return brush;
    }
    static readonly Brush Mint = Ink(102,235,190), Gray = Ink(177,180,190), Coral = Ink(255,86,97);
    static TextBlock Label(string text, Brush color, double size=12) => new()
    {
        Text=(text ?? "").Replace('\r',' ').Replace('\n',' '), Foreground=color,
        FontFamily=new FontFamily("Segoe UI, Microsoft YaHei UI"), FontSize=size, FontWeight=FontWeights.Medium,
        VerticalAlignment=VerticalAlignment.Center, TextTrimming=TextTrimming.CharacterEllipsis
    };

    static TextBlock Icon(string symbol, Brush color, double size=15)
    {
        var text = Label(symbol,color,size);
        text.FontFamily = new FontFamily("Segoe MDL2 Assets");
        text.HorizontalAlignment = HorizontalAlignment.Center;
        return text;
    }

    static Border Key(string symbol, string help, bool enabled, Action action, bool primary=false)
    {
        var key = new Border
        {
            Width=34, Height=32, CornerRadius=new CornerRadius(16), Margin=new Thickness(1,0,1,0),
            Background=primary ? Brushes.White : Brushes.Transparent, Child=Icon(symbol,primary ? Brushes.Black : Brushes.White,14),
            ToolTip=help, Opacity=enabled ? 1 : 0.32, Cursor=enabled ? Cursors.Hand : Cursors.Arrow
        };
        key.MouseEnter += (_,_) => { if(enabled) key.Background=primary ? Mint : Ink(48,48,54); };
        key.MouseLeave += (_,_) => key.Background=primary ? Brushes.White : Brushes.Transparent;
        key.MouseLeftButtonUp += (_,e) => { e.Handled=true; if(enabled) action(); };
        return key;
    }

    public static Border Build(IslandState state, Action<int> action)
    {
        var row = new DockPanel();
        var shell = new Border
        {
            Width=state.Expanded ? 344 : state.Kind switch { "volume"=>206, "record"=>152, "task"=>272, _=>220 },
            Height=state.Expanded ? 66 : 32, CornerRadius=new CornerRadius(state.Expanded ? 26 : 16),
            BorderBrush=Ink(47,48,52), BorderThickness=new Thickness(1),
            Padding=new Thickness(14,0,14,0), Background=Ink(7,7,9), Child=row,
            UseLayoutRounding=true, SnapsToDevicePixels=true
        };
        void Side(FrameworkElement el, Dock dock)
        {
            el.VerticalAlignment=VerticalAlignment.Center;
            DockPanel.SetDock(el,dock);
            row.Children.Add(el);
        }
        if (state.Kind=="volume")
        {
            Side(Icon(state.Level == 0 ? "\uE74F" : "\uE767", Brushes.White),Dock.Left);
            Side(Label($"{state.Level}%",Brushes.White),Dock.Right);
            var track = new Border { Width=106, Height=5, CornerRadius=new(3), Background=Ink(58,59,63),
                VerticalAlignment=VerticalAlignment.Center,
                Child=new Border { HorizontalAlignment=HorizontalAlignment.Left, Width=106*state.Level/100d,
                    Background=Brushes.White, CornerRadius=new(3) } };
            row.Children.Add(track);
        }
        else if(state.Kind=="record")
        {
            Side(new Border{ Width=10,Height=10,CornerRadius=new(5),Background=Coral,Margin=new Thickness(0,0,8,0) },Dock.Left);
            Side(Label(state.Detail,Coral,13),Dock.Right);
            row.Children.Add(Label(state.Title,Brushes.White));
        }
        else if(state.Kind=="media")
        {
            shell.Cursor=Cursors.Hand;
            if(!state.Expanded) shell.ToolTip="点击展开播放控制";
            var waves=new StackPanel { Orientation=Orientation.Horizontal,Margin=new Thickness(0,0,11,0) };
            foreach (int h in new[]{6,13,19,10,15,7})
                waves.Children.Add(new Border { Background=Mint, Width=2.5, Height=state.Playing ? h : 4,
                    Margin=new Thickness(1,0,1,0),CornerRadius=new(2),VerticalAlignment=VerticalAlignment.Center });
            Side(waves,Dock.Left);
            if (state.Expanded)
            {
                var controls=new StackPanel { Orientation=Orientation.Horizontal,Margin=new Thickness(6,0,0,0) };
                controls.Children.Add(Key("\uE892","上一首",state.Prev,()=>action(-1)));
                controls.Children.Add(Key(state.Playing ? "\uE769":"\uE768",state.Playing ? "暂停":"播放",state.Toggle,()=>action(0),true));
                controls.Children.Add(Key("\uE893","下一首",state.Next,()=>action(1)));
                Side(controls,Dock.Right);
                var metadata = new StackPanel { VerticalAlignment=VerticalAlignment.Center };
                metadata.Children.Add(Label(state.Title,Brushes.White,14));
                metadata.Children.Add(Label(string.IsNullOrWhiteSpace(state.Detail) ? (state.Playing ? "正在播放" : "已暂停") : state.Detail,Gray));
                row.Children.Add(metadata);
            }
            else
            {
                Side(Icon(state.Playing ? "\uE70D" : "\uE769",Gray,12),Dock.Right);
                row.Children.Add(Label(state.Title,Brushes.White,12.5));
            }
        }
        else
        {
            Side(Icon("\uE81E",Mint,16),Dock.Left);
            var title=Label(state.Title,Brushes.White,12.5);
            title.MaxWidth=118;
            title.Margin=new Thickness(9,0,8,0);
            Side(title,Dock.Left);
            var detail=Label(state.Detail,Gray);
            detail.TextAlignment=TextAlignment.Right;
            row.Children.Add(detail);
        }
        return shell;
    }
}
