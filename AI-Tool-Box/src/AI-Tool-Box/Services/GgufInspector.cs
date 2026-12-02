using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace AI_Tool_Box.Services;

/// <summary>GGUF 文件头解析结果（只读文件头，不加载权重）。</summary>
public sealed class GgufInfo
{
    /// <summary>GGUF 文件路径。</summary>
    public string Path { get; init; } = string.Empty;

    /// <summary>文件头是否可解析。</summary>
    public bool Valid { get; init; }

    /// <summary>GGUF 版本（2 / 3）。</summary>
    public uint Version { get; init; }

    /// <summary>张量数量。</summary>
    public ulong TensorCount { get; init; }

    /// <summary>元数据项数量。</summary>
    public ulong KvCount { get; init; }

    /// <summary>general.architecture。</summary>
    public string? Architecture { get; init; }

    /// <summary>general.name。</summary>
    public string? Name { get; init; }

    /// <summary>general.file_type。</summary>
    public uint? FileType { get; init; }

    /// <summary>是否视觉/多模态模型（架构为 VL/OCR 系列，或含 clip / vision / mmproj 等键）。</summary>
    public bool IsVisionModel { get; init; }

    /// <summary>命中的视觉相关元数据键（最多记录若干条）。</summary>
    public IReadOnlyList<string> VisionKeys { get; init; } = Array.Empty<string>();

    /// <summary>文件头解析失败原因（Valid=false 时有值）。</summary>
    public string? Error { get; init; }

    /// <summary>显示名（优先 general.name，其次文件名）。</summary>
    public string DisplayName =>
        string.IsNullOrWhiteSpace(Name) ? System.IO.Path.GetFileNameWithoutExtension(Path) : Name!;

    /// <summary>视觉投影文件不是独立的生成模型。</summary>
    public bool IsProjector => string.Equals(Architecture, "clip", StringComparison.OrdinalIgnoreCase)
        || System.IO.Path.GetFileName(Path).Contains("mmproj", StringComparison.OrdinalIgnoreCase);

    /// <summary>静态可确定的错误；为空仅表示允许交给运行时实测。</summary>
    public string? IncompatibilityReason
    {
        get
        {
            if (!Valid) return $"无法解析 GGUF 文件头：{Error}";
            if (IsProjector) return "视觉投影文件（mmproj），需要与对应主模型配对，不能独立对话";
            // 架构支持取决于用户安装的 llama.cpp，不能用应用编译时的名单提前拒绝新架构。
            if (string.IsNullOrWhiteSpace(Architecture)) return "GGUF 缺少 general.architecture";
            return null;
        }
    }

    /// <summary>是否可被当前纯文本推理后端加载。</summary>
    public bool IsCompatible => IncompatibilityReason is null;
}

/// <summary>模型不被当前推理后端支持（视觉模型 / 未知架构 / 文件头无效）。</summary>
public sealed class ModelUnsupportedException : InvalidOperationException
{
    /// <summary>初始化异常。</summary>
    /// <param name="message">可读的失败原因。</param>
    public ModelUnsupportedException(string message) : base(message)
    {
    }
}

/// <summary>
/// GGUF 文件头只读解析器：读取 magic / version / KV 数量，挑出 general.architecture、general.name、
/// general.file_type，并识别视觉相关键，用于在加载权重前拦截不兼容模型（视觉模型 / 未知架构）。
/// </summary>
public static class GgufInspector
{
    private const uint GgufMagic = 0x46554747; // "GGUF"

    private const uint UInt8Type = 0;
    private const uint Int8Type = 1;
    private const uint UInt16Type = 2;
    private const uint Int16Type = 3;
    private const uint UInt32Type = 4;
    private const uint Int32Type = 5;
    private const uint Float32Type = 6;
    private const uint BoolType = 7;
    private const uint StringType = 8;
    private const uint ArrayType = 9;
    private const uint UInt64Type = 10;
    private const uint Int64Type = 11;
    private const uint Float64Type = 12;

