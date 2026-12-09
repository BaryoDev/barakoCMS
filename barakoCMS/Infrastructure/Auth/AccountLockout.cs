using System.Threading.Channels;
using Marten;
using NpgsqlTypes;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Audit;
using Marten.Patching;
using barakoCMS.Models;

namespace barakoCMS.Infrastructure.Auth;

/// <summary>
/// Locks an account after too many failed sign-in attempts, and tells its owner once per lock.
/// Password sign-in and MFA verification both count toward the same lock, so both come through here.
/// </summary>
/// <remarks>
/// <para>
/// A sign-in against a locked account answers exactly as a wrong password does (#640), so the
/// owner's registered address is the one place a lock is reported.
/// </para>
/// <para>
/// The lock is set by a conditional update that applies only when the account is not already locked,
/// and the notice goes out only when that update changed the row. Concurrent failures each see the
/// counter past the threshold, and without the condition every one of them sent a notice.
/// </para>
/// <para>
/// The same update also requires the counter to be at the threshold, and resets it. Without the
/// first, a sign-in that succeeded and cleared the counter a moment after a failure read it would be
/// locked anyway. Without the second, the counter stayed past the threshold after a lock expired, so
/// one more failure relocked the account, and every relock sends a notice: one wrong password every
/// quarter of an hour would mail the owner all day.
/// </para>
/// <para>
/// The notice is queued, not sent on the request. A send that took as long as the provider took made
/// the attempt that locks an account measurably slower than any other refused sign-in, which is an
/// answer to "does this account exist" read off a stopwatch. <see cref="LockoutNoticeSender"/> sends
/// it after the response, from its own scope.
/// </para>
/// </remarks>
internal sealed class AccountLockout(IDocumentStore store, LockoutNoticeSender notices)
{
    public const int MaxFailedAttempts = 5;

    public static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);

    /// <summary>
    /// The refusal to show when <paramref name="user"/> is locked, otherwise null. Shared by the MFA
    /// verify and step-up endpoints so a second factor cannot be brute-forced on a locked account.
    /// </summary>
    public static string? LockedMessage(User user)
    {
        if (user.LockoutUntil is not { } until || until <= DateTime.UtcNow)
        {
            return null;
        }

        var remaining = (int)(until - DateTime.UtcNow).TotalMinutes + 1;
        return $"Account is locked due to multiple failed attempts. Please try again in {remaining} minute(s).";
    }

    /// <summary>
    /// Counts a wrong second-factor code, or a wrong password given as proof by a signed-in caller:
    /// bumps the counter, locks the account at the threshold, and writes the audit records.
    /// <paramref name="factor"/> names the flow in the lock record, and <paramref name="reason"/>, when
    /// set, goes in the failure record.
    /// </summary>
    /// <returns>The failure count after this attempt.</returns>
    public async Task<int> RecordWrongCodeAsync(
        IDocumentSession session, IQuerySession query, string tenantSlug, User user,
        string factor, string failedAction, string? ipAddress, CancellationToken ct, string? reason = null)
    {
        session.Patch<User>(user.Id).Increment(x => x.FailedLoginAttempts);
        await session.SaveChangesAsync(ct);

        var attempts = (await query.LoadAsync<User>(user.Id, ct))?.FailedLoginAttempts ?? 0;
        if (attempts >= MaxFailedAttempts && await TryLockAsync(user, ct))
        {
            await AuditLog.RecordAsync(session, tenantSlug, "auth.account.locked", user.Id, user.Username,
                metadata: new() { ["attempts"] = attempts, ["factor"] = factor }, ipAddress: ipAddress, ct: ct);
        }
        var metadata = new Dictionary<string, object> { ["attempts"] = attempts };
        if (reason is not null)
        {
            metadata["reason"] = reason;
        }

        await AuditLog.RecordAsync(session, tenantSlug, failedAction, user.Id, user.Username,
            metadata: metadata, ipAddress: ipAddress, ct: ct);
        await session.SaveChangesAsync(ct);
        return attempts;
    }

    /// <summary>Clears the failure counter and any expired lock after a correct code.</summary>
    public static void ClearFailures(IDocumentSession session, User user)
    {
        if (user.FailedLoginAttempts > 0 || user.LockoutUntil.HasValue)
        {
            session.Patch<User>(user.Id).Set(x => x.FailedLoginAttempts, 0);
            session.Patch<User>(user.Id).Set(x => x.LockoutUntil, (DateTime?)null);
        }
    }

    /// <summary>
    /// Locks <paramref name="user"/> for <see cref="LockoutDuration"/> and resets its failure counter,
    /// unless it is locked already or its counter is below <see cref="MaxFailedAttempts"/>.
    /// </summary>
    /// <returns>True when this call set the lock, and so queued the owner's notice.</returns>
    public async Task<bool> TryLockAsync(User user, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var until = now.Add(LockoutDuration);

        await using var connection = store.Storage.Database.CreateConnection();
        await connection.OpenAsync(ct);

        await using var command = connection.CreateCommand();
        // The value is written through Marten's serializer so it reads back exactly as a Patch would
        // have stored it. The comparison runs in the same statement as the write, so two requests
        // racing past the threshold cannot both see the account unlocked.
        command.CommandText =
            $"update {store.Options.DatabaseSchemaName}.mt_doc_users "
          + "set data = jsonb_set(jsonb_set(data, '{LockoutUntil}', @until), '{FailedLoginAttempts}', '0'::jsonb) "
          + "where id = @id "
          + "and coalesce((data ->> 'FailedLoginAttempts')::int, 0) >= @max "
          + "and (data ->> 'LockoutUntil' is null or (data ->> 'LockoutUntil')::timestamptz <= @now)";
        command.Parameters.AddWithValue("until", NpgsqlDbType.Jsonb, store.Options.Serializer().ToJson(until));
        command.Parameters.AddWithValue("id", user.Id);
        command.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, now);
        command.Parameters.AddWithValue("max", MaxFailedAttempts);

        if (await command.ExecuteNonQueryAsync(ct) == 0)
        {
            return false;
        }

        notices.Enqueue(user.Id, user.Email);
        return true;
    }
}

