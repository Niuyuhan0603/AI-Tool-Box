using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using System.Globalization;
using System.Net;
using System.Text;
using Serilog;
using W = DocumentFormat.OpenXml.Wordprocessing;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;

namespace AI_Tool_Box.Services;

/// <summary>Office 原生导入结果；无法还原的复杂对象给出警告。</summary>
public sealed record OfficeImportResult(string Html, HtmlProjectKind Kind, IReadOnlyList<string> Warnings);

/// <summary>可编辑 Office 内容导入，不执行文件中的宏、脚本或外部链接。</summary>
public sealed class OfficeImportService
{
    private readonly ILogger _logger;
    /// <summary>初始化日志。</summary>
    public OfficeImportService(ILogger logger) => _logger = logger;
    /// <summary>读取 DOCX 或 PPTX；图片内嵌后由项目素材服务保存。</summary>
    public Task<OfficeImportResult> ImportAsync(string path, CancellationToken ct = default) => Task.Run(() =>
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            return Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".docx" => ReadDocx(path, ct), ".pptx" => ReadPptx(path, ct),
                _ => throw new NotSupportedException("原生导入支持 DOCX/PPTX。")
            };
        }
        catch (Exception ex) { _logger.Error(ex, "Office 原生导入失败"); throw; }
    }, ct);

    private static string Esc(string? text) => WebUtility.HtmlEncode(text ?? "");
    private static string N(double number) => number.ToString("0.###", CultureInfo.InvariantCulture);
    private static string? Image(OpenXmlPart part, string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        if (part.GetPartById(id) is not ImagePart image) return null;
        using var source = image.GetStream();
        if (source.Length > 100 * 1024 * 1024) throw new InvalidDataException("Office 图片超过 100MB。");
        using var buffer = new MemoryStream(); source.CopyTo(buffer);
        return "data:" + image.ContentType + ";base64," + Convert.ToBase64String(buffer.ToArray());
    }

    private static OfficeImportResult ReadDocx(string path, CancellationToken ct)
    {
        using var document = WordprocessingDocument.Open(path, false);
        var main = document.MainDocumentPart ?? throw new InvalidDataException("DOCX 缺少正文。");
        var warnings = new List<string>();
        var html = new StringBuilder();
        void Blocks(OpenXmlCompositeElement parent, StringBuilder output)
        {
            foreach (var child in parent.ChildElements)
            {
                ct.ThrowIfCancellationRequested();
                if (child is W.Paragraph paragraph)
                {
                    var props = paragraph.ParagraphProperties;
                    var styleId = props?.ParagraphStyleId?.Val?.Value;
                    var heading = styleId is not null && styleId.StartsWith("Heading", StringComparison.OrdinalIgnoreCase)
                        && int.TryParse(styleId.AsSpan(7), out var level) && level is >= 1 and <= 6 ? level : 0;
                    var tag = heading > 0 ? "h" + heading : "p";
                    var style = new StringBuilder();
                    var align = props?.Justification?.Val?.Value;
                    if (align is not null) style.Append("text-align:").Append(align == W.JustificationValues.Center ? "center" : align == W.JustificationValues.Right ? "right" : align == W.JustificationValues.Both ? "justify" : "left").Append(';');
                    if (int.TryParse(props?.Indentation?.Left?.Value, out var left)) style.Append("margin-left:").Append(N(left / 15d)).Append("px;");
                    if (props?.PageBreakBefore is not null) style.Append("break-before:page;");
                    if (props?.NumberingProperties is { } num)
                    {
                        var id = num.NumberingId?.Val?.Value;
                        var abstractId = main.NumberingDefinitionsPart?.Numbering?.Elements<W.NumberingInstance>()
                            .FirstOrDefault(n => n.NumberID?.Value == id)?.AbstractNumId?.Val?.Value;
                        var listLevel = main.NumberingDefinitionsPart?.Numbering?.Elements<W.AbstractNum>()
                            .FirstOrDefault(n => n.AbstractNumberId?.Value == abstractId)?.Elements<W.Level>()
                            .FirstOrDefault(n => n.LevelIndex?.Value == (num.NumberingLevelReference?.Val?.Value ?? 0));
                        var listTag = listLevel?.NumberingFormat?.Val?.Value == W.NumberFormatValues.Bullet ? "ul" : "ol";
                        output.Append('<').Append(listTag).Append('>');
                        output.Append("<li style=\"").Append(style).Append("\">");
                        DocxInline(paragraph, output, main);
                        output.Append("</li></").Append(listTag).Append('>');
                    }
                    else
                    {
                        output.Append('<').Append(tag).Append(" style=\"").Append(style).Append("\">");
                        DocxInline(paragraph, output, main);
                        output.Append("</").Append(tag).Append('>');
                    }
                }
                else if (child is W.Table table)
                {
                    output.Append("<table>");
                    var rows = table.Elements<W.TableRow>().ToArray();
                    for (int r = 0; r < rows.Length; r++)
                    {
                        output.Append("<tr>");
                        var cells = rows[r].Elements<W.TableCell>().ToArray();
                        int column = 0;
                        foreach (var cell in cells)
                        {
                            var span = cell.TableCellProperties?.GridSpan?.Val?.Value ?? 1;
                            var merge = cell.TableCellProperties?.VerticalMerge;
                            if (merge is not null && merge.Val?.Value != W.MergedCellValues.Restart) { column += span; continue; }
                            int rowspan = 1;
                            if (merge is not null)
                            {
                                for (int next = r + 1; next < rows.Length; next++)
                                {
                                    int col = 0;
                                    var continuation = rows[next].Elements<W.TableCell>().FirstOrDefault(c =>
                                    { var current = col; col += c.TableCellProperties?.GridSpan?.Val?.Value ?? 1; return current == column; });
                                    if (continuation?.TableCellProperties?.VerticalMerge is not { } m || m.Val?.Value == W.MergedCellValues.Restart) break;
                                    rowspan++;
                                }
                            }
                            output.Append("<td colspan=\"").Append(span).Append("\" rowspan=\"").Append(rowspan).Append("\">");
                            Blocks(cell, output);
                            output.Append("</td>"); column += span;
                        }
                        output.Append("</tr>");
                    }
                    output.Append("</table>");
                }
            }
        }
        Blocks(main.Document.Body!, html);
        if (main.Document.Descendants<W.AltChunk>().Any()) warnings.Add("嵌入 HTML/外部文档对象未展开。");
        warnings.Add("原生 DOCX 导入保留正文、表格、列表与图片；页眉页脚、批注、复杂域及主题样式可能需要调整。");
        var section = main.Document.Body!.Elements<W.SectionProperties>().LastOrDefault();
        var pageWidth = (section?.GetFirstChild<W.PageSize>()?.Width?.Value ?? 11906) * 25.4 / 1440;
        var pageHeight = (section?.GetFirstChild<W.PageSize>()?.Height?.Value ?? 16838) * 25.4 / 1440;
        var margin = (section?.GetFirstChild<W.PageMargin>()?.Left?.Value ?? 1134) * 25.4 / 1440;
        var body = $"<div class=\"hv-doc-page\" data-page-width=\"{N(pageWidth)}\" data-page-height=\"{N(pageHeight)}\" data-page-margin=\"{N(margin)}\">{html}</div>";
        return new OfficeImportResult(body, HtmlProjectKind.Document, warnings);
    }

    private static void DocxInline(OpenXmlElement node, StringBuilder output, MainDocumentPart main)
    {
        foreach (var child in node.ChildElements)
        {
            if (child is W.Run run)
            {
                var props = run.RunProperties;
                var style = new StringBuilder();
                if (props?.Bold is { } bold && (bold.Val is null || bold.Val.Value)) style.Append("font-weight:bold;");
                if (props?.Italic is { } italic && (italic.Val is null || italic.Val.Value)) style.Append("font-style:italic;");
                if (props?.Underline is not null) style.Append("text-decoration:underline;");
                if (props?.Color?.Val?.Value is { } color && color != "auto") style.Append("color:#").Append(color).Append(';');
                if (double.TryParse(props?.FontSize?.Val?.Value, out var size)) style.Append("font-size:").Append(N(size / 2)).Append("pt;");
                var family = props?.RunFonts?.EastAsia?.Value ?? props?.RunFonts?.Ascii?.Value;
                if (family is not null) style.Append("font-family:").Append(Esc(family)).Append(';');
                output.Append("<span style=\"").Append(style).Append("\">");
                foreach (var item in run.ChildElements)
                {
                    if (item is W.Text text) output.Append(Esc(text.Text));
                    else if (item is W.Break br) output.Append(br.Type?.Value == W.BreakValues.Page ? "</span></p><hr class=\"page-break\"><p><span>" : "<br>");
                    else if (item is W.TabChar) output.Append("&#9;");
                    else if (item is W.Drawing drawing)
                    {
                        var blip = drawing.Descendants<A.Blip>().FirstOrDefault();
                        var src = Image(main, blip?.Embed?.Value);
                        var extent = drawing.Descendants<DocumentFormat.OpenXml.Drawing.Wordprocessing.Extent>().FirstOrDefault();
                        if (src is not null) output.Append("<img src=\"").Append(src).Append("\" style=\"width:")
                            .Append(N((extent?.Cx?.Value ?? 2857500) / 9525d)).Append("px;height:")
                            .Append(N((extent?.Cy?.Value ?? 1905000) / 9525d)).Append("px\">");
                    }
                }
                output.Append("</span>");
            }
            else if (child is W.Hyperlink hyperlink)
            {
                var uri = main.HyperlinkRelationships.FirstOrDefault(r => r.Id == hyperlink.Id?.Value)?.Uri;
                if (uri?.Scheme is "http" or "https" or "mailto") output.Append("<a href=\"").Append(Esc(uri.AbsoluteUri)).Append("\">");
                DocxInline(hyperlink, output, main);
                if (uri?.Scheme is "http" or "https" or "mailto") output.Append("</a>");
            }
        }
    }

    private static OfficeImportResult ReadPptx(string path, CancellationToken ct)
    {
        using var document = PresentationDocument.Open(path, false);
        var main = document.PresentationPart ?? throw new InvalidDataException("PPTX 缺少 presentation。");
        var width = (main.Presentation.SlideSize?.Cx?.Value ?? 9144000) / 9525d;
        var height = (main.Presentation.SlideSize?.Cy?.Value ?? 5143500) / 9525d;
        var html = new StringBuilder(); var warnings = new List<string>();
        foreach (var id in main.Presentation.SlideIdList!.Elements<P.SlideId>())
        {
            ct.ThrowIfCancellationRequested();
            var slide = (SlidePart)main.GetPartById(id.RelationshipId!);
            var background = slide.Slide.CommonSlideData?.Background?.Descendants<A.RgbColorModelHex>().FirstOrDefault()?.Val?.Value;
            html.Append("<section class=\"slide\" data-hv-width=\"").Append(N(width)).Append("\" data-hv-height=\"").Append(N(height))
                .Append("\" style=\"padding:0;background-color:#").Append(background ?? "FFFFFF").Append(";\">");
            var tree = slide.Slide.CommonSlideData?.ShapeTree;
            if (tree is not null) Shapes(tree, slide, html, 0, 0, 1, 1, warnings);
            html.Append("</section>");
        }
        warnings.Add("原生 PPTX 导入保留基础文本、图片、形状和表格；母版占位符、图表、SmartArt、动画及复杂效果需检查。");
        return new OfficeImportResult(html.ToString(), HtmlProjectKind.Presentation, warnings.Distinct().ToArray());
    }

    private static void Shapes(OpenXmlCompositeElement parent, SlidePart slide, StringBuilder html,
        double ox, double oy, double sx, double sy, List<string> warnings)
    {
        foreach (var child in parent.ChildElements)
        {
            if (child is P.GroupShape group)
            {
                var t = group.GroupShapeProperties?.TransformGroup;
                var scaleX = (double)(t?.Extents?.Cx?.Value ?? 1) / Math.Max(1, t?.ChildExtents?.Cx?.Value ?? 1);
                var scaleY = (double)(t?.Extents?.Cy?.Value ?? 1) / Math.Max(1, t?.ChildExtents?.Cy?.Value ?? 1);
                Shapes(group, slide, html, ox + sx * ((t?.Offset?.X?.Value ?? 0) - scaleX * (t?.ChildOffset?.X?.Value ?? 0)) / 9525,
                    oy + sy * ((t?.Offset?.Y?.Value ?? 0) - scaleY * (t?.ChildOffset?.Y?.Value ?? 0)) / 9525, sx * scaleX, sy * scaleY, warnings);
                continue;
            }
            var transform = child.Descendants<A.Transform2D>().FirstOrDefault();
            var frame = child is P.GraphicFrame graphic ? graphic.Transform : null;
            var x = ox + sx * (transform?.Offset?.X?.Value ?? frame?.Offset?.X?.Value ?? 0) / 9525d;
            var y = oy + sy * (transform?.Offset?.Y?.Value ?? frame?.Offset?.Y?.Value ?? 0) / 9525d;
            var w = sx * (transform?.Extents?.Cx?.Value ?? frame?.Extents?.Cx?.Value ?? 2857500) / 9525d;
            var h = sy * (transform?.Extents?.Cy?.Value ?? frame?.Extents?.Cy?.Value ?? 476250) / 9525d;
            var css = $"position:absolute;left:{N(x)}px;top:{N(y)}px;width:{N(w)}px;height:{N(h)}px;box-sizing:border-box;";
            if (child is P.Picture picture)
            {
                var src = Image(slide, picture.BlipFill?.Blip?.Embed?.Value);
                if (src is not null) html.Append("<img src=\"").Append(src).Append("\" style=\"").Append(css).Append("\">");
            }
            else if (child is P.Shape shape)
            {
                var fill = shape.ShapeProperties?.GetFirstChild<A.SolidFill>()?.RgbColorModelHex?.Val?.Value;
                var outline = shape.ShapeProperties?.GetFirstChild<A.Outline>()?.GetFirstChild<A.SolidFill>()?.RgbColorModelHex?.Val?.Value;
                var preset = shape.ShapeProperties?.GetFirstChild<A.PresetGeometry>()?.Preset?.Value;
                if (fill is not null) css += "background-color:#" + fill + ";";
                if (outline is not null) css += "border:1px solid #" + outline + ";";
                if (preset == A.ShapeTypeValues.Ellipse) css += "border-radius:50%;";
                if (preset == A.ShapeTypeValues.RoundRectangle) css += "border-radius:12px;";
                html.Append("<div style=\"").Append(css).Append("\">");
                foreach (var paragraph in shape.TextBody?.Elements<A.Paragraph>() ?? Enumerable.Empty<A.Paragraph>())
                {
                    var align = paragraph.ParagraphProperties?.Alignment?.Value;
                    html.Append("<p style=\"margin:0;text-align:").Append(align == A.TextAlignmentTypeValues.Center ? "center" : align == A.TextAlignmentTypeValues.Right ? "right" : "left").Append(";\">");
                    foreach (var run in paragraph.ChildElements)
                    {
                        if (run is A.Break) { html.Append("<br>"); continue; }
                        if (run is not A.Run text) continue;
                        var props = text.RunProperties;
                        var color = props?.GetFirstChild<A.SolidFill>()?.RgbColorModelHex?.Val?.Value;
                        html.Append("<span style=\"font-size:").Append(N((props?.FontSize?.Value ?? 1800) / 100d)).Append("pt;");
                        if (props?.Bold?.Value == true) html.Append("font-weight:bold;");
                        if (props?.Italic?.Value == true) html.Append("font-style:italic;");
                        if (color is not null) html.Append("color:#").Append(color).Append(';');
                        var family = props?.GetFirstChild<A.EastAsianFont>()?.Typeface?.Value ?? props?.GetFirstChild<A.LatinFont>()?.Typeface?.Value;
                        if (family is not null) html.Append("font-family:").Append(Esc(family)).Append(';');
                        html.Append("\">").Append(Esc(text.Text?.Text)).Append("</span>");
                    }
                    html.Append("</p>");
                }
                html.Append("</div>");
            }
            else if (child is P.GraphicFrame tableFrame)
            {
                var table = tableFrame.Descendants<A.Table>().FirstOrDefault();
                if (table is null) { warnings.Add("图表/SmartArt 对象未导入。"); continue; }
                html.Append("<table style=\"").Append(css).Append("\">");
                foreach (var row in table.Elements<A.TableRow>())
                {
                    html.Append("<tr>");
                    foreach (var cell in row.Elements<A.TableCell>()) html.Append("<td>").Append(Esc(string.Join("\n", cell.Descendants<A.Text>().Select(t => t.Text)))).Append("</td>");
                    html.Append("</tr>");
                }
                html.Append("</table>");
            }
        }
    }
}
