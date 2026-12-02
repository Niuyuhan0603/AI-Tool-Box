using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Serilog;

namespace AI_Tool_Box.Services;

/// <summary>HLS 下载进度；未知总字节不伪造为已接收字节。</summary>
public sealed record HlsProgress(int Completed, int Total, long Bytes, string Status);
/// <summary>经完整性校验后发布的输出。</summary>
public sealed record HlsDownloadResult(string Path, long Bytes, bool LiveSnapshot);

/// <summary>按不可变分片状态下载、校验、解密并合并；不依赖 WebView/UI。</summary>
public sealed class HlsDownloadService : IDisposable
{
    private readonly HttpClient _http;
    private readonly FfmpegLocator _ffmpeg;
    private readonly ILogger _logger;

    /// <summary>构建独立连接池；手动处理重定向，避免 Cookie/Authorization 跨域泄漏。</summary>
    public HlsDownloadService(ILogger logger, FfmpegLocator ffmpeg)
    {
        _logger = logger;
        _ffmpeg = ffmpeg;
        _http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All, MaxConnectionsPerServer = 32,
            ConnectTimeout = TimeSpan.FromSeconds(15), PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
            { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>下载点播或当前直播快照；请求上下文由调用方按每个目标 URI 提供。</summary>
    public async Task<HlsDownloadResult> DownloadAsync(Uri uri, string outputStem, int concurrency,
        Func<Uri, CancellationToken, Task<IReadOnlyDictionary<string, string>>> headers,
        IProgress<HlsProgress>? progress = null, CancellationToken ct = default)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(outputStem))!;
        Directory.CreateDirectory(directory);
        var work = Path.Combine(directory, ".hls-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var (video, audioUri) = await LoadMediaAsync(uri, headers, ct).ConfigureAwait(false);
            var tracks = new List<HlsPlaylist> { video };
            if (audioUri is not null) tracks.Add((await LoadMediaAsync(audioUri, headers, ct).ConfigureAwait(false)).Playlist);
            var parts = tracks.SelectMany((playlist, track) => playlist.Parts.Select((part, order) =>
                (Part: part, Track: track, Order: order))).ToArray();
            var count = parts.Length;
            if (count == 0 || tracks.Any(t => !t.Parts.Any(p => !p.IsMap))) throw new InvalidDataException("媒体清单没有可下载分片。");
            int completed = 0;
            long bytes = 0;
            var keys = new ConcurrentDictionary<Uri, Lazy<Task<byte[]>>>();
            using var failure = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Exception? firstError = null;
            try
            {
                await Parallel.ForEachAsync(parts, new ParallelOptions { CancellationToken = failure.Token,
                    MaxDegreeOfParallelism = Math.Clamp(concurrency, 1, 32) }, async (item, token) =>
                {
                    try
                    {
                        var file = PartPath(work, item.Track, item.Order);
                        var raw = file + ".raw";
                        await DownloadFileAsync(item.Part.Uri, item.Part.Range, raw, headers, token).ConfigureAwait(false);
                        if (item.Part.Key is { } key)
                        {
                            var keyBytes = await keys.GetOrAdd(key.Uri, u => new Lazy<Task<byte[]>>(
                                () => ReadKeyAsync(u, headers, failure.Token))).Value.ConfigureAwait(false);
                            await DecryptAsync(raw, file, keyBytes, key.IV ?? HlsPlaylistParser.SequenceIV(item.Part.Sequence), token).ConfigureAwait(false);
                            File.Delete(raw);
                        }
                        else File.Move(raw, file);
                        var size = new FileInfo(file).Length;
                        if (size == 0) throw new InvalidDataException("分片为空。");
                        var received = Interlocked.Add(ref bytes, size);
                        var done = Interlocked.Increment(ref completed);
                        progress?.Report(new HlsProgress(done, count, received, $"下载分片 {done}/{count}…"));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        Interlocked.CompareExchange(ref firstError, ex, null);
                        failure.Cancel();
                        throw;
                    }
                }).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested && firstError is not null)
            { throw new InvalidOperationException("HLS 下载失败：" + firstError.Message, firstError); }
            ct.ThrowIfCancellationRequested();
            var remux = tracks.Count > 1 || video.Parts.Any(p => p.IsMap || p.Discontinuity);
            var extension = remux ? ".mp4" : ".ts";
            var temporary = Path.Combine(work, "output" + extension);
            progress?.Report(new HlsProgress(count, count, bytes, remux ? "重封装音视频…" : "合并分片…"));
            if (remux)
            {
                var ffmpeg = _ffmpeg.Resolve() ?? throw new FileNotFoundException("此 HLS 含 fMP4/独立音轨/时间轴切换，需要 FFmpeg 重封装，请在设置选择 ffmpeg.exe。");
                for (int track = 0; track < tracks.Count; track++)
                    await File.WriteAllTextAsync(Path.Combine(work, $"track{track}.m3u8"), LocalPlaylist(tracks[track], track), ct).ConfigureAwait(false);
                await RemuxAsync(ffmpeg, work, temporary, tracks.Count, ct).ConfigureAwait(false);
            }
            else
            {
                await using var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
                for (int index = 0; index < video.Parts.Count; index++)
                {
                    await using var input = File.OpenRead(PartPath(work, 0, index));
                    await input.CopyToAsync(output, ct).ConfigureAwait(false);
                }
            }
            var length = new FileInfo(temporary).Length;
            if (length == 0) throw new InvalidDataException("合并结果为空。");
            var finalPath = outputStem + extension;
            for (int i = 1; ; i++)
            {
                ct.ThrowIfCancellationRequested();
                try { File.Move(temporary, finalPath, overwrite: false); break; }
                catch (IOException) when (File.Exists(finalPath)) { finalPath = outputStem + $" ({i})" + extension; }
            }
            return new HlsDownloadResult(finalPath, length, tracks.Any(t => !t.EndList));
        }
        catch (Exception ex) { _logger.Error(ex, "HLS 下载未完成（地址与凭据不写入日志）"); throw; }
        finally
        {
            try { Directory.Delete(work, true); }
            catch (Exception ex) { _logger.Warning(ex, "清理 HLS 临时目录失败：{Directory}", work); }
        }
    }

