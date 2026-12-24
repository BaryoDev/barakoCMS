using FastEndpoints;
using FluentValidation;

namespace PhSchool.Module.Features;

internal sealed class ClearRequest
{
    public Guid Id { get; set; }

    /// <summary>Why it is taken back. It is kept with who did it and when.</summary>
    public string Reason { get; set; } = string.Empty;
}

internal sealed class ClearRequestValidator : Validator<ClearRequest>
{
    public ClearRequestValidator()
    {
        RuleFor(r => r.Id).NotEmpty();
        RuleFor(r => r.Reason).NotEmpty().MaximumLength(500);
    }
}

/// <summary>What was taken back. The value it had stays in the entry and in its history.</summary>
internal sealed record ClearedResponse(Guid Id, string Reason, Guid By, string At);
