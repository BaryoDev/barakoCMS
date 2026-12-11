using System.Security.Claims;
using barakoCMS.Core.Interfaces;
using barakoCMS.Core.Validation;
using barakoCMS.Models;

namespace barakoCMS.Infrastructure.Connectors;

/// <summary>
/// Whether a reader may name a field of a type, the rule a saved query and a Wait step both hold a run
/// to. Filtering or waiting on a field the reader may not see tells them its value, so the answer comes
/// from the service that masks the same field on a read.
/// </summary>
internal static class FieldReadRule
{
    /// <summary>The principal a stored user reads as, the way a request carries one.</summary>
    public static ClaimsPrincipal PrincipalOf(User? user) => user is null
        ? new ClaimsPrincipal(new ClaimsIdentity())
        : new ClaimsPrincipal(new ClaimsIdentity([new Claim("UserId", user.Id.ToString())], nameof(FieldReadRule)));

    /// <summary>
    /// With nobody to read as, only a Public field that no owner can hide. With a user, what the
    /// sensitivity service shows them: for one entry when it is given, for every entry of the type
    /// otherwise. A user and no service to ask is a no.
    /// </summary>
    public static async Task<bool> MayReadAsync(
        User? user, ClaimsPrincipal principal, ISensitivityService? sensitivity, string type, FieldDefinition field,
        Content? entry, CancellationToken ct)
    {
        if (user is null)
        {
            return field.Sensitivity == SensitivityLevel.Public && !PublicFields.IsOwnerHidden(field);
        }

        return sensitivity is not null && await sensitivity.MayReadFieldAsync(type, field, entry, principal, ct);
    }
}
