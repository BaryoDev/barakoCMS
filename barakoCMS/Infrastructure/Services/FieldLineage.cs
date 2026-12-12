using barakoCMS.Models;
using Marten;

namespace barakoCMS.Infrastructure.Services;

/// <summary>The names a type's fields had before a rename, read from the type's field changes.</summary>
/// <remarks>
/// A stored version keeps the names its fields had when it was written, and a read masks a field by
/// the name the type declares now. A rename is a stored <see cref="FieldChange"/>, so the earlier
/// names of a field are known without a record of their own, for every rename the type has had.
///
/// A name is followed through every rename that left it, in any state, and every name that leads to
/// a field is one of its former names. A name a later field took over leads to both fields, and both
/// rules apply to a value kept under it. That masks more than the later field strictly needs, and
/// never less.
/// </remarks>
internal sealed class FieldLineage
{
    public static readonly FieldLineage None = new([]);

    private readonly Dictionary<string, HashSet<string>> _from;

    private FieldLineage(Dictionary<string, HashSet<string>> from) => _from = from;

    /// <summary>The renames the type has had, or <see cref="None"/> when it has had none.</summary>
    public static async Task<FieldLineage> LoadAsync(IQuerySession session, string contentType, CancellationToken ct)
    {
        // A real session always answers a query. A test double built on a mock may hand back null,
        // and a session that cannot read the changes knows no renames.
        var changes = session.Query<FieldChange>();
        if (changes is null)
        {
            return None;
        }

        var lowered = contentType.ToLower();
        var renames = await changes
            .Where(c => c.ContentType.ToLower() == lowered && c.Kind == FieldChangeKind.Rename)
            .ToListAsync(ct);

        var from = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var rename in renames.Where(r => !string.IsNullOrEmpty(r.NewName) && !string.IsNullOrEmpty(r.Field)))
        {
            if (!from.TryGetValue(rename.NewName!, out var names))
            {
                from[rename.NewName!] = names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }

            names.Add(rename.Field);
        }

        return from.Count == 0 ? None : new FieldLineage(from);
    }

    /// <summary>Every name the field had before, through any number of renames. Empty for a field never renamed.</summary>
    public IReadOnlyCollection<string> FormerNamesOf(string field)
    {
        if (_from.Count == 0)
        {
            return [];
        }

        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>();
        pending.Push(field);
        while (pending.Count > 0)
        {
            if (!_from.TryGetValue(pending.Pop(), out var before))
            {
                continue;
            }

            foreach (var name in before.Where(found.Add))
            {
                pending.Push(name);
            }
        }

        // A field renamed away and back is its own former name, which the plain match already covers.
        found.Remove(field);
        return found;
    }
}
