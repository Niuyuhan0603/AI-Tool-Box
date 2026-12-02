using System.Buffers.Binary;
using System.Globalization;
using System.Text.RegularExpressions;

namespace AI_Tool_Box.Services;

/// <summary>HLS Range（闭区间起点与字节数）。</summary>
public sealed record HlsRange(long Offset, long Length);
/// <summary>声明位置对应的不可变密钥状态。</summary>
public sealed record HlsKey(Uri Uri, byte[]? IV);
/// <summary>下载单元；序号不包含初始化段，密钥状态不与后续分片共享修改。</summary>
public sealed record HlsPart(Uri Uri, long Sequence, HlsKey? Key, HlsRange? Range, bool IsMap,
    double Duration, bool Discontinuity = false);
/// <summary>主清单中的一个变体及其音轨组。</summary>
public sealed record HlsVariant(Uri Uri, long Bandwidth, string? AudioGroup);
/// <summary>外部音轨。</summary>
public sealed record HlsAudio(string Group, Uri Uri, bool Default);
/// <summary>解析结果；点播与直播快照区分呈现。</summary>
public sealed class HlsPlaylist
{
    /// <summary>媒体单元，保留清单顺序。</summary>
    public List<HlsPart> Parts { get; } = new();
    /// <summary>主清单变体。</summary>
    public List<HlsVariant> Variants { get; } = new();
    /// <summary>外部音轨。</summary>
    public List<HlsAudio> Audio { get; } = new();
    /// <summary>是否已结束的点播。</summary>
    public bool EndList { get; internal set; }
}

