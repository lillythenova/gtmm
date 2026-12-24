using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using gtmm.Models;

namespace gtmm.Services;

public static class InstalledModStateService
{
    private const string LocalKeyPrefix = "local\n";

    public static string GetInstalledVersionKey(RepoModItem mod)
    {
        return $"{mod.SourceRepositoryUrl}\n{mod.Name}";
    }

    public static string GetLocalVersionKey(string modName)
    {
        return $"{LocalKeyPrefix}{modName}";
    }

    public static void RecordInstalledMod(RepoModItem item, string? detectedDllVersion, AppConfig config)
    {
        string? normalizedDllVersion = string.IsNullOrWhiteSpace(detectedDllVersion)
            ? null
            : detectedDllVersion.Trim();
        string versionToTrack = normalizedDllVersion != null && ModService.IsNewer(item.Version, normalizedDllVersion)
            ? normalizedDllVersion
            : item.Version;

        if (!string.IsNullOrEmpty(item.SourceRepositoryUrl))
        {
            config.InstalledModVersions[GetInstalledVersionKey(item)] = versionToTrack;
            item.InstalledVersion = versionToTrack;
        }

        if (item.GithubRepository != null)
        {
            var source = FindDirectGithubRepo(item, config);
            if (source != null)
            {
                source.InstalledVersion = versionToTrack;
            }
        }

        if (item.MonkeForgeId != null)
        {
            var source = FindDirectMonkeForgeRepo(item, config);
            if (source != null)
            {
                source.InstalledVersion = versionToTrack;
                if (!string.IsNullOrWhiteSpace(item.MonkeForgeFileName))
                {
                    source.MonkeForgeFileName = item.MonkeForgeFileName;
                }
            }
        }

        if (normalizedDllVersion != null)
        {
            config.InstalledModVersions[GetLocalVersionKey(item.Name)] = normalizedDllVersion;
        }
    }

    public static bool ReconcileAndPersistVersions(
        IReadOnlyList<ModItem> installedMods,
        IReadOnlyList<RepoModItem> repoMods,
        AppConfig config)
    {
        bool dirty = false;
        var realVersions = new Dictionary<ModItem, string>();

        foreach (var mod in installedMods)
        {
            string realVersion = (mod.Version ?? "").Trim();
            realVersions[mod] = realVersion;
            mod.HasUpdate = false;
            mod.NewVersion = "";

            if (!string.IsNullOrWhiteSpace(realVersion))
            {
                string localKey = GetLocalVersionKey(mod.Name);
                if (!config.InstalledModVersions.TryGetValue(localKey, out string? savedLocal) ||
                    !string.Equals(savedLocal, realVersion, StringComparison.Ordinal))
                {
                    config.InstalledModVersions[localKey] = realVersion;
                    dirty = true;
                }
            }
        }

        var matchedPairs = new List<(RepoModItem RepoMod, ModItem Installed)>();
        var highestSavedRepoVersion = new Dictionary<ModItem, string>();

        foreach (var repoMod in repoMods)
        {
            ModItem? installed = FindInstalledMatch(repoMod, installedMods);
            if (installed == null)
            {
                repoMod.IsInstalled = false;
                repoMod.InstalledVersion = "";
                repoMod.CanUpdate = false;
                continue;
            }

            matchedPairs.Add((repoMod, installed));
            if (TryGetSavedRepoVersion(repoMod, config, out string saved))
            {
                if (!highestSavedRepoVersion.TryGetValue(installed, out string? currentBest) ||
                    ModService.IsNewer(currentBest, saved))
                {
                    highestSavedRepoVersion[installed] = saved;
                }
            }
        }

        foreach (var (repoMod, installed) in matchedPairs)
        {
            repoMod.IsInstalled = true;
            string realVersion = realVersions[installed];
            string effectiveVersion = "";

            if (TryGetSavedRepoVersion(repoMod, config, out string savedVersion))
            {
                if (!string.IsNullOrWhiteSpace(realVersion) && ModService.IsNewer(savedVersion, realVersion))
                {
                    effectiveVersion = realVersion;
                    if (SaveRepoVersion(repoMod, realVersion, config))
                    {
                        dirty = true;
                    }
                }
                else
                {
                    effectiveVersion = savedVersion;
                }
            }
            else if (highestSavedRepoVersion.TryGetValue(installed, out string? trackedByOtherRepo))
            {
                effectiveVersion = !string.IsNullOrWhiteSpace(realVersion) &&
                                   ModService.IsNewer(trackedByOtherRepo, realVersion)
                    ? realVersion
                    : trackedByOtherRepo;
            }
            else if (!string.IsNullOrWhiteSpace(realVersion))
            {
                effectiveVersion = realVersion;
                if (SaveRepoVersion(repoMod, realVersion, config))
                {
                    dirty = true;
                }
            }

            repoMod.InstalledVersion = effectiveVersion;
            bool hasDownload = !string.IsNullOrWhiteSpace(repoMod.DownloadUrl) || repoMod.DownloadUrls.Count > 0;
            repoMod.CanUpdate = hasDownload &&
                                !string.IsNullOrWhiteSpace(effectiveVersion) &&
                                ModService.IsNewer(effectiveVersion, repoMod.Version);

            if (string.IsNullOrWhiteSpace(installed.Version) && !string.IsNullOrWhiteSpace(effectiveVersion))
            {
                installed.Version = effectiveVersion;
            }

            if (repoMod.CanUpdate &&
                (!installed.HasUpdate || ModService.IsNewer(installed.NewVersion, repoMod.Version)))
            {
                installed.HasUpdate = true;
                installed.NewVersion = repoMod.Version;
            }
        }

        return dirty;
    }

