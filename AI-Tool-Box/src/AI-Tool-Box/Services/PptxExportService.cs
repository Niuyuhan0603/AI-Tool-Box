using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using HtmlAgilityPack;
using Serilog;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using A = DocumentFormat.OpenXml.Drawing;
using C = DocumentFormat.OpenXml.Drawing.Charts;
using P = DocumentFormat.OpenXml.Presentation;
using S = DocumentFormat.OpenXml.Spreadsheet;

namespace AI_Tool_Box.Services;

/// <summary>PPTX 导出结果：页数、元素数、warning 列表。</summary>
public sealed class PptxExportResult
{
    /// <summary>导出的幻灯片页数。</summary>
    public int Slides { get; init; }

    /// <summary>导出的元素（文本框 / 图片 / 表格 / 形状）总数。</summary>
    public int Shapes { get; init; }

    /// <summary>导出过程中的警告（缺失图片、体积偏大、未导出动画等）。</summary>
    public List<string> Warnings { get; init; } = new();
}

/// <summary>HTML → 原生 PPTX（DrawingML）导出服务。</summary>
public interface IPptxExportService
{
    /// <summary>
    /// 把 HTML 编辑器正文导出为 PowerPoint / WPS 可直接打开的 .pptx。
    /// </summary>
    /// <param name="html">编辑器正文（#paper 的 innerHTML）。</param>
    /// <param name="projectRoot">项目根目录，用于解析图片相对路径。</param>
    /// <param name="outPath">输出 .pptx 绝对路径。</param>
    /// <param name="ct">取消标记。</param>
    Task<PptxExportResult> ExportAsync(
        string html, string projectRoot, string outPath, CancellationToken ct = default);
}

/// <summary>
/// 用 Open XML SDK 生成真正可被 PowerPoint/WPS 打开的演示文稿：
/// 顶层 section.slide 作为一页，按内联样式还原文本 / 图片 / 表格 / 形状。
/// </summary>
public sealed class PptxExportService : IPptxExportService
{
    // CSS px 按 96 DPI 映射到 EMU，字体与元素位置使用同一物理比例。
    private const long EmuPerPx = 9525;
    private const double CanvasWidthPx = 960;
    private const double CanvasHeightPx = 540;
    private const double MarginPx = 48;
    private const double ContentWidthPx = CanvasWidthPx - MarginPx * 2;

    private const int MaxElementsPerSlide = 500;
    private const long MaxImageBytes = 100L * 1024 * 1024;

    private const string TableUri = "http://schemas.openxmlformats.org/drawingml/2006/table";

    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

    private readonly ILogger _logger;

    /// <summary>构造：注入日志器。</summary>
    public PptxExportService(ILogger logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc/>
    public Task<PptxExportResult> ExportAsync(
        string html, string projectRoot, string outPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(outPath))
        {
            throw new ArgumentException("导出路径不能为空。", nameof(outPath));
        }

        ct.ThrowIfCancellationRequested();
        return Task.Run(() => ExportCore(html ?? string.Empty, projectRoot ?? string.Empty, outPath, ct), ct);
    }

    private PptxExportResult ExportCore(string html, string projectRoot, string outPath, CancellationToken ct)
    {
        var warnings = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Warn(string message)
        {
            if (seen.Add(message)) warnings.Add(message);
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            var fullPath = Path.GetFullPath(outPath);
            var outDir = Path.GetDirectoryName(fullPath) ?? string.Empty;
            if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
            var temporary = Path.Combine(outDir, ".pptx-" + Guid.NewGuid().ToString("N") + ".pptx");

            var deck = ParseDeck(html, projectRoot, outDir, Warn, ct);

            for (var i = 0; i < deck.Slides.Count; i++)
            {
                if (deck.Slides[i].Elements.Count > MaxElementsPerSlide)
                {
                    Warn($"第 {i + 1} 页元素数超过 {MaxElementsPerSlide}（{deck.Slides[i].Elements.Count} 个），已尝试全部导出");
                }
            }

            if (deck.ImageBytes > MaxImageBytes)
            {
                Warn($"图片总大小超过 100MB（{deck.ImageBytes / 1024d / 1024d:F1}MB），导出可能较慢且文件较大");
            }

            Warn("动画与转场未导出");

            try
            {
                GeneratePptx(deck, temporary, ct);
                ValidatePptx(temporary, deck.Slides.Count);
                ct.ThrowIfCancellationRequested();
                File.Move(temporary, fullPath, overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }

            var shapes = deck.Slides.Sum(s => s.Elements.Count);
            _logger.Information(
                "HTML → PPTX：{Path}（{Slides} 页 / {Shapes} 个元素 / {Warnings} 条警告）",
                fullPath, deck.Slides.Count, shapes, warnings.Count);

            return new PptxExportResult
            {
                Slides = deck.Slides.Count,
                Shapes = shapes,
                Warnings = warnings,
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"生成 PPTX 失败：{ex.Message}", ex);
        }
    }

    // ==================== HTML 解析 ====================

    private DeckModel ParseDeck(
        string html, string projectRoot, string outDir, Action<string> warn, CancellationToken ct)
    {
        var deck = new DeckModel();
        var document = new HtmlDocument();
        document.LoadHtml(html ?? string.Empty);
        var body = document.DocumentNode.SelectSingleNode("//body") ?? document.DocumentNode;

        var slides = new List<HtmlNode>();
        var sections = body.SelectNodes(".//section");
        if (sections is not null)
        {
            foreach (var section in sections)
            {
                if (!HasClass(section, "slide")) continue;
                if (section.Ancestors("section").Any(a => HasClass(a, "slide"))) continue;
                slides.Add(section);
            }
        }

        // 无 section.slide 时：整篇正文作为一页
        if (slides.Count == 0) slides.Add(body);

        if (slides.Count > 0)
        {
            deck.Width = ReadNumber(slides[0], "data-hv-width") ?? CanvasWidthPx;
            deck.Height = ReadNumber(slides[0], "data-hv-height") ?? CanvasHeightPx;
        }
        for (var i = 0; i < slides.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var slide = new SlideModel { Background = GetBackgroundColor(ParseStyle(slides[i])) };
            if (slides[i].Descendants().Any(n => n.Name is "iframe" or "video" or "audio" or "canvas"))
                warn($"第 {i + 1} 页含交互/音视频内容，PPTX 仅保留可表达的文本和图形，请同时保存 HTML。");
            if (slides[i].Attributes["data-office-unsupported-background"] is not null)
                warn($"第 {i + 1} 页的渐变/CSS 背景暂未映射到原生 PPTX。");
            var flow = new FlowCursor { Bottom = MarginPx };
            WalkContainer(slides[i], slide, flow, deck, projectRoot, outDir, i + 1, warn, ct);
            deck.Slides.Add(slide);
        }

        if (deck.Slides.Count == 0) deck.Slides.Add(new SlideModel());
        return deck;
    }

    private void WalkContainer(
        HtmlNode container, SlideModel slide, FlowCursor flow, DeckModel deck,
        string projectRoot, string outDir, int slideNo, Action<string> warn, CancellationToken ct)
    {
        foreach (var node in container.ChildNodes)
        {
            ct.ThrowIfCancellationRequested();

            if (node.NodeType == HtmlNodeType.Text)
            {
                var plain = NormalizeText(node.InnerText);
                if (plain.Trim().Length > 0)
                {
                    AddPlainText(slide, flow, plain.Trim(), node.ParentNode);
                }
                continue;
            }

            if (node.NodeType != HtmlNodeType.Element) continue;
            var name = node.Name.ToLowerInvariant();
            if (name is "script" or "style" or "template" or "noscript" or "head") continue;
            if (IsEditorChrome(node)) continue;

            switch (name)
            {
                case "h1":
                case "h2":
                case "h3":
                case "p":
                    AddTextElement(node, name, slide, flow, ct);
                    break;
                case "ul":
                case "ol":
                    AddList(node, slide, flow, ct);
                    break;
                case "li":
                    AddTextElement(node, "li", slide, flow, ct);
                    break;
                case "img":
                    AddImage(node, slide, flow, deck, projectRoot, outDir, slideNo, warn);
                    break;
                case "table":
                    AddTable(node, slide, flow);
                    break;
                case "hr":
                    AddLine(node, slide, flow, "C6D4E2");
                    break;
                case "svg":
                    if (!TryAddSvgLine(node, slide, flow))
                    {
                        // 非线条 SVG（图标等）不支持，忽略
                    }
                    break;
                case "div":
                    if (IsChartDiv(node) && TryAddChartDiv(node, slide, flow)) break;
                    if (IsShapeDiv(node))
                    {
                        AddShapeDiv(node, slide, flow, ct);
                    }
                    else
                    {
                        WalkContainer(node, slide, flow, deck, projectRoot, outDir, slideNo, warn, ct);
                    }
                    break;
                default:
                    WalkContainer(node, slide, flow, deck, projectRoot, outDir, slideNo, warn, ct);
                    break;
            }
        }
    }

    private static void ApplyLineSpacing(TextBlockModel block, Dictionary<string, string> style)
    {
        if (!style.TryGetValue("line-height", out var raw) || string.IsNullOrWhiteSpace(raw)) return;
        raw = raw.Trim();
        if (raw.EndsWith("px", StringComparison.OrdinalIgnoreCase)
            && double.TryParse(raw[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var px)
            && px > 0)
        {
            block.LineSpacingPoints = px * 0.75;
            return;
        }
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var ratio)
            && ratio > 0 && ratio <= 5)
        {
            block.LineSpacingPercent = ratio * 100;
        }
    }

    private void AddPlainText(SlideModel slide, FlowCursor flow, string text, HtmlNode? parent = null)
    {
        var box = PlaceBox(null, flow, ContentWidthPx, 0, null);
        var size = 16d;
        box.Height = EstimateTextHeight(text, box.Width, size);
        CommitFlow(flow, box);

        var block = new TextBlockModel { FontSizePx = size };
        block.Runs.Add(new RunModel
        {
            Text = text,
            FontSizePx = size,
            // 继承父级（如应用配色后的 section/div）的内联颜色，保证深色主题导出仍是浅色文字。
            Color = (parent is null ? null : GetColor(ParseStyle(parent))) ?? "111418",
        });
        slide.Elements.Add(new ElementModel { Kind = ElementKind.Text, Box = box, Text = block });
    }

