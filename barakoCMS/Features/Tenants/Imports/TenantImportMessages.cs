namespace barakoCMS.Features.Tenants.Imports;

/// <summary>
/// The text an import says to people, so a message is never built from an exception or from the archive. A job stores
/// one of these and the queue stores and logs what a handler throws, so nothing here may hold a byte of the file.
/// </summary>
internal static class TenantImportMessages
{
    /// <summary>What every stop adds: the way out of a handle that holds part of an archive.</summary>
    public const string EraseAdvice = "Erase the handle with POST /api/tenants/{handle}/erase and import again.";

    public const string Retrying = "A run failed. The import will be tried again from the last chunk it committed.";
    public const string Failed = "The import failed and was stopped.";
    public const string NotAvailable = "Writing a tenant import is not available in this build.";
    public const string NotConfigured = "Tenant import is not configured on this deployment. Set Tenants:Import:Directory to a folder on a volume.";
    public const string NoLock = "The database connection cannot hold a lock for the import, so it was stopped.";
    public const string TenantGone = "The handle was erased or is being erased, so the import was stopped.";
    public const string TenantChanged = "The tenant row changed during the import, so it was stopped.";
    public const string RequesterGone = "The person who started the import was removed, is blocked or no longer holds manage_tenants, so it was stopped.";
    public const string FileGone = "The archive file is missing, empty, not a regular file or cannot be opened, so the import was stopped.";
    public const string NotAccepted = "This host no longer accepts the archive.";
    public const string Changed = "The archive changed or is damaged.";
    public const string Conflict = "The import job was changed by something else, so it was stopped.";
    public const string DuplicateRow = "A row of the archive repeats an id or a unique value that is already in the handle.";
    public const string BadRow = "A row of the archive could not be read or written by this host.";
    public const string OtherTenantRow = "A row of the archive belongs to another handle.";
    public const string BadRowId = "A row of the archive has an id its source does not allow.";
    public const string BadCounter = "A counter row of the archive is not valid.";
    public const string ReachRow = "A row of the archive is a role that reaches past its handle, or a group that grants one, and an import never writes it.";
    public const string SettingsValue = "A tenant setting in the archive is not a value this host accepts.";
    public const string Cancelled = "The import was cancelled.";
    public const string BadMember = "A member line of the archive is not of the shape this host's export writes.";

    /// <summary>What the start and check routes answer with no folder set. One sentence, so the two cannot differ.</summary>
    public const string RouteNotConfigured = "Tenant import is not configured. Set Tenants:Import:Directory.";

    /// <summary>The lead of a start refused because the deployment could not erase the handle. The erase sentence follows it.</summary>
    public const string CannotEraseLead = "An import is refused, because a failed one is recovered by an erase and this deployment could not erase the handle. ";

    public const string StartBusy = "Another import is being started. Try again in a moment.";
    public const string HandleTaken = "This handle is taken by a tenant. An import goes into a handle that is free or erased.";
    public const string HandleBeingErased = "An erase of this handle has started. Finish it with POST /api/tenants/{handle}/erase, then import.";
    public const string Finished = "The import has finished, so it cannot be cancelled. Its record stays until the handle is erased.";
    public const string CancelBusy = "The import was changed while it was being cancelled. Try again.";

    /// <summary>The sentence for a start that meets another import. The handle and id are the other job's, not text from a file.</summary>
    public static string AlreadyRunning(string handle, Guid jobId) =>
        $"An import is already queued or running on this deployment (handle {handle}, job {jobId}). Let it finish, or cancel it with DELETE /api/tenants/{handle}/imports/{jobId}.";

    /// <summary>The sentence a failed job shows: the reason, then the way out.</summary>
    public static string Stopped(string reason) => $"{reason} {EraseAdvice}";
}

/// <summary>
/// An import that cannot go on and should not be tried again. The message is one of <see cref="TenantImportMessages"/>,
/// shown on the job and written to the audit.
/// </summary>
internal sealed class TenantImportStopException(string message) : Exception(message)
{
}

/// <summary>
/// A run that failed for a reason that may pass: a held lock, a database error. The message is fixed, because the queue
/// stores it as the job's last error and logs it, and no inner exception is attached for the same reason.
/// </summary>
internal sealed class TenantImportRetryException() : Exception(TenantImportMessages.Retrying)
{
}

/// <summary>The job was cancelled or removed while a run worked on it, so the run ends without writing over the cancel.</summary>
internal sealed class TenantImportCancelledException : Exception
{
}
