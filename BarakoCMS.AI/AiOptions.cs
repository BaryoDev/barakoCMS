namespace BarakoCMS.AI;

/// <summary>
/// Configuration for the AI module, bound from the "Ai" section. Off by default, so the module ships
/// inert. Points at an OpenAI-compatible/Ollama embeddings endpoint, self-hosted by default. Completion
/// calls also go there unless a hosted provider and its key are set, which sends them to that provider.
/// </summary>
public sealed class AiOptions
{
    public const string SectionName = "Ai";

    public bool Enabled { get; set; }

    /// <summary>Base URL of the embedding server, e.g. http://ollama:11434 (Ollama).</summary>
    public string EmbeddingBaseUrl { get; set; } = "http://localhost:11434";

    /// <summary>Embedding model name, e.g. nomic-embed-text.</summary>
    public string EmbeddingModel { get; set; } = "nomic-embed-text";

    public const int DefaultEmbeddingDimensions = 768;

    /// <summary>The most dimensions an HNSW index holds for the pgvector <c>vector</c> type. It stays the limit so an index can be added later without a new table.</summary>
    public const int MaxEmbeddingDimensions = 2000;

    /// <summary>
    /// Length of the vectors the embedding model returns, 768 for the default model. When the database has
    /// pgvector, search ranks in a table made for this length, so it has to match the model. Set for the whole
    /// host, 1 to 2000. Changing it starts an empty table for the new length and leaves the old one as it is.
    /// </summary>
    public int EmbeddingDimensions { get; set; } = DefaultEmbeddingDimensions;

    public const int DefaultSemanticSearchScanLimit = 1000;

    /// <summary>
    /// Most embeddings the in-application ranking reads for a type. That path runs on a host without pgvector
    /// 0.8.0 or later, before the vectors table is ready, and for a query vector of another length than
    /// <see cref="EmbeddingDimensions"/>. When a type holds more, it ranks only this many and the response sets
    /// <c>truncated</c>, since a better match may sit outside them.
    /// With pgvector the database ranks every entry of the tenant and type, whatever this is set to, and the cost
    /// of a search grows with how many there are; <see cref="SemanticSearchTimeoutSeconds"/> and the concurrency
    /// settings below can bound that. On either path this still caps how many entries a
    /// <c>filter[...]</c> may match.
    /// The default is twice the 500 entries one index run writes, so a type indexed that way is still
    /// searched whole, and at 768 dimensions a full in-application scan stays near 8 MB.
    /// </summary>
    public int SemanticSearchScanLimit { get; set; } = DefaultSemanticSearchScanLimit;

    public const string SemanticSearchRateLimitPolicy = "ai-semantic-search";

    /// <summary>Semantic searches allowed per client IP in <see cref="SemanticSearchWindowSeconds"/>.</summary>
    public int SemanticSearchPermitLimit { get; set; } = 60;

    public int SemanticSearchWindowSeconds { get; set; } = 60;

    /// <summary>
    /// The most seconds the database reads of one semantic search may take each, 1 to 300. Not set by default: the
    /// reads then run with the command timeout the connection string gives, 30 seconds unless it says otherwise.
    /// </summary>
    /// <remarks>
    /// It is the command timeout of the one session a search opens for the reads that follow its embedding call (the
    /// filter id read, the ranking and the check for a stale index), and of nothing else. A read that reaches the
    /// command timeout, this or the connection string's, is cancelled in the database and the search answers 503.
    /// </remarks>
    public int? SemanticSearchTimeoutSeconds { get; set; }

    public const int MaxSemanticSearchTimeoutSeconds = 300;

    public const int DefaultSemanticSearchMaxConcurrentPerTenant = 0;

    public const int DefaultSemanticSearchMaxConcurrent = 0;

    public const int DefaultSemanticSearchQueueSeconds = 2;

    public const int MaxSemanticSearchQueueSeconds = 30;

    /// <summary>
    /// Most searches of one tenant that may read the database at once after their embedding call, 0 for no limit,
    /// which is the default. Counted per host process. A number above <see cref="SemanticSearchMaxConcurrent"/> acts
    /// as that number.
    /// </summary>
    public int SemanticSearchMaxConcurrentPerTenant { get; set; } = DefaultSemanticSearchMaxConcurrentPerTenant;

    /// <summary>
    /// The same for every tenant together, per host process, 0 for no limit, which is the default. A deployment
    /// draws on a database pool of 100 connections unless its connection string says otherwise, and every other
    /// request shares it.
    /// </summary>
    public int SemanticSearchMaxConcurrent { get; set; } = DefaultSemanticSearchMaxConcurrent;

    /// <summary>
    /// Seconds a search waits for a place when one of the two numbers above is reached, 0 to 30. 0 refuses at once.
    /// The queue holds four times the number of places, oldest first, and a full queue refuses at once.
    /// </summary>
    public int SemanticSearchQueueSeconds { get; set; } = DefaultSemanticSearchQueueSeconds;

    public bool IsConfigured => Enabled && !string.IsNullOrWhiteSpace(EmbeddingBaseUrl);

    /// <summary>The completion client's settings, bound from <c>Modules:AI:Completion</c>.</summary>
    public CompletionOptions Completion { get; set; } = new();
}

/// <summary>
/// Settings for <see cref="ICompletionClient"/>. Off by default. The provider is Ollama, on
/// <see cref="AiOptions.EmbeddingBaseUrl"/>, unless <see cref="Provider"/> names OpenAI or Anthropic and that
/// provider's key is set. A hosted provider with no key makes no call. The keys are never logged or returned.
/// </summary>
public sealed class CompletionOptions
{
    public bool Enabled { get; set; }

    /// <summary>Ollama (default), OpenAI or Anthropic.</summary>
    public string Provider { get; set; } = CompletionProviders.Ollama;

    public string OllamaModel { get; set; } = "llama3.2";

    /// <summary>Secret. Setting it and choosing OpenAI as the provider sends the request text to api.openai.com.</summary>
    public string? OpenAIKey { get; set; }

    public string OpenAIModel { get; set; } = "gpt-4o-mini";

    /// <summary>Secret. Setting it and choosing Anthropic as the provider sends the request text to api.anthropic.com.</summary>
    public string? AnthropicKey { get; set; }

    public string AnthropicModel { get; set; } = "claude-sonnet-5-5";

    public const int DefaultTimeoutSeconds = 30;
    public const int MaxTimeoutSeconds = 600;
    public const int DefaultMaxInputChars = 20_000;
    public const int DefaultMaxOutputChars = 8_000;

    /// <summary>Seconds a call may take before it fails with <see cref="CompletionFailure.TimedOut"/>.</summary>
    public int TimeoutSeconds { get; set; } = DefaultTimeoutSeconds;

    /// <summary>Most characters in the system and data blocks together.</summary>
    public int MaxInputChars { get; set; } = DefaultMaxInputChars;

    /// <summary>Most characters a caller may ask back.</summary>
    public int MaxOutputChars { get; set; } = DefaultMaxOutputChars;
}