    private void AddTextElement(HtmlNode node, string tag, SlideModel slide, FlowCursor flow, CancellationToken ct)
    {
        var style = ParseStyle(node);
        var defaultPx = tag switch
        {
            "h1" => 40d,
            "h2" => 30d,
            "h3" => 24d,
            _ => 16d,
        };
        var defaultBold = tag is "h1" or "h2" or "h3";
        var fontPx = GetFontSizePx(style, defaultPx);
        var indent = tag == "li" ? 18d : 0d;
        var box = PlaceBox(node, flow, ContentWidthPx - indent, indent, null);

        var block = new TextBlockModel
        {
            FontSizePx = fontPx,
            Alignment = GetAlignment(style, node),
            IsBullet = tag == "li",
            BulletChar = "•",
        };
        ApplyLineSpacing(block, style);

        var baseStyle = new RunStyle
        {
            Bold = defaultBold || IsBold(style),
            Italic = IsItalic(style),
            Underline = IsUnderline(style),
            Color = GetColor(style),
            FontSizePx = fontPx,
            FontFamily = style.GetValueOrDefault("font-family")?.Split(',')[0].Trim().Trim('\"', '\''),
        };
        CollectRuns(node, baseStyle, block.Runs, ct);

        var text = JoinRunText(block.Runs);
        box.Height = ReadNumber(node, "data-office-height") ?? LengthPx(style, "height", CanvasHeightPx)
                     ?? EstimateTextHeight(text, box.Width, fontPx);
        CommitFlow(flow, box);

        if (block.Runs.Count == 0) return;
        slide.Elements.Add(new ElementModel { Kind = ElementKind.Text, Box = box, Text = block });
    }

    private void AddList(HtmlNode list, SlideModel slide, FlowCursor flow, CancellationToken ct)
    {
        var ordered = string.Equals(list.Name, "ol", StringComparison.OrdinalIgnoreCase);
        var index = 1;
        foreach (var li in list.ChildNodes)
        {
            ct.ThrowIfCancellationRequested();
            if (li.NodeType != HtmlNodeType.Element) continue;
            if (!string.Equals(li.Name, "li", StringComparison.OrdinalIgnoreCase)) continue;

            var style = ParseStyle(li);
            var fontPx = GetFontSizePx(style, 16d);
            var box = PlaceBox(li, flow, ContentWidthPx - 18, 18, null);
            var block = new TextBlockModel
            {
                FontSizePx = fontPx,
                Alignment = GetAlignment(style, li),
                IsBullet = true,
                BulletChar = ordered ? $"{index++}." : "•",
            };

            var baseStyle = new RunStyle
            {
                Bold = IsBold(style),
                Italic = IsItalic(style),
                Underline = IsUnderline(style),
                Color = GetColor(style),
                FontSizePx = fontPx,
            };
            CollectRuns(li, baseStyle, block.Runs, ct);

            var text = JoinRunText(block.Runs);
            box.Height = ReadNumber(li, "data-office-height") ?? LengthPx(style, "height", CanvasHeightPx)
                         ?? EstimateTextHeight(text, box.Width, fontPx);
            CommitFlow(flow, box);

            if (block.Runs.Count > 0)
            {
                slide.Elements.Add(new ElementModel { Kind = ElementKind.Text, Box = box, Text = block });
            }
        }
    }

    private void AddImage(
        HtmlNode node, SlideModel slide, FlowCursor flow, DeckModel deck,
        string projectRoot, string outDir, int slideNo, Action<string> warn)
    {
        var src = node.GetAttributeValue("src", string.Empty);
        var image = LoadImage(src, projectRoot, outDir, warn, slideNo);
        if (image is null) return;

        deck.ImageBytes += image.Bytes.Length;

        var style = ParseStyle(node);
        var explicitW = LengthPx(style, "width", CanvasWidthPx);
        var explicitH = LengthPx(style, "height", CanvasHeightPx);

        var scale = 1d;
        if (explicitW.HasValue && explicitH.HasValue)
        {
            scale = Math.Min(explicitW.Value / image.PixelWidth, explicitH.Value / image.PixelHeight);
        }
        else if (explicitW.HasValue)
        {
            scale = explicitW.Value / image.PixelWidth;
        }
        else if (explicitH.HasValue)
        {
            scale = explicitH.Value / image.PixelHeight;
        }
        else
        {
            scale = Math.Min(1d, ContentWidthPx / image.PixelWidth);
        }

        // 等比缩放，不拉伸；限制在页面内容区内
        var maxW = Math.Min(explicitW ?? ContentWidthPx, ContentWidthPx);
        var maxH = Math.Min(explicitH ?? (CanvasHeightPx - MarginPx * 2), CanvasHeightPx - MarginPx * 2);
        if (image.PixelWidth * scale > maxW) scale = maxW / image.PixelWidth;
        if (image.PixelHeight * scale > maxH) scale = maxH / image.PixelHeight;
        if (scale <= 0) scale = 1d;

        var box = PlaceBox(node, flow, image.PixelWidth * scale, 0, image.PixelHeight * scale);
        box.Width = ReadNumber(node, "data-office-width") ?? Math.Max(1, image.PixelWidth * scale);
        box.Height = ReadNumber(node, "data-office-height") ?? Math.Max(1, image.PixelHeight * scale);
        CommitFlow(flow, box);

        slide.Elements.Add(new ElementModel { Kind = ElementKind.Image, Box = box, Image = image });
    }

