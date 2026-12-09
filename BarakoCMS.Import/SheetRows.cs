using System.Text.Json;
using barakoCMS.Models;
using Microsoft.Extensions.Configuration;
using Talaan;

namespace BarakoCMS.Import;

/// <summary>
/// Turning the rows of a parsed sheet into records for a content type. The inline import and the
/// background job both read rows here, so the two cannot disagree on what a row holds.
/// </summary>
internal static class SheetRows
{
    /// <summary>The record a data row makes: each mapped, non-blank cell under its field's name.</summary>
    public static Dictionary<string, object> ReadRow(SheetData sheet, int row, Dictionary<string, int> mapping)
    {
        var record = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (var (field, column) in mapping)
        {
            var cell = sheet.At(row, column);
            if (!cell.IsBlank)
                record[field] = cell.AsString();
        }

        return record;
    }

    /// <summary>The mapping, or null with the reason in <paramref name="problem"/>.</summary>
    public static Dictionary<string, int>? ReadMapping(
        string json, ContentTypeDefinition definition, int columns, out string? problem)
    {
        problem = null;
        Dictionary<string, int>? mapping;
        try
        {
            mapping = JsonSerializer.Deserialize<Dictionary<string, int>>(json);
        }
        catch (JsonException)
        {
            mapping = null;
        }

        if (mapping is null || mapping.Count == 0)
        {
            problem = "Mapping must be a JSON object of field name to column index, for example {\"Title\":0}.";
            return null;
        }

        var repeated = mapping.Keys.GroupBy(k => k, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (repeated is not null)
        {
            problem = $"Mapping names {repeated.Key} more than once, differing only by case.";
            return null;
        }

        foreach (var (field, column) in mapping)
        {
            if (!definition.Fields.Any(f => f is not null && string.Equals(f.Name, field, StringComparison.OrdinalIgnoreCase)))
                problem = $"{definition.Name} has no field named {field}.";
            else if (column < 0 || column >= columns)
                problem = $"Column {column} for {field} is outside the sheet, which has {columns} columns.";

            if (problem is not null)
                return null;
        }

        return mapping;
    }

    /// <summary>
    /// The highest row index any cell may sit at. A kept sheet may be taken by a background import,
    /// which reads more rows than the inline one, so it is held to the larger of the two limits.
    /// </summary>
    public static long RowIndexLimit(IConfiguration configuration, int headerRow, bool kept)
    {
        var rows = kept
            ? Math.Max(ImportLimits.MaxRecords(configuration), ImportLimits.MaxSheetRows(configuration))
            : ImportLimits.MaxRecords(configuration);
        return (long)rows + Math.Max(headerRow, 0) + SpreadsheetGuard.RowMargin;
    }

    /// <summary>The setting a refusal on <see cref="RowIndexLimit"/> names.</summary>
    public static string RowSetting(IConfiguration configuration, bool kept) =>
        kept && ImportLimits.MaxSheetRows(configuration) > ImportLimits.MaxRecords(configuration)
            ? ImportLimits.MaxSheetRowsKey
            : ImportLimits.MaxRecordsKey;

    /// <summary>The refusal when the header row is outside the sheet, or null.</summary>
    public static string? HeaderProblem(int headerRow, SheetData sheet) =>
        headerRow < 0 || headerRow >= sheet.RowCount
            ? $"HeaderRow {headerRow} is outside the sheet, which has {sheet.RowCount} rows."
            : null;

    /// <summary>How many rows below the header hold a mapped value, and how many are blank.</summary>
    public static (int Data, int Blank) Count(SheetData sheet, int headerRow, Dictionary<string, int> mapping)
    {
        int data = 0, blank = 0;
        for (var r = headerRow + 1; r < sheet.RowCount; r++)
        {
            if (IsBlank(sheet, r, mapping))
                blank++;
            else
                data++;
        }

        return (data, blank);
    }

    public static bool IsBlank(SheetData sheet, int row, Dictionary<string, int> mapping) =>
        mapping.Values.All(column => sheet.At(row, column).IsBlank);

    /// <summary>
    /// How many rows the sheet uses: up to the last one that holds any value, the header included. A
    /// trailing run of formatted blank rows is not counted, so a sheet with a hundred rows of data is
    /// not refused for the empty range an editor left under it.
    /// </summary>
    public static int UsedRows(SheetData sheet)
    {
        for (var r = sheet.RowCount - 1; r >= 0; r--)
        {
            if (sheet.Rows[r].Any(cell => !cell.IsBlank))
                return r + 1;
        }

        return 0;
    }
}
