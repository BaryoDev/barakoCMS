namespace barakoCMS.Features.Tenants.Imports.Check;

internal sealed class Request
{
    /// <summary>The handle the archive would be imported into. Taken from the route.</summary>
    public string Handle { get; set; } = string.Empty;

    /// <summary>The bare name of an archive in <c>Tenants:Import:Directory</c>.</summary>
    public string File { get; set; } = string.Empty;

    /// <summary>Plan the members of the archive as imported. Off by default, so they are listed and skipped.</summary>
    public bool? ImportMembers { get; set; }
}

/// <summary>
/// What an import of the archive would do on this host. Every text from the archive is cleaned and cut, and a
/// refusal is a fixed sentence, never a line of the file.
/// </summary>
internal sealed class Response
{
    public string Format { get; set; } = string.Empty;
    public int FormatVersion { get; set; }
    public string ArchiveCoreVersion { get; set; } = string.Empty;
    public string HostCoreVersion { get; set; } = string.Empty;
    public PlanTenant Tenant { get; set; } = new();

    /// <summary>False when the tenant was Active while it was exported, so rows may have changed during the run. A warning, not a refusal.</summary>
    public bool Consistent { get; set; }

    public bool IncludesAudit { get; set; }
    public PlanHandle Handle { get; set; } = new();
    public List<PlanSource> WillImport { get; set; } = [];
    public List<PlanSkip> WillSkip { get; set; } = [];
    public List<string> UnknownSources { get; set; } = [];
    public PlanFiles Files { get; set; } = new();
    public PlanMembers Members { get; set; } = new();
    public List<string> Refusals { get; set; } = [];
    public bool CanImport { get; set; }
}

internal sealed class PlanTenant
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
}

internal sealed class PlanHandle
{
    /// <summary>Whether the archive's handle is the one in the route.</summary>
    public bool MatchesPath { get; set; }

    /// <summary>Free, Erased, BeingErased or Taken, for the handle in the route.</summary>
    public string State { get; set; } = string.Empty;
}

internal sealed class PlanSource
{
    public string Source { get; set; } = string.Empty;
    public long Rows { get; set; }
}

internal sealed class PlanSkip
{
    public string Source { get; set; } = string.Empty;
    public long Rows { get; set; }
    public string Reason { get; set; } = string.Empty;
}

internal sealed class PlanFiles
{
    public long Count { get; set; }
    public long Bytes { get; set; }
    public long Missing { get; set; }
}

internal sealed class PlanMembers
{
    public long Rows { get; set; }

    /// <summary>True when the request asks for the members and this host would import them. False when they are listed and skipped.</summary>
    public bool Imported { get; set; }
}
