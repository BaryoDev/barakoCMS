using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Infrastructure.Auth.Passkeys;

/// <summary>Stores a ceremony's challenge and spends it once.</summary>
/// <remarks>
/// A challenge is found again from the value the browser signs into its client data, so the finish
/// call carries nothing else to look it up by. It is spent before anything is verified, so a call
/// that fails verification does not leave it to be tried again, and the row is written with optimistic
/// concurrency so two calls racing for it cannot both win.
/// </remarks>
internal static class PasskeyChallenges
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    /// <summary>What ties a second-factor challenge to one MFA challenge token: the hash of the token.</summary>
    public static string BindingFor(string mfaChallengeToken) =>
        Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(mfaChallengeToken)));

    public static string IdFor(byte[] challenge) => Convert.ToHexStringLower(SHA256.HashData(challenge));

    /// <summary>The id of the challenge a client data blob answers, or null when it does not carry one.</summary>
    public static string? IdFromClientData(byte[]? clientDataJson)
    {
        if (clientDataJson is not { Length: > 0 })
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(clientDataJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("challenge", out var value)
                || value.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            return IdFor(Base64Url.DecodeFromChars(value.GetString()!));
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Stages a new challenge. The caller saves.</summary>
    public static PasskeyChallenge Stage(
        IDocumentSession session, string purpose, string tenantSlug, Guid? userId, byte[] challenge, string optionsJson,
        string? binding = null)
    {
        var row = new PasskeyChallenge
        {
            Id = IdFor(challenge),
            Purpose = purpose,
            TenantSlug = tenantSlug,
            UserId = userId,
            Binding = binding,
            OptionsJson = optionsJson,
            ExpiresAt = DateTime.UtcNow.Add(Lifetime),
        };
        session.Store(row);
        return row;
    }

    /// <summary>
    /// Spends the challenge and returns it, or null when there is none, it is spent, expired, or was
    /// started for another purpose, tenant, user or binding. The spend is saved before this returns.
    /// </summary>
    public static async Task<PasskeyChallenge?> TakeAsync(
        IDocumentSession session, string? id, string purpose, string tenantSlug, Guid? userId, CancellationToken ct,
        string? binding = null)
    {
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }

        var row = await session.LoadAsync<PasskeyChallenge>(id, ct);
        if (row is null || row.Consumed || row.ExpiresAt < DateTime.UtcNow
            || row.Purpose != purpose || row.UserId != userId || row.Binding != binding
            || !string.Equals(row.TenantSlug, tenantSlug, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        row.Consumed = true;
        session.Update(row);
        try
        {
            await session.SaveChangesAsync(ct);
            return row;
        }
        catch (Exception e) when (ConcurrencyConflict.Is(e))
        {
            return null;
        }
    }
}
