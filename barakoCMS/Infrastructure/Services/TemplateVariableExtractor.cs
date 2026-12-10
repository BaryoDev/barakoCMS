using barakoCMS.Models;
using barakoCMS.Infrastructure.Connectors;
using Marten;
using Microsoft.Extensions.Logging;
using System.Text.RegularExpressions;

namespace barakoCMS.Infrastructure.Services;

/// <summary>
/// Provides extraction and resolution of template variables for workflow actions.
/// Supports both system variables (id, contentType, status, etc.) and dynamic
/// data field variables from content.
/// </summary>
/// <remarks>A module cannot replace this. Core's registration wins, and a module that registers one is named in a startup warning.</remarks>
public interface ITemplateVariableExtractor
{
    /// <summary>
    /// Retrieves all available template variables for a specific content type.
    /// </summary>
    /// <param name="contentType">
    /// The content type name to extract data field variables from.
    /// If no content of this type exists, only system variables will be returned.
    /// </param>
    /// <param name="ct">Cancellation token for the asynchronous operation.</param>
    /// <returns>
    /// A <see cref="TemplateVariableCollection"/> containing both system variables
    /// (always present) and content-specific data field variables.
    /// </returns>
    /// <remarks>
    /// This method queries the database for a sample content item of the specified type
    /// to extract available data fields. The results can be used for autocomplete
    /// in workflow configuration interfaces.
    /// </remarks>
    Task<TemplateVariableCollection> GetVariablesAsync(string contentType, CancellationToken ct = default);

    /// <summary>
    /// Resolves all template variables in a string using actual content values.
    /// </summary>
    /// <param name="template">
    /// The template string containing variables in {{variable}} syntax.
    /// Example: "Order {{data.OrderNumber}} created at {{createdAt}}"
    /// </param>
    /// <param name="content">
    /// The content object providing values for variable resolution.
    /// Must not be null.
    /// </param>
    /// <returns>
    /// The template string with all variables replaced with their actual values.
    /// Variables that don't exist in the content remain unchanged.
    /// </returns>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="content"/> is null.
    /// </exception>
    /// <remarks>
    /// Supports system variables (id, contentType, status, createdAt, updatedAt)
    /// and dynamic data field variables (data.FieldName). Variable replacement
    /// is performed using StringBuilder for optimal performance.
    /// </remarks>
    string ResolveVariables(string template, Content content);

    /// <summary>
    /// Names the user an email is addressed to, by address, so <c>{{links.action "Approve"}}</c>
    /// can be signed for them. Call after the entry was prepared and before it is resolved. An
    /// extractor that signs no links ignores it.
    /// </summary>
    Task ForRecipientAsync(string? email, Content content, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// Resolves the template like <see cref="ResolveVariables(string, Content)"/>, encoding each
    /// substituted value for where the result is going. The template's own text is never changed.
    /// </summary>
    /// <remarks>
    /// The default only covers <see cref="TemplateValueEncoding.None"/>. An implementation that
    /// cannot encode refuses rather than returning values unescaped into an HTML body.
    /// </remarks>
    string ResolveVariables(string template, Content content, TemplateValueEncoding encoding) =>
        encoding == TemplateValueEncoding.None
            ? ResolveVariables(template, content)
            : throw new NotSupportedException($"{GetType().Name} does not support {encoding} encoding.");

    /// <summary>
    /// Reads what one action's templates name beyond the entry, so the resolves that follow for the
    /// same entry can fill it: the site's time zone and currency, who created the entry, and the
    /// transition that fired the workflow.
    /// </summary>
    /// <param name="content">The entry the templates are resolved against.</param>
    /// <param name="triggerEvent">The trigger that fired, such as <c>transition:Approve</c>.</param>
    /// <param name="eventSequence">The sequence of the event that fired it, or zero when it is not known.</param>
    /// <param name="templates">The action's parameter values. Only what they name is read.</param>
    /// <param name="ct">Cancellation token for the reads.</param>
    /// <remarks>
    /// The default does nothing, so an implementation written before this existed still compiles and
    /// leaves the placeholders it does not know as written.
    /// </remarks>
    Task PrepareAsync(
        Content content, string? triggerEvent, long eventSequence, IEnumerable<string> templates, CancellationToken ct = default) =>
        Task.CompletedTask;

    /// <summary>
    /// The same for a simulation, which is handed an entry the caller wrote. No user and no event is
    /// read: the author and the transition are filled with sample values.
    /// </summary>
    Task PrepareSampleAsync(
        Content content, string? triggerEvent, IEnumerable<string> templates, CancellationToken ct = default) =>
        Task.CompletedTask;

    /// <summary>
    /// Reads what more templates name for the entry last prepared, the way that prepare read, so an
    /// action that finds its text only when it runs (an email naming a stored template) resolves it
    /// like a parameter. What the earlier resolves noted is kept.
    /// </summary>
    /// <remarks>
    /// Does nothing when the last prepare was for another entry, or when nothing was prepared. The
    /// default does nothing, for an implementation written before this existed.
    /// </remarks>
    Task PrepareMoreAsync(Content content, IEnumerable<string> templates, CancellationToken ct = default) =>
        Task.CompletedTask;

    /// <summary>
    /// The same for a preview a signed-in user asked for: references are followed as that user may
    /// read them, and the author and the transition are sample values, since a preview has no event.
    /// </summary>
    /// <remarks>The default prepares a simulation, which follows no reference.</remarks>
    Task PreparePreviewAsync(Content content, Guid viewer, IEnumerable<string> templates, CancellationToken ct = default) =>
        PrepareSampleAsync(content, null, templates, ct);

    /// <summary>
    /// Reads the datasets a template declares for the entry last prepared, as the user that prepare
    /// read as, so <c>{{#each lines}}</c> and <c>{{= sum(lines.Total)}}</c> have rows to read.
    /// </summary>
    /// <param name="content">The entry the template is resolved against.</param>
    /// <param name="datasets">The saved query each dataset name stands for.</param>
    /// <param name="ct">Cancellation token for the reads.</param>
    /// <remarks>
    /// A dataset that cannot be read does not throw here. It is kept as a failure and the render
    /// that uses it fails with the reason. The default reads nothing, so a dataset placeholder stays
    /// as written.
    /// </remarks>
    Task PrepareDatasetsAsync(Content content, IReadOnlyDictionary<string, string> datasets, CancellationToken ct = default) =>
        Task.CompletedTask;

    /// <summary>
    /// What the resolves since the last prepare left out on purpose, for the run to record: a loop
    /// that stopped at its cap, with how many references the field held.
    /// </summary>
    /// <remarks>The default has nothing to say, for an implementation written before this existed.</remarks>
    IReadOnlyList<string> Notes => [];
}

/// <summary>
/// Names the user behind the event that fired a run, so a step that reads data reads it as that user
/// and not as the system. The extractor this host registers implements it; the answer is the same
/// one references are followed with.
/// </summary>
internal interface IWorkflowActor
{
    /// <summary>The user on the event, or <see cref="Guid.Empty"/> when there is nobody.</summary>
    Task<Guid> ActorOfAsync(Content content, string? triggerEvent, long eventSequence, CancellationToken ct);