    private void AddTable(HtmlNode table, SlideModel slide, FlowCursor flow)
    {
        var rows = table.SelectNodes(".//tr")?.ToList() ?? new List<HtmlNode>();
        if (rows.Count == 0) return;

        var rowCells = rows
            .Select(tr => tr.ChildNodes
                .Where(c => c.NodeType == HtmlNodeType.Element
                            && (string.Equals(c.Name, "td", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(c.Name, "th", StringComparison.OrdinalIgnoreCase)))
                .ToList())
            .ToList();
        var columns = rowCells.Max(r => r.Count);
        if (columns == 0) return;

        var box = PlaceBox(table, flow, ContentWidthPx, 0, null);
        box.Width = Math.Min(box.Width, ContentWidthPx);
        if (box.Width < 120) box.Width = 120;

        var rowHeight = 26d;
        var model = new TableModel
        {
            ColumnWidthsPx = Enumerable.Repeat(box.Width / columns, columns).ToList(),
            RowHeightsPx = Enumerable.Repeat(rowHeight, rows.Count).ToList(),
        };

        for (var r = 0; r < rowCells.Count; r++)
        {
            var cells = new List<TableCellModel>();
            for (var c = 0; c < columns; c++)
            {
                var htmlCell = c < rowCells[r].Count ? rowCells[r][c] : null;
                var text = htmlCell is null ? string.Empty : NormalizeText(GetAllText(htmlCell));
                cells.Add(new TableCellModel
                {
                    Text = text,
                    Header = r == 0 || (htmlCell is not null && string.Equals(htmlCell.Name, "th", StringComparison.OrdinalIgnoreCase)),
                });
            }
            model.Rows.Add(cells);
        }

        box.Height = rows.Count * rowHeight;
        CommitFlow(flow, box);
        slide.Elements.Add(new ElementModel { Kind = ElementKind.Table, Box = box, Table = model });
    }

    private void AddShapeDiv(HtmlNode node, SlideModel slide, FlowCursor flow, CancellationToken ct)
    {
        var style = ParseStyle(node);
        var hvPreset = node.GetAttributeValue("data-hv-shape", null);
        var fill = NormalizeHex(node.GetAttributeValue("data-hv-fill", null)) ?? GetBackgroundColor(style);
        var line = NormalizeHex(node.GetAttributeValue("data-hv-stroke", null));
        if (string.IsNullOrWhiteSpace(line)) line = GetBorderColor(style);
        var lineWidth = ReadNumber(node, "data-hv-stroke-width") ?? 0;

        var width = LengthPx(style, "width", CanvasWidthPx) ?? 300d;
        var height = ReadNumber(node, "data-office-height") ?? LengthPx(style, "height", CanvasHeightPx);
        var minHeight = LengthPx(style, "min-height", CanvasHeightPx);

        var box = PlaceBox(node, flow, width, 0, height);
        box.Width = Math.Max(4, box.Width);

        var fontPx = GetFontSizePx(style, 18d);
        var block = new TextBlockModel
        {
            FontSizePx = fontPx,
            Alignment = GetAlignment(style, node),
        };
        ApplyLineSpacing(block, style);
        var baseStyle = new RunStyle
        {
            Bold = IsBold(style),
            Italic = IsItalic(style),
            Underline = IsUnderline(style),
            Color = GetColor(style) ?? ContrastColor(fill),
            FontSizePx = fontPx,
            FontFamily = style.GetValueOrDefault("font-family")?.Split(',')[0].Trim().Trim('\"', '\''),
        };
        CollectRuns(node, baseStyle, block.Runs, ct);

        var text = JoinRunText(block.Runs);
        box.Height = height
                     ?? minHeight
                     ?? Math.Max(46, EstimateTextHeight(text, box.Width, fontPx));
        CommitFlow(flow, box);

        var radius = ParseRadius(style, box.Width, box.Height);
        var preset = hvPreset is not null
            ? (hvPreset == "line" ? "rect" : hvPreset)
            : (radius >= Math.Min(box.Width, box.Height) / 2d - 0.5
                ? "ellipse"
                : radius > 0
                    ? "roundRect"
                    : "rect");

        slide.Elements.Add(new ElementModel
        {
            Kind = ElementKind.Shape,
            Box = box,
            Shape = new ShapeModel
            {
                Preset = preset,
                FillColor = fill,
                LineColor = line,
                RadiusPx = radius,
                LineWidthPx = lineWidth,
                Text = block.Runs.Count == 0 ? null : block,
            },
        });
    }

    private static bool IsChartDiv(HtmlNode node)
        => HasClass(node, "hv-chart") || node.GetAttributeValue("data-chart", null) is not null;

    /// <summary>把编辑器里的图表 JSON 转成原生图表元素；数据不完整时返回 false 走图片回退。</summary>
    private bool TryAddChartDiv(HtmlNode node, SlideModel slide, FlowCursor flow)
    {
        var raw = node.GetAttributeValue("data-chart", null);
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var model = new ChartModel();
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            model.Type = root.TryGetProperty("type", out var t) ? (t.GetString() ?? "bar") : "bar";
            model.Title = root.TryGetProperty("title", out var ti) ? ti.GetString() : null;
            model.Palette = root.TryGetProperty("palette", out var pal) ? pal.GetString() : null;
            model.ThemeColor = root.TryGetProperty("theme", out var th) ? th.GetString() : null;
            model.ShowLegend = !root.TryGetProperty("showLegend", out var lg)
                               || lg.ValueKind != JsonValueKind.False;
            model.ShowValues = !root.TryGetProperty("showValues", out var sv)
                               || sv.ValueKind != JsonValueKind.False;

            if (root.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in labels.EnumerateArray())
                    model.Labels.Add(item.ToString());
            }

            if (root.TryGetProperty("series", out var series) && series.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in series.EnumerateArray())
                {
                    var sm = new ChartSeriesModel
                    {
                        Name = s.TryGetProperty("name", out var nm) ? (nm.GetString() ?? string.Empty) : string.Empty,
                    };
                    if (s.TryGetProperty("values", out var vals) && vals.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var v in vals.EnumerateArray())
                            sm.Values.Add(v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0);
                    }
                    model.Series.Add(sm);
                }
            }
        }
        catch (JsonException ex)
        {
            _logger.Warning(ex, "图表数据解析失败，已回退为图片导出");
            return false;
        }

        if (model.Series.Count == 0 || model.Labels.Count == 0) return false;

        var style = ParseStyle(node);
        var chartImage = node.SelectSingleNode(".//img");
        var width = LengthPx(style, "width", CanvasWidthPx)
                    ?? ReadNumber(chartImage, "data-office-width")
                    ?? 560;
        var height = ReadNumber(node, "data-office-height")
                     ?? ReadNumber(chartImage, "data-office-height")
                     ?? LengthPx(style, "height", CanvasHeightPx)
                     ?? Math.Round(width * 9 / 16);
        var box = PlaceBox(node, flow, width, 0, Math.Max(80, height));
        box.Width = Math.Max(120, box.Width);
        box.Height = Math.Max(80, box.Height);
        CommitFlow(flow, box);

        slide.Elements.Add(new ElementModel { Kind = ElementKind.Chart, Box = box, Chart = model });
        return true;
    }

    private void AddLine(HtmlNode node, SlideModel slide, FlowCursor flow, string color)
    {
        var box = PlaceBox(node, flow, ContentWidthPx, 0, 1);
        box.Height = 1;
        CommitFlow(flow, box);

        slide.Elements.Add(new ElementModel
        {
            Kind = ElementKind.Shape,
            Box = box,
            Shape = new ShapeModel { Preset = "line", LineColor = color, FillColor = null },
        });
    }

    private bool TryAddSvgLine(HtmlNode svg, SlideModel slide, FlowCursor flow)
    {
        var line = svg.Descendants().FirstOrDefault(n =>
            string.Equals(n.Name, "line", StringComparison.OrdinalIgnoreCase));
        if (line is null) return false;

        var style = ParseStyle(svg);
        var width = LengthPx(style, "width", CanvasWidthPx) ?? 1d;
        var height = LengthPx(style, "height", CanvasHeightPx) ?? 1d;
        var box = PlaceBox(svg, flow, width, 0, height);
        box.Width = Math.Max(1, box.Width);
        box.Height = Math.Max(1, box.Height);
        CommitFlow(flow, box);

        var color = TryParseColor(line.GetAttributeValue("stroke", string.Empty));
        slide.Elements.Add(new ElementModel
        {
            Kind = ElementKind.Shape,
            Box = box,
            Shape = new ShapeModel { Preset = "line", LineColor = color ?? "0B6C7C", FillColor = null },
        });
        return true;
    }

    // ==================== 元素文本 / 内联样式 ====================

    private void CollectRuns(HtmlNode node, RunStyle style, List<RunModel> runs, CancellationToken ct)
    {
        foreach (var child in node.ChildNodes)
        {
            ct.ThrowIfCancellationRequested();

            if (child.NodeType == HtmlNodeType.Text)
            {
                var raw = NormalizeText(child.InnerText);
                if (raw.Length == 0) continue;
                if (string.IsNullOrWhiteSpace(raw))
                {
                    var prev = runs.LastOrDefault();
                    if (prev is not null && !prev.Break && !prev.Text.EndsWith(' '))
                    {
                        runs.Add(new RunModel
                        {
                            Text = " ",
                            Bold = style.Bold,
                            Italic = style.Italic,
                            Underline = style.Underline,
                            Color = style.Color,
                            FontSizePx = style.FontSizePx,
                            FontFamily = style.FontFamily,
                        });
                    }
                    continue;
                }
                runs.Add(new RunModel
                {
                    Text = raw,
                    Bold = style.Bold,
                    Italic = style.Italic,
                    Underline = style.Underline,
                    Color = style.Color,
                    FontSizePx = style.FontSizePx,
                            FontFamily = style.FontFamily,
                });
                continue;
            }

            if (child.NodeType != HtmlNodeType.Element) continue;
            var name = child.Name.ToLowerInvariant();
            if (name is "script" or "style" or "template" or "noscript") continue;
            if (IsEditorChrome(child)) continue;

            if (name == "br")
            {
                runs.Add(new RunModel { Break = true, FontSizePx = style.FontSizePx });
                continue;
            }

            var next = style.Clone();
            switch (name)
            {
                case "b":
                case "strong":
                    next.Bold = true;
                    break;
                case "i":
                case "em":
                    next.Italic = true;
                    break;
                case "u":
                case "ins":
                    next.Underline = true;
                    break;
            }

            ApplyInlineStyle(next, child);
            if (name == "font")
            {
                var color = TryParseColor(child.GetAttributeValue("color", string.Empty));
                if (color is not null) next.Color = color;
            }

            if (name is "p" or "div" or "li" && runs.Count > 0 && !runs[^1].Break)
                runs.Add(new RunModel { Break = true, FontSizePx = next.FontSizePx });
            CollectRuns(child, next, runs, ct);
        }
    }

    private static RunStyle ApplyInlineStyle(RunStyle style, HtmlNode node)
    {
        var dict = ParseStyle(node);
        if (dict.Count == 0) return style;

        var color = GetColor(dict);
        if (color is not null) style.Color = color;

        var fontPx = GetFontSizePx(dict, style.FontSizePx);
        style.FontSizePx = fontPx;
        if (dict.TryGetValue("font-family", out var family)) style.FontFamily = family.Split(',')[0].Trim().Trim('\"', '\'');

        if (IsBold(dict)) style.Bold = true;
        if (IsItalic(dict)) style.Italic = true;
        if (IsUnderline(dict)) style.Underline = true;

        return style;
    }

    private static Dictionary<string, string> ParseStyle(HtmlNode node)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var raw = node.GetAttributeValue("style", string.Empty);
        if (string.IsNullOrWhiteSpace(raw)) return result;

        foreach (var part in raw.Split(';'))
        {
            var idx = part.IndexOf(':');
            if (idx <= 0) continue;
            var key = part[..idx].Trim().ToLowerInvariant();
            var value = part[(idx + 1)..].Trim();
            const string important = "!important";
            if (value.EndsWith(important, StringComparison.OrdinalIgnoreCase))
            {
                value = value[..^important.Length].Trim();
            }
            if (key.Length > 0 && value.Length > 0) result[key] = value;
        }
        return result;
    }

    private static double GetFontSizePx(Dictionary<string, string> style, double fallback)
    {
        if (!style.TryGetValue("font-size", out var raw)) return fallback;
        return TryLengthPx(raw, 16d, out var px) ? Math.Clamp(px, 4d, 400d) : fallback;
    }

    private static bool IsBold(Dictionary<string, string> style)
    {
        if (!style.TryGetValue("font-weight", out var raw)) return false;
        var v = raw.Trim().ToLowerInvariant();
        if (v is "bold" or "bolder") return true;
        return int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var weight) && weight >= 600;
    }

    private static bool IsItalic(Dictionary<string, string> style)
        => style.TryGetValue("font-style", out var raw)
           && (raw.Contains("italic", StringComparison.OrdinalIgnoreCase)
               || raw.Contains("oblique", StringComparison.OrdinalIgnoreCase));

    private static bool IsUnderline(Dictionary<string, string> style)
        => style.TryGetValue("text-decoration", out var raw)
           && raw.Contains("underline", StringComparison.OrdinalIgnoreCase);

    private static string? GetColor(Dictionary<string, string> style)
        => style.TryGetValue("color", out var raw) ? TryParseColor(raw) : null;

    private static string? GetBackgroundColor(Dictionary<string, string> style)
    {
        if (style.TryGetValue("background-color", out var bg)) return TryParseColor(bg);
        if (style.TryGetValue("background", out var shorthand))
        {
            if (shorthand.Contains("gradient", StringComparison.OrdinalIgnoreCase)
                || shorthand.Contains("url(", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            return TryParseColor(shorthand);
        }
        return null;
    }

    private static string? GetBorderColor(Dictionary<string, string> style)
    {
        if (style.TryGetValue("border-color", out var direct)) return TryParseColor(direct);
        if (!style.TryGetValue("border", out var shorthand)) return null;

        foreach (var token in shorthand.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.StartsWith('#') || token.StartsWith("rgb", StringComparison.OrdinalIgnoreCase))
            {
                var parsed = TryParseColor(token);
                if (parsed is not null) return parsed;
            }
        }
        return null;
    }

    private static double ParseRadius(Dictionary<string, string> style, double width, double height)
    {
        if (!style.TryGetValue("border-radius", out var raw)) return 0;
        var token = raw.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (token is null) return 0;

        if (token.EndsWith('%'))
        {
            var num = token[..^1];
            return double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out var pct)
                ? pct / 100d * Math.Min(width, height)
                : 0;
        }

        return TryLengthPx(token, Math.Min(width, height), out var px) ? Math.Max(0, px) : 0;
    }

    private static TextAlign GetAlignment(Dictionary<string, string> style, HtmlNode node)
    {
        var raw = style.TryGetValue("text-align", out var value)
            ? value
            : node.GetAttributeValue("align", string.Empty);
        if (string.IsNullOrWhiteSpace(raw))
        {
            foreach (var ancestor in node.Ancestors())
            {
                var aStyle = ParseStyle(ancestor);
                if (aStyle.TryGetValue("text-align", out var inherited))
                {
                    raw = inherited;
                    break;
                }
            }
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "center" => TextAlign.Center,
            "right" or "end" => TextAlign.Right,
            _ => TextAlign.Left,
        };
    }

    // ==================== 几何 / 图片 ====================

    private static BoxModel PlaceBox(HtmlNode? node, FlowCursor flow, double defaultWidth, double indent, double? fallbackHeight)
    {
        var style = node is null ? new Dictionary<string, string>() : ParseStyle(node);
        var left = ReadNumber(node, "data-office-x") ?? LengthPx(style, "left", CanvasWidthPx);
        var top = ReadNumber(node, "data-office-y") ?? LengthPx(style, "top", CanvasHeightPx);
        var width = ReadNumber(node, "data-office-width") ?? LengthPx(style, "width", CanvasWidthPx);
        var height = ReadNumber(node, "data-office-height") ?? LengthPx(style, "height", CanvasHeightPx);

        var box = new BoxModel
        {
            X = Math.Max(0, left ?? (MarginPx + indent)),
            Y = Math.Max(0, top ?? flow.Bottom),
            Width = Math.Max(1, width ?? defaultWidth),
            Height = Math.Max(1, height ?? fallbackHeight ?? 24),
            RotationDegrees = ReadRotation(node),
        };
        // 已测量坐标来自真实设计页，不再按默认 960px 二次裁切宽屏/竖屏或导入尺寸。
        if (node?.Attributes["data-office-width"] is null)
        {
            var pageNode = node?.Ancestors("section").FirstOrDefault(n => HasClass(n, "slide"));
            var pageWidth = ReadNumber(pageNode, "data-hv-width") ?? CanvasWidthPx;
            box.Width = Math.Min(box.Width, Math.Max(1, pageWidth - box.X));
        }
        return box;
    }

    /// <summary>统一颜色写法为 6 位大写十六进制（去掉 #）。</summary>
    private static string? NormalizeHex(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var hex = value.Trim().TrimStart('#').ToUpperInvariant();
        return hex.Length == 6 && hex.All(Uri.IsHexDigit) ? hex : null;
    }

    private static double? ReadNumber(HtmlNode? node, string attribute)
    {
        return double.TryParse(node?.GetAttributeValue(attribute, ""), NumberStyles.Float, CultureInfo.InvariantCulture,
            out var value) && double.IsFinite(value) && value >= 0 ? value : null;
    }

    /// <summary>读取编辑器写入的旋转角度（度，可为负）。</summary>
    private static int ReadRotation(HtmlNode? node)
    {
        var raw = node?.GetAttributeValue("data-hv-rot", null);
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
               && double.IsFinite(value)
            ? (int)Math.Round(value)
            : 0;
    }

    private static Int32Value? RotationOf(BoxModel box)
    {
        if (box.RotationDegrees == 0) return null;
        var deg = ((box.RotationDegrees % 360) + 360) % 360;
        return new Int32Value(deg * 60000);
    }

    private static void CommitFlow(FlowCursor flow, BoxModel box)
    {
        flow.Bottom = Math.Max(flow.Bottom, box.Y + box.Height + 10);
    }

    private static double? LengthPx(Dictionary<string, string> style, string key, double reference)
    {
        if (!style.TryGetValue(key, out var raw)) return null;
        if (string.Equals(raw.Trim(), "auto", StringComparison.OrdinalIgnoreCase)) return null;
        return TryLengthPx(raw, reference, out var px) ? Math.Max(0, px) : null;
    }

    private static bool TryLengthPx(string raw, double reference, out double px)
    {
        px = 0;
        var text = raw.Trim();
        if (text.Length == 0) return false;

        double factor = 1d;
        string number;
        if (text.EndsWith("px", StringComparison.OrdinalIgnoreCase))
        {
            number = text[..^2];
        }
        else if (text.EndsWith("pt", StringComparison.OrdinalIgnoreCase))
        {
            number = text[..^2];
            factor = 96d / 72d;
        }
        else if (text.EndsWith("rem", StringComparison.OrdinalIgnoreCase))
        {
            number = text[..^3];
            factor = 16d;
        }
        else if (text.EndsWith("em", StringComparison.OrdinalIgnoreCase))
        {
            number = text[..^2];
            factor = 16d;
        }
        else if (text.EndsWith("%", StringComparison.Ordinal))
        {
            number = text[..^1];
            factor = reference / 100d;
        }
        else
        {
            number = text;
        }

        if (!double.TryParse(number.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            return false;
        }
        px = value * factor;
        return true;
    }

    private ImageModel? LoadImage(
        string src, string projectRoot, string outDir, Action<string> warn, int slideNo)
    {
        if (string.IsNullOrWhiteSpace(src))
        {
            warn($"第 {slideNo} 页存在空图片地址，已跳过");
            return null;
        }

        byte[]? bytes = null;
        try
        {
            if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var comma = src.IndexOf(',');
                if (comma < 0)
                {
                    warn($"第 {slideNo} 页 Base64 图片格式无效，已跳过");
                    return null;
                }
                var meta = src[5..comma];
                var payload = src[(comma + 1)..];
                if (meta.Contains("svg", StringComparison.OrdinalIgnoreCase))
                {
                    warn($"第 {slideNo} 页 SVG 图片不支持导出，已跳过");
                    return null;
                }
                if (!meta.Contains("base64", StringComparison.OrdinalIgnoreCase))
                {
                    warn($"第 {slideNo} 页 Base64 图片不是 base64 编码，已跳过");
                    return null;
                }
                bytes = Convert.FromBase64String(payload.Trim());
            }
            else
            {
                var path = ResolveImagePath(src, projectRoot, outDir);
                if (path is null || !File.Exists(path))
                {
                    warn($"第 {slideNo} 页图片未找到，已跳过：{src}");
                    return null;
                }
                bytes = File.ReadAllBytes(path);
            }
        }
        catch (Exception ex)
        {
            warn($"第 {slideNo} 页图片读取失败，已跳过：{src}（{ex.Message}）");
            return null;
        }

        if (bytes.Length == 0)
        {
            warn($"第 {slideNo} 页图片内容为空，已跳过：{src}");
            return null;
        }

        if (!IsSupportedImage(bytes, src))
        {
            warn($"第 {slideNo} 页图片格式不支持（仅支持 PNG/JPEG/GIF/BMP/TIFF），已跳过：{src}");
            return null;
        }

        if (!TryReadImageSize(bytes, out var width, out var height) || width <= 0 || height <= 0)
        {
            width = 480;
            height = 270;
            warn($"第 {slideNo} 页无法识别图片尺寸，已按 480×270 等比缩放：{src}");
        }

        var fileName = src.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            ? "image"
            : Path.GetFileName(src.Split('?')[0]);

        return new ImageModel
        {
            Bytes = bytes,
            FileName = fileName,
            PixelWidth = width,
            PixelHeight = height,
        };
    }

    private static string? ResolveImagePath(string src, string projectRoot, string outDir)
    {
        var raw = src.Trim();
        if (raw.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            try { return new Uri(raw).LocalPath; }
            catch { return null; }
        }

        raw = WebUtility.UrlDecode(raw.Split('#')[0].Split('?')[0]);
        if (raw.Length == 0) return null;
        if (Path.IsPathRooted(raw)) return raw;

        var root = !string.IsNullOrWhiteSpace(projectRoot) && Directory.Exists(projectRoot)
            ? projectRoot
            : outDir;
        if (string.IsNullOrWhiteSpace(root)) return null;

        raw = raw.TrimStart('/', '\\');
        return Path.GetFullPath(Path.Combine(root, raw.Replace('/', Path.DirectorySeparatorChar)));
    }

    /// <summary>仅接受 PowerPoint 原生支持的位图格式；WebP/SVG 等写入后会损坏，直接跳过。</summary>
    private static bool IsSupportedImage(byte[] b, string src)
    {
        if (b.Length >= 4 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return true; // PNG
        if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xD8) return true; // JPEG
        if (b.Length >= 3 && b[0] == 0x47 && b[1] == 0x49 && b[2] == 0x46) return true; // GIF
        if (b.Length >= 2 && b[0] == 0x42 && b[1] == 0x4D) return true; // BMP
        if (b.Length >= 4 && b[0] == 0x49 && b[1] == 0x49 && b[2] == 0x2A && b[3] == 0x00) return true; // TIFF LE
        if (b.Length >= 4 && b[0] == 0x4D && b[1] == 0x4D && b[2] == 0x00 && b[3] == 0x2A) return true; // TIFF BE

        // 兜底按扩展名判断（部分文件头无法识别但扩展名可信）
        var ext = Path.GetExtension(src.Split('?')[0]).ToLowerInvariant();
        return ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".tif" or ".tiff";
    }

    /// <summary>从文件头读取 PNG/JPEG/GIF/BMP 的像素尺寸（不依赖 System.Drawing）。</summary>
    private static bool TryReadImageSize(byte[] b, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (b.Length < 10) return false;

        if (b.Length >= 24 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47)
        {
            width = ReadInt32BE(b, 16);
            height = ReadInt32BE(b, 20);
            return width > 0 && height > 0;
        }

        if (b[0] == 0x47 && b[1] == 0x49 && b[2] == 0x46)
        {
            width = b[6] | (b[7] << 8);
            height = b[8] | (b[9] << 8);
            return width > 0 && height > 0;
        }

        if (b[0] == 0x42 && b[1] == 0x4D && b.Length >= 26)
        {
            width = Math.Abs(BitConverter.ToInt32(b, 18));
            height = Math.Abs(BitConverter.ToInt32(b, 22));
            return width > 0 && height > 0;
        }

        if (b[0] == 0xFF && b[1] == 0xD8)
        {
            var offset = 2;
            while (offset + 9 < b.Length)
            {
                if (b[offset] != 0xFF)
                {
                    offset++;
                    continue;
                }
                var marker = b[offset + 1];
                offset += 2;
                if (marker == 0xD8 || marker == 0xD9) continue;
                if (offset + 2 > b.Length) break;
                var length = (b[offset] << 8) | b[offset + 1];
                if (length < 2 || offset + length > b.Length) break;

                var isSof = marker >= 0xC0 && marker <= 0xCF
                            && marker != 0xC4 && marker != 0xC8 && marker != 0xCC;
                if (isSof)
                {
                    height = (b[offset + 3] << 8) | b[offset + 4];
                    width = (b[offset + 5] << 8) | b[offset + 6];
                    return width > 0 && height > 0;
                }
                offset += length;
            }
        }

        return false;
    }

    private static int ReadInt32BE(byte[] b, int offset)
        => (b[offset] << 24) | (b[offset + 1] << 16) | (b[offset + 2] << 8) | b[offset + 3];

    // ==================== 文本辅助 ====================

    private static string NormalizeText(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        var text = WebUtility.HtmlDecode(raw).Replace('\u00A0', ' ');
        return WhitespaceRegex.Replace(text, " ");
    }

    private static string GetAllText(HtmlNode node)
    {
        var builder = new System.Text.StringBuilder();
        void Walk(HtmlNode current)
        {
            foreach (var child in current.ChildNodes)
            {
                if (child.NodeType == HtmlNodeType.Text) builder.Append(child.InnerText);
                else if (child.NodeType == HtmlNodeType.Element)
                {
                    if (string.Equals(child.Name, "br", StringComparison.OrdinalIgnoreCase)) builder.Append(' ');
                    else Walk(child);
                }
            }
        }
        Walk(node);
        return builder.ToString();
    }

    private static string JoinRunText(List<RunModel> runs)
    {
        var builder = new System.Text.StringBuilder();
        foreach (var run in runs)
        {
            builder.Append(run.Break ? "\n" : run.Text);
        }
        return builder.ToString().Trim();
    }

    private static double EstimateTextHeight(string text, double widthPx, double fontPx)
    {
        if (string.IsNullOrEmpty(text)) return Math.Max(fontPx * 1.5, 22);
        var perLine = Math.Max(1, (int)Math.Floor(widthPx / Math.Max(6, fontPx)));
        var lines = 0;
        foreach (var paragraph in text.Split('\n'))
        {
            var length = Math.Max(1, paragraph.Length);
            lines += Math.Max(1, (int)Math.Ceiling(length / (double)perLine));
        }
        return Math.Max(fontPx * 1.5, lines * fontPx * 1.55 + 8);
    }

    private static string ContrastColor(string? fill)
    {
        if (fill is null || fill.Length != 6) return "111418";
        var r = int.Parse(fill[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var g = int.Parse(fill[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var b = int.Parse(fill[4..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var luminance = (r * 299 + g * 587 + b * 114) / 1000;
        return luminance < 140 ? "FFFFFF" : "111418";
    }

    private static string? TryParseColor(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var value = raw.Trim().ToLowerInvariant();
        if (value is "transparent" or "none" or "inherit" or "initial" or "currentcolor") return null;

        if (value.StartsWith('#'))
        {
            var hex = value[1..];
            if (hex.Length == 3) hex = $"{hex[0]}{hex[0]}{hex[1]}{hex[1]}{hex[2]}{hex[2]}";
            if (hex.Length == 8) hex = hex[..6];
            if (hex.Length == 6 && hex.All(Uri.IsHexDigit)) return hex.ToUpperInvariant();
            return null;
        }

        if (value.StartsWith("rgb", StringComparison.Ordinal))
        {
            var start = value.IndexOf('(');
            var end = value.IndexOf(')');
            if (start < 0 || end <= start) return null;
            var parts = value[(start + 1)..end].Split(',');
            if (parts.Length < 3) return null;
            var rgb = new int[3];
            for (var i = 0; i < 3; i++)
            {
                var part = parts[i].Trim();
                if (part.EndsWith('%'))
                {
                    if (!double.TryParse(part[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var pct)) return null;
                    rgb[i] = (int)Math.Round(Math.Clamp(pct, 0, 100) * 2.55);
                }
                else
                {
                    if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) return null;
                    rgb[i] = (int)Math.Round(Math.Clamp(number, 0, 255));
                }
            }
            return $"{rgb[0]:X2}{rgb[1]:X2}{rgb[2]:X2}";
        }

        return value switch
        {
            "black" => "000000",
            "white" => "FFFFFF",
            "red" => "FF0000",
            "green" => "008000",
            "blue" => "0000FF",
            "gray" or "grey" => "808080",
            "silver" => "C0C0C0",
            "yellow" => "FFFF00",
            "orange" => "FFA500",
            _ => null,
        };
    }

    private static bool HasClass(HtmlNode node, string className)
    {
        var raw = node.GetAttributeValue("class", string.Empty);
        return raw.Split(new[] { ' ', '\t', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Any(c => string.Equals(c, className, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsEditorChrome(HtmlNode node)
    {
        var raw = node.GetAttributeValue("class", string.Empty);
        return raw.Contains("hvx-tb-handle", StringComparison.OrdinalIgnoreCase)
               || raw.Contains("hvx-edit-chrome", StringComparison.OrdinalIgnoreCase)
               || raw.Contains("hvx-page-number", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsShapeDiv(HtmlNode node)
    {
        var style = ParseStyle(node);
        return HasClass(node, "hvx-textbox") || HasClass(node, "hv-shape")
               || !node.Descendants().Any(n => n.Name is "img" or "table")
               && (GetBackgroundColor(style) is not null || ParseRadius(style, 100, 100) > 0);
    }

    // ==================== PPTX 生成 ====================

    private void GeneratePptx(DeckModel deck, string outPath, CancellationToken ct)
    {
        using var document = PresentationDocument.Create(outPath, PresentationDocumentType.Presentation);

        var presentationPart = document.AddPresentationPart();
        var presentation = new P.Presentation();
        presentation.SlideMasterIdList = new P.SlideMasterIdList();
        presentation.SlideIdList = new P.SlideIdList();
        presentation.SlideSize = new P.SlideSize { Cx = (int)Px(deck.Width), Cy = (int)Px(deck.Height) };
        presentation.NotesSize = new P.NotesSize { Cx = 6858000, Cy = 9144000 };
        presentationPart.Presentation = presentation;

        // 最小母版 + 空白版式 + 主题（保证 PowerPoint/WPS 能正常打开）
        var masterPart = presentationPart.AddNewPart<SlideMasterPart>();
        var master = new P.SlideMaster
        {
            CommonSlideData = new P.CommonSlideData(CreateShapeTree()),
            ColorMap = new P.ColorMap
            {
                Background1 = A.ColorSchemeIndexValues.Light1,
                Text1 = A.ColorSchemeIndexValues.Dark1,
                Background2 = A.ColorSchemeIndexValues.Light2,
                Text2 = A.ColorSchemeIndexValues.Dark2,
                Accent1 = A.ColorSchemeIndexValues.Accent1,
                Accent2 = A.ColorSchemeIndexValues.Accent2,
                Accent3 = A.ColorSchemeIndexValues.Accent3,
                Accent4 = A.ColorSchemeIndexValues.Accent4,
                Accent5 = A.ColorSchemeIndexValues.Accent5,
                Accent6 = A.ColorSchemeIndexValues.Accent6,
                Hyperlink = A.ColorSchemeIndexValues.Hyperlink,
                FollowedHyperlink = A.ColorSchemeIndexValues.FollowedHyperlink,
            },
            SlideLayoutIdList = new P.SlideLayoutIdList(),
        };
        masterPart.SlideMaster = master;

        var themePart = masterPart.AddNewPart<ThemePart>();
        themePart.Theme = new A.Theme(ThemeXml);

        var layoutPart = masterPart.AddNewPart<SlideLayoutPart>();
        var layout = new P.SlideLayout
        {
            Type = P.SlideLayoutValues.Blank,
            Preserve = true,
            CommonSlideData = new P.CommonSlideData(CreateShapeTree()),
            ColorMapOverride = new P.ColorMapOverride(new A.MasterColorMapping()),
        };
        layoutPart.SlideLayout = layout;
        layoutPart.AddPart(masterPart);

        var masterRid = presentationPart.GetIdOfPart(masterPart);
        presentation.SlideMasterIdList.Append(new P.SlideMasterId
        {
            Id = 2147483648U,
            RelationshipId = masterRid,
        });
        master.SlideLayoutIdList.Append(new P.SlideLayoutId
        {
            Id = 2147483649U,
            RelationshipId = masterPart.GetIdOfPart(layoutPart),
        });

        uint slideId = 256;
        foreach (var slideModel in deck.Slides)
        {
            ct.ThrowIfCancellationRequested();

            var slidePart = presentationPart.AddNewPart<SlidePart>();
            var tree = CreateShapeTree();
            var common = new P.CommonSlideData();
            if (slideModel.Background is not null)
                common.Append(new P.Background(new P.BackgroundProperties(
                    new A.SolidFill(new A.RgbColorModelHex { Val = slideModel.Background }), new A.EffectList())));
            common.Append(tree);
            slidePart.Slide = new P.Slide(common);
            slidePart.AddPart(layoutPart);

            var shapeId = 2U;
            foreach (var element in slideModel.Elements)
            {
                ct.ThrowIfCancellationRequested();
                var openXml = BuildElement(element, slidePart, ref shapeId);
                if (openXml is not null) tree.AppendChild(openXml);
            }

            presentation.SlideIdList.Append(new P.SlideId
            {
                Id = slideId++,
                RelationshipId = presentationPart.GetIdOfPart(slidePart),
            });
        }
    }

    private static P.ShapeTree CreateShapeTree()
    {
        return new P.ShapeTree(
            new P.NonVisualGroupShapeProperties(
                new P.NonVisualDrawingProperties { Id = 1U, Name = string.Empty },
                new P.NonVisualGroupShapeDrawingProperties(),
                new P.ApplicationNonVisualDrawingProperties()),
            new P.GroupShapeProperties(
                new A.TransformGroup(
                    new A.Offset { X = 0, Y = 0 },
                    new A.Extents { Cx = 0, Cy = 0 },
                    new A.ChildOffset { X = 0, Y = 0 },
                    new A.ChildExtents { Cx = 0, Cy = 0 })));
    }

    private OpenXmlElement? BuildElement(ElementModel element, SlidePart slidePart, ref uint shapeId)
    {
        var box = element.Box;
        return element.Kind switch
        {
            ElementKind.Text => BuildTextShape(element, box, ref shapeId),
            ElementKind.Shape => BuildShape(element, box, ref shapeId),
            ElementKind.Image => BuildPicture(element, box, slidePart, ref shapeId),
            ElementKind.Table => BuildTable(element, box, ref shapeId),
            ElementKind.Chart => BuildChart(element, box, slidePart, ref shapeId),
            _ => null,
        };
    }

    private static P.Shape BuildTextShape(ElementModel element, BoxModel box, ref uint shapeId)
    {
        var block = element.Text ?? new TextBlockModel();
        var shape = new P.Shape(
            new P.NonVisualShapeProperties(
                new P.NonVisualDrawingProperties { Id = shapeId++, Name = "Text" },
                new P.NonVisualShapeDrawingProperties(new A.ShapeLocks { NoGrouping = true }),
                new P.ApplicationNonVisualDrawingProperties()),
            BuildShapeProperties(box, "rect", null, null, 0),
            BuildTextBody(block));

        return shape;
    }

    private static P.Shape BuildShape(ElementModel element, BoxModel box, ref uint shapeId)
    {
        var model = element.Shape ?? new ShapeModel();
        var shape = new P.Shape(
            new P.NonVisualShapeProperties(
                new P.NonVisualDrawingProperties { Id = shapeId++, Name = model.Preset },
                new P.NonVisualShapeDrawingProperties(new A.ShapeLocks { NoGrouping = true }),
                new P.ApplicationNonVisualDrawingProperties()),
            BuildShapeProperties(box, model.Preset, model.FillColor, model.LineColor, model.RadiusPx,
                model.LineWidthPx),
            BuildTextBody(model.Text));

        return shape;
    }

    private static P.Picture BuildPicture(ElementModel element, BoxModel box, SlidePart slidePart, ref uint shapeId)
    {
        var image = element.Image ?? new ImageModel();
        var partType = GetImagePartType(image.Bytes, image.FileName);
        var imagePart = slidePart.AddImagePart(partType);
        using (var stream = new MemoryStream(image.Bytes, writable: false))
        {
            imagePart.FeedData(stream);
        }

        var relId = slidePart.GetIdOfPart(imagePart);
        return new P.Picture(
            new P.NonVisualPictureProperties(
                new P.NonVisualDrawingProperties
                {
                    Id = shapeId++,
                    Name = string.IsNullOrWhiteSpace(image.FileName) ? "Image" : image.FileName,
                },
                new P.NonVisualPictureDrawingProperties(new A.PictureLocks { NoChangeAspect = true }),
                new P.ApplicationNonVisualDrawingProperties()),
            new P.BlipFill(
                new A.Blip { Embed = relId },
                new A.Stretch(new A.FillRectangle())),
            new P.ShapeProperties(
                new A.Transform2D(
                    new A.Offset { X = Px(box.X), Y = Px(box.Y) },
                    new A.Extents { Cx = Px(box.Width), Cy = Px(box.Height) })
                {
                    Rotation = RotationOf(box),
                },
                new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle }));
    }

    private static P.GraphicFrame BuildTable(ElementModel element, BoxModel box, ref uint shapeId)
    {
        var model = element.Table ?? new TableModel();
        var table = new A.Table(
            new A.TableProperties { FirstRow = true, BandRow = false },
            new A.TableGrid(model.ColumnWidthsPx.Select(w => new A.GridColumn { Width = Px(w) })));

        for (var r = 0; r < model.Rows.Count; r++)
        {
            var row = new A.TableRow
            {
                Height = Px(r < model.RowHeightsPx.Count ? model.RowHeightsPx[r] : 26),
            };

            foreach (var cell in model.Rows[r])
            {
                var cellProperties = new A.TableCellProperties();
                if (cell.Header)
                {
                    cellProperties.Append(new A.SolidFill(new A.RgbColorModelHex { Val = "EEF3F7" }));
                }

                var runProperties = new A.RunProperties
                {
                    Language = "zh-CN",
                    FontSize = 1050,
                    Dirty = false,
                };
                if (cell.Header) runProperties.Bold = true;

                var textBody = new A.TextBody(
                    new A.BodyProperties(),
                    new A.ListStyle(),
                    new A.Paragraph(
                        new A.Run(runProperties, new A.Text(cell.Text ?? string.Empty))));

                row.Append(new A.TableCell(textBody, cellProperties));
            }

            table.Append(row);
        }

        return new P.GraphicFrame(
            new P.NonVisualGraphicFrameProperties(
                new P.NonVisualDrawingProperties { Id = shapeId++, Name = "Table" },
                new P.NonVisualGraphicFrameDrawingProperties(new A.GraphicFrameLocks { NoGrouping = true }),
                new P.ApplicationNonVisualDrawingProperties()),
            new P.Transform(
                new A.Offset { X = Px(box.X), Y = Px(box.Y) },
                new A.Extents { Cx = Px(box.Width), Cy = Px(box.Height) }),
            new A.Graphic(
                new A.GraphicData(table) { Uri = TableUri }));
    }

    // ==================== 原生图表 ====================

    private static readonly string[] ChartDefaultColors =
    {
        "2E86DE", "00C8E0", "27AE60", "E67E22", "8E44AD", "E74C3C", "F1C40F", "34495E",
    };

    private static string[] ChartColors(ChartModel chart, int count)
    {
        var baseColors = chart.Palette switch
        {
            "warm" => new[] { "E74C3C", "F2603C", "F39C12", "E67E22", "D35400", "C0392B", "F1C40F", "8E44AD" },
            "fresh" => new[] { "27AE60", "16A085", "2ECC71", "1ABC9C", "3498DB", "9B59B6", "F1C40F", "34495E" },
            "mono" => new[] { "2C3E50", "34495E", "5D6D7E", "7F8C8D", "95A5A6", "AEB6BF", "566573", "2C3E50" },
            _ => ChartDefaultColors,
        };
        var pool = new List<string>();
        if (!string.IsNullOrWhiteSpace(chart.ThemeColor))
        {
            var hex = chart.ThemeColor.TrimStart('#').ToUpperInvariant();
            if (hex.Length == 6) pool.Add(hex);
        }
        pool.AddRange(baseColors);

        var result = new string[Math.Max(1, count)];
        for (var i = 0; i < result.Length; i++) result[i] = pool[i % pool.Count];
        return result;
    }

    private static P.GraphicFrame BuildChart(ElementModel element, BoxModel box, SlidePart slidePart, ref uint shapeId)
    {
        var model = element.Chart ?? new ChartModel();
        var chartPart = slidePart.AddNewPart<ChartPart>();
        var chartSpace = new C.ChartSpace();
        var chart = new C.Chart();

        if (!string.IsNullOrWhiteSpace(model.Title))
            chart.Append(BuildChartTitle(model.Title!));

        var colors = ChartColors(model, Math.Max(model.Series.Count, model.Labels.Count));
        var plotArea = new C.PlotArea(new C.Layout());
        const uint catAxisId = 111111111U;
        const uint valAxisId = 222222222U;
        var isPie = model.Type is "pie" or "donut";
        var isLine = model.Type is "line" or "scatter";

        if (isPie)
        {
            var pieSeries = new List<C.PieChartSeries>();
            for (var i = 0; i < model.Series.Count; i++)
            {
                var children = BuildSeriesChildren(model, i, colors[i], pie: true);
                var s = new C.PieChartSeries();
                foreach (var c in children) s.AppendChild(c);
                pieSeries.Add(s);
            }

            if (model.Type == "donut")
            {
                var donut = new C.DoughnutChart(new C.VaryColors { Val = true });
                foreach (var s in pieSeries) donut.Append(s);
                if (model.ShowValues) donut.Append(BuildDataLabels(false));
                donut.Append(new C.FirstSliceAngle { Val = 0 });
                donut.Append(new C.HoleSize { Val = 55 });
                plotArea.Append(donut);
            }
            else
            {
                var pie = new C.PieChart(new C.VaryColors { Val = true });
                foreach (var s in pieSeries) pie.Append(s);
                if (model.ShowValues) pie.Append(BuildDataLabels(false));
                pie.Append(new C.FirstSliceAngle { Val = 0 });
                plotArea.Append(pie);
            }
        }
        else if (isLine)
        {
            var lineChart = new C.LineChart(
                new C.Grouping { Val = C.GroupingValues.Standard },
                new C.VaryColors { Val = false });
            for (var i = 0; i < model.Series.Count; i++)
            {
                var children = BuildSeriesChildren(model, i, colors[i], pie: false);
                var s = new C.LineChartSeries();
                foreach (var c in children) s.AppendChild(c);
                lineChart.Append(s);
            }
            if (model.ShowValues) lineChart.Append(BuildDataLabels(false));
            lineChart.Append(new C.AxisId { Val = catAxisId });
            lineChart.Append(new C.AxisId { Val = valAxisId });
            plotArea.Append(lineChart);
        }
        else
        {
            var barChart = new C.BarChart(
                new C.BarDirection { Val = C.BarDirectionValues.Column },
                new C.BarGrouping { Val = C.BarGroupingValues.Clustered },
                new C.VaryColors { Val = false });
            for (var i = 0; i < model.Series.Count; i++)
            {
                var children = BuildSeriesChildren(model, i, colors[i], pie: false);
                var s = new C.BarChartSeries();
                foreach (var c in children) s.AppendChild(c);
                barChart.Append(s);
            }
            if (model.ShowValues) barChart.Append(BuildDataLabels(false));
            barChart.Append(new C.GapWidth { Val = 150 });
            barChart.Append(new C.AxisId { Val = catAxisId });
            barChart.Append(new C.AxisId { Val = valAxisId });
            plotArea.Append(barChart);
        }

        if (!isPie)
        {
            plotArea.Append(BuildCategoryAxis(catAxisId, valAxisId));
            plotArea.Append(BuildValueAxis(catAxisId, valAxisId));
        }

        chart.Append(plotArea);
        if (model.ShowLegend)
        {
            chart.Append(new C.Legend(
                new C.LegendPosition { Val = isPie ? C.LegendPositionValues.Right : C.LegendPositionValues.Bottom },
                new C.Overlay { Val = false }));
        }
        chart.Append(new C.PlotVisibleOnly { Val = true });
        chartSpace.Append(chart);

        // 内嵌 Excel 数据源：PowerPoint「编辑数据」可直接打开表格。
        var workbook = BuildChartWorkbook(model);
        var embedded = chartPart.AddEmbeddedPackagePart(new PartTypeInfo(
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "xlsx"));
        using (var stream = new MemoryStream(workbook, writable: false))
        {
            embedded.FeedData(stream);
        }
        chartSpace.Append(new C.ExternalData(new C.AutoUpdate { Val = false })
        {
            Id = chartPart.GetIdOfPart(embedded),
        });

        chartPart.ChartSpace = chartSpace;

        var relId = slidePart.GetIdOfPart(chartPart);
        return new P.GraphicFrame(
            new P.NonVisualGraphicFrameProperties(
                new P.NonVisualDrawingProperties
                {
                    Id = shapeId++,
                    Name = string.IsNullOrWhiteSpace(model.Title) ? "Chart" : model.Title,
                },
                new P.NonVisualGraphicFrameDrawingProperties(new A.GraphicFrameLocks { NoGrouping = true }),
                new P.ApplicationNonVisualDrawingProperties()),
            new P.Transform(
                new A.Offset { X = Px(box.X), Y = Px(box.Y) },
                new A.Extents { Cx = Px(box.Width), Cy = Px(box.Height) }),
            new A.Graphic(new A.GraphicData(new C.ChartReference { Id = relId })
            {
                Uri = "http://schemas.openxmlformats.org/drawingml/2006/chart",
            }));
    }

    private static C.Title BuildChartTitle(string text)
    {
        return new C.Title(
            new C.ChartText(
                new C.RichText(
                    new A.BodyProperties(),
                    new A.ListStyle(),
                    new A.Paragraph(
                        new A.ParagraphProperties { Alignment = A.TextAlignmentTypeValues.Center },
                        new A.Run(
                            new A.RunProperties { FontSize = 1400, Bold = true, Language = "zh-CN" },
                            new A.Text(text))))),
            new C.Overlay { Val = false });
    }

    private static C.DataLabels BuildDataLabels(bool percent)
    {
        return new C.DataLabels(
            new C.ShowLegendKey { Val = false },
            new C.ShowValue { Val = !percent },
            new C.ShowCategoryName { Val = false },
            new C.ShowSeriesName { Val = false },
            new C.ShowPercent { Val = percent },
            new C.ShowBubbleSize { Val = false });
    }

    private static List<OpenXmlElement> BuildSeriesChildren(ChartModel model, int index, string color, bool pie)
    {
        var series = model.Series[index];
        var lastRow = model.Labels.Count + 1;
        var column = ColumnName(index + 2);
        var children = new List<OpenXmlElement>
        {
            new C.Index { Val = (uint)index },
            new C.Order { Val = (uint)index },
            new C.SeriesText(new C.StringReference(
                new C.Formula($"Sheet1!${column}$1"),
                new C.StringCache(
                    new C.PointCount { Val = 1 },
                    new C.StringPoint(new C.NumericValue(series.Name)) { Index = 0 }))),
            new C.ShapeProperties(
                new A.SolidFill(new A.RgbColorModelHex { Val = color }),
                new A.Outline(new A.NoFill())),
        };

        if (pie)
        {
            var sliceColors = ChartColors(model, model.Labels.Count);
            for (var p = 0; p < model.Labels.Count; p++)
            {
                children.Add(new C.DataPoint(
                    new C.Index { Val = (uint)p },
                    new C.ShapeProperties(
                        new A.SolidFill(new A.RgbColorModelHex { Val = sliceColors[p % sliceColors.Length] }),
                        new A.Outline(new A.NoFill()))));
            }
        }

        children.Add(new C.CategoryAxisData(new C.StringReference(
            new C.Formula($"Sheet1!$A$2:$A${lastRow}"),
            BuildStringCache(model.Labels))));

        children.Add(new C.Values(new C.NumberReference(
            new C.Formula($"Sheet1!${column}$2:${column}${lastRow}"),
            BuildNumberCache(series.Values))));

        return children;
    }

    private static C.StringCache BuildStringCache(List<string> labels)
    {
        var cache = new C.StringCache(new C.PointCount { Val = (uint)labels.Count });
        for (var i = 0; i < labels.Count; i++)
            cache.Append(new C.StringPoint(new C.NumericValue(labels[i])) { Index = (uint)i });
        return cache;
    }

    private static C.NumberingCache BuildNumberCache(List<double> values)
    {
        var cache = new C.NumberingCache(
            new C.FormatCode("General"),
            new C.PointCount { Val = (uint)values.Count });
        for (var i = 0; i < values.Count; i++)
            cache.Append(new C.NumericPoint(
                new C.NumericValue(values[i].ToString(CultureInfo.InvariantCulture))) { Index = (uint)i });
        return cache;
    }

    private static C.CategoryAxis BuildCategoryAxis(uint catId, uint valId)
    {
        return new C.CategoryAxis(
            new C.AxisId { Val = catId },
            new C.Scaling(new C.Orientation { Val = C.OrientationValues.MinMax }),
            new C.Delete { Val = false },
            new C.AxisPosition { Val = C.AxisPositionValues.Bottom },
            new C.TickLabelPosition { Val = C.TickLabelPositionValues.NextTo },
            new C.CrossingAxis { Val = valId },
            new C.Crosses { Val = C.CrossesValues.AutoZero },
            new C.AutoLabeled { Val = true },
            new C.LabelAlignment { Val = C.LabelAlignmentValues.Center },
            new C.LabelOffset { Val = 100 });
    }

    private static C.ValueAxis BuildValueAxis(uint catId, uint valId)
    {
        return new C.ValueAxis(
            new C.AxisId { Val = valId },
            new C.Scaling(new C.Orientation { Val = C.OrientationValues.MinMax }),
            new C.Delete { Val = false },
            new C.AxisPosition { Val = C.AxisPositionValues.Left },
            new C.MajorGridlines(),
            new C.TickLabelPosition { Val = C.TickLabelPositionValues.NextTo },
            new C.CrossingAxis { Val = catId },
            new C.Crosses { Val = C.CrossesValues.AutoZero },
            new C.CrossBetween { Val = C.CrossBetweenValues.Between });
    }

    private static byte[] BuildChartWorkbook(ChartModel model)
    {
        using var stream = new MemoryStream();
        using (var document = SpreadsheetDocument.Create(stream, SpreadsheetDocumentType.Workbook))
        {
            var workbookPart = document.AddWorkbookPart();
            workbookPart.Workbook = new S.Workbook();
            var worksheetPart = workbookPart.AddNewPart<WorksheetPart>();
            var sheetData = new S.SheetData();

            var header = new S.Row { RowIndex = 1 };
            header.Append(MakeInlineCell("A1", string.Empty));
            for (var s = 0; s < model.Series.Count; s++)
                header.Append(MakeInlineCell(ColumnName(s + 2) + "1", model.Series[s].Name));
            sheetData.Append(header);

            for (var r = 0; r < model.Labels.Count; r++)
            {
                var row = new S.Row { RowIndex = (uint)(r + 2) };
                row.Append(MakeInlineCell("A" + (r + 2), model.Labels[r]));
                for (var s = 0; s < model.Series.Count; s++)
                {
                    var value = r < model.Series[s].Values.Count ? model.Series[s].Values[r] : 0;
                    row.Append(new S.Cell(new S.CellValue(value.ToString(CultureInfo.InvariantCulture)))
                    {
                        CellReference = ColumnName(s + 2) + (r + 2),
                        DataType = S.CellValues.Number,
                    });
                }
                sheetData.Append(row);
            }

            worksheetPart.Worksheet = new S.Worksheet(sheetData);
            worksheetPart.Worksheet.Save();
            workbookPart.Workbook.Append(new S.Sheets(new S.Sheet
            {
                Id = workbookPart.GetIdOfPart(worksheetPart),
                SheetId = 1,
                Name = "Sheet1",
            }));
            workbookPart.Workbook.Save();
        }
        return stream.ToArray();
    }

    private static S.Cell MakeInlineCell(string reference, string text)
    {
        return new S.Cell(new S.InlineString(new S.Text(text ?? string.Empty)))
        {
            CellReference = reference,
            DataType = S.CellValues.InlineString,
        };
    }

    private static string ColumnName(int index)
    {
        var name = string.Empty;
        while (index > 0)
        {
            var mod = (index - 1) % 26;
            name = (char)('A' + mod) + name;
            index = (index - mod) / 26;
        }
        return name;
    }

    private static P.ShapeProperties BuildShapeProperties(
        BoxModel box, string preset, string? fill, string? lineColor, double radiusPx, double lineWidthPx = 0)
    {
        var geometry = new A.PresetGeometry(new A.AdjustValueList());
        if (preset == "roundRect" && radiusPx > 0)
        {
            var ratio = Math.Clamp(radiusPx / Math.Max(1, Math.Min(box.Width, box.Height)) * 100000d, 0, 50000);
            geometry.AdjustValueList!.Append(new A.ShapeGuide
            {
                Name = "adj",
                Formula = "val " + ((long)Math.Round(ratio)).ToString(CultureInfo.InvariantCulture),
            });
        }

        geometry.Preset = MapPreset(preset);

        var properties = new P.ShapeProperties(
            new A.Transform2D(
                new A.Offset { X = Px(box.X), Y = Px(box.Y) },
                new A.Extents { Cx = Px(box.Width), Cy = Px(box.Height) })
            {
                Rotation = RotationOf(box),
            },
            geometry);

        if (!string.IsNullOrEmpty(fill))
        {
            properties.Append(new A.SolidFill(new A.RgbColorModelHex { Val = fill }));
        }
        else
        {
            properties.Append(new A.NoFill());
        }

        if (!string.IsNullOrEmpty(lineColor))
        {
            var width = lineWidthPx > 0
                ? (int)Math.Round(lineWidthPx * 12700)
                : preset == "line" ? 25400 : 12700;
            properties.Append(new A.Outline(
                new A.SolidFill(new A.RgbColorModelHex { Val = lineColor }))
            {
                Width = width,
            });
        }
        else
        {
            properties.Append(new A.Outline(new A.NoFill()));
        }

        return properties;
    }

    /// <summary>编辑器形状名 → OpenXML 预设几何。</summary>
    private static A.ShapeTypeValues MapPreset(string? preset) => preset switch
    {
        "round" or "roundRect" => A.ShapeTypeValues.RoundRectangle,
        "ellipse" => A.ShapeTypeValues.Ellipse,
        "triangle" => A.ShapeTypeValues.Triangle,
        "diamond" => A.ShapeTypeValues.Diamond,
        "hexagon" => A.ShapeTypeValues.Hexagon,
        "pentagon" => A.ShapeTypeValues.Pentagon,
        "star5" => A.ShapeTypeValues.Star5,
        "star6" => A.ShapeTypeValues.Star6,
        "heart" => A.ShapeTypeValues.Heart,
        "cloud" => A.ShapeTypeValues.Cloud,
        "arrowRight" => A.ShapeTypeValues.RightArrow,
        "arrowUp" => A.ShapeTypeValues.UpArrow,
        "arrowLeft" => A.ShapeTypeValues.LeftArrow,
        "arrowDown" => A.ShapeTypeValues.DownArrow,
        "chevron" => A.ShapeTypeValues.Chevron,
        "cross" => A.ShapeTypeValues.Plus,
        "callout" => A.ShapeTypeValues.WedgeRoundRectangleCallout,
        "doubleArrow" => A.ShapeTypeValues.LeftRightArrow,
        "line" => A.ShapeTypeValues.Line,
        _ => A.ShapeTypeValues.Rectangle,
    };

    private static P.TextBody BuildTextBody(TextBlockModel? block)
    {
        var bodyProps = new A.BodyProperties
        {
            Wrap = A.TextWrappingValues.Square,
            LeftInset = 0,
            RightInset = 0,
            TopInset = 0,
            BottomInset = 0,
        };
        // 让 PowerPoint 自动缩小超框文字，避免导出后溢出。
        bodyProps.Append(new A.NormalAutoFit());

        var body = new P.TextBody(bodyProps, new A.ListStyle());

        if (block is null)
        {
            body.Append(new A.Paragraph());
            return body;
        }

        var paragraph = new A.Paragraph();
        var paragraphProperties = new A.ParagraphProperties
        {
            Alignment = block.Alignment switch
            {
                TextAlign.Center => A.TextAlignmentTypeValues.Center,
                TextAlign.Right => A.TextAlignmentTypeValues.Right,
                _ => A.TextAlignmentTypeValues.Left,
            },
        };

        if (block.IsBullet)
        {
            paragraphProperties.LeftMargin = 228600;
            paragraphProperties.Indent = -228600;
            paragraphProperties.Append(new A.BulletFont { Typeface = "Arial" });
            paragraphProperties.Append(new A.CharacterBullet { Char = block.BulletChar });
        }

        if (block.LineSpacingPercent is > 0)
        {
            paragraphProperties.LineSpacing = new A.LineSpacing(
                new A.SpacingPercent { Val = (int)Math.Round(block.LineSpacingPercent.Value * 1000) });
        }
        else if (block.LineSpacingPoints is > 0)
        {
            paragraphProperties.LineSpacing = new A.LineSpacing(
                new A.SpacingPoints { Val = (int)Math.Round(block.LineSpacingPoints.Value * 100) });
        }

        paragraph.Append(paragraphProperties);

        foreach (var run in block.Runs)
        {
            if (run.Break)
            {
                paragraph.Append(new A.Break());
                continue;
            }

            if (string.IsNullOrEmpty(run.Text)) continue;

            var runProperties = new A.RunProperties
            {
                Language = "zh-CN",
                FontSize = ToFontSize(run.FontSizePx),
                Dirty = false,
            };
            if (run.Bold) runProperties.Bold = true;
            if (run.Italic) runProperties.Italic = true;
            if (run.Underline) runProperties.Underline = A.TextUnderlineValues.Single;

            if (!string.IsNullOrEmpty(run.Color))
            {
                runProperties.Append(new A.SolidFill(new A.RgbColorModelHex { Val = run.Color }));
            }

            if (!string.IsNullOrWhiteSpace(run.FontFamily))
            {
                runProperties.Append(new A.LatinFont { Typeface = run.FontFamily });
                runProperties.Append(new A.EastAsianFont { Typeface = run.FontFamily });
            }
            paragraph.Append(new A.Run(runProperties, new A.Text(run.Text ?? string.Empty)));
        }

        body.Append(paragraph);
        return body;
    }

    private static int ToFontSize(double px)
        => (int)Math.Clamp(Math.Round(px * 75d), 100d, 400000d);

    private static long Px(double px)
        => (long)Math.Round(Math.Max(0, px) * EmuPerPx);

    private static PartTypeInfo GetImagePartType(byte[] bytes, string fileName)
    {
        if (bytes.Length >= 4
            && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
        {
            return ImagePartType.Png;
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xD8) return ImagePartType.Jpeg;
        if (bytes.Length >= 3 && bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46) return ImagePartType.Gif;
        if (bytes.Length >= 2 && bytes[0] == 0x42 && bytes[1] == 0x4D) return ImagePartType.Bmp;

        return Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => ImagePartType.Jpeg,
            ".gif" => ImagePartType.Gif,
            ".bmp" => ImagePartType.Bmp,
            ".tif" or ".tiff" => ImagePartType.Tiff,
            _ => ImagePartType.Png,
        };
    }

    private static void ValidatePptx(string path, int expectedSlides)
    {
        try
        {
            using var document = PresentationDocument.Open(path, false);
            var presentationPart = document.PresentationPart
                ?? throw new InvalidOperationException("PPTX 校验失败：缺少 presentation 部件。");
            var actual = presentationPart.SlideParts.Count();
            if (actual != expectedSlides)
            {
                throw new InvalidOperationException($"PPTX 校验失败：期望 {expectedSlides} 页，实际 {actual} 页。");
            }
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"PPTX 校验失败：生成的文件无法被重新打开。{ex.Message}", ex);
        }
    }

    // ==================== 主题（最小可用模板） ====================

    private const string ThemeXml = """
<a:theme xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" name="Office">
  <a:themeElements>
    <a:clrScheme name="Office">
      <a:dk1><a:sysClr val="windowText" lastClr="000000"/></a:dk1>
      <a:lt1><a:sysClr val="window" lastClr="FFFFFF"/></a:lt1>
      <a:dk2><a:srgbClr val="44546A"/></a:dk2>
      <a:lt2><a:srgbClr val="E7E6E6"/></a:lt2>
      <a:accent1><a:srgbClr val="4472C4"/></a:accent1>
      <a:accent2><a:srgbClr val="ED7D31"/></a:accent2>
      <a:accent3><a:srgbClr val="A5A5A5"/></a:accent3>
      <a:accent4><a:srgbClr val="FFC000"/></a:accent4>
      <a:accent5><a:srgbClr val="5B9BD5"/></a:accent5>
      <a:accent6><a:srgbClr val="70AD47"/></a:accent6>
      <a:hlink><a:srgbClr val="0563C1"/></a:hlink>
      <a:folHlink><a:srgbClr val="954F72"/></a:folHlink>
    </a:clrScheme>
    <a:fontScheme name="Office">
      <a:majorFont><a:latin typeface="Calibri Light"/><a:ea typeface="Microsoft YaHei"/><a:cs typeface=""/></a:majorFont>
      <a:minorFont><a:latin typeface="Calibri"/><a:ea typeface="Microsoft YaHei"/><a:cs typeface=""/></a:minorFont>
    </a:fontScheme>
    <a:fmtScheme name="Office">
      <a:fillStyleLst>
        <a:solidFill><a:schemeClr val="phClr"/></a:solidFill>
        <a:solidFill><a:schemeClr val="phClr"/></a:solidFill>
        <a:solidFill><a:schemeClr val="phClr"/></a:solidFill>
      </a:fillStyleLst>
      <a:lnStyleLst>
        <a:ln w="6350" cap="flat" cmpd="sng" algn="ctr"><a:solidFill><a:schemeClr val="phClr"/></a:solidFill><a:prstDash val="solid"/><a:miter lim="800000"/></a:ln>
        <a:ln w="12700" cap="flat" cmpd="sng" algn="ctr"><a:solidFill><a:schemeClr val="phClr"/></a:solidFill><a:prstDash val="solid"/><a:miter lim="800000"/></a:ln>
        <a:ln w="19050" cap="flat" cmpd="sng" algn="ctr"><a:solidFill><a:schemeClr val="phClr"/></a:solidFill><a:prstDash val="solid"/><a:miter lim="800000"/></a:ln>
      </a:lnStyleLst>
      <a:effectStyleLst>
        <a:effectStyle><a:effectLst/></a:effectStyle>
        <a:effectStyle><a:effectLst/></a:effectStyle>
        <a:effectStyle><a:effectLst/></a:effectStyle>
      </a:effectStyleLst>
      <a:bgFillStyleLst>
        <a:solidFill><a:schemeClr val="phClr"/></a:solidFill>
        <a:solidFill><a:schemeClr val="phClr"/></a:solidFill>
        <a:solidFill><a:schemeClr val="phClr"/></a:solidFill>
      </a:bgFillStyleLst>
    </a:fmtScheme>
  </a:themeElements>
</a:theme>
""";

    // ==================== 内部模型 ====================

    private enum ElementKind
    {
        Text,
        Image,
        Table,
        Shape,
        Chart,
    }

    private enum TextAlign
    {
        Left,
        Center,
        Right,
    }

    private sealed class DeckModel
    {
        public List<SlideModel> Slides { get; } = new();
        public long ImageBytes { get; set; }
        public double Width { get; set; } = CanvasWidthPx;
        public double Height { get; set; } = CanvasHeightPx;
    }

    private sealed class SlideModel
    {
        public string? Background { get; set; }
        public List<ElementModel> Elements { get; } = new();
    }

    private sealed class ElementModel
    {
        public ElementKind Kind { get; init; }
        public BoxModel Box { get; set; } = new();
        public TextBlockModel? Text { get; init; }
        public ImageModel? Image { get; init; }
        public TableModel? Table { get; init; }
        public ShapeModel? Shape { get; init; }
        public ChartModel? Chart { get; init; }
    }

    private sealed class ChartModel
    {
        public string Type { get; set; } = "bar";
        public string? Title { get; set; }
        public string? Palette { get; set; }
        public string? ThemeColor { get; set; }
        public bool ShowLegend { get; set; } = true;
        public bool ShowValues { get; set; } = true;
        public List<string> Labels { get; } = new();
        public List<ChartSeriesModel> Series { get; } = new();
    }

    private sealed class ChartSeriesModel
    {
        public string Name { get; set; } = string.Empty;
        public List<double> Values { get; } = new();
    }

    private sealed class FlowCursor
    {
        public double Bottom { get; set; }
    }

    private sealed class BoxModel
    {
        public double X { get; set; }
        public double Y { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        /// <summary>顺时针旋转角度（度），导出时写入 a:xfrm/@rot。</summary>
        public int RotationDegrees { get; set; }
    }

    private sealed class TextBlockModel
    {
        public List<RunModel> Runs { get; } = new();
        public double FontSizePx { get; set; } = 16;
        public string? FontFamily { get; set; }
        public TextAlign Alignment { get; set; }
        public bool IsBullet { get; set; }
        public string BulletChar { get; set; } = "•";
        /// <summary>CSS line-height 为倍数时写入 a:lnSpc/a:spcPct。</summary>
        public double? LineSpacingPercent { get; set; }
        /// <summary>CSS line-height 为像素时写入 a:lnSpc/a:spcPts（百分之一磅）。</summary>
        public double? LineSpacingPoints { get; set; }
    }

    private sealed class RunModel
    {
        public string Text { get; set; } = string.Empty;
        public bool Break { get; set; }
        public bool Bold { get; set; }
        public bool Italic { get; set; }
        public bool Underline { get; set; }
        public string? Color { get; set; }
        public double FontSizePx { get; set; } = 16;
        public string? FontFamily { get; set; }
    }

    private sealed class ShapeModel
    {
        public string Preset { get; set; } = "rect";
        public string? FillColor { get; set; }
        public string? LineColor { get; set; }
        public double LineWidthPx { get; set; }
        public double RadiusPx { get; set; }
        public TextBlockModel? Text { get; set; }
    }

    private sealed class ImageModel
    {
        public byte[] Bytes { get; set; } = Array.Empty<byte>();
        public string FileName { get; set; } = string.Empty;
        public int PixelWidth { get; set; }
        public int PixelHeight { get; set; }
    }

    private sealed class TableModel
    {
        public List<List<TableCellModel>> Rows { get; } = new();
        public List<double> ColumnWidthsPx { get; set; } = new();
        public List<double> RowHeightsPx { get; set; } = new();
    }

    private sealed class TableCellModel
    {
        public string Text { get; set; } = string.Empty;
        public bool Header { get; set; }
    }

    private sealed class RunStyle
    {
        public bool Bold { get; set; }
        public bool Italic { get; set; }
        public bool Underline { get; set; }
        public string? Color { get; set; }
        public double FontSizePx { get; set; } = 16;
        public string? FontFamily { get; set; }

        public RunStyle Clone() => new()
        {
            Bold = Bold,
            Italic = Italic,
            Underline = Underline,
            Color = Color,
            FontSizePx = FontSizePx,
            FontFamily = FontFamily,
        };
    }
}
