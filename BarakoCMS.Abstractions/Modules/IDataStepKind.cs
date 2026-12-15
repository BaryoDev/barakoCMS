using System.Text.Json;

namespace barakoCMS.Modules;

/// <summary>
/// A kind of data step a module adds to solution packages. A step of the kind is written in a package header as
/// <c>{ "id", "kind", "type", "fields", "with" }</c>: the content type, the fields the step may write (1 to 10 names of
/// single value fields the type declares, none a token, computed or rollup field and none named by a rule, a header or a
/// rollup), and a JSON object for the kind in <c>with</c>.
/// </summary>
/// <remarks>
/// <para>
/// Core calls <see cref="Validate"/> when the file is planned or installed, and <see cref="Rewrite"/> for each entry of the
/// step's type, first to count what the step would change and then inside the upgrade's transaction to change it. Neither
/// gets a service, a session or a tenant: a kind is handed the entry's values of the fields the step names and the step's own values, and answers in plain
/// data. Core writes what <see cref="Rewrite"/> answers, so a kind cannot write a field the step does not name, a value the
/// field's type does not accept, or more than 1000 characters.
/// </para>
/// <para>
/// A kind that throws fails the upgrade with a sentence core wrote. Its exception text is not returned, stored or logged
/// (core logs the type name only), and nothing is applied. Every sentence <see cref="Validate"/> returns is cleaned of
/// credentials and cut, and at most 5 are kept. A kind is plain code that runs in the upgrade's transaction, which holds
/// the type's locks, so it does no input or output and does not wait: core checks the time (30 seconds for all the steps of
/// an upgrade) and the number of entries (5000) between entries and cannot stop a call that does not return.
/// </para>
/// <para>
/// The same instance serves every upgrade of every tenant, possibly at once, so it keeps no state. <see cref="Rewrite"/> is
/// called again for an entry it already rewrote (a retry, or the count of a plan), so it answers the same for the same data
/// and answers <c>null</c> for data it left in its final shape: running a step over what it wrote finds nothing to change.
/// </para>
/// </remarks>
public interface IDataStepKind
{
    /// <summary>
    /// Checks the fields and the values of a step. Called when a file with the step is planned or installed. Return one
    /// sentence for each problem and an empty list when the step is fine. No tenant, no network and no clock.
    /// </summary>
    /// <param name="fields">The field names the step names, as the file spells them.</param>
    /// <param name="with">The step's <c>with</c> object, or an empty object when the step has none.</param>
    IReadOnlyList<string> Validate(IReadOnlyList<string> fields, JsonElement with);

    /// <summary>
    /// The values the step sets on one entry, or <c>null</c> when the entry needs nothing. A key is one of
    /// <paramref name="fields"/> (matched ignoring case) and a value is a string, a number or a boolean.
    /// </summary>
    /// <param name="entry">The data of the entry as it is stored, cut to the fields the step names (matched ignoring case): no other field of the entry is handed over. A copy the kind may read and not keep. A text may arrive as a string or as a <see cref="JsonElement"/>.</param>
    /// <param name="fields">The field names the step names, as the type spells them.</param>
    /// <param name="with">The step's <c>with</c> object, or an empty object when the step has none.</param>
    IReadOnlyDictionary<string, object>? Rewrite(IReadOnlyDictionary<string, object> entry, IReadOnlyList<string> fields, JsonElement with);
}
