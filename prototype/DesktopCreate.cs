using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace MacDockPrototype;

// 桌面收纳里的「新建文件 / 文件夹」：类型表 + 命名弹窗 + 各类型最小可用模板内容。
// Office 三件套（docx/xlsx/pptx）直接写一个合法的空 OOXML 包（zip），不是 0 字节文件，
// 双击就能在 Word/Excel/PPT/WPS 里打开。PDF 是带正确 xref 的一页空白 PDF，PNG 是 1×1 透明图。
internal partial class DesktopStackWindow
{
    internal sealed record NewKind(string Label, string Ext, string DefaultName, string Hint);

    static readonly NewKind[] NewKinds =
    {
        new("文件夹", "", "新建文件夹", "在当前文件夹里新建一个文件夹"),
        new("文本文档", ".txt", "新建文件", "纯文本文件，可用记事本打开"),
        new("Markdown 文档", ".md", "新建文件", "Markdown 纯文本，标题已填当前文件名"),
        new("Word 文档", ".docx", "新建文档", "空白 Word 文档，双击用 Word/WPS 打开编辑"),
        new("Excel 工作表", ".xlsx", "新建工作表", "空白 Excel 工作表，双击用 Excel/WPS 打开编辑"),
        new("PowerPoint 演示文稿", ".pptx", "新建演示文稿", "空白演示文稿，双击用 PowerPoint/WPS 打开编辑"),
        new("PDF 文档", ".pdf", "新建文档", "一页空白 PDF"),
        new("图片", ".png", "新建图片", "1×1 透明图片（占位图）"),
        new("HTML 网页", ".html", "新建网页", "最小网页骨架，浏览器打开即可改"),
        new("JSON 文件", ".json", "新建文件", "空 JSON 对象"),
        new("CSV 表格", ".csv", "新建表格", "空 CSV 文件，可用 Excel 打开后另存"),
        new("RTF 文档", ".rtf", "新建文档", "RTF 富文本，Word/WPS 可打开"),
        new("XML 文件", ".xml", "新建文件", "带 XML 声明的空文档"),
        new("ZIP 压缩包", ".zip", "新建压缩包", "空压缩包，往里拖文件即可打包"),
    };

    static NewKind KindOf(string ext) => NewKinds.First(k => k.Ext == ext);

    NewKind? creating;
    string? pendingNewPath;

    void NewClicked(object sender, RoutedEventArgs e) => Popup(BuildNewMenu());

    ContextMenu BuildNewMenu()
    {
        // 平铺菜单：本应用共用的 MenuItem 模板里没有子菜单 Popup（DockWindow.CreateMenu），
        // 带子菜单的项点了不会展开，所以全类型都直接平铺成一级项（和排序/右键菜单一个做法）。
        var menu = DockWindow.CreateMenu();
        var folder = new MenuItem { Header = "新建文件夹" };
        folder.Click += (_, _) => ShowNew(NewKinds[0]);
        menu.Items.Add(folder);
        menu.Items.Add(DockWindow.MenuSeparator());
        foreach (var kind in NewKinds.Skip(1))
        {
            var item = new MenuItem { Header = $"{kind.Label}    {kind.Ext}" };
            item.Click += (_, _) => ShowNew(kind);
            menu.Items.Add(item);
        }
        return menu;
    }

    void ShowNew(NewKind kind)
    {
        if (creating != null || renaming != null) return;
        creating = kind;
        modal++;
        Surface.IsEnabled = false;
        NewLayer.Visibility = Visibility.Visible;
        NewTitle.Text = kind.Ext.Length == 0 ? "新建文件夹" : $"新建文件 — {kind.Label} ({kind.Ext})";
        NewHint.Text = kind.Hint + (kind.Ext.Length == 0 ? "" : $"，将创建为「名称{kind.Ext}」");
        NewItemName.Text = kind.DefaultName;
        NewError.Text = "";
        NewItemName.Focus();
        NewItemName.SelectAll();
    }

    void CancelNew(object sender, RoutedEventArgs e)
    {
        if (creating == null) return;
        creating = null;
        modal--;
        NewLayer.Visibility = Visibility.Collapsed;
        Surface.IsEnabled = true;
        Files.Focus();
        if (pendingUpdate) RefreshList();
    }

