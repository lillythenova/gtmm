using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using gtmm.Models;

namespace gtmm.Services;

public class RepoService
{
    private static readonly HttpClient HttpClient = new() { Timeout = TimeSpan.FromSeconds(8) };
    private static readonly JsonDocumentOptions TolerantJsonOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    public static bool TryNormalizeGitHubFileUrl(string url, out string normalizedUrl)
    {
        normalizedUrl = "";
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
            uri.UserInfo.Length > 0)
        {
            return false;
        }

        string[] segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 5 ||
            (!segments[2].Equals("blob", StringComparison.OrdinalIgnoreCase) &&
             !segments[2].Equals("raw", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        string owner = segments[0];
        string repo = segments[1];
        if (!IsValidGitHubSegment(owner) || !IsValidGitHubSegment(repo))
        {
            return false;
        }

        var fileSegments = segments.Skip(3).ToArray();
        if (fileSegments.Any(segment =>
            {
                string unescaped = Uri.UnescapeDataString(segment);
                return unescaped is "." or ".." || unescaped.Contains('/') || unescaped.Contains('\\');
            }))
        {
            return false;
        }

        normalizedUrl = $"https://raw.githubusercontent.com/{owner}/{repo}/{string.Join('/', fileSegments)}";
        return true;
    }

    public static string GetFallbackRepositoryName(string urlOrPath)
    {
        if (string.IsNullOrWhiteSpace(urlOrPath))
        {
            return "";
        }

        string trimmed = urlOrPath.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            if (uri.Host.Equals("raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
                uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
            {
                string[] segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length >= 2)
                {
                    string repo = segments[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase)
                        ? segments[1][..^4]
                        : segments[1];
                    string owner = Uri.UnescapeDataString(segments[0]);
                    repo = Uri.UnescapeDataString(repo);
                    if (!string.IsNullOrWhiteSpace(owner) && !string.IsNullOrWhiteSpace(repo))
                    {
                        return $"{owner}/{repo}";
                    }
                }
            }

            return trimmed;
        }

        string normalized = trimmed.TrimEnd('/', '\\');
        int lastSeparator = normalized.LastIndexOfAny(new[] { '/', '\\' });
        string segment = lastSeparator >= 0 ? normalized[(lastSeparator + 1)..] : normalized;
        string fileName = Path.GetFileNameWithoutExtension(segment);
        return string.IsNullOrWhiteSpace(fileName) ? trimmed : fileName;
    }

    public static bool IsEncryptedRepository(string jsonContent)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonContent, TolerantJsonOptions);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            return (root.TryGetProperty("kdf", out var kdfElement) &&
                    kdfElement.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("cipher", out var cipherElement) &&
                    cipherElement.ValueKind == JsonValueKind.Object) ||
                   (root.TryGetProperty("encrypted", out var ep) &&
                    ep.ValueKind == JsonValueKind.True);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public async Task<string> FetchRawRepoAsync(string urlOrPath)
    {
        if (File.Exists(urlOrPath))
        {
            return await File.ReadAllTextAsync(urlOrPath);
        }

        if (TryNormalizeGitHubFileUrl(urlOrPath, out string normalizedUrl))
        {
            urlOrPath = normalizedUrl;
        }

        if (urlOrPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            urlOrPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return await HttpClient.GetStringAsync(urlOrPath);
        }

        throw new FileNotFoundException($"Cannot locate repository at {urlOrPath}");
    }

    public List<RepoModItem> ParseRepoMods(string jsonContent, string fallbackRepoName)
    {
        var list = new List<RepoModItem>();
        using var doc = JsonDocument.Parse(jsonContent, TolerantJsonOptions);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Array)
        {
            return ParseMonkeModInfoArray(root, fallbackRepoName);
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("Repository JSON must contain an object or a mod array.");
        }

        string repoName = fallbackRepoName;
        if (root.TryGetProperty("repo-name", out var rn) && rn.ValueKind == JsonValueKind.String)
        {
            repoName = rn.GetString() ?? fallbackRepoName;
        }

        if (root.TryGetProperty("mods", out var modsArray))
        {
            if (modsArray.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("Repository 'mods' must be an array.");
            }

            foreach (var element in modsArray.EnumerateArray())
            {
                list.Add(ParseModElement(element, repoName, allowGroupFallback: false));
            }
            return list;
        }

