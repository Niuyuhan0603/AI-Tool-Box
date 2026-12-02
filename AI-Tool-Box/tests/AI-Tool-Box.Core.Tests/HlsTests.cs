using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using AI_Tool_Box.Services;
using Serilog;
using Xunit;

namespace AI_Tool_Box.Core.Tests;

public sealed class HlsTests
{
    [Fact]
    public void ParserKeepsEachKeyStateSequenceRangeAndQuotedAttributes()
    {
        var playlist = HlsPlaylistParser.Parse("""
            #EXTM3U
            #EXT-X-MEDIA-SEQUENCE:42
            #EXT-X-KEY:METHOD=AES-128,URI="key?k=a,b=c"
            #EXTINF:2,
            a.ts
            #EXT-X-KEY:METHOD=NONE
            #EXT-X-BYTERANGE:12@10
            b.ts
            #EXT-X-BYTERANGE:4
            b.ts
            #EXT-X-ENDLIST
            """, new Uri("https://example.com/folder/index.m3u8"));
        Assert.Equal(42, playlist.Parts[0].Sequence);
        Assert.Equal("https://example.com/folder/key?k=a,b=c", playlist.Parts[0].Key!.Uri.AbsoluteUri);
        Assert.Null(playlist.Parts[1].Key);
        Assert.Equal(new HlsRange(22, 4), playlist.Parts[2].Range);
        Assert.Equal(42, HlsPlaylistParser.SequenceIV(42)[15]);
    }

    [Theory]
    [InlineData("#EXT-X-KEY:METHOD=SAMPLE-AES,URI=\"key\"")]
    [InlineData("#EXT-X-KEY:METHOD=AES-128,KEYFORMAT=\"com.apple.streamingkeydelivery\",URI=\"key\"")]
    public void ParserRejectsUnsupportedEncryption(string key) => Assert.Throws<NotSupportedException>(() =>
        HlsPlaylistParser.Parse("#EXTM3U\n" + key + "\na.ts", new Uri("https://example.com/index.m3u8")));

