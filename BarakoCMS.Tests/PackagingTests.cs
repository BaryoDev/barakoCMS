using Xunit;
using FluentAssertions;
using System.Xml.Linq;

namespace BarakoCMS.Tests;

/// <summary>
/// Guardrails for what every published package must carry.
///
/// These exist because packaging mistakes are invisible until someone else hits them: a module with
/// no README renders as a blank page on nuget.org, a missing discovery tag means it never shows up
/// alongside its siblings, and a module whose source moved without its version moving is silently
/// skipped by <c>--skip-duplicate</c> and simply never ships. That last one has swallowed a fix
/// twice, once a security fix.
///
/// A convention nothing enforces is a convention that decays as modules are added, so it is checked
/// here rather than written down and hoped for.
/// </summary>
public class PackagingTests
{

    /// <summary>Every project that produces a NuGet package, with its parsed csproj.</summary>
    public static TheoryData<string> PackableProjects()
    {
        var data = new TheoryData<string>();
        foreach (var (path, _) in Packable()) data.Add(Path.GetFileName(Path.GetDirectoryName(path))!);
        return data;
    }


    /// <summary>
    /// Whether any directory from <paramref name="start"/> up to but excluding <paramref name="root"/>
    /// holds its own <c>.git</c>, which makes it a separate checkout.
    /// </summary>
    private static bool HasOwnGitEntryBelow(string root, string start)
    {
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        var dir = new DirectoryInfo(Path.GetFullPath(start));

        while (dir is not null
            && dir.FullName.TrimEnd(Path.DirectorySeparatorChar) != rootFull)
        {
            var git = Path.Combine(dir.FullName, ".git");
            if (File.Exists(git) || Directory.Exists(git)) return true;
            dir = dir.Parent;
        }

        return false;
    }

