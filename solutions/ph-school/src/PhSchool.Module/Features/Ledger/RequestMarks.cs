using System.Security.Cryptography;
using System.Text;
using barakoCMS.Modules;
using Microsoft.AspNetCore.Http;

namespace PhSchool.Module.Features.Ledger;

/// <summary>What an entry keeps of the Idempotency-Key it was posted with: a hash of the key and of who sent it.</summary>
internal static class RequestMarks
{
    public const string Field = "RequestMark";
    public const string Header = "Idempotency-Key";

    /// <summary>Null when the request carries no key or nobody is signed in.</summary>
    public static string? Of(HttpContext? http) =>
        http is not null && http.Request.Headers[Header].ToString() is { } key && !string.IsNullOrWhiteSpace(key) && http.User.TryGetUserId(out var user)
            ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{user:N}:{key}")))
            : null;
}