        foreach (var property in root.EnumerateObject())
        {
            if (property.NameEquals("repo-name") || property.NameEquals("format") ||
                property.NameEquals("encrypted") || property.NameEquals("kdf") || property.NameEquals("cipher"))
            {
                continue;
            }

            if (property.Value.ValueKind == JsonValueKind.Object)
            {
                var mod = ParseModElement(property.Value, repoName, allowGroupFallback: false);
                if (string.IsNullOrEmpty(mod.Name))
                {
                    mod.Name = property.Name;
                }
                list.Add(mod);
            }
        }
        return list;
    }

    private static List<RepoModItem> ParseMonkeModInfoArray(JsonElement root, string repoName)
    {
        var list = new List<RepoModItem>();
        foreach (var element in root.EnumerateArray())
        {
            var mod = ParseModElement(element, repoName, allowGroupFallback: true);
            if (string.IsNullOrWhiteSpace(mod.Name) || mod.DownloadUrls.Count == 0)
            {
                throw new InvalidDataException(
                    "Repository array does not appear to be a valid mod list (entries must include 'name' and 'download_url').");
            }

            string gitPath = element.TryGetProperty("git_path", out var gitPathElement) &&
                             gitPathElement.ValueKind == JsonValueKind.String
                ? gitPathElement.GetString()?.Trim() ?? ""
                : "";
            if (mod.Name.Equals("BepInEx", StringComparison.OrdinalIgnoreCase) ||
                gitPath.Equals("BepInEx/BepInEx", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            mod.Dependencies = mod.Dependencies
                .Where(dep => !dep.Equals("BepInEx", StringComparison.OrdinalIgnoreCase))
                .ToList();
            list.Add(mod);
        }

        return list;
    }

    private static RepoModItem ParseModElement(JsonElement el, string repoName, bool allowGroupFallback)
    {
        if (el.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("Each repository mod must be an object.");
        }

        string name = "";
        string ver = "v1.0.0";
        string desc = "";
        string author = "";
        string url = "";
        var downloadUrls = new List<string>();
        var dependencies = new List<string>();

        if (el.TryGetProperty("mod-name", out var np) || el.TryGetProperty("name", out np))
            name = np.GetString() ?? "";

        if (el.TryGetProperty("mod-ver", out var vp) || el.TryGetProperty("version", out vp))
            ver = vp.GetString() ?? "v1.0.0";

        if (el.TryGetProperty("mod-desc", out var dp) || el.TryGetProperty("description", out dp))
            desc = dp.GetString() ?? "";

        if (allowGroupFallback &&
            string.IsNullOrWhiteSpace(desc) &&
            el.TryGetProperty("group", out var groupElement) &&
            groupElement.ValueKind == JsonValueKind.String)
        {
            desc = groupElement.GetString()?.Trim() ?? "";
        }

        if (el.TryGetProperty("author", out var authorElement))
        {
            if (authorElement.ValueKind != JsonValueKind.String)
            {
                throw new InvalidDataException($"Author for '{name}' must be a string.");
            }

            author = authorElement.GetString()?.Trim() ?? "";
        }

        if (el.TryGetProperty("mod-link", out var lp) || el.TryGetProperty("download_url", out lp) || el.TryGetProperty("url", out lp))
            url = lp.GetString() ?? "";

        if (el.TryGetProperty("download_urls", out var downloadUrlsElement))
        {
            if (downloadUrlsElement.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException($"Download links for '{name}' must be an array of URLs.");
            }

            foreach (var downloadUrl in downloadUrlsElement.EnumerateArray())
            {
                if (downloadUrl.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(downloadUrl.GetString()))
                {
                    throw new InvalidDataException($"Download links for '{name}' must contain non-empty URLs.");
                }

                downloadUrls.Add(downloadUrl.GetString()!.Trim());
            }
        }
        else if (!string.IsNullOrWhiteSpace(url))
        {
            downloadUrls.Add(url);
        }

        if (el.TryGetProperty("dependencies", out var dependenciesElement))
        {
            if (dependenciesElement.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException($"Dependencies for '{name}' must be an array of mod names.");
            }

            foreach (var dependency in dependenciesElement.EnumerateArray())
            {
                if (dependency.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(dependency.GetString()))
                {
                    throw new InvalidDataException($"Dependencies for '{name}' must contain non-empty mod names.");
                }

                dependencies.Add(dependency.GetString()!.Trim());
            }
        }

        return new RepoModItem
        {
            Name = name,
            Version = ver,
            Description = desc,
            Author = author,
            DownloadUrl = url,
            DownloadUrls = downloadUrls,
            RepoName = repoName,
            Dependencies = dependencies
        };
    }

    private static bool IsValidGitHubSegment(string segment)
    {
        return segment.Length > 0 &&
               segment is not "." and not ".." &&
               segment.All(character =>
                   char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');
    }
}
