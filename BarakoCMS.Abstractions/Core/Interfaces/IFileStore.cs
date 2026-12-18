using System.Security.Claims;

namespace barakoCMS.Core.Interfaces;

/// <summary>
/// Stores, reads and deletes the files a module keeps, for a caller that must not reference that
/// module.
/// </summary>
/// <remarks>
/// <para>
/// <b>Public files need no caller.</b> <see cref="FindPublicAsync"/>, <see cref="OpenPublicAsync"/>
/// and <see cref="PublicUrlAsync"/> hand out a file only when it is marked public, which is a file
/// anyone holding its URL can already download. A file that is not public reads as null, exactly as
/// a file that does not exist does, so a caller learns nothing about it. These are the members for
/// work that runs with no user, such as a workflow.
/// </para>
/// <para>
/// <b>Any other read names its caller.</b> <see cref="FindAsync"/>, <see cref="OpenAsync"/> and
/// <see cref="DeleteAsync"/> take the signed-in user the work is done for and give that user what
/// the store's own API would: a private file is read by the user it belongs to or by a user whose
/// roles in the tenant hold the store's override capability (in BarakoCMS.Files,
/// <c>manage_all_files</c>), and by nobody else. There is no member that reads a private file for
/// no user.
/// </para>
/// <para>
/// <b>The caller is the current request's.</b> Pass the principal of the request the scope serves,
/// which the request pipeline has already let in. A store refuses a principal that is not signed
/// in, comes from an API key or was issued for another tenant, and checks nothing else about it:
/// not whether its token was revoked since, not whether its tenant is still active, not device
/// trust. A principal kept from an earlier request or rebuilt from a stored token gets none of
/// those checks.
/// </para>
/// <para>
/// <b>A save and a delete commit.</b> <see cref="SaveAsync"/> and <see cref="DeleteAsync"/> commit
/// their own work through the scope's unit of work before they return. Call them before staging
/// anything else in the scope: BarakoCMS.Files throws <see cref="InvalidOperationException"/> when
/// work is already staged, so that it never commits a caller's changes for a file it then refuses.
/// Inside a content batch nothing commits until the batch does, and bytes written to or removed
/// from an object store do not roll back with it.
/// </para>
/// <para>
/// <b>The tenant is the scope's.</b> No member takes a tenant. An id resolves only in the tenant of
/// the scope this was resolved from, a file is stored into that tenant, and a file of another
/// tenant reads as null.
/// </para>
/// <para>
/// <b>A module implements this.</b> BarakoCMS.Files does. With no such module enabled the host
/// registers a default whose every member throws <see cref="InvalidOperationException"/> naming the
/// module to enable. Every member after the first two has a default, so a store written against
/// the first two still compiles: the two that read many files ask the single reads, and the rest
/// throw <see cref="NotSupportedException"/>.
/// </para>
/// </remarks>
public interface IFileStore
{
    /// <summary>
    /// The record of a public file, or null when this tenant has no public file with that id. A
    /// cached resize of an image is not a file of its own and reads as null.
    /// </summary>
    Task<StoredFileInfo?> FindPublicAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// The bytes of a public file from the start, or null when <see cref="FindPublicAsync"/> would
    /// answer null or the bytes are gone. The caller disposes the stream.
    /// </summary>
    Task<Stream?> OpenPublicAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Where anyone can fetch a public file, or null when <see cref="FindPublicAsync"/> would answer
    /// null. It is an absolute URL when the store serves the file itself, and otherwise a path that
    /// starts with a slash, to be joined to the address the API is served from.
    /// </summary>
    Task<string?> PublicUrlAsync(Guid id, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} does not give a public address for a file.");

    /// <summary>
    /// The record of a file <paramref name="caller"/> may download: a public file, or a private one
    /// that belongs to that user or that the user's override capability opens. Null for any other
    /// file, and for an id this tenant does not have. This is the answer for attaching a file to an
    /// entry, so a file reachable only through an entry that holds it is not found here.
    /// </summary>
    Task<StoredFileInfo?> FindAsync(Guid id, ClaimsPrincipal caller, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} does not read a file for a caller.");

    /// <summary>
    /// The bytes of a file from the start, or null when the caller may not download it or the bytes
    /// are gone. Also open to a caller who may read an entry that holds the file in a field marked
    /// FileFollowsEntry. The caller disposes the stream.
    /// </summary>
    Task<Stream?> OpenAsync(Guid id, ClaimsPrincipal caller, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} does not read a file for a caller.");

