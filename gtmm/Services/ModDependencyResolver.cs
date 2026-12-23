using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using gtmm.Models;

namespace gtmm.Services;

public static class ModDependencyResolver
{
    public static List<RepoModItem> ResolveInstallOrder(
        RepoModItem target,
        IReadOnlyList<RepoModItem> allRepoMods,
        IReadOnlySet<string> installedNames)
    {
        var states = new Dictionary<RepoModItem, int>();
        var path = new List<string>();
        var installOrder = new List<RepoModItem>();

        void Visit(RepoModItem current)
        {
            if (states.TryGetValue(current, out int state))
            {
                if (state == 2) return;
                if (state == 1)
                {
                    int cycleStart = path.FindIndex(name =>
                        name.Equals(current.Name, StringComparison.OrdinalIgnoreCase));
                    var cycle = path.Skip(Math.Max(cycleStart, 0)).Append(current.Name);
                    throw new InvalidDataException($"Dependency cycle: {string.Join(" -> ", cycle)}.");
                }
            }

            states[current] = 1;
            path.Add(current.Name);
            foreach (string dependencyName in current.Dependencies)
            {
                if (dependencyName.Equals("BepInEx", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                List<RepoModItem> matches = FindDependencyMatches(current, dependencyName, allRepoMods);
                if (matches.Count == 0)
                {
                    throw new InvalidDataException(
                        $"'{current.Name}' requires '{dependencyName}', but it was not found in any enabled repository.");
                }
                if (matches.Count > 1)
                {
                    throw new InvalidDataException(
                        $"'{dependencyName}' is listed in multiple enabled repositories. Keep only one source for this dependency.");
                }

                Visit(matches[0]);
            }

            path.RemoveAt(path.Count - 1);
            states[current] = 2;
            if (!installedNames.Contains(current.Name) || ReferenceEquals(current, target))
            {
                installOrder.Add(current);
            }
        }

        Visit(target);
        return installOrder;
    }

    private static List<RepoModItem> FindDependencyMatches(
        RepoModItem current,
        string dependencyName,
        IReadOnlyList<RepoModItem> allRepoMods)
    {
        if (!string.IsNullOrWhiteSpace(current.SourceRepositoryUrl))
        {
            var sameRepoMatches = allRepoMods
                .Where(candidate =>
                    candidate.SourceRepositoryUrl.Equals(current.SourceRepositoryUrl, StringComparison.OrdinalIgnoreCase) &&
                    candidate.Name.Equals(dependencyName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (sameRepoMatches.Count > 0)
            {
                return sameRepoMatches;
            }
        }

        return allRepoMods
            .Where(candidate => candidate.Name.Equals(dependencyName, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }
}