    private async Task<(HlsPlaylist Playlist, Uri? Audio)> LoadMediaAsync(Uri uri,
        Func<Uri, CancellationToken, Task<IReadOnlyDictionary<string, string>>> headers, CancellationToken ct)
    {
        var visited = new HashSet<Uri>();
        Uri? audio = null;
        for (int depth = 0; depth < 8; depth++)
        {
            if (!visited.Add(uri)) throw new InvalidDataException("主清单形成循环引用。");
            var (data, final) = await ReadBytesAsync(uri, headers, 8 * 1024 * 1024, ct).ConfigureAwait(false);
            var playlist = HlsPlaylistParser.Parse(Encoding.UTF8.GetString(data), final);
            if (playlist.Variants.Count == 0) return (playlist, audio);
            var variant = playlist.Variants.OrderByDescending(v => v.Bandwidth).First();
            if (variant.AudioGroup is not null)
                audio = playlist.Audio.Where(a => a.Group == variant.AudioGroup).OrderByDescending(a => a.Default).FirstOrDefault()?.Uri ?? audio;
            uri = variant.Uri;
        }
        throw new InvalidDataException("主清单嵌套超过 8 层。");
    }

    private async Task<byte[]> ReadKeyAsync(Uri uri,
        Func<Uri, CancellationToken, Task<IReadOnlyDictionary<string, string>>> headers, CancellationToken ct)
    {
        var (data, _) = await ReadBytesAsync(uri, headers, 4096, ct).ConfigureAwait(false);
        if (data.Length == 16) return data;
        try
        {
            var decoded = Convert.FromBase64String(Encoding.UTF8.GetString(data).Trim());
            if (decoded.Length == 16) return decoded;
        }
        catch (FormatException) { }
        throw new InvalidDataException("AES-128 密钥必须为 16 字节，或编码后得到 16 字节；未将密钥写入日志。");
    }

    private async Task<(byte[] Bytes, Uri Final)> ReadBytesAsync(Uri uri,
        Func<Uri, CancellationToken, Task<IReadOnlyDictionary<string, string>>> headers, long limit, CancellationToken ct)
    {
        byte[]? bytes = null;
        var final = await RetryAsync(uri, null, headers, async (response, token) =>
        {
            using var memory = new MemoryStream();
            await CopyCheckedAsync(response, memory, limit, token).ConfigureAwait(false);
            bytes = memory.ToArray();
        }, ct).ConfigureAwait(false);
        return (bytes!, final);
    }

