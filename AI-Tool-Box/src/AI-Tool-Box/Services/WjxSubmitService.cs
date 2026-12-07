using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using Serilog;

namespace AI_Tool_Box.Services;

/// <summary>提交进度快照（计数字段在多个提交线程间用 Interlocked 累计后读出）。</summary>
public sealed class SurveySubmitProgress
{
    /// <summary>总份数。</summary>
    public int Total { get; init; }

    /// <summary>成功份数。</summary>
    public int Done { get; init; }

    /// <summary>失败份数。</summary>
    public int Failed { get; init; }

    /// <summary>并发线程数。</summary>
    public int Threads { get; init; }

    /// <summary>当前使用的虚拟 IP 出口数（0 = 全部直连）。</summary>
    public int VirtualIps { get; init; }

    /// <summary>最近一条结果说明。</summary>
    public string LastMessage { get; init; } = string.Empty;

    /// <summary>是否已结束。</summary>
    public bool Finished { get; init; }
}

/// <summary>提交设置。</summary>
public sealed class SurveySubmitOptions
{
    /// <summary>并发线程数。</summary>
    public int Threads { get; init; } = 4;

    /// <summary>是否使用虚拟 IP（VPN 节点）作为提交出口；关闭时所有线程都走直连。</summary>
    public bool UseVirtualIp { get; init; } = true;
}

/// <summary>问卷星答卷提交契约（页面通过接口取用，便于单测替换）。</summary>
public interface IWjxSubmitService
{
    /// <summary>虚拟 IP 池可用节点数（VPN 节点表）。</summary>
    int AvailableNodes { get; }

    /// <summary>并发提交答卷。</summary>
    /// <param name="useVirtualIp">是否需要为线程准备虚拟 IP 出口。</param>
    /// <param name="provideExit">为某个线程准备虚拟 IP 出口，返回本地代理端口（0 = 该线程改走直连）。</param>
    Task SubmitAsync(
        SurveyDefinition survey,
        IReadOnlyList<SurveyResponse> responses,
        SurveySubmitOptions options,
        Func<int, HttpMessageHandler> createHandler,
        Func<int, CancellationToken, Task<int>>? provideExit,
        IProgress<SurveySubmitProgress> progress,
        CancellationToken ct);

    /// <summary>为指定线程准备虚拟 IP 出口，返回本地代理端口（0 = 该线程改走直连）。</summary>
    Task<int> PrepareVirtualIpAsync(int worker, int exitPort, CancellationToken ct);
}

/// <summary>
/// 问卷星答卷提交：把本地模拟答卷编码成问卷星表单（submitdata），按“每线程一个出口”并发 POST。
/// · 每份答卷先 GET 一次问卷页取会话 Cookie（JVC 等），再带同一会话 POST，避免服务端判定会话缺失。
/// · 虚拟 IP：线程分片后，在各自网络出口（VPN 节点 → v2ray 本地 HTTP 入站）上提交；
///   节点不可用时该分片自动回退直连，而不是整体失败。
/// </summary>
public sealed class WjxSubmitService : IWjxSubmitService
{
    /// <summary>线程上限（过大容易被问卷星限流）。</summary>
    public const int MaxThreads = 16;

    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
        "(KHTML, like Gecko) Chrome/131.0 Safari/537.36";

    /// <summary>虚拟 IP 出口使用的本地 HTTP 入站端口段（与 VPN 页的 10810 起错开，互不影响）。</summary>
    private const int ExitPortStart = 10840;

    private readonly IVpnGhAccountClient _ghAccount;
    private readonly IV2rayCoreService _v2ray;
    private readonly ILogger _logger;

