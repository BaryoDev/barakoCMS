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
    public static async Task SendAsync(
        IEmailService email, IConfiguration config, ILogger logger, User user, bool added, string passkeyName, CancellationToken ct)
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
                : $"<p>The passkey named \"{name}\" was just removed from your {app} account.</p>" +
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

    /// <summary>
    /// One notice for the passkeys an administrator removed in one call, so removing several does not flood
    /// the owner. It lists their names, and never the administrator's reason.
    /// </summary>
    public static async Task SendRemovedByAdministratorAsync(
        IEmailService email, IConfiguration config, ILogger logger, User user, IReadOnlyList<string> passkeyNames, CancellationToken ct)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(user.Email) || passkeyNames.Count == 0)
            {
                return;
            }

            var appName = config["Branding:AppName"] ?? "BarakoCMS";
            var app = WebUtility.HtmlEncode(appName);
            var removed = passkeyNames.Count == 1
                ? $"<p>The passkey named \"{WebUtility.HtmlEncode(passkeyNames[0])}\" was just removed from your {app} account by an administrator.</p>"
                : $"<p>These passkeys were just removed from your {app} account by an administrator:</p><ul>" +
                  string.Concat(passkeyNames.Select(n => $"<li>{WebUtility.HtmlEncode(n)}</li>")) + "</ul>";
            var body = removed +
                "<p>You have been signed out on all your devices.</p>" +
                "<p><strong>If you did not expect this</strong>, contact an administrator.</p>";
            await email.SendEmailAsync(user.Email, $"Passkeys were removed from your {appName} account", body, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to send the passkey removal notice for {UserId}", user.Id);
        }
    }
}
