using System.Net;
using System.Text.Json;
using LiveMonitor.Core.Enums;
using LiveMonitor.Core.Models;

namespace LiveMonitor.Plugins.Douyin;

/// <summary>抖音直播间信息快照（web_rid 为用户输入，room_id 为服务端真实房间号）。</summary>
public sealed record DouyinRoomSnapshot(
    string WebRid,
    string RoomId,
    string Title,
    string Nick,
    long OwnerUid,
    long UserCount,
    bool IsLive,
    string Ttwid,
    IReadOnlyList<StreamQuality> Qualities);

/// <summary>
/// 抖音网页版接口客户端：首页取 ttwid → webcast/room/web/enter 获取直播间状态与 FLV/HLS 拉流地址。
/// 只使用公开的网页接口，不携带登录 Cookie（匿名可用）；风控失败时返回可操作的中文错误。
/// </summary>
public sealed class DouyinApiClient : IDisposable
{
    internal const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    public const string HomeUrl = "https://live.douyin.com/";
    public const string EnterEndpoint = "https://live.douyin.com/webcast/room/web/enter/";

    private static readonly (string Key, string DisplayName, int Height)[] ResolutionMap =
    {
        ("FULL_HD1", "原画", 1080),
        ("HD1", "高清", 720),
        ("SD1", "标清", 480),
        ("SD2", "流畅", 360),
    };

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private string? _ttwid;

    public DouyinApiClient() : this((HttpClient?)null)
    {
    }

    public DouyinApiClient(HttpClient? httpClient)
    {
        if (httpClient is null)
        {
            _httpClient = new HttpClient(CreateDefaultHttpHandler()) { Timeout = TimeSpan.FromSeconds(20) };
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
    }

    internal static SocketsHttpHandler CreateDefaultHttpHandler() => new()
    {
        AutomaticDecompression = DecompressionMethods.All,
        AllowAutoRedirect = true,
        // 禁用隐式 CookieContainer：所有请求均通过显式 Cookie 请求头传入 ttwid 与登录态，
        // 防止失败请求写入的旧 Set-Cookie ttwid 干扰过期 Cookie 回退时的匿名 ttwid 刷新。
        UseCookies = false,
    };

    /// <summary>获取网页匿名 ttwid（抖音接口必需），带进程内缓存。</summary>
    public async Task<string> GetTtwidAsync(CancellationToken ct = default)
    {
        if (!string.IsNullOrEmpty(_ttwid)) return _ttwid;
        return await RefreshTtwidAsync(ct).ConfigureAwait(false);
    }

    /// <summary>强制从首页重新拉取新的匿名 ttwid（登录 Cookie 失效回退匿名时使用）。</summary>
    private async Task<string> RefreshTtwidAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, HomeUrl);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
        using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var ttwid = ParseTtwid(response);
        if (string.IsNullOrEmpty(ttwid))
            throw new InvalidOperationException("抖音首页未返回 ttwid，可能被风控拦截，请稍后重试或先在内置浏览器打开一次抖音直播页面。");