    /// <summary>
    /// The record of a file by id, public or private, for code that has already established the
    /// file is one a workflow run produced. Null when this tenant has no such file.
    /// </summary>
    /// <remarks>
    /// No access rule is applied here, so this is not a way to serve a file to a person. The
    /// caller is responsible for the right to read it: the runner checks the id against the files
    /// the run's own steps declared, never against text a workflow or an entry supplied.
    /// </remarks>
    Task<StoredFileInfo?> FindForRunAsync(Guid id, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} does not read a file for a run.");

    /// <summary>
    /// The bytes of the file <see cref="FindForRunAsync"/> would answer, from the start, or null
    /// when it would answer null or the bytes are gone. The caller disposes the stream.
    /// </summary>
    Task<Stream?> OpenForRunAsync(Guid id, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} does not read a file for a run.");

    /// <summary>
    /// Stores a new file in the scope's tenant and commits it.
    /// </summary>
    /// <remarks>
    /// The store applies the checks it applies to an upload (what a file may be, how large, and a
    /// virus scan where one is configured), and a file that fails one is not stored:
    /// <see cref="FileSaveResult.File"/> is null and <see cref="FileSaveResult.Refused"/> says why.
    /// Nobody's right to store is checked here. The caller decides who may reach the code that
    /// stores, and whether the file may be public.
    /// </remarks>
    Task<FileSaveResult> SaveAsync(FileToStore file, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} does not store files.");

    /// <summary>
    /// Deletes a file and its bytes for <paramref name="caller"/>, who has to be allowed to delete
    /// it through the store's own API. While an entry's data still names the file the answer is
    /// <see cref="FileDeleteResult.InUse"/> and nothing is deleted, unless <paramref name="force"/>
    /// is set.
    /// </summary>
    Task<FileDeleteResult> DeleteAsync(Guid id, ClaimsPrincipal caller, bool force = false, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} does not delete files.");

    /// <summary>
    /// True when <see cref="EraseAllAsync"/> works on this store, so a tenant erase can ask before it
    /// removes anything. False unless a store says so.
    /// </summary>
    bool CanEraseAll => false;

    /// <summary>
    /// Removes up to <paramref name="batchSize"/> of the scope's tenant's files, public and private, with
    /// their cached resizes, and the bytes behind each, in id order, leaving out the ids in
    /// <paramref name="skip"/>. Returns how many records it removed and the ids it could not. For
    /// erasing a tenant, so it checks no caller and leaves no audit row in the tenant being erased.
    /// </summary>
    /// <remarks>
    /// A file is removed on its own: one whose storage cannot be built, or whose storage fails, is
    /// reported in <see cref="FileEraseResult.Failed"/> with its record kept, and the others in the batch
    /// are removed. A caller passes the failed ids back as <paramref name="skip"/> to go on past them. The
    /// bytes go before the record that names them, so a failure leaves the record for the next call
    /// and no bytes without one. Deleting bytes that are already gone is not an error. Zero removed and
    /// none failed means the tenant has no file left but the skipped ones. It refuses to start while the
    /// scope's session holds changes that are not saved yet.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The scope's session holds unsaved changes.</exception>
    Task<FileEraseResult> EraseAllAsync(int batchSize, IReadOnlyCollection<Guid> skip, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} does not erase a tenant's files.");

    /// <summary>
    /// True when <see cref="ImportAsync"/> works on this store, so a tenant import can ask before it
    /// reads a file. False unless a store says so.
    /// </summary>
    bool CanImport => false;

    /// <summary>
    /// Stores one file of a tenant archive in the scope's tenant under an id it already has, and
    /// commits it. For importing a tenant, so it checks no caller.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Nothing about where the bytes live is taken from the caller. The store picks the key, the
    /// storage, the public address and the size, and reads the image size from the bytes. The
    /// declared type is kept only when the bytes are that type, and is otherwise reset to
    /// <c>application/octet-stream</c>, which <see cref="FileImportResult.TypeReset"/> says.
    /// </para>
    /// <para>
    /// The bytes are counted as they are read and are never read past one more than
    /// <see cref="FileToImport.ExpectedBytes"/>. A file of 0 bytes or of more than the store's upload
    /// limit is skipped without reading its stream. The same call with the same id and the same bytes
    /// finishes whatever an earlier one left undone and stores no second record or object.
    /// </para>
    /// <para>
    /// Like <see cref="SaveAsync"/> it commits through the scope's session and refuses to start while
    /// that session holds work that is not saved yet.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="file"/> or its content is null.</exception>
    /// <exception cref="ArgumentException">The file's id is empty.</exception>
    /// <exception cref="InvalidOperationException">The scope's session holds unsaved changes.</exception>
    Task<FileImportResult> ImportAsync(FileToImport file, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} does not import files.");