    private const string ArchitectureKey = "general.architecture";
    private const string NameKey = "general.name";
    private const string FileTypeKey = "general.file_type";

    private const int MaxKeyBytes = 1024;
    private const int MaxStringValueBytes = 4096;
    private const ulong MaxKvCount = 200_000;
    private const ulong MaxArrayElements = 50_000_000;
    private const int TimeLimitMs = 2000;

    /// <summary>当前后端可加载的纯文本架构（已归一化为小写、连字符转下划线）。</summary>
    private static readonly HashSet<string> TextArchitectures = new(StringComparer.OrdinalIgnoreCase)
    {
        "llama", "llama4", "baichuan", "falcon", "starcoder", "starcoder2", "gpt2", "gptj", "gptneox",
        "mpt", "refact", "bert", "nomic_bert", "jina_bert_v2", "bloom", "stablelm", "qwen", "qwen2",
        "qwen2moe", "qwen3", "qwen3moe", "qwen3next", "phi2", "phi3", "phimoe", "plamo", "plamo2",
        "codeshell", "orion", "internlm2", "minicpm", "minicpm3", "gemma", "gemma2", "gemma3",
        "starling", "dbrx", "mamba", "mamba2", "xverse", "command_r", "cohere2", "olmo", "olmo2",
        "olmoe", "openelm", "arctic", "deepseek", "deepseek2", "deepseek3", "chatglm", "glm4",
        "glm4moe", "granite", "granite_moe", "grok", "rwkv6", "rwkv7", "nemotron", "bailingmoe",
        "dots1", "seed_oss", "smollm3", "ternary", "hunyuan_dense", "hunyuan_moe", "jamba", "gpt_oss",
    };

    /// <summary>视觉/多模态架构（需要 mmproj 与图像输入，纯文本后端无法对话）。</summary>
    private static readonly HashSet<string> VisionArchitectures = new(StringComparer.OrdinalIgnoreCase)
    {
        "hunyuan_vl", "hunyuan_ocr", "qwen2_vl", "qwen2vl", "qwen2_5_vl", "qwen25vl", "qwen3_vl",
        "qwen3vl", "llava", "llava16", "llava_1_5", "bakllava", "minicpmv", "minicpm_v",
        "minicpm_v_2_6", "mllama", "pixtral", "moondream", "moondream2", "internvl", "internvl2",
        "glm4v", "idefics", "idefics2", "idefics3", "smolvlm", "smolvlm2", "janus", "janus_pro",
        "mtmd", "clip", "siglip", "aya_vision", "granite_vision", "ovis", "ernie4_5_vl", "kimi_vl",
        "step3", "phi4_multimodal", "phi3v",
    };

    /// <summary>异常/界面提示中展示的后端支持架构摘要。</summary>
    public static string SupportedArchitecturesHint { get; } =
        "llama / qwen2 / qwen2moe / qwen3 / gemma / gemma2 / gemma3 / phi2 / phi3 / deepseek2 / " +
        "deepseek3 / command-r / minicpm / glm4 / granite / starcoder2 / dbrx / falcon / gpt2 / gptneox 等";

    private static readonly ConcurrentDictionary<string, CacheEntry> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    private sealed record CacheEntry(DateTime LastWriteUtc, long Length, GgufInfo Info);

    /// <summary>只读文件头并返回元数据（解析失败时返回 Valid=false 的结果，不抛异常）。</summary>
    /// <param name="path">GGUF 文件路径。</param>
    public static GgufInfo Inspect(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return Invalid(path ?? string.Empty, "路径为空");
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists) return Invalid(path, "文件不存在");

            if (Cache.TryGetValue(path, out var hit)
                && hit.Length == file.Length
                && hit.LastWriteUtc == file.LastWriteTimeUtc)
            {
                return hit.Info;
            }

