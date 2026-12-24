using barakoCMS.Core.Interfaces;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Hooks;

/// <summary>Keeps fields that other entries were checked against from changing under them.</summary>
internal sealed class FixedFieldsHook(string contentType, params string[] fields) : SchoolHook
{
    public override string ContentType => contentType;

    protected override Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>>([.. Moved(context, entry, fields)]);
}
