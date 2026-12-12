using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Core.Validation;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using Marten;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace barakoCMS.Infrastructure.Services;

/// <summary>
/// Schema-driven sensitivity: document-level (Public/Sensitive/Hidden) plus per-field masking read
/// from the content type's <see cref="FieldDefinition.Sensitivity"/>. SuperAdmin sees everything.
/// Scoped, so its schema lookups are cached for the duration of one request (cheap for List).
/// </summary>
/// <remarks>
/// Who may see a value is decided from the caller's stored roles, not from the role names in the
/// token. The holder of the seeded SuperAdmin role sees everything. A field that lists
/// <see cref="FieldDefinition.VisibleToRoles"/> is seen by the holders of those roles and nobody
/// else. A field that lists none is seen by a role holding
/// <see cref="SystemCapabilities.ViewSensitive"/> or <see cref="SystemCapabilities.ViewHidden"/>,
/// whichever its level asks for, and so is an entry whose own level is not Public.
///
/// The caller's permission rules then narrow that: a Read rule's
/// <see cref="PermissionRule.ReadableFields"/> and a Create or Update rule's
/// <see cref="PermissionRule.WritableFields"/>. A field a rule does not show is left out of a read
/// whatever its sensitivity, and a rule never shows a field its sensitivity masks. The sets apply
/// whatever <c>Sensitivity:Mode</c> is, since they are permissions and not masking.
/// </remarks>
public class SensitivityService : ISensitivityService
{
    private readonly IQuerySession _session;
    private readonly barakoCMS.Infrastructure.Multitenancy.TenantContext _tenant;
    private readonly SensitivityMode _mode;
    private readonly IPermissionResolver? _permissions;
    private readonly Dictionary<string, ContentTypeDefinition?> _schemaCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FieldLineage> _lineageCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How many times the renames of a type were read for this instance.</summary>
    internal int LineageLoads { get; private set; }

    /// <summary>
    /// Roles the caller is judged by in place of the stored ones. Set only on an instance made for
    /// one role preview, so a draft that is not saved can be asked the same questions.
    /// </summary>
    internal IReadOnlyList<Role>? PinnedRoles { get; init; }

    private System.Security.Claims.ClaimsPrincipal? _storedCaller;
    private string? _storedCallerFor;
    private User? _storedUser;
    private string? _storedUserFor;

    /// <summary>
    /// Throws when the configured mode cannot do what its name says. Called at startup.
    /// </summary>
    public static void ValidateMode(IConfiguration configuration)
    {
        var raw = configuration["Sensitivity:Mode"];
        if (Enum.TryParse<SensitivityMode>(raw, ignoreCase: true, out var mode) && mode == SensitivityMode.All)
        {
            throw new InvalidOperationException(
                "Sensitivity:Mode is All, which is declared but not implemented: scrubbing branches "
                + "on Off only, so All behaves exactly as SensitiveOnly. Use SensitiveOnly, which is "
                + "the default and scrubs every field marked Sensitive or Hidden.");
        }
    }

    public SensitivityService(
        IQuerySession session,
        IConfiguration configuration,
        barakoCMS.Infrastructure.Multitenancy.TenantContext tenant,
        IPermissionResolver? permissions = null)
    {
        _session = session;
        _tenant = tenant;
        _permissions = permissions;
        _mode = Enum.TryParse<SensitivityMode>(configuration["Sensitivity:Mode"], ignoreCase: true, out var m)
            ? m
            : SensitivityMode.SensitiveOnly;
    }

    // Claim types of the stored caller. Private to this class, and not the role claim type a token
    // uses, so nothing a token carries can be read as one of them.
    private const string StoredRoleId = "barako:stored-role-id";
    private const string StoredRoleName = "barako:stored-role-name";
    private const string StoredCapability = "barako:stored-capability";

