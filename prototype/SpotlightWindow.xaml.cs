using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Globalization;
namespace MacDockPrototype;

internal sealed record FocusItem(string Title,string Info,string Kind,string Symbol,Action Run,string? FileName=null,System.Windows.Media.ImageSource? Icon=null)
{
    public string Tint=>Icon!=null?"Transparent":Kind switch {"场景"=>"#8654C8","文件夹"=>"#318FCB","文件"=>"#147F77","窗口"=>"#545BB0","计算"=>"#008664","应用"=>"#4279D5",_=>Title switch{"工作场景"=>"#8654C8","启动台"=>"#147F77","设置中心"=>"#637285",_=>"#3376CD"}};
    private string? initials;
    internal int Rank(string q)
    {
        if(q.Length==0) return 1;
        int i=Title.IndexOf(q,StringComparison.OrdinalIgnoreCase);
        if(i==0)return Title.Length==q.Length?0:1;
        if(i>0)return 3;
        if(q.All(char.IsAsciiLetter)){
            initials??=LaunchpadWindow.PinyinInitials(Title);
            int k=initials.IndexOf(q,StringComparison.OrdinalIgnoreCase);
            if(k>=0)return k==0?2:4;
        }
        return Kind.Contains(q,StringComparison.OrdinalIgnoreCase)?5:99;
    }
}

