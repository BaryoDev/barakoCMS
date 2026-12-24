namespace PhSchool.Module.Features.Setup.Install;

internal sealed record Response(IReadOnlyList<string> Created, IReadOnlyList<string> AlreadyThere);
