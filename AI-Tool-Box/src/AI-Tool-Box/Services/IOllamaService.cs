namespace AI_Tool_Box.Services;

/// <summary>一次本地推理的性能快照（用于「本地 AI 推理」页的性能监测表）。</summary>
public sealed class LocalInferenceMetric
{
    /// <summary>完成时间。</summary>
    public DateTime Timestamp { get; init; } = DateTime.Now;

    /// <summary>模型名称。</summary>
    public string Model { get; init; } = string.Empty;

    /// <summary>本次使用的上下文长度（token）。</summary>
    public uint ContextSize { get; init; }

    /// <summary>提示字符数。</summary>
    public int PromptChars { get; init; }

    /// <summary>生成字符数。</summary>
    public int ResponseChars { get; init; }

    /// <summary>总耗时（秒）。</summary>
    public double ElapsedSeconds { get; init; }

    /// <summary>生成 token 估算值（按输出字符数保守折算）。</summary>
    public int EstimatedTokens { get; init; }

    /// <summary>生成速度（估算 token/s）。</summary>
    public double TokensPerSecond { get; init; }

    /// <summary>首字延迟（毫秒；未收到内容时为 0）。</summary>
    public double FirstChunkMs { get; init; }

    /// <summary>表格显示：时间。</summary>
    public string TimeText => Timestamp.ToString("HH:mm:ss");

    /// <summary>表格显示：上下文。</summary>
    public string ContextText => ContextSize.ToString();

    /// <summary>表格显示：提示字符。</summary>
    public string PromptCharsText => PromptChars.ToString();

    /// <summary>表格显示：耗时。</summary>
    public string ElapsedText => $"{ElapsedSeconds:F1}s";

    /// <summary>表格显示：token 估算。</summary>
    public string TokenText => EstimatedTokens.ToString();

    /// <summary>表格显示：token/s。</summary>
    public string TpsText => $"{TokensPerSecond:F1}";

    /// <summary>表格显示：首字延迟。</summary>
    public string FirstChunkText => FirstChunkMs <= 0 ? "—" : $"{FirstChunkMs:F0}ms";
}

/// <summary>模型列表中带兼容性标记的条目（视觉模型 / 架构不支持时给出灰色标签与原因）。</summary>
public sealed record LocalModelInfo(
    string Name,
    string Path,
    bool Compatible,
    bool VisionModel,
    string? Architecture,
    string? Reason)
{
    /// <summary>列表右侧的灰色标签；可用模型为空串。</summary>
    public string BadgeText => Compatible ? "待运行时验证" : "文件不可用";

    /// <summary>由 GGUF 文件头解析结果构造。</summary>
    internal static LocalModelInfo From(string name, string path, GgufInfo info) => new(
        name, path, info.IsCompatible, info.IsVisionModel, info.Architecture, info.IncompatibilityReason);
}

/// <summary>进程内本地 AI 服务契约：列出模型目录中的模型与流式生成回答。</summary>
public interface IOllamaService
{
    /// <summary>获取或设置服务基地址（兼容原有 HTTP 契约；进程内实现无实际作用）。</summary>
    string BaseUrl { get; set; }

    /// <summary>当前生效的上下文长度（token），来自应用设置，下一次推理生效。</summary>
    uint ContextSize { get; }

    /// <summary>最近若干次推理的性能记录（按时间从旧到新）。</summary>
    IReadOnlyList<LocalInferenceMetric> GetRecentMetrics();

    /// <summary>依据最近推理的提示长度给出推荐的上下文长度（token）。</summary>
    /// <returns>推荐值（1024/2048/4096/8192/16384）与推荐理由。</returns>
    (int ContextSize, string Reason) RecommendContextSize();

    /// <summary>列出模型目录（含子目录）中的 GGUF 模型。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>模型名称列表；服务不可用时返回空列表。</returns>
    Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken = default);

    /// <summary>列出模型并附带兼容性标记（视觉模型 / 架构不支持），用于在列表中提前提示。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>模型条目列表；实现不支持时返回空列表。</returns>
    Task<IReadOnlyList<LocalModelInfo>> ListModelInfosAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<LocalModelInfo>>(Array.Empty<LocalModelInfo>());

    /// <summary>流式生成回答，按增量片段回调。</summary>
    /// <param name="model">目标模型名称。</param>
    /// <param name="prompt">提示词文本。</param>
    /// <param name="onChunk">每收到一段增量文本时的回调。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>表示生成完成的任务。</returns>
    Task GenerateStreamAsync(string model, string prompt, Action<string> onChunk, CancellationToken cancellationToken = default);

    /// <summary>多轮流式对话（携带历史消息，最后一条作为本轮输入）。供右侧栏 AI 辅助等聊天场景使用。</summary>
    /// <param name="model">目标模型名称。</param>
    /// <param name="turns">完整对话历史（至少一条）。</param>
    /// <param name="onChunk">每收到一段增量文本时的回调。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task GenerateChatStreamAsync(string model, IReadOnlyList<Models.ChatTurn> turns, Action<string> onChunk,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 预留：加载视觉多模态模型（如 HunyuanOCR 1B），用于后续图文问答 / 截图 OCR 场景。
    /// 当前进程内推理后端尚未实现，默认返回 false（调用方应据此降级为纯文本模型）。
    /// </summary>
    /// <param name="model">视觉模型名称或本地 GGUF 路径。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>是否加载成功。</returns>
    Task<bool> LoadVisionModelAsync(string model, CancellationToken cancellationToken = default)
        => Task.FromResult(false);
}
