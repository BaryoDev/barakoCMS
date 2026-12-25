using FastEndpoints;
using FluentValidation.Results;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace PhSchool.Module.Guards;

/// <summary>A write <see cref="SchoolRecordGuard"/> stopped. The message holds no value from the entry.</summary>
public sealed class SchoolRecordRefusedException(string message, Exception? cause = null) : Exception(message, cause);

internal static class SchoolRecordRefusals
{
    /// <summary>Answers a refused write with 400 and its reason, whichever route made it.</summary>
    public static void Use(IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        try
        {
            await next(context);
        }
        catch (SchoolRecordRefusedException refused) when (!context.Response.HasStarted)
        {
            context.Response.Clear();
            await new ProblemDetails(
                    [new ValidationFailure("generalErrors", refused.Message)],
                    context.Request.Path,
                    context.TraceIdentifier,
                    StatusCodes.Status400BadRequest)
                .ExecuteAsync(context);
        }
    });
}
