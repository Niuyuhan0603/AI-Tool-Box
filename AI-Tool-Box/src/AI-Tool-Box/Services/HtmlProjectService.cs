using Serilog;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AI_Tool_Box.Services;

/// <summary>项目类型：决定右侧工具按钮集合（xlsx / pptx / docx 三类能力集）。</summary>
public enum HtmlProjectKind
{
    /// <summary>电子表格：xlsx 类能力（行列、合并、公式求和、图表）。</summary>
    Spreadsheet = 0,

    /// <summary>演示文稿：pptx 类能力（幻灯片、版式、备注）。</summary>
    Presentation = 1,

    /// <summary>文档：docx 类能力（标题层级、段落、列表、表格、图片、交互脚本）。</summary>
    Document = 2,
}

/// <summary>项目内的一个文档（独立 .html 文件，可在浏览器中直接打开）。</summary>
public sealed class HtmlProjectDocument
{
    /// <summary>文档绝对路径。</summary>
    public string FilePath { get; init; } = string.Empty;

    /// <summary>文档标题（不含扩展名）。</summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>文档文件名（含扩展名）。</summary>
    public string FileName => Path.GetFileName(FilePath);

    /// <inheritdoc/>
    public override string ToString() => Title;
}

/// <summary>工作项目：一个文件夹 + project.json 清单 + 多份 HTML 文档。</summary>
public sealed class HtmlProject
{
    /// <summary>项目根目录。</summary>
    public string RootPath { get; init; } = string.Empty;

    /// <summary>项目名称（默认取文件夹名）。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>项目类型（决定工具按钮集）。</summary>
    public HtmlProjectKind Kind { get; set; } = HtmlProjectKind.Document;

    /// <summary>项目内文档列表。</summary>
    public List<HtmlProjectDocument> Documents { get; } = new();

    /// <summary>最近打开的文档绝对路径（写入 project.json，用于重新进入页面时恢复）。</summary>
    public string? LastDocumentPath { get; set; }
}

/// <summary>上次编辑会话（项目根 + 当前文档），进程内重建页面或重启后可恢复。</summary>
public sealed record HtmlEditorSession(string ProjectRoot, string? DocumentPath);

/// <summary>外部依赖本地化结果：改写后的 HTML、替换处数、下载失败的 URL 数。</summary>
public sealed record HtmlLocalizationResult(string Html, int Replaced, int Failed);

/// <summary>
/// HTML 工作项目服务：创建/打开工作文件夹、读写 project.json 清单、生成三类起始文档与独立 HTML 外壳。
/// 除把本地文件复制进 assets 外，也可把 http(s) 外链下载到 assets/vendor（离线分发）。
/// 不依赖 DI（由页面直接 new）。
/// </summary>
public sealed class HtmlProjectService
{
    /// <summary>项目清单文件名。</summary>
    public const string ManifestFileName = "project.json";

    /// <summary>项目内统一素材目录名（所有外部文件都复制到这里，保证项目可整体分发）。</summary>
    public const string AssetsFolderName = "assets";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private static readonly string SessionDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AI-Tool-Box");

    private static readonly string SessionPath = Path.Combine(SessionDir, "html_editor_session.json");

