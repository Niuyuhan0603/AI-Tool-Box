using System.Text.Json;
using Serilog;

namespace AI_Tool_Box.Services;

/// <summary>应用集中配置契约：各功能线程数 + 通用参数，持久化到 app_settings.json（与 FfmpegLocator 共享同一文件）。</summary>
public interface IAppSettingsService
{
    /// <summary>嗅探器并发过滤线程数（1~处理器数）。</summary>
    int SnifferThreadCount { get; set; }
    /// <summary>文件转换并发任务数（1~处理器数*2）。</summary>
    int TransformThreadCount { get; set; }
    /// <summary>OCR 并发线程数（1~处理器数；LiteParse2.0 的 --num-workers）。</summary>
    int OcrThreadCount { get; set; }
    /// <summary>局域网传输并发上传流数（1~16）。</summary>
    int LanTransferThreadCount { get; set; }
    /// <summary>下载分片并发数（1~32）。</summary>
    int DownloadThreadCount { get; set; }
    /// <summary>VPN 默认服务端节点标识（VPN 模块就绪后生效）。</summary>
    string? VpnDefaultNode { get; set; }
    /// <summary>本地 AI 推理上下文长度（token）；运行时读取，修改后下一次推理生效。</summary>
    int LocalContextSize { get; set; }
    /// <summary>本地模型目录（*.gguf 所在，可位于任意磁盘）；空时按默认规则解析。</summary>
    string ModelDirectory { get; set; }
    /// <summary>本地推理设备：auto / CUDA0 / CUDA1 … / CPU；须在后端初始化前生效。</summary>
    string InferenceDevice { get; set; }
    /// <summary>llama-server.exe 路径；空时从多模态运行时目录与 PATH 定位。</summary>
    string LlamaServerPath { get; set; }
    /// <summary>关闭窗口行为：tray=缩小至托盘（默认，后台进程不停止），exit=直接退出程序，pet=显示桌面悬浮球。</summary>
    string CloseBehavior { get; set; }
    /// <summary>点击桌面悬浮球后直接打开的功能侧栏 Tag；空字符串表示仅打开主界面。</summary>
    string PetTargetTag { get; set; }
    /// <summary>llama-mtmd-cli.exe 路径；空时按「模型目录 → 模型目录\llama-mtmd → 应用目录 Assets\mtmd」自动解析。</summary>
    string MtmdCliPath { get; set; }
    /// <summary>多模态 OCR 视觉模型（*.gguf）路径；空时使用模型目录中扫描到的第一个可用项（按体积降序）。</summary>
    string MtmdModelPath { get; set; }
    /// <summary>mmproj 视觉投影文件路径；空时使用所选模型同目录的 mmproj*.gguf。</summary>
    string MtmdMmprojPath { get; set; }
    /// <summary>多模态 CLI 的 GPU 层数（-ngl，默认 99）；显存不足时运行期自动改用 0 重试。</summary>
    int MtmdGpuLayers { get; set; }
    /// <summary>BetterOffice 资源目录；空时使用 Assets\betteroffice（含 index.html 与 betteroffice.js 才可用）。</summary>
    string OfficeBundlePath { get; set; }
    /// <summary>设置变更时触发（UI 订阅以刷新）。</summary>
    event EventHandler? Changed;
}

/// <summary>应用集中配置实现：线程安全读写，落盘 app_settings.json（合并保留其它键如 ffmpegPath）。</summary>
public sealed class AppSettingsService : IAppSettingsService
{
    private static readonly string StoreDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AI-Tool-Box");
    private static readonly string StorePath = Path.Combine(StoreDir, "app_settings.json");

    private readonly ILogger _logger;
    private readonly object _gate = new();
    private readonly Dictionary<string, JsonElement> _store = new(StringComparer.Ordinal);
    private bool _loaded;

    // 合理默认值：嗅探4 / 转换2 / OCR2 / 传输4 / 下载8
    public AppSettingsService(ILogger logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        EnsureLoaded();
        // 尽早把模型目录/设备偏好同步给进程内推理层，保证任何消费者（模型自愈、列表、侧栏 AI）都读到同一配置
        LocalModelCatalog.SetModelRoot(ModelDirectory);
    }

    public event EventHandler? Changed;

    private static int Clamp(int v, int min, int max) => Math.Clamp(v, min, max);
    private static int ProcessorCap => Math.Max(1, Environment.ProcessorCount);

    public int SnifferThreadCount
    {
        get => ReadInt("snifferThreads", 4, 1, ProcessorCap);
        set { WriteInt("snifferThreads", Clamp(value, 1, ProcessorCap)); Raise(); }
    }
    public int TransformThreadCount
    {
        get => ReadInt("transformThreads", 2, 1, ProcessorCap * 2);
        set { WriteInt("transformThreads", Clamp(value, 1, ProcessorCap * 2)); Raise(); }
    }
    public int OcrThreadCount
    {
        get => ReadInt("ocrThreads", 2, 1, ProcessorCap);
        set { WriteInt("ocrThreads", Clamp(value, 1, ProcessorCap)); Raise(); }
    }
    public int LanTransferThreadCount
    {
        get => ReadInt("lanTransferThreads", 4, 1, 16);
        set { WriteInt("lanTransferThreads", Clamp(value, 1, 16)); Raise(); }
    }
    public int DownloadThreadCount
    {
        get => ReadInt("downloadThreads", 8, 1, 32);
        set { WriteInt("downloadThreads", Clamp(value, 1, 32)); Raise(); }
    }
    public string? VpnDefaultNode
    {
        get => ReadString("vpnDefaultNode");
        set { WriteString("vpnDefaultNode", value); Raise(); }
    }