    public static bool RemoveTrackedVersions(
        string modName,
        AppConfig config,
        IReadOnlyList<RepoModItem>? repoMods = null)
    {
        if (string.IsNullOrWhiteSpace(modName))
        {
            return false;
        }

        bool removed = false;
        string suffix = $"\n{modName}";
        var keysToRemove = config.InstalledModVersions.Keys
            .Where(key => key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (string key in keysToRemove)
        {
            config.InstalledModVersions.Remove(key);
            removed = true;
        }

        if (repoMods != null)
        {
            var deletedMod = new ModItem { Name = modName };
            foreach (var repoMod in repoMods)
            {
                if (!string.IsNullOrEmpty(repoMod.SourceRepositoryUrl) &&
                    MatchesInstalledMod(repoMod, deletedMod) &&
                    config.InstalledModVersions.Remove(GetInstalledVersionKey(repoMod)))
                {
                    removed = true;
                }
            }
        }

        foreach (var repo in config.Repositories)
        {
            if (repo.InstalledVersion == null)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(repo.GithubRepository) &&
                !string.IsNullOrWhiteSpace(repo.GithubAssetName))
            {
                string derivedName = repo.GithubAssetName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                    ? Path.GetFileNameWithoutExtension(repo.GithubAssetName)
                    : repo.GithubRepository.Split('/').Last();
                if (derivedName.Equals(modName, StringComparison.OrdinalIgnoreCase))
                {
                    repo.InstalledVersion = null;
                    removed = true;
                }
            }
            else if (!string.IsNullOrWhiteSpace(repo.MonkeForgeId))
            {
                string derivedName = MonkeForgeService.DeriveTrackedModName(
                    repo.MonkeForgeModName ?? repo.MonkeForgeId,
                    repo.MonkeForgeFileName ?? "");
                bool matchesCurrentRepoMod = repoMods != null && repoMods.Any(rm =>
                    string.Equals(rm.MonkeForgeId, repo.MonkeForgeId, StringComparison.OrdinalIgnoreCase) &&
                    rm.Name.Equals(modName, StringComparison.OrdinalIgnoreCase));
                if (derivedName.Equals(modName, StringComparison.OrdinalIgnoreCase) || matchesCurrentRepoMod)
                {
                    repo.InstalledVersion = null;
                    removed = true;
                }
            }
        }

        return removed;
    }

    public static RepoModItem? FindBestUpdateCandidate(ModItem installedMod, IReadOnlyList<RepoModItem> repoMods)
    {
        var matches = repoMods
            .Where(repoMod => MatchesInstalledMod(repoMod, installedMod))
            .ToList();
        if (matches.Count == 0)
        {
            return null;
        }

        RepoModItem? bestUpdatable = null;
        foreach (var candidate in matches.Where(m => m.CanUpdate))
        {
            if (bestUpdatable == null || ModService.IsNewer(bestUpdatable.Version, candidate.Version))
            {
                bestUpdatable = candidate;
            }
        }

        if (bestUpdatable != null)
        {
            return bestUpdatable;
        }

        return matches.FirstOrDefault(m => !string.IsNullOrWhiteSpace(m.InstalledVersion)) ?? matches[0];
    }

    private static ModItem? FindInstalledMatch(RepoModItem repoMod, IReadOnlyList<ModItem> installedMods)
    {
        return installedMods.FirstOrDefault(mod => MatchesInstalledMod(repoMod, mod));
    }

