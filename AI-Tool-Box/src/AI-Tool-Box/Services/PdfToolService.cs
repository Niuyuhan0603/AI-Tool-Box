using System.IO;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Serilog;

namespace AI_Tool_Box.Services;

/// <summary>PDF 坐标点（点，左下原点）。</summary>
public readonly record struct PdfPoint(double X, double Y);

/// <summary>PDF 批注（PDF 点坐标，左下原点）：kind = text | pen。</summary>
public sealed record PdfAnnotation(int Page, string Kind, double X, double Y, string? Text, IReadOnlyList<PdfPoint>? Points);

/// <summary>裁剪框（PDF 点坐标，左下原点）：[X1,Y1] 左下、[X2,Y2] 右上。</summary>
public sealed record PdfCropRect(int Page, double X1, double Y1, double X2, double Y2);

/// <summary>纯 C# PDF 编辑服务（PDFsharp）：合并 / 裁剪 / 图片→PDF / 批注+裁剪导出。</summary>
public interface IPdfToolService
{
    /// <summary>多张图片按数组顺序合成一个 PDF（每页尺寸 = 图片像素尺寸）。</summary>
    void ImagesToPdf(IReadOnlyList<string> imagePaths, string outputPath);

    /// <summary>多个 PDF 按数组顺序合并为一个。</summary>
    void Merge(IReadOnlyList<string> pdfPaths, string outputPath);

    /// <summary>抽取指定页（可选设置 CropBox）输出为新 PDF。</summary>
    void CropPage(string pdfPath, int pageNumber, PdfCropRect? box, string outputPath);

    /// <summary>把批注（文字/画笔）烘焙进 PDF，并可选设置某页的 CropBox。</summary>
    void ExportAnnotated(string pdfPath, IReadOnlyList<PdfAnnotation> annots, PdfCropRect? crop, string outputPath);

    /// <summary>返回 PDF 页数（无法读取时返回 0）。</summary>
    int GetPageCount(string pdfPath);
}

/// <summary>PDF 编辑服务实现（PDFsharp 6，GDI 构建）。批注统一使用红色，文字使用系统中文字体。</summary>
public sealed class PdfToolService : IPdfToolService
{
    static PdfToolService()
    {
        // PDFsharp 6.x 默认未声明许可，构造 PdfDocument 时会抛 PdfSharpLicenseException("The loaded license is not valid.")。
        // 本项目为开源/个人用途，显式声明使用 AGPL-3.0 许可。
        PdfSharp.PdfSharpLicense.SetAgplLicense();
        // 允许使用系统已安装字体（含中文字体），否则 PDFsharp 默认解析器找不到字体族。
        GlobalFontSettings.UseWindowsFontsUnderWindows = true;
    }

    private const string CjkFontFamily = "Microsoft YaHei";
    private const double FontSize = 12;

    private readonly ILogger _logger;

    public PdfToolService(ILogger logger) => _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <inheritdoc/>
    public void ImagesToPdf(IReadOnlyList<string> imagePaths, string outputPath)
    {
        if (imagePaths.Count == 0) throw new ArgumentException("未提供图片文件。", nameof(imagePaths));
        var doc = new PdfDocument();
        foreach (var img in imagePaths)
        {
            using var ximg = XImage.FromFile(img);
            var page = doc.AddPage();
            // 页面尺寸 = 图片像素尺寸（1px = 1pt），保持与常见图片转 PDF 工具一致
            page.Width = XUnit.FromPoint(ximg.PixelWidth);
            page.Height = XUnit.FromPoint(ximg.PixelHeight);
            using var gfx = XGraphics.FromPdfPage(page);
            gfx.DrawImage(ximg, 0, 0, page.Width.Point, page.Height.Point);
        }
        EnsureDir(outputPath);
        doc.Save(outputPath);
        _logger.Information("图片合成 PDF：{Count} 张 → {Path}", imagePaths.Count, outputPath);
    }

