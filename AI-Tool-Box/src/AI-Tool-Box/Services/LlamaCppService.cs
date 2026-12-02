using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Serilog;

namespace AI_Tool_Box.Services;

/// <summary>用户已有 llama.cpp 运行时的路径和参数能力探测。</summary>
internal static class LlamaCppLocator
{
    internal static string? Resolve(IAppSettingsService settings, string executable = "llama-server.exe")
    {
        var candidates = new List<string>();
        void DirectoryCandidate(string? directory)
        {
            if (!string.IsNullOrWhiteSpace(directory)) candidates.Add(Path.Combine(directory, executable));
        }
        DirectoryCandidate(Path.GetDirectoryName(settings.LlamaServerPath));
        if (executable == "llama-server.exe" && File.Exists(settings.LlamaServerPath)) return settings.LlamaServerPath;
        DirectoryCandidate(Path.GetDirectoryName(settings.MtmdCliPath));
        DirectoryCandidate(settings.ModelDirectory);
        DirectoryCandidate(Path.Combine(settings.ModelDirectory, "llama-mtmd"));
        DirectoryCandidate(Path.Combine(settings.ModelDirectory, "llama.cpp"));
        DirectoryCandidate(Path.Combine(AppContext.BaseDirectory, "Assets", "mtmd"));
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            DirectoryCandidate(directory.Trim('"'));
        return candidates.FirstOrDefault(File.Exists);
    }

    internal static async Task<string> HelpAsync(string executable, CancellationToken ct)
    {
        using var process = new Process { StartInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = AppContext.BaseDirectory
        }};
        process.StartInfo.ArgumentList.Add("--help");
        process.Start();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var registration = timeout.Token.Register(() => Kill(process));
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        return await stdout.ConfigureAwait(false) + "\n" + await stderr.ConfigureAwait(false);
    }

    internal static void Kill(Process? process)
    {
        try { if (process is { HasExited: false }) process.Kill(entireProcessTree: true); }
        catch (Exception ex) { Log.Debug(ex, "llama.cpp 进程已退出或无法结束"); }
    }
}

/// <summary>本机常驻 llama.cpp：模型按需加载，所有推理共享一个串行租约，避免小显存并发加载。</summary>
public sealed class LlamaCppService : IOllamaService, IOllamaRuntimeService, IDisposable
{
    private readonly IAppSettingsService _settings;
    private readonly ILogger _logger;
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _processLock = new();
    private readonly Queue<string> _tail = new();
    private readonly Queue<string> _deviceLines = new();
    private readonly List<LocalInferenceMetric> _metrics = new();
    private Process? _process;
    private Task? _stderrPump;
    private Task? _stdoutPump;
    private CancellationTokenSource _lifetime = new();
    private string? _loadedKey;
    private string? _endpoint;
    private string? _apiKey;
    private string? _helpPath;
    private string _help = "";
    private bool _disposed;

    /// <summary>初始化运行时，不启动模型或网络监听。</summary>
    public LlamaCppService(ILogger logger, IAppSettingsService settings)
    {
        _logger = logger;
        _settings = settings;
        LocalModelCatalog.SetModelRoot(settings.ModelDirectory);
    }

