using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace PhSchool.Module.Features;

/// <summary>No answer of a school route is kept by a browser or anything between, "not found" included.</summary>
/// <remarks>A 401 or 403 is given by core before a module's part of the pipeline. It says nothing about a school, and nothing keeps it unasked.</remarks>
internal static class NoStore
{
    public static void Use(IApplicationBuilder app) => app.Use((context, next) =>
    {
        if (context.Request.Path.StartsWithSegments("/api/schools", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.OnStarting(() =>
            {
                context.Response.Headers.CacheControl = "no-store";
                return Task.CompletedTask;
            });
        }

        return next(context);
    });
}