    /// <summary>
    /// The public files among <paramref name="ids"/>, keyed by id: each one
    /// <see cref="FindPublicAsync"/> would answer, and no entry for any other id.
    /// </summary>
    /// <remarks>
    /// For a caller resolving many files at once, such as a page of entries. BarakoCMS.Files
    /// answers in one read however many ids it is given, so the caller bounds how many it asks for.
    /// The default asks <see cref="FindPublicAsync"/> once for each distinct id.
    /// </remarks>
    async Task<IReadOnlyDictionary<Guid, StoredFileInfo>> FindPublicManyAsync(
        IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);

        return await LookUpAsync(ids, id => FindPublicAsync(id, cancellationToken));
    }

    /// <summary>
    /// The files among <paramref name="ids"/> that <paramref name="caller"/> may download, keyed by
    /// id: each one <see cref="FindAsync"/> would answer, plus a file held by an entry the caller may read
    /// in a FileFollowsEntry field, and no entry for any other id.
    /// </summary>
    /// <remarks>
    /// The same bound as <see cref="FindPublicManyAsync"/>. The default asks
    /// <see cref="FindAsync"/> once for each distinct id.
    /// </remarks>
    async Task<IReadOnlyDictionary<Guid, StoredFileInfo>> FindManyAsync(
        IReadOnlyCollection<Guid> ids, ClaimsPrincipal caller, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);

        return await LookUpAsync(ids, id => FindAsync(id, caller, cancellationToken));
    }

    private static async Task<IReadOnlyDictionary<Guid, StoredFileInfo>> LookUpAsync(
        IReadOnlyCollection<Guid> ids, Func<Guid, Task<StoredFileInfo?>> find)
    {
        var found = new Dictionary<Guid, StoredFileInfo>();
        foreach (var id in ids)
        {
            if (!found.ContainsKey(id) && await find(id) is { } file)
            {
                found[id] = file;
            }
        }

        return found;
    }
}

/// <summary>What a stored file is, without its bytes.</summary>
public sealed class StoredFileInfo
{
    public required Guid Id { get; init; }

    /// <summary>The name the file was uploaded with. It came from a client, so it is not safe to put in a header as it is.</summary>
    public required string FileName { get; init; }

    /// <summary>A media type the store checked the bytes against, or <c>application/octet-stream</c>.</summary>
    public required string ContentType { get; init; }

    /// <summary>The size in bytes recorded at upload.</summary>
    public required long Size { get; init; }

    /// <summary>
    /// What <see cref="IFileStore.PublicUrlAsync"/> answers for this file: null for a file that is
    /// not public, and for a store that does not fill it in.
    /// </summary>
    public string? PublicUrl { get; init; }

    /// <summary>What a screen reader says for the image, when an editor wrote it. It is the editor's text, not markup.</summary>
    public string? Alt { get; init; }

    /// <summary>Text shown alongside the file, when an editor wrote it. It is the editor's text, not markup.</summary>
    public string? Caption { get; init; }
}

/// <summary>A file to hand to <see cref="IFileStore.SaveAsync"/>.</summary>
public sealed class FileToStore
{
    /// <summary>The bytes, read from the stream's current position to its end. The caller disposes the stream.</summary>
    public required Stream Content { get; init; }

    /// <summary>The name to keep. Only the part after the last path separator is stored.</summary>
    public required string FileName { get; init; }

    /// <summary>The media type the bytes are. The store checks the bytes against it.</summary>
    public required string ContentType { get; init; }

    /// <summary>Whether anyone may download the file without signing in. Private unless set.</summary>
    public bool IsPublic { get; init; }

    /// <summary>
    /// The user the file belongs to, who may download it through the store's API as if they had
    /// uploaded it. Left empty, the file belongs to no user and only a user holding the store's
    /// override capability reads it while it is private.
    /// </summary>
    public Guid Owner { get; init; }

    /// <summary>
    /// The user who supplied the file, when one did. It is named as the actor if the store records
    /// that it refused the file, and decides nothing else. Leave it null for a file no user sent,
    /// such as one a job produced.
    /// </summary>
    public Guid? SuppliedBy { get; init; }
}

