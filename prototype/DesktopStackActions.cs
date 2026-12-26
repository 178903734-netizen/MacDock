using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;

namespace MacDockPrototype;

internal partial class DesktopStackWindow
{
    DesktopFile? pressed, renaming;
    Point origin;
    bool collapse;
    DesktopFile[] Selected() => Files.SelectedItems.Cast<DesktopFile>().ToArray();
    static DesktopFile? At(object source) => (source as FrameworkElement)?.DataContext as DesktopFile;

    void Press(object sender, MouseButtonEventArgs e)
    {
        if (renaming != null || creating != null || At(e.OriginalSource) is not { } item) return;
        origin = e.GetPosition(this);
        pressed = item;
        collapse = false;
        bool recent = Latest.IsMouseOver;
        bool selected = Files.SelectedItems.Contains(item);
        if (recent || e.ClickCount == 2 || selected && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            Files.Focus();
            if (e.ClickCount == 2)
            {
                pressed = null;
                Open(item);
                return;
            }
            if (recent && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                if (selected) Files.SelectedItems.Remove(item);
                else Files.SelectedItems.Add(item);
            }
            else if (!selected) { Files.UnselectAll(); Files.SelectedItem = item; }
            else collapse = true;
            if (recent) Files.ScrollIntoView(item);
        }
        CaptureMouseOnPress(item);
    }

    void CaptureMouseOnPress(DesktopFile item)
    {
        // 保留 ListBox 的原生 Shift/Ctrl 选择，在它响应后再接管拖出。
        Dispatcher.InvokeAsync(() =>
        {
            if (pressed == item && Mouse.LeftButton == MouseButtonState.Pressed && !dragging) CaptureMouse();
        });
    }