    /// <summary>
    /// The user a run on a clock acts as. When set it is the answer to every question of who is behind
    /// the run, in place of the event's user. Null leaves the event's user, as every other run has.
    /// </summary>
    Guid? RunAs { get; set; }
}

/// <summary>How a substituted value is written into the text a template produces.</summary>
public enum TemplateValueEncoding
{
    /// <summary>As stored.</summary>
    None,

    /// <summary>HTML-encoded, for a value landing in an HTML body.</summary>
    Html,

    /// <summary>Line breaks replaced by a space, for a value landing in a header such as a subject.</summary>
    SingleLine,

    /// <summary>
    /// HTML-encoded with its braces as well, for an email template's body. A value then can never
    /// pair with another value's braces into something that reads as a placeholder, so whatever
    /// reads as one afterwards is the author's own text.
    /// </summary>
    HtmlAndBraces,
}

/// <summary>
/// Extracts and documents available template variables for workflows.
/// </summary>
/// <remarks>
/// Built with only a session, it follows no reference and builds no link, and those placeholders
/// are left as written.
/// </remarks>
public class TemplateVariableExtractor(
    IDocumentSession session,
    IPermissionResolver? permissions,
    barakoCMS.Core.Interfaces.ISensitivityService? sensitivity,
    Microsoft.Extensions.Configuration.IConfiguration? configuration) : ITemplateVariableExtractor, IWorkflowActor
{
    Task<Guid> IWorkflowActor.ActorOfAsync(Content content, string? triggerEvent, long eventSequence, CancellationToken ct) =>
        ActorAsync(content, triggerEvent, eventSequence, ct);

    /// <inheritdoc />
    public Guid? RunAs { get; set; }

    /// <summary>The setting that holds the console's URL, which <c>links.console</c> is built on.</summary>
    public const string ConsoleUrlKey = "App:ConsoleUrl";

    public async Task<TemplateVariableCollection> GetVariablesAsync(string contentType, CancellationToken ct = default)
    {
        var collection = new TemplateVariableCollection
        {
            SystemVariables = GetSystemVariables(),
            Formats = GetFormats()
        };

        // Get sample content to extract data fields
        var sampleContent = await session.Query<Content>()
            .Where(c => c.ContentType == contentType)
            .Take(1)
            .FirstOrDefaultAsync(ct);

        if (sampleContent != null)
        {
            collection.DataFields = ExtractDataFields(sampleContent);
        }

        return collection;
    }

    /// <summary>Signs action links. Null leaves <c>links.action</c> empty.</summary>
    internal ActionLinkTokenIssuer? ActionLinks { get; init; }

    /// <summary>Runs the saved queries a template's datasets name. Null leaves a dataset unread.</summary>
    internal barakoCMS.Infrastructure.Connectors.IContextQueryRunner? Queries { get; init; }

    /// <summary>For the type and the count of a dataset read, never a value.</summary>
    internal Microsoft.Extensions.Logging.ILogger? Log { get; init; }

    private Guid? _recipient;

    public async Task ForRecipientAsync(string? email, Content content, CancellationToken ct = default)
    {
        _recipient = null;
        if (ActionLinks is not { Enabled: true } || content is null)
            return;

        if (!string.IsNullOrWhiteSpace(email))
        {
            var wanted = email.Trim().ToLowerInvariant();
            var user = await session.Query<User>().FirstOrDefaultAsync(u => u.Email.ToLower() == wanted, ct);
            _recipient = user?.Id;
        }

        if (_preparedFor == content.Id && _prepared.Links is { } links)
            _prepared = _prepared with { Links = links with { Action = await ActionLinkAsync(content, ct) } };
    }

    /// <summary>The signer for this entry and the recipient, or null when there is none to sign for.</summary>
    private async Task<Func<string, string?>?> ActionLinkAsync(Content content, CancellationToken ct)
    {
        if (ActionLinks is not { Enabled: true } issuer || _recipient is not { } user
            || content is barakoCMS.Features.Workflows.ErasedContent)
            return null;

        var lifecycle = (await session.Query<ContentTypeDefinition>()
            .FirstOrDefaultAsync(d => d.Name == content.ContentType, ct))?.Lifecycle;
        if (lifecycle is null)
            return null;

        var state = content.LifecycleState ?? lifecycle.InitialState;
        var now = DateTimeOffset.UtcNow;

        return name =>
        {
            var declared = lifecycle.Transitions.FirstOrDefault(
                t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
            return declared is null || !string.Equals(declared.From, state, StringComparison.OrdinalIgnoreCase)
                ? null
                : issuer.Issue(content.Id, declared.Name, user, state, now);
        };
    }

    private Guid _preparedFor;
    private TemplateContext _prepared = TemplateContext.Unprepared;

    public string ResolveVariables(string template, Content content) =>
        Resolve(template, content, TemplateValueEncoding.None, PreparedFor(content));

    public string ResolveVariables(string template, Content content, TemplateValueEncoding encoding) =>
        Resolve(template, content, encoding, PreparedFor(content));

    /// <remarks>
    /// Kept on the extractor and not handed to each resolve, because a Conditional resolves its
    /// children with the extractor of the same scope and is told nothing but the entry. Kept per
    /// entry, so a resolve for some other entry never reads this one's author.
    /// </remarks>
    private TemplateContext PreparedFor(Content? content) =>
        content is not null && content.Id == _preparedFor ? _prepared : TemplateContext.Unprepared;

    public async Task PrepareAsync(
        Content content, string? triggerEvent, long eventSequence, IEnumerable<string> templates, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content, nameof(content));

        var list = templates as IReadOnlyCollection<string> ?? templates.ToList();
        var needs = TemplateExpression.Needs(list);
        var (zone, currency, siteUrl) = needs.Site ? await SiteSettingsAsync(ct) : NoSiteSettings;
        _fired = null;

        _prepared = new TemplateContext(
            zone,
            currency,
            needs.Author ? await PersonAsync(content.CreatedBy, ct) : null,
            needs.Transition ? await TransitionAsync(content, triggerEvent, eventSequence, ct) : null,
            await LinksForAsync(content, siteUrl, list, ct),
            await ReferencesAsync(
                content, token => ActorAsync(content, triggerEvent, eventSequence, token), TemplateExpression.FollowedFields(list), ct),
            []);
        _preparedFor = content.Id;
        _datasets = null;
        _actorOf = token => ActorAsync(content, triggerEvent, eventSequence, token);
        Remember(list, (more, token) => PrepareAsync(content, triggerEvent, eventSequence, more, token));
    }

    private IReadOnlyCollection<string> _preparedTemplates = [];
    private Func<IReadOnlyCollection<string>, CancellationToken, Task>? _prepareAgain;

    private void Remember(IReadOnlyCollection<string> templates, Func<IReadOnlyCollection<string>, CancellationToken, Task> again)
    {
        _preparedTemplates = [.. templates];
        _prepareAgain = again;
    }

    public async Task PrepareMoreAsync(Content content, IEnumerable<string> templates, CancellationToken ct = default)
    {
        if (_prepareAgain is not { } again || content is null || content.Id != _preparedFor) return;

        var notes = _prepared.Notes;
        var datasets = _datasets;
        await again([.. _preparedTemplates, .. templates], ct);
        if (notes is not null) _prepared = _prepared with { Notes = notes };
        if (datasets is not null)
        {
            _datasets = datasets;
            _prepared = _prepared with { Datasets = datasets };
        }
    }

    private Func<CancellationToken, Task<Guid>>? _actorOf;
    private IReadOnlyDictionary<string, TemplateDataset>? _datasets;

    public async Task PrepareDatasetsAsync(Content content, IReadOnlyDictionary<string, string> datasets, CancellationToken ct = default)
    {
        if (content is null || content.Id != _preparedFor || datasets.Count == 0) return;

        if (content is barakoCMS.Features.Workflows.ErasedContent)
        {
            var erased = datasets.ToDictionary(d => d.Key, d => Unread(d.Value, ErasedDataset), StringComparer.Ordinal);
            _datasets = erased;
            _prepared = _prepared with { Datasets = erased };
            return;
        }

        if (_actorOf is not { } actorOf)
        {
            _prepared.Note("A simulation reads no dataset, so a loop or a formula over one is left as written.");
            return;
        }

        var actor = await actorOf(ct);
        var read = new Dictionary<string, TemplateDataset>(StringComparer.Ordinal);

        // One deadline for all of them, and the first one that cannot be read ends the reading.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(DatasetReadBudget);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        TemplateDataset? stopped = null;
        foreach (var (name, slug) in datasets)
        {
            read[name] = stopped is null
                ? await ReadDatasetAsync(content, name, slug, actor, DatasetReadBudget - clock.Elapsed, deadline.Token, ct)
                : Unread(slug, stopped.Failure!, stopped.Transient);

            if (read[name].Failure is not null) stopped ??= read[name];
        }

        _datasets = read;
        _prepared = _prepared with { Datasets = read };
    }

    /// <summary>The longest all of a template's datasets may take to read together.</summary>
    internal static readonly TimeSpan DatasetReadBudget = TimeSpan.FromSeconds(30);

    private async Task<TemplateDataset> ReadDatasetAsync(
        Content content, string name, string slug, Guid actor, TimeSpan left, CancellationToken deadline, CancellationToken ct)
    {
        if (!TemplateDatasets.IsValidName(name))
        {
            return Unread(slug, $"'{TemplateDatasets.Shown(name)}' cannot be a dataset name. A name is letters, digits and underscores, starts with a letter, and is not one the template already uses.");
        }

        if (left <= TimeSpan.Zero) return Unread(slug, TookTooLong(name), transient: true);

        if (Queries is null || string.IsNullOrWhiteSpace(slug) || !Slugs.IsValid(slug))
        {
            return Unread(slug, $"The dataset '{name}' does not name a saved query.");
        }

        var definition = await session.Query<QueryDefinition>().FirstOrDefaultAsync(q => q.Slug == slug && q.DeletedAt == null, ct);
        if (definition is null) return Unread(slug, $"The saved query '{slug}' for the dataset '{name}' does not exist.");

        var (values, _) = QueryBinding.Bind(definition, content, null);
        QueryResult result;
        try
        {
            result = await Queries.RunAsync(
                TemplateDatasets.Probe(definition), new QueryRunContext(values) { AsActor = true, Actor = actor, Timeout = left }, deadline);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Unread(slug, TookTooLong(name), transient: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log?.LogWarning("Dataset '{Dataset}' failed with {Error}", name, ex.GetType().Name);
            return Unread(slug, $"The dataset '{name}' could not be read.", transient: true);
        }

        if (!result.Ok) return Unread(slug, $"The dataset '{name}' ({slug}): {result.Refusal}", result.TimedOut);

        Log?.LogDebug("Dataset '{Dataset}' read {Count} rows", name, result.Count);
        return result.Count > TemplateExpression.MaxDatasetRows
            ? Unread(slug, $"The dataset '{name}' holds more than {TemplateExpression.MaxDatasetRows} rows, which is the most a template renders.")
            : new TemplateDataset(slug, result.Rows);
    }

    internal const string ErasedDataset = "An erased entry reads no dataset.";

    private static string TookTooLong(string name) =>
        $"The dataset '{name}' took longer to read than the {DatasetReadBudget.TotalSeconds:0} seconds all of a template's datasets are given.";

    private static TemplateDataset Unread(string slug, string failure, bool transient = false) => new(slug, [], failure, transient);

    public async Task PreparePreviewAsync(Content content, Guid viewer, IEnumerable<string> templates, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content, nameof(content));

        var list = templates as IReadOnlyCollection<string> ?? templates.ToList();
        var (zone, currency, siteUrl) = TemplateExpression.Needs(list).Site ? await SiteSettingsAsync(ct) : NoSiteSettings;

        _prepared = new TemplateContext(
            zone,
            currency,
            TemplatePerson.Sample,
            null,
            await LinksForAsync(content, siteUrl, list, ct),
            await ReferencesAsync(content, _ => Task.FromResult(viewer), TemplateExpression.FollowedFields(list), ct),
            []);
        _preparedFor = content.Id;
        _datasets = null;
        _actorOf = _ => Task.FromResult(viewer);
        Remember(list, (more, token) => PreparePreviewAsync(content, viewer, more, token));
    }

    /// <remarks>A simulation follows no reference: it has no user to read them as.</remarks>
    public async Task PrepareSampleAsync(
        Content content, string? triggerEvent, IEnumerable<string> templates, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content, nameof(content));

        var list = templates as IReadOnlyCollection<string> ?? templates.ToList();
        var (zone, currency, siteUrl) = TemplateExpression.Needs(list).Site ? await SiteSettingsAsync(ct) : NoSiteSettings;
        var transition = triggerEvent is null ? null : WorkflowEvents.TransitionName(triggerEvent);

        _prepared = new TemplateContext(
            zone,
            currency,
            TemplatePerson.Sample,
            transition is { Length: > 0 } ? new TemplateTransition(transition, content.UpdatedAt, TemplatePerson.Sample) : null,
            await LinksForAsync(content, siteUrl, list, ct),
            References: null,
            []);
        _preparedFor = content.Id;
        _datasets = null;
        _actorOf = null;
        Remember(list, (more, token) => PrepareSampleAsync(content, triggerEvent, more, token));
    }

