using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace PhSchool.Module.Features.Forms;

/// <summary>
/// A layout of our own is asked for without a file, and a caller who sends none does not say what kind it is. The
/// endpoints would refuse that with 415 before they are asked, so it is taken for the empty file it is.
/// </summary>
/// <remarks>Accepting every kind there instead would let a JSON body say what the query says.</remarks>
internal static class NoFile
{
    public static void Use(IApplicationBuilder app) => app.Use((context, next) =>
    {
        if (HttpMethods.IsPost(context.Request.Method) && string.IsNullOrEmpty(context.Request.ContentType)
            && context.Request.Path.StartsWithSegments("/api/schools/forms", StringComparison.OrdinalIgnoreCase))
        {
            context.Request.ContentType = "application/octet-stream";
        }

        return next(context);
    });
}
