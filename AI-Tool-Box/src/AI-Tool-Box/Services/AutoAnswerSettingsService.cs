using System.Text;
using System.Text.Json;
using AI_Tool_Box.Models;
using Serilog;

namespace AI_Tool_Box.Services;

/// <summary>自动答题设置服务契约。</summary>
public interface IAutoAnswerSettingsService
{
    /// <summary>当前设置（含站点档案）。</summary>
    AutoAnswerSettings Settings { get; }

    /// <summary>当前选中的站点档案（不存在时自动创建并选中）。</summary>
    AutoAnswerSiteProfile SelectedSite { get; }

    /// <summary>本机题库 / 答题上下文（离线推理与联网 API 两条链路共享同一份）。</summary>
    AutoAnswerContextStore Context { get; }

    /// <summary>写入磁盘。</summary>
    void Save();
}

/// <summary>自动答题设置服务：持久化到 %LOCALAPPDATA%\AI-Tool-Box\auto_answer_settings.json。
/// 题库/上下文单独持久化到 %LOCALAPPDATA%\AI-Tool-Box\auto_answer_context.json。</summary>
public sealed class AutoAnswerSettingsService : IAutoAnswerSettingsService
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AI-Tool-Box", "auto_answer_settings.json");

    private readonly ILogger _logger;

    /// <summary>当前设置（构造时从磁盘加载，失败或为空则使用默认站点档案）。</summary>
    public AutoAnswerSettings Settings { get; private set; }

    /// <summary>本机题库 / 答题上下文。</summary>
    public AutoAnswerContextStore Context { get; }

    /// <summary>初始化并加载设置。</summary>
    public AutoAnswerSettingsService(ILogger logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        Settings = Load();
        Context = new AutoAnswerContextStore(_logger);
    }

    /// <inheritdoc/>
    public AutoAnswerSiteProfile SelectedSite
    {
        get
        {
            var s = Settings;
            if (s.Sites.Count == 0)
            {
                s.Sites.Add(new AutoAnswerSiteProfile());
            }
            var site = s.Sites.FirstOrDefault(x => x.Id == s.SelectedSiteId) ?? s.Sites[0];
            s.SelectedSiteId = site.Id;
            return site;
        }
    }

    private AutoAnswerSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var s = JsonSerializer.Deserialize<AutoAnswerSettings>(json);
                if (s is not null && s.Sites.Count > 0)
                {
                    if (string.IsNullOrEmpty(s.SelectedSiteId) || s.Sites.All(x => x.Id != s.SelectedSiteId))
                    {
                        s.SelectedSiteId = s.Sites[0].Id;
                    }
                    _logger.Information("自动答题设置已加载：{Count} 个站点档案", s.Sites.Count);
                    return s;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "自动答题设置加载失败，使用默认配置");
        }

        var def = new AutoAnswerSettings();
        def.Sites.Add(new AutoAnswerSiteProfile());
        def.SelectedSiteId = def.Sites[0].Id;
        return def;
    }

    /// <inheritdoc/>
    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Settings, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, FilePath, overwrite: true);
            _logger.Information("自动答题设置已保存：{File}", FilePath);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "自动答题设置保存失败");
        }
    }
}

/// <summary>自动答题上下文条目（最小题库用例模型）：标题 + 题目 + 参考答案 + 标签。</summary>
public sealed class AutoAnswerContextItem
{
    /// <summary>条目 Id（导入合并时的主键）。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>标题（可选；用于与当前题面做相关性匹配）。</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>题目（必填）。</summary>
    public string Question { get; set; } = string.Empty;

    /// <summary>参考答案 / 代码。</summary>
    public string Answer { get; set; } = string.Empty;

    /// <summary>标签（逗号分隔）。</summary>
    public string Tags { get; set; } = string.Empty;

    /// <summary>最后更新时间（UTC）。</summary>
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>自动答题上下文文件（可导出分享 / 从文件导入合并）。</summary>
public sealed class AutoAnswerContextFile
{
    /// <summary>文件格式标识。</summary>
    public string Schema { get; set; } = "ai-tool-box.auto-answer-context";

    /// <summary>格式版本。</summary>
    public int Version { get; set; } = 1;

    /// <summary>导出时间（UTC）。</summary>
    public DateTime ExportedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>用例条目。</summary>
    public List<AutoAnswerContextItem> Items { get; set; } = new();
}

/// <summary>本机题库 / 答题上下文存储：%LOCALAPPDATA%\AI-Tool-Box\auto_answer_context.json。
/// 自动答题的离线推理（进程内模型）与联网 API 两条链路都会在请求前读取同一份上下文。</summary>
public sealed class AutoAnswerContextStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly ILogger _logger;
    private readonly object _ioLock = new();
    private AutoAnswerContextFile _data;

    /// <summary>默认存储路径。</summary>
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AI-Tool-Box", "auto_answer_context.json");