    /// <inheritdoc/>
    public string BaseUrl { get => "inproc://llama.cpp"; set { /* 兼容已有本地档案，不转发任意地址。 */ } }
    /// <inheritdoc/>
    public uint ContextSize => (uint)Math.Clamp(_settings.LocalContextSize, 512, 32768);
    /// <inheritdoc/>
    public string? ExecutablePath => Detect();
    /// <inheritdoc/>
    public bool IsServeProcessRunning { get { lock (_processLock) return _process is { HasExited: false } && _loadedKey is not null; } }
    /// <inheritdoc/>
    public string? LastStartFailure { get; private set; }
    /// <summary>实际运行时日志报告的设备状态，而非仅显示用户偏好。</summary>
    public string DeviceSummary { get; private set; } = "模型尚未加载，CUDA 使用情况待运行时确认";
    /// <inheritdoc/>
    public string? Detect() => LlamaCppLocator.Resolve(_settings);
    /// <inheritdoc/>
    public void SetExecutablePath(string path) => _settings.LlamaServerPath = path;
    /// <inheritdoc/>
    public Task<bool> IsServerRunningAsync(CancellationToken ct = default) => Task.FromResult(IsServeProcessRunning);
    /// <inheritdoc/>
    public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<string>>(() => LocalModelCatalog.EnumerateModelNames(), cancellationToken);
    /// <inheritdoc/>
    public Task<IReadOnlyList<LocalModelInfo>> ListModelInfosAsync(CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<LocalModelInfo>>(() => LocalModelCatalog.EnumerateModelFiles()
            .Select(m => LocalModelInfo.From(m.Name, m.Path, GgufInspector.Inspect(m.Path))).ToArray(), cancellationToken);
    /// <inheritdoc/>
    public Task<bool> StartServeAsync(CancellationToken ct = default) => WarmupAsync(null, ct);

    /// <summary>预热选中模型；未选择时使用第一个有效主模型（不把投影作为模型）。</summary>
    public async Task<bool> WarmupAsync(string? model, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            LastStartFailure = null;
            model ??= (await ListModelInfosAsync(ct).ConfigureAwait(false)).FirstOrDefault(m => m.Compatible)?.Name;
            if (model is null) throw new InvalidOperationException($"模型目录内没有可读取的主模型：{LocalModelCatalog.ModelsRoot}");
            await EnsureLoadedAsync(model, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) { StopServe(); throw; }
        catch (Exception ex) { LastStartFailure = ex.Message; _logger.Error(ex, "llama.cpp 预热失败"); return false; }
        finally { _gate.Release(); }
    }

    private async Task EnsureLoadedAsync(string model, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var path = LocalModelCatalog.ResolveModelPath(model);
        var info = GgufInspector.Inspect(path);
        if (!info.IsCompatible) throw new InvalidOperationException(info.IncompatibilityReason);
        var exe = Detect() ?? throw new FileNotFoundException("未找到 llama-server.exe，请在设置填写 llama.cpp 运行时路径，或放在已配置多模态 CLI 的同目录。");
        var key = $"{path}|{File.GetLastWriteTimeUtc(path).Ticks}|{exe}|{ContextSize}|{_settings.InferenceDevice}";
        if (IsServeProcessRunning && _loadedKey == key) return;
        StopServe();
        if (_helpPath != exe)
        {
            _help = await LlamaCppLocator.HelpAsync(exe, ct).ConfigureAwait(false);
            _helpPath = exe;
        }
        // auto/fit 保留运行时的显存适配能力；不再固定要求 99 层。
        var cpu = _settings.InferenceDevice.Equals("CPU", StringComparison.OrdinalIgnoreCase);
        var modes = cpu ? new[] { "0" } : _help.Contains("--fit-target", StringComparison.Ordinal)
            ? new[] { "auto", "8", "0" } : new[] { "8", "0" };
        foreach (var layers in modes)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await StartProcessAsync(exe, path, layers, ct).ConfigureAwait(false);
                _loadedKey = key;
                string deviceLog;
                lock (_processLock) deviceLog = string.Join("；", _deviceLines.TakeLast(6));
                DeviceSummary = layers == "0" ? "CPU（GPU 卸载关闭）" :
                    "GPU 请求 " + layers + " 层；" + (deviceLog.Length > 0 ? deviceLog : "运行时未报告卸载层数，不能确认 GPU 加速");
                _logger.Information("llama.cpp 就绪：{Model}；{Device}", Path.GetFileName(path), DeviceSummary);
                return;
            }
            catch (OperationCanceledException) { StopServe(); throw; }
            catch (Exception ex)
            {
                var diagnostic = TailText();
                StopServe();
                var resourceError = diagnostic.Contains("out of memory", StringComparison.OrdinalIgnoreCase)
                    || diagnostic.Contains("failed to allocate", StringComparison.OrdinalIgnoreCase)
                    || diagnostic.Contains("CUDA error", StringComparison.OrdinalIgnoreCase)
                    || diagnostic.Contains("no kernel image", StringComparison.OrdinalIgnoreCase);
                if (layers == "0" || !resourceError) throw new InvalidOperationException($"llama.cpp 加载失败：{ex.Message}\n{diagnostic}", ex);
                _logger.Warning("llama.cpp GPU 加载失败（层数 {Layers}），尝试减少卸载/CPU：{Diagnostic}", layers, diagnostic);
            }
        }
    }

    private async Task StartProcessAsync(string executable, string modelPath, string layers, CancellationToken ct)
    {
        int port;
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try { port = ((IPEndPoint)listener.LocalEndpoint).Port; }
        finally { listener.Stop(); }
        _apiKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = AppContext.BaseDirectory
        };
        void Add(params string[] args) { foreach (var arg in args) psi.ArgumentList.Add(arg); }
        Add("-m", modelPath, "--host", "127.0.0.1", "--port", port.ToString(CultureInfo.InvariantCulture),
            "-c", ContextSize.ToString(CultureInfo.InvariantCulture), "-np", "1", "-ngl", layers);
        if (_help.Contains("--no-webui", StringComparison.Ordinal)) Add("--no-webui");
        if (_help.Contains("--no-agent", StringComparison.Ordinal)) Add("--no-agent");
        if (_help.Contains("--jinja", StringComparison.Ordinal)) Add("--jinja");
        if (layers == "auto" && _help.Contains("--fit-target", StringComparison.Ordinal)) Add("--fit", "on", "--fit-target", "384");
        if (layers == "0" && _help.Contains("--no-op-offload", StringComparison.Ordinal)) Add("--no-op-offload");
        // 环境变量避免凭据暴露在进程命令行或日志中。server 的 --help 声明 LLAMA_API_KEY。
        if (!_help.Contains("LLAMA_API_KEY", StringComparison.Ordinal)) throw new NotSupportedException("此 llama-server 缺少 LLAMA_API_KEY 支持，请更新完整运行时。");
        psi.Environment["LLAMA_API_KEY"] = _apiKey;
        if (_settings.InferenceDevice.StartsWith("CUDA", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(_settings.InferenceDevice.AsSpan(4), out var index) && index >= 0)
            psi.Environment["CUDA_VISIBLE_DEVICES"] = index.ToString(CultureInfo.InvariantCulture);
        lock (_processLock)
        {
            _tail.Clear();
            _deviceLines.Clear();
            _process = new Process { StartInfo = psi };
            _process.Start();
            _stderrPump = PumpAsync(_process.StandardError);
            _stdoutPump = PumpAsync(_process.StandardOutput);
            _endpoint = $"http://127.0.0.1:{port}";
        }
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        startup.CancelAfter(TimeSpan.FromMinutes(5));
        while (true)
        {
            startup.Token.ThrowIfCancellationRequested();
            lock (_processLock)
            {
                if (_process is null || _process.HasExited) throw new InvalidOperationException("推理子进程已退出。");
            }
            try
            {
                using var request = Request(HttpMethod.Get, "/health");
                using var response = await _http.SendAsync(request, startup.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode) return;
                if (response.StatusCode == HttpStatusCode.Unauthorized) throw new InvalidOperationException("llama-server 会话鉴权失败。");
            }
            catch (HttpRequestException) { /* 模型加载期间端口尚未接受请求。 */ }
            await Task.Delay(250, startup.Token).ConfigureAwait(false);
        }
    }

    private async Task PumpAsync(StreamReader reader)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                lock (_processLock)
                {
                    _tail.Enqueue(line); while (_tail.Count > 80) _tail.Dequeue();
                    if (line.Contains("offload", StringComparison.OrdinalIgnoreCase)
                        || line.Contains("CUDA0", StringComparison.OrdinalIgnoreCase))
                    {
                        _deviceLines.Enqueue(line);
                        while (_deviceLines.Count > 16) _deviceLines.Dequeue();
                    }
                }
            }
        }
        catch (Exception ex) { _logger.Debug(ex, "llama.cpp 日志管道关闭"); }
    }
    private string TailText() { lock (_processLock) return string.Join('\n', _tail.TakeLast(20)); }
    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, _endpoint + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        return request;
    }

    /// <inheritdoc/>
    public void StopServe()
    {
        lock (_processLock)
        {
            _lifetime.Cancel();
            _lifetime.Dispose();
            _lifetime = new CancellationTokenSource();
            LlamaCppLocator.Kill(_process);
            _process?.Dispose();
            _process = null;
            _loadedKey = null;
        }
    }

    /// <summary>执行多模态 CLI 前释放常驻文本模型，避免两套权重挤占显存；完成后按需恢复。</summary>
    internal async Task<IDisposable> AcquireVisionLeaseAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        StopServe();
        return new GateLease(_gate);
    }
    private sealed class GateLease(SemaphoreSlim gate) : IDisposable { public void Dispose() => gate.Release(); }

    /// <inheritdoc/>
    public Task GenerateStreamAsync(string model, string prompt, Action<string> onChunk, CancellationToken cancellationToken = default)
        => GenerateChatStreamAsync(model, new[] { new Models.ChatTurn { Role = "user", Content = prompt } }, onChunk, cancellationToken);

    /// <inheritdoc/>
    public async Task GenerateChatStreamAsync(string model, IReadOnlyList<Models.ChatTurn> turns,
        Action<string> onChunk, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onChunk);
        if (turns.Count == 0) throw new ArgumentException("对话历史为空。", nameof(turns));
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureLoadedAsync(model, cancellationToken).ConfigureAwait(false);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            using var request = Request(HttpMethod.Post, "/v1/chat/completions");
            request.Content = JsonContent.Create(new { model = "local", messages = turns.Select(t => new { role = t.Role, content = t.Content }),
                stream = true, max_tokens = Math.Min(2048, ContextSize / 2), temperature = 0.6 });
            var watch = Stopwatch.StartNew();
            double firstMs = 0;
            int chars = 0, chunks = 0;
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"llama.cpp HTTP {(int)response.StatusCode}：{await response.Content.ReadAsStringAsync(linked.Token).ConfigureAwait(false)}");
            await using var stream = await response.Content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var data = new StringBuilder();
            bool ended = false;
            while (await reader.ReadLineAsync(linked.Token).ConfigureAwait(false) is { } line)
            {
                if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    if (data.Length > 0) data.Append('\n');
                    data.Append(line.AsSpan(5).TrimStart());
                }
                else if (line.Length == 0 && data.Length > 0)
                {
                    var payload = data.ToString();
                    data.Clear();
                    if (payload == "[DONE]") { ended = true; break; }
                    using var json = JsonDocument.Parse(payload);
                    if (json.RootElement.TryGetProperty("error", out var error)) throw new InvalidOperationException(error.ToString());
                    if (!json.RootElement.TryGetProperty("choices", out var choices)) continue;
                    foreach (var choice in choices.EnumerateArray())
                    {
                        if (!choice.TryGetProperty("delta", out var delta)) continue;
                        // 保留只输出 reasoning 的模型的流式反馈，但优先显示正常正文。
                        string? text = delta.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String ? content.GetString() : null;
                        if (string.IsNullOrEmpty(text) && delta.TryGetProperty("reasoning_content", out var reasoning)
                            && reasoning.ValueKind == JsonValueKind.String) text = reasoning.GetString();
                        if (string.IsNullOrEmpty(text)) continue;
                        if (chunks++ == 0) firstMs = watch.Elapsed.TotalMilliseconds;
                        chars += text.Length;
                        onChunk(text);
                    }
                }
            }
            if (!ended) throw new IOException("llama.cpp 流在完成标记前中断，回答可能不完整。");
            if (chars == 0) throw new InvalidOperationException("模型未返回文本，请检查模型的对话模板与上下文设置。");
            lock (_metrics)
            {
                var tokens = Math.Max(chunks, (int)Math.Ceiling(chars / 2d));
                _metrics.Add(new LocalInferenceMetric { Model = model, ContextSize = ContextSize, PromptChars = turns.Sum(t => t.Content.Length),
                    ResponseChars = chars, EstimatedTokens = tokens, TokensPerSecond = tokens / Math.Max(.001, watch.Elapsed.TotalSeconds),
                    ElapsedSeconds = watch.Elapsed.TotalSeconds, FirstChunkMs = firstMs });
                if (_metrics.Count > 10) _metrics.RemoveAt(0);
            }
        }
        catch (OperationCanceledException) { StopServe(); throw; }
        catch (Exception ex) { _logger.Error(ex, "llama.cpp 推理失败：{Model}", model); throw; }
        finally { _gate.Release(); }
    }

    /// <inheritdoc/>
    public IReadOnlyList<LocalInferenceMetric> GetRecentMetrics() { lock (_metrics) return _metrics.ToArray(); }
    /// <inheritdoc/>
    public (int ContextSize, string Reason) RecommendContextSize() => (4096, "默认建议 4096；小显存由 llama.cpp 适配 GPU 卸载，长文请按需提高上下文。");
    /// <inheritdoc/>
    public Task<bool> PullModelAsync(string model, IProgress<string>? output = null, CancellationToken ct = default)
    { output?.Report("请将 GGUF 放入模型目录，本应用不会自动下载模型。"); return Task.FromResult(false); }
    /// <inheritdoc/>
    public Task<bool> DeleteModelAsync(string model, CancellationToken ct = default) => Task.FromResult(false);
    /// <inheritdoc/>
    public void Dispose() { if (_disposed) return; _disposed = true; StopServe(); _http.Dispose(); _lifetime.Dispose(); }
}