/// <summary>A file of a tenant archive, to hand to <see cref="IFileStore.ImportAsync"/>.</summary>
/// <remarks>
/// It holds what the archive says about the file and nothing about where the bytes go: no storage,
/// key, address, size, image size or parent. Those are not read from an archive, so they cannot be
/// used.
/// </remarks>
public sealed class FileToImport
{
    /// <summary>The id the file keeps. A file with this id that is not this import's is a conflict.</summary>
    public required Guid Id { get; init; }

    /// <summary>The bytes, read from the stream's current position. At most one more than <see cref="ExpectedBytes"/> are read. The caller disposes the stream.</summary>
    public required Stream Content { get; init; }

    /// <summary>The name the archive gave. Only the part after the last path separator is kept.</summary>
    public required string FileName { get; init; }

    /// <summary>The type the archive declared. It is kept only when the bytes are that type.</summary>
    public string? ContentType { get; init; }

    /// <summary>Whether anyone may download the file without signing in. Private unless set.</summary>
    public bool IsPublic { get; init; }

    public string? Alt { get; init; }

    public string? Caption { get; init; }

    /// <summary>The user the file belongs to, or empty for a file that belongs to nobody.</summary>
    public Guid Owner { get; init; }

    /// <summary>When the file was first stored, cut to now. Now when left out.</summary>
    public DateTime? CreatedAt { get; init; }

    /// <summary>The size the archive's manifest gives, in bytes.</summary>
    public required long ExpectedBytes { get; init; }

    /// <summary>The SHA-256 the archive's manifest gives, in hex.</summary>
    public required string ExpectedSha256 { get; init; }
}

/// <summary>What <see cref="IFileStore.ImportAsync"/> did with one file.</summary>
public enum FileImportOutcome
{
    /// <summary>The record and the bytes were stored.</summary>
    Stored = 0,

    /// <summary>A record of this import was already there. Its bytes were written again under the same key.</summary>
    AlreadyStored = 1,

    /// <summary>The bytes are not the size or the hash the manifest gives. Nothing was stored.</summary>
    Changed = 2,

    /// <summary>A file with this id exists and is not this import's. Nothing was changed.</summary>
    Conflict = 3,

    /// <summary>The manifest gives more than the store's upload limit. The stream was not read.</summary>
    SkippedTooLarge = 4,

    /// <summary>The manifest gives no bytes. The stream was not read.</summary>
    SkippedEmpty = 5,

    /// <summary>The virus scanner found something. Nothing was stored, and the refusal is in the audit log.</summary>
    SkippedInfected = 6,

    /// <summary>The virus scanner did not answer. Nothing was stored, and the same call can be made again.</summary>
    ScannerUnavailable = 7,
}

/// <summary>What <see cref="IFileStore.ImportAsync"/> did.</summary>
/// <param name="Outcome">What happened to the file.</param>
/// <param name="TypeReset">True when the declared type was not kept and the file is stored as <c>application/octet-stream</c>. Only for a stored file.</param>
/// <param name="File">The stored file, for <see cref="FileImportOutcome.Stored"/> and <see cref="FileImportOutcome.AlreadyStored"/>.</param>
public sealed record FileImportResult(FileImportOutcome Outcome, bool TypeReset = false, StoredFileInfo? File = null);

/// <summary>What <see cref="IFileStore.SaveAsync"/> did: the stored file, or the reason it was not stored.</summary>
public sealed class FileSaveResult
{
    /// <summary>The stored file, or null when it was refused.</summary>
    public StoredFileInfo? File { get; init; }

    /// <summary>Why the file was not stored, or null when it was. Safe to show to the person who supplied the file.</summary>
    public string? Refused { get; init; }

    /// <summary>
    /// Whether the same file could be stored on a later attempt. True only when the refusal says
    /// nothing about the file itself, such as a virus scanner that did not answer.
    /// </summary>
    public bool CanRetry { get; init; }
}

/// <summary>What one batch of <see cref="IFileStore.EraseAllAsync"/> did.</summary>
/// <param name="Removed">Records removed, with their bytes.</param>
/// <param name="Failed">Ids of files whose bytes could not be removed or whose storage could not be built. Their records are kept.</param>
public sealed record FileEraseResult(int Removed, IReadOnlyList<Guid> Failed);

/// <summary>What <see cref="IFileStore.DeleteAsync"/> did.</summary>
public enum FileDeleteResult
{
    /// <summary>The file, its cached resizes and their bytes are gone.</summary>
    Deleted = 0,

    /// <summary>This tenant has no such file, or the caller may not delete it. The two are not told apart.</summary>
    NotFound = 1,

    /// <summary>An entry's data still names the file, and <c>force</c> was not set.</summary>
    InUse = 2,
}
