using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace PhSchool.Run;

/// <summary>One person at one school, calling this host over HTTP as any other program would.</summary>
internal sealed class SchoolCaller(HttpClient http, string? school)
{
    private string? _token;

    /// <summary>Signs in at the address, or answers null when the password is not (or no longer) this one.</summary>
    public static async Task<SchoolCaller?> SignInAsync(HttpClient http, string? school, string username, string password, CancellationToken ct)
    {
        var caller = new SchoolCaller(http, school);
        using var response = await caller.SendAsync(HttpMethod.Post, "/api/auth/login", new { username, password }, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            return null;
        }

        var token = (await AnswerAsync(response, "/api/auth/login", ct)).GetProperty("token").GetString();
        if (string.IsNullOrEmpty(token))
        {
            return null;
        }

        caller._token = token;
        return caller;
    }

    public async Task<JsonElement> GetAsync(string path, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, path, null, ct);
        return await AnswerAsync(response, path, ct);
    }

    public async Task<JsonElement> PostAsync(string path, object? body, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, path, body, ct);
        return await AnswerAsync(response, path, ct);
    }

    /// <summary>The entry whose key fields hold these values, made when there is none, so a second run adds nothing.</summary>
    public async Task<Guid> EnsureAsync(string type, Dictionary<string, object> data, string[] key, CancellationToken ct)
    {
        if (await FindAsync(type, ct, [.. key.Select(k => (k, data[k]))]) is { } there)
        {
            return there.GetProperty("id").GetGuid();
        }

        // Serialised here because the client's own options would write the field names in camel case.
        var made = await PostAsync("/api/contents", new { contentType = type, data = JsonSerializer.SerializeToElement(data) }, ct);
        return made.GetProperty("id").GetGuid();
    }

    public async Task<JsonElement?> FindAsync(string type, CancellationToken ct, params (string Field, object Value)[] where)
    {
        var filter = string.Concat(where.Select(w => $"&filter[{w.Field}][eq]={Uri.EscapeDataString(Convert.ToString(w.Value, System.Globalization.CultureInfo.InvariantCulture)!)}"));
        var items = (await GetAsync($"/api/contents?contentType={type}{filter}", ct)).GetProperty("items");
        return items.GetArrayLength() == 0 ? null : items[0];
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        if (school is not null)
        {
            request.Headers.Add("X-Tenant", school);
        }

        if (_token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        }

        return await http.SendAsync(request, ct);
    }

    private static async Task<JsonElement> AnswerAsync(HttpResponseMessage response, string path, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"{path} answered {(int)response.StatusCode}: {text}");
        }

        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement;
    }
}