    /// <summary>本地 AI 推理上下文长度（token），默认 8192；clamp 后写入 app_settings.json。</summary>
    public int LocalContextSize
    {
        get => ReadInt("localContextSize", 8192, 512, 32768);
        set { WriteInt("localContextSize", Clamp(value, 512, 32768)); Raise(); }
    }

    /// <summary>本地模型目录：默认优先 %USERPROFILE%\.ollama\models，否则 %LOCALAPPDATA%\AI-Tool-Box\models。</summary>
    public string ModelDirectory
    {
        get => ReadString("modelDirectory") ?? DefaultModelDirectory;
        set
        {
            var dir = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            WriteString("modelDirectory", dir);
            LocalModelCatalog.SetModelRoot(dir);
            Raise();
        }
    }

    /// <summary>推理设备偏好：auto（默认）/ CUDA0… / CPU。</summary>
    public string InferenceDevice
    {
        get => ReadString("inferenceDevice") ?? "auto";
        set => WriteString("inferenceDevice", string.IsNullOrWhiteSpace(value) ? "auto" : value.Trim());
    }

    private static string DefaultModelDirectory
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("OLLAMA_MODELS");
            if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(env)) return env;

            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var ollama = Path.Combine(home, ".ollama", "models");
            if (Directory.Exists(ollama)) return ollama;

            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(local, "AI-Tool-Box", "models");
        }
    }

    /// <summary>手动指定完整 llama.cpp 运行时中的 server。</summary>
    public string LlamaServerPath
    {
        get => ReadString("llamaServerPath") ?? string.Empty;
        set => WriteString("llamaServerPath", value?.Trim());
    }

    /// <summary>关闭窗口行为：默认缩小至托盘（tray）；exit 为直接退出；pet 为显示桌面悬浮球。</summary>
    public string CloseBehavior
    {
        get => ReadString("closeBehavior") ?? "tray";
        set
        {
            var normalized = value is "exit" or "pet" ? value : "tray";
            WriteString("closeBehavior", normalized);
            Raise();
        }
    }

    /// <summary>点击桌面悬浮球后直接打开的功能 Tag；空字符串表示仅打开主界面。</summary>
    public string PetTargetTag
    {
        get => ReadString("petTargetTag") ?? string.Empty;
        set => WriteString("petTargetTag", value?.Trim());
    }

    /// <summary>llama-mtmd-cli.exe 路径；空字符串表示自动解析。</summary>
    public string MtmdCliPath
    {
        get => ReadString("mtmdCliPath") ?? string.Empty;
        set => WriteString("mtmdCliPath", value?.Trim());
    }

    /// <summary>多模态 OCR 视觉模型路径；空字符串表示使用扫描到的第一个可用项。</summary>
    public string MtmdModelPath
    {
        get => ReadString("mtmdModelPath") ?? string.Empty;
        set => WriteString("mtmdModelPath", value?.Trim());
    }

    /// <summary>mmproj 视觉投影文件路径；空字符串表示使用所选模型同目录的 mmproj*.gguf。</summary>
    public string MtmdMmprojPath
    {
        get => ReadString("mtmdMmprojPath") ?? string.Empty;
        set => WriteString("mtmdMmprojPath", value?.Trim());
    }

    /// <summary>多模态 CLI 的 GPU 层数（-ngl），默认 99；运行时读取，修改后下一次识别生效。</summary>
    public int MtmdGpuLayers
    {
        get => ReadInt("mtmdGpuLayers", 99, 0, 1024);
        set => WriteInt("mtmdGpuLayers", Clamp(value, 0, 1024));
    }

    /// <summary>BetterOffice 资源目录；空字符串表示使用 Assets\betteroffice。</summary>
    public string OfficeBundlePath
    {
        get => ReadString("officeBundlePath") ?? string.Empty;
        set => WriteString("officeBundlePath", value?.Trim());
    }

    private int ReadInt(string key, int def, int min, int max)
    {
        lock (_gate)
        {
            EnsureLoaded();
            if (_store.TryGetValue(key, out var el) && el.ValueKind == JsonValueKind.Number
                && el.TryGetInt32(out var v))
                return Clamp(v, min, max);
            return def;
        }
    }
    private void WriteInt(string key, int value)
    {
        lock (_gate)
        {
            EnsureLoaded();
            _store[key] = JsonSerializer.SerializeToElement(value);
            Save();
        }
    }
    private string? ReadString(string key)
    {
        lock (_gate)
        {
            EnsureLoaded();
            if (_store.TryGetValue(key, out var el) && el.ValueKind == JsonValueKind.String)
                return el.GetString();
            return null;
        }
    }
    private void WriteString(string key, string? value)
    {
        lock (_gate)
        {
            EnsureLoaded();
            if (string.IsNullOrWhiteSpace(value)) _store.Remove(key);
            else _store[key] = JsonSerializer.SerializeToElement(value);
            Save();
        }
    }

    private void Raise() => Changed?.Invoke(this, EventArgs.Empty);

    private void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            if (!File.Exists(StorePath)) return;
            var existing = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(StorePath));
            if (existing is not null) _store.EnsureCapacity(existing.Count);
            foreach (var p in existing ?? Enumerable.Empty<KeyValuePair<string, JsonElement>>())
                _store[p.Key] = p.Value;
            _logger.Information("应用配置已从 app_settings.json 加载：{Count} 项", _store.Count);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "app_settings.json 读取失败，按默认配置处理");
        }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(StoreDir);
            File.WriteAllText(StorePath, JsonSerializer.Serialize(_store, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "app_settings.json 写入失败");
        }
    }
}
