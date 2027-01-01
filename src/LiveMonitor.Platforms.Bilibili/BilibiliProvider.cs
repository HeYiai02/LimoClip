using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using LiveMonitor.Core.Enums;
using LiveMonitor.Core.Interfaces;
using LiveMonitor.Core.Models;

namespace LiveMonitor.Platforms;

/// <summary>
/// B 站直播。V0.1 只做 HTTP-FLV/HLS 状态查询与单路当前画质；
/// 需要更高画质或切换档位时，调用方传 cookie 并显式调用 <see cref="GetStreamAsync"/>。
/// </summary>
public sealed class BilibiliProvider : IPlatformProvider
{
    private const int DefaultQn = 10000;

    private readonly HttpClient _http;
    private readonly string _apiBase;
    private readonly string _liveBase;

    public BilibiliProvider()
        : this(null)
    {
    }

    public BilibiliProvider(HttpClient? httpClient)
    {
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        _apiBase = PlatformDefaults.BilibiliApiBase;
        _liveBase = PlatformDefaults.BilibiliLiveBase;
    }

    public PlatformType Platform => PlatformType.Bilibili;

    public bool CanHandle(string roomUrl)
    {
        if (string.IsNullOrWhiteSpace(roomUrl))
        {
            return false;
        }

        var value = roomUrl.Trim();
        if (BilibiliProviderParsing.IsNumericId(value))
        {
            return true;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        var host = uri.Host.ToLowerInvariant();
        if (BilibiliProviderParsing.IsShortLinkHost(host))
        {
            return true;
        }

        if (host == "live.bilibili.com")
        {
            return true;
        }

        return (host == "www.bilibili.com" || host == "bilibili.com")
            && uri.AbsolutePath.StartsWith("/blackboard/live", StringComparison.OrdinalIgnoreCase);
    }

    public string ExtractRoomId(string roomUrl)
    {
        if (string.IsNullOrWhiteSpace(roomUrl))
        {
            throw new ArgumentException("房间链接不能为空。", nameof(roomUrl));
        }

        var value = roomUrl.Trim();
        if (BilibiliProviderParsing.IsNumericId(value))
        {
            return BilibiliProviderParsing.NormalizeNumeric(value, nameof(roomUrl));
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            throw new ArgumentException($"无法识别的 B 站直播间链接：{roomUrl}", nameof(roomUrl));
        }

        if (IsShortLink(uri))
        {
            var resolved = ResolveShortLink(uri);
            if (string.IsNullOrWhiteSpace(resolved)
                || !Uri.TryCreate(resolved, UriKind.Absolute, out var resolvedUri)
                || IsShortLink(resolvedUri))
            {
                throw new ArgumentException($"无法解析 B 站短链：{roomUrl}", nameof(roomUrl));
            }

            return ExtractRoomId(resolved);
        }

        var parsed = BilibiliProviderParsing.ParseRoomId(uri);
        if (parsed is not null)
        {
            return parsed;
        }

        throw new ArgumentException($"无法从链接中识别 B 站直播间：{roomUrl}", nameof(roomUrl));
    }

    public async Task<RoomStatus> GetRoomStatusAsync(
        string roomId,
        string? cookie = null,
        CancellationToken ct = default)
    {
        var candidate = ExtractRoomId(roomId);
        var normalizedCookie = PlatformDefaults.NormalizeCookie(cookie);
        if (normalizedCookie is null)
        {
            return await GetRoomStatusCoreAsync(candidate, cookie: null, ct).ConfigureAwait(false);
        }

        try
        {
            return await GetRoomStatusCoreAsync(candidate, normalizedCookie, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && (ex is HttpRequestException or InvalidOperationException))
        {
            try
            {
                return await GetRoomStatusCoreAsync(candidate, cookie: null, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                throw ex;
            }
        }
    }

    private async Task<RoomStatus> GetRoomStatusCoreAsync(
        string candidate,
        string? cookie,
        CancellationToken ct)
    {
        using var roomDocument = await GetJsonAsync(
            $"{_apiBase}/room/v1/Room/get_info?room_id={Uri.EscapeDataString(candidate)}",
            cookie,
            ct).ConfigureAwait(false);

        EnsureCode(roomDocument.RootElement, "B 站房间信息");
        if (!roomDocument.RootElement.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("B 站房间信息缺少 data 字段。");
        }

        var canonicalRoomId = JsonRead.String(data, "room_id");
        if (string.IsNullOrWhiteSpace(canonicalRoomId))
        {
            canonicalRoomId = candidate;
        }

        var title = JsonRead.String(data, "title") ?? string.Empty;
        var liveStatus = JsonRead.Int(data, "live_status");
        var anchorName = await GetAnchorNameAsync(canonicalRoomId, cookie, ct).ConfigureAwait(false)
            ?? $"Bilibili_{canonicalRoomId}";

        if (liveStatus == 0)
        {
            return RoomStatus.Offline(canonicalRoomId, Platform, title, anchorName);
        }

        var quality = await GetStreamCoreAsync(canonicalRoomId, DefaultQn, cookie, ct).ConfigureAwait(false);
        if (quality is null)
        {
            throw new InvalidOperationException("B 站直播接口未返回可播放的流地址。");
        }

        return new RoomStatus(
            canonicalRoomId,
            Platform,
            title,
            anchorName,
            true,
            new[] { quality });
    }

    /// <summary>
    /// 按 qn 拉取一档流。B 站游客态通常会把 qn 压到 250；传 cookie 才可能拿到 10000。
    /// 返回的 Id 为接口实际给出的 current_qn，不一定是请求值。
    /// </summary>
    public async Task<StreamQuality?> GetStreamAsync(
        string roomId,
        string? qualityId = null,
        string? cookie = null,
        CancellationToken ct = default)
    {
        var canonicalRoomId = ExtractRoomId(roomId);
        var normalizedCookie = PlatformDefaults.NormalizeCookie(cookie);
        var requestedQn = int.TryParse(qualityId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed > 0
            ? parsed
            : DefaultQn;

        if (normalizedCookie is null)
        {
            return await GetStreamCoreAsync(canonicalRoomId, requestedQn, cookie: null, ct).ConfigureAwait(false);
        }

        try
        {
            return await GetStreamCoreAsync(canonicalRoomId, requestedQn, normalizedCookie, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && (ex is HttpRequestException or InvalidOperationException))
        {
            try
            {
                return await GetStreamCoreAsync(canonicalRoomId, requestedQn, cookie: null, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                throw ex;
            }
        }
    }

    private async Task<StreamQuality?> GetStreamCoreAsync(
        string canonicalRoomId,
        int requestedQn,
        string? cookie,
        CancellationToken ct)
    {
        var url = $"{_apiBase}/xlive/web-room/v2/index/getRoomPlayInfo"
            + $"?room_id={Uri.EscapeDataString(canonicalRoomId)}"
            + "&protocol=0,1&format=0,1,2&codec=0,1"
            + $"&qn={requestedQn}"
            + "&platform=web&ptype=8&dolby=5&panorama=1";

        using var document = await GetJsonAsync(url, cookie, ct).ConfigureAwait(false);
        EnsureCode(document.RootElement, "B 站播放信息");
        return ParseQuality(document.RootElement, canonicalRoomId, cookie, requestedQn);
    }

    private async Task<JsonDocument> GetJsonAsync(string url, string? cookie, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", PlatformDefaults.UserAgent);
        request.Headers.TryAddWithoutValidation("Referer", _liveBase + "/");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        if (!string.IsNullOrWhiteSpace(cookie))
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"B 站接口 HTTP {(int)response.StatusCode}：{PlatformDefaults.TrimForError(body)}",
                inner: null,
                response.StatusCode);
        }

        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"B 站接口返回了无法解析的 JSON：{PlatformDefaults.TrimForError(body)}", ex);
        }
    }

    private async Task<string?> GetAnchorNameAsync(string roomId, string? cookie, CancellationToken ct)
    {
        try
        {
            using var document = await GetJsonAsync(
                $"{_apiBase}/live_user/v1/UserInfo/get_anchor_in_room?roomid={Uri.EscapeDataString(roomId)}",
                cookie,
                ct).ConfigureAwait(false);

            if (JsonRead.Int(document.RootElement, "code") != 0)
            {
                return null;
            }

            if (!document.RootElement.TryGetProperty("data", out var data)
                || !data.TryGetProperty("info", out var info))
            {
                return null;
            }

            return JsonRead.String(info, "uname");
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static void EnsureCode(JsonElement root, string operation)
    {
        var code = JsonRead.Int(root, "code");
        if (code == 0)
        {
            return;
        }

        var message = JsonRead.String(root, "message") ?? string.Empty;
        throw new InvalidOperationException($"{operation}失败：code={code} {message}".Trim());
    }

    private static StreamQuality? ParseQuality(
        JsonElement root,
        string roomId,
        string? cookie,
        int requestedQn)
    {
        if (!root.TryGetProperty("data", out var data)
            || !data.TryGetProperty("playurl_info", out var playurlInfo)
            || playurlInfo.ValueKind != JsonValueKind.Object
            || !playurlInfo.TryGetProperty("playurl", out var playurl))
        {
            return null;
        }

        var descriptions = BilibiliProviderParsing.ParseDescriptions(playurl);
        BilibiliProviderParsing.Candidate? best = null;

        if (playurl.TryGetProperty("stream", out var streams) && streams.ValueKind == JsonValueKind.Array)
        {
            foreach (var stream in streams.EnumerateArray())
            {
                var protocol = JsonRead.String(stream, "protocol_name") ?? string.Empty;
                var protocolRank = protocol switch
                {
                    "http_stream" => 3,
                    "http_hls" => 2,
                    _ => 0
                };
                if (protocolRank == 0
                    || !stream.TryGetProperty("format", out var formats)
                    || formats.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var format in formats.EnumerateArray())
                {
                    var formatName = JsonRead.String(format, "format_name") ?? string.Empty;
                    var formatRank = formatName switch
                    {
                        "flv" => 3,
                        "ts" => 2,
                        "fmp4" => 1,
                        _ => 0
                    };
                    if (formatRank == 0
                        || !format.TryGetProperty("codec", out var codecs)
                        || codecs.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (var codec in codecs.EnumerateArray())
                    {
                        var codecName = JsonRead.String(codec, "codec_name") ?? string.Empty;
                        var codecRank = codecName switch
                        {
                            "avc" => 2,
                            "hevc" => 1,
                            _ => 0
                        };
                        if (codecRank == 0
                            || !codec.TryGetProperty("url_info", out var urlInfoList)
                            || urlInfoList.ValueKind != JsonValueKind.Array
                            || urlInfoList.GetArrayLength() == 0)
                        {
                            continue;
                        }

                        var urlInfo = urlInfoList[0];
                        var host = JsonRead.String(urlInfo, "host");
                        var extra = JsonRead.String(urlInfo, "extra");
                        var directUrl = JsonRead.String(urlInfo, "url");
                        var baseUrl = JsonRead.String(codec, "base_url");
                        if (string.IsNullOrWhiteSpace(directUrl)
                            && (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(baseUrl)))
                        {
                            continue;
                        }

                        var qn = JsonRead.Int(codec, "current_qn", requestedQn);
                        if (qn <= 0)
                        {
                            qn = requestedQn;
                        }

                        var rank = (protocolRank * 100) + (formatRank * 10) + codecRank;
                        if (best is null || rank > best.Rank)
                        {
                            best = new BilibiliProviderParsing.Candidate(rank, qn, host, baseUrl, extra, directUrl);
                        }
                    }
                }
            }
        }

        if (best is null)
        {
            return null;
        }

        var streamUrl = BilibiliProviderParsing.BuildStreamUrl(best);
        if (streamUrl is null)
        {
            return null;
        }

        descriptions.TryGetValue(best.Qn, out var description);
        var height = BilibiliProviderParsing.ParseHeight(description?.Brief, best.Qn);
        var highFrameRate = description?.Detail?.Contains("高帧率", StringComparison.Ordinal) == true
            || description?.Detail?.Contains("60", StringComparison.Ordinal) == true;
        var fps = highFrameRate ? 60 : 30;
        var displayName = string.IsNullOrWhiteSpace(description?.Brief)
            ? (height > 0 ? $"{height}P" : $"QN {best.Qn}")
            : description!.Brief!;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["User-Agent"] = PlatformDefaults.UserAgent,
            ["Referer"] = $"{PlatformDefaults.BilibiliLiveBase}/{roomId}",
            ["Accept"] = "*/*"
        };
        if (!string.IsNullOrWhiteSpace(cookie))
        {
            headers["Cookie"] = cookie;
        }

        return new StreamQuality(
            best.Qn.ToString(CultureInfo.InvariantCulture),
            displayName,
            height,
            fps,
            streamUrl,
            headers);
    }

    private static bool IsShortLink(Uri uri) => BilibiliProviderParsing.IsShortLinkHost(uri.Host.ToLowerInvariant());

    private string? ResolveShortLink(Uri uri)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var response = _http
                .GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .GetAwaiter()
                .GetResult();
            return response.RequestMessage?.RequestUri?.ToString();
        }
        catch (Exception)
        {
            return null;
        }
    }

}
