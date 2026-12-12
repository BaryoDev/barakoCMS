using System.Text.Json;
using FastEndpoints;
using FluentValidation.Results;
using Microsoft.Extensions.Logging;

namespace barakoCMS.Infrastructure.Http;

/// <summary>
/// What a <see cref="JsonException"/> raised inside an endpoint is answered with.
/// </summary>
/// <remarks>
/// <para>
/// FastEndpoints catches a <see cref="JsonException"/> around the whole run of an endpoint, the binder and the
/// handler alike, and answers 400 with the exception's message. Before the handler's turn the exception is the
/// caller's own malformed input, and that answer stays as it was. Once the request is bound, a
/// <see cref="JsonException"/> came out of server code reading stored or provider data, so the answer keeps its
/// status and carries one fixed sentence, and the exception goes to the log.
/// </para>
/// <para>
/// The handler's turn is told by <see cref="BindingFinished"/>, which runs ahead of every global pre-processor.
/// A <see cref="JsonException"/> from a validator, or from a pre-processor an endpoint declares itself with
/// <c>Order.Before</c> (those are placed ahead of it), is answered as before.
/// </para>
/// </remarks>
internal sealed class JsonFaultAnswer
{
    /// <summary>What the caller is told when server code raised the exception.</summary>
    public const string Sentence = "The server could not read data it holds to answer this request.";

    // The names FastEndpoints uses for the same two failures, so the body keeps its shape.
    private const string GeneralErrorsField = "GeneralErrors";
    private const string SerializerErrorsField = "SerializerErrors";

    private static readonly object BoundKey = new();

    // Every instance reads the same ambient request, so this needs no host's services.
    private static readonly Microsoft.AspNetCore.Http.HttpContextAccessor Accessor = new();

    /// <summary>The failure to answer an exception with. Set as FastEndpoints' <c>JsonExceptionTransformer</c>.</summary>
    public static ValidationFailure Transform(JsonException ex)
    {
        var http = Accessor.HttpContext;
        if (http is null || !http.Items.ContainsKey(BoundKey))
        {
            return ReadingTheRequest(ex);
        }

        var route = http.GetEndpoint()?.DisplayName?.Split(" => ")[0];
        http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger<JsonFaultAnswer>().LogError(
            ex, "A JSON error came out of server code on {Route}: {Reason}", route, ex.Message);
        return new ValidationFailure(GeneralErrorsField, Sentence);
    }

    /// <summary>
    /// What FastEndpoints 8.3.0 builds for an exception of the binder: the field the path names, and the message of
    /// the serializer or of the binder.
    /// </summary>
    internal static ValidationFailure ReadingTheRequest(JsonException ex)
    {
        var bound = ex as JsonBindException;
        var path = ex.Path;
        var field = path is not (null or "$") && !path.StartsWith("$[", StringComparison.Ordinal)
            ? path[2..]
            : bound?.FieldName ?? SerializerErrorsField;
        return new ValidationFailure(field, bound?.FailureMessage ?? ex.InnerException?.Message ?? ex.Message);
    }

    /// <summary>Marks the request as bound and validated. Runs ahead of the global pre-processors.</summary>
    internal sealed class BindingFinished : IGlobalPreProcessor
    {
        public static readonly BindingFinished Instance = new();

        public Task PreProcessAsync(IPreProcessorContext context, CancellationToken ct)
        {
            context.HttpContext.Items[BoundKey] = true;
            return Task.CompletedTask;
        }
    }
}
