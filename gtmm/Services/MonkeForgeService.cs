using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace gtmm.Services;

public sealed record MonkeForgeDownload(
    string Id,
    string Filename,
    long Size,
    string Sha256,
    string Kind,
    string Loader,
    string DownloadUrl);

public sealed record MonkeForgeModInfo(
    string Guid,
    string Slug,
    string Name,
    string Description,
    string Author,
    string CurrentVersion,
    string PageUrl,
    bool Gated,
    bool Owned,
    bool UsesInjector,
    IReadOnlyList<MonkeForgeDownload> Downloads);

public class MonkeForgeService
{
    private static readonly Uri BaseUri = new("https://monkeforge.org/");
    private static readonly HttpClient HttpClient = CreateHttpClient();
    private static readonly char[] ExtraInvalidChars = { '/', '\\', '<', '>', ':', '"', '|', '?', '*' };

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("GTMM", "1.0"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }

    public static bool IsTrustedMonkeForgeUri(Uri? uri)
    {
        return uri != null &&
               uri.IsAbsoluteUri &&
               uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
               uri.IsDefaultPort &&
               (uri.Host.Equals("monkeforge.org", StringComparison.OrdinalIgnoreCase) ||
                uri.Host.Equals("www.monkeforge.org", StringComparison.OrdinalIgnoreCase)) &&
               uri.UserInfo.Length == 0;
    }

    public static bool TryParseSourceUrl(string url, out string modId)
    {
        modId = "";
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            !IsTrustedMonkeForgeUri(uri))
        {
            return false;
        }

        string[] segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2 ||
            !segments[0].Equals("view", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (segments.Length > 2)
        {
            string subPage = segments[2];
            bool allowedSubPage =
                (segments.Length == 3 && (subPage.Equals("extensions", StringComparison.OrdinalIgnoreCase) ||
                                          subPage.Equals("monkeshield", StringComparison.OrdinalIgnoreCase) ||
                                          subPage.Equals("docs", StringComparison.OrdinalIgnoreCase))) ||
                (segments.Length == 4 && subPage.Equals("docs", StringComparison.OrdinalIgnoreCase));
            if (!allowedSubPage)
            {
                return false;
            }
        }

        string candidateId = Uri.UnescapeDataString(segments[1]);
        if (!IsValidModId(candidateId))
        {
            return false;
        }

        modId = candidateId;
        return true;
    }

    public async Task<MonkeForgeModInfo> GetModAsync(string modId)
    {
        if (!IsValidModId(modId))
        {
            throw new ArgumentException("Invalid MonkeForge mod identifier.", nameof(modId));
        }

        string endpoint = $"https://monkeforge.org/api/v1/mods/{Uri.EscapeDataString(modId)}";
        using var response = await HttpClient.GetAsync(endpoint);
        response.EnsureSuccessStatusCode();

        string json = await response.Content.ReadAsStringAsync();
        return ParseModJson(json, modId);
    }

    public static MonkeForgeModInfo ParseModJson(string json, string fallbackId)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        string guid = GetString(root, "guid");
        string slug = GetString(root, "id");
        if (string.IsNullOrWhiteSpace(slug))
        {
            slug = GetString(root, "custom_slug");
        }
        if (string.IsNullOrWhiteSpace(slug))
        {
            slug = fallbackId;
        }
        if (string.IsNullOrWhiteSpace(guid))
        {
            guid = slug;
        }

        string name = GetString(root, "name");
        if (string.IsNullOrWhiteSpace(name))
        {
            name = slug;
        }

        string description = GetString(root, "description");
        string author = "";
        if (root.TryGetProperty("author", out var authorElement) &&
            authorElement.ValueKind == JsonValueKind.Object)
        {
            author = GetString(authorElement, "name");
        }

        string currentVersion = GetString(root, "current_version");
        string pageUrl = GetString(root, "url");
        if (!Uri.TryCreate(pageUrl, UriKind.Absolute, out var parsedPageUri) ||
            !IsTrustedMonkeForgeUri(parsedPageUri))
        {
            pageUrl = $"https://monkeforge.org/view/{Uri.EscapeDataString(slug)}";
        }

        bool gated = GetBool(root, "gated");
        bool owned = GetBool(root, "owned");
        bool usesInjector = GetBool(root, "uses_injector");