    public IReadOnlyList<string> Notes => _prepared.Notes ?? [];

    private static readonly (TimeZoneInfo? Zone, string? Currency, string? Url) NoSiteSettings = (TimeZoneInfo.Utc, null, null);

    /// <summary>The bases links are built on, or null when this extractor was given no configuration.</summary>
    /// <remarks>The entry's public address is read only when a template names <c>links.public</c>.</remarks>
    private async Task<TemplateLinks?> LinksForAsync(
        Content content, string? siteUrl, IReadOnlyCollection<string> templates, CancellationToken ct)
    {
        if (configuration is null)
        {
            return null;
        }

        var publicUrl = templates.Any(t => t?.Contains("links.public", StringComparison.Ordinal) == true)
                        && content is not barakoCMS.Features.Workflows.ErasedContent
            ? await EntryUrls.PublicUrlAsync(session, content, siteUrl, configuration, ct)
            : null;

        return new TemplateLinks(
            EntryUrls.AbsoluteBase(configuration[barakoCMS.Infrastructure.Security.CanonicalHost.BaseUrlKey]),
            EntryUrls.AbsoluteBase(configuration[ConsoleUrlKey]),
            EntryUrls.AbsoluteBase(siteUrl),
            publicUrl,
            await ActionLinkAsync(content, ct));
    }

