namespace barakoCMS.Features.Tenants.Imports;

/// <summary>
/// Looks at an archive the request names, before anything opens it. The check and the start use the same rule: a regular file
/// in the import folder, never a link.
/// </summary>
internal static class TenantImportFile
{
    /// <summary>The path of the file and how it fared: 0 for a regular file, 404 for none, 400 with a message for a link.</summary>
    internal sealed record Found(int Status, string? Message, string Path)
    {
        public bool Usable => Status == 0;
    }

    public static Found Inspect(TenantImportOptions options, string file)
    {
        var path = options.PathOf(file);
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            return new Found(404, null, path);
        }

        return info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint)
            ? new Found(400, "file must be a regular file in the import folder, not a link.", path)
            : new Found(0, null, path);
    }
}
