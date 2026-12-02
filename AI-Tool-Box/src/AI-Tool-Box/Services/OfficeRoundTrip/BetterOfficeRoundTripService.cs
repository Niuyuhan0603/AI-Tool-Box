using AI_Tool_Box.Controls;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Serilog;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace AI_Tool_Box.Services.OfficeRoundTrip;

/// <summary>
/// BetterOffice 转换服务：用隐藏 WebView2 承载 <c>Assets\betteroffice\index.html</c>，
/// 由同目录 <c>betteroffice.js</c> 暴露以下约定 API（本服务只负责转发，不做任何伪造实现）：
/// <code>
/// window.BetterOffice.convertToHtml(arrayBuffer, ext)   // → Promise&lt;string&gt; HTML 片段
/// window.BetterOffice.convertFromHtml(html, ext)        // → Promise&lt;ArrayBuffer | Uint8Array&gt;
/// </code>
/// C# → JS 通过 <c>ExecuteScriptAsync</c> 调用页面内的 <c>window.__betterOfficeBridge.dispatch(request)</c>；
/// JS → C# 通过 <c>chrome.webview.postMessage({type:'ready'|'missing'|'result', ...})</c>，
/// 由 <see cref="CoreWebView2.WebMessageReceived"/> 统一接收。
/// 单次请求 60 秒超时，支持 CancellationToken 取消；隐藏控件统一登记到 <see cref="WebView2Lifecycle"/>，避免退出残留。
/// </summary>
public sealed class BetterOfficeRoundTripService : IOfficeRoundTripService
{
    private const string IndexFile = "index.html";
    private const string BridgeFile = "betteroffice.js";
    private const string VersionFile = "version.json";

    /// <summary>单次请求（含页面就绪等待）的超时上限。</summary>
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    private readonly ILogger _logger;
    private readonly IAppSettingsService _settings;
    private readonly DispatcherQueue _dispatcher;

    /// <summary>WebView2 页面同一时间只执行一个转换，避免消息串扰。</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>初始化串行化锁。</summary>
    private readonly object _initGate = new();

    /// <summary>待回包的转换请求：id → 结果。</summary>
    private readonly ConcurrentDictionary<string, TaskCompletionSource<BridgeResult>> _pending = new(StringComparer.Ordinal);

    private Task? _initTask;
    private WebView2? _webView;
    private TaskCompletionSource<bool>? _readyTcs;
    private volatile bool _bridgeReady;

    /// <summary>运行期发现“文件在但桥接不可用”的原因；Probe() 据此返回 Incomplete。</summary>
    private string? _runtimeIncompleteReason;

    private string? _lastProbeSignature;

