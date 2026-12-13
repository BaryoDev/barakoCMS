using System.Text.Json;
using System.Text.Json.Serialization;
using barakoCMS.Features.Config.TestCases;
using FastEndpoints;
using FluentValidation;

namespace barakoCMS.Features.Config.Test;

internal sealed class Request
{
    /// <summary>A configuration document, as <c>GET /api/config/export</c> returns one. It may carry a <c>tests</c> section.</summary>
    public JsonElement Document { get; set; }

    /// <summary>The keys of the cases to run. Left out, every case the document and the tenant hold runs.</summary>
    public List<string>? Only { get; set; }
}

internal sealed class Validator : Validator<Request>
{
    public Validator()
    {
        RuleFor(r => r.Document.ValueKind).Equal(JsonValueKind.Object)
            .WithName("document")
            .WithMessage("document must be a configuration document, a JSON object.");

        RuleFor(r => r.Only).Must(only => only is null || only.Count <= ConfigTestRouteOptions.CeilingMaxCasesPerRun)
            .WithName("only")
            .WithMessage($"only names at most {ConfigTestRouteOptions.CeilingMaxCasesPerRun} cases.");

        RuleForEach(r => r.Only).Must(TestCaseRules.IsKey)
            .WithName("only")
            .WithMessage("each name in only is a case key: lowercase letters, digits and hyphens, from a letter or digit.");
    }
}

/// <summary>What a configuration test answers. Every list is bounded, and no text in it is stored.</summary>
internal sealed class Response
{
    /// <summary>True when at least the document applied and every case ran and passed.</summary>
    public bool Passed { get; set; }

    /// <summary>Cases that ran, passed or failed.</summary>
    public int Ran { get; set; }

    public int Failed { get; set; }

    /// <summary>Cases that did not run: the run's time ran out first, the run was stopped, or a workflow the case fired needs a request definition or an email template the test tenant lacks.</summary>
    public int NotRun { get; set; }

    public long DurationMs { get; set; }

    /// <summary>Why nothing ran: the document or a case is refused, or an <c>only</c> name has no case.</summary>
    public List<string> Errors { get; set; } = [];

    /// <summary>Errors beyond the first 20, which are not listed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int ErrorsOmitted { get; set; }

    /// <summary>What this caller may not do that the run needs.</summary>
    public List<string> Refusals { get; set; } = [];

    /// <summary>What a test run does not copy or apply, and how it ended.</summary>
    public List<string> Notes { get; set; } = [];

    public List<CaseResult> Cases { get; set; } = [];
}

internal sealed class CaseResult
{
    public string Key { get; set; } = string.Empty;

    public bool Passed { get; set; }

    /// <summary>True when the case did not run. <see cref="Reason"/> says why.</summary>
    public bool NotRun { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; set; }

    public long DurationMs { get; set; }

    /// <summary>True when the drain stopped at the cap on attempts, or the capture dropped or cut something.</summary>
    public bool Truncated { get; set; }

    public List<CaseFailure> Failures { get; set; } = [];

    public CapturedResult Captured { get; set; } = new();

    public List<RunResult> Runs { get; set; } = [];

    /// <summary>Runs beyond the first 50, which are not listed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int RunsOmitted { get; set; }
}

/// <summary>One difference between what a case expected and what happened.</summary>
/// <param name="Expect">The path of the expectation, such as <c>emails[0].subject</c>.</param>
/// <param name="Expected">What the case expected.</param>
/// <param name="Actual">What happened.</param>
internal sealed record CaseFailure(string Expect, string? Expected, string? Actual);

/// <summary>What the run would have sent, as the capture kept it. Credentials are masked and long text is cut.</summary>
internal sealed class CapturedResult
{
    public List<CapturedEmail> Emails { get; set; } = [];

    public List<CapturedSms> Sms { get; set; } = [];

    public List<Dictionary<string, string?>> Requests { get; set; } = [];

    /// <summary>Entries a workflow made, besides the ones the case gave and saved.</summary>
    public List<CapturedCreated> Created { get; set; } = [];

    /// <summary>Messages a Publish step stored in the outbox. None is sent.</summary>
    public List<CapturedPublished> Published { get; set; } = [];

    /// <summary>Builds a BuildHook step left pending. None is fired.</summary>
    public List<CapturedBuild> Builds { get; set; } = [];

    /// <summary>The rows each saved query the case names returned in the test tenant.</summary>
    public List<CapturedQuery> Queries { get; set; } = [];

    /// <summary>Items beyond the first 20 of each list, which are not listed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Omitted { get; set; }
}

internal sealed record CapturedEmail(string? To, string? Subject, string? Body, string? Attachments);

internal sealed record CapturedSms(string? To, string? Message);

internal sealed record CapturedCreated(string? Type, Dictionary<string, string?> Data);

internal sealed record CapturedPublished(string? Topic, string? MessageType, string? Body);

/// <param name="Preset">The preset the step names.</param>
/// <param name="Host">The host of the hook's address. The rest of an address can be its secret, so it is not returned.</param>
internal sealed record CapturedBuild(string? Preset, string? Host);

/// <param name="Query">The saved query's slug.</param>
/// <param name="Rows">How many rows it returned.</param>
/// <param name="Refusal">Why it did not run, when it did not.</param>
internal sealed record CapturedQuery(
    string Query, int Rows, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Refusal);

/// <param name="Workflow">The workflow's name.</param>
/// <param name="Status">How the run ended.</param>
/// <param name="Actions">The first 20 steps of the run.</param>
/// <param name="StepsOmitted">Steps beyond the first 20, which are not listed.</param>
internal sealed record RunResult(
    string Workflow, string Status, List<StepResult> Actions,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int StepsOmitted = 0);

/// <param name="Type">The action's type.</param>
/// <param name="Status">How the step ended.</param>
/// <param name="SkippedInTest">True when the step was not run because its action does not say it is safe in a test.</param>
/// <param name="Note">The reason a step failed or was skipped, cleaned and cut.</param>
internal sealed record StepResult(string Type, string Status, bool SkippedInTest, string? Note);