    [Fact]
    public async Task DownloadsRedirectedEncryptedRotatingAndRangeSegmentsWithBodyRetry()
    {
        await using var server = new Fixture();
        var key1 = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
        var key2 = Enumerable.Range(16, 16).Select(i => (byte)i).ToArray();
        var a = Encoding.UTF8.GetBytes("第一段视频"); var b = Encoding.UTF8.GetBytes("第二段视频");
        var c = Encoding.UTF8.GetBytes("CLEAR");
        server.Files["/media/key1"] = key1; server.Files["/media/key2"] = key2;
        server.Files["/media/a"] = Encrypt(a, key1, HlsPlaylistParser.SequenceIV(7));
        server.Files["/media/b"] = Encrypt(b, key2, HlsPlaylistParser.SequenceIV(8));
        server.Files["/media/range"] = Encoding.UTF8.GetBytes("xxxCLEARyyy");
        server.Files["/media/index.m3u8"] = Encoding.UTF8.GetBytes("""
            #EXTM3U
            #EXT-X-MEDIA-SEQUENCE:7
            #EXT-X-KEY:METHOD=AES-128,URI="key1"
            #EXTINF:2,
            a
            #EXT-X-KEY:METHOD=AES-128,URI="key2"
            #EXTINF:2,
            b
            #EXT-X-KEY:METHOD=NONE
            #EXTINF:2,
            #EXT-X-BYTERANGE:5@3
            range
            #EXT-X-ENDLIST
            """);
        server.TruncateOnce = "/media/a";
        server.ThrottleOnce = "/media/b";
        var directory = Path.Combine(Path.GetTempPath(), "aitb-hls-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var downloader = new HlsDownloadService(new LoggerConfiguration().CreateLogger(), new FfmpegLocator());
            var result = await downloader.DownloadAsync(new Uri(server.BaseUri, "redirect"), Path.Combine(directory, "video"), 3,
                (_, _) => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["X-Test-Session"] = "ok" }));
            Assert.Equal(a.Concat(b).Concat(c), await File.ReadAllBytesAsync(result.Path));
            Assert.False(result.LiveSnapshot);
            Assert.True(server.Counts["/media/a"] >= 2);
            Assert.True(server.Counts["/media/b"] >= 2);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task FailedOrCancelledDownloadDoesNotPublishPartialOutput()
    {
        await using var server = new Fixture();
        server.Files["/broken.m3u8"] = Encoding.UTF8.GetBytes("#EXTM3U\n#EXTINF:2,\nmissing.ts\n#EXT-X-ENDLIST\n");
        var dir = Path.Combine(Path.GetTempPath(), "aitb-hls-test-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        try
        {
            using var downloader = new HlsDownloadService(new LoggerConfiguration().CreateLogger(), new FfmpegLocator());
            await Assert.ThrowsAnyAsync<Exception>(() => downloader.DownloadAsync(new Uri(server.BaseUri, "broken.m3u8"), Path.Combine(dir, "bad"), 2,
                (_, _) => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["X-Test-Session"] = "ok" })));
            Assert.Empty(Directory.GetFileSystemEntries(dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static byte[] Encrypt(byte[] input, byte[] key, byte[] iv)
    { using var aes = Aes.Create(); aes.Key = key; aes.IV = iv; using var encryptor = aes.CreateEncryptor(); return encryptor.TransformFinalBlock(input, 0, input.Length); }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        internal Uri BaseUri { get; }
        internal ConcurrentDictionary<string, byte[]> Files { get; } = new();
        internal ConcurrentDictionary<string, int> Counts { get; } = new();
        internal string? TruncateOnce { get; set; }
        internal string? ThrottleOnce { get; set; }
        internal Fixture()
        {
            var port = new TcpListener(IPAddress.Loopback, 0); port.Start(); var number = ((IPEndPoint)port.LocalEndpoint).Port; port.Stop();
            BaseUri = new Uri($"http://127.0.0.1:{number}/");
            _listener.Prefixes.Add(BaseUri.AbsoluteUri); _listener.Start(); _loop = Loop();
        }
        private async Task Loop()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync().WaitAsync(_cts.Token); }
                catch (Exception) when (_cts.IsCancellationRequested) { break; }
                _ = Handle(context);
            }
        }
        private async Task Handle(HttpListenerContext context)
        {
            try
            {
                var path = context.Request.Url!.AbsolutePath;
                var count = Counts.AddOrUpdate(path, 1, (_, v) => v + 1);
                if (context.Request.Headers["X-Test-Session"] != "ok") { context.Response.StatusCode = 403; return; }
                if (path == "/redirect") { context.Response.StatusCode = 302; context.Response.RedirectLocation = "/media/index.m3u8"; return; }
                if (path == ThrottleOnce && count == 1) { context.Response.StatusCode = 429; context.Response.Headers["Retry-After"] = "0"; return; }
                if (!Files.TryGetValue(path, out var data)) { context.Response.StatusCode = 404; return; }
                int offset = 0, length = data.Length;
                if (context.Request.Headers["Range"] is { } range)
                {
                    var pieces = range[6..].Split('-'); offset = int.Parse(pieces[0]); length = int.Parse(pieces[1]) - offset + 1;
                    context.Response.StatusCode = 206;
                    context.Response.Headers["Content-Range"] = $"bytes {offset}-{offset + length - 1}/{data.Length}";
                }
                context.Response.ContentLength64 = length;
                if (path == TruncateOnce && count == 1)
                { await context.Response.OutputStream.WriteAsync(data.AsMemory(offset, Math.Max(1, length / 2))); context.Response.Abort(); return; }
                await context.Response.OutputStream.WriteAsync(data.AsMemory(offset, length));
            }
            catch (Exception) { }
            finally { try { context.Response.Close(); } catch (Exception) { } }
        }
        public async ValueTask DisposeAsync() { _cts.Cancel(); _listener.Close(); await _loop; _cts.Dispose(); }
    }
}
