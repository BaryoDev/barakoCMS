namespace barakoCMS.Features.Screens.Create;

internal sealed class Request : ScreenBody
{
    /// <summary>Lowercase letters, digits and hyphens, 1 to 40 characters. Unique in the tenant and fixed after the create.</summary>
    public string Slug { get; set; } = string.Empty;
}
