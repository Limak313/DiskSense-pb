using System.Net;
using System.Net.Http;
using System.Text;
using DiskSense.Core.Updates;
using Xunit;

namespace DiskSense.Core.Tests;

public sealed class UpdateCheckerTests
{
    private const string ReleaseJson = """
        {
          "tag_name": "v1.3.0",
          "html_url": "https://github.com/Limak313/DiskSense-pb/releases/tag/v1.3.0"
        }
        """;

    [Fact]
    public async Task Newer_Release_Is_Detected()
    {
        var result = await UpdateChecker.CheckAsync("1.2.4", new StubHandler(_ => Json(ReleaseJson)));

        Assert.True(result.HasUpdate);
        Assert.Equal("1.3.0", result.LatestVersion);
        Assert.Equal("https://github.com/Limak313/DiskSense-pb/releases/tag/v1.3.0", result.ReleaseUrl);
        Assert.Null(result.Error);
    }

    [Fact]
    public async Task Same_Or_Older_Release_Does_Not_Prompt()
    {
        var same = await UpdateChecker.CheckAsync("1.3.0", new StubHandler(_ => Json(ReleaseJson)));
        Assert.False(same.HasUpdate);

        var newerLocal = await UpdateChecker.CheckAsync("1.3.1", new StubHandler(_ => Json(ReleaseJson)));
        Assert.False(newerLocal.HasUpdate);
    }

    [Theory]
    [InlineData("v1.3.0", "1.2.4", true)]
    [InlineData("1.3.0+build.7", "1.2.4", true)]
    [InlineData("v1.2.5-beta.1", "1.2.4", true)]
    [InlineData("v1.2.4", "1.2.4", false)]
    [InlineData("v1.2.3", "1.2.4", false)]
    [InlineData("latest", "1.2.4", false)]
    public void Version_Comparison_Handles_Prefixes_And_Suffixes(string latest, string current, bool expected)
        => Assert.Equal(expected, UpdateChecker.IsNewer(latest, current));

    [Fact]
    public async Task Http_Error_Is_Silent_And_Returns_Reason()
    {
        var result = await UpdateChecker.CheckAsync("1.2.4",
            new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)));

        Assert.False(result.HasUpdate);
        Assert.Contains("HTTP 500", result.Error);
    }

    [Fact]
    public async Task Malformed_Json_Is_Silent()
    {
        var result = await UpdateChecker.CheckAsync("1.2.4", new StubHandler(_ => Json("{not json")));

        Assert.False(result.HasUpdate);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task Timeout_Returns_Quickly_Without_Throwing()
    {
        var started = DateTime.UtcNow;
        var result = await UpdateChecker.CheckAsync("1.2.4",
            new DelayHandler(TimeSpan.FromSeconds(5)), timeout: TimeSpan.FromMilliseconds(50));

        Assert.False(result.HasUpdate);
        Assert.Contains("超时", result.Error);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Public_Release_Query_Is_Anonymous()
    {
        var result = await UpdateChecker.CheckAsync("1.2.4", new StubHandler(request =>
        {
            Assert.Equal("https://api.github.com/repos/Limak313/DiskSense-pb/releases/latest",
                request.RequestUri?.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            return Json(ReleaseJson);
        }), apiUrl: UpdateChecker.LatestReleaseApi);

        Assert.True(result.HasUpdate, result.Error);
    }

    [Fact]
    public async Task No_Public_Release_Explains_404()
    {
        var result = await UpdateChecker.CheckAsync("1.2.5",
            new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)),
            apiUrl: UpdateChecker.LatestReleaseApi);

        Assert.False(result.HasUpdate);
        Assert.Contains("HTTP 404", result.Error);
        Assert.Contains("公开发行版", result.Error);
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(respond(request));
    }

    private sealed class DelayHandler(TimeSpan delay) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(delay, ct);
            return Json(ReleaseJson);
        }
    }
}
