using System.Collections.ObjectModel;
using System.Text;
using HtmlAgilityPack;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Serilog;
using VersOne.Epub;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.UI;

namespace AI_Tool_Box.Views;

/// <summary>
/// EPUB 阅读器页（纯 C#）：VersOne.Epub 读取书籍（spine / 目录 / 章节 XHTML），
/// HtmlAgilityPack 把章节 XHTML 解析成块级结构，再用原生 RichTextBlock 渲染。
/// 不依赖 WebView2 / JavaScript。支持本地打开 / 拖入 .epub、按 spine 顺序翻章、目录跳转、字号与夜间模式。
/// </summary>
public sealed partial class EpubReaderPage : Page
{
    private readonly ILogger _logger;
    private readonly ObservableCollection<EpubTocItem> _tocItems = new();

    /// <summary>spine 阅读顺序（每章一个 XHTML 文本文件）。</summary>
    private readonly List<EpubLocalTextContentFile> _chapters = new();

    /// <summary>章节内容文件路径 → spine 序号，用于目录点击跳转。</summary>
    private readonly Dictionary<string, int> _chapterIndexByPath = new(StringComparer.OrdinalIgnoreCase);

    private int _currentIndex = -1;
    private bool _dark;

    // 正文字号范围与步进
    private const double FontSizeMin = 12;
    private const double FontSizeMax = 36;
    private const double FontSizeStep = 2;
    private double _fontSize = 16;

