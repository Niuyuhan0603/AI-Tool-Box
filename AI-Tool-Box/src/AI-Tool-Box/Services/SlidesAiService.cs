using AI_Tool_Box.Models;
using Serilog;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AI_Tool_Box.Services;

/// <summary>AI 生成的整套幻灯片大纲。</summary>
/// <param name="Title">整套幻灯片的标题。</param>
/// <param name="Slides">各页内容（顺序即插入顺序）。</param>
public sealed record SlideOutline(string Title, IReadOnlyList<SlideOutlineItem> Slides);

/// <summary>AI 生成的单页幻灯片。</summary>
/// <param name="Title">页面标题。</param>
/// <param name="Bullets">要点列表（每条非空）。</param>
/// <param name="Notes">可选的演讲备注，写入 HTML 注释。</param>
public sealed record SlideOutlineItem(string Title, IReadOnlyList<string> Bullets, string? Notes);

/// <summary>AI 幻灯片大纲生成失败：附带最后一次原始输出，便于用户排查提示词/模型问题。</summary>
public sealed class SlidesAiException : Exception
{
    /// <summary>最后一次模型原始输出（截断到 2000 字）。</summary>
    public string RawOutput { get; }

    /// <summary>实际尝试次数。</summary>
    public int Attempts { get; }

    /// <summary>构造失败异常。</summary>
    public SlidesAiException(string message, string? rawOutput, int attempts, Exception? inner = null)
        : base(message, inner)
    {
        RawOutput = Truncate(rawOutput, 2000);
        Attempts = attempts;
    }

    internal static string Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text.Length <= max ? text : text[..max] + "\n…（已截断，共 " + text.Length + " 字）";
    }
}

/// <summary>AI 结构化幻灯片大纲服务契约。</summary>
public interface ISlidesAiService
{
    /// <summary>
    /// 按 JSON Schema 生成幻灯片大纲；输出不合规时自动重试（最多 3 次），
    /// 仍失败则抛出 <see cref="SlidesAiException"/>（含最后一次原始输出）。
    /// </summary>
    /// <param name="topic">演示主题。</param>
    /// <param name="slideCount">期望页数（1–20，服务侧允许模型输出 1–40 页）。</param>
    /// <param name="model">模型标识；为空时使用当前档案的默认模型。</param>
    /// <param name="ct">取消令牌。</param>
    Task<SlideOutline> GenerateOutlineAsync(string topic, int slideCount = 6, string? model = null,
        CancellationToken ct = default);
}

/// <summary>
/// 幻灯片大纲生成：提示词内联 JSON Schema + 示例，剥离代码围栏后按 Schema 严格校验，
/// 校验失败自动带错误摘要重试（最多 3 次）。本地免鉴权档案走进程内推理，其余走云端档案。
/// </summary>
public sealed class SlidesAiService : ISlidesAiService
{
    private const int MaxAttempts = 3;
    private const int MaxSlides = 40;
    private const int MaxBulletsPerSlide = 8;
    private const int MaxErrorSummaryChars = 500;

    private readonly ILogger _logger;
    private readonly IOllamaService _local;
    private readonly IAiQuickService _ai;

