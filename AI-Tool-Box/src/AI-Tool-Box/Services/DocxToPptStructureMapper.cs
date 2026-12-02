using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using HtmlAgilityPack;

namespace AI_Tool_Box.Services;

/// <summary>
/// 把 OfficeImportService 导出的 Word HTML 按标题层级映射为演示文稿：
/// h1 → 章节开场页，h2 → 内容页，正文 / 列表 / 表格 / 图片按顺序进入当前页。
/// </summary>
public static class DocxToPptStructureMapper
{
    public sealed record MapResult(string Html, int SlideCount, IReadOnlyList<string> Warnings);

    private static readonly HashSet<string> BlockTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "h1", "h2", "h3", "h4", "p", "ul", "ol", "table", "img", "blockquote", "pre"
    };

    private const int MaxBlocksPerSlide = 6;

    private sealed class Slide
    {
        public string Title = "";
        public int Level;
        public List<HtmlNode> Blocks = new();
    }

    public static MapResult Map(string docxHtml, string documentTitle)
    {
        var warnings = new List<string>();
        var slides = new List<Slide>();

        var html = docxHtml ?? string.Empty;
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        var body = doc.DocumentNode.SelectSingleNode("//body") ?? doc.DocumentNode;

        var blocks = new List<HtmlNode>();
        foreach (var node in body.Descendants())
        {
            if (!BlockTags.Contains(node.Name)) continue;
            // 列表 / 表格内部的节点由外层完整块承载，避免重复。
            if (node.Ancestors().Any(a => a.Name is "table" or "ul" or "ol" or "li" or "blockquote" or "pre"))
                continue;
            blocks.Add(node);
        }

        Slide? current = null;
        var sawHeading = false;
        foreach (var block in blocks)
        {
            var name = block.Name.ToLowerInvariant();
            if (name is "h1" or "h2")
            {
                sawHeading = true;
                current = new Slide
                {
                    Title = CleanText(block.InnerText),
                    Level = name == "h1" ? 1 : 2
                };
                slides.Add(current);
                continue;
            }

            if (current is null)
            {
                current = new Slide
                {
                    Title = string.IsNullOrWhiteSpace(documentTitle) ? "演示文稿" : documentTitle.Trim(),
                    Level = 0
                };
                slides.Add(current);
            }
            current.Blocks.Add(block);
        }

        if (slides.Count == 0)
        {
            return new MapResult(string.Empty, 0, new[] { "Word 文档为空，未生成幻灯片。" });
        }

        if (!sawHeading)
        {
            warnings.Add("未识别到 h1/h2 标题，已按段落自动分页。");
            slides = ChunkByBlocks(slides[0]);
        }

        // 内容过多的页面按块数拆分为“（续）”。
        var expanded = new List<Slide>();
        foreach (var slide in slides)
        {
            if (slide.Blocks.Count <= MaxBlocksPerSlide)
            {
                expanded.Add(slide);
                continue;
            }

            var part = 1;
            for (var i = 0; i < slide.Blocks.Count; i += MaxBlocksPerSlide)
            {
                var slice = new Slide
                {
                    Title = part == 1 ? slide.Title : slide.Title + "（续）",
                    Level = part == 1 ? slide.Level : Math.Max(2, slide.Level)
                };
                slice.Blocks.AddRange(slide.Blocks.Skip(i).Take(MaxBlocksPerSlide));
                expanded.Add(slice);
                part++;
            }
        }

        // 封面：首块不是标题时补一页文档标题。
        if (expanded[0].Level >= 1)
        {
            expanded.Insert(0, new Slide
            {
                Title = string.IsNullOrWhiteSpace(documentTitle) ? expanded[0].Title : documentTitle.Trim(),
                Level = 0
            });
        }

        var sb = new StringBuilder();
        sb.Append("<style>")
          .Append("#paper section.slide img{max-width:100%;height:auto}")
          .Append("#paper section.slide table{border-collapse:collapse}")
          .Append("#paper section.slide td,#paper section.slide th{border:1px solid #D7E3EF;")
          .Append("padding:6px 10px;font-size:15px;text-align:left}")
          .Append("#paper section.slide th{background:#EEF4FB;font-weight:700}")
          .Append("</style>");
        for (var i = 0; i < expanded.Count; i++)
            sb.Append(RenderSlide(expanded[i], i, expanded.Count));

        return new MapResult(sb.ToString(), expanded.Count, warnings);
    }

    private static List<Slide> ChunkByBlocks(Slide source)
    {
        var slides = new List<Slide>();
        for (var i = 0; i < source.Blocks.Count; i += MaxBlocksPerSlide)
        {
            var s = new Slide
            {
                Title = slides.Count == 0 ? source.Title : source.Title + "（续）",
                Level = slides.Count == 0 ? 0 : 2
            };
            s.Blocks.AddRange(source.Blocks.Skip(i).Take(MaxBlocksPerSlide));
            slides.Add(s);
        }
        if (slides.Count == 0)
        {
            slides.Add(new Slide { Title = source.Title, Level = 0 });
        }
        return slides;
    }

    private static string RenderSlide(Slide slide, int index, int total)
    {
        const string ink = "#111418";
        const string sub = "#5B7284";
        const string accent = "#2E86DE";
        const string soft = "#EEF4FB";

        var sb = new StringBuilder();
        sb.Append("<section class=\"slide\" style=\"background:#FFFFFF;color:").Append(ink)
          .Append(";font-family:'Microsoft YaHei','Segoe UI',sans-serif;box-sizing:border-box;")
          .Append("display:flex;flex-direction:column\">");

        if (slide.Level == 0)
        {
            // 封面
            sb.Append("<div style=\"flex:1;display:flex;flex-direction:column;justify-content:center\">")
              .Append("<div style=\"width:72px;height:6px;background:").Append(accent)
              .Append(";border-radius:3px;margin:0 0 24px\"></div>")
              .Append("<div style=\"font-size:44px;font-weight:700;line-height:1.2\">")
              .Append(WebUtility.HtmlEncode(slide.Title)).Append("</div>")
              .Append("<div style=\"margin-top:16px;font-size:16px;color:").Append(sub)
              .Append("\">共 ").Append(total).Append(" 页 · 由 Word 文档自动生成</div></div>");
        }
        else if (slide.Level == 1 && slide.Blocks.Count == 0)
        {
            // 章节开场页
            sb.Append("<div style=\"flex:1;display:flex;flex-direction:column;justify-content:center\">")
              .Append("<div style=\"font-size:13px;letter-spacing:3px;color:").Append(sub)
              .Append(";margin-bottom:12px\">SECTION</div>")
              .Append("<div style=\"font-size:40px;font-weight:700;line-height:1.2\">")
              .Append(WebUtility.HtmlEncode(slide.Title)).Append("</div></div>");
        }
        else
        {
            sb.Append("<div style=\"display:flex;align-items:center;gap:10px;margin:0 0 12px\">")
              .Append("<span style=\"width:26px;height:4px;background:").Append(accent)
              .Append(";border-radius:2px;display:inline-block\"></span>")
              .Append("<span style=\"font-size:12px;letter-spacing:2px;color:").Append(sub).Append("\">")
              .Append(WebUtility.HtmlEncode(slide.Title)).Append("</span></div>")
              .Append("<div style=\"font-size:28px;font-weight:700;line-height:1.3;margin:0 0 14px\">")
              .Append(WebUtility.HtmlEncode(slide.Title)).Append("</div>");

            sb.Append("<div style=\"flex:1;font-size:17px;line-height:1.7;color:").Append(ink).Append("\">");
            foreach (var block in slide.Blocks)
                sb.Append(SanitizeBlock(block, sub, soft));
            sb.Append("</div>");
        }

        sb.Append("</section>");
        return sb.ToString();
    }

    private static string SanitizeBlock(HtmlNode node, string sub, string soft)
    {
        var html = node.OuterHtml ?? string.Empty;
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;

        switch (node.Name.ToLowerInvariant())
        {
            case "img":
                return "<div style=\"margin:8px 0;text-align:center\">" + html + "</div>";
            case "table":
                return "<div style=\"margin:10px 0;overflow:hidden\">" + html + "</div>";
            case "ul":
            case "ol":
                return "<div style=\"margin:0 0 10px;padding-left:22px\">" + html + "</div>";
            case "blockquote":
                return "<div style=\"margin:10px 0;padding:10px 14px;border-left:4px solid #2E86DE;background:"
                       + soft + ";color:" + sub + "\">" + WebUtility.HtmlEncode(CleanText(node.InnerText)) + "</div>";
            case "p":
                var text = CleanText(node.InnerText);
                return string.IsNullOrWhiteSpace(text)
                    ? string.Empty
                    : "<div style=\"margin:0 0 10px\">" + WebUtility.HtmlEncode(text) + "</div>";
            default:
                return "<div style=\"margin:0 0 10px\">" + WebUtility.HtmlEncode(CleanText(node.InnerText)) + "</div>";
        }
    }

    private static string CleanText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var text = WebUtility.HtmlDecode(value);
        text = text.Replace('\u00A0', ' ');
        return string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }
}
