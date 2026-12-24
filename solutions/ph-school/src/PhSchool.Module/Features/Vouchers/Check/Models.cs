using FastEndpoints;
using FluentValidation;
using PhSchool.Module.Vouchers;
using PhSchool.Rules.Vouchers;

namespace PhSchool.Module.Features.Vouchers.Check;

internal sealed class Request
{
    /// <summary>The calendar year the school year starts in.</summary>
    [QueryParam]
    public int SchoolYear { get; set; }

    /// <summary>The day unpaid bills are aged to. Today in the Philippines when not given.</summary>
    [QueryParam]
    public DateOnly? AsOf { get; set; }
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator() => RuleFor(r => r.SchoolYear).InclusiveBetween(1900, 2200);
}

/// <summary>The findings, worst first. No error means something only beside <c>Checked</c>, which says how much there was to check.</summary>
internal sealed record Response(string SchoolYear, DateOnly AsOf, WhatWasChecked Checked, int Errors, int Warnings, int Notes, IReadOnlyList<Finding> Findings)
{
    public static Response From(VoucherRecords records, WhatWasChecked read, IReadOnlyList<VoucherFinding> findings, RecordLabels labels) => new(
        records.SchoolYear.ToString(),
        records.AsOf!.Value,
        read,
        findings.Count(f => f.Severity == FindingSeverity.Error),
        findings.Count(f => f.Severity == FindingSeverity.Warning),
        findings.Count(f => f.Severity == FindingSeverity.Info),
        [.. findings.Select(f => Finding.From(f, labels))]);
}

/// <remarks><c>Records</c>: The entries to open. A programme goes by its code and every other record by its entry id.</remarks>
internal sealed record Finding(
    string Code, string Severity, string Problem, string Evidence, string Action, IReadOnlyList<FoundIn> Records, RuleReference? Rule)
{
    public static Finding From(VoucherFinding f, RecordLabels labels) => new(
        f.Code, f.Severity.ToString(), labels.InWords(f.Problem), labels.InWords(f.Evidence), labels.InWords(f.Action),
        [.. f.Records.Select(r => new FoundIn(r.Kind.ToString(), r.Id, labels.Of(r)))], RuleReference.From(f.Rule));
}

/// <param name="Label">What to call it on a screen. Null when it is not here, or when all there is to say is a name the caller may not read.</param>
internal sealed record FoundIn(string Kind, string Id, string? Label);
