using System.Text;
using System.Text.RegularExpressions;
using Serilog;

namespace AI_Tool_Box.Services;

/// <summary>
/// 本地 AI 文本后处理：用纯文本 GGUF 模型修正 OCR 乱码 / 错误断行，或规整 Markdown。
/// 仅做文本级处理，不替代图像 OCR（HunyuanOCR 等视觉模型无法用于本服务）。
/// </summary>
public interface ILocalAiTextProcessor
{
    /// <summary>是否存在至少一个可用于文本后处理的纯文本 GGUF（自动排除视觉模型）。</summary>
    Task<bool> IsAvailableAsync(CancellationToken ct = default);

    /// <summary>列出可用于文本后处理的纯文本模型名（已排除视觉/OCR 模型）。</summary>
    Task<IReadOnlyList<string>> ListTextModelsAsync(CancellationToken ct = default);

    /// <summary>
    /// 修正 OCR 文本：乱码、错误断行、粘连字符；保留原文信息，只返回正文。
    /// 无可用模型 / 加载失败 / 超时均返回原文，不阻断主流程。
    /// </summary>
    /// <param name="rawText">OCR 原始文本。</param>
    /// <param name="model">指定模型名；为空时自动选择第一个纯文本模型。</param>
    /// <param name="ct">取消令牌。</param>
    Task<string> PolishOcrTextAsync(string rawText, string? model = null, CancellationToken ct = default);

    /// <summary>
    /// 规整 Markdown：标题层级/多余空行/表格分隔行与列数；失败时返回原文。
    /// </summary>
    /// <param name="markdown">待规整的 Markdown。</param>
    /// <param name="model">指定模型名；为空时自动选择第一个纯文本模型。</param>
    /// <param name="ct">取消令牌。</param>
    Task<string> StructureMarkdownAsync(string markdown, string? model = null, CancellationToken ct = default);
}

/// <summary>
/// 基于进程内 <see cref="IOllamaService"/> 的本地文本后处理实现：
/// 按段落边界把文本切成 ≤3000 字符的块（超长段落再按行/硬切），逐块流式生成并拼接。
/// </summary>
public sealed class LocalAiTextProcessor : ILocalAiTextProcessor
{
    /// <summary>单块最大字符数（越小越稳，但调用次数更多）。</summary>
    private const int ChunkLimit = 3000;

    /// <summary>单块推理超时：超时则保留该块原文继续下一块。</summary>
    private static readonly TimeSpan ChunkTimeout = TimeSpan.FromMinutes(3);

    private readonly IOllamaService _ollama;
    private readonly ILogger _logger;

    /// <summary>视觉/多模态模型名特征（命中即排除，避免把视觉模型当文本模型加载）。</summary>
    private static readonly string[] VisionKeywords =
    {
        "vision", "llava", "hunyuanocr", "hunyuan-ocr", "hunyuan_ocr", "ocr", "moondream",
        "minicpm-v", "internvl", "pixtral", "smolvlm", "idefics", "molmo", "glm-4v",
        "cogvlm", "fuyu", "donut", "deepseek-vl", "janus", "emu3",
    };

    /// <summary>独立的 "vl" 词元（如 qwen2.5-vl / qwen2.5vl），避免误伤普通含 vl 的名字。</summary>
    private static readonly Regex VlToken = new(@"(?<![a-z])vl(?![a-z])", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>非对话模型名特征（嵌入/重排/语音），不能用于文本生成后处理。</summary>
    private static readonly string[] NonChatKeywords = { "embed", "bge", "gte-", "rerank", "minilm", "whisper", "clip", "tts" };

    /// <summary>初始化文本后处理器。</summary>
    public LocalAiTextProcessor(ILogger logger, IOllamaService ollama)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _ollama = ollama ?? throw new ArgumentNullException(nameof(ollama));
    }

