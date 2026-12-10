namespace barakoCMS.Features.Screens.Update;

internal sealed class Request : ScreenBody
{
    /// <summary>The screen's slug, from the route. It cannot be changed.</summary>
    public string Slug { get; set; } = string.Empty;
}