    /// <summary>匹配 src/href/poster 属性中的引用地址。</summary>
    private static readonly Regex AssetAttrRegex = new(
        @"(?<pre>\b(?:src|href|poster)\s*=\s*(?<q>[""']))(?<url>[^""']+)(?<post>\k<q>)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>匹配 CSS url(...) 中的引用地址（字体 / 背景图）。</summary>
    private static readonly Regex CssUrlRegex = new(
        @"url\(\s*(?<q>[""']?)(?<url>[^""')]+)\k<q>\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>匹配 script/img/video/audio/source 的 src、video 的 poster。</summary>
    private static readonly Regex MediaSrcRegex = new(
        @"(?<pre><(?:script|img|video|audio|source)\b[^>]*?\b(?:src|poster)\s*=\s*(?<q>[""']))(?<url>[^""']+)(?<post>\k<q>)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>匹配 &lt;link rel="stylesheet"&gt; 的 href（字体 CSS 也走这里）。</summary>
    private static readonly Regex LinkStylesheetRegex = new(
        @"(?<pre><link\b(?=[^>]*?\brel\s*=\s*(?<rq>[""'])[^""']*stylesheet[^""']*\k<rq>)[^>]*?\bhref\s*=\s*(?<q>[""']))(?<url>[^""']+)(?<post>\k<q>)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>匹配 &lt;link rel="icon"&gt; 的 href。</summary>
    private static readonly Regex LinkIconRegex = new(
        @"(?<pre><link\b(?=[^>]*?\brel\s*=\s*(?<rq>[""'])[^""']*icon[^""']*\k<rq>)[^>]*?\bhref\s*=\s*(?<q>[""']))(?<url>[^""']+)(?<post>\k<q>)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>匹配内联 &lt;style&gt; 块，仅处理块内 CSS 的 url(...)，避免误伤脚本代码。</summary>
    private static readonly Regex StyleBlockRegex = new(
        @"(?<pre><style\b[^>]*>)(?<css>[\s\S]*?)(?<post></style\s*>)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private const string BaseStyle =
        "<style>body{max-width:900px;margin:0 auto;padding:28px;font-family:'Segoe UI','Microsoft YaHei',sans-serif;"
        + "line-height:1.75;color:#111418;background:#fff}table{border-collapse:collapse;width:100%;margin:12px 0}"
        + "td,th{border:1px solid #99A3AD;padding:6px 8px}th{background:#EEF3F7}img{max-width:100%}"
        + "section.slide{border:1px solid #D6DEE6;border-radius:10px;padding:22px 26px;margin:18px 0;min-height:320px}"
        + "a{color:#0A72A8}</style>";

    private readonly ILogger _logger;

    /// <summary>外部 http(s) 素材下载器（缓存到 assets/vendor）。</summary>
    private readonly HtmlAssetDownloader _downloader;

    /// <summary>构造函数：注入日志器。</summary>
    public HtmlProjectService(ILogger logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _downloader = new HtmlAssetDownloader(_logger);
    }

    /// <summary>在指定父目录下创建项目文件夹（重名自动追加序号），写入清单与首个文档。</summary>
    public HtmlProject Create(string parentDirectory, string name, HtmlProjectKind kind)
    {
        var baseName = SafeName(name, "我的项目");
        var root = Path.Combine(parentDirectory, baseName);
        var index = 2;
        while (Directory.Exists(root))
        {
            root = Path.Combine(parentDirectory, $"{baseName} ({index++})");
        }

        Directory.CreateDirectory(root);
        var project = new HtmlProject
        {
            RootPath = root,
            Name = Path.GetFileName(root),
            Kind = kind,
        };

        AddDocument(project, NextDocTitle(project, kind));
        _logger.Information("已创建 HTML 项目：{Root}（{Kind}）", root, kind);
        return project;
    }

    /// <summary>打开已有项目目录：优先读 project.json，缺失时按目录内 HTML 推断类型。</summary>
    public HtmlProject Open(string folder)
    {
        var root = Path.GetFullPath(folder);
        var trimmed = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var project = new HtmlProject
        {
            RootPath = root,
            Name = Path.GetFileName(trimmed),
            Kind = HtmlProjectKind.Document,
        };
        if (string.IsNullOrEmpty(project.Name)) project.Name = root;

        var ordered = new List<string>();
        string? lastDocumentName = null;
        var manifestPath = Path.Combine(root, ManifestFileName);
        if (File.Exists(manifestPath))
        {
            try
            {
                var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(manifestPath), JsonOptions);
                if (manifest is not null)
                {
                    project.Kind = ParseKind(manifest.Kind);
                    if (!string.IsNullOrWhiteSpace(manifest.Name)) project.Name = manifest.Name;
                    lastDocumentName = manifest.LastDocument;
                    foreach (var file in manifest.Documents ?? new List<string>())
                    {
                        var full = Path.Combine(root, file);
                        if (File.Exists(full)) ordered.Add(full);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "读取项目清单失败：{Path}", manifestPath);
            }
        }
        else
        {
            project.Kind = InferKind(root);
        }

        foreach (var file in Directory.EnumerateFiles(root, "*.html").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            if (!ordered.Contains(file, StringComparer.OrdinalIgnoreCase)) ordered.Add(file);
        }

        foreach (var file in ordered)
        {
            project.Documents.Add(new HtmlProjectDocument
            {
                FilePath = file,
                Title = Path.GetFileNameWithoutExtension(file),
            });
        }

        if (!string.IsNullOrWhiteSpace(lastDocumentName))
        {
            var lastFull = Path.Combine(root, lastDocumentName);
            project.LastDocumentPath = project.Documents
                .FirstOrDefault(d => string.Equals(d.FilePath, lastFull, StringComparison.OrdinalIgnoreCase))?.FilePath;
        }

        return project;
    }

    /// <summary>在项目内新建文档并写入起始内容，同时更新清单。</summary>
    public HtmlProjectDocument AddDocument(HtmlProject project, string? title = null)
    {
        var wanted = string.IsNullOrWhiteSpace(title) ? NextDocTitle(project, project.Kind) : title.Trim();
        var baseName = SafeName(wanted, NextDocTitle(project, project.Kind));
        var path = Path.Combine(project.RootPath, baseName + ".html");
        var index = 2;
        while (File.Exists(path))
        {
            path = Path.Combine(project.RootPath, $"{baseName} ({index++}).html");
        }

        var docTitle = Path.GetFileNameWithoutExtension(path);
        File.WriteAllText(path, BuildStandaloneDocument(docTitle, StarterBody(project.Kind), project.Kind), new UTF8Encoding(false));

        var doc = new HtmlProjectDocument { FilePath = path, Title = docTitle };
        project.Documents.Add(doc);
        project.LastDocumentPath = path;
        SaveManifest(project);
        return doc;
    }

    /// <summary>把项目类型、文档清单与最近文档写回 project.json。</summary>
    public void SaveManifest(HtmlProject project)
    {
        try
        {
            var manifest = new Manifest
            {
                Name = project.Name,
                Kind = KindKey(project.Kind),
                Documents = project.Documents.Select(d => Path.GetFileName(d.FilePath)).ToList(),
                LastDocument = Path.GetFileName(project.LastDocumentPath ?? string.Empty) ?? string.Empty,
            };
            File.WriteAllText(
                Path.Combine(project.RootPath, ManifestFileName),
                JsonSerializer.Serialize(manifest, JsonOptions),
                new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "写入项目清单失败：{Root}", project.RootPath);
        }
    }

    // ==================== 上次会话（切走 / 重建页面后恢复） ====================

    /// <summary>记录“上次项目 + 上次文档”，供下次进入页面时恢复。</summary>
    public void SaveSession(HtmlProject project, string? documentPath)
    {
        try
        {
            Directory.CreateDirectory(SessionDir);
            var store = new SessionStore { ProjectRoot = project.RootPath, Document = documentPath };
            File.WriteAllText(SessionPath, JsonSerializer.Serialize(store, JsonOptions), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "写入 HTML 编辑器会话失败");
        }
    }

    /// <summary>读取上次会话；项目目录或文档已被删除时返回 null。</summary>
    public HtmlEditorSession? LoadSession()
    {
        try
        {
            if (!File.Exists(SessionPath)) return null;
            var store = JsonSerializer.Deserialize<SessionStore>(File.ReadAllText(SessionPath), JsonOptions);
            if (store is null || string.IsNullOrWhiteSpace(store.ProjectRoot) || !Directory.Exists(store.ProjectRoot))
            {
                return null;
            }
            var document = store.Document;
            if (!string.IsNullOrWhiteSpace(document) && !File.Exists(document)) document = null;
            return new HtmlEditorSession(store.ProjectRoot, document);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "读取 HTML 编辑器会话失败");
            return null;
        }
    }

    // ==================== 素材本地化（分发安全） ====================

    /// <summary>把外部文件复制到 &lt;项目&gt;/assets/（重名自动加序号），返回项目内相对路径 assets/xxx。</summary>
    public Task<string> ImportAssetAsync(string projectRoot, string sourcePath)
        => ImportAssetAsync(projectRoot, sourcePath, null);

    /// <summary>把外部文件复制到 &lt;项目&gt;/assets/&lt;subFolder&gt;/，返回项目内相对路径（正斜杠）。</summary>
    public Task<string> ImportAssetAsync(string projectRoot, string sourcePath, string? subFolder)
    {
        if (string.IsNullOrWhiteSpace(projectRoot)) throw new ArgumentException("项目根目录不能为空", nameof(projectRoot));
        if (!File.Exists(sourcePath)) throw new FileNotFoundException("待导入的文件不存在", sourcePath);
        return Task.Run(() => ImportAssetCore(projectRoot, sourcePath, subFolder));
    }

    /// <summary>把整个文件夹复制到 &lt;项目&gt;/assets/&lt;subFolder&gt;/，返回素材内相对目录（正斜杠）。</summary>
    public Task<string> ImportAssetFolderAsync(string projectRoot, string sourceFolder, string? subFolder)
    {
        if (string.IsNullOrWhiteSpace(projectRoot)) throw new ArgumentException("项目根目录不能为空", nameof(projectRoot));
        if (!Directory.Exists(sourceFolder)) throw new DirectoryNotFoundException("待导入的文件夹不存在：" + sourceFolder);
        return Task.Run(() => ImportFolderCore(projectRoot, sourceFolder, subFolder));
    }

    /// <summary>
    /// 扫描正文中的本地绝对路径（file:///、C:\…）并复制进项目 assets，替换为相对路径；
    /// 已在项目内的绝对路径也改写为相对路径。http(s) 外链由
    /// <see cref="LocalizeExternalAssetsAsync"/> 负责下载并改写。
    /// </summary>
    public string LocalizeDocumentAssets(string projectRoot, string html)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || string.IsNullOrWhiteSpace(html)) return html;
        var root = Path.GetFullPath(projectRoot);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);

        void Register(string rawUrl)
        {
            var url = (rawUrl ?? string.Empty).Trim();
            if (url.Length == 0 || map.ContainsKey(url)) return;
            var relative = TryLocalizeOne(root, url);
            if (relative is not null) map[url] = relative;
        }

        foreach (Match m in AssetAttrRegex.Matches(html)) Register(m.Groups["url"].Value);
        foreach (Match m in CssUrlRegex.Matches(html)) Register(m.Groups["url"].Value);
        if (map.Count == 0) return html;

        var result = AssetAttrRegex.Replace(html, m =>
        {
            var url = m.Groups["url"].Value.Trim();
            return map.TryGetValue(url, out var rel)
                ? m.Groups["pre"].Value + rel + m.Groups["post"].Value
                : m.Value;
        });
        result = CssUrlRegex.Replace(result, m =>
        {
            var url = m.Groups["url"].Value.Trim();
            return map.TryGetValue(url, out var rel) ? "url(\"" + rel + "\")" : m.Value;
        });
        return result;
    }

    /// <summary>
    /// 把正文中引用的 http(s) 外部依赖（脚本、样式表、字体、图片、音视频）下载到
    /// &lt;项目&gt;/assets/vendor/ 并改写为项目内相对路径。同一 URL 只下载一次
    /// （assets/vendor/manifest.json 缓存）；单个失败保留原链接，不阻断保存。
    /// </summary>
    public async Task<HtmlLocalizationResult> LocalizeExternalAssetsAsync(
        string projectRoot, string html, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || string.IsNullOrWhiteSpace(html))
        {
            return new HtmlLocalizationResult(html, 0, 0);
        }

        var root = Path.GetFullPath(projectRoot);
        var assetsDir = Path.Combine(root, AssetsFolderName);
        var cache = new Dictionary<string, string?>(StringComparer.Ordinal);
        var failures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var replaced = 0;

        // 同一 URL（区分“普通资源 / 样式表”）只解析一次；失败也缓存，避免重复请求
        async Task<string?> ResolveAsync(string rawUrl, bool stylesheet)
        {
            var url = WebUtility.HtmlDecode((rawUrl ?? string.Empty).Trim());
            if (url.Length == 0) return null;
            if (url.StartsWith("//", StringComparison.Ordinal)) url = "https:" + url;

            // 启发式过滤：仅处理 http(s)；chrome-extension: / about: / blob: / data: 等一律不动
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var key = (stylesheet ? "css|" : "asset|") + url;
            if (cache.TryGetValue(key, out var hit)) return hit;

            string? relative = null;
            try
            {
                relative = stylesheet
                    ? await _downloader.DownloadStylesheetAsync(url, assetsDir, ct).ConfigureAwait(false)
                    : await _downloader.DownloadAsync(url, assetsDir, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "外部资源本地化失败，已保留原链接：{Url}", url);
            }

            cache[key] = relative;
            if (relative is null) failures.Add(url);
            return relative;
        }

        async Task<(string Html, int Count)> ReplaceAttributesAsync(string input, Regex regex, bool stylesheet)
        {
            var matches = regex.Matches(input);
            if (matches.Count == 0) return (input, 0);

            var edits = new List<(int Index, int Length, string Text)>();
            foreach (Match m in matches)
            {
                var relative = await ResolveAsync(m.Groups["url"].Value, stylesheet).ConfigureAwait(false);
                if (relative is null) continue;
                edits.Add((m.Index, m.Length,
                    m.Groups["pre"].Value + relative + m.Groups["post"].Value));
            }
            if (edits.Count == 0) return (input, 0);

            var sb = new StringBuilder(input);
            foreach (var edit in edits.OrderByDescending(x => x.Index))
            {
                sb.Remove(edit.Index, edit.Length).Insert(edit.Index, edit.Text);
            }
            return (sb.ToString(), edits.Count);
        }

        async Task<(string Css, int Count)> ReplaceCssUrlsAsync(string css)
        {
            var matches = CssUrlRegex.Matches(css);
            if (matches.Count == 0) return (css, 0);

            var edits = new List<(int Index, int Length, string Text)>();
            foreach (Match m in matches)
            {
                var relative = await ResolveAsync(m.Groups["url"].Value, stylesheet: false).ConfigureAwait(false);
                if (relative is null) continue;
                edits.Add((m.Index, m.Length, "url(\"" + relative + "\")"));
            }
            if (edits.Count == 0) return (css, 0);

            var sb = new StringBuilder(css);
            foreach (var edit in edits.OrderByDescending(x => x.Index))
            {
                sb.Remove(edit.Index, edit.Length).Insert(edit.Index, edit.Text);
            }
            return (sb.ToString(), edits.Count);
        }

        var document = html;
        foreach (var (regex, stylesheet) in new[]
                 {
                     (MediaSrcRegex, false),
                     (LinkStylesheetRegex, true),
                     (LinkIconRegex, false),
                 })
        {
            var (next, count) = await ReplaceAttributesAsync(document, regex, stylesheet).ConfigureAwait(false);
            document = next;
            replaced += count;
        }

        // 只处理 <style> 块内的 url(...)，避免把脚本字符串里的 url(...) 当成资源
        var styleMatches = StyleBlockRegex.Matches(document);
        if (styleMatches.Count > 0)
        {
            var edits = new List<(int Index, int Length, string Text)>();
            foreach (Match block in styleMatches)
            {
                var css = block.Groups["css"];
                var (nextCss, count) = await ReplaceCssUrlsAsync(css.Value).ConfigureAwait(false);
                if (count > 0) edits.Add((css.Index, css.Length, nextCss));
                replaced += count;
            }
            if (edits.Count > 0)
            {
                var sb = new StringBuilder(document);
                foreach (var edit in edits.OrderByDescending(x => x.Index))
                {
                    sb.Remove(edit.Index, edit.Length).Insert(edit.Index, edit.Text);
                }
                document = sb.ToString();
            }
        }

        if (replaced > 0 || failures.Count > 0)
        {
            _logger.Information("外部依赖本地化完成：替换 {Replaced} 处，失败 {Failed} 个", replaced, failures.Count);
        }
        return new HtmlLocalizationResult(document, replaced, failures.Count);
    }

    /// <summary>
    /// 把正文中的项目内相对路径（assets/…）展开为 file:// 绝对地址，供 WebView2 预览显示；
    /// 保存时由 <see cref="LocalizeDocumentAssets"/> 再转回相对路径。
    /// </summary>
    public string ToDisplayHtml(string projectRoot, string html)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || string.IsNullOrWhiteSpace(html)) return html;
        var root = Path.GetFullPath(projectRoot);

