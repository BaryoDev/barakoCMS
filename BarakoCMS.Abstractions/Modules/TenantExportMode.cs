namespace barakoCMS.Modules;

/// <summary>What a tenant export does with the rows of one document type.</summary>
public enum TenantExportMode
{
    /// <summary>The rows are written as they are stored, less the fields the declaration drops by name.</summary>
    Include,

    /// <summary>The rows are written as a projection the host builds by hand, never as the stored document.</summary>
    IncludeProjected,

    /// <summary>The rows are not written. The manifest counts them and gives the reason.</summary>
    Exclude,
}
