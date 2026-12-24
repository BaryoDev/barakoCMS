using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.FileProviders;

namespace PhSchool.Run;

/// <summary>
/// The screens of the school office. Their files stand under a folder named after their content, so a browser keeps
/// them for good and an update is seen at once. Only the page itself is asked for each time.
/// </summary>
internal sealed class StaffScreens
{
    private readonly PhysicalFileProvider _files;
    private readonly string _folder;
    private readonly byte[] _page;

    public StaffScreens(string root)
    {
        _files = new PhysicalFileProvider(root);
        _folder = $"office-{ContentHash(root)}";
        _page = Encoding.UTF8.GetBytes(File.ReadAllText(Path.Combine(root, "index.html"))
            .Replace("href=\"", $"href=\"{_folder}/", StringComparison.Ordinal)
            .Replace("src=\"", $"src=\"{_folder}/", StringComparison.Ordinal));
    }

    /// <summary>Before core, whose limit on requests counts a whole school as one address. These files hold no records.</summary>
    public void ServeFiles(WebApplication app) => app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = _files,
        RequestPath = $"/{_folder}",
        OnPrepareResponse = file =>
        {
            file.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
            file.Context.Response.Headers.XContentTypeOptions = "nosniff";
        },
    });

    /// <summary>After core, so the page gets core's security headers.</summary>
    public void ServePage(WebApplication app) => app.Use(async (context, next) =>
    {
        var asked = HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method);
        if (!asked || context.Request.Path.Value is not ("/" or "/index.html"))
        {
            await next();
            return;
        }

        context.Response.ContentLength = _page.Length;
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers.CacheControl = "no-cache";
        await context.Response.Body.WriteAsync(_page, context.RequestAborted);
    });

    private static string ContentHash(string root)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            hash.AppendData(Encoding.UTF8.GetBytes(Path.GetRelativePath(root, file)));
            hash.AppendData(File.ReadAllBytes(file));
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset())[..16];
    }
}
