using JasperFx.Events;

namespace barakoCMS.Infrastructure.Envelope;

/// <summary>
/// The internal header a tenant import puts on every event of the streams it starts, so a consumer of events can tell
/// an entry that was brought in from one that was written.
/// </summary>
/// <remarks>
/// The value is the id of the import job. An import writes the state a tenant already had, so nothing may react to its
/// events as it would to a change: <c>WorkflowProjection</c> returns at once for one. Not part of
/// <see cref="barakoCMS.Core.Interfaces.EnvelopeHeaders"/>, which is the module contract, because no module is told to
/// read or write it.
/// </remarks>
internal static class ImportedEvents
{
    public const string Header = "barako.import";

    /// <summary>True for an event an import wrote.</summary>
    public static bool Is(IEvent @event) => @event.GetHeader(Header) is not null;
}