/// <summary>无网络依赖的 HLS 状态机；只支持合法的 identity/AES-128，不处理 DRM。</summary>
public static class HlsPlaylistParser
{
    /// <summary>解析属性，允许引号内出现逗号、等号与 URL 查询参数。</summary>
    public static Dictionary<string, string> Attributes(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in Regex.Matches(text, "(?:^|,)\\s*([A-Za-z0-9-]+)=(?:\"([^\"]*)\"|([^,]*))"))
            result[match.Groups[1].Value] = match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value.Trim();
        return result;
    }

    /// <summary>读取一份 master 或 media 清单。</summary>
    public static HlsPlaylist Parse(string text, Uri baseUri)
    {
        if (!text.TrimStart('﻿', ' ', '\r', '\n', '\t').StartsWith("#EXTM3U", StringComparison.Ordinal))
            throw new InvalidDataException("响应不是 M3U8 清单（可能是登录页或错误页）。");
        var playlist = new HlsPlaylist();
        HlsKey? key = null;
        HlsRange? range = null;
        string? pendingRange = null;
        Dictionary<string, string>? variant = null;
        long sequence = 0;
        double duration = 0;
        bool discontinuity = false;
        Uri? previousRangeUri = null;
        long? previousRangeEnd = null;
        Uri? previousMapUri = null;
        long? previousMapEnd = null;
        foreach (var line in text.TrimStart('﻿').Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = line.IndexOf(':');
            var tag = colon < 0 ? line : line[..colon];
            var value = colon < 0 ? "" : line[(colon + 1)..];
            switch (tag)
            {
                case "#EXT-X-ENDLIST": playlist.EndList = true; break;
                case "#EXT-X-MEDIA-SEQUENCE": sequence = long.Parse(value, CultureInfo.InvariantCulture);
                    if (sequence < 0) throw new InvalidDataException("媒体序号不能为负数。"); break;
                case "#EXT-X-DISCONTINUITY": discontinuity = true; break;
                case "#EXT-X-GAP": throw new NotSupportedException("清单含 EXT-X-GAP 缺失分片，无法保证完整下载。");
                case "#EXT-X-STREAM-INF": variant = Attributes(value); break;
                case "#EXT-X-MEDIA":
                {
                    var a = Attributes(value);
                    if (a.GetValueOrDefault("TYPE") == "AUDIO" && a.TryGetValue("URI", out var audio))
                        playlist.Audio.Add(new HlsAudio(a.GetValueOrDefault("GROUP-ID") ?? "", Resolve(baseUri, audio),
                            a.GetValueOrDefault("DEFAULT") == "YES"));
                    break;
                }
                case "#EXT-X-KEY":
                {
                    var a = Attributes(value);
                    var method = a.GetValueOrDefault("METHOD");
                    if (method == "NONE") { key = null; break; }
                    if (method != "AES-128" || a.GetValueOrDefault("KEYFORMAT", "identity") != "identity")
                        throw new NotSupportedException($"不支持的 HLS 加密方式 {method}/{a.GetValueOrDefault("KEYFORMAT", "identity")}；不能按普通 AES 或明文下载。");
                    if (!a.TryGetValue("URI", out var uri)) throw new InvalidDataException("AES-128 声明缺少 KEY URI。");
                    byte[]? iv = null;
                    if (a.TryGetValue("IV", out var hex))
                    {
                        if (!hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || hex.Length > 34 || hex.Length <= 2)
                            throw new InvalidDataException("AES IV 必须是最多 128 位的十六进制数。");
                        iv = Convert.FromHexString(hex[2..].PadLeft(32, '0'));
                    }
                    key = new HlsKey(Resolve(baseUri, uri), iv);
                    break;
                }
                case "#EXT-X-BYTERANGE": pendingRange = value; break;
                case "#EXT-X-MAP":
                {
                    var a = Attributes(value);
                    if (!a.TryGetValue("URI", out var uri)) throw new InvalidDataException("初始化段缺少 URI。");
                    var mapUri = Resolve(baseUri, uri);
                    var mapRange = a.TryGetValue("BYTERANGE", out var raw)
                        ? ParseRange(raw, mapUri == previousMapUri ? previousMapEnd : null) : null;
                    previousMapUri = mapUri;
                    previousMapEnd = mapRange is null ? null : checked(mapRange.Offset + mapRange.Length);
                    if (key is { IV: null }) throw new InvalidDataException("AES-128 初始化段必须显式提供 IV。");
                    playlist.Parts.Add(new HlsPart(mapUri, sequence, key, mapRange, true, 0, discontinuity));
                    discontinuity = false;
                    break;
                }
                case "#EXTINF":
                    duration = double.Parse(value.Split(',')[0], CultureInfo.InvariantCulture);
                    if (!double.IsFinite(duration) || duration < 0) throw new InvalidDataException("非法分片时长。");
                    break;
                default:
                    if (line.StartsWith('#')) break;
                    var segmentUri = Resolve(baseUri, line);
                    if (variant is not null)
                    {
                        long.TryParse(variant.GetValueOrDefault("BANDWIDTH"), out var bandwidth);
                        playlist.Variants.Add(new HlsVariant(segmentUri, bandwidth, variant.GetValueOrDefault("AUDIO")));
                        variant = null;
                        break;
                    }
                    range = pendingRange is null ? null : ParseRange(pendingRange,
                        segmentUri == previousRangeUri ? previousRangeEnd : null);
                    previousRangeUri = segmentUri;
                    previousRangeEnd = range is null ? null : checked(range.Offset + range.Length);
                    playlist.Parts.Add(new HlsPart(segmentUri, sequence, key, range, false, duration, discontinuity));
                    sequence = checked(sequence + 1);
                    pendingRange = null;
                    duration = 0;
                    discontinuity = false;
                    break;
            }
        }
        if (variant is not null || pendingRange is not null) throw new InvalidDataException("M3U8 清单在分片 URI 前被截断。");
        return playlist;
    }

    /// <summary>无显式 IV 时，媒体序号以 128 位大端编码。</summary>
    public static byte[] SequenceIV(long sequence)
    {
        if (sequence < 0) throw new ArgumentOutOfRangeException(nameof(sequence));
        var iv = new byte[16];
        BinaryPrimitives.WriteInt64BigEndian(iv.AsSpan(8), sequence);
        return iv;
    }

    private static HlsRange ParseRange(string raw, long? previousEnd)
    {
        var pieces = raw.Split('@');
        if (pieces.Length > 2 || !long.TryParse(pieces[0], NumberStyles.None, CultureInfo.InvariantCulture, out var length) || length <= 0)
            throw new InvalidDataException("无效的 BYTERANGE 长度。");
        var offset = pieces.Length == 2 ? long.Parse(pieces[1], NumberStyles.None, CultureInfo.InvariantCulture)
            : previousEnd ?? throw new InvalidDataException("隐式 BYTERANGE 没有同 URI 的前一段偏移。");
        _ = checked(offset + length);
        return new HlsRange(offset, length);
    }
    private static Uri Resolve(Uri baseUri, string value)
    {
        var uri = new Uri(baseUri, value);
        if (uri.Scheme is not ("http" or "https")) throw new NotSupportedException("下载清单仅允许 HTTP/HTTPS 资源。");
        return uri;
    }
}
