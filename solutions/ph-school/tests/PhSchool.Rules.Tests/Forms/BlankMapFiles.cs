using System.Runtime.CompilerServices;
using PhSchool.Rules.Forms.Blanks;
using Xunit;

namespace PhSchool.Rules.Tests.Forms;

internal static class BlankMapFiles
{
    /// <summary>A folder with the official blanks, made by forms/fetch-blanks.sh. They are not part of the repository.</summary>
    public const string FolderVariable = "PHSCHOOL_BLANKS";

    public static string MapFolder { get; } = Path.GetFullPath(Path.Combine(Here(), "../../../forms/maps"));

    public static string LayoutFolder { get; } = Path.Combine(MapFolder, "../layouts");

    public static string PinFolder { get; } = Path.Combine(Here(), "Pinned");

    public static BlankMap Map(string name) => BlankMap.Parse(File.ReadAllText(Path.Combine(MapFolder, name + ".json")));

    /// <summary>The blank a map is for. The test is skipped, not passed, where nobody supplied it.</summary>
    public static byte[] Blank(BlankMap map) => Blank(map.Blank);

    public static byte[] Blank(BlankFile blank)
    {
        string? folder = Environment.GetEnvironmentVariable(FolderVariable);
        Assert.SkipWhen(string.IsNullOrEmpty(folder), $"{FolderVariable} does not name a folder with the official blanks.");
        string file = Path.Combine(folder!, blank.Name);
        Assert.SkipUnless(File.Exists(file), $"{blank.Name} is not in the folder with the official blanks.");
        return File.ReadAllBytes(file);
    }

    private static string Here([CallerFilePath] string file = "") => Path.GetDirectoryName(file)!;
}
