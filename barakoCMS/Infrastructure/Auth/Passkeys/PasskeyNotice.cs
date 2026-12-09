using System.Net;
using barakoCMS.Core.Interfaces;
using barakoCMS.Models;

namespace barakoCMS.Infrastructure.Auth.Passkeys;

/// <summary>
/// Tells the account owner, out of band, that a passkey was added or removed. If someone else did it,
/// this is the signal the owner gets, so a send failure is logged and never fails the request, the way
/// the MFA notice behaves.
/// </summary>
internal static class PasskeyNotice
{
    public static Task SendAsync(
        IEmailService email, IConfiguration config, ILogger logger, User user, bool added, string passkeyName, CancellationToken ct) =>
        SendAsync(email, config, logger, user, added, passkeyName, byAdministrator: false, ct);

    /// <summary>The notice for a passkey an administrator removed, so the owner is not left guessing who did it.</summary>
    public static Task SendRemovedByAdministratorAsync(
        IEmailService email, IConfiguration config, ILogger logger, User user, string passkeyName, CancellationToken ct) =>
        SendAsync(email, config, logger, user, added: false, passkeyName, byAdministrator: true, ct);

    private static async Task SendAsync(
        IEmailService email, IConfiguration config, ILogger logger, User user, bool added, string passkeyName,
        bool byAdministrator, CancellationToken ct)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(user.Email))
            {
                return;
            }

            var appName = config["Branding:AppName"] ?? "BarakoCMS";
            var app = WebUtility.HtmlEncode(appName);
            var name = WebUtility.HtmlEncode(passkeyName);
            var body = added
                ? $"<p>A passkey named \"{name}\" was just added to your {app} account. It can sign in to the account without a password.</p>" +
                  "<p>Your other devices have been signed out.</p>" +
                  "<p><strong>If this wasn't you</strong>, someone else may have access to your account. " +
                  "Change your password immediately and contact an administrator.</p>"
                : $"<p>The passkey named \"{name}\" was just removed from your {app} account" +
                  (byAdministrator ? " by an administrator.</p>" : ".</p>") +
                  "<p><strong>If this wasn't you</strong>, someone else may have access to your account. " +
                  "Change your password immediately and contact an administrator.</p>";
            var subject = added ? $"A passkey was added to your {appName} account" : $"A passkey was removed from your {appName} account";
            await email.SendEmailAsync(user.Email, subject, body, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to send the passkey {Change} notice for {UserId}", added ? "added" : "removed", user.Id);
        }
    }
}