        var downloads = new List<MonkeForgeDownload>();
        if (root.TryGetProperty("releases", out var releasesElement) &&
            releasesElement.ValueKind == JsonValueKind.Array)
        {
            JsonElement? activeRelease = null;
            JsonElement? firstRelease = null;
            foreach (var release in releasesElement.EnumerateArray())
            {
                if (release.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                firstRelease ??= release;
                string relVersion = GetString(release, "version").Trim().TrimStart('v', 'V');
                string normalizedCurrent = currentVersion.Trim().TrimStart('v', 'V');
                if (!string.IsNullOrWhiteSpace(normalizedCurrent) &&
                    relVersion.Equals(normalizedCurrent, StringComparison.OrdinalIgnoreCase))
                {
                    activeRelease = release;
                    break;
                }
            }

            JsonElement? selectedRelease = activeRelease ?? firstRelease;
            if (selectedRelease.HasValue)
            {
                if (string.IsNullOrWhiteSpace(currentVersion))
                {
                    currentVersion = GetString(selectedRelease.Value, "version");
                }

                if (selectedRelease.Value.TryGetProperty("downloads", out var downloadsElement) &&
                    downloadsElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var dl in downloadsElement.EnumerateArray())
                    {
                        if (dl.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        string id = GetString(dl, "id");
                        string filename = GetString(dl, "filename");
                        string sha256 = GetString(dl, "sha256");
                        string kind = GetString(dl, "kind");
                        string loader = GetString(dl, "loader");
                        string rawUrl = GetString(dl, "url");
                        long size = dl.TryGetProperty("size", out var sizeEl) && sizeEl.TryGetInt64(out long parsedSize)
                            ? parsedSize
                            : 0;

                        if (string.IsNullOrWhiteSpace(filename) || string.IsNullOrWhiteSpace(rawUrl))
                        {
                            continue;
                        }

                        Uri? resolvedUri = null;
                        if (rawUrl.StartsWith("/", StringComparison.Ordinal))
                        {
                            Uri.TryCreate(BaseUri, rawUrl, out resolvedUri);
                        }
                        else
                        {
                            Uri.TryCreate(rawUrl, UriKind.Absolute, out resolvedUri);
                        }

                        if (!IsTrustedMonkeForgeUri(resolvedUri))
                        {
                            continue;
                        }

                        downloads.Add(new MonkeForgeDownload(
                            id,
                            filename,
                            size,
                            sha256,
                            kind,
                            loader,
                            resolvedUri!.AbsoluteUri));
                    }
                }
            }
        }

        return new MonkeForgeModInfo(
            guid,
            slug,
            name,
            description,
            author,
            string.IsNullOrWhiteSpace(currentVersion) ? "latest" : currentVersion,
            pageUrl,
            gated,
            owned,
            usesInjector,
            downloads);
    }

    public static IReadOnlyList<MonkeForgeDownload> GetInstallableBepInExDownloads(MonkeForgeModInfo mod)
    {
        var installable = mod.Downloads
            .Where(IsInstallableDownload)
            .ToList();
        if (installable.Count == 0)
        {
            return Array.Empty<MonkeForgeDownload>();
        }

        var bepinex5 = installable
            .Where(d => d.Loader.Equals("bepinex5", StringComparison.OrdinalIgnoreCase))
            .OrderBy(d => d.Filename, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (bepinex5.Length > 0)
        {
            return bepinex5;
        }

        return installable
            .Where(d => string.IsNullOrWhiteSpace(d.Loader) ||
                        d.Loader.Equals("bepinex", StringComparison.OrdinalIgnoreCase) ||
                        d.Loader.Equals("universal", StringComparison.OrdinalIgnoreCase))
            .OrderBy(d => d.Filename, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static string DeriveTrackedModName(string modName, string fileName)
    {
        string raw = !string.IsNullOrWhiteSpace(fileName) &&
                     fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? Path.GetFileNameWithoutExtension(fileName)
            : (!string.IsNullOrWhiteSpace(modName)
                ? modName
                : Path.GetFileNameWithoutExtension(fileName ?? ""));

        return SanitizeFileSystemName(raw);
    }

    private static string SanitizeFileSystemName(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "MonkeForgeMod";
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(value.Length);
        bool lastUnderscore = false;
        foreach (char c in value.Trim())
        {
            bool isBad = Array.IndexOf(invalid, c) >= 0 || Array.IndexOf(ExtraInvalidChars, c) >= 0;
            if (isBad)
            {
                if (!lastUnderscore)
                {
                    sb.Append('_');
                    lastUnderscore = true;
                }
            }
            else
            {
                sb.Append(c);
                lastUnderscore = false;
            }
        }

        string cleaned = sb.ToString().Trim(' ', '.', '_');
        if (string.IsNullOrWhiteSpace(cleaned) || cleaned is "." or "..")
        {
            return "MonkeForgeMod";
        }

        if (IsWindowsReservedDeviceName(cleaned))
        {
            return cleaned + "_mod";
        }

        return cleaned;
    }

    private static bool IsWindowsReservedDeviceName(string name)
    {
        string stem = name.Split('.')[0].ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL"
            or "COM1" or "COM2" or "COM3" or "COM4" or "COM5" or "COM6" or "COM7" or "COM8" or "COM9"
            or "LPT1" or "LPT2" or "LPT3" or "LPT4" or "LPT5" or "LPT6" or "LPT7" or "LPT8" or "LPT9";
    }

    private static bool IsInstallableDownload(MonkeForgeDownload download)
    {
        return download.Filename.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
               download.Filename.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
               download.Kind.Equals("dll", StringComparison.OrdinalIgnoreCase) ||
               download.Kind.Equals("zip", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsValidModId(string id)
    {
        return !string.IsNullOrWhiteSpace(id) &&
               id is not "." and not ".." &&
               id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
    }

    private static string GetString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var value) &&
               value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
    }

    private static bool GetBool(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var value) &&
               value.ValueKind == JsonValueKind.True;
    }
}