        string? Expand(string rawUrl)
        {
            var url = (rawUrl ?? string.Empty).Trim();
            if (url.Length == 0 || url.StartsWith('#') || url.Contains("://", StringComparison.Ordinal)
                || url.StartsWith("//", StringComparison.Ordinal) || url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            try
            {
                var full = Path.GetFullPath(Path.Combine(root, url.Replace('/', Path.DirectorySeparatorChar)));
                return File.Exists(full) ? new Uri(full).AbsoluteUri : null;
            }
            catch
            {
                return null;
            }
        }

        var result = AssetAttrRegex.Replace(html, m =>
        {
            var expanded = Expand(m.Groups["url"].Value);
            return expanded is null ? m.Value : m.Groups["pre"].Value + expanded + m.Groups["post"].Value;
        });
        return CssUrlRegex.Replace(result, m =>
        {
            var expanded = Expand(m.Groups["url"].Value);
            return expanded is null ? m.Value : "url(\"" + expanded + "\")";
        });
    }

    /// <summary>列出文件夹顶层的 HTML 文件（用于 JS 演示程序主页面识别）。</summary>
    public static IReadOnlyList<string> FindHtmlFiles(string folder)
    {
        if (!Directory.Exists(folder)) return Array.Empty<string>();
        return Directory.EnumerateFiles(folder, "*.*", SearchOption.TopDirectoryOnly)
            .Where(f => f.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                        || f.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>自动识别主 HTML：优先 index.html，其次唯一的 HTML 文件；无法唯一确定时返回 null。</summary>
    public static string? PickMainHtml(string folder)
    {
        var files = FindHtmlFiles(folder);
        if (files.Count == 0) return null;
        var index = files.FirstOrDefault(f => string.Equals(Path.GetFileName(f), "index.html", StringComparison.OrdinalIgnoreCase));
        if (index is not null) return index;
        return files.Count == 1 ? files[0] : null;
    }

    private string ImportAssetCore(string projectRoot, string sourcePath, string? subFolder)
    {
        var root = Path.GetFullPath(projectRoot);
        var source = Path.GetFullPath(sourcePath);
        if (IsInside(root, source))
        {
            return ToRelative(root, source);
        }

        var sub = NormalizeSubFolder(subFolder);
        var destDir = sub.Length == 0
            ? Path.Combine(root, AssetsFolderName)
            : Path.Combine(root, AssetsFolderName, sub.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(destDir);

        var fileName = SafeName(Path.GetFileName(source), "asset");
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        var dest = Path.Combine(destDir, fileName);
        var index = 2;
        while (File.Exists(dest))
        {
            dest = Path.Combine(destDir, $"{stem} ({index++}){ext}");
        }

        File.Copy(source, dest, overwrite: false);
        var relative = ToRelative(root, dest);
        _logger.Information("素材已复制到项目：{Source} → {Relative}", source, relative);
        return relative;
    }

    private string ImportFolderCore(string projectRoot, string sourceFolder, string? subFolder)
    {
        var root = Path.GetFullPath(projectRoot);
        var source = Path.GetFullPath(sourceFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (IsInside(root, source)) return ToRelative(root, source);
        if (string.Equals(source, root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty; // 选择的就是项目根目录：无需复制
        }

        var sub = NormalizeSubFolder(subFolder);
        if (sub.Length == 0) sub = SafeName(Path.GetFileName(source), "folder");

        var relative = $"{AssetsFolderName}/{sub}";
        var dest = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        var index = 2;
        while (Directory.Exists(dest))
        {
            relative = $"{AssetsFolderName}/{sub} ({index++})";
            dest = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        }

        CopyDirectory(source, dest);
        _logger.Information("文件夹已复制到项目：{Source} → {Relative}", source, relative);
        return relative;
    }

    /// <summary>把绝对路径按规则本地化：项目内 → 相对路径；项目外 → 复制进 assets 后返回相对路径。</summary>
    private string? TryLocalizeOne(string root, string url)
    {
        if (url.StartsWith('#') || url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("http:", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("https:", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("//", StringComparison.Ordinal)
            || url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("about:", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("blob:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string path;
        if (url.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            try { path = new Uri(url).LocalPath; }
            catch { return null; }
        }
        else if (url.Length >= 3 && char.IsLetter(url[0]) && url[1] == ':' && (url[2] == '\\' || url[2] == '/'))
        {
            path = url;
        }
        else
        {
            // 相对路径：已是项目内引用（assets/…），无需改写
            return null;
        }

        if (!File.Exists(path)) return null;
        try
        {
            if (IsInside(root, path)) return ToRelative(root, path);
            return ImportAssetCore(root, path, null);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "复制文档内引用文件失败：{Path}", path);
            return null;
        }
    }

    private static void CopyDirectory(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.TopDirectoryOnly))
        {
            File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), overwrite: true);
        }
        foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.TopDirectoryOnly))
        {
            CopyDirectory(dir, Path.Combine(dest, Path.GetFileName(dir)));
        }
    }

    private static bool IsInside(string root, string path)
    {
        var prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                     + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static string ToRelative(string root, string path)
        => Path.GetRelativePath(root, path).Replace('\\', '/');

    private static string NormalizeSubFolder(string? subFolder)
    {
        if (string.IsNullOrWhiteSpace(subFolder)) return string.Empty;
        var parts = subFolder.Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p != "." && p != "..")
            .Select(p => SafeName(p, "item"));
        return string.Join('/', parts);
    }

    /// <summary>读取文档正文（从完整 HTML 中取出 body 内容；无 body 时原样返回）。</summary>
    public string ReadBody(string path)
    {
        try
        {
            return File.Exists(path) ? ExtractBody(File.ReadAllText(path)) : string.Empty;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "读取文档失败：{Path}", path);
            return string.Empty;
        }
    }

    /// <summary>
    /// 把编辑区正文写回项目文档（包装为可独立打开的完整 HTML）。
    /// 默认会把正文中的 http(s) 外部依赖下载到同目录的 assets/vendor/ 并改写为相对路径，
    /// 使保存结果可离线分发。
    /// </summary>
    public Task<int> SaveDocumentAsync(string path, string title, string body, HtmlProjectKind kind)
        => SaveDocumentAsync(path, title, body, kind, localizeExternal: true, ct: CancellationToken.None);

    /// <summary>
    /// 保存文档；localizeExternal 控制是否下载并本地化外部依赖。
    /// 返回未能下载的外部资源数量（已保留原链接，不阻断保存）。
    /// </summary>
    public async Task<int> SaveDocumentAsync(
        string path, string title, string body, HtmlProjectKind kind,
        bool localizeExternal, CancellationToken ct = default)
    {
        var html = BuildStandaloneDocument(title, body, kind);
        var failed = 0;
        if (localizeExternal)
        {
            // 项目文档位于项目根目录，目标目录即项目根；另存到其他位置时则让导出文件自带 assets/
            var root = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrWhiteSpace(root))
            {
                var result = await LocalizeExternalAssetsAsync(root, html, ct).ConfigureAwait(false);
                html = result.Html;
                failed = result.Failed;
                if (failed > 0)
                {
                    _logger.Warning("保存时 {Count} 个外部资源未能下载，已保留原链接：{Path}", failed, path);
                }
            }
        }
        await File.WriteAllTextAsync(path, html, new UTF8Encoding(false), ct).ConfigureAwait(false);
        return failed;
    }

    /// <summary>
    /// 导出独立 HTML：外部依赖同样下载到目标文件旁的 assets/vendor/，保证导出的网页可离线打开。
    /// </summary>
    public async Task ExportHtmlAsync(
        string outPath, string body, HtmlProjectKind kind,
        bool localizeExternal = true, CancellationToken ct = default)
    {
        var html = BuildStandaloneDocument(Path.GetFileNameWithoutExtension(outPath), body, kind);
        if (localizeExternal)
        {
            var root = Path.GetDirectoryName(Path.GetFullPath(outPath));
            if (!string.IsNullOrWhiteSpace(root))
            {
                var result = await LocalizeExternalAssetsAsync(root, html, ct).ConfigureAwait(false);
                html = result.Html;
                if (result.Failed > 0)
                {
                    _logger.Warning("导出时 {Count} 个外部资源未能下载，已保留原链接：{Path}", result.Failed, outPath);
                }
            }
        }
        await File.WriteAllTextAsync(outPath, html, new UTF8Encoding(false), ct).ConfigureAwait(false);
    }

    /// <summary>三类项目的起始正文。</summary>
    public static string StarterBody(HtmlProjectKind kind) => kind switch
    {
        HtmlProjectKind.Spreadsheet => """
<h1>新建表格</h1>
<p>直接在单元格中输入；选中单元格后使用上方“表格工具”插入行列、合并单元格或自动求和。</p>
<table>
  <thead><tr><th>项目</th><th>Q1</th><th>Q2</th><th>Q3</th><th>Q4</th></tr></thead>
  <tbody>
    <tr><td>销售额</td><td>12</td><td>19</td><td>8</td><td>24</td></tr>
    <tr><td>成本</td><td>7</td><td>11</td><td>5</td><td>14</td></tr>
    <tr><td>利润</td><td>5</td><td>8</td><td>3</td><td>10</td></tr>
  </tbody>
</table>
<p><br></p>
""",
        HtmlProjectKind.Presentation => """
<section class="slide">
  <h1>标题页</h1>
  <p>副标题 / 演讲人 / 日期</p>
</section>
<section class="slide">
  <h1>要点</h1>
  <ul><li>要点一</li><li>要点二</li><li>要点三</li></ul>
</section>
<!-- 提示：每张幻灯片用一个 section.slide 包裹；点击“新建幻灯片”追加下一页；“演示预览”可全屏播放。 -->
""",
        _ => """
<h1>新文档</h1>
<p>开始输入内容；选中文字可用“AI 改写 / AI 续写 / AI 润色”。</p>
<h2>交互示例</h2>
<p>需要动态图表或动画时，点击“交互组件”插入 Chart.js / anime.js；导出后的 HTML 单独打开也能运行。</p>
""",
    };

    /// <summary>把正文包装成带样式的独立 HTML 文档。</summary>
    public static string BuildStandaloneDocument(string title, string body, HtmlProjectKind kind)
    {
        var safeTitle = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(title) ? "未命名文档" : title);
        var extra = kind switch
        {
            HtmlProjectKind.Spreadsheet => "<style>td,th{min-width:56px}table{table-layout:auto}</style>",
            HtmlProjectKind.Presentation => "<style>body{max-width:none;width:max-content;padding:24px;background:#334155}"
                + "section.slide{position:relative;box-sizing:border-box;width:var(--hv-slide-width,960px);"
                + "height:var(--hv-slide-height,540px);min-height:0;overflow:hidden;border:0;border-radius:0;"
                + "padding:26px 30px;margin:0 0 24px;background:#fff;color:#111418}"
                + ".hv-inactive-slide{display:block!important}@media print{body{padding:0}section.slide{break-after:page;margin:0}}</style>",
            _ => "<style>body{max-width:none;width:max-content;padding:24px;background:#e2e8f0}"
                + ".hv-doc-page{position:relative;box-sizing:border-box;width:var(--hv-page-width,210mm);"
                + "min-height:var(--hv-page-height,297mm);padding:var(--hv-page-margin,20mm);margin:0 0 24px;"
                + "background:white;box-shadow:0 2px 12px #0002}.page-break{height:0;border:0;margin:0}"
                + "@media print{body{padding:0;background:white}.hv-doc-page{box-shadow:none;break-after:page;margin:0}}</style>"
        };
        return "<!DOCTYPE html>\n<html lang=\"zh-CN\"><head><meta charset=\"utf-8\">"
               + "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">"
               + "<title>" + safeTitle + "</title>" + BaseStyle + extra + "</head><body>"
               + (body ?? string.Empty) + "</body></html>";
    }