    /// <summary>构造：注入日志、进程内推理与一次性云/本地调用服务。</summary>
    public SlidesAiService(ILogger logger, IOllamaService local, IAiQuickService ai)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _local = local ?? throw new ArgumentNullException(nameof(local));
        _ai = ai ?? throw new ArgumentNullException(nameof(ai));
    }

    /// <inheritdoc/>
    public async Task<SlideOutline> GenerateOutlineAsync(string topic, int slideCount = 6, string? model = null,
        CancellationToken ct = default)
    {
        topic = (topic ?? string.Empty).Trim();
        if (topic.Length == 0) throw new ArgumentException("请填写演示主题。", nameof(topic));
        var count = Math.Clamp(slideCount, 1, 20);

        var profile = _ai.ResolveProfile()
                      ?? throw new SlidesAiException("未配置 AI 提供商，请先到「设置 → AI API 配置」添加档案与模型。",
                          null, 0);
        var useLocal = profile.NoKeyRequired && OllamaService.IsLoopbackEndpoint(profile.BaseUrl);
        var useModel = string.IsNullOrWhiteSpace(model) ? profile.DefaultModel : model.Trim();

        if (string.IsNullOrWhiteSpace(useModel) && useLocal)
        {
            var models = await _local.ListModelsAsync(ct);
            useModel = models.FirstOrDefault() ?? string.Empty;
        }
        if (string.IsNullOrWhiteSpace(useModel))
        {
            throw new SlidesAiException("未选择模型，请先在设置里配置模型。", null, 0);
        }

        _logger.Information("AI 幻灯片大纲请求：主题={Topic}，页数={Count}，模型={Model}，通道={Channel}",
            topic, count, useModel, useLocal ? "本地" : profile.DisplayName);

        string? lastError = null;
        var lastRaw = string.Empty;
        var total = Stopwatch.StartNew();

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var prompt = BuildPrompt(topic, count, lastError);
            var stopwatch = Stopwatch.StartNew();
            string raw;
            try
            {
                raw = await CallModelAsync(profile, useLocal, useModel, prompt, ct);
            }
            catch (OperationCanceledException)
            {
                _logger.Information("AI 幻灯片大纲请求已取消：模型={Model}，已尝试={Attempts}次", useModel, attempt);
                throw;
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "AI 幻灯片大纲调用失败：模型={Model}，尝试={Attempt}，耗时={Elapsed}ms",
                    useModel, attempt, stopwatch.ElapsedMilliseconds);
                throw new SlidesAiException(
                    $"调用模型失败：{ex.Message}（已尝试 {attempt} 次）", lastRaw, attempt, ex);
            }
            stopwatch.Stop();
            lastRaw = raw;

            try
            {
                var outline = ParseAndValidate(raw);
                total.Stop();
                _logger.Information(
                    "AI 幻灯片大纲生成成功：模型={Model}，页数={Slides}，重试={Retries}次，总耗时={Elapsed}ms",
                    useModel, outline.Slides.Count, attempt - 1, total.ElapsedMilliseconds);
                return outline;
            }
            catch (OutlineFormatException ex)
            {
                lastError = ex.Message;
                _logger.Warning(
                    "AI 幻灯片大纲输出不合规：模型={Model}，尝试={Attempt}/{Max}，耗时={Elapsed}ms，原因={Error}",
                    useModel, attempt, MaxAttempts, stopwatch.ElapsedMilliseconds, ex.Message);
            }
        }

        total.Stop();
        _logger.Error(
            "AI 幻灯片大纲连续 {Max} 次输出不合规：模型={Model}，总耗时={Elapsed}ms，最后原因={Error}",
            MaxAttempts, useModel, total.ElapsedMilliseconds, lastError);

        throw new SlidesAiException(
            $"AI 生成结果已自动重试 {MaxAttempts} 次仍不符合 JSON Schema（{lastError}）。"
            + "请尝试更换模型或简化主题后重试。",
            lastRaw, MaxAttempts);
    }

    /// <summary>按档案类型选择本地进程内推理或云端一次性调用，收集完整输出。</summary>
    private async Task<string> CallModelAsync(AiAssistProfile profile, bool local, string model, string prompt,
        CancellationToken ct)
    {
        if (local)
        {
            var sb = new StringBuilder();
            await _local.GenerateStreamAsync(model, prompt, chunk => sb.Append(chunk), ct);
            return sb.ToString();
        }

        return await _ai.AskAsync(profile, model,
            "你是严格的 JSON 生成器，只输出符合用户要求 JSON Schema 的 JSON 对象，不要解释，不要 Markdown 代码围栏。",
            prompt, null, ct);
    }

    /// <summary>构造提示词：内联 Schema、示例与重试时的上次错误摘要。</summary>
    private static string BuildPrompt(string topic, int slideCount, string? previousError)
    {
        var sb = new StringBuilder();
        sb.AppendLine("请为主题生成一套演示文稿大纲。你只能输出一个 JSON 对象，不要输出解释文字，也不要使用 Markdown 代码围栏。");
        sb.AppendLine();
        sb.AppendLine("JSON Schema：");
        sb.AppendLine("""
{
  "type": "object",
  "required": ["title", "slides"],
  "additionalProperties": false,
  "properties": {
    "title": { "type": "string", "description": "整套幻灯片标题，非空" },
    "slides": {
      "type": "array",
      "minItems": 1,
      "maxItems": 40,
      "items": {
        "type": "object",
        "required": ["title", "bullets"],
        "additionalProperties": false,
        "properties": {
          "title": { "type": "string", "description": "单页标题，非空" },
          "bullets": {
            "type": "array",
            "minItems": 1,
            "maxItems": 8,
            "items": { "type": "string", "minLength": 1 }
          },
          "notes": { "type": "string", "description": "可选，演讲备注" }
        }
      }
    }
  }
}
""");
        sb.AppendLine();
        sb.AppendLine("示例输出（仅示意结构，内容需按主题重写）：");
        sb.AppendLine("""{"title":"示例主题","slides":[{"title":"什么是示例","bullets":["第一条要点","第二条要点"],"notes":"可选备注"}]}""");
        sb.AppendLine();
        sb.Append($"请生成约 {slideCount} 页（1–40 页均可接受）；每页 bullets 1–8 条且每条非空；全部使用简体中文。");
        sb.AppendLine();
        sb.AppendLine($"主题：{topic}");
        if (!string.IsNullOrWhiteSpace(previousError))
        {
            sb.AppendLine();
            sb.AppendLine($"上次输出不合规：{previousError}，请只输出合法 JSON，不要重复同样的错误。");
        }
        return sb.ToString();
    }

    /// <summary>剥离代码围栏与前后解释文字，取第一个 { 到最后一个 } 之间的内容。</summary>
    private static string ExtractJsonObject(string? raw)
    {
        var text = raw?.Trim() ?? string.Empty;
        if (text.Length == 0) throw new OutlineFormatException("模型返回为空。");

        text = Regex.Replace(text, "```[A-Za-z0-9_-]*", string.Empty);
        text = text.Replace("```", string.Empty, StringComparison.Ordinal);

        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) throw new OutlineFormatException("未找到 JSON 对象（缺少 { 或 }）。");
        return text[start..(end + 1)];
    }

    /// <summary>解析并按 Schema 校验；任何不合规都汇总为 <see cref="OutlineFormatException"/>。</summary>
    private static SlideOutline ParseAndValidate(string raw)
    {
        var json = ExtractJsonObject(raw);
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new OutlineFormatException($"JSON 解析失败：{ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new OutlineFormatException("根节点必须是 JSON 对象。");

            var errors = new List<string>();
            var outlineTitle = ReadRequiredString(root, "title", "title", errors);
            var slides = new List<SlideOutlineItem>();

            if (!root.TryGetProperty("slides", out var slidesElement))
            {
                errors.Add("缺少 slides 数组");
            }
            else if (slidesElement.ValueKind != JsonValueKind.Array)
            {
                errors.Add("slides 必须是数组");
            }
            else
            {
                var total = slidesElement.GetArrayLength();
                if (total == 0) errors.Add("slides 不能为空");
                if (total > MaxSlides) errors.Add($"slides 共 {total} 页，超过上限 {MaxSlides} 页");

                var index = 0;
                foreach (var item in slidesElement.EnumerateArray())
                {
                    index++;
                    var prefix = $"slides[{index}]";
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        errors.Add(prefix + " 必须是对象");
                        continue;
                    }

                    var itemTitle = ReadRequiredString(item, "title", prefix + ".title", errors);
                    var bullets = new List<string>();

                    if (!item.TryGetProperty("bullets", out var bulletsElement))
                    {
                        errors.Add(prefix + ".bullets 缺失");
                    }
                    else if (bulletsElement.ValueKind != JsonValueKind.Array)
                    {
                        errors.Add(prefix + ".bullets 必须是数组");
                    }
                    else
                    {
                        var bulletCount = bulletsElement.GetArrayLength();
                        if (bulletCount == 0) errors.Add(prefix + ".bullets 不能为空");
                        if (bulletCount > MaxBulletsPerSlide)
                            errors.Add($"{prefix}.bullets 有 {bulletCount} 条，超过上限 {MaxBulletsPerSlide} 条");

                        var bulletIndex = 0;
                        foreach (var bullet in bulletsElement.EnumerateArray())
                        {
                            bulletIndex++;
                            if (bullet.ValueKind != JsonValueKind.String)
                            {
                                errors.Add($"{prefix}.bullets[{bulletIndex}] 必须是字符串");
                                continue;
                            }
                            var text = (bullet.GetString() ?? string.Empty).Trim();
                            if (text.Length == 0)
                            {
                                errors.Add($"{prefix}.bullets[{bulletIndex}] 不能为空");
                                continue;
                            }
                            bullets.Add(text);
                        }
                    }

                    string? notes = null;
                    if (item.TryGetProperty("notes", out var notesElement))
                    {
                        if (notesElement.ValueKind == JsonValueKind.String)
                            notes = notesElement.GetString()?.Trim();
                        else if (notesElement.ValueKind != JsonValueKind.Null)
                            errors.Add(prefix + ".notes 必须是字符串");
                    }

                    if (itemTitle is not null && bullets.Count > 0)
                        slides.Add(new SlideOutlineItem(itemTitle, bullets, notes));
                }
            }

            if (errors.Count > 0) throw new OutlineFormatException(BuildErrorSummary(errors));
            return new SlideOutline(outlineTitle!, slides);
        }
    }

    private static string? ReadRequiredString(JsonElement obj, string name, string label, ICollection<string> errors)
    {
        if (!obj.TryGetProperty(name, out var element))
        {
            errors.Add(label + " 缺失");
            return null;
        }
        if (element.ValueKind != JsonValueKind.String)
        {
            errors.Add(label + " 必须是字符串");
            return null;
        }
        var text = (element.GetString() ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            errors.Add(label + " 不能为空");
            return null;
        }
        return text;
    }

    private static string BuildErrorSummary(IReadOnlyList<string> errors)
    {
        var head = string.Join("；", errors.Take(6));
        if (errors.Count > 6) head += $"（另有 {errors.Count - 6} 项问题）";
        return head.Length <= MaxErrorSummaryChars ? head : head[..MaxErrorSummaryChars] + "…";
    }

    /// <summary>内部：输出不合规（会触发自动重试）。</summary>
    private sealed class OutlineFormatException : Exception
    {
        public OutlineFormatException(string message) : base(message)
        {
        }
    }
}