    /// <summary>The time zone, currency and URL of the tenant's published <c>site</c> entry.</summary>
    /// <remarks>
    /// No entry, or no <c>TimeZone</c> on it, is UTC. A <c>TimeZone</c> this server does not know is
    /// null, which leaves every date format as written: a typing mistake in the setting should show
    /// in the first message sent, and UTC in its place would be hours wrong and look right.
    /// </remarks>
    private async Task<(TimeZoneInfo? Zone, string? Currency, string? Url)> SiteSettingsAsync(CancellationToken ct)
    {
        var site = await SiteAsync(session, ct);
        var zone = EntryUrls.Setting(site, "TimeZone");

        return (zone is null ? TimeZoneInfo.Utc : TemplateExpression.Zone(zone),
            TemplateExpression.CurrencyCode(EntryUrls.Setting(site, "Currency")),
            EntryUrls.Setting(site, "Url"));
    }

    private static Task<Content?> SiteAsync(IQuerySession reader, CancellationToken ct) =>
        reader.Query<Content>()
            .Where(c => c.ContentType == barakoCMS.Features.Site.ShareLinks.ShareLinkKeys.SiteType
                        && c.Status == ContentStatus.Published)
            .OrderBy(c => c.CreatedAt)
            .Take(1)
            .FirstOrDefaultAsync(ct);

    /// <summary>The tenant's time zone for a condition that reads the clock: UTC with no setting, or null for a zone this server does not know.</summary>
    internal static async Task<TimeZoneInfo?> TenantZoneAsync(IQuerySession reader, CancellationToken ct)
    {
        var zone = EntryUrls.Setting(await SiteAsync(reader, ct), "TimeZone");
        return zone is null ? TimeZoneInfo.Utc : TemplateExpression.Zone(zone);
    }

    private bool? _tenantIsRegistered;

    /// <summary>The user as a template may name them, or nobody.</summary>
    /// <remarks>
    /// A user is global and a workflow belongs to one tenant, so the id on an entry is not enough to
    /// hand out a name and an address: a platform administrator working under a tenant header, a
    /// member since removed and the owner of an API key all leave their id on what they touch. In a
    /// registered tenant only an active member is named. Anyone else is nobody, like a deleted account.
    /// </remarks>
    private async Task<TemplatePerson> PersonAsync(Guid userId, CancellationToken ct)
    {
        if (userId == Guid.Empty || !await IsNameableAsync(userId, ct)) return TemplatePerson.Nobody;

        var user = await session.LoadAsync<User>(userId, ct);
        return user is null ? TemplatePerson.Nobody : new TemplatePerson(user.Username, user.Email);
    }

    /// <summary>
    /// The rule sign-in applies in <c>TokenIssuer</c>: the default tenant and a slug nobody
    /// registered have no memberships to ask, and every user of the deployment works there. A
    /// registered tenant asks for an active membership.
    /// </summary>
    private async Task<bool> IsNameableAsync(Guid userId, CancellationToken ct)
    {
        var slug = barakoCMS.Infrastructure.Multitenancy.TenantScopes.SlugFor(session.TenantId);
        if (slug == Tenant.DefaultSlug) return true;

        _tenantIsRegistered ??= await session.Query<Tenant>().AnyAsync(t => t.Slug == slug, ct);
        if (_tenantIsRegistered == false) return true;

        return await session.Query<Membership>()
            .AnyAsync(m => m.UserId == userId && m.TenantSlug == slug && m.Status == MembershipStatus.Active, ct);
    }