    /// <summary>从完整 HTML 中提取 body 内部内容。</summary>
    public static string ExtractBody(string? html)
    {
        var text = html ?? string.Empty;
        var start = text.IndexOf("<body", StringComparison.OrdinalIgnoreCase);
        if (start < 0) return text;
        var open = text.IndexOf('>', start);
        var end = text.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        if (open < 0 || end <= open) return text;
        return text[(open + 1)..end];
    }

    private static HtmlProjectKind ParseKind(string? key) => (key ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "spreadsheet" => HtmlProjectKind.Spreadsheet,
        "presentation" => HtmlProjectKind.Presentation,
        _ => HtmlProjectKind.Document,
    };

    private static string KindKey(HtmlProjectKind kind) => kind switch
    {
        HtmlProjectKind.Spreadsheet => "spreadsheet",
        HtmlProjectKind.Presentation => "presentation",
        _ => "document",
    };

    private static HtmlProjectKind InferKind(string root)
    {
        var first = Directory.EnumerateFiles(root, "*.html").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        if (first is null) return HtmlProjectKind.Document;
        try
        {
            var html = File.ReadAllText(first);
            if (html.Contains("class=\"slide\"", StringComparison.OrdinalIgnoreCase)) return HtmlProjectKind.Presentation;
            if (html.Contains("<table", StringComparison.OrdinalIgnoreCase)) return HtmlProjectKind.Spreadsheet;
        }
        catch
        {
            // 推断失败时退回文档类型
        }
        return HtmlProjectKind.Document;
    }

    private static string NextDocTitle(HtmlProject project, HtmlProjectKind kind)
    {
        var prefix = kind switch
        {
            HtmlProjectKind.Spreadsheet => "表格",
            HtmlProjectKind.Presentation => "幻灯片",
            _ => "文档",
        };
        return $"{prefix} {project.Documents.Count + 1}";
    }

    private static string SafeName(string? name, string fallback)
    {
        var raw = string.IsNullOrWhiteSpace(name) ? fallback : name.Trim();
        foreach (var c in Path.GetInvalidFileNameChars()) raw = raw.Replace(c, '_');
        raw = raw.Trim().TrimEnd('.');
        return raw.Length == 0 ? fallback : raw;
    }

    private sealed class Manifest
    {
        public string Name { get; set; } = string.Empty;
        public string Kind { get; set; } = "document";
        public List<string> Documents { get; set; } = new();
        public string LastDocument { get; set; } = string.Empty;
    }

    private sealed class SessionStore
    {
        public string ProjectRoot { get; set; } = string.Empty;
        public string? Document { get; set; }
    }
}
