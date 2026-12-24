namespace PhSchool.Module.Features.Setup.Install;

/// <param name="Created">Content types that were not there.</param>
/// <param name="FieldsAdded">Fields added to a type that was, written type.Field, and status steps.</param>
/// <param name="AlreadyThere">Types that were there before.</param>
/// <param name="LeftAsIs">What differs from this version and was not touched. Somebody has to decide about it.</param>
internal sealed record Response(
    IReadOnlyList<string> Created,
    IReadOnlyList<string> FieldsAdded,
    IReadOnlyList<string> AlreadyThere,
    IReadOnlyList<string> LeftAsIs);
