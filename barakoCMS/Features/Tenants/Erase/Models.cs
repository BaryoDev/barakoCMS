using FastEndpoints;
using FluentValidation;

namespace barakoCMS.Features.Tenants.Erase;

internal sealed class Request
{
    /// <summary>The handle of the tenant to erase.</summary>
    public string Handle { get; set; } = string.Empty;

    /// <summary>The handle again, typed by the caller, so a wrong route is not enough to erase a tenant.</summary>
    public string Confirm { get; set; } = string.Empty;
}

internal sealed class Response
{
    public string Handle { get; init; } = string.Empty;

    /// <summary>True when every row and the tenant itself are gone. False means call again.</summary>
    public bool Complete { get; init; }

    /// <summary>Rows removed so far, across every call, by table. Counts only.</summary>
    public Dictionary<string, long> Deleted { get; init; } = new();

    public long Total { get; init; }

    /// <summary>On an incomplete call, the tables that still hold rows or were not reached.</summary>
    public List<string> Remaining { get; init; } = new();
}

internal sealed class Validator : Validator<Request>
{
    public Validator()
    {
        RuleFor(r => r.Handle).NotEmpty().WithMessage("A tenant handle is needed.");
        RuleFor(r => r.Confirm)
            .Must((r, confirm) => string.Equals(confirm, r.Handle?.Trim().ToLowerInvariant(), StringComparison.Ordinal))
            .WithMessage("confirm has to repeat the tenant handle exactly, in lower case, so a tenant is not erased by a wrong route.");
    }
}
