using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WeCapture.Annotations;
using WeCapture.Core;
using WeCapture.Ocr;

namespace WeCapture.Translation;

/// <summary>局部边界插值修复背景，保持区域外像素；译文换行并缩小至原文字区域内。</summary>
public static class TranslationRenderer
{
    public static TranslationAnnotation Create(OcrImage source, IReadOnlyList<OcrLine> lines,
        IReadOnlyList<string> translations, CancellationToken token = default)
    {
        if (lines.Count != translations.Count) throw new ArgumentException("译文数量与原文不一致。");
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            for (int i = 0; i < lines.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                if (lines[i].Text.Trim() == translations[i].Trim()) continue;
                Rect box = lines[i].Bounds;
                box.Inflate(1, 1);
                box.Intersect(new Rect(0, 0, source.Width, source.Height));
                if (box.IsEmpty || box.Width < 2 || box.Height < 2) continue;
                int left = (int)Math.Floor(box.Left), top = (int)Math.Floor(box.Top);
                int width = Math.Min(source.Width - left, (int)Math.Ceiling(box.Right) - left);
                int height = Math.Min(source.Height - top, (int)Math.Ceiling(box.Bottom) - top);
                box = new Rect(left, top, width, height);
                var (patch, ink) = RestoreBackground(source, left, top, width, height, token);
                dc.DrawImage(patch, box);
                var brush = new SolidColorBrush(ink);
                brush.Freeze();
                FormattedText MakeText(double size) => new(translations[i], CultureInfo.CurrentCulture,
                    IsRightToLeft(translations[i]) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
                    new Typeface("Microsoft YaHei UI"), size, brush, 1)
                    { MaxTextWidth = Math.Max(1, width - 2), Trimming = TextTrimming.None };
                // 二分查找完整容纳译文的字号，不省略字符、不越过相邻区域。
                double low = 0.1, high = Math.Max(1, lines[i].Bounds.Height * 0.85);
                for (int n = 0; n < 18; n++)
                {
                    double mid = (low + high) / 2;
                    var candidate = MakeText(mid);
                    if (candidate.Height <= height - 1 && candidate.WidthIncludingTrailingWhitespace <= width - 1)
                        low = mid;
                    else high = mid;
                }
                var text = MakeText(low);
                dc.PushClip(new RectangleGeometry(box));
                dc.DrawText(text, new Point(left + 1, top + Math.Max(0, (height - text.Height) / 2)));
                dc.Pop();
            }
        }
        drawing.Freeze();
        return new TranslationAnnotation(drawing, new RectI(0, 0, source.Width, source.Height));
    }

    private static bool IsRightToLeft(string text) => text.Any(c => c is >= '\u0590' and <= '\u08FF');

    private static (BitmapSource Patch, Color Ink) RestoreBackground(OcrImage src,
        int left, int top, int width, int height, CancellationToken token)
    {
        var pixels = new byte[checked(width * height * 4)];
        // 每条边取中值，降低临近字形/抗锯齿孤立像素污染；短轴的边界权重更高。
        double verticalWeight = (double)width * width / ((double)width * width + (double)height * height);
        byte Sample(int x, int y, int c) => src.Bgra[(Math.Clamp(y, 0, src.Height - 1) * src.Width + Math.Clamp(x, 0, src.Width - 1)) * 4 + c];
        byte Border(int x, int y, int c, bool horizontal)
        {
            Span<byte> values = stackalloc byte[5];
            for (int j = -2; j <= 2; j++) values[j + 2] = Sample(x + (horizontal ? j : 0), y + (horizontal ? 0 : j), c);
            values.Sort();
            return values[2];
        }
        var edgesTop = new byte[width * 4];
        var edgesBottom = new byte[width * 4];
        var edgesLeft = new byte[height * 4];
        var edgesRight = new byte[height * 4];
        for (int x = 0; x < width; x++)
            for (int c = 0; c < 4; c++)
            {
                edgesTop[x * 4 + c] = Border(left + x, top - 1, c, true);
                edgesBottom[x * 4 + c] = Border(left + x, top + height, c, true);
            }
        for (int y = 0; y < height; y++)
            for (int c = 0; c < 4; c++)
            {
                edgesLeft[y * 4 + c] = Border(left - 1, top + y, c, false);
                edgesRight[y * 4 + c] = Border(left + width, top + y, c, false);
            }
        int maxContrast = -1;
        Color ink = Colors.Black;
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            double fy = (y + 1.0) / (height + 1.0);
            for (int x = 0; x < width; x++)
            {
                double fx = (x + 1.0) / (width + 1.0);
                int p = (y * width + x) * 4, contrast = 0;
                for (int c = 0; c < 4; c++)
                {
                    double v = edgesTop[x * 4 + c] * (1 - fy) + edgesBottom[x * 4 + c] * fy;
                    double h = edgesLeft[y * 4 + c] * (1 - fx) + edgesRight[y * 4 + c] * fx;
                    // 图像边缘没有外侧样本时仅采用可用的另一侧，避免复制原字残影。
                    if (top == 0) v = edgesBottom[x * 4 + c];
                    if (top + height >= src.Height) v = edgesTop[x * 4 + c];
                    if (left == 0) h = edgesRight[y * 4 + c];
                    if (left + width >= src.Width) h = edgesLeft[y * 4 + c];
                    double weight = top == 0 && top + height >= src.Height ? 0 :
                        left == 0 && left + width >= src.Width ? 1 : verticalWeight;
                    pixels[p + c] = (byte)Math.Clamp(Math.Round(v * weight + h * (1 - weight)), 0, 255);
                    if (c < 3) contrast += Math.Abs(Sample(left + x, top + y, c) - pixels[p + c]);
                }
                if (contrast > maxContrast)
                {
                    maxContrast = contrast;
                    ink = Color.FromRgb(Sample(left + x, top + y, 2), Sample(left + x, top + y, 1), Sample(left + x, top + y, 0));
                }
            }
        }
        var patch = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        patch.Freeze();
        return (patch, ink);
    }
}

/// <summary>一次翻译是一条可撤销标注，预览和导出共用同一份绘图。</summary>
public sealed class TranslationAnnotation(DrawingGroup drawing, RectI bounds) : Annotation
{
    public PointI Origin { get; init; }
    public override RectI BoundsPx => bounds.Offset(Origin.X, Origin.Y);
    public TranslationAnnotation At(PointI origin) => new(drawing, bounds) { Origin = origin };
    public override void Render(DrawingContext dc, in RenderEnv env)
    {
        dc.PushTransform(new TranslateTransform(Origin.X, Origin.Y));
        dc.DrawDrawing(drawing);
        dc.Pop();
    }
}
