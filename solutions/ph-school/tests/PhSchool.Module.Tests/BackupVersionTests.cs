using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using Xunit;

namespace PhSchool.Module.Tests;

/// <summary>A backup carries the number in run/version, and a program with a lower one refuses it.</summary>
public class BackupVersionTests
{
    // The number, and a sum of the records it stands for.
    private const string Known = "1 27d95b3168cc";

    [Fact]
    public void The_version_of_a_backup_goes_up_whenever_a_type_of_record_changes()
    {
        var types = SchoolTypeDefinitions.All();
        types.Should().NotBeEmpty();
        var records = types.OrderBy(t => t.Name, StringComparer.Ordinal).SelectMany(type => type.Fields
            .Select(f => $"{type.Name}.{f.Name} {f.Type} {f.ReferenceType} {string.Join(',', f.Options?.Select(o => o.Value) ?? [])}")
            .Concat(type.Lifecycle?.States.Select(s => $"{type.Name} state {s}") ?? [])
            .Order(StringComparer.Ordinal));
        var sum = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', records))))[..12];

        $"{File.ReadAllText(VersionFile()).Trim()} {sum}".Should().Be(Known,
            "when the records change, the number in run/version goes up by one and both are written here, so that an older program refuses the backups of this one");
    }

    private static string VersionFile()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder!.FullName, "run", "version")))
        {
            folder = folder.Parent;
        }

        return Path.Combine(folder.FullName, "run", "version");
    }
}
