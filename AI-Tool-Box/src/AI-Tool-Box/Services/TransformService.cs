using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Serilog;
using System.Diagnostics;
using System.IO.Compression;
using System.IO.Packaging;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Package = System.IO.Packaging.Package;

namespace AI_Tool_Box.Services;

/// <summary>文件转换服务（零额外依赖；Docx ↔ 文本 ↔ 最小 PDF；FFmpeg 转码；HTTP Range 分块下载；NCM 还原）。</summary>
public sealed class TransformService : ITransformService
{
    private readonly ILogger _logger;
    private readonly HttpClient _http;
    private readonly FfmpegLocator _ffmpeg;

    /// <summary>构造：注入 FfmpegLocator（DI 未注册时回退为新实例，解析顺序：用户设置 → PATH/常见位置 → Assets 兜底）。</summary>
    public TransformService(ILogger logger, FfmpegLocator? ffmpeg = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _ffmpeg = ffmpeg ?? new FfmpegLocator();
        _http = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = true,
            UseCookies = true,
            AutomaticDecompression = System.Net.DecompressionMethods.All
        })
        { Timeout = TimeSpan.FromMinutes(30) };
    }

    // ========== Docx ==========

    public async Task<string> DocxExtractTextAsync(string docxPath, CancellationToken ct = default)
    {
        _logger.Information("Docx 提取文本：{Path}", docxPath);
        await Task.Yield();
        using var pkg = Package.Open(docxPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var part = pkg.GetPart(new Uri("/word/document.xml", UriKind.Relative));
        using var stream = part.GetStream(FileMode.Open, FileAccess.Read);
        var xdoc = XDocument.Load(stream);
        var w = (XNamespace)"http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        var sb = new StringBuilder();
        foreach (var para in xdoc.Descendants(w + "p"))
        {
            var texts = para.Descendants(w + "t").Select(t => t.Value);
            sb.Append(string.Concat(texts));
            sb.AppendLine();
        }
        return sb.ToString();
    }

    /// <summary>
    /// DOCX → 简易 HTML：解压 word/document.xml 转 HTML。
    /// 保留字号(w:sz/szCs)、段落缩进(w:ind)、对齐(w:jc)、段前后间距(w:spacing)，
    /// 行内加粗/斜体/下划线/删除线/颜色，以及**字体名**——字体按
    /// 运行(rPr) → 段落样式(w:pStyle) → 文档默认(styles.xml docDefaults) 逐级回退解析，
    /// 修复依赖样式默认字体的段落转 PDF 后丢失字体的问题。
    /// </summary>
    public async Task<string> DocxToHtmlAsync(string docxPath, CancellationToken ct = default)
    {
        _logger.Information("Docx 转 HTML：{Path}", docxPath);
        await Task.Yield();
        await using var fs = File.OpenRead(docxPath);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
        var entry = zip.GetEntry("word/document.xml")
                    ?? throw new InvalidOperationException("不是有效的 DOCX 文件（缺少 word/document.xml）。");

        // styles.xml：文档默认字体 + 命名样式（含 basedOn 继承链）
        var (defaultRPr, styleRPr, styleBasedOn) = await ReadStylesAsync(zip, ct);

        await using var es = entry.Open();
        var xdoc = await XDocument.LoadAsync(es, LoadOptions.None, ct);
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

        var sb = new StringBuilder();
        foreach (var para in xdoc.Descendants(w + "p"))
        {
            var pPr = para.Element(w + "pPr");
            var styleId = pPr?.Element(w + "pStyle")?.Attribute(w + "val")?.Value;
            var heading = Regex.Match(styleId ?? string.Empty, @"^[Hh]eading(\d)$");

            // 段落基准字体：命名样式（含继承）叠加在文档默认之上
            var paraRPr = MergeRunProps(
                string.IsNullOrEmpty(styleId) ? null : ResolveStyle(styleId!, styleRPr, styleBasedOn),
                defaultRPr);

            var inner = string.Concat(para.Descendants(w + "r").Select(r => DocxRunToHtml(r, w, paraRPr)));
            if (inner.Length == 0) inner = "<br/>";
            var paraCss = BuildParagraphCss(pPr, w) + StyleFontCss(paraRPr, w);
            // 标题仍输出 hN（打印样式表字号层级），再叠加段落级对齐/缩进/间距/字体
            var tag = heading.Success ? "h" + heading.Groups[1].Value : "p";
            sb.Append(paraCss.Length > 0
                ? $"<{tag} style=\"{paraCss}\">{inner}</{tag}>"
                : $"<{tag}>{inner}</{tag}>");
        }
        return sb.ToString();
    }

    /// <summary>读取 word/styles.xml：文档默认 rPr、各命名样式的 rPr、以及 basedOn 关系。</summary>
    private static async Task<(XElement? DefaultRPr, Dictionary<string, XElement> Styles, Dictionary<string, string> BasedOn)>
        ReadStylesAsync(ZipArchive zip, CancellationToken ct)
    {
        var styles = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
        var basedOn = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var entry = zip.GetEntry("word/styles.xml");
        if (entry is null) return (null, styles, basedOn);
        await using var s = entry.Open();
        var doc = await XDocument.LoadAsync(s, LoadOptions.None, ct);
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

        var defRPr = doc.Descendants(w + "docDefaults")
            .Elements(w + "rPrDefault")
            .Elements(w + "rPr")
            .FirstOrDefault();

        foreach (var st in doc.Descendants(w + "style"))
        {
            var type = st.Attribute(w + "type")?.Value;
            if (type is not ("paragraph" or "character")) continue;
            var id = st.Attribute(w + "styleId")?.Value;
            if (string.IsNullOrEmpty(id)) continue;
            if (st.Element(w + "rPr") is { } rpr) styles[id] = rpr;
            var bo = st.Element(w + "basedOn")?.Attribute(w + "val")?.Value;
            if (!string.IsNullOrEmpty(bo)) basedOn[id] = bo;
        }
        return (defRPr, styles, basedOn);
    }

    /// <summary>沿 basedOn 链合并命名样式的 rPr（越具体优先级越高）。</summary>
    private static XElement? ResolveStyle(string styleId, Dictionary<string, XElement> styles, Dictionary<string, string> basedOn)
    {
        var chain = new List<XElement>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cur = styleId;
        while (!string.IsNullOrEmpty(cur) && seen.Add(cur))
        {
            if (styles.TryGetValue(cur, out var rpr)) chain.Add(rpr);
            cur = basedOn.TryGetValue(cur, out var b) ? b : null!;
        }
        // chain[0] 最具体：从最不具体往具体叠加（high 覆盖 low）
        XElement? acc = null;
        for (var i = chain.Count - 1; i >= 0; i--) acc = MergeRunProps(chain[i], acc);
        return acc;
    }

    /// <summary>合并两个 rPr（high 优先）；rFonts 按 ascii/hAnsi/eastAsia/cs 逐属性取优先值。</summary>
    private static XElement MergeRunProps(XElement? high, XElement? low)
    {
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        var result = new XElement(w + "rPr");
        foreach (var name in new[] { "sz", "szCs", "b", "bCs", "i", "iCs", "u", "strike", "dstrike", "color" })
        {
            var e = high?.Element(w + name) ?? low?.Element(w + name);
            if (e is not null) result.Add(new XElement(e)); // 深拷贝，避免父节点冲突
        }
        var hf = high?.Element(w + "rFonts");
        var lf = low?.Element(w + "rFonts");
        if (hf is not null || lf is not null)
        {
            var rf = new XElement(w + "rFonts");
            foreach (var attr in new[] { "ascii", "hAnsi", "eastAsia", "cs" })
            {
                var v = hf?.Attribute(w + attr)?.Value ?? lf?.Attribute(w + attr)?.Value;
                if (!string.IsNullOrEmpty(v)) rf.SetAttributeValue(w + attr, v);
            }
            result.Add(rf);
        }
        return result;
    }

    /// <summary>把 rPr 中的字体名（eastAsia / ascii / hAnsi / cs）写成 font-family CSS。</summary>
    private static void AppendFontFamily(StringBuilder css, XElement? rPr, XNamespace w)
    {
        var fonts = rPr?.Element(w + "rFonts");
        if (fonts is null) return;
        var families = new List<string>(3);
        void Add(string? name)
        {
            if (!string.IsNullOrWhiteSpace(name) && !families.Contains(name, StringComparer.OrdinalIgnoreCase))
                families.Add(name);
        }
        Add(fonts.Attribute(w + "eastAsia")?.Value);
        Add(fonts.Attribute(w + "ascii")?.Value ?? fonts.Attribute(w + "hAnsi")?.Value);
        Add(fonts.Attribute(w + "cs")?.Value);
        if (families.Count == 0) return;
        css.Append("font-family:")
           .Append(string.Join(",", families.Select(f => $"'{f.Replace("'", string.Empty)}'")))
           .Append(",serif;");
    }

    /// <summary>段落级字体 CSS（仅字体族与字号，避免整段被样式加粗/倾斜）。</summary>
    private static string StyleFontCss(XElement? rPr, XNamespace w)
    {
        if (rPr is null) return string.Empty;
        var css = new StringBuilder();
        var sz = rPr.Element(w + "sz")?.Attribute(w + "val")?.Value
                 ?? rPr.Element(w + "szCs")?.Attribute(w + "val")?.Value;
        if (double.TryParse(sz, out var halfPt) && halfPt > 0)
            css.Append("font-size:").Append((halfPt / 2).ToString("0.##")).Append("pt;");
        AppendFontFamily(css, rPr, w);
        return css.ToString();
    }

    /// <summary>把 w:pPr 的对齐 / 缩进 / 段间距转成内联 CSS（twip ÷ 20 = pt）。</summary>
    private static string BuildParagraphCss(XElement? pPr, XNamespace w)
    {
        if (pPr is null) return string.Empty;
        var css = new StringBuilder();

        var align = pPr.Element(w + "jc")?.Attribute(w + "val")?.Value switch
        {
            "center" => "center",
            "right" or "end" => "right",
            "both" or "distribute" => "justify",
            _ => null
        };
        if (align is not null) css.Append("text-align:").Append(align).Append(';');

        if (pPr.Element(w + "ind") is { } ind)
        {
            if (Twip(ind, w, "left", "start") is { } left) css.Append("margin-left:").Append(TwipToPt(left)).Append("pt;");
            if (Twip(ind, w, "right", "end") is { } right) css.Append("margin-right:").Append(TwipToPt(right)).Append("pt;");
            if (Twip(ind, w, "firstLine") is { } firstLine) css.Append("text-indent:").Append(TwipToPt(firstLine)).Append("pt;");
            else if (Twip(ind, w, "hanging") is { } hanging)
            {
                // 悬挂缩进：首行反向缩进 + 左侧内边距近似
                css.Append("text-indent:-").Append(TwipToPt(hanging)).Append("pt;");
                css.Append("padding-left:").Append(TwipToPt(hanging)).Append("pt;");
            }
        }

        if (pPr.Element(w + "spacing") is { } sp)
        {
            if (Twip(sp, w, "before") is { } before) css.Append("margin-top:").Append(TwipToPt(before)).Append("pt;");
            if (Twip(sp, w, "after") is { } after) css.Append("margin-bottom:").Append(TwipToPt(after)).Append("pt;");
        }
        return css.ToString();
    }

    private static long? Twip(XElement e, XNamespace w, params string[] names)
    {
        foreach (var n in names)
        {
            if (long.TryParse(e.Attribute(w + n)?.Value, out var v)) return v;
        }
        return null;
    }

    private static string TwipToPt(long twip) => (twip / 20.0).ToString("0.##");

    /// <summary>将单个 w:r 转为 HTML：文本转义，保留字号/加粗/斜体/下划线/删除线/颜色/字体名。
    /// 运行属性与 <paramref name="baseRPr"/>（段落样式 → 文档默认）合并后解析，保证继承字体不丢失。</summary>
    private static string DocxRunToHtml(XElement run, XNamespace w, XElement? baseRPr)
    {
        var sb = new StringBuilder();
        foreach (var node in run.Elements())
        {
            if (node.Name == w + "t") sb.Append(WebUtility.HtmlEncode(node.Value));
            else if (node.Name == w + "br" || node.Name == w + "cr") sb.Append("<br/>");
            else if (node.Name == w + "tab") sb.Append("&emsp;");
        }
        var text = sb.ToString();
        if (text.Length == 0) return string.Empty;

        var rPr = MergeRunProps(run.Element(w + "rPr"), baseRPr);
        if (!rPr.HasElements) return text;

        var css = new StringBuilder();
        // 字号：w:sz / w:szCs 单位为半磅（half-point）→ pt = 值 / 2
        var sz = rPr.Element(w + "sz")?.Attribute(w + "val")?.Value
                 ?? rPr.Element(w + "szCs")?.Attribute(w + "val")?.Value;
        if (double.TryParse(sz, out var halfPt) && halfPt > 0)
            css.Append("font-size:").Append((halfPt / 2).ToString("0.##")).Append("pt;");
        if (IsOn(rPr, w, "b") || IsOn(rPr, w, "bCs")) css.Append("font-weight:bold;");
        if (IsOn(rPr, w, "i") || IsOn(rPr, w, "iCs")) css.Append("font-style:italic;");

        var decorations = new List<string>(2);
        var u = rPr.Element(w + "u")?.Attribute(w + "val")?.Value;
        if (!string.IsNullOrEmpty(u) && !u.Equals("none", StringComparison.OrdinalIgnoreCase)) decorations.Add("underline");
        if (IsOn(rPr, w, "strike") || IsOn(rPr, w, "dstrike")) decorations.Add("line-through");
        if (decorations.Count > 0) css.Append("text-decoration:").Append(string.Join(' ', decorations)).Append(';');

        var color = rPr.Element(w + "color")?.Attribute(w + "val")?.Value;
        if (!string.IsNullOrEmpty(color) && !color.Equals("auto", StringComparison.OrdinalIgnoreCase))
            css.Append("color:#").Append(color).Append(';');

        AppendFontFamily(css, rPr, w);

        if (css.Length == 0) return text;
        return $"<span style=\"{css}\">{text}</span>";
    }

    /// <summary>判断行内布尔属性是否开启（w:val 缺省视为 true；val=0/false/off 视为关闭）。</summary>
    private static bool IsOn(XElement rPr, XNamespace w, string name)
    {
        var e = rPr.Element(w + name);
        if (e is null) return false;
        var v = e.Attribute(w + "val")?.Value;
        return v is null || v == "1"
            || v.Equals("true", StringComparison.OrdinalIgnoreCase)
            || v.Equals("on", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>纯文本行 → DOCX（Open XML SDK；每行一段）。供旧调用方（如 HTML→DOCX 导出）复用。</summary>
    public async Task WriteDocxFromLinesAsync(string outDocx, IEnumerable<string> lines, string title = "", CancellationToken ct = default)
    {
        _logger.Information("写入 Docx：{Path}", outDocx);
        await Task.Yield();
        EnsureParentDir(outDocx);
        using var doc = WordprocessingDocument.Create(outDocx, WordprocessingDocumentType.Document);
        var main = doc.AddMainDocumentPart();
        var body = new Body();
        main.Document = new Document(body);
        AddStylesPart(main);

        foreach (var line in lines ?? Enumerable.Empty<string>())
        {
            body.AppendChild(new Paragraph(
                new Run(new Text(SanitizeXmlText(line ?? string.Empty)) { Space = SpaceProcessingModeValues.Preserve })));
        }
        main.Document.Save();
        _logger.Information("Docx 已写出：{Path}", outDocx);
    }

    /// <summary>
    /// Markdown → 结构化 DOCX（Open XML SDK）：支持标题(#~######)、段落、无序/有序列表、
    /// 管道表格、引用、围栏代码块、水平线，以及行内加粗/斜体/删除线/等宽。
    /// 供 PDF→DOCX 使用：正文由 lit.exe <c>--format markdown</c> 提供，保留阅读顺序与结构。
    /// </summary>
    public async Task WriteDocxFromMarkdownAsync(string outDocx, string markdown, string title = "", CancellationToken ct = default)
    {
        _logger.Information("写入 Docx（markdown）：{Path}", outDocx);
        await Task.Yield();
        EnsureParentDir(outDocx);

        using var doc = WordprocessingDocument.Create(outDocx, WordprocessingDocumentType.Document);
        var main = doc.AddMainDocumentPart();
        var body = new Body();
        main.Document = new Document(body);
        AddStylesPart(main);
        AddNumberingPart(main);

        var lines = (markdown ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var i = 0;
        while (i < lines.Length)
        {
            var trimmed = lines[i].Trim();
            var trimmedStart = lines[i].TrimStart();
            if (trimmed.Length == 0) { i++; continue; }

            // 围栏代码块
            if (trimmedStart.StartsWith("```", StringComparison.Ordinal))
            {
                i++;
                var code = new List<string>();
                while (i < lines.Length && !lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    code.Add(lines[i]);
                    i++;
                }
                if (i < lines.Length) i++; // 结束围栏
                AppendCodeParagraphs(body, code);
                continue;
            }

            // 表格：表头行 + 分隔行
            if (trimmedStart.StartsWith('|') && i + 1 < lines.Length && IsTableSeparator(lines[i + 1]))
            {
                var rows = new List<string[]> { SplitTableRow(lines[i]) };
                i += 2;
                while (i < lines.Length && lines[i].TrimStart().StartsWith('|'))
                {
                    rows.Add(SplitTableRow(lines[i]));
                    i++;
                }
                AppendTable(body, rows);
                continue;
            }

            // 标题
            var h = Regex.Match(trimmed, @"^(#{1,6})\s+(.*)$");
            if (h.Success) { AppendHeading(body, h.Groups[1].Value.Length, h.Groups[2].Value.Trim()); i++; continue; }

            // 水平线
            if (Regex.IsMatch(trimmed, @"^(-{3,}|\*{3,}|_{3,})$")) { AppendRule(body); i++; continue; }

            // 引用
            if (trimmedStart.StartsWith("> ", StringComparison.Ordinal) || trimmed == ">")
            {
                AppendQuote(body, trimmed.Length > 1 ? trimmed[1..].TrimStart() : string.Empty);
                i++;
                continue;
            }

            // 无序列表
            var bl = Regex.Match(trimmed, @"^[-*+]\s+(.*)$");
            if (bl.Success) { AppendListItem(body, 1, bl.Groups[1].Value); i++; continue; }

            // 有序列表
            var nl = Regex.Match(trimmed, @"^\d+[.)]\s+(.*)$");
            if (nl.Success) { AppendListItem(body, 2, nl.Groups[1].Value); i++; continue; }

            // 普通段落：合并连续的普通文本行
            var buf = new List<string> { trimmed };
            i++;
            while (i < lines.Length && IsPlainTextLine(lines[i])) { buf.Add(lines[i].Trim()); i++; }
            AppendParagraph(body, string.Join(" ", buf));
        }

        main.Document.Save();
        _logger.Information("Docx（markdown）已写出：{Path}（{Lines} 行）", outDocx, lines.Length);
    }

    // ===== PDF 版式 JSON → 高保真 DOCX（表格优先 + 字体/字号/标题层级/下划线） =====

    private sealed class PdfLayoutPage
    {
        public double Width;
        public double Height;
        public List<PdfLayoutItem> Items { get; } = new();
        public List<PdfLayoutLine> Lines { get; } = new();
        /// <summary>版式块（lit.exe --extract-blocks）：按阅读顺序，含 heading/paragraph/table/rule…</summary>
        public List<PdfLayoutBlock> Blocks { get; } = new();
    }

    private sealed class PdfLayoutItem
    {
        public string Text = string.Empty;
        public double X;
        public double Y;
        public double Width;
        public double Height;
        public double FontSize;
        public string FontName = string.Empty;
        public bool Underline;
    }

    private sealed class PdfLayoutLine
    {
        public double X1, Y1, X2, Y2;
    }

    /// <summary>页面矩形（PDF 视口坐标：原点左上，y 向下）。</summary>
    private sealed class PdfLayoutBox
    {
        public double X, Y, Width, Height;
        public double Area => Math.Max(0, Width) * Math.Max(0, Height);

        /// <summary>点是否落在矩形内（pad 为容差）。</summary>
        public bool Contains(double x, double y, double pad = 1.0)
            => x >= X - pad && x <= X + Width + pad && y >= Y - pad && y <= Y + Height + pad;

        /// <summary>文字项中心是否落在矩形内。</summary>
        public bool ContainsItem(PdfLayoutItem it, double pad = 1.0)
            => Contains(it.X + it.Width / 2, it.Y + it.Height / 2, pad);
    }

    private sealed class PdfLayoutCell
    {
        public string Text = string.Empty;
        public PdfLayoutBox? Box;
    }

    private sealed class PdfLayoutBlock
    {
        public string Kind = string.Empty;
        public int Level;
        public string Text = string.Empty;
        public PdfLayoutBox? Box;
        /// <summary>表格块：行 → 单元格（<c>rows</c>）。</summary>
        public List<List<PdfLayoutCell>> Rows { get; } = new();

        public bool IsTable => Kind.Equals("table", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// PDF 版式 JSON（lit.exe <c>parse --format json --extract-text-metadata --extract-vector-graphics --extract-blocks</c>）→ DOCX。
    /// **表格优先**：blocks 中的 table 区域直接生成真实 DOCX 表格（保留行列），单元格内文字仍按 run 还原字体/字号；
    /// 非表格文字按坐标聚类成行，依正文字号中位数判定标题层级，并以矢量横线启发式推断下划线。
    /// 无 blocks（旧引擎/无结构化信息）时回退「列锚点」表格启发式。扫描件 OCR 文字按行高估算字号。
    /// </summary>
    public async Task<PdfDocxWriteResult> WriteDocxFromPdfLayoutAsync(string outDocx, string json, string title = "", CancellationToken ct = default)
    {
        await Task.Yield();
        List<PdfLayoutPage> pages;
        try { pages = ParsePdfLayout(json); }
        catch (Exception ex) { _logger.Warning(ex, "PDF 版式 JSON 解析失败"); return PdfDocxWriteResult.Fail("版式 JSON 解析失败"); }

        var items = pages.SelectMany(p => p.Items).Where(it => !string.IsNullOrWhiteSpace(it.Text)).ToList();
        if (items.Count == 0) return PdfDocxWriteResult.Fail("未提取到文字");

        var medianSize = MedianFontSize(items);

        // 表格占比：表格块面积 ÷（表格 + 非表格文本块面积），用于选择「结构化表格优先」还是「纯版式」
        var tables = pages.SelectMany(p => p.Blocks).Where(b => b.IsTable && b.Rows.Count > 0).ToList();
        var tableArea = tables.Sum(b => b.Box?.Area ?? 0);
        var textArea = pages.SelectMany(p => p.Blocks)
            .Where(b => !b.IsTable && b.Box is not null)
            .Sum(b => b.Box!.Area);
        var coverage = tableArea + textArea > 0 ? tableArea / (tableArea + textArea) : 0;

        var structured = tables.Count > 0;
        var strategy = structured
            ? $"结构化表格优先（识别 {tables.Count} 个表格，表格占文本区 {coverage:P0}）"
            : "版式高保真（无表格，按坐标还原字体/字号）";

        _logger.Information("写入 Docx（PDF 版式）：{Path}；策略={Strategy}", outDocx, strategy);
        EnsureParentDir(outDocx);
        using var doc = WordprocessingDocument.Create(outDocx, WordprocessingDocumentType.Document);
        var main = doc.AddMainDocumentPart();
        var body = new Body();
        main.Document = new Document(body);
        AddStylesPart(main);

        if (!string.IsNullOrWhiteSpace(title))
        {
            body.AppendChild(new Paragraph(
                new ParagraphProperties(new ParagraphStyleId { Val = "Title" }),
                new Run(new Text(SanitizeXmlText(title)) { Space = SpaceProcessingModeValues.Preserve })));
        }

        var firstPage = true;
        foreach (var page in pages)
        {
            var pageItems = page.Items.Where(i => !string.IsNullOrWhiteSpace(i.Text)).ToList();
            if (pageItems.Count == 0) continue;
            if (!firstPage)
                body.AppendChild(new Paragraph(new Run(new Break { Type = BreakValues.Page })));
            firstPage = false;

            DetectUnderlines(page);

            if (structured && page.Blocks.Count > 0)
            {
                // 结构化：按阅读顺序逐块输出（表格 → 真实 DOCX 表格；段落/标题 → 带原字体的 run）
                EmitBlocks(body, page, medianSize);
                continue;
            }

            // 无 blocks：旧路径——行聚类 + 列锚点表格启发式
            var rowSegments = GroupRows(pageItems)
                .Select(r => SplitSegments(r))
                .ToList();

            var i = 0;
            while (i < rowSegments.Count)
            {
                if (TryEmitTable(body, rowSegments, i, page.Width, medianSize, out var next))
                {
                    i = next;
                    continue;
                }
                EmitTextRow(body, rowSegments[i], medianSize);
                i++;
            }
        }

        main.Document.Save();
        _logger.Information("Docx（PDF 版式）已写出：{Path}（{Pages} 页，正文中位字号 {Size:0.#}，{Strategy}）", outDocx, pages.Count, medianSize, strategy);
        return new PdfDocxWriteResult(true, strategy, tables.Count, coverage);
    }

    /// <summary>正文字号中位数（仅统计有效字号）。</summary>
    private static double MedianFontSize(List<PdfLayoutItem> items)
    {
        var sizes = items.Select(i => i.FontSize).Where(s => s > 0).OrderBy(s => s).ToList();
        return sizes.Count > 0 ? sizes[sizes.Count / 2] : 10.0;
    }

    private static List<PdfLayoutPage> ParsePdfLayout(string json)
    {
        var pages = new List<PdfLayoutPage>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("pages", out var pagesEl) || pagesEl.ValueKind != JsonValueKind.Array)
            return pages;

        foreach (var pe in pagesEl.EnumerateArray())
        {
            var page = new PdfLayoutPage { Width = GetNum(pe, "width"), Height = GetNum(pe, "height") };
            if (pe.TryGetProperty("text_items", out var tis) && tis.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in tis.EnumerateArray())
                {
                    var text = GetStr(it, "text");
                    if (string.IsNullOrWhiteSpace(text)) continue;
                    var height = GetNum(it, "height");
                    var fontSize = GetNum(it, "font_size");
                    // OCR/无字体元数据的文字项：font_size 常为 0，用行高反推字号（lit 的行高约为字号的 1.12 倍），
                    // 否则会退回段落默认字号，导致“字号不对”。
                    if (fontSize <= 0 && height > 0) fontSize = height / 1.12;
                    page.Items.Add(new PdfLayoutItem
                    {
                        Text = text,
                        X = GetNum(it, "x"),
                        Y = GetNum(it, "y"),
                        Width = GetNum(it, "width"),
                        Height = height,
                        FontSize = fontSize,
                        FontName = GetStr(it, "font_name"),
                    });
                }
            }
            if (pe.TryGetProperty("vector_graphics", out var vg) && vg.ValueKind == JsonValueKind.Object
                && vg.TryGetProperty("lines", out var lines) && lines.ValueKind == JsonValueKind.Array)
            {
                foreach (var ln in lines.EnumerateArray())
                    page.Lines.Add(new PdfLayoutLine { X1 = GetNum(ln, "x1"), Y1 = GetNum(ln, "y1"), X2 = GetNum(ln, "x2"), Y2 = GetNum(ln, "y2") });
            }
            if (pe.TryGetProperty("blocks", out var blocks) && blocks.ValueKind == JsonValueKind.Array)
            {
                foreach (var be in blocks.EnumerateArray())
                {
                    var block = new PdfLayoutBlock
                    {
                        Kind = GetStr(be, "kind"),
                        Level = (int)GetNum(be, "level"),
                        Text = GetStr(be, "text"),
                        Box = GetBox(be, "bbox"),
                    };
                    if (block.IsTable && be.TryGetProperty("rows", out var rowsEl) && rowsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var re in rowsEl.EnumerateArray())
                        {
                            var row = new List<PdfLayoutCell>();
                            if (re.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var ce in re.EnumerateArray())
                                    row.Add(new PdfLayoutCell { Text = GetStr(ce, "text"), Box = GetBox(ce, "bbox") });
                            }
                            block.Rows.Add(row);
                        }
                    }
                    page.Blocks.Add(block);
                }
            }
            pages.Add(page);
        }
        return pages;
    }

    private static string GetStr(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? string.Empty) : string.Empty;

    private static double GetNum(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetDouble() : 0;

    /// <summary>读取嵌套的 <c>"bbox": {x,y,width,height}</c>；缺失时返回 null。</summary>
    private static PdfLayoutBox? GetBox(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var b) || b.ValueKind != JsonValueKind.Object)
            return null;
        return new PdfLayoutBox
        {
            X = GetNum(b, "x"),
            Y = GetNum(b, "y"),
            Width = GetNum(b, "width"),
            Height = GetNum(b, "height"),
        };
    }

    /// <summary>按 y 聚类成视觉行（阈值 max(2.5, 0.7×字高)），行内按 x 排序。</summary>
    private static List<List<PdfLayoutItem>> GroupRows(List<PdfLayoutItem> items)
    {
        var rows = new List<List<PdfLayoutItem>>();
        var sorted = items.OrderBy(i => i.Y).ThenBy(i => i.X).ToList();
        List<PdfLayoutItem>? cur = null;
        double anchorY = 0;
        foreach (var it in sorted)
        {
            var tol = Math.Max(2.5, 0.7 * Math.Max(it.Height, 6));
            if (cur is null || it.Y - anchorY > tol)
            {
                cur = new List<PdfLayoutItem>();
                rows.Add(cur);
                anchorY = it.Y;
            }
            cur.Add(it);
        }
        foreach (var r in rows) r.Sort((a, b) => a.X.CompareTo(b.X));
        return rows;
    }

    /// <summary>行内拼接：间隙超过 ~0.18×字号时补一个空格（CJK 紧排不补）。</summary>
    private static string BuildRowText(List<PdfLayoutItem> row)
    {
        var sb = new StringBuilder();
        PdfLayoutItem? prev = null;
        foreach (var it in row)
        {
            if (prev is not null && NeedSpace(prev, it)) sb.Append(' ');
            sb.Append(it.Text);
            prev = it;
        }
        return sb.ToString();
    }

    private static void AppendLayoutRuns(Paragraph p, List<PdfLayoutItem> row, bool forceBold = false)
    {
        PdfLayoutItem? prev = null;
        foreach (var it in row)
        {
            if (prev is not null && NeedSpace(prev, it))
                p.AppendChild(new Run(new Text(" ") { Space = SpaceProcessingModeValues.Preserve }));
            p.AppendChild(new Run(BuildRunProps(it, forceBold), new Text(SanitizeXmlText(it.Text)) { Space = SpaceProcessingModeValues.Preserve }));
            prev = it;
        }
    }

    /// <summary>把同一视觉行按“大间隙”切成若干片段：片段数≥2 且列位对齐时即可视为表格行。</summary>
    private static List<List<PdfLayoutItem>> SplitSegments(List<PdfLayoutItem> row)
    {
        var segs = new List<List<PdfLayoutItem>>();
        List<PdfLayoutItem>? cur = null;
        PdfLayoutItem? prev = null;
        foreach (var it in row)
        {
            var gapTol = Math.Max(5.0, 0.9 * Math.Max(it.FontSize, 6));
            var gap = prev is null ? double.MaxValue : it.X - (prev.X + prev.Width);
            if (cur is null || gap > gapTol)
            {
                cur = new List<PdfLayoutItem>();
                segs.Add(cur);
            }
            cur.Add(it);
            prev = it;
        }
        return segs;
    }

    /// <summary>把 x 位置映射到最近的列锚点（超出容差返回 null）。</summary>
    private static int? MapToAnchor(double x, List<double> anchors, double tol)
    {
        var best = -1;
        var bestDist = double.MaxValue;
        for (var i = 0; i < anchors.Count; i++)
        {
            var d = Math.Abs(x - anchors[i]);
            if (d < bestDist) { bestDist = d; best = i; }
        }
        return best >= 0 && bestDist <= tol ? best : null;
    }

    private static bool ColumnsAligned(List<List<PdfLayoutItem>> segs, List<double> anchors, double tol)
    {
        if (segs.Count != anchors.Count) return false;
        for (var i = 0; i < segs.Count; i++)
        {
            if (Math.Abs(segs[i][0].X - anchors[i]) > tol) return false;
        }
        return true;
    }

    /// <summary>
    /// 尝试把从 <paramref name="startIndex"/> 起的连续行重建为 DOCX 表格。
    /// 首行须有≥2 个片段（作为列锚点）；后续行片段数与锚点一致且逐列对齐才纳入；
    /// 夹在中间的单片段行视为上一行的单元格续行（如折行的长文本）。至少 2 个表格行才成立。
    /// </summary>
    private static bool TryEmitTable(Body body, List<List<List<PdfLayoutItem>>> rowSegments, int startIndex,
        double pageWidth, double medianSize, out int nextIndex)
    {
        nextIndex = startIndex + 1;
        var baseSegs = rowSegments[startIndex];
        if (baseSegs.Count < 2) return false;

        var anchors = baseSegs.Select(s => s[0].X).ToList();
        var tol = Math.Max(6.0, 0.9 * medianSize);

        var tableRows = new List<List<List<PdfLayoutItem>>> { new(baseSegs) };
        var continuations = new List<(int Row, List<PdfLayoutItem> Items)>();

        var j = startIndex + 1;
        while (j < rowSegments.Count)
        {
            var segs = rowSegments[j];
            if (ColumnsAligned(segs, anchors, tol))
            {
                tableRows.Add(new List<List<PdfLayoutItem>>(segs));
                j++;
                continue;
            }
            if (segs.Count == 1 && MapToAnchor(segs[0][0].X, anchors, tol) is not null)
            {
                continuations.Add((tableRows.Count - 1, segs[0]));
                j++;
                continue;
            }
            break;
        }

        if (tableRows.Count < 2) return false;

        foreach (var (row, items) in continuations)
        {
            var col = MapToAnchor(items[0].X, anchors, tol) ?? 0;
            if (col < tableRows[row].Count) tableRows[row][col].AddRange(items);
        }

        // 列宽按锚点间距换算成 twip（1pt = 20 twip），提升版式还原度
        var widths = new List<int>(anchors.Count);
        for (var c = 0; c < anchors.Count; c++)
        {
            var right = c + 1 < anchors.Count ? anchors[c + 1] : Math.Max(pageWidth, anchors[c] + 60);
            widths.Add(Math.Max(300, (int)Math.Round((right - anchors[c]) * 20)));
        }

        var tbl = new Table(new TableProperties(
            new TableStyle { Val = "TableGrid" },
            new TableWidth { Width = "5000", Type = TableWidthUnitValues.Pct }));
        for (var r = 0; r < tableRows.Count; r++)
        {
            var tr = new TableRow();
            for (var c = 0; c < anchors.Count; c++)
            {
                var cell = new TableCell(
                    new TableCellProperties(new TableCellWidth { Width = widths[c].ToString(), Type = TableWidthUnitValues.Dxa }));
                var p = new Paragraph();
                if (c < tableRows[r].Count && tableRows[r][c].Count > 0)
                    AppendLayoutRuns(p, tableRows[r][c], forceBold: r == 0);
                cell.AppendChild(p);
                tr.AppendChild(cell);
            }
            tbl.AppendChild(tr);
        }
        body.AppendChild(tbl);
        body.AppendChild(new Paragraph()); // 表后空段，避免与后续内容粘连

        nextIndex = j;
        return true;
    }

    /// <summary>非表格行：按字号判定标题（用 PDF 实际字号覆盖样式字号），否则输出段落。</summary>
    private static void EmitTextRow(Body body, List<List<PdfLayoutItem>> segments, double medianSize)
    {
        var row = segments.SelectMany(s => s).ToList();
        if (row.Count == 0) return;

        var maxSize = row.Max(i => i.FontSize);
        var level = HeadingLevel(maxSize, medianSize);
        if (level > 0)
        {
            var p = new Paragraph(new ParagraphProperties(new ParagraphStyleId { Val = "Heading" + level }));
            var dominant = row.OrderByDescending(i => i.FontSize).First();
            p.AppendChild(new Run(BuildRunProps(dominant, forceBold: true),
                new Text(SanitizeXmlText(BuildRowText(row))) { Space = SpaceProcessingModeValues.Preserve }));
            body.AppendChild(p);
            return;
        }

        var para = new Paragraph();
        AppendLayoutRuns(para, row);
        body.AppendChild(para);
    }

    private static bool NeedSpace(PdfLayoutItem prev, PdfLayoutItem next)
    {
        // 单元格内折行（跨视觉行）拼接时补一个空格，避免 “IdentityCard” 这类粘连
        if (Math.Abs(next.Y - prev.Y) > Math.Max(2.0, 0.5 * Math.Max(prev.Height, next.Height))) return true;
        var gap = next.X - (prev.X + prev.Width);
        return gap > Math.Max(1.0, 0.18 * Math.Max(prev.FontSize, next.FontSize));
    }

    // ===== 结构化输出（blocks）：表格优先，段落/标题保留原字体 =====

    /// <summary>
    /// 按 blocks 的阅读顺序输出一页：table → 真实 DOCX 表格（单元格内仍按 run 还原字体），
    /// heading → 标题样式（用原字号覆盖样式字号），其余段落块 → 逐行成段。
    /// 未被任何块覆盖的文字项在页尾按版式补齐，避免丢字。
    /// </summary>
    private static void EmitBlocks(Body body, PdfLayoutPage page, double medianSize)
    {
        var items = page.Items.Where(i => !string.IsNullOrWhiteSpace(i.Text)).ToList();
        var consumed = new bool[items.Count];

        foreach (var block in page.Blocks)
        {
            if (block.IsTable)
            {
                AppendTableFromBlock(body, block, items, consumed);
                continue;
            }
            if (block.Kind.Equals("rule", StringComparison.OrdinalIgnoreCase)
                || block.Kind.Equals("figure", StringComparison.OrdinalIgnoreCase)
                || block.Kind.Equals("image", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var inside = new List<PdfLayoutItem>();
            for (var i = 0; i < items.Count; i++)
            {
                if (consumed[i]) continue;
                if (block.Box is not null && block.Box.ContainsItem(items[i]))
                {
                    inside.Add(items[i]);
                    consumed[i] = true;
                }
            }

            if (inside.Count == 0)
            {
                // 块没有可用文字项（机器人/纯图片块）：仅当块自带文字时输出，避免丢内容
                if (!string.IsNullOrWhiteSpace(block.Text)) AppendBlockText(body, block);
                continue;
            }

            var rows = GroupRows(inside);
            if (block.Kind.Equals("heading", StringComparison.OrdinalIgnoreCase))
            {
                var level = Math.Clamp(block.Level <= 0 ? 1 : block.Level, 1, 6);
                var hp = new Paragraph(new ParagraphProperties(new ParagraphStyleId { Val = "Heading" + level }));
                AppendMergedRows(hp, rows);
                body.AppendChild(hp);
                continue;
            }

            // 段落块：同一块内的多个视觉行合并成一个段落（Word 中可自动重排），避免“每行一段”比不开高保真更差
            var para = new Paragraph(new ParagraphProperties(new SpacingBetweenLines { After = "120" }));
            AppendMergedRows(para, rows);
            body.AppendChild(para);
        }

        // 页尾补齐：块未覆盖的文字（页眉页脚、页码、块识别遗漏项）
        var rest = new List<PdfLayoutItem>();
        for (var i = 0; i < items.Count; i++)
        {
            if (!consumed[i]) rest.Add(items[i]);
        }
        if (rest.Count == 0) return;

        var rowSegments = GroupRows(rest).Select(r => SplitSegments(r)).ToList();
        var k = 0;
        while (k < rowSegments.Count)
        {
            if (TryEmitTable(body, rowSegments, k, page.Width, medianSize, out var next))
            {
                k = next;
                continue;
            }
            EmitTextRow(body, rowSegments[k], medianSize);
            k++;
        }
    }

    /// <summary>把多行文字项合并进同一个段落：行内按间隙补空格，跨行仅在中英文词间补一个空格（中文折行不补）。</summary>
    private static void AppendMergedRows(Paragraph p, List<List<PdfLayoutItem>> rows)
    {
        PdfLayoutItem? prev = null;
        foreach (var row in rows)
        {
            foreach (var it in row)
            {
                if (prev is not null && NeedSpaceAcrossRows(prev, it))
                    p.AppendChild(new Run(new Text(" ") { Space = SpaceProcessingModeValues.Preserve }));
                p.AppendChild(new Run(BuildRunProps(it), new Text(SanitizeXmlText(it.Text)) { Space = SpaceProcessingModeValues.Preserve }));
                prev = it;
            }
        }
    }

    /// <summary>合并段落时是否需要补空格：同一视觉行按横向间隙判断；换行时仅在中英文/数字之间补，避免中文出现多余空格。</summary>
    private static bool NeedSpaceAcrossRows(PdfLayoutItem prev, PdfLayoutItem next)
    {
        if (Math.Abs(next.Y - prev.Y) <= Math.Max(2.0, 0.5 * Math.Max(prev.Height, next.Height)))
            return NeedSpace(prev, next);

        var a = prev.Text.Length > 0 ? prev.Text[^1] : ' ';
        var b = next.Text.Length > 0 ? next.Text[0] : ' ';
        if (char.IsWhiteSpace(a) || char.IsWhiteSpace(b)) return false;
        if (a == '-') return false;                      // 英文连字符断行，不补空格
        if (IsCjk(a) || IsCjk(b)) return false;          // 中文折行不补空格
        return char.IsLetterOrDigit(a) && char.IsLetterOrDigit(b);
    }

    private static bool IsCjk(char c) =>
        (c >= 0x2E80 && c <= 0x9FFF) || (c >= 0x3000 && c <= 0x303F) || (c >= 0xFF00 && c <= 0xFFEF);

    /// <summary>块自带文字（无对应文字项时）→ 段落；标题块按 level 加样式。</summary>
    private static void AppendBlockText(Body body, PdfLayoutBlock block)
    {
        var text = SanitizeXmlText(block.Text);
        if (text.Length == 0) return;
        if (block.Kind.Equals("heading", StringComparison.OrdinalIgnoreCase))
        {
            var level = Math.Clamp(block.Level <= 0 ? 1 : block.Level, 1, 6);
            body.AppendChild(new Paragraph(
                new ParagraphProperties(new ParagraphStyleId { Val = "Heading" + level }),
                new Run(new Text(text) { Space = SpaceProcessingModeValues.Preserve })));
            return;
        }
        body.AppendChild(new Paragraph(new Run(new Text(text) { Space = SpaceProcessingModeValues.Preserve })));
    }

    /// <summary>
    /// 用 blocks[].rows 的逐单元格 bbox 生成真实 DOCX 表格：保留行列与列宽（pt→twip），
    /// 单元格内文字优先取 cell bbox 内的文字项（带字体/字号/下划线 run），取不到再用单元格纯文本。
    /// </summary>
    private static void AppendTableFromBlock(Body body, PdfLayoutBlock block, List<PdfLayoutItem> items, bool[] consumed)
    {
        var rows = block.Rows.Where(r => r.Count > 0).ToList();
        if (rows.Count == 0) return;

        var columns = rows.Max(r => r.Count);
        var widths = new int[columns];
        var fallbackWidth = block.Box is { Width: > 0 } box ? box.Width / columns : 80.0;
        for (var c = 0; c < columns; c++)
        {
            var w = rows.Where(r => c < r.Count && r[c].Box is not null)
                        .Select(r => r[c].Box!.Width)
                        .DefaultIfEmpty(0)
                        .Max();
            if (w <= 0) w = fallbackWidth;
            widths[c] = Math.Max(300, (int)Math.Round(w * 20)); // 1pt = 20 twip
        }

        var tbl = new Table(
            new TableProperties(
                new TableStyle { Val = "TableGrid" },
                new TableWidth { Width = "5000", Type = TableWidthUnitValues.Pct },
                new TableLayout { Type = TableLayoutValues.Fixed }),
            new TableGrid(widths.Select(w => new GridColumn { Width = w.ToString() })));

        // 先筛出落在表格区域内、尚未被消费的文字项（一次扫描），再分配给各单元格，避免逐格扫描整页文字
        var inTable = new List<int>();
        for (var i = 0; i < items.Count; i++)
        {
            if (consumed[i]) continue;
            if (block.Box is null || block.Box.ContainsItem(items[i])) inTable.Add(i);
        }

        for (var r = 0; r < rows.Count; r++)
        {
            var tr = new TableRow();
            for (var c = 0; c < columns; c++)
            {
                var cell = new TableCell(new TableCellProperties(
                    new TableCellWidth { Width = widths[c].ToString(), Type = TableWidthUnitValues.Dxa }));
                var cellItems = new List<PdfLayoutItem>();
                if (c < rows[r].Count && rows[r][c].Box is not null)
                {
                    var cellBox = rows[r][c].Box!;
                    foreach (var idx in inTable)
                    {
                        if (consumed[idx] || !cellBox.ContainsItem(items[idx])) continue;
                        cellItems.Add(items[idx]);
                        consumed[idx] = true;
                    }
                }

                if (cellItems.Count > 0)
                {
                    var cp = new Paragraph();
                    AppendMergedRows(cp, GroupRows(cellItems));
                    cell.AppendChild(cp);
                }
                else
                {
                    var text = c < rows[r].Count ? SanitizeXmlText(rows[r][c].Text) : string.Empty;
                    cell.AppendChild(new Paragraph(new Run(
                        new Text(text) { Space = SpaceProcessingModeValues.Preserve })));
                }
                tr.AppendChild(cell);
            }
            tbl.AppendChild(tr);
        }
        body.AppendChild(tbl);
        body.AppendChild(new Paragraph()); // 表后空段，避免与后续内容粘连

        // 兜底消费：单元格 bbox 未能覆盖（内边距/合并单元格）的文字项也要标记，避免页尾重复输出
        if (block.Box is not null)
        {
            for (var i = 0; i < items.Count; i++)
            {
                if (!consumed[i] && block.Box.ContainsItem(items[i])) consumed[i] = true;
            }
        }
    }

    /// <summary>依“非空行最大字号 ÷ 正文中位字号”判定标题层级（0=正文）。</summary>
    private static int HeadingLevel(double size, double median)
    {
        if (size <= 0 || median <= 0) return 0;
        var r = size / median;
        if (r >= 2.1) return 1;
        if (r >= 1.75) return 2;
        if (r >= 1.55) return 3;
        return 0;
    }

    /// <summary>
    /// 用页面水平矢量线启发式推断下划线：位于文字下方、长度与横向重叠匹配，排除页面边框/长表格线。
    /// 表格块内的网格线/文字直接跳过（避免把表格边框误判为下划线）；横线按 y 排序后按区间取候选，大文档不再 O(n×m)。
    /// </summary>
    private static void DetectUnderlines(PdfLayoutPage page)
    {
        if (page.Lines.Count == 0 || page.Items.Count == 0) return;

        var tableBoxes = page.Blocks.Where(b => b.IsTable && b.Box is not null).Select(b => b.Box!).ToList();

        var horiz = page.Lines
            .Where(l => Math.Abs(l.Y1 - l.Y2) <= 1.0)
            .Select(l => (Lo: Math.Min(l.X1, l.X2), Hi: Math.Max(l.X1, l.X2), Y: (l.Y1 + l.Y2) / 2))
            .Where(l => !tableBoxes.Any(b => b.Contains((l.Lo + l.Hi) / 2, l.Y, 0)))
            .OrderBy(l => l.Y)
            .ToList();
        if (horiz.Count == 0) return;
        var pageW = page.Width > 0 ? page.Width : 612;

        foreach (var it in page.Items)
        {
            if (it.Width <= 0 || it.Height <= 0) continue;
            if (tableBoxes.Any(b => b.ContainsItem(it, 0))) continue;
            var lo = it.Y + 0.55 * it.Height;
            var hi = it.Y + 1.45 * it.Height;
            for (var k = LowerBoundY(horiz, lo); k < horiz.Count && horiz[k].Y <= hi; k++)
            {
                var ln = horiz[k];
                var len = ln.Hi - ln.Lo;
                if (len > 0.85 * pageW) continue;                       // 页面边框/背景分隔线
                if (len < 0.5 * it.Width) continue;                     // 太短，覆盖不住该词
                if (len > 1.8 * it.Width + 20) continue;                // 太长，疑似表格线
                var overlap = Math.Min(ln.Hi, it.X + it.Width) - Math.Max(ln.Lo, it.X);
                if (overlap <= 0 || overlap < 0.6 * it.Width) continue; // 横向重叠不足
                it.Underline = true;
                break;
            }
        }
    }

    /// <summary>在按 y 升序的横线列表中定位首个 y ≥ 目标值的下标（二分查找）。</summary>
    private static int LowerBoundY(List<(double Lo, double Hi, double Y)> lines, double y)
    {
        int lo = 0, hi = lines.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (lines[mid].Y < y) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    /// <summary>
    /// 构造 run 属性：字体族 → 粗/斜体 → 字号（半磅，clamp 8..400）→ 下划线。
    /// 子元素顺序必须符合 CT_RPr 架构（rFonts, b, i, sz, szCs, u），否则 Word 会忽略整段格式（字号丢失）。
    /// </summary>
    private static RunProperties BuildRunProps(PdfLayoutItem it, bool forceBold = false)
    {
        var rpr = new RunProperties();

        var (family, bold, italic) = MapFont(it.FontName);
        if (!string.IsNullOrEmpty(family))
            rpr.AppendChild(new RunFonts { Ascii = family, HighAnsi = family, EastAsia = family, ComplexScript = family });
        if (bold || forceBold) rpr.AppendChild(new Bold());
        if (italic) rpr.AppendChild(new Italic());

        var half = (int)Math.Round(it.FontSize * 2);
        if (half > 0)
        {
            half = Math.Clamp(half, 8, 400);
            rpr.AppendChild(new FontSize { Val = half.ToString() });
            rpr.AppendChild(new FontSizeComplexScript { Val = half.ToString() });
        }

        if (it.Underline) rpr.AppendChild(new Underline { Val = UnderlineValues.Single });
        return rpr;
    }

    /// <summary>PDF 字体名 → (DOCX 字体族, 粗体, 斜体)：去子集前缀与样式词，并做常见别名映射。</summary>
    private static (string Family, bool Bold, bool Italic) MapFont(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Equals("OCR", StringComparison.OrdinalIgnoreCase))
            return (string.Empty, false, false);

        var n = name;
        if (n.Length > 7 && n[6] == '+') n = n[7..]; // 去除子集前缀，如 ABCDEF+SimSun

        var bold = n.Contains("Bold", StringComparison.OrdinalIgnoreCase)
                   || n.Contains("Black", StringComparison.OrdinalIgnoreCase)
                   || n.Contains("Heavy", StringComparison.OrdinalIgnoreCase);
        var italic = n.Contains("Italic", StringComparison.OrdinalIgnoreCase)
                     || n.Contains("Oblique", StringComparison.OrdinalIgnoreCase);

        var baseName = Regex.Replace(n.Replace('-', ' ').Replace('_', ' '), @"\s+", " ").Trim();
        baseName = Regex.Replace(baseName, @"\b(Bold|Semibold|Semi|Black|Heavy|Italic|Oblique|Regular|Light|Medium|Thin)\b", " ", RegexOptions.IgnoreCase);
        baseName = Regex.Replace(baseName, @"\s+", " ").Trim();

        var key = baseName.ToLowerInvariant();
        var family = key switch
        {
            var s when s.StartsWith("dejavuserif") => "Times New Roman",
            var s when s.StartsWith("dejavusans") => "Arial",
            var s when s.StartsWith("dejavumono") => "Consolas",
            var s when s.Contains("timesnewroman") => "Times New Roman",
            var s when s.Contains("arial") => "Arial",
            var s when s.Contains("courier") => "Courier New",
            _ => string.IsNullOrEmpty(baseName) ? string.Empty : baseName,
        };
        return (family, bold, italic);
    }

    private static void EnsureParentDir(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
    }

    private static bool IsTableSeparator(string line)
    {
        var t = line.Trim();
        return t.StartsWith('|') && Regex.IsMatch(t, @"^\|(\s*:?-{2,}:?\s*\|)+$");
    }

    private static string[] SplitTableRow(string line)
    {
        var t = line.Trim();
        if (t.StartsWith('|')) t = t[1..];
        if (t.EndsWith('|')) t = t[..^1];
        return t.Split('|').Select(c => c.Trim()).ToArray();
    }

    private static bool IsPlainTextLine(string line)
    {
        var t = line.Trim();
        if (t.Length == 0) return false;
        var s = line.TrimStart();
        if (s.StartsWith('|') || s.StartsWith('>') || s.StartsWith("```", StringComparison.Ordinal)) return false;
        if (Regex.IsMatch(t, @"^(#{1,6})\s+")) return false;
        if (Regex.IsMatch(t, @"^([-*+])\s+")) return false;
        if (Regex.IsMatch(t, @"^\d+[.)]\s+")) return false;
        if (Regex.IsMatch(t, @"^(-{3,}|\*{3,}|_{3,})$")) return false;
        return true;
    }

    // ===== Markdown → Open Xml 元素 =====

    private static readonly Regex MdInline = new(
        @"(\*\*(?<b>.+?)\*\*)|(\*(?<i>.+?)\*)|(~~(?<s>.+?)~~)|(`(?<c>[^`]+?)`)|(\[(?<t>[^\]]+)\]\((?<u>[^)]*)\))",
        RegexOptions.Compiled);

    private static string SanitizeXmlText(string s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            if (ch == '\t' || ch == '\n' || ch >= ' ') sb.Append(ch);
        }
        return sb.ToString();
    }

    private static void AppendHeading(Body body, int level, string text)
    {
        var p = new Paragraph(new ParagraphProperties(new ParagraphStyleId { Val = "Heading" + Math.Clamp(level, 1, 6) }));
        AppendInlineRuns(p, text);
        body.AppendChild(p);
    }

    private static void AppendParagraph(Body body, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var p = new Paragraph();
        AppendInlineRuns(p, text);
        body.AppendChild(p);
    }

    private static void AppendListItem(Body body, int numberingId, string text)
    {
        var p = new Paragraph(new ParagraphProperties(
            new ParagraphStyleId { Val = "ListParagraph" },
            new NumberingProperties(new NumberingLevelReference { Val = 0 }, new NumberingId { Val = numberingId })));
        AppendInlineRuns(p, text);
        body.AppendChild(p);
    }

    private static void AppendQuote(Body body, string text)
    {
        var p = new Paragraph(new ParagraphProperties(new Indentation { Left = "720" }));
        p.AppendChild(new Run(
            new RunProperties(new Italic(), new Color { Val = "666666" }),
            new Text(SanitizeXmlText(text)) { Space = SpaceProcessingModeValues.Preserve }));
        body.AppendChild(p);
    }

    private static void AppendCodeParagraphs(Body body, IEnumerable<string> codeLines)
    {
        foreach (var line in codeLines)
        {
            var p = new Paragraph(new ParagraphProperties(
                new Shading { Val = ShadingPatternValues.Clear, Fill = "F2F2F2" }));
            p.AppendChild(new Run(
                new RunProperties(new RunFonts { Ascii = "Consolas", HighAnsi = "Consolas", EastAsia = "Consolas" }, new FontSize { Val = "20" }),
                new Text(SanitizeXmlText(line)) { Space = SpaceProcessingModeValues.Preserve }));
            body.AppendChild(p);
        }
    }

    private static void AppendRule(Body body)
    {
        var p = new Paragraph(new ParagraphProperties(
            new ParagraphBorders(new BottomBorder { Val = BorderValues.Single, Size = 6, Color = "999999", Space = 1 })));
        body.AppendChild(p);
    }

    private static void AppendTable(Body body, List<string[]> rows)
    {
        if (rows.Count == 0) return;
        var columns = rows.Max(r => r.Length);
        var tbl = new Table(new TableProperties(
            new TableStyle { Val = "TableGrid" },
            new TableWidth { Width = "5000", Type = TableWidthUnitValues.Pct }));
        for (var r = 0; r < rows.Count; r++)
        {
            var tr = new TableRow();
            for (var c = 0; c < columns; c++)
            {
                var cellText = c < rows[r].Length ? rows[r][c] : string.Empty;
                var cellPara = new Paragraph();
                if (r == 0)
                {
                    cellPara.AppendChild(new Run(
                        new RunProperties(new Bold()),
                        new Text(SanitizeXmlText(cellText)) { Space = SpaceProcessingModeValues.Preserve }));
                }
                else
                {
                    AppendInlineRuns(cellPara, cellText);
                }
                tr.AppendChild(new TableCell(cellPara));
            }
            tbl.AppendChild(tr);
        }
        body.AppendChild(tbl);
        body.AppendChild(new Paragraph()); // 表格后补空段，避免与后续内容粘连
    }

    private static void AppendInlineRuns(Paragraph p, string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var pos = 0;
        foreach (Match m in MdInline.Matches(text))
        {
            if (m.Index > pos) p.AppendChild(PlainRun(text[pos..m.Index]));
            var rpr = new RunProperties();
            string value;
            if (m.Groups["b"].Success) { rpr.AppendChild(new Bold()); value = m.Groups["b"].Value; }
            else if (m.Groups["i"].Success) { rpr.AppendChild(new Italic()); value = m.Groups["i"].Value; }
            else if (m.Groups["s"].Success) { rpr.AppendChild(new Strike()); value = m.Groups["s"].Value; }
            else if (m.Groups["c"].Success)
            {
                rpr.AppendChild(new RunFonts { Ascii = "Consolas", HighAnsi = "Consolas", EastAsia = "Consolas" });
                value = m.Groups["c"].Value;
            }
            else { value = m.Groups["t"].Value; } // 链接：仅保留可见文字
            p.AppendChild(new Run(rpr, new Text(SanitizeXmlText(value)) { Space = SpaceProcessingModeValues.Preserve }));
            pos = m.Index + m.Length;
        }
        if (pos < text.Length) p.AppendChild(PlainRun(text[pos..]));
    }

    private static Run PlainRun(string text) =>
        new(new Text(SanitizeXmlText(text)) { Space = SpaceProcessingModeValues.Preserve });

    /// <summary>写入 styles.xml：docDefaults + Normal/Title/Heading1..6/ListParagraph/TableGrid。</summary>
    private static void AddStylesPart(MainDocumentPart main)
    {
        var part = main.AddNewPart<StyleDefinitionsPart>();
        var styles = new Styles();

        styles.AppendChild(new DocDefaults(
            new RunPropertiesDefault(
                new RunPropertiesBaseStyle(
                    new RunFonts { Ascii = "Calibri", HighAnsi = "Calibri", EastAsia = "Microsoft YaHei", ComplexScript = "Calibri" },
                    new FontSize { Val = "22" },
                    new FontSizeComplexScript { Val = "22" })),
            new ParagraphPropertiesDefault()));

        styles.AppendChild(new Style(new StyleName { Val = "Normal" }, new PrimaryStyle())
        { Type = StyleValues.Paragraph, StyleId = "Normal", Default = true });

        styles.AppendChild(new Style(
            new StyleName { Val = "Title" },
            new BasedOn { Val = "Normal" },
            new NextParagraphStyle { Val = "Normal" },
            new StyleParagraphProperties(new SpacingBetweenLines { After = "240" }),
            new StyleRunProperties(new Bold(), new FontSize { Val = "40" }, new FontSizeComplexScript { Val = "40" }))
        { Type = StyleValues.Paragraph, StyleId = "Title" });

        var headingSizes = new[] { "32", "28", "26", "24", "22", "22" };
        for (var i = 1; i <= 6; i++)
        {
            styles.AppendChild(new Style(
                new StyleName { Val = "heading " + i },
                new BasedOn { Val = "Normal" },
                new NextParagraphStyle { Val = "Normal" },
                new StyleParagraphProperties(
                    new KeepNext(),
                    new SpacingBetweenLines { Before = "240", After = "60" },
                    new OutlineLevel { Val = i - 1 }),
                new StyleRunProperties(new Bold(), new FontSize { Val = headingSizes[i - 1] }, new FontSizeComplexScript { Val = headingSizes[i - 1] }))
            { Type = StyleValues.Paragraph, StyleId = "Heading" + i });
        }

        styles.AppendChild(new Style(
            new StyleName { Val = "List Paragraph" },
            new BasedOn { Val = "Normal" },
            new StyleParagraphProperties(new SpacingBetweenLines { After = "60" }, new Indentation { Left = "720", Hanging = "360" }))
        { Type = StyleValues.Paragraph, StyleId = "ListParagraph" });

        styles.AppendChild(new Style(
            new StyleName { Val = "Table Grid" },
            new StyleTableProperties(new TableBorders(
                new TopBorder { Val = BorderValues.Single, Size = 4, Color = "808080" },
                new LeftBorder { Val = BorderValues.Single, Size = 4, Color = "808080" },
                new BottomBorder { Val = BorderValues.Single, Size = 4, Color = "808080" },
                new RightBorder { Val = BorderValues.Single, Size = 4, Color = "808080" },
                new InsideHorizontalBorder { Val = BorderValues.Single, Size = 4, Color = "808080" },
                new InsideVerticalBorder { Val = BorderValues.Single, Size = 4, Color = "808080" })))
        { Type = StyleValues.Table, StyleId = "TableGrid" });

        part.Styles = styles;
    }

    /// <summary>写入 numbering.xml：1=无序（•），2=有序（1.）。</summary>
    private static void AddNumberingPart(MainDocumentPart main)
    {
        var part = main.AddNewPart<NumberingDefinitionsPart>();
        var numbering = new Numbering();

        numbering.AppendChild(new AbstractNum(
            new MultiLevelType { Val = MultiLevelValues.HybridMultilevel },
            new Level(
                new NumberingFormat { Val = NumberFormatValues.Bullet },
                new LevelText { Val = "\u2022" },
                new LevelJustification { Val = LevelJustificationValues.Left },
                new PreviousParagraphProperties(new Indentation { Left = "720", Hanging = "360" }),
                new RunProperties(new RunFonts { Ascii = "Symbol", HighAnsi = "Symbol" }))
            { LevelIndex = 0 })
        { AbstractNumberId = 0 });

        numbering.AppendChild(new AbstractNum(
            new MultiLevelType { Val = MultiLevelValues.HybridMultilevel },
            new Level(
                new NumberingFormat { Val = NumberFormatValues.Decimal },
                new LevelText { Val = "%1." },
                new LevelJustification { Val = LevelJustificationValues.Left },
                new PreviousParagraphProperties(new Indentation { Left = "720", Hanging = "360" }))
            { LevelIndex = 0 })
        { AbstractNumberId = 1 });

        numbering.AppendChild(new NumberingInstance(new AbstractNumId { Val = 0 }) { NumberID = 1 });
        numbering.AppendChild(new NumberingInstance(new AbstractNumId { Val = 1 }) { NumberID = 2 });

        part.Numbering = numbering;
    }

    // ========== PDF (最小实现：不依赖第三方库，只输出可打开的文本 A4 PDF) ==========

    private static readonly Regex PdfTextClean = new(@"[\x00-\x08\x0B-\x1F\x7F]", RegexOptions.Compiled);

    public Task<string> PdfExtractTextAsync(string pdfPath, CancellationToken ct = default)
    {
        _logger.Information("PDF 简易文本提取：{Path}", pdfPath);
        // 极简：提取所有 BT ... ET 内的 (xxx) Tj / [(x)(y)] TJ 字面字符串（无压缩、无编码映射）
        var raw = File.ReadAllBytes(pdfPath);
        var sb = new StringBuilder();
        var s = Encoding.Latin1.GetString(raw);
        // 抓 BT...ET 块
        var btMatches = Regex.Matches(s, @"BT\s*(.+?)\s*ET", RegexOptions.Singleline);
        foreach (Match m in btMatches)
        {
            var block = m.Groups[1].Value;
            // Tj: (text) Tj
            foreach (Match tj in Regex.Matches(block, @"\(((?:\\.|[^\\()])*)\)\s*Tj"))
            {
                sb.Append(UnescapePdfLiteral(tj.Groups[1].Value));
            }
            // TJ: [(one) 50 (two)] TJ
            foreach (Match tj in Regex.Matches(block, @"\[([^\]]*)\]\s*TJ"))
            {
                var inner = tj.Groups[1].Value;
                foreach (Match lit in Regex.Matches(inner, @"\(((?:\\.|[^\\()])*)\)"))
                {
                    sb.Append(UnescapePdfLiteral(lit.Groups[1].Value));
                }
            }
            sb.AppendLine();
        }
        var txt = PdfTextClean.Replace(sb.ToString(), " ");
        return Task.FromResult(txt);
    }

    private static string UnescapePdfLiteral(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '\\' && i + 1 < s.Length)
            {
                i++;
                var n = s[i];
                sb.Append(n switch
                {
                    'n' => '\n',
                    'r' => '\r',
                    't' => '\t',
                    'b' => '\b',
                    'f' => '\f',
                    '(' => '(',
                    ')' => ')',
                    '\\' => '\\',
                    _ => n
                });
            }
            else sb.Append(c);
        }
        return sb.ToString();
    }

    public async Task WriteSimplePdfFromLinesAsync(string outPdf, IEnumerable<string> lines, string title = "", CancellationToken ct = default)
    {
        _logger.Information("写出文本型 PDF：{Path}", outPdf);
        await Task.Yield();

        // A4: 595 x 842 pt; 边距 50; 每行高度 14; 每字符约 6 pt (Helv 10 非 CID)
        // 非 ASCII 字符在 Helv 标准字体下会丢失；将中文等用 "?" 代替（保留换行），保证 PDF 至少可打开。
        const int PageW = 595, PageH = 842;
        const int MarginL = 50, MarginR = 50, MarginT = 60, MarginB = 60;
        const int LineH = 14;
        const int CharPtX = 6;
        int maxPerLine = (PageW - MarginL - MarginR) / CharPtX;
        int maxLinesPerPage = (PageH - MarginT - MarginB) / LineH;

        var flatLines = new List<string>();
        if (!string.IsNullOrWhiteSpace(title))
        {
            flatLines.Add($"==== {title.Trim()} ====");
            flatLines.Add(string.Empty);
        }
        foreach (var ln in lines ?? Enumerable.Empty<string>())
        {
            var safe = ln ?? string.Empty;
            // 折叠非 ASCII 为 "?" 以避免标准 Helv 字体无法显示
            var sb = new StringBuilder(safe.Length);
            foreach (var ch in safe)
            {
                if (ch < 0x20 || ch == '\r' || ch == '\n') continue;
                if (ch < 0x7F || ch == '　') sb.Append(ch < 0x7F ? ch : ' ');
                else sb.Append('?');
            }
            var line = sb.ToString();
            if (line.Length <= maxPerLine) { flatLines.Add(line); continue; }
            for (int i = 0; i < line.Length; i += maxPerLine)
            {
                var sub = i + maxPerLine <= line.Length ? line.Substring(i, maxPerLine) : line[i..];
                flatLines.Add(sub);
            }
        }
        if (flatLines.Count == 0) flatLines.Add(string.Empty);

        var totalPages = (int)Math.Ceiling(flatLines.Count / (double)maxLinesPerPage);

        using var fs = new FileStream(outPdf, FileMode.Create, FileAccess.ReadWrite);
        using var wr = new StreamWriter(fs, new UTF8Encoding(false), leaveOpen: true) { NewLine = "\n" };
        wr.Write("%PDF-1.4\n%\xe2\xe3\xcf\xd3\n");
        wr.Flush();

        var objects = new List<long>(); // 对象索引 -> 文件偏移
        long offset() => fs.Position;

        void WriteObjHeader(int id)
        {
            wr.Flush();
            objects.Add(offset());
            wr.Write($"{id} 0 obj\n");
        }

        // 对象 1: Catalog
        WriteObjHeader(1);
        wr.Write($"<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");

        // 对象 2: Pages
        WriteObjHeader(2);
        var kids = new StringBuilder();
        for (int p = 1; p <= totalPages; p++) kids.Append($" {2 + p} 0 R");
        wr.Write($"<< /Type /Pages /Kids [{kids} ] /Count {totalPages} >>\nendobj\n");

        // 对象 3..N: 每页 Page + 内容流
        for (int p = 0; p < totalPages; p++)
        {
            var pageId = 3 + p;
            var contentId = 3 + totalPages + p;
            // 页面
            WriteObjHeader(pageId);
            wr.Write($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {PageW} {PageH}] /Resources << /Font << /F1 {3 + 2 * totalPages} 0 R >> >> /Contents {contentId} 0 R >>\nendobj\n");
        }

        // 内容流
        for (int p = 0; p < totalPages; p++)
        {
            var contentId = 3 + totalPages + p;
            // 先把 stream 内容写临时 buffer，以确定长度
            using var ms = new MemoryStream();
            using var sw = new StreamWriter(ms, new UTF8Encoding(false), leaveOpen: true) { NewLine = "\n" };
            sw.Write("BT\n");
            sw.Write($"/F1 10 Tf\n");
            int startLine = p * maxLinesPerPage;
            for (int i = 0; i < maxLinesPerPage && startLine + i < flatLines.Count; i++)
            {
                var y = PageH - MarginT - i * LineH;
                var txt = flatLines[startLine + i];
                var pdfLit = ToPdfLiteral(txt);
                sw.Write($"1 0 0 1 {MarginL} {y} Tm\n");
                sw.Write($"{pdfLit} Tj\n");
            }
            sw.Write("ET\n");
            sw.Flush();

            var buf = ms.ToArray();
            WriteObjHeader(contentId);
            wr.Write($"<< /Length {buf.Length} >>\nstream\n");
            wr.Flush();
            fs.Write(buf, 0, buf.Length);
            wr.Write("\nendstream\nendobj\n");
        }

        // Font: Helvetica
        WriteObjHeader(3 + 2 * totalPages);
        wr.Write("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>\nendobj\n");

        // xref
        wr.Flush();
        var xrefPos = offset();
        var objCount = objects.Count + 1;
        wr.Write($"xref\n0 {objCount}\n");
        wr.Write("0000000000 65535 f \n");
        foreach (var off in objects)
        {
            wr.Write($"{off:0000000000} 00000 n \n");
        }
        wr.Write($"trailer\n<< /Size {objCount} /Root 1 0 R >>\nstartxref\n{xrefPos}\n%%EOF\n");
        wr.Flush();
    }

    private static string ToPdfLiteral(string s)
    {
        // 转义 () 和 \
        var sb = new StringBuilder(s.Length + 2);
        sb.Append('(');
        foreach (var ch in s)
        {
            if (ch == '(') sb.Append("\\(");
            else if (ch == ')') sb.Append("\\)");
            else if (ch == '\\') sb.Append("\\\\");
            else if (ch >= 0x20 && ch < 0x7F) sb.Append(ch);
        }
        sb.Append(')');
        return sb.ToString();
    }

    // ========== EPUB → 可打印 HTML（供「EPUB → PDF」） ==========

    /// <summary>
    /// EPUB → 可打印 HTML 片段：用 VersOne.Epub 按 spine 阅读顺序读取章节，
    /// HtmlAgilityPack 取出 body 并剥离脚本/样式/SVG/媒体引用（epub 内部资源无法在打印页面定位）。
    /// 仅保留正文结构，样式由调用方的打印模板统一提供（中文排版由 WebView2 + 系统字体保证）。
    /// </summary>
    public async Task<string> EpubToHtmlAsync(string epubPath, CancellationToken ct = default)
    {
        _logger.Information("EPUB 提取正文：{Path}", epubPath);
        if (!File.Exists(epubPath)) throw new FileNotFoundException("输入文件不存在：" + epubPath);

        var book = await Task.Run(() => VersOne.Epub.EpubReader.ReadBookAsync(epubPath), ct).ConfigureAwait(false);
        if (book is null) throw new InvalidOperationException("无法读取该 EPUB（文件损坏或不是有效的 EPUB 2/3）。");

        var sb = new StringBuilder();
        var chapters = 0;
        foreach (var chapter in book.ReadingOrder ?? new List<VersOne.Epub.EpubLocalTextContentFile>())
        {
            ct.ThrowIfCancellationRequested();
            if (chapter is null) continue;
            var html = ToPrintableEpubBody(chapter.Content);
            if (html.Length == 0) continue;
            sb.Append(html).Append('\n');
            chapters++;
        }

        if (sb.Length == 0) throw new InvalidOperationException("EPUB 内没有可打印的正文内容。");
        _logger.Information("EPUB 正文提取完成：{Path}（{Chapters} 章，{Chars} 字符）", epubPath, chapters, sb.Length);
        return sb.ToString();
    }

    /// <summary>章节 XHTML → 可打印 HTML 片段（取 body 内部，去掉脚本/样式/SVG/图片/音视频节点）。</summary>
    private static string ToPrintableEpubBody(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        var doc = new HtmlAgilityPack.HtmlDocument();
        doc.LoadHtml(html);
        var body = doc.DocumentNode.SelectSingleNode("//body") ?? doc.DocumentNode;

        var discard = body.Descendants()
            .Where(n => n.NodeType == HtmlAgilityPack.HtmlNodeType.Element
                        && n.Name.ToLowerInvariant() is "script" or "style" or "svg" or "img" or "video" or "audio")
            .ToList();
        foreach (var node in discard)
        {
            if (node.ParentNode is not null) node.Remove();
        }
        return body.InnerHtml.Trim();
    }

    // ========== FFmpeg ==========

    /// <summary>当前实际生效的 ffmpeg.exe 路径（委托 FfmpegLocator：用户设置 → PATH/常见位置 → Assets 兜底）。</summary>
    public string? LocateFfmpeg() => _ffmpeg.Resolve();

    public async Task<string> ConvertToMp4Async(string input, string output, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var ffmpeg = _ffmpeg.Resolve()
            ?? throw new FileNotFoundException("未检测到 ffmpeg.exe。请在本页「FFmpeg 设置」指定外部 ffmpeg.exe 路径，或安装 ffmpeg 并加入系统 PATH。");
        if (!File.Exists(input)) throw new FileNotFoundException("输入文件不存在：" + input);
        _logger.Information("开始转码：{Input} -> {Output}", input, output);

        Directory.CreateDirectory(Path.GetDirectoryName(output) ?? ".");
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var proc = new Process();
        proc.StartInfo = new ProcessStartInfo
        {
            FileName = ffmpeg,
            Arguments = $"-hide_banner -nostdin -y -i \"{input}\" -c:v libx264 -preset veryfast -crf 23 -c:a aac -b:a 192k -movflags +faststart \"{output}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        proc.EnableRaisingEvents = true;

        double durationSec = 0;

        proc.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrEmpty(e.Data)) return;
            var line = e.Data;
            try
            {
                // Duration: 00:00:10.12
                if (line.Contains("Duration:", StringComparison.Ordinal))
                {
                    var m = Regex.Match(line, @"Duration:\s*(\d+):(\d+):([\d.]+)");
                    if (m.Success && int.TryParse(m.Groups[1].Value, out var h) && int.TryParse(m.Groups[2].Value, out var min) && double.TryParse(m.Groups[3].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var sec))
                    {
                        durationSec = h * 3600 + min * 60 + sec;
                        _logger.Information("视频总时长：{Dur}s", durationSec);
                    }
                }
                // out_time_ms=... 或 time=00:00:01.00
                Match tm;
                if ((tm = Regex.Match(line, @"time=(\d+):(\d+):([\d.]+)")).Success
                    && int.TryParse(tm.Groups[1].Value, out var th) && int.TryParse(tm.Groups[2].Value, out var tmin)
                    && double.TryParse(tm.Groups[3].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var tsec))
                {
                    var cur = th * 3600 + tmin * 60 + tsec;
                    if (durationSec > 0) progress?.Report(Math.Clamp(cur / durationSec, 0, 0.995));
                }
            }
            catch { }
        };

        proc.Exited += (_, _) =>
        {
            if (proc.ExitCode == 0 && File.Exists(output))
            {
                progress?.Report(1.0);
                tcs.TrySetResult(output);
            }
            else tcs.TrySetException(new InvalidOperationException($"ffmpeg 退出码 {proc.ExitCode}。请确认输入是受支持的视频格式。"));
        };

        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            tcs.TrySetCanceled(ct);
        });

        proc.Start();
        proc.BeginErrorReadLine();
        proc.BeginOutputReadLine();
        return await tcs.Task;
    }

    // ========== 通用音视频格式转换 ==========

    /// <summary>通用音视频/图片格式转换：按输出扩展名自动选择 ffmpeg 编码参数。</summary>
    public async Task<string> ConvertMediaAsync(string input, string output, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var ffmpeg = _ffmpeg.Resolve()
            ?? throw new FileNotFoundException("未检测到 ffmpeg.exe。请在本页「FFmpeg 设置」指定外部 ffmpeg.exe 路径，或安装 ffmpeg 并加入系统 PATH。");
        if (!File.Exists(input)) throw new FileNotFoundException("输入文件不存在：" + input);

        var ext = Path.GetExtension(output).ToLowerInvariant();
        var codecArgs = ext switch
        {
            // 纯音频输出（去掉视频流）
            ".mp3" => "-vn -c:a libmp3lame -b:a 320k",
            ".flac" => "-vn -c:a flac",
            ".wav" => "-vn -c:a pcm_s16le",
            ".aac" => "-vn -c:a aac -b:a 256k",
            ".m4a" => "-vn -c:a aac -b:a 256k",
            ".ogg" => "-vn -c:a libvorbis -q:a 6",
            ".opus" => "-vn -c:a libopus -b:a 128k",
            ".wma" => "-vn -c:a wmav2 -b:a 192k",
            // 视频输出
            ".avi" => "-c:v mpeg4 -q:v 5 -c:a libmp3lame -b:a 192k",
            ".mkv" => "-c:v libx264 -preset veryfast -crf 23 -c:a aac -b:a 192k",
            ".webm" => "-c:v libvpx-vp9 -crf 32 -b:v 0 -c:a libopus -b:a 128k",
            ".mov" => "-c:v libx264 -preset veryfast -crf 23 -c:a aac -b:a 192k",
            ".gif" => "-vf fps=12,scale=480:-1 -an",
            _ => "-c:v libx264 -preset veryfast -crf 23 -c:a aac -b:a 192k -movflags +faststart",
        };
        _logger.Information("音视频转换：{Input} -> {Output}（目标 {Ext}）", input, output, ext);

        Directory.CreateDirectory(Path.GetDirectoryName(output) ?? ".");
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var proc = new Process();
        proc.StartInfo = new ProcessStartInfo
        {
            FileName = ffmpeg,
            Arguments = $"-hide_banner -nostdin -y -i \"{input}\" {codecArgs} \"{output}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        proc.EnableRaisingEvents = true;

        double durationSec = 0;
        proc.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrEmpty(e.Data)) return;
            var line = e.Data;
            try
            {
                if (line.Contains("Duration:", StringComparison.Ordinal))
                {
                    var m = Regex.Match(line, @"Duration:\s*(\d+):(\d+):([\d.]+)");
                    if (m.Success && int.TryParse(m.Groups[1].Value, out var h)
                        && int.TryParse(m.Groups[2].Value, out var min)
                        && double.TryParse(m.Groups[3].Value, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var sec))
                    {
                        durationSec = h * 3600 + min * 60 + sec;
                    }
                }
                var tm = Regex.Match(line, @"time=(\d+):(\d+):([\d.]+)");
                if (tm.Success && int.TryParse(tm.Groups[1].Value, out var th)
                    && int.TryParse(tm.Groups[2].Value, out var tmin)
                    && double.TryParse(tm.Groups[3].Value, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var tsec))
                {
                    var cur = th * 3600 + tmin * 60 + tsec;
                    if (durationSec > 0) progress?.Report(Math.Clamp(cur / durationSec, 0, 0.995));
                }
            }
            catch { }
        };

        proc.Exited += (_, _) =>
        {
            if (proc.ExitCode == 0 && File.Exists(output))
            {
                progress?.Report(1.0);
                tcs.TrySetResult(output);
            }
            else
            {
                tcs.TrySetException(new InvalidOperationException($"ffmpeg 退出码 {proc.ExitCode}。请确认输入格式受支持、目标格式所需编码器可用。"));
            }
        };

        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            tcs.TrySetCanceled(ct);
        });

        proc.Start();
        proc.BeginErrorReadLine();
        proc.BeginOutputReadLine();
        return await tcs.Task;
    }

    // ========== NCM → MP3/FLAC ==========

    /// <summary>转换 .ncm 为 .mp3 / .flac（个人格式转换；输出目录缺省为源文件所在目录）。</summary>
    public async Task<NcmConvertResult> ConvertNcmAsync(string ncmPath, string? outputDir = null, CancellationToken ct = default)
    {
        _logger.Information("NCM 转换：{Path} -> {Dir}", ncmPath, outputDir ?? "(源目录)");
        return await NcmConverter.ConvertAsync(ncmPath, outputDir, ct);
    }

    // ========== HTTP Range 分块下载 ==========

    public async Task<string> DownloadHttpRangeAsync(string url, string savePath, int concurrency = 64, long chunkSize = 4 * 1024 * 1024, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url)) throw new ArgumentException("URL 不能为空", nameof(url));
        if (concurrency < 1) concurrency = 1;
        if (chunkSize < 64 * 1024) chunkSize = 64 * 1024;
        _logger.Information("Range 下载：{Url} -> {Save} 并发={C} 块={ChunkSize}", url, savePath, concurrency, chunkSize);
        Directory.CreateDirectory(Path.GetDirectoryName(savePath) ?? ".");

        // HEAD / GET 0-0 拿 Content-Length 与 Accept-Ranges
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
        using var resp0 = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        long total = 0;
        bool supportsRange = resp0.Headers.Contains("Content-Range");
        if (supportsRange)
        {
            var cr = resp0.Content.Headers.ContentRange;
            total = cr?.Length ?? 0;
        }
        if (total <= 0)
        {
            // 退化：单线程直下
            _logger.Information("服务器不支持 Range，回退为整文件下载…");
            progress?.Report(0);
            using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            total = resp.Content.Headers.ContentLength ?? 0;
            await using var fs = File.Create(savePath);
            var buf = new byte[128 * 1024];
            long received = 0;
            var s = await resp.Content.ReadAsStreamAsync(ct);
            int n;
            while ((n = await s.ReadAsync(buf, 0, buf.Length, ct)) > 0)
            {
                await fs.WriteAsync(buf, 0, n, ct);
                received += n;
                if (total > 0) progress?.Report(Math.Clamp((double)received / total, 0, 1));
            }
            if (total <= 0) progress?.Report(1.0);
            return savePath;
        }

        // 分块
        var chunks = new List<(long start, long end)>();
        for (long pos = 0; pos < total; pos += chunkSize + 1)
        {
            var end = Math.Min(pos + chunkSize, total - 1);
            chunks.Add((pos, end));
        }
        progress?.Report(0);

        var tmpDir = Path.Combine(Path.GetTempPath(), $"aitoolbox_dl_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            using var sem = new SemaphoreSlim(concurrency, concurrency);
            long totalReceived = 0;
            var tasks = chunks.Select(async c =>
            {
                await sem.WaitAsync(ct);
                try
                {
                    var idx = chunks.IndexOf(c);
                    var chunkPath = Path.Combine(tmpDir, $"chunk_{idx:000000}.part");
                    using var req2 = new HttpRequestMessage(HttpMethod.Get, url);
                    req2.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(c.start, c.end);
                    using var resp = await _http.SendAsync(req2, HttpCompletionOption.ResponseContentRead, ct);
                    resp.EnsureSuccessStatusCode();
                    var data = await resp.Content.ReadAsByteArrayAsync(ct);
                    await File.WriteAllBytesAsync(chunkPath, data, ct);
                    Interlocked.Add(ref totalReceived, data.Length);
                    progress?.Report(Math.Clamp((double)totalReceived / total, 0, 0.999));
                    return (idx, chunkPath, size: data.Length);
                }
                finally
                {
                    sem.Release();
                }
            });
            var results = await Task.WhenAll(tasks);
            // 合并
            await using var fs = File.Create(savePath);
            foreach (var (idx, chunkPath, _) in results.OrderBy(r => r.idx))
            {
                await using var chunk = File.OpenRead(chunkPath);
                await chunk.CopyToAsync(fs, 81920, ct);
            }
            progress?.Report(1.0);
            _logger.Information("Range 下载并合并完成：{Save}，{Len} B", savePath, total);
            return savePath;
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }
}