    /// <summary>实际使用的存储文件路径。</summary>
    public string FilePath { get; }

    /// <summary>初始化并加载上下文（<paramref name="filePath"/> 为空时使用默认路径；便于离线测试注入临时路径）。</summary>
    public AutoAnswerContextStore(ILogger logger, string? filePath = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        FilePath = string.IsNullOrWhiteSpace(filePath) ? DefaultPath : filePath;
        _data = new AutoAnswerContextFile();
        Load();
    }

    /// <summary>当前条目数。</summary>
    public int Count
    {
        get { lock (_ioLock) { return _data.Items.Count; } }
    }

    /// <summary>从磁盘重新加载（失败时保持空上下文）。</summary>
    public void Load()
    {
        lock (_ioLock)
        {
            try
            {
                if (!File.Exists(FilePath))
                {
                    _data = new AutoAnswerContextFile();
                    return;
                }
                var json = File.ReadAllText(FilePath);
                if (string.IsNullOrWhiteSpace(json))
                {
                    _data = new AutoAnswerContextFile();
                    return;
                }
                var file = JsonSerializer.Deserialize<AutoAnswerContextFile>(json, JsonOptions) ?? new AutoAnswerContextFile();
                file.Items ??= new List<AutoAnswerContextItem>();
                // 丢弃空题目的脏数据，并补齐 Id / 空字符串
                file.Items = file.Items
                    .Where(x => x is not null && !string.IsNullOrWhiteSpace(x.Question))
                    .Select(Normalize)
                    .ToList();
                _data = file;
                _logger.Information("自动答题上下文已加载：{Count} 条（{File}）", _data.Items.Count, FilePath);
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "自动答题上下文加载失败，使用空题库：{File}", FilePath);
                _data = new AutoAnswerContextFile();
            }
        }
    }

    /// <summary>把当前上下文写入磁盘（先写临时文件再替换，避免半截文件）。</summary>
    public void Save()
    {
        try
        {
            lock (_ioLock)
            {
                var json = JsonSerializer.Serialize(_data, JsonOptions);
                var dir = Path.GetDirectoryName(FilePath);
                if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, json, Encoding.UTF8);
                File.Move(tmp, FilePath, overwrite: true);
            }
            _logger.Information("自动答题上下文已保存：{File}", FilePath);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "自动答题上下文保存失败：{File}", FilePath);
        }
    }

    /// <summary>添加或更新条目（Id 已存在则覆盖），并立即落盘。</summary>
    public void AddOrUpdate(AutoAnswerContextItem item)
    {
        if (item is null) throw new ArgumentNullException(nameof(item));
        lock (_ioLock)
        {
            Normalize(item);
            item.UpdatedAtUtc = DateTime.UtcNow;
            var idx = _data.Items.FindIndex(x => x.Id == item.Id);
            if (idx >= 0) _data.Items[idx] = item;
            else _data.Items.Insert(0, item);
        }
        Save();
    }

    /// <summary>清空全部条目，并立即落盘。</summary>
    public void Clear()
    {
        lock (_ioLock) { _data.Items.Clear(); }
        Save();
    }

    /// <summary>把上下文序列化为可分享的 JSON 文本。</summary>
    public string ExportToJson()
    {
        AutoAnswerContextFile copy;
        lock (_ioLock)
        {
            copy = new AutoAnswerContextFile
            {
                ExportedAtUtc = DateTime.UtcNow,
                Items = _data.Items.Select(Clone).ToList()
            };
        }
        return JsonSerializer.Serialize(copy, JsonOptions);
    }

    /// <summary>从 JSON 文本导入并合并（支持完整上下文文件或裸数组）；按 Id 或「标题+题目」去重。
    /// 返回新增/更新的条目数。</summary>
    public int ImportFromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return 0;
        var incoming = ParseItems(json);
        if (incoming.Count == 0) return 0;

        int affected = 0;
        lock (_ioLock)
        {
            foreach (var raw in incoming)
            {
                if (raw is null || string.IsNullOrWhiteSpace(raw.Question)) continue;
                var src = Normalize(raw);
                var match = _data.Items.FirstOrDefault(x => x.Id == src.Id)
                    ?? _data.Items.FirstOrDefault(x => SameContent(x, src));
                if (match is null)
                {
                    src.UpdatedAtUtc = DateTime.UtcNow;
                    _data.Items.Insert(0, src);
                }
                else
                {
                    match.Title = src.Title;
                    match.Question = src.Question;
                    match.Answer = src.Answer;
                    match.Tags = src.Tags;
                    match.UpdatedAtUtc = DateTime.UtcNow;
                }
                affected++;
            }
        }
        Save();
        _logger.Information("自动答题上下文导入：{Count} 条，当前共 {Total} 条", affected, Count);
        return affected;
    }

    /// <summary>按当前题面挑选相关用例，生成注入到提示词前的上下文片段（无条目时返回空串）。</summary>
    public string BuildPrompt(string? currentProblem = null, int maxItems = 5, int maxChars = 4000)
    {
        List<AutoAnswerContextItem> items;
        lock (_ioLock) { items = _data.Items.ToList(); }
        return BuildPromptText(items, currentProblem, maxItems, maxChars);
    }

    /// <summary>纯函数：从给定条目集合构建上下文片段（便于离线测试；不读取磁盘）。</summary>
    public static string BuildPromptText(
        IEnumerable<AutoAnswerContextItem>? items,
        string? currentProblem = null,
        int maxItems = 5,
        int maxChars = 4000)
    {
        if (items is null || maxItems < 1 || maxChars < 1) return string.Empty;
        var valid = items.Where(x => x is not null && !string.IsNullOrWhiteSpace(x.Question)).ToList();
        if (valid.Count == 0) return string.Empty;

        var picked = valid
            .Select(x => new { Item = x, Score = Relevance(x, currentProblem) })
            .OrderByDescending(o => o.Score)
            .ThenByDescending(o => o.Item.UpdatedAtUtc)
            .Take(maxItems)
            .Select(o => o.Item)
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine("【本机题库参考（来自本机已保存的用例；若与当前题目相关，请优先复用其解法思路）】");
        var index = 0;
        foreach (var item in picked)
        {
            index++;
            var block = new StringBuilder();
            block.Append(index).Append(". ");
            if (!string.IsNullOrWhiteSpace(item.Title)) block.Append("标题：").Append(item.Title.Trim()).Append(' ');
            if (!string.IsNullOrWhiteSpace(item.Tags)) block.Append("标签：").Append(item.Tags.Trim());
            block.AppendLine();
            block.AppendLine("题目：" + Clip(item.Question.Trim(), 1200));
            if (!string.IsNullOrWhiteSpace(item.Answer))
            {
                block.AppendLine("参考答案：" + Clip(item.Answer.Trim(), 1200));
            }
            if (sb.Length + block.Length > maxChars) break;
            sb.Append(block);
        }
        sb.AppendLine("【题库参考结束】");
        return sb.ToString().Trim();
    }

    /// <summary>简单相关性打分：标题命中 100，题干前 40 字命中 80，标签命中 20/个。</summary>
    private static int Relevance(AutoAnswerContextItem item, string? problem)
    {
        if (string.IsNullOrWhiteSpace(problem)) return 0;
        var s = 0;
        var title = (item.Title ?? string.Empty).Trim();
        if (title.Length >= 2 && problem.Contains(title, StringComparison.OrdinalIgnoreCase)) s += 100;

        var question = (item.Question ?? string.Empty).Trim();
        var probe = question.Length <= 40 ? question : question[..40];
        if (probe.Length >= 8 && problem.Contains(probe, StringComparison.OrdinalIgnoreCase)) s += 80;

        foreach (var tag in (item.Tags ?? string.Empty).Split(new[] { ',', '，', ';', '；', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (tag.Length >= 2 && problem.Contains(tag, StringComparison.OrdinalIgnoreCase)) s += 20;
        }
        return s;
    }

    private static List<AutoAnswerContextItem> ParseItems(string json)
    {
        var text = json.Trim();
        try
        {
            if (text.StartsWith("[", StringComparison.Ordinal))
            {
                return JsonSerializer.Deserialize<List<AutoAnswerContextItem>>(text, JsonOptions) ?? new();
            }
            var file = JsonSerializer.Deserialize<AutoAnswerContextFile>(text, JsonOptions);
            return file?.Items ?? new();
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("上下文文件不是有效的 JSON，或格式与本机题库不一致。", ex);
        }
    }

    private static bool SameContent(AutoAnswerContextItem a, AutoAnswerContextItem b)
        => string.Equals((a.Title ?? string.Empty).Trim(), (b.Title ?? string.Empty).Trim(), StringComparison.Ordinal)
           && string.Equals((a.Question ?? string.Empty).Trim(), (b.Question ?? string.Empty).Trim(), StringComparison.Ordinal);

    private static AutoAnswerContextItem Normalize(AutoAnswerContextItem item)
    {
        if (string.IsNullOrWhiteSpace(item.Id)) item.Id = Guid.NewGuid().ToString("N");
        item.Title = (item.Title ?? string.Empty).Trim();
        item.Question = item.Question ?? string.Empty;
        item.Answer = item.Answer ?? string.Empty;
        item.Tags = (item.Tags ?? string.Empty).Trim();
        return item;
    }

    private static AutoAnswerContextItem Clone(AutoAnswerContextItem item) => new()
    {
        Id = item.Id,
        Title = item.Title,
        Question = item.Question,
        Answer = item.Answer,
        Tags = item.Tags,
        UpdatedAtUtc = item.UpdatedAtUtc
    };

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
