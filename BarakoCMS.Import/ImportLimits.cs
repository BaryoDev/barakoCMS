using Microsoft.Extensions.Configuration;

namespace BarakoCMS.Import;

/// <summary>How many records one <c>POST /api/import/content</c> may create.</summary>
/// <remarks>
/// Every record is validated, run through its type's hooks and staged in one unit of work, so the
/// record count is time and memory held by one request. Past the limit the request answers 400
/// before any record is checked.
/// </remarks>
public static class ImportLimits
{
    public const string MaxRecordsKey = "Import:MaxRecords";

    public const int DefaultMaxRecords = 5000;

    public const string MaxUploadBytesKey = "Import:MaxUploadBytes";

    public const long DefaultMaxUploadBytes = 10L * 1024 * 1024;

    public const string MaxSecondsKey = "Import:MaxSeconds";

    public const int DefaultMaxSeconds = 120;

    public const string MaxStoredSheetsKey = "Import:MaxStoredSheets";

    public const int DefaultMaxStoredSheets = 10;

    public const string MaxStoredSheetsPerTenantKey = "Import:MaxStoredSheetsPerTenant";

    public const int DefaultMaxStoredSheetsPerTenant = 100;

    public const string MaxStoredSheetBytesPerTenantKey = "Import:MaxStoredSheetBytesPerTenant";

    public const long DefaultMaxStoredSheetBytesPerTenant = 200L * 1024 * 1024;

    public const string MaxStoredSheetBytesKey = "Import:MaxStoredSheetBytes";

    public const long DefaultMaxStoredSheetBytes = 1024L * 1024 * 1024;

    public const string KeepSheetsKey = "Import:KeepSheets";

    public const string MaxSheetRowsKey = "Import:MaxSheetRows";

    public const int DefaultMaxSheetRows = 50_000;

    public const string InlineRowsKey = "Import:InlineRows";

    public const int DefaultInlineRows = 500;

    public const string MaxReportedErrorsKey = "Import:MaxReportedErrors";

    public const int DefaultMaxReportedErrors = 500;

    public const string JobRetentionDaysKey = "Import:JobRetentionDays";

    public const int DefaultJobRetentionDays = 7;

    /// <summary>Rows one background batch writes, each batch in a transaction of its own.</summary>
    public const int BackgroundBatchRows = 200;

    /// <summary>Largest spreadsheet <c>POST /api/import/spreadsheet</c> reads. Default 10 MB.</summary>
    public static long MaxUploadBytes(IConfiguration configuration) =>
        configuration.GetValue<long?>(MaxUploadBytesKey) is > 0 and var bytes ? bytes : DefaultMaxUploadBytes;

    /// <summary>How long a spreadsheet import may run before it is stopped and rolled back. Default 120.</summary>
    public static int MaxSeconds(IConfiguration configuration) =>
        configuration.GetValue<int?>(MaxSecondsKey) is > 0 and var seconds ? seconds : DefaultMaxSeconds;

    /// <summary>How many analyzed sheets one user keeps in one tenant. The oldest go first. Default 10.</summary>
    public static int MaxStoredSheets(IConfiguration configuration) =>
        configuration.GetValue<int?>(MaxStoredSheetsKey) is > 0 and var sheets ? sheets : DefaultMaxStoredSheets;

    /// <summary>
    /// How many unexpired analyzed sheets one tenant holds in all. Past it analyze previews and keeps
    /// nothing. Default 100: ten users at their own limit. At the 10 MB upload size that is about 1 GiB,
    /// which <see cref="MaxStoredSheetBytesPerTenant"/> cuts to 200 MiB first.
    /// </summary>
    public static int MaxStoredSheetsPerTenant(IConfiguration configuration) =>
        configuration.GetValue<int?>(MaxStoredSheetsPerTenantKey) is > 0 and var sheets ? sheets : DefaultMaxStoredSheetsPerTenant;

    /// <summary>
    /// How many bytes of unexpired analyzed sheets one tenant holds in all. A sheet that would take
    /// the tenant past it is previewed and kept nowhere, as at the count limit. Default 200 MiB.
    /// </summary>
    public static long MaxStoredSheetBytesPerTenant(IConfiguration configuration) =>
        configuration.GetValue<long?>(MaxStoredSheetBytesPerTenantKey) is > 0 and var bytes
            ? bytes
            : DefaultMaxStoredSheetBytesPerTenant;

    /// <summary>
    /// How many bytes of unexpired analyzed sheets the whole deployment holds, every tenant counted.
    /// Past it analyze previews and keeps nothing. Default 1 GiB.
    /// </summary>
    public static long MaxStoredSheetBytes(IConfiguration configuration) =>
        configuration.GetValue<long?>(MaxStoredSheetBytesKey) is > 0 and var bytes
            ? bytes
            : DefaultMaxStoredSheetBytes;

    /// <summary>
    /// Whether analyze keeps the file for the import by id. Default true. False keeps nothing, and
    /// analyze answers with no <c>sheetId</c>, as it did before the id existed.
    /// </summary>
    public static bool KeepSheets(IConfiguration configuration) =>
        configuration.GetValue<bool?>(KeepSheetsKey) ?? true;

    /// <summary>
    /// Most rows an analyzed sheet may use, the header included, and so the most a background import
    /// may create. Analyze refuses a larger sheet. Default 50,000.
    /// </summary>
    public static int MaxSheetRows(IConfiguration configuration) =>
        configuration.GetValue<int?>(MaxSheetRowsKey) is > 0 and var rows ? rows : DefaultMaxSheetRows;

    /// <summary>
    /// Data rows up to which an import by sheet id runs inside the request, as it always did. Past
    /// it the import runs in the background. Default 500, the size of the analyze preview.
    /// </summary>
    public static int InlineRows(IConfiguration configuration) =>
        configuration.GetValue<int?>(InlineRowsKey) is > 0 and var rows ? rows : DefaultInlineRows;

    /// <summary>Rows with an error one job lists. The count of failed rows is never cut. Default 500.</summary>
    public static int MaxReportedErrors(IConfiguration configuration) =>
        configuration.GetValue<int?>(MaxReportedErrorsKey) is > 0 and var errors ? errors : DefaultMaxReportedErrors;

    /// <summary>How long a finished job stays readable. Default 7 days.</summary>
    public static int JobRetentionDays(IConfiguration configuration) =>
        configuration.GetValue<int?>(JobRetentionDaysKey) is > 0 and var days ? days : DefaultJobRetentionDays;

    /// <summary>The configured limit, or the default when it is missing or not positive.</summary>
    public static int MaxRecords(IConfiguration configuration)
    {
        var configured = configuration.GetValue<int?>(MaxRecordsKey);
        return configured is > 0 ? configured.Value : DefaultMaxRecords;
    }
}
