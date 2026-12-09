using barakoCMS.Infrastructure;
using barakoCMS.Models;

namespace barakoCMS.Core.Interfaces;

/// <summary>
/// Issues and emails one-time sign-in codes. Shared by the OTP request endpoint and by password
/// login when it needs to step up to approve a new device.
/// </summary>
/// <remarks>A module may replace this: core registers it with TryAdd, and module services are registered first.</remarks>
public interface IOtpService
{
    /// <summary>
    /// Invalidates any outstanding codes for <paramref name="email"/>, stores a fresh hashed 6-digit
    /// code, and emails it with the requesting device's context (Maya-style "DO NOT SHARE" notice).
    /// The caller is responsible for confirming the email belongs to a real user first.
    /// </summary>
    /// <returns>
    /// False when the code was stored but could not be emailed. The caller must not report success
    /// in that case: telling somebody a code is on its way when it is not sends them to wait for an
    /// email that will never arrive, and on the device approval path that is indistinguishable from
    /// being locked out.
    /// </returns>
    Task<bool> SendCodeAsync(string email, DeviceContext device, CancellationToken ct);

    /// <summary>
    /// The same as <see cref="SendCodeAsync"/>, for the anonymous request route: an implementation
    /// may hand the email to a background queue so the call costs the same whatever the transport
    /// does. True means a code was stored and its email is on its way. The default sends inline.
    /// </summary>
    Task<bool> QueueCodeAsync(string email, DeviceContext device, CancellationToken ct) =>
        SendCodeAsync(email, device, ct);

    /// <summary>
    /// The same as <see cref="SendCodeAsync"/>, for the code a password sign-in sends to approve a
    /// new device. An implementation records that purpose, the tenant and <paramref name="user"/> on
    /// the code, so it can be spent only to approve a device, in this tenant, by this account. It also
    /// returns a random challenge, keeping only its hash, which the login answer hands to the client
    /// that supplied the password. The default sends a plain code with no challenge, for an
    /// implementation written before purposes existed.
    /// </summary>
    /// <returns>Null when the code was not sent, as <see cref="SendCodeAsync"/> returns false.</returns>
    async Task<ApprovalCodeSent?> SendApprovalCodeAsync(User user, DeviceContext device, CancellationToken ct) =>
        await SendCodeAsync(user.Email, device, ct) ? new ApprovalCodeSent(null) : null;
}

/// <summary>An approval code that was sent, and the challenge only the caller that asked for it holds.</summary>
public sealed record ApprovalCodeSent(string? Challenge);