    /// <summary>构造：虚拟 IP 出口复用 VPN 页的账号接口与核心服务（同一套节点表）。</summary>
    public WjxSubmitService(IVpnGhAccountClient ghAccount, IV2rayCoreService v2ray, ILogger logger)
    {
        _ghAccount = ghAccount ?? throw new ArgumentNullException(nameof(ghAccount));
        _v2ray = v2ray ?? throw new ArgumentNullException(nameof(v2ray));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc/>
    public int AvailableNodes => VpnCatalog.Locations.Sum(l => l.Nodes.Count);

    /// <inheritdoc/>
    public async Task SubmitAsync(
        SurveyDefinition survey,
        IReadOnlyList<SurveyResponse> responses,
        SurveySubmitOptions options,
        Func<int, HttpMessageHandler> createHandler,
        Func<int, CancellationToken, Task<int>>? provideExit,
        IProgress<SurveySubmitProgress> progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(survey);
        ArgumentNullException.ThrowIfNull(responses);
        ArgumentNullException.ThrowIfNull(createHandler);
        ArgumentNullException.ThrowIfNull(progress);

        if (responses.Count == 0)
        {
            progress.Report(new SurveySubmitProgress { Finished = true, LastMessage = "没有可提交的答卷，请先生成答卷。" });
            return;
        }

        var threads = Math.Clamp(options.Threads, 1, MaxThreads);
        var useVirtualIp = options.UseVirtualIp && provideExit is not null;
        var total = responses.Count;
        var done = 0;
        var failed = 0;
        var exits = 0;

        progress.Report(new SurveySubmitProgress
        {
            Total = total,
            Threads = threads,
            LastMessage = useVirtualIp
                ? $"正在准备 {threads} 个虚拟 IP 出口…"
                : $"开始提交 {total} 份答卷，{threads} 个线程并发（直连）…"
        });

        using var gate = new SemaphoreSlim(Math.Min(threads, 4));
        var tasks = new List<Task>(threads);
        for (var slot = 0; slot < threads; slot++)
        {
            var worker = slot;
            tasks.Add(Task.Run(async () =>
            {
                // 虚拟 IP 出口要逐个启动核心：同时最多初始化若干条，避免把机器打满
                await gate.WaitAsync(ct);
                try
                {
                    var label = $"线程 {worker + 1}";
                    if (useVirtualIp)
                    {
                        var exitPort = await provideExit!(worker, ct);
                        if (exitPort > 0)
                        {
                            Interlocked.Increment(ref exits);
                            label = $"线程 {worker + 1}（虚拟 IP {exitPort}）";
                        }
                        else
                        {
                            label = $"线程 {worker + 1}（直连）";
                        }
                    }

                    using var client = new HttpClient(createHandler(worker), disposeHandler: true)
                    {
                        Timeout = TimeSpan.FromSeconds(60)
                    };

                    for (var index = worker; index < total; index += threads)
                    {
                        ct.ThrowIfCancellationRequested();
                        var response = responses[index];
                        try
                        {
                            var message = await PostOneAsync(client, survey.Url, survey, response, ct);
                            Interlocked.Increment(ref done);
                            Report($"{label} · 第 {response.Index} 份：{message}");
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            Interlocked.Increment(ref failed);
                            _logger.Warning(ex, "{Label} 提交第 {Index} 份答卷失败", label, response.Index);
                            Report($"{label} · 第 {response.Index} 份失败：{Short(ex.Message)}");
                        }

                        // 线程内限速：同一出口串行提交，避免被判定为机器流量。
                        await Task.Delay(Random.Shared.Next(120, 420), ct);
                    }
                }
                finally
                {
                    gate.Release();
                }
            }, ct));
        }

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException)
        {
            _logger.Information("问卷答卷提交已取消");
        }
        finally
        {
            _logger.Information("问卷答卷提交结束：成功 {Done} / 失败 {Failed} / 共 {Total}，线程 {Threads}，虚拟 IP 出口 {Exits}",
                Volatile.Read(ref done), Volatile.Read(ref failed), total, threads, Volatile.Read(ref exits));

            var finished = Volatile.Read(ref done) + Volatile.Read(ref failed);
            progress.Report(new SurveySubmitProgress
            {
                Total = total,
                Done = Volatile.Read(ref done),
                Failed = Volatile.Read(ref failed),
                Threads = threads,
                VirtualIps = Volatile.Read(ref exits),
                Finished = true,
                LastMessage = ct.IsCancellationRequested && finished < total
                    ? $"已停止：成功 {done} / 失败 {failed} / 未提交 {total - finished}。"
                    : $"提交完成：成功 {done} / 失败 {failed} / 共 {total}。"
            });
        }

        void Report(string message) => progress.Report(new SurveySubmitProgress
        {
            Total = total,
            Done = Volatile.Read(ref done),
            Failed = Volatile.Read(ref failed),
            Threads = threads,
            VirtualIps = Volatile.Read(ref exits),
            LastMessage = message
        });
    }

    /// <summary>某个线程的虚拟 IP 出口本地端口（线程按端口段依次分配，互不冲突）。</summary>
    public static int ExitPortFor(int worker) => ExitPortStart + Math.Clamp(worker, 0, MaxThreads - 1);