    private Task<Uri> DownloadFileAsync(Uri uri, HlsRange? range, string file,
        Func<Uri, CancellationToken, Task<IReadOnlyDictionary<string, string>>> headers, CancellationToken ct) =>
        RetryAsync(uri, range, headers, async (response, token) =>
        {
            await using var output = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true);
            await CopyCheckedAsync(response, output, range?.Length ?? 512L * 1024 * 1024, token).ConfigureAwait(false);
            if (range is not null && output.Length != range.Length) throw new IOException("BYTERANGE 响应正文长度不完整。");
        }, ct);

    private async Task<Uri> RetryAsync(Uri uri, HlsRange? range,
        Func<Uri, CancellationToken, Task<IReadOnlyDictionary<string, string>>> headers,
        Func<HttpResponseMessage, CancellationToken, Task> consume, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            var delay = TimeSpan.FromMilliseconds(400 * (1 << attempt));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            try
            {
                var current = uri;
                for (int redirect = 0; redirect < 8; redirect++)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, current);
                    foreach (var header in await headers(current, timeout.Token).ConfigureAwait(false))
                        request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                    if (range is not null) request.Headers.Range = new RangeHeaderValue(range.Offset, checked(range.Offset + range.Length - 1));
                    using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                    var code = (int)response.StatusCode;
                    if (code is 301 or 302 or 303 or 307 or 308)
                    {
                        current = new Uri(current, response.Headers.Location ?? throw new InvalidDataException("重定向缺少地址。"));
                        if (current.Scheme is not ("http" or "https")) throw new InvalidDataException("不允许的下载重定向协议。");
                        continue;
                    }
                    if (code is 408 or 429 || code >= 500)
                    {
                        var retry = response.Headers.RetryAfter;
                        delay = retry?.Delta ?? (retry?.Date is { } date ? date - DateTimeOffset.UtcNow : delay);
                        throw new HttpRequestException($"HTTP {code}，服务器暂时无法提供分片。", null, response.StatusCode);
                    }
                    if (!response.IsSuccessStatusCode) throw new InvalidDataException($"HTTP {code}（{current.Host}），请确认登录会话和链接是否仍有效。");
                    if (range is not null)
                    {
                        var actual = response.Content.Headers.ContentRange;
                        if (response.StatusCode != HttpStatusCode.PartialContent || actual?.From != range.Offset
                            || actual.To != range.Offset + range.Length - 1)
                            throw new InvalidDataException("服务器未正确响应 BYTERANGE，拒绝将完整文件当作分片重复合并。");
                    }
                    await consume(response, timeout.Token).ConfigureAwait(false);
                    return current;
                }
                throw new InvalidDataException("下载重定向次数过多。");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
            {
                if (attempt >= 3) throw new IOException($"下载在 4 次尝试后仍失败（{uri.Host}）：{ex.Message}", ex);
                _logger.Warning("HLS 网络/正文读取失败，第 {Attempt} 次重试（主机 {Host}）", attempt + 1, uri.Host);
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(delay.TotalMilliseconds, 100, 30000)), ct).ConfigureAwait(false);
            }
        }
    }

    private static async Task CopyCheckedAsync(HttpResponseMessage response, Stream target, long limit, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[65536];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > limit) throw new InvalidDataException("响应超过预期大小限制。");
            await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
        if (total == 0 || response.Content.Headers.ContentLength is { } expected && total != expected)
            throw new IOException("响应正文为空或提前中断。");
    }

    private static async Task DecryptAsync(string raw, string output, byte[] key, byte[] iv, CancellationToken ct)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        using var decryptor = aes.CreateDecryptor();
        await using var source = File.OpenRead(raw);
        await using var crypto = new CryptoStream(source, decryptor, CryptoStreamMode.Read);
        await using var destination = File.Create(output);
        await crypto.CopyToAsync(destination, ct).ConfigureAwait(false);
    }
    private static string PartPath(string root, int track, int order) => Path.Combine(root, $"t{track}_{order:D7}.bin");
    private static string LocalPlaylist(HlsPlaylist playlist, int track)
    {
        var output = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-TARGETDURATION:");
        output.Append(Math.Max(1, (int)Math.Ceiling(playlist.Parts.Max(p => p.Duration)))).Append('\n');
        for (int i = 0; i < playlist.Parts.Count; i++)
        {
            var part = playlist.Parts[i];
            if (part.Discontinuity) output.Append("#EXT-X-DISCONTINUITY\n");
            var file = Path.GetFileName(PartPath("", track, i));
            if (part.IsMap) output.Append("#EXT-X-MAP:URI=\"").Append(file).Append("\"\n");
            else output.Append("#EXTINF:").Append(Math.Max(.001, part.Duration).ToString("0.######", CultureInfo.InvariantCulture))
                .Append(",\n").Append(file).Append('\n');
        }
        return output.Append("#EXT-X-ENDLIST\n").ToString();
    }
    private static async Task RemuxAsync(string ffmpeg, string directory, string output, int tracks, CancellationToken ct)
    {
        using var process = new Process { StartInfo = new ProcessStartInfo(ffmpeg)
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
            WorkingDirectory = directory, StandardErrorEncoding = Encoding.UTF8 } };
        var args = process.StartInfo.ArgumentList;
        foreach (var arg in new[] { "-nostdin", "-hide_banner", "-loglevel", "error" }) args.Add(arg);
        for (int i = 0; i < tracks; i++)
            foreach (var arg in new[] { "-protocol_whitelist", "file,crypto,data", "-allowed_extensions", "ALL", "-i", Path.Combine(directory, $"track{i}.m3u8") }) args.Add(arg);
        if (tracks > 1) foreach (var arg in new[] { "-map", "0:v:0", "-map", "1:a:0" }) args.Add(arg);
        foreach (var arg in new[] { "-c", "copy", "-movflags", "+faststart", "-y", output }) args.Add(arg);
        process.Start();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        using var registration = timeout.Token.Register(() => LlamaCppLocator.Kill(process));
        var error = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        var diagnostic = await error.ConfigureAwait(false);
        await stdout.ConfigureAwait(false);
        if (process.ExitCode != 0) throw new InvalidOperationException("FFmpeg 重封装失败：" + diagnostic[..Math.Min(2000, diagnostic.Length)]);
    }
    /// <inheritdoc/>
    public void Dispose() => _http.Dispose();
}