    // 视为块级元素（生成独立段落）的标签
    private static readonly HashSet<string> BlockTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "h1", "h2", "h3", "h4", "h5", "h6", "li", "ul", "ol",
        "blockquote", "pre", "section", "article", "header", "footer", "aside",
        "figure", "figcaption", "table", "tr", "td", "th", "dd", "dt", "hr", "center"
    };

    // 完全忽略的标签
    private static readonly HashSet<string> IgnoredTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "head", "title", "meta", "link", "svg", "canvas", "noscript"
    };

    /// <summary>初始化 EPUB 阅读器页（无参构造，保持与导航注册一致）。</summary>
    public EpubReaderPage()
    {
        InitializeComponent();

        _logger = App.Services.GetService(typeof(ILogger)) as ILogger
                  ?? Serilog.Log.Logger;
        TocList.ItemsSource = _tocItems;

        ApplyTheme();
        _logger.Information("EpubReaderPage 已加载（纯 C# EPUB 阅读器）");
    }

    /* ================= 打开书籍 ================= */

    /// <summary>「打开 EPUB…」：FileOpenPicker 选 .epub 后读取。</summary>
    private async void OnOpenClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker
            {
                ViewMode = PickerViewMode.List,
                SuggestedStartLocation = PickerLocationId.ComputerFolder
            };
            picker.FileTypeFilter.Add(".epub");

            // WinUI 3: FileOpenPicker 需要绑定到当前窗口句柄
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

            var file = await picker.PickSingleFileAsync();
            if (file is not null)
            {
                await OpenEpubAsync(file);
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "打开 EPUB 失败");
            StatusText.Text = $"打开 EPUB 失败：{ex.Message}";
        }
    }

    /// <summary>用 VersOne.Epub 读取并解析 .epub，成功后渲染第一章并刷新目录。</summary>
    private async Task OpenEpubAsync(StorageFile file)
    {
        try
        {
            ResetState();
            PageIndicator.Text = "加载中…";
            StatusText.Text = $"已选择：{file.Name}，正在解析…";

            // 解析在后台线程执行（zip 解压 + XHTML 解析），避免阻塞 UI
            var book = await Task.Run(() => EpubReader.ReadBookAsync(file.Path));
            if (book is null)
            {
                StatusText.Text = "解析失败：无法读取该 EPUB 文件（返回为空）。";
                _logger.Warning("EPUB 读取返回 null：{Name}", file.Name);
                return;
            }

            BuildChapters(book);
            BuildToc(book);
            TocButton.Content = _tocItems.Count > 0 ? $"目录（{_tocItems.Count}）" : "目录";

            if (_chapters.Count == 0)
            {
                StatusText.Text = "该书没有可阅读的正文内容。";
                return;
            }

            var title = string.IsNullOrWhiteSpace(book.Title) ? file.Name : book.Title;
            var author = string.IsNullOrWhiteSpace(book.Author) ? "未知作者" : book.Author;
            StatusText.Text = $"已打开：{title} — {author}（共 {_chapters.Count} 章）";
            _logger.Information("已打开 EPUB：{Title} / {Author}（{Count} 章）", title, author, _chapters.Count);

            ShowChapter(0);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "解析 EPUB 失败");
            StatusText.Text = $"解析 EPUB 失败，可能不是有效的 EPUB 或文件已损坏：{ex.Message}";
        }
    }

    /// <summary>从书籍的 spine 阅读顺序构建章节列表与路径索引。</summary>
    private void BuildChapters(EpubBook book)
    {
        foreach (var chapter in book.ReadingOrder ?? new List<EpubLocalTextContentFile>())
        {
            if (chapter is null)
            {
                continue;
            }
            _chapterIndexByPath[chapter.FilePath] = _chapters.Count;
            _chapters.Add(chapter);
        }
    }

    /// <summary>把书籍目录（NavigationItems）扁平化为带层级缩进的列表；无目录时退回按章节序号生成。</summary>
    private void BuildToc(EpubBook book)
    {
        var added = false;
        if (book.Navigation is { Count: > 0 })
        {
            foreach (var item in book.Navigation)
            {
                added |= FlattenTocItem(item, 0);
            }
        }

        // 回退：没有可用目录时，按 spine 顺序列出章节
        if (!added)
        {
            for (var i = 0; i < _chapters.Count; i++)
            {
                _tocItems.Add(new EpubTocItem
                {
                    Label = $"第 {i + 1} 章",
                    Href = _chapters[i].FilePath
                });
            }
        }
    }

    /// <summary>递归扁平化目录项，depth 越大缩进越深。返回是否添加了至少一项。</summary>
    private bool FlattenTocItem(EpubNavigationItem item, int depth)
    {
        if (item is null)
        {
            return false;
        }

        var label = string.IsNullOrWhiteSpace(item.Title) ? "未命名" : item.Title;
        var indent = depth > 0 ? new string('　', depth) : string.Empty;
        _tocItems.Add(new EpubTocItem
        {
            Label = indent + label,
            Href = item.HtmlContentFile?.FilePath ?? string.Empty
        });

        if (item.NestedItems is { Count: > 0 })
        {
            foreach (var child in item.NestedItems)
            {
                FlattenTocItem(child, depth + 1);
            }
        }
        return true;
    }

    /// <summary>清空当前书籍状态。</summary>
    private void ResetState()
    {
        _chapters.Clear();
        _chapterIndexByPath.Clear();
        _tocItems.Clear();
        _currentIndex = -1;
        ReaderRichText.Blocks.Clear();
        PrevButton.IsEnabled = false;
        NextButton.IsEnabled = false;
        PageIndicator.Text = "– / –";
    }

    /* ================= 翻页 / 目录 ================= */

    /// <summary>显示指定序号的章节并刷新页码、按钮状态。</summary>
    private void ShowChapter(int index)
    {
        if (index < 0 || index >= _chapters.Count)
        {
            return;
        }

        _currentIndex = index;
        RenderChapter(_chapters[index].Content);
        PageIndicator.Text = $"{index + 1} / {_chapters.Count}";
        PrevButton.IsEnabled = index > 0;
        NextButton.IsEnabled = index < _chapters.Count - 1;

        // 翻章后回到顶部
        ReaderContent.ChangeView(null, 0, null, true);
    }

    private void OnPrevClick(object sender, RoutedEventArgs e)
    {
        if (_currentIndex > 0)
        {
            ShowChapter(_currentIndex - 1);
        }
    }

    private void OnNextClick(object sender, RoutedEventArgs e)
    {
        if (_currentIndex >= 0 && _currentIndex < _chapters.Count - 1)
        {
            ShowChapter(_currentIndex + 1);
        }
    }

    /// <summary>目录按钮：折叠 / 展开右侧目录面板。</summary>
    private void OnTocClick(object sender, RoutedEventArgs e)
    {
        TocPanel.Visibility = TocPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    /// <summary>目录条目点击 → 跳转对应章节。</summary>
    private void OnTocItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is EpubTocItem item && !string.IsNullOrEmpty(item.Href)
            && _chapterIndexByPath.TryGetValue(item.Href, out var index))
        {
            ShowChapter(index);
        }
    }

    /* ================= 字号 / 主题 ================= */

    private void OnFontMinusClick(object sender, RoutedEventArgs e) => ChangeFontSize(-FontSizeStep);

    private void OnFontPlusClick(object sender, RoutedEventArgs e) => ChangeFontSize(FontSizeStep);

    /// <summary>调整正文字号（12–36，步进 2）并重排当前章节。</summary>
    private void ChangeFontSize(double delta)
    {
        var next = Math.Clamp(_fontSize + delta, FontSizeMin, FontSizeMax);
        if (Math.Abs(next - _fontSize) < 0.01)
        {
            return;
        }
        _fontSize = next;

        if (_currentIndex >= 0 && _currentIndex < _chapters.Count)
        {
            RenderChapter(_chapters[_currentIndex].Content);
        }
    }

    /// <summary>夜间 / 日间模式切换（更新正文区背景与前景刷子）。</summary>
    private void OnThemeClick(object sender, RoutedEventArgs e)
    {
        _dark = !_dark;
        ThemeButton.Content = _dark ? "日间模式" : "夜间模式";
        ApplyTheme();
    }

    /// <summary>应用当前主题的正文区背景色与文字色。</summary>
    private void ApplyTheme()
    {
        var background = _dark ? Color.FromArgb(255, 31, 31, 31) : Color.FromArgb(255, 255, 255, 255);
        var foreground = _dark ? Color.FromArgb(255, 214, 214, 214) : Color.FromArgb(255, 26, 26, 26);
        ReaderContent.Background = new SolidColorBrush(background);
        ReaderRichText.Foreground = new SolidColorBrush(foreground);
    }

    /* ================= 章节 XHTML → RichTextBlock ================= */

    /// <summary>把章节 XHTML 解析为块级段落并渲染进 RichTextBlock。</summary>
    private void RenderChapter(string? html)
    {
        ReaderRichText.Blocks.Clear();
        if (string.IsNullOrWhiteSpace(html))
        {
            return;
        }

        var doc = new HtmlDocument();
        try
        {
            doc.LoadHtml(html);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "章节 XHTML 解析失败，已跳过");
            return;
        }

        var body = doc.DocumentNode.SelectSingleNode("//body") ?? doc.DocumentNode;
        RenderContainer(body);
    }

    /// <summary>遍历容器子节点：块级元素各成一段落，游离内联内容合并进同一段落。</summary>
    private void RenderContainer(HtmlNode container)
    {
        Paragraph? carry = null;

        foreach (var child in container.ChildNodes)
        {
            if (child.NodeType == HtmlNodeType.Element)
            {
                var name = child.Name.ToLowerInvariant();
                if (IgnoredTags.Contains(name))
                {
                    continue;
                }
                if (BlockTags.Contains(name))
                {
                    if (carry is { } c0 && c0.Inlines.Count > 0)
                    {
                        ReaderRichText.Blocks.Add(c0);
                    }
                    carry = null;
                    AddBlockElement(child, name);
                    continue;
                }
            }

            carry ??= NewParagraph(_fontSize, false);
            AppendInline(child, carry, _fontSize, false, false);
        }

        if (carry is { } c1 && c1.Inlines.Count > 0)
        {
            ReaderRichText.Blocks.Add(c1);
        }
    }

    /// <summary>把一个块级元素转为段落；遇到嵌套块级元素则另起段落。</summary>
    private void AddBlockElement(HtmlNode node, string name)
    {
        var scale = name switch
        {
            "h1" => 1.8,
            "h2" => 1.5,
            "h3" => 1.3,
            "h4" => 1.15,
            "h5" => 1.05,
            "h6" => 1.0,
            _ => 1.0
        };
        var bold = name is "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "th";
        var size = _fontSize * scale;

        var paragraph = NewParagraph(size, bold);
        if (name is "blockquote")
        {
            paragraph.Margin = new Thickness(24, 0, 0, 8);
        }
        else if (name is "pre")
        {
            paragraph.FontFamily = new FontFamily("Consolas");
        }
        else if (name is "li")
        {
            paragraph.Inlines.Add(Run("• ", size, bold, false));
        }

        var carry = paragraph;
        foreach (var child in node.ChildNodes)
        {
            if (child.NodeType == HtmlNodeType.Element)
            {
                var cn = child.Name.ToLowerInvariant();
                if (IgnoredTags.Contains(cn))
                {
                    continue;
                }
                if (BlockTags.Contains(cn))
                {
                    if (carry.Inlines.Count > 0)
                    {
                        ReaderRichText.Blocks.Add(carry);
                    }
                    AddBlockElement(child, cn);
                    carry = NewParagraph(size, bold);
                    continue;
                }
            }
            AppendInline(child, carry, size, bold, false);
        }

        if (carry.Inlines.Count > 0)
        {
            ReaderRichText.Blocks.Add(carry);
        }
    }

    /// <summary>递归追加内联内容（文本 / 粗体 / 斜体 / 换行 / 图片占位）。</summary>
    private void AppendInline(HtmlNode node, Paragraph paragraph, double size, bool bold, bool italic)
    {
        switch (node.NodeType)
        {
            case HtmlNodeType.Text:
                var text = Collapse(node.InnerText);
                if (string.IsNullOrEmpty(text))
                {
                    break;
                }
                if (string.IsNullOrWhiteSpace(text))
                {
                    // 纯空白：段落已有内容时补一个空格，否则忽略
                    if (paragraph.Inlines.Count > 0)
                    {
                        paragraph.Inlines.Add(Run(" ", size, bold, italic));
                    }
                }
                else
                {
                    paragraph.Inlines.Add(Run(text, size, bold, italic));
                }
                break;

            case HtmlNodeType.Element:
                var name = node.Name.ToLowerInvariant();
                switch (name)
                {
                    case "script":
                    case "style":
                        break;
                    case "br":
                        paragraph.Inlines.Add(new LineBreak());
                        break;
                    case "img":
                        // 内联图片不还原，用占位文字代替
                        paragraph.Inlines.Add(Run("［图片］", size, false, true));
                        break;
                    case "b":
                    case "strong":
                        foreach (var c in node.ChildNodes)
                        {
                            AppendInline(c, paragraph, size, true, italic);
                        }
                        break;
                    case "i":
                    case "em":
                        foreach (var c in node.ChildNodes)
                        {
                            AppendInline(c, paragraph, size, bold, true);
                        }
                        break;
                    default:
                        foreach (var c in node.ChildNodes)
                        {
                            AppendInline(c, paragraph, size, bold, italic);
                        }
                        break;
                }
                break;
        }
    }

    private static Run Run(string text, double size, bool bold, bool italic) => new()
    {
        Text = text,
        FontSize = size,
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        FontStyle = italic ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal
    };

    private static Paragraph NewParagraph(double size, bool bold) => new()
    {
        FontSize = size,
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        Margin = new Thickness(0, 0, 0, 8)
    };

    /// <summary>把一段文本中的连续空白折叠为单个空格（并把 &nbsp; 归一为普通空格）。</summary>
    private static string Collapse(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }
        value = value.Replace('\u00A0', ' ');
        var sb = new StringBuilder(value.Length);
        var lastSpace = false;
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!lastSpace)
                {
                    sb.Append(' ');
                    lastSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                lastSpace = false;
            }
        }
        return sb.ToString();
    }

    /* ================= 拖放打开 ================= */

    /// <summary>整页允许拖放：接受复制操作。</summary>
    private void OnRootDragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.Handled = true;
    }

    /// <summary>拖入 .epub 文件直接打开。</summary>
    private async void OnRootDrop(object sender, DragEventArgs e)
    {
        var deferral = e.GetDeferral();
        try
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                return;
            }
            var items = await e.DataView.GetStorageItemsAsync();
            var file = items.OfType<StorageFile>().FirstOrDefault(f =>
                string.Equals(f.FileType, ".epub", StringComparison.OrdinalIgnoreCase));
            if (file is null)
            {
                StatusText.Text = "仅支持拖入 .epub 文件。";
                return;
            }
            await OpenEpubAsync(file);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "拖入 EPUB 处理失败");
            StatusText.Text = $"拖入 EPUB 失败：{ex.Message}";
        }
        finally
        {
            deferral.Complete();
        }
    }
}

/// <summary>EPUB 目录条目（扁平化结果，含层级缩进）。</summary>
public sealed class EpubTocItem
{
    /// <summary>显示标题（带层级缩进）。</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>章节内容文件在 EPUB 存档内的路径，用于跳转定位。</summary>
    public string Href { get; set; } = string.Empty;
}
