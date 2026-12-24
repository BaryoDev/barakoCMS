namespace PhSchool.Rules.Forms.Workbooks;

/// <summary>
/// A workbook that is damaged, unsafe to open, or that cannot take what was asked. The message names
/// cells and parts, never a value being filled in.
/// </summary>
public sealed class WorkbookException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>How much of an unknown file the reader is willing to unpack.</summary>
public sealed record WorkbookLimits(
    int MaxFileBytes = 10 * 1024 * 1024,
    int MaxEntries = 2_000,
    int MaxEntryBytes = 32 * 1024 * 1024,
    int MaxTotalBytes = 64 * 1024 * 1024,
    int MaxCompressionRatio = 200)
{
    public static WorkbookLimits Default { get; } = new();
}
