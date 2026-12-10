using barakoCMS.Infrastructure.Auth;
using barakoCMS.Modules;
using FastEndpoints;
using Marten;
using Microsoft.Extensions.Logging;
using Talaan;

namespace BarakoCMS.Import.Features.Analyze;

public class Response
{
    public int RowCount { get; set; }
    public int ColumnCount { get; set; }
    /// <summary>Best-effort header row (first row with two or more non-blank cells), or -1.</summary>
    public int SuggestedHeaderRow { get; set; }
    public bool Truncated { get; set; }

    /// <summary>
    /// The kept file, to import by id with <c>POST /api/import/spreadsheet</c>. Null when the file is
    /// over <c>Import:MaxUploadBytes</c>, which the import would refuse, or when the caller is not a
    /// user and so could not import it.
    /// </summary>
    public Guid? SheetId { get; set; }

    /// <summary>When the kept file stops being importable and is deleted. Null when no file was kept.</summary>
    public DateTimeOffset? SheetExpiresAt { get; set; }

    public List<List<CellDto>> Rows { get; set; } = new();

    public class CellDto
    {
        public string Kind { get; set; } = "Empty";
        public string Value { get; set; } = string.Empty;
    }
}

/// <summary>
/// POST /api/import/analyze, which accepts an .xlsx/CSV upload and return a typed preview grid so a UI can
/// build a column mapping. It keeps the file for 24 hours, private to the caller and their tenant, and
/// returns its id, so the import can name the file instead of receiving it again.
/// </summary>
public class Endpoint(
    Microsoft.Extensions.Configuration.IConfiguration configuration) : EndpointWithoutRequest<Response>
{
    // Cap the preview so a huge upload can't balloon the response. This bounds what comes back and
    // nothing about what it costs to produce: see SpreadsheetLimits for the half that does.
    private const int MaxPreviewRows = 500;

    public override void Configure()
    {
        Post("/api/import/analyze");
        AllowFileUploads();
        // It had no gate at all before this: any authenticated caller could hand the server a
        // spreadsheet to parse, and parsing is the expensive part. The bulk create next door asks
        // the target content type's own create permission, which is the right question for a write
        // and one this endpoint cannot ask, because the mapping that names the target is built from
        // the preview it is about to return.
        Definition.RequireCapability(
            ImportCapabilities.AnalyzeSpreadsheets, ImportCapabilities.Defaults.LegacyRoles);
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var file = Files.Count > 0 ? Files[0] : null;
        if (file is null || file.Length == 0)
        {
            AddError("An .xlsx or CSV file is required.");
            await Send.ErrorsAsync(400, ct);
            return;
        }

        // What the import will accept is what is worth keeping: a larger file is previewed as before,
        // and has no id because the import would refuse it.
        var maxUpload = ImportLimits.MaxUploadBytes(configuration);
        var keeping = ImportLimits.KeepSheets(configuration);
        byte[]? kept = null;

        var sheet = await SpreadsheetUpload.ReadAsync(
            file, configuration,
            buffer => SpreadsheetGuard.Check(
                buffer, SpreadsheetLimits.MaxColumns(configuration), SpreadsheetGuard.ExcelMaxRows),
            async message =>
            {
                AddError(message);
                await Send.ErrorsAsync(400, ct);
            },
            ct,
            parsed =>
            {
                if (keeping && parsed.Length <= maxUpload)
                    kept = parsed.ToArray();
            });
        if (sheet is null) return;

        var maxRows = ImportLimits.MaxSheetRows(configuration);
        if (SheetRows.UsedRows(sheet) is var used && used > maxRows)
        {
            AddError(
                $"This sheet uses {used} rows, over the {maxRows} an import will take. Nothing was kept. "
              + $"Split the file, or raise {ImportLimits.MaxSheetRowsKey}.");
            await Send.ErrorsAsync(400, ct);
            return;
        }

        var stored = await KeepAsync(file.FileName, kept, ct);

        var take = Math.Min(sheet.RowCount, MaxPreviewRows);
        var rows = new List<List<Response.CellDto>>(take);
        for (var r = 0; r < take; r++)
        {
            var rowCells = new List<Response.CellDto>(sheet.ColumnCount);
            for (var c = 0; c < sheet.ColumnCount; c++)
            {
                var cell = sheet.At(r, c);
                rowCells.Add(new Response.CellDto { Kind = cell.Kind.ToString(), Value = cell.AsString() });
            }
            rows.Add(rowCells);
        }

        await Send.ResponseAsync(new Response
        {
            RowCount = sheet.RowCount,
            ColumnCount = sheet.ColumnCount,
            SuggestedHeaderRow = SuggestHeaderRow(sheet),
            Truncated = sheet.RowCount > take,
            SheetId = stored?.Id,
            SheetExpiresAt = stored?.ExpiresAt,
            Rows = rows
        }, cancellation: ct);
    }

    /// <summary>Keeps the file for its owner, or returns null when there is no owner or nothing to keep.</summary>
    /// <remarks>
    /// Only a user can import by id, because the import loads the user, so a caller with no user id
    /// (a key bound to a service principal) gets a preview and nothing is stored on its behalf. The
    /// preview is what this call is for, so a store that fails or is full costs the id and not the
    /// preview.
    /// </remarks>
    private async Task<StoredSheet?> KeepAsync(string fileName, byte[]? content, CancellationToken ct)
    {
        if (content is null || !SheetKeeper.TryOwner(User, out var owner))
            return null;

        try
        {
            return await SheetKeeper.KeepAsync(
                Resolve<IDocumentStore>(), Resolve<IDocumentSession>().TenantId, owner, fileName, content,
                ImportLimits.MaxStoredSheets(configuration), ImportLimits.MaxStoredSheetsPerTenant(configuration),
                SheetBudget.From(configuration), Resolve<TimeProvider>().GetUtcNow(), ct, Logger);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "The analyzed sheet was not kept, so the preview has no sheet id.");
            return null;
        }
    }

    private static int SuggestHeaderRow(SheetData sheet)
    {
        // Only rows the preview returns, so a caller can pick the suggestion out of what it sees.
        for (var r = 0; r < Math.Min(sheet.RowCount, MaxPreviewRows); r++)
        {
            var nonBlank = 0;
            for (var c = 0; c < sheet.ColumnCount; c++)
                if (!sheet.At(r, c).IsBlank) nonBlank++;
            if (nonBlank >= 2) return r;
        }
        return -1;
    }
}