    void SaveNew(object sender, RoutedEventArgs e)
    {
        if (creating is not { } kind) return;
        var name = NewItemName.Text.Trim();
        // 用户顺手把扩展名也打出来了（例如「笔记.txt」选的又是文本文档）时不重复拼两遍
        if (kind.Ext.Length > 0 && name.EndsWith(kind.Ext, StringComparison.OrdinalIgnoreCase))
            name = name[..^kind.Ext.Length].Trim();
        if (name.Length == 0 || name.EndsWith('.') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            NewError.Text = kind.Ext.Length == 0 ? "请输入有效的文件夹名。" : "请输入有效的文件名（不用带扩展名）。";
            return;
        }
        var folder = folders.FirstOrDefault() ?? DesktopCatalog.Desktop;
        var fileName = name + kind.Ext;
        var path = Path.Combine(folder, fileName);
        for (int n = 2; File.Exists(path) || Directory.Exists(path); n++)
        {
            if (n > 999) { NewError.Text = "同名项目太多，换个名字试试。"; return; }
            fileName = $"{name} ({n}){kind.Ext}";
            path = Path.Combine(folder, fileName);
        }
        try
        {
            if (kind.Ext.Length == 0) Directory.CreateDirectory(path);
            else File.WriteAllBytes(path, NewFileBytes(kind, name));
        }
        catch (Exception)
        {
            NewError.Text = "无法新建，请检查该文件夹的权限或磁盘空间。";
            return;
        }
        pendingNewPath = path;
        if (Query.Text.Length > 0) Query.Clear();
        catalog.Refresh();
        CancelNew(this, e);
        Status.Text = $"已新建 {fileName}";
        RefreshList();
    }

