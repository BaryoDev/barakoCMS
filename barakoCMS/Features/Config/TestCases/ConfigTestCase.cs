using System.Text.Json;
using System.Text.Json.Serialization;

namespace barakoCMS.Features.Config.TestCases;

/// <summary>
/// One stored test case of a tenant: a check that a configured system does what it should, kept as
/// configuration. Nothing here runs a case.
/// </summary>
/// <remarks>
/// The key is the case's identity across deployments and is unique per tenant. The store keeps the
/// row per tenant, so it has no tenant member of its own.
/// </remarks>
internal sealed class ConfigTestCase
{
    public Guid Id { get; set; }

    public string Key { get; set; } = string.Empty;

    public TestCaseBody Body { get; set; } = new();

    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// A case as its document in the <c>tests</c> section. A case acts as the system actor, so it has no
/// field that names a user.
/// </summary>
internal sealed class TestCaseBody
{
    public string? Description { get; set; }

    public TestCaseGiven? Given { get; set; }

    public TestCaseWhen? When { get; set; }

    public TestCaseExpect? Expect { get; set; }
}

/// <summary>What exists before the event: entries, and the canned answers of requests.</summary>
internal sealed class TestCaseGiven
{
    public List<TestCaseEntry?>? Entries { get; set; }

    /// <summary>The answer a request gets in the case, by the request's slug.</summary>
    public Dictionary<string, TestCaseResponse?>? Responses { get; set; }
}

internal sealed class TestCaseEntry
{
    /// <summary>The name later parts of the case use for this entry. Unique in the case.</summary>
    public string? Ref { get; set; }

    public string? Type { get; set; }

    /// <summary>A lifecycle state of the type.</summary>
    public string? State { get; set; }

    /// <summary>A content status, such as <c>Published</c>.</summary>
    public string? Status { get; set; }

    public Dictionary<string, object>? Data { get; set; }
}

internal sealed class TestCaseResponse
{
    public int? Status { get; set; }

    public string? Body { get; set; }
}

/// <summary>The one event of the case.</summary>
internal sealed class TestCaseWhen
{
    public string? Event { get; set; }

    /// <summary>The ref of the entry the event is about. A ref nothing gives is a new entry, and needs <see cref="Type"/>.</summary>
    public string? Entry { get; set; }

    public string? Type { get; set; }

    public Dictionary<string, object>? Data { get; set; }

    /// <summary>The name of the transition a <c>transition</c> event makes on <see cref="Entry"/>, as the type declares it.</summary>
    public string? Transition { get; set; }

    /// <summary>The moment a <c>schedule</c> event sweeps as: a full date and time with a zone, such as <c>2026-12-09T10:00:00Z</c>, from 2000 to 2100.</summary>
    public string? Now { get; set; }

    /// <summary>
    /// The fields of an event a module added. A built-in event has none, and a field it does not know is refused as any
    /// other unknown field is.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>What must be true afterwards. Every kind is optional.</summary>
internal sealed class TestCaseExpect
{
    public List<ExpectedEmail?>? Emails { get; set; }

    public List<ExpectedSms?>? Sms { get; set; }

    public List<ExpectedRequest?>? Requests { get; set; }

    public List<ExpectedEntry?>? Entries { get; set; }

    public List<ExpectedRun?>? Runs { get; set; }

    /// <summary>What saved queries return once the event and the workflows it started have ended.</summary>
    public List<ExpectedQuery?>? Queries { get; set; }

    /// <summary>Entries a workflow made, besides the ones the case gives and saves.</summary>
    public List<ExpectedCreated?>? Created { get; set; }

    /// <summary>Messages a Publish step stored in the outbox, which is never sent from a test.</summary>
    public List<ExpectedPublished?>? Published { get; set; }

    /// <summary>Static builds a BuildHook step left pending, which is never fired from a test.</summary>
    public List<ExpectedBuild?>? Builds { get; set; }

    /// <summary>Kinds of outbound message that must not have been sent at all.</summary>
    public List<string?>? None { get; set; }

    /// <summary>
    /// Module actions the case lets be skipped when cases run.
    /// </summary>
    public List<string?>? Skipped { get; set; }

    /// <summary>
    /// The kinds of expected outcome modules added, by key. A key no module added is refused as any other unknown field
    /// is, when the case is planned.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

internal sealed class ExpectedEmail
{
    public string? To { get; set; }

    public string? Subject { get; set; }

    public string? BodyContains { get; set; }
}

internal sealed class ExpectedSms
{
    public string? To { get; set; }

    public string? BodyContains { get; set; }
}

internal sealed class ExpectedRequest
{
    /// <summary>The slug of the request definition.</summary>
    public string? Request { get; set; }

    public string? Method { get; set; }

    public string? BodyContains { get; set; }
}

internal sealed class ExpectedEntry
{
    public string? Ref { get; set; }

    public string? State { get; set; }

    public string? Status { get; set; }
}

internal sealed class ExpectedRun
{
    public string? Workflow { get; set; }

    public string? Status { get; set; }
}

internal sealed class ExpectedQuery
{
    /// <summary>The slug of the saved query.</summary>
    public string? Query { get; set; }

    /// <summary>How many rows the query returns in the scratch tenant.</summary>
    public int? Rows { get; set; }
}

internal sealed class ExpectedCreated
{
    /// <summary>The content type of the entry.</summary>
    public string? Type { get; set; }

    /// <summary>Fields the entry holds. Each given field has to equal what the entry has, as text, or as a number when both are numbers.</summary>
    public Dictionary<string, object>? Data { get; set; }
}

internal sealed class ExpectedPublished
{
    public string? Topic { get; set; }

    public string? MessageType { get; set; }

    public string? BodyContains { get; set; }
}

internal sealed class ExpectedBuild
{
    /// <summary>The preset the BuildHook step names: netlify, vercel, cloudflare-pages or github-dispatch.</summary>
    public string? Preset { get; set; }

    /// <summary>A plain substring of the hook's address.</summary>
    public string? UrlContains { get; set; }
}
