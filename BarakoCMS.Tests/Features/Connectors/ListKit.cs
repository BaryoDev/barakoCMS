using System.Net.Http.Json;
using System.Text.Json;
using Xunit.Sdk;

namespace BarakoCMS.Tests.Features.Connectors;

/// <summary>Reads a whole list route, for a test that shares its tenant with many others.</summary>
internal static class ListKit
{
    private const int MaxPages = 200;

    /// <summary>Every item of the list, read a page at a time until the list says there is no next page.</summary>
    public static async Task<List<JsonElement>> AllItemsAsync(HttpClient client, string url, CancellationToken ct)
    {
        var items = new List<JsonElement>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var separator = url.Contains('?') ? "&" : "?";
            var body = await client.GetFromJsonAsync<JsonElement>($"{url}{separator}pageSize=100&page={page}", ct);
            items.AddRange(body.GetProperty("items").EnumerateArray());
            if (!body.GetProperty("hasNextPage").GetBoolean())
            {
                return items;
            }
        }

        throw new XunitException($"{url} still had a next page after {MaxPages} pages");
    }

    public static async Task<List<string>> AllSlugsAsync(HttpClient client, string url, CancellationToken ct) =>
        (await AllItemsAsync(client, url, ct)).Select(i => i.GetProperty("slug").GetString()!).ToList();
}