public partial class SpotlightWindow : Window
{
    readonly List<FocusItem> actions;
    readonly CancellationTokenSource stop=new();
    List<FocusItem> files=new();
    int generation;
    bool scanning;
    internal SpotlightWindow(List<FocusItem> source)
    {
        InitializeComponent();
        actions=source;
        var work=SystemParameters.WorkArea;
        Width=Math.Min(Width,work.Width);
        Height=Math.Min(Height,work.Height);
        Left=work.Left+(work.Width-Width)*.5;Top=work.Top+(work.Height-Height)*.31;
        Loaded+=(_,_)=>{
            Query.Focus();Keyboard.Focus(Query);
            if(SystemParameters.ClientAreaAnimation)
                Frame.BeginAnimation(OpacityProperty,new DoubleAnimation(.78,1,TimeSpan.FromMilliseconds(115)){FillBehavior=FillBehavior.Stop});
        };
        Deactivated+=(_,_)=>Dispatcher.InvokeAsync(()=>{if(IsVisible&&!IsActive)Close();});
        Closed+=(_,_)=>{stop.Cancel();generation++;};
        Query.TextChanged+=(_,_)=>{Hint.Visibility=Query.Text.Length==0?Visibility.Visible:Visibility.Collapsed;RefreshResults();};
        PreviewKeyDown+=Keys;
        RefreshResults();
    }
    internal void AddApps(IEnumerable<FocusItem> apps)
    {
        var known=actions.Where(x=>x.Kind=="应用").Select(x=>x.Title).ToHashSet(StringComparer.OrdinalIgnoreCase);
        actions.AddRange(apps.Where(x=>known.Add(x.Title)));
        RefreshResults();
    }
    internal static void Open(string target)=>Process.Start(new ProcessStartInfo(target){UseShellExecute=true})?.Dispose();
    void Dismiss(object sender,MouseButtonEventArgs e)=>Close();
    void Keys(object sender,KeyEventArgs e)
    {
        if(e.Key==Key.Escape){e.Handled=true;Close();return;}
        if(e.Key is Key.Up or Key.Down && Results.Items.Count>0){
            int n=Results.Items.Count;
            Results.SelectedIndex=(Results.SelectedIndex+(e.Key==Key.Down?1:-1)+n)%n;
            Results.ScrollIntoView(Results.SelectedItem);e.Handled=true;return;
        }
        if(e.Key==Key.Enter){
            e.Handled=true;
            if(Results.SelectedItem!=null)Execute(false);
            else if(Query.Text.Trim().Length>0) { var version=generation; Dispatcher.InvokeAsync(async ()=> {
                for(int i=0;i<12&&version==generation && Results.SelectedItem==null;i++)await Task.Delay(25);
                if(IsActive && version==generation && Results.SelectedItem!=null)Execute(false);
            }); }
        }
        if(e.Key==Key.Space && Keyboard.Modifiers==ModifierKeys.Shift){
            e.Handled=true;Query.SelectedText=" ";Query.CaretIndex=Query.SelectionStart+1;Query.SelectionLength=0;return;
        }
        if(e.Key==Key.Space && Keyboard.Modifiers==ModifierKeys.None && Results.SelectedItem is FocusItem{FileName:not null}){
            e.Handled=true;Execute(true);
        }
    }
    void SelectRow(object sender,MouseButtonEventArgs e)
    {
        if(ItemsControl.ContainerFromElement(Results,e.OriginalSource as DependencyObject) is ListBoxItem row && row.DataContext is FocusItem item)
        { Results.SelectedItem=item;Execute(false); }
    }
    void Execute(bool preview)
    {
        if(Results.SelectedItem is not FocusItem item)return;
        Close();
        try{if(preview && item.FileName!=null)QuickLook.Show(item.FileName);else item.Run();}
        catch(Exception ex){DockWindow.ShowDesktopError(ex.Message);}
    }
    internal static string? Calculate(string q)
    {
        q=q.Replace('×','*').Replace('÷','/').TrimEnd('=');
        if(q.Length<3 || q.Length>96 || !q.Any(char.IsAsciiDigit) || q.Any(c=>!char.IsAsciiDigit(c)&&!" .()+-*/".Contains(c)) || !q.Any(c=>"+-*/".Contains(c)))return null;
        try{
            using var table=new System.Data.DataTable{Locale=CultureInfo.InvariantCulture};
            var val=Convert.ToDecimal(table.Compute(q,""),CultureInfo.InvariantCulture);
            return val.ToString("0.############",CultureInfo.InvariantCulture);
        }catch{return null;}
    }
    bool requested;
    internal static bool Eligible(string name) => name is not ("node_modules" or "obj" or "bin" or "02_工作区" or "90_归档");
    async void RefreshResults()
    {
        string q=Query.Text.Trim();
        int id=++generation;
        try{
            if(q.Length==0){ShowList(actions.Take(24).ToList(),q);return;}
            Results.SelectedIndex=-1;
            if(!requested && Calculate(q)==null){requested=true;_=LoadFiles();}
            await Task.Delay(65,stop.Token);
            if(id!=generation)return;
            var snap=actions.ToArray();var index=files;
            var hits=await Task.Run(()=>Search(snap,index,q),stop.Token);
            if(id!=generation)return;
            var sum=Calculate(q);
            if(sum!=null) hits.Insert(0,new(sum,"按 Enter 复制结果","计算","\uE8EF",()=>Clipboard.SetText(sum)));
            ShowList(hits,q);
        }catch(OperationCanceledException){}catch(Exception e){RunLog.AppendFly("search: "+e.GetType().Name);}
    }
    internal static List<FocusItem> Search(FocusItem[] baseItems,List<FocusItem> index,string q)=>
        baseItems.Concat(index).Select(it=>(it,score:it.Rank(q))).Where(x=>x.score<99)
        .OrderBy(x=>x.score).ThenBy(x=>x.it.Kind is "应用" or "场景" or "操作"?0:1)
        .Take(48).Select(x=>x.it).ToList();
    void ShowList(List<FocusItem> rows,string query)
    {
        var prev=Results.SelectedItem as FocusItem;
        Results.ItemsSource=rows;
        Section.Text=query==""?"常用操作":"搜索结果";
        Status.Text=scanning?"正在查找本地文件":query==""?"应用、文件与窗口":rows.Count>=48?"前 48 项":$"{rows.Count} 项";
        Empty.Visibility=rows.Count==0&&!scanning?Visibility.Visible:Visibility.Collapsed;
        if(rows.Count>0){
            Results.SelectedIndex=prev==null?0:Math.Max(0,rows.IndexOf(prev));
            Results.ScrollIntoView(Results.SelectedItem);
        }
    }
    async Task LoadFiles()
    {
        scanning=true;
        try{
            var result=await Task.Run(()=>Scan(stop.Token));
            if(!stop.IsCancellationRequested)files=result;
        }catch(OperationCanceledException){}catch(Exception ex){RunLog.AppendFly("search files: "+ex.GetType().Name);}
        finally{scanning=false;if(!stop.IsCancellationRequested)RefreshResults();}
    }
    internal static List<FocusItem> Scan(CancellationToken ct)
    {
        var roots=new[]{Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)};
        var queue=new Queue<(string dir,int depth)>(roots.Where(Path.IsPathFullyQualified).Where(p=>!p.StartsWith(@"\\")).Select(p=>(p,0)));
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list=new List<FocusItem>();
        var opts=new EnumerationOptions{IgnoreInaccessible=true,AttributesToSkip=FileAttributes.ReparsePoint|FileAttributes.Hidden|FileAttributes.System|FileAttributes.Offline};
        int work=0;
        while(queue.Count>0 && work<10000){
            var (dir,depth)=queue.Dequeue();
            try{
                foreach(var f in new DirectoryInfo(dir).EnumerateFileSystemInfos("*",opts)){
                    ct.ThrowIfCancellationRequested();
                    if(++work>10000)break;
                    if(!seen.Add(f.FullName))continue;
                    var folder=f is DirectoryInfo;
                    if(folder && depth<3 && Eligible(f.Name))queue.Enqueue((f.FullName,depth+1));
                    if(!folder && !Allowed.Contains(f.Extension))continue;
                    var path=f.FullName;
                    list.Add(new(f.Name,dir,folder?"文件夹":"文件",folder?"\uE8B7":"\uE8A5",()=>Open(path),path));
                }
            }catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or ArgumentException){}
        }
        return list;
    }
    static readonly HashSet<string> Allowed=new(".doc .docx .pdf .xlsx .xls .pptx .ppt .txt .md .csv .png .jpg .jpeg .webp .bmp .gif .mp3 .wav .mp4 .mov .zip .wps .et .dps".Split(' '),StringComparer.OrdinalIgnoreCase);
}

