using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MacDockPrototype;

internal static partial class WorkScenes
{
    internal sealed class SceneWindow : Window
    {
        private readonly StackPanel rows = new(), saved = new();
        private readonly TextBox name = new() { MaxLength=32,FontSize=14,Padding=new Thickness(8,6,8,6),BorderThickness=new Thickness(0), VerticalContentAlignment=VerticalAlignment.Center };
        private readonly CheckBox launch = new() { Content="恢复时补开支持的应用", VerticalContentAlignment=VerticalAlignment.Center };
        private readonly TextBlock status = LabelText("仅保存标题、应用路径和位置，不保存文档内容。",12,"#56657B");
        private readonly List<(CheckBox Check,AppWindow App)> choices = new();
        private static SolidColorBrush Ink(string hex) => new((Color)ColorConverter.ConvertFromString(hex));
        private static TextBlock LabelText(string text,double size=14,string color="#182439",bool bold=false) =>
            new() { Text=text,FontSize=size,Foreground=Ink(color),FontWeight=bold?FontWeights.SemiBold:FontWeights.Normal,
                VerticalAlignment=VerticalAlignment.Center,TextTrimming=TextTrimming.CharacterEllipsis };
        private static Border Card(UIElement child,int padding=14) => new() { Child=child,Padding=new Thickness(padding),
            CornerRadius=new CornerRadius(13),Background=Brushes.White,BorderBrush=Ink("#E3E8F0"),BorderThickness=new Thickness(1) };
        private static Button ActionButton(string title,RoutedEventHandler handler,bool primary=false)
        {
            var b = new Button { Content=title,FontWeight=FontWeights.SemiBold,FontSize=13,Height=34,
                Padding=new Thickness(14,0,14,0),Cursor=Cursors.Hand, Background=Ink(primary?"#2166E7":"#EBF2FF"),
                Foreground=primary?Brushes.White:Ink("#2058BD") };
            b.Template = (ControlTemplate)System.Windows.Markup.XamlReader.Parse("""
                <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="Button">
                  <Border Name="frame" Background="{TemplateBinding Background}" Padding="{TemplateBinding Padding}" CornerRadius="8">
                    <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
                  </Border>
                  <ControlTemplate.Triggers>
                    <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="frame" Property="Opacity" Value=".82"/></Trigger>
                    <Trigger Property="IsPressed" Value="True"><Setter TargetName="frame" Property="Opacity" Value=".64"/></Trigger>
                  </ControlTemplate.Triggers>
                </ControlTemplate>
                """);
            b.Click += handler;
            return b;
        }
        private static DockPanel Line(UIElement left,params FrameworkElement[] right)
        {
            var row = new DockPanel();
            foreach (var child in right.Reverse())
            {
                child.Margin=new Thickness(8,0,0,0);
                DockPanel.SetDock(child,Dock.Right);
                row.Children.Add(child);
            }
            row.Children.Add(left);
            return row;
        }
        private static ScrollViewer Scroll(StackPanel panel) => new() { Content=panel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled };
        private sealed class HeightLimit : System.Windows.Data.IValueConverter
        {
            public object Convert(object v, Type t,object arg,System.Globalization.CultureInfo culture) => Math.Max(492, (double)v-38);
            public object ConvertBack(object v,Type t,object arg,System.Globalization.CultureInfo culture) => throw new NotSupportedException();
        }
        internal SceneWindow()
        {
            Title="工作场景 · MacDock";
            Width=732; Height=668; MinWidth=536; MinHeight=470;
            MaxHeight=SystemParameters.WorkArea.Height; MaxWidth=SystemParameters.WorkArea.Width;
            WindowStartupLocation=WindowStartupLocation.CenterScreen;
            Background=Ink("#F6F7FA"); FontFamily=new FontFamily("Microsoft YaHei UI"); FontSize=13;
            UseLayoutRounding=true;
            var root=new DockPanel { Margin=new Thickness(24,20,24,18) };
            root.MinHeight=492;
            Content=new ScrollViewer { Content=root, VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled };
            root.SetBinding(HeightProperty,new System.Windows.Data.Binding("ViewportHeight") { Source=Content, Converter=new HeightLimit() });
            void Pin(FrameworkElement child,Dock side,int gap)
            {
                DockPanel.SetDock(child,side);
                child.Margin=side==Dock.Top?new Thickness(0,0,0,gap):new Thickness(0,gap,0,0);
                root.Children.Add(child);
            }
            Pin(Line(LabelText("工作场景",25,"#17253B",true),ActionButton("刷新窗口",(_,_)=>RefreshList())),Dock.Top,5);
            Pin(LabelText("选择当前桌面的窗口，保存它们在各个屏幕上的布局。",13,"#53637B"),Dock.Top,16);
            status.TextWrapping=TextWrapping.Wrap;
            Pin(status,Dock.Bottom,12);
            var form = new StackPanel();
            var field=Card(name,2); field.CornerRadius=new CornerRadius(8);
            form.Children.Add(Line(field,ActionButton("保存场景",(_,_)=>Store(),true)));
            launch.Margin=new Thickness(0,12,0,0);
            launch.ToolTip="仅支持标准安装位置的 Chrome、Edge、Firefox、Office、VS Code、Notepad++ 和 Acrobat。不会重开原文档。";
            form.Children.Add(launch);
            Pin(Card(form),Dock.Bottom,12);
            var grid=new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height=GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height=new GridLength(2,GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height=GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height=new GridLength(3,GridUnitType.Star) });
            void Add(FrameworkElement child,int row,int top=0,int bottom=0)
            {
                Grid.SetRow(child,row); child.Margin=new Thickness(0,top,0,bottom); grid.Children.Add(child);
            }
            Add(LabelText("已保存",15,"#253653",true),0,0,8);
            Add(Card(Scroll(saved),8),1);
            Add(Line(LabelText("当前窗口",15,"#253653",true),ActionButton("全选",(_,_)=>SelectAll(true)),ActionButton("清空",(_,_)=>SelectAll(false))),2,10,8);
            Add(Card(Scroll(rows),8),3);
            root.Children.Add(grid);
            name.Text="新场景"; name.GotKeyboardFocus+=(_,_)=>name.SelectAll();
            Reload(); RefreshList();
        }
        private void SelectAll(bool value) { foreach(var row in choices) row.Check.IsChecked=value; }
        private void Info(string text,bool error=false)
        {
            status.Text=text; status.Foreground=Ink(error?"#AC3F31":"#255DAD");
        }
        private void RefreshList()
        {
            var selected=choices.Where(x=>x.Check.IsChecked==true).Select(x=>x.App.Hwnd).ToHashSet();
            var first=choices.Count==0;
            rows.Children.Clear(); choices.Clear();
            if (Stage) { Info(Conflict,true); return; }
            foreach(var (app,item) in Capture())
            {
                var title=LabelText(item.Title,13); title.ToolTip=item.Title;
                var check=new CheckBox { IsChecked=first?!app.Minimized:selected.Contains(app.Hwnd),
                    Content=title,VerticalContentAlignment=VerticalAlignment.Center,Cursor=Cursors.Hand };
                choices.Add((check,app));
                var appName=LabelText(Path.GetFileNameWithoutExtension(item.Exe),12,"#53647D");
                appName.MaxWidth=135;
                var line=Line(check,appName,LabelText(app.Minimized?"已最小化":item.Max?"最大化":"普通窗口",12,"#62748D"));
                line.Margin=new Thickness(8,9,8,9); rows.Children.Add(line);
            }
            if (choices.Count==0) rows.Children.Add(LabelText("没有可保存的窗口，请打开应用后刷新。",13,"#64748B"));
            else if(!first) Info($"已刷新，共 {choices.Count} 个可选窗口。");
        }
        private bool Confirm(string text) => MessageBox.Show(this,text,"工作场景",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)==MessageBoxResult.Yes;
        private void Store()
        {
            if (Stage) { Info(Conflict,true); return; }
            var key=name.Text.Trim();
            if (key.Length==0) { Info("请填写场景名称。",true);name.Focus();return; }
            var picked=choices.Where(x=>x.Check.IsChecked==true).Select(x=>x.App).ToArray();
            if (picked.Length==0) { Info("请至少勾选一个窗口。",true); return; }
            var items=Capture().Where(x=>picked.Any(p=>p.Hwnd==x.App.Hwnd&&Same.Equals(p.ExePath,x.App.ExePath))).Select(x=>x.Item).ToArray();
            if(items.Length!=picked.Length){ Info("部分窗口已关闭，请刷新后重新选择。",true);return; }
            var list=Load();
            if(list.Any(x=>Same.Equals(x.Name,key))&&!Confirm($"替换已保存的「{key}」布局？"))return;
            list.RemoveAll(x=>Same.Equals(x.Name,key));
            list.Insert(0,new Scene(key,launch.IsChecked==true,items));
            if(!Save(list)) { Info("保存失败，请检查配置目录。",true);return; }
            Info($"已保存「{key}」，共 {items.Length} 个窗口。");Reload();
        }
        private void Reload()
        {
            saved.Children.Clear();
            foreach(var scene in Load())
            {
                var label=LabelText(scene.Name,14,"#1F3350",true);
                label.ToolTip=string.Join("\n",scene.Items.Select(i=>i.Title));
                var count=LabelText($"{scene.Items.Length} 个窗口"+(scene.Launch?" · 补开":""),12,"#64748B");
                var open=ActionButton("恢复",async (_,_)=>{Info("正在恢复布局…");Info(await RestoreAsync(scene.Name));});
                var remove=ActionButton("删除",(_,_)=>
                {
                    if(!Confirm($"删除「{scene.Name}」？已打开的窗口会保留。"))return;
                    var list=Load(); list.RemoveAll(x=>Same.Equals(x.Name,scene.Name));
                    if (!Save(list)) {Info("删除失败，请检查配置目录。",true);return;}
                    Reload(); Info("场景已删除。");
                });
                remove.Foreground=Ink("#6A4851"); remove.Background=Ink("#F5F1F3");
                var line=Line(label,count,open,remove); line.Margin=new Thickness(8,4,8,4); saved.Children.Add(line);
            }
            if(saved.Children.Count==0) saved.Children.Add(LabelText("还没有场景。在下方输入名称，保存第一组布局。",13,"#63738C"));
        }
    }
}

