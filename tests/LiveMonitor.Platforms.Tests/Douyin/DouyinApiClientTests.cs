using System.Net;
using LiveMonitor.Core.Enums;
using LiveMonitor.Plugins.Douyin;
using Xunit;

namespace LiveMonitor.Platforms.Tests.Douyin;

public sealed class DouyinApiClientTests
{
    [Fact]
    public async Task GetRoomAsync_LiveRoom_ReturnsQualities()
    {
        var handler = new DouyinTestData.StubHandler(request =>
            request.RequestUri!.AbsolutePath == "/"
                ? DouyinTestData.HomepageResponse("ttwid-abc")
                : DouyinTestData.JsonResponse(DouyinTestData.LiveJson));
        using var http = DouyinTestData.CreateHttpClient(handler);
        using var client = new DouyinApiClient(http);

        var snapshot = await client.GetRoomAsync("141601416352");

        Assert.True(snapshot.IsLive);
        Assert.Equal("141601416352", snapshot.WebRid);
        Assert.Equal("7711351763655969576", snapshot.RoomId);
        Assert.Equal("看海老师", snapshot.Nick);
        Assert.Equal(4, snapshot.Qualities.Count);
        Assert.Equal("原画 1080P", snapshot.Qualities[0].DisplayName);
        Assert.Equal(1080, snapshot.Qualities[0].Height);
        Assert.Equal(PlatformType.Douyin, PlatformType.Douyin);

        var enterRequest = Assert.Single(handler.Requests, r => r.RequestUri!.AbsoluteUri.Contains("webcast/room/web/enter", StringComparison.Ordinal));
        Assert.Contains("web_rid=141601416352", enterRequest.RequestUri!.Query, StringComparison.Ordinal);
        Assert.Contains("ttwid=ttwid-abc", enterRequest.Headers.GetValues("Cookie").Single(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetRoomAsync_OfflineRoom_ReturnsNoQualities()
    {
        var handler = new DouyinTestData.StubHandler(request =>
            request.RequestUri!.AbsolutePath == "/"
                ? DouyinTestData.HomepageResponse()
                : DouyinTestData.JsonResponse(DouyinTestData.OfflineJson));
        using var http = DouyinTestData.CreateHttpClient(handler);
        using var client = new DouyinApiClient(http);

        var snapshot = await client.GetRoomAsync("7555682083511913256");

        Assert.False(snapshot.IsLive);
        Assert.Empty(snapshot.Qualities);
        Assert.Equal("某主播", snapshot.Nick);
    }

    [Fact]
    public async Task GetRoomAsync_RiskControl_ThrowsChineseError()
    {
        var handler = new DouyinTestData.StubHandler(request =>
            request.RequestUri!.AbsolutePath == "/"
                ? DouyinTestData.HomepageResponse()
                : DouyinTestData.JsonResponse(DouyinTestData.RiskJson));
        using var http = DouyinTestData.CreateHttpClient(handler);
        using var client = new DouyinApiClient(http);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetRoomAsync("141601416352"));
        Assert.Contains("风控", exception.Message);
        Assert.Contains("10011", exception.Message);
    }

    [Fact]
    public async Task GetRoomAsync_EmptyRooms_Throws()
    {
        var handler = new DouyinTestData.StubHandler(request =>
            request.RequestUri!.AbsolutePath == "/"
                ? DouyinTestData.HomepageResponse()
                : DouyinTestData.JsonResponse(DouyinTestData.EmptyRoomJson));
        using var http = DouyinTestData.CreateHttpClient(handler);
        using var client = new DouyinApiClient(http);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetRoomAsync("141601416352"));
        Assert.Contains("不存在或已关闭", exception.Message);
    }

    [Fact]
    public async Task GetTtwidAsync_NoCookie_Throws()
    {
        var handler = new DouyinTestData.StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html></html>"),
        });
        using var http = DouyinTestData.CreateHttpClient(handler);
        using var client = new DouyinApiClient(http);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetTtwidAsync());
        Assert.Contains("ttwid", exception.Message);
    }

    [Fact]
    public async Task GetTtwidAsync_CachesValue()
    {
        var handler = new DouyinTestData.StubHandler(_ => DouyinTestData.HomepageResponse("cached-ttwid"));
        using var http = DouyinTestData.CreateHttpClient(handler);
        using var client = new DouyinApiClient(http);

        Assert.Equal("cached-ttwid", await client.GetTtwidAsync());
        Assert.Equal("cached-ttwid", await client.GetTtwidAsync());
        Assert.Single(handler.Requests);
    }

    [Fact]
    public void ParseTtwid_ExtractsCookieValue()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Headers.TryAddWithoutValidation("Set-Cookie", "foo=1; Path=/");
        response.Headers.TryAddWithoutValidation("Set-Cookie", "ttwid=1%7Cabc%7C123; Path=/; HttpOnly");
        Assert.Equal("1%7Cabc%7C123", DouyinApiClient.ParseTtwid(response));
    }

    [Fact]
    public void ParseQualities_PrefersFlvThenHls()
    {
        var room = System.Text.Json.JsonDocument.Parse(DouyinTestData.LiveJson)
            .RootElement.GetProperty("data").GetProperty("data")[0];

        var qualities = DouyinApiClient.ParseQualities(room, "141601416352");

        Assert.Equal(4, qualities.Count);
        Assert.All(qualities, q => Assert.Contains("pull-flv.example", q.StreamUrl, StringComparison.Ordinal));
        Assert.Equal("https://live.douyin.com/141601416352", qualities[0].RequiredHeaders["Referer"]);
    }

    [Fact]
    public async Task GetRoomAsync_WithCookie_MergesLoginCookieWithTtwid()
    {
        const string cookie = "sessionid=abc123; uid_tt=42";
        var handler = new DouyinTestData.StubHandler(request =>
            request.RequestUri!.AbsolutePath == "/"
                ? DouyinTestData.HomepageResponse("ttwid-abc")
                : DouyinTestData.JsonResponse(DouyinTestData.LiveJson));
        using var http = DouyinTestData.CreateHttpClient(handler);
        using var client = new DouyinApiClient(http);

        var snapshot = await client.GetRoomAsync("141601416352", cookie);

        Assert.True(snapshot.IsLive);
        var expected = "sessionid=abc123; uid_tt=42; ttwid=ttwid-abc";
        var enterRequest = Assert.Single(handler.Requests, r => r.RequestUri!.AbsoluteUri.Contains("webcast/room/web/enter", StringComparison.Ordinal));
        Assert.Equal(expected, Assert.Single(enterRequest.Headers.GetValues("Cookie")));
        Assert.All(snapshot.Qualities, q => Assert.Equal(expected, q.RequiredHeaders["Cookie"]));
    }

    [Theory]
    [InlineData(null, "ttwid-abc", "ttwid=ttwid-abc")]
    [InlineData("sessionid=abc", "ttwid-abc", "sessionid=abc; ttwid=ttwid-abc")]
    [InlineData("sessionid=abc; ttwid=existing", "ttwid-abc", "sessionid=abc; ttwid=existing")]
    [InlineData("sessionid=abc", "", "sessionid=abc")]
    public void BuildCookieHeader_MergesLoginCookieAndTtwid(string? cookie, string ttwid, string expected)
    {
        Assert.Equal(expected, DouyinApiClient.BuildCookieHeader(cookie, ttwid));
    }

    [Fact]
    public void ParseQualities_WithCookie_IncludesCookieHeader()
    {
        var room = System.Text.Json.JsonDocument.Parse(DouyinTestData.LiveJson)
            .RootElement.GetProperty("data").GetProperty("data")[0];

        const string cookieHeader = "sessionid=abc; ttwid=ttwid-abc";
        var qualities = DouyinApiClient.ParseQualities(room, "141601416352", cookieHeader);

        Assert.Equal(4, qualities.Count);
        Assert.All(qualities, q => Assert.Equal(cookieHeader, q.RequiredHeaders["Cookie"]));
    }

    [Fact]
    public async Task GetRoomAsync_ExpiredCookieCausesRiskControl_FallsBackToAnonymousWithFreshTtwid()
    {
        const string expiredCookie = "sessionid=expired; ttwid=stale-ttwid";
        var homeCalls = 0;
        var handler = new DouyinTestData.StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/")
            {
                var n = Interlocked.Increment(ref homeCalls);
                return DouyinTestData.HomepageResponse($"fresh-ttwid-{n}");
            }

            var cookieHeader = request.Headers.TryGetValues("Cookie", out var values) ? values.Single() : string.Empty;
            if (cookieHeader.Contains("sessionid=expired", StringComparison.Ordinal))
            {
                return DouyinTestData.JsonResponse(DouyinTestData.RiskJson);
            }

            return DouyinTestData.JsonResponse(DouyinTestData.LiveJson);
        });
        using var http = DouyinTestData.CreateHttpClient(handler);
        using var client = new DouyinApiClient(http);

        var snapshot = await client.GetRoomAsync("141601416352", expiredCookie);

        Assert.True(snapshot.IsLive);
        var enterRequests = handler.Requests
            .Where(r => r.RequestUri!.AbsoluteUri.Contains("webcast/room/web/enter", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(2, enterRequests.Length);
        var fallbackCookie = Assert.Single(enterRequests[1].Headers.GetValues("Cookie"));
        Assert.DoesNotContain("sessionid=expired", fallbackCookie, StringComparison.Ordinal);
        Assert.StartsWith("ttwid=fresh-ttwid-", fallbackCookie, StringComparison.Ordinal);
        Assert.All(snapshot.Qualities, q => Assert.Equal(fallbackCookie, q.RequiredHeaders["Cookie"]));
    }

    [Fact]
    public void CreateDefaultHttpHandler_DisablesAutomaticCookieContainer()
    {
        using var handler = DouyinApiClient.CreateDefaultHttpHandler();
        Assert.False(handler.UseCookies, "必须禁用自动 CookieContainer，避免旧 Set-Cookie ttwid 干扰匿名降级刷新。");
    }
}
