using FastEndpoints;

namespace barakoCMS.Features.Screens;

/// <summary>What a save of a screen carries, apart from its slug (the create takes it in the body, the update in the route).</summary>
internal class ScreenBody
{
    /// <summary>1 to 60 characters, no control or format characters.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary><c>list</c>, <c>form</c> or <c>dashboard</c>. A form creates an entry of the content type.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>The content type whose entries a list or form shows, read through <c>GET /api/contents</c>. A dashboard names none.</summary>
    public string? ContentType { get; set; }

    /// <summary>1 to 50 fields of the content type. Each must be readable by every role the screen is for.</summary>
    public List<ScreenFieldBody> Fields { get; set; } = [];

    /// <summary>Up to 10 actions, each a lifecycle transition or a workflow that exists.</summary>
    public List<ScreenActionBody> Actions { get; set; } = [];

    /// <summary>A dashboard's tiles, 1 to 12. A list or form names none, and one it sends is not read.</summary>
    /// <remarks>Read from the JSON body only: a query string or form field of this name was never bound and still is not.</remarks>
    [DontBind(Source.All)]
    public List<ScreenTileBody>? Tiles { get; set; }

    /// <summary>A dashboard's date parameters, up to 8. A list or form names none, and one it sends is not read.</summary>
    /// <remarks>Read from the JSON body only, as <see cref="Tiles"/> is.</remarks>
    [DontBind(Source.All)]
    public List<ScreenParameterBody>? Parameters { get; set; }

    /// <summary>
    /// 1 to 20 roles the screen is for, by name or by id. They are stored by id, so a rename keeps
    /// the screen working, and answered by name.
    /// </summary>
    public List<string> Roles { get; set; } = [];

    /// <summary>Where the screen sits among the screens a caller sees: lower first, 0 or more.</summary>
    public int Order { get; set; }
}

internal sealed class ScreenFieldBody
{
    /// <summary>A field of the content type, in the spelling the type uses or any other case.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>A heading, 1 to 60 characters, or null to show the name.</summary>
    public string? Label { get; set; }
}

internal sealed class ScreenActionBody
{
    /// <summary>Lowercase letters, digits and hyphens, 1 to 40 characters. Unique within the screen.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>1 to 60 characters, no control or format characters.</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary><c>transition</c> or <c>workflow</c>.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>The name of a transition the content type declares, or of the one workflow with that name.</summary>
    public string Target { get; set; } = string.Empty;
}