    static byte[] NewFileBytes(NewKind kind, string baseName) => kind.Ext switch
    {
        ".docx" => ZipBytes(
            ("[Content_Types].xml", """
                <?xml version='1.0' encoding='UTF-8' standalone='yes'?>
                <Types xmlns='http://schemas.openxmlformats.org/package/2006/content-types'><Default Extension='rels' ContentType='application/vnd.openxmlformats-package.relationships+xml'/><Default Extension='xml' ContentType='application/xml'/><Override PartName='/word/document.xml' ContentType='application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml'/></Types>
                """),
            ("_rels/.rels", """
                <?xml version='1.0' encoding='UTF-8' standalone='yes'?>
                <Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'><Relationship Id='rId1' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument' Target='word/document.xml'/></Relationships>
                """),
            ("word/document.xml", """
                <?xml version='1.0' encoding='UTF-8' standalone='yes'?>
                <w:document xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'><w:body><w:p/></w:body></w:document>
                """)),
        ".xlsx" => ZipBytes(
            ("[Content_Types].xml", """
                <?xml version='1.0' encoding='UTF-8' standalone='yes'?>
                <Types xmlns='http://schemas.openxmlformats.org/package/2006/content-types'><Default Extension='rels' ContentType='application/vnd.openxmlformats-package.relationships+xml'/><Default Extension='xml' ContentType='application/xml'/><Override PartName='/xl/workbook.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml'/><Override PartName='/xl/worksheets/sheet1.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml'/></Types>
                """),
            ("_rels/.rels", """
                <?xml version='1.0' encoding='UTF-8' standalone='yes'?>
                <Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'><Relationship Id='rId1' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument' Target='xl/workbook.xml'/></Relationships>
                """),
            ("xl/workbook.xml", """
                <?xml version='1.0' encoding='UTF-8' standalone='yes'?>
                <workbook xmlns='http://schemas.openxmlformats.org/spreadsheetml/2006/main' xmlns:r='http://schemas.openxmlformats.org/officeDocument/2006/relationships'><sheets><sheet name='Sheet1' sheetId='1' r:id='rId1'/></sheets></workbook>
                """),
            ("xl/_rels/workbook.xml.rels", """
                <?xml version='1.0' encoding='UTF-8' standalone='yes'?>
                <Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'><Relationship Id='rId1' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument' Target='worksheets/sheet1.xml'/></Relationships>
                """),
            ("xl/worksheets/sheet1.xml", """
                <?xml version='1.0' encoding='UTF-8' standalone='yes'?>
                <worksheet xmlns='http://schemas.openxmlformats.org/spreadsheetml/2006/main'><sheetData/></worksheet>
                """)),
        ".pptx" => ZipBytes(
            ("[Content_Types].xml", """
                <?xml version='1.0' encoding='UTF-8' standalone='yes'?>
                <Types xmlns='http://schemas.openxmlformats.org/package/2006/content-types'><Default Extension='rels' ContentType='application/vnd.openxmlformats-package.relationships+xml'/><Default Extension='xml' ContentType='application/xml'/><Override PartName='/ppt/presentation.xml' ContentType='application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml'/><Override PartName='/ppt/slides/slide1.xml' ContentType='application/vnd.openxmlformats-officedocument.presentationml.slide+xml'/><Override PartName='/ppt/slideMasters/slideMaster1.xml' ContentType='application/vnd.openxmlformats-officedocument.presentationml.slideMaster+xml'/><Override PartName='/ppt/slideLayouts/slideLayout1.xml' ContentType='application/vnd.openxmlformats-officedocument.presentationml.slideLayout+xml'/><Override PartName='/ppt/theme/theme1.xml' ContentType='application/vnd.openxmlformats-officedocument.theme+xml'/></Types>
                """),
            ("_rels/.rels", """
                <?xml version='1.0' encoding='UTF-8' standalone='yes'?>
                <Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'><Relationship Id='rId1' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument' Target='ppt/presentation.xml'/></Relationships>
                """),
            ("ppt/presentation.xml", """
                <?xml version='1.0' encoding='UTF-8' standalone='yes'?>
                <p:presentation xmlns:a='http://schemas.openxmlformats.org/drawingml/2006/main' xmlns:r='http://schemas.openxmlformats.org/officeDocument/2006/relationships' xmlns:p='http://schemas.openxmlformats.org/presentationml/2006/main'><p:sldMasterIdLst><p:sldMasterId id='2147483648' r:id='rId1'/></p:sldMasterIdLst><p:notesMasterIdLst/><p:handoutMasterIdLst/><p:sldIdLst><p:sldId id='256' r:id='rId2'/></p:sldIdLst><p:sldSz cx='12192000' cy='6858000' type='screen16x9'/></p:presentation>
                """),
            ("ppt/_rels/presentation.xml.rels", """
                <?xml version='1.0' encoding='UTF-8' standalone='yes'?>
                <Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'><Relationship Id='rId1' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideMaster' Target='slideMasters/slideMaster1.xml'/><Relationship Id='rId2' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide' Target='slides/slide1.xml'/><Relationship Id='rId3' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/theme' Target='theme/theme1.xml'/></Relationships>
                """),
            ("ppt/slides/slide1.xml", """
                <?xml version='1.0' encoding='UTF-8' standalone='yes'?>
                <p:sld xmlns:a='http://schemas.openxmlformats.org/drawingml/2006/main' xmlns:r='http://schemas.openxmlformats.org/officeDocument/2006/relationships' xmlns:p='http://schemas.openxmlformats.org/presentationml/2006/main'><p:cSld><p:spTree/></p:cSld><p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sld>
                """),
            ("ppt/slides/_rels/slide1.xml.rels", """
                <?xml version='1.0' encoding='UTF-8' standalone='yes'?>
                <Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'><Relationship Id='rId1' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideLayout' Target='../slideLayouts/slideLayout1.xml'/></Relationships>
                """),
            ("ppt/slideLayouts/slideLayout1.xml", """
                <?xml version='1.0' encoding='UTF-8' standalone='yes'?>
                <p:sldLayout xmlns:a='http://schemas.openxmlformats.org/drawingml/2006/main' xmlns:r='http://schemas.openxmlformats.org/officeDocument/2006/relationships' xmlns:p='http://schemas.openxmlformats.org/presentationml/2006/main' type='blank' preserve='1'><p:cSld name='Blank'><p:spTree/></p:cSld><p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sldLayout>
                """),
            ("ppt/slideLayouts/_rels/slideLayout1.xml.rels", """
                <?xml version='1.0' encoding='UTF-8' standalone='yes'?>
                <Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'><Relationship Id='rId1' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideMaster' Target='../slideMasters/slideMaster1.xml'/></Relationships>
                """),
            ("ppt/slideMasters/slideMaster1.xml", """
                <?xml version='1.0' encoding='UTF-8' standalone='yes'?>
                <p:sldMaster xmlns:a='http://schemas.openxmlformats.org/drawingml/2006/main' xmlns:r='http://schemas.openxmlformats.org/officeDocument/2006/relationships' xmlns:p='http://schemas.openxmlformats.org/presentationml/2006/main'><p:cSld><p:spTree/></p:cSld><p:clrMap bg1='lt1' tx1='dk1' bg2='lt2' tx2='dk2' accent1='accent1' accent2='accent2' accent3='accent3' accent4='accent4' accent5='accent5' accent6='accent6' hlink='hlink' folHlink='folHlink'/><p:sldLayoutIdLst><p:sldLayoutId id='2147483649' r:id='rId1'/></p:sldLayoutIdLst></p:sldMaster>
                """),
            ("ppt/slideMasters/_rels/slideMaster1.xml.rels", """
                <?xml version='1.0' encoding='UTF-8' standalone='yes'?>
                <Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'><Relationship Id='rId1' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideLayout' Target='../slideLayouts/slideLayout1.xml'/><Relationship Id='rId2' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/theme' Target='../theme/theme1.xml'/></Relationships>
                """),
            ("ppt/theme/theme1.xml", """
                <?xml version='1.0' encoding='UTF-8' standalone='yes'?>
                <a:theme xmlns:a='http://schemas.openxmlformats.org/drawingml/2006/main' name='Office Theme'><a:themeElements><a:clrScheme name='Office'><a:dk1><a:srgbClr val='000000'/></a:dk1><a:lt1><a:srgbClr val='FFFFFF'/></a:lt1><a:dk2><a:srgbClr val='44546A'/></a:dk2><a:lt2><a:srgbClr val='E7E6E6'/></a:lt2><a:accent1><a:srgbClr val='4472C4'/></a:accent1><a:accent2><a:srgbClr val='ED7D31'/></a:accent2><a:accent3><a:srgbClr val='A5A5A5'/></a:accent3><a:accent4><a:srgbClr val='FFC000'/></a:accent4><a:accent5><a:srgbClr val='5B9BD5'/></a:accent5><a:accent6><a:srgbClr val='70AD47'/></a:accent6><a:hlink><a:srgbClr val='0563C1'/></a:hlink><a:folHlink><a:srgbClr val='954F72'/></a:folHlink></a:clrScheme><a:fontScheme name='Office'><a:majorFont><a:latin typeface='Calibri Light'/></a:majorFont><a:minorFont><a:latin typeface='Calibri'/></a:minorFont></a:fontScheme><a:fmtScheme name='Office'><a:fillStyleLst><a:solidFill><a:schemeClr val='phClr'/></a:solidFill><a:solidFill><a:schemeClr val='phClr'/></a:solidFill><a:solidFill><a:schemeClr val='phClr'/></a:solidFill></a:fillStyleLst><a:lnStyleLst><a:ln><a:fill><a:schemeClr val='phClr'/></a:fill></a:ln><a:ln><a:fill><a:schemeClr val='phClr'/></a:fill></a:ln><a:ln><a:fill><a:schemeClr val='phClr'/></a:fill></a:ln></a:lnStyleLst><a:effectStyleLst><a:effectStyle><a:effectLst/></a:effectStyle><a:effectStyle><a:effectLst/></a:effectStyle><a:effectStyle><a:effectLst/></a:effectStyle></a:effectStyleLst><a:bgFillStyleLst><a:solidFill><a:schemeClr val='phClr'/></a:solidFill><a:solidFill><a:schemeClr val='phClr'/></a:solidFill><a:solidFill><a:schemeClr val='phClr'/></a:solidFill></a:bgFillStyleLst></a:fmtScheme></a:themeElements></a:theme>
                """)),
        ".pdf" => BuildPdf(),
        ".png" => Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8Xw8AAwMCAO+ip1sAAAAASUVORK5CYII="),
        ".zip" => ZipBytes(),
        ".md" => Encoding.UTF8.GetBytes($"# {baseName}\n\n"),
        ".html" => Encoding.UTF8.GetBytes(
            "<!DOCTYPE html>\n<html lang=\"zh-CN\">\n<head>\n<meta charset=\"utf-8\">\n" +
            $"<title>{baseName}</title>\n</head>\n<body>\n<h1>{baseName}</h1>\n</body>\n</html>\n"),
        ".json" => Encoding.UTF8.GetBytes("{\n    \"\": \"\"\n}\n"),
        ".xml" => Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<root>\n</root>\n"),
        ".rtf" => Encoding.UTF8.GetBytes("{\\rtf1\\ansi\\deff0 {\\fonttbl {\\f0\\fswiss Arial;}}\\f0\\fs24 \\par\n}"),
        ".csv" => Array.Empty<byte>(),
        _ => Array.Empty<byte>(),
    };

    static byte[] ZipBytes(params (string Name, string Content)[] parts)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in parts)
            {
                var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write(content);
            }
        }
        return ms.ToArray();
    }

    // 一页空白 A4 PDF：手动算 xref 偏移，保证任何阅读器都认。
    static byte[] BuildPdf()
    {
        string[] objects =
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Contents 4 0 R /Resources << >> >>",
            "<< /Length 0 >>\nstream\n\nendstream",
        };
        using var ms = new MemoryStream();
        void Write(string s)
        {
            var b = Encoding.ASCII.GetBytes(s);
            ms.Write(b, 0, b.Length);
        }
        Write("%PDF-1.4\n");
        var offsets = new long[objects.Length];
        for (int i = 0; i < objects.Length; i++)
        {
            offsets[i] = ms.Position;
            Write($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        long xref = ms.Position;
        Write($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) Write($"{offset:0000000000} 00000 n \n");
        Write($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return ms.ToArray();
    }
}