    private static List<(string Path, XDocument Doc)> Packable()
    {
        var found = new List<(string, XDocument)>();
        var root = RepoPaths.Root;
        foreach (var proj in Directory.EnumerateFiles(root, "*.csproj", SearchOption.AllDirectories))
        {
            if (proj.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")) continue;

            // The module template's content is a project for somebody else's repository, with its
            // own props file. ModuleTemplateTests reads it and scripts/check-module-template.sh
            // builds and packs what it generates, so the rules for this repository's packages are
            // not applied to it here.
            if (proj.Contains($"{Path.DirectorySeparatorChar}templates{Path.DirectorySeparatorChar}")) continue;

            // Nested working copies are not this checkout.
            //
            // Detected by looking for a .git entry between the project and the root, rather than by
            // matching path text. A git worktree writes .git as a FILE in its own root, not a
            // directory, and it can live anywhere, so a check for a ".claude" or ".git" path
            // segment misses a worktree created as ./wt or ../elsewhere-inside-the-repo. Anything
            // with its own .git below the root is a separate checkout by definition.
            if (HasOwnGitEntryBelow(root, Path.GetDirectoryName(proj)!)) continue;
            var doc = XDocument.Load(proj);
            var packable = doc.Descendants("IsPackable").FirstOrDefault()?.Value;
            if (string.Equals(packable, "true", StringComparison.OrdinalIgnoreCase))
                found.Add((proj, doc));
        }
        // A scan that finds nothing would make every assertion over this list hold vacuously, which
        // is exactly what an over-broad exclusion produces and is invisible in a green run.
        found.Should().NotBeEmpty("the repository has packable projects, so finding none means the "
                                + "scan excluded them rather than that they are absent");
        return found;
    }

    private static string ProjectDir(string name) =>
        Packable().Single(p => Path.GetFileName(Path.GetDirectoryName(p.Path)) == name).Path is var path
            ? Path.GetDirectoryName(path)!
            : throw new InvalidOperationException(name);

    [Fact]
    public void There_are_packable_projects_to_check()
    {
        // Guards the guard: if the discovery ever breaks, every other test here would vacuously pass.
        Packable().Should().HaveCountGreaterThan(5);
    }

    [Theory]
    [MemberData(nameof(PackableProjects))]
    public void Every_package_ships_a_readme(string project)
    {
        // NuGet renders this as the package page. Without it the page is blank, which is where
        // someone decides whether to trust the package at all.
        File.Exists(Path.Combine(ProjectDir(project), "README.md"))
            .Should().BeTrue($"{project} is published to NuGet, so it needs a README.md next to its .csproj");
    }

    [Theory]
    [MemberData(nameof(PackableProjects))]
    public void Every_module_readme_teaches_the_package_reference_as_the_install(string project)
    {
        // Core is not a module and has no install section. The test host, the dotnet new template,
        // the contract package and the service conformance pack are packages too, and not modules
        // either: there is nothing in them to enable.
        if (project is "barakoCMS" or "BarakoCMS.Testing" or "BarakoCMS.Templates" or "BarakoCMS.Abstractions"
            or "BarakoCMS.Service.Conformance") return;

        // The README is the package page on nuget.org. Since discovery from the dependency context
        // (#172), the install is the package reference plus a restart and the enabled list decides
        // whether the module runs; a README that still leads with modules.Add teaches the long way.
        var readme = File.ReadAllText(Path.Combine(ProjectDir(project), "README.md"));

        readme.Should().Contain($"dotnet add package {project}",
            $"{project}'s README must show the package reference as the install");
        readme.Should().Contain("BarakoCMS:Modules:Enabled",
            $"{project}'s README must say the enabled list decides whether it runs");
        readme.Should().Contain("modules.Add(new ",
            $"{project}'s README must still show the explicit add as the override");
    }

    [Theory]
    [MemberData(nameof(PackableProjects))]
    public void Every_package_declares_an_id_a_version_and_a_description(string project)
    {
        var doc = Packable().Single(p => Path.GetFileName(Path.GetDirectoryName(p.Path)) == project).Doc;

        doc.Descendants("PackageId").FirstOrDefault()?.Value
            .Should().NotBeNullOrWhiteSpace($"{project} needs an explicit PackageId");
        doc.Descendants("Version").FirstOrDefault()?.Value
            .Should().NotBeNullOrWhiteSpace($"{project} needs a Version — the release gate reads it");
        doc.Descendants("Description").FirstOrDefault()?.Value
            .Should().NotBeNullOrWhiteSpace($"{project} needs a Description — it is the one line shown in search results");
    }

    [Theory]
    [MemberData(nameof(PackableProjects))]
    public void No_module_pins_metadata_that_belongs_in_the_shared_props(string project)
    {
        var doc = Packable().Single(p => Path.GetFileName(Path.GetDirectoryName(p.Path)) == project).Doc;

        // Shared metadata drifts the moment it is duplicated: one module keeps an old licence or
        // loses the icon, and nothing notices until it is published.
        foreach (var shared in new[]
                 {
                     "PackageIcon", "PackageTags", "PackageLicenseExpression",
                     "Copyright", "RepositoryUrl", "TargetFramework",
                 })
        {
            doc.Descendants(shared).Should().BeEmpty(
                $"{project} should inherit {shared} from Directory.Build.props rather than setting its own");
        }
    }

    [Fact]
    public void The_shared_props_carry_the_packaging_metadata()
    {
        var props = XDocument.Load(Path.Combine(RepoPaths.Root, "Directory.Build.props"));

        foreach (var required in new[]
                 {
                     "PackageIcon", "PackageTags", "PackageLicenseExpression", "Copyright",
                     "RepositoryUrl", "PackageProjectUrl", "GenerateDocumentationFile",
                     "IncludeSymbols", "PublishRepositoryUrl",
                 })
        {
            props.Descendants(required).Should().NotBeEmpty(
                $"{required} is what makes every package land on nuget.org complete");
        }

        // The discovery tag is the whole point of tagging: one search returns the module set.
        props.Descendants("PackageTags").Single().Value
            .Should().Contain("barakocms-module");
    }

    /// <summary>
    /// A first-party module and BarakoCMS.Testing build with CS0618 and CS0612 as errors, and the
    /// projects that still carry the compatibility paths do not.
    /// </summary>
    /// <remarks>
    /// Reads the condition on the property group in Directory.Build.props and applies it to the
    /// project names, rather than running MSBuild for each project. A project that stops matching,
    /// or a condition edited away, fails here.
    /// </remarks>
    [Fact]
    public void Every_first_party_module_and_the_test_host_builds_with_obsolete_use_as_an_error()
    {
        var props = XDocument.Load(Path.Combine(RepoPaths.Root, "Directory.Build.props"));
        var group = props.Descendants("PropertyGroup").Single(g =>
            g.Element("WarningsAsErrors")?.Value is { } v && v.Contains("CS0618") && v.Contains("CS0612"));
        var condition = (string?)group.Attribute("Condition");
        condition.Should().NotBeNullOrWhiteSpace("the guard applies to named projects only");

        var prefix = System.Text.RegularExpressions.Regex.Match(condition!, @"StartsWith\('([^']+)'\)").Groups[1].Value;
        var excluded = System.Text.RegularExpressions.Regex
            .Matches(condition!, @"'\$\(MSBuildProjectName\)'\s*!=\s*'([^']+)'")
            .Select(m => m.Groups[1].Value)
            .ToList();
        prefix.Should().NotBeEmpty();
        excluded.Should().NotBeEmpty();

        bool Guarded(string project) => project.StartsWith(prefix, StringComparison.Ordinal) && !excluded.Contains(project);

        // The modules are the projects that carry the module assembly attribute, found rather than listed.
        var modules = Directory.EnumerateFiles(RepoPaths.Root, "*.csproj", SearchOption.AllDirectories)
            .Where(p => Path.GetRelativePath(RepoPaths.Root, p).Split(Path.DirectorySeparatorChar) is [var top, _]
                        && top.StartsWith("BarakoCMS.", StringComparison.Ordinal))
            .Where(p => File.ReadAllText(p).Contains("BarakoModuleAssembly"))
            .Select(p => Path.GetFileNameWithoutExtension(p))
            .ToList();

        modules.Should().NotBeEmpty("the scan found no module project, so it checked nothing");
        modules.Should().Contain("BarakoCMS.Pages");

        foreach (var project in modules.Append("BarakoCMS.Testing"))
        {
            Guarded(project).Should().BeTrue($"{project} must build with obsolete use as an error");
        }

        foreach (var project in new[]
                 {
                     "BarakoCMS.Abstractions", "BarakoCMS.Tests", "BarakoCMS.Suite", "BarakoCMS.Templates",
                     "BarakoCMS.AppHost", "barakoCMS",
                 })
        {
            Guarded(project).Should().BeFalse($"{project} still carries the compatibility paths or is not a module");
        }
    }

    [Fact]
    public void The_icon_referenced_by_the_shared_props_exists_and_is_a_real_png()
    {
        var icon = Path.Combine(RepoPaths.Root, "assets", "icon.png");
        File.Exists(icon).Should().BeTrue("every package references assets/icon.png");

        // NuGet rejects an icon over 1MB and does not accept SVG, so check it is genuinely a PNG
        // rather than a renamed file — the pack succeeds either way and the push is what fails.
        var header = new byte[8];
        using (var fs = File.OpenRead(icon)) fs.ReadExactly(header);
        header.Should().Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A },
            "the icon must be a real PNG");
        new FileInfo(icon).Length.Should().BeLessThan(1024 * 1024, "NuGet rejects icons over 1MB");
    }
}
