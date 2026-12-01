using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace DiskSense.Core.Updates;

/// <summary>一次更新检查的结果；失败只带 Error，不抛异常（启动路径必须静默）。</summary>
public sealed record UpdateCheckResult(
    bool HasUpdate,
    string? LatestVersion,
    string? ReleaseUrl,
    string? Error)
{
    public static UpdateCheckResult Failed(string error) => new(false, null, null, error);
}

/// <summary>
/// 最小版更新检查：只请求 GitHub Releases latest，比较版本号，不下载、不安装。
/// 连接超时默认 1s（200ms 在真实网络会直接取消），总超时默认 3s；调用方异步执行，不阻塞 UI。
/// 匿名读取公开仓库的发行信息。
/// </summary>
public static class UpdateChecker
{
    public const string LatestReleaseApi =
        "https://api.github.com/repos/Limak313/DiskSense-pb/releases/latest";

    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(1);

    /// <summary>验收场景可覆盖 API 地址；生产默认 GitHub latest。</summary>
    public static string ApiUrl =>
        Environment.GetEnvironmentVariable("DISKSENSE_UPDATE_API") is { Length: > 0 } custom
            ? custom
            : LatestReleaseApi;

    public static async Task<UpdateCheckResult> CheckAsync(
        string currentVersion,
        HttpMessageHandler? handler = null,
        TimeSpan? timeout = null,
        CancellationToken ct = default,
        string? apiUrl = null)
    {
        var effectiveTimeout = timeout is { } t && t > TimeSpan.Zero ? t : DefaultTimeout;
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutSource.CancelAfter(effectiveTimeout);
        var cancellation = timeoutSource.Token;
        var endpoint = apiUrl ?? ApiUrl;        try
        {
            using var client = CreateClient(handler);
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            request.Headers.UserAgent.ParseAdd($"DiskSense/{Normalize(currentVersion)}");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
            if (string.Equals(endpoint, LatestReleaseApi, StringComparison.Ordinal) &&
                response.StatusCode == HttpStatusCode.NotFound)
                return UpdateCheckResult.Failed("HTTP 404：当前没有可读取的公开发行版。");
            if (!response.IsSuccessStatusCode)
                return UpdateCheckResult.Failed($"HTTP {(int)response.StatusCode}");

            using var stream = await response.Content.ReadAsStreamAsync(cancellation);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellation);
            return CompareRelease(doc.RootElement, currentVersion);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return UpdateCheckResult.Failed($"检查超时（{effectiveTimeout.TotalMilliseconds:F0}ms）");
        }
        catch (Exception ex)
        {
            return UpdateCheckResult.Failed(ex.Message);
        }
    }

    private static UpdateCheckResult CompareRelease(JsonElement release, string currentVersion)
    {
        var tag = release.TryGetProperty("tag_name", out var tagElement) ? tagElement.GetString() : null;
        var html = release.TryGetProperty("html_url", out var urlElement) ? urlElement.GetString() : null;

        if (!TryParseVersion(tag, out var latest))
            return UpdateCheckResult.Failed($"无法解析 tag：{tag ?? "(空)"}");
        if (!TryParseVersion(currentVersion, out var current))
            return UpdateCheckResult.Failed($"无法解析当前版本：{currentVersion}");

        var releaseUrl = string.IsNullOrWhiteSpace(html)
            ? $"https://github.com/Limak313/DiskSense-pb/releases/tag/v{Normalize(latest.ToString())}"
            : html;
        return new UpdateCheckResult(latest > current, Normalize(latest.ToString()), releaseUrl, null);
    }

    /// <summary>版本比较只认 x.y.z（可带 v 前缀、预发布/构建元数据后缀）；解析失败返回 false。</summary>
    public static bool IsNewer(string? latest, string? current)
        => TryParseVersion(latest, out var l) && TryParseVersion(current, out var c) && l > c;

    public static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim().TrimStart('v', 'V');
        var cut = s.IndexOfAny(['-', '+']);
        if (cut >= 0) s = s[..cut];
        if (s.Length == 0) return false;
        if (!Version.TryParse(s, out var parsed)) return false;
        version = parsed;
        return true;
    }

    private static HttpClient CreateClient(HttpMessageHandler? handler)
    {
        HttpMessageHandler effective = handler ?? new SocketsHttpHandler
        {
            ConnectTimeout = DefaultConnectTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        return new HttpClient(effective, disposeHandler: handler is null) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static string Normalize(string? version)
        => string.IsNullOrWhiteSpace(version) ? "0.0.0" : version.Trim().TrimStart('v', 'V');
}