    /// <summary>
    /// The caller as the store describes them: the roles they hold in this tenant, by id and by
    /// name, and which of the two sensitivity capabilities those roles carry. Read once per request.
    /// </summary>
    /// <remarks>
    /// The token's role claims are not used. A claim carries a role's name and no id, so the names
    /// "HR" and "SuperAdmin" used to decide who saw a Sensitive or Hidden value, and a claim is as
    /// old as its token, so a capability taken off a role would keep working until the token
    /// expired. A caller with no <c>UserId</c> claim, or one naming no stored user, holds no role
    /// and sees only Public values. A service principal key is such a caller here: its roles feed
    /// the permission rules (<see cref="StoredUserAsync"/>), not what sensitivity shows it.
    /// </remarks>
    private async ValueTask<System.Security.Claims.ClaimsPrincipal> StoredCallerAsync(
        System.Security.Claims.ClaimsPrincipal user, CancellationToken ct)
    {
        var userId = ActingCaller.IdOf(user)?.ToString() ?? string.Empty;
        if (_storedCaller is not null && string.Equals(_storedCallerFor, userId, StringComparison.Ordinal))
            return _storedCaller;

        IReadOnlyList<Role> roles = [];
        if (PinnedRoles is not null)
        {
            roles = PinnedRoles;
        }
        else if (ActingCaller.PrincipalIdOf(user) is null && await StoredUserAsync(user, ct) is { } stored)
        {
            var roleIds = await barakoCMS.Infrastructure.Multitenancy.MembershipRoles
                .EffectiveRoleIdsAsync(_session, stored, _tenant.Slug, ct);

            if (roleIds.Count > 0)
                roles = await _session.Query<Role>().Where(r => r.DeletedAt == null && r.Id.In(roleIds)).ToListAsync(ct);
        }

        var claims = new List<System.Security.Claims.Claim>();
        foreach (var role in roles)
        {
            claims.Add(new(StoredRoleId, role.Id.ToString()));
            claims.Add(new(StoredRoleName, role.Name ?? string.Empty));
        }

        foreach (var capability in new[] { SystemCapabilities.ViewSensitive, SystemCapabilities.ViewHidden })
        {
            if (roles.Any(r => SystemCapabilities.Satisfies(r.SystemCapabilities ?? [], capability)))
                claims.Add(new(StoredCapability, capability));
        }

        _storedCallerFor = userId;
        _storedCaller = new System.Security.Claims.ClaimsPrincipal(
            new System.Security.Claims.ClaimsIdentity(claims, "stored-roles", nameType: null, roleType: StoredRoleName));
        return _storedCaller;
    }

    /// <summary>
    /// The user the permission rules run for: the stored user, or the transient view of a service
    /// principal for a principal key. Null when the caller names neither. Read once per request, and
    /// keyed on the person's or principal's id so the two never share an entry.
    /// </summary>
    private async ValueTask<User?> StoredUserAsync(System.Security.Claims.ClaimsPrincipal user, CancellationToken ct)
    {
        var userId = ActingCaller.IdOf(user)?.ToString() ?? string.Empty;
        if (_storedUserFor is not null && string.Equals(_storedUserFor, userId, StringComparison.Ordinal))
            return _storedUser;

        _storedUser = await ActingCaller.LoadAsync(_session, user, ct);
        _storedUserFor = userId;
        return _storedUser;
    }

    /// <summary>
    /// The fields the caller's permission rules allow for an action on a type, for one entry or,
    /// with none, for every entry. Every field for a caller with no stored user and for an instance
    /// built without a resolver.
    /// </summary>
    private async ValueTask<FieldSet> RuleFieldsAsync(
        System.Security.Claims.ClaimsPrincipal user, string contentType, string action, Content? entry, CancellationToken ct)
    {
        if (_permissions is null || await StoredUserAsync(user, ct) is not { } stored)
            return FieldSet.All;

        return await _permissions.FieldSetAsync(stored, contentType, action, entry, ct);
    }

    /// <summary>Whether the stored caller holds the seeded SuperAdmin role, by its id.</summary>
    private static bool IsSuperAdmin(System.Security.Claims.ClaimsPrincipal storedCaller) =>
        storedCaller.HasClaim(StoredRoleId, SystemRoles.SuperAdminRoleId.ToString());

