#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

namespace PhSchool.Rules.Forms.Workbooks;

/// <summary>
/// A workbook that is damaged, unsafe to open, or that cannot take what was asked. The message names
/// cells and parts, never a value being filled in.
/// </summary>
public sealed class WorkbookException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>How much of an unknown file the reader is willing to unpack.</summary>
/// <param name="MaxXmlNodes">
/// Elements and attributes in all sheets together. A few bytes of XML take a hundred in memory, so the size of
/// a part does not limit what it costs. A cell with an address, a style and a value counts as five.
/// </param>
/// <param name="MaxDepth">Elements inside each other. The deepest of the official blanks has 15.</param>
/// <param name="MaxAttributes">On one element. The most in the official blanks is 13.</param>
/// <param name="MaxNamespaces">Declared in one part. The most in the official blanks is 26.</param>
/// <param name="MaxMerges">Merged ranges on one sheet. The most in the official blanks is 708.</param>
public sealed record WorkbookLimits(
    int MaxFileBytes = 10 * 1024 * 1024,
    int MaxEntries = 2_000,
    int MaxEntryBytes = 32 * 1024 * 1024,
    int MaxTotalBytes = 64 * 1024 * 1024,
    int MaxCompressionRatio = 200,
    int MaxXmlNodes = 1_000_000,
    int MaxDepth = 64,
    int MaxAttributes = 64,
    int MaxNamespaces = 256,
    int MaxMerges = 20_000)
{
    public static WorkbookLimits Default { get; } = new();
}
