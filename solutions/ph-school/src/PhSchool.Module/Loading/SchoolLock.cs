using Marten;
using Npgsql;
using PhSchool.Module.Guards;

namespace PhSchool.Module.Loading;

/// <summary>A lock on something of one school, held until the write commits or fails.</summary>
/// <remarks>
/// Not the lock a hook context gives: an endpoint that compares before it writes has to hold the same one as the hook.
/// Whoever takes more than one takes them in the order of <see cref="InOrder"/>, so that two never wait for each other.
/// </remarks>
internal static class SchoolLock
{
    public const string Busy = "Somebody else was saving the same records at this moment, so nothing was saved. Send it again.";

    /// <summary>A batch of a hundred entries can hold its locks for longer than a statement may take otherwise. Only a test sets it.</summary>
    internal static int LongestWaitInSeconds { get; set; } = 120;

    // The seats of a section come before its learners. The rest is as the grades take them: the year, the section, the class.
    private static readonly string[] Order = ["assess", "grading-year", "section-attendance", "class-grades", "section", "learner", "health", "lrn", "bill", "receipt"];

    /// <summary>The fees of one grade level are charged by one person at a time.</summary>
    public static string ChargingKey(int startYear, int gradeLevel) => $"assess:{startYear}:{gradeLevel}";

    public static string YearKey(Guid year) => $"grading-year:{year}";

    public static string AttendanceKey(Guid section) => $"section-attendance:{section}";

    public static string ClassKey(Guid taught) => $"class-grades:{taught}";

    /// <summary>The seats of a section: two people never both take the last one.</summary>
    public static string SeatsKey(Guid section) => $"section:{section}";

    /// <summary>One learner's enrolments and ledger change one write at a time.</summary>
    public static string LearnerKey(Guid learner) => $"learner:{learner}";

    public static string HealthKey(Guid enrolment) => $"health:{enrolment}";

    public static string LearnerNumberKey(string lrn) => $"lrn:{lrn}";

    /// <summary>Taken by every write of a bill and of its lines, so the days are not taken off beside a line that is being paid.</summary>
    public static string BillKey(Guid statement) => $"bill:{statement}";

    public static string ReceiptKey(string number) => $"receipt:{number}";

    public static IReadOnlyList<string> InOrder(IEnumerable<string> keys) =>
        [.. keys.Distinct(StringComparer.Ordinal).OrderBy(k => Array.IndexOf(Order, k[..k.IndexOf(':', StringComparison.Ordinal)])).ThenBy(k => k, StringComparer.Ordinal)];

    public static Task HoldAsync(IDocumentSession session, string key, CancellationToken ct) => HoldAsync(session, [key], ct);

    /// <summary>Takes the locks one after another, in the order they are given.</summary>
    /// <exception cref="SchoolRecordRefusedException">Two writes waited for each other, or one waited too long.</exception>
    public static async Task HoldAsync(IDocumentSession session, IReadOnlyList<string> keys, CancellationToken ct)
    {
        if (keys.Count == 0)
        {
            return;
        }

        await session.BeginTransactionAsync(ct);
        await using var command = new NpgsqlCommand("select pg_advisory_xact_lock(hashtextextended(k, 0)) from unnest($1) k", session.Connection)
        {
            CommandTimeout = LongestWaitInSeconds,
            Parameters = { new NpgsqlParameter { Value = keys.Select(k => $"phschool:{session.TenantId.Length}:{session.TenantId}:{k}").ToArray() } },
        };
        try
        {
            await command.ExecuteNonQueryAsync(ct);
        }
        catch (NpgsqlException e) when (IsDeadlock(e) || e.InnerException is TimeoutException)
        {
            session.EjectAllPendingChanges();
            throw new SchoolRecordRefusedException(Busy, e);
        }
    }

    /// <summary>Whether the database ended a write because it and another one waited for each other.</summary>
    public static bool IsDeadlock(Exception e) =>
        e is PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected } || (e.InnerException is { } inner && IsDeadlock(inner));
}
