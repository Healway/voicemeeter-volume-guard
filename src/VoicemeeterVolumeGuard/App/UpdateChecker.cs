using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;

namespace VoicemeeterVolumeGuard.App;

internal sealed record UpdateCheckResult(bool Success, bool HasUpdate, string Message, string? ReleaseUrl = null);

internal static class UpdateChecker
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("VoicemeeterVolumeGuard", GetCurrentVersionString()));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    public static string GetCurrentVersionString()
    {
        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        return ver is null ? "0.1.0" : $"{ver.Major}.{ver.Minor}.{ver.Build}";
    }

    public static async Task<UpdateCheckResult> CheckLatestReleaseAsync(string gitHubRepo, bool isZh)
    {
        if (string.IsNullOrWhiteSpace(gitHubRepo) || !gitHubRepo.Contains('/'))
        {
            return new UpdateCheckResult(false, false,
                isZh
                    ? "尚未在 config.json 中配置 GitHubRepo（例如 owner/repo）。"
                    : "GitHubRepo is not configured in config.json (expected owner/repo).");
        }

        try
        {
            var url = $"https://api.github.com/repos/{gitHubRepo.Trim()}/releases/latest";
            using var response = await Http.GetAsync(url).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(false, false,
                    isZh
                        ? $"检查更新失败：HTTP {(int)response.StatusCode}"
                        : $"Update check failed: HTTP {(int)response.StatusCode}");
            }

            var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var tag = doc.RootElement.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? string.Empty : string.Empty;
            var htmlUrl = doc.RootElement.TryGetProperty("html_url", out var urlEl) ? urlEl.GetString() : null;

            var latestClean = StripPreReleaseAndBuild(tag.TrimStart('v', 'V'));
            var currentClean = StripPreReleaseAndBuild(GetCurrentVersionString());

            if (Version.TryParse(latestClean, out var latestVer) &&
                Version.TryParse(currentClean, out var currentVer) &&
                latestVer > currentVer)
            {
                return new UpdateCheckResult(true, true,
                    isZh
                        ? $"发现新版本：{tag}（当前 {currentClean}）。是否打开下载页？"
                        : $"New version available: {tag} (current {currentClean}). Open release page?",
                    htmlUrl);
            }

            return new UpdateCheckResult(true, false,
                isZh
                    ? $"当前已是最新版本（{currentClean}）。"
                    : $"You are up to date ({currentClean}).",
                htmlUrl);
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(false, false,
                isZh
                    ? $"检查更新出错：{ex.Message}"
                    : $"Update check error: {ex.Message}");
        }
    }

    private static string StripPreReleaseAndBuild(string version)
    {
        var cut = version.IndexOfAny(['-', '+']);
        return cut >= 0 ? version[..cut] : version;
    }
}
