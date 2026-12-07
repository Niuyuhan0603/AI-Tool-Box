namespace AI_Tool_Box.Models;

/// <summary>右侧栏 AI 辅助的提供商配置档案（API-Key 不落此文件，单独存 DPAPI 密钥库）。</summary>
public sealed class AiAssistProfile
{
    /// <summary>唯一 ID（持久化与 DPAPI Key 名关联：assist:{Id}）。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>显示名称（如 "OpenAI"、"DeepSeek"、"本地 Ollama"）。</summary>
    public string DisplayName { get; set; } = "OpenAI 兼容";

    /// <summary>协议类型："openai" = OpenAI 兼容 chat/completions；"anthropic" = Anthropic /v1/messages。</summary>
    public string Kind { get; set; } = "openai";

    /// <summary>API 基地址（OpenAI 兼容含 /v1；Anthropic 填根地址）。</summary>
    public string BaseUrl { get; set; } = "https://api.openai.com/v1";

    /// <summary>默认模型标识（可在侧栏临时修改）。</summary>
    public string DefaultModel { get; set; } = "gpt-6.2-sol";

    /// <summary>该档案可选的模型候选（远端厂商来自预置表；本地档案运行时从本机读取）。</summary>
    public List<string> Models { get; set; } = new();

    /// <summary>是否免鉴权（本地服务如 Ollama，无需 API-Key）。</summary>
    public bool NoKeyRequired { get; set; }

    /// <summary>会话 ID：同一 ID 的请求在网关/代理侧归为同一会话（留空则自动生成）。</summary>
    public string SessionId { get; set; } = Guid.NewGuid().ToString("N")[..12];
}

/// <summary>主流 AI 厂商预填充信息（用户只填 API-Key 即可使用）。</summary>
public sealed class AiProviderPreset
{
    /// <summary>稳定标识（用于生成档案 Id 与 API-Key 存储名）。</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>厂商显示名（同时作为档案显示名）。</summary>
    public string DisplayName { get; init; } = string.Empty;

    /// <summary>协议类型："openai" / "anthropic"。</summary>
    public string Kind { get; init; } = "openai";

    /// <summary>API 基地址（OpenAI 兼容含 /v1；Anthropic 为根地址）。</summary>
    public string BaseUrl { get; init; } = string.Empty;

    /// <summary>该厂商可选模型列表（第一个为默认）。</summary>
    public IReadOnlyList<string> Models { get; init; } = Array.Empty<string>();

    /// <summary>是否免鉴权（本地服务）。</summary>
    public bool NoKeyRequired { get; init; }

    /// <summary>API-Key 申请/控制台地址（界面提示用）。</summary>
    public string ApplyUrl { get; init; } = string.Empty;

    /// <summary>补充说明（界面提示用）。</summary>
    public string Note { get; init; } = string.Empty;

    /// <inheritdoc/>
    public override string ToString() => DisplayName;
}

