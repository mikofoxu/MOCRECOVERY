using System.Net.Http;
using System.Text.Json;

internal static class ReleaseCheck
{
    private const string LatestReleaseApi =
        "https://api.github.com/repos/mikofoxu/MOCRECOVERY/releases/latest";
    private const string ReleaseTagPage =
        "https://github.com/mikofoxu/MOCRECOVERY/releases/tag/";

    public static async Task<(Version Version, string Url)?> FindUpdateAsync(Version installedVersion)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"MocRecovery/{installedVersion}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

        try
        {
            string releaseJson = await client.GetStringAsync(LatestReleaseApi).ConfigureAwait(false);
            return FindUpdate(releaseJson, installedVersion);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            return null;
        }
    }

    internal static (Version Version, string Url)? FindUpdate(string releaseJson, Version installedVersion)
    {
        using var release = JsonDocument.Parse(releaseJson);
        if (release.RootElement.ValueKind != JsonValueKind.Object ||
            !release.RootElement.TryGetProperty("tag_name", out var tagElement) ||
            tagElement.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        string tag = tagElement.GetString()!;
        string versionText = tag.StartsWith('v') || tag.StartsWith('V') ? tag[1..] : tag;
        if (!Version.TryParse(versionText, out var latest) || Normalize(latest) <= Normalize(installedVersion))
        {
            return null;
        }

        return (latest, ReleaseTagPage + Uri.EscapeDataString(tag));
    }

    private static Version Normalize(Version version) =>
        new(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));
}
