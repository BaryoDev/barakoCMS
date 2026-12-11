using System.Text.RegularExpressions;
using barakoCMS.Modules;

namespace barakoCMS.Features.Screens;

/// <summary>
/// The checks a save makes on its own body, before the database is asked anything. The text and name
/// rules are the ones module screens are held to (<c>ModuleCatalogue</c>), so a screen from either
/// source draws in the same console.
/// </summary>
internal static partial class ScreenShape
{
    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]{0,39}\z", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex SlugPattern();

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9_-]{0,63}\z", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex ContentTypePattern();

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_]{0,59}\z", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex FieldNamePattern();

    public static bool IsSlug(string? value) => value is not null && SlugPattern().IsMatch(value);

    public const string SlugMessage = "The slug must be lowercase letters, digits and hyphens, 1 to 40 characters.";

    /// <summary>Text with no control, format (which holds the bidi marks) or separator characters, once trimmed, within <paramref name="max"/>.</summary>
    public static bool IsPlainText(string? value, int max = ScreenLimits.TextLength)
    {
        var text = value?.Trim();
        return !string.IsNullOrEmpty(text) && text.Length <= max && !PlainText.HasUnsafe(text);
    }

    /// <summary>The text with control and format characters turned to a question mark and cut, for an error that quotes what the caller sent.</summary>
    public static string Quote(string? value, int max = 40)
    {
        var text = value ?? string.Empty;
        var cut = text.Length > max ? PlainText.Cut(text, max) + "..." : text;
        return PlainText.Clean(cut);
    }

    /// <summary>Every way the body breaks the rules that need no lookup, as a property and a sentence.</summary>
    public static List<(string Property, string Message)> Errors(ScreenBody body)
    {
        var errors = new List<(string, string)>();
        KindError(body.Kind, errors);

        if (!IsPlainText(body.Title))
            errors.Add(("title", $"The title must be 1 to {ScreenLimits.TextLength} characters with no control or format characters."));

        if (body.Kind == ScreenKinds.Dashboard)
        {
            ScreenTileShape.DashboardErrors(body, errors);
        }
        else
        {
            if (body.ContentType is null || !ContentTypePattern().IsMatch(body.ContentType))
            {
                errors.Add(("contentType", "The content type must be letters, digits, hyphens and underscores, 1 to 64 characters."));
            }

            FieldErrors(body.Fields, errors);
            ActionErrors(body.Actions, errors);
            ScreenTileShape.ForeignErrors(body, errors);
        }

        RoleErrors(body.Roles, errors);

        if (body.Order < 0)
            errors.Add(("order", "The order must be 0 or more."));

        return errors;
    }

    private static void KindError(string? kind, List<(string, string)> errors)
    {
        if (kind is not null && ScreenKinds.Stored.Contains(kind, StringComparer.Ordinal))
            return;

        // A kind module screens have is named. Anything else is not echoed back.
        errors.Add(("kind", kind is not null && ModuleScreenKind.All.Contains(kind, StringComparer.Ordinal)
            ? $"A stored screen is a list, a form or a dashboard for now. '{kind}' is not available yet."
            : "The kind must be 'list', 'form' or 'dashboard'."));
    }

    private static void FieldErrors(List<ScreenFieldBody>? fields, List<(string, string)> errors)
    {
        if (fields is null || fields.Count == 0)
        {
            errors.Add(("fields", "A screen needs at least one field."));
            return;
        }

        if (fields.Count > ScreenLimits.Fields)
        {
            errors.Add(("fields", $"A screen takes at most {ScreenLimits.Fields} fields."));
            return;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in fields)
        {
            if (field?.Name is null || !FieldNamePattern().IsMatch(field.Name))
            {
                errors.Add(("fields", "A field name must start with a letter, then letters, digits and underscores, at most 60 characters."));
            }
            else if (!seen.Add(field.Name))
            {
                errors.Add(("fields", $"The field '{field.Name}' appears twice."));
            }
            else if (field.Label is not null && !IsPlainText(field.Label))
            {
                errors.Add(("fields", $"The label of field '{field.Name}' must be 1 to {ScreenLimits.TextLength} characters with no control or format characters."));
            }
        }
    }

    private static void ActionErrors(List<ScreenActionBody>? actions, List<(string, string)> errors)
    {
        if (actions is null || actions.Count == 0)
            return;

        if (actions.Count > ScreenLimits.Actions)
        {
            errors.Add(("actions", $"A screen takes at most {ScreenLimits.Actions} actions."));
            return;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var action in actions)
        {
            if (action?.Name is null || !IsSlug(action.Name))
            {
                errors.Add(("actions", "An action name must be lowercase letters, digits and hyphens, 1 to 40 characters."));
                continue;
            }

            if (!seen.Add(action.Name))
                errors.Add(("actions", $"The action '{action.Name}' appears twice."));
            if (!IsPlainText(action.Label))
                errors.Add(("actions", $"The label of action '{action.Name}' must be 1 to {ScreenLimits.TextLength} characters with no control or format characters."));
            if (action.Kind is null || !ScreenActionKinds.All.Contains(action.Kind, StringComparer.Ordinal))
                errors.Add(("actions", $"The kind of action '{action.Name}' must be 'transition' or 'workflow'."));
            if (!IsPlainText(action.Target, ScreenLimits.ActionTargetLength))
                errors.Add(("actions", $"The target of action '{action.Name}' must be 1 to {ScreenLimits.ActionTargetLength} characters with no control or format characters."));
        }
    }

    private static void RoleErrors(List<string>? roles, List<(string, string)> errors)
    {
        if (roles is null || roles.Count == 0)
        {
            errors.Add(("roles", "A screen needs at least one role, so it is never open to every signed-in caller."));
            return;
        }

        if (roles.Count > ScreenLimits.RolesPerScreen)
            errors.Add(("roles", $"A screen takes at most {ScreenLimits.RolesPerScreen} roles."));
        else if (roles.Any(r => !IsPlainText(r, ScreenLimits.RoleEntryLength)))
            errors.Add(("roles", $"A role is named by 1 to {ScreenLimits.RoleEntryLength} characters with no control or format characters."));
    }
}