    public ValueTask<bool> ApplyAsync(string contentType, SensitivityLevel level, IDictionary<string, object> data, HttpContext httpContext, CancellationToken ct = default)
        => ApplyReadAsync(contentType, level, entry: null, data, httpContext.User, ct);

    public ValueTask<bool> ApplyAsync(Content entry, IDictionary<string, object> data, HttpContext httpContext, CancellationToken ct = default)
        => ApplyReadAsync(entry.ContentType, entry.Sensitivity, entry, data, httpContext.User, ct);

    public ValueTask<bool> ApplyPastAsync(Content entry, IDictionary<string, object> data, HttpContext httpContext, CancellationToken ct = default)
        => ApplyReadAsync(entry.ContentType, entry.Sensitivity, entry, data, httpContext.User, ct, past: true);

    // With past, the data is an earlier version's, which keeps the names its fields had then, so a
    // value kept under a name a field had before is judged as the field is now.
    private async ValueTask<bool> ApplyReadAsync(
        string contentType, SensitivityLevel level, Content? entry, IDictionary<string, object> data,
        System.Security.Claims.ClaimsPrincipal user, CancellationToken ct, bool past = false)
    {
        // 1. Document-level.
        if (!await MaySeeDocumentAsync(level, user, ct))
        {
            data.Clear();
            return level == SensitivityLevel.Hidden; // true when the whole document is hidden
        }

        var shown = await RuleFieldsAsync(user, contentType, "read", entry, ct);

        // Owner hiding is the owner's choice and not a sensitivity mode, so it runs with the mode off.
        var definition = await LoadDefinitionAsync(contentType, ct);

        // Nothing below can mask with the mode off and no set, so the rest is skipped when the type
        // has no owner-hidden field.
        var ownerHides = definition?.Fields.Any(f => !string.IsNullOrEmpty(f.ShownWhenListedIn)) == true;
        if (_mode == SensitivityMode.Off && shown.IsAll && !ownerHides)
            return false;

        // The renames are read only when a key is held that the type does not declare: an earlier
        // version, or an entry while a rename runs. Otherwise there is no other name to look for.
        var renames = past || HoldsUndeclaredKey(data, definition);

        // 2. Field-level, from the content type's schema.
        if (definition != null && _mode != SensitivityMode.Off)
        {
            await MaskFieldsAsync(data, contentType, definition, user, past, renames, ct);
        }

        // 2b. Fields the entry's owner has not listed.
        if (ownerHides && !await ExemptFromOwnerHidingAsync(user, ct))
        {
            // The owner's current choice decides, so an older version is judged by the entry itself.
            var source = entry?.Data ?? data;
            foreach (var field in definition!.Fields.Where(f => OwnerHiddenFields.Hides(f, source)).ToList())
            {
                foreach (var key in await KeysOfAsync(data, contentType, definition!, field, past, renames, ct))
                    data.Remove(key);
            }
        }

        // 3. The fields the caller's Read rules show. Left out rather than masked, as a field whose
        // mask is Remove is.
        if (!shown.IsAll)
        {
            foreach (var key in data.Keys.ToList())
            {
                if (!KeyAllowed(definition, key, shown)
                    || (past && !await FormerFieldsAllowAsync(definition, contentType, key, shown, ct)))
                {
                    data.Remove(key);
                }
            }
        }

        return false;
    }

    /// <summary>Masks each field the caller may not see, under its name and, for an earlier version, its former names.</summary>
    private async ValueTask MaskFieldsAsync(
        IDictionary<string, object> data, string contentType, ContentTypeDefinition definition,
        System.Security.Claims.ClaimsPrincipal user, bool past, bool renames, CancellationToken ct)
    {
        foreach (var field in definition.Fields)
        {
            if (await MaySeeFieldAsync(field, user, ct))
            {
                continue;
            }

            // A key two fields reach, a reused name, may already be gone when the second mask comes.
            foreach (var key in await KeysOfAsync(data, contentType, definition, field, past, renames, ct))
            {
                if (data.ContainsKey(key))
                {
                    ApplyMask(data, key, field);
                }
            }
        }
    }