    /// <summary>The transition event that fired the workflow, or null when there is none to name.</summary>
    /// <remarks>
    /// Read from the event and not from the entry. By the time an action runs the entry may have
    /// been edited again, and its last editor and time are then somebody else's.
    ///
    /// With a sequence it is that one event, read by its sequence and checked to be on this entry's
    /// stream. Not the stream itself: every edit on it carries the entry's whole data, and an entry
    /// edited thousands of times would be read in full to find one event.
    ///
    /// Without a sequence, which is a caller that does not know the event, it is the
    /// latest event of that transition on the entry. Two transitions of one name before the first
    /// is handled would both name the later one. An event stored before events carried their own
    /// time gives the entry's last change as the time.
    /// </remarks>
    private async Task<TemplateTransition?> TransitionAsync(
        Content content, string? triggerEvent, long eventSequence, CancellationToken ct)
    {
        if (triggerEvent is null || WorkflowEvents.TransitionName(triggerEvent) is not { Length: > 0 } name)
        {
            return null;
        }

        if (eventSequence > 0)
        {
            var fired = await FiredAsync(eventSequence, ct);

            if (fired is null || fired.StreamId != content.Id || fired.Data is not barakoCMS.Events.ContentTransitioned at)
            {
                return null;
            }

            return new TemplateTransition(
                at.Transition, ContentProjection.OccurredAt(fired), await PersonAsync(at.UpdatedBy, ct));
        }

        var contentId = content.Id;
        var latest = await session.Events.QueryRawEventDataOnly<barakoCMS.Events.ContentTransitioned>()
            .Where(e => e.Id == contentId && e.Transition == name)
            .OrderByDescending(e => e.OccurredAt)
            .FirstOrDefaultAsync(ct);

        if (latest is null)
        {
            return null;
        }

        return new TemplateTransition(
            latest.Transition,
            latest.OccurredAt == default ? content.UpdatedAt : latest.OccurredAt,
            await PersonAsync(latest.UpdatedBy, ct));
    }

    private (long Sequence, JasperFx.Events.IEvent? Event)? _fired;

    /// <summary>The event of a sequence, read once for one prepare however many placeholders ask.</summary>
    private async Task<JasperFx.Events.IEvent?> FiredAsync(long sequence, CancellationToken ct)
    {
        if (_fired is { } read && read.Sequence == sequence) return read.Event;

        var fired = await session.Events.QueryAllRawEvents()
            .Where(e => e.Sequence == sequence)
            .FirstOrDefaultAsync(ct);

        _fired = (sequence, fired);
        return fired;
    }

    /// <summary>
    /// The user whose action fired the workflow, whose read permission decides what a followed
    /// reference renders. Empty when there is none, and then every reference renders empty.
    /// </summary>
    /// <remarks>
    /// With a sequence it is the user on that event, so a later edit by somebody else does not
    /// change whose permission is asked. An event on another entry's stream, or one that carries no
    /// user, is nobody. Without a sequence, which is a caller that does not know the event, it
    /// is the entry's author for a create and its last editor for anything else.
    /// </remarks>
    private async Task<Guid> ActorAsync(Content content, string? triggerEvent, long eventSequence, CancellationToken ct)
    {
        if (RunAs is { } runAs) return runAs;

        if (eventSequence <= 0)
        {
            return triggerEvent == WorkflowEvents.Created ? content.CreatedBy : content.LastModifiedBy;
        }

        var fired = await FiredAsync(eventSequence, ct);
        if (fired is null || fired.StreamId != content.Id) return Guid.Empty;

        return fired.Data switch
        {
            barakoCMS.Events.ContentCreated e => e.CreatedBy,
            barakoCMS.Events.ContentUpdated e => e.UpdatedBy,
            barakoCMS.Events.ContentStatusChanged e => e.UpdatedBy,
            barakoCMS.Events.ContentTransitioned e => e.UpdatedBy,
            barakoCMS.Events.ContentScheduled e => e.UpdatedBy,
            barakoCMS.Events.ContentSensitivityScheduled e => e.UpdatedBy,
            barakoCMS.Events.ContentSensitivityChanged e => e.UpdatedBy,
            _ => Guid.Empty,
        };
    }

    /// <summary>
    /// The reference fields the templates follow, each with the entries it points at as the
    /// triggering user may read them. Null when the templates follow none, or when this extractor
    /// was given nothing to check a read with.
    /// </summary>
    /// <remarks>
    /// One level deep: a loop item's own references are not followed. The reads are bounded and do
    /// not grow with the number of placeholders: the entry's type, the user, and one query for every
    /// id the named fields hold, at most <see cref="TemplateExpression.MaxLoopItems"/> of a list.
    /// Each entry is then checked with the permission and sensitivity services the API reads with,
    /// which cache the user's roles and each type's schema for the scope.
    ///
    /// An entry the user may not read is left out, the same as one that does not exist, and a field
    /// of a readable entry is kept only when the read would show it unchanged: a masked value, even
    /// one showing its last four characters, is not a value this user sees.
    /// </remarks>
    private async Task<IReadOnlyDictionary<string, TemplateFollowed>?> ReferencesAsync(
        Content content, Func<CancellationToken, Task<Guid>> actor, HashSet<string> named, CancellationToken ct)
    {
        if (named.Count == 0 || permissions is null || sensitivity is null || content.Data is null) return null;

        var followed = new Dictionary<string, TemplateFollowed>(StringComparer.Ordinal);
        if (content is barakoCMS.Features.Workflows.ErasedContent) return followed;

        var type = content.ContentType;
        var definition = await session.Query<ContentTypeDefinition>().FirstNamedAsync(type, ct);

        var fields = definition?.Fields
            .Where(f => f is not null
                        && named.Contains(f.Name)
                        && string.Equals(f.Type, "reference", StringComparison.OrdinalIgnoreCase))
            .ToList() ?? [];

        if (fields.Count == 0) return null;

        var idsOf = new Dictionary<string, (List<Guid> Ids, int Total)>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            idsOf[field.Name] = IdsIn(content.Data.TryGetValue(field.Name, out var value) ? value : null, field.Multiple);
        }

        var readable = await ReadableAsync(
            idsOf.Values.SelectMany(v => v.Ids).Distinct().ToArray(),
            await actor(ct),
            ct);

