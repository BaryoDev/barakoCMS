using barakoCMS.Core.Interfaces;
using barakoCMS.Core.Validation;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using BarakoCMS.Import.Features.BulkCreate;
using Marten;
using Microsoft.Extensions.DependencyInjection;

namespace BarakoCMS.Import;

/// <summary>What one batch of mapped records came to.</summary>
/// <param name="Claimed">False when the caller's claim found nothing to take, and no row was written.</param>
internal sealed record BatchResult(int Created, List<Response.RowError> Errors, bool Claimed = true);

/// <summary>
/// Writes mapped records through the content create path in one transaction. Shared by the JSON
/// bulk create and the spreadsheet import, so the two cannot drift on what a row means.
/// </summary>
internal static class RecordBatchWriter
{
    /// <param name="rowNumbers">
    /// The number reported for each record in an error. Null reports the record's index.
    /// </param>
    /// <param name="loopLimit">
    /// Stops the row loop with an <see cref="OperationCanceledException"/> after this long. It does
    /// not apply to the commit: once every row is written the commit is not abandoned on a timer, so
    /// a timeout is never reported after a commit.
    /// </param>
    /// <param name="dryRun">Check and write everything, then roll back and keep nothing.</param>
    /// <param name="claim">
    /// Run first, in the batch's own transaction, and answers whether this batch may go on. A false
    /// writes nothing. What it changes commits with the rows or rolls back with them, so a batch that
    /// is refused, times out or fails leaves it as it was.
    /// </param>
    /// <param name="entryIds">
    /// The id each record's entry is written under, in step with <paramref name="records"/>. Null
    /// gives each a fresh one. A background import derives them from its job and row, so a batch run
    /// twice names the same entries.
    /// </param>
    /// <param name="settle">
    /// Run once the rows are written and before the commit, in the batch's own transaction, and only
    /// for a batch that commits. What it stores commits with the rows, so progress cannot be ahead of
    /// or behind what was written.
    /// </param>
    /// <param name="isolateRowFaults">
    /// Report a row whose hook, rule or formula throws as a refused row, naming only the exception's
    /// type, and go on with the rest. Off, the exception ends the request as it always has. A
    /// database error is never isolated: it leaves the batch's transaction unusable, so the batch fails.
    /// </param>
    public static Task<BatchResult> WriteAsync(
        IContentBatchRunner runner,
        IPermissionResolver permissions,
        User user,
        ContentTypeDefinition? definition,
        string contentType,
        ContentStatus status,
        IReadOnlyList<Dictionary<string, object>> records,
        IReadOnlyList<int>? rowNumbers,
        bool continueOnError,
        bool dryRun,
        TimeSpan? loopLimit,
        Microsoft.AspNetCore.Http.HttpContext httpContext,
        CancellationToken ct,
        Func<IDocumentSession, CancellationToken, Task<bool>>? claim = null,
        IReadOnlyList<Guid>? entryIds = null,
        Func<IDocumentSession, BatchResult, CancellationToken, Task>? settle = null,
        bool isolateRowFaults = false)
    {
        var batch = NewBatch(permissions, user, definition);

        // One transaction, each row written before the next is checked, so a lifecycle hook sees
        // the rows before it. Rolled back when a row is refused and the import is all or nothing.
        return runner.RunAsync(async (scope, requestToken) =>
        {
            using var limited = CancellationTokenSource.CreateLinkedTokenSource(requestToken);
            if (loopLimit is { } limit)
                limited.CancelAfter(limit);
            var token = limited.Token;

            var batchSession = scope.GetRequiredService<IDocumentSession>();
            var creator = scope.GetRequiredService<IContentCreator>();

            if (claim is not null && !await claim(batchSession, token))
                return new ContentBatchOutcome<BatchResult>(new BatchResult(0, [], Claimed: false), false);

            var rowErrors = new List<Response.RowError>();
            var written = 0;

            for (var i = 0; i < records.Count; i++)
            {
                var record = records[i] ?? new Dictionary<string, object>();
                ReadAmounts(definition, record);
                var request = new ContentCreateRequest
                {
                    Id = entryIds?[i], ContentType = contentType, Data = record, Status = status,
                };

                var error = await WriteRowAsync(creator, batchSession, request, user.Id, batch, httpContext, isolateRowFaults, token);
                if (error is null)
                    written++;
                else
                    rowErrors.Add(new Response.RowError { Row = rowNumbers is null ? i : rowNumbers[i], Messages = error });
            }

            var commit = !dryRun && (rowErrors.Count == 0 || continueOnError);
            var created = rowErrors.Count == 0 || continueOnError ? written : 0;
            var result = new BatchResult(created, rowErrors);
            if (commit && settle is not null)
                await settle(batchSession, result, token);

            return new ContentBatchOutcome<BatchResult>(result, commit);
        }, ct);
    }