/// <summary>主流厂商预填充表（2026-12 常见服务；模型可自行改成账号可用名称）。</summary>
public static class AiProviderPresets
{
    /// <summary>全部预置厂商。</summary>
    public static IReadOnlyList<AiProviderPreset> All { get; } =
    [
        new()
        {
            Id = "deepseek",
            DisplayName = "DeepSeek（官方）",
            BaseUrl = "https://api.deepseek.com/v1",
            Models = ["deepseek-flash", "deepseek-v4-pro"],
            ApplyUrl = "https://platform.deepseek.com/api_keys",
            Note = "deepseek-flash = V4.1 Flash（快、便宜，2026-10-17 版本）；deepseek-v4-pro = 深度推理。旧名 deepseek-chat / deepseek-reasoner 已于 2026-07-24 停用"
        },
        new()
        {
            Id = "openai",
            DisplayName = "OpenAI",
            BaseUrl = "https://api.openai.com/v1",
            Models = ["gpt-6.2-sol", "gpt-6.2-astra", "gpt-5.2"],
            ApplyUrl = "https://platform.openai.com/api-keys"
        },
        new()
        {
            Id = "anthropic",
            DisplayName = "Anthropic Claude",
            Kind = "anthropic",
            BaseUrl = "https://api.anthropic.com",
            Models = ["claude-sonnet-5-5", "claude-opus-5-5", "claude-haiku-5-5", "claude-sonnet-5"],
            ApplyUrl = "https://console.anthropic.com/settings/keys"
        },
        new()
        {
            Id = "gemini",
            DisplayName = "Google Gemini（OpenAI 兼容）",
            BaseUrl = "https://generativelanguage.googleapis.com/v1beta/openai",
            Models = ["gemini-3.8-flash", "gemini-3.1-pro-preview", "gemini-3.5-flash-lite"],
            ApplyUrl = "https://aistudio.google.com/apikey"
        },
        new()
        {
            Id = "qwen",
            DisplayName = "阿里云通义千问（DashScope）",
            BaseUrl = "https://dashscope.aliyuncs.com/compatible-mode/v1",
            Models = ["qwen4-max", "qwen3.7-plus", "qwen3.8-flash", "deepseek-v4.1-flash"],
            ApplyUrl = "https://bailian.console.aliyun.com/",
            Note = "需要百炼/DashScope 的 API-Key（sk- 开头）"
        },
        new()
        {
            Id = "kimi",
            DisplayName = "月之暗面 Kimi",
            BaseUrl = "https://api.moonshot.cn/v1",
            Models = ["kimi-k3.1-pro", "kimi-k3", "kimi-k2.7-code", "kimi-k2.6"],
            ApplyUrl = "https://platform.moonshot.cn/console/api-keys"
        },
        new()
        {
            Id = "glm",
            DisplayName = "智谱 GLM",
            BaseUrl = "https://open.bigmodel.cn/api/paas/v4",
            Models = ["glm-5.4", "glm-5.3", "glm-5.3-flash", "glm-5.2"],
            ApplyUrl = "https://open.bigmodel.cn/usercenter/apikeys"
        },
        new()
        {
            Id = "qianfan",
            DisplayName = "百度千帆（文心 / 千帆大模型）",
            BaseUrl = "https://qianfan.baidubce.com/v2",
            Models = ["ernie-5.1", "ernie-5.0", "deepseek-v4.1-flash", "deepseek-v4-pro-0813"],
            ApplyUrl = "https://console.bce.baidu.com/iam/#/iam/apikey/list",
            Note = "千帆 v2 为 OpenAI 兼容端点，API-Key 填 IAM 的 API Key（也可在控制台创建应用获取）"
        },
        new()
        {
            Id = "siliconflow",
            DisplayName = "硅基流动 SiliconFlow",
            BaseUrl = "https://api.siliconflow.cn/v1",
            Models = ["deepseek-ai/DeepSeek-V4.1-Flash", "deepseek-ai/DeepSeek-V4-Flash",
                "Qwen/Qwen3.8-2.4T-A95B", "Qwen/Qwen3.5-9B"],
            ApplyUrl = "https://cloud.siliconflow.cn/account/ak"
        },
        new()
        {
            Id = "openrouter",
            DisplayName = "OpenRouter（聚合网关）",
            BaseUrl = "https://openrouter.ai/api/v1",
            Models = ["openai/gpt-6.2-sol", "anthropic/claude-sonnet-5.5",
                "deepseek/deepseek-v4.1-flash", "google/gemini-3.8-flash"],
            ApplyUrl = "https://openrouter.ai/keys",
            Note = "一个 Key 可用多家模型，模型名按 OpenRouter 命名"
        },
        new()
        {
            Id = "xai",
            DisplayName = "xAI Grok",
            BaseUrl = "https://api.x.ai/v1",
            Models = ["grok-4.7", "grok-4.6", "grok-4.5"],
            ApplyUrl = "https://console.x.ai/"
        },
        new()
        {
            Id = "doubao",
            DisplayName = "火山方舟 豆包",
            BaseUrl = "https://ark.cn-beijing.volces.com/api/v3",
            Models = ["doubao-seed-2-1-pro-260915", "doubao-seed-2-0-lite-260428", "doubao-seed-evolving"],
            ApplyUrl = "https://console.volcengine.com/ark",
            Note = "方舟通常要求填写推理接入点 ID（形如 ep-xxxx）作为模型名"
        },
        new()
        {
            Id = "ollama",
            DisplayName = "本地 AI 推理（免鉴权）",
            BaseUrl = "http://localhost:11434/v1",
            // 不预填假模型名：选中该厂商时会从本机读取实际可用模型
            Models = Array.Empty<string>(),
            NoKeyRequired = true,
            Note = "本地 llama.cpp（CUDA 显存适配），无需启动 Ollama；复用设置中的运行时和 GGUF，首次加载后常驻"
        }
    ];
}

/// <summary>右侧栏 AI 辅助持久化设置（不含 API-Key）。</summary>
public sealed class AiAssistSettings
{
    /// <summary>配置结构版本：0/1 = 旧版模型预置；2 = 2026-12 预置模型。</summary>
    public int SettingsVersion { get; set; }

    /// <summary>提供商档案列表。</summary>
    public List<AiAssistProfile> Profiles { get; set; } = CreateDefaultProfiles();

    /// <summary>当前选中的档案 Id。</summary>
    public string SelectedProfileId { get; set; } = string.Empty;