    /// <summary>判断模型名是否属于视觉/多模态模型（简单文件名启发式）。</summary>
    public static bool IsVisionModelName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (VlToken.IsMatch(name)) return true;
        var lower = name.ToLowerInvariant();
        foreach (var keyword in VisionKeywords)
        {
            if (lower.Contains(keyword, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>判断是否为嵌入/重排/语音等非对话模型（不能用于文本生成）。</summary>
    private static bool IsNonChatModelName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var lower = name.ToLowerInvariant();
        foreach (var keyword in NonChatKeywords)
        {
            if (lower.Contains(keyword, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<string>> ListTextModelsAsync(CancellationToken ct = default)
    {
        try
        {
            var all = await _ollama.ListModelsAsync(ct).ConfigureAwait(false);
            return all
                .Where(m => !string.IsNullOrWhiteSpace(m) && !IsVisionModelName(m) && !IsNonChatModelName(m))
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "枚举本地模型失败（本地 AI 后处理不可用）");
            return Array.Empty<string>();
        }
    }

    /// <inheritdoc/>
    public async Task<bool> IsAvailableAsync(CancellationToken ct = default)
        => (await ListTextModelsAsync(ct).ConfigureAwait(false)).Count > 0;

    /// <inheritdoc/>
    public async Task<string> PolishOcrTextAsync(string rawText, string? model = null, CancellationToken ct = default)
        => await ProcessAsync(rawText, model, BuildOcrPrompt, "OCR 纠正", ct).ConfigureAwait(false);

    /// <inheritdoc/>
    public async Task<string> StructureMarkdownAsync(string markdown, string? model = null, CancellationToken ct = default)
        => await ProcessAsync(markdown, model, BuildMarkdownPrompt, "Markdown 规整", ct).ConfigureAwait(false);

    // ==================== 处理管线 ====================

    /// <summary>分块 → 逐块生成 → 拼接；任一块失败保留该块原文，全部失败返回原文。</summary>
    private async Task<string> ProcessAsync(string text, string? model, Func<string, string> promptFactory, string taskName,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text)) return text;

        string? useModel;
        List<string> chunks;
        try
        {
            useModel = await ResolveModelAsync(model, ct).ConfigureAwait(false);
            if (useModel is null)
            {
                _logger.Information("本地 AI 后处理（{Task}）跳过：没有可用的纯文本 GGUF 模型", taskName);
                return text;
            }
            chunks = SplitIntoChunks(text, ChunkLimit).ToList();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "本地 AI 后处理（{Task}）准备阶段失败，返回原文", taskName);
            return text;
        }

        if (chunks.Count == 0) return text;

        var builder = new StringBuilder(text.Length + 64);
        var succeeded = 0;
        for (int i = 0; i < chunks.Count; i++)
        {
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);

            var chunk = chunks[i];
            var polished = await RunChunkAsync(useModel, promptFactory(chunk), taskName, i + 1, chunks.Count, ct)
                .ConfigureAwait(false);
            if (polished is null)
            {
                builder.Append(chunk); // 该块失败：保留原文，不阻断后续
            }
            else
            {
                builder.Append(polished);
                succeeded++;
            }
            if (i < chunks.Count - 1) builder.Append("\n\n");
        }

        if (succeeded == 0)
        {
            _logger.Warning("本地 AI 后处理（{Task}）全部文本块失败，已返回原文", taskName);
            return text;
        }

        _logger.Information("本地 AI 后处理（{Task}）完成：{Ok}/{Total} 块，模型 {Model}", taskName, succeeded, chunks.Count, useModel);
        return builder.ToString().Trim();
    }

    /// <summary>单块推理：超时/异常返回 null（调用方回退原文）。</summary>
    private async Task<string?> RunChunkAsync(string model, string prompt, string taskName, int index, int total,
        CancellationToken ct)
    {
        var sb = new StringBuilder();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(ChunkTimeout);
            await _ollama.GenerateStreamAsync(model, prompt, t =>
            {
                if (!string.IsNullOrEmpty(t)) sb.Append(t);
            }, cts.Token).ConfigureAwait(false);

            var result = StripFence(sb.ToString().Trim());
            if (result.Length == 0)
            {
                _logger.Warning("本地 AI 后处理（{Task}）第 {Index}/{Total} 块返回空内容，保留原文", taskName, index, total);
                return null;
            }
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.Warning("本地 AI 后处理（{Task}）第 {Index}/{Total} 块超时（{Sec}s），保留原文", taskName, index, total,
                ChunkTimeout.TotalSeconds);
            return null;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "本地 AI 后处理（{Task}）第 {Index}/{Total} 块失败，保留原文", taskName, index, total);
            return null;
        }
    }

    /// <summary>解析模型：指定模型必须是纯文本模型；否则自动取第一个纯文本模型。</summary>
    private async Task<string?> ResolveModelAsync(string? model, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(model) && !IsVisionModelName(model) && !IsNonChatModelName(model))
        {
            return model.Trim();
        }
        var models = await ListTextModelsAsync(ct).ConfigureAwait(false);
        return models.Count > 0 ? models[0] : null;
    }

    // ==================== 分块 ====================

    /// <summary>
    /// 按段落（空行）边界切块，每块 ≤ <paramref name="limit"/> 字符；
    /// 单个超长段落再按行切，仍超长则按字符硬切。
    /// </summary>
    private static IEnumerable<string> SplitIntoChunks(string text, int limit)
    {
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var paragraphs = normalized.Split("\n\n", StringSplitOptions.None);
        var buffer = new StringBuilder();

        foreach (var paragraph in paragraphs)
        {
            if (paragraph.Length > limit)
            {
                if (buffer.Length > 0)
                {
                    yield return buffer.ToString();
                    buffer.Clear();
                }
                foreach (var piece in SplitLongParagraph(paragraph, limit))
                {
                    yield return piece;
                }
                continue;
            }

            var extra = buffer.Length == 0 ? paragraph.Length : buffer.Length + 2 + paragraph.Length;
            if (extra > limit)
            {
                yield return buffer.ToString();
                buffer.Clear();
            }
            if (buffer.Length > 0) buffer.Append("\n\n");
            buffer.Append(paragraph);
        }

        if (buffer.Length > 0) yield return buffer.ToString();
    }

    /// <summary>超长段落：优先按行聚合，单行仍超长则硬切。</summary>
    private static IEnumerable<string> SplitLongParagraph(string paragraph, int limit)
    {
        var lines = paragraph.Split('\n');
        var buffer = new StringBuilder();

        foreach (var line in lines)
        {
            if (line.Length > limit)
            {
                if (buffer.Length > 0)
                {
                    yield return buffer.ToString();
                    buffer.Clear();
                }
                for (int i = 0; i < line.Length; i += limit)
                {
                    yield return line.Substring(i, Math.Min(limit, line.Length - i));
                }
                continue;
            }

            if (buffer.Length > 0 && buffer.Length + 1 + line.Length > limit)
            {
                yield return buffer.ToString();
                buffer.Clear();
            }
            if (buffer.Length > 0) buffer.Append('\n');
            buffer.Append(line);
        }

        if (buffer.Length > 0) yield return buffer.ToString();
    }

    // ==================== 提示词 ====================

    /// <summary>OCR 纠正提示词：只修乱码/断行/粘连，不改写内容。</summary>
    private static string BuildOcrPrompt(string chunk) =>
        "你是严格的 OCR 文本校对员。请修复下面 OCR 识别结果中的乱码、错别字、错误断行与被粘连的字符，" +
        "并按语义合并被错误拆开的句子。\n" +
        "要求：\n" +
        "1. 只修复识别错误，完整保留原文信息、数字、专有名词与语言，不要改写、翻译、总结或增删内容；\n" +
        "2. 保留原有段落与列表结构；\n" +
        "3. 不要输出任何解释、前言或 Markdown 代码块，只输出修复后的正文；原文没有错误时原样返回。\n\n" +
        "<<<OCR 原文开始>>>\n" + chunk + "\n<<<OCR 原文结束>>>";

    /// <summary>Markdown 规整提示词：统一标题/空行/表格分隔行。</summary>
    private static string BuildMarkdownPrompt(string chunk) =>
        "你是 Markdown 排版校对员。请规整下面的 Markdown：\n" +
        "1. 标题使用规范的 # 至 ###### 层级，去掉标题行内多余空格；\n" +
        "2. 段落/标题之间最多保留一个空行，删除连续空行；\n" +
        "3. 每个表格必须有表头分隔行（如 | --- | --- |），且每行列数与表头一致；缺失时补齐；\n" +
        "4. 合并被错误拆开的段落与列表项，保持内容、顺序与原文语言不变，不要增删内容；\n" +
        "5. 不要解释，不要用代码块包裹整体结果，只输出规整后的 Markdown。\n\n" +
        "<<<Markdown 开始>>>\n" + chunk + "\n<<<Markdown 结束>>>";

    /// <summary>去掉模型误加的整段 ``` 围栏。</summary>
    private static string StripFence(string text)
    {
        if (!text.StartsWith("```", StringComparison.Ordinal)) return text;
        var firstLineEnd = text.IndexOf('\n');
        if (firstLineEnd < 0) return text;
        var end = text.LastIndexOf("```", StringComparison.Ordinal);
        if (end <= firstLineEnd) return text;
        return text[(firstLineEnd + 1)..end].Trim();
    }
}