/// <summary>
/// Sends lockout notices in the background, one at a time, each from its own DI scope.
/// </summary>
/// <remarks>
/// Bounded, because the queue is filled by anonymous requests. One notice per lock and the per-IP
/// auth limit keep it small in practice. When it is full a notice is dropped and logged rather than
/// the request waiting. Notices still queued when the host stops are not sent.
/// </remarks>
internal sealed class LockoutNoticeSender(
    IServiceScopeFactory scopes,
    IConfiguration config,
    ILogger<LockoutNoticeSender> logger) : BackgroundService
{
    internal const int Capacity = 1000;

    internal static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(30);

    private readonly Channel<(Guid UserId, string Email)> _queue =
        Channel.CreateBounded<(Guid UserId, string Email)>(new BoundedChannelOptions(Capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
        });

    public void Enqueue(Guid userId, string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return;
        }

        if (!_queue.Writer.TryWrite((userId, email)))
        {
            logger.LogError("The lockout notice queue is full; not sending the notice for user {UserId}", userId);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var (userId, email) in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                await SendAsync(userId, email, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task SendAsync(Guid userId, string email, CancellationToken stoppingToken)
    {
        var appName = config["Branding:AppName"] ?? "BarakoCMS";
        var minutes = (int)AccountLockout.LockoutDuration.TotalMinutes;
        var body =
            $"<p>Your {System.Net.WebUtility.HtmlEncode(appName)} account was locked for {minutes} minutes after too many failed sign-in attempts.</p>"
          + "<p>While it is locked, sign-in answers as if the password were wrong, even when it is right. "
          + "Wait for the lock to pass. If your account does not use an authenticator app, you can also sign in "
          + "with an emailed code.</p>"
          + "<p>If these attempts were not yours, somebody may be guessing your password. Consider changing it "
          + "once you are back in.</p>";

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(SendTimeout);

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var sender = scope.ServiceProvider.GetRequiredService<IEmailService>();
            await sender.SendEmailAsync(email, $"Your {appName} account was locked", body, timeout.Token);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not send the lockout notice for user {UserId}", userId);
        }
    }
}