    private static bool MatchesInstalledMod(RepoModItem repoMod, ModItem installedMod)
    {
        if (installedMod.Name.Equals(repoMod.Name, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return repoMod.GithubRepository == null &&
               repoMod.MonkeForgeId == null &&
               !string.IsNullOrEmpty(repoMod.DownloadUrl) &&
               Path.GetFileNameWithoutExtension(repoMod.DownloadUrl)
                   .Equals(installedMod.Name, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryGetSavedRepoVersion(RepoModItem repoMod, AppConfig config, out string savedVersion)
    {
        savedVersion = "";

        bool isDirectGithubSource = repoMod.GithubRepository != null && repoMod.GithubAssetNames.Count == 0;
        bool isDirectMonkeForgeSource = repoMod.MonkeForgeId != null;
        if (!isDirectGithubSource && !isDirectMonkeForgeSource && !string.IsNullOrEmpty(repoMod.SourceRepositoryUrl))
        {
            if (config.InstalledModVersions.TryGetValue(GetInstalledVersionKey(repoMod), out string? version) &&
                !string.IsNullOrWhiteSpace(version))
            {
                savedVersion = version.Trim();
                return true;
            }
        }

        if (isDirectGithubSource)
        {
            var source = FindDirectGithubRepo(repoMod, config);
            string? version = source?.InstalledVersion ?? repoMod.InstalledVersion;
            if (!string.IsNullOrWhiteSpace(version))
            {
                savedVersion = version.Trim();
                return true;
            }
        }

        if (isDirectMonkeForgeSource)
        {
            var source = FindDirectMonkeForgeRepo(repoMod, config);
            string? version = source?.InstalledVersion ?? repoMod.InstalledVersion;
            if (!string.IsNullOrWhiteSpace(version))
            {
                savedVersion = version.Trim();
                return true;
            }
        }

        return false;
    }

    private static bool SaveRepoVersion(RepoModItem repoMod, string version, AppConfig config)
    {
        bool changed = false;
        bool isDirectGithubSource = repoMod.GithubRepository != null && repoMod.GithubAssetNames.Count == 0;
        bool isDirectMonkeForgeSource = repoMod.MonkeForgeId != null;

        if (!isDirectGithubSource && !isDirectMonkeForgeSource && !string.IsNullOrEmpty(repoMod.SourceRepositoryUrl))
        {
            string key = GetInstalledVersionKey(repoMod);
            if (!config.InstalledModVersions.TryGetValue(key, out string? existing) ||
                !string.Equals(existing, version, StringComparison.Ordinal))
            {
                config.InstalledModVersions[key] = version;
                changed = true;
            }
        }

        if (isDirectGithubSource)
        {
            var source = FindDirectGithubRepo(repoMod, config);
            if (source != null && !string.Equals(source.InstalledVersion, version, StringComparison.Ordinal))
            {
                source.InstalledVersion = version;
                changed = true;
            }
        }

        if (isDirectMonkeForgeSource)
        {
            var source = FindDirectMonkeForgeRepo(repoMod, config);
            if (source != null && !string.Equals(source.InstalledVersion, version, StringComparison.Ordinal))
            {
                source.InstalledVersion = version;
                changed = true;
            }
        }

        return changed;
    }

    private static RepoItem? FindDirectGithubRepo(RepoModItem repoMod, AppConfig config)
    {
        if (string.IsNullOrWhiteSpace(repoMod.GithubRepository) ||
            string.IsNullOrWhiteSpace(repoMod.GithubAssetName))
        {
            return null;
        }

        return config.Repositories.FirstOrDefault(repo =>
            string.Equals(repo.GithubRepository, repoMod.GithubRepository, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(repo.GithubAssetName, repoMod.GithubAssetName, StringComparison.OrdinalIgnoreCase));
    }

    private static RepoItem? FindDirectMonkeForgeRepo(RepoModItem repoMod, AppConfig config)
    {
        if (string.IsNullOrWhiteSpace(repoMod.MonkeForgeId))
        {
            return null;
        }

        var idMatches = config.Repositories
            .Where(repo => string.Equals(repo.MonkeForgeId, repoMod.MonkeForgeId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (idMatches.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(repoMod.MonkeForgeFileName))
        {
            var exactMatch = idMatches.FirstOrDefault(repo =>
                string.Equals(repo.MonkeForgeFileName, repoMod.MonkeForgeFileName, StringComparison.OrdinalIgnoreCase));
            if (exactMatch != null)
            {
                return exactMatch;
            }
        }

        return idMatches.Count == 1 ? idMatches[0] : idMatches.FirstOrDefault(repo => string.IsNullOrWhiteSpace(repo.MonkeForgeFileName));
    }
}
