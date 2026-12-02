using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using HtmlAgilityPack;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Serilog;
using W = DocumentFormat.OpenXml.Wordprocessing;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;

namespace AI_Tool_Box.Services;

/// <summary>原生 DOCX 导出结果。</summary>
public sealed record DocxExportResult(string Path, IReadOnlyList<string> Warnings);

/// <summary>HTML 的文档语义映射到 WordprocessingML；不先转纯文本，不依赖浏览器 Office 插件。</summary>
public sealed class DocxExportService
{
    private readonly ILogger _logger;
    /// <summary>初始化日志。</summary>
    public DocxExportService(ILogger logger) => _logger = logger;

    /// <summary>导出可编辑 DOCX，成功校验之后才替换目标文件。</summary>
    public Task<DocxExportResult> ExportAsync(string html, string projectRoot, string output, CancellationToken ct = default) =>
        Task.Run(() => Export(html, projectRoot, output, ct), ct);

    private DocxExportResult Export(string html, string root, string output, CancellationToken ct)
    {
        var destination = Path.GetFullPath(output);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, ".docx-" + Guid.NewGuid().ToString("N") + ".docx");
        var warnings = new List<string>();
        try
        {
            using (var document = WordprocessingDocument.Create(temporary, WordprocessingDocumentType.Document))
            {
                var main = document.AddMainDocumentPart();
                main.Document = new W.Document(new W.Body());
                var styles = main.AddNewPart<StyleDefinitionsPart>();
                styles.Styles = new W.Styles(new W.DocDefaults(new W.RunPropertiesDefault(new W.RunPropertiesBaseStyle(
                    new W.RunFonts { Ascii = "Calibri", HighAnsi = "Calibri", EastAsia = "Microsoft YaHei" }, new W.FontSize { Val = "24" }))));
                for (int level = 1; level <= 6; level++)
                    styles.Styles.Append(new W.Style(new W.StyleName { Val = "heading " + level },
                        new W.StyleParagraphProperties(new W.KeepNext(), new W.OutlineLevel { Val = level - 1 }),
                        new W.StyleRunProperties(new W.Bold(), new W.FontSize { Val = (40 - level * 3).ToString(CultureInfo.InvariantCulture) }))
                    { Type = W.StyleValues.Paragraph, StyleId = "Heading" + level });
                var numbering = main.AddNewPart<NumberingDefinitionsPart>();
                numbering.Numbering = new W.Numbering();
                var state = new ExportState(main, numbering, root, warnings, ct);
                var source = new HtmlDocument(); source.LoadHtml(html);
                state.Blocks(source.DocumentNode.SelectSingleNode("//body") ?? source.DocumentNode, main.Document.Body!);
                var pageNode = source.DocumentNode.SelectSingleNode("//*[@data-page-width]");
                double ReadMillimeters(string name, double fallback) => double.TryParse(pageNode?.GetAttributeValue(name, ""),
                    NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? value : fallback;
                var widthMm = Math.Clamp(ReadMillimeters("data-page-width", 210), 100, 600);
                var heightMm = Math.Clamp(ReadMillimeters("data-page-height", 297), 100, 600);
                var marginMm = Math.Clamp(ReadMillimeters("data-page-margin", 20), 5, Math.Min(widthMm, heightMm) / 2 - 5);
                var page = new OfficePageSettings(widthMm * 96 / 25.4, heightMm * 96 / 25.4, marginMm * 96 / 25.4);
                main.Document.Body!.Append(new W.SectionProperties(
                    new W.PageSize { Width = (uint)OfficePageSettings.Twips(page.WidthPx), Height = (uint)OfficePageSettings.Twips(page.HeightPx) },
                    new W.PageMargin { Top = OfficePageSettings.Twips(page.MarginPx), Bottom = OfficePageSettings.Twips(page.MarginPx),
                        Left = (uint)OfficePageSettings.Twips(page.MarginPx), Right = (uint)OfficePageSettings.Twips(page.MarginPx) }));
                // OOXML 属性有严格序列，按 SDK schema 插入，避免 Word 修复/丢失格式。
                foreach (var properties in main.Document.Descendants().Where(n => n is W.ParagraphProperties or W.RunProperties or W.TableCellProperties))
                {
                    var children = properties.ChildElements.ToArray();
                    properties.RemoveAllChildren();
                    foreach (var child in children) ((OpenXmlCompositeElement)properties).AddChild(child, true);
                }
                main.Document.Save();
                var errors = new OpenXmlValidator().Validate(document).Take(5).ToArray();
                if (errors.Length > 0) throw new InvalidDataException("DOCX 结构校验失败：" + string.Join("；", errors.Select(e => e.Description)));
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, destination, true);
            return new DocxExportResult(destination, warnings.Distinct().ToArray());
        }
        catch (Exception ex) { _logger.Error(ex, "结构化 DOCX 导出失败"); throw; }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private sealed class ExportState(MainDocumentPart main, NumberingDefinitionsPart numbering, string root,
        List<string> warnings, CancellationToken ct)
    {
        private int _numberId;
        private uint _drawingId;
        internal void Blocks(HtmlNode parent, OpenXmlCompositeElement output)
        {
            foreach (var node in parent.ChildNodes)
            {
                ct.ThrowIfCancellationRequested();
                if (node.NodeType == HtmlNodeType.Text)
                {
                    var text = WebUtility.HtmlDecode(node.InnerText);
                    if (!string.IsNullOrWhiteSpace(text)) output.Append(new W.Paragraph(new W.Run(new W.Text(text) { Space = SpaceProcessingModeValues.Preserve })));
                    continue;
                }
                if (node.NodeType != HtmlNodeType.Element) continue;
                var tag = node.Name.ToLowerInvariant();
                if (tag is "script" or "style" or "head" or "noscript") continue;
                if (node.GetAttributeValue("class", "").Contains("slide-notes", StringComparison.Ordinal)) continue;
                if (node.GetAttributeValue("class", "").Split(' ').Contains("hv-doc-page")) { Blocks(node, output); continue; }
                if (tag == "table") { output.Append(Table(node)); continue; }
                if (tag is "ol" or "ul") { List(node, output, 0); continue; }
                if (tag is "iframe" or "video" or "audio" or "canvas" or "svg")
                { warnings.Add($"{tag} 交互内容未映射到 DOCX，请保留 HTML。"); continue; }
                if (tag == "hr" || node.GetAttributeValue("class", "").Contains("page-break", StringComparison.Ordinal))
                { output.Append(new W.Paragraph(new W.Run(new W.Break { Type = W.BreakValues.Page }))); continue; }
                if (Regex.IsMatch(tag, "^h[1-6]$") || tag is "p" or "blockquote" or "pre" or "li"
                    || !node.ChildNodes.Any(n => n.Name is "div" or "p" or "table" or "section" or "ul" or "ol"))
                    output.Append(Paragraph(node));
                else Blocks(node, output);
            }
        }

        private W.Paragraph Paragraph(HtmlNode node)
        {
            var paragraph = new W.Paragraph();
            var properties = new W.ParagraphProperties();
            var style = Style(node);
            if (Regex.IsMatch(node.Name, "^h[1-6]$")) properties.Append(new W.ParagraphStyleId { Val = "Heading" + node.Name[1] });
            var align = style.GetValueOrDefault("text-align") ?? node.GetAttributeValue("align", "left");
            properties.Append(new W.Justification { Val = align switch { "center" => W.JustificationValues.Center,
                "right" => W.JustificationValues.Right, "justify" => W.JustificationValues.Both, _ => W.JustificationValues.Left } });
            var left = Px(style.GetValueOrDefault("margin-left")) + Px(style.GetValueOrDefault("padding-left"));
            if (node.Name == "blockquote") left += 24;
            if (left > 0) properties.Append(new W.Indentation { Left = ((int)(left * 15)).ToString(CultureInfo.InvariantCulture) });
            var line = style.GetValueOrDefault("line-height");
            var font = Px(style.GetValueOrDefault("font-size"), 16);
            var multiplier = double.TryParse(line, NumberStyles.Float, CultureInfo.InvariantCulture, out var ratio) ? ratio : Px(line, font * 1.5) / font;
            properties.Append(new W.SpacingBetweenLines { Before = ((int)(Px(style.GetValueOrDefault("margin-top")) * 15)).ToString(CultureInfo.InvariantCulture),
                After = ((int)(Px(style.GetValueOrDefault("margin-bottom"), 8) * 15)).ToString(CultureInfo.InvariantCulture),
                Line = ((int)(Math.Clamp(multiplier, .5, 10) * 240)).ToString(CultureInfo.InvariantCulture), LineRule = W.LineSpacingRuleValues.Auto });
            if (style.GetValueOrDefault("break-before") == "page" || style.GetValueOrDefault("page-break-before") == "always") properties.Append(new W.PageBreakBefore());
            paragraph.Append(properties);
            Inline(node, paragraph, style);
            if (!paragraph.Elements<W.Run>().Any() && !paragraph.Elements<W.Hyperlink>().Any()) paragraph.Append(new W.Run());
            return paragraph;
        }

        private void Inline(HtmlNode node, OpenXmlCompositeElement output, Dictionary<string, string> inherited)
        {
            var current = new Dictionary<string, string>(inherited, StringComparer.OrdinalIgnoreCase);
            foreach (var pair in Style(node)) current[pair.Key] = pair.Value;
            if (node.Name is "b" or "strong") current["font-weight"] = "bold";
            if (node.Name is "i" or "em") current["font-style"] = "italic";
            if (node.Name == "u") current["text-decoration"] = "underline";
            if (node.Name is "s" or "del") current["text-decoration"] = "line-through";
            if (node.Name == "font")
            {
                current["color"] = node.GetAttributeValue("color", current.GetValueOrDefault("color", "#111418"));
                if (node.Attributes["face"] is { } face) current["font-family"] = face.Value;
            }
            foreach (var child in node.ChildNodes)
            {
                ct.ThrowIfCancellationRequested();
                if (child.NodeType == HtmlNodeType.Text)
                {
                    var value = WebUtility.HtmlDecode(child.InnerText);
                    if (value.Length > 0) output.Append(new W.Run(RunProperties(current), new W.Text(value) { Space = SpaceProcessingModeValues.Preserve }));
                }
                else if (child.Name == "br") output.Append(new W.Run(new W.Break()));
                else if (child.Name == "img")
                {
                    try { output.Append(Image(child)); }
                    catch (Exception ex) { warnings.Add("图片未导出：" + ex.Message); }
                }
                else if (child.Name == "a" && Uri.TryCreate(child.GetAttributeValue("href", ""), UriKind.Absolute, out var link)
                    && link.Scheme is "http" or "https" or "mailto")
                {
                    var rel = main.AddHyperlinkRelationship(link, true);
                    var hyperlink = new W.Hyperlink { Id = rel.Id };
                    Inline(child, hyperlink, current);
                    output.Append(hyperlink);
                }
                else if (child.Name is not ("script" or "style" or "iframe" or "canvas")) Inline(child, output, current);
            }
            // A top-level img is itself an inline block.
            if (node.Name == "img")
            {
                try { output.Append(Image(node)); }
                catch (Exception ex) { warnings.Add("图片未导出：" + ex.Message); }
            }
        }

        private static W.RunProperties RunProperties(Dictionary<string, string> style)
        {
            var properties = new W.RunProperties();
            var family = style.GetValueOrDefault("font-family", "Microsoft YaHei").Split(',')[0].Trim().Trim('\'', '"');
            properties.Append(new W.RunFonts { Ascii = family, HighAnsi = family, EastAsia = family });
            if (style.GetValueOrDefault("font-weight") is "bold" or "bolder" || int.TryParse(style.GetValueOrDefault("font-weight"), out var weight) && weight >= 600)
                properties.Append(new W.Bold());
            if (style.GetValueOrDefault("font-style") == "italic") properties.Append(new W.Italic());
            if (style.GetValueOrDefault("text-decoration", "").Contains("line-through")) properties.Append(new W.Strike());
            var color = Color(style.GetValueOrDefault("color"));
            if (color is not null) properties.Append(new W.Color { Val = color });
            properties.Append(new W.FontSize { Val = Math.Round(Px(style.GetValueOrDefault("font-size"), 16) * 1.5).ToString(CultureInfo.InvariantCulture) });
            if (style.GetValueOrDefault("text-decoration", "").Contains("underline")) properties.Append(new W.Underline { Val = W.UnderlineValues.Single });
            var fill = Color(style.GetValueOrDefault("background-color"));
            if (fill is not null) properties.Append(new W.Shading { Val = W.ShadingPatternValues.Clear, Fill = fill });
            if (style.GetValueOrDefault("vertical-align") is "super" or "sub") properties.Append(new W.VerticalTextAlignment
                { Val = style["vertical-align"] == "super" ? W.VerticalPositionValues.Superscript : W.VerticalPositionValues.Subscript });
            return properties;
        }

        private void List(HtmlNode node, OpenXmlCompositeElement output, int depth)
        {
            var id = ++_numberId;
            var abstractNum = new W.AbstractNum { AbstractNumberId = id };
            for (int level = 0; level < 9; level++) abstractNum.Append(new W.Level(new W.StartNumberingValue { Val = 1 },
                new W.NumberingFormat { Val = node.Name == "ol" ? W.NumberFormatValues.Decimal : W.NumberFormatValues.Bullet },
                new W.LevelText { Val = node.Name == "ol" ? "%" + (level + 1) + "." : "•" },
                new W.LevelJustification { Val = W.LevelJustificationValues.Left },
                new W.PreviousParagraphProperties(new W.Indentation { Left = ((level + 1) * 360).ToString(), Hanging = "240" })) { LevelIndex = level });
            numbering.Numbering!.InsertBefore(abstractNum, numbering.Numbering.Elements<W.NumberingInstance>().FirstOrDefault());
            numbering.Numbering.Append(new W.NumberingInstance(new W.AbstractNumId { Val = id }) { NumberID = id });
            foreach (var li in node.ChildNodes.Where(n => n.Name == "li"))
            {
                var clone = li.CloneNode(true);
                foreach (var nested in clone.ChildNodes.Where(n => n.Name is "ul" or "ol").ToArray()) nested.Remove();
                var paragraph = Paragraph(clone);
                paragraph.ParagraphProperties!.InsertAt(new W.NumberingProperties(new W.NumberingLevelReference { Val = Math.Min(8, depth) },
                    new W.NumberingId { Val = id }), 0);
                output.Append(paragraph);
                foreach (var nested in li.ChildNodes.Where(n => n.Name is "ul" or "ol")) List(nested, output, depth + 1);
            }
        }

        private W.Table Table(HtmlNode node)
        {
            var table = new W.Table(new W.TableProperties(new W.TableWidth { Type = W.TableWidthUnitValues.Pct, Width = "5000" },
                new W.TableBorders(new W.TopBorder { Val = W.BorderValues.Single, Size = 4 }, new W.LeftBorder { Val = W.BorderValues.Single, Size = 4 },
                    new W.BottomBorder { Val = W.BorderValues.Single, Size = 4 }, new W.RightBorder { Val = W.BorderValues.Single, Size = 4 },
                    new W.InsideHorizontalBorder { Val = W.BorderValues.Single, Size = 4 }, new W.InsideVerticalBorder { Val = W.BorderValues.Single, Size = 4 })));
            var rows = node.Descendants("tr").Where(r => r.Ancestors("table").FirstOrDefault() == node).ToArray();
            var occupied = new Dictionary<int, (int Remaining, int Span)>();
            int columns = 0;
            foreach (var row in rows)
            {
                var outputRow = new W.TableRow();
                int column = 0;
                var cells = row.ChildNodes.Where(c => c.Name is "td" or "th").ToArray();
                void Continuations()
                {
                    while (occupied.TryGetValue(column, out var merge))
                    {
                        var props = new W.TableCellProperties();
                        if (merge.Span > 1) props.Append(new W.GridSpan { Val = merge.Span });
                        props.Append(new W.VerticalMerge { Val = W.MergedCellValues.Continue });
                        outputRow.Append(new W.TableCell(props, new W.Paragraph()));
                        occupied.Remove(column);
                        if (merge.Remaining > 1) occupied[column] = (merge.Remaining - 1, merge.Span);
                        column += merge.Span;
                    }
                }
                foreach (var cell in cells)
                {
                    Continuations();
                    int span = Math.Clamp(cell.GetAttributeValue("colspan", 1), 1, 100);
                    int rowSpan = Math.Clamp(cell.GetAttributeValue("rowspan", 1), 1, 10000);
                    var properties = new W.TableCellProperties();
                    if (span > 1) properties.Append(new W.GridSpan { Val = span });
                    if (rowSpan > 1) { properties.Append(new W.VerticalMerge { Val = W.MergedCellValues.Restart }); occupied[column] = (rowSpan - 1, span); }
                    var fill = Color(Style(cell).GetValueOrDefault("background-color"));
                    if (fill is not null) properties.Append(new W.Shading { Val = W.ShadingPatternValues.Clear, Fill = fill });
                    var outputCell = new W.TableCell(properties);
                    if (cell.ChildNodes.Any(n => n.Name is "p" or "div" or "table" or "ul" or "ol")) Blocks(cell, outputCell);
                    else outputCell.Append(Paragraph(cell));
                    if (outputCell.LastChild is not W.Paragraph) outputCell.Append(new W.Paragraph());
                    outputRow.Append(outputCell);
                    column += span;
                }
                Continuations();
                columns = Math.Max(columns, column);
                table.Append(outputRow);
            }
            var grid = new W.TableGrid();
            for (int i = 0; i < columns; i++) grid.Append(new W.GridColumn { Width = (9000 / Math.Max(1, columns)).ToString() });
            table.InsertAfter(grid, table.GetFirstChild<W.TableProperties>()!);
            return table;
        }

        private W.Run Image(HtmlNode node)
        {
            var (bytes, type) = ReadImage(node.GetAttributeValue("src", ""), root);
            var part = main.AddImagePart(type);
            using (var stream = new MemoryStream(bytes)) part.FeedData(stream);
            var style = Style(node);
            var width = Px(style.GetValueOrDefault("width"), node.GetAttributeValue("width", 300));
            var height = Px(style.GetValueOrDefault("height"), node.GetAttributeValue("height", 200));
            var available = OfficePageSettings.Document.WidthPx - OfficePageSettings.Document.MarginPx * 2;
            var scale = Math.Min(1, available / Math.Max(1, width));
            var cx = OfficePageSettings.Emu(width * scale); var cy = OfficePageSettings.Emu(height * scale);
            var id = ++_drawingId;
            var picture = new PIC.Picture(new PIC.NonVisualPictureProperties(new PIC.NonVisualDrawingProperties { Id = id, Name = "Image" },
                    new PIC.NonVisualPictureDrawingProperties()),
                new PIC.BlipFill(new A.Blip { Embed = main.GetIdOfPart(part) }, new A.Stretch(new A.FillRectangle())),
                new PIC.ShapeProperties(new A.Transform2D(new A.Offset { X = 0, Y = 0 }, new A.Extents { Cx = cx, Cy = cy }),
                    new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle }));
            return new W.Run(new W.Drawing(new DW.Inline(new DW.Extent { Cx = cx, Cy = cy },
                new DW.DocProperties { Id = id, Name = "Image " + id }, new DW.NonVisualGraphicFrameDrawingProperties(new A.GraphicFrameLocks { NoChangeAspect = true }),
                new A.Graphic(new A.GraphicData(picture) { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" }))));
        }
    }

    internal static Dictionary<string, string> Style(HtmlNode node)
    {
        var style = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in node.GetAttributeValue("style", "").Split(';'))
        {
            var colon = part.IndexOf(':');
            if (colon > 0) style[part[..colon].Trim()] = part[(colon + 1)..].Replace("!important", "").Trim();
        }
        return style;
    }
    internal static double Px(string? text, double fallback = 0)
    {
        if (string.IsNullOrEmpty(text)) return fallback;
        var match = Regex.Match(text, @"^([0-9.]+)(px|pt|mm|cm|in)?$");
        if (!match.Success || !double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) return fallback;
        return value * (match.Groups[2].Value switch { "pt" => 96d / 72, "mm" => 96d / 25.4, "cm" => 96d / 2.54, "in" => 96d, _ => 1 });
    }
    internal static string? Color(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value is "transparent" or "rgba(0, 0, 0, 0)") return null;
        if (Regex.IsMatch(value, "^#[a-fA-F0-9]{6}$")) return value[1..];
        if (Regex.IsMatch(value, "^#[a-fA-F0-9]{3}$")) return string.Concat(value[1..].Select(c => new string(c, 2)));
        var rgb = Regex.Match(value, @"^rgba?\(\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)");
        if (rgb.Success) return string.Concat(Enumerable.Range(1, 3).Select(i => Math.Clamp(int.Parse(rgb.Groups[i].Value), 0, 255).ToString("X2")));
        return value.ToLowerInvariant() switch { "black" => "000000", "white" => "FFFFFF", "red" => "FF0000", "blue" => "0000FF", "green" => "008000", _ => null };
    }
    internal static (byte[] Bytes, PartTypeInfo Type) ReadImage(string src, string root)
    {
        byte[] bytes;
        if (src.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
        {
            var comma = src.IndexOf(',');
            if (comma < 0 || !src[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("图片 data URI 格式无效。");
            bytes = Convert.FromBase64String(src[(comma + 1)..]);
        }
        else
        {
            string path;
            if (Uri.TryCreate(src, UriKind.Absolute, out var uri))
            {
                if (!uri.IsFile) throw new InvalidDataException("请先将远程图片保存至项目素材。");
                path = uri.LocalPath;
            }
            else path = Path.GetFullPath(Path.Combine(root, Uri.UnescapeDataString(src)));
            if (new FileInfo(path).Length > 100 * 1024 * 1024) throw new InvalidDataException("图片超过 100MB。");
            bytes = File.ReadAllBytes(path);
        }
        if (bytes.Length >= 4 && bytes[0] == 0x89 && bytes[1] == 0x50) return (bytes, ImagePartType.Png);
        if (bytes.Length >= 3 && bytes[0] == 0xff && bytes[1] == 0xd8) return (bytes, ImagePartType.Jpeg);
        if (bytes.Length >= 3 && bytes[0] == 'G' && bytes[1] == 'I') return (bytes, ImagePartType.Gif);
        throw new InvalidDataException("图片目前支持 PNG/JPEG/GIF，请转换后重试。");
    }
}