    /// <summary>
    /// 为指定线程准备虚拟 IP 出口：按顺序在候选节点上取账号 → 启动核心 → 校验链路。
    /// 返回本地 HTTP 入站端口；全部节点不可用返回 0（调用方回退直连）。
    /// </summary>
    /// <inheritdoc/>
    public async Task<int> PrepareVirtualIpAsync(int worker, int exitPort, CancellationToken ct)
    {
        var nodes = VpnCatalog.Locations.SelectMany(l => l.Nodes)
            .Where(n => n.Protocol == "vmess")
            .ToList();
        if (nodes.Count == 0)
        {
            _logger.Warning("节点表里没有 VMess 节点，虚拟 IP 出口不可用");
            return 0;
        }

        // 每个线程从不同节点起步，失败时顺延到下一个节点。
        var start = worker % nodes.Count;
        for (var i = 0; i < nodes.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var node = nodes[(start + i) % nodes.Count];
            try
            {
                var account = await _ghAccount.GetAccountAsync(node.Host, ct);
                var port = await _v2ray.StartAsync(account, exitPort, ct);
                if (await ProbeAsync(port, ct))
                {
                    _logger.Information("虚拟 IP 出口已就绪：线程 {Worker} → 节点 {Host} → 127.0.0.1:{Port}",
                        worker + 1, node.Host, port);
                    return port;
                }
                _logger.Warning("虚拟 IP 出口链路不通：线程 {Worker} 节点 {Host}", worker + 1, node.Host);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "虚拟 IP 出口准备失败：线程 {Worker} 节点 {Host}", worker + 1, node.Host);
            }
        }
        return 0;
    }

    /// <summary>经本地出口请求问卷星首页，确认链路可用。</summary>
    private static async Task<bool> ProbeAsync(int port, CancellationToken ct)
    {
        using var probe = new HttpClient(new SocketsHttpHandler
        {
            Proxy = new WebProxy("127.0.0.1", port),
            UseProxy = true,
            ConnectTimeout = TimeSpan.FromSeconds(8)
        })
        {
            Timeout = TimeSpan.FromSeconds(12)
        };
        using var resp = await probe.GetAsync("https://www.wjx.cn/", ct);
        return resp.IsSuccessStatusCode || (int)resp.StatusCode < 500;
    }

    /// <summary>提交一份答卷：先 GET 问卷页取会话，再 POST submitdata。</summary>
    private async Task<string> PostOneAsync(
        HttpClient client, string surveyUrl, SurveyDefinition survey, SurveyResponse response, CancellationToken ct)
    {
        using (var warm = new HttpRequestMessage(HttpMethod.Get, surveyUrl))
        {
            Prepare(warm);
            using var warmResp = await client.SendAsync(warm, HttpCompletionOption.ResponseContentRead, ct);
            if (!warmResp.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"打开问卷页失败：HTTP {(int)warmResp.StatusCode}");
            }
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, BuildSubmitUri(surveyUrl))
        {
            Content = new FormUrlEncodedContent(BuildSubmitPairs(survey, response))
        };
        Prepare(request);
        request.Headers.Referrer = new Uri(surveyUrl);

        using var resp = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
        var text = CleanReply(await resp.Content.ReadAsStringAsync(ct));

        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}：{Short(text)}");
        }
        if (string.IsNullOrWhiteSpace(text))
        {
            return "已提交（服务器未返回提示）";
        }
        if (text.Contains("已提交", StringComparison.Ordinal)
            || text.Contains("提交成功", StringComparison.Ordinal)
            || text.Contains("感谢", StringComparison.Ordinal))
        {
            return "提交成功";
        }
        throw new InvalidOperationException(text);
    }

    private static void Prepare(HttpRequestMessage request)
    {
        request.Headers.UserAgent.ParseAdd(UserAgent);
        request.Headers.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9");
        request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
    }

    /// <summary>POST 地址：<c>https://{host}/join/social/setsurveydata.aspx?activity=1&amp;csrf=</c>。</summary>
    public static Uri BuildSubmitUri(string surveyUrl)
    {
        var uri = new Uri(surveyUrl);
        var builder = new UriBuilder(uri.Scheme, uri.Host, uri.Port, "/join/social/setsurveydata.aspx");
        builder.Query = "activity=1&csrf=";
        return builder.Uri;
    }

    /// <summary>把一份答卷编码成问卷星的提交表单字段。</summary>
    public static List<KeyValuePair<string, string>> BuildSubmitPairs(
        SurveyDefinition survey, SurveyResponse response)
    {
        var pairs = new List<KeyValuePair<string, string>>
        {
            new("submitdata", "1"),
            new("starttime", DateTimeOffset.Now.ToString("yyyy/M/d H:mm:ss", CultureInfo.InvariantCulture)),
            new("ktimes", response.Index.ToString(CultureInfo.InvariantCulture)),
            new("hlv", "1"),
            new("t", Random.Shared.Next(3, 21).ToString(CultureInfo.InvariantCulture)),
            new("jqnonce", Random.Shared.Next(100000, 999999).ToString(CultureInfo.InvariantCulture)),
            new("jqsign", "1")
        };

        foreach (var question in survey.Questions)
        {
            if (!response.Answers.TryGetValue(question.Id, out var answer) || string.IsNullOrWhiteSpace(answer))
            {
                continue;
            }
            pairs.AddRange(BuildQuestionFields(question, answer));
        }
        return pairs;
    }

    /// <summary>
    /// 题型 → 字段：单选/下拉 <c>q{题号}</c>=选项序号（1 起）；多选 <c>q{题号}</c>=序号,序号；
    /// 填空 <c>q{题号}</c>=文本；量表 <c>q{题号}</c>=分值；矩阵 <c>q{题号}_{行}</c>=选项序号。
    /// </summary>
    public static IEnumerable<KeyValuePair<string, string>> BuildQuestionFields(SurveyQuestion question, string answer)
    {
        var qid = question.Id;
        switch (question.Type)
        {
            case "multiple":
                {
                    var indexes = new List<int>();
                    foreach (var part in answer.Split(['、', '，', ',', ';', '；'], StringSplitOptions.RemoveEmptyEntries))
                    {
                        var index = IndexOfOption(question.Options, part);
                        if (index > 0 && !indexes.Contains(index)) indexes.Add(index);
                    }
                    yield return new($"q{qid}", string.Join(",", indexes));
                    break;
                }
            case "matrix":
                {
                    foreach (var part in answer.Split(['；', ';'], StringSplitOptions.RemoveEmptyEntries))
                    {
                        var pieces = part.Split(':', 2);
                        if (pieces.Length != 2) continue;
                        var row = IndexOfOption(question.Rows, pieces[0]);
                        var key = row > 0 ? $"q{qid}_{row}" : $"q{qid}";
                        yield return new(key, IndexOfOption(question.Options, pieces[1]).ToString(CultureInfo.InvariantCulture));
                    }
                    break;
                }
            case "scale":
                yield return new($"q{qid}", ToNumeric(answer) ?? answer.Trim());
                break;
            case "text":
            case "textarea":
                yield return new($"q{qid}", answer.Trim());
                break;
            default:
                yield return new($"q{qid}", IndexOfOption(question.Options, answer).ToString(CultureInfo.InvariantCulture));
                break;
        }
    }

    /// <summary>按题面文本定位选项（与解析/AI 归一化一致：容忍 “A. ” 前缀、空格与全半角差异）。</summary>
    private static int IndexOfOption(IReadOnlyList<string> options, string? text)
    {
        var raw = (text ?? "").Trim();
        if (raw.Length == 0) return 0;

        for (var i = 0; i < options.Count; i++)
        {
            if (string.Equals(options[i].Trim(), raw, StringComparison.Ordinal)) return i + 1;
        }

        var normalized = Normalize(raw);
        for (var i = 0; i < options.Count; i++)
        {
            if (string.Equals(Normalize(options[i]), normalized, StringComparison.Ordinal)) return i + 1;
        }
        return 0;
    }

    private static string Normalize(string text)
    {
        text = Regex.Replace(text.Trim(), @"^\s*[A-Za-z][\.\、\)）:：]\s*", "");
        text = Regex.Replace(text, @"^\s*[\(（][A-Za-z]{1,3}[\)）]\s*", "");
        return Regex.Replace(text, @"\s+", "").ToLowerInvariant();
    }

    private static string? ToNumeric(string text)
    {
        var match = Regex.Match(text, @"-?\d+(\.\d+)?");
        return match.Success ? match.Value : null;
    }

    /// <summary>把服务器应答（可能是 JSON 或 HTML 页面）压成一行提示。</summary>
    private static string CleanReply(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return string.Empty;

        var start = body.IndexOf('{');
        var end = body.LastIndexOf('}');
        if (start >= 0 && end > start)
        {
            var json = body[start..(end + 1)];
            foreach (var key in new[] { "msg", "message", "errmsg", "info" })
            {
                var match = Regex.Match(json, "\"" + key + "\"\\s*:\\s*\"([^\"]*)\"");
                if (match.Success && !string.IsNullOrWhiteSpace(match.Groups[1].Value))
                {
                    return Regex.Replace(match.Groups[1].Value, @"\s+", " ").Trim();
                }
            }
        }

        var text = body;
        if (text.Contains('<'))
        {
            var doc = new HtmlDocument();
            doc.LoadHtml(text);
            text = doc.DocumentNode.InnerText;
        }
        return Regex.Replace(text, @"\s+", " ").Trim();
    }

    private static string Short(string text) => text.Length <= 120 ? text : text[..120] + "…";
}
