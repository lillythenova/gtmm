using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;

namespace gtmm.Services;

public sealed record GithubReleaseAsset(string Name, string DownloadUrl, long Size);

public sealed record GithubReleaseInfo(
    string Repository,
    string TagName,
    string Name,
    string HtmlUrl,
    IReadOnlyList<GithubReleaseAsset> Assets);

public sealed record GithubReleaseSource(string Repository, string? InitialTag);

public class GitHubReleaseService
{
    private sealed record CachedApiRelease(string? ETag, GithubReleaseInfo Release);

    private static readonly HttpClient HttpClient = CreateApiHttpClient();
    private static readonly HttpClient RedirectProbeClient = CreateRedirectProbeClient();
    private static readonly ConcurrentDictionary<string, CachedApiRelease> ApiCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static HttpClient CreateApiHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue("GTMM", "1.0"));
        client.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    private static HttpClient CreateRedirectProbeClient()
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue("GTMM", "1.0"));
        return client;
    }

    public static bool TryParseSourceUrl(string url, out GithubReleaseSource? source)
    {
        source = null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
            uri.UserInfo.Length > 0)
        {
            return false;
        }

        string[] segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2)
        {
            return false;
        }

        string repositoryName = segments[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase)
            ? segments[1][..^4]
            : segments[1];
        string repository = $"{segments[0]}/{repositoryName}";
        if (!IsValidRepository(repository))
        {
            return false;
        }
        if (segments.Length == 2 ||
            (segments.Length == 3 && segments[2].Equals("releases", StringComparison.OrdinalIgnoreCase)) ||
            (segments.Length == 4 && segments[2].Equals("releases", StringComparison.OrdinalIgnoreCase) &&
             segments[3].Equals("latest", StringComparison.OrdinalIgnoreCase)))
        {
            source = new GithubReleaseSource(repository, null);
            return true;
        }

        if (segments.Length == 5 &&
            segments[2].Equals("releases", StringComparison.OrdinalIgnoreCase) &&
            segments[3].Equals("tag", StringComparison.OrdinalIgnoreCase))
        {
            source = new GithubReleaseSource(repository, Uri.UnescapeDataString(segments[4]));
            return true;
        }

        if (segments.Length == 6 &&
            segments[2].Equals("releases", StringComparison.OrdinalIgnoreCase) &&
            segments[3].Equals("download", StringComparison.OrdinalIgnoreCase))
        {
            source = new GithubReleaseSource(repository, Uri.UnescapeDataString(segments[4]));
            return true;
        }

        return false;
    }

    public static bool TryParseLatestAssetUrl(
        string url,
        out string repository,
        out string assetName)
    {
        repository = "";
        assetName = "";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string[] segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != 6 ||
            !segments[2].Equals("releases", StringComparison.OrdinalIgnoreCase) ||
            !segments[3].Equals("latest", StringComparison.OrdinalIgnoreCase) ||
            !segments[4].Equals("download", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string repoName = segments[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase)
            ? segments[1][..^4]
            : segments[1];
        string parsedRepository = $"{Uri.UnescapeDataString(segments[0])}/{Uri.UnescapeDataString(repoName)}";
        string parsedAssetName = Uri.UnescapeDataString(segments[5]);
        if (!IsValidRepository(parsedRepository) || string.IsNullOrWhiteSpace(parsedAssetName))
        {
            return false;
        }

        repository = parsedRepository;
        assetName = parsedAssetName;
        return true;
    }

    public static bool IsTrustedGithubRedirectUri(Uri? uri)
    {
        return uri != null &&
               uri.IsAbsoluteUri &&
               uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
               uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
               uri.UserInfo.Length == 0;
    }

    public static bool TryExtractTagFromRedirectLocation(Uri? location, out string tagName)
    {
        tagName = "";
        if (location == null)
        {
            return false;
        }

        string path = location.IsAbsoluteUri ? location.AbsolutePath : location.OriginalString;
        int queryIdx = path.IndexOfAny(new[] { '?', '#' });
        if (queryIdx >= 0)
        {
            path = path[..queryIdx];
        }

        const string marker = "/releases/tag/";
        int markerIndex = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (markerIndex < 0)
        {
            return false;
        }

        string encodedTag = path[(markerIndex + marker.Length)..].Trim('/');
        if (string.IsNullOrWhiteSpace(encodedTag))
        {
            return false;
        }

        tagName = Uri.UnescapeDataString(encodedTag);
        return !string.IsNullOrWhiteSpace(tagName);
    }

    /// <summary>
    /// Resolves the latest release tag via github.com's /releases/latest HTTP redirect,
    /// avoiding unauthenticated api.github.com's 60 req/hr rate limit.
    /// </summary>
    public async Task<string> GetLatestReleaseTagAsync(string repository)
    {
        if (!IsValidRepository(repository))
        {
            throw new ArgumentException("GitHub repository must be in owner/repository format.", nameof(repository));
        }

        Uri currentUri = new Uri($"https://github.com/{repository}/releases/latest");
        for (int hop = 0; hop < 4; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, currentUri);
            using var response = await RedirectProbeClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

            int status = (int)response.StatusCode;
            if (status is >= 300 and < 400 && response.Headers.Location != null)
            {
                Uri nextUri = response.Headers.Location.IsAbsoluteUri
                    ? response.Headers.Location
                    : new Uri(currentUri, response.Headers.Location);

                if (!IsTrustedGithubRedirectUri(nextUri))
                {
                    break;
                }

                if (TryExtractTagFromRedirectLocation(nextUri, out string tagName))
                {
                    return tagName;
                }

                currentUri = nextUri;
                continue;
            }

            if (response.IsSuccessStatusCode)
            {
                break;
            }

            throw new HttpRequestException(
                $"GitHub returned HTTP {status} when checking latest release for {repository}.",
                null,
                response.StatusCode);
        }

        throw new InvalidOperationException($"GitHub repository {repository} does not have a latest release tag.");
    }

    public static string BuildReleaseAssetDownloadUrl(string repository, string tagName, string assetName)
    {
        string escapedTag = string.Join(
            '/',
            tagName.Split('/').Select(Uri.EscapeDataString));
        return $"https://github.com/{repository}/releases/download/{escapedTag}/{Uri.EscapeDataString(assetName)}";
    }

    public async Task<GithubReleaseInfo> GetLatestReleaseAsync(string repository)
    {
        return await GetReleaseAsync(repository, null);
    }

    public async Task<GithubReleaseInfo> GetReleaseAsync(string repository, string? tag)
    {
        if (!IsValidRepository(repository))
        {
            throw new ArgumentException("GitHub repository must be in owner/repository format.", nameof(repository));
        }

        string endpoint = string.IsNullOrWhiteSpace(tag)
            ? $"https://api.github.com/repos/{repository}/releases/latest"
            : $"https://api.github.com/repos/{repository}/releases/tags/{Uri.EscapeDataString(tag)}";

        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        if (ApiCache.TryGetValue(endpoint, out var cached) && !string.IsNullOrWhiteSpace(cached.ETag))
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", cached.ETag);
        }

        using var response = await HttpClient.SendAsync(request);
        if (response.StatusCode == HttpStatusCode.NotModified && cached != null)
        {
            return cached.Release;
        }

        response.EnsureSuccessStatusCode();

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        string tagName = GetString(root, "tag_name");
        if (string.IsNullOrWhiteSpace(tagName))
        {
            throw new InvalidOperationException($"GitHub returned no release tag for {repository}.");
        }

        var assets = new List<GithubReleaseAsset>();
        if (root.TryGetProperty("assets", out var assetsElement) &&
            assetsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsElement.EnumerateArray())
            {
                string name = GetString(asset, "name");
                string downloadUrl = GetString(asset, "browser_download_url");
                long size = asset.TryGetProperty("size", out var sizeElement) &&
                            sizeElement.TryGetInt64(out long parsedSize)
                    ? parsedSize
                    : 0;
                if (!string.IsNullOrWhiteSpace(name) &&
                    Uri.TryCreate(downloadUrl, UriKind.Absolute, out var assetUri) &&
                    assetUri.Scheme == Uri.UriSchemeHttps)
                {
                    assets.Add(new GithubReleaseAsset(name, downloadUrl, size));
                }
            }
        }

        var releaseInfo = new GithubReleaseInfo(
            repository,
            tagName,
            GetString(root, "name"),
            GetString(root, "html_url"),
            assets);

        string? etag = response.Headers.ETag?.ToString();
        if (!string.IsNullOrWhiteSpace(etag))
        {
            ApiCache[endpoint] = new CachedApiRelease(etag, releaseInfo);
        }

        return releaseInfo;
    }

    public static IReadOnlyList<GithubReleaseAsset> GetInstallableAssets(GithubReleaseInfo release)
    {
        return release.Assets
            .Where(asset =>
                asset.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                asset.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            .OrderBy(asset => asset.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string GetString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var value) &&
               value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
    }

    private static bool IsValidRepository(string repository)
    {
        string[] parts = repository.Split('/');
        return parts.Length == 2 && parts.All(part =>
            part.Length > 0 && part is not "." and not ".." && part.All(character =>
                char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.'));
    }
}
