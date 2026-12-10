namespace barakoCMS.Features.Config.Packages;

/// <summary>A module as the host knows it: whether it runs, and the version it reports, if any.</summary>
internal sealed record ModuleFact(string Name, bool Enabled, string? Version);

/// <summary>Checks what a solution package needs against the server it is installed on.</summary>
internal static class PackageRequirements
{
    /// <summary>
    /// One line for each requirement that does not hold. Empty when they all do. The core version is
    /// this server's, as <c>GET /api/meta</c> reports it.
    /// </summary>
    public static List<string> Check(PackageRequires requires, string coreVersion, IReadOnlyCollection<ModuleFact> modules)
    {
        var problems = new List<string>();
        if (requires.Core is { } core)
        {
            CheckCore(core, coreVersion, problems);
        }

        foreach (var (name, range) in requires.Modules.OrderBy(m => m.Key, StringComparer.Ordinal))
        {
            var module = modules.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.Ordinal));
            if (module is not { Enabled: true })
            {
                problems.Add($"Module '{name}' is not installed or not enabled.");
            }
            else if (range.Length > 0)
            {
                CheckModule(module, range, problems);
            }
        }

        return problems;
    }

    private static void CheckCore(string range, string coreVersion, List<string> problems)
    {
        if (!TryParse(coreVersion, out var version))
        {
            problems.Add($"This server reports version '{coreVersion}', which is not a semantic version, so 'requires.core' cannot be checked.");
        }
        else if (SemVerRange.TryParse(range, out var wanted, out _) && !wanted.Satisfies(version))
        {
            problems.Add($"This package needs core '{range}', and this server is {coreVersion}.");
        }
    }

    private static void CheckModule(ModuleFact module, string range, List<string> problems)
    {
        if (module.Version is null)
        {
            problems.Add($"Module '{module.Name}' does not report a version, so the range '{range}' cannot be checked.");
        }
        else if (!TryParse(module.Version, out var version))
        {
            problems.Add($"Module '{module.Name}' reports version '{module.Version}', which is not a semantic version, so the range '{range}' cannot be checked.");
        }
        else if (SemVerRange.TryParse(range, out var wanted, out _) && !wanted.Satisfies(version))
        {
            problems.Add($"Module '{module.Name}' is {module.Version}, and this package needs '{range}'.");
        }
    }

    /// <summary>A version as a build writes it, which may end in <c>+</c> and a commit.</summary>
    private static bool TryParse(string text, out SemVer version)
    {
        var plus = text.IndexOf('+', StringComparison.Ordinal);
        return SemVer.TryParse(plus < 0 ? text : text[..plus], out version, out _);
    }
}
