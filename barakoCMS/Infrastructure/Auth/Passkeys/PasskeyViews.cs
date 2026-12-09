using barakoCMS.Features.Auth.Passkeys.RegisterFinish;
using barakoCMS.Models;

namespace barakoCMS.Infrastructure.Auth.Passkeys;

/// <summary>What a passkey shows of itself. Never the credential id or the key.</summary>
internal static class PasskeyViews
{
    public static PasskeyResponse Of(PasskeyCredential c) => new()
    {
        Id = c.Id,
        Name = c.Name,
        CreatedAt = c.CreatedAt,
        LastUsedAt = c.LastUsedAt,
        Transports = c.Transports,
    };
}
