using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows.Media.Imaging;
using System.Xml;
using System.Xml.Linq;
using Windows.Data.Pdf;
using Windows.Storage.Streams;

namespace MacDockPrototype;

internal sealed record QuickLookContent(string Kind, string Summary, string? Text = null,
    BitmapSource? Picture = null, int Pages = 1, bool Media = false)
{
    const int MaxText = 60000;
    static readonly HashSet<string> TextTypes = new(
        ".txt .md .log .csv .tsv .json .yaml .yml .xml .ini .config .cs .cpp .c .h .py .rs .js .ts .jsx .tsx .html .css .java .ps1 .sql .srt .bat .toml".Split(' '));

    internal static async Task<QuickLookContent> Load(string path, int index, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.AsSpan(2).Contains(':'))
            return new("快速预览", "仅支持本地路径", "请选择本地文件或文件夹。");
        var attr = File.GetAttributes(path);
        if ((attr & FileAttributes.Offline) != 0)
            return new("快速预览", "文件尚未下载", "请先将文件保存到本机。");
        if ((attr & FileAttributes.Directory) != 0)
        {
            var files = new DirectoryInfo(path).EnumerateFileSystemInfos().Take(201).ToArray();
            var rows = files.Take(200).OrderByDescending(f => f is DirectoryInfo).ThenBy(f => f.Name)
                .Select(f => f is FileInfo file ? $"文件　{file.Name}　·　{Size(file.Length)}" : $"目录　{f.Name}");
            return new("文件夹", files.Length > 200 ? "前 200 项" : $"{files.Length} 项",
                files.Length == 0 ? "此文件夹为空。" : string.Join("\n", rows));
        }
        var info = new FileInfo(path);
        var ext = info.Extension.ToLowerInvariant();
        var summary = $"{Size(info.Length)}   ·   {info.LastWriteTime:yyyy-MM-dd HH:mm}";
        if (ext is ".mp3" or ".wav" or ".mp4" or ".m4a" or ".wma" or ".wmv" or ".mov")
            return new(ext.TrimStart('.').ToUpperInvariant(), summary, Media:true);
        if (info.Length > 100L * 1024 * 1024 && !TextTypes.Contains(ext))
            return new("文件信息", summary, "文件超过 100 MB，已跳过内容预览。");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        if (TextTypes.Contains(ext))
        {
            using var reader = new StreamReader(stream, new UTF8Encoding(false, true), true);
            var data = new char[MaxText + 1];
            int read = reader.ReadBlock(data, 0, data.Length);
            return new("文本", read > MaxText ? "前 60,000 字符" : summary,
                read == 0 ? "空文件" : new string(data, 0, Math.Min(read, MaxText)).Replace('\0',' '));
        }
        if (ext == ".pdf")
        {
            using var source = stream.AsRandomAccessStream();
            var pdf = await PdfDocument.LoadFromStreamAsync(source).AsTask(token);
            using var page = pdf.GetPage((uint)index);
            using var output = new InMemoryRandomAccessStream();
            double scale = 1700 / Math.Max(page.Size.Height, page.Size.Width);
            var opts = new PdfPageRenderOptions {
                DestinationWidth = (uint)Math.Clamp(page.Size.Width * scale, 1, 1700),
                DestinationHeight = (uint)Math.Clamp(page.Size.Height * scale, 1, 1700) };
            await page.RenderToStreamAsync(output, opts).AsTask(token);
            output.Seek(0);
            using var data = output.AsStreamForRead();
            return new("PDF", summary, Picture: Decode(data), Pages:(int)pdf.PageCount);
        }
        if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".tif" or ".tiff" or ".webp" or ".ico")
        {
            var img = Decode(stream);
            return new("图片", summary, Picture: img);
        }
        if (ext is ".docx" or ".pptx" or ".xlsx")
            return Office(stream, ext, index, token);
        return new("文件信息", summary, "此格式暂不支持内容预览。");
    }

    static string Size(long length) => length < 1024 ? $"{length} B" :
        length < 1048576 ? $"{length / 1024d:0.#} KB" : $"{length / 1048576d:0.#} MB";

    static BitmapSource Decode(Stream s)
    {
        var frame = BitmapFrame.Create(s, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
        if ((long)frame.PixelWidth * frame.PixelHeight > 64000000 || frame.PixelHeight > 32768 || frame.PixelWidth > 32768)
            throw new InvalidDataException();
        s.Position = 0;
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        if (frame.PixelWidth >= frame.PixelHeight) image.DecodePixelWidth = Math.Min(2100, frame.PixelWidth);
        else image.DecodePixelHeight = Math.Min(2100, frame.PixelHeight);
        image.StreamSource = s;
        image.EndInit();
        image.Freeze();
        return image;
    }

    // 仅读取文档内的文本节点，不调用 Office、不运行宏或解析外部资源。
    static QuickLookContent Office(Stream stream, string ext, int page, CancellationToken token)
    {
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        XElement Read(string part)
        {
            token.ThrowIfCancellationRequested();
            var e = zip.GetEntry(part) ?? throw new InvalidDataException();
            if (e.Length > 8 * 1024 * 1024) throw new InvalidDataException();
            using var s = e.Open();
            using var reader = XmlReader.Create(s, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null, MaxCharactersInDocument = 8 * 1024 * 1024 });
            return XElement.Load(reader);
        }
        static IEnumerable<XElement> Nodes(XElement e, string local) => e.Descendants().Where(n => n.Name.LocalName == local);
        static string TextOf(XElement e) => string.Concat(Nodes(e,"t").Select(n => n.Value));
        string Clip(IEnumerable<string> rows)
        {
            var result = new StringBuilder();
            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                if (result.Length + row.Length > MaxText)
                {
                    result.Append(row.AsSpan(0, Math.Max(0, MaxText - result.Length)));
                    result.Append("\n… 仅显示部分文字");
                    break;
                }
                if (!string.IsNullOrWhiteSpace(row)) result.AppendLine(row);
            }
            return result.Length == 0 ? "未找到可预览的文字。" : result.ToString();
        }
        if (ext == ".docx")
            return new("Word", "正文摘录", Clip(Nodes(Read("word/document.xml"), "p").Select(TextOf)));
        bool slides = ext == ".pptx";
        string main = slides ? "ppt/presentation.xml" : "xl/workbook.xml";
        var items = Nodes(Read(main), slides ? "sldId" : "sheet").ToArray();
        var item = items[page];
        string? rel = item.Attributes().First(a => a.Name.LocalName == "id" && a.Name.Namespace != XNamespace.None).Value;
        var relationships = Read($"{Path.GetDirectoryName(main)}/_rels/{Path.GetFileName(main)}.rels");
        var target = Nodes(relationships, "Relationship").First(n => (string?)n.Attribute("Id") == rel
            && (string?)n.Attribute("TargetMode") != "External").Attribute("Target")!.Value;
        var part = new Uri(new Uri("https://local.invalid/" + main), target).AbsolutePath.TrimStart('/');
        var xml = Read(part);
        if (slides)
            return new("PowerPoint", "幻灯片文字", Clip(Nodes(xml, "p").Select(TextOf)), Pages:items.Length);
        var shared = zip.GetEntry("xl/sharedStrings.xml") == null ? Array.Empty<string>() :
            Nodes(Read("xl/sharedStrings.xml"), "si").Select(TextOf).ToArray();
        string Cell(XElement cell)
        {
            var type = (string?)cell.Attribute("t");
            var value = type == "inlineStr" ? TextOf(cell) : Nodes(cell, "v").FirstOrDefault()?.Value ?? "";
            if (type == "s" && int.TryParse(value, out int i) && i >= 0 && i < shared.Length) value = shared[i];
            return $"{cell.Attribute("r")?.Value}  {value}";
        }
        return new("Excel", $"{item.Attribute("name")?.Value}   ·   单元格原值", Clip(Nodes(xml,"row")
            .Select(row => string.Join("　　 ",Nodes(row,"c").Select(Cell)))), Pages: items.Length);
    }
}