    // Every record goes through the content create write path, the same as POST /api/contents:
    // a field the caller may not see is dropped, the record is validated, and the type's
    // lifecycle hooks run. The batch carries the definition, and what earlier rows claimed, so
    // a singleton type takes one row and two rows cannot share a slug. Admit asks whether the
    // create rule holds for each row as it will be stored, before the batch counts the row.
    private static ContentCreateBatch NewBatch(IPermissionResolver permissions, User user, ContentTypeDefinition? definition)
    {
        var batch = new ContentCreateBatch
        {
            Admit = async (request, token) =>
            {
                var asStored = new Content
                {
                    Id = Guid.NewGuid(),
                    ContentType = request.ContentType,
                    Data = new Dictionary<string, object>(request.Data, request.Data.Comparer),
                    Status = request.Status,
                    CreatedBy = user.Id,
                    LastModifiedBy = user.Id,
                };

                return await permissions.CanPerformActionAsync(user, request.ContentType, "create", asStored, token)
                    ? null
                    : "Your create permission on this content type does not cover this row.";
            },
        };
        if (definition is not null)
            batch.UseSchema(definition);

        return batch;
    }

    /// <summary>The messages when the row is refused, or null when it was written.</summary>
    private static async Task<List<string>?> WriteRowAsync(
        IContentCreator creator, IDocumentSession batchSession, ContentCreateRequest request, Guid userId,
        ContentCreateBatch batch, Microsoft.AspNetCore.Http.HttpContext httpContext, bool isolateRowFaults,
        CancellationToken token)
    {
        try
        {
            var messages = await creator.CheckAsync(request, userId, httpContext, batch, token);
            if (messages.Count > 0)
            {
                // Whatever a hook staged for a row it then refused is not this batch's.
                batchSession.EjectAllPendingChanges();
                return messages.ToList();
            }

            await creator.StageAsync(request, userId, batch, token);
            await batchSession.SaveChangesAsync(token);
            return null;
        }
        catch (Exception ex) when (ex is ContentUniquenessException or ContentCreateRefusedException)
        {
            // A uniqueness rule or the type's numbering refused the row: another entry, stored or
            // an earlier row, holds its values, or the number was taken. A row error like any other.
            batchSession.EjectAllPendingChanges();
            return [ex.Message];
        }
        catch (Exception ex) when (isolateRowFaults && IsRowFault(ex))
        {
            // Only the type: what a hook or a formula throws can quote the row's values.
            batchSession.EjectAllPendingChanges();
            return [$"This row could not be written ({ex.GetType().Name})."];
        }
    }

    /// <summary>
    /// A fault of the row's own code (a hook, a rule, a formula) and not of the cancellation or the
    /// database. A database error aborts the batch's transaction, so going on would fail every row after it.
    /// </summary>
    private static bool IsRowFault(Exception ex) =>
        ex is not OperationCanceledException
        && ex is not System.Data.Common.DbException
        && ex is not Marten.Exceptions.MartenCommandException
        && ex.GetType().Namespace?.StartsWith("Npgsql", StringComparison.Ordinal) != true
        && ex.InnerException is not System.Data.Common.DbException;

    // A spreadsheet cell arrives as text, and a money field that declares a currency takes a
    // number. Plain decimal text is read as one here, so the entry stores a number; anything else
    // stays text and the validator refuses it naming the field.
    private static void ReadAmounts(ContentTypeDefinition? definition, Dictionary<string, object> record)
    {
        if (definition is null)
            return;

        foreach (var key in record.Keys.ToList())
        {
            var field = definition.Fields.FirstOrDefault(
                f => f is not null && string.Equals(f.Name, key, StringComparison.OrdinalIgnoreCase));

            if (field is not null && FieldTypeRegistry.TryReadAmountText(field, record[key], out var amount))
                record[key] = amount;
        }
    }
}