    void Release(object sender, MouseButtonEventArgs e)
    {
        if (pressed == null) return;
        if (collapse) Files.SelectedItem = pressed;
        EndPress();
    }
    void EndPress()
    {
        pressed = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (pendingUpdate && !dragging && modal == 0) RefreshList();
    }
    void Move(object sender, MouseEventArgs e)
    {
        if (pressed == null || dragging) return;
        if (e.LeftButton != MouseButtonState.Pressed) { EndPress(); return; }
        var delta = e.GetPosition(this) - origin;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var items = Selected();
        if (!items.Contains(pressed)) { EndPress(); return; }
        dragging = true;
        EndPress();
        try
        {
            var data = new DataObject(DataFormats.FileDrop, items.Select(i => i.Path).ToArray());
            var effect = DragDrop.DoDragDrop(this, data, DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
            if (effect != DragDropEffects.None) Dismiss();
        }
        catch (Exception) { DockWindow.ShowDesktopError("拖出文件失败，请重试。"); }
        finally { dragging = false; EndPress(); }
    }

    void Context(object sender, MouseButtonEventArgs e)
    {
        if (renaming != null || creating != null) return;
        if (At(e.OriginalSource) is not { } file)
        {
            // 空白处右键 = 新建菜单（只认文件网格区域，免得点顶栏按钮也弹）
            if (!Files.IsMouseOver) return;
            e.Handled = true;
            Popup(BuildNewMenu());
            return;
        }
        e.Handled = true;
        if (!Files.SelectedItems.Contains(file)) Files.SelectedItem = file;
        var items = Selected();
        var menu = DockWindow.CreateMenu();
        if (items.Length == 1)
        {
            MenuAction(menu, "打开", () => Open(file));
            MenuAction(menu, "快速预览    空格", () => Preview(file));
            MenuAction(menu, "在资源管理器中定位", () => Reveal(file.Path));
            MenuAction(menu, "重命名    F2", () => Rename(file));
        }
        MenuAction(menu, "复制    Ctrl+C", () => Copy(items));
        MenuAction(menu, "复制路径", () => Copy(items, true));
        MenuAction(menu, "移到回收站…", () => Trash(items));
        Popup(menu);
    }
    static void MenuAction(ContextMenu menu, string label, Action act)
    {
        var item = new MenuItem { Header = label };
        item.Click += (_,_) => act();
        menu.Items.Add(item);
    }
    void Popup(ContextMenu menu)
    {
        modal++;
        menu.PlacementTarget = Sheet;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.Closed += (_,_) => { modal--; if (pendingUpdate && modal == 0) RefreshList(); };
        menu.IsOpen = true;
    }

    void Keys(object sender, KeyEventArgs e)
    {
        if (creating != null)
        {
            if (e.Key == Key.Escape) CancelNew(this, e);
            else if (e.Key == Key.Enter) SaveNew(this, e);
            else return;
            e.Handled = true;
            return;
        }
        if (renaming != null)
        {
            if (e.Key == Key.Escape) CancelRename(this, e);
            else if (e.Key == Key.Enter) SaveName(this, e);
            else return;
            e.Handled = true;
            return;
        }
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var items = Selected();
        if (e.Key == Key.Escape) { if (Query.Text.Length > 0) Query.Clear(); else Dismiss(); }
        else if (ctrl && e.Key == Key.F) { Query.Focus(); Query.SelectAll(); }
        else if (e.Key == Key.F5) catalog.Refresh();
        else if (Query.IsKeyboardFocusWithin)
        {
            if (Files.Items.Count == 0) return;
            if (e.Key == Key.Enter) Open((DesktopFile)Files.Items[0]);
            else if (e.Key == Key.Down)
            {
                Files.SelectedIndex = 0;
                (Files.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem)?.Focus();
            }
            else return;
        }
        else if (ctrl && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && e.Key == Key.N) ShowNew(NewKinds[0]);
        else if (ctrl && e.Key == Key.N) ShowNew(KindOf(".txt"));
        else if (e.Key == Key.Back && folders.Count > 0) Back(this,e);
        else if (ctrl && e.Key == Key.A) Files.SelectAll();
        else if (items.Length == 0) return;
        else if (ctrl && e.Key == Key.C) Copy(items);
        else if (e.Key == Key.Delete) Trash(items);
        else if (items.Length != 1) return;
        else if (e.Key == Key.Enter) Open(items[0]);
        else if (e.Key == Key.Space) Preview(items[0]);
        else if (e.Key == Key.F2) Rename(items[0]);
        else return;
        e.Handled = true;
    }

    void Preview(DesktopFile item)
    {
        try { QuickLook.Show(item.Path, this); }
        catch (Exception) { DockWindow.ShowDesktopError("无法预览此文件。"); }
    }
    void Open(DesktopFile item)
    {
        if (item.Folder)
        {
            folders.Push(item.Path);
            Navigate();
            return;
        }
        if (OpenPath(item.Path)) Dismiss();
    }
    void Back(object sender, RoutedEventArgs e)
    {
        if (folders.TryPop(out _)) Navigate();
    }
    void Navigate()
    {
        catalog.Updated -= Update;
        if (catalog != desktop) catalog.Dispose();
        var path = folders.FirstOrDefault();
        catalog = path == null ? desktop : new DesktopCatalog(Dispatcher, [path]);
        catalog.Updated += Update;
        loaded.Clear();
        BackButton.Visibility = path == null ? Visibility.Collapsed : Visibility.Visible;
        Emblem.Visibility = path == null ? Visibility.Visible : Visibility.Collapsed;
        Location.Text = path == null ? "桌面文件" : Path.GetFileName(path);
        Location.ToolTip = path;
        Hint.Text = path == null ? "搜索桌面" : "搜索此文件夹";
        Query.Clear();
        Files.UnselectAll();
        RefreshList();
        Files.Focus();
        Files.BeginAnimation(OpacityProperty,new System.Windows.Media.Animation.DoubleAnimation(.4,1,TimeSpan.FromMilliseconds(150)));
    }
    internal static bool OpenPath(string path)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            return true;
        }
        catch (Exception) { DockWindow.ShowDesktopError("无法打开文件，请检查文件位置和权限。"); return false; }
    }
    void Reveal(string path)
    {
        try
        {
            using var process = Process.Start("explorer.exe", "/select,\"" + path + "\"");
            Dismiss();
        }
        catch (Exception) { DockWindow.ShowDesktopError("无法定位文件。"); }
    }
    void Explorer(object sender, RoutedEventArgs e) { if (OpenPath(folders.FirstOrDefault() ?? "shell:Desktop")) Dismiss(); }
    void Restore(object sender, RoutedEventArgs e) => RestoreRequested?.Invoke();
    static void Copy(DesktopFile[] items, bool paths = false)
    {
        try
        {
            var files = items.Select(i => i.Path).ToArray();
            if (paths) Clipboard.SetText(string.Join(Environment.NewLine, files));
            else { var list = new StringCollection(); list.AddRange(files); Clipboard.SetFileDropList(list); }
        }
        catch (Exception) { DockWindow.ShowDesktopError("剪贴板正忙，请重试。"); }
    }
    void Trash(DesktopFile[] items)
    {
        if (items.Length == 0) return;
        var label = items.Length == 1 ? $"“{items[0].Name}”" : $"{items.Length} 个项目";
        modal++;
        try
        {
            if (MessageBox.Show(this, $"将{label}移到回收站？", "桌面文件", MessageBoxButton.OKCancel,
                MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK)
                RecycleRequested?.Invoke(items.Select(i => i.Path).ToArray());
        }
        finally { modal--; if (pendingUpdate && modal == 0) RefreshList(); }
    }

    void Rename(DesktopFile item)
    {
        renaming = item;
        modal++;
        Surface.IsEnabled = false;
        RenameLayer.Visibility = Visibility.Visible;
        NewName.Text = item.Name;
        NameError.Text = "";
        NewName.Focus();
        NewName.Select(0, item.Folder ? item.Name.Length : Path.GetFileNameWithoutExtension(item.Name).Length);
    }
    void CancelRename(object sender, RoutedEventArgs e)
    {
        renaming = null;
        modal--;
        RenameLayer.Visibility = Visibility.Collapsed;
        Surface.IsEnabled = true;
        Files.Focus();
        if (pendingUpdate) RefreshList();
    }
    void SaveName(object sender, RoutedEventArgs e)
    {
        if (renaming is not { } file) return;
        var name = NewName.Text.Trim();
        if (name.Length == 0 || name.EndsWith('.') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            NameError.Text = "请输入有效的文件名。";
            return;
        }
        try
        {
            if (name != file.Name)
            {
                string target = Path.Combine(Path.GetDirectoryName(file.Path)!, name);
                if (file.Folder) Directory.Move(file.Path, target);
                else File.Move(file.Path, target);
            }
            CancelRename(this,e);
            catalog.Refresh();
        }
        catch (Exception) { NameError.Text = "无法重命名，请检查重名、文件占用或权限。"; }
    }

    internal static DragDropEffects TransferEffect(DragEventArgs e, string folder, out string[] files)
    {
        files = Array.Empty<string>();
        try
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetData(DataFormats.FileDrop) is not string[] paths)
                return DragDropEffects.None;
            files = paths;
            return ChooseTransfer(paths, folder, e.KeyStates, e.AllowedEffects);
        }
        catch (Exception) { return DragDropEffects.None; }
    }
    internal static DragDropEffects ChooseTransfer(string[] paths, string folder, DragDropKeyStates keys, DragDropEffects allowed)
    {
        if (paths.Length == 0 || !Path.IsPathFullyQualified(folder)) return DragDropEffects.None;
        bool Same(string? a, string? b) => string.Equals(a,b,StringComparison.OrdinalIgnoreCase);
        if (paths.Any(p => !Path.IsPathFullyQualified(p) || Same(Path.GetDirectoryName(p), folder)
            || Same(p,folder) || folder.StartsWith(p.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))) return DragDropEffects.None;
        bool ctrl = keys.HasFlag(DragDropKeyStates.ControlKey);
        bool shift = keys.HasFlag(DragDropKeyStates.ShiftKey);
        bool move = shift || !ctrl && paths.All(p => Same(Path.GetPathRoot(p), Path.GetPathRoot(folder)));
        var effect = move ? DragDropEffects.Move : DragDropEffects.Copy;
        if (ctrl && shift) return DragDropEffects.None;
        if (allowed.HasFlag(effect)) return effect;
        return !shift && allowed.HasFlag(DragDropEffects.Copy) ? DragDropEffects.Copy : DragDropEffects.None;
    }
    internal static async void AcceptDrop(DragEventArgs e, string folder, IntPtr owner)
    {
        e.Handled = true;
        var effect = TransferEffect(e, folder, out var files);
        // Shell 已负责真正的移动。异步操作结束前，不能通知拖动源自行删掉原件。
        e.Effects = effect == DragDropEffects.Move ? DragDropEffects.None : effect;
        if (effect == DragDropEffects.None) return;
        if (!await ShellRecycle.Transfer(files, folder, effect == DragDropEffects.Move, owner))
            DockWindow.ShowDesktopError("传输已取消或未全部完成，请检查目标文件夹。");
    }
    string Target(DragEventArgs e) => At(e.OriginalSource) is { Folder: true } dir ? dir.Path
        : folders.FirstOrDefault() ?? DesktopCatalog.Desktop;
    void DraggingOver(object sender, DragEventArgs e)
    {
        KeepOpen();
        var folder = Target(e);
        e.Handled = true;
        e.Effects = renaming == null && creating == null ? TransferEffect(e, folder, out _) : DragDropEffects.None;
        DropCue.Visibility = e.Effects == DragDropEffects.None ? Visibility.Collapsed : Visibility.Visible;
        DropText.Text = (e.Effects == DragDropEffects.Move ? "移动到 " : "复制到 ") +
            (folder == DesktopCatalog.Desktop ? "桌面" : Path.GetFileName(folder));
    }
    void Dropped(object sender, DragEventArgs e)
    {
        DropCue.Visibility = Visibility.Collapsed;
        if (renaming == null && creating == null) AcceptDrop(e, Target(e), new WindowInteropHelper(this).Handle);
        if (springLoaded) Dismiss();
    }
}
