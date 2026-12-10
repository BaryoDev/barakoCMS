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

    /// <summary>True when every row is gone and only the tenant's tombstone is left. False means call again.</summary>
    public bool Complete { get; init; }

    /// <summary>Rows removed so far, across every call, by table. Counts only.</summary>
    public Dictionary<string, long> Deleted { get; init; } = new();

    public long Total { get; init; }

    /// <summary>On an incomplete call, the tables that still hold rows or were not reached.</summary>
    public List<string> Remaining { get; init; } = new();

    /// <summary>Ids of files whose bytes could not be removed. Their records stay and the next call tries them again.</summary>
    public List<Guid> FailedFiles { get; init; } = new();

    /// <summary>
    /// People whose only membership was this tenant. The erase leaves their user row (email, password hash)
    /// where it is, so this is how many people it did not remove. Null before they were counted.
    /// </summary>
    public long? PeopleKept { get; init; }

    /// <summary>What did not stop the erase and an operator should know, such as a CDN purge that failed.</summary>
    public List<string> Warnings { get; init; } = new();
}

internal sealed class Validator : Validator<Request>
{
    public Validator()
    {
        RuleFor(r => r.Handle).NotEmpty().WithMessage("A tenant handle is needed.");
        // Against the route value as it came, so a padded or upper case route is refused and not tidied into a match.
        RuleFor(r => r.Confirm)
            .Must((r, confirm) => string.Equals(confirm, r.Handle, StringComparison.Ordinal))
            .WithMessage("confirm has to repeat the tenant handle exactly as it is in the route, so a tenant is not erased by a wrong route.");
        RuleFor(r => r.Handle)
            .Must(h => string.Equals(h, h?.Trim().ToLowerInvariant(), StringComparison.Ordinal))
            .WithMessage("The handle in the route has to be in lower case with no spaces around it.");
    }
}