    /// <summary>构造服务（须在 UI 线程创建，DispatcherQueue 用于调度隐藏 WebView2）。</summary>
    public BetterOfficeRoundTripService(ILogger logger, IAppSettingsService settings, DispatcherQueue dispatcher)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    }

    /// <inheritdoc/>
    public OfficeRoundTripProbe Probe()
    {
        var bundlePath = ResolveBundlePath();
        var missing = new List<string>();
        if (!File.Exists(Path.Combine(bundlePath, IndexFile))) missing.Add(IndexFile);
        if (!File.Exists(Path.Combine(bundlePath, BridgeFile))) missing.Add(BridgeFile);

        var version = ReadVersion(bundlePath);

        OfficeRoundTripStatus status;
        string message;
        if (missing.Count > 0)
        {
            status = OfficeRoundTripStatus.NotInstalled;
            message = (Directory.Exists(bundlePath)
                          ? $"BetterOffice 资源不完整，缺少：{string.Join("、", missing)}。"
                          : "未安装 BetterOffice。")
                      + BuildInstallHint(bundlePath);
        }
        else if (!string.IsNullOrWhiteSpace(_runtimeIncompleteReason))
        {
            status = OfficeRoundTripStatus.Incomplete;
            message = _runtimeIncompleteReason!;
        }
        else
        {
            status = OfficeRoundTripStatus.Available;
            message = "BetterOffice 已就绪。";
        }

        var probe = new OfficeRoundTripProbe(status, bundlePath, version, missing, message);

        // 探测结果写日志：状态变化用 Information，重复探测降为 Debug，避免刷屏
        var signature = $"{status}|{bundlePath}|{version}|{string.Join(",", missing)}";
        if (!string.Equals(signature, _lastProbeSignature, StringComparison.Ordinal))
        {
            _lastProbeSignature = signature;
            _logger.Information("BetterOffice 探测：{Status}，目录 {Path}，版本 {Version}，缺失 {Missing}",
                status, bundlePath, version ?? "(未知)", missing.Count == 0 ? "无" : string.Join("、", missing));
        }
        else
        {
            _logger.Debug("BetterOffice 探测（重复）：{Status}，目录 {Path}", status, bundlePath);
        }

        return probe;
    }

    /// <inheritdoc/>
    public async Task<string> ToHtmlAsync(string officeFilePath, CancellationToken ct = default)
    {
        var probe = Probe();
        if (!probe.IsAvailable) throw new OfficeRoundTripUnavailableException(probe);

        if (string.IsNullOrWhiteSpace(officeFilePath))
            throw new ArgumentException("Office 文件路径不能为空。", nameof(officeFilePath));

        var fullPath = Path.GetFullPath(officeFilePath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"找不到 Office 文件：{fullPath}", fullPath);

        var ext = NormalizeOfficeExt(Path.GetExtension(fullPath))
                  ?? throw new NotSupportedException($"BetterOffice 仅支持 .docx / .pptx / .xlsx，当前文件：{Path.GetFileName(fullPath)}");

        var sw = Stopwatch.StartNew();
        try
        {
            var bytes = await File.ReadAllBytesAsync(fullPath, ct);
            var result = await InvokeBridgeAsync(
                "toHtml", ext, Convert.ToBase64String(bytes), html: null, ct);

            var html = result.Html ?? string.Empty;
            sw.Stop();
            _logger.Information("BetterOffice 导入完成：{File}（{Bytes} 字节，{Ext}）→ {Chars} 字符，耗时 {Elapsed} ms",
                fullPath, bytes.Length, ext, html.Length, sw.ElapsedMilliseconds);
            return html;
        }
        catch (OperationCanceledException)
        {
            _logger.Warning("BetterOffice 导入已取消：{File}", fullPath);
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.Error(ex, "BetterOffice 导入失败：{File}（{Ext}），耗时 {Elapsed} ms", fullPath, ext, sw.ElapsedMilliseconds);
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task<byte[]> FromHtmlAsync(string html, string targetExt, CancellationToken ct = default)
    {
        var probe = Probe();
        if (!probe.IsAvailable) throw new OfficeRoundTripUnavailableException(probe);

        if (html is null) throw new ArgumentNullException(nameof(html));
        var ext = NormalizeOfficeExt(targetExt)
                  ?? throw new NotSupportedException($"BetterOffice 仅支持 .docx / .pptx / .xlsx，当前目标：{targetExt}");

        var sw = Stopwatch.StartNew();
        try
        {
            var result = await InvokeBridgeAsync("fromHtml", ext, dataBase64: null, html, ct);
            if (string.IsNullOrWhiteSpace(result.DataBase64))
                throw new InvalidOperationException("BetterOffice 未返回文件数据。");

            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(result.DataBase64!);
            }
            catch (FormatException ex)
            {
                throw new InvalidOperationException("BetterOffice 返回的文件数据不是有效的 Base64。", ex);
            }

            if (bytes.Length == 0)
                throw new InvalidOperationException("BetterOffice 返回了空文件。");

            sw.Stop();
            _logger.Information("BetterOffice 导出完成：{Ext}，HTML {Chars} 字符 → {Bytes} 字节，耗时 {Elapsed} ms",
                ext, html.Length, bytes.Length, sw.ElapsedMilliseconds);
            return bytes;
        }
        catch (OperationCanceledException)
        {
            _logger.Warning("BetterOffice 导出已取消：{Ext}", ext);
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.Error(ex, "BetterOffice 导出失败：{Ext}，耗时 {Elapsed} ms", ext, sw.ElapsedMilliseconds);
            throw;
        }
    }

    // ==================== 桥接调用 ====================

    private sealed record BridgeResult(string? Html, string? DataBase64);

    /// <summary>发送一次转换请求并等待页面回包（60 秒超时 + 取消）。</summary>
    private async Task<BridgeResult> InvokeBridgeAsync(
        string op, string ext, string? dataBase64, string? html, CancellationToken ct)
    {
        await EnsureBridgeReadyAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            var id = Guid.NewGuid().ToString("N");
            var pending = new TaskCompletionSource<BridgeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = pending;

            try
            {
                var request = JsonSerializer.Serialize(new { id, op, ext, dataBase64, html });
                // 页面内的 __betterOfficeBridge 负责调用 window.BetterOffice，并通过 chrome.webview.postMessage 回包。
                var script =
                    "(function(){var r=" + request + ";" +
                    "if(window.__betterOfficeBridge){window.__betterOfficeBridge.dispatch(r);}" +
                    "else if(window.chrome&&chrome.webview){chrome.webview.postMessage({type:'result',id:r.id,ok:false,error:'BetterOffice 桥接脚本未就绪'});}" +
                    "})();";
                await ExecuteScriptOnUiAsync(script);

                return await pending.Task.WaitAsync(DefaultTimeout, ct);
            }
            catch (TimeoutException)
            {
                _logger.Error("BetterOffice {Op} 超时（{Seconds} 秒）：{Ext}", op, DefaultTimeout.TotalSeconds, ext);
                throw new TimeoutException($"BetterOffice {op} 在 {DefaultTimeout.TotalSeconds:0} 秒内未返回结果（{ext}）。");
            }
            catch (OperationCanceledException)
            {
                _logger.Warning("BetterOffice {Op} 被取消：{Ext}", op, ext);
                throw;
            }
            finally
            {
                _pending.TryRemove(id, out _);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>确保隐藏 WebView2 已创建、页面已加载且 postMessage ready 已到达。</summary>
    private async Task EnsureBridgeReadyAsync(CancellationToken ct)
    {
        if (_bridgeReady && _webView?.CoreWebView2 is not null) return;

        Task init;
        lock (_initGate)
        {
            _initTask ??= InitializeAsync();
            init = _initTask;
        }

        try
        {
            // 初始化本身不设超时（WebView2 内核启动时长受系统影响），但允许调用方的取消令牌中断等待
            await init.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            _logger.Warning("BetterOffice WebView2 初始化等待已取消");
            throw;
        }
        catch
        {
            // 初始化失败后允许下一次调用重试（避免一次瞬时故障导致整个会话不可用）
            lock (_initGate)
            {
                if (ReferenceEquals(_initTask, init)) _initTask = null;
            }
            throw;
        }

        var ready = _readyTcs
                    ?? throw new OfficeRoundTripUnavailableException(Probe(), "BetterOffice 桥接页尚未初始化完成。");
        try
        {
            await ready.Task.WaitAsync(DefaultTimeout, ct);
        }
        catch (TimeoutException)
        {
            _logger.Error("BetterOffice 桥接页在 {Seconds} 秒内未就绪：{Path}", DefaultTimeout.TotalSeconds, ResolveBundlePath());
            throw new TimeoutException($"BetterOffice 桥接页在 {DefaultTimeout.TotalSeconds:0} 秒内未就绪。");
        }
    }

    /// <summary>创建隐藏 WebView2 并导航到 BetterOffice 桥接页（必要时调度到 UI 线程）。</summary>
    private Task InitializeAsync()
    {
        if (_dispatcher.HasThreadAccess) return InitializeCoreAsync();

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_dispatcher.TryEnqueue(async () =>
            {
                try
                {
                    await InitializeCoreAsync();
                    tcs.SetResult();
                }
                catch (Exception ex)
                {
                    tcs.SetException(ex);
                }
            }))
        {
            tcs.SetException(new InvalidOperationException("无法调度到 UI 线程初始化 BetterOffice WebView2。"));
        }

        return tcs.Task;
    }

    private async Task InitializeCoreAsync()
    {
        if (_webView?.CoreWebView2 is not null) return;

        var probe = Probe();
        if (!probe.IsAvailable) throw new OfficeRoundTripUnavailableException(probe);
        if (WebView2Lifecycle.IsShuttingDown)
            throw new OfficeRoundTripUnavailableException(probe, "应用正在退出，无法启动 BetterOffice 转换引擎。");

        if (App.MainWindow?.Content is not Grid root)
            throw new OfficeRoundTripUnavailableException(probe, "无法定位主窗口根容器，BetterOffice 隐藏 WebView2 无法挂载。");

        // 与 HiddenWebHost 相同的隐藏方式：1x1 + Opacity=0 + 不拦截点击，保证内核正常初始化尺寸
        var host = new Border
        {
            Width = 1,
            Height = 1,
            MinWidth = 1,
            MinHeight = 1,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Visibility = Visibility.Visible,
            Opacity = 0,
            IsHitTestVisible = false,
        };
        var webView = new WebView2
        {
            MinWidth = 1,
            MinHeight = 1,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        host.Child = webView;
        root.Children.Add(host);
        WebView2Lifecycle.Register(webView);

        _webView = webView;
        _readyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        CoreWebView2? core = null;

        try
        {
            var env = await WebShell.GetSharedEnvironmentAsync();
            await webView.EnsureCoreWebView2Async(env);
            core = webView.CoreWebView2 ?? throw new InvalidOperationException("CoreWebView2 未能创建。");

            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.WebMessageReceived += OnWebMessageReceived;
            core.ProcessFailed += OnProcessFailed;

            var indexUri = new Uri(Path.Combine(probe.BundlePath, IndexFile)).AbsoluteUri;
            core.Navigate(indexUri);
            _logger.Information("BetterOffice 隐藏 WebView2 已创建并导航：{Uri}", indexUri);
        }
        catch (Exception ex)
        {
            if (core is not null)
            {
                core.WebMessageReceived -= OnWebMessageReceived;
                core.ProcessFailed -= OnProcessFailed;
            }
            root.Children.Remove(host);
            WebView2Lifecycle.Unregister(webView);
            try { webView.Close(); } catch (Exception closeEx) { _logger.Debug(closeEx, "关闭 BetterOffice WebView2 失败（初始化回滚阶段）"); }

            _webView = null;
            _readyTcs = null;
            _bridgeReady = false;

            if (ex is OfficeRoundTripUnavailableException) throw;
            _logger.Error(ex, "BetterOffice 隐藏 WebView2 初始化失败");
            throw new OfficeRoundTripUnavailableException(
                probe, $"BetterOffice WebView2 初始化失败：{ex.Message}。{BuildInstallHint(probe.BundlePath)}");
        }
    }

    /// <summary>在 UI 线程执行页面脚本（WebView2 的 ExecuteScriptAsync 只能在所属 UI 线程调用）。</summary>
    private async Task ExecuteScriptOnUiAsync(string script)
    {
        if (_webView?.CoreWebView2 is null)
            throw new OfficeRoundTripUnavailableException(Probe(), "BetterOffice WebView2 尚未就绪。");

        if (_dispatcher.HasThreadAccess)
        {
            await _webView.CoreWebView2.ExecuteScriptAsync(script);
            return;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_dispatcher.TryEnqueue(async () =>
            {
                try
                {
                    var core = _webView?.CoreWebView2
                               ?? throw new OfficeRoundTripUnavailableException(Probe(), "BetterOffice WebView2 尚未就绪。");
                    await core.ExecuteScriptAsync(script);
                    tcs.SetResult();
                }
                catch (Exception ex)
                {
                    tcs.SetException(ex);
                }
            }))
        {
            tcs.SetException(new InvalidOperationException("无法调度到 UI 线程执行 BetterOffice 脚本。"));
        }

        await tcs.Task;
    }

    // ==================== 页面消息 ====================

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            using var doc = JsonDocument.Parse(args.WebMessageAsJson);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var typeEl) ? typeEl.GetString() : null;

            switch (type)
            {
                case "ready":
                    HandleReady(root);
                    break;
                case "missing":
                    HandleBridgeMissing(root);
                    break;
                case "result":
                    HandleResult(root);
                    break;
                default:
                    _logger.Debug("BetterOffice 忽略未知页面消息：{Type}", type ?? "(null)");
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "解析 BetterOffice 页面消息失败");
        }
    }

    private void HandleReady(JsonElement root)
    {
        var bridgeAvailable = root.TryGetProperty("bridgeAvailable", out var el) && el.ValueKind == JsonValueKind.True;
        if (!bridgeAvailable)
        {
            _runtimeIncompleteReason =
                $"betteroffice.js 已加载，但未暴露 window.BetterOffice.convertToHtml / convertFromHtml（目录：{ResolveBundlePath()}）。";
            _logger.Error("BetterOffice 桥接不完整：{Reason}", _runtimeIncompleteReason);
            _readyTcs?.TrySetException(new OfficeRoundTripUnavailableException(Probe(), _runtimeIncompleteReason));
            return;
        }

        _bridgeReady = true;
        _logger.Information("BetterOffice 桥接页已就绪（postMessage ready）");
        _readyTcs?.TrySetResult(true);
    }

    private void HandleBridgeMissing(JsonElement root)
    {
        var file = root.TryGetProperty("file", out var el) ? el.GetString() : BridgeFile;
        _runtimeIncompleteReason =
            $"桥接页无法加载 {file}（目录：{ResolveBundlePath()}）。请确认文件存在且为完整的 BetterOffice 发行包。";
        _logger.Error("BetterOffice 桥接文件加载失败：{Reason}", _runtimeIncompleteReason);
        _readyTcs?.TrySetException(new OfficeRoundTripUnavailableException(Probe(), _runtimeIncompleteReason));
    }

    private void HandleResult(JsonElement root)
    {
        if (!root.TryGetProperty("id", out var idEl) || idEl.GetString() is not { Length: > 0 } id)
        {
            _logger.Warning("BetterOffice 结果消息缺少请求 id，已忽略");
            return;
        }

        if (!_pending.TryRemove(id, out var pending))
        {
            _logger.Debug("BetterOffice 结果消息对应请求已结束或不存在：{Id}", id);
            return;
        }

        var ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
        if (ok)
        {
            var html = root.TryGetProperty("html", out var htmlEl) ? htmlEl.GetString() : null;
            var data = root.TryGetProperty("dataBase64", out var dataEl) ? dataEl.GetString() : null;
            pending.TrySetResult(new BridgeResult(html, data));
        }
        else
        {
            var error = root.TryGetProperty("error", out var errorEl) ? errorEl.GetString() : null;
            pending.TrySetException(new InvalidOperationException(error ?? "BetterOffice 转换失败（未提供原因）。"));
        }
    }

    private void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs args)
    {
        _bridgeReady = false;
        _runtimeIncompleteReason = $"BetterOffice WebView2 进程异常：{args.ProcessFailedKind}。请重试或重启应用。";
        _logger.Error("BetterOffice WebView2 进程异常：{Kind}（{Reason}）", args.ProcessFailedKind, args.Reason);
        _readyTcs?.TrySetException(new OfficeRoundTripUnavailableException(Probe(), _runtimeIncompleteReason));
    }

    // ==================== 资源探测辅助 ====================

    private string ResolveBundlePath()
    {
        var configured = _settings.OfficeBundlePath;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            try { return Path.GetFullPath(configured.Trim()); }
            catch { return configured.Trim(); }
        }
        return Path.Combine(AppContext.BaseDirectory, "Assets", "betteroffice");
    }

    private string? ReadVersion(string bundlePath)
    {
        var versionPath = Path.Combine(bundlePath, VersionFile);
        if (!File.Exists(versionPath)) return null;

        try
        {
            var text = File.ReadAllText(versionPath).Trim();
            if (text.Length == 0) return null;

            if (text.StartsWith('{'))
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.TryGetProperty("version", out var versionEl))
                {
                    return versionEl.ValueKind switch
                    {
                        JsonValueKind.String => versionEl.GetString(),
                        JsonValueKind.Number => versionEl.ToString(),
                        _ => null,
                    };
                }
                return null;
            }

            // 兼容纯文本 version.json（如 "1.2.3"）
            return text.Length <= 64 ? text : null;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "读取 BetterOffice version.json 失败：{Path}", versionPath);
            return null;
        }
    }

    private static string? NormalizeOfficeExt(string? ext)
    {
        if (string.IsNullOrWhiteSpace(ext)) return null;
        var value = ext.Trim().ToLowerInvariant();
        if (!value.StartsWith('.')) value = "." + value;
        return value is ".docx" or ".pptx" or ".xlsx" ? value : null;
    }

    private static string BuildInstallHint(string bundlePath) =>
        $"安装方法：将 BetterOffice（Apache-2.0，Rust OOXML → WASM）发行包解压到「{bundlePath}」，" +
        $"确保存在 {IndexFile} 与 {BridgeFile}（betteroffice.js 需暴露 window.BetterOffice.convertToHtml / convertFromHtml），" +
        "然后在设置页点击「重新探测」。";
}
