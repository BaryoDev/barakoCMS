#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

using System.Security.Cryptography;
using PhSchool.Rules.Forms.Workbooks;

namespace PhSchool.Rules.Forms.Blanks;

/// <summary>
/// The one file a map is for. Any other file is refused before it is unpacked or read, because a file that only
/// looks like the blank can hold a learner's name or a macro in a part nobody thought of.
/// </summary>
/// <param name="Name">What the file is called in <c>forms/blanks.tsv</c>, not what the site calls it.</param>
/// <param name="Sha256">Hex of the file the map was made from.</param>
/// <param name="AlsoIssuedAs">The same form in files DepEd issued at another time. None is added before somebody looked through it.</param>
public sealed record BlankFile(string Name, string Sha256, string SourcePage, IReadOnlyList<ReissuedBlank>? AlsoIssuedAs = null)
{
    public const string NotTheOriginal =
        "This is not the original file from DepEd, or it was opened and saved again. Download it again from the page below and choose that file without opening it.";

    public IReadOnlyList<ReissuedBlank> AlsoIssuedAs { get; init; } = AlsoIssuedAs ?? [];

    private IEnumerable<string> Sums => AlsoIssuedAs.Select(other => other.Sha256).Prepend(Sha256);

    public bool Is(byte[] file)
    {
        string sum = Convert.ToHexString(SHA256.HashData(file));
        return Sums.Any(known => string.Equals(known, sum, StringComparison.OrdinalIgnoreCase));
    }

    /// <exception cref="WorkbookException">It is another file.</exception>
    internal void Require(byte[] file)
    {
        if (!Is(file))
        {
            throw new WorkbookException($"{NotTheOriginal} {SourcePage}");
        }
    }

    internal IEnumerable<string> Check()
    {
        IEnumerable<string> wrong = Sums.Where(sum => sum.Length != 2 * SHA256.HashSizeInBytes || !sum.All(char.IsAsciiHexDigit)).Select(sum => $"'{sum}' is not a SHA-256 sum.");
        return wrong.Concat(AlsoIssuedAs.Where(other => string.IsNullOrWhiteSpace(other.WhatWasChecked)).Select(other => $"{other.Sha256} is accepted without saying what was checked."));
    }
}

/// <param name="WhatWasChecked">What somebody compared with the first file before this one was added.</param>
public sealed record ReissuedBlank(string Sha256, string WhatWasChecked);