            var info = Parse(path);
            Cache[path] = new CacheEntry(file.LastWriteTimeUtc, file.Length, info);
            return info;
        }
        catch (Exception ex)
        {
            return Invalid(path, ex.Message);
        }
    }

    /// <summary>架构是否为当前后端支持的纯文本架构。</summary>
    /// <param name="arch">GGUF 的 general.architecture。</param>
    public static bool IsTextOnlyArchitecture(string arch)
    {
        if (string.IsNullOrWhiteSpace(arch)) return false;
        var key = Normalize(arch);
        return TextArchitectures.Contains(key) && !VisionArchitectures.Contains(key);
    }

    /// <summary>架构是否属于视觉/多模态模型。</summary>
    /// <param name="arch">GGUF 的 general.architecture。</param>
    public static bool IsVisionArchitecture(string arch)
    {
        if (string.IsNullOrWhiteSpace(arch)) return false;
        return VisionArchitectures.Contains(Normalize(arch));
    }

    private static GgufInfo Parse(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            64 * 1024, FileOptions.SequentialScan);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

        if (stream.Length < 24) return Invalid(path, "文件过小，不是有效的 GGUF");

        var magic = reader.ReadUInt32();
        if (magic != GgufMagic) return Invalid(path, "魔数不匹配（不是 GGUF 文件）");

        var version = reader.ReadUInt32();
        if (version is not (2u or 3u))
        {
            return Invalid(path, $"GGUF 版本 {version} 不受支持（仅支持 v2/v3）");
        }

        var tensorCount = reader.ReadUInt64();
        var kvCount = reader.ReadUInt64();
        if (kvCount > MaxKvCount) return Invalid(path, $"元数据项数量异常（{kvCount}）");

        string? arch = null;
        string? name = null;
        uint? fileType = null;
        var visionKeys = new List<string>();
        var stopwatch = Stopwatch.StartNew();

        for (ulong i = 0; i < kvCount; i++)
        {
            var key = ReadString(reader, stream, MaxKeyBytes);
            if (key is null) break;

            var type = reader.ReadUInt32();

            if (key == ArchitectureKey)
            {
                arch = ReadStringValue(reader, stream, type, MaxStringValueBytes);
            }
            else if (key == NameKey)
            {
                name = ReadStringValue(reader, stream, type, MaxStringValueBytes);
            }
            else if (key == FileTypeKey)
            {
                fileType = ReadUInt32Value(reader, stream, type);
            }
            else
            {
                SkipValue(reader, stream, type);
            }

            if (IsVisionKey(key)) visionKeys.Add(key);

            // tokenizer.* 之后是可能多达十几万条的词表数组，与兼容性判断无关，提前结束；
            // 但只有在已读到 architecture 时才提前退出，防止个别转换器把 tokenizer 键写在前面。
            if (arch is not null && key.StartsWith("tokenizer.", StringComparison.Ordinal)) break;
            if (stopwatch.ElapsedMilliseconds > TimeLimitMs) break;
        }

        var isVision = (arch is not null && IsVisionArchitecture(arch)) || visionKeys.Count > 0;
        if (!isVision
            && System.IO.Path.GetFileName(path).Contains("mmproj", StringComparison.OrdinalIgnoreCase))
        {
            isVision = true;
        }

        return new GgufInfo
        {
            Path = path,
            Valid = true,
            Version = version,
            TensorCount = tensorCount,
            KvCount = kvCount,
            Architecture = arch,
            Name = name,
            FileType = fileType,
            IsVisionModel = isVision,
            VisionKeys = visionKeys,
        };
    }

    private static bool IsVisionKey(string key)
    {
        if (string.IsNullOrEmpty(key)) return false;
        if (key.StartsWith("clip.", StringComparison.OrdinalIgnoreCase)) return true;
        return key.Contains("vision", StringComparison.OrdinalIgnoreCase)
               || key.Contains("mmproj", StringComparison.OrdinalIgnoreCase)
               || key.Contains("projector", StringComparison.OrdinalIgnoreCase)
               || key.Contains("multimodal", StringComparison.OrdinalIgnoreCase);
    }

    private static string Normalize(string arch)
    {
        var trimmed = arch.Trim();
        return trimmed.Replace('-', '_').ToLowerInvariant();
    }

    private static GgufInfo Invalid(string path, string error) =>
        new() { Path = path, Valid = false, Error = error };

    private static string? ReadStringValue(BinaryReader reader, Stream stream, uint type, int maxBytes)
    {
        if (type != StringType)
        {
            SkipValue(reader, stream, type);
            return null;
        }
        return ReadString(reader, stream, maxBytes);
    }

    private static uint? ReadUInt32Value(BinaryReader reader, Stream stream, uint type)
    {
        switch (type)
        {
            case UInt32Type:
                return reader.ReadUInt32();
            case Int32Type:
                return unchecked((uint)reader.ReadInt32());
            case UInt64Type:
            {
                var v = reader.ReadUInt64();
                return v <= uint.MaxValue ? (uint)v : null;
            }
            case Int64Type:
            {
                var v = reader.ReadInt64();
                return v is >= 0 and <= uint.MaxValue ? (uint)v : null;
            }
            default:
                SkipValue(reader, stream, type);
                return null;
        }
    }

    private static string? ReadString(BinaryReader reader, Stream stream, int maxBytes)
    {
        var length = reader.ReadUInt64();
        if (length == 0) return string.Empty;
        if (length > (ulong)maxBytes)
        {
            if (length > long.MaxValue) return null;
            SkipBytes(stream, (long)length);
            return null;
        }

        var bytes = reader.ReadBytes((int)length);
        return bytes.Length == (int)length ? Encoding.UTF8.GetString(bytes) : null;
    }

    private static void SkipValue(BinaryReader reader, Stream stream, uint type)
    {
        switch (type)
        {
            case BoolType:
            case UInt8Type:
            case Int8Type:
                SkipBytes(stream, 1);
                break;
            case UInt16Type:
            case Int16Type:
                SkipBytes(stream, 2);
                break;
            case UInt32Type:
            case Int32Type:
            case Float32Type:
                SkipBytes(stream, 4);
                break;
            case UInt64Type:
            case Int64Type:
            case Float64Type:
                SkipBytes(stream, 8);
                break;
            case StringType:
                SkipString(reader, stream);
                break;
            case ArrayType:
            {
                var elementType = reader.ReadUInt32();
                var count = reader.ReadUInt64();
                if (count > MaxArrayElements) throw new InvalidDataException($"数组元素过多（{count}）");

                if (elementType == StringType)
                {
                    for (ulong i = 0; i < count; i++) SkipString(reader, stream);
                }
                else
                {
                    var size = FixedSize(elementType);
                    if (size <= 0) throw new InvalidDataException($"未知的 GGUF 元素类型 {elementType}");
                    var total = count * (ulong)size;
                    if (total > long.MaxValue) throw new InvalidDataException("数组过大");
                    SkipBytes(stream, (long)total);
                }
                break;
            }
            default:
                throw new InvalidDataException($"未知的 GGUF 值类型 {type}");
        }
    }

    private static int FixedSize(uint type) => type switch
    {
        BoolType or UInt8Type or Int8Type => 1,
        UInt16Type or Int16Type => 2,
        UInt32Type or Int32Type or Float32Type => 4,
        UInt64Type or Int64Type or Float64Type => 8,
        _ => 0,
    };

    private static void SkipString(BinaryReader reader, Stream stream)
    {
        var length = reader.ReadUInt64();
        if (length > long.MaxValue) throw new InvalidDataException("字符串长度异常");
        SkipBytes(stream, (long)length);
    }

    private static void SkipBytes(Stream stream, long count)
    {
        if (count > 0) stream.Seek(count, SeekOrigin.Current);
    }
}
