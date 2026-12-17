using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MacDockPrototype;

internal static class DesktopStackArt
{
    const int Density = 2;
    public const int MaxCards = 3;
    public const double CardWidth = 72, CardHeight = 53;
    // 给旋转四边形留出透明区。直接贴着白纸裁切会在斜边处截断像素覆盖率。
    public const double Padding = 4;
    public const double TextureWidth = CardWidth + 2*Padding, TextureHeight = CardHeight + 2*Padding;
    static Color C(string value) => (Color)ColorConverter.ConvertFromString(value);
    static Brush B(string value) => new SolidColorBrush(C(value));
    static Brush Fade(string from, string to) => new LinearGradientBrush(C(from), C(to), 90);

    static BitmapSource Render(Action<DrawingContext> draw, double width = 100, double height = 100)
    {
        var visual = new DrawingVisual();
        using (var d = visual.RenderOpen())
        {
            d.PushTransform(new ScaleTransform(Density, Density));
            draw(d);
            d.Pop();
        }
        var bmp = new RenderTargetBitmap((int)width*Density,(int)height*Density,96,96,PixelFormats.Pbgra32);
        bmp.Render(visual);
        bmp.Freeze();
        return bmp;
    }

    static void Back(DrawingContext d)
    {
        d.DrawRoundedRectangle(B("#3004377F"), null, new Rect(9,36,82,54),10,10);
        d.DrawGeometry(Fade("#60D6FF","#1266E2"), new Pen(B("#2692DF"), 1),
            Geometry.Parse("M7 77V23Q7 13 17 13H37C44 13 45 22 53 22H83Q93 22 93 32V77Q93 87 83 87H17Q7 87 7 77Z"));
    }
    static void Front(DrawingContext d, bool stack)
    {
        d.DrawGeometry(Fade("#9BEAFF","#2085F5"), new Pen(B("#B8EEFFFF"), 1.2),
            Geometry.Parse(stack ? "M7 80L4 57Q3 49 12 49H88Q97 49 96 57L93 80Q92 88 82 88H18Q8 88 7 80Z"
                : "M7 80L4 45Q3 37 12 37H88Q97 37 96 45L93 80Q92 88 82 88H18Q8 88 7 80Z"));
        if (stack) d.PushTransform(new MatrixTransform(.8,0,0,.8,10,18));
        var white = new Pen(B("#F0FFFFFF"), 3.2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        d.DrawRoundedRectangle(null, white, new Rect(35,51,30,19), 3, 3);
        d.DrawLine(white, new Point(50,70), new Point(50,75));
        d.DrawLine(white, new Point(43,75), new Point(57,75));
        if (stack) d.Pop();
    }

    static BitmapSource? folder, back, front, dot;
    public static BitmapSource Folder() => folder ??= Render(d =>
    {
        Back(d);
        d.PushTransform(new RotateTransform(-5,50,56));
        d.DrawRoundedRectangle(Fade("#C1E6FF","#7DB9FA"), null, new Rect(16,25,67,46),5,5);
        d.Pop();
        d.PushTransform(new RotateTransform(3,50,56));
        d.DrawRoundedRectangle(Fade("#FFFFFF","#CAE7FF"), null, new Rect(14,30,72,48),5,5);
        d.Pop();
        Front(d,false);
    });
    public static BitmapSource Rear => back ??= Render(Back);
    public static BitmapSource Cover => front ??= Render(d => Front(d,true));
    public static BitmapSource Dot => dot ??= Render(d =>
        d.DrawEllipse(Fade("#44BDFF","#0058FF"),new Pen(Brushes.White,3.6),new Point(85,21),11,11));

    // 索引 0 是最前面的新文件。绕底边中心扇形展开，露出更多内容但不挡住相邻图标。
    public static Matrix Pose(int index, double spread)
    {
        var (x,y,angle) = index switch
        {
            0 => (50d,70 - 3*spread,-3 + 3*spread),
            1 => (53 + 4*spread,65 - 3*spread,10 + 6*spread),
            _ => (46 - 4*spread,63 - 3*spread,-11 - 6*spread)
        };
        var m = Matrix.Identity;
        m.Translate(-CardWidth/2-Padding,-CardHeight-Padding);
        m.Rotate(angle);
        m.Translate(x,y);
        return m;
    }

    public static BitmapSource Card(DesktopFile file, ImageSource? image) => Render(d =>
    {
        d.PushTransform(new TranslateTransform(Padding,Padding));
        d.DrawRoundedRectangle(Brushes.White, new Pen(B("#60233966"),1),new Rect(.5,.5,71,52),4,4);
        if (image != null && Picture(file))
        {
            // 下半张会被袋口盖住，让可见部分对准图片中心。
            var frame = new Rect(2,2,68,36);
            d.DrawRoundedRectangle(new ImageBrush(image) { Stretch=Stretch.UniformToFill },null,frame,2,2);
        }
        else
        {
            d.DrawRoundedRectangle(Fade("#F7FBFF","#C7DEFA"),null,new Rect(2,2,68,48),2,2);
            if (image != null) d.DrawImage(image,new Rect(6,4,26,26));
            else d.DrawRoundedRectangle(Fade("#FFE585","#FFB634"),null,new Rect(6,9,26,18),3,3);
            for (int i=0;i<3;i++)
                d.DrawRoundedRectangle(B("#93ABD0"),null,new Rect(36,9+7*i,i==2 ? 18 : 27,3),1.5,1.5);
        }
        d.Pop();
    },TextureWidth,TextureHeight);

    static bool Picture(DesktopFile file) => !file.Folder && !file.Cloud &&
        Path.GetExtension(file.Path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp" or ".heic" or ".avif" or ".tif" or ".tiff";

    // 由后台任务调用。云占位文件不取缩略图，避免仅展开面板就触发下载。
    public static ImageSource? Load(DesktopFile file)
    {
        if (file.Cloud) return file.Folder ? null : Shortcuts.TypeIcon(file.Path);
        return AppsFolder.ShellImage(file.Path, 96, Picture(file)) ?? Shortcuts.IconForPath(file.Path);
    }
}
