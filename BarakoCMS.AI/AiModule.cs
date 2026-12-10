using barakoCMS.Models;
using barakoCMS.Modules;
using Marten;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BarakoCMS.AI;

/// <summary>
/// Adds semantic (vector) search over published content. Register with:
/// <code>services.AddBarakoCMS(config, m =&gt; m.Add(new AiModule()));</code>
/// It binds its own "Modules:AI" section, registers a typed embedding client, and stores one vector per published
/// entry (multi-tenanted). Endpoints: POST /api/ai/index/{type} (admin) to (re)build the first 500 entries of
/// a type's index, POST /api/ai/reindex (admin) to rebuild all of a type or of the tenant in the background,
/// GET /api/ai/reindex/{id} and GET /api/ai/index/{type} to read what that did and what is indexed,
/// and GET /api/public/{type}/semantic?q=… (anonymous) to search it. Off until "Modules:AI:Enabled" is true.
/// </summary>
public sealed class AiModule : IBarakoModule
{
    public string Name => "AI";

    /// <remarks>Declared so a tenant's values can be stored and shown. The AI services do not read them yet.</remarks>
    public IReadOnlyList<ModuleSettingsSection> SettingsSections { get; } =
    [
        new("AI", "Embedding model used for a tenant's semantic search",
        [
            new ModuleSettingsKey("EmbeddingModel", "Embedding model the tenant's search uses", "Model", HostDefaultKey: "Modules:AI:EmbeddingModel"),
            new ModuleSettingsKey("EmbeddingBaseUrl", "Base URL of the embedding service", "Model", HostDefaultKey: "Modules:AI:EmbeddingBaseUrl", Kind: ModuleSettingsKind.Url),
            new ModuleSettingsKey("Enabled", "Turns the AI module on, set for the whole host", "Model", TenantOverridable: false, HostDefaultKey: "Modules:AI:Enabled"),
        ]),
    ];

    public string? PackageId => "BarakoCMS.AI";

    public string? PackageVersion => ModuleMetadata.VersionOf(GetType());

    public string? Category => ModuleCategory.Insight;

    public string? Description => "Semantic search over published content";

    public string? Glyph => "sparkles";

    public int HttpContractVersion => 4;

    /// <summary>Settings used to live at the root "Ai" section. See IBarakoModule.</summary>
    public string? LegacyConfigurationSection => AiOptions.SectionName;

    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        // `configuration` is already this module's own section (Modules:AI), so bind it whole
        // rather than reaching for a root-level key.
        services.AddOptions<AiOptions>()
            .Bind(configuration)
            .Validate(o => o.SemanticSearchPermitLimit >= 1 && o.SemanticSearchWindowSeconds >= 1,
                "Modules:AI semantic search rate limit values must be at least 1.")
            .Validate(o => o.SemanticSearchTimeoutSeconds is null or (>= 1 and <= AiOptions.MaxSemanticSearchTimeoutSeconds),
                $"Modules:AI:SemanticSearchTimeoutSeconds must be 1 to {AiOptions.MaxSemanticSearchTimeoutSeconds}.")
            .Validate(o => o.SemanticSearchMaxConcurrentPerTenant >= 0 && o.SemanticSearchMaxConcurrent >= 0,
                "Modules:AI semantic search concurrency values must be 0 or more.")
            .Validate(o => o.SemanticSearchQueueSeconds is >= 0 and <= AiOptions.MaxSemanticSearchQueueSeconds,
                $"Modules:AI:SemanticSearchQueueSeconds must be 0 to {AiOptions.MaxSemanticSearchQueueSeconds}.")
            .Validate(o => o.EmbeddingDimensions is >= 1 and <= AiOptions.MaxEmbeddingDimensions,
                $"Modules:AI:EmbeddingDimensions must be 1 to {AiOptions.MaxEmbeddingDimensions}.")
            .Validate(o => o.Completion.TimeoutSeconds >= 1 && o.Completion.MaxInputChars >= 1 && o.Completion.MaxOutputChars >= 1,
                "Modules:AI:Completion timeout and size caps must be at least 1.")
            .Validate(o => o.Completion.TimeoutSeconds <= CompletionOptions.MaxTimeoutSeconds,
                $"Modules:AI:Completion:TimeoutSeconds must be at most {CompletionOptions.MaxTimeoutSeconds}.")
            .Validate(o => IsHeaderSafe(o.Completion.OpenAIKey) && IsHeaderSafe(o.Completion.AnthropicKey),
                "Modules:AI:Completion keys must not contain control characters.")
            .ValidateOnStart();

