using barakoCMS.Core.Interfaces;

namespace barakoCMS.Infrastructure.Capture;

/// <summary>
/// Marks the implementations a scratch scope gets instead of a sender. The startup check asks for it: a seam
/// whose resolved service does not carry it is a seam that would send.
/// </summary>
internal interface ICapturingSeam;

/// <summary>
/// A capturing email or SMS service that stands in for core's own default, the one that sends nothing. The actions that
/// fail a step when no provider is configured read it, so a test run ends as the host would.
/// </summary>
internal interface IStandsInForDefault
{
    bool StandsInForDefault { get; }
}

/// <summary>An email service that sends nothing and records what it was asked to send.</summary>
internal sealed class CapturingEmailService(IOutboundCapture capture, bool standsInForDefault = false)
    : IEmailService, ICapturingSeam, IStandsInForDefault
{
    public bool StandsInForDefault => standsInForDefault;

    public Task SendEmailAsync(string to, string subject, string body, CancellationToken cancellationToken = default) =>
        Capture(null, to, subject, body, []);

    public Task SendForTenantAsync(string tenant, string to, string subject, string body, CancellationToken cancellationToken = default) =>
        Capture(tenant, to, subject, body, []);

    public Task SendEmailAsync(string to, string subject, string body, IReadOnlyList<EmailAttachment> attachments, CancellationToken cancellationToken = default) =>
        Capture(null, to, subject, body, attachments);

    public Task SendForTenantAsync(
        string tenant, string to, string subject, string body, IReadOnlyList<EmailAttachment> attachments, CancellationToken cancellationToken = default) =>
        Capture(tenant, to, subject, body, attachments);

    /// <summary>The names and sizes of the attachments are kept, never their bytes.</summary>
    private Task Capture(string? tenant, string to, string subject, string body, IReadOnlyList<EmailAttachment> attachments)
    {
        capture.Record("email", new Dictionary<string, string?>
        {
            ["tenant"] = tenant,
            ["to"] = to,
            ["subject"] = subject,
            ["body"] = body,
            ["attachments"] = attachments.Count == 0
                ? null
                : string.Join("; ", attachments.Select(a => $"{a.FileName} ({a.Content.Length} bytes)")),
        });

        return Task.CompletedTask;
    }
}

/// <summary>An SMS service that sends nothing and records what it was asked to send.</summary>
internal sealed class CapturingSmsService(IOutboundCapture capture, bool standsInForDefault = false)
    : ISmsService, ICapturingSeam, IStandsInForDefault
{
    public bool StandsInForDefault => standsInForDefault;

    public Task SendSmsAsync(string to, string message, CancellationToken cancellationToken = default)
    {
        capture.Record("sms", new Dictionary<string, string?> { ["to"] = to, ["message"] = message });
        return Task.CompletedTask;
    }
}

/// <summary>
/// The file store of a scratch scope on a host that has a real one. A scratch tenant holds no files, so every read
/// answers that the file is not found, as the real store does for an id it does not hold, and the real store is never
/// asked. A write is refused. It reports no file to erase, so the clean up of a scratch tenant finishes without the
/// real store.
/// </summary>
/// <remarks>
/// A write that is refused is still recorded as an item of kind <c>file</c>, with the name, the type and the size of
/// the file and never its bytes, so a case can see that a step tried to store one.
/// </remarks>
internal sealed class ScratchFileStore(IOutboundCapture capture) : IFileStore, ICapturingSeam
{
    internal const string Message = "Files are not available in a test run.";

    private static readonly IReadOnlyDictionary<Guid, StoredFileInfo> NoFiles =
        System.Collections.Frozen.FrozenDictionary<Guid, StoredFileInfo>.Empty;

    public bool CanEraseAll => true;

    public Task<FileEraseResult> EraseAllAsync(int batchSize, IReadOnlyCollection<Guid> skip, CancellationToken cancellationToken = default) =>
        Task.FromResult(new FileEraseResult(0, []));

    public Task<FileSaveResult> SaveAsync(FileToStore file, CancellationToken cancellationToken = default)
    {
        capture.Record("file", new Dictionary<string, string?>
        {
            ["name"] = file.FileName,
            ["contentType"] = file.ContentType,
            ["size"] = file.Content.CanSeek ? file.Content.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) : null,
        });

        throw Refused();
    }

    public Task<FileDeleteResult> DeleteAsync(
        Guid id, System.Security.Claims.ClaimsPrincipal caller, bool force = false, CancellationToken cancellationToken = default) =>
        throw Refused();

    public Task<StoredFileInfo?> FindPublicAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<StoredFileInfo?>(null);

    public Task<Stream?> OpenPublicAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<Stream?>(null);

    public Task<string?> PublicUrlAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

    public Task<StoredFileInfo?> FindAsync(Guid id, System.Security.Claims.ClaimsPrincipal caller, CancellationToken cancellationToken = default) =>
        Task.FromResult<StoredFileInfo?>(null);

    public Task<Stream?> OpenAsync(Guid id, System.Security.Claims.ClaimsPrincipal caller, CancellationToken cancellationToken = default) =>
        Task.FromResult<Stream?>(null);

    public Task<StoredFileInfo?> FindForRunAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<StoredFileInfo?>(null);

    public Task<Stream?> OpenForRunAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<Stream?>(null);

    public Task<IReadOnlyDictionary<Guid, StoredFileInfo>> FindPublicManyAsync(
        IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default) =>
        Task.FromResult(NoFiles);

    public Task<IReadOnlyDictionary<Guid, StoredFileInfo>> FindManyAsync(
        IReadOnlyCollection<Guid> ids, System.Security.Claims.ClaimsPrincipal caller, CancellationToken cancellationToken = default) =>
        Task.FromResult(NoFiles);

    private static InvalidOperationException Refused() => new(Message);
}