        foreach (var field in fields)
        {
            var (ids, total) = idsOf[field.Name];
            var items = new List<Content>(ids.Count);
            foreach (var id in ids)
            {
                if (readable.TryGetValue(id, out var item)
                    && (string.IsNullOrEmpty(field.ReferenceType)
                        || string.Equals(item.Type, field.ReferenceType, StringComparison.OrdinalIgnoreCase)))
                {
                    items.Add(item.Shown);
                }
            }

            followed[field.Name] = new TemplateFollowed(field.Multiple, total, items);
        }

        return followed;
    }

    /// <summary>The ids a reference value holds, the first <see cref="TemplateExpression.MaxLoopItems"/> of a list, and how many it holds.</summary>
    private static (List<Guid> Ids, int Total) IdsIn(object? value, bool multiple)
    {
        if (value is null) return ([], 0);

        if (multiple)
        {
            if (!barakoCMS.Core.Validation.ReferenceFields.TryReadList(value, out var texts)) return ([], 0);

            var ids = texts.Select(t => Guid.TryParse(t, out var id) ? id : Guid.Empty).ToList();
            return (ids.Take(TemplateExpression.MaxLoopItems).Where(id => id != Guid.Empty).ToList(), ids.Count);
        }

        var text = value is System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } element
            ? element.GetString()
            : value.ToString();

        return Guid.TryParse(text, out var single) ? ([single], 1) : ([], 0);
    }

    /// <summary>
    /// The entries among <paramref name="ids"/> the user may read, each holding only the fields the
    /// user is shown, by id with the entry's stored type. One query for the entries.
    /// </summary>
    /// <remarks>
    /// A document the read answers as hidden is shown as <c>GET /api/contents/{id}</c> shows it:
    /// no data, and <c>HIDDEN</c> as its content type. Its stored type is kept beside it only to
    /// check it is the type the reference field points at.
    /// </remarks>
    private async Task<Dictionary<Guid, (string Type, FollowedContent Shown)>> ReadableAsync(Guid[] ids, Guid actor, CancellationToken ct)
    {
        var readable = new Dictionary<Guid, (string Type, FollowedContent Shown)>();
        if (ids.Length == 0 || actor == Guid.Empty) return readable;

        var user = await session.LoadAsync<User>(actor, ct);
        if (user is null) return readable;

        var entries = await session.Query<Content>().Where(c => c.Id.In(ids)).ToListAsync(ct);

        var request = new Microsoft.AspNetCore.Http.DefaultHttpContext
        {
            User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                [new System.Security.Claims.Claim("UserId", user.Id.ToString())], nameof(TemplateVariableExtractor))),
        };

        foreach (var entry in entries)
        {
            if (!await permissions!.CanPerformActionAsync(user, entry.ContentType, "read", entry, ct)) continue;

            var shown = new Dictionary<string, object>(entry.Data);
            var hidden = await sensitivity!.ApplyAsync(entry, shown, request, ct);

            var data = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var (key, value) in shown)
            {
                if (!hidden && entry.Data.TryGetValue(key, out var stored) && ReferenceEquals(stored, value)) data[key] = value;
            }

            readable[entry.Id] = (entry.ContentType, new FollowedContent
            {
                Id = entry.Id,
                ContentType = hidden ? barakoCMS.Core.HiddenContentType.Name : entry.ContentType,
                Status = entry.Status,
                Sensitivity = entry.Sensitivity,
                CreatedAt = entry.CreatedAt,
                UpdatedAt = entry.UpdatedAt,
                Data = data,
            });
        }

        return readable;
    }

    /// <summary>
    /// The resolution itself, which needs no database. Static so a caller holding no extractor, such
    /// as a conditional resolving its children, gets exactly the same rules.
    /// </summary>
    /// <remarks>
    /// There is no syntax for inserting a value raw into HTML. A data field can hold whatever a public
    /// form submitted, and the template cannot tell such a field from one an editor wrote.
    /// </remarks>
    public static string Resolve(string template, Content content, TemplateValueEncoding encoding) =>
        Resolve(template, content, encoding, TemplateContext.Unprepared);

    internal static string Resolve(string template, Content content, TemplateValueEncoding encoding, TemplateContext context)
    {
        ArgumentNullException.ThrowIfNull(content, nameof(content));

        if (string.IsNullOrEmpty(template))
            return template;

        // A backstop: resolving is linear, and this bounds what one parameter costs on every run.
        if (template.Length > TemplateExpression.MaxTemplateLength)
        {
            context.Note(string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"A parameter of {template.Length} characters is past the {TemplateExpression.MaxTemplateLength} character cap, so its placeholders were not resolved and it was sent as written."));
            return template;
        }

        return Render(template, TemplateExpression.Pieces(template), content, encoding, context, new RenderBudget());
    }

    /// <summary>The most placeholders one render evaluates, counting every pass of every loop.</summary>
    internal const int MaxEvaluatedHoles = 100_000;

    /// <summary>The count of placeholders one render has evaluated so far, shared by its loops.</summary>
    private sealed class RenderBudget
    {
        private int _holes;

        public void Spend()
        {
            if (++_holes > MaxEvaluatedHoles)
            {
                throw new TemplateRenderException(System.FormattableString.Invariant(
                    $"The template evaluates more than {MaxEvaluatedHoles} placeholders, which is the most one render evaluates."));
            }
        }
    }

    /// <summary>One pass over a template that is already cut into pieces. A loop cuts its body once and reuses the pieces for every item.</summary>
    private static string Render(
        string template, List<TemplateExpression.Piece> pieces, Content content,
        TemplateValueEncoding encoding, TemplateContext context, RenderBudget budget)
    {
        // Single pass over the ORIGINAL template. Because each {{...}} token is resolved exactly
        // once and substituted values are NOT re-scanned, a content field whose value itself
        // contains "{{data.Other}}" cannot inject/leak another field (second-order injection).
        // A formatted value, a name, a duration, a link and a referenced entry's value go through
        // Encode like any other value. A loop's body is template text, resolved once per item.
        var rendered = new System.Text.StringBuilder(template.Length);
        foreach (var piece in pieces)
        {
            switch (piece.Kind)
            {
                case TemplateExpression.PieceKind.Hole:
                    budget.Spend();
                    var value = TemplateExpression.Evaluate(piece.Hole!.Groups[1].Value, content, context);
                    rendered.Append(value is null ? piece.Hole.Value : Encode(value, encoding));
                    break;

                case TemplateExpression.PieceKind.Loop when piece.Dataset is not null && TemplateExpression.DatasetRows(piece, context) is { } rows:
                    var rowPieces = TemplateExpression.Pieces(piece.Body!);
                    foreach (var row in rows)
                    {
                        rendered.Append(Render(piece.Body!, rowPieces, content, encoding, context.ForRow(row), budget));
                        CheckSize(rendered);
                    }

                    break;

                case TemplateExpression.PieceKind.Loop when TemplateExpression.LoopItems(piece, context) is { } items:
                    var itemContext = context.ForItem();
                    var itemPieces = TemplateExpression.Pieces(piece.Body!);
                    foreach (var item in items)
                    {
                        rendered.Append(Render(piece.Body!, itemPieces, item, encoding, itemContext, budget));
                        CheckSize(rendered);
                    }

                    break;

                default:
                    rendered.Append(template, piece.Start, piece.Length);
                    break;
            }

            CheckSize(rendered);
        }

        return rendered.ToString();
    }

    /// <summary>Fails the render once it is past <see cref="TemplateExpression.MaxOutputLength"/>. Nothing is cut.</summary>
    private static void CheckSize(System.Text.StringBuilder rendered)
    {
        if (rendered.Length > TemplateExpression.MaxOutputLength)
        {
            throw new TemplateRenderException(System.FormattableString.Invariant(
                $"The template renders to more than {TemplateExpression.MaxOutputLength} characters, which is the most a template renders."));
        }
    }

    private static readonly Regex LineBreaks = new(@"[\r\n\u0085\u2028\u2029]+", RegexOptions.Compiled);

    internal static string Encode(string value, TemplateValueEncoding encoding) => encoding switch
    {
        TemplateValueEncoding.Html => System.Net.WebUtility.HtmlEncode(value),
        TemplateValueEncoding.HtmlAndBraces => System.Net.WebUtility.HtmlEncode(value)
            .Replace("{", "&#123;", StringComparison.Ordinal)
            .Replace("}", "&#125;", StringComparison.Ordinal),
        TemplateValueEncoding.SingleLine => LineBreaks.Replace(value, " "),
        _ => value,
    };

    private static List<TemplateVariable> GetSystemVariables() =>
        [.. GetEntryVariables(), .. GetPeopleVariables(), .. GetLinkVariables(), .. GetScheduleVariables(), .. GetCallbackVariables()];

    private const string CallbackUrlVariable = "{{callback.url}}";
    private const string CallbackIdVariable = "{{callback.id}}";

    /// <summary>
    /// The listed variables that resolve only in a step that has <c>ResumeOn</c> callback: the request a
    /// Request step sends and the payload a Publish step sends, and not in a plain template. A Webhook step
    /// with it carries the same two values in a <c>callback</c> field of its body.
    /// </summary>
    internal static readonly IReadOnlyList<string> CallbackVariables = [CallbackUrlVariable, CallbackIdVariable];

    private static List<TemplateVariable> GetCallbackVariables() =>
    [
        new()
        {
            Name = CallbackUrlVariable,
            Description = "The one-time address the outside service posts to. Exists only in the body or a header of a request used by a Request step that has ResumeOn callback, and in the Payload of a Publish step that has it. A Webhook step that has it adds the address to its body as a callback field instead",
            Example = "https://cms.example.com/api/workflow-callbacks/default/{callback-id}",
            Type = "string"
        },
        new()
        {
            Name = CallbackIdVariable,
            Description = "The id inside that address. Exists only in the body or a header of a request used by a Request step that has ResumeOn callback, and in the Payload of a Publish step that has it. A Webhook step that has it adds the id to its body as a callback field instead",
            Example = "{callback-id}",
            Type = "string"
        },
    ];

    private static List<TemplateVariable> GetScheduleVariables() =>
    [
        new()
        {
            Name = "{{schedule.at}}",
            Description = "The due time the run is for. Schedule triggers only",
            Example = "2026-10-20T16:00:00Z",
            Type = "datetime"
        },
        new()
        {
            Name = "{{schedule.previousAt}}",
            Description = "The due time before it. Empty when the schedule had none. Schedule triggers only",
            Example = "2026-10-19T16:00:00Z",
            Type = "datetime"
        },
    ];

    private static List<TemplateVariable> GetEntryVariables()
    {
        return new List<TemplateVariable>
        {
            new()
            {
                Name = "{{id}}",
                Description = "Content unique identifier",
                Example = "3fa85f64-5717-4562-b3fc-2c963f66afa6",
                Type = "string"
            },
            new()
            {
                Name = "{{contentType}}",
                Description = "Content type name",
                Example = "PurchaseOrder",
                Type = "string"
            },
            new()
            {
                Name = "{{status}}",
                Description = "Content status",
                Example = "Published",
                Type = "string"
            },
            new()
            {
                Name = "{{createdAt}}",
                Description = "When the content was created",
                Example = "2024-12-16T10:00:00Z",
                Type = "datetime"
            },
            new()
            {
                Name = "{{updatedAt}}",
                Description = "When the content was last updated",
                Example = "2024-12-16T15:30:00Z",
                Type = "datetime"
            }
        };
    }

    private static List<TemplateVariable> GetPeopleVariables()
    {
        return new List<TemplateVariable>
        {
            new()
            {
                Name = "{{createdBy.name}}",
                Description = "Username of whoever created the content. Empty when no user did",
                Example = "maria",
                Type = "string"
            },
            new()
            {
                Name = "{{createdBy.email}}",
                Description = "Email address of whoever created the content. Empty when no user did",
                Example = "maria@example.com",
                Type = "string"
            },
            new()
            {
                Name = "{{transition.name}}",
                Description = "The transition that fired the workflow. Transition triggers only",
                Example = "Approve",
                Type = "string"
            },
            new()
            {
                Name = "{{transition.at}}",
                Description = "When the transition happened. Transition triggers only",
                Example = "2024-12-16T15:30:00Z",
                Type = "datetime"
            },
            new()
            {
                Name = "{{transition.by.name}}",
                Description = "Username of whoever made the transition. Transition triggers only",
                Example = "maria",
                Type = "string"
            },
            new()
            {
                Name = "{{transition.by.email}}",
                Description = "Email address of whoever made the transition. Transition triggers only",
                Example = "maria@example.com",
                Type = "string"
            }
        };
    }

    private static List<TemplateVariable> GetLinkVariables()
    {
        return new List<TemplateVariable>
        {
            new()
            {
                Name = "{{links.console}}",
                Description = "The entry in the console, from App:ConsoleUrl. Empty when that is not set",
                Example = "https://console.example.com/content/3fa85f64-5717-4562-b3fc-2c963f66afa6",
                Type = "string"
            },
            new()
            {
                Name = "{{links.edit}}",
                Description = "The same as links.console: the console's page for the entry, where it is edited",
                Example = "https://console.example.com/content/3fa85f64-5717-4562-b3fc-2c963f66afa6",
                Type = "string"
            },
            new()
            {
                Name = "{{links.entry}}",
                Description = "The entry in this API, from App:BaseUrl. Empty when that is not set",
                Example = "https://api.example.com/api/contents/3fa85f64-5717-4562-b3fc-2c963f66afa6",
                Type = "string"
            },
            new()
            {
                Name = "{{links.site}}",
                Description = "The Url of the site settings. Empty when there is none",
                Example = "https://example.com",
                Type = "string"
            },
            new()
            {
                Name = "{{links.public}}",
                Description = "The entry on the public site: the site's Url, else Feeds:SiteUrl, then the type's path. Empty unless delivery serves the entry at a slug",
                Example = "https://example.com/blog/hello-world",
                Type = "string"
            }
        };
    }

    private static List<TemplateVariable> GetFormats() =>
    [
        new()
        {
            Name = "{{createdAt | date \"MMM d, h:mm tt\"}}",
            Description = "A date in the site's time zone, in a .NET date format. A second argument names another zone, such as \"Asia/Manila\"",
            Example = "Dec 16, 6:00 PM",
            Type = "string"
        },
        new()
        {
            Name = "{{data.Field | money}}",
            Description = "A number with two decimals, after the site's currency code. An argument names another code, such as \"USD\"",
            Example = "PHP 1,250.00",
            Type = "string"
        },
        new()
        {
            Name = "{{data.Field | upper}}",
            Description = "The value in capitals",
            Example = "TEXT",
            Type = "string"
        },
        new()
        {
            Name = "{{data.Field | lower}}",
            Description = "The value in small letters",
            Example = "text",
            Type = "string"
        },
        new()
        {
            Name = "{{data.Field | json}}",
            Description = "The value as compact JSON: a list or object as JSON, text in quotes, a number as stored. For a parameter that takes JSON text, such as the Lines of a stock action",
            Example = "[{\"Sku\":\"A\",\"Qty\":2}]",
            Type = "string"
        },
        new()
        {
            Name = "{{duration createdAt updatedAt}}",
            Description = "The time between two dates, in hours and minutes",
            Example = "8 hours 30 minutes",
            Type = "string"
        },
        new()
        {
            Name = "{{hours createdAt updatedAt}}",
            Description = "The time between two dates, in hours to one decimal",
            Example = "8.5",
            Type = "number"
        },
        new()
        {
            Name = "{{links.site \"/approvals/\"}}",
            Description = "A page of the site: the Url of the site settings followed by the path, which starts with one /",
            Example = "https://example.com/approvals/",
            Type = "string"
        },
        new()
        {
            Name = "{{links.transition \"Approve\"}}",
            Description = "The entry in the console with the transition named ready to confirm. The approver signs in, and the transition's own permission decides",
            Example = "https://console.example.com/content/3fa85f64-5717-4562-b3fc-2c963f66afa6?transition=Approve",
            Type = "string"
        },
        new()
        {
            Name = "{{data.Reference.Field}}",
            Description = "A field of the entry a reference field points at, when the user who fired the workflow may read it. Empty when they may not",
            Example = "text",
            Type = "string"
        },
        new()
        {
            Name = "{{#each data.References}}{{data.Field}} {{/each}}",
            Description = $"The text between the markers once for each entry a reference field points at that the user who fired the workflow may read, at most {TemplateExpression.MaxLoopItems}",
            Example = "text text ",
            Type = "string"
        },
        new()
        {
            Name = "{{= round(data.Qty * data.Price, 2) | money}}",
            Description = "A calculation over the entry's fields, with an optional format after the bar. The result is text and is never read as a template again",
            Example = "PHP 1,250.00",
            Type = "string"
        },
        new()
        {
            Name = "{{#each lines}}{{row.Qty}} x {{row.Product.Name}} {{/each}}",
            Description = $"The text between the markers once for each row of a dataset the template names, such as datasets: {{ lines: \"invoice-lines\" }}. Rows are read as the user who fired the workflow. More than {TemplateExpression.MaxDatasetRows} rows fail the render",
            Example = "2 x Widget ",
            Type = "string"
        },
        new()
        {
            Name = "{{= sum(lines.Total) | money}}",
            Description = "A total over a dataset field. Also count, avg, min, max, first and last, and lookup(dataset, keyField, key, resultField)",
            Example = "PHP 1,250.00",
            Type = "string"
        },
    ];

    private List<TemplateVariable> ExtractDataFields(Content content)
    {
        var fields = new List<TemplateVariable>();

        foreach (var kvp in content.Data ?? [])
        {
            var value = kvp.Value;
            var type = "string";

            if (value != null)
            {
                if (int.TryParse(value.ToString(), out _) || decimal.TryParse(value.ToString(), out _))
                {
                    type = "number";
                }
                else if (bool.TryParse(value.ToString(), out _))
                {
                    type = "boolean";
                }
                else if (DateTime.TryParse(value.ToString(), out _))
                {
                    type = "datetime";
                }
            }

            fields.Add(new TemplateVariable
            {
                Name = $"{{{{data.{kvp.Key}}}}}",
                Description = $"Content data field: {kvp.Key}",
                // A placeholder, not the stored value. Someone writing a workflow template needs
                // the field's name and type; the real contents of a record they may not be allowed
                // to read are not part of that. This path applies no sensitivity masking, so
                // echoing the value here handed a field marked Sensitive or Hidden straight back
                // in plaintext.
                Example = PlaceholderFor(type),
                Type = type
            });
        }

        return fields;
    }

    private static string PlaceholderFor(string type) => type switch
    {
        "number" => "123",
        "boolean" => "true",
        "datetime" => "2024-12-16T10:00:00Z",
        _ => "text",
    };
}