    /// <summary>
    /// The keys of <paramref name="data"/> that hold a field's value: its name, the other name of a
    /// rename that is running, and every name it had before. For the entry as it is now a former
    /// name counts only while the type does not declare it, which is an entry the rename has not
    /// finished with, or one read just before it finished. A name a later field took over is that
    /// field's own.
    /// </summary>
    private async ValueTask<List<string>> KeysOfAsync(
        IDictionary<string, object> data, string contentType, ContentTypeDefinition definition, FieldDefinition field,
        bool past, bool renames, CancellationToken ct)
    {
        var keys = MatchingKeys(data, field.Name);
        if (!renames)
        {
            return keys;
        }

        var lineage = await LineageAsync(contentType, ct);
        foreach (var running in lineage.RunningNamesOf(field.Name))
        {
            keys.AddRange(MatchingKeys(data, running));
        }

        foreach (var former in lineage.FormerNamesOf(field.Name)
                     .Where(n => past || !definition.Fields.Any(f => string.Equals(f.Name, n, StringComparison.OrdinalIgnoreCase))))
        {
            keys.AddRange(MatchingKeys(data, former));
        }

        return keys.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Whether the set allows every declared field that had this name before. A key a later field
    /// took over is kept only when it is allowed for each.
    /// </summary>
    private async ValueTask<bool> FormerFieldsAllowAsync(
        ContentTypeDefinition? definition, string contentType, string key, FieldSet set, CancellationToken ct)
    {
        var lineage = await LineageAsync(contentType, ct);
        return definition is null
            || definition.Fields
                .Where(f => lineage.FormerNamesOf(f.Name).Contains(key, StringComparer.OrdinalIgnoreCase))
                .All(f => set.Allows(f.Name));
    }

    /// <summary>
    /// Drops the definitions and renames read so far, so the next read sees each type as it is now.
    /// </summary>
    /// <remarks>
    /// They are cached for the life of the instance, which is one request. An export keeps one
    /// instance for every page it reads, so it calls this at each page: a type changed, or a rename
    /// started or finished, between two pages is read as it is on the later page, and a page still
    /// reads each type, and its renames, at most once.
    /// </remarks>
    internal void ForgetSchemas()
    {
        _schemaCache.Clear();
        _lineageCache.Clear();
    }

    private static bool HoldsUndeclaredKey(IDictionary<string, object> data, ContentTypeDefinition? definition) =>
        definition is not null
        && data.Keys.Any(k => !definition.Fields.Any(f => string.Equals(f.Name, k, StringComparison.OrdinalIgnoreCase)));

    private async ValueTask<FieldLineage> LineageAsync(string contentType, CancellationToken ct)
    {
        if (_lineageCache.TryGetValue(contentType, out var cached))
        {
            return cached;
        }

        var lineage = await FieldLineage.LoadAsync(_session, contentType, ct);
        LineageLoads++;
        _lineageCache[contentType] = lineage;
        return lineage;
    }

    public async ValueTask ApplyWriteAsync(string contentType, IDictionary<string, object> incoming, IReadOnlyDictionary<string, object>? existing, HttpContext httpContext, CancellationToken ct = default)
    {
        // Read with the mode off as well. Nothing is masked then, but a token is still not a
        // caller's to write, and only the definition says which fields are tokens.
        var definition = await LoadDefinitionAsync(contentType, ct);
        if (definition == null)
            return;

        await GuardWriteAsync(definition, incoming, existing, existingEntry: null, updating: false, httpContext.User, ct);
    }

    public ValueTask ApplyWriteAsync(ContentTypeDefinition definition, IDictionary<string, object> incoming, IReadOnlyDictionary<string, object>? existing, HttpContext httpContext, CancellationToken ct = default)
        => GuardWriteAsync(definition, incoming, existing, existingEntry: null, updating: false, httpContext.User, ct);

    public async ValueTask ApplyWriteAsync(Content existing, IDictionary<string, object> incoming, HttpContext httpContext, CancellationToken ct = default)
    {
        var definition = await LoadDefinitionAsync(existing.ContentType, ct);
        if (definition == null)
            return;

        await GuardWriteAsync(definition, incoming, existing.Data, existing, updating: true, httpContext.User, ct);
    }

    public async ValueTask ApplyTransitionWriteAsync(Content existing, IDictionary<string, object> incoming, HttpContext httpContext, CancellationToken ct = default)
    {
        var definition = await LoadDefinitionAsync(existing.ContentType, ct);
        if (definition == null)
            return;

        await GuardWriteAsync(definition, incoming, existing.Data, existing, updating: false, httpContext.User, ct);
    }

    /// <summary>
    /// The read rule for a field of a type: sensitivity lets the caller see it and their Read rules
    /// show it, on the entry when one is given and on every entry they may read when not.
    /// </summary>
    /// <remarks>
    /// <see cref="ApplyAsync(Content, IDictionary{string, object}, HttpContext, CancellationToken)"/>
    /// shows exactly the fields this allows, so what a caller may filter or search on and what they
    /// are shown cannot drift apart.
    /// </remarks>
    public async ValueTask<bool> MayReadFieldAsync(
        string contentType, FieldDefinition field, Content? entry, System.Security.Claims.ClaimsPrincipal user, CancellationToken ct = default)
        => await MaySeeFieldAsync(field, user, ct)
           && (string.IsNullOrEmpty(field.ShownWhenListedIn)
               || await ExemptFromOwnerHidingAsync(user, ct)
               || (entry is not null && !OwnerHiddenFields.Hides(field, entry.Data)))
           && (await RuleFieldsAsync(user, contentType, "read", entry, ct)).Allows(field.Name);

    /// <summary>Whether the stored caller is the seeded SuperAdmin or holds view_sensitive, and so sees fields an owner has not listed.</summary>
    private async ValueTask<bool> ExemptFromOwnerHidingAsync(System.Security.Claims.ClaimsPrincipal user, CancellationToken ct)
    {
        var caller = await StoredCallerAsync(user, ct);
        return IsSuperAdmin(caller) || caller.HasClaim(StoredCapability, SystemCapabilities.ViewSensitive);
    }

    /// <summary>Whether the caller reads this entry's data at all: its own level, and a Read rule granting it.</summary>
    private async ValueTask<bool> MayReadEntryAsync(Content entry, System.Security.Claims.ClaimsPrincipal user, CancellationToken ct)
    {
        if (!await MaySeeDocumentAsync(entry.Sensitivity, user, ct))
            return false;

        return _permissions is not null
            && await StoredUserAsync(user, ct) is { } stored
            && await _permissions.CanPerformActionAsync(stored, entry.ContentType, "read", entry, ct);
    }

    /// <summary>
    /// The write rule, the one every write path applies: sensitivity, then the caller's field sets.
    /// </summary>
    /// <remarks>
    /// Creating (no stored data), a field outside the Create rules' sets that the request gives a
    /// value is refused.
    ///
    /// Updating a stored entry the caller may read, a field the Read rules granting it do not show is
    /// put back, and one they show and the Update rule does not let the caller set is refused when
    /// the request changes it and put back when it does not. On an entry the caller may not read (no
    /// Read rule grants it, or its own level withholds its data), nothing is compared: a field the
    /// rule granting the write lets the caller set (every field, when it holds no set) is written
    /// blind, as an Update rule without a Read rule always could, and every other one is put back.
    /// Comparing there would answer a guess at a value the caller cannot read, 403 for wrong and
    /// 200 for right. Sensitivity has already put back what the caller may not see.
    ///
    /// A transition carrying values (<paramref name="updating"/> false, with the entry) is judged the
    /// same way for reading and refuses nothing: a transition is not an update, and the fields its
    /// type declares for it are its own set. Stored data with no entry, which only a module's own
    /// write passes, is judged against the fields shown on every entry of the type.
    ///
    /// A refusal is a 403 for the whole request (<see cref="FieldWriteRefusedException"/>). Only a
    /// role holding a set can meet one, and every branch returns before reading anything more when
    /// the caller's rules hold none.
    /// </remarks>
    private async ValueTask GuardWriteAsync(
        ContentTypeDefinition definition,
        IDictionary<string, object> incoming,
        IReadOnlyDictionary<string, object>? existing,
        Content? existingEntry,
        bool updating,
        System.Security.Claims.ClaimsPrincipal user,
        CancellationToken ct)
    {
        // First, whatever the mode, the caller and the path: a token is written by the server
        // alone, so what was sent is dropped and the stored value put back before any rule below
        // reads the data. Nothing below can then refuse over a token, so no answer tells a caller
        // whether a guess matched.
        DropTokens(definition, incoming, existing);

        if (_mode != SensitivityMode.Off)
            await DropUnwritableAsync(definition, incoming, existing, user, ct);

        var refused = new List<string>();
        var undeclared = 0;

        void Refuse(string key)
        {
            if (DeclaredName(definition, key) is { } name)
            {
                if (!refused.Contains(name))
                    refused.Add(name);
            }
            else
            {
                undeclared++;
            }
        }

        if (existing is null)
        {
            var settable = await RuleFieldsAsync(user, definition.Name, "create", null, ct);
            if (settable.IsAll)
                return;

            foreach (var key in incoming.Keys.ToList())
            {
                if (KeyAllowed(definition, key, settable))
                    continue;

                if (!IsNull(incoming[key]))
                    Refuse(key);

                incoming.Remove(key);
            }
        }
        else
        {
            var readable = await RuleFieldsAsync(user, definition.Name, "read", existingEntry, ct);
            var writable = updating && existingEntry is not null
                ? await RuleFieldsAsync(user, definition.Name, "update", existingEntry, ct)
                : FieldSet.All;

            if (readable.IsAll && writable.IsAll)
                return;

            var entryRead = existingEntry is null || await MayReadEntryAsync(existingEntry, user, ct);

            var keys = incoming.Keys.Concat(existing.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var key in keys)
            {
                var settable = KeyAllowed(definition, key, writable);

                if (!entryRead)
                {
                    if (settable)
                        continue;

                    PutBack(incoming, existing, key);
                    continue;
                }

                if (!KeyAllowed(definition, key, readable))
                {
                    PutBack(incoming, existing, key);
                    continue;
                }

                if (settable)
                    continue;

                var stored = MatchingKeys(existing, key);
                var storedValue = stored.Count > 0 ? existing[stored[0]] : null;
                if (MatchingKeys(incoming, key).Any(sent => !SameValue(incoming[sent], storedValue)))
                    Refuse(key);

                PutBack(incoming, existing, key);
            }
        }

        if (refused.Count > 0 || undeclared > 0)
            throw new FieldWriteRefusedException(refused, undeclared);
    }

    /// <summary>
    /// Drops every value sent for a token field and puts the stored one back, or none on create.
    /// </summary>
    private static void DropTokens(
        ContentTypeDefinition definition, IDictionary<string, object> incoming, IReadOnlyDictionary<string, object>? existing)
    {
        foreach (var field in definition.Fields)
        {
            if (field is null || !barakoCMS.Core.Validation.TokenFields.IsToken(field.Type))
                continue;

            foreach (var sent in MatchingKeys(incoming, field.Name))
                incoming.Remove(sent);

            var stored = existing is null ? [] : MatchingKeys(existing, field.Name);
            if (stored.Count > 0)
                incoming[stored[0]] = existing![stored[0]];
        }
    }

    /// <summary>
    /// Drops every casing of a key the caller sent and puts the stored value back under the casing
    /// it was stored as, so neither sending nor omitting the field changes it.
    /// </summary>
    private static void PutBack(IDictionary<string, object> incoming, IReadOnlyDictionary<string, object> existing, string key)
    {
        foreach (var sent in MatchingKeys(incoming, key))
            incoming.Remove(sent);

        var stored = MatchingKeys(existing, key);
        if (stored.Count > 0)
            incoming[stored[0]] = existing[stored[0]];
    }

    /// <summary>
    /// Whether a data key is a field the set allows. A key matches the declared fields of its name
    /// ignoring case, as masking does, and is allowed only when every one of them is, so a key the
    /// type does not declare is allowed only by a set that allows every field.
    /// </summary>
    private static bool KeyAllowed(ContentTypeDefinition? definition, string key, FieldSet set)
    {
        if (set.IsAll)
            return true;

        var declared = definition?.Fields
            .Where(f => string.Equals(f.Name, key, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return declared is { Count: > 0 } && declared.All(f => set.Allows(f.Name));
    }

    /// <summary>The schema's spelling of a key, or null when the type does not declare it.</summary>
    private static string? DeclaredName(ContentTypeDefinition definition, string key) =>
        definition.Fields.FieldNamed(key)?.Name;

    private static bool IsNull(object? value) =>
        value is null or JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined };

    /// <summary>
    /// Whether a sent value is the stored one, compared as JSON rather than as text, since the store
    /// gives an object back with its keys in its own order.
    /// </summary>
    private static bool SameValue(object? sent, object? stored)
    {
        if (IsNull(sent) || IsNull(stored))
            return IsNull(sent) && IsNull(stored);

        var left = sent is JsonElement l ? l : JsonSerializer.SerializeToElement(sent);
        var right = stored is JsonElement r ? r : JsonSerializer.SerializeToElement(stored);
        return JsonElement.DeepEquals(left, right);
    }

    /// <summary>
    /// The read rule for a field, and the write rule too: a caller who may not see a field may not
    /// set it. <see cref="ApplyAsync"/> masks exactly the fields this refuses, so what a caller may
    /// filter on and what they are shown cannot drift apart.
    /// </summary>
    /// <remarks>
    /// A Public field, and any field with the mode off, is answered before the caller's roles are
    /// read, so an entry of a type with no restricted field costs no role query.
    /// </remarks>
    public async ValueTask<bool> MaySeeFieldAsync(
        FieldDefinition field, System.Security.Claims.ClaimsPrincipal user, CancellationToken ct = default)
    {
        if (_mode == SensitivityMode.Off || field.Sensitivity == SensitivityLevel.Public)
            return true;

        var caller = await StoredCallerAsync(user, ct);
        return IsSuperAdmin(caller) || CallerMaySee(field, caller);
    }

    /// <summary>
    /// The read rule for a document. <see cref="ApplyAsync"/> clears the data of exactly the
    /// documents this refuses.
    /// </summary>
    /// <remarks>
    /// An entry's own level is judged the way a field of that level with no role list of its own
    /// is. A Public entry is answered before the caller's roles are read.
    /// </remarks>
    public async ValueTask<bool> MaySeeDocumentAsync(
        SensitivityLevel level, System.Security.Claims.ClaimsPrincipal user, CancellationToken ct = default)
    {
        if (_mode == SensitivityMode.Off || level == SensitivityLevel.Public)
            return true;

        var caller = await StoredCallerAsync(user, ct);
        return IsSuperAdmin(caller) || CallerMaySee(new FieldDefinition { Sensitivity = level }, caller);
    }

    private async ValueTask DropUnwritableAsync(
        ContentTypeDefinition definition,
        IDictionary<string, object> incoming,
        IReadOnlyDictionary<string, object>? existing,
        System.Security.Claims.ClaimsPrincipal user,
        CancellationToken ct)
    {
        foreach (var field in definition.Fields)
        {
            if (await MaySeeFieldAsync(field, user, ct))
                continue;

            // The caller cannot see this field, so they cannot set it. Revert to the stored value
            // on update, or drop it entirely on create.
            // Drop every casing the caller sent, then put the stored value back under the casing it
            // was stored as. Removing first matters: the caller may have sent "salary" where the
            // store holds "Salary", and leaving theirs behind would keep their value in the document.
            foreach (var key in MatchingKeys(incoming, field.Name))
                incoming.Remove(key);

            // Restore unconditionally, not only when the caller sent the field. Omitting a field they
            // cannot see must not be a way to delete it.
            var stored = existing is null ? [] : MatchingKeys(existing, field.Name);
            if (stored.Count > 0)
                incoming[stored[0]] = existing![stored[0]];
        }
    }

    /// <summary>
    /// A field's own list decides when it has one, and the capability for its level when not.
    /// </summary>
    /// <remarks>
    /// The list replaces the default, it does not add to it: a role holding the capability and not
    /// on the list does not see the field. Called only by <see cref="MaySeeFieldAsync"/> and
    /// <see cref="MaySeeDocumentAsync"/>, with the stored caller, after they have answered for
    /// SuperAdmin. Every read and write in this class goes through those two.
    /// </remarks>
    private static bool CallerMaySee(FieldDefinition field, System.Security.Claims.ClaimsPrincipal user)
    {
        if (field.VisibleToRoles is { Count: > 0 })
            return field.VisibleToRoles.Any(entry => HoldsRole(user, entry));

        return field.Sensitivity switch
        {
            SensitivityLevel.Sensitive => user.HasClaim(StoredCapability, SystemCapabilities.ViewSensitive),
            SensitivityLevel.Hidden => user.HasClaim(StoredCapability, SystemCapabilities.ViewHidden),
            _ => true,
        };
    }

    private async ValueTask<ContentTypeDefinition?> LoadDefinitionAsync(string contentType, CancellationToken ct)
    {
        if (_schemaCache.TryGetValue(contentType, out var cached))
            return cached;
        var def = await AccountContentTypes.ResolveAsync(_session, contentType, ct);
        _schemaCache[contentType] = def;
        return def;
    }

    /// <summary>Whether the stored caller holds the role a list entry names.</summary>
    /// <remarks>
    /// An entry that reads as an id is a role id, which is what a list is stored as. Anything else
    /// is a role name, from a definition stored before ids were or naming a role that did not
    /// exist when it was written, and is matched exactly against the names of the caller's roles.
    /// </remarks>
    private static bool HoldsRole(System.Security.Claims.ClaimsPrincipal user, string? entry) =>
        entry is not null
        && (barakoCMS.Core.RoleReferences.IsId(entry, out var id)
            ? user.HasClaim(StoredRoleId, id.ToString())
            : user.HasClaim(StoredRoleName, entry));

    /// <summary>
    /// Every stored key that matches <paramref name="name"/> ignoring case.
    /// </summary>
    /// <remarks>
    /// Content data is a plain case-sensitive dictionary and nothing at the write boundary rejects a
    /// key that only differs from a schema field by case, so "Salary" and "salary" can both be
    /// stored. Masking one and leaving the other would hand the value to a caller who may not see the
    /// field. <c>ToPublic</c> already treats the two as the same field (its allowlist is
    /// OrdinalIgnoreCase); this is the same rule on the authenticated path.
    /// Materialised, because callers mutate the dictionary while walking the result.
    /// </remarks>
    private static List<string> MatchingKeys(IEnumerable<KeyValuePair<string, object>> data, string name) =>
        data.Where(kv => string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv.Key)
            .ToList();

    private static void ApplyMask(IDictionary<string, object> data, string key, FieldDefinition field)
    {
        var mask = field.Mask;
        if (mask == FieldMask.Default)
            mask = field.Sensitivity == SensitivityLevel.Hidden ? FieldMask.Remove : FieldMask.Redact;

        // Keyed by the record's own spelling, passed in by the caller, or a Redact would add a
        // second key beside the one holding the value and leave the original in place.
        switch (mask)
        {
            case FieldMask.Remove:
                data.Remove(key);
                break;
            case FieldMask.Last4:
                var s = data[key]?.ToString() ?? string.Empty;
                data[key] = s.Length <= 4 ? "****" : new string('*', s.Length - 4) + s[^4..];
                break;
            default: // Redact
                data[key] = "***";
                break;
        }
    }
}