        _ttwid = ttwid;
        return ttwid;
    }

    /// <summary>查询直播间状态与清晰度列表。</summary>
    public Task<DouyinRoomSnapshot> GetRoomAsync(string roomIdOrLink, CancellationToken ct = default)
        => GetRoomAsync(roomIdOrLink, cookie: null, ct);

    /// <summary>
    /// 查询直播间状态与清晰度列表；<paramref name="cookie"/> 为该平台登录 Cookie。
    /// 抖音匿名态只能拿到部分清晰度且更容易触发风控，登录态下会把用户 Cookie 与匿名 ttwid 合并后一起发送；
    /// 若登录 Cookie 过期导致风控/拒绝，自动丢弃旧 Cookie 并使用全新匿名 ttwid 降级重试一次。
    /// </summary>
    public async Task<DouyinRoomSnapshot> GetRoomAsync(string roomIdOrLink, string? cookie, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(roomIdOrLink))
            throw new ArgumentException("抖音直播间号不能为空。", nameof(roomIdOrLink));

        var webRid = DouyinUrlParser.TryExtractRoomId(roomIdOrLink, out var extracted)
            ? extracted
            : roomIdOrLink.Trim();
        if (!DouyinUrlParser.IsRoomNumber(webRid))
            throw new ArgumentException($"无法识别的抖音直播间号：{roomIdOrLink}", nameof(roomIdOrLink));

        var normalizedCookie = NormalizeCookie(cookie);
        var ttwid = await GetTtwidAsync(ct).ConfigureAwait(false);
        try
        {
            return await FetchEnterAsync(webRid, normalizedCookie, ttwid, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (normalizedCookie is not null
                                                   && !ct.IsCancellationRequested
                                                   && !ex.Message.Contains("不存在或已关闭", StringComparison.Ordinal))
        {
            // 登录 Cookie 过期（其中通常还携带旧 ttwid）易触发 enter 风控拒绝；改用全新匿名 ttwid 回退一次。
            string freshTtwid;
            try
            {
                freshTtwid = await RefreshTtwidAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                freshTtwid = ttwid;
            }

            try
            {
                return await FetchEnterAsync(webRid, cookie: null, freshTtwid, ct).ConfigureAwait(false);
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

    private async Task<DouyinRoomSnapshot> FetchEnterAsync(
        string webRid,
        string? cookie,
        string ttwid,
        CancellationToken ct)
    {
        var cookieHeader = BuildCookieHeader(cookie, ttwid);
        using var request = new HttpRequestMessage(HttpMethod.Get, BuildEnterUrl(webRid));
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
        request.Headers.TryAddWithoutValidation("Referer", DouyinUrlParser.BuildLiveUrl(webRid));
        request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);

        using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"抖音直播间查询失败（HTTP {(int)response.StatusCode}），请稍后重试。");

        return ParseRoom(body, webRid, ttwid, cookieHeader);
    }

    /// <summary>把登录 Cookie 与匿名 ttwid 合并成一条 Cookie 请求头（已含 ttwid 时不重复追加）。</summary>
    internal static string BuildCookieHeader(string? cookie, string ttwid)
    {
        var trimmed = NormalizeCookie(cookie);
        if (string.IsNullOrEmpty(ttwid))
        {
            return trimmed ?? string.Empty;
        }

        if (trimmed is null)
        {
            return $"ttwid={ttwid}";
        }

        return trimmed.Contains("ttwid=", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : $"{trimmed}; ttwid={ttwid}";
    }

    /// <summary>清洗 Cookie：去掉换行，空值返回 null（防止请求头注入）。</summary>
    internal static string? NormalizeCookie(string? cookie)
    {
        if (string.IsNullOrWhiteSpace(cookie))
        {
            return null;
        }

        var builder = new System.Text.StringBuilder(cookie.Trim().Length);
        foreach (var ch in cookie.Trim())
        {
            builder.Append(ch is '\r' or '\n' ? ' ' : ch);
        }

        var result = builder.ToString().Trim();
        return result.Length == 0 ? null : result;
    }

    internal static string BuildEnterUrl(string webRid) =>
        EnterEndpoint +
        "?aid=6383&app_name=douyin_web&live_id=1&device_platform=web&language=zh-CN" +
        "&enter_from=web_live&cookie_enabled=true&screen_width=1920&screen_height=1080" +
        "&browser_language=zh-CN&browser_platform=Win32&browser_name=Chrome&browser_version=131.0.0.0" +
        "&web_rid=" + Uri.EscapeDataString(webRid);

    internal static string? ParseTtwid(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values)) return null;
        foreach (var header in values)
        {
            var index = header.IndexOf("ttwid=", StringComparison.OrdinalIgnoreCase);
            if (index < 0) continue;
            var rest = header[(index + "ttwid=".Length)..];
            var end = rest.IndexOf(';');
            return end < 0 ? rest.Trim() : rest[..end].Trim();
        }

        return null;
    }

    internal static DouyinRoomSnapshot ParseRoom(string json, string webRid, string ttwid, string? cookieHeader = null)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        var statusCode = root.TryGetProperty("status_code", out var sc) ? sc.GetInt32() : -1;
        if (statusCode != 0)
        {
            var message = root.TryGetProperty("data", out var dataElement) &&
                          dataElement.ValueKind == JsonValueKind.Object &&
                          dataElement.TryGetProperty("message", out var messageElement)
                ? messageElement.GetString()
                : null;
            throw new InvalidOperationException(
                $"抖音风控校验未通过（status_code={statusCode}{(string.IsNullOrWhiteSpace(message) ? string.Empty : "，" + message)}）。" +
                "请稍后重试；如持续失败，先在内置浏览器打开一次抖音直播间，或登录后再试。");
        }

        if (!root.TryGetProperty("data", out var data) ||
            !data.TryGetProperty("data", out var rooms) ||
            rooms.ValueKind != JsonValueKind.Array ||
            rooms.GetArrayLength() == 0)
            throw new InvalidOperationException("抖音直播间不存在或已关闭。");

        var room = rooms[0];
        var roomId = room.TryGetProperty("id_str", out var idElement) ? idElement.GetString() ?? webRid : webRid;
        var status = room.TryGetProperty("status", out var statusElement) ? statusElement.GetInt32() : 4;
        var title = room.TryGetProperty("title", out var titleElement) ? titleElement.GetString() ?? string.Empty : string.Empty;
        var owner = room.TryGetProperty("owner", out var ownerElement) ? ownerElement : default;
        var nick = owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty("nickname", out var nickElement)
            ? nickElement.GetString() ?? string.Empty
            : string.Empty;
        var ownerUid = owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty("id_str", out var uidElement)
            ? ParseLong(uidElement.GetString())
            : 0;

        var live = status == 2;
        var qualities = live
            ? ParseQualities(room, webRid, cookieHeader)
            : Array.Empty<StreamQuality>();

        return new DouyinRoomSnapshot(webRid, roomId, title, nick, ownerUid, 0, live, ttwid, qualities);
    }

    internal static IReadOnlyList<StreamQuality> ParseQualities(JsonElement room, string webRid, string? cookieHeader = null)
    {
        var result = new List<StreamQuality>();
        if (!room.TryGetProperty("stream_url", out var streamUrl) || streamUrl.ValueKind != JsonValueKind.Object)
            return result;

        var headers = BuildStreamHeaders(webRid, cookieHeader);
        var flv = streamUrl.TryGetProperty("flv_pull_url", out var flvElement) && flvElement.ValueKind == JsonValueKind.Object
            ? flvElement
            : default;
        var hls = streamUrl.TryGetProperty("hls_pull_url_map", out var hlsElement) && hlsElement.ValueKind == JsonValueKind.Object
            ? hlsElement
            : default;

        foreach (var (key, displayName, height) in ResolutionMap)
        {
            var url = GetUrlFromMap(flv, key) ?? GetUrlFromMap(hls, key);
            if (string.IsNullOrWhiteSpace(url)) continue;
            result.Add(new StreamQuality(
                Id: $"douyin-{key.ToLowerInvariant()}",
                DisplayName: $"{displayName} {height}P",
                Height: height,
                Fps: 30,
                StreamUrl: url,
                RequiredHeaders: headers));
        }

        return result;
    }

    private static Dictionary<string, string> BuildStreamHeaders(string webRid, string? cookieHeader = null)
    {
        var headers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["User-Agent"] = UserAgent,
            ["Referer"] = DouyinUrlParser.BuildLiveUrl(webRid),
        };
        if (!string.IsNullOrWhiteSpace(cookieHeader))
        {
            headers["Cookie"] = cookieHeader;
        }

        return headers;
    }

    private static string? GetUrlFromMap(JsonElement map, string key)
        => map.ValueKind == JsonValueKind.Object &&
           map.TryGetProperty(key, out var value) &&
           value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static long ParseLong(string? value)
        => long.TryParse(value, out var parsed) ? parsed : 0;

    public void Dispose()
    {
        if (_ownsHttpClient) _httpClient.Dispose();
    }
}