        services.AddOptions<RateLimiterOptions>().Configure<IConfiguration, IOptions<AiOptions>>((options, root, ai) =>
        {
            var rendererKeyHash = barakoCMS.Infrastructure.Security.RateLimitSetup.RendererKeyHashOf(root);
            var window = new barakoCMS.Infrastructure.Security.RateLimitWindow(
                ai.Value.SemanticSearchPermitLimit, ai.Value.SemanticSearchWindowSeconds, 0);
            options.AddPolicy(AiOptions.SemanticSearchRateLimitPolicy, context =>
                barakoCMS.Infrastructure.Security.RateLimitSetup.RendererAwarePartition(
                    context, AiOptions.SemanticSearchRateLimitPolicy, window, rendererKeyHash));
        });
        // The start step runs in the background once the host is up, and only when the module is on.
        services.AddSingleton<VectorSearch>();
        services.AddSingleton<SemanticRankingGate>();
        services.AddSingleton<VectorStartup>();
        services.AddHostedService<VectorStartService>();
        services.AddHttpClient<IEmbeddingClient, OllamaEmbeddingClient>(OllamaEmbeddingClient.Configure);
        // Nothing calls this yet. It is an extension point, off until Modules:AI:Completion:Enabled is true.
        services.AddHttpClient<ICompletionClient, CompletionClient>(c => c.MaxResponseContentBufferSize = 1_000_000);
    }

    private static bool IsHeaderSafe(string? key) => key is null || !key.Any(char.IsControl);

    public void ConfigureSchema(IModuleSchema schema)
    {
        schema.For<ContentEmbedding>()
            .DocumentAlias("content_embeddings")
            .Index(x => x.ContentType);

        // One row per reindex, read by its own id and by its state, so no index beyond the key.
        schema.For<ReindexJob>()
            .DocumentAlias("ai_reindex_jobs")
            .MultiTenanted();

        schema.TenantExport<ContentEmbedding>(TenantExportMode.Exclude,
            "vectors computed from the content. They are rebuilt on the target and are large");
        schema.TenantExport<ReindexJob>(TenantExportMode.Exclude,
            "a record of one indexing run over derived data. Indexing again on the target makes a new one");
    }

    /// <summary>
    /// Gives this module's capabilities to the roles that already reached its endpoints.
    /// </summary>
    /// <remarks>
    /// Core cannot do this: <c>SystemCapabilities.DefaultsFor</c> does not know this module exists.
    /// Without it the endpoints would be reachable only through the legacy role-name fallback, and
    /// turning that off, which is the point of issue #443, would take the module away from every
    /// Admin. Additive and idempotent, and it skips a role the host never seeded.
    /// </remarks>
    public async Task SeedAsync(IModuleSeedContext context, CancellationToken ct)
    {
        await AiCapabilities.Defaults.GrantAsync(context, ct);

        var logger = context.Services.GetService<ILogger<AiModule>>();
        var session = context.Services.GetService<IQuerySession>();
        if (logger is not null && session is not null)
        {
            await VectorExtensionCheck.RunAsync(session, logger, ct);
        }
    }
}

/// <summary>
/// Shared rules for turning a content entry into embeddable text and a safe title — using only fields
/// the content type marks Public, so a Sensitive field is never embedded or returned.
/// </summary>
internal static class PublicText
{
    public static HashSet<string> PublicFieldNames(ContentTypeDefinition def) =>
        def.Fields.Where(f => f.Sensitivity == SensitivityLevel.Public && !barakoCMS.Core.Validation.PublicFields.IsOwnerHidden(f))
            .Select(f => f.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The core delivery rule: a field of type slug, else a Public text field named slug, and in
    /// either case only when the type marks it Public. Null otherwise, so nothing is returned as a
    /// slug that the type does not serve.
    /// </summary>
    /// <remarks>
    /// The same answer as <c>IPublicContentProjector.SlugField</c>, which
    /// <c>AiSemanticTests.The_module_slug_rule_agrees_with_the_core_delivery_rule</c> holds it to.
    /// Kept as a copy because the callers here are static and run without a scope.
    /// </remarks>
    public static string? SlugField(ContentTypeDefinition def)
    {
        var field = def.Fields.FirstOrDefault(f => string.Equals(f.Type, "slug", StringComparison.OrdinalIgnoreCase))
            ?? def.Fields.FirstOrDefault(f =>
                string.Equals(f.Name, "slug", StringComparison.OrdinalIgnoreCase)
                && (string.Equals(f.Type, "string", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(f.Type, "text", StringComparison.OrdinalIgnoreCase))
                && f.Sensitivity == SensitivityLevel.Public
                && !barakoCMS.Core.Validation.PublicFields.IsOwnerHidden(f));
        return field is { Sensitivity: SensitivityLevel.Public } ? field.Name : null;
    }

    public static string? SlugValue(Content c, ContentTypeDefinition def)
    {
        var sf = SlugField(def);
        return sf is not null && c.Data.TryGetValue(sf, out var v) ? v?.ToString() : null;
    }

    /// <summary>Concatenate the entry's public field values (minus the slug) for embedding.</summary>
    public static string ToEmbeddableText(Content c, ContentTypeDefinition def)
    {
        var names = PublicFieldNames(def);
        var slug = SlugField(def);
        var parts = c.Data
            .Where(kv => names.Contains(kv.Key) && !string.Equals(kv.Key, slug, StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv.Value?.ToString())
            .Where(s => !string.IsNullOrWhiteSpace(s));
        return string.Join("\n", parts!);
    }

    /// <summary>A display title from a public "Title"/"Name" field, else the slug, else empty.</summary>
    public static string TitleOf(Content c, ContentTypeDefinition def)
    {
        var names = PublicFieldNames(def);
        foreach (var key in new[] { "Title", "Name" })
        {
            if (names.Contains(key) && c.Data.TryGetValue(key, out var v) && v is not null)
            {
                var text = v.ToString();
                if (!string.IsNullOrWhiteSpace(text)) return text!;
            }
        }
        return SlugValue(c, def) ?? string.Empty;
    }
}