    /// <inheritdoc/>
    public void Merge(IReadOnlyList<string> pdfPaths, string outputPath)
    {
        if (pdfPaths.Count == 0) throw new ArgumentException("未提供 PDF 文件。", nameof(pdfPaths));
        var outDoc = new PdfDocument();
        foreach (var path in pdfPaths)
        {
            using var src = PdfReader.Open(path, PdfDocumentOpenMode.Import);
            for (int i = 0; i < src.PageCount; i++)
            {
                outDoc.AddPage(src.Pages[i]);
            }
        }
        EnsureDir(outputPath);
        outDoc.Save(outputPath);
        _logger.Information("合并 PDF：{Count} 个 → {Path}", pdfPaths.Count, outputPath);
    }

    /// <inheritdoc/>
    public void CropPage(string pdfPath, int pageNumber, PdfCropRect? box, string outputPath)
    {
        using var src = PdfReader.Open(pdfPath, PdfDocumentOpenMode.Import);
        var idx = Math.Clamp(pageNumber - 1, 0, src.PageCount - 1);
        var outDoc = new PdfDocument();
        var page = outDoc.AddPage(src.Pages[idx]);
        if (box is not null)
        {
            page.CropBox = new PdfRectangle(new XRect(box.X1, box.Y1, box.X2 - box.X1, box.Y2 - box.Y1));
        }
        EnsureDir(outputPath);
        outDoc.Save(outputPath);
        _logger.Information("抽取单页（第 {Page} 页）→ {Path}", idx + 1, outputPath);
    }

    /// <inheritdoc/>
    public void ExportAnnotated(string pdfPath, IReadOnlyList<PdfAnnotation> annots, PdfCropRect? crop, string outputPath)
    {
        using var doc = PdfReader.Open(pdfPath, PdfDocumentOpenMode.Modify);
        var color = XColor.FromArgb(230, 230, 30, 30);
        var brush = new XSolidBrush(color);
        var pen = new XPen(color, 1.4);
        var font = new XFont(CjkFontFamily, FontSize, XFontStyleEx.Regular);

        // 按页分组后一次性开启 XGraphics（避免同页多个内容流）
        foreach (var group in annots.Where(a => a.Page >= 1 && a.Page <= doc.PageCount).GroupBy(a => a.Page))
        {
            var page = doc.Pages[group.Key - 1];
            var h = page.Height.Point;
            using var gfx = XGraphics.FromPdfPage(page);
            foreach (var a in group)
            {
                if (a.Kind == "text")
                {
                    // 预览把点击点作为文字左上角；PDF 坐标左下原点 → XGraphics 左上原点换算
                    gfx.DrawString(a.Text ?? string.Empty, font, brush, new XPoint(a.X, h - a.Y));
                }
                else if (a.Kind == "pen" && a.Points is { Count: > 1 })
                {
                    for (int k = 0; k < a.Points.Count - 1; k++)
                    {
                        var p1 = a.Points[k];
                        var p2 = a.Points[k + 1];
                        gfx.DrawLine(pen, new XPoint(p1.X, h - p1.Y), new XPoint(p2.X, h - p2.Y));
                    }
                }
            }
        }

        if (crop is not null && crop.Page >= 1 && crop.Page <= doc.PageCount)
        {
            var cp = doc.Pages[crop.Page - 1];
            cp.CropBox = new PdfRectangle(new XRect(crop.X1, crop.Y1, crop.X2 - crop.X1, crop.Y2 - crop.Y1));
        }

        EnsureDir(outputPath);
        doc.Save(outputPath);
        _logger.Information("导出批注 PDF：{Annots} 条{baked} → {Path}",
            annots.Count, crop is null ? string.Empty : "（含裁剪）", outputPath);
    }

    /// <inheritdoc/>
    public int GetPageCount(string pdfPath)
    {
        try
        {
            using var doc = PdfReader.Open(pdfPath, PdfDocumentOpenMode.Import);
            return doc.PageCount;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "读取 PDF 页数失败：{Path}", pdfPath);
            return 0;
        }
    }

    private static void EnsureDir(string outputPath)
    {
        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
    }
}