    /// <summary>生成默认档案集（Key 均留空，由用户在设置页自行填写）。</summary>
    public static List<AiAssistProfile> CreateDefaultProfiles() =>
    [
        new()
        {
            DisplayName = "OpenAI",
            Kind = "openai",
            BaseUrl = "https://api.openai.com/v1",
            DefaultModel = "gpt-6.2-sol",
            Models = ["gpt-6.2-sol", "gpt-6.2-astra", "gpt-5.2"]
        },
        new()
        {
            DisplayName = "DeepSeek",
            Kind = "openai",
            BaseUrl = "https://api.deepseek.com/v1",
            DefaultModel = "deepseek-flash",
            Models = ["deepseek-flash", "deepseek-v4-pro"]
        },
        new()
        {
            DisplayName = "Anthropic",
            Kind = "anthropic",
            BaseUrl = "https://api.anthropic.com",
            DefaultModel = "claude-sonnet-5-5",
            Models = ["claude-sonnet-5-5", "claude-opus-5-5", "claude-haiku-5-5", "claude-sonnet-5"]
        },
        new()
        {
            DisplayName = "Gemini（OpenAI 兼容端点）",
            Kind = "openai",
            BaseUrl = "https://generativelanguage.googleapis.com/v1beta/openai",
            DefaultModel = "gemini-3.8-flash",
            Models = ["gemini-3.8-flash", "gemini-3.1-pro-preview", "gemini-3.5-flash-lite"]
        },
        new()
        {
            DisplayName = "本地 AI 推理（免鉴权）",
            Kind = "openai",
            BaseUrl = "http://localhost:11434/v1",
            // 留空：首次选中档案时读取本机实际可用模型并自动填入
            DefaultModel = string.Empty,
            NoKeyRequired = true
        }
    ];
}

/// <summary>聊天消息轮次（发送给模型的历史）。</summary>
public sealed class ChatTurn
{
    /// <summary>角色："user" / "assistant"。</summary>
    public string Role { get; init; } = "user";

    /// <summary>消息内容。</summary>
    public string Content { get; init; } = string.Empty;
}

/// <summary>侧栏常用提示词：普通项插入输入框；Action 项（如 compress）触发对应动作。</summary>
public sealed class AiAssistPromptPreset
{
    /// <summary>下拉显示名称。</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>插入输入框的提示词文本（Action 项可为空）。</summary>
    public string Prompt { get; init; } = string.Empty;

    /// <summary>动作标识：空=插入文本；"compress"=压缩历史对话。</summary>
    public string Action { get; init; } = string.Empty;

    /// <summary>是否为动作项（不插入文本）。</summary>
    public bool IsAction => !string.IsNullOrEmpty(Action);

    /// <inheritdoc/>
    public override string ToString() => Name;
}

/// <summary>侧栏常用提示词预设表。</summary>
public static class AiAssistPromptPresets
{
    /// <summary>全部预设（按使用频率排序）。</summary>
    public static IReadOnlyList<AiAssistPromptPreset> Common { get; } =
    [
        new()
        {
            Name = "依据页面内容写代码",
            Prompt = "请依据本轮附带（或上文）用户选取的网页片段（结构化 HTML），用 WinUI 3（XAML + C#，MVVM）复刻该区域的界面与交互。"
                   + "要求：给出可直接编译的完整代码，说明每个文件放哪里、关键实现点是什么；不要臆造片段里不存在的功能。"
        },
        new()
        {
            Name = "总结网页要点",
            Prompt = "请把附带的网页片段整理成中文要点摘要：先用一句话概括它讲什么，再分条列出关键信息（数字、时间、结论）。"
                   + "只依据片段内容，缺失的信息标注“未提及”。"
        },
        new()
        {
            Name = "解释这段页面",
            Prompt = "请解释附带网页片段的用途与信息结构：它是页面的哪个区域、由哪些子模块组成、每个模块的作用是什么，并指出可复用的 UI 模式。"
        },
        new()
        {
            Name = "找出页面问题并修复",
            Prompt = "请检查附带网页片段是否有 HTML 结构错误、无障碍问题（ARIA/对比度/可聚焦性）和文案问题，逐条说明并提出修正后的最小改动片段。"
        },
        new()
        {
            Name = "下一步该做什么（Agent）",
            Prompt = "请作为编码 Agent：阅读上面的对话与附带片段，先总结当前进展，再给出接下来 3~5 步可执行计划（每步写明文件路径与改动点），并标注哪些已完成的工作不要重复。"
        },
        new()
        {
            Name = "生成单元测试",
            Prompt = "请针对上面的代码或片段补写单元测试（xUnit），覆盖正常路径、边界条件和失败路径；给出测试文件路径、必需的引用与可直接运行的测试代码。"
        },
        new()
        {
            Name = "压缩为简洁文案",
            Prompt = "请把附带片段中的正文改写成 3~5 句简洁文案，保留关键事实与数字，去掉营销套话；输出中文。"
        },
        new()
        {
            Name = "翻译为英文",
            Prompt = "请把附带片段中的正文翻译成地道英文，保留原有结构与专有名词；先给译文，再列出 3 个值得注意的术语对照。"
        },
        new()
        {
            Name = "压缩历史对话",
            Prompt = string.Empty,
            Action = "compress"
        }
    ];
}
