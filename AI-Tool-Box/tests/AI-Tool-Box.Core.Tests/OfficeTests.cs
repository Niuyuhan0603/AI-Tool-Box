using AI_Tool_Box.Services;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Serilog;
using Xunit;
using A = DocumentFormat.OpenXml.Drawing;
using W = DocumentFormat.OpenXml.Wordprocessing;

[assembly: CollectionBehavior(DisableTestParallelization = true)]
namespace AI_Tool_Box.Core.Tests;

public sealed class OfficeTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "aitb-office-test-" + Guid.NewGuid().ToString("N"));
    private readonly ILogger _logger = new LoggerConfiguration().CreateLogger();
    public OfficeTests() => Directory.CreateDirectory(_directory);

    [Fact]
    public async Task DocxPreservesSemanticContentAndValidates()
    {
        var path = Path.Combine(_directory, "中文.docx");
        var image = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a3XcAAAAASUVORK5CYII=";
        var html = "<h1>中文标题</h1><p style='text-align:center;font-size:20px;color:#123456'>正文<strong>粗体</strong><em>斜体</em><u>下划线</u>" +
            "<a href='https://example.com/'>链接</a></p><ol><li>第一项<ul><li>嵌套</li></ul></li><li>第二项</li></ol>" +
            "<table><tr><td rowspan='2'>合并</td><td>右一</td></tr><tr><td>右二</td></tr><tr><td colspan='2'>跨列</td></tr></table>" +
            "<hr class='page-break'><p><img src='" + image + "' style='width:40px;height:20px'></p>";
        var result = await new DocxExportService(_logger).ExportAsync(html, _directory, path);
        Assert.Empty(result.Warnings);
        using (var doc = WordprocessingDocument.Open(path, false))
        {
            Assert.Empty(new OpenXmlValidator().Validate(doc));
            var main = doc.MainDocumentPart!;
            Assert.Contains("中文标题", main.Document.InnerText);
            Assert.Single(main.ImageParts);
            Assert.Single(main.HyperlinkRelationships);
            Assert.NotEmpty(main.Document.Descendants<W.Bold>());
            Assert.NotEmpty(main.Document.Descendants<W.VerticalMerge>());
            Assert.NotEmpty(main.Document.Descendants<W.GridSpan>());
            Assert.NotEmpty(main.Document.Descendants<W.NumberingProperties>());
            Assert.Contains(main.Document.Descendants<W.Break>(), b => b.Type?.Value == W.BreakValues.Page);
        }
        var imported = await new OfficeImportService(_logger).ImportAsync(path);
        Assert.Contains("中文标题", imported.Html);
        Assert.Contains("rowspan=\"2\"", imported.Html);
        Assert.Contains("data:image/png", imported.Html);
        await new DocxExportService(_logger).ExportAsync(imported.Html, _directory, Path.Combine(_directory, "roundtrip.docx"));
    }

    [Fact]
    public async Task PptxUsesMeasuredCoordinatesBackgroundAndMatchingFontScale()
    {
        var path = Path.Combine(_directory, "layout.pptx");
        var html = "<section class='slide' data-hv-width='960' data-hv-height='540' style='background-color:#123456'>" +
            "<div style='position:absolute;left:60px;top:80px'><p data-office-x='75' data-office-y='90' data-office-width='400' data-office-height='60' " +
            "style='font-size:32px;font-family:Arial;color:#abcdef'>中文<strong>粗体</strong></p></div></section>";
        var result = await new PptxExportService(_logger).ExportAsync(html, _directory, path);
        Assert.Equal(1, result.Slides);
        using (var doc = PresentationDocument.Open(path, false))
        {
            Assert.Empty(new OpenXmlValidator().Validate(doc));
            Assert.Equal(9144000, doc.PresentationPart!.Presentation.SlideSize!.Cx!.Value);
            var slide = doc.PresentationPart.SlideParts.Single().Slide;
            Assert.Contains("123456", slide.OuterXml);
            var transform = slide.Descendants<A.Transform2D>().Single();
            Assert.Equal(75 * 9525L, transform.Offset!.X!.Value);
            Assert.Equal(90 * 9525L, transform.Offset.Y!.Value);
            Assert.Equal(400 * 9525L, transform.Extents!.Cx!.Value);
            Assert.Contains(slide.Descendants<A.RunProperties>(), r => r.FontSize?.Value == 2400);
        }
        var imported = await new OfficeImportService(_logger).ImportAsync(path);
        Assert.Contains("left:75px", imported.Html);
        Assert.Contains("中文", imported.Html);
    }

    [Fact]
    public async Task CancellationDoesNotOverwriteExistingOfficeFile()
    {
        var output = Path.Combine(_directory, "keep.docx");
        await File.WriteAllTextAsync(output, "original");
        using var cts = new CancellationTokenSource(); cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new DocxExportService(_logger).ExportAsync("<p>new</p>", _directory, output, cts.Token));
        Assert.Equal("original", await File.ReadAllTextAsync(output));
    }
    public void Dispose() { Directory.Delete(_directory, true); (_logger as IDisposable)?.Dispose(); }
}
